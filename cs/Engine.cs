// Engine.cs - 内置 UCI 引擎进程适配: 生命周期、选项注册、MultiPV 快照聚合
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;

namespace HumanProxy
{
    public sealed class EngineOption
    {
        public string Name;
        public string Type;      // check/spin/combo/string/button
        public string Default;
        public string RawLine;   // 原样回显
    }

    public sealed class RootCandidate
    {
        public Move Move;
        public int Cp;          // 行棋方视角, mate 已折算
        public bool IsMate;
        public int MateIn;      // 正数=我方 n 步杀, 负数=被杀
    }

    public sealed class Snapshot
    {
        public int Depth;
        public List<RootCandidate> Items = new List<RootCandidate>();
        public bool Complete;
        public int Count { get { return Items.Count; } }
    }

    public sealed class UciEngine
    {
        readonly object writeLock = new object();
        readonly object stateLock = new object();
        Process proc;
        Thread reader, errReader;
        volatile bool alive;
        volatile bool searching;

        public readonly List<string> IdLines = new List<string>();
        public readonly List<string> OptionLines = new List<string>();
        public readonly Dictionary<string, EngineOption> Options = new Dictionary<string, EngineOption>(StringComparer.OrdinalIgnoreCase);

        ManualResetEventSlim uciOkEvt = new ManualResetEventSlim(false);
        ManualResetEventSlim readyEvt = new ManualResetEventSlim(false);
        ManualResetEventSlim bestMoveEvt = new ManualResetEventSlim(false);
        public volatile string LastBestMove = "";

        // MultiPV 聚合
        int wantedMultiPv = 8;
        readonly Dictionary<int, Dictionary<int, RootCandidate>> byDepth = new Dictionary<int, Dictionary<int, RootCandidate>>();
        Snapshot lastComplete;
        Snapshot bestPartial;
        public int LastInfoDepth;

        // 搜索过程 info 透传给棋软(思考中显示深度/评分/PV); 仅在代理当前这轮搜索期间打开
        public volatile bool ForwardInfo;
        public volatile Action<string> InfoSink;
        public long InfoToken;

        public Action<string> Log;

        public bool Alive { get { return alive; } }

        public bool Start(string exePath, int timeoutMs)
        {
            try
            {
                string dir = Path.GetDirectoryName(Path.GetFullPath(exePath));
                ProcessStartInfo psi = new ProcessStartInfo();
                psi.FileName = exePath;
                psi.WorkingDirectory = string.IsNullOrEmpty(dir) ? Environment.CurrentDirectory : dir;
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
                psi.RedirectStandardInput = true;
                psi.RedirectStandardOutput = true;
                psi.RedirectStandardError = true;
                proc = Process.Start(psi);
                if (proc == null) return false;
                proc.StandardInput.AutoFlush = true;
                alive = true;

                reader = new Thread(ReaderLoop);
                reader.IsBackground = true;
                reader.Name = "engine-reader";
                reader.Start();

                errReader = new Thread(ErrLoop);
                errReader.IsBackground = true;
                errReader.Name = "engine-stderr";
                errReader.Start();

                Send("uci");
                if (!uciOkEvt.Wait(timeoutMs))
                {
                    Emit("engine handshake timeout");
                    return false;
                }
                return true;
            }
            catch (Exception ex)
            {
                Emit("engine start failed: " + ex.Message);
                alive = false;
                return false;
            }
        }

        public void Send(string line)
        {
            if (!alive || proc == null) return;
            lock (writeLock)
            {
                try
                {
                    proc.StandardInput.Write(line);
                    proc.StandardInput.Write('\n');
                    proc.StandardInput.Flush();
                }
                catch (Exception ex)
                {
                    Emit("engine write failed: " + ex.Message);
                    alive = false;
                }
            }
        }

        void Emit(string s) { if (Log != null) Log(s); }

        void ErrLoop()
        {
            try
            {
                string ln;
                while ((ln = proc.StandardError.ReadLine()) != null) { /* 排空管道, 防阻塞 */ }
            }
            catch { }
        }

        void ReaderLoop()
        {
            try
            {
                string line;
                while ((line = proc.StandardOutput.ReadLine()) != null)
                {
                    try { OnLine(line); }
                    catch (Exception ex) { Emit("parse error: " + ex.Message + " <- " + line); }
                }
            }
            catch { }
            finally
            {
                alive = false;
                uciOkEvt.Set();
                readyEvt.Set();
                bestMoveEvt.Set();
                Emit("engine exited");
            }
        }

        void OnLine(string line)
        {
            if (line.Length == 0) return;
            if (line == "uciok") { uciOkEvt.Set(); return; }
            if (line == "readyok") { readyEvt.Set(); return; }
            if (line.StartsWith("id "))
            {
                lock (stateLock) { if (!IdLines.Contains(line)) IdLines.Add(line); }
                return;
            }
            if (line.StartsWith("option "))
            {
                lock (stateLock)
                {
                    OptionLines.Add(line);
                    EngineOption o = ParseOption(line);
                    if (o != null) Options[o.Name] = o;
                }
                return;
            }
            if (line.StartsWith("bestmove"))
            {
                string bm = "";
                string[] t = line.Split(new char[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
                if (t.Length > 1) bm = t[1];
                lock (stateLock) { LastBestMove = bm; searching = false; }
                bestMoveEvt.Set();
                return;
            }
            if (line.StartsWith("info "))
            {
                if (line.IndexOf(" multipv ") >= 0 || line.IndexOf(" depth ") >= 0) ParseInfo(line);
                else if (Log != null && line.StartsWith("info string")) Log(line);
                return;
            }
        }

        static EngineOption ParseOption(string line)
        {
            // option name Threads type spin default 1 min 1 max 1024
            string[] t = line.Split(new char[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            EngineOption o = new EngineOption();
            o.RawLine = line;
            for (int i = 0; i < t.Length; i++)
            {
                if (t[i] == "name" && i + 1 < t.Length)
                {
                    StringBuilder sb = new StringBuilder();
                    int j = i + 1;
                    while (j < t.Length && t[j] != "type") { if (sb.Length > 0) sb.Append(' '); sb.Append(t[j]); j++; }
                    o.Name = sb.ToString();
                }
                else if (t[i] == "type" && i + 1 < t.Length) o.Type = t[i + 1];
                else if (t[i] == "default" && i + 1 < t.Length) o.Default = t[i + 1];
            }
            return string.IsNullOrEmpty(o.Name) ? null : o;
        }

        void ParseInfo(string line)
        {
            int depth = -1, multipv = 1, cp = 0, mateIn = 0;
            bool isMate = false;
            string firstMove = null;
            string[] t = line.Split(new char[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i < t.Length; i++)
            {
                switch (t[i])
                {
                    case "depth": if (i + 1 < t.Length) int.TryParse(t[i + 1], out depth); break;
                    case "multipv": if (i + 1 < t.Length) int.TryParse(t[i + 1], out multipv); break;
                    case "score":
                        if (i + 2 < t.Length)
                        {
                            if (t[i + 1] == "cp") int.TryParse(t[i + 2], out cp);
                            else if (t[i + 1] == "mate") { int.TryParse(t[i + 2], out mateIn); isMate = true; }
                        }
                        break;
                    case "pv":
                        if (i + 1 < t.Length) firstMove = t[i + 1];
                        break;
                }
            }
            if (depth < 0 || firstMove == null) return;

            Move mv;
            if (!Move.TryParse(firstMove, out mv)) return;

            int score = isMate ? (mateIn > 0 ? 10000 - mateIn * 100 : -10000 - mateIn * 100) : cp;

            lock (stateLock)
            {
                LastInfoDepth = depth;
                Dictionary<int, RootCandidate> d;
                if (!byDepth.TryGetValue(depth, out d)) { d = new Dictionary<int, RootCandidate>(); byDepth[depth] = d; }
                RootCandidate rc = new RootCandidate();
                rc.Move = mv;
                rc.Cp = score;
                rc.IsMate = isMate;
                rc.MateIn = mateIn;
                d[multipv] = rc;

                if (d.Count >= wantedMultiPv || d.Count >= 1 && d.ContainsKey(1))
                {
                    // 是否完整
                    bool complete = true;
                    for (int k = 1; k <= wantedMultiPv; k++) if (!d.ContainsKey(k)) { complete = false; break; }
                    Snapshot s = new Snapshot();
                    s.Depth = depth;
                    s.Complete = complete;
                    List<int> keys = new List<int>(d.Keys);
                    keys.Sort();
                    for (int i = 0; i < keys.Count; i++) s.Items.Add(d[keys[i]]);
                    if (complete) lastComplete = s;
                    if (bestPartial == null || s.Count > bestPartial.Count || (s.Count == bestPartial.Count && s.Depth > bestPartial.Depth))
                        bestPartial = s;
                }
            }

            // 只透传主变(multipv 1 / 无 multipv)的原始 info 行, 保留 depth/score/nodes/nps/hashfull/time/pv 等全部字段
            if (ForwardInfo && multipv <= 1)
            {
                Action<string> sink = InfoSink;
                if (sink != null)
                {
                    // 归一化成单主变格式(与引擎默认 MultiPV=1 输出一致): 去掉 " multipv 1 "
                    string fwd = (multipv == 1 && line.IndexOf(" multipv 1 ", StringComparison.Ordinal) >= 0)
                        ? line.Replace(" multipv 1 ", " ") : line;
                    try { sink(fwd); } catch { }
                }
            }
        }

        public void ResetSearch(int multiPv)
        {
            lock (stateLock)
            {
                wantedMultiPv = multiPv < 1 ? 1 : multiPv;
                byDepth.Clear();
                lastComplete = null;
                bestPartial = null;
                LastBestMove = "";
                LastInfoDepth = 0;
                bestMoveEvt.Reset();
                searching = true;
            }
        }

        public Snapshot TakeSnapshot()
        {
            lock (stateLock)
            {
                if (lastComplete != null) return lastComplete;
                return bestPartial;
            }
        }

        public bool IsReady(int timeoutMs)
        {
            readyEvt.Reset();
            Send("isready");
            return readyEvt.Wait(timeoutMs);
        }

        public string[] GetOptionLines()
        {
            lock (stateLock) { return OptionLines.ToArray(); }
        }

        public void SetOption(string name, string value)
        {
            if (value == null) Send("setoption name " + name);
            else Send("setoption name " + name + " value " + value);
        }

        public void NewGame() { Send("ucinewgame"); }

        public bool WaitBestMove(int timeoutMs) { return bestMoveEvt.Wait(timeoutMs); }

        /// 等待 bestmove, 同时监听取消事件(收到 stop 时立即返回 false, 由调用方决定是否给引擎短暂收尾时间)
        public bool WaitBestMove(int timeoutMs, WaitHandle cancel)
        {
            if (cancel == null) return bestMoveEvt.Wait(timeoutMs);
            if (timeoutMs < 0) timeoutMs = 0;
            try
            {
                int idx = WaitHandle.WaitAny(new WaitHandle[] { bestMoveEvt.WaitHandle, cancel }, timeoutMs);
                return idx == 0;
            }
            catch
            {
                return bestMoveEvt.Wait(timeoutMs);
            }
        }

        public bool Searching { get { return searching; } }

        public void StopSearch() { Send("stop"); }

        public void Shutdown()
        {
            try
            {
                if (alive) { Send("quit"); if (proc != null && !proc.WaitForExit(3000)) proc.Kill(); }
            }
            catch { }
            try { if (proc != null) proc.Dispose(); } catch { }
            alive = false;
        }
    }
}

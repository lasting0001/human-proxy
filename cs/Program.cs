// Program.cs - UCI 前端与主流程
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace HumanProxy
{
    /// 单轮 go 的搜索会话: 局面/历史快照 + 时限 + 延时预算 + stop 信号
    internal sealed class SearchSession
    {
        public long Id;
        public int GoStartTick;
        public int HardLimitMs;      // 棋软给出的硬时限(ms); 0 = 无时限(infinite/无时钟)
        public int DeadlineTick;     // 必须在此 tick 前写出 bestmove = GoStartTick + HardLimitMs - ReserveMs
        public bool HasDeadline;
        public int PlannedDelayMs;   // 本步计划的额外延时(固定基础+随机)
        public int AllowedDelayMs;   // 扣除搜索预算后可用的延时上限
        public Board Board;
        public List<Move> History;
        public GoParams Go;
        public string GoLine;
        public volatile bool StopRequested;
        public volatile bool Cancelled;
        public readonly ManualResetEventSlim StopEvt = new ManualResetEventSlim(false);
        public int Replied;

        public int DeadlineLeftMs()
        {
            if (!HasDeadline) return int.MaxValue;
            return DeadlineTick - Environment.TickCount;
        }
    }

    public static class Program
    {
        public const string AppName = "human-proxy";
        public const string Version = "0.1.4";

        // 距棋软硬时限保留的冗余(ms): 搜索+额外延时都必须在此之前收尾
        public const int TimeReserveMs = 300;
        // 内部再预留的收尾时间(ms): 引擎 movetime 计时粒度 + 决策 + 写管道
        public const int PlanGuardMs = 60;
        // 任何情况下至少留给引擎的搜索时间(ms)
        public const int MinSearchMs = 30;

        static ProxyConfig cfg;
        static OpeningBook book;
        static PriorModel prior;
        static UciEngine engine;
        static Decider decider;
        static Board board = Board.Start();
        static readonly List<Move> history = new List<Move>();
        static readonly object replyLock = new object();
        static Thread searchThread;
        static readonly object sessionLock = new object();
        static SearchSession currentSession;
        static long sessionSeq;
        static volatile bool quitting;
        static volatile bool engineAvailable;
        static int lastMultiPv = -1;
        static volatile string logPath = "";
        static string exeDirRoot = "";

        // ---- 原始标准流(避免 Console 流的阻塞读/句柄所有权问题) ----
        static IntPtr hIn = IntPtr.Zero;
        static IntPtr hOut = IntPtr.Zero;
        static IntPtr hErr = IntPtr.Zero;
        static bool stdinIsPipe;
        static bool verbose;
        static string protoEol = "\r\n";
        static bool firstChunkLogged;
        static bool bomChecked;
        static bool utf16le, utf16be;
        static readonly StringBuilder utf16Line = new StringBuilder();
        static readonly List<byte> pending8 = new List<byte>();
        static readonly List<byte> pending16 = new List<byte>();

        // ---- 握手状态 ----
        static volatile bool uciReplied;
        static long uciReplyTick;
        static volatile bool uciResendDone;
        static volatile bool postUciCommand;

        // ---- 异步初始化/引擎生命周期 ----
        static readonly ManualResetEventSlim initDone = new ManualResetEventSlim(false);
        static readonly object engineLock = new object();
        static readonly object optLock = new object();
        static readonly List<string> optionHistory = new List<string>();
        static int engineRestarts = 0;
        static volatile bool restartBusy;
        static volatile bool pendingRestart;
        static volatile bool pendingNewGame;

        // ---- 异步日志(协议线程零磁盘 I/O) ----
        static readonly object logLock = new object();
        static readonly object logFileLock = new object();
        static readonly Queue<string> logQueue = new Queue<string>();
        static Thread logThread;
        static bool logStop;

        static int Main(string[] args)
        {
            string exeDir = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);
            if (string.IsNullOrEmpty(exeDir)) exeDir = Environment.CurrentDirectory;
            exeDirRoot = exeDir;

            // 命令行诊断模式(这些模式使用控制台输出, 不进入 UCI 协议)
            for (int i = 0; i < args.Length; i++)
            {
                string a = args[i].ToLowerInvariant();
                if (a == "--version" || a == "-v") { Console.WriteLine(AppName + " " + Version); return 0; }
                if (a == "--selftest") return SelfTest.Run(exeDir);
                if (a == "--diag") return Diag(exeDir);
                if (a == "--calibrate")
                {
                    string file = (i + 1 < args.Length) ? args[i + 1] : Path.Combine(exeDir, "..", "data", "positions.txt");
                    int mt = (i + 2 < args.Length) ? int.Parse(args[i + 2]) : 300;
                    return Calibrate.Run(exeDir, file, mt);
                }
            }

            InitStdio();

            cfg = ProxyConfig.Load(Path.Combine(exeDir, "human-proxy.ini"));
            if (!string.IsNullOrEmpty(cfg.LogFile))
            {
                logPath = cfg.LogFile;
                if (!Path.IsPathRooted(logPath)) logPath = Path.Combine(exeDir, logPath);
            }
            StartLogger();

            // 相对路径按 exe 目录解析; 配置失效则回退到自动查找
            if (!string.IsNullOrEmpty(cfg.EnginePath) && !Path.IsPathRooted(cfg.EnginePath))
                cfg.EnginePath = Path.Combine(exeDir, cfg.EnginePath);
            if (string.IsNullOrEmpty(cfg.EnginePath) || !File.Exists(cfg.EnginePath))
            {
                string auto = FindEngine(exeDir);
                if (auto.Length > 0)
                {
                    if (!string.IsNullOrEmpty(cfg.EnginePath)) Log("configured engine missing, fallback: " + auto);
                    cfg.EnginePath = auto;
                }
            }
            Log("start: " + AppName + " " + Version + " eol=" + (protoEol == "\r\n" ? "crlf" : "lf")
                + " verbose=" + (verbose ? "1" : "0") + " pipe=" + (stdinIsPipe ? "1" : "0"));

            // 加载棋谱/先验、拉起内置引擎放到后台线程: 协议循环立即就绪
            Thread initThread = new Thread(InitWorker);
            initThread.IsBackground = true;
            initThread.Name = "proxy-init";
            initThread.Start();

            UciLoop();
            quitting = true;
            Shutdown();
            StopLogger();
            return 0;
        }

        // ================= 标准流 =================

        static bool IsTruthy(string s)
        {
            if (string.IsNullOrEmpty(s)) return false;
            s = s.Trim().ToLowerInvariant();
            return s == "1" || s == "true" || s == "on" || s == "yes";
        }

        static void InitStdio()
        {
            verbose = IsTruthy(Environment.GetEnvironmentVariable("HUMAN_PROXY_VERBOSE"))
                   || IsTruthy(Environment.GetEnvironmentVariable("HULAI_VERBOSE"));
            string e = Environment.GetEnvironmentVariable("HUMAN_PROXY_EOL");
            if (string.IsNullOrEmpty(e)) e = Environment.GetEnvironmentVariable("HULAI_EOL");
            e = (e ?? "").Trim().ToLowerInvariant();
            protoEol = (e == "lf" || e == "lf-only" || e == "unix") ? "\n" : "\r\n";

            IntPtr hi = Native.GetStdHandle(Native.STD_INPUT_HANDLE);
            IntPtr ho = Native.GetStdHandle(Native.STD_OUTPUT_HANDLE);
            IntPtr he = Native.GetStdHandle(Native.STD_ERROR_HANDLE);

            // 不把棋软的协议管道句柄继承给内置引擎
            Native.SetHandleInformation(hi, Native.HANDLE_FLAG_INHERIT, 0);
            Native.SetHandleInformation(ho, Native.HANDLE_FLAG_INHERIT, 0);
            Native.SetHandleInformation(he, Native.HANDLE_FLAG_INHERIT, 0);

            IntPtr cur = Native.GetCurrentProcess();
            IntPtr dup;
            // stdin 自己复制一份非继承句柄并轮询读取(见 UciLoop)
            hIn = Native.DuplicateHandle(cur, hi, cur, out dup, 0, false, Native.DUPLICATE_SAME_ACCESS) ? dup : hi;
            stdinIsPipe = Native.GetFileType(hIn) == Native.FILE_TYPE_PIPE;

            IntPtr outH = ho;
            if (Native.GetFileType(ho) == 0) outH = he; // stdout 无效时自动走 stderr
            hOut = Native.DuplicateHandle(cur, outH, cur, out dup, 0, false, Native.DUPLICATE_SAME_ACCESS) ? dup : outH;
            hErr = Native.DuplicateHandle(cur, he, cur, out dup, 0, false, Native.DUPLICATE_SAME_ACCESS) ? dup : he;
        }

        static bool WriteAll(IntPtr h, byte[] data)
        {
            if (h == IntPtr.Zero || data == null || data.Length == 0) return true;
            int off = 0;
            while (off < data.Length)
            {
                int len = Math.Min(data.Length - off, 32768);
                byte[] slice;
                if (off == 0 && len == data.Length) slice = data;
                else { slice = new byte[len]; Buffer.BlockCopy(data, off, slice, 0, len); }
                uint w;
                if (!Native.WriteFile(h, slice, (uint)slice.Length, out w, IntPtr.Zero) || w == 0) return false;
                off += (int)w;
            }
            return true;
        }

        static string HexOf(byte[] b, int n)
        {
            int lim = Math.Min(n, 64);
            StringBuilder sb = new StringBuilder(lim * 3);
            for (int i = 0; i < lim; i++) { if (i > 0) sb.Append(' '); sb.Append(b[i].ToString("x2")); }
            if (n > lim) sb.Append(" ...");
            return sb.ToString();
        }

        // ================= 日志 =================

        static void StartLogger()
        {
            if (logThread != null) return;
            logThread = new Thread(LogLoop);
            logThread.IsBackground = true;
            logThread.Name = "proxy-log";
            logThread.Start();
        }

        internal static void Log(string msg)
        {
            if (string.IsNullOrEmpty(logPath)) return;
            lock (logLock)
            {
                logQueue.Enqueue(DateTime.Now.ToString("HH:mm:ss.fff") + " " + msg);
                Monitor.Pulse(logLock);
            }
        }

        static void LogLoop()
        {
            while (true)
            {
                string[] batch = null;
                lock (logLock)
                {
                    while (logQueue.Count == 0 && !logStop) Monitor.Wait(logLock, 200);
                    if (logQueue.Count > 0) { batch = logQueue.ToArray(); logQueue.Clear(); }
                    else if (logStop) break;
                }
                if (batch == null) continue;
                string p = logPath;
                if (string.IsNullOrEmpty(p)) continue;
                try
                {
                    lock (logFileLock)
                    {
                        File.AppendAllText(p, string.Join(Environment.NewLine, batch) + Environment.NewLine, Encoding.UTF8);
                    }
                }
                catch { }
            }
        }

        static void FlushLog(int maxMs)
        {
            int t0 = Environment.TickCount;
            while (Environment.TickCount - t0 < maxMs)
            {
                lock (logLock) { if (logQueue.Count == 0) break; }
                Thread.Sleep(5);
            }
            Thread.Sleep(15);
        }

        static void StopLogger()
        {
            FlushLog(300);
            lock (logLock) { logStop = true; Monitor.PulseAll(logLock); }
            try { if (logThread != null) logThread.Join(400); } catch { }
        }

        internal static void Trace(string msg)
        {
            if (cfg != null && cfg.DecisionTrace) Log("decision " + msg);
        }

        // ================= 资源/引擎查找 =================

        static string FindEngine(string exeDir)
        {
            // 依次尝试: exe 目录 / 内置引擎 / 上一级 / 上一级\内置引擎 / 当前目录
            List<string> dirs = new List<string>();
            dirs.Add(exeDir);
            dirs.Add(Path.Combine(exeDir, "内置引擎"));
            try
            {
                DirectoryInfo up = Directory.GetParent(exeDir);
                if (up != null)
                {
                    dirs.Add(up.FullName);
                    dirs.Add(Path.Combine(up.FullName, "内置引擎"));
                }
            }
            catch { }
            dirs.Add(Environment.CurrentDirectory);
            for (int d = 0; d < dirs.Count; d++)
            {
                try
                {
                    if (!Directory.Exists(dirs[d])) continue;
                    string[] files = Directory.GetFiles(dirs[d], "Pikafish*.exe");
                    if (files.Length > 0) return files[0];
                }
                catch { }
            }
            return "";
        }

        static string ResolveEnginePath(string raw)
        {
            string v = (raw ?? "").Trim().Trim('"');
            if (v.Length == 0 || v == "<auto>")
            {
                string auto = FindEngine(exeDirRoot);
                return auto;
            }
            if (!Path.IsPathRooted(v)) v = Path.Combine(exeDirRoot, v);
            return v;
        }

        static string NormPathKey(string p)
        {
            if (string.IsNullOrEmpty(p)) return "";
            try { p = Path.GetFullPath(p); } catch { }
            return p.Replace('/', '\\').TrimEnd('\\').ToLowerInvariant();
        }

        static byte[] ReadEmbedded(string fileName)
        {
            Assembly asm = Assembly.GetExecutingAssembly();
            string[] names = asm.GetManifestResourceNames();
            for (int i = 0; i < names.Length; i++)
            {
                if (names[i].EndsWith(fileName, StringComparison.OrdinalIgnoreCase))
                {
                    using (Stream s = asm.GetManifestResourceStream(names[i]))
                    {
                        if (s == null) continue;
                        MemoryStream ms = new MemoryStream();
                        byte[] buf = new byte[8192];
                        int n;
                        while ((n = s.Read(buf, 0, buf.Length)) > 0) ms.Write(buf, 0, n);
                        return ms.ToArray();
                    }
                }
            }
            return null;
        }

        static OpeningBook LoadBook(string exeDir)
        {
            byte[] raw = null;
            if (cfg.PreferExternalData)
            {
                string ext = Path.Combine(exeDir, "book.bin");
                if (File.Exists(ext)) { try { raw = File.ReadAllBytes(ext); } catch { } }
            }
            if (raw == null) raw = ReadEmbedded("book.bin");
            if (raw == null) return null;
            OpeningBook b = OpeningBook.Load(raw);
            if (b == null) Log("book load failed (bad format)");
            return b;
        }

        static PriorModel LoadPrior(string exeDir)
        {
            string text = null;
            if (cfg.PreferExternalData)
            {
                string ext = Path.Combine(exeDir, "prior.txt");
                if (File.Exists(ext)) { try { text = File.ReadAllText(ext, Encoding.UTF8); } catch { } }
            }
            if (text == null)
            {
                byte[] raw = ReadEmbedded("prior.txt");
                if (raw != null) text = Encoding.UTF8.GetString(raw);
            }
            return PriorModel.Load(text);
        }

        // ================= 初始化 / 引擎生命周期 =================

        static void InitWorker()
        {
            try
            {
                book = LoadBook(exeDirRoot);
                prior = LoadPrior(exeDirRoot);
                Random rng = cfg.RandomSeed != 0 ? new Random(cfg.RandomSeed) : new Random(Environment.TickCount);
                decider = new Decider(cfg, book, prior, rng);
                lock (engineLock)
                {
                    if (engine == null)
                    {
                        engine = new UciEngine();
                        engine.Log = delegate(string s) { Log("engine: " + s); };
                        engineAvailable = StartEngineCoreLocked();
                        lastMultiPv = -1;
                        if (engineAvailable) ReplayOptionsLocked();
                    }
                }
                Log(string.Format("startup: book={0} prior={1} engine={2} path={3}",
                    book != null ? "ok(" + book.Count + ")" : "none",
                    prior.Loaded ? "ok" : "fallback",
                    engineAvailable ? "ok" : "none", cfg.EnginePath));
            }
            catch (Exception ex)
            {
                Log("init failed: " + ex);
            }
            finally
            {
                initDone.Set();
            }
        }

        /// 调用方需持有 engineLock
        static bool StartEngineCoreLocked()
        {
            if (engine == null) return false;
            string path = cfg.EnginePath;
            if (string.IsNullOrEmpty(path) || !File.Exists(path))
            {
                Log("engine not found: " + path);
                return false;
            }
            bool ok = engine.Start(path, cfg.StartTimeoutMs);
            if (ok)
            {
                // 代理不支持 pondering, 强制关闭, 避免引擎等待 ponderhit 挂死
                engine.SetOption("Ponder", "false");
                int wait = Math.Min(800, cfg.StartTimeoutMs);
                if (!engine.IsReady(wait)) Log("engine initial isready wait " + wait + "ms timeout (continue)");
            }
            else Log("engine start failed: " + path);
            return ok;
        }

        /// 调用方需持有 engineLock
        static void ReplayOptionsLocked()
        {
            if (engine == null || !engine.Alive) return;
            string[] lines;
            lock (optLock) { lines = optionHistory.ToArray(); }
            for (int i = 0; i < lines.Length; i++) engine.Send(lines[i]);
            if (pendingNewGame) { engine.NewGame(); pendingNewGame = false; }
        }

        static void RestartEngineAsync(string reason)
        {
            Log("engine restart scheduled: " + reason);
            if (restartBusy) { pendingRestart = true; return; }
            restartBusy = true;
            Thread t = new Thread(delegate()
            {
                try
                {
                    do
                    {
                        pendingRestart = false;
                        lock (engineLock)
                        {
                            try { if (engine != null) engine.Shutdown(); } catch { }
                            engine = new UciEngine();
                            engine.Log = delegate(string s) { Log("engine: " + s); };
                            engineAvailable = StartEngineCoreLocked();
                            lastMultiPv = -1;
                            if (engineAvailable) ReplayOptionsLocked();
                            Log("engine restart -> " + engineAvailable + " path=" + cfg.EnginePath);
                        }
                    } while (pendingRestart);
                }
                finally { restartBusy = false; }
            });
            t.IsBackground = true;
            t.Name = "proxy-engine-restart";
            t.Start();
        }

        static bool EngineUsable()
        {
            UciEngine e = engine;
            return engineAvailable && e != null && e.Alive;
        }

        /// 引擎存活保障: 崩溃后自动重启(最多 3 次)
        static bool EnsureEngine()
        {
            if (EngineUsable()) return true;
            initDone.Wait();
            lock (engineLock)
            {
                if (engine != null && engine.Alive) { engineAvailable = true; return true; }
                if (engineRestarts >= 3) { engineAvailable = false; return false; }
                engineRestarts++;
                try
                {
                    if (engine != null) { try { engine.Shutdown(); } catch { } }
                    engine = new UciEngine();
                    engine.Log = delegate(string s) { Log("engine: " + s); };
                    engineAvailable = StartEngineCoreLocked();
                    lastMultiPv = -1;
                    if (engineAvailable) ReplayOptionsLocked();
                    Log("engine restart #" + engineRestarts + " -> " + engineAvailable);
                    return engineAvailable;
                }
                catch (Exception ex)
                {
                    Log("engine restart failed: " + ex.Message);
                    engineAvailable = false;
                    return false;
                }
            }
        }

        // ================= UCI 输出 =================

        static void Write(string line)
        {
            lock (replyLock)
            {
                string norm = line.Replace("\r", "").Replace("\n", protoEol);
                byte[] b = Encoding.UTF8.GetBytes(norm + protoEol);
                if (!WriteAll(hOut, b)) Log("stdout write failed");
                if (verbose)
                {
                    WriteAll(hErr, b);
                    Log("<< " + line.Replace("\r", "").Replace("\n", " | "));
                }
            }
        }

        static void AppendOptionLines(StringBuilder sb, string lines, string eol)
        {
            if (string.IsNullOrEmpty(lines)) return;
            string[] parts = lines.Replace("\r", "").Split('\n');
            for (int i = 0; i < parts.Length; i++)
            {
                if (parts[i].Length == 0) continue;
                sb.Append(parts[i]).Append(eol);
            }
        }

        static void WriteUciResponse(string eol)
        {
            StringBuilder sb = new StringBuilder();
            sb.Append("id name ").Append(AppName).Append(' ').Append(Version).Append(eol);
            sb.Append("id author human-proxy project").Append(eol);
            AppendOptionLines(sb, cfg.OwnOptionLines(), eol);
            UciEngine e = engine;
            if (engineAvailable && e != null && e.Alive)
            {
                string[] parts = e.GetOptionLines();
                for (int i = 0; i < parts.Length; i++)
                {
                    if (parts[i].IndexOf("name MultiPV") > 0) continue; // 由代理接管
                    sb.Append(parts[i]).Append(eol);
                }
            }
            sb.Append("uciok").Append(eol);
            lock (replyLock)
            {
                byte[] b = Encoding.UTF8.GetBytes(sb.ToString());
                if (!WriteAll(hOut, b)) Log("stdout write failed (uci)");
                if (verbose) { WriteAll(hErr, b); Log("<< uciok (eol=" + eol.Replace("\r", "\\r").Replace("\n", "\\n") + ")"); }
            }
        }

        // ================= UCI 输入 =================

        static string DecodeLine(byte[] data, int len)
        {
            if (len <= 0) return "";
            string s;
            try { s = new UTF8Encoding(false, true).GetString(data, 0, len); }
            catch
            {
                try { s = Encoding.Default.GetString(data, 0, len); }
                catch { s = Encoding.UTF8.GetString(data, 0, len); }
            }
            if (s.IndexOf('\0') >= 0) s = s.Replace("\0", "");
            return s;
        }

        static void HandleLine(string line)
        {
            line = line.Trim().TrimStart('\uFEFF').Trim();
            if (line.Length == 0) return;
            string[] tok = line.Split(new char[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            if (tok.Length == 0) return;
            string cmd = tok[0];

            if (uciReplied) { if (cmd == "uci") postUciCommand = false; else postUciCommand = true; }
            if (verbose) Log(">> " + line);

            try
            {
                switch (cmd)
                {
                    case "uci": OnUci(); break;
                    case "isready": OnIsReady(); break;
                    case "setoption": OnSetOption(line); break;
                    case "ucinewgame": OnNewGame(); break;
                    case "position": OnPosition(line, tok); break;
                    case "go": OnGo(line, tok); break;
                    case "stop": OnStop(); break;
                    case "ponderhit": OnStop(); break;
                    case "quit": quitting = true; break;
                    case "debug": break;
                    case "register": break;
                    default: Log("ignore unknown command: " + cmd); break;
                }
            }
            catch (Exception ex)
            {
                Log("command error (" + cmd + "): " + ex.Message);
                if (cmd == "isready") Write("readyok");
            }
        }

        static void FeedBytes(byte[] buf, int n)
        {
            int off = 0;
            if (!bomChecked)
            {
                if (n >= 3 && buf[0] == 0xEF && buf[1] == 0xBB && buf[2] == 0xBF) { off = 3; bomChecked = true; }
                else if (n >= 2 && buf[0] == 0xFF && buf[1] == 0xFE) { utf16le = true; off = 2; bomChecked = true; }
                else if (n >= 2 && buf[0] == 0xFE && buf[1] == 0xFF) { utf16be = true; off = 2; bomChecked = true; }
                else if (n >= 4 && buf[0] != 0 && buf[1] == 0 && buf[2] != 0 && buf[3] == 0) { utf16le = true; bomChecked = true; }
                else if (n >= 4 && buf[0] == 0 && buf[1] != 0 && buf[2] == 0 && buf[3] != 0) { utf16be = true; bomChecked = true; }
                else if (n >= 2) bomChecked = true;
            }
            if (utf16le || utf16be)
            {
                for (int i = off; i < n; i++) pending16.Add(buf[i]);
                while (pending16.Count >= 2)
                {
                    int u = utf16le ? (pending16[0] | (pending16[1] << 8)) : ((pending16[0] << 8) | pending16[1]);
                    pending16.RemoveRange(0, 2);
                    if (u == '\n' || u == '\r')
                    {
                        if (utf16Line.Length > 0) { string ln = utf16Line.ToString(); utf16Line.Length = 0; HandleLine(ln); }
                    }
                    else if (u != 0xFEFF) utf16Line.Append((char)u);
                }
                return;
            }
            for (int i = off; i < n; i++)
            {
                byte b = buf[i];
                if (b == 0x0A || b == 0x0D)
                {
                    if (pending8.Count > 0)
                    {
                        byte[] lineBytes = pending8.ToArray();
                        pending8.Clear();
                        HandleLine(DecodeLine(lineBytes, lineBytes.Length));
                    }
                }
                else pending8.Add(b);
            }
        }

        static void FlushPendingInput()
        {
            if (pending8.Count > 0)
            {
                byte[] lineBytes = pending8.ToArray();
                pending8.Clear();
                HandleLine(DecodeLine(lineBytes, lineBytes.Length));
            }
            if (utf16Line.Length > 0)
            {
                string ln = utf16Line.ToString();
                utf16Line.Length = 0;
                HandleLine(ln);
            }
        }

        static void UciLoop()
        {
            if (!stdinIsPipe)
            {
                // 交互式控制台兜底(棋软走的是管道分支)
                string ln;
                while (!quitting && (ln = Console.In.ReadLine()) != null) HandleLine(ln);
                return;
            }

            byte[] rbuf = new byte[4096];
            long lastInputTick = Environment.TickCount;
            bool hadInput = false;
            while (!quitting)
            {
                uint avail = 0;
                bool ok = Native.PeekNamedPipe(hIn, IntPtr.Zero, 0, IntPtr.Zero, out avail, IntPtr.Zero);
                if (!ok)
                {
                    int err = Marshal.GetLastWin32Error();
                    Log("stdin peek failed err=" + err);
                    break;
                }
                if (avail > 0)
                {
                    int want = (int)Math.Min(avail, (uint)rbuf.Length);
                    uint got = 0;
                    if (!Native.ReadFile(hIn, rbuf, (uint)want, out got, IntPtr.Zero) || got == 0)
                    {
                        Log("stdin closed");
                        break;
                    }
                    if (!firstChunkLogged)
                    {
                        firstChunkLogged = true;
                        Log("stdin first bytes hex=" + HexOf(rbuf, (int)got) + " len=" + got);
                    }
                    lastInputTick = Environment.TickCount;
                    hadInput = true;
                    FeedBytes(rbuf, (int)got);
                    continue;
                }

                // 没有新字节: 处理无换行结尾的残留命令
                if (hadInput && Environment.TickCount - lastInputTick >= 40 && (pending8.Count > 0 || utf16Line.Length > 0))
                    FlushPendingInput();

                // 握手 2s 未收到任何后续命令: 用另一种行尾重发一次 uci 响应
                if (uciReplied && !uciResendDone && !postUciCommand && Environment.TickCount - uciReplyTick >= 2000)
                {
                    uciResendDone = true;
                    string alt = protoEol == "\r\n" ? "\n" : "\r\n";
                    Log("handshake: no command 2000ms after uciok, resend with " + (alt == "\r\n" ? "crlf" : "lf"));
                    WriteUciResponse(alt);
                }
                Thread.Sleep(5);
            }
            FlushPendingInput();
        }

        static void OnUci()
        {
            bool ready = initDone.IsSet || initDone.Wait(1500);
            if (!ready) Log("uci: init not finished within 1500ms, reply early");
            WriteUciResponse(protoEol);
            uciReplied = true;
            uciResendDone = false;
            postUciCommand = false;
            uciReplyTick = Environment.TickCount;
        }

        static void OnIsReady()
        {
            // 初始化最多等 0.8s(远小于棋软 3s 超时); 引擎后端起没起都先回 readyok
            if (!initDone.IsSet)
            {
                if (!initDone.Wait(800)) Log("isready: init still running after 800ms, reply readyok anyway");
            }
            Write("readyok");
        }

        static void OnNewGame()
        {
            history.Clear();
            board = Board.Start();
            UciEngine e = engine;
            if (EngineUsable()) e.NewGame();
            else { pendingNewGame = true; Log("ucinewgame queued (engine not ready)"); }
        }

        static void OnSetOption(string line)
        {
            int nameIdx = line.IndexOf("name ", StringComparison.OrdinalIgnoreCase);
            if (nameIdx < 0) return;
            string rest = line.Substring(nameIdx + 5);
            int valIdx = -1;
            for (int i = 0; i + 6 <= rest.Length; i++)
            {
                if (string.Compare(rest, i, " value", 0, 6, true) == 0 && (i + 6 == rest.Length || rest[i + 6] == ' '))
                { valIdx = i; break; }
            }
            string name, value;
            if (valIdx >= 0)
            {
                name = rest.Substring(0, valIdx).Trim();
                value = (valIdx + 6 >= rest.Length) ? "" : rest.Substring(valIdx + 7).Trim();
            }
            else { name = rest.Trim(); value = null; }

            bool isOwn = false;
            for (int i = 0; i < ProxyConfig.OwnOptionNames.Length; i++) if (ProxyConfig.OwnOptionNames[i] == name) { isOwn = true; break; }
            if (isOwn)
            {
                string oldPathKey = NormPathKey(cfg.EnginePath);
                string err;
                if (cfg.TrySetOwn(name, value, out err))
                {
                    if (name == "HumanLogFile")
                    {
                        logPath = cfg.LogFile;
                        if (logPath.Length > 0 && !Path.IsPathRooted(logPath)) logPath = Path.Combine(exeDirRoot, logPath);
                    }
                    if (name == "HumanEnginePath")
                    {
                        string resolved = ResolveEnginePath(cfg.EnginePath);
                        cfg.EnginePath = resolved;
                        if (NormPathKey(resolved) != oldPathKey)
                            RestartEngineAsync("HumanEnginePath -> " + resolved);
                    }
                    Log("setoption own: " + name + "=" + value);
                    if (cfg.PersistOptions && name != "HumanLogFile" && name != "HumanEnginePath") cfg.SaveOwn(cfg.IniPath);
                }
                else Log("setoption own failed: " + name + " " + err);
                return;
            }

            string sendLine = (value == null) ? ("setoption name " + name) : ("setoption name " + name + " value " + value);
            lock (optLock) { optionHistory.Add(sendLine); }
            UciEngine e = engine;
            if (EngineUsable()) e.Send(sendLine);
            else Log("setoption queued: " + sendLine);
        }

        static void OnPosition(string line, string[] tok)
        {
            Board b = null;
            bool fenOk = true;
            int idx = 1;
            if (idx < tok.Length && tok[idx] == "startpos")
            {
                b = Board.Start();
                idx++;
            }
            else if (idx < tok.Length && tok[idx] == "fen")
            {
                StringBuilder sb = new StringBuilder();
                idx++;
                while (idx < tok.Length && tok[idx] != "moves") { if (sb.Length > 0) sb.Append(' '); sb.Append(tok[idx]); idx++; }
                b = Board.FromFen(sb.ToString());
                if (b == null) { Log("bad fen (not forwarded): " + sb); fenOk = false; b = board.Clone(); }
            }
            else
            {
                b = board.Clone();
            }

            List<Move> hist = new List<Move>();
            if (idx < tok.Length && tok[idx] == "moves")
            {
                idx++;
                for (; idx < tok.Length; idx++)
                {
                    Move m;
                    if (!Move.TryParse(tok[idx], out m)) { Log("bad move token: " + tok[idx]); break; }
                    if (!Board.IsLegal(b, m)) { Log("illegal move in position chain: " + tok[idx]); break; }
                    b.Make(m);
                    hist.Add(m);
                }
            }
            board = b;
            history.Clear();
            history.AddRange(hist);
            UciEngine e = engine;
            if (EngineUsable())
            {
                // 坏 FEN 不原样转发给引擎(否则 Pikafish 会因非法 FEN 直接退出)
                if (fenOk) e.Send(line);
                else e.Send("position fen " + b.ToFen());
            }
        }

        static void OnGo(string line, string[] tok)
        {
            GoParams go = GoParams.Parse(tok);
            int goStart = Environment.TickCount;
            // 快照当前局面/历史: 旧搜索线程收尾或 GUI 早到的 position 不会影响本轮决策
            Board snapBoard = board.Clone();
            List<Move> snapHist = new List<Move>(history);

            // 搜索中再次收到 go: 视为对上一轮的隐式 stop, 先让旧线程立即出招收尾, 保证两条 bestmove 顺序
            SearchSession old = currentSession;
            Thread oldThread = searchThread;
            if (old != null) RequestStop(old, true);
            if (oldThread != null && oldThread.IsAlive)
            {
                if (!oldThread.Join(500))
                {
                    if (old != null) old.Cancelled = true;
                    Log("previous search still alive after 500ms, suppress its late reply");
                }
            }

            // 硬时限: movetime 优先, 否则取行棋方剩余时钟; infinite 不设时限(由 stop 结束)
            int hardLimit = 0;
            if (!go.Infinite)
            {
                if (go.MoveTime > 0) hardLimit = go.MoveTime;
                else
                {
                    int remain = snapBoard.Side == 0 ? go.WTime : go.BTime;
                    if (go.WTime >= 0 || go.BTime >= 0)
                    {
                        // 时钟模式(即使剩余为 0 也按 1ms 处理): 避免把 0 时钟原样传给引擎导致其无限思考
                        if (remain < 1) remain = 1;
                        hardLimit = remain;
                    }
                }
            }

            SearchSession s = new SearchSession();
            s.Id = Interlocked.Increment(ref sessionSeq);
            s.GoStartTick = goStart;
            s.HardLimitMs = hardLimit;
            s.HasDeadline = hardLimit > 0;
            if (s.HasDeadline) s.DeadlineTick = goStart + hardLimit - TimeReserveMs - PlanGuardMs;
            s.PlannedDelayMs = (cfg != null ? cfg.ResponseDelayMs : 0) + NextExtraDelayMs();
            s.AllowedDelayMs = s.PlannedDelayMs;
            s.Board = snapBoard;
            s.History = snapHist;
            s.Go = go;
            s.GoLine = line;
            lock (sessionLock) { currentSession = s; }

            Thread t = new Thread(delegate()
            {
                try
                {
                    initDone.Wait();
                    if (s.StopRequested || s.Cancelled) { FallbackReply(s, "stopped-before-search"); return; }
                    if (cfg.Passthrough || !EngineUsable()) PassthroughSearch(s);
                    else HumanSearch(s);
                }
                catch (Exception ex)
                {
                    Log("search error: " + ex);
                    try { FallbackReply(s, "search-error"); } catch { }
                }
                finally
                {
                    try { s.StopEvt.Dispose(); } catch { }
                }
            });
            t.IsBackground = true;
            t.Name = "proxy-search-" + s.Id;
            searchThread = t;
            t.Start();
        }

        static void OnStop()
        {
            SearchSession s = currentSession;
            if (s == null) return;
            RequestStop(s, true);
        }

        static void RequestStop(SearchSession s, bool sendEngineStop)
        {
            if (s == null) return;
            s.StopRequested = true;
            try { s.StopEvt.Set(); } catch { }
            if (sendEngineStop)
            {
                UciEngine e = engine;
                if (EngineUsable()) e.StopSearch();
            }
        }

        // ---- 出招随机延时(v0.1.3) ----
        static readonly object delayLock = new object();
        static Random delayRng;

        static int NextExtraDelayMs()
        {
            int lo = cfg.DelayLo, hi = cfg.DelayHi;
            if (hi <= 0) return 0;
            lock (delayLock)
            {
                if (delayRng == null)
                    delayRng = cfg.RandomSeed != 0
                        ? new Random(cfg.RandomSeed ^ 0x5F3759DF)
                        : new Random(Environment.TickCount ^ (int)DateTime.Now.Ticks);
                if (hi <= lo) return lo;
                return lo + delayRng.Next(hi - lo + 1);
            }
        }

        static void SleepDelay(SearchSession s, int ms)
        {
            int end = Environment.TickCount + ms;
            while (!quitting && !s.StopRequested && !s.Cancelled)
            {
                int left = end - Environment.TickCount;
                if (left <= 0) break;
                Thread.Sleep(left > 20 ? 20 : left);
            }
        }

        /// 本步延时上限: 总耗时(搜索+延时)不超过棋软时限-300ms; stop 立即取消延时
        static int EffectiveDelayMs(SearchSession s, out bool cappedByDeadline)
        {
            cappedByDeadline = false;
            int delay = s.PlannedDelayMs;
            if (delay <= 0) return 0;
            if (s.StopRequested) return 0;
            int allowed = s.AllowedDelayMs;
            if (allowed < 0) allowed = 0;
            if (delay > allowed) delay = allowed;
            if (delay > 0 && s.HasDeadline)
            {
                int left = s.DeadlineTick - Environment.TickCount;
                if (left < delay) { delay = left; cappedByDeadline = true; }
            }
            if (delay < 0) delay = 0;
            return delay;
        }

        static void Reply(SearchSession s, Move m, string mode)
        {
            if (s == null) return;
            if (s.Cancelled) { Trace("suppressed reply mode=" + mode); return; }
            if (Interlocked.Exchange(ref s.Replied, 1) != 0) return; // 每轮 go 只回一条 bestmove
            bool capped;
            int delay = EffectiveDelayMs(s, out capped);
            if (cfg != null && cfg.DecisionTrace)
            {
                if (delay > 0)
                    Trace("delay " + delay + "ms (base=" + cfg.ResponseDelayMs + " planned=" + s.PlannedDelayMs
                        + " allowed=" + s.AllowedDelayMs + (capped ? " capped" : "") + ")");
                else if (s.PlannedDelayMs > 0)
                    Trace("delay 0ms (planned=" + s.PlannedDelayMs + " allowed=" + s.AllowedDelayMs
                        + (s.StopRequested ? " stopped" : (s.HasDeadline ? " deadline" : "")) + ")");
            }
            if (delay > 0) SleepDelay(s, delay);
            if (s.Cancelled) return;
            string text = "bestmove " + (m.IsNull ? "0000" : m.ToString());
            Write(text);
            Trace("reply " + text + " mode=" + mode);
        }

        /// 内置引擎搜索深度上限: EngineDepth>0 时给 go 行追加 depth N(取 EngineDepth 与棋软 go depth 的较小值)
        static string ApplyDepthLimit(string cmd, GoParams go)
        {
            if (cmd == null || cfg == null || cfg.EngineDepth <= 0) return cmd;
            if (go != null && go.Infinite) return cmd; // go infinite 必须以 stop 结束, 不能靠 depth 提前收尾
            int d = cfg.EngineDepth;
            if (go != null && go.Depth > 0 && go.Depth < d) d = go.Depth;
            string[] parts = cmd.Split(new char[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            StringBuilder sb = new StringBuilder();
            for (int i = 0; i < parts.Length; i++)
            {
                if (parts[i] == "depth") { i++; continue; }
                if (sb.Length > 0) sb.Append(' ');
                sb.Append(parts[i]);
            }
            sb.Append(" depth ").Append(d.ToString(CultureInfo.InvariantCulture));
            return sb.ToString();
        }

        // 思考过程 info 透传: 引擎搜索期间的 info(depth/score/pv/...) 原样转给棋软
        // ticket 防串轮: 旧搜索线程收尾时不会关掉新搜索的透传, 也不会把旧 info 写给棋软
        static long infoTicketSeq;
        static long InfoForwardOn(UciEngine e)
        {
            long ticket = Interlocked.Increment(ref infoTicketSeq);
            if (e == null) return ticket;
            e.InfoSink = delegate(string s)
            {
                if (e.ForwardInfo && e.InfoToken == ticket) Write(s);
            };
            e.InfoToken = ticket;
            e.ForwardInfo = true;
            return ticket;
        }

        static void InfoForwardOff(UciEngine e, long ticket)
        {
            if (e == null) return;
            if (e.InfoToken == ticket) e.ForwardInfo = false;
        }

        /// 改写 go 命令里的某个键值(如 movetime), 其余字段保持原样
        static string SetGoOption(string cmd, string key, int value)
        {
            if (cmd == null) return cmd;
            string[] parts = cmd.Split(new char[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            StringBuilder sb = new StringBuilder();
            bool replaced = false;
            for (int i = 0; i < parts.Length; i++)
            {
                if (parts[i] == key)
                {
                    if (sb.Length > 0) sb.Append(' ');
                    sb.Append(key).Append(' ').Append(value.ToString(CultureInfo.InvariantCulture));
                    if (i + 1 < parts.Length) i++;
                    replaced = true;
                    continue;
                }
                if (sb.Length > 0) sb.Append(' ');
                sb.Append(parts[i]);
            }
            if (!replaced)
            {
                if (sb.Length > 0) sb.Append(' ');
                sb.Append(key).Append(' ').Append(value.ToString(CultureInfo.InvariantCulture));
            }
            return sb.ToString();
        }

        /// 拟人/直通共用: 在时限内把总预算拆成 [搜索预算, 延时预算], 保证 搜索+延时 <= 时限-300ms
        /// 返回搜索预算(ms); totalBudget 为拟人模式 TimeManager 结果(<=0 表示无限/深度模式不拆分)
        static int PlanBudget(SearchSession s, int totalBudget, out int allowedDelay)
        {
            int delayWant = s.PlannedDelayMs;
            if (totalBudget > 0)
            {
                int budget = totalBudget;
                if (s.HasDeadline)
                {
                    int left = s.DeadlineLeftMs();
                    if (left < budget) budget = left;
                }
                if (budget < MinSearchMs) budget = MinSearchMs;
                int searchBudget = budget - delayWant;
                if (searchBudget < MinSearchMs) searchBudget = MinSearchMs;
                int delayAllowed = budget - searchBudget;
                if (delayAllowed < 0) delayAllowed = 0;
                if (delayAllowed > delayWant) delayAllowed = delayWant;
                allowedDelay = delayAllowed;
                return searchBudget;
            }
            // 无限/深度模式: 不拆搜索预算, 延时仍受硬时限约束(Reply 中按 deadline 截断)
            allowedDelay = delayWant;
            return 0;
        }

        /// 引擎等待: 监听 stop 事件, stop 后给引擎短暂收尾时间再取快照
        static bool WaitEngineBestMove(UciEngine e, SearchSession s, int waitMs)
        {
            bool ok = e.WaitBestMove(waitMs, s.StopEvt.WaitHandle);
            if (ok) return true;
            if (s.StopRequested)
            {
                // stop 已由协议线程发给引擎; 最多再等 200ms 让引擎吐出 bestmove/最新快照
                ok = e.WaitBestMove(200);
                if (!ok)
                {
                    // 兜底: stop 可能早于 go 到达引擎而被忽略, 这里补发一次
                    e.StopSearch();
                    ok = e.WaitBestMove(300);
                }
                return ok;
            }
            e.StopSearch();
            return e.WaitBestMove(300);
        }

        /// 直通模式: 引擎说什么就是什么
        static void PassthroughSearch(SearchSession s)
        {
            Board b = s.Board;
            GoParams go = s.Go;
            if (s.StopRequested || s.Cancelled) { FallbackReply(s, "stopped"); return; }
            EnsureEngine();
            if (!EngineUsable())
            {
                FallbackReply(s, "passthrough-nogine");
                return;
            }
            if (s.StopRequested || s.Cancelled) { FallbackReply(s, "stopped"); return; }
            UciEngine e = engine;
            e.ResetSearch(1);
            if (lastMultiPv != 1) { e.SetOption("MultiPV", "1"); lastMultiPv = 1; }
            string cmd = s.GoLine;
            int guardMs = 0;
            bool clockGiven = go.WTime >= 0 || go.BTime >= 0;
            if (go.MoveTime > 0) guardMs = go.MoveTime + 3000;
            else if (clockGiven) guardMs = 60000;
            else if (go.Depth > 0 || go.Nodes > 0) guardMs = 30000;
            if (go.Depth > 0 || go.Nodes > 0) cmd = s.GoLine + " movetime 30000";
            if (go.MoveTime > 0 && s.HasDeadline && !go.Infinite)
            {
                // movetime 直通: 同样为额外延时留出预算并保持 300ms 冗余
                int total = s.DeadlineLeftMs();
                if (total < MinSearchMs) total = MinSearchMs;
                int allowedDelay;
                int searchBudget = PlanBudget(s, total, out allowedDelay);
                s.AllowedDelayMs = allowedDelay;
                cmd = SetGoOption(cmd, "movetime", searchBudget);
                int maxWait = Math.Max(MinSearchMs + 150, s.DeadlineLeftMs() + 150);
                guardMs = Math.Min(searchBudget + 3000, maxWait);
            }
            else
            {
                s.AllowedDelayMs = s.PlannedDelayMs;
                if (!go.Infinite && go.MoveTime <= 0 && clockGiven)
                {
                    // 时钟直通: 给行棋方时钟扣除计划延时(至少留 1ms), 让引擎用时规划为延时腾出空间;
                    // 等待上限跟随硬时限, 防止引擎超时拖死棋软
                    int side = b.Side;
                    int remain = side == 0 ? go.WTime : go.BTime;
                    if (remain < 0) remain = 0;
                    int reduced = remain - s.PlannedDelayMs;
                    if (reduced < 1) reduced = 1;
                    cmd = SetGoOption(cmd, side == 0 ? "wtime" : "btime", reduced);
                    guardMs = s.HasDeadline ? Math.Max(MinSearchMs, s.DeadlineLeftMs() + 150) : 1000;
                }
            }
            cmd = ApplyDepthLimit(cmd, go);
            long infoTicket = InfoForwardOn(e);
            bool ok;
            try
            {
                e.Send("position fen " + b.ToFen());
                e.Send(cmd);
                ok = WaitEngineBestMove(e, s, guardMs > 0 ? guardMs : 3600000);
            }
            finally { InfoForwardOff(e, infoTicket); }
            string bm = e.LastBestMove;
            Move m;
            if (ok && Move.TryParse(bm, out m) && Board.IsLegal(b, m)) Reply(s, m, "passthrough");
            else FallbackReply(s, "passthrough-timeout");
        }

        static void HumanSearch(SearchSession s)
        {
            Board b = s.Board;
            GoParams go = s.Go;
            List<Move> legal = b.LegalMoves();
            if (legal.Count == 0) { Reply(s, Move.Null, "nomoves"); return; }
            if (s.StopRequested || s.Cancelled) { FallbackReply(s, "stopped"); return; }

            EnsureEngine();
            if (!EngineUsable())
            {
                FallbackReply(s, "human-nogine");
                return;
            }
            if (s.StopRequested || s.Cancelled) { FallbackReply(s, "stopped"); return; }
            UciEngine e = engine;
            int K = cfg.MultiPv;
            e.ResetSearch(K);
            if (lastMultiPv != K) { e.SetOption("MultiPV", K.ToString(CultureInfo.InvariantCulture)); lastMultiPv = K; }

            int budget = TimeManager.Compute(go, b.Side, legal.Count, cfg.MoveOverhead, cfg.TimeJitter, decider.Rng);
            // 时钟已耗尽(remain<=0)时 TimeManager 返回 0: 不能把 0 时钟原样传给引擎, 改为极速出招
            if (budget <= 0 && !go.Infinite && (go.WTime >= 0 || go.BTime >= 0)) budget = MinSearchMs;
            string cmd;
            int waitMs;
            if (budget > 0)
            {
                int allowedDelay;
                budget = PlanBudget(s, budget, out allowedDelay);
                s.AllowedDelayMs = allowedDelay;
                cmd = "go movetime " + budget.ToString(CultureInfo.InvariantCulture);
                waitMs = budget + 2500;
                if (s.HasDeadline)
                {
                    int maxWait = Math.Max(MinSearchMs + 150, s.DeadlineLeftMs() + 150);
                    if (waitMs > maxWait) waitMs = maxWait;
                }
            }
            else
            {
                cmd = s.GoLine;
                if (go.Depth > 0 || go.Nodes > 0) cmd = s.GoLine + " movetime 30000";
                waitMs = 3600000;
                s.AllowedDelayMs = s.PlannedDelayMs;
            }
            cmd = ApplyDepthLimit(cmd, go);
            // 每次搜索前同步当前局面, 避免 position 早到/重启后丢失
            long infoTicket = InfoForwardOn(e);
            bool ok;
            try
            {
                e.Send("position fen " + b.ToFen());
                e.Send(cmd);
                ok = WaitEngineBestMove(e, s, waitMs);
            }
            finally { InfoForwardOff(e, infoTicket); }

            Snapshot snap = e.TakeSnapshot();
            Decision d = decider.Decide(b, snap, s.History, legal);
            if (d == null)
            {
                Move fb;
                if (Move.TryParse(e.LastBestMove, out fb) && Board.IsLegal(b, fb)) Reply(s, fb, "engine-fallback");
                else Reply(s, legal[0], "legal-fallback");
                return;
            }
            LogDecision(s, d, snap);
            Reply(s, d.Move, d.Mode + (d.Tail ? "+tail" : "") + (string.IsNullOrEmpty(d.Guard) ? "" : "/" + d.Guard));
        }

        static void FallbackReply(SearchSession s, string mode)
        {
            if (s == null) return;
            List<Move> legal = s.Board.LegalMoves();
            if (legal.Count == 0) { Reply(s, Move.Null, mode + "-nomoves"); return; }
            Decision d = decider != null ? decider.Decide(s.Board, null, s.History, legal) : null;
            if (d == null) { Reply(s, legal[0], mode + "-first"); return; }
            LogDecision(s, d, null);
            Reply(s, d.Move, mode + "-" + d.Mode);
        }

        static void LogDecision(SearchSession s, Decision d, Snapshot snap)
        {
            if (cfg == null || !cfg.DecisionTrace) return;
            Board b = s.Board;
            StringBuilder sb = new StringBuilder();
            sb.Append("{\"ply\":").Append(s.History.Count);
            sb.Append(",\"side\":").Append(b.Side == 0 ? "\"w\"" : "\"b\"");
            sb.Append(",\"fen\":\"").Append(b.ToFen()).Append("\"");
            sb.Append(",\"depth\":").Append(snap != null ? snap.Depth : 0);
            sb.Append(",\"entropy\":").Append(d.EntropyBits.ToString("F3", CultureInfo.InvariantCulture));
            sb.Append(",\"picked\":\"").Append(d.Move.ToString()).Append("\"");
            sb.Append(",\"mode\":\"").Append(d.Mode).Append("\"");
            sb.Append(",\"tail\":").Append(d.Tail ? "true" : "false");
            sb.Append(",\"guard\":\"").Append(d.Guard).Append("\"");
            if (d.Candidates != null)
            {
                sb.Append(",\"cand\":[");
                for (int i = 0; i < d.Candidates.Count; i++)
                {
                    Candidate c = d.Candidates[i];
                    if (i > 0) sb.Append(',');
                    sb.Append("{\"mv\":\"").Append(c.Move.ToString()).Append("\"");
                    sb.Append(",\"cp\":").Append(c.Cp);
                    sb.Append(",\"u\":").Append(c.U.ToString("F3", CultureInfo.InvariantCulture));
                    sb.Append(",\"pb\":").Append(c.PBook.ToString("F3", CultureInfo.InvariantCulture));
                    sb.Append(",\"pm\":").Append(c.PModel.ToString("F3", CultureInfo.InvariantCulture));
                    sb.Append(",\"g\":").Append(c.G.ToString("F3", CultureInfo.InvariantCulture));
                    sb.Append(",\"pi\":").Append(c.Pi.ToString("F4", CultureInfo.InvariantCulture)).Append('}');
                }
                sb.Append(']');
            }
            sb.Append('}');
            Log("decision " + sb.ToString());
        }

        static void Shutdown()
        {
            try
            {
                if (searchThread != null && searchThread.IsAlive)
                {
                    RequestStop(currentSession, true);
                    searchThread.Join(1200);
                }
            }
            catch { }
            try
            {
                UciEngine e = engine;
                if (e != null) e.Shutdown();
            }
            catch { }
            Log("exit");
            FlushLog(150);
        }

        static int Diag(string exeDir)
        {
            Console.WriteLine(AppName + " " + Version);
            Console.WriteLine("runtime     : " + Environment.Version);
            Console.WriteLine("exe dir     : " + exeDir);
            Console.WriteLine("os          : " + Environment.OSVersion);
            ProxyConfig c = ProxyConfig.Load(Path.Combine(exeDir, "human-proxy.ini"));
            Console.WriteLine("ini engine  : " + (c.EnginePath.Length > 0 ? c.EnginePath : "(none)"));
            Console.WriteLine("auto engine : " + FindEngine(exeDir));
            byte[] raw = ReadEmbedded("book.bin");
            Console.WriteLine("book res    : " + (raw == null ? "none" : raw.Length + " bytes"));
            OpeningBook b = raw == null ? null : OpeningBook.Load(raw);
            Console.WriteLine("book parsed : " + (b == null ? "fail" : b.Count + " entries, maxPly=" + b.MaxPly));
            byte[] pr = ReadEmbedded("prior.txt");
            Console.WriteLine("prior res   : " + (pr == null ? "none" : pr.Length + " bytes"));
            if (b != null)
            {
                BookHit hit;
                Board s = Board.Start();
                Console.WriteLine("book probe  : " + (b.TryLookup(s.Hash, out hit) ? "hit " + hit.Count + " moves, top w=" + hit.TopWeight : "miss"));
            }
            return 0;
        }
    }

    internal static class Native
    {
        public const int STD_INPUT_HANDLE = -10;
        public const int STD_OUTPUT_HANDLE = -11;
        public const int STD_ERROR_HANDLE = -12;
        public const uint HANDLE_FLAG_INHERIT = 0x1;
        public const uint DUPLICATE_SAME_ACCESS = 0x2;
        public const uint FILE_TYPE_PIPE = 0x3;

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern IntPtr GetStdHandle(int nStdHandle);
        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool SetHandleInformation(IntPtr hObject, uint dwMask, uint dwFlags);
        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool GetHandleInformation(IntPtr hObject, out uint lpdwFlags);
        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern IntPtr GetCurrentProcess();
        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool DuplicateHandle(IntPtr hSourceProcessHandle, IntPtr hSourceHandle,
            IntPtr hTargetProcessHandle, out IntPtr lpTargetHandle, uint dwDesiredAccess,
            bool bInheritHandle, uint dwOptions);
        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern uint GetFileType(IntPtr hFile);
        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool PeekNamedPipe(IntPtr hNamedPipe, IntPtr lpBuffer, uint nBufferSize,
            IntPtr lpBytesRead, out uint lpTotalBytesAvail, IntPtr lpBytesLeftThisMessage);
        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool ReadFile(IntPtr hFile, byte[] lpBuffer, uint nNumberOfBytesToRead,
            out uint lpNumberOfBytesRead, IntPtr lpOverlapped);
        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool WriteFile(IntPtr hFile, byte[] lpBuffer, uint nNumberOfBytesToWrite,
            out uint lpNumberOfBytesWritten, IntPtr lpOverlapped);
    }
}

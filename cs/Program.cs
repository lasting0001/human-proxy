// Program.cs - UCI 前端与主流程
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text;
using System.Threading;

namespace HumanProxy
{
    public static class Program
    {
        public const string AppName = "human-proxy";
        public const string Version = "0.1.0";

        static ProxyConfig cfg;
        static OpeningBook book;
        static PriorModel prior;
        static UciEngine engine;
        static Decider decider;
        static Board board = Board.Start();
        static readonly List<Move> history = new List<Move>();
        static readonly object replyLock = new object();
        static Thread searchThread;
        static volatile bool quitting;
        static bool engineAvailable;
        static int lastMultiPv = -1;
        static string logPath = "";
        static string exeDirRoot = "";
        static readonly object logLock = new object();

        static int Main(string[] args)
        {
            try { Console.OutputEncoding = new UTF8Encoding(false); }
            catch { }

            string exeDir = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);
            if (string.IsNullOrEmpty(exeDir)) exeDir = Environment.CurrentDirectory;
            exeDirRoot = exeDir;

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

            cfg = ProxyConfig.Load(Path.Combine(exeDir, "human-proxy.ini"));
            // 相对路径按 exe 目录解析; 配置失效则回退到自动查找(否则会静默退化成无引擎模式)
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
            if (!string.IsNullOrEmpty(cfg.LogFile))
            {
                logPath = cfg.LogFile;
                if (!Path.IsPathRooted(logPath)) logPath = Path.Combine(exeDir, logPath);
            }

            book = LoadBook(exeDir);
            prior = LoadPrior(exeDir);
            Random rng = cfg.RandomSeed != 0 ? new Random(cfg.RandomSeed) : new Random(Environment.TickCount);
            decider = new Decider(cfg, book, prior, rng);

            engine = new UciEngine();
            engine.Log = delegate(string s) { Log("engine: " + s); };
            engineAvailable = StartEngine();

            Log(string.Format("startup: book={0} prior={1} engine={2} path={3}",
                book != null ? "ok(" + book.Count + ")" : "none",
                prior.Loaded ? "ok" : "fallback",
                engineAvailable ? "ok" : "none", cfg.EnginePath));

            UciLoop();
            Shutdown();
            return 0;
        }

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

        static int engineRestarts = 0;

        /// 引擎存活保障: 崩溃后自动重启(NFR N5), 最多 3 次
        static bool EnsureEngine()
        {
            if (engine != null && engine.Alive) return true;
            if (engineRestarts >= 3) return false;
            engineRestarts++;
            try
            {
                if (engine != null) engine.Shutdown();
                engine = new UciEngine();
                engine.Log = delegate(string s) { Log("engine: " + s); };
                engineAvailable = StartEngine();
                lastMultiPv = -1;
                Log("engine restart #" + engineRestarts + " -> " + engineAvailable);
                return engineAvailable;
            }
            catch (Exception ex)
            {
                Log("engine restart failed: " + ex.Message);
                return false;
            }
        }

        static bool EngineUsable()
        {
            return engine != null && engine.Alive;
        }

        static bool StartEngine()
        {
            if (string.IsNullOrEmpty(cfg.EnginePath) || !File.Exists(cfg.EnginePath))
            {
                Log("engine not found: " + cfg.EnginePath);
                return false;
            }
            bool ok = engine.Start(cfg.EnginePath, cfg.StartTimeoutMs);
            if (ok)
            {
                // 代理不支持 pondering, 强制关闭, 避免引擎等待 ponderhit 挂死
                engine.SetOption("Ponder", "false");
                engine.IsReady(5000);
            }
            return ok;
        }

        // ---------- 资源 ----------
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

        // ---------- 日志 ----------
        internal static void Log(string msg)
        {
            if (string.IsNullOrEmpty(logPath)) return;
            try
            {
                lock (logLock)
                {
                    File.AppendAllText(logPath, DateTime.Now.ToString("HH:mm:ss.fff") + " " + msg + Environment.NewLine, Encoding.UTF8);
                }
            }
            catch { }
        }

        internal static void Trace(string msg)
        {
            if (cfg != null && cfg.DecisionTrace) Log("decision " + msg);
        }

        // ---------- UCI ----------
        static void Write(string line)
        {
            lock (replyLock)
            {
                Console.Out.Write(line);
                Console.Out.Write('\n');
                Console.Out.Flush();
            }
        }

        static void UciLoop()
        {
            string line;
            while (!quitting && (line = Console.In.ReadLine()) != null)
            {
                line = line.Trim();
                if (line.Length == 0) continue;
                string[] tok = line.Split(new char[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
                string cmd = tok[0];
                try
                {
                    switch (cmd)
                    {
                        case "uci": OnUci(); break;
                        case "isready": OnIsReady(); break;
                        case "setoption": OnSetOption(line); break;
                        case "ucinewgame":
                            history.Clear(); board = Board.Start();
                            if (engineAvailable) engine.NewGame();
                            break;
                        case "position": OnPosition(line, tok); break;
                        case "go": OnGo(line, tok); break;
                        case "stop": OnStop(); break;
                        case "ponderhit": OnStop(); break;
                        case "quit": quitting = true; return;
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
        }

        static void OnUci()
        {
            Write("id name " + AppName + " " + Version);
            Write("id author human-proxy project");
            Write(cfg.OwnOptionLines().TrimEnd('\n'));
            if (engineAvailable)
            {
                string[] parts = engine.OptionLines.ToArray();
                for (int i = 0; i < parts.Length; i++)
                {
                    if (parts[i].IndexOf("name MultiPV") > 0) continue; // 由代理接管
                    Write(parts[i]);
                }
            }
            Write("uciok");
        }

        static void OnIsReady()
        {
            if (engineAvailable && !engine.IsReady(5000)) Log("engine isready timeout");
            Write("readyok");
        }

        static void OnSetOption(string line)
        {
            int nameIdx = line.IndexOf("name ", StringComparison.OrdinalIgnoreCase);
            if (nameIdx < 0) return;
            string rest = line.Substring(nameIdx + 5);
            int valIdx = rest.IndexOf(" value ", StringComparison.OrdinalIgnoreCase);
            string name, value;
            if (valIdx >= 0) { name = rest.Substring(0, valIdx).Trim(); value = rest.Substring(valIdx + 7).Trim(); }
            else { name = rest.Trim(); value = null; }

            bool isOwn = false;
            for (int i = 0; i < ProxyConfig.OwnOptionNames.Length; i++) if (ProxyConfig.OwnOptionNames[i] == name) { isOwn = true; break; }
            if (isOwn)
            {
                string oldPath = cfg.EnginePath;
                string err;
                if (cfg.TrySetOwn(name, value, out err))
                {
                    if (name == "HumanLogFile")
                    {
                        logPath = cfg.LogFile;
                        if (logPath.Length > 0 && !Path.IsPathRooted(logPath)) logPath = Path.Combine(exeDirRoot, logPath);
                    }
                    if (name == "HumanEnginePath" && cfg.EnginePath != oldPath)
                    {
                        engine.Shutdown();
                        engineAvailable = StartEngine();
                    }
                    Log("setoption own: " + name + "=" + value);
                    if (cfg.PersistOptions && name != "HumanLogFile" && name != "HumanEnginePath") cfg.SaveOwn(cfg.IniPath);
                }
                else Log("setoption own failed: " + name + " " + err);
                return;
            }
            if (engineAvailable) engine.SetOption(name, value);
        }

        static void OnPosition(string line, string[] tok)
        {
            Board b = null;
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
                if (b == null) { Log("bad fen: " + sb); b = board.Clone(); }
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
            if (engineAvailable) engine.Send(line);
        }

        static void OnGo(string line, string[] tok)
        {
            GoParams go = GoParams.Parse(tok);

            if (searchThread != null && searchThread.IsAlive)
            {
                Log("go received while searching -> implicit stop");
                if (engineAvailable) engine.StopSearch();
                searchThread.Join(3000);
            }

            if (cfg.Passthrough || !engineAvailable)
            {
                searchThread = new Thread(delegate() { PassthroughSearch(line, go); });
            }
            else
            {
                searchThread = new Thread(delegate() { HumanSearch(line, go); });
            }
            searchThread.IsBackground = true;
            searchThread.Start();
        }

        static void OnStop()
        {
            if (engineAvailable) engine.StopSearch();
        }

        static void Reply(Move m, string mode)
        {
            if (cfg != null && cfg.ResponseDelayMs > 0) Thread.Sleep(cfg.ResponseDelayMs);
            string s = "bestmove " + (m.IsNull ? "0000" : m.ToString());
            Write(s);
            Trace("reply " + s + " mode=" + mode);
        }

        /// 直通模式: 引擎说什么就是什么
        static void PassthroughSearch(string goLine, GoParams go)
        {
            EnsureEngine();
            if (!EngineUsable())
            {
                FallbackReply("passthrough-nogine");
                return;
            }
            engine.ResetSearch(1);
            if (lastMultiPv != 1) { engine.SetOption("MultiPV", "1"); lastMultiPv = 1; }
            string cmd = goLine;
            int guardMs = 0;
            if (go.MoveTime > 0) guardMs = go.MoveTime + 3000;
            else if (go.WTime > 0 || go.BTime > 0) guardMs = 60000;
            else if (go.Depth > 0 || go.Nodes > 0) guardMs = 30000;
            if (go.Depth > 0 || go.Nodes > 0) cmd = goLine + " movetime 30000";
            engine.Send(cmd);
            bool ok = engine.WaitBestMove(guardMs > 0 ? guardMs : 3600000);
            string bm = engine.LastBestMove;
            Move m;
            if (ok && Move.TryParse(bm, out m) && Board.IsLegal(board, m)) Reply(m, "passthrough");
            else FallbackReply("passthrough-timeout");
        }

        static void HumanSearch(string goLine, GoParams go)
        {
            List<Move> legal = board.LegalMoves();
            if (legal.Count == 0) { Reply(Move.Null, "nomoves"); return; }

            EnsureEngine();
            int K = cfg.MultiPv;
            engine.ResetSearch(K);
            if (lastMultiPv != K) { engine.SetOption("MultiPV", K.ToString(CultureInfo.InvariantCulture)); lastMultiPv = K; }

            int budget = TimeManager.Compute(go, board.Side, legal.Count, cfg.MoveOverhead, cfg.TimeJitter, decider.Rng);
            string cmd;
            int waitMs;
            if (budget > 0)
            {
                cmd = "go movetime " + budget.ToString(CultureInfo.InvariantCulture);
                waitMs = budget + 2500;
            }
            else
            {
                cmd = goLine;
                if (go.Depth > 0 || go.Nodes > 0) cmd = goLine + " movetime 30000";
                waitMs = 3600000;
            }
            engine.Send(cmd);
            bool ok = engine.WaitBestMove(waitMs);
            if (!ok)
            {
                engine.StopSearch();
                engine.WaitBestMove(1500);
            }

            Snapshot snap = engine.TakeSnapshot();
            Decision d = decider.Decide(board, snap, history, legal);
            if (d == null)
            {
                Move fb;
                if (Move.TryParse(engine.LastBestMove, out fb) && Board.IsLegal(board, fb)) Reply(fb, "engine-fallback");
                else Reply(legal[0], "legal-fallback");
                return;
            }
            LogDecision(d, snap);
            Reply(d.Move, d.Mode + (d.Tail ? "+tail" : "") + (string.IsNullOrEmpty(d.Guard) ? "" : "/" + d.Guard));
        }

        static void FallbackReply(string mode)
        {
            List<Move> legal = board.LegalMoves();
            if (legal.Count == 0) { Reply(Move.Null, mode + "-nomoves"); return; }
            Decision d = decider.Decide(board, null, history, legal);
            if (d == null) { Reply(legal[0], mode + "-first"); return; }
            LogDecision(d, null);
            Reply(d.Move, mode + "-" + d.Mode);
        }

        static void LogDecision(Decision d, Snapshot snap)
        {
            if (cfg == null || !cfg.DecisionTrace) return;
            StringBuilder sb = new StringBuilder();
            sb.Append("{\"ply\":").Append(history.Count);
            sb.Append(",\"side\":").Append(board.Side == 0 ? "\"w\"" : "\"b\"");
            sb.Append(",\"fen\":\"").Append(board.ToFen()).Append("\"");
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
                    if (engineAvailable) engine.StopSearch();
                    searchThread.Join(1500);
                }
            }
            catch { }
            if (engine != null) engine.Shutdown();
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
}

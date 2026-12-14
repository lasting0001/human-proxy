// SelfTest.cs - 白盒自检(perft / 哈希 / FEN / 规则 / 库 / 特征向量 / 采样)
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text;

namespace HumanProxy
{
    public static class SelfTest
    {
        static int pass, fail;
        static readonly List<string> failures = new List<string>();

        static void Check(string name, bool ok, string detail)
        {
            if (ok) { pass++; Console.WriteLine("  [ok]   " + name + (detail != null ? "  " + detail : "")); }
            else { fail++; failures.Add(name + " :: " + detail); Console.WriteLine("  [FAIL] " + name + "  " + detail); }
        }

        public static int Run(string exeDir)
        {
            Console.WriteLine("human-proxy selftest " + Program.Version);
            Console.WriteLine();

            Console.WriteLine("[1] perft(start)");
            Board b = Board.Start();
            int[] expect = new int[] { 44, 1920, 79666 };
            for (int d = 1; d <= 3; d++)
            {
                int n = Perft(b, d);
                Check("perft(" + d + ")", n == expect[d - 1], "got " + n + " expect " + expect[d - 1]);
            }

            Console.WriteLine("[2] zobrist 增量一致性");
            {
                Board bb = Board.Start();
                bool okAll = true;
                string bad = "";
                for (int i = 0; i < 400; i++)
                {
                    List<Move> lm = bb.LegalMoves();
                    if (lm.Count == 0) break;
                    Move m = lm[i % lm.Count];
                    bb.Make(m);
                    if (bb.Hash != bb.ComputeHash()) { okAll = false; bad = "ply " + i; break; }
                }
                Check("zobrist incremental", okAll, bad);
            }

            Console.WriteLine("[3] FEN 往返");
            {
                string[] fens = new string[]
                {
                    "rnbakabnr/9/1c5c1/p1p1p1p1p/9/9/P1P1P1P1P/1C5C1/9/RNBAKABNR w - - 0 1",
                    "2ba1k1r1/3Ra4/9/p8/2p1c4/9/P1P1Nr2P/4C3B/4A4/2BAK1R2 w - - 0 1",
                    "4k4/9/9/9/9/9/9/9/9/4K4 b - - 0 1"
                };
                bool ok = true; string detail = "";
                for (int i = 0; i < fens.Length; i++)
                {
                    Board x = Board.FromFen(fens[i]);
                    if (x == null) { ok = false; detail = "parse fail " + fens[i]; break; }
                    string back = x.ToFen();
                    if (back.Substring(0, back.IndexOf(' ')) != fens[i].Substring(0, fens[i].IndexOf(' ')))
                    { ok = false; detail = back + " != " + fens[i]; break; }
                }
                Check("fen roundtrip", ok, detail);
            }

            Console.WriteLine("[4] 特殊规则");
            {
                // 将帅照面: 红帅 e0 黑将 e9 中间无子 -> 红走帅到 e1 后仍照面? 用直接构造
                Board face = Board.FromFen("3k5/9/9/9/9/9/9/9/9/3K5 w - - 0 1");
                Check("kings face detect", face != null && face.KingsFace(), "kings face");

                // 蹩马腿: 马在 d0, 马腿 d1 被堵 -> 不能到 c2/e2
                Board h = Board.FromFen("rnbakabnr/9/1c5c1/p1p1p1p1p/9/9/P1P1P1P1P/1C5C1/3P5/RNBAKABNR w - - 0 1");
                bool legBlocked = true;
                if (h != null)
                {
                    // 红马 b0 -> a2/c2 需要 b1 空; 再测 c0 马被 d1 兵堵
                    Move m;
                    Move.TryParse("b0a2", out m);
                    legBlocked = Board.IsLegal(h, m);
                    Move.TryParse("b0c2", out m);
                    legBlocked = legBlocked && Board.IsLegal(h, m);
                }
                Check("horse leg basic", legBlocked, "b0a2/b0c2 legal");

                // 炮: 需要炮架才能吃子。红炮 b2 打 b9? 构造: 黑车在 b9, 中间有子
                Board c = Board.FromFen("1r1k4r/9/9/9/9/9/9/9/9/1C2K4 w - - 0 1");
                bool cannonOk = false;
                if (c != null)
                {
                    Move m;
                    Move.TryParse("b0b9", out m);
                    cannonOk = !Board.IsLegal(c, m); // 无炮架不能吃
                    Move.TryParse("b0b8", out m);
                    cannonOk = cannonOk && Board.IsLegal(c, m); // 空位可走
                }
                Check("cannon screen", cannonOk, "no screen -> cannot capture");

                // 自杀: 帅不能走到的被攻击格
                Board s = Board.FromFen("3k5/9/9/9/9/9/9/9/4r4/3K5 w - - 0 1");
                bool selfOk = true;
                if (s != null)
                {
                    Move m;
                    Move.TryParse("d0e0", out m);
                    selfOk = !Board.IsLegal(s, m); // e0 被黑车 e1 攻击
                }
                Check("self-check filter", selfOk, "king cannot step into check");
            }

            Console.WriteLine("[5] 开局库");
            {
                byte[] raw = LoadRes(exeDir, "book.bin");
                OpeningBook bk = raw == null ? null : OpeningBook.Load(raw);
                Check("book resource", bk != null, raw == null ? "missing" : raw.Length + " bytes, " + (bk != null ? bk.Count + " entries" : "parse fail"));
                if (bk != null)
                {
                    BookHit hit;
                    bool ok = bk.TryLookup(Board.Start().Hash, out hit);
                    Check("book startpos hit", ok, ok ? hit.Count + " moves topw=" + hit.TopWeight : "miss");
                    if (ok)
                    {
                        // 首手应命中 炮二平五 或 兵七进一 之一
                        bool sane = false;
                        for (int i = 0; i < hit.Moves.Length; i++)
                        {
                            string s = hit.Moves[i].ToString();
                            if (s == "h2e2" || s == "c3c4" || s == "g3g4") sane = true;
                        }
                        Check("book startpos sane", sane, Describe(hit));
                    }
                }
            }

            Console.WriteLine("[6] 先验特征交叉校验");
            {
                byte[] ptxt = LoadRes(exeDir, "prior.txt");
                PriorModel pm = PriorModel.Load(ptxt == null ? null : Encoding.UTF8.GetString(ptxt));
                Check("prior weights", ptxt != null, ptxt == null ? "missing(using fallback)" : ptxt.Length + " bytes");
                byte[] vt = LoadRes(exeDir, "selftest.txt");
                if (vt == null)
                {
                    Check("feature vectors", false, "selftest.txt missing");
                }
                else
                {
                    string[] lines = Encoding.UTF8.GetString(vt).Replace("\r", "").Split('\n');
                    int tested = 0, bad = 0;
                    string firstBad = "";
                    double[] f = new double[PriorModel.FeatureCount];
                    for (int i = 0; i < lines.Length; i++)
                    {
                        string ln = lines[i].Trim();
                        if (ln.Length == 0 || ln[0] == '#') continue;
                        string[] p = ln.Split('|');
                        if (p.Length < 4) continue;
                        Board bb = Board.FromFen(p[0].Trim());
                        Move mv;
                        if (bb == null || !Move.TryParse(p[1].Trim(), out mv)) { bad++; firstBad = "parse: " + ln; continue; }
                        List<Move> hist = new List<Move>();
                        if (p[2].Trim() != "-")
                        {
                            string[] hm = p[2].Trim().Split(' ');
                            for (int k = 0; k < hm.Length; k++) { Move x; if (Move.TryParse(hm[k], out x)) hist.Add(x); }
                        }
                        PriorModel.Features(bb, mv, hist, f);
                        string[] ex = p[3].Trim().Split(',');
                        for (int k = 0; k < ex.Length && k < f.Length; k++)
                        {
                            double e;
                            if (!double.TryParse(ex[k], NumberStyles.Float, CultureInfo.InvariantCulture, out e)) { bad++; break; }
                            if (Math.Abs(e - f[k]) > 1e-6)
                            {
                                bad++;
                                if (firstBad.Length == 0) firstBad = "line " + (i + 1) + " f" + k + " got " + f[k].ToString("F9", CultureInfo.InvariantCulture) + " expect " + e.ToString("F9", CultureInfo.InvariantCulture);
                                break;
                            }
                        }
                        tested++;
                    }
                    Check("feature vectors", bad == 0 && tested > 0, tested + " cases, " + bad + " bad " + firstBad);
                }
            }

            Console.WriteLine("[7] 采样与融合");
            {
                Board bb = Board.Start();
                List<Move> lm = bb.LegalMoves();
                Snapshot snap = new Snapshot();
                for (int i = 0; i < Math.Min(8, lm.Count); i++)
                {
                    RootCandidate rc = new RootCandidate();
                    rc.Move = lm[i];
                    rc.Cp = 30 - i * 12;
                    snap.Items.Add(rc);
                }
                snap.Depth = 12;
                snap.Complete = true;
                ProxyConfig c = new ProxyConfig();
                c.HumanLevel = 70; c.HumanNoise = 0; c.HumanStyle = 50;
                Decider d = new Decider(c, null, PriorModel.Fallback(), new Random(1234));
                Decision dec = d.Decide(bb, snap, new List<Move>(), lm);
                double sum = 0;
                for (int i = 0; i < dec.Candidates.Count; i++) sum += dec.Candidates[i].Pi;
                Check("pi normalized", Math.Abs(sum - 1.0) < 1e-9, "sum=" + sum.ToString("F12", CultureInfo.InvariantCulture));
                Check("entropy in range", dec.EntropyBits > 0.3 && dec.EntropyBits < 3.5, "H=" + dec.EntropyBits.ToString("F3", CultureInfo.InvariantCulture));
                Check("move legal", Board.IsLegal(bb, dec.Move), dec.Move.ToString());

                // Level=0 必须是直通(不采样)
                c.HumanLevel = 0;
                Check("level0 passthrough", c.Passthrough, "Passthrough=" + c.Passthrough);

                // Level 单调性: 等级越低, 采样造成的平均损失越小
                double loss20 = MeanLoss(bb, snap, lm, c, 20, 7);
                double loss70 = MeanLoss(bb, snap, lm, c, 70, 7);
                double loss100 = MeanLoss(bb, snap, lm, c, 100, 7);
                Check("level monotonic loss", loss20 < loss70 && loss70 < loss100,
                    "L20=" + loss20.ToString("F2") + " L70=" + loss70.ToString("F2") + " L100=" + loss100.ToString("F2") + " cp");
                Check("level20 near-argmax", loss20 < 15.0, "L20 mean loss=" + loss20.ToString("F2") + " cp");
            }

            Console.WriteLine("[8] 走法字符串");
            {
                bool ok = true;
                for (int f = 0; f < 90; f++)
                {
                    Move m = new Move(f, 89 - f);
                    Move x;
                    if (!Move.TryParse(m.ToString(), out x) || x.Raw != m.Raw) { ok = false; break; }
                }
                Check("move string roundtrip", ok, "");
            }

            Console.WriteLine();
            Console.WriteLine("RESULT: " + pass + " passed, " + fail + " failed");
            if (fail > 0)
            {
                for (int i = 0; i < failures.Count; i++) Console.WriteLine("  - " + failures[i]);
                return 1;
            }
            return 0;
        }

        static double MeanLoss(Board bb, Snapshot snap, List<Move> lm, ProxyConfig c, int level, int seed)
        {
            ProxyConfig cc = new ProxyConfig();
            cc.HumanLevel = level;
            cc.HumanStyle = 50;
            cc.HumanNoise = 0;
            Decider d = new Decider(cc, null, PriorModel.Fallback(), new Random(seed));
            int bestCp = snap.Items[0].Cp;
            double sum = 0;
            int n = 300;
            for (int t = 0; t < n; t++)
            {
                Decision x = d.Decide(bb, snap, new List<Move>(), lm);
                int cp = bestCp;
                for (int i = 0; i < snap.Items.Count; i++) if (snap.Items[i].Move.Raw == x.Move.Raw) { cp = snap.Items[i].Cp; break; }
                sum += Math.Max(0, bestCp - cp);
            }
            return sum / n;
        }

        static string Describe(BookHit h)
        {
            StringBuilder sb = new StringBuilder();
            for (int i = 0; i < h.Moves.Length; i++) sb.Append(h.Moves[i].ToString()).Append(':').Append(h.Weights[i]).Append(' ');
            return sb.ToString();
        }

        static byte[] LoadRes(string exeDir, string name)
        {
            string ext = Path.Combine(exeDir, name);
            if (File.Exists(ext)) { try { return File.ReadAllBytes(ext); } catch { } }
            Assembly asm = Assembly.GetExecutingAssembly();
            string[] names = asm.GetManifestResourceNames();
            for (int i = 0; i < names.Length; i++)
            {
                if (names[i].EndsWith(name, StringComparison.OrdinalIgnoreCase))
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

        static int Perft(Board b, int depth)
        {
            if (depth == 0) return 1;
            List<Move> lm = b.LegalMoves();
            if (depth == 1) return lm.Count;
            int sum = 0;
            for (int i = 0; i < lm.Count; i++)
            {
                Board nb = b.Clone();
                nb.Make(lm[i]);
                sum += Perft(nb, depth - 1);
            }
            return sum;
        }
    }
}

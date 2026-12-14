// Calibrate.cs - 参数标定: 固定局面集上跑 MultiPV, 解析计算不同 (beta,lambda) 下的
// 期望损失(ECPL)与熵, 并统计人类实际走法在分布中的质量。不做随机采样, 结果确定可复现。
// 用法: human-proxy.exe --calibrate data/positions.txt 300
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace HumanProxy
{
    public static class Calibrate
    {
        public static int Run(string exeDir, string posFile, int movetime)
        {
            string[] lines = File.ReadAllLines(posFile, Encoding.UTF8);
            ProxyConfig cfg = ProxyConfig.Load(Path.Combine(exeDir, "human-proxy.ini"));
            if (string.IsNullOrEmpty(cfg.EnginePath))
            {
                // 直接调用 Program 的查找逻辑不可用(私有), 这里复用同名规则
                string[] dirs = new string[] { exeDir, Path.Combine(exeDir, "内置引擎"),
                    Directory.GetParent(exeDir) != null ? Directory.GetParent(exeDir).FullName : exeDir,
                    Directory.GetParent(exeDir) != null ? Path.Combine(Directory.GetParent(exeDir).FullName, "内置引擎") : exeDir };
                for (int i = 0; i < dirs.Length; i++)
                {
                    if (!Directory.Exists(dirs[i])) continue;
                    string[] f = Directory.GetFiles(dirs[i], "Pikafish*.exe");
                    if (f.Length > 0) { cfg.EnginePath = f[0]; break; }
                }
            }
            if (!File.Exists(cfg.EnginePath))
            {
                Console.WriteLine("engine not found: " + cfg.EnginePath);
                return 2;
            }

            PriorModel prior = PriorModel.Fallback();
            try
            {
                string[] cands2 = new string[] {
                    Path.Combine(exeDir, "prior.txt"),
                    Path.Combine(exeDir, "..", "data", "prior.txt") };
                for (int i = 0; i < cands2.Length; i++)
                {
                    if (!File.Exists(cands2[i])) continue;
                    PriorModel pm = PriorModel.Load(File.ReadAllText(cands2[i], Encoding.UTF8));
                    if (pm.Loaded) prior = pm;
                    break;
                }
            }
            catch { }

            UciEngine eng = new UciEngine();
            bool debug = Environment.GetEnvironmentVariable("HP_DEBUG") == "1";
            eng.Log = delegate(string m) { if (debug) Console.Error.WriteLine("[eng] " + m); };
            if (!eng.Start(cfg.EnginePath, 15000))
            {
                Console.WriteLine("engine start failed");
                return 2;
            }
            eng.SetOption("MultiPV", "12");
            eng.IsReady(5000);

            double[] betas = new double[] { 2.0, 3.0, 4.0, 6.0, 8.0, 12.0, 16.0, 24.0 };
            double[] lambdas = new double[] { 0.0, 0.5, 1.0, 1.5, 2.0, 3.0 };
            double[,] accLoss = new double[betas.Length, lambdas.Length];
            double[,] accEnt = new double[betas.Length, lambdas.Length];
            double[,] accHumanP = new double[betas.Length, lambdas.Length];
            double[,] accHumanRank = new double[betas.Length, lambdas.Length];
            int used = 0, humanIn = 0;
            double humanLossSum = 0;
            List<double> humanLosses = new List<double>();

            List<List<RootCandidate>> cases = new List<List<RootCandidate>>();
            List<List<Move>> casesLegal = new List<List<Move>>();
            List<List<double>> casesPrior = new List<List<double>>();
            List<string> casesHuman = new List<string>();

            Console.WriteLine("calibrating: " + posFile + "  movetime=" + movetime + "ms");
            int idx = 0;
            for (int i = 0; i < lines.Length; i++)
            {
                string ln = lines[i].Trim();
                if (ln.Length == 0 || ln[0] == '#') continue;
                string[] p = ln.Split('|');
                if (p.Length < 3) continue;
                string fen = p[0].Trim();
                string moves = p[1].Trim();
                string human = p[2].Trim();

                string cmd = "position fen " + fen;
                if (moves != "-" && moves.Length > 0) cmd += " moves " + moves;
                eng.Send(cmd);

                // 重建本地局面(用于特征)
                Board b = Board.FromFen(fen);
                if (b == null) continue;
                if (moves != "-" && moves.Length > 0)
                {
                    string[] ms = moves.Split(' ');
                    for (int k = 0; k < ms.Length; k++)
                    {
                        Move m;
                        if (Move.TryParse(ms[k], out m) && Board.IsLegal(b, m)) b.Make(m); else break;
                    }
                }
                List<Move> legal = b.LegalMoves();
                if (legal.Count == 0) continue;

                eng.ResetSearch(12);
                eng.Send("go movetime " + movetime);
                bool ok = eng.WaitBestMove(movetime + 4000);
                if (!ok) { eng.StopSearch(); eng.WaitBestMove(2000); }
                Snapshot snap = eng.TakeSnapshot();
                if (debug)
                {
                    Console.Error.WriteLine("[dbg] ok=" + ok + " alive=" + eng.Alive + " best=" + eng.LastBestMove
                        + " depth=" + eng.LastInfoDepth + " snap=" + (snap == null ? "null" : snap.Items.Count.ToString()));
                    Console.Error.Flush();
                }
                if (snap == null || snap.Items.Count == 0) continue;

                List<RootCandidate> cands = new List<RootCandidate>();
                for (int k = 0; k < snap.Items.Count; k++)
                {
                    RootCandidate rc = snap.Items[k];
                    if (!Board.IsLegal(b, rc.Move)) continue;
                    cands.Add(rc);
                }
                if (cands.Count < 2) continue;

                // 先验概率
                double[] f = new double[PriorModel.FeatureCount];
                List<double> sc = new List<double>();
                double maxS = double.NegativeInfinity;
                for (int k = 0; k < cands.Count; k++)
                {
                    PriorModel.Features(b, cands[k].Move, new List<Move>(), f);
                    double s = prior.Score(f);
                    sc.Add(s);
                    if (s > maxS) maxS = s;
                }
                double sum = 0;
                List<double> pp = new List<double>();
                for (int k = 0; k < cands.Count; k++) { double e = Math.Exp(sc[k] - maxS); pp.Add(e); sum += e; }
                for (int k = 0; k < cands.Count; k++) pp[k] = Math.Max(pp[k] / sum, 1e-4);

                cases.Add(cands);
                casesLegal.Add(legal);
                casesPrior.Add(pp);
                casesHuman.Add(human);
                idx++;
                if (idx % 25 == 0) Console.WriteLine("  ..." + idx + " positions");
            }
            eng.Shutdown();
            if (cases.Count == 0) { Console.WriteLine("no usable positions"); return 3; }

            // 统一计算
            for (int c = 0; c < cases.Count; c++)
            {
                List<RootCandidate> cands = cases[c];
                int bestCp = int.MinValue, worstCp = int.MaxValue;
                for (int k = 0; k < cands.Count; k++)
                {
                    if (cands[k].Cp > bestCp) bestCp = cands[k].Cp;
                    if (cands[k].Cp < worstCp) worstCp = cands[k].Cp;
                }
                double spread = bestCp - worstCp;
                double scale = spread < 40 ? 40 : (spread > 250 ? 250 : spread);
                string human = casesHuman[c];
                int humanIdx = -1;
                for (int k = 0; k < cands.Count; k++) if (cands[k].Move.ToString() == human) { humanIdx = k; break; }
                if (humanIdx >= 0)
                {
                    humanIn++;
                    double hl = bestCp - cands[humanIdx].Cp;
                    if (hl > 0) { humanLossSum += hl; humanLosses.Add(hl); }
                    else humanLosses.Add(0);
                }

                for (int bi = 0; bi < betas.Length; bi++)
                    for (int li = 0; li < lambdas.Length; li++)
                    {
                        double[] z = new double[cands.Count];
                        double maxZ = double.NegativeInfinity;
                        for (int k = 0; k < cands.Count; k++)
                        {
                            double g = (bestCp - cands[k].Cp) / scale;
                            z[k] = -betas[bi] * g + lambdas[li] * Math.Log(casesPrior[c][k]);
                            if (z[k] > maxZ) maxZ = z[k];
                        }
                        double s2 = 0;
                        for (int k = 0; k < cands.Count; k++) { z[k] = Math.Exp(z[k] - maxZ); s2 += z[k]; }
                        double loss = 0, ent = 0;
                        for (int k = 0; k < cands.Count; k++)
                        {
                            double pi = z[k] / s2;
                            loss += pi * (bestCp - cands[k].Cp);
                            if (pi > 1e-12) ent -= pi * Math.Log(pi, 2.0);
                        }
                        accLoss[bi, li] += loss;
                        accEnt[bi, li] += ent;
                        if (humanIdx >= 0)
                        {
                            accHumanP[bi, li] += z[humanIdx] / s2;
                            int rank = 1;
                            for (int k = 0; k < cands.Count; k++) if (k != humanIdx && z[k] > z[humanIdx]) rank++;
                            accHumanRank[bi, li] += rank;
                        }
                    }
            }

            int n = cases.Count;
            Console.WriteLine();
            Console.WriteLine("positions=" + n + "  human-move-in-candidates=" + humanIn + " (" + (100.0 * humanIn / n).ToString("F1", CultureInfo.InvariantCulture) + "%)");
            if (humanIn > 0)
            {
                humanLosses.Sort();
                Console.WriteLine("HUMAN BASELINE : 人类实际走法平均损失 "
                    + (humanLossSum / humanIn).ToString("F1", CultureInfo.InvariantCulture) + " cp"
                    + "  p50=" + humanLosses[humanLosses.Count / 2].ToString("F0", CultureInfo.InvariantCulture)
                    + "  p90=" + humanLosses[(int)(humanLosses.Count * 0.9)].ToString("F0", CultureInfo.InvariantCulture)
                    + "  （标定锚点: 让 ECPL 落在此值附近）");
            }
            Console.WriteLine();
            Console.WriteLine("beta\\lambda |" + LambdaHeader(lambdas));
            for (int bi = 0; bi < betas.Length; bi++)
            {
                Console.Write(("  " + betas[bi].ToString("F1", CultureInfo.InvariantCulture)).PadRight(13) + "|");
                for (int li = 0; li < lambdas.Length; li++)
                {
                    Console.Write((" " + (accLoss[bi, li] / n).ToString("F1", CultureInfo.InvariantCulture) + "/"
                        + (accEnt[bi, li] / n).ToString("F2", CultureInfo.InvariantCulture)).PadRight(11));
                }
                Console.WriteLine();
            }
            Console.WriteLine("  (每格: ECPL/熵bit)");
            // 当前 ini 参数下的落点
            {
                double cb = cfg.Beta, cl = cfg.Lambda;
                double loss = 0, ent = 0;
                int hit = 0;
                for (int c = 0; c < cases.Count; c++)
                {
                    List<RootCandidate> cands = cases[c];
                    int bestCp = int.MinValue, worstCp = int.MaxValue;
                    for (int k = 0; k < cands.Count; k++)
                    {
                        if (cands[k].Cp > bestCp) bestCp = cands[k].Cp;
                        if (cands[k].Cp < worstCp) worstCp = cands[k].Cp;
                    }
                    double spread = bestCp - worstCp;
                    double scale = spread < 40 ? 40 : (spread > 250 ? 250 : spread);
                    double[] z = new double[cands.Count];
                    double maxZ = double.NegativeInfinity;
                    for (int k = 0; k < cands.Count; k++)
                    {
                        double g = (bestCp - cands[k].Cp) / scale;
                        z[k] = -cb * g + cl * Math.Log(casesPrior[c][k]);
                        if (z[k] > maxZ) maxZ = z[k];
                    }
                    double s2 = 0;
                    for (int k = 0; k < cands.Count; k++) { z[k] = Math.Exp(z[k] - maxZ); s2 += z[k]; }
                    for (int k = 0; k < cands.Count; k++)
                    {
                        double pi = z[k] / s2;
                        loss += pi * (bestCp - cands[k].Cp);
                        if (pi > 1e-12) ent -= pi * Math.Log(pi, 2.0);
                    }
                    if (casesHuman[c].Length > 0)
                        for (int k = 0; k < cands.Count; k++) if (cands[k].Move.ToString() == casesHuman[c]) { hit++; break; }
                }
                Console.WriteLine();
                Console.WriteLine("当前 ini 参数: HumanLevel=" + cfg.HumanLevel + "  beta=" + cb.ToString("F2", CultureInfo.InvariantCulture)
                    + " lambda=" + cl.ToString("F2", CultureInfo.InvariantCulture)
                    + "  => ECPL=" + (loss / cases.Count).ToString("F1", CultureInfo.InvariantCulture)
                    + " cp  熵=" + (ent / cases.Count).ToString("F2", CultureInfo.InvariantCulture) + " bit");
            }
            Console.WriteLine();
            if (humanIn > 0)
            {
                Console.WriteLine("人类走法平均概率 P(human) / 平均排名:");
                Console.WriteLine("beta\\lambda |" + LambdaHeader(lambdas));
                for (int bi = 0; bi < betas.Length; bi++)
                {
                    Console.Write(("  " + betas[bi].ToString("F1", CultureInfo.InvariantCulture)).PadRight(13) + "|");
                    for (int li = 0; li < lambdas.Length; li++)
                    {
                        Console.Write((" " + (100.0 * accHumanP[bi, li] / humanIn).ToString("F1", CultureInfo.InvariantCulture) + "%/"
                            + (accHumanRank[bi, li] / humanIn).ToString("F2", CultureInfo.InvariantCulture)).PadRight(11));
                    }
                    Console.WriteLine();
                }
            }
            return 0;
        }

        static string LambdaHeader(double[] lambdas)
        {
            StringBuilder sb = new StringBuilder();
            for (int i = 0; i < lambdas.Length; i++) sb.Append(("L=" + lambdas[i].ToString("F1", CultureInfo.InvariantCulture)).PadRight(11));
            return sb.ToString();
        }
    }
}

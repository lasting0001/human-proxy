// Policy.cs - 时间管理、分数→效用、先验融合、温度采样、安全阀
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace HumanProxy
{
    public sealed class GoParams
    {
        public int WTime = -1, BTime = -1, WInc = 0, BInc = 0, MovesToGo = -1, MoveTime = -1, Depth = -1, Nodes = -1;
        public bool Infinite;

        public static GoParams Parse(string[] parts)
        {
            GoParams g = new GoParams();
            for (int i = 0; i < parts.Length; i++)
            {
                string k = parts[i];
                int n;
                switch (k)
                {
                    case "wtime": if (i + 1 < parts.Length && int.TryParse(parts[i + 1], out n)) g.WTime = n; break;
                    case "btime": if (i + 1 < parts.Length && int.TryParse(parts[i + 1], out n)) g.BTime = n; break;
                    case "winc": if (i + 1 < parts.Length && int.TryParse(parts[i + 1], out n)) g.WInc = n; break;
                    case "binc": if (i + 1 < parts.Length && int.TryParse(parts[i + 1], out n)) g.BInc = n; break;
                    case "movestogo": if (i + 1 < parts.Length && int.TryParse(parts[i + 1], out n)) g.MovesToGo = n; break;
                    case "movetime": if (i + 1 < parts.Length && int.TryParse(parts[i + 1], out n)) g.MoveTime = n; break;
                    case "depth": if (i + 1 < parts.Length && int.TryParse(parts[i + 1], out n)) g.Depth = n; break;
                    case "nodes": if (i + 1 < parts.Length && int.TryParse(parts[i + 1], out n)) g.Nodes = n; break;
                    case "infinite": g.Infinite = true; break;
                }
            }
            return g;
        }
    }

    public static class TimeManager
    {
        /// 计算本步搜索预算(ms)。返回 0 表示用 go 自带参数(无限/深度模式)。
        public static int Compute(GoParams go, int side, int legalCount, int overhead, double jitterSigma, Random rng)
        {
            double t = -1;
            if (go.MoveTime > 0)
            {
                t = 0.92 * go.MoveTime;
            }
            else
            {
                int remain = side == 0 ? go.WTime : go.BTime;
                int inc = side == 0 ? go.WInc : go.BInc;
                if (remain > 0)
                {
                    int mtg = go.MovesToGo > 0 ? go.MovesToGo : 30;
                    double baseT = (double)remain / mtg + 0.7 * inc;
                    double cap = 0.30 * remain;
                    t = Math.Min(baseT, cap);
                }
            }
            if (t < 0) return 0;   // depth/nodes/infinite: 不接管

            // 拟人抖动: LogNormal(0, sigma)
            double u = LogNormal(rng, jitterSigma);
            if (u < 0.75) u = 0.75; if (u > 1.35) u = 1.35;
            double complexity = 1.0 + 0.25 * (Math.Min(legalCount, 40) - 3) / 7.0;
            if (complexity < 0.8) complexity = 0.8; if (complexity > 1.25) complexity = 1.25;
            t = t * u * complexity;

            int remainCap = (side == 0 ? go.WTime : go.BTime);
            double hardCap = remainCap > 0 ? Math.Max(60, 0.35 * remainCap - overhead) : 30000;
            if (t > hardCap) t = hardCap;
            if (t < 60) t = 60;
            t -= overhead;
            if (t < 50) t = 50;
            return (int)t;
        }

        public static double LogNormal(Random rng, double sigma)
        {
            // Box-Muller
            double u1 = 1.0 - rng.NextDouble();
            double u2 = rng.NextDouble();
            double z = Math.Sqrt(-2.0 * Math.Log(u1)) * Math.Cos(2.0 * Math.PI * u2);
            return Math.Exp(sigma * z);
        }
    }

    public sealed class Candidate
    {
        public Move Move;
        public double U;          // 效用(兵)
        public double PBook;      // 0 表示库无此手
        public double PModel;
        public double P;
        public double G;
        public double Z;
        public double Pi;
        public bool IsMate;
        public int MateIn;
        public int Cp;
    }

    public sealed class Decision
    {
        public Move Move;
        public string Mode = "engine";
        public bool Tail;
        public string Guard = "";
        public List<Candidate> Candidates;
        public double EntropyBits;
    }

    public sealed class Decider
    {
        readonly ProxyConfig cfg;
        readonly OpeningBook book;
        readonly PriorModel prior;
        public Random Rng;

        public Decider(ProxyConfig cfg, OpeningBook book, PriorModel prior, Random rng)
        {
            this.cfg = cfg; this.book = book; this.prior = prior; this.Rng = rng;
        }

        /// 决策: 给定引擎快照(可为 null), 当前局面, 历史走法
        public Decision Decide(Board board, Snapshot snap, List<Move> history, List<Move> legal)
        {
            if (legal != null && legal.Count == 0) return null;

            List<Candidate> cand = new List<Candidate>();
            List<Candidate> bookCand = new List<Candidate>();

            // 1) 引擎候选
            if (snap != null)
            {
                for (int i = 0; i < snap.Items.Count; i++)
                {
                    RootCandidate rc = snap.Items[i];
                    if (!ContainsMove(cand, rc.Move) && IsLegal(board, rc.Move))
                    {
                        Candidate c = new Candidate();
                        c.Move = rc.Move;
                        c.Cp = rc.Cp;
                        c.U = Clamp(rc.Cp / 100.0, -20.0, 20.0);
                        c.IsMate = rc.IsMate;
                        c.MateIn = rc.MateIn;
                        cand.Add(c);
                    }
                }
            }

            // 2) 库
            BookHit hit = null;
            if (book != null)
            {
                BookHit h;
                if (book.TryLookup(board.Hash, out h)) hit = h;
            }

            // 3) 无候选(无引擎/无库) → 用先验在合法手上决策
            if (cand.Count == 0)
            {
                List<Move> pool = legal;
                if (hit != null)
                {
                    for (int i = 0; i < hit.Count; i++)
                    {
                        if (!IsLegal(board, hit.Moves[i])) continue;
                        Candidate c = new Candidate();
                        c.Move = hit.Moves[i];
                        c.U = 0;
                        c.PBook = hit.Weights[i];
                        cand.Add(c);
                    }
                    pool = null;
                    if (cand.Count == 0) pool = legal;
                }
                if (pool != null)
                {
                    for (int i = 0; i < pool.Count; i++)
                    {
                        Candidate c = new Candidate();
                        c.Move = pool[i];
                        c.U = 0;
                        cand.Add(c);
                    }
                }
            }

            // 4) 库手不在候选集 → 注入(按略差处理)
            if (hit != null)
            {
                double minU = 0;
                for (int i = 0; i < cand.Count; i++) if (cand[i].U < minU) minU = cand[i].U;
                for (int i = 0; i < hit.Count; i++)
                {
                    if (ContainsMove(cand, hit.Moves[i])) continue;
                    if (!IsLegal(board, hit.Moves[i])) continue;
                    Candidate c = new Candidate();
                    c.Move = hit.Moves[i];
                    c.U = minU - 0.5;
                    c.PBook = hit.Weights[i];
                    cand.Add(c);
                }
            }

            if (cand.Count == 0) return null;

            // 5) 先验概率
            ComputePrior(board, history, cand, hit);

            // 6) 风格偏置 + 自适应归一化温度融合
            //    温度作用在"相对最优的分差"上, 并除以本局面候选分差尺度:
            //    这样拟人度不随搜索深度/时限漂移(浅层小分差不会被温度抹平)
            double beta = cfg.Beta, lambda = cfg.Lambda;
            double styleShift = (cfg.HumanStyle - 50) / 50.0;
            int bestCp = int.MinValue, worstCp = int.MaxValue;
            for (int i = 0; i < cand.Count; i++)
            {
                if (cand[i].Cp > bestCp) bestCp = cand[i].Cp;
                if (cand[i].Cp < worstCp) worstCp = cand[i].Cp;
            }
            double spread = bestCp - worstCp;
            double scale = spread < 40 ? 40 : (spread > 250 ? 250 : spread);
            double pMax = 0;
            for (int i = 0; i < cand.Count; i++) if (cand[i].P > pMax) pMax = cand[i].P;
            const double priorCap = 2.0;                          // 先验最多值 2.0 个 logit, 不能翻越明显评估差
            double maxZ = double.NegativeInfinity;
            for (int i = 0; i < cand.Count; i++)
            {
                Candidate c = cand[i];
                if (styleShift != 0) c.G = styleShift * PriorModelStyle(c.Move, board, history, prior);
                else c.G = 0;
                double gapNorm = (bestCp - c.Cp) / scale;         // 归一化损失(可分差远超尺度时仍线性增长)
                double priorTerm = lambda * Math.Log(c.P / pMax); // <= 0: 只惩罚"不像人"的手
                if (priorTerm < -priorCap) priorTerm = -priorCap;
                c.Z = -beta * gapNorm + priorTerm + c.G;
                if (c.Z > maxZ) maxZ = c.Z;
            }
            double sum = 0;
            for (int i = 0; i < cand.Count; i++) { cand[i].Pi = Math.Exp(cand[i].Z - maxZ); sum += cand[i].Pi; }
            for (int i = 0; i < cand.Count; i++) cand[i].Pi = Math.Max(cand[i].Pi / sum, 1e-6);
            NormalizePi(cand);

            // 7) 采样
            Decision d = new Decision();
            d.Candidates = cand;
            d.EntropyBits = Entropy(cand);
            int picked = SampleWithTail(cand, d);
            d.Move = cand[picked].Move;
            d.Mode = (hit != null ? "book+" : "") + (snap != null ? "engine" : "prior");

            // 8) 安全阀
            d = Guard(board, cand, d, hit, legal);
            return d;
        }

        static double PriorModelStyle(Move m, Board b, List<Move> history, PriorModel prior)
        {
            double[] f = new double[PriorModel.FeatureCount];
            PriorModel.Features(b, m, history, f);
            double g = 0;
            // 进攻性相关特征: 吃子价值/将军/逼近敌帅/兵推进/过河/肋道/攻击大子
            g += 2.0 * (prior.W[7] * f[7] + prior.W[8] * f[8] + prior.W[10] * f[10] + prior.W[12] * f[12]
                     + prior.W[19] * f[19] + prior.W[20] * f[20] + prior.W[22] * f[22]);
            if (g > 2.0) g = 2.0; if (g < -2.0) g = -2.0;
            return g / 2.0;
        }

        void ComputePrior(Board board, List<Move> history, List<Candidate> cand, BookHit hit)
        {
            double[] f = new double[PriorModel.FeatureCount];
            double maxS = double.NegativeInfinity;
            double[] score = new double[cand.Count];
            for (int i = 0; i < cand.Count; i++)
            {
                PriorModel.Features(board, cand[i].Move, history, f);
                score[i] = prior.Score(f);
                if (score[i] > maxS) maxS = score[i];
            }
            double sum = 0;
            for (int i = 0; i < cand.Count; i++) { score[i] = Math.Exp(score[i] - maxS); sum += score[i]; }
            double bookSum = 0;
            if (hit != null) for (int i = 0; i < hit.Count; i++) bookSum += hit.Weights[i];

            double kappa = cfg.Kappa;
            for (int i = 0; i < cand.Count; i++)
            {
                cand[i].PModel = score[i] / sum;
                double pb = 0;
                if (hit != null && bookSum > 0)
                {
                    int idx = IndexOfMove(hit.Moves, cand[i].Move);
                    if (idx >= 0) pb = hit.Weights[idx] / bookSum;
                }
                cand[i].PBook = pb;
                cand[i].P = hit != null && bookSum > 0 ? (1 - kappa) * pb + kappa * cand[i].PModel : cand[i].PModel;
                if (cand[i].P < 1e-4) cand[i].P = 1e-4;
            }
            double ps = 0;
            for (int i = 0; i < cand.Count; i++) ps += cand[i].P;
            for (int i = 0; i < cand.Count; i++) cand[i].P /= ps;
        }

        int SampleWithTail(List<Candidate> cand, Decision d)
        {
            if (cand.Count == 1) { d.Tail = false; return 0; }
            bool tail = Rng.NextDouble() < cfg.Rho;
            double[] w = new double[cand.Count];
            int argmax = 0;
            for (int i = 1; i < cand.Count; i++) if (cand[i].Pi > cand[argmax].Pi) argmax = i;
            double maxU = cand[0].U;
            for (int i = 1; i < cand.Count; i++) if (cand[i].U > maxU) maxU = cand[i].U;

            double sum = 0;
            int eligible = 0;
            double bestCp = cand[argmax].Cp;
            for (int i = 0; i < cand.Count; i++)
            {
                double x = cand[i].Pi;
                if (tail)
                {
                    // 只允许在"距最优 150cp 内"的候选里做尾部采样(人不会在明显劣势手/必死手里乱挑)
                    if (i == argmax || (bestCp - cand[i].Cp) > 150) x = 0;
                    else eligible++;
                }
                w[i] = x; sum += x;
            }
            if (tail && eligible < 1) { tail = false; for (int i = 0; i < cand.Count; i++) { w[i] = cand[i].Pi; sum += w[i]; } }
            if (sum <= 0) { d.Tail = false; return argmax; }
            double r = Rng.NextDouble() * sum;
            double acc = 0;
            for (int i = 0; i < cand.Count; i++)
            {
                acc += w[i];
                if (r <= acc) { d.Tail = tail; return i; }
            }
            d.Tail = tail;
            return cand.Count - 1;
        }

        Decision Guard(Board board, List<Candidate> cand, Decision d, BookHit hit, List<Move> legal)
        {
            // G-1 合法性
            if (!IsLegal(board, d.Move))
            {
                d.Guard = "G1-illegal";
                int best = 0;
                for (int i = 1; i < cand.Count; i++) if (cand[i].Pi > cand[best].Pi) best = i;
                d.Move = cand[best].Move;
                if (!IsLegal(board, d.Move))
                {
                    if (hit != null) for (int i = 0; i < hit.Count; i++) if (IsLegal(board, hit.Moves[i])) { d.Move = hit.Moves[i]; return d; }
                    if (legal != null && legal.Count > 0) d.Move = legal[0];
                }
            }
            // G-3 一步杀必须走(Level>=60)
            if (cfg.HumanLevel >= 60)
            {
                for (int i = 0; i < cand.Count; i++)
                {
                    if (cand[i].IsMate && cand[i].MateIn == 1)
                    {
                        if (cand[i].Move.Raw != d.Move.Raw) d.Guard = "G3-mate1";
                        d.Move = cand[i].Move;
                        break;
                    }
                }
            }
            return d;
        }

        public static double Entropy(List<Candidate> cand)
        {
            double h = 0;
            for (int i = 0; i < cand.Count; i++)
            {
                double p = cand[i].Pi;
                if (p > 1e-12) h -= p * Math.Log(p, 2.0);
            }
            return h;
        }

        static void NormalizePi(List<Candidate> cand)
        {
            double s = 0;
            for (int i = 0; i < cand.Count; i++) s += cand[i].Pi;
            if (s <= 0) return;
            for (int i = 0; i < cand.Count; i++) cand[i].Pi /= s;
        }

        static bool ContainsMove(List<Candidate> list, Move m)
        {
            for (int i = 0; i < list.Count; i++) if (list[i].Move.Raw == m.Raw) return true;
            return false;
        }

        static int IndexOfMove(Move[] arr, Move m)
        {
            for (int i = 0; i < arr.Length; i++) if (arr[i].Raw == m.Raw) return i;
            return -1;
        }

        static double Clamp(double v, double lo, double hi) { return v < lo ? lo : (v > hi ? hi : v); }

        static bool IsLegal(Board b, Move m) { return Board.IsLegal(b, m); }
    }
}

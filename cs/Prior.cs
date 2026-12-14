// Prior.cs - 特征先验模型(棋谱先验 L2)
// 与 tools/build_data.py 的特征实现必须逐位一致(以 --selftest 交叉校验)
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace HumanProxy
{
    public sealed class PriorModel
    {
        public const int FeatureCount = 24;
        public double[] W = new double[FeatureCount];
        public int Version = 1;
        public bool Loaded;

        public static PriorModel Fallback()
        {
            // 无权重文件时的保守初值: 偏好吃子/将军/推进, 厌恶回退与无谓往返
            PriorModel m = new PriorModel();
            m.W = new double[FeatureCount];
            m.W[7] = 1.20;    // 吃子价值
            m.W[8] = 0.55;    // 将军
            m.W[9] = -1.40;   // 自杀式落点
            m.W[10] = 0.60;   // 逼近敌帅
            m.W[11] = -0.35;  // 远离己帅
            m.W[12] = 0.30;   // 兵推进
            m.W[15] = -0.45;  // 回原位
            m.W[16] = -1.10;  // 无谓往返
            m.W[17] = -0.60;  // 重复历史走法
            m.W[19] = 0.25;   // 进入对方半场
            m.W[20] = 0.70;   // 攻击大子
            m.W[22] = 0.35;   // 吃子
            m.Loaded = false;
            return m;
        }

        public static PriorModel Load(string text)
        {
            if (string.IsNullOrEmpty(text)) return Fallback();
            PriorModel m = new PriorModel();
            bool any = false;
            string[] lines = text.Replace("\r", "").Split('\n');
            for (int i = 0; i < lines.Length; i++)
            {
                string ln = lines[i].Trim();
                if (ln.Length == 0 || ln[0] == '#') continue;
                if (ln.StartsWith("version", StringComparison.OrdinalIgnoreCase))
                {
                    string[] t = ln.Split(' ');
                    if (t.Length > 1) int.TryParse(t[1], out m.Version);
                    continue;
                }
                if (ln.StartsWith("features", StringComparison.OrdinalIgnoreCase)) continue;
                string[] p = ln.Split(new char[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                if (p.Length < 2) continue;
                int idx;
                double w;
                if (!int.TryParse(p[0], out idx)) continue;
                if (!double.TryParse(p[1], NumberStyles.Float, CultureInfo.InvariantCulture, out w)) continue;
                if (idx < 0 || idx >= FeatureCount) continue;
                m.W[idx] = w;
                any = true;
            }
            if (!any) return Fallback();
            m.Loaded = true;
            return m;
        }

        public double Score(double[] f)
        {
            double s = 0;
            for (int i = 0; i < FeatureCount; i++) s += W[i] * f[i];
            return s;
        }

        // ---------- 特征 ----------
        static int Dist(int a, int b)
        {
            return Math.Abs(Sqs.Rank(a) - Sqs.Rank(b)) + Math.Abs(Sqs.File(a) - Sqs.File(b));
        }

        static readonly int[] AdvHomeFiles = new int[] { 3, 5 };
        static readonly int[] EleHomeFiles = new int[] { 2, 6 };
        static readonly int[] HorseHomeFiles = new int[] { 1, 7 };
        static readonly int[] RookHomeFiles = new int[] { 0, 8 };

        static bool IsHomeSquare(int kind, int side, int sq)
        {
            int rank = side == 0 ? 0 : 9;
            if (Sqs.Rank(sq) != rank) return false;
            int file = Sqs.File(sq);
            int[] files = null;
            switch (kind)
            {
                case 2: files = AdvHomeFiles; break;
                case 3: files = EleHomeFiles; break;
                case 4: files = HorseHomeFiles; break;
                case 5: files = RookHomeFiles; break;
                default: return false;
            }
            for (int i = 0; i < files.Length; i++) if (files[i] == file) return true;
            return false;
        }

        /// 计算走法 m 在局面 b 上的特征向量(在落子前计算)
        public static void Features(Board b, Move m, List<Move> history, double[] f)
        {
            for (int i = 0; i < FeatureCount; i++) f[i] = 0;

            int from = m.From, to = m.To;
            byte pc = b.Sq[from];
            byte cap = b.Sq[to];
            if (pc == 0) { f[23] = 1.0; return; }

            int side = Pc.Side(pc);
            int kind = pc & 7;
            int ply = history == null ? 0 : history.Count;

            // 0..6 兵种 one-hot
            f[kind - 1] = 1.0;

            // 7 吃子价值
            int capVal = cap == 0 ? 0 : Math.Min(Pc.Value(cap), 9);
            f[7] = capVal / 9.0;

            // 8/9/20 需要走子后的局面
            Board nb = b.Clone();
            nb.Make(m);
            int ek = nb.KingSq(side ^ 1);
            int ok = nb.KingSq(side);
            List<Move> buf = new List<Move>(128);
            bool givesCheck = false;
            if (ek >= 0)
            {
                nb.GenPseudo(side, buf);
                for (int i = 0; i < buf.Count; i++) if (buf[i].To == ek) { givesCheck = true; break; }
            }
            f[8] = givesCheck ? 1.0 : 0.0;

            bool destAttacked;
            {
                List<Move> tb = new List<Move>(128);
                destAttacked = nb.Attacked(to, side ^ 1, tb);
            }
            f[9] = (destAttacked && capVal <= Math.Min(Pc.Value(pc), 9)) ? 1.0 : 0.0;

            if (ek >= 0) f[10] = (Dist(from, ek) - Dist(to, ek)) / 18.0;
            if (ok >= 0) f[11] = (Dist(from, ok) - Dist(to, ok)) / 18.0;

            int fwd = side == 0 ? 9 : -9;
            if (kind == 7)
            {
                f[12] = (to - from) == fwd ? 1.0 : 0.0;
                f[13] = Sqs.Rank(to) == Sqs.Rank(from) ? 1.0 : 0.0;
            }
            if (kind == 5 || kind == 6)
            {
                if (Sqs.Rank(to) == Sqs.Rank(from) || Sqs.File(to) == Sqs.File(from))
                    f[14] = Math.Abs(to - from) / 8.0;
            }

            f[15] = IsHomeSquare(kind, side, to) ? 1.0 : 0.0;

            if (history != null && history.Count > 0)
            {
                Move last = history[history.Count - 1];
                if (last.From == to && last.To == from) f[16] = 1.0;
                for (int i = 0; i < history.Count; i++)
                {
                    if (history[i].From == from && history[i].To == to) { f[17] = 1.0; break; }
                }
            }

            int tf = Sqs.File(to);
            f[18] = (tf == 3 || tf == 4 || tf == 5) ? 1.0 : 0.0;
            int tr = Sqs.Rank(to);
            f[19] = (side == 0 ? tr >= 5 : tr <= 4) ? 1.0 : 0.0;

            bool attacksBig = false;
            {
                nb.GenPseudo(side, buf);
                for (int i = 0; i < buf.Count; i++)
                {
                    if (buf[i].From != to) continue;
                    byte tgt = nb.Sq[buf[i].To];
                    if (tgt != 0 && Pc.Side(tgt) != side && Math.Min(Pc.Value(tgt), 9) >= 4) { attacksBig = true; break; }
                }
            }
            f[20] = attacksBig ? 1.0 : 0.0;

            int homeRank = side == 0 ? 0 : 9;
            f[21] = (ply < 20 && Sqs.Rank(from) == homeRank) ? 1.0 : 0.0;
            f[22] = cap != 0 ? 1.0 : 0.0;
            f[23] = 1.0;
        }
    }
}

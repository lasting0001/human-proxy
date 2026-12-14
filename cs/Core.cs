// Core.cs - 棋盘、走法、走法生成、FEN、Zobrist
// 坐标: sq = rank*9 + file, rank 0 = 红方底线, rank 9 = 黑方底线
// 红方向上(rank 增大), 黑方向下(rank 减小)
using System;
using System.Collections.Generic;
using System.Text;

namespace HumanProxy
{
    public static class Sqs
    {
        public const int None = -1;
        public static int Of(int r, int f) { return r * 9 + f; }
        public static int Rank(int sq) { return sq / 9; }
        public static int File(int sq) { return sq % 9; }
        public static bool On(int r, int f) { return r >= 0 && r <= 9 && f >= 0 && f <= 8; }
    }

    // 棋子: 1..7 红(帅仕相马车炮兵), 9..15 黑(同序 +8); 0 = 空
    public static class Pc
    {
        public const byte Empty = 0;
        public const byte RKing = 1, RAdv = 2, REle = 3, RHorse = 4, RRook = 5, RCannon = 6, RPawn = 7;
        public const byte BKing = 9, BAdv = 10, BEle = 11, BHorse = 12, BRook = 13, BCannon = 14, BPawn = 15;

        public static int Kind(byte pc) { return pc & 7; }        // 1..7
        public static int Side(byte pc) { return pc >> 3; }        // 0 红 1 黑
        public static int Index(byte pc) { return (pc & 7) - 1 + ((pc >> 3) * 7); } // 0..13
        public static bool IsRed(byte pc) { return pc != 0 && (pc >> 3) == 0; }
        public static bool IsBlack(byte pc) { return pc != 0 && (pc >> 3) == 1; }
        // 子力价值(单位: 兵=1)
        public static int Value(byte pc)
        {
            if (pc == 0) return 0;
            switch (pc & 7)
            {
                case 1: return 100;  // 帅(仅用于排序, 实际不参与交换)
                case 2: return 2;
                case 3: return 2;
                case 4: return 4;
                case 5: return 9;
                case 6: return 5;
                case 7: return 1;
            }
            return 0;
        }
    }

    public struct Move
    {
        public readonly ushort Raw;
        public Move(int from, int to) { Raw = (ushort)((from << 8) | to); }
        public Move(ushort raw) { Raw = raw; }
        public int From { get { return (Raw >> 8) & 0xFF; } }
        public int To { get { return Raw & 0xFF; } }
        public bool IsNull { get { return Raw == 0; } }
        public static readonly Move Null = new Move(0);

        public override string ToString()
        {
            if (Raw == 0) return "0000";
            return SqName(From) + SqName(To);
        }
        public static string SqName(int sq)
        {
            int r = Sqs.Rank(sq), f = Sqs.File(sq);
            return new string(new char[] { (char)('a' + f), (char)('0' + r) });
        }
        public static bool TryParse(string s, out Move m)
        {
            m = Null;
            if (s == null || s.Length < 4) return false;
            int f1 = s[0] - 'a', r1 = s[1] - '0', f2 = s[2] - 'a', r2 = s[3] - '0';
            if (f1 < 0 || f1 > 8 || f2 < 0 || f2 > 8 || r1 < 0 || r1 > 9 || r2 < 0 || r2 > 9) return false;
            m = new Move(Sqs.Of(r1, f1), Sqs.Of(r2, f2));
            return true;
        }
    }

    public static class Zobrist
    {
        // splitmix64, 种子固定 —— Python 侧 tools/build_data.py 必须完全一致
        public const ulong Seed = 0x9E3779B97F4A7C15UL;
        public static readonly ulong[] T = new ulong[14 * 90 + 1];
        static Zobrist()
        {
            ulong s = Seed;
            for (int i = 0; i < T.Length; i++) T[i] = Next(ref s);
        }
        static ulong Next(ref ulong state)
        {
            state += 0x9E3779B97F4A7C15UL;
            ulong z = state;
            z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
            z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
            return z ^ (z >> 31);
        }
        public static ulong Key(byte pc, int sq) { return T[Pc.Index(pc) * 90 + sq]; }
        public static ulong SideKey { get { return T[14 * 90]; } }
    }

    public sealed class Board
    {
        public readonly byte[] Sq = new byte[90];
        public int Side;            // 0 红 1 黑
        public ulong Hash;

        public Board Clone() { Board b = new Board(); Array.Copy(Sq, b.Sq, 90); b.Side = Side; b.Hash = Hash; return b; }

        public static Board Start()
        {
            Board b = new Board();
            // 1=帅 2=仕 3=相 4=马 5=车 6=炮 7=兵
            int[] order = new int[] { 5, 4, 3, 2, 1, 2, 3, 4, 5 };
            for (int f = 0; f < 9; f++)
            {
                b.Sq[Sqs.Of(0, f)] = (byte)order[f];
                b.Sq[Sqs.Of(9, f)] = (byte)(order[f] + 8);
            }
            b.Sq[Sqs.Of(2, 1)] = Pc.RCannon; b.Sq[Sqs.Of(2, 7)] = Pc.RCannon;
            b.Sq[Sqs.Of(7, 1)] = Pc.BCannon; b.Sq[Sqs.Of(7, 7)] = Pc.BCannon;
            for (int i = 0; i < 5; i++)
            {
                b.Sq[Sqs.Of(3, i * 2)] = Pc.RPawn;
                b.Sq[Sqs.Of(6, i * 2)] = Pc.BPawn;
            }
            b.Side = 0;
            b.Hash = b.ComputeHash();
            return b;
        }

        public ulong ComputeHash()
        {
            ulong h = 0;
            for (int i = 0; i < 90; i++)
                if (Sq[i] != 0) h ^= Zobrist.Key(Sq[i], i);
            if (Side == 1) h ^= Zobrist.SideKey;
            return h;
        }

        public void Make(Move m)
        {
            int f = m.From, t = m.To;
            byte pc = Sq[f];
            byte cap = Sq[t];
            if (cap != 0) Hash ^= Zobrist.Key(cap, t);
            Hash ^= Zobrist.Key(pc, f) ^ Zobrist.Key(pc, t) ^ Zobrist.SideKey;
            Sq[t] = pc;
            Sq[f] = 0;
            Side ^= 1;
        }

        public bool InPalace(int r, int f, int side)
        {
            if (f < 3 || f > 5) return false;
            return side == 0 ? (r >= 0 && r <= 2) : (r >= 7 && r <= 9);
        }

        public int KingSq(int side)
        {
            byte k = (byte)(side == 0 ? Pc.RKing : Pc.BKing);
            for (int i = 0; i < 90; i++) if (Sq[i] == k) return i;
            return -1;
        }

        public bool KingsFace()
        {
            int rk = KingSq(0), bk = KingSq(1);
            if (rk < 0 || bk < 0) return false;
            int rf = Sqs.File(rk), bf = Sqs.File(bk);
            if (rf != bf) return false;
            int r0 = Sqs.Rank(rk), r1 = Sqs.Rank(bk);
            int lo = Math.Min(r0, r1), hi = Math.Max(r0, r1);
            for (int r = lo + 1; r < hi; r++)
                if (Sq[Sqs.Of(r, rf)] != 0) return false;
            return true;
        }

        /// 伪合法走法(不过滤自杀)
        public void GenPseudo(int side, List<Move> outList)
        {
            outList.Clear();
            for (int from = 0; from < 90; from++)
            {
                byte pc = Sq[from];
                if (pc == 0 || Pc.Side(pc) != side) continue;
                int r = Sqs.Rank(from), f = Sqs.File(from);
                switch (pc & 7)
                {
                    case 1: GenKing(side, r, f, from, outList); break;
                    case 2: GenAdv(side, r, f, from, outList); break;
                    case 3: GenEle(side, r, f, from, outList); break;
                    case 4: GenHorse(side, r, f, from, outList); break;
                    case 5: GenRook(side, r, f, from, outList); break;
                    case 6: GenCannon(side, r, f, from, outList); break;
                    case 7: GenPawn(side, r, f, from, outList); break;
                }
            }
        }

        void AddIfOk(int from, int r, int f, int side, List<Move> outList)
        {
            if (!Sqs.On(r, f)) return;
            byte t = Sq[Sqs.Of(r, f)];
            if (t != 0 && Pc.Side(t) == side) return;
            outList.Add(new Move(from, Sqs.Of(r, f)));
        }

        void GenKing(int side, int r, int f, int from, List<Move> o)
        {
            if (Sqs.On(r + 1, f) && InPalace(r + 1, f, side)) AddIfOk(from, r + 1, f, side, o);
            if (Sqs.On(r - 1, f) && InPalace(r - 1, f, side)) AddIfOk(from, r - 1, f, side, o);
            if (Sqs.On(r, f + 1) && InPalace(r, f + 1, side)) AddIfOk(from, r, f + 1, side, o);
            if (Sqs.On(r, f - 1) && InPalace(r, f - 1, side)) AddIfOk(from, r, f - 1, side, o);
            // 将帅照面吃对方的将(纳入伪合法, 由 KingsFace 过滤)
            int dir = side == 0 ? 1 : -1;
            for (int rr = r + dir; rr >= 0 && rr <= 9; rr += dir)
            {
                byte t = Sq[Sqs.Of(rr, f)];
                if (t == 0) continue;
                if ((t & 7) == 1 && Pc.Side(t) != side) o.Add(new Move(from, Sqs.Of(rr, f)));
                break;
            }
        }

        void GenAdv(int side, int r, int f, int from, List<Move> o)
        {
            int[,] d = new int[,] { { 1, 1 }, { 1, -1 }, { -1, 1 }, { -1, -1 } };
            for (int i = 0; i < 4; i++)
            {
                int nr = r + d[i, 0], nf = f + d[i, 1];
                if (Sqs.On(nr, nf) && InPalace(nr, nf, side)) AddIfOk(from, nr, nf, side, o);
            }
        }

        void GenEle(int side, int r, int f, int from, List<Move> o)
        {
            int[,] d = new int[,] { { 2, 2 }, { 2, -2 }, { -2, 2 }, { -2, -2 } };
            for (int i = 0; i < 4; i++)
            {
                int nr = r + d[i, 0], nf = f + d[i, 1];
                if (!Sqs.On(nr, nf)) continue;
                if (side == 0 && nr > 4) continue;
                if (side == 1 && nr < 5) continue;
                if (Sq[Sqs.Of(r + d[i, 0] / 2, f + d[i, 1] / 2)] != 0) continue; // 塞象眼
                AddIfOk(from, nr, nf, side, o);
            }
        }

        void GenHorse(int side, int r, int f, int from, List<Move> o)
        {
            int[,] d = new int[,] { { 2, 1 }, { 2, -1 }, { -2, 1 }, { -2, -1 }, { 1, 2 }, { 1, -2 }, { -1, 2 }, { -1, -2 } };
            for (int i = 0; i < 8; i++)
            {
                int dr = d[i, 0], df = d[i, 1];
                int nr = r + dr, nf = f + df;
                if (!Sqs.On(nr, nf)) continue;
                int lr = Math.Abs(dr) == 2 ? r + dr / 2 : r;
                int lf = Math.Abs(dr) == 2 ? f : f + df / 2;
                if (Sq[Sqs.Of(lr, lf)] != 0) continue; // 蹩马腿
                AddIfOk(from, nr, nf, side, o);
            }
        }

        void GenRook(int side, int r, int f, int from, List<Move> o)
        {
            int[,] d = new int[,] { { 1, 0 }, { -1, 0 }, { 0, 1 }, { 0, -1 } };
            for (int i = 0; i < 4; i++)
            {
                int nr = r + d[i, 0], nf = f + d[i, 1];
                while (Sqs.On(nr, nf))
                {
                    byte t = Sq[Sqs.Of(nr, nf)];
                    if (t == 0) o.Add(new Move(from, Sqs.Of(nr, nf)));
                    else { if (Pc.Side(t) != side) o.Add(new Move(from, Sqs.Of(nr, nf))); break; }
                    nr += d[i, 0]; nf += d[i, 1];
                }
            }
        }

        void GenCannon(int side, int r, int f, int from, List<Move> o)
        {
            int[,] d = new int[,] { { 1, 0 }, { -1, 0 }, { 0, 1 }, { 0, -1 } };
            for (int i = 0; i < 4; i++)
            {
                int nr = r + d[i, 0], nf = f + d[i, 1];
                bool screen = false;
                while (Sqs.On(nr, nf))
                {
                    byte t = Sq[Sqs.Of(nr, nf)];
                    if (!screen)
                    {
                        if (t == 0) o.Add(new Move(from, Sqs.Of(nr, nf)));
                        else screen = true;
                    }
                    else if (t != 0)
                    {
                        if (Pc.Side(t) != side) o.Add(new Move(from, Sqs.Of(nr, nf)));
                        break;
                    }
                    nr += d[i, 0]; nf += d[i, 1];
                }
            }
        }

        void GenPawn(int side, int r, int f, int from, List<Move> o)
        {
            int fwd = side == 0 ? 1 : -1;
            bool crossed = side == 0 ? r >= 5 : r <= 4;
            AddIfOk(from, r + fwd, f, side, o);
            if (crossed)
            {
                AddIfOk(from, r, f + 1, side, o);
                AddIfOk(from, r, f - 1, side, o);
            }
        }

        /// 指定方格是否被 by 方攻击
        public bool Attacked(int sq, int by, List<Move> buf)
        {
            GenPseudo(by, buf);
            for (int i = 0; i < buf.Count; i++) if (buf[i].To == sq) return true;
            return false;
        }

        public bool InCheck(int side, List<Move> buf)
        {
            int k = KingSq(side);
            if (k < 0) return false;
            if (KingsFace()) return true;
            GenPseudo(side ^ 1, buf);
            for (int i = 0; i < buf.Count; i++) if (buf[i].To == k) return true;
            return false;
        }

        public List<Move> LegalMoves()
        {
            List<Move> pseudo = new List<Move>(128);
            GenPseudo(Side, pseudo);
            List<Move> legal = new List<Move>(pseudo.Count);
            List<Move> buf = new List<Move>(128);
            for (int i = 0; i < pseudo.Count; i++)
            {
                Board nb = this.Clone();
                nb.Make(pseudo[i]);
                int k = nb.KingSq(Side);
                if (k >= 0 && nb.Attacked(k, Side ^ 1, buf)) continue;
                if (nb.KingsFace()) continue;
                legal.Add(pseudo[i]);
            }
            return legal;
        }

        public static bool IsLegal(Board b, Move m)
        {
            List<Move> pseudo = new List<Move>(128);
            b.GenPseudo(b.Side, pseudo);
            bool found = false;
            for (int i = 0; i < pseudo.Count; i++) if (pseudo[i].Raw == m.Raw) { found = true; break; }
            if (!found) return false;
            Board nb = b.Clone();
            nb.Make(m);
            List<Move> buf = new List<Move>(128);
            int k = nb.KingSq(b.Side);
            if (k >= 0 && nb.Attacked(k, b.Side ^ 1, buf)) return false;
            return !nb.KingsFace();
        }

        // ---------- FEN ----------
        public static Board FromFen(string fen)
        {
            Board b = new Board();
            string[] parts = fen.Trim().Split(new char[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0) return Start();
            string[] rows = parts[0].Split('/');
            if (rows.Length != 10) return null;
            for (int i = 0; i < 10; i++)
            {
                int r = 9 - i;   // FEN 首行为黑方底线
                int f = 0;
                string row = rows[i];
                for (int j = 0; j < row.Length; j++)
                {
                    char c = row[j];
                    if (c >= '0' && c <= '9') { f += (c - '0'); continue; }
                    byte pc = 0;
                    switch (char.ToUpperInvariant(c))
                    {
                        case 'K': pc = 1; break;
                        case 'A': pc = 2; break;
                        case 'B': case 'E': pc = 3; break;
                        case 'N': case 'H': pc = 4; break;
                        case 'R': pc = 5; break;
                        case 'C': pc = 6; break;
                        case 'P': pc = 7; break;
                        default: return null;
                    }
                    if (char.IsLower(c)) pc = (byte)(pc + 8);
                    if (f > 8 || !Sqs.On(r, f)) return null;
                    b.Sq[Sqs.Of(r, f)] = pc;
                    f++;
                }
            }
            b.Side = (parts.Length > 1 && parts[1] == "b") ? 1 : 0;
            if (b.KingSq(0) < 0 || b.KingSq(1) < 0) return null;
            b.Hash = b.ComputeHash();
            return b;
        }

        public string ToFen()
        {
            StringBuilder sb = new StringBuilder();
            for (int i = 0; i < 10; i++)
            {
                int r = 9 - i;
                int empty = 0;
                for (int f = 0; f < 9; f++)
                {
                    byte pc = Sq[Sqs.Of(r, f)];
                    if (pc == 0) { empty++; continue; }
                    if (empty > 0) { sb.Append(empty); empty = 0; }
                    char c2 = KindChar(pc & 7);
                    sb.Append(Pc.Side(pc) == 0 ? char.ToUpperInvariant(c2) : char.ToLowerInvariant(c2));
                }
                if (empty > 0) sb.Append(empty);
                if (i < 9) sb.Append('/');
            }
            sb.Append(Side == 0 ? " w" : " b");
            sb.Append(" - - 0 1");
            return sb.ToString();
        }

        static char KindChar(int kind)
        {
            switch (kind)
            {
                case 1: return 'k';
                case 2: return 'a';
                case 3: return 'b';
                case 4: return 'n';
                case 5: return 'r';
                case 6: return 'c';
                case 7: return 'p';
            }
            return '?';
        }
    }
}

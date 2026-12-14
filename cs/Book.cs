// Book.cs - 开局库(棋谱先验 L1) 读取与查找
// 资源格式(嵌入资源 book.bin):
//   [12B 头] magic "HPBK" | version u8 | flags u8(bit0=body deflate) | maxPly u8 | reserved u8 | bodyLen u32
//   [body]   count u32 | payloadLen u32 | keys[count*6](u48 小端升序) | offsets[count*3](payload 内偏移) | payload
//   [entry]  n u8 | pad u8 | n*(move u16 小端, weight u8)
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;

namespace HumanProxy
{
    public sealed class BookHit
    {
        public Move[] Moves;
        public byte[] Weights;
        public int Count { get { return Moves == null ? 0 : Moves.Length; } }
        public int TopWeight;   // 首选权重
    }

    public sealed class OpeningBook
    {
        public int MaxPly = 24;
        public int Count;
        ulong[] keys;
        int[] offsets;
        byte[] body;
        int payloadBase;

        public static OpeningBook Load(byte[] raw)
        {
            if (raw == null || raw.Length < 12) return null;
            if (raw[0] != 'H' || raw[1] != 'P' || raw[2] != 'B' || raw[3] != 'K') return null;
            int version = raw[4];
            if (version != 1) return null;
            int flags = raw[5];
            int bodyLen = BitConverter.ToInt32(raw, 8);
            byte[] bodyBuf;
            if ((flags & 1) != 0)
            {
                byte[] comp = new byte[raw.Length - 12];
                Array.Copy(raw, 12, comp, 0, comp.Length);
                using (MemoryStream ms = new MemoryStream(comp))
                using (DeflateStream ds = new DeflateStream(ms, CompressionMode.Decompress))
                {
                    bodyBuf = ReadAll(ds, bodyLen);
                }
            }
            else
            {
                bodyBuf = new byte[raw.Length - 12];
                Array.Copy(raw, 12, bodyBuf, 0, bodyBuf.Length);
            }
            if (bodyBuf.Length < 8) return null;

            OpeningBook b = new OpeningBook();
            b.MaxPly = raw[6];
            b.Count = BitConverter.ToInt32(bodyBuf, 0);
            int payloadLen = BitConverter.ToInt32(bodyBuf, 4);
            if (b.Count <= 0) return null;
            int keysLen = b.Count * 6;
            int offLen = b.Count * 3;
            long need = 8L + keysLen + offLen + payloadLen;
            if (bodyBuf.Length < need) return null;

            b.keys = new ulong[b.Count];
            int p = 8;
            for (int i = 0; i < b.Count; i++)
            {
                ulong k = 0;
                for (int j = 0; j < 6; j++) k |= ((ulong)bodyBuf[p + j]) << (8 * j);
                b.keys[i] = k;
                p += 6;
            }
            b.offsets = new int[b.Count];
            for (int i = 0; i < b.Count; i++)
            {
                int v = bodyBuf[p] | (bodyBuf[p + 1] << 8) | (bodyBuf[p + 2] << 16);
                b.offsets[i] = v;
                p += 3;
            }
            b.payloadBase = p;
            b.body = bodyBuf;
            return b;
        }

        static byte[] ReadAll(Stream s, int expect)
        {
            MemoryStream ms = new MemoryStream(expect > 0 ? expect : 4096);
            byte[] buf = new byte[16384];
            int n;
            while ((n = s.Read(buf, 0, buf.Length)) > 0) ms.Write(buf, 0, n);
            return ms.ToArray();
        }

        static ulong Truncate(ulong h) { return h & 0xFFFFFFFFFFFFUL; } // 低 48bit

        /// 查找局面(按当前 Zobrist 哈希)。命中返回 true。
        public bool TryLookup(ulong hash, out BookHit hit)
        {
            hit = null;
            if (keys == null || Count == 0) return false;
            ulong key = Truncate(hash);
            int lo = 0, hi = Count - 1, found = -1;
            while (lo <= hi)
            {
                int mid = lo + ((hi - lo) >> 1);
                ulong k = keys[mid];
                if (k == key) { found = mid; break; }
                if (k < key) lo = mid + 1; else hi = mid - 1;
            }
            if (found < 0) return false;

            int off = payloadBase + offsets[found];
            if (off + 2 > body.Length) return false;
            int n = body[off];
            if (n <= 0 || n > 32) return false;
            if (off + 2 + n * 3 > body.Length) return false;
            BookHit h = new BookHit();
            h.Moves = new Move[n];
            h.Weights = new byte[n];
            int q = off + 2;
            int top = 0;
            for (int i = 0; i < n; i++)
            {
                ushort raw = (ushort)(body[q] | (body[q + 1] << 8));
                byte w = body[q + 2];
                h.Moves[i] = new Move(raw);
                h.Weights[i] = w;
                if (w > top) top = w;
                q += 3;
            }
            h.TopWeight = top;
            hit = h;
            return true;
        }
    }
}

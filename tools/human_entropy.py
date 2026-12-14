# -*- coding: utf-8 -*-
"""Measure human move entropy / concentration per ply (how predictable are humans)."""
import sys, os, math, collections, sqlite3, random
sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import xq

random.seed(20261215)
Z = [[random.getrandbits(64) for _ in range(90)] for _ in range(14)]
SIDE = random.getrandbits(64)
PIECE_ID = {'R': 0, 'H': 1, 'E': 2, 'A': 3, 'K': 4, 'C': 5, 'S': 6}
MAXP = int(sys.argv[1]) if len(sys.argv) > 1 else 16
MINVIS = int(sys.argv[2]) if len(sys.argv) > 2 else 20

def pid(pc):
    return PIECE_ID[pc[1]] + (7 if pc[0] == xq.BLK else 0)

db = r'D:/Files/Work/WorkBuddy/象棋拟人代理/原始棋谱数据/moonrivermasters/moonrivermasters.ocgdb.db3'
con = sqlite3.connect('file:%s?mode=ro' % db, uri=True)
tab = [collections.defaultdict(collections.Counter) for _ in range(MAXP)]
for gid, blob, fen in con.execute('select ID, Moves2, FEN from Games'):
    if fen:
        continue
    b = xq.new_board()
    h = 0
    for sq in range(90):
        if b[sq]:
            h ^= Z[pid(b[sq])][sq]
    h ^= SIDE
    for ply, mv in enumerate(xq.decode_blob(blob)):
        if ply >= MAXP:
            break
        f, t = mv
        if b[f] is None:
            break
        tab[ply][h][mv] += 1
        pc = b[f]; cap = b[t]
        if cap:
            h ^= Z[pid(cap)][t]
        h ^= Z[pid(pc)][f] ^ Z[pid(pc)][t] ^ SIDE
        b[t] = pc; b[f] = None

print('ply  positions  sampled  H(bits)  top1%  top2%  avgMoves')
for ply in range(MAXP):
    hs, t1, t2, nm = [], [], [], []
    for h, c in tab[ply].items():
        tot = sum(c.values())
        if tot < MINVIS:
            continue
        ps = [v / tot for v in c.values()]
        hs.append(-sum(p * math.log2(p) for p in ps if p > 0))
        srt = sorted(ps, reverse=True)
        t1.append(srt[0]); t2.append(sum(srt[:2])); nm.append(len(ps))
    if not hs:
        continue
    print('%3d %10d %8d %8.2f %6.1f %6.1f %8.2f' % (
        ply + 1, len(tab[ply]), len(hs), sum(hs) / len(hs),
        100 * sum(t1) / len(t1), 100 * sum(t2) / len(t2), sum(nm) / len(nm)))

# -*- coding: utf-8 -*-
"""Book-size feasibility study: how many distinct positions do we see, how often,
and how big would an embedded opening book be?"""
import sys, os, sqlite3, collections, time, random
sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import xq

random.seed(20261215)
Z = [[random.getrandbits(64) for _ in range(90)] for _ in range(14)]
SIDE = random.getrandbits(64)
PIECE_ID = {'R': 0, 'H': 1, 'E': 2, 'A': 3, 'K': 4, 'C': 5, 'S': 6}
MAXPLY = int(sys.argv[1]) if len(sys.argv) > 1 else 30

def pid(pc):
    return PIECE_ID[pc[1]] + (7 if pc[0] == xq.BLK else 0)

def main():
    db = r'D:/Files/Work/WorkBuddy/象棋拟人代理/原始棋谱数据/moonrivermasters/moonrivermasters.ocgdb.db3'
    con = sqlite3.connect('file:%s?mode=ro' % db, uri=True)
    # per-depth: dict hash -> Counter(move)
    tab = [collections.defaultdict(collections.Counter) for _ in range(MAXPLY + 1)]
    t0 = time.time()
    ngames = 0
    anomalies = collections.Counter()
    bad_games = 0
    for gid, blob in con.execute('select ID, Moves2 from Games'):
        b = xq.new_board()
        h = 0
        for sq in range(90):
            if b[sq]:
                h ^= Z[pid(b[sq])][sq]
        h ^= SIDE
        ngames += 1
        moves = xq.decode_blob(blob)
        broken = False
        for ply, mv in enumerate(moves):
            if ply >= MAXPLY:
                break
            f, t = mv
            if b[f] is None:
                anomalies['empty_from'] += 1
                broken = True
                break
            tab[ply][h][mv] += 1
            pc = b[f]
            cap = b[t]
            if cap is not None:
                h ^= Z[pid(cap)][t]
            h ^= Z[pid(pc)][f] ^ Z[pid(pc)][t] ^ SIDE
            b[t] = pc
            b[f] = None
        if broken:
            bad_games += 1
        if ngames % 20000 == 0:
            print('  ...%d games %.0fs' % (ngames, time.time() - t0), flush=True)
    print('games %d in %.1fs, unusable %d, anomalies %s' % (ngames, time.time() - t0, bad_games, dict(anomalies)))
    print('games %d in %.1fs' % (ngames, time.time() - t0))

    print('\nply  positions   visits   >=2      >=3      >=5     avgMoves')
    tot_entries = 0
    for ply in range(min(MAXPLY, 30)):
        d = tab[ply]
        if not d:
            continue
        vis = sum(sum(c.values()) for c in d.values())
        c2 = sum(1 for c in d.values() if sum(c.values()) >= 2)
        c3 = sum(1 for c in d.values() if sum(c.values()) >= 3)
        c5 = sum(1 for c in d.values() if sum(c.values()) >= 5)
        avg = vis / max(1, len(d))
        print('%3d %10d %8d %8d %8d %8d %8.2f' % (ply + 1, len(d), vis, c2, c3, c5, avg))
        tot_entries += c3
    print('\nentries kept (count>=3): %d' % tot_entries)
    for keep in (2, 3, 5):
        n = sum(1 for ply in range(MAXPLY) for c in tab[ply].values() if sum(c.values()) >= keep)
        # 8B tag +1B count + up to 6 * (2B move + 1B weight)
        raw = n * (8 + 1 + 6 * 3)
        print('  keep>=%d: %d positions, raw %.1f MB, est.deflate %.1f MB' % (keep, n, raw / 1e6, raw / 1e6 * 0.42))
    # first move frequencies
    fm = collections.Counter()
    for c in tab[0].values():
        fm.update(c)
    print('\ntop first moves:', [(xq.mv_str(m), n) for m, n in fm.most_common(10)])
    print('distinct first moves:', len(fm))

if __name__ == '__main__':
    main()

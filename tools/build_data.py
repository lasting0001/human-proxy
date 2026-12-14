#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""build_data.py - 离线数据管线
OCGDB -> 校验回放 -> 开局库 book.bin / 特征先验 prior.txt / 自检向量 selftest.txt / 报告 report.json

与 C# 运行期共享的约定(必须逐位一致):
  * 坐标 sq = rank*9 + file, rank0 = 红方底线
  * 棋子 1..7 红(帅仕相马车炮兵), 9..15 黑
  * Zobrist: splitmix64, 种子 0x9E3779B97F4A7C15, 表长 14*90+1, 末项为走子方
  * 库键 = 哈希低 48 bit
用法: python tools/build_data.py [--games N] [--epochs N] [--no-train]
"""
import os, sys, math, random, struct, zlib, json, sqlite3, time, argparse
from collections import Counter

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
DB = os.path.join(ROOT, '原始棋谱数据', 'moonrivermasters', 'moonrivermasters.ocgdb.db3')
DATA = os.path.join(ROOT, 'data')

MASK = (1 << 64) - 1
SEED = 0x9E3779B97F4A7C15
MAXPLY_BOOK = 24
MIN_VISITS = 3
TOPN_BOOK = 6

VAL = {1: 100, 2: 2, 3: 2, 4: 4, 5: 9, 6: 5, 7: 1}


def build_zobrist():
    t = []
    s = SEED
    for _ in range(14 * 90 + 1):
        s = (s + SEED) & MASK
        z = s
        z = ((z ^ (z >> 30)) * 0xBF58476D1CE4E5B9) & MASK
        z = ((z ^ (z >> 27)) * 0x94D049BB133111EB) & MASK
        t.append((z ^ (z >> 31)) & MASK)
    return t


Z = build_zobrist()
SIDE_KEY = Z[14 * 90]


def pidx(pc):
    return (pc & 7) - 1 + ((pc >> 3) * 7)


class B(object):
    __slots__ = ('sq', 'side', 'h')

    def __init__(self):
        self.sq = bytearray(90)
        self.side = 0
        self.h = 0

    def clone(self):
        b = B()
        b.sq = bytearray(self.sq)
        b.side = self.side
        b.h = self.h
        return b

    def recompute(self):
        h = 0
        for i in range(90):
            pc = self.sq[i]
            if pc:
                h ^= Z[pidx(pc) * 90 + i]
        if self.side:
            h ^= SIDE_KEY
        self.h = h
        return h

    def make(self, mv):
        f = mv >> 8
        t = mv & 255
        pc = self.sq[f]
        cap = self.sq[t]
        if cap:
            self.h ^= Z[pidx(cap) * 90 + t]
        self.h ^= Z[pidx(pc) * 90 + f] ^ Z[pidx(pc) * 90 + t] ^ SIDE_KEY
        self.sq[t] = pc
        self.sq[f] = 0
        self.side ^= 1


def start_board():
    b = B()
    order = [5, 4, 3, 2, 1, 2, 3, 4, 5]
    for f in range(9):
        b.sq[f] = order[f]
        b.sq[81 + f] = order[f] + 8
    for f in (1, 7):
        b.sq[18 + f] = 6
        b.sq[63 + f] = 14
    for i in range(5):
        b.sq[27 + i * 2] = 7
        b.sq[54 + i * 2] = 15
    b.side = 0
    b.recompute()
    return b


FEN_CH = {'k': 1, 'a': 2, 'b': 3, 'e': 3, 'n': 4, 'h': 4, 'r': 5, 'c': 6, 'p': 7}


def from_fen(fen):
    b = B()
    parts = fen.split()
    rows = parts[0].split('/')
    if len(rows) != 10:
        return None
    for i, row in enumerate(rows):
        r = 9 - i
        f = 0
        for ch in row:
            if ch.isdigit():
                f += int(ch)
                continue
            low = ch.lower()
            if low not in FEN_CH:
                return None
            pc = FEN_CH[low]
            if ch.isupper():
                pc += 0
            else:
                pc += 8
            if f > 8:
                return None
            b.sq[r * 9 + f] = pc
            f += 1
    b.side = 1 if len(parts) > 1 and parts[1] == 'b' else 0
    b.recompute()
    return b


KIND_CH = '?kabnrcp'


def to_fen(b):
    out = []
    for i in range(10):
        r = 9 - i
        s = ''
        empty = 0
        for f in range(9):
            pc = b.sq[r * 9 + f]
            if pc == 0:
                empty += 1
                continue
            if empty:
                s += str(empty)
                empty = 0
            ch = KIND_CH[pc & 7]
            s += ch.upper() if (pc >> 3) == 0 else ch
        if empty:
            s += str(empty)
        out.append(s)
    return '/'.join(out) + (' w' if b.side == 0 else ' b') + ' - - 0 1'


def on(r, f):
    return 0 <= r <= 9 and 0 <= f <= 8


def in_palace(r, f, side):
    if not (3 <= f <= 5):
        return False
    return (0 <= r <= 2) if side == 0 else (7 <= r <= 9)


def gen_pseudo(b, side):
    out = []
    sq = b.sq
    for frm in range(90):
        pc = sq[frm]
        if pc == 0 or (pc >> 3) != side:
            continue
        r, f = divmod(frm, 9)
        kind = pc & 7
        if kind == 1:
            for dr, df in ((1, 0), (-1, 0), (0, 1), (0, -1)):
                nr, nf = r + dr, f + df
                if on(nr, nf) and in_palace(nr, nf, side):
                    t = sq[nr * 9 + nf]
                    if t == 0 or (t >> 3) != side:
                        out.append((frm << 8) | (nr * 9 + nf))
            d = 1 if side == 0 else -1
            rr = r + d
            while 0 <= rr <= 9:
                t = sq[rr * 9 + f]
                if t:
                    if (t & 7) == 1 and (t >> 3) != side:
                        out.append((frm << 8) | (rr * 9 + f))
                    break
                rr += d
        elif kind == 2:
            for dr, df in ((1, 1), (1, -1), (-1, 1), (-1, -1)):
                nr, nf = r + dr, f + df
                if on(nr, nf) and in_palace(nr, nf, side):
                    t = sq[nr * 9 + nf]
                    if t == 0 or (t >> 3) != side:
                        out.append((frm << 8) | (nr * 9 + nf))
        elif kind == 3:
            for dr, df in ((2, 2), (2, -2), (-2, 2), (-2, -2)):
                nr, nf = r + dr, f + df
                if not on(nr, nf):
                    continue
                if side == 0 and nr > 4:
                    continue
                if side == 1 and nr < 5:
                    continue
                if sq[(r + dr // 2) * 9 + (f + df // 2)]:
                    continue
                t = sq[nr * 9 + nf]
                if t == 0 or (t >> 3) != side:
                    out.append((frm << 8) | (nr * 9 + nf))
        elif kind == 4:
            for dr, df in ((2, 1), (2, -1), (-2, 1), (-2, -1), (1, 2), (1, -2), (-1, 2), (-1, -2)):
                nr, nf = r + dr, f + df
                if not on(nr, nf):
                    continue
                lr = r + dr // 2 if abs(dr) == 2 else r
                lf = f if abs(dr) == 2 else f + df // 2
                if sq[lr * 9 + lf]:
                    continue
                t = sq[nr * 9 + nf]
                if t == 0 or (t >> 3) != side:
                    out.append((frm << 8) | (nr * 9 + nf))
        elif kind == 5:
            for dr, df in ((1, 0), (-1, 0), (0, 1), (0, -1)):
                nr, nf = r + dr, f + df
                while on(nr, nf):
                    t = sq[nr * 9 + nf]
                    if t == 0:
                        out.append((frm << 8) | (nr * 9 + nf))
                    else:
                        if (t >> 3) != side:
                            out.append((frm << 8) | (nr * 9 + nf))
                        break
                    nr += dr
                    nf += df
        elif kind == 6:
            for dr, df in ((1, 0), (-1, 0), (0, 1), (0, -1)):
                nr, nf = r + dr, f + df
                screen = False
                while on(nr, nf):
                    t = sq[nr * 9 + nf]
                    if not screen:
                        if t == 0:
                            out.append((frm << 8) | (nr * 9 + nf))
                        else:
                            screen = True
                    elif t:
                        if (t >> 3) != side:
                            out.append((frm << 8) | (nr * 9 + nf))
                        break
                    nr += dr
                    nf += df
        elif kind == 7:
            fwd = 1 if side == 0 else -1
            crossed = r >= 5 if side == 0 else r <= 4
            targets = [(r + fwd, f)]
            if crossed:
                targets += [(r, f + 1), (r, f - 1)]
            for nr, nf in targets:
                if on(nr, nf):
                    t = sq[nr * 9 + nf]
                    if t == 0 or (t >> 3) != side:
                        out.append((frm << 8) | (nr * 9 + nf))
    return out


def king_sq(b, side):
    k = 1 if side == 0 else 9
    try:
        return b.sq.index(k)
    except ValueError:
        return -1


def kings_face(b):
    rk = king_sq(b, 0)
    bk = king_sq(b, 1)
    if rk < 0 or bk < 0:
        return False
    rf, bf = rk % 9, bk % 9
    if rf != bf:
        return False
    lo, hi = min(rk // 9, bk // 9), max(rk // 9, bk // 9)
    for r in range(lo + 1, hi):
        if b.sq[r * 9 + rf]:
            return False
    return True


def attacked(b, sq, by):
    for mv in gen_pseudo(b, by):
        if (mv & 255) == sq:
            return True
    return False


def legal_moves(b):
    side = b.side
    res = []
    for mv in gen_pseudo(b, side):
        nb = b.clone()
        nb.make(mv)
        k = king_sq(nb, side)
        if k >= 0 and attacked(nb, k, side ^ 1):
            continue
        if kings_face(nb):
            continue
        res.append(mv)
    return res


def is_legal(b, mv):
    for x in legal_moves(b):
        if x == mv:
            return True
    return False


# ---------------- 特征(与 C# PriorModel.Features 完全一致) ----------------
FEATURES = 24
ADV_HOME = (3, 5)
ELE_HOME = (2, 6)
HORSE_HOME = (1, 7)
ROOK_HOME = (0, 8)


def manh(a, b2):
    return abs(a // 9 - b2 // 9) + abs(a % 9 - b2 % 9)


def is_home(kind, side, sq):
    rank = 0 if side == 0 else 9
    if sq // 9 != rank:
        return False
    f = sq % 9
    files = None
    if kind == 2:
        files = ADV_HOME
    elif kind == 3:
        files = ELE_HOME
    elif kind == 4:
        files = HORSE_HOME
    elif kind == 5:
        files = ROOK_HOME
    else:
        return False
    return f in files


def features(b, mv, history):
    f = [0.0] * FEATURES
    frm = mv >> 8
    to = mv & 255
    pc = b.sq[frm]
    if pc == 0:
        f[23] = 1.0
        return f
    cap = b.sq[to]
    side = pc >> 3
    kind = pc & 7
    ply = len(history)

    f[kind - 1] = 1.0
    capv = 0 if cap == 0 else min(VAL[cap & 7], 9)
    f[7] = capv / 9.0

    nb = b.clone()
    nb.make(mv)
    ek = king_sq(nb, side ^ 1)
    ok = king_sq(nb, side)

    gives = False
    if ek >= 0:
        for x in gen_pseudo(nb, side):
            if (x & 255) == ek:
                gives = True
                break
    f[8] = 1.0 if gives else 0.0

    capv_mine = min(VAL[kind], 9)
    f[9] = 1.0 if (attacked(nb, to, side ^ 1) and capv <= capv_mine) else 0.0

    if ek >= 0:
        f[10] = (manh(frm, ek) - manh(to, ek)) / 18.0
    if ok >= 0:
        f[11] = (manh(frm, ok) - manh(to, ok)) / 18.0

    dlt = 9 if side == 0 else -9
    if kind == 7:
        f[12] = 1.0 if (to - frm) == dlt else 0.0
        f[13] = 1.0 if to // 9 == frm // 9 else 0.0
    if kind == 5 or kind == 6:
        if to // 9 == frm // 9 or to % 9 == frm % 9:
            f[14] = abs(to - frm) / 8.0
    f[15] = 1.0 if is_home(kind, side, to) else 0.0

    if history:
        last = history[-1]
        if (last >> 8) == to and (last & 255) == frm:
            f[16] = 1.0
        for x in history:
            if (x >> 8) == frm and (x & 255) == to:
                f[17] = 1.0
                break

    tf = to % 9
    f[18] = 1.0 if tf in (3, 4, 5) else 0.0
    tr = to // 9
    f[19] = 1.0 if (tr >= 5 if side == 0 else tr <= 4) else 0.0

    big = False
    for x in gen_pseudo(nb, side):
        if (x >> 8) != to:
            continue
        tgt = nb.sq[x & 255]
        if tgt and (tgt >> 3) != side and min(VAL[tgt & 7], 9) >= 4:
            big = True
            break
    f[20] = 1.0 if big else 0.0

    home_rank = 0 if side == 0 else 9
    f[21] = 1.0 if (ply < 20 and frm // 9 == home_rank) else 0.0
    f[22] = 1.0 if cap else 0.0
    f[23] = 1.0
    return f


# ---------------- OCGDB ----------------
def decode_blob(blob):
    n = len(blob) // 2
    out = []
    for i in range(n):
        v = blob[2 * i] | (blob[2 * i + 1] << 8)
        fs = v & 0x7F
        ts = (v >> 7) & 0x7F
        frm = (9 - fs // 9) * 9 + (fs % 9)
        to = (9 - ts // 9) * 9 + (ts % 9)
        out.append((frm << 8) | to)
    return out


def iter_games(con):
    """产出 (game_id, board0, moves, ok) ; ok=False 表示数据异常"""
    for gid, blob, fen, pc in con.execute('select ID, Moves2, FEN, PlyCount from Games'):
        if blob is None:
            continue
        if pc is not None and pc * 2 != len(blob):
            yield gid, None, None, False
            continue
        b = from_fen(fen) if fen else start_board()
        if b is None:
            yield gid, None, None, False
            continue
        moves = decode_blob(blob)
        # 轻量健全性: 起点必须有子
        bad = False
        bb = b.clone()
        for mv in moves:
            if bb.sq[mv >> 8] == 0:
                bad = True
                break
            bb.make(mv)
        if bad:
            yield gid, None, None, False
            continue
        yield gid, b, moves, True


# ---------------- 开局库 ----------------
def build_book(con, log):
    entries = {}
    ngames = 0
    nbad = 0
    for gid, b, moves, ok in iter_games(con):
        if not ok:
            nbad += 1
            continue
        ngames += 1
        for ply in range(min(MAXPLY_BOOK, len(moves))):
            key = b.h & 0xFFFFFFFFFFFF
            d = entries.get(key)
            if d is None:
                d = Counter()
                entries[key] = d
            d[moves[ply]] += 1
            b.make(moves[ply])
        if ngames % 20000 == 0:
            log('  book: %d games, %d positions' % (ngames, len(entries)))
    kept = {}
    for key, cnt in entries.items():
        tot = sum(cnt.values())
        if tot < MIN_VISITS:
            continue
        top = cnt.most_common(TOPN_BOOK)
        arr = []
        for mv, c in top:
            w = int(round(255.0 * c / tot))
            if w < 1:
                w = 1
            if w > 255:
                w = 255
            arr.append((mv, w))
        kept[key] = arr
    return kept, ngames, nbad


def write_book(path, kept):
    keys = sorted(kept.keys())
    payload = bytearray()
    offsets = []
    for k in keys:
        offsets.append(len(payload))
        arr = kept[k]
        payload.append(len(arr))
        payload.append(0)
        for mv, w in arr:
            payload += struct.pack('<H', mv)
            payload.append(w)
    head = struct.pack('<II', len(keys), len(payload))
    kb = bytearray()
    for k in keys:
        kb += k.to_bytes(6, 'little')
    ob = bytearray()
    for off in offsets:
        ob += off.to_bytes(3, 'little')
    body = head + bytes(kb) + bytes(ob) + bytes(payload)
    comp = zlib.compressobj(9, zlib.DEFLATED, -15)
    cbody = comp.compress(body) + comp.flush()
    header = b'HPBK' + bytes([1, 1, MAXPLY_BOOK, 0]) + struct.pack('<I', len(body))
    with open(path, 'wb') as fp:
        fp.write(header + cbody)
    return len(keys), len(body), len(header) + len(cbody)


# ---------------- 特征先验训练 ----------------
def collect_samples(con, max_games, max_ply, neg, rng, log):
    rows = []          # (label, features)
    games = 0
    plies = 0
    for gid, b, moves, ok in iter_games(con):
        if not ok:
            continue
        games += 1
        if games % 7 != 0:      # 抽 1/7 的对局做训练
            continue
        if games > max_games:
            break
        hist = []
        for ply in range(min(max_ply, len(moves))):
            mv = moves[ply]
            lm = legal_moves(b)
            if mv not in lm:
                break
            fv = features(b, mv, hist)
            rows.append((1, fv))
            others = [x for x in lm if x != mv]
            if others:
                rng.shuffle(others)
                for x in others[:neg]:
                    rows.append((0, features(b, x, hist)))
            b.make(mv)
            hist.append(mv)
            plies += 1
        if games % 700 == 0:
            log('  samples: %d games, %d plies, %d rows' % (games, plies, len(rows)))
    return rows, games, plies


def train(rows, epochs, l2=1e-4, lr0=0.12, log=None):
    w = [0.0] * FEATURES
    rng = random.Random(20261215)
    idx = list(range(len(rows)))
    n = len(rows)
    for ep in range(epochs):
        rng.shuffle(idx)
        lr = lr0 / (1.0 + 0.6 * ep)
        loss = 0.0
        for i in idx:
            y, x = rows[i]
            s = 0.0
            for k in range(FEATURES):
                s += w[k] * x[k]
            if s > 30:
                s = 30
            elif s < -30:
                s = -30
            p = 1.0 / (1.0 + math.exp(-s))
            g = p - y
            loss -= (y * math.log(max(p, 1e-12)) + (1 - y) * math.log(max(1 - p, 1e-12)))
            for k in range(FEATURES):
                if x[k] != 0.0:
                    w[k] -= lr * (g * x[k] + l2 * w[k])
        if log:
            log('  epoch %d: loss=%.4f lr=%.4f' % (ep + 1, loss / n, lr))
    return w


def write_prior(path, w):
    lines = ['# human-proxy prior v1', 'version 1', 'features %d' % FEATURES]
    for i, v in enumerate(w):
        lines.append('%d %.6f' % (i, v))
    with open(path, 'w', encoding='utf-8') as fp:
        fp.write('\n'.join(lines) + '\n')


# ---------------- 自检向量 ----------------
def write_selftest(path, con, limit=120):
    rng = random.Random(424242)
    out = ['# fen|move|history|f0..f23  (由 build_data.py 生成, 供 human-proxy --selftest 交叉校验)']
    # 固定样例: 初始局面若干手
    b = start_board()
    lm = legal_moves(b)
    hist = []
    for mv in lm[:6]:
        fv = features(b, mv, hist)
        out.append('%s|%s|%s|%s' % (to_fen(b), mv_str(mv), '-', ','.join('%.6f' % x for x in fv)))
    # 语料样例
    picked = 0
    for gid, bb, moves, ok in iter_games(con):
        if not ok:
            continue
        if rng.randint(0, 40) != 0:
            continue
        hist = []
        for ply in range(min(30, len(moves))):
            mv = moves[ply]
            if bb.sq[mv >> 8] == 0:
                break
            if rng.randint(0, 3) == 0:
                fv = features(bb, mv, hist)
                hs = '-'
                if hist:
                    hs = ' '.join(mv_str(x) for x in hist)
                out.append('%s|%s|%s|%s' % (to_fen(bb), mv_str(mv), hs, ','.join('%.6f' % x for x in fv)))
                picked += 1
            bb.make(mv)
            hist.append(mv)
            if picked >= limit:
                break
        if picked >= limit:
            break
    with open(path, 'w', encoding='utf-8') as fp:
        fp.write('\n'.join(out) + '\n')
    return picked


def mv_str(mv):
    frm = mv >> 8
    to = mv & 255
    return '%s%s' % (sq_name(frm), sq_name(to))


def sq_name(sq):
    return '%s%s' % (chr(ord('a') + sq % 9), chr(ord('0') + sq // 9))


# ---------------- 主流程 ----------------
def main():
    ap = argparse.ArgumentParser()
    ap.add_argument('--max-games', type=int, default=60000)
    ap.add_argument('--max-ply', type=int, default=40)
    ap.add_argument('--neg', type=int, default=6)
    ap.add_argument('--epochs', type=int, default=8)
    ap.add_argument('--no-train', action='store_true')
    ap.add_argument('--no-book', action='store_true')
    args = ap.parse_args()

    if not os.path.isdir(DATA):
        os.makedirs(DATA)

    def log(s):
        print(s, flush=True)

    t0 = time.time()
    con = sqlite3.connect('file:%s?mode=ro' % DB, uri=True)

    report = {}
    report['db'] = {
        'games_total': con.execute('select count(*) from Games').fetchone()[0],
        'players': con.execute('select count(*) from Players').fetchone()[0],
        'events': con.execute('select count(*) from Events').fetchone()[0],
        'plies_total': con.execute('select sum(PlyCount) from Games').fetchone()[0],
    }

    # 1) 开局库
    if not args.no_book:
        log('[1/4] 构建开局库 (ply<=%d, 频次>=%d, top%d)' % (MAXPLY_BOOK, MIN_VISITS, TOPN_BOOK))
        kept, ngames, nbad = build_book(con, log)
        n, rawsz, outsz = write_book(os.path.join(DATA, 'book.bin'), kept)
        log('  book: %d 条目, body %d B, 压缩后 %d B, 可用对局 %d, 异常 %d' % (n, rawsz, outsz, ngames, nbad))
        report['book'] = {'entries': n, 'body_bytes': rawsz, 'file_bytes': outsz,
                          'games_used': ngames, 'games_bad': nbad,
                          'max_ply': MAXPLY_BOOK, 'min_visits': MIN_VISITS, 'topn': TOPN_BOOK}
    else:
        log('[1/4] 跳过开局库')

    # 2) 样本 + 训练
    if not args.no_train:
        log('[2/4] 采集训练样本')
        rng = random.Random(12345)
        rows, games, plies = collect_samples(con, args.max_games, args.max_ply, args.neg, rng, log)
        log('  样本: %d 行 (正 %d / 负 %d), 来自 %d 局 / %d ply' % (
            len(rows), sum(1 for r in rows if r[0] == 1), sum(1 for r in rows if r[0] == 0), games, plies))
        log('[3/4] 训练条件先验(负采样逻辑回归)')
        w = train(rows, args.epochs, log=log)
        write_prior(os.path.join(DATA, 'prior.txt'), w)
        log('  prior.txt 已写出')
        report['prior'] = {'rows': len(rows), 'positives': sum(1 for r in rows if r[0] == 1),
                           'games': games, 'plies': plies, 'epochs': args.epochs,
                           'weights': [round(x, 6) for x in w]}
        # 训练集内的方向性检查 (top1 命中率, 粗估)
        hit = 0
        tot = 0
        for gid, b, moves, ok in iter_games(con):
            if not ok:
                continue
            if gid % 997 != 0:
                continue
            hist = []
            for ply in range(min(24, len(moves))):
                mv = moves[ply]
                lm = legal_moves(b)
                if mv not in lm:
                    break
                best = None
                bs = None
                for x in lm:
                    s = sum(w[k] * v for k, v in enumerate(features(b, x, hist)))
                    if bs is None or s > bs:
                        bs = s
                        best = x
                tot += 1
                if best == mv:
                    hit += 1
                b.make(mv)
                hist.append(mv)
        if tot:
            log('  prior top1 命中率(抽样 %d ply): %.1f%%' % (tot, 100.0 * hit / tot))
            report['prior']['top1_sample'] = round(100.0 * hit / tot, 2)
            report['prior']['top1_plies'] = tot
    else:
        log('[2/4][3/4] 跳过训练')

    # 3) 自检向量
    log('[4/4] 生成自检向量')
    n = write_selftest(os.path.join(DATA, 'selftest.txt'), con)
    log('  selftest.txt: %d 条' % n)
    report['selftest'] = {'cases': n}
    report['elapsed_sec'] = round(time.time() - t0, 1)

    with open(os.path.join(DATA, 'report.json'), 'w', encoding='utf-8') as fp:
        json.dump(report, fp, ensure_ascii=False, indent=2)
    log('完成, 用时 %.1fs' % (time.time() - t0))
    log('产物: data/book.bin, data/prior.txt, data/selftest.txt, data/report.json')


if __name__ == '__main__':
    main()

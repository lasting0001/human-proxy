# -*- coding: utf-8 -*-
"""Canonical xiangqi core for replaying OCGDB games.

Coordinate system (canonical, used everywhere below):
    sq = rank * 9 + file,  rank 0 = RED home rank, rank 9 = BLACK home rank
    RED moves toward increasing rank, BLACK toward decreasing rank.
"""
RED, BLK = 0, 1
BACK = 'RHEAKAEHR'

def new_board():
    b = [None] * 90
    for f in range(9):
        b[f] = (RED, BACK[f])
        b[81 + f] = (BLK, BACK[f])
    for f in (1, 7):
        b[18 + f] = (RED, 'C')
        b[63 + f] = (BLK, 'C')
    for f in (0, 2, 4, 6, 8):
        b[27 + f] = (RED, 'S')
        b[54 + f] = (BLK, 'S')
    return b

def on(r, f):
    return 0 <= r <= 9 and 0 <= f <= 8

def in_palace(r, f, side):
    if not (3 <= f <= 5):
        return False
    return (0 <= r <= 2) if side == RED else (7 <= r <= 9)

def gen(b, side):
    out = []
    for sq in range(90):
        pc = b[sq]
        if pc is None or pc[0] != side:
            continue
        r, f = divmod(sq, 9)
        t = pc[1]
        if t == 'R' or t == 'C':
            for dr, df in ((1, 0), (-1, 0), (0, 1), (0, -1)):
                nr, nf = r + dr, f + df
                screen = False
                while on(nr, nf):
                    tgt = b[nr * 9 + nf]
                    if t == 'R':
                        if tgt is None:
                            out.append((sq, nr * 9 + nf))
                        else:
                            if tgt[0] != side:
                                out.append((sq, nr * 9 + nf))
                            break
                    else:
                        if not screen:
                            if tgt is None:
                                out.append((sq, nr * 9 + nf))
                            else:
                                screen = True
                        elif tgt is not None:
                            if tgt[0] != side:
                                out.append((sq, nr * 9 + nf))
                            break
                    nr += dr; nf += df
        elif t == 'H':
            for dr, df in ((2, 1), (2, -1), (-2, 1), (-2, -1), (1, 2), (1, -2), (-1, 2), (-1, -2)):
                nr, nf = r + dr, f + df
                if not on(nr, nf):
                    continue
                lr, lf = (r + dr // 2, f) if abs(dr) == 2 else (r, f + df // 2)
                if b[lr * 9 + lf] is not None:
                    continue
                tgt = b[nr * 9 + nf]
                if tgt is None or tgt[0] != side:
                    out.append((sq, nr * 9 + nf))
        elif t == 'E':
            for dr, df in ((2, 2), (2, -2), (-2, 2), (-2, -2)):
                nr, nf = r + dr, f + df
                if not on(nr, nf):
                    continue
                if side == RED and nr > 4:
                    continue
                if side == BLK and nr < 5:
                    continue
                if b[(r + dr // 2) * 9 + (f + df // 2)] is not None:
                    continue
                tgt = b[nr * 9 + nf]
                if tgt is None or tgt[0] != side:
                    out.append((sq, nr * 9 + nf))
        elif t == 'A':
            for dr, df in ((1, 1), (1, -1), (-1, 1), (-1, -1)):
                nr, nf = r + dr, f + df
                if not on(nr, nf) or not in_palace(nr, nf, side):
                    continue
                tgt = b[nr * 9 + nf]
                if tgt is None or tgt[0] != side:
                    out.append((sq, nr * 9 + nf))
        elif t == 'K':
            for dr, df in ((1, 0), (-1, 0), (0, 1), (0, -1)):
                nr, nf = r + dr, f + df
                if not on(nr, nf) or not in_palace(nr, nf, side):
                    continue
                tgt = b[nr * 9 + nf]
                if tgt is None or tgt[0] != side:
                    out.append((sq, nr * 9 + nf))
            if side == RED:
                for nr in range(r + 1, 10):
                    p = b[nr * 9 + f]
                    if p is not None:
                        if p[1] == 'K':
                            out.append((sq, nr * 9 + f))
                        break
            else:
                for nr in range(r - 1, -1, -1):
                    p = b[nr * 9 + f]
                    if p is not None:
                        if p[1] == 'K':
                            out.append((sq, nr * 9 + f))
                        break
        elif t == 'S':
            fwd = 1 if side == RED else -1
            crossed = (r >= 5) if side == RED else (r <= 4)
            steps = [(fwd, 0)] + ([(0, 1), (0, -1)] if crossed else [])
            for dr, df in steps:
                nr, nf = r + dr, f + df
                if not on(nr, nf):
                    continue
                tgt = b[nr * 9 + nf]
                if tgt is None or tgt[0] != side:
                    out.append((sq, nr * 9 + nf))
    return out

def king_sq(b, side):
    for sq in range(90):
        pc = b[sq]
        if pc and pc[0] == side and pc[1] == 'K':
            return sq
    return -1

def do(b, mv):
    f, t = mv
    b[t] = b[f]
    b[f] = None

def attacked(b, sq, by):
    for mv in gen(b, by):
        if mv[1] == sq:
            return True
    return False

def legal(b, side):
    out = []
    for mv in gen(b, side):
        nb = list(b)
        do(nb, mv)
        k = king_sq(nb, side)
        if k >= 0 and attacked(nb, k, side ^ 1):
            continue
        out.append(mv)
    return out

def to_fen(b, side):
    sym = {'R': 'R', 'H': 'N', 'E': 'B', 'A': 'A', 'K': 'K', 'C': 'C', 'S': 'P'}
    rows = []
    for r in range(9, -1, -1):
        s = ''
        empty = 0
        for f in range(9):
            pc = b[r * 9 + f]
            if pc is None:
                empty += 1
            else:
                if empty:
                    s += str(empty); empty = 0
                ch = sym[pc[1]]
                s += ch if pc[0] == RED else ch.lower()
        if empty:
            s += str(empty)
        rows.append(s)
    return '/'.join(rows) + (' w' if side == RED else ' b')

def mv_str(mv):
    f, t = mv
    r1, f1 = divmod(f, 9)
    r2, f2 = divmod(t, 9)
    return '%d,%d->%d,%d' % (r1, f1, r2, f2)

# ---------- OCGDB move blob ----------
def decode_blob(blob):
    """14-bit packed LE: bits0-6 from, bits7-13 to, in DB coords (rank0 = black home)."""
    out = []
    for i in range(0, len(blob) - 1, 2):
        v = blob[i] | (blob[i + 1] << 8)
        fs = v & 0x7f
        ts = (v >> 7) & 0x7f
        # DB rank 0 = black home  ->  canonical rank = 9 - db_rank
        f = (9 - fs // 9) * 9 + (fs % 9)
        t = (9 - ts // 9) * 9 + (ts % 9)
        out.append((f, t))
    return out

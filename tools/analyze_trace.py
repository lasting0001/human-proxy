#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""analyze_trace.py - 从决策日志统计拟人度指标
用法: python tools/analyze_trace.py dist/trace.log [--json]
指标: ACPL(相对候选最优的损失)、熵、blunder 率、库使用率、尾部注入率、安全阀触发
"""
import sys, json, math, collections


def main():
    path = sys.argv[1] if len(sys.argv) > 1 else 'dist/trace.log'
    recs = []
    for line in open(path, encoding='utf-8', errors='replace'):
        i = line.find('decision {')
        if i < 0:
            continue
        try:
            recs.append(json.loads(line[i + 9:]))
        except Exception:
            pass
    if not recs:
        print('no decision records')
        return
    n = len(recs)
    losses = []
    ent = []
    tail = 0
    modes = collections.Counter()
    guards = collections.Counter()
    top1 = 0
    book_hit = 0
    cand_counts = []
    mate_recs = 0
    for r in recs:
        cand = r.get('cand') or []
        if not cand:
            continue
        cand_counts.append(len(cand))
        best = max(cand, key=lambda c: c['cp'])
        picked = None
        for c in cand:
            if c['mv'] == r['picked']:
                picked = c
                break
        if picked is None:
            continue
        if abs(best['cp']) > 8000 or abs(picked['cp']) > 8000:
            mate_recs += 1
            continue
        loss = max(0, best['cp'] - picked['cp'])
        losses.append(loss)
        ent.append(r.get('entropy', 0.0))
        if r.get('tail'):
            tail += 1
        modes[r.get('mode', '?')] += 1
        g = r.get('guard') or ''
        if g:
            guards[g] += 1
        if picked is best:
            top1 += 1
        if any(c.get('pb', 0) > 0 for c in cand):
            book_hit += 1

    m = len(losses)
    losses_sorted = sorted(losses)
    def pct(a, p):
        if not a:
            return 0
        return a[min(len(a) - 1, int(len(a) * p))]
    print('decisions        : %d (with candidates %d, mate-skipped %d)' % (n, m, mate_recs))
    print('ACPL             : %.1f cp' % (sum(losses) / m))
    print('loss p50/p90/p95 : %d / %d / %d cp' % (pct(losses_sorted, .5), pct(losses_sorted, .9), pct(losses_sorted, .95)))
    print('blunder(>200cp)  : %.1f%%' % (100.0 * sum(1 for x in losses if x > 200) / m))
    print('blunder(>100cp)  : %.1f%%' % (100.0 * sum(1 for x in losses if x > 100) / m))
    print('top1 pick rate   : %.1f%%' % (100.0 * top1 / m))
    print('entropy mean/p50 : %.2f / %.2f bit' % (sum(ent) / m, pct(sorted(ent), .5)))
    print('tail inject      : %.1f%%' % (100.0 * tail / m))
    print('book in cand     : %.1f%%' % (100.0 * book_hit / m))
    print('avg candidates   : %.1f' % (sum(cand_counts) / len(cand_counts)))
    print('modes            : %s' % dict(modes))
    if guards:
        print('guards           : %s' % dict(guards))


if __name__ == '__main__':
    main()

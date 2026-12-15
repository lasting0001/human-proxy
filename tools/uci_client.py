#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""uci_client.py - 黑盒测试客户端(模拟棋软)

用法:
  python tools/uci_client.py game   --exe dist/human-proxy.exe --games 4 --movetime 300
  python tools/uci_client.py match  --exe dist/human-proxy.exe --opponent <raw engine> --games 2 --movetime 300
  python tools/uci_client.py entropy --exe dist/human-proxy.exe --fen "<FEN>" --samples 40 --movetime 200
  python tools/uci_client.py smoke  --exe dist/human-proxy.exe          # 协议基本用例

判定: 被将死/无着判负, 300 手未分胜负判和。
"""
import os, sys, subprocess, time, json, random, argparse, collections, math

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import xq


class Engine(object):
    def __init__(self, exe, cwd=None, args=None):
        cmd = [exe] + (args or [])
        self.p = subprocess.Popen(cmd, cwd=cwd or os.path.dirname(os.path.abspath(exe)),
                                  stdin=subprocess.PIPE, stdout=subprocess.PIPE,
                                  stderr=subprocess.DEVNULL, bufsize=1,
                                  universal_newlines=True, encoding='utf-8', errors='replace')
        self.lines = []

    def send(self, s):
        try:
            self.p.stdin.write(s + '\n')
            self.p.stdin.flush()
        except Exception:
            pass

    def read_until(self, token, timeout=20.0):
        t0 = time.time()
        while time.time() - t0 < timeout:
            line = self.p.stdout.readline()
            if not line:
                if self.p.poll() is not None:
                    return None
                continue
            line = line.rstrip('\n')
            self.lines.append(line)
            if line == token or line.startswith(token):
                return line
        return None

    def quit(self):
        self.send('quit')
        try:
            self.p.wait(timeout=5)
        except Exception:
            try:
                self.p.kill()
            except Exception:
                pass


def uci_of(mv):
    f, t = mv
    return '%s%s%s%s' % (chr(ord('a') + f % 9), str(f // 9), chr(ord('a') + t % 9), str(t // 9))


def parse_uci(s):
    if not s or len(s) < 4:
        return None
    try:
        f = (ord(s[1]) - ord('0')) * 9 + (ord(s[0]) - ord('a'))
        t = (ord(s[3]) - ord('0')) * 9 + (ord(s[2]) - ord('a'))
    except Exception:
        return None
    if not (0 <= f < 90 and 0 <= t < 90):
        return None
    return (f, t)


def handshake(e, name):
    e.send('uci')
    ok = e.read_until('uciok', 30)
    if ok is None:
        raise RuntimeError('%s: no uciok' % name)
    e.send('isready')
    if e.read_until('readyok', 30) is None:
        raise RuntimeError('%s: no readyok' % name)
    e.send('ucinewgame')
    e.send('isready')
    if e.read_until('readyok', 30) is None:
        raise RuntimeError('%s: no readyok after ucinewgame' % name)


def run_game(white, black, movetime, max_plies, verbose):
    b = xq.new_board()
    side = xq.RED
    moves = []
    stats = {'illegal': 0, 'timeouts': 0, 'times': [], 'plies': 0, 'moves': []}
    engines = [white, black]
    result = '*'
    reason = 'maxplies'
    for ply in range(max_plies):
        lm = xq.legal(b, side)
        if not lm:
            result = 'b' if side == xq.RED else 'w'
            reason = 'nomoves'
            break
        eng = engines[side]
        cmd = 'position startpos' + ((' moves ' + ' '.join(moves)) if moves else '')
        eng.send(cmd)
        t0 = time.time()
        eng.send('go movetime %d' % movetime)
        line = eng.read_until('bestmove', movetime / 1000.0 + 20)
        dt = (time.time() - t0) * 1000.0
        stats['times'].append(dt)
        if line is None:
            stats['timeouts'] += 1
            result = 'w' if side == xq.RED else 'b'
            reason = 'timeout'
            break
        parts = line.split()
        mvs = parts[1] if len(parts) > 1 else ''
        mv = parse_uci(mvs)
        if mv is None or mv not in lm:
            stats['illegal'] += 1
            if verbose:
                print('   ILLEGAL %s at ply %d' % (mvs, ply))
            mv = lm[0]
            mvs = uci_of(mv)
        moves.append(mvs)
        stats['moves'].append(mvs)
        stats['plies'] = ply + 1
        xq.do(b, mv)
        side ^= 1
        if verbose and ply % 10 == 0:
            print('   ply %3d %s %s %.0fms' % (ply, '+' if side else '-', mvs, dt))
    stats['result'] = result
    stats['reason'] = reason
    stats['moves_played'] = moves
    return result, stats, moves, reason


def summary(games, label):
    print()
    print('=== %s ===' % label)
    n = len(games)
    if n == 0:
        print('no games')
        return
    illegal = sum(g['illegal'] for g in games)
    timeouts = sum(g['timeouts'] for g in games)
    plies = [g['plies'] for g in games]
    times = [t for g in games for t in g['times']]
    print('games            : %d' % n)
    print('illegal moves    : %d' % illegal)
    print('timeouts         : %d' % timeouts)
    print('avg plies        : %.1f' % (sum(plies) / float(n)))
    if times:
        times_sorted = sorted(times)
        p50 = times_sorted[len(times_sorted) // 2]
        p95 = times_sorted[int(len(times_sorted) * 0.95)]
        print('move time p50/p95: %.0f / %.0f ms  (max %.0f)' % (p50, p95, max(times)))
    res = collections.Counter(g['result'] for g in games)
    print('results          : %s' % dict(res))


def cmd_game(args):
    exe = os.path.abspath(args.exe)
    white = Engine(exe)
    black = Engine(exe)
    handshake(white, 'white')
    handshake(black, 'black')
    games = []
    try:
        for i in range(args.games):
            w, b = (white, black) if i % 2 == 0 else (black, white)
            r, st, mv, why = run_game(w, b, args.movetime, args.max_plies, args.verbose)
            print('game %d: %s (%s) plies=%d illegal=%d' % (i + 1, r, why, st['plies'], st['illegal']))
            games.append(st)
    finally:
        white.quit()
        black.quit()
    summary(games, 'self-play')
    return games


def cmd_match(args):
    exe = os.path.abspath(args.exe)
    opp = os.path.abspath(args.opponent)
    white = Engine(exe)
    black = Engine(opp)
    handshake(white, 'proxy')
    handshake(black, 'raw')
    games = []
    try:
        for i in range(args.games):
            if i % 2 == 0:
                r, st, mv, why = run_game(white, black, args.movetime, args.max_plies, args.verbose)
            else:
                r, st, mv, why = run_game(black, white, args.movetime, args.max_plies, args.verbose)
                r = {'w': 'b', 'b': 'w', '*': '*'}.get(r, r)
            print('game %d: proxy=%s (%s) plies=%d' % (i + 1, r, why, st['plies']))
            games.append(st)
    finally:
        white.quit()
        black.quit()
    summary(games, 'proxy vs raw engine')
    return games


def cmd_entropy(args):
    exe = os.path.abspath(args.exe)
    e = Engine(exe)
    handshake(e, 'proxy')
    fen = args.fen
    b = xq.new_board() if fen == 'startpos' else xq.new_board()
    counter = collections.Counter()
    for i in range(args.samples):
        e.send('position startpos' if fen == 'startpos' else 'position fen ' + fen)
        e.send('go movetime %d' % args.movetime)
        line = e.read_until('bestmove', args.movetime / 1000.0 + 20)
        if line is None:
            continue
        mvs = line.split()[1] if len(line.split()) > 1 else ''
        counter[mvs] += 1
    e.quit()
    tot = sum(counter.values())
    H = -sum((c / tot) * math.log(c / tot, 2) for c in counter.values() if c > 0) if tot else 0
    top = counter.most_common()
    print('samples=%d  distinct=%d  entropy=%.2f bit' % (tot, len(counter), H))
    for mv, c in top:
        print('   %s  %5.1f%%  (%d)' % (mv, 100.0 * c / tot, c))
    if len(top) >= 2:
        print('   top1=%.1f%%  top2=%.1f%%' % (100.0 * top[0][1] / tot, 100.0 * (top[0][1] + top[1][1]) / tot))


def cmd_smoke(args):
    exe = os.path.abspath(args.exe)
    e = Engine(exe)
    ok = True

    def chk(name, cond, detail=''):
        print(('  [ok]   ' if cond else '  [FAIL] ') + name + ('  ' + detail if detail else ''))
        return cond

    e.send('uci')
    buf = []
    t0 = time.time()
    while time.time() - t0 < 30:
        line = e.p.stdout.readline()
        if not line:
            break
        line = line.strip()
        buf.append(line)
        if line == 'uciok':
            break
    ok &= chk('uci -> uciok', buf and buf[-1] == 'uciok', '%d lines' % len(buf))
    ok &= chk('has id name', any(x.startswith('id name') for x in buf))
    ok &= chk('has Human options', any('HumanLevel' in x for x in buf))
    ok &= chk('has EngineDepth option', any('option name EngineDepth ' in x and 'type spin' in x for x in buf))
    ok &= chk('has delay range options', any('option name ResponseDelayMinMs ' in x for x in buf)
              and any('option name ResponseDelayMaxMs ' in x for x in buf))
    e.send('isready')
    ok &= chk('isready', e.read_until('readyok', 10) is not None)

    # 非法/容错命令
    e.send('setoption name HumanLevel value 999')
    e.send('isready')
    ok &= chk('clamp bad option', e.read_until('readyok', 10) is not None)
    e.send('foobar')
    e.send('position startpos moves a0a1')
    e.send('isready')
    ok &= chk('tolerate junk', e.read_until('readyok', 10) is not None)

    # 正常搜索
    e.send('position startpos')
    mark = len(e.lines)
    e.send('go movetime 300')
    line = e.read_until('bestmove', 15)
    ok &= chk('go -> bestmove', line is not None, line or '')
    if line:
        mv = parse_uci(line.split()[1])
        ok &= chk('bestmove legal', mv in xq.legal(xq.new_board(), xq.RED), line)

    # 思考过程 info 透传(深度/评分/PV, 且不泄露 multipv 副变)
    infos = [x for x in e.lines[mark:] if x.startswith('info ') and ' depth ' in x
             and ' score ' in x and ' pv ' in x]
    ok &= chk('go -> info during search', len(infos) >= 1, '%d info lines' % len(infos))
    ok &= chk('info only multipv 1', all((' multipv ' not in x) or (' multipv 1 ' in x) for x in infos))
    ok &= chk('info has score+pv', any((' score cp ' in x or ' score mate ' in x) and ' pv ' in x for x in infos))
    if infos:
        print('         sample: ' + infos[-1][:120])

    # 搜索深度上限: EngineDepth=4 -> go movetime 3000 应在 depth<=4 快速返回
    e.send('setoption name EngineDepth value 4')
    e.send('position startpos')
    mark = len(e.lines)
    t0 = time.time()
    e.send('go movetime 3000')
    line = e.read_until('bestmove', 15)
    dt = (time.time() - t0) * 1000
    depths = []
    for x in e.lines[mark:]:
        if x.startswith('info ') and ' depth ' in x:
            for i, tk in enumerate(x.split()):
                if tk == 'depth' and i + 1 < len(x.split()):
                    try: depths.append(int(x.split()[i + 1]))
                    except Exception: pass
    ok &= chk('EngineDepth caps search depth', line is not None and depths and max(depths) <= 4 and dt < 2000,
              'maxdepth=%s %.0fms %s' % (max(depths) if depths else '-', dt, line or ''))
    e.send('setoption name EngineDepth value 0')

    # 随机出招延时: [t1,t2] 毫秒, 但必须为棋软时限留出 300ms 冗余
    e.send('setoption name ResponseDelayMinMs value 300')
    e.send('setoption name ResponseDelayMaxMs value 500')
    dts = []
    for _ in range(3):
        e.send('position startpos')
        t0 = time.time()
        e.send('go movetime 1200')
        line = e.read_until('bestmove', 15)
        dts.append((time.time() - t0) * 1000)
    ok &= chk('random delay within budget (<= 900ms)', line is not None and all(300 <= x <= 950 for x in dts),
              'samples=%s' % ','.join('%.0f' % x for x in dts))

    # 短 movetime 下延时必须被截断, 不得让总耗时超过棋软时限
    e.send('setoption name ResponseDelayMinMs value 500')
    e.send('setoption name ResponseDelayMaxMs value 800')
    e.send('position startpos')
    t0 = time.time()
    e.send('go movetime 200')
    line = e.read_until('bestmove', 5)
    dtc = (time.time() - t0) * 1000
    ok &= chk('delay capped by movetime (<= 200ms)', line is not None and dtc <= 200,
              '%.0fms %s' % (dtc, line or ''))

    # 直通模式同样生效(含时限约束)
    e.send('setoption name ResponseDelayMinMs value 300')
    e.send('setoption name ResponseDelayMaxMs value 500')
    e.send('setoption name HumanProxy value false')
    e.send('position startpos')
    t0 = time.time()
    e.send('go movetime 1200')
    line = e.read_until('bestmove', 15)
    dtp = (time.time() - t0) * 1000
    ok &= chk('random delay in passthrough within budget', line is not None and 300 <= dtp <= 950, '%.0fms' % dtp)
    e.send('setoption name HumanProxy value true')

    # 延时等待期间收到 stop: 立即回 bestmove, 不再等完剩余延时
    e.send('setoption name EngineDepth value 4')
    e.send('setoption name ResponseDelayMinMs value 1500')
    e.send('setoption name ResponseDelayMaxMs value 1500')
    e.send('position startpos')
    e.send('go movetime 5000')
    time.sleep(0.3)
    t0 = time.time()
    e.send('stop')
    line = e.read_until('bestmove', 5)
    dts2 = (time.time() - t0) * 1000
    ok &= chk('stop during delay -> prompt bestmove (< 300ms)', line is not None and dts2 < 300,
              '%.0fms %s' % (dts2, line or ''))
    e.send('setoption name EngineDepth value 0')
    e.send('setoption name ResponseDelayMinMs value 0')
    e.send('setoption name ResponseDelayMaxMs value 0')

    # stop 语义: 搜索中 stop -> 立即 bestmove
    e.send('position startpos')
    e.send('go infinite')
    time.sleep(0.25)
    t0 = time.time()
    e.send('stop')
    line = e.read_until('bestmove', 10)
    dt = (time.time() - t0) * 1000
    ok &= chk('stop -> bestmove', line is not None and dt < 500, '%.0fms %s' % (dt, line or ''))

    # go 后立即 stop(可能早于引擎开始搜索): 仍必须回 bestmove
    e.send('position startpos')
    t0 = time.time()
    e.send('go infinite')
    e.send('stop')
    line = e.read_until('bestmove', 5)
    dte = (time.time() - t0) * 1000
    ok &= chk('immediate stop -> bestmove', line is not None and dte < 1000, '%.0fms %s' % (dte, line or ''))

    # 连续两次 go
    e.send('position startpos')
    e.send('go movetime 2000')
    time.sleep(0.15)
    e.send('go movetime 200')
    l1 = e.read_until('bestmove', 10)
    l2 = e.read_until('bestmove', 10)
    ok &= chk('double go -> two bestmove', l1 is not None and l2 is not None, '%s | %s' % (l1, l2))

    # 退出
    e.quit()
    print()
    print('SMOKE RESULT:', 'PASS' if ok else 'FAIL')
    return 0 if ok else 1


def main():
    ap = argparse.ArgumentParser()
    sub = ap.add_subparsers(dest='cmd')
    for name in ('game', 'match'):
        p = sub.add_parser(name)
        p.add_argument('--exe', required=True)
        p.add_argument('--games', type=int, default=2)
        p.add_argument('--movetime', type=int, default=300)
        p.add_argument('--max-plies', type=int, default=300)
        p.add_argument('--verbose', action='store_true')
        if name == 'match':
            p.add_argument('--opponent', required=True)
    p = sub.add_parser('entropy')
    p.add_argument('--exe', required=True)
    p.add_argument('--fen', default='startpos')
    p.add_argument('--samples', type=int, default=40)
    p.add_argument('--movetime', type=int, default=200)
    p = sub.add_parser('smoke')
    p.add_argument('--exe', required=True)
    args = ap.parse_args()
    if args.cmd == 'game':
        cmd_game(args)
    elif args.cmd == 'match':
        cmd_match(args)
    elif args.cmd == 'entropy':
        cmd_entropy(args)
    elif args.cmd == 'smoke':
        return cmd_smoke(args)
    else:
        ap.print_help()
    return 0


if __name__ == '__main__':
    sys.exit(main())

"""Loopback inventory regression for protocol 329 on Windows. Use a clean Vega publish.
Build tests/Vega.InventoryLoad.TestPlugin in Release, then run
python scripts/Test-InventoryLoad.py DIST WORLD.wld NEW_OUTPUT --players 255 --guard PacketGuard.dll
The world is copied and the server never saves it. Each test gets an isolated SQLite database.
Install psutil for optional process samples (CPU percent uses one core as 100%).
"""
from pathlib import Path
import argparse
import asyncio
import collections
import json
import os
import secrets
import shutil
import socket
import sqlite3
import struct
import subprocess
import time
import uuid
try:
    import psutil
except ImportError:
    psutil = None
if not __debug__:
    raise RuntimeError('Assertions must be enabled')
parser = argparse.ArgumentParser(description=__doc__)
parser.add_argument('dist', type=Path)
parser.add_argument('world', type=Path)
parser.add_argument('output', type=Path, help='New directory for the private server copy and logs')
parser.add_argument('--guard', type=Path, help='Optional PacketGuard.dll built for Vega')
parser.add_argument('--players', type=int, default=255)
parser.add_argument('--probe', type=Path,
                    default=Path(__file__).resolve().parents[1] / 'tests/Vega.InventoryLoad.TestPlugin/bin/Release/net11.0/Vega.InventoryLoad.TestPlugin.dll')
args = parser.parse_args()
N = args.players
if not 3 <= N <= 255:
    parser.error('use 3 to 255 players')
dist = args.dist.resolve()
root = args.output.resolve()
if root == dist or dist in root.parents or (not args.probe.is_file()):
    parser.error('Use a separate output directory and build Vega.InventoryLoad.TestPlugin first')
root.mkdir(parents=True)
password = secrets.token_hex(12)
passwd = secrets.token_hex(10)
start = time.monotonic()

def info(*args):
    print(round(time.monotonic() - start, 2), *args, flush=True)

def text(s):
    data = s.encode()
    assert len(data) < 128
    return bytes([len(data)]) + data

def frame(kind, data=b''):
    return struct.pack('<HB', len(data) + 3, kind) + data

def item(slot, i, qty=0, kind=0):
    return frame(5, struct.pack('<BHHBHB', slot, i, qty, 0, kind, 0))

def command(s):
    return frame(82, b'\x01\x00' + text('') + text(s))
slots = [*range(139), *range(299, 339), *range(499, 540), *range(700, 740), *range(900, 990)]
packet = struct.Struct('<HB').unpack_from

class Client:

    def __init__(self, n, login=False):
        self.n = n
        self.name = f'Fixture{n:03d}'
        self.login = login
        self.id = str(uuid.uuid5(uuid.NAMESPACE_DNS, password + self.name))
        self.spawn = self.slot = None
        self.last = {}
        self.hp = None
        self.receipts = 0
        self.dropped = False
        self.picked = 0
        self.torches = set()
        self.ready = False
        self.closed = False
        self.messages = []
        self.count = 0
        self.used = 0
        self.tick = None
        self.queue = asyncio.Queue()

    async def serve(self):
        self.reader, self.writer = await asyncio.open_connection('127.0.0.1', port)
        send = self.writer.write
        send(frame(1, text('Terraria329')))
        spawned = False
        buffer = b''
        while True:
            incoming = await self.reader.read(128 * 1024)
            if not incoming:
                if self.closed:
                    return
                raise RuntimeError((self.name, 'connection closed', self.messages[-3:]))
            self.used += len(incoming)
            buffer += incoming
            pos = 0
            total = len(buffer)
            while pos + 3 <= total:
                size, k = packet(buffer, pos)
                if pos + size > total:
                    break
                if size < 3:
                    raise RuntimeError('invalid frame')
                data = pos + 3
                pos += size
                self.count += 1
                if k == 5:
                    if buffer[data] == self.slot:
                        idx, qty, pr, kind = struct.unpack_from('<HHBH', buffer, data + 1)
                        self.last[idx] = (kind, qty)
                    continue
                if k == 16:
                    if buffer[data] == self.slot:
                        self.hp = struct.unpack_from('<hh', buffer, data + 1)
                    continue
                if k not in (2, 3, 7, 12, 37, 49, 65, 82, 129, 165, 31, 32, 33, 21, 22, 39):
                    continue
                d = buffer[data:pos]
                if k == 2:
                    raise RuntimeError((self.name, 'Disconnect', d[:160]))
                if k == 37:
                    send(frame(38, text(password)))
                elif k == 3:
                    self.slot = s = d[0]
                    init = struct.pack('<BBBfB', s, 0, 1, 0, 0) + text(self.name) + struct.pack('<BHB', 0, 1023, 0) + bytes([96, 88, 112] * 7 + [0] * 3)
                    send(b''.join([
                        frame(4, init),
                        frame(68, text(self.id)),
                        frame(16, struct.pack('<Bhh', s, 100, 100)),
                        frame(42, struct.pack('<Bhh', s, 20, 20)),
                        frame(50, bytes([s, 0, 0])),
                        frame(147, struct.pack('<BBH', s, 0, 1023)),
                        frame(164, bytes([s, 0, 0, 0])),
                        *(item(s, i) for i in slots),
                        frame(6)
                    ]))
                elif k == 7 and self.spawn is None:
                    self.spawn = struct.unpack_from('<hh', d, 10)
                    send(frame(8, struct.pack('<iiB', -1, -1, 0)))
                elif k == 49 and (not spawned):
                    send(frame(12, struct.pack('<BhhihhBB', self.slot, *self.spawn, 0, 0, 0, 0, 1)))
                    spawned = True
                elif k == 12 and (not spawned) and (d[0] == self.slot):
                    send(frame(12, d[:1] + b'\xff' * 4 + d[5:]))
                    spawned = True
                elif k == 65:
                    flags, target = struct.unpack_from('<Bh', d)
                    if not flags & 3 and target == self.slot:
                        send(frame(65, struct.pack('<BhffB', 3, target, 0, 0, 0)))
                elif k == 129:
                    self.tick = frame(13, struct.pack('<6Bff', self.slot, 0, 0, 0, 0, 0, self.spawn[0] * 16 - 2, self.spawn[1] * 16 - 42))
                    send(self.tick)
                    send(command(('/login ' if self.login else '/register ') + passwd))
                elif k == 82 and d[:2] == b'\x01\x00':
                    self.messages.append(d[5:].decode('utf8', 'replace')[:140].replace(passwd, '***'))
                    if len(self.messages) > 10:
                        self.messages.pop(0)
                # Echo the SSC barrier in stream order, independent of other clients.
                elif k == 165:
                    send(frame(165, d))
                    if len(d) > 1:
                        self.receipts += 1
                        self.ready = True
                elif k == 21 and struct.unpack_from('<h', d, 22)[0] == 8:
                    self.torches.add(struct.unpack_from('<h', d)[0])
                elif k == 22 and self.dropped and (d[2] == self.slot):
                    index = struct.unpack_from('<h', d)[0]
                    if index in self.torches:
                        self.torches.remove(index)
                        self.dropped = False
                        self.picked += 1
                        send(frame(151, d[:2]) + item(self.slot, 0, 79, 8))
                elif k in (32, 33):
                    self.queue.put_nowait((k, d))
            buffer = buffer[pos:]

    def close(self):
        self.closed = True
        if hasattr(self, 'writer'):
            self.writer.close()

def launch():
    for name in ['libs', 'runtimes']:
        shutil.copytree(dist / name, root / name)
    for name in ['Worlds', 'Save', 'ServerPlugins', 'config']:
        (root / name).mkdir()
    for f in (dist / 'config').glob('*.json'):
        shutil.copyfile(f, root / 'config' / f.name)
    for f in dist.glob('Vega.Server.*'):
        shutil.copyfile(f, root / f.name)
    for f in (dist / 'ServerPlugins').glob('Vega.Modules.*.dll'):
        shutil.copyfile(f, root / 'ServerPlugins' / f.name)
    if args.guard:
        shutil.copyfile(args.guard, root / 'ServerPlugins/PacketGuard.dll')
    shutil.copyfile(args.probe, root / 'ServerPlugins' / args.probe.name)
    shutil.copyfile(args.world, root / 'Worlds/fixture.wld')
    with socket.socket() as sock:
        sock.bind(('127.0.0.1', 0))
        port = sock.getsockname()[1]
    for name, settings in [
        ('modules', dict(enabled=True)),
        ('network', dict(orderedQueueDiagnostics=True)),
        ('primary-character-persistence', dict(enabled=True, requireLogin=False,
            requireCharacterReady=True, holdGuestsAtSpawn=True,
            starter=dict(health=400, mana=20, inventory=[dict(slot=0, itemId=8, stack=99, prefix=0)]))),
        ('security', dict(enabled=True)),
        ('server', dict(defaultCulture='en-US', uiMode='plain',
            worldCacheEnabled=False, worldPath=None, port=port, maximumPlayers=N, defaultMaximumSpawns=0)),
        ('database', dict(provider='sqlite', sqlitePath='data/vega.db', connectionString=None)),
        ('debug-api', dict(enabled=False)),
        ('sandboxes', dict(enabled=False))
    ]:
        f = root / 'config' / (name + '.json')
        d = json.loads(f.read_text(encoding='utf-8-sig'))
        d.update(settings)
        f.write_text(json.dumps(d), encoding='utf8')
    env = {k: v for k, v in os.environ.items() if not k.upper().startswith('VEGA_')}
    env['VEGA_LOCAL_STOCK_CHECK'] = '1'
    env['VEGA_DEFAULT_CULTURE'] = 'en-US'
    out = (root / 'server.log').open('wb')
    proc = subprocess.Popen([
        str(root / 'Vega.Server.exe'), '--vega-ui=plain', '-world', str(root / 'Worlds/fixture.wld'),
        '-savedirectory', str(root / 'Save'), '-ip', '127.0.0.1', '-port', str(port),
        '-maxplayers', str(N), '-password', password, '-noupnp'
    ], cwd=root, env=env, stdin=subprocess.PIPE, stdout=out, stderr=subprocess.STDOUT,
        creationflags=subprocess.CREATE_NO_WINDOW)
    return (proc, port)

def console(s):
    proc.stdin.write((s + '\n').encode('utf-16-le'))
    proc.stdin.flush()

def log():
    return (root / 'server.log').read_text(encoding='utf-8-sig', errors='replace')

async def measure():
    if not psutil:
        return
    ps = psutil.Process(proc.pid)
    ps.cpu_percent()
    while True:
        await asyncio.sleep(1)
        samples.append((time.monotonic() - start, ps.cpu_percent(), round(ps.memory_info().rss / 1024 ** 2), sum((c.ready for c in group))))

async def alive():
    for c in group:
        if c.task.done() and (not c.closed):
            await c.task

async def waitready(batch):
    until = time.monotonic() + 60
    while time.monotonic() < until:
        await alive()
        if all((c.ready for c in batch)):
            return
        await asyncio.sleep(0.1)
    raise TimeoutError([(c.name, c.slot, c.hp, c.messages[-2:]) for c in batch if not c.ready][:4])

async def join(login):
    """Join in groups of 16, keeping previous groups connected and processing inbound data."""
    for first in range(0, N, 16):
        batch = []
        for i in range(first, min(N, first + 16)):
            c = Client(i, login)
            batch.append(c)
            group.append(c)
            c.task = asyncio.create_task(c.serve())
        await waitready(batch)
        info('login' if login else 'registration', len(group), 'hp', batch[-1].hp, 'slot', batch[-1].last.get(0), 'rss', samples[-1][2] if samples else None)
    await asyncio.sleep(1)
    await alive()
    assert len({c.slot for c in group}) == N
    assert all((c.hp == (400, 400) for c in group)), collections.Counter((c.hp for c in group))
    if login:
        return
    assert all((c.last.get(0) == (8, 99) for c in group)), collections.Counter((c.last.get(0) for c in group))

async def close():
    for c in group:
        c.close()
    await asyncio.gather(*(c.task for c in group), return_exceptions=True)
    group.clear()

async def probe(label):
    await alive()
    path = root / 'probe.jsonl'
    length = path.stat().st_size if path.exists() else 0
    console('fixture-stock')
    for i in range(100):
        await asyncio.sleep(0.08)
        if path.exists() and path.stat().st_size > length:
            data = path.read_text(encoding='utf8')
            if not data.endswith('\n'):
                continue
            latest = data.splitlines()[-1]
            d = json.loads(latest)
            info(label, {k: v for k, v in d.items() if k != 'stock'}, collections.Counter(d['stock'].values()))
            return d
    raise RuntimeError('probe timeout ' + log()[-320:])

def verify_stock(d):
    assert len(d['stock']) == N
    assert sum(d['stock'].values()) + d['saved'] + d['loose'] == 99 * N

def verify_db():
    db = sqlite3.connect(root / 'data' / 'vega.db')
    data = [json.loads(r[0]) for r in db.execute('select payload from vega_ssc_characters')]
    db.close()
    stocks = collections.Counter((tuple(((i['type'], i['stack']) for i in d['inventory'] if i['stack'])) for d in data))
    hp = collections.Counter(((d['life'], d['maxLife']) for d in data))
    info('database', len(data), hp, stocks)
    assert len(data) == N and hp == {(400, 400): N}
    assert stocks == {((8, 79), (8, 20)): N - 2, ((8, 69), (8, 20)): 1, ((8, 89), (8, 20)): 1}

async def shared():
    """All clients request the same chest. Its sole owner deposits ten torches, a second client withdraws them."""
    x, y = group[0].spawn
    x += 3
    y -= 2
    request = frame(31, struct.pack('<hh', x, y))
    release = frame(33, struct.pack('<hhhB', -1, x, y, 0))
    for c in group:
        c.writer.write(request)
    await asyncio.sleep(1)
    d = await probe('race')
    verify_stock(d)
    winners = []
    for c in group:
        while not c.queue.empty():
            k, data = c.queue.get_nowait()
            if k == 33 and struct.unpack_from('<h', data)[0] == d['chest']:
                winners.append(c)
    assert len(winners) == 1 and winners[0].slot == d['owner'], [c.slot for c in winners]
    a = winners[0]
    b = group[(a.n + 1) % N]
    box = d['chest']
    deposit = frame(32, struct.pack('<hBhBh', box, 0, 10, 0, 8))
    take = frame(32, struct.pack('<hBhBh', box, 0, 0, 0, 0))
    a.writer.write(item(a.slot, 0, 69, 8) + deposit + release)
    await asyncio.sleep(0.6)
    d = await probe('deposit')
    verify_stock(d)
    assert d['saved'] == 10 and d['stock'][a.name] == 89 and (d['owner'] == -1)
    b.writer.write(request)
    await asyncio.sleep(0.6)
    d = await probe('take-ready')
    assert d['owner'] == b.slot
    assert any((k == 32 and raw == deposit[3:] for k, raw in (b.queue.get_nowait() for _ in range(b.queue.qsize()))))
    b.writer.write(take + item(b.slot, 0, 89, 8) + release)
    await asyncio.sleep(0.6)
    d = await probe('take')
    verify_stock(d)
    assert d['saved'] == 0 and d['stock'][a.name] == 89 and (d['stock'][b.name] == 109) and (d['owner'] == -1)
    return (a.n, b.n)

async def run():
    """Test mass slot changes with one slow reader, reserved item pickup, chest transfer and reconnect."""
    for i in range(450):
        if proc.poll() is not None:
            raise RuntimeError('startup failed, check server.log')
        if 'NetworkReady' in log():
            break
        await asyncio.sleep(0.1)
    else:
        raise RuntimeError('timeout, check server.log')
    info('ready', port, proc.pid, N)
    await probe('start')
    if args.guard:
        guard = root / 'config/plugins/PacketGuard/packetguard.json'
        policy = json.loads(guard.read_text(encoding='utf-8-sig'))
        assert policy['enabled'] and policy['packetRateGuardEnabled'] and policy['mode'] == 1
    await join(False)
    verify_stock(await probe('joined'))
    console('tps')
    # Simulate a slow client during the first eight inventory rounds.
    group[-1].writer.transport.pause_reading()
    for j in range(20):
        if j == 8:
            group[-1].writer.transport.resume_reading()
        for c in group:
            c.writer.write(c.tick + item(c.slot, 0, 98 - j, 8) + item(c.slot, 1, j + 1, 8))
        await asyncio.sleep(0.15)
    console('tps')
    await asyncio.sleep(1)
    await alive()
    info('frames', sum((c.count for c in group)), 'bytes', sum((c.used for c in group)), 'retries', sum((c.receipts - 1 for c in group)))
    verify_stock(await probe('moved'))
    for _ in range(5):
        await asyncio.sleep(1)
        console('tps')
    for c in group:
        # Each player drops one reserved torch and waits for packet 22 before picking it up.
        c.dropped = True
        d = struct.pack('<hffffhBBh', 400, c.spawn[0] * 16 - 2, c.spawn[1] * 16 - 42, 0, 0, 1, 0, 1, 8)
        c.writer.write(item(c.slot, 0, 78, 8) + frame(21, d))
    for i in range(70):
        await asyncio.sleep(0.1)
        if all((c.picked for c in group)):
            break
    await asyncio.sleep(0.6)
    info('picked', sum((c.picked for c in group)))
    after = await probe('pickup')
    verify_stock(after)
    assert all((c.picked == 1 for c in group)) and after['loose'] == 0
    a, b = await shared()
    console('tps')
    await close()
    await asyncio.sleep(5)
    verify_db()
    await join(True)
    for c in group:
        assert c.last[0] == (8, 69 if c.n == a else 89 if c.n == b else 79) and c.last[1] == (8, 20), (c.name, c.last[0], c.last[1])
    verify_stock(await probe('reconnected'))
    console('tps')
    await close()
    await asyncio.sleep(5)
    verify_db()


samples = []
group = []
proc, port = launch()

async def main():
    watch = asyncio.create_task(measure())
    try:
        await run()
    finally:
        watch.cancel()
        if group:
            await close()
try:
    asyncio.run(main())
finally:
    (root / 'stats.json').write_text(json.dumps(samples))
    if samples:
        info('cpu avg/max', round(sum((x[1] for x in samples)) / len(samples)), max((x[1] for x in samples)), 'rss peak', max((x[2] for x in samples)))
    if proc.poll() is None:
        console('exit-nosave')
        try:
            proc.wait(timeout=25)
        except subprocess.TimeoutExpired:
            proc.terminate()
            proc.wait(timeout=5)
    info('server exit', proc.returncode)
    journal = log()
    info('TPS samples', [line for line in journal.splitlines() if 'Current TPS:' in line])
    assert proc.returncode == 0

assert journal.count('SSC confirmed, HP 400/400') >= 2 * N
assert not any(marker in journal for marker in ('[Error]', '[Critical]', '[Fatal]', 'shutdown exceeded its deadline')), 'Check server.log for errors'
info('PASS', N, 'clients and reconnects,', 99 * N, 'torches')

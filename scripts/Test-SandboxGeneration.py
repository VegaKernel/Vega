"""Native sandbox generation, restart, reset and destroy in the actual backend process."""
import argparse
import json
import os
import pathlib
import shutil
import socket
import struct
import subprocess
import tempfile
import time
import uuid
from session_logs import read_session_logs

repo = pathlib.Path(__file__).resolve().parents[1]
parser = argparse.ArgumentParser(description=__doc__)
parser.add_argument('--server-build', type=pathlib.Path, required=True)
parser.add_argument('--world', type=pathlib.Path, required=True)
parser.add_argument('--work-root', type=pathlib.Path, default=None)
parser.add_argument('--inspect', action='store_true', help='Read all live sandbox inspection pages via operator IPC.')
parser.add_argument('--parent-exit', action='store_true', help='Terminate only the primary after the generated backend becomes ready.')
args = parser.parse_args()
root = pathlib.Path(tempfile.mkdtemp(prefix='vega-sandbox-generation-', dir=args.work_root))
server = root / 'server'
server.mkdir()
for source in args.server_build.resolve().iterdir():
    if source.name in ('data', 'logs', 'worlds', 'Worlds', 'config', 'ServerPlugins', 'win-x64', 'linux-x64'):
        continue
    if source.is_dir():
        shutil.copytree(source, server / source.name)
    else:
        shutil.copy2(source, server / source.name)
shutil.copytree(repo / 'config', server / 'config')
(server / 'ServerPlugins').mkdir()
for module in (args.server_build.resolve() / 'ServerPlugins').glob('Vega.Modules.*.dll'):
    shutil.copy2(module, server / 'ServerPlugins' / module.name)
fixture = repo / 'tests' / 'Vega.LocalHandoff.TestPlugin'
subprocess.run(['dotnet', 'build', str(fixture), '-c', 'Release'], check=True)
shutil.copy2(fixture / 'bin' / 'Release' / 'net11.0' / 'Vega.LocalHandoff.TestPlugin.dll', server / 'ServerPlugins')
world = server / 'primary.wld'
shutil.copy2(args.world.resolve(), world)
with socket.socket() as backend_listener:
    backend_listener.bind(('127.0.0.1', 0))
    backend_port = backend_listener.getsockname()[1]
for filename, values in [('database.json', dict(provider='sqlite', sqlitePath='data/vega.db', connectionString=None)),
                         ('modules.json', dict(enabled=True)), ('sandboxes.json', dict(basePort=backend_port))]:
    path = server / 'config' / filename
    config = json.loads(path.read_text(encoding='utf-8-sig'))
    config.update(values)
    path.write_text(json.dumps(config), encoding='utf-8')
env = os.environ.copy()
env['VEGA_DEFAULT_CULTURE'] = 'en-US'
env.pop('VEGA_DATABASE_CONNECTION_STRING', None)
instances = server / 'data' / 'sandboxes' / 'instances'
instance = instances / 'generated'
generated = instance / 'world.wld'
templates = server / 'data' / 'sandboxes' / 'templates'

# Terraria 1.4.6.1 / file version 329. Read the saved header (not a fixture's
# planned settings) so regressions in native seed, size, difficulty and evil are detected.
def metadata(path):
    with path.open('rb') as stream:
        def read(fmt):
            return struct.unpack('<' + fmt, stream.read(struct.calcsize('<' + fmt)))
        def string():
            size, shift = 0, 0
            while True:
                (part,) = read('B')
                size |= (part & 127) << shift
                if not part & 128:
                    return stream.read(size).decode('utf-8')
                shift += 7
                assert shift < 35
        assert read('i')[0] == 329
        stream.seek(24)
        assert read('h')[0] >= 1
        (header,) = read('i')
        stream.seek(header)
        name, seed = string(), string()
        stream.seek(8, 1)  # generator version
        identity = uuid.UUID(bytes_le=stream.read(16))
        stream.seek(20, 1)  # numeric world ID and boundaries
        height, width, mode = read('iii')
        stream.seek(141, 1)  # flags, timestamps, backgrounds, spawn, time and dungeon
        (crimson,) = read('?')
        return name, seed, width, height, mode, crimson, identity

with socket.socket() as sock:
    sock.bind(('127.0.0.1', 0))
    port = sock.getsockname()[1]
print('Fixture directory:', root, flush=True)
with (root / 'stdout.txt').open('wb') as out, (root / 'stderr.txt').open('wb') as err:
    proc = subprocess.Popen([str(server / ('Vega.Server.exe' if os.name == 'nt' else 'Vega.Server')),
                             '--vega-ui=plain', '-world', str(world), '-ip', '127.0.0.1', '-port', str(port),
                             '-maxplayers', '4', '-noupnp'], cwd=server, stdin=subprocess.PIPE, stdout=out, stderr=err,
                             env=env, creationflags=subprocess.CREATE_NO_WINDOW if os.name == 'nt' else 0)
    def logs():
        return read_session_logs(server / 'logs').decode('utf-8-sig', errors='replace')
    def send(command):
        print('COMMAND', command, flush=True)
        proc.stdin.write((command + '\n').encode('utf-16-le' if os.name == 'nt' else 'utf-8'))
        proc.stdin.flush()
    def wait(text, before=0, timeout=120):
        deadline = time.monotonic() + timeout
        while time.monotonic() < deadline:
            current = logs()
            delta = current[before:]
            if text in delta:
                return
            if 'Console /fixture-generate: Failed' in delta:
                raise RuntimeError('Sandbox command failed: ' + delta[-3500:])
            if proc.poll() is not None:
                raise RuntimeError('Server exited: ' + str(proc.returncode))
            time.sleep(0.25)
        raise RuntimeError('Timed out waiting for ' + text + ': ' + logs()[-1500:])
    def operate(action, timeout=120):
        before = len(logs())
        send('fixture-generate ' + action)
        wait('Fixture generation ' + action + ' complete.', before, timeout)
    try:
        wait('NetworkReady')
        operate('create')
        assert not instance.exists() and not templates.exists()
        descriptor = json.loads((server / 'data' / 'sandboxes' / 'catalog.json').read_text())[0]
        assert descriptor['generation'] == dict(size=1, difficulty=0, evil=1, seed='vega-generation-fixture')
        assert descriptor['sourceWorldPath'] == ''
        assert descriptor['enabledModules'] == ['Pvp']
        assert descriptor['serverPlugins'] == ['Vega.LocalHandoff.TestPlugin']
        print('CREATE: definition only; no process, instance or template', flush=True)
        operate('start', 915)
        assert b'Fixture backend plugin activated.' in read_session_logs(server / 'logs' / 'sandboxes' / 'generated')
        first = metadata(generated)
        assert first[:6] == ('Generated fixture', 'vega-generation-fixture', 4200, 1200, 0, True), first
        first_pid = json.loads((instance / 'backend-status.json').read_text())['ProcessId']
        config = instance / 'runtime' / 'generation.cfg'
        assert config.exists() and not templates.exists()
        timestamp = config.stat().st_mtime_ns
        print('START: backend', first_pid, 'generated', first, flush=True)
        if args.inspect:
            fixture_operator = repo / 'tests' / 'Vega.Sandbox.TestBackend'
            subprocess.run(['dotnet', 'build', str(fixture_operator), '-c', 'Release'], check=True)
            subprocess.run(['dotnet', str(fixture_operator / 'bin/Release/net11.0/Vega.Sandbox.TestBackend.dll'),
                            '--fixture-operator-inspect', str(server), 'generated'], check=True, timeout=40)
            assert not any(json.loads(line).get('Source', '').startswith('sandbox:') for line in logs().splitlines() if line.strip())
            print('INSPECTION: own log and all six live pages; no forwarded copies in primary log', flush=True)
        if args.parent_exit:
            # Hold an OS handle to this exact test child before terminating its parent.
            if os.name == 'nt':
                import ctypes
                from ctypes import wintypes
                kernel = ctypes.WinDLL('kernel32', use_last_error=True)
                kernel.OpenProcess.argtypes = [wintypes.DWORD, wintypes.BOOL, wintypes.DWORD]
                kernel.OpenProcess.restype = wintypes.HANDLE
                kernel.WaitForSingleObject.argtypes = [wintypes.HANDLE, wintypes.DWORD]
                kernel.WaitForSingleObject.restype = wintypes.DWORD
                kernel.CloseHandle.argtypes = [wintypes.HANDLE]
                kernel.TerminateProcess.argtypes = [wintypes.HANDLE, wintypes.UINT]
                child = kernel.OpenProcess(0x00100001, False, first_pid)
                assert child, ctypes.get_last_error()
                try:
                    proc.kill()
                    proc.wait(timeout=10)
                    exited = kernel.WaitForSingleObject(child, 35000) == 0
                    if not exited:
                        kernel.TerminateProcess(child, 1)
                        kernel.WaitForSingleObject(child, 10000)
                    assert exited, 'Backend remained alive after primary exit'
                finally:
                    kernel.CloseHandle(child)
            else:
                import select
                child = os.pidfd_open(first_pid)
                try:
                    proc.kill()
                    proc.wait(timeout=10)
                    poll = select.poll()
                    poll.register(child, select.POLLIN)
                    exited = bool(poll.poll(35000))
                    if not exited:
                        import signal
                        signal.pidfd_send_signal(child, signal.SIGKILL)
                        poll.poll(10000)
                    assert exited, 'Backend remained alive after primary exit'
                finally:
                    os.close(child)
            assert metadata(generated) == first
            status = json.loads((instance / 'backend-status.json').read_text())
            assert status['State'] == 5, status  # SandboxLifecycleState.Stopped
            print('PARENT EXIT: backend exited gracefully and retained saved world', flush=True)
            raise SystemExit(0)
        operate('restart')
        assert metadata(generated) == first and config.stat().st_mtime_ns == timestamp
        print('RESTART: existing world identity and settings preserved', flush=True)
        operate('reset')
        assert not generated.exists() and metadata(generated.with_name('world.wld.previous')) == first
        operate('start', 915)
        second = metadata(generated)
        assert second[:6] == first[:6] and second[6] != first[6], second
        assert config.stat().st_mtime_ns != timestamp
        print('RESET: regenerated in backend with same plan and new world identity', second, flush=True)
        operate('destroy')
        assert not instance.exists() and not templates.exists()
        send('exit')
        proc.wait(timeout=45)
        assert proc.returncode == 0
        print('PASS: native generation, restart, regeneration, destruction in real sandbox', flush=True)
    finally:
        if proc.poll() is None:
            try:
                send('exit')
                proc.wait(timeout=45)
            except subprocess.TimeoutExpired:
                proc.terminate()
                proc.wait(timeout=10)

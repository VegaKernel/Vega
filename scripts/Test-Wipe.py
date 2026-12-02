#!/usr/bin/env python3
"""Qualify a real wipe on a disposable deployment; never modify the supplied source world."""
import argparse
import hashlib
import json
import os
import pathlib
import shutil
import socket
import struct
import subprocess
import tempfile
import time
import urllib.request
import uuid

from session_logs import read_session_logs


def world_header(path):
    with path.open('rb') as file:
        version, = struct.unpack('<i', file.read(4))
        if version < 181:
            raise ValueError('Expected a modern Terraria world')
        file.seek(4 + 20 + 2)  # version, native file metadata, section count
        pointer, = struct.unpack('<i', file.read(4))
        file.seek(pointer)

        def read_string():
            length, shift = 0, 0
            while shift < 35:
                byte = file.read(1)[0]
                length |= (byte & 127) << shift
                if not byte & 128:
                    if length > 4096:
                        raise ValueError('Unexpectedly long world header string')
                    return file.read(length).decode('utf-8')
                shift += 7
            raise ValueError('Invalid world header string')

        name, seed = read_string(), read_string()
        file.read(8)  # generator version
        return name, seed, uuid.UUID(bytes_le=file.read(16))


def free_port():
    with socket.socket() as listener:
        listener.bind(('127.0.0.1', 0))
        return listener.getsockname()[1]


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--build', type=pathlib.Path, required=True)
    parser.add_argument('--world', type=pathlib.Path, required=True)
    parser.add_argument('--root', type=pathlib.Path, required=True)
    args = parser.parse_args()
    source = args.world.resolve()
    original = hashlib.sha256(source.read_bytes()).digest()
    root = pathlib.Path(tempfile.mkdtemp(prefix='vega-wipe-', dir=args.root))
    server = root / 'server'
    shutil.copytree(args.build.resolve(), server, ignore=shutil.ignore_patterns('data', 'logs', 'Worlds', 'worlds', '*.wld', '*.vworld'))
    world = server / 'Worlds' / 'fixture.wld'
    world.parent.mkdir(exist_ok=True)
    shutil.copy2(source, world)
    before = world_header(world)
    pending = world.with_name(world.name + '.pending-reset')

    def launch(phase, wipe):
        port, rest = free_port(), free_port()
        while rest == port:
            rest = free_port()
        token = uuid.uuid4().hex
        env = os.environ.copy()
        env.update(VEGA_DEFAULT_CULTURE='en-US', VEGA_REST_PORT=str(rest),
                   VEGA_REST_TOKEN_SHA256=hashlib.sha256(token.encode()).hexdigest())
        previous = len(read_session_logs(server / 'logs'))
        with (root / (phase + '.stdout')).open('wb') as out, (root / (phase + '.stderr')).open('wb') as err:
            executable = server / ('Vega.Server.exe' if os.name == 'nt' else 'Vega.Server')
            proc = subprocess.Popen([str(executable), '--vega-ui=plain', '-world', str(world), '-ip', '127.0.0.1',
                                     '-port', str(port), '-maxplayers', '4', '-password', token, '-noupnp'],
                                    cwd=server, env=env, stdin=subprocess.PIPE, stdout=out, stderr=err,
                                    creationflags=getattr(subprocess, 'CREATE_NO_WINDOW', 0))

            def send(command):
                proc.stdin.write((command + '\n').encode('utf-16-le' if os.name == 'nt' else 'utf-8'))
                proc.stdin.flush()

            def wait_log(text, timeout):
                deadline = time.monotonic() + timeout
                while time.monotonic() < deadline:
                    if text.encode() in read_session_logs(server / 'logs')[previous:]:
                        return
                    if proc.poll() is not None:
                        raise RuntimeError(f'Server exited before {text}')
                    time.sleep(.2)
                raise RuntimeError(f'Missing log: {text}')

            try:
                wait_log('NetworkReady', 90)
                request = urllib.request.Request(f'http://127.0.0.1:{rest}/v1/world', headers={'Authorization': 'Bearer ' + token})
                with urllib.request.urlopen(request, timeout=10) as response:
                    width = json.load(response)['widthTiles']
                if wipe:
                    send('wipe')
                    wait_log('Console /wipe: Success', 15)
                    send('wipe confirm')
                    proc.wait(240)
                    assert pending.is_file(), 'Replacement was not staged'
                else:
                    send('exit')
                    proc.wait(45)
                assert proc.returncode == 0
                return width
            finally:
                if proc.poll() is None:
                    try:
                        send('off wipe fixture cleanup')
                        proc.wait(30)
                    except (OSError, subprocess.TimeoutExpired):
                        proc.kill()
                        proc.wait()

    width_before = launch('before', True)
    width_after = launch('after', False)
    after = world_header(world)
    backup = next(world.parent.glob('*.pre-reset-*.bak'))
    assert world_header(backup) == before
    assert before[1] != after[1] and before[2] != after[2] and after[1]
    assert width_before == width_after and not pending.exists()
    assert original == hashlib.sha256(source.read_bytes()).digest()
    print('New seed, world identity and unchanged size verified:', before, after, width_after, root, flush=True)


if __name__ == '__main__':
    main()

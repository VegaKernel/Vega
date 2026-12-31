"""Check invasion sync and boss kills during joins on a disposable local world.

Use a published Vega build, a small world without active events and tbot-cpp23 (Terraria329).
Both the world and executables are copied. The test uses only built-in modules and local SQLite.
"""
import argparse
from contextlib import closing
import hashlib
import json
import os
from pathlib import Path
import shutil
import socket
import struct
import subprocess
import sys
import tempfile
import time
from types import SimpleNamespace


def check_joins(send, bot):
    with closing(bot("Observer")) as actor:
        actor.wait("joined", timeout=30)
        for event, target, expected in [
            ("pirates", 50, (None, 6, 0)),
            # Exercise the original SyncAnInvasion crash before checking the previous wave's target.
            ("pumpkin 16", 222, (1025, 2, 16)),
            ("pumpkin 15", 4, (850, 2, 15)),
            ("pumpkin 20", 35, (0, 2, 20)),
            ("frost 3", 370, (50, 1, 3)),
            ("frost 20", 4, (0, 1, 20)),
        ]:
            start = len(actor.packets)
            send("worldevent invasion " + event)
            announcement = b"pirate invasion" if event == "pirates" else f"at wave {expected[2]}!".encode()
            actor.packet(82, lambda b: announcement in b, start)
            actor.command(f" /sm {target}")
            actor.packet(82, lambda b: b"Spawned 1/1" in b, start)

            with closing(bot("Join" + event.replace(" ", ""))) as entrant:
                # Start the kill after RequestWorldData. Require its acknowledgement before FinishedConnectingToServer.
                entrant.packet(6, direction="OUT")
                actor.command(f" /butcher {target}")
                result = actor.packet(82, lambda b: b"Defeated 1 NPCs" in b, start)
                killed = next(t for t, _, _, body in actor.packets[start:] if body == result)
                entrant.packet(129)
                joined = next(t for t, direction, kind, _ in entrant.packets if direction == "IN" and kind == 129)
                if killed >= joined:
                    raise AssertionError(f"{event}: boss kill did not overlap the join")

                # InvasionProgressReport. A pirate invasion scales with the number of players.
                _, points, icon, wave = struct.unpack("<iibb", entrant.packet(78))
                valid_points = points > 0 if expected[0] is None else points == expected[0]
                if not valid_points or (icon, wave) != expected[1:]:
                    raise AssertionError((event, points, icon, wave))
                entrant.wait("joined")
                start = len(actor.packets)
                entrant.command(" test-" + event)
                actor.packet(82, lambda b: ("test-" + event).encode() in b, start)
                print(f"{event}: defeated NPC {target} {(joined - killed) * 1000:.0f} ms before join, "
                      f"points={points}, icon={icon}, wave={wave}, chat OK", flush=True)
            if event == "pirates":
                start = len(actor.packets)
                send("worldevent invasion")
                actor.packet(82, lambda b: b"ended the current invasion event" in b, start)
        if sum(1 for _, direction, kind, _ in actor.packets if direction == "OUT" and kind == 1) != 1:
            raise AssertionError("The original observer reconnected")


def run(args, root, Bot):
    for name in ["libs", "runtimes"]:
        shutil.copytree(args.server_build / name, root / name)
    print("Vega.Terraria SHA256", hashlib.sha256((root / "libs/Vega.Terraria.dll").read_bytes()).hexdigest())
    for item in args.server_build.glob("Vega.Server*"):
        if item.is_file():
            shutil.copy2(item, root / item.name)
    plugins = root / "ServerPlugins"
    plugins.mkdir()
    for module in (args.server_build / "ServerPlugins").glob("Vega.Modules.*.dll"):
        shutil.copy2(module, plugins / module.name)
    shutil.copytree(Path(__file__).resolve().parents[1] / "config", root / "config")
    world = root / "Worlds" / "test.wld"
    world.parent.mkdir()
    (root / "Save").mkdir()
    shutil.copyfile(args.world, world)
    with socket.socket() as sock:
        sock.bind(("127.0.0.1", 0))
        port = sock.getsockname()[1]

    for name, settings in [
        ("modules", dict(enabled=True)),
        ("security", dict(enabled=True)),
        ("server", dict(defaultCulture="en-US", port=port, worldCacheEnabled=False, worldPath=None)),
        ("database", dict(provider="sqlite", sqlitePath="data/vega.db", connectionString=None)),
        ("debug-api", dict(enabled=False)),
        ("sandboxes", dict(enabled=False)),
    ]:
        path = root / "config" / (name + ".json")
        config = json.loads(path.read_text(encoding="utf-8-sig"))
        config.update(settings)
        path.write_text(json.dumps(config), encoding="utf-8")

    def bot(name):
        folder = root / name
        folder.mkdir()
        return Bot(args.tbot, SimpleNamespace(port=port, output=folder), name, "-manual-login")

    exe = root / ("Vega.Server.exe" if os.name == "nt" else "Vega.Server")
    command = [str(exe), "--vega-ui=plain", "-world", str(world), "-savedirectory", str(root / "Save"),
               "-ip", "127.0.0.1", "-port", str(port), "-maxplayers", "8", "-password", "LocalTest123", "-noupnp"]
    env = {k: v for k, v in os.environ.items() if not k.upper().startswith("VEGA_")}
    output = root / "stdout.txt"
    with output.open("wb") as log:
        server = subprocess.Popen(command, cwd=root, env=env, stdin=subprocess.PIPE, stdout=log,
                                  stderr=subprocess.STDOUT, creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0))

        def send(text):
            server.stdin.write((text + "\n").encode("utf-16-le" if os.name == "nt" else "utf-8"))
            server.stdin.flush()

        try:
            deadline = time.monotonic() + 60
            while b"NetworkReady" not in output.read_bytes():
                if server.poll() is not None or time.monotonic() > deadline:
                    raise RuntimeError("Vega did not start")
                time.sleep(.1)
            send("group addperm guest vega.npc.spawnmob vega.npc.butcher")
            check_joins(send, bot)
        except Exception:
            print(output.read_text(encoding="utf-8-sig", errors="replace")[-2400:])
            raise
        finally:
            if server.poll() is None:
                try:
                    send("exit-nosave")
                    server.wait(timeout=8)
                except (subprocess.TimeoutExpired, BrokenPipeError):
                    server.terminate()
                    server.wait(timeout=8)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--server-build", type=Path, required=True)
    parser.add_argument("--world", type=Path, required=True)
    parser.add_argument("--tbot", type=Path, required=True)
    parser.add_argument("--bot-tests", type=Path, required=True, help="tbot-cpp23/src/tests")
    parser.add_argument("--work-root", type=Path)
    args = parser.parse_args()
    args.tbot = args.tbot.resolve()
    sys.path.insert(0, str(args.bot_tests.resolve()))
    from tshock_support import Bot
    with tempfile.TemporaryDirectory(prefix="vega-boss-joins-", dir=args.work_root) as temp:
        run(args, Path(temp).resolve(), Bot)

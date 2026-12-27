"""Windows live SSC qualification. Run --help for the required local builds."""
import argparse
import contextlib
import json
import os
from pathlib import Path
import re
import shutil
import socket
import struct
import subprocess
import tempfile
import threading
import time
from types import SimpleNamespace


def wait(check, seconds=45):
    deadline = time.monotonic() + seconds
    while time.monotonic() < deadline:
        result = check()
        if result:
            return result
        time.sleep(.1)
    raise RuntimeError(f"Timed out waiting for {check.__name__}")


def free_port():
    with socket.socket() as sock:
        sock.bind(("127.0.0.1", 0))
        return sock.getsockname()[1]


def process(stack, args, cwd, log, env):
    output = stack.enter_context(log.open("wb"))
    child = subprocess.Popen(list(map(str, args)), cwd=cwd, env=env, stdin=subprocess.PIPE,
                             stdout=output, stderr=subprocess.STDOUT, creationflags=subprocess.CREATE_NO_WINDOW)

    def close():
        if child.poll() is None:
            child.terminate()
        child.wait(timeout=15)
        child.stdin.close()

    stack.callback(close)
    return child


class DatabaseLink:
    """Interrupt existing TCP sessions and refuse new sessions until the link recovers."""

    def __init__(self, target_port):
        self.target_port = target_port
        self.lock = threading.Lock()
        self.peers = set()
        self.online = True
        self.listener = socket.create_server(("127.0.0.1", 0))
        self.port = self.listener.getsockname()[1]
        threading.Thread(target=self.accept, daemon=True).start()

    def accept(self):
        while True:
            try:
                client, _ = self.listener.accept()
            except OSError:
                return
            with self.lock:
                if not self.online:
                    client.close()
                    continue
                try:
                    database = socket.create_connection(("127.0.0.1", self.target_port), 3)
                    database.settimeout(None)
                except OSError:
                    client.close()
                    continue
                self.peers.update((client, database))
            for source, dest in ((client, database), (database, client)):
                threading.Thread(target=self.pipe, args=(source, dest), daemon=True).start()

    def pipe(self, source, dest):
        try:
            while data := source.recv(65536):
                dest.sendall(data)
        except OSError:
            pass
        finally:
            with self.lock:
                for sock in (source, dest):
                    self.peers.discard(sock)
                    with contextlib.suppress(OSError):
                        sock.shutdown(socket.SHUT_RDWR)
                    sock.close()

    def set_online(self, online):
        with self.lock:
            self.online = online
            if not online:
                for sock in self.peers:
                    with contextlib.suppress(OSError):
                        sock.shutdown(socket.SHUT_RDWR)

    def close(self):
        self.set_online(False)
        self.listener.close()


def run(options, case, Bot):
    mysql = options.provider == "mysql"
    binary = options.database_bin
    primary, arena, front, db_port = (free_port() for _ in range(4))
    assert len({primary, arena, front, db_port}) == 4
    env = {k: v for k, v in os.environ.items() if not k.startswith("VEGA_")}
    env.update(VEGA_DEFAULT_CULTURE="en-US", PGCLIENTENCODING="UTF8")
    name = "vega_test_transfer"
    db = case / "database"
    server = case / "server"
    proxy = case / "dimensions"
    player = "SscProbe"
    password = "LocalTest123"
    evidence = {"provider": options.provider, "steps": []}

    def record(step, value):
        evidence["steps"].append([step, value])
        (case / "result.json").write_text(json.dumps(evidence, indent=2), encoding="utf-8")
        print(step, value, flush=True)

    def command(args, check=True):
        return subprocess.run(list(map(str, args)), stdin=subprocess.DEVNULL, env=env, capture_output=True,
                              check=check, creationflags=subprocess.CREATE_NO_WINDOW)

    def sql(query, admin=False):
        if mysql:
            args = [binary / "mysql.exe", "--no-defaults", "-N", "-B", "-h127.0.0.1", f"-P{db_port}", "-uroot",
                    "-e", query] + ([] if admin else [name])
        else:
            args = [binary / "psql.exe", "-XAt", "-v", "ON_ERROR_STOP=1", "-h", "127.0.0.1", "-p", db_port,
                    "-U", "postgres", "-d", "postgres" if admin else name, "-c", query]
        res = command(args, check=False)
        if res.returncode:
            raise RuntimeError(res.stderr.decode(errors="replace"))
        return res.stdout.decode("utf-8").strip()

    def config(file, **settings):
        path = server / "config" / (file + ".json")
        doc = json.loads(path.read_text(encoding="utf-8-sig"))
        path.write_text(json.dumps(doc | settings), encoding="utf-8")

    def committed():
        rows = sql("SELECT revision, payload FROM vega_ssc_characters").splitlines()
        if not rows:
            return None
        assert len(rows) == 1, "Inherit mode should have one shared character"
        revision, payload = rows[0].split("\t" if mysql else "|", 1)
        data = json.loads(payload)
        slots = {i: [item["type"], item["stack"], item["prefix"]] for i, item in enumerate(data["inventory"])
                 if item["type"] and item["stack"]}
        return {"revision": int(revision), "items": slots, "maxLife": data["maxLife"], "maxMana": data["maxMana"]}

    with contextlib.ExitStack() as stack:
        if mysql:
            argv = [binary / "mysqld.exe", "--no-defaults", f"--basedir={binary.parent}", f"--datadir={db}"]
            command(argv + ["--initialize-insecure"])
            process(stack, argv + [f"--port={db_port}", "--bind-address=127.0.0.1", "--mysqlx=OFF",
                                   "--skip-log-bin", "--innodb-buffer-pool-size=40M"], case, case / "mysql.log", env)
            ctl = [binary / "mysqladmin.exe", "--no-defaults", "-h127.0.0.1", f"-P{db_port}", "-uroot"]
            wait(lambda: command(ctl + ["ping"], False).returncode == 0)
            stack.callback(command, ctl + ["shutdown"], False)
        else:
            command([binary / "initdb.exe", "-U", "postgres", "-A", "trust", "--encoding=UTF8", "-D", db])
            ctl = [str(binary / "pg_ctl.exe"), "-D", str(db)]
            # A Windows postmaster can inherit the control program's redirected handles.
            with (case / "pg_ctl.log").open("ab") as output:
                subprocess.run(ctl + ["-l", str(case / "postgres.log"), "-o", f"-h 127.0.0.1 -p {db_port}", "-w", "start"],
                               stdin=subprocess.DEVNULL, stdout=output, stderr=output, env=env, check=True,
                               creationflags=subprocess.CREATE_NO_WINDOW)
            stack.callback(command, ctl + ["-m", "fast", "-w", "stop"], False)
        sql("CREATE DATABASE " + name, admin=True)
        link = DatabaseLink(db_port)
        stack.callback(link.close)
        env["VEGA_FIXTURE_DB"] = (
            f"Server=127.0.0.1;Port={link.port};Database={name};User ID=root;SslMode=None;AllowPublicKeyRetrieval=True;Connection Timeout=3;"
            if mysql else f"Host=127.0.0.1;Port={link.port};Database={name};Username=postgres;SSL Mode=Disable;Timeout=3;")
        shutil.copytree(options.server, server, ignore=shutil.ignore_patterns("data", "logs", "Worlds"))
        config("database", provider=options.provider, connectionString=None, connectionStringEnvironmentVariable="VEGA_FIXTURE_DB")
        config("security", dimensionsTrustedProxies=["127.0.0.1"])
        config("modules", enabled=True)
        config("authentication", registrationGroup="superadmin")
        config("sandboxes", useDatabaseForSsc=True, backendBindAddress="127.0.0.1")
        config("primary-character-persistence", enabled=True, requireLogin=True, requireCharacterReady=True, authoritative=True,
               starter={"health": 160, "mana": 40, "inventory": [{"slot": 0, "itemId": 8, "stack": 17, "prefix": 0}]})
        world = case / "fixture.wld"
        shutil.copyfile(options.world, world)
        out = case / "server.log"
        primary_process = process(stack, [server / "Vega.Server.exe", "--vega-ui=plain", "-world", world, "-savedirectory",
                                          case / "saves", "-ip", "127.0.0.1", "-port", primary, "-noupnp"], server, out, env)

        def console(text):
            primary_process.stdin.write((text + "\n").encode("utf-16-le"))
            primary_process.stdin.flush()

        def stop_world():
            if primary_process.poll() is None:
                console("off SSC test completed")
                with contextlib.suppress(subprocess.TimeoutExpired):
                    primary_process.wait(35)
        stack.callback(stop_world)
        logs = server / "logs"

        def world_log(target):
            from session_logs import read_session_logs
            return read_session_logs(logs if target == "primary" else logs / "sandboxes/arena")

        wait(lambda: b"NetworkReady" in world_log("primary"), 90)
        console(f'sandbox create arena Arena "{world}" persistent 4 inherit {arena}')
        wait(lambda: b"action=create arena" in world_log("primary"))
        marker = server / "data/plugins/Vega.Test.HealthyPlugin/start-smoke-arena"
        marker.parent.mkdir(parents=True, exist_ok=True)
        marker.touch()
        shutil.copyfile(options.plugin, server / "ServerPlugins" / options.plugin.name)
        wait(lambda: b"NetworkReady" in world_log("arena"), 90)

        shutil.copytree(options.dimensions / "build", proxy / "build")
        shutil.copyfile(options.dimensions / "package.json", proxy / "package.json")
        # Reuse dependencies from the already-built local Dimensions checkout.
        subprocess.run(["powershell", "-NoProfile", "-Command",
                        "New-Item -ItemType Junction -Path $env:SSC_FIXTURE_MODULES -Target $env:SSC_SOURCE_MODULES | Out-Null"],
                       env=env | {"SSC_FIXTURE_MODULES": str(proxy / "node_modules"),
                                  "SSC_SOURCE_MODULES": str(options.dimensions / "node_modules")}, check=True)
        bind = proxy / "bind-loopback.cjs"
        bind.write_text("const s=require('node:net').Server.prototype,l=s.listen;"
                        "s.listen=function(port,...args){return l.call(this,port,'::ffff:127.0.0.1',...args)};")
        if options.early_ping:
            # A live client can send a heartbeat while Dimensions switches backends, even
            # before the forwarded IP arrives. Reproduce the ordering on loopback only.
            with bind.open("a", encoding="utf-8") as js:
                js.write("const p=require('node:net').Socket.prototype,w=p.write;"
                         f"const backends=new Set([{primary},{arena}]);let joins=0;"
                         "p.write=function(b,...args){"
                         "if(backends.has(this.remotePort)&&Buffer.isBuffer(b)&&b[2]===67&&++joins>1){"
                         "w.call(this,Buffer.from([3,0,154]));console.log('fixture early ping');}"
                         "return w.call(this,b,...args)};")
        template = (options.dimensions / "configuration/config.yaml.quickstart").read_text(encoding="utf-8")
        routes = f"  - listenPort: {front}\n    routingServers:\n" + "".join(
            f'      - name: {key}\n        serverIP: "127.0.0.1"\n        serverPort: {port}\n        hidden: false\n        isVanilla: false\n'
            for key, port in (("primary", primary), ("arena", arena)))
        (proxy / "configuration").mkdir()
        assert "  []" in template
        (proxy / "configuration/config.yaml").write_text(template.replace("  []", routes, 1), encoding="utf-8")
        process(stack, ["node", "--require", bind, proxy / "build/index.js"], proxy, case / "proxy.log", env)

        def listening():
            with socket.socket() as sock:
                return sock.connect_ex(("127.0.0.1", front)) == 0
        wait(listening)

        def join(register):
            trace = case / ("initial-join" if register else "reconnect")
            trace.mkdir()
            b = Bot(options.tbot, SimpleNamespace(port=front, output=trace), player, "-manual-login")
            stack.callback(b.close)
            b.wait("joined", timeout=30)
            if register:
                b.command(" /register " + password)
            else:
                b.command(" /login " + password)
            return b

        def inventory(start):
            # A Dimensions switch can reassign the local player's slot.
            slots = {}
            own_slot = None
            for _, direction, packet, body in bot.packets[start:]:
                if direction == "IN" and packet == 3 and body:
                    own_slot = body[0]
                    slots.clear()
                if direction == "IN" and packet == 5 and len(body) >= 8:
                    who, index, qty, prefix, item = struct.unpack_from("<BHHBH", body)
                    if who == own_slot:
                        slots[index] = [item, qty, prefix]
            # Protocol 329 sends 350 distinct character slots, including banks and loadouts.
            if len(slots) != 350:
                return None
            return {i: value for i, value in slots.items() if value[0] and value[1]}

        bot = join(True)
        wait(lambda: inventory(0) == {0: [8, 17, 0]})
        offset = out.stat().st_size
        console("inventory " + player)

        def revision():
            match = re.search(rb"inventory revision=(-?\d+)", out.read_bytes()[offset:])
            return match and int(match[1])
        console(f"inventory {player} set {wait(revision)} 7 3 23")
        expected = {0: [8, 17, 0], 7: [3, 23, 0]}
        # The console message is localized. Wait for the actual SyncEquipment packet.
        wait(lambda: inventory(0) == expected)
        console("savessc")
        wait(lambda: (committed() or {}).get("items") == expected)
        record("committed", committed())

        def transfer(target, verify=True):
            offset = len(world_log(target))
            start = len(bot.packets)
            first_line = len(bot.lines)
            if target == "arena":
                console(f"worldtransfer {player} arena")
            else:
                bot.command(f" /worldtransfer {player} primary")
            if verify:
                wait(lambda: b"Accepted transferred player slot" in world_log(target)[offset:])
                bot.wait("joined", start=first_line, timeout=30)
                wait(lambda: inventory(start) == expected)
                record("accepted_" + target, expected)

        transfer("arena")
        transfer("primary")
        transfer("arena")
        before = committed()
        if mysql:
            sql("CREATE TRIGGER fixture_interrupt BEFORE UPDATE ON vega_ssc_leases FOR EACH ROW "
                "SET @fixture_pause=IF(OLD.staged IS NOT NULL AND NEW.staged IS NULL,SLEEP(3),0)")
            waiting = ("SELECT COUNT(*) FROM information_schema.processlist WHERE ID<>CONNECTION_ID() "
                       "AND DB=DATABASE() AND STATE='User sleep'")
        else:
            sql("CREATE FUNCTION fixture_pause() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN PERFORM pg_sleep(3); "
                "RETURN NEW; END $$; CREATE TRIGGER fixture_interrupt BEFORE UPDATE ON vega_ssc_leases FOR EACH ROW "
                "WHEN (OLD.staged IS NOT NULL AND NEW.staged IS NULL) EXECUTE FUNCTION fixture_pause()")
            waiting = ("SELECT COUNT(*) FROM pg_stat_activity WHERE pid<>pg_backend_pid() "
                       "AND datname=current_database() AND wait_event='PgSleep'")
        primary_log_offset = len(world_log("primary"))
        transfer("primary", verify=False)
        wait(lambda: int(sql(waiting)) > 0)
        record("interrupted_at_receipt_update", before)
        link.set_online(False)
        try:
            wait(lambda: b"Reject (sandbox.ssc.store_unavailable)" in world_log("primary")[primary_log_offset:])
        finally:
            link.set_online(True)
        sql("DROP TRIGGER fixture_interrupt" if mysql else "DROP FUNCTION fixture_pause() CASCADE")
        after = committed()
        assert after["items"] == before["items"] and after["revision"] >= before["revision"]
        assert (after["maxLife"], after["maxMana"]) == (before["maxLife"], before["maxMana"])
        record("durable_after_disconnect", after)
        bot.close()
        bot = join(False)
        wait(lambda: inventory(0) == expected)
        record("reconnected", expected)
        transfer("arena")
        transfer("primary")
        final = committed()
        assert final["items"] == expected and final["maxLife"] == 160 and final["maxMana"] == 40
        if options.early_ping:
            assert (case / "proxy.log").read_bytes().count(b"fixture early ping") >= 2
        record("passed", final)


if __name__ == "__main__":
    import sys
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--early-ping", action="store_true", help="Send an empty Ping before the forwarded IP on backend changes.")
    parser.add_argument("--provider", required=True, choices=["mysql", "postgresql"])
    for option, help_text in [
        ("server", "Clean win-x64 Vega publish"), ("world", "Test .wld to copy"),
        ("dimensions", "Dimensions checkout with build/ and node_modules/"),
        ("tbot", "tbot.exe with protocol 329 and -manual-login support"), ("bot-tests", "Directory containing tshock_support.py"),
        ("database-bin", "MySQL or PostgreSQL bin/ with server and CLI programs"),
        ("plugin", "Built Vega.HotReload.HealthyTestPlugin.dll"),
        ("output", "Parent directory for a new disposable fixture and its result.json")]:
        parser.add_argument("--" + option, type=lambda value: Path(value).resolve(), required=True, help=help_text)
    args = parser.parse_args()
    if os.name != "nt":
        parser.error("The fixture uses the Windows Vega console and local database executables.")
    if not __debug__:
        parser.error("Assertions must be enabled for qualification.")
    sys.path.insert(0, str(args.bot_tests))
    from tshock_support import Bot
    args.output.mkdir(parents=True, exist_ok=True)
    location = Path(tempfile.mkdtemp(prefix=args.provider + "-", dir=args.output))
    print(location, flush=True)
    run(args, location, Bot)

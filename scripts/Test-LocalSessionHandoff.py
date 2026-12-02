"""Disposable two-world smoke for the experimental direct session handoff.
No external server or Dimensions is used. A local test plugin starts the sandbox.
"""
import argparse
import json
import os
import pathlib
import shutil
import socket
import subprocess
import tempfile
import time

repo = pathlib.Path(__file__).resolve().parents[1]
parser = argparse.ArgumentParser(description=__doc__)
parser.add_argument('--server-build', type=pathlib.Path, required=True)
parser.add_argument('--world-a', type=pathlib.Path, required=True)
parser.add_argument('--world-b', type=pathlib.Path, required=True)
parser.add_argument('--bot', type=pathlib.Path, required=True)
parser.add_argument('--work-root', type=pathlib.Path, default=None)
parser.add_argument('--operator-moves', action='store_true', help='Use authenticated TUI operator IPC for remote-source moves.')
parser.add_argument('--client-characters', action='store_true', help='Verify handoff with SSC disabled.')
parser.add_argument('--three-worlds', action='store_true', help='Verify sandbox-to-sandbox transfer on one TCP connection.')
parser.add_argument('--expect-reject', action='store_true',
                    help='Use incompatible world dimensions to verify pre-commit rollback.')
args = parser.parse_args()
if args.operator_moves and not args.three_worlds:
    parser.error('--operator-moves requires --three-worlds')
root = pathlib.Path(tempfile.mkdtemp(prefix='vega-local-handoff-', dir=args.work_root))
server = root / 'server'
print('Fixture directory:', root, flush=True)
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
(server / 'worlds').mkdir()
shutil.copy2(args.world_a.resolve(), server / 'worlds' / 'primary.wld')
shutil.copy2(args.world_b.resolve(), server / 'worlds' / 'target.wld')
(root / 'client').mkdir()
(root / 'client2').mkdir()
fixture = repo / 'tests' / 'Vega.LocalHandoff.TestPlugin'
subprocess.run(['dotnet', 'build', str(fixture), '-c', 'Release'], check=True)
operator = repo / 'tests' / 'Vega.Sandbox.TestBackend'
if args.operator_moves:
    subprocess.run(['dotnet', 'build', str(operator), '-c', 'Release'], check=True)
def move_remote(source, target):
    subprocess.run(['dotnet', str(operator / 'bin' / 'Release' / 'net11.0' / 'Vega.Sandbox.TestBackend.dll'),
                    '--fixture-operator-move', str(server), source, 'HandoffOne', target], check=True)
shutil.copy2(fixture / 'bin' / 'Release' / 'net11.0' / 'Vega.LocalHandoff.TestPlugin.dll',
             server / 'ServerPlugins' / 'Vega.LocalHandoff.TestPlugin.dll')

def configure(name, **options):
    path = server / 'config' / name
    values = json.loads(path.read_text(encoding='utf-8-sig'))
    values.update(options)
    path.write_text(json.dumps(values, indent=2), encoding='utf-8')

configure('database.json', provider='sqlite', sqlitePath='data/vega.db', connectionString=None)
configure('sandboxes.json', useDatabaseForSsc=True)
configure('primary-character-persistence.json', enabled=not args.client_characters, authoritative=not args.client_characters, requireLogin=not args.client_characters, requireCharacterReady=not args.client_characters)
configure('modules.json', enabled=True)
# The test listens only on localhost and uses an isolated database and account.
configure('sandboxes.json', backendBindAddress='127.0.0.1')
from session_logs import read_session_logs
primary=server/'logs'
backend=server/'logs'/'sandboxes'/'handoff'
backend2=server/'logs'/'sandboxes'/'handoff2'
def records(f):
 if not f.exists():return []
 result=[]
 for l in read_session_logs(f).decode('utf-8-sig',errors='replace').splitlines():
  try:result.append(json.loads(l))
  except ValueError:pass
 return result
def wait(f,condition,since=0,timeout=40):
 end=time.monotonic()+timeout
 while time.monotonic()<end:
  for row in records(f)[since:]:
   if condition(row): print('OBSERVED',f.name,f.parent.name,row.get('Text'),flush=True);return row
  if p.poll() is not None:raise RuntimeError('server exited')
  time.sleep(.2)
 raise RuntimeError('timeout '+str(f))
def contains(s):return lambda r:s in r.get('Text','')
with socket.socket() as s:
 s.bind(('127.0.0.1',0));port=s.getsockname()[1]
env=os.environ.copy();env['VEGA_DEFAULT_CULTURE']='en-US';env.pop('VEGA_DATABASE_CONNECTION_STRING', None)
bots=[];files=[]
with (root/'stdout.txt').open('wb') as stdout,(root/'stderr.txt').open('wb') as stderr:
 p=subprocess.Popen([str(server/('Vega.Server.exe' if os.name=='nt' else 'Vega.Server')),'--vega-ui=plain','-world',str(server/'worlds'/'primary.wld'),'-ip','127.0.0.1','-port',str(port),'-maxplayers','4','-password','plugin-smoke','-noupnp'],cwd=server,env=env,stdin=subprocess.PIPE,stdout=stdout,stderr=stderr,creationflags=subprocess.CREATE_NO_WINDOW if os.name=='nt' else 0)
 def send(cmd):
  print('COMMAND',cmd,flush=True);p.stdin.write((cmd+'\n').encode('utf-16-le' if os.name=='nt' else 'utf-8'));p.stdin.flush()
 def chat(bot,cmd):
  bot.stdin.write((cmd+'\n').encode());bot.stdin.flush()
 def connect(name,sub):
  n=len(records(primary))
  send('account create '+name+' plugin-smoke default');time.sleep(.7)
  f=(root/(name+'.txt')).open('wb');files.append(f)
  bot=subprocess.Popen([str(args.bot.resolve()),'-s',f'127.0.0.1:{port}','-n',name,'-pass','plugin-smoke','-h'],cwd=root/sub,env=env,stdin=subprocess.PIPE,stdout=f,stderr=subprocess.STDOUT,creationflags=subprocess.CREATE_NO_WINDOW if os.name=='nt' else 0)
  bots.append(bot)
  if args.client_characters:
   wait(primary,contains(name+' has joined'),n,20)
   wait(primary,contains('/login: Success'),n,20)
   a=len(records(primary));chat(bot,'/fixture-inventory client')
   wait(primary,contains('/fixture-inventory: Success'),a,20)
  else:
   wait(primary,contains('Authenticated primary character restored.'),n,20)
  return bot
 try:
  wait(primary,contains('NetworkReady'),timeout=90)
  send('fixture-start handoff'+(' client' if args.client_characters else '')); wait(primary,contains('/fixture-start: Success'),timeout=90)
  if args.three_worlds:
   a=len(records(primary));send('fixture-start handoff2'+(' client' if args.client_characters else ''))
   wait(primary,contains('/fixture-start: Success'),a,timeout=90)
  send('group grant default vega.sandboxes.transfer');time.sleep(.5)
  send('group grant default fixture.transfer');time.sleep(.5)
  one=connect('HandoffOne','client')
  a=len(records(primary));chat(one,'/fixture-inventory client' if args.client_characters else '/fixture-inventory set')
  wait(primary,contains('/fixture-inventory: Success'),a)
  a,b=len(records(primary)),len(records(backend))
  send('worldtransfer HandoffOne handoff')
  if args.expect_reject:
   wait(primary,contains('/worldtransfer: Failed'),a)
   a=len(records(primary));chat(one,'/fixture-inventory client' if args.client_characters else '/fixture-inventory check')
   wait(primary,contains('/fixture-inventory: Success'),a)
   assert one.poll() is None
   text=(root/'HandoffOne.txt').read_text(errors='replace')
   assert text.count('connecting to')==1 and 'server restarted handshake' not in text, text
   print('PRE-COMMIT REJECTION: source TCP, identity and SSC preserved',flush=True)
   raise SystemExit(0)
  wait(primary,contains('/worldtransfer: Success'),a)
  wait(backend,contains("Accepted transferred player slot 0"),b)
  b=len(records(backend));chat(one,'/fixture-inventory client' if args.client_characters else '/fixture-inventory check')
  wait(backend,contains('/fixture-inventory: Success'),b)
  if args.three_worlds:
   a,b=len(records(backend)),len(records(backend2))
   if args.operator_moves:
    move_remote('handoff','handoff2')
   else:
    chat(one,'/worldtransfer HandoffOne handoff2')
    wait(backend,contains('/worldtransfer: Success'),a)
   wait(backend2,contains('Accepted transferred player slot'),b)
   b=len(records(backend2));chat(one,'/fixture-inventory client' if args.client_characters else '/fixture-inventory check')
   wait(backend2,contains('/fixture-inventory: Success'),b)
   a,b=len(records(primary)),len(records(backend2))
   if args.operator_moves:
    move_remote('handoff2','primary')
   else:
    chat(one,'/fixture-transfer')
    wait(backend2,contains('/fixture-transfer: Success'),b)
   wait(primary,contains('HandoffOne has joined'),a)
   a=len(records(primary));chat(one,'/fixture-inventory client' if args.client_characters else '/fixture-inventory check')
   wait(primary,contains('/fixture-inventory: Success'),a)
   text=(root/'HandoffOne.txt').read_text(errors='replace')
   assert one.poll() is None and text.count('connecting to')==1 and text.count('server restarted handshake')==3, text
   print('PRIMARY -> SANDBOX -> SANDBOX -> PRIMARY: same TCP and character state PASS',flush=True)
   raise SystemExit(0)
  two=connect('HandoffTwo','client2')
  a,b=len(records(primary)),len(records(backend))
  send('worldtransfer HandoffTwo handoff')
  wait(primary,contains('/worldtransfer: Success'),a)
  wait(backend,contains("Accepted transferred player slot 1"),b)
  assert one.poll() is None and two.poll() is None
  a,b=len(records(primary)),len(records(backend))
  chat(one,'/fixture-transfer')
  wait(backend,contains('/fixture-transfer: Success'),b)
  wait(primary,contains('HandoffOne has joined'),a)
  a=len(records(primary));chat(one,'/fixture-inventory client' if args.client_characters else '/fixture-inventory check')
  wait(primary,contains('/fixture-inventory: Success'),a)
  a,b=len(records(primary)),len(records(backend))
  chat(two,'/worldtransfer HandoffTwo primary')
  wait(backend,contains('/worldtransfer: Success'),b)
  wait(primary,contains('HandoffTwo has joined'),a)
  for name,bot in [('HandoffOne',one),('HandoffTwo',two)]:
   assert bot.poll() is None
   text=(root/(name+'.txt')).read_text(errors='replace')
   assert text.count('server restarted handshake')==2, text
   assert text.count('connecting to')==1, text
   print(name,'same TCP, two handoffs: PASS',flush=True)
  print('COMPLETE',flush=True)
 finally:
  for bot in bots:
   if bot.poll() is None:bot.terminate();bot.wait(timeout=5)
  for f in files:f.close()
  if p.poll() is None:
   send('exit')
   try:p.wait(timeout=45)
   except subprocess.TimeoutExpired:p.terminate();p.wait(timeout=10)
  print('SERVER EXIT',p.returncode,flush=True)

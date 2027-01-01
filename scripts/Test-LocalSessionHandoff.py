"""Disposable local session handoff smoke. A local test plugin starts the sandbox.
Pass --dimensions with a built proxy checkout to test the forwarded route.
"""
import argparse
import re
import json
import os
import pathlib
import shutil
import socket
import sqlite3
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
parser.add_argument('--dimensions', type=pathlib.Path, help='Built Dimensions repository with dependencies and example config.')
parser.add_argument('--operator-moves', action='store_true', help='Use authenticated TUI operator IPC for remote-source moves.')
parser.add_argument('--guest', action='store_true', help='Keep the bot unauthenticated, with no account and client-owned characters.')
parser.add_argument('--client-characters', action='store_true', help='Verify handoff with SSC disabled.')
parser.add_argument('--verify-client-inventory', action='store_true', help='Require exact nonempty client-owned items across three worlds. Requires tbot with -client-character support; ordinary identity smoke works without it.')
parser.add_argument('--three-worlds', action='store_true', help='Verify sandbox-to-sandbox transfer on one TCP connection.')
parser.add_argument('--last-slot', action='store_true', help='Race two SSC accounts for a single backend slot.')
parser.add_argument('--expect-reject', action='store_true',
                    help='Use incompatible world dimensions to verify pre-commit rollback.')
args = parser.parse_args()
if args.last_slot and (args.guest or args.client_characters or args.three_worlds or args.expect_reject):
    parser.error('--last-slot requires SSC and two compatible worlds')
if args.dimensions and not args.last_slot and (not args.three_worlds or not args.operator_moves or args.expect_reject):
    parser.error('--dimensions requires --last-slot or --three-worlds --operator-moves and compatible worlds')
if args.guest:
    args.client_characters = True
    if not (args.three_worlds and args.operator_moves):
        parser.error('--guest requires --three-worlds --operator-moves')
if args.operator_moves and not args.three_worlds:
    parser.error('--operator-moves requires --three-worlds')
if args.verify_client_inventory and not (args.client_characters and args.three_worlds):
    parser.error('--verify-client-inventory requires --client-characters (or --guest) and --three-worlds')
client_check = '/fixture-inventory ' + ('guest' if args.guest else 'client') + (' verify' if args.verify_client_inventory else '')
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
configure('primary-character-persistence.json', enabled=not args.client_characters, holdGuestsAtSpawn=not args.client_characters, starter={'health': 400, 'mana': 20, 'inventory': []}, authoritative=not args.client_characters, requireLogin=not args.client_characters, requireCharacterReady=not args.client_characters)
configure('modules.json', enabled=True)
# The test listens only on localhost and uses an isolated database and account.
configure('sandboxes.json', backendBindAddress='127.0.0.1')
if args.dimensions:
    configure('security.json', dimensionsTrustedProxies=['127.0.0.1'])
from session_logs import read_session_logs
primary=server/'logs'
backend=server/'logs'/'sandboxes'/'handoff'
backend2=server/'logs'/'sandboxes'/'handoff2'
def records(f):
 if not f.exists():return []
 result=[]
 for l in read_session_logs(f).decode('utf-8-sig',errors='replace').splitlines():
  if l.startswith('['):
   result.append({'Text':l.split('] ',3)[-1], 'Source':l.split('] ',3)[2].lstrip('[') if l.count('] ')>=3 else ''})
  else:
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
def joined(name):return lambda r:(r.get('Source')=='join' and r.get('Text','').startswith(name+' [')) or r.get('Text')==name+' has joined.'
with socket.socket() as s:
 s.bind(('127.0.0.1',0));port=s.getsockname()[1]
env=os.environ.copy();env['VEGA_DEFAULT_CULTURE']='en-US';env.pop('VEGA_DATABASE_CONNECTION_STRING', None)
bots=[];files=[]
proxy=None
client_port=port
def start_proxy():
    # Keep user configuration, extensions and outbound services out of the fixture.
    checkout=args.dimensions.resolve()
    destination=root/'proxy'
    (destination/'configuration').mkdir(parents=True)
    shutil.copytree(checkout/'build/dimensions',destination/'build/dimensions')
    shutil.copy(checkout/'build/index.js',destination/'build')
    shutil.copy(checkout/'package.json',destination)
    subprocess.run(['node','-e',"require('fs').symlinkSync(process.argv[1],process.argv[2],'junction')",
                    str(checkout/'node_modules'),str(destination/'node_modules')],check=True)
    cfg=json.loads(subprocess.check_output(['node','--input-type=module','-e',
        "import fs from 'node:fs';import {parse} from 'yaml';console.log(JSON.stringify(parse(fs.readFileSync('configuration/config.yaml.example','utf8'))))"],cwd=checkout))
    with socket.socket() as listener:
        listener.bind(('127.0.0.1',0))
        proxy_port=listener.getsockname()[1]
    cfg['servers']=[dict(listenPort=proxy_port,routingServers=[
        dict(name="home",serverIP="127.0.0.1",serverPort=port,hidden=False,isVanilla=False)])]
    cfg['options']['tcpRtt']['enabled']=False
    cfg['options']['restApi']['enabled']=False
    (destination/'configuration/config.yaml').write_text(json.dumps(cfg),encoding='utf8')
    # Dimensions normally binds all interfaces. Restrict this disposable process to loopback.
    boot=destination/'build/local.mjs'
    boot.write_text("import net from 'node:net';const listen=net.Server.prototype.listen;"
        "net.Server.prototype.listen=function(port,...args){return listen.call(this,port,'127.0.0.1',...args)};"
        "await import('./index.js');",encoding='utf8')
    with (root/'proxy.log').open('wb') as log:
        child=subprocess.Popen(['node',boot.name],cwd=boot.parent,stdout=log,stderr=subprocess.STDOUT,
            creationflags=subprocess.CREATE_NO_WINDOW if os.name=='nt' else 0)
    return child,proxy_port
with (root/'stdout.txt').open('wb') as stdout,(root/'stderr.txt').open('wb') as stderr:
 p=subprocess.Popen([str(server/('Vega.Server.exe' if os.name=='nt' else 'Vega.Server')),'--vega-ui=plain','-world',str(server/'worlds'/'primary.wld'),'-ip','127.0.0.1','-port',str(port),'-maxplayers','4','-password','plugin-smoke','-noupnp'],cwd=server,env=env,stdin=subprocess.PIPE,stdout=stdout,stderr=stderr,creationflags=subprocess.CREATE_NO_WINDOW if os.name=='nt' else 0)
 def send(cmd):
  print('COMMAND',cmd,flush=True);p.stdin.write((cmd+'\n').encode('utf-16-le' if os.name=='nt' else 'utf-8'));p.stdin.flush()
 def chat(bot,cmd):
  bot.stdin.write((cmd+'\n').encode());bot.stdin.flush()
 def verify_guest_permissions(bot):
  if not args.guest:return
  transcript=root/'HandoffOne.txt'
  denied='You do not have permission to use this command.'
  previous=transcript.read_text(errors='replace').count(denied)
  chat(bot,'/fixture-account-only')
  end=time.monotonic()+20
  while time.monotonic()<end:
   content=transcript.read_text(errors='replace')
   assert 'Account-only command executed.' not in content
   if content.count(denied)>previous:
    print('GUEST COMMAND AUTHORIZATION: denied',flush=True)
    return
   time.sleep(.1)
  raise RuntimeError('Guest permission denial not observed')
 def connect(name,sub):
  n=len(records(primary))
  if not args.guest:
   send('account create '+name+' plugin-smoke default');time.sleep(.7)
  f=(root/(name+'.txt')).open('wb');files.append(f)
  bot=subprocess.Popen([str(args.bot.resolve()),'-s',f'127.0.0.1:{client_port}','-n',name,'-pass','plugin-smoke','-h']+(['-manual-login'] if args.guest else [])+(['-client-character'] if args.verify_client_inventory else []),cwd=root/sub,env=env,stdin=subprocess.PIPE,stdout=f,stderr=subprocess.STDOUT,creationflags=subprocess.CREATE_NO_WINDOW if os.name=='nt' else 0)
  bots.append(bot)
  if args.client_characters:
   wait(primary,joined(name),n,20)
   if not args.guest: wait(primary,contains('/login: Success'),n,20)
   if args.verify_client_inventory:
    a=len(records(primary));chat(bot,'/fixture-inventory seed-client')
    wait(primary,contains('/fixture-inventory: Success'),a,20)
   a=len(records(primary));chat(bot,client_check)
   wait(primary,contains('/fixture-inventory: Success'),a,20)
   verify_guest_permissions(bot)
  else:
   wait(primary,contains('Authenticated primary character restored.'),n,20)
  return bot
 try:
  wait(primary,contains('NetworkReady'),timeout=90)
  if args.dimensions: proxy,client_port=start_proxy()
  send('fixture-start handoff'+(' client' if args.client_characters else '')+(' single' if args.last_slot else '')); wait(primary,contains('/fixture-start: Success'),timeout=90)
  if args.three_worlds:
   a=len(records(primary));send('fixture-start handoff2'+(' client' if args.client_characters else ''))
   wait(primary,contains('/fixture-start: Success'),a,timeout=90)
  send('group grant default vega.sandboxes.transfer');time.sleep(.5)
  send('group grant default fixture.transfer');time.sleep(.5)
  if args.guest:
   send('group grant guest fixture.transfer');time.sleep(.5)
   send('group grant default fixture.account-only');time.sleep(.5)
  one=connect('HandoffOne','client')
  a=len(records(primary));chat(one,client_check if args.client_characters else '/fixture-inventory set')
  wait(primary,contains('/fixture-inventory: Success'),a)
  if args.last_slot:
   two=connect('HandoffTwo','client2')
   a=len(records(primary));chat(two,'/fixture-inventory set')
   wait(primary,contains('/fixture-inventory: Success'),a)
   a=len(records(primary));send('fixture-race')
   wait(primary,contains('/fixture-race: Success'),a)
   assert all(bot.poll() is None for bot in bots)
   a,b=len(records(primary)),len(records(backend))
   for bot in bots:chat(bot,'/fixture-inventory check')
   wait(primary,contains('/fixture-inventory: Success'),a)
   wait(backend,contains('/fixture-inventory: Success'),b)
   transcripts=[(root/(name+'.txt')).read_text(errors='replace') for name in ['HandoffOne','HandoffTwo']]
   assert all(text.count('connecting to')==1 for text in transcripts)
   assert sorted(text.count('server restarted handshake') for text in transcripts)==[0,1]
   print('LAST SLOT: one arrival, one player retained at source, both SSC inventories preserved',flush=True)
   raise SystemExit(0)
  a,b=len(records(primary)),len(records(backend))
  send('worldtransfer HandoffOne handoff')
  if args.expect_reject:
   wait(primary,contains('/worldtransfer: Failed'),a)
   a=len(records(primary));chat(one,client_check if args.client_characters else '/fixture-inventory check')
   wait(primary,contains('/fixture-inventory: Success'),a)
   assert one.poll() is None
   text=(root/'HandoffOne.txt').read_text(errors='replace')
   assert text.count('connecting to')==1 and 'server restarted handshake' not in text, text
   print('PRE-COMMIT REJECTION: source TCP, identity and SSC preserved',flush=True)
   raise SystemExit(0)
  wait(primary,contains('/worldtransfer: Success'),a)
  wait(backend,contains("Accepted transferred player slot 0"),b)
  b=len(records(backend));chat(one,client_check if args.client_characters else '/fixture-inventory check')
  wait(backend,contains('/fixture-inventory: Success'),b)
  verify_guest_permissions(one)
  if args.three_worlds:
   a,b=len(records(backend)),len(records(backend2))
   if args.operator_moves:
    move_remote('handoff','handoff2')
   else:
    chat(one,'/worldtransfer HandoffOne handoff2')
    wait(backend,contains('/worldtransfer: Success'),a)
   wait(backend2,contains('Accepted transferred player slot'),b)
   b=len(records(backend2));chat(one,client_check if args.client_characters else '/fixture-inventory check')
   wait(backend2,contains('/fixture-inventory: Success'),b)
   verify_guest_permissions(one)
   a,b=len(records(primary)),len(records(backend2))
   if args.operator_moves:
    move_remote('handoff2','primary')
   else:
    chat(one,'/fixture-transfer')
    wait(backend2,contains('/fixture-transfer: Success'),b)
   wait(primary,joined('HandoffOne'),a)
   a=len(records(primary));chat(one,client_check if args.client_characters else '/fixture-inventory check')
   wait(primary,contains('/fixture-inventory: Success'),a)
   verify_guest_permissions(one)
   text=(root/'HandoffOne.txt').read_text(errors='replace')
   assert one.poll() is None and text.count('connecting to')==1, text
   assert text.count('server restarted handshake')==3, text
   if args.dimensions:
    assert proxy.poll() is None
    for folder,source,target in [(primary,'primary','handoff'),(backend,'handoff','handoff2'),(backend2,'handoff2','primary')]:
     wait(folder,contains(f'Dimensions {source} -> {target} confirmed'),timeout=3)
   if not args.client_characters:
    for directory,expected in [(primary,2),(backend,1),(backend2,1)]:
     receipts=[row['Text'] for row in records(directory) if 'SSC confirmed' in row.get('Text','')]
     assert len(receipts)==expected and all('HP 400/400.' in line for line in receipts),receipts
    print('SSC: all four client receipts confirmed 400/400 HP',flush=True)
   if args.guest:
    with sqlite3.connect(server/'data'/'vega.db') as db:
     assert db.execute('SELECT COUNT(*) FROM vega_accounts WHERE name = ?', ('HandoffOne',)).fetchone()[0] == 0
    assert all('/login:' not in row.get('Text','') and '/register:' not in row.get('Text','') for directory in [primary,backend,backend2] for row in records(directory))
   if args.verify_client_inventory:
    inventories=re.findall(r'CLIENT-INVENTORY (\d+) ([0-9A-F]{64})',text)
    assert len(inventories)>=5 and int(inventories[0][0])>0 and len(set(inventories))==1, inventories
    print('CLIENT INVENTORY: identical non-empty item slots, types, stacks, prefixes and favorites on all worlds; slots='+inventories[0][0]+' fingerprint='+inventories[0][1],flush=True)
    local=re.findall(r'^CLIENT-LOCAL-INVENTORY(.*)$',text,re.M)
    assert len(local)==4 and not local[0].strip() and len(set(l.strip() for l in local[1:]))==1 and len(local[1].split())==3, local
    print('CLIENT LOCAL INVENTORY: identical actual slots after each handoff: '+local[1].strip(),flush=True)
   print('PRIMARY -> SANDBOX -> SANDBOX -> PRIMARY: same TCP and '+('guest identity' if args.guest else 'character state')+' PASS',flush=True)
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
  wait(primary,joined('HandoffOne'),a)
  a=len(records(primary));chat(one,client_check if args.client_characters else '/fixture-inventory check')
  wait(primary,contains('/fixture-inventory: Success'),a)
  a,b=len(records(primary)),len(records(backend))
  chat(two,'/worldtransfer HandoffTwo primary')
  wait(backend,contains('/worldtransfer: Success'),b)
  wait(primary,joined('HandoffTwo'),a)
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
  if proxy and proxy.poll() is None:proxy.terminate();proxy.wait(timeout=5)
  dependencies=root/'proxy'/'node_modules'
  if dependencies.is_symlink(): dependencies.unlink()
  elif os.name=='nt' and dependencies.exists(): dependencies.rmdir()  # Remove only the fixture junction.
  for f in files:f.close()
  if p.poll() is None:
   send('exit')
   try:p.wait(timeout=45)
   except subprocess.TimeoutExpired:p.terminate();p.wait(timeout=10)
  print('SERVER EXIT',p.returncode,flush=True)

#!/usr/bin/env python3
import argparse, hashlib, json, os, pathlib, secrets, shutil, socket, subprocess, tempfile, time
from session_logs import read_session_logs
p=argparse.ArgumentParser()
p.add_argument('--build',type=pathlib.Path,required=True)
p.add_argument('--plugin',type=pathlib.Path,required=True)
p.add_argument('--world',type=pathlib.Path,required=True)
p.add_argument('--bot',type=pathlib.Path,required=True)
p.add_argument('--root',type=pathlib.Path,required=True)
a=p.parse_args()
build=a.build.resolve(); fixture=a.world.resolve(); bot_path=a.bot.resolve()
root=pathlib.Path(tempfile.mkdtemp(prefix='vega-soa-live-',dir=a.root))
server=root/'server'; shutil.copytree(build,server, ignore=shutil.ignore_patterns('data','logs','worlds','Worlds','*.wld','*.vworld'))
world=server/'worlds'/'fixture.wld';world.parent.mkdir(exist_ok=True);shutil.copy2(fixture,world)
original=hashlib.sha256(fixture.read_bytes()).hexdigest()
plugins=server/'ServerPlugins';plugins.mkdir(exist_ok=True);shutil.copy2(a.plugin.resolve(),plugins/a.plugin.name)
def configure(name,**values):
 path=server/'config'/name; doc=json.loads(path.read_text(encoding='utf-8-sig')); doc.update(values);path.write_text(json.dumps(doc),encoding='utf-8')
configure('server.json', defaultCulture='en-US')
configure('database.json',provider='sqlite',sqlitePath='data/vega.db',connectionString=None)
configure('modules.json',enabled=True)
configure('primary-character-persistence.json',enabled=False,requireLogin=False,requireCharacterReady=False,authoritative=False)
env=os.environ.copy();env['VEGA_DEFAULT_CULTURE']='en-US';env.pop('VEGA_DATABASE_CONNECTION_STRING',None); env.pop('VEGA_PAGED_TILES',None)
flags=getattr(subprocess,'CREATE_NO_WINDOW',0)
op=server/'logs'
def read(path):
 if not path.exists():return ''
 data=read_session_logs(path) if path.is_dir() else path.read_bytes()
 if data.startswith(b'\xff\xfe') or (len(data)>16 and data[:16:2].count(0)==0 and data[1:16:2].count(0)>=6):return data.decode('utf-16-le',errors='replace')
 return data.decode('utf-8-sig',errors='replace')
def wait_text(path,text,process,timeout=30,start=0):
 deadline=time.monotonic()+timeout
 while time.monotonic()<deadline:
  if text in read(path)[start:]:return
  if process.poll() is not None:raise RuntimeError(f'exit {process.returncode} while waiting {text}: {path}; {read(path)[-1200:]}')
  time.sleep(.1)
 raise RuntimeError(f'timed out {text}: {path}; {read(path)[-1800:]}')
def stop(p,cmd=None,wide=False):
 if p is None or p.poll() is not None:return
 if cmd:
  try:
   p.stdin.write((cmd+'\n').encode('utf-16-le' if wide else 'utf-8'));p.stdin.flush();p.wait(10);return
  except (OSError,subprocess.TimeoutExpired): pass
 p.terminate()
 try:p.wait(5)
 except subprocess.TimeoutExpired:p.kill();p.wait(5)
def run(phase,with_peers):
 with socket.socket() as reservation:reservation.bind(('127.0.0.1',0));port=reservation.getsockname()[1]
 passphrase='fixture-'+secrets.token_hex(8)
 stdout=root/f'{phase}.stdout.log';stderr=root/f'{phase}.stderr.log';start=len(read(op))
 peers=[];handles=[]
 with stdout.open('wb') as out,stderr.open('wb') as err:
  cmd=['dotnet',str(server/'Vega.Server.dll'),'--vega-ui=plain','-world',str(world),'-ip','127.0.0.1','-port',str(port),'-maxplayers','4','-password',passphrase,'-nogns','-noupnp','-lang','1']
  process=subprocess.Popen(cmd,cwd=server,env=env,stdin=subprocess.PIPE,stdout=out,stderr=err,creationflags=flags)
  try:
   wait_text(op,'NetworkReady',process,90,start)
   wait_text(root/f'{phase}.stdout.log','native SoA tile storage',process)
   wait_text(op,'cache='+('miss' if phase=='cold' else 'hit'),process,30,start)
   image_records=[json.loads(line) for line in read(op)[start:].splitlines() if 'world_image cache=' in line]
   assert image_records and 'fallback=false' in image_records[-1]['Text'], image_records
   print(phase,'ready/cache',flush=True)
   if with_peers:
    for i in range(2):
     name='SoAFixture'+str(i);sub=root/name;sub.mkdir();log=sub/'client.log';handle=log.open('wb');handles.append(handle)
     q=subprocess.Popen([str(bot_path),'-s',f'127.0.0.1:{port}','-n',name,'-pass',passphrase,'-h'],cwd=sub,env=env,stdin=subprocess.PIPE,stdout=handle,stderr=subprocess.STDOUT,creationflags=flags)
     peers.append((q,log));wait_text(op,'[join] '+name+' [',process,30,start);wait_text(log,'joined',q);wait_text(log,'registered and authenticated',q)
    for i in range(2):
     text=f'SourceSoA fixture ordinary chat {i}';q=peers[i][0];q.stdin.write((' '+text+'\n').encode());q.stdin.flush();wait_text(peers[1-i][1],text,peers[1-i][0])
    for literal in [' /help','   /help   2']:
     before=len(read(op));peer_before=len(read(peers[1][1]));q=peers[0][0]
     q.stdin.write((' '+literal+'\n').encode());q.stdin.flush()
     expected='SoAFixture0: '+literal
     wait_text(op,expected,process,30,before)
     wait_text(peers[1][1],expected,peers[1][0],30,peer_before)
     entries=[json.loads(line) for line in read(op)[before:].splitlines()]
     assert any(row.get('Source')=='chat' and row.get('Text')==expected for row in entries), entries
     assert not any(row.get('Source')=='commands' and '/help:' in row.get('Text','') for row in entries), entries
    print('Literal escaped command chat delivered with exact spaces: PASS',flush=True)
    command_start=len(read(op));process.stdin.write(('soa-fixture\n').encode('utf-16-le' if os.name=='nt' else 'utf-8'));process.stdin.flush()
    wait_text(op,'SOA_FIXTURE_PASS',process,30,command_start)
    print('Native SDK tile edit, schematic, WorldEdit clipboard, FakeProvider canonical isolation, undo: PASS',flush=True)
    for q,_ in peers:stop(q,'quit')
   image=world.with_suffix('.vworld')
   deadline=time.monotonic()+30
   while time.monotonic()<deadline and not image.exists():time.sleep(.2)
   if not image.exists():raise RuntimeError('World image not created')
   # Native parser in plain Vega uses Windows UTF-16 stdin.
   process.stdin.write(('exit-nosave\n').encode('utf-16-le' if os.name=='nt' else 'utf-8'));process.stdin.flush();process.wait(45)
   if process.returncode!=0:raise RuntimeError('Server exit '+str(process.returncode))
  finally:
   for q,_ in peers:stop(q)
   for handle in handles:handle.close()
   stop(process)
  if (server/'client-crashlog.txt').exists():raise RuntimeError('Native crash log present')
run('cold',True)
run('warm',False)
assert hashlib.sha256(fixture.read_bytes()).hexdigest()==original
print('Source SoA Vega native live smoke: PASS',root,flush=True)

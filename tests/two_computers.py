"""Launch two separate real HTTPS services and exercise concurrent Flutter transfers."""
import os, pathlib, subprocess, tempfile, shutil, sys
root=pathlib.Path(__file__).resolve().parents[1]
host=root/'desktop/LinkBridge.Host/bin/Release/net10.0/LinkBridge.Host.dll'
dotnet=shutil.which('dotnet')
with tempfile.TemporaryDirectory() as base:
    children=[]
    try:
        env=os.environ.copy()
        for i,(letter,value) in enumerate([('a',17),('b',29)]):
            folder=pathlib.Path(base)/letter;folder.mkdir();file=folder/f'pc-{letter}.bin';file.write_bytes(bytes([value])*262144)
            p=subprocess.Popen([dotnet,str(host),str(folder),str(17451+i)],stdin=subprocess.PIPE,stdout=subprocess.PIPE,text=True,encoding='utf-8')
            children.append(p)
            pairing=p.stdout.readline().strip();assert pairing.startswith('linkbridge://')
            p.stdin.write('/file '+str(file)+'\n');p.stdin.flush()
            env['LINKBRIDGE_PEER_'+letter.upper()]=pairing
        import time
        for _ in range(100):
            if all(list((pathlib.Path(base)/letter/'Transfers').glob('*.json')) for letter in ['a','b']):break
            time.sleep(.05)
        else: raise RuntimeError('Host files not ready')
        subprocess.run(['flutter','test','test/multi_peer_live_test.dart'],cwd=root/'mobile',env=env,check=True)
        print('PASS: two independent real HTTPS PCs, parallel bidirectional files, progress, reconnect and peer-isolated cache.')
    finally:
        for p in children:
            if p.poll() is None:
                p.stdin.write('/quit\n');p.stdin.flush();p.wait(timeout=10)

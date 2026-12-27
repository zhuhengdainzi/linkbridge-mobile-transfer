"""Start real .NET host and execute Flutter's real remote route. No secret logs."""
import os, subprocess, tempfile, time, hashlib, hmac
from urllib.parse import urlparse, parse_qs

from pathlib import Path
import socket
root=Path(__file__).resolve().parents[1]
with tempfile.TemporaryDirectory() as d:
    d=Path(d)
    with socket.socket() as s:
        s.bind(("127.0.0.1",0));port=s.getsockname()[1]
    source=d/"pc.bin";source.write_bytes(bytes(i%251 for i in range(1024*1024)))
    p=subprocess.Popen(["dotnet",str(root/"desktop/LinkBridge.Host/bin/Release/net10.0/LinkBridge.Host.dll"),str(d/"store"),str(port),os.environ["LINKBRIDGE_RELAY_TEST_ORIGIN"]],stdin=subprocess.PIPE,stdout=subprocess.PIPE,stderr=subprocess.PIPE,text=True,encoding="utf8",env=dict(os.environ,LINKBRIDGE_TEST_GROUP_FIXTURE="1"))
    room=None
    try:
        line=p.stdout.readline().strip()
        assert line.startswith("linkbridge://"),"Relay host failed to start"
        parsed=parse_qs(urlparse(line).query)
        room=hmac.new(bytes.fromhex(parsed["key"][0]),("linkbridge-relay-v1:"+parsed["pin"][0]).encode(),hashlib.sha256).hexdigest()
        p.stdin.write("pc-message\n/file "+str(source)+"\n");p.stdin.flush()
        for i in range(30):
            if len(list((d/"store/Transfers").glob("*.json"))) >= 2: break
            time.sleep(.1)
        env=dict(os.environ,LINKBRIDGE_RELAY_TEST_PAIRING=line)
        subprocess.run(["flutter","test","--no-pub","test/relay_live_test.dart"],cwd=root/"mobile",env=env,check=True,timeout=200)
    finally:
        if p.poll() is None:
            p.stdin.write("/quit\n");p.stdin.flush()
            try: p.wait(timeout=8)
            except subprocess.TimeoutExpired:p.kill();p.wait()
        if room and os.getenv("LINKBRIDGE_TEST_ENROLLMENT"):
            base=os.environ["LINKBRIDGE_RELAY_TEST_ORIGIN"].replace("wss://","https://",1).replace("ws://","http://",1)
            response=subprocess.run(["curl","-fsS","--max-time","20","--config","-","-X","POST",base.rstrip("/")+"/v1/revoke/"+room],input='header = "Authorization: Bearer '+os.environ["LINKBRIDGE_TEST_ENROLLMENT"]+'"\n',text=True,capture_output=True)
            assert response.returncode==0,"Flutter room cleanup failed"
            print("PASS: ephemeral Flutter test room revoked.")

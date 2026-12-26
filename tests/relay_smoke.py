"""Real TCP/TLS through local Cloudflare workerd; never print credentials."""
import asyncio, hashlib, hmac, http.client, json, os, socket, ssl, subprocess, tempfile, threading
from pathlib import Path
from urllib.parse import urlparse, parse_qs

import websockets

ROOT = Path(__file__).resolve().parents[1]
ORIGIN = os.getenv("LINKBRIDGE_RELAY_TEST_ORIGIN","ws://127.0.0.1:17781")
DLL = ROOT / "desktop/LinkBridge.Host/bin/Release/net10.0/LinkBridge.Host.dll"
def free_port():
    with socket.socket() as s:
        s.bind(("127.0.0.1",0)); return s.getsockname()[1]

async def bridge(reader, writer, url):
    async with websockets.connect(url, max_size=65536, compression=None) as ws:
        while True:
            event = await asyncio.wait_for(ws.recv(), 8)
            if event == "ready": break
            if event != "waiting": raise RuntimeError("Handshake failed")
        credit = asyncio.Event()
        async def up():
            while data := await reader.read(65536):
                credit.clear(); await ws.send(data)
                await asyncio.wait_for(credit.wait(), 10)
        async def down():
            async for data in ws:
                if data == "ack": credit.set(); continue
                if not isinstance(data, bytes): raise RuntimeError("Unknown frame")
                writer.write(data); await writer.drain(); await ws.send("ack")
        tasks = [asyncio.create_task(up()), asyncio.create_task(down())]
        try:
            done, _ = await asyncio.wait(tasks, return_when=asyncio.FIRST_COMPLETED)
            for t in done: t.result()
        finally:
            for t in tasks: t.cancel()
            await asyncio.gather(*tasks, return_exceptions=True)
            writer.close(); await writer.wait_closed()

class Pinned(http.client.HTTPSConnection):
    def __init__(self, port, pin):
        super().__init__("127.0.0.1", port, timeout=20, context=ssl._create_unverified_context())
        self.pin = pin
    def connect(self):
        super().connect()
        if not hmac.compare_digest(hashlib.sha256(self.sock.getpeercert(binary_form=True)).hexdigest(), self.pin):
            self.close()
            raise ssl.SSLError("Pin mismatch")

def transfer(port, pin, key):
    def request(method, path, body=None, extra=None, expected=200):
        c = Pinned(port,pin)
        headers={"Authorization":"Bearer "+key, **(extra or {})}
        try:
            c.request(method,path,body,headers); r=c.getresponse(); data=r.read()
            assert r.status==expected, f"Unexpected status {r.status}"
            return data
        finally: c.close()
    request("GET","/api/health")
    request("GET","/api/health",extra={"Authorization":"Bearer "+"0"*64},expected=401)
    request("POST","/api/text","remote-text".encode())
    data=bytes(i%251 for i in range(1024*1024))
    item=json.loads(request("POST","/api/files?name=relay.bin",data,{"X-File-Sha256":hashlib.sha256(data).hexdigest()}))
    assert request("GET","/api/files/"+item["id"])==data
    items=json.loads(request("GET","/api/items"))
    assert any(i["text"]=="remote-text" for i in items)
    assert any(i["text"]=="pc-message" for i in items)
    incoming=next(i for i in items if i["name"]=="pc.bin")
    assert request("GET","/api/files/"+incoming["id"])==data
    bad=Pinned(port,"0"*64)
    try:
        bad.request("GET","/api/health")
    except ssl.SSLError: pass
    else: raise AssertionError("Wrong TLS pin accepted")
    finally: bad.close()
    print("PASS: real pinned TLS, rejected invalid key/pin, two-way text and 1 MiB files across WSS relay.")

async def main():
    with tempfile.TemporaryDirectory() as temp:
        pcport=free_port()
        data=bytes(i%251 for i in range(1024*1024))
        source=Path(temp)/"pc.bin"; source.write_bytes(data)
        p=subprocess.Popen(["dotnet",str(DLL),str(Path(temp)/"store"),str(pcport),ORIGIN],
          stdin=subprocess.PIPE,stdout=subprocess.PIPE,stderr=subprocess.PIPE,text=True,encoding="utf8")
        room=None
        try:
            line=await asyncio.wait_for(asyncio.to_thread(p.stdout.readline),20)
            assert line.startswith("linkbridge://"), "Host failed"
            parsed=parse_qs(urlparse(line.strip()).query); pin=parsed["pin"][0]; key=parsed["key"][0]
            room=hmac.new(bytes.fromhex(key),("linkbridge-relay-v1:"+pin).encode(),hashlib.sha256).hexdigest()
            p.stdin.write("pc-message\n/file "+str(source)+"\n");p.stdin.flush()
            for _ in range(30):
                if len(list((Path(temp)/"store/Transfers").glob("*.json")))>=2: break
                await asyncio.sleep(.1)
            url=ORIGIN.rstrip("/")+"/v1/connect/"+room+"/phone"
            # Unknown rooms must not even upgrade their WebSocket.
            try:
                async with websockets.connect(ORIGIN.rstrip("/")+"/v1/connect/"+"0"*64+"/phone"):
                    raise AssertionError("Unknown room accepted")
            except websockets.exceptions.InvalidStatus as error:
                assert error.response.status_code == 403
            async def accept(reader,writer):
                try: await bridge(reader,writer,url)
                except Exception: writer.close()
            async with await asyncio.start_server(accept,"127.0.0.1",0) as server:
                port=server.sockets[0].getsockname()[1]
                await asyncio.to_thread(transfer,port,pin,key)
                # Reconnect on another socket with the same QR identity.
                await asyncio.to_thread(transfer,port,pin,key)
            print("PASS: wrong room isolated, new connections reuse original pairing.")
        finally:
            if p.poll() is None:
                p.stdin.write("/quit\n");p.stdin.flush()
                try: await asyncio.wait_for(asyncio.to_thread(p.wait),8)
                except TimeoutError: p.kill();p.wait()
            if room and os.getenv("LINKBRIDGE_TEST_ENROLLMENT"):
                base=ORIGIN.replace("wss://","https://",1).replace("ws://","http://",1)
                response=subprocess.run(["curl","-fsS","--max-time","20","--config","-","-X","POST",base.rstrip("/")+"/v1/revoke/"+room], input='header = "Authorization: Bearer '+os.environ["LINKBRIDGE_TEST_ENROLLMENT"]+'"\n',text=True,capture_output=True)
                assert response.returncode==0,"Test room cleanup failed"
                print("PASS: ephemeral test room revoked.")

if __name__=="__main__": asyncio.run(main())

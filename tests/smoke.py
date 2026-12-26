"""Real HTTPS service integration: pin, auth, text, files, checksum, persistence."""
import hashlib, http.client, json, os, ssl, subprocess, tempfile, urllib.parse, shutil, struct, zlib
from pathlib import Path
root = Path(__file__).resolve().parents[1]
exe = shutil.which("dotnet") or root / ".sdk/dotnet/dotnet"
host = root / "desktop/LinkBridge.Host/bin/Release/net10.0/LinkBridge.Host.dll"
def test(directory):
    proc = subprocess.Popen([str(exe),str(host),str(directory),"17443"],stdin=subprocess.PIPE,stdout=subprocess.PIPE,text=True,encoding="utf-8")
    try:
        link = proc.stdout.readline().strip()
        uri = urllib.parse.urlparse(link)
        pair = urllib.parse.parse_qs(uri.query)
        assert uri.scheme == "linkbridge", link
        pin,key = pair['pin'][0],pair['key'][0]
        def req(method, path, data=None, more=None, token=key):
            conn=http.client.HTTPSConnection('127.0.0.1',17443,context=ssl._create_unverified_context(),timeout=10)
            conn.connect()
            assert hashlib.sha256(conn.sock.getpeercert(binary_form=True)).hexdigest()==pin, "Pin mismatch"
            headers={'Authorization':'Bearer '+token}
            headers.update(more or {})
            conn.request(method,path,body=data,headers=headers)
            r=conn.getresponse()
            status, body=r.status,r.read()
            conn.close()
            return status,body
        status, health = req("GET","/api/health")
        assert status == 200
        health = json.loads(health)
        assert health["version"] == 3 and health["recordDeletion"] is True and isinstance(health["addresses"], list)
        assert all(isinstance(x, str) and len(x.split(".")) == 4 for x in health["addresses"])
        assert "alt" in uri.query # QR carries alternative routes, even when no mesh is installed
        assert req("GET","/api/items",token="bad")[0]==401
        assert health["mediaPreviews"] is True
        existing=json.loads(req("GET","/api/items")[1])
        # Existing preview metadata and bytes must survive the host restart.
        for previous in existing:
            if previous.get("previewSha256"):
                status, thumbnail=req("GET","/api/items/"+previous["id"]+"/preview")
                assert status==200 and hashlib.sha256(thumbnail).hexdigest()==previous["previewSha256"]

        assert req("POST","/api/text","手机测试".encode())[0]==200
        proc.stdin.write("电脑测试\n");proc.stdin.flush()
        import time
        for _ in range(20):
            items=json.loads(req("GET","/api/items")[1])
            if any(x['text']=="电脑测试" for x in items): break
            time.sleep(.1)
        assert any(x['text']=="手机测试" and x['direction']=="phone" for x in items)
        assert any(x['text']=="电脑测试" and x['direction']=="pc" for x in items)
        payload=os.urandom(1234567)
        digest=hashlib.sha256(payload).hexdigest()
        q=urllib.parse.quote("测试 文件.bin")
        assert req("POST","/api/files?name="+q,payload,{'X-File-Sha256':'0'*64})[0]==400
        status,body=req("POST","/api/files?name="+q,payload,{'X-File-Sha256':digest})
        assert status==200,(status,body)
        item=json.loads(body)
        assert item['name']=="测试 文件.bin" and item['sha256']==digest
        assert req("GET","/api/files/"+item['id'])[1]==payload
        assert req("GET","/api/files/"+item['id'],more={'Range':'bytes=0-9'})==(206,payload[:10])
        assert req("GET","/api/files/"+item['id'],token="bad")[0]==401
        pc_path=Path(directory)/"pc-out.bin"
        pc_data=os.urandom(432123);pc_path.write_bytes(pc_data)
        proc.stdin.write("/file "+str(pc_path)+"\n");proc.stdin.flush()
        for _ in range(30):
            pc_items=[x for x in json.loads(req("GET","/api/items")[1]) if x["direction"]=="pc" and x["kind"]=="file" and x["sha256"]==hashlib.sha256(pc_data).hexdigest()]
            if pc_items:break
            time.sleep(.1)
        assert req("GET","/api/files/"+pc_items[0]["id"])[1] == pc_data
        receipt="/api/items/"+pc_items[0]["id"]+"/received"
        assert req("POST",receipt,b"",{"X-File-Sha256":"0"*64})[0]==400
        assert req("POST",receipt,b"",{"X-File-Sha256":hashlib.sha256(pc_data).hexdigest()},token="bad")[0]==401
        assert req("POST",receipt,b"",{"X-File-Sha256":hashlib.sha256(pc_data).hexdigest()})[0]==200
        print("PASS: verified receiver receipt accepts only valid authorized digest.")
        # Synthetic standards-compliant small PNG, no private media.
        def png(width,height):
            def chunk(tag,data):
                return struct.pack(">I",len(data))+tag+data+struct.pack(">I",zlib.crc32(tag+data)&0xffffffff)
            return b"\x89PNG\r\n\x1a\n"+chunk(b"IHDR",struct.pack(">IIBBBBB",width,height,8,2,0,0,0))+chunk(b"IDAT",zlib.compress((b"\x00"+b"\xff\x00\x00"*width)*height))+chunk(b"IEND",b"")
        image=png(8,4)
        status,body=req("POST","/api/files?name=test.png",image,{"X-File-Sha256":hashlib.sha256(image).hexdigest()})
        assert status==200
        mid=json.loads(body)["id"]
        preview_path="/api/items/"+mid+"/preview"
        assert req("POST",preview_path,b"not-an-image")[0]==400
        oversized=png(1025,1)
        assert req("POST",preview_path,oversized)[0]==400
        assert req("POST",preview_path,image,token="bad")[0]==401
        assert req("POST","/api/items/"+item["id"]+"/preview",image)[0]==400
        status= req("POST",preview_path,image)[0]; assert status==200
        assert req("GET",preview_path)==(200,image)
        assert req("GET",preview_path,token="bad")[0]==401
        assert req("GET","/api/files/"+mid)==(200,image)
        assert any(x.get("previewSha256")==hashlib.sha256(image).hexdigest() for x in json.loads(req("GET","/api/items")[1]))
        print("PASS: authenticated bounded thumbnail, original intact, invalid/oversized/wrong-target previews rejected.")
        assert not list((Path(directory)/"Transfers").glob("*.part"))
        print("PASS: certificate pin, rejected wrong token, bidirectional text, file upload/download, SHA256 mismatch rejected, HTTP range.")
        # Only authenticated clients can remove records; payload stays in private storage.
        delete_path="/api/items/"+item["id"]
        assert req("DELETE",delete_path,token="bad")[0]==401
        assert req("DELETE","/api/items",token="bad")[0]==401
        assert req("DELETE","/api/items/invalid")[0]==400
        assert req("DELETE",delete_path)[0]==200
        assert req("GET","/api/files/"+item["id"])[0]==404
        assert (Path(directory)/"Transfers"/(item["id"]+".bin")).read_bytes()==payload
        assert not any(x["id"]==item["id"] for x in json.loads(req("GET","/api/items")[1]))
        assert req("DELETE",delete_path)[0]==200 # idempotent
        print("PASS: authenticated single-record deletion, invalid credential denied, bytes preserved.")
        return key,pin
    finally:
        if proc.poll() is None:
            proc.stdin.write("/quit\n");proc.stdin.flush();proc.wait(timeout=10)
with tempfile.TemporaryDirectory() as d:
    first=test(d); second=test(d)
    assert first==second
    assert len(list((Path(d)/"Transfers").glob("*.json")))==8
    print("PASS: certificate, pairing key and transfer history survive restart.")

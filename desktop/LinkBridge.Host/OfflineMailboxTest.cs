using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LinkBridge.Core;

internal static class OfflineMailboxTest
{
    private static readonly byte[] payload=Enumerable.Range(0,OfflineMailboxClient.PartSize+235).Select(i=>(byte)(i*37)).ToArray();
    private static void Check(bool condition,string reason){if(!condition)throw new Exception(reason);}
    private static string Hex(byte[] b)=>Convert.ToHexString(b).ToLowerInvariant();
    private static string Id()=>Guid.NewGuid().ToString("N");
    private static async Task WaitFor(Func<Task<bool>> condition,string reason,int seconds=50)
    {
        using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(seconds));
        while(!await condition()){
            if(deadline.IsCancellationRequested)throw new TimeoutException(reason);
            await Task.Delay(300);
        }
    }
    private static int Port()
    {
        var listener=new TcpListener(IPAddress.Loopback,0);listener.Start();
        int port=((IPEndPoint)listener.LocalEndpoint).Port;listener.Stop();return port;
    }
    private static OfflineMailboxClient Client(Uri origin,string room,string host)=>new(origin,room,host);
    public static void Vector()
    {
        string pairing=new('1',64),pin=new('2',64),credential=new('3',64),id=new('4',32);
        var peer=OfflinePeer.Derive(pairing,credential);
        string room=RelayHostService.Room(pairing,pin);
        Check(room=="7545ef97128cba2d318011f55f8237a65b4fb564c0c421d53367af79bdda35c2","Cross-language room vector");
        Check(peer.Id=="79bd7d7fd684b399857c582b1b7172ddf277d4fe1b027ec52b28da3ae381e675"&&
              peer.Auth=="af8879a08ae470be6f599295730de35eeec7a554ca2a9857c6dbdf0ca647079e"&&
              peer.Key=="6df7eea533f06d7204a910c46889f0b18b0136fe2ab8acef95cc6f694eefd889","Cross-language peer vector");
        using var c=Client(new Uri("ws://127.0.0.1"),room,new string('a',64));
        var packet=Convert.FromHexString("000102030405060708090a0be9d962f2685a9f8d863151bc4ecf8b00fe278c0f13f0592cc1a0074dfb1aea9a696d196f81402d");
        var plain=Convert.FromHexString("4c696e6b42726964676520e8b7a8e7abafe6b58be8af95");
        Check(c.Decrypt(peer,"h2p",id,0,packet).SequenceEqual(plain),"Independent AES-GCM fixture");
        var encrypted=c.Encrypt(peer,"h2p",id,0,plain);
        Check(c.Decrypt(peer,"h2p",id,0,encrypted).SequenceEqual(plain),"AES-GCM roundtrip");
        try{c.Decrypt(peer,"p2h",id,0,packet);throw new Exception("Wrong direction accepted");}catch(CryptographicException){}
        packet[^1]^=1;try{c.Decrypt(peer,"h2p",id,0,packet);throw new Exception("Modified ciphertext accepted");}catch(CryptographicException){}
        Console.WriteLine("PASS: independent Python AES-GCM vector, cross-language KDF, wrong direction and tag rejection.");
    }
    private static async Task<HttpResponseMessage> PhoneRequest(HttpClient phone,HttpMethod method,string url,HttpContent? body=null)
    {
        using var req=new HttpRequestMessage(method,url){Content=body};
        return await phone.SendAsync(req);
    }
    private static async Task<OfflineMailboxClient.Manifest> Manifest(HttpClient phone,HttpMethod method,string url,HttpContent? content=null)
    {
        using var res=await PhoneRequest(phone,method,url,content);res.EnsureSuccessStatusCode();
        return (await res.Content.ReadFromJsonAsync<OfflineMailboxClient.Manifest>())!;
    }
    private static async Task UploadFromPhone(HttpClient phone,OfflineMailboxClient codec,OfflinePeer peer,string mailbox,TransferItem item,byte[] data)
    {
        int parts=1+(int)((item.Size+OfflineMailboxClient.PartSize-1)/OfflineMailboxClient.PartSize);
        byte[] metadata=JsonSerializer.SerializeToUtf8Bytes(item,OfflineMailboxClient.Json);
        string route=mailbox+"/p2h/"+item.Id;
        await Manifest(phone,HttpMethod.Put,route,JsonContent.Create(new{parts,totalBytes=metadata.Length+item.Size+(long)parts*28}));
        for(int index=0;index<parts;index++){
            byte[] encrypted=index==0?codec.Encrypt(peer,"p2h",item.Id,index,metadata):
                codec.Encrypt(peer,"p2h",item.Id,index,data.AsSpan((index-1)*OfflineMailboxClient.PartSize,Math.Min(OfflineMailboxClient.PartSize,data.Length-(index-1)*OfflineMailboxClient.PartSize)));
            using var body=new ByteArrayContent(encrypted);body.Headers.ContentType=new MediaTypeHeaderValue("application/octet-stream");
            using var res=await PhoneRequest(phone,HttpMethod.Put,route+"/parts/"+index,body);res.EnsureSuccessStatusCode();
        }
        Check((await Manifest(phone,HttpMethod.Post,route+"/commit")).Committed,"Phone commit");
    }
    public static async Task RunAsync()
    {
        Vector();
        string originText=Environment.GetEnvironmentVariable("LINKBRIDGE_OFFLINE_TEST_ORIGIN")??throw new Exception("Set loopback test origin");
        if(!Uri.TryCreate(originText,UriKind.Absolute,out var origin)||!origin.IsLoopback||origin.Scheme!="ws")throw new Exception("Loopback WS test origin only");
        string code=Environment.GetEnvironmentVariable("LINKBRIDGE_TEST_ENROLLMENT")??throw new Exception("Set test enrollment");
        string temp=Path.Combine(Path.GetTempPath(),"lb-offline-test-"+Id());Directory.CreateDirectory(temp);
        LinkService? service=null;OfflineMailboxService? pump=null;
        string? room=null;
        using var ct=new CancellationTokenSource(TimeSpan.FromMinutes(3));
        try{
            service=new LinkService(temp,Port());await service.StartAsync(ct.Token);
            string key=File.ReadAllText(Path.Combine(temp,"pairing.key")).Trim();
            room=RelayHostService.Room(key,service.Fingerprint);
            string host=Hex(RandomNumberGenerator.GetBytes(32));
            await RelayHostService.ActivateAsync(origin,room,code,ct.Token);
            using var codec=Client(origin,room,host);
            await codec.RegisterHostAsync(code,ct.Token);
            string credential=new('c',64);var peer=OfflinePeer.Derive(key,credential);
            using var direct=new HttpClient(new HttpClientHandler{UseProxy=false,ServerCertificateCustomValidationCallback=(_,cert,_,_)=>cert is not null&&Hex(SHA256.HashData(cert.RawData))==service.Fingerprint});
            direct.BaseAddress=new Uri($"https://127.0.0.1:{service.Port}");
            direct.DefaultRequestHeaders.Authorization=new("Bearer",key);direct.DefaultRequestHeaders.Add("X-LinkBridge-Phone",credential);
            using(var health=await direct.GetAsync("/api/health",ct.Token)){health.EnsureSuccessStatusCode();using var doc=JsonDocument.Parse(await health.Content.ReadAsStringAsync());Check(doc.RootElement.GetProperty("clientItemId").GetBoolean(),"clientItemId feature flag");}
            var store=service.Phones.Find(peer.Id)!;
            var old=store.AddText("old local history - do not upload","pc");
            DateTimeOffset since=DateTimeOffset.UtcNow;
            pump=new OfflineMailboxService(service.Phones,Client(origin,room,host),since,Path.Combine(temp,"test-receipts"));
            using var phone=new HttpClient(new HttpClientHandler{AllowAutoRedirect=false}){BaseAddress=new UriBuilder(origin){Scheme="http"}.Uri};
            phone.DefaultRequestHeaders.Authorization=new("Bearer",peer.Auth);
            string mailbox="/v2/offline/"+room+"/peers/"+peer.Id;
            await WaitFor(async()=>{using var r=await phone.GetAsync(mailbox+"/h2p");return r.IsSuccessStatusCode;},"Peer was not provisioned");
            async Task<HttpStatusCode> Text(string id,string value){
                using var req=new HttpRequestMessage(HttpMethod.Post,"/api/text"){Content=new StringContent(value,Encoding.UTF8)};
                req.Headers.Add("X-LinkBridge-ItemId",id);using var r=await direct.SendAsync(req);return r.StatusCode;
            }
            async Task<HttpStatusCode> FileUpload(string id,byte[] body,string hash){
                using var req=new HttpRequestMessage(HttpMethod.Post,"/api/files?name=stable.bin"){Content=new ByteArrayContent(body)};
                req.Headers.Add("X-LinkBridge-ItemId",id);req.Headers.Add("X-File-Sha256",hash);
                using var r=await direct.SendAsync(req);return r.StatusCode;
            }
            var stableText=Id();var stableFile=Id();var digest=Hex(SHA256.HashData(payload));
            Check(await Text(stableText,"stable")==HttpStatusCode.OK&&await Text(stableText,"stable")==HttpStatusCode.OK&&
                await Text(stableText,"conflict")==HttpStatusCode.Conflict,"Direct stable text idempotency");
            Check(await FileUpload(stableFile,payload,digest)==HttpStatusCode.OK&&await FileUpload(stableFile,payload,digest)==HttpStatusCode.OK&&
                await FileUpload(stableFile,new byte[payload.Length],digest)==HttpStatusCode.Conflict,"Direct stable file idempotency and hash");
            var received=store.AddText("direct receipt","pc");
            using(var response=await direct.PostAsync("/api/items/"+received.Id+"/received",null)){response.EnsureSuccessStatusCode();}
            Check(store.HasDirectReceipt(received.Id),"Direct receipt not durable");
            var queued=store.AddText("PC is offline when phone reads this","pc");
            var queuedFile=await store.AddFileAsync("offline.bin",new MemoryStream(payload),"pc",payload.Length,digest,ct.Token);
            await WaitFor(async()=> (await codec.GetAsync(peer,"h2p",queued.Id,ct.Token))?.Committed==true&&
                (await codec.GetAsync(peer,"h2p",queuedFile.Id,ct.Token))?.Committed==true,"PC failed to commit offline queue");
            Check(await codec.GetAsync(peer,"h2p",old.Id,ct.Token) is null&&await codec.GetAsync(peer,"h2p",received.Id,ct.Token) is null,
                "Old history or directly received message uploaded");
            await pump.DisposeAsync();pump=null;
            await service.DisposeAsync();service=null;
            var manifests=await phone.GetFromJsonAsync<OfflineMailboxClient.Manifest[]>(mailbox+"/h2p");
            Check(manifests?.Length==2,"Phone cannot list while PC stopped");
            foreach(var m in manifests!){
                var meta=codec.Decrypt(peer,"h2p",m.Id,0,await phone.GetByteArrayAsync(mailbox+"/h2p/"+m.Id+"/parts/0"));
                var item=JsonSerializer.Deserialize<TransferItem>(meta,OfflineMailboxClient.Json)!;
                if(item.Kind=="file"){
                    using var bytes=new MemoryStream();
                    for(int i=1;i<m.Parts;i++)bytes.Write(codec.Decrypt(peer,"h2p",m.Id,i,await phone.GetByteArrayAsync(mailbox+"/h2p/"+m.Id+"/parts/"+i)));
                    Check(bytes.ToArray().SequenceEqual(payload),"Cloud PC file payload mismatch");
                }else Check(item.Text==queued.Text,"Cloud PC text mismatch");
                Check((await Manifest(phone,HttpMethod.Post,mailbox+"/h2p/"+m.Id+"/ack")).Acked,"Phone ACK failed");
            }
            var cloudText=new TransferItem(Id(),"text","phone","phone offline send","",0,"",DateTimeOffset.UtcNow);
            var cloudFile=new TransferItem(Id(),"file","phone","","reverse.bin",payload.Length,digest,DateTimeOffset.UtcNow);
            await UploadFromPhone(phone,codec,peer,mailbox,cloudText,[]);
            await UploadFromPhone(phone,codec,peer,mailbox,cloudFile,payload);
            // Direct send already delivered before a network interruption falls back to cloud with same ID.
            await UploadFromPhone(phone,codec,peer,mailbox,new TransferItem(stableText,"text","phone","stable","",0,"",DateTimeOffset.UtcNow),[]);
            await UploadFromPhone(phone,codec,peer,mailbox,new TransferItem(stableFile,"file","phone","","stable.bin",payload.Length,digest,DateTimeOffset.UtcNow),payload);
            service=new LinkService(temp,Port());await service.StartAsync(ct.Token);
            store=service.Phones.Find(peer.Id)!;
            service.Phones.Archive(peer.Id);
            Check(service.Phones.Archived().Any(p=>p.Id==peer.Id)&&service.Phones.Mailbox(peer.Id)==peer,"Archived peer keys preserved");
            pump=new OfflineMailboxService(service.Phones,Client(origin,room,host),since,Path.Combine(temp,"test-receipts"));
            await WaitFor(async()=> (await Manifest(phone,HttpMethod.Get,mailbox+"/p2h/"+cloudText.Id)).Acked&&
                (await Manifest(phone,HttpMethod.Get,mailbox+"/p2h/"+cloudFile.Id)).Acked&&
                (await Manifest(phone,HttpMethod.Get,mailbox+"/p2h/"+stableText)).Acked&&(await Manifest(phone,HttpMethod.Get,mailbox+"/p2h/"+stableFile)).Acked,
                "Reverse import/receipt not completed");
            Check(store.List().Count(x=>x.Id==stableText)==1&&store.List().Count(x=>x.Id==stableFile)==1&&store.Find(cloudText.Id)?.Text==cloudText.Text&&
                File.ReadAllBytes(store.FilePath(store.Find(cloudFile.Id)!)).SequenceEqual(payload),"Reverse durable import or dedup failed");
            Check(service.Phones.Visible().Any(p=>p.Id==peer.Id),"Durable incoming mailbox record restores archived peer automatically");
            Check(service.Phones.List().Single(p=>p.Id==peer.Id).Presence==PhonePresence.Offline,"cloud availability must not imply device online");
            Check(pump.AvailabilityFor(peer.Id)==CloudMailboxAvailability.Available&&pump.AvailabilityFor(new string('a',64))==CloudMailboxAvailability.Checking,
                "real successful peer mailbox contact is per-peer, does not imply other peers available");
            await WaitFor(()=>Task.FromResult(store.DisplayList().Count(x=>(x.Item.Id==queued.Id||x.Item.Id==queuedFile.Id)&&x.Progress?.Label=="对方已接收")==2),
                "PC did not restore cloud delivery receipts");
            Console.WriteLine("PASS: real HTTPS stable IDs; no historical upload; direct ACK honored; real relay PC->phone and phone->PC offline text/file; restart, dedup, durable verified ACK.");
        }finally{
            if(pump is not null)await pump.DisposeAsync();
            if(service is not null)await service.DisposeAsync();
            if(room is not null){
                using var cleanup=new HttpClient();
                using var r=new HttpRequestMessage(HttpMethod.Post,new UriBuilder(origin){Scheme="http",Path="/v1/revoke/"+room}.Uri);
                r.Headers.Authorization=new("Bearer",code);try{using var response=await cleanup.SendAsync(r);}catch{}
            }
            Directory.Delete(temp,true);
        }
    }
}

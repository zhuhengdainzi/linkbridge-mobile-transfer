using LinkBridge.Core;
using System.Net;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;

internal static class GroupEventTest
{
    public static async Task RunAsync()
    {
        string root=Path.Combine(Path.GetTempPath(),"lb-group-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(root);
        string[] creds=["a".PadLeft(64,'a'),"b".PadLeft(64,'b'),"c".PadLeft(64,'c'),"d".PadLeft(64,'d')];
        string[] ids=creds.Select(PhoneDirectory.DeviceId).ToArray();
        string groupId="";
        try{
            await using(var host=new LinkService(root,17445)){
                await host.StartAsync();
                string key=File.ReadAllText(Path.Combine(root,"pairing.key")).Trim();
                bool Pin(System.Security.Cryptography.X509Certificates.X509Certificate? cert)=>cert!=null&&Convert.ToHexString(SHA256.HashData(cert.GetRawCertData())).Equals(host.Fingerprint,StringComparison.OrdinalIgnoreCase);
                HttpClient Client(int i,string? group=null){
                    var c=new HttpClient(new HttpClientHandler{UseProxy=false,ServerCertificateCustomValidationCallback=(_,cert,_,_)=>Pin(cert)}){BaseAddress=new Uri("https://127.0.0.1:17445/"),Timeout=TimeSpan.FromSeconds(10)};
                    c.DefaultRequestHeaders.Authorization=new("Bearer",key);c.DefaultRequestHeaders.Add("X-LinkBridge-Phone",creds[i]);c.DefaultRequestHeaders.Add("X-LinkBridge-Platform","android");
                    if(group!=null)c.DefaultRequestHeaders.Add("X-LinkBridge-Group",group);
                    return c;
                }
                async Task<ClientWebSocket> Events(int i){
                    var ws=new ClientWebSocket();ws.Options.Proxy=null;ws.Options.RemoteCertificateValidationCallback=(_,cert,_,_)=>Pin(cert);
                    ws.Options.SetRequestHeader("Authorization","Bearer "+key);ws.Options.SetRequestHeader("X-LinkBridge-Phone",creds[i]);
                    try{await ws.ConnectAsync(new Uri("wss://127.0.0.1:17445/api/events"),CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(8));return ws;}
                    catch{ws.Dispose();throw;}
                }
                async Task<string> Next(ClientWebSocket ws){
                    using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(8));
                    var buffer=new byte[128];var r=await ws.ReceiveAsync(new ArraySegment<byte>(buffer),timeout.Token);
                    return Encoding.ASCII.GetString(buffer,0,r.Count);
                }
                using var a=Client(0);using var b=Client(1);using var c=Client(2);using var d=Client(3);
                await Task.WhenAll(a.GetStringAsync("api/health"),b.GetStringAsync("api/health"),c.GetStringAsync("api/health"),d.GetStringAsync("api/health"));
                using var ea=await Events(0);using var eb=await Events(1);using var ec=await Events(2);
                Check(await Next(ea)=="ready"&&await Next(eb)=="ready"&&await Next(ec)=="ready","independent ready");
                try{using var fourth=await Events(3);throw new Exception("fourth remote event accepted");}catch(WebSocketException){}
                var group=host.Groups.Save(null,"测试群",[ids[0],ids[1]]);groupId=group.Id;
                Check(await Next(ea)=="changed"&&await Next(eb)=="changed","membership notified");
                var noLeak=Next(ec);
                host.Phones.Categorize(ids[0],"工作");
                host.Phones.Rename(ids[0],"手机A");
                using var ga=Client(0,groupId);using var gb=Client(1,groupId);using var gc=Client(2,groupId);
                using(var res=await gc.GetAsync("api/items"))Check(res.StatusCode==HttpStatusCode.Forbidden,"outsider cannot read");
                using(var res=await ga.PostAsync("api/text",new StringContent("group-A")))res.EnsureSuccessStatusCode();
                Check(await Next(ea)=="changed"&&await Next(eb)=="changed","group event to both");
                Check(!noLeak.IsCompleted,"outsider not notified");
                host.Phones.SendText([ids[2]],"private-C");
                Check(await noLeak=="changed","outsider receives own private event");
                var listA=(await ga.GetFromJsonAsync<TransferItem[]>("api/items"))!;
                var listB=(await gb.GetFromJsonAsync<TransferItem[]>("api/items"))!;
                Check(listA.Single().Direction=="phone"&&listB.Single().Direction=="pc"&&listB.Single().SenderName=="手机A","sender projection");
                Check((await a.GetFromJsonAsync<TransferItem[]>("api/items"))!.Length==0,"private store isolated");
                Check((await c.GetStringAsync("api/groups"))=="[]","outsider cannot discover group");
                byte[] bytes=RandomNumberGenerator.GetBytes(1024*1024);
                using var upload=new ByteArrayContent(bytes);upload.Headers.Add("X-File-Sha256",Convert.ToHexString(SHA256.HashData(bytes)));
                using var response=await gb.PostAsync("api/files?name=shared.bin",upload);response.EnsureSuccessStatusCode();
                var item=(await response.Content.ReadFromJsonAsync<TransferItem>())!;
                Check(await Next(ea)=="changed"&&await Next(eb)=="changed","file event");
                Check((await ga.GetByteArrayAsync("api/files/"+item.Id)).SequenceEqual(bytes),"group verified file");
                using(var receipt=new HttpRequestMessage(HttpMethod.Post,"api/items/"+item.Id+"/received")){receipt.Headers.Add("X-File-Sha256",item.Sha256);using var r=await ga.SendAsync(receipt);r.EnsureSuccessStatusCode();}
                Check(group.Store.DisplayList().Single(x=>x.Item.Id==item.Id).Progress?.Label.Contains("1/1")==true,"per-recipient group receipt");
                using(var res=await gc.GetAsync("api/files/"+item.Id))Check(res.StatusCode==HttpStatusCode.Forbidden,"file inaccessible outsider");
                using(var res=await ga.DeleteAsync("api/items/"+item.Id))Check(res.StatusCode==HttpStatusCode.Forbidden,"cannot delete other member");
                using(var res=await ga.DeleteAsync("api/items"))Check(res.StatusCode==HttpStatusCode.Forbidden,"cannot clear group");
                host.Groups.Save(groupId,"测试群",[ids[0]]);
                Check(await Next(ea)=="changed"&&await Next(eb)=="changed","revocation notified");
                using(var res=await gb.GetAsync("api/files/"+item.Id))Check(res.StatusCode==HttpStatusCode.Forbidden,"revoked member denied");
                Check((await gb.GetAsync("api/items")).StatusCode==HttpStatusCode.Forbidden,"revoked history denied");
                Check(host.Phones.List().Single(p=>p.Id==ids[0]).Presence==PhonePresence.Online,"real socket marks phone online");
                ea.Abort();
                for(int i=0;i<40&&host.Phones.List().Single(p=>p.Id==ids[0]).Presence!=PhonePresence.Checking;i++)await Task.Delay(100);
                Check(host.Phones.List().Single(p=>p.Id==ids[0]) is {Presence:PhonePresence.Checking,Online:true},"real closed event channel quickly enters checking");
                Check(host.Phones.List().Single(p=>p.Id==ids[1]).Presence==PhonePresence.Online,"unrelated live socket unaffected");
                await a.GetStringAsync("api/health");
                Check(host.Phones.List().Single(p=>p.Id==ids[0]).Presence==PhonePresence.Online,"real authenticated health request immediately recovers");
                eb.Abort();ec.Abort();
            }
            await using(var restarted=new LinkService(root,17445)){
                Check(restarted.Groups.Find(groupId)?.Members.SequenceEqual([ids[0]])==true,"members persist");
                Check(restarted.Groups.Find(groupId)?.Store.List().Length==2,"group records persist");
                Check(restarted.Phones.List().Single(p=>p.Id==ids[0]).Category=="工作","category persists");
                restarted.Groups.Remove(groupId);Check(restarted.Groups.Find(groupId)==null,"dissolved");
            }
            Console.WriteLine("PASS: pinned WebSocket notifications, member isolation, remote slot cap, true group messages/files, sender mapping, membership revocation, persisted groups/category and separate private conversations.");
        }finally{Directory.Delete(root,true);}
    }
    private static void Check(bool value,string test){if(!value)throw new Exception("Group/event test: "+test);}
}

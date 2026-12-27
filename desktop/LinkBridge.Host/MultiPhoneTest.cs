using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using LinkBridge.Core;

internal static class MultiPhoneTest
{
    public static async Task RunAsync()
    {
        string root=Path.Combine(Path.GetTempPath(),"lb-phones-"+Guid.NewGuid().ToString("N"));
        var a=new string('a',64);var b=new string('b',64);
        var aid=PhoneDirectory.DeviceId(a);var bid=PhoneDirectory.DeviceId(b);
        try{
            await using(var host=new LinkService(root,17444)){
                await host.StartAsync();
                string key=File.ReadAllText(Path.Combine(root,"pairing.key")).Trim();
                HttpClient Client(string? credential,string? token=null){
                    var client=new HttpClient(new HttpClientHandler{UseProxy=false,ServerCertificateCustomValidationCallback=(_,cert,_,_)=>cert is not null&&Convert.ToHexString(SHA256.HashData(cert.RawData)).Equals(host.Fingerprint,StringComparison.OrdinalIgnoreCase)}){BaseAddress=new Uri("https://127.0.0.1:17444/")};
                    client.DefaultRequestHeaders.Authorization=new("Bearer",token??key);
                    if(credential is not null){client.DefaultRequestHeaders.Add("X-LinkBridge-Phone",credential);client.DefaultRequestHeaders.Add("X-LinkBridge-Platform","ios");}
                    return client;
                }
                using var ca=Client(a);using var cb=Client(b);using var old=Client(null);using var wrong=Client(a,"bad");using var malformed=Client("a");
                using(var r=await wrong.GetAsync("api/items"))Check(r.StatusCode==HttpStatusCode.Unauthorized,"wrong token");
                using(var r=await malformed.GetAsync("api/items"))Check(r.StatusCode==HttpStatusCode.BadRequest,"malformed credential");
                await Task.WhenAll(ca.GetStringAsync("api/health"),cb.GetStringAsync("api/health"));
                Check(host.Phones.List().Count(x=>x.Online&&x.Id!=PhoneDirectory.LegacyId)==2,"distinct online phones");
                async Task<TransferItem[]> Items(HttpClient c)=>(await c.GetFromJsonAsync<TransferItem[]>("api/items"))!;
                async Task<TransferItem> Text(HttpClient c,string text){
                    using var r=await c.PostAsync("api/text",new StringContent(text));r.EnsureSuccessStatusCode();return (await r.Content.ReadFromJsonAsync<TransferItem>())!;
                }
                var sent=await Task.WhenAll(Text(ca,"private-A"),Text(cb,"private-B"));
                Check((await Items(ca)).Single().Text=="private-A"&&(await Items(cb)).Single().Text=="private-B","inbound text isolation");
                Check((await Items(old)).Length==0,"legacy cannot access new phones");
                host.Phones.SendText([aid],"only-A");host.Phones.SendText([aid,bid,aid],"group");
                Check((await Items(ca)).Count(x=>x.Text=="group")==1&&(await Items(cb)).Count(x=>x.Text=="group")==1&&!(await Items(cb)).Any(x=>x.Text=="only-A"),"single and broadcast text");
                byte[] data=RandomNumberGenerator.GetBytes(1024*1024);string path=Path.Combine(root,"file.bin");File.WriteAllBytes(path,data);
                var results=await host.Phones.SendFilesAsync([aid,bid],path,"group.bin",CancellationToken.None);
                Check(results==(2,0),"broadcast files");
                var fa=(await Items(ca)).Single(x=>x.Name=="group.bin");var fb=(await Items(cb)).Single(x=>x.Name=="group.bin");
                Check(fa.Id!=fb.Id,"independent file ids");
                var reads=await Task.WhenAll(ca.GetByteArrayAsync("api/files/"+fa.Id),cb.GetByteArrayAsync("api/files/"+fb.Id));
                Check(reads.All(x=>x.SequenceEqual(data)),"parallel file hash/bytes");
                using(var r=await cb.GetAsync("api/files/"+fa.Id))Check(r.StatusCode==HttpStatusCode.NotFound,"foreign file denied");
                using(var r=await cb.DeleteAsync("api/items/"+sent[0].Id))r.EnsureSuccessStatusCode();
                Check((await Items(ca)).Any(x=>x.Id==sent[0].Id),"foreign deletion denied");
                using(var r=await cb.DeleteAsync("api/items"))r.EnsureSuccessStatusCode();
                Check((await Items(cb)).Length==0&&(await Items(ca)).Length==4,"clear isolated");
                host.Phones.Rename(aid,"测试手机");
                Check(host.Phones.List().Single(x=>x.Id==aid).Name=="测试手机","rename");
            }
            var clock=DateTimeOffset.UtcNow;
            var directory=new PhoneDirectory(Path.Combine(root,"Phones"),new TransferStore(Path.Combine(root,"Transfers")),()=>clock);
            Check(directory.List().Single(x=>x.Id==aid).Name=="测试手机"&&directory.Find(aid)!.List().Length==4,"persistent rename and history");
            Check(directory.List().All(x=>!x.Online),"restart offline");
            using(directory.Begin(a,"ios",true,out _)){
                clock+=TimeSpan.FromMinutes(2);
                Check(directory.List().Single(x=>x.Id==aid).Online,"active stream online");
            }
            clock+=PhoneDirectory.OfflineAfter+TimeSpan.FromSeconds(1);
            Check(!directory.List().Single(x=>x.Id==aid).Online,"heartbeat expiry");
            using(directory.Begin(a,"ios",true,out _)){}
            Check(directory.List().Single(x=>x.Id==aid).Online,"reconnect same identity");
            Console.WriteLine("PASS: two phones real pinned HTTPS, online expiry/reconnect, persisted identity/rename, scoped text/file/deletion, independent broadcast and concurrent verified downloads, legacy isolated.");
        }finally{if(Directory.Exists(root))Directory.Delete(root,true);}
    }
    static void Check(bool ok,string message){if(!ok)throw new Exception("Multi-phone test: "+message);}
}

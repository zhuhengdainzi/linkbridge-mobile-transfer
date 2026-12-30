using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;

namespace LinkBridge.Core;

/// <summary>
/// Owns one enabled custom-relay generation. The durable local store is the outbox:
/// only records created on/after the explicitly persisted activation timestamp are
/// considered. Each per-item commit/receipt survives restarts independently. Never
/// scans group or old shared histories. Does not depend on the window's lifetime.
/// </summary>
public sealed class OfflineMailboxService : IAsyncDisposable
{
    private readonly PhoneDirectory phones;
    private readonly OfflineMailboxClient client;
    private readonly DateTimeOffset enabledSince;
    private readonly string stateRoot;
    private readonly CancellationTokenSource stopping=new();
    private readonly SemaphoreSlim wake=new(0,1);
    private readonly Task runner;
    private readonly ConcurrentDictionary<string,bool> registered=new();
    private volatile bool hasServerContact;
    private sealed record PeerCheck(CloudMailboxAvailability State,DateTimeOffset At);
    private readonly ConcurrentDictionary<string,PeerCheck> peerChecks=new();
    // A different peer's successful request is not evidence this peer can queue.
    public CloudMailboxAvailability AvailabilityFor(string peer)
    {
        return peerChecks.TryGetValue(peer,out var check)&&DateTimeOffset.UtcNow-check.At<=TimeSpan.FromSeconds(25)
            ?check.State:CloudMailboxAvailability.Checking;
    }
    private void SetPeerCheck(string peer,CloudMailboxAvailability state)=>peerChecks[peer]=new(state,DateTimeOffset.UtcNow);
    private void ConfirmPeerContact(string peer)
    {
        var now=DateTimeOffset.UtcNow;
        peerChecks.AddOrUpdate(peer,new PeerCheck(CloudMailboxAvailability.Available,now),
            (_,old)=>new PeerCheck(old.State==CloudMailboxAvailability.CapacityFull?old.State:CloudMailboxAvailability.Available,now));
    }
    public bool HasServerContact=>hasServerContact;
    private sealed record Receipt(string Stage,DateTimeOffset Time);
    public OfflineMailboxService(PhoneDirectory phones,OfflineMailboxClient client,DateTimeOffset enabledSince,string stateRoot)
    {
        this.phones=phones;this.client=client;this.enabledSince=enabledSince;this.stateRoot=stateRoot;
        Directory.CreateDirectory(stateRoot);
        phones.MailboxReady+=Wake;
        runner=Task.Run(RunAsync);
    }
    private void Wake()
    {
        try{if(wake.CurrentCount==0)wake.Release();}catch(SemaphoreFullException){}catch(ObjectDisposedException){}
    }
    private string RecordPath(string peer,string item)=>Path.Combine(stateRoot,peer,item+".json");
    private Receipt? Load(string peer,string item)
    {
        var path=RecordPath(peer,item);
        if(!File.Exists(path))return null;
        return JsonSerializer.Deserialize<Receipt>(File.ReadAllText(path),OfflineMailboxClient.Json);
    }
    private void Save(string peer,string item,string stage)
    {
        var file=RecordPath(peer,item);Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        var temp=file+".tmp";
        try{
            using(var f=new FileStream(temp,FileMode.Create,FileAccess.Write,FileShare.None)){
                JsonSerializer.Serialize(f,new Receipt(stage,DateTimeOffset.UtcNow),OfflineMailboxClient.Json);f.Flush(true);
            }
            File.Move(temp,file,true);
        }finally{if(File.Exists(temp))File.Delete(temp);}
    }
    private async Task RunAsync()
    {
        var ct=stopping.Token;
        using var throttle=new SemaphoreSlim(3);
        try{
            while(!ct.IsCancellationRequested){
                var peers=phones.List().Where(p=>p.Id!=PhoneDirectory.LegacyId).ToArray();
                bool error=false;
                await Task.WhenAll(peers.Select(async phone=>{
                    await throttle.WaitAsync(ct);
                    try{await SyncAsync(phone,ct);}
                    catch(OperationCanceledException) when(ct.IsCancellationRequested){throw;}
                    catch(Exception){
                        registered.TryRemove(phone.Id,out _);hasServerContact=false;error=true;SetPeerCheck(phone.Id,CloudMailboxAvailability.Unavailable);
                        foreach(var item in phone.Store.AllItems().Where(x=>x.Direction=="pc"&&x.Time>=enabledSince)){
                            try{if(Load(phone.Id,item.Id)?.Stage is not ("delivered" or "expired")&&!phone.Store.HasDirectReceipt(item.Id))
                                phone.Store.ReportOffline(item.Id,"云端连接失败 · 本地记录保留",0,item.Kind=="text"?1:item.Size,false,true);
                            }catch{/* Never destroy the source record. */}
                        }
                    }
                    finally{throttle.Release();}
                }));
                await wake.WaitAsync(error?TimeSpan.FromSeconds(15):TimeSpan.FromSeconds(3),ct);
            }
        }catch(OperationCanceledException) when(ct.IsCancellationRequested){}
    }
    private async Task SyncAsync(PhoneDirectory.Phone phone,CancellationToken ct)
    {
        var store=phone.Store;
        // A phone upgraded from the pre-mailbox release must connect once so we
        // can derive and persist its peer keys; don't send to any guessed identity.
        var peer=phones.Mailbox(phone.Id);
        var outgoing=store.AllItems().Where(x=>x.Direction=="pc"&&x.Time>=enabledSince).OrderBy(x=>x.Time).ToArray();
        if(peer is null){
            foreach(var item in outgoing)store.ReportOffline(item.Id,"云端待启用 · 手机需先连接一次",0,item.Kind=="text"?1:item.Size,false);
            return;
        }
        if(!registered.ContainsKey(peer.Id)){
            await client.RegisterPeerAsync(peer,ct);
            registered[peer.Id]=true;hasServerContact=true;
        }
        // Receive first; acknowledgement is after verified durable save.
        var incoming=await client.ListIncomingAsync(peer,ct);
        hasServerContact=true;ConfirmPeerContact(peer.Id);
        foreach(var manifest in incoming){
            try{await client.ImportAsync(peer,manifest,store,ct);}
            catch(OperationCanceledException) when(ct.IsCancellationRequested){throw;}
            catch(Exception){/* A corrupt packet cannot block delivery of unrelated valid messages. */}
        }
        foreach(var item in outgoing)
        {
            if(store.Find(item.Id) is null)continue;
            var total=item.Kind=="text"?1:item.Size;
            Receipt? prior=Load(peer.Id,item.Id);
            if(prior?.Stage=="delivered"||store.HasDirectReceipt(item.Id)){
                if(prior?.Stage!="delivered")Save(peer.Id,item.Id,"delivered");
                store.ReportOffline(item.Id,"对方已接收",total,total,false);continue;
            }
            if(prior?.Stage=="expired"||(prior is null&&DateTimeOffset.UtcNow-item.Time>=TimeSpan.FromDays(7))){
                if(prior?.Stage!="expired")Save(peer.Id,item.Id,"expired");
                store.ReportOffline(item.Id,"云端已过期 · 请重新发送",0,total,false,true);continue;
            }
            bool uploading=false;
            try{
                if(prior?.Stage=="committed"){
                    var latest=await client.GetAsync(peer,"h2p",item.Id,ct);
                    if(latest is null){Save(peer.Id,item.Id,"expired");store.ReportOffline(item.Id,"云端已过期 · 请重新发送",0,total,false,true);}
                    else if(latest.Acked){Save(peer.Id,item.Id,"delivered");store.ReportOffline(item.Id,"对方已接收",total,total,false);}
                    else store.ReportOffline(item.Id,"云端待接收",total,total,false);
                    continue;
                }
                // Give the direct path a brief head start for a currently online phone.
                // Missing receipt means upload, not falsely claiming delivery.
                if(phone.Online&&DateTimeOffset.UtcNow-item.Time<TimeSpan.FromSeconds(15))continue;
                if(!store.TryBeginCloudUpload(item.Id,total))continue;
                uploading=true;
                var uploaded=await client.UploadAsync(peer,item,item.Kind=="file"?store.FilePath(item):null,
                    sent=>store.ReportOffline(item.Id,"云端上传中",sent,total,true),ct);
                SetPeerCheck(peer.Id,CloudMailboxAvailability.Available);
                Save(peer.Id,item.Id,uploaded.Acked?"delivered":"committed");
                store.ReportOffline(item.Id,uploaded.Acked?"对方已接收":"云端待接收",total,total,false);
            }catch(OperationCanceledException) when(ct.IsCancellationRequested){
                store.ReportOffline(item.Id,"本地待上传 · 稍后重试",0,total,false);throw;
            }catch(HttpRequestException e){
                SetPeerCheck(peer.Id,e.StatusCode==(HttpStatusCode)429?CloudMailboxAvailability.CapacityFull:CloudMailboxAvailability.Unavailable);
                string label=e.StatusCode==(HttpStatusCode)429?"云端容量不足 · 等待重试":"云端连接失败 · 等待重试";
                store.ReportOffline(item.Id,label,0,total,false,true);
                // Clear registration and let the bounded outer retry re-establish it
                // after server restart/revocation or a transient transport failure.
                if(e.StatusCode!= (HttpStatusCode)429)throw;
            }catch(Exception){
                SetPeerCheck(peer.Id,CloudMailboxAvailability.Unavailable);
                store.ReportOffline(item.Id,"云端上传失败 · 本地文件保留",0,total,false,true);
            }finally{if(uploading)store.EndCloudUpload(item.Id);}
        }
    }
    public async ValueTask DisposeAsync()
    {
        phones.MailboxReady-=Wake;stopping.Cancel();
        try{await runner;}finally{client.Dispose();wake.Dispose();stopping.Dispose();}
    }
}

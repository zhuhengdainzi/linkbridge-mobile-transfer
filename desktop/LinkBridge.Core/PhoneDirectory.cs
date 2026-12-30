using System.Security.Cryptography;
using System.Text;

namespace LinkBridge.Core;

// Every upgraded phone presents a high-entropy installation credential over
// pinned TLS. Only its digest is used as the directory name, never transmitted
// back to another client. Old clients remain confined to their original store.
public sealed class PhoneDirectory
{
    public const string LegacyId = "legacy";
    public static readonly TimeSpan OfflineAfter = TimeSpan.FromSeconds(45);
    public static readonly TimeSpan CheckAfter = TimeSpan.FromSeconds(20);
    private readonly object gate = new();
    private readonly string root;
    private readonly Dictionary<string, Entry> entries = new();
    private readonly Func<DateTimeOffset> clock;
    private readonly string? pairingSecret;
    public event Action? Changed;
    internal event Action? MailboxReady;
    private sealed class Entry(string id, string name, TransferStore store)
    {
        public string Id = id, Name = name;
        public string Category = "未分组";
        public TransferStore Store = store;
        public DateTimeOffset Seen;
        public OfflinePeer? Mailbox;
        public int Active, EventChannels;
        public bool EventChannelInterrupted;
        public bool Archived;
    }
    public sealed record Phone(string Id, string Name, bool Online, DateTimeOffset LastSeen, TransferStore Store, string Category="未分组", bool Archived=false, PhonePresence Presence=PhonePresence.Offline)
    {
        public string Display => Name + (Presence==PhonePresence.Online?" · 在线":Presence==PhonePresence.Checking?" · 连接待确认":" · 离线");
    }
    public PhoneDirectory(string root, TransferStore legacy, Func<DateTimeOffset>? clock = null, string? pairingSecret = null)
    {
        this.root = root; this.clock=clock??(()=>DateTimeOffset.UtcNow);this.pairingSecret=pairingSecret;
        Directory.CreateDirectory(root);
        Add(LegacyId,"旧版共用记录",legacy);
        foreach (var dir in Directory.EnumerateDirectories(root).Take(128))
        {
            var id=Path.GetFileName(dir);
            if(id.Length!=64||!id.All(Uri.IsHexDigit))continue;
            var name=File.Exists(Path.Combine(dir,"name.txt"))?File.ReadAllText(Path.Combine(dir,"name.txt")):"手机 "+id[..6];
            var entry=Add(id,name,new TransferStore(Path.Combine(dir,"Transfers")));
            if(File.Exists(Path.Combine(dir,"category.txt")))entry.Category=File.ReadAllText(Path.Combine(dir,"category.txt"));
            entry.Archived=File.Exists(Path.Combine(dir,"archived.txt"));
            try{
                var keyFile=Path.Combine(dir,"offline-peer.json");
                if(File.Exists(keyFile)){
                    var saved=System.Text.Json.JsonSerializer.Deserialize<OfflinePeer>(File.ReadAllText(keyFile),OfflineMailboxClient.Json);
                    if(saved is {IsValid:true}&&saved.Id==id)entry.Mailbox=saved;
                }
            }catch(IOException){}catch(System.Text.Json.JsonException){}
        }
    }
    private Entry Add(string id,string name,TransferStore store)
    {
        var e=new Entry(id,name,store);
        entries.Add(id,e);
        store.Changed+=()=>Changed?.Invoke();
        store.IncomingAdded+=()=>RestoreOnActivity(e);
        return e;
    }
    public Phone[] List()
    {
        lock(gate) return entries.Values.Where(e=>e.Id!=LegacyId||e.Seen!=default||e.Store.List().Length>0)
            .Select(e=>new Phone(e.Id,e.Name,IsOnline(e),e.Seen,e.Store,e.Category,e.Archived,PresenceOf(e)))
            .OrderBy(e=>e.Id==LegacyId).ThenBy(e=>e.Name).ThenBy(e=>e.Id).ToArray();
    }
    private bool IsOnline(Entry entry)=>entry.Active>0||clock()-entry.Seen<=OfflineAfter;
    // Online remains unchanged for transfer routing/leases. Presence is an
    // additional UI observation: a closed event channel or stale heartbeat is
    // uncertain, not proof the mobile device is still online or reconnecting.
    private PhonePresence PresenceOf(Entry entry)
    {
        if(entry.Active>0)return PhonePresence.Online;
        if(entry.Seen==default||clock()-entry.Seen>OfflineAfter)return PhonePresence.Offline;
        return entry.EventChannelInterrupted||clock()-entry.Seen>CheckAfter?PhonePresence.Checking:PhonePresence.Online;
    }
    public Phone[] Visible()=>List().Where(p=>!p.Archived).ToArray();
    public Phone[] Archived()=>List().Where(p=>p.Archived).ToArray();
    // Archive is a local presentation preference, not removal from the peer
    // directory. The original store, keys, receipts and group membership stay in place.
    public void Archive(string id)
    {
        if(id==LegacyId)throw new ArgumentException("旧版共用记录不能归档");
        lock(gate)
        {
            var entry=entries.GetValueOrDefault(id)??throw new ArgumentException("手机不存在");
            if(IsOnline(entry))throw new InvalidOperationException("手机当前在线，不能移出会话列表");
            if(entry.Archived)return;
            var file=Path.Combine(root,entry.Id,"archived.txt");
            File.WriteAllText(file+".tmp","archived");
            File.Move(file+".tmp",file,true);
            entry.Archived=true;
        }
        Changed?.Invoke();
    }
    public void Restore(string id)
    {
        lock(gate)
        {
            var entry=entries.GetValueOrDefault(id)??throw new ArgumentException("手机不存在");
            if(!entry.Archived)return;
            RestoreLocked(entry);
        }
        Changed?.Invoke();
    }
    private void RestoreLocked(Entry entry)
    {
        File.Delete(Path.Combine(root,entry.Id,"archived.txt"));
        entry.Archived=false;
    }
    private bool TryRestoreLocked(Entry entry)
    {
        if(!entry.Archived)return false;
        // The UI preference must never block a cryptographically authenticated
        // connection or a durable incoming message/receipt.
        try{RestoreLocked(entry);return true;}
        catch(IOException){entry.Archived=false;return true;}
        catch(UnauthorizedAccessException){entry.Archived=false;return true;}
    }
    private void RestoreOnActivity(Entry entry)
    {
        bool restored;
        lock(gate)restored=TryRestoreLocked(entry);
        if(restored)Changed?.Invoke();
    }
    public OfflinePeer? Mailbox(string id){lock(gate)return entries.GetValueOrDefault(id)?.Mailbox;}
    public TransferStore? Find(string id){lock(gate)return entries.GetValueOrDefault(id)?.Store;}
    public string Name(string id){lock(gate)return entries.GetValueOrDefault(id)?.Name??"手机";}
    public void Categorize(string id,string category)
    {
        category=category.Trim();if(category.Length==0)category="未分组";
        if(id==LegacyId||category.Length>40||category.Any(char.IsControl))throw new ArgumentException("分组名称须为 1–40 个字符");
        lock(gate){var entry=entries.GetValueOrDefault(id)??throw new ArgumentException("手机不存在");
        var file=Path.Combine(root,id,"category.txt");File.WriteAllText(file+".tmp",category);File.Move(file+".tmp",file,true);entry.Category=category;}
        Changed?.Invoke();
    }
    public void Rename(string id,string name)
    {
        name=name.Trim();
        if(id==LegacyId||name.Length is <1 or >60||name.Any(char.IsControl))throw new ArgumentException("手机备注须为 1–60 个字符");
        lock(gate)
        {
            var entry=entries.GetValueOrDefault(id)??throw new ArgumentException("手机不存在");
            // A fixed directory derived from the credential, not user input.
            var file=Path.Combine(root,id,"name.txt");
            File.WriteAllText(file+".tmp",name);
            File.Move(file+".tmp",file,true);
            entry.Name=name;
        }
    }
    public int SendText(IEnumerable<string> ids,string text)
    {
        var targets=ids.Distinct().Select(Find).Where(s=>s is not null).Cast<TransferStore>().ToArray();
        foreach(var store in targets)store.AddText(text,"pc");
        return targets.Length;
    }
    public static string DeviceId(string credential)=>Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes(credential.ToLowerInvariant()))).ToLowerInvariant();
    public IDisposable Begin(string? credential,string? platform,bool health,out TransferStore store,bool eventChannel=false)
    {
        Entry entry;
        bool mailboxReady=false;
        bool restored=false;
        bool presenceChanged=false;
        bool track=credential is not null || !health;
        lock(gate)
        {
            if(credential is null)entry=entries[LegacyId];
            else {
                if(credential.Length!=64||!credential.All(Uri.IsHexDigit))throw new ArgumentException("Invalid phone credential");
                var id=DeviceId(credential);
                if(!entries.TryGetValue(id,out entry!)){
                    if(entries.Count>=129)throw new InvalidOperationException("Too many phones");
                    var name=(platform=="ios"?"iPhone":platform=="android"?"Android":"手机")+" "+id[..6].ToUpperInvariant();
                    var dir=Path.Combine(root,id);
                    Directory.CreateDirectory(dir);
                    File.WriteAllText(Path.Combine(dir,"name.txt"),name);
                    entry=Add(id,name,new TransferStore(Path.Combine(dir,"Transfers")));
                }
                // Called only after pairing-token and credential validation.
                restored=TryRestoreLocked(entry);
                if(entry.Mailbox is null && pairingSecret is not null)
                {
                    var derived=OfflinePeer.Derive(pairingSecret,credential);
                    var keyFile=Path.Combine(root,id,"offline-peer.json");
                    try{
                        File.WriteAllText(keyFile+".tmp",System.Text.Json.JsonSerializer.Serialize(derived,OfflineMailboxClient.Json));
                        File.Move(keyFile+".tmp",keyFile,true);
                        entry.Mailbox=derived;mailboxReady=true;
                    }catch(IOException){/* Direct transfer remains usable even if cloud config cannot be persisted. */}
                    catch(UnauthorizedAccessException){}
                }
            }
            store=entry.Store;
            if(track){
                var before=PresenceOf(entry);
                entry.Seen=clock();entry.Active++;entry.EventChannelInterrupted=false;
                if(eventChannel)entry.EventChannels++;
                presenceChanged=before!=PresenceOf(entry);
            }
        }
        if(mailboxReady)MailboxReady?.Invoke();
        if(restored||presenceChanged)Changed?.Invoke();
        return new Lease(()=>{
            if(!track)return;
            bool changed;
            lock(gate){
                var before=PresenceOf(entry);
                entry.Active--;entry.Seen=clock();
                if(eventChannel){entry.EventChannels--;if(entry.EventChannels==0)entry.EventChannelInterrupted=true;}
                else entry.EventChannelInterrupted=false;
                changed=before!=PresenceOf(entry);
            }
            if(changed)Changed?.Invoke();
        });
    }
    private sealed class Lease(Action release):IDisposable
    {
        private Action? releaseOnce=release;
        public void Dispose()=>Interlocked.Exchange(ref releaseOnce,null)?.Invoke();
    }
    // Target set is captured before any asynchronous work. Separate store and
    // file stream per recipient: switching chats cannot reroute a file.
    public async Task<(int Sent,int Failed)> SendFilesAsync(IEnumerable<string> ids,string path,string name,CancellationToken ct,Func<TransferStore,TransferItem,Task>? preview=null)
    {
        var targets=ids.Distinct().Select(Find).Where(s=>s is not null).Cast<TransferStore>().ToArray();
        var results=await Task.WhenAll(targets.Select(async store=>{
            try{await using var source=File.OpenRead(path);var item=await store.AddFileAsync(name,source,"pc",source.Length,null,ct);if(preview is not null)await preview(store,item);return true;}
            catch(Exception) when(!ct.IsCancellationRequested){return false;}
        }));
        return(results.Count(x=>x),results.Count(x=>!x));
    }
}

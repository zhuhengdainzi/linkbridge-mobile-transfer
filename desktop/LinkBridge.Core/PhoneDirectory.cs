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
        public int Active;
    }
    public sealed record Phone(string Id, string Name, bool Online, DateTimeOffset LastSeen, TransferStore Store, string Category="未分组")
    {
        public string Display => Name + (Online ? " · 在线" : " · 离线");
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
        return e;
    }
    public Phone[] List()
    {
        lock(gate) return entries.Values.Where(e=>e.Id!=LegacyId||e.Seen!=default||e.Store.List().Length>0)
            .Select(e=>new Phone(e.Id,e.Name,e.Active>0||clock()-e.Seen<=OfflineAfter,e.Seen,e.Store,e.Category))
            .OrderBy(e=>e.Id==LegacyId).ThenBy(e=>e.Name).ThenBy(e=>e.Id).ToArray();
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
    public IDisposable Begin(string? credential,string? platform,bool health,out TransferStore store)
    {
        Entry entry;
        bool mailboxReady=false;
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
            if(track){entry.Seen=clock();entry.Active++;}
        }
        if(mailboxReady)MailboxReady?.Invoke();
        return new Lease(()=>{if(track)lock(gate){entry.Active--;entry.Seen=clock();}});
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

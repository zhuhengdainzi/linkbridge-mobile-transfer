using System.Security.Cryptography;
using System.Text.Json;

namespace LinkBridge.Core;
public sealed record TransferItem(string Id, string Kind, string Direction, string Text, string Name,
    long Size, string Sha256, DateTimeOffset Time, string? PreviewSha256 = null, int? DurationSeconds = null, string? SenderId = null, string? SenderName = null);
public sealed class TransferStore
{
    public const int MaxPreviewBytes = 512 * 1024;
    public const long MaxFileBytes = 512L * 1024 * 1024;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly string root;
    private readonly object gate = new();
    private readonly List<TransferItem> items = new();
    private readonly Dictionary<string, TransferItem> pending = new();
    private readonly Dictionary<string, TransferProgress> progress = new();
    private readonly HashSet<string> cloudInFlight = new();
    private readonly Dictionary<string,TransferProgress> cloudProgress = new();
    public event Action? Changed;
    public event Action? RecordsChanged;
    internal event Action? IncomingAdded;
    internal void NotifyRecordsChanged()=>RecordsChanged?.Invoke();
    public string DirectoryPath => root;
    public TransferStore(string path)
    {
        root = Path.GetFullPath(path); Directory.CreateDirectory(root);
        foreach (var file in Directory.EnumerateFiles(root, "*.json"))
        {
            try { var x = JsonSerializer.Deserialize<TransferItem>(File.ReadAllText(file), Json); if (x is not null) items.Add(x); }
            catch (JsonException) { /* An incomplete or corrupted record is not served. */ }
            catch (IOException) { }
        }
    }
    internal TransferItem[] AllItems(){lock(gate)return items.ToArray();}
    public TransferItem[] List() { lock (gate) return items.OrderByDescending(x => x.Time).Take(500).ToArray(); }
    public (TransferItem Item, TransferProgress? Progress, bool Pending)[] DisplayList()
    {
        lock (gate) return items.Concat(pending.Values).OrderByDescending(x => x.Time).Take(500)
          .Select(x => (x, progress.TryGetValue(x.Id,out var direct)&&(direct.Active||direct.Label=="对方已接收")?direct:
                cloudProgress.GetValueOrDefault(x.Id)??progress.GetValueOrDefault(x.Id), pending.ContainsKey(x.Id))).ToArray();
    }
    public void Report(string id, string label, long transferred, long total, bool active, bool failed = false)
    {
        lock (gate)
        {
            if (!pending.ContainsKey(id) && !items.Any(x => x.Id == id)) return;
            var next = new TransferProgress(label, transferred, total, active, failed);
            if(progress.TryGetValue(id,out var same)&&same==next)return;
            if (progress.TryGetValue(id, out var previous) && previous.Active == active && previous.Label == label &&
                previous.Failed == failed && total > 0 && Math.Abs(transferred - previous.Transferred) < Math.Max(65536, total / 100) && transferred != total) return;
            progress[id] = next;
        }
        Changed?.Invoke();
    }
    internal bool TryBeginCloudUpload(string id,long total)
    {
        lock(gate){
            if(!items.Any(x=>x.Id==id)||ActiveLocked(id)||HasDirectReceipt(id))return false;
            cloudInFlight.Add(id);cloudProgress[id]=new TransferProgress("云端上传中",0,total,true);
        }
        Changed?.Invoke();return true;
    }
    internal void ReportOffline(string id,string label,long transferred,long total,bool active,bool failed=false)
    {
        lock(gate){
            if(!items.Any(x=>x.Id==id))return;
            var next=new TransferProgress(label,transferred,total,active,failed);
            if(cloudProgress.TryGetValue(id,out var old)&&old==next)return;
            cloudProgress[id]=next;
        }
        Changed?.Invoke();
    }
    internal void EndCloudUpload(string id){lock(gate)cloudInFlight.Remove(id);}
    public TransferItem? Find(string id) { lock (gate) return items.FirstOrDefault(x => x.Id == id); }
    public string FilePath(TransferItem item) => Path.Combine(root, item.Id + ".bin");
    public string PreviewPath(TransferItem item) => Path.Combine(root, item.Id + ".preview");
    // The store uses opaque .bin names internally. Explorer opens a verified,
    // human-readable copy without exposing or renaming the internal payload.
    public async Task<string> RevealNamedFileAsync(string id, CancellationToken cancellation)
    {
        var item = Find(id);
        if (item is null || item.Kind != "file") throw new InvalidOperationException("文件记录不存在");
        string name = string.Concat(item.Name.Select(c => Path.GetInvalidFileNameChars().Contains(c) || "\\/:*?\"<>|".Contains(c) || char.IsControl(c) ? '_' : c)).Trim().TrimEnd('.');
        if (string.IsNullOrWhiteSpace(name)) name="文件";
        string stem=Path.GetFileNameWithoutExtension(name).ToUpperInvariant();
        if (stem is "CON" or "PRN" or "AUX" or "NUL" || System.Text.RegularExpressions.Regex.IsMatch(stem, @"^(COM|LPT)[1-9]$")) name="_"+name;
        string destination=Path.Combine(root,"Received",item.Id,name);
        if (File.Exists(destination))
        {
            await using var existing=File.OpenRead(destination);
            if(existing.Length==item.Size && Convert.ToHexString(await SHA256.HashDataAsync(existing,cancellation)).Equals(item.Sha256,StringComparison.OrdinalIgnoreCase)) return destination;
            // A previously opened copy may have been edited; never overwrite it.
            destination=Path.Combine(root,"Received",item.Id,Guid.NewGuid().ToString("N"),name);
        }
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        string temp=destination+"."+Guid.NewGuid().ToString("N")+".part";
        try {
            File.Copy(FilePath(item),temp);
            await using(var read=File.OpenRead(temp))
                if(read.Length!=item.Size || !Convert.ToHexString(await SHA256.HashDataAsync(read,cancellation)).Equals(item.Sha256,StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("文件校验失败");
            File.Move(temp,destination);
            return destination;
        } finally { if(File.Exists(temp))File.Delete(temp); }
    }

    public static string MediaKind(string name) => Path.GetExtension(name).ToLowerInvariant() switch
    {
        ".jpg" or ".jpeg" or ".png" or ".gif" or ".webp" or ".bmp" or ".heic" or ".heif" => "image",
        ".mp4" or ".mov" or ".m4v" or ".webm" or ".avi" or ".mkv" => "video",
        ".mp3" or ".m4a" or ".aac" or ".wav" or ".ogg" or ".flac" => "audio",
        ".vcf" => "contact", ".geojson" => "location", _ => "file"
    };
    public TransferItem SetPreview(string id, byte[] bytes, int? durationSeconds)
    {
        if (bytes.Length < 8 || bytes.Length > MaxPreviewBytes || id.Length != 32 || !id.All(Uri.IsHexDigit))
            throw new ArgumentException("Invalid preview");
        if (!PreviewValidator.IsBoundedImage(bytes)) throw new ArgumentException("Invalid or oversized JPEG/PNG thumbnail");
        if (durationSeconds is < 0 or > 86400) throw new ArgumentException("Invalid duration");
        TransferItem updated;
        lock (gate)
        {
            var i = items.FindIndex(x => x.Id == id);
            if (i < 0 || items[i].Kind != "file" || MediaKind(items[i].Name) is not ("image" or "video"))
                throw new ArgumentException("Preview target is not a media item");
            var item = items[i];
            var final = PreviewPath(item);
            var hash = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
            updated = item with { PreviewSha256 = hash, DurationSeconds = durationSeconds };
            var temp = final + ".tmp";
            var metadata = Path.Combine(root, id + ".json");
            try {
                File.WriteAllBytes(temp, bytes); File.Move(temp, final, true);
                File.WriteAllText(metadata + ".tmp", JsonSerializer.Serialize(updated, Json));
                File.Move(metadata + ".tmp", metadata, true);
                items[i] = updated;
            } finally {
                if (File.Exists(temp)) File.Delete(temp);
                if (File.Exists(metadata + ".tmp")) File.Delete(metadata + ".tmp");
            }
        }
        RecordsChanged?.Invoke(); Changed?.Invoke();
        return updated;
    }
    private bool ActiveLocked(string id) => pending.ContainsKey(id) || cloudInFlight.Contains(id) ||
        (progress.TryGetValue(id, out var state) && state.Active);

    // Remove chat metadata only; preserve transferred bytes and any user originals.
    // Remove persisted metadata so a deleted record cannot reappear after restart.
    private void RemoveLocked(TransferItem item)
    {
        string metadata = Path.Combine(root, item.Id + ".json");
        if(item.Direction=="phone"){
            var tombstone=IncomingTombstone(item.Id);
            Directory.CreateDirectory(Path.GetDirectoryName(tombstone)!);
            WriteAtomic(tombstone,IncomingFingerprint(item));
        }
        if (File.Exists(metadata)) File.Delete(metadata);
        items.Remove(item);
        progress.Remove(item.Id);cloudProgress.Remove(item.Id);
    }

    public bool DeleteRecord(string id)
    {
        if (id.Length != 32 || !id.All(Uri.IsHexDigit)) throw new ArgumentException("Invalid item ID");
        bool removed = false;
        lock (gate)
        {
            if (ActiveLocked(id)) throw new InvalidOperationException("文件正在传输，请稍后再试");
            var item = items.FirstOrDefault(x => x.Id == id);
            if (item is not null) { RemoveLocked(item); removed = true; }
        }
        if (removed) { RecordsChanged?.Invoke(); Changed?.Invoke(); }
        return removed;
    }

    public int ClearRecords()
    {
        int removed = 0;
        try
        {
            lock (gate)
            {
                if (pending.Count > 0 || items.Any(x => ActiveLocked(x.Id)))
                    throw new InvalidOperationException("文件正在传输，请稍后再试");
                foreach (var item in items.ToArray()) { RemoveLocked(item); removed++; }
            }
        }
        finally { if (removed > 0) { RecordsChanged?.Invoke(); Changed?.Invoke(); } }
        return removed;
    }

    private TransferItem Save(TransferItem item)
    {
        string final = Path.Combine(root, item.Id + ".json");
        lock (gate) {
            File.WriteAllText(final + ".tmp", JsonSerializer.Serialize(item, Json));
            File.Move(final + ".tmp", final);
            items.Add(item); pending.Remove(item.Id);
        }
        if(item.Direction=="phone")IncomingAdded?.Invoke();
        RecordsChanged?.Invoke(); Changed?.Invoke(); return item;
    }
    public TransferItem AddText(string text, string direction, string? senderId=null, string? senderName=null)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Length > 65536) throw new ArgumentException("Text must be 1–65536 characters");
        return Save(new(Guid.NewGuid().ToString("N"), "text", direction, text, "", 0, "", DateTimeOffset.UtcNow, SenderId:senderId, SenderName:senderName));
    }

    private string IncomingTombstone(string id)=>Path.Combine(root,"offline-tombstones",id+".json");
    private string DirectReceipt(string id)=>Path.Combine(root,"offline-receipts",id);
    private static void WriteAtomic(string path,string value)
    {
        var temp=path+"."+Guid.NewGuid().ToString("N")+".tmp";
        try{
            using(var f=new FileStream(temp,FileMode.CreateNew,FileAccess.Write,FileShare.None)){
                f.Write(System.Text.Encoding.UTF8.GetBytes(value));f.Flush(true);
            }
            File.Move(temp,path,true);
        }finally{if(File.Exists(temp))File.Delete(temp);}
    }
    public bool HasDirectReceipt(string id)=>OfflineMailboxClient.IsHex(id,32)&&File.Exists(DirectReceipt(id));
    public void RecordDirectReceipt(string id)
    {
        lock(gate){
            var item=items.FirstOrDefault(x=>x.Id==id);
            if(item is null||item.Direction!="pc"||!OfflineMailboxClient.IsHex(id,32))throw new InvalidDataException("Invalid direct receipt");
            var path=DirectReceipt(id);Directory.CreateDirectory(Path.GetDirectoryName(path)!);WriteAtomic(path,"received");
        }
    }
    internal void ValidateIncoming(TransferItem item)
    {
        if(!OfflineMailboxClient.IsHex(item.Id,32)||item.Direction!="phone"||item.Text is null||item.Name is null||item.Sha256 is null||
            item.SenderId is not null||item.SenderName is not null||item.Size<0||item.Size>MaxFileBytes)
            throw new InvalidDataException("Invalid private message");
        if(item.Kind=="text"){
            if(string.IsNullOrWhiteSpace(item.Text)||item.Text.Length>65536||item.Name!=""||item.Size!=0||item.Sha256!="")
                throw new InvalidDataException("Invalid private text");
        }else if(item.Kind=="file"){
            if(item.Text!=""||string.IsNullOrWhiteSpace(item.Name)||item.Name.Length>240||item.Name.Contains('/')||item.Name.Contains('\\')||
                item.Name.Any(char.IsControl)||!OfflineMailboxClient.IsHex(item.Sha256,64))
                throw new InvalidDataException("Invalid private file");
        }else throw new InvalidDataException("Unknown private message type");
    }
    private static string IncomingFingerprint(TransferItem item)=>Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
        new{item.Id,item.Kind,item.Direction,item.Text,item.Name,item.Size,sha256=item.Sha256.ToLowerInvariant()},Json))).ToLowerInvariant();
    private static bool SameIncoming(TransferItem a,TransferItem b)=>a.Id==b.Id&&a.Direction==b.Direction&&a.Kind==b.Kind&&
        a.Text==b.Text&&a.Name==b.Name&&a.Size==b.Size&&string.Equals(a.Sha256,b.Sha256,StringComparison.OrdinalIgnoreCase);
    // Must be called under gate. Deleted incoming IDs remain durable tombstones; the same
    // message may still need a cloud ACK but must not reappear after local deletion.
    private TransferItem? ExistingIncomingLocked(TransferItem item,bool verifyFile)
    {
        var found=items.FirstOrDefault(x=>x.Id==item.Id);
        if(found is not null){
            if(!SameIncoming(found,item))throw new InvalidDataException("Conflicting message ID");
            if(verifyFile&&found.Kind=="file"){
                string path=FilePath(found);
                if(!File.Exists(path))return null;
                using var file=File.OpenRead(path);
                if(file.Length!=found.Size||!Convert.ToHexString(SHA256.HashData(file)).Equals(found.Sha256,StringComparison.OrdinalIgnoreCase))return null;
            }
            return found;
        }
        var tombstone=IncomingTombstone(item.Id);
        if(!File.Exists(tombstone))return null;
        if(File.ReadAllText(tombstone)!=IncomingFingerprint(item))throw new InvalidDataException("Conflicting deleted message ID");
        return item;
    }
    internal bool HasIncoming(TransferItem item)
    {
        ValidateIncoming(item);
        lock(gate)return ExistingIncomingLocked(item,true) is not null;
    }
    // Used both by the optional direct stable-ID API and encrypted cloud imports.
    public async Task<TransferItem> ImportIncomingAsync(TransferItem raw,Stream? input,CancellationToken ct)
    {
        ValidateIncoming(raw);
        var item=raw with{PreviewSha256=null,DurationSeconds=null};
        string? temp=null;bool progressOwner=false;bool changed=false;bool added=false;
        try{
            lock(gate){
                // Reject conflicting IDs immediately, but still verify a duplicate upload body below.
                var existing=ExistingIncomingLocked(item,false);
                if(item.Kind=="text"&&existing is not null)return existing;
                if(item.Kind=="file"&&existing is null&&!pending.ContainsKey(item.Id)){
                    pending[item.Id]=item;progressOwner=true;
                }
            }
            if(item.Kind=="file"){
                if(input is null)throw new InvalidDataException("Missing file data");
                temp=Path.Combine(root,item.Id+"."+Guid.NewGuid().ToString("N")+".part");
                using var sha=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                long count=0;
                if(progressOwner)Report(item.Id,"接收中",0,item.Size,true);
                await using(var output=new FileStream(temp,FileMode.CreateNew,FileAccess.Write,FileShare.None,65536,true)){
                    byte[] buffer=new byte[65536];int n;
                    while((n=await input.ReadAsync(buffer,ct))>0){
                        count+=n;if(count>item.Size)throw new InvalidDataException("Incorrect file length");
                        sha.AppendData(buffer,0,n);await output.WriteAsync(buffer.AsMemory(0,n),ct);
                        if(progressOwner)Report(item.Id,"接收中",count,item.Size,true);
                    }
                    output.Flush(true);
                }
                if(count!=item.Size||!Convert.ToHexString(sha.GetHashAndReset()).Equals(item.Sha256,StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("Incorrect incoming file digest");
            }
            lock(gate){
                var existing=ExistingIncomingLocked(item,true);
                if(existing is not null)return existing;
                if(temp is not null){
                    File.Move(temp,FilePath(item),true);temp=null;
                }
                // A matching record whose bytes had been corrupted or removed can be safely
                // repaired with the verified exact payload, retaining its original metadata.
                var same=items.FirstOrDefault(x=>x.Id==item.Id);
                if(same is not null){item=same;}
                else{
                    WriteAtomic(Path.Combine(root,item.Id+".json"),JsonSerializer.Serialize(item,Json));
                    items.Add(item);added=true;
                }
                if(progressOwner)pending.Remove(item.Id);
                changed=true;
            }
            return item;
        }finally{
            if(temp is not null&&File.Exists(temp))File.Delete(temp);
            if(progressOwner){
                lock(gate){pending.Remove(item.Id);if(!changed&&!items.Any(x=>x.Id==item.Id))progress.Remove(item.Id);}
                if(changed)Report(item.Id,"已接收",item.Size,item.Size,false);
                else if(Find(item.Id) is not null)Report(item.Id,"已接收",item.Size,item.Size,false);
            }
            if(added)IncomingAdded?.Invoke();
            if(changed){RecordsChanged?.Invoke();Changed?.Invoke();}
            else if(progressOwner)Changed?.Invoke();
        }
    }

    public async Task<TransferItem> AddFileAsync(string name, Stream input, string direction,
        long? expectedSize, string? expectedHash, CancellationToken cancellation, string? senderId=null, string? senderName=null)
    {
        if (expectedSize is < 0 or > MaxFileBytes) throw new ArgumentException("File too large");
        name = Path.GetFileName(name.Replace('\\','/'));
        if (string.IsNullOrWhiteSpace(name) || name.Length > 240 || name.Any(char.IsControl)) throw new ArgumentException("Invalid filename");
        var id = Guid.NewGuid().ToString("N"); var temp = Path.Combine(root, id + ".part"); var final = Path.Combine(root, id + ".bin");
        long size = 0; string hash;
        var started = DateTimeOffset.UtcNow;
        lock (gate) pending[id] = new(id, "file", direction, "", name, expectedSize ?? 0, "", started, SenderId:senderId, SenderName:senderName);
        Report(id, direction == "pc" ? "准备文件" : "接收中", 0, expectedSize ?? 0, true);
        try
        {
            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true))
            {
                byte[] buffer = new byte[65536]; int n;
                while ((n = await input.ReadAsync(buffer, cancellation)) > 0)
                {
                    size += n;
                    if (size > MaxFileBytes || (expectedSize.HasValue && size > expectedSize.Value)) throw new ArgumentException("File exceeds declared size");
                    sha.AppendData(buffer, 0, n);
                    await output.WriteAsync(buffer.AsMemory(0, n), cancellation);
                    Report(id, direction == "pc" ? "准备文件" : "接收中", size, expectedSize ?? 0, true);
                }
            }
            hash = Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant();
            if (expectedSize.HasValue && size != expectedSize.Value) throw new ArgumentException("Incorrect file length");
            if (expectedHash is not null && !string.Equals(hash, expectedHash, StringComparison.OrdinalIgnoreCase)) throw new ArgumentException("SHA256 mismatch");
            File.Move(temp, final);
            try {
                var item=Save(new(id, "file", direction, "", name, size, hash, started, SenderId:senderId, SenderName:senderName));
                Report(id, direction == "pc" ? "等待手机接收" : "已接收", direction == "pc" ? 0 : size, size, false);
                return item;
            }
            catch { File.Delete(final); throw; }
        }
        finally {
            if (File.Exists(temp)) File.Delete(temp);
            bool failed;
            lock (gate) failed = pending.Remove(id);
            if (failed) {lock(gate) progress.Remove(id);Changed?.Invoke();}
        }
    }
}

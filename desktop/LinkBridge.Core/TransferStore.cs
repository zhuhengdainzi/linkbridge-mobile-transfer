using System.Security.Cryptography;
using System.Text.Json;

namespace LinkBridge.Core;
public sealed record TransferItem(string Id, string Kind, string Direction, string Text, string Name,
    long Size, string Sha256, DateTimeOffset Time, string? PreviewSha256 = null, int? DurationSeconds = null);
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
    public event Action? Changed;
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
    public TransferItem[] List() { lock (gate) return items.OrderByDescending(x => x.Time).Take(500).ToArray(); }
    public (TransferItem Item, TransferProgress? Progress, bool Pending)[] DisplayList()
    {
        lock (gate) return items.Concat(pending.Values).OrderByDescending(x => x.Time).Take(500)
          .Select(x => (x, progress.GetValueOrDefault(x.Id), pending.ContainsKey(x.Id))).ToArray();
    }
    public void Report(string id, string label, long transferred, long total, bool active, bool failed = false)
    {
        lock (gate)
        {
            var next = new TransferProgress(label, transferred, total, active, failed);
            if (progress.TryGetValue(id, out var previous) && previous.Active == active && previous.Label == label &&
                previous.Failed == failed && total > 0 && Math.Abs(transferred - previous.Transferred) < Math.Max(65536, total / 100) && transferred != total) return;
            progress[id] = next;
        }
        Changed?.Invoke();
    }
    public TransferItem? Find(string id) { lock (gate) return items.FirstOrDefault(x => x.Id == id); }
    public string FilePath(TransferItem item) => Path.Combine(root, item.Id + ".bin");
    public string PreviewPath(TransferItem item) => Path.Combine(root, item.Id + ".preview");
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
        Changed?.Invoke();
        return updated;
    }
    private TransferItem Save(TransferItem item)
    {
        string final = Path.Combine(root, item.Id + ".json");
        File.WriteAllText(final + ".tmp", JsonSerializer.Serialize(item, Json));
        File.Move(final + ".tmp", final);
        lock (gate) { items.Add(item); pending.Remove(item.Id); }
        Changed?.Invoke(); return item;
    }
    public TransferItem AddText(string text, string direction)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Length > 65536) throw new ArgumentException("Text must be 1–65536 characters");
        return Save(new(Guid.NewGuid().ToString("N"), "text", direction, text, "", 0, "", DateTimeOffset.UtcNow));
    }
    public async Task<TransferItem> AddFileAsync(string name, Stream input, string direction,
        long? expectedSize, string? expectedHash, CancellationToken cancellation)
    {
        if (expectedSize is < 0 or > MaxFileBytes) throw new ArgumentException("File too large");
        name = Path.GetFileName(name.Replace('\\','/'));
        if (string.IsNullOrWhiteSpace(name) || name.Length > 240 || name.Any(char.IsControl)) throw new ArgumentException("Invalid filename");
        var id = Guid.NewGuid().ToString("N"); var temp = Path.Combine(root, id + ".part"); var final = Path.Combine(root, id + ".bin");
        long size = 0; string hash;
        var started = DateTimeOffset.UtcNow;
        lock (gate) pending[id] = new(id, "file", direction, "", name, expectedSize ?? 0, "", started);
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
                var item=Save(new(id, "file", direction, "", name, size, hash, started));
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

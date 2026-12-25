using System.Security.Cryptography;
using System.Text.Json;

namespace LinkBridge.Core;
public sealed record TransferItem(string Id, string Kind, string Direction, string Text, string Name,
    long Size, string Sha256, DateTimeOffset Time);
public sealed class TransferStore
{
    public const long MaxFileBytes = 512L * 1024 * 1024;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly string root;
    private readonly object gate = new();
    private readonly List<TransferItem> items = new();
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
    public TransferItem? Find(string id) { lock (gate) return items.FirstOrDefault(x => x.Id == id); }
    public string FilePath(TransferItem item) => Path.Combine(root, item.Id + ".bin");
    private TransferItem Save(TransferItem item)
    {
        string final = Path.Combine(root, item.Id + ".json");
        File.WriteAllText(final + ".tmp", JsonSerializer.Serialize(item, Json));
        File.Move(final + ".tmp", final);
        lock (gate) items.Add(item);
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
                }
            }
            hash = Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant();
            if (expectedSize.HasValue && size != expectedSize.Value) throw new ArgumentException("Incorrect file length");
            if (expectedHash is not null && !string.Equals(hash, expectedHash, StringComparison.OrdinalIgnoreCase)) throw new ArgumentException("SHA256 mismatch");
            File.Move(temp, final);
            try { return Save(new(id, "file", direction, "", name, size, hash, DateTimeOffset.UtcNow)); }
            catch { File.Delete(final); throw; }
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }
}

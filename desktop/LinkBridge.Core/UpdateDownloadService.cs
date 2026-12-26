using System.Net.Http;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace LinkBridge.Core;

/// Download only an already selected release asset, verify its exact size and SHA-256,
/// then atomically move the verified file into a version-specific local folder.
public static class UpdateDownloadService
{
    public const long MaxPackageBytes = 512L * 1024 * 1024;

    public static bool IsTrustedDownloadUri(Uri uri) =>
        uri.IsAbsoluteUri && uri.Scheme == Uri.UriSchemeHttps &&
        uri.IsDefaultPort && string.IsNullOrEmpty(uri.UserInfo) &&
        (uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase) ||
         uri.Host.EndsWith(".githubusercontent.com", StringComparison.OrdinalIgnoreCase));

    public static async Task<string> DownloadAsync(UpdateInfo update, string root,
        IProgress<double>? progress, CancellationToken ct)
    {
        var name = update.Download.Segments.Last();
        if (update.Size is <= 0 or > MaxPackageBytes ||
            !Regex.IsMatch(update.Sha256, "^[a-fA-F0-9]{64}$") ||
            !IsTrustedDownloadUri(update.Download) ||
            update.Download.Host != "github.com" ||
            (name != "LinkBridge-Windows-x64.exe" && name != UpdateService.VersionedName("LinkBridge-Windows-x64.exe",update.Version)))
            throw new InvalidDataException("安装包信息无效");
        var dir = Path.Combine(root, update.Version.ToString());
        using var handler = new HttpClientHandler { AllowAutoRedirect = false };
        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(30) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("LinkBridge/" + UpdateService.CurrentVersion);
        var uri = update.Download;
        for (int redirect = 0; redirect < 6; redirect++)
        {
            using var response = await client.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, ct);
            if ((int)response.StatusCode is 301 or 302 or 303 or 307 or 308)
            {
                var location = response.Headers.Location ?? throw new InvalidDataException("下载重定向无效");
                uri = new Uri(uri, location);
                if (!IsTrustedDownloadUri(uri)) throw new InvalidDataException("不可信的下载重定向地址");
                continue;
            }
            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentLength is long length && length != update.Size)
                throw new InvalidDataException("安装包大小不正确");
            await using var input = await response.Content.ReadAsStreamAsync(ct);
            return await WriteVerifiedAsync(input, dir, name,
                update.Size, update.Sha256, progress, ct);
        }
        throw new InvalidDataException("下载重定向次数过多");
    }

    public static async Task<string> WriteVerifiedAsync(Stream input, string directory, string filename,
        long expectedBytes, string expectedHash, IProgress<double>? progress, CancellationToken ct)
    {
        if (expectedBytes is <= 0 or > MaxPackageBytes ||
            !Regex.IsMatch(expectedHash, "^[a-fA-F0-9]{64}$") ||
            filename != Path.GetFileName(filename)) throw new InvalidDataException("安装包信息无效");
        Directory.CreateDirectory(directory);
        string target = Path.Combine(directory, filename);
        string part = target + "." + Guid.NewGuid().ToString("N") + ".part";
        try
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            long count = 0;
            await using (var output = new FileStream(part, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true))
            {
                byte[] buffer = new byte[65536];
                int n;
                while ((n = await input.ReadAsync(buffer.AsMemory(), ct).AsTask().WaitAsync(TimeSpan.FromSeconds(30), ct)) > 0)
                {
                    count += n;
                    if (count > expectedBytes) throw new InvalidDataException("安装包超过声明大小");
                    await output.WriteAsync(buffer.AsMemory(0, n), ct);
                    hash.AppendData(buffer, 0, n);
                    progress?.Report((double)count / expectedBytes);
                }
            }
            if (count != expectedBytes || !Convert.ToHexString(hash.GetHashAndReset()).Equals(expectedHash, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("安装包完整性校验失败");
            File.Move(part, target, true);
            return target;
        }
        finally { if (File.Exists(part)) File.Delete(part); }
    }
}

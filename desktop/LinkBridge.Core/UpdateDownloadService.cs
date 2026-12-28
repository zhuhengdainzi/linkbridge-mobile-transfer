using System.Net.Http;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace LinkBridge.Core;

/// Download only an already selected release asset, verify its exact size and SHA-256,
/// then atomically move the verified file into a version-specific local folder.
public static class UpdateDownloadService
{
    public const long MaxPackageBytes = 512L * 1024 * 1024;

    // Only GitHub's known release CDN hosts may serve redirected packages.
    // An opaque signed CDN query is allowed; arbitrary initial URLs are not.
    public static bool IsTrustedDownloadUri(Uri uri) =>
        uri.IsAbsoluteUri && uri.Scheme == Uri.UriSchemeHttps && uri.IsDefaultPort &&
        string.IsNullOrEmpty(uri.UserInfo) && string.IsNullOrEmpty(uri.Fragment) &&
        (uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase) ||
         uri.Host.Equals("release-assets.githubusercontent.com", StringComparison.OrdinalIgnoreCase) ||
         uri.Host.Equals("objects.githubusercontent.com", StringComparison.OrdinalIgnoreCase));

    public static async Task<string> DownloadAsync(UpdateInfo update, string root,
        IProgress<double>? progress, CancellationToken ct)
    {
        const string platform = "LinkBridge-Windows-x64.exe";
        if (update.Size is <= 0 or > MaxPackageBytes ||
            !Regex.IsMatch(update.Sha256, "^[a-fA-F0-9]{64}$") ||
            (!UpdateService.IsMirrorAsset(update, platform) && !UpdateService.IsGitHubAsset(update, platform)))
            throw new InvalidDataException("安装包信息无效");
        var name = update.Download.Segments.Last();
        var dir = Path.Combine(root, update.Version.ToString());
        using var handler = new HttpClientHandler { AllowAutoRedirect = false, AutomaticDecompression = System.Net.DecompressionMethods.None };
        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(30) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("LinkBridge/" + UpdateService.CurrentVersion);
        return await DownloadWithFallbackAsync(update, platform, async (uri, token) =>
        {
            bool mirror = uri.Host == "hengnuoan.cn";
            for (int redirect = 0; redirect < 6; redirect++)
            {
                using var response = await client.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, token);
                if ((int)response.StatusCode is 301 or 302 or 303 or 307 or 308)
                {
                    if (mirror) throw new InvalidDataException("镜像安装包不允许重定向");
                    var location = response.Headers.Location ?? throw new InvalidDataException("下载重定向无效");
                    uri = new Uri(uri, location);
                    // Do not permit another github.com page or a mirror redirect.
                    if (!IsTrustedDownloadUri(uri) || uri.Host == "github.com") throw new InvalidDataException("不可信的下载重定向地址");
                    continue;
                }
                response.EnsureSuccessStatusCode();
                if (response.Content.Headers.ContentLength is long length && length != update.Size)
                    throw new InvalidDataException("安装包大小不正确");
                await using var input = await response.Content.ReadAsStreamAsync(token);
                return await WriteVerifiedAsync(input, dir, name,
                    update.Size, update.Sha256, progress, token);
            }
            throw new InvalidDataException("下载重定向次数过多");
        }, ct);
    }

    // If the mirror is unreachable, derive the original GitHub asset URL from
    // the validated tuple, without trusting a redirect or a second digest.
    // Never hide an integrity / trust failure behind a second attempt.
    public static async Task<T> DownloadWithFallbackAsync<T>(UpdateInfo update, string platform,
        Func<Uri,CancellationToken,Task<T>> attempt, CancellationToken ct)
    {
        if (!UpdateService.IsMirrorAsset(update, platform) && !UpdateService.IsGitHubAsset(update, platform))
            throw new InvalidDataException("安装包地址无效");
        try { return await attempt(update.Download, ct); }
        catch (Exception e) when (UpdateService.IsMirrorAsset(update, platform) && !ct.IsCancellationRequested &&
            (e is HttpRequestException or OperationCanceledException or TimeoutException))
        {
            return await attempt(UpdateService.GitHubAsset(update.Version, UpdateService.VersionedName(platform,update.Version)), ct);
        }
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

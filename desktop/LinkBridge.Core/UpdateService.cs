using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace LinkBridge.Core;

public sealed record UpdateInfo(Version Version, Uri Download, string Sha256, long Size);
public static class UpdateService
{
    public const string CurrentVersion = "0.5.0";
    public const string MirrorBase = "https://hengnuoan.cn/linkbridge/updates";
    public const string MirrorFeed = MirrorBase + "/update.json";
    public const string Repo = "https://github.com/zhuhengdainzi/linkbridge-mobile-transfer";
    public const string RawFeed = "https://raw.githubusercontent.com/zhuhengdainzi/linkbridge-mobile-transfer/main/update.json";
    public const string Api = "https://api.github.com/repos/zhuhengdainzi/linkbridge-mobile-transfer/releases?per_page=20";
    public const int MaxManifestBytes = 4 * 1024 * 1024;
    private static readonly string[] Names = ["LinkBridge-Windows-x64.exe", "LinkBridge-Android-arm64.apk", "LinkBridge-iOS-unsigned.ipa"];

    public static string VersionedName(string name, Version version)
    {
        if (name == Names[2]) return $"LinkBridge-iOS-v{version}-unsigned.ipa";
        return Path.GetFileNameWithoutExtension(name) + "-v" + version + Path.GetExtension(name);
    }

    public static bool IsValidVersion(Version version) =>
        version.Build >= 0 && version.Revision == -1 && version.Major <= 99999 && version.Minor <= 99999 && version.Build <= 99999;

    public static Uri MirrorAsset(Version version, string versionedName) => new($"{MirrorBase}/v{version}-preview/{versionedName}");
    public static Uri GitHubAsset(Version version, string name, bool preview = true) =>
        new($"{Repo}/releases/download/v{version}{(preview ? "-preview" : "")}/{name}");

    public static bool IsMirrorAsset(UpdateInfo update, string platformName) =>
        IsValidVersion(update.Version) && Names.Contains(platformName) &&
        update.Download.IsAbsoluteUri &&
        update.Download.OriginalString == MirrorAsset(update.Version, VersionedName(platformName, update.Version)).AbsoluteUri;

    public static bool IsGitHubAsset(UpdateInfo update, string platformName)
    {
        if (!IsValidVersion(update.Version) || !Names.Contains(platformName) || !update.Download.IsAbsoluteUri) return false;
        var name = update.Download.Segments.Last();
        return (name == platformName || name == VersionedName(platformName, update.Version)) &&
            (update.Download.OriginalString == GitHubAsset(update.Version, name).AbsoluteUri ||
             update.Download.OriginalString == GitHubAsset(update.Version, name, false).AbsoluteUri);
    }

    public static async Task<UpdateInfo?> CheckAsync(CancellationToken ct)
    {
        using var handler = new HttpClientHandler { AllowAutoRedirect = false };
        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(12) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("LinkBridge/" + CurrentVersion);
        client.DefaultRequestHeaders.Accept.ParseAdd("application/json");
        return await CheckFeedsAsync(async (uri, token) =>
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(12));
            using var response = await client.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentLength > MaxManifestBytes) throw new InvalidDataException("版本清单过大");
            await using var input = await response.Content.ReadAsStreamAsync(deadline.Token);
            using var output = new MemoryStream();
            byte[] buffer = new byte[16384];
            int n;
            while ((n = await input.ReadAsync(buffer.AsMemory(), deadline.Token)) > 0)
            {
                if (output.Length + n > MaxManifestBytes) throw new InvalidDataException("版本清单过大");
                output.Write(buffer, 0, n);
            }
            return new UTF8Encoding(false, true).GetString(output.ToArray());
        }, Version.Parse(CurrentVersion), Names[0], ct);
    }

    // Separate feed-selection from transport so the exact priority/failover can
    // be verified without network access. Cancellation is never swallowed.
    public static async Task<UpdateInfo?> CheckFeedsAsync(
        Func<Uri,CancellationToken,Task<string>> fetch, Version current, string assetName, CancellationToken ct)
    {
        try { return Select(await fetch(new Uri(MirrorFeed), ct), current, assetName, mirror: true); }
        catch (Exception e) when (!ct.IsCancellationRequested && IsFeedFailure(e)) { }
        try { return Select(await fetch(new Uri(RawFeed), ct), current, assetName); }
        catch (Exception e) when (!ct.IsCancellationRequested && IsFeedFailure(e)) { }
        return Select(await fetch(new Uri(Api), ct), current, assetName);
    }

    private static bool IsFeedFailure(Exception e) => e is HttpRequestException or OperationCanceledException
        or IOException or InvalidDataException or JsonException or DecoderFallbackException or TimeoutException;

    public static UpdateInfo? Select(string json, Version current, string assetName, bool mirror = false)
    {
        if (!Names.Contains(assetName)) return null;
        if (Encoding.UTF8.GetByteCount(json) > MaxManifestBytes) throw new InvalidDataException("版本清单过大");
        using var document = JsonDocument.Parse(json);
        if (document.RootElement.ValueKind != JsonValueKind.Array) throw new InvalidDataException("Invalid release feed");
        UpdateInfo? best = null;
        bool completeMirror = false;
        foreach (var release in document.RootElement.EnumerateArray())
        {
            if (release.ValueKind != JsonValueKind.Object || !release.TryGetProperty("draft", out var draft) || draft.ValueKind != JsonValueKind.False ||
                !release.TryGetProperty("tag_name", out var tagValue) || tagValue.ValueKind != JsonValueKind.String ||
                !release.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Array) continue;
            string tag = tagValue.GetString()!;
            var match = Regex.Match(tag, @"^v(\d{1,5}\.\d{1,5}\.\d{1,5})(?:-preview)?$");
            if (!match.Success || !Version.TryParse(match.Groups[1].Value, out var version) ||
                !IsValidVersion(version) || match.Groups[1].Value != version.ToString() || (mirror && tag != $"v{version}-preview")) continue;
            if (!mirror && (version <= current || (best is not null && version <= best.Version))) continue;
            var candidates = new Dictionary<string, UpdateInfo>();
            var versioned = Names.Select(n => VersionedName(n,version)).ToArray();
            var seen = new HashSet<string>();
            foreach (var asset in assets.EnumerateArray())
            {
                if (asset.ValueKind != JsonValueKind.Object || !asset.TryGetProperty("name", out var n) || n.ValueKind != JsonValueKind.String) continue;
                string name = n.GetString()!;
                if (mirror ? !versioned.Contains(name) : (!Names.Contains(name) && !versioned.Contains(name))) continue;
                // Duplicate declarations (even if one is malformed) are not a valid mirror.
                if (mirror && !seen.Add(name)) throw new InvalidDataException("重复的镜像安装包");
                if (!asset.TryGetProperty("browser_download_url", out var u) || u.ValueKind != JsonValueKind.String ||
                    !asset.TryGetProperty("digest", out var d) || d.ValueKind != JsonValueKind.String ||
                    !asset.TryGetProperty("size", out var z) || z.ValueKind != JsonValueKind.Number ||
                    !z.TryGetInt64(out var size) || size <= 0 || size > UpdateDownloadService.MaxPackageBytes) continue;
                string url = u.GetString()!, digest = d.GetString()!;
                var expected = mirror ? MirrorAsset(version, name).AbsoluteUri : $"{Repo}/releases/download/{tag}/{name}";
                if (url != expected || !Regex.IsMatch(digest, "^sha256:[0-9a-fA-F]{64}$")) continue;
                candidates[name] = new UpdateInfo(version, new Uri(url), digest[7..], size);
            }
            // Only offer a release once every platform has a valid package.
            if (mirror)
            {
                if (!versioned.All(candidates.ContainsKey)) throw new InvalidDataException("镜像版本安装包不完整");
                completeMirror = true;
                if (version <= current || (best is not null && version <= best.Version)) continue;
                best = candidates[VersionedName(assetName,version)];
            }
            else if (versioned.All(candidates.ContainsKey)) best = candidates[VersionedName(assetName,version)];
            else if (Names.All(candidates.ContainsKey)) best = candidates[assetName];
        }
        if (mirror && !completeMirror) throw new InvalidDataException("镜像版本安装包不完整");
        return best;
    }
}

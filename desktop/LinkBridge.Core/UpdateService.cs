using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace LinkBridge.Core;

public sealed record UpdateInfo(Version Version, Uri Download, string Sha256, long Size);
public static class UpdateService
{
    public const string CurrentVersion = "0.4.4";
    private const string Repo = "https://github.com/zhuhengdainzi/linkbridge-mobile-transfer";
    private const string Api = "https://api.github.com/repos/zhuhengdainzi/linkbridge-mobile-transfer/releases?per_page=20";
    private static readonly string[] Names = ["LinkBridge-Windows-x64.exe", "LinkBridge-Android-arm64.apk", "LinkBridge-iOS-unsigned.ipa"];

    public static string VersionedName(string name, Version version)
    {
        if (name == Names[2]) return $"LinkBridge-iOS-v{version}-unsigned.ipa";
        return Path.GetFileNameWithoutExtension(name) + "-v" + version + Path.GetExtension(name);
    }

    public static async Task<UpdateInfo?> CheckAsync(CancellationToken ct)
    {
        using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(12) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("LinkBridge/" + CurrentVersion);
        client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        string json;
        try { json = await client.GetStringAsync("https://raw.githubusercontent.com/zhuhengdainzi/linkbridge-mobile-transfer/main/update.json", ct); }
        catch when (!ct.IsCancellationRequested) { json = await client.GetStringAsync(Api, ct); }
        return Select(json, Version.Parse(CurrentVersion), Names[0]);
    }

    public static UpdateInfo? Select(string json, Version current, string assetName)
    {
        if (!Names.Contains(assetName)) return null;
        using var document = JsonDocument.Parse(json);
        if (document.RootElement.ValueKind != JsonValueKind.Array) throw new InvalidDataException("Invalid release feed");
        UpdateInfo? best = null;
        foreach (var release in document.RootElement.EnumerateArray())
        {
            if (release.ValueKind != JsonValueKind.Object || !release.TryGetProperty("draft", out var draft) || draft.ValueKind != JsonValueKind.False ||
                !release.TryGetProperty("tag_name", out var tagValue) || tagValue.ValueKind != JsonValueKind.String ||
                !release.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Array) continue;
            string tag = tagValue.GetString()!;
            var match = Regex.Match(tag, @"^v(\d{1,5}\.\d{1,5}\.\d{1,5})(?:-preview)?$");
            if (!match.Success || !Version.TryParse(match.Groups[1].Value, out var version) || version <= current ||
                (best is not null && version <= best.Version)) continue;
            var candidates = new Dictionary<string, UpdateInfo>();
            var versioned = Names.Select(n => VersionedName(n,version)).ToArray();
            foreach (var asset in assets.EnumerateArray())
            {
                if (asset.ValueKind != JsonValueKind.Object || !asset.TryGetProperty("name", out var n) || n.ValueKind != JsonValueKind.String ||
                    !asset.TryGetProperty("browser_download_url", out var u) || u.ValueKind != JsonValueKind.String ||
                    !asset.TryGetProperty("digest", out var d) || d.ValueKind != JsonValueKind.String ||
                    !asset.TryGetProperty("size", out var z) || z.ValueKind != JsonValueKind.Number || !z.TryGetInt64(out var size) || size <= 0) continue;
                string name = n.GetString()!, url = u.GetString()!, digest = d.GetString()!;
                if ((!Names.Contains(name) && !versioned.Contains(name)) || url != $"{Repo}/releases/download/{tag}/{name}" ||
                    !Regex.IsMatch(digest, "^sha256:[0-9a-fA-F]{64}$")) continue;
                candidates[name] = new UpdateInfo(version, new Uri(url), digest[7..], size);
            }
            // Only offer a release once all three original packages are published.
            if (versioned.All(candidates.ContainsKey)) best = candidates[VersionedName(assetName,version)];
            else if (Names.All(candidates.ContainsKey)) best = candidates[assetName];
        }
        return best;
    }
}

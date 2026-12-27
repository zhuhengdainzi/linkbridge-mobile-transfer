using System.IO;
using System.Security.Cryptography;
using LinkBridge.Core;

namespace LinkBridge.Windows;

internal static class DesktopShortcutSmoke
{
    internal static async Task VerifyAsync(string root)
    {
        string desktop = Path.Combine(root, "桌面 test");
        string updates = Path.Combine(root, "更新 Updates");
        Directory.CreateDirectory(desktop);
        Directory.CreateDirectory(updates);
        var v1 = new Version(0, 4, 4);
        var v2 = new Version(0, 4, 5);
        string oldFolder = Path.Combine(root, "旧版本 App");
        Directory.CreateDirectory(oldFolder);
        var old = Path.Combine(oldFolder, "LinkBridge-Windows-x64-v0.4.4.exe");
        await File.WriteAllBytesAsync(old, new byte[] { 1, 2, 3 });
        string shortcut = Path.Combine(desktop, DesktopShortcutService.Name);
        DesktopShortcutService.PointTo(desktop, old, v1);
        RequireTarget(old);
        // Failed verification cannot call PointTo, and the old link stays in place.
        byte[] payload = [4, 5, 6];
        string digest = Convert.ToHexString(SHA256.HashData(payload));
        string newerName = "LinkBridge-Windows-x64-v0.4.5.exe";
        bool rejected = false;
        try
        {
            using var bad = new MemoryStream(payload);
            await UpdateDownloadService.WriteVerifiedAsync(bad, updates, newerName, payload.Length,
                new string('0', 64), null, CancellationToken.None);
        }
        catch (InvalidDataException) { rejected = true; }
        if (!rejected) throw new InvalidDataException("Corrupt download accepted");
        RequireTarget(old);
        using var good = new MemoryStream(payload);
        string verified = await UpdateDownloadService.WriteVerifiedAsync(good, updates, newerName,
            payload.Length, digest, null, CancellationToken.None);
        DesktopShortcutService.PointTo(desktop, verified, v2);
        RequireTarget(verified);
        // Old EXE subsequently starts: it must not change the newer shortcut.
        DesktopShortcutService.PointTo(desktop, old, v1);
        RequireTarget(verified);
        bool missingRejected = false;
        try { DesktopShortcutService.PointTo(desktop, Path.Combine(root, "missing.exe"), new Version(9, 0, 0)); }
        catch (FileNotFoundException) { missingRejected = true; }
        if (!missingRejected) throw new InvalidDataException("Missing executable accepted");
        RequireTarget(verified);
        if (Directory.GetFiles(desktop, "*.lnk").Length != 1)
            throw new InvalidDataException("Created duplicate shortcuts");
        // A moved/deleted target can be repaired by a working executable.
        File.Delete(verified);
        DesktopShortcutService.PointTo(desktop, old, v1);
        RequireTarget(old);
        // An unrelated or damaged same-name link must not be overwritten.
        File.Delete(shortcut);
        var unrelated = new byte[] { 1, 3, 5, 7 };
        await File.WriteAllBytesAsync(shortcut, unrelated);
        bool collisionRejected = false;
        try { DesktopShortcutService.PointTo(desktop, old, v1); }
        catch { collisionRejected = true; }
        if (!collisionRejected || !File.ReadAllBytes(shortcut).SequenceEqual(unrelated))
            throw new InvalidDataException("Unrelated shortcut was overwritten");

        void RequireTarget(string expected)
        {
            var link = DesktopShortcutService.Read(shortcut);
            if (!string.Equals(link.TargetPath, expected, StringComparison.OrdinalIgnoreCase) || link.Arguments.Length != 0)
                throw new InvalidDataException("Shortcut target incorrect: " + link.TargetPath);
        }
    }
}

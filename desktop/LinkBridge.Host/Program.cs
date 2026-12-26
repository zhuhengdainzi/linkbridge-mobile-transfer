using LinkBridge.Core;
Console.InputEncoding = System.Text.Encoding.UTF8;
Console.OutputEncoding = System.Text.Encoding.UTF8;
if (args.Length == 2 && args[0] == "--test-updates")
{
    var json = File.ReadAllText(args[1]);
    var update = UpdateService.Select(json, new Version(0, 3, 0), "LinkBridge-Windows-x64.exe");
    if (update is null || update.Version != new Version(0, 3, 10) ||
        !update.Download.AbsoluteUri.EndsWith("/v0.3.10-preview/LinkBridge-Windows-x64.exe") ||
        UpdateService.Select(json, new Version(0, 3, 10), "LinkBridge-Windows-x64.exe") != null ||
        UpdateService.Select(json, new Version(0, 3, 0), "unknown.exe") != null)
        throw new Exception("Update version, platform or trust test failed");
    Console.WriteLine("PASS: correct upgrade, incomplete/draft/untrusted releases rejected, no downgrade.");
    return;
}
string path = args.Length > 0 ? args[0] : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LinkBridge");
int port = args.Length > 1 ? int.Parse(args[1]) : 17443;
await using var service = new LinkService(path, port);
await service.StartAsync();
Console.WriteLine(service.Pairing("127.0.0.1"));
foreach (var ip in LinkService.LocalAddresses()) Console.WriteLine(service.Pairing(ip));
Console.WriteLine("Type a message or /file PATH; type /quit to stop.");
while (Console.ReadLine() is { } line && line != "/quit")
{
    if (line.StartsWith("/file ", StringComparison.Ordinal))
    {
        var file = line[6..];
        await using var input = File.OpenRead(file);
        await service.Store.AddFileAsync(Path.GetFileName(file), input, "pc", input.Length, null, CancellationToken.None);
    }
    else if (!string.IsNullOrWhiteSpace(line)) service.Store.AddText(line, "pc");
}

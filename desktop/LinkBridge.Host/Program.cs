using LinkBridge.Core;
Console.InputEncoding = System.Text.Encoding.UTF8;
Console.OutputEncoding = System.Text.Encoding.UTF8;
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

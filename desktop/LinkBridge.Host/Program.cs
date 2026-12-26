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
if (args.Length == 1 && args[0] == "--test-addresses")
{
    foreach (string valid in new[] {"192.168.1.2", "10.2.3.4", "172.16.8.9", "100.74.1.1"})
        if (!LinkService.IsPrivateOrMesh(valid)) throw new Exception("Valid route rejected");
    foreach (string invalid in new[] {"198.18.0.1", "198.19.0.1", "169.254.1.2", "8.8.8.8", "127.0.0.1", "100.128.1.1"})
        if (LinkService.IsPrivateOrMesh(invalid)) throw new Exception("Inappropriate route accepted");
    Console.WriteLine("PASS: private/mesh IP filter excludes proxy test ranges and public IP.");
    return;
}
if (args.Length == 1 && args[0] == "--test-update-download")
{
    var temp = Path.Combine(Path.GetTempPath(), "linkbridge-test-" + Guid.NewGuid().ToString("N"));
    var bytes = System.Text.Encoding.UTF8.GetBytes("fake package test");
    var digest = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes));
    const string name = "LinkBridge-Windows-x64.exe";
    try
    {
        var file = await UpdateDownloadService.WriteVerifiedAsync(new MemoryStream(bytes), temp, name, bytes.Length, digest, null, CancellationToken.None);
        if (!File.ReadAllBytes(file).SequenceEqual(bytes)) throw new Exception("Verified package mismatch");
        foreach (var invalid in new[] { (bytes, bytes.Length, new string('0', 64)), (bytes[..^1], bytes.Length, digest), (bytes, bytes.Length - 1, digest) })
        {
            try {
                await UpdateDownloadService.WriteVerifiedAsync(new MemoryStream(invalid.Item1), temp, name, invalid.Item2, invalid.Item3, null, CancellationToken.None);
                throw new Exception("Invalid package was accepted");
            } catch (InvalidDataException) { }
            if (!File.ReadAllBytes(file).SequenceEqual(bytes) || Directory.EnumerateFiles(temp, "*.part").Any())
                throw new Exception("Partial update changed verified package");
        }
        if (UpdateDownloadService.IsTrustedDownloadUri(new Uri("http://github.com/test")) ||
            UpdateDownloadService.IsTrustedDownloadUri(new Uri("https://github.com.example.org/test")) ||
            !UpdateDownloadService.IsTrustedDownloadUri(new Uri("https://release-assets.githubusercontent.com/test")))
            throw new Exception("Redirect trust test failed");
        Console.WriteLine("PASS: verified package bytes; partial/oversize/SHA reject; preserve good file; redirect validation.");
    }
    finally { if (Directory.Exists(temp)) Directory.Delete(temp, true); }
    return;
}
if (args.Length==1 && args[0]=="--test-transfer-progress")
{
    var dir=Path.Combine(Path.GetTempPath(),"lb-progress-"+Guid.NewGuid().ToString("N"));
    try
    {
        var store=new TransferStore(dir);
        var observed=new List<(TransferItem Item,TransferProgress? Progress,bool Pending)>();
        store.Changed+=()=>observed.AddRange(store.DisplayList());
        byte[] bytes = new byte[256*1024];
        var item=await store.AddFileAsync("a.bin",new MemoryStream(bytes),"phone",bytes.Length,null,CancellationToken.None);
        if (!observed.Any(x=>x.Pending&&x.Progress is {Active:true,Transferred:>0}) ||
            store.DisplayList().Single().Progress is not {Label:"已接收",Active:false} ||
            store.DisplayList().Any(x=>x.Pending))
            throw new Exception("Progress and final receipt transitions failed");
        try {await store.AddFileAsync("bad.bin",new MemoryStream(bytes),"phone",bytes.Length,new string('0',64),CancellationToken.None);throw new Exception("Bad hash was accepted");}
        catch(ArgumentException){}
        if (store.DisplayList().Any(x=>x.Pending)||store.List().Length!=1)throw new Exception("Failed transfer leaked pending file");
        int steps=0;bool done=false;
        await using var stream=new ProgressReadStream(new MemoryStream(bytes),_=>steps++,success=>done=success);
        await stream.CopyToAsync(Stream.Null);stream.Complete(true);
        if(steps<2||!done)throw new Exception("Download progress missing");
        Console.WriteLine("PASS: per-card pending upload progress, verified commit, failed cleanup, HTTP stream progress.");
    }
    finally{Directory.Delete(dir,true);}
    return;
}
string path = args.Length > 0 ? args[0] : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LinkBridge");
int port = args.Length > 1 ? int.Parse(args[1]) : 17443;
await using var service = new LinkService(path, port);
await service.StartAsync();
if (args.Length > 2 && Uri.TryCreate(args[2], UriKind.Absolute, out var relayEndpoint))
{
    var enrollmentCode = Environment.GetEnvironmentVariable("LINKBRIDGE_TEST_ENROLLMENT");
    if (!string.IsNullOrEmpty(enrollmentCode)) await service.ActivateRelayAsync(relayEndpoint, enrollmentCode, CancellationToken.None);
    else service.EnableRelay(relayEndpoint);
}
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

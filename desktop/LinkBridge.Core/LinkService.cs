using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace LinkBridge.Core;
public sealed class LinkService : IAsyncDisposable
{
    private WebApplication? app;
    private readonly RecordEventService events = new();
    private readonly X509Certificate2 certificate;
    private readonly string token;
    private RelayHostService? relay, customRelay;
    private readonly string customRelayMarker;
    private readonly string offlineRoot;
    private OfflineMailboxService? offlineMailbox;
    public bool OfflineEnabled=>offlineMailbox is not null;
    public CloudMailboxAvailability OfflineAvailabilityFor(string id)
    {
        var mailbox=offlineMailbox;
        if(mailbox is null||id==PhoneDirectory.LegacyId)return CloudMailboxAvailability.Disabled;
        if(Phones.Mailbox(id) is null)return CloudMailboxAvailability.NeedsFirstConnection;
        return mailbox.AvailabilityFor(id);
    }
    public string OfflineStatus=>offlineMailbox is null?"离线暂存未启用（升级后需重新激活自建服务器）":
        offlineMailbox.HasServerContact?"云端离线暂存已启用":"云端离线暂存已启用 · 等待服务器或手机首次连接";
    public Uri? CustomRelayEndpoint { get; private set; }
    public bool CustomRelayOnline => customRelay?.Online == true;
    public bool FreeRelayOnline => relay?.Online == true;
    private readonly string relayMarker;
    public bool RelayActivated
    {
        get
        {
            try { return File.Exists(relayMarker) && File.ReadAllText(relayMarker) == RelayHostService.Room(token, Fingerprint); }
            catch (IOException) { return false; }
        }
    }
    public bool RelayOnline => FreeRelayOnline || CustomRelayOnline;
    public bool RelayConfigured => relay is not null;
    public int Port { get; }
    public string Fingerprint => Convert.ToHexString(SHA256.HashData(certificate.RawData)).ToLowerInvariant();
    public TransferStore Store { get; }
    public PhoneDirectory Phones { get; }
    public GroupDirectory Groups { get; }
    private static string? GroupSender(HttpContext c)=>c.Items.ContainsKey("group")?(string?)c.Items["phone-id"]:null;
    private static bool IsGroup(HttpContext c)=>c.Items.ContainsKey("group");
    private TransferItem ForPhone(TransferItem item,HttpContext ctx)=>!IsGroup(ctx)?item:item with {Direction=item.SenderId==(string?)ctx.Items["phone-id"]?"phone":"pc",SenderName=item.SenderName??"电脑"};
    private static TransferStore PeerStore(HttpContext ctx) => (TransferStore)ctx.Items["phone-store"]!;
    public LinkService(string directory, int port = 17443)
    {
        Port = port; Directory.CreateDirectory(directory);
        relayMarker = Path.Combine(directory, "relay-activated-v1");
        customRelayMarker=Path.Combine(directory,"custom-relay-v1.json");
        offlineRoot=Path.Combine(directory,"OfflineMailbox");
        string tokenFile = Path.Combine(directory, "pairing.key");
        if (!File.Exists(tokenFile)) File.WriteAllText(tokenFile, Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant());
        token = File.ReadAllText(tokenFile).Trim();
        if (token.Length != 64 || !token.All(Uri.IsHexDigit)) throw new InvalidDataException("Invalid pairing key");
        string certPath = Path.Combine(directory, "identity.pfx");
        if (!File.Exists(certPath))
        {
            using var rsa = RSA.Create(2048);
            var req = new CertificateRequest("CN=LinkBridge", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            req.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
            req.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
            var usages = new OidCollection { new Oid("1.3.6.1.5.5.7.3.1") };
            req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(usages, false));
            using var c = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddYears(5));
            File.WriteAllBytes(certPath, c.Export(X509ContentType.Pfx, token));
        }
        // Schannel requires a named private key on Windows. Do not trust the certificate globally.
        var flags = OperatingSystem.IsWindows()
            ? X509KeyStorageFlags.UserKeySet
            : X509KeyStorageFlags.EphemeralKeySet;
        certificate = X509CertificateLoader.LoadPkcs12FromFile(certPath, token, flags);
        Store = new TransferStore(Path.Combine(directory, "Transfers"));
        Phones = new PhoneDirectory(Path.Combine(directory,"Phones"), Store,pairingSecret:token);
        Groups = new GroupDirectory(Path.Combine(directory,"Groups"), Phones);
    }
    public string Pairing(string host)
    {
        var all = LocalAddresses();
        var alternatives = all.Where(x => x != host && IsPrivateOrMesh(x))
            .OrderByDescending(IsMesh).Take(7);
        var alt = Uri.EscapeDataString(string.Join(",", alternatives));
        return $"linkbridge://{host}:{Port}?pin={Fingerprint}&key={token}&alt={alt}";
    }
    public static bool IsMesh(string host)
    {
        if (!IPAddress.TryParse(host, out var ip)) return false;
        var b = ip.GetAddressBytes();
        return b.Length == 4 && b[0] == 100 && b[1] >= 64 && b[1] <= 127;
    }
    public static bool IsPrivateOrMesh(string host)
    {
        if (!IPAddress.TryParse(host, out var ip)) return false;
        var b = ip.GetAddressBytes();
        return b.Length == 4 && (IsMesh(host) || b[0] == 10 ||
            (b[0] == 172 && b[1] >= 16 && b[1] <= 31) ||
            (b[0] == 192 && b[1] == 168));
    }
    public async Task StartAsync(CancellationToken ct = default)
    {
        if (app is not null) throw new InvalidOperationException("Already started");
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(k =>
        {
            k.Limits.MaxRequestBodySize = TransferStore.MaxFileBytes;
            k.ListenAnyIP(Port, listen => { listen.Protocols = HttpProtocols.Http1; listen.UseHttps(certificate); });
        });
        var server = builder.Build();
        server.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(15), KeepAliveTimeout = TimeSpan.FromSeconds(15) });
        server.Use(async (context, next) =>
        {
            var actual = context.Request.Headers.Authorization.ToString();
            byte[] a = Encoding.UTF8.GetBytes(actual), b = Encoding.UTF8.GetBytes("Bearer " + token);
            if (!CryptographicOperations.FixedTimeEquals(a, b)) { context.Response.StatusCode = 401; return; }
            IDisposable lease;
            try {
                var credential = context.Request.Headers.ContainsKey("X-LinkBridge-Phone") ? context.Request.Headers["X-LinkBridge-Phone"].ToString() : null;
                lease=Phones.Begin(credential,context.Request.Headers["X-LinkBridge-Platform"].ToString(),context.Request.Path=="/api/health",out var store,eventChannel:context.Request.Path=="/api/events");
                context.Items["phone-store"]=store;
                var id=credential is null?PhoneDirectory.LegacyId:PhoneDirectory.DeviceId(credential);
                context.Items["phone-id"]=id;
                var groupId=context.Request.Headers["X-LinkBridge-Group"].ToString();
                if(groupId.Length>0){
                    var group=Groups.Authorized(groupId,id);
                    if(group==null||context.Request.Path=="/api/events"||context.Request.Path=="/api/groups"||context.Request.Path=="/api/health"){lease.Dispose();context.Response.StatusCode=403;return;}
                    context.Items["group"]=group;context.Items["phone-store"]=group.Store;
                }
            } catch(ArgumentException){context.Response.StatusCode=400;return;}
              catch(InvalidOperationException){context.Response.StatusCode=429;return;}
            using(lease) await next();
        });
        server.MapGet("/api/health", () => Results.Ok(new { version = 3, mediaPreviews = true, recordDeletion = true, multiPhone = true, recordEvents = true, groupChats = true, clientItemId=true, offlineMailbox=OfflineEnabled, device = Environment.MachineName, addresses = LocalAddresses().Where(IsPrivateOrMesh).OrderByDescending(IsMesh).Take(8).ToArray() }));
        server.MapGet("/api/events", async (HttpContext ctx) =>
        {
            if (!ctx.Request.Headers.ContainsKey("X-LinkBridge-Phone")) { ctx.Response.StatusCode = 400; return; }
            await events.HandleAsync(ctx, PeerStore(ctx));
        });
        server.MapGet("/api/groups", (HttpContext ctx) => Results.Ok(Groups.ForPhone((string)ctx.Items["phone-id"]!).Select(g=>new {g.Id,g.Name,memberCount=g.Members.Length+1})));
        server.MapGet("/api/items", (HttpContext ctx) => Results.Ok(PeerStore(ctx).List().Select(i=>ForPhone(i,ctx))));
        server.MapDelete("/api/items/{id}", IResult (string id, HttpContext ctx) =>
        {
            if(IsGroup(ctx) && PeerStore(ctx).Find(id)?.SenderId!=(string?)ctx.Items["phone-id"])return Results.StatusCode(403);
            try { return Results.Ok(new { deleted = PeerStore(ctx).DeleteRecord(id) }); }
            catch (ArgumentException e) { return Results.BadRequest(e.Message); }
            catch (InvalidOperationException e) { return Results.Conflict(e.Message); }
        });
        server.MapDelete("/api/items", IResult (HttpContext ctx) =>
        {
            if(IsGroup(ctx))return Results.StatusCode(403);
            try { return Results.Ok(new { deleted = PeerStore(ctx).ClearRecords() }); }
            catch (InvalidOperationException e) { return Results.Conflict(e.Message); }
        });
        server.MapPost("/api/text", async (HttpContext context) =>
        {
            try
            {
                if (context.Request.ContentLength is null or > 262144) return Results.BadRequest("Invalid text body size");
                using var reader = new StreamReader(context.Request.Body, Encoding.UTF8);
                var sender=GroupSender(context);
                var text=await reader.ReadToEndAsync(context.RequestAborted);
                if(!IsGroup(context)&&context.Request.Headers.TryGetValue("X-LinkBridge-ItemId",out var directId)){
                    var item=new TransferItem(directId.ToString(),"text","phone",text,"",0,"",DateTimeOffset.UtcNow);
                    return Results.Ok(await PeerStore(context).ImportIncomingAsync(item,null,context.RequestAborted));
                }
                return Results.Ok(ForPhone(PeerStore(context).AddText(text, "phone",sender,sender==null?null:Phones.Name(sender)),context));
            } catch (ArgumentException e) { return Results.BadRequest(e.Message); }
              catch (InvalidDataException e) { return Results.Conflict(e.Message); }
        });
        server.MapPost("/api/files", async (HttpContext context) =>
        {
            try
            {
                var size = context.Request.ContentLength;
                var hash = context.Request.Headers["X-File-Sha256"].ToString();
                if (!size.HasValue || size.Value > TransferStore.MaxFileBytes || hash.Length != 64 || !hash.All(Uri.IsHexDigit))
                    return Results.BadRequest("Missing or invalid length/hash");
                if(!IsGroup(context)&&context.Request.Headers.TryGetValue("X-LinkBridge-ItemId",out var directId)){
                    var stable=new TransferItem(directId.ToString(),"file","phone","",context.Request.Query["name"].ToString(),size.Value,hash.ToLowerInvariant(),DateTimeOffset.UtcNow);
                    return Results.Ok(await PeerStore(context).ImportIncomingAsync(stable,context.Request.Body,context.RequestAborted));
                }
                var item = await PeerStore(context).AddFileAsync(context.Request.Query["name"].ToString(), context.Request.Body,
                    "phone", size, hash, context.RequestAborted,GroupSender(context),GroupSender(context) is { } sender?Phones.Name(sender):null);
                return Results.Ok(ForPhone(item,context));
            } catch (ArgumentException e) { return Results.BadRequest(e.Message); }
              catch (InvalidDataException e) { return Results.Conflict(e.Message); }
        });
        server.MapPost("/api/items/{id}/preview", async (string id, HttpContext ctx) =>
        {
            try
            {
                if(IsGroup(ctx) && PeerStore(ctx).Find(id)?.SenderId!=(string?)ctx.Items["phone-id"])return Results.StatusCode(403);
                var length = ctx.Request.ContentLength;
                if (!length.HasValue || length < 8 || length > TransferStore.MaxPreviewBytes)
                    return Results.BadRequest("Invalid thumbnail size");
                int? duration = int.TryParse(ctx.Request.Query["duration"], out int value) ? value : null;
                using var data = new MemoryStream();
                await ctx.Request.Body.CopyToAsync(data, ctx.RequestAborted);
                if (data.Length != length) return Results.BadRequest("Incomplete thumbnail");
                return Results.Ok(PeerStore(ctx).SetPreview(id, data.ToArray(), duration));
            }
            catch (ArgumentException e) { return Results.BadRequest(e.Message); }
        });
        server.MapGet("/api/items/{id}/preview", (string id, HttpContext ctx) =>
        {
            var store=PeerStore(ctx);
            var item = store.Find(id);
            if (item is null || item.PreviewSha256 is null || !File.Exists(store.PreviewPath(item)))
                return Results.NotFound();
            return Results.File(store.PreviewPath(item), "application/octet-stream", enableRangeProcessing: false);
        });
        server.MapPost("/api/items/{id}/received", (string id, HttpContext ctx) =>
        {
            var store=PeerStore(ctx);
            var item = store.Find(id);
            if(item is null||(!IsGroup(ctx)&&item.Direction!="pc")||item.Kind is not ("file" or "text")||
                (item.Kind=="file"&&!string.Equals(item.Sha256,ctx.Request.Headers["X-File-Sha256"].ToString(),StringComparison.OrdinalIgnoreCase))||
                (item.Kind=="text"&&IsGroup(ctx)))
                return Results.BadRequest("Invalid receipt");
            if(ctx.Items["group"] is GroupDirectory.Group group)Groups.ReportDownload(group.Id,item,(string)ctx.Items["phone-id"]!,item.Size,false,true);
            else {
                store.RecordDirectReceipt(id);
                var total=item.Kind=="text"?1:item.Size;
                store.Report(id,"对方已接收",total,total,false);
            }
            return Results.Ok(new { received = true });
        });
        server.MapGet("/api/files/{id}", async (string id, HttpContext ctx) =>
        {
            var store=PeerStore(ctx);
            var item = store.Find(id);
            if (item is null || item.Kind != "file" || !File.Exists(store.FilePath(item))) {ctx.Response.StatusCode=404;return;}
            var group=ctx.Items["group"] as GroupDirectory.Group;
            var member=(string)ctx.Items["phone-id"]!;
            var track = (group!=null?item.SenderId!=member:item.Direction=="pc") && !ctx.Request.Headers.ContainsKey("Range");
            if (!track)
            {
                await Results.File(store.FilePath(item), "application/octet-stream", item.Name, enableRangeProcessing: true).ExecuteAsync(ctx);
                return;
            }
            void Report(string label,long bytes,bool active,bool failed=false){
                if(group!=null)Groups.ReportDownload(group.Id,item,member,bytes,active);
                else store.Report(id,label,bytes,item.Size,active,failed);
            }
            Report("发送中",0,true);
            await using var file = new FileStream(store.FilePath(item),FileMode.Open,FileAccess.Read,FileShare.Read,65536,true);
            await using var stream = new ProgressReadStream(file,
                count => Report("发送中",count,true),
                ok => Report(ok ? "已传出 · 等待校验确认" : "连接中断 · 等待重试",ok ? item.Size : 0,false,!ok));
            try
            {
                await Results.File(stream,"application/octet-stream",item.Name,enableRangeProcessing:true).ExecuteAsync(ctx);
                stream.Complete(!ctx.RequestAborted.IsCancellationRequested);
            }
            catch { stream.Complete(false); throw; }
        });
        try
        {
            await server.StartAsync(ct);
            // Exercise the exact TLS listener before advertising a pairing code.
            using var handler = new HttpClientHandler { UseProxy = false,
                ServerCertificateCustomValidationCallback = (_, cert, _, _) =>
                    cert is not null && CryptographicOperations.FixedTimeEquals(
                        SHA256.HashData(cert.RawData), SHA256.HashData(certificate.RawData)) };
            using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(8) };
            client.DefaultRequestHeaders.Authorization = new("Bearer", token);
            using var response = await client.GetAsync($"https://127.0.0.1:{Port}/api/health", ct);
            response.EnsureSuccessStatusCode();
            app = server;
        }
        catch { await server.DisposeAsync(); throw; }
    }
    public async Task ActivateRelayAsync(Uri endpoint, string code, CancellationToken ct)
    {
        if (app is null) throw new InvalidOperationException("传输服务未启动");
        await RelayHostService.ActivateAsync(endpoint, RelayHostService.Room(token, Fingerprint), code, ct);
        await File.WriteAllTextAsync(relayMarker, RelayHostService.Room(token, Fingerprint), ct);
        if (relay is null) EnableRelay(endpoint);
    }
    public void EnableRelay(Uri endpoint)
    {
        if (app is null || relay is not null) throw new InvalidOperationException("HTTPS listener must be started first, once");
        relay = new RelayHostService(endpoint, RelayHostService.Room(token, Fingerprint), Port);
    }
    public static Uri ParseCustomRelay(string value)
    {
        if (!Uri.TryCreate(value.Trim(), UriKind.Absolute, out var endpoint) || endpoint.Scheme!="wss" ||
            !string.IsNullOrEmpty(endpoint.UserInfo) || !string.IsNullOrEmpty(endpoint.Query) ||
            !string.IsNullOrEmpty(endpoint.Fragment) || endpoint.AbsolutePath is not ("/" or "/linkbridge" or "/linkbridge/") || endpoint.Host.Length==0)
            throw new ArgumentException("请输入 wss://服务器域名 或 wss://服务器域名:端口");
        return endpoint;
    }
    private sealed record CustomRelayConfig(string Endpoint,string Room,DateTimeOffset? OfflineSince=null);
    private string OfflineGeneration(Uri endpoint)
    {
        string normalized=endpoint.GetLeftPart(UriPartial.Authority)+endpoint.AbsolutePath.TrimEnd('/');
        return Path.Combine(offlineRoot,Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalized))).ToLowerInvariant());
    }
    private string HostAuthorization(Uri endpoint,bool create)
    {
        string path=Path.Combine(OfflineGeneration(endpoint),"host.key");
        if(create&&!File.Exists(path)){
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using var file=new FileStream(path,FileMode.CreateNew,FileAccess.Write,FileShare.None);
            file.Write(Encoding.ASCII.GetBytes(Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant()));
            file.Flush(true);
        }
        var key=File.ReadAllText(path).Trim();
        if(!OfflineMailboxClient.IsHex(key,64))throw new InvalidDataException("Invalid saved offline host key");
        return key;
    }
    private OfflineMailboxService StartOffline(Uri endpoint,string room,DateTimeOffset enabledSince)=>
        new(Phones,new OfflineMailboxClient(endpoint,room,HostAuthorization(endpoint,false)),enabledSince,Path.Combine(OfflineGeneration(endpoint),"receipts"));
    public void RestoreCustomRelay()
    {
        if(app is null||customRelay is not null||!File.Exists(customRelayMarker))return;
        var config=System.Text.Json.JsonSerializer.Deserialize<CustomRelayConfig>(File.ReadAllText(customRelayMarker));
        if(config is null||config.Room!=RelayHostService.Room(token,Fingerprint))return;
        var endpoint=ParseCustomRelay(config.Endpoint);
        customRelay=new RelayHostService(endpoint,config.Room,Port);
        CustomRelayEndpoint=endpoint;
        if(config.OfflineSince is DateTimeOffset since){
            try{offlineMailbox=StartOffline(endpoint,config.Room,since);}catch(IOException){}catch(InvalidDataException){}
        }
    }
    public async Task ActivateCustomRelayAsync(Uri endpoint,string code,CancellationToken ct)
    {
        if(app is null)throw new InvalidOperationException("传输服务未启动");
        endpoint=ParseCustomRelay(endpoint.AbsoluteUri);
        var room=RelayHostService.Room(token,Fingerprint);
        await RelayHostService.ActivateAsync(endpoint,room,code,ct);
        DateTimeOffset? offlineSince=null;
        try{
            using var mailbox=new OfflineMailboxClient(endpoint,room,HostAuthorization(endpoint,true));
            await mailbox.RegisterHostAsync(code,ct);
            // Same generation reactivation preserves durable outbox; new endpoint
            // starts now, never silently uploading old histories.
            if(File.Exists(customRelayMarker)){
                var old=System.Text.Json.JsonSerializer.Deserialize<CustomRelayConfig>(File.ReadAllText(customRelayMarker));
                if(old is not null&&old.Room==room&&OfflineGeneration(ParseCustomRelay(old.Endpoint))==OfflineGeneration(endpoint))
                    offlineSince=old.OfflineSince;
            }
            offlineSince??=DateTimeOffset.UtcNow;
        }catch(HttpRequestException e) when(e.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed){/* Old custom relay remains usable without mailbox. */}
        var config=System.Text.Json.JsonSerializer.Serialize(new CustomRelayConfig(endpoint.AbsoluteUri,room,offlineSince));
        var temp=customRelayMarker+".tmp";
        try{await File.WriteAllTextAsync(temp,config,ct);File.Move(temp,customRelayMarker,true);}
        finally{if(File.Exists(temp))File.Delete(temp);}
        var previous=customRelay;
        if(offlineMailbox is not null){await offlineMailbox.DisposeAsync();offlineMailbox=null;}
        if(offlineSince is DateTimeOffset since)offlineMailbox=StartOffline(endpoint,room,since);
        customRelay=new RelayHostService(endpoint,room,Port);
        CustomRelayEndpoint=endpoint;
        if(previous is not null)await previous.DisposeAsync();
    }
    public async Task DisableCustomRelayAsync()
    {
        if(File.Exists(customRelayMarker))File.Delete(customRelayMarker);
        if(offlineMailbox is not null){await offlineMailbox.DisposeAsync();offlineMailbox=null;}
        var previous=customRelay;customRelay=null;CustomRelayEndpoint=null;
        if(previous is not null)await previous.DisposeAsync();
    }
    public async ValueTask DisposeAsync()
    {
        if(offlineMailbox is not null){await offlineMailbox.DisposeAsync();offlineMailbox=null;}
        if(customRelay is not null){await customRelay.DisposeAsync();customRelay=null;}
        if (relay is not null) { await relay.DisposeAsync(); relay = null; }
        if (app is not null) { await app.StopAsync(); await app.DisposeAsync(); app = null; }
        certificate.Dispose();
    }
    public static string[] LocalAddresses()
    {
        try
        {
            return System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.OperationalStatus == System.Net.NetworkInformation.OperationalStatus.Up)
                .SelectMany(n => n.GetIPProperties().UnicastAddresses.Select(a => new { Net = n, IP = a.Address }))
                .Where(a => a.IP.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork && !IPAddress.IsLoopback(a.IP))
                // Exclude proxy test-range addresses (e.g. 198.18.0.1), link-local
                // addresses and public addresses. Prefer private LAN with a gateway,
                // then the known mesh range, then other private adapters.
                .Where(a => IsPrivateOrMesh(a.IP.ToString()))
                .OrderBy(a => IsMesh(a.IP.ToString()) ? 1 :
                    a.Net.GetIPProperties().GatewayAddresses.Any(g =>
                    g.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork &&
                    !IPAddress.Any.Equals(g.Address)) ? 0 : 2)
                .ThenBy(a => a.IP.ToString())
                .Select(a => a.IP.ToString()).Distinct().ToArray();
        }
        catch (System.Net.NetworkInformation.NetworkInformationException) { return []; }
    }
}

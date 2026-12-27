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
    private readonly X509Certificate2 certificate;
    private readonly string token;
    private RelayHostService? relay;
    private readonly string relayMarker;
    public bool RelayActivated
    {
        get
        {
            try { return File.Exists(relayMarker) && File.ReadAllText(relayMarker) == RelayHostService.Room(token, Fingerprint); }
            catch (IOException) { return false; }
        }
    }
    public bool RelayOnline => relay?.Online == true;
    public bool RelayConfigured => relay is not null;
    public int Port { get; }
    public string Fingerprint => Convert.ToHexString(SHA256.HashData(certificate.RawData)).ToLowerInvariant();
    public TransferStore Store { get; }
    public PhoneDirectory Phones { get; }
    private static TransferStore PeerStore(HttpContext ctx) => (TransferStore)ctx.Items["phone-store"]!;
    public LinkService(string directory, int port = 17443)
    {
        Port = port; Directory.CreateDirectory(directory);
        relayMarker = Path.Combine(directory, "relay-activated-v1");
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
        Phones = new PhoneDirectory(Path.Combine(directory,"Phones"), Store);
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
        server.Use(async (context, next) =>
        {
            var actual = context.Request.Headers.Authorization.ToString();
            byte[] a = Encoding.UTF8.GetBytes(actual), b = Encoding.UTF8.GetBytes("Bearer " + token);
            if (!CryptographicOperations.FixedTimeEquals(a, b)) { context.Response.StatusCode = 401; return; }
            IDisposable lease;
            try {
                var credential = context.Request.Headers.ContainsKey("X-LinkBridge-Phone") ? context.Request.Headers["X-LinkBridge-Phone"].ToString() : null;
                lease=Phones.Begin(credential,context.Request.Headers["X-LinkBridge-Platform"].ToString(),context.Request.Path=="/api/health",out var store);
                context.Items["phone-store"]=store;
            } catch(ArgumentException){context.Response.StatusCode=400;return;}
              catch(InvalidOperationException){context.Response.StatusCode=429;return;}
            using(lease) await next();
        });
        server.MapGet("/api/health", () => Results.Ok(new { version = 3, mediaPreviews = true, recordDeletion = true, multiPhone = true, device = Environment.MachineName, addresses = LocalAddresses().Where(IsPrivateOrMesh).OrderByDescending(IsMesh).Take(8).ToArray() }));
        server.MapGet("/api/items", (HttpContext ctx) => Results.Ok(PeerStore(ctx).List()));
        server.MapDelete("/api/items/{id}", IResult (string id, HttpContext ctx) =>
        {
            try { return Results.Ok(new { deleted = PeerStore(ctx).DeleteRecord(id) }); }
            catch (ArgumentException e) { return Results.BadRequest(e.Message); }
            catch (InvalidOperationException e) { return Results.Conflict(e.Message); }
        });
        server.MapDelete("/api/items", IResult (HttpContext ctx) =>
        {
            try { return Results.Ok(new { deleted = PeerStore(ctx).ClearRecords() }); }
            catch (InvalidOperationException e) { return Results.Conflict(e.Message); }
        });
        server.MapPost("/api/text", async (HttpContext context) =>
        {
            try
            {
                if (context.Request.ContentLength is null or > 262144) return Results.BadRequest("Invalid text body size");
                using var reader = new StreamReader(context.Request.Body, Encoding.UTF8);
                return Results.Ok(PeerStore(context).AddText(await reader.ReadToEndAsync(context.RequestAborted), "phone"));
            } catch (ArgumentException e) { return Results.BadRequest(e.Message); }
        });
        server.MapPost("/api/files", async (HttpContext context) =>
        {
            try
            {
                var size = context.Request.ContentLength;
                var hash = context.Request.Headers["X-File-Sha256"].ToString();
                if (!size.HasValue || size.Value > TransferStore.MaxFileBytes || hash.Length != 64 || !hash.All(Uri.IsHexDigit))
                    return Results.BadRequest("Missing or invalid length/hash");
                var item = await PeerStore(context).AddFileAsync(context.Request.Query["name"].ToString(), context.Request.Body,
                    "phone", size, hash, context.RequestAborted);
                return Results.Ok(item);
            } catch (ArgumentException e) { return Results.BadRequest(e.Message); }
        });
        server.MapPost("/api/items/{id}/preview", async (string id, HttpContext ctx) =>
        {
            try
            {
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
            if(item is null || item.Kind != "file" || item.Direction != "pc" ||
               !string.Equals(item.Sha256,ctx.Request.Headers["X-File-Sha256"].ToString(),StringComparison.OrdinalIgnoreCase))
                return Results.BadRequest("Invalid receipt");
            store.Report(id,"手机已接收",item.Size,item.Size,false);
            return Results.Ok(new { received = true });
        });
        server.MapGet("/api/files/{id}", async (string id, HttpContext ctx) =>
        {
            var store=PeerStore(ctx);
            var item = store.Find(id);
            if (item is null || item.Kind != "file" || !File.Exists(store.FilePath(item))) {ctx.Response.StatusCode=404;return;}
            var track = item.Direction=="pc" && !ctx.Request.Headers.ContainsKey("Range");
            if (!track)
            {
                await Results.File(store.FilePath(item), "application/octet-stream", item.Name, enableRangeProcessing: true).ExecuteAsync(ctx);
                return;
            }
            store.Report(id,"发送中",0,item.Size,true);
            await using var file = new FileStream(store.FilePath(item),FileMode.Open,FileAccess.Read,FileShare.Read,65536,true);
            await using var stream = new ProgressReadStream(file,
                count => store.Report(id,"发送中",count,item.Size,true),
                ok => store.Report(id,ok ? "已传出 · 等待校验确认" : "连接中断 · 等待重试",ok ? item.Size : 0,item.Size,false,!ok));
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
    public async ValueTask DisposeAsync()
    {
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

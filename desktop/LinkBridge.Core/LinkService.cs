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
    public int Port { get; }
    public string Fingerprint => Convert.ToHexString(SHA256.HashData(certificate.RawData)).ToLowerInvariant();
    public TransferStore Store { get; }
    public LinkService(string directory, int port = 17443)
    {
        Port = port; Directory.CreateDirectory(directory);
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
        certificate = X509CertificateLoader.LoadPkcs12FromFile(certPath, token, X509KeyStorageFlags.EphemeralKeySet);
        Store = new TransferStore(Path.Combine(directory, "Transfers"));
    }
    public string Pairing(string host) => $"linkbridge://{host}:{Port}?pin={Fingerprint}&key={token}";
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
            await next();
        });
        server.MapGet("/api/health", () => Results.Ok(new { version = 1, device = Environment.MachineName }));
        server.MapGet("/api/items", () => Results.Ok(Store.List()));
        server.MapPost("/api/text", async (HttpContext context) =>
        {
            try
            {
                if (context.Request.ContentLength is null or > 262144) return Results.BadRequest("Invalid text body size");
                using var reader = new StreamReader(context.Request.Body, Encoding.UTF8);
                return Results.Ok(Store.AddText(await reader.ReadToEndAsync(context.RequestAborted), "phone"));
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
                var item = await Store.AddFileAsync(context.Request.Query["name"].ToString(), context.Request.Body,
                    "phone", size, hash, context.RequestAborted);
                return Results.Ok(item);
            } catch (ArgumentException e) { return Results.BadRequest(e.Message); }
        });
        server.MapGet("/api/files/{id}", (string id) =>
        {
            var item = Store.Find(id);
            if (item is null || item.Kind != "file" || !File.Exists(Store.FilePath(item))) return Results.NotFound();
            return Results.File(Store.FilePath(item), "application/octet-stream", item.Name, enableRangeProcessing: true);
        });
        try { await server.StartAsync(ct); app = server; } catch { await server.DisposeAsync(); throw; }
    }
    public async ValueTask DisposeAsync()
    {
        if (app is not null) { await app.StopAsync(); await app.DisposeAsync(); app = null; }
        certificate.Dispose();
    }
    public static string[] LocalAddresses()
    {
        try
        {
            return System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.OperationalStatus == System.Net.NetworkInformation.OperationalStatus.Up)
                .SelectMany(n => n.GetIPProperties().UnicastAddresses).Select(a => a.Address)
                .Where(ip => ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork && !IPAddress.IsLoopback(ip))
                .Select(ip => ip.ToString()).Distinct().Order().ToArray();
        }
        catch (System.Net.NetworkInformation.NetworkInformationException) { return []; }
    }
}

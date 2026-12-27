using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;

namespace LinkBridge.Core;

/// <summary>Outbound LinkBridge-only tunnel. Inner TCP carries the existing pinned TLS.</summary>
public sealed class RelayHostService : IAsyncDisposable
{
    // Deployment replaces this with the public WSS base URL. Never put credentials in it.
    public const string ProductionEndpoint = "wss://linkbridge-relay.zhuhengdianzi.workers.dev";
    public const int FrameSize = 65536;
    private readonly Uri endpoint;
    private readonly int localPort;
    private readonly CancellationTokenSource stop = new();
    private readonly Task[] slots;
    // Six paired streams, but never more than three unpaired sockets.
    private readonly SemaphoreSlim waitingSlots = new(3);
    private int online;
    public bool Online => Volatile.Read(ref online) > 0;

    public static string Room(string key, string pin)
    {
        var info = Encoding.ASCII.GetBytes("linkbridge-relay-v1:" + pin.ToLowerInvariant());
        return Convert.ToHexString(HMACSHA256.HashData(Convert.FromHexString(key), info)).ToLowerInvariant();
    }

    public static Uri ConnectionUri(Uri baseUri, string room, string role)
    {
        if ((baseUri.Scheme != "wss" && !(baseUri.Scheme == "ws" && baseUri.IsLoopback)) ||
            !string.IsNullOrEmpty(baseUri.UserInfo) || !string.IsNullOrEmpty(baseUri.Query) ||
            !string.IsNullOrEmpty(baseUri.Fragment) || baseUri.AbsolutePath is not ("/" or "/linkbridge" or "/linkbridge/"))
            throw new ArgumentException("Relay address must be a WSS origin");
        if (room.Length != 64 || !room.All(Uri.IsHexDigit) || role is not ("host" or "phone"))
            throw new ArgumentException("Invalid relay route");
        var prefix=baseUri.AbsolutePath.StartsWith("/linkbridge",StringComparison.Ordinal)?"/linkbridge":"";
        return new Uri(baseUri, $"{prefix}/v1/connect/{room}/{role}");
    }

    public static async Task ActivateAsync(Uri baseUri, string room, string code, CancellationToken ct)
    {
        // Reuse production-origin validation; enroll uses normal HTTPS, not WebSocket.
        _ = ConnectionUri(baseUri, room, "host");
        if (code.Length < 16 || code.Length > 128) throw new ArgumentException("无效的激活码");
        var address = new UriBuilder(baseUri) { Scheme = baseUri.Scheme == "wss" ? "https" : "http",
            Path = (baseUri.AbsolutePath.StartsWith("/linkbridge",StringComparison.Ordinal)?"/linkbridge":"") + "/v1/enroll/" + room };
        // UriBuilder may preserve implicit 443; that is exactly the WSS origin.
        using var handler = new HttpClientHandler { AllowAutoRedirect = false };
        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(12) };
        using var req = new HttpRequestMessage(HttpMethod.Post, address.Uri);
        req.Headers.Authorization = new("Bearer", code);
        using var response = await client.SendAsync(req, ct);
        if (response.StatusCode == System.Net.HttpStatusCode.Unauthorized) throw new InvalidOperationException("激活码不正确");
        if ((int)response.StatusCode == 429) throw new InvalidOperationException("免费中转激活设备数量已达上限");
        if (!response.IsSuccessStatusCode) throw new InvalidOperationException("远程激活失败，请稍后再试");
    }

    public RelayHostService(Uri baseUri, string room, int localPort)
    {
        endpoint = ConnectionUri(baseUri, room, "host");
        this.localPort = localPort;
        slots = Enumerable.Range(0, 6).Select(_ => RunSlotAsync()).ToArray();
    }

    private async Task RunSlotAsync()
    {
        var delay = TimeSpan.FromSeconds(1);
        while (!stop.IsCancellationRequested)
        {
            bool connected = false, waiting = false;
            try
            {
                await waitingSlots.WaitAsync(stop.Token); waiting = true;
                using var socket = new ClientWebSocket();
                socket.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);
                using (var connect = CancellationTokenSource.CreateLinkedTokenSource(stop.Token))
                {
                    connect.CancelAfter(TimeSpan.FromSeconds(12));
                    await socket.ConnectAsync(endpoint, connect.Token);
                }
                Interlocked.Increment(ref online); connected = true;
                delay = TimeSpan.FromSeconds(1);
                var buffer = new byte[FrameSize];
                while (true)
                {
                    var result = await ReadMessageAsync(socket, buffer, stop.Token);
                    if (result.Type == WebSocketMessageType.Close) break;
                    if (result.Type != WebSocketMessageType.Text) throw new IOException("Relay protocol mismatch");
                    var message = Encoding.ASCII.GetString(buffer, 0, result.Count);
                    if (message == "waiting" || message == "pong") continue;
                    if (message != "ready") throw new IOException("Relay protocol mismatch");
                    waitingSlots.Release(); waiting = false;
                    // The only possible destination is our own local TLS listener.
                    using var peer = new TcpClient(AddressFamily.InterNetwork);
                    using (var connect = CancellationTokenSource.CreateLinkedTokenSource(stop.Token))
                    {
                        connect.CancelAfter(TimeSpan.FromSeconds(5));
                        await peer.ConnectAsync(IPAddress.Loopback, localPort, connect.Token);
                    }
                    peer.NoDelay = true;
                    await PumpAsync(socket, peer.GetStream(), stop.Token);
                    break;
                }
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            catch (Exception) { /* Do not log the room capability or user bytes. Retry with backoff. */ }
            finally { if (waiting) waitingSlots.Release(); if (connected) Interlocked.Decrement(ref online); }
            try { await Task.Delay(delay, stop.Token); }
            catch (OperationCanceledException) { break; }
            delay = TimeSpan.FromSeconds(Math.Min(30, delay.TotalSeconds * 2));
        }
    }

    private readonly record struct Message(WebSocketMessageType Type, int Count);
    private static async Task<Message> ReadMessageAsync(ClientWebSocket ws, byte[] buffer, CancellationToken ct)
    {
        int offset = 0;
        WebSocketMessageType? type = null;
        while (true)
        {
            if (offset == buffer.Length) throw new IOException("Relay frame too large");
            var r = await ws.ReceiveAsync(new ArraySegment<byte>(buffer, offset, buffer.Length - offset), ct);
            if (r.MessageType == WebSocketMessageType.Close) return new(r.MessageType, 0);
            if (type.HasValue && type.Value != r.MessageType) throw new IOException("Invalid relay frame");
            type = r.MessageType; offset += r.Count;
            if (r.EndOfMessage) return new(r.MessageType, offset);
        }
    }

    private static async Task PumpAsync(ClientWebSocket ws, NetworkStream stream, CancellationToken outer)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(outer);
        using var sendGate = new SemaphoreSlim(1);
        TaskCompletionSource? pending = null;
        object gate = new();
        var ack = Encoding.ASCII.GetBytes("ack");
        async Task SendAsync(ArraySegment<byte> bytes, WebSocketMessageType type)
        {
            await sendGate.WaitAsync(stop.Token);
            try { await ws.SendAsync(bytes, type, true, stop.Token); }
            finally { sendGate.Release(); }
        }
        async Task Up()
        {
            var buffer = new byte[FrameSize];
            while (true)
            {
                int count = await stream.ReadAsync(buffer, stop.Token);
                if (count == 0) return;
                var credit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                lock (gate) pending = credit;
                await SendAsync(new(buffer, 0, count), WebSocketMessageType.Binary);
                await credit.Task.WaitAsync(TimeSpan.FromSeconds(40), stop.Token);
                lock (gate) pending = null;
            }
        }
        async Task Down()
        {
            var buffer = new byte[FrameSize];
            while (true)
            {
                var msg = await ReadMessageAsync(ws, buffer, stop.Token);
                if (msg.Type == WebSocketMessageType.Close) return;
                if (msg.Type == WebSocketMessageType.Text)
                {
                    var s = Encoding.ASCII.GetString(buffer, 0, msg.Count);
                    if (s == "pong") continue;
                    if (s != "ack") throw new IOException("Relay protocol mismatch");
                    lock (gate) { if (pending is null || !pending.TrySetResult()) throw new IOException("Unexpected relay ACK"); }
                    continue;
                }
                if (msg.Count == 0) throw new IOException("Empty relay frame");
                await stream.WriteAsync(buffer.AsMemory(0, msg.Count), stop.Token);
                await SendAsync(new(ack), WebSocketMessageType.Text);
            }
        }
        var up = Up(); var down = Down();
        try { await await Task.WhenAny(up, down); }
        finally
        {
            await stop.CancelAsync();
            ws.Abort();
            try { await Task.WhenAll(up, down); } catch { }
        }
    }

    public async ValueTask DisposeAsync()
    {
        await stop.CancelAsync();
        try { await Task.WhenAll(slots).WaitAsync(TimeSpan.FromSeconds(5)); }
        catch { }
        // All slots are normally stopped by cancellation; do not dispose the semaphore
        // while a delayed slot might still release it.
        stop.Dispose();
    }
}

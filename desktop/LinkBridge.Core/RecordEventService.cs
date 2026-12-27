using System.Net;
using System.Net.WebSockets;
using System.Threading.Channels;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace LinkBridge.Core;

// Push only an invalidation, never private contents or file bytes. The
// existing authenticated, per-phone HTTP store remains the source of truth.
public sealed class RecordEventService
{
    private readonly object gate = new();
    private readonly HashSet<TransferStore> active = new();
    private int relayed;
    public const int RemoteLimit = 3;

    public async Task HandleAsync(HttpContext context, TransferStore store)
    {
        if (!context.WebSockets.IsWebSocketRequest) { context.Response.StatusCode = 400; return; }
        // The relay terminates its inner TCP connection at our loopback listener.
        bool remote = context.Connection.RemoteIpAddress is { } ip && IPAddress.IsLoopback(ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip);
        lock (gate)
        {
            if (active.Contains(store) || (remote && relayed >= RemoteLimit))
            { context.Response.StatusCode = 429; return; }
            active.Add(store);
            if (remote) relayed++;
        }
        var changed = Channel.CreateBounded<bool>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite, SingleReader = true });
        void Notify() => changed.Writer.TryWrite(true);
        store.RecordsChanged += Notify;
        try
        {
            using var socket = await context.WebSockets.AcceptWebSocketAsync();
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, context.RequestServices.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping);
            async Task Send(string message)
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
                timeout.CancelAfter(TimeSpan.FromSeconds(10));
                await socket.SendAsync(System.Text.Encoding.ASCII.GetBytes(message), WebSocketMessageType.Text, true, timeout.Token);
            }
            async Task Write()
            {
                // Subscribed before ready, so the initial HTTP synchronization
                // cannot miss a change between subscription and history read.
                await Send("ready");
                while (!stop.IsCancellationRequested)
                {
                    using var heartbeat = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
                    heartbeat.CancelAfter(TimeSpan.FromSeconds(15));
                    try
                    {
                        await changed.Reader.ReadAsync(heartbeat.Token);
                        await Send("changed");
                    }
                    catch (OperationCanceledException) when (!stop.IsCancellationRequested && heartbeat.IsCancellationRequested)
                    { await Send("heartbeat"); }
                }
            }
            async Task Read()
            {
                byte[] buffer = new byte[64];
                while (!stop.IsCancellationRequested)
                {
                    var result = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), stop.Token);
                    // No client application messages are accepted on this channel.
                    if (result.MessageType == WebSocketMessageType.Close) return;
                    throw new IOException("Unexpected event-channel message");
                }
            }
            Task writer = Write(), reader = Read();
            try { await await Task.WhenAny(writer, reader); }
            finally
            {
                await stop.CancelAsync();
                socket.Abort();
                try { await Task.WhenAll(writer, reader); } catch { }
            }
        }
        catch (OperationCanceledException) { }
        catch (WebSocketException) { }
        catch (IOException) { }
        finally
        {
            store.RecordsChanged -= Notify;
            changed.Writer.TryComplete();
            lock (gate) { active.Remove(store); if (remote) relayed--; }
        }
    }
}

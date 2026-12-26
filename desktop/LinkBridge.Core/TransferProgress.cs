namespace LinkBridge.Core;

public sealed record TransferProgress(string Label, long Transferred, long Total, bool Active, bool Failed = false)
{
    public double Percent => Total > 0 ? Math.Clamp(100.0 * Transferred / Total, 0, 100) : (Active ? 0 : 100);
}

/// <summary>Counts bytes read by the HTTP file result (including range requests).
/// Does not claim that the receiver verified the hash; that requires an explicit receipt.</summary>
public sealed class ProgressReadStream(Stream source, Action<long> onRead, Action<bool> onComplete) : Stream
{
    private long count;
    private bool disposed;
    private int result;
    private void Advance(int n) { if (n > 0) { count += n; onRead(count); } }
    public void Complete(bool success) { if (Interlocked.Exchange(ref result, 1) == 0) onComplete(success); }
    public override bool CanRead => source.CanRead;
    public override bool CanSeek => source.CanSeek;
    public override bool CanWrite => false;
    public override long Length => source.Length;
    public override long Position { get => source.Position; set => source.Position = value; }
    public override long Seek(long offset, SeekOrigin origin) => source.Seek(offset, origin);
    public override int Read(byte[] buffer, int offset, int count) { int n = source.Read(buffer, offset, count); Advance(n); return n; }
    public override int Read(Span<byte> buffer) { int n = source.Read(buffer); Advance(n); return n; }
    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
    { int n = await source.ReadAsync(buffer, ct); Advance(n); return n; }
    public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct)
    { int n = await source.ReadAsync(buffer.AsMemory(offset, count), ct); Advance(n); return n; }
    public override void Flush() => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer,int offset,int count) => throw new NotSupportedException();
    protected override void Dispose(bool disposing)
    { if (disposing && !disposed) { disposed = true; source.Dispose(); } base.Dispose(disposing); }
}

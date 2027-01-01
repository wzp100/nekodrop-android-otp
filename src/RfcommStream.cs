using System.Threading.Channels;

namespace AndroidOtp;

internal sealed class RfcommStream(Host host, int id) : Stream
{
    private readonly Channel<byte[]> frames = Channel.CreateBounded<byte[]>(16);
    private ReadOnlyMemory<byte> rest;
    private volatile bool closed;

    public int Id => id;
    public bool Closed => closed;
    public Action? OnClosed { get; set; }

    public void Receive(string? hex)
    {
        if (closed) return;
        if (hex is { Length: > 0 and <= 32768 })
        {
            try { if (frames.Writer.TryWrite(Convert.FromHexString(hex))) return; }
            catch (FormatException) { }
        }
        End();
    }

    public void End()
    {
        closed = true;
        if (frames.Writer.TryComplete()) OnClosed?.Invoke();
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> target, CancellationToken token = default)
    {
        // A phone can close immediately after sending its final OBEX response.
        if (target.IsEmpty) return 0;
        if (rest.IsEmpty)
        {
            if (!await frames.Reader.WaitToReadAsync(token) || !frames.Reader.TryRead(out var next)) return 0;
            rest = next;
        }
        int count = Math.Min(rest.Length, target.Length);
        rest[..count].CopyTo(target);
        rest = rest[count..];
        return count;
    }

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> source, CancellationToken token = default)
    {
        if (closed) throw new IOException();
        await host.CallAsync("rfcomm_send", new() { ["conn"] = id, ["data"] = Convert.ToHexString(source.Span) }, token);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            End();
            host.Disconnect(this);
        }
        base.Dispose(disposing);
    }

    public override void Flush() { }
    public override Task FlushAsync(CancellationToken token) => Task.CompletedTask;
    public override bool CanRead => !closed;
    public override bool CanWrite => !closed;
    public override bool CanSeek => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}

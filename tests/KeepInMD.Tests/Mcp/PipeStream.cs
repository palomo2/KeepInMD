using System.Threading.Channels;

namespace KeepInMD.Tests.Mcp;

/// <summary>
/// One direction of an in-memory duplex pipe: writes land in a channel,
/// reads drain it (EOF when the channel completes). A pair of these wired
/// into <c>StreamServerTransport</c>/<c>StreamClientTransport</c> gives the
/// tests a real MCP transport pair without touching the console (pattern
/// proven by the SDK round-trip probe).
/// </summary>
internal sealed class PipeStream : Stream
{
    private readonly Channel<byte[]> _ch = Channel.CreateUnbounded<byte[]>();
    private byte[]? _head;
    private int _headPos;

    public override bool CanRead => true;

    public override bool CanWrite => true;

    public override bool CanSeek => false;

    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override void Flush()
    {
    }

    public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public override void Write(byte[] buffer, int offset, int count) =>
        WriteAsync(buffer.AsMemory(offset, count)).GetAwaiter().GetResult();

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        var copy = buffer.ToArray();
        if (copy.Length > 0)
        {
            await _ch.Writer.WriteAsync(copy, cancellationToken);
        }
    }

    public override int Read(byte[] buffer, int offset, int count) =>
        ReadAsync(buffer.AsMemory(offset, count)).GetAwaiter().GetResult();

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        while (true)
        {
            if (_head is not null)
            {
                var n = Math.Min(buffer.Length, _head.Length - _headPos);
                _head.AsSpan(_headPos, n).CopyTo(buffer.Span);
                _headPos += n;
                if (_headPos == _head.Length)
                {
                    _head = null;
                    _headPos = 0;
                }

                return n;
            }

            if (_ch.Reader.TryRead(out var chunk))
            {
                _head = chunk;
                _headPos = 0;
                continue;
            }

            try
            {
                _head = await _ch.Reader.ReadAsync(cancellationToken);
                _headPos = 0;
            }
            catch (ChannelClosedException)
            {
                return 0; // EOF
            }
        }
    }

    /// <summary>
    /// Completes the write side: after draining the buffered chunks, reads
    /// return 0 (EOF) — simulates a client closing its stdin.
    /// </summary>
    public void CompleteWriting() => _ch.Writer.TryComplete();

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();
}
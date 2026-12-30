using System.Buffers;
using System.Net.WebSockets;
using System.Threading.Channels;

namespace TetherTrade.Connector.Protocol;

/// <summary>What the session needs of a connection: send one frame, receive one frame. A WebSocket message is one frame.</summary>
public interface IFrameTransport : IAsyncDisposable
{
    ValueTask SendAsync(Frame frame, CancellationToken cancellationToken);

    /// <summary>The next frame, or null when the peer closed the connection.</summary>
    ValueTask<Frame?> ReceiveAsync(CancellationToken cancellationToken);
}

/// <summary>Frames over a WebSocket: every binary message is one frame (subprotocol <see cref="Subprotocol"/>).</summary>
public sealed class WebSocketFrameTransport(WebSocket socket) : IFrameTransport
{
    public const string Subprotocol = "tt-connector.v1";

    public async ValueTask SendAsync(Frame frame, CancellationToken cancellationToken) =>
        await socket.SendAsync(frame.ToBytes(), WebSocketMessageType.Binary, true, cancellationToken).ConfigureAwait(false);

    public async ValueTask<Frame?> ReceiveAsync(CancellationToken cancellationToken)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(Frame.HeaderSize + Frame.MaxControlPayload + 1);
        try
        {
            var filled = 0;
            while (true)
            {
                ValueWebSocketReceiveResult result;
                try { result = await socket.ReceiveAsync(buffer.AsMemory(filled), cancellationToken).ConfigureAwait(false); }
                catch (WebSocketException) { return null; }
                if (result.MessageType == WebSocketMessageType.Close) return null;
                if (result.MessageType != WebSocketMessageType.Binary) throw new ProtocolViolationException("A text message is not a frame.");
                filled += result.Count;
                if (result.EndOfMessage) break;
                if (filled > Frame.HeaderSize + Frame.MaxControlPayload) throw new ProtocolViolationException("A message is larger than any frame.");
            }
            return Frame.Parse(buffer.AsSpan(0, filled));
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "bye", timeout.Token).ConfigureAwait(false);
            }
        }
        catch (Exception e) when (e is WebSocketException or OperationCanceledException or ObjectDisposedException)
        {
            // The peer has gone or did not answer the close in time: the socket is disposed right after, which ends the connection anyway.
        }
        socket.Dispose();
    }
}

/// <summary>Two connected in-memory ends of a frame transport, for the fake agent and for tests. <see cref="Tap"/> sees every frame that is sent.</summary>
public sealed class InMemoryFrameTransport : IFrameTransport
{
    private readonly ChannelReader<Frame> _in;
    private readonly ChannelWriter<Frame> _out;

    private InMemoryFrameTransport(ChannelReader<Frame> input, ChannelWriter<Frame> output)
    {
        _in = input; _out = output;
    }

    /// <summary>Called with every frame this end sends (a copy of its bytes), before the peer gets it.</summary>
    public Action<Frame>? Tap { get; set; }

    public static (InMemoryFrameTransport A, InMemoryFrameTransport B) CreatePair()
    {
        var ab = Channel.CreateUnbounded<Frame>(new UnboundedChannelOptions { SingleReader = true });
        var ba = Channel.CreateUnbounded<Frame>(new UnboundedChannelOptions { SingleReader = true });
        var a = new InMemoryFrameTransport(ba.Reader, ab.Writer);
        var b = new InMemoryFrameTransport(ab.Reader, ba.Writer);
        return (a, b);
    }

    public ValueTask SendAsync(Frame frame, CancellationToken cancellationToken)
    {
        var copy = frame with { Payload = frame.Payload.ToArray() };
        Tap?.Invoke(copy);
        if (!_out.TryWrite(copy)) throw new IOException("The connection is closed.");
        return ValueTask.CompletedTask;
    }

    public async ValueTask<Frame?> ReceiveAsync(CancellationToken cancellationToken)
    {
        try
        {
            if (await _in.WaitToReadAsync(cancellationToken).ConfigureAwait(false) && _in.TryRead(out var frame)) return frame;
            return null;
        }
        catch (ChannelClosedException) { return null; }
    }

    public ValueTask DisposeAsync()
    {
        _out.TryComplete();
        return ValueTask.CompletedTask;
    }
}

/// <summary>
/// A byte stream over a WebSocket (every write is one binary message, reads return what arrives): the leg between a worker and the relay.
/// The worker puts the sealed stream's TLS on top of it.
/// </summary>
public sealed class WebSocketByteStream(WebSocket socket, bool ownsSocket = true) : Stream
{
    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
    public override void Write(byte[] buffer, int offset, int count) => WriteAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (buffer.Length == 0) return 0;
        try
        {
            var result = await socket.ReceiveAsync(buffer, cancellationToken).ConfigureAwait(false);
            return result.MessageType == WebSocketMessageType.Close ? 0 : result.Count;
        }
        catch (WebSocketException) { return 0; }
    }

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        for (var offset = 0; offset < buffer.Length; offset += Frame.MaxPayload)
        {
            var chunk = buffer.Slice(offset, Math.Min(Frame.MaxPayload, buffer.Length - offset));
            await socket.SendAsync(chunk, WebSocketMessageType.Binary, true, cancellationToken).ConfigureAwait(false);
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && ownsSocket)
        {
            try { if (socket.State == WebSocketState.Open) socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "bye", CancellationToken.None).Wait(TimeSpan.FromSeconds(1)); }
            catch (Exception e) when (e is WebSocketException or AggregateException or ObjectDisposedException)
            {
                // The peer has gone or the close failed: the socket is disposed right after, which ends the connection anyway.
            }
            socket.Dispose();
        }
        base.Dispose(disposing);
    }
}

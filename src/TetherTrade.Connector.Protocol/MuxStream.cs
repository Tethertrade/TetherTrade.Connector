using System.Threading.Channels;

namespace TetherTrade.Connector.Protocol;

/// <summary>
/// One stream of a session: a duplex byte stream with a credit window in each direction. Reads return what the peer sent; a write waits for credit, so it
/// never gets ahead of what the peer's consumer has drained. <see cref="ShutdownWriteAsync"/> is a half close (the peer reads to the end); disposing a stream
/// whose peer has not finished aborts it.
/// </summary>
public sealed class MuxStream : Stream
{
    private readonly MuxSession _session;
    private readonly int _window;
    private readonly Channel<byte[]> _chunks = Channel.CreateUnbounded<byte[]>(new UnboundedChannelOptions { SingleReader = true, SingleWriter = true });
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly object _gate = new();

    private byte[]? _current;
    private int _currentOffset;
    private long _unread;               // bytes queued for the reader (not read yet)
    private long _consumedNotGranted;   // bytes the reader took that the peer has not been given credit for yet
    private long _sendCredit;
    private TaskCompletionSource? _creditWaiter;
    private Exception? _broken;
    private bool _finSent;
    private bool _remoteFin;
    private bool _disposed;
    private long _lastActivity;
    private long _bytesRead;
    private long _bytesWritten;

    internal MuxStream(MuxSession session, uint id, string host, int port)
    {
        _session = session;
        _window = session.Options.InitialWindow;
        _sendCredit = _window;
        Id = id;
        Host = host;
        Port = port;
        CreatedAt = session.Now;
        _lastActivity = CreatedAt;
    }

    public uint Id { get; }
    /// <summary>The target the relay asked the agent to open (for the agent's audit log; the relay never logs it).</summary>
    public string Host { get; }
    public int Port { get; }
    internal long CreatedAt { get; }
    internal long LastActivity => Volatile.Read(ref _lastActivity);
    public long BytesRead => Interlocked.Read(ref _bytesRead);
    public long BytesWritten => Interlocked.Read(ref _bytesWritten);
    /// <summary>True when the peer has finished sending (a read returns 0 once the queue is drained).</summary>
    public bool RemoteFinished => _remoteFin;

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer.AsMemory(offset, count), CancellationToken.None).AsTask().GetAwaiter().GetResult();
    public override void Write(byte[] buffer, int offset, int count) => WriteAsync(buffer.AsMemory(offset, count), CancellationToken.None).AsTask().GetAwaiter().GetResult();

    private void Touch() => Volatile.Write(ref _lastActivity, _session.Now);

    // ---- receiving (called by the session's read loop) ----

    /// <returns>False when the peer sent more than the credit it had (a protocol violation).</returns>
    internal bool OnData(ReadOnlyMemory<byte> payload)
    {
        if (payload.Length == 0) return true;
        lock (_gate)
        {
            if (_remoteFin || _broken is not null) return true;
            _unread += payload.Length;
            if (_unread + _consumedNotGranted > _window) return false;
        }
        Touch();
        _chunks.Writer.TryWrite(payload.ToArray());
        return true;
    }

    internal void OnWindow(uint credit)
    {
        TaskCompletionSource? waiter;
        lock (_gate)
        {
            _sendCredit = Math.Min(_sendCredit + credit, int.MaxValue);
            waiter = _creditWaiter; _creditWaiter = null;
        }
        waiter?.TrySetResult();
    }

    internal void OnFin()
    {
        lock (_gate) { _remoteFin = true; }
        _chunks.Writer.TryComplete();
        Touch();
        RemoveIfFinished();
    }

    internal void OnReset(Exception reason)
    {
        TaskCompletionSource? waiter;
        lock (_gate) { _broken ??= reason; waiter = _creditWaiter; _creditWaiter = null; }
        _chunks.Writer.TryComplete(reason);
        waiter?.TrySetResult();
    }

    private void RemoveIfFinished()
    {
        bool done;
        lock (_gate) done = _finSent && _remoteFin;
        if (done) _session.Forget(Id);
    }

    // ---- reading ----

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (buffer.Length == 0) return 0;
        if (_current is null || _currentOffset == _current.Length)
        {
            _current = null;
            try
            {
                if (!await _chunks.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false)) return 0;
            }
            catch (ChannelClosedException e) { throw e.InnerException ?? new IOException("The stream was closed."); }
            if (!_chunks.Reader.TryRead(out _current)) return 0;
            _currentOffset = 0;
        }

        var n = Math.Min(buffer.Length, _current.Length - _currentOffset);
        _current.AsSpan(_currentOffset, n).CopyTo(buffer.Span);
        _currentOffset += n;
        Interlocked.Add(ref _bytesRead, n);
        Touch();

        long grant = 0;
        lock (_gate)
        {
            _unread -= n;
            _consumedNotGranted += n;
            if (_consumedNotGranted >= _window / 2 && !_remoteFin && _broken is null) { grant = _consumedNotGranted; _consumedNotGranted = 0; }
        }
        if (grant > 0)
        {
            try { await _session.SendFrameAsync(new Frame(FrameType.Window, Id, Payloads.Window((uint)grant)), CancellationToken.None).ConfigureAwait(false); }
            catch (SessionClosedException)
            {
                // The session ended, so the window update has nowhere to go; the bytes just read are still returned and the next read finds the end.
            }
        }
        return n;
    }

    // ---- writing ----

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            while (buffer.Length > 0)
            {
                var n = await AcquireCreditAsync(Math.Min(buffer.Length, _session.Options.MaxFrame), cancellationToken).ConfigureAwait(false);
                await _session.SendFrameAsync(new Frame(FrameType.Data, Id, buffer[..n]), cancellationToken).ConfigureAwait(false);
                buffer = buffer[n..];
                Interlocked.Add(ref _bytesWritten, n);
                Touch();
            }
        }
        finally { _writeLock.Release(); }
    }

    private async ValueTask<int> AcquireCreditAsync(int want, CancellationToken cancellationToken)
    {
        while (true)
        {
            TaskCompletionSource waiter;
            lock (_gate)
            {
                if (_broken is not null) throw new IOException(_broken.Message, _broken);
                if (_finSent || _disposed) throw new IOException("The stream is closed for writing.");
                if (_sendCredit > 0)
                {
                    var n = (int)Math.Min(_sendCredit, want);
                    _sendCredit -= n;
                    return n;
                }
                waiter = _creditWaiter ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            }
            await waiter.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Half close: tells the peer this side will send nothing more. Reads keep working.</summary>
    public async ValueTask ShutdownWriteAsync()
    {
        lock (_gate)
        {
            if (_finSent || _broken is not null) return;
            _finSent = true;
        }
        try { await _session.SendFrameAsync(new Frame(FrameType.Fin, Id, ReadOnlyMemory<byte>.Empty), CancellationToken.None).ConfigureAwait(false); }
        catch (SessionClosedException)
        {
            // The session ended, so the FIN has nowhere to go; the peer finds the end through the session, and the stream is cleaned up below.
        }
        RemoveIfFinished();
    }

    /// <summary>Aborts the stream now; the peer's reads and writes fail with <paramref name="reason"/>.</summary>
    public ValueTask AbortAsync(ResetReason reason = ResetReason.Closed, string? text = null) => _session.SafeResetAsync(Id, reason, text);

    /// <summary>
    /// Done with the stream: the peer reads what was sent and then a clean end (FIN), and when it has not ended its own side the stream is aborted so both ends
    /// free it at once (what the peer still sends is dropped, and its next write fails). Data already sent is never lost to the abort: it arrives before it.
    /// </summary>
    public override async ValueTask DisposeAsync()
    {
        bool broken, remoteDone;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            broken = _broken is not null;
            remoteDone = _remoteFin;
        }
        if (!broken)
        {
            await ShutdownWriteAsync().ConfigureAwait(false);
            if (!remoteDone) await _session.SafeResetAsync(Id, ResetReason.Closed).ConfigureAwait(false);
        }
        _chunks.Writer.TryComplete();
        await base.DisposeAsync().ConfigureAwait(false);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) DisposeAsync().AsTask().GetAwaiter().GetResult();
        base.Dispose(disposing);
    }
}

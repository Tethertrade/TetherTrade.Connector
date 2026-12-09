using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;

namespace TetherTrade.Connector.Protocol;

/// <summary>Which end of the session this is: only the relay opens streams, only the agent accepts them.</summary>
public enum MuxRole
{
    Relay,
    Agent,
}

/// <summary>The numbers of a session. The defaults are the first numbers of the design (docs/foundations/on-premises.md), to be changed by measurement.</summary>
public sealed class MuxOptions
{
    /// <summary>Credit a stream starts with in each direction: a sender may send only what the receiver granted.</summary>
    public int InitialWindow { get; init; } = 256 * 1024;
    public int MaxFrame { get; init; } = Frame.MaxPayload;
    public TimeSpan PingInterval { get; init; } = TimeSpan.FromSeconds(25);
    /// <summary>A peer that has sent nothing for this many ping intervals is dead.</summary>
    public int MaxMissedPings { get; init; } = 3;
    public TimeSpan IdleTimeout { get; init; } = TimeSpan.FromMinutes(5);
    public TimeSpan MaxStreamAge { get; init; } = TimeSpan.FromHours(6);
    public TimeSpan SweepInterval { get; init; } = TimeSpan.FromSeconds(30);
    /// <summary>The agent's limit of streams at once: an open over it is refused <see cref="RefusalReason.Busy"/> at once.</summary>
    public int MaxStreams { get; init; } = 64;
    /// <summary>The agent's limit of opens a second (a compromised relay must not scan a permitted network).</summary>
    public double OpensPerSecond { get; init; } = 20;
    public TimeProvider Time { get; init; } = TimeProvider.System;
}

/// <summary>The agent did not open a stream.</summary>
public sealed class StreamRefusedException(RefusalReason reason, string? detail = null)
    : IOException($"The stream was refused: {reason}{(string.IsNullOrEmpty(detail) ? "" : " (" + detail + ")")}.")
{
    public RefusalReason Reason { get; } = reason;
}

/// <summary>Nothing answered an open in time.</summary>
public sealed class StreamOpenTimeoutException() : TimeoutException("The agent did not answer the open in time.");

/// <summary>The session ended (or is being drained), so no stream can be opened or used.</summary>
public sealed class SessionClosedException(string message, Exception? inner = null) : IOException(message, inner);

/// <summary>An open that arrived at the agent: it must be accepted or refused, once.</summary>
public sealed class IncomingOpen
{
    private readonly MuxSession _session;
    private readonly MuxStream _stream;
    private int _decided;

    internal IncomingOpen(MuxSession session, MuxStream stream, TimeSpan deadline)
    {
        _session = session; _stream = stream; Deadline = deadline;
    }

    public string Host => _stream.Host;
    public int Port => _stream.Port;
    /// <summary>How long the opener waits for the answer.</summary>
    public TimeSpan Deadline { get; }
    public bool Decided => Volatile.Read(ref _decided) != 0;

    /// <summary>Tells the relay the stream is open and returns it.</summary>
    public async ValueTask<MuxStream> AcceptAsync()
    {
        if (Interlocked.Exchange(ref _decided, 1) != 0) throw new InvalidOperationException("The open was already answered.");
        await _session.SendFrameAsync(new Frame(FrameType.Opened, _stream.Id, ReadOnlyMemory<byte>.Empty), _session.Token).ConfigureAwait(false);
        return _stream;
    }

    public async ValueTask RefuseAsync(RefusalReason reason, string? detail = null)
    {
        if (Interlocked.Exchange(ref _decided, 1) != 0) throw new InvalidOperationException("The open was already answered.");
        _session.Forget(_stream.Id);
        await _session.SendFrameAsync(new Frame(FrameType.Refused, _stream.Id, Payloads.WithReason((byte)reason, detail)), _session.Token).ConfigureAwait(false);
    }
}

/// <summary>
/// One session of the protocol over an authenticated <see cref="IFrameTransport"/>: the multiplexer. Streams are opened by the relay and accepted by the agent
/// (<see cref="OnOpen"/>); each has a credit window in each direction, so a large download cannot starve a small call and a sender never gets ahead of its
/// receiver. The handshake (hello, proof) happens before a session is made (see <see cref="AgentHandshake"/> and <see cref="RelayHandshake"/>).
/// </summary>
public sealed class MuxSession : IAsyncDisposable
{
    private readonly IFrameTransport _transport;
    private readonly MuxRole _role;
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private readonly ConcurrentDictionary<uint, MuxStream> _streams = new();
    private readonly ConcurrentDictionary<uint, TaskCompletionSource<MuxStream>> _pending = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly TimeProvider _time;
    private long _lastReceived;
    private uint _nextId = 1;
    private int _started;
    private int _closed;
    private volatile bool _draining;
    private long _bytesIn;
    private long _bytesOut;
    private double _opensTokens;
    private long _opensRefilledAt;
    private long _lastRttTicks;

    public MuxSession(IFrameTransport transport, MuxRole role, MuxOptions? options = null)
    {
        _transport = transport;
        _role = role;
        Options = options ?? new MuxOptions();
        _time = Options.Time;
        _opensTokens = Math.Max(1, Options.OpensPerSecond);
        _opensRefilledAt = _time.GetTimestamp();
        _lastReceived = _time.GetTimestamp();
    }

    public MuxOptions Options { get; }
    internal CancellationToken Token => _cts.Token;
    public MuxRole Role => _role;

    /// <summary>The agent's handler for an open: it must accept or refuse it. A handler that throws or returns undecided refuses it.</summary>
    public Func<IncomingOpen, CancellationToken, Task>? OnOpen { get; set; }

    /// <summary>The peer asked to drain: no new streams are opened on this session, and it should reconnect after the time given.</summary>
    public event Action<GoAwayReason, TimeSpan>? GoAwayReceived;

    /// <summary>Completes when the session has ended. Never faults: <see cref="CloseReason"/> says why.</summary>
    public Task Completion { get; private set; } = Task.CompletedTask;

    public Exception? CloseReason { get; private set; }
    public GoAwayReason? PeerGoAway { get; private set; }
    public bool IsDraining => _draining || PeerGoAway is not null;
    public int OpenStreams => _streams.Count;
    public long BytesIn => Interlocked.Read(ref _bytesIn);
    public long BytesOut => Interlocked.Read(ref _bytesOut);
    public TimeSpan? RoundTrip => Interlocked.Read(ref _lastRttTicks) is var t and > 0 ? _time.GetElapsedTime(0, t) : null;

    /// <summary>Starts the read loop, the keepalive and the sweeper.</summary>
    public void Start()
    {
        if (Interlocked.Exchange(ref _started, 1) != 0) throw new InvalidOperationException("The session was already started.");
        Completion = Task.WhenAll(Task.Run(ReadLoopAsync), Task.Run(KeepAliveAsync), Task.Run(SweepAsync)).ContinueWith(_ => { }, TaskScheduler.Default);
    }

    /// <summary>The relay's side: asks the agent to open a stream and waits for the answer.</summary>
    /// <exception cref="StreamRefusedException">The agent refused (<see cref="StreamRefusedException.Reason"/> says why).</exception>
    /// <exception cref="StreamOpenTimeoutException">Nothing answered in <paramref name="timeout"/>.</exception>
    public async ValueTask<MuxStream> OpenAsync(string host, int port, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        if (_role != MuxRole.Relay) throw new InvalidOperationException("Only the relay opens streams.");
        if (IsDraining) throw new SessionClosedException("The session is draining.");
        if (Volatile.Read(ref _closed) != 0) throw new SessionClosedException("The session is closed.", CloseReason);

        uint id;
        lock (_pending) { id = _nextId; _nextId += 2; if (_nextId < id) throw new SessionClosedException("The session has used all its stream ids."); }
        var stream = new MuxStream(this, id, host, port);
        var tcs = new TaskCompletionSource<MuxStream>(TaskCreationOptions.RunContinuationsAsynchronously);
        _streams[id] = stream;
        _pending[id] = tcs;
        try
        {
            var message = new OpenMessage(host, port, (int)Math.Min(timeout.TotalMilliseconds, int.MaxValue));
            await SendFrameAsync(new Frame(FrameType.Open, id, ProtocolJson.Write(ProtocolJson.Default.OpenMessage, message)), cancellationToken).ConfigureAwait(false);
            // The agent waits `timeout` for its own connect; the relay waits a little longer so the agent's own refusal (`timeout`) wins the race.
            return await tcs.Task.WaitAsync(timeout + TimeSpan.FromSeconds(2), cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            await SafeResetAsync(id, ResetReason.Timeout).ConfigureAwait(false);
            throw new StreamOpenTimeoutException();
        }
        catch
        {
            if (!tcs.Task.IsCompletedSuccessfully) await SafeResetAsync(id, ResetReason.Closed).ConfigureAwait(false);
            throw;
        }
        finally { _pending.TryRemove(id, out _); }
    }

    /// <summary>Asks the peer to stop using this session: no new streams, reconnect after <paramref name="reconnectAfter"/>. Streams that are open keep going until they end.</summary>
    public async ValueTask GoAwayAsync(GoAwayReason reason, TimeSpan reconnectAfter)
    {
        _draining = true;
        try { await SendFrameAsync(new Frame(FrameType.GoAway, 0, Payloads.GoAway(reason, reconnectAfter)), CancellationToken.None).ConfigureAwait(false); }
        catch (Exception e) when (e is IOException or ObjectDisposedException or OperationCanceledException) { }
    }

    internal async ValueTask SendFrameAsync(Frame frame, CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _closed) != 0) throw new SessionClosedException("The session is closed.", CloseReason);
        try
        {
            await _sendLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                await _transport.SendAsync(frame, cancellationToken).ConfigureAwait(false);
                if (frame.Type == FrameType.Data) Interlocked.Add(ref _bytesOut, frame.Payload.Length);
            }
            finally { _sendLock.Release(); }
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception e)
        {
            await CloseAsync(e).ConfigureAwait(false);
            throw new SessionClosedException("The session ended while sending.", e);
        }
    }

    internal void Forget(uint id) => _streams.TryRemove(id, out _);

    internal async ValueTask SafeResetAsync(uint id, ResetReason reason, string? text = null)
    {
        if (_streams.TryRemove(id, out var stream)) stream.OnReset(new IOException($"The stream was aborted ({reason})."));
        try { await SendFrameAsync(new Frame(FrameType.Rst, id, Payloads.WithReason((byte)reason, text)), CancellationToken.None).ConfigureAwait(false); }
        catch (Exception e) when (e is IOException or ObjectDisposedException or OperationCanceledException) { }
    }

    private async Task ReadLoopAsync()
    {
        try
        {
            while (!_cts.IsCancellationRequested)
            {
                var frame = await _transport.ReceiveAsync(_cts.Token).ConfigureAwait(false);
                if (frame is null) break;
                Volatile.Write(ref _lastReceived, _time.GetTimestamp());
                await DispatchAsync(frame.Value).ConfigureAwait(false);
            }
            await CloseAsync(null).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { await CloseAsync(null).ConfigureAwait(false); }
        catch (Exception e) { await CloseAsync(e).ConfigureAwait(false); }
    }

    private async ValueTask DispatchAsync(Frame frame)
    {
        switch (frame.Type)
        {
            case FrameType.Open:
                await HandleOpenAsync(frame).ConfigureAwait(false);
                break;
            case FrameType.Opened:
                if (_pending.TryRemove(frame.StreamId, out var accepted) && _streams.TryGetValue(frame.StreamId, out var s)) accepted.TrySetResult(s);
                break;
            case FrameType.Refused:
                if (_pending.TryRemove(frame.StreamId, out var refused))
                {
                    _streams.TryRemove(frame.StreamId, out _);
                    var (reason, text) = Payloads.ReadReason(frame.Payload.Span);
                    refused.TrySetException(new StreamRefusedException((RefusalReason)reason, text));
                }
                break;
            case FrameType.Data:
                Interlocked.Add(ref _bytesIn, frame.Payload.Length);
                if (_streams.TryGetValue(frame.StreamId, out var d))
                {
                    if (!d.OnData(frame.Payload)) await SafeResetAsync(frame.StreamId, ResetReason.Protocol, "data beyond the credit").ConfigureAwait(false);
                }
                break;
            case FrameType.Window:
                if (_streams.TryGetValue(frame.StreamId, out var w)) w.OnWindow(Payloads.ReadWindow(frame.Payload.Span));
                break;
            case FrameType.Fin:
                if (_streams.TryGetValue(frame.StreamId, out var f)) f.OnFin();
                break;
            case FrameType.Rst:
                if (_streams.TryRemove(frame.StreamId, out var r))
                {
                    var (reason, text) = Payloads.ReadReason(frame.Payload.Span);
                    r.OnReset(new IOException($"The stream was reset by the peer ({(ResetReason)reason}{(text.Length > 0 ? ": " + text : "")})."));
                }
                if (_pending.TryRemove(frame.StreamId, out var p)) p.TrySetException(new StreamRefusedException(RefusalReason.Protocol, "reset while opening"));
                break;
            case FrameType.Ping:
                await SendFrameAsync(new Frame(FrameType.Pong, 0, frame.Payload), _cts.Token).ConfigureAwait(false);
                break;
            case FrameType.Pong:
                if (frame.Payload.Length == 8)
                {
                    var sent = BinaryPrimitives.ReadInt64BigEndian(frame.Payload.Span);
                    Interlocked.Exchange(ref _lastRttTicks, Math.Max(1, _time.GetTimestamp() - sent));
                }
                break;
            case FrameType.GoAway:
                var (why, after) = Payloads.ReadGoAway(frame.Payload.Span);
                PeerGoAway = why;
                GoAwayReceived?.Invoke(why, after);
                break;
            default:
                throw new ProtocolViolationException($"A {frame.Type} frame is not allowed in a session.");
        }
    }

    private async ValueTask HandleOpenAsync(Frame frame)
    {
        if (_role != MuxRole.Agent) throw new ProtocolViolationException("An agent may not open a stream.");
        if (frame.StreamId == 0 || frame.StreamId % 2 == 0 || _streams.ContainsKey(frame.StreamId)) throw new ProtocolViolationException("The relay used a stream id it may not.");

        var message = ProtocolJson.Read(ProtocolJson.Default.OpenMessage, frame.Payload);
        if (message.Port is < 1 or > 65535 || string.IsNullOrWhiteSpace(message.Host) || message.Host.Length > 255)
        {
            await SendFrameAsync(new Frame(FrameType.Refused, frame.StreamId, Payloads.WithReason((byte)RefusalReason.Protocol, "bad target")), _cts.Token).ConfigureAwait(false);
            return;
        }

        if (IsDraining || _streams.Count >= Options.MaxStreams || !TryTakeOpenToken())
        {
            await SendFrameAsync(new Frame(FrameType.Refused, frame.StreamId, Payloads.WithReason((byte)RefusalReason.Busy, null)), _cts.Token).ConfigureAwait(false);
            return;
        }

        var stream = new MuxStream(this, frame.StreamId, message.Host, message.Port);
        _streams[frame.StreamId] = stream;
        var open = new IncomingOpen(this, stream, TimeSpan.FromMilliseconds(Math.Clamp(message.DeadlineMs, 1000, 120_000)));
        var handler = OnOpen;
        _ = Task.Run(async () =>
        {
            try
            {
                if (handler is null) throw new InvalidOperationException("The session has no handler for opens.");
                await handler(open, _cts.Token).ConfigureAwait(false);
                if (!open.Decided) await open.RefuseAsync(RefusalReason.Protocol, "not handled").ConfigureAwait(false);
            }
            catch (Exception) when (!open.Decided)
            {
                try { await open.RefuseAsync(RefusalReason.Unreachable, "the agent failed").ConfigureAwait(false); } catch (Exception e) when (e is IOException or ObjectDisposedException) { }
            }
            catch (Exception e) when (e is IOException or ObjectDisposedException or OperationCanceledException) { }
        });
    }

    private bool TryTakeOpenToken()
    {
        lock (_pending)
        {
            var now = _time.GetTimestamp();
            var rate = Math.Max(0.1, Options.OpensPerSecond);
            _opensTokens = Math.Min(Math.Max(1, rate), _opensTokens + _time.GetElapsedTime(_opensRefilledAt, now).TotalSeconds * rate);
            _opensRefilledAt = now;
            if (_opensTokens < 1) return false;
            _opensTokens -= 1;
            return true;
        }
    }

    private async Task KeepAliveAsync()
    {
        using var timer = new PeriodicTimer(Options.PingInterval, _time);
        try
        {
            while (await timer.WaitForNextTickAsync(_cts.Token).ConfigureAwait(false))
            {
                var silence = _time.GetElapsedTime(Volatile.Read(ref _lastReceived));
                if (silence > Options.PingInterval * Options.MaxMissedPings)
                {
                    await CloseAsync(new TimeoutException("The peer sent nothing for too long.")).ConfigureAwait(false);
                    return;
                }
                var stamp = new byte[8];
                BinaryPrimitives.WriteInt64BigEndian(stamp, _time.GetTimestamp());
                await SendFrameAsync(new Frame(FrameType.Ping, 0, stamp), _cts.Token).ConfigureAwait(false);
            }
        }
        catch (Exception e) when (e is OperationCanceledException or IOException or ObjectDisposedException) { }
    }

    private async Task SweepAsync()
    {
        using var timer = new PeriodicTimer(Options.SweepInterval, _time);
        try
        {
            while (await timer.WaitForNextTickAsync(_cts.Token).ConfigureAwait(false))
            {
                var now = _time.GetTimestamp();
                foreach (var stream in _streams.Values)
                {
                    if (_time.GetElapsedTime(stream.LastActivity, now) > Options.IdleTimeout || _time.GetElapsedTime(stream.CreatedAt, now) > Options.MaxStreamAge)
                        await SafeResetAsync(stream.Id, ResetReason.Timeout, "idle or too old").ConfigureAwait(false);
                }
            }
        }
        catch (Exception e) when (e is OperationCanceledException or IOException or ObjectDisposedException) { }
    }

    internal long Now => _time.GetTimestamp();

    private async ValueTask CloseAsync(Exception? reason)
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0) return;
        CloseReason = reason;
        await _cts.CancelAsync().ConfigureAwait(false);
        var failure = new SessionClosedException("The session ended.", reason);
        foreach (var (_, pending) in _pending) pending.TrySetException(failure);
        foreach (var (_, stream) in _streams) stream.OnReset(failure);
        _streams.Clear();
        try { await _transport.DisposeAsync().ConfigureAwait(false); } catch (Exception e) when (e is IOException or ObjectDisposedException) { }
    }

    public async ValueTask DisposeAsync()
    {
        await CloseAsync(null).ConfigureAwait(false);
        try { await Completion.ConfigureAwait(false); } catch (Exception e) when (e is OperationCanceledException) { }
        _cts.Dispose();
    }
}

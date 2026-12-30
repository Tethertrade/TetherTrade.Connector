using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using TetherTrade.Connector.Protocol;

namespace TetherTrade.Connector.Agent;

/// <summary>An immutable view of the local file: what the agent was told, and the allowlist built from it.</summary>
internal sealed record ConfigSnapshot(AgentConfig Config, Allowlist Allowlist);

/// <summary>Reads the local file and reads it again when it changes (at most once a second). A file that does not parse leaves the last good one in force.</summary>
internal sealed class ConfigWatcher
{
    private readonly string? _path;
    private readonly IResolver _resolver;
    private readonly TimeProvider _time;
    private readonly object _gate = new();
    private ConfigSnapshot _snapshot;
    private DateTime _writtenAt;
    private long _checkedAt;

    public ConfigWatcher(string? path, IResolver resolver, TimeProvider? time = null, AgentConfig? fallback = null)
    {
        _path = path; _resolver = resolver; _time = time ?? TimeProvider.System;
        _snapshot = Build(path is not null && File.Exists(path) ? Load(path) : ApplyEnvironment(fallback ?? new AgentConfig()), resolver);
        _writtenAt = WrittenAt(path);
        _checkedAt = _time.GetTimestamp();
    }

    public ConfigSnapshot Snapshot()
    {
        lock (_gate)
        {
            if (_path is null || _time.GetElapsedTime(_checkedAt).TotalSeconds < 1) return _snapshot;
            _checkedAt = _time.GetTimestamp();
            try
            {
                var written = WrittenAt(_path);
                if (written == _writtenAt) return _snapshot;
                _snapshot = Build(File.Exists(_path) ? Load(_path) : ApplyEnvironment(new AgentConfig()), _resolver);
                _writtenAt = written;
                AgentLog.Info($"The configuration was read again: {_snapshot.Allowlist.Entries.Count} allowed target(s).");
            }
            catch (Exception e) when (e is FormatException or System.Text.Json.JsonException or IOException or UnauthorizedAccessException)
            {
                AgentLog.Warn($"The configuration was not read ({e.Message}); the last good one stays in force.");
                _writtenAt = WrittenAt(_path);
            }
            return _snapshot;
        }
    }

    /// <summary>When the file was written. For a link it is the file behind it that counts: Kubernetes shows a ConfigMap as links, and changing it leaves the link as it was.</summary>
    private static DateTime WrittenAt(string? path)
    {
        if (path is null || !File.Exists(path)) return default;
        return File.ResolveLinkTarget(path, returnFinalTarget: true)?.LastWriteTimeUtc ?? File.GetLastWriteTimeUtc(path);
    }

    public static AgentConfig Load(string path)
    {
        try { return ApplyEnvironment(System.Text.Json.JsonSerializer.Deserialize(File.ReadAllText(path), AgentJson.Default.AgentConfig) ?? new AgentConfig()); }
        catch (System.Text.Json.JsonException e) { throw new System.Text.Json.JsonException($"{path} is not valid: {e.Message}", e); }
    }

    /// <summary>Environment variables fill in what the file does not say (a container has no file to start with).</summary>
    public static AgentConfig ApplyEnvironment(AgentConfig config)
    {
        var relay = Environment.GetEnvironmentVariable("TT_CONNECTOR_RELAY");
        if (!string.IsNullOrWhiteSpace(relay)) config.Relay = relay;
        var state = Environment.GetEnvironmentVariable("TT_CONNECTOR_STATE");
        if (!string.IsNullOrWhiteSpace(state)) config.State = state;
        var confirm = Environment.GetEnvironmentVariable("TT_CONNECTOR_CONFIRM_ORGANIZATION");
        if (!string.IsNullOrWhiteSpace(confirm)) config.ConfirmOrganization = confirm;
        var allow = Environment.GetEnvironmentVariable("TT_CONNECTOR_ALLOW");
        if (!string.IsNullOrWhiteSpace(allow))
            foreach (var target in allow.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                if (!config.Allow.Any(a => a.Target == target)) config.Allow.Add(new AllowEntryConfig { Target = target });
        return config;
    }

    private static ConfigSnapshot Build(AgentConfig config, IResolver resolver) => new(config, Allowlist.Create(config.Allow, resolver));
}

/// <summary>Everything a session of the agent needs, made once after pairing.</summary>
internal sealed class AgentRuntime
{
    private AgentIdentity _identity = null!;
    private LeafProvider _leaf = null!;

    public required ConfigWatcher Config { get; init; }
    /// <summary>The identity key the agent proves itself with; replaced by <see cref="UseIdentity"/> when the platform has taken a new one.</summary>
    public required AgentIdentity Identity { get => Volatile.Read(ref _identity); init => _identity = value; }
    public required PairingRecord Pairing { get; init; }
    /// <summary>The TLS leaf of the sealed streams, signed by <see cref="Identity"/>.</summary>
    public required LeafProvider Leaf { get => Volatile.Read(ref _leaf); init => _leaf = value; }
    public required AuthorityStore Authorities { get; init; }
    public required IAuditLog Audit { get; init; }
    public TimeProvider Time { get; init; } = TimeProvider.System;
    /// <summary>Whether sealed streams use the TLS of <see cref="ManagedTlsStream"/> in the place of the system's: only macOS needs it (<see cref="AgentSeal"/>).</summary>
    public bool ManagedTls { get; init; } = OperatingSystem.IsMacOS();
    public TimeSpan ConnectTimeout { get; init; } = TimeSpan.FromSeconds(10);
    /// <summary>The state folder, for the key rotation (a new key is written there before it is offered). Null in a test that does not rotate.</summary>
    public AgentState? State { get; init; }
    /// <summary>How old the identity key may get before the agent rotates it by itself; <see cref="TimeSpan.Zero"/> turns that off. The configuration's <c>rotateKeyAfterDays</c>.</summary>
    public TimeSpan RotateKeyAfter { get; init; } = TimeSpan.FromDays(90);
    /// <summary>How often a connected agent looks at the age of its key.</summary>
    public TimeSpan RotationCheckEvery { get; init; } = TimeSpan.FromHours(1);
    /// <summary>How long the agent waits for the relay's answer to a new key before it leaves the key set aside for the next connection to settle.</summary>
    public TimeSpan RotationAnswerTimeout { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>
    /// From now on the agent proves itself with <paramref name="identity"/> and signs its streams' leaves with it. The leaf that is in use stays valid for the streams that hold it (48 hours at most) and is not used for
    /// a new one. The old identity is not disposed: a stream that is being opened may still be signing with it.
    /// </summary>
    public void UseIdentity(AgentIdentity identity)
    {
        Volatile.Write(ref _leaf, new LeafProvider(identity, Pairing.ConnectorId, Pairing.AgentId, Time));
        Volatile.Write(ref _identity, identity);
    }

    public SealServerOptions ServerOptions() => new()
    {
        Leaf = () => Leaf.Current,
        Authorities = () => Authorities.Trusted,
        ConnectorId = Pairing.ConnectorId,
        Time = Time,
    };
}

internal static class TargetDialer
{
    /// <summary>Connects to one of the addresses the allowlist checked (never to a name again), within <paramref name="timeout"/>.</summary>
    public static async Task<Socket> ConnectAsync(IReadOnlyList<IPAddress> addresses, int port, TimeSpan timeout, CancellationToken cancellationToken)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(timeout);
        SocketException? last = null;
        foreach (var address in addresses)
        {
            var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                await socket.ConnectAsync(new IPEndPoint(address, port), limit.Token).ConfigureAwait(false);
                return socket;
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                socket.Dispose();
                throw new TimeoutException("The target did not answer in time.");
            }
            catch (SocketException e) { socket.Dispose(); last = e; }
        }
        throw last ?? new SocketException((int)SocketError.HostUnreachable);
    }
}

/// <summary>What the agent does with one open: check the allowlist, connect, say yes, seal the stream, then carry bytes (or, for a target that injects, requests).</summary>
internal sealed class StreamHandler(AgentRuntime runtime)
{
    private static readonly TimeSpan GraceAfterRequest = TimeSpan.FromSeconds(5);

    public async Task HandleAsync(IncomingOpen open, CancellationToken cancellationToken)
    {
        var watch = Stopwatch.StartNew();
        var target = $"{open.Host}:{open.Port}";
        var snapshot = runtime.Config.Snapshot();

        var decision = await snapshot.Allowlist.EvaluateAsync(open.Host, open.Port, cancellationToken).ConfigureAwait(false);
        if (!decision.Allowed)
        {
            Audit(target, null, decision.Reason == RefusalReason.Dns ? "dns" : "denied", 0, 0, watch, null, decision.Detail);
            await open.RefuseAsync(decision.Reason).ConfigureAwait(false);
            return;
        }

        var entry = decision.Entry!;
        Socket socket;
        try
        {
            var timeout = TimeSpan.FromMilliseconds(Math.Min(runtime.ConnectTimeout.TotalMilliseconds, Math.Max(1000, open.Deadline.TotalMilliseconds - 500)));
            socket = await TargetDialer.ConnectAsync(decision.Addresses, open.Port, timeout, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            Audit(target, entry.Text, "timeout", 0, 0, watch, null, null);
            await open.RefuseAsync(RefusalReason.Timeout).ConfigureAwait(false);
            return;
        }
        catch (SocketException e)
        {
            Audit(target, entry.Text, "unreachable", 0, 0, watch, null, e.SocketErrorCode.ToString());
            await open.RefuseAsync(RefusalReason.Unreachable).ConfigureAwait(false);
            return;
        }

        var outcome = "closed";
        string? organization = null, detail = null;
        CountingStream? counted = null;
        MuxStream mux = null!;
        try
        {
            mux = await open.AcceptAsync().ConfigureAwait(false);
            var (sealedStream, org) = await AgentSeal.AcceptAsync(mux, runtime.ServerOptions(), runtime.ManagedTls, cancellationToken).ConfigureAwait(false);
            organization = org;
            await using (sealedStream.ConfigureAwait(false))
            {
                counted = new CountingStream(new NetworkStream(socket, ownsSocket: true));
                Stream targetStream = counted;
                if (entry.Config.Tls) targetStream = await TlsToTargetAsync(targetStream, open.Host, entry.Config, cancellationToken).ConfigureAwait(false);

                if (entry.Config.Inject is { } inject)
                {
                    var rule = new InjectRule(inject.Header, () => InjectRule.Resolve(inject.Value), entry.Config.Methods, entry.Config.Paths);
                    await HttpInjector.RunAsync(sealedStream, targetStream, rule, cancellationToken).ConfigureAwait(false);
                }
                else await PumpAsync(sealedStream, targetStream, cancellationToken).ConfigureAwait(false);
                await targetStream.DisposeAsync().ConfigureAwait(false);
                // Tell the worker the stream ended on purpose (TLS close_notify), so it reads a clean end and not an error.
                try { await AgentSeal.ShutdownAsync(sealedStream).ConfigureAwait(false); }
                catch (Exception e) when (e is IOException or ObjectDisposedException or InvalidOperationException)
                {
                    // The worker's side is already gone or the stream already shut down: the close_notify has nobody to reach, and the stream is disposed right after.
                }
            }
        }
        catch (SealedStreamException e)
        {
            outcome = "sealed-failed"; detail = e.InnerException?.GetType().Name;
            socket.Dispose();
            if (mux is not null) await mux.AbortAsync(ResetReason.Error).ConfigureAwait(false);
        }
        catch (Exception e) when (e is IOException or SocketException or System.Security.Authentication.AuthenticationException or FormatException or OperationCanceledException or ObjectDisposedException)
        {
            outcome = e is OperationCanceledException ? "cancelled" : "error"; detail = e.GetType().Name;
            socket.Dispose();
            if (mux is not null) await mux.AbortAsync(ResetReason.Error).ConfigureAwait(false);
        }
        finally
        {
            Audit(target, entry.Text, outcome, counted?.BytesWritten ?? 0, counted?.BytesRead ?? 0, watch, organization, detail);
        }
    }

    private static async Task PumpAsync(Stream sealedStream, Stream target, CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var up = CopyAsync(sealedStream, target, linked.Token);     // worker to target
        var down = CopyAsync(target, sealedStream, linked.Token);   // target to worker
        var first = await Task.WhenAny(up, down).ConfigureAwait(false);
        if (first == up)
        {
            // The worker has said all it will: let the target finish its answer, but not for long.
            await Task.WhenAny(down, Task.Delay(GraceAfterRequest, cancellationToken)).ConfigureAwait(false);
        }
        await linked.CancelAsync().ConfigureAwait(false);
        await Task.WhenAll(up, down).ConfigureAwait(false);
    }

    private static async Task CopyAsync(Stream from, Stream to, CancellationToken cancellationToken)
    {
        try
        {
            await from.CopyToAsync(to, 16 * 1024, cancellationToken).ConfigureAwait(false);
            await to.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception e) when (e is IOException or OperationCanceledException or ObjectDisposedException or SocketException)
        {
            // One side closed or the pump cancelled this direction: the copy simply ends, and the other direction and the audit entry say how the stream finished.
        }
    }

    private static async Task<Stream> TlsToTargetAsync(Stream stream, string host, AllowEntryConfig config, CancellationToken cancellationToken)
    {
        var ssl = new SslStream(stream, leaveInnerStreamOpen: false);
        var pin = config.TlsFingerprint?.Replace(":", "", StringComparison.Ordinal).Trim();
        await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
        {
            TargetHost = host,
            RemoteCertificateValidationCallback = pin is null
                ? null
                : (_, certificate, _, _) => certificate is not null && string.Equals(Convert.ToHexString(SHA256.HashData(certificate.GetRawCertData())), pin, StringComparison.OrdinalIgnoreCase),
        }, cancellationToken).ConfigureAwait(false);
        return ssl;
    }

    private void Audit(string target, string? entry, string outcome, long toTarget, long fromTarget, Stopwatch watch, string? organization, string? detail) =>
        runtime.Audit.Record(new AuditEntry(runtime.Time.GetUtcNow(), "stream", target, entry, outcome, toTarget, fromTarget, watch.Elapsed.TotalMilliseconds, organization, detail));
}

/// <summary>Counts the bytes that pass (for the audit log); never looks at them.</summary>
internal sealed class CountingStream(Stream inner) : Stream
{
    private long _read;
    private long _written;
    public long BytesRead => Interlocked.Read(ref _read);
    public long BytesWritten => Interlocked.Read(ref _written);

    public override bool CanRead => inner.CanRead;
    public override bool CanSeek => false;
    public override bool CanWrite => inner.CanWrite;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() => inner.Flush();
    public override Task FlushAsync(CancellationToken cancellationToken) => inner.FlushAsync(cancellationToken);
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override int Read(byte[] buffer, int offset, int count) { var n = inner.Read(buffer, offset, count); Interlocked.Add(ref _read, n); return n; }
    public override void Write(byte[] buffer, int offset, int count) { inner.Write(buffer, offset, count); Interlocked.Add(ref _written, count); }
    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) { var n = await inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false); Interlocked.Add(ref _read, n); return n; }
    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) { await inner.WriteAsync(buffer, cancellationToken).ConfigureAwait(false); Interlocked.Add(ref _written, buffer.Length); }
    protected override void Dispose(bool disposing)
    {
        if (disposing) inner.Dispose();
        base.Dispose(disposing);
    }
    public override ValueTask DisposeAsync() => inner.DisposeAsync();
}

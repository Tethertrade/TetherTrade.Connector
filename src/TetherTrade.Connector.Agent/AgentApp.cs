using System.Net;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using TetherTrade.Connector.Protocol;

namespace TetherTrade.Connector.Agent;

/// <summary>Pairing: trades a one-use code for a connector, an agent id and the platform's authority certificates. The agent keeps the certificates and shows their fingerprint.</summary>
internal static class Pairing
{
    public static string Version =>
        typeof(Pairing).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion?.Split('+')[0] ?? "0.0.0";

    public static string Os => RuntimeInformation.OSDescription.Length > 60 ? RuntimeInformation.OSDescription[..60] : RuntimeInformation.OSDescription;
    public static string Arch => RuntimeInformation.OSArchitecture.ToString().ToLowerInvariant();

    public static Uri PairUri(string relay) => new(new Uri(NormalizeHttp(relay)), "/v1/pair");
    public static Uri SessionUri(string relay) => new(new Uri(NormalizeWs(relay)), "/v1/agent");

    internal static string NormalizeHttp(string relay)
    {
        if (relay.StartsWith("wss://", StringComparison.OrdinalIgnoreCase)) return "https://" + relay[6..];
        if (relay.StartsWith("ws://", StringComparison.OrdinalIgnoreCase)) return "http://" + relay[5..];
        return relay;
    }

    internal static string NormalizeWs(string relay)
    {
        if (relay.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) return "wss://" + relay[8..];
        if (relay.StartsWith("http://", StringComparison.OrdinalIgnoreCase)) return "ws://" + relay[7..];
        return relay;
    }

    public static async Task<PairingRecord> PairAsync(HttpClient http, string relay, string code, AgentIdentity identity, string? confirmOrganization, CancellationToken cancellationToken)
    {
        var request = new PairRequest(code.Trim(), Convert.ToBase64String(identity.Certificate.RawData), Dns.GetHostName(), Version, Os, Arch);
        using var response = await http.PostAsJsonAsync(PairUri(relay), request, ProtocolJson.Default.PairRequest, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException(response.StatusCode == HttpStatusCode.TooManyRequests
                ? "The relay asked the agent to wait: too many pairing attempts."
                : $"The relay did not accept the code ({(int)response.StatusCode}). The code is used once, expires after 30 minutes, and is burnt after five wrong tries: make a new one in the Portal.");

        var paired = await response.Content.ReadFromJsonAsync(ProtocolJson.Default.PairResponse, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException("The relay's answer to the pairing was empty.");
        if (string.IsNullOrWhiteSpace(paired.ConnectorId) || string.IsNullOrWhiteSpace(paired.AgentId) || paired.AuthorityCertificates.Length == 0)
            throw new InvalidOperationException("The relay's answer to the pairing is incomplete.");

        var authorities = new List<string>();
        foreach (var text in paired.AuthorityCertificates)
        {
            using var certificate = CertificateFactory.Load(text);
            authorities.Add(Convert.ToBase64String(certificate.RawData));
        }
        using var first = CertificateFactory.Load(authorities[0]);
        return new PairingRecord
        {
            Relay = relay,
            ConnectorId = paired.ConnectorId,
            AgentId = paired.AgentId,
            OrganizationName = paired.OrganizationName,
            Authorities = authorities,
            AuthorityFingerprint = Fingerprint.Of(first),
            Confirmed = confirmOrganization is not null && string.Equals(confirmOrganization.Trim(), paired.OrganizationName.Trim(), StringComparison.OrdinalIgnoreCase),
        };
    }
}

/// <summary>Keeps one session of the agent connected: dials the relay, proves who it is, serves the opens, and starts again (with a growing, jittered wait) when it ends.</summary>
internal sealed class AgentRunner(AgentRuntime runtime, Func<CancellationToken, ValueTask<IFrameTransport>> connect)
{
    private readonly StreamHandler _handler = new(runtime);
    private AgentIdentity? _candidate;   // a key that was offered to the platform whose answer never arrived: tried at the next connection when the current one is refused

    /// <summary>Called when a session starts (the tests look at it).</summary>
    public Action<MuxSession, Welcome>? SessionStarted { get; set; }
    public int Sessions { get; private set; }
    public GoAwayReason? LastRefusal { get; private set; }
    /// <summary>The key rotation of the session that is running (null between sessions); the tests look at it.</summary>
    public KeyRotator? Rotator { get; private set; }

    public static Func<CancellationToken, ValueTask<IFrameTransport>> WebSocketConnector(string relay) => async cancellationToken =>
    {
        var socket = new ClientWebSocket();
        socket.Options.AddSubProtocol(WebSocketFrameTransport.Subprotocol);
        try { await socket.ConnectAsync(Pairing.SessionUri(relay), cancellationToken).ConfigureAwait(false); }
        catch { socket.Dispose(); throw; }
        return new WebSocketFrameTransport(socket);
    };

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        var wait = 1.0;
        while (!cancellationToken.IsCancellationRequested)
        {
            var started = runtime.Time.GetTimestamp();
            try
            {
                await RunSessionAsync(cancellationToken).ConfigureAwait(false);
                if (runtime.Time.GetElapsedTime(started) > TimeSpan.FromSeconds(30)) wait = 1;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { break; }
            catch (HandshakeRefusedException e)
            {
                LastRefusal = e.Reason;
                AgentLog.Warn($"The relay turned this agent away: {e.Reason}.");
                if (e.Reason is GoAwayReason.Revoked) { AgentLog.Error("This agent was revoked. Pair it again to use it."); break; }
                if (e.Reason is GoAwayReason.Unknown && SettlePendingKey()) { wait = 1; continue; }   // the platform may have the key that was offered before the connection broke: try it at once
                wait = Math.Max(wait, e.RetryAfter.TotalSeconds);
            }
            catch (Exception e) when (e is IOException or WebSocketException or HttpRequestException or TimeoutException or TetherTrade.Connector.Protocol.ProtocolViolationException)
            {
                AgentLog.Warn($"The session ended: {e.Message}");
            }

            var delay = TimeSpan.FromSeconds(Random.Shared.NextDouble() * wait);   // full jitter: a relay deploy does not bring every agent back in the same second
            wait = Math.Min(60, wait * 2);
            try { await Task.Delay(delay, runtime.Time, cancellationToken).ConfigureAwait(false); } catch (OperationCanceledException) { break; }
        }
    }

    /// <summary>
    /// The current key was refused as unknown. When a new key was offered and its answer never arrived, the platform may have taken it: the next connection proves itself with that key, and if it is welcome the key
    /// is the identity from then on. A pending key that is refused too was never taken and is forgotten. Returns whether there is a key to try now.
    /// </summary>
    private bool SettlePendingKey()
    {
        var state = runtime.State;
        if (state is null) return false;
        if (_candidate is not null)
        {
            _candidate.Dispose();   // refused as well: the platform never took it
            _candidate = null;
            state.DiscardPendingIdentity();
            return false;
        }
        try { _candidate = state.LoadPendingIdentity(); }
        catch (Exception e) when (e is IOException or System.Security.Cryptography.CryptographicException) { AgentLog.Warn($"A key that was set aside could not be read: {e.Message}"); state.DiscardPendingIdentity(); }
        if (_candidate is not null) AgentLog.Info("The key this agent holds is refused; it tries the new key it set aside before the last connection broke.");
        return _candidate is not null;
    }

    private async Task RunSessionAsync(CancellationToken cancellationToken)
    {
        var snapshot = runtime.Config.Snapshot();
        _ = runtime.Leaf.Current;   // made now, not while the first stream waits for its handshake: on a Mac that takes a while
        var transport = await connect(cancellationToken).ConfigureAwait(false);
        var hello = new Hello(
            [AgentHandshake.Protocol], runtime.Pairing.ConnectorId, runtime.Pairing.AgentId, Pairing.Version, Pairing.Os, Pairing.Arch, Dns.GetHostName(),
            [.. snapshot.Allowlist.Entries.Select(e => e.Text)], new AgentLimits(snapshot.Config.MaxStreams, snapshot.Config.OpensPerSecond), runtime.Pairing.AuthorityFingerprint,
            runtime.State is null ? null : [AgentFeatures.RotateKey]);

        Welcome welcome;
        var identity = _candidate ?? runtime.Identity;
        try { welcome = await AgentHandshake.RunAsync(transport, identity, hello, cancellationToken).ConfigureAwait(false); }
        catch { await transport.DisposeAsync().ConfigureAwait(false); throw; }

        if (_candidate is not null)
        {
            // The platform has the key that was offered: it is the identity now (the old one was refused).
            runtime.State!.PromotePendingIdentity();
            runtime.UseIdentity(_candidate);
            _candidate = null;
            AgentLog.Info("The new key was taken by the platform before the last connection broke: it is the identity from now on.");
        }
        else if (runtime.State is { HasPendingIdentity: true } pending)
        {
            pending.DiscardPendingIdentity();   // a key that was offered and never taken (the old one is welcome): forgotten
        }

        var added = runtime.Authorities.AddSigned(welcome.Authorities, runtime.Time);
        if (added.Count > 0) AgentLog.Info($"{added.Count} new authority certificate(s) accepted: signed by one this agent already trusts.");
        if (!string.IsNullOrWhiteSpace(welcome.Message)) AgentLog.Warn($"The relay says: {welcome.Message}");

        var options = new MuxOptions
        {
            InitialWindow = welcome.InitialWindow,
            MaxFrame = Math.Min(welcome.MaxFrame, Frame.MaxPayload),
            PingInterval = TimeSpan.FromMilliseconds(Math.Clamp(welcome.PingIntervalMs, 1000, 120_000)),
            // The agent's own file is the ceiling; the plan can lower it, never raise it.
            MaxStreams = Math.Min(snapshot.Config.MaxStreams, welcome.Limits.MaxStreams > 0 ? welcome.Limits.MaxStreams : int.MaxValue),
            OpensPerSecond = Math.Min(snapshot.Config.OpensPerSecond, welcome.Limits.OpensPerSecond > 0 ? welcome.Limits.OpensPerSecond : double.MaxValue),
            Time = runtime.Time,
        };
        var session = new MuxSession(transport, MuxRole.Agent, options) { OnOpen = _handler.HandleAsync };
        var rotator = new KeyRotator(runtime, session, welcome);
        using var sessionEnded = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        session.OnRotateRequest = request => rotator.OnRequestAsync(request, sessionEnded.Token);
        session.OnRotateResult = rotator.OnAnswer;
        session.GoAwayReceived += (reason, after) =>
        {
            AgentLog.Info($"The relay asked this agent to reconnect ({reason}) in {after.TotalSeconds:0}s.");
            // A session that is over for good (revoked, replaced by another of this agent, the plan, an update) is closed at once: the relay waits a moment for it, so that the reason is read, and then cuts it.
            if (reason is GoAwayReason.Revoked or GoAwayReason.Takeover or GoAwayReason.Plan or GoAwayReason.UpdateRequired)
                _ = Task.Run(async () =>
                {
                    try { await session.DisposeAsync().ConfigureAwait(false); }
                    catch (Exception e) when (e is IOException or ObjectDisposedException)
                    {
                        // The connection is already broken or the session already disposed: it is over either way, and the run loop reconnects.
                    }
                }, CancellationToken.None);
        };
        session.Start();
        Sessions++;
        Rotator = rotator;
        AgentLog.Info("Connected to the relay.");
        SessionStarted?.Invoke(session, welcome);
        var schedule = rotator.RunScheduleAsync(sessionEnded.Token);

        using var registration = cancellationToken.Register(() => _ = session.GoAwayAsync(GoAwayReason.Shutdown, TimeSpan.Zero).AsTask().ContinueWith(_ => session.DisposeAsync(), TaskScheduler.Default));
        await session.Completion.ConfigureAwait(false);
        await sessionEnded.CancelAsync().ConfigureAwait(false);
        await schedule.ConfigureAwait(false);
        await session.DisposeAsync().ConfigureAwait(false);
        if (session.PeerGoAway is GoAwayReason.Revoked) throw new HandshakeRefusedException(GoAwayReason.Revoked, TimeSpan.Zero);
        if (session.PeerGoAway is GoAwayReason.Takeover) AgentLog.Warn("Another process used this agent's identity: a copy of this machine's state is running somewhere.");
    }
}

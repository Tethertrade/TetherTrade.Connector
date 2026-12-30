using System.Collections.Concurrent;
using System.Net.Security;
using System.Text;
using TetherTrade.Connector.Agent;
using TetherTrade.Connector.Protocol;

namespace TetherTrade.Connector.Tests;

/// <summary>
/// The whole agent against a fake relay and a fake worker, over memory: pairing is already done (the state is made by hand), the handshake is real, the sessions are
/// real, the streams are sealed with real certificates, and the targets are real TCP servers on this machine.
/// </summary>
internal sealed class Harness : IAsyncDisposable
{
    public readonly Kit.Platform Platform = new();
    public readonly AgentIdentity Identity = AgentIdentity.Create("agent one");
    public readonly MemoryAuditLog Audit = new();
    public readonly ConcurrentQueue<MuxSession> RelaySessions = new();
    public readonly AgentRuntime Runtime;
    public readonly AgentRunner Runner;
    public readonly CancellationTokenSource Stop = new();
    public Task Running = Task.CompletedTask;
    public bool Revoked;

    public Harness(AgentConfig config, ConfigWatcher? watcher = null)
    {
        var pairing = new PairingRecord
        {
            Relay = "https://relay.test", ConnectorId = "c-1", AgentId = "a-1", OrganizationName = "Acme", Confirmed = true,
            Authorities = [Convert.ToBase64String(Platform.Authority.RawData)], AuthorityFingerprint = Fingerprint.Of(Platform.Authority),
        };
        Runtime = new AgentRuntime
        {
            Config = watcher ?? new ConfigWatcher(null, new DnsResolver(), fallback: config),
            Identity = Identity,
            Pairing = pairing,
            Leaf = new LeafProvider(Identity, "c-1", "a-1"),
            Authorities = new AuthorityStore(pairing.Authorities),
            Audit = Audit,
        };
        Runner = new AgentRunner(Runtime, ConnectAsync);
    }

    /// <summary>The relay's half of a new session: the handshake against this agent's record, and a session on the transport when it passed.</summary>
    public async Task<MuxSession?> AcceptAsync(IFrameTransport relaySide)
    {
        var directory = new Directory(AgentRecord.FromCertificate("c-1", "a-1", "org-1", Identity.Certificate, Revoked));
        var accepted = await RelayHandshake.AcceptAsync(relaySide, "relay-1", directory,
            (_, _) => ValueTask.FromResult(WelcomeDecision.Accept(new Welcome("s", 1, 1, 256 * 1024, Frame.MaxPayload, 25_000, new SessionLimits(64, 20, 0), [], null))));
        if (accepted is null) return null;
        var session = new MuxSession(relaySide, MuxRole.Relay, new MuxOptions());
        session.Start();
        RelaySessions.Enqueue(session);
        return session;
    }

    private ValueTask<IFrameTransport> ConnectAsync(CancellationToken cancellationToken)
    {
        var (relaySide, agentSide) = InMemoryFrameTransport.CreatePair();
        _ = Task.Run(() => AcceptAsync(relaySide), CancellationToken.None);
        return ValueTask.FromResult<IFrameTransport>(agentSide);
    }

    private sealed class Directory(AgentRecord record) : IAgentDirectory
    {
        public ValueTask<AgentRecord?> FindAsync(string connectorId, string agentId, CancellationToken cancellationToken) => ValueTask.FromResult<AgentRecord?>(record);
    }

    public Harness Start()
    {
        Running = Task.Run(() => Runner.RunAsync(Stop.Token), CancellationToken.None);
        return this;
    }

    /// <summary>The relay's session, once the agent has connected (the newest).</summary>
    public async Task<MuxSession> RelayAsync(int sessionNumber = 1)
    {
        var deadline = DateTime.UtcNow + Kit.Wait;
        while (DateTime.UtcNow < deadline)
        {
            if (RelaySessions.Count >= sessionNumber) return RelaySessions.ToArray()[sessionNumber - 1];
            await Task.Delay(20, CancellationToken.None);
        }
        throw new TimeoutException("The agent did not connect.");
    }

    /// <summary>What a worker does: open a stream to a target through the relay, then seal it with its certificate.</summary>
    public async Task<SslStream> WorkerAsync(string host, int port, MuxSession? relay = null, System.Security.Cryptography.X509Certificates.X509Certificate2? certificate = null)
    {
        relay ??= await RelayAsync();
        var raw = await relay.OpenAsync(host, port, TimeSpan.FromSeconds(5), Kit.Timeout());
        return await SealedStream.ConnectAsync(raw, new SealClientOptions
        {
            WorkerCertificate = certificate ?? Platform.Worker, AgentIdentityPublicKey = Identity.Certificate.PublicKey.ExportSubjectPublicKeyInfo(), ConnectorId = "c-1", AgentId = "a-1",
        }, Kit.Timeout());
    }

    public async Task<AuditEntry> AuditAsync(Func<AuditEntry, bool> match)
    {
        var deadline = DateTime.UtcNow + Kit.Wait;
        while (DateTime.UtcNow < deadline)
        {
            var found = Audit.Entries.FirstOrDefault(match);
            if (found is not null) return found;
            await Task.Delay(20, CancellationToken.None);
        }
        throw new TimeoutException("The audit log never said it. It said: " + string.Join("; ", Audit.Entries.Select(e => $"{e.Target} {e.Outcome}")));
    }

    public async ValueTask DisposeAsync()
    {
        await Stop.CancelAsync();
        try { await Running.WaitAsync(TimeSpan.FromSeconds(10), CancellationToken.None); } catch (Exception e) when (e is TimeoutException or OperationCanceledException) { }
        foreach (var s in RelaySessions) await s.DisposeAsync();
        Platform.Dispose();
        Identity.Dispose();
        Stop.Dispose();
    }
}

[Collection("environment")]
public class AgentEndToEndTests
{
    private static AgentConfig Allow(params string[] targets) => new() { Allow = [.. targets.Select(t => new AllowEntryConfig { Target = t })] };

    [Fact]
    public async Task A_worker_reaches_an_allowed_target_through_a_sealed_stream_and_the_agent_records_it()
    {
        using var echo = Kit.TcpServer.Echo();
        await using var harness = new Harness(Allow($"127.0.0.1:{echo.Port}")).Start();

        var data = Kit.RandomBytes(100_000);
        await using (var stream = await harness.WorkerAsync("127.0.0.1", echo.Port))
        {
            await stream.WriteAsync(data, Kit.Timeout());
            Assert.Equal(data, await Kit.ReadExactlyAsync(stream, data.Length, Kit.Timeout()));
        }

        var entry = await harness.AuditAsync(e => e.Outcome == "closed");
        Assert.Equal($"127.0.0.1:{echo.Port}", entry.Target);
        Assert.Equal("org-1", entry.Organization);          // from the worker's certificate: the call acted for this organization
        Assert.Equal(data.Length, entry.BytesToTarget);
        Assert.Equal(data.Length, entry.BytesFromTarget);
    }

    [Fact]
    public async Task A_target_that_is_not_allowed_is_refused_and_recorded_and_never_connected_to()
    {
        using var echo = Kit.TcpServer.Echo();
        await using var harness = new Harness(Allow("127.0.0.1:1")).Start();   // the echo server's port is not in the list

        var relay = await harness.RelayAsync();
        var refused = await Assert.ThrowsAsync<StreamRefusedException>(async () => await relay.OpenAsync("127.0.0.1", echo.Port, TimeSpan.FromSeconds(5), Kit.Timeout()));
        Assert.Equal(RefusalReason.Denied, refused.Reason);
        var entry = await harness.AuditAsync(e => e.Outcome == "denied");
        Assert.Equal($"127.0.0.1:{echo.Port}", entry.Target);
        Assert.Equal(0, echo.Connections);
    }

    [Fact]
    public async Task An_empty_allowlist_reaches_nothing()
    {
        using var echo = Kit.TcpServer.Echo();
        await using var harness = new Harness(new AgentConfig()).Start();
        var relay = await harness.RelayAsync();
        var refused = await Assert.ThrowsAsync<StreamRefusedException>(async () => await relay.OpenAsync("127.0.0.1", echo.Port, TimeSpan.FromSeconds(5), Kit.Timeout()));
        Assert.Equal(RefusalReason.Denied, refused.Reason);
        Assert.Equal(0, echo.Connections);
    }

    [Fact]
    public async Task An_allowed_target_that_nobody_listens_at_is_unreachable()
    {
        int port;
        using (var temporary = Kit.TcpServer.Echo()) port = temporary.Port;   // freed again
        await using var harness = new Harness(Allow($"127.0.0.1:{port}")).Start();
        var relay = await harness.RelayAsync();
        var refused = await Assert.ThrowsAsync<StreamRefusedException>(async () => await relay.OpenAsync("127.0.0.1", port, TimeSpan.FromSeconds(5), Kit.Timeout()));
        Assert.Equal(RefusalReason.Unreachable, refused.Reason);
        await harness.AuditAsync(e => e.Outcome == "unreachable");
    }

    [Fact]
    public async Task A_worker_with_a_certificate_the_agent_does_not_trust_gets_nothing_and_the_target_is_closed()
    {
        using var echo = Kit.TcpServer.Echo();
        using var rogue = new Kit.Platform();
        await using var harness = new Harness(Allow($"127.0.0.1:{echo.Port}")).Start();

        // TLS 1.3 lets the worker's side finish first; the agent still ends the stream and no byte reaches the system.
        try
        {
            await using var stream = await harness.WorkerAsync("127.0.0.1", echo.Port, certificate: rogue.Worker);
            await stream.WriteAsync(new byte[] { 1, 2, 3 }, Kit.Timeout());
            Assert.Equal(0, await stream.ReadAsync(new byte[1], Kit.Timeout()));
        }
        catch (Exception e) when (e is IOException or SealedStreamException or System.Security.Authentication.AuthenticationException) { }
        var entry = await harness.AuditAsync(e => e.Outcome == "sealed-failed");
        Assert.Equal(0, entry.BytesToTarget);               // not one byte reached the system
    }

    [Fact]
    public async Task Several_streams_run_at_once()
    {
        using var echo = Kit.TcpServer.Echo();
        await using var harness = new Harness(Allow($"127.0.0.1:{echo.Port}")).Start();
        var relay = await harness.RelayAsync();

        var tasks = Enumerable.Range(0, 8).Select(async i =>
        {
            await using var stream = await harness.WorkerAsync("127.0.0.1", echo.Port, relay);
            var data = Kit.RandomBytes(20_000 + i);
            await stream.WriteAsync(data, Kit.Timeout());
            Assert.Equal(data, await Kit.ReadExactlyAsync(stream, data.Length, Kit.Timeout()));
        }).ToArray();
        await Task.WhenAll(tasks);
        Assert.Equal(8, echo.Connections);
    }

    [Fact]
    public async Task The_customer_changing_the_file_changes_what_the_next_open_may_reach()
    {
        using var folder = new TempFolder();
        using var echo = Kit.TcpServer.Echo();
        var path = folder.File("connector.json");
        await File.WriteAllTextAsync(path, $$"""{ "allow": ["127.0.0.1:{{echo.Port}}"] }""");
        var time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider();
        await using var harness = new Harness(new AgentConfig(), new ConfigWatcher(path, new DnsResolver(), time)).Start();
        var relay = await harness.RelayAsync();

        await using (var stream = await harness.WorkerAsync("127.0.0.1", echo.Port, relay)) { await stream.WriteAsync(new byte[1], Kit.Timeout()); await stream.ReadExactlyAsync(new byte[1], Kit.Timeout()); }

        await File.WriteAllTextAsync(path, """{ "allow": [] }""");
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(5));
        time.Advance(TimeSpan.FromSeconds(2));
        var refused = await Assert.ThrowsAsync<StreamRefusedException>(async () => await relay.OpenAsync("127.0.0.1", echo.Port, TimeSpan.FromSeconds(5), Kit.Timeout()));
        Assert.Equal(RefusalReason.Denied, refused.Reason);
    }

    [Fact]
    public async Task An_agent_that_holds_the_credential_adds_it_and_the_worker_never_knew_it()
    {
        var seen = new ConcurrentQueue<string>();
        using var system = new Kit.TcpServer(async (stream, token) =>
        {
            var head = new StringBuilder();
            var one = new byte[1];
            while (!head.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal) && await stream.ReadAsync(one, token) > 0) head.Append((char)one[0]);
            seen.Enqueue(head.ToString());
            await stream.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: 2\r\nConnection: close\r\n\r\nok"), token);
        });
        Environment.SetEnvironmentVariable("TT_TEST_E2E_TOKEN", "the-agents-own-token");
        try
        {
            var config = new AgentConfig
            {
                Allow = [new AllowEntryConfig { Target = $"127.0.0.1:{system.Port}", Inject = new InjectConfig { Header = "Authorization", Value = "Bearer ${env:TT_TEST_E2E_TOKEN}" }, Paths = ["/api/*"] }],
            };
            await using var harness = new Harness(config).Start();

            await using var stream = await harness.WorkerAsync("127.0.0.1", system.Port);
            // The worker only has a placeholder (the Vault holds nothing real in this mode).
            await stream.WriteAsync(Encoding.ASCII.GetBytes("GET /api/states HTTP/1.1\r\nHost: ha\r\nAuthorization: Bearer placeholder\r\nConnection: close\r\n\r\n"), Kit.Timeout());
            var response = await Kit.ReadToEndAsync(stream, Kit.Timeout());

            Assert.EndsWith("ok", response);
            Assert.True(seen.TryDequeue(out var forwarded));
            Assert.Contains("Authorization: Bearer the-agents-own-token", forwarded);
            Assert.DoesNotContain("placeholder", forwarded);
            Assert.DoesNotContain("the-agents-own-token", response);
            var entry = await harness.AuditAsync(e => e.Target == $"127.0.0.1:{system.Port}" && e.Outcome == "closed");
            Assert.DoesNotContain("the-agents-own-token", System.Text.Json.JsonSerializer.Serialize(entry, AuditJson.Default.AuditEntry));
        }
        finally { Environment.SetEnvironmentVariable("TT_TEST_E2E_TOKEN", null); }
    }

    [Fact]
    public async Task The_agent_connects_again_by_itself_when_the_session_ends()
    {
        await using var harness = new Harness(new AgentConfig()).Start();
        var first = await harness.RelayAsync();
        Assert.Equal(1, harness.Runner.Sessions);

        await first.DisposeAsync();                         // the relay was deployed, the network dropped
        var second = await harness.RelayAsync(2);
        Assert.NotSame(first, second);
        Assert.Equal(2, harness.Runner.Sessions);
    }

    [Fact]
    public async Task A_relay_that_says_drain_makes_the_agent_reconnect_and_the_open_streams_finish()
    {
        using var echo = Kit.TcpServer.Echo();
        await using var harness = new Harness(Allow($"127.0.0.1:{echo.Port}")).Start();
        var relay = await harness.RelayAsync();
        await using var stream = await harness.WorkerAsync("127.0.0.1", echo.Port, relay);

        await relay.GoAwayAsync(GoAwayReason.Drain, TimeSpan.FromSeconds(1));
        await Task.Delay(200);
        await Assert.ThrowsAsync<SessionClosedException>(async () => await relay.OpenAsync("127.0.0.1", echo.Port, TimeSpan.FromSeconds(5), Kit.Timeout()));

        var data = Kit.RandomBytes(500);                    // the stream that was open still works
        await stream.WriteAsync(data, Kit.Timeout());
        Assert.Equal(data, await Kit.ReadExactlyAsync(stream, data.Length, Kit.Timeout()));
    }

    [Fact]
    public async Task A_revoked_agent_stops_for_good_instead_of_knocking_again()
    {
        await using var harness = new Harness(new AgentConfig()) { Revoked = true };
        harness.Start();
        await harness.Running.WaitAsync(Kit.Wait);          // RunAsync returned: it did not loop
        Assert.Equal(GoAwayReason.Revoked, harness.Runner.LastRefusal);
        Assert.Equal(0, harness.Runner.Sessions);
    }
}

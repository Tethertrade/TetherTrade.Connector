using TetherTrade.Connector.Agent;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Extensions.Time.Testing;
using TetherTrade.Connector.Protocol;

namespace TetherTrade.Connector.Tests;

public class CertificateTests : IDisposable
{
    private readonly Kit.Platform _platform = new();
    private readonly AgentIdentity _identity = AgentIdentity.Create("agent one");

    public void Dispose()
    {
        _platform.Dispose();
        _identity.Dispose();
        GC.SuppressFinalize(this);
    }

    // The platform keeps only an agent's public key (the Vault's record), so that key alone must be enough to check a leaf, and a leaf that is signed by anything else must fail.
    [Fact]
    public void A_leaf_is_checked_against_the_identity_public_key_alone()
    {
        using var leaf = CertificateFactory.IssueAgentLeaf(_identity.Certificate, "c-1", "a-1");
        var key = _identity.Certificate.PublicKey.ExportSubjectPublicKeyInfo();
        Assert.True(CertificateTrust.AgentLeafIsTrusted(leaf, key, "c-1", "a-1"));

        using var other = AgentIdentity.Create("agent two");
        Assert.False(CertificateTrust.AgentLeafIsTrusted(leaf, other.Certificate.PublicKey.ExportSubjectPublicKeyInfo(), "c-1", "a-1"));   // signed by another key
        Assert.False(CertificateTrust.AgentLeafIsTrusted(leaf, key.AsSpan(..^1), "c-1", "a-1"));                                           // a key that is not a key
        Assert.False(CertificateTrust.AgentLeafIsTrusted(leaf, [], "c-1", "a-1"));
    }

    [Fact]
    public void A_leaf_with_its_signature_changed_or_its_name_changed_is_not_trusted()
    {
        using var leaf = CertificateFactory.IssueAgentLeaf(_identity.Certificate, "c-1", "a-1");
        var key = _identity.Certificate.PublicKey.ExportSubjectPublicKeyInfo();
        var raw = leaf.RawData;

        var flipped = (byte[])raw.Clone();
        flipped[^3] ^= 0x01;   // inside the signature value
        using (var broken = X509CertificateLoader.LoadCertificate(flipped)) Assert.False(CertificateTrust.AgentLeafIsTrusted(broken, key, "c-1", "a-1"));

        var renamed = (byte[])raw.Clone();
        var name = System.Text.Encoding.ASCII.GetBytes("urn:tt-connector:c-1:a-1");
        var at = renamed.AsSpan().IndexOf(name);
        Assert.True(at > 0);
        renamed[at + name.Length - 1] = (byte)'2';   // a-2 now, signature untouched: the signature no longer covers what the certificate says
        using (var forged = X509CertificateLoader.LoadCertificate(renamed)) Assert.False(CertificateTrust.AgentLeafIsTrusted(forged, key, "c-1", "a-2"));
    }

    [Fact]
    public void A_certificate_that_is_not_a_server_certificate_is_not_taken_for_an_agent_leaf()
    {
        // The platform's worker certificate (client auth) carries other names and is signed by the authority: never an agent's leaf, whatever key is given.
        Assert.False(CertificateTrust.AgentLeafIsTrusted(_platform.Worker, _identity.Certificate.PublicKey.ExportSubjectPublicKeyInfo(), "c-1", "a-1"));
        Assert.False(CertificateTrust.AgentLeafIsTrusted(_platform.Worker, _platform.Authority.PublicKey.ExportSubjectPublicKeyInfo(), "c-1", "a-1"));
    }

    [Fact]
    public void An_agent_leaf_is_trusted_for_its_own_connector_and_agent_only()
    {
        using var leaf = CertificateFactory.IssueAgentLeaf(_identity.Certificate, "c-1", "a-1");
        Assert.True(CertificateTrust.AgentLeafIsTrusted(leaf, _identity.Certificate, "c-1", "a-1"));
        Assert.False(CertificateTrust.AgentLeafIsTrusted(leaf, _identity.Certificate, "c-1", "a-2"));
        Assert.False(CertificateTrust.AgentLeafIsTrusted(leaf, _identity.Certificate, "c-2", "a-1"));
    }

    [Fact]
    public void A_leaf_signed_by_another_identity_is_not_trusted()
    {
        using var other = AgentIdentity.Create("someone else");
        using var leaf = CertificateFactory.IssueAgentLeaf(other.Certificate, "c-1", "a-1");
        Assert.False(CertificateTrust.AgentLeafIsTrusted(leaf, _identity.Certificate, "c-1", "a-1"));
    }

    [Fact]
    public void A_leaf_stops_being_trusted_when_it_expires()
    {
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        using var leaf = CertificateFactory.IssueAgentLeaf(_identity.Certificate, "c-1", "a-1", time: time);
        Assert.True(CertificateTrust.AgentLeafIsTrusted(leaf, _identity.Certificate, "c-1", "a-1", time));
        time.Advance(CertificateProfile.AgentLeafValidity + TimeSpan.FromMinutes(1));
        Assert.False(CertificateTrust.AgentLeafIsTrusted(leaf, _identity.Certificate, "c-1", "a-1", time));
    }

    [Fact]
    public void A_certificate_authority_cannot_stand_in_for_a_leaf()
    {
        // The identity itself (a CA) presented as a leaf is not a leaf.
        using var asLeaf = CertificateFactory.PublicOnly(_identity.Certificate);
        Assert.False(CertificateTrust.AgentLeafIsTrusted(asLeaf, _identity.Certificate, "c-1", "a-1"));
    }

    [Fact]
    public void A_worker_certificate_is_trusted_for_its_connector_and_names_the_organization()
    {
        Assert.True(CertificateTrust.WorkerCertificateIsTrusted(_platform.Worker, [_platform.Authority], "c-1"));
        Assert.False(CertificateTrust.WorkerCertificateIsTrusted(_platform.Worker, [_platform.Authority], "c-2"));
        Assert.Equal("org-1", CertificateTrust.OrganizationOf(_platform.Worker));
    }

    [Fact]
    public void A_worker_certificate_from_another_authority_is_not_trusted()
    {
        using var rogue = new Kit.Platform();
        Assert.False(CertificateTrust.WorkerCertificateIsTrusted(rogue.Worker, [_platform.Authority], "c-1"));
    }

    [Fact]
    public void A_worker_certificate_lives_at_most_fifteen_minutes_whatever_was_asked()
    {
        using var long_ = _platform.Issue("c-1", "org-1", TimeSpan.FromDays(30));
        Assert.True(long_.NotAfter - long_.NotBefore <= CertificateProfile.WorkerCertificateMaxValidity + TimeSpan.FromMinutes(6));
    }

    [Fact]
    public void A_certificate_never_outlives_the_one_that_vouches_for_it()
    {
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        using var shortLived = CertificateFactory.CreateSelfSignedAuthority("short", TimeSpan.FromMinutes(3), time);
        using var key = new WorkerKey();
        using var worker = CertificateFactory.Load(CertificateFactory.IssueWorkerCertificate(shortLived, key.PublicKey, "c-1", "org-1", TimeSpan.FromMinutes(10), time));
        Assert.True(worker.NotAfter <= shortLived.NotAfter);
        using var leaf = CertificateFactory.IssueAgentLeaf(shortLived, "c-1", "a-1", time: time);
        Assert.True(leaf.NotAfter <= shortLived.NotAfter);
        using var next = CertificateFactory.CreateSelfSignedAuthority("next", TimeSpan.FromDays(30), time);
        using var crossSigned = CertificateFactory.Load(CertificateFactory.CrossSignAuthority(shortLived, next, TimeSpan.FromDays(30), time));
        Assert.True(crossSigned.NotAfter <= shortLived.NotAfter);
    }

    [Fact]
    public void A_worker_certificate_is_not_valid_as_an_agent_leaf_and_the_other_way_round()
    {
        using var leaf = CertificateFactory.IssueAgentLeaf(_identity.Certificate, "c-1", "a-1");
        // The agent's leaf is a server certificate, the worker's a client one: neither passes as the other.
        Assert.False(CertificateTrust.WorkerCertificateIsTrusted(leaf, [_identity.Certificate], "c-1"));
        Assert.False(CertificateTrust.AgentLeafIsTrusted(_platform.Worker, _platform.Authority, "c-1", "a-1"));
    }

    [Fact]
    public void A_new_authority_is_accepted_only_when_one_already_trusted_signed_it()
    {
        using var next = CertificateFactory.CreateSelfSignedAuthority("next authority", TimeSpan.FromDays(365));
        using var crossSigned = CertificateFactory.Load(CertificateFactory.CrossSignAuthority(_platform.Authority, next, TimeSpan.FromDays(365)));
        using var stranger = CertificateFactory.CreateSelfSignedAuthority("a stranger", TimeSpan.FromDays(365));

        Assert.True(CertificateTrust.AuthorityIsAcceptable(crossSigned, [_platform.Authority]));
        Assert.False(CertificateTrust.AuthorityIsAcceptable(stranger, [_platform.Authority]));
        Assert.False(CertificateTrust.AuthorityIsAcceptable(CertificateFactory.PublicOnly(next), [_platform.Authority]));   // self-signed only: nobody vouches for it
    }

    [Fact]
    public void A_leaf_is_not_accepted_as_a_new_authority()
    {
        using var leaf = CertificateFactory.IssueAgentLeaf(_identity.Certificate, "c-1", "a-1");
        Assert.False(CertificateTrust.AuthorityIsAcceptable(leaf, [_identity.Certificate]));
    }

    [Fact]
    public void The_authority_store_adds_only_signed_certificates()
    {
        using var next = CertificateFactory.CreateSelfSignedAuthority("next", TimeSpan.FromDays(400));
        var signed = Convert.ToBase64String(CertificateFactory.CrossSignAuthority(_platform.Authority, next, TimeSpan.FromDays(300)));
        using var stranger = CertificateFactory.CreateSelfSignedAuthority("stranger", TimeSpan.FromDays(400));

        var store = new Agent.AuthorityStore([Convert.ToBase64String(_platform.Authority.RawData)]);
        var added = store.AddSigned([signed, Convert.ToBase64String(stranger.RawData), "not a certificate"]);
        Assert.Equal([signed], added);
        Assert.Equal(2, store.Trusted.Count);
        Assert.Empty(store.AddSigned([signed]));                 // not added twice
    }

    [Fact]
    public void The_authority_store_forgets_what_has_expired()
    {
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        using var shortLived = CertificateFactory.CreateSelfSignedAuthority("short", TimeSpan.FromDays(10), time);
        var store = new Agent.AuthorityStore([Convert.ToBase64String(shortLived.RawData), Convert.ToBase64String(_platform.Authority.RawData)]);
        Assert.Equal(2, store.Trusted.Count);
        time.Advance(TimeSpan.FromDays(11));
        store.AddSigned([], time);
        Assert.Single(store.Trusted);
    }

    [Fact]
    public void The_leaf_is_replaced_every_day_with_a_new_key()
    {
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var provider = new Agent.LeafProvider(_identity, "c-1", "a-1", time);
        var first = provider.Current;
        Assert.Same(first, provider.Current);
        time.Advance(TimeSpan.FromHours(23));
        Assert.Same(first, provider.Current);
        time.Advance(TimeSpan.FromHours(2));
        var second = provider.Current;
        Assert.NotSame(first, second);
        Assert.NotEqual(first.GetPublicKeyString(), second.GetPublicKeyString());
        Assert.Equal(2, provider.Issued);
        // Both are signed by the one identity the Vault holds, so the worker needs nothing new.
        Assert.True(CertificateTrust.AgentLeafIsTrusted(second, _identity.Certificate, "c-1", "a-1", time));
    }

    [Fact]
    public void A_fingerprint_reads_the_way_people_compare_it()
    {
        var text = Fingerprint.Of(_platform.Authority);
        Assert.Equal(32 * 3 - 1, text.Length);
        Assert.Matches("^([0-9A-F]{2}:){31}[0-9A-F]{2}$", text);
    }

    [Fact]
    public void An_identity_survives_the_state_file()
    {
        using var again = AgentIdentity.Import(_identity.Export());
        Assert.Equal(_identity.Certificate.Thumbprint, again.Certificate.Thumbprint);
        Assert.True(again.Certificate.HasPrivateKey);
    }
}

/// <summary>The same promises with the TLS the agent uses on macOS (<see cref="ManagedTlsStream"/>), against a worker that uses the system's.</summary>
public class ManagedSealedStreamTests : SealedStreamTests
{
    protected override bool Managed => true;
}

public class SealedStreamTests : IDisposable
{
    protected virtual bool Managed => OperatingSystem.IsMacOS();   // what the agent does on this system

    private readonly Kit.Platform _platform = new();
    private readonly AgentIdentity _identity = AgentIdentity.Create("agent one");

    public void Dispose()
    {
        _platform.Dispose();
        _identity.Dispose();
        GC.SuppressFinalize(this);
    }

    private (SealServerOptions Server, SealClientOptions Client) Options(
        X509Certificate2? workerCertificate = null, X509Certificate2? agentIdentityKnownToWorker = null, X509Certificate2? leaf = null, string agentId = "a-1")
    {
        var theLeaf = leaf ?? CertificateFactory.IssueAgentLeaf(_identity.Certificate, "c-1", "a-1");
        return (
            new SealServerOptions { Leaf = () => theLeaf, Authorities = () => [_platform.Authority], ConnectorId = "c-1", HandshakeTimeout = TimeSpan.FromSeconds(5) },
            new SealClientOptions
            {
                WorkerCertificate = workerCertificate ?? _platform.Worker, AgentIdentityPublicKey = (agentIdentityKnownToWorker ?? _identity.Certificate).PublicKey.ExportSubjectPublicKeyInfo(),
                ConnectorId = "c-1", AgentId = agentId, HandshakeTimeout = TimeSpan.FromSeconds(5),
            });
    }

    /// <summary>The relay's session carries the bytes; the worker is the opener, the agent the acceptor. The relay only copies.</summary>
    private static async Task<(Stream Worker, Stream Agent, MuxSession R, MuxSession A)> SessionAsync(TaskCompletionSource<Stream> agentSide)
    {
        var (relay, agent, _, _) = Kit.Pair(async (open, token) =>
        {
            var s = await open.AcceptAsync();
            agentSide.SetResult(s);
            await Task.Delay(Timeout.Infinite, token);
        });
        var worker = await relay.OpenAsync("h", 1, TimeSpan.FromSeconds(5), Kit.Timeout());
        return (worker, await agentSide.Task, relay, agent);
    }

    /// <summary>
    /// TLS 1.3 lets the client finish first: a worker whose certificate the agent will refuse can see its own handshake succeed. What must hold is that the agent
    /// ends in an error and that no byte passes in either direction.
    /// </summary>
    private static async Task AssertNothingPassesAsync(Task<Stream> clientTask)
    {
        Stream client;
        try { client = await clientTask; }
        catch (Exception e) when (e is SealedStreamException or IOException) { return; }
        await using var _ = client;
        try
        {
            await client.WriteAsync(new byte[] { 1, 2, 3 }, Kit.Timeout());
            Assert.Equal(0, await client.ReadAsync(new byte[1], Kit.Timeout()));   // an end, not an answer
        }
        catch (Exception e) when (e is IOException or System.Security.Authentication.AuthenticationException) { }
    }

    [Fact]
    public async Task Both_sides_prove_themselves_and_bytes_pass_in_the_clear_only_inside()
    {
        var (server, client) = Options();
        var seen = new List<byte[]>();
        var side = new TaskCompletionSource<Stream>();
        var (relay, agent, relayTransport, agentTransport) = Kit.Pair(async (open, token) => { side.SetResult(await open.AcceptAsync()); await Task.Delay(Timeout.Infinite, token); });
        await using var _r = relay; await using var _a = agent;
        // The relay sees every frame: what it sees is what a hostile relay would see.
        relayTransport.Tap = f => { if (f.Type == FrameType.Data) lock (seen) seen.Add(f.Payload.ToArray()); };
        agentTransport.Tap = f => { if (f.Type == FrameType.Data) lock (seen) seen.Add(f.Payload.ToArray()); };

        var workerRaw = await relay.OpenAsync("h", 1, TimeSpan.FromSeconds(5), Kit.Timeout());
        var agentRaw = await side.Task;
        var serverTask = AgentSeal.AcceptAsync(agentRaw, server, Managed, Kit.Timeout());
        await using var workerSsl = await TestWorker.ConnectAsync(workerRaw, client, Kit.Timeout());
        var (agentSsl, organization) = await serverTask;
        await using var _s = agentSsl;

        Assert.Equal("org-1", organization);
        var secret = "GET /api/states HTTP/1.1\r\nAuthorization: Bearer very-secret-token\r\n\r\n"u8.ToArray();
        await workerSsl.WriteAsync(secret, Kit.Timeout());
        Assert.Equal(secret, await Kit.ReadExactlyAsync(agentSsl, secret.Length, Kit.Timeout()));

        byte[][] frames; lock (seen) frames = [.. seen];
        Assert.NotEmpty(frames);
        var all = frames.SelectMany(f => f).ToArray();
        Assert.False(all.AsSpan().IndexOf("very-secret-token"u8) >= 0, "the relay saw the plain text");
        Assert.False(all.AsSpan().IndexOf("Authorization"u8) >= 0, "the relay saw the plain text");
    }

    [Fact]
    public async Task A_worker_certificate_from_another_authority_is_turned_away_by_the_agent()
    {
        using var rogue = new Kit.Platform();
        var (server, client) = Options(workerCertificate: rogue.Worker);
        var (worker, agentSide, r, a) = await SessionAsync(new());
        await using var _r = r; await using var _a = a;

        var serverTask = AgentSeal.AcceptAsync(agentSide, server, Managed, Kit.Timeout());
        var clientTask = TestWorker.ConnectAsync(worker, client, Kit.Timeout());
        await Assert.ThrowsAsync<SealedStreamException>(async () => await serverTask);
        await AssertNothingPassesAsync(clientTask);
    }

    [Fact]
    public async Task A_worker_certificate_for_another_connector_is_turned_away()
    {
        using var other = _platform.Issue("c-2", "org-1");
        var (server, client) = Options(workerCertificate: other);
        var (worker, agentSide, r, a) = await SessionAsync(new());
        await using var _r = r; await using var _a = a;

        var serverTask = AgentSeal.AcceptAsync(agentSide, server, Managed, Kit.Timeout());
        var clientTask = TestWorker.ConnectAsync(worker, client, Kit.Timeout());
        await Assert.ThrowsAsync<SealedStreamException>(async () => await serverTask);
        await AssertNothingPassesAsync(clientTask);
    }

    [Fact]
    public async Task An_agent_that_is_not_the_one_the_vault_holds_is_turned_away_by_the_worker()
    {
        // Someone who sits where the agent should be (a hostile relay) has its own key, not the identity the Vault pinned.
        using var impostor = AgentIdentity.Create("impostor");
        using var impostorLeaf = CertificateFactory.IssueAgentLeaf(impostor.Certificate, "c-1", "a-1");
        var (server, client) = Options(leaf: impostorLeaf);
        var (worker, agentSide, r, a) = await SessionAsync(new());
        await using var _r = r; await using var _a = a;

        var serverTask = AgentSeal.AcceptAsync(agentSide, server, Managed, Kit.Timeout());
        await Assert.ThrowsAsync<SealedStreamException>(async () => await TestWorker.ConnectAsync(worker, client, Kit.Timeout()));
        try { await (await serverTask).Stream.DisposeAsync(); } catch (Exception e) when (e is SealedStreamException or IOException) { }   // the impostor's own view does not matter
    }

    [Fact]
    public async Task An_agent_that_names_another_agent_is_turned_away()
    {
        var (server, client) = Options(agentId: "a-2");   // the worker expects a-2; the leaf says a-1
        var (worker, agentSide, r, a) = await SessionAsync(new());
        await using var _r = r; await using var _a = a;

        var serverTask = AgentSeal.AcceptAsync(agentSide, server, Managed, Kit.Timeout());
        await Assert.ThrowsAsync<SealedStreamException>(async () => await TestWorker.ConnectAsync(worker, client, Kit.Timeout()));
        try { await (await serverTask).Stream.DisposeAsync(); } catch (Exception e) when (e is SealedStreamException or IOException) { }   // the impostor's own view does not matter
    }

    [Fact]
    public async Task A_peer_that_speaks_no_tls_ends_in_a_timeout_not_a_hang()
    {
        var (server, _) = Options();
        server = new SealServerOptions { Leaf = server.Leaf, Authorities = server.Authorities, ConnectorId = "c-1", HandshakeTimeout = TimeSpan.FromMilliseconds(500) };
        var (worker, agentSide, r, a) = await SessionAsync(new());
        await using var _r = r; await using var _a = a;
        // The worker side says nothing at all.
        await Assert.ThrowsAsync<SealedStreamException>(async () => await AgentSeal.AcceptAsync(agentSide, server, Managed, Kit.Timeout()));
        await worker.DisposeAsync();
    }
}

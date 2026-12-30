using System.Security.Cryptography.X509Certificates;
using TetherTrade.Connector.Protocol;

namespace TetherTrade.Connector.Tests;

public class HandshakeTests : IDisposable
{
    private readonly AgentIdentity _identity = AgentIdentity.Create("agent one");

    public void Dispose()
    {
        _identity.Dispose();
        GC.SuppressFinalize(this);
    }

    private sealed class Directory(params AgentRecord[] records) : IAgentDirectory
    {
        public ValueTask<AgentRecord?> FindAsync(string connectorId, string agentId, CancellationToken cancellationToken) =>
            ValueTask.FromResult(records.FirstOrDefault(r => r.ConnectorId == connectorId && r.AgentId == agentId));
    }

    private static Hello HelloFor(string connector = "c-1", string agent = "a-1", int[]? protocols = null) =>
        new(protocols ?? [AgentHandshake.Protocol], connector, agent, "1.0.0", "linux", "x64", "nas", ["homeassistant.local:8123"], new AgentLimits(64, 20), null);

    private static Welcome WelcomeFor() => new("s-1", 1, 1, 256 * 1024, Frame.MaxPayload, 25_000, new SessionLimits(64, 20, 0), [], null);

    private static ValueTask<WelcomeDecision> Accept(AgentRecord _, Hello __) => ValueTask.FromResult(WelcomeDecision.Accept(WelcomeFor()));

    private AgentRecord Record(string connector = "c-1", string agent = "a-1", bool revoked = false, X509Certificate2? certificate = null) =>
        AgentRecord.FromCertificate(connector, agent, "org-1", certificate ?? _identity.Certificate, revoked);

    [Fact]
    public async Task An_agent_that_proves_its_key_is_welcomed_and_the_relay_learns_who_it_is()
    {
        var (relayT, agentT) = InMemoryFrameTransport.CreatePair();
        var relay = RelayHandshake.AcceptAsync(relayT, "relay-1", new Directory(Record()), Accept, cancellationToken: Kit.Timeout());
        var welcome = await AgentHandshake.RunAsync(agentT, _identity, HelloFor(), Kit.Timeout());

        var accepted = await relay;
        Assert.NotNull(accepted);
        Assert.Equal("s-1", welcome.SessionId);
        Assert.Equal("org-1", accepted.Record.OrganizationId);
        Assert.Equal("a-1", accepted.Hello.AgentId);
        Assert.Equal(["homeassistant.local:8123"], accepted.Hello.Allow);
    }

    [Fact]
    public async Task An_agent_that_is_not_known_is_told_so_and_not_why()
    {
        var (relayT, agentT) = InMemoryFrameTransport.CreatePair();
        var relay = RelayHandshake.AcceptAsync(relayT, "relay-1", new Directory(), Accept, cancellationToken: Kit.Timeout());
        var refused = await Assert.ThrowsAsync<HandshakeRefusedException>(async () => await AgentHandshake.RunAsync(agentT, _identity, HelloFor(), Kit.Timeout()));
        Assert.Equal(GoAwayReason.Unknown, refused.Reason);
        Assert.Null(await relay);
    }

    [Fact]
    public async Task A_revoked_agent_is_turned_away_for_good()
    {
        var (relayT, agentT) = InMemoryFrameTransport.CreatePair();
        var relay = RelayHandshake.AcceptAsync(relayT, "relay-1", new Directory(Record(revoked: true)), Accept, cancellationToken: Kit.Timeout());
        var refused = await Assert.ThrowsAsync<HandshakeRefusedException>(async () => await AgentHandshake.RunAsync(agentT, _identity, HelloFor(), Kit.Timeout()));
        Assert.Equal(GoAwayReason.Revoked, refused.Reason);
        Assert.Null(await relay);
    }

    [Fact]
    public async Task An_agent_with_another_key_gets_the_same_answer_as_one_that_is_unknown()
    {
        using var thief = AgentIdentity.Create("thief");
        var (relayT, agentT) = InMemoryFrameTransport.CreatePair();
        var relay = RelayHandshake.AcceptAsync(relayT, "relay-1", new Directory(Record()), Accept, cancellationToken: Kit.Timeout());
        var refused = await Assert.ThrowsAsync<HandshakeRefusedException>(async () => await AgentHandshake.RunAsync(agentT, thief, HelloFor(), Kit.Timeout()));
        Assert.Equal(GoAwayReason.Unknown, refused.Reason);
        Assert.Null(await relay);
    }

    [Fact]
    public async Task A_proof_made_for_another_relay_is_worth_nothing()
    {
        // A relay in the middle changes the name of the relay in the challenge, so the agent signs for the wrong one.
        var (relayT, agentT) = InMemoryFrameTransport.CreatePair();
        var (middleA, middleB) = InMemoryFrameTransport.CreatePair();
        var relay = RelayHandshake.AcceptAsync(relayT, "relay-1", new Directory(Record()), Accept, cancellationToken: Kit.Timeout());
        var agent = Task.Run(async () => await AgentHandshake.RunAsync(middleB, _identity, HelloFor(), Kit.Timeout()));

        // hello: agent -> relay
        var hello = (await middleA.ReceiveAsync(Kit.Timeout()))!.Value;
        await agentT.SendAsync(hello, Kit.Timeout());
        // challenge: relay -> agent, with the relay's name replaced
        var challenge = ProtocolJson.Read(ProtocolJson.Default.Challenge, (await agentT.ReceiveAsync(Kit.Timeout()))!.Value.Payload);
        var forged = challenge with { RelayId = "evil-relay" };
        await middleA.SendAsync(Frame.Control(FrameType.Challenge, ProtocolJson.Write(ProtocolJson.Default.Challenge, forged)), Kit.Timeout());
        // proof: agent -> relay
        var proof = (await middleA.ReceiveAsync(Kit.Timeout()))!.Value;
        await agentT.SendAsync(proof, Kit.Timeout());

        Assert.Null(await relay);
        // The relay's answer goes back through the middle to the agent.
        await middleA.SendAsync((await agentT.ReceiveAsync(Kit.Timeout()))!.Value, Kit.Timeout());
        var refused = await Assert.ThrowsAsync<HandshakeRefusedException>(async () => await agent);
        Assert.Equal(GoAwayReason.Unknown, refused.Reason);
    }

    [Fact]
    public async Task A_proof_of_the_wrong_length_is_refused_without_looking_at_it()
    {
        var (relayT, agentT) = InMemoryFrameTransport.CreatePair();
        var relay = RelayHandshake.AcceptAsync(relayT, "relay-1", new Directory(Record()), Accept, cancellationToken: Kit.Timeout());
        await agentT.SendAsync(Frame.Control(FrameType.Hello, ProtocolJson.Write(ProtocolJson.Default.Hello, HelloFor())), Kit.Timeout());
        await agentT.ReceiveAsync(Kit.Timeout());
        await agentT.SendAsync(Frame.Control(FrameType.Proof, new byte[10]), Kit.Timeout());
        Assert.Null(await relay);
    }

    [Fact]
    public async Task An_agent_that_speaks_no_protocol_the_relay_knows_must_update()
    {
        var (relayT, agentT) = InMemoryFrameTransport.CreatePair();
        var relay = RelayHandshake.AcceptAsync(relayT, "relay-1", new Directory(Record()), Accept, cancellationToken: Kit.Timeout());
        var refused = await Assert.ThrowsAsync<HandshakeRefusedException>(async () => await AgentHandshake.RunAsync(agentT, _identity, HelloFor(protocols: [99]), Kit.Timeout()));
        Assert.Equal(GoAwayReason.UpdateRequired, refused.Reason);
        Assert.Null(await relay);
    }

    [Fact]
    public async Task The_plan_can_turn_an_agent_away_after_it_proved_itself()
    {
        var (relayT, agentT) = InMemoryFrameTransport.CreatePair();
        var relay = RelayHandshake.AcceptAsync(relayT, "relay-1", new Directory(Record()),
            (_, _) => ValueTask.FromResult(WelcomeDecision.Refuse(GoAwayReason.Plan, TimeSpan.FromMinutes(10))), cancellationToken: Kit.Timeout());
        var refused = await Assert.ThrowsAsync<HandshakeRefusedException>(async () => await AgentHandshake.RunAsync(agentT, _identity, HelloFor(), Kit.Timeout()));
        Assert.Equal(GoAwayReason.Plan, refused.Reason);
        Assert.Equal(TimeSpan.FromMinutes(10), refused.RetryAfter);
        Assert.Null(await relay);
    }

    [Fact]
    public async Task A_first_frame_that_is_not_a_hello_is_turned_away()
    {
        var (relayT, agentT) = InMemoryFrameTransport.CreatePair();
        var relay = RelayHandshake.AcceptAsync(relayT, "relay-1", new Directory(Record()), Accept, cancellationToken: Kit.Timeout());
        await agentT.SendAsync(new Frame(FrameType.Data, 1, new byte[3]), Kit.Timeout());
        Assert.Null(await relay);
        Assert.Equal(FrameType.GoAway, (await agentT.ReceiveAsync(Kit.Timeout()))!.Value.Type);
    }

    [Fact]
    public async Task A_hello_that_is_not_json_is_turned_away()
    {
        var (relayT, agentT) = InMemoryFrameTransport.CreatePair();
        var relay = RelayHandshake.AcceptAsync(relayT, "relay-1", new Directory(Record()), Accept, cancellationToken: Kit.Timeout());
        await agentT.SendAsync(Frame.Control(FrameType.Hello, "not json"u8.ToArray()), Kit.Timeout());
        Assert.Null(await relay);
    }

    [Fact]
    public void The_proof_binds_connector_agent_nonce_relay_protocol_and_time()
    {
        var nonce = Kit.RandomBytes(32);
        var baseline = ProofData.Build("c-1", "a-1", nonce, "relay-1", 1, 1000);
        Assert.NotEqual(baseline, ProofData.Build("c-2", "a-1", nonce, "relay-1", 1, 1000));
        Assert.NotEqual(baseline, ProofData.Build("c-1", "a-2", nonce, "relay-1", 1, 1000));
        Assert.NotEqual(baseline, ProofData.Build("c-1", "a-1", Kit.RandomBytes(32), "relay-1", 1, 1000));
        Assert.NotEqual(baseline, ProofData.Build("c-1", "a-1", nonce, "relay-2", 1, 1000));
        Assert.NotEqual(baseline, ProofData.Build("c-1", "a-1", nonce, "relay-1", 2, 1000));
        Assert.NotEqual(baseline, ProofData.Build("c-1", "a-1", nonce, "relay-1", 1, 1001));
        // Fields are length-prefixed: moving a byte from one to the next does not give the same data.
        Assert.NotEqual(ProofData.Build("c-1", "a-1x", nonce, "relay-1", 1, 1000), ProofData.Build("c-1x", "a-1", nonce, "relay-1", 1, 1000));
    }
}

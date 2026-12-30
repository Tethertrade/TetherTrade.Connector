using System.Collections.Concurrent;
using System.Security.Cryptography;
using TetherTrade.Connector.Agent;
using TetherTrade.Connector.Protocol;

namespace TetherTrade.Connector.Tests;

/// <summary>The messages of a key rotation: what is signed, by which key, and for which session.</summary>
public class KeyRotationMessageTests
{
    private static (AgentIdentity Current, AgentIdentity Next, byte[] CurrentKey) Keys()
    {
        var current = AgentIdentity.Create("current");
        return (current, AgentIdentity.Create("next"), current.Certificate.PublicKey.ExportSubjectPublicKeyInfo());
    }

    [Fact]
    public void A_new_key_signed_by_the_old_and_by_itself_is_valid_for_the_session_it_was_made_in()
    {
        var (current, next, currentKey) = Keys();
        var message = KeyRotation.Sign(current, next, "c-1", "a-1", "s-1");

        Assert.Equal(RotationCheck.Valid, KeyRotation.Verify(message, currentKey, "c-1", "a-1", "s-1", out var newKey));
        Assert.Equal(next.Certificate.PublicKey.ExportSubjectPublicKeyInfo(), newKey);
    }

    [Theory]
    [InlineData("c-2", "a-1", "s-1")]   // another connector
    [InlineData("c-1", "a-2", "s-1")]   // another agent
    [InlineData("c-1", "a-1", "s-2")]   // another session: a captured message is no good in a session of its own
    public void A_message_is_of_no_use_for_another_connector_agent_or_session(string connector, string agent, string session)
    {
        var (current, next, currentKey) = Keys();
        var message = KeyRotation.Sign(current, next, "c-1", "a-1", "s-1");

        Assert.Equal(RotationCheck.NotSignedByCurrentKey, KeyRotation.Verify(message, currentKey, connector, agent, session, out var newKey));
        Assert.Empty(newKey);
    }

    [Fact]
    public void A_key_that_the_old_key_did_not_sign_is_refused_and_so_is_one_whose_holder_did_not_sign_it()
    {
        var (current, next, currentKey) = Keys();
        using var stranger = AgentIdentity.Create("stranger");
        var good = KeyRotation.Sign(current, next, "c-1", "a-1", "s-1");

        var byStranger = KeyRotation.Sign(stranger, next, "c-1", "a-1", "s-1");   // signed by a key the platform does not have for this agent
        Assert.Equal(RotationCheck.NotSignedByCurrentKey, KeyRotation.Verify(byStranger, currentKey, "c-1", "a-1", "s-1", out _));

        var withoutPossession = good with { ProofOfPossession = good.Signature };   // the new key did not sign: whoever sent it does not hold it
        Assert.Equal(RotationCheck.NotSignedByNewKey, KeyRotation.Verify(withoutPossession, currentKey, "c-1", "a-1", "s-1", out _));
    }

    [Fact]
    public void The_key_the_agent_already_has_is_not_a_new_key()
    {
        var (current, _, currentKey) = Keys();
        var message = KeyRotation.Sign(current, current, "c-1", "a-1", "s-1");

        Assert.Equal(RotationCheck.Unchanged, KeyRotation.Verify(message, currentKey, "c-1", "a-1", "s-1", out _));
    }

    [Fact]
    public void A_message_that_is_not_readable_or_offers_a_key_that_is_not_a_p256_key_is_malformed()
    {
        var (current, next, currentKey) = Keys();
        var good = KeyRotation.Sign(current, next, "c-1", "a-1", "s-1");
        using var rsa = RSA.Create(2048);
        using var p384 = ECDsa.Create(ECCurve.NamedCurves.nistP384);

        Assert.Equal(RotationCheck.Malformed, KeyRotation.Verify(good with { PublicKey = "not base64!" }, currentKey, "c-1", "a-1", "s-1", out _));
        Assert.Equal(RotationCheck.Malformed, KeyRotation.Verify(good with { Signature = Convert.ToBase64String(new byte[10]) }, currentKey, "c-1", "a-1", "s-1", out _));
        Assert.Equal(RotationCheck.Malformed, KeyRotation.Verify(good with { PublicKey = Convert.ToBase64String(rsa.ExportSubjectPublicKeyInfo()) }, currentKey, "c-1", "a-1", "s-1", out _));
        Assert.Equal(RotationCheck.Malformed, KeyRotation.Verify(good with { PublicKey = Convert.ToBase64String(p384.ExportSubjectPublicKeyInfo()) }, currentKey, "c-1", "a-1", "s-1", out _));
    }

    [Fact]
    public void A_hello_from_an_agent_that_knows_nothing_of_features_still_reads_and_offers_none()
    {
        var older = """{"protocols":[1],"connectorId":"c-1","agentId":"a-1","agentVersion":"0.9","os":"linux","arch":"x64","host":"nas","allow":[],"limits":{"maxStreams":64,"opensPerSecond":20}}""";
        var hello = ProtocolJson.Read(ProtocolJson.Default.Hello, System.Text.Encoding.UTF8.GetBytes(older));

        Assert.Null(hello.Features);
        Assert.False(AgentFeatures.Offers(hello.Features, AgentFeatures.RotateKey));

        var newer = ProtocolJson.Write(ProtocolJson.Default.Hello, hello with { Features = [AgentFeatures.RotateKey] });
        Assert.True(AgentFeatures.Offers(ProtocolJson.Read(ProtocolJson.Default.Hello, newer).Features, AgentFeatures.RotateKey));
    }

    [Fact]
    public async Task The_three_frames_cross_a_session_in_their_own_directions_and_nowhere_else()
    {
        var (relay, agent, _, _) = Kit.Pair();
        await using var relayEnd = relay;
        await using var agentEnd = agent;
        var requested = new TaskCompletionSource<RotateRequestMessage>();
        var offered = new TaskCompletionSource<RotateKeyMessage>();
        var answered = new TaskCompletionSource<(RotateOutcome, string)>();
        agent.OnRotateRequest = m => { requested.TrySetResult(m); return Task.CompletedTask; };
        agent.OnRotateResult = (o, t) => { answered.TrySetResult((o, t)); return Task.CompletedTask; };
        relay.OnRotateKey = m => { offered.TrySetResult(m); return Task.CompletedTask; };

        var at = DateTimeOffset.UtcNow;
        await relay.SendRotateRequestAsync(new RotateRequestMessage(at));
        Assert.Equal(at, (await requested.Task.WaitAsync(Kit.Wait)).RequestedAt);

        await agent.SendRotateKeyAsync(new RotateKeyMessage("k", "s", "p"));
        Assert.Equal("k", (await offered.Task.WaitAsync(Kit.Wait)).PublicKey);

        await relay.SendRotateResultAsync(RotateOutcome.Changed, "stale");
        Assert.Equal((RotateOutcome.Changed, "stale"), await answered.Task.WaitAsync(Kit.Wait));

        // Each end may only send its own frames.
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await agent.SendRotateRequestAsync(new RotateRequestMessage(at)));
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await relay.SendRotateKeyAsync(new RotateKeyMessage("k", "s", "p")));
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await agent.SendRotateResultAsync(RotateOutcome.Rotated));
    }

    [Fact]
    public async Task A_peer_that_sends_a_rotation_frame_it_may_not_send_ends_the_session()
    {
        var (relay, agent, _, agentTransport) = Kit.Pair();
        await using var relayEnd = relay;
        await using var agentEnd = agent;

        // An agent has no business asking the relay to rotate: the relay's session ends, as it does at any frame a peer may not send.
        await agentTransport.SendAsync(new Frame(FrameType.RotateRequest, 0, ProtocolJson.Write(ProtocolJson.Default.RotateRequestMessage, new RotateRequestMessage(DateTimeOffset.UtcNow))), Kit.Timeout());

        await relay.Completion.WaitAsync(Kit.Wait);
        Assert.IsType<ProtocolViolationException>(relay.CloseReason);
    }

    [Fact]
    public void A_rotate_result_with_an_outcome_that_does_not_exist_or_no_outcome_at_all_is_a_protocol_violation()
    {
        Assert.Throws<ProtocolViolationException>(() => Payloads.ReadRotateResult(new byte[] { 99 }));
        Assert.Throws<ProtocolViolationException>(() => Payloads.ReadRotateResult(ReadOnlySpan<byte>.Empty));
        Assert.Equal((RotateOutcome.Unavailable, "later"), Payloads.ReadRotateResult(Payloads.RotateResult(RotateOutcome.Unavailable, "later")));
        Assert.Equal((RotateOutcome.Rotated, ""), Payloads.ReadRotateResult(Payloads.RotateResult(RotateOutcome.Rotated, null)));
    }
}

/// <summary>What the test relay does with a new key it is offered.</summary>
public enum RotationMode
{
    /// <summary>Verify, replace the platform's key, answer <see cref="RotateOutcome.Rotated"/>.</summary>
    Take,
    /// <summary>Answer <see cref="RotateOutcome.Refused"/> and change nothing.</summary>
    Refuse,
    /// <summary>Answer <see cref="RotateOutcome.Unavailable"/> and change nothing.</summary>
    Unavailable,
    /// <summary>Replace the platform's key and drop the session before the answer: the answer is lost.</summary>
    TakeAndDrop,
    /// <summary>Change nothing and drop the session without an answer.</summary>
    DropOnly,
}

/// <summary>
/// The relay's side of a rotation, for the agent's tests: a platform that knows one key for the agent, checks what it is offered the way the real relay does, and answers (or does not) as the test says.
/// </summary>
internal sealed class RotatingRelay : IAsyncDisposable
{
    private int _sessions;
    public volatile byte[] PlatformKey;
    public volatile RotationMode Behaviour = RotationMode.Take;
    public string[]? WelcomeFeatures { get; set; } = [AgentFeatures.RotateKey];
    public ConcurrentQueue<MuxSession> Sessions { get; } = new();
    public ConcurrentQueue<Hello> Hellos { get; } = new();
    public ConcurrentQueue<RotateKeyMessage> Offered { get; } = new();
    public ConcurrentQueue<GoAwayReason> Refused { get; } = new();

    public RotatingRelay(byte[] platformKey) => PlatformKey = platformKey;

    public ValueTask<IFrameTransport> ConnectAsync(CancellationToken cancellationToken)
    {
        var (relaySide, agentSide) = InMemoryFrameTransport.CreatePair();
        _ = Task.Run(() => AcceptAsync(relaySide), CancellationToken.None);   // the relay's side belongs to the relay, not to the agent's connect call, so the agent's token is not forwarded
        return ValueTask.FromResult<IFrameTransport>(agentSide);
    }

    private async Task AcceptAsync(IFrameTransport transport)
    {
        var number = Interlocked.Increment(ref _sessions);
        var sessionId = "session-" + number;
        var accepted = await RelayHandshake.AcceptAsync(transport, "relay-1", new Directory(this),
            (_, hello) =>
            {
                Hellos.Enqueue(hello);
                return ValueTask.FromResult(WelcomeDecision.Accept(new Welcome(sessionId, 1, 1, 256 * 1024, Frame.MaxPayload, 25_000, new SessionLimits(64, 20, 0), [], null, WelcomeFeatures)));
            });
        if (accepted is null)
        {
            Refused.Enqueue(GoAwayReason.Unknown);
            return;
        }

        var session = new MuxSession(transport, MuxRole.Relay, new MuxOptions());
        session.OnRotateKey = async message =>
        {
            Offered.Enqueue(message);
            var check = KeyRotation.Verify(message, PlatformKey, "c-1", "a-1", sessionId, out var newKey);
            switch (Behaviour)
            {
                case RotationMode.Take when check == RotationCheck.Valid:
                    PlatformKey = newKey;
                    await session.SendRotateResultAsync(RotateOutcome.Rotated);
                    break;
                case RotationMode.TakeAndDrop when check == RotationCheck.Valid:
                    PlatformKey = newKey;
                    await session.DisposeAsync();
                    break;
                case RotationMode.DropOnly:
                    await session.DisposeAsync();
                    break;
                case RotationMode.Unavailable:
                    await session.SendRotateResultAsync(RotateOutcome.Unavailable, "the key store is away");
                    break;
                default:
                    await session.SendRotateResultAsync(RotateOutcome.Refused, check.ToString());
                    break;
            }
        };
        session.Start();
        Sessions.Enqueue(session);
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var session in Sessions) await session.DisposeAsync();
    }

    private sealed class Directory(RotatingRelay relay) : IAgentDirectory
    {
        public ValueTask<AgentRecord?> FindAsync(string connectorId, string agentId, CancellationToken cancellationToken) =>
            ValueTask.FromResult<AgentRecord?>(new AgentRecord("c-1", "a-1", "org-1", relay.PlatformKey));
    }
}

/// <summary>The whole agent with its state folder, against a platform that replaces keys when it is offered one.</summary>
internal sealed class RotationRig : IAsyncDisposable
{
    public readonly string Folder = Path.Combine(Path.GetTempPath(), "tt-connector-rotation-" + Guid.NewGuid().ToString("N"));
    public readonly Kit.Platform Platform = new();
    public readonly AgentState State;
    public readonly MemoryAuditLog Audit = new();
    public readonly RotatingRelay Relay;
    public readonly AgentRuntime Runtime;
    public readonly AgentRunner Runner;
    private readonly CancellationTokenSource _stop = new();
    private Task _running = Task.CompletedTask;

    /// <param name="rotateAfter">The agent's schedule (default 90 days).</param>
    /// <param name="keyAge">How old the agent's first key is (a new key is five minutes old, as the certificate starts five minutes back).</param>
    public RotationRig(TimeSpan? rotateAfter = null, TimeSpan? answerTimeout = null, AgentConfig? config = null, TimeSpan? keyAge = null)
    {
        State = new AgentState(Folder);
        var identity = State.LoadOrCreateIdentity("test", keyAge is null ? null : new Earlier(keyAge.Value));
        Relay = new RotatingRelay(identity.Certificate.PublicKey.ExportSubjectPublicKeyInfo());
        var pairing = new PairingRecord
        {
            Relay = "https://relay.test", ConnectorId = "c-1", AgentId = "a-1", OrganizationName = "Acme", Confirmed = true,
            Authorities = [Convert.ToBase64String(Platform.Authority.RawData)], AuthorityFingerprint = Fingerprint.Of(Platform.Authority),
        };
        Runtime = new AgentRuntime
        {
            Config = new ConfigWatcher(null, new DnsResolver(), fallback: config ?? new AgentConfig()),
            Identity = identity,
            Pairing = pairing,
            Leaf = new LeafProvider(identity, "c-1", "a-1"),
            Authorities = new AuthorityStore(pairing.Authorities),
            Audit = Audit,
            State = State,
            RotateKeyAfter = rotateAfter ?? TimeSpan.FromDays(90),
            RotationCheckEvery = TimeSpan.FromMilliseconds(100),
            RotationAnswerTimeout = answerTimeout ?? TimeSpan.FromSeconds(10),
        };
        Runner = new AgentRunner(Runtime, Relay.ConnectAsync);
    }

    public byte[] AgentKey => Runtime.Identity.Certificate.PublicKey.ExportSubjectPublicKeyInfo();

    /// <summary>The public key of the identity file in the state folder (what the agent will prove itself with after a restart).</summary>
    public byte[] KeyOnDisk() => AgentIdentity.Import(File.ReadAllBytes(Path.Combine(Folder, "identity.pfx"))).Certificate.PublicKey.ExportSubjectPublicKeyInfo();

    public bool PendingOnDisk => File.Exists(Path.Combine(Folder, "identity.next.pfx"));

    public RotationRig Start()
    {
        _running = Task.Run(() => Runner.RunAsync(_stop.Token), CancellationToken.None);
        return this;
    }

    public async Task<MuxSession> SessionAsync(int number = 1)
    {
        await UntilAsync(() => Relay.Sessions.Count >= number, "the agent's session at the relay");
        return Relay.Sessions.ToArray()[number - 1];
    }

    public static async Task UntilAsync(Func<bool> condition, string what, int seconds = 20)
    {
        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        while (DateTime.UtcNow < deadline)
        {
            if (condition()) return;
            await Task.Delay(20);
        }
        throw new TimeoutException("Gave up waiting for: " + what);
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        try { await _running.WaitAsync(TimeSpan.FromSeconds(10), CancellationToken.None); } catch (Exception e) when (e is TimeoutException or OperationCanceledException) { }
        await Relay.DisposeAsync();
        Platform.Dispose();
        _stop.Dispose();
        try { System.IO.Directory.Delete(Folder, recursive: true); } catch (IOException) { }
    }
}

/// <summary>A clock that is <paramref name="by"/> behind the real one: a key made with it is that much older.</summary>
internal sealed class Earlier(TimeSpan by) : TimeProvider
{
    public override DateTimeOffset GetUtcNow() => base.GetUtcNow() - by;
}

/// <summary>The agent's side of a key rotation over a live session, against a platform that takes, refuses or loses it.</summary>
[Collection("environment")]
public class AgentKeyRotationTests
{
    [Fact]
    public async Task A_request_from_a_person_makes_a_new_key_the_platform_takes_and_every_later_stream_is_sealed_with_it()
    {
        using var echo = Kit.TcpServer.Echo();
        await using var rig = new RotationRig(config: new AgentConfig { Allow = [new AllowEntryConfig { Target = $"127.0.0.1:{echo.Port}" }] }).Start();
        var session = await rig.SessionAsync();
        var oldKey = rig.AgentKey;
        Assert.Equal(oldKey, rig.KeyOnDisk());
        Assert.True(AgentFeatures.Offers((await UntilHelloAsync(rig)).Features, AgentFeatures.RotateKey));

        await session.SendRotateRequestAsync(new RotateRequestMessage(DateTimeOffset.UtcNow));
        await RotationRig.UntilAsync(() => !rig.AgentKey.AsSpan().SequenceEqual(oldKey), "the agent switching to its new key");

        // The platform has the new key, the agent's file has it, the old private key is gone, and nothing is left aside.
        Assert.Equal(rig.AgentKey, rig.Relay.PlatformKey);
        Assert.Equal(rig.AgentKey, rig.KeyOnDisk());
        Assert.False(rig.PendingOnDisk);
        Assert.Equal(1, rig.Runner.Rotator!.Rotations);
        var entry = Assert.Single(rig.Audit.Entries, e => e.Event == "rotate");
        Assert.Equal("rotated", entry.Outcome);

        // A worker that has the new key from the Vault accepts the agent's next stream; one that still has the old key does not.
        var raw = await session.OpenAsync("127.0.0.1", echo.Port, TimeSpan.FromSeconds(5), Kit.Timeout());
        await using var sealedStream = await SealedStream.ConnectAsync(raw, new SealClientOptions
        {
            WorkerCertificate = rig.Platform.Worker, AgentIdentityPublicKey = rig.Relay.PlatformKey, ConnectorId = "c-1", AgentId = "a-1",
        }, Kit.Timeout());
        await sealedStream.WriteAsync("ping"u8.ToArray());
        await sealedStream.FlushAsync();
        Assert.Equal("ping", System.Text.Encoding.UTF8.GetString(await Kit.ReadExactlyAsync(sealedStream, 4, Kit.Timeout())));

        var stale = await session.OpenAsync("127.0.0.1", echo.Port, TimeSpan.FromSeconds(5), Kit.Timeout());
        await Assert.ThrowsAnyAsync<Exception>(async () =>
        {
            await using var refused = await SealedStream.ConnectAsync(stale, new SealClientOptions
            {
                WorkerCertificate = rig.Platform.Worker, AgentIdentityPublicKey = oldKey, ConnectorId = "c-1", AgentId = "a-1",
            }, Kit.Timeout());
            await refused.WriteAsync(new byte[] { 1 }, Kit.Timeout());
            Assert.Equal(0, await refused.ReadAsync(new byte[1], Kit.Timeout()));   // TLS 1.3 lets the worker's side finish first: the agent's leaf is still no good to it
        });
    }

    [Fact]
    public async Task A_key_older_than_the_schedule_is_replaced_by_the_agent_without_being_asked_and_a_young_one_is_left_alone()
    {
        await using var young = new RotationRig(rotateAfter: TimeSpan.FromMinutes(10)).Start();   // a new key is five minutes old
        await using var old = new RotationRig(rotateAfter: TimeSpan.FromMinutes(10), keyAge: TimeSpan.FromHours(1)).Start();
        var oldKey = old.AgentKey;
        await young.SessionAsync();

        await RotationRig.UntilAsync(() => !old.AgentKey.AsSpan().SequenceEqual(oldKey), "the agent replacing its key by itself");

        Assert.Equal(old.AgentKey, old.Relay.PlatformKey);
        Assert.Equal(old.AgentKey, old.KeyOnDisk());
        Assert.StartsWith("the key is", old.Audit.Entries.Single(e => e.Event == "rotate").Detail);
        await Task.Delay(500);   // the new key is five minutes old, so it is left alone: one rotation, not a loop
        Assert.Single(old.Relay.Offered);
        Assert.Empty(young.Relay.Offered);
        Assert.Equal(young.AgentKey, young.Relay.PlatformKey);
    }

    [Fact]
    public async Task A_schedule_of_zero_never_rotates_by_itself_and_a_request_still_does()
    {
        await using var rig = new RotationRig(rotateAfter: TimeSpan.Zero, keyAge: TimeSpan.FromDays(400)).Start();
        var session = await rig.SessionAsync();
        var oldKey = rig.AgentKey;
        await Task.Delay(500);
        Assert.Empty(rig.Relay.Offered);

        await session.SendRotateRequestAsync(new RotateRequestMessage(DateTimeOffset.UtcNow));

        await RotationRig.UntilAsync(() => !rig.AgentKey.AsSpan().SequenceEqual(oldKey), "the agent answering the person's request");
    }

    [Theory]
    [InlineData(RotationMode.Refuse, "refused")]
    [InlineData(RotationMode.Unavailable, "unavailable")]
    public async Task A_key_the_platform_did_not_take_changes_nothing_and_leaves_nothing_behind(RotationMode mode, string outcome)
    {
        await using var rig = new RotationRig().Start();
        rig.Relay.Behaviour = mode;
        var session = await rig.SessionAsync();
        var oldKey = rig.AgentKey;

        await session.SendRotateRequestAsync(new RotateRequestMessage(DateTimeOffset.UtcNow));
        await RotationRig.UntilAsync(() => rig.Audit.Entries.Any(e => e.Event == "rotate"), "the agent recording what became of its key");

        Assert.Equal(outcome, rig.Audit.Entries.Single(e => e.Event == "rotate").Outcome);
        Assert.Equal(oldKey, rig.AgentKey);
        Assert.Equal(oldKey, rig.KeyOnDisk());
        Assert.False(rig.PendingOnDisk);
        Assert.Equal(0, rig.Runner.Rotator!.Rotations);
        Assert.Equal(1, rig.Runner.Sessions);   // the session is not a casualty of it
    }

    [Fact]
    public async Task A_key_the_platform_took_whose_answer_was_lost_is_found_again_at_the_next_connection()
    {
        await using var rig = new RotationRig().Start();
        rig.Relay.Behaviour = RotationMode.TakeAndDrop;
        var session = await rig.SessionAsync();
        var oldKey = rig.AgentKey;

        await session.SendRotateRequestAsync(new RotateRequestMessage(DateTimeOffset.UtcNow));

        // The agent is told nothing; the platform has the new key, so the old one is refused and the agent proves itself with the key it set aside.
        await RotationRig.UntilAsync(() => !rig.AgentKey.AsSpan().SequenceEqual(oldKey), "the agent finding out that the platform took its new key", seconds: 30);
        Assert.Equal(rig.AgentKey, rig.Relay.PlatformKey);
        Assert.Equal(rig.AgentKey, rig.KeyOnDisk());
        Assert.False(rig.PendingOnDisk);
        Assert.False(rig.Relay.Refused.IsEmpty, "the old key was refused once");
        await RotationRig.UntilAsync(() => rig.Relay.Sessions.Count >= 2, "the agent's session with the new key");
    }

    [Fact]
    public async Task A_key_the_platform_never_took_is_forgotten_when_the_old_key_is_welcome_again()
    {
        await using var rig = new RotationRig().Start();
        rig.Relay.Behaviour = RotationMode.DropOnly;
        var session = await rig.SessionAsync();
        var oldKey = rig.AgentKey;

        await session.SendRotateRequestAsync(new RotateRequestMessage(DateTimeOffset.UtcNow));
        await RotationRig.UntilAsync(() => rig.Relay.Offered.Count == 1, "the platform being offered the key");
        await RotationRig.UntilAsync(() => rig.Relay.Sessions.Count >= 2 && !rig.PendingOnDisk, "the agent connecting again and forgetting the key that was never taken", seconds: 30);

        Assert.Equal(oldKey, rig.AgentKey);
        Assert.Equal(oldKey, rig.KeyOnDisk());
    }

    [Fact]
    public async Task A_relay_that_does_not_offer_rotation_is_never_sent_the_frame_that_would_end_its_session()
    {
        await using var rig = new RotationRig(rotateAfter: TimeSpan.FromMinutes(10), keyAge: TimeSpan.FromHours(1));   // due, by its own schedule
        rig.Relay.WelcomeFeatures = null;   // an older relay
        rig.Start();
        await rig.SessionAsync();
        await Task.Delay(500);

        Assert.Empty(rig.Relay.Offered);
        Assert.False(rig.Runner.Rotator!.CanRotate);
        Assert.Null(await rig.Runner.Rotator.RotateAsync("a test", Kit.Timeout()));
        Assert.Empty(rig.Relay.Offered);
        Assert.False(rig.PendingOnDisk);
        Assert.Equal(1, rig.Runner.Sessions);
    }

    [Fact]
    public async Task An_agent_that_has_nowhere_to_keep_a_new_key_does_not_offer_rotation_at_all()
    {
        await using var rig = new RotationRig();
        var withoutState = new AgentRuntime
        {
            Config = rig.Runtime.Config, Identity = rig.Runtime.Identity, Pairing = rig.Runtime.Pairing, Leaf = rig.Runtime.Leaf, Authorities = rig.Runtime.Authorities, Audit = rig.Audit,
        };
        var runner = new AgentRunner(withoutState, rig.Relay.ConnectAsync);
        using var stop = new CancellationTokenSource();
        var running = Task.Run(() => runner.RunAsync(stop.Token));
        await rig.SessionAsync();

        Assert.Null(rig.Relay.Hellos.First().Features);
        await stop.CancelAsync();
        await running.WaitAsync(TimeSpan.FromSeconds(10));
    }

    private static async Task<Hello> UntilHelloAsync(RotationRig rig)
    {
        await RotationRig.UntilAsync(() => !rig.Relay.Hellos.IsEmpty, "the agent's hello");
        return rig.Relay.Hellos.First();
    }
}

using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace TetherTrade.Connector.Protocol;

/// <summary>An agent's identity: a key pair and the self-signed certificate that carries its public half. The private key never leaves the machine.</summary>
public sealed class AgentIdentity : IDisposable
{
    public AgentIdentity(X509Certificate2 certificateWithKey)
    {
        if (!certificateWithKey.HasPrivateKey) throw new ArgumentException("The identity needs its private key.", nameof(certificateWithKey));
        Certificate = certificateWithKey;
    }

    public X509Certificate2 Certificate { get; }

    public static AgentIdentity Create(string name, TimeProvider? time = null) => new(CertificateFactory.CreateIdentity(name, time));

    /// <summary>The identity as bytes for the agent's state file (PFX, no password: the file is the agent's own, mode 0600).</summary>
    public byte[] Export() => Certificate.Export(X509ContentType.Pfx);

    public static AgentIdentity Import(ReadOnlySpan<byte> pfx) => new(X509CertificateLoader.LoadPkcs12(pfx, null, X509KeyStorageFlags.Exportable));

    public byte[] Sign(ReadOnlySpan<byte> data)
    {
        using var key = Certificate.GetECDsaPrivateKey() ?? throw new InvalidOperationException("The identity has no ECDSA key.");
        return key.SignData(data, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
    }

    public void Dispose() => Certificate.Dispose();
}

/// <summary>An agent as the platform knows it (the Vault's record): the relay checks a proof against its identity <b>public key</b>, the only thing the platform keeps of an agent.</summary>
/// <param name="ConnectorId">The connector the agent belongs to.</param>
/// <param name="AgentId">The agent.</param>
/// <param name="OrganizationId">The organization the connector belongs to.</param>
/// <param name="IdentityPublicKey">The agent's ECDSA P-256 identity key, DER <c>SubjectPublicKeyInfo</c> (the Vault stores it as base64).</param>
/// <param name="Revoked">Whether the agent, or its whole connector, was revoked.</param>
public sealed record AgentRecord(string ConnectorId, string AgentId, string OrganizationId, byte[] IdentityPublicKey, bool Revoked = false)
{
    /// <summary>A record for an agent whose identity certificate is at hand (tests, the agent itself).</summary>
    public static AgentRecord FromCertificate(string connectorId, string agentId, string organizationId, X509Certificate2 identity, bool revoked = false) =>
        new(connectorId, agentId, organizationId, identity.PublicKey.ExportSubjectPublicKeyInfo(), revoked);
}

/// <summary>Where the relay finds an agent's record (the Vault, cached 60 s and dropped when it says an agent was revoked or rotated).</summary>
public interface IAgentDirectory
{
    ValueTask<AgentRecord?> FindAsync(string connectorId, string agentId, CancellationToken cancellationToken);
}

/// <summary>The data an agent signs: bound to this connector and agent, this nonce, this relay and this protocol, so a captured proof is of no use anywhere else.</summary>
public static class ProofData
{
    public const string Label = "tt-connector-v1";

    public static byte[] Build(string connectorId, string agentId, ReadOnlySpan<byte> nonce, string relayId, int protocol, long time)
    {
        using var stream = new MemoryStream();
        Write(stream, Encoding.UTF8.GetBytes(Label));
        Write(stream, Encoding.UTF8.GetBytes(connectorId));
        Write(stream, Encoding.UTF8.GetBytes(agentId));
        Write(stream, nonce);
        Write(stream, Encoding.UTF8.GetBytes(relayId));
        var tail = new byte[12];
        BinaryPrimitives.WriteInt32BigEndian(tail, protocol);
        BinaryPrimitives.WriteInt64BigEndian(tail.AsSpan(4), time);
        stream.Write(tail);
        return stream.ToArray();
    }

    internal static void Write(MemoryStream stream, ReadOnlySpan<byte> field)
    {
        Span<byte> length = stackalloc byte[2];
        BinaryPrimitives.WriteUInt16BigEndian(length, checked((ushort)field.Length));
        stream.Write(length);
        stream.Write(field);
    }
}

/// <summary>The relay refused the agent (it says why with a drain frame): the agent decides from the reason whether to try again.</summary>
public sealed class HandshakeRefusedException(GoAwayReason reason, TimeSpan retryAfter) : IOException($"The relay refused the session: {reason}.")
{
    public GoAwayReason Reason { get; } = reason;
    public TimeSpan RetryAfter { get; } = retryAfter;
}

/// <summary>The agent's side of the handshake: hello, then a signed proof of the relay's challenge, then the relay's welcome.</summary>
public static class AgentHandshake
{
    public const int Protocol = 1;

    public static async Task<Welcome> RunAsync(IFrameTransport transport, AgentIdentity identity, Hello hello, CancellationToken cancellationToken)
    {
        await transport.SendAsync(Frame.Control(FrameType.Hello, ProtocolJson.Write(ProtocolJson.Default.Hello, hello)), cancellationToken).ConfigureAwait(false);

        var challengeFrame = await ReceiveAsync(transport, FrameType.Challenge, cancellationToken).ConfigureAwait(false);
        var challenge = ProtocolJson.Read(ProtocolJson.Default.Challenge, challengeFrame.Payload);
        if (challenge.Protocol != Protocol || !hello.Protocols.Contains(challenge.Protocol)) throw new ProtocolViolationException("The relay chose a protocol the agent did not offer.");
        var nonce = Convert.FromBase64String(challenge.Nonce);
        if (nonce.Length < 16) throw new ProtocolViolationException("The relay's nonce is too short.");

        var proof = identity.Sign(ProofData.Build(hello.ConnectorId, hello.AgentId, nonce, challenge.RelayId, challenge.Protocol, challenge.Time));
        await transport.SendAsync(Frame.Control(FrameType.Proof, proof), cancellationToken).ConfigureAwait(false);

        var welcomeFrame = await ReceiveAsync(transport, FrameType.Welcome, cancellationToken).ConfigureAwait(false);
        return ProtocolJson.Read(ProtocolJson.Default.Welcome, welcomeFrame.Payload);
    }

    private static async Task<Frame> ReceiveAsync(IFrameTransport transport, FrameType expected, CancellationToken cancellationToken)
    {
        var frame = await transport.ReceiveAsync(cancellationToken).ConfigureAwait(false) ?? throw new IOException("The relay closed the connection during the handshake.");
        if (frame.Type == FrameType.GoAway)
        {
            var (reason, after) = Payloads.ReadGoAway(frame.Payload.Span);
            throw new HandshakeRefusedException(reason, after);
        }
        return frame.Type == expected ? frame : throw new ProtocolViolationException($"Expected {expected} and got {frame.Type}.");
    }
}

/// <summary>What the relay decides after the agent proved who it is: let it in (with the session's numbers) or turn it away.</summary>
public sealed record WelcomeDecision(Welcome? Welcome, GoAwayReason? Refusal = null, TimeSpan RetryAfter = default)
{
    public static WelcomeDecision Accept(Welcome welcome) => new(welcome);
    public static WelcomeDecision Refuse(GoAwayReason reason, TimeSpan retryAfter = default) => new(null, reason, retryAfter);
}

/// <summary>An agent that proved who it is.</summary>
public sealed record AcceptedAgent(AgentRecord Record, Hello Hello, Welcome Welcome);

/// <summary>The relay's side of the handshake.</summary>
public static class RelayHandshake
{
    /// <summary>How long a proof may take after the challenge.</summary>
    public static readonly TimeSpan ProofWindow = TimeSpan.FromSeconds(30);

    /// <param name="transport">The agent's session, not yet spoken on.</param>
    /// <param name="relayId">Names this relay pod in the proof, so a proof captured here is no good at another pod.</param>
    /// <param name="directory">The relay's list of agents (the Vault's, behind it): who may connect and what key proves it.</param>
    /// <param name="decide">Called with the proven agent: plan limits, the lowest protocol, authority certificates to hand over.</param>
    /// <param name="time">The clock (tests give their own).</param>
    /// <param name="cancellationToken">Cancels the handshake.</param>
    /// <returns>The accepted agent, or null when the agent was turned away (it has been told).</returns>
    public static async Task<AcceptedAgent?> AcceptAsync(
        IFrameTransport transport, string relayId, IAgentDirectory directory, Func<AgentRecord, Hello, ValueTask<WelcomeDecision>> decide,
        TimeProvider? time = null, CancellationToken cancellationToken = default)
    {
        time ??= TimeProvider.System;
        var first = await transport.ReceiveAsync(cancellationToken).ConfigureAwait(false);
        if (first is null) return null;
        if (first.Value.Type != FrameType.Hello) { await RefuseAsync(transport, GoAwayReason.Protocol, default).ConfigureAwait(false); return null; }

        Hello hello;
        try { hello = ProtocolJson.Read(ProtocolJson.Default.Hello, first.Value.Payload); }
        catch (ProtocolViolationException) { await RefuseAsync(transport, GoAwayReason.Protocol, default).ConfigureAwait(false); return null; }
        if (!hello.Protocols.Contains(AgentHandshake.Protocol)) { await RefuseAsync(transport, GoAwayReason.UpdateRequired, default).ConfigureAwait(false); return null; }

        var record = await directory.FindAsync(hello.ConnectorId, hello.AgentId, cancellationToken).ConfigureAwait(false);
        if (record is null) { await RefuseAsync(transport, GoAwayReason.Unknown, TimeSpan.FromMinutes(5)).ConfigureAwait(false); return null; }
        if (record.Revoked) { await RefuseAsync(transport, GoAwayReason.Revoked, default).ConfigureAwait(false); return null; }

        var nonce = RandomNumberGenerator.GetBytes(32);
        var issuedAt = time.GetUtcNow().ToUnixTimeMilliseconds();
        var challenge = new Challenge(Convert.ToBase64String(nonce), relayId, issuedAt, AgentHandshake.Protocol);
        await transport.SendAsync(Frame.Control(FrameType.Challenge, ProtocolJson.Write(ProtocolJson.Default.Challenge, challenge)), cancellationToken).ConfigureAwait(false);

        using var window = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        window.CancelAfter(ProofWindow);
        Frame? proofFrame;
        try { proofFrame = await transport.ReceiveAsync(window.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { await RefuseAsync(transport, GoAwayReason.Protocol, default).ConfigureAwait(false); return null; }
        if (proofFrame is null || proofFrame.Value.Type != FrameType.Proof || !ProofIsValid(record, hello, nonce, relayId, issuedAt, proofFrame.Value.Payload.Span))
        {
            // The same answer as an agent that is not known: the relay does not say which part was wrong.
            await RefuseAsync(transport, GoAwayReason.Unknown, TimeSpan.FromMinutes(1)).ConfigureAwait(false);
            return null;
        }

        var decision = await decide(record, hello).ConfigureAwait(false);
        if (decision.Welcome is null)
        {
            await RefuseAsync(transport, decision.Refusal ?? GoAwayReason.Plan, decision.RetryAfter).ConfigureAwait(false);
            return null;
        }
        await transport.SendAsync(Frame.Control(FrameType.Welcome, ProtocolJson.Write(ProtocolJson.Default.Welcome, decision.Welcome)), cancellationToken).ConfigureAwait(false);
        return new AcceptedAgent(record, hello, decision.Welcome);
    }

    private static bool ProofIsValid(AgentRecord record, Hello hello, byte[] nonce, string relayId, long issuedAt, ReadOnlySpan<byte> signature)
    {
        if (signature.Length != 64) return false;
        using var key = ECDsa.Create();
        try { key.ImportSubjectPublicKeyInfo(record.IdentityPublicKey, out _); }
        catch (CryptographicException) { return false; }
        if (key.KeySize != 256) return false;
        var data = ProofData.Build(hello.ConnectorId, hello.AgentId, nonce, relayId, AgentHandshake.Protocol, issuedAt);
        return key.VerifyData(data, signature, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
    }

    /// <summary>Tells an agent to go away (and when to come back) on a transport that has not become a session: the relay could not decide about it (the Vault was out of reach).</summary>
    public static Task SendGoAwayAsync(IFrameTransport transport, GoAwayReason reason, TimeSpan retryAfter) => RefuseAsync(transport, reason, retryAfter);

    private static async Task RefuseAsync(IFrameTransport transport, GoAwayReason reason, TimeSpan retryAfter)
    {
        try { await transport.SendAsync(new Frame(FrameType.GoAway, 0, Payloads.GoAway(reason, retryAfter)), CancellationToken.None).ConfigureAwait(false); }
        catch (Exception e) when (e is IOException or ObjectDisposedException)
        {
            // The agent has already gone: there is nobody left to tell, and the caller ends the handshake either way.
        }
    }
}

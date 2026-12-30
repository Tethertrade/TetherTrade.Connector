using System.Text.Json;
using System.Text.Json.Serialization;

namespace TetherTrade.Connector.Protocol;

/// <summary>The payload of an <see cref="FrameType.Open"/> frame.</summary>
/// <param name="Host">The name or address the agent resolves and checks against its allowlist.</param>
/// <param name="Port">The port.</param>
/// <param name="DeadlineMs">How long the opener waits for <c>OPENED</c>: the agent gives up connecting after it.</param>
public sealed record OpenMessage(string Host, int Port, int DeadlineMs);

/// <summary>What the agent says about its own limits (information for the relay, enforced by the agent).</summary>
public sealed record AgentLimits(int MaxStreams, double OpensPerSecond);

/// <summary>
/// What a peer can do beyond the first version of protocol 1, said in the hello (the agent) and in the welcome (the relay). A peer sends a frame that came with a feature only to a peer that offered it:
/// an older peer ends the session at a frame type it does not know.
/// </summary>
public static class AgentFeatures
{
    /// <summary>Key rotation over the session: <see cref="FrameType.RotateRequest"/>, <see cref="FrameType.RotateKey"/> and <see cref="FrameType.RotateResult"/>.</summary>
    public const string RotateKey = "rotate-key";

    /// <summary>Everything this build of the protocol library offers.</summary>
    public static readonly string[] All = [RotateKey];

    /// <summary>Whether <paramref name="features"/> (null for a peer that offered none) names <paramref name="feature"/>.</summary>
    public static bool Offers(string[]? features, string feature) => features is not null && Array.IndexOf(features, feature) >= 0;
}

/// <summary>The agent's first frame. The allowlist is reported for display and as a routing hint; it is never trusted. <c>Features</c> are what the agent can do beyond the first version (<see cref="AgentFeatures"/>); an older agent sends none.</summary>
public sealed record Hello(
    int[] Protocols, string ConnectorId, string AgentId, string AgentVersion, string Os, string Arch, string Host, string[] Allow,
    AgentLimits Limits, string? AuthorityFingerprint, string[]? Features = null);

/// <summary>The relay's answer to a hello: a nonce the agent signs, bound to this relay and protocol.</summary>
public sealed record Challenge(string Nonce, string RelayId, long Time, int Protocol);

/// <summary>What the plan lets this agent's organization do (the relay enforces it).</summary>
public sealed record SessionLimits(int MaxStreams, double OpensPerSecond, long BytesPerSecond);

/// <summary>The relay's last handshake frame. <c>Authorities</c> are base64 certificates the agent adds only when one it already trusts signed them. <c>Features</c> are what the relay can do beyond the first version (<see cref="AgentFeatures"/>); an older relay sends none.</summary>
public sealed record Welcome(
    string SessionId, int Protocol, int MinProtocol, int InitialWindow, int MaxFrame, int PingIntervalMs, SessionLimits Limits, string[] Authorities, string? Message, string[]? Features = null);

/// <summary>The payload of a <see cref="FrameType.RotateRequest"/>: when a person asked (the agent writes it in its log; asking twice only moves the time).</summary>
public sealed record RotateRequestMessage(DateTimeOffset RequestedAt);

/// <summary>
/// The payload of a <see cref="FrameType.RotateKey"/>: the agent's new identity public key (DER <c>SubjectPublicKeyInfo</c>, base64) and two ECDSA P-256 / SHA-256 signatures (IEEE P1363, base64) over the same
/// data (<see cref="RotationData"/>): one by the key being replaced, which shows the session's agent made it, and one by the new key, which shows the agent holds it.
/// </summary>
public sealed record RotateKeyMessage(string PublicKey, string Signature, string ProofOfPossession);

/// <summary>The agent's pairing call (<c>POST /v1/pair</c> at the relay): a one-use code and the agent's identity certificate.</summary>
public sealed record PairRequest(string Code, string IdentityCertificate, string Host, string Version, string Os, string Arch);

/// <summary>What pairing returns; the agent shows the organization's name and the authority's fingerprint to the person who runs it.</summary>
public sealed record PairResponse(string ConnectorId, string AgentId, string OrganizationName, string[] AuthorityCertificates);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull, WriteIndented = false)]
[JsonSerializable(typeof(OpenMessage))]
[JsonSerializable(typeof(Hello))]
[JsonSerializable(typeof(Challenge))]
[JsonSerializable(typeof(Welcome))]
[JsonSerializable(typeof(PairRequest))]
[JsonSerializable(typeof(PairResponse))]
[JsonSerializable(typeof(RotateRequestMessage))]
[JsonSerializable(typeof(RotateKeyMessage))]
public sealed partial class ProtocolJson : JsonSerializerContext
{
    internal static byte[] Write<T>(System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> info, T value) => JsonSerializer.SerializeToUtf8Bytes(value, info);

    internal static T Read<T>(System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> info, ReadOnlyMemory<byte> payload) where T : class
    {
        try { return JsonSerializer.Deserialize(payload.Span, info) ?? throw new ProtocolViolationException("A control frame is empty."); }
        catch (JsonException e) { throw new ProtocolViolationException("A control frame is not valid: " + e.Message); }
    }
}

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

/// <summary>The agent's first frame. The allowlist is reported for display and as a routing hint; it is never trusted.</summary>
public sealed record Hello(
    int[] Protocols, string ConnectorId, string AgentId, string AgentVersion, string Os, string Arch, string Host, string[] Allow,
    AgentLimits Limits, string? AuthorityFingerprint);

/// <summary>The relay's answer to a hello: a nonce the agent signs, bound to this relay and protocol.</summary>
public sealed record Challenge(string Nonce, string RelayId, long Time, int Protocol);

/// <summary>What the plan lets this agent's organization do (the relay enforces it).</summary>
public sealed record SessionLimits(int MaxStreams, double OpensPerSecond, long BytesPerSecond);

/// <summary>The relay's last handshake frame. <c>Authorities</c> are base64 certificates the agent adds only when one it already trusts signed them.</summary>
public sealed record Welcome(
    string SessionId, int Protocol, int MinProtocol, int InitialWindow, int MaxFrame, int PingIntervalMs, SessionLimits Limits, string[] Authorities, string? Message);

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
public sealed partial class ProtocolJson : JsonSerializerContext
{
    internal static byte[] Write<T>(System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> info, T value) => JsonSerializer.SerializeToUtf8Bytes(value, info);

    internal static T Read<T>(System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> info, ReadOnlyMemory<byte> payload) where T : class
    {
        try { return JsonSerializer.Deserialize(payload.Span, info) ?? throw new ProtocolViolationException("A control frame is empty."); }
        catch (JsonException e) { throw new ProtocolViolationException("A control frame is not valid: " + e.Message); }
    }
}

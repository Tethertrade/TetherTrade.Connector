using System.Text.Json;
using System.Text.Json.Serialization;

namespace TetherTrade.Connector.Agent;

/// <summary>
/// The agent's local file (<c>connector.json</c>; comments and trailing commas are allowed). What the agent may reach is decided here and nowhere else: the
/// protocol has no message that changes it. The agent reads the file again when it changes.
/// </summary>
internal sealed class AgentConfig
{
    /// <summary>The relay's address, <c>https://connect.example.com</c> (pairing) and <c>wss://</c> (the session) are derived from it.</summary>
    public string? Relay { get; set; }
    /// <summary>Where the agent keeps its identity and its pairing. Default: <c>/data</c> in the image, the user's own folder otherwise.</summary>
    public string? State { get; set; }
    /// <summary>The targets the agent may open a connection to. Deny by default: an empty list reaches nothing.</summary>
    public List<AllowEntryConfig> Allow { get; set; } = [];
    public int MaxStreams { get; set; } = 64;
    public double OpensPerSecond { get; set; } = 20;
    public AuditConfig Audit { get; set; } = new();
    /// <summary>The organization's name as the pairing reported it: typing it here is the local person's "yes" (a headless install has no one to ask).</summary>
    public string? ConfirmOrganization { get; set; }
    /// <summary>
    /// How old the identity key may get before the agent replaces it by itself (a new key pair, offered to the relay over the session, signed with the old one). Default 90 days; 0 turns the schedule off (the key is
    /// then replaced only when a person asks for it in the Portal). Read at start.
    /// </summary>
    public int RotateKeyAfterDays { get; set; } = 90;
}

internal sealed class AuditConfig
{
    /// <summary>The audit log of every stream (time, target, outcome, bytes, duration; never content). Default: <c>audit.log</c> in the state folder; "-" is the console.</summary>
    public string? Path { get; set; }
    public long MaxBytes { get; set; } = 10 * 1024 * 1024;
    public int Keep { get; set; } = 5;
}

/// <summary>One target. In the file it is a string (<c>"homeassistant.local:8123"</c>) or an object when it needs more.</summary>
[JsonConverter(typeof(AllowEntryConverter))]
internal sealed class AllowEntryConfig
{
    /// <summary><c>name:port</c>, <c>address:port</c>, <c>network/length:port</c>, with a port range as <c>7048-7049</c>; an IPv6 address in brackets.</summary>
    public string Target { get; set; } = "";
    /// <summary>The agent holds the system's credential and adds it to every request (the second credential mode); the cloud never sees it.</summary>
    public InjectConfig? Inject { get; set; }
    /// <summary>With <see cref="Inject"/>: the agent speaks TLS to the target itself (the worker sends plain HTTP inside the sealed stream).</summary>
    public bool Tls { get; set; }
    /// <summary>With <see cref="Tls"/>: the SHA-256 fingerprint of the target's certificate, for a system with its own certificate.</summary>
    public string? TlsFingerprint { get; set; }
    /// <summary>With <see cref="Inject"/>: only these methods (default: all).</summary>
    public List<string>? Methods { get; set; }
    /// <summary>With <see cref="Inject"/>: only these paths; a trailing <c>*</c> matches a prefix (default: all).</summary>
    public List<string>? Paths { get; set; }
}

internal sealed class InjectConfig
{
    public string Header { get; set; } = "Authorization";
    /// <summary>The value, with <c>${file:/path}</c> and <c>${env:NAME}</c> read when the stream opens: <c>Bearer ${file:/run/secrets/ha-token}</c>.</summary>
    public string Value { get; set; } = "";
}

/// <summary>The object form of an entry (a type of its own, so the converter does not call itself).</summary>
internal sealed class AllowEntryBody
{
    public string Target { get; set; } = "";
    public InjectConfig? Inject { get; set; }
    public bool Tls { get; set; }
    public string? TlsFingerprint { get; set; }
    public List<string>? Methods { get; set; }
    public List<string>? Paths { get; set; }
}

internal sealed class AllowEntryConverter : JsonConverter<AllowEntryConfig>
{
    public override AllowEntryConfig Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.String) return new AllowEntryConfig { Target = reader.GetString() ?? "" };
        var body = JsonSerializer.Deserialize(ref reader, AgentJson.Default.AllowEntryBody) ?? throw new JsonException("An allow entry is empty.");
        return new AllowEntryConfig { Target = body.Target, Inject = body.Inject, Tls = body.Tls, TlsFingerprint = body.TlsFingerprint, Methods = body.Methods, Paths = body.Paths };
    }

    public override void Write(Utf8JsonWriter writer, AllowEntryConfig value, JsonSerializerOptions options)
    {
        if (value.Inject is null && !value.Tls && value.Methods is null && value.Paths is null) { writer.WriteStringValue(value.Target); return; }
        JsonSerializer.Serialize(writer, new AllowEntryBody { Target = value.Target, Inject = value.Inject, Tls = value.Tls, TlsFingerprint = value.TlsFingerprint, Methods = value.Methods, Paths = value.Paths }, AgentJson.Default.AllowEntryBody);
    }
}

/// <summary>What pairing leaves in the state folder (no secret: the identity key is its own file).</summary>
internal sealed class PairingRecord
{
    public string Relay { get; set; } = "";
    public string ConnectorId { get; set; } = "";
    public string AgentId { get; set; } = "";
    public string OrganizationName { get; set; } = "";
    /// <summary>The platform's authority certificates (base64 DER) the agent trusts to sign workers' certificates.</summary>
    public List<string> Authorities { get; set; } = [];
    public string AuthorityFingerprint { get; set; } = "";
    /// <summary>The local person said yes (<c>confirm</c>, or <c>confirmOrganization</c> in the file).</summary>
    public bool Confirmed { get; set; }
}

/// <summary>One line of the audit log: what was asked, what the agent did, how much moved. Never content, never a credential.</summary>
internal sealed record AuditEntry(
    DateTimeOffset Time, string Event, string? Target, string? Entry, string Outcome, long BytesToTarget, long BytesFromTarget, double DurationMs, string? Organization, string? Detail);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, PropertyNameCaseInsensitive = true, ReadCommentHandling = JsonCommentHandling.Skip,
    AllowTrailingCommas = true, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull, WriteIndented = true)]
[JsonSerializable(typeof(AgentConfig))]
[JsonSerializable(typeof(AllowEntryBody))]
[JsonSerializable(typeof(PairingRecord))]
internal sealed partial class AgentJson : JsonSerializerContext;

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull, WriteIndented = false)]
[JsonSerializable(typeof(AuditEntry))]
internal sealed partial class AuditJson : JsonSerializerContext;

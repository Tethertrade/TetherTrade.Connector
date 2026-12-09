using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using TetherTrade.Connector.Protocol;

namespace TetherTrade.Connector.Agent;

/// <summary>Where the agent writes what it must remember between runs, and how it protects it.</summary>
internal sealed class AgentState(string directory)
{
    public string Directory { get; } = directory;
    private string IdentityPath => Path.Combine(Directory, "identity.pfx");
    private string PairingPath => Path.Combine(Directory, "pairing.json");

    public static string DefaultDirectory()
    {
        var fromEnvironment = Environment.GetEnvironmentVariable("TT_CONNECTOR_STATE");
        if (!string.IsNullOrWhiteSpace(fromEnvironment)) return fromEnvironment;
        if (Directory_Exists("/data")) return "/data";
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".tt-connector");
    }

    private static bool Directory_Exists(string path) => System.IO.Directory.Exists(path);

    /// <summary>The agent's identity: made at the first start. Its private key stays in this file (mode 0600 where the system has modes).</summary>
    public AgentIdentity LoadOrCreateIdentity(string host, TimeProvider? time = null)
    {
        System.IO.Directory.CreateDirectory(Directory);
        if (File.Exists(IdentityPath)) return AgentIdentity.Import(File.ReadAllBytes(IdentityPath));
        var identity = AgentIdentity.Create($"tt-connector agent on {host}", time);
        WriteSecret(IdentityPath, identity.Export());
        return identity;
    }

    public bool HasIdentity => File.Exists(IdentityPath);

    public PairingRecord? LoadPairing() =>
        File.Exists(PairingPath) ? JsonSerializer.Deserialize(File.ReadAllText(PairingPath), AgentJson.Default.PairingRecord) : null;

    public void SavePairing(PairingRecord record)
    {
        System.IO.Directory.CreateDirectory(Directory);
        WriteAtomically(PairingPath, JsonSerializer.SerializeToUtf8Bytes(record, AgentJson.Default.PairingRecord));
    }

    private static void WriteSecret(string path, byte[] bytes)
    {
        var temp = path + ".tmp";
        File.WriteAllBytes(temp, bytes);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(temp, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        File.Move(temp, path, overwrite: true);
    }

    private static void WriteAtomically(string path, byte[] bytes)
    {
        var temp = path + ".tmp";
        File.WriteAllBytes(temp, bytes);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(temp, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        File.Move(temp, path, overwrite: true);
    }
}

/// <summary>The agent's TLS leaf for sealed streams: signed by the identity key, valid 48 hours and replaced every 24, with a new key each time.</summary>
internal sealed class LeafProvider(AgentIdentity identity, string connectorId, string agentId, TimeProvider? time = null)
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly object _gate = new();
    private X509Certificate2? _current;
    private DateTimeOffset _issuedAt;

    public int Issued { get; private set; }

    public X509Certificate2 Current
    {
        get
        {
            lock (_gate)
            {
                var now = _time.GetUtcNow();
                if (_current is null || now - _issuedAt >= CertificateProfile.AgentLeafRenewAfter)
                {
                    _current = CertificateFactory.IssueAgentLeaf(identity.Certificate, connectorId, agentId, time: _time);
                    _issuedAt = now;
                    Issued++;
                }
                return _current;
            }
        }
    }
}

/// <summary>The authority certificates the agent trusts. New ones are added only when one it already trusts signed them (the platform rotating its authority).</summary>
internal sealed class AuthorityStore
{
    private readonly object _gate = new();
    private List<X509Certificate2> _trusted;

    public AuthorityStore(IEnumerable<string> base64Certificates) => _trusted = [.. base64Certificates.Select(CertificateFactory.Load)];

    public IReadOnlyCollection<X509Certificate2> Trusted { get { lock (_gate) return _trusted.ToArray(); } }

    /// <returns>The certificates that were added.</returns>
    public IReadOnlyList<string> AddSigned(IEnumerable<string> candidates, TimeProvider? time = null)
    {
        var added = new List<string>();
        lock (_gate)
        {
            foreach (var candidate in candidates)
            {
                X509Certificate2 certificate;
                try { certificate = CertificateFactory.Load(candidate); }
                // What the relay hands over is data from outside: anything that is not a certificate is skipped, never a reason to stop.
                catch (Exception e) when (e is System.Security.Cryptography.CryptographicException or FormatException or ArgumentException) { continue; }
                if (_trusted.Any(t => t.RawData.AsSpan().SequenceEqual(certificate.RawData))) continue;
                if (!CertificateTrust.AuthorityIsAcceptable(certificate, _trusted, time)) continue;
                _trusted.Add(certificate);
                added.Add(candidate);
            }
            var now = (time ?? TimeProvider.System).GetUtcNow();
            _trusted = [.. _trusted.Where(t => t.NotAfter.ToUniversalTime() > now.UtcDateTime)];
        }
        return added;
    }

    public IReadOnlyList<string> AsBase64() => [.. Trusted.Select(t => Convert.ToBase64String(t.RawData))];
}

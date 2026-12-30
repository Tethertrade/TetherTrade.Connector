using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using TetherTrade.Connector.Protocol;

namespace TetherTrade.Connector.Agent;

/// <summary>Where the agent writes what it must remember between runs, and how it protects it.</summary>
internal sealed class AgentState(string directory)
{
    public string Directory { get; } = directory;
    private string IdentityPath => Path.Combine(Directory, "identity.pfx");
    private string PendingIdentityPath => Path.Combine(Directory, "identity.next.pfx");
    private string PairingPath => Path.Combine(Directory, "pairing.json");

    public static string DefaultDirectory()
    {
        var fromEnvironment = Environment.GetEnvironmentVariable("TT_CONNECTOR_STATE");
        if (!string.IsNullOrWhiteSpace(fromEnvironment)) return fromEnvironment;
        if (InstalledService.Exists()) return InstalledService.StateFolder;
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

    /// <summary>When the identity file was last written: when the key was made, or when a new one took its place.</summary>
    public DateTime IdentityMadeAt() => File.GetLastWriteTimeUtc(IdentityPath);

    /// <summary>
    /// A new identity for a key rotation, written to its own file before anything is offered: when the platform has taken the key but the answer never reached this machine (the session broke), the agent still has the key
    /// it must now prove itself with (<see cref="HasPendingIdentity"/>). Replaces an older one that was never used.
    /// </summary>
    public AgentIdentity CreatePendingIdentity(string host, TimeProvider? time = null)
    {
        System.IO.Directory.CreateDirectory(Directory);
        var identity = AgentIdentity.Create($"tt-connector agent on {host}", time);
        WriteSecret(PendingIdentityPath, identity.Export());
        return identity;
    }

    /// <summary>Whether a key was offered and its answer has not been seen: the platform may or may not have taken it.</summary>
    public bool HasPendingIdentity => File.Exists(PendingIdentityPath);

    public AgentIdentity? LoadPendingIdentity() => HasPendingIdentity ? AgentIdentity.Import(File.ReadAllBytes(PendingIdentityPath)) : null;

    /// <summary>The platform has the new key: it becomes the identity, in one move, and the old private key is gone from this machine.</summary>
    public void PromotePendingIdentity() => File.Move(PendingIdentityPath, IdentityPath, overwrite: true);

    /// <summary>The platform did not take the key (or never saw it): the file goes, a later rotation makes another.</summary>
    public void DiscardPendingIdentity()
    {
        try { File.Delete(PendingIdentityPath); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { AgentLog.Warn($"A key that was never used could not be removed: {e.Message}"); }
    }

    public PairingRecord? LoadPairing() =>
        File.Exists(PairingPath) ? JsonSerializer.Deserialize(File.ReadAllText(PairingPath), AgentJson.Default.PairingRecord) : null;

    public void SavePairing(PairingRecord record)
    {
        System.IO.Directory.CreateDirectory(Directory);
        WriteSecret(PairingPath, JsonSerializer.SerializeToUtf8Bytes(record, AgentJson.Default.PairingRecord));   // kept as privately as the keys: written next to the file, owner-only, then moved into place
    }

    private static void WriteSecret(string path, byte[] bytes)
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
                    _current = OperatingSystem.IsMacOS() ? WithKeyInMemory() : CertificateFactory.IssueAgentLeaf(identity.Certificate, connectorId, agentId, time: _time);
                    _issuedAt = now;
                    Issued++;
                }
                return _current;
            }
        }
    }

    private X509Certificate2 WithKeyInMemory()
    {
        var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var leaf = CertificateFactory.IssueAgentLeaf(identity.Certificate, key, connectorId, agentId, time: _time);
        KeysInMemory.Keep(leaf, key);
        return leaf;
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

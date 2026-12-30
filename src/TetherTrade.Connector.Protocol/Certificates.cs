using System.Formats.Asn1;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace TetherTrade.Connector.Protocol;

/// <summary>
/// The certificate profile of sealed streams (docs/protocol.md, "Sealed streams"): the agent's identity (a self-signed ECDSA P-256 certificate that is also its
/// certificate authority), the agent's short-lived TLS leaf, the authority of the platform (the Vault) and the worker's certificate it issues. The Vault
/// follows the same profile when it issues a worker's certificate; <see cref="CertificateFactory.IssueWorkerCertificate"/> is that profile in code.
/// </summary>
public static class CertificateProfile
{
    public const string ServerAuth = "1.3.6.1.5.5.7.3.1";
    public const string ClientAuth = "1.3.6.1.5.5.7.3.2";
    public const string SubjectAltName = "2.5.29.17";

    /// <summary>How long an agent's TLS leaf is valid, and how often the agent replaces it (half of that): key rotation without anyone's help.</summary>
    public static readonly TimeSpan AgentLeafValidity = TimeSpan.FromHours(48);
    public static readonly TimeSpan AgentLeafRenewAfter = TimeSpan.FromHours(24);
    /// <summary>The longest a worker's certificate is valid (the Vault issues it for less).</summary>
    public static readonly TimeSpan WorkerCertificateMaxValidity = TimeSpan.FromMinutes(15);

    /// <summary>The name inside an agent's leaf: <c>urn:tt-connector:{connector}:{agent}</c>.</summary>
    public static string AgentUri(string connectorId, string agentId) => $"urn:tt-connector:{connectorId}:{agentId}";
    /// <summary>The names inside a worker's certificate: the connector it may talk to and the organization the call acts for.</summary>
    public static string ConnectorUri(string connectorId) => $"urn:tt-connector:{connectorId}";
    public static string OrganizationUri(string organizationId) => $"urn:tt-organization:{organizationId}";
}

/// <summary>Makes and issues the certificates of the profile. ECDSA P-256 with SHA-256 throughout.</summary>
public static class CertificateFactory
{
    /// <summary>A new identity: a self-signed certificate that may sign leaves, valid for ten years, with its private key.</summary>
    public static X509Certificate2 CreateIdentity(string commonName, TimeProvider? time = null) => CreateSelfSignedAuthority(commonName, TimeSpan.FromDays(3650), time);

    /// <summary>A new self-signed authority (the platform's stream authority is one; so is an agent's identity).</summary>
    public static X509Certificate2 CreateSelfSignedAuthority(string commonName, TimeSpan validity, TimeProvider? time = null)
    {
        var now = (time ?? TimeProvider.System).GetUtcNow();
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest($"CN={commonName}", key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.DigitalSignature, true));
        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));
        using var cert = request.CreateSelfSigned(now.AddMinutes(-5), now.Add(validity));
        return Reimport(cert);
    }

    /// <summary>The agent's TLS leaf for one connector and agent, signed by its identity: the worker trusts it because it chains to the identity the Vault holds.</summary>
    public static X509Certificate2 IssueAgentLeaf(X509Certificate2 identity, string connectorId, string agentId, TimeSpan? validity = null, TimeProvider? time = null)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var signed = IssueAgentLeaf(identity, key, connectorId, agentId, validity, time);
        using var withKey = signed.CopyWithPrivateKey(key);
        return Reimport(withKey);
    }

    /// <summary>The same for a key the caller made and keeps: the certificate comes back without it.</summary>
    public static X509Certificate2 IssueAgentLeaf(X509Certificate2 identity, ECDsa key, string connectorId, string agentId, TimeSpan? validity = null, TimeProvider? time = null) =>
        Sign(LeafRequest($"tt-connector agent {agentId}", key, serverAuth: true, [CertificateProfile.AgentUri(connectorId, agentId)]), identity, (time ?? TimeProvider.System).GetUtcNow(), validity ?? CertificateProfile.AgentLeafValidity);

    /// <summary>
    /// A worker's certificate, signed by the authority, for the worker's own public key (SubjectPublicKeyInfo): what the Vault issues. The longest validity is
    /// <see cref="CertificateProfile.WorkerCertificateMaxValidity"/>; a longer one is shortened.
    /// </summary>
    public static byte[] IssueWorkerCertificate(X509Certificate2 authority, ReadOnlySpan<byte> workerPublicKey, string connectorId, string organizationId, TimeSpan validity, TimeProvider? time = null)
    {
        var now = (time ?? TimeProvider.System).GetUtcNow();
        if (validity > CertificateProfile.WorkerCertificateMaxValidity) validity = CertificateProfile.WorkerCertificateMaxValidity;
        using var key = ECDsa.Create();
        key.ImportSubjectPublicKeyInfo(workerPublicKey, out _);
        var request = LeafRequest("tt-connector worker", key, serverAuth: false, [CertificateProfile.ConnectorUri(connectorId), CertificateProfile.OrganizationUri(organizationId)]);
        using var signed = Sign(request, authority, now, validity);
        return signed.RawData;
    }

    /// <summary>A cross-signed authority: <paramref name="next"/>'s public key signed by <paramref name="current"/>, so that agents that trust the current one accept the next.</summary>
    public static byte[] CrossSignAuthority(X509Certificate2 current, X509Certificate2 next, TimeSpan validity, TimeProvider? time = null)
    {
        var now = (time ?? TimeProvider.System).GetUtcNow();
        using var nextKey = next.GetECDsaPublicKey() ?? throw new ArgumentException("The next authority has no ECDSA key.", nameof(next));
        var request = new CertificateRequest(next.SubjectName, nextKey, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.DigitalSignature, true));
        using var signed = Sign(request, current, now, validity);
        return signed.RawData;
    }

    /// <summary>Signs for <paramref name="validity"/> from five minutes ago (clock skew), but never beyond the issuer's own window: a certificate must not outlive what vouches for it.</summary>
    private static X509Certificate2 Sign(CertificateRequest request, X509Certificate2 issuer, DateTimeOffset now, TimeSpan validity)
    {
        var notBefore = now.AddMinutes(-5);
        var notAfter = now.Add(validity);
        if (notBefore < issuer.NotBefore) notBefore = new DateTimeOffset(issuer.NotBefore);
        if (notAfter > issuer.NotAfter) notAfter = new DateTimeOffset(issuer.NotAfter);
        return request.Create(issuer, notBefore, notAfter, RandomNumberGenerator.GetBytes(16));
    }

    private static CertificateRequest LeafRequest(string commonName, ECDsa key, bool serverAuth, IEnumerable<string> uris)
    {
        var request = new CertificateRequest($"CN={commonName}", key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid(serverAuth ? CertificateProfile.ServerAuth : CertificateProfile.ClientAuth)], false));
        var names = new SubjectAlternativeNameBuilder();
        foreach (var uri in uris) names.AddUri(new Uri(uri));
        request.CertificateExtensions.Add(names.Build());
        return request;
    }

    /// <summary>
    /// A certificate with its private key as the system's TLS stack can use it: exported and loaded again. Windows refuses a server certificate whose key is
    /// ephemeral ("the platform does not support ephemeral keys"); Linux accepts both, and the round trip is cheap. On macOS it is not: every certificate with a key is a keychain of its own there, which takes up to seconds to make, and the one it has will do.
    /// </summary>
    public static X509Certificate2 Reimport(X509Certificate2 certificate) => OperatingSystem.IsMacOS()
        ? new X509Certificate2(certificate)
        : X509CertificateLoader.LoadPkcs12(certificate.Export(X509ContentType.Pfx), null, X509KeyStorageFlags.Exportable);

    public static X509Certificate2 Load(ReadOnlySpan<byte> der) => X509CertificateLoader.LoadCertificate(der);
    public static X509Certificate2 Load(string base64Der) => X509CertificateLoader.LoadCertificate(Convert.FromBase64String(base64Der));
    public static X509Certificate2 PublicOnly(X509Certificate2 certificate) => X509CertificateLoader.LoadCertificate(certificate.RawData);
}

/// <summary>A worker's own key for sealed streams: made once per process, its public half goes to the Vault, the certificate that comes back is joined to it.</summary>
public sealed class WorkerKey : IDisposable
{
    private readonly ECDsa _key = ECDsa.Create(ECCurve.NamedCurves.nistP256);

    /// <summary>The public key as SubjectPublicKeyInfo: what the worker sends to the Vault to be certified.</summary>
    public byte[] PublicKey => _key.ExportSubjectPublicKeyInfo();

    /// <summary>The certificate the Vault issued for <see cref="PublicKey"/>, joined to this key and ready for TLS.</summary>
    public X509Certificate2 Attach(ReadOnlySpan<byte> certificateDer)
    {
        using var cert = CertificateFactory.Load(certificateDer);
        using var withKey = cert.CopyWithPrivateKey(_key);
        return CertificateFactory.Reimport(withKey);
    }

    public void Dispose() => _key.Dispose();
}

/// <summary>The checks a stream's certificates must pass: the chain to a pinned root, the use, the names and the time.</summary>
public static class CertificateTrust
{
    /// <summary>The worker checks the agent's leaf against the identity <b>public key</b> the Vault holds (the platform keeps no certificate and no secret of an agent): the leaf is signed by that key, is valid now, is a server certificate and names this connector and agent.</summary>
    /// <param name="leaf">The certificate the agent presented in the sealed stream.</param>
    /// <param name="agentIdentityPublicKey">The agent's ECDSA P-256 identity key, DER <c>SubjectPublicKeyInfo</c> (what the Vault stores, base64).</param>
    /// <param name="connectorId">The connector the stream was opened for.</param>
    /// <param name="agentId">The agent the stream was routed to.</param>
    /// <param name="time">The clock (tests give their own).</param>
    public static bool AgentLeafIsTrusted(X509Certificate2 leaf, ReadOnlySpan<byte> agentIdentityPublicKey, string connectorId, string agentId, TimeProvider? time = null)
    {
        var now = (time ?? TimeProvider.System).GetUtcNow();
        if (now < leaf.NotBefore.ToUniversalTime() || now > leaf.NotAfter.ToUniversalTime()) return false;
        if (!IsSignedBy(leaf, agentIdentityPublicKey)) return false;
        // A leaf is not a certificate authority and may be used as a server certificate (it cannot sign anything or be mistaken for a worker's).
        var basic = leaf.Extensions.OfType<X509BasicConstraintsExtension>().FirstOrDefault();
        if (basic?.CertificateAuthority == true) return false;
        var usage = leaf.Extensions.OfType<X509EnhancedKeyUsageExtension>().FirstOrDefault();
        if (usage is null || !usage.EnhancedKeyUsages.Cast<Oid>().Any(o => o.Value == CertificateProfile.ServerAuth)) return false;
        return SubjectAltNames.Uris(leaf).Contains(CertificateProfile.AgentUri(connectorId, agentId), StringComparer.Ordinal);
    }

    /// <summary>The same check for a caller that holds the identity certificate (the agent itself, tests): its public key is what counts.</summary>
    public static bool AgentLeafIsTrusted(X509Certificate2 leaf, X509Certificate2 agentIdentity, string connectorId, string agentId, TimeProvider? time = null) =>
        AgentLeafIsTrusted(leaf, agentIdentity.PublicKey.ExportSubjectPublicKeyInfo(), connectorId, agentId, time);

    /// <summary>Whether <paramref name="certificate"/>'s own signature (ECDSA with SHA-256 over its TBS bytes) verifies under <paramref name="publicKey"/>. No chain is built: the key is the only anchor.</summary>
    private static bool IsSignedBy(X509Certificate2 certificate, ReadOnlySpan<byte> publicKey)
    {
        try
        {
            var outer = new AsnReader(certificate.RawDataMemory, AsnEncodingRules.DER).ReadSequence();
            var tbs = outer.ReadEncodedValue();
            var algorithm = outer.ReadSequence();
            if (algorithm.ReadObjectIdentifier() != "1.2.840.10045.4.3.2") return false; // ecdsa-with-SHA256: the only algorithm of the profile
            var signature = outer.ReadBitString(out var unused);
            if (unused != 0) return false;
            using var key = ECDsa.Create();
            key.ImportSubjectPublicKeyInfo(publicKey, out _);
            if (key.KeySize != 256) return false;
            return key.VerifyData(tbs.Span, signature, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
        }
        catch (Exception e) when (e is AsnContentException or CryptographicException or ArgumentException)
        {
            return false;
        }
    }

    /// <summary>The agent checks the worker's certificate: it chains to an authority it trusts and names this connector.</summary>
    public static bool WorkerCertificateIsTrusted(X509Certificate2 leaf, IReadOnlyCollection<X509Certificate2> authorities, string connectorId, TimeProvider? time = null) =>
        authorities.Count > 0 && ChainsTo(leaf, authorities, CertificateProfile.ClientAuth, time) && SubjectAltNames.Uris(leaf).Contains(CertificateProfile.ConnectorUri(connectorId), StringComparer.Ordinal);

    /// <summary>The organization a worker's certificate says the call acts for (for the agent's audit log), or null.</summary>
    public static string? OrganizationOf(X509Certificate2 workerCertificate) =>
        SubjectAltNames.Uris(workerCertificate).FirstOrDefault(u => u.StartsWith("urn:tt-organization:", StringComparison.Ordinal))?["urn:tt-organization:".Length..];

    /// <summary>A new authority is accepted only when one the agent already trusts signed it (the platform rotating its authority).</summary>
    public static bool AuthorityIsAcceptable(X509Certificate2 candidate, IReadOnlyCollection<X509Certificate2> trusted, TimeProvider? time = null)
    {
        if (trusted.Any(t => t.RawData.AsSpan().SequenceEqual(candidate.RawData))) return true;
        return ChainsTo(candidate, trusted, null, time, certificateAuthority: true);
    }

    private static bool ChainsTo(X509Certificate2 leaf, IEnumerable<X509Certificate2> roots, string? use, TimeProvider? time, bool certificateAuthority = false)
    {
        using var chain = new X509Chain();
        chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        foreach (var root in roots) chain.ChainPolicy.CustomTrustStore.Add(root);
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        chain.ChainPolicy.VerificationTime = (time ?? TimeProvider.System).GetUtcNow().UtcDateTime;
        if (use is not null) chain.ChainPolicy.ApplicationPolicy.Add(new Oid(use));
        if (!chain.Build(leaf)) return false;
        // A leaf must not be a certificate authority and an authority must be one (a leaf cannot rotate the authority).
        var basic = leaf.Extensions.OfType<X509BasicConstraintsExtension>().FirstOrDefault();
        return certificateAuthority ? basic?.CertificateAuthority == true : basic?.CertificateAuthority != true;
    }
}

/// <summary>The names inside a certificate.</summary>
public static class SubjectAltNames
{
    public static IReadOnlyList<string> Uris(X509Certificate2 certificate)
    {
        var uris = new List<string>();
        var extension = certificate.Extensions[CertificateProfile.SubjectAltName];
        if (extension is null) return uris;
        var names = new AsnReader(extension.RawData, AsnEncodingRules.DER).ReadSequence();
        while (names.HasData)
        {
            var tag = names.PeekTag();
            if (tag.TagClass == TagClass.ContextSpecific && tag.TagValue == 6) uris.Add(names.ReadCharacterString(UniversalTagNumber.IA5String, new Asn1Tag(TagClass.ContextSpecific, 6)));
            else names.ReadEncodedValue();
        }
        return uris;
    }
}

/// <summary>A certificate's SHA-256 fingerprint as people compare it: the agent prints it when it pairs and the Portal shows the same.</summary>
public static class Fingerprint
{
    public static string Of(X509Certificate2 certificate) => Of(certificate.RawData);

    public static string Of(ReadOnlySpan<byte> der)
    {
        var hash = SHA256.HashData(der);
        var text = new StringBuilder(hash.Length * 3);
        for (var i = 0; i < hash.Length; i++)
        {
            if (i > 0) text.Append(':');
            text.Append(hash[i].ToString("X2", System.Globalization.CultureInfo.InvariantCulture));
        }
        return text.ToString();
    }
}

using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;

namespace TetherTrade.Connector.Protocol;

/// <summary>What the agent needs to be the TLS server of a stream.</summary>
public sealed class SealServerOptions
{
    /// <summary>The agent's current leaf, with its private key (the agent replaces it every day: asked for on every stream).</summary>
    public required Func<X509Certificate2> Leaf { get; init; }
    /// <summary>The authority certificates the agent trusts (they sign workers' certificates).</summary>
    public required Func<IReadOnlyCollection<X509Certificate2>> Authorities { get; init; }
    public required string ConnectorId { get; init; }
    public TimeSpan HandshakeTimeout { get; init; } = TimeSpan.FromSeconds(10);
    public TimeProvider Time { get; init; } = TimeProvider.System;
}

/// <summary>What the worker needs to be the TLS client of a stream.</summary>
public sealed class SealClientOptions
{
    /// <summary>The certificate the Vault issued for the worker's key (<see cref="WorkerKey.Attach"/>).</summary>
    public required X509Certificate2 WorkerCertificate { get; init; }
    /// <summary>The agent's identity public key the Vault holds (DER SubjectPublicKeyInfo): the only thing the worker trusts to have signed the agent's certificate in this stream.</summary>
    public required byte[] AgentIdentityPublicKey { get; init; }
    public required string ConnectorId { get; init; }
    public required string AgentId { get; init; }
    public TimeSpan HandshakeTimeout { get; init; } = TimeSpan.FromSeconds(15);
    public TimeProvider Time { get; init; } = TimeProvider.System;
}

/// <summary>The peer's certificate was not acceptable (wrong authority, wrong identity, wrong name, expired).</summary>
public sealed class SealedStreamException(string message, Exception? inner = null) : AuthenticationException(message, inner);

/// <summary>
/// Sealing: TLS 1.3 between the worker and the agent, inside a stream the relay carries, with a certificate on both sides. The relay copies ciphertext and has no
/// key; there is no unsealed mode. The agent is the server (it presents its leaf, signed by the identity key the Vault pinned) and asks for the worker's certificate
/// (signed by the platform's authority); either side that is not acceptable ends the handshake.
/// </summary>
public static class SealedStream
{
    /// <summary>The agent's side. Returns the TLS stream (the caller reads plain bytes from it) and the organization the worker's certificate names.</summary>
    public static async Task<(SslStream Stream, string? Organization)> AcceptAsync(Stream raw, SealServerOptions options, CancellationToken cancellationToken)
    {
        var ssl = new SslStream(raw, leaveInnerStreamOpen: false);
        string? organization = null;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(options.HandshakeTimeout);
        try
        {
            await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
            {
                ServerCertificate = options.Leaf(),
                ClientCertificateRequired = true,
                EnabledSslProtocols = SslProtocols.Tls13,
                AllowRenegotiation = false,
                CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
                RemoteCertificateValidationCallback = (_, certificate, _, _) =>
                {
                    if (certificate is null) return false;
                    using var worker = CertificateFactory.Load(certificate.GetRawCertData());
                    if (!CertificateTrust.WorkerCertificateIsTrusted(worker, options.Authorities(), options.ConnectorId, options.Time)) return false;
                    organization = CertificateTrust.OrganizationOf(worker);
                    return true;
                },
            }, timeout.Token).ConfigureAwait(false);
            return (ssl, organization);
        }
        catch (Exception e) when (e is AuthenticationException or IOException or OperationCanceledException)
        {
            await ssl.DisposeAsync().ConfigureAwait(false);
            if (e is OperationCanceledException && cancellationToken.IsCancellationRequested) throw;
            throw new SealedStreamException("The worker's certificate was not acceptable or the handshake did not finish.", e);
        }
    }

    /// <summary>The worker's side.</summary>
    public static async Task<SslStream> ConnectAsync(Stream raw, SealClientOptions options, CancellationToken cancellationToken)
    {
        var ssl = new SslStream(raw, leaveInnerStreamOpen: false);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(options.HandshakeTimeout);
        try
        {
            await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                // The name is not used to check anything (the agent's name is inside its leaf and checked below); TLS wants one.
                TargetHost = "tt-connector-agent",
                ClientCertificates = [options.WorkerCertificate],
                EnabledSslProtocols = SslProtocols.Tls13,
                AllowRenegotiation = false,
                CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
                RemoteCertificateValidationCallback = (_, certificate, _, _) =>
                {
                    if (certificate is null) return false;
                    using var leaf = CertificateFactory.Load(certificate.GetRawCertData());
                    return CertificateTrust.AgentLeafIsTrusted(leaf, options.AgentIdentityPublicKey, options.ConnectorId, options.AgentId, options.Time);
                },
            }, timeout.Token).ConfigureAwait(false);
            return ssl;
        }
        catch (Exception e) when (e is AuthenticationException or IOException or OperationCanceledException)
        {
            await ssl.DisposeAsync().ConfigureAwait(false);
            if (e is OperationCanceledException && cancellationToken.IsCancellationRequested) throw;
            throw new SealedStreamException("The agent's certificate was not acceptable or the handshake did not finish.", e);
        }
    }
}

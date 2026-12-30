using System.Diagnostics.CodeAnalysis;
using System.Net.Security;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Org.BouncyCastle.Tls;
using Org.BouncyCastle.Tls.Crypto;
using Org.BouncyCastle.Tls.Crypto.Impl.BC;
using TetherTrade.Connector.Protocol;

namespace TetherTrade.Connector.Agent;

/// <summary>
/// The agent's side of a sealed stream, on every system. Linux and today's Windows use the system's own TLS (<see cref="SealedStream"/>). Windows 10 and Windows Server 2019 and older have no TLS 1.3. macOS cannot either: .NET's TLS server there stops at TLS 1.2, and the newer one it can be
/// switched to never asks the other side for a certificate, so the agent could not check who it talks to. On those the same TLS 1.3 handshake is done by Bouncy Castle (<see cref="ManagedTlsStream"/>), with the same
/// checks (<see cref="CertificateTrust"/>) and nothing different on the wire.
/// </summary>
internal static class AgentSeal
{
    /// <summary>Whether the managed TLS is in this program at all: the release builds for Linux leave it out (the project file), a build without a target system (the tests) has both.</summary>
    [FeatureSwitchDefinition("TetherTrade.Connector.ManagedTls")]
    internal static bool ManagedTlsIncluded => !AppContext.TryGetSwitch("TetherTrade.Connector.ManagedTls", out var included) || included;

    /// <summary>Whether this system cannot do it by itself. 20348 is Windows Server 2022, the first with TLS 1.3 for both sides; Windows 11 is newer. <c>AlwaysManagedTls</c> is for a build that tests this on a newer Windows.</summary>
    public static bool SystemCannot { get; } = OperatingSystem.IsMacOS() || (OperatingSystem.IsWindows() && !OperatingSystem.IsWindowsVersionAtLeast(10, 0, 20348))
        || (AppContext.TryGetSwitch("TetherTrade.Connector.AlwaysManagedTls", out var always) && always);

    public static async Task<(Stream Stream, string? Organization)> AcceptAsync(Stream raw, SealServerOptions options, bool managed, CancellationToken cancellationToken)
    {
        if (ManagedTlsIncluded && managed) return await ManagedTlsStream.AcceptAsync(raw, options, cancellationToken).ConfigureAwait(false);
        return await SealedStream.AcceptAsync(raw, options, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Tells the other side that the stream ended on purpose (TLS close_notify).</summary>
    public static Task ShutdownAsync(Stream sealedStream)
    {
        if (sealedStream is SslStream ssl) return ssl.ShutdownAsync();
        return ManagedTlsIncluded && sealedStream is ManagedTlsStream managed ? managed.ShutdownAsync() : Task.CompletedTask;
    }
}

/// <summary>A TLS 1.3 server stream done by Bouncy Castle over any stream, without a thread of its own: Bouncy Castle only turns bytes into other bytes, this class moves them.</summary>
internal sealed class ManagedTlsStream : Stream
{
    private readonly Stream _raw;
    private readonly ServerProtocol _protocol = new();
    private readonly object _gate = new();                     // the protocol is not made for two threads; a read and a write may be busy at the same time
    private readonly SemaphoreSlim _sending = new(1, 1);       // records leave in the order they were made
    private readonly byte[] _received = new byte[17 * 1024];
    private bool _ended;

    private ManagedTlsStream(Stream raw) => _raw = raw;

    public static async Task<(ManagedTlsStream Stream, string? Organization)> AcceptAsync(Stream raw, SealServerOptions options, CancellationToken cancellationToken)
    {
        var stream = new ManagedTlsStream(raw);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(options.HandshakeTimeout);
        try
        {
            var server = new Server(options);
            stream._protocol.Accept(server);
            while (stream._protocol.IsHandshaking)
            {
                await stream.SendAsync(default, timeout.Token).ConfigureAwait(false);
                var count = await raw.ReadAsync(stream._received, timeout.Token).ConfigureAwait(false);
                if (count == 0) throw new IOException("The other side left during the handshake.");
                stream._protocol.OfferInput(stream._received, 0, count);
            }
            await stream.SendAsync(default, timeout.Token).ConfigureAwait(false);
            // Set only by the check of the worker's certificate: a handshake that ended without it is no sealed stream.
            if (!server.PeerAccepted) throw new IOException("The other side showed no certificate.");
            return (stream, server.Organization);
        }
        catch (Exception e) when (e is IOException or OperationCanceledException or CryptographicException or ObjectDisposedException)
        {
            await stream.SayWhyAsync().ConfigureAwait(false);
            await stream.DisposeAsync().ConfigureAwait(false);
            if (e is OperationCanceledException && cancellationToken.IsCancellationRequested) throw;
            throw new SealedStreamException("The worker's certificate was not acceptable or the handshake did not finish.", e);
        }
    }

    /// <summary>The TLS alert of a handshake that failed is waiting to be sent: the other side then knows why. Best effort, and never for long.</summary>
    private async Task SayWhyAsync()
    {
        using var brief = new CancellationTokenSource(TimeSpan.FromSeconds(1));
        try { await SendAsync(default, brief.Token).ConfigureAwait(false); }
        catch (Exception e) when (e is IOException or OperationCanceledException or ObjectDisposedException)
        {
            // Nobody is listening any more: the stream is closed right after this either way.
        }
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (buffer.Length == 0) return 0;
        while (true)
        {
            bool answer;
            lock (_gate)
            {
                var available = _protocol.GetAvailableInputBytes();
                if (available > 0)
                {
                    var plain = new byte[Math.Min(available, buffer.Length)];
                    var read = _protocol.ReadInput(plain, 0, plain.Length);
                    plain.AsSpan(0, read).CopyTo(buffer.Span);
                    return read;
                }
                if (_ended || _protocol.PeerClosed) return 0;
                answer = _protocol.GetAvailableOutputBytes() > 0;
            }
            if (answer) await SendAsync(default, cancellationToken).ConfigureAwait(false);   // an answer of TLS itself (a key update)
            var count = await _raw.ReadAsync(_received, cancellationToken).ConfigureAwait(false);
            lock (_gate)
            {
                if (count > 0) { _protocol.OfferInput(_received, 0, count); continue; }
                _ended = true;
                try { _protocol.CloseInput(); }
                catch (TlsNoCloseNotifyException)
                {
                    // The connection ended between two records without a goodbye: the end of the stream, as the system's TLS reports it. In the middle of a record it is an error and is thrown.
                }
            }
        }
    }

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        while (buffer.Length > 0)
        {
            var part = buffer[..Math.Min(buffer.Length, 16 * 1024)];
            await SendAsync(part, cancellationToken).ConfigureAwait(false);
            buffer = buffer[part.Length..];
        }
    }

    /// <summary>Seals <paramref name="plain"/> (or nothing) and sends whatever the protocol has ready.</summary>
    private async Task SendAsync(ReadOnlyMemory<byte> plain, CancellationToken cancellationToken)
    {
        await _sending.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            byte[] sealedBytes;
            lock (_gate)
            {
                if (plain.Length > 0) _protocol.WriteApplicationData(plain.Span);
                sealedBytes = new byte[_protocol.GetAvailableOutputBytes()];
                _protocol.ReadOutput(sealedBytes, 0, sealedBytes.Length);
            }
            if (sealedBytes.Length > 0) await _raw.WriteAsync(sealedBytes, cancellationToken).ConfigureAwait(false);
        }
        finally { _sending.Release(); }
    }

    public async Task ShutdownAsync()
    {
        lock (_gate) _protocol.Close();
        await SendAsync(default, CancellationToken.None).ConfigureAwait(false);
    }

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() => _raw.Flush();
    public override Task FlushAsync(CancellationToken cancellationToken) => _raw.FlushAsync(cancellationToken);
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer.AsMemory(offset, count), CancellationToken.None).AsTask().GetAwaiter().GetResult();
    public override void Write(byte[] buffer, int offset, int count) => WriteAsync(buffer.AsMemory(offset, count), CancellationToken.None).AsTask().GetAwaiter().GetResult();
    protected override void Dispose(bool disposing) { if (disposing) _raw.Dispose(); base.Dispose(disposing); }
    public override ValueTask DisposeAsync() => _raw.DisposeAsync();

    /// <summary>A goodbye of the worker ends what it sends, not what the agent still has to say (TLS 1.3 closes each direction by itself, as the system's TLS does).</summary>
    private sealed class ServerProtocol : TlsServerProtocol
    {
        public bool PeerClosed { get; private set; }
        protected override void HandleClose(bool user_canceled) => PeerClosed = true;
    }

    /// <summary>TLS 1.3 only, the agent's leaf as the certificate, and a worker's certificate that must pass the same check as everywhere.</summary>
    private sealed class Server(SealServerOptions options) : DefaultTlsServer(new BcTlsCrypto())
    {
        public bool PeerAccepted { get; private set; }
        public string? Organization { get; private set; }

        protected override ProtocolVersion[] GetSupportedVersions() => ProtocolVersion.TLSv13.Only();
        protected override int[] GetSupportedCipherSuites() => [CipherSuite.TLS_AES_128_GCM_SHA256, CipherSuite.TLS_AES_256_GCM_SHA384, CipherSuite.TLS_CHACHA20_POLY1305_SHA256];
        public override TlsCredentials GetCredentials() => new KeySigner(Crypto, options.Leaf(), TlsUtilities.EmptyBytes);

        public override Org.BouncyCastle.Tls.CertificateRequest GetCertificateRequest() => new(TlsUtilities.EmptyBytes, [KeySigner.EcdsaP256], null, null);

        public override void NotifyClientCertificate(Certificate clientCertificate)
        {
            if (clientCertificate is null || clientCertificate.IsEmpty) throw new TlsFatalAlert(AlertDescription.certificate_required);
            using var worker = CertificateFactory.Load(clientCertificate.GetCertificateAt(0).GetEncoded());
            if (!CertificateTrust.WorkerCertificateIsTrusted(worker, options.Authorities(), options.ConnectorId, options.Time)) throw new TlsFatalAlert(AlertDescription.bad_certificate);
            Organization = CertificateTrust.OrganizationOf(worker);
            PeerAccepted = true;   // Bouncy Castle checks after this that the worker holds the certificate's key (CertificateVerify), and ends the handshake when it does not
        }
    }
}

/// <summary>
/// The keys of certificates, next to them instead of inside. On macOS a certificate with its key inside is a keychain, and every signature with it goes through a service of the system that does one thing at a time: when
/// several streams open at once, each handshake waits for all the others. A key in memory signs in this process.
/// </summary>
internal static class KeysInMemory
{
    private static readonly ConditionalWeakTable<X509Certificate2, ECDsa> Keys = [];
    private static readonly object Gate = new();

    public static void Keep(X509Certificate2 certificate, ECDsa key) => Keys.Add(certificate, key);

    /// <summary>The key to sign with. One that is still inside its certificate is read from it once.</summary>
    public static ECDsa Of(X509Certificate2 certificate)
    {
        lock (Gate)
        {
            if (Keys.TryGetValue(certificate, out var kept)) return kept;
            var key = certificate.GetECDsaPrivateKey() ?? throw new TlsFatalAlert(AlertDescription.internal_error);
            if (OperatingSystem.IsMacOS())
            {
                using var inside = key;
                key = ECDsa.Create(inside.ExportParameters(includePrivateParameters: true));
            }
            Keys.Add(certificate, key);
            return key;
        }
    }
}

/// <summary>A certificate and its key for Bouncy Castle's TLS 1.3. It signs through .NET.</summary>
internal sealed class KeySigner(TlsCrypto crypto, X509Certificate2 certificate, byte[] requestContext) : TlsCredentialedSigner
{
    public static readonly SignatureAndHashAlgorithm EcdsaP256 = SignatureScheme.GetSignatureAndHashAlgorithm(SignatureScheme.ecdsa_secp256r1_sha256);

    public Certificate Certificate { get; } = new(requestContext, [new CertificateEntry(crypto.CreateCertificate(certificate.RawData), null)]);
    public SignatureAndHashAlgorithm SignatureAndHashAlgorithm => EcdsaP256;
    public TlsStreamSigner GetStreamSigner() => null!;   // Bouncy Castle then hashes and asks for the signature of the hash

    public byte[] GenerateRawSignature(byte[] hash) => KeysInMemory.Of(certificate).SignHash(hash, DSASignatureFormat.Rfc3279DerSequence);
}

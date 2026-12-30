using System.Security.Cryptography.X509Certificates;
using Org.BouncyCastle.Tls;
using Org.BouncyCastle.Tls.Crypto.Impl.BC;
using TetherTrade.Connector.Agent;
using TetherTrade.Connector.Protocol;

namespace TetherTrade.Connector.Tests;

/// <summary>The worker's side of a sealed stream. The platform's workers run on Linux and use the system's TLS; so do the tests, except on macOS, whose system cannot do this handshake: there the worker is Bouncy Castle's.</summary>
internal static class TestWorker
{
    public static bool Managed { get; } = OperatingSystem.IsMacOS();

    public static async Task<Stream> ConnectAsync(Stream raw, SealClientOptions options, CancellationToken cancellationToken) =>
        Managed ? await ConnectManagedAsync(raw, options) : await SealedStream.ConnectAsync(raw, options, cancellationToken);

    public static async Task<Stream> ConnectManagedAsync(Stream raw, SealClientOptions options)
    {
        var protocol = new TlsClientProtocol(raw);
        try
        {
            await Task.Run(() => protocol.Connect(new Client(options))).WaitAsync(options.HandshakeTimeout);
            return new Threaded(protocol, raw);
        }
        catch (Exception e) when (e is IOException or TimeoutException or ObjectDisposedException)
        {
            await raw.DisposeAsync();
            throw new SealedStreamException("The agent's certificate was not acceptable or the handshake did not finish.", e);
        }
    }

    private sealed class Client(SealClientOptions options) : DefaultTlsClient(new BcTlsCrypto())
    {
        protected override ProtocolVersion[] GetSupportedVersions() => ProtocolVersion.TLSv13.Only();
        public override TlsAuthentication GetAuthentication() => new Authentication(this, options);

        private sealed class Authentication(Client client, SealClientOptions options) : TlsAuthentication
        {
            public void NotifyServerCertificate(TlsServerCertificate serverCertificate)
            {
                using var leaf = CertificateFactory.Load(serverCertificate.Certificate.GetCertificateAt(0).GetEncoded());
                if (!CertificateTrust.AgentLeafIsTrusted(leaf, options.AgentIdentityPublicKey, options.ConnectorId, options.AgentId, options.Time)) throw new TlsFatalAlert(AlertDescription.bad_certificate);
            }

            public TlsCredentials GetClientCredentials(Org.BouncyCastle.Tls.CertificateRequest certificateRequest) => new KeySigner(client.Crypto, options.WorkerCertificate, certificateRequest.GetCertificateRequestContext());
        }
    }

    /// <summary>Bouncy Castle's blocking stream with a read and a write at the same time.</summary>
    private sealed class Threaded(TlsClientProtocol protocol, Stream raw) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public override int Read(byte[] buffer, int offset, int count)
        {
            try { return protocol.Stream.Read(buffer, offset, count); }
            catch (TlsNoCloseNotifyException) { return 0; }
        }
        public override void Write(byte[] buffer, int offset, int count) => protocol.Stream.Write(buffer, offset, count);
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var bytes = new byte[buffer.Length];
            var count = await Task.Run(() => Read(bytes, 0, bytes.Length), CancellationToken.None).WaitAsync(cancellationToken);
            bytes.AsMemory(0, count).CopyTo(buffer);
            return count;
        }
        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var bytes = buffer.ToArray();
            await Task.Run(() => Write(bytes, 0, bytes.Length), CancellationToken.None).WaitAsync(cancellationToken);
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override ValueTask DisposeAsync() => raw.DisposeAsync();
    }
}

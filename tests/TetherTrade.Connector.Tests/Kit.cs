using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using TetherTrade.Connector.Protocol;

namespace TetherTrade.Connector.Tests;

/// <summary>What the tests share: a pair of sessions over memory, a platform authority and an agent identity, a local TCP server.</summary>
internal static class Kit
{
    public static readonly TimeSpan Wait = TimeSpan.FromSeconds(20);

    public static CancellationToken Timeout(int seconds = 20) => new CancellationTokenSource(TimeSpan.FromSeconds(seconds)).Token;

    /// <summary>A relay session and an agent session joined by memory, both started. <paramref name="onOpen"/> is the agent's handler.</summary>
    public static (MuxSession Relay, MuxSession Agent, InMemoryFrameTransport RelayTransport, InMemoryFrameTransport AgentTransport) Pair(
        Func<IncomingOpen, CancellationToken, Task>? onOpen = null, MuxOptions? relay = null, MuxOptions? agent = null)
    {
        var (a, b) = InMemoryFrameTransport.CreatePair();
        var relaySession = new MuxSession(a, MuxRole.Relay, relay);
        var agentSession = new MuxSession(b, MuxRole.Agent, agent) { OnOpen = onOpen };
        relaySession.Start();
        agentSession.Start();
        return (relaySession, agentSession, a, b);
    }

    /// <summary>The platform's side of the certificates: an authority and the worker's key and certificate for one connector and organization.</summary>
    public sealed class Platform : IDisposable
    {
        public Platform(string connectorId = "c-1", string organizationId = "org-1")
        {
            ConnectorId = connectorId;
            OrganizationId = organizationId;
            Authority = CertificateFactory.CreateSelfSignedAuthority("test stream authority", TimeSpan.FromDays(365));
            Worker = Issue(connectorId, organizationId);
        }

        public string ConnectorId { get; }
        public string OrganizationId { get; }
        public X509Certificate2 Authority { get; }
        public X509Certificate2 Worker { get; }

        public X509Certificate2 Issue(string connectorId, string organizationId, TimeSpan? validity = null, X509Certificate2? authority = null, TimeProvider? time = null)
        {
            using var key = new WorkerKey();
            var der = CertificateFactory.IssueWorkerCertificate(authority ?? Authority, key.PublicKey, connectorId, organizationId, validity ?? TimeSpan.FromMinutes(10), time);
            return key.Attach(der);
        }

        public void Dispose() { Authority.Dispose(); Worker.Dispose(); }
    }

    /// <summary>A TCP server on a free loopback port that runs a handler for each connection.</summary>
    public sealed class TcpServer : IDisposable
    {
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _cts = new();
        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;
        public int Connections;

        public TcpServer(Func<Stream, CancellationToken, Task> serve, string address = "127.0.0.1")
        {
            _listener = new TcpListener(IPAddress.Parse(address), 0);
            _listener.Start();
            _ = Task.Run(async () =>
            {
                try
                {
                    while (!_cts.IsCancellationRequested)
                    {
                        var client = await _listener.AcceptTcpClientAsync(_cts.Token);
                        Interlocked.Increment(ref Connections);
                        _ = Task.Run(async () =>
                        {
                            using (client)
                            {
                                try { await serve(client.GetStream(), _cts.Token); }
                                catch (Exception e) when (e is IOException or OperationCanceledException or ObjectDisposedException or SocketException) { }
                            }
                        }, CancellationToken.None);
                    }
                }
                catch (Exception e) when (e is OperationCanceledException or ObjectDisposedException or SocketException) { }
            }, CancellationToken.None);
        }

        public static TcpServer Echo(string address = "127.0.0.1") => new(async (stream, token) => await stream.CopyToAsync(stream, token), address);

        public void Dispose() { _cts.Cancel(); _listener.Stop(); _cts.Dispose(); }
    }

    /// <summary>Two connected streams: what is written to one is read from the other.</summary>
    public static async Task<(Stream A, Stream B)> SocketPairAsync()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            var client = new TcpClient { NoDelay = true };
            var accept = listener.AcceptTcpClientAsync();
            await client.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port);
            var server = await accept;
            server.NoDelay = true;
            return (client.GetStream(), server.GetStream());
        }
        finally { listener.Stop(); }
    }

    public static async Task<byte[]> ReadExactlyAsync(Stream stream, int count, CancellationToken cancellationToken)
    {
        var buffer = new byte[count];
        await stream.ReadExactlyAsync(buffer, cancellationToken);
        return buffer;
    }

    public static int FreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    public static byte[] RandomBytes(int count) => RandomNumberGenerator.GetBytes(count);

    public static async Task<string> ReadToEndAsync(Stream stream, CancellationToken cancellationToken)
    {
        using var reader = new StreamReader(stream, System.Text.Encoding.Latin1, leaveOpen: true);
        return await reader.ReadToEndAsync(cancellationToken);
    }
}

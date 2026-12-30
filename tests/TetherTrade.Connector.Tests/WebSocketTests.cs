using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using TetherTrade.Connector.Agent;
using TetherTrade.Connector.Protocol;

namespace TetherTrade.Connector.Tests;

/// <summary>A relay's front door for tests: a WebSocket endpoint for sessions and a POST for pairing, on a free loopback port (HttpListener, no extra package).</summary>
internal sealed class FakeRelayHost : IAsyncDisposable
{
    private readonly HttpListener _listener = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _loop;
    public string Address { get; }
    public string? RequestedSubprotocols;
    public int Sessions;

    public FakeRelayHost(Func<WebSocket, Task>? onSession = null, Func<HttpListenerContext, Task>? onPair = null, string host = "127.0.0.1")
    {
        var port = Kit.FreePort();
        Address = $"http://{host}:{port}";
        _listener.Prefixes.Add(Address + "/");
        _listener.Start();
        _loop = Task.Run(async () =>
        {
            while (!_cts.IsCancellationRequested)
            {
                HttpListenerContext context;
                try { context = await _listener.GetContextAsync(); }
                catch (Exception e) when (e is HttpListenerException or ObjectDisposedException or InvalidOperationException) { return; }
                _ = Task.Run(async () =>
                {
                    try
                    {
                        if (context.Request.IsWebSocketRequest && context.Request.Url!.AbsolutePath == "/v1/agent" && onSession is not null)
                        {
                            RequestedSubprotocols = context.Request.Headers["Sec-WebSocket-Protocol"];
                            var accepted = await context.AcceptWebSocketAsync(WebSocketFrameTransport.Subprotocol);
                            Interlocked.Increment(ref Sessions);
                            await onSession(accepted.WebSocket);
                        }
                        else if (context.Request.HttpMethod == "POST" && context.Request.Url!.AbsolutePath == "/v1/pair" && onPair is not null) await onPair(context);
                        else { context.Response.StatusCode = 404; context.Response.Close(); }
                    }
                    catch (Exception e) when (e is HttpListenerException or WebSocketException or IOException or ObjectDisposedException or OperationCanceledException) { }
                }, CancellationToken.None);
            }
        }, CancellationToken.None);
    }

    public async ValueTask DisposeAsync()
    {
        await _cts.CancelAsync();
        _listener.Close();
        try { await _loop.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None); } catch (TimeoutException) { }
        _cts.Dispose();
    }
}

[Collection("environment")]
public class WebSocketTests
{
    private static AgentConfig Allow(params string[] targets) => new() { Allow = [.. targets.Select(t => new AllowEntryConfig { Target = t })] };

    [Fact]
    public async Task The_agent_serves_streams_over_a_real_websocket_and_a_large_transfer_survives_it()
    {
        using var echo = Kit.TcpServer.Echo();
        await using var harness = new Harness(Allow($"127.0.0.1:{echo.Port}"));
        await using var host = new FakeRelayHost(async socket =>
        {
            var transport = new WebSocketFrameTransport(socket);
            var session = await harness.AcceptAsync(transport);
            if (session is not null) await session.Completion;
        });
        var runner = new AgentRunner(harness.Runtime, AgentRunner.WebSocketConnector(host.Address));
        harness.Running = Task.Run(() => runner.RunAsync(harness.Stop.Token));

        var data = Kit.RandomBytes(2_000_000);
        await using (var stream = await harness.WorkerAsync("127.0.0.1", echo.Port))
        {
            var write = stream.WriteAsync(data, Kit.Timeout(60)).AsTask();
            Assert.Equal(data, await Kit.ReadExactlyAsync(stream, data.Length, Kit.Timeout(60)));
            await write;
        }
        Assert.Equal(WebSocketFrameTransport.Subprotocol, host.RequestedSubprotocols);
        Assert.Equal(1, runner.Sessions);
    }

    [Fact]
    public async Task A_text_message_from_the_relay_ends_the_session_and_the_agent_connects_again()
    {
        await using var harness = new Harness(new AgentConfig());
        var first = true;
        await using var host = new FakeRelayHost(async socket =>
        {
            var transport = new WebSocketFrameTransport(socket);
            var session = await harness.AcceptAsync(transport);
            if (session is null) return;
            if (first)
            {
                first = false;
                await socket.SendAsync(Encoding.UTF8.GetBytes("hello"), WebSocketMessageType.Text, true, CancellationToken.None);   // not a frame
            }
            await session.Completion;
        });
        var runner = new AgentRunner(harness.Runtime, AgentRunner.WebSocketConnector(host.Address));
        harness.Running = Task.Run(() => runner.RunAsync(harness.Stop.Token));

        await harness.RelayAsync(2);                         // the second session is a new connection
        Assert.Equal(2, host.Sessions);
        Assert.True(runner.Sessions >= 2);
    }

    [Fact]
    public async Task An_agent_that_cannot_reach_the_relay_keeps_trying_without_crashing()
    {
        await using var harness = new Harness(new AgentConfig());
        var runner = new AgentRunner(harness.Runtime, AgentRunner.WebSocketConnector("http://127.0.0.1:" + Kit.FreePort()));
        harness.Running = Task.Run(() => runner.RunAsync(harness.Stop.Token));
        await Task.Delay(1500);
        Assert.False(harness.Running.IsCompleted);          // still trying
        Assert.Equal(0, runner.Sessions);
    }

    [Theory]
    [InlineData("https://connect.example.com", "https://connect.example.com/v1/pair", "wss://connect.example.com/v1/agent")]
    [InlineData("wss://connect.example.com", "https://connect.example.com/v1/pair", "wss://connect.example.com/v1/agent")]
    [InlineData("http://127.0.0.1:5000", "http://127.0.0.1:5000/v1/pair", "ws://127.0.0.1:5000/v1/agent")]
    [InlineData("ws://127.0.0.1:5000/", "http://127.0.0.1:5000/v1/pair", "ws://127.0.0.1:5000/v1/agent")]
    public void The_relay_address_gives_the_pairing_and_the_session_addresses(string relay, string pair, string session)
    {
        Assert.Equal(pair, Pairing.PairUri(relay).ToString());
        Assert.Equal(session, Pairing.SessionUri(relay).ToString());
    }
}

[Collection("environment")]
public class PairingTests
{
    private static async Task RespondAsync(HttpListenerContext context, int status, string body)
    {
        context.Response.StatusCode = status;
        context.Response.ContentType = "application/json";
        var bytes = Encoding.UTF8.GetBytes(body);
        await context.Response.OutputStream.WriteAsync(bytes);
        context.Response.Close();
    }

    [Fact]
    public async Task Pairing_trades_a_code_for_a_connector_and_the_authority_and_shows_a_fingerprint()
    {
        using var platform = new Kit.Platform();
        using var identity = AgentIdentity.Create("agent one");
        PairRequest? received = null;
        await using var host = new FakeRelayHost(onPair: async context =>
        {
            received = await JsonSerializer.DeserializeAsync(context.Request.InputStream, ProtocolJson.Default.PairRequest);
            await RespondAsync(context, 200, JsonSerializer.Serialize(
                new PairResponse("c-1", "a-1", "Acme BV", [Convert.ToBase64String(platform.Authority.RawData)]), ProtocolJson.Default.PairResponse));
        });

        using var http = new HttpClient();
        var record = await Pairing.PairAsync(http, host.Address, " ABCD-1234 ", identity, confirmOrganization: null, Kit.Timeout());

        Assert.Equal("ABCD-1234", received!.Code);                                   // trimmed
        Assert.Equal(Convert.ToBase64String(identity.Certificate.RawData), received.IdentityCertificate);   // the public certificate only
        Assert.DoesNotContain("PRIVATE", JsonSerializer.Serialize(received, ProtocolJson.Default.PairRequest));
        Assert.Equal("c-1", record.ConnectorId);
        Assert.Equal("a-1", record.AgentId);
        Assert.Equal("Acme BV", record.OrganizationName);
        Assert.Equal(Fingerprint.Of(platform.Authority), record.AuthorityFingerprint);
        Assert.False(record.Confirmed);                                              // trust on first use: a person says yes
    }

    [Theory]
    [InlineData("Acme BV", true)]
    [InlineData("  acme bv ", true)]
    [InlineData("Someone Else", false)]
    public async Task The_organization_named_in_the_file_is_the_local_yes_and_only_if_it_matches(string confirm, bool confirmed)
    {
        using var platform = new Kit.Platform();
        using var identity = AgentIdentity.Create("agent one");
        await using var host = new FakeRelayHost(onPair: async context => await RespondAsync(context, 200, JsonSerializer.Serialize(
            new PairResponse("c-1", "a-1", "Acme BV", [Convert.ToBase64String(platform.Authority.RawData)]), ProtocolJson.Default.PairResponse)));
        using var http = new HttpClient();
        var record = await Pairing.PairAsync(http, host.Address, "CODE", identity, confirm, Kit.Timeout());
        Assert.Equal(confirmed, record.Confirmed);
    }

    [Fact]
    public async Task A_code_the_relay_does_not_accept_is_an_error_that_says_what_to_do()
    {
        using var identity = AgentIdentity.Create("agent one");
        await using var host = new FakeRelayHost(onPair: async context => await RespondAsync(context, 403, "{}"));
        using var http = new HttpClient();
        var e = await Assert.ThrowsAsync<InvalidOperationException>(async () => await Pairing.PairAsync(http, host.Address, "WRONG", identity, null, Kit.Timeout()));
        Assert.Contains("make a new one", e.Message);
    }

    [Fact]
    public async Task Too_many_attempts_say_wait()
    {
        using var identity = AgentIdentity.Create("agent one");
        await using var host = new FakeRelayHost(onPair: async context => await RespondAsync(context, 429, "{}"));
        using var http = new HttpClient();
        var e = await Assert.ThrowsAsync<InvalidOperationException>(async () => await Pairing.PairAsync(http, host.Address, "CODE", identity, null, Kit.Timeout()));
        Assert.Contains("wait", e.Message);
    }

    [Theory]
    [InlineData("""{ "connectorId": "", "agentId": "a", "organizationName": "X", "authorityCertificates": ["AAAA"] }""")]
    [InlineData("""{ "connectorId": "c", "agentId": "a", "organizationName": "X", "authorityCertificates": [] }""")]
    public async Task An_answer_that_is_incomplete_is_not_trusted(string body)
    {
        using var identity = AgentIdentity.Create("agent one");
        await using var host = new FakeRelayHost(onPair: async context => await RespondAsync(context, 200, body));
        using var http = new HttpClient();
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await Pairing.PairAsync(http, host.Address, "CODE", identity, null, Kit.Timeout()));
    }
}

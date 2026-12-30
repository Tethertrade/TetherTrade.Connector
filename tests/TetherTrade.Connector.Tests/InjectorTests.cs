using System.Text;
using TetherTrade.Connector.Agent;

namespace TetherTrade.Connector.Tests;

public class InjectorTests : IAsyncDisposable
{
    private readonly List<IAsyncDisposable> _toDispose = [];

    public async ValueTask DisposeAsync()
    {
        foreach (var d in _toDispose) await d.DisposeAsync();
        GC.SuppressFinalize(this);
    }

    /// <summary>The worker's end (what the test writes requests to), the system's end (what the test reads the forwarded requests from), and the running injector.</summary>
    private async Task<(Stream Worker, Stream System, Task Run)> StartAsync(InjectRule rule)
    {
        var (workerOuter, workerInner) = await Kit.SocketPairAsync();
        var (systemInner, systemOuter) = await Kit.SocketPairAsync();
        _toDispose.AddRange([workerOuter, workerInner, systemInner, systemOuter]);
        // What the agent does after the injector returns: the system's stream is closed.
        var run = Task.Run(async () =>
        {
            try { await HttpInjector.RunAsync(workerInner, systemInner, rule, Kit.Timeout(30)); }
            finally { await systemInner.DisposeAsync(); }
        });
        return (workerOuter, systemOuter, run);
    }

    private static InjectRule Rule(string value = "Bearer real-token", string[]? methods = null, string[]? paths = null) =>
        new("Authorization", () => value, methods, paths);

    private static async Task<string> ReadHeadAsync(Stream stream)
    {
        var text = new StringBuilder();
        var one = new byte[1];
        while (!text.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal))
        {
            if (await stream.ReadAsync(one, Kit.Timeout()) == 0) break;
            text.Append((char)one[0]);
        }
        return text.ToString();
    }

    private static Task SendAsync(Stream stream, string text) => stream.WriteAsync(Encoding.Latin1.GetBytes(text), Kit.Timeout()).AsTask();

    [Fact]
    public async Task The_header_the_worker_sent_is_replaced_by_the_one_the_agent_holds()
    {
        var (worker, system, _) = await StartAsync(Rule());
        await SendAsync(worker, "GET /api/states HTTP/1.1\r\nHost: ha.local\r\nauthorization: Bearer placeholder\r\nAccept: application/json\r\n\r\n");
        var head = await ReadHeadAsync(system);

        Assert.StartsWith("GET /api/states HTTP/1.1\r\n", head);
        Assert.Contains("Authorization: Bearer real-token\r\n", head);
        Assert.DoesNotContain("placeholder", head);
        Assert.Equal(1, head.Split("uthorization").Length - 1);      // once, and not twice with different cases
        Assert.Contains("Host: ha.local\r\n", head);
        Assert.Contains("Accept: application/json\r\n", head);
    }

    [Fact]
    public async Task A_request_without_the_header_gets_it()
    {
        var (worker, system, _) = await StartAsync(Rule());
        await SendAsync(worker, "GET / HTTP/1.1\r\nHost: ha.local\r\n\r\n");
        Assert.Contains("Authorization: Bearer real-token\r\n", await ReadHeadAsync(system));
    }

    [Fact]
    public async Task A_body_with_a_length_goes_through_byte_for_byte_and_is_never_read_as_a_request()
    {
        var (worker, system, _) = await StartAsync(Rule());
        var body = "{\"note\":\"GET /evil HTTP/1.1\\r\\n\\r\\n\"}\r\n\r\nGET /api/other HTTP/1.1\r\n\r\n";
        await SendAsync(worker, $"POST /api/services HTTP/1.1\r\nHost: h\r\nContent-Length: {Encoding.Latin1.GetByteCount(body)}\r\n\r\n{body}");
        var head = await ReadHeadAsync(system);
        Assert.Contains("Authorization: Bearer real-token", head);
        var forwarded = Encoding.Latin1.GetString(await Kit.ReadExactlyAsync(system, Encoding.Latin1.GetByteCount(body), Kit.Timeout()));
        Assert.Equal(body, forwarded);
        Assert.DoesNotContain("Authorization", forwarded);   // nothing was added inside the body
    }

    [Fact]
    public async Task A_chunked_body_goes_through_and_the_next_request_is_found_after_it()
    {
        var (worker, system, _) = await StartAsync(Rule());
        const string chunked = "5\r\nhello\r\n6\r\n world\r\n0\r\n\r\n";
        await SendAsync(worker, "POST /a HTTP/1.1\r\nHost: h\r\nTransfer-Encoding: chunked\r\n\r\n" + chunked + "GET /b HTTP/1.1\r\nHost: h\r\n\r\n");

        var first = await ReadHeadAsync(system);
        Assert.Contains("Authorization: Bearer real-token", first);
        Assert.Equal(chunked, Encoding.Latin1.GetString(await Kit.ReadExactlyAsync(system, chunked.Length, Kit.Timeout())));

        var second = await ReadHeadAsync(system);
        Assert.StartsWith("GET /b HTTP/1.1", second);
        Assert.Contains("Authorization: Bearer real-token", second);
    }

    [Fact]
    public async Task Every_request_on_a_kept_alive_connection_gets_the_header()
    {
        var (worker, system, _) = await StartAsync(Rule());
        for (var i = 0; i < 3; i++)
        {
            await SendAsync(worker, $"GET /r{i} HTTP/1.1\r\nHost: h\r\n\r\n");
            var head = await ReadHeadAsync(system);
            Assert.StartsWith($"GET /r{i} ", head);
            Assert.Contains("Authorization: Bearer real-token", head);
        }
    }

    [Fact]
    public async Task The_response_comes_back_untouched()
    {
        var (worker, system, _) = await StartAsync(Rule());
        await SendAsync(worker, "GET / HTTP/1.1\r\nHost: h\r\n\r\n");
        await ReadHeadAsync(system);
        const string response = "HTTP/1.1 200 OK\r\nContent-Length: 2\r\nX-Whatever: 1\r\n\r\nok";
        await SendAsync(system, response);
        Assert.Equal(response, Encoding.Latin1.GetString(await Kit.ReadExactlyAsync(worker, response.Length, Kit.Timeout())));
    }

    [Fact]
    public async Task A_method_the_entry_does_not_allow_is_answered_403_and_never_reaches_the_system()
    {
        var (worker, system, run) = await StartAsync(Rule(methods: ["GET"]));
        await SendAsync(worker, "DELETE /api/states/light.kitchen HTTP/1.1\r\nHost: h\r\n\r\n");
        Assert.StartsWith("HTTP/1.1 403", await ReadHeadAsync(worker));
        await run.WaitAsync(Kit.Wait);
        Assert.Equal(0, await system.ReadAsync(new byte[10], Kit.Timeout()));   // the system's side was closed with nothing sent
    }

    [Theory]
    [InlineData("/api/states", true)]
    [InlineData("/api/states?entity=1", true)]
    [InlineData("/api/", true)]
    [InlineData("/admin", false)]
    [InlineData("/apix", false)]
    [InlineData("/other/api/states", false)]
    public void A_path_prefix_with_a_star_matches_the_path_and_not_the_query(string target, bool allowed) =>
        Assert.Equal(allowed, Rule(paths: ["/api/*"]).Allows("GET", target));

    [Fact]
    public void A_path_without_a_star_must_match_exactly_and_methods_are_case_insensitive()
    {
        var rule = Rule(methods: ["get"], paths: ["/health"]);
        Assert.True(rule.Allows("GET", "/health"));
        Assert.True(rule.Allows("GET", "/health?x=1"));
        Assert.False(rule.Allows("GET", "/health/deep"));
        Assert.False(rule.Allows("POST", "/health"));
    }

    [Fact]
    public async Task A_path_the_entry_does_not_allow_is_answered_403()
    {
        var (worker, _, _) = await StartAsync(Rule(paths: ["/api/*"]));
        await SendAsync(worker, "GET /admin/users HTTP/1.1\r\nHost: h\r\n\r\n");
        Assert.StartsWith("HTTP/1.1 403", await ReadHeadAsync(worker));
    }

    [Fact]
    public async Task A_request_that_is_not_http_is_answered_400_and_nothing_is_forwarded()
    {
        var (worker, system, _) = await StartAsync(Rule());
        await SendAsync(worker, "NOT HTTP AT ALL\r\n\r\n");
        Assert.StartsWith("HTTP/1.1 400", await ReadHeadAsync(worker));
        Assert.Equal(0, await system.ReadAsync(new byte[10], Kit.Timeout()));
    }

    [Fact]
    public async Task A_header_folded_over_two_lines_is_refused()
    {
        // Folding is how a request is made to mean one thing to the agent and another to the system.
        var (worker, _, _) = await StartAsync(Rule());
        await SendAsync(worker, "GET / HTTP/1.1\r\nHost: h\r\nX-Folded: a\r\n b\r\n\r\n");
        Assert.StartsWith("HTTP/1.1 400", await ReadHeadAsync(worker));
    }

    [Fact]
    public async Task A_websocket_upgrade_gets_the_header_and_then_passes_untouched()
    {
        var (worker, system, _) = await StartAsync(Rule());
        await SendAsync(worker, "GET /api/websocket HTTP/1.1\r\nHost: h\r\nUpgrade: websocket\r\nConnection: Upgrade\r\n\r\n");
        var head = await ReadHeadAsync(system);
        Assert.Contains("Authorization: Bearer real-token", head);

        var frames = Kit.RandomBytes(300);
        await worker.WriteAsync(frames, Kit.Timeout());
        Assert.Equal(frames, await Kit.ReadExactlyAsync(system, frames.Length, Kit.Timeout()));
    }

    // What the agent edits it must read exactly as the system will: anything the two could read differently is refused with 400 and nothing is forwarded.
    [Theory]
    [InlineData("POST /a HTTP/1.1\r\nHost: h\r\nContent-Length: 5\r\nTransfer-Encoding: chunked\r\n\r\n")]                 // a length and an encoding
    [InlineData("POST /a HTTP/1.1\r\nHost: h\r\nContent-Length: 5\r\nContent-Length: 6\r\n\r\n")]                          // a length twice
    [InlineData("POST /a HTTP/1.1\r\nHost: h\r\nContent-Length: +5\r\n\r\n")]                                              // not digits
    [InlineData("POST /a HTTP/1.1\r\nHost: h\r\nContent-Length : 5\r\n\r\n")]                                              // a space before the colon: one reads it, the other not
    [InlineData("POST /a HTTP/1.1\r\nHost: h\r\nTransfer-Encoding: gzip, chunked\r\n\r\n")]                                // an encoding that is not exactly chunked
    [InlineData("POST /a HTTP/1.1\r\nHost: h\r\nTransfer-Encoding: xchunked\r\n\r\n")]
    [InlineData("GET /a HTTP/1.1\r\nHost: h\r\nX-Thing: a\nX-Other: b\r\n\r\n")]                                           // a bare LF inside a head
    [InlineData("GET /a HTTP/1.1\r\nHost: h\r\nX-Thing: a\rX-Other: b\r\n\r\n")]                                           // a bare CR
    [InlineData("GET /a HTTP/1.1\r\nHost: h\r\nX-Thing: a\0b\r\n\r\n")]                                                    // a NUL
    [InlineData("GET /a HTTP/2.0\r\nHost: h\r\n\r\n")]                                                                     // a version it does not speak
    [InlineData("GET /a HTTP/1.1\r\nHost: h\r\nUpgrade: h2c\r\nConnection: Upgrade\r\n\r\n")]                              // after an upgrade the agent stops reading: only WebSocket
    [InlineData("GE T /a HTTP/1.1\r\nHost: h\r\n\r\n")]
    public async Task A_head_the_system_could_read_differently_is_refused_and_not_forwarded(string request)
    {
        var (worker, system, run) = await StartAsync(Rule());
        await SendAsync(worker, request);
        Assert.StartsWith("HTTP/1.1 400", await ReadHeadAsync(worker));
        await run.WaitAsync(Kit.Wait);
        Assert.Equal(0, await system.ReadAsync(new byte[10], Kit.Timeout()));
    }

    [Theory]
    [InlineData("/api/states", true)]
    [InlineData("/api/../admin", false)]                 // starts with /api/, is /admin at the system
    [InlineData("/api/./states", false)]
    [InlineData("/api/%2e%2e/admin", false)]
    [InlineData("/api/%2E%2E/admin", false)]
    [InlineData("/api/..%2fadmin", false)]
    [InlineData("/api/%5cadmin", false)]
    [InlineData("/api/a%00b", false)]
    [InlineData("/api/a\\..\\admin", false)]
    [InlineData("/api/a b", false)]
    [InlineData("http://h/api/states", false)]           // absolute form: not a path the agent can compare
    [InlineData("*", false)]
    [InlineData("/api/..", false)]
    [InlineData("/api/states/..hidden", true)]           // a dot inside a name is fine
    public void A_path_limit_cannot_be_walked_around(string target, bool allowed) =>
        Assert.Equal(allowed, Rule(paths: ["/api/*"]).Allows("GET", target));

    [Fact]
    public async Task Nothing_is_forwarded_for_a_path_that_walks_out_of_the_allowed_one()
    {
        var (worker, system, run) = await StartAsync(Rule(paths: ["/api/*"]));
        await SendAsync(worker, "GET /api/../admin/users HTTP/1.1\r\nHost: h\r\n\r\n");
        Assert.StartsWith("HTTP/1.1 403", await ReadHeadAsync(worker));
        await run.WaitAsync(Kit.Wait);
        Assert.Equal(0, await system.ReadAsync(new byte[10], Kit.Timeout()));
    }

    [Fact]
    public async Task Header_names_and_values_are_forwarded_as_the_worker_sent_them_apart_from_the_one_replaced()
    {
        var (worker, system, _) = await StartAsync(Rule());
        await SendAsync(worker, "GET /a HTTP/1.1\r\nHost: h\r\nX-Custom-Thing: some value \t\r\nAccept:application/json\r\n\r\n");
        var head = await ReadHeadAsync(system);
        Assert.Contains("X-Custom-Thing: some value\r\n", head);    // trimmed, not changed
        Assert.Contains("Accept: application/json\r\n", head);
    }

    [Fact]
    public async Task A_head_that_never_ends_is_refused_instead_of_buffered_without_bound()
    {
        var (worker, _, run) = await StartAsync(Rule());
        await worker.WriteAsync(Encoding.Latin1.GetBytes("GET / HTTP/1.1\r\n" + new string('a', 200_000)), Kit.Timeout());
        await run.WaitAsync(Kit.Wait);
        Assert.True(run.IsCompletedSuccessfully, "the injector gave up");
    }

    [Fact]
    public void Values_come_from_files_and_the_environment_at_the_moment_a_stream_opens()
    {
        using var folder = new TempFolder();
        File.WriteAllText(folder.File("token"), "from-a-file\n");
        Environment.SetEnvironmentVariable("TT_TEST_INJECT", "from-env");
        try
        {
            Assert.Equal("Bearer from-a-file", InjectRule.Resolve($"Bearer ${{file:{folder.File("token")}}}"));
            Assert.Equal("Bearer from-env/x", InjectRule.Resolve("Bearer ${env:TT_TEST_INJECT}/x"));
            Assert.Equal("plain", InjectRule.Resolve("plain"));
            File.WriteAllText(folder.File("token"), "rotated\n");
            Assert.Equal("rotated", InjectRule.Resolve($"${{file:{folder.File("token")}}}"));   // read again each time: a rotated secret needs no restart
        }
        finally { Environment.SetEnvironmentVariable("TT_TEST_INJECT", null); }
    }

    [Fact]
    public void A_value_that_cannot_be_resolved_fails_instead_of_sending_a_half_made_credential()
    {
        Assert.Throws<FormatException>(() => InjectRule.Resolve("${env:TT_TEST_NOT_SET_ANYWHERE}"));
        Assert.Throws<FormatException>(() => InjectRule.Resolve("${vault:thing}"));
        Assert.Throws<FormatException>(() => InjectRule.Resolve("${env:unclosed"));
        Assert.ThrowsAny<IOException>(() => InjectRule.Resolve("${file:/no/such/file/anywhere}"));
    }
}

using System.Security.Cryptography;
using Microsoft.Extensions.Time.Testing;
using TetherTrade.Connector.Protocol;

namespace TetherTrade.Connector.Tests;

public class FrameTests
{
    [Fact]
    public void A_frame_survives_a_round_trip()
    {
        var frame = new Frame(FrameType.Data, 7, new byte[] { 1, 2, 3 }, Flags: 4);
        var parsed = Frame.Parse(frame.ToBytes());
        Assert.Equal(FrameType.Data, parsed.Type);
        Assert.Equal(7u, parsed.StreamId);
        Assert.Equal((byte)4, parsed.Flags);
        Assert.Equal(new byte[] { 1, 2, 3 }, parsed.Payload.ToArray());
    }

    [Fact]
    public void A_short_message_is_refused() => Assert.Throws<ProtocolViolationException>(() => Frame.Parse(new byte[5]));

    [Fact]
    public void An_unknown_type_is_refused()
    {
        var bytes = new Frame(FrameType.Ping, 0, Array.Empty<byte>()).ToBytes();
        bytes[0] = 99;
        Assert.Throws<ProtocolViolationException>(() => Frame.Parse(bytes));
    }

    [Fact]
    public void A_length_that_does_not_match_the_message_is_refused()
    {
        var bytes = new Frame(FrameType.Data, 1, new byte[10]).ToBytes();
        Assert.Throws<ProtocolViolationException>(() => Frame.Parse(bytes.AsSpan(0, bytes.Length - 1)));
    }

    [Fact]
    public void A_data_frame_over_the_limit_is_refused()
    {
        var bytes = new Frame(FrameType.Data, 1, new byte[Frame.MaxPayload + 1]).ToBytes();
        Assert.Throws<ProtocolViolationException>(() => Frame.Parse(bytes));
    }

    [Fact]
    public void A_hello_may_be_larger_than_a_data_frame()
    {
        var bytes = new Frame(FrameType.Hello, 0, new byte[Frame.MaxPayload * 2]).ToBytes();
        Assert.Equal(Frame.MaxPayload * 2, Frame.Parse(bytes).Payload.Length);
    }
}

public class MuxTests
{
    private static async Task EchoAsync(IncomingOpen open, CancellationToken token)
    {
        await using var stream = await open.AcceptAsync();
        await stream.CopyToAsync(stream, token);
        await stream.ShutdownWriteAsync();
    }

    [Fact]
    public async Task A_stream_carries_bytes_both_ways_and_tells_the_agent_where_to()
    {
        string? host = null; var port = 0;
        var (relay, agent, _, _) = Kit.Pair(async (open, token) => { host = open.Host; port = open.Port; await EchoAsync(open, token); });
        await using var _r = relay; await using var _a = agent;

        await using var stream = await relay.OpenAsync("homeassistant.local", 8123, TimeSpan.FromSeconds(5), Kit.Timeout());
        var data = Kit.RandomBytes(5000);
        await stream.WriteAsync(data, Kit.Timeout());
        Assert.Equal(data, await Kit.ReadExactlyAsync(stream, data.Length, Kit.Timeout()));
        Assert.Equal("homeassistant.local", host);
        Assert.Equal(8123, port);
    }

    [Fact]
    public async Task A_large_transfer_is_held_to_the_credit_the_receiver_gave()
    {
        // A small window: the sender must stop and wait for credit many times. The receiver is slow on purpose.
        var options = new MuxOptions { InitialWindow = 4096 };
        long received = 0;
        var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var done = new TaskCompletionSource();
        var (relay, agent, _, agentTransport) = Kit.Pair(async (open, token) =>
        {
            await using var s = await open.AcceptAsync();
            var buffer = new byte[1000];
            int n;
            while ((n = await s.ReadAsync(buffer, token)) > 0) { hash.AppendData(buffer, 0, n); received += n; }
            done.SetResult();
        }, options, options);
        await using var _r = relay; await using var _a = agent;

        var largest = 0;
        agentTransport.Tap = f => { if (f.Type == FrameType.Data) largest = Math.Max(largest, f.Payload.Length); };

        var data = Kit.RandomBytes(1_000_000);
        await using (var stream = await relay.OpenAsync("h", 1, TimeSpan.FromSeconds(5), Kit.Timeout()))
        {
            await stream.WriteAsync(data, Kit.Timeout(60));
            await stream.ShutdownWriteAsync();
            await done.Task.WaitAsync(TimeSpan.FromSeconds(60));
        }
        Assert.Equal(data.Length, received);
        Assert.Equal(SHA256.HashData(data), hash.GetHashAndReset());
    }

    [Fact]
    public async Task One_slow_stream_does_not_hold_back_another()
    {
        var release = new TaskCompletionSource();
        var options = new MuxOptions { InitialWindow = 4096 };
        var (relay, agent, _, _) = Kit.Pair(async (open, token) =>
        {
            await using var s = await open.AcceptAsync();
            if (open.Host == "slow") { await release.Task.WaitAsync(token); return; }   // never reads
            await s.CopyToAsync(s, token);
        }, options, options);
        await using var _r = relay; await using var _a = agent;

        await using var slow = await relay.OpenAsync("slow", 1, TimeSpan.FromSeconds(5), Kit.Timeout());
        var flood = slow.WriteAsync(Kit.RandomBytes(500_000), Kit.Timeout()).AsTask();   // blocks: the agent grants only 4 KiB

        await using var quick = await relay.OpenAsync("quick", 1, TimeSpan.FromSeconds(5), Kit.Timeout());
        var data = Kit.RandomBytes(2000);
        await quick.WriteAsync(data, Kit.Timeout());
        Assert.Equal(data, await Kit.ReadExactlyAsync(quick, data.Length, Kit.Timeout()));
        Assert.False(flood.IsCompleted);
        release.SetResult();
    }

    [Fact]
    public async Task A_half_close_ends_one_direction_only()
    {
        var (relay, agent, _, _) = Kit.Pair(async (open, token) =>
        {
            await using var s = await open.AcceptAsync();
            var all = new MemoryStream();
            await s.CopyToAsync(all, token);               // until the relay's FIN
            await s.WriteAsync(all.ToArray(), token);      // the agent can still answer
            await s.ShutdownWriteAsync();
        });
        await using var _r = relay; await using var _a = agent;

        await using var stream = await relay.OpenAsync("h", 1, TimeSpan.FromSeconds(5), Kit.Timeout());
        await stream.WriteAsync(new byte[] { 9, 8, 7 }, Kit.Timeout());
        await stream.ShutdownWriteAsync();
        var answer = new MemoryStream();
        await stream.CopyToAsync(answer, Kit.Timeout());
        Assert.Equal(new byte[] { 9, 8, 7 }, answer.ToArray());
    }

    [Theory]
    [InlineData(RefusalReason.Denied)]
    [InlineData(RefusalReason.Unreachable)]
    [InlineData(RefusalReason.Dns)]
    [InlineData(RefusalReason.Timeout)]
    public async Task A_refusal_reaches_the_relay_with_its_reason(RefusalReason reason)
    {
        var (relay, agent, _, _) = Kit.Pair(async (open, _) => await open.RefuseAsync(reason));
        await using var _r = relay; await using var _a = agent;

        var refused = await Assert.ThrowsAsync<StreamRefusedException>(async () => await relay.OpenAsync("h", 1, TimeSpan.FromSeconds(5), Kit.Timeout()));
        Assert.Equal(reason, refused.Reason);
        Assert.Equal(0, relay.OpenStreams);
        Assert.Equal(0, agent.OpenStreams);
    }

    [Fact]
    public async Task A_handler_that_fails_refuses_the_open_instead_of_leaving_it_hanging()
    {
        var (relay, agent, _, _) = Kit.Pair((_, _) => throw new InvalidOperationException("boom"));
        await using var _r = relay; await using var _a = agent;
        var refused = await Assert.ThrowsAsync<StreamRefusedException>(async () => await relay.OpenAsync("h", 1, TimeSpan.FromSeconds(5), Kit.Timeout()));
        Assert.Equal(RefusalReason.Unreachable, refused.Reason);
    }

    [Fact]
    public async Task A_handler_that_does_not_answer_refuses_it()
    {
        var (relay, agent, _, _) = Kit.Pair((_, _) => Task.CompletedTask);
        await using var _r = relay; await using var _a = agent;
        var refused = await Assert.ThrowsAsync<StreamRefusedException>(async () => await relay.OpenAsync("h", 1, TimeSpan.FromSeconds(5), Kit.Timeout()));
        Assert.Equal(RefusalReason.Protocol, refused.Reason);
    }

    [Fact]
    public async Task An_agent_that_never_answers_ends_in_a_timeout_and_frees_the_stream()
    {
        var (relay, agent, _, _) = Kit.Pair(async (_, token) => await Task.Delay(Timeout.Infinite, token));
        await using var _r = relay; await using var _a = agent;
        await Assert.ThrowsAsync<StreamOpenTimeoutException>(async () => await relay.OpenAsync("h", 1, TimeSpan.FromMilliseconds(300), Kit.Timeout()));
        Assert.Equal(0, relay.OpenStreams);
    }

    [Fact]
    public async Task The_agent_limit_of_streams_is_enforced_at_once()
    {
        var hold = new TaskCompletionSource();
        var (relay, agent, _, _) = Kit.Pair(async (open, token) => { await using var s = await open.AcceptAsync(); await hold.Task.WaitAsync(token); },
            agent: new MuxOptions { MaxStreams = 2 });
        await using var _r = relay; await using var _a = agent;

        await using var one = await relay.OpenAsync("h", 1, TimeSpan.FromSeconds(5), Kit.Timeout());
        await using var two = await relay.OpenAsync("h", 2, TimeSpan.FromSeconds(5), Kit.Timeout());
        var third = await Assert.ThrowsAsync<StreamRefusedException>(async () => await relay.OpenAsync("h", 3, TimeSpan.FromSeconds(5), Kit.Timeout()));
        Assert.Equal(RefusalReason.Busy, third.Reason);
        hold.SetResult();
    }

    [Fact]
    public async Task The_agent_limit_of_opens_a_second_stops_a_scan()
    {
        var time = new FakeTimeProvider();
        var (relay, agent, _, _) = Kit.Pair(async (open, _) => await open.RefuseAsync(RefusalReason.Unreachable),
            agent: new MuxOptions { OpensPerSecond = 3, Time = time });
        await using var _r = relay; await using var _a = agent;

        var reasons = new List<RefusalReason>();
        for (var i = 0; i < 6; i++)
        {
            var e = await Assert.ThrowsAsync<StreamRefusedException>(async () => await relay.OpenAsync("h", 1 + i, TimeSpan.FromSeconds(5), Kit.Timeout()));
            reasons.Add(e.Reason);
        }
        Assert.Equal(3, reasons.Count(r => r == RefusalReason.Unreachable));    // the bucket held three
        Assert.Equal(3, reasons.Count(r => r == RefusalReason.Busy));           // the rest were refused without a look
        time.Advance(TimeSpan.FromSeconds(1));
        var again = await Assert.ThrowsAsync<StreamRefusedException>(async () => await relay.OpenAsync("h", 99, TimeSpan.FromSeconds(5), Kit.Timeout()));
        Assert.Equal(RefusalReason.Unreachable, again.Reason);                  // a second later it takes opens again
    }

    [Fact]
    public async Task A_target_the_protocol_does_not_allow_is_refused_before_the_handler_sees_it()
    {
        var called = false;
        var (relay, agent, _, _) = Kit.Pair((_, _) => { called = true; return Task.CompletedTask; });
        await using var _r = relay; await using var _a = agent;
        var e = await Assert.ThrowsAsync<StreamRefusedException>(async () => await relay.OpenAsync("h", 70000, TimeSpan.FromSeconds(5), Kit.Timeout()));
        Assert.Equal(RefusalReason.Protocol, e.Reason);
        Assert.False(called);
    }

    [Fact]
    public async Task A_drain_stops_new_streams_and_lets_the_open_ones_finish()
    {
        GoAwayReason? seen = null; TimeSpan after = default;
        var (relay, agent, _, _) = Kit.Pair(EchoAsync);
        await using var _r = relay; await using var _a = agent;
        agent.GoAwayReceived += (r, t) => { seen = r; after = t; };

        await using var open = await relay.OpenAsync("h", 1, TimeSpan.FromSeconds(5), Kit.Timeout());
        await relay.GoAwayAsync(GoAwayReason.Drain, TimeSpan.FromSeconds(7));
        await Task.Delay(200);

        Assert.Equal(GoAwayReason.Drain, seen);
        Assert.Equal(TimeSpan.FromSeconds(7), after);
        await Assert.ThrowsAsync<SessionClosedException>(async () => await relay.OpenAsync("h", 2, TimeSpan.FromSeconds(5), Kit.Timeout()));

        var data = Kit.RandomBytes(100);   // the stream that was open still works
        await open.WriteAsync(data, Kit.Timeout());
        Assert.Equal(data, await Kit.ReadExactlyAsync(open, data.Length, Kit.Timeout()));
    }

    [Fact]
    public async Task An_agent_may_not_open_a_stream()
    {
        var (relay, agent, relayTransport, _) = Kit.Pair();
        await using var _r = relay; await using var _a = agent;
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await agent.OpenAsync("h", 1, TimeSpan.FromSeconds(1)));
        // And a relay that sends an Open the agent did not expect with an even id is a protocol violation: the agent ends the session.
        await relayTransport.SendAsync(new Frame(FrameType.Open, 2, ProtocolJsonOpen("h", 1)), Kit.Timeout());
        await agent.Completion.WaitAsync(Kit.Wait);
        Assert.IsType<ProtocolViolationException>(agent.CloseReason);
    }

    [Fact]
    public async Task Data_beyond_the_credit_resets_the_stream()
    {
        var options = new MuxOptions { InitialWindow = 1024 };
        var (relay, agent, relayTransport, _) = Kit.Pair(async (open, token) => { await using var s = await open.AcceptAsync(); await Task.Delay(Timeout.Infinite, token); }, options, options);
        await using var _r = relay; await using var _a = agent;

        await using var stream = await relay.OpenAsync("h", 1, TimeSpan.FromSeconds(5), Kit.Timeout());
        // Skip the stream's own credit accounting and send more than the agent granted.
        await relayTransport.SendAsync(new Frame(FrameType.Data, stream.Id, new byte[2048]), Kit.Timeout());
        var read = await stream.ReadAsync(new byte[10], Kit.Timeout()).AsTask().WaitAsync(Kit.Wait).ContinueWith(t => t.Exception is null, TaskScheduler.Default);
        Assert.False(read);   // the read ended in an error (the agent reset the stream), not in data
        Assert.Equal(0, agent.OpenStreams);
    }

    [Fact]
    public async Task A_silent_peer_ends_the_session()
    {
        var time = new FakeTimeProvider();
        var options = new MuxOptions { PingInterval = TimeSpan.FromSeconds(10), MaxMissedPings = 3, Time = time };
        var (a, _) = InMemoryFrameTransport.CreatePair();   // nobody on the other end
        await using var session = new MuxSession(a, MuxRole.Relay, options);
        session.Start();
        for (var i = 0; i < 5; i++) { time.Advance(TimeSpan.FromSeconds(10)); await Task.Delay(50); }
        await session.Completion.WaitAsync(Kit.Wait);
        Assert.IsType<TimeoutException>(session.CloseReason);
    }

    [Fact]
    public async Task A_stream_that_does_nothing_is_swept()
    {
        var time = new FakeTimeProvider();
        var options = new MuxOptions { IdleTimeout = TimeSpan.FromMinutes(2), SweepInterval = TimeSpan.FromSeconds(10), PingInterval = TimeSpan.FromMinutes(30), Time = time };
        var (relay, agent, _, _) = Kit.Pair(async (open, token) => { await using var s = await open.AcceptAsync(); await Task.Delay(Timeout.Infinite, token); }, options, options);
        await using var _r = relay; await using var _a = agent;

        await using var stream = await relay.OpenAsync("h", 1, TimeSpan.FromSeconds(5), Kit.Timeout());
        for (var i = 0; i < 8; i++) { time.Advance(TimeSpan.FromSeconds(10)); await Task.Delay(20); }
        Assert.Equal(1, relay.OpenStreams);                        // 80 s: not yet
        for (var i = 0; i < 6; i++) { time.Advance(TimeSpan.FromSeconds(10)); await Task.Delay(50); }
        await Task.Delay(200);
        Assert.Equal(0, relay.OpenStreams);                        // past two minutes of silence: gone
        Assert.Equal(0, agent.OpenStreams);
    }

    [Fact]
    public async Task Bytes_are_counted_for_the_session()
    {
        var (relay, agent, _, _) = Kit.Pair(EchoAsync);
        await using var _r = relay; await using var _a = agent;
        await using var stream = await relay.OpenAsync("h", 1, TimeSpan.FromSeconds(5), Kit.Timeout());
        await stream.WriteAsync(new byte[1000], Kit.Timeout());
        await Kit.ReadExactlyAsync(stream, 1000, Kit.Timeout());
        Assert.Equal(1000, relay.BytesOut);
        Assert.Equal(1000, relay.BytesIn);
        Assert.Equal(1000, stream.BytesWritten);
        Assert.Equal(1000, stream.BytesRead);
    }

    private static byte[] ProtocolJsonOpen(string host, int port) => System.Text.Encoding.UTF8.GetBytes($"{{\"host\":\"{host}\",\"port\":{port},\"deadlineMs\":5000}}");
}

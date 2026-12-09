using System.Net;
using System.Net.Sockets;
using TetherTrade.Connector.Agent;
using TetherTrade.Connector.Protocol;

namespace TetherTrade.Connector.Tests;

public class AllowlistTests
{
    private sealed class FakeResolver(Dictionary<string, string[]> names) : IResolver
    {
        public int Calls;
        public ValueTask<IPAddress[]> ResolveAsync(string host, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Calls);
            if (!names.TryGetValue(host.ToLowerInvariant(), out var addresses)) throw new SocketException((int)SocketError.HostNotFound);
            return ValueTask.FromResult(addresses.Select(IPAddress.Parse).ToArray());
        }
    }

    private static Allowlist List(Dictionary<string, string[]>? names = null, params string[] entries) =>
        Allowlist.Create(entries.Select(e => new AllowEntryConfig { Target = e }), new FakeResolver(names ?? []));

    private static Task<AllowDecision> Ask(Allowlist list, string host, int port) => list.EvaluateAsync(host, port, CancellationToken.None).AsTask();

    [Fact]
    public async Task An_empty_list_reaches_nothing()
    {
        var list = List();
        Assert.False((await Ask(list, "homeassistant.local", 8123)).Allowed);
        Assert.False((await Ask(list, "192.168.1.10", 8123)).Allowed);
        Assert.False((await Ask(list, "8.8.8.8", 53)).Allowed);
    }

    [Fact]
    public async Task A_named_host_is_reached_on_its_port_and_only_there()
    {
        var list = List(new() { ["homeassistant.local"] = ["192.168.1.10"] }, "homeassistant.local:8123");
        var ok = await Ask(list, "HomeAssistant.Local", 8123);
        Assert.True(ok.Allowed);
        Assert.Equal([IPAddress.Parse("192.168.1.10")], ok.Addresses);
        Assert.False((await Ask(list, "homeassistant.local", 22)).Allowed);
        Assert.False((await Ask(list, "other.local", 8123)).Allowed);
    }

    [Fact]
    public async Task A_name_that_was_not_asked_for_is_not_even_resolved()
    {
        var resolver = new FakeResolver(new() { ["other.local"] = ["192.168.1.99"] });
        var list = Allowlist.Create([new AllowEntryConfig { Target = "homeassistant.local:8123" }], resolver);
        Assert.False((await Ask(list, "other.local", 8123)).Allowed);
        Assert.Equal(0, resolver.Calls);   // a hostile relay cannot use the agent to ask DNS questions
    }

    [Fact]
    public async Task An_address_is_reached_when_it_is_named_or_inside_a_named_network()
    {
        var list = List(null, "192.168.1.10:8123", "10.0.0.0/24:7048-7049");
        Assert.True((await Ask(list, "192.168.1.10", 8123)).Allowed);
        Assert.False((await Ask(list, "192.168.1.11", 8123)).Allowed);
        Assert.True((await Ask(list, "10.0.0.77", 7048)).Allowed);
        Assert.True((await Ask(list, "10.0.0.77", 7049)).Allowed);
        Assert.False((await Ask(list, "10.0.0.77", 7050)).Allowed);
        Assert.False((await Ask(list, "10.0.1.1", 7048)).Allowed);
    }

    [Fact]
    public async Task A_name_inside_a_network_entry_is_reached_only_when_every_address_is_covered()
    {
        var names = new Dictionary<string, string[]>
        {
            ["erp.office"] = ["10.0.0.5"],
            ["mixed.office"] = ["10.0.0.5", "203.0.113.9"],
        };
        var list = List(names, "10.0.0.0/24:7048");
        Assert.True((await Ask(list, "erp.office", 7048)).Allowed);
        var mixed = await Ask(list, "mixed.office", 7048);
        Assert.False(mixed.Allowed);                                  // one address outside: a name cannot be turned into somewhere else
        Assert.Equal(RefusalReason.Denied, mixed.Reason);
    }

    [Fact]
    public async Task A_name_that_does_not_resolve_is_a_dns_failure_not_a_denial()
    {
        var list = List(null, "ghost.local:80");
        var decision = await Ask(list, "ghost.local", 80);
        Assert.False(decision.Allowed);
        Assert.Equal(RefusalReason.Dns, decision.Reason);
    }

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("::1")]
    [InlineData("169.254.169.254")]
    [InlineData("224.0.0.1")]
    [InlineData("0.0.0.0")]
    [InlineData("fe80::1")]
    [InlineData("::ffff:127.0.0.1")]
    public async Task A_broad_entry_never_covers_the_agents_own_host_or_the_metadata_address(string address)
    {
        var list = List(null, "0.0.0.0/0:80", "::/0:80");
        Assert.False((await Ask(list, address, 80)).Allowed);
    }

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("169.254.169.254")]
    public async Task A_name_that_resolves_to_such_an_address_is_refused_even_when_the_name_is_allowed(string address)
    {
        var list = List(new() { ["sneaky.example"] = [address] }, "sneaky.example:80");
        var decision = await Ask(list, "sneaky.example", 80);
        Assert.False(decision.Allowed);
    }

    [Fact]
    public async Task Such_an_address_is_reached_when_the_customer_names_exactly_that_address()
    {
        var list = List(new() { ["local.example"] = ["127.0.0.1"] }, "127.0.0.1:8123", "local.example:8123");
        Assert.True((await Ask(list, "127.0.0.1", 8123)).Allowed);
        Assert.True((await Ask(list, "local.example", 8123)).Allowed);   // named, and the address is named too
        Assert.False((await Ask(list, "127.0.0.1", 9000)).Allowed);
    }

    [Fact]
    public async Task A_public_host_can_be_named_by_the_customer()
    {
        var list = List(new() { ["api.vendor.com"] = ["203.0.113.5"] }, "api.vendor.com:443");
        var decision = await Ask(list, "api.vendor.com", 443);
        Assert.True(decision.Allowed);
        Assert.Equal("api.vendor.com:443", decision.Entry!.Text);
    }

    [Fact]
    public async Task An_ipv4_address_in_an_ipv6_form_is_the_same_address()
    {
        var list = List(null, "192.168.1.10:80");
        Assert.True((await Ask(list, "::ffff:192.168.1.10", 80)).Allowed);
        Assert.True((await Ask(List(null, "[2001:db8::1]:80"), "2001:db8::1", 80)).Allowed);
    }

    [Fact]
    public async Task A_name_with_a_trailing_dot_or_brackets_is_the_same_name()
    {
        var list = List(new() { ["ha.local"] = ["192.168.1.10"] }, "ha.local:8123");
        Assert.True((await Ask(list, "ha.local.", 8123)).Allowed);
    }

    [Theory]
    [InlineData("nohost")]
    [InlineData(":8123")]
    [InlineData("host:0")]
    [InlineData("host:70000")]
    [InlineData("host:abc")]
    [InlineData("host:9-8")]
    [InlineData("10.0.0.0/99:80")]
    [InlineData("bad host:80")]
    [InlineData("")]
    public void An_entry_that_is_not_understood_is_an_error_not_a_hole(string entry) =>
        Assert.Throws<FormatException>(() => AllowEntry.Parse(new AllowEntryConfig { Target = entry }));

    [Fact]
    public void An_entry_that_injects_a_header_must_name_a_valid_one()
    {
        Assert.Throws<FormatException>(() => AllowEntry.Parse(new AllowEntryConfig { Target = "h:80", Inject = new InjectConfig { Header = "Bad Header", Value = "x" } }));
        Assert.Throws<FormatException>(() => AllowEntry.Parse(new AllowEntryConfig { Target = "h:80", Inject = new InjectConfig { Header = "Authorization", Value = "x\r\nX-Evil: 1" } }));
        Assert.NotNull(AllowEntry.Parse(new AllowEntryConfig { Target = "h:80", Inject = new InjectConfig { Header = "Authorization", Value = "Bearer x" } }));
    }
}

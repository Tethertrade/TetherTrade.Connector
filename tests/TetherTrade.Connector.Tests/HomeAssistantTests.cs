using System.Net;
using TetherTrade.Connector.Agent;

namespace TetherTrade.Connector.Tests;

/// <summary>What the agent does as an app of Home Assistant. The container itself, started as Home Assistant starts it, is tests/home-assistant.sh.</summary>
[Collection("environment")]
public class HomeAssistantOptionsTests
{
    private static readonly string[] Names = ["TT_CONNECTOR_RELAY", "TT_CONNECTOR_ALLOW", "TT_CONNECTOR_PAIRING_CODE"];

    private static (AgentConfig Config, string? Code) Read(string json)
    {
        var saved = Names.ToDictionary(n => n, Environment.GetEnvironmentVariable);
        try
        {
            Environment.SetEnvironmentVariable("TT_CONNECTOR_RELAY", "https://connect.example.com");   // the image's
            HomeAssistant.Apply(json);
            return (ConfigWatcher.ApplyEnvironment(new AgentConfig()), Environment.GetEnvironmentVariable("TT_CONNECTOR_PAIRING_CODE"));
        }
        finally { foreach (var (name, value) in saved) Environment.SetEnvironmentVariable(name, value); }
    }

    [Fact]
    public void The_configuration_tab_says_the_code_and_what_it_may_reach()
    {
        var (config, code) = Read("""{"pairing_code": " ABCD-1234 ", "allow": ["homeassistant:8123", "192.168.1.30:443"]}""");
        Assert.Equal("ABCD-1234", code);
        Assert.Equal(["homeassistant:8123", "192.168.1.30:443"], config.Allow.Select(a => a.Target));
        Assert.Equal("https://connect.example.com", config.Relay);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"pairing_code": null, "allow": []}""")]
    public void An_empty_list_reaches_nothing(string json)
    {
        var (config, code) = Read(json);
        Assert.Empty(config.Allow);
        Assert.Null(code);
    }

    [Fact]
    public void Another_relay_can_be_named() => Assert.Equal("https://relay.test", Read("""{"allow": [], "relay": "https://relay.test"}""").Config.Relay);
}

public sealed class HomeAssistantPageTests : IAsyncLifetime
{
    private readonly TempFolder _folder = new();
    private readonly AgentState _state;
    private readonly HttpClient _http = new();
    private readonly string _address;
    private readonly HomeAssistantPage _page;

    public HomeAssistantPageTests()
    {
        var port = Kit.FreePort();
        _state = new AgentState(_folder.Path);
        _address = $"http://127.0.0.1:{port}/";
        _page = new HomeAssistantPage(_state, ["homeassistant:8123"], IPAddress.Loopback, "127.0.0.1", port);
    }

    private void Paired(string organization = "Acme BV", string fingerprint = "AA:BB") =>
        _state.SavePairing(new PairingRecord { Relay = "https://r", ConnectorId = "c", AgentId = "a", OrganizationName = organization, AuthorityFingerprint = fingerprint });

    private async Task<string> PressAsync(string organization, string fingerprint)
    {
        using var form = new FormUrlEncodedContent(new Dictionary<string, string> { ["organization"] = organization, ["fingerprint"] = fingerprint });
        using var response = await _http.PostAsync(_address, form);
        return await response.Content.ReadAsStringAsync();
    }

    private bool Confirmed => _state.LoadPairing()!.Confirmed;

    [Fact]
    public async Task It_shows_the_name_and_the_fingerprint_and_only_the_button_is_a_yes()
    {
        Assert.Contains("Not paired yet", await _http.GetStringAsync(_address));
        Paired();
        var page = await _http.GetStringAsync(_address);
        Assert.Contains("Acme BV", page);
        Assert.Contains("AA:BB", page);
        Assert.False(Confirmed);                                    // looking is no yes

        Assert.Contains("homeassistant:8123", await PressAsync("Acme BV", "AA:BB"));
        Assert.True(Confirmed);
        Assert.DoesNotContain("<button", await _http.GetStringAsync(_address));
    }

    [Theory]
    [InlineData("Acme BV", "CC:DD")]
    [InlineData("Someone else", "AA:BB")]
    [InlineData("", "")]
    public async Task A_yes_to_something_else_than_the_pairing_is_no_yes(string organization, string fingerprint)
    {
        Paired();
        await PressAsync(organization, fingerprint);
        Assert.False(Confirmed);
    }

    [Fact]
    public async Task A_name_is_shown_as_text_and_comes_back_as_it_was()
    {
        const string name = "\"><script>alert(1)</script> & Zoë";
        Paired(name);
        Assert.DoesNotContain("<script", await _http.GetStringAsync(_address));
        await PressAsync(name, "AA:BB");
        Assert.True(Confirmed);
    }

    [Fact]
    public async Task It_says_why_the_pairing_did_not_work()
    {
        _page.Problem = "The relay did not accept the code (400).";
        Assert.Contains("did not accept the code", await _http.GetStringAsync(_address));
    }

    [Fact]
    public async Task Only_Home_Assistant_may_ask()
    {
        Paired();
        var port = Kit.FreePort();
        await using var page = new HomeAssistantPage(_state, [], HomeAssistantPage.Caller, "127.0.0.1", port);
        using var form = new FormUrlEncodedContent(new Dictionary<string, string> { ["organization"] = "Acme BV", ["fingerprint"] = "AA:BB" });
        using var response = await _http.PostAsync($"http://127.0.0.1:{port}/", form);
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.DoesNotContain("Acme", await response.Content.ReadAsStringAsync());
        Assert.False(Confirmed);
    }

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        await _page.DisposeAsync();
        _http.Dispose();
        _folder.Dispose();
    }
}

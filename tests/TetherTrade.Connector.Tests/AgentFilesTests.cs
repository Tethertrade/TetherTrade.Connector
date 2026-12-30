using System.Text.Json;
using Microsoft.Extensions.Time.Testing;
using TetherTrade.Connector.Agent;

namespace TetherTrade.Connector.Tests;

/// <summary>A folder for one test, removed after it.</summary>
internal sealed class TempFolder : IDisposable
{
    public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "tt-connector-tests-" + Guid.NewGuid().ToString("N"));
    public TempFolder() => Directory.CreateDirectory(Path);
    public string File(string name) => System.IO.Path.Combine(Path, name);
    public void Dispose() { try { Directory.Delete(Path, recursive: true); } catch (IOException) { } }
}

/// <summary>Tests that read or set the TT_CONNECTOR_* variables run one at a time (the environment is the process's).</summary>
[CollectionDefinition("environment", DisableParallelization = true)]
public sealed class EnvironmentCollection;

[Collection("environment")]
public class ConfigTests
{
    private sealed class NoResolver : IResolver
    {
        public ValueTask<System.Net.IPAddress[]> ResolveAsync(string host, CancellationToken cancellationToken) => ValueTask.FromResult(Array.Empty<System.Net.IPAddress>());
    }

    private const string Json = """
        {
          // what this agent may reach: nothing else
          "relay": "https://connect.example.com",
          "allow": [
            "homeassistant.local:8123",
            { "target": "192.168.1.20:8123", "tls": true, "tlsFingerprint": "AA:BB",
              "inject": { "header": "Authorization", "value": "Bearer ${file:/run/secrets/ha}" },
              "methods": ["GET", "POST"], "paths": ["/api/*"] },
          ],
          "audit": { "path": "-", "keep": 2 },
        }
        """;

    [Fact]
    public void The_file_takes_strings_and_objects_comments_and_trailing_commas()
    {
        var config = JsonSerializer.Deserialize(Json, AgentJson.Default.AgentConfig)!;
        Assert.Equal("https://connect.example.com", config.Relay);
        Assert.Equal(2, config.Allow.Count);
        Assert.Equal("homeassistant.local:8123", config.Allow[0].Target);
        Assert.Null(config.Allow[0].Inject);
        var second = config.Allow[1];
        Assert.True(second.Tls);
        Assert.Equal("AA:BB", second.TlsFingerprint);
        Assert.Equal("Authorization", second.Inject!.Header);
        Assert.Equal(["GET", "POST"], second.Methods);
        Assert.Equal(["/api/*"], second.Paths);
        Assert.Equal("-", config.Audit.Path);
        Assert.Equal(2, config.Audit.Keep);
        Assert.Equal(64, config.MaxStreams);   // the defaults stay
    }

    [Fact]
    public void A_plain_entry_is_written_back_as_a_string()
    {
        var text = JsonSerializer.Serialize(new AgentConfig { Allow = [new AllowEntryConfig { Target = "a:1" }] }, AgentJson.Default.AgentConfig);
        using var document = JsonDocument.Parse(text);
        Assert.Equal(JsonValueKind.String, document.RootElement.GetProperty("allow")[0].ValueKind);
    }

    [Fact]
    public void The_environment_fills_in_what_the_file_does_not_say()
    {
        var saved = (Environment.GetEnvironmentVariable("TT_CONNECTOR_RELAY"), Environment.GetEnvironmentVariable("TT_CONNECTOR_ALLOW"));
        try
        {
            Environment.SetEnvironmentVariable("TT_CONNECTOR_RELAY", "https://relay.test");
            Environment.SetEnvironmentVariable("TT_CONNECTOR_ALLOW", "a.local:80, b.local:443 ,a.local:80");
            var config = ConfigWatcher.ApplyEnvironment(new AgentConfig());
            Assert.Equal("https://relay.test", config.Relay);
            Assert.Equal(["a.local:80", "b.local:443"], config.Allow.Select(a => a.Target));
        }
        finally
        {
            Environment.SetEnvironmentVariable("TT_CONNECTOR_RELAY", saved.Item1);
            Environment.SetEnvironmentVariable("TT_CONNECTOR_ALLOW", saved.Item2);
        }
    }

    [Fact]
    public void The_file_is_read_again_when_it_changes_and_a_broken_file_keeps_the_last_good_one()
    {
        using var folder = new TempFolder();
        var path = folder.File("connector.json");
        File.WriteAllText(path, """{ "allow": ["a.local:80"] }""");
        var time = new FakeTimeProvider();
        var watcher = new ConfigWatcher(path, new NoResolver(), time);
        Assert.Single(watcher.Snapshot().Allowlist.Entries);

        File.WriteAllText(path, """{ "allow": ["a.local:80", "b.local:80"] }""");
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(1));
        time.Advance(TimeSpan.FromSeconds(2));
        Assert.Equal(2, watcher.Snapshot().Allowlist.Entries.Count);

        File.WriteAllText(path, """{ "allow": [ "no port here" ] }""");
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(2));
        time.Advance(TimeSpan.FromSeconds(2));
        Assert.Equal(2, watcher.Snapshot().Allowlist.Entries.Count);   // not understood: the last good one stays

        File.WriteAllText(path, "{ not json");
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(3));
        time.Advance(TimeSpan.FromSeconds(2));
        Assert.Equal(2, watcher.Snapshot().Allowlist.Entries.Count);

        File.WriteAllText(path, """{ "allow": [] }""");
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(4));
        time.Advance(TimeSpan.FromSeconds(2));
        Assert.Empty(watcher.Snapshot().Allowlist.Entries);             // emptying the list is how a customer shuts the agent
    }
}

public class StateTests
{
    [Fact]
    public void The_identity_is_made_once_and_kept()
    {
        using var folder = new TempFolder();
        var state = new AgentState(folder.Path);
        Assert.False(state.HasIdentity);
        using var first = state.LoadOrCreateIdentity("nas");
        Assert.True(state.HasIdentity);
        using var second = new AgentState(folder.Path).LoadOrCreateIdentity("nas");
        Assert.Equal(first.Certificate.Thumbprint, second.Certificate.Thumbprint);
    }

    [Fact]
    public void The_pairing_is_saved_and_read_back()
    {
        using var folder = new TempFolder();
        var state = new AgentState(folder.Path);
        Assert.Null(state.LoadPairing());
        state.SavePairing(new PairingRecord { Relay = "https://r", ConnectorId = "c", AgentId = "a", OrganizationName = "Acme", Authorities = ["AAAA"], AuthorityFingerprint = "AA:BB", Confirmed = true });
        var back = state.LoadPairing()!;
        Assert.Equal("Acme", back.OrganizationName);
        Assert.True(back.Confirmed);
        Assert.Equal(["AAAA"], back.Authorities);
    }

    [Fact]
    public void The_identity_file_is_private_where_the_system_has_modes()
    {
        if (OperatingSystem.IsWindows()) return;
        using var folder = new TempFolder();
        using var _ = new AgentState(folder.Path).LoadOrCreateIdentity("nas");
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(folder.File("identity.pfx")));
    }
}

public class AuditTests
{
    private static AuditEntry Entry(string target = "ha.local:8123") =>
        new(DateTimeOffset.UtcNow, "stream", target, "ha.local:8123", "closed", 10, 20, 5.5, "org-1", null);

    [Fact]
    public void Every_stream_is_a_line_with_the_target_and_the_numbers_and_never_content()
    {
        using var folder = new TempFolder();
        var log = new FileAuditLog(folder.File("audit.log"), 1_000_000, 3);
        log.Record(Entry());
        log.Record(Entry("other:1"));
        var lines = File.ReadAllLines(folder.File("audit.log"));
        Assert.Equal(2, lines.Length);
        using var document = JsonDocument.Parse(lines[0]);
        Assert.Equal("ha.local:8123", document.RootElement.GetProperty("target").GetString());
        Assert.Equal(10, document.RootElement.GetProperty("bytesToTarget").GetInt64());
        Assert.Equal("closed", document.RootElement.GetProperty("outcome").GetString());
    }

    [Fact]
    public void The_log_rotates_and_never_grows_without_bound()
    {
        using var folder = new TempFolder();
        var path = folder.File("audit.log");
        var log = new FileAuditLog(path, 600, 2);
        for (var i = 0; i < 60; i++) log.Record(Entry());
        Assert.True(File.Exists(path));
        Assert.True(File.Exists(path + ".1"));
        Assert.True(File.Exists(path + ".2"));
        Assert.False(File.Exists(path + ".3"));
        Assert.True(new FileInfo(path).Length <= 600);
    }

    [Fact]
    public void A_log_that_cannot_be_written_does_not_stop_the_agent()
    {
        using var folder = new TempFolder();
        File.WriteAllText(folder.File("blocker"), "a file where a folder should be");
        var log = new FileAuditLog(folder.File("blocker/audit.log"), 1000, 1);
        Assert.Null(Record.Exception(() => log.Record(Entry())));   // does not throw
    }
}

[Collection("environment")]
public class CliTests
{
    private static Task<int> RunAsync(TempFolder folder, params string[] args) => RunAsync(folder, nameTheFile: true, args);

    private static async Task<int> RunAsync(TempFolder folder, bool nameTheFile, params string[] args)
    {
        var saved = (Environment.GetEnvironmentVariable("TT_CONNECTOR_STATE"), Environment.GetEnvironmentVariable("TT_CONNECTOR_CONFIG"));
        try
        {
            Environment.SetEnvironmentVariable("TT_CONNECTOR_STATE", folder.Path);
            Environment.SetEnvironmentVariable("TT_CONNECTOR_CONFIG", nameTheFile ? folder.File("connector.json") : null);
            return await Cli.RunAsync(args);
        }
        finally
        {
            Environment.SetEnvironmentVariable("TT_CONNECTOR_STATE", saved.Item1);
            Environment.SetEnvironmentVariable("TT_CONNECTOR_CONFIG", saved.Item2);
        }
    }

    [Fact]
    public async Task Version_and_status_answer_and_exit_cleanly()
    {
        using var folder = new TempFolder();
        Assert.Equal(0, await RunAsync(folder, "version"));
        Assert.Equal(0, await RunAsync(folder, "status"));
    }

    [Fact]
    public async Task An_unknown_command_is_a_usage_error()
    {
        using var folder = new TempFolder();
        Assert.Equal(2, await RunAsync(folder, "frobnicate"));
    }

    [Fact]
    public async Task Pairing_needs_a_code_and_a_relay()
    {
        using var folder = new TempFolder();
        Assert.Equal(2, await RunAsync(folder, "pair"));                 // no code
        Assert.Equal(2, await RunAsync(folder, "pair", "ABCD-1234"));    // no relay address
    }

    [Fact]
    public async Task An_agent_that_is_not_paired_does_not_run_and_cannot_be_confirmed()
    {
        using var folder = new TempFolder();
        await File.WriteAllTextAsync(folder.File("connector.json"), """{ "relay": "https://relay.invalid" }""");
        Assert.Equal(1, await RunAsync(folder, "run"));
        Assert.Equal(1, await RunAsync(folder, "confirm", "--yes"));
    }

    [Fact]
    public async Task A_paired_agent_waits_for_a_yes_before_it_connects_and_confirm_gives_it()
    {
        using var folder = new TempFolder();
        await File.WriteAllTextAsync(folder.File("connector.json"), """{ "relay": "https://relay.invalid" }""");
        new AgentState(folder.Path).SavePairing(new PairingRecord { Relay = "https://relay.invalid", ConnectorId = "c", AgentId = "a", OrganizationName = "Acme", Authorities = [], Confirmed = false });

        Assert.Equal(1, await RunAsync(folder, "run"));                  // paired, nobody said yes
        Assert.Equal(0, await RunAsync(folder, "confirm", "--yes"));
        Assert.True(new AgentState(folder.Path).LoadPairing()!.Confirmed);
    }

    [Fact]
    public async Task An_empty_file_that_a_mount_left_in_the_volume_does_not_stop_confirm()
    {
        using var folder = new TempFolder();
        await File.WriteAllTextAsync(folder.File("connector.json"), "");   // what Docker leaves in a volume when a file was mounted inside it
        new AgentState(folder.Path).SavePairing(new PairingRecord { Relay = "https://relay.invalid", ConnectorId = "c", AgentId = "a", OrganizationName = "Acme", Authorities = [], Confirmed = false });

        Assert.Equal(0, await RunAsync(folder, nameTheFile: false, "status"));
        Assert.Equal(0, await RunAsync(folder, nameTheFile: false, "confirm", "--yes"));
        Assert.True(new AgentState(folder.Path).LoadPairing()!.Confirmed);
    }

    [Fact]
    public void A_file_with_a_typo_is_named_in_the_error()
    {
        using var folder = new TempFolder();
        File.WriteAllText(folder.File("connector.json"), """{ "allow": [ "a.local:80" """);
        var error = Assert.Throws<JsonException>(() => ConfigWatcher.Load(folder.File("connector.json")));
        Assert.StartsWith(folder.File("connector.json") + " is not valid: ", error.Message, StringComparison.Ordinal);
    }
}

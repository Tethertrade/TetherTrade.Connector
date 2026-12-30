using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using TetherTrade.Connector.Agent;
using TetherTrade.Connector.Protocol;

namespace TetherTrade.Connector.Tests;

/// <summary>
/// The program itself, installed the way a customer installs it on this machine, against a fake relay: it is paired, waits for a yes, connects, carries a sealed call to a target, reads a changed configuration, comes back
/// after a restart with the same pairing, and is removed. It changes the machine, so it runs only when it is told what to install: <c>TTC_SERVICE_PROGRAM</c> (the published program, as a service of this machine; needs
/// administrator rights, on Linux and macOS through sudo) or <c>TTC_DRIVER</c> (a script that does the same steps elsewhere: tests/docker.sh, tests/kubernetes.sh). CI does both on machines it throws away.
/// </summary>
[Collection("environment")]
public class InstalledAgentTests
{
    private static readonly string? Program = Environment.GetEnvironmentVariable("TTC_SERVICE_PROGRAM");
    private static readonly string? Driver = Environment.GetEnvironmentVariable("TTC_DRIVER");
    /// <summary>The address the agent finds this test at. Loopback for a service of this machine.</summary>
    private static readonly string Host = Environment.GetEnvironmentVariable("TTC_HOST") ?? "127.0.0.1";

    /// <summary>The driver starts a new container for another address (docs/install/docker.md), instead of changing the file of an agent that runs.</summary>
    private static readonly bool AllowStartsAgain = Environment.GetEnvironmentVariable("TTC_ALLOW_STARTS_AGAIN") == "1";

    [Fact]
    public async Task It_is_installed_paired_confirmed_used_changed_restarted_and_removed()
    {
        if (Program is null && Driver is null) return;
        await using var world = new World(Host);
        using var first = Kit.TcpServer.Echo(Host);
        using var second = Kit.TcpServer.Echo(Host);
        IDriver driver = Program is not null ? new ServiceDriver(Path.GetFullPath(Program)) : new ScriptDriver(Driver!);
        try
        {
            await driver.InstallAsync(world.Address, $"{Host}:{first.Port}");
            await driver.PairAsync("CODE-1234");
            await UntilAsync(() => world.Paired is not null, "the agent pairing");

            await Task.Delay(TimeSpan.FromSeconds(4));
            Assert.Empty(world.Sessions);                                   // paired, but nobody has said yes
            await driver.ConfirmAsync();
            await UntilAsync(() => world.Sessions.Count == 1, "the agent connecting after the yes", seconds: 150);
            await world.EchoAsync(Host, first.Port);
            await world.RefusedAsync(Host, second.Port);

            await driver.AllowAsync(world.Address, $"{Host}:{second.Port}");
            await UntilAsync(async () => await world.IsAllowedAsync(Host, second.Port), "the agent reading its changed configuration", seconds: 150);   // Kubernetes shows a changed ConfigMap after a minute or so
            await world.EchoAsync(Host, second.Port);
            await world.RefusedAsync(Host, first.Port);
            if (!AllowStartsAgain) Assert.Single(world.Sessions);           // while it ran

            var running = world.Sessions.Count;
            await driver.RestartAsync();
            await UntilAsync(() => world.Sessions.Count > running, "the agent connecting after a restart");
            await world.EchoAsync(Host, second.Port);
            Assert.Equal(1, world.Pairings);                                // with the pairing it had

            var before = world.Sessions.Count;
            await driver.UpdateAsync(world.Address);
            await UntilAsync(() => world.Sessions.Count > before, "the agent connecting after an update");
            await UntilAsync(async () => await world.IsAllowedAsync(Host, second.Port), "the updated agent serving with its old configuration");
        }
        catch
        {
            Console.WriteLine(await driver.LogAsync());
            throw;
        }
        finally { await driver.RemoveAsync(); }
    }

    [Fact]
    public async Task The_setup_asks_what_it_needs_and_the_agent_connects()
    {
        if (Program is null) return;
        await using var world = new World(Host);
        using var target = Kit.TcpServer.Echo(Host);
        var driver = new ServiceDriver(Path.GetFullPath(Program));
        try
        {
            await driver.SetupAsync(world.Address, ("1. Which system", "not an address"), ("1. Which system", $"{Host}:{target.Port}"), ("2. Type the pairing code", "CODE-1234"), ("exactly the same?", "yes"));
            await UntilAsync(() => world.Sessions.Count == 1, "the agent connecting after the setup");
            await world.EchoAsync(Host, target.Port);
            await driver.SetupAsync(world.Address);     // again: an update, which asks nothing
            await UntilAsync(() => world.Sessions.Count >= 2, "the agent connecting after the second setup");
            await UntilAsync(async () => await world.IsAllowedAsync(Host, target.Port), "the agent serving after the second setup");
            Assert.Equal(1, world.Pairings);
        }
        catch
        {
            Console.WriteLine(await driver.LogAsync());
            throw;
        }
        finally { await driver.RemoveAsync(); }
    }

    private static Task UntilAsync(Func<bool> condition, string what, int seconds = 60) => UntilAsync(() => Task.FromResult(condition()), what, seconds);

    private static async Task UntilAsync(Func<Task<bool>> condition, string what, int seconds = 60)
    {
        var watch = Stopwatch.StartNew();
        while (!await condition())
        {
            if (watch.Elapsed.TotalSeconds > seconds) throw new TimeoutException($"Waited {seconds} seconds for {what}.");
            await Task.Delay(250);
        }
    }

    /// <summary>The platform: a relay that pairs one agent and accepts its sessions, and a worker that opens streams through the newest.</summary>
    private sealed class World : IAsyncDisposable, IAgentDirectory
    {
        private readonly Kit.Platform _platform = new();
        private readonly FakeRelayHost _host;
        private System.Security.Cryptography.X509Certificates.X509Certificate2? _identity;
        public string Address => _host.Address;
        public PairRequest? Paired;
        public int Pairings;
        public readonly ConcurrentQueue<MuxSession> Sessions = new();

        public World(string host) => _host = new FakeRelayHost(ServeAsync, PairAsync, host);

        private async Task PairAsync(HttpListenerContext context)
        {
            var request = (await JsonSerializer.DeserializeAsync(context.Request.InputStream, ProtocolJson.Default.PairRequest))!;
            Interlocked.Increment(ref Pairings);
            _identity = CertificateFactory.Load(request.IdentityCertificate);
            context.Response.ContentType = "application/json";
            await context.Response.OutputStream.WriteAsync(JsonSerializer.SerializeToUtf8Bytes(
                new PairResponse("c-1", "a-1", "Acme BV", [Convert.ToBase64String(_platform.Authority.RawData)]), ProtocolJson.Default.PairResponse));
            context.Response.Close();
            Paired = request;
        }

        private async Task ServeAsync(System.Net.WebSockets.WebSocket socket)
        {
            var transport = new WebSocketFrameTransport(socket);
            var accepted = await RelayHandshake.AcceptAsync(transport, "relay-1", this,
                (_, _) => ValueTask.FromResult(WelcomeDecision.Accept(new Welcome("s", 1, 1, 256 * 1024, Frame.MaxPayload, 25_000, new SessionLimits(64, 20, 0), [], null))));
            if (accepted is null) return;
            var session = new MuxSession(transport, MuxRole.Relay, new MuxOptions());
            session.Start();
            Sessions.Enqueue(session);
            await session.Completion;
        }

        public ValueTask<AgentRecord?> FindAsync(string connectorId, string agentId, CancellationToken cancellationToken) =>
            ValueTask.FromResult(_identity is null ? null : (AgentRecord?)AgentRecord.FromCertificate("c-1", "a-1", "org-1", _identity, false));

        public async Task EchoAsync(string host, int port)
        {
            var raw = await Sessions.Last().OpenAsync(host, port, TimeSpan.FromSeconds(5), Kit.Timeout());
            await using var stream = await TestWorker.ConnectAsync(raw, new SealClientOptions
            {
                WorkerCertificate = _platform.Worker, AgentIdentityPublicKey = _identity!.PublicKey.ExportSubjectPublicKeyInfo(), ConnectorId = "c-1", AgentId = "a-1",
            }, Kit.Timeout());
            var data = Kit.RandomBytes(100_000);
            var write = stream.WriteAsync(data, Kit.Timeout()).AsTask();
            Assert.Equal(data, await Kit.ReadExactlyAsync(stream, data.Length, Kit.Timeout()));
            await write;
        }

        public async Task RefusedAsync(string host, int port)
        {
            var refused = await Assert.ThrowsAsync<StreamRefusedException>(async () => await Sessions.Last().OpenAsync(host, port, TimeSpan.FromSeconds(5), Kit.Timeout()));
            Assert.Equal(RefusalReason.Denied, refused.Reason);
        }

        public async Task<bool> IsAllowedAsync(string host, int port)
        {
            try { await using var raw = await Sessions.Last().OpenAsync(host, port, TimeSpan.FromSeconds(5), Kit.Timeout()); return true; }
            catch (Exception e) when (e is StreamRefusedException or IOException or ObjectDisposedException or OperationCanceledException or InvalidOperationException) { return false; }
        }

        public async ValueTask DisposeAsync()
        {
            foreach (var session in Sessions) await session.DisposeAsync();
            await _host.DisposeAsync();
            _platform.Dispose();
        }
    }

    private interface IDriver
    {
        Task InstallAsync(string relay, string allow);
        Task PairAsync(string code);
        Task ConfirmAsync();
        Task AllowAsync(string relay, string allow);
        Task RestartAsync();
        Task UpdateAsync(string relay);
        Task<string> LogAsync();
        Task RemoveAsync();
    }

    private static async Task<string> RunAsync(string? input, string file, params string[] arguments)
    {
        var start = new ProcessStartInfo(file) { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        using var process = Process.Start(start)!;
        if (input is not null) await process.StandardInput.WriteLineAsync(input);
        process.StandardInput.Close();
        var error = process.StandardError.ReadToEndAsync();
        var output = await process.StandardOutput.ReadToEndAsync() + await error;
        await process.WaitForExitAsync();
        var said = $"> {Path.GetFileName(file)} {string.Join(' ', arguments)}\n{output}";
        Console.WriteLine(said);
        return process.ExitCode == 0 ? output : throw new InvalidOperationException($"Exit code {process.ExitCode}: {said}");
    }

    /// <summary>The commands of docs/details.md, typed by an administrator.</summary>
    private sealed class ServiceDriver(string program) : IDriver
    {
        private static bool Windows => OperatingSystem.IsWindows();
        private static Task<string> AdministratorAsync(string? input, string file, params string[] arguments) =>
            Windows || Environment.UserName == "root" ? RunAsync(input, file, arguments) : RunAsync(input, "sudo", ["-n", file, .. arguments]);

        /// <summary>A person at the keyboard: waits for each question before the answer is typed.</summary>
        public async Task SetupAsync(string relay, params (string Question, string Answer)[] answers)
        {
            string[] command = [program, "setup", "--relay", relay];
            if (!Windows && Environment.UserName != "root") command = ["sudo", "-n", .. command];
            using var process = Process.Start(new ProcessStartInfo(command[0], command[1..]) { RedirectStandardInput = true, RedirectStandardOutput = true, UseShellExecute = false })!;
            var said = new StringBuilder();
            try
            {
                var one = new char[1];
                foreach (var (question, answer) in answers)
                {
                    var from = said.Length;
                    while (!said.ToString(from, said.Length - from).Contains(question, StringComparison.Ordinal))
                    {
                        if (await process.StandardOutput.ReadAsync(one, Kit.Timeout(60)) == 0) throw new InvalidOperationException($"The setup ended before it asked \"{question}\".");
                        said.Append(one[0]);
                    }
                    await process.StandardInput.WriteLineAsync(answer);
                    await process.StandardInput.FlushAsync();
                }
                said.Append(await process.StandardOutput.ReadToEndAsync(Kit.Timeout(60)));
                await process.WaitForExitAsync(Kit.Timeout(60));
            }
            finally { Console.WriteLine($"> setup\n{said}"); }
            Assert.Equal(0, process.ExitCode);
        }

        public Task InstallAsync(string relay, string allow) => AdministratorAsync(null, program, "service", "install", "--relay", relay, "--allow", allow);
        public Task PairAsync(string code) => AdministratorAsync(null, program, "pair", code);

        public async Task ConfirmAsync()
        {
            // The key is private to the service: a person who is no administrator is turned away, and is told why.
            if (!Windows && Environment.UserName != "root")
            {
                var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => RunAsync(null, program, "status"));
                Assert.Contains("sudo", refused.Message);
            }
            await AdministratorAsync("yes", program, "confirm");
            Assert.Contains("Acme BV", await AdministratorAsync(null, program, "status"));
        }

        public async Task AllowAsync(string relay, string allow)
        {
            var file = Path.GetTempFileName();
            await File.WriteAllTextAsync(file, InstalledService.FirstConfig(relay, [allow]));
            if (Windows) File.WriteAllBytes(InstalledService.ConfigFile, await File.ReadAllBytesAsync(file));
            else await AdministratorAsync(null, "cp", file, InstalledService.ConfigFile);
            File.Delete(file);
        }

        public async Task RestartAsync()
        {
            if (Windows) await RunAsync(null, "powershell.exe", "-NoProfile", "-Command", "Restart-Service tt-connector -ErrorAction Stop; (Get-CimInstance Win32_Service -Filter \"Name='tt-connector'\") | Format-List State, StartMode, StartName");
            else if (OperatingSystem.IsMacOS()) await AdministratorAsync(null, "launchctl", "kickstart", "-k", "system/io.tethertrade.connector");
            else await AdministratorAsync(null, "systemctl", "restart", "tt-connector");
        }

        public async Task UpdateAsync(string relay)
        {
            await AdministratorAsync(null, program, "service", "install");     // over the one that runs
            await AdministratorAsync(null, program, "service", "uninstall");   // and removed without its pairing, and taken up again
            Assert.False(InstalledService.Exists());
            await AdministratorAsync(null, program, "service", "install");
        }

        public async Task<string> LogAsync()
        {
            try
            {
                if (Windows) return await File.ReadAllTextAsync(InstalledService.LogFile!);
                return OperatingSystem.IsMacOS()
                    ? await AdministratorAsync(null, "sh", "-c", "cat /var/db/tt-connector/agent.log; launchctl print system/io.tethertrade.connector")
                    : await AdministratorAsync(null, "journalctl", "-u", "tt-connector", "--no-pager", "-n", "100");
            }
            catch (Exception e) when (e is IOException or InvalidOperationException or UnauthorizedAccessException) { return $"(no log: {e.Message})"; }
        }

        public async Task RemoveAsync()
        {
            await AdministratorAsync(null, program, "service", "uninstall", "--purge");
            Assert.False(InstalledService.Exists());
            Assert.False(File.Exists(InstalledService.ProgramFile));
            Assert.False(Directory.Exists(InstalledService.StateFolder));
        }
    }

    /// <summary>A script with one word for each step.</summary>
    private sealed class ScriptDriver(string script) : IDriver
    {
        private string _code = "";
        private (string Relay, string Allow) _config;
        public Task InstallAsync(string relay, string allow) { _config = (relay, allow); return Task.CompletedTask; }   // together with the code: that is how a cluster or a container gets it
        public Task PairAsync(string code) { _code = code; return RunAsync(null, "bash", script, "install", _config.Relay, _config.Allow, _code); }
        public Task ConfirmAsync() => RunAsync(null, "bash", script, "confirm");
        public Task AllowAsync(string relay, string allow) => RunAsync(null, "bash", script, "allow", relay, allow);
        public Task RestartAsync() => RunAsync(null, "bash", script, "restart");
        public Task UpdateAsync(string relay) => RunAsync(null, "bash", script, "update");
        public Task<string> LogAsync() => RunAsync(null, "bash", script, "log");
        public Task RemoveAsync() => RunAsync(null, "bash", script, "remove");
    }
}

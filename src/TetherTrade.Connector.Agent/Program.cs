using System.Runtime.InteropServices;
using System.Net;
using TetherTrade.Connector.Agent;
using TetherTrade.Connector.Protocol;

return await Cli.RunAsync(args);

namespace TetherTrade.Connector.Agent
{
    /// <summary>
    /// <c>tt-connector run</c> (the default), <c>pair &lt;code&gt;</c>, <c>confirm</c>, <c>status</c>, <c>version</c>, and <c>service install</c> to keep it running (<see cref="InstalledService"/>). Everything it may reach is in <c>connector.json</c>
    /// (<c>TT_CONNECTOR_CONFIG</c> names another file); the environment fills in a relay address, a state folder and a pairing code.
    /// </summary>
    internal static class Cli
    {
        public static async Task<int> RunAsync(string[] args, CancellationToken stop = default)
        {
            var command = args.Length > 0 ? args[0].ToLowerInvariant() : Setup.OwnWindow ? "setup" : "run";   // a double click on Windows
            // When it goes wrong while the service manager runs it, there is nobody to read the console.
            if (OperatingSystem.IsWindows() && command == "service" && args.Length == 2 && args[1] == "run") AgentLog.FilePath = InstalledService.LogFile;
            // Not disposed on purpose: the exit handlers below run after this method has returned, and cancelling a disposed source throws.
            var shutdown = CancellationTokenSource.CreateLinkedTokenSource(stop);
            // Ctrl+C, and how Docker, Kubernetes, systemd and launchd ask a program to stop. .NET does nothing with the second by itself: in a container the agent would then be killed after a wait.
            using var interrupt = PosixSignalRegistration.Create(PosixSignal.SIGINT, OnSignal);
            using var terminate = PosixSignalRegistration.Create(PosixSignal.SIGTERM, OnSignal);
            void OnSignal(PosixSignalContext context) { context.Cancel = true; Stop(shutdown); }

            try
            {
                if (command is "pair" or "confirm" or "status" or "run") EnterTheService(args);
                return command switch
                {
                    "version" or "--version" => Print(Pairing.Version),
                    "pair" => await PairAsync(args.Length > 1 ? args[1] : Environment.GetEnvironmentVariable("TT_CONNECTOR_PAIRING_CODE"), shutdown.Token, args.Contains(Setup.Quiet)),
                    "confirm" => Confirm(args.Contains("--yes")),
                    "status" => Status(args.Contains(Setup.Quiet)),
                    "run" => await RunAgentAsync(shutdown.Token),
                    "service" => Service(args[1..]),
                    "setup" => args switch
                    {
                        [_] => Setup.Run(InstalledService.DefaultRelay),
                        [_, "--relay", var relay] => Setup.Run(relay),
                        _ => Print(Usage, 2),
                    },
                    _ => Print(Usage, 2),
                };
            }
            catch (Exception e) when (e is InvalidOperationException or FormatException or IOException or HttpRequestException or System.Text.Json.JsonException)
            {
                AgentLog.Error(e.Message);
                return 1;
            }
            catch (UnauthorizedAccessException e)
            {
                // A folder or file of the host that was mounted into the container and belongs to somebody else: the most common mistake with a volume.
                AgentLog.Error(!Environment.IsPrivilegedProcess && InstalledService.Exists()
                    ? $"{e.Message} {InstalledService.NeedsAdministrator}"
                    : $"{e.Message} The agent runs as user {Environment.UserName}{(OperatingSystem.IsWindows() ? "" : " (1654 in the image)")}: give it the right to write its state folder and to read connector.json.");
                return 1;
            }
            catch (Exception e) when (e is System.Security.Cryptography.CryptographicException or PlatformNotSupportedException)
            {
                AgentLog.Error($"A key or certificate could not be used: {e.Message}");   // a Linux without OpenSSL says so here
                return 1;
            }
        }

        private static void Stop(CancellationTokenSource source)
        {
            try { source.Cancel(); }
            catch (ObjectDisposedException)
            {
                // The run has already ended and disposed its source: there is nothing left to stop.
            }
        }

        private const string Usage = """
            Usage: tt-connector setup                                                               install, pair and confirm: it asks what it needs
                   tt-connector [run | pair <code> | confirm [--yes] | status | version]
                   tt-connector service install [--allow <address:port>]... [--relay <address>]     keep it running; again with a newer program: update
                   tt-connector service uninstall [--purge]                                         --purge also removes the pairing and the configuration
            """;

        /// <summary>With the service installed, a command is about the service: an administrator's becomes the service's own account, anybody else's is told so (its files look like they are not there).</summary>
        private static void EnterTheService(string[] args)
        {
            if (HomeAssistant.IsHere) { HomeAssistant.Enter(); return; }
            if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("TT_CONNECTOR_STATE")) || !InstalledService.Exists()) return;
            if (!OperatingSystem.IsWindows()) UnixService.BecomeTheService(args);
            _ = Directory.EnumerateFileSystemEntries(InstalledService.StateFolder).Any();   // throws when this person may not look
        }

        private static int Service(string[] args)
        {
            switch (args)
            {
                case ["run"] when OperatingSystem.IsWindows():
                    return WindowsService.Host.Run(RunAgentAsync);
                case ["uninstall"]: return InstalledService.Uninstall(purge: false);
                case ["uninstall", "--purge"]: return InstalledService.Uninstall(purge: true);
                case ["install", .. var options]:
                    var relay = InstalledService.DefaultRelay;
                    var allow = new List<string>();
                    for (var i = 0; i < options.Length; i += 2)
                    {
                        if (i + 1 == options.Length || options[i] is not ("--relay" or "--allow")) return Print(Usage, 2);
                        if (options[i] == "--relay") relay = options[i + 1];
                        else allow.AddRange(InstalledService.Targets(options[i + 1]));
                    }
                    return InstalledService.Install(relay, allow);
                default: return Print(Usage, 2);
            }
        }

        private static int Print(string text, int code = 0) { Console.Out.WriteLine(text); return code; }

        private static Task SayAsync(string text, CancellationToken cancellationToken) => Console.Out.WriteLineAsync(text.AsMemory(), cancellationToken);

        private static (AgentConfig Config, AgentState State, string? ConfigPath) Load()
        {
            var path = Environment.GetEnvironmentVariable("TT_CONNECTOR_CONFIG");
            var state = new AgentState(AgentState.DefaultDirectory());
            path ??= new[] { Path.Combine(state.Directory, "connector.json"), "/etc/tt-connector/connector.json" }.FirstOrDefault(HasContent);
            var config = path is not null && File.Exists(path) ? ConfigWatcher.Load(path) : ConfigWatcher.ApplyEnvironment(new AgentConfig());
            if (!string.IsNullOrWhiteSpace(config.State) && !string.Equals(config.State, state.Directory, StringComparison.Ordinal)) state = new AgentState(config.State);
            return (config, state, path);
        }

        /// <summary>Whether there is a file that says something. Mounting a file inside a Docker volume leaves an empty one of that name in the volume, which a later run without the mount finds: it is no configuration.</summary>
        internal static bool HasContent(string path) => new FileInfo(path) is { Exists: true, Length: > 0 };

        private static async Task<int> PairAsync(string? code, CancellationToken cancellationToken, bool quiet = false)
        {
            var (config, state, _) = Load();
            if (string.IsNullOrWhiteSpace(code)) return Print("Give the pairing code from the Portal: tt-connector pair <code>", 2);
            if (string.IsNullOrWhiteSpace(config.Relay)) return Print("Set the relay's address first (\"relay\" in connector.json or TT_CONNECTOR_RELAY).", 2);
            if (state.LoadPairing() is { } existing) return Print($"This agent is already paired with {existing.OrganizationName}. To start again: {(InstalledService.Exists() ? $"{InstalledService.Command("service uninstall --purge")}, and then \"service install\"" : $"remove {state.Directory}")}.", 1);

            var identity = state.LoadOrCreateIdentity(Dns.GetHostName());
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
            var record = await Pairing.PairAsync(http, config.Relay, code, identity, config.ConfirmOrganization, cancellationToken);
            state.SavePairing(record);
            if (quiet) return 0;
            await SayAsync($"Paired with \"{record.OrganizationName}\".", cancellationToken);
            await SayAsync($"Authority fingerprint: {record.AuthorityFingerprint}", cancellationToken);
            await SayAsync("Compare the organization's name and this fingerprint with the Portal's page for the connector: if they differ, someone else's code was used.", cancellationToken);
            await SayAsync(record.Confirmed
                ? "Confirmed by the configuration (confirmOrganization). The agent will connect."
                : $"The agent connects only after you confirm: {(InstalledService.Exists() ? InstalledService.Command("confirm") : "tt-connector confirm")}   (or set confirmOrganization in connector.json to the organization's name).", cancellationToken);
            if (config.Allow.Count == 0) await SayAsync("It can reach nothing yet: name its targets in the \"allow\" list of connector.json.", cancellationToken);
            return 0;
        }

        private static int Confirm(bool yes)
        {
            var (_, state, _) = Load();
            var pairing = state.LoadPairing();
            if (pairing is null) return Print("This agent is not paired.", 1);
            if (pairing.Confirmed) return Print($"Already confirmed: \"{pairing.OrganizationName}\".");
            if (!yes)
            {
                Console.Out.WriteLine();
                Console.Out.WriteLine("Compare this with the page of your connector in the Tethertrade Portal:");
                Console.Out.WriteLine($"   Organization:  {pairing.OrganizationName}");
                Console.Out.WriteLine($"   Fingerprint:   {pairing.AuthorityFingerprint}");
                Console.Out.WriteLine("Is it exactly the same? Type yes. If not, type no: somebody else's code was used.");
                if (!string.Equals(Console.In.ReadLine()?.Trim(), "yes", StringComparison.OrdinalIgnoreCase)) return Print("Not confirmed.", 1);
            }
            pairing.Confirmed = true;
            state.SavePairing(pairing);
            return Print(InstalledService.Exists()
                ? "Done. The Portal shows the connector as online within a few seconds."
                : "Confirmed. An agent that is running connects within a few seconds; otherwise start it with: tt-connector run");
        }

        private static int Status(bool quiet)
        {
            var (config, state, path) = Load();
            var pairing = state.LoadPairing();
            if (quiet) return pairing is null ? 3 : 0;   // for the setup
            Console.Out.WriteLine($"state folder: {state.Directory}");
            Console.Out.WriteLine($"configuration: {path ?? "(none: the environment only)"}");
            var confirmation = pairing is { Confirmed: true } ? "confirmed" : "waiting for confirm";
            Console.Out.WriteLine(pairing is null ? "pairing: not paired" : $"pairing: \"{pairing.OrganizationName}\", {confirmation}, authority {pairing.AuthorityFingerprint}");
            var replacement = config.RotateKeyAfterDays > 0 ? $"the agent replaces it by itself after {config.RotateKeyAfterDays} days" : "automatic replacement is off (rotateKeyAfterDays is 0)";
            Console.Out.WriteLine(state.HasIdentity
                ? $"identity key: made {state.IdentityMadeAt():yyyy-MM-dd}; {replacement}, and when a person asks for it in the Portal"
                : "identity key: not made yet");
            Console.Out.WriteLine($"allowed targets: {config.Allow.Count}{(config.Allow.Count == 0 ? " (the agent can reach nothing)" : "")}");
            foreach (var entry in config.Allow) Console.Out.WriteLine($"  {entry.Target}{(entry.Inject is null ? "" : "  [adds the " + entry.Inject.Header + " header from a local value]")}");
            return 0;
        }

        /// <summary>
        /// The pairing, once a person has said yes to it. Until then the agent waits and connects to nothing: <c>pair</c> and <c>confirm</c> are typed next to it (in another window, with <c>docker exec</c>, with
        /// <c>kubectl exec</c>), or the organization's name is put in the configuration. Null when the agent was stopped while it waited.
        /// </summary>
        private static async Task<PairingRecord?> ConfirmedPairingAsync(AgentState state, AgentConfig config, string? path, HomeAssistantPage? page, CancellationToken cancellationToken)
        {
            var said = "";
            while (true)
            {
                var pairing = state.LoadPairing();
                if (pairing is { Confirmed: false } && config.ConfirmOrganization is { } confirm && string.Equals(confirm.Trim(), pairing.OrganizationName.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    pairing.Confirmed = true;
                    state.SavePairing(pairing);
                }
                if (pairing is { Confirmed: true }) return pairing;

                Say((pairing, page) switch
                {
                    (null, null) => "This agent is not paired. It waits for the code from the Portal: tt-connector pair <code> (or start it with TT_CONNECTOR_PAIRING_CODE).",
                    (null, _) => page.Problem ?? HomeAssistantPage.NotPaired,
                    (_, null) => $"This agent is paired with \"{pairing.OrganizationName}\" (authority {pairing.AuthorityFingerprint}), but nobody has said yes yet. It waits for: tt-connector confirm",
                    _ => $"Paired with \"{pairing.OrganizationName}\", fingerprint {pairing.AuthorityFingerprint}. It connects after your yes: click Open Web UI.",
                });
                try { await Task.Delay(TimeSpan.FromSeconds(2), cancellationToken); }
                catch (OperationCanceledException) { return null; }
                if (path is null || !File.Exists(path)) continue;
                try { config = ConfigWatcher.Load(path); }
                catch (Exception e) when (e is System.Text.Json.JsonException or IOException or UnauthorizedAccessException) { Say($"The configuration was not read: {e.Message}"); }
            }

            void Say(string message)
            {
                if (message == said) return;
                AgentLog.Info(message);
                said = message;
            }
        }

        private static async Task<int> RunAgentAsync(CancellationToken cancellationToken)
        {
            var (config, state, path) = Load();
            if (string.IsNullOrWhiteSpace(config.Relay)) return Print("Set the relay's address first (\"relay\" in connector.json or TT_CONNECTOR_RELAY).", 2);

            await using var page = HomeAssistant.IsHere ? new HomeAssistantPage(state, [.. config.Allow.Select(a => a.Target)]) : null;
            if (state.LoadPairing() is null && Environment.GetEnvironmentVariable("TT_CONNECTOR_PAIRING_CODE") is { } code && !string.IsNullOrWhiteSpace(code))
            {
                try
                {
                    var paired = await PairAsync(code, cancellationToken, quiet: page is not null);
                    if (paired != 0) return paired;
                }
                // Home Assistant would show an app that has stopped, and not why: the page and the log say it.
                catch (Exception e) when (page is not null && e is InvalidOperationException or HttpRequestException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
                {
                    page!.Problem = e is InvalidOperationException
                        ? $"{e.Message} Fill in the new code on the Configuration tab, and restart the app."
                        : $"Tethertrade could not be reached ({e.Message}). Check the internet connection, and restart the app.";
                }
            }
            if (await ConfirmedPairingAsync(state, config, path, page, cancellationToken) is not { } pairing) return 0;

            var identity = state.LoadOrCreateIdentity(Dns.GetHostName());
            var resolver = new DnsResolver();
            var watcher = new ConfigWatcher(path, resolver, fallback: config);
            var auditPath = config.Audit.Path ?? (page is not null ? "-" : null) ?? Path.Combine(state.Directory, "audit.log");
            IAuditLog audit = auditPath == "-" ? new ConsoleAuditLog() : new FileAuditLog(auditPath, config.Audit.MaxBytes, config.Audit.Keep);
            var runtime = new AgentRuntime
            {
                Config = watcher,
                Identity = identity,
                Pairing = pairing,
                Leaf = new LeafProvider(identity, pairing.ConnectorId, pairing.AgentId),
                Authorities = new AuthorityStore(pairing.Authorities),
                Audit = audit,
                State = state,
                RotateKeyAfter = config.RotateKeyAfterDays > 0 ? TimeSpan.FromDays(config.RotateKeyAfterDays) : TimeSpan.Zero,
            };
            AgentLog.Info($"tt-connector {Pairing.Version}: \"{pairing.OrganizationName}\", {watcher.Snapshot().Allowlist.Entries.Count} allowed target(s), audit log {auditPath}.");
            if (watcher.Snapshot().Allowlist.Entries.Count == 0) AgentLog.Warn("The allowlist is empty: this agent can reach nothing until connector.json names targets.");

            var runner = new AgentRunner(runtime, AgentRunner.WebSocketConnector(pairing.Relay));
            await runner.RunAsync(cancellationToken);
            return 0;
        }
    }
}

using System.Net;
using TetherTrade.Connector.Agent;
using TetherTrade.Connector.Protocol;

return await Cli.RunAsync(args);

namespace TetherTrade.Connector.Agent
{
    /// <summary>
    /// <c>tt-connector run</c> (the default), <c>pair &lt;code&gt;</c>, <c>confirm</c>, <c>status</c>, <c>version</c>. Everything it may reach is in <c>connector.json</c>
    /// (<c>TT_CONNECTOR_CONFIG</c> names another file); the environment fills in a relay address, a state folder and a pairing code.
    /// </summary>
    internal static class Cli
    {
        public static async Task<int> RunAsync(string[] args)
        {
            var command = args.Length == 0 ? "run" : args[0].ToLowerInvariant();
            // Not disposed on purpose: the exit handlers below run after this method has returned, and cancelling a disposed source throws.
            var shutdown = new CancellationTokenSource();
            ConsoleCancelEventHandler onCancel = (_, e) => { e.Cancel = true; Stop(shutdown); };
            EventHandler onExit = (_, _) => Stop(shutdown);
            Console.CancelKeyPress += onCancel;
            AppDomain.CurrentDomain.ProcessExit += onExit;

            try
            {
                return command switch
                {
                    "version" or "--version" => Print(Pairing.Version),
                    "pair" => await PairAsync(args.Length > 1 ? args[1] : Environment.GetEnvironmentVariable("TT_CONNECTOR_PAIRING_CODE"), shutdown.Token),
                    "confirm" => Confirm(args.Contains("--yes")),
                    "status" => Status(),
                    "run" => await RunAgentAsync(shutdown.Token),
                    _ => Print("Usage: tt-connector [run | pair <code> | confirm [--yes] | status | version]", 2),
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
                AgentLog.Error($"{e.Message} The agent runs as user {Environment.UserName}{(OperatingSystem.IsWindows() ? "" : " (1654 in the image)")}: give it the right to write its state folder and to read connector.json.");
                return 1;
            }
            catch (Exception e) when (e is System.Security.Cryptography.CryptographicException or PlatformNotSupportedException)
            {
                AgentLog.Error($"A key or certificate could not be used: {e.Message}");   // a Linux without OpenSSL says so here
                return 1;
            }
            finally
            {
                Console.CancelKeyPress -= onCancel;
                AppDomain.CurrentDomain.ProcessExit -= onExit;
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

        private static async Task<int> PairAsync(string? code, CancellationToken cancellationToken)
        {
            var (config, state, _) = Load();
            if (string.IsNullOrWhiteSpace(code)) return Print("Give the pairing code from the Portal: tt-connector pair <code>", 2);
            if (string.IsNullOrWhiteSpace(config.Relay)) return Print("Set the relay's address first (\"relay\" in connector.json or TT_CONNECTOR_RELAY).", 2);
            if (state.LoadPairing() is { } existing) return Print($"This agent is already paired with {existing.OrganizationName}. Remove {state.Directory} to start again.", 1);

            var identity = state.LoadOrCreateIdentity(Dns.GetHostName());
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
            var record = await Pairing.PairAsync(http, config.Relay, code, identity, config.ConfirmOrganization, cancellationToken);
            state.SavePairing(record);
            await SayAsync($"Paired with \"{record.OrganizationName}\".", cancellationToken);
            await SayAsync($"Authority fingerprint: {record.AuthorityFingerprint}", cancellationToken);
            await SayAsync("Compare the organization's name and this fingerprint with the Portal's page for the connector: if they differ, someone else's code was used.", cancellationToken);
            await SayAsync(record.Confirmed
                ? "Confirmed by the configuration (confirmOrganization). The agent will connect."
                : "The agent connects only after you confirm: tt-connector confirm   (or set confirmOrganization in connector.json to the organization's name).", cancellationToken);
            await SayAsync("A freshly paired agent can reach nothing: name its targets in the \"allow\" list of connector.json.", cancellationToken);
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
                Console.Out.WriteLine($"Connect this agent to \"{pairing.OrganizationName}\" (authority {pairing.AuthorityFingerprint})? Type yes:");
                if (!string.Equals(Console.In.ReadLine()?.Trim(), "yes", StringComparison.OrdinalIgnoreCase)) return Print("Not confirmed.", 1);
            }
            pairing.Confirmed = true;
            state.SavePairing(pairing);
            return Print("Confirmed. Start the agent with: tt-connector run");
        }

        private static int Status()
        {
            var (config, state, path) = Load();
            var pairing = state.LoadPairing();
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

        private static async Task<int> RunAgentAsync(CancellationToken cancellationToken)
        {
            var (config, state, path) = Load();
            if (string.IsNullOrWhiteSpace(config.Relay)) return Print("Set the relay's address first (\"relay\" in connector.json or TT_CONNECTOR_RELAY).", 2);

            var pairing = state.LoadPairing();
            if (pairing is null)
            {
                var code = Environment.GetEnvironmentVariable("TT_CONNECTOR_PAIRING_CODE");
                if (string.IsNullOrWhiteSpace(code)) return Print("This agent is not paired. Give it the code from the Portal: tt-connector pair <code> (or set TT_CONNECTOR_PAIRING_CODE).", 1);
                var paired = await PairAsync(code, cancellationToken);
                if (paired != 0) return paired;
                pairing = state.LoadPairing()!;
            }
            if (!pairing.Confirmed && config.ConfirmOrganization is { } confirm && string.Equals(confirm.Trim(), pairing.OrganizationName.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                pairing.Confirmed = true;
                state.SavePairing(pairing);
            }
            if (!pairing.Confirmed) return Print($"This agent is paired with \"{pairing.OrganizationName}\" but nobody has said yes yet: run tt-connector confirm.", 1);

            var identity = state.LoadOrCreateIdentity(Dns.GetHostName());
            var resolver = new DnsResolver();
            var watcher = new ConfigWatcher(path, resolver, fallback: config);
            var auditPath = config.Audit.Path ?? Path.Combine(state.Directory, "audit.log");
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

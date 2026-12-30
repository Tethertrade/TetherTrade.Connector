using System.Text;

namespace TetherTrade.Connector.Agent;

/// <summary>
/// The agent as a service of the machine: <c>tt-connector service install</c> and <c>service uninstall</c>, the same two commands on every system. The service starts with the machine, runs under an account of its own
/// that may do nothing else, and starts again when it fails. This class knows where everything is; systemd, launchd and Windows each have their own half (<see cref="UnixService"/>, <see cref="WindowsService"/>).
/// </summary>
internal static class InstalledService
{
    public const string Name = "tt-connector";
    public const string DefaultRelay = "https://connect.tethertrade.io";
    /// <summary>The folder on Windows, once under Program Files (the program) and once under ProgramData (its files).</summary>
    private const string WindowsFolder = "Tethertrade Connector";

    /// <summary>Every place below can be written by an administrator only: the program runs before anyone signs in, so nobody else may put another in its place.</summary>
    public static string ProgramFile =>
        OperatingSystem.IsWindows() ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), WindowsFolder, "tt-connector.exe")
        : OperatingSystem.IsMacOS() ? "/opt/tt-connector/tt-connector"      // not /usr/local/bin: Homebrew gives that folder to the person who installed it
        : "/usr/local/bin/tt-connector";

    public static string StateFolder =>
        OperatingSystem.IsWindows() ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), WindowsFolder)
        : OperatingSystem.IsMacOS() ? "/var/db/tt-connector"
        : "/var/lib/tt-connector";

    public static string ConfigFile => OperatingSystem.IsWindows() ? Path.Combine(StateFolder, "connector.json") : "/etc/tt-connector/connector.json";

    /// <summary>The file with the agent's own messages, where the system has no log that takes what a service prints (on Linux it is the journal).</summary>
    public static string? LogFile => OperatingSystem.IsLinux() ? null : Path.Combine(StateFolder, "agent.log");

    /// <summary>Whether the service is installed here: <c>pair</c>, <c>confirm</c> and <c>status</c> are then about the service, whoever types them.</summary>
    public static bool Exists() => OperatingSystem.IsWindows() ? WindowsService.Exists() : UnixService.Exists();

    /// <summary>How a person types a command about the service, from the folder the program was unpacked in.</summary>
    public static string Command(string arguments) => OperatingSystem.IsWindows() ? $@".\tt-connector.exe {arguments}" : $"sudo ./tt-connector {arguments}";

    public static string NeedsAdministrator => OperatingSystem.IsWindows()
        ? "This needs an administrator: open PowerShell with \"Run as administrator\" and type it there."
        : "This needs an administrator: put sudo in front of the command.";

    public static List<string> Targets(string text) => [.. text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)];

    /// <exception cref="FormatException">One of them is not a target.</exception>
    public static void Check(IReadOnlyList<string> targets) => Allowlist.Create([.. targets.Select(t => new AllowEntryConfig { Target = t })], new DnsResolver());

    public static bool HasConfiguration => new FileInfo(ConfigFile) is { Exists: true, Length: > 0 };

    public static int Install(string relay, IReadOnlyList<string> allow, bool brief = false)
    {
        Check(allow);   // before anything is touched: a typo in a target must not leave half a service
        var update = Exists();
        var wroteConfig = OperatingSystem.IsWindows() ? WindowsService.Install(relay, allow) : UnixService.Install(relay, allow);

        Console.Out.WriteLine($"{(update ? "Updated" : "Installed")}: the service \"{Name}\" runs version {Pairing.Version} and starts with this machine.");
        if (brief) return 0;
        Console.Out.WriteLine($"  program:        {ProgramFile}");
        Console.Out.WriteLine($"  configuration:  {ConfigFile}{(wroteConfig ? "" : "  (kept as it was)")}");
        Console.Out.WriteLine($"  state, audit:   {StateFolder}");
        Console.Out.WriteLine($"  messages:       {LogFile ?? "journalctl -u tt-connector"}");
        if (!wroteConfig && allow.Count > 0) Console.Out.WriteLine($"The configuration was already there, so --allow changed nothing: put the target in {ConfigFile} yourself.");
        if (!update) Console.Out.WriteLine($"Next: {Command("pair <code>")}   and then   {Command("confirm")}");
        return 0;
    }

    public static int Uninstall(bool purge)
    {
        if (!Exists() && !purge) { Console.Out.WriteLine("The service is not installed."); return 1; }
        if (OperatingSystem.IsWindows()) WindowsService.Uninstall(purge); else UnixService.Uninstall(purge);
        Console.Out.WriteLine(purge
            ? "Removed: the service, the program, the configuration, the identity key and the audit log. Remove the agent in the Portal as well."
            : $"Removed: the service and the program. The pairing, the audit log and the configuration are still there ({StateFolder}, {ConfigFile}): \"service install\" takes them up again, \"service uninstall --purge\" removes them.");
        return 0;
    }

    /// <summary>The first configuration. Only what was asked for: without a target the agent reaches nothing.</summary>
    public static string FirstConfig(string relay, IEnumerable<string> allow)
    {
        var text = new StringBuilder("{\n  \"relay\": ").Append(Quote(relay)).Append(",\n  \"allow\": [");
        text.AppendJoin(", ", allow.Select(Quote));
        return text.Append("]\n}\n").ToString();

        static string Quote(string value) => "\"" + System.Text.Json.JsonEncodedText.Encode(value, System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping) + "\"";
    }

    /// <summary>
    /// Puts this program in its place, in one move, so that a service that is running keeps its old file until it is started again. The bytes are copied and nothing else: macOS marks a download, and a copy with that mark
    /// would not start as a service.
    /// </summary>
    public static void CopyProgram()
    {
        var source = Environment.ProcessPath ?? throw new InvalidOperationException("The program does not know where it is.");
        if (string.Equals(Path.GetFullPath(source), ProgramFile, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)) return;
        Directory.CreateDirectory(Path.GetDirectoryName(ProgramFile)!);
        var temp = ProgramFile + ".new";
        using (var from = File.OpenRead(source))
        using (var to = File.Create(temp)) from.CopyTo(to);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(temp, (UnixFileMode)0b111_101_101);
        // A program that has just stopped can hold its file for a moment on Windows.
        for (var attempt = 0; ; attempt++)
        {
            try { File.Move(temp, ProgramFile, overwrite: true); return; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException && attempt < 20) { Thread.Sleep(500); }
        }
    }

    /// <summary>Runs a tool of the system; what it said is the message when it fails.</summary>
    public static (int Code, string Output) Run(string tool, params string[] arguments)
    {
        var start = new System.Diagnostics.ProcessStartInfo(tool) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        try
        {
            using var process = System.Diagnostics.Process.Start(start)!;
            var error = process.StandardError.ReadToEndAsync();
            var output = process.StandardOutput.ReadToEnd();
            process.WaitForExit();
            return (process.ExitCode, (output + error.GetAwaiter().GetResult()).Trim());
        }
        catch (System.ComponentModel.Win32Exception e) { return (-1, e.Message); }
    }

    public static string Must(string tool, params string[] arguments)
    {
        var (code, output) = Run(tool, arguments);
        return code == 0 ? output : throw new InvalidOperationException($"\"{tool} {string.Join(' ', arguments)}\" failed ({code}): {output}");
    }
}

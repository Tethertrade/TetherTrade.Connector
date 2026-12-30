using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace TetherTrade.Connector.Agent;

/// <summary>
/// <c>tt-connector setup</c>: installs the service, pairs it and confirms it by asking three things. It does nothing the separate commands do not do. Typed again it carries on where it stopped, and with a newer program
/// it is the update. On Windows a double click on the program does the same.
/// </summary>
internal static partial class Setup
{
    /// <summary>What <c>pair</c> gets from here, so that it says only what somebody in the middle of the questions needs.</summary>
    public const string Quiet = "--quiet";

    public static int Run(string relay)
    {
        if (OperatingSystem.IsWindows() && !Environment.IsPrivilegedProcess && OwnWindow) return AsAdministrator(relay);
        var code = Ask(relay);
        if (OperatingSystem.IsWindows() && OwnWindow)
        {
            Console.Out.WriteLine();
            Console.Out.WriteLine("Press Enter to close this window.");
            Console.In.ReadLine();
        }
        return code;
    }

    /// <summary>Whether this window is there for this program alone and closes with it: somebody double-clicked.</summary>
    public static bool OwnWindow => OperatingSystem.IsWindows() && ProcessesInThisWindow() == 1;

    private static int Ask(string relay)
    {
        try
        {
            if (!Environment.IsPrivilegedProcess) throw new InvalidOperationException(InstalledService.NeedsAdministrator);
            Console.Out.WriteLine("Tethertrade Connector");
            Console.Out.WriteLine();

            var allow = InstalledService.HasConfiguration ? [] : AskWhatItMayReach();
            InstalledService.Install(relay, allow, brief: true);
            if (Command("status", Quiet) != 0) Pair();
            return Command("confirm");
        }
        catch (EndOfStreamException) { return 1; }   // nobody is there to answer
        catch (Exception e) when (e is InvalidOperationException or FormatException or IOException or UnauthorizedAccessException)
        {
            AgentLog.Error(e.Message);
            return 1;
        }
    }

    private static List<string> AskWhatItMayReach()
    {
        while (true)
        {
            Console.Out.WriteLine("1. Which system may Tethertrade reach? Type its address and port, for example 192.168.1.20:8123");
            Console.Out.WriteLine("   (More than one: put a comma between them.)");
            var targets = InstalledService.Targets(Answer());
            try
            {
                if (targets.Count > 0) { InstalledService.Check(targets); return targets; }
            }
            catch (FormatException e) { Console.Out.WriteLine($"   {e.Message}"); }
        }
    }

    private static void Pair()
    {
        for (var attempt = 0; attempt < 5; attempt++)
        {
            Console.Out.WriteLine();
            Console.Out.WriteLine("2. Type the pairing code. You get it in the Tethertrade Portal, on the page of your connector: Add an agent.");
            if (Answer() is { Length: > 0 } code && Command("pair", code, Quiet) == 0) return;
        }
        throw new InvalidOperationException("The connector is installed but not paired. Start the setup again when you have a new code.");
    }

    private static string Answer()
    {
        Console.Out.Write("   > ");
        return (Console.In.ReadLine() ?? throw new EndOfStreamException()).Trim();
    }

    /// <summary>One of the other commands, by the installed program and in this window: on Linux and macOS it runs as the service's own account.</summary>
    private static int Command(params string[] arguments)
    {
        using var process = Process.Start(new ProcessStartInfo(InstalledService.ProgramFile, arguments) { UseShellExecute = false })!;
        process.WaitForExit();
        return process.ExitCode;
    }

    /// <summary>Asks Windows for an administrator's rights, in the window that Windows shows for that, and goes on in a new window.</summary>
    [SupportedOSPlatform("windows")]
    private static int AsAdministrator(string relay)
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo(Environment.ProcessPath!, ["setup", "--relay", relay]) { UseShellExecute = true, Verb = "runas" });
            return 0;
        }
        catch (System.ComponentModel.Win32Exception)   // "No" in that window
        {
            Console.Out.WriteLine("The connector needs an administrator to install it. Press Enter to close this window.");
            Console.In.ReadLine();
            return 1;
        }
    }

    [SupportedOSPlatform("windows")]
    private static uint ProcessesInThisWindow()
    {
        var ids = new uint[2];
        return GetConsoleProcessList(ids, (uint)ids.Length);
    }

    [LibraryImport("kernel32")]
    private static partial uint GetConsoleProcessList([Out] uint[] ids, uint count);
}

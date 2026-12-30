using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using static TetherTrade.Connector.Agent.InstalledService;

namespace TetherTrade.Connector.Agent;

/// <summary>The service on Windows: a real one, which the program itself speaks for (<see cref="Host"/>), under the virtual account Windows makes for a service of this name. That account has no password and is no administrator.</summary>
[SupportedOSPlatform("windows")]
internal static unsafe partial class WindowsService
{
    private const string Account = @"NT SERVICE\" + Name;
    private const uint Stopped = 1, StopPending = 3, Running = 4;

    public static bool Exists() => State() is not null;

    public static bool Install(string relay, IReadOnlyList<string> allow)
    {
        if (!Environment.IsPrivilegedProcess) throw new InvalidOperationException(NeedsAdministrator);
        RefuseAFolderOfSomebodyElse();
        Stop();
        CopyProgram();
        var command = $"\"{ProgramFile}\" service run";
        if (Exists()) Must("sc.exe", "config", Name, "binPath=", command, "start=", "auto", "obj=", Account);
        else Must("sc.exe", "create", Name, "binPath=", command, "start=", "auto", "obj=", Account, "DisplayName=", "TetherTrade Connector");
        Must("sc.exe", "description", Name, "Lets TetherTrade reach the systems you allow in this network, and nothing else. Dials out; no port is open.");
        Must("sc.exe", "failure", Name, "reset=", "86400", "actions=", "restart/10000/restart/10000/restart/60000");
        Must("sc.exe", "failureflag", Name, "1");   // also when the program ends by itself with an error

        // ProgramData can be read by everybody. This folder holds the identity key: the system, administrators and the service only.
        Directory.CreateDirectory(StateFolder);
        Must("icacls.exe", StateFolder, "/inheritance:r", "/grant:r", "*S-1-5-18:(OI)(CI)F", "*S-1-5-32-544:(OI)(CI)F", Account + ":(OI)(CI)M");
        var wrote = !(new FileInfo(ConfigFile) is { Exists: true, Length: > 0 });
        if (wrote) File.WriteAllText(ConfigFile, FirstConfig(relay, allow));

        Must("sc.exe", "start", Name);
        WaitFor(Running, "start");
        return wrote;
    }

    public static void Uninstall(bool purge)
    {
        if (!Environment.IsPrivilegedProcess) throw new InvalidOperationException(NeedsAdministrator);
        var folder = Path.GetDirectoryName(ProgramFile)!;
        if (Environment.ProcessPath?.StartsWith(folder, StringComparison.OrdinalIgnoreCase) == true)
            throw new InvalidOperationException("Windows cannot remove a program that is running: use the tt-connector.exe you unpacked, or copy this one to another folder and run it there.");
        if (Exists())
        {
            Stop();
            Must("sc.exe", "delete", Name);
        }
        for (var attempt = 0; Directory.Exists(folder); attempt++)
        {
            try { Directory.Delete(folder, recursive: true); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException && attempt < 20) { Thread.Sleep(500); }   // the program that has just stopped
        }
        if (purge && Directory.Exists(StateFolder)) Directory.Delete(StateFolder, recursive: true);
    }

    /// <summary>Anybody may make a folder in ProgramData. One that was there before the service and belongs to an ordinary user stays theirs to change, so it is not used.</summary>
    private static void RefuseAFolderOfSomebodyElse()
    {
        if (!Directory.Exists(StateFolder)) return;
        var owner = new DirectoryInfo(StateFolder).GetAccessControl(AccessControlSections.Owner).GetOwner(typeof(SecurityIdentifier)) as SecurityIdentifier;
        using var me = WindowsIdentity.GetCurrent();
        if (owner is null || !(owner.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid) || owner.IsWellKnown(WellKnownSidType.LocalSystemSid) || owner == me.User))
            throw new InvalidOperationException($"{StateFolder} was made by somebody who is not an administrator. Look at what is in it, remove it, and try again.");
    }

    private static void Stop()
    {
        if (State() is null or Stopped) return;
        Run("sc.exe", "stop", Name);
        WaitFor(Stopped, "stop");
    }

    private static void WaitFor(uint wanted, string what)
    {
        for (var attempt = 0; attempt < 120; attempt++)
        {
            var state = State();
            if (state == wanted) return;
            if (wanted == Running && state == Stopped && attempt > 4) break;
            Thread.Sleep(250);
        }
        throw new InvalidOperationException($"The service did not {what}. Its messages are in {LogFile}.");
    }

    private static uint? State()
    {
        var manager = OpenSCManagerW(null, null, 1 /* connect */);
        if (manager == 0) return null;
        var service = OpenServiceW(manager, Name, 4 /* query status */);
        try { return service != 0 && QueryServiceStatus(service, out var status) ? status.State : null; }
        finally { if (service != 0) CloseServiceHandle(service); CloseServiceHandle(manager); }
    }

    /// <summary>What Windows starts (<c>service run</c>): hands the program over to the service manager, which calls back to run it and to stop it.</summary>
    internal static class Host
    {
        private static Func<CancellationToken, Task<int>> s_run = null!;
        private static readonly CancellationTokenSource s_stop = new();
        private static nint s_handle;

        public static int Run(Func<CancellationToken, Task<int>> run)
        {
            s_run = run;
            fixed (char* name = Name)
            {
                var table = stackalloc ServiceEntry[2];
                table[0] = new ServiceEntry { Name = name, Main = &ServiceMain };
                table[1] = default;
                if (StartServiceCtrlDispatcherW(table)) return 0;
            }
            throw new InvalidOperationException("\"service run\" is what Windows itself starts. By hand it is: tt-connector run");
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static void ServiceMain(uint count, nint arguments)
        {
            s_handle = RegisterServiceCtrlHandlerExW(Name, &Control, 0);
            if (s_handle == 0) return;
            Report(Running);
            int code;
            try { code = s_run(s_stop.Token).GetAwaiter().GetResult(); }
            catch (Exception e) { AgentLog.Error($"The agent stopped: {e}"); code = 1; }   // nothing may leave this method: Windows called it
            Report(Stopped, code);
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static uint Control(uint control, uint type, nint data, nint context)
        {
            if (control is not (1 /* stop */ or 5 /* shutdown */)) return control == 4 /* interrogate */ ? 0u : 120u;
            Report(StopPending);
            _ = Task.Run(s_stop.Cancel);
            return 0;
        }

        private static void Report(uint state, int code = 0)
        {
            var status = new ServiceStatus
            {
                Type = 0x10, State = state, Accepts = state == Running ? 1u | 4u : 0u, WaitHint = state == StopPending ? 15_000u : 0u,
                // An error of the program's own, so that Windows starts it again (failureflag); 0 is an end on purpose.
                ExitCode = code == 0 ? 0u : 1066u, SpecificExitCode = (uint)code,
            };
            SetServiceStatus(s_handle, ref status);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ServiceStatus { public uint Type, State, Accepts, ExitCode, SpecificExitCode, CheckPoint, WaitHint; }

    [StructLayout(LayoutKind.Sequential)]
    private struct ServiceEntry { public char* Name; public delegate* unmanaged[Stdcall]<uint, nint, void> Main; }

    [LibraryImport("advapi32", StringMarshalling = StringMarshalling.Utf16)] private static partial nint OpenSCManagerW(string? machine, string? database, uint access);
    [LibraryImport("advapi32", StringMarshalling = StringMarshalling.Utf16)] private static partial nint OpenServiceW(nint manager, string name, uint access);
    [LibraryImport("advapi32")][return: MarshalAs(UnmanagedType.Bool)] private static partial bool QueryServiceStatus(nint service, out ServiceStatus status);
    [LibraryImport("advapi32")][return: MarshalAs(UnmanagedType.Bool)] private static partial bool CloseServiceHandle(nint handle);
    [LibraryImport("advapi32")][return: MarshalAs(UnmanagedType.Bool)] private static partial bool StartServiceCtrlDispatcherW(ServiceEntry* table);
    [LibraryImport("advapi32", StringMarshalling = StringMarshalling.Utf16)] private static partial nint RegisterServiceCtrlHandlerExW(string name, delegate* unmanaged[Stdcall]<uint, uint, nint, nint, uint> handler, nint context);
    [LibraryImport("advapi32")][return: MarshalAs(UnmanagedType.Bool)] private static partial bool SetServiceStatus(nint handle, ref ServiceStatus status);
}

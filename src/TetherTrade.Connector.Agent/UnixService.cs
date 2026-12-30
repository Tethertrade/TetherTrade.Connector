using System.Globalization;
using System.Runtime.InteropServices;
using static TetherTrade.Connector.Agent.InstalledService;

namespace TetherTrade.Connector.Agent;

/// <summary>The service on Linux (systemd) and macOS (a launchd daemon, not a login agent: it runs when nobody is signed in, and macOS lets a daemon reach the local network without asking a person).</summary>
[System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
internal static partial class UnixService
{
    private const string Unit = "/etc/systemd/system/tt-connector.service";
    private const string Label = "io.tethertrade.connector";
    private const string Plist = $"/Library/LaunchDaemons/{Label}.plist";
    private static string Account => OperatingSystem.IsMacOS() ? "_ttconnector" : "tt-connector";
    private static string Definition => OperatingSystem.IsMacOS() ? Plist : Unit;

    public static bool Exists() => File.Exists(Definition);
    public static bool IsRoot => geteuid() == 0;

    public static bool Install(string relay, IReadOnlyList<string> allow)
    {
        if (!IsRoot) throw new InvalidOperationException(NeedsAdministrator);
        if (OperatingSystem.IsLinux() && !Directory.Exists("/run/systemd/system"))
            throw new InvalidOperationException("This Linux does not use systemd, so there is no service to make. Use the container, or let your own service manager run \"tt-connector run\".");

        var (user, group) = FindAccount() ?? CreateAccount();
        CopyProgram();

        Folder(StateFolder, 0b111_000_000, user, group);
        var configFolder = Path.GetDirectoryName(ConfigFile)!;
        Folder(configFolder, 0b111_101_000, 0, group);
        var wrote = !HasContent(ConfigFile);
        if (wrote) Write(ConfigFile, FirstConfig(relay, allow), 0b110_100_000, group);   // the service may read it and not change it; other people of this machine may do neither
        Write(Definition, OperatingSystem.IsMacOS() ? PlistText() : UnitText(), 0b110_100_100, 0);

        if (OperatingSystem.IsMacOS()) StartOnMac();
        else
        {
            Must("systemctl", "daemon-reload");
            Must("systemctl", "enable", Name);
            Must("systemctl", "restart", Name);
        }
        return wrote;
    }

    public static void Uninstall(bool purge)
    {
        if (!IsRoot) throw new InvalidOperationException(NeedsAdministrator);
        if (OperatingSystem.IsMacOS()) StopOnMac();
        else if (Exists()) Must("systemctl", "disable", "--now", Name);
        File.Delete(Definition);
        if (OperatingSystem.IsLinux()) Run("systemctl", "daemon-reload");
        File.Delete(ProgramFile);
        if (OperatingSystem.IsMacOS()) Directory.Delete(Path.GetDirectoryName(ProgramFile)!, recursive: true);
        if (!purge) return;
        if (Directory.Exists(StateFolder)) Directory.Delete(StateFolder, recursive: true);
        if (Directory.Exists("/etc/tt-connector")) Directory.Delete("/etc/tt-connector", recursive: true);
        if (FindAccount() is null) return;
        if (OperatingSystem.IsMacOS()) { Must("dscl", ".", "-delete", $"/Users/{Account}"); Run("dscl", ".", "-delete", $"/Groups/{Account}"); }
        else Must("userdel", Account);
    }

    /// <summary>
    /// An administrator who types <c>pair</c>, <c>confirm</c>, <c>status</c> or <c>run</c> becomes the service's own account first: what the command writes is then the service's to read, and the command can do no more than the service.
    /// The installed program does it, not the copy it was typed with: that one is often in somebody's home folder, which the account may not open, and macOS reads the program's own file when it makes a key.
    /// </summary>
    public static void BecomeTheService(string[] args)
    {
        if (!IsRoot) return;
        _ = chdir("/");   // the same goes for the folder the person is in
        if (Environment.ProcessPath != ProgramFile && File.Exists(ProgramFile))
        {
            _ = execv(ProgramFile, [ProgramFile, .. args, null]);   // comes back only when it fails
            throw new InvalidOperationException($"{ProgramFile} could not be started (error {Marshal.GetLastPInvokeError()}).");
        }
        var (user, group) = FindAccount() ?? throw new InvalidOperationException($"The account {Account} is missing: run \"service install\" again.");
        Become(user, group, StateFolder);
    }

    /// <summary>Root becomes this user, for good.</summary>
    public static void Become(uint user, uint group, string home)
    {
        if (setgroups(1, [group]) != 0 || setgid(group) != 0 || setuid(user) != 0) throw new InvalidOperationException($"The program could not become user {user} (error {Marshal.GetLastPInvokeError()}).");
        // Not the folders of the person who typed the command. .NET keeps a copy of the environment, and the system's own libraries read the original.
        foreach (var name in OperatingSystem.IsMacOS() ? new[] { "HOME", "TMPDIR" } : ["HOME"])
        {
            Environment.SetEnvironmentVariable(name, home);
            _ = setenv(name, home, 1);
        }
    }

    /// <summary>A folder that only this user may open, with every file that is already in it (Home Assistant puts a backup back with other rights).</summary>
    public static void Give(string folder, uint user)
    {
        Folder(folder, 0b111_000_000, user, user);
        foreach (var file in new DirectoryInfo(folder).EnumerateFiles().Where(f => f.LinkTarget is null))
        {
            Own(file.FullName, user, user);
            file.UnixFileMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }
    }

    internal static string UnitText() => $"""
        # Written by "tt-connector service install". To change something, use: systemctl edit {Name}
        [Unit]
        Description=Tethertrade Connector
        Documentation=https://github.com/Tethertrade/TetherTrade.Connector
        Wants=network-online.target
        After=network-online.target
        StartLimitIntervalSec=0

        [Service]
        User={Account}
        Group={Account}
        Environment=TT_CONNECTOR_STATE={StateFolder}
        Environment=TT_CONNECTOR_CONFIG={ConfigFile}
        ExecStart={ProgramFile} run
        # An agent that was revoked ends by itself and stays away; anything else starts again.
        Restart=on-failure
        RestartSec=10
        StateDirectory={Name}
        StateDirectoryMode=0700
        UMask=0077
        # It needs the network, its configuration and its own folder, and nothing else of this machine.
        NoNewPrivileges=yes
        CapabilityBoundingSet=
        ProtectSystem=strict
        ProtectHome=yes
        PrivateTmp=yes
        PrivateDevices=yes
        ProtectClock=yes
        ProtectControlGroups=yes
        ProtectKernelLogs=yes
        ProtectKernelModules=yes
        ProtectKernelTunables=yes
        RestrictAddressFamilies=AF_INET AF_INET6 AF_UNIX AF_NETLINK
        RestrictNamespaces=yes
        RestrictSUIDSGID=yes
        LockPersonality=yes
        SystemCallArchitectures=native
        SystemCallFilter=@system-service

        [Install]
        WantedBy=multi-user.target

        """.ReplaceLineEndings("\n");

    internal static string PlistText() => $"""
        <?xml version="1.0" encoding="UTF-8"?>
        <!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
        <plist version="1.0">
        <dict>
          <key>Label</key><string>{Label}</string>
          <key>ProgramArguments</key><array><string>{ProgramFile}</string><string>run</string></array>
          <key>UserName</key><string>{Account}</string>
          <key>GroupName</key><string>{Account}</string>
          <key>EnvironmentVariables</key>
          <dict>
            <key>HOME</key><string>{StateFolder}</string>
            <key>TMPDIR</key><string>{StateFolder}</string>
            <key>TT_CONNECTOR_STATE</key><string>{StateFolder}</string>
            <key>TT_CONNECTOR_CONFIG</key><string>{ConfigFile}</string>
            <key>TT_CONNECTOR_LOG</key><string>{LogFile}</string>
          </dict>
          <key>Umask</key><integer>63</integer>
          <key>RunAtLoad</key><true/>
          <key>KeepAlive</key><dict><key>SuccessfulExit</key><false/></dict>
          <key>ThrottleInterval</key><integer>10</integer>
        </dict>
        </plist>

        """.ReplaceLineEndings("\n");

    private static void StartOnMac()
    {
        StopOnMac();
        Must("launchctl", "enable", $"system/{Label}");
        // launchd can still be busy with the one that was just stopped, and then answers "Input/output error".
        for (var attempt = 0; ; attempt++)
        {
            var (code, output) = Run("launchctl", "bootstrap", "system", Plist);
            if (code == 0) return;
            if (attempt == 10) throw new InvalidOperationException($"launchd did not take the service ({code}): {output}");
            Thread.Sleep(1000);
        }
    }

    private static void StopOnMac()
    {
        if (Run("launchctl", "print", $"system/{Label}").Code != 0) return;
        Run("launchctl", "bootout", $"system/{Label}");
        for (var attempt = 0; attempt < 30 && Run("launchctl", "print", $"system/{Label}").Code == 0; attempt++) Thread.Sleep(500);
    }

    private static (uint User, uint Group) CreateAccount()
    {
        if (OperatingSystem.IsLinux())
        {
            Must("useradd", "--system", "--user-group", "--home-dir", StateFolder, "--no-create-home", "--shell", "/usr/sbin/nologin", "--comment", "Tethertrade Connector", Account);
            return FindAccount() ?? throw new InvalidOperationException($"The account {Account} was made and cannot be found.");
        }

        // macOS has no useradd: an account is a record of the directory service. Ids under 500 are the system's; one that neither a user nor a group has yet.
        var taken = (Must("dscl", ".", "-list", "/Users", "UniqueID") + "\n" + Must("dscl", ".", "-list", "/Groups", "PrimaryGroupID"))
            .Split('\n').Select(line => line.Split(' ', StringSplitOptions.RemoveEmptyEntries)).Where(p => p.Length > 1).Select(p => p[^1]).ToHashSet();
        var id = Enumerable.Range(0, 200).Select(i => (uint)(499 - i)).First(i => !taken.Contains(i.ToString(CultureInfo.InvariantCulture)));
        var number = id.ToString(CultureInfo.InvariantCulture);
        Must("dscl", ".", "-create", $"/Groups/{Account}", "PrimaryGroupID", number);
        Must("dscl", ".", "-create", $"/Users/{Account}", "UniqueID", number);
        Must("dscl", ".", "-create", $"/Users/{Account}", "PrimaryGroupID", number);
        Must("dscl", ".", "-create", $"/Users/{Account}", "UserShell", "/usr/bin/false");
        Must("dscl", ".", "-create", $"/Users/{Account}", "NFSHomeDirectory", StateFolder);
        Must("dscl", ".", "-create", $"/Users/{Account}", "RealName", "Tethertrade Connector");
        Must("dscl", ".", "-create", $"/Users/{Account}", "IsHidden", "1");
        return (id, id);
    }

    private static bool HasContent(string path) => new FileInfo(path) is { Exists: true, Length: > 0 };

    private static void Folder(string path, int mode, uint user, uint group)
    {
        Directory.CreateDirectory(path, (UnixFileMode)mode);
        File.SetUnixFileMode(path, (UnixFileMode)mode);
        Own(path, user, group);
    }

    private static void Write(string path, string text, int mode, uint group)
    {
        var temp = path + ".new";
        File.Delete(temp);
        using (var file = new FileStream(temp, new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, UnixCreateMode = (UnixFileMode)mode })) file.Write(System.Text.Encoding.UTF8.GetBytes(text));
        File.SetUnixFileMode(temp, (UnixFileMode)mode);
        Own(temp, 0, group);
        File.Move(temp, path, overwrite: true);
    }

    private static void Own(string path, uint user, uint group)
    {
        if (lchown(path, user, group) != 0) throw new IOException($"{path} could not be given to user {user} (error {Marshal.GetLastPInvokeError()}).");
    }

    /// <summary>The account's numbers, or null. The C library's record starts with two pointers (name, password) and then the two numbers, on Linux and macOS alike.</summary>
    private static (uint User, uint Group)? FindAccount()
    {
        var record = getpwnam(Account);
        return record == 0 ? null : ((uint)Marshal.ReadInt32(record, 2 * nint.Size), (uint)Marshal.ReadInt32(record, 2 * nint.Size + 4));
    }

#pragma warning disable SYSLIB1054, IDE1006 // the names are the C library's
    [LibraryImport("libc")] private static partial uint geteuid();
    [LibraryImport("libc", StringMarshalling = StringMarshalling.Utf8)] private static partial nint getpwnam(string name);
    [LibraryImport("libc", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)] private static partial int lchown(string path, uint user, uint group);
    [LibraryImport("libc", SetLastError = true)] private static partial int setgroups(nint count, uint[] groups);
    [LibraryImport("libc", SetLastError = true)] private static partial int setgid(uint group);
    [LibraryImport("libc", SetLastError = true)] private static partial int setuid(uint user);
    [LibraryImport("libc", StringMarshalling = StringMarshalling.Utf8)] private static partial int chdir(string path);
    [LibraryImport("libc", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)] private static partial int execv(string path, string?[] arguments);
    [LibraryImport("libc", StringMarshalling = StringMarshalling.Utf8)] private static partial int setenv(string name, string value, int overwrite);
#pragma warning restore SYSLIB1054, IDE1006
}

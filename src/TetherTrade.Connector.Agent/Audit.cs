using System.Text;
using System.Text.Json;

namespace TetherTrade.Connector.Agent;

/// <summary>Where the agent records every stream it was asked to open (the customer's own record: targets and bytes belong on this side, never on the platform's).</summary>
internal interface IAuditLog
{
    void Record(AuditEntry entry);
}

/// <summary>A file of JSON lines that is renamed to <c>.1</c>, <c>.2</c> ... when it passes a size, so it never grows without bound.</summary>
internal sealed class FileAuditLog(string path, long maxBytes, int keep) : IAuditLog
{
    private readonly object _gate = new();

    public void Record(AuditEntry entry)
    {
        var line = JsonSerializer.Serialize(entry, AuditJson.Default.AuditEntry) + "\n";
        lock (_gate)
        {
            try
            {
                var directory = Path.GetDirectoryName(Path.GetFullPath(path));
                if (!string.IsNullOrEmpty(directory)) System.IO.Directory.CreateDirectory(directory);
                if (File.Exists(path) && new FileInfo(path).Length + line.Length > maxBytes) Rotate();
                File.AppendAllText(path, line, Encoding.UTF8);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                AgentLog.Warn($"The audit log could not be written: {e.Message}");
            }
        }
    }

    private void Rotate()
    {
        for (var i = keep - 1; i >= 1; i--)
        {
            var from = $"{path}.{i}";
            if (File.Exists(from)) File.Move(from, $"{path}.{i + 1}", overwrite: true);
        }
        if (keep >= 1) File.Move(path, $"{path}.1", overwrite: true); else File.Delete(path);
    }
}

internal sealed class ConsoleAuditLog : IAuditLog
{
    public void Record(AuditEntry entry) => Console.Out.WriteLine("audit " + JsonSerializer.Serialize(entry, AuditJson.Default.AuditEntry));
}

internal sealed class MemoryAuditLog : IAuditLog
{
    private readonly List<AuditEntry> _entries = [];
    public IReadOnlyList<AuditEntry> Entries { get { lock (_entries) return _entries.ToArray(); } }
    public void Record(AuditEntry entry) { lock (_entries) _entries.Add(entry); }
}

/// <summary>The agent's own messages: one line each on the standard error (the container's log). Never a credential, never content.</summary>
internal static class AgentLog
{
    public static void Info(string message) => Write("info", message);
    public static void Warn(string message) => Write("warn", message);
    public static void Error(string message) => Write("error", message);

    private const long MaxFileBytes = 5 * 1024 * 1024;
    private static readonly object Gate = new();

    /// <summary>A file in the place of the standard error, for a service on a system that keeps nothing of what a service prints. At 5 MB it becomes <c>.1</c> and a new one starts.</summary>
    public static string? FilePath { get; set; } = Environment.GetEnvironmentVariable("TT_CONNECTOR_LOG") is { Length: > 0 } path ? path : null;

    private static void Write(string level, string message)
    {
        var line = $"{DateTimeOffset.UtcNow:yyyy-MM-ddTHH:mm:ss.fffZ} {level} {message}";
        if (FilePath is not { } file) { Console.Error.WriteLine(line); return; }
        lock (Gate)
        {
            try
            {
                if (new FileInfo(file) is { Exists: true, Length: > MaxFileBytes }) File.Move(file, file + ".1", overwrite: true);
                File.AppendAllText(file, line + "\n", Encoding.UTF8);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Console.Error.WriteLine(line); }
        }
    }
}

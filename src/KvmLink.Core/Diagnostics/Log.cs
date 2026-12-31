using KvmLink.Core.Config;

namespace KvmLink.Core.Diagnostics;

/// <summary>Tiny thread-safe file + console logger. Files roll at 5 MB.</summary>
public static class Log
{
    private static readonly object Gate = new();
    private static string? _path;
    private const long MaxBytes = 5 * 1024 * 1024;

    public static string SharedDir => Path.Combine(ConfigStore.DataDir, "logs");
    public static string UserDir { get; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "KvmLink", "logs");

    /// <summary>
    /// Logs to %ProgramData%\KvmLink\logs. The installer makes that folder writable for SYSTEM and administrators only,
    /// so a program started by a normal user (-console, tray) falls back to %LocalAppData%\KvmLink\logs.
    /// </summary>
    public static void Init(string name) => _path = TryOpen(SharedDir, name) ?? TryOpen(UserDir, name);

    private static string? TryOpen(string dir, string name)
    {
        try
        {
            Directory.CreateDirectory(dir);
            var path = Path.Combine(dir, name + ".log");
            using (new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite)) { }
            return path;
        }
        catch { return null; }
    }

    public static void Info(string msg) => Write("INF", msg);
    public static void Warn(string msg) => Write("WRN", msg);
    public static void Error(string msg, Exception? ex = null) => Write("ERR", ex is null ? msg : $"{msg}: {ex}");

    private static void Write(string level, string msg)
    {
        var line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} [{level}] {msg}";
        lock (Gate)
        {
            try { Console.WriteLine(line); } catch { }
            if (_path is null) return;
            try
            {
                var fi = new FileInfo(_path);
                if (fi.Exists && fi.Length > MaxBytes) File.Move(_path, _path + ".old", overwrite: true);
                File.AppendAllText(_path, line + Environment.NewLine);
            }
            catch { }
        }
    }
}

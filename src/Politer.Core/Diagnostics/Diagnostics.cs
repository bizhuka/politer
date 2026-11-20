using System.Text;

namespace Politer.Core.Diagnostics;

/// <summary>Where Politer keeps its files: next to the executable, or per-user if that isn't writable.</summary>
public static class AppPaths
{
    public static string PerUserFolder => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Politer");

    public static string DataFolder { get; } = IsWritable(AppContext.BaseDirectory) ? AppContext.BaseDirectory : PerUserFolder;

    public static bool IsWritable(string folder)
    {
        try
        {
            Directory.CreateDirectory(folder);
            string probe = Path.Combine(folder, ".write-test");
            File.WriteAllText(probe, "");
            File.Delete(probe);
            return true;
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }
}

/// <summary>Minimal INI reader: [Section], Key=Value, comments starting with ; or #.</summary>
public sealed class IniFile
{
    private readonly Dictionary<string, string> _values = new(StringComparer.OrdinalIgnoreCase);

    public static IniFile Parse(string text)
    {
        var ini = new IniFile();
        string section = "";
        foreach (var raw in text.Split('\n'))
        {
            string line = raw.Trim();
            if (line.Length == 0 || line[0] is ';' or '#') continue;
            if (line[0] == '[' && line[^1] == ']') { section = line[1..^1].Trim(); continue; }
            int eq = line.IndexOf('=');
            if (eq > 0) ini._values[$"{section}/{line[..eq].Trim()}"] = line[(eq + 1)..].Trim();
        }
        return ini;
    }

    public string? Get(string section, string key) => _values.GetValueOrDefault($"{section}/{key}");

    public bool GetBool(string section, string key, bool fallback) =>
        Get(section, key)?.ToLowerInvariant() switch
        {
            "true" or "1" or "yes" or "on" => true,
            "false" or "0" or "no" or "off" => false,
            _ => fallback,
        };
}

/// <summary>politer.ini: created with defaults on first start, then edited by hand.</summary>
public sealed record AppConfig(bool LoggingEnabled)
{
    public const string FileName = "politer.ini";

    public const string DefaultText = """
        ; Politer configuration. Restart Politer after changing this file.

        [Logging]
        ; true: write events and errors to politer.log in this folder.
        ; The log never contains your text, instructions or the AI's replies.
        Enabled=true
        """;

    public static AppConfig Load(string folder)
    {
        string path = Path.Combine(folder, FileName);
        string text = DefaultText;
        try
        {
            if (File.Exists(path)) text = File.ReadAllText(path);
            else
            {
                Directory.CreateDirectory(folder);
                File.WriteAllText(path, DefaultText + Environment.NewLine);
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        return new AppConfig(IniFile.Parse(text).GetBool("Logging", "Enabled", true));
    }
}

/// <summary>Append-only log that keeps one older file once it reaches the size limit.</summary>
public sealed class FileLog(string path, long maxBytes = 2_000_000)
{
    private readonly object _gate = new();

    public string FilePath { get; } = path;
    public string OldFilePath => Path.ChangeExtension(FilePath, ".old.log");

    public void Write(string message)
    {
        try
        {
            lock (_gate)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
                var info = new FileInfo(FilePath);
                if (info.Exists && info.Length > maxBytes) File.Move(FilePath, OldFilePath, overwrite: true);
                File.AppendAllText(FilePath, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} {message}{Environment.NewLine}", Encoding.UTF8);
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}

/// <summary>
/// A file that exists only while Politer runs and is refreshed regularly. If it is still there at
/// the next start, the last session did not exit normally, and it tells roughly when it ended.
/// </summary>
public sealed class SessionMarker(string path)
{
    /// <summary>Starts a session; returns when the previous one was last alive if it ended abnormally.</summary>
    public DateTime? Begin()
    {
        DateTime? previous = null;
        try { if (File.Exists(path)) previous = File.GetLastWriteTime(path); } catch (IOException) { }
        Heartbeat();
        return previous;
    }

    public void Heartbeat()
    {
        try { File.WriteAllText(path, $"pid={Environment.ProcessId}"); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    public void End()
    {
        try { File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    /// <summary>The best explanation available for an abnormal end, given when Windows last started.</summary>
    public static string Explain(DateTime lastAlive, DateTime bootTime, string? crashEvidence) =>
        crashEvidence != null
            ? $"Previous session CRASHED (last alive {lastAlive:yyyy-MM-dd HH:mm:ss}). Windows reported:{Environment.NewLine}{crashEvidence}"
            : bootTime > lastAlive
                ? $"Previous session ended when Windows restarted or shut down (last alive {lastAlive:yyyy-MM-dd HH:mm:ss}, Windows started {bootTime:yyyy-MM-dd HH:mm:ss})."
                : $"Previous session ended unexpectedly with no crash report, so it was probably killed or ended by another program (last alive {lastAlive:yyyy-MM-dd HH:mm:ss}).";
}

using System.Text;

namespace Politer.Core;

public sealed record HistoryEntry(
    DateTime Time, string App, string Model, string Instruction, string Original, string Result, string Outcome);

/// <summary>
/// Keeps each rewrite (instruction, original, result) as a readable Markdown file for a limited
/// time, then deletes it. One file per rewrite, so the folder can simply be opened in Explorer.
/// </summary>
public sealed class HistoryStore(string folder, TimeSpan retention)
{
    /// <summary>Old location (before history moved next to the executable).</summary>
    public static string LegacyFolder => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Politer", "History");

    /// <summary>
    /// A "History" folder next to Politer.exe. If that location isn't writable (e.g. installed under
    /// Program Files), falls back to the per-user folder.
    /// </summary>
    public static string DefaultFolder { get; } = Path.Combine(Diagnostics.AppPaths.DataFolder, "History");

    /// <summary>Moves entries from the old per-user folder into this store (one-time migration).</summary>
    public void MigrateFrom(string oldFolder)
    {
        if (!Directory.Exists(oldFolder) || Path.GetFullPath(oldFolder).TrimEnd('\\') == Path.GetFullPath(Folder).TrimEnd('\\')) return;
        Directory.CreateDirectory(Folder);
        foreach (var file in Directory.EnumerateFiles(oldFolder, "*.md"))
        {
            try
            {
                string target = Path.Combine(Folder, Path.GetFileName(file));
                if (!File.Exists(target)) File.Move(file, target);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        try { if (!Directory.EnumerateFileSystemEntries(oldFolder).Any()) Directory.Delete(oldFolder); } catch { }
    }

    public string Folder { get; } = folder;
    public TimeSpan Retention { get; } = retention;

    /// <summary>Writes (or overwrites, when <paramref name="path"/> is given) an entry; returns its file path.</summary>
    public string Save(HistoryEntry e, string? path = null)
    {
        Directory.CreateDirectory(Folder);
        path ??= UniquePath(e);
        var md = new StringBuilder()
            .AppendLine($"# Politer · {e.Time:yyyy-MM-dd HH:mm:ss}")
            .AppendLine()
            .AppendLine($"- App: {e.App}")
            .AppendLine($"- Model: {e.Model}")
            .AppendLine($"- Outcome: {e.Outcome}")
            .AppendLine()
            .AppendLine("## Instruction").AppendLine().AppendLine(e.Instruction).AppendLine()
            .AppendLine("## Original").AppendLine().AppendLine(e.Original).AppendLine()
            .AppendLine("## Result").AppendLine().AppendLine(e.Result);
        File.WriteAllText(path, md.ToString(), new UTF8Encoding(false));
        Purge();
        return path;
    }

    /// <summary>Deletes entries older than the retention period. Returns how many were removed.</summary>
    public int Purge(DateTime? now = null)
    {
        if (!Directory.Exists(Folder)) return 0;
        var cutoff = (now ?? DateTime.UtcNow) - Retention;
        int removed = 0;
        foreach (var file in Directory.EnumerateFiles(Folder, "*.md"))
        {
            try
            {
                if (File.GetLastWriteTimeUtc(file) < cutoff) { File.Delete(file); removed++; }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        return removed;
    }

    public void Clear()
    {
        if (!Directory.Exists(Folder)) return;
        foreach (var file in Directory.EnumerateFiles(Folder, "*.md"))
        {
            try { File.Delete(file); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    private string UniquePath(HistoryEntry e)
    {
        string app = new string(e.App.Where(char.IsLetterOrDigit).ToArray());
        string baseName = $"{e.Time:yyyy-MM-dd HH-mm-ss} {app}".Trim();
        string path = Path.Combine(Folder, baseName + ".md");
        for (int i = 2; File.Exists(path); i++) path = Path.Combine(Folder, $"{baseName} ({i}).md");
        return path;
    }
}

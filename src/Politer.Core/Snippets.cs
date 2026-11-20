using System.Text;

namespace Politer.Core;

/// <summary>
/// A named piece of text (password, e-mail address, signature) that the picker inserts by name.
/// <see cref="RawValue"/> is the value as written in the file, with escapes like <c>\n</c>.
/// </summary>
public sealed record Snippet(string Key, string RawValue)
{
    /// <summary>The text that gets inserted (escapes resolved).</summary>
    public string Value => SnippetStore.Unescape(RawValue);
    public bool IsEmpty => RawValue.Length == 0;
}

/// <summary>
/// Reads and writes the hand-editable snippets file: one <c>key=value</c> per line,
/// <c>#</c> or <c>;</c> comments, and <c>\n</c>, <c>\t</c>, <c>\\</c> escapes in values.
/// </summary>
public static class SnippetStore
{
    /// <summary>Next to Politer.exe (or %LOCALAPPDATA%\Politer if that folder isn't writable).</summary>
    public static string FilePath { get; } = Path.Combine(Diagnostics.AppPaths.DataFolder, "snippets.ini");

    /// <summary>Where earlier builds kept the file; moved to <see cref="FilePath"/> on first load.</summary>
    public static string LegacyFilePath => Path.Combine(AppSettings.Folder, "snippets.ini");

    public const string Header =
        """
        # Politer snippets. Press the Politer shortcut with nothing selected to pick one.
        # One per line: name=value. The picker shows only the names; the value is inserted.
        # Everything after the first '=' is the value, exactly as written (spaces included).
        # Escapes in values: \n = new line, \t = tab, \\ = a backslash.
        # Lines starting with # or ; are comments. You can also edit these in Politer > Snippets.

        """;

    public static List<Snippet> Parse(string text)
    {
        var result = new List<Snippet>();
        foreach (var rawLine in text.Split('\n'))
        {
            string line = rawLine.TrimEnd('\r');
            string trimmed = line.TrimStart();
            if (trimmed.Length == 0 || trimmed[0] is '#' or ';') continue;
            int eq = line.IndexOf('=');
            if (eq < 0) continue;
            string key = line[..eq].Trim();
            if (key.Length == 0) continue;
            result.Add(new Snippet(key, line[(eq + 1)..]));
        }
        return result;
    }

    public static string Serialize(IEnumerable<Snippet> snippets)
    {
        var sb = new StringBuilder(Header.Replace("\r\n", "\n").Replace("\n", "\r\n"));
        foreach (var s in snippets)
        {
            string key = s.Key.Replace("=", "").Replace("\r", "").Replace("\n", "").Trim();
            if (key.Length == 0) continue;
            // A value can't span lines in the file; real line breaks are stored as \n.
            string value = s.RawValue.Replace("\r\n", "\n").Replace("\r", "\n").Replace("\n", @"\n");
            sb.Append(key).Append('=').Append(value).Append("\r\n");
        }
        return sb.ToString();
    }

    /// <summary>Loads the file, creating it with an example the first time.</summary>
    public static List<Snippet> Load(string? path = null)
    {
        bool isDefault = path == null;
        path ??= FilePath;
        try
        {
            if (isDefault && !File.Exists(path) && File.Exists(LegacyFilePath))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.Move(LegacyFilePath, path);
            }
            if (!File.Exists(path))
            {
                Save([new Snippet("signature", @"Best regards,\nYour Name")], path);
            }
            return Parse(File.ReadAllText(path));
        }
        catch { return []; }
    }

    public static void Save(IEnumerable<Snippet> snippets, string? path = null)
    {
        path ??= FilePath;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string tmp = path + ".tmp";
        File.WriteAllText(tmp, Serialize(snippets), new UTF8Encoding(false));
        File.Move(tmp, path, overwrite: true);
    }

    /// <summary>Resolves \n, \t and \\. Any other backslash is kept as is, so passwords with "\" still work.</summary>
    public static string Unescape(string raw)
    {
        if (!raw.Contains('\\')) return raw;
        var sb = new StringBuilder(raw.Length);
        for (int i = 0; i < raw.Length; i++)
        {
            char c = raw[i];
            if (c == '\\' && i + 1 < raw.Length)
            {
                char n = raw[i + 1];
                string? esc = n switch { 'n' => "\n", 't' => "\t", '\\' => "\\", _ => null };
                if (esc != null) { sb.Append(esc); i++; continue; }
            }
            sb.Append(c);
        }
        return sb.ToString();
    }

    /// <summary>Case-insensitive filter: names that start with the query first, then names that contain it.</summary>
    public static List<Snippet> Filter(IEnumerable<Snippet> snippets, string query)
    {
        query = query.Trim();
        var list = snippets.ToList();
        if (query.Length == 0) return list;
        return list.Where(s => s.Key.StartsWith(query, StringComparison.OrdinalIgnoreCase))
            .Concat(list.Where(s => !s.Key.StartsWith(query, StringComparison.OrdinalIgnoreCase)
                                    && s.Key.Contains(query, StringComparison.OrdinalIgnoreCase)))
            .ToList();
    }
}

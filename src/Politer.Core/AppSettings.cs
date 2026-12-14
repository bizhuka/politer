using System.Text.Json;
using System.Text.Json.Serialization;
using Politer.Core.Ai;

namespace Politer.Core;

public sealed class AppSettings
{
    public string Hotkey { get; set; } = "Win+Oem3";
    public string Model { get; set; } = "gemini-4-hydrogen";
    public string ReasoningEffort { get; set; } = "low";
    public string DefaultInstruction { get; set; } = PromptBuilder.DefaultInstruction;
    /// <summary>Start rewriting with the default instruction as soon as the popup opens.</summary>
    public bool AutoRun { get; set; } = true;
    public bool ShowChanges { get; set; } = true;
    public bool StartWithWindows { get; set; }
    /// <summary>Save each rewrite (instruction, original, result) to the history folder for 24 hours.</summary>
    public bool KeepHistory { get; set; } = true;
    /// <summary>Let the AI make the key phrases bold (applied in Outlook and rich-text paste).</summary>
    public bool BoldKeyPhrases { get; set; }
    public string? CopilotPath { get; set; }
    /// <summary>With nothing selected, the shortcut opens the snippet picker (otherwise Outlook rewrites the current paragraph).</summary>
    public bool SnippetsOnEmptySelection { get; set; } = true;
    /// <summary>How a snippet gets into the app: "paste" (clipboard, kept out of clipboard history) or "type" (keystrokes).</summary>
    public string SnippetInsertMode { get; set; } = "paste";
    /// <summary>Recent custom instructions, newest first (for ↑/↓ in the popup).</summary>
    public List<string> History { get; set; } = [];

    public static readonly string[] KnownModels = ["gemini-4-hydrogen", "claude-sonnet-5.5", "claude-haiku-5.5", "gpt-6-luna"];

    /// <summary>"low" is the lowest effort every model accepts (and the fastest); "none"/"minimal" are rejected by most.</summary>
    public static readonly string[] KnownEfforts = ["low", "medium", "high"];

    public static string ModelLabel(string id) => id switch
    {
        "gemini-4-hydrogen" => "Gemini 4 Hydrogen",
        "claude-sonnet-5.5" => "Sonnet 5.5",
        "claude-haiku-5.5" => "Haiku 5.5",
        "gpt-6-luna" => "GPT-6 Luna",
        _ => id,
    };

    [JsonIgnore]
    public static string Folder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Politer");
    [JsonIgnore]
    public static string FilePath => Path.Combine(Folder, "settings.json");

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(FilePath))
            {
                var s = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath), Json) ?? new AppSettings();
                // "none" used to be offered, but most models reject it and refuse to start a session.
                if (!KnownEfforts.Contains(s.ReasoningEffort)) s.ReasoningEffort = "low";
                return s;
            }
        }
        catch { }
        return new AppSettings();
    }

    public void Save()
    {
        Directory.CreateDirectory(Folder);
        File.WriteAllText(FilePath, JsonSerializer.Serialize(this, Json));
    }

    public void Remember(string instruction)
    {
        instruction = instruction.Trim();
        if (instruction.Length == 0) return;
        History.Remove(instruction);
        History.Insert(0, instruction);
        if (History.Count > 30) History.RemoveRange(30, History.Count - 30);
    }
}

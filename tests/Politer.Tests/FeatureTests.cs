using System.Text;
using Politer.Core;
using Politer.Core.Diagnostics;
using Politer.Core.Rewrite;
using Politer.Core.Text;

namespace Politer.Tests;

public class EmphasisTests
{
    [Fact]
    public void Extract_strips_markers_and_returns_spans()
    {
        var (clean, bold) = Emphasis.Extract("Please send it **by Friday** and **confirm**.");
        Assert.Equal("Please send it by Friday and confirm.", clean);
        Assert.Equal(["by Friday", "confirm"], bold.Select(s => clean[s.Start..s.End]));
    }

    [Theory]
    [InlineData("no markers", "no markers", 0)]
    [InlineData("unmatched ** opener", "unmatched  opener", 0)]
    [InlineData("**a\nb** c", "a\nb c", 0)]          // pairs never span paragraphs
    [InlineData("****", "", 0)]                      // empty pair is ignored
    public void Extract_edge_cases(string input, string expected, int spans)
    {
        var (clean, bold) = Emphasis.Extract(input);
        Assert.Equal(expected, clean);
        Assert.Equal(spans, bold.Count);
    }

    [Fact]
    public void Plan_reports_bold_in_new_text_coordinates()
    {
        List<Segment> segs = [new TextSegment(0, 12, "  send it asap")];
        var plan = RewritePlanner.Plan(segs, "\nPlease send it **today**.");
        Assert.True(plan.Ok, plan.Error);
        var span = Assert.Single(plan.Bold);
        Assert.Equal("today", plan.NewFullText[span.Start..span.End]);
        Assert.StartsWith("  Please", plan.NewFullText); // original leading whitespace kept
    }

    [Fact]
    public void MapToDocument_accounts_for_atom_lengths()
    {
        // "see " [link field: 6 chars of code] "this link" [end mark] " ok"
        List<Segment> segs =
        [
            new TextSegment(100, 104, "see "),
            new AtomSegment(104, 110, "⟦L1⟧"),
            new TextSegment(110, 119, "this link"),
            new AtomSegment(119, 120, "⟦/L1⟧"),
            new TextSegment(120, 123, " ok"),
        ];
        const string newText = "Please see ⟦L1⟧this link⟦/L1⟧ now";
        int Map(string s) => RewritePlanner.MapToDocument(segs, newText, newText.IndexOf(s))!.Value;
        Assert.Equal(100, Map("Please"));
        Assert.Equal(100 + "Please see ".Length + 6, Map("this link"));          // after the link's code atom
        Assert.Equal(100 + "Please see ".Length + 6 + 9 + 1 + 1, Map("now"));    // after the end atom and the space
    }

    [Fact]
    public void StripTokens_shifts_spans()
    {
        var (text, spans) = RewritePlanner.StripTokens("a ⟦L1⟧bold⟦/L1⟧ c", [new TextSpan(2, 15)]); // covers "⟦L1⟧bold⟦/L1⟧"
        Assert.Equal("a bold c", text);
        Assert.Equal("bold", text[spans[0].Start..spans[0].End]);
    }
}

public class KeyWaitTests
{
    private static readonly TimeSpan Long = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task Returns_at_once_without_a_hint_when_no_key_is_held()
    {
        int hints = 0;
        Assert.True(await KeyWait.UntilReleasedAsync(() => false, Long, TimeSpan.Zero, () => hints++));
        Assert.Equal(0, hints);
    }

    [Fact]
    public async Task Keeps_waiting_past_the_old_limit_and_hints_once()
    {
        // Reproduces the log: Win held for ~2 s used to time out at 1.5 s and send Ctrl+C anyway.
        var sw = System.Diagnostics.Stopwatch.StartNew();
        int hints = 0;
        bool released = await KeyWait.UntilReleasedAsync(() => sw.ElapsedMilliseconds < 2000, Long, TimeSpan.FromMilliseconds(250), () => hints++);
        Assert.True(released);
        Assert.Equal(1, hints);
        Assert.True(sw.ElapsedMilliseconds >= 2000);
    }

    [Fact]
    public async Task Reports_timeout_so_the_caller_does_not_inject_keys()
    {
        Assert.False(await KeyWait.UntilReleasedAsync(() => true, TimeSpan.FromMilliseconds(100), TimeSpan.MaxValue));
    }
}

public class DiagnosticsTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "politer-diag-test-" + Guid.NewGuid().ToString("N"));
    public DiagnosticsTests() => Directory.CreateDirectory(_dir);
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    [Theory]
    [InlineData("[Logging]\nEnabled=false", false)]
    [InlineData("[Logging]\r\n; comment\r\n Enabled = 0 \r\n", false)]
    [InlineData("[Logging]\nEnabled=true", true)]
    [InlineData("[Other]\nEnabled=false", true)] // wrong section -> default
    [InlineData("[Logging]\nEnabled=maybe", true)]
    public void Ini_controls_logging(string ini, bool expected)
    {
        File.WriteAllText(Path.Combine(_dir, AppConfig.FileName), ini);
        Assert.Equal(expected, AppConfig.Load(_dir).LoggingEnabled);
    }

    [Fact]
    public void Missing_ini_is_created_with_logging_enabled()
    {
        Assert.True(AppConfig.Load(_dir).LoggingEnabled);
        Assert.Contains("Enabled=true", File.ReadAllText(Path.Combine(_dir, AppConfig.FileName)));
    }

    [Fact]
    public void Log_rotates_at_the_size_limit()
    {
        var log = new FileLog(Path.Combine(_dir, "politer.log"), maxBytes: 100);
        for (int i = 0; i < 10; i++) log.Write(new string('x', 40) + i);
        Assert.True(File.Exists(log.OldFilePath));
        Assert.Contains("x9", File.ReadAllText(log.FilePath));
    }

    [Fact]
    public void Marker_reports_only_an_abnormal_previous_end()
    {
        string path = Path.Combine(_dir, "politer.session");
        Assert.Null(new SessionMarker(path).Begin());          // first run
        Assert.NotNull(new SessionMarker(path).Begin());       // previous run never called End
        new SessionMarker(path).End();
        Assert.Null(new SessionMarker(path).Begin());          // clean exit
    }

    [Fact]
    public void Explain_distinguishes_crash_restart_and_kill()
    {
        var alive = new DateTime(2026, 11, 1, 12, 0, 0);
        Assert.Contains("CRASHED", SessionMarker.Explain(alive, alive.AddHours(-1), "event 1000"));
        Assert.Contains("restarted", SessionMarker.Explain(alive, alive.AddHours(1), null));
        Assert.Contains("killed", SessionMarker.Explain(alive, alive.AddHours(-1), null));
    }
}

public class ClipboardHtmlTests
{
    [Fact]
    public void Offsets_point_at_the_fragment()
    {
        string text = "Hi <team>,\nsend it **now** – thanks";
        var (clean, bold) = Emphasis.Extract(text);
        byte[] bytes = ClipboardHtml.Build(clean, bold);
        string doc = Encoding.UTF8.GetString(bytes);

        int Field(string name) => int.Parse(doc.Split('\n').First(l => l.StartsWith(name + ":"))[(name.Length + 1)..].Trim());
        string fragment = Encoding.UTF8.GetString(bytes[Field("StartFragment")..Field("EndFragment")]);
        Assert.Equal("Hi &lt;team&gt;,<br>send it <b>now</b> – thanks", fragment);
        Assert.Equal(bytes.Length, Field("EndHTML"));
        Assert.StartsWith("<html>", Encoding.UTF8.GetString(bytes[Field("StartHTML")..]));
    }
}

public class HistoryStoreTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "politer-history-test-" + Guid.NewGuid().ToString("N"));
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    private static HistoryEntry Entry(string outcome = "Not applied") =>
        new(new DateTime(2026, 11, 1, 14, 3, 22), "Outlook", "Haiku 5.5", "make it polite", "hey send it", "Hi, could you **send it**?", outcome);

    [Fact]
    public void Save_writes_readable_markdown_and_updates_in_place()
    {
        var store = new HistoryStore(_dir, TimeSpan.FromHours(24));
        string path = store.Save(Entry());
        Assert.Equal("2026-11-01 14-03-22 Outlook.md", Path.GetFileName(path));
        store.Save(Entry("Replaced"), path);
        string md = File.ReadAllText(path);
        Assert.Contains("- Outcome: Replaced", md);
        Assert.Contains("## Instruction\n\nmake it polite", md.Replace("\r\n", "\n"));
        Assert.Contains("Hi, could you **send it**?", md);
        Assert.Single(Directory.GetFiles(_dir));

        string second = store.Save(Entry());
        Assert.NotEqual(path, second); // same second -> unique name
    }

    [Fact]
    public void MigrateFrom_moves_old_entries_and_removes_empty_folder()
    {
        string old = _dir + "-old";
        new HistoryStore(old, TimeSpan.FromHours(24)).Save(Entry());
        var store = new HistoryStore(_dir, TimeSpan.FromHours(24));
        store.MigrateFrom(old);
        Assert.Single(Directory.GetFiles(_dir, "*.md"));
        Assert.False(Directory.Exists(old));
    }

    [Fact]
    public void Default_folder_is_next_to_the_executable_when_writable()
    {
        Assert.Equal(Path.Combine(AppContext.BaseDirectory, "History"), HistoryStore.DefaultFolder);
    }

    [Fact]
    public void Purge_deletes_only_entries_older_than_retention()
    {
        var store = new HistoryStore(_dir, TimeSpan.FromHours(24));
        string old = store.Save(Entry());
        string fresh = store.Save(Entry());
        File.SetLastWriteTimeUtc(old, DateTime.UtcNow.AddHours(-25));
        Assert.Equal(1, store.Purge());
        Assert.False(File.Exists(old));
        Assert.True(File.Exists(fresh));
    }
}

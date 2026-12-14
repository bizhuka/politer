using Politer.Core.Ai;
using Politer.Core.Rewrite;
using Politer.Core.Text;

namespace Politer.Tests;

public class TextDiffTests
{
    private static string ApplyHunks(string original, IEnumerable<Hunk> hunks)
    {
        var s = original;
        foreach (var h in hunks.OrderByDescending(h => h.OrigStart))
            s = s[..h.OrigStart] + h.NewText + s[h.OrigEnd..];
        return s;
    }

    [Theory]
    [InlineData("i has went to store", "I went to the store.")]
    [InlineData("hello world", "hello world")]
    [InlineData("", "new text")]
    [InlineData("old text", "")]
    [InlineData("line one\nline two\n", "Line one.\nLine two!\n")]
    [InlineData("emoji 😀 here", "emoji 😃 here")]
    [InlineData("Привіт свiт, як справи", "Привіт світ, як справи?")]
    public void Hunks_reproduce_the_updated_text(string original, string updated)
    {
        Assert.Equal(updated, ApplyHunks(original, TextDiff.Hunks(original, updated)));
    }

    [Fact]
    public void Unchanged_words_are_not_touched()
    {
        var hunks = TextDiff.Hunks("please send the report today", "please send the final report today");
        var h = Assert.Single(hunks);
        Assert.Equal("final ", h.NewText);
        Assert.Equal(h.OrigStart, h.OrigEnd); // pure insertion
    }

    [Fact]
    public void Diff_parts_rebuild_both_sides()
    {
        const string a = "hey john, i need it asap.";
        const string b = "Hi John, I need it as soon as possible.";
        var parts = TextDiff.Diff(a, b);
        Assert.Equal(a, string.Concat(parts.Where(p => p.Kind != DiffKind.Insert).Select(p => p.Text)));
        Assert.Equal(b, string.Concat(parts.Where(p => p.Kind != DiffKind.Delete).Select(p => p.Text)));
    }
}

public class RewritePlannerTests
{
    // "see [this link](..) and chart [img] ok" with fake document positions:
    // field code occupies positions 4..10, result 10..19, end char 19..20
    private static List<Segment> Sample() =>
    [
        new TextSegment(0, 4, "see "),
        new AtomSegment(4, 10, "⟦L1⟧"),
        new TextSegment(10, 19, "this link"),
        new AtomSegment(19, 20, "⟦/L1⟧"),
        new TextSegment(20, 31, " and chart "),
        new AtomSegment(31, 32, "⟦IMG1⟧"),
        new TextSegment(32, 36, " ok\n"),
    ];

    [Fact]
    public void Model_text_contains_markers_and_is_trimmed()
    {
        Assert.Equal("see ⟦L1⟧this link⟦/L1⟧ and chart ⟦IMG1⟧ ok", RewritePlanner.ModelText(Sample()));
    }

    [Fact]
    public void Plan_edits_only_text_between_atoms()
    {
        var plan = RewritePlanner.Plan(Sample(), "Please see ⟦L1⟧this link⟦/L1⟧ and the chart ⟦IMG1⟧. Thanks");
        Assert.True(plan.Ok, plan.Error);
        // No edit may touch an atom range.
        var atoms = Sample().OfType<AtomSegment>().ToList();
        foreach (var e in plan.Edits)
            Assert.DoesNotContain(atoms, a => e.Start < a.End && a.Start < e.End);
        // Trailing newline of the selection is preserved.
        Assert.EndsWith("Thanks\n", plan.NewFullText);
        // Edits are sorted descending so they can be applied in order.
        Assert.True(plan.Edits.Zip(plan.Edits.Skip(1)).All(p => p.First.Start >= p.Second.Start));
    }

    [Fact]
    public void Link_text_can_change_inside_the_link()
    {
        var plan = RewritePlanner.Plan(Sample(), "see ⟦L1⟧the report⟦/L1⟧ and chart ⟦IMG1⟧ ok");
        Assert.True(plan.Ok, plan.Error);
        var e = Assert.Single(plan.Edits);
        Assert.True(e.Start >= 10 && e.End <= 19);
    }

    [Theory]
    [InlineData("see this link and chart ⟦IMG1⟧ ok")]               // link markers dropped
    [InlineData("see ⟦L1⟧this link⟦/L1⟧ and chart ok")]               // image dropped
    [InlineData("⟦IMG1⟧ see ⟦L1⟧this link⟦/L1⟧ and chart ok")]        // reordered
    [InlineData("see ⟦L1⟧this link⟦/L1⟧ ⟦L1⟧x⟦/L1⟧ chart ⟦IMG1⟧ ok")] // duplicated
    public void Broken_markers_fail_the_plan(string output)
    {
        Assert.False(RewritePlanner.Plan(Sample(), output).Ok);
    }

    [Fact]
    public void Normalize_inserts_empty_text_between_adjacent_atoms()
    {
        var segs = RewritePlanner.Normalize([new AtomSegment(0, 1, "⟦IMG1⟧"), new AtomSegment(1, 2, "⟦IMG2⟧")]);
        Assert.Equal(5, segs.Count);
        Assert.IsType<TextSegment>(segs[0]);
        Assert.IsType<TextSegment>(segs[2]);
        Assert.IsType<TextSegment>(segs[4]);
    }
}

public class PromptBuilderTests
{
    [Theory]
    [InlineData("<result>Hello</result>", "Hello")]
    [InlineData("Sure!\n<result>\nHello\nWorld\n</result>\nDone", "Hello\nWorld")]
    [InlineData("<result>Partial stream</res", "Partial stream")]
    [InlineData("<res", "")]
    [InlineData("Plain answer", "Plain answer")]
    [InlineData("```\nfenced\n```", "fenced")]
    public void ParseResult_extracts_text(string output, string expected)
    {
        Assert.Equal(expected, PromptBuilder.ParseResult(output));
    }

    [Fact]
    public void Prompt_mentions_markers_only_when_needed()
    {
        Assert.Contains("⟦L1⟧", PromptBuilder.Build("", "x", hasTokens: true));
        Assert.DoesNotContain("⟦L1⟧", PromptBuilder.Build("", "x", hasTokens: false));
        Assert.Contains(PromptBuilder.DefaultInstruction, PromptBuilder.Build("  ", "x", false));
    }
}

public class CopilotArgumentsTests
{
    [Fact]
    public void Arguments_disable_all_tools_and_listed_mcp_servers()
    {
        string args = CopilotAcpClient.BuildArguments(new CopilotOptions("copilot", "gemini-4-hydrogen", "low", "."), ["abap-fs", "my server"]);
        Assert.Contains("--available-tools= ", args); // a bare --available-tools would mean "all tools"
        Assert.Contains("--disable-mcp-server abap-fs", args);
        Assert.Contains("--disable-mcp-server \"my server\"", args);
        Assert.Contains("--reasoning-effort low", args);
    }

    [Fact]
    public void Reads_mcp_server_names_from_copilot_config()
    {
        string path = Path.Combine(Path.GetTempPath(), $"politer-mcp-{Guid.NewGuid():N}.json");
        try
        {
            File.WriteAllText(path, """
                {
                  // comment
                  "mcpServers": { "abap-fs": { "type": "http" }, "other": {}, },
                }
                """);
            Assert.Equal(["abap-fs", "other"], CopilotAcpClient.UserMcpServers(path));
            File.WriteAllText(path, "not json");
            Assert.Empty(CopilotAcpClient.UserMcpServers(path));
            Assert.Empty(CopilotAcpClient.UserMcpServers(path + ".missing"));
        }
        finally { File.Delete(path); }
    }
}

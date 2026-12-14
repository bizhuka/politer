using System.Diagnostics;
using Politer.Core.Ai;
using Politer.Core.Office;
using Politer.Core.Rewrite;
using Xunit.Abstractions;

namespace Politer.Tests;

/// <summary>
/// Live tests against the real Copilot CLI / Outlook. Opt-in:
///   $env:POLITER_LIVE=1     -> Copilot ACP tests (uses AI credits)
///   $env:POLITER_OUTLOOK=1  -> also opens an Outlook draft, rewrites it, then discards it (never sends)
/// </summary>
[Collection("Office")]
public class LiveTests(ITestOutputHelper output)
{
    private static bool Live => Environment.GetEnvironmentVariable("POLITER_LIVE") == "1";
    private static bool OutlookLive => Environment.GetEnvironmentVariable("POLITER_OUTLOOK") == "1";

    private static CopilotOptions Options(string model) => new(
        CopilotAcpClient.Locate(null) ?? throw new InvalidOperationException("copilot not found"),
        model, "low", Path.Combine(Path.GetTempPath(), "politer-cli"));

    [Theory]
    [InlineData("gemini-4-hydrogen")]
    [InlineData("claude-sonnet-5.5")]
    [InlineData("claude-haiku-5.5")]
    [InlineData("gpt-6-luna")]
    public async Task Copilot_rewrites_and_keeps_markers(string model)
    {
        if (!Live) return;
        await using var client = new CopilotAcpClient(Options(model));
        client.Log += s => output.WriteLine("log: " + s);

        var sw = Stopwatch.StartNew();
        await client.WarmUpAsync();
        output.WriteLine($"{model}: warm-up {sw.ElapsedMilliseconds} ms");

        const string text = "hey john, i need the report asap. see ⟦L1⟧this link⟦/L1⟧ and the chart ⟦IMG1⟧ , dont be late again.";
        for (int i = 0; i < 2; i++)
        {
            sw.Restart();
            long firstChunk = -1;
            string raw = await client.PromptAsync(PromptBuilder.Build("", text, hasTokens: true),
                _ => { if (firstChunk < 0) firstChunk = sw.ElapsedMilliseconds; });
            string result = PromptBuilder.ParseResult(raw);
            output.WriteLine($"{model}: run {i + 1} first chunk {firstChunk} ms, total {sw.ElapsedMilliseconds} ms\n  {result}");

            Assert.Contains("⟦L1⟧", result);
            Assert.Contains("⟦/L1⟧", result);
            Assert.Contains("⟦IMG1⟧", result);
            Assert.DoesNotContain("<result>", result);
        }
    }

    [Fact]
    public async Task Bold_instruction_is_applied_in_a_hidden_word_document()
    {
        if (!Live) return;
        var wordType = Type.GetTypeFromProgID("Word.Application");
        if (wordType == null) return;
        dynamic word = Activator.CreateInstance(wordType)!;
        word.Visible = false;
        try
        {
            dynamic doc = word.Documents.Add();
            doc.Content.Text = "hi, pls send the signed contract by friday 5pm otherwise we lose the slot";
            WordSelection sel = WordRewriter.Capture(doc, 0, (int)doc.Content.End - 1);

            await using var client = new CopilotAcpClient(Options("claude-haiku-5.5"));
            string raw = await client.PromptAsync(PromptBuilder.Build(
                "Make it polite and highlight the deadline in bold.", sel.ModelText, sel.HasTokens));
            string result = PromptBuilder.ParseResult(raw);
            output.WriteLine("result: " + result);

            RewritePlan plan = RewritePlanner.Plan(sel.Segments, result);
            Assert.True(plan.Ok, plan.Error);
            Assert.NotEmpty(plan.Bold);
            WordRewriter.Apply(sel, plan, selectResult: false);

            string text = doc.Content.Text;
            Assert.DoesNotContain("**", text);
            var span = plan.Bold[0];
            string boldPhrase = plan.NewFullText[span.Start..span.End];
            dynamic r = doc.Content;
            Assert.True((bool)r.Find.Execute(boldPhrase));
            Assert.Equal(-1, (int)r.Bold);
            output.WriteLine($"bold in Word: '{boldPhrase}'");
            doc.Close(0);
        }
        finally { word.Quit(0); }
    }

    [Fact]
    public async Task Cancel_stops_a_running_prompt_and_client_recovers()
    {
        if (!Live) return;
        await using var client = new CopilotAcpClient(Options("claude-haiku-5.5"));
        await client.WarmUpAsync();
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            client.PromptAsync("Write a 500-word essay about clouds.", null, cts.Token));
        string ok = await client.PromptAsync("Reply with just the word: ok");
        Assert.Contains("ok", ok, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Outlook_draft_rewrite_keeps_link_and_image()
    {
        if (!Live || !OutlookLive) return;
        var outlookType = Type.GetTypeFromProgID("Outlook.Application");
        if (outlookType == null) return;
        dynamic app = Activator.CreateInstance(outlookType)!;

        string png = Path.Combine(Path.GetTempPath(), "politer-outlook-test.png");
        File.WriteAllBytes(png, Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8DwHwAFBQIAX8jx0gAAAABJRU5ErkJggg=="));

        dynamic mail = app.CreateItem(0); // olMailItem
        mail.Subject = "Politer test (will be discarded)";
        mail.HTMLBody = $"<html><body><p>hey team, the numbers is ready. check <a href=\"https://example.com/q3\">the dashboard</a> and this chart <img src=\"file:///{png.Replace('\\', '/')}\" width=40 height=40> , reply quick pls.</p><p><b>Bold line stays.</b></p></body></html>";
        dynamic inspector = mail.GetInspector;
        inspector.Display(false);
        try
        {
            dynamic doc = inspector.WordEditor;
            dynamic para = doc.Paragraphs.Item(1).Range;
            var sel = WordRewriter.Capture(doc, (int)para.Start, (int)para.End);
            output.WriteLine("model text: " + sel.ModelText);
            Assert.Equal(1, sel.LinkCount);
            Assert.Equal(1, sel.ImageCount);

            await using var client = new CopilotAcpClient(Options("claude-haiku-5.5"));
            string raw = await client.PromptAsync(PromptBuilder.Build("", sel.ModelText, sel.HasTokens));
            string result = PromptBuilder.ParseResult(raw);
            output.WriteLine("result: " + result);

            var plan = RewritePlanner.Plan(sel.Segments, result);
            Assert.True(plan.Ok, plan.Error);
            WordRewriter.Apply(sel, plan, selectResult: false);

            string html = mail.HTMLBody;
            Assert.Contains("https://example.com/q3", html);
            Assert.True(html.Contains("<img", StringComparison.OrdinalIgnoreCase) || html.Contains("imagedata", StringComparison.OrdinalIgnoreCase), "image missing from HTML");
            Assert.Equal(1, (int)doc.Hyperlinks.Count);
            Assert.Equal(1, (int)doc.InlineShapes.Count + (int)doc.Shapes.Count);
            Assert.Contains("Bold line stays.", (string)doc.Content.Text);
            output.WriteLine("body after: " + (string)doc.Content.Text);
        }
        finally
        {
            mail.Close(1); // olDiscard — nothing is sent or saved
        }
    }
}

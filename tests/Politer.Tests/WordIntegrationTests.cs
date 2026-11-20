using Politer.Core.Office;
using Politer.Core.Rewrite;

namespace Politer.Tests;

/// <summary>
/// Runs the rewriter against a real (hidden) Word instance. Outlook's mail editor is the same
/// Word document model, so this covers the Outlook path. Skipped when Word isn't installed.
/// </summary>
[Collection("Office")]
public sealed class WordIntegrationTests : IDisposable
{
    private const string Initial = "hey john, i need the report asap. see this link and the chart {IMG}, dont be late again.\rSecond paragraph with bold words here.";
    private readonly dynamic? _word;
    private readonly string _png = Path.Combine(Path.GetTempPath(), "politer-test.png");

    public WordIntegrationTests()
    {
        var type = Type.GetTypeFromProgID("Word.Application");
        if (type == null) return;
        _word = Activator.CreateInstance(type);
        _word!.Visible = false;
        // 1x1 red PNG
        File.WriteAllBytes(_png, Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8DwHwAFBQIAX8jx0gAAAABJRU5ErkJggg=="));
    }

    public void Dispose()
    {
        try { _word?.Quit(0); } catch { }
    }

    private dynamic NewDoc()
    {
        dynamic doc = _word!.Documents.Add();
        doc.Content.Text = Initial;
        string text = Initial;
        // Apply from the end so earlier positions stay valid.
        int bold = text.IndexOf("bold words");
        doc.Range(bold, bold + "bold words".Length).Bold = 1;
        int img = text.IndexOf("{IMG}");
        doc.Range(img, img + 5).Text = "";
        doc.InlineShapes.AddPicture(_png, false, true, doc.Range(img, img));
        int link = text.IndexOf("this link");
        doc.Hyperlinks.Add(doc.Range(link, link + "this link".Length), "https://example.com/report");
        return doc;
    }

    private static int BodyEnd(dynamic doc) => (int)doc.Content.End - 1;

    private static void AssertBoldIntact(dynamic doc)
    {
        dynamic content = doc.Content;
        string text = content.Text;
        // Locate "bold words" via Find to stay field-safe.
        dynamic r = doc.Content;
        dynamic find = r.Find;
        find.ClearFormatting();
        Assert.True((bool)find.Execute("bold words"), "'bold words' not found: " + text);
        Assert.Equal(-1, (int)r.Bold); // wdTrue = -1
    }

    [Fact]
    public void Rewrite_keeps_link_image_and_formatting()
    {
        if (_word == null) return;
        dynamic doc = NewDoc();
        try
        {
            var sel = WordRewriter.Capture(doc, 0, BodyEnd(doc));
            Assert.Equal(1, sel.LinkCount);
            Assert.Equal(1, sel.ImageCount);
            Assert.Contains("see ⟦L1⟧this link⟦/L1⟧ and the chart ⟦IMG1⟧,", sel.ModelText);

            const string output = "Hi John, could you please send the report as soon as possible? Please see ⟦L1⟧this link⟦/L1⟧ and the chart ⟦IMG1⟧, and kindly keep to the deadline.\nSecond paragraph with bold words here.";
            var plan = RewritePlanner.Plan(sel.Segments, output);
            Assert.True(plan.Ok, plan.Error);
            WordRewriter.Apply(sel, plan, selectResult: false);

            Assert.Equal(1, (int)doc.Hyperlinks.Count);
            dynamic h = doc.Hyperlinks.Item(1);
            Assert.Equal("https://example.com/report", (string)h.Address);
            Assert.Equal("this link", (string)h.TextToDisplay);
            Assert.Equal(1, (int)doc.InlineShapes.Count);
            AssertBoldIntact(doc);

            var after = WordRewriter.Capture(doc, 0, BodyEnd(doc));
            Assert.Equal(output, after.ModelText);
        }
        finally { doc.Close(0); }
    }

    [Fact]
    public void Link_text_change_keeps_the_address()
    {
        if (_word == null) return;
        dynamic doc = NewDoc();
        try
        {
            var sel = WordRewriter.Capture(doc, 0, BodyEnd(doc));
            string output = sel.ModelText.Replace("⟦L1⟧this link⟦/L1⟧", "⟦L1⟧the full report⟦/L1⟧");
            var plan = RewritePlanner.Plan(sel.Segments, output);
            Assert.True(plan.Ok, plan.Error);
            WordRewriter.Apply(sel, plan, selectResult: false);

            dynamic h = doc.Hyperlinks.Item(1);
            Assert.Equal("the full report", (string)h.TextToDisplay);
            Assert.Equal("https://example.com/report", (string)h.Address);
        }
        finally { doc.Close(0); }
    }

    [Fact]
    public void Bold_markers_become_real_bold_after_a_link()
    {
        if (_word == null) return;
        dynamic doc = NewDoc();
        try
        {
            var sel = WordRewriter.Capture(doc, 0, BodyEnd(doc));
            string output = sel.ModelText
                .Replace("hey john, i need the report asap.", "Hi John, I need the report **by Friday**.")
                .Replace("dont be late again.", "**please don't be late**.");
            var plan = RewritePlanner.Plan(sel.Segments, output);
            Assert.True(plan.Ok, plan.Error);
            Assert.Equal(2, plan.Bold.Count);
            WordRewriter.Apply(sel, plan, selectResult: false);

            string text = doc.Content.Text;
            Assert.DoesNotContain("**", text);
            foreach (var phrase in new[] { "by Friday", "please don't be late" })
            {
                dynamic r = doc.Content;
                Assert.True((bool)r.Find.Execute(phrase), phrase + " not found in " + text);
                Assert.Equal(-1, (int)r.Bold);
            }
            dynamic notBold = doc.Content;
            Assert.True((bool)notBold.Find.Execute("I need the report"));
            Assert.Equal(0, (int)notBold.Bold);
            Assert.Equal("https://example.com/report", (string)doc.Hyperlinks.Item(1).Address);
        }
        finally { doc.Close(0); }
    }

    [Fact]
    public void Selection_cutting_through_a_link_is_expanded()
    {
        if (_word == null) return;
        dynamic doc = NewDoc();
        try
        {
            dynamic r = doc.Content;
            dynamic find = r.Find;
            Assert.True((bool)find.Execute("link and"));
            // Starts inside the link text.
            var sel = WordRewriter.Capture(doc, (int)r.Start, (int)r.End);
            Assert.StartsWith("⟦L1⟧", sel.ModelText);

            var plan = RewritePlanner.Plan(sel.Segments, "⟦L1⟧this link⟦/L1⟧ plus");
            Assert.True(plan.Ok, plan.Error);
            WordRewriter.Apply(sel, plan, selectResult: false);
            Assert.Equal("https://example.com/report", (string)doc.Hyperlinks.Item(1).Address);
            Assert.Contains("this link plus the chart", (string)doc.Content.Text);
        }
        finally { doc.Close(0); }
    }

    [Fact]
    public void Inline_wrapped_shape_is_protected_like_outlook_images()
    {
        if (_word == null) return;
        dynamic doc = _word!.Documents.Add();
        try
        {
            doc.Content.Text = "the chart X is here";
            int x = "the chart ".Length;
            doc.Range(x, x + 1).Text = "";
            dynamic shape = doc.Shapes.AddPicture(_png, false, true, 0, 0, 20, 20, doc.Range(x, x));
            shape.WrapFormat.Type = 7; // wdWrapInline, what Outlook uses for <img>
            var sel = WordRewriter.Capture(doc, 0, BodyEnd(doc));
            Assert.Equal(1, sel.ImageCount);
            Assert.Contains("⟦IMG1⟧", sel.ModelText);

            var plan = RewritePlanner.Plan(sel.Segments, sel.ModelText.Replace("the chart", "The new chart").Replace("is here", "is attached."));
            Assert.True(plan.Ok, plan.Error);
            WordRewriter.Apply(sel, plan, selectResult: false);
            // Desktop Word may convert the shape to an InlineShape; either way exactly one picture must remain.
            Assert.Equal(1, (int)doc.Shapes.Count + (int)doc.InlineShapes.Count);
            // Word may anchor the picture at the paragraph start, so only check the words.
            string after = doc.Content.Text;
            Assert.Contains("The new chart", after);
            Assert.EndsWith("is attached.\r", after);
        }
        finally { doc.Close(0); }
    }

    [Fact]
    public void Paragraph_breaks_round_trip()
    {
        if (_word == null) return;
        dynamic doc = _word!.Documents.Add();
        try
        {
            doc.Content.Text = "first line\rsecond line\r\rthird";
            var sel = WordRewriter.Capture(doc, 0, BodyEnd(doc));
            Assert.Equal("first line\nsecond line\n\nthird", sel.ModelText);
            var plan = RewritePlanner.Plan(sel.Segments, "First line.\nSecond line.\n\nThird.");
            WordRewriter.Apply(sel, plan, selectResult: false);
            Assert.Equal(4, (int)doc.Paragraphs.Count);
            Assert.Equal("First line.\rSecond line.\r\rThird.\r", (string)doc.Content.Text);
        }
        finally { doc.Close(0); }
    }
}

using System.Text;
using Politer.Core.Rewrite;

namespace Politer.Core.Office;

public sealed class WordCaptureException(string message) : Exception(message);

/// <summary>A selection captured from a Word document (Outlook's mail editor is a Word document).</summary>
public sealed class WordSelection
{
    public required dynamic Document { get; init; }
    public required int Start { get; init; }
    public required int End { get; init; }
    public required IReadOnlyList<Segment> Segments { get; init; }
    public int LinkCount { get; init; }
    public int ImageCount { get; init; }
    public int FieldCount { get; init; }

    public string ModelText => RewritePlanner.ModelText(Segments);
    public bool HasTokens => Segments.Any(s => s is AtomSegment);
    /// <summary>Selected text as the user sees it (markers removed).</summary>
    public string DisplayText => RewritePlanner.StripTokens(ModelText);
}

/// <summary>
/// Captures a Word range as text + atoms (link boundaries, images, fields) and applies
/// a rewrite as minimal in-place edits, so links, images and formatting survive.
/// </summary>
public static class WordRewriter
{
    private const int WdFieldHyperlink = 88;
    private const int WdFieldIncludePicture = 67;

    private sealed record FieldInfo(int Type, int Start, int End, int ResultStart, int ResultEnd);
    private sealed record Boundary(int Start, int End, string Token);

    public static WordSelection Capture(dynamic doc, int start, int end)
    {
        if (end <= start) throw new WordCaptureException("Select some text first.");

        // Grow the range so no field (link) is cut in half.
        List<FieldInfo> fields = [];
        for (int pass = 0; pass < 3; pass++)
        {
            fields = ReadFields(doc.Range(start, end));
            int s = start, e = end;
            foreach (var f in fields)
            {
                if (f.Start < s && f.End > s) s = f.Start;
                if (f.End > e && f.Start < e) e = f.End;
            }
            if (s == start && e == end) break;
            start = s; end = e;
        }
        fields = fields.Where(f => f.Start >= start && f.End <= end).OrderBy(f => f.Start).ToList();

        // Non-link fields are opaque; drop anything nested inside them.
        var opaque = fields.Where(f => f.Type != WdFieldHyperlink).ToList();
        bool InsideOpaque(int s, int e) => opaque.Any(o => o.Start <= s && e <= o.End && !(o.Start == s && o.End == e));
        fields = fields.Where(f => !InsideOpaque(f.Start, f.End)).ToList();

        var boundaries = new List<Boundary>();
        int links = 0, images = 0, others = 0;
        foreach (var f in fields)
        {
            if (f.Type == WdFieldHyperlink)
            {
                links++;
                boundaries.Add(new Boundary(f.Start, f.ResultStart, $"⟦L{links}⟧"));
                boundaries.Add(new Boundary(f.ResultEnd, f.End, $"⟦/L{links}⟧"));
            }
            else if (f.Type == WdFieldIncludePicture)
                boundaries.Add(new Boundary(f.Start, f.End, $"⟦IMG{++images}⟧"));
            else
                boundaries.Add(new Boundary(f.Start, f.End, $"⟦F{++others}⟧"));
        }

        dynamic shapes = doc.Range(start, end).InlineShapes;
        int shapeCount = shapes.Count;
        for (int i = 1; i <= shapeCount; i++)
        {
            dynamic r = shapes.Item(i).Range;
            int s = r.Start, e = r.End;
            if (InsideOpaque(s, e) || boundaries.Any(b => b.Start <= s && e <= b.End)) continue;
            boundaries.Add(new Boundary(s, e, "⟦IMG#⟧"));
        }

        // Outlook turns HTML <img> into Shapes wrapped "in line with text"; each sits on one anchor character.
        List<(int Start, int End)> wrapped = ReadInlineWrappedShapes(doc, start, end);
        foreach (var (s, e) in wrapped)
        {
            if (InsideOpaque(s, e) || boundaries.Any(b => b.Start <= s && e <= b.End)) continue;
            boundaries.Add(new Boundary(s, e, "⟦IMG#⟧"));
        }

        boundaries = boundaries.OrderBy(b => b.Start).ThenBy(b => b.End).ToList();
        // Number images in document order.
        int img = 0;
        boundaries = boundaries.Select(b => b.Token.StartsWith("⟦IMG") ? b with { Token = $"⟦IMG{++img}⟧" } : b).ToList();

        var segments = new List<Segment>();
        int pos = start;
        foreach (var b in boundaries)
        {
            if (b.Start < pos) throw new WordCaptureException("The selection has overlapping links or objects that Politer can't safely edit.");
            segments.Add(ReadText(doc, pos, b.Start));
            segments.Add(new AtomSegment(b.Start, b.End, b.Token));
            pos = b.End;
        }
        segments.Add(ReadText(doc, pos, end));

        var normalized = RewritePlanner.Normalize(segments);
        if (string.IsNullOrWhiteSpace(RewritePlanner.StripTokens(RewritePlanner.ModelText(normalized))))
            throw new WordCaptureException("The selection has no text to rewrite.");

        return new WordSelection
        {
            Document = doc, Start = start, End = end, Segments = normalized,
            LinkCount = links, ImageCount = img, FieldCount = others,
        };
    }

    /// <summary>Applies the plan; returns the new end position of the rewritten range.</summary>
    public static int Apply(WordSelection selection, RewritePlan plan, bool selectResult = true)
    {
        if (!plan.Ok) throw new InvalidOperationException(plan.Error);
        dynamic doc = selection.Document;
        dynamic? undo = null;
        try { undo = doc.Application.UndoRecord; undo.StartCustomRecord("Politer rewrite"); }
        catch { undo = null; }

        int delta = 0;
        try
        {
            foreach (var e in plan.Edits.OrderByDescending(e => e.Start))
            {
                string text = e.Text.Replace("\r\n", "\n").Replace('\n', '\r');
                dynamic r = doc.Range(e.Start, e.End);
                if (e.Start == e.End) r.InsertAfter(text);
                else r.Text = text;
                delta += text.Length - (e.End - e.Start);
            }

            // Emphasis the model asked for (**...**) becomes real bold, in the same undo step.
            foreach (var span in plan.Bold)
            {
                int? s = RewritePlanner.MapToDocument(selection.Segments, plan.NewFullText, span.Start);
                int? t = RewritePlanner.MapToDocument(selection.Segments, plan.NewFullText, span.End);
                if (s is null || t is null || t <= s) continue;
                doc.Range(s.Value, t.Value).Bold = 1;
            }
        }
        finally
        {
            try { undo?.EndCustomRecord(); } catch { }
        }

        int newEnd = selection.End + delta;
        if (selectResult)
        {
            try { doc.Range(selection.Start, newEnd).Select(); } catch { }
        }
        return newEnd;
    }

    private static List<FieldInfo> ReadFields(dynamic range)
    {
        var list = new List<FieldInfo>();
        dynamic fields = range.Fields;
        int count = fields.Count;
        for (int i = 1; i <= count; i++)
        {
            dynamic f = fields.Item(i);
            int type = f.Type;
            dynamic code = f.Code;
            dynamic result = f.Result;
            int codeStart = code.Start;
            int resultStart = result.Start, resultEnd = result.End;
            // Layout: {begin}{code}{separator}{result}{end}
            list.Add(new FieldInfo(type, codeStart - 1, resultEnd + 1, resultStart, resultEnd));
        }
        return list;
    }

    private const int WdWrapInline = 7;

    private static List<(int Start, int End)> ReadInlineWrappedShapes(dynamic doc, int start, int end)
    {
        var list = new List<(int, int)>();
        // Range.ShapeRange misses these for multi-character ranges, so scan the document's shapes by anchor.
        dynamic shapes;
        int count;
        try
        {
            shapes = doc.Shapes;
            count = shapes.Count;
        }
        catch { return list; }
        for (int i = 1; i <= count; i++)
        {
            try
            {
                dynamic shape = shapes.Item(i);
                int wrap = shape.WrapFormat.Type;
                if (wrap != WdWrapInline) continue;
                dynamic anchor = shape.Anchor;
                int s = anchor.Start, e = anchor.End;
                if (s >= start && e <= end && e > s) list.Add((s, e));
            }
            catch { }
        }
        return list;
    }

    private static TextSegment ReadText(dynamic doc, int start, int end)
    {
        if (end <= start) return new TextSegment(start, start, "");
        dynamic range = doc.Range(start, end);
        string raw = (string?)range.Text ?? "";
        var sb = new StringBuilder(raw.Length);
        bool odd = false;
        foreach (char c in raw)
        {
            switch (c)
            {
                case '\r': case '\v': case '\f': sb.Append('\n'); break;
                case '\a': throw new WordCaptureException("The selection includes table cells. Select text inside a single cell or outside the table.");
                case '\x1E': sb.Append('‑'); break; // non-breaking hyphen
                case '\x1F': sb.Append('­'); break; // optional hyphen
                case '\t': sb.Append(c); break;
                default:
                    if (c < ' ') { odd = true; sb.Append(' '); }
                    else sb.Append(c);
                    break;
            }
        }
        bool mappable = !odd && raw.Length == end - start;
        if (!mappable)
        {
            int f = range.Fields.Count, s = range.InlineShapes.Count;
            if (f > 0 || s > 0)
                throw new WordCaptureException("The selection contains content Politer can't safely edit in place.");
        }
        return new TextSegment(start, end, sb.ToString(), mappable);
    }
}

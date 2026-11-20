using System.Text;
using System.Text.RegularExpressions;
using Politer.Core.Text;

namespace Politer.Core.Rewrite;

/// <summary>Part of a captured selection. Positions are in the source document's coordinates.</summary>
public abstract record Segment(int Start, int End);

/// <summary>
/// Editable text. <see cref="Text"/> is the normalized text shown to the model; when
/// <see cref="Mappable"/> is true, Text[i] corresponds to document position Start + i.
/// </summary>
public sealed record TextSegment(int Start, int End, string Text, bool Mappable = true) : Segment(Start, End);

/// <summary>Something that must survive untouched (a link boundary, an image, a field), shown to the model as a token like ⟦IMG1⟧.</summary>
public sealed record AtomSegment(int Start, int End, string Token) : Segment(Start, End);

/// <summary>Replace document range [Start, End) with Text ("\n" marks a paragraph break).</summary>
public sealed record DocEdit(int Start, int End, string Text);

/// <param name="NewFullText">The rewritten text with ⟦..⟧ markers and without ** emphasis markers.</param>
/// <param name="Bold">Ranges of <paramref name="NewFullText"/> the model asked to make bold.</param>
public sealed record RewritePlan(bool Ok, string? Error, IReadOnlyList<DocEdit> Edits, string NewFullText, IReadOnlyList<TextSpan> Bold)
{
    public static RewritePlan Fail(string error) => new(false, error, [], "", []);
}

/// <summary>
/// Turns a captured selection into model input and maps the model's rewrite back to minimal
/// document edits, leaving links, images and the formatting of unchanged words alone.
/// </summary>
public static partial class RewritePlanner
{
    [GeneratedRegex(@"⟦/?[A-Z]+\d+⟧")]
    public static partial Regex TokenRegex();

    /// <summary>Ensures segments alternate Text, Atom, Text, ..., Text (inserting empty text where needed).</summary>
    public static List<Segment> Normalize(IEnumerable<Segment> segments)
    {
        var list = new List<Segment>();
        int pos = 0;
        foreach (var s in segments)
        {
            if (s is AtomSegment && (list.Count == 0 || list[^1] is AtomSegment))
                list.Add(new TextSegment(list.Count == 0 ? s.Start : pos, list.Count == 0 ? s.Start : pos, ""));
            if (s is TextSegment t && list.Count > 0 && list[^1] is TextSegment prev)
            {
                // Merge adjacent text; only stays mappable if contiguous and both mappable.
                bool mappable = prev.Mappable && t.Mappable && prev.End == t.Start;
                list[^1] = new TextSegment(prev.Start, t.End, prev.Text + t.Text, mappable);
            }
            else list.Add(s);
            pos = s.End;
        }
        if (list.Count == 0 || list[^1] is AtomSegment) list.Add(new TextSegment(pos, pos, ""));
        return list;
    }

    public static string FullText(IReadOnlyList<Segment> segments)
    {
        var sb = new StringBuilder();
        foreach (var s in segments)
            sb.Append(s switch { TextSegment t => t.Text, AtomSegment a => a.Token, _ => "" });
        return sb.ToString();
    }

    /// <summary>The text sent to the model: the full text without leading/trailing whitespace (kept as-is on apply).</summary>
    public static string ModelText(IReadOnlyList<Segment> segments) => FullText(segments).Trim();

    public static RewritePlan Plan(IReadOnlyList<Segment> rawSegments, string modelOutput)
    {
        var segments = Normalize(rawSegments);
        string full = FullText(segments);
        string core = full.Trim();
        if (core.Length == 0) return RewritePlan.Fail("Nothing to rewrite.");

        var (clean, bold) = Emphasis.Extract(NormalizeNewlines(modelOutput));
        var (output, outputBold) = Emphasis.Trim(clean, bold);
        if (output.Length == 0) return RewritePlan.Fail("The AI returned an empty result.");

        int lead = full.Length - full.TrimStart().Length;
        int trail = full.Length - full.TrimEnd().Length;
        string newFull = full[..lead] + output + full[(full.Length - trail)..];
        var boldSpans = outputBold.Select(s => new TextSpan(s.Start + lead, s.End + lead)).ToList();

        var expected = segments.OfType<AtomSegment>().Select(a => a.Token).ToList();
        var matches = TokenRegex().Matches(newFull);
        var actual = matches.Select(m => m.Value).ToList();
        if (!expected.SequenceEqual(actual))
        {
            var missing = expected.Except(actual).ToList();
            var extra = actual.Except(expected).ToList();
            string detail = missing.Count > 0 ? $"missing {string.Join(" ", missing)}"
                : extra.Count > 0 ? $"unexpected {string.Join(" ", extra)}"
                : "links/images were reordered";
            return RewritePlan.Fail($"The AI changed the link/image markers ({detail}).");
        }

        // Split new text into the pieces between atoms.
        var pieces = new List<string>();
        int last = 0;
        foreach (Match m in matches)
        {
            pieces.Add(newFull[last..m.Index]);
            last = m.Index + m.Length;
        }
        pieces.Add(newFull[last..]);

        var texts = segments.OfType<TextSegment>().ToList();
        if (texts.Count != pieces.Count) return RewritePlan.Fail("Internal error: segment mismatch.");

        var edits = new List<DocEdit>();
        for (int i = 0; i < texts.Count; i++)
        {
            var seg = texts[i];
            string updated = pieces[i];
            if (updated == seg.Text) continue;
            if (seg.Mappable)
            {
                foreach (var h in TextDiff.Hunks(seg.Text, updated))
                    edits.Add(new DocEdit(seg.Start + h.OrigStart, seg.Start + h.OrigEnd, h.NewText));
            }
            else
            {
                edits.Add(new DocEdit(seg.Start, seg.End, updated));
            }
        }
        edits.Sort((x, y) => y.Start.CompareTo(x.Start));
        return new RewritePlan(true, null, edits, newFull, boldSpans);
    }

    /// <summary>
    /// Maps an offset in <see cref="RewritePlan.NewFullText"/> to a document position after the
    /// edits were applied: text is 1:1, each marker stands for its atom's original length.
    /// Returns null when an unchanged, non-mappable segment makes the positions unreliable.
    /// </summary>
    public static int? MapToDocument(IReadOnlyList<Segment> rawSegments, string newFullText, int offset)
    {
        var segments = Normalize(rawSegments);
        var atoms = segments.OfType<AtomSegment>().ToDictionary(a => a.Token);
        var texts = segments.OfType<TextSegment>().ToList();
        var pieces = TokenRegex().Split(newFullText);
        for (int i = 0; i < texts.Count && i < pieces.Length; i++)
            if (!texts[i].Mappable && pieces[i] == texts[i].Text && texts[i].End - texts[i].Start != texts[i].Text.Length)
                return null;

        int doc = segments[0].Start, pos = 0;
        foreach (Match m in TokenRegex().Matches(newFullText))
        {
            if (offset <= m.Index) return doc + (offset - pos);
            doc += m.Index - pos;
            if (offset < m.Index + m.Length) return doc; // inside a marker: snap to the atom start
            doc += atoms.TryGetValue(m.Value, out var a) ? a.End - a.Start : 0;
            pos = m.Index + m.Length;
        }
        return doc + (offset - pos);
    }

    /// <summary>Removes the ⟦..⟧ markers for display/clipboard purposes.</summary>
    public static string StripTokens(string s) => TokenRegex().Replace(s, "");

    /// <summary>Removes the ⟦..⟧ markers and shifts <paramref name="spans"/> to match.</summary>
    public static (string Text, List<TextSpan> Spans) StripTokens(string s, IEnumerable<TextSpan> spans)
    {
        var matches = TokenRegex().Matches(s);
        int Map(int offset)
        {
            int removed = 0;
            foreach (Match m in matches)
            {
                if (m.Index >= offset) break;
                removed += Math.Min(m.Length, offset - m.Index);
            }
            return offset - removed;
        }
        var mapped = spans.Select(sp => new TextSpan(Map(sp.Start), Map(sp.End))).Where(sp => sp.End > sp.Start).ToList();
        return (TokenRegex().Replace(s, ""), mapped);
    }

    public static string NormalizeNewlines(string s) => s.Replace("\r\n", "\n").Replace('\r', '\n');
}

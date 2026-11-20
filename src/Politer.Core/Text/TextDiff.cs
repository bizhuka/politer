using System.Text.RegularExpressions;

namespace Politer.Core.Text;

public enum DiffKind { Equal, Delete, Insert }

/// <summary>A run of text that is equal, deleted from the original, or inserted by the rewrite.</summary>
public sealed record DiffPart(DiffKind Kind, string Text);

/// <summary>A replacement of original[OrigStart..OrigEnd) with NewText.</summary>
public sealed record Hunk(int OrigStart, int OrigEnd, string NewText);

/// <summary>Word-level diff used both for the preview and for minimal in-place edits.</summary>
public static partial class TextDiff
{
    // Newlines, whitespace runs, words (letters/marks/digits), surrogate pairs, any other single char.
    [GeneratedRegex(@"\n|[^\S\n]+|[\p{L}\p{M}\p{N}]+|[\uD800-\uDBFF][\uDC00-\uDFFF]|[\s\S]")]
    private static partial Regex TokenRegex();

    private const long MaxDpCells = 6_000_000;

    public static List<string> Tokenize(string s) =>
        TokenRegex().Matches(s).Select(m => m.Value).ToList();

    /// <summary>Returns the diff as a sequence of parts; adjacent parts of the same kind are merged.</summary>
    public static List<DiffPart> Diff(string original, string updated)
    {
        var a = Tokenize(original);
        var b = Tokenize(updated);
        var ops = DiffTokens(a, b);
        ops = MergeSmallEqualRuns(ops);
        return Coalesce(ops);
    }

    /// <summary>Minimal replacements that turn <paramref name="original"/> into <paramref name="updated"/>.</summary>
    public static List<Hunk> Hunks(string original, string updated)
    {
        var hunks = new List<Hunk>();
        int pos = 0;
        int? start = null;
        var ins = new System.Text.StringBuilder();
        foreach (var part in Diff(original, updated))
        {
            switch (part.Kind)
            {
                case DiffKind.Equal:
                    if (start != null) { hunks.Add(new Hunk(start.Value, pos, ins.ToString())); start = null; ins.Clear(); }
                    pos += part.Text.Length;
                    break;
                case DiffKind.Delete:
                    start ??= pos;
                    pos += part.Text.Length;
                    break;
                case DiffKind.Insert:
                    start ??= pos;
                    ins.Append(part.Text);
                    break;
            }
        }
        if (start != null) hunks.Add(new Hunk(start.Value, pos, ins.ToString()));
        return hunks;
    }

    private static List<DiffPart> DiffTokens(List<string> a, List<string> b)
    {
        var result = new List<DiffPart>();
        int pre = 0;
        while (pre < a.Count && pre < b.Count && a[pre] == b[pre]) pre++;
        int suf = 0;
        while (suf < a.Count - pre && suf < b.Count - pre && a[a.Count - 1 - suf] == b[b.Count - 1 - suf]) suf++;

        for (int i = 0; i < pre; i++) result.Add(new DiffPart(DiffKind.Equal, a[i]));

        int n = a.Count - pre - suf, m = b.Count - pre - suf;
        if ((long)n * m > MaxDpCells)
        {
            // Too large for LCS: treat the middle as one replacement.
            for (int i = 0; i < n; i++) result.Add(new DiffPart(DiffKind.Delete, a[pre + i]));
            for (int j = 0; j < m; j++) result.Add(new DiffPart(DiffKind.Insert, b[pre + j]));
        }
        else if (n > 0 || m > 0)
        {
            // lcs[i, j] = LCS length of a[pre+i..] and b[pre+j..]
            var lcs = new int[(n + 1) * (m + 1)];
            int W = m + 1;
            for (int i = n - 1; i >= 0; i--)
                for (int j = m - 1; j >= 0; j--)
                    lcs[i * W + j] = a[pre + i] == b[pre + j]
                        ? lcs[(i + 1) * W + j + 1] + 1
                        : Math.Max(lcs[(i + 1) * W + j], lcs[i * W + j + 1]);

            int x = 0, y = 0;
            while (x < n && y < m)
            {
                if (a[pre + x] == b[pre + y]) { result.Add(new DiffPart(DiffKind.Equal, a[pre + x])); x++; y++; }
                else if (lcs[(x + 1) * W + y] >= lcs[x * W + y + 1]) { result.Add(new DiffPart(DiffKind.Delete, a[pre + x])); x++; }
                else { result.Add(new DiffPart(DiffKind.Insert, b[pre + y])); y++; }
            }
            for (; x < n; x++) result.Add(new DiffPart(DiffKind.Delete, a[pre + x]));
            for (; y < m; y++) result.Add(new DiffPart(DiffKind.Insert, b[pre + y]));
        }

        for (int i = a.Count - suf; i < a.Count; i++) result.Add(new DiffPart(DiffKind.Equal, a[i]));
        return result;
    }

    /// <summary>
    /// Turns tiny equal islands (a lone space or punctuation mark) between two changes into a
    /// delete+insert, so a rewritten sentence reads as one change instead of confetti.
    /// </summary>
    private static List<DiffPart> MergeSmallEqualRuns(List<DiffPart> ops)
    {
        var parts = Coalesce(ops);
        bool changed = true;
        while (changed)
        {
            changed = false;
            for (int i = 1; i < parts.Count - 1; i++)
            {
                var p = parts[i];
                if (p.Kind != DiffKind.Equal || p.Text.Contains('\n')) continue;
                bool smallIsland = string.IsNullOrWhiteSpace(p.Text) || p.Text.Length <= 1;
                if (!smallIsland) continue;
                bool changeBefore = parts[i - 1].Kind != DiffKind.Equal;
                bool changeAfter = parts[i + 1].Kind != DiffKind.Equal;
                if (!changeBefore || !changeAfter) continue;
                parts[i] = new DiffPart(DiffKind.Delete, p.Text);
                parts.Insert(i + 1, new DiffPart(DiffKind.Insert, p.Text));
                parts = Coalesce(parts);
                changed = true;
                break;
            }
        }
        return parts;
    }

    /// <summary>Merges neighbours of the same kind and orders each change block as deletes-then-inserts.</summary>
    private static List<DiffPart> Coalesce(List<DiffPart> ops)
    {
        var result = new List<DiffPart>();
        int i = 0;
        while (i < ops.Count)
        {
            if (ops[i].Kind == DiffKind.Equal)
            {
                var sb = new System.Text.StringBuilder();
                while (i < ops.Count && ops[i].Kind == DiffKind.Equal) sb.Append(ops[i++].Text);
                result.Add(new DiffPart(DiffKind.Equal, sb.ToString()));
            }
            else
            {
                var del = new System.Text.StringBuilder();
                var ins = new System.Text.StringBuilder();
                while (i < ops.Count && ops[i].Kind != DiffKind.Equal)
                {
                    (ops[i].Kind == DiffKind.Delete ? del : ins).Append(ops[i].Text);
                    i++;
                }
                if (del.Length > 0) result.Add(new DiffPart(DiffKind.Delete, del.ToString()));
                if (ins.Length > 0) result.Add(new DiffPart(DiffKind.Insert, ins.ToString()));
            }
        }
        return result;
    }
}

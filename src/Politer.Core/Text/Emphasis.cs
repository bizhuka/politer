using System.Text;

namespace Politer.Core.Text;

/// <summary>A [Start, End) character range.</summary>
public readonly record struct TextSpan(int Start, int End)
{
    public bool Contains(int i) => i >= Start && i < End;
}

/// <summary>
/// The model marks bold text Markdown-style (**like this**). Plain text can't carry bold, so we
/// strip the markers and keep the ranges to apply as real bold in Outlook / rich paste / preview.
/// </summary>
public static class Emphasis
{
    public static (string Clean, List<TextSpan> Bold) Extract(string text)
    {
        var sb = new StringBuilder(text.Length);
        var spans = new List<TextSpan>();
        int? open = null;
        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] == '*' && i + 1 < text.Length && text[i + 1] == '*')
            {
                // A pair never spans paragraphs; an unmatched opener is just dropped.
                if (open == null) open = sb.Length;
                else
                {
                    if (sb.Length > open.Value) spans.Add(new TextSpan(open.Value, sb.Length));
                    open = null;
                }
                i++;
                continue;
            }
            if (text[i] == '\n') open = null;
            sb.Append(text[i]);
        }
        return (sb.ToString(), spans);
    }

    /// <summary>Removes leading/trailing whitespace and shifts the spans accordingly.</summary>
    public static (string Text, List<TextSpan> Bold) Trim(string text, IEnumerable<TextSpan> spans)
    {
        int lead = text.Length - text.TrimStart().Length;
        string trimmed = text.Trim();
        var shifted = spans
            .Select(s => new TextSpan(Math.Clamp(s.Start - lead, 0, trimmed.Length), Math.Clamp(s.End - lead, 0, trimmed.Length)))
            .Where(s => s.End > s.Start)
            .ToList();
        return (trimmed, shifted);
    }
}

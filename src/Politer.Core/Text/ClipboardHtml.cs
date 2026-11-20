using System.Net;
using System.Text;

namespace Politer.Core.Text;

/// <summary>Builds the Windows "HTML Format" (CF_HTML) clipboard payload so rich apps paste bold text.</summary>
public static class ClipboardHtml
{
    public static string Fragment(string text, IReadOnlyList<TextSpan> bold)
    {
        var sb = new StringBuilder();
        int i = 0;
        var spans = bold.OrderBy(s => s.Start).ToList();
        foreach (var s in spans)
        {
            if (s.Start < i) continue;
            sb.Append(Encode(text[i..s.Start]));
            sb.Append("<b>").Append(Encode(text[s.Start..Math.Min(s.End, text.Length)])).Append("</b>");
            i = Math.Min(s.End, text.Length);
        }
        sb.Append(Encode(text[i..]));
        return sb.ToString();
    }

    /// <summary>The full CF_HTML document with the byte offsets Windows expects (UTF-8).</summary>
    public static byte[] Build(string text, IReadOnlyList<TextSpan> bold)
    {
        const string header = "Version:0.9\r\nStartHTML:{0:D10}\r\nEndHTML:{1:D10}\r\nStartFragment:{2:D10}\r\nEndFragment:{3:D10}\r\n";
        const string pre = "<html><body>\r\n<!--StartFragment-->";
        const string post = "<!--EndFragment-->\r\n</body></html>";
        string fragment = Fragment(text, bold);

        int headerLen = Encoding.UTF8.GetByteCount(string.Format(header, 0, 0, 0, 0));
        int startHtml = headerLen;
        int startFragment = startHtml + Encoding.UTF8.GetByteCount(pre);
        int endFragment = startFragment + Encoding.UTF8.GetByteCount(fragment);
        int endHtml = endFragment + Encoding.UTF8.GetByteCount(post);
        string doc = string.Format(header, startHtml, endHtml, startFragment, endFragment) + pre + fragment + post;
        return Encoding.UTF8.GetBytes(doc);
    }

    private static string Encode(string s) =>
        WebUtility.HtmlEncode(s).Replace("\r\n", "\n").Replace("\n", "<br>");
}

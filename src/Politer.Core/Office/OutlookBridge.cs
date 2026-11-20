namespace Politer.Core.Office;

/// <summary>Finds the compose editor of classic Outlook that currently has focus.</summary>
public static class OutlookBridge
{
    private const int OlExplorer = 34;
    private const int OlInspector = 35;
    private const int OlEditorWord = 4;

    /// <summary>
    /// Returns the Word document of the active compose window (pop-out or inline reply), or null with a reason.
    /// </summary>
    public static dynamic? GetActiveComposeDocument(out string? reason)
    {
        reason = null;
        dynamic? app = ComHelper.TryGetActiveObject("Outlook.Application");
        if (app == null) { reason = "Outlook is not reachable via COM (is it running at the same elevation?)."; return null; }

        dynamic? window = ComHelper.Retry(() => (object?)app.ActiveWindow());
        if (window == null) { reason = "No active Outlook window."; return null; }

        int cls = window.Class;
        if (cls == OlInspector)
        {
            int editor = window.EditorType;
            if (editor != OlEditorWord) { reason = "This message isn't using the Word editor (HTML/RTF format needed)."; return null; }
            dynamic? doc = window.WordEditor;
            if (doc == null) { reason = "Couldn't access the message editor."; return null; }
            return doc;
        }
        if (cls == OlExplorer)
        {
            dynamic? doc = window.ActiveInlineResponseWordEditor;
            if (doc == null) { reason = "No reply is being composed in the reading pane."; return null; }
            return doc;
        }
        reason = "Unknown Outlook window.";
        return null;
    }

    /// <summary>
    /// Whether the active compose window has an empty selection (just a caret), and where the caret is on
    /// screen (pixels). Null when no compose window is active.
    /// </summary>
    public static CaretInfo? ProbeActiveSelection(out string? reason)
    {
        dynamic? doc = GetActiveComposeDocument(out reason);
        if (doc == null) return null;
        dynamic win = doc.Windows.Item(1);
        dynamic sel;
        try { sel = win.Selection; }
        catch { sel = doc.Application.Selection; }
        int start = sel.Start, end = sel.End;
        int? left = null, top = null, bottom = null;
        try
        {
            int l, t, w, h;
            win.GetPoint(out l, out t, out w, out h, doc.Range(start, end));
            if (l != 0 || t != 0 || w != 0 || h != 0) { left = l; top = t; bottom = t + h; }
        }
        catch { }
        return new CaretInfo(end <= start, left, top, bottom);
    }

    /// <summary>Captures the selection of the active compose window; an empty selection expands to the current paragraph.</summary>
    public static WordSelection? CaptureActiveSelection(out string? reason)
    {
        dynamic? doc = GetActiveComposeDocument(out reason);
        if (doc == null) return null;

        dynamic sel;
        try { sel = doc.Windows.Item(1).Selection; }
        catch { sel = doc.Application.Selection; }

        int start = sel.Start, end = sel.End;
        if (end <= start)
        {
            dynamic para = sel.Paragraphs.Item(1).Range;
            start = para.Start;
            end = para.End;
        }
        return WordRewriter.Capture(doc, start, end);
    }
}

public sealed record CaretInfo(bool IsEmpty, int? Left, int? Top, int? Bottom);

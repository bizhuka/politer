using System.Windows;
using Politer.Core.Office;
using Politer.Core.Rewrite;
using Politer.Core.Text;

namespace Politer;

public enum CaptureFailure { None, FocusChanged, NothingCopied }

/// <summary>Where the selected text came from and how to put the rewrite back.</summary>
public abstract class RewriteTarget
{
    public required IntPtr Window { get; init; }
    public abstract IReadOnlyList<Segment> Segments { get; }
    public abstract string SourceLabel { get; }
    /// <summary>Screen point (pixels) below the selection to anchor the popup at.</summary>
    public Native.POINT? Anchor { get; init; }
    /// <summary>Top of the selection (pixels), used when the popup has to open above it.</summary>
    public int? AnchorTop { get; init; }

    public string ModelText => RewritePlanner.ModelText(Segments);
    public bool HasTokens => Segments.Any(s => s is AtomSegment);
    public string DisplayText => RewritePlanner.StripTokens(ModelText);

    public RewritePlan Plan(string modelOutput) => RewritePlanner.Plan(Segments, modelOutput);
    public abstract Task ApplyAsync(RewritePlan plan);

    public void RestoreFocus() => Native.ForceForeground(Window);
}

/// <summary>Classic Outlook compose window: edits the Word document in place, keeping links, images and formatting.</summary>
public sealed class OutlookTarget : RewriteTarget
{
    public required WordSelection Selection { get; init; }
    public override IReadOnlyList<Segment> Segments => Selection.Segments;

    public override string SourceLabel
    {
        get
        {
            var kept = new List<string>();
            if (Selection.LinkCount > 0) kept.Add(Selection.LinkCount == 1 ? "1 link" : $"{Selection.LinkCount} links");
            if (Selection.ImageCount > 0) kept.Add(Selection.ImageCount == 1 ? "1 image" : $"{Selection.ImageCount} images");
            return kept.Count > 0 ? $"Outlook · keeps {string.Join(" & ", kept)} and formatting" : "Outlook · keeps formatting";
        }
    }

    public static OutlookTarget? TryCapture(IntPtr hwnd, out string? reason)
    {
        var sel = OutlookBridge.CaptureActiveSelection(out reason);
        if (sel == null) return null;
        var box = SelectionBox(sel);
        return new OutlookTarget
        {
            Window = hwnd, Selection = sel,
            Anchor = box is { } b ? new Native.POINT { X = b.Left, Y = b.Bottom } : null,
            AnchorTop = box?.Top,
        };
    }

    public override Task ApplyAsync(RewritePlan plan)
    {
        WordRewriter.Apply(Selection, plan);
        return Task.CompletedTask;
    }

    /// <summary>Screen bounding box (pixels) of the selection, clipped to what's scrolled into view by Word.</summary>
    private static (int Left, int Top, int Bottom)? SelectionBox(WordSelection sel)
    {
        try
        {
            dynamic doc = sel.Document;
            dynamic win = doc.Windows.Item(1);
            int left, top, width, height;
            win.GetPoint(out left, out top, out width, out height, doc.Range(sel.Start, sel.End));
            if (width == 0 && height == 0 && left == 0 && top == 0) return null;
            return (left, top, top + height);
        }
        catch { return null; }
    }
}

/// <summary>Any other app: copy the selection via Ctrl+C, paste the rewrite via Ctrl+V (plain text).</summary>
public sealed class ClipboardTarget : RewriteTarget
{
    private readonly List<Segment> _segments;
    private ClipboardTarget(string text) =>
        _segments = [new TextSegment(0, text.Length, RewritePlanner.NormalizeNewlines(text), Mappable: false)];

    public override IReadOnlyList<Segment> Segments => _segments;
    public override string SourceLabel => "Plain text · pasted back with Ctrl+V";

    private static readonly TimeSpan KeyReleaseTimeout = TimeSpan.FromSeconds(10);
    /// <summary>Most apps answer Ctrl+C within a few ms; after this long the selection is most likely empty.</summary>
    private static readonly TimeSpan QuickCopyWait = TimeSpan.FromMilliseconds(200);
    /// <summary>Slow apps (Electron, Office) still get this long; a copy that late replaces the snippet picker.</summary>
    private static readonly TimeSpan CopyTimeout = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Copies the selection right away, even while the shortcut's keys are still down (they're released for the
    /// app in the same keystroke batch). When nothing arrives within <see cref="QuickCopyWait"/> the result is
    /// <see cref="CaptureFailure.NothingCopied"/> plus a <see cref="LateCopy"/> that keeps watching for a slow app.
    /// </summary>
    public static async Task<(ClipboardTarget? Target, CaptureFailure Failure, LateCopy? Late)> CaptureAsync(IntPtr hwnd)
    {
        if (Native.GetForegroundWindow() != hwnd) return (null, CaptureFailure.FocusChanged, null);

        var backup = ClipboardBackup.Save();
        uint seq = Native.GetClipboardSequenceNumber();
        Native.SendCtrlReleasingModifiers('C');
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (sw.Elapsed < QuickCopyWait && Native.GetClipboardSequenceNumber() == seq) await Task.Delay(10);
        if (Native.GetClipboardSequenceNumber() != seq)
        {
            var target = await ReadCopiedAsync(hwnd, backup);
            return target != null ? (target, CaptureFailure.None, null) : (null, CaptureFailure.NothingCopied, null);
        }
        return (null, CaptureFailure.NothingCopied, new LateCopy(hwnd, backup, seq, CopyTimeout - sw.Elapsed));
    }

    private static async Task<ClipboardTarget?> ReadCopiedAsync(IntPtr hwnd, ClipboardBackup backup)
    {
        await Task.Delay(30);
        string? text = ClipboardBackup.Try(() => Clipboard.ContainsText() ? Clipboard.GetText() : null);
        backup.Restore();
        if (string.IsNullOrWhiteSpace(text)) return null;
        return new ClipboardTarget(text) { Window = hwnd, Anchor = Native.CaretPosition(hwnd) };
    }

    /// <summary>Watches for a Ctrl+C answer that came in after the quick wait. Cancel it once the user acts.</summary>
    public sealed class LateCopy
    {
        private readonly CancellationTokenSource _cts = new();
        public Task<ClipboardTarget?> Result { get; }

        internal LateCopy(IntPtr hwnd, ClipboardBackup backup, uint seq, TimeSpan remaining) =>
            Result = WatchAsync(hwnd, backup, seq, remaining, _cts.Token);

        public void Cancel() => _cts.Cancel();

        private static async Task<ClipboardTarget?> WatchAsync(IntPtr hwnd, ClipboardBackup backup, uint seq, TimeSpan remaining, CancellationToken ct)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            while (sw.Elapsed < remaining && Native.GetClipboardSequenceNumber() == seq)
            {
                await Task.Delay(15);
                // Once the user picked a snippet, any clipboard change is ours (pasting it), not the app's copy.
                if (ct.IsCancellationRequested) return null;
            }
            if (ct.IsCancellationRequested || Native.GetClipboardSequenceNumber() == seq) return null;
            return await ReadCopiedAsync(hwnd, backup);
        }
    }

    public override async Task ApplyAsync(RewritePlan plan)
    {
        var (text, bold) = RewritePlanner.StripTokens(plan.NewFullText, plan.Bold);
        var backup = ClipboardBackup.Save();
        ClipboardBackup.Try(() => { Clipboard.SetDataObject(RichText(text, bold), true); return true; });
        RestoreFocus();
        await Task.Delay(150);
        if (!await KeyWait.UntilReleasedAsync(Native.AnyModifierHeld, KeyReleaseTimeout, TimeSpan.MaxValue))
        {
            backup.Restore();
            throw new InvalidOperationException("Release all keys, then try again.");
        }
        Native.SendCtrl('V');
        await Task.Delay(600); // let the target app read the clipboard before restoring it
        backup.Restore();
    }

    /// <summary>Plain text, plus HTML with &lt;b&gt; when there is bold, so rich editors keep the emphasis.</summary>
    public static DataObject RichText(string text, IReadOnlyList<Core.Text.TextSpan> bold)
    {
        var data = new DataObject();
        data.SetData(DataFormats.UnicodeText, text.Replace("\n", "\r\n"));
        if (bold.Count > 0)
            data.SetData(DataFormats.Html, new MemoryStream(Core.Text.ClipboardHtml.Build(text, bold)));
        return data;
    }
}

/// <summary>Saves and restores the common clipboard formats around our copy/paste.</summary>
public sealed class ClipboardBackup
{
    private static readonly string[] Formats =
        [DataFormats.UnicodeText, DataFormats.Text, DataFormats.Html, DataFormats.Rtf, DataFormats.Bitmap, DataFormats.FileDrop];
    private readonly DataObject? _data;

    private ClipboardBackup(DataObject? data) => _data = data;

    public static ClipboardBackup Save() => new(Try(() =>
    {
        var src = Clipboard.GetDataObject();
        if (src == null) return null;
        var copy = new DataObject();
        bool any = false;
        foreach (var f in Formats)
        {
            try
            {
                if (!src.GetDataPresent(f, false)) continue;
                var value = src.GetData(f, false);
                if (value != null) { copy.SetData(f, value); any = true; }
            }
            catch { }
        }
        return any ? copy : null;
    }));

    public void Restore()
    {
        Try(() =>
        {
            if (_data != null) Clipboard.SetDataObject(_data, true);
            else Clipboard.Clear();
            return true;
        });
    }

    /// <summary>The clipboard is often briefly locked by other apps; retry a few times.</summary>
    public static T? Try<T>(Func<T?> action)
    {
        for (int i = 0; i < 8; i++)
        {
            try { return action(); }
            catch (System.Runtime.InteropServices.COMException) { Thread.Sleep(25); }
            catch (System.Runtime.InteropServices.ExternalException) { Thread.Sleep(25); }
        }
        return default;
    }
}

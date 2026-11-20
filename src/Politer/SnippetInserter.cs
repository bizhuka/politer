using System.Windows;
using Politer.Core.Text;

namespace Politer;

/// <summary>Puts a snippet's value into the app the user was in, without leaving it on the clipboard.</summary>
public static class SnippetInserter
{
    private static readonly TimeSpan KeyReleaseTimeout = TimeSpan.FromSeconds(10);

    public static async Task InsertAsync(IntPtr window, string value, string mode)
    {
        Native.ForceForeground(window);
        await Task.Delay(120);
        if (!await KeyWait.UntilReleasedAsync(Native.AnyModifierHeld, KeyReleaseTimeout, TimeSpan.MaxValue))
            throw new InvalidOperationException("Release all keys, then try again.");

        if (mode == "type")
        {
            Native.TypeText(value);
            return;
        }

        var backup = ClipboardBackup.Save();
        ClipboardBackup.Try(() => { Clipboard.SetDataObject(Private(value), true); return true; });
        Native.SendCtrl('V');
        await Task.Delay(600); // let the target app read the clipboard before restoring it
        backup.Restore();
    }

    /// <summary>Copies the value, marked so Windows clipboard history (Win+V) and cloud sync skip it.</summary>
    public static void Copy(string value) =>
        ClipboardBackup.Try(() => { Clipboard.SetDataObject(Private(value), true); return true; });

    private static DataObject Private(string value)
    {
        var data = new DataObject();
        data.SetData(DataFormats.UnicodeText, value.Replace("\r\n", "\n").Replace("\n", "\r\n"));
        // https://learn.microsoft.com/windows/win32/dataxchg/clipboard-formats#cloud-clipboard-and-clipboard-history-formats
        data.SetData("ExcludeClipboardContentFromMonitorProcessing", new MemoryStream([0, 0, 0, 0]));
        data.SetData("CanIncludeInClipboardHistory", new MemoryStream([0, 0, 0, 0]));
        data.SetData("CanUploadToCloudClipboard", new MemoryStream([0, 0, 0, 0]));
        return data;
    }
}

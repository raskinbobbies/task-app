using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using TaskApp.Ui.Copilot;

namespace TaskApp.App.Copilot;

/// <summary>
/// Task's own copies (the Copilot prompt) go on the clipboard marked for Windows: not for clipboard history (Win+V), not for
/// cloud sync, and not for clipboard monitors. The marks are the documented formats; a clipboard manager that ignores them
/// still sees the text, which the From Copilot page says (<c>docs/COPILOT.md</c>). Reading is separate, and only on a click.
/// </summary>
public static class PrivateClipboard
{
    public const string ExcludeFromMonitors = "ExcludeClipboardContentFromMonitorProcessing";
    public const string CanIncludeInHistory = "CanIncludeInClipboardHistory";
    public const string CanUploadToCloud = "CanUploadToCloudClipboard";

    /// <summary>The data object <see cref="SetText"/> puts on the clipboard: the text, plus the three marks.</summary>
    public static DataObject Build(string text)
    {
        var data = new DataObject();
        data.SetText(text, TextDataFormat.UnicodeText);
        data.SetData(ExcludeFromMonitors, Dword(1));
        data.SetData(CanIncludeInHistory, Dword(0));
        data.SetData(CanUploadToCloud, Dword(0));
        return data;
    }

    private static MemoryStream Dword(int value) => new(BitConverter.GetBytes(value));

    /// <summary>Puts the text on the clipboard with the marks; false if the clipboard stayed locked by another program.</summary>
    public static bool SetText(string text)
    {
        try
        {
            return BusyClipboard.Retry(() =>
            {
                Clipboard.SetDataObject(Build(text), true); // copy: still there if Task quits before the paste
                return true;
            });
        }
        catch (COMException) { return false; }
    }

    /// <summary>The clipboard's text, or null if it holds none. Called only when the owner presses Paste from Copilot.</summary>
    public static string? GetText() => BusyClipboard.Retry(() => Clipboard.ContainsText() ? Clipboard.GetText() : null);
}

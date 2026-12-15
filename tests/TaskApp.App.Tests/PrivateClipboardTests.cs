using System.IO;
using TaskApp.App.Copilot;

namespace TaskApp.App.Tests;

/// <summary>Task's own copy of the Copilot prompt carries the Windows marks that keep it out of Win+V history, cloud sync and
/// clipboard monitors. The real clipboard is not touched here (the owner checks Win+V on the laptop).</summary>
public class PrivateClipboardTests
{
    private static int Dword(object? data)
    {
        var stream = Assert.IsAssignableFrom<Stream>(data);
        using var copy = new MemoryStream();
        stream.CopyTo(copy);
        return BitConverter.ToInt32(copy.ToArray(), 0);
    }

    [Fact]
    public void The_text_carries_the_three_marks()
    {
        var data = PrivateClipboard.Build("Find my tasks since Mon 8 Dec");

        Assert.Equal("Find my tasks since Mon 8 Dec", data.GetText());
        Assert.Equal(1, Dword(data.GetData(PrivateClipboard.ExcludeFromMonitors)));
        Assert.Equal(0, Dword(data.GetData(PrivateClipboard.CanIncludeInHistory)));
        Assert.Equal(0, Dword(data.GetData(PrivateClipboard.CanUploadToCloud)));
    }

    [Fact]
    public void The_mark_names_are_the_ones_Windows_documents()
    {
        Assert.Equal("ExcludeClipboardContentFromMonitorProcessing", PrivateClipboard.ExcludeFromMonitors);
        Assert.Equal("CanIncludeInClipboardHistory", PrivateClipboard.CanIncludeInHistory);
        Assert.Equal("CanUploadToCloudClipboard", PrivateClipboard.CanUploadToCloud);
    }
}

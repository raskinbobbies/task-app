using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using TaskApp.Core;
using TaskApp.Ui;
using TaskApp.Ui.Meetings;

namespace TaskApp.App.Tests;

/// <summary>The quick-capture box's mic, built but never shown.</summary>
public class QuickCaptureVoiceWindowTests
{
    private sealed class NoSink : ICaptureSink
    {
        public Task SaveAsync(SourceMessage message, CaptureOrigin origin, CancellationToken cancellationToken) =>
            Task.CompletedTask;
    }

    private sealed class Voice : IVoiceInput
    {
        public bool Installed { get; set; } = true;
        public string ModelSizeText => "488 MB";
        public TimeSpan MaxRecording => TimeSpan.FromMinutes(2);
        public Task<bool> IsModelInstalledAsync(CancellationToken ct) => Task.FromResult(Installed);
        public Task InstallModelAsync(IProgress<double> progress, CancellationToken ct) => Task.CompletedTask;
        public void Begin() { }
        public Task<string> EndAsync(CancellationToken ct) => Task.FromResult("Send the venue shortlist");
        public void Cancel() { }
    }

    [Fact]
    public void The_mic_sits_beside_the_box_and_writes_into_it() => WpfHost.Run(() =>
    {
        WpfHost.AppResources();
        var window = new QuickCaptureWindow(new NoSink(), () => { }, TimeProvider.System, new Voice());
        var mic = Assert.IsType<Button>(Find(window, "QuickCapture.Mic"));
        var text = Assert.IsType<TextBox>(Find(window, "QuickCapture.Text"));
        Assert.Same(LogicalTreeHelper.GetParent(text), LogicalTreeHelper.GetParent(mic));
        Assert.Equal(1, Grid.GetColumn(mic));
        Assert.Equal((Visibility.Visible, true), (mic.Visibility, mic.IsEnabled));
        Assert.Equal("Hold to talk", AutomationProperties.GetName(mic));
        var hint = Assert.IsType<TextBlock>(Find(window, "QuickCapture.MicHint"));
        Assert.Equal("Hold Space or mic to talk", hint.Text);

        window.CaptureText.Text = "Book the room";
        window.Voice.PressMicAsync().GetAwaiter().GetResult();
        Assert.Equal("Recording. Let go to stop", AutomationProperties.GetName(mic));
        Assert.False(window.AddButton.IsEnabled); // no save mid-recording
        window.Voice.ReleaseMicAsync().GetAwaiter().GetResult();
        Assert.Equal("Book the room Send the venue shortlist", window.CaptureText.Text);
        Assert.True(window.AddButton.IsEnabled);
        window.Close(); // never shown: Close only releases it
        return 0;
    });

    [Fact]
    public void A_missing_model_names_the_download_on_the_mic() => WpfHost.Run(() =>
    {
        WpfHost.AppResources();
        var window = new QuickCaptureWindow(new NoSink(), () => { }, TimeProvider.System, new Voice { Installed = false });
        window.Voice.OpenedAsync().GetAwaiter().GetResult();
        var mic = Assert.IsType<Button>(Find(window, "QuickCapture.Mic"));
        Assert.Equal("Download the speech model", AutomationProperties.GetName(mic));
        window.Close();
        return 0;
    });

    [Fact]
    public void Without_voice_the_mic_is_hidden() => WpfHost.Run(() =>
    {
        WpfHost.AppResources();
        var window = new QuickCaptureWindow(new NoSink(), () => { });
        var mic = Assert.IsType<Button>(Find(window, "QuickCapture.Mic"));
        Assert.Equal(Visibility.Collapsed, mic.Visibility);
        window.Close();
        return 0;
    });

    private static DependencyObject? Find(DependencyObject root, string automationId)
    {
        if (AutomationProperties.GetAutomationId(root) == automationId) return root;
        foreach (var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())
        {
            var found = Find(child, automationId);
            if (found is not null) return found;
        }
        return null;
    }
}

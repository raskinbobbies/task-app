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
        Assert.Equal("Hold Space or mic to talk", ((TaskApp.Ui.Capture.QuickCaptureViewModel)window.DataContext).MicHint);
        var status = Assert.IsType<StackPanel>(LogicalTreeHelper.GetParent(Find(window, "QuickCapture.MicHint")));
        Assert.Equal(Visibility.Collapsed, status.Visibility); // idle: no permanent hint row
        var discard = Assert.IsType<Button>(Find(window, "QuickCapture.Discard"));
        Assert.Equal(Visibility.Collapsed, discard.Visibility); // empty box: nothing to discard

        window.CaptureText.Text = "Book the room";
        Assert.Equal(Visibility.Visible, discard.Visibility);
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

    private sealed class Sink : ICaptureSink
    {
        public CaptureOrigin? Saved;
        public Task SaveAsync(SourceMessage message, CaptureOrigin origin, CancellationToken cancellationToken)
        {
            Saved = origin;
            return Task.CompletedTask;
        }
    }

    [Fact]
    public void The_source_pill_shows_the_detected_origin_only_for_clipboard_captures() => WpfHost.Run(() =>
    {
        WpfHost.AppResources();
        var window = new QuickCaptureWindow(new Sink(), () => { });
        var pill = Assert.IsType<Button>(Find(window, "QuickCapture.Origin"));
        Assert.Equal(Visibility.Collapsed, pill.Visibility); // normal Ctrl+Alt+Space mode
        Assert.Equal(CaptureOrigin.Typed, window.SelectedOrigin);
        window.ShowForClipboard("Please send the budget", CaptureOrigin.Email);
        Assert.Equal((Visibility.Visible, "Email ▾", CaptureOrigin.Email), (pill.Visibility, (string)pill.Content, window.SelectedOrigin));
        window.SetOrigin(CaptureOrigin.Other); // what a menu pick does
        Assert.Equal(("Other ▾", CaptureOrigin.Other), ((string)pill.Content, window.SelectedOrigin));
        window.Close();
        return 0;
    });

    [Fact]
    public void The_source_pill_defaults_to_teams_without_a_guess() => WpfHost.Run(() =>
    {
        WpfHost.AppResources();
        var window = new QuickCaptureWindow(new Sink(), () => { });
        window.ShowForClipboard("Call Sam back");
        Assert.Equal(CaptureOrigin.Teams, window.SelectedOrigin);
        window.Close();
        return 0;
    });
}
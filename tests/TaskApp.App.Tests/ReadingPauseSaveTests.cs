using System.IO;
using System.Reflection;
using System.Windows;
using TaskApp.App.Shell;
using TaskApp.Ui.Settings;
using TaskApp.Ui.Sync;

namespace TaskApp.App.Tests;

/// <summary>Pausing or resuming mail saves settings.json: a hand edit made just before must survive it.</summary>
public class ReadingPauseSaveTests
{
    private static readonly DateTimeOffset Stored = new(2099, 1, 2, 8, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(false)]
    [InlineData(true)] // the file still says "paused" while the owner resumes
    public void A_fresh_hand_edit_is_kept_and_the_owners_click_wins(bool resume) => WpfHost.Run(() =>
    {
        WpfHost.AppResources();
        var app = (App)Application.Current;
        var dir = Directory.CreateTempSubdirectory("taskapp-tests-").FullName;
        var store = new SettingsStore(Path.Combine(dir, "settings.json")); // never the owner's file
        string[] names = ["_settingsStore", "_appSettings", "_settingsStamp", "_reading"];
        var before = names.Select(n => Field(n).GetValue(app)).ToArray();
        var logOff = AppLog.Off;
        AppLog.Off = true;
        try
        {
            var start = new AppSettings { WaitingDefaultApplied = true, ReadingPausedUntil = resume ? Stored : null };
            store.Save(start);
            Field("_settingsStore").SetValue(app, store);
            Field("_appSettings").SetValue(app, start);
            Field("_settingsStamp").SetValue(app, File.GetLastWriteTimeUtc(store.Path));
            var paused = new List<bool>();
            var reading = new ReadingViewModel(TimeProvider.System, paused.Add, app.SaveReadingPause, (_, _) => null!);
            reading.Apply(start.ReadingPausedUntil);
            Field("_reading").SetValue(app, reading);
            paused.Clear();

            store.Save(start with { OwnerName = "Alex Rivera" }); // the hand edit
            File.SetLastWriteTimeUtc(store.Path, DateTime.UtcNow.AddMinutes(1));
            if (resume) reading.Resume(); else reading.Pause(PauseLength.UntilResumed);

            var until = resume ? (DateTimeOffset?)null : ReadingViewModel.UntilResumed;
            var saved = store.Load().Settings;
            Assert.Equal(("Alex Rivera", until), (saved.OwnerName, saved.ReadingPausedUntil));
            Assert.Equal(!resume, reading.IsPaused); // taking the edit in did not undo the click
            Assert.Equal([!resume], paused);
        }
        finally
        {
            for (var i = 0; i < names.Length; i++) Field(names[i]).SetValue(app, before[i]);
            AppLog.Off = logOff;
            Directory.Delete(dir, recursive: true);
        }
        return 0;
    });

    private static FieldInfo Field(string name) =>
        typeof(App).GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)
        ?? throw new InvalidOperationException($"App.{name} is gone; update this test.");
}

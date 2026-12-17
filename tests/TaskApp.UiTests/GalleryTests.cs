using System.Diagnostics;
using System.Globalization;
using System.Text;
using FlaUI.Core.AutomationElements;
using FlaUI.Core.Capturing;
using FlaUI.Core.Input;
using FlaUI.Core.WindowsAPI;
using static TaskApp.UiTests.TaskSession;

namespace TaskApp.UiTests;

/// <summary>
/// Whole app: a screenshot of the main screens, light and dark, and <c>artifacts/test-windows/gallery/index.html</c>, one page
/// that sets each next to its mock from <c>docs/ui</c> (same-name file there, where one exists) to be compared by eye. The mocks
/// are drawn with other data, so words differ; layout, spacing and colour are what to look at. Dark and light come from
/// <c>TASK_THEME</c>, so the owner's Windows setting is not touched. The screenshots are of the screen, so anything on top of
/// Task shows too: run on a quiet desktop. It fails only when a screen can't be reached, not on how it looks.
/// </summary>
[Trait("Tier", "UI")]
public class GalleryTests
{
    private static readonly string[] Themes = ["light", "dark"];

    // Screen name, the docs/ui mock it is compared with (none: the mocks have no such screen).
    private static readonly (string Name, string? Mock)[] Screens =
    [
        ("now-sort", "nowempty"), ("triage", "triage"), ("now-card", "now"), ("all-tasks", "alltasks"), ("end-of-day", "eod"),
        ("settings-general", "settings"), ("settings-shortcuts", "settingsshortcuts"), ("settings-you", "settingsyou"),
        ("settings-mail-data", "settingsdata"), ("quick-capture", "capture"), ("meeting-prompt", "meeting"),
    ];

    private static string Folder => Path.Combine(ResultsFolder, "gallery");

    [UiFact]
    public void Every_main_screen_in_both_themes_is_captured_into_one_gallery_page()
    {
        if (Directory.Exists(Folder)) Directory.Delete(Folder, recursive: true);
        var scale = 0;
        foreach (var theme in Themes)
        {
            using var session = new TaskSession { Theme = theme, Now = "2026-12-09T09:00:00" };
            try { scale = Walk(session, theme); }
            catch
            {
                session.SaveEvidence($"{nameof(Every_main_screen_in_both_themes_is_captured_into_one_gallery_page)}-{theme}");
                throw;
            }
        }
        WritePage(scale);
    }

    private static int Walk(TaskSession session, string theme)
    {
        Directory.CreateDirectory(Path.Combine(Folder, theme));
        session.WriteHotkeys();
        session.WriteAsks("Plan the team offsite", "Order new badges", "Reply to the auditor");
        var task = session.Launch();
        var main = session.WaitForActiveMainWindow(task);
        var scale = Native.ScalePercent(main.Properties.NativeWindowHandle.Value);
        var shots = 0;
        void Shot(string name, AutomationElement window)
        {
            Thread.Sleep(400); // a card that has just appeared finishes its fade
            using var image = Capture.Element(window);
            image.ToFile(Path.Combine(Folder, theme, $"{Screens[shots].Name}.png"));
            Assert.Equal(Screens[shots].Name, name);
            shots++;
        }

        session.WaitForText(task, "Sort 3 new things", TimeSpan.FromSeconds(60));
        Shot("now-sort", main);
        session.Click(task, "Now.Sort");
        session.WaitForText(task, "1 of 3");
        Shot("triage", main);
        session.KeepAllInTriage(task, 3);
        Shot("now-card", main);
        session.Click(task, "Now.AllTasks");
        session.WaitForElement(task, "AllTasks.Back");
        Shot("all-tasks", main);
        session.Click(task, "AllTasks.Back");
        session.OpenTrayMenu(task, "Tray.EndOfDay").AsMenuItem().Invoke();
        session.WaitForElement(task, "Plan.Back");
        Shot("end-of-day", main);
        session.Click(task, "Plan.Back");

        session.OpenTrayMenu(task, "Tray.Settings").AsMenuItem().Invoke();
        var settings = session.WaitForWindow(task, "SettingsWindow");
        foreach (var tab in new[] { "General", "Categories", "Shortcuts", "You", "Mail", "ModelData", "UpdatesSetup" })
        {
            session.WaitForElement(task, $"Settings.Tab.{tab}").AsTabItem().Select();
            var slug = tab switch { "ModelData" => "model-data", "UpdatesSetup" => "updates-setup", _ => tab.ToLowerInvariant() };
            Shot("settings-" + slug, settings);
        }
        session.RequireForeground(task, "SettingsWindow");
        Keyboard.Type(VirtualKeyShort.ESCAPE);
        WaitUntil(() => session.Window(task, "SettingsWindow") is null, "Esc to close Settings");

        PressHotkey(task, QuickHotkey);
        Shot("quick-capture", session.WaitForWindow(task, "QuickCaptureWindow"));
        Keyboard.Type(VirtualKeyShort.ESCAPE);

        // Written last: the prompt appears on the next 30 s check, and would take the quick-capture key and show in every shot before it.
        session.WriteCalendar(Meeting("m-1", "Vendor sync"));
        Shot("meeting-prompt", WaitFor(() => session.Window(task, "MeetingPromptWindow"), "the meeting prompt", TimeSpan.FromSeconds(75)));
        session.Quit(task);
        return scale;
    }

    private static void WritePage(int scale)
    {
        var docs = Path.Combine(Path.GetDirectoryName(ResultsFolder)!, "..", "docs", "ui");
        var page = new StringBuilder($$"""
            <!doctype html><meta charset="utf-8"><title>Task screens, light and dark</title>
            <style>body{font:14px system-ui;margin:24px;background:#fafafa}h2{margin:32px 0 8px}img{max-width:100%;border:1px solid #ccc}
            table{border-collapse:collapse}td{vertical-align:top;padding:6px}th{text-align:left;padding:6px;color:#555}</style>
            <h1>Task screens, light and dark</h1>
            <p>{{DateTime.Now.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)}}, display scale {{scale}} %. Left: this build. Right: the mock in docs/ui
            (other data, so words differ; compare layout, spacing and colour).</p>
            """);
        foreach (var (name, mock) in Screens)
        {
            page.Append($"<h2>{name}</h2><table><tr><th>Light, built</th><th>Light, mock</th><th>Dark, built</th><th>Dark, mock</th></tr><tr>");
            foreach (var theme in Themes)
            {
                page.Append($"<td><img src=\"{theme}/{name}.png\"></td><td>");
                var file = mock is null ? null : Path.GetFullPath(Path.Combine(docs, $"{mock}-{theme}.png"));
                page.Append(file is not null && File.Exists(file) ? $"<img src=\"{new Uri(file).AbsoluteUri}\">" : "no mock for this screen");
                page.Append("</td>");
            }
            page.Append("</tr></table>");
        }
        File.WriteAllText(Path.Combine(Folder, "index.html"), page.ToString());
    }
}

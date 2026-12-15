using System.IO;
using TaskApp.Ui.Settings;

namespace TaskApp.Ui.Tests;

/// <summary>"Also read subfolders of my Inbox" and its skip list on Mail &amp; data.</summary>
public sealed class SubfolderSettingsTests : IDisposable
{
    private sealed class NoHotkeys : IHotkeyRegistrar
    {
        public HotkeyRefusal? TryApply(HotkeySlot slot, string hotkey) => null;
        public string? ProblemWith(HotkeySlot slot) => null;
    }

    private readonly ManualTimers _timers = new();
    private readonly List<AppSettings> _saved = [], _applied = [];
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "task-subfolder-settings-" + Guid.NewGuid().ToString("N"));

    public void Dispose() { try { Directory.Delete(_dir, true); } catch (IOException) { } }

    private static readonly SkippedFolder News = new("id-news", "Newsletters");
    private static readonly SkippedFolder Alpha = new("id-alpha", "Projects/Alpha");
    private static readonly SkippedFolder Projects = new("id-projects", "Projects");

    private SettingsViewModel Create(AppSettings? settings = null, Func<SubfolderView?>? subfolders = null)
    {
        var vm = new SettingsViewModel(settings ?? new AppSettings(), Path.Combine(_dir, "settings.json"), new NoHotkeys(),
            _saved.Add, _ => { }, _timers, findModel: _ => Task.FromResult<string?>(null), subfolders: subfolders);
        vm.Applied += _applied.Add;
        return vm;
    }

    [Fact]
    public void A_settings_file_without_the_fields_loads_with_subfolders_on_and_nothing_skipped()
    {
        Directory.CreateDirectory(_dir);
        var path = Path.Combine(_dir, "settings.json");
        File.WriteAllText(path, "{ \"QuickCaptureHotkey\": \"Ctrl+Shift+K\", \"OwnerName\": \"Alex Rivera\" }");

        var loaded = new SettingsStore(path).Load().Settings;

        Assert.True(loaded.ReadSubfolders);
        Assert.Empty(loaded.SkippedFolders);
        Assert.True(Create(loaded).ReadSubfolders);
    }

    [Fact]
    public void The_switch_and_the_skip_list_round_trip_through_the_file()
    {
        var store = new SettingsStore(Path.Combine(_dir, "settings.json"));
        store.Save(new AppSettings { ReadSubfolders = false, SkippedFolders = [News, Alpha] });

        var loaded = store.Load().Settings;

        Assert.False(loaded.ReadSubfolders);
        Assert.Equal([News, Alpha], loaded.SkippedFolders);
    }

    [Fact]
    public void Turning_the_switch_off_saves_and_applies()
    {
        var vm = Create();

        vm.ReadSubfolders = false;

        Assert.False(Assert.Single(_applied).ReadSubfolders);
        _timers.FireDue();
        Assert.False(Assert.Single(_saved).ReadSubfolders);
    }

    [Fact]
    public void The_list_shows_the_folders_Outlook_listed_with_the_skipped_ones_ticked()
    {
        var vm = Create(new AppSettings { SkippedFolders = [News] }, () => new SubfolderView([News, Alpha, Projects], null));

        Assert.Equal(["Newsletters", "Projects", "Projects/Alpha"], vm.Subfolders.Folders.Select(f => f.Path));
        Assert.Equal([true, false, false], vm.Subfolders.Folders.Select(f => f.IsSkipped));
        Assert.Null(vm.Subfolders.Hint);
    }

    [Fact]
    public void Ticking_a_folder_skips_it_with_its_name_and_unticking_takes_it_off()
    {
        var vm = Create(subfolders: () => new SubfolderView([News, Alpha], null));

        vm.Subfolders.Folders.Single(f => f.Id == "id-alpha").IsSkipped = true;
        Assert.Equal([Alpha], _applied.Last().SkippedFolders);

        vm.Subfolders.Folders.Single(f => f.Id == "id-news").IsSkipped = true;
        Assert.Equal([News, Alpha], _applied.Last().SkippedFolders); // by name, so the file reads well

        vm.Subfolders.Folders.Single(f => f.Id == "id-alpha").IsSkipped = false;
        Assert.Equal([News], _applied.Last().SkippedFolders);
        _timers.FireDue();
        Assert.Equal([News], _saved.Last().SkippedFolders);
    }

    [Fact]
    public void With_Outlook_closed_the_saved_skip_list_still_shows_and_can_be_unticked()
    {
        var vm = Create(new AppSettings { SkippedFolders = [News, Alpha] }, () => null);

        Assert.Equal(new[] { News.Path, Alpha.Path }.Order(StringComparer.Ordinal), vm.Subfolders.Folders.Select(f => f.Path));
        Assert.Equal(SubfoldersViewModel.OnlySkippedText, vm.Subfolders.Hint);

        vm.Subfolders.Folders[0].IsSkipped = false; // Newsletters
        Assert.Equal([Alpha], _applied.Last().SkippedFolders);
        Assert.Equal(2, vm.Subfolders.Folders.Count); // stays, unticked, so it can be ticked again
    }

    [Fact]
    public void An_empty_list_says_why()
    {
        Assert.Equal(SubfoldersViewModel.NoListedText, Create(subfolders: () => null).Subfolders.Hint);
        Assert.Equal(SubfoldersViewModel.NoFoldersText, Create(subfolders: () => new SubfolderView([], null)).Subfolders.Hint);
    }

    [Fact]
    public void A_source_that_throws_shows_what_is_saved()
    {
        var vm = Create(new AppSettings { SkippedFolders = [News] }, () => throw new InvalidOperationException("boom"));

        Assert.Equal([News.Path], vm.Subfolders.Folders.Select(f => f.Path));
    }

    [Fact]
    public void Opening_the_tab_reads_the_listing_again()
    {
        SubfolderView? view = null;
        var vm = Create(subfolders: () => view);
        Assert.Empty(vm.Subfolders.Folders);

        view = new SubfolderView([News], null);
        vm.SelectedTab = SettingsTab.MailAndData;

        Assert.Equal([News.Path], vm.Subfolders.Folders.Select(f => f.Path));
    }

    [Fact]
    public void The_status_note_shows_only_while_subfolders_are_on()
    {
        var vm = Create(subfolders: () => new SubfolderView([News], "Outlook read of Inbox subfolders: couldn't read 1 subfolder."));
        var raised = new List<string?>();
        vm.Subfolders.PropertyChanged += (_, e) => raised.Add(e.PropertyName);

        Assert.Equal("Outlook read of Inbox subfolders: couldn't read 1 subfolder.", vm.Subfolders.Note);
        vm.ReadSubfolders = false;

        Assert.Null(vm.Subfolders.Note);
        Assert.Contains(nameof(SubfoldersViewModel.Note), raised);
    }

    [Fact]
    public void A_change_made_in_the_file_while_the_window_is_open_reaches_the_switch_and_the_list()
    {
        var vm = Create(subfolders: () => new SubfolderView([News, Alpha], null));

        vm.Reload(new AppSettings { ReadSubfolders = false, SkippedFolders = [Alpha] });

        Assert.False(vm.ReadSubfolders);
        Assert.Equal([false, true], vm.Subfolders.Folders.Select(f => f.IsSkipped)); // Newsletters, Projects/Alpha
        Assert.Equal([Alpha], _applied.Last().SkippedFolders);
    }

    [Fact]
    public void My_unsaved_skip_list_wins_over_the_file_in_a_reload()
    {
        var vm = Create(subfolders: () => new SubfolderView([News, Alpha], null));
        vm.Subfolders.Folders.Single(f => f.Id == "id-news").IsSkipped = true;

        vm.Reload(new AppSettings { OwnerName = "Alex Rivera" }); // the file changed something else

        Assert.Equal([News], vm.Current.SkippedFolders);
        Assert.Equal("Alex Rivera", vm.Current.OwnerName);
    }

    [Fact]
    public void Reloading_the_same_skip_list_is_not_a_change()
    {
        var vm = Create(new AppSettings { SkippedFolders = [News] }, () => new SubfolderView([News], null));
        var before = _applied.Count;

        vm.Reload(new AppSettings { SkippedFolders = [new SkippedFolder("id-news", "Newsletters")] });

        Assert.Equal(before, _applied.Count);
    }

    [Fact]
    public void A_hand_edited_file_with_a_null_skip_list_or_entries_without_an_id_loads_clean()
    {
        Directory.CreateDirectory(_dir);
        var path = Path.Combine(_dir, "settings.json");
        var store = new SettingsStore(path);

        File.WriteAllText(path, "{ \"SkippedFolders\": null }");
        Assert.Empty(store.Load().Settings.SkippedFolders);

        File.WriteAllText(path, "{ \"SkippedFolders\": [ null, { \"Path\": \"No id\" }, { \"Id\": \"\", \"Path\": \"Empty\" }, { \"Id\": \"id-news\" }, { \"Id\": \"id-news\", \"Path\": \"Again\" } ] }");
        var loaded = store.Load().Settings;

        Assert.Equal([new SkippedFolder("id-news", "(unnamed folder)")], loaded.SkippedFolders);
        Assert.Equal("(unnamed folder)", Create(loaded).Subfolders.Folders.Single().Path); // and the window builds
    }

    [Fact]
    public void A_skipped_folder_the_listing_lacks_shows_as_not_found_and_switching_it_off_removes_it()
    {
        var gone = new SkippedFolder("id-dead", "Old project");
        var vm = Create(new AppSettings { SkippedFolders = [gone] }, () => new SubfolderView([News], null));

        var row = vm.Subfolders.Folders.Single(f => f.Id == "id-dead");
        Assert.True(row.NotFound);
        Assert.Equal("Old project (not found)", row.Display);
        Assert.True(row.IsSkipped);

        row.IsSkipped = false;

        Assert.DoesNotContain(vm.Subfolders.Folders, f => f.Id == "id-dead");
        Assert.Empty(_applied.Last().SkippedFolders);
    }

    [Fact]
    public void Nothing_is_not_found_without_a_listing()
    {
        var vm = Create(new AppSettings { SkippedFolders = [News] }, () => null);

        Assert.False(vm.Subfolders.Folders.Single().NotFound);
    }

    [Fact]
    public void A_folder_made_again_under_a_skipped_path_takes_over_the_skip_when_the_tab_opens()
    {
        var made = new SkippedFolder("id-news-2", "Newsletters"); // deleted and created again: a new entry id
        var vm = Create(new AppSettings { SkippedFolders = [News] }, () => new SubfolderView([made, Alpha], null));

        vm.SelectedTab = SettingsTab.MailAndData;

        Assert.Equal([made], _applied.Last().SkippedFolders); // read as skipped under its new id, so it isn't read
        var rows = vm.Subfolders.Folders;
        Assert.Equal(["id-news-2", "id-alpha"], rows.Select(f => f.Id)); // one row for the name, not two
        Assert.True(rows[0].IsSkipped);
        Assert.False(rows[0].NotFound);
    }

    [Fact]
    public void A_rebuilt_profile_moves_the_whole_skip_list_to_the_new_ids_by_path()
    {
        // The same folders with other ids.
        var view = new SubfolderView([new("n-1", "Newsletters"), new("a-1", "Projects/Alpha"), new("r-1", "Receipts")], null);
        var vm = Create(new AppSettings { SkippedFolders = [Alpha, News] }, () => view);

        vm.SelectedTab = SettingsTab.MailAndData;

        Assert.Equal(["a-1", "n-1"], _applied.Last().SkippedFolders.Select(f => f.Id).Order(StringComparer.Ordinal));
        Assert.Equal([true, true, false], vm.Subfolders.Folders.Select(f => f.IsSkipped)); // Newsletters, Projects/Alpha, Receipts
        Assert.All(vm.Subfolders.Folders, f => Assert.False(f.NotFound));
    }

    [Fact]
    public void A_skipped_folder_under_a_skipped_one_is_not_reported_missing()
    {
        // The lister doesn't walk a skipped subtree but resolves each skipped id by itself, so Alpha is listed.
        var vm = Create(new AppSettings { SkippedFolders = [Projects, Alpha] }, () => new SubfolderView([Projects, Alpha], null));

        Assert.All(vm.Subfolders.Folders, f => Assert.False(f.NotFound));
    }

    [Fact]
    public void A_skipped_folder_moved_under_another_skipped_one_still_resolves_at_its_new_path()
    {
        // Newsletters moved under Archive: not walked, but listed by its id with its current path.
        var archive = new SkippedFolder("id-archive", "Archive");
        var moved = new SkippedFolder("id-news", "Archive/Newsletters");
        var vm = Create(new AppSettings { SkippedFolders = [archive, News] }, () => new SubfolderView([archive, moved], null));

        var row = vm.Subfolders.Folders.Single(f => f.Id == "id-news");

        Assert.False(row.NotFound);
        Assert.True(row.IsSkipped);
        Assert.Equal("Archive/Newsletters (skipped with Archive)", row.Display);
    }

    [Fact]
    public void Folders_under_a_skipped_one_say_so_and_cant_be_switched_on()
    {
        var vm = Create(subfolders: () => new SubfolderView([Projects, Alpha, News], null));
        var rows = vm.Subfolders.Folders;
        var alpha = rows.Single(f => f.Id == "id-alpha");
        Assert.Equal("Projects/Alpha", alpha.Display);
        Assert.True(alpha.IsEnabled);

        rows.Single(f => f.Id == "id-projects").IsSkipped = true;

        Assert.Equal("Projects/Alpha (skipped with Projects)", alpha.Display);
        Assert.False(alpha.IsEnabled);
        Assert.Equal("Projects (not read)", rows.Single(f => f.Id == "id-projects").Display);
        Assert.Equal("Newsletters", rows.Single(f => f.Id == "id-news").Display);
        Assert.Null(rows.Single(f => f.Id == "id-news").SkippedWith);

        rows.Single(f => f.Id == "id-projects").IsSkipped = false;
        Assert.Null(alpha.SkippedWith);
        Assert.True(alpha.IsEnabled);
    }

    [Fact]
    public void A_listing_that_was_cut_decides_nothing_about_a_folder_being_gone_or_moved()
    {
        var made = new SkippedFolder("id-news-2", "Newsletters");
        var vm = Create(new AppSettings { SkippedFolders = [News] }, () => new SubfolderView([made], null, Complete: false));

        vm.SelectedTab = SettingsTab.MailAndData;

        Assert.Empty(_applied); // not moved to the folder of the same name
        var row = vm.Subfolders.Folders.Single(f => f.Id == "id-news");
        Assert.False(row.NotFound); // and not called missing: the folder may be past the cut
        Assert.True(row.IsSkipped);
    }

    [Fact]
    public void A_folder_moved_under_a_skipped_one_is_not_swapped_for_a_new_folder_of_the_same_name()
    {
        // Archive and Newsletters are skipped; Newsletters is moved under Archive (same id, listed by id) and a new
        // Newsletters is made to be read.
        var archive = new SkippedFolder("id-archive", "Archive");
        var moved = new SkippedFolder("id-news", "Archive/Newsletters");
        var fresh = new SkippedFolder("id-news-2", "Newsletters");
        var vm = Create(new AppSettings { SkippedFolders = [archive, News] }, () => new SubfolderView([archive, moved, fresh], null));

        vm.SelectedTab = SettingsTab.MailAndData;

        Assert.Equal(["id-archive", "id-news"], _applied.Last().SkippedFolders.Select(f => f.Id)); // the skip stays on the moved folder (its path is refreshed)
        Assert.Equal("Archive/Newsletters", _applied.Last().SkippedFolders.Last().Path);
        Assert.False(vm.Subfolders.Folders.Single(f => f.Id == "id-news-2").IsSkipped); // so the new one is read
    }

    [Fact]
    public void A_dead_entry_is_re_pointed_even_while_another_skipped_folder_is_listed()
    {
        // Newsletters was deleted and made again while Archive (skipped, listed) stays: the old guard held this back.
        var archive = new SkippedFolder("id-archive", "Archive");
        var made = new SkippedFolder("id-news-2", "Newsletters");
        var vm = Create(new AppSettings { SkippedFolders = [archive, News] }, () => new SubfolderView([archive, made], null));

        vm.SelectedTab = SettingsTab.MailAndData;

        Assert.Equal(["id-archive", "id-news-2"], _applied.Last().SkippedFolders.Select(f => f.Id).Order(StringComparer.Ordinal));
        Assert.All(vm.Subfolders.Folders, f => Assert.False(f.NotFound));
    }

    [Fact]
    public void A_missing_folder_under_a_skipped_one_is_called_gone_when_the_listing_lacks_it()
    {
        var archive = new SkippedFolder("id-archive", "Archive");
        var oldOne = new SkippedFolder("id-old", "Archive/Old");
        var vm = Create(new AppSettings { SkippedFolders = [archive, oldOne] }, () => new SubfolderView([archive], null));

        Assert.True(vm.Subfolders.Folders.Single(f => f.Id == "id-old").NotFound);
    }

    [Fact]
    public void A_moved_skipped_folders_path_is_refreshed_so_a_stale_path_cant_pick_a_new_folder_later()
    {
        // N1 "Newsletters" is dragged under the skipped Archive: same id, new path, found by id.
        var archive = new SkippedFolder("id-archive", "Archive");
        var under = new SkippedFolder("id-news", "Archive/Newsletters");
        var refreshed = SkipRepoint.Apply([archive, News], [archive, under], complete: true);
        Assert.Equal([archive, under], refreshed); // saved when only the path changed
        Assert.Equal([archive, under], SkipRepoint.Apply([archive, News], [archive, under], complete: false)); // a cut listing still knows live paths
        Assert.Null(SkipRepoint.Apply(refreshed!, [archive, under], complete: true)); // then quiet

        // Archive (with N1) is deleted and a new top-level "Newsletters" made: the new folder is not N1.
        var fresh = new SkippedFolder("id-news-2", "Newsletters");
        Assert.Null(SkipRepoint.Apply(refreshed!, [fresh], complete: true)); // so it stays read
        Assert.Equal(["id-archive", "id-news"], refreshed!.Select(f => f.Id)); // dead ids stay in the list
    }

    [Fact]
    public void The_re_point_is_the_same_where_the_walk_runs_and_when_the_tab_opens()
    {
        var archive = new SkippedFolder("id-archive", "Archive");
        var made = new SkippedFolder("id-news-2", "Newsletters");

        Assert.Equal([archive, made], SkipRepoint.Apply([archive, News], [archive, made], complete: true));
        Assert.Null(SkipRepoint.Apply([archive, News], [archive, made], complete: false)); // a cut listing says nothing is gone
        Assert.Null(SkipRepoint.Apply([archive, News], [archive, News], complete: true)); // nothing dead
        Assert.Null(SkipRepoint.Apply([News], [new("id-x", "Other")], complete: true)); // no folder of that path to move to
        Assert.Null(SkipRepoint.Apply([News], [new("id-n1", "Newsletters"), new("id-n2", "Newsletters")], complete: true)); // two of that path: not guessed
    }

    [Fact]
    public void Two_missing_entries_with_one_path_move_to_one_folder_only_once()
    {
        var a = new SkippedFolder("id-a", "Newsletters");
        var b = new SkippedFolder("id-b", "Newsletters");
        var vm = Create(new AppSettings { SkippedFolders = [a, b] }, () => new SubfolderView([new("id-n", "Newsletters")], null));

        vm.SelectedTab = SettingsTab.MailAndData;

        Assert.Equal(["id-b", "id-n"], _applied.Last().SkippedFolders.Select(f => f.Id).Order(StringComparer.Ordinal));
        Assert.Equal(_applied.Last().SkippedFolders.Count, _applied.Last().SkippedFolders.Select(f => f.Id).Distinct().Count());
    }

    [Fact]
    public void Removing_a_confirmed_Copilot_host_saves_the_rest_and_asks_again_for_that_one()
    {
        var vm = Create(new AppSettings { CopilotTenantHosts = ["acme.sharepoint.com", "acme-my.sharepoint.com"] });
        Assert.Equal(["acme.sharepoint.com", "acme-my.sharepoint.com"], vm.CopilotHosts.Select(h => h.Host));

        vm.RemoveCopilotHost.Execute(vm.CopilotHosts[0]);

        Assert.Equal(["acme-my.sharepoint.com"], vm.CopilotHosts.Select(h => h.Host));
        Assert.Equal(["acme-my.sharepoint.com"], _applied.Last().CopilotTenantHosts);
        Assert.Equal(["acme-my.sharepoint.com"], _saved.Last().CopilotTenantHosts); // saved at once, not on the save delay
        Assert.True(vm.HasCopilotHosts);
        vm.RemoveCopilotHost.Execute(vm.CopilotHosts[0]);
        Assert.False(vm.HasCopilotHosts);
    }

    [Fact]
    public void A_host_the_page_confirmed_after_Settings_opened_shows_after_a_reload_and_a_removal_survives_it()
    {
        var vm = Create(new AppSettings { CopilotTenantHosts = ["acme.sharepoint.com"] });

        vm.Reload(new AppSettings { CopilotTenantHosts = ["acme.sharepoint.com", "acme-my.sharepoint.com"] });
        Assert.Equal(["acme.sharepoint.com", "acme-my.sharepoint.com"], vm.CopilotHosts.Select(h => h.Host));

        vm.RemoveCopilotHost.Execute(vm.CopilotHosts[0]);
        vm.Reload(_saved.Last()); // the file as the removal saved it
        Assert.Equal(["acme-my.sharepoint.com"], vm.CopilotHosts.Select(h => h.Host));
    }
}

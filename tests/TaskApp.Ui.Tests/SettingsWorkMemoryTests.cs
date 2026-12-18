using TaskApp.Core;
using TaskApp.Extraction;
using TaskApp.Ui.Settings;

namespace TaskApp.Ui.Tests;

public sealed class SettingsWorkMemoryTests : IDisposable
{
    private readonly Harness _h = new();
    private readonly MemoryStore _memory;

    public SettingsWorkMemoryTests() => _memory = new MemoryStore(_h.Store, _h.Clock);

    public void Dispose() => _h.Dispose();

    private SettingsViewModel Create(
        AppSettings? settings = null,
        Action<AppSettings>? save = null,
        IWorkProfileDrafter? drafter = null) => new(
        settings ?? new AppSettings(),
        Path.Combine("data", "Task", "settings.json"),
        new NoHotkeys(),
        save ?? (_ => { }),
        _ => { },
        _h.Clock,
        findModel: _ => Task.FromResult<string?>(null),
        core: _h.Core,
        memory: _memory,
        workProfileDrafter: drafter);

    [Fact]
    public async Task Loads_existing_role_and_owner_or_pinned_topics_and_counts_all_notes()
    {
        var task1 = _h.Add("Quarterly budget review");
        var task2 = _h.Add("Weekly status summary");
        _memory.Add(new NoteFields(MemoryKind.Role, Text: "Finance Ops lead — owns monthly close"), MemoryOrigin.Owner);
        _memory.Add(new NoteFields(MemoryKind.Work, Topic: "monthly close"), MemoryOrigin.Owner);
        var pinnedLearned = _memory.Add(
            new NoteFields(MemoryKind.Work, Topic: "vendor approvals"),
            MemoryOrigin.Model,
            [new MemoryEvidence(task1.Id, MemoryAction.Done, _h.Clock.GetUtcNow())]);
        _memory.SetPinned(pinnedLearned.Id!.Value, true);
        _memory.Add(
            new NoteFields(MemoryKind.Work, Topic: "unpinned learned"),
            MemoryOrigin.Model,
            [new MemoryEvidence(task2.Id, MemoryAction.Done, _h.Clock.GetUtcNow())]);
        _memory.Add(new NoteFields(MemoryKind.NotMine, Topic: "office facilities"), MemoryOrigin.Owner);
        _memory.Add(new NoteFields(MemoryKind.Term, Name: "NGR", Gloss: "Northgate retail"), MemoryOrigin.Owner);

        using var vm = Create();
        await vm.LoadAsync();

        Assert.True(vm.HasWorkMemory);
        Assert.Equal("Finance Ops lead — owns monthly close", vm.MyRole);
        Assert.Equal(["monthly close", "vendor approvals"], vm.UsuallyMine.Select(c => c.Topic));
        Assert.Equal(["office facilities"], vm.UsuallyNotMine.Select(c => c.Topic));
        Assert.Equal(6, vm.TotalMemoryNotes);
        Assert.Equal("Manage all notes (6)…", vm.ManageAllNotesLabel);
    }

    [Fact]
    public async Task MyRole_creates_updates_and_deletes_role_note_in_MemoryStore()
    {
        using var vm = Create();
        await vm.LoadAsync();
        Assert.Equal("", vm.MyRole);
        Assert.Equal(0, vm.TotalMemoryNotes);

        Assert.True(await vm.SaveMyRoleAsync("  Finance Ops lead  "));
        Assert.Equal("Finance Ops lead", vm.MyRole);
        Assert.Equal(1, vm.TotalMemoryNotes);
        var stored = Assert.Single(_memory.List());
        Assert.Equal(MemoryKind.Role, stored.Note.Fields.Kind);
        Assert.Equal("Finance Ops lead", stored.Note.Fields.Text);
        Assert.Equal(MemoryOrigin.Owner, stored.Note.Origin);
        var id = stored.Note.Id;

        Assert.True(await vm.SaveMyRoleAsync("Finance Ops lead — owns monthly close"));
        var updated = Assert.Single(_memory.List());
        Assert.Equal(id, updated.Note.Id);
        Assert.Equal("Finance Ops lead — owns monthly close", updated.Note.Fields.Text);

        Assert.True(await vm.SaveMyRoleAsync("   "));
        Assert.Equal("", vm.MyRole);
        Assert.Equal(0, vm.TotalMemoryNotes);
        Assert.Empty(_memory.List());
    }

    [Fact]
    public async Task UsuallyMine_and_UsuallyNotMine_add_and_remove_chips_round_trip_through_MemoryStore()
    {
        using var vm = Create();
        await vm.LoadAsync();

        vm.NewUsuallyMine = "vendor approvals";
        Assert.True(vm.AddUsuallyMineCommand.CanExecute(null));
        Assert.True(await vm.AddWorkTopicAsync(MemoryKind.Work));
        Assert.Equal("", vm.NewUsuallyMine);
        var mineChip = Assert.Single(vm.UsuallyMine);
        Assert.Equal("vendor approvals", mineChip.Topic);
        Assert.Equal(MemoryKind.Work, mineChip.Kind);

        vm.NewUsuallyNotMine = "holiday rotas";
        Assert.True(vm.AddUsuallyNotMineCommand.CanExecute(null));
        Assert.True(await vm.AddWorkTopicAsync(MemoryKind.NotMine));
        Assert.Equal("", vm.NewUsuallyNotMine);
        var notMineChip = Assert.Single(vm.UsuallyNotMine);
        Assert.Equal("holiday rotas", notMineChip.Topic);
        Assert.Equal(MemoryKind.NotMine, notMineChip.Kind);

        Assert.Equal(2, vm.TotalMemoryNotes);
        Assert.Equal("Manage all notes (2)…", vm.ManageAllNotesLabel);

        // Stop-word-only topic is rejected cleanly with an inline error.
        Assert.False(await vm.AddWorkTopicAsync(MemoryKind.Work, "the and of"));
        Assert.True(vm.HasWorkMemoryError);

        // Removing chips deletes them from MemoryStore and refreshes count.
        Assert.True(await vm.RemoveWorkTopicAsync(mineChip.Id));
        Assert.Empty(vm.UsuallyMine);
        Assert.Single(vm.UsuallyNotMine);
        Assert.Equal(1, vm.TotalMemoryNotes);

        Assert.True(await vm.RemoveWorkTopicAsync(notMineChip.Id));
        Assert.Empty(vm.UsuallyNotMine);
        Assert.Equal(0, vm.TotalMemoryNotes);
        Assert.Empty(_memory.List());
    }

    [Fact]
    public async Task Draft_and_apply_saves_role_and_new_UsuallyMine_chips_without_duplicates()
    {
        _h.Add("Review monthly close numbers");
        _h.Add("Approve vendor invoice");
        _h.Add("Prepare quarterly forecast");
        _memory.Add(new NoteFields(MemoryKind.Role, Text: "Existing role"), MemoryOrigin.Owner);
        _memory.Add(new NoteFields(MemoryKind.Work, Topic: "monthly close"), MemoryOrigin.Owner);

        WorkProfileDraftInput? captured = null;
        var drafter = new FakeWorkProfileDrafter(input =>
        {
            captured = input;
            return new WorkProfileDraftResult(
                WorkProfileDraftStatus.Ok,
                Role: "Finance Ops lead — owns monthly close and vendor approvals",
                Topics: ["monthly close", "vendor approvals", "quarterly forecasts"]);
        });

        using var vm = Create(settings: new AppSettings { OwnerName = "Alex Rivera" }, drafter: drafter);
        await vm.LoadAsync();
        Assert.True(vm.CanShowDraftWorkProfile);

        await vm.DraftWorkProfileAsync();

        // Drafting shows the suggestion card without overwriting existing role or adding chips yet.
        Assert.NotNull(captured);
        Assert.Equal("Alex Rivera", captured!.OwnerName);
        Assert.Equal(3, captured.RecentTaskSummaries.Count);
        Assert.Equal(["monthly close"], captured.ExistingTopics);
        Assert.True(vm.HasWorkProfileDraft);
        Assert.Equal("Existing role", vm.MyRole);
        Assert.Equal(["monthly close"], vm.UsuallyMine.Select(c => c.Topic));

        // Clicking Apply updates Role and adds only new UsuallyMine topics (never NotMine).
        await vm.ApplyWorkProfileDraftAsync();

        Assert.False(vm.HasWorkProfileDraft);
        Assert.Equal("Finance Ops lead — owns monthly close and vendor approvals", vm.MyRole);
        Assert.Equal(
            ["monthly close", "quarterly forecasts", "vendor approvals"],
            vm.UsuallyMine.Select(c => c.Topic).OrderBy(t => t, StringComparer.Ordinal));
        Assert.Empty(vm.UsuallyNotMine);
    }

    [Fact]
    public async Task Draft_dismiss_discards_proposal_without_changing_role_or_memory()
    {
        _h.Add("Task A");
        _h.Add("Task B");
        _h.Add("Task C");
        _memory.Add(new NoteFields(MemoryKind.Role, Text: "My current role"), MemoryOrigin.Owner);

        var drafter = new FakeWorkProfileDrafter(_ => new WorkProfileDraftResult(
            WorkProfileDraftStatus.Ok,
            Role: "Proposed different role",
            Topics: ["budget approvals"]));

        using var vm = Create(drafter: drafter);
        await vm.LoadAsync();

        await vm.DraftWorkProfileAsync();
        Assert.True(vm.HasWorkProfileDraft);

        vm.DismissWorkProfileDraft();

        Assert.False(vm.HasWorkProfileDraft);
        Assert.Null(vm.DraftedRole);
        Assert.Empty(vm.DraftedTopics);
        Assert.Equal("My current role", vm.MyRole);
        Assert.Empty(vm.UsuallyMine);
    }

    [Fact]
    public async Task Draft_unavailable_shows_quiet_note()
    {
        var drafter = new FakeWorkProfileDrafter(_ => new WorkProfileDraftResult(
            WorkProfileDraftStatus.ModelUnavailable,
            Message: WorkProfileDrafter.ModelUnavailableMessage));

        using var vm = Create(drafter: drafter);
        await vm.LoadAsync();

        await vm.DraftWorkProfileAsync();

        Assert.False(vm.HasWorkProfileDraft);
        Assert.Equal(WorkProfileDrafter.ModelUnavailableMessage, vm.WorkProfileDraftNote);
    }

    [Fact]
    public void LearnFromTasks_toggle_persists_to_AppSettings_and_merges_on_reload()
    {
        AppSettings? saved = null;
        using var vm = Create(settings: new AppSettings { LearnFromTasks = false }, save: s => saved = s);

        Assert.False(vm.LearnFromTasks);
        vm.LearnFromTasks = true;
        vm.Flush();

        Assert.NotNull(saved);
        Assert.True(saved!.LearnFromTasks);
        Assert.True(vm.Current.LearnFromTasks);

        // External reload reflects disk value when unchanged locally.
        vm.Reload(saved with { LearnFromTasks = false });
        Assert.False(vm.LearnFromTasks);
    }

    private sealed class FakeWorkProfileDrafter(Func<WorkProfileDraftInput, WorkProfileDraftResult> handler) : IWorkProfileDrafter
    {
        public Task<WorkProfileDraftResult> DraftAsync(WorkProfileDraftInput input, CancellationToken cancellationToken) =>
            Task.FromResult(handler(input));
    }

    private sealed class NoHotkeys : IHotkeyRegistrar
    {
        public HotkeyRefusal? TryApply(HotkeySlot slot, string hotkey) => null;
        public string? ProblemWith(HotkeySlot slot) => null;
    }
}

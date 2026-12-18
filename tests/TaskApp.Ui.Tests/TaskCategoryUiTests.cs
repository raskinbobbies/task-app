using TaskApp.Core;
using TaskApp.Ui;
using TaskApp.Ui.Now;
using TaskApp.Ui.Settings;

namespace TaskApp.Ui.Tests;

public class TaskCategoryUiTests
{
    private static readonly DateTimeOffset Now = new(2025, 12, 10, 10, 0, 0, TimeSpan.Zero);

    private sealed class StubClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => Now;
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
    }

    private sealed class NoHotkeys : IHotkeyRegistrar
    {
        public HotkeyRefusal? TryApply(HotkeySlot slot, string hotkey) => null;
        public string? ProblemWith(HotkeySlot slot) => null;
    }

    private static (TaskStore Store, TaskService Svc, CoreGateway Core) CreateCore()
    {
        var store = TaskStore.InMemory();
        var svc = new TaskService(store, new CoreOptions(), new StubClock());
        return (store, svc, new CoreGateway(svc));
    }

    private static TaskItem SeedActive(TaskStore store, string summary)
    {
        var task = new TaskItem
        {
            Id = Guid.NewGuid(),
            Summary = summary,
            SourceKind = SourceKind.Email,
            SourceIds = [Guid.NewGuid().ToString("N")],
            CreatedAt = Now,
            AskedAt = Now,
            Effort = Effort.Medium,
            State = TaskState.Active,
            LastTouchedAt = Now,
        };
        store.Save(task);
        return task;
    }

    [Fact]
    public async Task AllTasksViewModel_filters_by_category_shows_badge_and_clears_on_delete()
    {
        var (store, svc, core) = CreateCore();
        using var _ = store;
        var fin = svc.AddCategory("Finance");
        var hr = svc.AddCategory("Hiring");
        var t1 = SeedActive(store, "Approve Q1 budget");
        var t2 = SeedActive(store, "Review candidate loop");
        svc.SetCategory(t1.Id, fin.Id);
        svc.SetCategory(t2.Id, hr.Id);

        var vm = new AllTasksViewModel(core, clock: new StubClock());
        await vm.OpenAsync();
        Assert.Equal(2, vm.Rows.Count);
        Assert.Equal("Finance", vm.Rows.Single(r => r.Id == t1.Id).CategoryName);

        await vm.ChooseCategoryAsync(fin.Id);
        Assert.True(vm.IsCategoryFiltered);
        Assert.Equal("Finance", vm.CategoryName);
        Assert.Equal([t1.Id], vm.Rows.Select(r => r.Id).ToArray());

        // Deleting the active category clears the filter cleanly on refresh.
        svc.DeleteCategory(fin.Id);
        await vm.RefreshAsync();
        Assert.False(vm.IsCategoryFiltered);
        Assert.Equal(2, vm.Rows.Count);
        Assert.Null(vm.Rows.Single(r => r.Id == t1.Id).CategoryName);

        // Quick-add from All tasks creates a category and closes the inline strip.
        vm.IsAddingCategory = true;
        vm.NewCategoryName = "Q1 Launch";
        await vm.AddCategoryCommand.ExecuteAsync();
        Assert.False(vm.IsAddingCategory);
        Assert.Contains(vm.Categories, c => c.Name == "Q1 Launch");
    }

    [Fact]
    public async Task TaskDetailViewModel_sets_and_clears_category()
    {
        var (store, svc, core) = CreateCore();
        using var _ = store;
        var fin = svc.AddCategory("Finance");
        var t = SeedActive(store, "Finalize invoice");

        var vm = new TaskDetailViewModel(core, new StubClock());
        await vm.OpenAsync(t.Id);
        Assert.Equal("None", vm.CategoryLabel);
        Assert.Equal("+ Category", vm.CategoryPillText);
        Assert.Equal(2, vm.CategoryChoices.Count);

        await vm.SetCategoryCommand.ExecuteAsync(vm.CategoryChoices[1]);
        Assert.Equal(fin.Id, vm.CategoryId);
        Assert.Equal("Finance", vm.CategoryLabel);
        Assert.Equal("Finance", vm.CategoryPillText);
        Assert.Equal(fin.Id, svc.Get(t.Id)!.CategoryId);

        await vm.SetCategoryCommand.ExecuteAsync(vm.CategoryChoices[0]);
        Assert.Null(vm.CategoryId);
        Assert.Equal("None", vm.CategoryLabel);
        Assert.Equal("+ Category", vm.CategoryPillText);
        Assert.Null(svc.Get(t.Id)!.CategoryId);
    }

    [Fact]
    public async Task TaskDetailViewModel_creates_category_inline_assigns_it_and_syncs_list()
    {
        var (store, svc, core) = CreateCore();
        using var _ = store;
        svc.AddCategory("Finance");
        var t = SeedActive(store, "Prepare Q2 roadmap");

        var list = new AllTasksViewModel(core, clock: new StubClock());
        await list.OpenAsync();
        var vm = new TaskDetailViewModel(core, new StubClock()) { Beside = true };
        vm.UseList(list);
        await vm.OpenAsync(t.Id);

        vm.IsAddingCategory = true;
        Assert.False(vm.AddCategoryCommand.CanExecute(null));

        // Duplicate name shows inline error and keeps the strip open.
        vm.NewCategoryName = "finance";
        Assert.True(vm.AddCategoryCommand.CanExecute(null));
        await vm.AddCategoryCommand.ExecuteAsync();
        Assert.True(vm.IsAddingCategory);
        Assert.True(vm.HasCategoryError);
        Assert.Null(svc.Get(t.Id)!.CategoryId);

        // Valid new name creates the category, assigns it to the task, refreshes choices, and syncs AllTasksViewModel.
        vm.NewCategoryName = "Product";
        Assert.False(vm.HasCategoryError);
        await vm.AddCategoryCommand.ExecuteAsync();
        Assert.False(vm.IsAddingCategory);
        Assert.Equal(string.Empty, vm.NewCategoryName);
        Assert.Equal("Product", vm.CategoryLabel);
        Assert.Equal("Product", vm.CategoryPillText);
        Assert.Contains(vm.CategoryChoices, c => c.Label == "Product" && c.IsCurrent);
        var saved = svc.Get(t.Id)!;
        Assert.NotNull(saved.CategoryId);
        Assert.Equal(saved.CategoryId, vm.CategoryId);
        Assert.Contains(list.Categories, c => c.Name == "Product");
        Assert.Equal("Product", list.Rows.Single(r => r.Id == t.Id).CategoryName);
    }

    [Fact]
    public async Task SettingsViewModel_adds_renames_and_deletes_categories()
    {
        var (store, svc, core) = CreateCore();
        using var _ = store;
        var t = SeedActive(store, "Draft offer letter");
        using var vm = new SettingsViewModel(new AppSettings(), "settings.json", new NoHotkeys(),
            _ => { }, _ => { }, new StubClock(), core: core);

        Assert.True(vm.ShowCategories);
        vm.NewCategoryName = "Hiring";
        Assert.True(await vm.AddCategoryAsync());
        Assert.Equal(string.Empty, vm.NewCategoryName);
        var row = Assert.Single(vm.Categories);
        Assert.Equal("Hiring", row.Name);

        // Duplicate rejected with an error message.
        Assert.False(await vm.AddCategoryAsync("hiring"));
        Assert.True(vm.HasCategoryError);

        svc.SetCategory(t.Id, row.Id);
        Assert.True(await vm.RenameCategoryAsync(row.Id, "Recruiting"));
        Assert.Equal("Recruiting", Assert.Single(vm.Categories).Name);

        Assert.True(await vm.DeleteCategoryAsync(row.Id));
        Assert.Empty(vm.Categories);
        Assert.Null(svc.Get(t.Id)!.CategoryId);
    }
}

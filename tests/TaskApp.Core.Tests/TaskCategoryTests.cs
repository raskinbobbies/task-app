using System.Reflection;
using Microsoft.Data.Sqlite;
using TaskApp.Core;

namespace TaskApp.Core.Tests;

public class TaskCategoryTests
{
    private static readonly DateTimeOffset Now = new(2025, 12, 10, 10, 0, 0, TimeSpan.Zero);

    private static string[] MigrationSteps() =>
        (string[])typeof(TaskStore).GetField("Migrations", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;

    [Fact]
    public void Migrating_v16_to_v17_preserves_tasks_and_enables_categories()
    {
        var path = Path.Combine(Path.GetTempPath(), $"taskapp-cat-{Guid.NewGuid():N}.db");
        var oldId = "11111111-1111-1111-1111-111111111111";
        try
        {
            using (var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString()))
            {
                db.Open();
                using var cmd = db.CreateCommand();
                cmd.CommandText = string.Join('\n', MigrationSteps().Take(16)) + $"""
                    INSERT INTO tasks (id, summary, source_kind, created_at, asked_at, effort, state, last_touched_at)
                    VALUES ('{oldId}', 'Existing v16 task', 0, '2025-12-01T08:00:00.0000000+00:00',
                            '2025-12-01T08:00:00.0000000+00:00', 1, 1, '2025-12-01T08:00:00.0000000+00:00');
                    PRAGMA user_version = 16;
                    """;
                cmd.ExecuteNonQuery();
            }

            using var store = TaskStore.Open(path);
            Assert.Equal(TaskStore.LatestVersion, store.SchemaVersion);
            Assert.StartsWith($"schema v16 -> v{TaskStore.LatestVersion} in ", store.MigrationNote);
            Assert.True(File.Exists($"{path}.v16.bak"));

            var existing = store.Get(Guid.Parse(oldId));
            Assert.NotNull(existing);
            Assert.Null(existing!.CategoryId);

            var cat = store.AddCategory("Finance", Now);
            store.SetCategory(existing.Id, cat.Id, Now);
            Assert.Equal(cat.Id, store.Get(existing.Id)!.CategoryId);
        }
        finally
        {
            foreach (var f in Directory.GetFiles(Path.GetTempPath(), Path.GetFileName(path) + "*"))
                try { File.Delete(f); } catch { }
        }
    }

    [Fact]
    public void Category_crud_validates_names_sorts_and_deduplicates_case_insensitively()
    {
        using var store = TaskStore.InMemory();
        var svc = new TaskService(store, new CoreOptions(), new FakeClock(Now));

        Assert.Throws<InvalidOperationException>(() => svc.AddCategory("   "));
        var hiring = svc.AddCategory("  Hiring  ");
        var finance = svc.AddCategory("finance");
        var launch = svc.AddCategory("Q1 Launch");

        Assert.Equal("Hiring", hiring.Name);
        Assert.Throws<InvalidOperationException>(() => svc.AddCategory("FINANCE"));
        Assert.Equal(["finance", "Hiring", "Q1 Launch"], svc.ListCategories().Select(c => c.Name).ToArray());

        // Case-only self-rename is allowed; colliding with another category is rejected.
        var renamed = svc.RenameCategory(finance.Id, "Finance");
        Assert.Equal("Finance", renamed.Name);
        Assert.Throws<InvalidOperationException>(() => svc.RenameCategory(hiring.Id, "finance"));
        Assert.Throws<InvalidOperationException>(() => svc.RenameCategory(launch.Id, " "));
        Assert.Equal(["Finance", "Hiring", "Q1 Launch"], svc.ListCategories().Select(c => c.Name).ToArray());
    }

    [Fact]
    public void SetCategory_tags_and_clears_and_DeleteCategory_nulls_tasks_without_deleting_them()
    {
        using var store = TaskStore.InMemory();
        var svc = new TaskService(store, new CoreOptions(), new FakeClock(Now));
        var fin = svc.AddCategory("Finance");
        var hr = svc.AddCategory("Hiring");

        var t1 = Fx.Task("Send Q1 budget");
        var t2 = Fx.Task("Interview candidate");
        store.Save(t1);
        store.Save(t2);

        var tagged = svc.SetCategory(t1.Id, fin.Id);
        Assert.Equal(fin.Id, tagged.CategoryId);
        svc.SetCategory(t2.Id, hr.Id);

        Assert.Equal([t1.Id], svc.SearchOpen(null, categoryId: fin.Id).Select(h => h.Item.Id).ToArray());
        Assert.Throws<KeyNotFoundException>(() => svc.SetCategory(t1.Id, Guid.NewGuid()));

        // Clearing works explicitly.
        Assert.Null(svc.SetCategory(t2.Id, null).CategoryId);

        // Deleting a category clears category_id on tagged tasks without deleting the tasks.
        Assert.True(svc.DeleteCategory(fin.Id));
        Assert.False(svc.DeleteCategory(fin.Id));
        Assert.Equal([hr.Id], svc.ListCategories().Select(c => c.Id).ToArray());
        var surviving = svc.Get(t1.Id);
        Assert.NotNull(surviving);
        Assert.Null(surviving!.CategoryId);
    }

    [Fact]
    public void TryAssignAutoCategory_is_non_destructive_and_RecentCategorizedExamples_excludes_not_mine()
    {
        using var store = TaskStore.InMemory();
        var clock = new FakeClock(Now);
        var svc = new TaskService(store, new CoreOptions(), clock);
        var fin = svc.AddCategory("Finance");
        var hr = svc.AddCategory("Hiring");

        var open = Fx.Task("Approve invoice");
        var closed = Fx.Task("Old done task") with { State = TaskState.Done, ClosedAt = Now };
        var notMine = Fx.Task("Ignore this");
        store.Save(open);
        store.Save(closed);
        store.Save(notMine);
        svc.SetCategory(notMine.Id, hr.Id);
        svc.NotMine(notMine.Id);

        clock.Advance(TimeSpan.FromMinutes(5));
        Assert.True(svc.TryAssignAutoCategory(open.Id, fin.Id));
        var after = svc.Get(open.Id)!;
        Assert.Equal(fin.Id, after.CategoryId);
        Assert.Equal(open.LastTouchedAt, after.LastTouchedAt);

        Assert.False(svc.TryAssignAutoCategory(open.Id, hr.Id));       // never overwrites
        Assert.False(svc.TryAssignAutoCategory(closed.Id, fin.Id));    // never tags closed
        Assert.False(svc.TryAssignAutoCategory(Guid.NewGuid(), fin.Id));
        Assert.False(svc.TryAssignAutoCategory(open.Id, Guid.NewGuid()));

        var examples = svc.RecentCategorizedExamples(12);
        var only = Assert.Single(examples);
        Assert.Equal(("Approve invoice", "Finance"), (only.Summary, only.CategoryName));
    }
}

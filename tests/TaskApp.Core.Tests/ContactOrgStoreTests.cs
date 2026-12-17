using System.Reflection;
using Microsoft.Data.Sqlite;
using TaskApp.Core;

namespace TaskApp.Core.Tests;

public class ContactOrgStoreTests
{
    [Fact]
    public void V18_contacts_migrate_unchecked_take_org_info_and_get_a_primary_category_from_open_tasks()
    {
        var path = Path.Combine(Path.GetTempPath(), $"taskapp-org19-{Guid.NewGuid():N}.db");
        var (id, at) = (Guid.NewGuid(), new DateTimeOffset(2025, 12, 1, 8, 0, 0, TimeSpan.Zero));
        var steps = (string[])typeof(TaskStore).GetField("Migrations", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
        try
        {
            using (var db = new SqliteConnection($"Data Source={path};Pooling=False"))
            {
                db.Open();
                using var cmd = db.CreateCommand();
                cmd.CommandText = string.Join('\n', steps.Take(18)) +
                    $"INSERT INTO contacts (id, display_name, created_at, updated_at) VALUES ('{id}', 'Sam', '{at:O}', '{at:O}'); PRAGMA user_version = 18;";
                cmd.ExecuteNonQuery();
            }

            using var store = TaskStore.Open(path);
            var contacts = new ContactStore(store);
            var old = contacts.Get(id)!;
            Assert.Null(old.OrgCheckedAt);
            Assert.True(contacts.SetOrgInfo(id, " Finance ", "Analyst", "", "jo@example.test", at));
            Assert.True(contacts.Update(old with { Weight = 2 })); // an ordinary update keeps the org columns
            var read = contacts.Get(id)!;
            Assert.Equal(("Finance", "Analyst", (string?)null, "jo@example.test", (DateTimeOffset?)at),
                (read.Department, read.JobTitle, read.Company, read.ManagerAddress, read.OrgCheckedAt));

            var finance = store.AddCategory("Finance").Id;
            var travel = store.AddCategory("Travel").Id;
            foreach (var (category, state) in new[] { (travel, TaskState.Active), (travel, TaskState.Snoozed), (finance, TaskState.New), (finance, TaskState.Done), (finance, TaskState.Done) })
                store.Save(new TaskItem
                {
                    Id = Guid.NewGuid(), Summary = "Fictional task", SourceKind = SourceKind.TeamsDigest, ContactId = id,
                    CategoryId = category, State = state, CreatedAt = at, AskedAt = at, LastTouchedAt = at,
                });
            Assert.Equal("Travel", Assert.Single(contacts.PrimaryCategories()).Value);
        }
        finally
        {
            foreach (var f in Directory.GetFiles(Path.GetTempPath(), Path.GetFileName(path) + "*")) File.Delete(f);
        }
    }

    [Fact]
    public void V19_contacts_migrate_with_null_memo_and_SetMemo_trims_strips_caps_and_clears()
    {
        var path = Path.Combine(Path.GetTempPath(), $"taskapp-memo20-{Guid.NewGuid():N}.db");
        var (id, at) = (Guid.NewGuid(), new DateTimeOffset(2025, 12, 1, 8, 0, 0, TimeSpan.Zero));
        var steps = (string[])typeof(TaskStore).GetField("Migrations", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
        try
        {
            using (var db = new SqliteConnection($"Data Source={path};Pooling=False"))
            {
                db.Open();
                using var cmd = db.CreateCommand();
                cmd.CommandText = string.Join('\n', steps.Take(19)) +
                    $"INSERT INTO contacts (id, display_name, created_at, updated_at) VALUES ('{id}', 'Sam', '{at:O}', '{at:O}'); PRAGMA user_version = 19;";
                cmd.ExecuteNonQuery();
            }

            using var store = TaskStore.Open(path);
            Assert.Equal(TaskStore.LatestVersion, store.SchemaVersion);
            Assert.StartsWith($"schema v19 -> v{TaskStore.LatestVersion} in ", store.MigrationNote);

            var contacts = new ContactStore(store);
            var old = contacts.Get(id)!;
            Assert.Null(old.Memo);

            // Trims whitespace, collapses newlines/tabs, strips control chars.
            Assert.True(contacts.SetMemo(id, "  Prefers Slack\r\nCC\tfinance\0  "));
            Assert.Equal("Prefers Slack CC finance", contacts.Get(id)!.Memo);

            // Ordinary Update preserves memo.
            Assert.True(contacts.Update(old with { Weight = 2 }));
            Assert.Equal("Prefers Slack CC finance", contacts.Get(id)!.Memo);

            // Caps at 240 chars.
            var longMemo = new string('a', 300);
            Assert.True(contacts.SetMemo(id, longMemo));
            Assert.Equal(240, contacts.Get(id)!.Memo!.Length);

            // Empty/whitespace clears to null.
            Assert.True(contacts.SetMemo(id, "   \r\n\t  "));
            Assert.Null(contacts.Get(id)!.Memo);

            // Missing contact returns false.
            Assert.False(contacts.SetMemo(Guid.NewGuid(), "note"));
        }
        finally
        {
            foreach (var f in Directory.GetFiles(Path.GetTempPath(), Path.GetFileName(path) + "*")) File.Delete(f);
        }
    }
}

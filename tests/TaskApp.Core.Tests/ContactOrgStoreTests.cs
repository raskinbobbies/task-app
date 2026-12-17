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
}

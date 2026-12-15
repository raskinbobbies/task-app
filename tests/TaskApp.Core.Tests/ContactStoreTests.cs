using Microsoft.Data.Sqlite;
using TaskApp.Core;

namespace TaskApp.Core.Tests;

public sealed class ContactStoreTests : IDisposable
{
    private readonly TaskStore _store = TaskStore.InMemory();
    private readonly ContactStore _contacts;

    public ContactStoreTests() => _contacts = new ContactStore(_store);

    public void Dispose() => _store.Dispose();

    private Contact Add(string name = "Sam Lee", bool owner = false)
    {
        var contact = new Contact
        {
            Id = Guid.NewGuid(), DisplayName = name, IsOwner = owner, CreatedAt = Fx.Wed10am, UpdatedAt = Fx.Wed10am,
        };
        _contacts.Add(contact);
        return contact;
    }

    private static ContactKey Key(Contact c, ContactKeyKind kind, string value, ContactKeyOrigin origin = ContactKeyOrigin.Auto) =>
        new(c.Id, kind, value, origin, Fx.Wed10am);

    [Theory]
    [InlineData("Sam Lee", "sam lee")]
    [InlineData("  SAM \t  lee ", "sam lee")]
    [InlineData("Sam Lee", "sam lee")]
    [InlineData("Lee, Sam", "sam lee")]
    [InlineData("Lee,Sam (Contoso)", "sam lee")]
    [InlineData("Sam Lee (Contoso) (External)", "sam lee")]
    [InlineData("Sam (Sammy) Lee", "sam (sammy) lee")]
    [InlineData("(Contoso)", "(contoso)")]
    [InlineData("Sam Lee,", "sam lee,")]
    [InlineData("Lee, Sam, Dr", "lee, sam, dr")]
    [InlineData("S. Lee", "s. lee")]
    [InlineData("   ", null)]
    [InlineData("Jose\u0301 Ruiz", "jos\u00e9 ruiz")]
    [InlineData("JOS\u00c9 Ruiz", "jos\u00e9 ruiz")]
    [InlineData("\uff33\uff41\uff4d \uff08Contoso\uff09", "sam")]
    [InlineData("Sam \ud800", "sam \ud800")]
    public void Normalises_names_and_aliases(string raw, string? expected)
    {
        Assert.Equal(expected, ContactKeys.NormalizeName(raw));
        Assert.Equal(expected, ContactKeys.Normalize(ContactKeyKind.Alias, raw));
    }

    [Theory]
    [InlineData(" Sam.Lee@Contoso.Example ", "sam.lee@contoso.example")]
    [InlineData("SAM.LEE@CONTOSO.EXAMPLE\r\n", "sam.lee@contoso.example")]
    [InlineData("sam.lee+jira@contoso.example", "sam.lee+jira@contoso.example")]
    [InlineData("samlee@contoso.example", "samlee@contoso.example")]
    [InlineData("mailto:Sam.Lee@contoso.example", "sam.lee@contoso.example")]
    [InlineData(" SMTP: sam.lee@contoso.example", "sam.lee@contoso.example")]
    [InlineData("jose\u0301@contoso.example", "jos\u00e9@contoso.example")]
    [InlineData("o'neil@contoso.example", "o'neil@contoso.example")]
    [InlineData("", null)]
    [InlineData("Sam Lee", null)]
    [InlineData("Sam Lee <sam.lee@contoso.example>", null)]
    [InlineData("<sam.lee@contoso.example>", null)]
    [InlineData("/O=CONTOSO/OU=EXCHANGE/CN=SAM@LEE", null)]
    [InlineData("sam lee@contoso.example", null)]
    [InlineData("sam@contoso.example;jo@contoso.example", null)]
    [InlineData("@contoso.example", null)]
    [InlineData("sam.lee@", null)]
    [InlineData("mailto:", null)]
    public void Normalises_addresses_and_refuses_what_is_not_one(string raw, string? expected) =>
        Assert.Equal(expected, ContactKeys.Normalize(ContactKeyKind.Address, raw));

    [Theory]
    [InlineData(ContactKeyKind.Address, "sam.lee@contoso.example", " SAM.LEE@contoso.example ")]
    [InlineData(ContactKeyKind.Alias, "Sammy", "sammy (Contoso)")]
    public void An_address_or_alias_has_one_holder(ContactKeyKind kind, string value, string again)
    {
        var first = Add();
        var second = Add("Jo Park");
        Assert.Null(_contacts.AddKey(Key(first, kind, value)));

        Assert.Equal(first, _contacts.AddKey(Key(second, kind, again)));

        Assert.Empty(_contacts.Keys(second.Id));
        Assert.Equal([first], _contacts.FindByKey(kind, again));
    }

    [Fact]
    public void The_database_itself_refuses_a_second_holder()
    {
        var path = Path.Combine(Path.GetTempPath(), $"taskapp-test-{Guid.NewGuid():N}.db");
        try
        {
            TaskStore.Open(path).Dispose();
            using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
            db.Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = """
                PRAGMA foreign_keys = OFF;
                INSERT INTO contact_keys VALUES ('name', 'sam lee', 'Sam Lee', 'a', 'auto', '');
                INSERT INTO contact_keys VALUES ('name', 'sam lee', 'Sam Lee', 'b', 'auto', '');
                INSERT INTO contact_keys VALUES ('address', 'x@contoso.example', 'x@contoso.example', 'a', 'auto', '');
                """;
            cmd.ExecuteNonQuery();
            cmd.CommandText = "INSERT INTO contact_keys VALUES ('address', 'x@contoso.example', 'x', 'b', 'auto', '');";
            Assert.Throws<SqliteException>(() => cmd.ExecuteNonQuery());
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void A_name_may_have_several_holders_and_an_alias_may_equal_a_name()
    {
        var first = Add();
        var second = Add();
        Assert.Null(_contacts.AddKey(Key(first, ContactKeyKind.Name, "Sam Lee")));
        Assert.Null(_contacts.AddKey(Key(second, ContactKeyKind.Name, "Lee, Sam")));
        Assert.Null(_contacts.AddKey(Key(second, ContactKeyKind.Alias, "Sam Lee")));

        Assert.Equal(2, _contacts.FindByKey(ContactKeyKind.Name, "sam lee").Count);
        Assert.Equal([second], _contacts.FindByKey(ContactKeyKind.Alias, "sam lee"));
        Assert.Empty(_contacts.FindByKey(ContactKeyKind.Address, "sam lee"));
    }

    [Fact]
    public void Adding_a_held_key_again_only_lets_the_owner_replace_it()
    {
        var sam = Add();
        _contacts.AddKey(Key(sam, ContactKeyKind.Name, " Lee, Sam "));
        _contacts.AddKey(Key(sam, ContactKeyKind.Name, "SAM LEE"));
        Assert.Equal(Key(sam, ContactKeyKind.Name, "Lee, Sam"), Assert.Single(_contacts.Keys(sam.Id)));

        _contacts.AddKey(Key(sam, ContactKeyKind.Name, "Sam Lee", ContactKeyOrigin.Owner));
        Assert.Equal(Key(sam, ContactKeyKind.Name, "Sam Lee", ContactKeyOrigin.Owner), Assert.Single(_contacts.Keys(sam.Id)));

        Assert.True(_contacts.RemoveKey(sam.Id, ContactKeyKind.Name, "lee, sam"));
        Assert.False(_contacts.RemoveKey(sam.Id, ContactKeyKind.Name, "lee, sam"));
        Assert.Empty(_contacts.Keys(sam.Id));
    }

    [Fact]
    public void An_address_is_stored_without_its_prefix_and_a_refused_one_not_at_all()
    {
        var sam = Add();
        _contacts.AddKey(Key(sam, ContactKeyKind.Address, " mailto:Sam.Lee@contoso.example "));
        Assert.Equal("Sam.Lee@contoso.example", Assert.Single(_contacts.Keys(sam.Id)).Value);

        const string display = "Sam Lee <sam.lee@contoso.example>";
        Assert.Throws<ArgumentException>(() => _contacts.AddKey(Key(sam, ContactKeyKind.Address, display)));
        Assert.Empty(_contacts.FindByKey(ContactKeyKind.Address, display));
        Assert.False(_contacts.RemoveKey(sam.Id, ContactKeyKind.Address, display));
        Assert.Single(_contacts.Keys(sam.Id));
    }

    [Fact]
    public void Round_trips_and_updates_a_contact()
    {
        var sam = Add();
        Assert.Equal(sam, _contacts.Get(sam.Id));
        Assert.Null(_contacts.Owner());

        var edited = sam with
        {
            DisplayName = "Sam L.", IsOwner = true, Shared = true, Weight = 1.5, Confirmed = true,
            UpdatedAt = Fx.Wed10am.AddDays(1),
        };
        Assert.True(_contacts.Update(edited with { CreatedAt = Fx.Wed10am.AddYears(1) }));

        Assert.Equal(edited, _contacts.Owner());
        Assert.Equal([edited], _contacts.All());
        Assert.False(_contacts.Update(edited with { Id = Guid.NewGuid() }));
    }

    [Fact]
    public void Refuses_a_second_owner_a_blank_name_or_key_and_a_bad_weight()
    {
        var owner = Add("Alex Moreno", owner: true);
        Assert.Throws<InvalidOperationException>(() => Add("Jo Park", owner: true));
        var jo = Add("Jo Park");
        Assert.Throws<InvalidOperationException>(() => _contacts.Update(jo with { IsOwner = true }));
        Assert.Equal(owner, _contacts.Owner());
        Assert.True(_contacts.Update(owner));
        Assert.Throws<ArgumentException>(() => Add("  "));
        var sam = Add();
        foreach (var weight in new[] { 0, -1, double.NaN, double.PositiveInfinity })
            Assert.Throws<ArgumentOutOfRangeException>(() => _contacts.Update(sam with { Weight = weight }));
        Assert.Throws<ArgumentException>(() => _contacts.AddKey(Key(sam, ContactKeyKind.Name, " ")));
        Assert.Throws<ArgumentException>(() => _contacts.MarkNotSame(sam.Id, sam.Id, Fx.Wed10am));
    }

    [Fact]
    public void Delete_removes_keys_and_pairs_and_unlinks_tasks()
    {
        var sam = Add();
        var other = Add();
        var jo = Add("Jo Park");
        _contacts.AddKey(Key(sam, ContactKeyKind.Name, "Sam Lee"));
        _contacts.AddKey(Key(sam, ContactKeyKind.Address, "sam.lee@contoso.example"));
        _contacts.AddKey(Key(other, ContactKeyKind.Name, "Sam Lee"));
        _contacts.MarkNotSame(sam.Id, other.Id, Fx.Wed10am);
        _contacts.MarkNotSame(other.Id, sam.Id, Fx.Wed10am.AddHours(1)); // the same pair
        _contacts.MarkNotSame(jo.Id, sam.Id, Fx.Wed10am);
        _contacts.MarkNotSame(jo.Id, other.Id, Fx.Wed10am);
        Assert.Equal(3, _contacts.NotSame().Count);
        var task = Fx.Task(requester: "Sam Lee") with { ContactId = sam.Id, RequesterAddress = "sam.lee@contoso.example" };
        _store.Save(task);

        Assert.True(_contacts.Delete(sam.Id));
        Assert.False(_contacts.Delete(sam.Id));

        Assert.Null(_contacts.Get(sam.Id));
        Assert.Empty(_contacts.Keys(sam.Id));
        Assert.Empty(_contacts.FindByKey(ContactKeyKind.Address, "sam.lee@contoso.example"));
        Assert.Equal([other], _contacts.FindByKey(ContactKeyKind.Name, "Sam Lee"));
        var pair = Assert.Single(_contacts.NotSame());
        Assert.Equal(new[] { jo.Id, other.Id }.Order(), new[] { pair.A, pair.B }.Order());
        var back = _store.Get(task.Id)!;
        Assert.Null(back.ContactId);
        Assert.Equal("Sam Lee", back.Requester);
        Assert.Equal("sam.lee@contoso.example", back.RequesterAddress);
        Assert.Equal(task.SourceIds, back.SourceIds);
    }

    [Fact]
    public void Joins_the_callers_transaction()
    {
        Assert.Throws<InvalidOperationException>(() => _store.Atomic<bool>(() =>
        {
            var sam = Add();
            _contacts.AddKey(Key(sam, ContactKeyKind.Name, "Sam Lee"));
            _store.Save(Fx.Task() with { ContactId = sam.Id });
            throw new InvalidOperationException("boom");
        }));

        Assert.Empty(_contacts.All());
        Assert.Empty(_store.All(TaskDirection.Owed));
    }

    [Fact]
    public void Saving_an_old_copy_of_a_task_whose_contact_is_gone_clears_the_link()
    {
        var sam = Add();
        var before = Fx.Task() with { ContactId = sam.Id };
        _store.Save(before);
        _contacts.Delete(sam.Id);

        _store.Save(before); // the update path
        var added = Fx.Task() with { ContactId = sam.Id };
        _store.Save(added); // the insert path

        Assert.Null(_store.Get(before.Id)!.ContactId);
        Assert.Null(_store.Get(added.Id)!.ContactId);
    }
}

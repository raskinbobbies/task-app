using TaskApp.Core;
using TaskApp.Ui.Contacts;

namespace TaskApp.Ui.Tests;

public class ContactsViewModelTests : IDisposable
{
    private readonly Harness _h = new();
    private readonly ContactStore _contacts;
    private readonly ContactsViewModel _vm;

    public ContactsViewModelTests()
    {
        _contacts = new ContactStore(_h.Store);
        _vm = new ContactsViewModel(_h.Core, _h.Store, new ContactEditor(_h.Store, _h.Clock));
    }

    public void Dispose() => _h.Dispose();

    private Contact AddContact(string name, string? address = null, bool shared = false, bool owner = false)
    {
        var contact = new Contact
        {
            Id = Guid.NewGuid(), DisplayName = name, Shared = shared, IsOwner = owner,
            CreatedAt = Harness.Wed10am, UpdatedAt = Harness.Wed10am,
        };
        _contacts.Add(contact);
        if (address is not null) Key(contact, ContactKeyKind.Address, address);
        return contact;
    }

    private void Key(Contact c, ContactKeyKind kind, string value, ContactKeyOrigin origin = ContactKeyOrigin.Auto) =>
        _contacts.AddKey(new ContactKey(c.Id, kind, value, origin, Harness.Wed10am));

    private void AddFor(Contact contact, string summary) =>
        _h.Store.Save(_h.Add(summary, requester: contact.DisplayName) with { ContactId = contact.Id });

    private Contact Stored(Contact c) => _contacts.Get(c.Id)!;
    private string[] Values() => _vm.Keys.Select(k => k.Value).ToArray();

    [Fact]
    public async Task An_empty_list_says_so()
    {
        await _vm.OpenListAsync();

        Assert.True(_vm.IsList);
        Assert.True(_vm.IsEmpty);
        Assert.False(_vm.HasStatus);
    }

    [Fact]
    public async Task The_list_puts_You_first_and_tells_namesakes_apart_by_address()
    {
        var work = AddContact("Sam Lee", "sam@example.test");
        var home = AddContact("Sam Lee", "sam@example.org");
        var none = AddContact("Sam Lee");
        Key(AddContact("Robin Vale", "team@example.test", shared: true), ContactKeyKind.Name, "Robin Vale");
        AddContact("Alex Moreau", owner: true);
        AddFor(work, "One");

        await _vm.OpenListAsync();

        Assert.Equal(
            ["You", "Sam Lee · no address", "Sam Lee · sam@example.org", "Sam Lee · sam@example.test", "team@example.test"],
            _vm.Rows.Select(r => r.Name));
        Assert.Equal(["nothing active", "nothing active", "nothing active", "1 active", "shared address · nothing active"],
            _vm.Rows.Select(r => r.Detail));
        Assert.Equal(5, _vm.Rows.Select(r => r.AutomationId).Distinct().Count());
        Assert.Contains(_vm.Rows, r => r.AutomationId == $"Contacts.Row.{home.Id:N}");
        Assert.Contains(_vm.Rows, r => r.Id == none.Id);
    }

    [Fact]
    public void Two_namesakes_without_addresses_are_numbered()
    {
        var at = Harness.Wed10am;
        var first = new Contact { Id = Guid.NewGuid(), DisplayName = "Sam", CreatedAt = at, UpdatedAt = at };
        var second = first with { Id = Guid.NewGuid(), CreatedAt = at.AddDays(1) };

        var names = ContactNames.For([new(second, []), new(first, [])]);

        Assert.Equal("Sam · no address (1)", names[first.Id]);
        Assert.Equal("Sam · no address (2)", names[second.Id]);
    }

    [Fact]
    public async Task One_contact_shows_its_keys_weight_and_active_tasks()
    {
        var sam = AddContact("Sam Rivers", "sam@example.test");
        Key(sam, ContactKeyKind.Name, "Sam Rivers");
        Key(sam, ContactKeyKind.Alias, "Sammy");
        AddFor(sam, "Send the figures");

        await _vm.OpenAsync(sam.Id);

        Assert.True(_vm.IsDetail);
        Assert.Equal("Sam Rivers", _vm.NameText);
        Assert.True(_vm.CanRename);
        Assert.Equal(["sam@example.test", "Sammy", "Sam Rivers"], Values());
        Assert.Equal(["Address", "Alias", "Name on messages"], _vm.Keys.Select(k => k.Caption));
        Assert.Equal("Remove address sam@example.test", _vm.Keys[0].RemoveName);
        Assert.Equal(1, _vm.Weights.Single(w => w.IsSelected).Value);
        Assert.Equal("Send the figures", Assert.Single(_vm.Tasks).Summary);
        Assert.False(_vm.HasNoTasks);
    }

    [Fact]
    public async Task A_contact_with_nothing_says_so()
    {
        await _vm.OpenAsync(AddContact("Priya Nair").Id);

        Assert.True(_vm.HasNoKeys);
        Assert.True(_vm.HasNoTasks);
        Assert.Equal("Nothing active from Priya Nair.", _vm.NoTasksText);
    }

    [Fact]
    public async Task Renaming_saves_and_a_blank_name_is_refused()
    {
        var sam = AddContact("Sam Rivers");
        await _vm.OpenAsync(sam.Id);
        var changed = 0;
        _h.Core.Changed += () => changed++;

        _vm.NameText = "  Samuel Rivers ";
        await _vm.RenameCommand.ExecuteAsync();

        Assert.Equal("Samuel Rivers", Stored(sam).DisplayName);
        Assert.Equal("Samuel Rivers", _vm.Title);
        Assert.Equal(1, changed);

        _vm.NameText = "   ";
        await _vm.RenameCommand.ExecuteAsync();

        Assert.Equal(ContactsViewModel.NeedsNameText, _vm.Status);
        Assert.Equal("Samuel Rivers", _vm.NameText);
        Assert.Equal("Samuel Rivers", Stored(sam).DisplayName);
    }

    [Fact]
    public async Task Going_back_saves_the_name_being_typed_and_a_refresh_does_not_overwrite_it()
    {
        var sam = AddContact("Sam Rivers");
        await _vm.OpenAsync(sam.Id);
        _vm.NameText = "Sam R";
        await _vm.RefreshAsync();
        Assert.Equal("Sam R", _vm.NameText);

        await _vm.BackCommand.ExecuteAsync();

        Assert.True(_vm.IsList);
        Assert.Equal("Sam R", Stored(sam).DisplayName);
        Assert.Equal("Sam R", Assert.Single(_vm.Rows).Name);
    }

    [Fact]
    public async Task An_address_and_an_alias_are_added_and_removed()
    {
        var sam = AddContact("Sam Rivers");
        await _vm.OpenAsync(sam.Id);

        _vm.NewAddress = " sam@example.test ";
        await _vm.AddAddressCommand.ExecuteAsync();
        _vm.NewAlias = "Sammy";
        await _vm.AddAliasCommand.ExecuteAsync();

        Assert.Equal(["sam@example.test", "Sammy"], Values());
        Assert.Equal(("", ""), (_vm.NewAddress, _vm.NewAlias));
        Assert.False(_vm.HasStatus);

        await _vm.RemoveKeyCommand.ExecuteAsync(_vm.Keys[0]);

        Assert.Equal(["Sammy"], Values());
    }

    [Theory]
    [InlineData("", ContactsViewModel.BadAddressText)]
    [InlineData("not an address", ContactsViewModel.BadAddressText)]
    [InlineData("Sam <sam@example.test>", ContactsViewModel.BadAddressText)]
    public async Task A_bad_address_is_refused_and_kept_in_the_box(string typed, string said)
    {
        await _vm.OpenAsync(AddContact("Sam Rivers").Id);
        _vm.NewAddress = typed;

        await _vm.AddAddressCommand.ExecuteAsync();

        Assert.Equal(said, _vm.Status);
        Assert.Equal(typed, _vm.NewAddress);
        Assert.Empty(_vm.Keys);
    }

    [Fact]
    public async Task An_address_another_contact_holds_is_refused_naming_which_one()
    {
        AddContact("Sam Lee", "sam@example.org");
        AddContact("Sam Lee", "sam@example.test");
        var jo = AddContact("Jo Hart");
        await _vm.OpenAsync(jo.Id);

        _vm.NewAddress = "SAM@example.test";
        await _vm.AddAddressCommand.ExecuteAsync();

        Assert.Equal("Already on Sam Lee · sam@example.test.", _vm.Status);
        Assert.Empty(_contacts.Keys(jo.Id));
    }

    [Fact]
    public async Task Removing_what_is_already_gone_says_so()
    {
        var sam = AddContact("Sam Rivers", "sam@example.test");
        await _vm.OpenAsync(sam.Id);
        var row = _vm.Keys[0];
        _contacts.RemoveKey(sam.Id, row.Kind, row.Value);

        await _vm.RemoveKeyCommand.ExecuteAsync(row);

        Assert.Equal(ContactsViewModel.KeyGoneText, _vm.Status);
        Assert.Empty(_vm.Keys);
    }

    [Fact]
    public async Task Shared_is_set_and_cleared()
    {
        var sam = AddContact("Sam Rivers", "sam@example.test");
        Key(sam, ContactKeyKind.Name, "Sam Rivers");
        await _vm.OpenAsync(sam.Id);

        await _vm.ToggleSharedCommand.ExecuteAsync();
        Assert.True(Stored(sam).Shared);
        Assert.True(_vm.IsShared);
        Assert.Equal("sam@example.test", _vm.Title);

        await _vm.ToggleSharedCommand.ExecuteAsync();
        Assert.False(Stored(sam).Shared);
        Assert.False(_vm.IsShared);
    }

    [Fact]
    public async Task A_weight_is_saved_and_shows()
    {
        var sam = AddContact("Sam Rivers");
        await _vm.OpenAsync(sam.Id);

        await _vm.SetWeightCommand.ExecuteAsync(_vm.Weights.Single(w => w.Value == 2));

        Assert.Equal(2, Stored(sam).Weight);
        Assert.Equal(2, _vm.Weights.Single(w => w.IsSelected).Value);
        Assert.Equal("Contacts.Weight.2", _vm.Weights.Single(w => w.Value == 2).AutomationId);
    }

    [Theory]
    [InlineData("rename")]
    [InlineData("address")]
    [InlineData("remove")]
    [InlineData("shared")]
    [InlineData("weight")]
    [InlineData("refresh")]
    public async Task A_contact_that_is_gone_says_so_and_goes_back_to_the_list(string action)
    {
        var sam = AddContact("Sam Rivers", "sam@example.test");
        await _vm.OpenAsync(sam.Id);
        var key = _vm.Keys[0];
        _contacts.Delete(sam.Id);

        _vm.NameText = action == "rename" ? "Samuel" : _vm.NameText;
        _vm.NewAddress = "new@example.test";
        await (action switch
        {
            "rename" => _vm.RenameCommand.ExecuteAsync(),
            "address" => _vm.AddAddressCommand.ExecuteAsync(),
            "remove" => _vm.RemoveKeyCommand.ExecuteAsync(key),
            "shared" => _vm.ToggleSharedCommand.ExecuteAsync(),
            "weight" => _vm.SetWeightCommand.ExecuteAsync(_vm.Weights[3]),
            _ => _vm.RefreshAsync(),
        });

        Assert.Equal(ContactsViewModel.ContactGoneText, _vm.Status);
        Assert.True(_vm.IsList);
        Assert.Empty(_vm.Rows);
    }

    [Fact]
    public async Task The_owner_reads_You_keeps_settings_keys_and_takes_addresses_only()
    {
        var me = AddContact("Alex Moreau", owner: true);
        Key(me, ContactKeyKind.Address, "alex@example.test", ContactKeyOrigin.Owner);
        Key(me, ContactKeyKind.Name, "Alex Moreau", ContactKeyOrigin.Owner);
        await _vm.OpenAsync(me.Id);

        Assert.Equal("You", _vm.Title);
        Assert.True(_vm.IsOwner);
        Assert.False(_vm.CanRename);
        Assert.Equal("Nothing active from you.", _vm.NoTasksText);
        Assert.All(_vm.Keys, k => Assert.False(k.CanRemove));
        Assert.Equal("Address · from Settings", _vm.Keys[0].Caption);

        _vm.NewAddress = "alex@home.example";
        await _vm.AddAddressCommand.ExecuteAsync();
        Assert.False(_vm.HasStatus);
        Assert.True(_vm.Keys.Single(k => k.Value == "alex@home.example").CanRemove);

        // The page offers none of these, but Core's refusal is still shown.
        _vm.NewAlias = "Lex";
        await _vm.AddAliasCommand.ExecuteAsync();
        Assert.Equal(ContactsViewModel.OwnerText, _vm.Status);
        await _vm.RemoveKeyCommand.ExecuteAsync(_vm.Keys.First(k => k.FromSettings));
        Assert.Equal(ContactsViewModel.OwnerText, _vm.Status);
        await _vm.ToggleSharedCommand.ExecuteAsync();
        Assert.Equal(ContactsViewModel.OwnerText, _vm.Status);
        Assert.False(_vm.IsShared);

        var asked = false;
        _vm.OwnerSettingsRequested += () => asked = true;
        await _vm.OwnerSettingsCommand.ExecuteAsync();
        Assert.True(asked);
    }

    private void AddTask(Contact contact, string summary, TaskState state) =>
        _h.Store.Save(_h.Add(summary, state, requester: contact.DisplayName) with
        {
            ContactId = contact.Id,
            SnoozedUntil = state == TaskState.Snoozed ? Harness.Wed10am.AddDays(2) : null,
        });

    [Fact]
    public async Task Counts_and_the_task_list_are_active_tasks_only()
    {
        var sam = AddContact("Sam Rivers");
        AddTask(sam, "Active one", TaskState.Active);
        AddTask(sam, "Finished", TaskState.Done);
        AddTask(sam, "Later", TaskState.Snoozed);
        AddTask(sam, "Not triaged", TaskState.New);

        await _vm.OpenListAsync();
        Assert.Equal("no address · 1 active", _vm.Rows.Single().Detail);

        await _vm.OpenAsync(sam.Id);
        Assert.Equal("Active one", Assert.Single(_vm.Tasks).Summary);
    }

    [Fact]
    public async Task An_alias_another_contact_holds_is_refused_naming_which_one()
    {
        var other = AddContact("Sam Lee", "sam@example.org");
        Key(other, ContactKeyKind.Alias, "Sammy");
        var jo = AddContact("Jo Hart");
        await _vm.OpenAsync(jo.Id);

        _vm.NewAlias = "sammy";
        await _vm.AddAliasCommand.ExecuteAsync();

        Assert.Equal("Already on Sam Lee.", _vm.Status);
        Assert.Empty(_contacts.Keys(jo.Id));
    }

    [Fact]
    public async Task An_address_or_name_the_owner_holds_is_refused_as_theirs()
    {
        var me = AddContact("Alex Moreau", "alex@example.test", owner: true);
        Key(me, ContactKeyKind.Alias, "Lex", ContactKeyOrigin.Owner);
        var jo = AddContact("Jo Hart");
        await _vm.OpenAsync(jo.Id);

        _vm.NewAddress = "Alex@Example.test";
        await _vm.AddAddressCommand.ExecuteAsync();
        Assert.Equal(ContactsViewModel.OwnAddressText, _vm.Status);

        _vm.NewAlias = "Lex";
        await _vm.AddAliasCommand.ExecuteAsync();
        Assert.Equal(ContactsViewModel.OwnNameText, _vm.Status);
        Assert.Empty(_contacts.Keys(jo.Id));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task A_blank_alias_asks_for_a_name(string typed)
    {
        await _vm.OpenAsync(AddContact("Jo Hart").Id);
        _vm.NewAlias = typed;

        await _vm.AddAliasCommand.ExecuteAsync();

        Assert.Equal(ContactsViewModel.BlankAliasText, _vm.Status);
    }

    [Theory]
    [InlineData("...")]
    [InlineData("-- ()")]
    public async Task An_alias_with_no_letters_is_not_a_name(string typed)
    {
        var jo = AddContact("Jo Hart");
        await _vm.OpenAsync(jo.Id);
        _vm.NewAlias = typed;

        await _vm.AddAliasCommand.ExecuteAsync();

        Assert.Equal(ContactsViewModel.BadAliasText, _vm.Status);
        Assert.Empty(_contacts.Keys(jo.Id));
    }

    [Fact]
    public async Task A_shared_contact_offers_no_alias_and_a_name_the_owner_gave_it_shows()
    {
        var team = AddContact("Robin Vale", "team@example.test", shared: true);
        Key(team, ContactKeyKind.Name, "Robin Vale");
        await _vm.OpenListAsync();
        Assert.Equal("team@example.test", _vm.Rows.Single().Name);
        await _vm.OpenAsync(team.Id);
        Assert.False(_vm.CanAddAlias);
        Assert.True(_vm.CanRename);

        _vm.NameText = "Team inbox";
        await _vm.RenameCommand.ExecuteAsync();

        Assert.Equal("Team inbox", _vm.Title);
        await _vm.BackCommand.ExecuteAsync();
        Assert.Equal(("Team inbox", "shared address · team@example.test · nothing active"),
            (_vm.Rows.Single().Name, _vm.Rows.Single().Detail));
        await _vm.OpenAsync(AddContact("Jo Hart").Id);
        Assert.True(_vm.CanAddAlias);
    }

    [Fact]
    public async Task The_owner_never_takes_part_in_a_name_clash()
    {
        AddContact("Alex Moreau", "alex.m@example.test");
        var me = AddContact("Alex Moreau", "alex@example.test", owner: true);

        await _vm.OpenListAsync();

        Assert.Equal(["You", "Alex Moreau"], _vm.Rows.Select(r => r.Name));
        Assert.Equal(me.Id, _vm.Rows[0].Id);
    }

    [Fact]
    public async Task The_filter_menu_and_the_page_name_contacts_alike_even_when_a_namesake_has_nothing_active()
    {
        var work = AddContact("Sam Lee", "sam@example.test");
        AddContact("Sam Lee", "sam@example.org");
        AddFor(work, "One");
        var all = new TaskApp.Ui.Now.AllTasksViewModel(_h.Core);
        await all.OpenAsync();
        await _vm.OpenListAsync();

        Assert.Equal("Sam Lee · sam@example.test", all.Contacts.Single().Name);
        Assert.Contains(_vm.Rows, r => r.Name == all.Contacts.Single().Name);
    }

    [Fact]
    public async Task An_error_stays_with_the_contact_it_was_for()
    {
        var sam = AddContact("Sam Rivers");
        var jo = AddContact("Jo Hart");
        AddContact("Sam Lee", "taken@example.test");
        await _vm.OpenAsync(sam.Id);
        _vm.NewAddress = "taken@example.test";
        Task saving, opening;
        using (_h.HoldStore())
        {
            saving = _vm.AddAddressCommand.ExecuteAsync();
            opening = _vm.OpenAsync(jo.Id); // moved on while it was still being saved
        }

        await Task.WhenAll(saving, opening);

        Assert.Equal(jo.Id, _vm.SelectedId);
        Assert.False(_vm.HasStatus);
        Assert.Equal(string.Empty, _vm.NewAddress);
    }

    [Fact]
    public async Task A_name_refused_as_the_owner_goes_back_is_said_on_the_list_with_the_name()
    {
        var sam = AddContact("Sam Rivers");
        await _vm.OpenAsync(sam.Id);
        _vm.NameText = "Samuel";
        _contacts.Delete(sam.Id);

        await _vm.BackCommand.ExecuteAsync();

        Assert.Equal($"Sam Rivers: {ContactsViewModel.ContactGoneText}", _vm.Status);
        Assert.True(_vm.IsList);
    }
}

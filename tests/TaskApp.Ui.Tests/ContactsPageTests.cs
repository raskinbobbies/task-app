using TaskApp.Core;
using TaskApp.Ui.Contacts;
using TaskApp.Ui.Now;

namespace TaskApp.Ui.Tests;

/// <summary>Contacts sidebar page view model: listing, search, plain-English priority tiers, and View tasks jump.</summary>
public class ContactsPageTests : IDisposable
{
    private readonly Harness _h = new(new CoreOptions { TrackWaiting = true });

    public void Dispose() => _h.Dispose();

    private Contact AddContact(string name, string? email = null, double? weight = null, bool isOwner = false)
    {
        var contacts = new ContactStore(_h.Store);
        var c = new Contact
        {
            Id = Guid.NewGuid(), DisplayName = name, Weight = weight, IsOwner = isOwner,
            CreatedAt = Harness.Wed10am, UpdatedAt = Harness.Wed10am,
        };
        contacts.Add(c);
        if (email is not null)
            contacts.AddKey(new ContactKey(c.Id, ContactKeyKind.Address, email, ContactKeyOrigin.Auto, Harness.Wed10am));
        return c;
    }

    [Fact]
    public async Task Lists_non_owner_contacts_with_counts_maps_legacy_weights_and_filters_by_name_or_email()
    {
        AddContact("Me", "me@example.test", isOwner: true);
        var sam = AddContact("Sam Rivers", "sam@example.test", weight: 1.5);
        var jo = AddContact("Jo Park", "jo@example.test", weight: null);

        var owed = _h.Add("Send budget draft", requester: "Sam Rivers");
        _h.Store.Save(owed with { ContactId = sam.Id });
        _h.Store.Save(new TaskItem
        {
            Id = Guid.NewGuid(), Summary = "Waiting on Sam", Requester = "Sam Rivers", ContactId = sam.Id,
            SourceKind = SourceKind.Sent, SourceIds = ["sent-1#to-sam"], Direction = TaskDirection.Waiting,
            State = TaskState.Active, CreatedAt = Harness.Wed10am, AskedAt = Harness.Wed10am,
            LastTouchedAt = Harness.Wed10am, ChaseAt = Harness.Wed10am.AddDays(1),
        });

        var vm = new ContactsPageViewModel(_h.Core);
        await vm.OpenAsync();

        Assert.Equal([sam.Id, jo.Id], vm.Rows.Select(r => r.Id));
        var samRow = vm.Rows[0];
        Assert.Equal("sam@example.test · 1 open · 1 waiting", samRow.DetailText);
        // Legacy 1.5 weight maps cleanly to High (2.0) without crashing.
        Assert.Equal("High", samRow.Priorities.Single(p => p.IsSelected).Label);
        // Null weight maps to Normal (1.0).
        Assert.Equal("Normal", vm.Rows[1].Priorities.Single(p => p.IsSelected).Label);

        vm.SearchText = "jo@example";
        Assert.Equal([jo.Id], vm.Rows.Select(r => r.Id));
        vm.SearchText = "nobody";
        Assert.True(vm.IsEmpty);
        await vm.ClearSearchCommand.ExecuteAsync(null);
        Assert.Equal(2, vm.Rows.Count);
    }

    [Fact]
    public async Task Priority_chips_save_weight_immediately_and_View_tasks_emits_contact_choice()
    {
        var sam = AddContact("Sam Rivers", "sam@example.test");
        var vm = new ContactsPageViewModel(_h.Core);
        ContactChoice? jumped = null;
        vm.ContactTasksRequested += c => jumped = c;
        await vm.OpenAsync();

        var row = Assert.Single(vm.Rows);
        foreach (var (label, expectedWeight, storedWeight) in new (string, double, double?)[]
        {
            ("Low", 0.5, 0.5),
            ("Top", 3.0, 3.0),
            ("High", 2.0, 2.0),
            ("Normal", 1.0, null), // 1.0 is stored as unset in TaskService
        })
        {
            var chip = row.Priorities.Single(p => p.Label == label);
            Assert.Equal(expectedWeight, chip.Weight);
            await vm.SetPriorityCommand.ExecuteAsync(chip);
            Assert.Equal(label, row.Priorities.Single(p => p.IsSelected).Label);
            var stored = _h.Service.ContactsWithKeys().Single(c => c.Contact.Id == sam.Id).Contact;
            Assert.Equal(storedWeight, stored.Weight);
        }

        await vm.ViewTasksCommand.ExecuteAsync(row);
        Assert.NotNull(jumped);
        Assert.Equal(sam.Id, jumped!.Id);
    }

    [Fact]
    public async Task Inline_add_creates_contact_with_or_without_email_sets_priority_and_displays_with_zero_tasks()
    {
        var changed = 0;
        _h.Core.Changed += () => changed++;
        var vm = new ContactsPageViewModel(_h.Core);
        await vm.OpenAsync();

        // Add with name + email + Top priority
        await vm.ToggleAddCommand.ExecuteAsync(null);
        Assert.Equal((true, "Normal"), (vm.IsAdding, vm.NewPriority.Label));
        vm.NewName = "  Sarah Chen ";
        vm.NewEmail = "Sarah.Chen@Example.Test";
        await vm.SelectNewPriorityCommand.ExecuteAsync(vm.NewPriorities.Single(p => p.Label == "Top"));
        await vm.SaveNewContactCommand.ExecuteAsync(null);

        Assert.Equal((false, "", "", "Normal", (string?)null, "Added Sarah Chen.", 1),
            (vm.IsAdding, vm.NewName, vm.NewEmail, vm.NewPriority.Label, vm.AddError, vm.Notice, changed));
        var sarah = Assert.Single(vm.Rows);
        Assert.Equal(("Sarah Chen", "sarah.chen@example.test", "sarah.chen@example.test · No open tasks", "Top"),
            (sarah.Name, sarah.Email, sarah.DetailText, sarah.Priorities.Single(p => p.IsSelected).Label));
        var stored = _h.Service.ContactsWithKeys().Single(c => c.Contact.Id == sarah.Id);
        Assert.Equal((3.0, "sarah.chen@example.test"), (stored.Contact.Weight, stored.Address));

        // Add name-only contact (no email, default Normal priority)
        await vm.ToggleAddCommand.ExecuteAsync(null);
        vm.NewName = "Priya Patel";
        await vm.SaveNewContactCommand.ExecuteAsync(null);

        Assert.Equal((2, "Added Priya Patel."), (changed, vm.Notice));
        var priya = vm.Rows.Single(r => r.Name == "Priya Patel");
        Assert.Equal(("", "No open tasks", "Normal"),
            (priya.Email, priya.DetailText, priya.Priorities.Single(p => p.IsSelected).Label));
    }

    [Fact]
    public async Task Inline_add_validates_inputs_and_cancel_clears_form()
    {
        AddContact("Alex Rivera", "alex.rivera@example.test", isOwner: true);
        AddContact("Sam Rivers", "sam@example.test");
        var changed = 0;
        _h.Core.Changed += () => changed++;

        var vm = new ContactsPageViewModel(_h.Core);
        await vm.OpenAsync();
        await vm.ToggleAddCommand.ExecuteAsync(null);

        await vm.SaveNewContactCommand.ExecuteAsync(null);
        Assert.Equal((true, ContactsViewModel.NeedsNameText), (vm.IsAdding, vm.AddError));

        vm.NewName = "Jo Park";
        Assert.Null(vm.AddError); // editing clears stale error
        vm.NewEmail = "not-an-email";
        await vm.SaveNewContactCommand.ExecuteAsync(null);
        Assert.Equal(ContactsViewModel.BadAddressText, vm.AddError);

        vm.NewEmail = "ALEX.RIVERA@example.test";
        await vm.SaveNewContactCommand.ExecuteAsync(null);
        Assert.Equal(ContactsViewModel.OwnAddressText, vm.AddError);

        vm.NewEmail = "SAM@example.test";
        await vm.SaveNewContactCommand.ExecuteAsync(null);
        Assert.Equal("That email already belongs to Sam Rivers.", vm.AddError);

        (vm.NewName, vm.NewEmail) = ("Alex Rivera", "");
        await vm.SaveNewContactCommand.ExecuteAsync(null);
        Assert.Equal(ContactsViewModel.OwnNameText, vm.AddError);
        Assert.Equal(0, changed);

        await vm.CancelAddCommand.ExecuteAsync(null);
        Assert.Equal((false, "", "", (string?)null), (vm.IsAdding, vm.NewName, vm.NewEmail, vm.AddError));
    }
}

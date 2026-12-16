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
}

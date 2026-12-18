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

    private void AddActiveTask(Contact c, string summary)
    {
        var t = _h.Add(summary, requester: c.DisplayName);
        _h.Store.Save(t with { ContactId = c.Id });
    }

    private void AddWaitingTask(Contact c, string summary)
    {
        _h.Store.Save(new TaskItem
        {
            Id = Guid.NewGuid(), Summary = summary, Requester = c.DisplayName, ContactId = c.Id,
            SourceKind = SourceKind.Sent, SourceIds = [$"sent-{Guid.NewGuid():N}"], Direction = TaskDirection.Waiting,
            State = TaskState.Active, CreatedAt = Harness.Wed10am, AskedAt = Harness.Wed10am,
            LastTouchedAt = Harness.Wed10am, ChaseAt = Harness.Wed10am.AddDays(1),
        });
    }

    [Fact]
    public async Task Sort_modes_order_by_priority_most_tasks_and_name_with_tie_breakers()
    {
        var zoe = AddContact("Zoe Lin", "zoe@example.test", weight: 3.0);          // Top, 0 tasks
        var maya = AddContact("Maya Patel", "maya@example.test", weight: 2.0);     // High, 2 tasks
        var ben = AddContact("Ben Cruz", "ben@example.test", weight: 2.0);         // High, 0 tasks
        var alex = AddContact("Alex Kim", "alex@example.test", weight: 1.0);       // Normal, 3 tasks
        var dana = AddContact("Dana Reed", "dana@example.test", weight: 0.5);      // Low, 2 tasks

        AddActiveTask(maya, "Maya 1");
        AddWaitingTask(maya, "Maya 2");
        AddActiveTask(alex, "Alex 1");
        AddActiveTask(alex, "Alex 2");
        AddWaitingTask(alex, "Alex 3");
        AddActiveTask(dana, "Dana 1");
        AddActiveTask(dana, "Dana 2");

        var vm = new ContactsPageViewModel(_h.Core);
        await vm.OpenAsync();

        // Default: Priority (Top -> High -> Normal -> Low), then Active+Waiting desc, then Name A-Z
        Assert.Equal(ContactSortMode.Priority, vm.SortMode);
        Assert.Equal("Sort: Priority", vm.SortLabel);
        Assert.Equal([zoe.Id, maya.Id, ben.Id, alex.Id, dana.Id], vm.Rows.Select(r => r.Id));

        // MostTasks: Active+Waiting desc, then Priority desc, then Name A-Z
        await vm.SetSortModeCommand.ExecuteAsync(ContactSortMode.MostTasks);
        Assert.Equal(ContactSortMode.MostTasks, vm.SortMode);
        Assert.Equal("Sort: Most tasks", vm.SortLabel);
        Assert.Equal([alex.Id, maya.Id, dana.Id, zoe.Id, ben.Id], vm.Rows.Select(r => r.Id));

        // Name: A-Z CurrentCultureIgnoreCase
        await vm.SetSortModeCommand.ExecuteAsync(ContactSortMode.Name);
        Assert.Equal(ContactSortMode.Name, vm.SortMode);
        Assert.Equal("Sort: Name", vm.SortLabel);
        Assert.Equal([alex.Id, ben.Id, dana.Id, maya.Id, zoe.Id], vm.Rows.Select(r => r.Id));
    }

    [Fact]
    public async Task Grouped_list_orders_groups_by_sort_mode_and_keeps_Other_last()
    {
        var ana = AddContact("Ana Ruiz", "ana@example.test", weight: 3.0);
        var ben = AddContact("Ben Cruz", "ben@example.test");
        var dev = AddContact("Dev Shah", "dev@example.test", weight: 2.0);
        var cy = AddContact("Cy Moss", "cy@example.test");
        var eve = AddContact("Eve Ng", weight: 3.0); // no org or email: "Other", busiest and top priority
        Org(ana, "Finance");
        Org(ben, "Finance");
        Org(dev, null, company: "Acme");
        Org(cy, "Legal");
        AddActiveTask(ben, "Ben 1");
        AddActiveTask(dev, "Dev 1");
        AddWaitingTask(dev, "Dev 2");
        for (var i = 0; i < 3; i++) AddActiveTask(cy, $"Cy {i}");
        for (var i = 0; i < 4; i++) AddActiveTask(eve, $"Eve {i}");

        var vm = new ContactsPageViewModel(_h.Core) { GroupMode = ContactGroupMode.TeamOrOrg };
        await vm.OpenAsync();
        List<string?> Headers() => [.. vm.Rows.Select(r => r.Header?.Name).Where(n => n is not null)];

        // Priority: top weight in the group, then tasks.
        Assert.Equal(["Finance", "Acme", "Legal", "Other"], Headers());
        Assert.Equal([ana.Id, ben.Id], vm.Rows.Where(r => r.Id == ana.Id || r.Id == ben.Id).Select(r => r.Id));

        // Most tasks: tasks (open + waiting) in the group, then top weight.
        vm.SortMode = ContactSortMode.MostTasks;
        Assert.Equal(["Legal", "Acme", "Finance", "Other"], Headers());
        Assert.Equal([ben.Id, ana.Id], vm.Rows.Where(r => r.Id == ana.Id || r.Id == ben.Id).Select(r => r.Id));

        vm.SortMode = ContactSortMode.Name;
        Assert.Equal(["Acme", "Finance", "Legal", "Other"], Headers());
    }

    private void Org(Contact c, string? department, string? title = null, string? company = null, string? manager = null) =>
        new ContactStore(_h.Store).SetOrgInfo(c.Id, department, title, company, manager, Harness.Wed10am);

    [Fact]
    public async Task TeamOrOrg_nests_reports_under_their_manager_and_combines_with_search_filter_and_sort()
    {
        var ana = AddContact("Ana Ruiz", "ana@example.test", weight: 3.0);
        var ben = AddContact("Ben Cruz", "ben@example.test");
        var dev = AddContact("Dev Shah", "dev@acme.test", weight: 2.0);
        var eve = AddContact("Eve Ng");
        Org(ana, "Finance", manager: "BEN@example.test");
        Org(ben, "Finance", "Director", manager: "ben@example.test");
        Org(dev, null, company: "Acme", manager: "ben@example.test"); // that manager is in another group

        var vm = new ContactsPageViewModel(_h.Core);
        await vm.OpenAsync();
        vm.GroupMode = ContactGroupMode.TeamOrOrg;

        // Priority (the default) puts Finance (Ana is Top) above Acme (Dev is High).
        Assert.Equal([ben.Id, ana.Id, dev.Id, eve.Id], vm.Rows.Select(r => r.Id));
        Assert.Equal([0, 1, 0, 0], vm.Rows.Select(r => r.IndentLevel));
        Assert.Equal([14.0, 34.0, 14.0, 14.0], vm.Rows.Select(r => r.IndentWidth));
        Assert.Equal([false, true, false, false], vm.Rows.Select(r => r.HasGuideLine));
        Assert.Equal(["Finance", null, "Acme", "Other"], vm.Rows.Select(r => r.Header?.Name));
        Assert.Equal("2 people · No open tasks", vm.Rows[0].Header?.Detail);
        Assert.Equal("Director", vm.Rows[0].JobTitle);

        vm.FilterMode = ContactFilterMode.HighPriority;
        vm.SortMode = ContactSortMode.Name;
        Assert.Equal(["Acme", "Finance"], vm.Rows.Select(r => r.Header?.Name));
        vm.SearchText = "ana";
        Assert.Equal(ana.Id, Assert.Single(vm.Rows).Id);

        vm.GroupMode = ContactGroupMode.None;
        Assert.True(vm.Rows[0] is { HasHeader: false, IndentLevel: 0, IndentWidth: 0, HasGuideLine: false, HasJobTitle: false });
    }

    [Fact]
    public async Task Topic_groups_by_primary_category_with_uncategorized_last()
    {
        var ana = AddContact("Ana Ruiz", weight: 3.0);
        var ben = AddContact("Ben Cruz");
        var task = _h.Add("Book the train", requester: "Ben Cruz");
        _h.Store.Save(task with { ContactId = ben.Id, CategoryId = _h.Store.AddCategory("Travel").Id });

        var vm = new ContactsPageViewModel(_h.Core) { GroupMode = ContactGroupMode.Topic };
        await vm.OpenAsync();

        Assert.Equal([ben.Id, ana.Id], vm.Rows.Select(r => r.Id));
        Assert.Equal(["Travel", "Uncategorized"], vm.Rows.Select(r => r.Header?.Name));
    }

    [Fact]
    public async Task TeamOrOrg_derives_company_from_work_domain_and_falls_back_to_topic_for_generic_handles()
    {
        var sam = AddContact("Sam Rivers", "sam@acme.example"); // unenriched work domain -> "Acme" (beats Topic)
        var gal = AddContact("Gal Chen", "gal@acme.example");
        Org(gal, "Finance"); // GAL Department still wins over domain
        var alex = AddContact("Alex Kim", "alex@" + "gmail.com"); // generic domain + Topic -> "Travel"
        var pat = AddContact("Pat Reed", "pat@" + "yahoo.com"); // generic domain, no Topic -> "Other"
        var jo = AddContact("Jo Park", "jo@" + "gmail.com"); // secondary work address -> "Northwind"
        new ContactStore(_h.Store).AddKey(new ContactKey(jo.Id, ContactKeyKind.Address, "jo@northwind.test", ContactKeyOrigin.Auto, Harness.Wed10am));

        var hiring = _h.Store.AddCategory("Hiring").Id;
        var travel = _h.Store.AddCategory("Travel").Id;
        _h.Store.Save(_h.Add("Review offer", requester: "Sam Rivers") with { ContactId = sam.Id, CategoryId = hiring });
        _h.Store.Save(_h.Add("Book flights", requester: "Alex Kim") with { ContactId = alex.Id, CategoryId = travel });

        var vm = new ContactsPageViewModel(_h.Core) { GroupMode = ContactGroupMode.TeamOrOrg, SortMode = ContactSortMode.Name };
        await vm.OpenAsync();

        Assert.Equal([sam.Id, gal.Id, jo.Id, alex.Id, pat.Id], vm.Rows.Select(r => r.Id));
        Assert.Equal(["Acme", "Finance", "Northwind", "Travel", "Other"], vm.Rows.Select(r => r.Header?.Name));
    }

    [Fact]
    public async Task Address_book_pass_is_capped_and_a_failure_stamps_nothing()
    {
        Org(AddContact("Done Already", "done@example.test"), "Legal");
        for (var i = 0; i < 7; i++) AddContact($"Person {i}", $"p{i}@example.test");
        var book = new FakeAddressBook { Fail = true };
        var vm = new ContactsPageViewModel(_h.Core);
        vm.UseOrgEnricher(book);

        foreach (var (fail, expected) in new[] { (true, 1), (false, 6), (false, 8), (false, 8) })
        {
            book.Fail = fail;
            await vm.OpenAsync();
            await vm.OrgLookups;
            Assert.Equal(expected, book.Asked.Count);
        }
        Assert.DoesNotContain("done@example.test", book.Asked);
    }

    private sealed class FakeAddressBook : IContactOrgEnricher
    {
        public bool Fail { get; set; }
        public List<string> Asked { get; } = [];
        public HashSet<string> FailFor { get; } = [];
        public ContactOrgInfo? Answer { get; set; }
        public TaskCompletionSource? Hold { get; set; }
        public List<CancellationToken> Tokens { get; } = [];
        public Action<string>? OnAsk { get; set; }

        public async Task<ContactOrgInfo?> LookupAsync(string email, CancellationToken ct)
        {
            Asked.Add(email);
            Tokens.Add(ct);
            OnAsk?.Invoke(email);
            if (Hold is { } hold) await hold.Task.WaitAsync(ct);
            if (Fail) throw new InvalidOperationException("Outlook is closed.");
            if (FailFor.Contains(email)) throw new ContactOrgLookupFailedException("Directory busy.");
            return Answer;
        }
    }

    private DateTimeOffset? CheckedAt(Contact c) => new ContactStore(_h.Store).Get(c.Id)!.OrgCheckedAt;

    [Fact]
    public async Task Reopening_or_leaving_cancels_the_running_address_book_pass_and_stamps_nothing()
    {
        var sam = AddContact("Sam Rivers", "sam@example.test");
        var book = new FakeAddressBook { Hold = new TaskCompletionSource() };
        var vm = new ContactsPageViewModel(_h.Core);
        vm.UseOrgEnricher(book);

        await vm.OpenAsync();
        var first = vm.OrgLookups;
        await vm.OpenAsync(); // a new open replaces the pass
        await first;
        Assert.True(book.Tokens[0].IsCancellationRequested);
        Assert.False(book.Tokens[1].IsCancellationRequested);

        vm.Leave();
        await vm.OrgLookups;
        Assert.True(book.Tokens[1].IsCancellationRequested);
        Assert.Null(CheckedAt(sam));
    }

    [Fact]
    public async Task One_failing_address_does_not_stop_the_rest_of_the_batch()
    {
        var people = Enumerable.Range(0, 3).Select(i => AddContact($"Person {i}", $"p{i}@example.test")).ToList();
        var book = new FakeAddressBook { Answer = new ContactOrgInfo("Finance", null, null, null) };
        book.FailFor.Add("p0@example.test");
        var vm = new ContactsPageViewModel(_h.Core);
        vm.UseOrgEnricher(book);

        await vm.OpenAsync();
        await vm.OrgLookups;

        Assert.Equal(3, book.Asked.Count);
        Assert.Equal([false, true, true], people.Select(p => CheckedAt(p) is not null));
    }

    [Fact]
    public async Task An_address_that_failed_is_skipped_until_restart()
    {
        AddContact("Sam Rivers", "sam@example.test");
        var book = new FakeAddressBook();
        book.FailFor.Add("sam@example.test");
        var vm = new ContactsPageViewModel(_h.Core);
        vm.UseOrgEnricher(book);

        for (var i = 0; i < 2; i++)
        {
            await vm.OpenAsync();
            await vm.OrgLookups;
        }

        Assert.Single(book.Asked);
    }

    [Fact]
    public async Task Leaving_while_the_page_still_loads_starts_no_address_book_pass()
    {
        AddContact("Sam Rivers", "sam@example.test");
        var book = new FakeAddressBook();
        var vm = new ContactsPageViewModel(_h.Core);
        vm.UseOrgEnricher(book);
        using var busy = new ManualResetEventSlim();
        var blocker = _h.Core.RunAsync(_ => busy.Wait(TimeSpan.FromSeconds(10)));

        var open = vm.OpenAsync();
        vm.Leave();
        busy.Set();
        await Task.WhenAll(blocker, open);
        await vm.OrgLookups;

        Assert.Empty(book.Asked);
    }

    [Fact]
    public async Task Only_the_owners_memo_click_takes_the_focus_and_only_once()
    {
        var sam = AddContact("Sam Rivers", "sam@example.test");
        var vm = new ContactsPageViewModel(_h.Core);
        await vm.OpenAsync();

        await vm.BeginEditMemoCommand.ExecuteAsync(vm.Rows.Single());
        Assert.True(vm.ConsumePendingMemoFocus(sam.Id));
        await vm.RefreshAsync();

        Assert.True(vm.Rows.Single().IsEditingMemo);
        Assert.False(vm.ConsumePendingMemoFocus(sam.Id));
    }

    [Fact]
    public async Task Cached_org_details_are_looked_up_again_after_30_days()
    {
        var sam = AddContact("Sam Rivers", "sam@example.test");
        Org(sam, "Legal");
        var book = new FakeAddressBook { Answer = new ContactOrgInfo("Finance", null, null, null) };
        var vm = new ContactsPageViewModel(_h.Core);
        vm.UseOrgEnricher(book);

        _h.Clock.Advance(TimeSpan.FromDays(29));
        await vm.OpenAsync();
        await vm.OrgLookups;
        Assert.Empty(book.Asked);

        _h.Clock.Advance(TimeSpan.FromDays(2));
        await vm.OpenAsync();
        await vm.OrgLookups;
        Assert.Equal(["sam@example.test"], book.Asked);
        Assert.Equal("Finance", new ContactStore(_h.Store).Get(sam.Id)!.Department);
    }

    [Fact]
    public async Task Details_are_not_saved_on_a_contact_that_lost_the_address_during_the_lookup()
    {
        var sam = AddContact("Sam Rivers", "sam@example.test");
        var jo = AddContact("Jo Park");
        var contacts = new ContactStore(_h.Store);
        var book = new FakeAddressBook
        {
            Answer = new ContactOrgInfo("Finance", null, null, null),
            OnAsk = email =>
            {
                // A split meanwhile: the address now belongs to someone else.
                contacts.RemoveKey(sam.Id, ContactKeyKind.Address, email);
                contacts.AddKey(new ContactKey(jo.Id, ContactKeyKind.Address, email, ContactKeyOrigin.Owner, Harness.Wed10am));
            },
        };
        var vm = new ContactsPageViewModel(_h.Core);
        vm.UseOrgEnricher(book);

        await vm.OpenAsync();
        await vm.OrgLookups;

        Assert.Equal(((DateTimeOffset?)null, (DateTimeOffset?)null), (CheckedAt(sam), CheckedAt(jo)));
    }

    [Fact]
    public async Task A_lookup_finishing_while_a_memo_is_edited_leaves_the_rows_and_the_draft_alone()
    {
        var ana = AddContact("Ana Ruiz", "ana@" + "gmail.com", weight: 3.0);
        AddContact("Ben Cruz", "ben@" + "gmail.com");
        var book = new FakeAddressBook { Answer = new ContactOrgInfo("Finance", null, null, null), Hold = new TaskCompletionSource() };
        var vm = new ContactsPageViewModel(_h.Core) { GroupMode = ContactGroupMode.TeamOrOrg };
        vm.UseOrgEnricher(book);
        await vm.OpenAsync();
        var headers = vm.Rows.Select(r => r.Header?.Name).ToList();

        var row = vm.Rows.Single(r => r.Id == ana.Id);
        await vm.BeginEditMemoCommand.ExecuteAsync(row);
        row.DraftMemo = "Prefers calls";
        book.Hold.SetResult();
        await vm.OrgLookups;

        Assert.Equal(headers, vm.Rows.Select(r => r.Header?.Name));
        Assert.Equal((true, "Prefers calls"), (row.IsEditingMemo, row.DraftMemo));
        Assert.NotNull(CheckedAt(ana)); // still saved, shown at the next filter
    }

    [Fact]
    public async Task Filter_modes_narrow_to_all_high_priority_and_has_tasks()
    {
        var topNoTasks = AddContact("Zoe Lin", "zoe@example.test", weight: 3.0);
        var highWithTasks = AddContact("Maya Patel", "maya@example.test", weight: 2.0);
        var normalWithTasks = AddContact("Alex Kim", "alex@example.test", weight: 1.0);
        var lowNoTasks = AddContact("Dana Reed", "dana@example.test", weight: 0.5);

        AddActiveTask(highWithTasks, "Maya task");
        AddWaitingTask(normalWithTasks, "Alex waiting");

        var vm = new ContactsPageViewModel(_h.Core);
        await vm.OpenAsync();

        Assert.Equal(ContactFilterMode.All, vm.FilterMode);
        Assert.Equal(4, vm.Rows.Count);

        await vm.SetFilterModeCommand.ExecuteAsync(ContactFilterMode.HighPriority);
        Assert.Equal([topNoTasks.Id, highWithTasks.Id], vm.Rows.Select(r => r.Id));

        await vm.SetFilterModeCommand.ExecuteAsync(ContactFilterMode.HasTasks);
        Assert.Equal([highWithTasks.Id, normalWithTasks.Id], vm.Rows.Select(r => r.Id));

        await vm.SetFilterModeCommand.ExecuteAsync(ContactFilterMode.All);
        Assert.Equal([topNoTasks.Id, highWithTasks.Id, normalWithTasks.Id, lowNoTasks.Id], vm.Rows.Select(r => r.Id));
    }

    [Fact]
    public async Task Search_filter_and_sort_combine_cleanly()
    {
        var samTop = AddContact("Sam Chen", "sam.chen@example.test", weight: 3.0);
        var samHigh = AddContact("Sam Rivera", "sam.rivera@example.test", weight: 2.0);
        var samLow = AddContact("Sam Patel", "sam.patel@example.test", weight: 0.5);
        var joTop = AddContact("Jo Park", "jo@example.test", weight: 3.0);

        AddActiveTask(samHigh, "Sam Rivera 1");
        AddActiveTask(samHigh, "Sam Rivera 2");
        AddActiveTask(samLow, "Sam Patel 1");

        var vm = new ContactsPageViewModel(_h.Core);
        await vm.OpenAsync();

        vm.SearchText = "sam";
        await vm.SetFilterModeCommand.ExecuteAsync(ContactFilterMode.HighPriority);
        await vm.SetSortModeCommand.ExecuteAsync(ContactSortMode.MostTasks);

        // Matches "sam" + Top/High (excludes Sam Patel and Jo Park), sorted by MostTasks (Sam Rivera 2 > Sam Chen 0)
        Assert.Equal([samHigh.Id, samTop.Id], vm.Rows.Select(r => r.Id));

        await vm.SetSortModeCommand.ExecuteAsync(ContactSortMode.Name);
        Assert.Equal([samTop.Id, samHigh.Id], vm.Rows.Select(r => r.Id));

        // Search that matches no one in current filter shows empty state
        vm.SearchText = "jo";
        await vm.SetFilterModeCommand.ExecuteAsync(ContactFilterMode.HasTasks);
        Assert.True(vm.IsEmpty);
        Assert.Equal("No contacts match \u201cjo\u201d.", vm.EmptyText);
        Assert.NotEqual(Guid.Empty, samLow.Id);
        Assert.NotEqual(Guid.Empty, joTop.Id);
    }

    [Fact]
    public async Task Changing_priority_updates_in_place_and_applies_order_and_filter_on_next_refresh()
    {
        var alex = AddContact("Alex Kim", "alex@example.test", weight: 2.0);
        var ben = AddContact("Ben Cruz", "ben@example.test", weight: 1.0);
        var cara = AddContact("Cara Diaz", "cara@example.test", weight: 0.5);

        var vm = new ContactsPageViewModel(_h.Core);
        await vm.OpenAsync();

        // Initial Priority order: Alex (High), Ben (Normal), Cara (Low)
        Assert.Equal([alex.Id, ben.Id, cara.Id], vm.Rows.Select(r => r.Id));

        // Promote Cara to Top -> updates chip in place without jumping the row under the cursor
        var caraRow = vm.Rows.Single(r => r.Id == cara.Id);
        await vm.SetPriorityCommand.ExecuteAsync(caraRow.Priorities.Single(p => p.Label == "Top"));
        Assert.Equal("Top", caraRow.Priorities.Single(p => p.IsSelected).Label);
        Assert.Equal([alex.Id, ben.Id, cara.Id], vm.Rows.Select(r => r.Id));

        // Next filter/sort/refresh applies the updated priority order
        await vm.RefreshAsync();
        Assert.Equal([cara.Id, alex.Id, ben.Id], vm.Rows.Select(r => r.Id));

        // Switch to HighPriority filter -> shows Cara (Top) and Alex (High)
        await vm.SetFilterModeCommand.ExecuteAsync(ContactFilterMode.HighPriority);
        Assert.Equal([cara.Id, alex.Id], vm.Rows.Select(r => r.Id));

        // Demote Alex to Low -> stays visible in place until the next filter/refresh
        var alexRow = vm.Rows.Single(r => r.Id == alex.Id);
        await vm.SetPriorityCommand.ExecuteAsync(alexRow.Priorities.Single(p => p.Label == "Low"));
        Assert.Equal("Low", alexRow.Priorities.Single(p => p.IsSelected).Label);
        Assert.Equal([cara.Id, alex.Id], vm.Rows.Select(r => r.Id));

        await vm.RefreshAsync();
        Assert.Equal([cara.Id], vm.Rows.Select(r => r.Id));
    }

    [Fact]
    public async Task Background_refresh_preserves_active_memo_draft()
    {
        var sam = AddContact("Sam Rivers", "sam@example.test");
        var vm = new ContactsPageViewModel(_h.Core);
        await vm.OpenAsync();

        var samRow = Assert.Single(vm.Rows);
        await vm.BeginEditMemoCommand.ExecuteAsync(samRow);
        samRow.DraftMemo = "Prefers brief bullets";

        AddActiveTask(sam, "New incoming task");
        await vm.RefreshAsync();

        var refreshed = Assert.Single(vm.Rows);
        Assert.Equal(1, refreshed.ActiveCount);
        Assert.True(refreshed.IsEditingMemo);
        Assert.Equal("Prefers brief bullets", refreshed.DraftMemo);
    }

    [Fact]
    public async Task Reopening_preserves_search_and_filter_mode()
    {
        var sam = AddContact("Sam Rivers", "sam@example.test", weight: 3.0);
        AddContact("Sam Low", "sam.low@example.test", weight: 0.5);
        AddContact("Jo Park", "jo@example.test", weight: 3.0);

        var vm = new ContactsPageViewModel(_h.Core);
        await vm.OpenAsync();
        vm.SearchText = "sam";
        vm.FilterMode = ContactFilterMode.HighPriority;
        Assert.Equal([sam.Id], vm.Rows.Select(r => r.Id));

        await vm.OpenAsync();
        Assert.Equal("sam", vm.SearchText);
        Assert.Equal(ContactFilterMode.HighPriority, vm.FilterMode);
        Assert.Equal([sam.Id], vm.Rows.Select(r => r.Id));
    }

    [Fact]
    public async Task IsLoading_is_true_before_first_load_and_false_after()
    {
        AddContact("Sam Rivers", "sam@example.test");
        var vm = new ContactsPageViewModel(_h.Core);

        Assert.True(vm.IsLoading);
        Assert.False(vm.IsEmpty);

        await vm.OpenAsync();
        Assert.False(vm.IsLoading);
        Assert.False(vm.IsEmpty);
    }

    [Fact]
    public async Task Search_debounce_delays_filtering_until_pause_and_clears_immediately()
    {
        AddContact("Sam Rivers", "sam@example.test");
        var jo = AddContact("Jo Park", "jo@example.test");

        var vm = new ContactsPageViewModel(_h.Core, searchDebounce: TimeSpan.FromMilliseconds(40));
        await vm.OpenAsync();

        vm.SearchText = "j";
        vm.SearchText = "jo";
        Assert.True(vm.HasSearch);
        Assert.Equal(2, vm.Rows.Count);

        await vm.PendingSearch;
        Assert.Equal([jo.Id], vm.Rows.Select(r => r.Id));

        vm.SearchText = string.Empty;
        Assert.False(vm.HasSearch);
        Assert.Equal(2, vm.Rows.Count);
    }

    [Fact]
    public async Task Memo_can_be_added_edited_cleared_and_matched_by_search()
    {
        var sam = AddContact("Sam Rivers", "sam@example.test");
        var jo = AddContact("Jo Park", "jo@example.test");

        var vm = new ContactsPageViewModel(_h.Core);
        await vm.OpenAsync();

        var samRow = vm.Rows.Single(r => r.Id == sam.Id);
        Assert.Equal((false, false, true, false), (samRow.HasMemo, samRow.ShowMemoPill, samRow.ShowAddMemo, samRow.IsEditingMemo));

        // Begin edit and cancel leaves memo untouched.
        await vm.BeginEditMemoCommand.ExecuteAsync(samRow);
        Assert.Equal((true, true), (samRow.IsEditingMemo, vm.IsEditingAnyMemo));
        samRow.DraftMemo = "Temporary draft";
        await vm.CancelEditMemoCommand.ExecuteAsync(samRow);
        Assert.Equal((false, false, ""), (samRow.IsEditingMemo, samRow.HasMemo, samRow.Memo));

        // Add memo, verify persistence and search matching.
        await vm.BeginEditMemoCommand.ExecuteAsync(samRow);
        samRow.DraftMemo = "  VP sponsor for Q3\nprefers Teams  ";
        await vm.SaveMemoCommand.ExecuteAsync(samRow);
        Assert.Equal((false, true, true, false, "VP sponsor for Q3 prefers Teams"),
            (samRow.IsEditingMemo, samRow.HasMemo, samRow.ShowMemoPill, samRow.ShowAddMemo, samRow.Memo));
        Assert.Equal("VP sponsor for Q3 prefers Teams",
            _h.Service.ContactsWithKeys().Single(c => c.Contact.Id == sam.Id).Contact.Memo);

        vm.SearchText = "sponsor";
        Assert.Equal([sam.Id], vm.Rows.Select(r => r.Id));
        vm.SearchText = string.Empty;
        Assert.Equal(2, vm.Rows.Count);

        // Edit existing memo and verify reopening shows persisted memo.
        await vm.BeginEditMemoCommand.ExecuteAsync(samRow);
        Assert.Equal("VP sponsor for Q3 prefers Teams", samRow.DraftMemo);
        samRow.DraftMemo = "Executive sponsor";
        await vm.SaveMemoCommand.ExecuteAsync(samRow);
        Assert.Equal("Executive sponsor", samRow.Memo);

        // Clearing text deletes the memo.
        await vm.BeginEditMemoCommand.ExecuteAsync(samRow);
        samRow.DraftMemo = "   ";
        await vm.SaveMemoCommand.ExecuteAsync(samRow);
        Assert.Equal((false, "", (string?)null),
            (samRow.HasMemo, samRow.Memo, _h.Service.ContactsWithKeys().Single(c => c.Contact.Id == sam.Id).Contact.Memo));

        // Search no longer matches deleted memo.
        vm.SearchText = "executive";
        Assert.Empty(vm.Rows);
        Assert.NotEqual(Guid.Empty, jo.Id);
    }
}

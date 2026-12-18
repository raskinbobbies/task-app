using TaskApp.Core;
using TaskApp.Ui.Contacts;

namespace TaskApp.Ui.Tests;

/// <summary>The Contacts mindmap: its layout model and the page's Map mode.</summary>
public class ContactsMapTests : IDisposable
{
    private readonly Harness _h = new(new CoreOptions { TrackWaiting = true });

    public void Dispose() => _h.Dispose();

    private Contact Add(string name, string? department = null, string? manager = null, string? company = null, double? weight = null, string? email = null, bool setOrg = true)
    {
        var contacts = new ContactStore(_h.Store);
        var c = new Contact { Id = Guid.NewGuid(), DisplayName = name, Weight = weight, CreatedAt = Harness.Wed10am, UpdatedAt = Harness.Wed10am };
        contacts.Add(c);
        var addr = email ?? Address(name);
        if (addr.Length > 0)
            contacts.AddKey(new ContactKey(c.Id, ContactKeyKind.Address, addr, ContactKeyOrigin.Auto, Harness.Wed10am));
        if (setOrg)
            contacts.SetOrgInfo(c.Id, department, null, company, manager, Harness.Wed10am);
        return c;
    }

    private void AddTask(Contact contact, bool waiting = false, string? category = null)
    {
        var categoryId = category is null ? (Guid?)null : _h.Store.AddCategory(category).Id;
        var item = new TaskItem
        {
            Id = Guid.NewGuid(), Summary = $"Task for {contact.DisplayName}", Requester = contact.DisplayName, ContactId = contact.Id,
            CategoryId = categoryId,
            SourceKind = waiting ? SourceKind.Sent : SourceKind.Email,
            SourceIds = waiting ? [$"sent-{Guid.NewGuid():N}"] : [],
            Direction = waiting ? TaskDirection.Waiting : default,
            State = TaskState.Active, CreatedAt = Harness.Wed10am, AskedAt = Harness.Wed10am, LastTouchedAt = Harness.Wed10am,
            ChaseAt = waiting ? Harness.Wed10am.AddDays(1) : null,
        };
        _h.Store.Save(item, TaskEventCause.Owner, Harness.Wed10am);
    }

    private static string Address(string name) => $"{name.ToLowerInvariant()}@example.test";

    private async Task<ContactsPageViewModel> OpenMap()
    {
        var vm = new ContactsPageViewModel(_h.Core);
        await vm.OpenAsync();
        vm.ViewMode = ContactViewMode.Map;
        return vm;
    }

    private static MapNode Node(ContactsPageViewModel vm, string title) => vm.Map.Nodes.Single(n => n.Title == title);

    [Fact]
    public async Task Team_tree_has_no_fake_company_root_and_places_reports_below_their_manager()
    {
        Add("Ben", "Finance", company: "Contoso");
        Add("Ana", "Finance", Address("Ben"), "Contoso");
        Add("Cy", "Finance", Address("Ana"));
        Add("Dev", "Legal");
        var vm = await OpenMap();

        Assert.DoesNotContain(vm.Map.Nodes, n => n.Kind == MapNodeKind.Root);
        Assert.DoesNotContain(vm.Map.Nodes, n => n.Title == "Contoso");

        var groups = vm.Map.Nodes.Where(n => n.Kind == MapNodeKind.Group).ToList();
        var finance = Node(vm, "Finance");
        var legal = Node(vm, "Legal");
        var ben = Node(vm, "Ben");
        var ana = Node(vm, "Ana");
        var cy = Node(vm, "Cy");

        Assert.Equal(["Finance", "Legal"], groups.Select(n => n.Title));
        Assert.Equal("3 people", finance.Subtitle);
        Assert.True(finance.Height >= 80);
        Assert.Equal(["Ben"], finance.Children.Select(n => n.Title));
        Assert.Equal(["Ana"], ben.Children.Select(n => n.Title));
        Assert.Equal(["Cy"], ana.Children.Select(n => n.Title));

        // Top-to-bottom vertical layers per team: Group -> Manager -> Direct reports.
        Assert.Equal(0, vm.Map.Sections[0].Y);
        Assert.True(finance.Y > vm.Map.Sections[0].Y);
        Assert.Equal(finance.Y, legal.Y);
        Assert.True(legal.X > finance.X + finance.Width);
        Assert.True(ben.Y > finance.Y + finance.Height);
        Assert.True(ana.Y > ben.Y + ben.Height);
        Assert.True(cy.Y > ana.Y + ana.Height);

        // Parent cards are horizontally centered over their subtree.
        Assert.Equal(ben.X + ben.Width / 2, finance.X + finance.Width / 2, precision: 2);
        Assert.Equal(ana.X + ana.Width / 2, ben.X + ben.Width / 2, precision: 2);

        Assert.Equal(vm.Map.Nodes.Count - groups.Count, vm.Map.Edges.Count);
        Assert.All(vm.Map.Edges, e => { Assert.Contains(" C ", e.Data); Assert.False(e.Dashed); });
    }

    [Fact]
    public async Task Teams_and_members_sort_by_activity_descending_with_Other_last_under_Most_tasks()
    {
        var alpha = Add("AlphaOne", "Alpha");
        var zetaLow = Add("ZetaLow", "Zeta", weight: 1.0);
        var zetaHigh = Add("ZetaHigh", "Zeta", weight: 3.0);
        var zetaBusy = Add("ZetaBusy", "Zeta", weight: 1.0);
        var other = Add("OtherBusy", email: "");

        AddTask(alpha);
        AddTask(zetaBusy);
        AddTask(zetaBusy, waiting: true);
        AddTask(zetaBusy);
        // Even with many tasks, "Other" stays last.
        for (var i = 0; i < 6; i++) AddTask(other);

        var vm = await OpenMap();
        vm.SortMode = ContactSortMode.MostTasks;
        var groups = vm.Map.Nodes.Where(n => n.Kind == MapNodeKind.Group).ToList();
        Assert.Equal(["Zeta", "Alpha", "Other"], groups.Select(g => g.Title));

        var zeta = Node(vm, "Zeta");
        Assert.Equal(0, vm.Map.Sections[0].Y);
        Assert.True(zeta.Y > 0);
        Assert.Equal(["ZetaBusy", "ZetaHigh", "ZetaLow"], zeta.Children.Select(c => c.Title));
    }

    [Fact]
    public async Task Many_teams_wrap_into_vertical_bands_with_highest_activity_at_top()
    {
        for (var i = 0; i < 8; i++)
        {
            var c = Add($"Member{i}", $"Team{i:D2}");
            for (var t = 0; t < i; t++) AddTask(c);
        }
        var other = Add("Unassigned", email: "");
        for (var t = 0; t < 10; t++) AddTask(other);

        var map = (await OpenMap()).Map;
        var groups = map.Nodes.Where(n => n.Kind == MapNodeKind.Group).ToList();

        Assert.Equal("Team07", groups[0].Title);
        Assert.Equal("Other", groups[^1].Title);
        Assert.Equal(0, map.Sections[0].Y);
        Assert.True(groups[0].Y > 0);
        Assert.True(groups[^1].Y > groups[0].Y);
        Assert.True(map.Width <= 1080, $"Expected wrapped width <= 1080, got {map.Width}");
        AssertNoOverlapAndInBounds(map);
    }

    [Fact]
    public async Task Large_flat_peer_list_wraps_rows_instead_of_growing_infinitely_wide()
    {
        for (var i = 0; i < 10; i++) Add($"Peer{i:D2}");

        var map = (await OpenMap()).Map;
        var people = map.Nodes.Where(n => n.Kind == MapNodeKind.Person).ToList();

        Assert.Equal(10, people.Count);
        Assert.Equal(3, people.Select(p => p.Y).Distinct().Count());
        Assert.True(map.Width <= 1080, $"Expected wrapped peer width <= 1080, got {map.Width}");
        AssertNoOverlapAndInBounds(map);
    }

    private static void AssertNoOverlapAndInBounds(ContactsMap map)
    {
        Assert.All(map.Sections, s => Assert.True(s.X >= 0 && s.Y >= 0 && s.X + s.Width <= map.Width && s.Y + s.Height <= map.Height));
        for (var i = 0; i < map.Sections.Count; i++)
        {
            for (var j = i + 1; j < map.Sections.Count; j++)
            {
                var (a, b) = (map.Sections[i], map.Sections[j]);
                var separated = a.X + a.Width <= b.X || b.X + b.Width <= a.X || a.Y + a.Height <= b.Y || b.Y + b.Height <= a.Y;
                Assert.True(separated, $"Sections '{a.Title}' and '{b.Title}' overlap");
            }
        }
        Assert.All(map.Nodes, n => Assert.True(n.X >= 0 && n.Y >= 0 && n.X + n.Width <= map.Width && n.Y + n.Height <= map.Height));
        for (var i = 0; i < map.Nodes.Count; i++)
        {
            for (var j = i + 1; j < map.Nodes.Count; j++)
            {
                var (a, b) = (map.Nodes[i], map.Nodes[j]);
                var separated = a.X + a.Width <= b.X || b.X + b.Width <= a.X || a.Y + a.Height <= b.Y || b.Y + b.Height <= a.Y;
                Assert.True(separated, $"Cards '{a.Title}' and '{b.Title}' overlap");
            }
        }
    }

    [Fact]
    public async Task Cards_never_overlap_and_stay_inside_the_canvas()
    {
        Add("Ben", "Finance");
        for (var i = 0; i < 4; i++) Add($"P{i}", i < 3 ? "Finance" : "Legal", i < 3 ? Address("Ben") : null);
        AssertNoOverlapAndInBounds((await OpenMap()).Map);
    }

    [Fact]
    public async Task A_manager_cycle_draws_everyone_once()
    {
        Add("Ana", "Ops", Address("Ben"));
        Add("Ben", "Ops", Address("Cy"));
        Add("Cy", "Ops", Address("Ana"));
        var vm = await OpenMap();
        Assert.Equal(["Ana", "Ben", "Cy"], vm.Map.Nodes.Where(n => n.Kind == MapNodeKind.Person).Select(n => n.Title).Order());
        Assert.Single(Node(vm, "Ops").Children);
    }

    [Fact]
    public async Task An_untracked_manager_is_one_dashed_ghost_above_their_reports()
    {
        Add("Ana", "Ops", "dana.lee2@example.test");
        Add("Ben", "Ops", "dana.lee2@example.test");
        var vm = await OpenMap();
        var ghost = vm.Map.Nodes.Single(n => n.IsGhost);
        Assert.Equal(("Dana Lee", ContactsMapLayout.GhostSubtitle), (ghost.Title, ghost.Subtitle));
        Assert.Equal(["Ana", "Ben"], ghost.Children.Select(n => n.Title));
        Assert.Equal(2, vm.Map.Edges.Count(e => e.Dashed));
        // A manager who is tracked but filtered out is not a ghost.
        Add("Cy", "Ops");
        Add("Eve", "Ops", Address("Cy"));
        await vm.RefreshAsync();
        vm.SearchText = "Eve";
        Assert.DoesNotContain(vm.Map.Nodes, n => n.IsGhost || n.Title == "Cy");
    }

    [Fact]
    public async Task Topic_tree_has_no_reporting_chain_or_ghosts()
    {
        Add("Ana", "Ops", "boss@example.test");
        var vm = await OpenMap();
        vm.GroupMode = ContactGroupMode.Topic;
        Assert.Equal(["Uncategorized", "Ana"], vm.Map.Nodes.Select(n => n.Title));
    }

    [Fact]
    public async Task Map_is_empty_without_contacts_defaults_to_team_grouping_and_List_comes_back_ungrouped()
    {
        var vm = await OpenMap();
        Assert.Empty(vm.Map.Nodes);
        Assert.True(vm.IsEmpty);
        Add("Ana", "Ops");
        await vm.RefreshAsync();
        Assert.Equal("Group: Team / Org", vm.GroupLabel);
        vm.ViewMode = ContactViewMode.List;
        Assert.Equal("Group: None", vm.GroupLabel);
        Assert.False(Assert.Single(vm.Rows).HasHeader);
        Assert.Empty(vm.Map.Nodes);
    }

    [Fact]
    public async Task Selecting_a_person_fills_the_inspector_and_saves_the_memo()
    {
        var ana = Add("Ana", "Ops");
        var vm = await OpenMap();
        await vm.SelectNodeCommand.ExecuteAsync(Node(vm, "Ops"));
        Assert.False(vm.HasSelection);
        await vm.SelectNodeCommand.ExecuteAsync(Node(vm, "Ana"));
        Assert.True(vm.HasSelectedRow);
        vm.InspectorMemo = "  Out on Fridays  ";
        await vm.SaveInspectorMemoCommand.ExecuteAsync(null);
        Assert.Equal("Out on Fridays", _h.Service.ContactsWithKeys().Single(c => c.Contact.Id == ana.Id).Contact.Memo);
        Assert.Equal("Out on Fridays", Node(vm, "Ana").Memo);
        Assert.Equal("Out on Fridays", vm.InspectorMemo);
        Assert.True(Node(vm, "Ana").IsSelected);

        // Clearing the memo with whitespace syncs InspectorMemo back to empty.
        vm.InspectorMemo = "   ";
        await vm.SaveInspectorMemoCommand.ExecuteAsync(null);
        Assert.Null(_h.Service.ContactsWithKeys().Single(c => c.Contact.Id == ana.Id).Contact.Memo);
        Assert.Equal(string.Empty, vm.InspectorMemo);
    }

    [Fact]
    public async Task Switching_to_Map_cancels_open_inline_list_memo_edit()
    {
        Add("Ana", "Ops");
        var vm = new ContactsPageViewModel(_h.Core);
        await vm.OpenAsync();
        await vm.BeginEditMemoCommand.ExecuteAsync(Assert.Single(vm.Rows));
        Assert.True(vm.IsEditingAnyMemo);

        vm.ViewMode = ContactViewMode.Map;
        Assert.False(vm.IsEditingAnyMemo);
    }

    [Fact]
    public async Task Tracking_a_ghost_manager_adds_and_selects_them_in_their_reports_team()
    {
        Add("Ana", "Ops", "dana.lee@example.test");
        var vm = await OpenMap();
        await vm.TrackManagerCommand.ExecuteAsync(vm.Map.Nodes.Single(n => n.IsGhost));
        var dana = _h.Service.ContactsWithKeys().Single(c => c.Contact.DisplayName == "Dana Lee");
        Assert.Contains(dana.Keys, k => k.Value == "dana.lee@example.test");
        Assert.DoesNotContain(vm.Map.Nodes, n => n.IsGhost);
        Assert.Equal(dana.Contact.Id, vm.SelectedRow?.Id);
        Assert.Equal(["Dana Lee"], Node(vm, "Ops").Children.Select(n => n.Title));
        Assert.Equal(["Ana"], Node(vm, "Dana Lee").Children.Select(n => n.Title));
    }

    [Fact]
    public async Task TeamOrOrg_groups_by_department_then_email_domain_then_topic_then_Other()
    {
        var sam = Add("Sam", email: "sam@acme.example", setOrg: false);
        var gal = Add("Gal", department: "Finance", email: "gal@acme.example");
        var alex = Add("Alex", email: "alex@" + "gmail.com", setOrg: false);
        var pat = Add("Pat", email: "pat@" + "outlook.com", setOrg: false);

        AddTask(sam, category: "Hiring");
        AddTask(alex, category: "Travel");

        var vm = await OpenMap();
        var groups = vm.Map.Nodes.Where(n => n.Kind == MapNodeKind.Group).ToList();

        Assert.Equal(["Acme", "Travel", "Finance", "Other"], groups.Select(g => g.Title));
        Assert.Equal(["Sam"], Node(vm, "Acme").Children.Select(n => n.Title));
        Assert.Equal(["Gal"], Node(vm, "Finance").Children.Select(n => n.Title));
        Assert.Equal(["Alex"], Node(vm, "Travel").Children.Select(n => n.Title));
        Assert.Equal(["Pat"], Node(vm, "Other").Children.Select(n => n.Title));
    }

    [Fact]
    public async Task Sections_wrap_each_organization_subtree_strictly_without_overlap()
    {
        Add("Ben", "Finance");
        Add("Ana", "Finance", Address("Ben"));
        Add("Cy", "Finance", "dana.lee@example.test");
        Add("Dev", "Legal");
        Add("Eli", "Ops");
        Add("Fay", "Ops", Address("Eli"));

        var map = (await OpenMap()).Map;
        var groups = map.Nodes.Where(n => n.Kind == MapNodeKind.Group).ToList();

        Assert.Equal(groups.Select(g => g.Title), map.Sections.Select(s => s.Title));
        Assert.Equal(3, map.Sections.Count);

        foreach (var group in groups)
        {
            var section = map.Sections.Single(s => s.Title == group.Title);
            var subtree = CollectSubtree(group);
            Assert.NotEmpty(subtree);
            foreach (var node in subtree)
            {
                Assert.True(node.X > section.X, $"Node '{node.Title}' left ({node.X}) not strictly inside section '{section.Title}' ({section.X})");
                Assert.True(node.Y > section.Y, $"Node '{node.Title}' top ({node.Y}) not strictly inside section '{section.Title}' ({section.Y})");
                Assert.True(node.X + node.Width < section.X + section.Width, $"Node '{node.Title}' right not strictly inside section '{section.Title}'");
                Assert.True(node.Y + node.Height < section.Y + section.Height, $"Node '{node.Title}' bottom not strictly inside section '{section.Title}'");
            }
        }

        AssertNoOverlapAndInBounds(map);
    }

    [Fact]
    public async Task HasActiveTasks_marks_only_people_with_open_tasks_and_splits_list_detail_text()
    {
        var owed = Add("Sam", "Ops", email: "sam@example.test");
        var waitingOnly = Add("Jo", "Ops", email: "jo@example.test");
        var idle = Add("Pat", "Ops", manager: "dana.lee@example.test", email: "pat@example.test");

        AddTask(owed);
        AddTask(owed);
        AddTask(owed, waiting: true);
        AddTask(waitingOnly, waiting: true);

        var vm = await OpenMap();

        var owedRow = vm.Rows.Single(r => r.Id == owed.Id);
        var waitingRow = vm.Rows.Single(r => r.Id == waitingOnly.Id);
        var idleRow = vm.Rows.Single(r => r.Id == idle.Id);

        Assert.True(owedRow.HasActiveTasks);
        Assert.Equal("2 open", owedRow.ActiveCountText);
        Assert.Equal("sam@example.test · 1 waiting", owedRow.MutedDetailText);
        Assert.Equal("sam@example.test · 2 open · 1 waiting", owedRow.DetailText);

        Assert.False(waitingRow.HasActiveTasks);
        Assert.Equal(string.Empty, waitingRow.ActiveCountText);
        Assert.Equal("jo@example.test · 1 waiting", waitingRow.MutedDetailText);

        Assert.False(idleRow.HasActiveTasks);
        Assert.Equal("pat@example.test · No open tasks", idleRow.MutedDetailText);

        Assert.True(Node(vm, "Sam").HasActiveTasks);
        Assert.False(Node(vm, "Jo").HasActiveTasks);
        Assert.False(Node(vm, "Pat").HasActiveTasks);
        Assert.False(Node(vm, "Ops").HasActiveTasks);
        Assert.False(vm.Map.Nodes.Single(n => n.IsGhost).HasActiveTasks);
    }

    [Fact]
    public async Task Long_full_names_get_taller_cards_without_overlap()
    {
        Add("Short Name", "Ops", email: "short@example.test");
        Add("Alexandria Montgomery-Smythe", "Ops", email: "alexandria@example.test");
        Add("Pat", "Ops", manager: "alexandria.montgomery.smythe@example.test", email: "pat@example.test");

        var vm = await OpenMap();
        var shortNode = Node(vm, "Short Name");
        var longNode = Node(vm, "Alexandria Montgomery-Smythe");
        var ghostNode = vm.Map.Nodes.Single(n => n.IsGhost);

        Assert.Equal(shortNode.Height + 21, longNode.Height);
        Assert.True(ghostNode.Height > 96);
        AssertNoOverlapAndInBounds(vm.Map);
    }

    [Fact]
    public void TeamOrOrg_groups_angle_bracketed_email_by_corporate_domain()
    {
        var row = new ContactPageRow(
            Guid.NewGuid(),
            "Chan-Ho Lee",
            "Chan-Ho Lee · Lee, Chan-Ho <chan.ho@acme.example>",
            "Lee, Chan-Ho <chan.ho@acme.example>",
            activeCount: 1,
            waitingCount: 0,
            weight: 1.0,
            keys: ["Lee, Chan-Ho <chan.ho@acme.example>"]);

        var map = ContactsMapLayout.Build([row], ContactGroupMode.TeamOrOrg, new HashSet<string>());
        var acme = map.Nodes.Single(n => n.Kind == MapNodeKind.Group && n.Title == "Acme");
        Assert.Equal(["Chan-Ho Lee"], acme.Children.Select(n => n.Title));
        Assert.True(acme.Children[0].HasActiveTasks);
    }

    [Fact]
    public async Task Map_sections_and_members_follow_the_sort_mode()
    {
        Add("Ana", "Finance", weight: 3.0);
        var ben = Add("Ben", "Finance");
        var cy = Add("Cy", "Legal");
        var dee = Add("Dee", "Ops", weight: 2.0);
        AddTask(ben);
        AddTask(cy);
        AddTask(cy, waiting: true);
        AddTask(cy);
        AddTask(dee);

        var vm = await OpenMap();
        string[] Sections() => [.. vm.Map.Sections.Select(s => s.Title)];
        string[] Finance() => [.. vm.Map.Nodes.Single(n => n.Kind == MapNodeKind.Group && n.Title == "Finance").Children.Select(n => n.Title)];

        Assert.Equal(ContactSortMode.Priority, vm.SortMode);
        Assert.Equal(["Finance", "Ops", "Legal"], Sections());
        Assert.Equal(["Ana", "Ben"], Finance());

        vm.SortMode = ContactSortMode.MostTasks;
        Assert.Equal(["Legal", "Finance", "Ops"], Sections()); // Finance and Ops tie on tasks; Finance has the top weight
        Assert.Equal(["Ben", "Ana"], Finance());

        vm.SortMode = ContactSortMode.Name;
        Assert.Equal(["Finance", "Legal", "Ops"], Sections());
        Assert.Equal(["Ana", "Ben"], Finance());
        AssertNoOverlapAndInBounds(vm.Map);
    }

    [Fact]
    public void Person_cards_leave_room_for_two_line_names_titles_and_memos()
    {
        var plain = ContactsMapLayout.PersonHeight("Sam Rivers", null, null);
        var wrapped = ContactsMapLayout.PersonHeight("Alexandra Montgomery-Smith", "Senior Director of Finance Operations", "Prefers short updates before the Monday review");
        Assert.True(plain >= 62);
        Assert.Equal(plain + 21 + 2 * 18 + 10 + 2 * 18, wrapped);
    }

    private static List<MapNode> CollectSubtree(MapNode root)
    {
        var result = new List<MapNode> { root };
        foreach (var child in root.Children)
            result.AddRange(CollectSubtree(child));
        return result;
    }
}

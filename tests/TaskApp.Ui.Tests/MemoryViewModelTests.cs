using TaskApp.Core;
using TaskApp.Ui.Memory;

namespace TaskApp.Ui.Tests;

public class MemoryViewModelTests : IDisposable
{
    private readonly Harness _h = new();
    private readonly MemoryStore _memory;
    private readonly ContactStore _contacts;
    private readonly MemoryViewModel _vm;

    public MemoryViewModelTests()
    {
        _memory = new MemoryStore(_h.Store, _h.Clock);
        _contacts = new ContactStore(_h.Store);
        _vm = new MemoryViewModel(_h.Core, _memory, _contacts);
    }

    public void Dispose() => _h.Dispose();

    private Contact Person(string name, bool owner = false)
    {
        var now = _h.Clock.GetUtcNow();
        var contact = new Contact { Id = Guid.NewGuid(), DisplayName = name, IsOwner = owner, CreatedAt = now, UpdatedAt = now };
        _contacts.Add(contact);
        return contact;
    }

    /// <summary>Three tasks about "access", each corrected to Quick: one effort fact.</summary>
    private void CorrectThree()
    {
        foreach (var summary in new[] { "Grant access for Sam", "Remove access for Kim", "Restore access for Lee" })
            _h.Service.SetEffort(_h.Add(summary, effort: Effort.Large).Id, Effort.Quick);
    }

    private async Task Add(MemoryKind kind, string text, string gloss = "")
    {
        _vm.AddKind = kind;
        _vm.AddText = text;
        _vm.AddGloss = gloss;
        await _vm.AddAsync();
    }

    private IEnumerable<MemoryRow> Rows => _vm.Groups.SelectMany(g => g.Rows);
    private MemoryRow Row(string sentenceStart) => Rows.Single(r => r.Sentence.StartsWith(sentenceStart));

    [Fact]
    public async Task First_run_is_empty()
    {
        await _vm.LoadAsync();

        Assert.True(_vm.IsEmpty);
        Assert.Empty(_vm.Groups);
        Assert.False(_vm.LoadFailed);
    }

    [Fact]
    public async Task Opening_computes_effort_facts_and_why_lists_their_tasks()
    {
        CorrectThree();

        await _vm.LoadAsync();

        var row = Assert.Single(Rows);
        Assert.Equal("Tasks about \"access\": usually Quick for you (3 of 3 corrections).", row.Sentence);
        Assert.Equal("from 3 tasks · written by Task", row.Caption);
        Assert.False(row.CanEdit);
        _vm.StartEdit(row);
        Assert.False(row.IsEditing);
        _vm.ToggleWhy(row);
        Assert.True(row.ShowWhy);
        Assert.Equal(3, row.Why.Count);
        Assert.Contains(new EvidenceLine("Grant access for Sam", "you set it to Quick"), row.Why);
    }

    [Fact]
    public async Task Notes_are_grouped_by_kind_in_a_fixed_order()
    {
        CorrectThree();
        var lena = Person("Lena Fischer");
        Person("Alex Rivera", owner: true);
        await _vm.LoadAsync();
        Assert.Equal([new ContactChoice(lena.Id, "Lena Fischer")], _vm.Contacts);

        await Add(MemoryKind.Term, "Northgate", "a customer");
        await Add(MemoryKind.NotMine, "holiday rotas");
        _vm.AddContact = _vm.Contacts[0];
        await Add(MemoryKind.Person, "pricing proposals");
        await Add(MemoryKind.Work, "weekly numbers");
        await Add(MemoryKind.Role, "I run pricing for the north region.");

        Assert.Equal(["Your role", "Recurring work", "People", "Not yours", "Names", "Effort"],
            _vm.Groups.Select(g => g.Heading));
        Assert.Equal("Lena Fischer often asks for pricing proposals.", Row("Lena").Sentence);
        Assert.Equal("Northgate: a customer.", Row("Northgate").Sentence);
        Assert.Equal("by you", Row("Northgate").Caption);
        Assert.Equal("Note added.", _vm.Notice);
        Assert.Equal("", _vm.AddText);
    }

    [Fact]
    public async Task Owner_notes_come_first_in_their_group()
    {
        var task = _h.Add("Send the pricing deck", TaskState.Done);
        _memory.Add(new NoteFields(MemoryKind.Work, "board packs"), MemoryOrigin.Model,
            [new MemoryEvidence(task.Id, MemoryAction.Done, _h.Clock.GetUtcNow())]);
        _memory.Add(new NoteFields(MemoryKind.Work, "audits"), MemoryOrigin.Owner);

        await _vm.LoadAsync();

        Assert.Equal(["by you", "from 1 task · written by Task"], Assert.Single(_vm.Groups).Rows.Select(r => r.Caption));
    }

    [Fact]
    public async Task Adding_the_same_note_again_says_it_was_updated()
    {
        await Add(MemoryKind.Work, "pricing proposals");
        await Add(MemoryKind.Work, "Pricing proposal");

        Assert.Single(Rows);
        Assert.Equal("You already had that note, so it was updated.", _vm.Notice);
    }

    [Fact]
    public async Task Add_needs_every_field_and_a_telling_word()
    {
        _vm.AddKind = MemoryKind.Term;
        _vm.AddText = "Northgate";
        Assert.False(_vm.CanAdd);
        _vm.AddKind = MemoryKind.Person;
        Assert.False(_vm.CanAdd);

        await Add(MemoryKind.Work, "the and of");

        Assert.Equal("Use a word that says what it's about.", _vm.Error);
        Assert.Equal("the and of", _vm.AddText);
        Assert.Empty(_memory.All());
    }

    [Fact]
    public async Task A_contact_deleted_meanwhile_is_reported()
    {
        var lena = Person("Lena Fischer");
        await _vm.LoadAsync();
        _vm.AddContact = _vm.Contacts[0];
        _contacts.Delete(lena.Id);

        await Add(MemoryKind.Person, "pricing proposals");

        Assert.Equal("That contact is gone. Choose another.", _vm.Error);
        Assert.Null(_vm.AddContact);
        Assert.True(_vm.LacksContacts);
    }

    [Fact]
    public async Task Edit_rewrites_the_note_and_makes_it_the_owners()
    {
        var task = _h.Add("Send the pricing deck", TaskState.Done);
        _memory.Add(new NoteFields(MemoryKind.Work, "board packs"), MemoryOrigin.Model,
            [new MemoryEvidence(task.Id, MemoryAction.Done, _h.Clock.GetUtcNow())]);
        await _vm.LoadAsync();
        var row = Row("Board packs");
        _vm.StartEdit(row);
        Assert.Equal("board packs", row.Draft);

        row.Draft = "board reports";
        await _vm.SaveEditAsync(row);

        Assert.Equal("Saved.", _vm.Notice);
        Assert.Equal("from 1 task · by you", Row("Board reports").Caption);
        Assert.False(Row("Board reports").IsEditing);
    }

    [Fact]
    public async Task Edit_into_another_of_your_notes_is_refused_and_keeps_the_typing()
    {
        await Add(MemoryKind.Work, "audits");
        await Add(MemoryKind.Work, "budgets");
        var row = Row("Budgets");
        _vm.StartEdit(row);
        row.Draft = "audit";

        await _vm.SaveEditAsync(row);

        Assert.Equal("Another of your notes already says that.", _vm.Error);
        Assert.True(Row("Budgets").IsEditing);
        Assert.Equal("audit", Row("Budgets").Draft);
    }

    [Fact]
    public async Task Pin_and_unpin()
    {
        CorrectThree();
        await _vm.LoadAsync();

        await _vm.TogglePinAsync(Rows.Single());
        Assert.Equal("from 3 tasks · written by Task · pinned", Rows.Single().Caption);

        await _vm.TogglePinAsync(Rows.Single());
        Assert.False(Rows.Single().Pinned);
    }

    [Fact]
    public async Task Deleting_an_effort_fact_sticks()
    {
        CorrectThree();
        await _vm.LoadAsync();

        await _vm.DeleteAsync(Rows.Single());
        Assert.Equal("Deleted. Task won't write it again until you reset.", _vm.Notice);
        await _vm.LoadAsync();

        Assert.True(_vm.IsEmpty);
    }

    [Fact]
    public async Task Acting_on_a_note_that_is_gone_says_so()
    {
        await Add(MemoryKind.Work, "audits");
        var row = Rows.Single();
        _memory.Delete(row.Id);

        await _vm.TogglePinAsync(row);
        Assert.Equal("That note is gone.", _vm.Error);
        await _vm.DeleteAsync(row);
        Assert.Equal("That note is gone.", _vm.Error);
        _vm.StartEdit(row);
        await _vm.SaveEditAsync(row);
        Assert.Equal("That note is gone.", _vm.Error);
        Assert.True(_vm.IsEmpty);
    }

    [Theory]
    [InlineData(false, 1, "Reset. Your own notes are still here.")]
    [InlineData(true, 0, "Reset. All notes are deleted.")]
    public async Task Reset_removes_Tasks_notes_and_the_owners_only_when_asked(bool alsoMine, int left, string notice)
    {
        CorrectThree();
        await Add(MemoryKind.Work, "audits");
        await _vm.LoadAsync();
        await _vm.TogglePinAsync(Row("Tasks about"));
        _vm.ConfirmingReset = true;
        _vm.AlsoMine = alsoMine;

        await _vm.ResetAsync();

        Assert.Equal(left, Rows.Count());
        Assert.Equal(notice, _vm.Notice);
        Assert.False(_vm.ConfirmingReset);
        Assert.False(_vm.AlsoMine);
    }

    [Theory]
    [InlineData(MemoryWrite.Deleted, true, "You deleted that note before, so it wasn't added.")]
    [InlineData(MemoryWrite.Full, true, "You have 40 notes of your own. Delete a note to add one.")]
    [InlineData(MemoryWrite.Full, false, "Editing this makes it yours, and you have 40 already. Delete one of yours first.")]
    public void Refusals_are_in_plain_words(MemoryWrite outcome, bool adding, string error) =>
        Assert.Equal(("", error), MemoryViewModel.Describe(outcome, adding));

    [Fact]
    public async Task Your_own_deleted_note_can_be_added_again()
    {
        await Add(MemoryKind.Work, "audits");
        await _vm.DeleteAsync(Rows.Single());
        Assert.Equal("Deleted.", _vm.Notice);

        await Add(MemoryKind.Work, "audits");

        Assert.Equal("Note added.", _vm.Notice);
        Assert.Single(Rows);
    }

    [Fact]
    public async Task A_person_note_keeps_its_contact_and_the_owner_is_not_offered()
    {
        Person("Alex Rivera", owner: true);
        var lena = Person("Lena Fischer");
        await _vm.LoadAsync();
        _vm.AddContact = Assert.Single(_vm.Contacts);

        await Add(MemoryKind.Person, "pricing proposals");

        Assert.Equal("Note added.", _vm.Notice);
        Assert.Equal(lena.Id, Assert.Single(_memory.All()).Note.Fields.ContactId);
    }

    [Fact]
    public async Task A_reload_keeps_a_half_typed_edit_and_the_last_result()
    {
        await Add(MemoryKind.Work, "audits");
        var row = Rows.Single();
        _vm.StartEdit(row);
        row.Draft = "audit pla";

        await _vm.LoadAsync();

        Assert.True(Rows.Single().IsEditing);
        Assert.Equal("audit pla", Rows.Single().Draft);
        Assert.Equal("Note added.", _vm.Notice);
    }

    [Fact]
    public async Task Actions_are_off_while_busy_and_a_reload_waits_its_turn()
    {
        await Add(MemoryKind.Work, "audits");
        _vm.AddText = "budgets";
        Task pin, load;
        using (_h.HoldStore())
        {
            pin = _vm.TogglePinAsync(Rows.Single());
            Assert.False(_vm.IsIdle);
            Assert.False(_vm.CanAdd);
            load = _vm.LoadAsync();
        }
        await Task.WhenAll(pin, load);

        Assert.True(_vm.CanAdd);
        Assert.True(Rows.Single().Pinned);
    }

    [Theory]
    [InlineData(MemoryKind.Role, 200)]
    [InlineData(MemoryKind.Work, 40)]
    [InlineData(MemoryKind.NotMine, 40)]
    [InlineData(MemoryKind.Term, 40)]
    public async Task Typed_text_has_a_length_limit(MemoryKind kind, int max)
    {
        await Add(kind, new string('x', max + 1), "a customer");
        Assert.Equal($"Keep it to {max} characters or fewer.", _vm.Error);
        Assert.Empty(_memory.All());

        await Add(kind, new string('x', max), "a customer");
        Assert.Equal("Note added.", _vm.Notice);
        Assert.Equal(max, _vm.AddMaxLength);
        Assert.Equal(max, Rows.Single().MaxLength);
    }

    [Fact]
    public async Task A_long_meaning_or_edit_is_refused()
    {
        await Add(MemoryKind.Term, "Northgate", new string('x', 41));
        Assert.Equal("Keep it to 40 characters or fewer.", _vm.Error);

        await Add(MemoryKind.Work, "audits");
        var row = Rows.Single();
        _vm.StartEdit(row);
        row.Draft = new string('x', 41);
        await _vm.SaveEditAsync(row);

        Assert.Equal("Keep it to 40 characters or fewer.", _vm.Error);
        Assert.Equal("Audits: recurring work.", Rows.Single().Sentence);
    }

    [Fact]
    public void Why_has_one_line_per_task_even_when_one_cannot_be_read()
    {
        var task = _h.Add("Send the pricing deck", TaskState.Done);
        var at = _h.Clock.GetUtcNow();
        var added = _memory.Add(new NoteFields(MemoryKind.Work, "board packs"), MemoryOrigin.Model,
        [
            new MemoryEvidence(task.Id, MemoryAction.Done, at), new MemoryEvidence(task.Id, MemoryAction.Effort, at),
        ]);
        var entry = _memory.All().Single(e => e.Note.Id == added.Id);

        Assert.Equal([new EvidenceLine("Send the pricing deck", "done, you set it to Medium")],
            MemoryViewModel.WhyLines(entry, _h.Service.Get).Select(l => l with { What = Sorted(l.What) }));
        var gone = Assert.Single(MemoryViewModel.WhyLines(entry, _ => null));
        Assert.Equal("A task that can't be read", gone.Summary);
        Assert.Equal("No tasks behind it.", new MemoryRow(entry, []).NoWhy);

        static string Sorted(string what) => string.Join(", ", what.Split(", ").Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task A_failed_read_shows_as_failed_and_a_failed_write_as_an_error()
    {
        await Add(MemoryKind.Work, "audits");
        var row = Rows.Single();
        _h.Clock.Broken = true;

        await _vm.TogglePinAsync(row);
        Assert.Equal("Couldn't pin that. Try again.", _vm.Error);
        await _vm.LoadAsync();
        Assert.True(_vm.LoadFailed);
        Assert.False(_vm.IsEmpty);

        _h.Clock.Broken = false;
        await _vm.LoadAsync();
        Assert.False(_vm.LoadFailed);
    }

    [Fact]
    public async Task Reset_cancels_a_learning_pass_in_flight()
    {
        var interrupted = 0;
        var vm = new MemoryViewModel(_h.Core, _memory, _contacts, () => interrupted++);

        await vm.ResetAsync();

        Assert.Equal(1, interrupted);
    }
}

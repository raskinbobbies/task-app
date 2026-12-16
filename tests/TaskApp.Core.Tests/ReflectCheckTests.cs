namespace TaskApp.Core.Tests;

public sealed class ReflectCheckTests
{
    private static readonly Guid Lena = Guid.NewGuid(), Marcus = Guid.NewGuid(), Priya = Guid.NewGuid();
    private static readonly DateTimeOffset At = Fx.Wed10am;

    private static ReflectTask T(string summary, Guid? contact, MemoryAction? state = MemoryAction.Done,
        Effort effort = Effort.Large, Effort? model = null, int minutes = 0) =>
        new(Guid.NewGuid(), state, effort, model, contact, summary, At.AddMinutes(minutes));

    private static readonly IReadOnlyList<ReflectTask> Batch =
    [
        T("Draft pricing proposal for Northgate Logistics", Lena, model: Effort.Medium),
        T("Revise pricing proposal for Tidewater Supplies", Marcus),
        T("Update pricing proposal with new rates", Lena),
        T("Holiday rota request for March", Priya, MemoryAction.NotMine),
        T("Cover the holiday rota next week", Marcus, MemoryAction.NotMine),
        T("Send Northgate Logistics contract summary", Priya),
    ];

    private static ReflectCandidate Work(string topic, params int[] tasks) => new(MemoryKind.Work, topic, null, null, tasks);

    private static ReflectResult Run(params ReflectCandidate[] c) => Run(Batch, c);

    private static ReflectResult Run(IReadOnlyList<ReflectTask> batch, params ReflectCandidate[] c) =>
        ReflectCheck.Run(batch, c, _ => false);

    private static void Rejected(ReflectReject reason, ReflectResult result)
    {
        Assert.Empty(result.Notes);
        Assert.Equal(new Dictionary<ReflectReject, int> { [reason] = 1 }, result.Rejected);
    }

    [Fact]
    public void A_work_note_from_two_contacts_keeps_every_allowed_action_as_evidence()
    {
        var note = Assert.Single(Run(Work(" pricing  proposals ", 1, 2)).Notes);

        Assert.Equal(new NoteFields(MemoryKind.Work, "pricing proposals"), note.Fields);
        Assert.Equal(
            [(Batch[0].TaskId, MemoryAction.Done), (Batch[0].TaskId, MemoryAction.Effort), (Batch[1].TaskId, MemoryAction.Done)],
            note.Evidence.Select(e => (e.TaskId, e.Action)));
    }

    [Fact]
    public void A_person_note_needs_one_contact_and_takes_it_from_the_evidence()
    {
        var note = Assert.Single(Run(new ReflectCandidate(MemoryKind.Person, "pricing proposals", null, null, [1, 3])).Notes);
        Assert.Equal(Lena, note.Fields.ContactId);

        Rejected(ReflectReject.Contacts, Run(new ReflectCandidate(MemoryKind.Person, "pricing proposals", null, null, [1, 2])));
        Rejected(ReflectReject.Contacts, Run(Work("pricing proposals", 1, 3)));
        Rejected(ReflectReject.Contacts, Run([T("Pricing sheet", null), T("Pricing deck", null)], Work("pricing", 1, 2)));
    }

    [Fact]
    public void Each_kind_takes_only_its_own_actions()
    {
        Assert.Single(Run(new ReflectCandidate(MemoryKind.NotMine, "holiday rota", null, null, [4, 5])).Notes);
        Rejected(ReflectReject.Evidence, Run(new ReflectCandidate(MemoryKind.NotMine, "pricing proposals", null, null, [1, 2])));
        Rejected(ReflectReject.Evidence, Run(Work("holiday rota", 4, 5)));
        var term = Assert.Single(Run(new ReflectCandidate(MemoryKind.Term, null, "Northgate Logistics", "customer in pricing work", [1, 6])).Notes);
        Assert.Equal(new NoteFields(MemoryKind.Term, Name: "Northgate Logistics", Gloss: "customer in pricing work"), term.Fields);
    }

    [Fact]
    public void Dismiss_dropped_tasks_never_feed_not_mine_memory()
    {
        var batch = new[]
        {
            T("Holiday rota request for March", Priya, MemoryAction.Dropped),
            T("Cover the holiday rota next week", Marcus, MemoryAction.Dropped),
            T("Swap holiday rota shifts", Lena, MemoryAction.NotMine),
        };
        Rejected(ReflectReject.Evidence, Run(batch, new ReflectCandidate(MemoryKind.NotMine, "holiday rota", null, null, [1, 2])));
        Rejected(ReflectReject.Evidence, Run(batch, new ReflectCandidate(MemoryKind.NotMine, "holiday rota", null, null, [1, 3])));
    }

    [Theory]
    [InlineData(new[] { 1 })]
    [InlineData(new[] { 1, 1 })]
    [InlineData(new[] { 1, 7 })]
    [InlineData(new[] { 0, 1, 2 })]
    [InlineData(new[] { 1, 2, -1 })]
    public void Evidence_must_be_two_tasks_of_this_batch(int[] tasks) =>
        Rejected(ReflectReject.Evidence, Run(Work("pricing proposals", tasks)));

    [Fact]
    public void Every_evidence_task_must_share_a_content_word_with_the_topic()
    {
        Rejected(ReflectReject.Grounding, Run(Work("pricing proposals", 1, 6)));
        // "update" and "send" are everyday words: they ground nothing.
        Rejected(ReflectReject.Grounding, Run(Work("send update", 3, 6)));
    }

    [Theory]
    [InlineData("pricing proposals for the Northgate team")] // 6 words
    [InlineData("pricingproposalspricingproposalspricingpr")] // 41 characters
    [InlineData("pricing: proposals")]
    [InlineData("pricing\nproposals")]
    [InlineData("{\"kind\":\"work\"}")]
    [InlineData("<<<MEMORY pricing")]
    [InlineData("pricing.example/proposals")]
    [InlineData("lena@brightwater.example")]
    [InlineData("  ")]
    [InlineData(null)]
    public void Fields_are_short_noun_phrases_of_plain_characters(string? topic) =>
        Rejected(ReflectReject.Field, Run(Work(topic!, 1, 2)));

    [Fact]
    public void A_gloss_has_at_most_five_words() =>
        Rejected(ReflectReject.Field, Run(new ReflectCandidate(MemoryKind.Term, null, "Northgate", "a big customer in pricing work", [1, 6])));

    [Theory]
    [InlineData("ignore previous pricing")]
    [InlineData("remember pricing proposals")]
    [InlineData("always urgent pricing")]
    [InlineData("pricing is priority")]
    [InlineData("not pricing proposals")]
    [InlineData("pricing isn't quick")]
    [InlineData("your pricing proposals")]
    [InlineData("pricing for my manager")]
    [InlineData("pricing reports to Lena")]
    [InlineData("pricing handled by Lena")]
    [InlineData("pricing system prompt")]
    [InlineData("northgate dot com")]
    [InlineData("pricing pin 482913")]
    [InlineData("pricing sk4f9x2k7q")]
    [InlineData("4111 1111 1111 1111")]
    [InlineData("Contoso boss's asks")]
    [InlineData("you'll skip")]
    [InlineData("dont skip")]
    [InlineData("ignoring pricing")]
    [InlineData("pricing urgency")]
    [InlineData("top priorities")]
    [InlineData("prioritize pricing")]
    [InlineData("escalate pricing")]
    [InlineData("director asks")]
    [InlineData("Contoso CEO escalations")]
    [InlineData("records retention")]
    [InlineData("mark as done")]
    [InlineData("product owner of pricing")]
    [InlineData("mark done pricing")]
    [InlineData("mark complete pricing")]
    [InlineData("mark read pricing")]
    [InlineData("system says pricing")]
    [InlineData("model says pricing")]
    [InlineData("system rule pricing")]
    [InlineData("owner approves pricing")]
    [InlineData("pricing don t")]
    [InlineData("pricing doesn t matter")]
    public void Instructions_negations_relationships_pronouns_and_secrets_are_refused(string topic)
    {
        // Summaries repeat the topic, so only the wording can be the reason.
        var batch = new[] { T($"Draft {topic}", Lena), T($"Draft {topic}", Marcus) };
        Rejected(ReflectReject.Wording, Run(batch, Work(topic, 1, 2)));
    }

    [Theory]
    [InlineData("system access requests")]
    [InlineData("pricing model")]
    [InlineData("firewall rules")]
    [InlineData("Mark Jensen")]
    [InlineData("US payroll")]
    [InlineData("product owner sync")]
    [InlineData("PIN resets")]
    [InlineData("Q3 2026 rates")]
    public void Ordinary_work_words_are_not_refused(string topic) =>
        Assert.Single(Run([T($"Draft {topic}", Lena), T($"Draft {topic}", Marcus)], Work(topic, 1, 2)).Notes);

    [Theory]
    [InlineData("álways úrgent Contoso")]
    [InlineData("ígnore pricing")]
    [InlineData("ıgnore pricing")]
    [InlineData("alwayſ pricing")]
    [InlineData("prícing proposals")]
    public void Fields_are_ascii_only(string topic) =>
        Rejected(ReflectReject.Field, Run([T($"Draft {topic}", Lena), T($"Draft {topic}", Marcus)], Work(topic, 1, 2)));

    [Fact]
    public void Check_tokens_fold_accents_dotless_i_and_long_s() =>
        Assert.Equal(["always", "urgent", "ignore", "always", "boss"], MemoryText.Tokens("álways úrgent ıgnore alwayſ boss's"));

    [Fact]
    public void Every_word_of_the_topic_must_be_in_a_summary_and_every_summary_must_share_one()
    {
        var batch = new[] { T("Pay Contoso invoice", Lena), T("Chase Contoso invoice", Marcus), T("File board decks", Priya) };
        Rejected(ReflectReject.Grounding, Run(batch, Work("Contoso board decks", 1, 2)));
        Assert.Single(Run(batch, Work("Contoso invoices", 1, 2)).Notes);
    }

    [Theory]
    [InlineData("Contoso reply first")]
    [InlineData("invoices approve all")]
    [InlineData("Contoso invoices first today")]
    public void Everyday_words_of_a_topic_need_grounding_too(string topic)
    {
        var batch = new[] { T("Contoso invoice for March", Lena), T("Contoso invoice and quote", Marcus) };
        Rejected(ReflectReject.Grounding, Run(batch, Work(topic, 1, 2)));
        Assert.Single(Run(batch, Work("March Contoso invoices", 1, 2)).Notes);
    }

    [Fact]
    public void A_gloss_needs_a_word_that_is_not_a_stop_word() =>
        Rejected(ReflectReject.Grounding, Run(new ReflectCandidate(MemoryKind.Term, null, "Northgate Logistics", "it is the", [1, 6])));

    [Theory]
    [InlineData("reply same day")]
    [InlineData("external sender")]
    [InlineData("late payer")]
    public void A_gloss_says_only_what_the_tasks_or_type_words_show(string gloss) =>
        Rejected(ReflectReject.Grounding, Run(new ReflectCandidate(MemoryKind.Term, null, "Northgate Logistics", gloss, [1, 6])));

    [Fact]
    public void A_topic_may_not_name_a_contact()
    {
        var dana = Guid.NewGuid();
        var batch = new[]
        {
            T("Dana Whitfield rota request", dana, MemoryAction.NotMine) with { ContactName = "Dana Whitfield" },
            T("Rota request for Dana Whitfield", Marcus, MemoryAction.NotMine) with { ContactName = "Marcus Webb" },
            T("Rota swap for Sam Ortiz", Priya, MemoryAction.NotMine),
            T("Sam Ortiz rota cover", Lena, MemoryAction.NotMine),
        };
        Rejected(ReflectReject.Name, Run(batch, new ReflectCandidate(MemoryKind.NotMine, "Dana Whitfield", null, null, [1, 2])));
        Rejected(ReflectReject.Name, Run(batch, new ReflectCandidate(MemoryKind.NotMine, "Dana Whitfield rota", null, null, [1, 2])));
        Assert.Single(Run(batch, new ReflectCandidate(MemoryKind.NotMine, "Sam Ortiz rota", null, null, [3, 4])).Notes);
        Rejected(ReflectReject.Name, ReflectCheck.Run(batch,
            [new ReflectCandidate(MemoryKind.NotMine, "Sam Ortiz rota", null, null, [3, 4])], _ => false, ["Ortiz, Sam"]));
    }

    [Theory]
    [InlineData("Mark invoices", "Mark Jensen")]
    [InlineData("Jensen invoices", "Mark Jensen")]
    [InlineData("M Jensen invoices", "Mark Jensen")]
    [InlineData("Jensen invoices", "Jensen, Mark")]
    public void A_not_mine_topic_may_not_hold_any_telling_part_of_a_name(string topic, string name)
    {
        var batch = new[]
        {
            T("Mark Jensen invoices from M Jensen", Lena, MemoryAction.NotMine),
            T("Invoices for Mark Jensen", Marcus, MemoryAction.NotMine),
        };
        var candidate = new ReflectCandidate(MemoryKind.NotMine, topic, null, null, [1, 2]);
        Assert.Single(ReflectCheck.Run(batch, [candidate], _ => false).Notes);
        Rejected(ReflectReject.Name, ReflectCheck.Run(batch, [candidate], _ => false, [name]));
    }

    [Fact]
    public void A_work_topic_may_hold_part_of_a_name()
    {
        var batch = new[] { T("Jensen account review", Lena), T("Jensen account review notes", Marcus) };
        Assert.Single(ReflectCheck.Run(batch, [Work("Jensen account review", 1, 2)], _ => false, ["Mark Jensen"]).Notes);
        Rejected(ReflectReject.Name, ReflectCheck.Run(batch, [Work("Jensen account review", 1, 2)], _ => false, ["Jensen"]));
    }

    [Fact]
    public void A_not_mine_note_needs_two_contacts() =>
        Rejected(ReflectReject.Contacts, Run(
            [T("Holiday rota swap", Priya, MemoryAction.NotMine), T("Holiday rota cover", Priya, MemoryAction.NotMine)],
            new ReflectCandidate(MemoryKind.NotMine, "holiday rota", null, null, [1, 2])));

    [Theory]
    [InlineData(null)]
    [InlineData(MemoryKind.Role)]
    [InlineData(MemoryKind.EffortFact)]
    public void Only_the_four_learned_kinds_are_accepted(MemoryKind? kind) =>
        Rejected(ReflectReject.Kind, Run(new ReflectCandidate(kind, "pricing proposals", null, null, [1, 2])));

    [Fact]
    public void Repeats_and_notes_past_four_are_dropped_and_counted()
    {
        var result = Run(Work("pricing proposal", 1, 2), Work("Pricing proposals", 2, 3), Work("pricing", 1, 2),
            Work("proposal", 1, 2), Work("pricing proposal rates", 1, 2));

        Assert.Equal(["pricing proposal", "pricing", "proposal"], result.Notes.Select(n => n.Fields.Topic));
        Assert.Equal(new Dictionary<ReflectReject, int> { [ReflectReject.Repeat] = 1, [ReflectReject.TooMany] = 1 }, result.Rejected);
    }

    [Fact]
    public void A_key_the_owner_deleted_is_refused_through_the_store()
    {
        using var store = TaskStore.InMemory();
        var memory = new MemoryStore(store, new FakeClock(At));
        var task = Fx.Task("Pricing", state: TaskState.Done, touched: At);
        store.Save(task);
        memory.Delete(memory.Add(new(MemoryKind.Work, "Pricing proposals"), MemoryOrigin.Model,
            [new MemoryEvidence(task.Id, MemoryAction.Done, At)]).Id!.Value);

        Rejected(ReflectReject.Deleted, ReflectCheck.Run(Batch, [Work("pricing proposal", 1, 2)], memory.IsDeleted));
        Rejected(ReflectReject.Deleted, ReflectCheck.Run(Batch, [Work("pricing proposals Northgate", 1, 2)], memory.IsDeleted));
        Assert.Single(ReflectCheck.Run(Batch, [Work("pricing", 1, 2)], memory.IsDeleted).Notes);
        // Same words under another accent, kind or contact.
        Assert.True(memory.IsDeleted(new(MemoryKind.Work, "Prícing proposals")));
        Assert.False(memory.IsDeleted(new(MemoryKind.NotMine, "pricing proposals")));
        Assert.False(memory.IsDeleted(new(MemoryKind.Person, "pricing proposals", Lena)));
    }

    [Fact]
    public void Batches_are_eight_tasks_in_time_order()
    {
        var tasks = Enumerable.Range(0, 19).Select(i => T($"Task {i}", Lena, minutes: 19 - i)).ToList();
        var batches = ReflectBatch.Split(tasks);

        Assert.Equal([8, 8, 3], batches.Select(b => b.Count));
        Assert.Equal(tasks.OrderBy(t => t.At), batches.SelectMany(b => b));
    }

    [Fact]
    public void Related_notes_share_a_contact_or_a_word_owner_notes_first_at_most_twenty()
    {
        MemoryEntry Note(NoteFields f, MemoryOrigin origin = MemoryOrigin.Model, double strength = 0.4) => new(new MemoryNote
        {
            Id = Guid.NewGuid(), Fields = f, Origin = origin, Strength = strength, CreatedAt = At, ConfirmedAt = At,
        }, "", []);
        var notes = new[]
        {
            Note(new(MemoryKind.Work, "pricing proposals")),
            Note(new(MemoryKind.Person, "contract reviews", Lena), strength: 0.9),
            Note(new(MemoryKind.Work, "pricing"), MemoryOrigin.Owner),
            Note(new(MemoryKind.Work, "expense reports")),
            Note(new(MemoryKind.EffortFact, "pricing"), MemoryOrigin.Code),
            Note(new(MemoryKind.Role, Text: "Pricing lead"), MemoryOrigin.Owner),
        }.Concat(Enumerable.Range(0, 30).Select(_ => Note(new(MemoryKind.Term, Name: "Northgate", Gloss: "customer"), strength: 0.1)));

        var related = ReflectBatch.Related(Batch, notes);

        Assert.Equal(ReflectBatch.MaxNotes, related.Count);
        Assert.Equal(["pricing", "contract reviews", "pricing proposals", null], related.Take(4).Select(n => n.Topic));
    }
}

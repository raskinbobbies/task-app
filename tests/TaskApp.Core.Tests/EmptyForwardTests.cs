using TaskApp.Core;

namespace TaskApp.Core.Tests;

/// <summary>An empty forward's ask (docs/EXTRACTION.md, "Empty forwards"): the forwarder asks, and it waits in triage.</summary>
public class EmptyForwardTests : IDisposable
{
    private readonly TaskStore _store = TaskStore.InMemory();
    private readonly TaskService _svc;

    public EmptyForwardTests() =>
        _svc = new TaskService(_store, new CoreOptions { OwnerAddresses = ["me@example.test"] }, new FakeClock(Fx.Wed10am.AddHours(1)));

    public void Dispose() => _store.Dispose();

    private static readonly string Body = EmptyForward.Note(new DateTime(2025, 12, 8, 9, 30, 0)) + "\n\nHi Lena, could you send the deck?";

    private static SourceMessage Forward(string subject = "FW: Quarterly deck", string body = "") =>
        Fx.Msg(conversation: "c1", at: Fx.Wed10am.AddHours(1), subject: subject) with { Body = body.Length > 0 ? body : Body };

    [Fact]
    public void The_requester_is_the_forwarder_never_the_forwarded_text_s_author()
    {
        var m = Forward();
        var t = _svc.Ingest(m, Result(m, Fx.Ask(m, requester: "Lena Fischer"))).Single().Task!;
        Assert.Equal("Sam Rivers", t.Requester);
    }

    [Fact]
    public void Its_ask_waits_in_triage_instead_of_merging_into_an_open_task_of_the_thread()
    {
        var first = Fx.Msg(conversation: "c1");
        var open = _svc.Ingest(first, Result(first, Fx.Ask(first))).Single().Task!;
        _svc.Keep(open.Id);

        var m = Forward();
        var r = _svc.Ingest(m, Result(m, Fx.Ask(m, summary: "Send the deck to Lena"))).Single();
        Assert.Equal(IngestOutcome.Created, r.Outcome);
        Assert.Equal((TaskState.New, "c1"), (r.Task!.State, r.Task.ConversationId));
        Assert.Contains(r.Task.Id, _svc.TriageQueue().Select(t => t.Id));
        Assert.Single(_store.Get(open.Id)!.SourceIds);
    }

    [Fact]
    public void The_same_mail_without_the_note_or_the_forward_subject_merges_as_before()
    {
        var first = Fx.Msg(conversation: "c1");
        _svc.Ingest(first, Result(first, Fx.Ask(first)));
        foreach (var m in new[] { Forward(subject: "RE: Quarterly deck"), Forward(body: "Hi Lena, could you send the deck?") })
            Assert.Equal(IngestOutcome.Updated, _svc.Ingest(m, Result(m, Fx.Ask(m))).Single().Outcome);
    }

    [Fact]
    public void A_forward_after_not_mine_ingests_while_an_older_backlog_forward_attaches_to_closed()
    {
        var first = Fx.Msg(conversation: "c1");
        _svc.NotMine(_svc.Ingest(first, Result(first, Fx.Ask(first))).Single().Task!.Id);
        // Received at or before ClosedAt: attaches without reopening or duplicating.
        var backlog = Forward();
        Assert.Equal(IngestOutcome.AttachedToClosed, _svc.Ingest(backlog, Result(backlog, Fx.Ask(backlog))).Single().Outcome);
        // Received after ClosedAt: a fresh ask on the thread ingests normally into triage.
        var newer = Forward() with { ReceivedAt = Fx.Wed10am.AddHours(2) };
        Assert.Equal(IngestOutcome.Created, _svc.Ingest(newer, Result(newer, Fx.Ask(newer))).Single().Outcome);
    }

    [Fact]
    public void A_forward_read_late_after_its_thread_was_closed_attaches_without_reopening()
    {
        var first = Fx.Msg(conversation: "c1");
        _svc.Done(_svc.Ingest(first, Result(first, Fx.Ask(first))).Single().Task!.Id);
        var m = Forward();
        Assert.Equal(IngestOutcome.AttachedToClosed, _svc.Ingest(m, Result(m, Fx.Ask(m))).Single().Outcome);
        Assert.Empty(_svc.TriageQueue());
    }

    [Theory]
    [InlineData("FW: x", true)]
    [InlineData("Fwd: x", true)]
    [InlineData("wg: x", true)]
    [InlineData("TR : x", true)]
    [InlineData("RE: FW: x", true)]
    [InlineData("Re: Aw: Fwd: x", true)]
    [InlineData("[EXTERNAL] FW: x", true)]
    [InlineData("RE: [Ext] FW: x", true)]
    [InlineData("[EXTERNAL] RE: x", false)]
    [InlineData("RE: x", false)]
    [InlineData("Forward planning", false)]
    [InlineData("Trial run", false)]
    public void Forward_subjects(string subject, bool forward) => Assert.Equal(forward, EmptyForward.IsForwardSubject(subject));

    [Fact]
    public void Dates_count_from_the_forwarded_message_or_not_at_all()
    {
        Assert.Equal(new DateTimeOffset(2025, 12, 8, 9, 30, 0, TimeSpan.Zero), EmptyForward.DateAnchor(Forward()));
        Assert.Null(EmptyForward.DateAnchor(Forward(body: EmptyForward.Note(null) + "\n\nSend it.")));
        // A misread date: after the mail came, or over a year before it.
        Assert.Null(EmptyForward.DateAnchor(Forward(body: EmptyForward.Note(new DateTime(2025, 12, 12, 9, 0, 0)) + "\n\nSend it.")));
        Assert.Null(EmptyForward.DateAnchor(Forward(body: EmptyForward.Note(new DateTime(2024, 11, 1, 9, 0, 0)) + "\n\nSend it.")));
        var plain = Fx.Msg();
        Assert.Equal(plain.ReceivedAt, EmptyForward.DateAnchor(plain));
    }

    [Fact]
    public void The_owner_s_own_empty_forward_in_the_inbox_is_empty_as_before()
    {
        var mine = Forward() with { FromAddress = "Me@Example.test" };
        Assert.Equal("", EmptyForward.WithoutOwnForward(mine, _svc.Options).Body);
        Assert.Equal(Body, EmptyForward.WithoutOwnForward(Forward(), _svc.Options).Body);
    }

    private static ExtractionResult Result(SourceMessage m, ExtractedAsk a) => new(m.SourceId, ExtractionStatus.Completed, [a], null);
}

using System.Diagnostics;
using TaskApp.Core;

namespace TaskApp.Core.Tests;

public sealed class TaskSearchTests : IDisposable
{
    private readonly TaskStore _store = TaskStore.InMemory();
    private readonly ContactStore _contacts;

    public TaskSearchTests() => _contacts = new ContactStore(_store);

    public void Dispose() => _store.Dispose();

    private static string[] Summaries(IEnumerable<TaskItem> tasks) => tasks.Select(t => t.Summary).ToArray();

    private TaskItem Save(string summary, TaskState state = TaskState.Active, string? requester = null, string? notes = null,
        Guid? contact = null, DateTimeOffset? closed = null, string? address = null)
    {
        var task = Fx.Task(summary, requester, state: state) with
        {
            Notes = notes, ContactId = contact, ClosedAt = closed, RequesterAddress = address,
        };
        _store.Save(task);
        return task;
    }

    private Contact AddContact(string name, string? address = null, string? alias = null)
    {
        var contact = new Contact { Id = Guid.NewGuid(), DisplayName = name, CreatedAt = Fx.Wed10am, UpdatedAt = Fx.Wed10am };
        _contacts.Add(contact);
        if (address is not null)
            _contacts.AddKey(new ContactKey(contact.Id, ContactKeyKind.Address, address, ContactKeyOrigin.Auto, Fx.Wed10am));
        if (alias is not null)
            _contacts.AddKey(new ContactKey(contact.Id, ContactKeyKind.Alias, alias, ContactKeyOrigin.Owner, Fx.Wed10am));
        return contact;
    }

    [Theory]
    [InlineData("Zoë", "zoe")]
    [InlineData("ZOE", "zoe")]
    [InlineData("Crème Brûlée", "creme brulee")]
    [InlineData("café", "cafe")]       // "e" and a separate accent
    [InlineData("ＡＢＣ", "abc")]      // full-width letters
    [InlineData("", "")]
    public void Folds_case_and_accents(string text, string folded) => Assert.Equal(folded, TaskSearch.Fold(text));

    [Fact]
    public void Words_are_folded_distinct_and_capped()
    {
        Assert.Equal(["send", "zoe"], TaskSearch.Words("  Send   ZOË send "));
        Assert.Empty(TaskSearch.Words("   "));
        Assert.Empty(TaskSearch.Words(null));
        Assert.Equal(TaskSearch.MaxWords, TaskSearch.Words("a b c d e f g h i j k").Count);
    }

    [Fact]
    public void Finds_by_summary_and_note_ignoring_case_and_accents()
    {
        Save("Send the Crème brûlée recipe");
        Save("Book the room", notes: "Priya asked about the CAFÉ menu");
        Save("Unrelated thing");

        Assert.Equal(["Send the Crème brûlée recipe"], Summaries(_store.Search("creme BRULEE", null, closed: false, direction: null)));
        Assert.Equal(["Book the room"], Summaries(_store.Search("cafe", null, closed: false, direction: null)));
        Assert.Equal(["Book the room"], Summaries(_store.Search("café", null, closed: false, direction: null)));
    }

    [Fact]
    public void Every_word_must_match_but_in_any_field_and_any_order()
    {
        var sam = AddContact("Sam Rivers");
        Save("Send the staffing numbers", contact: sam.Id, requester: "Sam Rivers");
        Save("Send the invoice", requester: "Jonas Berg");

        Assert.Equal(["Send the staffing numbers"], Summaries(_store.Search("rivers send", null, closed: false, direction: null)));
        Assert.Empty(_store.Search("rivers invoice", null, closed: false, direction: null));
        Assert.Equal(2, _store.Search("send", null, closed: false, direction: null).Count);
        Assert.Equal(2, _store.Search("   ", null, closed: false, direction: null).Count);
    }

    [Fact]
    public void Finds_by_the_contact_name_alias_or_address_even_when_the_task_text_lacks_it()
    {
        var sam = AddContact("Samuel Rivers", address: "sam.rivers@example.test", alias: "Sammy");
        var other = AddContact("Jonas Berg");
        Save("Approve the invoice", contact: sam.Id);
        Save("Reply about Tuesday", contact: other.Id);

        foreach (var term in new[] { "rivers", "sammy", "SAM.RIVERS@example.test", "example.test approve" })
            Assert.Equal(["Approve the invoice"], Summaries(_store.Search(term, null, closed: false, direction: null)));
        Assert.Equal(["Reply about Tuesday"], Summaries(_store.Search("berg", null, closed: false, direction: null)));
    }

    [Fact]
    public void Finds_by_a_requester_without_a_contact()
    {
        Save("Fix the printer", requester: "Núria Vidal", address: "nuria@example.test");
        Assert.Single(_store.Search("nuria", null, closed: false, direction: null));
        Assert.Single(_store.Search("vidal", null, closed: false, direction: null));
        Assert.Single(_store.Search("example.test", null, closed: false, direction: null));
    }

    [Fact]
    public void Combines_with_the_contact_filter()
    {
        var sam = AddContact("Sam Rivers");
        var jonas = AddContact("Jonas Berg");
        Save("Send the deck", contact: sam.Id);
        Save("Send the budget", contact: jonas.Id);

        Assert.Equal(["Send the deck"], Summaries(_store.Search("send", sam.Id, closed: false, direction: null)));
        Assert.Equal(2, _store.Search("send", null, closed: false, direction: null).Count);
        Assert.Empty(_store.Search("budget", sam.Id, closed: false, direction: null));
    }

    [Theory]
    [InlineData("100%", "Raise the limit to 100% today")]
    [InlineData("a_b", "Rename a_b to c")]
    [InlineData(@"c:\temp", @"Clean c:\temp folder")]
    public void Percent_underscore_and_backslash_match_themselves(string term, string summary)
    {
        Save(summary);
        Save("Raise the limit to 1000 today");
        Save("Rename axb to c");
        Save("Clean cXtemp folder");
        Assert.Equal([summary], Summaries(_store.Search(term, null, closed: false, direction: null)));
    }

    [Fact]
    public void A_quote_or_sql_in_the_text_is_only_text()
    {
        Save("Tidy the O'Brien file");
        Assert.Single(_store.Search("o'brien", null, closed: false, direction: null));
        Assert.Empty(_store.Search("x'; DROP TABLE tasks; --", null, closed: false, direction: null));
        Assert.True(_store.Any());
    }

    [Fact]
    public void Open_and_closed_are_kept_apart_and_closed_come_newest_first()
    {
        Save("Open one");
        Save("Waiting one", TaskState.New);
        Save("Snoozed one", TaskState.Snoozed);
        var day = Fx.Wed10am;
        Save("Done old", TaskState.Done, closed: day.AddDays(-5));
        Save("Dropped new", TaskState.Dropped, closed: day);
        Save("Done mid", TaskState.Done, closed: day.AddDays(-2));

        Assert.Equal(["Open one", "Snoozed one", "Waiting one"], Summaries(_store.Search(null, null, closed: false, direction: null)).Order().ToArray());
        Assert.Equal(["Dropped new", "Done mid", "Done old"], Summaries(_store.Search("", null, closed: true, direction: null)));
        Assert.Equal(["Done mid"], Summaries(_store.Search("mid", null, closed: true, direction: null)));
    }

    [Fact]
    public void Closed_tasks_page_with_limit_and_offset()
    {
        for (var i = 0; i < 5; i++) Save($"Done {i}", TaskState.Done, closed: Fx.Wed10am.AddHours(i));
        Assert.Equal(["Done 4", "Done 3"], Summaries(_store.Search(null, null, closed: true, direction: null, limit: 2)));
        Assert.Equal(["Done 2", "Done 1"], Summaries(_store.Search(null, null, closed: true, direction: null, limit: 2, offset: 2)));
        Assert.Equal(["Done 0"], Summaries(_store.Search(null, null, closed: true, direction: null, limit: 2, offset: 4)));
    }

    [Fact]
    public void Ten_thousand_tasks_are_searched_fast_enough_without_an_index()
    {
        var contact = AddContact("Sam Rivers", address: "sam.rivers@example.test");
        _store.Atomic(() =>
        {
            for (var i = 0; i < 10_000; i++)
                _store.Save(Fx.Task($"Task number {i} about topic {i % 97} with café", "Sam Rivers",
                    state: i % 10 == 0 ? TaskState.Active : TaskState.Done) with
                {
                    Notes = "A longer note that goes on about quarterly planning and other things, " + i,
                    ContactId = i % 3 == 0 ? contact.Id : null,
                    ClosedAt = Fx.Wed10am.AddMinutes(-i),
                });
            return true;
        });

        _store.Search("warm up", null, closed: true, direction: null, 50); // JIT and statement cache
        var watch = Stopwatch.StartNew();
        var many = _store.Search("quarterly cafe rivers", null, closed: true, direction: null, 201);
        var none = _store.Search("no such words anywhere", null, closed: true, direction: null, 201);
        var open = _store.Search("topic 5", null, closed: false, direction: null);
        watch.Stop();

        Assert.Equal(201, many.Count);
        Assert.Empty(none);
        Assert.NotEmpty(open);
        Assert.True(watch.ElapsedMilliseconds < 1500, $"three searches took {watch.ElapsedMilliseconds} ms");
    }
}

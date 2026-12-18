using TaskApp.Core;
using TaskApp.Ui.Now;

namespace TaskApp.Ui.Tests;

public class ScheduleMeetingTests : IDisposable
{
    private readonly Harness _h = new(new CoreOptions { OwnerAddresses = ["alex@example.test"] });
    private readonly ContactStore _contacts;

    public ScheduleMeetingTests() => _contacts = new ContactStore(_h.Store);

    public void Dispose() => _h.Dispose();

    private sealed class Scheduler(MailOpenResult result) : IMeetingScheduler
    {
        public List<MeetingDraftRequest> Requests { get; } = [];
        public Task<MailOpenResult> OpenMeetingDraftAsync(MeetingDraftRequest request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            return Task.FromResult(result);
        }
    }

    private Contact AddContact(string name, string address, bool owner = false)
    {
        var c = new Contact
        {
            Id = Guid.NewGuid(), DisplayName = name, IsOwner = owner, CreatedAt = Harness.Wed10am, UpdatedAt = Harness.Wed10am,
        };
        _contacts.Add(c);
        _contacts.AddKey(new ContactKey(c.Id, ContactKeyKind.Address, address, ContactKeyOrigin.Auto, Harness.Wed10am));
        return c;
    }

    private async Task<(TaskDetailViewModel Vm, Scheduler Scheduler)> Open(TaskItem task, MailOpenResult result = MailOpenResult.Opened)
    {
        var vm = new TaskDetailViewModel(_h.Core, _h.Clock);
        var scheduler = new Scheduler(result);
        vm.UseMeetingScheduler(scheduler);
        await vm.OpenAsync(task.Id);
        return (vm, scheduler);
    }

    [Fact]
    public async Task The_invite_has_the_summary_the_mail_the_requesters_address_and_the_owner()
    {
        AddContact("Alex Rivera", "alex.rivera@example.test", owner: true);
        var sam = AddContact("Sam Rivers", "sam@example.test");
        var task = _h.Add("Plan the Q3 review", sourceId: "m1#2") with { ContactId = sam.Id };
        _h.Store.Save(task);
        var (vm, scheduler) = await Open(task);

        Assert.True(vm.CanScheduleMeeting);
        Assert.True(vm.CanMore);
        await vm.ScheduleMeetingCommand.ExecuteAsync(null);

        var r = Assert.Single(scheduler.Requests);
        Assert.Equal("Plan the Q3 review", r.Subject);
        Assert.Equal("m1", r.MailEntryId);
        Assert.Equal("sam@example.test", r.FallbackAttendeeEmail);
        Assert.Equal(["alex@example.test", "alex.rivera@example.test"], r.OwnerAddresses);
        Assert.Null(r.Body);
        Assert.Equal(TaskDetailViewModel.MeetingOpenedText, vm.Status);
        Assert.DoesNotContain(_h.Service.History(task.Id), e => e.Kind == TaskEventKind.Comment); // nothing written
    }

    [Fact]
    public async Task Only_the_owners_comments_go_in_the_notes_oldest_first()
    {
        var task = _h.Add("Plan the Q3 review", kind: SourceKind.ManualCapture);
        _h.Service.AddComment(task.Id, "Sam wants Friday");
        _h.Clock.Advance(TimeSpan.FromMinutes(5));
        _h.Service.AddComment(task.Id, "  Bring the budget sheet ");
        _h.Service.SetProgress(task.Id, TaskProgress.InProgress); // a system line: not in the notes
        var (vm, scheduler) = await Open(task);

        await vm.ScheduleMeetingCommand.ExecuteAsync(null);

        var r = Assert.Single(scheduler.Requests);
        Assert.Null(r.MailEntryId);
        Assert.Null(r.FallbackAttendeeEmail);
        Assert.Equal("Sam wants Friday" + Environment.NewLine + "Bring the budget sheet", r.Body);
    }

    [Fact]
    public async Task Outlook_not_running_shows_the_usual_line()
    {
        var task = _h.Add("Plan the Q3 review", sourceId: "m1");
        var (vm, _) = await Open(task, MailOpenResult.NotRunning);

        await vm.ScheduleMeetingCommand.ExecuteAsync(null);

        Assert.Equal(TaskMail.Message(MailOpenResult.NotRunning), vm.Status);
    }

    [Fact]
    public async Task Without_a_scheduler_there_is_no_menu_item()
    {
        var task = _h.Add("Plan the Q3 review", sourceId: "m1");
        var vm = new TaskDetailViewModel(_h.Core, _h.Clock);
        await vm.OpenAsync(task.Id);

        Assert.False(vm.CanScheduleMeeting);
        Assert.False(vm.ScheduleMeetingCommand.CanExecute(null));
    }
}

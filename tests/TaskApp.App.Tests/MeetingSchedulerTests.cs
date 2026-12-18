using TaskApp.Core;
using TaskApp.Outlook.Com;
using TaskApp.Outlook.Mapping;

namespace TaskApp.App.Tests;

// Windows-only (the scheduler lives in the net10.0-windows Outlook project); no Outlook or window is needed: late-bound
// fakes stand in for Outlook's objects.

public class MeetingSchedulerTests
{
    // Public: the dynamic calls in the Outlook project must be able to see them.
    public sealed class FakeApp(FakeNamespace ns)
    {
        public FakeAppointment? Created { get; private set; }
        public Action? OnCreate { get; set; }
        public FakeNamespace GetNamespace(string _) => ns;
        public object CreateItem(int type)
        {
            Assert.Equal(1, type); // olAppointmentItem
            OnCreate?.Invoke();
            return Created = new FakeAppointment();
        }
    }

    public sealed class FakeNamespace(FakeMail? mail, string? currentUser = null)
    {
        public List<string> Lookups { get; } = [];
        public FakeRecipient? CurrentUser => currentUser is null ? null : new FakeRecipient(currentUser, 1);
        public object GetItemFromID(string id)
        {
            Lookups.Add(id);
            return mail ?? throw System.Runtime.InteropServices.Marshal.GetExceptionForHR(unchecked((int)0x8004010F), new IntPtr(-1))!;
        }
    }

    public sealed class FakeMail(string sender, params FakeRecipient[] to)
    {
        public string SenderEmailAddress => sender;
        public FakeRecipients Recipients { get; } = new(to);
    }

    public sealed class FakeRecipient(string address, int type)
    {
        public string Address => address;
        public int Type { get; set; } = type;
    }

    public sealed class FakeRecipients(IEnumerable<FakeRecipient>? start = null)
    {
        public List<FakeRecipient> All { get; } = [.. start ?? []];
        public bool Resolved { get; private set; }
        public int Count => All.Count;
        public FakeRecipient Item(int i) => All[i - 1];
        public FakeRecipient Add(string address) { var r = new FakeRecipient(address, 0); All.Add(r); return r; }
        public bool ResolveAll() { Resolved = true; return true; }
    }

    public sealed class FakeAppointment
    {
        public int MeetingStatus { get; set; }
        public string? Subject { get; set; }
        public string? Body { get; set; }
        public FakeRecipients Recipients { get; } = new();
        public List<string> Calls { get; } = [];
        public void Display(bool modal) => Calls.Add($"Display({modal})");
        public void Send() => Calls.Add("Send");
        public FakeInspector GetInspector => new(Calls);
    }

    public sealed class FakeInspector(List<string> calls) { public void Activate() => calls.Add("Activate"); }

    private static OutlookMeetingScheduler Scheduler(FakeApp app, CancellationTokenSource? cancelInside = null, bool guardOpen = true) =>
        new((work, ct, _, urgent) =>
        {
            Assert.True(urgent);
            return Task.FromResult(work(app, cancelInside?.Token ?? ct));
        }, () => { }, () => guardOpen);

    private static MeetingDraftRequest Request(string? mailId = "m1", string? fallback = "jonas@example.test", string? body = "Sam wants Friday") =>
        new("Plan the Q3 review", mailId, fallback, body, ["alex@example.test"]);

    [Fact]
    public async Task Opens_an_unsent_meeting_with_the_mails_people_without_the_owner()
    {
        var mail = new FakeMail("sam@example.test",
            new FakeRecipient("Alex@example.test", 1), new FakeRecipient("priya@example.test", 2),
            new FakeRecipient("SAM@example.test", 2), new FakeRecipient("hidden@example.test", 3), new FakeRecipient("me@example.test", 1));
        var app = new FakeApp(new FakeNamespace(mail, currentUser: "me@example.test"));

        Assert.Equal(MailOpenResult.Opened, await Scheduler(app).OpenMeetingDraftAsync(Request(), CancellationToken.None));

        var appt = app.Created!;
        Assert.Equal(1, appt.MeetingStatus);
        Assert.Equal("Plan the Q3 review", appt.Subject);
        Assert.Equal("Sam wants Friday", appt.Body);
        Assert.Equal(["sam@example.test", "priya@example.test"], appt.Recipients.All.Select(r => r.Address));
        Assert.All(appt.Recipients.All, r => Assert.Equal(1, r.Type)); // olRequired
        Assert.True(appt.Recipients.Resolved);
        Assert.Equal(["Display(False)", "Activate"], appt.Calls);
        Assert.DoesNotContain("Send", appt.Calls);
    }

    [Fact]
    public async Task A_missing_mail_falls_back_to_the_requester()
    {
        var app = new FakeApp(new FakeNamespace(mail: null));

        Assert.Equal(MailOpenResult.Opened, await Scheduler(app).OpenMeetingDraftAsync(Request(body: null), CancellationToken.None));

        Assert.Equal(["jonas@example.test"], app.Created!.Recipients.All.Select(r => r.Address));
        Assert.Null(app.Created.Body);
        Assert.DoesNotContain("Send", app.Created.Calls);
    }

    [Fact]
    public async Task A_closed_guard_reads_no_mail_and_uses_the_fallback()
    {
        var ns = new FakeNamespace(new FakeMail("sam@example.test"));
        var app = new FakeApp(ns);

        await Scheduler(app, guardOpen: false).OpenMeetingDraftAsync(Request(), CancellationToken.None);

        Assert.Empty(ns.Lookups);
        Assert.Equal(["jonas@example.test"], app.Created!.Recipients.All.Select(r => r.Address));
    }

    [Fact]
    public async Task A_cancel_before_display_shows_no_window()
    {
        using var cts = new CancellationTokenSource();
        var app = new FakeApp(new FakeNamespace(new FakeMail("sam@example.test")));
        app.OnCreate = cts.Cancel; // the open timed out while the draft was being made

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            Scheduler(app, cancelInside: cts).OpenMeetingDraftAsync(Request(), cts.Token));

        Assert.Empty(app.Created!.Calls);
    }

    [Fact]
    public async Task Outlook_not_running_and_failures_are_results_not_crashes()
    {
        var notRunning = new OutlookMeetingScheduler((_, _, _, _) => throw new OutlookUnavailableException(OutlookStatus.NotRunning, "x"), null);
        var broken = new OutlookMeetingScheduler((_, _, _, _) => throw new InvalidOperationException("Test"), null);

        Assert.Equal(MailOpenResult.NotRunning, await notRunning.OpenMeetingDraftAsync(Request(), CancellationToken.None));
        Assert.Equal(MailOpenResult.Unavailable, await broken.OpenMeetingDraftAsync(Request(), CancellationToken.None));
    }
}

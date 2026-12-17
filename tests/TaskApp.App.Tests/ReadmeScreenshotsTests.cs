using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using TaskApp.App.Theme;
using TaskApp.Core;
using TaskApp.Ui;
using TaskApp.Ui.Contacts;
using TaskApp.Ui.Copilot;
using TaskApp.Ui.Meetings;
using TaskApp.Ui.Now;
using TaskApp.Ui.Plan;
using TaskApp.Ui.Rituals;
using TaskApp.Ui.Sync;
using TaskApp.Ui.Week;
using ThemeMode = TaskApp.Ui.Settings.ThemeMode;

namespace TaskApp.App.Tests;

/// <summary>
/// Opt-in capture of all seven real WPF Light-mode screenshots shown in <c>README.md</c>. Skipped in normal test runs;
/// set <c>TASK_CAPTURE_SCREENSHOTS=&lt;dir&gt;</c> and run on the hidden desktop (<c>hidden.py</c>) to regenerate them.
/// All data is 100% fictional (<c>example.com</c> addresses and invented names).
/// </summary>
public class ReadmeScreenshotsTests
{
    private const string EnvVar = "TASK_CAPTURE_SCREENSHOTS";
    private const double CaptureDpi = 192; // 2x DPI for crisp high-DPI README rendering

    // Fixed local clock (Tue 15 Dec 2026, 10:15) so relative labels ("Due tomorrow", "waiting 4 days", "Today 09:40") are deterministic.
    private static readonly DateTimeOffset BaseNow = new(2026, 12, 15, 10, 15, 0, TimeZoneInfo.Local.GetUtcOffset(new DateTime(2026, 12, 15, 10, 15, 0)));

    private static readonly string[] ExpectedFiles =
    [
        "wide-now-light.png",
        "wide-triage-light.png",
        "wide-copilot-light.png",
        "wide-alltasks-light.png",
        "wide-waiting-light.png",
        "wide-contacts-light.png",
        "wide-week-light.png",
    ];

    [SkippableFact]
    public void Capture_readme_screenshots()
    {
        var outDir = Environment.GetEnvironmentVariable(EnvVar);
        Skip.If(string.IsNullOrWhiteSpace(outDir), $"Set {EnvVar}=<dir> to capture README screenshots.");
        Directory.CreateDirectory(outDir!);

        CaptureWideNowLight(Path.Combine(outDir!, "wide-now-light.png"));
        CaptureWideTriageLight(Path.Combine(outDir!, "wide-triage-light.png"));
        CaptureWideCopilotLight(Path.Combine(outDir!, "wide-copilot-light.png"));
        CaptureWideAllTasksLight(Path.Combine(outDir!, "wide-alltasks-light.png"));
        CaptureWideWaitingLight(Path.Combine(outDir!, "wide-waiting-light.png"));
        CaptureWideContactsLight(Path.Combine(outDir!, "wide-contacts-light.png"));
        CaptureWideWeekLight(Path.Combine(outDir!, "wide-week-light.png"));

        foreach (var file in ExpectedFiles)
        {
            var path = Path.Combine(outDir!, file);
            Assert.True(File.Exists(path), $"Missing screenshot: {path}");
            Assert.True(new FileInfo(path).Length > 4096, $"Screenshot looks empty: {path}");
        }
    }

    private static void CaptureWideNowLight(string path) => RunLight(async s =>
    {
        var plan = s.SeedTodayPlan();
        await s.Show(1320, 830, Screen.Now, plan: plan);
        await s.Until(() => s.Now.Preview.HasPreview && plan.HasPlan);
        s.SavePng(path);
    });

    private static void CaptureWideTriageLight(string path) => RunLight(async s =>
    {
        s.SeedTriageTasks();
        await s.Show(1160, 680, Screen.Triage);
        await s.Until(() => s.Triage.HasCurrent && s.Triage.HasPreview);
        s.SavePng(path);
    });

    private static void CaptureWideCopilotLight(string path) => RunLight(async s =>
    {
        s.SeedTriageTasks();
        var paste = string.Join('\n',
            "TASK | 2026-12-16 | Priya Nair | teams | 2026-12-14 | Send Priya the updated vendor shortlist | https://teams.microsoft.com/l/message/example-shortlist",
            "TASK | 2026-12-17 | Alex Chen | teams | 2026-12-15 | Share the revised rollout timeline with engineering | https://teams.microsoft.com/l/message/example-rollout",
            "TASK | 2026-12-18 | Jordan Lee | teams | 2026-12-15 | Confirm the AV setup for the town hall | https://teams.microsoft.com/l/message/example-townhall",
            "END TASKS 3");
        var copilot = new CopilotImportViewModel(s.Core, new FakeCopilotHost(paste), s.Clock);
        await s.Show(1160, 520, Screen.Copilot, copilot: copilot);
        await copilot.PasteCommand.ExecuteAsync();
        await s.Until(() => copilot.ShowCard);
        s.SavePng(path);
    });

    private static void CaptureWideAllTasksLight(string path) => RunLight(async s =>
    {
        var topId = s.SeedAllTasksWithTimeline();
        await s.Show(1480, 900, Screen.AllTasks);
        await s.AllTasks.SetHistoryAsync(true);
        await s.Until(() => s.Detail.TaskId == topId && s.Detail.HasCategory && s.Detail.Preview.HasPreview && s.AllTasks.HasHistoryRows);
        s.SavePng(path);
    });

    private static void CaptureWideWaitingLight(string path) => RunLight(async s =>
    {
        var firstWaitingId = s.SeedWaitingOnTasks();
        await s.Show(1440, 820, Screen.AllTasks);
        s.AllTasks.JumpToWaiting(firstWaitingId);
        await s.Until(() => s.AllTasks.Tab == AllTasksTab.Waiting && s.Detail.TaskId == firstWaitingId && s.Detail.Preview.HasPreview);
        s.SavePng(path);
    });

    private static void CaptureWideContactsLight(string path) => RunLight(async s =>
    {
        s.SeedContactsDirectory();
        s.Contacts.GroupMode = ContactGroupMode.TeamOrOrg;
        await s.Show(1160, 920, Screen.Contacts);
        await s.Until(() => s.Contacts.Rows.Count >= 6 && s.Contacts.Rows.Any(r => r.HasHeader) && s.Contacts.Rows.Any(r => r.IndentLevel > 0));
        s.SavePng(path);
    });

    private static void CaptureWideWeekLight(string path) => RunLight(async s =>
    {
        s.SeedThisWeek();
        await s.Show(1320, 660, Screen.Week);
        await s.Until(() => s.Week.HasSummary && s.Week.HasDone && s.Week.HasSlipped && s.Week.HasOwed);
        s.SavePng(path);
    });

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now.ToUniversalTime();
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Local;
    }

    private sealed class NoOpMailOpener : IMailOpener
    {
        public Task<MailOpenResult> OpenAsync(string sourceId, CancellationToken cancellationToken = default) =>
            Task.FromResult(MailOpenResult.Opened);
    }

    private sealed class FakeCopilotHost(string? clipboard = null) : ICopilotHost
    {
        public string? ReadClipboardText() => clipboard;
        public bool CopyToClipboard(string copied) => true;
        public bool OpenInBrowser(Uri uri) => true;
        public IReadOnlyList<string> TenantHosts => [];
        public void ConfirmTenantHost(string host) { }
        public DateOnly? LastImportOn => null;
        public void RecordImport(DateOnly day) { }
    }

    private sealed class StaticPreview(IReadOnlyDictionary<string, MailPreview> previews) : IMailPreview
    {
        public Task<MailPreview?> GetAsync(string entryId, CancellationToken cancellationToken) =>
            Task.FromResult(previews.TryGetValue(entryId, out var preview) ? preview : null);
    }

    private sealed class Stage
    {
        private readonly DateTimeOffset _now = BaseNow;
        private readonly ContactStore _contactStore;

        public Stage()
        {
            _contactStore = new ContactStore(Store);
            Clock = new FixedClock(_now);
            Service = new TaskService(Store, new CoreOptions { TrackWaiting = true, OfferDoneOnReply = true }, Clock);
            Core = new CoreGateway(Service);
            Now = new NowViewModel(Core, Clock);
            Now.UseMailOpener(new NoOpMailOpener());
            Now.UseReplyPanel(new FakeCopilotHost(), _ => null);
            Triage = new TriageViewModel(Core, Clock);
            EndOfDay = new EndOfDayViewModel(Core, Clock);
            AllTasks = new AllTasksViewModel(Core, clock: Clock, debounce: TimeSpan.Zero);
            AllTasks.UseMailOpener(new NoOpMailOpener(), new NoOpMailOpener());
            Detail = new TaskDetailViewModel(Core, Clock);
            Detail.UseMailOpener(new NoOpMailOpener());
            Detail.UseCopilot(new FakeCopilotHost());
            Detail.UseList(AllTasks);
            Contacts = new ContactsPageViewModel(Core);
            Week = new WeekViewModel(Core, Clock, TimeSpan.Zero);
            Status = ViewLoadTests.Status();
        }

        public FixedClock Clock { get; }

        public TaskStore Store { get; } = TaskStore.InMemory();
        public TaskService Service { get; }
        public CoreGateway Core { get; }
        public NowViewModel Now { get; }
        public TriageViewModel Triage { get; }
        public EndOfDayViewModel EndOfDay { get; }
        public AllTasksViewModel AllTasks { get; }
        public TaskDetailViewModel Detail { get; }
        public ContactsPageViewModel Contacts { get; }
        public WeekViewModel Week { get; }
        public StatusViewModel Status { get; }
        public MainWindow Window { get; private set; } = null!;

        private Contact AddContact(
            string name,
            string address,
            double? weight = null,
            string? department = null,
            string? jobTitle = null,
            string? company = null,
            string? managerAddress = null,
            string? memo = null)
        {
            var contact = new Contact
            {
                Id = Guid.NewGuid(),
                DisplayName = name,
                Weight = weight,
                CreatedAt = _now.AddDays(-20),
                UpdatedAt = _now.AddDays(-2),
            };
            _contactStore.Add(contact);
            _contactStore.AddKey(new ContactKey(contact.Id, ContactKeyKind.Address, address, ContactKeyOrigin.Auto, _now.AddDays(-20)));
            if (department is not null || jobTitle is not null || company is not null || managerAddress is not null)
                _contactStore.SetOrgInfo(contact.Id, department, jobTitle, company, managerAddress, _now.AddDays(-1));
            if (memo is not null)
                _contactStore.SetMemo(contact.Id, memo);
            return contact;
        }

        public void SeedNowTasks()
        {
            // 4 items waiting in triage so the header shows "4 to triage" and the sidebar badge shows 4.
            SeedNewTriageItems(4);

            // Top card: due today (red urgency bar), waiting 4 days, chased today.
            var askedFourDaysAgo = _now.AddDays(-4).Date.AddHours(9).AddMinutes(15);
            var askedFourOffset = new DateTimeOffset(askedFourDaysAgo, _now.Offset);
            var dueToday = new DateTimeOffset(_now.Date.AddHours(23).AddMinutes(59).AddSeconds(59), _now.Offset);
            Store.Save(new TaskItem
            {
                Id = Guid.NewGuid(),
                Summary = "Send Sam the revised Q1 staffing numbers",
                Requester = "Sam Patel",
                RequesterAddress = "sam.patel@example.com",
                SourceKind = SourceKind.Email,
                SourceIds = ["mail-staffing-1", "mail-staffing-2"],
                ConversationId = "conv-staffing",
                CreatedAt = askedFourOffset,
                AskedAt = askedFourOffset,
                LastTouchedAt = askedFourOffset,
                ChasedAt = _now.AddHours(-1),
                DueAt = dueToday,
                Effort = Effort.Medium,
                State = TaskState.Active,
            }, TaskEventCause.Owner, askedFourOffset);

            // Other active tasks (mix of amber Soon and neutral urgency for Today's plan).
            AddActive("Review Priya's onboarding checklist", "Priya Nair", "priya.nair@example.com",
                askedDaysAgo: 2, dueInDays: 1, Effort.Quick, "mail-onboarding");
            AddActive("Book the room for the design review", "Alex Chen", "alex.chen@example.com",
                askedDaysAgo: 2, dueInDays: null, Effort.Quick, "mail-room");
            AddActive("Approve the vendor invoice for the March offsite", "Jordan Lee", "jordan.lee@example.com",
                askedDaysAgo: 1, dueInDays: 2, Effort.Medium, "mail-invoice");
            AddActive("Share Q4 launch notes with the product group", "Maya Lin", "maya.lin@example.com",
                askedDaysAgo: 3, dueInDays: 4, Effort.Medium, "mail-launch");
            AddActive("Order the new badge printer", "Jonas Berg", "jonas.berg@example.com",
                askedDaysAgo: 5, dueInDays: null, Effort.Quick, "mail-printer");

            // Waiting on (3) tasks so the wide sidebar shows live counts for Triage and Waiting on.
            AddWaiting("Send me the vendor quote for the March offsite", "Sam Patel", "sam.patel@example.com", askedDaysAgo: 7, "sent-1");
            AddWaiting("Confirm the catering numbers", "Priya Nair", "priya.nair@example.com", askedDaysAgo: 2, "sent-2");
            AddWaiting("Share the revised lab schedule", "Alex Chen", "alex.chen@example.com", askedDaysAgo: 3, "sent-3");

            var staffingPreview = new MailPreview("Sam Patel", _now.AddHours(-1),
            [
                "Hi Alex, quick follow-up on the revised Q1 staffing numbers — could you send the regional split before today's 5 p.m. review?",
                "Finance is locking the headcount sheet this afternoon and Priya has last quarter's baseline if you need it.",
            ]);
            Now.UsePreview(new StaticPreview(new Dictionary<string, MailPreview>
            {
                ["mail-staffing-1"] = staffingPreview,
                ["mail-staffing-2"] = staffingPreview,
            }));
        }

        public PlanViewModel SeedTodayPlan()
        {
            SeedNowTasks();

            // Mark two quick tasks completed earlier today so Done today below the hero card shows real progress.
            AddDoneToday("Send morning check-in notes", "Sam Patel", "sam.patel@example.com", doneHour: 8, doneMinute: 45, "mail-done-1");
            AddDoneToday("Confirm the travel budget line with finance", "Maya Lin", "maya.lin@example.com", doneHour: 9, doneMinute: 30, "mail-done-2");

            IReadOnlyList<CalendarMeeting> meetings =
            [
                new("mtg-1", "Product design review",
                    new DateTimeOffset(_now.Date.AddHours(11), _now.Offset),
                    new DateTimeOffset(_now.Date.AddHours(12), _now.Offset),
                    HasAttendees: true),
                new("mtg-2", "Q1 staffing sync",
                    new DateTimeOffset(_now.Date.AddHours(14), _now.Offset),
                    new DateTimeOffset(_now.Date.AddHours(15), _now.Offset),
                    HasAttendees: true),
                new("mtg-3", "Weekly 1:1 with Priya",
                    new DateTimeOffset(_now.Date.AddHours(16), _now.Offset),
                    new DateTimeOffset(_now.Date.AddHours(16).AddMinutes(30), _now.Offset),
                    HasAttendees: true),
            ];

            return new PlanViewModel(
                Core,
                _ => Task.FromResult(meetings),
                () => new TimeOnly(17, 0),
                Clock,
                copyToClipboard: _ => true,
                recordMeetingActions: _ => Task.CompletedTask,
                wrapUp: EndOfDay);
        }

        private void SeedNewTriageItems(int count)
        {
            var senders = new (string Name, string Address)[]
            {
                ("Sam Patel", "sam.patel@example.com"),
                ("Jordan Lee", "jordan.lee@example.com"),
                ("Priya Nair", "priya.nair@example.com"),
                ("Maya Lin", "maya.lin@example.com"),
            };
            for (var i = 1; i <= count; i++)
            {
                var sender = senders[(i - 1) % senders.Length];
                var at = _now.AddHours(-(count - i + 1));
                Store.Save(new TaskItem
                {
                    Id = Guid.NewGuid(),
                    Summary = $"Review incoming draft {i}",
                    Requester = sender.Name,
                    RequesterAddress = sender.Address,
                    SourceKind = SourceKind.Email,
                    SourceIds = [$"new-{i}"],
                    CreatedAt = at,
                    AskedAt = at,
                    LastTouchedAt = at,
                    State = TaskState.New,
                }, TaskEventCause.Mail, at);
            }
        }

        private void AddDoneAt(string summary, string requester, string address, DateTimeOffset askedAt, DateTimeOffset doneAt, string sourceId, Guid? contactId = null)
        {
            var id = Guid.NewGuid();
            Store.Save(new TaskItem
            {
                Id = id,
                Summary = summary,
                Requester = requester,
                RequesterAddress = address,
                ContactId = contactId,
                SourceKind = SourceKind.Email,
                SourceIds = [sourceId],
                CreatedAt = askedAt,
                AskedAt = askedAt,
                LastTouchedAt = askedAt,
                Effort = Effort.Quick,
                State = TaskState.Active,
            }, TaskEventCause.Owner, askedAt, sourceId);

            Clock.Now = doneAt;
            Service.Done(id);
            Clock.Now = _now;
        }

        private void AddDoneToday(string summary, string requester, string address, int doneHour, int doneMinute, string sourceId) =>
            AddDoneAt(
                summary, requester, address,
                askedAt: new DateTimeOffset(_now.AddDays(-1).Date.AddHours(15), _now.Offset),
                doneAt: new DateTimeOffset(_now.Date.AddHours(doneHour).AddMinutes(doneMinute), _now.Offset),
                sourceId: sourceId);

        private void AddDroppedToday(string summary, string requester, string address, int droppedHour, int droppedMinute, string sourceId)
        {
            var askedAt = new DateTimeOffset(_now.AddDays(-1).Date.AddHours(14), _now.Offset);
            var droppedAt = new DateTimeOffset(_now.Date.AddHours(droppedHour).AddMinutes(droppedMinute), _now.Offset);
            var id = Guid.NewGuid();
            Store.Save(new TaskItem
            {
                Id = id,
                Summary = summary,
                Requester = requester,
                RequesterAddress = address,
                SourceKind = SourceKind.Email,
                SourceIds = [sourceId],
                CreatedAt = askedAt,
                AskedAt = askedAt,
                LastTouchedAt = askedAt,
                Effort = Effort.Quick,
                State = TaskState.Active,
            }, TaskEventCause.Owner, askedAt, sourceId);

            Clock.Now = droppedAt;
            Service.NotMine(id);
            Clock.Now = _now;
        }

        public void SeedTriageTasks()
        {
            var received = new DateTimeOffset(_now.Date.AddHours(7).AddMinutes(42), _now.Offset);
            var dueFriday = new DateTimeOffset(_now.AddDays(3).Date.AddHours(23).AddMinutes(59).AddSeconds(59), _now.Offset);

            var mail1 = new SourceMessage("triage-1", SourceKind.Email, "Jordan Lee", "jordan.lee@example.com",
                ["alex.chen@example.com"], [], "Invoice for the March offsite",
                "Could you approve the invoice for the March offsite by Friday?", received, "conv-offsite");
            Service.Ingest(mail1, new ExtractedAsk("triage-1", true,
                "Approve the vendor invoice for the March offsite", "Jordan Lee", dueFriday, Effort.Quick, 0.94));

            var others = new (string Id, string From, string Addr, string Subject, string Summary)[]
            {
                ("triage-2", "Priya Nair", "priya.nair@example.com", "Q1 hiring plan", "Review the updated Q1 hiring plan"),
                ("triage-3", "Sam Patel", "sam.patel@example.com", "Design review agenda", "Add talking points to the design review agenda"),
                ("triage-4", "Maya Lin", "maya.lin@example.com", "Customer workshop slides", "Check the appendix slides before Thursday"),
                ("triage-5", "Jonas Berg", "jonas.berg@example.com", "Office move checklist", "Confirm desk assignments for the third floor"),
            };
            for (var i = 0; i < others.Length; i++)
            {
                var o = others[i];
                var at = received.AddMinutes((i + 1) * 15);
                var msg = new SourceMessage(o.Id, SourceKind.Email, o.From, o.Addr,
                    ["alex.chen@example.com"], [], o.Subject, o.Summary, at, $"conv-{o.Id}");
                Service.Ingest(msg, new ExtractedAsk(o.Id, true, o.Summary, o.From, null, Effort.Medium, 0.9));
            }

            // Waiting on (3) tasks so the sidebar badge stays consistent across screens.
            AddWaiting("Send me the vendor quote for the March offsite", "Sam Patel", "sam.patel@example.com", askedDaysAgo: 7, "sent-1");
            AddWaiting("Confirm the catering numbers", "Priya Nair", "priya.nair@example.com", askedDaysAgo: 2, "sent-2");
            AddWaiting("Share the revised lab schedule", "Alex Chen", "alex.chen@example.com", askedDaysAgo: 3, "sent-3");

            Triage.UseMail(id => id == "triage-1" ? "Invoice for the March offsite" : "Follow-up", new NoOpMailOpener());
            var offsitePreview = new MailPreview("Jordan Lee", received,
            [
                "Hi Alex,",
                "",
                "Could you approve the invoice for the March offsite by Friday? Priya needs it to book the venue, and they only hold the date until the weekend.",
                "",
                "The total is unchanged from the quote. The PO number is 4471-B, and the cost centre is the same as last year. I can send the signed quote again if that helps.",
            ]);
            Triage.UsePreview(new StaticPreview(new Dictionary<string, MailPreview>
            {
                ["triage-1"] = offsitePreview,
                ["triage-2"] = new("Priya Nair", received.AddMinutes(15), ["Could you review the updated Q1 hiring plan before Thursday?"]),
                ["triage-3"] = new("Sam Patel", received.AddMinutes(30), ["Please add your talking points to the design review agenda."]),
                ["triage-4"] = new("Maya Lin", received.AddMinutes(45), ["Could you check the appendix slides before Thursday?"]),
                ["triage-5"] = new("Jonas Berg", received.AddMinutes(60), ["Can you confirm desk assignments for the third floor?"]),
            }));
        }

        public Guid SeedAllTasksWithTimeline()
        {
            SeedNewTriageItems(4);

            var planning = Service.AddCategory("Q1 Planning");
            var operations = Service.AddCategory("Operations");
            var design = Service.AddCategory("Design");

            var created = new DateTimeOffset(2026, 12, 10, 8, 15, 0, _now.Offset);
            var dueToday = new DateTimeOffset(_now.Date.AddHours(23).AddMinutes(59).AddSeconds(59), _now.Offset);
            var topId = Guid.NewGuid();

            Store.Save(new TaskItem
            {
                Id = topId,
                Summary = "Send Sam the revised Q1 staffing numbers",
                Requester = "Sam Patel",
                RequesterAddress = "sam.patel@example.com",
                SourceKind = SourceKind.Email,
                SourceIds = ["mail-staffing-1"],
                ConversationId = "conv-staffing",
                CreatedAt = created,
                AskedAt = created,
                LastTouchedAt = created,
                ChasedAt = _now.AddMinutes(-30),
                DueAt = dueToday,
                Effort = Effort.Medium,
                State = TaskState.Active,
                CategoryId = planning.Id,
                CategoryManual = true,
            }, TaskEventCause.Mail, created, "mail-staffing-1");

            // Add realistic timeline entries in chronological order using real TaskService actions,
            // including a Sent Items reply ("You replied" with Open in Outlook).
            Clock.Now = new DateTimeOffset(2026, 12, 11, 16, 12, 0, _now.Offset);
            Service.AddComment(topId, "Sent the draft to Priya for a check");

            var repliedAt = new DateTimeOffset(2026, 12, 14, 14, 20, 0, _now.Offset);
            Clock.Now = repliedAt;
            Service.NoteOwnerReply(new SourceMessage(
                "sent-staffing-reply", SourceKind.Sent, "Alex Chen", "alex.chen@example.com",
                ["Sam Patel <sam.patel@example.com>"], [], "Re: Revised Q1 staffing numbers",
                "Sent over the preliminary numbers — finalizing the regional split next.", repliedAt, "conv-staffing"));

            Clock.Now = new DateTimeOffset(2026, 12, 15, 9, 38, 0, _now.Offset);
            Service.SetProgress(topId, TaskProgress.InProgress);

            Clock.Now = new DateTimeOffset(2026, 12, 15, 9, 40, 0, _now.Offset);
            Service.AddComment(topId, "Sam says Friday works, but wants the regional split first. Priya has the split from last quarter, so start from hers.");

            Clock.Now = _now;

            // Other active tasks (mix of red Urgent, amber Soon, and neutral urgency bars).
            AddActive("Approve the vendor invoice for the March offsite", "Priya Nair", "priya.nair@example.com",
                askedDaysAgo: 1, dueInDays: 1, Effort.Quick, "mail-invoice", categoryId: operations.Id);
            AddActive("Book the room for the design review", "Sam Patel", "sam.patel@example.com",
                askedDaysAgo: 2, dueInDays: null, Effort.Quick, "mail-room", chasedAt: _now.AddHours(-1), categoryId: design.Id);
            AddActive("Order the new badge printer", "Jonas Berg", "jonas.berg@example.com",
                askedDaysAgo: 5, dueInDays: null, Effort.Medium, "mail-printer", categoryId: operations.Id);

            // One Done and one Not-for-me task so "Include done and dropped" shows emerald and muted-rose closed states.
            AddDoneToday("Confirm the travel budget line with finance", "Maya Lin", "maya.lin@example.com", doneHour: 9, doneMinute: 10, "mail-done-budget");
            AddDroppedToday("Join the regional IT procurement working group", "Jonas Berg", "jonas.berg@example.com", droppedHour: 8, droppedMinute: 35, "mail-dropped-it");

            // Waiting on (3) tasks so the sidebar badge shows 3.
            AddWaiting("Send me the vendor quote for the March offsite", "Sam Patel", "sam.patel@example.com", askedDaysAgo: 7, "sent-1");
            AddWaiting("Confirm the catering numbers", "Priya Nair", "priya.nair@example.com", askedDaysAgo: 2, "sent-2");
            AddWaiting("Share the revised lab schedule", "Alex Chen", "alex.chen@example.com", askedDaysAgo: 3, "sent-3");

            Detail.UsePreview(new StaticPreview(new Dictionary<string, MailPreview>
            {
                ["mail-staffing-1"] = new("Sam Patel", created,
                [
                    "Hi Alex,",
                    "Could you send over the revised Q1 staffing numbers with the regional split before today's 5 p.m. review?",
                    "Priya has last quarter's breakdown if that helps as a starting point.",
                ]),
            }));

            return topId;
        }

        public Guid SeedWaitingOnTasks()
        {
            SeedNewTriageItems(4);

            var sam = AddContact("Sam Patel", "sam.patel@example.com", weight: 3.0);
            var priya = AddContact("Priya Nair", "priya.nair@example.com", weight: 2.0);
            var jordan = AddContact("Jordan Lee", "jordan.lee@example.com", weight: 1.0);
            var maya = AddContact("Maya Lin", "maya.lin@example.com", weight: 1.0);

            // A couple of active owed tasks so sidebar and store look realistic.
            AddActive("Send Sam the revised Q1 staffing numbers", sam.DisplayName, "sam.patel@example.com",
                askedDaysAgo: 3, dueInDays: 0, Effort.Medium, "mail-staffing-w", contactId: sam.Id);
            AddActive("Review Priya's onboarding checklist", priya.DisplayName, "priya.nair@example.com",
                askedDaysAgo: 2, dueInDays: 1, Effort.Quick, "mail-onboarding-w", contactId: priya.Id);

            // Waiting on tasks grounded to the exact recipient you wrote to, with sent-email previews.
            var sentQuoteAt = new DateTimeOffset(_now.AddDays(-7).Date.AddHours(10).AddMinutes(25), _now.Offset);
            var firstId = AddWaiting(
                "Send me the signed vendor quote for the March offsite",
                sam.DisplayName, "sam.patel@example.com", askedDaysAgo: 7, "sent-quote-1",
                contactId: sam.Id, askedAtOverride: sentQuoteAt, conversationId: "conv-wait-quote");

            Clock.Now = new DateTimeOffset(_now.AddDays(-3).Date.AddHours(15).AddMinutes(10), _now.Offset);
            Service.AddComment(firstId, "Sam mentioned procurement was checking the venue deposit clause — follow up if no reply by Tuesday.");
            Clock.Now = _now;

            var cateringAt = new DateTimeOffset(_now.AddDays(-2).Date.AddHours(14).AddMinutes(5), _now.Offset);
            AddWaiting(
                "Confirm the vegetarian headcount for Thursday's workshop",
                priya.DisplayName, "priya.nair@example.com", askedDaysAgo: 2, "sent-catering-2",
                contactId: priya.Id, askedAtOverride: cateringAt, conversationId: "conv-wait-catering");

            var labAt = new DateTimeOffset(_now.AddDays(-3).Date.AddHours(11).AddMinutes(30), _now.Offset);
            AddWaiting(
                "Share the revised Q1 lab testing schedule",
                jordan.DisplayName, "jordan.lee@example.com", askedDaysAgo: 3, "sent-lab-3",
                contactId: jordan.Id, askedAtOverride: labAt, conversationId: "conv-wait-lab");

            var deckAt = new DateTimeOffset(_now.AddDays(-1).Date.AddHours(16).AddMinutes(20), _now.Offset);
            AddWaiting(
                "Send the updated customer case study metrics",
                maya.DisplayName, "maya.lin@example.com", askedDaysAgo: 1, "sent-metrics-4",
                contactId: maya.Id, askedAtOverride: deckAt, conversationId: "conv-wait-metrics");

            Detail.UsePreview(new StaticPreview(new Dictionary<string, MailPreview>
            {
                ["sent-quote-1"] = new("You → Sam Patel", sentQuoteAt,
                [
                    "Hi Sam,",
                    "Could you send over the signed vendor quote for the March offsite once procurement signs off on the deposit terms?",
                    "We need the final PDF attached to PO 4471-B so finance can lock the venue hold before Friday.",
                ]),
                ["sent-catering-2"] = new("You → Priya Nair", cateringAt,
                [
                    "Hi Priya, could you confirm the vegetarian headcount for Thursday's customer workshop so I can lock the catering order?",
                ]),
                ["sent-lab-3"] = new("You → Jordan Lee", labAt,
                [
                    "Hi Jordan, please share the revised Q1 lab testing schedule when you have the hardware slots confirmed.",
                ]),
                ["sent-metrics-4"] = new("You → Maya Lin", deckAt,
                [
                    "Hi Maya, could you send the updated customer case study metrics for the Q4 launch deck?",
                ]),
            }));

            return firstId;
        }

        public void SeedContactsDirectory()
        {
            SeedNewTriageItems(4);

            var sam = AddContact(
                "Sam Patel", "sam.patel@example.com", weight: 3.0,
                department: "Finance & Ops", jobTitle: "VP Finance & Operations", company: "Example Corp",
                memo: "Prefers bullet summaries before 5 p.m.");
            var jordan = AddContact(
                "Jordan Lee", "jordan.lee@example.com", weight: 1.0,
                department: "Finance & Ops", jobTitle: "Procurement Lead", company: "Example Corp",
                managerAddress: "sam.patel@example.com",
                memo: "Approves offsite & vendor POs");
            var jonas = AddContact(
                "Jonas Berg", "jonas.berg@example.com", weight: 0.5,
                department: "Finance & Ops", jobTitle: "Workplace Operations", company: "Example Corp",
                managerAddress: "sam.patel@example.com");

            var elena = AddContact(
                "Elena Ortiz", "elena.ortiz@example.com", weight: 2.0,
                department: "Product Engineering", jobTitle: "Director of Engineering", company: "Example Corp");
            var priya = AddContact(
                "Priya Nair", "priya.nair@example.com", weight: 2.0,
                department: "Product Engineering", jobTitle: "Staff Product Designer", company: "Example Corp",
                managerAddress: "elena.ortiz@example.com",
                memo: "Weekly 1:1 on Tuesdays at 4 p.m.");
            var maya = AddContact(
                "Maya Lin", "maya.lin@example.com", weight: 1.0,
                department: "Product Engineering", jobTitle: "Product Marketing Manager", company: "Example Corp",
                managerAddress: "elena.ortiz@example.com");

            AddActive("Send Sam the revised Q1 staffing numbers", sam.DisplayName, "sam.patel@example.com", 4, 0, Effort.Medium, "c-sam-1", contactId: sam.Id);
            AddActive("Confirm Q1 hiring sign-off sheet", sam.DisplayName, "sam.patel@example.com", 2, 2, Effort.Quick, "c-sam-2", contactId: sam.Id);
            AddWaiting("Send me the signed vendor quote for the March offsite", sam.DisplayName, "sam.patel@example.com", 7, "c-sam-w1", contactId: sam.Id);

            AddActive("Review Priya's onboarding checklist", priya.DisplayName, "priya.nair@example.com", 2, 1, Effort.Quick, "c-priya-1", contactId: priya.Id);
            AddWaiting("Confirm the vegetarian headcount for Thursday's workshop", priya.DisplayName, "priya.nair@example.com", 2, "c-priya-w1", contactId: priya.Id);

            AddActive("Approve the vendor invoice for the March offsite", jordan.DisplayName, "jordan.lee@example.com", 1, 2, Effort.Quick, "c-jordan-1", contactId: jordan.Id);
            AddWaiting("Share the revised Q1 lab testing schedule", jordan.DisplayName, "jordan.lee@example.com", 3, "c-jordan-w1", contactId: jordan.Id);

            AddActive("Share Q4 launch notes with the product group", maya.DisplayName, "maya.lin@example.com", 3, 4, Effort.Medium, "c-maya-1", contactId: maya.Id);
            AddActive("Review regional partner rollout slides", elena.DisplayName, "elena.ortiz@example.com", 1, 3, Effort.Medium, "c-elena-1", contactId: elena.Id);
            AddActive("Order the new badge printer", jonas.DisplayName, "jonas.berg@example.com", 5, null, Effort.Quick, "c-jonas-1", contactId: jonas.Id);
        }

        public void SeedThisWeek()
        {
            SeedNewTriageItems(4);

            var sam = AddContact("Sam Patel", "sam.patel@example.com", weight: 3.0);
            var priya = AddContact("Priya Nair", "priya.nair@example.com", weight: 2.0);
            var jordan = AddContact("Jordan Lee", "jordan.lee@example.com", weight: 1.0);
            var maya = AddContact("Maya Lin", "maya.lin@example.com", weight: 1.0);

            // Earlier-week completed task so "<" (Previous week) navigation is enabled on This week.
            AddDoneAt("Send November security audit sign-off", sam.DisplayName, "sam.patel@example.com",
                askedAt: new DateTimeOffset(_now.AddDays(-11).Date.AddHours(9), _now.Offset),
                doneAt: new DateTimeOffset(_now.AddDays(-10).Date.AddHours(16), _now.Offset),
                sourceId: "w-prev-1", contactId: sam.Id);

            // Done tasks distributed across the 5 workdays of 9 – 15 Dec (Wed 9, Thu 10, Fri 11, Mon 14, Today Tue 15).
            AddDoneAt("Share Q4 roadmap milestones with leadership", sam.DisplayName, "sam.patel@example.com",
                new DateTimeOffset(2026, 12, 8, 10, 0, 0, _now.Offset), new DateTimeOffset(2026, 12, 9, 11, 20, 0, _now.Offset), "w-done-1", sam.Id);
            AddDoneAt("Approve IT laptop refresh order", jordan.DisplayName, "jordan.lee@example.com",
                new DateTimeOffset(2026, 12, 8, 14, 0, 0, _now.Offset), new DateTimeOffset(2026, 12, 9, 15, 45, 0, _now.Offset), "w-done-2", jordan.Id);

            AddDoneAt("Review Priya's Q1 recruiting rubric", priya.DisplayName, "priya.nair@example.com",
                new DateTimeOffset(2026, 12, 9, 9, 30, 0, _now.Offset), new DateTimeOffset(2026, 12, 10, 14, 15, 0, _now.Offset), "w-done-3", priya.Id);
            AddDoneAt("Update customer onboarding runbook", maya.DisplayName, "maya.lin@example.com",
                new DateTimeOffset(2026, 12, 9, 11, 0, 0, _now.Offset), new DateTimeOffset(2026, 12, 10, 16, 30, 0, _now.Offset), "w-done-4", maya.Id);

            AddDoneAt("Sign off on the March offsite venue hold", jordan.DisplayName, "jordan.lee@example.com",
                new DateTimeOffset(2026, 12, 10, 10, 0, 0, _now.Offset), new DateTimeOffset(2026, 12, 11, 11, 10, 0, _now.Offset), "w-done-5", jordan.Id);
            AddDoneAt("Send weekly engineering status summary", sam.DisplayName, "sam.patel@example.com",
                new DateTimeOffset(2026, 12, 10, 15, 0, 0, _now.Offset), new DateTimeOffset(2026, 12, 11, 16, 5, 0, _now.Offset), "w-done-6", sam.Id);

            AddDoneAt("Finalize design review slide deck", priya.DisplayName, "priya.nair@example.com",
                new DateTimeOffset(2026, 12, 11, 13, 0, 0, _now.Offset), new DateTimeOffset(2026, 12, 14, 10, 50, 0, _now.Offset), "w-done-7", priya.Id);
            AddDoneAt("Confirm speaker slots for town hall", maya.DisplayName, "maya.lin@example.com",
                new DateTimeOffset(2026, 12, 12, 9, 0, 0, _now.Offset), new DateTimeOffset(2026, 12, 14, 15, 20, 0, _now.Offset), "w-done-8", maya.Id);

            AddDoneAt("Send morning check-in notes", sam.DisplayName, "sam.patel@example.com",
                new DateTimeOffset(2026, 12, 14, 16, 0, 0, _now.Offset), new DateTimeOffset(2026, 12, 15, 8, 45, 0, _now.Offset), "w-done-9", sam.Id);
            AddDoneAt("Confirm the travel budget line with finance", maya.DisplayName, "maya.lin@example.com",
                new DateTimeOffset(2026, 12, 14, 17, 0, 0, _now.Offset), new DateTimeOffset(2026, 12, 15, 9, 30, 0, _now.Offset), "w-done-10", maya.Id);

            // Slipped tasks: one overdue in this week, one snoozed 3 times.
            var missedDue = new DateTimeOffset(2026, 12, 11, 17, 0, 0, _now.Offset);
            var askedFiveDaysAgo = new DateTimeOffset(2026, 12, 10, 9, 0, 0, _now.Offset);
            Store.Save(new TaskItem
            {
                Id = Guid.NewGuid(),
                Summary = "Send Sam the revised Q1 staffing numbers",
                Requester = sam.DisplayName,
                RequesterAddress = "sam.patel@example.com",
                ContactId = sam.Id,
                SourceKind = SourceKind.Email,
                SourceIds = ["w-slip-1"],
                CreatedAt = askedFiveDaysAgo,
                AskedAt = askedFiveDaysAgo,
                LastTouchedAt = new DateTimeOffset(2026, 12, 14, 11, 0, 0, _now.Offset),
                DueAt = missedDue,
                Effort = Effort.Medium,
                State = TaskState.Active,
            }, TaskEventCause.Owner, askedFiveDaysAgo, "w-slip-1");

            var askedSixDaysAgo = new DateTimeOffset(2026, 12, 9, 10, 30, 0, _now.Offset);
            Store.Save(new TaskItem
            {
                Id = Guid.NewGuid(),
                Summary = "Audit legacy shared-mailbox permissions",
                Requester = jordan.DisplayName,
                RequesterAddress = "jordan.lee@example.com",
                ContactId = jordan.Id,
                SourceKind = SourceKind.Email,
                SourceIds = ["w-slip-2"],
                CreatedAt = askedSixDaysAgo,
                AskedAt = askedSixDaysAgo,
                LastTouchedAt = new DateTimeOffset(2026, 12, 14, 16, 0, 0, _now.Offset),
                OwnerSnoozes = 3,
                Effort = Effort.Medium,
                State = TaskState.Active,
            }, TaskEventCause.Owner, askedSixDaysAgo, "w-slip-2");

            // Additional active tasks so "Who you owe" has 4 realistic people with clear counts.
            AddActive("Confirm Q1 hiring sign-off sheet", sam.DisplayName, "sam.patel@example.com", 2, 2, Effort.Quick, "w-owed-1", contactId: sam.Id);
            AddActive("Review Priya's onboarding checklist", priya.DisplayName, "priya.nair@example.com", 3, 1, Effort.Quick, "w-owed-2", contactId: priya.Id);
            AddActive("Check design review accessibility notes", priya.DisplayName, "priya.nair@example.com", 1, 3, Effort.Quick, "w-owed-3", contactId: priya.Id);
            AddActive("Share Q4 launch notes with the product group", maya.DisplayName, "maya.lin@example.com", 2, 4, Effort.Medium, "w-owed-4", contactId: maya.Id);

            // Waiting on tasks for sidebar badge consistency.
            AddWaiting("Send me the signed vendor quote for the March offsite", sam.DisplayName, "sam.patel@example.com", 7, "w-wait-1", contactId: sam.Id);
            AddWaiting("Confirm the vegetarian headcount for Thursday's workshop", priya.DisplayName, "priya.nair@example.com", 2, "w-wait-2", contactId: priya.Id);
            AddWaiting("Share the revised Q1 lab testing schedule", jordan.DisplayName, "jordan.lee@example.com", 3, "w-wait-3", contactId: jordan.Id);
        }

        private void AddActive(string summary, string requester, string address, int askedDaysAgo, int? dueInDays, Effort effort, string sourceId, DateTimeOffset? chasedAt = null, Guid? contactId = null, Guid? categoryId = null)
        {
            var at = askedDaysAgo == 0 ? _now.AddHours(-2) : new DateTimeOffset(_now.AddDays(-askedDaysAgo).Date.AddHours(10), _now.Offset);
            DateTimeOffset? due = dueInDays is { } d
                ? new DateTimeOffset(_now.AddDays(d).Date.AddHours(23).AddMinutes(59).AddSeconds(59), _now.Offset)
                : null;
            Store.Save(new TaskItem
            {
                Id = Guid.NewGuid(),
                Summary = summary,
                Requester = requester,
                RequesterAddress = address,
                ContactId = contactId,
                SourceKind = SourceKind.Email,
                SourceIds = [sourceId],
                CreatedAt = at,
                AskedAt = at,
                LastTouchedAt = at,
                ChasedAt = chasedAt,
                DueAt = due,
                Effort = effort,
                State = TaskState.Active,
                CategoryId = categoryId,
                CategoryManual = categoryId is not null,
            }, TaskEventCause.Owner, at, sourceId);
        }

        private Guid AddWaiting(string summary, string person, string address, int askedDaysAgo, string sourceId, Guid? contactId = null, DateTimeOffset? askedAtOverride = null, string? conversationId = null)
        {
            var id = Guid.NewGuid();
            var at = askedAtOverride ?? new DateTimeOffset(_now.AddDays(-askedDaysAgo).Date.AddHours(11), _now.Offset);
            Store.Save(new TaskItem
            {
                Id = id,
                Summary = summary,
                Requester = person,
                RequesterAddress = address,
                ContactId = contactId,
                Direction = TaskDirection.Waiting,
                SourceKind = SourceKind.Sent,
                SourceIds = [sourceId],
                ConversationId = conversationId,
                CreatedAt = at,
                AskedAt = at,
                LastTouchedAt = at,
                State = TaskState.Active,
            }, TaskEventCause.Mail, at, sourceId);
            return id;
        }

        public async Task Show(int width, int height, Screen screen, CopilotImportViewModel? copilot = null, PlanViewModel? plan = null)
        {
            Window = new MainWindow(Now, Triage, EndOfDay, AllTasks, Week, "Ctrl+Alt+Space", Status)
            {
                WindowStartupLocation = WindowStartupLocation.Manual,
                Left = -32000,
                Top = -32000,
                ShowActivated = false,
                ShowInTaskbar = false,
                AllowClose = true,
            };
            Window.SetDetail(Detail);
            Window.SetContacts(Contacts);
            if (copilot is not null) Window.SetCopilot(copilot);
            if (plan is not null) Window.SetPlan(plan);
            TextOptions.SetTextFormattingMode(Window, TextFormattingMode.Display);
            TextOptions.SetTextRenderingMode(Window, TextRenderingMode.Grayscale);
            Window.Show();
            (Window.Width, Window.Height) = (width, height);
            await Now.RefreshAsync(); // keep sidebar triage/waiting counts and Email(N) switcher live on every screen
            await Window.SwitchTo(screen);
            await Settle();
        }

        public void SavePng(string path)
        {
            Window.UpdateLayout();
            var root = (Visual)VisualTreeHelper.GetChild(Window, 0);
            SetGrayscaleText(root);
            Window.UpdateLayout();
            var scale = CaptureDpi / 96.0;
            var widthPx = Math.Max(1, (int)Math.Ceiling(Window.ActualWidth * scale));
            var heightPx = Math.Max(1, (int)Math.Ceiling(Window.ActualHeight * scale));
            var rtb = new RenderTargetBitmap(widthPx, heightPx, CaptureDpi, CaptureDpi, PixelFormats.Pbgra32);
            // Pre-fill with the opaque window background and encode as opaque RGB24 so premultiplied-alpha
            // rounding (alpha=254 on transparent-backed controls) never produces fringing in PNG viewers.
            var bg = new DrawingVisual();
            using (var dc = bg.RenderOpen())
                dc.DrawRectangle(Window.Background ?? Brushes.White, null, new Rect(0, 0, Window.ActualWidth, Window.ActualHeight));
            rtb.Render(bg);
            rtb.Render(root);

            var opaque = new FormatConvertedBitmap(rtb, PixelFormats.Rgb24, null, 0);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(opaque));
            using var file = File.Create(path);
            encoder.Save(file);
        }

        private static void SetGrayscaleText(DependencyObject node)
        {
            TextOptions.SetTextRenderingMode(node, TextRenderingMode.Grayscale);
            RenderOptions.SetClearTypeHint(node, ClearTypeHint.Auto);
            for (var i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
                SetGrayscaleText(VisualTreeHelper.GetChild(node, i));
        }

        public async Task Settle()
        {
            for (var i = 0; i < 4; i++)
            {
                await Task.Delay(50);
                await Dispatcher.Yield(DispatcherPriority.ContextIdle);
            }
        }

        public async Task Until(Func<bool> condition)
        {
            var limit = DateTime.UtcNow.AddSeconds(15);
            while (!condition())
            {
                Assert.True(DateTime.UtcNow < limit, "Timed out waiting for view state before screenshot capture.");
                await Task.Delay(10);
            }
            await Settle();
        }
    }

    private static void RunLight(Func<Stage, Task> work) => WpfHost.Run(() =>
    {
        var resources = WpfHost.AppResources();
        var previousDark = ThemeManager.ForceDark;
        var previousMode = ThemeManager.Mode;
        using var size = new TextSize(resources, 1);
        ThemeManager.ForceDark = false;
        ThemeManager.Mode = ThemeMode.Light;
        ThemeManager.Apply(resources);
        // Re-apply 1.0 text scale after ThemeManager.Apply (which reads Windows Accessibility TextScaleFactor).
        using var resetSize = new TextSize(resources, 1);

        var frame = new DispatcherFrame();
        Exception? failed = null;
        Dispatcher.CurrentDispatcher.BeginInvoke(async () =>
        {
            Stage? stage = null;
            try { await work(stage = new Stage()); }
            catch (Exception e) { failed = e; }
            finally
            {
                stage?.Window?.Close();
                ThemeManager.ForceDark = previousDark;
                ThemeManager.Mode = previousMode;
                ThemeManager.Apply(resources);
                frame.Continue = false;
            }
        });
        Dispatcher.PushFrame(frame);
        if (failed is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(failed);
        return 0;
    });
}

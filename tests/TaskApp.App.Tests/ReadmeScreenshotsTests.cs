using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using TaskApp.App.Theme;
using TaskApp.Core;
using TaskApp.Ui;
using TaskApp.Ui.Copilot;
using TaskApp.Ui.Meetings;
using TaskApp.Ui.Now;
using TaskApp.Ui.Plan;
using TaskApp.Ui.Rituals;
using TaskApp.Ui.Sync;
using TaskApp.Ui.Week;

namespace TaskApp.App.Tests;

/// <summary>
/// Opt-in capture of the five real WPF screenshots shown in <c>README.md</c>. Skipped in normal test runs; set
/// <c>TASK_CAPTURE_SCREENSHOTS=&lt;dir&gt;</c> and run on the hidden desktop (<c>hidden.py</c>) to regenerate them.
/// All data is 100% fictional (<c>example.com</c> addresses and invented names).
/// </summary>
public class ReadmeScreenshotsTests
{
    private const string EnvVar = "TASK_CAPTURE_SCREENSHOTS";
    private const double CaptureDpi = 192; // 2x DPI for crisp high-DPI README rendering

    // Fixed local clock (Tue 15 Dec 2026, 10:15) so relative labels ("Due tomorrow", "waiting 4 days", "Today 09:40") are deterministic.
    private static readonly DateTimeOffset BaseNow = new(2026, 12, 15, 10, 15, 0, TimeZoneInfo.Local.GetUtcOffset(new DateTime(2026, 12, 15, 10, 15, 0)));

    [SkippableFact]
    public void Capture_readme_screenshots()
    {
        var outDir = Environment.GetEnvironmentVariable(EnvVar);
        Skip.If(string.IsNullOrWhiteSpace(outDir), $"Set {EnvVar}=<dir> to capture README screenshots.");
        Directory.CreateDirectory(outDir!);

        CaptureWideNowLight(Path.Combine(outDir!, "wide-now-light.png"));
        CaptureWideTriageDark(Path.Combine(outDir!, "wide-triage-dark.png"));
        CaptureWideAllTasksLight(Path.Combine(outDir!, "wide-alltasks-light.png"));
        CaptureWideTodayDark(Path.Combine(outDir!, "wide-today-dark.png"));
        CaptureWideCopilotDark(Path.Combine(outDir!, "wide-copilot-dark.png"));

        foreach (var file in new[] { "wide-now-light.png", "wide-triage-dark.png", "wide-alltasks-light.png", "wide-today-dark.png", "wide-copilot-dark.png" })
        {
            var path = Path.Combine(outDir!, file);
            Assert.True(File.Exists(path), $"Missing screenshot: {path}");
            Assert.True(new FileInfo(path).Length > 4096, $"Screenshot looks empty: {path}");
        }
    }

    private static void CaptureWideNowLight(string path) => Run(dark: false, async s =>
    {
        var plan = s.SeedTodayPlan();
        await s.Show(1320, 760, Screen.Now, plan: plan);
        await s.Until(() => s.Now.Preview.HasPreview && plan.HasPlan);
        s.SavePng(path);
    });

    private static void CaptureWideTodayDark(string path) => Run(dark: true, async s =>
    {
        var plan = s.SeedTodayPlan();
        await s.Show(1320, 760, Screen.Now, plan: plan);
        await s.Until(() => s.Now.Preview.HasPreview && plan.HasPlan);
        s.SavePng(path);
    });

    private static void CaptureWideTriageDark(string path) => Run(dark: true, async s =>
    {
        s.SeedTriageTasks();
        await s.Show(1120, 680, Screen.Triage);
        await s.Until(() => s.Triage.HasCurrent && s.Triage.HasPreview);
        s.SavePng(path);
    });

    private static void CaptureWideAllTasksLight(string path) => Run(dark: false, async s =>
    {
        var topId = s.SeedAllTasksWithTimeline();
        await s.Show(1480, 920, Screen.AllTasks);
        await s.AllTasks.SetHistoryAsync(true);
        await s.Until(() => s.Detail.TaskId == topId && s.Detail.Preview.HasPreview && s.AllTasks.HasHistoryRows);
        s.SavePng(path);
    });

    private static void CaptureWideCopilotDark(string path) => Run(dark: true, async s =>
    {
        var paste = string.Join('\n',
            "TASK | 2026-12-16 | Priya Nair | teams | 2026-12-14 | Send Priya the updated vendor shortlist | https://teams.microsoft.com/l/message/example-shortlist",
            "TASK | 2026-12-17 | Alex Chen | teams | 2026-12-15 | Share the revised rollout timeline with engineering | https://teams.microsoft.com/l/message/example-rollout",
            "TASK | 2026-12-18 | Jordan Lee | teams | 2026-12-15 | Confirm the AV setup for the town hall | https://teams.microsoft.com/l/message/example-townhall",
            "END TASKS 3");
        var copilot = new CopilotImportViewModel(s.Core, new FakeCopilotHost(paste), s.Clock);
        await s.Show(1040, 620, Screen.Copilot, copilot);
        await copilot.PasteCommand.ExecuteAsync();
        await s.Settle();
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

        public Stage()
        {
            Clock = new FixedClock(_now);
            Service = new TaskService(Store, new CoreOptions { TrackWaiting = true, OfferDoneOnReply = true }, Clock);
            Core = new CoreGateway(Service);
            Now = new NowViewModel(Core, Clock);
            Now.UseMailOpener(new NoOpMailOpener());
            Now.UseReplyPanel(new FakeCopilotHost(), _ => null);
            Triage = new TriageViewModel(Core, Clock);
            EndOfDay = new EndOfDayViewModel(Core, Clock);
            AllTasks = new AllTasksViewModel(Core, clock: Clock, debounce: TimeSpan.Zero);
            Detail = new TaskDetailViewModel(Core, Clock);
            Detail.UseMailOpener(new NoOpMailOpener());
            Detail.UseCopilot(new FakeCopilotHost());
            Detail.UseList(AllTasks);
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
        public WeekViewModel Week { get; }
        public StatusViewModel Status { get; }
        public MainWindow Window { get; private set; } = null!;

        public void SeedNowTasks()
        {
            // 4 items waiting in triage so the header shows "4 to triage".
            for (var i = 1; i <= 4; i++)
            {
                var at = _now.AddHours(-i);
                Store.Save(new TaskItem
                {
                    Id = Guid.NewGuid(),
                    Summary = $"Review incoming draft {i}",
                    Requester = "Jordan Lee",
                    RequesterAddress = "jordan.lee@example.com",
                    SourceKind = SourceKind.Email,
                    SourceIds = [$"new-{i}"],
                    CreatedAt = at,
                    AskedAt = at,
                    LastTouchedAt = at,
                    State = TaskState.New,
                }, TaskEventCause.Mail, at);
            }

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

            // Waiting on (3) tasks so the wide sidebar shows live counts for Triage, Waiting on, and Asked again.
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

            // Mark two quick tasks completed earlier today so the Today wrap-up side shows real progress.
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

        private void AddDoneToday(string summary, string requester, string address, int doneHour, int doneMinute, string sourceId)
        {
            var askedAt = new DateTimeOffset(_now.AddDays(-1).Date.AddHours(15), _now.Offset);
            var doneAt = new DateTimeOffset(_now.Date.AddHours(doneHour).AddMinutes(doneMinute), _now.Offset);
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

            Clock.Now = doneAt;
            Service.Done(id);
            Clock.Now = _now;
        }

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

            // Other active tasks on the Tasks tab (mix of red Urgent, amber Soon, and neutral urgency bars).
            AddActive("Approve the vendor invoice for the March offsite", "Priya Nair", "priya.nair@example.com",
                askedDaysAgo: 1, dueInDays: 1, Effort.Quick, "mail-invoice");
            AddActive("Book the room for the design review", "Sam Patel", "sam.patel@example.com",
                askedDaysAgo: 2, dueInDays: null, Effort.Quick, "mail-room", chasedAt: _now.AddHours(-1));
            AddActive("Order the new badge printer", "Jonas Berg", "jonas.berg@example.com",
                askedDaysAgo: 5, dueInDays: null, Effort.Medium, "mail-printer");

            // One Done and one Not-for-me task so "Include done and dropped" shows emerald and muted-rose closed states.
            AddDoneToday("Confirm the travel budget line with finance", "Maya Lin", "maya.lin@example.com", doneHour: 9, doneMinute: 10, "mail-done-budget");
            AddDroppedToday("Join the regional IT procurement working group", "Jonas Berg", "jonas.berg@example.com", droppedHour: 8, droppedMinute: 35, "mail-dropped-it");

            // Waiting on (3) tasks so the second tab shows "Waiting on (3)".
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

        private void AddActive(string summary, string requester, string address, int askedDaysAgo, int? dueInDays, Effort effort, string sourceId, DateTimeOffset? chasedAt = null)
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
                SourceKind = SourceKind.Email,
                SourceIds = [sourceId],
                CreatedAt = at,
                AskedAt = at,
                LastTouchedAt = at,
                ChasedAt = chasedAt,
                DueAt = due,
                Effort = effort,
                State = TaskState.Active,
            }, TaskEventCause.Owner, at, sourceId);
        }

        private void AddWaiting(string summary, string person, string address, int askedDaysAgo, string sourceId)
        {
            var at = new DateTimeOffset(_now.AddDays(-askedDaysAgo).Date.AddHours(11), _now.Offset);
            Store.Save(new TaskItem
            {
                Id = Guid.NewGuid(),
                Summary = summary,
                Requester = person,
                RequesterAddress = address,
                Direction = TaskDirection.Waiting,
                SourceKind = SourceKind.Sent,
                SourceIds = [sourceId],
                CreatedAt = at,
                AskedAt = at,
                LastTouchedAt = at,
                State = TaskState.Active,
            }, TaskEventCause.Mail, at, sourceId);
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
            if (copilot is not null) Window.SetCopilot(copilot);
            if (plan is not null) Window.SetPlan(plan);
            TextOptions.SetTextFormattingMode(Window, TextFormattingMode.Display);
            TextOptions.SetTextRenderingMode(Window, TextRenderingMode.Grayscale);
            Window.Show();
            (Window.Width, Window.Height) = (width, height);
            await Window.SwitchTo(screen);
            if (screen == Screen.Now) await Now.RefreshAsync();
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

    private static void Run(bool dark, Func<Stage, Task> work) => WpfHost.Run(() =>
    {
        var resources = WpfHost.AppResources();
        var previousDark = ThemeManager.ForceDark;
        using var size = new TextSize(resources, 1);
        ThemeManager.ForceDark = dark;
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
                ThemeManager.Apply(resources);
                frame.Continue = false;
            }
        });
        Dispatcher.PushFrame(frame);
        if (failed is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(failed);
        return 0;
    });
}

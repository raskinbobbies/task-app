using TaskApp.Core;
using TaskApp.Ui.Sync;
using TaskApp.Ui.Testing;

namespace TaskApp.Ui.Tests;

public class TestSeamsTests
{
    private sealed class ManualClock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Fact]
    public void A_normal_start_has_no_seams()
    {
        var seams = TestSeams.Parse(["--background"], dataDirOverridden: false, now: null);
        Assert.False(seams.Any);
        Assert.Same(TimeProvider.System, seams.Clock);
        Assert.Empty(seams.Notes);
    }

    [Fact]
    public void Switches_are_ignored_without_TASK_DATA_DIR()
    {
        var seams = TestSeams.Parse(["--fake-mail", "mail", "--fake-model"], dataDirOverridden: false, now: "2026-12-09T09:00:00Z");
        Assert.False(seams.Any);
        Assert.Null(seams.FakeMailDir);
        Assert.False(seams.FakeModel);
        Assert.Same(TimeProvider.System, seams.Clock);
        Assert.Contains(seams.Notes, n => n.Contains("TASK_DATA_DIR"));
    }

    [Fact]
    public void Switches_turn_on_with_TASK_DATA_DIR()
    {
        var seams = TestSeams.Parse(["--FAKE-MODEL", "--fake-mail", "fixtures"], dataDirOverridden: true, now: null);
        Assert.True(seams.FakeModel);
        Assert.Equal(Path.GetFullPath("fixtures"), seams.FakeMailDir);
        Assert.Same(TimeProvider.System, seams.Clock);
    }

    [Fact]
    public void Fake_mail_without_a_folder_is_ignored()
    {
        var seams = TestSeams.Parse(["--fake-mail", "--fake-model"], dataDirOverridden: true, now: null);
        Assert.Null(seams.FakeMailDir);
        Assert.True(seams.FakeModel);
        Assert.Contains(seams.Notes, n => n.Contains("needs a folder"));
    }

    [Fact]
    public void TASK_NOW_starts_the_clock_there_and_it_keeps_running()
    {
        var real = new ManualClock(new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var seams = TestSeams.Parse([], dataDirOverridden: true, now: "2026-12-09T08:30:00+01:00", real);

        Assert.Equal(new DateTimeOffset(2026, 12, 9, 7, 30, 0, TimeSpan.Zero), seams.Clock.GetUtcNow());
        real.Now += TimeSpan.FromMinutes(5);
        Assert.Equal(new DateTimeOffset(2026, 12, 9, 7, 35, 0, TimeSpan.Zero), seams.Clock.GetUtcNow());
        Assert.True(seams.Any);
    }

    [Fact]
    public void TASK_NOW_without_an_offset_is_local_time()
    {
        Assert.True(TestSeams.TryParseNow("2026-12-09T08:30:00", out var start));
        Assert.Equal(TimeZoneInfo.Local.GetUtcOffset(new DateTime(2026, 12, 9, 8, 30, 0)), start.Offset);
        Assert.Equal(new DateTime(2026, 12, 9, 8, 30, 0), start.DateTime);
    }

    [Fact]
    public void Fake_voice_and_theme_turn_on_with_TASK_DATA_DIR_and_are_logged()
    {
        var seams = TestSeams.Parse(["--fake-voice", "hello.wav"], dataDirOverridden: true, now: null, theme: "Dark");
        Assert.Equal(Path.GetFullPath("hello.wav"), seams.FakeVoiceWav);
        Assert.True(seams.DarkTheme);
        Assert.True(seams.Any);
        Assert.Contains(seams.Notes, n => n.StartsWith("fake voice from "));
        Assert.Contains("theme dark", seams.Notes);
        Assert.False(TestSeams.Parse([], dataDirOverridden: true, now: null, theme: "light").DarkTheme);
    }

    [Fact]
    public void Fake_voice_and_theme_are_ignored_without_TASK_DATA_DIR()
    {
        var seams = TestSeams.Parse(["--fake-voice", "hello.wav"], dataDirOverridden: false, now: null, theme: "dark");
        Assert.False(seams.Any);
        Assert.Null(seams.FakeVoiceWav);
        Assert.Null(seams.DarkTheme);
        Assert.Contains(seams.Notes, n => n.Contains("TASK_DATA_DIR"));
    }

    [Fact]
    public void Fake_voice_needs_a_file_and_a_bad_theme_is_ignored()
    {
        var seams = TestSeams.Parse(["--fake-voice", "--fake-model"], dataDirOverridden: true, now: null, theme: "purple");
        Assert.Null(seams.FakeVoiceWav);
        Assert.Null(seams.DarkTheme);
        Assert.True(seams.FakeModel);
        Assert.Contains(seams.Notes, n => n.Contains("needs a WAV file"));
        Assert.Contains(seams.Notes, n => n.Contains("TASK_THEME ignored"));
    }

    [Fact]
    public void A_bad_TASK_NOW_keeps_the_real_clock()
    {
        var seams = TestSeams.Parse([], dataDirOverridden: true, now: "next tuesday");
        Assert.Same(TimeProvider.System, seams.Clock);
        Assert.Contains(seams.Notes, n => n.Contains("TASK_NOW ignored"));
    }
}

public class FakeMailTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "task-fake-mail-" + Guid.NewGuid().ToString("N"));
    private static readonly DateTimeOffset Now = new(2026, 12, 9, 10, 0, 0, TimeSpan.Zero);

    public FakeMailTests() => Directory.CreateDirectory(_dir);
    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private FakeMail Mail() => new(_dir, new FixedClock(Now));

    private const string MailJson = """
        [
          // Comments and trailing commas are fine.
          { "id": "m1", "from": "Sam Porter", "fromAddress": "sam@example.com", "to": ["alex@example.com"],
            "subject": "Send the Q3 deck", "body": "Can you send it by Friday?", "receivedAt": "2026-12-09T09:00:00Z" },
          { "id": "m2", "subject": "Old flagged ask", "body": "Please review.", "receivedAt": "2026-11-01T09:00:00Z",
            "flagged": true, "kind": "TeamsDigest" },
        ]
        """;

    [Fact]
    public async Task Reads_mail_newer_than_since_and_flagged_mail_of_any_age()
    {
        File.WriteAllText(Path.Combine(_dir, FakeMail.MailFile), MailJson);
        var source = Mail().Source();

        var read = new List<SourceMessage>();
        await foreach (var m in source.Source.ReadSinceAsync(new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero), default))
            read.Add(m);

        Assert.Equal(["m1", "m2"], read.Select(m => m.SourceId));
        var first = read[0];
        Assert.Equal("Sam Porter", first.From);
        Assert.Equal("sam@example.com", first.FromAddress);
        Assert.Equal(["alex@example.com"], first.To);
        Assert.Empty(first.Cc);
        Assert.Equal(SourceKind.Email, first.Kind);
        Assert.Equal(SourceKind.TeamsDigest, read[1].Kind);
        Assert.False(source.IsFlagged!(first));
        Assert.True(source.IsFlagged!(read[1]));
        Assert.Equal("mail", source.Name);

        read.Clear();
        await foreach (var m in source.Source.ReadSinceAsync(Now, default)) read.Add(m);
        Assert.Equal(["m2"], read.Select(m => m.SourceId));
    }

    private const string SentJson = """
        [
          { "id": "s1", "from": "Alex Rivera", "to": ["Sam Porter <sam@example.com>"], "subject": "Q3 deck question",
            "body": "Could you confirm the date?", "receivedAt": "2026-12-09T09:30:00Z", "conversationId": "conv-1",
            "kind": "TeamsDigest" },
          { "id": "s2", "subject": "Old flagged question", "body": "Waiting on this.", "receivedAt": "2026-11-01T09:00:00Z",
            "flagged": true },
        ]
        """;

    [Fact]
    public async Task Sent_mail_comes_from_sent_json_as_sent_kind_with_the_guarded_fields_and_extract_off()
    {
        File.WriteAllText(Path.Combine(_dir, FakeMail.SentFile), SentJson);
        File.WriteAllText(Path.Combine(_dir, FakeMail.MailFile), MailJson);
        var mail = Mail();
        var source = mail.SentSource();

        var read = new List<SourceMessage>();
        await foreach (var m in source.Source.ReadSinceAsync(new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero), default))
            read.Add(m);

        // Only sent after since: no flagged mail of any age (that is a later PR's), none of mail.json.
        var sent = Assert.Single(read);
        Assert.Equal("s1", sent.SourceId);
        Assert.Equal(SourceKind.Sent, sent.Kind); // the file's "kind" is ignored
        // As the guarded read (S6) gives it with the guard open.
        Assert.Equal("Alex Rivera", sent.From);
        Assert.Null(sent.FromAddress);
        Assert.Equal(["Sam Porter <sam@example.com>"], sent.To);
        Assert.Empty(sent.Cc);
        Assert.Equal("Could you confirm the date?", sent.Body);
        Assert.Equal("Q3 deck question", sent.Subject);
        Assert.Equal("conv-1", sent.ConversationId);
        Assert.Equal("sent", source.Name);
        Assert.Equal(PipelineHost.SentSource, source.Name);
        Assert.False(source.Extract);
        Assert.Null(source.IsFlagged); // flagged sent mail is S6's
        Assert.True(mail.Source().Extract); // the mail source still extracts
        Assert.DoesNotContain(mail.ReadMail(), m => m.Kind == SourceKind.Sent);
    }

    [Fact]
    public void Sent_mail_goes_through_the_body_cut_with_its_plain_text_field_default_false()
    {
        File.WriteAllText(Path.Combine(_dir, FakeMail.SentFile), """
            [
              { "id": "p", "subject": "a", "body": "plain", "receivedAt": "2026-12-10T09:00:00+00:00", "plainText": true },
              { "id": "h", "subject": "b", "body": "html", "receivedAt": "2026-12-10T09:00:00+00:00" },
            ]
            """);
        var mail = new FakeMail(_dir, new FixedClock(Now), (body, plainText) => $"{body}:{plainText}");

        Assert.Equal(["plain:True", "html:False"], mail.ReadSent().Select(m => m.Body));
        Assert.Equal(["plain", "html"], Mail().ReadSent().Select(m => m.Body)); // no cut given: bodies as written
    }

    [Fact]
    public async Task A_missing_sent_json_means_no_sent_mail()
    {
        await foreach (var _ in Mail().SentSource().Source.ReadSinceAsync(DateTimeOffset.MinValue, default))
            Assert.Fail("no sent mail expected");
    }

    [Fact]
    public async Task No_files_means_no_mail_and_no_meetings()
    {
        var mail = Mail();
        await foreach (var _ in mail.Source().Source.ReadSinceAsync(DateTimeOffset.MinValue, default))
            Assert.Fail("no mail expected");
        Assert.Empty(mail.EndedWithin(TimeSpan.FromHours(1)));
    }

    [Fact]
    public void A_broken_fixture_names_its_file()
    {
        var path = Path.Combine(_dir, FakeMail.MailFile);
        File.WriteAllText(path, "[ { \"id\": \"m1\", ");
        var ex = Assert.Throws<InvalidDataException>(() => Mail().ReadMail());
        Assert.Contains(path, ex.Message);
    }

    [Fact]
    public void Lists_meetings_that_ended_within_the_window_on_its_clock()
    {
        File.WriteAllText(Path.Combine(_dir, FakeMail.CalendarFile), """
            [
              { "id": "c1", "subject": "Planning", "start": "2026-12-09T09:00:00Z", "end": "2026-12-09T09:50:00Z" },
              { "id": "c2", "subject": "Earlier", "start": "2026-12-09T07:00:00Z", "end": "2026-12-09T08:00:00Z" },
              { "id": "c3", "subject": "Later", "start": "2026-12-09T10:00:00Z", "end": "2026-12-09T11:00:00Z",
                "attendance": "Organizer" }
            ]
            """);
        var ended = Mail().EndedWithin(TimeSpan.FromMinutes(30));
        var meeting = Assert.Single(ended);
        Assert.Equal("c1", meeting.Id);
        Assert.Equal("Planning", meeting.Subject);
    }

    [Fact]
    public void Today_lists_every_fixture_meeting_for_Plan_my_day()
    {
        File.WriteAllText(Path.Combine(_dir, FakeMail.CalendarFile), """
            [
              { "id": "c1", "subject": "Planning", "start": "2026-12-09T09:00:00Z", "end": "2026-12-09T09:50:00Z" },
              { "id": "c3", "subject": "Later", "start": "2026-12-09T10:00:00Z", "end": "2026-12-09T11:00:00Z", "hasAttendees": false }
            ]
            """);

        var today = Mail().Today();
        Assert.Equal(["c1", "c3"], today.Select(m => m.Id));
        Assert.False(today[1].HasAttendees); // a solo block comes through, for the plan to treat as busy
    }
}

public class FakeAskExtractorTests
{
    private static SourceMessage Message(string subject, string body, string from = "Sam Porter") =>
        new("id1", SourceKind.Email, from, null, [], [], subject, body, DateTimeOffset.UnixEpoch, null);

    [Fact]
    public async Task A_message_is_one_ask_named_after_its_subject()
    {
        var result = await new FakeAskExtractor().ExtractAsync(Message(" Send the Q3 deck ", "Body"), default);
        Assert.Equal(ExtractionStatus.Completed, result.Status);
        var ask = Assert.Single(result.Asks);
        Assert.True(ask.IsAsk);
        Assert.Equal("Send the Q3 deck", ask.Summary);
        Assert.Equal("Sam Porter", ask.Requester);
        Assert.Null(ask.DueAt);
    }

    [Fact]
    public async Task Without_a_subject_the_first_body_line_is_the_summary()
    {
        var result = await new FakeAskExtractor().ExtractAsync(Message("", "\n  Book the room\nthanks", from: ""), default);
        var ask = Assert.Single(result.Asks);
        Assert.Equal("Book the room", ask.Summary);
        Assert.Null(ask.Requester);
    }

    [Theory]
    [InlineData("UNREADABLE scan", ExtractionStatus.Failed)]
    [InlineData("BUSY again", ExtractionStatus.RetryLater)]
    public async Task Fixture_subjects_reach_the_skipped_and_waiting_states(string subject, ExtractionStatus expected)
    {
        var result = await new FakeAskExtractor().ExtractAsync(Message(subject, "Body"), default);
        Assert.Equal(expected, result.Status);
        Assert.Empty(result.Asks);
    }

    [Fact]
    public async Task FYI_is_not_an_ask()
    {
        var result = await new FakeAskExtractor().ExtractAsync(Message("fyi: new office hours", "No action needed"), default);
        Assert.Equal(ExtractionStatus.Completed, result.Status);
        Assert.Empty(result.Asks);
    }

    [Fact]
    public async Task The_fake_model_is_always_installed()
    {
        using var setup = new FakeModelSetup();
        Assert.Equal(FakeModelSetup.Path, await setup.FindInstalledAsync(default));
    }
}

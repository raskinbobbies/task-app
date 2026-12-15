using TaskApp.Core;

namespace TaskApp.Core.Tests;

public class TaskExportTests
{
    private static readonly TimeZoneInfo Zone = TimeZoneInfo.CreateCustomTimeZone("Plus one", TimeSpan.FromHours(1), "Plus one", "Plus one");
    private static readonly DateTimeOffset Asked = new(2025, 12, 10, 9, 0, 0, TimeSpan.Zero);
    private static readonly Dictionary<Guid, string> NoNames = [];

    private static string[] Lines(string csv) => csv.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);

    [Fact]
    public void CSV_has_a_header_and_CRLF_line_ends()
    {
        var csv = TaskExport.ToCsv([Fx.Task("Send the deck")], NoNames, Zone);

        Assert.StartsWith("Summary,State,Status,Requester,Due,Effort,Source,Asked,Closed,Notes\r\n", csv);
        Assert.EndsWith("\r\n", csv);
        Assert.DoesNotContain("\n", csv.Replace("\r\n", ""));
    }

    [Fact]
    public void An_empty_list_gives_only_the_header()
    {
        Assert.Equal("Summary,State,Status,Requester,Due,Effort,Source,Asked,Closed,Notes\r\n",
            TaskExport.ToCsv([], NoNames, Zone));
        Assert.Equal("# Tasks\r\n\r\nExported 2025-12-10.\r\n\r\nNo tasks.\r\n",
            TaskExport.ToMarkdown([], NoNames, Zone, Asked));
    }

    [Theory]
    [InlineData("Review budget, then reply", "\"Review budget, then reply\"")]
    [InlineData("Say \"yes\"", "\"Say \"\"yes\"\"\"")]
    [InlineData("Line one\nLine two", "\"Line one\nLine two\"")]
    [InlineData("Line one\r\nLine two", "\"Line one\r\nLine two\"")]
    [InlineData("Plain text", "Plain text")]
    public void CSV_quotes_commas_quotes_and_line_ends(string value, string expected) =>
        Assert.Equal(expected, TaskExport.CsvField(value));

    [Theory]
    [InlineData("=SUM(A1:A9)", "'=SUM(A1:A9)")]
    [InlineData("+44 20 7946", "'+44 20 7946")]
    [InlineData("-5 minutes", "'-5 minutes")]
    [InlineData("@channel", "'@channel")]
    [InlineData("\tcmd", "'\tcmd")]
    [InlineData("\rcmd", "\"'\rcmd\"")]
    [InlineData("  =HYPERLINK(x)", "'  =HYPERLINK(x)")]
    [InlineData(" \t=1+1", "' \t=1+1")]
    [InlineData("\n=SUM(A1)", "\"'\n=SUM(A1)\"")]
    [InlineData("  plain", "  plain")]
    [InlineData("Not a formula = fine", "Not a formula = fine")]
    public void CSV_guards_a_field_that_starts_like_a_formula(string value, string expected) =>
        Assert.Equal(expected, TaskExport.CsvField(value));

    [Fact]
    public void A_guarded_field_with_a_comma_is_both_guarded_and_quoted()
    {
        Assert.Equal("\"'=1+1, total\"", TaskExport.CsvField("=1+1, total"));
    }

    [Fact]
    public void The_guard_reaches_task_text_in_every_text_column()
    {
        var task = Fx.Task("=HYPERLINK(\"x\")", requester: "+Sam", state: TaskState.Active) with
        {
            Notes = "@owner, check",
        };

        var csv = TaskExport.ToCsv([task], NoNames, Zone);
        var row = Lines(csv)[1];

        Assert.StartsWith("\"'=HYPERLINK(\"\"x\"\")\",Active,,'+Sam,", row);
        Assert.EndsWith(",\"'@owner, check\"", row);
    }

    [Fact]
    public void Markdown_escapes_pipes_and_line_breaks_in_cells()
    {
        var task = Fx.Task("Send a | b\nthen c\\d");

        var md = TaskExport.ToMarkdown([task], NoNames, Zone, Asked);

        Assert.Contains("| Send a \\| b then c\\\\d |", md);
        Assert.DoesNotContain("| b\n", md);
        Assert.Equal(1, md.Split("\r\n").Count(l => l.StartsWith("| Send a")));
    }

    [Fact]
    public void Markdown_cells_from_mail_cannot_render_an_image_a_link_or_html()
    {
        var task = Fx.Task("![pixel](https://example.test/t.gif) [click](javascript:alert(1)) <img src=x> `code` *em*");

        var md = TaskExport.ToMarkdown([task], NoNames, Zone, Asked);
        var cell = md.Split("\r\n").Single(l => l.StartsWith("| !") || l.StartsWith("| \\!"));

        Assert.Contains("\\!\\[pixel\\]\\(https://example.test/t.gif\\)", cell);
        Assert.Contains("\\[click\\]\\(javascript:alert\\(1\\)\\)", cell);
        Assert.Contains("\\<img src=x\\>", cell);
        Assert.Contains("\\`code\\`", cell);
        Assert.Contains("\\*em\\*", cell);
        Assert.DoesNotContain("<img", md.Replace("\\<img", ""));
        Assert.DoesNotContain("](", md.Replace("\\](", ""));
    }

    [Fact]
    public void Markdown_has_one_table_per_state_that_has_tasks()
    {
        var md = TaskExport.ToMarkdown(
        [
            Fx.Task("Done one", state: TaskState.Done, asked: Asked),
            Fx.Task("Open one", state: TaskState.Active, asked: Asked),
            Fx.Task("Open two", state: TaskState.Snoozed, asked: Asked),
        ], NoNames, Zone, Asked);

        Assert.Contains("## Active (1)", md);
        Assert.Contains("## Snoozed (1)", md);
        Assert.Contains("## Done (1)", md);
        Assert.DoesNotContain("## Dropped", md);
        Assert.True(md.IndexOf("## Active") < md.IndexOf("## Snoozed"));
        Assert.True(md.IndexOf("## Snoozed") < md.IndexOf("## Done"));
        Assert.Equal(3, md.Split("\r\n").Count(l => l.StartsWith("| Summary |")));
    }

    [Fact]
    public void Dates_are_ISO_local_days_in_the_given_zone()
    {
        // 23:30 UTC on 12 Dec is already 13 Dec at UTC+1.
        var due = new DateTimeOffset(2025, 12, 12, 23, 30, 0, TimeSpan.Zero);
        var task = Fx.Task("Late", asked: Asked, due: due);

        var csv = TaskExport.ToCsv([task], NoNames, Zone);

        Assert.Contains(",2025-12-13,Medium,", csv);
        Assert.Equal("2025-12-10", TaskExport.Date(Asked, Zone));
        Assert.Null(TaskExport.Date(null, Zone));
    }

    [Fact]
    public void Requester_is_the_contact_name_and_addresses_are_never_exported()
    {
        var contact = Guid.NewGuid();
        var names = new Dictionary<Guid, string> { [contact] = "Priya Nair" };
        var known = Fx.Task("Known", requester: "priya.nair@example.test") with { ContactId = contact };
        var stranger = Fx.Task("Stranger", requester: "stranger@example.test");
        var typed = Fx.Task("Typed", requester: "Me");

        Assert.Equal("Priya Nair", TaskExport.RequesterName(known, names));
        Assert.Null(TaskExport.RequesterName(stranger, names));
        Assert.Equal("Me", TaskExport.RequesterName(typed, names));

        var csv = TaskExport.ToCsv([known, stranger], names, Zone);
        Assert.DoesNotContain("example.test", csv);
        Assert.Contains("Priya Nair", csv);
    }

    [Fact]
    public void Rows_come_open_first_then_oldest_ask_first()
    {
        var later = Fx.Task("Later open", asked: Asked.AddDays(2));
        var earlier = Fx.Task("Earlier open", asked: Asked);
        var dropped = Fx.Task("Dropped", state: TaskState.Dropped, asked: Asked.AddDays(-5));

        var order = TaskExport.Ordered([dropped, later, earlier]).Select(t => t.Summary).ToArray();

        Assert.Equal(["Earlier open", "Later open", "Dropped"], order);
    }

    [Fact]
    public void Closed_date_and_effort_are_written()
    {
        var done = Fx.Task("Finished", state: TaskState.Done, effort: Effort.Quick, asked: Asked) with
        {
            ClosedAt = new DateTimeOffset(2025, 12, 11, 15, 0, 0, TimeSpan.Zero),
        };

        var row = Lines(TaskExport.ToCsv([done], NoNames, Zone))[1];

        Assert.Equal("Finished,Done,,Sam Rivers,,Quick,Email,2025-12-10,2025-12-11,", row.Replace("\"", ""));
    }

    [Fact]
    public void CSV_has_a_Status_column_and_no_comments()
    {
        var none = Fx.Task("No status");
        var busy = Fx.Task("Busy") with { Progress = TaskProgress.InProgress };
        var waiting = Fx.Task("Waiting") with { Progress = TaskProgress.Waiting };

        var rows = Lines(TaskExport.ToCsv([none, busy, waiting], NoNames, Zone)).Skip(1).ToArray();

        Assert.Contains(rows, r => r.StartsWith("No status,Active,,"));
        Assert.Contains(rows, r => r.StartsWith("Busy,Active,In progress,"));
        Assert.Contains(rows, r => r.StartsWith("Waiting,Active,Waiting on someone,"));
    }

    [Fact]
    public void Every_CSV_cell_that_can_hold_owner_or_mail_text_is_guarded()
    {
        var contact = Guid.NewGuid();
        var names = new Dictionary<Guid, string> { [contact] = "=cmd|' /C calc'!A0" };
        var task = Fx.Task("=1+1", requester: "x", asked: Asked) with { ContactId = contact, Notes = "@SUM(A1)" };
        var typed = Fx.Task("+1", requester: "-2", asked: Asked.AddHours(1));

        var rows = Lines(TaskExport.ToCsv([task, typed], names, Zone)).Skip(1).ToArray();

        Assert.StartsWith("'=1+1,", rows[0]);
        Assert.Contains(",'=cmd|' /C calc'!A0,", rows[0]);
        Assert.EndsWith(",'@SUM(A1)", rows[0]);
        Assert.StartsWith("'+1,", rows[1]);
        Assert.Contains(",'-2,", rows[1]);
        // Whatever the text, no field starts with a formula character.
        foreach (var row in rows)
            foreach (var cell in row.Split(','))
                Assert.False(cell.Trim('"') is ['=' or '+' or '-' or '@' or '\t' or '\r', ..]);
    }

    private static readonly IReadOnlyList<ExportUpdate> OneUpdate =
        [new("Today 10:02", "Status: In progress", false), new("Tue 09:15", "Sent the draft | waiting on <Sam>", true)];

    [Fact]
    public void Markdown_lists_each_tasks_updates_under_its_table_when_given()
    {
        var task = Fx.Task("Send the deck") with { Progress = TaskProgress.InProgress };
        var other = Fx.Task("Quiet task");
        var updates = new Dictionary<Guid, IReadOnlyList<ExportUpdate>> { [task.Id] = OneUpdate };

        var md = TaskExport.ToMarkdown([task, other], NoNames, Zone, Asked, updates);

        Assert.Contains("| Summary | Status |", md);
        Assert.Contains("| Send the deck | In progress |", md);
        Assert.Contains("**Updates: Send the deck**", md);
        Assert.Contains("- Today 10:02: Status: In progress" + TaskExport.NewLine, md);
        Assert.Contains(@"- Tue 09:15 (comment): Sent the draft \| waiting on \<Sam\>" + TaskExport.NewLine, md);
        Assert.True(md.IndexOf("Today 10:02") < md.IndexOf("Tue 09:15"));
        Assert.DoesNotContain("Updates: Quiet task", md);
    }

    [Fact]
    public void Stamp_is_an_ISO_local_date_and_time_and_ampersands_are_escaped()
    {
        Assert.Equal("2025-12-11 00:30", TaskExport.Stamp(new DateTimeOffset(2025, 12, 10, 23, 30, 0, TimeSpan.Zero), Zone));
        Assert.Equal(@"a \&lt; b", TaskExport.MarkdownCell("a &lt; b"));
    }

    [Fact]
    public void Markdown_without_updates_has_none()
    {
        var task = Fx.Task("Send the deck");

        var md = TaskExport.ToMarkdown([task], NoNames, Zone, Asked);

        Assert.DoesNotContain("Updates", md);
    }
}

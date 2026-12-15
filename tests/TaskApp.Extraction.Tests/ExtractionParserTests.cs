using TaskApp.Core;

namespace TaskApp.Extraction.Tests;

public class ExtractionParserTests
{
    private static readonly SourceMessage Email = new(
        "m1", SourceKind.Email, "Priya Shah", "priya@x.example", ["alex@x.example"], [], "Numbers", "Send by Friday",
        new DateTimeOffset(2026, 3, 11, 9, 0, 0, TimeSpan.Zero), "c1");

    private static readonly DueDateResolver Dates = new(new DueDateOptions { TimeZone = TimeZoneInfo.Utc });

    [Fact]
    public void Parses_an_ask_and_resolves_the_due_phrase()
    {
        var a = ExtractionParser.ParseSingle(
            """{"is_ask": true, "summary": "Send Q1 numbers", "requester": "Priya", "due": "by Friday", "effort": "medium", "confidence": 0.9}""", Email, Dates);
        Assert.Equal(new ExtractedAsk("m1", true, "Send Q1 numbers", "Priya", new DateTimeOffset(2026, 3, 13, 23, 59, 59, TimeSpan.Zero), Effort.Medium, 0.9), a);
    }

    [Fact]
    public void An_echoed_screen_context_line_is_not_part_of_the_summary()
    {
        var screen = Email with { Kind = SourceKind.ScreenCapture };
        var a = ExtractionParser.ParseSingle("""{"is_ask":true,"summary":"[Screen: Teams · Project sync] Send the numbers","requester":"","due":"","effort":"quick","confidence":0.8}""", screen, Dates);
        Assert.Equal("Send the numbers", a.Summary);
    }

    [Fact]
    public void Email_ask_without_requester_falls_back_to_sender()
    {
        var a = ExtractionParser.ParseSingle("""{"is_ask":true,"summary":"Reply","requester":"","due":"","effort":"quick","confidence":0.8}""", Email, Dates);
        Assert.Equal("Priya Shah", a.Requester);
        Assert.Null(a.DueAt);
    }

    [Fact]
    public void Owner_note_without_requester_keeps_none()
    {
        var note = Email with { Kind = SourceKind.ManualCapture, From = "Alex" };
        var a = ExtractionParser.ParseSingle("""{"is_ask":true,"summary":"Call Diego","requester":"none","due":"","effort":"quick","confidence":0.8}""", note, Dates);
        Assert.Null(a.Requester);
    }

    [Fact]
    public void Not_an_ask_drops_fields_but_keeps_confidence()
    {
        var a = ExtractionParser.ParseSingle("""{"is_ask":false,"summary":"x","requester":"Priya","due":"Friday","effort":"quick","confidence":0.7}""", Email, Dates);
        Assert.Equal(ExtractionParser.NotAsk(Email, 0.7), a);
    }

    [Theory]
    [InlineData("")]
    [InlineData("I think this is an ask.")]
    [InlineData("{\"is_ask\": tru")]
    [InlineData("{\"summary\": \"x\"}")]
    [InlineData("{\"is_ask\": \"yes\"}")]
    [InlineData("[1,2]")]
    public void Garbage_is_not_an_ask_with_zero_confidence(string output) =>
        Assert.Equal(ExtractionParser.NotAsk(Email), ExtractionParser.ParseSingle(output, Email, Dates));

    [Fact]
    public void Tolerates_text_around_the_json_and_clamps_confidence()
    {
        var a = ExtractionParser.ParseSingle("Sure! {\"is_ask\":true,\"summary\":\"Do it\",\"confidence\":7} done", Email, Dates);
        Assert.True(a.IsAsk);
        Assert.Equal(1, a.Confidence);
        Assert.Equal(Effort.Unknown, a.Effort);
    }

    [Fact]
    public void Digest_gives_one_ask_per_item_with_numbered_ids()
    {
        var digest = Email with { Kind = SourceKind.TeamsDigest, From = "Microsoft Teams" };
        var asks = ExtractionParser.ParseDigest(
            """{"asks":[{"summary":"Send slides","requester":"Marcus","due":"before my 4pm","effort":"quick","confidence":0.9},{"summary":"","requester":"x"},{"summary":"Check comments","requester":"Hannah","due":"by Friday","effort":"medium","confidence":0.8}]}""",
            digest, Dates);
        Assert.Equal(["m1#1", "m1#2"], asks.Select(a => a.SourceId));
        Assert.Equal(["Marcus", "Hannah"], asks.Select(a => a.Requester));
        Assert.Equal(16, asks[0].DueAt!.Value.Hour);
        Assert.Empty(ExtractionParser.ParseDigest("not json", digest, Dates));
        Assert.Empty(ExtractionParser.ParseDigest("""{"asks":[]}""", digest, Dates));
    }
}

/// <summary>An empty forward (docs/EXTRACTION.md, "Empty forwards"): the forwarder asks, dates count from the forwarded message.</summary>
public class EmptyForwardParserTests
{
    private static readonly DueDateResolver Dates = new(new DueDateOptions { TimeZone = TimeZoneInfo.Utc });

    // Received Wednesday 11 March 2026; the forwarded message was sent Monday 2 March.
    private static SourceMessage Forward(DateTime? sent) => new(
        "m1", SourceKind.Email, "Sam Okafor", "sam@x.example", ["alex@x.example"], [], "FW: Venue list",
        EmptyForward.Note(sent) + "\n\nHi Sam, could you send me the venue list by Friday?",
        new DateTimeOffset(2026, 3, 11, 9, 0, 0, TimeSpan.Zero), "c1");

    private const string Output = """{"is_ask":true,"summary":"Send the venue list","requester":"Lena","due":"by Friday","effort":"quick","confidence":0.9}""";

    [Fact]
    public void The_forwarder_is_the_requester_and_friday_is_the_forwarded_message_s_friday()
    {
        var a = ExtractionParser.ParseSingle(Output, Forward(new DateTime(2026, 3, 2, 10, 0, 0)), Dates);
        Assert.Equal("Sam Okafor", a.Requester);
        Assert.Equal(new DateTimeOffset(2026, 3, 6, 23, 59, 59, TimeSpan.Zero), a.DueAt);
    }

    [Theory]
    [InlineData("by Friday")]
    [InlineData("tomorrow")]
    [InlineData("next week")]
    [InlineData("by the 15th")]
    [InlineData("EOD")]
    [InlineData("in 3 days")]
    [InlineData("3/4")]
    [InlineData("by 14/3")]
    [InlineData("by 3 April")]
    [InlineData("18 December")]
    [InlineData("Friday 18 December")]
    public void Without_the_forwarded_message_s_date_a_date_without_a_year_is_dropped(string due) =>
        Assert.Null(ExtractionParser.ParseSingle(Due(due), Forward(null), Dates).DueAt);

    [Theory]
    [InlineData("by 18 December 2026", 2026, 12, 18)]
    [InlineData("Friday 18 December 2026", 2026, 12, 18)]
    [InlineData("2026-03-20", 2026, 3, 20)]
    [InlineData("03/04/2026", 2026, 4, 3)]
    [InlineData("18 December 2026 at 3.05", 2026, 12, 18)]
    public void Without_the_forwarded_message_s_date_a_date_with_a_year_is_kept(string due, int year, int month, int day) =>
        Assert.Equal(new DateTime(year, month, day), ExtractionParser.ParseSingle(Due(due), Forward(null), Dates).DueAt?.Date);

    private static string Due(string due) => Output.Replace("by Friday", due);

    [Fact]
    public void A_reply_subject_is_read_as_before()
    {
        var a = ExtractionParser.ParseSingle(Output, Forward(new DateTime(2026, 3, 2, 10, 0, 0)) with { Subject = "RE: Venue list" }, Dates);
        Assert.Equal(("Lena", new DateTimeOffset(2026, 3, 13, 23, 59, 59, TimeSpan.Zero)), (a.Requester, a.DueAt));
    }
}

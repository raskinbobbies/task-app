using TaskApp.Core;

namespace TaskApp.Extraction.Tests;

public class TeamsDigestTests
{
    // What the Outlook source writes for a digest it recognised (TeamsDigestText.Format). Fictional.
    private static readonly DigestConversation[] Chats =
    [
        new("Budget review",
        [
            new("Alex Rivera", "10:42 AM", "Can you send the numbers by Friday?"),
            new("Sam Lee", "9:15 AM", "I posted the draft in the channel, can you check it today?"),
            new("Diego Morales (External)", "Yesterday at 4:15 PM", "Thanks, Priya shared the file and Jordan replied already"),
        ]),
        new("Site visit", [new("Jordan Lee", "Dec 9, 11:05 AM", "We liked the plan (see 3.2): Pat commented on the dates"), new("He Wei", "8:01", "")]),
    ];

    [Fact]
    public void Parsed_digest_is_read_back_one_entry_per_message_and_none_is_dropped()
    {
        var body = TeamsDigestText.Format(Chats);
        Assert.StartsWith("Teams missed activity: 2 chat(s), 5 message(s).\n\nChat: Budget review\n- Alex Rivera (10:42 AM): Can you", body);
        var chats = TeamsDigest.Split(body);
        Assert.Equal([1, 2, 3, 4, 5], chats.Select(c => c.Index));
        Assert.Equal(["Alex Rivera", "Sam Lee", "Diego Morales (External)", "Jordan Lee", "He Wei"], chats.Select(c => c.Sender));
        Assert.Equal(Chats.SelectMany(c => c.Messages).Select(m => m.Text), chats.Select(c => c.Text));
        Assert.Equal("Sam Lee in Budget review (9:15 AM)", chats[1].Header); // "I posted…" is its text, not a header
        Assert.Equal("Jordan Lee in Site visit (Dec 9, 11:05 AM)", chats[3].Header);
    }

    [Fact]
    public void A_digest_with_lone_carriage_returns_is_split_the_same_way()
    {
        var body = TeamsDigestText.Format(Chats);
        Assert.Equal(TeamsDigest.Split(body), TeamsDigest.Split(body.Replace("\n", "\r")));
    }

    [Theory]
    [InlineData("Teams missed activity: 2 chat(s), 1 message(s).\n\nChat: A\n- Pat Doe (9:00): Ping")] // counts don't match
    [InlineData("Teams missed activity: 1 chat(s), 1 message(s).\n\nChat: A\n- Pat Doe (9:00): Ping\nstray line")]
    [InlineData("Teams notification (layout not recognised):\nYour team has a new post\nSee what's new")]
    public void Text_that_is_not_exactly_the_parsed_form_is_not_read_as_one(string body)
    {
        Assert.False(TeamsDigestText.TryParse(body, out _));
        Assert.Empty(TeamsDigest.Split(body)); // read whole instead
    }

    [Theory]
    [InlineData("Thanks, Priya shared the file")]
    [InlineData("Thanks Priya shared the file in the channel")]
    [InlineData("Has Jordan replied yet?")]
    [InlineData("Has Jordan replied in the thread")]
    [InlineData("Nobody commented…")]
    [InlineData("Nobody commented on your post")]
    [InlineData("i posted it")]
    [InlineData("I posted the draft in the channel")]
    [InlineData("priya shah mentioned you in Finance Ops")]
    [InlineData("Priya Shah mentioned you in Finance Ops.")]
    [InlineData("Priya Shah replied")]
    [InlineData("Priya Shah shared the file")]
    [InlineData("Note: Sam Lee replied in the thread")]
    [InlineData("- Sam Lee (9:15 AM): Jordan Lee sent you a message")]
    [InlineData("Yesterday Jordan Lee sent you a message about it")]
    public void Free_text_is_not_a_header(string line) => Assert.Empty(TeamsDigest.Split(line + "\n\"text\""));

    [Theory]
    [InlineData("He Wei mentioned you in Finance Ops > General", "He Wei")]
    [InlineData("You Chen replied in Finance Ops > General", "You Chen")]
    [InlineData("Priya Shah sent you a message", "Priya Shah")]
    [InlineData("Diego Morales (External) sent you a message", "Diego Morales (External)")]
    [InlineData("Anne-Marie O'Neil shared a file in Site visit", "Anne-Marie O'Neil")]
    [InlineData("Jordan Lee replied to your message", "Jordan Lee")]
    [InlineData("Sam liked your message", "Sam")]
    [InlineData("Will Smith sent you a message", "Will Smith")]
    [InlineData("Hope Carter mentioned you in Site visit", "Hope Carter")]
    [InlineData("We Chen shared a file in Site visit", "We Chen")]
    public void Digest_header_shapes_split(string line, string sender)
    {
        var chat = Assert.Single(TeamsDigest.Split("Catch up on what you missed\n\n" + line + "\n\"Can you check?\"\n\nOpen Teams"));
        Assert.Equal((sender, line, "\"Can you check?\""), (chat.Sender, chat.Header, chat.Text));
    }

    [Fact]
    public void Header_verbs_inside_message_text_do_not_split_a_chat()
    {
        var chats = TeamsDigest.Split(
            "Priya Shah mentioned you in Finance Ops > General\nI posted the accruals file.\nHas Jordan replied yet?\nThanks, Sam shared the file\n\n" +
            "Jordan Lee replied in Finance Ops > General\n\"Done\"\n\nOpen Teams");
        Assert.Equal(["Priya Shah", "Jordan Lee"], chats.Select(c => c.Sender));
        Assert.Equal("I posted the accruals file.\nHas Jordan replied yet?\nThanks, Sam shared the file", chats[0].Text);
    }

    [Fact]
    public void Given_names_that_are_also_words_keep_their_chat()
    {
        var chats = TeamsDigest.Split("Will Smith sent you a message\n\"Sign off today?\"\n\nPriya Shah sent you a message\n\"Ping\"");
        Assert.Equal(["Will Smith", "Priya Shah"], chats.Select(c => c.Sender));
        Assert.Equal("\"Sign off today?\"", chats[0].Text);
    }

    [Theory]
    [InlineData("Please send the report today\nPriya Shah sent you a message\n\"Ping\"")]
    [InlineData("Catch up on what you missed\n\"Sign off today?\"\n\nPriya Shah sent you a message\n\"Ping\"")]
    public void A_header_after_free_text_means_read_it_whole_so_nothing_is_dropped(string body) => Assert.Empty(TeamsDigest.Split(body));

    // 25 messages of 400 characters each: 10,000 characters, past the whole-read path's 6,000 character trim and
    // its 8 asks. Fictional.
    private static readonly string BigDigest = TeamsDigestText.Format(
    [
        new("Budget review", Enumerable.Range(1, 13).Select(i => new DigestMessage("Sam Lee", "9:15 AM", $"Can you check item {i}? " + new string('x', 380))).ToList()),
        new("Site visit", Enumerable.Range(14, 12).Select(i => new DigestMessage("Jordan Lee", "9:40 AM", $"Can you check item {i}? " + new string('x', 380))).ToList()),
    ]);

    [Fact]
    public void A_big_parsed_digest_is_still_split_one_entry_per_message()
    {
        var chats = TeamsDigest.Split(BigDigest);
        Assert.Equal(Enumerable.Range(1, 25), chats.Select(c => c.Index));
        Assert.All(chats, c => Assert.StartsWith($"Can you check item {c.Index}? ", c.Text));
    }

    [Fact]
    public async Task Every_ask_in_a_25_message_digest_is_found()
    {
        var requests = new List<GenerationRequest>();
        var generator = new RecordingGenerator(requests);
        var result = await new LlamaAskExtractor(generator, Options()).ExtractAsync(Big, CancellationToken.None);

        Assert.Equal(ExtractionStatus.Completed, result.Status);
        Assert.Null(result.Error);
        Assert.Equal(Enumerable.Range(1, 25).Select(i => $"d1#{i}"), result.Asks.Select(a => a.SourceId));
        // One single-ask generation per message, each with that message's whole text: nothing trimmed or capped.
        Assert.Equal(25, requests.Count);
        Assert.All(requests, r => Assert.Equal(ExtractionPrompt.SingleGrammar, r.Grammar));
        Assert.All(Enumerable.Range(1, 25), i => Assert.Contains($"Can you check item {i}? " + new string('x', 380), requests[i - 1].User));
    }

    private static readonly SourceMessage Big = new("d1", SourceKind.TeamsDigest, "Microsoft Teams", null, [], [], "You have new activity",
        BigDigest, new DateTimeOffset(2026, 12, 10, 9, 45, 0, TimeSpan.Zero), null);

    private static ExtractorOptions Options(TimeSpan? budget = null) =>
        new() { ModelPath = "unused.gguf", OwnerName = "Alex", DueDates = new() { TimeZone = TimeZoneInfo.Utc }, DigestBudget = budget ?? TimeSpan.FromMinutes(10) };

    [Fact]
    public async Task A_message_that_times_out_is_skipped_and_named_and_every_other_ask_is_kept()
    {
        var generator = new RecordingGenerator([], r => { if (r.User.Contains("check item 22?")) throw new TimeoutException("slow"); });
        var result = await new LlamaAskExtractor(generator, Options()).ExtractAsync(Big, CancellationToken.None);

        Assert.Equal(ExtractionStatus.Completed, result.Status);
        Assert.Equal(Enumerable.Range(1, 25).Where(i => i != 22).Select(i => $"d1#{i}"), result.Asks.Select(a => a.SourceId));
        Assert.Equal("chat 22 of 25: timed out after 60 s", result.Error);
    }

    [Fact]
    public async Task A_digest_where_every_message_times_out_is_tried_again_not_lost()
    {
        var generator = new RecordingGenerator([], _ => throw new TimeoutException("slow"));
        var result = await new LlamaAskExtractor(generator, Options()).ExtractAsync(Big, CancellationToken.None);
        Assert.Equal(ExtractionStatus.RetryLater, result.Status);
        Assert.StartsWith(LlamaAskExtractor.PerMessage + "chat 1 of 25: timed out", result.Error);
    }

    [Fact]
    public async Task A_digest_over_its_time_budget_keeps_what_is_done_and_names_the_rest()
    {
        var clock = new StepClock();
        var requests = new List<GenerationRequest>();
        var generator = new RecordingGenerator(requests, _ => clock.Advance(TimeSpan.FromMinutes(1))); // a slow model
        var result = await new LlamaAskExtractor(generator, () => Options(TimeSpan.FromMinutes(10)), clock).ExtractAsync(Big, CancellationToken.None);

        Assert.Equal(ExtractionStatus.Completed, result.Status);
        Assert.Equal(10, requests.Count); // the model is given back after 10 minutes
        Assert.Equal(Enumerable.Range(1, 10).Select(i => $"d1#{i}"), result.Asks.Select(a => a.SourceId));
        Assert.Equal("chats 11 to 25 of 25: not read, the digest took over 10 minutes", result.Error);
    }

    private sealed class StepClock : TimeProvider
    {
        private long _ticks = 1_000;
        public void Advance(TimeSpan by) => _ticks += by.Ticks;
        public override long GetTimestamp() => _ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    }

    private sealed class RecordingGenerator(List<GenerationRequest> requests, Action<GenerationRequest>? before = null) : ITextGenerator
    {
        public Task<GenerationResult> GenerateAsync(GenerationRequest request, CancellationToken cancellationToken)
        {
            before?.Invoke(request);
            requests.Add(request);
            return Task.FromResult(new GenerationResult(
                """{"is_ask":true,"summary":"Check the item","requester":"","due":"","effort":"quick","confidence":0.9}""", false));
        }
    }
}

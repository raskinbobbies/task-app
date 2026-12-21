using TaskApp.Core;

namespace TaskApp.Extraction.Tests;

/// <summary>
/// The prompts and grammars are C# raw strings, so a CRLF checkout (Windows, autocrlf) would put '\r' into the text
/// the model sees. The evals ran on LF builds: every request must be LF-only. <c>.gitattributes</c> keeps the source LF.
/// </summary>
public class PromptLineEndingTests
{
    private static readonly ExtractorOptions Options =
        new() { ModelPath = "unused.gguf", OwnerName = "Alex", OwnerAliases = ["Al"], DueDates = new() { TimeZone = TimeZoneInfo.Utc } };

    private static SourceMessage Message(SourceKind kind) => new(
        "m1", kind, "Priya Shah", "priya@x.example", ["alex@x.example"], [], "Numbers", "Send by Friday",
        new DateTimeOffset(2026, 3, 11, 9, 0, 0, TimeSpan.Zero), "c1");

    [Theory]
    [InlineData(SourceKind.Email)]
    [InlineData(SourceKind.Meeting)]
    [InlineData(SourceKind.ScreenCapture)]
    public void Extraction_system_prompt_and_single_grammar_have_no_carriage_return(SourceKind kind)
    {
        var request = ExtractionPrompt.Single(Message(kind), Options);
        Assert.DoesNotContain('\r', request.System);
        Assert.DoesNotContain('\r', request.Grammar);
    }

    [Fact]
    public void Digest_and_chat_requests_have_no_carriage_return()
    {
        var digest = ExtractionPrompt.Digest(Message(SourceKind.TeamsDigest), Options);
        Assert.DoesNotContain('\r', digest.System);
        Assert.DoesNotContain('\r', digest.Grammar);

        var chat = ExtractionPrompt.Chat(Message(SourceKind.TeamsDigest), new DigestChat(1, "Priya Shah", "Priya Shah:", "Can you send it?"), Options);
        Assert.DoesNotContain('\r', chat.System);
    }

    [Fact]
    public void Grammar_constants_have_no_carriage_return()
    {
        Assert.DoesNotContain('\r', LocalAiBridgeServer.FreeTextGrammar);
        Assert.DoesNotContain('\r', ExtractionPrompt.SingleGrammar);
        Assert.DoesNotContain('\r', ExtractionPrompt.DigestGrammar);
        Assert.DoesNotContain('\r', ExtractionPrompt.SentGrammar);
    }

    [Fact]
    public void Sent_request_has_no_carriage_return()
    {
        var request = ExtractionPrompt.Sent(Message(SourceKind.Sent), Options);
        Assert.DoesNotContain('\r', request.System);
        Assert.DoesNotContain('\r', request.Grammar);
    }

    [Fact]
    public void Reflect_system_prompt_and_grammar_have_no_carriage_return()
    {
        var request = ReflectPrompt.Build(
            [new ReflectTask(Guid.NewGuid(), MemoryAction.Done, Effort.Large, null, null, "Draft pricing proposal", DateTimeOffset.UnixEpoch)], []);
        Assert.DoesNotContain('\r', request.System);
        Assert.DoesNotContain('\r', request.Grammar);
        Assert.DoesNotContain('\r', ReflectPrompt.Grammar(3));
    }

    [Fact]
    public void Draft_reply_system_prompt_and_grammar_have_no_carriage_return()
    {
        var request = DraftReplyPrompt.Build(new DraftRequest("Priya Shah", "Alex", "Numbers", "Send numbers", Body: "Send by Friday"));
        Assert.DoesNotContain('\r', request.System);
        Assert.DoesNotContain('\r', request.Grammar);
    }
}

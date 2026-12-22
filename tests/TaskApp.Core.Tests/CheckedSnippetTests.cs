namespace TaskApp.Core.Tests;

public sealed class CheckedSnippetTests
{
    [Theory]
    [InlineData("CAUTION: external message")]
    [InlineData("[external] from outside")]
    [InlineData("External email")]
    [InlineData("This email originated from outside our office")]
    [InlineData("You don't often get email from someone")]
    [InlineData("[EXTERNAL EMAIL]")]
    [InlineData("Warning: this message came from an external sender")]
    [InlineData("CAUTION: Do not open attachments")]
    [InlineData("Do not click links or open attachments")]
    [InlineData("Do not click links or open attachments unless you recognize the sender.")]
    [InlineData("Hi John,")]
    [InlineData("hi there,")]
    [InlineData("Dear Mr. Smith,")]
    [InlineData("Dear team,")]
    [InlineData("Dear colleagues in our London office,")]
    [InlineData("Good morning,")]
    [InlineData("Hallo zusammen,")]
    [InlineData("Bonjour")]
    [InlineData("GUTEN TAG!")]
    public void Skips_leading_noise(string first) =>
        Assert.Equal("Review the deck", CheckedSnippet.From([" ", first, "", " Review\t the ", "deck "]));

    [Theory]
    [InlineData("Hi John, please review", "Please review")]
    [InlineData("Salut! bonjour.", "Bonjour.")]
    [InlineData("Dear A B C D: ready?", "Ready?")]
    [InlineData("Hi one two three four five, review", "Hi one two three four five, review")]
    [InlineData("Hello Fresh order shipped", "Hello Fresh order shipped")]
    [InlineData("Hi there is a problem", "Hi there is a problem")]
    [InlineData("Hi John, thanks!", "Hi John, thanks!")]
    [InlineData("Hi John,", "Hi John,")]
    [InlineData("[EXTERNAL] Hi John, please approve invoice 12", "Please approve invoice 12")]
    [InlineData("[External Email] Invoice 12 is due", "Invoice 12 is due")]
    [InlineData("Caution: the lift is out of order", "Caution: the lift is out of order")]
    [InlineData("External email policy changes on Friday", "External email policy changes on Friday")]
    [InlineData("Don't open the attachment yet, it is a draft", "Don't open the attachment yet, it is a draft")]
    [InlineData("Hello Fresh: your box is late", "Hello Fresh: your box is late")]
    [InlineData("Hello Fresh order shipped!", "Hello Fresh order shipped!")]
    [InlineData("Hi there is a problem, please investigate", "Hi there is a problem, please investigate")]
    [InlineData("Afternoon session: room 4 moved", "Afternoon session: room 4 moved")]
    [InlineData("Morning meeting, now in room 4", "Morning meeting, now in room 4")]
    [InlineData("Dear Mr. Smith, the lease is ready", "The lease is ready")]
    public void Inline_or_intact(string input, string expected) =>
        Assert.Equal(expected, CheckedSnippet.From([input]));

    [Theory]
    [InlineData("Thanks")]
    [InlineData("FYI")]
    [InlineData("Hey there?")]
    [InlineData("Good morning everyone.")]
    public void Keeps_prose(string first) =>
        Assert.Equal(first + " Next", CheckedSnippet.From([first, "Next"]));

    [Fact]
    public void Strips_stacked_banners_and_greetings()
    {
        Assert.Equal("Please review", CheckedSnippet.From(["[External]", "Caution: outside", "Hi John, please review"]));
        Assert.Equal("Hi", CheckedSnippet.From(["Hi", "Hi", "Hi", "Hi"]));
        Assert.Equal("", CheckedSnippet.From([]));
        Assert.Equal("Review", CheckedSnippet.From(["CAUTION: external sender", "Do not click links or open attachments", "[External]", "Hi John,", "Review"]));
    }

    [Fact]
    public void A_fallback_never_brings_a_banner_back()
    {
        Assert.Equal("Hi John, thanks!", CheckedSnippet.From(["[EXTERNAL] From outside", "Hi John, thanks!"]));
        Assert.Equal("Hi John,", CheckedSnippet.From(["[EXTERNAL]", "Hi John,"]));
        Assert.Equal("", CheckedSnippet.From(["CAUTION: external email"]));
    }

    [Fact]
    public void Cap_includes_ellipsis_and_never_splits_a_surrogate_pair()
    {
        Assert.Equal(new string('a', 239) + "\u2026", CheckedSnippet.From([new string('a', 241)]));
        Assert.Equal("a\u2026", CheckedSnippet.From(["a\U0001F600bc"], 3));
        Assert.Equal("abc", CheckedSnippet.From(["abc"], 3));
    }
}

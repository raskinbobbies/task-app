namespace TaskApp.Core.Tests;

public sealed class MailPreviewTextTests
{
    private static string Text(string? body) => string.Join("\n", MailPreviewText.Clean(body));
    private static IReadOnlyList<string> Card(string body) => MailPreviewText.Narrow(MailPreviewText.Clean(body));

    [Fact]
    public void Null_and_blank_bodies_give_no_lines()
    {
        Assert.Empty(MailPreviewText.Clean(null));
        Assert.Empty(MailPreviewText.Clean(""));
        Assert.Empty(MailPreviewText.Clean(" \r\n\r\n  "));
    }

    [Fact]
    public void A_short_mail_is_kept_whole_with_crlf_normalised()
    {
        Assert.Equal("Hi Alex,\n\nCan you approve the invoice by Friday?", Text("Hi Alex,\r\n\r\nCan you approve the invoice by Friday?\r\n"));
    }

    [Fact]
    public void An_Outlook_header_block_cuts_the_quoted_history()
    {
        var body = "Yes, go ahead.\r\n\r\nFrom: Sam Rivers <sam.rivers@example.test>\r\nSent: Wednesday, 3 December 2026 09:15\r\nTo: Alex Kim\r\nSubject: Invoice\r\n\r\nPlease approve.";
        Assert.Equal("Yes, go ahead.", Text(body));
    }

    [Fact]
    public void An_original_message_line_cuts_the_rest()
    {
        Assert.Equal("Thanks, noted.", Text("Thanks, noted.\n\n-----Original Message-----\nFrom: Sam\nSent: Monday\nOld text"));
    }

    [Fact]
    public void An_On_wrote_line_cuts_the_rest_also_when_wrapped_before_the_address()
    {
        Assert.Equal("Will do.", Text("Will do.\n\nOn Thu, 3 Dec 2026 at 09:15, Sam Lee <sam.lee@example.test> wrote:\n> Old"));
        Assert.Equal("Will do.", Text("Will do.\n\nOn Thu, 3 Dec 2026 at 09:15, Sam Lee <\nsam.lee@example.test> wrote:\n> Old"));
    }

    [Fact]
    public void A_From_line_without_a_header_block_is_kept()
    {
        Assert.Equal("From: the warehouse in Leeds\nThe parts arrive Monday.", Text("From: the warehouse in Leeds\nThe parts arrive Monday."));
    }

    [Fact]
    public void An_underscore_rule_and_quoted_lines_end_the_new_text()
    {
        Assert.Equal("Short answer: yes.", Text("Short answer: yes.\n________________\nOld"));
        Assert.Equal("Short answer: yes.", Text("Short answer: yes.\n> older text\nmore"));
    }

    [Theory]
    [InlineData("-- ")]
    [InlineData("--")]
    public void A_signature_marker_cuts_the_signature(string marker)
    {
        Assert.Equal("See you at ten.", Text($"See you at ten.\n{marker}\nAlex Kim\nExample Ltd"));
    }

    [Fact]
    public void A_mobile_footer_is_cut()
    {
        Assert.Equal("On my way.", Text("On my way.\nSent from my iPhone"));
    }

    [Fact]
    public void A_sign_off_at_the_end_is_cut_with_the_name_and_contact_lines()
    {
        var body = "Please send the numbers today.\n\nKind regards,\nSam Rivers\nExample Ltd | +44 0000 000000";
        Assert.Equal("Please send the numbers today.", Text(body));
    }

    [Fact]
    public void A_sign_off_followed_by_more_message_is_kept()
    {
        var body = "Thanks,\nI looked at the plan and the second part still needs work. Can you add the costs?\nAlso the dates are wrong.\nPlease check them before Friday.\nAnd send me the draft.\nThen we can meet.";
        Assert.StartsWith("Thanks,\nI looked", Text(body));
    }

    [Fact]
    public void A_mail_that_is_only_a_sign_off_is_kept()
    {
        Assert.Equal("Thanks,", Text("Thanks,"));
    }

    [Fact]
    public void Blank_lines_collapse_and_leading_and_trailing_ones_go()
    {
        Assert.Equal("One\n\nTwo\n\nThree", Text("\n\n\nOne\n\n\n\nTwo\n \n\t\nThree\n\n\n"));
    }

    [Fact]
    public void At_most_six_lines_are_shown_in_the_card_and_the_cut_is_marked()
    {
        var body = string.Join("\n", Enumerable.Range(1, 10).Select(i => $"Line {i}"));
        Assert.Equal(["Line 1", "Line 2", "Line 3", "Line 4", "Line 5", "Line 6…"], Card(body));
        Assert.Equal(Enumerable.Range(1, 10).Select(i => $"Line {i}"), MailPreviewText.Clean(body)); // all of it beside the card
    }

    [Fact]
    public void The_wide_panel_shows_at_most_fifteen_lines_and_about_twelve_hundred_characters()
    {
        var lines = MailPreviewText.Clean(string.Join("\n", Enumerable.Range(1, 20).Select(i => $"Line {i}")));
        Assert.Equal(MailPreviewText.WideMaxLines, lines.Count);
        Assert.Equal("Line 15…", lines[^1]);

        var budget = MailPreviewText.Clean(string.Join("\n", Enumerable.Repeat(new string('a', 150), 12)));
        Assert.InRange(budget.Sum(l => l.Length), MailPreviewText.WideMaxChars - 30, MailPreviewText.WideMaxChars + 1);
        Assert.EndsWith("…", budget[^1]);
    }

    [Fact]
    public void The_card_cut_of_a_short_mail_is_the_mail_itself()
    {
        var lines = MailPreviewText.Clean("Hi Alex,\n\nCan you approve the invoice by Friday?");
        Assert.Equal(lines, MailPreviewText.Narrow(lines));
    }

    [Theory]
    [InlineData("Thanks Avery Quinn <mailto:avery.quinn@example.com> for the notes.", "Thanks Avery Quinn for the notes.")]
    [InlineData("Thanks Avery Quinn<mailto:avery.quinn@example.com> for the notes.", "Thanks Avery Quinn for the notes.")]
    [InlineData("Copying Sam Rivers [mailto:sam.rivers@example.com] here.", "Copying Sam Rivers here.")]
    [InlineData("<mailto:sam.rivers@example.com> can you look?", "sam.rivers@example.com can you look?")]
    [InlineData("Write to: <MAILTO:desk@example.com>", "Write to: desk@example.com")]
    [InlineData("sam.rivers@example.com<mailto:sam.rivers@example.com>", "sam.rivers@example.com")]
    [InlineData("See the agenda<https://example.com/agenda?id=7> before Friday.", "See the agenda before Friday.")]
    [InlineData("See the agenda<http://example.com/a> (draft).", "See the agenda (draft).")]
    [InlineData("Form is here <https://forms.example.com/x>", "Form is here https://forms.example.com/x")]
    [InlineData("Link: <https://example.com/a>", "Link: https://example.com/a")]
    [InlineData("Keep <b>this</b> and a <note>.", "Keep <b>this</b> and a <note>.")]
    public void Outlooks_link_targets_keep_only_their_text(string body, string shown) => Assert.Equal(shown, Text(body));

    [Fact]
    public void A_reply_header_with_a_mailto_target_still_ends_the_new_text()
    {
        Assert.Equal("Yes, Friday works.", Text("Yes, Friday works.\n\nFrom: Sam Rivers [mailto:sam.rivers@example.com]\nSent: Monday\nOld text"));
    }

    [Fact]
    public void Six_lines_exactly_are_not_marked_as_cut()
    {
        Assert.Equal(["A", "B", "C", "D", "E", "F"], Card("A\nB\nC\nD\nE\nF"));
    }

    [Fact]
    public void A_long_line_is_cut_near_four_hundred_characters_at_a_word()
    {
        var lines = Card(string.Join(" ", Enumerable.Repeat("budget", 200)));
        var only = Assert.Single(lines);
        Assert.True(only.Length is > 360 and <= MailPreviewText.MaxChars + 1, only.Length.ToString());
        Assert.EndsWith("budget…", only);
    }

    [Fact]
    public void An_emoji_at_the_cut_is_never_split()
    {
        // The pair 😀 (high + low surrogate) straddles the 400-character limit, at every offset around it.
        for (var pad = MailPreviewText.MaxChars - 3; pad <= MailPreviewText.MaxChars + 1; pad++)
        {
            var lines = Card(new string('x', pad) + "😀😀 tail");
            var only = Assert.Single(lines);
            Assert.EndsWith("…", only);
            for (var i = 0; i < only.Length; i++)
            {
                if (char.IsHighSurrogate(only[i])) Assert.True(i + 1 < only.Length && char.IsLowSurrogate(only[i + 1]), $"pad {pad}: lone high surrogate");
                if (char.IsLowSurrogate(only[i])) Assert.True(i > 0 && char.IsHighSurrogate(only[i - 1]), $"pad {pad}: lone low surrogate");
            }
        }
    }

    [Fact]
    public void Lines_keep_to_the_character_budget_across_lines()
    {
        var body = string.Join("\n", Enumerable.Repeat(new string('a', 150), 6));
        var lines = Card(body);
        Assert.True(lines.Sum(l => l.Length) <= MailPreviewText.MaxChars + 1);
        Assert.EndsWith("…", lines[^1]);
    }

    [Fact]
    public void Inline_image_markers_are_dropped()
    {
        Assert.Equal("Logo below.", Text("Logo below.[cid:image001.png@01D00000.00000000]"));
    }

    [Fact]
    public void A_German_header_block_cuts_the_quoted_history()
    {
        var body = "Ja, gerne.\n\nVon: Sam Rivers <sam.rivers@example.test>\nGesendet: Mittwoch, 3. Dezember 2026 09:15\nAn: Alex Kim\nBetreff: Rechnung\n\nBitte freigeben.";
        Assert.Equal("Ja, gerne.", Text(body));
    }

    [Theory]
    [InlineData("Am 03.12.2026 um 09:15 schrieb Sam Lee <sam.lee@example.test>:")]
    [InlineData("Am Mittwoch schrieb Sam Lee:")]
    public void A_German_Am_schrieb_line_cuts_the_rest(string attribution)
    {
        Assert.Equal("Passt so.", Text($"Passt so.\n\n{attribution}\n> Alter Text"));
    }

    [Fact]
    public void A_German_closing_with_a_name_is_cut()
    {
        Assert.Equal("Bitte um Rückmeldung bis morgen.", Text("Bitte um Rückmeldung bis morgen.\n\nMit freundlichen Grüßen\nSam Rivers"));
    }

    [Fact]
    public void A_mail_that_is_only_quoted_history_or_a_reply_header_gives_no_lines()
    {
        Assert.Empty(MailPreviewText.Clean("> older text\n> even older"));
        Assert.Empty(MailPreviewText.Clean("-----Original Message-----\nFrom: Sam\nSent: Monday\nOld text"));
        Assert.Empty(MailPreviewText.Clean("\n\nOn Thu, 3 Dec 2026 at 09:15, Sam Lee <sam.lee@example.test> wrote:\n> Old"));
    }

    [Fact]
    public void A_bare_Best_or_Thanks_is_a_sign_off_only_before_a_lone_name()
    {
        Assert.Equal("Sounds good.", Text("Sounds good.\n\nThanks\nSam"));
        Assert.Equal("Sounds good.", Text("Sounds good.\n\nBest,\nSam"));
        // Followed by contact lines it is more likely part of the text: kept whole.
        Assert.Equal("Sounds good.\n\nThanks\nSam\nExample Ltd\n+44 0000 000000", Text("Sounds good.\n\nThanks\nSam\nExample Ltd\n+44 0000 000000"));
        Assert.Equal("Best\nI will send the file tomorrow.", Text("Best\nI will send the file tomorrow."));
    }
}

using TaskApp.Core;

namespace TaskApp.Ui.Tests;

public class CaptureMessageFactoryTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 10, 9, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Blank_text_makes_no_message() =>
        Assert.Null(CaptureMessageFactory.Create("  \r\n ", CaptureOrigin.Typed, Now));

    [Fact]
    public void Typed_capture_is_manual_and_from_me()
    {
        var message = CaptureMessageFactory.Create("  Send the Q3 deck to Sam\nbefore Friday ", CaptureOrigin.Typed, Now)!;

        Assert.Equal(SourceKind.ManualCapture, message.Kind);
        Assert.Equal("Me", message.From);
        Assert.Equal("Send the Q3 deck to Sam", message.Subject);
        Assert.Equal("Send the Q3 deck to Sam\nbefore Friday", message.Body);
        Assert.Equal(Now, message.ReceivedAt);
        Assert.StartsWith("capture-typed-", message.SourceId);
    }

    [Fact]
    public void Clipboard_capture_keeps_origin_and_does_not_invent_a_sender()
    {
        var message = CaptureMessageFactory.Create("can you check the invoice?", CaptureOrigin.Teams, Now)!;

        Assert.Equal(SourceKind.ManualCapture, message.Kind);
        Assert.Equal(string.Empty, message.From);
        Assert.Null(message.FromAddress);
        Assert.StartsWith("capture-teams-", message.SourceId);
    }

    [Fact]
    public void Long_first_line_is_shortened_for_the_subject()
    {
        var message = CaptureMessageFactory.Create(new string('x', 200), CaptureOrigin.Typed, Now)!;
        Assert.Equal(80, message.Subject.Length);
        Assert.Equal(200, message.Body.Length);
    }
}


public class CaptureDraftTests
{
    private const string Pasted = "Robin Vale: can you send the budget numbers by Friday?";
    private static readonly string Gap = Environment.NewLine + Environment.NewLine;

    [Fact]
    public void An_empty_box_takes_the_clipboard_text_trimmed() =>
        Assert.Equal(Pasted, CaptureDraft.WithClipboard(" \n", "  " + Pasted + "\r\n"));

    [Fact]
    public void A_draft_is_kept_and_the_clipboard_text_goes_after_it() =>
        Assert.Equal("Half a thought" + Gap + Pasted, CaptureDraft.WithClipboard("Half a thought \n", Pasted));

    [Fact]
    public void An_empty_clipboard_leaves_the_draft_alone() =>
        Assert.Equal("Half a thought \n", CaptureDraft.WithClipboard("Half a thought \n", "  "));

    [Fact]
    public void The_same_clipboard_text_is_not_added_twice()
    {
        var once = CaptureDraft.WithClipboard("", Pasted);
        Assert.Equal(Pasted, CaptureDraft.WithClipboard(once, Pasted + "\n"));

        var afterDraft = CaptureDraft.WithClipboard("Half a thought", Pasted);
        Assert.Equal(afterDraft, CaptureDraft.WithClipboard(afterDraft, Pasted));
    }

    [Fact]
    public void Text_the_draft_merely_ends_with_is_still_added() =>
        Assert.Equal("Follow up on invoice 42" + Gap + "42", CaptureDraft.WithClipboard("Follow up on invoice 42", "42"));

    [Fact]
    public void New_clipboard_text_is_still_added_after_an_earlier_paste() =>
        Assert.Equal(Pasted + Gap + "Also book the room",
            CaptureDraft.WithClipboard(CaptureDraft.WithClipboard("", Pasted), "Also book the room"));
}

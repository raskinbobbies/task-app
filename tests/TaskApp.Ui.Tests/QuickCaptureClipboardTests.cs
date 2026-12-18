using TaskApp.Core;
using TaskApp.Extraction;
using TaskApp.Ui.Capture;

namespace TaskApp.Ui.Tests;

public class QuickCaptureClipboardTests : IDisposable
{
    private readonly Harness _h = new();
    public void Dispose() => _h.Dispose();

    private sealed class FakeClipboardExtractor : IClipboardTaskExtractor
    {
        public TaskCompletionSource<ClipboardTaskDistillation?>? Pending { get; set; }
        public ClipboardTaskDistillation? Result { get; set; }
        public int Calls { get; private set; }
        public bool Cancelled { get; private set; }

        public async Task<ClipboardTaskDistillation?> DistillAsync(
            string clipboardText,
            DateTimeOffset now,
            CancellationToken cancellationToken = default)
        {
            Calls++;
            if (Pending is not null)
            {
                try
                {
                    return await Pending.Task.WaitAsync(cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    Cancelled = true;
                    return null;
                }
            }
            return Result;
        }
    }

    [Fact]
    public async Task Distill_replaces_text_with_clean_title_and_attaches_full_clipboard_text()
    {
        const string pasted = "Maya Lin\t10:42 AM\nHi Alex,\nCan you send the Q4 budget forecast before Friday 5pm?";
        var due = new DateTimeOffset(2026, 12, 18, 17, 0, 0, TimeSpan.Zero);
        var extractor = new FakeClipboardExtractor
        {
            Pending = new TaskCompletionSource<ClipboardTaskDistillation?>(),
        };
        var vm = new QuickCaptureViewModel(voice: null, _h.Clock, extractor);
        vm.SetClipboardText(pasted);

        var distillTask = vm.DistillClipboardAsync(pasted);

        Assert.True(vm.IsDistilling);
        Assert.True(vm.ShowDistillBar);
        Assert.Equal("Summarizing pasted text…", vm.DistillHint);
        Assert.Equal(pasted, vm.Text);

        extractor.Pending.SetResult(new ClipboardTaskDistillation("Send Q4 budget forecast", "Maya Lin", due, "before Friday 5pm"));
        await distillTask;

        Assert.False(vm.IsDistilling);
        Assert.True(vm.HasAttachedNotes);
        Assert.True(vm.ShowDistillBar);
        Assert.Equal("Full pasted text attached as note", vm.DistillHint);
        Assert.Equal("Send Q4 budget forecast", vm.Text);
        Assert.Equal(pasted, vm.AttachedNotes);
        Assert.Equal("Maya Lin", vm.ExtractedRequester);
        Assert.Equal(due, vm.ExtractedDueAt);
    }

    [Fact]
    public async Task User_typing_before_completion_cancels_distillation_and_prevents_overwrite()
    {
        const string pasted = "Maya Lin\t10:42 AM\nCan you review the Q4 forecast?\nThanks!";
        var extractor = new FakeClipboardExtractor
        {
            Pending = new TaskCompletionSource<ClipboardTaskDistillation?>(),
        };
        var vm = new QuickCaptureViewModel(voice: null, _h.Clock, extractor);
        vm.SetClipboardText(pasted);

        var distillTask = vm.DistillClipboardAsync(pasted);
        Assert.True(vm.IsDistilling);

        // User starts editing manually before Qwen finishes.
        vm.Text = "My own custom title";

        Assert.False(vm.IsDistilling);
        extractor.Pending.SetResult(new ClipboardTaskDistillation("Qwen title that must not win", "Maya Lin", null, null));
        await distillTask;

        Assert.True(extractor.Cancelled);
        Assert.Equal("My own custom title", vm.Text);
        Assert.False(vm.HasAttachedNotes);
        Assert.Null(vm.AttachedNotes);
        Assert.Null(vm.ExtractedRequester);
    }

    [Fact]
    public async Task Use_raw_text_reverts_clean_title_and_clears_distilled_metadata()
    {
        const string pasted = "Maya Lin\t10:42 AM\nCan you send the Q4 forecast by Friday?";
        var due = new DateTimeOffset(2026, 12, 18, 23, 59, 59, TimeSpan.Zero);
        var extractor = new FakeClipboardExtractor
        {
            Result = new ClipboardTaskDistillation("Send Q4 forecast", "Maya Lin", due, "by Friday"),
        };
        var vm = new QuickCaptureViewModel(voice: null, _h.Clock, extractor);
        vm.SetClipboardText(pasted);

        await vm.DistillClipboardAsync(pasted);
        Assert.Equal("Send Q4 forecast", vm.Text);
        Assert.True(vm.HasAttachedNotes);

        vm.UseRawText();

        Assert.Equal(pasted, vm.Text);
        Assert.False(vm.HasAttachedNotes);
        Assert.False(vm.ShowDistillBar);
        Assert.Null(vm.AttachedNotes);
        Assert.Null(vm.ExtractedRequester);
        Assert.Null(vm.ExtractedDueAt);
    }

    [Fact]
    public async Task Short_one_line_paste_skips_distillation()
    {
        var extractor = new FakeClipboardExtractor
        {
            Result = new ClipboardTaskDistillation("Should not be called", "Maya Lin", null, null),
        };
        var vm = new QuickCaptureViewModel(voice: null, _h.Clock, extractor);
        vm.SetClipboardText("Call Sam back");

        await vm.DistillClipboardAsync("Call Sam back");

        Assert.Equal(0, extractor.Calls);
        Assert.False(vm.IsDistilling);
        Assert.False(vm.HasAttachedNotes);
        Assert.Equal("Call Sam back", vm.Text);
    }

    [Theory]
    [InlineData(CaptureOrigin.Teams, SourceKind.TeamsDigest)]
    [InlineData(CaptureOrigin.Email, SourceKind.Email)]
    [InlineData(CaptureOrigin.Other, SourceKind.ManualCapture)]
    public async Task Saving_distilled_clipboard_capture_persists_origin_requester_due_and_clamped_notes(
        CaptureOrigin origin,
        SourceKind expectedKind)
    {
        var longPasted = "Maya Lin\t10:42 AM\n" + new string('z', CaptureText.NotesLength + 200);
        var due = new DateTimeOffset(2026, 12, 18, 23, 59, 59, TimeSpan.Zero);
        var extractor = new FakeClipboardExtractor
        {
            Result = new ClipboardTaskDistillation("Send Q4 budget forecast", "Maya Lin", due, "by Friday"),
        };
        var vm = new QuickCaptureViewModel(voice: null, _h.Clock, extractor);
        vm.SetClipboardText(longPasted);
        await vm.DistillClipboardAsync(longPasted);

        var message = CaptureMessageFactory.Create(vm.Text, origin, Harness.Wed10am)!;
        var metadata = vm.BuildCaptureMetadata(origin);
        await new TaskCaptureSink(_h.Core).SaveAsync(message, origin, metadata, CancellationToken.None);

        var task = Assert.Single(_h.Service.TriageQueue());
        Assert.Equal("Send Q4 budget forecast", task.Summary);
        Assert.Equal("Maya Lin", task.Requester);
        Assert.Equal(due, task.DueAt);
        Assert.Equal(expectedKind, task.SourceKind);
        Assert.NotNull(task.Notes);
        Assert.Equal(CaptureText.NotesLength, task.Notes.Length);
        Assert.EndsWith(CaptureText.CutMarker, task.Notes);
    }
}

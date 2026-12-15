using System.Windows.Threading;
using TaskApp.App.Shell;

namespace TaskApp.App.Tests;

/// <summary>A second dispatcher error while a start-up notice is up must not let the first one be handled
/// (<see cref="NoticeErrors"/>). Each test has its own STA thread and dispatcher, wired as
/// <c>App.OnDispatcherException</c> is, with a nested message loop standing in for the notice.</summary>
public class NoticeErrorsTests
{
    private sealed class FakeNotice(bool rendered, DispatcherFrame frame) : INotice
    {
        public bool Rendered => rendered;
        public void Close() => frame.Continue = false;
    }

    [Theory]
    [InlineData(true)] // drawn: the second error is swallowed because the start failure is being reported
    [InlineData(false)] // not drawn yet: the second error closes the notice
    public void The_first_error_stays_fatal_after_a_second_one(bool drawn)
    {
        var swallowed = new List<string>();
        var escaped = Escaping(drawn, swallowed, nested: true);
        Assert.Equal(["second"], swallowed);
        Assert.Equal("first", escaped?.Message);
    }

    [Fact]
    public void One_error_stays_unhandled()
    {
        var swallowed = new List<string>();
        var escaped = Escaping(drawn: true, swallowed, nested: false);
        Assert.Empty(swallowed);
        Assert.Equal("first", escaped?.Message);
    }

    /// <summary>The exception that leaves the message loop, which in the app ends the process; null if it was handled.</summary>
    private static Exception? Escaping(bool drawn, List<string> swallowed, bool nested)
    {
        Exception? escaped = null;
        var thread = new Thread(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            var outer = new DispatcherFrame();
            INotice? notice = null;
            var shown = false;
            dispatcher.UnhandledException += (_, args) =>
            {
                if (NoticeErrors.Swallow(args, ref notice, shown, (_, ex) => swallowed.Add(ex.Message))) return;
                NoticeErrors.KeepFatal(args, _ =>
                {
                    shown = true;
                    var dialog = new DispatcherFrame();
                    notice = new FakeNotice(drawn, dialog);
                    if (nested) dispatcher.BeginInvoke(() => throw new InvalidOperationException("second"));
                    if (drawn || !nested) dispatcher.BeginInvoke(() => dialog.Continue = false, DispatcherPriority.ApplicationIdle);
                    Dispatcher.PushFrame(dialog);
                });
            };
            dispatcher.BeginInvoke(() => throw new InvalidOperationException("first"));
            // Ends the test if the first error was handled.
            dispatcher.BeginInvoke(() => outer.Continue = false, DispatcherPriority.SystemIdle);
            try { Dispatcher.PushFrame(outer); }
            catch (Exception ex) { escaped = ex; }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(30)), "the message loop did not end");
        return escaped;
    }
}

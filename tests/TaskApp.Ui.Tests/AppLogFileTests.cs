namespace TaskApp.Ui.Tests;

/// <summary>
/// Every test that writes through <see cref="AppLogFile"/> or flips its static <see cref="AppLogFile.Off"/> switch is in
/// this one collection, so xunit never runs two of them at once. Without it, <c>UsageLogOffTests</c> (Off = true for a
/// moment) could overlap <c>ExtractorSettingsTests</c> and silently drop some of its 201 lines.
/// </summary>
public static class AppLogFileCollection
{
    public const string Name = "AppLogFile";
}

[Collection(AppLogFileCollection.Name)]
public sealed class AppLogFileTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "task-applog-" + Guid.NewGuid().ToString("N"));
    private readonly string _path;

    public AppLogFileTests() => _path = Path.Combine(_dir, "app.log");

    public void Dispose()
    {
        AppLogFile.Off = false;
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    private static IOException Win32(int code) => new("fake", unchecked((int)0x80070000) | code);

    /// <summary>A <see cref="LineAppender"/> whose write throws what <paramref name="failures"/> gives per attempt
    /// (null = succeeds), with a clock the test moves and a sleep that only records.</summary>
    private sealed class Fake(Func<int, Exception?> failures)
    {
        public int Attempts;
        public readonly List<int> Sleeps = [];
        public long Now = 1_000;
        public LineAppender Appender => new((_, _) =>
        {
            if (failures(Attempts++) is { } e) throw e;
        }, Sleeps.Add, () => Now);
    }

    private void Write(LineAppender appender)
    {
        try { appender.Write(_path, "line"); } catch (IOException) { }
    }

    [Fact]
    public void A_line_written_while_off_is_dropped_which_is_why_the_off_tests_share_one_collection()
    {
        AppLogFile.Off = true;
        AppLogFile.Append(_path, "dropped");
        AppLogFile.Off = false;
        AppLogFile.Append(_path, "kept");

        Assert.EndsWith(" kept", Assert.Single(File.ReadAllLines(_path)));
    }

    [Theory]
    [InlineData(32)] // ERROR_SHARING_VIOLATION
    [InlineData(33)] // ERROR_LOCK_VIOLATION
    public void A_sharing_or_lock_violation_is_retried_until_the_line_goes_in(int code)
    {
        var fake = new Fake(n => n < 2 ? Win32(code) : null);

        fake.Appender.Write(_path, "line");

        Assert.Equal(3, fake.Attempts);
        Assert.Equal([10, 20], fake.Sleeps);
    }

    [Fact]
    public void Other_failures_are_tried_once()
    {
        foreach (Exception e in new Exception[] { Win32(112) /* disk full */, Win32(206) /* path too long */, new DirectoryNotFoundException(), new UnauthorizedAccessException() })
        {
            var fake = new Fake(_ => e);
            Assert.Throws(e.GetType(), () => fake.Appender.Write(_path, "line"));
            Assert.Equal(1, fake.Attempts);
            Assert.Empty(fake.Sleeps);
        }
    }

    [Fact]
    public void A_file_locked_for_good_costs_one_pause_not_one_per_line()
    {
        var fake = new Fake(_ => Win32(32));
        var appender = fake.Appender;

        Write(appender);
        Assert.Equal(5, fake.Attempts); // 1 + 4 retries
        Assert.Equal([10, 20, 40, 80], fake.Sleeps);

        for (var i = 0; i < 200; i++) Write(appender); // the breaker is open: one try, no sleep
        Assert.Equal(205, fake.Attempts);
        Assert.Equal(4, fake.Sleeps.Count);

        fake.Now += LineAppender.BreakerMs; // after the breaker, retrying starts again
        Write(appender);
        Assert.Equal(210, fake.Attempts);
        Assert.Equal(8, fake.Sleeps.Count);
    }

    [Fact]
    public void A_good_write_closes_the_breaker()
    {
        var locked = true;
        var fake = new Fake(_ => locked ? Win32(32) : null);
        var appender = fake.Appender;
        Write(appender); // trips the breaker
        locked = false;
        appender.Write(_path, "line"); // one try, goes in, closes the breaker
        locked = true;
        var before = fake.Sleeps.Count;

        Write(appender);

        Assert.Equal(before + 4, fake.Sleeps.Count);
    }

    [Fact]
    public void The_real_log_never_throws_when_its_folder_is_a_file()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Path.Combine(_dir, "logs"), "x"); // "logs" is a file, so the folder can't be made

        AppLogFile.Append(Path.Combine(_dir, "logs", "app.log"), "lost");
    }

    [Fact]
    public void A_reader_holding_the_real_file_is_waited_out()
    {
        if (!OperatingSystem.IsWindows()) return; // only Windows reports a share-mode conflict as error 32 on a held file

        AppLogFile.Append(_path, "first");
        // Opened for reading without write sharing: a writer gets a sharing violation until this closes.
        var reader = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.Read);
        var slept = 0;
        var appender = new LineAppender(File.AppendAllText, _ => { slept++; reader.Dispose(); }, () => 0);

        appender.Write(_path, "second" + Environment.NewLine);

        Assert.Equal(1, slept); // the writer failed once, then the file was let go
        Assert.EndsWith("second" + Environment.NewLine, File.ReadAllText(_path));
        Assert.Equal(2, File.ReadAllLines(_path).Length);
    }

    [Fact]
    public void Many_threads_writing_at_once_lose_no_line()
    {
        const int threads = 32, each = 100;
        var model = new AppLogFile(_path); // the model's logger and the app's Append share one lock

        Parallel.For(0, threads, new ParallelOptions { MaxDegreeOfParallelism = threads }, t =>
        {
            for (var i = 0; i < each; i++)
            {
                if (t % 2 == 0) AppLogFile.Append(_path, $"app {t}-{i}");
                else model.Log(Microsoft.Extensions.Logging.LogLevel.Information, default, $"model {t}-{i}", null, (m, _) => m);
            }
        });

        var lines = File.ReadAllLines(_path);
        Assert.Equal(threads * each, lines.Length);
        Assert.Equal(threads * each, lines.Select(l => l[(l.IndexOf(' ') + 1)..]).Distinct().Count()); // none torn or doubled
    }
}

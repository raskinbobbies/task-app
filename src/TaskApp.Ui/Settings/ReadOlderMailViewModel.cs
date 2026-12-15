using System.Globalization;
using System.Windows.Input;
using TaskApp.Ui.Sync;

namespace TaskApp.Ui.Settings;

/// <summary>
/// Settings "Read older mail": a days choice (1, 2, 3, 7 or 14) and a "Read now" button that queues the unseen mail of
/// the last N days through the pipeline. Not a saved setting: it is a one-off action, and the days start at 7 each time
/// the window opens. The read itself belongs to the app (<see cref="OlderMailReader"/>), so it goes on when Settings
/// closes and a reopened window shows it running; this view model only shows and starts it.
/// </summary>
public sealed class ReadOlderMailViewModel : Observable, IDisposable
{
    public const int MinDays = OlderMailReader.MinDays, MaxDays = OlderMailReader.MaxDays, DefaultDays = 7;

    /// <summary>The days offered in the drop-down: "1 day", "2 days", "3 days", "7 days", "14 days".</summary>
    public static IReadOnlyList<DayChoice> DayChoices { get; } =
        [.. new[] { 1, 2, 3, 7, 14 }.Select(d => new DayChoice(d, d == 1 ? "1 day" : $"{d} days"))];

    public sealed record DayChoice(int Days, string Text);

    public const string PausedText = OlderMailReader.PausedText;
    public const string SyncOffText = "Task can't reach Outlook mail. See the status line on Now.";
    public const string ModelMissingText = "The AI model isn't installed yet, so mail is queued and read once it is.";

    private readonly OlderMailReader _reader;
    private readonly bool _owns;
    private readonly AsyncCommand _readNow;
    private bool _paused, _modelMissing;
    private int _days = DefaultDays;

    /// <param name="read">Null when mail sync is off: the button stays disabled and the line says why. Used for a reader of
    /// this window's own (tests); the app passes its shared reader to the other constructor.</param>
    /// <param name="post">Runs an action on the UI thread (progress arrives on a background thread).</param>
    public ReadOlderMailViewModel(OlderMailReader.ReadBack? read, Action<Action>? post = null)
        : this(new OlderMailReader(read, post)) => _owns = true;

    /// <summary>Shows the app's reader: closing this window leaves a running read alone.</summary>
    public ReadOlderMailViewModel(OlderMailReader reader)
    {
        _reader = reader;
        if (reader.IsRunning) _days = reader.Days; // opened mid-read: show the days it was started with
        _readNow = new AsyncCommand(() => _reader.StartAsync(_days), CanRead);
        StopCommand = new AsyncCommand(() => { _reader.Stop(); return Task.CompletedTask; }, () => _reader.IsRunning);
        _reader.Changed += OnReaderChanged;
    }

    private bool CanRead() => _reader.CanRead && !_reader.IsRunning && !_paused;

    public ICommand ReadNow => _readNow;

    /// <summary>Stops the running read (what it queued stays queued).</summary>
    public ICommand Stop => StopCommand;
    private AsyncCommand StopCommand { get; }

    /// <summary>Reading mail is paused (the tray, the Now window): the button is off and says why.</summary>
    public bool Paused
    {
        get => _paused;
        set
        {
            if (_paused == value) return;
            _paused = value;
            _readNow.RaiseCanExecuteChanged();
            Raise(nameof(ReadNowHelp));
            Announce = false;
            Raise(nameof(Status));
        }
    }

    /// <summary>Why "Read now" is off, as its help text; null when it isn't because of a pause.</summary>
    public string? ReadNowHelp => _paused && _reader.CanRead ? PausedText : null;

    /// <summary>The AI model isn't installed: the read still queues mail, and a quiet note says it waits for the model.</summary>
    public bool ModelMissing
    {
        get => _modelMissing;
        set
        {
            if (Set(ref _modelMissing, value)) Raise(nameof(ModelNote));
        }
    }

    /// <summary>A quiet line under the button while the model is missing; null otherwise.</summary>
    public string? ModelNote => _modelMissing && _reader.CanRead ? ModelMissingText : null;

    /// <summary>The days as text. A number applies (kept between 1 and 14); anything else goes back to the last good value.</summary>
    public string DaysText
    {
        get => _days.ToString(CultureInfo.InvariantCulture);
        set
        {
            if (int.TryParse(value?.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var n))
                _days = Math.Clamp(n, MinDays, MaxDays);
            Raise();
            Raise(nameof(Days));
        }
    }

    public int Days
    {
        get => _days;
        set => DaysText = value.ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>A read-back is running (maybe started before this window opened): the button is disabled and the line counts what was found.</summary>
    public bool IsRunning => _reader.IsRunning;

    /// <summary>The days drop-down is off while a read runs (the days are fixed when it starts).</summary>
    public bool CanEditDays => !_reader.IsRunning;

    /// <summary>
    /// Whether the view should announce the line that is being set (the start and the end, not each page's count).
    /// Set before <see cref="Status"/> changes, which the view reacts to straight away.
    /// </summary>
    public bool Announce { get; private set; }

    /// <summary>One quiet line: progress while running, then the result. Empty before the first read.</summary>
    public string Status =>
        !_reader.CanRead ? SyncOffText
        : _reader.IsRunning ? $"{_reader.RunningText} Closing Settings doesn't stop it."
        : _paused ? PausedText // a pause outranks an old result: it is what stops the next read
        : _reader.Result;

    private void OnReaderChanged()
    {
        Announce = _reader.Announce;
        _readNow.RaiseCanExecuteChanged();
        StopCommand.RaiseCanExecuteChanged();
        Raise(nameof(IsRunning));
        Raise(nameof(CanEditDays));
        if (_reader.IsRunning) Days = _reader.Days; // a read started before this window opened: show its days
        Raise(nameof(Status));
    }

    /// <summary>Closing the window leaves the read alone, unless this view model made the reader itself (tests).</summary>
    public void Dispose()
    {
        _reader.Changed -= OnReaderChanged;
        if (_owns) _reader.Dispose();
    }
}

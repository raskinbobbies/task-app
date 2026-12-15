using System.Collections.ObjectModel;

namespace TaskApp.Ui.Settings;

/// <summary>One entry in a <see cref="ChipList"/>: the text, why it can't be used (or null), and a note that
/// doesn't stop it being used.</summary>
public sealed class Chip
{
    internal Chip(string text, string? problem, string? note, Action<Chip> remove, Action<Chip> edit)
    {
        Text = text;
        Problem = problem;
        Note = note;
        RemoveCommand = new AsyncCommand(() => { remove(this); return Task.CompletedTask; });
        EditCommand = new AsyncCommand(() => { edit(this); return Task.CompletedTask; });
    }

    public string Text { get; }

    /// <summary>"Not a mail address: x". A chip with a problem is shown but never saved.</summary>
    public string? Problem { get; }

    /// <summary>"Too short to spot in mail; …": the chip is saved and used, only not by the CC rule.</summary>
    public string? Note { get; }

    public bool IsValid => Problem is null;

    /// <summary>What a screen reader says for the chip.</summary>
    public string Name => Problem ?? (Note is null ? Text : $"{Text}. {Note}");

    /// <summary>The chip's x button.</summary>
    public AsyncCommand RemoveCommand { get; }

    /// <summary>Clicking the chip's text: back into the box, to change it.</summary>
    public AsyncCommand EditCommand { get; }
}

/// <summary>
/// A list typed into one box: a comma, semicolon, Enter or leaving the box turns the typed text into a chip. Each chip
/// is checked on its own, so one bad entry doesn't stop the others being saved (<see cref="Values"/> holds the good
/// ones). Backspace in the empty box takes the last chip back, and Edit moves a chip's text back into the box.
/// </summary>
public sealed class ChipList : Observable
{
    private readonly Func<string, string?> _check;
    private readonly Func<string, string?> _note;
    private readonly Func<string, string> _clean;
    private string _draft = "";
    private string? _fixFirst, _announcement;
    private Chip? _taken; // the chip Edit moved into the box: Esc puts it back
    private int _takenAt;

    /// <param name="check">Why the text can't be used, or null.</param>
    /// <param name="note">A remark for a chip that is used all the same, or null.</param>
    /// <param name="clean">Tidies text before it becomes a chip ("Alex Rivera &lt;a@b&gt;" to "a@b").</param>
    public ChipList(Func<string, string?>? check = null, Func<string, string?>? note = null, Func<string, string>? clean = null)
    {
        _clean = clean ?? (t => t);
        _check = check ?? (_ => null);
        _note = note ?? (_ => null);
        BackspaceCommand = new AsyncCommand(() => { RemoveLast(); return Task.CompletedTask; });
    }

    public ObservableCollection<Chip> Chips { get; } = [];

    /// <summary>Raised when the window changed the chips; the listener saves <see cref="Values"/> if they differ from what it holds.</summary>
    public event Action? ValuesChanged;

    /// <summary>The entries that can be used, in the order shown.</summary>
    public IReadOnlyList<string> Values => [.. Chips.Where(c => c.IsValid).Select(c => c.Text)];

    public bool HasProblem => Chips.Any(c => !c.IsValid) || _fixFirst is not null;

    /// <summary>The line under the box: why each bad chip is left out, or "Fix or clear this address first."</summary>
    public string? Problem => _fixFirst ?? (Chips.Any(c => !c.IsValid)
        ? string.Join("\n", Chips.Where(c => !c.IsValid).Select(c => c.Problem))
        : null);

    /// <summary>One muted line per chip that has a note ("AR: Too short to spot in mail; …"), or null.</summary>
    public string? Notes => Chips.Any(c => c.Note is not null)
        ? string.Join("\n", Chips.Where(c => c.Note is not null).Select(c => $"{c.Text}: {c.Note}"))
        : null;

    public AsyncCommand BackspaceCommand { get; }

    /// <summary>What a screen reader hears when typing turns text into a chip, or a chip goes: "Added x".</summary>
    public string? Announcement { get => _announcement; private set => Set(ref _announcement, value); }

    /// <summary>The text being typed. A separator in it turns what came before into chips; text after the last
    /// separator stays here until Enter or leaving the box.</summary>
    public string Draft
    {
        get => _draft;
        set
        {
            value ??= "";
            if (value == _draft) return;
            ClearFixFirst();
            var cut = LastSeparator(value);
            if (cut < 0)
            {
                _draft = value;
                Raise();
                return;
            }
            var before = value[..cut];
            _taken = null; // a separator accepts what was typed, so Esc can't bring the old chip back next to it
            _draft = value[(cut + 1)..].TrimStart();
            AddMany(Split(before));
            Raise();
        }
    }

    /// <summary>Turns the typed text into a chip (Enter, or leaving the box). Returns whether there was any.</summary>
    public bool CommitDraft()
    {
        _taken = null; // leaving the box accepts the change, even to nothing
        var text = _draft.Trim();
        if (text.Length == 0) return false;
        _draft = "";
        Raise(nameof(Draft));
        AddMany([text]);
        return true;
    }

    /// <summary>Esc in a box with typed text: forget the text, and put back the chip it was taken from, if any (Backspace
    /// or a click on a chip moved it here). False when there was nothing to undo.</summary>
    public bool RestoreDraft()
    {
        if (_draft.Length == 0 && _taken is null) return false;
        var taken = _taken;
        _taken = null;
        Draft = "";
        if (taken is not null && !Chips.Any(c => string.Equals(c.Text, taken.Text, StringComparison.OrdinalIgnoreCase)))
        {
            Chips.Insert(Math.Min(_takenAt, Chips.Count), taken);
            Say($"Put back {taken.Text}");
            Changed();
        }
        return true;
    }

    /// <summary>Backspace in the empty box takes the last chip back into it, to change it.</summary>
    public bool RemoveLast()
    {
        if (_draft.Length > 0 || Chips.Count == 0) return false;
        Edit(Chips[^1]);
        return true;
    }

    public void Remove(Chip chip)
    {
        if (!Chips.Remove(chip)) return;
        ClearFixFirst();
        Say($"Removed {chip.Text}");
        Changed();
    }

    /// <summary>Takes the chip out and puts its text in the box, so it can be changed.</summary>
    public void Edit(Chip chip)
    {
        var at = Chips.IndexOf(chip);
        if (at < 0) return;
        Chips.RemoveAt(at);
        // What was being typed is kept as a chip of its own (it is not lost by editing another).
        var typed = _draft.Trim();
        _draft = chip.Text;
        (_taken, _takenAt) = (chip, at);
        Raise(nameof(Draft));
        if (typed.Length > 0) AddMany([typed]);
        else Changed();
    }

    /// <summary>
    /// Window closing with a chip that can't be used: that chip goes back into the box and the line says to fix or
    /// clear it. Returns false when every chip is fine. Only the first call per problem: the next close goes ahead.
    /// </summary>
    public bool HoldCloseForProblem(string message)
    {
        if (_fixFirst is not null) return false;
        var bad = Chips.FirstOrDefault(c => !c.IsValid);
        if (bad is null) return false;
        Chips.Remove(bad);
        _taken = null; // Esc clears this one: "fix or clear"
        _draft = bad.Text;
        _fixFirst = message;
        Changed(); // a bad entry that came from the file leaves the saved list now: Esc clearing the box needs no save
        return true;
    }

    /// <summary>Takes the saved list from settings: the chips that can be used are replaced, the ones that can't stay
    /// until fixed or removed.</summary>
    public void SetValues(IEnumerable<string> values)
    {
        var wanted = values.ToList();
        if (Values.SequenceEqual(wanted, StringComparer.OrdinalIgnoreCase)) return;
        _taken = null;
        var bad = Chips.Where(c => !c.IsValid).ToList();
        Chips.Clear();
        // A hand-edited file can hold the same entry twice, or one the window also shows as a bad chip: show it once.
        foreach (var text in wanted)
            if (!Has(text)) Chips.Add(Make(text));
        foreach (var chip in bad)
            if (!Has(chip.Text)) Chips.Add(chip);
        RaiseAll();
    }

    /// <summary>Adds a usable entry from outside (Use my Outlook address). False when it was there already.</summary>
    public bool Add(string text) => AddMany([text.Trim()]);

    private bool AddMany(IEnumerable<string> texts)
    {
        var added = new List<string>();
        foreach (var raw in texts)
        {
            var text = _clean(raw).Trim();
            if (text.Length == 0 || Has(text)) continue;
            Chips.Add(Make(text));
            added.Add(text);
        }
        if (added.Count == 0) return false;
        Say($"Added {string.Join(", ", added)}");
        Changed();
        return true;
    }

    /// <summary>Cleared first, so the same words twice in a row are still a change a screen reader speaks.</summary>
    private void Say(string text)
    {
        Announcement = null;
        Announcement = text;
    }

    private bool Has(string text) => Chips.Any(c => string.Equals(c.Text, text, StringComparison.OrdinalIgnoreCase));

    private Chip Make(string text) => new(text, _check(text) is { } why ? why : null, _note(text), Remove, Edit);

    /// <summary>Always asks the owner of the list to compare <see cref="Values"/> with what it saved: a bad entry
    /// that came from a hand-edited file is dropped from the save by removing its chip.</summary>
    private void Changed()
    {
        RaiseAll();
        ValuesChanged?.Invoke();
    }

    private void ClearFixFirst()
    {
        if (_fixFirst is null) return;
        _fixFirst = null;
        RaiseAll();
    }

    private void RaiseAll()
    {
        Raise(nameof(Problem));
        Raise(nameof(HasProblem));
        Raise(nameof(Notes));
    }

    /// <summary>Pasted text for a one-line box: each run of line breaks becomes a comma, so every line is an entry.</summary>
    public static string OneLine(string text) => System.Text.RegularExpressions.Regex.Replace(text, @"[\r\n]+", ",");

    /// <summary>The index of the last separator outside "quotes" and &lt;angle brackets&gt; (a pasted
    /// <c>"Rivera, Alex" &lt;a@b&gt;</c> is one entry); a line break always separates. -1 when there is none.</summary>
    private static int LastSeparator(string text) => SeparatorsIn(text).DefaultIfEmpty(-1).Last();

    private static IEnumerable<int> SeparatorsIn(string text)
    {
        var quoted = false;
        var angle = 0;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c == '"') quoted = !quoted;
            else if (!quoted && c == '<') angle++;
            else if (!quoted && c == '>' && angle > 0) angle--;
            else if (c is '\n' or '\r' || (!quoted && angle == 0 && c is ',' or ';')) yield return i;
        }
    }

    internal static string[] Split(string? text)
    {
        text ??= "";
        var parts = new List<string>();
        var start = 0;
        foreach (var at in SeparatorsIn(text))
        {
            parts.Add(text[start..at]);
            start = at + 1;
        }
        parts.Add(text[start..]);
        return [.. parts.Select(p => p.Trim()).Where(p => p.Length > 0)];
    }
}

using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Threading;
using TaskApp.Core;
using TaskApp.Ui.Rituals;

namespace TaskApp.App.Rituals;

/// <summary>Morning triage. Logic lives in <see cref="TriageViewModel"/>; this maps keys and keeps focus sensible.</summary>
public partial class TriageView : UserControl
{
    public TriageView()
    {
        InitializeComponent();
        Switcher.CopilotRequested += () => CopilotRequested?.Invoke();
        (_snoozeLines, _doneLines) = (SnoozeButton.Content, DoneButton.Content);
        ShowPreview(wide: false);
        Pair.SizeChanged += (_, _) => FitCard();
        PreviewKeyDown += OnKey;
        // A taller window: the scrolling part is no tab stop any more, and Windows drops focus to the window, where the
        // letter keys don't reach. Looked at after that has happened.
        CardScroll.FocusableChanged += (_, e) =>
        {
            if (e.NewValue is false) Dispatcher.BeginInvoke(() => Shell.DeferredFocus.RepairIfLost(this, () => MainAction), DispatcherPriority.Background);
        };
        // Its focus ring goes below the link: scroll that far too.
        OpenButton.GotKeyboardFocus += (_, _) => Dispatcher.BeginInvoke(
            () => OpenButton.BringIntoView(new Rect(0, 0, OpenButton.ActualWidth, OpenButton.ActualHeight + 6)), DispatcherPriority.Loaded);
        OpenLatestButton.GotKeyboardFocus += (_, _) => Dispatcher.BeginInvoke(
            () => OpenLatestButton.BringIntoView(new Rect(0, 0, OpenLatestButton.ActualWidth, OpenLatestButton.ActualHeight + 6)), DispatcherPriority.Loaded);
        // Disabling a focused Refresh button (running, or reading paused) drops focus to the window; repair it to the card after WPF clears it.
        RefreshButton.IsEnabledChanged += (_, e) =>
        {
            if (e.NewValue is false) Dispatcher.BeginInvoke(() => Shell.DeferredFocus.RepairIfLost(this, () => MainAction), DispatcherPriority.Background);
        };
        DataContextChanged += (_, e) =>
        {
            if (e.OldValue is TriageViewModel old) old.PropertyChanged -= OnVmChanged;
            if (e.NewValue is TriageViewModel vm) vm.PropertyChanged += OnVmChanged;
        };
    }

    /// <summary>The segmented switcher's "Ask Copilot" tab was clicked.</summary>
    public event Action? CopilotRequested;

    /// <summary>Updates the "Email (N)" count on the segmented switcher.</summary>
    public void SetEmailCount(int count) => Switcher.SetEmailCount(count);

    private TriageViewModel? Vm => DataContext as TriageViewModel;

    /// <summary>The widest thing on the four buttons that can't wrap (Keep with its icon, "Already") and its border at 100 %
    /// text, with a little air.</summary>
    private const double ButtonWord = 54;

    /// <summary>All buttons in one row, or wrapped when a larger Text size or narrower card leaves a column narrower than a word.
    /// Code, because XAML can't compare the width with the text size; a change of either changes the row's size.</summary>
    private void OnChoicesSized(object sender, SizeChangedEventArgs e)
    {
        var choices = (ChoiceRow)sender;
        var scale = TryFindResource("TextScale") as double? ?? 1;
        if (!choices.Fit)
        {
            var count = choices.Children.Count;
            choices.Columns = choices.ActualWidth / count - 6 >= ButtonWord * scale ? count
                : choices.ActualWidth / 3 - 6 >= ButtonWord * scale ? 3 : 2; // 6: each button's margin
            return;
        }
        FitCard();
    }

    /// <summary>Wide: the card as wide as the buttons in one line need, 500 at least and at most 62 % of the pair (the mail keeps
    /// the rest). When even that is too narrow they wrap into two rows (3 + 2), never three, so all buttons stay in view in a
    /// low window even at 200 % text. Run when the row or the pair changes size.</summary>
    private void FitCard()
    {
        if (!Choices.Fit) return;
        var count = Choices.Children.Count;
        // What the card takes beside its row, as laid out: layout rounding at 150 % or 175 % display scaling moves its
        // edges by a fraction of a pixel, either way.
        var chrome = Choices.ActualWidth > 0 && CardSide.ActualWidth > 0 ? CardSide.ActualWidth - Choices.ActualWidth : CardChrome;
        var need = Choices.Natural + count * ButtonAir + chrome;
        var baseCard = Pair.ActualWidth > 0 ? Math.Min(WideCard, Math.Round(Pair.ActualWidth * 0.58)) : WideCard;
        var card = need <= Pair.ActualWidth * 0.62 ? Math.Max(baseCard, need) : baseCard;
        if (Math.Abs(CardColumn.Width.Value - card) > RoundingSlack) CardColumn.Width = new GridLength(card);
        Choices.Columns = Choices.Natural + count * ButtonAir <= Choices.ActualWidth + RoundingSlack ? count : 3;
    }

    /// <summary>What layout rounding may take off the row: a pixel each side at up to 2x.</summary>
    private const double RoundingSlack = 2;

    /// <summary>The card's width in the wide layout when its buttons need no more.</summary>
    private const double WideCard = 500;

    /// <summary>Room around each button's words, wide (7 each side).</summary>
    private const double ButtonAir = 14;

    /// <summary>The card's width less its row of buttons: padding and edge each side, less the row's 6 into the right edge.</summary>
    private const double CardChrome = 2 * 21 - 6;

    private readonly object _snoozeLines, _doneLines;

    /// <summary>Narrow, the card shows 6 lines and 400 characters of what Outlook gave; wide, all of it (15 and 1,200).</summary>
    private void ShowPreview(bool wide) => PreviewBox.SetBinding(TextBox.TextProperty, new Binding(nameof(TriageViewModel.PreviewText))
    {
        Mode = BindingMode.OneWay,
        Converter = wide ? null : NarrowText.Instance,
    });

    private sealed class NarrowText : IValueConverter
    {
        public static readonly NarrowText Instance = new();
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
            value is string text ? string.Join('\n', MailPreviewText.Narrow(text.Split('\n'))) : string.Empty;
        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
    }

    private static TextBlock OneLine(string text) => new() { Text = text, TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center };

    private Guid? _scrolledFor;
    private bool _wide;

    /// <summary>The wide layout (docs/ui/WIDE-MODE.md): the mail beside the card, both as tall as what they hold. The same
    /// elements either way, so focus stays on its button and nothing is read from Outlook again.</summary>
    public bool Wide
    {
        get => _wide;
        set
        {
            if (_wide == value) return;
            _wide = value;
            // Focus inside it stays: WPF looks only afterwards, when it is back in the tree.
            MailBlock.DataContext = DataContext; // held over the move: emptied bindings would announce a line again
            (value ? (Panel)CardBody : MailHost).Children.Remove(MailBlock);
            (value ? (Panel)MailHost : CardBody).Children.Add(MailBlock);
            MailBlock.ClearValue(DataContextProperty);
            SubjectLine.Style = (Style)Resources[value ? "Subject.Wide" : "Subject.Narrow"];
            PreviewBox.Height = value ? double.NaN : 116; // no room to keep beside the card; a long mail scrolls in what there is
            ShowPreview(value);
            // Wide, the buttons' words stand in one line (they wrap, two and two, at a large Text size).
            Choices.Fit = value;
            SnoozeButton.Content = value ? OneLine("Snooze till tomorrow") : _snoozeLines;
            DoneButton.Content = value ? OneLine("Already done") : _doneLines;

            CardColumn.Width = value ? new GridLength(WideCard) : new GridLength(1, GridUnitType.Star); // OnChoicesSized sizes it
            GapColumn.Width = new GridLength(value ? 40 : 0);
            MailColumn.Width = value ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
            MailArea.Visibility = value ? Visibility.Visible : Visibility.Collapsed;
            CardSide.VerticalAlignment = value ? VerticalAlignment.Top : VerticalAlignment.Stretch; // Undo follows the card

            // Wide, Tab takes the card, then Undo, then the mail; below the breakpoint the order is the tree's.
            var order = 0;
            foreach (var part in new FrameworkElement[] { BackButton, Cards, Footer, MailArea })
            {
                order++;
                if (value)
                {
                    KeyboardNavigation.SetTabIndex(part, order);
                    if (part != BackButton) KeyboardNavigation.SetTabNavigation(part, KeyboardNavigationMode.Local);
                }
                else
                {
                    part.ClearValue(KeyboardNavigation.TabIndexProperty);
                    part.ClearValue(KeyboardNavigation.TabNavigationProperty);
                }
            }
        }
    }

    public void FocusMainAction()
    {
        if (MainAction is { } target) Shell.DeferredFocus.InActiveWindow(this, target);
    }

    // Paused: the card offers Keep going, so a stray Enter or Space doesn't leave the sitting; finished and empty have Back.
    public IInputElement? MainAction => Vm is not { } vm ? null
        : vm.IsPaused ? KeepGoingButton
        : vm.CanGoBack ? BackButton
        : KeepButton;

    // No focus move after "Open in Outlook": focus stays on the link, so a held or double Enter on coming back can only
    // open the mail again. Moving it to Keep (the default) would let that Enter keep the item.

    private void OnVmChanged(object? sender, PropertyChangedEventArgs e)
    {
        // In a short window the line under "Open in Outlook" can be below what shows.
        if (e.PropertyName == nameof(TriageViewModel.OpenMessage) && Vm is { HasOpenMessage: true })
            Dispatcher.BeginInvoke(() => OpenLine.BringIntoView(), DispatcherPriority.Loaded);
        if (e.PropertyName is not (nameof(TriageViewModel.HasCurrent) or nameof(TriageViewModel.IsFinished))) return;
        if (Vm?.Current?.Id != _scrolledFor) CardScroll.ScrollToTop(); // the next card starts at its title; a refresh stays put
        _scrolledFor = Vm?.Current?.Id;
        FocusMainAction();
    }

    private void OnKey(object sender, KeyEventArgs e)
    {
        if (Vm is not { } vm) return;
        if (e.Key == Key.Z && Keyboard.Modifiers == ModifierKeys.Control) { vm.UndoCommand.Execute(null); e.Handled = true; return; }
        if (Keyboard.Modifiers != ModifierKeys.None) return;
        if (e.Key == Key.F5)
        {
            if (RefreshButton.Command is { } check && check.CanExecute(null)) check.Execute(null);
            e.Handled = true;
            return;
        }
        switch (e.Key)
        {
            case Key.K: vm.KeepCommand.Execute(null); break;
            case Key.S: vm.SnoozeCommand.Execute(null); break;
            case Key.N: vm.NotForMeCommand.Execute(null); break;
            case Key.D: vm.DoneCommand.Execute(null); break;
            case Key.G: vm.KeepGoingCommand.Execute(null); break;
            case Key.U: vm.UndoCommand.Execute(null); break;
            case Key.O when vm.OpenInOutlookCommand.CanExecute(null): vm.OpenInOutlookCommand.Execute(null); break;
            case Key.Escape: vm.CloseCommand.Execute(null); break;
            case Key.B when vm.CanGoBack: vm.CloseCommand.Execute(null); break; // the top-left Back, as a key (paused, done, empty)
            default: return;
        }
        e.Handled = true;
    }
}

/// <summary>The four triage buttons. As a <see cref="UniformGrid"/>, or with <see cref="Fit"/> and four columns each as
/// wide as its words in one line and an equal share of what is left, so "Snooze till tomorrow" gets the room it needs.</summary>
public sealed class ChoiceRow : UniformGrid
{
    private double[] _natural = [];
    private bool _fit;

    public bool Fit
    {
        get => _fit;
        set
        {
            if (_fit == value) return;
            _fit = value;
            InvalidateMeasure();
        }
    }

    /// <summary>The buttons' widths side by side with their words in one line, margins included (last measure, with Fit).</summary>
    public double Natural { get; private set; }

    protected override Size MeasureOverride(Size constraint)
    {
        if (!Fit) return base.MeasureOverride(constraint);
        _natural = new double[InternalChildren.Count];
        for (var i = 0; i < _natural.Length; i++)
        {
            InternalChildren[i].Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            _natural[i] = InternalChildren[i].DesiredSize.Width;
        }
        Natural = _natural.Sum();
        if (Columns <= 0 || double.IsInfinity(constraint.Width)) return base.MeasureOverride(constraint);
        var perRow = Math.Min(Columns, InternalChildren.Count);
        var totalHeight = 0d;
        var maxNatural = 0d;
        for (var start = 0; start < InternalChildren.Count; start += perRow)
        {
            var len = Math.Min(perRow, InternalChildren.Count - start);
            var slice = _natural.AsSpan(start, len);
            var widths = RowWidths(slice, constraint.Width);
            var rowHeight = 0d;
            var rowNatural = 0d;
            for (var i = 0; i < len; i++)
            {
                InternalChildren[start + i].Measure(new Size(widths[i], double.PositiveInfinity));
                rowHeight = Math.Max(rowHeight, InternalChildren[start + i].DesiredSize.Height);
                rowNatural += slice[i];
            }
            totalHeight += rowHeight;
            maxNatural = Math.Max(maxNatural, rowNatural);
        }
        return new Size(Math.Min(maxNatural, constraint.Width), totalHeight);
    }

    protected override Size ArrangeOverride(Size arrangeSize)
    {
        if (!Fit || Columns <= 0 || _natural.Length != InternalChildren.Count) return base.ArrangeOverride(arrangeSize);
        var perRow = Math.Min(Columns, InternalChildren.Count);
        var y = 0d;
        for (var start = 0; start < InternalChildren.Count; start += perRow)
        {
            var len = Math.Min(perRow, InternalChildren.Count - start);
            var widths = RowWidths(_natural.AsSpan(start, len), arrangeSize.Width);
            var rowHeight = perRow == InternalChildren.Count ? arrangeSize.Height : 0d;
            if (perRow < InternalChildren.Count)
                for (var i = 0; i < len; i++) rowHeight = Math.Max(rowHeight, InternalChildren[start + i].DesiredSize.Height);
            var x = 0d;
            for (var i = 0; i < len; i++)
            {
                InternalChildren[start + i].Arrange(new Rect(x, y, widths[i], rowHeight));
                x += widths[i];
            }
            y += rowHeight;
        }
        return arrangeSize;
    }

    private static double[] RowWidths(ReadOnlySpan<double> natural, double total)
    {
        var count = natural.Length;
        if (count == 0) return [];
        var sum = 0d;
        foreach (var n in natural) sum += n;
        if (sum <= total)
        {
            var extra = (total - sum) / count;
            var result = new double[count];
            for (var i = 0; i < count; i++) result[i] = natural[i] + extra;
            return result;
        }
        // Keep short buttons (single words / icon+word) whole up to an equal share so wide multi-word buttons wrap instead.
        var cap = total / count;
        var widths = new double[count];
        var fixedTotal = 0d;
        var wideSum = 0d;
        for (var i = 0; i < count; i++)
        {
            if (natural[i] <= cap) { widths[i] = natural[i]; fixedTotal += natural[i]; }
            else wideSum += natural[i];
        }
        var rest = Math.Max(0, total - fixedTotal);
        for (var i = 0; i < count; i++)
            if (natural[i] > cap) widths[i] = wideSum > 0 ? natural[i] * rest / wideSum : cap;
        return widths;
    }
}

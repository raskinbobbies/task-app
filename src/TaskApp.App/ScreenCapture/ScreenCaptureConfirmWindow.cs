using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using TaskApp.App.Controls;
using TaskApp.Core.ScreenCapture;

namespace TaskApp.App.ScreenCapture;

/// <summary>
/// Shows the recognised text so the owner can fix it before it becomes a task. "Add task" (or Enter) adds it,
/// "Discard" or Esc drop it; Shift+Enter adds a line. Drag the card to move it. Clicking away
/// leaves it open so the text isn't lost.
/// </summary>
internal sealed class ScreenCaptureConfirmWindow : Window
{
    private readonly ScreenTextDraft _draft;
    private readonly ScreenSource? _source;
    private readonly IScreenCaptureSink _sink;
    private readonly TextBox _text;
    private readonly TextBlock _status;
    private readonly Button _add;
    private readonly TimeProvider _clock;
    private bool _saving;

    public ScreenCaptureConfirmWindow(ScreenTextDraft draft, string? problem, IScreenCaptureSink sink, ScreenSource? source = null,
        TimeProvider? clock = null)
    {
        _clock = clock ?? TimeProvider.System;
        _draft = draft;
        _source = source;
        _sink = sink;
        Title = "Screen capture";
        System.Windows.Automation.AutomationProperties.SetAutomationId(this, "ScreenCaptureConfirmWindow");
        Style = (Style)FindResource("Window.Popup"); // Static: AllowsTransparency must be set before Show.
        Width = 520 + 32;
        SizeToContent = SizeToContent.Height;
        ShowInTaskbar = false;
        Topmost = true;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        ScreenCaptureStyles.Apply(this);

        // The box itself is the input, in the style quick capture and the meeting prompt use.
        _text = new TextBox { Text = ScreenText.ForEditing(draft.Body), MinHeight = 80, MaxHeight = 260 }
            .Styled(StyleProperty, "TextBox.Capture");
        System.Windows.Automation.AutomationProperties.SetName(_text, "Captured text");
        System.Windows.Automation.AutomationProperties.SetAutomationId(_text, "ScreenCapture.Text");
        Placeholder.SetText(_text, "Type the task…");
        _status = new TextBlock
        {
            Text = problem ?? string.Empty, Margin = new Thickness(0, 0, 0, 10),
            Visibility = problem is null ? Visibility.Collapsed : Visibility.Visible,
        }.Styled(StyleProperty, "Text.Error");
        System.Windows.Automation.AutomationProperties.SetLiveSetting(_status, System.Windows.Automation.AutomationLiveSetting.Assertive);
        // The problem the window opens with is read out too.
        if (problem is not null) Loaded += (_, _) => LiveRegion.Post(_status);

        _add = new Button { Content = "Add task" }.Styled(StyleProperty, "Button.Primary");
        System.Windows.Automation.AutomationProperties.SetAutomationId(_add, "ScreenCapture.Add");
        _add.Click += async (_, _) => await AddAsync();
        var discard = new Button { Content = "Discard", Margin = new Thickness(6, 0, 0, 0) }.Styled(StyleProperty, "Button.Ghost");
        discard.Click += (_, _) => Discard();
        var titles = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        titles.Children.Add(new TextBlock { Text = "Add this as a task?" }.Styled(StyleProperty, "Text.Subtitle"));
        // "From Teams · Project sync", or "From Ana Lima in Teams · Project sync" when OCR saw a sender. One line, cut
        // with an ellipsis (Text.Muted wraps, so NoWrap is set here); the full text is the box's help text for Narrator.
        var caption = source?.Caption(draft.From) ?? (draft.From.Length > 0 ? $"From {draft.From}" : null);
        if (caption is not null)
        {
            System.Windows.Automation.AutomationProperties.SetHelpText(_text, caption);
            titles.Children.Add(new TextBlock
                {
                    Text = caption, Margin = new Thickness(0, 2, 0, 0), TextWrapping = TextWrapping.NoWrap,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                }
                .Styled(StyleProperty, "Text.Muted").Styled(TextBlock.FontSizeProperty, "Font.Small")
                .Styled(TextBlock.LineHeightProperty, "Line.Small"));
        }

        var actions = new DockPanel { LastChildFill = false };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal };
        buttons.Children.Add(_add);
        buttons.Children.Add(discard);
        DockPanel.SetDock(buttons, Dock.Left);
        actions.Children.Add(buttons);
        var hints = ScreenCaptureStyles.Hints(("Enter", "add"), ("Shift+Enter", "new line"), ("Esc", "discard"));
        hints.VerticalAlignment = VerticalAlignment.Center;
        DockPanel.SetDock(hints, Dock.Right);
        actions.Children.Add(hints);

        var editor = new Grid { Margin = new Thickness(0, 12, 0, 12) };
        editor.Children.Add(_text);
        var panel = new StackPanel();
        foreach (var child in new UIElement[] { titles, editor, _status, actions }) panel.Children.Add(child);

        // Popup.Shadow sits behind the surface so the text isn't rendered through an effect; the margin leaves room
        // for the shadow inside the transparent window (as in quick capture).
        var surface = new Border { Child = panel }.Styled(StyleProperty, "Popup.Surface");
        surface.MouseLeftButtonDown += (_, e) =>
        {
            // DragMove throws unless the left button is still down (a touch or pen tap has already let go).
            if (e.OriginalSource is TextBox || e.ButtonState != MouseButtonState.Pressed) return;
            try { DragMove(); }
            catch (InvalidOperationException) { }
        };
        var root = new Grid { Margin = new Thickness(16, 8, 16, 24) };
        root.Children.Add(new Border().Styled(StyleProperty, "Popup.Shadow"));
        root.Children.Add(surface);
        Content = root;

        _text.TextChanged += (_, _) => UpdateEmpty();
        UpdateEmpty();
        PreviewKeyDown += OnPreviewKeyDown;
    }

    public void ShowAndFocus()
    {
        Show();
        Activate();
        _text.Focus();
        Keyboard.Focus(_text);
        _text.CaretIndex = _text.Text.Length;
    }

    private void UpdateEmpty()
    {
        var blank = string.IsNullOrWhiteSpace(_text.Text);
        _add.IsEnabled = !blank && !_saving;
    }

    private async void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            Discard();
            return;
        }
        if (e.Key != Key.Enter || Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) || !_text.IsKeyboardFocused) return;
        e.Handled = true;
        await AddAsync();
    }

    private void Discard()
    {
        if (!_saving) Close();
    }

    internal async Task AddAsync()
    {
        if (_saving) return;
        var message = ScreenCaptureMessageFactory.Create(_draft, _text.Text, _clock.GetLocalNow(), _source);
        if (message is null) return;
        _saving = true;
        UpdateEmpty();
        try
        {
            await _sink.SaveAsync(message, CancellationToken.None);
            Close();
        }
        catch (Exception ex)
        {
            AppLog.Error("screen capture save", ex);
            _status.Text = "Couldn't add the task. Your text is still here; try again.";
            _status.Visibility = Visibility.Visible;
            LiveRegion.Post(_status);
        }
        finally
        {
            _saving = false;
            UpdateEmpty();
        }
    }
}

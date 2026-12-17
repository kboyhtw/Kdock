using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using Button = System.Windows.Controls.Button;
using Brush = System.Windows.Media.Brush;
using Brushes = System.Windows.Media.Brushes;
using FontFamily = System.Windows.Media.FontFamily;
using Orientation = System.Windows.Controls.Orientation;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace Kdock.App.Access;

/// <summary>
/// One small window for every Lookit question. Top-most, does not take the keyboard focus, buttons stay dead for 500 ms
/// (so a key press meant for another window cannot answer it), the safe answer is the default and a countdown closes it.
/// Built in code so the later polish step can restyle it in one place.
/// </summary>
public sealed class PromptWindow : Window
{
    public sealed record Choice(string Text, object Value, bool IsDefault = false, bool IsDanger = false);

    private readonly List<Button> _buttons = new();
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly TextBlock _countdown = new();
    private int _left;
    private object? _result;
    private bool _answered;
    private readonly object _timeoutValue;

    public PromptWindow(string title, string text, IReadOnlyList<Choice> choices, object timeoutValue,
        string? bigNumber = null, string? small = null, bool warning = false, int seconds = 0, bool topmost = true, bool showCountdown = true)
    {
        _timeoutValue = timeoutValue;
        _left = seconds;
        Title = title;
        ShowActivated = false;
        ShowInTaskbar = false;
        Topmost = topmost;
        SizeToContent = SizeToContent.WidthAndHeight;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.Manual;
        MinWidth = 360;
        MaxWidth = 460;
        Background = BrushOf("SurfaceBrush");
        FontFamily = (FontFamily?)TryFind("UiFont") ?? new FontFamily("Segoe UI");
        WindowSkin.Apply(this);

        StackPanel panel = new() { Margin = new Thickness(20) };
        if (warning)
            panel.Children.Add(new Border
            {
                Background = BrushOf("DangerBrush"),
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(10, 6, 10, 6),
                Margin = new Thickness(0, 0, 0, 12),
                Child = new TextBlock { Text = "Check this carefully", Foreground = Brushes.White, FontWeight = FontWeights.SemiBold }
            });
        panel.Children.Add(new TextBlock { Text = title, FontSize = 18, FontWeight = FontWeights.SemiBold, Foreground = BrushOf("TextBrush"), TextWrapping = TextWrapping.Wrap });
        panel.Children.Add(new TextBlock { Text = text, Margin = new Thickness(0, 8, 0, 0), Foreground = BrushOf("MutedTextBrush"), TextWrapping = TextWrapping.Wrap });
        if (!string.IsNullOrWhiteSpace(small))
            panel.Children.Add(new TextBlock { Text = small, Margin = new Thickness(0, 4, 0, 0), FontSize = 12, Foreground = BrushOf("SubtleTextBrush"), TextWrapping = TextWrapping.Wrap });
        if (!string.IsNullOrWhiteSpace(bigNumber))
        {
            panel.Children.Add(new TextBlock { Text = "Check that this number is the same on both screens", Margin = new Thickness(0, 14, 0, 0), FontSize = 12, Foreground = BrushOf("SubtleTextBrush"), TextWrapping = TextWrapping.Wrap });
            panel.Children.Add(new TextBlock { Text = bigNumber, FontSize = 40, FontWeight = FontWeights.Bold, Foreground = BrushOf("AccentBrush"), HorizontalAlignment = System.Windows.HorizontalAlignment.Center, Margin = new Thickness(0, 4, 0, 0) });
        }
        _countdown.Margin = new Thickness(0, 10, 0, 0);
        _countdown.FontSize = 12;
        _countdown.Foreground = BrushOf("SubtleTextBrush");
        if (seconds > 0 && showCountdown)
            panel.Children.Add(_countdown);

        StackPanel row = new() { Orientation = Orientation.Horizontal, HorizontalAlignment = System.Windows.HorizontalAlignment.Right, Margin = new Thickness(0, 16, 0, 0) };
        foreach (Choice choice in choices)
        {
            Button button = new()
            {
                Content = choice.Text,
                Tag = choice.Value,
                IsEnabled = false,
                IsDefault = choice.IsDefault,
                Margin = new Thickness(8, 0, 0, 0),
                MinWidth = 84,
                Padding = new Thickness(12, 6, 12, 6),
                Style = (Style?)TryFind(choice.IsDefault ? "AccentButton" : "GhostButton")
            };
            if (choice.IsDanger)
                button.Foreground = BrushOf("DangerBrush");
            button.Click += (_, _) => Finish(choice.Value);
            _buttons.Add(button);
            row.Children.Add(button);
        }
        panel.Children.Add(row);
        Content = panel;

        // WindowChrome (WindowSkin) removes the frame after WPF has already sized the window for a normal frame, which leaves
        // an unpainted black strip right of and below the content. Sizing again once the handle exists fixes it.
        SourceInitialized += (_, _) =>
        {
            SizeToContent = SizeToContent.Manual;
            SizeToContent = SizeToContent.WidthAndHeight;
        };
        SizeChanged += (_, _) => PlaceBottomRight();
        ContentRendered += (_, _) => PlaceBottomRight();
        Loaded += (_, _) =>
        {
            PlaceBottomRight();
            DispatcherTimer arm = new() { Interval = TimeSpan.FromMilliseconds(500) };
            arm.Tick += (_, _) =>
            {
                arm.Stop();
                foreach (Button button in _buttons)
                    button.IsEnabled = true;
            };
            arm.Start();
        };
        if (seconds > 0)
        {
            UpdateCountdown();
            _timer.Tick += (_, _) =>
            {
                _left--;
                UpdateCountdown();
                if (_left <= 0)
                    Finish(_timeoutValue);
            };
            _timer.Start();
        }
        Closed += (_, _) =>
        {
            _timer.Stop();
            _answered = true;
        };
    }

    public object? Result => _result;

    /// <summary>Raised once, when the user answered, the time ran out or the window was closed.</summary>
    public event Action<object>? Answered;

    /// <summary>Closes the window without an answer (the other side gave up or the link ended).</summary>
    public void Abandon() => Finish(_timeoutValue);

    /// <summary>Closes without raising Answered (the caller finished by itself).</summary>
    public void CloseQuietly()
    {
        _answered = true;
        _timer.Stop();
        try { Close(); } catch (InvalidOperationException) { }
    }

    private void Finish(object value)
    {
        if (_answered)
            return;
        _answered = true;
        _result = value;
        _timer.Stop();
        Answered?.Invoke(value);
        try { Close(); } catch (InvalidOperationException) { }
    }

    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        if (!_answered)
        {
            _answered = true;
            _result = _timeoutValue;
            Answered?.Invoke(_timeoutValue);
        }
        base.OnClosing(e);
    }

    private void UpdateCountdown() => _countdown.Text = _left == 1 ? "Closes in 1 second" : $"Closes in {_left} seconds";

    private void PlaceBottomRight()
    {
        Rect area = SystemParameters.WorkArea;
        Left = area.Right - ActualWidth - 16;
        Top = area.Bottom - ActualHeight - 16;
    }

    private static Brush BrushOf(string key) => TryFind(key) as Brush ?? Brushes.Gray;

    private static object? TryFind(string key) => System.Windows.Application.Current?.TryFindResource(key);

}

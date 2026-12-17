using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;

namespace Kdock.App.Access;

/// <summary>The real windows for IAccessPrompter. Every call is safe from any thread.</summary>
public sealed class WindowPrompter : IAccessPrompter
{
    private readonly Dispatcher _ui;

    public WindowPrompter(Dispatcher ui) => _ui = ui;

    private static string Name => Brand.Name;

    private Task<T> AskAsync<T>(Func<PromptWindow> make, T timeout, CancellationToken cancellationToken)
    {
        TaskCompletionSource<T> done = new(TaskCreationOptions.RunContinuationsAsynchronously);
        _ui.InvokeAsync(() =>
        {
            if (cancellationToken.IsCancellationRequested)
            {
                done.TrySetResult(timeout);
                return;
            }
            PromptWindow window = make();
            CancellationTokenRegistration registration = cancellationToken.Register(() => _ui.InvokeAsync(window.Abandon));
            window.Answered += value =>
            {
                registration.Dispose();
                done.TrySetResult(value is T typed ? typed : timeout);
            };
            window.Show();
        });
        return done.Task;
    }

    public Task<AccessChoice> AskIncomingAsync(IncomingRequest request, CancellationToken cancellationToken)
    {
        string title = request.KeyChanged ? "This device looks different" : request.FirstContact ? "New device wants to connect" : $"{request.Shown} wants to connect";
        string text = request.KeyChanged
            ? $"{request.Shown} used to connect from another device. This could be a new PC, or someone pretending to be them. Only allow it if you expect it."
            : request.FirstContact ? $"A device with ID {AppState.FormatDeskId(request.Id)} wants to connect to this PC. Allow it?" : $"Allow {request.Shown} to connect to this PC?";
        string small = request.OwnName.Length > 0 && !string.Equals(request.OwnName, request.Shown, StringComparison.OrdinalIgnoreCase)
            ? $"It calls itself \"{request.OwnName}\"" : string.Empty;
        List<PromptWindow.Choice> choices = new() { new("Deny", AccessChoice.Deny, IsDefault: true) };
        choices.Add(new("Allow once", AccessChoice.Once));
        if (!request.KeyChanged)
            choices.Add(new("Always allow", AccessChoice.Always));
        return AskAsync(() => new PromptWindow(title, text, choices, AccessChoice.Deny,
            bigNumber: (request.KeyChanged || request.FirstContact) ? request.CheckText : string.Empty, small: small, warning: request.KeyChanged,
            seconds: (int)AccessPolicy.QuestionTime.TotalSeconds), AccessChoice.Deny, cancellationToken);
    }

    public IDisposable ShowWaiting(string shown, int checkNumber, string checkText, Action cancel)
    {
        PromptWindow? window = null;
        _ui.InvokeAsync(() =>
        {
            window = new PromptWindow($"Waiting for {shown}", "They need to say yes on their screen.",
                new List<PromptWindow.Choice> { new("Cancel", "cancel", IsDefault: true) }, "cancel",
                bigNumber: checkText, seconds: 0, topmost: true);
            window.Answered += value =>
            {
                if (Equals(value, "cancel"))
                    cancel();
            };
            window.Show();
        });
        return new Closer(_ui, () => window);
    }

    public Task<bool> ConfirmChangedKeyAsync(string shown, string id, CancellationToken cancellationToken)
        => AskAsync(() => new PromptWindow("This device looks different",
            $"{shown} ({AppState.FormatDeskId(id)}) answered from another device than before. This could be a new PC, or someone pretending to be them.",
            new List<PromptWindow.Choice> { new("Cancel", false, IsDefault: true), new("Connect anyway", true, IsDanger: true) },
            false, warning: true), false, cancellationToken);

    public Task<PermitChoice> AskPermitAsync(string shown, string kind, CancellationToken cancellationToken)
    {
        string text = kind switch
        {
            "files" => $"{shown} wants to see and copy your files.",
            "watch" => $"{shown} wants to watch your screen.",
            "control" => $"{shown} wants to control your screen with the mouse and keyboard.",
            "share" => $"{shown} wants to show you their screen.",
            _ => $"{shown} is asking for permission."
        };
        List<PromptWindow.Choice> choices = new() { new("Deny", PermitChoice.Deny, IsDefault: true) };
        if (kind == "watch")
        {
            choices.Add(new("Watch only", PermitChoice.Allow));
            choices.Add(new("Watch and control", PermitChoice.AllowControl));
        }
        else
            choices.Add(new("Allow", kind == "control" ? PermitChoice.AllowControl : PermitChoice.Allow));
        return AskAsync(() => new PromptWindow(kind == "files" ? "Share your files?" : kind == "control" ? "Allow control?" : kind == "share" ? "Watch their screen?" : "Share your screen?",
            text, choices, PermitChoice.Deny, seconds: (int)AccessPolicy.QuestionTime.TotalSeconds), PermitChoice.Deny, cancellationToken);
    }

    public Task<bool> ConfirmFullAsync(string shown, CancellationToken cancellationToken)
        => AskAsync(() => new PromptWindow("Give full access?",
            $"{shown} will be able to, without asking you each time:\n  - see your screen\n  - use your mouse and keyboard\n  - open all your files\n  - use your clipboard\nOnly do this for your own devices.",
            new List<PromptWindow.Choice> { new("Cancel", false, IsDefault: true), new("Give full access", true, IsDanger: true) },
            false, warning: true), false, cancellationToken);

    public IDisposable ShowConnected(string shown, Action disconnect)
    {
        PromptWindow? window = null;
        _ui.InvokeAsync(() =>
        {
            window = new PromptWindow($"{shown} is connected", $"{Name} is open on both devices.",
                new List<PromptWindow.Choice> { new("Disconnect", "disconnect", IsDanger: true) }, "ok",
                seconds: 5, showCountdown: false);
            window.Answered += value =>
            {
                if (Equals(value, "disconnect"))
                    disconnect();
            };
            window.Show();
        });
        return new Closer(_ui, () => window);
    }

    public Task<string?> AskNameAsync(string id, string ownName, CancellationToken cancellationToken)
    {
        TaskCompletionSource<string?> done = new(TaskCreationOptions.RunContinuationsAsynchronously);
        _ui.InvokeAsync(() =>
        {
            System.Windows.Controls.TextBox box = new() { Text = ownName, Margin = new Thickness(0, 10, 0, 0), Padding = new Thickness(6) };
            PromptWindow window = new("Save a name for this device?",
                $"Next time you will see this name instead of {AppState.FormatDeskId(id)}.",
                new List<PromptWindow.Choice> { new("Not now", "no", IsDefault: true), new("Save", "save") }, "no", seconds: 0);
            if (window.Content is System.Windows.Controls.StackPanel panel)
                panel.Children.Insert(panel.Children.Count - 1, box);
            window.Answered += value => done.TrySetResult(Equals(value, "save") && !string.IsNullOrWhiteSpace(box.Text) ? box.Text.Trim() : null);
            cancellationToken.Register(() => _ui.InvokeAsync(window.Abandon));
            window.Show();
        });
        return done.Task;
    }

    public void Notify(string text)
    {
        _ui.InvokeAsync(() =>
        {
            PromptWindow window = new(Name, text, new List<PromptWindow.Choice> { new("OK", "ok", IsDefault: true) }, "ok", seconds: 15);
            window.Show();
        });
    }

    private sealed class Closer : IDisposable
    {
        private readonly Dispatcher _ui;
        private readonly Func<PromptWindow?> _window;

        public Closer(Dispatcher ui, Func<PromptWindow?> window)
        {
            _ui = ui;
            _window = window;
        }

        public void Dispose() => _ui.InvokeAsync(() =>
        {
            PromptWindow? window = _window();
            if (window != null && window.IsVisible)
                window.CloseQuietly();
        });
    }
}

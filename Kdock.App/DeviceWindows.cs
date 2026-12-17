using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Kdock.App.Access;
using Button = System.Windows.Controls.Button;
using TextBox = System.Windows.Controls.TextBox;
using CheckBox = System.Windows.Controls.CheckBox;
using RadioButton = System.Windows.Controls.RadioButton;
using Orientation = System.Windows.Controls.Orientation;
using HorizontalAlignment = System.Windows.HorizontalAlignment;

namespace Kdock.App;

/// <summary>Small helpers for the code-built device windows. All colours come from the theme, so light and dark both work.</summary>
internal static class Ui
{
    public static TextBlock Text(string text, string brush = "TextBrush", double size = 14, bool bold = false, bool wrap = true)
    {
        TextBlock block = new() { Text = text, FontSize = size, FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal, TextWrapping = wrap ? TextWrapping.Wrap : TextWrapping.NoWrap };
        block.SetResourceReference(TextBlock.ForegroundProperty, brush);
        return block;
    }

    public static Button Button(string text, RoutedEventHandler click, bool accent = false, bool isDefault = false, bool isCancel = false)
    {
        Button button = new() { Content = text, Padding = new Thickness(16, 7, 16, 7), MinWidth = 90, Margin = new Thickness(0, 0, 8, 0), IsDefault = isDefault, IsCancel = isCancel };
        if (accent)
            button.SetResourceReference(FrameworkElement.StyleProperty, "AccentButton");
        button.Click += click;
        return button;
    }

    public static Border Card(UIElement child)
    {
        Border card = new() { CornerRadius = new CornerRadius(10), Padding = new Thickness(14), Margin = new Thickness(0, 0, 0, 12), BorderThickness = new Thickness(1), Child = child };
        card.SetResourceReference(Border.BackgroundProperty, "SurfaceCardBrush");
        card.SetResourceReference(Border.BorderBrushProperty, "BorderBrush");
        return card;
    }

    public static Window Shell(Window? owner, string title, double width, double height)
    {
        Window window = new()
        {
            Title = title,
            Width = width,
            Height = height,
            MinWidth = 380,
            MinHeight = 300,
            Owner = owner,
            WindowStartupLocation = owner != null ? WindowStartupLocation.CenterOwner : WindowStartupLocation.CenterScreen,
            ShowInTaskbar = false
        };
        window.SetResourceReference(Window.BackgroundProperty, "SurfaceBrush");
        window.Loaded += (_, _) => WindowSkin.RefreshAll();
        return window;
    }

    /// <summary>A yes/no question. Cancel is the default button.</summary>
    public static bool Confirm(Window? owner, string title, string text, string yes, bool danger)
    {
        Window window = Shell(owner, title, 440, 220);
        window.SizeToContent = SizeToContent.Height;
        window.ResizeMode = ResizeMode.NoResize;
        StackPanel panel = new() { Margin = new Thickness(22) };
        panel.Children.Add(Text(title, size: 18, bold: true));
        TextBlock body = Text(text, "MutedTextBrush");
        body.Margin = new Thickness(0, 8, 0, 18);
        panel.Children.Add(body);
        StackPanel row = new() { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        Button cancel = Button("Cancel", (_, _) => window.DialogResult = false, isDefault: true, isCancel: true);
        Button ok = Button(yes, (_, _) => window.DialogResult = true);
        ok.Margin = new Thickness(0);
        if (danger)
        {
            ok.SetResourceReference(System.Windows.Controls.Control.ForegroundProperty, "DangerBrush");
            ok.FontWeight = FontWeights.SemiBold;
        }
        row.Children.Add(cancel);
        row.Children.Add(ok);
        panel.Children.Add(row);
        window.Content = panel;
        window.Loaded += (_, _) => cancel.Focus();
        return window.ShowDialog() == true;
    }

    public static string Shown(Contact? contact, string id) => contact != null ? contact.Shown : AppState.FormatDeskId(id);

    public static UIElement HistoryList(IReadOnlyList<HistoryEvent> items, bool showWho)
    {
        StackPanel list = new();
        if (items.Count == 0)
        {
            list.Children.Add(Text("Nothing has happened yet.", "MutedTextBrush"));
            return list;
        }
        DateTime now = DateTime.Now;
        foreach (HistoryEvent item in items.Take(200))
        {
            Grid row = new() { Margin = new Thickness(0, 0, 0, 6) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(120) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.Children.Add(Text(HistoryText.When(item.Time, now), "SubtleTextBrush", 12));
            string what = HistoryText.Describe(item);
            if (showWho)
            {
                Contact? current = item.Id.Length > 0 ? App.Contacts.FindById(item.Id) : null;
                what += " - " + (current != null && current.Shown.Length > 0 ? current.Shown : item.Name.Length > 0 ? item.Name : AppState.FormatDeskId(item.Id));
            }
            TextBlock text = Text(what);
            Grid.SetColumn(text, 1);
            row.Children.Add(text);
            list.Children.Add(row);
        }
        return list;
    }
}

/// <summary>Everything about one device: name, star, access, disconnect, block, remove and its history.</summary>
internal sealed class DeviceDetailsWindow
{
    private readonly Window _window;
    private readonly PersonRecord _person;
    private readonly Action _changed;
    private readonly Action<PersonRecord> _removed;
    private TextBox _name = null!;
    private CheckBox _star = null!;
    private RadioButton _ask = null!, _always = null!, _full = null!;
    private TextBlock _explain = null!, _state = null!;
    private Button _disconnect = null!, _block = null!;
    private StackPanel _historyHost = null!;
    private bool _syncing;

    public DeviceDetailsWindow(Window? owner, PersonRecord person, Action changed, Action<PersonRecord> removed)
    {
        _person = person;
        _changed = changed;
        _removed = removed;
        _window = Ui.Shell(owner, "Device details", 480, 720);
        Build();
        Refresh();
    }

    public Window Window => _window;

    public void ShowDialog() => _window.ShowDialog();

    private Contact? Contact => App.Contacts.FindById(_person.DeskId);

    private string DeviceKey => Contact?.Key ?? _person.Key;

    private void Build()
    {
        StackPanel root = new() { Margin = new Thickness(22, 18, 22, 18) };
        root.Children.Add(Ui.Text(_person.DisplayName, size: 20, bold: true));
        TextBlock id = Ui.Text(AppState.FormatDeskId(new string(_person.DeskId.Where(char.IsDigit).ToArray())), "MutedTextBrush", 13);
        id.Margin = new Thickness(0, 2, 0, 0);
        root.Children.Add(id);
        _state = Ui.Text(string.Empty, "SubtleTextBrush", 12);
        _state.Margin = new Thickness(0, 2, 0, 14);
        root.Children.Add(_state);

        StackPanel nameBox = new();
        nameBox.Children.Add(Ui.Text("Name", "SubtleTextBrush", 12, bold: true));
        DockPanel nameRow = new() { Margin = new Thickness(0, 6, 0, 8), LastChildFill = true };
        Button save = Ui.Button("Save", (_, _) => SaveName());
        save.Margin = new Thickness(8, 0, 0, 0);
        DockPanel.SetDock(save, Dock.Right);
        _name = new TextBox { Height = 34, Tag = "A name only you see" };
        System.Windows.Automation.AutomationProperties.SetAutomationId(_name, "NameBox");
        _name.KeyDown += (_, e) => { if (e.Key == System.Windows.Input.Key.Enter) { e.Handled = true; SaveName(); } };
        nameRow.Children.Add(save);
        nameRow.Children.Add(_name);
        nameBox.Children.Add(nameRow);
        _star = new CheckBox { Content = "Star this device (keeps it near the top)" };
        System.Windows.Automation.AutomationProperties.SetAutomationId(_star, "StarBox");
        _star.Click += (_, _) => { App.Contacts.SetFavoriteById(_person.DeskId, _star.IsChecked == true); _person.IsFavorite = _star.IsChecked == true; _changed(); };
        nameBox.Children.Add(_star);
        root.Children.Add(Ui.Card(nameBox));

        StackPanel access = new();
        access.Children.Add(Ui.Text("When this device connects", "SubtleTextBrush", 12, bold: true));
        _ask = Radio("Asks first", "AccessAsk");
        _always = Radio("Always allowed", "AccessAlways");
        _full = Radio("Full control", "AccessFull");
        _ask.Checked += (_, _) => Choose(AccessLevel.Ask);
        _always.Checked += (_, _) => Choose(AccessLevel.Always);
        _full.Checked += (_, _) => Choose(AccessLevel.Full);
        access.Children.Add(_ask);
        access.Children.Add(_always);
        access.Children.Add(_full);
        _explain = Ui.Text(string.Empty, "MutedTextBrush", 12);
        _explain.Margin = new Thickness(0, 8, 0, 0);
        access.Children.Add(_explain);
        root.Children.Add(Ui.Card(access));

        WrapPanel actions = new() { Margin = new Thickness(0, 0, 0, 12) };
        _disconnect = Ui.Button("Disconnect", (_, _) => { App.Access.Disconnect(DeviceKey); Refresh(); _changed(); });
        _block = Ui.Button("Block", (_, _) => ToggleBlock());
        Button remove = Ui.Button("Remove", (_, _) => Remove());
        remove.SetResourceReference(System.Windows.Controls.Control.ForegroundProperty, "DangerBrush");
        remove.ToolTip = "Forget this device";
        actions.Children.Add(_disconnect);
        actions.Children.Add(_block);
        actions.Children.Add(remove);
        root.Children.Add(actions);

        root.Children.Add(Ui.Text("History", "SubtleTextBrush", 12, bold: true));
        _historyHost = new StackPanel { Margin = new Thickness(0, 6, 0, 0) };
        root.Children.Add(_historyHost);

        ScrollViewer scroll = new() { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = root };
        DockPanel frame = new();
        StackPanel footer = new() { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(22, 8, 22, 14) };
        Button close = Ui.Button("Close", (_, _) => _window.Close(), isCancel: true);
        close.Margin = new Thickness(0);
        footer.Children.Add(close);
        DockPanel.SetDock(footer, Dock.Bottom);
        frame.Children.Add(footer);
        frame.Children.Add(scroll);
        _window.Content = frame;
    }

    private static RadioButton Radio(string text, string automationId)
    {
        RadioButton radio = new() { Content = text, GroupName = "access", Margin = new Thickness(0, 8, 0, 0) };
        System.Windows.Automation.AutomationProperties.SetAutomationId(radio, automationId);
        return radio;
    }

    private void Refresh()
    {
        _syncing = true;
        Contact? contact = Contact;
        AccessLevel level = contact?.Access ?? _person.Access;
        bool hasKey = !string.IsNullOrEmpty(contact?.Key);
        _name.Text = contact != null && !string.IsNullOrWhiteSpace(contact.Name) ? contact.Name : string.Empty;
        _star.IsChecked = contact?.Favorite ?? _person.IsFavorite;
        _ask.IsChecked = level == AccessLevel.Ask;
        _always.IsChecked = level == AccessLevel.Always;
        _full.IsChecked = level == AccessLevel.Full;
        _always.IsEnabled = _full.IsEnabled = hasKey && level != AccessLevel.Blocked;
        _ask.IsEnabled = level != AccessLevel.Blocked;
        _explain.Text = (level == AccessLevel.Blocked ? string.Empty : "") + AccessWords.Explain(level)
            + (hasKey || level == AccessLevel.Blocked ? string.Empty : " Always allowed and Full control become possible after you have connected once.");
        bool live = hasKey && App.Access.IsLive(contact!.Key);
        _disconnect.IsEnabled = live;
        _block.Content = level == AccessLevel.Blocked ? "Unblock" : "Block";
        _state.Text = (live ? "Connected" : _person.Presence == Presence.Online ? "Online" : "Offline") + " - " + AccessWords.For(level);
        _historyHost.Children.Clear();
        _historyHost.Children.Add(Ui.HistoryList(HistoryText.For(App.Contacts.History(), contact?.Key, _person.DeskId), showWho: false));
        _syncing = false;
    }

    private void SaveName()
    {
        App.Contacts.SetNameById(_person.DeskId, _name.Text);
        _changed();
        Refresh();
    }

    private async void Choose(AccessLevel level)
    {
        if (_syncing)
            return;
        if (level == AccessLevel.Full)
        {
            bool yes = await App.Access.Prompter.ConfirmFullAsync(Contact?.Shown ?? _person.DisplayName, default);
            if (!yes)
            {
                Refresh();
                return;
            }
        }
        string key = DeviceKey;
        if (key.Length > 0)
            App.Access.SetAccess(key, level);
        else
            App.Contacts.SetAccessById(_person.DeskId, level);
        _person.Access = level;
        _changed();
        Refresh();
    }

    private void ToggleBlock()
    {
        string key = DeviceKey;
        AccessLevel level = Contact?.Access ?? _person.Access;
        if (level == AccessLevel.Blocked)
        {
            if (key.Length > 0) App.Access.SetAccess(key, AccessLevel.Ask); else App.Contacts.SetAccessById(_person.DeskId, AccessLevel.Ask);
            _person.Access = AccessLevel.Ask;
        }
        else
        {
            if (key.Length > 0) App.Access.Block(key); else App.Contacts.SetAccessById(_person.DeskId, AccessLevel.Blocked);
            _person.Access = AccessLevel.Blocked;
        }
        _changed();
        Refresh();
    }

    private void Remove()
    {
        if (!Ui.Confirm(_window, "Remove this device?", "It is forgotten, and its saved access and chat are deleted. If it connects again you will be asked, as the first time.", "Remove", danger: true))
            return;
        _removed(_person);
        _window.Close();
    }
}

internal static class HistoryWindow
{
    public static void Show(Window? owner)
    {
        Window window = Ui.Shell(owner, "History", 520, 600);
        StackPanel root = new() { Margin = new Thickness(22, 18, 22, 18) };
        root.Children.Add(Ui.Text("History", size: 20, bold: true));
        TextBlock hint = Ui.Text("Connections, questions you answered, and changes to access, for all devices.", "MutedTextBrush", 12);
        hint.Margin = new Thickness(0, 2, 0, 12);
        root.Children.Add(hint);
        root.Children.Add(Ui.HistoryList(HistoryText.For(App.Contacts.History(), null, null), showWho: true));
        DockPanel frame = new();
        StackPanel footer = new() { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(22, 8, 22, 14) };
        Button close = Ui.Button("Close", (_, _) => window.Close(), isCancel: true);
        close.Margin = new Thickness(0);
        footer.Children.Add(close);
        DockPanel.SetDock(footer, Dock.Bottom);
        frame.Children.Add(footer);
        frame.Children.Add(new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = root });
        window.Content = frame;
        window.ShowDialog();
    }
}

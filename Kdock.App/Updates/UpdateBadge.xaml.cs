using System.Windows;
using UserControl = System.Windows.Controls.UserControl;

namespace Kdock.App.Updates;

/// <summary>"Update 1.x" in the dock while an update is ready; opens Settings, where the user installs it or says Later.</summary>
public partial class UpdateBadge : UserControl
{
    public UpdateBadge()
    {
        InitializeComponent();
        Loaded += (_, _) =>
        {
            if (App.Updates != null)
                App.Updates.Changed += UpdatesChanged;
            Show();
        };
        Unloaded += (_, _) =>
        {
            if (App.Updates != null)
                App.Updates.Changed -= UpdatesChanged;
        };
    }

    private void UpdatesChanged(object? sender, EventArgs e) => Dispatcher.BeginInvoke(Show);

    private void Show()
    {
        LookitUpdates? updates = App.Updates;
        var ready = updates?.Ready;
        if (updates == null || ready == null || !updates.HasOffer)
        {
            Visibility = Visibility.Collapsed;
            return;
        }
        BadgeText.Text = UpdateWords.DockBadge(ready);
        BadgeButton.ToolTip = UpdateWords.DockTip(ready);
        Visibility = Visibility.Visible;
    }

    private void BadgeClick(object sender, RoutedEventArgs e)
    {
        new SettingsWindow { Owner = Window.GetWindow(this) }.ShowDialog();
        e.Handled = true;
    }
}

using System.Windows;
using System.Windows.Input;

namespace Kdock.App;

public partial class SettingsWindow : Window
{
    public SettingsWindow()
    {
        InitializeComponent();
        // Never taller than the screen: the content scrolls instead, so the Updates card at the bottom stays reachable.
        MaxHeight = System.Windows.SystemParameters.WorkArea.Height - 16;
        WindowSkin.Apply(this);
        DarkRadio.IsChecked = !AppSettings.Current.Theme.Equals("Light", System.StringComparison.OrdinalIgnoreCase);
        LightRadio.IsChecked = !DarkRadio.IsChecked;
        StartupCheck.IsChecked = AppSettings.Current.RunAtStartup;
        GpuCheck.IsChecked = AppSettings.Current.RemoteScreenUsesGpu;
        AdminCheck.IsChecked = AppSettings.Current.RunAsAdministrator;
        AdminStatusText.Text = AdminMode.IsElevated()
            ? "Lookit is running as administrator now."
            : "Lookit is running as a normal user now.";
    }

    private void AdminChanged(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded)
            return;
        bool on = AdminCheck.IsChecked == true;
        bool elevated = AdminMode.IsElevated();
        AppSettings.Current.RunAsAdministrator = on;
        AppSettings.Current.Save();
        if (on && !elevated)
        {
            // Saved first, so the new copy starts with the setting on. Windows asks the user here.
            AdminMode.RelaunchResult result = AdminMode.RelaunchElevated(App.StartArgs);
            if (result == AdminMode.RelaunchResult.Started)
            {
                System.Windows.Application.Current.Shutdown();
                return;
            }
            AppSettings.Current.RunAsAdministrator = false;
            AppSettings.Current.Save();
            AdminCheck.IsChecked = false; // Unchecked fires AdminChanged again; it only saves the same false
            ShowAdminNote(result == AdminMode.RelaunchResult.Declined
                ? "Windows did not allow it, so Lookit stays as it is."
                : "Lookit could not restart as administrator.");
            return;
        }
        // Start at sign-in changes with it: task when both are on, the ordinary entry otherwise.
        if (AppSettings.Current.RunAtStartup)
            StartupLaunch.Apply(true, on, elevated);
        ShowAdminNote(!on && elevated ? "Takes effect next time Lookit starts." : null);
    }

    private void ShowAdminNote(string? text)
    {
        AdminNoteText.Text = text ?? "";
        AdminNoteText.Visibility = string.IsNullOrEmpty(text) ? Visibility.Collapsed : Visibility.Visible;
    }

    private void GpuChanged(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded)
            return;
        AppSettings.Current.RemoteScreenUsesGpu = GpuCheck.IsChecked == true;
        AppSettings.Current.Save();
    }

    private void StartupChanged(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded)
            return;
        bool on = StartupCheck.IsChecked == true;
        AppSettings.Current.RunAtStartup = on;
        StartupLaunch.Apply(on, AppSettings.Current.RunAsAdministrator, AdminMode.IsElevated());
        AppSettings.Current.Save();
    }

    private void HeaderDrag(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed)
            return;
        if (e.OriginalSource is System.Windows.DependencyObject source)
        {
            while (source != null)
            {
                if (source is System.Windows.Controls.Button)
                    return;
                source = System.Windows.Media.VisualTreeHelper.GetParent(source);
            }
        }
        DragMove();
    }

    private void ThemeChanged(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded)
            return;
        AppSettings.Current.Theme = LightRadio.IsChecked == true ? "Light" : "Dark";
        AppSettings.Current.ApplyTheme();
        AppSettings.Current.Save();
    }

    private void CloseClick(object sender, RoutedEventArgs e) => Close();
}

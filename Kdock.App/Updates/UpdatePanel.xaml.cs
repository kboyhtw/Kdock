using System.Windows;
using UserControl = System.Windows.Controls.UserControl;

namespace Kdock.App.Updates;

/// <summary>The Updates card in Settings: the ready version with its notes, Install now and Later; otherwise the status and Check now.</summary>
public partial class UpdatePanel : UserControl
{
    private bool _installing;

    public UpdatePanel()
    {
        InitializeComponent();
        SectionText.Text = UpdateWords.Section;
        InstallButton.Content = UpdateWords.InstallNow;
        LaterButton.Content = UpdateWords.Later;
        CheckButton.Content = UpdateWords.CheckNow;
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
        if (updates == null)
        {
            Visibility = Visibility.Collapsed;
            return;
        }

        var ready = updates.Ready;
        OfferPanel.Visibility = ready != null ? Visibility.Visible : Visibility.Collapsed;
        if (ready != null)
        {
            ReadyTitle.Text = UpdateWords.ReadyTitle(ready);
            NotesText.Text = UpdateWords.Notes(ready);
        }
        LaterButton.Visibility = updates.HasOffer ? Visibility.Visible : Visibility.Collapsed;
        InstallButton.IsEnabled = !_installing;
        CheckButton.IsEnabled = !updates.IsChecking && !_installing;
        StatusText.Text = _installing ? UpdateWords.Installing : UpdateWords.Status(updates);
    }

    private async void CheckClick(object sender, RoutedEventArgs e)
    {
        ProblemText.Visibility = Visibility.Collapsed;
        if (App.Updates != null)
            await App.Updates.CheckNowAsync();
    }

    private void LaterClick(object sender, RoutedEventArgs e)
    {
        App.Updates?.Later();
        Window.GetWindow(this)?.Close();
    }

    private async void InstallClick(object sender, RoutedEventArgs e)
    {
        LookitUpdates? updates = App.Updates;
        if (updates == null || _installing)
            return;
        _installing = true;
        ProblemText.Visibility = Visibility.Collapsed;
        Show();
        InstallResult result = await Task.Run(updates.Install); // hashes the exe twice; keep the window responsive
        if (result == InstallResult.Started)
        {
            System.Windows.Application.Current.Shutdown();
            return;
        }
        _installing = false;
        ProblemText.Text = UpdateWords.InstallProblem(result);
        ProblemText.Visibility = Visibility.Visible;
        Show();
    }
}

using System;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using Kdock.App.Access;

namespace Kdock.App;

public partial class PeopleWindow
{
    private PersonRecord? _failedPerson;
    private DispatcherTimer? _copiedTimer;

    /// <summary>Refreshes the list order and filter, and shows the empty message when nothing is there.</summary>
    private void RefreshList()
    {
        _peopleView?.Refresh();
        UpdateEmpty();
    }

    private void UpdateEmpty()
    {
        if (EmptyText == null)
            return;
        bool any = _viewModel.People.Count > 0;
        bool shown = PeopleList.Items.Count > 0;
        if (shown)
        {
            EmptyText.Visibility = Visibility.Collapsed;
            return;
        }
        EmptyText.Text = any
            ? "No device matches what you typed. Clear the search to see them all."
            : "No devices yet.\nType a 10-digit ID above and press Connect. Devices you connect to are saved here.";
        EmptyText.Visibility = Visibility.Visible;
    }

    private void CopyIdClick(object sender, RoutedEventArgs e)
    {
        try
        {
            System.Windows.Clipboard.SetText(App.State.DeskId);
        }
        catch (Exception)
        {
            return;
        }
        if (sender is not System.Windows.Controls.Button button)
            return;
        button.Content = "Copied";
        _copiedTimer?.Stop();
        _copiedTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1.5) };
        _copiedTimer.Tick += (_, _) =>
        {
            _copiedTimer?.Stop();
            button.Content = "Copy ID";
        };
        _copiedTimer.Start();
    }

    protected override void OnPreviewKeyDown(System.Windows.Input.KeyEventArgs e)
    {
        base.OnPreviewKeyDown(e);
        if (e.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control)
        {
            e.Handled = true;
            SearchBox.Focus();
            SearchBox.SelectAll();
        }
        else if (e.Key == Key.Escape && !e.Handled)
        {
            if (EndingBanner.Visibility == Visibility.Visible)
                HideEnding();
            else if (SearchBox.Text.Length > 0)
                SearchBox.Clear();
            else
                Close();
            e.Handled = true;
        }
    }

    private void DetailsClick(object sender, RoutedEventArgs e)
    {
        PersonRecord? person = _activePerson ?? PeopleList.SelectedItem as PersonRecord;
        if (person == null)
            return;
        OpenDetails(person);
    }

    private void OpenDetails(PersonRecord person)
    {
        DeviceDetailsWindow details = new(this, person, () => { ReloadPeople(); ConversationChanged(); }, RemovePersonNow);
        details.ShowDialog();
        ReloadPeople();
    }

    private void HistoryClick(object sender, RoutedEventArgs e) => HistoryWindow.Show(this);

    private void RemovePersonNow(PersonRecord person)
    {
        App.Sessions.Get(person.DeskId).DeleteHistory(person.DeskId);
        if (person.Key.Length > 0)
            App.Access.Remove(person.Key);
        else
            _viewModel.Store.Remove(person.DeskId);
        _viewModel.People.Remove(person);
        if (_activePerson == person)
            _activePerson = null;
        ReloadPeople();
        if (PeopleList.SelectedItem == null)
            ConversationPane.Visibility = Visibility.Collapsed;
    }

    // ---------------- clear endings ----------------

    private void ShowFailure(PersonRecord? person, Exception ex)
    {
        ShowEnding(person, CallEnding.From(ex, person?.DisplayName ?? "That device"));
    }

    private void ShowEnding(PersonRecord? person, CallEnding ending)
    {
        _failedPerson = person;
        EndingTitle.Text = ending.Title;
        EndingText.Text = ending.Text;
        EndingNext.Text = ending.NextStep;
        EndingRetry.Visibility = ending.CanRetry && person != null ? Visibility.Visible : Visibility.Collapsed;
        EndingBanner.Visibility = Visibility.Visible;
        ConversationStatus.Text = ending.Title;
    }

    private void HideEnding()
    {
        EndingBanner.Visibility = Visibility.Collapsed;
        _failedPerson = null;
    }

    private async void EndingRetryClick(object sender, RoutedEventArgs e)
    {
        PersonRecord? person = _failedPerson;
        HideEnding();
        if (person == null)
            return;
        try
        {
            await ConnectPersonAsync(person);
        }
        catch (Exception ex)
        {
            ShowFailure(person, ex);
        }
    }

    private void EndingDismissClick(object sender, RoutedEventArgs e) => HideEnding();
}

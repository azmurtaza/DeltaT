using System.Windows;
using DeltaT.App.Services;
using DeltaT.Core.Storage;

namespace DeltaT.App.Views;

public partial class StudyWindow : Window
{
    private readonly StudyService _study;
    private StudyState? _draft;
    private bool _busy;
    internal bool RemindersDisabled
    {
        get => StopReminders.IsChecked == true;
        set => StopReminders.IsChecked = value;
    }

    internal StudyWindow(StudyService study, StudyState? simulatedState = null, bool previewDemo = false)
    {
        InitializeComponent();
        _study = study;
        if (App.IsSimulated && simulatedState is not null)
        {
            ShowState(simulatedState);
            return;
        }
        if (App.IsSimulated && previewDemo)
        {
            Preview.Text = study.Preview(study.Draft()) ?? "";
            Send.IsEnabled = Preview.Text.Length > 0;
            Status.Text = "Simulated preview. Nothing will be sent.";
            return;
        }
        if (!StudyService.Configured || App.IsSimulated)
        {
            Status.Text = "Study unavailable in this build. Nothing is sent.";
            return;
        }
        Closing += (_, e) => e.Cancel = _busy;
        Loaded += async (_, _) =>
        {
            if (_study.State is { } state) { ShowState(state); return; }
            await PreparePreviewAsync();
        };
    }

    private async Task PreparePreviewAsync()
    {
        RefreshPreview.Visibility = Visibility.Collapsed;
        Status.Text = "Preparing a local preview. Nothing sent.";
        try
        {
            var draft = _study.Draft();
            string? body = await Task.Run(() => _study.Preview(draft));
            if (!IsVisible) return;
            _draft = draft;
            Preview.Text = body ?? "";
            Send.IsEnabled = Preview.Text.Length > 0;
            Status.Text = Send.IsEnabled
                ? "Review your first report below. Sharing is optional."
                : "No report yet. After a minute plugged in with power and ambient readings, refresh here or open Settings > Community > Thermal Study.";
        }
        catch { Status.Text = "Could not prepare the report. Nothing was sent."; }
        if (!Send.IsEnabled) RefreshPreview.Visibility = Visibility.Visible;
    }

    private async void OnRefresh(object sender, RoutedEventArgs e) => await PreparePreviewAsync();

    private void ShowState(StudyState s)
    {
        Dismiss.Content = "CLOSE";
        Dismiss.Style = (Style)FindResource("Button.Primary");
        Send.Visibility = Visibility.Collapsed;
        ReminderRow.Visibility = Visibility.Collapsed;
        SharingOptions.Visibility = s.Pending ? Visibility.Visible : Visibility.Collapsed;
        Withdraw.Visibility = Visibility.Collapsed;
        Confirmation.Visibility = Visibility.Collapsed;
        Preview.Text = $"Study ID  {s.Id:N}";
        Status.Text = s.Pending
            ? (s.Phase == "first" ? "First report unconfirmed. Retry" : "First report received. Follow-up") +
              $" due {DateTimeOffset.FromUnixTimeSeconds(s.Next).LocalDateTime:g}."
            : $"Study status: {s.Phase}. No more reports scheduled.";
    }

    private void OnDismiss(object sender, RoutedEventArgs e) => Close();

    private void OnSharingOptions(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        if (Confirmation.Visibility == Visibility.Visible)
        {
            Confirmation.Visibility = Visibility.Collapsed;
            return;
        }
        Withdraw.Visibility = Withdraw.Visibility == Visibility.Visible
            ? Visibility.Collapsed : Visibility.Visible;
    }

    private void OnWithdraw(object sender, RoutedEventArgs e)
    {
        Confirmation.Visibility = Visibility.Visible;
        Withdraw.Visibility = Visibility.Collapsed;
        Dismiss.Focus();
    }

    private async void OnStudyAction(object sender, RoutedEventArgs e)
    {
        if (_busy || App.IsSimulated) return;
        bool withdrawing = ReferenceEquals(sender, ConfirmWithdraw);
        if (withdrawing && _study.State?.Pending != true) return;
        if (!withdrawing && (_study.State != null || _draft == null)) return;
        _busy = true;
        Send.IsEnabled = ConfirmWithdraw.IsEnabled = Dismiss.IsEnabled = SharingOptions.IsEnabled = false;
        try
        {
            if (withdrawing)
                await Task.Run(_study.CancelAsync);
            else if (_draft is { } draft)
            {
                Status.Text = "Sending the first report...";
                var body = Preview.Text;
                await Task.Run(() => _study.AgreeAsync(draft, body));
            }
            if (_study.State is { } state) ShowState(state);
        }
        catch
        {
            Status.Text = "Could not confirm the change. Check the study status in Settings.";
        }
        finally
        {
            Send.IsEnabled = _study.State == null && _draft != null && Preview.Text.Length > 0;
            ConfirmWithdraw.IsEnabled = Dismiss.IsEnabled = SharingOptions.IsEnabled = true;
            _busy = false;
            Dismiss.Focus();
        }
    }
}

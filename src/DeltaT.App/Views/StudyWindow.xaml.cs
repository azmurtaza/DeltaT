using System.Windows;
using System.Windows.Controls;
using DeltaT.App.Services;
using DeltaT.Core.Storage;

namespace DeltaT.App.Views;

public partial class StudyWindow : Window
{
    private readonly StudyService _study;
    private readonly bool _manageReports;
    private StudyState? _draft;
    private bool _busy;
    internal bool RemindersDisabled
    {
        get => StopReminders.IsChecked == true;
        set => StopReminders.IsChecked = value;
    }

    internal StudyWindow(StudyService study, StudyState? simulatedState = null, bool previewDemo = false,
        bool fromSettings = false)
    {
        InitializeComponent();
        _study = study;
        // Only a separate visit to Settings can manage an existing enrollment.
        _manageReports = fromSettings && (App.IsSimulated ? simulatedState : study.State) is { Pending: true };
        StopReminders.Checked += (_, _) => UpdateReminderText();
        StopReminders.Unchecked += (_, _) => UpdateReminderText();
        if (App.IsSimulated && simulatedState is not null)
        {
            ShowState(simulatedState);
            return;
        }
        if (App.IsSimulated && previewDemo)
        {
            Preview.Text = study.Preview(study.Draft()) ?? "";
            ViewReport.IsEnabled = Send.IsEnabled = Preview.Text.Length > 0;
            UpdateReminderText();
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

    private void UpdateReminderText()
    {
        if (Send.IsEnabled)
            Status.Text = RemindersDisabled ? "You can still join later in Settings > Community."
                : "If you skip, we'll ask again in 30 days.";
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
            ViewReport.IsEnabled = Send.IsEnabled = Preview.Text.Length > 0;
            if (Send.IsEnabled) UpdateReminderText();
            else Status.Text = "No report yet. After a minute plugged in with power and ambient readings, refresh here or open Settings > Community > Thermal Study.";
        }
        catch { Status.Text = "Could not prepare the report. Nothing was sent."; }
        if (!Send.IsEnabled) RefreshPreview.Visibility = Visibility.Visible;
    }

    private async void OnRefresh(object sender, RoutedEventArgs e) => await PreparePreviewAsync();

    private void ShowState(StudyState s)
    {
        Dismiss.Content = "CLOSE";
        DockPanel.SetDock(Dismiss, Dock.Right);
        Dismiss.Style = (Style)FindResource("Button.Primary");
        Send.Visibility = Invitation.Visibility = ReminderRow.Visibility = Preview.Visibility = Visibility.Collapsed;
        Withdraw.Content = s.Phase == "first" ? "Cancel reports" : "Cancel follow-up";
        Withdraw.Visibility = _manageReports && s.Pending ? Visibility.Visible : Visibility.Collapsed;
        Confirmation.Visibility = Visibility.Collapsed;
        StudyId.Text = $"Study ID   {s.Id:N}";
        StudyId.Visibility = Visibility.Visible;
        var next = DateTimeOffset.FromUnixTimeSeconds(s.Next).LocalDateTime;
        (Heading.Text, Status.Text) = s.Phase switch
        {
            "first" => ("Waiting to send your first report", $"DeltaT will try again on {next:f}."),
            "second" => ("Thank you for sharing your readings",
                $"Your first report arrived. DeltaT will send one follow-up on {next:f}, then stop."),
            "complete" => ("Thank you for completing the study", "Both reports arrived. No more reports are scheduled."),
            "cancelled" => ("Sharing cancelled", "DeltaT will send no further reports."),
            "no data" => ("No readings available", "There were no eligible readings to send. The study has ended."),
            _ => ("The study has ended", "DeltaT could not confirm delivery. No more reports are scheduled.")
        };
        if (s.Pending && !_manageReports)
            Status.Text += "\nManage your reports in Settings > Community > Thermal Study.";
    }

    private void OnPreview(object sender, RoutedEventArgs e)
    {
        bool show = Preview.Visibility != Visibility.Visible;
        Preview.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        ViewReport.Content = show ? "Hide report" : "Preview my report";
    }

    private void OnDismiss(object sender, RoutedEventArgs e) => Close();

    private void OnKeep(object sender, RoutedEventArgs e)
    {
        Confirmation.Visibility = Visibility.Collapsed;
        Withdraw.Visibility = Visibility.Visible;
        Dismiss.Focus();
    }

    private void OnWithdraw(object sender, RoutedEventArgs e)
    {
        if (!_manageReports) return;
        Confirmation.Visibility = Visibility.Visible;
        Withdraw.Visibility = Visibility.Collapsed;
        Keep.Focus();
    }

    private async void OnStudyAction(object sender, RoutedEventArgs e)
    {
        if (_busy || App.IsSimulated) return;
        bool withdrawing = ReferenceEquals(sender, ConfirmWithdraw);
        if (withdrawing && (!_manageReports || _study.State?.Pending != true)) return;
        if (!withdrawing && (_study.State != null || _draft == null)) return;
        _busy = true;
        Send.IsEnabled = ConfirmWithdraw.IsEnabled = Dismiss.IsEnabled = Keep.IsEnabled = false;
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
            ConfirmWithdraw.IsEnabled = Dismiss.IsEnabled = Keep.IsEnabled = true;
            _busy = false;
            Dismiss.Focus();
        }
    }
}

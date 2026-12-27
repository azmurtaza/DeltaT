using System.Windows;
using DeltaT.App.Services;
using DeltaT.Core.Storage;

namespace DeltaT.App.Views;

public partial class StudyWindow : Window
{
    private readonly StudyService _study;
    private StudyState? _draft;
    private bool _busy;

    internal StudyWindow(StudyService study)
    {
        InitializeComponent();
        _study = study;
        if (!StudyService.Configured || App.IsSimulated)
        {
            Status.Text = "Study unavailable in this build. Nothing is sent.";
            return;
        }
        Closing += (_, e) => e.Cancel = _busy;
        Loaded += async (_, _) =>
        {
            if (_study.State != null) { ShowState(); return; }
            Status.Text = "Preparing a local preview. Nothing sent.";
            try
            {
                _draft = study.Draft();
                Preview.Text = await Task.Run(() => study.Preview(_draft)) ?? "";
                Send.IsEnabled = Preview.Text.Length > 0;
                Status.Text = Send.IsEnabled
                    ? "Optional. Agree sends this report now and one more in 30 days."
                    : "No eligible history yet. Try again after plugged-in use with power and ambient readings.";
            }
            catch { Status.Text = "Could not prepare the report. Nothing was sent."; }
        };
    }

    private void ShowState()
    {
        if (_study.State is not { } s) return;
        Cancel.Content = "CLOSE";
        Send.Content = "CANCEL SHARING";
        Send.IsEnabled = s.Pending;
        Preview.Text = $"Study ID  {s.Id:N}";
        Status.Text = s.Pending
            ? (s.Phase == "first" ? "First report unconfirmed. Retry" : "First report received. Follow-up") +
              $" due {DateTimeOffset.FromUnixTimeSeconds(s.Next).LocalDateTime:g}."
            : $"Study status: {s.Phase}. No more reports scheduled.";
    }

    private async void OnSend(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        _busy = true;
        Send.IsEnabled = Cancel.IsEnabled = false;
        try
        {
            if (_study.State == null && _draft != null)
            {
                Status.Text = "Sending the first report...";
                var body = Preview.Text;
                await Task.Run(() => _study.AgreeAsync(_draft, body));
            }
            else await Task.Run(_study.CancelAsync);
            ShowState();
        }
        catch
        {
            Status.Text = "Could not confirm the change. Check the study status in Settings.";
            Send.IsEnabled = _study.State?.Pending == true;
        }
        finally { Cancel.IsEnabled = true; _busy = false; }
    }
}

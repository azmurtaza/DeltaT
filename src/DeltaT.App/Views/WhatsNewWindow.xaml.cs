using System.Windows;
using DeltaT.Core.Updates;

namespace DeltaT.App.Views;

public partial class WhatsNewWindow : Window
{
    public WhatsNewWindow(WhatsNewRelease release)
    {
        InitializeComponent();
        DataContext = release;
        Version v = release.Version;
        if (v == new Version(2, 6, 5)) Secondary.Content = "THERMAL STUDY";
        TitleText.Text = $"What's new in v{v.Major}.{v.Minor}.{Math.Max(0, v.Build)}";
        IntroText.Text = release.Intro;
    }

    private void OnCloseChrome(object sender, RoutedEventArgs e) => Close();

    private void OnRequestFeature(object sender, RoutedEventArgs e)
    {
        if (DataContext is WhatsNewRelease release && release.Version == new Version(2, 6, 5))
        {
            ((App)Application.Current).ReviewStudy(this);
            return;
        }
        Close();
        App.OpenIssues();
    }
}

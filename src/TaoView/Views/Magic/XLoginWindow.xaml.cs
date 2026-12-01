using System.Diagnostics;
using System.Windows;
using System.Windows.Input;
using TaoView.Native;

namespace TaoView.Views.Magic;

public partial class XLoginWindow : Window
{
    private readonly Action<string?> _onFinished;
    private bool _finished;

    public XLoginWindow(string profileDir, Action<string?> onFinished)
    {
        _ = profileDir;
        _onFinished = onFinished;
        InitializeComponent();
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        DwmGlassHelper.ApplyWin11DarkMode(DwmGlassHelper.GetHwnd(this), true);
    }

    protected override void OnClosed(EventArgs e)
    {
        if (!_finished)
        {
            _finished = true;
            _onFinished(null);
        }
        base.OnClosed(e);
    }

    private void OpenBrowser_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo("https://x.com/home") { UseShellExecute = true });
        }
        catch { }

        if (!_finished)
        {
            _finished = true;
            _onFinished(null);
        }
        Close();
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed) DragMove();
    }
}

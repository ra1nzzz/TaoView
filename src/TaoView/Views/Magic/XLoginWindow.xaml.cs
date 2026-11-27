using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;
using TaoView.Native;
using TaoView.Services.Magic;

namespace TaoView.Views.Magic;

public partial class XLoginWindow : Window
{
    private readonly string _profileDir;
    private readonly Action<string?> _onFinished;
    private readonly DispatcherTimer _homeCheckTimer;
    private bool _finished;
    private bool _disposed;

    public XLoginWindow(string profileDir, Action<string?> onFinished)
    {
        _profileDir = profileDir;
        _onFinished = onFinished;
        InitializeComponent();

        _homeCheckTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _homeCheckTimer.Tick += async (_, _) => await TryAutoCaptureIfLoggedInAsync();

        Loaded += XLoginWindow_Loaded;
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        DwmGlassHelper.ApplyWin11DarkMode(DwmGlassHelper.GetHwnd(this), true);
    }

    protected override void OnClosed(EventArgs e)
    {
        _disposed = true;
        _homeCheckTimer.Stop();
        try { XWebView.Dispose(); } catch { }
        if (!_finished)
        {
            _finished = true;
            _onFinished(null);
        }
        base.OnClosed(e);
    }

    private async void XLoginWindow_Loaded(object sender, RoutedEventArgs e)
    {
        try
        {
            Directory.CreateDirectory(_profileDir);
            var env = await CoreWebView2Environment.CreateAsync(userDataFolder: _profileDir);
            await XWebView.EnsureCoreWebView2Async(env);
            XWebView.CoreWebView2.Navigate("https://x.com/home");
            _homeCheckTimer.Start();
        }
        catch
        {
            StatusTitle.Text = "WebView2 初始化失败，请检查系统 Edge WebView2 运行时";
        }
    }

    private async Task TryAutoCaptureIfLoggedInAsync()
    {
        if (_disposed || _finished || XWebView.CoreWebView2 is null) return;
        try
        {
            string url = XWebView.CoreWebView2.Source ?? string.Empty;
            if (!url.Contains("x.com/home", StringComparison.OrdinalIgnoreCase)) return;

            string raw = await XWebView.CoreWebView2.ExecuteScriptAsync(MagicXTimelineBroker.ExtractTweetsScript);
            var parsed = MagicXTimelineBroker.ParseExtractedTweetsJson(raw, "x");
            if (parsed.LoggedIn && parsed.Items.Length >= 3)
            {
                StatusTitle.Text = $"已检测到登录态，已同步 {parsed.Items.Length} 条动态";
                _homeCheckTimer.Stop();
                _finished = true;
                _onFinished(raw);
                await Task.Delay(500);
                if (!_disposed) Close();
            }
        }
        catch { }
    }

    private async void SyncAndClose_Click(object sender, RoutedEventArgs e)
    {
        if (_finished) return;
        string? raw = null;
        try
        {
            if (XWebView.CoreWebView2 is not null)
            {
                raw = await XWebView.CoreWebView2.ExecuteScriptAsync(MagicXTimelineBroker.ExtractTweetsScript);
            }
        }
        catch { }
        _finished = true;
        _onFinished(raw);
        Close();
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed) DragMove();
    }
}

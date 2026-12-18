using System.Windows;
using System.Windows.Threading;
using TaoView.Controls.Motion;
using TaoView.Services;
using Button = System.Windows.Controls.Button;

namespace TaoView.Views;

/// <summary>
/// Window-level notice strip for the settings center: one consistent place where a failed action
/// states its reason, instead of a bare "失败" label on the button.
/// </summary>
public partial class SettingsWindow
{
    private DispatcherTimer? _noticeTimer;
    private int _noticeGeneration;
    private bool _isNoticeExiting;

    private void ShowNotice(string message, bool isWarning = true, int holdMs = 6000)
    {
        _noticeGeneration++;
        SettingsNoticeText.Text = message;
        SettingsNoticeBanner.Background = isWarning ? AmberBadgeBg : InfoBannerBg;
        SettingsNoticeBanner.BorderBrush = isWarning ? AmberBannerBorder : InfoBannerBorder;
        System.Windows.Automation.AutomationProperties.SetName(SettingsNoticeBanner, message);

        bool shouldAnimateEnter = SettingsNoticeBanner.Visibility != Visibility.Visible || _isNoticeExiting;
        _isNoticeExiting = false;
        SettingsNoticeBanner.Visibility = Visibility.Visible;
        if (shouldAnimateEnter) TaoMotion.PlayEnter(SettingsNoticeBanner, fromOffsetX: 0, fromOffsetY: 6, duration: TaoDuration.Snappy);

        _noticeTimer ??= CreateNoticeTimer();
        _noticeTimer.Stop();
        _noticeTimer.Interval = TimeSpan.FromMilliseconds(Math.Clamp(holdMs, 2000, 15000));
        _noticeTimer.Start();
    }

    private DispatcherTimer CreateNoticeTimer()
    {
        var timer = new DispatcherTimer();
        timer.Tick += (_, _) => HideNotice();
        return timer;
    }

    private void HideNotice()
    {
        _noticeTimer?.Stop();
        if (SettingsNoticeBanner.Visibility != Visibility.Visible) return;
        int closingGen = _noticeGeneration;
        _isNoticeExiting = true;
        TaoMotion.PlayExit(SettingsNoticeBanner, () =>
        {
            if (closingGen != _noticeGeneration) return;
            _isNoticeExiting = false;
            SettingsNoticeBanner.Visibility = Visibility.Collapsed;
        }, toOffsetY: 4, toScale: 1.0);
    }

    private void SettingsNoticeDismiss_Click(object sender, RoutedEventArgs e) => HideNotice();

    /// <summary>Shakes and flashes the triggering button, then states why the action failed.</summary>
    private void ReportFailure(Button button, string label, Exception? ex = null, string? reason = null)
    {
        TaoMotion.ShakeHorizontal(button);
        TaoMotion.FlashButtonFeedback(button, label);
        ShowNotice(reason is not null ? TaoErrorText.Compose(label, reason) : TaoErrorText.Compose(label, ex));
    }

    // ---- Instant-apply notes sync config (F10): repo / branch / path commit on focus loss or Enter.
    // The custom-proxy security gate (R02) still requires the explicit "确认镜像" button.

    private void NotesConfigField_AutoSave(object sender, System.Windows.Input.KeyboardFocusChangedEventArgs e)
        => CommitNotesConfigFromFields(clearFocus: false);

    private void NotesConfigField_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key != System.Windows.Input.Key.Enter) return;
        e.Handled = true;
        CommitNotesConfigFromFields(clearFocus: true);
    }

    private void CommitNotesConfigFromFields(bool clearFocus)
    {
        if (_isBinding || !IsLoaded) return;
        TryCommitNotesSyncConfig(feedbackButton: null, showSuccessBanner: false, allowActivateCustomProxy: false);
        if (clearFocus) System.Windows.Input.Keyboard.ClearFocus();
    }

    private void UpdateMotionLevelHints(string? rawLevel)
    {
        const string defaultHint = "精简保留交互弹簧与快速淡入淡出，停止持续循环的氛围动画；关闭后全部硬切为 75ms 微淡入";
        string level = string.IsNullOrWhiteSpace(rawLevel) ? "auto" : rawLevel.Trim().ToLowerInvariant();
        var mutedBrush = (System.Windows.Media.Brush)FindResource("TaoTextMutedBrush");
        var warningBrush = (System.Windows.Media.Brush)FindResource("TaoWarningBrush");

        if (level == "auto" && !SystemParameters.ClientAreaAnimation)
        {
            LblMotionLevelHint.Text = "当前 Windows 系统已关闭动画效果，跟随系统模式下已停用 Dock 悬停放大/弹跳与窗口收放动画；切换为「完整」或「精简」可立即开启。";
            LblMotionLevelHint.Foreground = warningBrush;
            LblDockMotionSuppressedHint.Text = "提示：Windows 系统动画当前处于关闭状态，且「常规 → 界面动效」为跟随系统，Dock 悬停放大/弹跳/自动隐藏动画已暂停。切换为「完整」即可恢复。";
            LblDockMotionSuppressedHint.Visibility = Visibility.Visible;
        }
        else if (level == "off")
        {
            LblMotionLevelHint.Text = defaultHint;
            LblMotionLevelHint.Foreground = mutedBrush;
            LblDockMotionSuppressedHint.Text = "提示：当前「常规 → 界面动效」已设为关闭，Dock 悬停放大/弹跳/自动隐藏动画已停用。";
            LblDockMotionSuppressedHint.Visibility = Visibility.Visible;
        }
        else
        {
            LblMotionLevelHint.Text = defaultHint;
            LblMotionLevelHint.Foreground = mutedBrush;
            LblDockMotionSuppressedHint.Visibility = Visibility.Collapsed;
        }
    }
}

using System.Windows;
using System.Windows.Controls;
using TaoView.Controls.Motion;
using TaoView.Models;
using TaoView.Services;
using Button = System.Windows.Controls.Button;
using CheckBox = System.Windows.Controls.CheckBox;
using Orientation = System.Windows.Controls.Orientation;
using VerticalAlignment = System.Windows.VerticalAlignment;

namespace TaoView.Views;

/// <summary>
/// Native local AI quota settings tab bindings and provider list builder.
/// </summary>
public partial class SettingsWindow
{
    private void BindAiQuotaSection(TaoViewConfig cfg)
    {
        ChkAiQuotaEnabled.IsChecked = cfg.AiQuota.Enabled;
        ChkAiQuotaTopBar.IsChecked = cfg.TopBar.ShowAiQuota;
        SelectComboByTag(CmbAiQuotaDisplayMode, cfg.AiQuota.DisplayMode);
        SelectComboByTag(CmbAiQuotaPollInterval, cfg.AiQuota.PollIntervalSeconds.ToString());
        RebuildAiQuotaProvidersList(cfg);
    }

    private void RebuildAiQuotaProvidersList(TaoViewConfig cfg)
    {
        AiQuotaProvidersPanel.Children.Clear();
        var enabledSet = new HashSet<string>(cfg.AiQuota.EnabledProviders ?? new List<string>(), StringComparer.OrdinalIgnoreCase);

        foreach (var desc in _services.AiQuota.SupportedProviders)
        {
            var probe = _services.AiQuota.ProbeProviderAuth(desc.Id);
            bool isOn = enabledSet.Contains(desc.Id);
            bool hasDpapi = _services.AiQuota.HasProviderApiKey(desc.Id);

            var card = new Border
            {
                Background = RowBg,
                BorderBrush = isOn ? InfoBannerBorder : RowBorder,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(12, 10, 12, 10),
                Margin = new Thickness(0, 0, 0, 8)
            };

            var stack = new StackPanel();
            var top = new DockPanel();

            var right = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            var testBtn = new Button
            {
                Content = "测试",
                Style = (Style)FindResource("TaoGlassButtonStyle"),
                Padding = new Thickness(9, 4, 9, 4),
                FontSize = TaoTokens.TypeCaption,
                Margin = new Thickness(0, 0, 6, 0)
            };
            var dashBtn = new Button
            {
                Content = "官网 ↗",
                Style = (Style)FindResource("TaoGlassButtonStyle"),
                Padding = new Thickness(9, 4, 9, 4),
                FontSize = TaoTokens.TypeCaption,
                Margin = new Thickness(0, 0, 8, 0),
                ToolTip = desc.DashboardUrl
            };
            string pid = desc.Id;
            dashBtn.Click += (_, _) => _services.AiQuota.OpenProviderDashboard(pid);

            var toggle = new CheckBox
            {
                IsChecked = isOn,
                Style = (Style)FindResource("TaoToggleSwitchStyle")
            };
            toggle.Click += (_, _) =>
            {
                bool check = toggle.IsChecked == true;
                _services.Config.Update(c =>
                {
                    c.AiQuota ??= new AiQuotaSettings();
                    c.AiQuota.EnabledProviders.RemoveAll(x => x.Equals(pid, StringComparison.OrdinalIgnoreCase));
                    if (check) c.AiQuota.EnabledProviders.Add(pid);
                });
                if (check && _services.AiQuota.IsActive) _services.AiQuota.RefreshNow(force: true);
            };

            right.Children.Add(testBtn);
            right.Children.Add(dashBtn);
            right.Children.Add(toggle);
            DockPanel.SetDock(right, Dock.Right);
            top.Children.Add(right);

            var titleStack = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            titleStack.Children.Add(new TextBlock { Text = desc.Name, FontSize = TaoTokens.TypeBody, FontWeight = FontWeights.SemiBold, Foreground = TextPrimary, VerticalAlignment = VerticalAlignment.Center });

            string srcLabel = probe.Source switch
            {
                NativeAiAuthSource.CliFile => "本机 CLI",
                NativeAiAuthSource.Env => $"环境变量 ({probe.EnvVarHint})",
                NativeAiAuthSource.Dpapi => "加密密钥",
                _ => probe.CliInstalled ? "已装 CLI 未登录" : "未配置"
            };
            titleStack.Children.Add(new Border
            {
                Background = probe.HasCredential ? MintBadgeBg : MutedBadgeBg,
                CornerRadius = new CornerRadius(TaoTokens.RadiusChip),
                Padding = new Thickness(6, 1.5, 6, 1.5),
                Margin = new Thickness(8, 0, 0, 0),
                Child = new TextBlock { Text = srcLabel, FontSize = TaoTokens.TypeMicro, Foreground = probe.HasCredential ? MintTextBrush : TextMuted }
            });
            if (!string.IsNullOrWhiteSpace(probe.MaskedAccount))
            {
                titleStack.Children.Add(new TextBlock { Text = probe.MaskedAccount, FontSize = TaoTokens.TypeMicro, Foreground = TextMuted, Margin = new Thickness(6, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center });
            }
            top.Children.Add(titleStack);
            stack.Children.Add(top);

            var statusTb = new TextBlock { Text = string.Empty, FontSize = TaoTokens.TypeMicro, Foreground = TextMuted, Margin = new Thickness(0, 4, 0, 0), Visibility = Visibility.Collapsed };
            testBtn.Click += async (_, _) =>
            {
                testBtn.IsEnabled = false;
                statusTb.Visibility = Visibility.Visible;
                statusTb.Foreground = TextMuted;
                statusTb.Text = "正在测试连接…";
                try
                {
                    var (ok, summary) = await _services.AiQuota.TestProviderConnectionAsync(pid);
                    statusTb.Foreground = ok ? MintTextBrush : AmberTextBrush;
                    statusTb.Text = summary;
                }
                finally
                {
                    testBtn.IsEnabled = true;
                }
            };

            var keyRow = new DockPanel { Margin = new Thickness(0, 7, 0, 0) };
            var keyActions = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(6, 0, 0, 0) };
            var pwd = new PasswordBox
            {
                Style = (Style)FindResource("TaoGlassPasswordBoxStyle"),
                ToolTip = hasDpapi ? "密钥已在本机加密保存，输入新密钥可覆盖" : $"可选：输入 {desc.EnvVarHint}（仅在本机加密保存）"
            };
            var saveKeyBtn = new Button { Content = "保存", Style = (Style)FindResource("TaoGlassButtonStyle"), Padding = new Thickness(9, 4, 9, 4), FontSize = TaoTokens.TypeCaption };
            var clearKeyBtn = new Button { Content = "清除", Style = (Style)FindResource("TaoGlassButtonStyle"), Padding = new Thickness(8, 4, 8, 4), FontSize = TaoTokens.TypeCaption, Margin = new Thickness(4, 0, 0, 0), IsEnabled = hasDpapi };
            saveKeyBtn.Click += (_, _) =>
            {
                if (_services.AiQuota.SaveProviderApiKey(pid, pwd.Password))
                {
                    pwd.Password = string.Empty;
                    statusTb.Visibility = Visibility.Visible;
                    statusTb.Foreground = MintTextBrush;
                    statusTb.Text = "密钥已在本机加密保存";
                }
            };
            clearKeyBtn.Click += (_, _) =>
            {
                _services.AiQuota.ClearProviderApiKey(pid);
                pwd.Password = string.Empty;
                statusTb.Visibility = Visibility.Visible;
                statusTb.Foreground = TextMuted;
                statusTb.Text = "已清除本机保存的密钥";
            };
            keyActions.Children.Add(saveKeyBtn);
            keyActions.Children.Add(clearKeyBtn);
            DockPanel.SetDock(keyActions, Dock.Right);
            keyRow.Children.Add(keyActions);
            keyRow.Children.Add(pwd);
            stack.Children.Add(keyRow);
            stack.Children.Add(statusTb);

            card.Child = stack;
            AiQuotaProvidersPanel.Children.Add(card);
        }
    }

    private void SaveAiQuotaToggle_Click(object sender, RoutedEventArgs e)
    {
        if (_isBinding) return;
        bool on = ChkAiQuotaEnabled.IsChecked == true;
        _services.Config.Update(c =>
        {
            c.AiQuota ??= new AiQuotaSettings();
            c.AiQuota.Enabled = on;
        });
        if (on) _services.AiQuota.RefreshNow(force: true);
    }

    private void SaveAiQuotaTopBarMirror_Click(object sender, RoutedEventArgs e)
    {
        if (_isBinding) return;
        bool on = ChkAiQuotaTopBar.IsChecked == true;
        _services.Config.Update(c =>
        {
            c.TopBar.ShowAiQuota = on;
            if (on)
            {
                c.AiQuota ??= new AiQuotaSettings();
                c.AiQuota.Enabled = true;
            }
        });
        if (on) _services.AiQuota.RefreshNow(force: true);
    }

    private void CmbAiQuotaOptions_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isBinding || !IsLoaded) return;
        string mode = (CmbAiQuotaDisplayMode.SelectedItem as ComboBoxItem)?.Tag as string ?? "Remaining";
        int interval = int.TryParse((CmbAiQuotaPollInterval.SelectedItem as ComboBoxItem)?.Tag as string, out int s) ? s : 300;
        _services.Config.Update(c =>
        {
            c.AiQuota ??= new AiQuotaSettings();
            c.AiQuota.DisplayMode = mode;
            c.AiQuota.PollIntervalSeconds = Math.Clamp(interval, 60, 1800);
        });
    }

    private void AiQuotaRefreshNow_Click(object sender, RoutedEventArgs e)
    {
        _services.AiQuota.RefreshNow(force: true);
        TaoMotion.FlashButtonFeedback(BtnAiQuotaRefreshNow, "已刷新");
    }
}

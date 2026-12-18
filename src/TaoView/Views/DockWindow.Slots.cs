using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using TaoView.Controls;
using TaoView.Controls.Magic;
using TaoView.Controls.Motion;
using TaoView.Models;
using TaoView.Native;
using TaoView.Services;
using Brush = System.Windows.Media.Brush;
using Brushes = System.Windows.Media.Brushes;
using Color = System.Windows.Media.Color;
using Cursors = System.Windows.Input.Cursors;
using HorizontalAlignment = System.Windows.HorizontalAlignment;
using Image = System.Windows.Controls.Image;
using Point = System.Windows.Point;
using VerticalAlignment = System.Windows.VerticalAlignment;

namespace TaoView.Views;

public partial class DockWindow
{
    private string _lastClickedSlotKey = string.Empty;
    private long _lastSlotClickTickMs;

    private void AddSpecialActionSlot(string slotKey, string label, PinnedAppItem item, double iconSize, Dictionary<string, double> prevScales)
    {
        double slotBaseWidth = Math.Round(iconSize) + 8;
        double initScale = prevScales.TryGetValue(slotKey, out double ps) ? ps : 1.0;
        var scale = new ScaleTransform(initScale, initScale);
        var translate = new TranslateTransform(0.0, -(initScale - 1.0) * iconSize * 0.22);
        var tg = new TransformGroup();
        tg.Children.Add(scale);
        tg.Children.Add(translate);

        var container = new Grid
        {
            Width = slotBaseWidth,
            Height = Math.Round(iconSize) + 14,
            VerticalAlignment = VerticalAlignment.Bottom,
            Cursor = Cursors.Hand,
            Background = Brushes.Transparent
        };

        bool isObsidianStyle = IsEffectiveObsidianStyle();
        Brush specialBg = isObsidianStyle ? ObsidianSpecialBg : SpecialLiquidGlassBg;
        Brush specialRim = isObsidianStyle ? ObsidianSpecialRim : SpecialLiquidGlassRim;

        var startPackResolved = item.Kind == PinnedItemKind.StartMenu
            ? _services.IconPacks.ResolveIcon(new IconPackLookupRequest(Kind: PinnedItemKind.StartMenu))
            : null;
        bool fullBleedStart = startPackResolved is { CompositeWithGlassTile: false };

        double glassTileSz = fullBleedStart ? iconSize + 4 : Math.Round((iconSize + 4) * 0.90);
        var tile = new Border
        {
            Width = glassTileSz,
            Height = glassTileSz,
            CornerRadius = new CornerRadius(Math.Round(glassTileSz * 0.27)),
            VerticalAlignment = VerticalAlignment.Bottom,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 0, 0, fullBleedStart ? 8 : 11),
            Background = fullBleedStart ? Brushes.Transparent : ((item.Kind == PinnedItemKind.TrayDrawer && _isNativeTrayVisible) ? StartActiveBg : specialBg),
            BorderBrush = fullBleedStart ? Brushes.Transparent : specialRim,
            BorderThickness = new Thickness(fullBleedStart ? 0 : 1),
            RenderTransformOrigin = new Point(0.5, 1.0),
            RenderTransform = tg
        };

        if (item.Kind == PinnedItemKind.StartMenu)
        {
            _startTileBorder = tile;
            _startIsFullBleedPackIcon = fullBleedStart;
            if (startPackResolved is not null)
            {
                double imgSz = fullBleedStart ? glassTileSz : Math.Round(glassTileSz * 0.68);
                var startImg = new Image
                {
                    Source = startPackResolved.Image,
                    Width = imgSz,
                    Height = imgSz,
                    Stretch = Stretch.Uniform,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                };
                RenderOptions.SetBitmapScalingMode(startImg, BitmapScalingMode.HighQuality);
                tile.Child = startImg;
            }
            else
            {
                tile.Child = new MorphIcon
                {
                    IconName = "WindowsStart",
                    IconSize = 24,
                    StrokeThickness = 1.5,
                    Foreground = WhiteBrush,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                };
            }
        }
        else
        {
            _trayTileBorder = tile;
            var grid = new Grid();
            _trayMorphIcon = new MorphIcon
            {
                IconName = _isNativeTrayVisible ? "X" : "ChevronUp",
                IconSize = 15,
                StrokeThickness = 1.5,
                Foreground = WhiteBrush,
                Spring = MorphSpring.Snappy,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            _trayActivityDot = new Ellipse
            {
                Width = 6,
                Height = 6,
                Fill = TrayBadgeBlue,
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(0, 5, 5, 0),
                Visibility = _services.Tray.HasActivityBadge ? Visibility.Visible : Visibility.Collapsed
            };
            grid.Children.Add(_trayMorphIcon);
            grid.Children.Add(_trayActivityDot);
            tile.Child = grid;
        }

        container.Children.Add(tile);

        var slot = new DockSlot
        {
            SlotKey = slotKey,
            Container = container,
            IconTile = tile,
            Scale = scale,
            Translate = translate,
            Label = label,
            PinnedItem = item,
            BaseSlotWidth = slotBaseWidth,
            CurrentScale = initScale
        };

        container.MouseLeftButtonUp += async (_, e) =>
        {
            e.Handled = true;
            TriggerBounce(slot);
            if (item.Kind == PinnedItemKind.StartMenu)
            {
                PulseStartBackplate();
                _services.Tray.ToggleStartMenu();
            }
            else if (item.Kind == PinnedItemKind.TrayDrawer)
            {
                await ToggleNativeSystemTrayAsync();
            }
        };

        _slots.Add(slot);
        DockItemsPanel.Children.Add(container);
    }

    private async Task ToggleNativeSystemTrayAsync()
    {
        _services.Tray.ClearActivityBadge();
        var btnRect = _trayTileBorder != null ? GetElementScreenDipRect(_trayTileBorder) : null;
        var pillRect = GetElementScreenDipRect(DockPillBorder);

        Rect anchor;
        if (btnRect.HasValue && pillRect.HasValue)
            anchor = new Rect(btnRect.Value.Left, pillRect.Value.Top, btnRect.Value.Width, pillRect.Value.Height);
        else if (btnRect.HasValue)
            anchor = btnRect.Value;
        else
            anchor = new Rect(Left + Width - 80, Top + ActualHeight - 78, 48, 72);

        await _services.Tray.ToggleNativeOverflowFlyoutAsync(anchor);
    }

    private void PulseStartBackplate()
    {
        if (_startTileBorder == null || _startIsFullBleedPackIcon) return;
        Brush restBg = IsEffectiveObsidianStyle() ? ObsidianSpecialBg : SpecialLiquidGlassBg;
        _startTileBorder.Background = StartActiveBg;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(360) };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            if (_startTileBorder != null) _startTileBorder.Background = restBg;
        };
        timer.Start();
    }

    private static void AttachHoverNameTip(Grid container, string label)
    {
        var tipText = new TextBlock
        {
            Text = label,
            FontSize = TaoTokens.TypeCaption,
            Foreground = FreezeBrush(Color.FromArgb(0xF2, 0xFF, 0xFF, 0xFF))
        };
        var tip = new System.Windows.Controls.ToolTip
        {
            Background = FreezeBrush(Color.FromArgb(0xF2, 0x16, 0x16, 0x1C)),
            BorderBrush = FreezeBrush(Color.FromArgb(0x3A, 0xFF, 0xFF, 0xFF)),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(8, 4, 8, 4),
            Content = tipText,
            HasDropShadow = true
        };
        System.Windows.Controls.ToolTipService.SetInitialShowDelay(container, 600);
        System.Windows.Controls.ToolTipService.SetShowDuration(container, 6000);
        System.Windows.Controls.ToolTipService.SetPlacement(container, System.Windows.Controls.Primitives.PlacementMode.Top);
        container.ToolTip = tip;
    }

    private void AddAppDockSlot(
        string slotKey,
        string label,
        ImageSource? icon,
        PinnedAppItem? pinned,
        WindowItem? runningWin,
        List<nint> matchedHwnds,
        double iconSize,
        bool showIndicator,
        Dictionary<string, double> prevScales)
    {
        double slotBaseWidth = Math.Round(iconSize) + 8;
        double initScale = prevScales.TryGetValue(slotKey, out double ps) ? ps : 1.0;
        var scale = new ScaleTransform(initScale, initScale);
        var translate = new TranslateTransform(0.0, -(initScale - 1.0) * iconSize * 0.22);
        var tg = new TransformGroup();
        tg.Children.Add(scale);
        tg.Children.Add(translate);

        var container = new Grid
        {
            Width = slotBaseWidth,
            Height = Math.Round(iconSize) + 14,
            VerticalAlignment = VerticalAlignment.Bottom,
            Cursor = Cursors.Hand,
            Background = Brushes.Transparent
        };

        if (matchedHwnds.Count == 0 && !string.IsNullOrWhiteSpace(label))
            AttachHoverNameTip(container, label);

        bool isObsidianFallback = IsEffectiveObsidianStyle();
        double drawSize = icon != null ? iconSize + 4 : Math.Round((iconSize + 4) * 0.90);
        var tile = new Border
        {
            Width = drawSize,
            Height = drawSize,
            CornerRadius = new CornerRadius(Math.Round(drawSize * 0.27)),
            VerticalAlignment = VerticalAlignment.Bottom,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 0, 0, icon != null ? 8 : 11),
            Background = icon == null ? (isObsidianFallback ? ObsidianSpecialBg : SpecialLiquidGlassBg) : Brushes.Transparent,
            BorderBrush = icon == null ? (isObsidianFallback ? ObsidianSpecialRim : SpecialLiquidGlassRim) : Brushes.Transparent,
            BorderThickness = icon == null ? new Thickness(1) : new Thickness(0),
            RenderTransformOrigin = new Point(0.5, 1.0),
            RenderTransform = tg
        };

        if (icon != null)
        {
            var img = new Image
            {
                Source = icon,
                Width = drawSize,
                Height = drawSize,
                Stretch = Stretch.Uniform,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);
            tile.Child = img;
        }
        else
        {
            tile.Child = CreateFallbackVectorIcon(pinned?.Kind ?? PinnedItemKind.App, iconSize);
        }

        container.Children.Add(tile);

        Border? indicatorDot = null;
        if (showIndicator && runningWin != null)
        {
            indicatorDot = CreateRunningIndicator(runningWin.IsActive);
            container.Children.Add(indicatorDot);
        }

        var slot = new DockSlot
        {
            SlotKey = slotKey,
            Container = container,
            IconTile = tile,
            Scale = scale,
            Translate = translate,
            Label = label,
            PinnedItem = pinned,
            IndicatorDot = indicatorDot,
            PrimaryWindow = runningWin,
            MatchedHwnds = matchedHwnds,
            BaseSlotWidth = slotBaseWidth,
            CurrentScale = initScale
        };

        container.MouseLeftButtonUp += (_, e) =>
        {
            e.Handled = true;
            HidePreviewImmediate();
            TriggerBounce(slot);
            bool launches = WillLaunchRatherThanActivate(slot);
            ExecuteSlotClick(slot);
            if (launches)
                NotePendingLaunch(slot);
        };

        container.ContextMenu = new ContextMenu { Style = (Style)FindResource("TaoContextMenuStyle") };
        container.ContextMenuOpening += (_, _) => PopulateSlotContextMenu(container.ContextMenu!, slot);
        _slots.Add(slot);
        DockItemsPanel.Children.Add(container);
    }

    private static Border CreateRunningIndicator(bool isActive) => new()
    {
        Width = isActive ? 12 : 4,
        Height = 4,
        CornerRadius = new CornerRadius(TaoTokens.RadiusXs),
        HorizontalAlignment = HorizontalAlignment.Center,
        VerticalAlignment = VerticalAlignment.Bottom,
        Margin = new Thickness(0, 0, 0, 2),
        Background = isActive ? ActivePillBrush : RunningDotBrush,
        IsHitTestVisible = false
    };

    private bool WillLaunchRatherThanActivate(DockSlot slot)
    {
        if (slot.PinnedItem != null && slot.PinnedItem.Kind is PinnedItemKind.ThisPC or PinnedItemKind.RecycleBin)
            return true;
        if (slot.PinnedItem?.Kind == PinnedItemKind.WindowsSettings)
            return slot.PrimaryWindow == null || !_services.Windows.IsWindowAliveAndVisible(slot.PrimaryWindow.Hwnd);
        if (slot.PrimaryWindow != null)
        {
            bool alive = slot.MatchedHwnds.Count > 0
                ? slot.MatchedHwnds.Any(h => _services.Windows.IsWindowAliveAndVisible(h))
                : _services.Windows.IsWindowAliveAndVisible(slot.PrimaryWindow.Hwnd);
            if (alive) return false;
        }
        return slot.PinnedItem != null && !string.IsNullOrWhiteSpace(slot.PinnedItem.ExecutablePath);
    }

    private void ExecuteSlotClick(DockSlot slot)
    {
        long nowMs = Environment.TickCount64;
        if (string.Equals(_lastClickedSlotKey, slot.SlotKey, StringComparison.Ordinal) && nowMs - _lastSlotClickTickMs < 320)
            return;
        _lastClickedSlotKey = slot.SlotKey;
        _lastSlotClickTickMs = nowMs;

        if (slot.PinnedItem != null && slot.PinnedItem.Kind is PinnedItemKind.ThisPC or PinnedItemKind.RecycleBin or PinnedItemKind.WindowsSettings)
        {
            if (slot.PinnedItem.Kind == PinnedItemKind.WindowsSettings &&
                slot.PrimaryWindow != null &&
                _services.Windows.IsWindowAliveAndVisible(slot.PrimaryWindow.Hwnd))
            {
                _services.Windows.ActivateOrToggleWindow(slot.PrimaryWindow.Hwnd, GetIconBoundsScreenDip(slot.PrimaryWindow.Hwnd));
            }
            else
            {
                _services.Windows.OpenSystemShortcut(slot.PinnedItem.Kind);
            }
            return;
        }

        if (slot.PrimaryWindow != null)
        {
            var aliveHwnds = slot.MatchedHwnds.Count > 0
                ? slot.MatchedHwnds.Where(h => _services.Windows.IsWindowAliveAndVisible(h)).ToList()
                : (_services.Windows.IsWindowAliveAndVisible(slot.PrimaryWindow.Hwnd)
                    ? new List<nint> { slot.PrimaryWindow.Hwnd }
                    : new List<nint>());
            if (aliveHwnds.Count > 0)
            {
                var iconRect = GetIconBoundsScreenDip(aliveHwnds[0]) ?? GetElementScreenDipRect(slot.IconTile);
                _services.Windows.ActivateOrToggleWindowGroup(aliveHwnds, iconRect);
                return;
            }
        }

        if (slot.PinnedItem != null && !string.IsNullOrWhiteSpace(slot.PinnedItem.ExecutablePath))
        {
            var iconRect = GetElementScreenDipRect(slot.IconTile);
            _services.Windows.ActivateOrLaunchPinnedApp(slot.PinnedItem, iconRect);
        }
    }

    private static MorphIcon CreateDockMenuIcon(string iconName, Brush? brush = null) => new()
    {
        IconName = iconName,
        IconSize = 14.5,
        StrokeThickness = 1.5,
        Foreground = brush ?? FreezeBrush(Color.FromArgb(0xCC, 0xFF, 0xFF, 0xFF))
    };

    private void PopulateSlotContextMenu(ContextMenu menu, DockSlot slot)
    {
        menu.Items.Clear();
        var itemStyle = (Style)FindResource("TaoMenuItemStyle");
        var sepStyle = (Style)FindResource("TaoMenuSeparatorStyle");
        var dangerStyle = (Style)FindResource("TaoDangerMenuItemStyle");
        var accentBrush = FreezeBrush(Color.FromRgb(0x59, 0xA4, 0xFF));
        var dangerBrush = FreezeBrush(Color.FromRgb(0xFF, 0x85, 0x89));

        if (slot.PrimaryWindow != null)
        {
            var hwnd = slot.PrimaryWindow.Hwnd;
            var focusItem = new MenuItem
            {
                Header = slot.PrimaryWindow.IsMinimized ? "还原窗口" : "切换到窗口",
                Icon = CreateDockMenuIcon("ExternalLink", accentBrush),
                Style = itemStyle
            };
            focusItem.Click += (_, _) => _services.Windows.ActivateOrToggleWindow(hwnd, GetIconBoundsScreenDip(hwnd));
            menu.Items.Add(focusItem);

            if (!slot.PrimaryWindow.IsMinimized)
            {
                var minItem = new MenuItem
                {
                    Header = "最小化到 Dock",
                    Icon = CreateDockMenuIcon("ChevronDown"),
                    Style = itemStyle
                };
                minItem.Click += (_, _) => _services.Windows.MinimizeWindow(hwnd, GetIconBoundsScreenDip(hwnd));
                menu.Items.Add(minItem);
            }

            if (slot.PinnedItem == null &&
                (!string.IsNullOrWhiteSpace(slot.PrimaryWindow.ExecutablePath) || !string.IsNullOrWhiteSpace(slot.PrimaryWindow.AppUserModelId)))
            {
                var pinItem = new MenuItem
                {
                    Header = "固定到 Dock",
                    Icon = CreateDockMenuIcon("Star"),
                    Style = itemStyle
                };
                pinItem.Click += (_, _) =>
                {
                    var candidate = BuildPinnedItemFromWindow(slot.PrimaryWindow);
                    _services.Config.Update(cfg =>
                    {
                        if (!cfg.Dock.PinnedApps.Any(p => IsSamePinnedIdentity(p, candidate)))
                            cfg.Dock.PinnedApps.Add(candidate);
                    });
                };
                menu.Items.Add(pinItem);
            }

            var closeItem = new MenuItem
            {
                Header = "关闭窗口",
                Icon = CreateDockMenuIcon("X"),
                Style = itemStyle
            };
            closeItem.Click += (_, _) => _services.Windows.CloseWindow(hwnd);
            menu.Items.Add(closeItem);
        }

        if (slot.MatchedHwnds.Count > 0)
        {
            var hwndsSnapshot = slot.MatchedHwnds.ToArray();
            bool isStandalone = slot.PrimaryWindow?.IsStandaloneApp == true;
            menu.Items.Add(new Separator { Style = sepStyle });
            var quitItem = new MenuItem
            {
                Header = "完全退出",
                Icon = CreateDockMenuIcon("Power", dangerBrush),
                Style = dangerStyle
            };
            quitItem.Click += (_, _) => _services.Windows.QuitRunningWindows(hwndsSnapshot, isStandalone);
            menu.Items.Add(quitItem);
            menu.Items.Add(new Separator { Style = sepStyle });
        }

        if (slot.PinnedItem != null && slot.PinnedItem.Kind is PinnedItemKind.App or PinnedItemKind.Folder)
        {
            var pin = slot.PinnedItem;
            if (slot.PrimaryWindow == null && _services.Windows.HasRunningBackgroundProcess(pin))
            {
                var wakeItem = new MenuItem
                {
                    Header = "唤醒窗口（托盘运行中）",
                    Icon = CreateDockMenuIcon("ExternalLink", accentBrush),
                    Style = itemStyle
                };
                wakeItem.Click += (_, _) => _services.Windows.ActivateOrLaunchPinnedApp(pin, GetElementScreenDipRect(slot.IconTile));
                menu.Items.Add(wakeItem);
            }

            var launchNew = new MenuItem { Header = "启动新实例", Icon = CreateDockMenuIcon("Plus"), Style = itemStyle };
            launchNew.Click += (_, _) => _services.Windows.LaunchApp(pin.ExecutablePath, pin.Arguments);
            menu.Items.Add(launchNew);

            var unpin = new MenuItem { Header = "从 Dock 移除", Icon = CreateDockMenuIcon("Trash2"), Style = itemStyle };
            unpin.Click += (_, _) => _services.Config.Update(cfg => cfg.Dock.PinnedApps.RemoveAll(p => p.Id == pin.Id));
            menu.Items.Add(unpin);
        }

        if (slot.PinnedItem?.Kind == PinnedItemKind.RecycleBin)
        {
            var openBin = new MenuItem { Header = "打开回收站", Icon = CreateDockMenuIcon("ExternalLink", accentBrush), Style = itemStyle };
            openBin.Click += (_, _) => _services.Windows.OpenSystemShortcut(PinnedItemKind.RecycleBin);
            menu.Items.Add(openBin);

            var rbInfo = DiskCleaner.QueryRecycleBin();
            string emptyHeader = rbInfo.Available
                ? (rbInfo.ItemCount > 0 ? $"清空回收站（{rbInfo.ItemCount} 项）..." : "清空回收站（已空）")
                : "清空回收站...";
            var emptyBin = new MenuItem
            {
                Header = emptyHeader,
                Icon = CreateDockMenuIcon("Trash2", dangerBrush),
                Style = dangerStyle,
                IsEnabled = !rbInfo.Available || rbInfo.ItemCount > 0
            };
            emptyBin.Click += async (_, _) =>
            {
                var fresh = DiskCleaner.QueryRecycleBin();
                if (fresh.Available && fresh.ItemCount == 0)
                {
                    _services.Windows.InvalidateShellIcon(PinnedItemKind.RecycleBin);
                    _lastDockSignature = string.Empty;
                    RebuildDockItems();
                    return;
                }
                if (!TaoMessageDialog.Confirm(this, "清空回收站", DiskCleaner.BuildEmptyRecycleBinConfirmMessage(fresh), "清空", danger: true)) return;
                await Task.Run(() => DiskCleaner.EmptyRecycleBin(showProgressUi: false, playSound: true));
                _services.Windows.InvalidateShellIcon(PinnedItemKind.RecycleBin);
                _lastDockSignature = string.Empty;
                RebuildDockItems();
            };
            menu.Items.Add(emptyBin);
            menu.Items.Add(new Separator { Style = sepStyle });
        }

        var addApp = new MenuItem { Header = "添加应用到 Dock...", Icon = CreateDockMenuIcon("LayoutGrid"), Style = itemStyle };
        addApp.Click += (_, _) =>
        {
            var picked = _services.Windows.PickApplicationExecutable();
            if (picked != null) _services.Config.Update(cfg => cfg.Dock.PinnedApps.Add(picked));
        };
        menu.Items.Add(addApp);

        var dockSettings = new MenuItem { Header = "Dock 设置...", Icon = CreateDockMenuIcon("ControlCenter"), Style = itemStyle };
        dockSettings.Click += (_, _) => _services.Shell.OpenSettings(SettingsTab.Dock);
        menu.Items.Add(dockSettings);
    }

    private static PinnedAppItem BuildPinnedItemFromWindow(WindowItem win)
    {
        string displayName = !string.IsNullOrWhiteSpace(win.AppDisplayName)
            ? win.AppDisplayName
            : (!string.IsNullOrWhiteSpace(win.Title) ? win.Title : win.ProcessName);

        if (win.IsStandaloneApp)
        {
            if (!string.IsNullOrWhiteSpace(win.AppUserModelId) && win.AppUserModelId.Contains('!'))
            {
                string appsFolderPath = $"shell:AppsFolder\\{win.AppUserModelId}";
                return new PinnedAppItem
                {
                    Name = displayName,
                    ExecutablePath = appsFolderPath,
                    AppUserModelId = win.AppUserModelId,
                    IconPath = !string.IsNullOrWhiteSpace(win.RelaunchIconResource) ? win.RelaunchIconResource : appsFolderPath,
                    Kind = PinnedItemKind.App
                };
            }

            if (WindowIdentityHelper.TrySplitCommandLine(win.RelaunchCommand, out string rExe, out string? rArgs))
            {
                return new PinnedAppItem
                {
                    Name = displayName,
                    ExecutablePath = rExe,
                    Arguments = rArgs,
                    AppUserModelId = win.AppUserModelId,
                    IconPath = !string.IsNullOrWhiteSpace(win.RelaunchIconResource)
                        ? win.RelaunchIconResource
                        : (!string.IsNullOrWhiteSpace(win.AppUserModelId) ? $"shell:AppsFolder\\{win.AppUserModelId}" : null),
                    Kind = PinnedItemKind.App
                };
            }

            if (!string.IsNullOrWhiteSpace(win.AppUserModelId))
            {
                string appsFolderPath = $"shell:AppsFolder\\{win.AppUserModelId}";
                return new PinnedAppItem
                {
                    Name = displayName,
                    ExecutablePath = appsFolderPath,
                    AppUserModelId = win.AppUserModelId,
                    IconPath = !string.IsNullOrWhiteSpace(win.RelaunchIconResource) ? win.RelaunchIconResource : appsFolderPath,
                    Kind = PinnedItemKind.App
                };
            }
        }

        return new PinnedAppItem
        {
            Name = string.IsNullOrWhiteSpace(win.AppDisplayName)
                ? (string.IsNullOrWhiteSpace(win.ProcessName) ? win.Title : win.ProcessName)
                : win.AppDisplayName,
            ExecutablePath = win.ExecutablePath,
            Kind = PinnedItemKind.App
        };
    }

    private static bool IsSamePinnedIdentity(PinnedAppItem existing, PinnedAppItem candidate)
    {
        string? existingAumid = WindowIdentityHelper.GetEffectivePinAumid(existing);
        string? candidateAumid = WindowIdentityHelper.GetEffectivePinAumid(candidate);
        if (!string.IsNullOrWhiteSpace(existingAumid) || !string.IsNullOrWhiteSpace(candidateAumid))
            return string.Equals(existingAumid, candidateAumid, StringComparison.OrdinalIgnoreCase);

        string? existingAppId = WindowIdentityHelper.ExtractChromiumAppId(existing.Arguments);
        string? candidateAppId = WindowIdentityHelper.ExtractChromiumAppId(candidate.Arguments);
        if (!string.IsNullOrWhiteSpace(existingAppId) || !string.IsNullOrWhiteSpace(candidateAppId))
            return string.Equals(existingAppId, candidateAppId, StringComparison.OrdinalIgnoreCase);

        return string.Equals(existing.ExecutablePath, candidate.ExecutablePath, StringComparison.OrdinalIgnoreCase) &&
               string.Equals(existing.Arguments ?? string.Empty, candidate.Arguments ?? string.Empty, StringComparison.OrdinalIgnoreCase);
    }
}

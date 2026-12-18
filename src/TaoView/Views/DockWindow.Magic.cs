using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using TaoView.Controls;
using TaoView.Controls.Magic;
using TaoView.Controls.Motion;
using TaoView.Models;
using TaoView.Services;
using Brush = System.Windows.Media.Brush;
using Brushes = System.Windows.Media.Brushes;
using Color = System.Windows.Media.Color;
using Cursors = System.Windows.Input.Cursors;
using HorizontalAlignment = System.Windows.HorizontalAlignment;
using Point = System.Windows.Point;
using VerticalAlignment = System.Windows.VerticalAlignment;

namespace TaoView.Views;

public partial class DockWindow
{
    private void AddMagicDockSlot(MagicEntry entry, int index, int totalCount, double iconSize, Dictionary<string, double> prevScales, bool playIntroBounce)
    {
        string slotKey = $"magic:{entry.WidgetId:N}";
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
            Height = iconSize + 14,
            VerticalAlignment = VerticalAlignment.Bottom,
            Cursor = Cursors.Hand,
            Background = Brushes.Transparent
        };

        var frameStyle = entry.DockSpec?.FrameStyle ?? MagicDockFrameStyle.Squircle;
        bool isRaw = frameStyle == MagicDockFrameStyle.Raw;
        bool isObsidianMagic = IsEffectiveObsidianStyle();
        double cornerR = Math.Round(iconSize * 0.25);

        var tile = new Border
        {
            Width = iconSize,
            Height = iconSize,
            CornerRadius = new CornerRadius(isRaw ? 0 : cornerR),
            Background = isRaw ? Brushes.Transparent : (isObsidianMagic ? ObsidianSpecialBg : SpecialLiquidGlassBg),
            BorderBrush = isRaw ? Brushes.Transparent : (isObsidianMagic ? ObsidianSpecialRim : SpecialLiquidGlassRim),
            BorderThickness = new Thickness(isRaw ? 0 : 1),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(0, 0, 0, 12),
            RenderTransformOrigin = new Point(0.5, 1.0),
            RenderTransform = tg,
            ClipToBounds = !isRaw
        };

        var visualHost = new Grid();
        MagicGifImage? gifControl = null;
        string? assetPath = entry.DockSpec?.AssetFullPath;
        bool loadedAsset = false;

        if (!string.IsNullOrWhiteSpace(assetPath))
        {
            var gif = new MagicGifImage
            {
                Padding = isRaw ? new Thickness(0) : new Thickness(Math.Round(iconSize * 0.18))
            };
            if (gif.LoadFromFile(assetPath))
            {
                loadedAsset = true;
                gifControl = gif;
                bool pauseNow = _isSlidOut || _isFullscreenPaused || _userPausedMagicDockIds.Contains(entry.WidgetId);
                gif.SetPaused(pauseNow);
                _magicGifImages.Add((entry.WidgetId, gif));
                visualHost.Children.Add(gif);
            }
            else
            {
                gif.Dispose();
            }
        }

        if (!loadedAsset)
        {
            Color accent = MagicWidgetRenderer.ParseHexColor(entry.AccentColor, Color.FromRgb(0x59, 0xA4, 0xFF));
            visualHost.Children.Add(new MorphIcon
            {
                IconName = string.IsNullOrWhiteSpace(entry.Icon) ? "Sparkles" : entry.Icon,
                IconSize = Math.Round(iconSize * 0.48),
                Foreground = FreezeBrush(accent),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            });
        }

        if (!string.IsNullOrWhiteSpace(entry.DockSpec?.BadgeText))
        {
            visualHost.Children.Add(new Border
            {
                Background = TrayBadgeBlue,
                CornerRadius = new CornerRadius(TaoTokens.RadiusChip),
                Padding = new Thickness(4, 1, 4, 1),
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(0, 2, 2, 0),
                Child = new TextBlock
                {
                    Text = entry.DockSpec.BadgeText,
                    FontSize = TaoTokens.TypeNano,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = WhiteBrush
                }
            });
        }

        tile.Child = visualHost;
        container.Children.Add(tile);

        string tipLabel = !string.IsNullOrWhiteSpace(entry.DockSpec?.Tooltip) ? entry.DockSpec.Tooltip! : entry.Title;
        var slot = new DockSlot
        {
            SlotKey = slotKey,
            Container = container,
            IconTile = tile,
            Scale = scale,
            Translate = translate,
            Label = tipLabel,
            BaseSlotWidth = slotBaseWidth,
            CurrentScale = initScale
        };

        Guid wid = entry.WidgetId;
        container.MouseLeftButtonUp += async (_, e) =>
        {
            e.Handled = true;
            TriggerBounce(slot);
            try
            {
                var openRes = await _services.MagicWidgets.OpenInstalledAsync(wid);
                if (openRes.Outcome == MagicOutcome.Ok && openRes.Value != null)
                {
                    await using var session = openRes.Value;
                    var snap = session.Current;
                    string clickNodeId = snap.Root?.Id ?? "dock_root";
                    await session.DispatchAsync(new MagicInput(snap.Revision, snap.Sequence, clickNodeId, MagicTrigger.Click));
                }
            }
            catch (Exception ex)
            {
                TaoLog.Warn("Dock", $"Magic Dock click failed ({wid:N}): {ex.Message}");
            }
        };

        var menu = new ContextMenu { Style = (Style)FindResource("TaoContextMenuStyle") };
        var itemStyle = (Style)FindResource("TaoMenuItemStyle");
        var dangerStyle = (Style)FindResource("TaoDangerMenuItemStyle");
        var sepStyle = (Style)FindResource("TaoMenuSeparatorStyle");
        var nextStyle = isRaw ? MagicDockFrameStyle.Squircle : MagicDockFrameStyle.Raw;
        var toggleFrameMi = new MenuItem
        {
            Header = isRaw ? "切换为方砖底板" : "切换为透明贴纸",
            Style = itemStyle
        };
        toggleFrameMi.Click += async (_, _) => await _services.MagicWidgets.ChangeAsync(
            new MagicChangeRequest(wid, MagicEdit.ToggleDockFrame, DockFrameStyle: nextStyle));
        menu.Items.Add(toggleFrameMi);

        if (totalCount > 1 && index > 0)
        {
            var moveLeftMi = new MenuItem { Header = "向左移动", Style = itemStyle };
            moveLeftMi.Click += async (_, _) => await _services.MagicWidgets.ChangeAsync(
                new MagicChangeRequest(wid, MagicEdit.MoveOrder, OrderDelta: -1));
            menu.Items.Add(moveLeftMi);
        }

        if (totalCount > 1 && index < totalCount - 1)
        {
            var moveRightMi = new MenuItem { Header = "向右移动", Style = itemStyle };
            moveRightMi.Click += async (_, _) => await _services.MagicWidgets.ChangeAsync(
                new MagicChangeRequest(wid, MagicEdit.MoveOrder, OrderDelta: 1));
            menu.Items.Add(moveRightMi);
        }

        if (gifControl != null && gifControl.IsAnimated)
        {
            bool userPaused = _userPausedMagicDockIds.Contains(wid);
            var pauseGifMi = new MenuItem { Header = userPaused ? "继续播放动图" : "暂停动图", Style = itemStyle };
            pauseGifMi.Click += (_, _) =>
            {
                if (_userPausedMagicDockIds.Contains(wid)) _userPausedMagicDockIds.Remove(wid);
                else _userPausedMagicDockIds.Add(wid);
                SyncMagicGifPauseStates();
                pauseGifMi.Header = _userPausedMagicDockIds.Contains(wid) ? "继续播放动图" : "暂停动图";
            };
            menu.Items.Add(pauseGifMi);
        }

        menu.Items.Add(new Separator { Style = sepStyle });
        var editMi = new MenuItem { Header = "微调组件", Style = itemStyle };
        editMi.Click += (_, _) => _services.Shell.OpenMagicStudio(editWidgetId: wid);
        menu.Items.Add(editMi);

        var hideMi = new MenuItem { Header = "隐藏", Style = itemStyle };
        hideMi.Click += async (_, _) => await _services.MagicWidgets.ChangeAsync(new MagicChangeRequest(wid, MagicEdit.Hide));
        menu.Items.Add(hideMi);

        var delMi = new MenuItem { Style = dangerStyle };
        TaoMotion.BindMenuItemConfirm(delMi, "移除组件", "再点确认移除",
            () => _services.MagicWidgets.ChangeAsync(new MagicChangeRequest(wid, MagicEdit.Delete)));
        menu.Items.Add(delMi);
        container.ContextMenu = menu;

        _slots.Add(slot);
        DockItemsPanel.Children.Add(container);
        if (playIntroBounce && TaoMotion.IsMotionEnabled)
            TriggerBounce(slot);
    }

    private void SyncMagicGifPauseStates()
    {
        foreach (var (wid, gif) in _magicGifImages)
            gif.SetPaused(_isSlidOut || _isFullscreenPaused || _userPausedMagicDockIds.Contains(wid));
    }

    private void DisposeMagicGifImages()
    {
        foreach (var (_, gif) in _magicGifImages)
            gif.Dispose();
        _magicGifImages.Clear();
    }

    private Border CreateTrackedDivider(double iconSize)
    {
        var t = new TranslateTransform(0.0, 0.0);
        var b = new Border
        {
            Width = 1,
            Height = 24,
            Background = DividerBrush,
            Margin = new Thickness(8, 0, 8, 16),
            VerticalAlignment = VerticalAlignment.Bottom,
            RenderTransform = t
        };
        _dividers.Add(new DockDivider { Element = b, Translate = t });
        return b;
    }

    private static UIElement CreateFallbackVectorIcon(PinnedItemKind kind, double iconSize)
    {
        string name = kind switch
        {
            PinnedItemKind.ThisPC => "Monitor",
            PinnedItemKind.RecycleBin => "Trash2",
            PinnedItemKind.Folder => "Folder",
            PinnedItemKind.WindowsSettings => "SlidersHorizontal",
            _ => "Sparkles"
        };
        return new MorphIcon
        {
            IconName = name,
            IconSize = Math.Round(iconSize * 0.35),
            Foreground = WhiteBrush,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
    }

    private static SolidColorBrush FreezeBrush(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }

    private static LinearGradientBrush FreezeRimGradient()
    {
        var g = new LinearGradientBrush(
            Color.FromArgb(0x68, 0xE2, 0xE2, 0xE2),
            Color.FromArgb(0x4A, 0xD2, 0xD2, 0xD2),
            new Point(0, 0), new Point(0, 1));
        g.Freeze();
        return g;
    }

    private static LinearGradientBrush FreezeObsidianBg()
    {
        var g = new LinearGradientBrush(
            Color.FromArgb(0xF0, 0x27, 0x2C, 0x3D),
            Color.FromArgb(0xF8, 0x12, 0x15, 0x1F),
            new Point(0, 0), new Point(0, 1));
        g.Freeze();
        return g;
    }

    private static LinearGradientBrush FreezeObsidianRim()
    {
        var g = new LinearGradientBrush(
            Color.FromArgb(0x48, 0xFF, 0xFF, 0xFF),
            Color.FromArgb(0x12, 0xFF, 0xFF, 0xFF),
            new Point(0, 0), new Point(1, 1));
        g.Freeze();
        return g;
    }

    private static RadialGradientBrush FreezeHoverAura()
    {
        var g = new RadialGradientBrush(
            Color.FromArgb(0x36, 0xFF, 0xFF, 0xFF),
            Color.FromArgb(0x00, 0xFF, 0xFF, 0xFF));
        g.Freeze();
        return g;
    }
}

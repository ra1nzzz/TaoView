using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using TaoView.Controls.Motion;
using TaoView.Models;
using TaoView.Native;
using Brush = System.Windows.Media.Brush;
using HorizontalAlignment = System.Windows.HorizontalAlignment;
using VerticalAlignment = System.Windows.VerticalAlignment;

namespace TaoView.Views;

/// <summary>
/// Persistent pending-launch dot. State is keyed by slot so a Dock rebuild keeps the pulse.
/// </summary>
public partial class DockWindow
{
    private const double PendingDotPulseSeconds = 1.1;
    private static readonly TimeSpan PendingLaunchTimeout = TimeSpan.FromSeconds(12);

    private readonly Dictionary<string, PendingLaunch> _pendingLaunches = new(StringComparer.Ordinal);
    private Dictionary<Border, DispatcherTimer>? _pendingFadeTimers;
    private bool _launchPulsePaused;

    private sealed class PendingLaunch
    {
        public required string SlotKey { get; init; }
        public PinnedAppItem? Pin { get; init; }
        public string? ProcessName { get; init; }
        public string? ExecutablePath { get; init; }
        public DispatcherTimer? Timeout { get; set; }
        public bool Resolved;
        public bool IsExpiring;
    }

    private void NotePendingLaunch(DockSlot slot)
    {
        if (slot.PinnedItem == null && slot.PrimaryWindow == null) return;
        if (_pendingLaunches.ContainsKey(slot.SlotKey)) return;

        var pending = new PendingLaunch
        {
            SlotKey = slot.SlotKey,
            Pin = slot.PinnedItem,
            ProcessName = slot.PrimaryWindow?.ProcessName,
            ExecutablePath = slot.PinnedItem?.ExecutablePath ?? slot.PrimaryWindow?.ExecutablePath
        };
        var timer = new DispatcherTimer { Interval = PendingLaunchTimeout };
        timer.Tick += (_, _) => OnPendingLaunchTimeout(pending);
        pending.Timeout = timer;
        _pendingLaunches[slot.SlotKey] = pending;
        timer.Start();
        AttachPendingDot(slot);
    }

    private void OnPendingLaunchTimeout(PendingLaunch pending)
    {
        pending.Timeout?.Stop();
        pending.IsExpiring = true;
        _pendingLaunches.Remove(pending.SlotKey);
        DockSlot? slot = _slots.FirstOrDefault(s => s.SlotKey == pending.SlotKey);
        if (slot?.IndicatorDot != null && !pending.Resolved)
            FadePendingDot(slot);
    }

    private void ResolvePendingLaunches(IReadOnlyList<WindowItem> running)
    {
        if (_pendingLaunches.Count == 0) return;
        foreach (PendingLaunch pending in _pendingLaunches.Values.ToArray())
        {
            if (pending.Resolved || pending.IsExpiring) continue;
            if (!MatchesPendingWindow(pending, running)) continue;
            pending.Resolved = true;
            pending.Timeout?.Stop();
            DockSlot? slot = _slots.FirstOrDefault(s => s.SlotKey == pending.SlotKey);
            if (slot != null)
                ResolvePendingDot(slot);
            _pendingLaunches.Remove(pending.SlotKey);
        }
    }

    private static bool MatchesPendingWindow(PendingLaunch pending, IReadOnlyList<WindowItem> running)
    {
        foreach (WindowItem win in running)
        {
            if (pending.Pin != null && WindowIdentityHelper.IsPinnedAppMatch(pending.Pin, win))
                return true;
            if (!string.IsNullOrWhiteSpace(pending.ExecutablePath) &&
                string.Equals(pending.ExecutablePath, win.ExecutablePath, StringComparison.OrdinalIgnoreCase))
                return true;
            if (!string.IsNullOrWhiteSpace(pending.ProcessName) &&
                string.Equals(pending.ProcessName, win.ProcessName, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private void ReattachPendingDots()
    {
        if (_pendingLaunches.Count == 0) return;
        foreach (DockSlot slot in _slots)
        {
            if (_pendingLaunches.TryGetValue(slot.SlotKey, out PendingLaunch? pending) &&
                !pending.Resolved && !pending.IsExpiring)
                AttachPendingDot(slot);
        }
    }

    private void AttachPendingDot(DockSlot slot)
    {
        Border dot;
        if (slot.IndicatorDot is Border existing)
        {
            CancelPendingFade(existing);
            dot = existing;
            dot.Width = 4;
            dot.Height = 4;
            dot.Background = RunningDotBrush;
            if (!slot.Container.Children.Contains(dot))
                slot.Container.Children.Add(dot);
        }
        else
        {
            dot = new Border
            {
                Width = 4,
                Height = 4,
                CornerRadius = new CornerRadius(2),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Bottom,
                Margin = new Thickness(0, 0, 0, 2),
                Background = RunningDotBrush,
                IsHitTestVisible = false
            };
            slot.Container.Children.Add(dot);
            slot.IndicatorDot = dot;
        }
        ApplyPendingDotMotion(dot);
    }

    private void ApplyPendingDotMotion(Border dot)
    {
        TaoMotion.CancelFade(dot);
        if (!TaoMotion.IsAmbientMotionEnabled || _launchPulsePaused || _isFullscreenPaused || _isSlidOut)
        {
            dot.Opacity = TaoMotion.IsMotionEnabled ? 0.7 : 1.0;
            return;
        }

        var pulse = new DoubleAnimation(0.35, 1.0, TimeSpan.FromSeconds(PendingDotPulseSeconds))
        {
            AutoReverse = true,
            RepeatBehavior = RepeatBehavior.Forever,
            EasingFunction = TaoMotion.EaseIn
        };
        dot.BeginAnimation(UIElement.OpacityProperty, pulse);
    }

    private void SyncPendingLaunchMotion()
    {
        bool pause = _isFullscreenPaused || _isSlidOut;
        if (pause == _launchPulsePaused && TaoMotion.IsAmbientMotionEnabled) return;
        _launchPulsePaused = pause;
        foreach (PendingLaunch pending in _pendingLaunches.Values)
        {
            if (pending.Resolved || pending.IsExpiring) continue;
            DockSlot? slot = _slots.FirstOrDefault(s => s.SlotKey == pending.SlotKey);
            if (slot?.IndicatorDot != null)
                ApplyPendingDotMotion(slot.IndicatorDot);
        }
    }

    private void ResolvePendingDot(DockSlot slot)
    {
        if (slot.IndicatorDot == null) return;
        CancelPendingFade(slot.IndicatorDot);
        bool showRunning = _services.Config.Current.Dock.ShowRunningIndicator;
        if (!showRunning)
        {
            FadePendingDot(slot);
            return;
        }

        Border dot = slot.IndicatorDot;
        dot.BeginAnimation(UIElement.OpacityProperty, null);
        bool active = slot.PrimaryWindow?.IsActive == true;
        if (TaoMotion.IsMotionEnabled)
        {
            TaoMotion.SpringTo(dot, "pending-width", TaoMotion.SpringPillSlide, dot.Width, active ? 12.0 : 4.0, value => dot.Width = value);
            TaoMotion.FadeTo(dot, 1.0);
        }
        else
        {
            dot.Width = active ? 12.0 : 4.0;
            dot.Opacity = 1.0;
        }
        dot.Background = active ? ActivePillBrush : RunningDotBrush;
    }

    private void FadePendingDot(DockSlot slot)
    {
        Border? dot = slot.IndicatorDot;
        if (dot == null) return;
        CancelPendingFade(dot);

        void Remove()
        {
            _pendingFadeTimers?.Remove(dot);
            TaoMotion.CancelFade(dot);
            slot.Container.Children.Remove(dot);
            if (ReferenceEquals(slot.IndicatorDot, dot))
                slot.IndicatorDot = null;
        }

        if (!TaoMotion.IsMotionEnabled)
        {
            Remove();
            return;
        }

        TaoMotion.FadeTo(dot, 0.0, TaoDuration.Snappy);
        var timer = new DispatcherTimer { Interval = TaoMotion.Duration(TaoDuration.Snappy) };
        _pendingFadeTimers ??= new Dictionary<Border, DispatcherTimer>();
        _pendingFadeTimers[dot] = timer;
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            if (_pendingFadeTimers == null || !_pendingFadeTimers.TryGetValue(dot, out DispatcherTimer? active) || !ReferenceEquals(active, timer))
                return;
            Remove();
        };
        timer.Start();
    }

    private void CancelPendingFade(Border dot)
    {
        if (_pendingFadeTimers != null && _pendingFadeTimers.Remove(dot, out DispatcherTimer? timer))
        {
            timer.Stop();
            TaoMotion.CancelFade(dot);
        }
    }

    private void DisposePendingLaunches()
    {
        foreach (PendingLaunch pending in _pendingLaunches.Values)
            pending.Timeout?.Stop();
        _pendingLaunches.Clear();
        if (_pendingFadeTimers != null)
        {
            foreach (DispatcherTimer timer in _pendingFadeTimers.Values)
                timer.Stop();
            _pendingFadeTimers.Clear();
        }
    }
}

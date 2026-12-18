using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using TaoView.Models;
using TaoView.Controls.Magic;
using TaoView.Controls.Motion;

namespace TaoView.Views;

/// <summary>
/// Keyboard navigation for the type-to-search overlay (F7): one shared selection model for
/// arrow keys and pointer hover, Enter opens the selected match instead of always the first.
/// </summary>
public partial class WidgetsWindow
{
    private int _searchSelectedIndex;

    private void MoveSearchSelection(int delta)
    {
        if (_searchMatches.Count == 0) return;
        int next = (_searchSelectedIndex + delta) % _searchMatches.Count;
        if (next < 0) next += _searchMatches.Count;
        SelectSearchIndex(next);
    }

    private void SelectSearchIndex(int index)
    {
        _searchSelectedIndex = index;
        ApplySearchRowHighlight();
    }

    private void ApplySearchRowHighlight()
    {
        int rowIndex = 0;
        foreach (UIElement child in DesktopSearchResultsPanel.Children)
        {
            if (child is not Border row) continue;
            bool selected = rowIndex == _searchSelectedIndex && rowIndex < _searchMatches.Count;
            row.Background = selected ? TileHoverBg : System.Windows.Media.Brushes.Transparent;
            rowIndex++;
        }
    }

    private void OpenSelectedSearchMatch()
    {
        if (_searchMatches.Count == 0) return;
        int index = System.Math.Clamp(_searchSelectedIndex, 0, _searchMatches.Count - 1);
        string path = _searchMatches[index].FullPath;
        CloseDesktopSearch();
        _services.DesktopItems.OpenItem(path);
    }

    // ---- F3 / M03: persistent post-placement undo for auto-committed magic widgets.
    // Lives on RootLayer (outside DesktopCanvas) so canvas rebuilds never destroy the undo affordance.

    private Guid _undoableMagicWidgetId;
    private int _magicUndoGen;
    private System.Windows.Threading.DispatcherTimer? _magicUndoTimer;

    private void OfferMagicPlacementUndo(Guid widgetId)
    {
        _undoableMagicWidgetId = widgetId;
        _magicUndoGen++;
        MagicUndoToastText.Text = "魔法组件已落位";
        MagicUndoToastHost.Visibility = Visibility.Visible;
        TaoMotion.PlayEnter(MagicUndoToastHost, fromOffsetX: 0, fromOffsetY: 6, duration: TaoDuration.Snappy);

        _magicUndoTimer ??= CreateMagicUndoTimer();
        _magicUndoTimer.Stop();
        _magicUndoTimer.Start();
    }

    private async void MagicUndoToastBtn_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        Guid targetId = _undoableMagicWidgetId;
        HideMagicUndoToast();
        if (targetId == Guid.Empty) return;

        try
        {
            var res = await _services.MagicWidgets.ChangeAsync(new MagicChangeRequest(targetId, MagicEdit.Delete));
            ShowMagicCreatorBriefNotice(res.Outcome == MagicOutcome.Ok ? "已撤销落位" : (res.ErrorMessage ?? "撤销失败，可在设置中删除"), isWarning: res.Outcome != MagicOutcome.Ok);
        }
        catch (Exception ex)
        {
            ShowMagicCreatorBriefNotice(Services.TaoErrorText.Compose("撤销失败", ex), isWarning: true);
        }
    }

    private void MagicUndoToastClose_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        HideMagicUndoToast();
    }

    private void HideMagicUndoToast()
    {
        _magicUndoGen++;
        _magicUndoTimer?.Stop();
        MagicUndoToastHost.Visibility = Visibility.Collapsed;
    }

    private System.Windows.Threading.DispatcherTimer CreateMagicUndoTimer()
    {
        var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(10) };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            MagicUndoToastHost.Visibility = Visibility.Collapsed;
        };
        return timer;
    }

    // ---- M04: Determine target desktop page BEFORE rendering either icons or cards.
    private int ComputeTotalDesktopPages(TaoViewConfig cfg, int totalCols, int totalRows, int minTotalPages)
    {
        if (!cfg.DesktopZones.EnableDesktopZones)
            return Math.Max(1, minTotalPages);

        var dz = cfg.DesktopZones;
        int maxRowsPerCol = Math.Clamp(totalRows / 6, 4, 7);
        int maxLeftCols = 5;
        int page0Capacity = Math.Clamp(dz.MaxFirstPageIcons, 10, maxRowsPerCol * maxLeftCols);

        var customCardPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var fc in dz.FileCards.Where(c => !c.IsOverflowAutoCard))
        {
            foreach (var p in fc.FilePaths) customCardPaths.Add(p);
        }
        var explicitOverflowPaths = new HashSet<string>(dz.OverflowStoredPaths ?? new List<string>(), StringComparer.OrdinalIgnoreCase);

        int looseCount = 0;
        int explicitOverflowCount = 0;
        foreach (var item in _services.DesktopItems.Items)
        {
            if (customCardPaths.Contains(item.FullPath)) continue;
            if (explicitOverflowPaths.Contains(item.FullPath)) explicitOverflowCount++;
            else looseCount++;
        }

        bool hasOverflow = looseCount > page0Capacity || explicitOverflowCount > 0;
        int visibleHeroCount = hasOverflow ? Math.Max(1, page0Capacity - 2) : looseCount;
        int overflowCount = explicitOverflowCount + Math.Max(0, looseCount - visibleHeroCount);
        int overflowPerPage = Math.Max(15, maxRowsPerCol * maxLeftCols);
        int iconPages = hasOverflow ? 1 + (int)Math.Ceiling((double)overflowCount / overflowPerPage) : 1;
        return Math.Max(iconPages, Math.Max(1, minTotalPages));
    }

    internal static int ResolveTargetDesktopPage(
        int currentPage,
        int totalPages,
        Guid? pendingRevealWidgetId,
        IReadOnlyList<DesktopCardConfig> cards,
        Func<Guid, bool>? hasStudioReveal = null)
    {
        int safeTotal = Math.Max(1, totalPages);
        int resolved = Math.Clamp(currentPage, 0, safeTotal - 1);

        if (pendingRevealWidgetId.HasValue)
        {
            var revealCard = cards.FirstOrDefault(c =>
                c.Enabled && c.Type == WidgetCardType.MagicWidget &&
                Guid.TryParse(c.MagicWidgetId, out var rid) && rid == pendingRevealWidgetId.Value);
            if (revealCard != null && revealCard.PageId >= 0 && revealCard.PageId < safeTotal)
                return revealCard.PageId;
        }

        if (hasStudioReveal is not null)
        {
            var studioCard = cards.FirstOrDefault(c =>
                c.Enabled && c.Type == WidgetCardType.MagicWidget &&
                Guid.TryParse(c.MagicWidgetId, out var rid) && hasStudioReveal(rid) &&
                c.PageId >= 0 && c.PageId < safeTotal);
            if (studioCard != null)
                return studioCard.PageId;
        }

        return resolved;
    }
}

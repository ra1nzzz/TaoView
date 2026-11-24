using TaoView.Models;

namespace TaoView.Services.Magic;

/// <summary>
/// Right-column-first micro-grid placement engine (u = 17.35 DIP).
/// Protects left bare-icon area (Col 0..25 on page 0) and FileCards, aligns right-side Magic widgets
/// using negative column offsets (-17, -8, -35, -26) so 1080p <-> 2K <-> 4K switches stay right-edge aligned!
/// </summary>
internal static class MagicPlacement
{
    private const double MarginLeft = 26.0;
    private const double MarginRight = 26.0;
    private const double MarginTop = 26.0;
    private const double MarginBottom = 96.0;

    private readonly record struct GridRect(int Col, int Row, int SpanCols, int SpanRows)
    {
        public bool Intersects(GridRect other, int buffer = 1) =>
            Col < other.Col + other.SpanCols + buffer &&
            Col + SpanCols + buffer > other.Col &&
            Row < other.Row + other.SpanRows + buffer &&
            Row + SpanRows + buffer > other.Row;
    }

    public static (int PageId, int Col, int Row, int SpanCols, int SpanRows) FindBestSlot(
        TaoViewConfig cfg,
        DisplayInfo display,
        MagicSize size,
        string? excludeCardId = null)
    {
        var (spanCols, spanRows) = size.ToGridSpan();
        double cfgU = Math.Clamp(cfg.DesktopZones.MicroGridUnitDip, 14.0, 22.0);
        double topOffset = cfg.TopBar.Enabled ? cfg.TopBar.Height : 0.0;
        double canvasW = Math.Max(640, display.BoundsDip.Width);
        double canvasH = Math.Max(420, display.BoundsDip.Height - topOffset);

        // Carbon P1-R2-1: Sync neededRows calculation with WidgetsWindow.ComputeGridMetrics()
        int maxActiveEndRow = 26;
        foreach (var c in cfg.Widgets.Cards)
        {
            if (!c.Enabled) continue;
            int sr = Math.Clamp(c.SpanRows > 0 ? c.SpanRows : 8, 4, 30);
            maxActiveEndRow = Math.Max(maxActiveEndRow, Math.Max(0, c.Row) + sr);
        }
        foreach (var fc in cfg.DesktopZones.FileCards)
        {
            maxActiveEndRow = Math.Max(maxActiveEndRow, Math.Max(0, fc.Row) + Math.Max(8, fc.SpanRows));
        }
        int neededRows = Math.Clamp(maxActiveEndRow, 26, 36);
        double availH = Math.Max(360.0, canvasH - MarginTop - MarginBottom);
        double maxFitU = availH / neededRows;
        double u = Math.Clamp(Math.Min(cfgU, maxFitU), 12.0, 22.0);

        int totalCols = Math.Max(48, (int)Math.Floor((canvasW - MarginLeft - MarginRight) / u));
        int totalRows = Math.Max(neededRows, (int)Math.Floor(availH / u));

        // Build preferred right-to-left column slots: [totalCols-17, totalCols-35, totalCols-53, ...]
        var candidateCols = new List<int>();
        for (int groupRight = totalCols - 17; groupRight >= 0; groupRight -= 18)
        {
            if (spanCols <= 8)
            {
                // For 8x8 cards, pack neatly into the same 17-col column pair: left slot (groupRight) and right slot (groupRight+9)
                int leftSlot = groupRight;
                int rightSlot = groupRight + 9;
                if (leftSlot >= 0 && leftSlot + spanCols <= totalCols) candidateCols.Add(leftSlot);
                if (rightSlot >= 0 && rightSlot + spanCols <= totalCols) candidateCols.Add(rightSlot);
            }
            else
            {
                if (groupRight >= 0 && groupRight + spanCols <= totalCols) candidateCols.Add(groupRight);
            }
        }

        // Preferred aligned rows (0, 9, 18, 27, 36, 45...) followed by all remaining rows
        var candidateRows = new List<int>();
        for (int r = 0; r + spanRows <= totalRows; r += 9) candidateRows.Add(r);
        for (int r = 0; r + spanRows <= totalRows; r++)
        {
            if (r % 9 != 0) candidateRows.Add(r);
        }

        for (int page = 0; page <= 4; page++)
        {
            var occupied = CollectOccupiedRects(cfg, page, totalCols, excludeCardId);

            // On page 0, protect left bare-icon area (Col 0..25) during first pass
            int minSafeCol = page == 0 && cfg.DesktopZones.OpenGridMode ? Math.Min(26, Math.Max(0, totalCols - 36)) : 0;

            foreach (int col in candidateCols)
            {
                if (col < minSafeCol) continue;
                foreach (int row in candidateRows)
                {
                    var probe = new GridRect(col, row, spanCols, spanRows);
                    if (!occupied.Any(o => o.Intersects(probe, buffer: 1)))
                    {
                        int persistedCol = col >= totalCols - 36 ? col - totalCols : col;
                        return (page, persistedCol, row, spanCols, spanRows);
                    }
                }
            }
        }

        // Fallback on next page right column top
        return (1, -spanCols, 0, spanCols, spanRows);
    }

    private static List<GridRect> CollectOccupiedRects(
        TaoViewConfig cfg,
        int pageId,
        int totalCols,
        string? excludeCardId)
    {
        var list = new List<GridRect>();

        foreach (var card in cfg.Widgets.Cards)
        {
            if (!card.Enabled) continue;
            if (!string.IsNullOrEmpty(excludeCardId) && string.Equals(card.Id, excludeCardId, StringComparison.OrdinalIgnoreCase))
                continue;
            // Standard widgets stay pinned across all pages in WidgetsWindow; only MagicWidget cards are page-scoped
            if (card.Type == WidgetCardType.MagicWidget && card.PageId != pageId) continue;

            int resolvedCol = card.Col < 0 ? Math.Max(0, totalCols + card.Col) : card.Col;
            int sc = Math.Clamp(card.SpanCols > 0 ? card.SpanCols : 17, 4, 40);
            int sr = Math.Clamp(card.SpanRows > 0 ? card.SpanRows : 8, 4, 30);
            list.Add(new GridRect(resolvedCol, Math.Max(0, card.Row), sc, sr));
        }

        // FileCards & overflow card persist across pages, so avoid them on every page
        foreach (var fc in cfg.DesktopZones.FileCards)
        {
            int resolvedCol = fc.Col < 0 ? Math.Max(0, totalCols + fc.Col) : fc.Col;
            list.Add(new GridRect(resolvedCol, Math.Max(0, fc.Row), Math.Max(8, fc.SpanCols), Math.Max(8, fc.SpanRows)));
        }
        if (cfg.DesktopZones.OverflowCardCol >= 0 && cfg.DesktopZones.OverflowCardRow >= 0)
        {
            list.Add(new GridRect(cfg.DesktopZones.OverflowCardCol, cfg.DesktopZones.OverflowCardRow, 8, 8));
        }

        return list;
    }
}

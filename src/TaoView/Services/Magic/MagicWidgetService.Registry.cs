using System.Collections.Immutable;
using System.IO;
using TaoView.Models;
using TaoView.Services.Magic;

namespace TaoView.Services;

public sealed partial class MagicWidgetService
{
    private void LoadInstalledFromDisk()
    {
        var nowUtc = DateTimeOffset.UtcNow;
        lock (_lock)
        {
            _records.Clear();
            foreach (Guid id in _store.EnumerateStoredWidgetIds())
            {
                if (_records.Count >= MaxInstalledWidgets) break;
                if (!_store.TryLoadWidget(id, out string manifestJson, out var meta)) continue;

                if (meta.Surface == MagicSurface.TopBar && meta.TopBarSlot != MagicTopBarSlot.Center)
                {
                    meta.TopBarSlot = MagicTopBarSlot.Center;
                    _store.SaveMetaSafe(id, meta);
                }

                var compiled = MagicValidator.ValidateAndCompile(
                    manifestJson, id, null, meta.Surface,
                    meta.Surface == MagicSurface.TopBar ? MagicTopBarSlot.Center : meta.TopBarSlot,
                    _config.Current.LocalApi.Port);
                if (compiled.Outcome != MagicOutcome.Ok || compiled.Value is null) continue;

                var plan = compiled.Value;
                var state = _store.LoadStateOrDefault(id, plan, nowUtc);
                bool wasRendererCctorBug = !string.IsNullOrEmpty(meta.TrippedReason) &&
                    (meta.TrippedReason.Contains("type initializer for 'TaoView.Controls.Magic.MagicWidgetRenderer'", StringComparison.OrdinalIgnoreCase) ||
                     meta.TrippedReason.Contains("TypeInitializationException", StringComparison.OrdinalIgnoreCase));
                if (wasRendererCctorBug)
                {
                    meta.TrippedDigest = null;
                    meta.TrippedReason = null;
                    _store.SaveMetaSafe(id, meta);
                }
                bool tripped = !string.IsNullOrEmpty(meta.TrippedDigest) &&
                               string.Equals(meta.TrippedDigest, plan.Digest, StringComparison.OrdinalIgnoreCase);

                var rec = new InstalledRecord
                {
                    WidgetId = id,
                    Meta = meta,
                    Plan = plan,
                    State = state,
                    Health = tripped ? MagicHealth.Tripped : MagicHealth.Healthy
                };
                if (tripped && !string.IsNullOrEmpty(meta.TrippedReason))
                {
                    rec.RecentIssues.Add(new MagicIssue("CIRCUIT_TRIPPED", "$", meta.TrippedReason));
                }
                InitializeDefaultSources(rec);
                _records[id] = rec;
            }

            var enabledTopBars = _records.Values
                .Where(r => r.Meta.Surface == MagicSurface.TopBar && r.Meta.Enabled)
                .OrderByDescending(r => r.Meta.UpdatedUtc)
                .ToList();
            for (int i = MaxEnabledTopBarItems; i < enabledTopBars.Count; i++)
            {
                enabledTopBars[i].Meta.Enabled = false;
                _store.SaveMetaSafe(enabledTopBars[i].WidgetId, enabledTopBars[i].Meta);
            }
        }

        // Self-heal desktop card entries for previously enabled Magic Widgets whose config.json entry was lost
        List<InstalledRecord>? missingDesktopCards = null;
        var curCfg = _config.Current;
        var cardMap = BuildMagicCardMap(curCfg);
        int curEnabledMagic = 0;
        foreach (var c in curCfg.Widgets.Cards)
        {
            if (c.Type == WidgetCardType.MagicWidget && c.Enabled) curEnabledMagic++;
        }

        lock (_lock)
        {
            foreach (var rec in _records.Values.OrderBy(r => r.Meta.Order).ThenByDescending(r => r.Meta.UpdatedUtc))
            {
                if (rec.Meta.Surface != MagicSurface.Widget || !rec.Meta.Enabled) continue;
                if (cardMap.ContainsKey(rec.WidgetIdHex)) continue;
                if (curEnabledMagic >= MaxEnabledWidgets) break;
                missingDesktopCards ??= new List<InstalledRecord>(4);
                missingDesktopCards.Add(rec);
                curEnabledMagic++;
            }
        }

        if (missingDesktopCards is { Count: > 0 })
        {
            Interlocked.Increment(ref _suppressConfigRebuildDepth);
            try
            {
                _config.Update(cfg =>
                {
                    int enabledMagic = cfg.Widgets.Cards.Count(c => c.Type == WidgetCardType.MagicWidget && c.Enabled);
                    foreach (var rec in missingDesktopCards)
                    {
                        if (FindCardByHex(cfg, rec.WidgetIdHex) is null && enabledMagic >= MaxEnabledWidgets) break;
                        EnsureDesktopCardInConfig(cfg, rec, enableWidgetsIfDisabled: false);
                        enabledMagic = cfg.Widgets.Cards.Count(c => c.Type == WidgetCardType.MagicWidget && c.Enabled);
                    }
                });
            }
            catch { }
            finally
            {
                Interlocked.Decrement(ref _suppressConfigRebuildDepth);
            }
        }

        RebuildInstalledListAndNotify();
    }

    private void OnConfigChanged(TaoViewConfig cfg)
    {
        if (Volatile.Read(ref _suppressConfigRebuildDepth) > 0) return;

        // Fast skip: if no installed Widget-surface records exist, config edits cannot change Installed entries
        bool hasWidgetRecords = false;
        lock (_lock)
        {
            foreach (var r in _records.Values)
            {
                if (r.Meta.Surface == MagicSurface.Widget)
                {
                    hasWidgetRecords = true;
                    break;
                }
            }
        }
        if (!hasWidgetRecords) return;

        RebuildInstalledListAndNotify(onlyIfChanged: true);
    }

    private void RebuildInstalledListAndNotify(bool onlyIfChanged = false)
    {
        var cardMap = BuildMagicCardMap(_config.Current);

        InstalledRecord[] ordered;
        lock (_lock)
        {
            int count = _records.Count;
            if (count == 0)
            {
                ordered = Array.Empty<InstalledRecord>();
            }
            else
            {
                ordered = new InstalledRecord[count];
                int idx = 0;
                foreach (var r in _records.Values) ordered[idx++] = r;
            }
        }

        if (ordered.Length > 1)
        {
            Array.Sort(ordered, static (a, b) =>
            {
                int cmp = a.Meta.Surface.CompareTo(b.Meta.Surface);
                if (cmp != 0) return cmp;
                cmp = a.Meta.Order.CompareTo(b.Meta.Order);
                if (cmp != 0) return cmp;
                return b.Meta.UpdatedUtc.CompareTo(a.Meta.UpdatedUtc);
            });
        }

        ImmutableArray<MagicEntry> list;
        if (ordered.Length == 0)
        {
            list = ImmutableArray<MagicEntry>.Empty;
        }
        else
        {
            var builder = ImmutableArray.CreateBuilder<MagicEntry>(ordered.Length);
            for (int i = 0; i < ordered.Length; i++)
            {
                builder.Add(BuildEntry(ordered[i], cardMap));
            }
            list = builder.MoveToImmutable();
        }

        if (onlyIfChanged && list.SequenceEqual(_installed))
            return;

        _installed = list;
        DispatchUi(() => InstalledChanged?.Invoke(list));
    }

    private MagicEntry BuildEntry(InstalledRecord rec, Dictionary<string, DesktopCardConfig>? cardMap = null)
    {
        DesktopCardConfig? card = null;
        if (rec.Meta.Surface == MagicSurface.Widget)
        {
            if (cardMap is not null)
                cardMap.TryGetValue(rec.WidgetIdHex, out card);
            else
                card = FindCardByHex(_config.Current, rec.WidgetIdHex);
        }

        bool enabled = rec.Meta.Surface == MagicSurface.Widget
            ? (card?.Enabled ?? false)
            : rec.Meta.Enabled;

        return new MagicEntry(
            WidgetId: rec.WidgetId,
            CardId: card?.Id ?? rec.Meta.CardId,
            Revision: rec.Meta.Revision,
            Title: rec.Plan.Title,
            Subtitle: rec.Plan.Subtitle,
            Icon: rec.Plan.Icon,
            AccentColor: rec.Plan.AccentColor,
            Size: rec.Plan.Size,
            Enabled: enabled,
            Health: rec.Health,
            HasDataSources: rec.Plan.DataSources.Count > 0,
            Provider: rec.Meta.Provider,
            UpdatedUtc: rec.Meta.UpdatedUtc,
            Surface: rec.Meta.Surface,
            TopBarSlot: rec.Meta.Surface == MagicSurface.TopBar ? MagicTopBarSlot.Center : rec.Meta.TopBarSlot,
            Order: rec.Meta.Order,
            DockSpec: BuildDockSpec(rec, isPreview: false),
            HideWhenIdle: rec.Plan.HideWhenIdle,
            IsWideTextTopBar: rec.Plan.IsWideTextTopBar);
    }

    private MagicDockItemSpec? BuildDockSpec(InstalledRecord rec, bool isPreview)
    {
        if (rec.Meta.Surface != MagicSurface.Dock) return null;

        string? assetFullPath = null;
        string? assetFileName = null;
        if (!string.IsNullOrWhiteSpace(rec.Meta.DockAssetFile))
        {
            if (isPreview && Path.IsPathRooted(rec.Meta.DockAssetFile))
            {
                assetFullPath = File.Exists(rec.Meta.DockAssetFile) ? rec.Meta.DockAssetFile : null;
                assetFileName = Path.GetFileName(rec.Meta.DockAssetFile);
            }
            else
            {
                assetFileName = Path.GetFileName(rec.Meta.DockAssetFile);
                string candidate = Path.Combine(_store.GetWidgetDir(rec.WidgetId), assetFileName);
                assetFullPath = File.Exists(candidate) ? candidate : null;
            }
        }

        return new MagicDockItemSpec(
            FrameStyle: rec.Meta.DockFrameStyle,
            AssetFileName: assetFileName,
            AssetFullPath: assetFullPath,
            Tooltip: rec.Meta.DockTooltip ?? rec.Plan.DockSpec?.Tooltip ?? rec.Plan.Title,
            BadgeText: rec.Meta.DockBadge ?? rec.Plan.DockSpec?.BadgeText,
            IsAnimatedGif: rec.Meta.DockIsAnimatedGif || (assetFileName?.EndsWith(".gif", StringComparison.OrdinalIgnoreCase) ?? false));
    }

    private static Dictionary<string, DesktopCardConfig> BuildMagicCardMap(TaoViewConfig cfg)
    {
        var cards = cfg.Widgets.Cards;
        var map = new Dictionary<string, DesktopCardConfig>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < cards.Count; i++)
        {
            var c = cards[i];
            if (c.Type == WidgetCardType.MagicWidget && !string.IsNullOrEmpty(c.MagicWidgetId))
            {
                map.TryAdd(c.MagicWidgetId, c);
            }
        }
        return map;
    }

    private static DesktopCardConfig? FindCardByHex(TaoViewConfig cfg, string widgetIdHex)
    {
        var cards = cfg.Widgets.Cards;
        for (int i = 0; i < cards.Count; i++)
        {
            var c = cards[i];
            if (c.Type == WidgetCardType.MagicWidget &&
                string.Equals(c.MagicWidgetId, widgetIdHex, StringComparison.OrdinalIgnoreCase))
            {
                return c;
            }
        }
        return null;
    }

    private void EnsureDesktopCardInConfig(TaoViewConfig cfg, InstalledRecord rec, bool enableWidgetsIfDisabled)
    {
        if (enableWidgetsIfDisabled && !cfg.Widgets.Enabled)
            cfg.Widgets.Enabled = true;

        var existing = FindCardByHex(cfg, rec.WidgetIdHex);
        var (defSpanCols, defSpanRows) = rec.Plan.Size.ToGridSpan();
        if (existing is not null)
        {
            if (existing.SpanCols <= 0 || existing.SpanRows <= 0)
            {
                existing.SpanCols = defSpanCols;
                existing.SpanRows = defSpanRows;
            }
            if (existing.Width <= 0 || existing.Height <= 0)
            {
                existing.Width = Math.Round(existing.SpanCols * TaoTokens.MicroGridUnitDip);
                existing.Height = Math.Round(existing.SpanRows * TaoTokens.MicroGridUnitDip);
            }
            existing.Enabled = true;
            return;
        }

        var (page, col, row, sc, sr) = MagicPlacement.FindBestSlot(cfg, _shell.PrimaryDisplay, rec.Plan.Size);
        string cardId = string.IsNullOrWhiteSpace(rec.Meta.CardId)
            ? $"card-magic-{rec.WidgetIdHex}"
            : rec.Meta.CardId;
        cfg.Widgets.Cards.Add(new DesktopCardConfig
        {
            Id = cardId,
            Type = WidgetCardType.MagicWidget,
            MagicWidgetId = rec.WidgetIdHex,
            Enabled = true,
            PageId = page,
            Col = col,
            Row = row,
            SpanCols = sc,
            SpanRows = sr,
            Width = Math.Round(sc * TaoTokens.MicroGridUnitDip),
            Height = Math.Round(sr * TaoTokens.MicroGridUnitDip),
            Opacity = 0.80
        });
    }

    private static void InitializeDefaultSources(InstalledRecord rec)
    {
        rec.Sources.Clear();
        foreach (var (id, spec) in rec.Plan.DataSources)
        {
            rec.Sources[id] = MagicSourceBroker.CreateDefaultSnapshot(spec, isLoading: false);
        }
        rec.SourceRevision++;
    }
}

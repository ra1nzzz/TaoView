using System.Buffers;
using System.IO;
using System.Runtime.InteropServices;
using TaoView.Models;
using TaoView.Native;

namespace TaoView.Services;

/// <summary>
/// Watches user + common desktop folders with incremental FileSystemWatcher reconciliation
/// backed by <see cref="DesktopItemIndex"/>, resolves .lnk targets and icons on demand,
/// classifies items into persistent glass Desktop Zones, and supports file/uninstall operations.
/// </summary>
public sealed partial class DesktopItemsService : IDesktopItemsService, IDisposable
{
    private const int WatcherDebounceMs = 280;
    private const int WatcherMaxWaitMs = 1500;

    private readonly IConfigService _config;
    private readonly IIconExtractor _iconExtractor;
    private readonly Func<string, string, IReadOnlyDictionary<string, string>?, bool>? _capabilityActionInvoker;
    private readonly List<FileSystemWatcher> _watchers = new();
    private readonly DesktopItemIndex _index = new();
    private readonly System.Threading.Timer _debounceTimer;
    private readonly object _debounceLock = new();
    private readonly string _userDesktop;
    private readonly string _commonDesktop;

    private bool _debouncePending;
    private long _firstPendingTickMs;
    private int _reconciling;
    private bool _trailingReconcile;
    private bool _trailingFullScan;
    private volatile bool _disposed;
    private volatile IReadOnlyList<DesktopFileItem> _items = Array.Empty<DesktopFileItem>();

    public IReadOnlyList<DesktopFileItem> Items => _items;
    public event Action<IReadOnlyList<DesktopFileItem>>? ItemsChanged;

    public DesktopItemsService(
        IConfigService config,
        IIconExtractor iconExtractor,
        Func<string, string, IReadOnlyDictionary<string, string>?, bool>? capabilityActionInvoker = null)
    {
        _config = config;
        _iconExtractor = iconExtractor;
        _capabilityActionInvoker = capabilityActionInvoker;
        _userDesktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        _commonDesktop = Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory);
        _debounceTimer = new System.Threading.Timer(_ => ReconcileIncremental(), null, Timeout.Infinite, Timeout.Infinite);

        SetupWatchers();
        // Stage initial scan off the synchronous constructor path so startup remains responsive
        _debounceTimer.Change(0, Timeout.Infinite);
    }

    public void RefreshNow()
    {
        if (_disposed) return;
        _index.InvalidateIcons();
        ExecuteReconcile(forceFullScan: true);
    }

    internal void ReprojectAndPublish()
    {
        if (_disposed) return;
        try
        {
            var result = _index.ReprojectFromConfig(_config.Current.DesktopZones, _iconExtractor);
            PublishItems(result);
        }
        catch
        {
        }
    }

    private void ReconcileIncremental()
    {
        lock (_debounceLock)
        {
            _debouncePending = false;
        }
        ExecuteReconcile(forceFullScan: false);
    }

    private void ExecuteReconcile(bool forceFullScan)
    {
        if (_disposed) return;
        if (Interlocked.Exchange(ref _reconciling, 1) == 1)
        {
            lock (_debounceLock)
            {
                _trailingReconcile = true;
                if (forceFullScan) _trailingFullScan = true;
            }
            return;
        }

        bool currentFull = forceFullScan;
        try
        {
            while (!_disposed)
            {
                try
                {
                    var result = _index.ReconcilePending(
                        _userDesktop,
                        _commonDesktop,
                        _config.Current.DesktopZones,
                        _iconExtractor,
                        forceFullScan: currentFull);
                    PublishItems(result);
                }
                catch
                {
                }

                lock (_debounceLock)
                {
                    if (!_trailingReconcile || _disposed)
                        return;
                    currentFull = _trailingFullScan;
                    _trailingReconcile = false;
                    _trailingFullScan = false;
                }
            }
        }
        finally
        {
            Interlocked.Exchange(ref _reconciling, 0);
        }
    }

    private void PublishItems(IReadOnlyList<DesktopFileItem> result)
    {
        _items = result;
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is not null && !dispatcher.CheckAccess())
        {
            dispatcher.BeginInvoke(() => ItemsChanged?.Invoke(result));
        }
        else
        {
            ItemsChanged?.Invoke(result);
        }
    }

    private readonly struct LooseModeSortKey(DesktopFileItem item, bool isPinned, int origIndex)
    {
        public readonly DesktopFileItem Item = item;
        public readonly byte NotPinned = isPinned ? (byte)0 : (byte)1;
        public readonly int OrigIndex = origIndex;
    }

    private sealed class LooseModeComparer(DesktopSortMode sortMode) : IComparer<LooseModeSortKey>
    {
        public static readonly LooseModeComparer Name = new(DesktopSortMode.Name);
        public static readonly LooseModeComparer ModifiedDesc = new(DesktopSortMode.ModifiedDesc);
        public static readonly LooseModeComparer Category = new(DesktopSortMode.Category);
        public static readonly LooseModeComparer Default = new(DesktopSortMode.Default);

        public static LooseModeComparer For(DesktopSortMode mode) => mode switch
        {
            DesktopSortMode.Name => Name,
            DesktopSortMode.ModifiedDesc => ModifiedDesc,
            DesktopSortMode.Category => Category,
            _ => Default
        };

        public int Compare(LooseModeSortKey a, LooseModeSortKey b)
        {
            int c = a.NotPinned - b.NotPinned;
            if (c != 0) return c;
            c = CompareDesktopItems(a.Item, b.Item, sortMode);
            return c != 0 ? c : a.OrigIndex - b.OrigIndex;
        }
    }

    internal static List<DesktopFileItem> OrderLooseDesktopItems(
        IReadOnlyList<DesktopFileItem> allItems,
        DesktopZonesSettings dz,
        IReadOnlySet<string> customCardPaths,
        IReadOnlySet<string> explicitOverflowPaths)
    {
        int total = allItems.Count;
        if (total == 0) return new List<DesktopFileItem>(0);

        bool hasCustom = customCardPaths.Count > 0;
        bool hasOverflow = explicitOverflowPaths.Count > 0;
        var gridPositions = dz.IconGridPositions;
        bool hasGridPositions = gridPositions.Count > 0;

        if (dz.SortMode == DesktopSortMode.Default)
        {
            return OrderLooseDefaultBucketed(allItems, gridPositions, hasGridPositions, customCardPaths, hasCustom, explicitOverflowPaths, hasOverflow);
        }

        var rented = ArrayPool<LooseModeSortKey>.Shared.Rent(total);
        try
        {
            int count = 0;
            for (int i = 0; i < total; i++)
            {
                var item = allItems[i];
                string path = item.FullPath;
                if ((hasCustom && customCardPaths.Contains(path)) ||
                    (hasOverflow && explicitOverflowPaths.Contains(path)))
                    continue;
                bool pinned = hasGridPositions && gridPositions.ContainsKey(path);
                rented[count++] = new LooseModeSortKey(item, pinned, count);
            }

            if (count > 1) Array.Sort(rented, 0, count, LooseModeComparer.For(dz.SortMode));

            var result = new List<DesktopFileItem>(count);
            CollectionsMarshal.SetCount(result, count);
            var span = CollectionsMarshal.AsSpan(result);
            for (int i = 0; i < count; i++) span[i] = rented[i].Item;
            return result;
        }
        finally
        {
            ArrayPool<LooseModeSortKey>.Shared.Return(rented, clearArray: true);
        }
    }

    private static List<DesktopFileItem> OrderLooseDefaultBucketed(
        IReadOnlyList<DesktopFileItem> allItems,
        Dictionary<string, DesktopIconGridPosition> gridPositions,
        bool hasGridPositions,
        IReadOnlySet<string> customCardPaths,
        bool hasCustom,
        IReadOnlySet<string> explicitOverflowPaths,
        bool hasOverflow)
    {
        int total = allItems.Count;
        byte[] buckets = ArrayPool<byte>.Shared.Rent(total);
        long[] keys = ArrayPool<long>.Shared.Rent(total);
        int[] indices = ArrayPool<int>.Shared.Rent(total);

        try
        {
            Span<int> counts = stackalloc int[6];
            int looseCount = 0;

            for (int i = 0; i < total; i++)
            {
                var item = allItems[i];
                string path = item.FullPath;
                if ((hasCustom && customCardPaths.Contains(path)) ||
                    (hasOverflow && explicitOverflowPaths.Contains(path)))
                {
                    buckets[i] = 255;
                    continue;
                }

                int b = (hasGridPositions && gridPositions.ContainsKey(path) ? 0 : 3) +
                    (item.Category == DesktopItemCategory.App ? 0 : item.Category == DesktopItemCategory.Folder ? 1 : 2);
                buckets[i] = (byte)b;
                counts[b]++;
                looseCount++;
            }

            if (looseCount == 0) return new List<DesktopFileItem>(0);

            Span<int> starts = stackalloc int[6];
            Span<int> cursors = stackalloc int[6];
            int offset = 0;
            for (int b = 0; b < 6; b++)
            {
                starts[b] = offset;
                cursors[b] = offset;
                offset += counts[b];
            }

            for (int i = 0; i < total; i++)
            {
                byte b = buckets[i];
                if (b == 255) continue;
                int pos = cursors[b]++;
                keys[pos] = -allItems[i].LastModified.Ticks;
                indices[pos] = i;
            }

            for (int b = 0; b < 6; b++)
            {
                int len = counts[b];
                if (len <= 1) continue;
                int start = starts[b];
                Array.Sort(keys, indices, start, len);

                // Restore exact stable order on any equal-timestamp tie runs
                int end = start + len;
                for (int k = start; k < end - 1; k++)
                {
                    if (keys[k] != keys[k + 1]) continue;
                    int runEnd = k + 2;
                    while (runEnd < end && keys[runEnd] == keys[k]) runEnd++;
                    Array.Sort(indices, k, runEnd - k);
                    k = runEnd - 1;
                }
            }

            var result = new List<DesktopFileItem>(looseCount);
            CollectionsMarshal.SetCount(result, looseCount);
            var span = CollectionsMarshal.AsSpan(result);
            for (int i = 0; i < looseCount; i++)
            {
                span[i] = allItems[indices[i]];
            }
            return result;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buckets);
            ArrayPool<long>.Shared.Return(keys);
            ArrayPool<int>.Shared.Return(indices);
        }
    }

    internal static void RewritePathReferencesInConfig(DesktopZonesSettings dz, string oldPath, string? newPath)
    {
        if (dz is null || string.IsNullOrWhiteSpace(oldPath)) return;

        // 1. ItemZoneAssignments (O(1) fast path for OrdinalIgnoreCase dictionary)
        RewriteDictionaryKey(dz.ItemZoneAssignments, oldPath, newPath);

        // 2. IconGridPositions (O(1) fast path for OrdinalIgnoreCase dictionary)
        RewriteDictionaryKey(dz.IconGridPositions, oldPath, newPath);

        // 3. OverflowStoredPaths
        var overflow = dz.OverflowStoredPaths;
        for (int i = overflow.Count - 1; i >= 0; i--)
        {
            if (string.Equals(overflow[i], oldPath, StringComparison.OrdinalIgnoreCase))
            {
                if (string.IsNullOrEmpty(newPath))
                    overflow.RemoveAt(i);
                else
                    overflow[i] = newPath;
            }
        }

        // 4. Custom FileCards
        var cards = dz.FileCards;
        for (int c = 0; c < cards.Count; c++)
        {
            var paths = cards[c].FilePaths;
            for (int i = paths.Count - 1; i >= 0; i--)
            {
                if (string.Equals(paths[i], oldPath, StringComparison.OrdinalIgnoreCase))
                {
                    if (string.IsNullOrEmpty(newPath))
                        paths.RemoveAt(i);
                    else
                        paths[i] = newPath;
                }
            }
        }
    }

    private static void RewriteDictionaryKey<TValue>(Dictionary<string, TValue> dict, string oldPath, string? newPath)
    {
        if (dict.Count == 0) return;

        if (ReferenceEquals(dict.Comparer, StringComparer.OrdinalIgnoreCase))
        {
            if (dict.Remove(oldPath, out var val) && !string.IsNullOrEmpty(newPath))
            {
                dict[newPath] = val;
            }
            return;
        }

        List<string>? matches = null;
        string? singleMatch = null;
        foreach (string k in dict.Keys)
        {
            if (!string.Equals(k, oldPath, StringComparison.OrdinalIgnoreCase))
                continue;
            if (singleMatch is null && matches is null)
            {
                singleMatch = k;
            }
            else
            {
                if (matches is null)
                {
                    matches = new List<string>(2) { singleMatch! };
                    singleMatch = null;
                }
                matches.Add(k);
            }
        }

        if (singleMatch is not null)
        {
            if (dict.Remove(singleMatch, out var val) && !string.IsNullOrEmpty(newPath))
                dict[newPath] = val;
            return;
        }

        if (matches is not null)
        {
            for (int i = 0; i < matches.Count; i++)
            {
                if (dict.Remove(matches[i], out var val) && !string.IsNullOrEmpty(newPath))
                    dict[newPath] = val;
            }
        }
    }

    internal static int CompareDesktopItems(DesktopFileItem a, DesktopFileItem b, DesktopSortMode sortMode)
    {
        bool aPinned = a.GridCol >= 0 && a.GridRow >= 0;
        bool bPinned = b.GridCol >= 0 && b.GridRow >= 0;
        if (aPinned != bPinned) return aPinned ? -1 : 1;

        static int CategoryRank(DesktopItemCategory cat) => cat switch
        {
            DesktopItemCategory.App => 0,
            DesktopItemCategory.Folder => 1,
            DesktopItemCategory.Document => 2,
            DesktopItemCategory.Media => 3,
            _ => 4
        };

        switch (sortMode)
        {
            case DesktopSortMode.Name:
            {
                int nameCmp = string.Compare(a.DisplayName, b.DisplayName, StringComparison.CurrentCultureIgnoreCase);
                return nameCmp != 0 ? nameCmp : b.LastModified.CompareTo(a.LastModified);
            }
            case DesktopSortMode.ModifiedDesc:
            {
                int timeCmp = b.LastModified.CompareTo(a.LastModified);
                return timeCmp != 0 ? timeCmp : string.Compare(a.DisplayName, b.DisplayName, StringComparison.CurrentCultureIgnoreCase);
            }
            case DesktopSortMode.Category:
            {
                int catCmp = CategoryRank(a.Category).CompareTo(CategoryRank(b.Category));
                if (catCmp != 0) return catCmp;
                return string.Compare(a.DisplayName, b.DisplayName, StringComparison.CurrentCultureIgnoreCase);
            }
            default:
            {
                int rankCmp = CategoryRank(a.Category).CompareTo(CategoryRank(b.Category));
                if (rankCmp != 0) return rankCmp;
                int timeCmp = b.LastModified.CompareTo(a.LastModified);
                return timeCmp != 0 ? timeCmp : string.Compare(a.DisplayName, b.DisplayName, StringComparison.CurrentCultureIgnoreCase);
            }
        }
    }

    private void SetupWatchers()
    {
        AddWatcher(_userDesktop, isCommon: false);
        if (!string.Equals(_commonDesktop, _userDesktop, StringComparison.OrdinalIgnoreCase))
        {
            AddWatcher(_commonDesktop, isCommon: true);
        }
    }

    private void AddWatcher(string path, bool isCommon)
    {
        if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path)) return;
        try
        {
            var w = new FileSystemWatcher(path)
            {
                IncludeSubdirectories = false,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite,
                EnableRaisingEvents = true
            };
            w.Created += (_, e) => { _index.RecordCreated(e.FullPath, isCommon); ScheduleRefresh(); };
            w.Deleted += (_, e) => { _index.RecordDeleted(e.FullPath); ScheduleRefresh(); };
            w.Renamed += (_, e) => { _index.RecordRenamed(e.OldFullPath, e.FullPath, isCommon); ScheduleRefresh(); };
            w.Changed += (_, e) => { _index.RecordChanged(e.FullPath, isCommon); ScheduleRefresh(); };
            w.Error += (_, _) => { _index.RecordOverflow(); ScheduleRefresh(); };
            _watchers.Add(w);
        }
        catch
        {
            // Ignore watcher creation errors
        }
    }

    private void ScheduleRefresh()
    {
        if (_disposed) return;
        long now = Environment.TickCount64;
        lock (_debounceLock)
        {
            if (!_debouncePending)
            {
                _debouncePending = true;
                _firstPendingTickMs = now;
            }

            long remaining = WatcherMaxWaitMs - (now - _firstPendingTickMs);
            int delay = remaining <= 0 ? 0 : Math.Min(WatcherDebounceMs, (int)remaining);
            try { _debounceTimer.Change(delay, Timeout.Infinite); } catch (ObjectDisposedException) { }
        }
    }

    private bool IsCommonDesktopPath(string fullPath) =>
        !string.IsNullOrEmpty(_commonDesktop) &&
        !string.Equals(_commonDesktop, _userDesktop, StringComparison.OrdinalIgnoreCase) &&
        fullPath.StartsWith(_commonDesktop, StringComparison.OrdinalIgnoreCase);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _debounceTimer.Dispose();
        for (int i = 0; i < _watchers.Count; i++)
        {
            _watchers[i].EnableRaisingEvents = false;
            _watchers[i].Dispose();
        }
        _watchers.Clear();
    }
}

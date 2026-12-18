using System.IO;
using System.Windows.Media;
using TaoView.Models;
using TaoView.Native;

namespace TaoView.Services;

/// <summary>
/// Incremental desktop filesystem index maintaining cached file metadata, resolved shortcut targets,
/// icon references, and O(1) zone lookup tables so single-file FileSystemWatcher mutations avoid
/// full directory rescans and unaffected shortcut/icon work.
/// </summary>
internal sealed class DesktopItemIndex
{
    private static readonly HashSet<string> DocExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".pdf", ".doc", ".docx", ".xls", ".xlsx", ".ppt", ".pptx", ".txt", ".md", ".csv", ".json", ".xml", ".rtf"
    };

    private static readonly HashSet<string> MediaExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".gif", ".webp", ".bmp", ".svg", ".mp4", ".mkv", ".avi", ".mov", ".mp3", ".wav", ".flac"
    };

    private static readonly HashSet<string> AppExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".lnk", ".url", ".exe", ".bat", ".cmd", ".appref-ms"
    };

    private sealed class IndexedEntry
    {
        public required string FullPath { get; init; }
        public required string Name { get; init; }
        public required string DisplayName { get; init; }
        public required string Extension { get; init; }
        public required bool IsDirectory { get; init; }
        public required bool IsCommonDesktop { get; init; }
        public required DesktopItemCategory Category { get; init; }
        public required DateTime LastModified { get; set; }
        public required long LastWriteUtcTicks { get; set; }
        public required long FileLength { get; set; }
        public string? ShortcutTargetPath { get; set; }
        public ImageSource? Icon { get; set; }
        public double IconFillRatio { get; set; }
        public bool IconDirty { get; set; }
    }

    private readonly struct ZoneLookup
    {
        public readonly HashSet<string> ValidZoneIds;
        public readonly Dictionary<DesktopItemCategory, string> DefaultByCategory;
        public readonly string FallbackZoneId;

        public ZoneLookup(IReadOnlyList<DesktopZoneConfig> zones)
        {
            ValidZoneIds = new HashSet<string>(zones.Count, StringComparer.Ordinal);
            DefaultByCategory = new Dictionary<DesktopItemCategory, string>(6);
            string? otherZoneId = null;

            for (int i = 0; i < zones.Count; i++)
            {
                var z = zones[i];
                ValidZoneIds.Add(z.Id);
                DefaultByCategory.TryAdd(z.DefaultCategory, z.Id);
                if (z.DefaultCategory == DesktopItemCategory.Other && otherZoneId is null)
                    otherZoneId = z.Id;
            }

            FallbackZoneId = otherZoneId ?? (zones.Count > 0 ? zones[0].Id : "zone-apps");
        }

        public string ResolveZoneId(
            string fullPath,
            DesktopItemCategory category,
            IReadOnlyDictionary<string, string> assignments)
        {
            if (assignments.TryGetValue(fullPath, out var assigned) && ValidZoneIds.Contains(assigned))
                return assigned;
            if (DefaultByCategory.TryGetValue(category, out var byCat))
                return byCat;
            return FallbackZoneId;
        }
    }

    private readonly object _gate = new();
    private readonly Dictionary<string, IndexedEntry> _entries = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, bool> _pendingUpserts = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _pendingDeletes = new(StringComparer.OrdinalIgnoreCase);

    private bool _hasCompletedInitialScan;
    private bool _requiresFullScan = true;
    private bool _iconsInvalidated;
    private long _snapshotGeneration;

    public long SnapshotGeneration => Interlocked.Read(ref _snapshotGeneration);

    public int EntryCount
    {
        get { lock (_gate) return _entries.Count; }
    }

    public void RecordCreated(string fullPath, bool isCommon)
    {
        if (string.IsNullOrWhiteSpace(fullPath)) return;
        lock (_gate)
        {
            _pendingDeletes.Remove(fullPath);
            _pendingUpserts[fullPath] = isCommon;
        }
    }

    public void RecordChanged(string fullPath, bool isCommon)
    {
        if (string.IsNullOrWhiteSpace(fullPath)) return;
        lock (_gate)
        {
            _pendingDeletes.Remove(fullPath);
            _pendingUpserts[fullPath] = isCommon;
        }
    }

    public void RecordDeleted(string fullPath)
    {
        if (string.IsNullOrWhiteSpace(fullPath)) return;
        lock (_gate)
        {
            _pendingUpserts.Remove(fullPath);
            _pendingDeletes.Add(fullPath);
        }
    }

    public void RecordRenamed(string oldPath, string newPath, bool isCommon)
    {
        lock (_gate)
        {
            if (!string.IsNullOrWhiteSpace(oldPath))
            {
                _pendingUpserts.Remove(oldPath);
                _pendingDeletes.Add(oldPath);
            }
            if (!string.IsNullOrWhiteSpace(newPath))
            {
                _pendingDeletes.Remove(newPath);
                _pendingUpserts[newPath] = isCommon;
            }
        }
    }

    public void RecordOverflow()
    {
        lock (_gate)
        {
            _requiresFullScan = true;
        }
    }

    public void InvalidateIcons()
    {
        lock (_gate)
        {
            _iconsInvalidated = true;
            foreach (var entry in _entries.Values)
            {
                entry.IconDirty = true;
            }
        }
    }

    public List<DesktopFileItem> ReconcilePending(
        string userDesktop,
        string commonDesktop,
        DesktopZonesSettings dz,
        IIconExtractor iconExtractor,
        bool forceFullScan = false)
    {
        bool doFullScan;
        List<string>? deletes = null;
        List<(string Path, bool IsCommon)>? upserts = null;

        lock (_gate)
        {
            doFullScan = forceFullScan || _requiresFullScan || !_hasCompletedInitialScan;
            if (doFullScan)
            {
                _requiresFullScan = false;
                _pendingDeletes.Clear();
                _pendingUpserts.Clear();
            }
            else
            {
                if (_pendingDeletes.Count > 0)
                {
                    deletes = new List<string>(_pendingDeletes);
                    _pendingDeletes.Clear();
                }
                if (_pendingUpserts.Count > 0)
                {
                    upserts = new List<(string, bool)>(_pendingUpserts.Count);
                    foreach (var kv in _pendingUpserts)
                        upserts.Add((kv.Key, kv.Value));
                    _pendingUpserts.Clear();
                }
            }
        }

        if (doFullScan)
        {
            return FullReconcile(userDesktop, commonDesktop, dz, iconExtractor);
        }

        // Incremental path: only inspect the mutated entries
        if (deletes is not null)
        {
            lock (_gate)
            {
                for (int i = 0; i < deletes.Count; i++)
                    _entries.Remove(deletes[i]);
            }
        }

        if (upserts is not null)
        {
            for (int i = 0; i < upserts.Count; i++)
            {
                var (path, isCommon) = upserts[i];
                IndexedEntry? existing;
                lock (_gate)
                {
                    _entries.TryGetValue(path, out existing);
                }

                var updated = InspectEntry(path, isCommon, existing, iconExtractor);
                lock (_gate)
                {
                    if (updated is null)
                        _entries.Remove(path);
                    else
                        _entries[path] = updated;
                }
            }
        }

        RefreshDirtyIcons(iconExtractor);
        return ProjectAndSort(dz);
    }

    public List<DesktopFileItem> ReprojectFromConfig(DesktopZonesSettings dz, IIconExtractor iconExtractor)
    {
        RefreshDirtyIcons(iconExtractor);
        return ProjectAndSort(dz);
    }

    private List<DesktopFileItem> FullReconcile(
        string userDesktop,
        string commonDesktop,
        DesktopZonesSettings dz,
        IIconExtractor iconExtractor)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        ScanDirectoryIntoIndex(userDesktop, isCommon: false, seen, iconExtractor);
        if (!string.Equals(userDesktop, commonDesktop, StringComparison.OrdinalIgnoreCase))
        {
            ScanDirectoryIntoIndex(commonDesktop, isCommon: true, seen, iconExtractor);
        }

        lock (_gate)
        {
            if (_entries.Count > seen.Count)
            {
                var stale = new List<string>(_entries.Count - seen.Count);
                foreach (string key in _entries.Keys)
                {
                    if (!seen.Contains(key))
                        stale.Add(key);
                }
                for (int i = 0; i < stale.Count; i++)
                    _entries.Remove(stale[i]);
            }

            _hasCompletedInitialScan = true;
            _iconsInvalidated = false;
        }

        return ProjectAndSort(dz);
    }

    private void ScanDirectoryIntoIndex(
        string dir,
        bool isCommon,
        HashSet<string> seen,
        IIconExtractor iconExtractor)
    {
        if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) return;

        IEnumerable<string> entries;
        try
        {
            entries = Directory.EnumerateFileSystemEntries(dir);
        }
        catch
        {
            return;
        }

        foreach (string entryPath in entries)
        {
            IndexedEntry? existing;
            lock (_gate)
            {
                _entries.TryGetValue(entryPath, out existing);
            }

            var inspected = InspectEntry(entryPath, isCommon, existing, iconExtractor);
            if (inspected is null) continue;

            seen.Add(entryPath);
            lock (_gate)
            {
                _entries[entryPath] = inspected;
            }
        }
    }

    private static IndexedEntry? InspectEntry(
        string entryPath,
        bool isCommon,
        IndexedEntry? existing,
        IIconExtractor iconExtractor)
    {
        try
        {
            string name = Path.GetFileName(entryPath);
            if (string.IsNullOrEmpty(name) || string.Equals(name, "desktop.ini", StringComparison.OrdinalIgnoreCase))
                return null;

            FileAttributes attrs;
            try
            {
                attrs = File.GetAttributes(entryPath);
            }
            catch
            {
                return null;
            }

            if ((attrs & FileAttributes.Hidden) != 0 || (attrs & FileAttributes.System) != 0)
                return null;

            bool isDir = (attrs & FileAttributes.Directory) != 0;
            DateTime lastMod;
            long lastWriteUtcTicks;
            long fileLen;

            if (isDir)
            {
                var di = new DirectoryInfo(entryPath);
                lastMod = di.LastWriteTime;
                lastWriteUtcTicks = di.LastWriteTimeUtc.Ticks;
                fileLen = -1;
            }
            else
            {
                var fi = new FileInfo(entryPath);
                if (!fi.Exists) return null;
                lastMod = fi.LastWriteTime;
                lastWriteUtcTicks = fi.LastWriteTimeUtc.Ticks;
                fileLen = fi.Length;
            }

            // Reuse existing shortcut/icon metadata if file timestamp, length, and kind are unchanged
            if (existing is not null &&
                existing.IsDirectory == isDir &&
                existing.IsCommonDesktop == isCommon &&
                existing.LastWriteUtcTicks == lastWriteUtcTicks &&
                existing.FileLength == fileLen)
            {
                if (existing.IconDirty || existing.Icon is null)
                {
                    var refreshedIcon = iconExtractor.ExtractIcon(entryPath, 96);
                    existing.Icon = refreshedIcon;
                    existing.IconFillRatio = iconExtractor.MeasureIconFillRatio(refreshedIcon);
                    existing.IconDirty = false;
                }
                existing.LastModified = lastMod;
                return existing;
            }

            string ext = isDir ? string.Empty : Path.GetExtension(entryPath);
            string displayName = !isDir &&
                (ext.Equals(".lnk", StringComparison.OrdinalIgnoreCase) || ext.Equals(".url", StringComparison.OrdinalIgnoreCase))
                ? Path.GetFileNameWithoutExtension(entryPath)
                : name;

            string? shortcutTarget = null;
            if (!isDir && ext.Equals(".lnk", StringComparison.OrdinalIgnoreCase))
            {
                var resolved = iconExtractor.ResolveShortcut(entryPath);
                shortcutTarget = resolved?.TargetPath;
            }

            var category = Classify(isDir, ext);
            var icon = iconExtractor.ExtractIcon(entryPath, 96);

            return new IndexedEntry
            {
                FullPath = entryPath,
                Name = name,
                DisplayName = displayName,
                Extension = ext,
                IsDirectory = isDir,
                IsCommonDesktop = isCommon,
                Category = category,
                LastModified = lastMod,
                LastWriteUtcTicks = lastWriteUtcTicks,
                FileLength = fileLen,
                ShortcutTargetPath = shortcutTarget,
                Icon = icon,
                IconFillRatio = iconExtractor.MeasureIconFillRatio(icon),
                IconDirty = false
            };
        }
        catch
        {
            return null;
        }
    }

    private void RefreshDirtyIcons(IIconExtractor iconExtractor)
    {
        List<IndexedEntry>? dirty = null;
        lock (_gate)
        {
            if (!_iconsInvalidated) return;
            _iconsInvalidated = false;
            foreach (var entry in _entries.Values)
            {
                if (entry.IconDirty || entry.Icon is null)
                    (dirty ??= new List<IndexedEntry>(_entries.Count)).Add(entry);
            }
        }

        if (dirty is null) return;
        for (int i = 0; i < dirty.Count; i++)
        {
            var e = dirty[i];
            var icon = iconExtractor.ExtractIcon(e.FullPath, 96);
            e.Icon = icon;
            e.IconFillRatio = iconExtractor.MeasureIconFillRatio(icon);
            e.IconDirty = false;
        }
    }

    private List<DesktopFileItem> ProjectAndSort(DesktopZonesSettings dz)
    {
        var zoneLookup = new ZoneLookup(dz.Zones);
        var assignments = dz.ItemZoneAssignments;
        var gridPositions = dz.IconGridPositions;
        var overflowStored = dz.OverflowStoredPaths.Count > 0
            ? new HashSet<string>(dz.OverflowStoredPaths, StringComparer.OrdinalIgnoreCase)
            : null;

        List<DesktopFileItem> result;
        lock (_gate)
        {
            result = new List<DesktopFileItem>(_entries.Count);
            foreach (var e in _entries.Values)
            {
                string zoneId = zoneLookup.ResolveZoneId(e.FullPath, e.Category, assignments);
                gridPositions.TryGetValue(e.FullPath, out var gridPos);

                result.Add(new DesktopFileItem
                {
                    FullPath = e.FullPath,
                    Name = e.Name,
                    DisplayName = e.DisplayName,
                    Extension = e.Extension,
                    ShortcutTargetPath = e.ShortcutTargetPath,
                    IsDirectory = e.IsDirectory,
                    IsCommonDesktop = e.IsCommonDesktop,
                    Category = e.Category,
                    ZoneId = zoneId,
                    Icon = e.Icon,
                    IconFillRatio = e.IconFillRatio,
                    PageId = gridPos?.PageId ?? 0,
                    GridCol = gridPos?.Col ?? -1,
                    GridRow = gridPos?.Row ?? -1,
                    IsInOverflowCard = overflowStored is not null && overflowStored.Contains(e.FullPath),
                    LastModified = e.LastModified
                });
            }
        }

        var sortMode = dz.SortMode;
        result.Sort((a, b) => DesktopItemsService.CompareDesktopItems(a, b, sortMode));
        Interlocked.Increment(ref _snapshotGeneration);
        return result;
    }

    internal static DesktopItemCategory Classify(bool isDir, string ext)
    {
        if (isDir) return DesktopItemCategory.Folder;
        if (AppExtensions.Contains(ext)) return DesktopItemCategory.App;
        if (DocExtensions.Contains(ext)) return DesktopItemCategory.Document;
        if (MediaExtensions.Contains(ext)) return DesktopItemCategory.Media;
        return DesktopItemCategory.Other;
    }
}

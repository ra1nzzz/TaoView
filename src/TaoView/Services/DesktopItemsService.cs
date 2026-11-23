using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using TaoView.Models;
using TaoView.Native;

namespace TaoView.Services;

/// <summary>
/// Watches user + common desktop folders, resolves .lnk targets and SHIL_JUMBO icons,
/// classifies items into persistent glass Desktop Zones, and supports open/reveal/rename/recycle-bin.
/// </summary>
public sealed class DesktopItemsService : IDesktopItemsService, IDisposable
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

    private readonly IConfigService _config;
    private readonly IIconExtractor _iconExtractor;
    private readonly List<FileSystemWatcher> _watchers = new();
    private readonly System.Threading.Timer _debounceTimer;
    private IReadOnlyList<DesktopFileItem> _items = Array.Empty<DesktopFileItem>();

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SHFILEOPSTRUCTW
    {
        public nint hwnd;
        public uint wFunc;
        public string pFrom;
        public string? pTo;
        public ushort fFlags;
        public bool fAnyOperationsAborted;
        public nint hNameMappings;
        public string? lpszProgressTitle;
    }

    private const uint FO_DELETE = 0x0003;
    private const ushort FOF_ALLOWUNDO = 0x0040;
    private const ushort FOF_NOCONFIRMATION = 0x0010;
    private const ushort FOF_SILENT = 0x0004;

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHFileOperationW(ref SHFILEOPSTRUCTW lpFileOp);

    public IReadOnlyList<DesktopFileItem> Items => _items;
    public event Action<IReadOnlyList<DesktopFileItem>>? ItemsChanged;

    public DesktopItemsService(IConfigService config, IIconExtractor iconExtractor)
    {
        _config = config;
        _iconExtractor = iconExtractor;
        _debounceTimer = new System.Threading.Timer(_ => RefreshNow(), null, Timeout.Infinite, Timeout.Infinite);

        SetupWatchers();
        RefreshNow();
    }

    public void RefreshNow()
    {
        var result = new List<DesktopFileItem>();
        var userDesktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        var commonDesktop = Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory);

        ScanDirectory(userDesktop, isCommon: false, result);
        if (!string.Equals(userDesktop, commonDesktop, StringComparison.OrdinalIgnoreCase))
        {
            ScanDirectory(commonDesktop, isCommon: true, result);
        }

        result.Sort((a, b) =>
        {
            // Priority for 1:1 open grid first-page curation:
            // 1) User explicitly positioned icons first
            bool aPinned = a.GridCol >= 0 && a.GridRow >= 0;
            bool bPinned = b.GridCol >= 0 && b.GridRow >= 0;
            if (aPinned != bPinned) return aPinned ? -1 : 1;

            // 2) Apps & Folders before documents/other
            int aRank = a.Category switch
            {
                DesktopItemCategory.App => 0,
                DesktopItemCategory.Folder => 1,
                DesktopItemCategory.Document => 2,
                DesktopItemCategory.Media => 3,
                _ => 4
            };
            int bRank = b.Category switch
            {
                DesktopItemCategory.App => 0,
                DesktopItemCategory.Folder => 1,
                DesktopItemCategory.Document => 2,
                DesktopItemCategory.Media => 3,
                _ => 4
            };
            if (aRank != bRank) return aRank.CompareTo(bRank);

            // 3) Most recently modified first, then alphabetical
            int timeCmp = b.LastModified.CompareTo(a.LastModified);
            return timeCmp != 0 ? timeCmp : string.Compare(a.DisplayName, b.DisplayName, StringComparison.CurrentCultureIgnoreCase);
        });

        _items = result;
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is not null && !dispatcher.CheckAccess())
        {
            dispatcher.BeginInvoke(() => ItemsChanged?.Invoke(_items));
        }
        else
        {
            ItemsChanged?.Invoke(_items);
        }
    }

    public bool OpenItem(string fullPath)
    {
        if (string.IsNullOrWhiteSpace(fullPath)) return false;
        try
        {
            Process.Start(new ProcessStartInfo(fullPath) { UseShellExecute = true });
            return true;
        }
        catch
        {
            return false;
        }
    }

    public bool RevealInExplorer(string fullPath)
    {
        if (string.IsNullOrWhiteSpace(fullPath)) return false;
        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{fullPath}\"") { UseShellExecute = true });
            return true;
        }
        catch
        {
            return false;
        }
    }

    public bool RenameItem(string fullPath, string newFileName)
    {
        if (string.IsNullOrWhiteSpace(fullPath) || string.IsNullOrWhiteSpace(newFileName)) return false;
        try
        {
            string? dir = Path.GetDirectoryName(fullPath);
            if (string.IsNullOrEmpty(dir)) return false;
            string dest = Path.Combine(dir, newFileName.Trim());
            if (string.Equals(fullPath, dest, StringComparison.OrdinalIgnoreCase)) return true;

            if (Directory.Exists(fullPath))
                Directory.Move(fullPath, dest);
            else if (File.Exists(fullPath))
                File.Move(fullPath, dest);
            else
                return false;

            // Preserve zone assignment across rename
            _config.Update(cfg =>
            {
                if (cfg.DesktopZones.ItemZoneAssignments.Remove(fullPath, out var zId))
                {
                    cfg.DesktopZones.ItemZoneAssignments[dest] = zId;
                }
            });

            RefreshNow();
            return true;
        }
        catch
        {
            return false;
        }
    }

    public bool MoveToRecycleBin(string fullPath)
    {
        if (string.IsNullOrWhiteSpace(fullPath) || (!File.Exists(fullPath) && !Directory.Exists(fullPath)))
            return false;

        try
        {
            var op = new SHFILEOPSTRUCTW
            {
                wFunc = FO_DELETE,
                pFrom = fullPath + "\0\0",
                fFlags = FOF_ALLOWUNDO | FOF_NOCONFIRMATION | FOF_SILENT
            };
            int res = SHFileOperationW(ref op);
            if (res == 0 && !op.fAnyOperationsAborted)
            {
                _config.Update(cfg => cfg.DesktopZones.ItemZoneAssignments.Remove(fullPath));
                ScheduleRefresh();
                return true;
            }
            return false;
        }
        catch
        {
            return false;
        }
    }

    public void AssignItemToZone(string fullPath, string zoneId)
    {
        if (string.IsNullOrWhiteSpace(fullPath) || string.IsNullOrWhiteSpace(zoneId)) return;
        _config.Update(cfg => cfg.DesktopZones.ItemZoneAssignments[fullPath] = zoneId);
        RefreshNow();
    }

    public void SaveZoneLayout(string zoneId, double x, double y, double width, double height, bool? collapsed = null)
    {
        _config.Update(cfg =>
        {
            var zone = cfg.DesktopZones.Zones.FirstOrDefault(z => z.Id == zoneId);
            if (zone is null) return;
            zone.X = Math.Round(x);
            zone.Y = Math.Round(y);
            zone.Width = Math.Max(220, Math.Round(width));
            zone.Height = Math.Max(120, Math.Round(height));
            if (collapsed.HasValue) zone.Collapsed = collapsed.Value;
        });
    }

    public DesktopZoneConfig AddZone(string title, double x, double y)
    {
        var created = new DesktopZoneConfig
        {
            Id = "zone-" + Guid.NewGuid().ToString("N")[..8],
            Title = string.IsNullOrWhiteSpace(title) ? "新建分区" : title.Trim(),
            DefaultCategory = DesktopItemCategory.Other,
            X = Math.Round(x),
            Y = Math.Round(y),
            Width = 360,
            Height = 240,
            Opacity = 0.66
        };
        _config.Update(cfg => cfg.DesktopZones.Zones.Add(created));
        return created;
    }

    public void RemoveZone(string zoneId)
    {
        _config.Update(cfg =>
        {
            cfg.DesktopZones.Zones.RemoveAll(z => z.Id == zoneId);
            var staleKeys = cfg.DesktopZones.ItemZoneAssignments
                .Where(kv => kv.Value == zoneId)
                .Select(kv => kv.Key)
                .ToList();
            foreach (var key in staleKeys) cfg.DesktopZones.ItemZoneAssignments.Remove(key);
        });
        RefreshNow();
    }

    public void SaveIconGridPosition(string fullPath, int pageId, int col, int row)
    {
        if (string.IsNullOrWhiteSpace(fullPath)) return;
        _config.Update(cfg =>
        {
            cfg.DesktopZones.IconGridPositions[fullPath] = new DesktopIconGridPosition
            {
                PageId = Math.Max(0, pageId),
                Col = Math.Max(0, col),
                Row = Math.Max(0, row)
            };
        });
        RefreshNow();
    }

    public DesktopFileCardConfig CreateFileCard(string title, int pageId, int col, int row, IEnumerable<string>? initialFiles = null)
    {
        var card = new DesktopFileCardConfig
        {
            Id = "fcard-" + Guid.NewGuid().ToString("N")[..8],
            Title = string.IsNullOrWhiteSpace(title) ? "文件夹卡片" : title.Trim(),
            PageId = Math.Max(0, pageId),
            Col = Math.Max(0, col),
            Row = Math.Max(0, row),
            SpanCols = 8,
            SpanRows = 8,
            IsOverflowAutoCard = false,
            FilePaths = initialFiles?.Distinct(StringComparer.OrdinalIgnoreCase).ToList() ?? new List<string>()
        };
        _config.Update(cfg => cfg.DesktopZones.FileCards.Add(card));
        return card;
    }

    public void RemoveFileCard(string cardId)
    {
        _config.Update(cfg => cfg.DesktopZones.FileCards.RemoveAll(c => c.Id == cardId));
    }

    public void AddFileToCard(string fullPath, string cardId)
    {
        if (string.IsNullOrWhiteSpace(fullPath) || string.IsNullOrWhiteSpace(cardId)) return;
        _config.Update(cfg =>
        {
            // Remove from overflow & any other custom card + free desktop grid positions to prevent duplicates
            cfg.DesktopZones.OverflowStoredPaths.RemoveAll(p => p.Equals(fullPath, StringComparison.OrdinalIgnoreCase));
            cfg.DesktopZones.IconGridPositions.Remove(fullPath);
            foreach (var c in cfg.DesktopZones.FileCards)
            {
                if (!c.Id.Equals(cardId, StringComparison.OrdinalIgnoreCase))
                {
                    c.FilePaths.RemoveAll(p => p.Equals(fullPath, StringComparison.OrdinalIgnoreCase));
                }
            }

            var card = cfg.DesktopZones.FileCards.FirstOrDefault(c => c.Id == cardId);
            if (card is not null && !card.FilePaths.Contains(fullPath, StringComparer.OrdinalIgnoreCase))
            {
                card.FilePaths.Add(fullPath);
            }
        });
        RefreshNow();
    }

    public void RemoveFileFromCard(string fullPath, string cardId)
    {
        if (string.IsNullOrWhiteSpace(fullPath) || string.IsNullOrWhiteSpace(cardId)) return;
        _config.Update(cfg =>
        {
            var card = cfg.DesktopZones.FileCards.FirstOrDefault(c => c.Id == cardId);
            card?.FilePaths.RemoveAll(p => p.Equals(fullPath, StringComparison.OrdinalIgnoreCase));
        });
        RefreshNow();
    }

    public void MoveFileToOverflowCard(string fullPath)
    {
        if (string.IsNullOrWhiteSpace(fullPath)) return;
        _config.Update(cfg =>
        {
            if (!cfg.DesktopZones.OverflowStoredPaths.Contains(fullPath, StringComparer.OrdinalIgnoreCase))
            {
                cfg.DesktopZones.OverflowStoredPaths.Add(fullPath);
            }

            // Remove from custom FileCards & first-page explicit grid positions so no duplicate remains on desktop
            foreach (var card in cfg.DesktopZones.FileCards)
            {
                card.FilePaths.RemoveAll(p => p.Equals(fullPath, StringComparison.OrdinalIgnoreCase));
            }
            cfg.DesktopZones.IconGridPositions.Remove(fullPath);
        });
        RefreshNow();
    }

    public void RemoveFileFromOverflowCard(string fullPath)
    {
        if (string.IsNullOrWhiteSpace(fullPath)) return;
        _config.Update(cfg =>
        {
            cfg.DesktopZones.OverflowStoredPaths.RemoveAll(p => p.Equals(fullPath, StringComparison.OrdinalIgnoreCase));
        });
        RefreshNow();
    }

    public void RenameFileCard(string cardId, string newTitle)
    {
        if (string.IsNullOrWhiteSpace(cardId)) return;
        string trimmed = (newTitle ?? string.Empty).Trim();

        _config.Update(cfg =>
        {
            if (string.Equals(cardId, "__overflow__", StringComparison.OrdinalIgnoreCase))
            {
                cfg.DesktopZones.OverflowCardTitle = string.IsNullOrEmpty(trimmed) ? "桌面收纳" : trimmed;
                return;
            }

            var card = cfg.DesktopZones.FileCards.FirstOrDefault(c => c.Id.Equals(cardId, StringComparison.OrdinalIgnoreCase));
            if (card is null) return;
            card.Title = string.IsNullOrEmpty(trimmed) ? "文件夹卡片" : trimmed;
        });
    }

    public void SaveFileCardPosition(string cardId, int pageId, int col, int row)
    {
        if (string.IsNullOrWhiteSpace(cardId)) return;
        _config.Update(cfg =>
        {
            if (string.Equals(cardId, "__overflow__", StringComparison.OrdinalIgnoreCase))
            {
                cfg.DesktopZones.OverflowCardPageId = Math.Max(0, pageId);
                cfg.DesktopZones.OverflowCardCol = Math.Max(0, col);
                cfg.DesktopZones.OverflowCardRow = Math.Max(0, row);
                return;
            }

            var card = cfg.DesktopZones.FileCards.FirstOrDefault(c => c.Id == cardId);
            if (card is null) return;
            card.PageId = Math.Max(0, pageId);
            card.Col = Math.Max(0, col);
            card.Row = Math.Max(0, row);
        });
    }

    private void ScanDirectory(string dir, bool isCommon, List<DesktopFileItem> target)
    {
        if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) return;

        var zones = _config.Current.DesktopZones.Zones;
        var assignments = _config.Current.DesktopZones.ItemZoneAssignments;
        var gridPositions = _config.Current.DesktopZones.IconGridPositions;
        var overflowStored = new HashSet<string>(_config.Current.DesktopZones.OverflowStoredPaths, StringComparer.OrdinalIgnoreCase);
        string fallbackZoneId = zones.FirstOrDefault()?.Id ?? "zone-apps";

        IEnumerable<string> entries;
        try
        {
            entries = Directory.EnumerateFileSystemEntries(dir);
        }
        catch
        {
            return;
        }

        foreach (var entry in entries)
        {
            try
            {
                string name = Path.GetFileName(entry);
                if (string.Equals(name, "desktop.ini", StringComparison.OrdinalIgnoreCase)) continue;

                var attrs = File.GetAttributes(entry);
                if ((attrs & FileAttributes.Hidden) != 0 || (attrs & FileAttributes.System) != 0) continue;

                bool isDir = (attrs & FileAttributes.Directory) != 0;
                string ext = isDir ? string.Empty : Path.GetExtension(entry);
                string displayName = !isDir && (ext.Equals(".lnk", StringComparison.OrdinalIgnoreCase) || ext.Equals(".url", StringComparison.OrdinalIgnoreCase))
                    ? Path.GetFileNameWithoutExtension(entry)
                    : name;

                string? shortcutTarget = null;
                if (!isDir && ext.Equals(".lnk", StringComparison.OrdinalIgnoreCase))
                {
                    var resolved = _iconExtractor.ResolveShortcut(entry);
                    shortcutTarget = resolved?.TargetPath;
                }

                var category = Classify(isDir, ext);
                string zoneId;
                if (assignments.TryGetValue(entry, out var assigned) && zones.Any(z => z.Id == assigned))
                {
                    zoneId = assigned;
                }
                else
                {
                    zoneId = zones.FirstOrDefault(z => z.DefaultCategory == category)?.Id
                             ?? zones.FirstOrDefault(z => z.DefaultCategory == DesktopItemCategory.Other)?.Id
                             ?? fallbackZoneId;
                }

                var icon = _iconExtractor.ExtractIcon(entry, 96);
                gridPositions.TryGetValue(entry, out var gridPos);

                target.Add(new DesktopFileItem
                {
                    FullPath = entry,
                    Name = name,
                    DisplayName = displayName,
                    Extension = ext,
                    ShortcutTargetPath = shortcutTarget,
                    IsDirectory = isDir,
                    IsCommonDesktop = isCommon,
                    Category = category,
                    ZoneId = zoneId,
                    Icon = icon,
                    IconFillRatio = _iconExtractor.MeasureIconFillRatio(icon),
                    PageId = gridPos?.PageId ?? 0,
                    GridCol = gridPos?.Col ?? -1,
                    GridRow = gridPos?.Row ?? -1,
                    IsInOverflowCard = overflowStored.Contains(entry),
                    LastModified = isDir ? Directory.GetLastWriteTime(entry) : File.GetLastWriteTime(entry)
                });
            }
            catch
            {
                // Skip inaccessible files cleanly
            }
        }
    }

    private static DesktopItemCategory Classify(bool isDir, string ext)
    {
        if (isDir) return DesktopItemCategory.Folder;
        if (AppExtensions.Contains(ext)) return DesktopItemCategory.App;
        if (DocExtensions.Contains(ext)) return DesktopItemCategory.Document;
        if (MediaExtensions.Contains(ext)) return DesktopItemCategory.Media;
        return DesktopItemCategory.Other;
    }

    private void SetupWatchers()
    {
        AddWatcher(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory));
        var common = Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory);
        if (!string.Equals(common, Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), StringComparison.OrdinalIgnoreCase))
        {
            AddWatcher(common);
        }
    }

    private void AddWatcher(string path)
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
            w.Created += (_, _) => ScheduleRefresh();
            w.Deleted += (_, _) => ScheduleRefresh();
            w.Renamed += (_, _) => ScheduleRefresh();
            w.Changed += (_, _) => ScheduleRefresh();
            _watchers.Add(w);
        }
        catch
        {
            // Ignore watcher creation errors
        }
    }

    private void ScheduleRefresh() => _debounceTimer.Change(280, Timeout.Infinite);

    public void Dispose()
    {
        _debounceTimer.Dispose();
        foreach (var w in _watchers)
        {
            w.EnableRaisingEvents = false;
            w.Dispose();
        }
        _watchers.Clear();
    }
}

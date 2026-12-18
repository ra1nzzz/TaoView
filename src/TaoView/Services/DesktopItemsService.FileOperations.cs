using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using TaoView.Models;
using TaoView.Native;

namespace TaoView.Services;

public sealed partial class DesktopItemsService
{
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

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SHELLEXECUTEINFOW
    {
        public int cbSize;
        public uint fMask;
        public nint hwnd;
        public string? lpVerb;
        public string? lpFile;
        public string? lpParameters;
        public string? lpDirectory;
        public int nShow;
        public nint hInstApp;
        public nint lpIDList;
        public string? lpClass;
        public nint hkeyClass;
        public uint dwHotKey;
        public nint hIcon;
        public nint hProcess;
    }

    private const uint SEE_MASK_INVOKEIDLIST = 0x0000000C;

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHFileOperationW(ref SHFILEOPSTRUCTW lpFileOp);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool ShellExecuteExW(ref SHELLEXECUTEINFOW lpExecInfo);

    public bool OpenItem(string fullPath)
    {
        if (string.IsNullOrWhiteSpace(fullPath)) return false;
        try
        {
            if (Directory.Exists(fullPath) &&
                _capabilityActionInvoker?.Invoke(
                    ExtensionCapabilities.FileManager,
                    ExtensionActions.Open,
                    new Dictionary<string, string>
                    {
                        ["path"] = fullPath,
                        ["dir"] = fullPath
                    }) == true)
            {
                return true;
            }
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
            string? dir = Path.GetDirectoryName(fullPath);
            if (_capabilityActionInvoker?.Invoke(
                    ExtensionCapabilities.FileManager,
                    ExtensionActions.Reveal,
                    new Dictionary<string, string>
                    {
                        ["path"] = fullPath,
                        ["dir"] = dir ?? string.Empty,
                        ["file"] = Path.GetFileName(fullPath)
                    }) == true)
            {
                return true;
            }
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{fullPath}\"") { UseShellExecute = true });
            return true;
        }
        catch
        {
            return false;
        }
    }

    public bool RenameItem(string fullPath, string newFileName) =>
        TryRenameItem(fullPath, newFileName, out _);

    public bool TryRenameItem(string fullPath, string newFileName, out string? errorMessage)
    {
        errorMessage = null;
        if (string.IsNullOrWhiteSpace(fullPath))
        {
            errorMessage = "原路径无效";
            return false;
        }
        string trimmed = (newFileName ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            errorMessage = "名称不能为空";
            return false;
        }
        if (trimmed.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            errorMessage = "文件名包含非法字符";
            return false;
        }

        try
        {
            string? dir = Path.GetDirectoryName(fullPath);
            if (string.IsNullOrEmpty(dir))
            {
                errorMessage = "无法解析所在目录";
                return false;
            }
            string dest = Path.Combine(dir, trimmed);
            if (string.Equals(fullPath, dest, StringComparison.OrdinalIgnoreCase)) return true;

            if (File.Exists(dest) || Directory.Exists(dest))
            {
                errorMessage = "目标名称已存在，请使用其他名称";
                return false;
            }

            if (Directory.Exists(fullPath))
                Directory.Move(fullPath, dest);
            else if (File.Exists(fullPath))
                File.Move(fullPath, dest);
            else
            {
                errorMessage = "原文件或文件夹不存在";
                return false;
            }

            _config.Update(cfg => RewritePathReferencesInConfig(cfg.DesktopZones, fullPath, dest));
            _index.RecordRenamed(fullPath, dest, IsCommonDesktopPath(dest));
            ExecuteReconcile(forceFullScan: false);
            return true;
        }
        catch (Exception ex)
        {
            errorMessage = ex.Message;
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
                _config.Update(cfg => RewritePathReferencesInConfig(cfg.DesktopZones, fullPath, null));
                _index.RecordDeleted(fullPath);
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
        ReprojectAndPublish();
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
        ReprojectAndPublish();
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
        ReprojectAndPublish();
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
            SpanCols = 9,
            SpanRows = 9,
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
        ReprojectAndPublish();
    }

    public void RemoveFileFromCard(string fullPath, string cardId)
    {
        if (string.IsNullOrWhiteSpace(fullPath) || string.IsNullOrWhiteSpace(cardId)) return;
        _config.Update(cfg =>
        {
            var card = cfg.DesktopZones.FileCards.FirstOrDefault(c => c.Id == cardId);
            card?.FilePaths.RemoveAll(p => p.Equals(fullPath, StringComparison.OrdinalIgnoreCase));
        });
        ReprojectAndPublish();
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

            foreach (var card in cfg.DesktopZones.FileCards)
            {
                card.FilePaths.RemoveAll(p => p.Equals(fullPath, StringComparison.OrdinalIgnoreCase));
            }
            cfg.DesktopZones.IconGridPositions.Remove(fullPath);
        });
        ReprojectAndPublish();
    }

    public void RemoveFileFromOverflowCard(string fullPath)
    {
        if (string.IsNullOrWhiteSpace(fullPath)) return;
        _config.Update(cfg =>
        {
            cfg.DesktopZones.OverflowStoredPaths.RemoveAll(p => p.Equals(fullPath, StringComparison.OrdinalIgnoreCase));
        });
        ReprojectAndPublish();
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

    public string? CreateNewFolder(string baseName = "新建文件夹")
    {
        try
        {
            string desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            if (string.IsNullOrWhiteSpace(desktop) || !Directory.Exists(desktop)) return null;

            string targetPath = ResolveUniqueEntryPath(desktop, string.IsNullOrWhiteSpace(baseName) ? "新建文件夹" : baseName.Trim(), string.Empty);
            Directory.CreateDirectory(targetPath);
            _index.RecordCreated(targetPath, isCommon: false);
            ExecuteReconcile(forceFullScan: false);
            return targetPath;
        }
        catch
        {
            return null;
        }
    }

    public string? CreateNewFile(string baseName = "新建文本文档", string extension = ".txt")
    {
        try
        {
            string desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            if (string.IsNullOrWhiteSpace(desktop) || !Directory.Exists(desktop)) return null;

            string ext = string.IsNullOrWhiteSpace(extension) ? ".txt" : (extension.StartsWith('.') ? extension.Trim() : "." + extension.Trim());
            string targetPath = ResolveUniqueEntryPath(desktop, string.IsNullOrWhiteSpace(baseName) ? "新建文本文档" : baseName.Trim(), ext);
            File.WriteAllText(targetPath, string.Empty, System.Text.Encoding.UTF8);
            _index.RecordCreated(targetPath, isCommon: false);
            ExecuteReconcile(forceFullScan: false);
            return targetPath;
        }
        catch
        {
            return null;
        }
    }

    public bool ShowProperties(string fullPath)
    {
        if (string.IsNullOrWhiteSpace(fullPath)) return false;
        try
        {
            var info = new SHELLEXECUTEINFOW
            {
                cbSize = Marshal.SizeOf<SHELLEXECUTEINFOW>(),
                lpVerb = "properties",
                lpFile = fullPath,
                nShow = Win32Constants.SW_SHOW,
                fMask = SEE_MASK_INVOKEIDLIST
            };
            return ShellExecuteExW(ref info);
        }
        catch
        {
            return false;
        }
    }

    public bool OpenTerminalHere()
    {
        try
        {
            string desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            string wtPath = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                @"Microsoft\WindowsApps\wt.exe");

            if (File.Exists(wtPath))
            {
                Process.Start(new ProcessStartInfo(wtPath)
                {
                    Arguments = $"-d \"{desktop}\"",
                    UseShellExecute = true
                });
                return true;
            }

            Process.Start(new ProcessStartInfo("powershell.exe")
            {
                WorkingDirectory = desktop,
                UseShellExecute = true
            });
            return true;
        }
        catch
        {
            return false;
        }
    }

    public void ApplySortMode(DesktopSortMode sortMode)
    {
        _config.Update(cfg =>
        {
            cfg.DesktopZones.SortMode = sortMode;
            cfg.DesktopZones.IconGridPositions.Clear();
        });
        ReprojectAndPublish();
    }

    public void AutoAlignDesktopIcons()
    {
        _config.Update(cfg => cfg.DesktopZones.IconGridPositions.Clear());
        ReprojectAndPublish();
    }

    internal static string ResolveUniqueEntryPath(string directory, string baseName, string extension)
    {
        string candidate = Path.Combine(directory, baseName + extension);
        if (!File.Exists(candidate) && !Directory.Exists(candidate))
            return candidate;

        for (int i = 2; i < 1000; i++)
        {
            string numbered = Path.Combine(directory, $"{baseName} ({i}){extension}");
            if (!File.Exists(numbered) && !Directory.Exists(numbered))
                return numbered;
        }

        return Path.Combine(directory, $"{baseName}_{Guid.NewGuid():N}{extension}");
    }
}

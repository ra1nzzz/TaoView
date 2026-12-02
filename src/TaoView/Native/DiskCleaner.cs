using System.IO;
using System.Runtime.InteropServices;
using TaoView.Models;

namespace TaoView.Native;

/// <summary>
/// Clean-room MIT safe Windows disk cleaner following MIT open-source whitelists
/// (ChrisTitusTech/winutil &amp; builtbybel/CrapFixer conventions):
/// - Strictly whitelisted OS temp, crash dumps, WER reports, DirectX/GPU shader caches, and stale update caches.
/// - NEVER touches user documents, desktop, downloads, code, configs, or browser cookies/logins.
/// - Skips recently modified (&lt; 5 min) and in-use/locked files cleanly with zero crashes.
/// - Recycle Bin is opt-in only (default false).
/// </summary>
public static class DiskCleaner
{
    private const uint SHERB_NOCONFIRMATION = 0x00000001;
    private const uint SHERB_NOPROGRESSUI = 0x00000002;
    private const uint SHERB_NOSOUND = 0x00000004;

    public readonly record struct RecycleBinInfo(bool Available, long ItemCount, long TotalBytes);

    // Win64 uses default 8-byte packing here (cbSize 4 + pad 4 + i64Size 8 + i64NumItems 8 = 24 bytes)
    [StructLayout(LayoutKind.Sequential)]
    private struct SHQUERYRBINFO
    {
        public int cbSize;
        public long i64Size;
        public long i64NumItems;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHEmptyRecycleBinW(nint hwnd, string? pszRootPath, uint dwFlags);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHQueryRecycleBinW(string? pszRootPath, ref SHQUERYRBINFO pSHQueryRBInfo);

    public static RecycleBinInfo QueryRecycleBin()
    {
        try
        {
            var info = new SHQUERYRBINFO { cbSize = Marshal.SizeOf<SHQUERYRBINFO>() };
            int hr = SHQueryRecycleBinW(null, ref info);
            return hr == 0
                ? new RecycleBinInfo(true, Math.Max(0, info.i64NumItems), Math.Max(0, info.i64Size))
                : new RecycleBinInfo(false, 0, 0);
        }
        catch
        {
            return new RecycleBinInfo(false, 0, 0);
        }
    }

    public static string FormatRecycleBinSize(long bytes)
    {
        long b = Math.Max(0, bytes);
        if (b < 1024L) return $"{b} B";
        if (b < 1024L * 1024L) return $"{b / 1024.0:0.#} KB";
        if (b < 1024L * 1024L * 1024L) return $"{b / (1024.0 * 1024.0):0.#} MB";
        return $"{b / (1024.0 * 1024.0 * 1024.0):0.00} GB";
    }

    public static string BuildEmptyRecycleBinConfirmMessage(RecycleBinInfo info)
    {
        if (info.Available && info.ItemCount > 0)
        {
            return $"确定要永久清空回收站中的 {info.ItemCount} 个项目（共 {FormatRecycleBinSize(info.TotalBytes)}）吗？\n\n此操作不可撤销。";
        }
        return "确定要永久清空回收站吗？\n\n此操作不可撤销。";
    }

    public static bool EmptyRecycleBin(bool showProgressUi = false, bool playSound = true)
    {
        try
        {
            uint flags = SHERB_NOCONFIRMATION;
            if (!showProgressUi) flags |= SHERB_NOPROGRESSUI;
            if (!playSound) flags |= SHERB_NOSOUND;
            int hr = SHEmptyRecycleBinW(0, null, flags);
            return hr == 0;
        }
        catch
        {
            return false;
        }
    }

    private sealed record CleanTarget(string Category, string Path, TimeSpan MinAge);

    public static CleanupResult CleanNow(bool includeRecycleBin = false)
    {
        var (beforeUsedGb, _) = SampleSystemDriveGb();

        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string programData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        string windowsDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        string userTemp = Path.GetTempPath();

        var targets = new List<CleanTarget>
        {
            new("用户临时文件", userTemp, TimeSpan.FromMinutes(5)),
            new("用户临时文件", Path.Combine(localAppData, "Temp"), TimeSpan.FromMinutes(5)),
            new("系统临时文件", Path.Combine(windowsDir, "Temp"), TimeSpan.FromMinutes(5)),
            new("崩溃转储与报告", Path.Combine(localAppData, "CrashDumps"), TimeSpan.FromMinutes(5)),
            new("崩溃转储与报告", Path.Combine(programData, @"Microsoft\Windows\WER\ReportQueue"), TimeSpan.FromMinutes(10)),
            new("崩溃转储与报告", Path.Combine(programData, @"Microsoft\Windows\WER\ReportArchive"), TimeSpan.FromMinutes(10)),
            new("GPU着色器缓存", Path.Combine(localAppData, "D3DSCache"), TimeSpan.FromMinutes(15)),
            new("GPU着色器缓存", Path.Combine(localAppData, @"AMD\DxCache"), TimeSpan.FromMinutes(15)),
            new("GPU着色器缓存", Path.Combine(localAppData, @"AMD\DxcCache"), TimeSpan.FromMinutes(15)),
            new("GPU着色器缓存", Path.Combine(localAppData, @"NVIDIA\DXCache"), TimeSpan.FromMinutes(15)),
            new("GPU着色器缓存", Path.Combine(localAppData, @"Intel\ShaderCache"), TimeSpan.FromMinutes(15)),
            new("更新下载缓存", Path.Combine(windowsDir, @"SoftwareDistribution\Download"), TimeSpan.FromHours(24)),
            new("系统网络缓存", Path.Combine(localAppData, @"Microsoft\Windows\INetCache"), TimeSpan.FromHours(1))
        };

        var visitedDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var cleanedCats = new HashSet<string>(StringComparer.Ordinal);
        long totalFreedBytes = 0;
        int totalDeletedFiles = 0;
        DateTime nowUtc = DateTime.UtcNow;

        foreach (var t in targets)
        {
            if (string.IsNullOrWhiteSpace(t.Path)) continue;
            string fullRoot;
            try { fullRoot = Path.GetFullPath(t.Path).TrimEnd('\\'); }
            catch { continue; }

            if (!visitedDirs.Add(fullRoot) || !Directory.Exists(fullRoot)) continue;

            var (bytes, files) = CleanDirectorySafe(fullRoot, nowUtc - t.MinAge, deleteRoot: false);
            if (files > 0)
            {
                totalFreedBytes += bytes;
                totalDeletedFiles += files;
                cleanedCats.Add(t.Category);
            }
        }

        if (includeRecycleBin)
        {
            try
            {
                int hr = SHEmptyRecycleBinW(0, null, SHERB_NOCONFIRMATION | SHERB_NOPROGRESSUI | SHERB_NOSOUND);
                if (hr == 0) cleanedCats.Add("回收站");
            }
            catch { }
        }

        var (afterUsedGb, _) = SampleSystemDriveGb();
        string summary = FormatDiskSummary(totalFreedBytes, totalDeletedFiles);

        return new CleanupResult
        {
            Success = true,
            Kind = "Disk",
            FreedBytes = totalFreedBytes,
            DeletedFilesCount = totalDeletedFiles,
            BeforeUsedGb = beforeUsedGb,
            AfterUsedGb = afterUsedGb,
            CleanedCategories = cleanedCats.ToList(),
            SummaryText = summary
        };
    }

    private static string FormatDiskSummary(long freedBytes, int deletedFiles)
    {
        if (deletedFiles == 0 && freedBytes == 0)
            return "磁盘很干净 · 0 项";

        double mb = freedBytes / (1024.0 * 1024.0);
        if (mb >= 1024.0)
            return $"已清理 {mb / 1024.0:0.00} GB · {deletedFiles} 项";
        if (mb >= 1.0)
            return $"已清理 {mb:0.0} MB · {deletedFiles} 项";

        double kb = freedBytes / 1024.0;
        return kb >= 1.0
            ? $"已清理 {kb:0} KB · {deletedFiles} 项"
            : $"已清理 {deletedFiles} 项";
    }

    private static (long Bytes, int Files) CleanDirectorySafe(string dir, DateTime cutoffUtc, bool deleteRoot)
    {
        long bytes = 0;
        int files = 0;

        // Guard against symlinks / reparse points so cleanup never traverses outside whitelisted temp trees
        try
        {
            var dirAttrs = File.GetAttributes(dir);
            if ((dirAttrs & FileAttributes.ReparsePoint) != 0) return (0, 0);
        }
        catch
        {
            return (0, 0);
        }

        try
        {
            foreach (string file in Directory.EnumerateFiles(dir))
            {
                try
                {
                    var fi = new FileInfo(file);
                    if ((fi.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                    if (fi.LastWriteTimeUtc > cutoffUtc) continue;

                    long len = fi.Length;
                    if ((fi.Attributes & FileAttributes.ReadOnly) != 0)
                    {
                        fi.Attributes &= ~FileAttributes.ReadOnly;
                    }
                    fi.Delete();
                    bytes += len;
                    files++;
                }
                catch
                {
                    // Skip locked or access-denied files cleanly
                }
            }
        }
        catch { }

        try
        {
            foreach (string subDir in Directory.EnumerateDirectories(dir))
            {
                var (subB, subF) = CleanDirectorySafe(subDir, cutoffUtc, deleteRoot: true);
                bytes += subB;
                files += subF;
            }
        }
        catch { }

        if (deleteRoot)
        {
            try
            {
                if (!Directory.EnumerateFileSystemEntries(dir).Any())
                {
                    Directory.Delete(dir, recursive: false);
                }
            }
            catch { }
        }

        return (bytes, files);
    }

    private static (double UsedGb, double TotalGb) SampleSystemDriveGb()
    {
        try
        {
            string sysRoot = Path.GetPathRoot(Environment.SystemDirectory) ?? "C:\\";
            var d = new DriveInfo(sysRoot);
            if (!d.IsReady) return (0, 0);
            const double gb = 1024.0 * 1024.0 * 1024.0;
            return (Math.Round((d.TotalSize - d.TotalFreeSpace) / gb, 2), Math.Round(d.TotalSize / gb, 2));
        }
        catch
        {
            return (0, 0);
        }
    }
}

using System.IO;
using System.Security.Cryptography;
using TaoView.Models;

namespace TaoView.Services.Magic;

/// <summary>
/// Safe Dock GIF/PNG asset validator &amp; local stager (#235):
/// - Rejects UNC paths, reparse points / symlinks, missing files, and files &gt; 4 MiB.
/// - Validates strict GIF87a / GIF89a or PNG magic bytes from file header (never trusts file extension alone).
/// - Stages validated file into &lt;DataDirectory&gt;\magic-widgets\.staging\ for preview and copies into
///   &lt;widgetDir&gt;\asset.gif|.png atomically on commit.
/// </summary>
internal static class MagicDockAssetHelper
{
    public const long MaxAssetBytes = 4L * 1024L * 1024L; // 4 MiB

    private static readonly byte[] PngMagic = { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };
    private static readonly byte[] Gif87aMagic = { 0x47, 0x49, 0x46, 0x38, 0x37, 0x61 };
    private static readonly byte[] Gif89aMagic = { 0x47, 0x49, 0x46, 0x38, 0x39, 0x61 };

    public static MagicDockAssetValidationResult ValidateAndStage(string? sourceFilePath, string dataDirectory)
    {
        if (string.IsNullOrWhiteSpace(sourceFilePath))
            return new MagicDockAssetValidationResult(false, null, false, 0, "请选择本地 GIF 或 PNG 图标文件");

        string trimmed = sourceFilePath.Trim();
        if (trimmed.StartsWith(@"\\", StringComparison.Ordinal) ||
            trimmed.StartsWith("//", StringComparison.Ordinal))
        {
            return new MagicDockAssetValidationResult(false, null, false, 0, "安全策略禁止使用网络 UNC 路径");
        }

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(trimmed);
        }
        catch
        {
            return new MagicDockAssetValidationResult(false, null, false, 0, "文件路径格式非法");
        }

        if (!File.Exists(fullPath))
            return new MagicDockAssetValidationResult(false, null, false, 0, "文件不存在");

        try
        {
            var attrs = File.GetAttributes(fullPath);
            if ((attrs & FileAttributes.ReparsePoint) != 0)
                return new MagicDockAssetValidationResult(false, null, false, 0, "安全策略禁止使用符号链接或重解析点文件");

            var fi = new FileInfo(fullPath);
            if (fi.Length <= 8)
                return new MagicDockAssetValidationResult(false, null, false, fi.Length, "文件内容为空或已损坏");
            if (fi.Length > MaxAssetBytes)
                return new MagicDockAssetValidationResult(false, null, false, fi.Length, "文件大小超过 4 MiB 上限");

            byte[] header = new byte[8];
            using (var fs = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                int read = fs.Read(header, 0, header.Length);
                if (read < 8)
                    return new MagicDockAssetValidationResult(false, null, false, fi.Length, "文件头不完整");
            }

            bool isGif = MatchesPrefix(header, Gif89aMagic) || MatchesPrefix(header, Gif87aMagic);
            bool isPng = MatchesPrefix(header, PngMagic);
            if (!isGif && !isPng)
                return new MagicDockAssetValidationResult(false, null, false, fi.Length, "仅支持真实 GIF 或 PNG 格式图片");

            string ext = isGif ? ".gif" : ".png";
            string stagingDir = Path.Combine(dataDirectory, "magic-widgets", ".staging");
            Directory.CreateDirectory(stagingDir);
            CleanupOldStagedFilesSafe(stagingDir);

            string stagedName = $"{Guid.NewGuid():N}{ext}";
            string stagedPath = Path.Combine(stagingDir, stagedName);
            File.Copy(fullPath, stagedPath, overwrite: true);

            return new MagicDockAssetValidationResult(true, stagedPath, isGif, fi.Length, null);
        }
        catch (Exception ex)
        {
            return new MagicDockAssetValidationResult(false, null, false, 0, $"读取图片失败：{ex.Message}");
        }
    }

    public static bool TryCommitAssetToWidgetDir(
        string stagedOrSourcePath,
        string widgetDir,
        string dataDirectory,
        out string assetFileName,
        out bool isAnimatedGif,
        out string error)
    {
        assetFileName = string.Empty;
        isAnimatedGif = false;
        error = string.Empty;

        var check = ValidateAndStage(stagedOrSourcePath, dataDirectory);
        if (!check.IsValid || string.IsNullOrEmpty(check.StagedPath))
        {
            error = check.ErrorMessage ?? "图标素材校验失败";
            return false;
        }

        try
        {
            Directory.CreateDirectory(widgetDir);
            isAnimatedGif = check.IsAnimatedGif;
            assetFileName = isAnimatedGif ? "asset.gif" : "asset.png";

            // Remove stale alternate extension if replacing png <-> gif
            string otherFile = Path.Combine(widgetDir, isAnimatedGif ? "asset.png" : "asset.gif");
            if (File.Exists(otherFile))
            {
                try { File.Delete(otherFile); } catch { }
            }

            string targetPath = Path.Combine(widgetDir, assetFileName);
            string tmpPath = targetPath + ".tmp";
            File.Copy(check.StagedPath, tmpPath, overwrite: true);
            File.Move(tmpPath, targetPath, overwrite: true);

            try { File.Delete(check.StagedPath); } catch { }
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    private static bool MatchesPrefix(byte[] data, byte[] prefix)
    {
        if (data.Length < prefix.Length) return false;
        for (int i = 0; i < prefix.Length; i++)
        {
            if (data[i] != prefix[i]) return false;
        }
        return true;
    }

    private static void CleanupOldStagedFilesSafe(string stagingDir)
    {
        try
        {
            var cutoff = DateTime.UtcNow.AddHours(-2);
            foreach (string f in Directory.EnumerateFiles(stagingDir))
            {
                try
                {
                    if (File.GetLastWriteTimeUtc(f) < cutoff)
                        File.Delete(f);
                }
                catch { }
            }
        }
        catch { }
    }
}

using System.Diagnostics;
using System.IO;
using System.Text.RegularExpressions;
using Microsoft.Win32;
using TaoView.Models;

namespace TaoView.Services;

public sealed partial class DesktopItemsService
{
    private static readonly HashSet<string> UninstallableTargetExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".exe", ".bat", ".cmd", ".msc", ".com", ".appref-ms"
    };

    private static readonly Regex MsiExecInstallFlagRegex = new(
        @"(^|\s)/[Ii](?=\s*\{)",
        RegexOptions.Compiled);

    internal sealed record UninstallRegistryEntry(
        string DisplayName,
        string? InstallLocation,
        string? DisplayIcon,
        string UninstallString,
        bool IsSystemComponent);

    public bool CanUninstallItem(DesktopFileItem item) => CanUninstallItemStatic(item);

    internal static bool CanUninstallItemStatic(DesktopFileItem? item)
    {
        if (item is null || item.IsDirectory || item.Category != DesktopItemCategory.App)
            return false;

        if (item.Extension.Equals(".lnk", StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrWhiteSpace(item.ShortcutTargetPath))
        {
            if (Directory.Exists(item.ShortcutTargetPath))
                return false;

            string targetExt = Path.GetExtension(item.ShortcutTargetPath);
            if (!string.IsNullOrEmpty(targetExt) && !UninstallableTargetExtensions.Contains(targetExt))
                return false;
        }

        return true;
    }

    public bool UninstallItem(DesktopFileItem item)
    {
        if (!CanUninstallItem(item)) return false;

        string? exePath = null;
        if (item.Extension.Equals(".lnk", StringComparison.OrdinalIgnoreCase))
        {
            exePath = !string.IsNullOrWhiteSpace(item.ShortcutTargetPath)
                ? item.ShortcutTargetPath
                : _iconExtractor.ResolveShortcut(item.FullPath)?.TargetPath;
        }
        else if (item.Extension.Equals(".exe", StringComparison.OrdinalIgnoreCase))
        {
            exePath = item.FullPath;
        }

        string normalizedDisplayName = NormalizeShortcutDisplayName(item.DisplayName);

        try
        {
            var entries = ReadUninstallRegistryEntries();
            var match = SelectBestUninstallEntry(entries, exePath, normalizedDisplayName);
            if (match is not null)
            {
                var (fileName, arguments) = ParseUninstallCommand(match.UninstallString);
                if (!string.IsNullOrWhiteSpace(fileName))
                {
                    Process.Start(new ProcessStartInfo(fileName, arguments)
                    {
                        UseShellExecute = true
                    });
                    return true;
                }
            }

            string? localUninstaller = FindLocalUninstaller(exePath);
            if (!string.IsNullOrWhiteSpace(localUninstaller))
            {
                Process.Start(new ProcessStartInfo(localUninstaller)
                {
                    UseShellExecute = true
                });
                return true;
            }

            Process.Start(new ProcessStartInfo("ms-settings:appsfeatures")
            {
                UseShellExecute = true
            });
            return true;
        }
        catch
        {
            return false;
        }
    }

    internal static string NormalizeShortcutDisplayName(string? displayName)
    {
        string s = (displayName ?? string.Empty).Trim();
        if (s.EndsWith(" - 快捷方式", StringComparison.OrdinalIgnoreCase))
            s = s[..^" - 快捷方式".Length].Trim();
        else if (s.EndsWith(" - Shortcut", StringComparison.OrdinalIgnoreCase))
            s = s[..^" - Shortcut".Length].Trim();
        return s;
    }

    internal static UninstallRegistryEntry? SelectBestUninstallEntry(
        IEnumerable<UninstallRegistryEntry> entries,
        string? exePath,
        string? normalizedDisplayName)
    {
        string? normExe = NormalizePathSafe(exePath);
        string? exeDir = !string.IsNullOrEmpty(normExe) ? NormalizeDirSafe(Path.GetDirectoryName(normExe)) : null;
        string? exeParentDir = GetParentDirIfSubfolder(exeDir);
        string nameQuery = (normalizedDisplayName ?? string.Empty).Trim();

        UninstallRegistryEntry? best = null;
        int bestScore = 0;

        foreach (var entry in entries)
        {
            if (entry.IsSystemComponent || string.IsNullOrWhiteSpace(entry.UninstallString))
                continue;

            int score = 0;

            if (!string.IsNullOrEmpty(normExe))
            {
                string? installDir = NormalizeDirSafe(entry.InstallLocation);
                if (!string.IsNullOrEmpty(installDir) &&
                    (string.Equals(exeDir, installDir, StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(exeParentDir, installDir, StringComparison.OrdinalIgnoreCase) ||
                     normExe.StartsWith(installDir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)))
                {
                    score = Math.Max(score, 100);
                }

                string? iconPath = NormalizeIconExecutablePath(entry.DisplayIcon);
                if (!string.IsNullOrEmpty(iconPath))
                {
                    string? iconDir = NormalizeDirSafe(Path.GetDirectoryName(iconPath));
                    if (string.Equals(iconPath, normExe, StringComparison.OrdinalIgnoreCase) ||
                        (!string.IsNullOrEmpty(exeDir) && string.Equals(iconDir, exeDir, StringComparison.OrdinalIgnoreCase)))
                    {
                        score = Math.Max(score, 100);
                    }
                }

                var (uninstFile, _) = ParseUninstallCommand(entry.UninstallString);
                string? normUninst = NormalizePathSafe(uninstFile);
                string? uninstDir = !string.IsNullOrEmpty(normUninst) ? NormalizeDirSafe(Path.GetDirectoryName(normUninst)) : null;
                if (!string.IsNullOrEmpty(uninstDir) &&
                    !IsSystemDir(uninstDir) &&
                    (string.Equals(uninstDir, exeDir, StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(uninstDir, exeParentDir, StringComparison.OrdinalIgnoreCase)))
                {
                    score = Math.Max(score, 100);
                }
            }

            if (!string.IsNullOrEmpty(nameQuery) && !string.IsNullOrWhiteSpace(entry.DisplayName))
            {
                string entryName = entry.DisplayName.Trim();
                if (nameQuery.Length >= 2 && string.Equals(entryName, nameQuery, StringComparison.OrdinalIgnoreCase))
                {
                    score = Math.Max(score, 60);
                }
                else if (nameQuery.Length >= 3 &&
                         (entryName.StartsWith(nameQuery, StringComparison.OrdinalIgnoreCase) ||
                          entryName.Contains(nameQuery, StringComparison.OrdinalIgnoreCase)))
                {
                    score = Math.Max(score, 45);
                }
            }

            if (score > bestScore)
            {
                bestScore = score;
                best = entry;
            }
        }

        return bestScore >= 45 ? best : null;
    }

    internal static (string FileName, string Arguments) ParseUninstallCommand(string rawCommand)
    {
        if (string.IsNullOrWhiteSpace(rawCommand)) return (string.Empty, string.Empty);

        string trimmed = rawCommand.Trim();
        string fileName;
        string arguments;

        if (trimmed.StartsWith('"'))
        {
            int endQuote = trimmed.IndexOf('"', 1);
            if (endQuote > 1)
            {
                fileName = trimmed[1..endQuote].Trim();
                arguments = trimmed[(endQuote + 1)..].Trim();
            }
            else
            {
                fileName = trimmed.Trim('"');
                arguments = string.Empty;
            }
        }
        else
        {
            int exeIdx = FindExeBoundary(trimmed);
            if (exeIdx > 0)
            {
                fileName = trimmed[..exeIdx].Trim();
                arguments = trimmed[exeIdx..].Trim();
            }
            else
            {
                int firstSpace = trimmed.IndexOfAny(new[] { ' ', '\t' });
                if (firstSpace > 0)
                {
                    fileName = trimmed[..firstSpace].Trim();
                    arguments = trimmed[(firstSpace + 1)..].Trim();
                }
                else
                {
                    fileName = trimmed;
                    arguments = string.Empty;
                }
            }
        }

        if (Path.GetFileName(fileName).Equals("msiexec.exe", StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrEmpty(arguments))
        {
            arguments = MsiExecInstallFlagRegex.Replace(arguments, "$1/X");
        }

        return (fileName, arguments);
    }

    private static int FindExeBoundary(string command)
    {
        int searchStart = 0;
        while (searchStart < command.Length)
        {
            int idx = command.IndexOf(".exe", searchStart, StringComparison.OrdinalIgnoreCase);
            if (idx < 0) return -1;
            int end = idx + 4;
            if (end == command.Length || char.IsWhiteSpace(command[end]))
                return end;
            searchStart = end;
        }
        return -1;
    }

    private static List<UninstallRegistryEntry> ReadUninstallRegistryEntries()
    {
        var result = new List<UninstallRegistryEntry>();
        const string uninstallPath = @"Software\Microsoft\Windows\CurrentVersion\Uninstall";
        const string wow64Path = @"Software\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall";

        ReadUninstallHive(Registry.CurrentUser, uninstallPath, result);
        ReadUninstallHive(Registry.LocalMachine, uninstallPath, result);
        ReadUninstallHive(Registry.LocalMachine, wow64Path, result);
        return result;
    }

    private static void ReadUninstallHive(RegistryKey hive, string subKeyPath, List<UninstallRegistryEntry> target)
    {
        try
        {
            using var root = hive.OpenSubKey(subKeyPath);
            if (root is null) return;

            foreach (string name in root.GetSubKeyNames())
            {
                try
                {
                    using var sub = root.OpenSubKey(name);
                    if (sub is null) continue;

                    string? uninstallString = sub.GetValue("UninstallString") as string;
                    if (string.IsNullOrWhiteSpace(uninstallString)) continue;

                    string displayName = (sub.GetValue("DisplayName") as string) ?? string.Empty;
                    string? installLocation = sub.GetValue("InstallLocation") as string;
                    string? displayIcon = sub.GetValue("DisplayIcon") as string;
                    bool isSystem = sub.GetValue("SystemComponent") is int sc && sc == 1;

                    target.Add(new UninstallRegistryEntry(
                        displayName,
                        installLocation,
                        displayIcon,
                        uninstallString,
                        isSystem));
                }
                catch { }
            }
        }
        catch { }
    }

    private static string? FindLocalUninstaller(string? exePath)
    {
        if (string.IsNullOrWhiteSpace(exePath)) return null;
        string? dir = Path.GetDirectoryName(exePath);
        if (string.IsNullOrWhiteSpace(dir)) return null;

        var dirsToProbe = new List<string> { dir };
        string? parent = GetParentDirIfSubfolder(dir);
        if (!string.IsNullOrWhiteSpace(parent)) dirsToProbe.Add(parent);

        string[] exactNames = { "unins000.exe", "uninstall.exe", "uninst.exe" };
        foreach (string d in dirsToProbe)
        {
            if (!Directory.Exists(d) || IsSystemDir(d)) continue;
            foreach (string name in exactNames)
            {
                string candidate = Path.Combine(d, name);
                if (File.Exists(candidate)) return candidate;
            }
            try
            {
                foreach (string file in Directory.EnumerateFiles(d, "*unins*.exe", SearchOption.TopDirectoryOnly))
                {
                    return file;
                }
            }
            catch { }
        }
        return null;
    }

    private static string? NormalizePathSafe(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        try
        {
            return Path.GetFullPath(path.Trim().Trim('"'));
        }
        catch
        {
            return path.Trim().Trim('"');
        }
    }

    private static string? NormalizeDirSafe(string? dir)
    {
        if (string.IsNullOrWhiteSpace(dir)) return null;
        string cleaned = dir.Trim().Trim('"').TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (string.IsNullOrEmpty(cleaned)) return null;
        try
        {
            return Path.GetFullPath(cleaned).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch
        {
            return cleaned;
        }
    }

    private static string? NormalizeIconExecutablePath(string? displayIcon)
    {
        if (string.IsNullOrWhiteSpace(displayIcon)) return null;
        string s = displayIcon.Trim();
        if (s.StartsWith('"'))
        {
            int endQuote = s.IndexOf('"', 1);
            if (endQuote > 1) s = s[1..endQuote];
        }
        else
        {
            int comma = s.LastIndexOf(',');
            if (comma > 0 && int.TryParse(s[(comma + 1)..].Trim(), out _))
                s = s[..comma];
        }
        return NormalizePathSafe(s);
    }

    private static string? GetParentDirIfSubfolder(string? dir)
    {
        if (string.IsNullOrWhiteSpace(dir)) return null;
        string leaf = Path.GetFileName(dir);
        if (leaf.Equals("bin", StringComparison.OrdinalIgnoreCase) ||
            leaf.StartsWith("app-", StringComparison.OrdinalIgnoreCase))
        {
            return NormalizeDirSafe(Path.GetDirectoryName(dir));
        }
        return null;
    }

    private static bool IsSystemDir(string dir)
    {
        string winDir = NormalizeDirSafe(Environment.GetFolderPath(Environment.SpecialFolder.Windows)) ?? @"C:\Windows";
        string sysDir = NormalizeDirSafe(Environment.SystemDirectory) ?? @"C:\Windows\System32";
        return string.Equals(dir, winDir, StringComparison.OrdinalIgnoreCase) ||
               string.Equals(dir, sysDir, StringComparison.OrdinalIgnoreCase);
    }
}

using System.Diagnostics;
using System.IO;
using System.Text.RegularExpressions;
using TaoView.Models;

namespace TaoView.Services;

internal enum DockWindowGroupActionKind
{
    None,
    Activate,
    Restore,
    Minimize
}

internal readonly record struct DockWindowGroupAction(DockWindowGroupActionKind Kind, nint TargetHwnd);

/// <summary>
/// Principled Dock click intent engine:
/// - Prevents tray-resident apps (Weixin / WeChat / QQ / Feishu / DingTalk / Telegram / Discord / Clash / Steam / etc.)
///   from spawning duplicate login windows when minimized to the system tray.
/// - Handles launcher-to-worker process aliases (e.g. WeChat <-> Weixin, Squirrel Update.exe --processStart Foo.exe).
/// - Handles multi-window app cycling vs single-window toggle-minimize cleanly.
/// </summary>
internal static class DockActivationPolicy
{
    private static readonly HashSet<string> MultiWindowOrShellProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "explorer",
        "msedge", "chrome", "firefox", "brave", "vivaldi", "opera", "arc", "chromium",
        "wt", "windowsterminal", "cmd", "powershell", "pwsh", "conhost",
        "notepad", "notepad++", "code", "cursor", "windsurf", "devenv",
        "mstsc", "msrdc", "msrdcw",
        "winword", "excel", "powerpnt", "onenote",
        "applicationframehost", "rundll32", "svchost"
    };

    private static readonly HashSet<string> TrayResidentSingleInstanceProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "weixin", "wechat", "wechatappex",
        "qq", "qqsclauncher", "tim",
        "feishu", "lark",
        "dingtalk", "dingtalklauncher",
        "telegram", "discord", "slack", "teams", "ms-teams",
        "cloudmusic", "qqmusic", "kugou", "kuwo", "spotify", "fomoplay",
        "clash-verge", "clash verge", "clash", "mihomo", "v2rayn", "flclash", "nekoray",
        "steam", "epicgameslauncher", "battlenet",
        "todesk", "sunloginclient", "rustdesk",
        "snipaste", "pixpin", "everything", "utools", "listary",
        "obs64", "obs32", "potplayermini64", "potplayer",
        "herdr-app", "taoview", "notion", "obsidian", "typora", "foxmail", "thunderbird"
    };

    private static readonly Dictionary<string, string[]> AliasGroups = new(StringComparer.OrdinalIgnoreCase)
    {
        ["weixin"] = new[] { "weixin", "wechat" },
        ["wechat"] = new[] { "wechat", "weixin" },
        ["dingtalk"] = new[] { "dingtalk", "dingtalklauncher" },
        ["dingtalklauncher"] = new[] { "dingtalk", "dingtalklauncher" },
        ["qq"] = new[] { "qq", "qqsclauncher" },
        ["qqsclauncher"] = new[] { "qq", "qqsclauncher" },
        ["feishu"] = new[] { "feishu", "lark" },
        ["lark"] = new[] { "lark", "feishu" },
        ["clash-verge"] = new[] { "clash-verge", "clash verge" },
        ["clash verge"] = new[] { "clash-verge", "clash verge" }
    };

    private static readonly Dictionary<string, string[]> LocalizedTooltipHints = new(StringComparer.OrdinalIgnoreCase)
    {
        ["weixin"] = new[] { "微信", "Weixin", "WeChat" },
        ["wechat"] = new[] { "微信", "WeChat", "Weixin" },
        ["qq"] = new[] { "QQ" },
        ["tim"] = new[] { "TIM" },
        ["feishu"] = new[] { "飞书", "Feishu", "Lark" },
        ["lark"] = new[] { "飞书", "Lark", "Feishu" },
        ["dingtalk"] = new[] { "钉钉", "DingTalk" },
        ["dingtalklauncher"] = new[] { "钉钉", "DingTalk" },
        ["cloudmusic"] = new[] { "网易云音乐", "NetEase" },
        ["qqmusic"] = new[] { "QQ音乐", "QQMusic" },
        ["sunloginclient"] = new[] { "向日葵", "Sunlogin" },
        ["clash-verge"] = new[] { "Clash Verge", "Clash" },
        ["telegram"] = new[] { "Telegram" },
        ["discord"] = new[] { "Discord" },
        ["steam"] = new[] { "Steam" },
        ["snipaste"] = new[] { "Snipaste" },
        ["everything"] = new[] { "Everything" }
    };

    private static readonly Regex SquirrelProcessStartRegex = new(
        @"--processStart(?:=|\s+)(?:""([^""]+)""|(\S+))",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static string GetPrimaryExecutableName(PinnedAppItem pin)
    {
        if (!string.IsNullOrWhiteSpace(pin.Arguments))
        {
            var m = SquirrelProcessStartRegex.Match(pin.Arguments);
            if (m.Success)
            {
                string target = !string.IsNullOrEmpty(m.Groups[1].Value) ? m.Groups[1].Value : m.Groups[2].Value;
                string stem = Path.GetFileNameWithoutExtension(target.Trim());
                if (!string.IsNullOrWhiteSpace(stem)) return stem;
            }
        }

        if (string.IsNullOrWhiteSpace(pin.ExecutablePath)) return string.Empty;
        string path = pin.ExecutablePath.Trim();
        if (path.StartsWith("shell:", StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith("ms-", StringComparison.OrdinalIgnoreCase))
        {
            return string.Empty;
        }
        return Path.GetFileNameWithoutExtension(path);
    }

    public static bool IsMultiWindowOrShellApp(PinnedAppItem pin)
    {
        if (pin.Kind != PinnedItemKind.App) return true;
        if (string.IsNullOrWhiteSpace(pin.ExecutablePath)) return true;

        string path = pin.ExecutablePath.Trim();
        if (path.StartsWith("shell:", StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith("ms-", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        // Standalone PWAs (e.g. --app-id=... / AUMID) are single-app shortcuts, not generic browser multi-window
        if (!string.IsNullOrWhiteSpace(pin.AppUserModelId) ||
            !string.IsNullOrWhiteSpace(TaoView.Native.WindowIdentityHelper.ExtractChromiumAppId(pin.Arguments)))
        {
            return false;
        }

        string exeName = GetPrimaryExecutableName(pin);
        return string.IsNullOrEmpty(exeName) || MultiWindowOrShellProcesses.Contains(exeName);
    }

    public static bool IsTrayResidentSingleInstanceApp(PinnedAppItem pin)
    {
        string exeName = GetPrimaryExecutableName(pin);
        if (string.IsNullOrEmpty(exeName)) return false;
        if (TrayResidentSingleInstanceProcesses.Contains(exeName)) return true;

        foreach (string alias in GetEquivalentProcessNames(pin))
        {
            if (TrayResidentSingleInstanceProcesses.Contains(alias))
                return true;
        }
        return false;
    }

    public static IReadOnlyList<string> GetEquivalentProcessNames(PinnedAppItem pin)
    {
        string exeName = GetPrimaryExecutableName(pin);
        if (string.IsNullOrEmpty(exeName)) return Array.Empty<string>();

        if (AliasGroups.TryGetValue(exeName, out var group))
            return group;

        return new[] { exeName };
    }

    public static IReadOnlyList<string> BuildLocalizedHints(PinnedAppItem pin)
    {
        var hints = new List<string>(6);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Add(string? s)
        {
            if (string.IsNullOrWhiteSpace(s)) return;
            string t = s.Trim();
            if (t.Length >= 2 && seen.Add(t))
                hints.Add(t);
        }

        Add(pin.Name);
        string exeName = GetPrimaryExecutableName(pin);
        Add(exeName);

        if (!string.IsNullOrEmpty(exeName) && LocalizedTooltipHints.TryGetValue(exeName, out var known))
        {
            foreach (string k in known) Add(k);
        }

        // Dynamically read localized ProductName / FileDescription from PE FileVersionInfo
        // (automatically discovers "微信", "飞书", "网易云音乐", etc. for any installed Windows app!)
        if (!string.IsNullOrWhiteSpace(pin.ExecutablePath) && File.Exists(pin.ExecutablePath))
        {
            try
            {
                var fvi = FileVersionInfo.GetVersionInfo(pin.ExecutablePath);
                Add(fvi.FileDescription);
                Add(fvi.ProductName);
            }
            catch { }
        }

        return hints;
    }

    public static bool MatchesRunningProcess(PinnedAppItem pin, string procName, string? procExePath)
    {
        if (string.IsNullOrWhiteSpace(procName)) return false;
        if (IsMultiWindowOrShellApp(pin)) return false;

        if (!string.IsNullOrWhiteSpace(pin.ExecutablePath) &&
            !string.IsNullOrWhiteSpace(procExePath) &&
            string.Equals(pin.ExecutablePath.Trim(), procExePath.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        foreach (string alias in GetEquivalentProcessNames(pin))
        {
            if (procName.Equals(alias, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    public static bool MatchesRealTrayItem(
        PinnedAppItem pin,
        IReadOnlyList<string> aliasProcNames,
        IReadOnlyList<string> localizedHints,
        SystemTrayItem trayItem)
    {
        // Never match synthetic registry-fallback items (which would fall back to Process.Start!)
        if (string.IsNullOrWhiteSpace(trayItem.Id) ||
            trayItem.Id.StartsWith("reg:", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(pin.ExecutablePath) &&
            !string.IsNullOrWhiteSpace(trayItem.ExecutablePath) &&
            string.Equals(pin.ExecutablePath.Trim(), trayItem.ExecutablePath.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(trayItem.ProcessName))
        {
            foreach (string alias in aliasProcNames)
            {
                if (trayItem.ProcessName.Equals(alias, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
        }

        string tip = trayItem.Tooltip ?? string.Empty;
        string disp = trayItem.DisplayName ?? string.Empty;
        foreach (string hint in localizedHints)
        {
            if (hint.Length < 2) continue;
            if (tip.Equals(hint, StringComparison.OrdinalIgnoreCase) ||
                disp.Equals(hint, StringComparison.OrdinalIgnoreCase) ||
                tip.Contains(hint, StringComparison.OrdinalIgnoreCase) ||
                disp.Contains(hint, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    public static bool ShouldFallbackLaunchWhenProcessRunning(
        PinnedAppItem pin,
        bool trayIconInvoked,
        bool hiddenWindowRestored)
    {
        if (trayIconInvoked || hiddenWindowRestored)
            return false;

        if (IsMultiWindowOrShellApp(pin))
            return true;

        // CRITICAL: Never blindly spawn a second instance of a running tray-resident app (e.g. Weixin / WeChat -> new login window!)
        if (IsTrayResidentSingleInstanceApp(pin))
            return false;

        return true;
    }

    public static DockWindowGroupAction ChooseMultiWindowAction(
        IReadOnlyList<WindowItem> groupWindows,
        nint currentForegroundHwnd)
    {
        if (groupWindows is null || groupWindows.Count == 0)
            return new DockWindowGroupAction(DockWindowGroupActionKind.None, 0);

        if (groupWindows.Count == 1)
        {
            var single = groupWindows[0];
            if (single.IsMinimized)
                return new DockWindowGroupAction(DockWindowGroupActionKind.Restore, single.Hwnd);
            if (single.Hwnd == currentForegroundHwnd || single.IsActive)
                return new DockWindowGroupAction(DockWindowGroupActionKind.Minimize, single.Hwnd);
            return new DockWindowGroupAction(DockWindowGroupActionKind.Activate, single.Hwnd);
        }

        // Multi-window group:
        // If one of the app's windows is currently active, cycle cleanly to the next window instead of hiding everything!
        int activeIdx = -1;
        for (int i = 0; i < groupWindows.Count; i++)
        {
            if (groupWindows[i].Hwnd == currentForegroundHwnd || groupWindows[i].IsActive)
            {
                activeIdx = i;
                break;
            }
        }

        if (activeIdx >= 0)
        {
            var next = groupWindows[(activeIdx + 1) % groupWindows.Count];
            return new DockWindowGroupAction(
                next.IsMinimized ? DockWindowGroupActionKind.Restore : DockWindowGroupActionKind.Activate,
                next.Hwnd);
        }

        // None active -> bring first non-minimized window to foreground, else restore first minimized window
        var nonMin = groupWindows.FirstOrDefault(w => !w.IsMinimized);
        if (nonMin is not null)
            return new DockWindowGroupAction(DockWindowGroupActionKind.Activate, nonMin.Hwnd);

        return new DockWindowGroupAction(DockWindowGroupActionKind.Restore, groupWindows[0].Hwnd);
    }
}

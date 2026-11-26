using System.Collections.Immutable;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32;
using TaoView.Models;
using TaoView.Native.Magic;

namespace TaoView.Services.Magic;

internal enum ReaEnvStatus { Ready, NeedsSetup, MissingNode }

internal sealed record ReaEnvironmentInfo(
    ReaEnvStatus Status,
    bool NodeAvailable,
    bool ReaPackageInstalled,
    bool ReaMcpConfigured,
    string? TargetClientId,
    string? NpxPath,
    string SetupCommandPreview);

internal sealed record LocalAppDiscoveryOutcome(
    MagicLocalAppProbe Probe,
    string? SanitizedApiContext,
    bool IsMediaAppIntent,
    bool NeedsReaConsent);

/// <summary>
/// Fast local application discovery &amp; safe static API extraction + dual REA readiness checker (#235):
/// - Stage A1 (&lt;150ms): fuzzy prefix/substring match (e.g. "FomoPlay" -> D:\Code\FomoPlayer) across
///   running processes + GetExtendedTcpTable loopback ports, Desktop/Start Menu shortcuts, Uninstall registry,
///   Program Files / AppData, and shallow fixed-drive dev folders (depth &lt;= 2) + package.json metadata.
/// - Stage A2: strictly skips secret files (.env*, *token*, *secret*, *cookie*, *auth*, *.key, Cookies, Local Storage,
///   reparse points, &gt;256 KiB) and extracts README/bridge/openapi/route signatures into a compact sanitized summary.
/// - Dual REA Check: verifies BOTH rea-agents package installed AND target CLI MCP config registers "rea".
/// - Explicit-consent REA setup runs strictly inside MagicJobProcessRunner hidden desktop (0 CMD flash).
/// </summary>
internal static class LocalAppDiscoveryService
{
    private const int MaxDocFileBytes = 262_144; // 256 KiB
    private const int MaxReadCharsPerFile = 16_384;
    private const int MaxDocFilesToScan = 6;
    private const int ReaSetupTimeoutMs = 120_000;

    private static readonly Regex AppNameTokenRegex = new(
        @"(?<![A-Za-z0-9])([A-Za-z][A-Za-z0-9_\-]{2,28})(?![A-Za-z0-9])",
        RegexOptions.Compiled);

    private static readonly Regex LocalIntegrationIntentRegex = new(
        @"歌词|播放|播放器|音乐|联动|接入|同步|本机应用|本地应用|软件|控制|fomo|spotify|netease|foobar|qqmusic|yesplay|music|lyric|player",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex KnownLocalAppRegex = new(
        @"浮墨|网易云|酷狗|qq音乐|fomo|spotify|netease|foobar|yesplay|potplayer|aimp|itunes",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex MediaIntentRegex = new(
        @"歌词|播放|音乐|歌名|歌手|曲目|切歌|music|lyric|player|spotify|fomo|netease|foobar|smtc",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly HashSet<string> StopWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "top", "bar", "topbar", "dock", "widget", "widgets", "magic", "taoview", "app", "api",
        "http", "https", "json", "rss", "xml", "txt", "llms", "openapi", "swagger", "html", "feed",
        "gif", "png", "icon", "music", "lyric", "lyrics", "player", "play", "pause", "next", "prev",
        "smtc", "rea", "mcp", "cli", "agy", "codex", "claude", "gemini", "opencode", "kimi",
        "ai", "aihot", "myhot", "news", "clock", "timer", "todo", "list", "daily", "weekly",
        "card", "panel", "desktop", "windows", "win11", "localhost", "port", "local", "show", "display",
        "read", "fetch", "auto", "update", "github", "stock", "weather", "pomodoro", "countdown"
    };

    public static bool HasExplicitUrl(string? requirement) =>
        !string.IsNullOrWhiteSpace(requirement) && MagicLanBroker.ExplicitUrlRegex.IsMatch(requirement);

    internal static string StripExplicitUrls(string? requirement) =>
        string.IsNullOrWhiteSpace(requirement)
            ? string.Empty
            : MagicLanBroker.ExplicitUrlRegex.Replace(requirement, " ");

    private static readonly Regex SecretFilenameRegex = new(
        @"(^\.env|token|secret|cookie|auth|credential|password|passwd|\.key$|\.pem$|\.pfx$|\.p12$|\.db$|\.sqlite|local\s*storage|session\s*storage)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex RedactSecretValueRegex = new(
        @"(sk-[A-Za-z0-9_\-]{8,}|Bearer\s+[A-Za-z0-9._\-]+|eyJ[A-Za-z0-9_.\-]{16,}|gh[pousr]_[A-Za-z0-9_]{10,}|(api[_-]?key|token|secret|password)\s*[:=]\s*[""']?[A-Za-z0-9._\-]{8,}[""']?)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex EndpointHintRegex = new(
        @"(http://(?:127\.0\.0\.1|localhost):\d{4,5}[^\s""'`<>)]*|\b(?:GET|POST)\s+/[A-Za-z0-9_/\-\?\=\{\}\.:&]+|pathname\s*===?\s*[""']/[A-Za-z0-9_/\-]+|app\.(?:get|post)\(\s*[""']/[A-Za-z0-9_/\-]+|\bPORT\b\s*[:=]\s*[^\r\n;]{1,40}|\.listen\(\s*\d{4,5})",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex PortNumberRegex = new(
        @"(?:127\.0\.0\.1|localhost|PORT\s*[:=]|\blisten\s*\()\s*:?\s*(\d{4,5})",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static bool HasLocalAppIntegrationIntent(string? requirement)
    {
        if (string.IsNullOrWhiteSpace(requirement)) return false;
        string stripped = StripExplicitUrls(requirement);
        // Explicit HTTP/HTTPS URL prompts (e.g. "阅读 http://192.168.x.x:3000/llms.txt 并做日报小组件")
        // should directly fetch the URL rather than probing local desktop apps or invoking REA,
        // unless the user ALSO explicitly asks to integrate a local desktop app.
        if (HasExplicitUrl(requirement) && !LocalIntegrationIntentRegex.IsMatch(stripped) && !KnownLocalAppRegex.IsMatch(stripped))
            return false;

        return LocalIntegrationIntentRegex.IsMatch(stripped) || KnownLocalAppRegex.IsMatch(stripped);
    }

    public static bool HasMediaIntent(string? requirement) =>
        !string.IsNullOrWhiteSpace(requirement) && MediaIntentRegex.IsMatch(StripExplicitUrls(requirement));

    public static string? ExtractAppQuery(string? requirement)
    {
        if (string.IsNullOrWhiteSpace(requirement)) return null;
        string stripped = StripExplicitUrls(requirement);

        // 1. Prefer explicit ASCII / CamelCase app identifiers (e.g. "FomoPlay", "FomoPlayer", "YesPlayMusic")
        foreach (Match m in AppNameTokenRegex.Matches(stripped))
        {
            string token = m.Groups[1].Value;
            if (StopWords.Contains(token)) continue;
            if (token.Length >= 4)
                return token;
        }

        // 2. Common Chinese app names
        if (stripped.Contains("浮墨", StringComparison.Ordinal)) return "FomoPlayer";
        if (stripped.Contains("网易云", StringComparison.Ordinal)) return "CloudMusic";
        if (stripped.Contains("酷狗", StringComparison.Ordinal)) return "KuGou";
        if (stripped.Contains("QQ音乐", StringComparison.OrdinalIgnoreCase)) return "QQMusic";
        return null;
    }

    public static LocalAppDiscoveryOutcome Discover(
        string requirement,
        MagicProvider targetProvider,
        IEnumerable<string>? customSearchRoots = null)
    {
        bool isMedia = HasMediaIntent(requirement);
        string? appQuery = ExtractAppQuery(requirement);
        var reaInfo = CheckReaEnvironment(targetProvider);

        if (string.IsNullOrWhiteSpace(appQuery))
        {
            var emptyProbe = new MagicLocalAppProbe(
                AppQuery: string.Empty,
                AppDisplayName: null,
                InstallDir: null,
                ConfigDir: null,
                ListeningPorts: ImmutableArray<int>.Empty,
                HasStaticApiHints: false,
                ReaPackageInstalled: reaInfo.ReaPackageInstalled,
                ReaMcpConfigured: reaInfo.ReaMcpConfigured,
                TargetCliClientId: reaInfo.TargetClientId,
                Summary: null);
            return new LocalAppDiscoveryOutcome(emptyProbe, null, isMedia, NeedsReaConsent: false);
        }

        var (bestDir, displayName, listeningPorts) = LocateAppDirectory(appQuery, customSearchRoots);
        string? apiContext = null;
        bool hasHints = false;

        if (!string.IsNullOrEmpty(bestDir) && Directory.Exists(bestDir))
        {
            apiContext = ExtractSanitizedStaticApiHints(bestDir, displayName ?? appQuery, listeningPorts, out hasHints);
        }

        string summary = hasHints
            ? $"已发现 {displayName ?? appQuery}（{bestDir}），已提取本地接口摘要"
            : !string.IsNullOrEmpty(bestDir)
                ? $"已发现 {displayName ?? appQuery}（{bestDir}），未检出明文接口文档"
                : $"未在常见目录找到 {appQuery}";

        var probe = new MagicLocalAppProbe(
            AppQuery: appQuery,
            AppDisplayName: displayName,
            InstallDir: bestDir,
            ConfigDir: null,
            ListeningPorts: listeningPorts,
            HasStaticApiHints: hasHints,
            ReaPackageInstalled: reaInfo.ReaPackageInstalled,
            ReaMcpConfigured: reaInfo.ReaMcpConfigured,
            TargetCliClientId: reaInfo.TargetClientId,
            Summary: summary);

        // Need explicit user REA consent ONLY when an actual local app install directory was found on disk
        // and static API hints were NOT found (never trigger REA for nonexistent names or web/LAN URLs).
        bool needsConsent = !hasHints && !string.IsNullOrEmpty(bestDir);

        return new LocalAppDiscoveryOutcome(probe, apiContext, isMedia, needsConsent);
    }

    public static MagicReaConsentRequest BuildConsentRequest(
        MagicLocalAppProbe probe,
        MagicProvider targetProvider,
        bool canFallbackToSmtc)
    {
        var reaInfo = CheckReaEnvironment(targetProvider);
        string riskSummary = reaInfo.Status switch
        {
            ReaEnvStatus.Ready =>
                $"将对 {probe.AppDisplayName ?? probe.AppQuery} 执行只读深度分析以识别本机接口。此过程可能用时较长，且相关风险由您自行承担。",
            ReaEnvStatus.MissingNode =>
                "深度分析需要本机 Node.js / npx 环境且可能用时较长、风险由您自行承担；当前未检测到 npx，可改用系统媒体接口（SMTC）。",
            _ =>
                $"将执行 `{reaInfo.SetupCommandPreview}` 为当前 CLI 注册 REA 工具并分析目标应用。此过程可能用时较长，且相关风险由您自行承担（会写入当前 CLI 的 MCP 配置，随后执行只读分析）。"
        };

        return new MagicReaConsentRequest(
            AppQuery: probe.AppQuery,
            TargetPath: probe.InstallDir,
            NeedsSetup: reaInfo.Status == ReaEnvStatus.NeedsSetup,
            SetupCommandPreview: reaInfo.SetupCommandPreview,
            RiskSummary: riskSummary,
            CanFallbackToSmtc: canFallbackToSmtc);
    }

    public static ReaEnvironmentInfo CheckReaEnvironment(
        MagicProvider provider,
        string? userProfileOverride = null,
        string? appDataOverride = null,
        string? localAppDataOverride = null)
    {
        string userProfile = userProfileOverride ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string appData = appDataOverride ?? Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        string localAppData = localAppDataOverride ?? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

        string? npxPath = FindOnPath("npx.cmd") ?? FindOnPath("npx.exe") ?? FindOnPath("npx");
        bool nodeAvailable = !string.IsNullOrEmpty(npxPath) || !string.IsNullOrEmpty(FindOnPath("node.exe"));

        bool pkgInstalled =
            Directory.Exists(Path.Combine(appData, "npm", "node_modules", "rea-agents")) ||
            Directory.Exists(Path.Combine(localAppData, "npm", "node_modules", "rea-agents")) ||
            File.Exists(Path.Combine(appData, "npm", "rea.cmd")) ||
            File.Exists(Path.Combine(localAppData, "npm", "rea.cmd"));

        string? clientId = MapProviderToReaClientId(provider);
        bool mcpConfigured = IsReaRegisteredInClientConfig(provider, userProfile, appData);

        string previewCmd = string.IsNullOrEmpty(clientId)
            ? "npx -y rea-agents@latest setup --yes"
            : $"npx -y rea-agents@latest setup --yes --client {clientId}";

        ReaEnvStatus status;
        if (pkgInstalled && mcpConfigured)
            status = ReaEnvStatus.Ready;
        else if (!nodeAvailable)
            status = ReaEnvStatus.MissingNode;
        else
            status = ReaEnvStatus.NeedsSetup;

        return new ReaEnvironmentInfo(
            Status: status,
            NodeAvailable: nodeAvailable,
            ReaPackageInstalled: pkgInstalled,
            ReaMcpConfigured: mcpConfigured,
            TargetClientId: clientId,
            NpxPath: npxPath,
            SetupCommandPreview: previewCmd);
    }

    public static async Task<(bool Ok, string Message)> RunReaSetupAsync(
        IMagicProcessRunner runner,
        MagicProvider targetProvider,
        CancellationToken ct = default)
    {
        var info = CheckReaEnvironment(targetProvider);
        if (info.Status == ReaEnvStatus.Ready)
            return (true, "REA 环境已就绪");
        if (info.Status == ReaEnvStatus.MissingNode || string.IsNullOrEmpty(info.NpxPath))
            return (false, "未检测到 Node.js / npx，无法自动配置 REA");

        string workDir = Path.Combine(MagicJobProcessRunner.GetTempBaseRoot(), "rea-setup-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(workDir);
        try
        {
            var args = new List<string> { "-y", "rea-agents@latest", "setup", "--yes" };
            if (!string.IsNullOrEmpty(info.TargetClientId))
            {
                args.Add("--client");
                args.Add(info.TargetClientId);
            }

            // Always wrap .cmd via cmd.exe /d /c? No! Avoid cmd flash by resolving node.exe + npx-cli.js when possible,
            // AND MagicJobProcessRunner already runs inside an invisible Win32 desktop (CreateDesktopW) with SW_HIDE!
            string fileName = info.NpxPath;
            IReadOnlyList<string> finalArgs = args;
            if (fileName.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase))
            {
                string? dir = Path.GetDirectoryName(fileName);
                string? nodeExe = dir is not null ? Path.Combine(dir, "node.exe") : null;
                string? npxCli = dir is not null ? Path.Combine(dir, "node_modules", "npm", "bin", "npx-cli.js") : null;
                if (nodeExe is not null && npxCli is not null && File.Exists(nodeExe) && File.Exists(npxCli))
                {
                    fileName = nodeExe;
                    var nodeArgs = new List<string>(args.Count + 1) { npxCli };
                    nodeArgs.AddRange(args);
                    finalArgs = nodeArgs;
                }
            }

            var spec = new MagicProcessSpec(
                FileName: fileName,
                Arguments: finalArgs,
                WorkingDirectory: workDir,
                TempRootDirectory: workDir,
                TimeoutMs: ReaSetupTimeoutMs,
                MaxStdoutBytes: 131_072,
                MaxStderrBytes: 32_768);

            var res = await runner.RunAsync(spec, ct).ConfigureAwait(false);
            if (!res.Started)
                return (false, $"启动 REA 安装失败：{res.StartError}");
            if (res.Cancelled)
                return (false, "已取消 REA 配置");
            if (res.TimedOut)
                return (false, "REA 配置超时（120 秒）");
            if (res.ExitCode != 0)
            {
                string detail = FirstNonEmptyLine(res.Stderr, res.Stdout) ?? $"退出码 {res.ExitCode}";
                return (false, $"REA 配置失败：{detail}");
            }

            var recheck = CheckReaEnvironment(targetProvider);
            return recheck.ReaMcpConfigured || recheck.ReaPackageInstalled
                ? (true, "REA 配置已完成")
                : (false, "REA 命令执行结束但未检测到 MCP 注册项");
        }
        finally
        {
            try { if (Directory.Exists(workDir)) Directory.Delete(workDir, recursive: true); } catch { }
        }
    }

    internal static string? MapProviderToReaClientId(MagicProvider provider) => provider switch
    {
        MagicProvider.Agy => "antigravity",
        MagicProvider.Codex => "codex",
        MagicProvider.Claude => "claude_code",
        MagicProvider.Gemini => "gemini_cli",
        MagicProvider.OpenCode => "opencode",
        MagicProvider.Kimi => "kimi",
        _ => null
    };

    private static bool IsReaRegisteredInClientConfig(MagicProvider provider, string userProfile, string appData)
    {
        var candidateFiles = new List<string>();
        switch (provider)
        {
            case MagicProvider.Agy:
                candidateFiles.Add(Path.Combine(userProfile, ".gemini", "config", "mcp_config.json"));
                candidateFiles.Add(Path.Combine(userProfile, ".gemini", "antigravity", "mcp_config.json"));
                break;
            case MagicProvider.Codex:
                candidateFiles.Add(Path.Combine(userProfile, ".codex", "config.toml"));
                break;
            case MagicProvider.Claude:
                candidateFiles.Add(Path.Combine(userProfile, ".claude.json"));
                candidateFiles.Add(Path.Combine(userProfile, ".claude", "settings.json"));
                break;
            case MagicProvider.Gemini:
                candidateFiles.Add(Path.Combine(userProfile, ".gemini", "settings.json"));
                break;
            case MagicProvider.Kimi:
                candidateFiles.Add(Path.Combine(userProfile, ".kimi", "mcp.json"));
                break;
            default:
                candidateFiles.Add(Path.Combine(userProfile, ".gemini", "config", "mcp_config.json"));
                candidateFiles.Add(Path.Combine(userProfile, ".gemini", "antigravity", "mcp_config.json"));
                candidateFiles.Add(Path.Combine(userProfile, ".codex", "config.toml"));
                candidateFiles.Add(Path.Combine(userProfile, ".claude.json"));
                candidateFiles.Add(Path.Combine(appData, "Claude", "claude_desktop_config.json"));
                break;
        }

        foreach (string path in candidateFiles)
        {
            try
            {
                if (!File.Exists(path)) continue;
                string content = File.ReadAllText(path, Encoding.UTF8);
                if (content.Contains("\"rea\"", StringComparison.OrdinalIgnoreCase) ||
                    content.Contains("rea-agents", StringComparison.OrdinalIgnoreCase) ||
                    content.Contains("[mcp_servers.rea]", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            catch { }
        }
        return false;
    }

    private static (string? BestDir, string? DisplayName, ImmutableArray<int> ListeningPorts) LocateAppDirectory(
        string appQuery,
        IEnumerable<string>? customSearchRoots)
    {
        string normQuery = NormalizeToken(appQuery);
        string? bestDir = null;
        string? bestDisplay = null;
        int bestScore = 0;
        var ports = new HashSet<int>();

        void ConsiderCandidate(string dirPath, string candidateName, int bonus = 0)
        {
            if (string.IsNullOrWhiteSpace(dirPath) || !Directory.Exists(dirPath)) return;
            try
            {
                if ((File.GetAttributes(dirPath) & FileAttributes.ReparsePoint) != 0) return;
            }
            catch { return; }

            int score = ScoreFuzzyMatch(normQuery, NormalizeToken(candidateName)) + bonus;
            string? pkgDisplay = null;
            string pkgPath = Path.Combine(dirPath, "package.json");
            if (File.Exists(pkgPath))
            {
                try
                {
                    var fi = new FileInfo(pkgPath);
                    if (fi.Length <= 65_536)
                    {
                        using var doc = JsonDocument.Parse(File.ReadAllText(pkgPath, Encoding.UTF8));
                        var r = doc.RootElement;
                        foreach (string field in new[] { "name", "productName", "displayName" })
                        {
                            if (r.TryGetProperty(field, out var fel) && fel.ValueKind == JsonValueKind.String)
                            {
                                string v = fel.GetString() ?? string.Empty;
                                int s2 = ScoreFuzzyMatch(normQuery, NormalizeToken(v)) + bonus + 10;
                                if (s2 > score) { score = s2; pkgDisplay = v; }
                                pkgDisplay ??= v;
                            }
                        }
                        if (r.TryGetProperty("build", out var buildEl) && buildEl.ValueKind == JsonValueKind.Object)
                        {
                            foreach (string field in new[] { "productName", "appId" })
                            {
                                if (buildEl.TryGetProperty(field, out var fel) && fel.ValueKind == JsonValueKind.String)
                                {
                                    string v = fel.GetString() ?? string.Empty;
                                    int s2 = ScoreFuzzyMatch(normQuery, NormalizeToken(v)) + bonus + 10;
                                    if (s2 > score) { score = s2; pkgDisplay = v; }
                                }
                            }
                        }
                    }
                }
                catch { }
            }

            if (score > bestScore && score >= 60)
            {
                bestScore = score;
                bestDir = dirPath;
                bestDisplay = pkgDisplay ?? candidateName;
            }
        }

        if (customSearchRoots is not null)
        {
            foreach (string root in customSearchRoots)
                ScanDirectoryShallow(root, 2, ConsiderCandidate);
        }
        else
        {
            // 1. Running processes + GetExtendedTcpTable listening loopback ports
            var pidPorts = GetLoopbackListeningPortsByPid();
            try
            {
                foreach (var proc in Process.GetProcesses())
                {
                    try
                    {
                        string pname = proc.ProcessName;
                        if (ScoreFuzzyMatch(normQuery, NormalizeToken(pname)) >= 60)
                        {
                            if (pidPorts.TryGetValue(proc.Id, out var pList))
                            {
                                foreach (int p in pList) ports.Add(p);
                            }
                            string? exePath = null;
                            try { exePath = proc.MainModule?.FileName; } catch { }
                            string? dir = !string.IsNullOrEmpty(exePath) ? Path.GetDirectoryName(exePath) : null;
                            if (!string.IsNullOrEmpty(dir))
                                ConsiderCandidate(dir, pname, bonus: 25);
                        }
                    }
                    catch { }
                    finally
                    {
                        proc.Dispose();
                    }
                }
            }
            catch { }

            // 2. Uninstall registry entries
            ScanUninstallRegistry(normQuery, ConsiderCandidate);

            // 3. Common install & developer directories (depth <= 2)
            var searchRoots = new List<string>
            {
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs"),
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData)
            };

            try
            {
                foreach (var drive in DriveInfo.GetDrives())
                {
                    if (drive.DriveType != DriveType.Fixed || !drive.IsReady) continue;
                    string root = drive.RootDirectory.FullName;
                    foreach (string sub in new[] { "Code", "Projects", "Programs", "Apps", "Dev" })
                    {
                        string p = Path.Combine(root, sub);
                        if (Directory.Exists(p)) searchRoots.Add(p);
                    }
                }
            }
            catch { }

            foreach (string root in searchRoots.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                ScanDirectoryShallow(root, maxDepth: 1, ConsiderCandidate);
            }
        }

        return (bestDir, bestDisplay, ports.OrderBy(p => p).ToImmutableArray());
    }

    private static void ScanDirectoryShallow(string rootDir, int maxDepth, Action<string, string, int> consider)
    {
        if (string.IsNullOrWhiteSpace(rootDir) || !Directory.Exists(rootDir)) return;
        try
        {
            foreach (string sub in Directory.EnumerateDirectories(rootDir))
            {
                string name = Path.GetFileName(sub);
                if (name.StartsWith('.') || name.Equals("node_modules", StringComparison.OrdinalIgnoreCase)) continue;
                consider(sub, name, 0);
                if (maxDepth > 1)
                {
                    ScanDirectoryShallow(sub, maxDepth - 1, consider);
                }
            }
        }
        catch { }
    }

    private static void ScanUninstallRegistry(string normQuery, Action<string, string, int> consider)
    {
        var roots = new (RegistryKey Hive, string SubKey)[]
        {
            (Registry.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Uninstall"),
            (Registry.LocalMachine, @"Software\Microsoft\Windows\CurrentVersion\Uninstall"),
            (Registry.LocalMachine, @"Software\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall")
        };

        foreach (var (hive, subKey) in roots)
        {
            try
            {
                using var baseKey = hive.OpenSubKey(subKey);
                if (baseKey is null) continue;
                foreach (string name in baseKey.GetSubKeyNames())
                {
                    try
                    {
                        using var appKey = baseKey.OpenSubKey(name);
                        if (appKey is null) continue;
                        string? display = appKey.GetValue("DisplayName") as string;
                        if (string.IsNullOrWhiteSpace(display)) continue;
                        if (ScoreFuzzyMatch(normQuery, NormalizeToken(display)) < 60) continue;

                        string? loc = appKey.GetValue("InstallLocation") as string;
                        if (string.IsNullOrWhiteSpace(loc))
                        {
                            string? icon = appKey.GetValue("DisplayIcon") as string;
                            if (!string.IsNullOrWhiteSpace(icon))
                                loc = Path.GetDirectoryName(icon.Trim('"').Split(',')[0]);
                        }
                        if (!string.IsNullOrWhiteSpace(loc) && Directory.Exists(loc))
                            consider(loc, display, 15);
                    }
                    catch { }
                }
            }
            catch { }
        }
    }

    internal static string? ExtractSanitizedStaticApiHints(
        string installDir,
        string displayName,
        ImmutableArray<int> runningPorts,
        out bool hasHints)
    {
        hasHints = false;
        var candidateFiles = new List<string>();
        string[] preferredRelPaths =
        {
            "bridge\\README.md", "README.md", "docs\\api.md", "docs\\README.md",
            "openapi.json", "swagger.json", "bridge\\server.js", "server.js", "api\\server.js"
        };

        foreach (string rel in preferredRelPaths)
        {
            string full = Path.Combine(installDir, rel);
            if (IsSafeInspectableFile(full))
                candidateFiles.Add(full);
            if (candidateFiles.Count >= MaxDocFilesToScan) break;
        }

        var foundEndpoints = new HashSet<string>(StringComparer.Ordinal);
        var foundPorts = new HashSet<int>(runningPorts);
        var excerptLines = new List<string>();

        foreach (string file in candidateFiles)
        {
            try
            {
                string raw = ReadSafePrefix(file, MaxReadCharsPerFile);
                foreach (Match pm in PortNumberRegex.Matches(raw))
                {
                    if (int.TryParse(pm.Groups[1].Value, out int p) && p is >= 1024 and <= 65535)
                        foundPorts.Add(p);
                }

                foreach (Match em in EndpointHintRegex.Matches(raw))
                {
                    string h = RedactSecretValueRegex.Replace(em.Value.Trim(), "***");
                    if (h.Length > 0 && h.Length <= 140)
                        foundEndpoints.Add(h);
                }

                // Include compact lines mentioning /api or 127.0.0.1 or localhost
                foreach (string line in raw.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    string t = line.Trim();
                    if (t.Length < 4 || t.Length > 180) continue;
                    if (t.Contains("/api/", StringComparison.OrdinalIgnoreCase) ||
                        t.Contains("/events", StringComparison.OrdinalIgnoreCase) ||
                        t.Contains("127.0.0.1", StringComparison.OrdinalIgnoreCase) ||
                        t.Contains("localhost:", StringComparison.OrdinalIgnoreCase))
                    {
                        string clean = RedactSecretValueRegex.Replace(t, "***");
                        if (!excerptLines.Contains(clean))
                            excerptLines.Add(clean);
                        if (excerptLines.Count >= 18) break;
                    }
                }
            }
            catch { }
        }

        if (foundEndpoints.Count == 0 && excerptLines.Count == 0)
            return null;

        hasHints = true;
        var sb = new StringBuilder(1024);
        sb.AppendLine($"LOCAL APP DISCOVERED: {displayName} (path: {installDir})");
        if (foundPorts.Count > 0)
            sb.AppendLine($"DETECTED LOOPBACK PORTS: {string.Join(", ", foundPorts.OrderBy(p => p))}");
        if (foundEndpoints.Count > 0)
        {
            sb.AppendLine("DETECTED LOCAL ENDPOINTS:");
            foreach (string ep in foundEndpoints.Take(16))
                sb.AppendLine($"  - {ep}");
        }
        if (excerptLines.Count > 0)
        {
            sb.AppendLine("DOC/ROUTE EXCERPTS:");
            foreach (string l in excerptLines.Take(12))
                sb.AppendLine($"  {l}");
        }
        return sb.ToString();
    }

    internal static bool IsSafeInspectableFile(string fullPath)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(fullPath) || !File.Exists(fullPath)) return false;
            string name = Path.GetFileName(fullPath);
            if (SecretFilenameRegex.IsMatch(name) || SecretFilenameRegex.IsMatch(fullPath))
                return false;

            var attrs = File.GetAttributes(fullPath);
            if ((attrs & FileAttributes.ReparsePoint) != 0) return false;

            var fi = new FileInfo(fullPath);
            return fi.Length > 0 && fi.Length <= MaxDocFileBytes;
        }
        catch
        {
            return false;
        }
    }

    private static string ReadSafePrefix(string filePath, int maxChars)
    {
        using var sr = new StreamReader(filePath, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        char[] buf = new char[maxChars];
        int n = sr.Read(buf, 0, buf.Length);
        return n > 0 ? new string(buf, 0, n) : string.Empty;
    }

    internal static int ScoreFuzzyMatch(string normQuery, string normCandidate)
    {
        if (string.IsNullOrEmpty(normQuery) || string.IsNullOrEmpty(normCandidate)) return 0;
        if (normQuery == normCandidate) return 100;
        if (normCandidate.StartsWith(normQuery, StringComparison.Ordinal) ||
            normQuery.StartsWith(normCandidate, StringComparison.Ordinal))
        {
            int minLen = Math.Min(normQuery.Length, normCandidate.Length);
            int maxLen = Math.Max(normQuery.Length, normCandidate.Length);
            return minLen >= 4 ? 75 + (int)(20.0 * minLen / maxLen) : 0;
        }
        if (normQuery.Length >= 4 && normCandidate.Contains(normQuery, StringComparison.Ordinal))
            return 68;
        return 0;
    }

    private static string NormalizeToken(string s)
    {
        var sb = new StringBuilder(s.Length);
        foreach (char c in s)
        {
            if (char.IsLetterOrDigit(c))
                sb.Append(char.ToLowerInvariant(c));
        }
        return sb.ToString();
    }

    private static string? FindOnPath(string fileName)
    {
        string pathEnv = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        foreach (string dir in pathEnv.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                string candidate = Path.Combine(dir.Trim(), fileName);
                if (File.Exists(candidate)) return candidate;
            }
            catch { }
        }
        return null;
    }

    private static string? FirstNonEmptyLine(string? a, string? b)
    {
        string text = !string.IsNullOrWhiteSpace(a) ? a : (b ?? string.Empty);
        foreach (string line in text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
        {
            string t = line.Trim();
            if (t.Length > 0) return t.Length > 140 ? t[..140] + "…" : t;
        }
        return null;
    }

    #region GetExtendedTcpTable (Listening Loopback TCP Ports by PID)

    private const int AfInet = 2;
    private const int TcpTableOwnerPidListener = 3;

    [DllImport("iphlpapi.dll", SetLastError = true)]
    private static extern uint GetExtendedTcpTable(
        nint pTcpTable,
        ref int dwOutBufLen,
        bool sort,
        int ipVersion,
        int tblClass,
        uint reserved = 0);

    [StructLayout(LayoutKind.Sequential)]
    private struct MibTcpRowOwnerPid
    {
        public uint State;
        public uint LocalAddr;
        public uint LocalPort;
        public uint RemoteAddr;
        public uint RemotePort;
        public int OwningPid;
    }

    private static Dictionary<int, List<int>> GetLoopbackListeningPortsByPid()
    {
        var map = new Dictionary<int, List<int>>();
        int bufSize = 0;
        _ = GetExtendedTcpTable(0, ref bufSize, false, AfInet, TcpTableOwnerPidListener);
        if (bufSize <= 0 || bufSize > 4 * 1024 * 1024) return map;

        nint buffer = Marshal.AllocHGlobal(bufSize);
        try
        {
            if (GetExtendedTcpTable(buffer, ref bufSize, false, AfInet, TcpTableOwnerPidListener) != 0)
                return map;

            int numEntries = Marshal.ReadInt32(buffer);
            int rowSize = Marshal.SizeOf<MibTcpRowOwnerPid>();
            nint rowPtr = buffer + 4;

            for (int i = 0; i < numEntries; i++)
            {
                var row = Marshal.PtrToStructure<MibTcpRowOwnerPid>(rowPtr);
                rowPtr += rowSize;

                // Loopback 127.0.0.1 (0x0100007F) or 0.0.0.0 (0)
                if (row.LocalAddr != 0x0100007Fu && row.LocalAddr != 0u) continue;
                int port = IPAddress.NetworkToHostOrder((short)(row.LocalPort & 0xFFFF)) & 0xFFFF;
                if (port < 1024 || port > 65535) continue;

                if (!map.TryGetValue(row.OwningPid, out var list))
                {
                    list = new List<int>();
                    map[row.OwningPid] = list;
                }
                if (!list.Contains(port)) list.Add(port);
            }
        }
        catch { }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
        return map;
    }

    #endregion
}

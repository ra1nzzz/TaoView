using System.Collections.Immutable;
using System.IO;
using System.Text.RegularExpressions;
using TaoView.Models;
using TaoView.Native.Magic;
using TaoView.Services.Magic;

namespace TaoView.Services;

/// <summary>
/// Discovers &amp; probes local Agent CLIs in priority order: agy -> codex -> claude -> gemini -> opencode -> kimi.
/// - Native .exe strictly preferred over .cmd shims.
/// - npm .cmd shims safely unwrapped to node.exe + node_modules entry script (zero cmd.exe injection surface).
/// - Async --version probe (3s timeout) cached for 10 minutes; forceRefresh bypasses cache.
/// - Zero-CLI state is cleanly reported without throwing or disrupting TaoView.
/// </summary>
public sealed class AgentCliService : IAgentCliService, IDisposable
{
    private static readonly TimeSpan CacheTtl = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan ZeroReadyCacheTtl = TimeSpan.FromSeconds(8);
    private const int ProbeTimeoutMs = 6500;

    private sealed record ProviderSpec(
        MagicProvider Provider,
        string CommandName,
        string DisplayName,
        Uri InstallUri,
        Func<string[]> FixedPaths);

    private static readonly ProviderSpec[] Specs =
    {
        new(
            MagicProvider.Agy,
            "agy",
            "Antigravity CLI (agy)",
            new Uri("https://antigravity.google/docs/cli-getting-started"),
            () => new[]
            {
                Path.Combine(LocalAppData(), @"agy\bin\agy.exe"),
                Path.Combine(UserProfile(), @".local\bin\agy.exe")
            }),
        new(
            MagicProvider.Codex,
            "codex",
            "OpenAI Codex CLI",
            new Uri("https://developers.openai.com/codex/cli/"),
            () => new[]
            {
                Path.Combine(LocalAppData(), @"Programs\OpenAI\Codex\bin\codex.exe"),
                Path.Combine(UserProfile(), @".local\bin\codex.exe"),
                Path.Combine(AppData(), @"npm\codex.cmd")
            }),
        new(
            MagicProvider.StepCode,
            "step",
            "Step Code CLI",
            new Uri("https://stepfun.ai"),
            () => new[]
            {
                Path.Combine(UserProfile(), @".stepcode\bin\step.exe"),
                Path.Combine(UserProfile(), @".stepcode\bin\stepcode.exe"),
                Path.Combine(LocalAppData(), @"Programs\stepcode\step.exe"),
                Path.Combine(LocalAppData(), @"stepcode\bin\step.exe"),
                Path.Combine(UserProfile(), @".local\bin\step.exe"),
                Path.Combine(UserProfile(), @".local\bin\stepcode.exe"),
                Path.Combine(AppData(), @"npm\step.cmd"),
                Path.Combine(AppData(), @"npm\stepcode.cmd")
            }),
        new(
            MagicProvider.Claude,
            "claude",
            "Claude Code",
            new Uri("https://code.claude.com/docs/en/setup"),
            () => new[]
            {
                Path.Combine(UserProfile(), @".local\bin\claude.exe"),
                Path.Combine(LocalAppData(), @"Programs\claude\claude.exe"),
                Path.Combine(AppData(), @"npm\claude.cmd")
            }),
        new(
            MagicProvider.Gemini,
            "gemini",
            "Gemini CLI",
            new Uri("https://geminicli.com/docs/get-started/installation/"),
            () => new[]
            {
                Path.Combine(UserProfile(), @".local\bin\gemini.exe"),
                Path.Combine(AppData(), @"npm\gemini.cmd")
            }),
        new(
            MagicProvider.OpenCode,
            "opencode",
            "OpenCode CLI",
            new Uri("https://opencode.ai/docs/cli/"),
            () => new[]
            {
                Path.Combine(UserProfile(), @".opencode\bin\opencode.exe"),
                Path.Combine(UserProfile(), @".local\bin\opencode.exe"),
                Path.Combine(AppData(), @"npm\opencode.cmd")
            }),
        new(
            MagicProvider.Kimi,
            "kimi",
            "Kimi CLI",
            new Uri("https://moonshotai.github.io/kimi-cli/en/guides/getting-started.html"),
            () => new[]
            {
                Path.Combine(UserProfile(), @".kimi-code\bin\kimi.exe"),
                Path.Combine(UserProfile(), @".local\bin\kimi.exe")
            })
    };

    private static readonly Regex NpmEntryRegex = new(
        @"%dp0%\\(?<rel>node_modules\\[^""\r\n]+?\.(?:mjs|cjs|js))",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private readonly IConfigService _config;
    private readonly IMagicProcessRunner _runner;
    private readonly SemaphoreSlim _detectGate = new(1, 1);
    private readonly Dictionary<MagicProvider, MagicCliExecutable> _executables = new();

    private ImmutableArray<AgentCliInfo> _current = ImmutableArray<AgentCliInfo>.Empty;
    private DateTimeOffset _lastDetectUtc = DateTimeOffset.MinValue;
    private string _lastCacheSignature = string.Empty;
    private bool _disposed;

    internal enum MagicAuthState { Present, Absent, Unknown }

    public ImmutableArray<AgentCliInfo> Current => _current;
    public event Action<ImmutableArray<AgentCliInfo>>? Changed;

    public AgentCliService(IConfigService config)
        : this(config, new MagicJobProcessRunner())
    {
    }

    internal AgentCliService(IConfigService config, IMagicProcessRunner runner)
    {
        _config = config;
        _runner = runner;
        _current = Specs.Select(s => new AgentCliInfo(
            s.Provider,
            s.DisplayName,
            MagicAvailability.Probing,
            null,
            null,
            s.InstallUri,
            "待检测")).ToImmutableArray();
    }

    public async Task<ImmutableArray<AgentCliInfo>> DetectAsync(bool forceRefresh = false, CancellationToken ct = default)
    {
        string currentSig = BuildCacheSignature();
        if (CanServeFromCache(forceRefresh, currentSig))
        {
            return _current;
        }

        await _detectGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            currentSig = BuildCacheSignature();
            if (CanServeFromCache(forceRefresh, currentSig))
            {
                return _current;
            }

            var pathDirs = CollectSafePathDirectories();
            string? nodeExe = ResolveNodeExecutable(pathDirs);
            var disabledSet = new HashSet<string>(
                _config.Current.MagicWidgets?.DisabledProviders ?? new List<string>(),
                StringComparer.OrdinalIgnoreCase);

            var tasks = Specs.Select(spec => ProbeSingleProviderAsync(spec, pathDirs, nodeExe, disabledSet, ct)).ToArray();
            var probed = await Task.WhenAll(tasks).ConfigureAwait(false);

            var infos = ImmutableArray.CreateBuilder<AgentCliInfo>(Specs.Length);
            lock (_executables)
            {
                _executables.Clear();
                foreach (var (info, exec) in probed)
                {
                    infos.Add(info);
                    if (exec is not null)
                    {
                        _executables[info.Provider] = exec;
                    }
                }
            }

            var result = infos.ToImmutable();
            _current = result;
            _lastCacheSignature = currentSig;
            _lastDetectUtc = DateTimeOffset.UtcNow;
            DispatchUi(() => Changed?.Invoke(result));
            return result;
        }
        finally
        {
            _detectGate.Release();
        }
    }

    private bool CanServeFromCache(bool forceRefresh, string currentSig)
    {
        if (forceRefresh || _lastDetectUtc == DateTimeOffset.MinValue) return false;
        if (!string.Equals(currentSig, _lastCacheSignature, StringComparison.Ordinal)) return false;
        if (_current.Length != Specs.Length || _current.Any(c => c.Availability == MagicAvailability.Probing)) return false;

        // Never poison the 10-minute cache when 0 engines were Ready (e.g. cold boot / Defender AV scan timeout)
        bool hasReady = _current.Any(c => c.Availability == MagicAvailability.Ready);
        bool hasTransientFailure = _current.Any(c => c.Availability == MagicAvailability.ProbeFailed);
        if (!hasReady && hasTransientFailure) return false;

        TimeSpan ttl = hasReady ? CacheTtl : ZeroReadyCacheTtl;
        return DateTimeOffset.UtcNow - _lastDetectUtc < ttl;
    }

    private string BuildCacheSignature()
    {
        string disabled = BuildDisabledSignature();
        string creds = BuildCredentialStamp(UserProfile(), Environment.GetEnvironmentVariable);
        return $"{disabled}|{creds}";
    }

    internal static string BuildCredentialStamp(string userProfile, Func<string, string?> getEnv)
    {
        string[] files =
        {
            Path.Combine(userProfile, @".gemini\antigravity-cli\jetski_state.pbtxt"),
            Path.Combine(userProfile, @".codex\auth.json"),
            Path.Combine(userProfile, @".codex\config.toml"),
            Path.Combine(userProfile, @".claude\.credentials.json"),
            Path.Combine(userProfile, @".claude\settings.json"),
            Path.Combine(userProfile, @".claude.json"),
            Path.Combine(userProfile, @".gemini\oauth_creds.json"),
            Path.Combine(userProfile, @".kimi\config.toml"),
            Path.Combine(userProfile, @".kimi\auth.json"),
            Path.Combine(userProfile, @".kimi\token.json"),
            Path.Combine(userProfile, @".stepcode\auth.json"),
            Path.Combine(userProfile, @".stepcode\step-login.json"),
            Path.Combine(userProfile, @".stepcode\agent\auth.json")
        };

        var parts = new List<string>(files.Length + 8);
        foreach (string path in files)
        {
            try
            {
                var fi = new FileInfo(path);
                parts.Add(fi.Exists ? $"{fi.LastWriteTimeUtc.Ticks}:{fi.Length}" : "0");
            }
            catch
            {
                parts.Add("0");
            }
        }

        // Also stamp .kimi\credentials directory mtime if present
        try
        {
            string kimiCredDir = Path.Combine(userProfile, @".kimi\credentials");
            if (Directory.Exists(kimiCredDir))
            {
                var di = new DirectoryInfo(kimiCredDir);
                int count = Directory.EnumerateFiles(kimiCredDir, "*.json").Count();
                parts.Add($"{di.LastWriteTimeUtc.Ticks}:{count}");
            }
            else
            {
                parts.Add("0");
            }
        }
        catch { parts.Add("0"); }

        string[] envKeys = { "GEMINI_API_KEY", "GOOGLE_API_KEY", "OPENAI_API_KEY", "ANTHROPIC_API_KEY", "ANTHROPIC_AUTH_TOKEN", "KIMI_API_KEY", "MOONSHOT_API_KEY", "STEP_API_KEY" };
        int envMask = 0;
        for (int i = 0; i < envKeys.Length; i++)
        {
            if (!string.IsNullOrWhiteSpace(getEnv(envKeys[i]))) envMask |= (1 << i);
        }
        parts.Add(envMask.ToString());
        return string.Join(";", parts);
    }

    internal static MagicAuthState CheckLocalCredentials(
        MagicProvider provider,
        string userProfile,
        Func<string, string?> getEnv)
    {
        try
        {
            switch (provider)
            {
                case MagicProvider.Agy:
                {
                    if (!string.IsNullOrWhiteSpace(getEnv("GEMINI_API_KEY")))
                        return MagicAuthState.Present;
                    string pbtxt = Path.Combine(userProfile, @".gemini\antigravity-cli\jetski_state.pbtxt");
                    return HasNonEmptyFile(pbtxt, minBytes: 4) ? MagicAuthState.Present : MagicAuthState.Absent;
                }

                case MagicProvider.Codex:
                {
                    if (!string.IsNullOrWhiteSpace(getEnv("OPENAI_API_KEY")))
                        return MagicAuthState.Present;
                    string authJson = Path.Combine(userProfile, @".codex\auth.json");
                    if (HasNonEmptyFile(authJson, minBytes: 4))
                        return MagicAuthState.Present;
                    string configToml = Path.Combine(userProfile, @".codex\config.toml");
                    string? tomlText = ReadSmallFilePrefix(configToml, 8192);
                    if (!string.IsNullOrEmpty(tomlText) &&
                        (tomlText.Contains("model_provider", StringComparison.OrdinalIgnoreCase) ||
                         tomlText.Contains("base_url", StringComparison.OrdinalIgnoreCase) ||
                         tomlText.Contains("keyring", StringComparison.OrdinalIgnoreCase) ||
                         tomlText.Contains("env_key", StringComparison.OrdinalIgnoreCase)))
                    {
                        return MagicAuthState.Unknown;
                    }
                    return MagicAuthState.Absent;
                }

                case MagicProvider.StepCode:
                {
                    if (!string.IsNullOrWhiteSpace(getEnv("STEP_API_KEY")))
                        return MagicAuthState.Present;
                    string stepDir = Path.Combine(userProfile, ".stepcode");
                    if (HasNonEmptyFile(Path.Combine(stepDir, "auth.json"), 4) ||
                        HasNonEmptyFile(Path.Combine(stepDir, "step-login.json"), 4) ||
                        HasNonEmptyFile(Path.Combine(stepDir, @"agent\auth.json"), 4))
                    {
                        return MagicAuthState.Present;
                    }
                    // Step Code may store OAuth/keyring/WSL credentials outside Windows %USERPROFILE%\.stepcode
                    return Directory.Exists(stepDir) ? MagicAuthState.Absent : MagicAuthState.Unknown;
                }

                case MagicProvider.Claude:
                {
                    if (!string.IsNullOrWhiteSpace(getEnv("ANTHROPIC_API_KEY")) ||
                        !string.IsNullOrWhiteSpace(getEnv("ANTHROPIC_AUTH_TOKEN")))
                        return MagicAuthState.Present;
                    string creds = Path.Combine(userProfile, @".claude\.credentials.json");
                    if (HasNonEmptyFile(creds, minBytes: 4))
                        return MagicAuthState.Present;
                    string settings = Path.Combine(userProfile, @".claude\settings.json");
                    string? settingsText = ReadSmallFilePrefix(settings, 8192);
                    if (!string.IsNullOrEmpty(settingsText) &&
                        (settingsText.Contains("apiKeyHelper", StringComparison.OrdinalIgnoreCase) ||
                         settingsText.Contains("ANTHROPIC_API_KEY", StringComparison.OrdinalIgnoreCase) ||
                         settingsText.Contains("ANTHROPIC_AUTH_TOKEN", StringComparison.OrdinalIgnoreCase)))
                    {
                        return MagicAuthState.Unknown;
                    }
                    string claudeJson = Path.Combine(userProfile, @".claude.json");
                    string? cjText = ReadSmallFilePrefix(claudeJson, 16_384);
                    if (!string.IsNullOrEmpty(cjText) &&
                        (cjText.Contains("\"oauthAccount\"", StringComparison.OrdinalIgnoreCase) ||
                         cjText.Contains("\"primaryApiKey\"", StringComparison.OrdinalIgnoreCase) ||
                         cjText.Contains("\"apiKeyHelper\"", StringComparison.OrdinalIgnoreCase)))
                    {
                        return MagicAuthState.Present;
                    }
                    return MagicAuthState.Absent;
                }

                case MagicProvider.Gemini:
                {
                    if (!string.IsNullOrWhiteSpace(getEnv("GEMINI_API_KEY")) ||
                        !string.IsNullOrWhiteSpace(getEnv("GOOGLE_API_KEY")))
                        return MagicAuthState.Present;
                    string oauth = Path.Combine(userProfile, @".gemini\oauth_creds.json");
                    return HasNonEmptyFile(oauth, minBytes: 4) ? MagicAuthState.Present : MagicAuthState.Absent;
                }

                case MagicProvider.Kimi:
                {
                    // #206 CRITICAL: NEVER treat %USERPROFILE%\.kimi-code\server.token as logged-in!
                    if (!string.IsNullOrWhiteSpace(getEnv("KIMI_API_KEY")) ||
                        !string.IsNullOrWhiteSpace(getEnv("MOONSHOT_API_KEY")))
                        return MagicAuthState.Present;

                    string kimiDir = Path.Combine(userProfile, ".kimi");
                    if (Directory.Exists(kimiDir))
                    {
                        if (HasNonEmptyFile(Path.Combine(kimiDir, "auth.json"), 4) ||
                            HasNonEmptyFile(Path.Combine(kimiDir, "token.json"), 4))
                            return MagicAuthState.Present;

                        string credDir = Path.Combine(kimiDir, "credentials");
                        if (Directory.Exists(credDir))
                        {
                            foreach (string f in Directory.EnumerateFiles(credDir, "*.json"))
                            {
                                if (HasNonEmptyFile(f, 4)) return MagicAuthState.Present;
                            }
                        }

                        string? cfgText = ReadSmallFilePrefix(Path.Combine(kimiDir, "config.toml"), 8192);
                        if (!string.IsNullOrEmpty(cfgText) && HasNonEmptyKimiTomlCredential(cfgText))
                            return MagicAuthState.Present;
                    }
                    return MagicAuthState.Absent;
                }

                default:
                    return MagicAuthState.Unknown;
            }
        }
        catch
        {
            return MagicAuthState.Unknown;
        }
    }

    private static bool HasNonEmptyFile(string path, int minBytes)
    {
        try
        {
            var fi = new FileInfo(path);
            return fi.Exists && fi.Length >= minBytes;
        }
        catch { return false; }
    }

    private static string? ReadSmallFilePrefix(string path, int maxChars)
    {
        try
        {
            if (!File.Exists(path)) return null;
            using var sr = new StreamReader(path);
            char[] buf = new char[maxChars];
            int n = sr.Read(buf, 0, maxChars);
            return n > 0 ? new string(buf, 0, n) : null;
        }
        catch { return null; }
    }

    private static bool HasNonEmptyKimiTomlCredential(string toml)
    {
        foreach (string rawLine in toml.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
        {
            string line = rawLine.Trim();
            if (line.Length == 0 || line[0] == '#') continue;
            int eq = line.IndexOf('=');
            if (eq <= 0) continue;
            string key = line[..eq].Trim();
            string val = line[(eq + 1)..].Trim().Trim('"', '\'');
            if (val.Length >= 8 &&
                (key.Equals("api_key", StringComparison.OrdinalIgnoreCase) ||
                 key.Equals("access_token", StringComparison.OrdinalIgnoreCase) ||
                 key.Equals("refresh_token", StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }
        }
        return false;
    }

    private string BuildDisabledSignature()
    {
        var list = _config.Current.MagicWidgets?.DisabledProviders;
        if (list is null || list.Count == 0) return string.Empty;
        return string.Join(",", list.Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s.Trim().ToLowerInvariant()).Distinct().OrderBy(s => s, StringComparer.Ordinal));
    }

    internal MagicCliExecutable? GetExecutable(MagicProvider provider)
    {
        lock (_executables)
        {
            return _executables.TryGetValue(provider, out var exec) ? exec : null;
        }
    }

    private async Task<(AgentCliInfo Info, MagicCliExecutable? Exec)> ProbeSingleProviderAsync(
        ProviderSpec spec,
        IReadOnlyList<string> pathDirs,
        string? nodeExe,
        HashSet<string> disabledSet,
        CancellationToken ct)
    {
        if (spec.Provider == MagicProvider.OpenCode)
        {
            return (new AgentCliInfo(
                spec.Provider,
                spec.DisplayName,
                MagicAvailability.ShimUnsupported,
                null,
                null,
                spec.InstallUri,
                "暂不支持只读模式"), null);
        }

        if (disabledSet.Contains(spec.CommandName))
        {
            return (new AgentCliInfo(
                spec.Provider,
                spec.DisplayName,
                MagicAvailability.DisabledByUser,
                null,
                null,
                spec.InstallUri,
                "已停用"), null);
        }

        var candidate = FindBestExecutable(spec, pathDirs, nodeExe);
        if (candidate is null && spec.Provider == MagicProvider.StepCode)
        {
            candidate = await TryFindWslStepCodeExecutableAsync(spec, ct).ConfigureAwait(false);
        }
        if (candidate is null)
        {
            return (new AgentCliInfo(
                spec.Provider,
                spec.DisplayName,
                MagicAvailability.Missing,
                null,
                null,
                spec.InstallUri,
                "未安装"), null);
        }

        if (!candidate.IsNativeExe && !candidate.IsSupportedShim && !candidate.IsWslWrapped)
        {
            return (new AgentCliInfo(
                spec.Provider,
                spec.DisplayName,
                MagicAvailability.ShimUnsupported,
                null,
                candidate.ExecutablePath,
                spec.InstallUri,
                "暂不支持该脚本包装"), null);
        }

        // Run fast --version probe inside isolated temp dir
        string probeDir = Path.Combine(MagicJobProcessRunner.GetTempBaseRoot(), "probe-" + Guid.NewGuid().ToString("N")[..10]);
        try
        {
            string fileName;
            var args = new List<string>(4);
            if (candidate.IsWslWrapped && !string.IsNullOrEmpty(candidate.WslLinuxPath))
            {
                fileName = candidate.ExecutablePath;
                args.Add("--");
                args.Add(candidate.WslLinuxPath);
            }
            else if (!string.IsNullOrEmpty(candidate.UnwrappedNodeExe) && !string.IsNullOrEmpty(candidate.UnwrappedNodeEntryScript))
            {
                fileName = candidate.UnwrappedNodeExe;
                args.Add(candidate.UnwrappedNodeEntryScript);
            }
            else
            {
                fileName = candidate.ExecutablePath;
            }
            args.Add("--version");

            var procSpec = new MagicProcessSpec(
                FileName: fileName,
                Arguments: args,
                WorkingDirectory: Path.Combine(probeDir, "work"),
                TempRootDirectory: probeDir,
                StdinUtf8: null,
                TimeoutMs: ProbeTimeoutMs,
                MaxStdoutBytes: 8192,
                MaxStderrBytes: 4096);

            var res = await _runner.RunAsync(procSpec, ct).ConfigureAwait(false);
            // Retry once on transient cold-start timeout (e.g. Windows Defender / Node cold launch at boot)
            if (res.TimedOut && !ct.IsCancellationRequested)
            {
                res = await _runner.RunAsync(procSpec, ct).ConfigureAwait(false);
            }
            if (res.Started && !res.TimedOut && !res.Cancelled && res.ExitCode == 0)
            {
                string version = ExtractVersionLine(res.Stdout, res.Stderr);
                var authState = candidate.IsWslWrapped
                    ? MagicAuthState.Present
                    : CheckLocalCredentials(spec.Provider, UserProfile(), Environment.GetEnvironmentVariable);
                if (authState == MagicAuthState.Absent)
                {
                    return (new AgentCliInfo(
                        spec.Provider,
                        spec.DisplayName,
                        MagicAvailability.NeedsAuth,
                        version,
                        candidate.ExecutablePath,
                        spec.InstallUri,
                        "未登录"), null);
                }

                string suffix = candidate.IsWslWrapped ? " (WSL) · 就绪" : " · 就绪";
                string status = string.IsNullOrEmpty(version) ? "就绪" : $"{version}{suffix}";
                return (new AgentCliInfo(
                    spec.Provider,
                    spec.DisplayName,
                    MagicAvailability.Ready,
                    version,
                    candidate.IsWslWrapped ? $"wsl:{candidate.WslLinuxPath}" : candidate.ExecutablePath,
                    spec.InstallUri,
                    status), candidate);
            }

            string failReason = res.TimedOut ? "探针超时" : "不可用";
            return (new AgentCliInfo(
                spec.Provider,
                spec.DisplayName,
                MagicAvailability.ProbeFailed,
                null,
                candidate.ExecutablePath,
                spec.InstallUri,
                failReason), null);
        }
        finally
        {
            TryDeleteDirectory(probeDir);
        }
    }

    private static MagicCliExecutable? FindBestExecutable(
        ProviderSpec spec,
        IReadOnlyList<string> pathDirs,
        string? nodeExe)
    {
        var exeCandidates = new List<string>();
        var cmdCandidates = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Consider(string path)
        {
            if (string.IsNullOrWhiteSpace(path) || path.StartsWith(@"\\", StringComparison.Ordinal)) return;
            if (!seen.Add(path)) return;
            if (!File.Exists(path)) return;

            if (path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                exeCandidates.Add(path);
            else if (path.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase))
                cmdCandidates.Add(path);
        }

        // 1. Fixed known install paths first
        foreach (string p in spec.FixedPaths()) Consider(p);

        // 2. Safe PATH directories (strictly native .exe before .cmd)
        string[] cmdAliases = spec.Provider == MagicProvider.StepCode
            ? new[] { "step", "stepcode" }
            : new[] { spec.CommandName };
        foreach (string dir in pathDirs)
        {
            foreach (string alias in cmdAliases)
                Consider(Path.Combine(dir, alias + ".exe"));
        }
        foreach (string dir in pathDirs)
        {
            foreach (string alias in cmdAliases)
                Consider(Path.Combine(dir, alias + ".cmd"));
        }

        // Native .exe ALWAYS wins over .cmd shim
        if (exeCandidates.Count > 0)
        {
            return new MagicCliExecutable(
                spec.Provider,
                spec.DisplayName,
                exeCandidates[0],
                null,
                null,
                spec.InstallUri,
                IsNativeExe: true,
                IsSupportedShim: true);
        }

        if (cmdCandidates.Count > 0)
        {
            string cmdPath = cmdCandidates[0];
            if (TryUnwrapNpmCmd(cmdPath, nodeExe, out string resolvedNode, out string entryScript))
            {
                return new MagicCliExecutable(
                    spec.Provider,
                    spec.DisplayName,
                    cmdPath,
                    resolvedNode,
                    entryScript,
                    spec.InstallUri,
                    IsNativeExe: false,
                    IsSupportedShim: true);
            }

            // Only codex passes prompt via stdin; other arbitrary .cmd wrappers without Node unwrap are rejected
            return new MagicCliExecutable(
                spec.Provider,
                spec.DisplayName,
                cmdPath,
                null,
                null,
                spec.InstallUri,
                IsNativeExe: false,
                IsSupportedShim: false);
        }

        return null;
    }

    private async Task<MagicCliExecutable?> TryFindWslStepCodeExecutableAsync(ProviderSpec spec, CancellationToken ct)
    {
        string wslExe = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "wsl.exe");
        if (!File.Exists(wslExe)) return null;

        string probeDir = Path.Combine(MagicJobProcessRunner.GetTempBaseRoot(), "wsl-step-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            var procSpec = new MagicProcessSpec(
                FileName: wslExe,
                Arguments: new[]
                {
                    "--",
                    "bash",
                    "-lc",
                    "for p in \"$(command -v step 2>/dev/null)\" \"$(command -v stepcode 2>/dev/null)\" \"$HOME/.stepcode/bin/step\" /root/.stepcode/bin/step; do if [ -n \"$p\" ] && [ -x \"$p\" ]; then echo \"$p\"; exit 0; fi; done; exit 1"
                },
                WorkingDirectory: Path.Combine(probeDir, "work"),
                TempRootDirectory: probeDir,
                StdinUtf8: null,
                TimeoutMs: 3500,
                MaxStdoutBytes: 2048,
                MaxStderrBytes: 1024);

            var res = await _runner.RunAsync(procSpec, ct).ConfigureAwait(false);
            if (!res.Started || res.TimedOut || res.Cancelled || res.ExitCode != 0)
                return null;

            string linuxPath = ExtractVersionLine(res.Stdout, string.Empty);
            if (string.IsNullOrWhiteSpace(linuxPath) || !linuxPath.StartsWith('/'))
                return null;

            return new MagicCliExecutable(
                spec.Provider,
                spec.DisplayName,
                wslExe,
                null,
                null,
                spec.InstallUri,
                IsNativeExe: false,
                IsSupportedShim: true,
                IsWslWrapped: true,
                WslLinuxPath: linuxPath);
        }
        catch
        {
            return null;
        }
        finally
        {
            TryDeleteDirectory(probeDir);
        }
    }

    internal static bool TryUnwrapNpmCmd(
        string cmdPath,
        string? fallbackNodeExe,
        out string nodeExe,
        out string entryScript)
    {
        nodeExe = string.Empty;
        entryScript = string.Empty;

        try
        {
            var fi = new FileInfo(cmdPath);
            if (!fi.Exists || fi.Length > 4096) return false;
            string content = File.ReadAllText(cmdPath);
            var match = NpmEntryRegex.Match(content);
            if (!match.Success) return false;

            string dir = fi.DirectoryName ?? string.Empty;
            string rel = match.Groups["rel"].Value.Replace('/', '\\');
            string fullEntry = Path.GetFullPath(Path.Combine(dir, rel));
            if (!fullEntry.StartsWith(Path.GetFullPath(dir), StringComparison.OrdinalIgnoreCase))
                return false;
            if (!File.Exists(fullEntry)) return false;

            string localNode = Path.Combine(dir, "node.exe");
            string? pickedNode = File.Exists(localNode) ? localNode : fallbackNodeExe;
            if (string.IsNullOrEmpty(pickedNode) || !File.Exists(pickedNode))
                return false;

            nodeExe = pickedNode;
            entryScript = fullEntry;
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static List<string> CollectSafePathDirectories()
    {
        var dirs = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddEnvPath(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return;
            foreach (string part in raw.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                string trimmed = part.Trim('"');
                if (trimmed.Length == 0 || trimmed.StartsWith(@"\\", StringComparison.Ordinal)) continue;
                if (seen.Add(trimmed) && Directory.Exists(trimmed))
                {
                    dirs.Add(trimmed);
                }
            }
        }

        AddEnvPath(Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.Process));
        AddEnvPath(Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.User));
        AddEnvPath(Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.Machine));
        return dirs;
    }

    private static string? ResolveNodeExecutable(IReadOnlyList<string> pathDirs)
    {
        foreach (string dir in pathDirs)
        {
            string candidate = Path.Combine(dir, "node.exe");
            if (File.Exists(candidate)) return candidate;
        }

        string[] fallbacks =
        {
            Path.Combine(LocalAppData(), @"Programs\nodejs\node.exe"),
            @"C:\Program Files\nodejs\node.exe",
            @"C:\Program Files (x86)\nodejs\node.exe"
        };
        return fallbacks.FirstOrDefault(File.Exists);
    }

    private static string ExtractVersionLine(string stdout, string stderr)
    {
        string combined = !string.IsNullOrWhiteSpace(stdout) ? stdout : stderr;
        foreach (string raw in combined.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
        {
            string line = raw.Trim();
            if (line.Length == 0) continue;
            return line.Length > 32 ? line[..32] : line;
        }
        return string.Empty;
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
        }
        catch { }
    }

    private static string LocalAppData() => Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
    private static string AppData() => Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
    private static string UserProfile() => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    private static void DispatchUi(Action action)
    {
        var d = System.Windows.Application.Current?.Dispatcher;
        if (d is null || d.CheckAccess()) action();
        else d.BeginInvoke(action);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _detectGate.Dispose();
    }
}

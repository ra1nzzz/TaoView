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
    private string _lastDisabledSignature = string.Empty;
    private bool _disposed;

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
        string currentDisabledSig = BuildDisabledSignature();
        if (!forceRefresh &&
            _lastDetectUtc != DateTimeOffset.MinValue &&
            DateTimeOffset.UtcNow - _lastDetectUtc < CacheTtl &&
            string.Equals(currentDisabledSig, _lastDisabledSignature, StringComparison.OrdinalIgnoreCase) &&
            _current.Length == Specs.Length &&
            _current.All(c => c.Availability != MagicAvailability.Probing))
        {
            return _current;
        }

        await _detectGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            currentDisabledSig = BuildDisabledSignature();
            if (!forceRefresh &&
                _lastDetectUtc != DateTimeOffset.MinValue &&
                DateTimeOffset.UtcNow - _lastDetectUtc < CacheTtl &&
                string.Equals(currentDisabledSig, _lastDisabledSignature, StringComparison.OrdinalIgnoreCase) &&
                _current.Length == Specs.Length &&
                _current.All(c => c.Availability != MagicAvailability.Probing))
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
            _lastDisabledSignature = currentDisabledSig;
            _lastDetectUtc = DateTimeOffset.UtcNow;
            DispatchUi(() => Changed?.Invoke(result));
            return result;
        }
        finally
        {
            _detectGate.Release();
        }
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

        if (!candidate.IsNativeExe && !candidate.IsSupportedShim)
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

        // Run fast 3s --version probe inside isolated temp dir
        string probeDir = Path.Combine(MagicJobProcessRunner.GetTempBaseRoot(), "probe-" + Guid.NewGuid().ToString("N")[..10]);
        try
        {
            string fileName;
            var args = new List<string>(2);
            if (!string.IsNullOrEmpty(candidate.UnwrappedNodeExe) && !string.IsNullOrEmpty(candidate.UnwrappedNodeEntryScript))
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
                TimeoutMs: 3000,
                MaxStdoutBytes: 8192,
                MaxStderrBytes: 4096);

            var res = await _runner.RunAsync(procSpec, ct).ConfigureAwait(false);
            if (res.Started && !res.TimedOut && !res.Cancelled && res.ExitCode == 0)
            {
                string version = ExtractVersionLine(res.Stdout, res.Stderr);
                string status = string.IsNullOrEmpty(version) ? "就绪" : $"{version} · 就绪";
                return (new AgentCliInfo(
                    spec.Provider,
                    spec.DisplayName,
                    MagicAvailability.Ready,
                    version,
                    candidate.ExecutablePath,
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
        foreach (string dir in pathDirs)
        {
            Consider(Path.Combine(dir, spec.CommandName + ".exe"));
        }
        foreach (string dir in pathDirs)
        {
            Consider(Path.Combine(dir, spec.CommandName + ".cmd"));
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

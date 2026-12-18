using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using TaoView.Models;

namespace TaoView.Services;

/// <summary>
/// Clean-room MIT local Coding Agent token usage aggregator (inspired by MIT `ryoppippi/ccusage` conventions).
/// Completely independent of Herdr, strictly zero-cost when the `CodingTokens` card is OFF.
/// Uses an incremental per-file cache (`%LOCALAPPDATA%\TaoView\token-usage-cache.json`) keyed by
/// `(FullPath, LastWriteUtcTicks, FileLength)` storing daily `yyyy-MM-dd` buckets so unchanged session logs
/// are never re-parsed.
/// Supports: Claude Code, Codex, Antigravity CLI, Gemini CLI, and OpenCode.
/// </summary>
public sealed partial class CodingTokenUsageService : ICodingTokenUsageService, IDisposable
{
    private const string KeyPoll = "codingtokens.poll";

    private sealed class CachedFileRecord
    {
        public string AgentName { get; set; } = string.Empty;
        public long LastWriteUtcTicks { get; set; }
        public long Length { get; set; }
        public Dictionary<string, long> DailyTokens { get; set; } = new(StringComparer.Ordinal);
    }

    private sealed class CacheFileRoot
    {
        public int Version { get; set; } = 2;
        public Dictionary<string, CachedFileRecord> Files { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, long> RemoteAgentMonthlyTotals { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    }

    private sealed record RemoteMachineTokenSnapshot(
        int RemoteMachineCount,
        Dictionary<string, (long Today, long Month)> LiveByAgent,
        Dictionary<string, long> LiveMonthlyHighWaterKeys);

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private readonly IConfigService _config;
    private readonly string _cachePath;
    private readonly RuntimeScheduler _scheduler;
    private readonly bool _ownsScheduler;
    private readonly RuntimeActivityState? _activityState;

    private CacheFileRoot? _cache;
    private CodingTokenUsageSnapshot _latest = new();
    private int _scanning;
    private bool _disposed;

    public CodingTokenUsageSnapshot Latest => _latest;
    public event Action<CodingTokenUsageSnapshot>? UsageUpdated;

    public CodingTokenUsageService(IConfigService config)
        : this(config, null, null)
    {
    }

    internal CodingTokenUsageService(IConfigService config, RuntimeScheduler? scheduler, RuntimeActivityState? activityState)
    {
        _config = config;
        _cachePath = Path.Combine(config.DataDirectory, "token-usage-cache.json");
        _ownsScheduler = scheduler is null;
        _scheduler = scheduler ?? new RuntimeScheduler();
        _activityState = activityState;

        _config.ConfigChanged += OnConfigChanged;
        if (_activityState is not null) _activityState.StateChanged += OnActivityStateChanged;
        UpdateTimerState(_config.Current);
    }

    public void RefreshNow() => Task.Run(ScanIncrementalCore);

    private void OnConfigChanged(TaoViewConfig cfg) => UpdateTimerState(cfg);
    private void OnActivityStateChanged(RuntimeActivitySnapshot _) => UpdateTimerState(_config.Current);

    private void UpdateTimerState(TaoViewConfig cfg)
    {
        if (_disposed) return;

        bool enabled = IsWidgetEnabled(cfg);
        var act = _activityState?.Current;
        bool paused = act is not null && (act.IsSystemSuspended || act.IsSessionLocked || (act.IsFullscreenForeground && act.PauseOnFullscreen));

        if (enabled && !paused)
        {
            _scheduler.SchedulePeriodic(
                KeyPoll,
                TimeSpan.FromMilliseconds(250),
                TimeSpan.FromSeconds(30),
                _ => PollIfEnabled(),
                RuntimeWorkClass.BackgroundTelemetry);
        }
        else
        {
            _scheduler.Cancel(KeyPoll);
        }
    }

    private static bool IsWidgetEnabled(TaoViewConfig cfg) =>
        cfg.Widgets.Enabled &&
        cfg.Widgets.Cards.Any(c => c.Enabled && c.Type == WidgetCardType.CodingTokens);

    private void PollIfEnabled()
    {
        if (_disposed || !IsWidgetEnabled(_config.Current)) return;
        ScanIncrementalCore();
    }

    private void ScanIncrementalCore()
    {
        if (_disposed) return;
        if (Interlocked.Exchange(ref _scanning, 1) == 1) return;
        try
        {
            _cache ??= LoadCache();

            if (_latest.TotalTokens == 0 && (_cache.Files.Count > 0 || _cache.RemoteAgentMonthlyTotals.Count > 0))
            {
                var pre = AggregateSnapshot(_cache, remoteLive: null, isScanning: true);
                _latest = pre;
                DispatchUi(() => UsageUpdated?.Invoke(pre));
            }

            var discovered = DiscoverAgentLogFiles();
            var livePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            bool cacheDirty = _cache.Version < 2;
            if (_cache.Version < 2)
            {
                var claudeKeys = _cache.Files
                    .Where(kv => string.Equals(kv.Value.AgentName, "Claude Code", StringComparison.OrdinalIgnoreCase))
                    .Select(kv => kv.Key)
                    .ToList();
                foreach (var k in claudeKeys) _cache.Files.Remove(k);
                _cache.Version = 2;
            }

            foreach (var (agentName, filePath, parserKind) in discovered)
            {
                livePaths.Add(filePath);
                long ticks;
                long length;
                try
                {
                    var fi = new FileInfo(filePath);
                    if (!fi.Exists || fi.Length == 0 || fi.Length > 256L * 1024 * 1024) continue;
                    ticks = fi.LastWriteTimeUtc.Ticks;
                    length = fi.Length;
                }
                catch
                {
                    continue;
                }

                if (_cache.Files.TryGetValue(filePath, out var existing) &&
                    existing.LastWriteUtcTicks == ticks &&
                    existing.Length == length &&
                    existing.AgentName == agentName)
                {
                    continue;
                }

                var daily = ParseFile(filePath, parserKind);
                _cache.Files[filePath] = new CachedFileRecord
                {
                    AgentName = agentName,
                    LastWriteUtcTicks = ticks,
                    Length = length,
                    DailyTokens = daily
                };
                cacheDirty = true;
            }

            var staleKeys = _cache.Files.Keys.Where(k => !livePaths.Contains(k)).ToList();
            if (staleKeys.Count > 0)
            {
                foreach (var k in staleKeys) _cache.Files.Remove(k);
                cacheDirty = true;
            }

            var remoteLive = ReadOptionalHerdrRemoteTokens();
            if (remoteLive is not null)
            {
                _cache.RemoteAgentMonthlyTotals ??= new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
                foreach (var (key, monthVal) in remoteLive.LiveMonthlyHighWaterKeys)
                {
                    if (monthVal <= 0) continue;
                    if (!_cache.RemoteAgentMonthlyTotals.TryGetValue(key, out long prev) || monthVal > prev)
                    {
                        _cache.RemoteAgentMonthlyTotals[key] = monthVal;
                        cacheDirty = true;
                    }
                }
            }

            if (cacheDirty) SaveCache(_cache);

            var snapshot = AggregateSnapshot(_cache, remoteLive, isScanning: false);
            _latest = snapshot;
            DispatchUi(() => UsageUpdated?.Invoke(snapshot));
        }
        catch { }
        finally
        {
            Interlocked.Exchange(ref _scanning, 0);
        }
    }

    private static List<(string AgentName, string FilePath, ParserKind Kind)> DiscoverAgentLogFiles()
    {
        var results = new List<(string, string, ParserKind)>(128);
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        var seenRoots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void AddClaudeRoot(string dir)
        {
            if (!string.IsNullOrWhiteSpace(dir) && seenRoots.Add(dir))
                EnumerateSafe(dir, "*.jsonl", "Claude Code", ParserKind.ClaudeJsonl, results);
        }

        AddClaudeRoot(Path.Combine(home, @".claude\projects"));
        AddClaudeRoot(Path.Combine(home, @".config\claude\projects"));
        string? claudeConfigDir = Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR");
        if (!string.IsNullOrWhiteSpace(claudeConfigDir))
        {
            AddClaudeRoot(Path.Combine(claudeConfigDir, "projects"));
        }
        foreach (string wslDistro in GetRunningWslDistrosSafe())
        {
            string wslRoot = $@"\\wsl.localhost\{wslDistro}";
            AddClaudeRoot(Path.Combine(wslRoot, @"root\.claude\projects"));
            string wslHome = Path.Combine(wslRoot, "home");
            if (Directory.Exists(wslHome))
            {
                try
                {
                    foreach (string userDir in Directory.EnumerateDirectories(wslHome))
                    {
                        AddClaudeRoot(Path.Combine(userDir, @".claude\projects"));
                        AddClaudeRoot(Path.Combine(userDir, @".config\claude\projects"));
                    }
                }
                catch { }
            }
        }

        EnumerateSafe(Path.Combine(home, @".codex\sessions"), "*.jsonl", "Codex", ParserKind.CodexJsonl, results);
        string? codexHome = Environment.GetEnvironmentVariable("CODEX_HOME");
        if (!string.IsNullOrWhiteSpace(codexHome))
        {
            string extraCodex = Path.Combine(codexHome, "sessions");
            if (!extraCodex.Equals(Path.Combine(home, @".codex\sessions"), StringComparison.OrdinalIgnoreCase))
                EnumerateSafe(extraCodex, "*.jsonl", "Codex", ParserKind.CodexJsonl, results);
        }

        string agyBrain = Path.Combine(home, @".gemini\antigravity-cli\brain");
        if (Directory.Exists(agyBrain))
        {
            try
            {
                foreach (string convDir in Directory.EnumerateDirectories(agyBrain))
                {
                    string transcript = Path.Combine(convDir, @".system_generated\logs\transcript.jsonl");
                    if (File.Exists(transcript)) results.Add(("Antigravity", transcript, ParserKind.AntigravityJsonl));
                }
            }
            catch { }
        }

        EnumerateSafe(Path.Combine(home, @".gemini\tmp"), "*.json", "Gemini CLI", ParserKind.GenericJson, results);
        EnumerateSafe(Path.Combine(home, @".local\share\opencode"), "*.json", "OpenCode", ParserKind.GenericJson, results);

        return results;
    }

    private static void EnumerateSafe(string root, string pattern, string agentName, ParserKind kind,
        List<(string, string, ParserKind)> target)
    {
        if (!Directory.Exists(root)) return;
        try
        {
            var opts = new EnumerationOptions
            {
                RecurseSubdirectories = true,
                IgnoreInaccessible = true,
                MaxRecursionDepth = 6
            };
            foreach (string file in Directory.EnumerateFiles(root, pattern, opts))
                target.Add((agentName, file, kind));
        }
        catch { }
    }

    private static CodingTokenUsageSnapshot AggregateSnapshot(
        CacheFileRoot cache,
        RemoteMachineTokenSnapshot? remoteLive,
        bool isScanning)
    {
        string todayKey = DateTime.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        string monthPrefix = DateTime.Now.ToString("yyyy-MM-", CultureInfo.InvariantCulture);

        long todayTotal = 0, monthTotal = 0, allTotal = 0;
        var byAgent = new Dictionary<string, (long Today, long Month, long Total)>(StringComparer.OrdinalIgnoreCase);

        foreach (var rec in cache.Files.Values)
        {
            long fToday = 0, fMonth = 0, fAll = 0;
            foreach (var (day, tok) in rec.DailyTokens)
            {
                if (tok <= 0) continue;
                fAll += tok;
                if (day.StartsWith(monthPrefix, StringComparison.Ordinal)) fMonth += tok;
                if (day.Equals(todayKey, StringComparison.Ordinal)) fToday += tok;
            }

            if (fAll <= 0) continue;
            todayTotal += fToday;
            monthTotal += fMonth;
            allTotal += fAll;

            byAgent.TryGetValue(rec.AgentName, out var acc);
            byAgent[rec.AgentName] = (acc.Today + fToday, acc.Month + fMonth, acc.Total + fAll);
        }

        var remoteMachinesSeen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var remoteTotalByAgent = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        if (cache.RemoteAgentMonthlyTotals is not null)
        {
            foreach (var (key, tok) in cache.RemoteAgentMonthlyTotals)
            {
                if (tok <= 0) continue;
                var parts = key.Split('|');
                if (parts.Length < 3) continue;
                remoteMachinesSeen.Add(parts[0]);
                remoteTotalByAgent.TryGetValue(parts[1], out long prev);
                remoteTotalByAgent[parts[1]] = prev + tok;
            }
        }

        if (remoteLive is not null)
        {
            foreach (var (agentName, (rToday, rMonth)) in remoteLive.LiveByAgent)
            {
                long rTotal = remoteTotalByAgent.TryGetValue(agentName, out long histTotal)
                    ? Math.Max(histTotal, rMonth)
                    : rMonth;
                remoteTotalByAgent.Remove(agentName);

                if (rToday <= 0 && rMonth <= 0 && rTotal <= 0) continue;
                todayTotal += rToday;
                monthTotal += rMonth;
                allTotal += rTotal;

                byAgent.TryGetValue(agentName, out var acc);
                byAgent[agentName] = (acc.Today + rToday, acc.Month + rMonth, acc.Total + rTotal);
            }
        }

        foreach (var (agentName, rHistTotal) in remoteTotalByAgent)
        {
            if (rHistTotal <= 0) continue;
            allTotal += rHistTotal;
            byAgent.TryGetValue(agentName, out var acc);
            byAgent[agentName] = (acc.Today, acc.Month, acc.Total + rHistTotal);
        }

        int remoteCount = Math.Max(remoteLive?.RemoteMachineCount ?? 0, remoteMachinesSeen.Count);
        var breakdowns = byAgent
            .Select(kv => new AgentTokenBreakdown
            {
                AgentName = kv.Key,
                TodayTokens = kv.Value.Today,
                MonthTokens = kv.Value.Month,
                TotalTokens = kv.Value.Total,
                TotalSharePercent = allTotal > 0 ? Math.Round(kv.Value.Total * 100.0 / allTotal, 2) : 0
            })
            .OrderByDescending(b => b.TotalTokens)
            .ToList();

        return new CodingTokenUsageSnapshot
        {
            TodayTokens = todayTotal,
            MonthTokens = monthTotal,
            TotalTokens = allTotal,
            ScannedFilesCount = cache.Files.Count,
            IsScanning = isScanning,
            IncludesRemoteMachines = remoteCount > 0,
            RemoteMachineCount = remoteCount,
            ByAgent = breakdowns,
            UpdatedAt = DateTime.Now
        };
    }

    private static RemoteMachineTokenSnapshot? ReadOptionalHerdrRemoteTokens()
    {
        try
        {
            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            string sharedPath = Path.Combine(home, @".config\herdr-app\shared.json");
            if (!File.Exists(sharedPath)) return null;

            string json;
            using (var fs = new FileStream(sharedPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var sr = new StreamReader(fs, Encoding.UTF8))
                json = sr.ReadToEnd();
            if (string.IsNullOrWhiteSpace(json)) return null;

            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("cc.termbar.tokens", out var tokensEl) || tokensEl.ValueKind != JsonValueKind.Object)
                return null;
            if (!tokensEl.TryGetProperty("machines", out var machinesEl) || machinesEl.ValueKind != JsonValueKind.Object)
                return null;

            string currentMonth = DateTime.Now.ToString("yyyy-MM", CultureInfo.InvariantCulture);
            var liveByAgent = new Dictionary<string, (long Today, long Month)>(StringComparer.OrdinalIgnoreCase);
            var highWaterKeys = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            int remoteCount = 0;

            foreach (var machineProp in machinesEl.EnumerateObject())
            {
                string machineKey = machineProp.Name;
                if (string.Equals(machineKey, "__local__", StringComparison.OrdinalIgnoreCase)) continue;
                if (machineProp.Value.ValueKind != JsonValueKind.Object) continue;
                if (!machineProp.Value.TryGetProperty("byAgent", out var byAgentEl) || byAgentEl.ValueKind != JsonValueKind.Object)
                    continue;

                bool machineHasAny = false;
                foreach (var agentProp in byAgentEl.EnumerateObject())
                {
                    if (agentProp.Value.ValueKind != JsonValueKind.Object) continue;
                    long today = GetLongFlexible(agentProp.Value, "today");
                    long month = GetLongFlexible(agentProp.Value, "month");
                    if (today <= 0 && month <= 0) continue;

                    machineHasAny = true;
                    string displayName = NormalizeAgentName(agentProp.Name);
                    liveByAgent.TryGetValue(displayName, out var acc);
                    liveByAgent[displayName] = (acc.Today + today, acc.Month + month);

                    long effectiveMonth = Math.Max(month, today);
                    if (effectiveMonth > 0) highWaterKeys[$"{machineKey}|{displayName}|{currentMonth}"] = effectiveMonth;
                }

                if (machineHasAny) remoteCount++;
            }

            if (remoteCount == 0 && liveByAgent.Count == 0) return null;
            return new RemoteMachineTokenSnapshot(remoteCount, liveByAgent, highWaterKeys);
        }
        catch { return null; }
    }

    private static List<string> GetRunningWslDistrosSafe()
    {
        var list = new List<string>();
        try
        {
            string wslExe = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "wsl.exe");
            if (!File.Exists(wslExe)) return list;

            using var proc = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = wslExe,
                    Arguments = "-l --running -q",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    StandardOutputEncoding = Encoding.Unicode
                }
            };
            if (!proc.Start()) return list;
            var stdoutTask = proc.StandardOutput.ReadToEndAsync();
            var stderrTask = proc.StandardError.ReadToEndAsync();
            if (!proc.WaitForExit(1200))
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                return list;
            }
            string output = stdoutTask.Wait(300) ? stdoutTask.Result : string.Empty;
            _ = stderrTask.Wait(200);

            foreach (string raw in output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string distro = raw.Replace("\0", string.Empty).Trim();
                if (!string.IsNullOrWhiteSpace(distro) && !distro.Contains(' ')) list.Add(distro);
            }
        }
        catch { }
        return list;
    }

    private CacheFileRoot LoadCache()
    {
        try
        {
            if (File.Exists(_cachePath))
            {
                string json = File.ReadAllText(_cachePath, Encoding.UTF8);
                var loaded = JsonSerializer.Deserialize<CacheFileRoot>(json);
                if (loaded?.Files is not null) return loaded;
            }
        }
        catch { }
        return new CacheFileRoot();
    }

    private void SaveCache(CacheFileRoot cache)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_cachePath)!);
            string tmp = _cachePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(cache), Utf8NoBom);
            File.Move(tmp, _cachePath, overwrite: true);
        }
        catch { }
    }

    private static void DispatchUi(Action action)
    {
        var d = System.Windows.Application.Current?.Dispatcher;
        if (d is null) return;
        if (d.CheckAccess()) action();
        else d.BeginInvoke(action);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _config.ConfigChanged -= OnConfigChanged;
        if (_activityState is not null) _activityState.StateChanged -= OnActivityStateChanged;
        _scheduler.Cancel(KeyPoll);
        if (_ownsScheduler) _scheduler.Dispose();
    }
}

using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using TaoView.Models;

namespace TaoView.Services;

/// <summary>
/// Read-only local Herdr telemetry service (strictly zero-cost when both HerdrQuota &amp; HerdrAgents cards are OFF).
/// - Installation check across all 4 native Rust/GPUI Herdr locations (no Uninstall registry key needed).
/// - Quota: reads %USERPROFILE%\.config\herdr-app\shared.json ("cc.usage") using FileShare.ReadWrite.
/// - Multi-Agent Collaboration &amp; TOK/S: reads %LOCALAPPDATA%\herdr-core\default\terminals.json +
///   optional quiet `herdr-core.exe ls --json` for remote peers + shared.json ("cc.termbar.tokens", "cc.termbar.links")
///   + fallback %LOCALAPPDATA%\Temp\herdr-termbar-tokcache-v2.json.
/// - Uses internal sanitized Assets/templates/herdr-workspace.template.json for default provider ordering &amp; mapping.
/// </summary>
public sealed class HerdrService : IHerdrService, IDisposable
{
    private static readonly Dictionary<string, string> ProviderNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["claude"] = "Claude",
        ["codex"] = "Codex",
        ["agy"] = "Antigravity",
        ["cursor"] = "Cursor",
        ["step"] = "Step Plan",
        ["devin"] = "Devin"
    };

    private const string KeyPoll = "herdr.poll";
    private const string KeyFileDebounce = "herdr.file-change";

    private readonly IConfigService _config;
    private readonly RuntimeScheduler _scheduler;
    private readonly bool _ownsScheduler;
    private readonly RuntimeActivityState? _activityState;
    private readonly List<string> _templateProviderOrder;
    private readonly object _watcherLock = new();

    private FileSystemWatcher? _sharedWatcher;
    private FileSystemWatcher? _terminalsWatcher;
    private HerdrQuotaSnapshot _latestQuota = new();
    private HerdrAgentsSnapshot _latestAgents = new();
    private string _lastQuotaSig = string.Empty;
    private string _lastAgentsSig = string.Empty;
    private DateTime _lastCliLsPollUtc = DateTime.MinValue;
    private List<HerdrAgentEntry>? _cachedCliAgents;
    private int _polling;
    private bool _disposed;

    public string OfficialUrl => "https://herdr.dev";
    public HerdrQuotaSnapshot LatestQuota => _latestQuota;
    public HerdrAgentsSnapshot LatestAgents => _latestAgents;

    public event Action<HerdrQuotaSnapshot>? QuotaUpdated;
    public event Action<HerdrAgentsSnapshot>? AgentsUpdated;

    public HerdrService(IConfigService config)
        : this(config, null, null)
    {
    }

    internal HerdrService(IConfigService config, RuntimeScheduler? scheduler, RuntimeActivityState? activityState)
    {
        _config = config;
        _ownsScheduler = scheduler is null;
        _scheduler = scheduler ?? new RuntimeScheduler();
        _activityState = activityState;
        _templateProviderOrder = LoadProviderOrderFromTemplate();
        _config.ConfigChanged += OnConfigChanged;
        if (_activityState is not null) _activityState.StateChanged += OnActivityStateChanged;
        UpdateTimerState(_config.Current);
    }

    public bool IsHerdrInstalled()
    {
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        return File.Exists(Path.Combine(localAppData, @"Programs\herdr-app\herdr-app.exe")) ||
               File.Exists(Path.Combine(localAppData, @"Programs\herdr-core\herdr-core.exe")) ||
               File.Exists(Path.Combine(userProfile, @".herdr\packages\standalone\current\herdr.exe")) ||
               Directory.Exists(Path.Combine(userProfile, @".config\herdr-app"));
    }

    public bool IsHerdrRunning()
    {
        string[] names = { "herdr-app", "herdr-core", "herdr" };
        foreach (string name in names)
        {
            var procs = Process.GetProcessesByName(name);
            bool any = procs.Length > 0;
            foreach (var p in procs) p.Dispose();
            if (any) return true;
        }
        return false;
    }

    public void OpenHerdrWebsite()
    {
        try { Process.Start(new ProcessStartInfo(OfficialUrl) { UseShellExecute = true }); }
        catch { }
    }

    public void LaunchOrFocusHerdr()
    {
        string appExe = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Programs\herdr-app\herdr-app.exe");
        if (File.Exists(appExe))
        {
            try { Process.Start(new ProcessStartInfo(appExe) { UseShellExecute = true }); return; }
            catch { }
        }
        OpenHerdrWebsite();
    }

    public void RefreshNow() => Task.Run(PollCore);

    private void OnConfigChanged(TaoViewConfig cfg) => UpdateTimerState(cfg);
    private void OnActivityStateChanged(RuntimeActivitySnapshot _) => UpdateTimerState(_config.Current);

    private void UpdateTimerState(TaoViewConfig cfg)
    {
        if (_disposed) return;

        bool anyEnabled = IsAnyHerdrWidgetEnabled(cfg);
        var act = _activityState?.Current;
        bool paused = act is not null && (act.IsSystemSuspended || act.IsSessionLocked || (act.IsFullscreenForeground && act.PauseOnFullscreen));

        if (anyEnabled && !paused)
        {
            int periodMs = EnsureWatchersAttached() ? 10_000 : 3_500;
            _scheduler.SchedulePeriodic(KeyPoll, TimeSpan.FromMilliseconds(150), TimeSpan.FromMilliseconds(periodMs), _ => PollIfEnabled(), RuntimeWorkClass.BackgroundTelemetry);
        }
        else
        {
            _scheduler.Cancel(KeyPoll);
            _scheduler.Cancel(KeyFileDebounce);
            if (!anyEnabled) DisposeWatchers();
        }
    }

    private bool EnsureWatchersAttached()
    {
        lock (_watcherLock)
        {
            if (_disposed) return false;
            string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            _sharedWatcher ??= TryCreateWatcher(Path.Combine(userProfile, @".config\herdr-app"), "shared.json");
            _terminalsWatcher ??= TryCreateWatcher(Path.Combine(localAppData, @"herdr-core\default"), "terminals.json");
            return _sharedWatcher is not null || _terminalsWatcher is not null;
        }
    }

    private FileSystemWatcher? TryCreateWatcher(string directory, string filter)
    {
        try
        {
            if (!Directory.Exists(directory)) return null;
            var w = new FileSystemWatcher(directory, filter)
            {
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName,
                EnableRaisingEvents = true
            };
            w.Changed += OnWatchedFileChanged;
            w.Created += OnWatchedFileChanged;
            w.Renamed += OnWatchedFileChanged;
            return w;
        }
        catch { return null; }
    }

    private void OnWatchedFileChanged(object sender, FileSystemEventArgs e)
    {
        if (_disposed) return;
        _scheduler.ScheduleDebounce(KeyFileDebounce, TimeSpan.FromMilliseconds(150), _ => PollIfEnabled(), RuntimeWorkClass.BackgroundTelemetry, maxWait: TimeSpan.FromMilliseconds(450));
    }

    private void DisposeWatchers()
    {
        lock (_watcherLock)
        {
            if (_sharedWatcher is not null) { try { _sharedWatcher.Dispose(); } catch { } _sharedWatcher = null; }
            if (_terminalsWatcher is not null) { try { _terminalsWatcher.Dispose(); } catch { } _terminalsWatcher = null; }
        }
    }

    private static bool IsAnyHerdrWidgetEnabled(TaoViewConfig cfg)
    {
        if (!cfg.Widgets.Enabled) return false;
        return cfg.Widgets.Cards.Any(c =>
            c.Enabled && (c.Type == WidgetCardType.HerdrQuota || c.Type == WidgetCardType.HerdrAgents));
    }

    private void PollIfEnabled()
    {
        if (!IsAnyHerdrWidgetEnabled(_config.Current)) return;
        PollCore();
    }

    private void PollCore()
    {
        if (Interlocked.Exchange(ref _polling, 1) == 1) return;
        try
        {
            bool installed = IsHerdrInstalled();
            bool running = installed && IsHerdrRunning();

            string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string sharedPath = Path.Combine(userProfile, @".config\herdr-app\shared.json");
            string terminalsPath = Path.Combine(localAppData, @"herdr-core\default\terminals.json");
            string tokCachePath = Path.Combine(localAppData, @"Temp\herdr-termbar-tokcache-v2.json");

            string? sharedJson = ReadFileShared(sharedPath);

            // 1. Parse Herdr Quota ("cc.usage")
            var quotaSnap = ParseQuota(installed, sharedJson);
            string quotaSig = BuildQuotaSignature(quotaSnap);
            _latestQuota = quotaSnap;
            if (quotaSig != _lastQuotaSig)
            {
                _lastQuotaSig = quotaSig;
                DispatchUi(() => QuotaUpdated?.Invoke(quotaSnap));
            }

            // 2. Parse Herdr Agents + Live TOK/S
            var agentsSnap = ParseAgents(installed, running, terminalsPath, sharedJson, tokCachePath);
            string agentsSig = BuildAgentsSignature(agentsSnap);
            _latestAgents = agentsSnap;
            if (agentsSig != _lastAgentsSig)
            {
                _lastAgentsSig = agentsSig;
                DispatchUi(() => AgentsUpdated?.Invoke(agentsSnap));
            }
        }
        catch { }
        finally
        {
            Interlocked.Exchange(ref _polling, 0);
        }
    }

    private HerdrQuotaSnapshot ParseQuota(bool installed, string? sharedJson)
    {
        var providers = new List<HerdrProviderQuota>();
        if (!installed || string.IsNullOrWhiteSpace(sharedJson))
        {
            return new HerdrQuotaSnapshot { IsInstalled = installed, HasData = false, Providers = providers, Timestamp = DateTime.Now };
        }

        try
        {
            using var doc = JsonDocument.Parse(sharedJson);
            if (!doc.RootElement.TryGetProperty("cc.usage", out var usageObj) || usageObj.ValueKind != JsonValueKind.Object)
            {
                return new HerdrQuotaSnapshot { IsInstalled = installed, HasData = false, Providers = providers, Timestamp = DateTime.Now };
            }

            // Order providers using sanitized template first, then any extra keys present
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var orderedIds = new List<string>();
            foreach (string id in _templateProviderOrder)
            {
                if (usageObj.TryGetProperty(id, out _))
                {
                    orderedIds.Add(id);
                    seen.Add(id);
                }
            }
            foreach (var prop in usageObj.EnumerateObject())
            {
                if (seen.Add(prop.Name)) orderedIds.Add(prop.Name);
            }

            foreach (string pid in orderedIds)
            {
                if (!usageObj.TryGetProperty(pid, out var pEl) || pEl.ValueKind != JsonValueKind.Object) continue;

                var windows = new List<HerdrQuotaWindow>();
                if (pEl.TryGetProperty("windows", out var winArr) && winArr.ValueKind == JsonValueKind.Array)
                {
                    foreach (var wEl in winArr.EnumerateArray())
                    {
                        if (wEl.ValueKind != JsonValueKind.Object) continue;
                        string label = GetString(wEl, "label");
                        double used = GetDouble(wEl, "used");
                        DateTimeOffset? resetsAt = GetUnixMs(wEl, "resetsAt");
                        DateTimeOffset? expiresAt = GetUnixMs(wEl, "expiresAt");
                        windows.Add(new HerdrQuotaWindow
                        {
                            Label = string.IsNullOrEmpty(label) ? "Quota" : label,
                            UsedPercent = Math.Clamp(used, 0, 100),
                            ResetsAt = resetsAt,
                            ExpiresAt = expiresAt,
                            ResetCountdownText = FormatCountdown(resetsAt ?? expiresAt)
                        });
                    }
                }

                string? err = pEl.TryGetProperty("error", out var errEl) && errEl.ValueKind == JsonValueKind.String
                    ? errEl.GetString()
                    : null;
                DateTimeOffset? updatedAt = GetUnixMs(pEl, "at");
                string displayName = ProviderNames.TryGetValue(pid, out var dn) ? dn : pid;

                providers.Add(new HerdrProviderQuota
                {
                    ProviderId = pid,
                    DisplayName = displayName,
                    Windows = windows,
                    Error = err,
                    UpdatedAt = updatedAt
                });
            }
        }
        catch { }

        return new HerdrQuotaSnapshot
        {
            IsInstalled = installed,
            HasData = providers.Count > 0,
            Providers = providers,
            Timestamp = DateTime.Now
        };
    }

    private HerdrAgentsSnapshot ParseAgents(bool installed, bool running, string terminalsPath, string? sharedJson, string tokCachePath)
    {
        if (!installed)
        {
            return new HerdrAgentsSnapshot { IsInstalled = false, IsRunning = false, Timestamp = DateTime.Now };
        }

        // 1. Agents list: try fast local terminals.json + periodic quiet `herdr-core.exe ls --json` (every 8s) for cross-machine peers
        List<HerdrAgentEntry>? agents = null;
        if (running && (DateTime.UtcNow - _lastCliLsPollUtc).TotalSeconds >= 8)
        {
            _lastCliLsPollUtc = DateTime.UtcNow;
            var cliAgents = TryQueryHerdrCoreLs();
            if (cliAgents is not null) _cachedCliAgents = cliAgents;
        }

        var localAgents = ParseTerminalsJson(terminalsPath);
        if (_cachedCliAgents is { Count: > 0 } && running)
        {
            // Merge local live state freshly over CLI peer list
            var merged = new Dictionary<string, HerdrAgentEntry>(StringComparer.OrdinalIgnoreCase);
            foreach (var a in _cachedCliAgents) merged[a.Id] = a;
            foreach (var a in localAgents) merged[a.Id] = a;
            agents = merged.Values.ToList();
        }
        else
        {
            agents = localAgents;
        }

        // Sort: working -> blocked -> idle -> done, then most recent status_ms
        agents.Sort((a, b) =>
        {
            int ra = StateRank(a.State);
            int rb = StateRank(b.State);
            return ra != rb ? ra.CompareTo(rb) : b.StatusMs.CompareTo(a.StatusMs);
        });

        int working = agents.Count(a => a.State.Equals("working", StringComparison.OrdinalIgnoreCase));
        int blocked = agents.Count(AgentStageService.IsNeedsHelpSession);
        int idle = Math.Max(0, agents.Count - working - blocked);

        // 2. Live TOK/S & Collaboration Links from shared.json ("cc.termbar.tokens", "cc.termbar.links") + fallback tokcache
        var (rate, isLive, rateAgent, liveRatesByAgent, linkCount) = ParseTermbarMetrics(sharedJson, tokCachePath);

        return new HerdrAgentsSnapshot
        {
            IsInstalled = installed,
            IsRunning = running || agents.Count > 0,
            WorkingCount = working,
            BlockedCount = blocked,
            IdleCount = idle,
            TotalLiveCount = agents.Count,
            LiveTokensPerSec = Math.Round(rate, 1),
            IsRateLive = isLive,
            ActiveRateAgent = rateAgent,
            LiveRatesByAgent = liveRatesByAgent,
            CollabLinkCount = linkCount,
            Agents = agents,
            Timestamp = DateTime.Now
        };
    }

    private static List<HerdrAgentEntry> ParseTerminalsJson(string path)
    {
        var list = new List<HerdrAgentEntry>();
        string? json = ReadFileShared(path);
        if (string.IsNullOrWhiteSpace(json)) return list;

        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("terminals", out var terms) && terms.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in terms.EnumerateObject())
                {
                    var entry = ParseTerminalElement(prop.Name, prop.Value);
                    if (entry is not null) list.Add(entry);
                }
            }
        }
        catch { }
        return list;
    }

    private static List<HerdrAgentEntry>? TryQueryHerdrCoreLs()
    {
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string coreExe = Path.Combine(localAppData, @"Programs\herdr-core\herdr-core.exe");
        if (!File.Exists(coreExe)) return null;

        try
        {
            var psi = new ProcessStartInfo(coreExe, "ls --json")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8
            };
            using var proc = Process.Start(psi);
            if (proc is null) return null;

            // Drain stdout & stderr concurrently BEFORE WaitForExit so pipe buffers can never deadlock
            var stdoutTask = proc.StandardOutput.ReadToEndAsync();
            var stderrTask = proc.StandardError.ReadToEndAsync();
            if (!proc.WaitForExit(1800))
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                return null;
            }
            string output = stdoutTask.Wait(400) ? stdoutTask.Result : string.Empty;
            _ = stderrTask.Wait(200);
            if (proc.ExitCode != 0 || string.IsNullOrWhiteSpace(output))
                return null;

            var list = new List<HerdrAgentEntry>();
            using var doc = JsonDocument.Parse(output);
            if (doc.RootElement.ValueKind == JsonValueKind.Array)
            {
                int idx = 0;
                foreach (var item in doc.RootElement.EnumerateArray())
                {
                    var entry = ParseTerminalElement($"cli-{idx++}", item);
                    if (entry is not null) list.Add(entry);
                }
            }
            else if (doc.RootElement.TryGetProperty("terminals", out var terms))
            {
                if (terms.ValueKind == JsonValueKind.Array)
                {
                    int idx = 0;
                    foreach (var item in terms.EnumerateArray())
                    {
                        var entry = ParseTerminalElement($"cli-{idx++}", item);
                        if (entry is not null) list.Add(entry);
                    }
                }
                else if (terms.ValueKind == JsonValueKind.Object)
                {
                    foreach (var prop in terms.EnumerateObject())
                    {
                        var entry = ParseTerminalElement(prop.Name, prop.Value);
                        if (entry is not null) list.Add(entry);
                    }
                }
            }
            return list;
        }
        catch
        {
            return null;
        }
    }

    private static HerdrAgentEntry? ParseTerminalElement(string fallbackId, JsonElement el)
    {
        if (el.ValueKind != JsonValueKind.Object) return null;

        string lifeState = GetString(el, "state");
        if (!string.IsNullOrEmpty(lifeState) && !lifeState.Equals("live", StringComparison.OrdinalIgnoreCase))
            return null;

        string id = GetString(el, "id");
        if (string.IsNullOrEmpty(id)) id = GetString(el, "address");
        if (string.IsNullOrEmpty(id)) id = fallbackId;

        string address = GetString(el, "address");
        string title = GetString(el, "title");
        string cwd = GetString(el, "cwd");
        string spaceName = string.Empty;
        string machine = "local";

        if (el.TryGetProperty("labels", out var labels) && labels.ValueKind == JsonValueKind.Object)
        {
            spaceName = GetString(labels, "herdr.space");
            string where = GetString(labels, "where");
            if (!string.IsNullOrEmpty(where)) machine = where;
        }

        if (string.IsNullOrEmpty(spaceName) && !string.IsNullOrEmpty(cwd))
        {
            spaceName = Path.GetFileName(cwd.TrimEnd('\\', '/'));
        }

        string statusState = "idle";
        string app = string.Empty;
        string msg = string.Empty;
        if (el.TryGetProperty("status", out var st) && st.ValueKind == JsonValueKind.Object)
        {
            string s = GetString(st, "state");
            if (!string.IsNullOrEmpty(s)) statusState = s.ToLowerInvariant();
            app = GetString(st, "app");
            msg = GetString(st, "msg");
        }

        long statusMs = GetLong(el, "status_ms");
        int turn = (int)GetLong(el, "turn");

        // Keep display title clean and concise
        if (string.IsNullOrWhiteSpace(title))
        {
            title = !string.IsNullOrWhiteSpace(app) ? app : (!string.IsNullOrWhiteSpace(spaceName) ? spaceName : address);
        }

        return new HerdrAgentEntry
        {
            Id = $"{machine}:{id}",
            Address = address,
            App = string.IsNullOrWhiteSpace(app) ? "shell" : app,
            Title = title,
            SpaceName = spaceName,
            Machine = machine,
            State = statusState,
            StatusMessage = msg,
            StatusMs = statusMs,
            Turn = turn
        };
    }

    private static (double Rate, bool IsLive, string Agent, IReadOnlyDictionary<string, double> LiveRatesByAgent, int LinkCount) ParseTermbarMetrics(string? sharedJson, string tokCachePath)
    {
        double bestLiveRate = 0;
        string bestLiveAgent = string.Empty;
        var liveRatesByAgent = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        double bestRecentRate = 0;
        long bestRecentAt = 0;
        string bestRecentAgent = string.Empty;
        int linkCount = 0;
        long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        void ConsiderSession(JsonElement s)
        {
            if (s.ValueKind != JsonValueKind.Object) return;
            double r = GetDouble(s, "rate");
            long lastAt = GetLong(s, "lastAt");
            string ag = GetString(s, "agent");
            if (r <= 0) return;

            if (nowMs - lastAt <= 20_000)
            {
                bestLiveRate += r;
                if (string.IsNullOrEmpty(bestLiveAgent)) bestLiveAgent = ag;
                if (!string.IsNullOrWhiteSpace(ag))
                    liveRatesByAgent[ag] = liveRatesByAgent.GetValueOrDefault(ag) + r;
            }
            else if (lastAt >= bestRecentAt)
            {
                bestRecentAt = lastAt;
                bestRecentRate = r;
                bestRecentAgent = ag;
            }
        }

        if (!string.IsNullOrWhiteSpace(sharedJson))
        {
            try
            {
                using var doc = JsonDocument.Parse(sharedJson);
                if (doc.RootElement.TryGetProperty("cc.termbar.links", out var linksRoot) &&
                    linksRoot.ValueKind == JsonValueKind.Object &&
                    linksRoot.TryGetProperty("links", out var linksArr) &&
                    linksArr.ValueKind == JsonValueKind.Array)
                {
                    linkCount = linksArr.GetArrayLength();
                }

                if (doc.RootElement.TryGetProperty("cc.termbar.tokens", out var tokRoot) &&
                    tokRoot.ValueKind == JsonValueKind.Object &&
                    tokRoot.TryGetProperty("machines", out var machines) &&
                    machines.ValueKind == JsonValueKind.Object)
                {
                    foreach (var mProp in machines.EnumerateObject())
                    {
                        if (mProp.Value.ValueKind == JsonValueKind.Object &&
                            mProp.Value.TryGetProperty("sessions", out var sessArr) &&
                            sessArr.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var s in sessArr.EnumerateArray()) ConsiderSession(s);
                        }
                    }
                }
            }
            catch { }
        }

        // Fallback to Temp/herdr-termbar-tokcache-v2.json if shared.json didn't have live rate
        if (bestLiveRate <= 0 && bestRecentRate <= 0)
        {
            string? cacheJson = ReadFileShared(tokCachePath);
            if (!string.IsNullOrWhiteSpace(cacheJson))
            {
                try
                {
                    using var doc = JsonDocument.Parse(cacheJson);
                    if (doc.RootElement.TryGetProperty("files", out var filesObj) && filesObj.ValueKind == JsonValueKind.Object)
                    {
                        foreach (var fProp in filesObj.EnumerateObject()) ConsiderSession(fProp.Value);
                    }
                }
                catch { }
            }
        }

        if (bestLiveRate > 0)
            return (bestLiveRate, true, bestLiveAgent, liveRatesByAgent, linkCount);
        return (bestRecentRate, false, bestRecentAgent, liveRatesByAgent, linkCount);
    }

    private static List<string> LoadProviderOrderFromTemplate()
    {
        var fallback = new List<string> { "claude", "codex", "agy", "cursor", "step", "devin" };
        try
        {
            string tplPath = Path.Combine(AppContext.BaseDirectory, "Assets", "templates", "herdr-workspace.template.json");
            if (!File.Exists(tplPath)) return fallback;
            string json = File.ReadAllText(tplPath, Encoding.UTF8);
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("commandCenter", out var cc) &&
                cc.TryGetProperty("usage", out var u) && u.ValueKind == JsonValueKind.Object)
            {
                var list = new List<string>();
                foreach (var p in u.EnumerateObject())
                {
                    if (p.Value.ValueKind == JsonValueKind.True) list.Add(p.Name);
                }
                if (list.Count > 0) return list;
            }
        }
        catch { }
        return fallback;
    }

    private static string? ReadFileShared(string path)
    {
        if (!File.Exists(path)) return null;
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var sr = new StreamReader(fs, Encoding.UTF8);
            return sr.ReadToEnd();
        }
        catch { return null; }
    }

    private static string FormatCountdown(DateTimeOffset? target)
    {
        if (target is null) return string.Empty;
        var span = target.Value - DateTimeOffset.Now;
        if (span.TotalMinutes <= 0) return "即将重置";
        if (span.TotalDays >= 1) return $"{(int)span.TotalDays}d {span.Hours}h";
        if (span.TotalHours >= 1) return $"{(int)span.TotalHours}h {span.Minutes}m";
        return $"{Math.Max(1, (int)span.TotalMinutes)}m";
    }

    private static int StateRank(string state) =>
        AgentStageService.IsNeedsHelpState(state) ? 0 : state.ToLowerInvariant() switch
        {
            "working" => 1, "idle" => 2, "done" => 3, _ => 4
        };

    private static string BuildQuotaSignature(HerdrQuotaSnapshot s)
    {
        var sb = new StringBuilder(128);
        sb.Append(s.IsInstalled).Append('|').Append(s.HasData);
        foreach (var p in s.Providers)
        {
            sb.Append('|').Append(p.ProviderId).Append(':').Append(p.Error ?? "");
            foreach (var w in p.Windows)
                sb.Append(',').Append(w.Label).Append('=').Append(Math.Round(w.UsedPercent, 1)).Append('@').Append(w.ResetCountdownText);
        }
        return sb.ToString();
    }

    private static string BuildAgentsSignature(HerdrAgentsSnapshot s)
    {
        var sb = new StringBuilder(160);
        sb.Append(s.IsInstalled).Append('|').Append(s.IsRunning)
          .Append('|').Append(s.WorkingCount).Append('/').Append(s.BlockedCount).Append('/').Append(s.TotalLiveCount)
          .Append('|').Append(s.LiveTokensPerSec).Append(':').Append(s.IsRateLive)
          .Append('|').Append(s.CollabLinkCount);
        foreach (var a in s.Agents.Take(8))
            sb.Append('|').Append(a.Id).Append(':').Append(a.State).Append(':').Append(a.App).Append(':').Append(a.Title);
        return sb.ToString();
    }

    private static string GetString(JsonElement el, string prop)
        => el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? string.Empty : string.Empty;

    private static double GetDouble(JsonElement el, string prop) =>
        el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var d) ? d : 0;

    private static long GetLong(JsonElement el, string prop) =>
        el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var l) ? l : 0;

    private static DateTimeOffset? GetUnixMs(JsonElement el, string prop)
    {
        long ms = GetLong(el, prop);
        if (ms <= 0) return null;
        try { return DateTimeOffset.FromUnixTimeMilliseconds(ms).ToLocalTime(); }
        catch { return null; }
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
        _scheduler.Cancel(KeyFileDebounce);
        DisposeWatchers();
        if (_ownsScheduler) _scheduler.Dispose();
    }
}

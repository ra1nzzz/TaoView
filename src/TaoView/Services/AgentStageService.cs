using System.Text;
using TaoView.Models;

namespace TaoView.Services;

/// <summary>
/// Aggregates real-time Herdr agents, quota telemetry, and CodingTokens usage into the 5-character
/// Agent glass stage state machine (Working -> Done 2.4s -> Idle) and rate-limited cross-card
/// energy flow pulses (QuotaToStage / StageToTokens) with 0.00% idle CPU when all actors are idle (#312).
/// </summary>
public sealed class AgentStageService : IAgentStageService, IDisposable
{
    internal static readonly TimeSpan DoneCelebrationDuration = TimeSpan.FromSeconds(2.4);
    internal static readonly TimeSpan QuotaPulseCooldown = TimeSpan.FromSeconds(2.4);
    internal const double MinStageToTokensCooldownSec = 0.9;
    internal const double MaxStageToTokensCooldownSec = 2.6;
    internal const double LowQuotaThresholdPercent = 10.0;

    private sealed class ActorRuntimeState
    {
        public AgentActivityState LastState = AgentActivityState.Idle;
        public DateTimeOffset? DoneUntilUtc;
        public DateTimeOffset LastQuotaPulseUtc = DateTimeOffset.MinValue;
        public DateTimeOffset LastTokenPulseUtc = DateTimeOffset.MinValue;
        public long? LastObservedTodayTokens;
    }

    private const string KeyStageTick = "agentstage.tick";

    private readonly IConfigService _config;
    private readonly IHerdrService _herdr;
    private readonly ICodingTokenUsageService _codingTokens;
    private readonly RuntimeScheduler _scheduler;
    private readonly bool _ownsScheduler;
    private readonly RuntimeActivityState? _activityState;
    private readonly object _lock = new();
    private readonly Dictionary<AgentRoleId, ActorRuntimeState> _runtime =
        AgentRoleCatalog.All.ToDictionary(p => p.Role, _ => new ActorRuntimeState());

    private AgentStageSnapshot _latest = AgentStageSnapshot.CreateEmpty();
    private string _lastSnapshotSig = string.Empty;
    private bool _disposed;

    public AgentStageSnapshot Latest => _latest;

    public event Action<AgentStageSnapshot>? StageUpdated;
    public event Action<AgentFlowPulse>? FlowPulseEmitted;

    public AgentStageService(
        IConfigService config,
        IHerdrService herdr,
        ICodingTokenUsageService codingTokens)
        : this(config, herdr, codingTokens, null, null)
    {
    }

    internal AgentStageService(
        IConfigService config,
        IHerdrService herdr,
        ICodingTokenUsageService codingTokens,
        RuntimeScheduler? scheduler,
        RuntimeActivityState? activityState)
    {
        _config = config;
        _herdr = herdr;
        _codingTokens = codingTokens;
        _ownsScheduler = scheduler is null;
        _scheduler = scheduler ?? new RuntimeScheduler();
        _activityState = activityState;

        _herdr.QuotaUpdated += OnTelemetryChanged;
        _herdr.AgentsUpdated += OnTelemetryChanged;
        _codingTokens.UsageUpdated += OnTelemetryChanged;
        _config.ConfigChanged += OnConfigChanged;
        if (_activityState is not null) _activityState.StateChanged += OnActivityStateChanged;

        RecomputeAndBroadcast(DateTimeOffset.UtcNow);
    }

    public void RefreshNow()
    {
        _herdr.RefreshNow();
        _codingTokens.RefreshNow();
    }

    /// <summary>
    /// Resolves heterogeneous provider/agent/app strings into one of the 5 canonical Agent roles.
    /// Rejects generic shell process names and file paths cleanly.
    /// </summary>
    public static bool TryResolveRole(string? raw, out AgentRoleId role)
    {
        role = default;
        if (string.IsNullOrWhiteSpace(raw)) return false;

        string s = raw.Trim().ToLowerInvariant();
        if (s is "shell" or "pwsh" or "powershell" or "cmd" or "bash" or "zsh" or "sh" or "wt" or "terminal")
            return false;

        // Exact / compact aliases first
        switch (s)
        {
            case "claude":
            case "claude-code":
            case "claude code":
            case "anthropic":
                role = AgentRoleId.Claude;
                return true;

            case "antigravity":
            case "antigravity cli":
            case "antigravity-cli":
            case "agy":
            case "gemini":
            case "gemini-cli":
            case "gemini cli":
                role = AgentRoleId.Antigravity;
                return true;

            case "codex":
            case "codex-cli":
            case "codex cli":
            case "openai":
            case "chatgpt":
                role = AgentRoleId.Codex;
                return true;

            case "cursor":
            case "cursor-agent":
            case "cursor agent":
            case "cursor ide":
                role = AgentRoleId.Cursor;
                return true;

            case "stepcode":
            case "step-code":
            case "step code":
            case "step":
            case "step plan":
            case "step-plan":
            case "stepfun":
                role = AgentRoleId.StepCode;
                return true;
        }

        // Substring matching for descriptive labels (e.g. "Claude Opus 5.5", "OpenAI Codex", "StepFun Plan")
        if (s.Contains("claude", StringComparison.Ordinal) || s.Contains("anthropic", StringComparison.Ordinal))
        {
            role = AgentRoleId.Claude;
            return true;
        }
        if (s.Contains("antigravity", StringComparison.Ordinal) || s.Contains("gemini", StringComparison.Ordinal) || ContainsWord(s, "agy"))
        {
            role = AgentRoleId.Antigravity;
            return true;
        }
        if (s.Contains("codex", StringComparison.Ordinal) || s.Contains("openai", StringComparison.Ordinal) || s.Contains("chatgpt", StringComparison.Ordinal))
        {
            role = AgentRoleId.Codex;
            return true;
        }
        if (s.Contains("cursor", StringComparison.Ordinal))
        {
            role = AgentRoleId.Cursor;
            return true;
        }
        if (s.Contains("stepcode", StringComparison.Ordinal) || s.Contains("stepfun", StringComparison.Ordinal) ||
            s.Contains("step plan", StringComparison.Ordinal) || s.Contains("step-plan", StringComparison.Ordinal) ||
            ContainsWord(s, "step"))
        {
            role = AgentRoleId.StepCode;
            return true;
        }

        return false;
    }

    private static bool ContainsWord(string text, string word)
    {
        int idx = text.IndexOf(word, StringComparison.Ordinal);
        while (idx >= 0)
        {
            bool leftOk = idx == 0 || !char.IsLetterOrDigit(text[idx - 1]);
            int end = idx + word.Length;
            bool rightOk = end >= text.Length || !char.IsLetterOrDigit(text[end]);
            if (leftOk && rightOk) return true;
            idx = text.IndexOf(word, idx + 1, StringComparison.Ordinal);
        }
        return false;
    }

    private static readonly HashSet<string> NeedsHelpStates = new(StringComparer.OrdinalIgnoreCase)
    {
        "waiting", "waiting_input", "waiting-input", "waiting_for_input",
        "needs_input", "needs-input", "input_required", "input-required",
        "needs_approval", "needs-approval", "approval", "permission", "ask", "asking",
        "blocked", "attention", "needs_help", "needs-help", "help", "stuck",
        "error", "failed", "errored"
    };

    private static readonly HashSet<string> ErrorHelpStates = new(StringComparer.OrdinalIgnoreCase)
    {
        "error", "failed", "errored"
    };

    /// <summary>
    /// Returns true if a Herdr session state string indicates the agent needs user confirmation, input, or help (#315).
    /// </summary>
    public static bool IsNeedsHelpState(string? rawState)
    {
        if (string.IsNullOrWhiteSpace(rawState)) return false;
        string s = rawState.Trim().ToLowerInvariant();
        if (NeedsHelpStates.Contains(s)) return true;
        return s.Contains("wait", StringComparison.Ordinal) ||
               s.Contains("approv", StringComparison.Ordinal) ||
               s.Contains("permis", StringComparison.Ordinal) ||
               s.Contains("block", StringComparison.Ordinal) ||
               s.Contains("input", StringComparison.Ordinal) ||
               s.Contains("attention", StringComparison.Ordinal) ||
               s.Contains("error", StringComparison.Ordinal) ||
               s.Contains("fail", StringComparison.Ordinal);
    }

    public static bool IsNeedsHelpSession(HerdrAgentEntry entry)
    {
        if (IsNeedsHelpState(entry.State)) return true;
        if (!string.IsNullOrWhiteSpace(entry.StatusMessage) &&
            !entry.State.Equals("idle", StringComparison.OrdinalIgnoreCase) &&
            !entry.State.Equals("done", StringComparison.OrdinalIgnoreCase))
        {
            string msg = entry.StatusMessage.Trim().ToLowerInvariant();
            if (msg.Contains("permission", StringComparison.Ordinal) ||
                msg.Contains("approval", StringComparison.Ordinal) ||
                msg.Contains("waiting for input", StringComparison.Ordinal) ||
                msg.Contains("等待确认", StringComparison.Ordinal) ||
                msg.Contains("等待授权", StringComparison.Ordinal) ||
                msg.Contains("等待输入", StringComparison.Ordinal) ||
                msg.Contains("需要协助", StringComparison.Ordinal))
            {
                return true;
            }
        }
        return false;
    }

    internal static bool TryResolveEntryRole(HerdrAgentEntry entry, out AgentRoleId role)
    {
        if (TryResolveRole(entry.App, out role)) return true;
        if (TryResolveRole(entry.Title, out role)) return true;
        if (TryResolveRole(entry.SpaceName, out role)) return true;
        role = default;
        return false;
    }

    /// <summary>
    /// Deterministic state-machine &amp; flow-pulse evaluation step (also directly callable from unit tests).
    /// </summary>
    internal (AgentStageSnapshot Snapshot, IReadOnlyList<AgentFlowPulse> Pulses) Evaluate(
        HerdrQuotaSnapshot quota,
        HerdrAgentsSnapshot agents,
        CodingTokenUsageSnapshot tokens,
        DateTimeOffset nowUtc)
    {
        // 1. Aggregate Herdr agent sessions by canonical role
        var activeSessionsByRole = new Dictionary<AgentRoleId, int>();
        var needsHelpByRole = new Dictionary<AgentRoleId, int>();
        var hasErrorHelpByRole = new Dictionary<AgentRoleId, bool>();
        var totalSessionsByRole = new Dictionary<AgentRoleId, int>();
        var rawRateByRole = new Dictionary<AgentRoleId, double>();

        foreach (var entry in agents.Agents)
        {
            if (!TryResolveEntryRole(entry, out var role)) continue;
            totalSessionsByRole[role] = totalSessionsByRole.GetValueOrDefault(role) + 1;
            if (IsNeedsHelpSession(entry))
            {
                needsHelpByRole[role] = needsHelpByRole.GetValueOrDefault(role) + 1;
                if (ErrorHelpStates.Contains(entry.State.Trim()))
                    hasErrorHelpByRole[role] = true;
            }
            else if (entry.State.Equals("working", StringComparison.OrdinalIgnoreCase))
            {
                activeSessionsByRole[role] = activeSessionsByRole.GetValueOrDefault(role) + 1;
            }
        }

        // Per-agent live TOK/S from Herdr termbar telemetry (fallback to ActiveRateAgent when per-agent map is empty)
        if (agents.IsRateLive)
        {
            if (agents.LiveRatesByAgent is { Count: > 0 })
            {
                foreach (var (agName, rate) in agents.LiveRatesByAgent)
                {
                    if (rate <= 0) continue;
                    if (TryResolveRole(agName, out var role))
                        rawRateByRole[role] = rawRateByRole.GetValueOrDefault(role) + rate;
                }
            }
            else if (agents.LiveTokensPerSec > 0 && TryResolveRole(agents.ActiveRateAgent, out var activeRole))
            {
                rawRateByRole[activeRole] = agents.LiveTokensPerSec;
            }
        }

        // 2. Aggregate Quota remaining % (minimum across active windows) & reset text per role
        var quotaRemainingByRole = new Dictionary<AgentRoleId, double>();
        var quotaResetByRole = new Dictionary<AgentRoleId, string>();
        foreach (var p in quota.Providers)
        {
            if (!TryResolveRole(p.ProviderId, out var role) && !TryResolveRole(p.DisplayName, out role))
                continue;
            if (!p.HasValidWindows) continue;

            HerdrQuotaWindow? lowestWindow = null;
            foreach (var w in p.Windows)
            {
                if (lowestWindow is null || w.RemainingPercent < lowestWindow.RemainingPercent)
                    lowestWindow = w;
            }
            if (lowestWindow is not null)
            {
                double rem = Math.Clamp(lowestWindow.RemainingPercent, 0.0, 100.0);
                if (!quotaRemainingByRole.TryGetValue(role, out var prevRem) || rem < prevRem)
                {
                    quotaRemainingByRole[role] = rem;
                    quotaResetByRole[role] = lowestWindow.ResetCountdownText ?? string.Empty;
                }
            }
        }

        // 3. Aggregate CodingTokens today count per role
        var todayTokensByRole = new Dictionary<AgentRoleId, long>();
        foreach (var b in tokens.ByAgent)
        {
            if (!TryResolveRole(b.AgentName, out var role)) continue;
            todayTokensByRole[role] = todayTokensByRole.GetValueOrDefault(role) + Math.Max(0, b.TodayTokens);
        }

        // 4. Advance per-role state machine & emit rate-limited cross-card flow pulses
        var actors = new List<AgentStageActorSnapshot>(AgentRoleCatalog.All.Count);
        var workingRoles = new List<AgentRoleId>();
        var pulses = new List<AgentFlowPulse>();
        int totalActiveSessions = 0;
        int needsHelpRoleCount = 0;

        lock (_lock)
        {
            foreach (var profile in AgentRoleCatalog.All)
            {
                var role = profile.Role;
                var rt = _runtime[role];

                int activeSess = activeSessionsByRole.GetValueOrDefault(role);
                int helpCount = needsHelpByRole.GetValueOrDefault(role);
                bool hasErrorHelp = hasErrorHelpByRole.GetValueOrDefault(role);
                int totalSess = totalSessionsByRole.GetValueOrDefault(role);
                double tokPerSec = Math.Round(rawRateByRole.GetValueOrDefault(role), 1);
                long todayTok = todayTokensByRole.GetValueOrDefault(role);
                double? quotaRem = quotaRemainingByRole.TryGetValue(role, out var qr) ? Math.Round(qr, 1) : null;
                string quotaReset = quotaResetByRole.GetValueOrDefault(role, string.Empty);
                bool isLowQuota = quotaRem.HasValue && quotaRem.Value <= LowQuotaThresholdPercent;

                // Track positive today-token delta (establish baseline on first real scan so cold-start doesn't emit a spurious burst)
                long tokenDelta = 0;
                if (rt.LastObservedTodayTokens.HasValue)
                {
                    if (todayTok > rt.LastObservedTodayTokens.Value)
                        tokenDelta = todayTok - rt.LastObservedTodayTokens.Value;
                    rt.LastObservedTodayTokens = todayTok;
                }
                else if (todayTok > 0 || tokens.ByAgent.Count > 0)
                {
                    rt.LastObservedTodayTokens = todayTok;
                }

                bool isNowWorking = activeSess > 0 || tokPerSec > 0.05;
                AgentActivityState prevState = rt.LastState;
                AgentActivityState nextState;

                // #315: NeedsHelp has strictly highest priority (NeedsHelp > Working > Done > Idle)
                if (helpCount > 0)
                {
                    nextState = AgentActivityState.NeedsHelp;
                    rt.DoneUntilUtc = null;
                    needsHelpRoleCount++;
                }
                else if (isNowWorking)
                {
                    nextState = AgentActivityState.Working;
                    rt.DoneUntilUtc = null;
                    workingRoles.Add(role);
                }
                else if (prevState == AgentActivityState.Working)
                {
                    nextState = AgentActivityState.Done;
                    rt.DoneUntilUtc = nowUtc + DoneCelebrationDuration;
                }
                else if (rt.DoneUntilUtc.HasValue && nowUtc < rt.DoneUntilUtc.Value)
                {
                    nextState = AgentActivityState.Done;
                }
                else
                {
                    nextState = AgentActivityState.Idle;
                    rt.DoneUntilUtc = null;
                }

                rt.LastState = nextState;
                totalActiveSessions += activeSess;

                // Cross-card pulse 1: QuotaToStage
                if (nextState == AgentActivityState.Working)
                {
                    bool enteredWorking = prevState != AgentActivityState.Working;
                    if (enteredWorking || (nowUtc - rt.LastQuotaPulseUtc) >= QuotaPulseCooldown)
                    {
                        rt.LastQuotaPulseUtc = nowUtc;
                        pulses.Add(new AgentFlowPulse(
                            Kind: AgentFlowKind.QuotaToStage,
                            Role: role,
                            AccentHex: profile.AccentHex,
                            ParticleCount: 1,
                            Intensity: enteredWorking ? 1.0 : 0.72,
                            TimestampUtc: nowUtc));
                    }
                }

                // Cross-card pulse 2: StageToTokens (when live tok/s > 0 OR positive token delta detected)
                if (tokPerSec > 0.05 || tokenDelta > 0)
                {
                    double rateFactor = Math.Clamp(tokPerSec / 180.0, 0.0, 1.0);
                    double cooldownSec = MaxStageToTokensCooldownSec - rateFactor * (MaxStageToTokensCooldownSec - MinStageToTokensCooldownSec);
                    if ((nowUtc - rt.LastTokenPulseUtc).TotalSeconds >= cooldownSec)
                    {
                        rt.LastTokenPulseUtc = nowUtc;
                        int count = tokPerSec >= 80.0 || tokenDelta >= 5000 ? 2 : 1;
                        double intensity = Math.Clamp(0.55 + rateFactor * 0.45, 0.55, 1.0);
                        pulses.Add(new AgentFlowPulse(
                            Kind: AgentFlowKind.StageToTokens,
                            Role: role,
                            AccentHex: profile.AccentHex,
                            ParticleCount: count,
                            Intensity: intensity,
                            TimestampUtc: nowUtc));
                    }
                }

                string chipText = BuildStatusChipText(nextState, activeSess, tokPerSec, hasErrorHelp);
                string detailText = BuildDetailStatusText(nextState, activeSess, totalSess, helpCount, tokPerSec, isLowQuota, hasErrorHelp);

                actors.Add(new AgentStageActorSnapshot(
                    Role: role,
                    AssetKey: profile.AssetKey,
                    DisplayName: profile.DisplayName,
                    AccentHex: profile.AccentHex,
                    ActivityState: nextState,
                    IsLowQuota: isLowQuota,
                    ActiveSessionCount: activeSess,
                    TotalSessionCount: totalSess,
                    TokensPerSecond: tokPerSec,
                    TodayTokens: todayTok,
                    QuotaRemainingPercent: quotaRem,
                    QuotaResetText: quotaReset,
                    StatusChipText: chipText,
                    DetailStatusText: detailText,
                    NeedsHelpCount: helpCount));
            }
        }

        var collabIds = workingRoles.Count >= 2 ? (IReadOnlyList<AgentRoleId>)workingRoles : Array.Empty<AgentRoleId>();
        var collabLinks = new List<AgentCollabLink>();
        if (workingRoles.Count >= 2)
        {
            for (int i = 0; i < workingRoles.Count - 1; i++)
            {
                collabLinks.Add(new AgentCollabLink(workingRoles[i], workingRoles[i + 1]));
            }
        }

        var snapshot = new AgentStageSnapshot(
            IsHerdrInstalled: agents.IsInstalled || quota.IsInstalled,
            IsHerdrRunning: agents.IsRunning,
            WorkingRoleCount: workingRoles.Count,
            TotalActiveSessions: totalActiveSessions,
            TotalTokensPerSecond: agents.IsRateLive ? agents.LiveTokensPerSec : 0,
            IsRateLive: agents.IsRateLive,
            Actors: actors,
            ActiveCollabIds: collabIds,
            CollabLinks: collabLinks,
            TimestampUtc: nowUtc,
            NeedsHelpRoleCount: needsHelpRoleCount);

        return (snapshot, pulses);
    }

    /// <summary>
    /// Produces ultra-concise Chinese status chips — strictly NEVER leaks truncated window titles or file paths.
    /// </summary>
    internal static string BuildStatusChipText(AgentActivityState state, int activeSessions, double tokPerSec, bool hasErrorHelp = false) => state switch
    {
        AgentActivityState.NeedsHelp => hasErrorHelp ? "需要协助" : "等你确认",
        AgentActivityState.Done => "刚完成",
        AgentActivityState.Working when tokPerSec >= 1.0 => $"{Math.Round(tokPerSec):0} t/s",
        AgentActivityState.Working when activeSessions >= 2 => $"{activeSessions} 个任务",
        AgentActivityState.Working => "写代码中",
        _ => "待命中"
    };

    private static string BuildDetailStatusText(
        AgentActivityState state,
        int activeSessions,
        int totalSessions,
        int needsHelpCount,
        double tokPerSec,
        bool isLowQuota,
        bool hasErrorHelp)
    {
        string baseText = state switch
        {
            AgentActivityState.NeedsHelp when hasErrorHelp => needsHelpCount > 1 ? $"{needsHelpCount} 个任务异常，需要协助" : "任务遇到异常，需要协助",
            AgentActivityState.NeedsHelp => needsHelpCount > 1 ? $"{needsHelpCount} 个任务等你确认" : "等待你的确认或输入",
            AgentActivityState.Done => "刚刚完成当前任务",
            AgentActivityState.Working when activeSessions > 0 && tokPerSec >= 1.0 => $"专注工作中 · {activeSessions} 个任务 · {Math.Round(tokPerSec):0} t/s",
            AgentActivityState.Working when activeSessions > 0 => $"专注工作中 · {activeSessions} 个活跃任务",
            AgentActivityState.Working => $"高速生成中 · {Math.Round(tokPerSec):0} t/s",
            _ when totalSessions > 0 => $"待命中 · {totalSessions} 个就绪会话",
            _ => "安静待命中"
        };
        return isLowQuota ? $"{baseText}（额度偏低）" : baseText;
    }

    private void OnTelemetryChanged<T>(T _)
    {
        if (_disposed) return;
        RecomputeAndBroadcast(DateTimeOffset.UtcNow);
    }

    private void OnConfigChanged(TaoViewConfig _)
    {
        if (_disposed) return;
        SyncStageTimer(_latest);
    }

    private void OnActivityStateChanged(RuntimeActivitySnapshot _)
    {
        if (_disposed) return;
        SyncStageTimer(_latest);
    }

    private void OnStageTimerTick()
    {
        if (_disposed) return;
        RecomputeAndBroadcast(DateTimeOffset.UtcNow);
    }

    private void RecomputeAndBroadcast(DateTimeOffset nowUtc)
    {
        var (snapshot, pulses) = Evaluate(_herdr.LatestQuota, _herdr.LatestAgents, _codingTokens.Latest, nowUtc);
        _latest = snapshot;

        string sig = BuildSnapshotSignature(snapshot);
        bool changed = !string.Equals(sig, _lastSnapshotSig, StringComparison.Ordinal);
        if (changed)
        {
            _lastSnapshotSig = sig;
            DispatchUi(() => StageUpdated?.Invoke(snapshot));
        }

        if (pulses.Count > 0)
        {
            foreach (var p in pulses)
            {
                var captured = p;
                DispatchUi(() => FlowPulseEmitted?.Invoke(captured));
            }
        }

        SyncStageTimer(snapshot);
    }

    private void SyncStageTimer(AgentStageSnapshot snapshot)
    {
        if (_disposed) return;

        bool widgetEnabled = IsAgentStageWidgetEnabled(_config.Current);
        var act = _activityState?.Current;
        bool paused = act is not null && (act.IsSystemSuspended || act.IsSessionLocked || (act.IsFullscreenForeground && act.PauseOnFullscreen));

        bool anyWorking = snapshot.WorkingRoleCount > 0;
        DateTimeOffset? earliestDoneUntil = null;
        lock (_lock)
        {
            foreach (var rt in _runtime.Values)
            {
                if (rt.LastState == AgentActivityState.Done && rt.DoneUntilUtc.HasValue)
                {
                    if (!earliestDoneUntil.HasValue || rt.DoneUntilUtc.Value < earliestDoneUntil.Value)
                        earliestDoneUntil = rt.DoneUntilUtc.Value;
                }
            }
        }

        if (!widgetEnabled || paused || (!anyWorking && !earliestDoneUntil.HasValue))
        {
            _scheduler.Cancel(KeyStageTick);
            return;
        }

        int dueMs = anyWorking ? 1100 : 2400;
        if (earliestDoneUntil.HasValue)
        {
            int remMs = (int)Math.Ceiling((earliestDoneUntil.Value - DateTimeOffset.UtcNow).TotalMilliseconds) + 25;
            dueMs = Math.Min(dueMs, Math.Clamp(remMs, 50, 2500));
        }

        _scheduler.ScheduleOnce(
            KeyStageTick,
            TimeSpan.FromMilliseconds(dueMs),
            _ => OnStageTimerTick(),
            RuntimeWorkClass.BackgroundTelemetry);
    }

    private static bool IsAgentStageWidgetEnabled(TaoViewConfig cfg) =>
        cfg.Widgets.Enabled &&
        cfg.Widgets.Cards.Any(c => c.Enabled && c.Type == WidgetCardType.HerdrAgents);

    private static string BuildSnapshotSignature(AgentStageSnapshot s)
    {
        var sb = new StringBuilder(192);
        sb.Append(s.IsHerdrInstalled).Append('|').Append(s.IsHerdrRunning)
          .Append('|').Append(s.NeedsHelpRoleCount)
          .Append('|').Append(s.WorkingRoleCount).Append('|').Append(s.TotalActiveSessions)
          .Append('|').Append(Math.Round(s.TotalTokensPerSecond, 1)).Append('|').Append(s.IsRateLive);
        foreach (var a in s.Actors)
        {
            sb.Append('|').Append((int)a.Role).Append(':').Append((int)a.ActivityState)
              .Append(':').Append(a.NeedsHelpCount)
              .Append(':').Append(a.IsLowQuota).Append(':').Append(a.ActiveSessionCount)
              .Append('/').Append(a.TotalSessionCount).Append(':').Append(Math.Round(a.TokensPerSecond, 1))
              .Append(':').Append(a.TodayTokens).Append(':').Append(a.QuotaRemainingPercent?.ToString("0.0") ?? "-")
              .Append(':').Append(a.QuotaResetText);
        }
        return sb.ToString();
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
        _herdr.QuotaUpdated -= OnTelemetryChanged;
        _herdr.AgentsUpdated -= OnTelemetryChanged;
        _codingTokens.UsageUpdated -= OnTelemetryChanged;
        _config.ConfigChanged -= OnConfigChanged;
        if (_activityState is not null) _activityState.StateChanged -= OnActivityStateChanged;
        _scheduler.Cancel(KeyStageTick);
        if (_ownsScheduler) _scheduler.Dispose();
    }
}

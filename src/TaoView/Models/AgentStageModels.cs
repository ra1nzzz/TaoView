namespace TaoView.Models;

/// <summary>
/// Five canonical AI Agent characters presented on the TaoView Agent glass stage (#312).
/// </summary>
public enum AgentRoleId
{
    Claude,
    Antigravity,
    Codex,
    Cursor,
    StepCode
}

public enum AgentActivityState
{
    Idle,
    Working,
    Done,
    NeedsHelp
}

public enum AgentFlowKind
{
    QuotaToStage,
    StageToTokens
}

public sealed record AgentRoleProfile(
    AgentRoleId Role,
    string AssetKey,
    string DisplayName,
    string AccentHex,
    string ShortRoleHint);

public static class AgentRoleCatalog
{
    public static readonly IReadOnlyList<AgentRoleProfile> All = new[]
    {
        new AgentRoleProfile(AgentRoleId.Claude, "claude", "Claude", "#D97757", "深度思考与代码"),
        new AgentRoleProfile(AgentRoleId.Antigravity, "antigravity", "Antigravity", "#6B8CFF", "全栈协同编排"),
        new AgentRoleProfile(AgentRoleId.Codex, "codex", "Codex", "#8B7CFF", "终端自动化"),
        new AgentRoleProfile(AgentRoleId.Cursor, "cursor", "Cursor", "#38BDF8", "智能编辑补全"),
        new AgentRoleProfile(AgentRoleId.StepCode, "stepcode", "StepCode", "#22D3EE", "阶跃步进推理")
    };

    private static readonly Dictionary<AgentRoleId, AgentRoleProfile> ByRole = All.ToDictionary(p => p.Role);

    public static AgentRoleProfile Get(AgentRoleId role) => ByRole[role];
}

public sealed record AgentStageActorSnapshot(
    AgentRoleId Role,
    string AssetKey,
    string DisplayName,
    string AccentHex,
    AgentActivityState ActivityState,
    bool IsLowQuota,
    int ActiveSessionCount,
    int TotalSessionCount,
    double TokensPerSecond,
    long TodayTokens,
    double? QuotaRemainingPercent,
    string QuotaResetText,
    string StatusChipText,
    string DetailStatusText,
    int NeedsHelpCount = 0);

public sealed record AgentCollabLink(
    AgentRoleId From,
    AgentRoleId To);

public sealed record AgentStageSnapshot(
    bool IsHerdrInstalled,
    bool IsHerdrRunning,
    int WorkingRoleCount,
    int TotalActiveSessions,
    double TotalTokensPerSecond,
    bool IsRateLive,
    IReadOnlyList<AgentStageActorSnapshot> Actors,
    IReadOnlyList<AgentRoleId> ActiveCollabIds,
    IReadOnlyList<AgentCollabLink> CollabLinks,
    DateTimeOffset TimestampUtc,
    int NeedsHelpRoleCount = 0)
{
    public static AgentStageSnapshot CreateEmpty() => new(
        IsHerdrInstalled: false,
        IsHerdrRunning: false,
        WorkingRoleCount: 0,
        TotalActiveSessions: 0,
        TotalTokensPerSecond: 0,
        IsRateLive: false,
        Actors: AgentRoleCatalog.All.Select(p => new AgentStageActorSnapshot(
            Role: p.Role,
            AssetKey: p.AssetKey,
            DisplayName: p.DisplayName,
            AccentHex: p.AccentHex,
            ActivityState: AgentActivityState.Idle,
            IsLowQuota: false,
            ActiveSessionCount: 0,
            TotalSessionCount: 0,
            TokensPerSecond: 0,
            TodayTokens: 0,
            QuotaRemainingPercent: null,
            QuotaResetText: string.Empty,
            StatusChipText: "待命中",
            DetailStatusText: "安静待命中")).ToArray(),
        ActiveCollabIds: Array.Empty<AgentRoleId>(),
        CollabLinks: Array.Empty<AgentCollabLink>(),
        TimestampUtc: DateTimeOffset.UtcNow);
}

public sealed record AgentFlowPulse(
    AgentFlowKind Kind,
    AgentRoleId Role,
    string AccentHex,
    int ParticleCount,
    double Intensity,
    DateTimeOffset TimestampUtc);

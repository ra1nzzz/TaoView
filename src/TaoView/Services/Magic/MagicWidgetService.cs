using System.Collections.Immutable;
using System.IO;
using System.Text.RegularExpressions;
using TaoView.Models;
using TaoView.Native.Magic;
using TaoView.Services.Magic;

namespace TaoView.Services;

/// <summary>
/// Full Magic Widget orchestrator:
/// - Single-flight generation via local Agent CLIs (agy -> codex -> claude -> gemini -> opencode -> kimi)
///   with auto-fallback, max-1 repair retry, 80s request cap, and zero-CLI guidance.
/// - Atomic per-widget persistence (&lt;DataDirectory&gt;\magic-widgets\&lt;id&gt;\) + right-column-first micro-grid placement.
/// - Single shared adaptive tick coordinator with per-record deduplication and revisioned projection caching.
/// - Per-widget 3-faults/60s circuit breaker (Healthy -> Degraded -> Tripped) isolating any bad widget from TaoView host.
/// </summary>
public sealed partial class MagicWidgetService : IMagicWidgetService, IDisposable
{
    public const int MaxInstalledWidgets = 64;
    public const int MaxEnabledWidgets = 12;
    public const int MaxEnabledTopBarItems = 1;
    public const int MaxEnabledDockItems = 4;

    private const int PrimaryAttemptTimeoutMs = 38_000;
    private const int RepairAttemptTimeoutMs = 25_000;
    private const int TotalRequestTimeoutMs = 80_000;
    private const int MinRemainingBudgetMs = 20_000;
    private const int MaxFirstAttemptMsForRepair = 20_000;
    private const int MaxIssuesForRepair = 6;
    private const int MinRemainingBudgetForRepairMs = 25_000;
    private const int CircuitFaultThreshold = 3;

    private static readonly TimeSpan CircuitFaultWindow = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan DraftTtl = TimeSpan.FromMinutes(20);
    private static readonly TimeSpan MinSourceRefreshInterval = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan TimeoutDemoteDuration = TimeSpan.FromMinutes(15);

    private static readonly Regex AuthFailRegex = new(
        @"authentication required|not logged in|unauthorized|\b401\b|credits_required|quota|login required|invalid api key",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex IncompatibleCliRegex = new(
        @"unknown option|cannot combine|unrecognized option|unexpected argument",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex RedactSecretRegex = new(
        @"(sk-[A-Za-z0-9_\-]{8,}|Bearer\s+[A-Za-z0-9._\-]+|eyJ[A-Za-z0-9_.\-]{16,}|gh[pousr]_[A-Za-z0-9_]{10,})",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex TopBarSurfaceIntentRegex = new(
        @"顶栏|顶部栏|状态栏|topbar|top\s*bar|菜单栏",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex DockSurfaceIntentRegex = new(
        @"\bdock\b|程序坞|底部栏|底座|贴纸|动图|\bgif\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    internal static MagicSurface InferTargetSurface(MagicSurface? requested, string requirement, string? localAssetPath)
    {
        if (requested.HasValue) return requested.Value;
        if (!string.IsNullOrWhiteSpace(localAssetPath)) return MagicSurface.Dock;
        if (!string.IsNullOrWhiteSpace(requirement))
        {
            if (TopBarSurfaceIntentRegex.IsMatch(requirement)) return MagicSurface.TopBar;
            if (DockSurfaceIntentRegex.IsMatch(requirement)) return MagicSurface.Dock;
        }
        return MagicSurface.Widget;
    }

    private sealed class DraftEntry
    {
        public required MagicDraft Draft { get; init; }
        public required MagicCompiledPlan Plan { get; init; }
        public required MagicWidgetStateBag InitialState { get; init; }
        public required string Requirement { get; init; }
        public Guid? ReplaceWidgetId { get; init; }
        public string? StagedDockAssetPath { get; init; }
        public MagicDockFrameStyle DockFrameStyle { get; init; } = MagicDockFrameStyle.Squircle;
        public MagicSurface Surface { get; init; } = MagicSurface.Widget;
        public MagicTopBarSlot TopBarSlot { get; init; } = MagicTopBarSlot.Center;
    }

    private sealed class InstalledRecord
    {
        private string? _widgetIdHex;
        public required Guid WidgetId { get; init; }
        public string WidgetIdHex => _widgetIdHex ??= WidgetId.ToString("N");
        public required MagicWidgetMeta Meta { get; set; }
        public required MagicCompiledPlan Plan { get; set; }
        public required MagicWidgetStateBag State { get; set; }
        public MagicHealth Health { get; set; } = MagicHealth.Healthy;
        public List<DateTimeOffset> FaultTimestamps { get; } = new();
        public List<MagicIssue> RecentIssues { get; } = new();
        public Dictionary<string, MagicSourceDataSnapshot> Sources { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, DateTimeOffset> LastSourceAttemptUtc { get; } = new(StringComparer.Ordinal);
        public MagicViewNode? LastGoodRoot { get; set; }
        public long SnapshotSequence { get; set; }
        public long StateRevision { get; set; }
        public long FlushedStateRevision { get; set; }
        public long StateVersion { get; set; }
        public long SourceRevision { get; set; }
        public bool HasUnpersistedState { get; set; }
        public bool StateDirty => StateRevision > FlushedStateRevision;
        public bool IsDeleted { get; set; }
        public object PersistenceGate { get; } = new();
        public bool? ExternalActiveOverride { get; set; }
        public MagicRecordProjectionCache ProjectionCache { get; } = new();
    }

    private readonly IConfigService _config;
    private readonly IShellCoordinator _shell;
    private readonly IDesktopItemsService _desktopItems;
    private readonly AgentCliService _agentClis;
    private readonly IMagicProcessRunner _runner;
    private readonly MagicStore _store;
    private readonly MagicSourceBroker _broker;
    private readonly MagicLoopbackBroker _loopbackBroker;
    private readonly MagicLanBroker _lanBroker;
    private readonly MagicXTimelineBroker _xTimelineBroker;

    private readonly object _lock = new();
    private readonly Dictionary<Guid, InstalledRecord> _records = new();
    private readonly Dictionary<Guid, DraftEntry> _drafts = new();
    private readonly Dictionary<Guid, ImmutableArray<MagicSessionImpl>> _installedSessionsByWidget = new();
    private readonly List<MagicSessionImpl> _previewSessions = new();
    private readonly List<MagicSessionImpl> _activeSessions = new();
    private readonly HashSet<MagicProvider> _sessionUnavailableProviders = new();
    private readonly Dictionary<MagicProvider, int> _consecutiveTimeouts = new();
    private readonly Dictionary<MagicProvider, DateTimeOffset> _demotedUntilUtc = new();
    private readonly System.Threading.Timer _coordinatorTimer;
    private readonly System.Threading.Timer _stateFlushTimer;

    private ImmutableArray<MagicEntry> _installed = ImmutableArray<MagicEntry>.Empty;
    private int _generating;
    private int _suppressConfigRebuildDepth;
    private volatile bool _agyEffortUnsupported;
    private int _tickIntervalMs = Timeout.Infinite;
    private int _tickCounter;
    private bool _disposed;

    public ImmutableArray<MagicEntry> Installed => _installed;
    public event Action<ImmutableArray<MagicEntry>>? InstalledChanged;

    public MagicWidgetService(
        IConfigService config,
        IShellCoordinator shell,
        IDesktopItemsService desktopItems,
        IAgentCliService agentClis)
        : this(config, shell, desktopItems, (AgentCliService)agentClis, new MagicJobProcessRunner())
    {
    }

    internal MagicWidgetService(
        IConfigService config,
        IShellCoordinator shell,
        IDesktopItemsService desktopItems,
        AgentCliService agentClis,
        IMagicProcessRunner runner)
    {
        _config = config;
        _shell = shell;
        _desktopItems = desktopItems;
        _agentClis = agentClis;
        _runner = runner;
        _store = new MagicStore(config.DataDirectory);
        _broker = new MagicSourceBroker();
        _loopbackBroker = new MagicLoopbackBroker(() => _config.Current.LocalApi.Port);
        _lanBroker = new MagicLanBroker();
        _xTimelineBroker = new MagicXTimelineBroker(config.DataDirectory);

        _coordinatorTimer = new System.Threading.Timer(_ => OnCoordinatorTick(), null, Timeout.Infinite, Timeout.Infinite);
        _stateFlushTimer = new System.Threading.Timer(_ => FlushDirtyStates(), null, Timeout.Infinite, Timeout.Infinite);

        MagicJobProcessRunner.SweepStaleTempDirectoriesAsync();
        LoadInstalledFromDisk();
        _config.ConfigChanged += OnConfigChanged;
        _agentClis.Changed += OnAgentClisChanged;
    }

    private void OnAgentClisChanged(ImmutableArray<AgentCliInfo> _)
    {
        _agyEffortUnsupported = false;
        lock (_lock)
        {
            _sessionUnavailableProviders.Clear();
        }
    }

    internal static string? RedactTail(string? text, int maxChars)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        string tail = text.Length > maxChars ? text[^maxChars..] : text;
        return RedactSecretRegex.Replace(tail, "***").Trim();
    }

    private void RecordFault(InstalledRecord rec, bool isPreview, string code, string detail)
    {
        var nowUtc = DateTimeOffset.UtcNow;
        bool becameTripped = false;
        MagicWidgetMeta? metaToSave = null;

        lock (_lock)
        {
            rec.FaultTimestamps.RemoveAll(t => nowUtc - t > CircuitFaultWindow);
            rec.FaultTimestamps.Add(nowUtc);
            rec.RecentIssues.Add(new MagicIssue(code, "$", detail));
            if (rec.RecentIssues.Count > 24) rec.RecentIssues.RemoveAt(0);

            if (rec.FaultTimestamps.Count >= CircuitFaultThreshold)
            {
                rec.Health = MagicHealth.Tripped;
                rec.Meta.TrippedDigest = rec.Plan.Digest;
                rec.Meta.TrippedReason = detail;
                if (!isPreview) metaToSave = rec.Meta;
                becameTripped = true;
            }
            else if (rec.Health == MagicHealth.Healthy)
            {
                rec.Health = MagicHealth.Degraded;
            }
            rec.ProjectionCache.Invalidate();
        }

        if (metaToSave is not null)
        {
            lock (rec.PersistenceGate)
            {
                if (!rec.IsDeleted)
                    _store.SaveMetaSafe(rec.WidgetId, metaToSave);
            }
        }

        if (becameTripped)
        {
            if (!isPreview) RebuildInstalledListAndNotify();
            RecomputeCoordinatorSchedule();
        }
    }

    private void FlushDirtyStates()
    {
        List<(Guid Id, MagicCompiledPlan Plan, MagicWidgetStateBag State, long TargetRev, InstalledRecord Rec)>? dirty = null;
        lock (_lock)
        {
            foreach (var rec in _records.Values)
            {
                if (rec.StateDirty && !rec.IsDeleted)
                {
                    dirty ??= new List<(Guid, MagicCompiledPlan, MagicWidgetStateBag, long, InstalledRecord)>(4);
                    dirty.Add((rec.WidgetId, rec.Plan, rec.State.Clone(), rec.StateRevision, rec));
                }
            }
        }

        if (dirty is null) return;

        foreach (var item in dirty)
        {
            lock (item.Rec.PersistenceGate)
            {
                bool skip;
                lock (_lock)
                {
                    skip = item.Rec.IsDeleted || !_records.ContainsKey(item.Id) || item.Rec.FlushedStateRevision >= item.TargetRev;
                }
                if (skip) continue;

                if (_store.TrySaveState(item.Id, item.Plan, item.State, out string err))
                {
                    lock (_lock)
                    {
                        if (item.Rec.FlushedStateRevision < item.TargetRev)
                            item.Rec.FlushedStateRevision = item.TargetRev;
                    }
                }
                else
                {
                    RecordFault(item.Rec, isPreview: false, "STATE_SAVE_ERROR", err);
                }
            }
        }
    }

    private static string FirstLine(string stderr, string stdout, string fallback)
    {
        string text = !string.IsNullOrWhiteSpace(stderr) ? stderr : stdout;
        foreach (string line in text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
        {
            string t = line.Trim();
            if (t.Length > 0) return t.Length > 96 ? t[..96] + "…" : t;
        }
        return fallback;
    }

    private static void TryDeleteDir(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); } catch { }
    }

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
        _config.ConfigChanged -= OnConfigChanged;
        _agentClis.Changed -= OnAgentClisChanged;
        _coordinatorTimer.Dispose();
        _stateFlushTimer.Dispose();
        FlushDirtyStates();
        _broker.Dispose();
        _loopbackBroker.Dispose();
        _lanBroker.Dispose();
        _xTimelineBroker.Dispose();
    }
}

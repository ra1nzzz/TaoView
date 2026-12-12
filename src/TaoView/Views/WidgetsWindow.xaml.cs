using System.Collections.Immutable;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;
using TaoView.Controls;
using TaoView.Controls.Magic;
using TaoView.Controls.Motion;
using TaoView.Models;
using TaoView.Native;
using TaoView.Services;
using TaoView.Views.Magic;
using Brush = System.Windows.Media.Brush;
using Brushes = System.Windows.Media.Brushes;
using Button = System.Windows.Controls.Button;
using ButtonBase = System.Windows.Controls.Primitives.ButtonBase;
using Color = System.Windows.Media.Color;
using ContextMenu = System.Windows.Controls.ContextMenu;
using Cursors = System.Windows.Input.Cursors;
using HorizontalAlignment = System.Windows.HorizontalAlignment;
using Image = System.Windows.Controls.Image;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;
using MenuItem = System.Windows.Controls.MenuItem;
using MouseEventArgs = System.Windows.Input.MouseEventArgs;
using Orientation = System.Windows.Controls.Orientation;
using Path = System.IO.Path;
using Point = System.Windows.Point;
using TextBox = System.Windows.Controls.TextBox;
using VerticalAlignment = System.Windows.VerticalAlignment;

namespace TaoView.Views;

/// <summary>
/// v2 1:1 Honor Magic 视界 Open Micro-Grid Desktop Canvas (u = 17.35 DIP):
/// - Left area: open bare icons (5x6 micro-cells, max 5 cols x 7 rows = 35 hero items on Page 0) preserving wide center whitespace.
/// - Overflow (>35) & custom folders: sleek 8x8 (139x139 DIP) 2x2 thumbnail FileCard expanding in-place to 17x17 filter/search popover.
/// - Right area: 1:1 right-aligned 17-col card stack (295x139 Weather+Clock wide card, dual 139x139 CPU/GPU & RAM/SSD cards,
///   dual 139x139 MonthCalendar & 92px FluidOrb cards, optional PhotoAlbum & QuickNotes wide cards).
/// - Zero DropShadowEffect on L1 cards, lazy shared ContextMenu, 0 FPS idle FluidOrb, minute-only clock updates -> <0.5% idle CPU.
/// </summary>
public partial class WidgetsWindow : Window
{
    private const double MarginLeft = 26.0;
    private const double MarginTop = 26.0;    // Window starts below 32 DIP TopBar => 32 + 26 = 58 DIP from screen top
    private const double MarginRight = 26.0;
    private const double MarginBottom = 96.0; // Clear of floating Dock

    private readonly ITaoViewServices _services;
    private readonly DispatcherTimer _clockTimer;
    private readonly DispatcherTimer _weatherTimer;
    private readonly DispatcherTimer _notesSaveTimer;
    private readonly DispatcherTimer _albumTimer;

    private int _currentPage;
    private int _totalPages = 1;
    private string? _selectedItemPath;

    // Live widget refs (updated in-place to avoid DOM rebuilds)
    private TextBlock? _clockTimeText;
    private TextBlock? _clockDateText;
    private TextBlock? _clockWeekText;
    private string _lastClockMinute = string.Empty;
    private string _lastClockDate = string.Empty;

    private TextBlock? _weatherCityText;
    private Grid? _weatherArtHost;
    private TextBlock? _weatherTempText;
    private Border? _weatherCardRoot;
    private WeatherInfo? _latestWeather;

    private TextBlock? _cpuPctText;
    private TextBlock? _cpuSubText;
    private TextBlock? _gpuPctText;
    private TextBlock? _gpuSubText;

    private RingProgressControl? _ramRing;
    private TextBlock? _ramRingText;
    private TextBlock? _ramUsedText;
    private TextBlock? _ramTotalText;
    private TextBlock? _ramActionText;
    private RingProgressControl? _ssdRing;
    private TextBlock? _ssdRingText;
    private TextBlock? _ssdUsedText;
    private TextBlock? _ssdTotalText;
    private TextBlock? _ssdActionText;
    private bool _isOptimizingRam;
    private bool _isCleaningDisk;
    private DispatcherTimer? _ramFeedbackResetTimer;
    private DispatcherTimer? _ssdFeedbackResetTimer;

    private FluidOrbControl? _desktopFluidOrb;
    private TextBox? _notesTextBox;
    private TextBlock? _notesPlaceholder;
    private MorphIcon? _notesSaveIcon;
    private TextBlock? _notesSyncBadgeText;
    private UIElement? _notesCardAnchor;
    private QuickNotesPreviewWindow? _notesPreviewWindow;
    private bool _isUpdatingNotesBox;
    private bool _hasUnsavedNoteEdits;
    private string _pendingNotesContent = string.Empty;

    private Image? _albumImage;
    private List<string> _albumFiles = new();
    private int _albumIndex;
    private bool _isAlbumHovered;
    private int _lastRenderedPageCount;
    private bool _hasPageIndicatorPillPos;

    private int _lastCpuPct = -1;
    private int _lastGpuPct = -1;
    private int _lastRamPct = -1;
    private int _lastSsdPct = -1;

    // Optional AI / Coding Agent widget live refs (HerdrQuota, HerdrAgents Stage, CodingTokens)
    private Border? _herdrQuotaCardFrame;
    private Border? _herdrAgentsCardFrame;
    private Border? _codingTokensCardFrame;
    private Border? _tokensBarHost;
    private UniformGrid? _herdrQuotaGrid;
    private TextBlock? _herdrQuotaStatusText;
    private readonly Dictionary<AgentRoleId, FrameworkElement> _quotaRoleAnchors = new();
    private Ellipse? _herdrAgentsDot;
    private TextBlock? _herdrAgentsWorkingText;
    private TextBlock? _herdrAgentsTotalText;
    private TextBlock? _herdrTokRateText;
    private MorphIcon? _herdrAgentsRefreshIcon;
    private Border? _stageInstallHintPill;
    private readonly Dictionary<AgentRoleId, AgentSpriteControl> _stageRoleSprites = new();
    private readonly Dictionary<AgentRoleId, Border> _stageRoleSlots = new();
    private readonly Dictionary<AgentRoleId, Border> _stageRoleChips = new();
    private readonly Dictionary<AgentRoleId, TextBlock> _stageRoleChipTexts = new();
    private readonly Dictionary<AgentRoleId, TextBlock> _stageRoleNameTexts = new();
    private AgentStageSnapshot? _latestStageSnapshot;
    private AgentRoleId? _hoveredStageRole;
    private UIElement? _pendingPopoverAnchor;
    private AgentRoleId? _pendingPopoverRole;
    private bool _isStageDeepIdle;
    private readonly DispatcherTimer _stageDeepIdleTimer;
    private readonly DispatcherTimer _agentPopupShowTimer;
    private readonly DispatcherTimer _agentPopupHideTimer;
    private TextBlock? _tokensScanHintText;
    private TextBlock? _tokensTodayText;
    private TextBlock? _tokensMonthText;
    private TextBlock? _tokensTotalText;
    private Grid? _tokensBarGrid;
    private WrapPanel? _tokensLegendPanel;
    private UniformGrid? _nativeAiQuotaGrid;
    private TextBlock? _nativeAiQuotaStatusText;

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<Color, SolidColorBrush> FrozenBrushCache = new();

    private static readonly Brush[] AgentBarBrushes =
    {
        FreezeBrush(Color.FromRgb(0x3D, 0x7F, 0xFF)), // Blue
        FreezeBrush(Color.FromRgb(0x3A, 0xD2, 0x9F)), // Mint
        FreezeBrush(Color.FromRgb(0x8E, 0x6B, 0xFF)), // Violet
        FreezeBrush(Color.FromRgb(0xF2, 0xBE, 0x00)), // Amber
        FreezeBrush(Color.FromRgb(0xFF, 0x7A, 0x59))  // Coral
    };

    private ContextMenu? _sharedFileContextMenu;
    private List<DesktopFileItem> _activeFileCardItems = new();
    private string _activeFileCardId = "__overflow__";
    private string _activeFileCardBaseTitle = "桌面收纳";
    private DesktopItemCategory? _fileCardFilterCategory;
    private List<DesktopFileItem> _searchMatches = new();
    private string? _skipRebuildForOrbPalette;
    private bool _skipRebuildForCreatorProvider;
    private bool _rebuildScheduled;
    private int _canvasGen;
    private bool _isSearchOpen;
    private int _pagePillToken;
    private int _skipSelfSnapConfigCount;
    private int _skipSelfSnapItemsCount;
    private long _skipSelfSnapUntilTick;
    private double _currentGridU = 16.0;
    private DispatcherTimer? _notesIconResetTimer;
    private DispatcherTimer? _creatorNoticeTimer;
    private string? _pendingWallpaperImagePath;
    private bool _isWallpaperCrafting;
    private readonly List<FileCardDropTarget> _fileCardTargets = new();
    private readonly List<MagicCardHost> _activeMagicHosts = new();
    private MagicStudioWindow? _magicStudioWindow;
    private bool _isFullscreenPaused;
    private string _lastAppliedTheme = ThemeManager.MagicThemeId;
    private double _lastAppliedGlassOpacity = 0.72;

    // Desktop Magic Creator Card live state & materialization reveal
    private Border? _magicCreatorCardFrame;
    private Border? _magicCreatorGlowBorder;
    private AgentBrandIcon? _magicCreatorAgentIcon;
    private TextBlock? _magicCreatorAgentLabel;
    private TextBox? _magicCreatorInputBox;
    private TextBlock? _magicCreatorPlaceholder;
    private Grid? _magicCreatorIdleFooter;
    private DockPanel? _magicCreatorCastingFooter;
    private Grid? _magicCreatorNetAuthFooter;
    private TextBlock? _magicCreatorStatusText;
    private TextBlock? _magicCreatorElapsedText;
    private TextBlock? _magicCreatorNetAuthText;
    private Button? _magicCreatorCastBtn;
    private string _magicCreatorPromptDraft = string.Empty;
    private bool _isMagicCreatorCasting;
    private CancellationTokenSource? _magicCreatorCts;
    private MagicDraft? _magicCreatorPendingNetDraft;
    private DispatcherTimer? _magicCreatorElapsedTimer;
    private readonly System.Diagnostics.Stopwatch _magicCreatorWatch = new();
    private (Guid WidgetId, Point OriginCanvasPt, string AccentHex)? _pendingMagicReveal;

    // Cross-window materialize reveals queued by MagicStudioWindow auto-commit. Entries are consumed
    // only when the matching card actually renders, so commit/rebuild ordering never drops the reveal.
    private static readonly object StudioRevealGate = new();
    private static readonly List<(Guid WidgetId, DateTime ExpiresAtUtc)> StudioRevealQueue = new();

    public static void NotifyStudioCommitted(Guid widgetId)
    {
        lock (StudioRevealGate)
        {
            StudioRevealQueue.RemoveAll(x => x.WidgetId == widgetId);
            StudioRevealQueue.Add((widgetId, DateTime.UtcNow.AddSeconds(45)));
        }
    }

    private static bool TryConsumeStudioReveal(Guid widgetId)
    {
        lock (StudioRevealGate)
        {
            var now = DateTime.UtcNow;
            StudioRevealQueue.RemoveAll(x => x.ExpiresAtUtc < now);
            int idx = StudioRevealQueue.FindIndex(x => x.WidgetId == widgetId);
            if (idx < 0) return false;
            StudioRevealQueue.RemoveAt(idx);
            return true;
        }
    }

    private static bool HasStudioRevealFor(Guid widgetId)
    {
        lock (StudioRevealGate)
        {
            var now = DateTime.UtcNow;
            return StudioRevealQueue.Any(x => x.WidgetId == widgetId && x.ExpiresAtUtc >= now);
        }
    }

    private sealed class FileCardDropTarget
    {
        public required string CardId { get; init; }
        public required Border OuterBorder { get; init; }
        public required Border InnerGlassBorder { get; init; }
        public required ScaleTransform Scale { get; init; }
        public required TextBlock FooterText { get; init; }
        public required string BaseTitle { get; init; }
        public required string DisplayFooter { get; init; }
        public bool IsHovered { get; set; }
    }

    // Static frozen v2 Neutral Smoked Charcoal tokens
    private static readonly Brush L1RimBrush = FreezeBrush(Color.FromArgb(0x33, 0xFF, 0xFF, 0xFF));
    private static readonly Brush L1OuterDepthBrush = FreezeBrush(Color.FromArgb(0x40, 0x00, 0x00, 0x00));
    private static readonly Brush PrimaryText = FreezeBrush(Color.FromRgb(0xFF, 0xFF, 0xFF));
    private static readonly Brush CardPrimaryText = FreezeBrush(Color.FromArgb(0xE6, 0xFF, 0xFF, 0xFF));
    private static readonly Brush SecondaryText = FreezeBrush(Color.FromArgb(0xB3, 0xFF, 0xFF, 0xFF));
    private static readonly Brush MutedText = FreezeBrush(Color.FromArgb(0x73, 0xFF, 0xFF, 0xFF));
    private static readonly Brush SubtleDivider = FreezeBrush(Color.FromArgb(0x1A, 0xFF, 0xFF, 0xFF));
    private static readonly Brush ShadowTextBrush = FreezeBrush(Color.FromArgb(0x8C, 0x00, 0x00, 0x00));
    private static readonly Brush TileHoverBg = FreezeBrush(Color.FromArgb(0x18, 0xFF, 0xFF, 0xFF));
    private static readonly Brush TileHoverBorderBrush = FreezeBrush(Color.FromArgb(0x28, 0xFF, 0xFF, 0xFF));
    private static readonly Brush TileExpandedHoverBg = FreezeBrush(Color.FromArgb(0xE8, 0x16, 0x18, 0x1E));
    private static readonly Brush TileExpandedHoverBorderBrush = FreezeBrush(Color.FromArgb(0x48, 0xFF, 0xFF, 0xFF));
    private static readonly Brush TileSelectedBg = FreezeBrush(Color.FromArgb(0x33, 0xFF, 0xFF, 0xFF));
    private static readonly Brush TileSelectedBorder = FreezeBrush(Color.FromArgb(0x4D, 0xFF, 0xFF, 0xFF));
    private static readonly Brush NotesRowIdleBg = FreezeBrush(Color.FromArgb(0x0E, 0xFF, 0xFF, 0xFF));
    private static readonly Brush NotesRowActiveBg = FreezeBrush(Color.FromArgb(0x24, 0x3D, 0x7F, 0xFF));
    private static readonly Brush NotesRowActiveBorder = FreezeBrush(Color.FromArgb(0x66, 0x3D, 0x7F, 0xFF));
    private static readonly Brush NotesRowIdleBorder = FreezeBrush(Color.FromArgb(0x18, 0xFF, 0xFF, 0xFF));
    private static readonly Brush AccentBlue = FreezeBrush(Color.FromRgb(0x3D, 0x7F, 0xFF));
    private static readonly Brush DropTargetRimBrush = FreezeBrush(Color.FromArgb(0xCC, 0x3D, 0x7F, 0xFF));
    private static readonly Brush DropTargetFillBrush = FreezeBrush(Color.FromArgb(0xD4, 0x16, 0x22, 0x38));
    private static readonly Brush DropTargetLabelBrush = FreezeBrush(Color.FromRgb(0x8C, 0xC2, 0xFF));
    private static readonly Brush SuccessMint = FreezeBrush(Color.FromRgb(0x3A, 0xD2, 0x9F));
    private static readonly Brush WarnAmber = FreezeBrush(Color.FromRgb(0xF2, 0xBE, 0x00));
    private static readonly Brush DangerRed = FreezeBrush(Color.FromRgb(0xE5, 0x48, 0x4D));
    private static readonly Brush TodayCircleBg = FreezeBrush(Color.FromArgb(0x61, 0xFF, 0xFF, 0xFF));
    private static readonly Brush TodayCircleBorder = FreezeBrush(Color.FromArgb(0x80, 0x3D, 0x7F, 0xFF));
    private static readonly Brush PageActivePill = FreezeBrush(Color.FromArgb(0xCC, 0xFF, 0xFF, 0xFF));
    private static readonly Brush PageInactiveDot = FreezeBrush(Color.FromArgb(0x52, 0xFF, 0xFF, 0xFF));
    private static readonly DropShadowEffect DialogShadow = FreezeDialogShadow();

    public WidgetsWindow(ITaoViewServices services)
    {
        _services = services;
        InitializeComponent();

        _clockTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(5) };
        _clockTimer.Tick += (_, _) => UpdateClockWidget();

        _weatherTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMinutes(30) };
        _weatherTimer.Tick += async (_, _) => await RefreshWeatherAsync(force: false);

        _notesSaveTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(650) };
        _notesSaveTimer.Tick += (_, _) => CommitQuickNotesSave();

        _albumTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(20) };
        _albumTimer.Tick += (_, _) => AdvanceAlbumImage();

        _stageDeepIdleTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(10) };
        _stageDeepIdleTimer.Tick += (_, _) =>
        {
            _stageDeepIdleTimer.Stop();
            _isStageDeepIdle = true;
            foreach (var sp in _stageRoleSprites.Values) sp.SetDeepIdle(true);
        };

        _agentPopupShowTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(130) };
        _agentPopupShowTimer.Tick += (_, _) =>
        {
            _agentPopupShowTimer.Stop();
            if (_hoveredStageRole.HasValue && _pendingPopoverRole == _hoveredStageRole && _pendingPopoverAnchor != null)
            {
                ShowAgentDetailPopoverImmediate(_pendingPopoverAnchor, _hoveredStageRole.Value);
            }
        };

        _agentPopupHideTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(90) };
        _agentPopupHideTimer.Tick += (_, _) =>
        {
            _agentPopupHideTimer.Stop();
            if (_hoveredStageRole == null && AgentDetailPopup.IsOpen)
            {
                TaoMotion.ClosePopup(AgentDetailPopup, AgentDetailSurface, offsetY: 4.0);
            }
        };

        ApplyDisplayBounds(_services.Shell.PrimaryDisplay);
        RootLayer.ContextMenu = new ContextMenu { Style = (Style)FindResource("TaoContextMenuStyle") };
        RebuildCanvas();

        _services.Config.ConfigChanged += OnConfigChanged;
        _services.DesktopItems.ItemsChanged += OnDesktopItemsChanged;
        _services.SystemMonitor.MetricsUpdated += OnMetricsUpdated;
        _services.Herdr.QuotaUpdated += OnHerdrQuotaUpdated;
        _services.AiQuota.QuotaUpdated += OnNativeAiQuotaUpdated;
        _services.AgentStage.StageUpdated += OnAgentStageUpdated;
        _services.AgentStage.FlowPulseEmitted += OnAgentFlowPulseEmitted;
        _services.CodingTokens.UsageUpdated += OnCodingTokensUpdated;
        _services.Notes.ActiveNoteChanged += OnNotesActiveChanged;
        _services.Notes.HistoryChanged += OnNotesHistoryChanged;
        _services.Notes.SyncStateChanged += OnNotesSyncStateChanged;
        _services.AgentClis.Changed += OnMagicCreatorClisChanged;
        _services.MagicWidgets.InstalledChanged += OnMagicWidgetsInstalledChanged;
        WireDesktopImageDropTarget();
        _services.Shell.PrimaryDisplayChanged += OnPrimaryDisplayChanged;
        _services.Shell.DesktopPageNavigationRequested += OnDesktopPageNavigationRequested;
        _services.Shell.DesktopSearchRequested += OnDesktopSearchRequested;
        _services.Shell.MagicStudioRequested += OnMagicStudioRequested;
        _services.Shell.StatusChanged += OnShellStatusChanged;

        TaoMotion.ApplyHighContrastFallback(DesktopSearchOverlay);
        TaoMotion.ApplyHighContrastFallback(FileCardPopupSurface);
        TaoMotion.ApplyHighContrastFallback(NotesHistorySurface);
        TaoMotion.ApplyHighContrastFallback(MagicCreatorAgentSurface);
        TaoMotion.ApplyHighContrastFallback(AgentDetailSurface);
        ApplyPopupThemeVisuals(_services.Config.Current);
        IsVisibleChanged += (_, _) => SyncDesktopTimers();
        SyncDesktopTimers();
        _ = RefreshWeatherAsync(force: false);
    }

    private void SyncDesktopTimers()
    {
        bool active = Visibility == Visibility.Visible && IsVisible && !_isFullscreenPaused;
        AgentFlowLayer.SetActivity(active);
        foreach (var sp in _stageRoleSprites.Values)
        {
            sp.SetActivity(active);
        }

        if (active)
        {
            UpdateClockWidget();
            if (!_clockTimer.IsEnabled) _clockTimer.Start();
            if (!_weatherTimer.IsEnabled) _weatherTimer.Start();
            if (_albumFiles.Count > 1 && !_isAlbumHovered && !_albumTimer.IsEnabled) _albumTimer.Start();
            if (_latestStageSnapshot != null) UpdateAgentCollabFilaments(_latestStageSnapshot);
        }
        else
        {
            if (_clockTimer.IsEnabled) _clockTimer.Stop();
            if (_weatherTimer.IsEnabled) _weatherTimer.Stop();
            if (_albumTimer.IsEnabled) _albumTimer.Stop();
            if (_stageDeepIdleTimer.IsEnabled) _stageDeepIdleTimer.Stop();
            _hoveredStageRole = null;
            if (AgentDetailPopup.IsOpen) AgentDetailPopup.IsOpen = false;
        }
    }

    private void NavigateToDesktopPage(int targetPage, int directionHint = 0)
    {
        if (_totalPages <= 1) return;
        int clamped = ((targetPage % _totalPages) + _totalPages) % _totalPages;
        if (clamped == _currentPage) return;

        int dir = directionHint != 0 ? Math.Sign(directionHint) : (clamped > _currentPage ? 1 : -1);
        TaoMotion.ClosePopup(FileCardPopup, FileCardPopupSurface, offsetY: 0.0);
        _currentPage = clamped;
        RebuildCanvas();
        TaoMotion.CrossFadeSlide(DesktopCanvas, fromOffsetX: dir * 28.0, fromOffsetY: 0.0, duration: TaoDuration.Fluid);
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        var hwnd = DwmGlassHelper.GetHwnd(this);
        DwmGlassHelper.SetToolWindow(hwnd, noActivate: true);
        DwmGlassHelper.ApplyWin11DarkMode(hwnd, true);
    }

    protected override void OnClosed(EventArgs e)
    {
        _clockTimer.Stop();
        _weatherTimer.Stop();
        _albumTimer.Stop();
        _stageDeepIdleTimer.Stop();
        _agentPopupShowTimer.Stop();
        _agentPopupHideTimer.Stop();
        _pendingPopoverRole = null;
        _pendingPopoverAnchor = null;
        AgentFlowLayer.ClearAllEffects();
        _ramFeedbackResetTimer?.Stop();
        _ssdFeedbackResetTimer?.Stop();
        _notesIconResetTimer?.Stop();
        _creatorNoticeTimer?.Stop();
        if (_notesSaveTimer.IsEnabled || _hasUnsavedNoteEdits)
        {
            _notesSaveTimer.Stop();
            _hasUnsavedNoteEdits = false;
            _services.Notes.UpdateActiveNoteContent(_pendingNotesContent);
        }

        DetachAllMagicHosts();
        _magicCreatorElapsedTimer?.Stop();
        try { _magicCreatorCts?.Cancel(); } catch { }
        _magicCreatorCts?.Dispose();
        if (_magicCreatorPendingNetDraft != null)
        {
            _services.MagicWidgets.DiscardDraft(_magicCreatorPendingNetDraft.Ticket);
            _magicCreatorPendingNetDraft = null;
        }
        try { _magicStudioWindow?.Close(); } catch { }
        try { _notesPreviewWindow?.Close(); } catch { }

        _services.Config.ConfigChanged -= OnConfigChanged;
        _services.DesktopItems.ItemsChanged -= OnDesktopItemsChanged;
        _services.SystemMonitor.MetricsUpdated -= OnMetricsUpdated;
        _services.Herdr.QuotaUpdated -= OnHerdrQuotaUpdated;
        _services.AiQuota.QuotaUpdated -= OnNativeAiQuotaUpdated;
        _services.AgentStage.StageUpdated -= OnAgentStageUpdated;
        _services.AgentStage.FlowPulseEmitted -= OnAgentFlowPulseEmitted;
        _services.CodingTokens.UsageUpdated -= OnCodingTokensUpdated;
        _services.Notes.ActiveNoteChanged -= OnNotesActiveChanged;
        _services.Notes.HistoryChanged -= OnNotesHistoryChanged;
        _services.Notes.SyncStateChanged -= OnNotesSyncStateChanged;
        _services.AgentClis.Changed -= OnMagicCreatorClisChanged;
        _services.MagicWidgets.InstalledChanged -= OnMagicWidgetsInstalledChanged;
        _services.Shell.PrimaryDisplayChanged -= OnPrimaryDisplayChanged;
        _services.Shell.DesktopPageNavigationRequested -= OnDesktopPageNavigationRequested;
        _services.Shell.DesktopSearchRequested -= OnDesktopSearchRequested;
        _services.Shell.MagicStudioRequested -= OnMagicStudioRequested;
        _services.Shell.StatusChanged -= OnShellStatusChanged;
        base.OnClosed(e);
    }

    private void RequestCanvasRebuild()
    {
        if (_rebuildScheduled) return;
        _rebuildScheduled = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            _rebuildScheduled = false;
            RebuildCanvas();
        }));
    }

    private void ApplyPopupThemeVisuals(TaoViewConfig cfg)
    {
        string themeKey = ThemeManager.NormalizeThemeKey(cfg.General.Theme);
        bool isLiquid = string.Equals(themeKey, ThemeManager.LiquidGlassId, StringComparison.Ordinal);
        _lastAppliedTheme = themeKey;
        _lastAppliedGlassOpacity = cfg.General.GlassOpacity;

        Brush popupBg = FrostedNoiseHelper.GetL3PopupSurfaceBrush(isLiquid, cfg.General.GlassOpacity);
        Brush popupBorder = isLiquid
            ? FrostedNoiseHelper.GetL1RimBrush(true)
            : FreezeBrush(Color.FromArgb(0x38, 0xFF, 0xFF, 0xFF));
        Visibility rimVis = isLiquid ? Visibility.Visible : Visibility.Collapsed;

        FileCardPopupSurface.Background = popupBg;
        FileCardPopupSurface.BorderBrush = popupBorder;
        FileCardPopupGlisseRim.Visibility = rimVis;

        NotesHistorySurface.Background = popupBg;
        NotesHistorySurface.BorderBrush = popupBorder;
        NotesHistoryGlisseRim.Visibility = rimVis;

        MagicCreatorAgentSurface.Background = popupBg;
        MagicCreatorAgentSurface.BorderBrush = popupBorder;
        MagicCreatorAgentGlisseRim.Visibility = rimVis;

        AgentDetailSurface.Background = popupBg;
        AgentDetailSurface.BorderBrush = popupBorder;
        AgentDetailGlisseRim.Visibility = rimVis;

        DesktopSearchOverlay.Background = popupBg;
        DesktopSearchOverlay.BorderBrush = isLiquid
            ? FreezeBrush(Color.FromArgb(0x32, 0xFF, 0xFF, 0xFF))
            : FreezeBrush(Color.FromArgb(0x3C, 0xFF, 0xFF, 0xFF));
        DesktopSearchGlisseRim.Visibility = rimVis;
    }

    private void OnConfigChanged(TaoViewConfig _) => Dispatcher.BeginInvoke(() =>
    {
        var cfg = _services.Config.Current;
        string themeKey = ThemeManager.NormalizeThemeKey(cfg.General.Theme);
        bool themeOrGlassChanged = !string.Equals(themeKey, _lastAppliedTheme, StringComparison.Ordinal)
            || Math.Abs(cfg.General.GlassOpacity - _lastAppliedGlassOpacity) > 0.005;
        if (themeOrGlassChanged)
        {
            ApplyPopupThemeVisuals(cfg);
            _skipRebuildForCreatorProvider = false;
            _skipRebuildForOrbPalette = null;
            _skipSelfSnapConfigCount = 0;
            RequestCanvasRebuild();
            return;
        }

        if (_skipRebuildForCreatorProvider)
        {
            _skipRebuildForCreatorProvider = false;
            UpdateMagicCreatorAgentPill();
            return;
        }
        if (_skipRebuildForOrbPalette != null &&
            (string.Equals(cfg.General.FluidOrbPalette, _skipRebuildForOrbPalette, StringComparison.OrdinalIgnoreCase) ||
             string.Equals(cfg.General.CustomPaletteSpec, _skipRebuildForOrbPalette, StringComparison.OrdinalIgnoreCase)))
        {
            _skipRebuildForOrbPalette = null;
            if (_desktopFluidOrb != null)
            {
                _desktopFluidOrb.CustomPaletteSpec = cfg.General.CustomPaletteSpec;
                if (!string.Equals(_desktopFluidOrb.Palette, cfg.General.FluidOrbPalette, StringComparison.OrdinalIgnoreCase))
                {
                    _desktopFluidOrb.Palette = cfg.General.FluidOrbPalette;
                }
            }
            return;
        }
        _skipRebuildForOrbPalette = null;
        if (_skipSelfSnapConfigCount > 0)
        {
            if (Environment.TickCount64 <= _skipSelfSnapUntilTick)
            {
                _skipSelfSnapConfigCount--;
                return;
            }
            _skipSelfSnapConfigCount = 0;
        }
        RequestCanvasRebuild();
    });
    private void OnDesktopItemsChanged(IReadOnlyList<DesktopFileItem> items) => Dispatcher.BeginInvoke(() =>
    {
        if (_skipSelfSnapItemsCount > 0)
        {
            if (Environment.TickCount64 <= _skipSelfSnapUntilTick)
            {
                _skipSelfSnapItemsCount--;
                return;
            }
            _skipSelfSnapItemsCount = 0;
        }
        RequestCanvasRebuild();
    });
    private void OnMetricsUpdated(SystemMetrics metrics) => Dispatcher.BeginInvoke(() => UpdateMetricsWidgets(metrics));
    private void OnHerdrQuotaUpdated(HerdrQuotaSnapshot snap) => Dispatcher.BeginInvoke(() => UpdateHerdrQuotaCard(snap));
    private void OnNativeAiQuotaUpdated(NativeAiQuotaSnapshot snap) => Dispatcher.BeginInvoke(() => UpdateNativeAiQuotaCard(snap));
    private void OnAgentStageUpdated(AgentStageSnapshot snap) => Dispatcher.BeginInvoke(() => UpdateAgentStageCard(snap));
    private void OnAgentFlowPulseEmitted(AgentFlowPulse pulse) => Dispatcher.BeginInvoke(() => HandleAgentFlowPulse(pulse));
    private void OnCodingTokensUpdated(CodingTokenUsageSnapshot snap) => Dispatcher.BeginInvoke(() => UpdateCodingTokensCard(snap));
    private void OnPrimaryDisplayChanged(DisplayInfo info) => Dispatcher.BeginInvoke(() =>
    {
        ApplyDisplayBounds(info);
        RebuildCanvas();
    });

    private void OnDesktopPageNavigationRequested(int delta) => Dispatcher.BeginInvoke(() =>
    {
        if (delta == 0 || _totalPages <= 1) return;
        NavigateToDesktopPage(_currentPage + delta, delta);
    });

    private void OnDesktopSearchRequested() => Dispatcher.BeginInvoke(() =>
    {
        if (_isSearchOpen)
        {
            CloseDesktopSearch();
        }
        else
        {
            Activate();
            OpenDesktopSearch(string.Empty);
        }
    });

    private void OnMagicStudioRequested(MagicStudioLaunchRequest request) => Dispatcher.BeginInvoke(() =>
    {
        if (_magicStudioWindow != null && _magicStudioWindow.IsLoaded)
        {
            _magicStudioWindow.ApplyLaunchContext(request);
            if (_magicStudioWindow.WindowState == WindowState.Minimized)
                _magicStudioWindow.WindowState = WindowState.Normal;
            _magicStudioWindow.Activate();
            return;
        }

        _magicStudioWindow = new MagicStudioWindow(_services, request);
        _magicStudioWindow.Closed += (_, _) => _magicStudioWindow = null;
        _magicStudioWindow.Show();
        _magicStudioWindow.Activate();
    });

    private void OnShellStatusChanged(AppRuntimeStatus status) => Dispatcher.BeginInvoke(() =>
    {
        if (_isFullscreenPaused == status.IsFullscreenDetected) return;
        _isFullscreenPaused = status.IsFullscreenDetected;
        SyncDesktopTimers();
        bool visible = Visibility == Visibility.Visible;
        foreach (var host in _activeMagicHosts)
        {
            host.SetActivity(visible, _isFullscreenPaused);
        }
    });

    private void OnMagicWidgetsInstalledChanged(ImmutableArray<MagicEntry> _) => RequestCanvasRebuild();

    private void DetachAllMagicHosts()
    {
        if (_activeMagicHosts.Count == 0) return;
        foreach (var host in _activeMagicHosts)
        {
            _ = host.DetachAsync();
        }
        _activeMagicHosts.Clear();
    }

    private void ApplyDisplayBounds(DisplayInfo display)
    {
        var bounds = display.BoundsDip;
        if (bounds.Width <= 0 || bounds.Height <= 0)
        {
            bounds = new Rect(0, 0, SystemParameters.PrimaryScreenWidth, SystemParameters.PrimaryScreenHeight);
        }

        double topOffset = _services.Config.Current.TopBar.Enabled ? _services.Config.Current.TopBar.Height : 0;
        Left = bounds.Left;
        Top = bounds.Top + topOffset;
        Width = bounds.Width;
        Height = Math.Max(200, bounds.Height - topOffset);
    }

    // ==================== UNIFIED MICRO-GRID GEOMETRY ====================

    private (double u, int totalCols, int totalRows) ComputeGridMetrics()
    {
        var cfg = _services.Config.Current;
        double cfgU = Math.Clamp(cfg.DesktopZones.MicroGridUnitDip, 14.0, 22.0);
        double w = ActualWidth > 0 ? ActualWidth : Width;
        double h = ActualHeight > 0 ? ActualHeight : Height;
        // Align micro-grid unit by active rows (29..40) on 16.0 DIP base grid
        int maxActiveEndRow = 29;
        if (cfg.Widgets.Enabled)
        {
            foreach (var c in cfg.Widgets.Cards)
            {
                if (!c.Enabled) continue;
                if (c.Type == WidgetCardType.MagicWidget && c.PageId != _currentPage) continue;
                maxActiveEndRow = Math.Max(maxActiveEndRow, Math.Max(0, c.Row) + Math.Max(4, c.SpanRows));
            }
        }
        if (cfg.DesktopZones.EnableDesktopZones)
        {
            if (cfg.DesktopZones.OverflowCardRow >= 0)
                maxActiveEndRow = Math.Max(maxActiveEndRow, cfg.DesktopZones.OverflowCardRow + 9);
            foreach (var fc in cfg.DesktopZones.FileCards)
            {
                if (fc.Row >= 0) maxActiveEndRow = Math.Max(maxActiveEndRow, fc.Row + 9);
            }
        }
        int neededRows = Math.Clamp(maxActiveEndRow, 29, 40);
        double availH = Math.Max(360.0, h - MarginTop - MarginBottom);
        double maxFitU = availH / neededRows;
        double u = Math.Clamp(Math.Min(cfgU, maxFitU), 12.0, 22.0);
        int totalCols = Math.Max(48, (int)Math.Floor((w - MarginLeft - MarginRight) / u));
        int totalRows = Math.Max(neededRows, (int)Math.Floor(availH / u));
        return (u, totalCols, totalRows);
    }

    private static double ColToX(int col, double u) => Math.Round(MarginLeft + col * u);
    private static double RowToY(int row, double u) => Math.Round(MarginTop + row * u);

    private void RebuildCanvas()
    {
        _canvasGen++;
        // Flush any unsaved 650ms QuickNotes draft before clearing visual tree ([Codex-P1-D])
        FlushPendingNotesBeforeSwitch();

        var cfg = _services.Config.Current;
        bool anyVisible = cfg.Widgets.Enabled || cfg.DesktopZones.EnableDesktopZones;
        Visibility = anyVisible ? Visibility.Visible : Visibility.Collapsed;

        DetachAllMagicHosts();
        DesktopCanvas.Children.Clear();
        _fileCardTargets.Clear();
        ClearWidgetRefs();
        _albumTimer.Stop();

        if (!anyVisible) return;

        var (u, totalCols, totalRows) = ComputeGridMetrics();
        _currentGridU = u;

        // ===== 1. LEFT AREA: OPEN BARE-ICON GRID + OVERFLOW 8x8 FILECARD =====
        int maxMagicPage = cfg.Widgets.Enabled
            ? cfg.Widgets.Cards.Where(c => c.Enabled && c.Type == WidgetCardType.MagicWidget).Select(c => Math.Max(0, c.PageId)).DefaultIfEmpty(0).Max()
            : 0;
        int minTotalPages = maxMagicPage + 1;

        if (cfg.DesktopZones.EnableDesktopZones)
        {
            RenderOpenMicroGridIcons(cfg, u, totalCols, totalRows, minTotalPages);
        }
        else
        {
            _totalPages = minTotalPages;
            if (_currentPage >= _totalPages) _currentPage = 0;
            RenderPageIndicator();
        }

        // ===== 2. RIGHT AREA: 1:1 ORIGINAL MAGIC 视界 RIGHT-COLUMN CARDS (col = TotalCols - 17) =====
        if (cfg.Widgets.Enabled)
        {
            // If a newly materialized MagicWidget landed on another page, switch straight to its page so the user watches it fly in!
            if (_pendingMagicReveal.HasValue)
            {
                var revealCard = cfg.Widgets.Cards.FirstOrDefault(c =>
                    c.Enabled && c.Type == WidgetCardType.MagicWidget &&
                    Guid.TryParse(c.MagicWidgetId, out var rid) && rid == _pendingMagicReveal.Value.WidgetId);
                if (revealCard != null && revealCard.PageId != _currentPage && revealCard.PageId >= 0 && revealCard.PageId < _totalPages)
                {
                    _currentPage = revealCard.PageId;
                    RenderPageIndicator();
                }
            }
            else
            {
                // Studio auto-commit reveals: switch to the page the freshly installed card landed on.
                var studioCard = cfg.Widgets.Cards.FirstOrDefault(c =>
                    c.Enabled && c.Type == WidgetCardType.MagicWidget &&
                    Guid.TryParse(c.MagicWidgetId, out var rid) && HasStudioRevealFor(rid) &&
                    c.PageId != _currentPage && c.PageId >= 0 && c.PageId < _totalPages);
                if (studioCard != null)
                {
                    _currentPage = studioCard.PageId;
                    RenderPageIndicator();
                }
            }

            foreach (var card in cfg.Widgets.Cards)
            {
                if (!card.Enabled) continue;
                if (card.Type == WidgetCardType.MagicWidget && card.PageId != _currentPage) continue;
                int resolvedCol = card.Col < 0 ? Math.Max(0, totalCols + card.Col) : Math.Clamp(card.Col, 0, Math.Max(0, totalCols - card.SpanCols));
                int resolvedRow = Math.Clamp(card.Row, 0, Math.Max(0, totalRows - card.SpanRows));
                double cardW = Math.Round(card.SpanCols * u);
                double cardH = Math.Round(card.SpanRows * u);
                double targetLeft = ColToX(resolvedCol, u);
                double targetTop = RowToY(resolvedRow, u);

                var visual = BuildV2WidgetCard(card, cfg, cardW, cardH, u, totalCols, totalRows);
                Canvas.SetLeft(visual, targetLeft);
                Canvas.SetTop(visual, targetTop);
                DesktopCanvas.Children.Add(visual);

                if (card.Type == WidgetCardType.MagicWidget &&
                    _pendingMagicReveal.HasValue &&
                    Guid.TryParse(card.MagicWidgetId, out var spawnedId) &&
                    spawnedId == _pendingMagicReveal.Value.WidgetId)
                {
                    var reveal = _pendingMagicReveal.Value;
                    _pendingMagicReveal = null;
                    PlayMagicMaterializeAnimation(visual, reveal.OriginCanvasPt, targetLeft, targetTop, cardW, cardH, reveal.AccentHex);
                }
                else if (card.Type == WidgetCardType.MagicWidget &&
                         Guid.TryParse(card.MagicWidgetId, out var studioId) &&
                         TryConsumeStudioReveal(studioId))
                {
                    var origin = new Point(Math.Max(200, DesktopCanvas.ActualWidth * 0.5), Math.Max(140, DesktopCanvas.ActualHeight * 0.42));
                    PlayMagicMaterializeAnimation(visual, origin, targetLeft, targetTop, cardW, cardH, "#59A4FF");
                }
            }
        }

        UpdateClockWidget();
        UpdateMetricsWidgets(_services.SystemMonitor.Latest);
        if (_latestWeather != null) ApplyWeatherToUi(_latestWeather);
        if (_herdrQuotaGrid != null) UpdateHerdrQuotaCard(_services.Herdr.LatestQuota);
        if (_nativeAiQuotaGrid != null) UpdateNativeAiQuotaCard(_services.AiQuota.Latest);
        if (_stageRoleSprites.Count > 0) UpdateAgentStageCard(_services.AgentStage.Latest);
        if (_tokensTodayText != null) UpdateCodingTokensCard(_services.CodingTokens.Latest);
    }

    private void ClearWidgetRefs()
    {
        AgentFlowLayer.ClearAllEffects();
        _hoveredStageRole = null;
        if (AgentDetailPopup.IsOpen) AgentDetailPopup.IsOpen = false;
        _stageDeepIdleTimer.Stop();
        _agentPopupShowTimer.Stop();
        _agentPopupHideTimer.Stop();
        _pendingPopoverRole = null;
        _pendingPopoverAnchor = null;

        _clockTimeText = null;
        _clockDateText = null;
        _clockWeekText = null;
        _lastClockMinute = string.Empty;
        _lastClockDate = string.Empty;
        _weatherCityText = null;
        _weatherArtHost = null;
        _weatherTempText = null;
        _weatherCardRoot = null;
        _cpuPctText = null;
        _cpuSubText = null;
        _gpuPctText = null;
        _gpuSubText = null;
        _ramRing = null;
        _ramRingText = null;
        _ramUsedText = null;
        _ramTotalText = null;
        _ramActionText = null;
        _ssdRing = null;
        _ssdRingText = null;
        _ssdUsedText = null;
        _ssdTotalText = null;
        _ssdActionText = null;
        _desktopFluidOrb = null;
        _notesTextBox = null;
        _notesPlaceholder = null;
        _notesSaveIcon = null;
        _notesSyncBadgeText = null;
        _notesCardAnchor = null;
        _albumImage = null;
        _isAlbumHovered = false;
        _herdrQuotaCardFrame = null;
        _herdrAgentsCardFrame = null;
        _codingTokensCardFrame = null;
        _tokensBarHost = null;
        _herdrQuotaGrid = null;
        _herdrQuotaStatusText = null;
        _quotaRoleAnchors.Clear();
        _herdrAgentsDot = null;
        _herdrAgentsWorkingText = null;
        _herdrAgentsTotalText = null;
        _herdrTokRateText = null;
        _herdrAgentsRefreshIcon = null;
        _stageInstallHintPill = null;
        _stageRoleSprites.Clear();
        _stageRoleSlots.Clear();
        _stageRoleChips.Clear();
        _stageRoleChipTexts.Clear();
        _stageRoleNameTexts.Clear();
        _tokensScanHintText = null;
        _tokensTodayText = null;
        _tokensMonthText = null;
        _tokensTotalText = null;
        _tokensBarGrid = null;
        _tokensLegendPanel = null;
        _magicCreatorCardFrame = null;
        _magicCreatorGlowBorder = null;
        _magicCreatorAgentIcon = null;
        _magicCreatorAgentLabel = null;
        _magicCreatorInputBox = null;
        _magicCreatorPlaceholder = null;
        _magicCreatorIdleFooter = null;
        _magicCreatorCastingFooter = null;
        _magicCreatorNetAuthFooter = null;
        _magicCreatorStatusText = null;
        _magicCreatorElapsedText = null;
        _magicCreatorNetAuthText = null;
        _magicCreatorCastBtn = null;
        _lastCpuPct = -1;
        _lastGpuPct = -1;
        _lastRamPct = -1;
        _lastSsdPct = -1;
    }

    // ==================== 1:1 OPEN BARE-ICON MICRO-GRID & ON-DEMAND FILECARD ====================

    private void RenderOpenMicroGridIcons(TaoViewConfig cfg, double u, int totalCols, int totalRows, int minTotalPages = 1)
    {
        var allItems = _services.DesktopItems.Items;
        var dz = cfg.DesktopZones;
        int iconSize = Math.Clamp(dz.IconSize, 36, 56);
        int maxRowsPerCol = Math.Clamp(totalRows / 6, 4, 7); // 7 rows x 6 micro-cells = 42 rows
        int maxLeftCols = 5;                                 // 5 cols x 5 micro-cells = 25 micro-cols -> strict center whitespace!
        int page0Capacity = Math.Clamp(dz.MaxFirstPageIcons, 10, maxRowsPerCol * maxLeftCols);

        // Files explicitly placed inside user-created FileCards or explicitly moved into Overflow card
        var customCardPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var fc in dz.FileCards.Where(c => !c.IsOverflowAutoCard))
        {
            foreach (var p in fc.FilePaths) customCardPaths.Add(p);
        }
        var explicitOverflowPaths = new HashSet<string>(dz.OverflowStoredPaths ?? new List<string>(), StringComparer.OrdinalIgnoreCase);

        // Priority sort: user-positioned > apps/folders > recently modified
        var looseItems = allItems
            .Where(i => !customCardPaths.Contains(i.FullPath) && !explicitOverflowPaths.Contains(i.FullPath))
            .OrderByDescending(i => dz.IconGridPositions.ContainsKey(i.FullPath))
            .ThenBy(i => i.Category == DesktopItemCategory.App ? 0 : i.Category == DesktopItemCategory.Folder ? 1 : 2)
            .ThenByDescending(i => i.LastModified)
            .ToList();

        // Explicit overflow files placed at front so newly dropped items appear immediately in the 2x2 preview!
        var explicitOverflowItems = allItems
            .Where(i => explicitOverflowPaths.Contains(i.FullPath))
            .OrderByDescending(i => i.LastModified)
            .ToList();

        // Reserve 1 slot at the tail of left area if overflow > page0Capacity or user stored files in overflow card
        bool hasOverflow = looseItems.Count > page0Capacity || explicitOverflowItems.Count > 0;
        int visibleHeroCount = hasOverflow ? Math.Max(1, page0Capacity - 2) : looseItems.Count;

        var heroItems = looseItems.Take(visibleHeroCount).ToList();
        var overflowItems = new List<DesktopFileItem>(explicitOverflowItems);
        if (looseItems.Count > visibleHeroCount)
        {
            overflowItems.AddRange(looseItems.Skip(visibleHeroCount));
        }

        // Multi-page computation: Page 0 = hero icons + optional 8x8 overflow card; Page 1+ = overflow & Magic pages
        int overflowPerPage = Math.Max(15, maxRowsPerCol * maxLeftCols);
        int iconPages = hasOverflow ? 1 + (int)Math.Ceiling((double)overflowItems.Count / overflowPerPage) : 1;
        _totalPages = Math.Max(iconPages, minTotalPages);
        if (_currentPage >= _totalPages) _currentPage = 0;

        // Track occupied micro-grid slots on current page
        var occupied = new HashSet<(int c, int r)>();
        var customFileCards = dz.FileCards.Where(c => !c.IsOverflowAutoCard).ToList();

        // Precompute micro-grid bounding boxes of fixed persistent FileCards so loose icons on Page 1+ never render underneath them
        var persistentCardRects = new List<(int Col, int Row, int SpanCols, int SpanRows)>();
        foreach (var fc in customFileCards)
        {
            int fcCol = Math.Clamp(fc.Col, 0, Math.Max(0, totalCols - 25));
            int fcRow = Math.Clamp(fc.Row, 0, Math.Max(0, totalRows - Math.Max(1, fc.SpanRows)));
            persistentCardRects.Add((fcCol, fcRow, Math.Max(1, fc.SpanCols), Math.Max(1, fc.SpanRows)));
        }

        int overflowDefaultCol = Math.Min(Math.Max(0, maxLeftCols - 1) * 5, 20);
        int overflowDefaultRow = Math.Max(0, (maxRowsPerCol - 2) * 6);
        int resolvedOverflowCol = dz.OverflowCardCol >= 0
            ? Math.Clamp(dz.OverflowCardCol, 0, Math.Max(0, totalCols - 25))
            : overflowDefaultCol;
        int resolvedOverflowRow = dz.OverflowCardRow >= 0
            ? Math.Clamp(dz.OverflowCardRow, 0, Math.Max(0, totalRows - 8))
            : overflowDefaultRow;

        static bool OverlapsAnyCard(int iconCol, int iconRow, List<(int Col, int Row, int SpanCols, int SpanRows)> rects)
        {
            foreach (var r in rects)
            {
                if (iconCol < r.Col + r.SpanCols && iconCol + 5 > r.Col &&
                    iconRow < r.Row + r.SpanRows && iconRow + 6 > r.Row)
                {
                    return true;
                }
            }
            return false;
        }

        if (_currentPage == 0)
        {
            int autoColIdx = 0;
            int autoRowIdx = 0;

            foreach (var item in heroItems)
            {
                int col, row;
                if (dz.IconGridPositions.TryGetValue(item.FullPath, out var saved) && saved.PageId == 0)
                {
                    col = Math.Clamp(saved.Col, 0, Math.Max(0, totalCols - 22));
                    row = Math.Clamp(saved.Row, 0, Math.Max(0, totalRows - 6));
                }
                else
                {
                    while (occupied.Contains((autoColIdx * 5, autoRowIdx * 6)))
                    {
                        autoRowIdx++;
                        if (autoRowIdx >= maxRowsPerCol)
                        {
                            autoRowIdx = 0;
                            autoColIdx++;
                        }
                    }
                    col = autoColIdx * 5;
                    row = autoRowIdx * 6;
                    autoRowIdx++;
                    if (autoRowIdx >= maxRowsPerCol)
                    {
                        autoRowIdx = 0;
                        autoColIdx++;
                    }
                }

                occupied.Add((col, row));
                var tile = BuildBareDesktopIconTile(item, iconSize, u, totalCols, totalRows);
                Canvas.SetLeft(tile, ColToX(col, u));
                Canvas.SetTop(tile, RowToY(row, u));
                DesktopCanvas.Children.Add(tile);
            }

            // If overflow card has no user-saved coordinates yet, anchor cleanly at the end of Page 0's hero block
            if (hasOverflow && (dz.OverflowCardCol < 0 || dz.OverflowCardRow < 0))
            {
                resolvedOverflowCol = dz.OverflowCardCol >= 0
                    ? Math.Clamp(dz.OverflowCardCol, 0, Math.Max(0, totalCols - 25))
                    : Math.Min(Math.Max(0, autoColIdx) * 5, 20);
                resolvedOverflowRow = dz.OverflowCardRow >= 0
                    ? Math.Clamp(dz.OverflowCardRow, 0, Math.Max(0, totalRows - 8))
                    : Math.Max(0, (maxRowsPerCol - 2) * 6);
            }
        }
        else
        {
            // Page 1+: clean left-aligned bare-icon browsing of overflow files, automatically avoiding persistent FileCards
            if (hasOverflow)
            {
                persistentCardRects.Add((resolvedOverflowCol, resolvedOverflowRow, 9, 9));
            }

            int skip = (_currentPage - 1) * overflowPerPage;
            var pageItems = overflowItems.Skip(skip).Take(overflowPerPage).ToList();
            int cIdx = 0, rIdx = 0;
            int maxSafeCols = Math.Max(maxLeftCols, (totalCols - 20) / 5);

            foreach (var item in pageItems)
            {
                int guard = 0;
                while (guard < maxSafeCols * maxRowsPerCol && OverlapsAnyCard(cIdx * 5, rIdx * 6, persistentCardRects))
                {
                    rIdx++;
                    if (rIdx >= maxRowsPerCol)
                    {
                        rIdx = 0;
                        cIdx++;
                    }
                    guard++;
                }

                var tile = BuildBareDesktopIconTile(item, iconSize, u, totalCols, totalRows);
                Canvas.SetLeft(tile, ColToX(Math.Clamp(cIdx * 5, 0, Math.Max(0, totalCols - 22)), u));
                Canvas.SetTop(tile, RowToY(Math.Clamp(rIdx * 6, 0, Math.Max(0, totalRows - 6)), u));
                DesktopCanvas.Children.Add(tile);
                rIdx++;
                if (rIdx >= maxRowsPerCol)
                {
                    rIdx = 0;
                    cIdx++;
                }
            }
        }

        // ===== PERSISTENT FILECARDS ACROSS ALL DESKTOP PAGES (Page 0, Page 1, ..., Page N) =====
        if (hasOverflow)
        {
            string overflowBaseTitle = string.IsNullOrWhiteSpace(dz.OverflowCardTitle) ? "桌面收纳" : dz.OverflowCardTitle.Trim();
            var autoCard = BuildFileCardVisual(
                cardId: "__overflow__",
                baseTitle: overflowBaseTitle,
                items: overflowItems,
                cardW: Math.Round(9 * u),
                cardH: Math.Round(9 * u),
                u: u,
                totalCols: totalCols,
                totalRows: totalRows,
                customConfig: null);
            Canvas.SetLeft(autoCard, ColToX(resolvedOverflowCol, u));
            Canvas.SetTop(autoCard, RowToY(resolvedOverflowRow, u));
            DesktopCanvas.Children.Add(autoCard);
        }

        foreach (var fc in customFileCards)
        {
            var cardItems = allItems.Where(i => fc.FilePaths.Contains(i.FullPath, StringComparer.OrdinalIgnoreCase)).ToList();
            string fcBaseTitle = string.IsNullOrWhiteSpace(fc.Title) ? "自定义收纳" : fc.Title.Trim();
            var cardVisual = BuildFileCardVisual(fc.Id, fcBaseTitle, cardItems, Math.Round(fc.SpanCols * u), Math.Round(fc.SpanRows * u), u, totalCols, totalRows, fc);
            Canvas.SetLeft(cardVisual, ColToX(Math.Clamp(fc.Col, 0, Math.Max(0, totalCols - 25)), u));
            Canvas.SetTop(cardVisual, RowToY(Math.Clamp(fc.Row, 0, Math.Max(0, totalRows - Math.Max(1, fc.SpanRows))), u));
            DesktopCanvas.Children.Add(cardVisual);
        }

        RenderPageIndicator();
    }

    private Border BuildBareDesktopIconTile(DesktopFileItem item, int iconSize, double u, int totalCols, int totalRows)
    {
        double slotW = Math.Round(5 * u); // 86.75 DIP
        double slotH = Math.Round(6 * u); // 104.1 DIP
        bool isSelected = string.Equals(_selectedItemPath, item.FullPath, StringComparison.OrdinalIgnoreCase);

        var tile = new Border
        {
            Width = slotW,
            Height = slotH,
            CornerRadius = new CornerRadius(8),
            Background = isSelected ? TileSelectedBg : Brushes.Transparent,
            BorderBrush = isSelected ? TileSelectedBorder : Brushes.Transparent,
            BorderThickness = new Thickness(1),
            Padding = new Thickness(6, 10, 6, 4),
            Cursor = Cursors.Hand
        };

        var stack = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center };

        // 1:1 Honor Magic 视界 Liquid Glass Squircle icon (5% built-in margin -> draw at iconSize + 4 so visible glass tile is crisp 47 DIP!)
        var iconSrc = item.Icon ?? _services.Windows.GetIconForPath(item.FullPath, 96);
        double renderIconSz = iconSize + 4;
        var iconLift = new TranslateTransform(0, 0);
        if (iconSrc != null)
        {
            var img = new Image
            {
                Source = iconSrc,
                Width = renderIconSz,
                Height = renderIconSz,
                Stretch = Stretch.Uniform,
                HorizontalAlignment = HorizontalAlignment.Center,
                RenderTransform = iconLift
            };
            RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);
            stack.Children.Add(img);
        }
        else
        {
            string effStyle = _services.IconPacks.EffectiveIconStyle;
            var fallbackIcon = new MorphIcon
            {
                IconName = item.IsDirectory ? "Folder" : "Sparkles",
                IconSize = iconSize * 0.54,
                Foreground = PrimaryText,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };

            if (effStyle == IconRenderStyles.NativeBare)
            {
                fallbackIcon.IconSize = iconSize * 0.72;
                stack.Children.Add(fallbackIcon);
            }
            else
            {
                double tileSz = Math.Round(renderIconSz * 0.90);
                bool isObsidian = effStyle == IconRenderStyles.DarkObsidian;
                var fallbackFrame = new Border
                {
                    Width = tileSz,
                    Height = tileSz,
                    CornerRadius = new CornerRadius(Math.Round(tileSz * 0.27)),
                    HorizontalAlignment = HorizontalAlignment.Center,
                    Background = isObsidian
                        ? FreezeBrush(Color.FromArgb(0xF2, 0x1D, 0x22, 0x31))
                        : FreezeBrush(Color.FromArgb(0x2F, 0x88, 0x88, 0x88)),
                    BorderBrush = FreezeBrush(Color.FromArgb(isObsidian ? (byte)0x38 : (byte)0x5A, 0xFF, 0xFF, 0xFF)),
                    BorderThickness = new Thickness(1),
                    RenderTransform = iconLift,
                    Child = fallbackIcon
                };
                stack.Children.Add(fallbackFrame);
            }
        }

        // Zero-shader dual-layer frozen-shadow label (100% crisp on both light and dark wallpapers!)
        // Default: strictly 1 line with trailing '+' if overflowing or multiline; Hover: expand full label in front.
        string labelText = string.IsNullOrWhiteSpace(item.DisplayName) ? item.Name : item.DisplayName;
        var labelTypeface = new Typeface(FontFamily, FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
        double labelDpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        double maxLabelWidth = Math.Max(20.0, slotW - 16.0);
        var formattedLabel = IconLabelFormatter.FormatForTextBlock(labelText, maxLabelWidth, labelTypeface, 12.0, labelDpi);
        string singleLineLabel = formattedLabel.DisplayText;
        bool isTruncated = formattedLabel.IsTruncated;

        var labelHost = new Grid { Margin = new Thickness(0, 3, 0, 0), MaxHeight = 18 };
        var shadowTb = new TextBlock
        {
            Text = singleLineLabel,
            FontSize = 12,
            Foreground = ShadowTextBrush,
            TextAlignment = TextAlignment.Center,
            TextWrapping = TextWrapping.NoWrap,
            TextTrimming = TextTrimming.None,
            LineHeight = 16,
            LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
            MaxHeight = 18,
            Margin = new Thickness(0, 1.2, 0, 0),
            IsHitTestVisible = false
        };
        var mainTb = new TextBlock
        {
            Text = singleLineLabel,
            FontSize = 12,
            Foreground = PrimaryText,
            TextAlignment = TextAlignment.Center,
            TextWrapping = TextWrapping.NoWrap,
            TextTrimming = TextTrimming.None,
            LineHeight = 16,
            LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
            MaxHeight = 18
        };
        labelHost.Children.Add(shadowTb);
        labelHost.Children.Add(mainTb);
        stack.Children.Add(labelHost);
        tile.Child = stack;

        bool dragging = false;
        Point dragOrigin = default;
        double startLeft = 0, startTop = 0;
        bool moved = false;
        FileCardDropTarget? hoveredTarget = null;
        bool isLabelExpanded = false;

        bool IsCurrentTileSelected() =>
            string.Equals(_selectedItemPath, item.FullPath, StringComparison.OrdinalIgnoreCase);

        void ExpandLabelForHover()
        {
            // Elevate hovered tile above neighboring bare icons, FileCards, and right-side widgets
            System.Windows.Controls.Panel.SetZIndex(tile, 900);
            if (isTruncated)
            {
                isLabelExpanded = true;
                shadowTb.Text = labelText;
                mainTb.Text = labelText;
                shadowTb.TextWrapping = TextWrapping.Wrap;
                mainTb.TextWrapping = TextWrapping.Wrap;
                shadowTb.MaxHeight = double.PositiveInfinity;
                mainTb.MaxHeight = double.PositiveInfinity;
                labelHost.MaxHeight = double.PositiveInfinity;
                tile.MinHeight = slotH;
                tile.Height = double.NaN;
                tile.Padding = new Thickness(6, 10, 6, 8);
                tile.Background = TileExpandedHoverBg;
                tile.BorderBrush = TileExpandedHoverBorderBrush;
            }
            else if (!IsCurrentTileSelected())
            {
                tile.Background = TileHoverBg;
                tile.BorderBrush = TileHoverBorderBrush;
            }
        }

        void CollapseLabelToSingleLine(bool resetZIndex)
        {
            if (isTruncated && isLabelExpanded)
            {
                isLabelExpanded = false;
                shadowTb.Text = singleLineLabel;
                mainTb.Text = singleLineLabel;
                shadowTb.TextWrapping = TextWrapping.NoWrap;
                mainTb.TextWrapping = TextWrapping.NoWrap;
                shadowTb.MaxHeight = 18;
                mainTb.MaxHeight = 18;
                labelHost.MaxHeight = 18;
                tile.Height = slotH;
                tile.MinHeight = 0;
                tile.Padding = new Thickness(6, 10, 6, 4);
            }

            bool sel = IsCurrentTileSelected();
            tile.Background = sel ? TileSelectedBg : Brushes.Transparent;
            tile.BorderBrush = sel ? TileSelectedBorder : Brushes.Transparent;
            if (resetZIndex)
            {
                System.Windows.Controls.Panel.SetZIndex(tile, 0);
            }
        }

        tile.MouseEnter += (_, _) =>
        {
            if (!dragging)
            {
                ExpandLabelForHover();
            }
            if (TaoMotion.IsMotionEnabled)
            {
                var lift = new DoubleAnimation(-2.0, TaoMotion.Duration(TaoDuration.Micro)) { EasingFunction = TaoMotion.EaseOut };
                lift.Completed += (_, _) =>
                {
                    if (!tile.IsMouseOver) return;
                    iconLift.BeginAnimation(TranslateTransform.YProperty, null);
                    iconLift.Y = -2.0;
                };
                iconLift.BeginAnimation(TranslateTransform.YProperty, lift, HandoffBehavior.SnapshotAndReplace);
            }
            else
            {
                iconLift.BeginAnimation(TranslateTransform.YProperty, null);
                iconLift.Y = -2.0;
            }
        };
        tile.MouseLeave += (_, _) =>
        {
            CollapseLabelToSingleLine(resetZIndex: !dragging);
            if (TaoMotion.IsMotionEnabled)
            {
                var back = new DoubleAnimation(0.0, TaoMotion.Duration(TaoDuration.Micro)) { EasingFunction = TaoMotion.EaseOut };
                back.Completed += (_, _) =>
                {
                    if (tile.IsMouseOver) return;
                    iconLift.BeginAnimation(TranslateTransform.YProperty, null);
                    iconLift.Y = 0.0;
                };
                iconLift.BeginAnimation(TranslateTransform.YProperty, back, HandoffBehavior.SnapshotAndReplace);
            }
            else
            {
                iconLift.BeginAnimation(TranslateTransform.YProperty, null);
                iconLift.Y = 0.0;
            }
        };

        var tileScale = new ScaleTransform(1.0, 1.0);
        tile.RenderTransformOrigin = new Point(0.5, 0.5);
        tile.RenderTransform = tileScale;

        // Click select, double-click launch, top-ZIndex drag with magnetic FileCard suction animation!
        tile.MouseLeftButtonDown += (_, e) =>
        {
            e.Handled = true;
            _selectedItemPath = item.FullPath;
            if (!isLabelExpanded)
            {
                tile.Background = TileSelectedBg;
                tile.BorderBrush = TileSelectedBorder;
            }

            if (e.ClickCount == 2)
            {
                _services.DesktopItems.OpenItem(item.FullPath);
                return;
            }

            if (!_services.Config.Current.DesktopZones.Locked)
            {
                TaoMotion.CancelSnap(tile);
                dragging = true;
                moved = false;
                hoveredTarget = null;
                dragOrigin = e.GetPosition(DesktopCanvas);
                startLeft = Canvas.GetLeft(tile);
                startTop = Canvas.GetTop(tile);
                tile.CaptureMouse();
            }
        };

        tile.MouseMove += (_, e) =>
        {
            if (!dragging) return;
            Point cur = e.GetPosition(DesktopCanvas);
            if (!moved)
            {
                if (Math.Abs(cur.X - dragOrigin.X) < 6 && Math.Abs(cur.Y - dragOrigin.Y) < 6) return;
                moved = true;
                CollapseLabelToSingleLine(resetZIndex: false);
                // Elevate dragged icon above ALL FileCards and right-side widgets (zero occlusion!)
                System.Windows.Controls.Panel.SetZIndex(tile, 10000);
                AnimateScale(tileScale, 1.10, 140);
            }

            Canvas.SetLeft(tile, Math.Clamp(startLeft + (cur.X - dragOrigin.X), MarginLeft, ColToX(Math.Max(0, totalCols - 5), u)));
            Canvas.SetTop(tile, Math.Clamp(startTop + (cur.Y - dragOrigin.Y), MarginTop, RowToY(Math.Max(0, totalRows - 6), u)));

            // Hit-test cursor against all FileCards (with 8px magnetic capture halo)
            FileCardDropTarget? hit = FindHoveredFileCard(cur);
            if (hit != hoveredTarget)
            {
                if (hoveredTarget != null) SetFileCardDropHover(hoveredTarget, false);
                hoveredTarget = hit;
                if (hoveredTarget != null)
                {
                    SetFileCardDropHover(hoveredTarget, true);
                    // Magnetic pull anticipation: icon shrinks slightly to 0.88x
                    AnimateScale(tileScale, 0.88, 130);
                }
                else
                {
                    AnimateScale(tileScale, 1.10, 130);
                }
            }
        };

        tile.MouseLeftButtonUp += (_, _) =>
        {
            if (!dragging) return;
            dragging = false;
            tile.ReleaseMouseCapture();

            if (moved && hoveredTarget != null)
            {
                var target = hoveredTarget;
                hoveredTarget = null;
                PlaySuctionIntoFileCard(tile, tileScale, target, item.FullPath);
                return;
            }

            if (hoveredTarget != null)
            {
                SetFileCardDropHover(hoveredTarget, false);
                hoveredTarget = null;
            }

            if (moved)
            {
                AnimateScale(tileScale, 1.0, 140);
                System.Windows.Controls.Panel.SetZIndex(tile, 0);
                double fromX = Canvas.GetLeft(tile);
                double fromY = Canvas.GetTop(tile);
                if (_currentPage == 0)
                {
                    // Snap smoothly to micro-grid slot on Page 0 via TranslateTransform residual -> 0 (zero Canvas reflow)
                    int snapCol = Math.Clamp((int)Math.Round((fromX - MarginLeft) / u), 0, Math.Max(0, totalCols - 5));
                    int snapRow = Math.Clamp((int)Math.Round((fromY - MarginTop) / u), 0, Math.Max(0, totalRows - 6));
                    TaoMotion.SnapCanvasElement(tile, fromX, fromY, ColToX(snapCol, u), RowToY(snapRow, u));
                    _skipSelfSnapUntilTick = Environment.TickCount64 + 500;
                    _skipSelfSnapConfigCount++;
                    _skipSelfSnapItemsCount++;
                    try
                    {
                        _services.DesktopItems.SaveIconGridPosition(item.FullPath, _currentPage, snapCol, snapRow);
                    }
                    catch (Exception ex)
                    {
                        _skipSelfSnapConfigCount = Math.Max(0, _skipSelfSnapConfigCount - 1);
                        _skipSelfSnapItemsCount = Math.Max(0, _skipSelfSnapItemsCount - 1);
                        TaoLog.Warn("Widgets", $"SaveIconGridPosition failed: {ex.Message}");
                        TaoMotion.SnapCanvasElement(tile, Canvas.GetLeft(tile), Canvas.GetTop(tile), startLeft, startTop);
                        TaoMotion.ShakeHorizontal(tile);
                    }
                }
                else
                {
                    // Smooth snap back on overflow pages when released outside a FileCard
                    TaoMotion.SnapCanvasElement(tile, fromX, fromY, startLeft, startTop);
                }
            }
        };

        tile.LostMouseCapture += (_, _) =>
        {
            if (!dragging) return;
            dragging = false;
            moved = false;
            if (hoveredTarget != null)
            {
                SetFileCardDropHover(hoveredTarget, false);
                hoveredTarget = null;
            }
            AnimateScale(tileScale, 1.0, 120);
            CollapseLabelToSingleLine(resetZIndex: true);
            Canvas.SetLeft(tile, startLeft);
            Canvas.SetTop(tile, startTop);
        };

        // Single lazy shared ContextMenu across all desktop items (zero eager control bloat!)
        _sharedFileContextMenu ??= new ContextMenu { Style = (Style)FindResource("TaoContextMenuStyle") };
        tile.ContextMenu = _sharedFileContextMenu;
        tile.ContextMenuOpening += (_, _) => PopulateFileContextMenu(_sharedFileContextMenu, item);

        return tile;
    }

    private FileCardDropTarget? FindHoveredFileCard(Point canvasPt)
    {
        foreach (var t in _fileCardTargets)
        {
            double x = Canvas.GetLeft(t.OuterBorder);
            double y = Canvas.GetTop(t.OuterBorder);
            double w = t.OuterBorder.ActualWidth > 0 ? t.OuterBorder.ActualWidth : t.OuterBorder.Width;
            double h = t.OuterBorder.ActualHeight > 0 ? t.OuterBorder.ActualHeight : t.OuterBorder.Height;
            if (canvasPt.X >= x - 8 && canvasPt.X <= x + w + 8 && canvasPt.Y >= y - 8 && canvasPt.Y <= y + h + 8)
            {
                return t;
            }
        }
        return null;
    }

    private static void SetFileCardDropHover(FileCardDropTarget target, bool hovering)
    {
        if (target.IsHovered == hovering) return;
        target.IsHovered = hovering;

        if (hovering)
        {
            AnimateScale(target.Scale, 1.05, 150);
            target.InnerGlassBorder.BorderBrush = DropTargetRimBrush;
            target.InnerGlassBorder.BorderThickness = new Thickness(1.6);
            target.InnerGlassBorder.Background = DropTargetFillBrush;
            target.FooterText.Text = "松手移入";
            target.FooterText.Foreground = DropTargetLabelBrush;
        }
        else
        {
            AnimateScale(target.Scale, 1.0, 150);
            bool isLiquid = ThemeManager.CurrentIsLiquidGlass;
            target.InnerGlassBorder.BorderBrush = FrostedNoiseHelper.GetL1RimBrush(isLiquid);
            target.InnerGlassBorder.BorderThickness = new Thickness(1);
            target.InnerGlassBorder.Background = FrostedNoiseHelper.L1CardSurfaceBrush;
            target.FooterText.Text = target.DisplayFooter;
            target.FooterText.Foreground = CardPrimaryText;
        }
    }

    private void PlaySuctionIntoFileCard(Border tile, ScaleTransform tileScale, FileCardDropTarget target, string fullPath)
    {
        tile.IsHitTestVisible = false;
        System.Windows.Controls.Panel.SetZIndex(tile, 10000);

        void CommitMove()
        {
            SetFileCardDropHover(target, false);
            if (target.CardId == "__overflow__")
                _services.DesktopItems.MoveFileToOverflowCard(fullPath);
            else
                _services.DesktopItems.AddFileToCard(fullPath, target.CardId);
        }

        if (!TaoMotion.IsMotionEnabled)
        {
            tile.Opacity = 0.0;
            CommitMove();
            return;
        }

        // Pure GPU TranslateTransform + ScaleTransform suction (zero Canvas.Left/Top layout jitter, P1-5 / R07)
        double curX = Canvas.GetLeft(tile);
        double curY = Canvas.GetTop(tile);
        double tx = Canvas.GetLeft(target.OuterBorder) + target.OuterBorder.Width * 0.5 - tile.Width * 0.5;
        double ty = Canvas.GetTop(target.OuterBorder) + target.OuterBorder.Height * 0.45 - tile.Height * 0.5;
        var moveTf = new TranslateTransform(0.0, 0.0);
        var tg = new TransformGroup();
        tg.Children.Add(tileScale);
        tg.Children.Add(moveTf);
        tile.RenderTransform = tg;

        var dur = TaoMotion.Duration(TaoDuration.Micro);
        var ease = TaoMotion.EaseIn;

        var fade = new DoubleAnimation(0.0, dur) { EasingFunction = ease };
        fade.Completed += (_, _) =>
        {
            tile.BeginAnimation(OpacityProperty, null);
            tileScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            tileScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            moveTf.BeginAnimation(TranslateTransform.XProperty, null);
            moveTf.BeginAnimation(TranslateTransform.YProperty, null);
            CommitMove();
        };

        moveTf.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(tx - curX, dur) { EasingFunction = ease });
        moveTf.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(ty - curY, dur) { EasingFunction = ease });
        tileScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.25, dur) { EasingFunction = ease });
        tileScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.25, dur) { EasingFunction = ease });
        tile.BeginAnimation(OpacityProperty, fade);
    }

    private static void AnimateScale(ScaleTransform st, double to, int ms)
    {
        if (!TaoMotion.IsMotionEnabled)
        {
            st.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            st.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            st.ScaleX = to;
            st.ScaleY = to;
            return;
        }
        var dur = TimeSpan.FromMilliseconds(ms);
        var ease = TaoMotion.EaseOut;
        var ax = new DoubleAnimation(to, dur) { EasingFunction = ease };
        var ay = new DoubleAnimation(to, dur) { EasingFunction = ease };
        ax.Completed += (_, _) =>
        {
            st.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            st.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            st.ScaleX = to;
            st.ScaleY = to;
        };
        st.BeginAnimation(ScaleTransform.ScaleXProperty, ax, HandoffBehavior.SnapshotAndReplace);
        st.BeginAnimation(ScaleTransform.ScaleYProperty, ay, HandoffBehavior.SnapshotAndReplace);
    }

    private Border BuildFileCardVisual(
        string cardId,
        string baseTitle,
        List<DesktopFileItem> items,
        double cardW,
        double cardH,
        double u,
        int totalCols,
        int totalRows,
        DesktopFileCardConfig? customConfig)
    {
        string displayFooter = $"{baseTitle} · {items.Count}";
        var content = new Grid();
        content.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        content.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        // 2x2 crisp Liquid Glass Squircle icon preview grid (zero boxy gray sub-squares!)
        var previewGrid = new UniformGrid { Columns = 2, Rows = 2, Margin = new Thickness(4, 2, 4, 4) };
        for (int i = 0; i < 4; i++)
        {
            var slot = new Grid
            {
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            if (i < items.Count)
            {
                var src = items[i].Icon ?? _services.Windows.GetIconForPath(items[i].FullPath, 96);
                if (src != null)
                {
                    var img = new Image { Source = src, Width = 42, Height = 42, Stretch = Stretch.Uniform };
                    RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);
                    slot.Children.Add(img);
                }
            }
            previewGrid.Children.Add(slot);
        }

        var footer = new TextBlock
        {
            Text = displayFooter,
            FontSize = 11.5,
            FontWeight = FontWeights.Medium,
            Foreground = CardPrimaryText,
            HorizontalAlignment = HorizontalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        };

        Grid.SetRow(previewGrid, 0);
        Grid.SetRow(footer, 1);
        content.Children.Add(previewGrid);
        content.Children.Add(footer);

        var card = CreateL1GlassCardFrame(cardW, cardH, new Thickness(8, 8, 8, 9), content);
        var cardScale = new ScaleTransform(1.0, 1.0);
        card.RenderTransformOrigin = new Point(0.5, 0.5);
        card.RenderTransform = cardScale;
        card.Cursor = Cursors.Hand;

        var innerGlass = (Border)card.Child;
        _fileCardTargets.Add(new FileCardDropTarget
        {
            CardId = cardId,
            OuterBorder = card,
            InnerGlassBorder = innerGlass,
            Scale = cardScale,
            FooterText = footer,
            BaseTitle = baseTitle,
            DisplayFooter = displayFooter
        });

        // Smooth micro-grid dragging (> 6px drag with snap preview; <= 6px click opens popover)
        int spanCols = customConfig?.SpanCols ?? 9;
        int spanRows = customConfig?.SpanRows ?? 9;
        int maxCol = _services.Config.Current.Widgets.Enabled
            ? Math.Max(0, totalCols - 20 - spanCols)
            : Math.Max(0, totalCols - spanCols);
        int maxRow = Math.Max(0, totalRows - spanRows);

        bool pointerDown = false;
        bool dragging = false;
        bool suppressOpenOnUp = false;
        Point dragOrigin = default;
        double startLeft = 0, startTop = 0;
        Border? snapPreview = null;

        card.MouseLeftButtonDown += (_, e) =>
        {
            e.Handled = true;
            if (FileCardPopup.IsOpen && _activeFileCardId == cardId)
            {
                TaoMotion.ClosePopup(FileCardPopup, FileCardPopupSurface, offsetY: 0.0);
                return;
            }
            suppressOpenOnUp = _activeFileCardId == cardId && TaoMotion.ShouldSuppressPopupReopen(FileCardPopup);
            TaoMotion.CancelSnap(card);
            pointerDown = true;
            dragging = false;
            dragOrigin = e.GetPosition(DesktopCanvas);
            startLeft = Canvas.GetLeft(card);
            startTop = Canvas.GetTop(card);
            card.CaptureMouse();
        };

        card.MouseMove += (_, e) =>
        {
            if (!pointerDown || _services.Config.Current.DesktopZones.Locked) return;
            Point cur = e.GetPosition(DesktopCanvas);
            if (!dragging)
            {
                if (Math.Abs(cur.X - dragOrigin.X) <= 6 && Math.Abs(cur.Y - dragOrigin.Y) <= 6) return;
                dragging = true;
                System.Windows.Controls.Panel.SetZIndex(card, 50);

                snapPreview = new Border
                {
                    Width = cardW,
                    Height = cardH,
                    CornerRadius = new CornerRadius(20),
                    Background = FreezeBrush(Color.FromArgb(0x22, 0x3D, 0x7F, 0xFF)),
                    BorderBrush = FreezeBrush(Color.FromArgb(0x99, 0x3D, 0x7F, 0xFF)),
                    BorderThickness = new Thickness(1.5),
                    IsHitTestVisible = false
                };
                System.Windows.Controls.Panel.SetZIndex(snapPreview, 40);
                DesktopCanvas.Children.Add(snapPreview);
            }

            double nextLeft = Math.Clamp(startLeft + (cur.X - dragOrigin.X), MarginLeft, ColToX(maxCol, u));
            double nextTop = Math.Clamp(startTop + (cur.Y - dragOrigin.Y), MarginTop, RowToY(maxRow, u));
            Canvas.SetLeft(card, nextLeft);
            Canvas.SetTop(card, nextTop);

            if (snapPreview != null)
            {
                int previewCol = Math.Clamp((int)Math.Round((nextLeft - MarginLeft) / u), 0, maxCol);
                int previewRow = Math.Clamp((int)Math.Round((nextTop - MarginTop) / u), 0, maxRow);
                Canvas.SetLeft(snapPreview, ColToX(previewCol, u));
                Canvas.SetTop(snapPreview, RowToY(previewRow, u));
            }
        };

        card.MouseLeftButtonUp += (_, e) =>
        {
            if (!pointerDown) return;
            e.Handled = true;
            // Read & clear dragging BEFORE ReleaseMouseCapture so synchronous LostMouseCapture never snaps back (GPT N01 / Claude P1-V4)
            bool wasDragging = dragging;
            pointerDown = false;
            dragging = false;
            card.ReleaseMouseCapture();

            if (snapPreview != null)
            {
                DesktopCanvas.Children.Remove(snapPreview);
                snapPreview = null;
            }
            System.Windows.Controls.Panel.SetZIndex(card, 0);

            if (wasDragging)
            {
                double fromX = Canvas.GetLeft(card);
                double fromY = Canvas.GetTop(card);
                int snapCol = Math.Clamp((int)Math.Round((fromX - MarginLeft) / u), 0, maxCol);
                int snapRow = Math.Clamp((int)Math.Round((fromY - MarginTop) / u), 0, maxRow);
                TaoMotion.SnapCanvasElement(card, fromX, fromY, ColToX(snapCol, u), RowToY(snapRow, u), fromScale: 1.02);
                // Persistent FileCards stay pinned across all pages at their unified micro-grid coordinates
                _skipSelfSnapUntilTick = Environment.TickCount64 + 500;
                _skipSelfSnapConfigCount++;
                try
                {
                    _services.DesktopItems.SaveFileCardPosition(cardId, 0, snapCol, snapRow);
                }
                catch (Exception ex)
                {
                    _skipSelfSnapConfigCount = Math.Max(0, _skipSelfSnapConfigCount - 1);
                    TaoLog.Warn("Widgets", $"SaveFileCardPosition failed: {ex.Message}");
                    TaoMotion.SnapCanvasElement(card, Canvas.GetLeft(card), Canvas.GetTop(card), startLeft, startTop);
                    TaoMotion.ShakeHorizontal(card);
                }
            }
            else
            {
                if (suppressOpenOnUp || (_activeFileCardId == cardId && TaoMotion.ShouldSuppressPopupReopen(FileCardPopup)))
                    return;
                OpenFileCardPopover(card, cardId, baseTitle, items, startRename: false);
            }
        };

        card.LostMouseCapture += (_, _) =>
        {
            if (!pointerDown && !dragging) return;
            pointerDown = false;
            if (snapPreview != null)
            {
                DesktopCanvas.Children.Remove(snapPreview);
                snapPreview = null;
            }
            System.Windows.Controls.Panel.SetZIndex(card, 0);
            if (dragging)
            {
                dragging = false;
                Canvas.SetLeft(card, startLeft);
                Canvas.SetTop(card, startTop);
            }
        };

        var menu = new ContextMenu { Style = (Style)FindResource("TaoContextMenuStyle") };
        var st = (Style)FindResource("TaoMenuItemStyle");
        var dangerSt = (Style)FindResource("TaoDangerMenuItemStyle");

        var openMi = new MenuItem { Header = "展开收纳列表", Style = st };
        openMi.Click += (_, _) => OpenFileCardPopover(card, cardId, baseTitle, items, startRename: false);
        menu.Items.Add(openMi);

        var renameCardMi = new MenuItem { Header = "重命名收纳卡", Style = st };
        renameCardMi.Click += (_, _) => OpenFileCardPopover(card, cardId, baseTitle, items, startRename: true);
        menu.Items.Add(renameCardMi);

        if (customConfig != null)
        {
            var del = new MenuItem { Header = "解散收纳卡", Style = dangerSt };
            if (items.Count == 0)
            {
                del.Click += (_, _) => _services.DesktopItems.RemoveFileCard(customConfig.Id);
            }
            else
            {
                TaoMotion.BindMenuItemConfirm(del, "解散收纳卡", "再点解散（文件回桌面）",
                    () => _services.DesktopItems.RemoveFileCard(customConfig.Id));
            }
            menu.Items.Add(del);
        }
        else
        {
            var resetPos = new MenuItem { Header = "重置桌面收纳默认位置", Style = st };
            resetPos.Click += (_, _) => _services.DesktopItems.SaveFileCardPosition("__overflow__", 0, -1, -1);
            menu.Items.Add(resetPos);
        }
        card.ContextMenu = menu;

        return card;
    }

    private void OpenFileCardPopover(UIElement anchor, string cardId, string baseTitle, List<DesktopFileItem> items, bool startRename)
    {
        if (!startRename && TaoMotion.ShouldSuppressPopupReopen(FileCardPopup) && string.Equals(_activeFileCardId, cardId, StringComparison.Ordinal))
            return;

        _activeFileCardId = cardId;
        _activeFileCardBaseTitle = baseTitle;
        _activeFileCardItems = new List<DesktopFileItem>(items);
        _fileCardFilterCategory = null;

        FileCardRenameBox.Visibility = Visibility.Collapsed;
        FileCardPopupTitle.Visibility = Visibility.Visible;
        FileCardEditTitleBtn.Visibility = Visibility.Visible;
        FileCardPopupTitle.Text = $"{baseTitle} · {items.Count}";
        FileCardSearchBox.Text = string.Empty;

        BuildFileCardFilterPills();
        RenderFileCardPopupItems();

        FileCardPopup.PlacementTarget = anchor;
        FileCardPopup.HorizontalOffset = -14;
        FileCardPopup.VerticalOffset = -14;
        TaoMotion.OpenPopup(FileCardPopup, FileCardPopupSurface, offsetY: 0.0, origin: new Point(0.5, 0.5));

        if (startRename)
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Input, BeginFileCardInlineRename);
        }
    }

    private void BeginFileCardInlineRename()
    {
        FileCardPopupTitle.Visibility = Visibility.Collapsed;
        FileCardEditTitleBtn.Visibility = Visibility.Collapsed;
        FileCardRenameBox.Text = _activeFileCardBaseTitle;
        FileCardRenameBox.Visibility = Visibility.Visible;
        FileCardRenameBox.Focus();
        FileCardRenameBox.SelectAll();
    }

    private void CommitFileCardInlineRename(bool cancel = false)
    {
        if (FileCardRenameBox.Visibility != Visibility.Visible) return;
        string entered = FileCardRenameBox.Text.Trim();
        FileCardRenameBox.Visibility = Visibility.Collapsed;
        FileCardPopupTitle.Visibility = Visibility.Visible;
        FileCardEditTitleBtn.Visibility = Visibility.Visible;

        if (!cancel && !string.IsNullOrEmpty(entered) && !string.Equals(entered, _activeFileCardBaseTitle, StringComparison.Ordinal))
        {
            _activeFileCardBaseTitle = entered;
            FileCardPopupTitle.Text = $"{entered} · {_activeFileCardItems.Count}";
            _services.DesktopItems.RenameFileCard(_activeFileCardId, entered);
        }
    }

    private void FileCardPopupTitle_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2)
        {
            e.Handled = true;
            BeginFileCardInlineRename();
        }
    }

    private void FileCardEditTitleBtn_Click(object sender, RoutedEventArgs e) => BeginFileCardInlineRename();

    private void FileCardRenameBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            CommitFileCardInlineRename(cancel: false);
        }
        else if (e.Key == Key.Escape)
        {
            e.Handled = true;
            CommitFileCardInlineRename(cancel: true);
        }
    }

    private void FileCardRenameBox_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        CommitFileCardInlineRename(cancel: false);
    }

    private void BuildFileCardFilterPills()
    {
        FileCardFilterRow.Children.Clear();
        (string label, DesktopItemCategory? cat)[] filters =
        {
            ("全部", null),
            ("应用", DesktopItemCategory.App),
            ("文档", DesktopItemCategory.Document),
            ("文件夹", DesktopItemCategory.Folder)
        };

        foreach (var (label, cat) in filters)
        {
            bool active = _fileCardFilterCategory == cat;
            var btn = new Button
            {
                Content = label,
                Style = (Style)FindResource(active ? "TaoPrimaryButtonStyle" : "TaoGlassButtonStyle"),
                Padding = new Thickness(9, 2, 9, 2),
                Margin = new Thickness(0, 0, 5, 0),
                FontSize = 11
            };
            btn.Click += (_, _) =>
            {
                _fileCardFilterCategory = cat;
                BuildFileCardFilterPills();
                RenderFileCardPopupItems();
            };
            FileCardFilterRow.Children.Add(btn);
        }
    }

    private void RenderFileCardPopupItems()
    {
        FileCardHoverLabelPopup.IsOpen = false;
        FileCardItemsPanel.Children.Clear();
        string q = FileCardSearchBox.Text.Trim();

        var filtered = _activeFileCardItems.Where(i =>
            (!_fileCardFilterCategory.HasValue || i.Category == _fileCardFilterCategory.Value) &&
            (string.IsNullOrEmpty(q) ||
             i.DisplayName.Contains(q, StringComparison.OrdinalIgnoreCase) ||
             i.Name.Contains(q, StringComparison.OrdinalIgnoreCase)));

        var popupTypeface = new Typeface(FontFamily, FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
        double popupDpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;

        foreach (var item in filtered)
        {
            var f = item;
            var cell = new Border
            {
                Width = 62,
                Padding = new Thickness(4, 6, 4, 4),
                Margin = new Thickness(2),
                CornerRadius = new CornerRadius(8),
                Background = Brushes.Transparent,
                Cursor = Cursors.Hand
            };
            var sp = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center };
            var src = f.Icon ?? _services.Windows.GetIconForPath(f.FullPath, 64);
            if (src != null)
            {
                var img = new Image { Source = src, Width = 34, Height = 34, Stretch = Stretch.Uniform };
                RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);
                sp.Children.Add(img);
            }
            string fullLabel = string.IsNullOrWhiteSpace(f.DisplayName) ? f.Name : f.DisplayName;
            var formatted = IconLabelFormatter.FormatForTextBlock(fullLabel, 52.0, popupTypeface, 10.5, popupDpi);
            sp.Children.Add(new TextBlock
            {
                Text = formatted.DisplayText,
                FontSize = 10.5,
                Foreground = PrimaryText,
                TextAlignment = TextAlignment.Center,
                TextWrapping = TextWrapping.NoWrap,
                TextTrimming = TextTrimming.None,
                MaxHeight = 16,
                Margin = new Thickness(0, 4, 0, 0)
            });
            cell.Child = sp;
            cell.MouseEnter += (_, _) =>
            {
                cell.Background = TileHoverBg;
                if (formatted.IsTruncated)
                {
                    FileCardHoverLabelText.Text = fullLabel;
                    FileCardHoverLabelPopup.PlacementTarget = cell;
                    FileCardHoverLabelPopup.IsOpen = true;
                }
            };
            cell.MouseLeave += (_, _) =>
            {
                cell.Background = Brushes.Transparent;
                if (ReferenceEquals(FileCardHoverLabelPopup.PlacementTarget, cell))
                {
                    FileCardHoverLabelPopup.IsOpen = false;
                }
            };
            cell.MouseLeftButtonUp += (_, e) =>
            {
                e.Handled = true;
                FileCardHoverLabelPopup.IsOpen = false;
                TaoMotion.ClosePopup(FileCardPopup, FileCardPopupSurface, offsetY: 0.0);
                _services.DesktopItems.OpenItem(f.FullPath);
            };

            // ContextMenu inside expanded FileCard popover: Open / Move back to Desktop / Reveal
            var popMenu = new ContextMenu { Style = (Style)FindResource("TaoContextMenuStyle") };
            var itemSt = (Style)FindResource("TaoMenuItemStyle");
            var openItem = new MenuItem { Header = "打开", Style = itemSt };
            openItem.Click += (_, _) =>
            {
                FileCardHoverLabelPopup.IsOpen = false;
                TaoMotion.ClosePopup(FileCardPopup, FileCardPopupSurface, offsetY: 0.0);
                _services.DesktopItems.OpenItem(f.FullPath);
            };
            popMenu.Items.Add(openItem);

            var moveOutItem = new MenuItem { Header = "移回桌面", Style = itemSt };
            moveOutItem.Click += (_, _) =>
            {
                if (_activeFileCardId == "__overflow__")
                    _services.DesktopItems.RemoveFileFromOverflowCard(f.FullPath);
                else
                    _services.DesktopItems.RemoveFileFromCard(f.FullPath, _activeFileCardId);

                _activeFileCardItems.RemoveAll(x => string.Equals(x.FullPath, f.FullPath, StringComparison.OrdinalIgnoreCase));
                FileCardPopupTitle.Text = $"{_activeFileCardBaseTitle} · {_activeFileCardItems.Count}";
                RenderFileCardPopupItems();
            };
            popMenu.Items.Add(moveOutItem);

            var revealItem = new MenuItem { Header = "打开文件所在位置", Style = itemSt };
            revealItem.Click += (_, _) => _services.DesktopItems.RevealInExplorer(f.FullPath);
            popMenu.Items.Add(revealItem);

            cell.ContextMenu = popMenu;
            FileCardItemsPanel.Children.Add(cell);
        }
    }

    private void FileCardSearchBox_TextChanged(object sender, TextChangedEventArgs e) => RenderFileCardPopupItems();
    private void FileCardPopupClose_Click(object sender, RoutedEventArgs e)
    {
        FileCardHoverLabelPopup.IsOpen = false;
        TaoMotion.ClosePopup(FileCardPopup, FileCardPopupSurface, offsetY: 0.0);
    }
    private void FileCardPopup_Closed(object? sender, EventArgs e) => FileCardHoverLabelPopup.IsOpen = false;

    private void RenderPageIndicator()
    {
        if (_totalPages <= 1)
        {
            PageIndicatorHost.Visibility = Visibility.Collapsed;
            PageIndicatorPanel.Children.Clear();
            _lastRenderedPageCount = 0;
            _hasPageIndicatorPillPos = false;
            return;
        }

        PageIndicatorHost.Visibility = Visibility.Visible;
        if (_lastRenderedPageCount != _totalPages || PageIndicatorPanel.Children.Count != _totalPages)
        {
            PageIndicatorPanel.Children.Clear();
            for (int p = 0; p < _totalPages; p++)
            {
                int pageIndex = p;
                var slot = new Border
                {
                    Width = 18,
                    Height = 14,
                    Background = Brushes.Transparent,
                    Margin = new Thickness(2, 0, 2, 0),
                    Cursor = Cursors.Hand,
                    ToolTip = $"第 {pageIndex + 1} 页",
                    Child = new Border
                    {
                        Width = 6,
                        Height = 6,
                        CornerRadius = new CornerRadius(3),
                        Background = PageInactiveDot,
                        HorizontalAlignment = HorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center
                    }
                };
                slot.MouseLeftButtonUp += (_, e) =>
                {
                    e.Handled = true;
                    if (_currentPage != pageIndex)
                    {
                        NavigateToDesktopPage(pageIndex);
                    }
                };
                PageIndicatorPanel.Children.Add(slot);
            }
            _lastRenderedPageCount = _totalPages;
            _hasPageIndicatorPillPos = false;
        }

        double targetX = 2.0 + _currentPage * 22.0;
        int pillToken = ++_pagePillToken;
        if (!_hasPageIndicatorPillPos || !TaoMotion.IsMotionEnabled)
        {
            PageIndicatorPillTx.BeginAnimation(TranslateTransform.XProperty, null);
            PageIndicatorPillTx.X = targetX;
            _hasPageIndicatorPillPos = true;
        }
        else
        {
            var slide = new DoubleAnimation(targetX, TaoMotion.Duration(TaoDuration.Fluid))
            {
                EasingFunction = TaoMotion.SpringSoft
            };
            slide.Completed += (_, _) =>
            {
                if (_pagePillToken != pillToken) return;
                PageIndicatorPillTx.BeginAnimation(TranslateTransform.XProperty, null);
                PageIndicatorPillTx.X = targetX;
            };
            PageIndicatorPillTx.BeginAnimation(TranslateTransform.XProperty, slide, HandoffBehavior.SnapshotAndReplace);
        }
    }

    // ==================== RIGHT AREA: 1:1 ORIGINAL MAGIC 视界 WIDGET CARDS ====================

    private Border CreateL1GlassCardFrame(double width, double height, Thickness padding, UIElement child)
    {
        var cfg = _services.Config.Current;
        bool isLiquid = ThemeManager.IsLiquidGlass(cfg);

        var grid = new Grid();
        var bodyHost = new Border { Padding = padding, Child = child };
        grid.Children.Add(bodyHost);

        if (isLiquid)
        {
            // Glissé Liquid Glass: optical diagonal specular rim + chromatic bevel dispersion + crystal dome sheen
            var glisseOverlay = new GlisseRimOverlay
            {
                CornerRadius = 24,
                Exponent = 2.8,
                Shine = 0.48,
                Dispersion = 0.65,
                EdgeAlpha = 0.22,
                DrawTopDomeSheen = true,
                IsHitTestVisible = false
            };
            grid.Children.Add(glisseOverlay);
        }
        else
        {
            // MagicTheme: parabolic specular top highlight
            var topSpecular = new Border
            {
                Height = 1,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(20, 0, 20, 0),
                Background = FrostedNoiseHelper.GetSpecularTopRimBrush(false),
                IsHitTestVisible = false
            };
            grid.Children.Add(topSpecular);
        }

        var inner = new Border
        {
            CornerRadius = new CornerRadius(24),
            Background = FrostedNoiseHelper.GetL1CardSurfaceBrush(isLiquid, cfg.General.GlassOpacity),
            BorderBrush = FrostedNoiseHelper.GetL1RimBrush(isLiquid),
            BorderThickness = new Thickness(1),
            Child = grid
        };

        // Zero-shader subtle outer dark halo
        return new Border
        {
            Width = width,
            Height = height,
            CornerRadius = new CornerRadius(25),
            BorderBrush = FrostedNoiseHelper.GetL1OuterDepthBrush(isLiquid),
            BorderThickness = new Thickness(1),
            Child = inner
        };
    }

    private Border BuildV2WidgetCard(
        DesktopCardConfig card,
        TaoViewConfig cfg,
        double cardW,
        double cardH,
        double u,
        int totalCols,
        int totalRows)
    {
        UIElement content;
        Thickness padding = new(14);

        switch (card.Type)
        {
            case WidgetCardType.WeatherClock:
            case WidgetCardType.ClockCalendar:
            case WidgetCardType.Weather:
                padding = new Thickness(16, 14, 16, 13);
                content = BuildWeatherClockWideCard();
                break;

            case WidgetCardType.CpuGpu:
            case WidgetCardType.SystemMonitor:
                padding = new Thickness(13, 12, 13, 12);
                content = BuildCpuGpuSquareCard();
                break;

            case WidgetCardType.RamSsd:
                padding = new Thickness(12, 11, 12, 11);
                content = BuildRamSsdSquareCard();
                break;

            case WidgetCardType.MonthCalendar:
                padding = new Thickness(13, 11, 13, 10);
                content = BuildMonthCalendarSquareCard();
                break;

            case WidgetCardType.FluidOrb:
                padding = new Thickness(0);
                content = BuildFluidOrbSquareCard(cfg.General.FluidOrbPalette, cfg.General.CustomPaletteSpec);
                break;

            case WidgetCardType.PhotoAlbum:
                padding = new Thickness(0);
                content = BuildPhotoAlbumWideCard(card);
                break;

            case WidgetCardType.QuickNotes:
            case WidgetCardType.QuickLaunch:
                padding = new Thickness(14, 11, 14, 12);
                content = BuildQuickNotesWideCard();
                break;

            case WidgetCardType.HerdrQuota:
                padding = new Thickness(12, 11, 12, 10);
                content = BuildHerdrQuotaWideCard();
                break;

            case WidgetCardType.NativeAiQuota:
                padding = new Thickness(12, 11, 12, 10);
                content = BuildNativeAiQuotaWideCard();
                break;

            case WidgetCardType.HerdrAgents:
                padding = new Thickness(10, 7, 10, 6);
                content = BuildHerdrAgentsWideCard(cardW, cardH);
                break;

            case WidgetCardType.CodingTokens:
                padding = new Thickness(14, 11, 14, 11);
                content = BuildCodingTokensWideCard();
                break;

            case WidgetCardType.MagicCreator:
                padding = new Thickness(13, 10, 13, 10);
                content = BuildMagicCreatorWideCard();
                break;

            case WidgetCardType.MagicWidget:
                padding = new Thickness(12, 10, 12, 10);
                if (Guid.TryParse(card.MagicWidgetId, out var magicId))
                {
                    var magicHost = new MagicCardHost(_services.MagicWidgets, magicId, isPreview: false);
                    _activeMagicHosts.Add(magicHost);
                    _ = magicHost.AttachInstalledAsync(magicId);
                    content = magicHost;
                }
                else
                {
                    content = new TextBlock { Text = "无效魔法组件", FontSize = 11.5, Foreground = MutedText, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
                }
                break;

            default:
                content = new TextBlock { Text = card.Id, Foreground = PrimaryText };
                break;
        }

        var frame = CreateL1GlassCardFrame(cardW, cardH, padding, content);
        if (card.Type is WidgetCardType.WeatherClock or WidgetCardType.ClockCalendar or WidgetCardType.Weather)
        {
            _weatherCardRoot = frame;
        }
        else if (card.Type == WidgetCardType.HerdrQuota)
        {
            _herdrQuotaCardFrame = frame;
        }
        else if (card.Type == WidgetCardType.HerdrAgents)
        {
            _herdrAgentsCardFrame = frame;
        }
        else if (card.Type == WidgetCardType.CodingTokens)
        {
            _codingTokensCardFrame = frame;
        }
        else if (card.Type == WidgetCardType.MagicCreator)
        {
            _magicCreatorCardFrame = frame;
            WireMagicCreatorDropTarget(frame);
            if (frame.Child is Border innerBorder && innerBorder.Child is Grid innerGrid)
            {
                _magicCreatorGlowBorder = new Border
                {
                    CornerRadius = new CornerRadius(19),
                    BorderBrush = AccentBlue,
                    BorderThickness = new Thickness(1.8),
                    IsHitTestVisible = false,
                    Opacity = 0,
                    Visibility = Visibility.Collapsed
                };
                innerGrid.Children.Add(_magicCreatorGlowBorder);
                if (_isMagicCreatorCasting) StartCreatorGlowPulse();
            }
        }

        AttachCardMicroGridDragging(frame, card, u, totalCols, totalRows);
        frame.ContextMenu = BuildCardContextMenu(card);
        return frame;
    }

    // ---------- Card 1: 17x8 (295x139 DIP) Weather + Big Clock Composite Wide Card ----------
    private UIElement BuildWeatherClockWideCard()
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        // Left column: City (inline editable!) at top + 34px tabular clock + 16px date / 14px weekday at bottom
        var leftGrid = new Grid();
        leftGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        leftGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        leftGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var cityRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
            Background = Brushes.Transparent,
            Cursor = Cursors.Hand,
            ToolTip = "点击修改天气城市（留空自动定位）"
        };
        cityRow.Children.Add(new MorphIcon { IconName = "MapPin", IconSize = 13, Foreground = SecondaryText, Margin = new Thickness(0, 0, 5, 0) });
        _weatherCityText = new TextBlock
        {
            Text = "定位中...",
            FontSize = 12,
            FontWeight = FontWeights.Medium,
            Foreground = FreezeBrush(Color.FromArgb(0xCC, 0xFF, 0xFF, 0xFF)),
            MaxWidth = 175,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center
        };
        cityRow.Children.Add(_weatherCityText);
        cityRow.MouseLeftButtonUp += (_, e) =>
        {
            e.Handled = true;
            BeginInlineCityEdit(cityRow);
        };
        Grid.SetRow(cityRow, 0);
        leftGrid.Children.Add(cityRow);

        // Big 34px SemiBold tabular clock + date & weekday below
        var clockBottom = new StackPanel { VerticalAlignment = VerticalAlignment.Bottom };
        _clockTimeText = new TextBlock
        {
            Text = DateTime.Now.ToString("HH:mm"),
            FontSize = 34,
            FontWeight = FontWeights.SemiBold,
            Foreground = CardPrimaryText,
            LineHeight = 36
        };
        Typography.SetNumeralAlignment(_clockTimeText, FontNumeralAlignment.Tabular);

        var dateLine = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(1, 4, 0, 0) };
        _clockDateText = new TextBlock
        {
            Text = DateTime.Now.ToString("MM/dd"),
            FontSize = 16,
            FontWeight = FontWeights.Medium,
            Foreground = FreezeBrush(Color.FromArgb(0xCC, 0xFF, 0xFF, 0xFF)),
            VerticalAlignment = VerticalAlignment.Bottom
        };
        Typography.SetNumeralAlignment(_clockDateText, FontNumeralAlignment.Tabular);
        _clockWeekText = new TextBlock
        {
            Text = LunarCalendarHelper.GetWeekdayChinese(DateTime.Now),
            FontSize = 14,
            Foreground = FreezeBrush(Color.FromArgb(0xB3, 0xFF, 0xFF, 0xFF)),
            Margin = new Thickness(7, 0, 0, 1),
            VerticalAlignment = VerticalAlignment.Bottom
        };
        dateLine.Children.Add(_clockDateText);
        dateLine.Children.Add(_clockWeekText);

        clockBottom.Children.Add(_clockTimeText);
        clockBottom.Children.Add(dateLine);
        Grid.SetRow(clockBottom, 2);
        leftGrid.Children.Add(clockBottom);

        // Right column: 52x52 translucent layered weather art + 20px SemiBold temp & Chinese condition
        var rightGrid = new Grid { HorizontalAlignment = HorizontalAlignment.Right };
        rightGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        rightGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        _weatherArtHost = new Grid
        {
            Width = 54,
            Height = 54,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 2, 0, 0)
        };
        RenderLayeredWeatherIllustration(_weatherArtHost, "Sun");
        Grid.SetRow(_weatherArtHost, 0);
        rightGrid.Children.Add(_weatherArtHost);

        _weatherTempText = new TextBlock
        {
            Text = "--°",
            FontSize = 19,
            FontWeight = FontWeights.SemiBold,
            Foreground = PrimaryText,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Bottom
        };
        Typography.SetNumeralAlignment(_weatherTempText, FontNumeralAlignment.Tabular);
        Grid.SetRow(_weatherTempText, 1);
        rightGrid.Children.Add(_weatherTempText);

        Grid.SetColumn(leftGrid, 0);
        Grid.SetColumn(rightGrid, 1);
        grid.Children.Add(leftGrid);
        grid.Children.Add(rightGrid);
        return grid;
    }

    private void BeginInlineCityEdit(StackPanel cityRow)
    {
        if (_weatherCityText == null) return;
        var tb = new TextBox
        {
            Text = TaoMotion.ToWeatherCityDisplayText(_services.Config.Current.Widgets.WeatherCity),
            Style = (Style)FindResource("TaoGlassTextBoxStyle"),
            Width = 108,
            Height = 24,
            Padding = new Thickness(6, 1, 6, 1),
            FontSize = 11.5,
            ToolTip = "留空回车自动定位"
        };

        void Commit()
        {
            string val = TaoMotion.NormalizeWeatherCityForConfig(tb.Text);
            cityRow.Children.Remove(tb);
            _weatherCityText.Visibility = Visibility.Visible;
            _services.Config.Update(c => c.Widgets.WeatherCity = val);
            _ = RefreshWeatherAsync(force: true);
        }

        tb.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter) { e.Handled = true; Commit(); }
            else if (e.Key == Key.Escape)
            {
                e.Handled = true;
                cityRow.Children.Remove(tb);
                _weatherCityText.Visibility = Visibility.Visible;
            }
        };
        tb.LostKeyboardFocus += (_, _) =>
        {
            if (cityRow.Children.Contains(tb)) Commit();
        };

        _weatherCityText.Visibility = Visibility.Collapsed;
        cityRow.Children.Add(tb);
        tb.Focus();
        tb.SelectAll();
    }

    private static void RenderLayeredWeatherIllustration(Grid host, string weatherKind)
    {
        host.Children.Clear();
        string k = (weatherKind ?? "Sun").ToLowerInvariant();

        if (k is "sun" or "clear")
        {
            var glow = new Ellipse
            {
                Width = 46, Height = 46,
                Fill = new RadialGradientBrush(Color.FromArgb(0x99, 0xFF, 0xC8, 0x57), Color.FromArgb(0x00, 0xFF, 0xC8, 0x57))
            };
            var core = new Ellipse
            {
                Width = 28, Height = 28,
                Fill = new LinearGradientBrush(Color.FromRgb(0xFF, 0xE1, 0x7D), Color.FromRgb(0xFF, 0xA8, 0x36), 45)
            };
            host.Children.Add(glow);
            host.Children.Add(core);
        }
        else if (k is "cloudsun" or "partlycloudy")
        {
            var sun = new Ellipse
            {
                Width = 22, Height = 22,
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(0, 6, 6, 0),
                Fill = new LinearGradientBrush(Color.FromRgb(0xFF, 0xDF, 0x73), Color.FromRgb(0xFF, 0xA4, 0x38), 45)
            };
            var cloud = new MorphIcon
            {
                IconName = "Cloud",
                IconSize = 36,
                StrokeThickness = 1.7,
                Foreground = FreezeBrush(Color.FromArgb(0xE8, 0xE6, 0xF0, 0xFF)),
                VerticalAlignment = VerticalAlignment.Bottom,
                HorizontalAlignment = HorizontalAlignment.Left,
                Margin = new Thickness(4, 0, 0, 2)
            };
            host.Children.Add(sun);
            host.Children.Add(cloud);
        }
        else if (k is "rain" or "thunder")
        {
            var glow = new Ellipse
            {
                Width = 42, Height = 42,
                Fill = new RadialGradientBrush(Color.FromArgb(0x55, 0x3D, 0x7F, 0xFF), Color.FromArgb(0x00, 0x3D, 0x7F, 0xFF))
            };
            var rain = new MorphIcon
            {
                IconName = "CloudRain",
                IconSize = 38,
                StrokeThickness = 1.65,
                Foreground = FreezeBrush(Color.FromRgb(0x96, 0xC8, 0xFF))
            };
            host.Children.Add(glow);
            host.Children.Add(rain);
        }
        else if (k is "snow")
        {
            host.Children.Add(new MorphIcon
            {
                IconName = "Snowflake",
                IconSize = 36,
                StrokeThickness = 1.65,
                Foreground = FreezeBrush(Color.FromRgb(0xDF, 0xEE, 0xFF))
            });
        }
        else
        {
            host.Children.Add(new MorphIcon
            {
                IconName = "Cloud",
                IconSize = 38,
                StrokeThickness = 1.65,
                Foreground = FreezeBrush(Color.FromArgb(0xDD, 0xD8, 0xE4, 0xF5))
            });
        }
    }

    // ---------- Card 2: 8x8 (139x139 DIP) CPU / GPU High-Density Square Card ----------
    private UIElement BuildCpuGpuSquareCard()
    {
        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        // Upper: CPU
        var cpuStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        var cpuHeader = new DockPanel();
        var taskMgrLaunch = new Border
        {
            Background = Brushes.Transparent,
            Padding = new Thickness(4, 1, 0, 1),
            Cursor = Cursors.Hand,
            ToolTip = "打开任务管理器（已启用 Argus 时优先启动 Argus）",
            Child = new MorphIcon { IconName = "ExternalLink", IconSize = 11, Foreground = MutedText }
        };
        taskMgrLaunch.MouseLeftButtonUp += (_, e) =>
        {
            e.Handled = true;
            _services.SystemMonitor.OpenSystemControl("taskmgr");
        };
        DockPanel.SetDock(taskMgrLaunch, Dock.Right);
        cpuHeader.Children.Add(taskMgrLaunch);
        cpuHeader.Children.Add(new TextBlock { Text = "CPU", FontSize = 12.5, FontWeight = FontWeights.SemiBold, Foreground = PrimaryText });
        cpuStack.Children.Add(cpuHeader);

        var cpuRow1 = new DockPanel { Margin = new Thickness(0, 3, 0, 0) };
        _cpuPctText = new TextBlock { Text = "0%", FontSize = 13.5, FontWeight = FontWeights.SemiBold, Foreground = PrimaryText };
        Typography.SetNumeralAlignment(_cpuPctText, FontNumeralAlignment.Tabular);
        DockPanel.SetDock(_cpuPctText, Dock.Right);
        cpuRow1.Children.Add(_cpuPctText);
        var cpuLbl1 = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        cpuLbl1.Children.Add(new MorphIcon { IconName = "Gauge", IconSize = 12, Foreground = MutedText, Margin = new Thickness(0, 0, 4, 0) });
        cpuLbl1.Children.Add(new TextBlock { Text = "使用率", FontSize = 11, Foreground = SecondaryText });
        cpuRow1.Children.Add(cpuLbl1);
        cpuStack.Children.Add(cpuRow1);

        var cpuRow2 = new DockPanel { Margin = new Thickness(0, 2, 0, 0) };
        _cpuSubText = new TextBlock { Text = "0 进程", FontSize = 11, Foreground = MutedText };
        Typography.SetNumeralAlignment(_cpuSubText, FontNumeralAlignment.Tabular);
        DockPanel.SetDock(_cpuSubText, Dock.Right);
        cpuRow2.Children.Add(_cpuSubText);
        var cpuLbl2 = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        cpuLbl2.Children.Add(new MorphIcon { IconName = "Cpu", IconSize = 12, Foreground = MutedText, Margin = new Thickness(0, 0, 4, 0) });
        cpuLbl2.Children.Add(new TextBlock { Text = "活跃", FontSize = 10.5, Foreground = MutedText });
        cpuRow2.Children.Add(cpuLbl2);
        cpuStack.Children.Add(cpuRow2);

        Grid.SetRow(cpuStack, 0);
        root.Children.Add(cpuStack);

        var sep = new Border { Height = 1, Background = SubtleDivider, Margin = new Thickness(0, 4, 0, 4) };
        Grid.SetRow(sep, 1);
        root.Children.Add(sep);

        // Lower: GPU
        var gpuStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        gpuStack.Children.Add(new TextBlock { Text = "GPU", FontSize = 12.5, FontWeight = FontWeights.SemiBold, Foreground = PrimaryText });

        var gpuRow1 = new DockPanel { Margin = new Thickness(0, 3, 0, 0) };
        _gpuPctText = new TextBlock { Text = "0%", FontSize = 13.5, FontWeight = FontWeights.SemiBold, Foreground = PrimaryText };
        Typography.SetNumeralAlignment(_gpuPctText, FontNumeralAlignment.Tabular);
        DockPanel.SetDock(_gpuPctText, Dock.Right);
        gpuRow1.Children.Add(_gpuPctText);
        var gpuLbl1 = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        gpuLbl1.Children.Add(new MorphIcon { IconName = "Gauge", IconSize = 12, Foreground = MutedText, Margin = new Thickness(0, 0, 4, 0) });
        gpuLbl1.Children.Add(new TextBlock { Text = "使用率", FontSize = 11, Foreground = SecondaryText });
        gpuRow1.Children.Add(gpuLbl1);
        gpuStack.Children.Add(gpuRow1);

        var gpuRow2 = new DockPanel { Margin = new Thickness(0, 2, 0, 0) };
        _gpuSubText = new TextBlock { Text = "0 线程", FontSize = 11, Foreground = MutedText };
        Typography.SetNumeralAlignment(_gpuSubText, FontNumeralAlignment.Tabular);
        DockPanel.SetDock(_gpuSubText, Dock.Right);
        gpuRow2.Children.Add(_gpuSubText);
        gpuRow2.Children.Add(new TextBlock { Text = "系统线程", FontSize = 10.5, Foreground = MutedText });
        gpuStack.Children.Add(gpuRow2);

        Grid.SetRow(gpuStack, 2);
        root.Children.Add(gpuStack);

        return root;
    }

    // ---------- Card 3: 8x8 (139x139 DIP) RAM / SSD Dual-Ring + Boost/Clean Square Card ----------
    private UIElement BuildRamSsdSquareCard()
    {
        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        // Top: RAM + 42px Ring
        var ramGrid = new Grid();
        ramGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        ramGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var ramLeft = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        ramLeft.Children.Add(new TextBlock { Text = "RAM", FontSize = 12, FontWeight = FontWeights.SemiBold, Foreground = PrimaryText });
        var ramCap = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 1, 0, 2) };
        _ramUsedText = new TextBlock { Text = "0G", FontSize = 11, FontWeight = FontWeights.SemiBold, Foreground = PrimaryText };
        Typography.SetNumeralAlignment(_ramUsedText, FontNumeralAlignment.Tabular);
        _ramTotalText = new TextBlock { Text = "/0G", FontSize = 10.5, Foreground = MutedText };
        Typography.SetNumeralAlignment(_ramTotalText, FontNumeralAlignment.Tabular);
        ramCap.Children.Add(_ramUsedText);
        ramCap.Children.Add(_ramTotalText);
        ramLeft.Children.Add(ramCap);

        _ramActionText = new TextBlock
        {
            Text = _isOptimizingRam ? "加速中…" : "右键加速",
            FontSize = 11,
            Foreground = SecondaryText,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        ramLeft.Children.Add(_ramActionText);

        var ramRingBox = new Grid { Width = 42, Height = 42, VerticalAlignment = VerticalAlignment.Center };
        _ramRing = new RingProgressControl { Width = 42, Height = 42, StrokeThickness = 4.2, AccentBrush = AccentBlue };
        _ramRingText = new TextBlock { Text = "0%", FontSize = 10, FontWeight = FontWeights.SemiBold, Foreground = PrimaryText, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        Typography.SetNumeralAlignment(_ramRingText, FontNumeralAlignment.Tabular);
        ramRingBox.Children.Add(_ramRing);
        ramRingBox.Children.Add(_ramRingText);

        Grid.SetColumn(ramLeft, 0);
        Grid.SetColumn(ramRingBox, 1);
        ramGrid.Children.Add(ramLeft);
        ramGrid.Children.Add(ramRingBox);
        Grid.SetRow(ramGrid, 0);
        root.Children.Add(ramGrid);

        var sep = new Border { Height = 1, Background = SubtleDivider, Margin = new Thickness(0, 3, 0, 3) };
        Grid.SetRow(sep, 1);
        root.Children.Add(sep);

        // Bottom: SSD + 42px Ring
        var ssdGrid = new Grid();
        ssdGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        ssdGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var ssdLeft = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        ssdLeft.Children.Add(new TextBlock { Text = "SSD", FontSize = 12, FontWeight = FontWeights.SemiBold, Foreground = PrimaryText });
        var ssdCap = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 1, 0, 2) };
        _ssdUsedText = new TextBlock { Text = "0G", FontSize = 11, FontWeight = FontWeights.SemiBold, Foreground = PrimaryText };
        Typography.SetNumeralAlignment(_ssdUsedText, FontNumeralAlignment.Tabular);
        _ssdTotalText = new TextBlock { Text = "/0G", FontSize = 10.5, Foreground = MutedText };
        Typography.SetNumeralAlignment(_ssdTotalText, FontNumeralAlignment.Tabular);
        ssdCap.Children.Add(_ssdUsedText);
        ssdCap.Children.Add(_ssdTotalText);
        ssdLeft.Children.Add(ssdCap);

        _ssdActionText = new TextBlock
        {
            Text = _isCleaningDisk ? "清理中…" : "右键清理",
            FontSize = 11,
            Foreground = SecondaryText,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        ssdLeft.Children.Add(_ssdActionText);

        var ssdRingBox = new Grid { Width = 42, Height = 42, VerticalAlignment = VerticalAlignment.Center };
        _ssdRing = new RingProgressControl { Width = 42, Height = 42, StrokeThickness = 4.2, AccentBrush = AccentBlue };
        _ssdRingText = new TextBlock { Text = "0%", FontSize = 10, FontWeight = FontWeights.SemiBold, Foreground = PrimaryText, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        Typography.SetNumeralAlignment(_ssdRingText, FontNumeralAlignment.Tabular);
        ssdRingBox.Children.Add(_ssdRing);
        ssdRingBox.Children.Add(_ssdRingText);

        Grid.SetColumn(ssdLeft, 0);
        Grid.SetColumn(ssdRingBox, 1);
        ssdGrid.Children.Add(ssdLeft);
        ssdGrid.Children.Add(ssdRingBox);
        Grid.SetRow(ssdGrid, 2);
        root.Children.Add(ssdGrid);

        return root;
    }

    private async Task RunRamOptimizeAsync()
    {
        if (_isOptimizingRam) return;
        _isOptimizingRam = true;
        _ramFeedbackResetTimer?.Stop();

        if (_ramActionText != null)
        {
            _ramActionText.Text = "加速中…";
            _ramActionText.Foreground = SecondaryText;
        }

        try
        {
            var res = await _services.SystemMonitor.OptimizeMemoryAsync();
            _lastRamPct = -1;
            UpdateMetricsWidgets(_services.SystemMonitor.Latest);

            if (_ramActionText != null)
            {
                string compact = res.FreedBytes >= 1024L * 1024 * 1024
                    ? $"已释 {res.FreedMb / 1024.0:0.0}GB"
                    : res.FreedMb >= 1.0
                        ? $"已释 {res.FreedMb:0}MB"
                        : "已优化 ✓";
                _ramActionText.Text = compact;
                _ramActionText.Foreground = SuccessMint;
                _ramActionText.ToolTip = $"{res.SummaryText}\n内存: {res.BeforeUsedGb:0.0} GB → {res.AfterUsedGb:0.0} GB\n整理进程: {res.TrimmedProcessesCount} 个";
            }
        }
        catch
        {
            if (_ramActionText != null)
            {
                _ramActionText.Text = "优化完成";
                _ramActionText.Foreground = SuccessMint;
            }
        }
        finally
        {
            _isOptimizingRam = false;
            _ramFeedbackResetTimer?.Stop();
            _ramFeedbackResetTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4.0) };
            _ramFeedbackResetTimer.Tick += (_, _) =>
            {
                _ramFeedbackResetTimer?.Stop();
                if (_ramActionText != null && !_isOptimizingRam)
                {
                    _ramActionText.Text = "右键加速";
                    _ramActionText.Foreground = SecondaryText;
                }
            };
            _ramFeedbackResetTimer.Start();
        }
    }

    private async Task RunDiskCleanAsync()
    {
        if (_isCleaningDisk) return;
        _isCleaningDisk = true;
        _ssdFeedbackResetTimer?.Stop();

        if (_ssdActionText != null)
        {
            _ssdActionText.Text = "清理中…";
            _ssdActionText.Foreground = SecondaryText;
        }

        try
        {
            var res = await _services.SystemMonitor.CleanDiskAsync();
            _lastSsdPct = -1;
            UpdateMetricsWidgets(_services.SystemMonitor.Latest);

            if (_ssdActionText != null)
            {
                string compact = res.FreedBytes >= 1024L * 1024 * 1024
                    ? $"已清 {res.FreedMb / 1024.0:0.0}GB"
                    : res.FreedMb >= 1.0
                        ? $"已清 {res.FreedMb:0}MB"
                        : res.DeletedFilesCount > 0
                            ? $"已清 {res.DeletedFilesCount}项"
                            : "已很干净 ✓";
                _ssdActionText.Text = compact;
                _ssdActionText.Foreground = SuccessMint;
                string cats = res.CleanedCategories.Count > 0 ? string.Join("、", res.CleanedCategories) : "临时缓存";
                _ssdActionText.ToolTip = $"{res.SummaryText}\n清理目录: {cats}";
            }
        }
        catch
        {
            if (_ssdActionText != null)
            {
                _ssdActionText.Text = "清理完成";
                _ssdActionText.Foreground = SuccessMint;
            }
        }
        finally
        {
            _isCleaningDisk = false;
            _ssdFeedbackResetTimer?.Stop();
            _ssdFeedbackResetTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4.0) };
            _ssdFeedbackResetTimer.Tick += (_, _) =>
            {
                _ssdFeedbackResetTimer?.Stop();
                if (_ssdActionText != null && !_isCleaningDisk)
                {
                    _ssdActionText.Text = "右键清理";
                    _ssdActionText.Foreground = SecondaryText;
                }
            };
            _ssdFeedbackResetTimer.Start();
        }
    }

    // ---------- Card 4: 8x8 (139x139 DIP) Minimalist Full-Month Calendar Square Card ----------
    private UIElement BuildMonthCalendarSquareCard()
    {
        var today = DateTime.Today;
        var first = new DateTime(today.Year, today.Month, 1);
        int daysInMonth = DateTime.DaysInMonth(today.Year, today.Month);
        int offset = ((int)first.DayOfWeek + 6) % 7;
        int totalCells = offset + daysInMonth;
        int rows = totalCells > 35 ? 6 : 5;

        var grid = new Grid();
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        // Top: Month left + Lunar short date right
        var header = new DockPanel { Margin = new Thickness(2, 0, 2, 4) };
        var lunarTb = new TextBlock
        {
            Text = LunarCalendarHelper.GetShortLunarDay(today),
            FontSize = 10,
            Foreground = FreezeBrush(Color.FromArgb(0x8C, 0xFF, 0xFF, 0xFF)),
            VerticalAlignment = VerticalAlignment.Center
        };
        DockPanel.SetDock(lunarTb, Dock.Right);
        header.Children.Add(lunarTb);
        header.Children.Add(new TextBlock
        {
            Text = $"{today.Month}月",
            FontSize = 12,
            FontWeight = FontWeights.Medium,
            Foreground = PrimaryText
        });
        Grid.SetRow(header, 0);
        grid.Children.Add(header);

        // Weekday row
        var wkGrid = new UniformGrid { Columns = 7, Margin = new Thickness(0, 0, 0, 2) };
        string[] wks = { "一", "二", "三", "四", "五", "六", "日" };
        for (int i = 0; i < 7; i++)
        {
            wkGrid.Children.Add(new TextBlock
            {
                Text = wks[i],
                FontSize = 9,
                Foreground = i >= 5 ? MutedText : SecondaryText,
                HorizontalAlignment = HorizontalAlignment.Center
            });
        }
        Grid.SetRow(wkGrid, 1);
        grid.Children.Add(wkGrid);

        // Frameless days grid
        var daysGrid = new UniformGrid { Columns = 7, Rows = rows };
        double fontSize = rows == 6 ? 9.0 : 10.0;
        double circleSz = rows == 6 ? 15.0 : 17.0;

        for (int i = 0; i < rows * 7; i++)
        {
            int dayNum = i - offset + 1;
            if (dayNum < 1 || dayNum > daysInMonth)
            {
                daysGrid.Children.Add(new FrameworkElement());
                continue;
            }

            bool isToday = dayNum == today.Day;
            var cell = new Border
            {
                Width = circleSz,
                Height = circleSz,
                CornerRadius = new CornerRadius(circleSz * 0.5),
                Background = isToday ? TodayCircleBg : Brushes.Transparent,
                BorderBrush = isToday ? TodayCircleBorder : Brushes.Transparent,
                BorderThickness = isToday ? new Thickness(1) : new Thickness(0),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            cell.Child = new TextBlock
            {
                Text = dayNum.ToString(),
                FontSize = fontSize,
                FontWeight = isToday ? FontWeights.Bold : FontWeights.Normal,
                Foreground = PrimaryText,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            daysGrid.Children.Add(cell);
        }

        Grid.SetRow(daysGrid, 2);
        grid.Children.Add(daysGrid);
        return grid;
    }

    internal enum FluidOrbClickAction
    {
        ApplyDirectly,
        PromptEnableWallpaper,
        PromptReplaceCustomMedia
    }

    internal static FluidOrbClickAction ResolveFluidOrbWallpaperAction(bool wallpaperEnabled, string? customMediaPath)
    {
        if (!wallpaperEnabled)
            return FluidOrbClickAction.PromptEnableWallpaper;
        if (!string.IsNullOrWhiteSpace(customMediaPath))
            return FluidOrbClickAction.PromptReplaceCustomMedia;
        return FluidOrbClickAction.ApplyDirectly;
    }

    // ---------- Card 5: 8x8 (139x139 DIP) FluidOrb Ambient Companion Card (0 FPS Idle!) ----------
    private UIElement BuildFluidOrbSquareCard(string palette, string? customPaletteSpec)
    {
        var grid = new Grid
        {
            Background = Brushes.Transparent,
            Cursor = Cursors.Hand,
            ToolTip = "悬停流转 · 点击随机配色（若未启用动态壁纸会询问确认）"
        };
        _desktopFluidOrb = new FluidOrbControl
        {
            Width = 92,
            Height = 92,
            CustomPaletteSpec = customPaletteSpec,
            Palette = palette,
            IsAnimating = false,     // Strictly 0 FPS at desktop idle!
            AnimateOnHover = true,   // Smooth 1.8s 60 FPS flow on hover & click
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        grid.Children.Add(_desktopFluidOrb);
        grid.MouseLeftButtonUp += (_, e) =>
        {
            e.Handled = true;
            if (_desktopFluidOrb == null) return;
            var (palKey, spec, _) = _desktopFluidOrb.RandomizePalette();
            var wp = _services.Config.Current.Wallpaper;
            var action = ResolveFluidOrbWallpaperAction(wp.Enabled, wp.CustomMediaPath);

            bool applyWallpaper = action switch
            {
                FluidOrbClickAction.ApplyDirectly => true,
                FluidOrbClickAction.PromptEnableWallpaper =>
                    System.Windows.MessageBox.Show(
                        "当前未启用动态壁纸，是否立即启用 Orbit Wave 动态壁纸并应用该配色？",
                        "TaoView 动态壁纸",
                        MessageBoxButton.YesNo,
                        MessageBoxImage.Question) == MessageBoxResult.Yes,
                FluidOrbClickAction.PromptReplaceCustomMedia =>
                    System.Windows.MessageBox.Show(
                        "当前正在使用自定义壁纸，是否切换为 Orbit Wave 动态壁纸并应用该配色？",
                        "TaoView 动态壁纸",
                        MessageBoxButton.YesNo,
                        MessageBoxImage.Question) == MessageBoxResult.Yes,
                _ => false
            };

            _skipRebuildForOrbPalette = spec;
            _services.Config.Update(c =>
            {
                c.General.FluidOrbPalette = palKey;
                c.General.CustomPaletteSpec = spec;
                if (applyWallpaper)
                {
                    c.Wallpaper.Palette = palKey;
                    c.Wallpaper.Enabled = true;
                    c.Wallpaper.PresetId = WallpaperPresets.OrbitWave;
                    c.Wallpaper.CustomMediaPath = null;
                }
            });
        };
        return grid;
    }

    // ---------- Card 6: Optional 19x9 (304x144 DIP) Full-Bleed Photo Album Wide Card ----------
    private UIElement BuildPhotoAlbumWideCard(DesktopCardConfig card)
    {
        var clipGrid = new Grid
        {
            Background = Brushes.Transparent,
            Cursor = Cursors.Hand,
            Clip = new RectangleGeometry(new Rect(0, 0, 304, 144), 24, 24)
        };

        _albumFiles = ResolveAlbumFiles(card);
        _albumIndex = 0;

        if (_albumFiles.Count > 0)
        {
            _albumImage = new Image { Stretch = Stretch.UniformToFill };
            RenderOptions.SetBitmapScalingMode(_albumImage, BitmapScalingMode.HighQuality);
            LoadAlbumImageAt(0);
            clipGrid.Children.Add(_albumImage);
            clipGrid.MouseEnter += (_, _) =>
            {
                _isAlbumHovered = true;
                if (_albumTimer.IsEnabled) _albumTimer.Stop();
            };
            clipGrid.MouseLeave += (_, _) =>
            {
                _isAlbumHovered = false;
                SyncDesktopTimers();
            };
            SyncDesktopTimers();
        }
        else
        {
            var empty = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            empty.Children.Add(new MorphIcon { IconName = "Image", IconSize = 26, Foreground = SecondaryText, Margin = new Thickness(0, 0, 0, 6) });
            empty.Children.Add(new TextBlock { Text = "点击放置照片", FontSize = 11.5, Foreground = FreezeBrush(Color.FromArgb(0x99, 0xFF, 0xFF, 0xFF)) });
            clipGrid.Children.Add(empty);
        }

        clipGrid.MouseLeftButtonUp += (_, e) =>
        {
            e.Handled = true;
            string? picked = _services.Shell.PickAlbumImageOrFolder(pickFolder: false);
            if (!string.IsNullOrEmpty(picked))
            {
                _services.Config.Update(c =>
                {
                    var target = c.Widgets.Cards.FirstOrDefault(x => x.Id == card.Id);
                    if (target != null) target.AlbumImagePath = picked;
                });
            }
        };

        return clipGrid;
    }

    private static List<string> ResolveAlbumFiles(DesktopCardConfig card)
    {
        var list = new List<string>();
        if (!string.IsNullOrEmpty(card.AlbumImagePath) && File.Exists(card.AlbumImagePath))
        {
            list.Add(card.AlbumImagePath);
        }
        else if (!string.IsNullOrEmpty(card.AlbumFolderPath) && Directory.Exists(card.AlbumFolderPath))
        {
            string[] exts = { ".jpg", ".jpeg", ".png", ".webp", ".bmp" };
            list.AddRange(Directory.EnumerateFiles(card.AlbumFolderPath)
                .Where(f => exts.Contains(Path.GetExtension(f), StringComparer.OrdinalIgnoreCase))
                .Take(32));
        }
        return list;
    }

    private void LoadAlbumImageAt(int idx)
    {
        if (_albumImage == null || _albumFiles.Count == 0) return;
        try
        {
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.DecodePixelWidth = 360;
            bmp.UriSource = new Uri(_albumFiles[idx % _albumFiles.Count]);
            bmp.EndInit();
            bmp.Freeze();
            _albumImage.Source = bmp;
        }
        catch { }
    }

    private void AdvanceAlbumImage()
    {
        if (_albumFiles.Count <= 1 || _isAlbumHovered || _isFullscreenPaused) return;
        _albumIndex = (_albumIndex + 1) % _albumFiles.Count;
        LoadAlbumImageAt(_albumIndex);
        if (_albumImage != null)
        {
            TaoMotion.PlayEnter(_albumImage, fromOffsetX: 0, fromOffsetY: 0, fromScale: 1.0, duration: TaoDuration.Snappy);
        }
    }

    // ---------- Card 7: Optional 17x8 (295x139 DIP) Multi-Note QuickNotes Wide Card (+ New & 三横 History) ----------
    private UIElement BuildQuickNotesWideCard()
    {
        var grid = new Grid();
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        _notesCardAnchor = grid;

        var header = new DockPanel { Margin = new Thickness(0, 0, 0, 5) };

        // Right action buttons: Expand Preview, "+" (Create New Note) & "三横" (History Drawer) — ButtonBase exempt from card dragging!
        var actions = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };

        var expandNoteBtn = new Button
        {
            Style = (Style)FindResource("TaoTopBarButtonStyle"),
            Width = 22,
            Height = 22,
            Padding = new Thickness(0),
            Margin = new Thickness(0, 0, 3, 0),
            ToolTip = "放大预览与编辑（双击标题栏也可打开）",
            Content = new MorphIcon { IconName = "Maximize2", IconSize = 12, Foreground = SecondaryText }
        };
        expandNoteBtn.Click += (_, _) => OpenQuickNotesPreview();

        var addNoteBtn = new Button
        {
            Style = (Style)FindResource("TaoTopBarButtonStyle"),
            Width = 22,
            Height = 22,
            Padding = new Thickness(0),
            Margin = new Thickness(0, 0, 3, 0),
            ToolTip = "新建便签",
            Content = new MorphIcon { IconName = "Plus", IconSize = 12.5, Foreground = SecondaryText }
        };
        addNoteBtn.Click += (_, _) =>
        {
            FlushPendingNotesBeforeSwitch();
            TaoMotion.ClosePopup(NotesHistoryPopup, NotesHistorySurface, offsetY: 0.0);
            var created = _services.Notes.CreateNewNote();
            ApplyActiveNoteToUi(created, focusEditor: true);
        };

        var historyBtn = new Button
        {
            Style = (Style)FindResource("TaoTopBarButtonStyle"),
            Width = 22,
            Height = 22,
            Padding = new Thickness(0),
            ToolTip = "查看历史便签",
            Content = new MorphIcon { IconName = "Menu", IconSize = 12.5, Foreground = SecondaryText }
        };
        TaoMotion.BindPopupToggle(NotesHistoryPopup, historyBtn, NotesHistorySurface, offsetY: 0.0,
            beforeOpen: () =>
            {
                FlushPendingNotesBeforeSwitch();
                RenderNotesHistoryList();
                UpdateNotesHistorySyncFooter(_services.Notes.SyncState);
                NotesHistoryPopup.PlacementTarget = grid;
                NotesHistoryPopup.HorizontalOffset = -26;
                NotesHistoryPopup.VerticalOffset = -24;
            });

        actions.Children.Add(expandNoteBtn);
        actions.Children.Add(addNoteBtn);
        actions.Children.Add(historyBtn);
        DockPanel.SetDock(actions, Dock.Right);
        header.Children.Add(actions);

        var titleStack = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
            Background = Brushes.Transparent,
            ToolTip = "双击放大预览与编辑"
        };
        titleStack.MouseLeftButtonDown += (_, e) =>
        {
            if (e.ClickCount == 2)
            {
                e.Handled = true;
                OpenQuickNotesPreview();
            }
        };
        _notesSaveIcon = new MorphIcon { IconName = "PenLine", IconSize = 13, Foreground = SecondaryText, Spring = MorphSpring.Snappy, Margin = new Thickness(0, 0, 6, 0) };
        titleStack.Children.Add(_notesSaveIcon);
        titleStack.Children.Add(new TextBlock { Text = "随手便签", FontSize = 12, FontWeight = FontWeights.Medium, Foreground = SecondaryText, VerticalAlignment = VerticalAlignment.Center });
        _notesSyncBadgeText = new TextBlock
        {
            Text = string.Empty,
            FontSize = 10,
            Foreground = MutedText,
            Margin = new Thickness(7, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        titleStack.Children.Add(_notesSyncBadgeText);
        header.Children.Add(titleStack);

        Grid.SetRow(header, 0);
        grid.Children.Add(header);

        var bodyHost = new Grid();
        var activeNote = _services.Notes.GetActiveNote();
        _pendingNotesContent = activeNote.Content;

        _notesPlaceholder = new TextBlock
        {
            Text = "点击记录待办或灵感片段...",
            FontSize = 12,
            Foreground = MutedText,
            IsHitTestVisible = false,
            Margin = new Thickness(2, 2, 0, 0),
            Visibility = string.IsNullOrEmpty(_pendingNotesContent) ? Visibility.Visible : Visibility.Collapsed
        };

        _notesTextBox = new TextBox
        {
            Text = _pendingNotesContent,
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Foreground = PrimaryText,
            CaretBrush = AccentBlue,
            FontSize = 12,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto
        };
        _notesTextBox.TextChanged += (_, _) =>
        {
            if (_isUpdatingNotesBox || _notesTextBox == null) return;
            _pendingNotesContent = _notesTextBox.Text;
            _hasUnsavedNoteEdits = true;
            if (_notesPlaceholder != null)
                _notesPlaceholder.Visibility = string.IsNullOrEmpty(_pendingNotesContent) ? Visibility.Visible : Visibility.Collapsed;
            _notesSaveTimer.Stop();
            _notesSaveTimer.Start();
        };

        bodyHost.Children.Add(_notesPlaceholder);
        bodyHost.Children.Add(_notesTextBox);
        Grid.SetRow(bodyHost, 1);
        grid.Children.Add(bodyHost);

        UpdateNotesSyncBadge(_services.Notes.SyncState);
        return grid;
    }

    private void OpenQuickNotesPreview()
    {
        FlushPendingNotesBeforeSwitch();
        TaoMotion.ClosePopup(NotesHistoryPopup, NotesHistorySurface, offsetY: 0.0);

        if (_notesPreviewWindow != null && _notesPreviewWindow.IsLoaded)
        {
            _notesPreviewWindow.BringToFrontAndFocus();
            return;
        }

        _notesPreviewWindow = new QuickNotesPreviewWindow(_services);
        _notesPreviewWindow.Closed += (_, _) => _notesPreviewWindow = null;
        _notesPreviewWindow.Show();
        _notesPreviewWindow.Activate();
    }

    private void FlushPendingNotesBeforeSwitch()
    {
        if (!_hasUnsavedNoteEdits && !_notesSaveTimer.IsEnabled) return;
        _notesSaveTimer.Stop();
        _hasUnsavedNoteEdits = false;
        _services.Notes.UpdateActiveNoteContent(_pendingNotesContent);
    }

    private void CommitQuickNotesSave()
    {
        _notesSaveTimer.Stop();
        _hasUnsavedNoteEdits = false;
        _services.Notes.UpdateActiveNoteContent(_pendingNotesContent);
        if (_notesSaveIcon != null)
        {
            // Highlight morph #5: PenLine -> Check for 800ms then return (reusable timer, P2-4)
            _notesSaveIcon.IconName = "Check";
            _notesSaveIcon.Foreground = AccentBlue;
            if (_notesIconResetTimer == null)
            {
                _notesIconResetTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(800) };
                _notesIconResetTimer.Tick += (_, _) =>
                {
                    _notesIconResetTimer.Stop();
                    if (_notesSaveIcon != null)
                    {
                        _notesSaveIcon.IconName = "PenLine";
                        _notesSaveIcon.Foreground = SecondaryText;
                    }
                };
            }
            _notesIconResetTimer.Stop();
            _notesIconResetTimer.Start();
        }
    }

    private void ApplyActiveNoteToUi(QuickNoteEntry entry, bool focusEditor)
    {
        _pendingNotesContent = entry.Content;
        _hasUnsavedNoteEdits = false;
        if (_notesTextBox != null)
        {
            _isUpdatingNotesBox = true;
            try
            {
                if (!string.Equals(_notesTextBox.Text, entry.Content, StringComparison.Ordinal))
                {
                    _notesTextBox.Text = entry.Content;
                }
            }
            finally
            {
                _isUpdatingNotesBox = false;
            }

            if (_notesPlaceholder != null)
                _notesPlaceholder.Visibility = string.IsNullOrEmpty(entry.Content) ? Visibility.Visible : Visibility.Collapsed;

            if (focusEditor)
            {
                _notesTextBox.Focus();
                _notesTextBox.CaretIndex = _notesTextBox.Text.Length;
            }
        }
    }

    private void OnNotesActiveChanged(QuickNoteEntry entry) => Dispatcher.BeginInvoke(() =>
    {
        if (_notesTextBox != null && _notesTextBox.IsKeyboardFocused && _hasUnsavedNoteEdits) return;
        ApplyActiveNoteToUi(entry, focusEditor: false);
        if (NotesHistoryPopup.IsOpen) RenderNotesHistoryList();
    });

    private void OnNotesHistoryChanged(IReadOnlyList<QuickNoteEntry> history) => Dispatcher.BeginInvoke(() =>
    {
        if (NotesHistoryPopup.IsOpen) RenderNotesHistoryList();
    });

    private void OnNotesSyncStateChanged(NotesSyncState state) => Dispatcher.BeginInvoke(() =>
    {
        UpdateNotesSyncBadge(state);
        if (NotesHistoryPopup.IsOpen) UpdateNotesHistorySyncFooter(state);
    });

    private void UpdateNotesSyncBadge(NotesSyncState state)
    {
        if (_notesSyncBadgeText == null) return;
        if (!state.IsEnabled)
        {
            _notesSyncBadgeText.Text = string.Empty;
            return;
        }
        if (state.IsSyncing)
        {
            _notesSyncBadgeText.Text = "同步中…";
            _notesSyncBadgeText.Foreground = AccentBlue;
        }
        else if (!state.LastSucceeded)
        {
            _notesSyncBadgeText.Text = "同步异常";
            _notesSyncBadgeText.Foreground = WarnAmber;
            _notesSyncBadgeText.ToolTip = state.StatusMessage;
        }
        else if (state.LastSyncUtc.HasValue)
        {
            _notesSyncBadgeText.Text = state.LastLatencyMs > 0 ? $"已同步 {state.LastLatencyMs}ms" : "已同步";
            _notesSyncBadgeText.Foreground = SuccessMint;
            _notesSyncBadgeText.ToolTip = $"{state.ActiveRouteName} · {state.LastSyncUtc.Value.ToLocalTime():HH:mm:ss}";
        }
        else
        {
            _notesSyncBadgeText.Text = "待同步";
            _notesSyncBadgeText.Foreground = MutedText;
        }
    }

    private void RenderNotesHistoryList()
    {
        NotesHistoryListPanel.Children.Clear();
        var history = _services.Notes.GetHistoryNotes();
        var activeId = _services.Notes.ActiveNote.Id;
        NotesHistoryCountText.Text = $"{history.Count} 条";

        if (history.Count == 0)
        {
            NotesHistoryListPanel.Children.Add(new TextBlock
            {
                Text = "暂无历史便签，点击右上角 + 新建一条",
                FontSize = 11.5,
                Foreground = MutedText,
                Margin = new Thickness(6, 12, 6, 12),
                HorizontalAlignment = HorizontalAlignment.Center
            });
            return;
        }

        foreach (var entry in history)
        {
            var note = entry;
            bool isActive = string.Equals(note.Id, activeId, StringComparison.Ordinal);

            var row = new Border
            {
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(10, 8, 8, 8),
                Margin = new Thickness(0, 0, 0, 5),
                Background = isActive ? NotesRowActiveBg : NotesRowIdleBg,
                BorderBrush = isActive ? NotesRowActiveBorder : NotesRowIdleBorder,
                BorderThickness = new Thickness(1),
                Cursor = Cursors.Hand
            };

            var dock = new DockPanel();

            var delBtn = new Button
            {
                Style = (Style)FindResource("TaoTopBarButtonStyle"),
                MinWidth = 22,
                Height = 22,
                Padding = new Thickness(4, 0, 4, 0),
                FontSize = 10.5,
                VerticalAlignment = VerticalAlignment.Center,
                ToolTip = "删除这条便签",
                Opacity = 0.0,
                Content = new MorphIcon { IconName = "Trash2", IconSize = 12, Foreground = MutedText }
            };
            delBtn.Click += (_, e) =>
            {
                e.Handled = true;
                if (string.IsNullOrWhiteSpace(note.Content))
                {
                    _services.Notes.DeleteNote(note.Id);
                    RenderNotesHistoryList();
                }
                else
                {
                    TaoMotion.ArmOrExecute(delBtn, "确认", () =>
                    {
                        _services.Notes.DeleteNote(note.Id);
                        RenderNotesHistoryList();
                    });
                }
            };
            DockPanel.SetDock(delBtn, Dock.Right);
            dock.Children.Add(delBtn);

            var info = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0) };
            string title = string.IsNullOrWhiteSpace(note.Title) ? "空白便签" : note.Title;
            info.Children.Add(new TextBlock
            {
                Text = title,
                FontSize = 12.5,
                FontWeight = isActive ? FontWeights.SemiBold : FontWeights.Normal,
                Foreground = PrimaryText,
                TextTrimming = TextTrimming.CharacterEllipsis
            });

            var localTime = note.UpdatedAtUtc.ToLocalTime();
            string timeText = localTime.Date == DateTime.Today
                ? $"今天 {localTime:HH:mm}"
                : localTime.ToString("MM-dd HH:mm");
            string snippet = string.IsNullOrWhiteSpace(note.Content) ? "空内容" : $"{note.Content.Length} 字";
            info.Children.Add(new TextBlock
            {
                Text = isActive ? $"当前编辑 · {timeText} · {snippet}" : $"{timeText} · {snippet}",
                FontSize = 10.5,
                Foreground = isActive ? DropTargetLabelBrush : MutedText,
                Margin = new Thickness(0, 2, 0, 0)
            });

            dock.Children.Add(info);
            row.Child = dock;

            row.MouseEnter += (_, _) =>
            {
                if (!isActive) row.Background = TileHoverBg;
                TaoMotion.FadeTo(delBtn, 1.0, TaoDuration.Micro);
            };
            row.MouseLeave += (_, _) =>
            {
                row.Background = isActive ? NotesRowActiveBg : NotesRowIdleBg;
                // Safety (P2-3): disarm armed delete button when pointer leaves row so returning within 2.8s never causes blind delete
                if (TaoMotion.IsArmed(delBtn)) TaoMotion.Disarm(delBtn);
                TaoMotion.FadeTo(delBtn, 0.0, TaoDuration.Micro);
            };
            row.MouseLeftButtonUp += (_, e) =>
            {
                e.Handled = true;
                var selected = _services.Notes.SelectNote(note.Id);
                TaoMotion.ClosePopup(NotesHistoryPopup, NotesHistorySurface, offsetY: 0.0);
                if (selected != null)
                {
                    ApplyActiveNoteToUi(selected, focusEditor: true);
                    if (_notesTextBox != null) TaoMotion.CrossFadeSlide(_notesTextBox, 0, 4, TaoDuration.Micro);
                }
            };

            NotesHistoryListPanel.Children.Add(row);
        }
    }

    private void UpdateNotesHistorySyncFooter(NotesSyncState state)
    {
        if (!state.IsEnabled)
        {
            NotesHistorySyncStatusText.Text = "本地存储 · 未开启 GitHub 同步";
            NotesHistorySyncStatusText.Foreground = MutedText;
            NotesHistorySyncBtn.IsEnabled = true;
            return;
        }

        NotesHistorySyncBtn.IsEnabled = !state.IsSyncing;
        if (state.IsSyncing)
        {
            NotesHistorySyncStatusText.Text = "正在同步 GitHub 私有仓库…";
            NotesHistorySyncStatusText.Foreground = AccentBlue;
        }
        else if (!state.LastSucceeded)
        {
            NotesHistorySyncStatusText.Text = string.IsNullOrWhiteSpace(state.StatusMessage) ? "同步失败" : state.StatusMessage;
            NotesHistorySyncStatusText.Foreground = WarnAmber;
        }
        else if (state.LastSyncUtc.HasValue)
        {
            string route = string.IsNullOrWhiteSpace(state.ActiveRouteName) ? "GitHub" : state.ActiveRouteName;
            string rtt = state.LastLatencyMs > 0 ? $" {state.LastLatencyMs}ms" : "";
            NotesHistorySyncStatusText.Text = $"已同步 · {route}{rtt} · {state.LastSyncUtc.Value.ToLocalTime():HH:mm}";
            NotesHistorySyncStatusText.Foreground = SuccessMint;
        }
        else
        {
            NotesHistorySyncStatusText.Text = string.IsNullOrWhiteSpace(state.StatusMessage) ? "已启用 GitHub 同步" : state.StatusMessage;
            NotesHistorySyncStatusText.Foreground = SecondaryText;
        }
    }

    private void NotesHistoryNewBtn_Click(object sender, RoutedEventArgs e)
    {
        FlushPendingNotesBeforeSwitch();
        var created = _services.Notes.CreateNewNote();
        TaoMotion.ClosePopup(NotesHistoryPopup, NotesHistorySurface, offsetY: 0.0);
        ApplyActiveNoteToUi(created, focusEditor: true);
    }

    private void NotesHistoryClose_Click(object sender, RoutedEventArgs e)
        => TaoMotion.ClosePopup(NotesHistoryPopup, NotesHistorySurface, offsetY: 0.0);

    private void NotesHistorySettingsBtn_Click(object sender, RoutedEventArgs e)
    {
        TaoMotion.ClosePopup(NotesHistoryPopup, NotesHistorySurface, offsetY: 0.0);
        _services.Shell.OpenSettings(SettingsTab.Widgets);
    }

    private async void NotesHistorySyncBtn_Click(object sender, RoutedEventArgs e)
    {
        FlushPendingNotesBeforeSwitch();
        if (!_services.Config.Current.NotesSync.Enabled)
        {
            TaoMotion.ClosePopup(NotesHistoryPopup, NotesHistorySurface, offsetY: 0.0);
            _services.Shell.OpenSettings(SettingsTab.Widgets);
            return;
        }
        TaoMotion.SpinOnce(NotesHistorySyncIcon);
        NotesHistorySyncBtn.IsEnabled = false;
        try
        {
            await _services.Notes.SyncNowAsync();
        }
        finally
        {
            NotesHistorySyncBtn.IsEnabled = true;
            if (NotesHistoryPopup.IsOpen)
            {
                RenderNotesHistoryList();
                UpdateNotesHistorySyncFooter(_services.Notes.SyncState);
            }
        }
    }

    // ==================== OPTIONAL AI / CODING AGENT WIDE CARDS (295x139 DIP) ====================

    // ---------- Card 8: Herdr Quota Rings (Concentric 5h/Weekly + Single Window) ----------
    private UIElement BuildHerdrQuotaWideCard()
    {
        var grid = new Grid();
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        var header = new DockPanel { Margin = new Thickness(2, 0, 2, 6) };
        var rightActions = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };

        var openHerdrHit = new Border
        {
            Background = Brushes.Transparent,
            Padding = new Thickness(4, 1, 4, 1),
            Cursor = Cursors.Hand,
            Child = new TextBlock { Text = "Herdr ↗", FontSize = 10.5, Foreground = AccentBlue }
        };
        openHerdrHit.MouseLeftButtonUp += (_, e) =>
        {
            e.Handled = true;
            if (_services.Herdr.IsHerdrInstalled()) _services.Herdr.LaunchOrFocusHerdr();
            else _services.Herdr.OpenHerdrWebsite();
        };

        var refreshBtn = new Button
        {
            Style = (Style)FindResource("TaoTopBarButtonStyle"),
            Width = 20, Height = 20, Padding = new Thickness(0), Margin = new Thickness(2, 0, 0, 0),
            ToolTip = "刷新 AI 订阅额度",
            Content = new MorphIcon { IconName = "RefreshCw", IconSize = 11, Foreground = SecondaryText }
        };
        refreshBtn.Click += (_, _) => _services.Herdr.RefreshNow();

        rightActions.Children.Add(openHerdrHit);
        rightActions.Children.Add(refreshBtn);
        DockPanel.SetDock(rightActions, Dock.Right);
        header.Children.Add(rightActions);

        var leftTitle = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        leftTitle.Children.Add(new TextBlock { Text = "AI 订阅额度", FontSize = 12, FontWeight = FontWeights.SemiBold, Foreground = CardPrimaryText });
        _herdrQuotaStatusText = new TextBlock { Text = "", FontSize = 10, Foreground = MutedText, Margin = new Thickness(6, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        leftTitle.Children.Add(_herdrQuotaStatusText);
        header.Children.Add(leftTitle);

        Grid.SetRow(header, 0);
        grid.Children.Add(header);

        _herdrQuotaGrid = new UniformGrid { Columns = 6, Rows = 1, VerticalAlignment = VerticalAlignment.Center };
        Grid.SetRow(_herdrQuotaGrid, 1);
        grid.Children.Add(_herdrQuotaGrid);
        return grid;
    }

    // ---------- Native Local AI Subscription Quota Card (zero Herdr dependency) ----------
    private UIElement BuildNativeAiQuotaWideCard()
    {
        var grid = new Grid();
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        var header = new DockPanel { Margin = new Thickness(2, 0, 2, 6) };
        var rightActions = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };

        var cfgHit = new Border
        {
            Background = Brushes.Transparent,
            Padding = new Thickness(4, 1, 4, 1),
            Cursor = Cursors.Hand,
            Child = new TextBlock { Text = "配置 ↗", FontSize = 10.5, Foreground = AccentBlue }
        };
        cfgHit.MouseLeftButtonUp += (_, e) => { e.Handled = true; _services.Shell.OpenSettings(SettingsTab.Widgets); };

        var refreshBtn = new Button
        {
            Style = (Style)FindResource("TaoTopBarButtonStyle"),
            Width = 20, Height = 20, Padding = new Thickness(0), Margin = new Thickness(2, 0, 0, 0),
            ToolTip = "刷新原生 AI 订阅额度",
            Content = new MorphIcon { IconName = "RefreshCw", IconSize = 11, Foreground = SecondaryText }
        };
        refreshBtn.Click += (_, _) => _services.AiQuota.RefreshNow(force: true);

        rightActions.Children.Add(cfgHit);
        rightActions.Children.Add(refreshBtn);
        DockPanel.SetDock(rightActions, Dock.Right);
        header.Children.Add(rightActions);

        var leftTitle = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        leftTitle.Children.Add(new TextBlock { Text = "原生 AI 订阅额度", FontSize = 12, FontWeight = FontWeights.SemiBold, Foreground = CardPrimaryText });
        _nativeAiQuotaStatusText = new TextBlock { Text = "", FontSize = 10, Foreground = MutedText, Margin = new Thickness(6, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        leftTitle.Children.Add(_nativeAiQuotaStatusText);
        header.Children.Add(leftTitle);

        Grid.SetRow(header, 0);
        grid.Children.Add(header);

        _nativeAiQuotaGrid = new UniformGrid { Columns = 6, Rows = 1, VerticalAlignment = VerticalAlignment.Center };
        Grid.SetRow(_nativeAiQuotaGrid, 1);
        grid.Children.Add(_nativeAiQuotaGrid);
        return grid;
    }

    private void UpdateNativeAiQuotaCard(NativeAiQuotaSnapshot snap)
    {
        if (_nativeAiQuotaGrid == null) return;
        _nativeAiQuotaGrid.Children.Clear();

        if (snap.Providers.Count == 0)
        {
            _nativeAiQuotaGrid.Columns = 1;
            if (_nativeAiQuotaStatusText != null) _nativeAiQuotaStatusText.Text = "未配置";
            var hint = new Border
            {
                Background = Brushes.Transparent,
                Cursor = Cursors.Hand,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock { Text = "点击“配置 ↗”勾选本机 CLI 或填入 API Key", FontSize = 11.5, Foreground = AccentBlue }
            };
            hint.MouseLeftButtonUp += (_, e) => { e.Handled = true; _services.Shell.OpenSettings(SettingsTab.Widgets); };
            _nativeAiQuotaGrid.Children.Add(hint);
            return;
        }

        bool usedMode = string.Equals(snap.DisplayMode, "Used", StringComparison.OrdinalIgnoreCase);
        var providers = snap.Providers.Take(6).ToList();
        _nativeAiQuotaGrid.Columns = Math.Max(1, providers.Count);
        if (_nativeAiQuotaStatusText != null)
            _nativeAiQuotaStatusText.Text = snap.IsRefreshing ? "同步中" : (usedMode ? "已用" : "剩余");

        var nowUtc = DateTimeOffset.UtcNow;
        foreach (var p in providers)
        {
            var col = new StackPanel
            {
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Background = Brushes.Transparent,
                Cursor = Cursors.Hand
            };
            string pid = p.ProviderId;
            col.MouseLeftButtonUp += (_, e) => { e.Handled = true; _services.AiQuota.OpenProviderDashboard(pid); };

            var ringBox = new Grid { Width = 38, Height = 38, HorizontalAlignment = HorizontalAlignment.Center };
            if (p.Windows.Count >= 2)
            {
                var wInner = p.Windows[0];
                var wOuter = p.Windows[1];
                double innerPct = usedMode ? wInner.UsedPercent : wInner.RemainingPercent;
                double outerPct = usedMode ? wOuter.UsedPercent : wOuter.RemainingPercent;
                ringBox.Children.Add(new RingProgressControl { Width = 38, Height = 38, StrokeThickness = 3.0, Percentage = outerPct, AccentBrush = GetQuotaBrush(wOuter.UsedPercent) });
                ringBox.Children.Add(new RingProgressControl { Width = 28, Height = 28, StrokeThickness = 2.6, Percentage = innerPct, AccentBrush = GetQuotaBrush(wInner.UsedPercent, isInner: true) });
                var tb = new TextBlock { Text = $"{innerPct:0}", FontSize = 9.5, FontWeight = FontWeights.SemiBold, Foreground = PrimaryText, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
                Typography.SetNumeralAlignment(tb, FontNumeralAlignment.Tabular);
                ringBox.Children.Add(tb);
            }
            else if (p.Windows.Count == 1)
            {
                var w0 = p.Windows[0];
                double pct = usedMode ? w0.UsedPercent : w0.RemainingPercent;
                ringBox.Children.Add(new RingProgressControl { Width = 38, Height = 38, StrokeThickness = 3.4, Percentage = pct, AccentBrush = GetQuotaBrush(w0.UsedPercent) });
                var tb = new TextBlock { Text = $"{pct:0}", FontSize = 10, FontWeight = FontWeights.SemiBold, Foreground = PrimaryText, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
                Typography.SetNumeralAlignment(tb, FontNumeralAlignment.Tabular);
                ringBox.Children.Add(tb);
            }
            else if (!string.IsNullOrWhiteSpace(p.BalanceText))
            {
                double pct = p.CreditRatio.HasValue ? p.CreditRatio.Value * 100.0 : 100.0;
                ringBox.Children.Add(new RingProgressControl { Width = 38, Height = 38, StrokeThickness = 3.4, Percentage = pct, AccentBrush = SuccessMint });
                var tb = new TextBlock { Text = p.BalanceText.Length > 5 ? "余额" : p.BalanceText, FontSize = 8.5, FontWeight = FontWeights.SemiBold, Foreground = PrimaryText, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
                Typography.SetNumeralAlignment(tb, FontNumeralAlignment.Tabular);
                ringBox.Children.Add(tb);
            }
            else
            {
                ringBox.Children.Add(new RingProgressControl { Width = 38, Height = 38, StrokeThickness = 3.2, Percentage = 0, AccentBrush = MutedText });
                ringBox.Children.Add(new TextBlock { Text = p.HasCredential ? "…" : "--", FontSize = 9.5, Foreground = MutedText, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center });
            }

            col.Children.Add(ringBox);
            col.Children.Add(new TextBlock
            {
                Text = p.ShortName,
                FontSize = 10,
                FontWeight = FontWeights.Medium,
                Foreground = p.HasReadings ? SecondaryText : MutedText,
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 4, 0, 0)
            });

            string resetHint = p.Windows.FirstOrDefault()?.ResetsAtUtc is DateTimeOffset rUtc
                ? $"{NativeAiQuotaService.FormatResetCountdown(rUtc, nowUtc)} 重置"
                : (p.BalanceText ?? (p.ErrorMessage ?? p.SignInHint));
            col.ToolTip = $"{p.DisplayName}{(string.IsNullOrWhiteSpace(p.PlanLabel) ? "" : $" ({p.PlanLabel})")}\n{resetHint}\n点击打开用量主页 ↗";
            _nativeAiQuotaGrid.Children.Add(col);
        }
    }

    private void UpdateHerdrQuotaCard(HerdrQuotaSnapshot snap)
    {
        if (_herdrQuotaGrid == null) return;
        _herdrQuotaGrid.Children.Clear();
        _quotaRoleAnchors.Clear();

        if (!snap.IsInstalled)
        {
            _herdrQuotaGrid.Columns = 1;
            if (_herdrQuotaStatusText != null) _herdrQuotaStatusText.Text = "未安装";
            var installHit = new Border
            {
                Background = Brushes.Transparent,
                Cursor = Cursors.Hand,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock { Text = "未检测到 Herdr · 点击前往 herdr.dev ↗", FontSize = 11.5, Foreground = AccentBlue }
            };
            installHit.MouseLeftButtonUp += (_, e) => { e.Handled = true; _services.Herdr.OpenHerdrWebsite(); };
            _herdrQuotaGrid.Children.Add(installHit);
            return;
        }

        if (!snap.HasData || snap.Providers.Count == 0)
        {
            _herdrQuotaGrid.Columns = 1;
            if (_herdrQuotaStatusText != null) _herdrQuotaStatusText.Text = "等待同步";
            _herdrQuotaGrid.Children.Add(new TextBlock
            {
                Text = "正在等待 Herdr 写入额度数据...",
                FontSize = 11.5,
                Foreground = MutedText,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            });
            return;
        }

        var providers = snap.Providers.Take(6).ToList();
        _herdrQuotaGrid.Columns = Math.Max(1, providers.Count);
        if (_herdrQuotaStatusText != null) _herdrQuotaStatusText.Text = "剩余";

        foreach (var p in providers)
        {
            var col = new StackPanel
            {
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Background = Brushes.Transparent
            };

            var ringBox = new Grid { Width = 38, Height = 38, HorizontalAlignment = HorizontalAlignment.Center };
            if (!p.HasValidWindows)
            {
                ringBox.Children.Add(new RingProgressControl { Width = 38, Height = 38, StrokeThickness = 3.2, Percentage = 0, AccentBrush = MutedText });
                ringBox.Children.Add(new TextBlock
                {
                    Text = "--",
                    FontSize = 9.5,
                    Foreground = MutedText,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                });
            }
            else if (p.Windows.Count >= 2)
            {
                // Concentric dual rings: outer = Weekly remaining, inner = 5-hour remaining
                var w5h = p.Windows.FirstOrDefault(w => w.Label.Contains("5", StringComparison.OrdinalIgnoreCase)) ?? p.Windows[0];
                var wWk = p.Windows.FirstOrDefault(w => w.Label.Contains("Week", StringComparison.OrdinalIgnoreCase)) ?? p.Windows[1];

                ringBox.Children.Add(new RingProgressControl
                {
                    Width = 38, Height = 38, StrokeThickness = 3.0,
                    Percentage = wWk.RemainingPercent,
                    AccentBrush = GetQuotaBrush(wWk.UsedPercent)
                });
                ringBox.Children.Add(new RingProgressControl
                {
                    Width = 28, Height = 28, StrokeThickness = 2.6,
                    Percentage = w5h.RemainingPercent,
                    AccentBrush = GetQuotaBrush(w5h.UsedPercent, isInner: true)
                });
                var pctTb = new TextBlock
                {
                    Text = $"{w5h.RemainingPercent:0}",
                    FontSize = 9.5,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = PrimaryText,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                };
                Typography.SetNumeralAlignment(pctTb, FontNumeralAlignment.Tabular);
                ringBox.Children.Add(pctTb);
            }
            else
            {
                var w0 = p.Windows[0];
                ringBox.Children.Add(new RingProgressControl
                {
                    Width = 38, Height = 38, StrokeThickness = 3.4,
                    Percentage = w0.RemainingPercent,
                    AccentBrush = GetQuotaBrush(w0.UsedPercent)
                });
                var pctTb = new TextBlock
                {
                    Text = $"{w0.RemainingPercent:0}",
                    FontSize = 10,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = PrimaryText,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                };
                Typography.SetNumeralAlignment(pctTb, FontNumeralAlignment.Tabular);
                ringBox.Children.Add(pctTb);
            }

            string shortName = p.ProviderId.ToLowerInvariant() switch
            {
                "agy" => "AGY",
                "claude" => "Claude",
                "codex" => "Codex",
                "cursor" => "Cursor",
                "step" => "Step",
                "devin" => "Devin",
                _ => string.IsNullOrWhiteSpace(p.DisplayName) ? p.ProviderId : p.DisplayName
            };

            string resetHint = p.Windows.FirstOrDefault(w => !string.IsNullOrWhiteSpace(w.ResetCountdownText))?.ResetCountdownText ?? "";

            col.Children.Add(ringBox);
            col.Children.Add(new TextBlock
            {
                Text = shortName,
                FontSize = 10,
                FontWeight = FontWeights.Medium,
                Foreground = p.HasValidWindows ? SecondaryText : MutedText,
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 4, 0, 0)
            });
            col.Children.Add(new TextBlock
            {
                Text = string.IsNullOrEmpty(resetHint) ? " " : resetHint,
                FontSize = 8.5,
                Foreground = MutedText,
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 1, 0, 0)
            });

            // Detailed breakdown tooltip
            if (p.HasValidWindows)
            {
                var lines = p.Windows.Select(w =>
                    $"{w.Label}: 剩余 {w.RemainingPercent:0}% (已用 {w.UsedPercent:0}%){(string.IsNullOrEmpty(w.ResetCountdownText) ? "" : $" · {w.ResetCountdownText}")}");
                col.ToolTip = $"{p.DisplayName}\n{string.Join("\n", lines)}";
            }
            else if (!string.IsNullOrEmpty(p.Error))
            {
                col.ToolTip = $"{p.DisplayName}: {p.Error}";
            }

            _herdrQuotaGrid.Children.Add(col);
            if (AgentStageService.TryResolveRole(p.ProviderId, out var matchedRole) ||
                AgentStageService.TryResolveRole(p.DisplayName, out matchedRole))
            {
                _quotaRoleAnchors[matchedRole] = ringBox;
            }
        }
    }

    private static Brush GetQuotaBrush(double usedPercent, bool isInner = false)
    {
        if (usedPercent >= 95) return DangerRed;
        if (usedPercent >= 85) return WarnAmber;
        return isInner ? SuccessMint : AccentBlue;
    }

    private bool _isStageLargeWorkshop;

    // ---------- Card 9: 5-Mascot Anime Agent Glass Stage + Cross-Card Energy Flow (#312 / #313 / #320 / #322) ----------
    private UIElement BuildHerdrAgentsWideCard(double cardW, double cardH)
    {
        bool isLargeWorkshop = cardH >= 200.0;
        _isStageLargeWorkshop = isLargeWorkshop;
        double spriteSize = isLargeWorkshop ? 70.0 : 50.0;

        var grid = new Grid();
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        // Row 0: Minimal Top Status Bar (Live dot + working count + live tok/s + Refresh + Herdr link)
        var header = new DockPanel { Margin = new Thickness(2, 0, 2, isLargeWorkshop ? 8 : 0) };

        var rightStack = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var ratePill = new Border
        {
            Background = FreezeBrush(Color.FromArgb(0x18, 0x3D, 0x7F, 0xFF)),
            BorderBrush = FreezeBrush(Color.FromArgb(0x36, 0x3D, 0x7F, 0xFF)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(6, 1, 6, 1),
            Margin = new Thickness(0, 0, 4, 0)
        };
        _herdrTokRateText = new TextBlock
        {
            Text = "0.0 t/s",
            FontSize = 10,
            FontWeight = FontWeights.SemiBold,
            Foreground = MutedText
        };
        Typography.SetNumeralAlignment(_herdrTokRateText, FontNumeralAlignment.Tabular);
        ratePill.Child = _herdrTokRateText;

        _herdrAgentsRefreshIcon = new MorphIcon { IconName = "RefreshCw", IconSize = 11, Foreground = SecondaryText };
        var refreshBtn = new Button
        {
            Style = (Style)FindResource("TaoTopBarButtonStyle"),
            Width = 20,
            Height = 20,
            Padding = new Thickness(0),
            Margin = new Thickness(0, 0, 2, 0),
            ToolTip = "刷新 Agent 舞台状态",
            Content = _herdrAgentsRefreshIcon
        };
        refreshBtn.Click += (_, _) =>
        {
            if (_herdrAgentsRefreshIcon != null) TaoMotion.SpinOnce(_herdrAgentsRefreshIcon);
            _services.AgentStage.RefreshNow();
        };

        var openHit = new Border
        {
            Background = Brushes.Transparent,
            Padding = new Thickness(2, 1, 2, 1),
            Cursor = Cursors.Hand,
            ToolTip = "打开 Herdr 协作视图",
            Child = new MorphIcon { IconName = "ExternalLink", IconSize = 11.5, Foreground = SecondaryText }
        };
        openHit.MouseLeftButtonUp += (_, e) =>
        {
            e.Handled = true;
            if (_services.Herdr.IsHerdrInstalled()) _services.Herdr.LaunchOrFocusHerdr();
            else _services.Herdr.OpenHerdrWebsite();
        };

        rightStack.Children.Add(ratePill);
        rightStack.Children.Add(refreshBtn);
        rightStack.Children.Add(openHit);
        DockPanel.SetDock(rightStack, Dock.Right);
        header.Children.Add(rightStack);

        var leftStack = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        _herdrAgentsDot = new Ellipse { Width = 6.5, Height = 6.5, Fill = MutedText, Margin = new Thickness(0, 0, 5, 0), VerticalAlignment = VerticalAlignment.Center };
        _herdrAgentsWorkingText = new TextBlock { Text = "全部待命", FontSize = 12, FontWeight = FontWeights.SemiBold, Foreground = PrimaryText };
        Typography.SetNumeralAlignment(_herdrAgentsWorkingText, FontNumeralAlignment.Tabular);
        _herdrAgentsTotalText = new TextBlock { Text = "", FontSize = 10, Foreground = MutedText, Margin = new Thickness(5, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        Typography.SetNumeralAlignment(_herdrAgentsTotalText, FontNumeralAlignment.Tabular);
        leftStack.Children.Add(_herdrAgentsDot);
        leftStack.Children.Add(_herdrAgentsWorkingText);
        leftStack.Children.Add(_herdrAgentsTotalText);
        header.Children.Add(leftStack);

        Grid.SetRow(header, 0);
        grid.Children.Add(header);

        // Row 1: Dual-Layer Miniature Glass Stage (Recessed translucent deck + 5 interactive Chibi Mascot slots)
        var stageHost = new Grid { ClipToBounds = false };

        var deckFloor = new Border
        {
            Height = isLargeWorkshop ? 48 : 24,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(0, 0, 0, isLargeWorkshop ? 24 : 17),
            CornerRadius = new CornerRadius(10),
            Background = new LinearGradientBrush(
                Color.FromArgb(0x0A, 0xFF, 0xFF, 0xFF),
                Color.FromArgb(0x1C, 0xFF, 0xFF, 0xFF),
                new Point(0, 0), new Point(0, 1)),
            BorderBrush = FreezeBrush(Color.FromArgb(0x20, 0xFF, 0xFF, 0xFF)),
            BorderThickness = new Thickness(1),
            IsHitTestVisible = false
        };
        stageHost.Children.Add(deckFloor);

        // Use 5-column Grid (NOT UniformGrid!) so scaled 1.28x-1.32x hero sprites & Zzz FX are NEVER layout-clipped (#326)
        var actorsGrid = new Grid
        {
            VerticalAlignment = VerticalAlignment.Stretch,
            Margin = new Thickness(0),
            ClipToBounds = false
        };
        for (int c = 0; c < 5; c++)
        {
            actorsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        }

        _stageRoleSprites.Clear();
        _stageRoleSlots.Clear();
        _stageRoleChips.Clear();
        _stageRoleChipTexts.Clear();
        _stageRoleNameTexts.Clear();

        bool desktopActive = Visibility == Visibility.Visible && IsVisible && !_isFullscreenPaused;
        for (int colIdx = 0; colIdx < AgentRoleCatalog.All.Count; colIdx++)
        {
            var profile = AgentRoleCatalog.All[colIdx];
            var role = profile.Role;
            string shortLabel = role switch
            {
                AgentRoleId.Antigravity => "AGY",
                AgentRoleId.StepCode => "Step",
                _ => profile.DisplayName
            };

            var sprite = new AgentSpriteControl(role, spriteSize);
            sprite.SetActivity(desktopActive);

            // Bottom footer: crisp rounded-rect badge (CornerRadius=5) strictly bounded inside its column so adjacent active mascots NEVER overlap (#330)
            var chipText = new TextBlock
            {
                Text = shortLabel,
                FontSize = isLargeWorkshop ? 9.8 : 8.8,
                FontWeight = FontWeights.Medium,
                Foreground = MutedText,
                TextWrapping = TextWrapping.NoWrap,
                TextTrimming = TextTrimming.CharacterEllipsis,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            Typography.SetNumeralAlignment(chipText, FontNumeralAlignment.Tabular);

            var chip = new Border
            {
                Background = Brushes.Transparent,
                BorderBrush = Brushes.Transparent,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(5),
                Padding = new Thickness(isLargeWorkshop ? 5 : 4, isLargeWorkshop ? 1 : 0.5, isLargeWorkshop ? 5 : 4, isLargeWorkshop ? 1 : 0.5),
                Margin = new Thickness(1, isLargeWorkshop ? 4 : 1, 1, 0),
                HorizontalAlignment = HorizontalAlignment.Center,
                Child = chipText
            };

            TextBlock? separateNameText = null;
            var stack = new StackPanel
            {
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Bottom,
                ClipToBounds = false
            };
            stack.Children.Add(sprite);

            if (isLargeWorkshop)
            {
                separateNameText = new TextBlock
                {
                    Text = shortLabel,
                    FontSize = 10.5,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = MutedText,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    Margin = new Thickness(0, 4, 0, 0)
                };
                stack.Children.Add(separateNameText);
            }
            stack.Children.Add(chip);

            var slot = new Border
            {
                Background = Brushes.Transparent,
                Cursor = Cursors.Hand,
                Padding = new Thickness(0),
                VerticalAlignment = VerticalAlignment.Bottom,
                ClipToBounds = false,
                Child = stack
            };

            slot.MouseEnter += (_, _) =>
            {
                _hoveredStageRole = role;
                _agentPopupHideTimer.Stop();
                sprite.SetHovered(true);
                ScheduleAgentDetailPopover(slot, role);
            };
            slot.MouseLeave += (_, _) =>
            {
                sprite.SetHovered(false);
                if (_hoveredStageRole == role)
                {
                    _hoveredStageRole = null;
                    _pendingPopoverRole = null;
                    _pendingPopoverAnchor = null;
                    _agentPopupShowTimer.Stop();
                    _agentPopupHideTimer.Stop();
                    _agentPopupHideTimer.Start();
                }
            };
            slot.MouseLeftButtonUp += (_, e) =>
            {
                e.Handled = true;
                bool needsHelp = sprite.ActivityState == AgentActivityState.NeedsHelp;
                sprite.TriggerCuteHop(withSparkle: !needsHelp);
                if (needsHelp)
                {
                    if (_services.Herdr.IsHerdrInstalled()) _services.Herdr.LaunchOrFocusHerdr();
                    else _services.Herdr.OpenHerdrWebsite();
                }
            };

            _stageRoleSprites[role] = sprite;
            _stageRoleSlots[role] = slot;
            _stageRoleChips[role] = chip;
            _stageRoleChipTexts[role] = chipText;
            if (separateNameText != null) _stageRoleNameTexts[role] = separateNameText;
            Grid.SetColumn(slot, colIdx);
            actorsGrid.Children.Add(slot);
        }

        stageHost.Children.Add(actorsGrid);

        // Subtle install hint pill shown only if Herdr is not installed
        _stageInstallHintPill = new Border
        {
            Visibility = Visibility.Collapsed,
            Background = FreezeBrush(Color.FromArgb(0xD8, 0x16, 0x18, 0x20)),
            BorderBrush = FreezeBrush(Color.FromArgb(0x48, 0x3D, 0x7F, 0xFF)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(7),
            Padding = new Thickness(9, 3, 9, 3),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Cursor = Cursors.Hand,
            Child = new TextBlock { Text = "安装 Herdr 开启实时协作 ↗", FontSize = 10.5, Foreground = DropTargetLabelBrush }
        };
        _stageInstallHintPill.MouseLeftButtonUp += (_, e) =>
        {
            e.Handled = true;
            _services.Herdr.OpenHerdrWebsite();
        };
        stageHost.Children.Add(_stageInstallHintPill);

        Grid.SetRow(stageHost, 1);
        grid.Children.Add(stageHost);
        return grid;
    }

    private void UpdateAgentStageCard(AgentStageSnapshot snap)
    {
        _latestStageSnapshot = snap;
        if (_stageRoleSprites.Count == 0) return;

        bool anyActive = snap.NeedsHelpRoleCount > 0 || snap.WorkingRoleCount > 0 || snap.Actors.Any(a => a.ActivityState != AgentActivityState.Idle);
        if (anyActive)
        {
            _stageDeepIdleTimer.Stop();
            _isStageDeepIdle = false;
        }
        else if (!_isStageDeepIdle && Visibility == Visibility.Visible && IsVisible && !_isFullscreenPaused)
        {
            if (!_stageDeepIdleTimer.IsEnabled) _stageDeepIdleTimer.Start();
        }

        if (_stageInstallHintPill != null)
            _stageInstallHintPill.Visibility = snap.IsHerdrInstalled ? Visibility.Collapsed : Visibility.Visible;

        if (_herdrAgentsDot != null)
            _herdrAgentsDot.Fill = snap.NeedsHelpRoleCount > 0 ? WarnAmber : (snap.WorkingRoleCount > 0 ? SuccessMint : MutedText);

        if (_herdrAgentsWorkingText != null)
        {
            if (!snap.IsHerdrInstalled)
            {
                _herdrAgentsWorkingText.Text = "Agent 舞台";
                _herdrAgentsWorkingText.Foreground = PrimaryText;
            }
            else if (snap.NeedsHelpRoleCount > 0)
            {
                _herdrAgentsWorkingText.Text = $"{snap.NeedsHelpRoleCount} 位等你协助";
                _herdrAgentsWorkingText.Foreground = WarnAmber;
            }
            else
            {
                _herdrAgentsWorkingText.Text = snap.WorkingRoleCount > 0 ? $"{snap.WorkingRoleCount} 工作中" : "全部待命";
                _herdrAgentsWorkingText.Foreground = PrimaryText;
            }
        }

        if (_herdrAgentsTotalText != null)
        {
            if (snap.NeedsHelpRoleCount > 0 && snap.WorkingRoleCount > 0)
                _herdrAgentsTotalText.Text = $"· {snap.WorkingRoleCount} 工作中";
            else if (snap.ActiveCollabIds.Count >= 2)
                _herdrAgentsTotalText.Text = $"· {snap.ActiveCollabIds.Count} 协作中";
            else if (snap.TotalActiveSessions > 0)
                _herdrAgentsTotalText.Text = $"· {snap.TotalActiveSessions} 任务";
            else
                _herdrAgentsTotalText.Text = string.Empty;
        }

        if (_herdrTokRateText != null)
        {
            bool live = snap.IsRateLive && snap.TotalTokensPerSecond > 0.05;
            _herdrTokRateText.Text = live ? $"{snap.TotalTokensPerSecond:0.0} t/s" : "0.0 t/s";
            _herdrTokRateText.Foreground = live ? DropTargetLabelBrush : MutedText;
        }

        foreach (var actor in snap.Actors)
        {
            bool isHelp = actor.ActivityState == AgentActivityState.NeedsHelp;
            bool isActive = actor.ActivityState != AgentActivityState.Idle;

            if (_stageRoleSprites.TryGetValue(actor.Role, out var sprite))
            {
                sprite.ApplySnapshot(actor, _isStageDeepIdle);
            }

            // Elevate working / help hero above receding idle companions so 1.28x-1.32x sprite & bottom badge never clip (#322)
            if (_stageRoleSlots.TryGetValue(actor.Role, out var slot))
            {
                System.Windows.Controls.Panel.SetZIndex(slot, isHelp ? 20 : (isActive ? 10 : 0));
            }

            string shortName = actor.Role switch
            {
                AgentRoleId.Antigravity => "AGY",
                AgentRoleId.StepCode => "Step",
                _ => actor.DisplayName
            };

            if (_stageRoleChips.TryGetValue(actor.Role, out var chip) &&
                _stageRoleChipTexts.TryGetValue(actor.Role, out var chipTb))
            {
                bool showBadge = isActive || actor.IsLowQuota;
                if (showBadge)
                {
                    string compactStatus;
                    if (isHelp)
                    {
                        compactStatus = string.IsNullOrWhiteSpace(actor.StatusChipText) ? "等你确认" : actor.StatusChipText;
                    }
                    else if (actor.ActivityState == AgentActivityState.Done)
                    {
                        compactStatus = "刚完成";
                    }
                    else if (actor.ActivityState == AgentActivityState.Working)
                    {
                        if (actor.TokensPerSecond >= 1000.0)
                            compactStatus = $"{actor.TokensPerSecond / 1000.0:0.0}k/s";
                        else if (actor.TokensPerSecond >= 1.0)
                            compactStatus = $"{actor.TokensPerSecond:0}t/s";
                        else if (actor.ActiveSessionCount >= 1)
                            compactStatus = $"{actor.ActiveSessionCount}任务";
                        else
                            compactStatus = "工作中";
                    }
                    else
                    {
                        compactStatus = "低额度";
                    }

                    if (isHelp)
                    {
                        chip.Background = FreezeBrush(Color.FromArgb(0x3A, 0xF5, 0x9E, 0x0B));
                        chip.BorderBrush = FreezeBrush(Color.FromArgb(0xB8, 0xF5, 0x9E, 0x0B));
                        chipTb.Foreground = FreezeBrush(Color.FromRgb(0xFD, 0xE6, 0x8A));
                    }
                    else
                    {
                        Color accent = MagicWidgetRenderer.ParseHexColor(actor.AccentHex, Color.FromRgb(0x3D, 0x7F, 0xFF));
                        chip.Background = FreezeBrush(Color.FromArgb(0x2E, accent.R, accent.G, accent.B));
                        chip.BorderBrush = FreezeBrush(Color.FromArgb(0x70, accent.R, accent.G, accent.B));
                        chipTb.Foreground = PrimaryText;
                    }
                    chipTb.FontWeight = FontWeights.SemiBold;
                    chipTb.Text = compactStatus;
                }
                else
                {
                    chip.Background = Brushes.Transparent;
                    chip.BorderBrush = Brushes.Transparent;
                    chipTb.Foreground = MutedText;
                    chipTb.FontWeight = FontWeights.Medium;
                    chipTb.Text = _isStageLargeWorkshop ? "待命中" : shortName;
                }
            }

            if (_stageRoleNameTexts.TryGetValue(actor.Role, out var nameTb))
            {
                nameTb.Foreground = isHelp ? WarnAmber : (isActive ? PrimaryText : MutedText);
                nameTb.FontWeight = isActive ? FontWeights.SemiBold : FontWeights.Medium;
            }
        }

        UpdateAgentCollabFilaments(snap);

        if (_hoveredStageRole.HasValue && AgentDetailPopup.IsOpen)
        {
            PopulateAgentDetailPopover(_hoveredStageRole.Value);
        }
    }

    private void ScheduleAgentDetailPopover(UIElement anchor, AgentRoleId role)
    {
        if (AgentDetailPopup.IsOpen)
        {
            _agentPopupShowTimer.Stop();
            ShowAgentDetailPopoverImmediate(anchor, role);
            return;
        }

        _pendingPopoverAnchor = anchor;
        _pendingPopoverRole = role;
        _agentPopupShowTimer.Stop();
        _agentPopupShowTimer.Start();
    }

    private void ShowAgentDetailPopoverImmediate(UIElement anchor, AgentRoleId role)
    {
        PopulateAgentDetailPopover(role);
        if (!ReferenceEquals(AgentDetailPopup.PlacementTarget, anchor))
        {
            AgentDetailPopup.PlacementTarget = anchor;
        }
        if (!AgentDetailPopup.IsOpen)
        {
            TaoMotion.OpenPopup(AgentDetailPopup, AgentDetailSurface, offsetY: 5.0, origin: new Point(0.5, 1.0));
        }
    }

    private void PopulateAgentDetailPopover(AgentRoleId role)
    {
        var snap = _latestStageSnapshot ?? _services.AgentStage.Latest;
        var actor = snap.Actors.FirstOrDefault(a => a.Role == role);
        var profile = AgentRoleCatalog.Get(role);
        Color accent = MagicWidgetRenderer.ParseHexColor(profile.AccentHex, Color.FromRgb(0x3D, 0x7F, 0xFF));
        var accentBrush = FreezeBrush(accent);

        AgentDetailDot.Fill = accentBrush;
        AgentDetailName.Text = profile.DisplayName;

        if (actor == null)
        {
            AgentDetailStateText.Text = "待命中";
            AgentDetailStateText.Foreground = MutedText;
            AgentDetailStateBadge.Background = FreezeBrush(Color.FromArgb(0x18, 0xFF, 0xFF, 0xFF));
            AgentDetailLowBadge.Visibility = Visibility.Collapsed;
            AgentDetailStatusText.Text = profile.ShortRoleHint;
            AgentDetailSessionsText.Text = "0/0";
            AgentDetailRateText.Text = "0 t/s";
            AgentDetailTokensText.Text = "0";
            AgentDetailQuotaRow.Visibility = Visibility.Collapsed;
            return;
        }

        (string stLabel, Brush stFg, Brush stBg) = actor.ActivityState switch
        {
            AgentActivityState.NeedsHelp => ("等你协助", WarnAmber, FreezeBrush(Color.FromArgb(0x32, 0xF5, 0x9E, 0x0B))),
            AgentActivityState.Working => ("工作中", SuccessMint, FreezeBrush(Color.FromArgb(0x26, 0x3A, 0xD2, 0x9F))),
            AgentActivityState.Done => ("刚完成", DropTargetLabelBrush, FreezeBrush(Color.FromArgb(0x28, 0x3D, 0x7F, 0xFF))),
            _ => ("待命中", SecondaryText, FreezeBrush(Color.FromArgb(0x18, 0xFF, 0xFF, 0xFF)))
        };
        AgentDetailStateText.Text = stLabel;
        AgentDetailStateText.Foreground = stFg;
        AgentDetailStateBadge.Background = stBg;
        AgentDetailLowBadge.Visibility = actor.IsLowQuota ? Visibility.Visible : Visibility.Collapsed;

        AgentDetailStatusText.Text = actor.ActivityState == AgentActivityState.NeedsHelp
            ? $"{(string.IsNullOrWhiteSpace(actor.DetailStatusText) ? "等待确认" : actor.DetailStatusText)} · 点击立即处理"
            : (string.IsNullOrWhiteSpace(actor.DetailStatusText) ? profile.ShortRoleHint : actor.DetailStatusText);
        AgentDetailSessionsText.Text = $"{actor.ActiveSessionCount}/{actor.TotalSessionCount}";
        AgentDetailRateText.Text = actor.TokensPerSecond > 0.05 ? $"{actor.TokensPerSecond:0.0} t/s" : "0 t/s";
        AgentDetailTokensText.Text = FormatTokenCompact(actor.TodayTokens);

        if (actor.QuotaRemainingPercent.HasValue)
        {
            double pct = Math.Clamp(actor.QuotaRemainingPercent.Value, 0.0, 100.0);
            AgentDetailQuotaRow.Visibility = Visibility.Visible;
            AgentDetailQuotaPctText.Text = $"剩余额度 {pct:0}%";
            AgentDetailQuotaResetText.Text = actor.QuotaResetText ?? string.Empty;
            AgentDetailQuotaFill.Width = Math.Round(186.0 * (pct / 100.0));
            AgentDetailQuotaFill.Background = pct <= 10.0 ? DangerRed : (pct <= 25.0 ? WarnAmber : accentBrush);
        }
        else
        {
            AgentDetailQuotaRow.Visibility = Visibility.Collapsed;
        }
    }

    private void UpdateAgentCollabFilaments(AgentStageSnapshot snap)
    {
        if (!TaoMotion.IsMotionEnabled || Visibility != Visibility.Visible || !IsVisible || _isFullscreenPaused ||
            _herdrAgentsCardFrame == null || snap.CollabLinks.Count == 0)
        {
            AgentFlowLayer.UpdateCollabFilaments(Array.Empty<(Point, Point, string)>());
            return;
        }

        // Defer coordinate resolution until layout is updated if slots have not measured yet
        if (!TryGetAnchorCenter(_herdrAgentsCardFrame, out _))
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
            {
                if (_latestStageSnapshot != null) PushCollabFilamentsNow(_latestStageSnapshot);
            });
            return;
        }
        PushCollabFilamentsNow(snap);
    }

    private void PushCollabFilamentsNow(AgentStageSnapshot snap)
    {
        var links = new List<(Point From, Point To, string AccentHex)>();
        foreach (var link in snap.CollabLinks)
        {
            if (_stageRoleSlots.TryGetValue(link.From, out var fromEl) &&
                _stageRoleSlots.TryGetValue(link.To, out var toEl) &&
                TryGetAnchorCenter(fromEl, out var pFrom, yFrac: 0.45) &&
                TryGetAnchorCenter(toEl, out var pTo, yFrac: 0.45))
            {
                string hex = AgentRoleCatalog.Get(link.From).AccentHex;
                links.Add((pFrom, pTo, hex));
            }
        }
        AgentFlowLayer.UpdateCollabFilaments(links);
    }

    private void HandleAgentFlowPulse(AgentFlowPulse pulse)
    {
        bool active = Visibility == Visibility.Visible && IsVisible && !_isFullscreenPaused;
        if (!active || !TaoMotion.IsMotionEnabled) return;
        if (_herdrAgentsCardFrame == null) return;

        FrameworkElement? stageAnchor = _stageRoleSlots.TryGetValue(pulse.Role, out var slot) ? slot : _herdrAgentsCardFrame;
        if (!TryGetAnchorCenter(stageAnchor, out var stagePt, yFrac: 0.48)) return;

        if (pulse.Kind == AgentFlowKind.QuotaToStage)
        {
            FrameworkElement? quotaAnchor = _quotaRoleAnchors.TryGetValue(pulse.Role, out var qRing) ? qRing : _herdrQuotaCardFrame;
            if (quotaAnchor != null && TryGetAnchorCenter(quotaAnchor, out var quotaPt))
            {
                AgentFlowLayer.EmitEnergyPulse(
                    quotaPt,
                    stagePt,
                    pulse.AccentHex,
                    pulse.ParticleCount,
                    pulse.Intensity,
                    onArrive: () => FlashCardReceiveGlow(_herdrAgentsCardFrame, null, pulse.AccentHex));
            }
            else
            {
                // Graceful single-card degradation when Quota card is hidden or on another page
                FlashCardReceiveGlow(_herdrAgentsCardFrame, null, pulse.AccentHex);
            }
        }
        else if (pulse.Kind == AgentFlowKind.StageToTokens)
        {
            FrameworkElement? tokenAnchor = _tokensBarHost ?? (FrameworkElement?)_codingTokensCardFrame;
            if (tokenAnchor != null && TryGetAnchorCenter(tokenAnchor, out var tokenPt))
            {
                AgentFlowLayer.EmitEnergyPulse(
                    stagePt,
                    tokenPt,
                    pulse.AccentHex,
                    pulse.ParticleCount,
                    pulse.Intensity,
                    onArrive: () => FlashCardReceiveGlow(_codingTokensCardFrame, _tokensBarHost, pulse.AccentHex));
            }
            else
            {
                // Graceful single-card degradation when CodingTokens card is hidden
                FlashCardReceiveGlow(_herdrAgentsCardFrame, null, pulse.AccentHex);
            }
        }
    }

    private bool TryGetAnchorCenter(FrameworkElement? el, out Point pt, double xFrac = 0.5, double yFrac = 0.5)
    {
        pt = default;
        if (el == null || !el.IsVisible || el.ActualWidth <= 0 || el.ActualHeight <= 0) return false;
        try
        {
            if (PresentationSource.FromVisual(el) == null || PresentationSource.FromVisual(AgentFlowLayer) == null)
                return false;
            pt = el.TranslatePoint(new Point(el.ActualWidth * xFrac, el.ActualHeight * yFrac), AgentFlowLayer);
            return double.IsFinite(pt.X) && double.IsFinite(pt.Y);
        }
        catch
        {
            return false;
        }
    }

    private void FlashCardReceiveGlow(Border? cardFrame, Border? innerBar, string accentHex)
    {
        if (!TaoMotion.IsMotionEnabled || cardFrame == null || !cardFrame.IsVisible) return;

        if (TryGetOverlayBounds(cardFrame, out var cardBounds))
        {
            AgentFlowLayer.EmitReceiveGlow(cardBounds, accentHex, cornerRadius: 21.0);
        }

        if (innerBar != null && TryGetOverlayBounds(innerBar, out var barBounds))
        {
            AgentFlowLayer.EmitReceiveGlow(barBounds, accentHex, cornerRadius: 3.0);
        }
    }

    private bool TryGetOverlayBounds(FrameworkElement? el, out Rect bounds)
    {
        bounds = default;
        if (el == null || !el.IsVisible || el.ActualWidth <= 0 || el.ActualHeight <= 0) return false;
        try
        {
            if (PresentationSource.FromVisual(el) == null || PresentationSource.FromVisual(AgentFlowLayer) == null)
                return false;
            Point topLeft = el.TranslatePoint(new Point(0, 0), AgentFlowLayer);
            if (!double.IsFinite(topLeft.X) || !double.IsFinite(topLeft.Y)) return false;
            bounds = new Rect(topLeft.X, topLeft.Y, el.ActualWidth, el.ActualHeight);
            return true;
        }
        catch
        {
            return false;
        }
    }

    // ---------- Card 10: Local All-Coding-Agent Token Usage (Today / Month / Total, Independent of Herdr) ----------
    private UIElement BuildCodingTokensWideCard()
    {
        var grid = new Grid();
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        // Header
        var header = new DockPanel { Margin = new Thickness(0, 0, 0, 4) };
        var refreshBtn = new Button
        {
            Style = (Style)FindResource("TaoTopBarButtonStyle"),
            Width = 20, Height = 20, Padding = new Thickness(0),
            ToolTip = "重新扫描本地 Coding Agent Token 消耗",
            Content = new MorphIcon { IconName = "RefreshCw", IconSize = 11, Foreground = SecondaryText }
        };
        refreshBtn.Click += (_, _) => _services.CodingTokens.RefreshNow();
        DockPanel.SetDock(refreshBtn, Dock.Right);
        header.Children.Add(refreshBtn);

        var titleStack = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        titleStack.Children.Add(new TextBlock { Text = "Token 消耗", FontSize = 12, FontWeight = FontWeights.SemiBold, Foreground = CardPrimaryText });
        _tokensScanHintText = new TextBlock { Text = "", FontSize = 10, Foreground = MutedText, Margin = new Thickness(6, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        titleStack.Children.Add(_tokensScanHintText);
        header.Children.Add(titleStack);
        Grid.SetRow(header, 0);
        grid.Children.Add(header);

        // Middle 3-column Tabular KPI strip (Today / Month / Total)
        var kpiGrid = new UniformGrid { Columns = 3, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 2, 0, 6) };
        _tokensTodayText = AddTokenKpiCell(kpiGrid, "今日", PrimaryText);
        _tokensMonthText = AddTokenKpiCell(kpiGrid, "本月", CardPrimaryText);
        _tokensTotalText = AddTokenKpiCell(kpiGrid, "累计总计", SecondaryText);
        Grid.SetRow(kpiGrid, 1);
        grid.Children.Add(kpiGrid);

        // Bottom: Multi-segment proportion bar + top agent legend
        var bottom = new StackPanel();
        var barHost = new Border
        {
            Height = 5,
            CornerRadius = new CornerRadius(2.5),
            Background = FreezeBrush(Color.FromArgb(0x1E, 0xFF, 0xFF, 0xFF)),
            ClipToBounds = true,
            Margin = new Thickness(0, 0, 0, 5)
        };
        _tokensBarHost = barHost;
        _tokensBarGrid = new Grid();
        barHost.Child = _tokensBarGrid;

        _tokensLegendPanel = new WrapPanel { Orientation = Orientation.Horizontal };
        bottom.Children.Add(barHost);
        bottom.Children.Add(_tokensLegendPanel);
        Grid.SetRow(bottom, 2);
        grid.Children.Add(bottom);

        return grid;
    }

    private static TextBlock AddTokenKpiCell(UniformGrid parent, string label, Brush valueBrush)
    {
        var sp = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        var val = new TextBlock
        {
            Text = "0",
            FontSize = 17,
            FontWeight = FontWeights.SemiBold,
            Foreground = valueBrush
        };
        Typography.SetNumeralAlignment(val, FontNumeralAlignment.Tabular);
        sp.Children.Add(val);
        sp.Children.Add(new TextBlock { Text = label, FontSize = 10, Foreground = MutedText, Margin = new Thickness(0, 1, 0, 0) });
        parent.Children.Add(sp);
        return val;
    }

    private void UpdateCodingTokensCard(CodingTokenUsageSnapshot snap)
    {
        if (_tokensTodayText == null) return;

        if (_tokensScanHintText != null)
        {
            if (snap.IsScanning)
            {
                _tokensScanHintText.Text = "扫描中…";
                _tokensScanHintText.ToolTip = null;
            }
            else
            {
                string countPart = snap.ScannedFilesCount > 0 ? $"{snap.ScannedFilesCount} 会话" : string.Empty;
                string remotePart = snap.IncludesRemoteMachines ? "含远端" : string.Empty;
                _tokensScanHintText.Text = !string.IsNullOrEmpty(countPart) && !string.IsNullOrEmpty(remotePart)
                    ? $"{countPart} · {remotePart}"
                    : (!string.IsNullOrEmpty(countPart) ? countPart : remotePart);
                _tokensScanHintText.ToolTip = snap.IncludesRemoteMachines
                    ? $"已汇总本机 {snap.ScannedFilesCount} 个会话及 {Math.Max(1, snap.RemoteMachineCount)} 台 Herdr 远端开发机用量（已去重）"
                    : null;
            }
        }

        _tokensTodayText.Text = FormatTokenCompact(snap.TodayTokens);
        if (_tokensMonthText != null) _tokensMonthText.Text = FormatTokenCompact(snap.MonthTokens);
        if (_tokensTotalText != null) _tokensTotalText.Text = FormatTokenCompact(snap.TotalTokens);

        if (_tokensBarGrid == null || _tokensLegendPanel == null) return;
        _tokensBarGrid.ColumnDefinitions.Clear();
        _tokensBarGrid.Children.Clear();
        _tokensLegendPanel.Children.Clear();

        var agents = snap.ByAgent.Where(a => a.TotalTokens > 0).Take(4).ToList();
        if (agents.Count == 0)
        {
            _tokensLegendPanel.Children.Add(new TextBlock { Text = "暂无本地 AI 编程用量记录", FontSize = 10, Foreground = MutedText });
            return;
        }

        for (int i = 0; i < agents.Count; i++)
        {
            var ag = agents[i];
            var brush = AgentBarBrushes[i % AgentBarBrushes.Length];
            double weight = Math.Max(1.0, ag.TotalSharePercent);
            _tokensBarGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(weight, GridUnitType.Star) });

            var seg = new Border { Background = brush, Margin = i > 0 ? new Thickness(1, 0, 0, 0) : new Thickness(0) };
            Grid.SetColumn(seg, i);
            _tokensBarGrid.Children.Add(seg);

            var chip = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Margin = new Thickness(0, 0, 8, 0),
                Background = Brushes.Transparent,
                ToolTip = $"{ag.AgentName}\n今日: {FormatTokenCompact(ag.TodayTokens)} · 本月: {FormatTokenCompact(ag.MonthTokens)} · 累计: {FormatTokenCompact(ag.TotalTokens)}"
            };
            chip.Children.Add(new Ellipse { Width = 5.5, Height = 5.5, Fill = brush, Margin = new Thickness(0, 0, 4, 0), VerticalAlignment = VerticalAlignment.Center });
            string shareLabel = ag.TotalTokens > 0 && ag.TotalSharePercent < 1.0
                ? "<1%"
                : $"{ag.TotalSharePercent:0}%";
            chip.Children.Add(new TextBlock
            {
                Text = $"{ag.AgentName} {shareLabel}",
                FontSize = 9.5,
                Foreground = SecondaryText
            });
            _tokensLegendPanel.Children.Add(chip);
        }
    }

    private static string FormatTokenCompact(long tokens)
    {
        if (tokens >= 1_000_000_000L) return $"{tokens / 1_000_000_000.0:0.00}B";
        if (tokens >= 100_000_000L) return $"{tokens / 1_000_000.0:0}M";
        if (tokens >= 1_000_000L) return $"{tokens / 1_000_000.0:0.0}M";
        if (tokens >= 10_000L) return $"{tokens / 1_000.0:0}K";
        if (tokens >= 1_000L) return $"{tokens / 1_000.0:0.0}K";
        return tokens.ToString();
    }

    // ---------- Card 11: Optional 17x8 (295x139 DIP) Desktop Magic Creator Card + Materialization Animation ----------

    private UIElement BuildMagicCreatorWideCard()
    {
        var grid = new Grid();
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        // Row 0: Header — Sparkles + "Magic 小组件" + Right Agent Pill Dropdown (Icon + Name + Chevron)
        var header = new DockPanel { Margin = new Thickness(0, 0, 0, 7) };

        var pillContent = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        _magicCreatorAgentIcon = new AgentBrandIcon { Provider = MagicProvider.Agy, IconSize = 14, Margin = new Thickness(0, 0, 5, 0) };
        _magicCreatorAgentLabel = new TextBlock { Text = "自动", FontSize = 11, FontWeight = FontWeights.Medium, Foreground = CardPrimaryText, VerticalAlignment = VerticalAlignment.Center };
        var chevron = new MorphIcon { IconName = "ChevronDown", IconSize = 10, Foreground = MutedText, Margin = new Thickness(4, 0, 0, 0) };
        pillContent.Children.Add(_magicCreatorAgentIcon);
        pillContent.Children.Add(_magicCreatorAgentLabel);
        pillContent.Children.Add(chevron);

        var agentBtn = new Button
        {
            Style = (Style)FindResource("MagicSubtleButtonStyle"),
            Padding = new Thickness(8, 2.5, 7, 2.5),
            Content = pillContent,
            ToolTip = "选择生成引擎"
        };
        TaoMotion.BindPopupToggle(MagicCreatorAgentPopup, agentBtn, MagicCreatorAgentSurface, offsetY: -5.0,
            beforeOpen: () =>
            {
                RenderMagicCreatorAgentList();
                MagicCreatorAgentPopup.PlacementTarget = agentBtn;
                if (_services.AgentClis.Current.IsDefaultOrEmpty)
                    _ = _services.AgentClis.DetectAsync(forceRefresh: false);
            });
        DockPanel.SetDock(agentBtn, Dock.Right);
        header.Children.Add(agentBtn);

        var titleRow = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        titleRow.Children.Add(new MorphIcon { IconName = "Sparkles", IconSize = 13.5, Foreground = AccentBlue, Margin = new Thickness(0, 0, 6, 0) });
        titleRow.Children.Add(new TextBlock { Text = "魔法面板", FontSize = 12.5, FontWeight = FontWeights.SemiBold, Foreground = CardPrimaryText, VerticalAlignment = VerticalAlignment.Center });
        header.Children.Add(titleRow);

        Grid.SetRow(header, 0);
        grid.Children.Add(header);

        // Row 1: Prompt Input Box (Zero clutter, Enter submits, retains draft across rebuilds)
        var inputFrame = new Border
        {
            Background = FreezeBrush(Color.FromArgb(0x14, 0xFF, 0xFF, 0xFF)),
            BorderBrush = FreezeBrush(Color.FromArgb(0x22, 0xFF, 0xFF, 0xFF)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(9, 6, 9, 6),
            Margin = new Thickness(0, 0, 0, 7)
        };

        var inputHost = new Grid();
        _magicCreatorPlaceholder = new TextBlock
        {
            Text = "输入指令生成组件，或拖入图片生成3D视差壁纸…",
            FontSize = 12,
            Foreground = MutedText,
            IsHitTestVisible = false,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(1, 1, 0, 0),
            Visibility = string.IsNullOrEmpty(_magicCreatorPromptDraft) ? Visibility.Visible : Visibility.Collapsed
        };

        _magicCreatorInputBox = new TextBox
        {
            Text = _magicCreatorPromptDraft,
            AcceptsReturn = false,
            TextWrapping = TextWrapping.Wrap,
            MaxLength = 1000,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Foreground = PrimaryText,
            CaretBrush = AccentBlue,
            FontSize = 12,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            IsEnabled = !_isMagicCreatorCasting
        };
        _magicCreatorInputBox.TextChanged += (_, _) =>
        {
            if (_magicCreatorInputBox == null) return;
            _magicCreatorPromptDraft = _magicCreatorInputBox.Text;
            if (_magicCreatorPlaceholder != null)
                _magicCreatorPlaceholder.Visibility = string.IsNullOrEmpty(_magicCreatorPromptDraft) ? Visibility.Visible : Visibility.Collapsed;
        };
        _magicCreatorInputBox.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter && !_isMagicCreatorCasting)
            {
                e.Handled = true;
                _ = CastMagicFromDesktopCardAsync();
            }
        };

        inputHost.Children.Add(_magicCreatorPlaceholder);
        inputHost.Children.Add(_magicCreatorInputBox);
        inputFrame.Child = inputHost;
        Grid.SetRow(inputFrame, 1);
        grid.Children.Add(inputFrame);

        // Row 2: Three-state Footer (Idle / Casting / Network Auth)
        var footerHost = new Grid();

        // State A: Idle (Quick chips + Cast button, responsive 2-col Grid without hardcoded width)
        _magicCreatorIdleFooter = new Grid();
        _magicCreatorIdleFooter.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        _magicCreatorIdleFooter.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var quickChips = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 8, 0)
        };
        foreach (var (chipLabel, chipPrompt) in new[]
        {
            ("番茄钟", "做一个 25 分钟番茄钟倒计时，带圆环进度、开始/暂停与重置按钮，记录完成轮数"),
            ("喝水", "做一个每日 8 杯水打卡方卡，显示进度环与 +1/重置按钮"),
            ("待办", "做一个桌面待办清单，支持输入框新增与勾选完成")
        })
        {
            var pr = chipPrompt;
            var chip = new Button
            {
                Content = chipLabel,
                Style = (Style)FindResource("MagicSubtleButtonStyle"),
                FontSize = 10.5,
                Padding = new Thickness(8, 3, 8, 3),
                Margin = new Thickness(0, 0, 6, 0)
            };
            chip.Click += (_, e) =>
            {
                e.Handled = true;
                _magicCreatorPromptDraft = pr;
                if (_magicCreatorInputBox != null)
                {
                    _magicCreatorInputBox.Text = pr;
                    _magicCreatorInputBox.Focus();
                    _magicCreatorInputBox.CaretIndex = pr.Length;
                }
            };
            quickChips.Children.Add(chip);
        }
        Grid.SetColumn(quickChips, 0);
        _magicCreatorIdleFooter.Children.Add(quickChips);

        var castContent = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        castContent.Children.Add(new MorphIcon { IconName = "Sparkles", IconSize = 11.5, Foreground = PrimaryText, Margin = new Thickness(0, 0, 5, 0) });
        castContent.Children.Add(new TextBlock { Text = "生成", FontSize = 11.5, FontWeight = FontWeights.SemiBold });

        _magicCreatorCastBtn = new Button
        {
            Style = (Style)FindResource("TaoPrimaryButtonStyle"),
            Padding = new Thickness(12, 4, 12, 4),
            MinHeight = 26,
            Content = castContent
        };
        _magicCreatorCastBtn.Click += (_, e) =>
        {
            e.Handled = true;
            _ = CastMagicFromDesktopCardAsync();
        };
        Grid.SetColumn(_magicCreatorCastBtn, 1);
        _magicCreatorIdleFooter.Children.Add(_magicCreatorCastBtn);

        // State B: Casting ("正在施法…" + Elapsed + Cancel)
        _magicCreatorCastingFooter = new DockPanel { Visibility = Visibility.Collapsed };
        var cancelCastBtn = new Button
        {
            Style = (Style)FindResource("TaoDangerButtonStyle"),
            Padding = new Thickness(10, 3, 10, 3),
            Margin = new Thickness(8, 0, 0, 0),
            FontSize = 11,
            Content = "取消"
        };
        cancelCastBtn.Click += (_, e) =>
        {
            e.Handled = true;
            try { _magicCreatorCts?.Cancel(); } catch { }
        };
        DockPanel.SetDock(cancelCastBtn, Dock.Right);
        _magicCreatorCastingFooter.Children.Add(cancelCastBtn);

        _magicCreatorElapsedText = new TextBlock
        {
            Text = "0.0s",
            FontSize = 11,
            Foreground = MutedText,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(8, 0, 0, 0)
        };
        Typography.SetNumeralAlignment(_magicCreatorElapsedText, FontNumeralAlignment.Tabular);
        DockPanel.SetDock(_magicCreatorElapsedText, Dock.Right);
        _magicCreatorCastingFooter.Children.Add(_magicCreatorElapsedText);

        _magicCreatorStatusText = new TextBlock
        {
            Text = "正在生成…",
            FontSize = 11.5,
            Foreground = DropTargetLabelBrush,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center
        };
        _magicCreatorCastingFooter.Children.Add(_magicCreatorStatusText);

        // State C: Network Authorization Prompt (when generated draft requests HTTPS hosts)
        _magicCreatorNetAuthFooter = new Grid { Visibility = Visibility.Collapsed };
        _magicCreatorNetAuthFooter.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        _magicCreatorNetAuthFooter.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        _magicCreatorNetAuthText = new TextBlock
        {
            Text = "需要联网权限",
            FontSize = 11,
            Foreground = WarnAmber,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 10, 0)
        };
        Grid.SetColumn(_magicCreatorNetAuthText, 0);
        _magicCreatorNetAuthFooter.Children.Add(_magicCreatorNetAuthText);

        var netBtns = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var rejectNetBtn = new Button
        {
            Content = "放弃",
            Style = (Style)FindResource("MagicSubtleButtonStyle"),
            FontSize = 11,
            Padding = new Thickness(9, 3, 9, 3),
            Margin = new Thickness(0, 0, 8, 0)
        };
        rejectNetBtn.Click += (_, e) =>
        {
            e.Handled = true;
            if (_magicCreatorPendingNetDraft != null)
            {
                _services.MagicWidgets.DiscardDraft(_magicCreatorPendingNetDraft.Ticket);
                _magicCreatorPendingNetDraft = null;
            }
            SyncMagicCreatorFooterState();
        };
        var approveNetBtn = new Button
        {
            Content = "允许并上屏",
            Style = (Style)FindResource("TaoPrimaryButtonStyle"),
            FontSize = 11,
            Padding = new Thickness(10, 3, 10, 3)
        };
        approveNetBtn.Click += async (_, e) =>
        {
            e.Handled = true;
            var draft = _magicCreatorPendingNetDraft;
            _magicCreatorPendingNetDraft = null;
            if (draft != null) await CommitAndRevealMagicDraftAsync(draft);
        };
        netBtns.Children.Add(rejectNetBtn);
        netBtns.Children.Add(approveNetBtn);
        Grid.SetColumn(netBtns, 1);
        _magicCreatorNetAuthFooter.Children.Add(netBtns);

        footerHost.Children.Add(_magicCreatorIdleFooter);
        footerHost.Children.Add(_magicCreatorCastingFooter);
        footerHost.Children.Add(_magicCreatorNetAuthFooter);
        Grid.SetRow(footerHost, 2);
        grid.Children.Add(footerHost);

        UpdateMagicCreatorAgentPill();
        SyncMagicCreatorFooterState();

        var curClis = _services.AgentClis.Current;
        bool needDetect = curClis.IsDefaultOrEmpty
            || curClis.Any(c => c.Availability == MagicAvailability.Probing)
            || !curClis.Any(c => c.Availability == MagicAvailability.Ready);
        if (needDetect)
        {
            _ = _services.AgentClis.DetectAsync(forceRefresh: false);
        }

        return grid;
    }

    private void OnMagicCreatorClisChanged(ImmutableArray<AgentCliInfo> _) => Dispatcher.BeginInvoke(() =>
    {
        UpdateMagicCreatorAgentPill();
        if (MagicCreatorAgentPopup.IsOpen) RenderMagicCreatorAgentList();
    });

    private static string GetProviderShortName(MagicProvider provider) => provider switch
    {
        MagicProvider.Agy => "agy",
        MagicProvider.Codex => "codex",
        MagicProvider.StepCode => "stepcode",
        MagicProvider.Claude => "claude",
        MagicProvider.Gemini => "gemini",
        MagicProvider.Kimi => "kimi",
        _ => "自动"
    };

    private MagicProvider GetMagicCreatorSelectedProvider()
    {
        string pref = _services.Config.Current.MagicWidgets?.PreferredProvider ?? "auto";
        if (!Enum.TryParse<MagicProvider>(pref, ignoreCase: true, out var p)) return MagicProvider.Auto;
        if (p == MagicProvider.Auto) return MagicProvider.Auto;
        var clis = _services.AgentClis.Current;
        if (!clis.IsDefaultOrEmpty && !clis.Any(c => c.Provider == p && c.Availability == MagicAvailability.Ready))
            return MagicProvider.Auto;
        return p;
    }

    private void UpdateMagicCreatorAgentPill()
    {
        if (_magicCreatorAgentLabel == null || _magicCreatorAgentIcon == null) return;
        var clis = _services.AgentClis.Current;
        var readyClis = clis.IsDefault ? new List<AgentCliInfo>() : clis.Where(c => c.Availability == MagicAvailability.Ready).ToList();
        bool anyProbing = clis.IsDefaultOrEmpty || clis.Any(c => c.Availability == MagicAvailability.Probing);

        if (readyClis.Count == 0 && anyProbing)
        {
            _magicCreatorAgentIcon.Provider = MagicProvider.Auto;
            _magicCreatorAgentLabel.Text = "检测引擎…";
            _magicCreatorAgentLabel.Foreground = MenuIconNeutralBrush;
            if (_magicCreatorCastBtn != null) _magicCreatorCastBtn.IsEnabled = false;
            return;
        }

        if (!clis.IsDefaultOrEmpty && readyClis.Count == 0)
        {
            _magicCreatorAgentIcon.Provider = MagicProvider.Auto;
            _magicCreatorAgentLabel.Text = "未安装引擎";
            _magicCreatorAgentLabel.Foreground = WarnAmber;
            if (_magicCreatorCastBtn != null) _magicCreatorCastBtn.IsEnabled = false;
            return;
        }

        var selected = GetMagicCreatorSelectedProvider();
        _magicCreatorAgentLabel.Foreground = CardPrimaryText;
        if (_magicCreatorCastBtn != null) _magicCreatorCastBtn.IsEnabled = !_isMagicCreatorCasting;

        if (selected == MagicProvider.Auto)
        {
            MagicProvider topProvider = readyClis.Count > 0 ? readyClis[0].Provider : MagicProvider.Agy;
            _magicCreatorAgentIcon.Provider = topProvider;
            _magicCreatorAgentLabel.Text = $"自动 · {GetProviderShortName(topProvider)}";
        }
        else
        {
            _magicCreatorAgentIcon.Provider = selected;
            _magicCreatorAgentLabel.Text = GetProviderShortName(selected);
        }
    }

    private void RenderMagicCreatorAgentList()
    {
        MagicCreatorAgentListPanel.Children.Clear();
        var clis = _services.AgentClis.Current;
        var readyClis = clis.IsDefault ? new List<AgentCliInfo>() : clis.Where(c => c.Availability == MagicAvailability.Ready).ToList();
        bool anyProbing = clis.IsDefaultOrEmpty || clis.Any(c => c.Availability == MagicAvailability.Probing);
        var selected = GetMagicCreatorSelectedProvider();

        if (readyClis.Count == 0 && anyProbing)
        {
            MagicCreatorAgentListPanel.Children.Add(new TextBlock
            {
                Text = "正在检测本机 AI 引擎…",
                FontSize = 11.5,
                Foreground = MenuIconNeutralBrush,
                Margin = new Thickness(6, 6, 6, 6)
            });
            _ = _services.AgentClis.DetectAsync(forceRefresh: false);
            return;
        }

        if (!clis.IsDefaultOrEmpty && readyClis.Count == 0)
        {
            var warn = new TextBlock
            {
                Text = "未检测到可用的 AI 工具，请先安装任一引擎",
                FontSize = 11,
                Foreground = WarnAmber,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(6, 4, 6, 8)
            };
            MagicCreatorAgentListPanel.Children.Add(warn);

            var openSetBtn = new Button
            {
                Content = "前往安装指引",
                Style = (Style)FindResource("TaoPrimaryButtonStyle"),
                Padding = new Thickness(10, 4, 10, 4),
                FontSize = 11.5,
                HorizontalAlignment = HorizontalAlignment.Stretch
            };
            openSetBtn.Click += (_, _) =>
            {
                TaoMotion.ClosePopup(MagicCreatorAgentPopup, MagicCreatorAgentSurface, offsetY: -5.0);
                _services.Shell.OpenSettings(SettingsTab.MagicWidgets);
            };
            MagicCreatorAgentListPanel.Children.Add(openSetBtn);
            return;
        }

        string autoSub = readyClis.Count > 0 ? $"优先 {GetProviderShortName(readyClis[0].Provider)}" : "优先 agy";
        AddMagicCreatorAgentOption(MagicProvider.Auto, "自动", autoSub, isReady: true, isSelected: selected == MagicProvider.Auto);

        if (!clis.IsDefault)
        {
            foreach (var c in clis)
            {
                if (c.Provider == MagicProvider.OpenCode) continue;
                bool ready = c.Availability == MagicAvailability.Ready;
                string sub = ready ? (string.IsNullOrWhiteSpace(c.Version) ? "就绪" : c.Version) : c.StatusText;
                AddMagicCreatorAgentOption(c.Provider, c.DisplayName, sub, ready, selected == c.Provider);
            }
        }
    }

    private void AddMagicCreatorAgentOption(MagicProvider provider, string title, string sub, bool isReady, bool isSelected)
    {
        var row = new Border
        {
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(8, 6, 8, 6),
            Margin = new Thickness(0, 1, 0, 1),
            Background = isSelected ? FreezeBrush(Color.FromArgb(0x28, 0x3D, 0x7F, 0xFF)) : Brushes.Transparent,
            Cursor = isReady ? Cursors.Hand : Cursors.Arrow,
            Opacity = isReady ? 1.0 : 0.45
        };

        var dp = new DockPanel { VerticalAlignment = VerticalAlignment.Center };
        var statusDot = new Ellipse
        {
            Width = 6,
            Height = 6,
            Fill = isReady ? SuccessMint : MutedText,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(6, 0, 0, 0)
        };
        DockPanel.SetDock(statusDot, Dock.Right);
        dp.Children.Add(statusDot);

        var subTb = new TextBlock
        {
            Text = sub,
            FontSize = 10.5,
            Foreground = MutedText,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(6, 0, 0, 0)
        };
        DockPanel.SetDock(subTb, Dock.Right);
        dp.Children.Add(subTb);

        var left = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        left.Children.Add(new AgentBrandIcon
        {
            Provider = provider,
            IconSize = 15,
            Margin = new Thickness(0, 0, 8, 0)
        });
        left.Children.Add(new TextBlock
        {
            Text = title,
            FontSize = 12,
            FontWeight = isSelected ? FontWeights.SemiBold : FontWeights.Normal,
            Foreground = PrimaryText,
            TextTrimming = TextTrimming.CharacterEllipsis
        });
        dp.Children.Add(left);

        row.Child = dp;
        if (isReady)
        {
            row.MouseEnter += (_, _) => { if (!isSelected) row.Background = TileHoverBg; };
            row.MouseLeave += (_, _) => { row.Background = isSelected ? FreezeBrush(Color.FromArgb(0x28, 0x3D, 0x7F, 0xFF)) : Brushes.Transparent; };
            row.MouseLeftButtonUp += (_, e) =>
            {
                e.Handled = true;
                TaoMotion.ClosePopup(MagicCreatorAgentPopup, MagicCreatorAgentSurface, offsetY: -5.0);
                _skipRebuildForCreatorProvider = true;
                _services.Config.Update(c => c.MagicWidgets.PreferredProvider = provider.ToString().ToLowerInvariant());
                UpdateMagicCreatorAgentPill();
            };
        }

        MagicCreatorAgentListPanel.Children.Add(row);
    }

    private void MagicCreatorRefreshClis_Click(object sender, RoutedEventArgs e)
    {
        TaoMotion.SpinOnce(MagicCreatorRefreshIcon);
        _ = _services.AgentClis.DetectAsync(forceRefresh: true);
    }

    private void SyncMagicCreatorFooterState(string? transientError = null)
    {
        if (_magicCreatorIdleFooter == null || _magicCreatorCastingFooter == null || _magicCreatorNetAuthFooter == null) return;

        if (_isMagicCreatorCasting)
        {
            _magicCreatorIdleFooter.Visibility = Visibility.Collapsed;
            _magicCreatorNetAuthFooter.Visibility = Visibility.Collapsed;
            _magicCreatorCastingFooter.Visibility = Visibility.Visible;
            if (_magicCreatorInputBox != null) _magicCreatorInputBox.IsEnabled = false;
            StartCreatorGlowPulse();
        }
        else if (_magicCreatorPendingNetDraft != null)
        {
            _magicCreatorIdleFooter.Visibility = Visibility.Collapsed;
            _magicCreatorCastingFooter.Visibility = Visibility.Collapsed;
            _magicCreatorNetAuthFooter.Visibility = Visibility.Visible;
            if (_magicCreatorInputBox != null) _magicCreatorInputBox.IsEnabled = true;
            var hosts = _magicCreatorPendingNetDraft.Permissions.ApprovedUrls.IsDefaultOrEmpty
                ? Array.Empty<string>()
                : _magicCreatorPendingNetDraft.Permissions.ApprovedUrls.Select(u => u.Host).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            var loopbacksDetailed = _magicCreatorPendingNetDraft.Permissions.LoopbackGrants.IsDefaultOrEmpty
                ? Array.Empty<string>()
                : _magicCreatorPendingNetDraft.Permissions.LoopbackGrants
                    .Select(g => $"127.0.0.1:{g.Port} {g.Method} {g.PathPrefix}")
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToArray();
            string label = loopbacksDetailed.Length > 0 && hosts.Length == 0
                ? $"本机接口: {string.Join(", ", loopbacksDetailed)}"
                : $"联网/接口: {string.Join(", ", hosts.Concat(loopbacksDetailed))}";
            if (_magicCreatorNetAuthText != null)
            {
                _magicCreatorNetAuthText.Text = label;
                var tipParts = new List<string>();
                if (hosts.Length > 0) tipParts.Add("允许访问公网只读域名：\n" + string.Join("\n", hosts));
                if (loopbacksDetailed.Length > 0) tipParts.Add("允许调用本机接口：\n" + string.Join("\n", loopbacksDetailed));
                _magicCreatorNetAuthText.ToolTip = tipParts.Count > 0 ? string.Join("\n\n", tipParts) : label;
            }
            StopCreatorGlowPulse();
        }
        else
        {
            _magicCreatorCastingFooter.Visibility = Visibility.Collapsed;
            _magicCreatorNetAuthFooter.Visibility = Visibility.Collapsed;
            _magicCreatorIdleFooter.Visibility = Visibility.Visible;
            if (_magicCreatorInputBox != null) _magicCreatorInputBox.IsEnabled = true;
            StopCreatorGlowPulse();
            if (!string.IsNullOrWhiteSpace(transientError))
            {
                ShowMagicCreatorBriefNotice(transientError, isWarning: true);
            }
        }
    }

    private void ShowMagicCreatorBriefNotice(string message, bool isWarning)
    {
        if (_magicCreatorStatusText == null || _magicCreatorCastingFooter == null || _magicCreatorIdleFooter == null) return;
        _magicCreatorStatusText.Text = message;
        _magicCreatorStatusText.Foreground = isWarning ? WarnAmber : SuccessMint;
        if (_magicCreatorElapsedText != null) _magicCreatorElapsedText.Text = string.Empty;
        _magicCreatorIdleFooter.Visibility = Visibility.Collapsed;
        _magicCreatorCastingFooter.Visibility = Visibility.Visible;

        if (_creatorNoticeTimer == null)
        {
            _creatorNoticeTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2.6) };
            _creatorNoticeTimer.Tick += (_, _) =>
            {
                _creatorNoticeTimer.Stop();
                if (!_isMagicCreatorCasting && _magicCreatorPendingNetDraft == null)
                {
                    if (_magicCreatorStatusText != null)
                    {
                        _magicCreatorStatusText.Foreground = DropTargetLabelBrush;
                        _magicCreatorStatusText.ToolTip = null;
                    }
                    SyncMagicCreatorFooterState();
                }
            };
        }
        _creatorNoticeTimer.Stop();
        _creatorNoticeTimer.Start();
    }

    private void StartCreatorGlowPulse()
    {
        if (_magicCreatorGlowBorder == null) return;
        _magicCreatorGlowBorder.Visibility = Visibility.Visible;
        if (!TaoMotion.IsMotionEnabled)
        {
            _magicCreatorGlowBorder.BeginAnimation(OpacityProperty, null);
            _magicCreatorGlowBorder.Opacity = 0.72;
            return;
        }
        var pulse = new DoubleAnimation(0.28, 0.92, TimeSpan.FromMilliseconds(780))
        {
            AutoReverse = true,
            RepeatBehavior = RepeatBehavior.Forever,
            EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
        };
        _magicCreatorGlowBorder.BeginAnimation(OpacityProperty, pulse);
    }

    private void StopCreatorGlowPulse()
    {
        if (_magicCreatorGlowBorder == null) return;
        _magicCreatorGlowBorder.BeginAnimation(OpacityProperty, null);
        _magicCreatorGlowBorder.Opacity = 0;
        _magicCreatorGlowBorder.Visibility = Visibility.Collapsed;
    }

    /// <summary>
    /// Desktop-wide image drop: dropping an image anywhere on the canvas (not just the creator card)
    /// routes into the parallax wallpaper prompt flow. Non-image payloads are rejected so the shell
    /// never sees a phantom drop target for ordinary file drags.
    /// </summary>
    private void WireDesktopImageDropTarget()
    {
        RootLayer.AllowDrop = true;
        RootLayer.AddHandler(System.Windows.DragDrop.DragOverEvent, new System.Windows.DragEventHandler((_, e) =>
        {
            e.Effects = HasImageFileDrop(e.Data) ? DragDropEffects.Copy : DragDropEffects.None;
            e.Handled = true;
        }), handledEventsToo: true);
        RootLayer.AddHandler(System.Windows.DragDrop.DropEvent, new System.Windows.DragEventHandler((_, e) =>
        {
            string? img = ExtractImageFileDrop(e.Data);
            if (img == null) { e.Handled = true; return; }
            e.Handled = true;
            _pendingWallpaperImagePath = img;
            string auto = "生成3D视差壁纸";
            _magicCreatorPromptDraft = auto;
            if (_magicCreatorInputBox != null)
            {
                _magicCreatorInputBox.Text = auto;
            }
            ShowMagicCreatorBriefNotice("已接收图片，在魔法卡片按回车生成3D视差壁纸", isWarning: false);
        }), handledEventsToo: true);
    }

    private void WireMagicCreatorDropTarget(Border frame)
    {
        frame.AllowDrop = true;
        // handledEventsToo: the embedded TextBox marks drag events handled for its own text-drop
        // logic — without this the card would never see file drags over its largest interactive area.
        frame.AddHandler(System.Windows.DragDrop.DragEnterEvent, new System.Windows.DragEventHandler((_, e) =>
        {
            e.Effects = HasImageFileDrop(e.Data) ? DragDropEffects.Copy : DragDropEffects.None;
            e.Handled = true;
            // Immediate visual feedback on drag-enter: confirms the OLE drag reached the card.
            if (_magicCreatorGlowBorder != null && HasImageFileDrop(e.Data))
            {
                _magicCreatorGlowBorder.Visibility = Visibility.Visible;
                _magicCreatorGlowBorder.Opacity = 0.9;
            }
        }), handledEventsToo: true);
        frame.AddHandler(System.Windows.DragDrop.DragLeaveEvent, new System.Windows.DragEventHandler((_, _) =>
        {
            if (_magicCreatorGlowBorder != null && _pendingWallpaperImagePath == null)
            {
                _magicCreatorGlowBorder.Visibility = Visibility.Collapsed;
            }
        }), handledEventsToo: true);
        frame.AddHandler(System.Windows.DragDrop.DragOverEvent, new System.Windows.DragEventHandler((_, e) =>
        {
            e.Effects = HasImageFileDrop(e.Data) ? DragDropEffects.Copy : DragDropEffects.None;
            e.Handled = true;
        }), handledEventsToo: true);
        frame.AddHandler(System.Windows.DragDrop.DropEvent, new System.Windows.DragEventHandler((_, e) =>
        {
            e.Handled = true;
            string? img = ExtractImageFileDrop(e.Data);
            if (img == null) return;
            _pendingWallpaperImagePath = img;
            // Per spec: dropping an image auto-fills the parallax wallpaper prompt.
            string auto = "生成3D视差壁纸";
            _magicCreatorPromptDraft = auto;
            if (_magicCreatorInputBox != null)
            {
                _magicCreatorInputBox.Text = auto;
                _magicCreatorInputBox.Focus();
                _magicCreatorInputBox.CaretIndex = auto.Length;
            }
            if (_magicCreatorGlowBorder != null && TaoMotion.IsMotionEnabled)
            {
                _magicCreatorGlowBorder.Visibility = Visibility.Visible;
                var flash = new System.Windows.Media.Animation.DoubleAnimation(0.0, 0.85, TimeSpan.FromMilliseconds(180))
                {
                    AutoReverse = true,
                    RepeatBehavior = new RepeatBehavior(2),
                    EasingFunction = new System.Windows.Media.Animation.SineEase { EasingMode = System.Windows.Media.Animation.EasingMode.EaseInOut }
                };
                flash.Completed += (_, _) =>
                {
                    if (_magicCreatorGlowBorder != null) _magicCreatorGlowBorder.Visibility = Visibility.Collapsed;
                };
                _magicCreatorGlowBorder.BeginAnimation(OpacityProperty, flash);
            }
            ShowMagicCreatorBriefNotice("已接收图片，按回车生成3D视差壁纸", isWarning: false);
        }), handledEventsToo: true);
    }

    private static bool HasImageFileDrop(IDataObject data) => ExtractImageFileDrop(data) != null;

    private static string? ExtractImageFileDrop(IDataObject data)
    {
        if (!data.GetDataPresent(DataFormats.FileDrop)) return null;
        if (data.GetData(DataFormats.FileDrop) is not string[] files || files.Length == 0) return null;
        return files.FirstOrDefault(f => File.Exists(f) && Models.Wallpaper.ParallaxImageInput.IsSupportedImagePath(f));
    }

    private static bool IsWallpaperCraftPrompt(string prompt) =>
        prompt.Contains("视差壁纸", StringComparison.OrdinalIgnoreCase)
        || prompt.Contains("3d壁纸", StringComparison.OrdinalIgnoreCase)
        || prompt.Contains("parallax", StringComparison.OrdinalIgnoreCase);

    private async Task CraftWallpaperFromDesktopCardAsync(string prompt)
    {
        _isMagicCreatorCasting = true;
        _isWallpaperCrafting = true;
        _magicCreatorCts?.Dispose();
        _magicCreatorCts = new CancellationTokenSource();
        _magicCreatorWatch.Restart();
        _magicCreatorElapsedTimer ??= CreateMagicCreatorElapsedTimer();
        _magicCreatorElapsedTimer.Start();
        SyncMagicCreatorFooterState();

        var progress = new Progress<Models.Wallpaper.WallpaperCraftProgress>(p =>
        {
            if (_magicCreatorStatusText != null) _magicCreatorStatusText.Text = p.Message;
        });

        try
        {
            string? srcImage = _pendingWallpaperImagePath;
            var result = await _services.WallpaperCraft.CraftAsync(
                new Models.Wallpaper.WallpaperCraftRequest(
                    SourceImagePath: srcImage,
                    TextPrompt: srcImage == null ? prompt : prompt,
                    Intensity: "medium",
                    EnableUpscale: true,
                    RequestedBy: "desktop-creator"),
                progress,
                _magicCreatorCts.Token);

            if (result.Ok && result.WallpaperId != null)
            {
                _services.ParallaxWallpapers.Apply(result.WallpaperId);
                _pendingWallpaperImagePath = null;
                _magicCreatorPromptDraft = string.Empty;
                if (_magicCreatorInputBox != null) _magicCreatorInputBox.Text = string.Empty;
                ShowMagicCreatorBriefNotice("视差壁纸已生成并应用", isWarning: false);
                SyncMagicCreatorFooterState();
            }
            else if (result.Cancelled)
            {
                SyncMagicCreatorFooterState();
            }
            else
            {
                SyncMagicCreatorFooterState(string.IsNullOrWhiteSpace(result.ErrorMessage) ? "壁纸生成失败，请重试" : result.ErrorMessage);
            }
        }
        catch (OperationCanceledException)
        {
            SyncMagicCreatorFooterState();
        }
        catch (Exception ex)
        {
            SyncMagicCreatorFooterState("壁纸生成出现异常");
            if (_magicCreatorStatusText != null) _magicCreatorStatusText.ToolTip = ex.Message;
        }
        finally
        {
            _isMagicCreatorCasting = false;
            _isWallpaperCrafting = false;
            _magicCreatorElapsedTimer?.Stop();
            _magicCreatorWatch.Stop();
        }
    }

    private Task CastMagicFromDesktopCardAsync() =>
        CastMagicFromDesktopCardCoreAsync(allowReaDeepAnalysis: false, allowSmtcOnlyFallback: false);

    private async Task CastMagicFromDesktopCardCoreAsync(bool allowReaDeepAnalysis, bool allowSmtcOnlyFallback)
    {
        if (_isMagicCreatorCasting) return;
        string prompt = (_magicCreatorInputBox?.Text ?? _magicCreatorPromptDraft).Trim();
        if (string.IsNullOrEmpty(prompt))
        {
            if (_magicCreatorInputBox != null)
            {
                TaoMotion.ShakeHorizontal(_magicCreatorInputBox);
                _magicCreatorInputBox.Focus();
            }
            return;
        }

        if (_magicCreatorPendingNetDraft != null)
        {
            _services.MagicWidgets.DiscardDraft(_magicCreatorPendingNetDraft.Ticket);
            _magicCreatorPendingNetDraft = null;
        }

        // Wallpaper branch: a dropped image or an explicit parallax-wallpaper prompt routes to the craft pipeline.
        if (_pendingWallpaperImagePath != null || IsWallpaperCraftPrompt(prompt))
        {
            await CraftWallpaperFromDesktopCardAsync(prompt);
            return;
        }

        _isMagicCreatorCasting = true;
        _magicCreatorCts?.Dispose();
        _magicCreatorCts = new CancellationTokenSource();
        _magicCreatorWatch.Restart();
        _magicCreatorElapsedTimer ??= CreateMagicCreatorElapsedTimer();
        _magicCreatorElapsedTimer.Start();
        if (_magicCreatorStatusText != null)
        {
            _magicCreatorStatusText.Text = allowReaDeepAnalysis ? "深度分析中…" : "正在生成…";
            _magicCreatorStatusText.Foreground = DropTargetLabelBrush;
        }
        if (_magicCreatorElapsedText != null) _magicCreatorElapsedText.Text = "0.0s";
        SyncMagicCreatorFooterState();

        var provider = GetMagicCreatorSelectedProvider();
        var req = new MagicGenerateRequest(
            RequestId: Guid.NewGuid(),
            Provider: provider,
            RequestedSize: null,
            Requirement: prompt,
            AllowReaDeepAnalysis: allowReaDeepAnalysis,
            AllowSmtcOnlyFallback: allowSmtcOnlyFallback);

        var progress = new Progress<MagicGenerationProgress>(p =>
        {
            if (!_isMagicCreatorCasting || _magicCreatorStatusText == null) return;
            _magicCreatorStatusText.Text = p.Phase switch
            {
                MagicPhase.DiscoveringApp => "检索本机应用…",
                MagicPhase.ReaSetup => "配置分析工具…",
                MagicPhase.ReaAnalyzing => "深度分析接口…",
                MagicPhase.Repairing => "微调结构…",
                MagicPhase.FallingBack => "切换引擎…",
                MagicPhase.Validating => "安全校验…",
                _ => p.ActiveProvider.HasValue ? $"正在生成 · {GetProviderShortName(p.ActiveProvider.Value)}" : "正在生成…"
            };
        });

        MagicReaConsentRequest? pendingReaConsent = null;
        try
        {
            var res = await _services.MagicWidgets.GenerateAsync(req, progress, _magicCreatorCts.Token);
            _isMagicCreatorCasting = false;
            _magicCreatorElapsedTimer?.Stop();
            _magicCreatorWatch.Stop();

            if (res.Outcome == MagicOutcome.Ok && res.Draft != null)
            {
                bool needsApproval = !res.Draft.Permissions.ApprovedUrls.IsDefaultOrEmpty
                    || !res.Draft.Permissions.LoopbackGrants.IsDefaultOrEmpty;
                if (needsApproval)
                {
                    _magicCreatorPendingNetDraft = res.Draft;
                    SyncMagicCreatorFooterState();
                }
                else
                {
                    await CommitAndRevealMagicDraftAsync(res.Draft);
                }
            }
            else if (res.Outcome == MagicOutcome.NeedsReaConsent && res.ReaConsent != null && !allowReaDeepAnalysis)
            {
                pendingReaConsent = res.ReaConsent;
                SyncMagicCreatorFooterState();
            }
            else if (res.Outcome == MagicOutcome.Cancelled)
            {
                SyncMagicCreatorFooterState();
            }
            else
            {
                SyncMagicCreatorFooterState(string.IsNullOrWhiteSpace(res.UserMessage) ? "生成失败，请重试" : res.UserMessage);
            }
        }
        catch (OperationCanceledException)
        {
            _isMagicCreatorCasting = false;
            _magicCreatorElapsedTimer?.Stop();
            _magicCreatorWatch.Stop();
            SyncMagicCreatorFooterState();
        }
        catch (Exception ex)
        {
            _isMagicCreatorCasting = false;
            _magicCreatorElapsedTimer?.Stop();
            _magicCreatorWatch.Stop();
            SyncMagicCreatorFooterState("生成过程出现异常，请重试");
            if (_magicCreatorStatusText != null) _magicCreatorStatusText.ToolTip = ex.Message;
        }

        if (pendingReaConsent != null)
        {
            var choice = Magic.MagicReaConsentDialog.ShowPrompt(this, pendingReaConsent);
            if (choice == Magic.ReaConsentChoice.ProceedWithRea)
            {
                await CastMagicFromDesktopCardCoreAsync(allowReaDeepAnalysis: true, allowSmtcOnlyFallback: false);
            }
            else if (choice == Magic.ReaConsentChoice.SmtcOnly)
            {
                await CastMagicFromDesktopCardCoreAsync(allowReaDeepAnalysis: false, allowSmtcOnlyFallback: true);
            }
            else
            {
                ShowMagicCreatorBriefNotice("已取消深度分析", isWarning: false);
            }
        }
    }

    private DispatcherTimer CreateMagicCreatorElapsedTimer()
    {
        var t = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
        t.Tick += (_, _) =>
        {
            if (_isMagicCreatorCasting && _magicCreatorElapsedText != null)
            {
                _magicCreatorElapsedText.Text = $"{_magicCreatorWatch.Elapsed.TotalSeconds:0.0}s";
            }
        };
        return t;
    }

    private async Task CommitAndRevealMagicDraftAsync(MagicDraft draft)
    {
        if (draft.Surface == MagicSurface.Widget)
        {
            // Capture creator card center BEFORE CommitAsync triggers synchronous RebuildCanvas()!
            Point origin = new(ActualWidth * 0.65, ActualHeight * 0.45);
            if (_magicCreatorCardFrame != null)
            {
                double cx = Canvas.GetLeft(_magicCreatorCardFrame);
                double cy = Canvas.GetTop(_magicCreatorCardFrame);
                if (!double.IsNaN(cx) && !double.IsNaN(cy))
                {
                    origin = new Point(cx + _magicCreatorCardFrame.Width * 0.5, cy + _magicCreatorCardFrame.Height * 0.5);
                }
            }
            _pendingMagicReveal = (draft.WidgetId, origin, draft.AccentColor);
        }

        _magicCreatorPromptDraft = string.Empty;
        if (_magicCreatorInputBox != null) _magicCreatorInputBox.Text = string.Empty;

        var commitRes = await _services.MagicWidgets.CommitAsync(new MagicCommitRequest(
            draft.Ticket,
            EnableWidgetsIfDisabled: true,
            ApproveLoopbackGrants: true));
        if (commitRes.Outcome != MagicOutcome.Ok)
        {
            _pendingMagicReveal = null;
            SyncMagicCreatorFooterState(commitRes.ErrorMessage ?? "添加失败");
        }
        else if (draft.Surface == MagicSurface.TopBar)
        {
            if (!_services.Config.Current.TopBar.Enabled)
            {
                try
                {
                    _services.Config.Update(c => c.TopBar.Enabled = true);
                }
                catch (Exception ex)
                {
                    ShowMagicCreatorBriefNotice("已添加组件，但自动开启顶栏失败", isWarning: true);
                    if (_magicCreatorStatusText != null) _magicCreatorStatusText.ToolTip = ex.Message;
                    return;
                }
            }
            ShowMagicCreatorBriefNotice("已添加到顶栏", isWarning: false);
        }
        else if (draft.Surface == MagicSurface.Dock)
        {
            if (!_services.Config.Current.Dock.Enabled)
            {
                try
                {
                    _services.Config.Update(c => c.Dock.Enabled = true);
                }
                catch (Exception ex)
                {
                    ShowMagicCreatorBriefNotice("已添加组件，但自动开启 Dock 失败", isWarning: true);
                    if (_magicCreatorStatusText != null) _magicCreatorStatusText.ToolTip = ex.Message;
                    return;
                }
            }
            ShowMagicCreatorBriefNotice("已添加到 Dock", isWarning: false);
        }
    }

    /// <summary>
    /// Pure WPF hardware-accelerated magical reveal: origin aurora ring + 8 stardust sparks + curved arc flight + BackEase elastic landing.
    /// Automatically cleans up every temporary element on completion -> 0.00% idle CPU/GPU.
    /// </summary>
    private void PlayMagicMaterializeAnimation(Border targetCard, Point originCenter, double targetLeft, double targetTop, double cardW, double cardH, string accentHex)
    {
        if (!TaoMotion.IsMotionEnabled) return;
        int capturedGen = _canvasGen;
        Color accentColor = MagicWidgetRenderer.ParseHexColor(accentHex, Color.FromRgb(0x3D, 0x7F, 0xFF));
        Brush accentBrush = FreezeBrush(accentColor);
        Brush glowFill = FreezeBrush(Color.FromArgb(0x28, accentColor.R, accentColor.G, accentColor.B));

        // 1. Origin expanding stardust ring pulse at Creator Card center
        var ringScale = new ScaleTransform(0.6, 0.6);
        var ring = new Ellipse
        {
            Width = 52,
            Height = 52,
            Stroke = accentBrush,
            StrokeThickness = 2.0,
            Fill = glowFill,
            IsHitTestVisible = false,
            RenderTransformOrigin = new Point(0.5, 0.5),
            RenderTransform = ringScale
        };
        Canvas.SetLeft(ring, originCenter.X - 26);
        Canvas.SetTop(ring, originCenter.Y - 26);
        System.Windows.Controls.Panel.SetZIndex(ring, 9100);
        DesktopCanvas.Children.Add(ring);

        var ringDur = TaoMotion.Duration(TaoDuration.Expressive);
        var easeOut = TaoMotion.EaseOut;
        ringScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.6, 3.2, ringDur) { EasingFunction = easeOut });
        ringScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.6, 3.2, ringDur) { EasingFunction = easeOut });
        var ringFade = new DoubleAnimation(0.9, 0.0, ringDur) { EasingFunction = easeOut };
        ringFade.Completed += (_, _) => DesktopCanvas.Children.Remove(ring);
        ring.BeginAnimation(OpacityProperty, ringFade);

        // 2. 8 subtle glowing stardust sparks bursting from Creator Card center
        for (int i = 0; i < 8; i++)
        {
            double angle = i * (Math.PI * 2.0 / 8.0) + 0.25;
            double dist = 42.0 + (i % 2) * 18.0;
            var sparkTx = new TranslateTransform(0, 0);
            var spark = new Ellipse
            {
                Width = 4.5,
                Height = 4.5,
                Fill = i % 2 == 0 ? PrimaryText : accentBrush,
                IsHitTestVisible = false,
                RenderTransform = sparkTx
            };
            Canvas.SetLeft(spark, originCenter.X - 2.25);
            Canvas.SetTop(spark, originCenter.Y - 2.25);
            System.Windows.Controls.Panel.SetZIndex(spark, 9150);
            DesktopCanvas.Children.Add(spark);

            var sDur = TimeSpan.FromMilliseconds(380 + (i % 3) * 45);
            sparkTx.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(0, Math.Cos(angle) * dist, sDur) { EasingFunction = easeOut });
            sparkTx.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(0, Math.Sin(angle) * dist, sDur) { EasingFunction = easeOut });
            var sFade = new DoubleAnimation(0.95, 0.0, sDur);
            var sparkRef = spark;
            sFade.Completed += (_, _) => DesktopCanvas.Children.Remove(sparkRef);
            spark.BeginAnimation(OpacityProperty, sFade);
        }

        // 3. Curved arc flight + elastic materialization of the real newly-mounted Magic Widget
        double targetCenterX = targetLeft + cardW * 0.5;
        double targetCenterY = targetTop + cardH * 0.5;
        double dx = originCenter.X - targetCenterX;
        double dy = originCenter.Y - targetCenterY;

        var scaleTf = new ScaleTransform(0.22, 0.22);
        var transTf = new TranslateTransform(dx, dy);
        var group = new TransformGroup();
        group.Children.Add(scaleTf);
        group.Children.Add(transTf);

        targetCard.RenderTransformOrigin = new Point(0.5, 0.5);
        targetCard.RenderTransform = group;
        targetCard.Opacity = 0.0;
        System.Windows.Controls.Panel.SetZIndex(targetCard, 9000);

        var flightDur = TaoMotion.Duration(TaoDuration.Expressive);
        var backEase = TaoMotion.SpringSoft;

        var animX = new DoubleAnimation(dx, 0.0, flightDur) { EasingFunction = easeOut };
        var animY = new DoubleAnimationUsingKeyFrames();
        animY.KeyFrames.Add(new DiscreteDoubleKeyFrame(dy, KeyTime.FromTimeSpan(TimeSpan.Zero)));
        animY.KeyFrames.Add(new EasingDoubleKeyFrame(dy * 0.35 - 24.0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(185)), easeOut));
        animY.KeyFrames.Add(new EasingDoubleKeyFrame(0.0, KeyTime.FromTimeSpan(flightDur), easeOut));

        var animSx = new DoubleAnimation(0.22, 1.0, flightDur) { EasingFunction = backEase };
        var animSy = new DoubleAnimation(0.22, 1.0, flightDur) { EasingFunction = backEase };
        var animOp = new DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(220)) { EasingFunction = easeOut };

        animSx.Completed += (_, _) =>
        {
            // Release all temporary animation clocks so idle CPU/GPU = 0.00%
            targetCard.RenderTransform = null;
            targetCard.BeginAnimation(OpacityProperty, null);
            targetCard.Opacity = 1.0;
            System.Windows.Controls.Panel.SetZIndex(targetCard, 0);

            // Guard against stale completion after canvas rebuild (P1-2): never inject orphan halo!
            if (_canvasGen != capturedGen || !DesktopCanvas.Children.Contains(targetCard)) return;

            // Brief luminous landing halo pulse around settled widget
            var halo = new Border
            {
                Width = cardW,
                Height = cardH,
                CornerRadius = new CornerRadius(21),
                BorderBrush = accentBrush,
                BorderThickness = new Thickness(2),
                IsHitTestVisible = false,
                Opacity = 0.85
            };
            Canvas.SetLeft(halo, targetLeft);
            Canvas.SetTop(halo, targetTop);
            System.Windows.Controls.Panel.SetZIndex(halo, 9050);
            DesktopCanvas.Children.Add(halo);

            var haloFade = new DoubleAnimation(0.85, 0.0, TimeSpan.FromMilliseconds(320)) { EasingFunction = easeOut };
            haloFade.Completed += (_, _) => DesktopCanvas.Children.Remove(halo);
            halo.BeginAnimation(OpacityProperty, haloFade);
        };

        transTf.BeginAnimation(TranslateTransform.XProperty, animX);
        transTf.BeginAnimation(TranslateTransform.YProperty, animY);
        scaleTf.BeginAnimation(ScaleTransform.ScaleXProperty, animSx);
        scaleTf.BeginAnimation(ScaleTransform.ScaleYProperty, animSy);
        targetCard.BeginAnimation(OpacityProperty, animOp);
    }

    // ==================== LIVE DATA UPDATERS (Minimal Dirty Repaint) ====================

    private void UpdateClockWidget()
    {
        if (_clockTimeText == null) return;
        var now = DateTime.Now;
        string hm = now.ToString("HH:mm");
        if (hm != _lastClockMinute)
        {
            _lastClockMinute = hm;
            _clockTimeText.Text = hm;
        }

        string dStr = now.ToString("MM/dd");
        if (dStr != _lastClockDate)
        {
            _lastClockDate = dStr;
            if (_clockDateText != null) _clockDateText.Text = dStr;
            if (_clockWeekText != null) _clockWeekText.Text = LunarCalendarHelper.GetWeekdayChinese(now);
        }

        // Align next tick precisely to minute rollover (1 wake/60s instead of every 5s)
        _clockTimer.Interval = TimeSpan.FromMilliseconds(Math.Max(1000, (60 - now.Second) * 1000 - now.Millisecond + 30));
    }

    private async Task RefreshWeatherAsync(bool force)
    {
        try
        {
            string city = _services.Config.Current.Widgets.WeatherCity;
            var info = await _services.Weather.GetWeatherAsync(string.IsNullOrWhiteSpace(city) ? "auto" : city, force);
            _latestWeather = info;
            await Dispatcher.InvokeAsync(() => ApplyWeatherToUi(info));
        }
        catch
        {
            if (_latestWeather == null)
            {
                await Dispatcher.InvokeAsync(() =>
                {
                    if (_weatherCityText != null) _weatherCityText.Text = "天气暂不可用";
                    if (_weatherTempText != null) _weatherTempText.Text = "--°";
                });
            }
        }
    }

    private void ApplyWeatherToUi(WeatherInfo w)
    {
        if (_weatherTempText == null) return;
        double temp = Math.Abs(w.TemperatureC) < 0.5 ? 0 : Math.Round(w.TemperatureC);
        double low = Math.Abs(w.LowTempC) < 0.5 ? 0 : Math.Round(w.LowTempC);
        double high = Math.Abs(w.HighTempC) < 0.5 ? 0 : Math.Round(w.HighTempC);

        if (_weatherCityText != null) _weatherCityText.Text = string.IsNullOrWhiteSpace(w.City) ? "本地" : w.City;
        _weatherTempText.Text = $"{temp:0}° {w.ConditionText}";
        if (_weatherArtHost != null) RenderLayeredWeatherIllustration(_weatherArtHost, w.WeatherKind);
        if (_weatherCardRoot != null)
        {
            _weatherCardRoot.ToolTip = $"{w.City} · {w.ConditionText} · 湿度 {w.HumidityPercent}% · 风速 {w.WindKph:0} km/h · {low:0}°~{high:0}°";
        }
    }

    private void UpdateMetricsWidgets(SystemMetrics m)
    {
        int cpuPct = (int)Math.Round(m.CpuPercent);
        if (cpuPct != _lastCpuPct)
        {
            _lastCpuPct = cpuPct;
            if (_cpuPctText != null)
            {
                _cpuPctText.Text = $"{cpuPct}%";
                _cpuPctText.Foreground = cpuPct >= 92 ? DangerRed : (cpuPct >= 80 ? WarnAmber : PrimaryText);
            }
            if (_cpuSubText != null)
            {
                _cpuSubText.Text = m.CpuClockGhz > 0.1 ? $"{m.CpuClockGhz:0.0} GHz" : $"{m.ProcessCount} 进程";
            }
        }

        int gpuPct = (int)Math.Round(m.GpuPercent);
        if (gpuPct != _lastGpuPct)
        {
            _lastGpuPct = gpuPct;
            if (_gpuPctText != null)
            {
                _gpuPctText.Text = $"{gpuPct}%";
                _gpuPctText.Foreground = gpuPct >= 92 ? DangerRed : (gpuPct >= 80 ? WarnAmber : PrimaryText);
            }
            if (_gpuSubText != null)
            {
                _gpuSubText.Text = $"{m.ThreadCount} 线程";
            }
        }

        int ramPct = (int)Math.Round(m.MemoryPercent);
        if (ramPct != _lastRamPct)
        {
            _lastRamPct = ramPct;
            if (_ramRing != null)
            {
                _ramRing.Percentage = ramPct;
                _ramRing.AccentBrush = ramPct >= 90 ? DangerRed : (ramPct >= 80 ? WarnAmber : AccentBlue);
            }
            if (_ramRingText != null) _ramRingText.Text = $"{ramPct}%";
            if (_ramUsedText != null) _ramUsedText.Text = $"{m.MemoryUsedGb:0.0}G";
            if (_ramTotalText != null) _ramTotalText.Text = $"/{m.MemoryTotalGb:0}G";
        }

        var primaryDisk = m.Disks.FirstOrDefault();
        if (primaryDisk != null)
        {
            int ssdPct = (int)Math.Round(primaryDisk.Percent);
            if (ssdPct != _lastSsdPct)
            {
                _lastSsdPct = ssdPct;
                if (_ssdRing != null)
                {
                    _ssdRing.Percentage = ssdPct;
                    _ssdRing.AccentBrush = ssdPct >= 90 ? DangerRed : (ssdPct >= 80 ? WarnAmber : AccentBlue);
                }
                if (_ssdRingText != null) _ssdRingText.Text = $"{ssdPct}%";
                if (_ssdUsedText != null) _ssdUsedText.Text = $"{primaryDisk.UsedGb:0}G";
                if (_ssdTotalText != null) _ssdTotalText.Text = $"/{primaryDisk.TotalGb:0}G";
            }
        }
    }

    // ==================== CARD MICRO-GRID DRAGGING & CONTEXT MENUS ====================

    private void AttachCardMicroGridDragging(Border cardFrame, DesktopCardConfig card, double u, int totalCols, int totalRows)
    {
        bool pointerDown = false;
        bool dragging = false;
        Point startMouse = default;
        double startX = 0, startY = 0;

        Border? snapPreview = null;
        double cardW = Math.Round(card.SpanCols * u - 10);
        double cardH = Math.Round(card.SpanRows * u - 10);

        // Defer CaptureMouse() strictly until pointer moves > 6px so clicks (FluidOrb, city edit, boost/clean, album) NEVER get swallowed!
        cardFrame.MouseLeftButtonDown += (_, e) =>
        {
            if (_services.Config.Current.Widgets.Locked) return;
            if (e.OriginalSource is DependencyObject dep && IsInteractiveChild(dep)) return;
            TaoMotion.CancelSnap(cardFrame);
            pointerDown = true;
            dragging = false;
            startMouse = e.GetPosition(DesktopCanvas);
            startX = Canvas.GetLeft(cardFrame);
            startY = Canvas.GetTop(cardFrame);
        };

        cardFrame.MouseMove += (_, e) =>
        {
            if (!pointerDown) return;
            if (e.LeftButton != MouseButtonState.Pressed)
            {
                pointerDown = false;
                if (dragging)
                {
                    dragging = false;
                    cardFrame.ReleaseMouseCapture();
                    if (snapPreview != null) { DesktopCanvas.Children.Remove(snapPreview); snapPreview = null; }
                    System.Windows.Controls.Panel.SetZIndex(cardFrame, 0);
                }
                return;
            }

            Point cur = e.GetPosition(DesktopCanvas);
            if (!dragging)
            {
                if (Math.Abs(cur.X - startMouse.X) <= 6 && Math.Abs(cur.Y - startMouse.Y) <= 6) return;
                dragging = true;
                cardFrame.CaptureMouse();
                System.Windows.Controls.Panel.SetZIndex(cardFrame, 50);

                snapPreview = new Border
                {
                    Width = cardFrame.Width > 0 ? cardFrame.Width : cardW,
                    Height = cardFrame.Height > 0 ? cardFrame.Height : cardH,
                    CornerRadius = new CornerRadius(20),
                    Background = FreezeBrush(Color.FromArgb(0x1E, 0x3D, 0x7F, 0xFF)),
                    BorderBrush = FreezeBrush(Color.FromArgb(0x88, 0x3D, 0x7F, 0xFF)),
                    BorderThickness = new Thickness(1.5),
                    IsHitTestVisible = false
                };
                System.Windows.Controls.Panel.SetZIndex(snapPreview, 40);
                DesktopCanvas.Children.Add(snapPreview);
            }

            double nextLeft = Math.Clamp(startX + (cur.X - startMouse.X), MarginLeft, ColToX(Math.Max(0, totalCols - card.SpanCols), u));
            double nextTop = Math.Clamp(startY + (cur.Y - startMouse.Y), MarginTop, RowToY(Math.Max(0, totalRows - card.SpanRows), u));
            Canvas.SetLeft(cardFrame, nextLeft);
            Canvas.SetTop(cardFrame, nextTop);

            if (snapPreview != null)
            {
                int pCol = Math.Clamp((int)Math.Round((nextLeft - MarginLeft) / u), 0, Math.Max(0, totalCols - card.SpanCols));
                int pRow = Math.Clamp((int)Math.Round((nextTop - MarginTop) / u), 0, Math.Max(0, totalRows - card.SpanRows));
                Canvas.SetLeft(snapPreview, ColToX(pCol, u));
                Canvas.SetTop(snapPreview, RowToY(pRow, u));
            }
        };

        cardFrame.MouseLeftButtonUp += (_, _) =>
        {
            pointerDown = false;
            if (!dragging) return;
            dragging = false;
            cardFrame.ReleaseMouseCapture();
            if (snapPreview != null) { DesktopCanvas.Children.Remove(snapPreview); snapPreview = null; }
            System.Windows.Controls.Panel.SetZIndex(cardFrame, 0);

            double fromX = Canvas.GetLeft(cardFrame);
            double fromY = Canvas.GetTop(cardFrame);
            int snapCol = Math.Clamp((int)Math.Round((fromX - MarginLeft) / u), 0, Math.Max(0, totalCols - card.SpanCols));
            int snapRow = Math.Clamp((int)Math.Round((fromY - MarginTop) / u), 0, Math.Max(0, totalRows - card.SpanRows));
            TaoMotion.SnapCanvasElement(cardFrame, fromX, fromY, ColToX(snapCol, u), RowToY(snapRow, u), fromScale: 1.02);
            // Keep right-aligned negative col if snapped near right edge!
            int persistedCol = snapCol >= totalCols - 20 ? (snapCol - totalCols) : snapCol;
            // Preserve live 240ms SnapCanvasElement node without full canvas teardown (R10)
            _skipSelfSnapUntilTick = Environment.TickCount64 + 500;
            _skipSelfSnapConfigCount++;
            try
            {
                _services.Shell.SaveCardGridPosition(card.Id, card.PageId, persistedCol, snapRow, card.SpanCols, card.SpanRows);
                if (card.Type == WidgetCardType.HerdrAgents && _latestStageSnapshot != null)
                {
                    Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
                    {
                        if (_latestStageSnapshot != null) UpdateAgentCollabFilaments(_latestStageSnapshot);
                    });
                }
            }
            catch (Exception ex)
            {
                _skipSelfSnapConfigCount = Math.Max(0, _skipSelfSnapConfigCount - 1);
                TaoLog.Warn("Widgets", $"SaveCardGridPosition failed: {ex.Message}");
                TaoMotion.SnapCanvasElement(cardFrame, Canvas.GetLeft(cardFrame), Canvas.GetTop(cardFrame), startX, startY);
                TaoMotion.ShakeHorizontal(cardFrame);
            }
        };

        cardFrame.LostMouseCapture += (_, _) =>
        {
            if (!pointerDown && !dragging) return;
            pointerDown = false;
            if (snapPreview != null)
            {
                DesktopCanvas.Children.Remove(snapPreview);
                snapPreview = null;
            }
            System.Windows.Controls.Panel.SetZIndex(cardFrame, 0);
            if (dragging)
            {
                dragging = false;
                Canvas.SetLeft(cardFrame, startX);
                Canvas.SetTop(cardFrame, startY);
            }
        };
    }

    private static readonly Brush MenuIconNeutralBrush = FreezeBrush(Color.FromArgb(0xCC, 0xFF, 0xFF, 0xFF));
    private static readonly Brush MenuIconAccentBrush = FreezeBrush(Color.FromRgb(0x59, 0xA4, 0xFF));
    private static readonly Brush MenuIconDangerBrush = FreezeBrush(Color.FromRgb(0xFF, 0x85, 0x89));

    private MenuItem CreateMagicMenuItem(
        string header,
        string? iconName = null,
        Action? onClick = null,
        string? shortcutText = null,
        Brush? iconBrush = null,
        bool isDanger = false,
        bool isEnabled = true)
    {
        var mi = new MenuItem
        {
            Header = header,
            Style = (Style)FindResource(isDanger ? "TaoDangerMenuItemStyle" : "TaoMenuItemStyle"),
            IsEnabled = isEnabled
        };

        if (!string.IsNullOrWhiteSpace(shortcutText))
        {
            mi.InputGestureText = shortcutText;
        }

        if (!string.IsNullOrWhiteSpace(iconName))
        {
            mi.Icon = new MorphIcon
            {
                IconName = iconName,
                IconSize = 14.5,
                StrokeThickness = 1.5,
                Foreground = iconBrush ?? (isDanger ? MenuIconDangerBrush : MenuIconNeutralBrush)
            };
        }

        if (onClick is not null)
        {
            mi.Click += (_, _) => onClick();
        }

        return mi;
    }

    private void RootLayer_ContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        if (RootLayer.ContextMenu is null)
            RootLayer.ContextMenu = new ContextMenu { Style = (Style)FindResource("TaoContextMenuStyle") };

        Point clickPt = Mouse.GetPosition(DesktopCanvas);
        PopulateDesktopEmptyContextMenu(RootLayer.ContextMenu, clickPt);
    }

    private void PopulateDesktopEmptyContextMenu(ContextMenu menu, Point clickPtDip)
    {
        menu.Items.Clear();
        var sepSt = (Style)FindResource("TaoMenuSeparatorStyle");
        var cfg = _services.Config.Current;

        // 1. Creation & Magic Panel (Honor MagicView top cluster)
        menu.Items.Add(CreateMagicMenuItem(
            "魔法面板",
            "Sparkles",
            () => _services.Shell.OpenMagicStudio(),
            iconBrush: MenuIconAccentBrush));

        menu.Items.Add(CreateMagicMenuItem(
            "新建收纳卡",
            "Folder",
            () =>
            {
                var (col, row) = DipToMicroGridCell(clickPtDip);
                _services.DesktopItems.CreateFileCard("桌面收纳卡", _currentPage, Math.Max(0, col), Math.Max(0, row));
            }));

        var newSub = CreateMagicMenuItem("新建", "Plus");
        newSub.Items.Add(CreateMagicMenuItem("文件夹", "Folder", () => CreateAndPromptRename(isFolder: true)));
        newSub.Items.Add(CreateMagicMenuItem("文本文档 (.txt)", "PenLine", () => CreateAndPromptRename(isFolder: false, "新建文本文档", ".txt")));
        newSub.Items.Add(CreateMagicMenuItem("Markdown 笔记 (.md)", "Newspaper", () => CreateAndPromptRename(isFolder: false, "新建笔记", ".md")));
        menu.Items.Add(newSub);

        menu.Items.Add(new Separator { Style = sepSt });

        // 2. Desktop Organization & Quick Actions
        var sortMode = cfg.DesktopZones.SortMode;
        var organizeSub = CreateMagicMenuItem("整理与排序", "LayoutGrid");
        organizeSub.Items.Add(CreateMagicMenuItem("自动对齐到网格", "LayoutGrid", () => _services.DesktopItems.AutoAlignDesktopIcons()));
        organizeSub.Items.Add(new Separator { Style = sepSt });
        organizeSub.Items.Add(CreateMagicMenuItem(
            "智能默认排序",
            sortMode == DesktopSortMode.Default ? "Check" : null,
            () => _services.DesktopItems.ApplySortMode(DesktopSortMode.Default),
            iconBrush: MenuIconAccentBrush));
        organizeSub.Items.Add(CreateMagicMenuItem(
            "按名称排序",
            sortMode == DesktopSortMode.Name ? "Check" : null,
            () => _services.DesktopItems.ApplySortMode(DesktopSortMode.Name),
            iconBrush: MenuIconAccentBrush));
        organizeSub.Items.Add(CreateMagicMenuItem(
            "按修改时间排序",
            sortMode == DesktopSortMode.ModifiedDesc ? "Check" : null,
            () => _services.DesktopItems.ApplySortMode(DesktopSortMode.ModifiedDesc),
            iconBrush: MenuIconAccentBrush));
        organizeSub.Items.Add(CreateMagicMenuItem(
            "按类型分组排序",
            sortMode == DesktopSortMode.Category ? "Check" : null,
            () => _services.DesktopItems.ApplySortMode(DesktopSortMode.Category),
            iconBrush: MenuIconAccentBrush));
        organizeSub.Items.Add(new Separator { Style = sepSt });
        var resetMi = CreateMagicMenuItem("重置默认布局", "RotateCcw");
        TaoMotion.BindMenuItemConfirm(resetMi, "重置默认布局", "再点确认重置", () => _services.Shell.ResetDesktopLayoutToDefault());
        organizeSub.Items.Add(resetMi);
        menu.Items.Add(organizeSub);

        menu.Items.Add(CreateMagicMenuItem(
            "搜索桌面文件",
            "Search",
            () => OpenDesktopSearch(string.Empty),
            shortcutText: "Ctrl+Space"));

        menu.Items.Add(CreateMagicMenuItem(
            "刷新桌面",
            "RefreshCw",
            () => _services.DesktopItems.RefreshNow(),
            shortcutText: "F5"));

        menu.Items.Add(CreateMagicMenuItem(
            cfg.Widgets.Locked ? "解锁桌面卡片拖动" : "锁定桌面卡片位置",
            "Lock",
            () => _services.Config.Update(c => c.Widgets.Locked = !c.Widgets.Locked)));

        menu.Items.Add(new Separator { Style = sepSt });

        // 3. Appearance & System Shortcuts (replaces Win11 default desktop menu completely!)
        var wallpaperSub = CreateMagicMenuItem("壁纸与外观", "Image");
        wallpaperSub.Items.Add(CreateMagicMenuItem(
            cfg.Wallpaper.Enabled ? "关闭动态壁纸" : "开启动态壁纸",
            cfg.Wallpaper.Enabled ? "Pause" : "Play",
            () => _services.Shell.ToggleModule("wallpaper")));
        wallpaperSub.Items.Add(CreateMagicMenuItem(
            "Orbit Wave · OLED 丝带",
            "Sparkles",
            () => _services.Config.Update(c =>
            {
                c.Wallpaper.Enabled = true;
                c.Wallpaper.PresetId = WallpaperPresets.OrbitWave;
                c.Wallpaper.CustomMediaPath = null;
            })));
        wallpaperSub.Items.Add(CreateMagicMenuItem(
            "流体极光 · WebGL",
            "Image",
            () => _services.Config.Update(c =>
            {
                c.Wallpaper.Enabled = true;
                c.Wallpaper.PresetId = WallpaperPresets.WebGlFluid;
                c.Wallpaper.CustomMediaPath = null;
            })));
        wallpaperSub.Items.Add(CreateMagicMenuItem(
            "选择本地壁纸文件...",
            "Folder",
            () => _services.Shell.PickWallpaperMediaFile()));
        wallpaperSub.Items.Add(CreateMagicMenuItem(
            "壁纸库与外观设置...",
            "SlidersHorizontal",
            () => _services.Shell.OpenSettings(SettingsTab.Wallpaper)));
        menu.Items.Add(wallpaperSub);

        menu.Items.Add(CreateMagicMenuItem(
            "在桌面打开终端",
            "Keyboard",
            () => _services.DesktopItems.OpenTerminalHere()));

        menu.Items.Add(CreateMagicMenuItem(
            "显示设置",
            "Monitor",
            () => _services.TopBarStatus.OpenSettingsUri("ms-settings:display")));

        menu.Items.Add(CreateMagicMenuItem(
            "个性化",
            "SlidersHorizontal",
            () => _services.TopBarStatus.OpenSettingsUri("ms-settings:personalization")));

        menu.Items.Add(new Separator { Style = sepSt });

        menu.Items.Add(CreateMagicMenuItem(
            "TaoView 设置中心...",
            "ControlCenter",
            () => _services.Shell.OpenSettings(SettingsTab.Widgets)));
    }

    private (int Col, int Row) DipToMicroGridCell(Point pt)
    {
        double u = Math.Max(12.0, _services.Config.Current.DesktopZones.MicroGridUnitDip);
        int col = Math.Max(0, (int)Math.Round((pt.X - 24.0) / u));
        int row = Math.Max(0, (int)Math.Round((pt.Y - 16.0) / u));
        return (col, row);
    }

    private void CreateAndPromptRename(bool isFolder, string baseName = "新建文件夹", string ext = ".txt")
    {
        string? createdPath = isFolder
            ? _services.DesktopItems.CreateNewFolder(baseName)
            : _services.DesktopItems.CreateNewFile(baseName, ext);

        if (string.IsNullOrWhiteSpace(createdPath)) return;

        var createdItem = _services.DesktopItems.Items.FirstOrDefault(
            x => string.Equals(x.FullPath, createdPath, StringComparison.OrdinalIgnoreCase));
        if (createdItem != null)
        {
            ShowFrostedRenameDialog(createdItem);
        }
    }

    private ContextMenu BuildCardContextMenu(DesktopCardConfig card)
    {
        var menu = new ContextMenu { Style = (Style)FindResource("TaoContextMenuStyle") };
        var sepSt = (Style)FindResource("TaoMenuSeparatorStyle");

        if (card.Type == WidgetCardType.RamSsd)
        {
            menu.Items.Add(CreateMagicMenuItem(
                "释放系统内存（立即加速）",
                "Zap",
                async () => await RunRamOptimizeAsync(),
                iconBrush: MenuIconAccentBrush));
            menu.Items.Add(CreateMagicMenuItem(
                "安全清理系统缓存（SSD）",
                "Trash2",
                async () => await RunDiskCleanAsync()));
            menu.Items.Add(new Separator { Style = sepSt });
        }

        if (card.Type == WidgetCardType.MagicWidget && Guid.TryParse(card.MagicWidgetId, out var magicId))
        {
            var entry = _services.MagicWidgets.Installed.FirstOrDefault(x => x.WidgetId == magicId);

            menu.Items.Add(CreateMagicMenuItem(
                "微调 / 重新生成...",
                "Sparkles",
                () => _services.Shell.OpenMagicStudio(editWidgetId: magicId),
                iconBrush: MenuIconAccentBrush));

            var resizeMi = CreateMagicMenuItem("切换卡片尺寸", "LayoutGrid");
            foreach (var sz in new[] { MagicSize.Square8, MagicSize.Wide17x8, MagicSize.Square17 })
            {
                var targetSize = sz;
                bool isCurrent = entry?.Size == targetSize;
                resizeMi.Items.Add(CreateMagicMenuItem(
                    targetSize.ToDisplayLabel(),
                    isCurrent ? "Check" : null,
                    async () => await _services.MagicWidgets.ChangeAsync(new MagicChangeRequest(magicId, MagicEdit.Resize, targetSize)),
                    iconBrush: MenuIconAccentBrush,
                    isEnabled: !isCurrent));
            }
            menu.Items.Add(resizeMi);

            if (entry?.HasDataSources == true)
            {
                menu.Items.Add(CreateMagicMenuItem(
                    "立即刷新数据源",
                    "RefreshCw",
                    async () => await _services.MagicWidgets.ChangeAsync(new MagicChangeRequest(magicId, MagicEdit.RefreshSources))));
            }

            var resetStateMi = CreateMagicMenuItem("重置卡片数据", "RotateCcw");
            TaoMotion.BindMenuItemConfirm(resetStateMi, "重置卡片数据", "再点重置",
                () => _services.MagicWidgets.ChangeAsync(new MagicChangeRequest(magicId, MagicEdit.ResetState)));
            menu.Items.Add(resetStateMi);

            menu.Items.Add(CreateMagicMenuItem(
                "查看组件详情与权限...",
                "SlidersHorizontal",
                async () =>
                {
                    var res = await _services.MagicWidgets.InspectAsync(magicId);
                    if (res.Outcome == MagicOutcome.Ok && res.Value != null)
                    {
                        new MagicInspectDialog(res.Value).ShowDialog();
                    }
                }));

            menu.Items.Add(CreateMagicMenuItem(
                "新建魔法组件...",
                "Plus",
                () => _services.Shell.OpenMagicStudio()));

            menu.Items.Add(CreateMagicMenuItem(
                _services.Config.Current.Widgets.Locked ? "解锁小组件拖动" : "锁定小组件位置",
                "Lock",
                () => _services.Config.Update(c => c.Widgets.Locked = !c.Widgets.Locked)));

            menu.Items.Add(new Separator { Style = sepSt });

            menu.Items.Add(CreateMagicMenuItem(
                "隐藏此卡片",
                "Moon",
                async () => await _services.MagicWidgets.ChangeAsync(new MagicChangeRequest(magicId, MagicEdit.Hide))));

            var delMagicMi = CreateMagicMenuItem("移除组件", "Trash2", isDanger: true);
            TaoMotion.BindMenuItemConfirm(delMagicMi, "移除组件", "再点确认移除",
                () => _services.MagicWidgets.ChangeAsync(new MagicChangeRequest(magicId, MagicEdit.Delete)));
            menu.Items.Add(delMagicMi);

            return menu;
        }

        if (card.Type == WidgetCardType.PhotoAlbum)
        {
            menu.Items.Add(CreateMagicMenuItem(
                "选择单张照片...",
                "Image",
                () =>
                {
                    string? picked = _services.Shell.PickAlbumImageOrFolder(pickFolder: false);
                    if (!string.IsNullOrEmpty(picked))
                    {
                        _services.Config.Update(c =>
                        {
                            var target = c.Widgets.Cards.FirstOrDefault(x => x.Id == card.Id);
                            if (target != null) target.AlbumImagePath = picked;
                        });
                    }
                }));

            menu.Items.Add(CreateMagicMenuItem(
                "选择照片文件夹（自动轮播）...",
                "Folder",
                () =>
                {
                    string? folder = _services.Shell.PickAlbumImageOrFolder(pickFolder: true);
                    if (!string.IsNullOrEmpty(folder))
                    {
                        _services.Config.Update(c =>
                        {
                            var target = c.Widgets.Cards.FirstOrDefault(x => x.Id == card.Id);
                            if (target != null)
                            {
                                target.AlbumImagePath = null;
                                target.AlbumFolderPath = folder;
                            }
                        });
                    }
                }));
            menu.Items.Add(new Separator { Style = sepSt });
        }

        menu.Items.Add(CreateMagicMenuItem(
            _services.Config.Current.Widgets.Locked ? "解锁小组件拖动" : "锁定小组件位置",
            "Lock",
            () => _services.Config.Update(c => c.Widgets.Locked = !c.Widgets.Locked)));

        menu.Items.Add(CreateMagicMenuItem(
            "隐藏此卡片",
            "Moon",
            () => _services.Config.Update(c =>
            {
                var t = c.Widgets.Cards.FirstOrDefault(x => x.Id == card.Id);
                if (t != null) t.Enabled = false;
            })));

        menu.Items.Add(new Separator { Style = sepSt });

        menu.Items.Add(CreateMagicMenuItem(
            "管理桌面卡片...",
            "ControlCenter",
            () => _services.Shell.OpenSettings(SettingsTab.Widgets)));

        return menu;
    }

    private void PopulateFileContextMenu(ContextMenu menu, DesktopFileItem item)
    {
        menu.Items.Clear();
        var sepSt = (Style)FindResource("TaoMenuSeparatorStyle");

        menu.Items.Add(CreateMagicMenuItem(
            "打开",
            "ExternalLink",
            () => _services.DesktopItems.OpenItem(item.FullPath),
            iconBrush: MenuIconAccentBrush));

        menu.Items.Add(CreateMagicMenuItem(
            "打开文件所在位置",
            "Folder",
            () => _services.DesktopItems.RevealInExplorer(item.FullPath)));

        menu.Items.Add(CreateMagicMenuItem(
            "复制路径",
            "Copy",
            () =>
            {
                try { System.Windows.Clipboard.SetText(item.FullPath); } catch { }
            }));

        var customCards = _services.Config.Current.DesktopZones.FileCards.Where(c => !c.IsOverflowAutoCard).ToList();
        var addToCard = CreateMagicMenuItem("收纳到文件卡片", "Layers");
        foreach (var fc in customCards)
        {
            var target = fc;
            addToCard.Items.Add(CreateMagicMenuItem(
                target.Title,
                "Folder",
                () => _services.DesktopItems.AddFileToCard(item.FullPath, target.Id)));
        }
        if (customCards.Count > 0)
        {
            addToCard.Items.Add(new Separator { Style = sepSt });
        }
        addToCard.Items.Add(CreateMagicMenuItem(
            "新建收纳卡并放入",
            "Plus",
            () => _services.DesktopItems.CreateFileCard(item.DisplayName, _currentPage, 20, 0, new[] { item.FullPath })));
        menu.Items.Add(addToCard);

        menu.Items.Add(new Separator { Style = sepSt });

        menu.Items.Add(CreateMagicMenuItem(
            "重命名...",
            "PenLine",
            () => ShowFrostedRenameDialog(item),
            shortcutText: "F2"));

        menu.Items.Add(CreateMagicMenuItem(
            "属性",
            "SlidersHorizontal",
            () => _services.DesktopItems.ShowProperties(item.FullPath)));

        menu.Items.Add(new Separator { Style = sepSt });

        if (_services.DesktopItems.CanUninstallItem(item))
        {
            menu.Items.Add(CreateMagicMenuItem(
                "卸载",
                "X",
                () => _services.DesktopItems.UninstallItem(item),
                isDanger: true));
        }

        menu.Items.Add(CreateMagicMenuItem(
            "移至回收站",
            "Trash2",
            () => _services.DesktopItems.MoveToRecycleBin(item.FullPath),
            isDanger: true));
    }

    private void ShowFrostedRenameDialog(DesktopFileItem item)
    {
        var dlg = new Window
        {
            Title = "重命名",
            Width = 376, Height = 192,
            WindowStyle = WindowStyle.None,
            AllowsTransparency = true,
            Background = Brushes.Transparent,
            WindowStartupLocation = WindowStartupLocation.CenterScreen,
            Topmost = true,
            ShowInTaskbar = false,
            UseLayoutRounding = true,
            SnapsToDevicePixels = true
        };
        TextOptions.SetTextFormattingMode(dlg, TextFormattingMode.Ideal);
        TextOptions.SetTextRenderingMode(dlg, TextRenderingMode.ClearType);

        var input = new TextBox
        {
            Text = item.Name,
            Style = (Style)FindResource("TaoGlassTextBoxStyle"),
            Margin = new Thickness(0, 10, 0, 14)
        };

        var okBtn = new Button { Content = "确定", Style = (Style)FindResource("TaoPrimaryButtonStyle"), Width = 78, Margin = new Thickness(8, 0, 0, 0) };
        var cancelBtn = new Button { Content = "取消", Style = (Style)FindResource("TaoGlassButtonStyle"), Width = 78 };

        okBtn.Click += (_, _) =>
        {
            string next = input.Text.Trim();
            if (!string.IsNullOrEmpty(next) && next != item.Name)
                _services.DesktopItems.RenameItem(item.FullPath, next);
            dlg.Close();
        };
        cancelBtn.Click += (_, _) => dlg.Close();
        input.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter) okBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            else if (e.Key == Key.Escape) dlg.Close();
        };

        var btns = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        btns.Children.Add(cancelBtn);
        btns.Children.Add(okBtn);

        var sp = new StackPanel();
        sp.Children.Add(new TextBlock { Text = "重命名桌面项目", FontSize = 14, FontWeight = FontWeights.SemiBold, Foreground = PrimaryText });
        sp.Children.Add(input);
        sp.Children.Add(btns);

        var cfg = _services.Config.Current;
        bool isLiquid = ThemeManager.IsLiquidGlass(cfg);
        double corner = isLiquid ? 20 : 12;

        UIElement bodyContent = sp;
        if (isLiquid)
        {
            var host = new Grid();
            host.Children.Add(sp);
            host.Children.Add(new GlisseRimOverlay
            {
                Margin = new Thickness(-18),
                CornerRadius = corner,
                Exponent = 2.8,
                Shine = 0.46,
                Dispersion = 0.62,
                EdgeAlpha = 0.22,
                DrawTopDomeSheen = true
            });
            bodyContent = host;
        }

        var rootBorder = new Border
        {
            Margin = new Thickness(18, 14, 18, 22),
            Background = FrostedNoiseHelper.GetL3ModalSurfaceBrush(isLiquid, cfg.General.GlassOpacity),
            BorderBrush = isLiquid
                ? FrostedNoiseHelper.GetL1RimBrush(true)
                : FreezeBrush(Color.FromArgb(0x38, 0xFF, 0xFF, 0xFF)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(corner),
            Padding = new Thickness(18),
            Effect = DialogShadow,
            Child = bodyContent
        };
        TaoMotion.ApplyHighContrastFallback(rootBorder);
        dlg.Content = rootBorder;

        dlg.Loaded += (_, _) =>
        {
            TaoMotion.PlayEnter(rootBorder, fromOffsetY: 6.0, fromScale: 0.96, duration: TaoDuration.Snappy);
            input.Focus();
            input.SelectAll();
        };
        dlg.ShowDialog();
    }

    // ==================== TIER 3: DESKTOP INSTANT SEARCH & PAGE WHEEL ====================

    private void RootLayer_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_isSearchOpen &&
            e.OriginalSource is DependencyObject d && !IsDescendantOf(d, DesktopSearchOverlay))
        {
            CloseDesktopSearch();
        }
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.F5 && !_isSearchOpen)
        {
            e.Handled = true;
            _services.DesktopItems.RefreshNow();
        }
        else if (e.Key == Key.Space && (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
        {
            e.Handled = true;
            if (_isSearchOpen) CloseDesktopSearch();
            else OpenDesktopSearch(string.Empty);
        }
        else if (e.Key == Key.Escape && _isSearchOpen)
        {
            e.Handled = true;
            CloseDesktopSearch();
        }
    }

    private void Window_PreviewTextInput(object sender, TextCompositionEventArgs e)
    {
        if (Keyboard.FocusedElement is TextBox) return;
        if (FileCardPopup.IsOpen || NotesHistoryPopup.IsOpen || MagicCreatorAgentPopup.IsOpen) return;
        if ((Keyboard.Modifiers & (ModifierKeys.Control | ModifierKeys.Alt)) != 0) return;
        if (string.IsNullOrWhiteSpace(e.Text) || e.Text.Length != 1) return;
        char ch = e.Text[0];
        if (char.IsLetterOrDigit(ch))
        {
            OpenDesktopSearch(e.Text);
            e.Handled = true;
        }
    }

    private void Window_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (_totalPages > 1 && (Keyboard.Modifiers & ModifierKeys.Alt) == ModifierKeys.Alt)
        {
            e.Handled = true;
            int delta = e.Delta < 0 ? 1 : -1;
            int next = Math.Clamp(_currentPage + delta, 0, _totalPages - 1);
            if (next != _currentPage)
            {
                NavigateToDesktopPage(next, delta);
            }
        }
    }

    private void OpenDesktopSearch(string initialText)
    {
        bool wasClosed = !_isSearchOpen;
        _isSearchOpen = true;
        DesktopSearchBox.IsEnabled = true;
        DesktopSearchOverlay.IsHitTestVisible = true;
        DesktopSearchOverlay.Visibility = Visibility.Visible;
        if (wasClosed)
        {
            TaoMotion.PlayEnter(DesktopSearchOverlay, fromOffsetX: 0, fromOffsetY: -6, fromScale: 0.975, duration: TaoDuration.Snappy);
        }
        DesktopSearchBox.Text = initialText;
        DesktopSearchBox.Focus();
        DesktopSearchBox.CaretIndex = DesktopSearchBox.Text.Length;
        UpdateDesktopSearchResults();
    }

    private void CloseDesktopSearch()
    {
        if (!_isSearchOpen) return;
        _isSearchOpen = false;
        DesktopSearchBox.IsEnabled = false;
        DesktopSearchOverlay.IsHitTestVisible = false;
        TaoMotion.PlayExit(DesktopSearchOverlay, () =>
        {
            if (!_isSearchOpen) DesktopSearchOverlay.Visibility = Visibility.Collapsed;
        }, toOffsetY: -4, toScale: 0.98);
    }
    private void CloseDesktopSearch_Click(object sender, RoutedEventArgs e) => CloseDesktopSearch();
    private void DesktopSearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_isSearchOpen) UpdateDesktopSearchResults();
    }

    private void DesktopSearchBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (!_isSearchOpen) return;
        if (e.Key == Key.Enter && _searchMatches.Count > 0)
        {
            e.Handled = true;
            string path = _searchMatches[0].FullPath;
            CloseDesktopSearch();
            _services.DesktopItems.OpenItem(path);
        }
        else if (e.Key == Key.Escape)
        {
            e.Handled = true;
            CloseDesktopSearch();
        }
    }

    private void UpdateDesktopSearchResults()
    {
        DesktopSearchResultsPanel.Children.Clear();
        string q = DesktopSearchBox.Text.Trim();

        _searchMatches = _services.DesktopItems.Items
            .Where(i => string.IsNullOrEmpty(q) ||
                        i.DisplayName.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                        i.Name.Contains(q, StringComparison.OrdinalIgnoreCase))
            .Take(10)
            .ToList();

        if (_searchMatches.Count == 0)
        {
            DesktopSearchResultsPanel.Children.Add(new TextBlock
            {
                Text = "未找到匹配的桌面文件",
                FontSize = 12,
                Foreground = MutedText,
                Margin = new Thickness(8, 8, 8, 8)
            });
            return;
        }

        foreach (var item in _searchMatches)
        {
            var f = item;
            var row = new Border
            {
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(8, 6, 8, 6),
                Background = Brushes.Transparent,
                Cursor = Cursors.Hand
            };
            var sp = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            var src = f.Icon ?? _services.Windows.GetIconForPath(f.FullPath, 48);
            if (src != null)
            {
                var img = new Image { Source = src, Width = 22, Height = 22, Margin = new Thickness(0, 0, 10, 0) };
                RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);
                sp.Children.Add(img);
            }
            sp.Children.Add(new TextBlock
            {
                Text = string.IsNullOrWhiteSpace(f.DisplayName) ? f.Name : f.DisplayName,
                FontSize = 13,
                Foreground = PrimaryText,
                VerticalAlignment = VerticalAlignment.Center
            });
            row.Child = sp;
            row.MouseEnter += (_, _) => row.Background = TileHoverBg;
            row.MouseLeave += (_, _) => row.Background = Brushes.Transparent;
            row.MouseLeftButtonUp += (_, e) =>
            {
                e.Handled = true;
                CloseDesktopSearch();
                _services.DesktopItems.OpenItem(f.FullPath);
            };
            DesktopSearchResultsPanel.Children.Add(row);
        }
    }

    // ==================== UTILITIES ====================

    private static bool IsInteractiveChild(DependencyObject? d)
    {
        while (d != null)
        {
            if (d is ButtonBase or TextBox or System.Windows.Controls.Primitives.ScrollBar) return true;
            d = VisualTreeHelper.GetParent(d);
        }
        return false;
    }

    private static bool IsDescendantOf(DependencyObject? child, DependencyObject ancestor)
    {
        while (child != null)
        {
            if (ReferenceEquals(child, ancestor)) return true;
            child = VisualTreeHelper.GetParent(child);
        }
        return false;
    }

    private static SolidColorBrush FreezeBrush(Color c) => FrozenBrushCache.GetOrAdd(c, static col =>
    {
        var b = new SolidColorBrush(col);
        b.Freeze();
        return b;
    });

    private static DropShadowEffect FreezeDialogShadow()
    {
        var s = new DropShadowEffect { Color = Color.FromRgb(0, 0, 0), BlurRadius = 16, ShadowDepth = 4, Opacity = 0.44, Direction = 270 };
        s.Freeze();
        return s;
    }
}

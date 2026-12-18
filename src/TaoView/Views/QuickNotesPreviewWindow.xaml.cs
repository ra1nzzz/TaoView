using System.Collections.Immutable;
using System.Diagnostics;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using TaoView.Controls;
using TaoView.Controls.Magic;
using TaoView.Controls.Motion;
using TaoView.Models;
using TaoView.Services;
using Brush = System.Windows.Media.Brush;
using Brushes = System.Windows.Media.Brushes;
using Button = System.Windows.Controls.Button;
using Clipboard = System.Windows.Clipboard;
using Color = System.Windows.Media.Color;
using Cursors = System.Windows.Input.Cursors;
using FontFamily = System.Windows.Media.FontFamily;
using HorizontalAlignment = System.Windows.HorizontalAlignment;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;
using Orientation = System.Windows.Controls.Orientation;

namespace TaoView.Views;

internal sealed record QuickNoteCopyBlock(string Text, bool IsCodeBlock, string? FirstHttpUrl);

internal readonly record struct QuickNoteTextStats(int CharCount, int LineCount, int NonEmptyLineCount);

/// <summary>
/// Pure helper for QuickNotes expanded preview: parses markdown fenced code blocks,
/// non-empty lines, safe http/https URL extraction, and live text statistics.
/// </summary>
internal static class QuickNotesPreviewHelper
{
    private static readonly Regex SafeHttpUrlRegex = new(
        @"https?://[^\s<>""'）)】,，。；;]+",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    public static QuickNoteTextStats ComputeStats(string? content)
    {
        if (string.IsNullOrEmpty(content))
            return new QuickNoteTextStats(0, 0, 0);

        string normalized = content.Replace("\r\n", "\n").Replace('\r', '\n');
        string[] lines = normalized.Split('\n');
        int nonEmpty = 0;
        foreach (string l in lines)
        {
            if (!string.IsNullOrWhiteSpace(l)) nonEmpty++;
        }
        return new QuickNoteTextStats(content.Length, lines.Length, nonEmpty);
    }

    public static string? ExtractFirstSafeHttpUrl(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var m = SafeHttpUrlRegex.Match(text);
        if (!m.Success) return null;
        if (Uri.TryCreate(m.Value, UriKind.Absolute, out var uri) &&
            (uri.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) ||
             uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)))
        {
            return uri.AbsoluteUri;
        }
        return null;
    }

    public static IReadOnlyList<QuickNoteCopyBlock> BuildCopyBlocks(string? content)
    {
        var blocks = new List<QuickNoteCopyBlock>();
        if (string.IsNullOrWhiteSpace(content)) return blocks;

        string normalized = content.Replace("\r\n", "\n").Replace('\r', '\n');
        string[] lines = normalized.Split('\n');

        bool inCode = false;
        var codeBuf = new List<string>();

        for (int i = 0; i < lines.Length; i++)
        {
            string line = lines[i];
            string trimmed = line.Trim();

            if (trimmed.StartsWith("```", StringComparison.Ordinal))
            {
                if (!inCode)
                {
                    inCode = true;
                    codeBuf.Clear();
                }
                else
                {
                    inCode = false;
                    string codeText = string.Join(Environment.NewLine, codeBuf).TrimEnd();
                    if (!string.IsNullOrWhiteSpace(codeText))
                        blocks.Add(new QuickNoteCopyBlock(codeText, IsCodeBlock: true, FirstHttpUrl: null));
                    codeBuf.Clear();
                }
                continue;
            }

            if (inCode)
            {
                codeBuf.Add(line);
                continue;
            }

            if (!string.IsNullOrWhiteSpace(trimmed))
            {
                blocks.Add(new QuickNoteCopyBlock(
                    Text: line.TrimEnd(),
                    IsCodeBlock: false,
                    FirstHttpUrl: ExtractFirstSafeHttpUrl(line)));
            }
        }

        if (inCode && codeBuf.Count > 0)
        {
            string codeText = string.Join(Environment.NewLine, codeBuf).TrimEnd();
            if (!string.IsNullOrWhiteSpace(codeText))
                blocks.Add(new QuickNoteCopyBlock(codeText, IsCodeBlock: true, FirstHttpUrl: null));
        }

        return blocks;
    }

    public static string GetLineAtCaret(string? text, int caretIndex)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;
        int idx = Math.Clamp(caretIndex, 0, text.Length);
        int start = idx > 0 ? text.LastIndexOf('\n', idx - 1) + 1 : 0;
        int end = text.IndexOf('\n', idx);
        if (end < 0) end = text.Length;
        return text[start..end].Trim('\r');
    }
}

public partial class QuickNotesPreviewWindow : Window
{
    private static readonly Brush PrimaryTextBrush = TaoBrushes.TextPrimary;
    private static readonly Brush SecondaryTextBrush = TaoBrushes.TextSecondary;
    private static readonly Brush MutedTextBrush = TaoBrushes.TextMuted;
    private static readonly Brush AccentBlueBrush = Freeze(Color.FromArgb(0xFF, 0x59, 0xA4, 0xFF));
    private static readonly Brush SuccessMintBrush = Freeze(Color.FromArgb(0xFF, 0x3A, 0xD2, 0x9F));
    private static readonly Brush WarnAmberBrush = Freeze(Color.FromArgb(0xFF, 0xF2, 0xBE, 0x00));
    private static readonly Brush DangerRedBrush = Freeze(Color.FromArgb(0xFF, 0xFF, 0x6B, 0x6B));
    private static readonly Brush ActiveItemBgBrush = Freeze(Color.FromArgb(0x2E, 0x3D, 0x7F, 0xFF));
    private static readonly Brush ActiveItemBorderBrush = Freeze(Color.FromArgb(0x7A, 0x59, 0xA4, 0xFF));
    private static readonly Brush IdleItemBgBrush = Freeze(Color.FromArgb(0x10, 0xFF, 0xFF, 0xFF));
    private static readonly Brush HoverItemBgBrush = Freeze(Color.FromArgb(0x1E, 0xFF, 0xFF, 0xFF));
    private static readonly Brush SubtleBorderBrush = Freeze(Color.FromArgb(0x1E, 0xFF, 0xFF, 0xFF));
    private static readonly Brush CodeBlockBgBrush = Freeze(Color.FromArgb(0x42, 0x09, 0x0B, 0x10));
    private static readonly Brush ActiveModeBgBrush = Freeze(Color.FromArgb(0x3C, 0x3D, 0x7F, 0xFF));
    private static readonly Brush UserBubbleBgBrush = Freeze(Color.FromArgb(0x34, 0x3D, 0x7F, 0xFF));
    private static readonly Brush AiBubbleBgBrush = Freeze(Color.FromArgb(0x14, 0xFF, 0xFF, 0xFF));
    private static readonly Brush ProposalBgBrush = Freeze(Color.FromArgb(0x36, 0x0A, 0x13, 0x24));
    private static readonly Brush ProposalBorderBrush = Freeze(Color.FromArgb(0x66, 0x59, 0xA4, 0xFF));
    private static readonly Brush AppliedMintBgBrush = Freeze(Color.FromArgb(0x2A, 0x3A, 0xD2, 0x9F));

    private readonly ITaoViewServices _services;
    private readonly QuickNotesAiChatService _aiChat;
    private readonly DispatcherTimer _saveDebounceTimer;
    private readonly DispatcherTimer _saveIconResetTimer;
    private readonly DispatcherTimer _copyIconResetTimer;
    private readonly Dictionary<string, List<QuickNotesChatTurn>> _chatByNoteId = new(StringComparer.OrdinalIgnoreCase);

    private CancellationTokenSource? _aiRunCts;
    private bool _isAiRunning;
    private bool _isBindingProvider;
    private bool _isUpdatingEditor;
    private bool _hasUnsavedEdits;
    private bool _isQuickCopyMode;
    private bool _isSidebarVisible = true;
    private bool _isAiSidebarVisible = true;
    private bool _isVersionsTabActive;
    private bool _isClosingAnimated;
    private double _editorFontSize = 15.0;
    private const string PreviewNotesEditorId = "preview-window";
    private string _pendingContent = string.Empty;
    private string _activeNoteId = string.Empty;
    private long _activeNoteRevision = 1;
    private string _sidebarFilter = string.Empty;
    private int _lastFindIndex = -1;

    public QuickNotesPreviewWindow(ITaoViewServices services)
    {
        _services = services;
        _aiChat = new QuickNotesAiChatService(services.AgentClis);
        InitializeComponent();

        _saveDebounceTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(450) };
        _saveDebounceTimer.Tick += (_, _) => CommitSave(showCheck: true);

        _saveIconResetTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(850) };
        _saveIconResetTimer.Tick += (_, _) =>
        {
            _saveIconResetTimer.Stop();
            HeaderSaveIcon.IconName = "PenLine";
            HeaderSaveIcon.Foreground = AccentBlueBrush;
        };

        _copyIconResetTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1200) };
        _copyIconResetTimer.Tick += (_, _) =>
        {
            _copyIconResetTimer.Stop();
            CopyBtnIcon.IconName = "Copy";
            UpdateCopyButtonLabel();
        };

        Loaded += OnWindowLoaded;
        Closed += OnWindowClosed;

        _services.Config.ConfigChanged += OnConfigChanged;
        _services.Notes.ActiveNoteChanged += OnNotesActiveChanged;
        _services.Notes.NoteContentChanged += OnNotesContentChanged;
        _services.Notes.HistoryChanged += OnNotesHistoryChanged;
        _services.Notes.SyncStateChanged += OnNotesSyncStateChanged;
        _services.Notes.StorageStatusChanged += OnNotesStorageStatusChanged;
        _services.AgentClis.Changed += OnAgentClisChanged;

        TaoMotion.ApplyHighContrastFallback(RootSurface);
        ApplyThemeVisuals(_services.Config.Current);
        ApplyModeVisuals();
        ApplyAiSidebarVisuals();
        ApplyRightTabVisuals();
        BindProviderCombo(_services.AgentClis.Current);
        LoadActiveNoteIntoEditor(_services.Notes.GetActiveNote(), focusEditor: true);
        RenderHistoryList();
        RenderSyncStatus(_services.Notes.SyncState);

        _ = RefreshAgentClisAsync(forceRefresh: false);
    }

    private static SolidColorBrush Freeze(Color c)
    {
        var br = new SolidColorBrush(c);
        br.Freeze();
        return br;
    }

    private async Task RefreshAgentClisAsync(bool forceRefresh)
    {
        try
        {
            var clis = await _services.AgentClis.DetectAsync(forceRefresh);
            await Dispatcher.InvokeAsync(() => BindProviderCombo(clis));
        }
        catch { }
    }

    private void OnAgentClisChanged(ImmutableArray<AgentCliInfo> clis) =>
        Dispatcher.BeginInvoke(() => BindProviderCombo(clis));

    private void OnWindowLoaded(object sender, RoutedEventArgs e)
    {
        TaoMotion.PlayEnter(RootSurface, fromOffsetX: 0, fromOffsetY: 12, fromScale: 0.94, duration: TaoDuration.Fluid);
        if (!_isQuickCopyMode)
        {
            NoteEditor.Focus();
            NoteEditor.CaretIndex = NoteEditor.Text.Length;
        }
    }

    private void OnWindowClosed(object? sender, EventArgs e)
    {
        try { _aiRunCts?.Cancel(); _aiRunCts?.Dispose(); } catch { }
        _aiRunCts = null;

        FlushPendingSave();
        _saveDebounceTimer.Stop();
        _saveIconResetTimer.Stop();
        _copyIconResetTimer.Stop();

        _services.Config.ConfigChanged -= OnConfigChanged;
        _services.Notes.ActiveNoteChanged -= OnNotesActiveChanged;
        _services.Notes.NoteContentChanged -= OnNotesContentChanged;
        _services.Notes.HistoryChanged -= OnNotesHistoryChanged;
        _services.Notes.SyncStateChanged -= OnNotesSyncStateChanged;
        _services.Notes.StorageStatusChanged -= OnNotesStorageStatusChanged;
        _services.AgentClis.Changed -= OnAgentClisChanged;
    }

    private void OnConfigChanged(TaoViewConfig _) =>
        Dispatcher.BeginInvoke(() => ApplyThemeVisuals(_services.Config.Current));

    private void ApplyThemeVisuals(TaoViewConfig cfg)
    {
        bool isLiquid = TaoView.Services.ThemeManager.IsLiquidGlass(cfg);
        RootSurface.CornerRadius = isLiquid ? new CornerRadius(22) : new CornerRadius(TaoTokens.RadiusFloat);
        RootSurface.Background = FrostedNoiseHelper.GetL3ModalSurfaceBrush(isLiquid, cfg.General.GlassOpacity);
        RootSurface.BorderBrush = isLiquid
            ? FrostedNoiseHelper.GetL1RimBrush(true)
            : Freeze(Color.FromArgb(0x38, 0xFF, 0xFF, 0xFF));
        PreviewGlisseRim.Visibility = isLiquid ? Visibility.Visible : Visibility.Collapsed;
    }

    public void BringToFrontAndFocus()
    {
        if (WindowState == WindowState.Minimized)
            WindowState = WindowState.Normal;
        Activate();
        if (!_isQuickCopyMode)
            NoteEditor.Focus();
    }

    private void RequestCloseWithMotion()
    {
        if (_isClosingAnimated) return;
        _isClosingAnimated = true;
        FlushPendingSave();
        TaoMotion.PlayExit(RootSurface, () =>
        {
            try { Close(); } catch { }
        }, toOffsetY: 8, toScale: 0.96);
    }

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2)
        {
            WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
            return;
        }
        if (e.ChangedButton == MouseButton.Left)
        {
            try { DragMove(); } catch { }
        }
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            if (FindBar.Visibility == Visibility.Visible)
            {
                CloseFindBar();
                e.Handled = true;
                return;
            }
            RequestCloseWithMotion();
            e.Handled = true;
            return;
        }

        var mods = Keyboard.Modifiers;
        if ((mods & ModifierKeys.Control) != 0)
        {
            if (e.Key == Key.S)
            {
                CommitSave(showCheck: true);
                e.Handled = true;
                return;
            }
            if (e.Key == Key.F)
            {
                OpenFindBar();
                e.Handled = true;
                return;
            }
            if (e.Key == Key.N)
            {
                CreateNewNoteAndFocus();
                e.Handled = true;
                return;
            }
            if ((mods & ModifierKeys.Shift) != 0 && e.Key == Key.C)
            {
                CopyTextToClipboard(_pendingContent, isSelection: false);
                e.Handled = true;
                return;
            }
        }
    }

    private void LoadActiveNoteIntoEditor(QuickNoteEntry entry, bool focusEditor)
    {
        bool switchedNote = !string.Equals(_activeNoteId, entry.Id, StringComparison.OrdinalIgnoreCase);
        _activeNoteId = entry.Id;
        _activeNoteRevision = entry.Revision > 0 ? entry.Revision : 1;
        _pendingContent = entry.Content ?? string.Empty;
        _hasUnsavedEdits = false;
        _lastFindIndex = -1;

        _isUpdatingEditor = true;
        try
        {
            if (!string.Equals(NoteEditor.Text, _pendingContent, StringComparison.Ordinal))
                NoteEditor.Text = _pendingContent;
        }
        finally
        {
            _isUpdatingEditor = false;
        }

        UpdateHeaderAndStats(entry);
        EditorPlaceholder.Visibility = string.IsNullOrEmpty(_pendingContent) ? Visibility.Visible : Visibility.Collapsed;
        if (_isQuickCopyMode)
            RenderQuickCopyBlocks();

        if (switchedNote)
            RenderChatMessages();
        RenderVersionsList();

        if (focusEditor && !_isQuickCopyMode)
        {
            NoteEditor.Focus();
            NoteEditor.CaretIndex = NoteEditor.Text.Length;
        }
    }

    private void UpdateHeaderAndStats(QuickNoteEntry? entry = null)
    {
        string title = entry is not null && !string.IsNullOrWhiteSpace(entry.Title)
            ? entry.Title
            : DeriveInlineTitle(_pendingContent);
        HeaderTitleText.Text = title;

        int verNum = entry is not null ? Math.Max(1, entry.CurrentVersionNumber) : Math.Max(1, _services.Notes.GetActiveNote().CurrentVersionNumber);
        HeaderVersionText.Text = $"v{verNum}";

        var versions = _services.Notes.GetNoteVersions(_activeNoteId);
        VersionsTabLabel.Text = versions.Count > 0 ? $"版本 ({versions.Count})" : "版本历史";

        DateTime updatedLocal = (entry?.UpdatedAtUtc ?? DateTime.UtcNow).ToLocalTime();
        HeaderMetaText.Text = _hasUnsavedEdits
            ? "编辑中…"
            : $"更新于 {FormatRelativeTime(updatedLocal)}";

        var stats = QuickNotesPreviewHelper.ComputeStats(_pendingContent);
        int selLen = !_isQuickCopyMode ? NoteEditor.SelectionLength : 0;
        StatsText.Text = selLen > 0
            ? $"已选 {selLen} 字 · 共 {stats.CharCount} 字 · {stats.LineCount} 行"
            : $"共 {stats.CharCount} 字 · {stats.LineCount} 行";

        UpdateCopyButtonLabel();
    }

    private void UpdateCopyButtonLabel()
    {
        if (_copyIconResetTimer.IsEnabled) return;
        CopyBtnLabel.Text = (!_isQuickCopyMode && NoteEditor.SelectionLength > 0) ? "复制选中" : "复制全文";
    }

    private void FlushPendingSave()
    {
        if (!_hasUnsavedEdits && !_saveDebounceTimer.IsEnabled) return;
        _saveDebounceTimer.Stop();
        SaveEditorContentCore(flushImmediately: true, showCheck: false);
    }

    private void CommitSave(bool showCheck)
    {
        _saveDebounceTimer.Stop();
        SaveEditorContentCore(flushImmediately: true, showCheck: showCheck);
    }

    private void SaveEditorContentCore(bool flushImmediately, bool showCheck)
    {
        if (string.IsNullOrWhiteSpace(_activeNoteId))
        {
            var cur = _services.Notes.GetActiveNote();
            _activeNoteId = cur.Id;
            _activeNoteRevision = cur.Revision > 0 ? cur.Revision : 1;
        }

        var res = _services.Notes.SaveNoteContent(
            _activeNoteId,
            _pendingContent,
            _activeNoteRevision,
            PreviewNotesEditorId,
            flushImmediately);

        if (res.Outcome == NoteSaveOutcome.StorageError)
        {
            _hasUnsavedEdits = true;
            HeaderMetaText.Text = $"保存失败：{res.ErrorMessage ?? "写入异常"}";
            HeaderSaveIcon.IconName = "AlertTriangle";
            HeaderSaveIcon.Foreground = WarnAmberBrush;
            return;
        }

        if (res.Outcome == NoteSaveOutcome.ConflictCreatedCopy && res.Note is not null)
        {
            LoadActiveNoteIntoEditor(res.Note, focusEditor: false);
            RenderHistoryList();
            HeaderMetaText.Text = "检测到冲突，已另存为冲突副本";
            return;
        }

        _hasUnsavedEdits = false;
        if (res.Note is not null)
        {
            _activeNoteRevision = res.Note.Revision > 0 ? res.Note.Revision : 1;
        }
        UpdateHeaderAndStats(res.Note ?? _services.Notes.GetActiveNote());

        if (showCheck)
        {
            HeaderSaveIcon.IconName = "Check";
            HeaderSaveIcon.Foreground = SuccessMintBrush;
            _saveIconResetTimer.Stop();
            _saveIconResetTimer.Start();
        }
    }

    private void NoteEditor_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_isUpdatingEditor) return;
        _pendingContent = NoteEditor.Text;
        _hasUnsavedEdits = true;
        EditorPlaceholder.Visibility = string.IsNullOrEmpty(_pendingContent) ? Visibility.Visible : Visibility.Collapsed;
        UpdateHeaderAndStats();
        _saveDebounceTimer.Stop();
        _saveDebounceTimer.Start();
        if (FindBar.Visibility == Visibility.Visible)
            UpdateFindMatchCount();
    }

    private void NoteEditor_SelectionChanged(object sender, RoutedEventArgs e)
    {
        if (_isUpdatingEditor) return;
        UpdateHeaderAndStats();
    }

    private void OnNotesActiveChanged(QuickNoteEntry entry) => Dispatcher.BeginInvoke(() =>
    {
        if (string.Equals(entry.Id, _activeNoteId, StringComparison.OrdinalIgnoreCase) &&
            NoteEditor.IsKeyboardFocused &&
            _hasUnsavedEdits)
        {
            return;
        }
        LoadActiveNoteIntoEditor(entry, focusEditor: false);
        RenderHistoryList();
    });

    private void OnNotesContentChanged(NoteContentChangedEventArgs args) => Dispatcher.BeginInvoke(() =>
    {
        if (string.Equals(args.SourceEditorId, PreviewNotesEditorId, StringComparison.Ordinal))
            return;
        if (!string.Equals(args.Note.Id, _activeNoteId, StringComparison.OrdinalIgnoreCase))
            return;

        if (_hasUnsavedEdits)
        {
            HeaderMetaText.Text = "另一编辑窗口已更新（保存时将保留冲突副本）";
            return;
        }

        LoadActiveNoteIntoEditor(args.Note, focusEditor: false);
        RenderHistoryList();
    });

    private void OnNotesStorageStatusChanged(NotesStorageStatus status) => Dispatcher.BeginInvoke(() =>
    {
        if (!string.IsNullOrEmpty(status.LastSaveError))
        {
            HeaderMetaText.Text = $"保存失败：{status.LastSaveError}";
        }
        else if (status.IsInRecoveryMode)
        {
            HeaderMetaText.Text = status.RecoveryWarning ?? "恢复模式：原便签文件已保留";
        }
    });

    private void OnNotesHistoryChanged(IReadOnlyList<QuickNoteEntry> history) => Dispatcher.BeginInvoke(() =>
    {
        RenderHistoryList();
        if (_isVersionsTabActive) RenderVersionsList();
    });

    private void OnNotesSyncStateChanged(NotesSyncState state) => Dispatcher.BeginInvoke(() => RenderSyncStatus(state));

    #region Unified Magic Panel Agent Selector & AI Sidebar

    private void BindProviderCombo(ImmutableArray<AgentCliInfo> clis)
    {
        _isBindingProvider = true;
        try
        {
            string preferred = _services.Config.Current.MagicWidgets?.PreferredProvider ?? "auto";
            MagicProvider currentSelected = GetSelectedProviderOrDefault(preferred);

            CmbAiProvider.Items.Clear();

            var firstReady = clis.IsDefault ? null : clis.FirstOrDefault(c => c.Availability == MagicAvailability.Ready && c.Provider != MagicProvider.OpenCode);
            string autoLabel = firstReady != null
                ? $"自动（优先 {ShortProviderLabel(firstReady.Provider)}）"
                : "自动（默认 agy）";

            CmbAiProvider.Items.Add(BuildProviderComboItem(
                iconProvider: firstReady?.Provider ?? MagicProvider.Auto,
                tagProvider: MagicProvider.Auto,
                label: autoLabel,
                enabled: true));

            if (!clis.IsDefault)
            {
                foreach (var c in clis)
                {
                    if (c.Provider == MagicProvider.OpenCode) continue;
                    string ver = string.IsNullOrWhiteSpace(c.Version) ? "" : $" {c.Version}";
                    string suffix = c.Availability == MagicAvailability.Ready ? "就绪" : c.StatusText;
                    CmbAiProvider.Items.Add(BuildProviderComboItem(
                        iconProvider: c.Provider,
                        tagProvider: c.Provider,
                        label: $"{c.DisplayName}{ver} · {suffix}",
                        enabled: c.Availability == MagicAvailability.Ready));
                }
            }

            SelectProviderCombo(currentSelected);
        }
        finally
        {
            _isBindingProvider = false;
        }
    }

    private MagicProvider GetSelectedProviderOrDefault(string preferredConfig)
    {
        if (CmbAiProvider.SelectedItem is ComboBoxItem sel && sel.IsEnabled && sel.Tag is MagicProvider p)
            return p;
        return Enum.TryParse<MagicProvider>(preferredConfig, ignoreCase: true, out var parsed)
            ? parsed
            : MagicProvider.Auto;
    }

    private void SelectProviderCombo(MagicProvider provider)
    {
        foreach (var obj in CmbAiProvider.Items)
        {
            if (obj is ComboBoxItem ci && ci.IsEnabled && ci.Tag is MagicProvider p && p == provider)
            {
                CmbAiProvider.SelectedItem = ci;
                return;
            }
        }
        if (CmbAiProvider.Items.Count > 0)
            CmbAiProvider.SelectedIndex = 0;
    }

    private static ComboBoxItem BuildProviderComboItem(MagicProvider iconProvider, MagicProvider tagProvider, string label, bool enabled)
    {
        var sp = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        sp.Children.Add(new AgentBrandIcon { Provider = iconProvider, IconSize = 14, Margin = new Thickness(0, 0, 7, 0) });
        sp.Children.Add(new TextBlock
        {
            Text = label,
            FontSize = TaoTokens.TypeCaption,
            Foreground = enabled ? PrimaryTextBrush : MutedTextBrush,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        });
        return new ComboBoxItem
        {
            Tag = tagProvider,
            IsEnabled = enabled,
            Content = sp
        };
    }

    private void CmbAiProvider_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isBindingProvider) return;
        if (CmbAiProvider.SelectedItem is ComboBoxItem ci && ci.Tag is MagicProvider p)
        {
            string val = p.ToString().ToLowerInvariant();
            _services.Config.Update(cfg => cfg.MagicWidgets.PreferredProvider = val);
        }
    }

    private async void BtnRefreshClis_Click(object sender, RoutedEventArgs e)
    {
        BtnRefreshClis.IsEnabled = false;
        try
        {
            await RefreshAgentClisAsync(forceRefresh: true);
        }
        finally
        {
            BtnRefreshClis.IsEnabled = true;
        }
    }

    private void BtnClearChat_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(_activeNoteId)) return;
        _chatByNoteId.Remove(_activeNoteId);
        RenderChatMessages();
    }

    private void QuickPromptChip_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string promptText && !string.IsNullOrWhiteSpace(promptText))
        {
            _ = SendAiMessageAsync(promptText);
        }
    }

    private void AiInputBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        AiInputPlaceholder.Visibility = string.IsNullOrEmpty(AiInputBox.Text) ? Visibility.Visible : Visibility.Collapsed;
    }

    private void AiInputBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && (Keyboard.Modifiers & ModifierKeys.Shift) == 0)
        {
            e.Handled = true;
            if (!_isAiRunning)
            {
                string msg = AiInputBox.Text;
                AiInputBox.Text = string.Empty;
                _ = SendAiMessageAsync(msg);
            }
        }
    }

    private void BtnAiSend_Click(object sender, RoutedEventArgs e)
    {
        if (_isAiRunning)
        {
            try { _aiRunCts?.Cancel(); } catch { }
            return;
        }

        string msg = AiInputBox.Text;
        if (string.IsNullOrWhiteSpace(msg)) return;
        AiInputBox.Text = string.Empty;
        _ = SendAiMessageAsync(msg);
    }

    private List<QuickNotesChatTurn> GetCurrentChatList()
    {
        if (!_chatByNoteId.TryGetValue(_activeNoteId, out var list))
        {
            list = new List<QuickNotesChatTurn>();
            _chatByNoteId[_activeNoteId] = list;
        }
        return list;
    }

    private async Task SendAiMessageAsync(string userText)
    {
        string trimmed = (userText ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(trimmed) || _isAiRunning) return;

        FlushPendingSave();
        if (!_isAiSidebarVisible)
        {
            _isAiSidebarVisible = true;
            ApplyAiSidebarVisuals();
        }
        if (_isVersionsTabActive)
        {
            _isVersionsTabActive = false;
            ApplyRightTabVisuals();
        }

        var noteSnapshot = _services.Notes.GetActiveNote();
        string noteId = noteSnapshot.Id;
        var chatList = GetCurrentChatList();
        var historySnapshot = chatList.ToList();

        chatList.Add(new QuickNotesChatTurn(IsUser: true, Text: trimmed));
        RenderChatMessages();

        _isAiRunning = true;
        BtnAiSend.Content = "停止";
        AiComposerHint.Text = "正在调用本地 CLI 思考中…";

        var selectedProvider = GetSelectedProviderOrDefault(_services.Config.Current.MagicWidgets?.PreferredProvider ?? "auto");
        _aiRunCts?.Dispose();
        _aiRunCts = new CancellationTokenSource();
        var ct = _aiRunCts.Token;

        try
        {
            var result = await _aiChat.SendMessageAsync(selectedProvider, noteSnapshot, historySnapshot, trimmed, ct);

            if (!_chatByNoteId.TryGetValue(noteId, out var targetChat))
            {
                targetChat = new List<QuickNotesChatTurn>();
                _chatByNoteId[noteId] = targetChat;
            }

            if (result.Succeeded)
            {
                targetChat.Add(new QuickNotesChatTurn(
                    IsUser: false,
                    Text: result.ReplyText,
                    Provider: result.UsedProvider,
                    ProposedContent: result.ProposedContent,
                    ProposalSummary: result.ProposalSummary,
                    AddedLines: result.AddedLines,
                    RemovedLines: result.RemovedLines,
                    ElapsedMs: result.ElapsedMs));
            }
            else
            {
                targetChat.Add(new QuickNotesChatTurn(
                    IsUser: false,
                    Text: result.ErrorMessage ?? "AI 回复失败",
                    Provider: result.UsedProvider,
                    ElapsedMs: result.ElapsedMs,
                    IsError: true));
            }
        }
        catch (Exception ex)
        {
            chatList.Add(new QuickNotesChatTurn(IsUser: false, Text: $"调用异常：{ex.Message}", IsError: true));
        }
        finally
        {
            _isAiRunning = false;
            BtnAiSend.Content = "发送";
            AiComposerHint.Text = "AI 改稿不直接覆盖，确认后生成新版本";
            RenderChatMessages();
        }
    }

    private void RenderChatMessages()
    {
        AiChatListPanel.Children.Clear();
        var turns = GetCurrentChatList();

        if (turns.Count == 0 && !_isAiRunning)
        {
            var welcome = new Border
            {
                CornerRadius = new CornerRadius(11),
                Background = IdleItemBgBrush,
                BorderBrush = SubtleBorderBrush,
                BorderThickness = new Thickness(1),
                Padding = new Thickness(12, 10, 12, 10),
                Margin = new Thickness(0, 6, 0, 8)
            };
            var sp = new StackPanel();
            sp.Children.Add(new TextBlock
            {
                Text = "便签 AI 协作助手",
                FontSize = TaoTokens.TypeBody,
                FontWeight = FontWeights.SemiBold,
                Foreground = PrimaryTextBrush
            });
            sp.Children.Add(new TextBlock
            {
                Text = "复用魔法面板本地引擎（agy / codex / stepcode 等）：\n• 直接提问、头脑风暴或讨论当前便签\n• 要求润色/改写/整理时，AI 会生成「修改提案卡」\n• 点击「应用为新版本」才写入，绝不直接覆盖，随时可在版本历史一键回滚",
                FontSize = TaoTokens.TypeCaption,
                LineHeight = 18,
                Foreground = SecondaryTextBrush,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 5, 0, 0)
            });
            welcome.Child = sp;
            AiChatListPanel.Children.Add(welcome);
            return;
        }

        for (int i = 0; i < turns.Count; i++)
        {
            int turnIdx = i;
            var turn = turns[i];

            if (turn.IsUser)
            {
                var bubble = new Border
                {
                    CornerRadius = new CornerRadius(11, 11, 3, 11),
                    Background = UserBubbleBgBrush,
                    BorderBrush = ActiveItemBorderBrush,
                    BorderThickness = new Thickness(1),
                    Padding = new Thickness(10, 7, 10, 7),
                    Margin = new Thickness(32, 0, 0, 8),
                    HorizontalAlignment = HorizontalAlignment.Right
                };
                bubble.Child = new TextBlock
                {
                    Text = turn.Text,
                    FontSize = TaoTokens.TypeBody,
                    LineHeight = 18,
                    Foreground = PrimaryTextBrush,
                    TextWrapping = TextWrapping.Wrap
                };
                AiChatListPanel.Children.Add(bubble);
                continue;
            }

            // AI / Error bubble
            var aiCard = new Border
            {
                CornerRadius = new CornerRadius(11, 11, 11, 3),
                Background = AiBubbleBgBrush,
                BorderBrush = turn.IsError ? DangerRedBrush : SubtleBorderBrush,
                BorderThickness = new Thickness(1),
                Padding = new Thickness(10, 8, 10, 8),
                Margin = new Thickness(0, 0, 12, 8)
            };

            var stack = new StackPanel();

            // Bubble meta header
            var metaRow = new DockPanel { Margin = new Thickness(0, 0, 0, 5) };
            var copyReplyBtn = new Button
            {
                Style = (Style)FindResource("TaoTopBarButtonStyle"),
                Width = 22,
                Height = 22,
                Padding = new Thickness(0),
                ToolTip = "复制此回复",
                Content = new MorphIcon { IconName = "Copy", IconSize = 11, Foreground = MutedTextBrush }
            };
            copyReplyBtn.Click += (_, _) =>
            {
                if (TrySetClipboardText(turn.Text))
                    TaoMotion.FlashButtonFeedback(copyReplyBtn, "✓", 900);
            };
            DockPanel.SetDock(copyReplyBtn, Dock.Right);
            metaRow.Children.Add(copyReplyBtn);

            var leftMeta = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            if (turn.Provider.HasValue)
            {
                leftMeta.Children.Add(new AgentBrandIcon { Provider = turn.Provider.Value, IconSize = 12.5, Margin = new Thickness(0, 0, 5, 0) });
            }
            string provName = turn.Provider.HasValue ? ShortProviderLabel(turn.Provider.Value) : "AI";
            string timeTag = turn.ElapsedMs > 0 ? $" · {turn.ElapsedMs / 1000.0:0.1}s" : string.Empty;
            leftMeta.Children.Add(new TextBlock
            {
                Text = $"{provName}{timeTag}",
                FontSize = TaoTokens.TypeMicro,
                FontWeight = FontWeights.SemiBold,
                Foreground = turn.IsError ? DangerRedBrush : AccentBlueBrush,
                VerticalAlignment = VerticalAlignment.Center
            });
            metaRow.Children.Add(leftMeta);
            stack.Children.Add(metaRow);

            // Reply text
            stack.Children.Add(new TextBlock
            {
                Text = turn.Text,
                FontSize = TaoTokens.TypeBody,
                LineHeight = 19,
                Foreground = turn.IsError ? WarnAmberBrush : PrimaryTextBrush,
                TextWrapping = TextWrapping.Wrap
            });

            // Versioned edit proposal card (never auto-overwrites!)
            if (!turn.IsError && !string.IsNullOrWhiteSpace(turn.ProposedContent))
            {
                var propBorder = new Border
                {
                    CornerRadius = new CornerRadius(TaoTokens.RadiusMd),
                    Background = turn.AppliedVersionNumber.HasValue ? AppliedMintBgBrush : ProposalBgBrush,
                    BorderBrush = turn.AppliedVersionNumber.HasValue ? SuccessMintBrush : ProposalBorderBrush,
                    BorderThickness = new Thickness(1),
                    Padding = new Thickness(9, 8, 9, 8),
                    Margin = new Thickness(0, 8, 0, 0)
                };
                var pStack = new StackPanel();

                var pHeader = new DockPanel { Margin = new Thickness(0, 0, 0, 5) };
                string diffText = $"+{turn.AddedLines} / -{turn.RemovedLines} 行";
                var diffBadge = new TextBlock
                {
                    Text = diffText,
                    FontSize = TaoTokens.TypeMicro,
                    Foreground = SecondaryTextBrush,
                    VerticalAlignment = VerticalAlignment.Center,
                    Typography = { NumeralAlignment = FontNumeralAlignment.Tabular }
                };
                DockPanel.SetDock(diffBadge, Dock.Right);
                pHeader.Children.Add(diffBadge);
                pHeader.Children.Add(new TextBlock
                {
                    Text = $"修改提案 · {turn.ProposalSummary ?? "建议修订"}",
                    FontSize = TaoTokens.TypeCaption,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = PrimaryTextBrush,
                    TextTrimming = TextTrimming.CharacterEllipsis
                });
                pStack.Children.Add(pHeader);

                var previewBox = new Border
                {
                    CornerRadius = new CornerRadius(TaoTokens.RadiusMd),
                    Background = CodeBlockBgBrush,
                    BorderBrush = SubtleBorderBrush,
                    BorderThickness = new Thickness(1),
                    Padding = new Thickness(8, 6, 8, 6),
                    Margin = new Thickness(0, 0, 0, 7),
                    MaxHeight = 150
                };
                previewBox.Child = new ScrollViewer
                {
                    VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                    HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                    Content = new TextBlock
                    {
                        Text = turn.ProposedContent,
                        FontSize = TaoTokens.TypeCaption,
                        LineHeight = 17,
                        Foreground = SecondaryTextBrush,
                        TextWrapping = TextWrapping.Wrap
                    }
                };
                pStack.Children.Add(previewBox);

                var btnRow = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
                var copyPropBtn = new Button
                {
                    Style = (Style)FindResource("TaoTopBarButtonStyle"),
                    Height = 25,
                    Padding = new Thickness(8, 0, 8, 0),
                    Margin = new Thickness(0, 0, 6, 0),
                    FontSize = TaoTokens.TypeCaption,
                    Content = "复制提案"
                };
                string proposedCopy = turn.ProposedContent;
                copyPropBtn.Click += (_, _) =>
                {
                    if (TrySetClipboardText(proposedCopy))
                        TaoMotion.FlashButtonFeedback(copyPropBtn, "已复制 ✓", 1000);
                };
                btnRow.Children.Add(copyPropBtn);

                var applyBtn = new Button
                {
                    Style = (Style)FindResource(turn.AppliedVersionNumber.HasValue ? "TaoGlassButtonStyle" : "TaoPrimaryButtonStyle"),
                    Height = 25,
                    Padding = new Thickness(10, 0, 10, 0),
                    FontSize = TaoTokens.TypeCaption,
                    Content = turn.AppliedVersionNumber.HasValue
                        ? $"已应用为 v{turn.AppliedVersionNumber.Value}"
                        : "应用为新版本",
                    IsEnabled = !turn.AppliedVersionNumber.HasValue
                };
                applyBtn.Click += (_, _) => ApplyProposalAsVersion(turnIdx);
                btnRow.Children.Add(applyBtn);

                pStack.Children.Add(btnRow);
                propBorder.Child = pStack;
                stack.Children.Add(propBorder);
            }

            aiCard.Child = stack;
            AiChatListPanel.Children.Add(aiCard);
        }

        if (_isAiRunning)
        {
            var loading = new Border
            {
                CornerRadius = new CornerRadius(10),
                Background = IdleItemBgBrush,
                BorderBrush = SubtleBorderBrush,
                BorderThickness = new Thickness(1),
                Padding = new Thickness(10, 8, 10, 8),
                Margin = new Thickness(0, 0, 24, 8)
            };
            loading.Child = new TextBlock
            {
                Text = "AI 正在阅读便签并思考中…",
                FontSize = TaoTokens.TypeCaption,
                Foreground = AccentBlueBrush
            };
            AiChatListPanel.Children.Add(loading);
        }

        Dispatcher.BeginInvoke(() => AiChatScroll.ScrollToEnd(), DispatcherPriority.Loaded);
    }

    private void ApplyProposalAsVersion(int turnIndex)
    {
        var turns = GetCurrentChatList();
        if (turnIndex < 0 || turnIndex >= turns.Count) return;
        var turn = turns[turnIndex];
        if (string.IsNullOrWhiteSpace(turn.ProposedContent)) return;

        FlushPendingSave();
        string provLabel = turn.Provider.HasValue ? ShortProviderLabel(turn.Provider.Value) : "AI";
        string summary = $"AI ({provLabel}) · {turn.ProposalSummary ?? "修改"}";

        var updated = _services.Notes.ApplyVersionedUpdate(_activeNoteId, turn.ProposedContent, "ai-apply", summary);
        if (updated is null) return;

        turns[turnIndex] = turn with { AppliedVersionNumber = updated.CurrentVersionNumber };
        LoadActiveNoteIntoEditor(updated, focusEditor: false);
        RenderChatMessages();
        RenderHistoryList();
    }

    #endregion

    #region Version History & Rollback Pane

    private void RenderVersionsList()
    {
        VersionsListPanel.Children.Clear();
        var versions = _services.Notes.GetNoteVersions(_activeNoteId);
        int curVer = Math.Max(1, _services.Notes.GetActiveNote().CurrentVersionNumber);
        VersionsSummaryText.Text = versions.Count == 0
            ? $"当前 v{curVer} · 暂无历史快照"
            : $"当前 v{curVer} · 共 {versions.Count} 个版本快照";
        VersionsTabLabel.Text = versions.Count > 0 ? $"版本 ({versions.Count})" : "版本历史";

        if (versions.Count == 0)
        {
            VersionsListPanel.Children.Add(new TextBlock
            {
                Text = "每次应用 AI 修改、回滚或点击上方「+ 保存快照」时，系统都会自动保留完整版本记录，随时可一键回滚。",
                FontSize = TaoTokens.TypeCaption,
                LineHeight = 19,
                Foreground = MutedTextBrush,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(4, 18, 4, 0)
            });
            return;
        }

        foreach (var ver in versions)
        {
            bool isCurrent = ver.VersionNumber == curVer && string.Equals(ver.Content, _pendingContent, StringComparison.Ordinal);

            var card = new Border
            {
                CornerRadius = new CornerRadius(10),
                Background = isCurrent ? ActiveItemBgBrush : IdleItemBgBrush,
                BorderBrush = isCurrent ? ActiveItemBorderBrush : SubtleBorderBrush,
                BorderThickness = new Thickness(1),
                Padding = new Thickness(10, 8, 10, 8),
                Margin = new Thickness(0, 0, 0, 7)
            };

            var stack = new StackPanel();

            // Header row: vN badge + source tag + time
            var topRow = new DockPanel { Margin = new Thickness(0, 0, 0, 4) };
            var timeTxt = new TextBlock
            {
                Text = FormatRelativeTime(ver.CreatedAtUtc.ToLocalTime()),
                FontSize = TaoTokens.TypeMicro,
                Foreground = MutedTextBrush,
                VerticalAlignment = VerticalAlignment.Center
            };
            DockPanel.SetDock(timeTxt, Dock.Right);
            topRow.Children.Add(timeTxt);

            var badgeRow = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            badgeRow.Children.Add(new TextBlock
            {
                Text = $"v{ver.VersionNumber}",
                FontSize = TaoTokens.TypeCaption,
                FontWeight = FontWeights.Bold,
                Foreground = isCurrent ? SuccessMintBrush : AccentBlueBrush,
                Margin = new Thickness(0, 0, 6, 0)
            });
            badgeRow.Children.Add(new TextBlock
            {
                Text = isCurrent ? "当前版本" : FormatVersionSourceLabel(ver.Source),
                FontSize = TaoTokens.TypeMicro,
                Foreground = isCurrent ? SuccessMintBrush : SecondaryTextBrush,
                VerticalAlignment = VerticalAlignment.Center
            });
            topRow.Children.Add(badgeRow);
            stack.Children.Add(topRow);

            // Summary line
            if (!string.IsNullOrWhiteSpace(ver.Summary))
            {
                stack.Children.Add(new TextBlock
                {
                    Text = ver.Summary,
                    FontSize = TaoTokens.TypeCaption,
                    FontWeight = FontWeights.Medium,
                    Foreground = PrimaryTextBrush,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    Margin = new Thickness(0, 0, 0, 3)
                });
            }

            // Snippet
            string snippet = (ver.Content ?? string.Empty).Replace("\r", " ").Replace("\n", " ").Trim();
            if (snippet.Length > 72) snippet = snippet[..72] + "…";
            var snippetTb = new TextBlock
            {
                Text = string.IsNullOrEmpty(snippet) ? "（空内容）" : snippet,
                FontSize = TaoTokens.TypeMicro,
                Foreground = MutedTextBrush,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 0, 0, 6)
            };
            stack.Children.Add(snippetTb);

            // Expandable full content preview
            var fullPreviewBox = new Border
            {
                Visibility = Visibility.Collapsed,
                CornerRadius = new CornerRadius(TaoTokens.RadiusMd),
                Background = CodeBlockBgBrush,
                BorderBrush = SubtleBorderBrush,
                BorderThickness = new Thickness(1),
                Padding = new Thickness(8, 6, 8, 6),
                Margin = new Thickness(0, 0, 0, 6),
                MaxHeight = 160
            };
            fullPreviewBox.Child = new ScrollViewer
            {
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                Content = new TextBlock
                {
                    Text = ver.Content ?? string.Empty,
                    FontSize = TaoTokens.TypeCaption,
                    LineHeight = 17,
                    Foreground = SecondaryTextBrush,
                    TextWrapping = TextWrapping.Wrap
                }
            };
            stack.Children.Add(fullPreviewBox);

            // Actions row
            var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };

            var previewBtn = new Button
            {
                Style = (Style)FindResource("TaoTopBarButtonStyle"),
                Height = 23,
                Padding = new Thickness(7, 0, 7, 0),
                Margin = new Thickness(0, 0, 5, 0),
                FontSize = TaoTokens.TypeMicro,
                Content = "查看全文"
            };
            previewBtn.Click += (_, _) =>
            {
                bool show = fullPreviewBox.Visibility != Visibility.Visible;
                fullPreviewBox.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
                previewBtn.Content = show ? "收起" : "查看全文";
            };
            actions.Children.Add(previewBtn);

            var copyVerBtn = new Button
            {
                Style = (Style)FindResource("TaoTopBarButtonStyle"),
                Height = 23,
                Padding = new Thickness(7, 0, 7, 0),
                Margin = new Thickness(0, 0, 5, 0),
                FontSize = TaoTokens.TypeMicro,
                Content = "复制"
            };
            string verContent = ver.Content ?? string.Empty;
            copyVerBtn.Click += (_, _) =>
            {
                if (TrySetClipboardText(verContent))
                    TaoMotion.FlashButtonFeedback(copyVerBtn, "已复制", 900);
            };
            actions.Children.Add(copyVerBtn);

            if (!isCurrent)
            {
                var rollbackBtn = new Button
                {
                    Style = (Style)FindResource("TaoGlassButtonStyle"),
                    Height = 23,
                    Padding = new Thickness(8, 0, 8, 0),
                    FontSize = TaoTokens.TypeMicro,
                    Content = "回滚到此版"
                };
                string versionId = ver.VersionId;
                rollbackBtn.Click += (_, _) =>
                {
                    TaoMotion.ArmOrExecute(rollbackBtn, "确认回滚", () =>
                    {
                        FlushPendingSave();
                        var rolled = _services.Notes.RollbackNoteToVersion(_activeNoteId, versionId);
                        if (rolled is not null)
                        {
                            LoadActiveNoteIntoEditor(rolled, focusEditor: false);
                            RenderHistoryList();
                        }
                    });
                };
                actions.Children.Add(rollbackBtn);
            }

            stack.Children.Add(actions);
            card.Child = stack;
            VersionsListPanel.Children.Add(card);
        }
    }

    private void BtnSaveSnapshot_Click(object sender, RoutedEventArgs e)
    {
        FlushPendingSave();
        var saved = _services.Notes.SaveManualCheckpoint(_activeNoteId, "手动保存快照");
        if (saved is not null)
        {
            UpdateHeaderAndStats(saved);
            RenderVersionsList();
            TaoMotion.FlashButtonFeedback(BtnSaveSnapshot, $"已存 v{saved.CurrentVersionNumber}", 1100);
        }
    }

    private void BtnToggleAiSidebar_Click(object sender, RoutedEventArgs e)
    {
        _isAiSidebarVisible = !_isAiSidebarVisible;
        ApplyAiSidebarVisuals();
    }

    private void BtnOpenVersions_Click(object sender, RoutedEventArgs e)
    {
        if (!_isAiSidebarVisible)
        {
            _isAiSidebarVisible = true;
            ApplyAiSidebarVisuals();
        }
        _isVersionsTabActive = true;
        ApplyRightTabVisuals();
        RenderVersionsList();
    }

    private void BtnTabAiChat_Click(object sender, RoutedEventArgs e)
    {
        if (!_isVersionsTabActive) return;
        _isVersionsTabActive = false;
        ApplyRightTabVisuals();
    }

    private void BtnTabVersions_Click(object sender, RoutedEventArgs e)
    {
        if (_isVersionsTabActive) return;
        _isVersionsTabActive = true;
        ApplyRightTabVisuals();
        RenderVersionsList();
    }

    private void ApplyAiSidebarVisuals()
    {
        AiSidebarPanel.Visibility = _isAiSidebarVisible ? Visibility.Visible : Visibility.Collapsed;
        AiSidebarSeparator.Visibility = _isAiSidebarVisible ? Visibility.Visible : Visibility.Collapsed;
        AiSidebarColumn.Width = _isAiSidebarVisible ? new GridLength(346) : new GridLength(0);
        AiSepColumn.Width = _isAiSidebarVisible ? new GridLength(1) : new GridLength(0);
        BtnToggleAiSidebar.Background = _isAiSidebarVisible ? ActiveModeBgBrush : Brushes.Transparent;
    }

    private void ApplyRightTabVisuals()
    {
        AiChatPane.Visibility = _isVersionsTabActive ? Visibility.Collapsed : Visibility.Visible;
        VersionsPane.Visibility = _isVersionsTabActive ? Visibility.Visible : Visibility.Collapsed;
        BtnTabAiChat.Background = _isVersionsTabActive ? Brushes.Transparent : ActiveModeBgBrush;
        BtnTabVersions.Background = _isVersionsTabActive ? ActiveModeBgBrush : Brushes.Transparent;
    }

    private static string ShortProviderLabel(MagicProvider p) => p switch
    {
        MagicProvider.Agy => "agy",
        MagicProvider.Codex => "codex",
        MagicProvider.StepCode => "stepcode",
        MagicProvider.Claude => "claude",
        MagicProvider.Gemini => "gemini",
        MagicProvider.Kimi => "kimi",
        _ => "auto"
    };

    private static string FormatVersionSourceLabel(string? source) => (source ?? string.Empty).ToLowerInvariant() switch
    {
        "ai-apply" => "AI 修订",
        "auto-before-ai" => "自动基线",
        "rollback" => "版本回滚",
        "manual" => "手动快照",
        _ => "历史版本"
    };

    #endregion

    private void RenderSyncStatus(NotesSyncState state)
    {
        BtnSync.IsEnabled = !state.IsSyncing;
        if (!state.IsEnabled)
        {
            FooterSyncText.Text = "本地存储 · 未开启 GitHub 同步";
            FooterSyncText.Foreground = MutedTextBrush;
            SyncIcon.Foreground = MutedTextBrush;
            return;
        }

        if (state.IsSyncing)
        {
            FooterSyncText.Text = "正在同步 GitHub 私有仓库…";
            FooterSyncText.Foreground = AccentBlueBrush;
            SyncIcon.Foreground = AccentBlueBrush;
        }
        else if (!state.LastSucceeded)
        {
            FooterSyncText.Text = string.IsNullOrWhiteSpace(state.StatusMessage) ? "GitHub 同步异常" : state.StatusMessage;
            FooterSyncText.Foreground = WarnAmberBrush;
            SyncIcon.Foreground = WarnAmberBrush;
        }
        else if (state.LastSyncUtc.HasValue)
        {
            string route = string.IsNullOrWhiteSpace(state.ActiveRouteName) ? "GitHub" : state.ActiveRouteName;
            string rtt = state.LastLatencyMs > 0 ? $" {state.LastLatencyMs}ms" : string.Empty;
            FooterSyncText.Text = $"已同步 · {route}{rtt} · {state.LastSyncUtc.Value.ToLocalTime():HH:mm}";
            FooterSyncText.Foreground = SuccessMintBrush;
            SyncIcon.Foreground = SuccessMintBrush;
        }
        else
        {
            FooterSyncText.Text = string.IsNullOrWhiteSpace(state.StatusMessage) ? "已启用 GitHub 同步" : state.StatusMessage;
            FooterSyncText.Foreground = SecondaryTextBrush;
            SyncIcon.Foreground = SecondaryTextBrush;
        }
    }

    private void RenderHistoryList()
    {
        HistoryListPanel.Children.Clear();
        var all = _services.Notes.GetHistoryNotes();
        string q = _sidebarFilter.Trim();
        var filtered = string.IsNullOrEmpty(q)
            ? all
            : all.Where(n =>
                (n.Title?.Contains(q, StringComparison.OrdinalIgnoreCase) ?? false) ||
                (n.Content?.Contains(q, StringComparison.OrdinalIgnoreCase) ?? false)).ToList();

        if (filtered.Count == 0)
        {
            HistoryListPanel.Children.Add(new TextBlock
            {
                Text = string.IsNullOrEmpty(q) ? "暂无历史便签" : "没有匹配的便签",
                FontSize = TaoTokens.TypeCaption,
                Foreground = MutedTextBrush,
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 24, 0, 0)
            });
            return;
        }

        foreach (var note in filtered)
        {
            bool isActive = string.Equals(note.Id, _activeNoteId, StringComparison.OrdinalIgnoreCase);

            var card = new Border
            {
                CornerRadius = new CornerRadius(10),
                Background = isActive ? ActiveItemBgBrush : IdleItemBgBrush,
                BorderBrush = isActive ? ActiveItemBorderBrush : SubtleBorderBrush,
                BorderThickness = new Thickness(1),
                Padding = new Thickness(10, 8, 8, 8),
                Margin = new Thickness(0, 0, 0, 6),
                Cursor = Cursors.Hand
            };

            var rowGrid = new Grid();
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var textStack = new StackPanel();
            textStack.Children.Add(new TextBlock
            {
                Text = string.IsNullOrWhiteSpace(note.Title) ? "未命名便签" : note.Title,
                FontSize = TaoTokens.TypeBody,
                FontWeight = isActive ? FontWeights.SemiBold : FontWeights.Medium,
                Foreground = PrimaryTextBrush,
                TextTrimming = TextTrimming.CharacterEllipsis
            });

            string snippet = (note.Content ?? string.Empty).Replace("\r", " ").Replace("\n", " ").Trim();
            if (snippet.Length > 42) snippet = snippet[..42] + "…";
            textStack.Children.Add(new TextBlock
            {
                Text = string.IsNullOrEmpty(snippet) ? "空便签" : snippet,
                FontSize = TaoTokens.TypeMicro,
                Foreground = SecondaryTextBrush,
                Margin = new Thickness(0, 2, 0, 2),
                TextTrimming = TextTrimming.CharacterEllipsis
            });

            string verMeta = note.Versions.Count > 0 ? $" · v{Math.Max(1, note.CurrentVersionNumber)}" : string.Empty;
            textStack.Children.Add(new TextBlock
            {
                Text = FormatRelativeTime(note.UpdatedAtUtc.ToLocalTime()) + verMeta,
                FontSize = TaoTokens.TypeNano,
                Foreground = MutedTextBrush
            });

            Grid.SetColumn(textStack, 0);
            rowGrid.Children.Add(textStack);

            var delBtn = new Button
            {
                Style = (Style)FindResource("TaoTopBarButtonStyle"),
                Height = 22,
                MinWidth = 22,
                Padding = new Thickness(4, 0, 4, 0),
                VerticalAlignment = VerticalAlignment.Top,
                ToolTip = "删除此便签（点击二次确认）",
                Opacity = 0.45,
                Content = new MorphIcon { IconName = "Trash2", IconSize = 11.5, Foreground = MutedTextBrush }
            };
            System.Windows.Automation.AutomationProperties.SetName(delBtn, "删除此便签");
            string noteId = note.Id;
            delBtn.Click += (s, ev) =>
            {
                ev.Handled = true;
                TaoMotion.ArmOrExecute(delBtn, "确认删", () =>
                {
                    FlushPendingSave();
                    _services.Notes.DeleteNote(noteId);
                    LoadActiveNoteIntoEditor(_services.Notes.GetActiveNote(), focusEditor: false);
                    RenderHistoryList();
                });
            };
            Grid.SetColumn(delBtn, 1);
            rowGrid.Children.Add(delBtn);

            card.Child = rowGrid;
            card.MouseEnter += (_, _) =>
            {
                if (!isActive) card.Background = HoverItemBgBrush;
                delBtn.Opacity = 1.0;
            };
            card.MouseLeave += (_, _) =>
            {
                if (!isActive) card.Background = IdleItemBgBrush;
                if (!delBtn.IsKeyboardFocusWithin) delBtn.Opacity = 0.45;
            };
            card.MouseLeftButtonUp += (_, _) =>
            {
                if (isActive) return;
                FlushPendingSave();
                var selected = _services.Notes.SelectNote(noteId);
                if (selected is not null)
                {
                    LoadActiveNoteIntoEditor(selected, focusEditor: !_isQuickCopyMode);
                    RenderHistoryList();
                }
            };

            HistoryListPanel.Children.Add(card);
        }
    }

    private void RenderQuickCopyBlocks()
    {
        QuickCopyListPanel.Children.Clear();
        var blocks = QuickNotesPreviewHelper.BuildCopyBlocks(_pendingContent);

        if (blocks.Count == 0)
        {
            QuickCopyListPanel.Children.Add(new TextBlock
            {
                Text = "当前便签为空，切回「编辑」模式输入内容后即可按行一键复制。",
                FontSize = TaoTokens.TypeBodyL,
                Foreground = MutedTextBrush,
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 48, 0, 0)
            });
            return;
        }

        QuickCopyListPanel.Children.Add(new TextBlock
        {
            Text = $"共 {blocks.Count} 个可速抄片段 · 单击卡片立即复制，双击回到编辑",
            FontSize = TaoTokens.TypeCaption,
            Foreground = MutedTextBrush,
            Margin = new Thickness(4, 0, 4, 8)
        });

        var monoFont = (FontFamily)FindResource("TaoMonoFontFamily");

        foreach (var block in blocks)
        {
            var card = new Border
            {
                CornerRadius = new CornerRadius(10),
                Background = block.IsCodeBlock ? CodeBlockBgBrush : IdleItemBgBrush,
                BorderBrush = SubtleBorderBrush,
                BorderThickness = new Thickness(1),
                Padding = new Thickness(12, 9, 10, 9),
                Margin = new Thickness(0, 0, 0, 7),
                Cursor = Cursors.Hand
            };

            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var tb = new TextBlock
            {
                Text = block.Text,
                FontSize = block.IsCodeBlock ? Math.Max(12, _editorFontSize - 1.5) : _editorFontSize,
                FontFamily = block.IsCodeBlock ? monoFont : FontFamily,
                Foreground = PrimaryTextBrush,
                TextWrapping = TextWrapping.Wrap,
                LineHeight = (block.IsCodeBlock ? Math.Max(12, _editorFontSize - 1.5) : _editorFontSize) * 1.55,
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(tb, 0);
            grid.Children.Add(tb);

            var rightPanel = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(10, 0, 0, 0)
            };

            var copiedTag = new TextBlock
            {
                Text = "已复制",
                FontSize = TaoTokens.TypeCaption,
                FontWeight = FontWeights.SemiBold,
                Foreground = SuccessMintBrush,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 6, 0),
                Visibility = Visibility.Collapsed
            };
            rightPanel.Children.Add(copiedTag);

            if (!string.IsNullOrEmpty(block.FirstHttpUrl))
            {
                string safeUrl = block.FirstHttpUrl;
                var openBtn = new Button
                {
                    Style = (Style)FindResource("TaoTopBarButtonStyle"),
                    Width = 26,
                    Height = 26,
                    Padding = new Thickness(0),
                    Margin = new Thickness(0, 0, 4, 0),
                    ToolTip = $"打开链接：{safeUrl}",
                    Content = new MorphIcon { IconName = "ExternalLink", IconSize = 12.5, Foreground = AccentBlueBrush }
                };
                openBtn.Click += (_, ev) =>
                {
                    ev.Handled = true;
                    try { Process.Start(new ProcessStartInfo(safeUrl) { UseShellExecute = true }); } catch { }
                };
                rightPanel.Children.Add(openBtn);
            }

            var copyIcon = new MorphIcon { IconName = "Copy", IconSize = 13, Foreground = SecondaryTextBrush };
            var copyMiniBtn = new Button
            {
                Style = (Style)FindResource("TaoTopBarButtonStyle"),
                Width = 26,
                Height = 26,
                Padding = new Thickness(0),
                ToolTip = "复制此段",
                Content = copyIcon
            };

            void DoCopyBlock()
            {
                if (!TrySetClipboardText(block.Text)) return;
                copiedTag.Visibility = Visibility.Visible;
                copyIcon.IconName = "Check";
                copyIcon.Foreground = SuccessMintBrush;
                card.BorderBrush = SuccessMintBrush;

                var resetTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1100) };
                resetTimer.Tick += (_, _) =>
                {
                    resetTimer.Stop();
                    copiedTag.Visibility = Visibility.Collapsed;
                    copyIcon.IconName = "Copy";
                    copyIcon.Foreground = SecondaryTextBrush;
                    card.BorderBrush = SubtleBorderBrush;
                };
                resetTimer.Start();
            }

            copyMiniBtn.Click += (_, ev) =>
            {
                ev.Handled = true;
                DoCopyBlock();
            };
            rightPanel.Children.Add(copyMiniBtn);

            Grid.SetColumn(rightPanel, 1);
            grid.Children.Add(rightPanel);
            card.Child = grid;

            card.MouseEnter += (_, _) =>
            {
                if (copiedTag.Visibility != Visibility.Visible)
                {
                    card.Background = HoverItemBgBrush;
                    card.BorderBrush = ActiveItemBorderBrush;
                }
            };
            card.MouseLeave += (_, _) =>
            {
                card.Background = block.IsCodeBlock ? CodeBlockBgBrush : IdleItemBgBrush;
                if (copiedTag.Visibility != Visibility.Visible)
                    card.BorderBrush = SubtleBorderBrush;
            };
            card.MouseLeftButtonDown += (_, ev) =>
            {
                if (ev.ClickCount == 2)
                {
                    SwitchToEditAndHighlight(block.Text);
                    return;
                }
                DoCopyBlock();
            };

            QuickCopyListPanel.Children.Add(card);
        }
    }

    private void SwitchToEditAndHighlight(string snippet)
    {
        _isQuickCopyMode = false;
        ApplyModeVisuals();
        NoteEditor.Focus();
        if (!string.IsNullOrEmpty(snippet))
        {
            int pos = NoteEditor.Text.IndexOf(snippet, StringComparison.Ordinal);
            if (pos >= 0)
            {
                NoteEditor.Select(pos, snippet.Length);
                int lineIdx = NoteEditor.GetLineIndexFromCharacterIndex(pos);
                if (lineIdx >= 0) NoteEditor.ScrollToLine(lineIdx);
            }
        }
    }

    private void ApplyModeVisuals()
    {
        EditorContainer.Visibility = _isQuickCopyMode ? Visibility.Collapsed : Visibility.Visible;
        QuickCopyContainer.Visibility = _isQuickCopyMode ? Visibility.Visible : Visibility.Collapsed;

        BtnModeEdit.Background = _isQuickCopyMode ? Brushes.Transparent : ActiveModeBgBrush;
        BtnModeEdit.Foreground = _isQuickCopyMode ? SecondaryTextBrush : PrimaryTextBrush;
        BtnModeCopy.Background = _isQuickCopyMode ? ActiveModeBgBrush : Brushes.Transparent;
        BtnModeCopy.Foreground = _isQuickCopyMode ? PrimaryTextBrush : SecondaryTextBrush;

        if (_isQuickCopyMode)
        {
            FlushPendingSave();
            CloseFindBar();
            RenderQuickCopyBlocks();
        }
        UpdateCopyButtonLabel();
    }

    private void BtnModeEdit_Click(object sender, RoutedEventArgs e)
    {
        if (!_isQuickCopyMode) return;
        _isQuickCopyMode = false;
        ApplyModeVisuals();
        NoteEditor.Focus();
    }

    private void BtnModeCopy_Click(object sender, RoutedEventArgs e)
    {
        if (_isQuickCopyMode) return;
        _isQuickCopyMode = true;
        ApplyModeVisuals();
    }

    private void BtnCopyMain_Click(object sender, RoutedEventArgs e)
    {
        bool hasSel = !_isQuickCopyMode && NoteEditor.SelectionLength > 0;
        string toCopy = hasSel ? NoteEditor.SelectedText : _pendingContent;
        CopyTextToClipboard(toCopy, isSelection: hasSel);
    }

    private void CopyTextToClipboard(string text, bool isSelection)
    {
        if (string.IsNullOrEmpty(text)) return;
        if (!TrySetClipboardText(text)) return;

        CopyBtnIcon.IconName = "Check";
        CopyBtnLabel.Text = isSelection ? "已复制选中" : "已复制全文";
        _copyIconResetTimer.Stop();
        _copyIconResetTimer.Start();
    }

    private static bool TrySetClipboardText(string text)
    {
        try
        {
            Clipboard.SetDataObject(text, true);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private void MenuCopySelection_Click(object sender, RoutedEventArgs e)
    {
        if (NoteEditor.SelectionLength > 0)
            CopyTextToClipboard(NoteEditor.SelectedText, isSelection: true);
    }

    private void MenuCopyCurrentLine_Click(object sender, RoutedEventArgs e)
    {
        string line = QuickNotesPreviewHelper.GetLineAtCaret(NoteEditor.Text, NoteEditor.CaretIndex);
        if (!string.IsNullOrWhiteSpace(line))
            CopyTextToClipboard(line, isSelection: true);
    }

    private void MenuPastePlain_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (Clipboard.ContainsText())
            {
                string plain = Clipboard.GetText();
                int start = NoteEditor.SelectionStart;
                NoteEditor.SelectedText = plain;
                NoteEditor.CaretIndex = start + plain.Length;
                NoteEditor.SelectionLength = 0;
            }
        }
        catch { }
    }

    private void MenuSelectAll_Click(object sender, RoutedEventArgs e) => NoteEditor.SelectAll();

    private void AdjustFontSize(double delta)
    {
        _editorFontSize = Math.Clamp(_editorFontSize + delta, 12.0, 24.0);
        NoteEditor.FontSize = _editorFontSize;
        if (_isQuickCopyMode)
            RenderQuickCopyBlocks();
    }

    private void BtnFontDown_Click(object sender, RoutedEventArgs e) => AdjustFontSize(-1.0);
    private void BtnFontUp_Click(object sender, RoutedEventArgs e) => AdjustFontSize(1.0);

    private void ContentArea_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if ((Keyboard.Modifiers & ModifierKeys.Control) != 0)
        {
            AdjustFontSize(e.Delta > 0 ? 1.0 : -1.0);
            e.Handled = true;
        }
    }

    private void BtnPin_Click(object sender, RoutedEventArgs e)
    {
        Topmost = !Topmost;
        PinIcon.Foreground = Topmost ? AccentBlueBrush : SecondaryTextBrush;
        BtnPin.Background = Topmost ? ActiveModeBgBrush : Brushes.Transparent;
        BtnPin.ToolTip = Topmost ? "已置顶（再次点击取消置顶）" : "置顶浮窗（方便对照编辑和复制）";
    }

    private async void BtnSync_Click(object sender, RoutedEventArgs e)
    {
        FlushPendingSave();
        if (!_services.Config.Current.NotesSync.Enabled)
        {
            _services.Shell.OpenSettings(SettingsTab.Connections);
            return;
        }
        try
        {
            await _services.Notes.SyncNowAsync();
        }
        catch { }
    }

    private void BtnToggleSidebar_Click(object sender, RoutedEventArgs e)
    {
        _isSidebarVisible = !_isSidebarVisible;
        SidebarPanel.Visibility = _isSidebarVisible ? Visibility.Visible : Visibility.Collapsed;
        SidebarSeparator.Visibility = _isSidebarVisible ? Visibility.Visible : Visibility.Collapsed;
        SidebarColumn.Width = _isSidebarVisible ? new GridLength(206) : new GridLength(0);
        SidebarSepColumn.Width = _isSidebarVisible ? new GridLength(1) : new GridLength(0);
    }

    private void BtnNewNote_Click(object sender, RoutedEventArgs e) => CreateNewNoteAndFocus();

    private void CreateNewNoteAndFocus()
    {
        FlushPendingSave();
        var created = _services.Notes.CreateNewNote();
        _isQuickCopyMode = false;
        ApplyModeVisuals();
        LoadActiveNoteIntoEditor(created, focusEditor: true);
        RenderHistoryList();
    }

    private void SidebarSearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        _sidebarFilter = SidebarSearchBox.Text ?? string.Empty;
        SidebarSearchPlaceholder.Visibility = string.IsNullOrEmpty(_sidebarFilter) ? Visibility.Visible : Visibility.Collapsed;
        RenderHistoryList();
    }

    private void OpenFindBar()
    {
        if (_isQuickCopyMode)
        {
            _isQuickCopyMode = false;
            ApplyModeVisuals();
        }
        FindBar.Visibility = Visibility.Visible;
        if (NoteEditor.SelectionLength > 0 && NoteEditor.SelectionLength <= 48 && !NoteEditor.SelectedText.Contains('\n'))
        {
            FindInputBox.Text = NoteEditor.SelectedText;
        }
        FindInputBox.Focus();
        FindInputBox.SelectAll();
        UpdateFindMatchCount();
    }

    private void CloseFindBar()
    {
        FindBar.Visibility = Visibility.Collapsed;
        if (!_isQuickCopyMode)
            NoteEditor.Focus();
    }

    private void FindInputBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        FindPlaceholder.Visibility = string.IsNullOrEmpty(FindInputBox.Text) ? Visibility.Visible : Visibility.Collapsed;
        _lastFindIndex = -1;
        UpdateFindMatchCount();
        FindNext(forward: true, keepFocusInFindBox: true);
    }

    private void FindInputBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            bool back = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;
            FindNext(forward: !back, keepFocusInFindBox: true);
            e.Handled = true;
        }
    }

    private void BtnFindNext_Click(object sender, RoutedEventArgs e) => FindNext(forward: true, keepFocusInFindBox: false);
    private void BtnFindPrev_Click(object sender, RoutedEventArgs e) => FindNext(forward: false, keepFocusInFindBox: false);
    private void BtnFindClose_Click(object sender, RoutedEventArgs e) => CloseFindBar();

    private void UpdateFindMatchCount()
    {
        string q = FindInputBox.Text ?? string.Empty;
        if (string.IsNullOrEmpty(q))
        {
            FindCountText.Text = string.Empty;
            return;
        }
        string text = NoteEditor.Text ?? string.Empty;
        int count = 0, pos = 0;
        while ((pos = text.IndexOf(q, pos, StringComparison.OrdinalIgnoreCase)) >= 0)
        {
            count++;
            pos += Math.Max(1, q.Length);
        }
        FindCountText.Text = count == 0 ? "无匹配" : $"{count} 处";
    }

    private void FindNext(bool forward, bool keepFocusInFindBox)
    {
        string q = FindInputBox.Text ?? string.Empty;
        string text = NoteEditor.Text ?? string.Empty;
        if (string.IsNullOrEmpty(q) || string.IsNullOrEmpty(text)) return;

        int hit;
        if (forward)
        {
            int start = _lastFindIndex >= 0 ? Math.Min(_lastFindIndex + 1, text.Length) : 0;
            hit = text.IndexOf(q, start, StringComparison.OrdinalIgnoreCase);
            if (hit < 0 && start > 0)
                hit = text.IndexOf(q, 0, StringComparison.OrdinalIgnoreCase);
        }
        else
        {
            int start = _lastFindIndex > 0 ? _lastFindIndex - 1 : text.Length - 1;
            hit = start >= 0 ? text.LastIndexOf(q, start, StringComparison.OrdinalIgnoreCase) : -1;
            if (hit < 0)
                hit = text.LastIndexOf(q, text.Length - 1, StringComparison.OrdinalIgnoreCase);
        }

        if (hit >= 0)
        {
            _lastFindIndex = hit;
            NoteEditor.Select(hit, q.Length);
            int line = NoteEditor.GetLineIndexFromCharacterIndex(hit);
            if (line >= 0) NoteEditor.ScrollToLine(line);
            if (!keepFocusInFindBox) NoteEditor.Focus();
        }
    }

    private void BtnClose_Click(object sender, RoutedEventArgs e) => RequestCloseWithMotion();

    private static string DeriveInlineTitle(string content)
    {
        if (string.IsNullOrWhiteSpace(content)) return "随手便签";
        foreach (string line in content.Split('\n'))
        {
            string t = line.Trim();
            if (!string.IsNullOrEmpty(t))
                return t.Length > 24 ? t[..24] + "…" : t;
        }
        return "随手便签";
    }

    private static string FormatRelativeTime(DateTime localTime)
    {
        var diff = DateTime.Now - localTime;
        if (diff.TotalSeconds < 60) return "刚刚";
        if (diff.TotalMinutes < 60) return $"{(int)diff.TotalMinutes} 分钟前";
        if (diff.TotalHours < 24 && localTime.Date == DateTime.Today) return $"今天 {localTime:HH:mm}";
        if (localTime.Date == DateTime.Today.AddDays(-1)) return $"昨天 {localTime:HH:mm}";
        return localTime.ToString("MM-dd HH:mm");
    }
}

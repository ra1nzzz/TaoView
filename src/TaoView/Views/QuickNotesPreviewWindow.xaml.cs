using System.Diagnostics;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using TaoView.Controls;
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

        // Handle unclosed fenced block gracefully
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
    private static readonly Brush PrimaryTextBrush = Freeze(Color.FromArgb(0xFF, 0xFF, 0xFF, 0xFF));
    private static readonly Brush SecondaryTextBrush = Freeze(Color.FromArgb(0xB8, 0xFF, 0xFF, 0xFF));
    private static readonly Brush MutedTextBrush = Freeze(Color.FromArgb(0x78, 0xFF, 0xFF, 0xFF));
    private static readonly Brush AccentBlueBrush = Freeze(Color.FromArgb(0xFF, 0x59, 0xA4, 0xFF));
    private static readonly Brush SuccessMintBrush = Freeze(Color.FromArgb(0xFF, 0x3A, 0xD2, 0x9F));
    private static readonly Brush WarnAmberBrush = Freeze(Color.FromArgb(0xFF, 0xF2, 0xBE, 0x00));
    private static readonly Brush ActiveItemBgBrush = Freeze(Color.FromArgb(0x2E, 0x3D, 0x7F, 0xFF));
    private static readonly Brush ActiveItemBorderBrush = Freeze(Color.FromArgb(0x7A, 0x59, 0xA4, 0xFF));
    private static readonly Brush IdleItemBgBrush = Freeze(Color.FromArgb(0x10, 0xFF, 0xFF, 0xFF));
    private static readonly Brush HoverItemBgBrush = Freeze(Color.FromArgb(0x1E, 0xFF, 0xFF, 0xFF));
    private static readonly Brush SubtleBorderBrush = Freeze(Color.FromArgb(0x1E, 0xFF, 0xFF, 0xFF));
    private static readonly Brush CodeBlockBgBrush = Freeze(Color.FromArgb(0x42, 0x09, 0x0B, 0x10));
    private static readonly Brush ActiveModeBgBrush = Freeze(Color.FromArgb(0x3C, 0x3D, 0x7F, 0xFF));

    private readonly ITaoViewServices _services;
    private readonly DispatcherTimer _saveDebounceTimer;
    private readonly DispatcherTimer _saveIconResetTimer;
    private readonly DispatcherTimer _copyIconResetTimer;

    private bool _isUpdatingEditor;
    private bool _hasUnsavedEdits;
    private bool _isQuickCopyMode;
    private bool _isSidebarVisible = true;
    private bool _isClosingAnimated;
    private double _editorFontSize = 15.0;
    private string _pendingContent = string.Empty;
    private string _activeNoteId = string.Empty;
    private string _sidebarFilter = string.Empty;
    private int _lastFindIndex = -1;

    public QuickNotesPreviewWindow(ITaoViewServices services)
    {
        _services = services;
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

        _services.Notes.ActiveNoteChanged += OnNotesActiveChanged;
        _services.Notes.HistoryChanged += OnNotesHistoryChanged;
        _services.Notes.SyncStateChanged += OnNotesSyncStateChanged;

        TaoMotion.ApplyHighContrastFallback(RootSurface);
        ApplyModeVisuals();
        LoadActiveNoteIntoEditor(_services.Notes.GetActiveNote(), focusEditor: true);
        RenderHistoryList();
        RenderSyncStatus(_services.Notes.SyncState);
    }

    private static SolidColorBrush Freeze(Color c)
    {
        var br = new SolidColorBrush(c);
        br.Freeze();
        return br;
    }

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
        FlushPendingSave();
        _saveDebounceTimer.Stop();
        _saveIconResetTimer.Stop();
        _copyIconResetTimer.Stop();

        _services.Notes.ActiveNoteChanged -= OnNotesActiveChanged;
        _services.Notes.HistoryChanged -= OnNotesHistoryChanged;
        _services.Notes.SyncStateChanged -= OnNotesSyncStateChanged;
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
        _activeNoteId = entry.Id;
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
        _hasUnsavedEdits = false;
        _services.Notes.UpdateActiveNoteContent(_pendingContent);
    }

    private void CommitSave(bool showCheck)
    {
        _saveDebounceTimer.Stop();
        _hasUnsavedEdits = false;
        _services.Notes.UpdateActiveNoteContent(_pendingContent);
        UpdateHeaderAndStats(_services.Notes.GetActiveNote());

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
        // Don't clobber active typing for the exact same note
        if (string.Equals(entry.Id, _activeNoteId, StringComparison.OrdinalIgnoreCase) &&
            NoteEditor.IsKeyboardFocused &&
            _hasUnsavedEdits)
        {
            return;
        }
        LoadActiveNoteIntoEditor(entry, focusEditor: false);
        RenderHistoryList();
    });

    private void OnNotesHistoryChanged(IReadOnlyList<QuickNoteEntry> history) => Dispatcher.BeginInvoke(RenderHistoryList);

    private void OnNotesSyncStateChanged(NotesSyncState state) => Dispatcher.BeginInvoke(() => RenderSyncStatus(state));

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
                FontSize = 11.5,
                Foreground = MutedTextBrush,
                HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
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
                FontSize = 12,
                FontWeight = isActive ? FontWeights.SemiBold : FontWeights.Medium,
                Foreground = PrimaryTextBrush,
                TextTrimming = TextTrimming.CharacterEllipsis
            });

            string snippet = (note.Content ?? string.Empty).Replace("\r", " ").Replace("\n", " ").Trim();
            if (snippet.Length > 42) snippet = snippet[..42] + "…";
            textStack.Children.Add(new TextBlock
            {
                Text = string.IsNullOrEmpty(snippet) ? "空便签" : snippet,
                FontSize = 10.5,
                Foreground = SecondaryTextBrush,
                Margin = new Thickness(0, 2, 0, 2),
                TextTrimming = TextTrimming.CharacterEllipsis
            });
            textStack.Children.Add(new TextBlock
            {
                Text = FormatRelativeTime(note.UpdatedAtUtc.ToLocalTime()),
                FontSize = 9.5,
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
                Opacity = 0.0,
                Content = new MorphIcon { IconName = "Trash2", IconSize = 11.5, Foreground = MutedTextBrush }
            };
            string noteId = note.Id;
            delBtn.Click += (s, ev) =>
            {
                ev.Handled = true;
                TaoMotion.ArmOrExecute(delBtn, "确认删", () =>
                {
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
                delBtn.Opacity = 0.0;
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
                FontSize = 13,
                Foreground = MutedTextBrush,
                HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
                Margin = new Thickness(0, 48, 0, 0)
            });
            return;
        }

        QuickCopyListPanel.Children.Add(new TextBlock
        {
            Text = $"共 {blocks.Count} 个可速抄片段 · 单击卡片立即复制，双击回到编辑",
            FontSize = 11,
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
                FontSize = 11,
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
            _services.Shell.OpenSettings(SettingsTab.Widgets);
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
        SidebarColumn.Width = _isSidebarVisible ? new GridLength(216) : new GridLength(0);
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

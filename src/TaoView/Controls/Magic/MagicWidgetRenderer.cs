using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using TaoView.Controls.Motion;
using TaoView.Models;
using Brush = System.Windows.Media.Brush;
using Brushes = System.Windows.Media.Brushes;
using Button = System.Windows.Controls.Button;
using CheckBox = System.Windows.Controls.CheckBox;
using Color = System.Windows.Media.Color;
using ColorConverter = System.Windows.Media.ColorConverter;
using Cursors = System.Windows.Input.Cursors;
using HorizontalAlignment = System.Windows.HorizontalAlignment;
using Key = System.Windows.Input.Key;
using Orientation = System.Windows.Controls.Orientation;
using SolidColorBrush = System.Windows.Media.SolidColorBrush;
using TextBox = System.Windows.Controls.TextBox;
using VerticalAlignment = System.Windows.VerticalAlignment;

namespace TaoView.Controls.Magic;

/// <summary>
/// Pure native WPF declarative renderer for strongly-typed immutable MagicViewNode trees.
/// Zero WebView2, zero XamlReader, zero reflection, zero DropShadowEffect on L1 desktop cards.
/// </summary>
public sealed class MagicWidgetRenderer
{
    public delegate void MagicActionHandler(string nodeId, MagicTrigger trigger, string? text, bool? isChecked, Guid? rowId);

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<Color, SolidColorBrush> BrushCache = new();

    private static readonly Color PrimaryColor = Color.FromArgb(0xF2, 0xFF, 0xFF, 0xFF);
    private static readonly Color MutedColor = Color.FromArgb(0x99, 0xFF, 0xFF, 0xFF);
    private static readonly Color DefaultAccentColor = Color.FromRgb(0x3D, 0x7F, 0xFF);
    private static readonly Color SuccessColor = Color.FromRgb(0x3A, 0xD2, 0x9F);
    private static readonly Color WarningColor = Color.FromRgb(0xF2, 0xBE, 0x00);
    private static readonly Color DangerColor = Color.FromRgb(0xE5, 0x48, 0x4D);

    private static readonly Brush PrimaryBrush = Freeze(PrimaryColor);
    private static readonly Brush MutedBrush = Freeze(MutedColor);
    private static readonly Brush SuccessBrush = Freeze(SuccessColor);
    private static readonly Brush WarningBrush = Freeze(WarningColor);
    private static readonly Brush DangerBrush = Freeze(DangerColor);
    private static readonly Brush SubCardFill = Freeze(Color.FromArgb(0x12, 0xFF, 0xFF, 0xFF));
    private static readonly Brush SubCardBorder = Freeze(Color.FromArgb(0x1E, 0xFF, 0xFF, 0xFF));
    private static readonly Brush TrackFill = Freeze(Color.FromArgb(0x22, 0xFF, 0xFF, 0xFF));
    private static readonly Brush DividerBrush = Freeze(Color.FromArgb(0x1A, 0xFF, 0xFF, 0xFF));
    private static readonly Brush HoverFill = Freeze(Color.FromArgb(0x16, 0xFF, 0xFF, 0xFF));

    private readonly FrameworkElement _resourceHost;
    private readonly Dictionary<string, string> _inputDrafts;
    private readonly Dictionary<string, int> _listPages;
    private readonly MagicActionHandler _onAction;
    private readonly Action<string, string, string> _onOpenFeedItem;
    private readonly Action<string, string, string> _onToggleFeedPin;
    private readonly Action _requestRerender;
    private readonly Action<string?, int> _onFocusChanged;
    private readonly MagicSize _cardSize;
    private readonly bool _isSourceLoading;

    public string? ActiveFocusedInputId { get; set; }
    public int ActiveFocusedCaretIndex { get; set; }
    public TextBox? RestoredFocusTextBox { get; private set; }
    public List<MagicFeedControl> RenderedFeeds { get; } = new();

    public MagicWidgetRenderer(
        FrameworkElement resourceHost,
        Dictionary<string, string> inputDrafts,
        Dictionary<string, int> listPages,
        MagicActionHandler onAction,
        Action requestRerender,
        Action<string?, int> onFocusChanged,
        Action<string, string, string>? onOpenFeedItem = null,
        MagicSize cardSize = MagicSize.Wide17x8,
        bool isSourceLoading = false,
        Action<string, string, string>? onToggleFeedPin = null)
    {
        _resourceHost = resourceHost;
        _inputDrafts = inputDrafts;
        _listPages = listPages;
        _onAction = onAction;
        _requestRerender = requestRerender;
        _onFocusChanged = onFocusChanged;
        _onOpenFeedItem = onOpenFeedItem ?? ((_, _, _) => { });
        _onToggleFeedPin = onToggleFeedPin ?? ((_, _, _) => { });
        _cardSize = cardSize;
        _isSourceLoading = isSourceLoading;
    }

    public UIElement Render(MagicViewNode root, string accentHex)
    {
        RestoredFocusTextBox = null;
        RenderedFeeds.Clear();
        Color accent = ParseHexColor(accentHex, DefaultAccentColor);
        return RenderNode(root, accent, depth: 0);
    }

    private UIElement RenderNode(MagicViewNode node, Color accent, int depth)
    {
        if (depth > 10) return new FrameworkElement();

        return node.Kind switch
        {
            MagicNodeKind.VStack => RenderStack(node, isHorizontal: false, accent, depth),
            MagicNodeKind.HStack => RenderStack(node, isHorizontal: true, accent, depth),
            MagicNodeKind.Grid => RenderGrid(node, accent, depth),
            MagicNodeKind.Card => RenderCard(node, accent, depth),
            MagicNodeKind.Icon => RenderIcon(node, accent),
            MagicNodeKind.Text => RenderText(node, accent),
            MagicNodeKind.Badge => RenderBadge(node, accent),
            MagicNodeKind.Metric => RenderMetric(node, accent),
            MagicNodeKind.ProgressBar => RenderProgressBar(node, accent),
            MagicNodeKind.ProgressRing => RenderProgressRing(node, accent),
            MagicNodeKind.Button => RenderButton(node, accent),
            MagicNodeKind.IconButton => RenderIconButton(node, accent),
            MagicNodeKind.Toggle => RenderToggle(node, accent),
            MagicNodeKind.TextInput => RenderTextInput(node, accent),
            MagicNodeKind.Checklist => RenderChecklist(node, accent),
            MagicNodeKind.List => RenderList(node, accent),
            MagicNodeKind.Feed => RenderFeed(node, accent),
            MagicNodeKind.Sparkline => RenderSparkline(node, accent),
            MagicNodeKind.Spacer => RenderSpacer(node),
            MagicNodeKind.Divider => RenderDivider(),
            _ => new FrameworkElement()
        };
    }

    private UIElement RenderStack(MagicViewNode node, bool isHorizontal, Color accent, int depth)
    {
        double gap = Math.Clamp(node.Gap, 0, 16);
        double pad = Math.Clamp(node.Padding, 0, 16);
        var children = node.Children.IsDefault ? ImmutableArray<MagicViewNode>.Empty : node.Children;

        bool hasGrow = false;
        foreach (var ch in children)
        {
            if (ch.Grow > 0) { hasGrow = true; break; }
        }

        UIElement container;
        if (hasGrow || node.Align == MagicAlign.SpaceBetween)
        {
            var grid = new Grid();
            bool spaceBetween = node.Align == MagicAlign.SpaceBetween && !hasGrow && children.Length > 1;
            int slotIndex = 0;

            for (int i = 0; i < children.Length; i++)
            {
                var ch = children[i];
                var childEl = RenderNode(ch, accent, depth + 1);
                ApplyCrossAxisAlignment(childEl, node.Align, isHorizontal);

                if (spaceBetween && i > 0)
                {
                    if (isHorizontal)
                        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                    else
                        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
                    slotIndex++;
                }

                var len = ch.Grow > 0
                    ? new GridLength(Math.Clamp(ch.Grow, 1, 4), GridUnitType.Star)
                    : GridLength.Auto;

                if (isHorizontal)
                {
                    grid.ColumnDefinitions.Add(new ColumnDefinition { Width = len });
                    Grid.SetColumn(childEl, slotIndex);
                    if (!spaceBetween && i > 0 && gap > 0 && childEl is FrameworkElement fe)
                        fe.Margin = AddMargin(fe.Margin, gap, 0, 0, 0);
                }
                else
                {
                    grid.RowDefinitions.Add(new RowDefinition { Height = len });
                    Grid.SetRow(childEl, slotIndex);
                    if (!spaceBetween && i > 0 && gap > 0 && childEl is FrameworkElement fe)
                        fe.Margin = AddMargin(fe.Margin, 0, gap, 0, 0);
                }

                grid.Children.Add(childEl);
                slotIndex++;
            }

            container = grid;
        }
        else
        {
            var sp = new StackPanel
            {
                Orientation = isHorizontal ? Orientation.Horizontal : Orientation.Vertical
            };

            if (isHorizontal)
            {
                sp.HorizontalAlignment = node.Align switch
                {
                    MagicAlign.Center => HorizontalAlignment.Center,
                    MagicAlign.End => HorizontalAlignment.Right,
                    MagicAlign.Start => HorizontalAlignment.Left,
                    _ => HorizontalAlignment.Stretch
                };
            }
            else
            {
                sp.VerticalAlignment = node.Align switch
                {
                    MagicAlign.Center => VerticalAlignment.Center,
                    MagicAlign.End => VerticalAlignment.Bottom,
                    MagicAlign.Start => VerticalAlignment.Top,
                    _ => VerticalAlignment.Stretch
                };
            }

            for (int i = 0; i < children.Length; i++)
            {
                var childEl = RenderNode(children[i], accent, depth + 1);
                ApplyCrossAxisAlignment(childEl, node.Align, isHorizontal);
                if (i > 0 && gap > 0 && childEl is FrameworkElement fe)
                {
                    fe.Margin = isHorizontal
                        ? AddMargin(fe.Margin, gap, 0, 0, 0)
                        : AddMargin(fe.Margin, 0, gap, 0, 0);
                }
                sp.Children.Add(childEl);
            }

            container = sp;
        }

        if (pad > 0)
        {
            return new Border { Padding = new Thickness(pad), Child = container };
        }
        return container;
    }

    private UIElement RenderGrid(MagicViewNode node, Color accent, int depth)
    {
        int cols = Math.Clamp(node.Columns, 1, 4);
        double gap = Math.Clamp(node.Gap, 0, 16);
        var children = node.Children.IsDefault ? ImmutableArray<MagicViewNode>.Empty : node.Children;

        var ug = new UniformGrid { Columns = cols };
        double half = gap * 0.5;
        for (int i = 0; i < children.Length; i++)
        {
            var el = RenderNode(children[i], accent, depth + 1);
            if (gap > 0 && el is FrameworkElement fe)
            {
                int col = i % cols;
                int row = i / cols;
                fe.Margin = AddMargin(fe.Margin, col > 0 ? half : 0, row > 0 ? half : 0, col < cols - 1 ? half : 0, half);
            }
            ug.Children.Add(el);
        }
        return ug;
    }

    private UIElement RenderCard(MagicViewNode node, Color accent, int depth)
    {
        double pad = Math.Clamp(node.Padding > 0 ? node.Padding : 8, 0, 16);
        var children = node.Children.IsDefault ? ImmutableArray<MagicViewNode>.Empty : node.Children;
        UIElement? child = children.Length switch
        {
            0 => null,
            1 => RenderNode(children[0], accent, depth + 1),
            _ => RenderStack(node with { Kind = MagicNodeKind.VStack, Padding = 0 }, false, accent, depth + 1)
        };

        return new Border
        {
            Background = SubCardFill,
            BorderBrush = SubCardBorder,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(TaoTokens.RadiusMd),
            Padding = new Thickness(pad),
            Child = child
        };
    }

    private UIElement RenderIcon(MagicViewNode node, Color accent)
    {
        double sz = node.Size > 0 ? Math.Clamp(node.Size, 10, 36) : 16;
        return new MorphIcon
        {
            IconName = string.IsNullOrWhiteSpace(node.Icon) ? "Sparkles" : node.Icon,
            IconSize = sz,
            Foreground = ResolveToneBrush(node.Tone, accent),
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center
        };
    }

    private UIElement RenderText(MagicViewNode node, Color accent)
    {
        (double fontSize, FontWeight weight, bool tabular) = node.Role switch
        {
            MagicTextRole.Caption => (11.5, FontWeights.Normal, false),
            MagicTextRole.Heading => (16.0, FontWeights.SemiBold, true),
            MagicTextRole.Title => (22.0, FontWeights.Bold, true),
            _ => (13.0, FontWeights.Normal, false)
        };

        int maxLines = Math.Clamp(node.MaxLines, 1, 4);
        var tb = new TextBlock
        {
            Text = node.Text ?? string.Empty,
            FontSize = fontSize,
            FontWeight = weight,
            Foreground = ResolveToneBrush(node.Tone, accent),
            TextWrapping = maxLines > 1 ? TextWrapping.Wrap : TextWrapping.NoWrap,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
            TextAlignment = node.Align switch
            {
                MagicAlign.Center => TextAlignment.Center,
                MagicAlign.End => TextAlignment.Right,
                _ => TextAlignment.Left
            }
        };

        if (maxLines > 1)
        {
            double lh = Math.Round(fontSize * 1.38);
            tb.LineHeight = lh;
            tb.LineStackingStrategy = LineStackingStrategy.BlockLineHeight;
            tb.MaxHeight = lh * maxLines + 2;
        }

        if (tabular)
        {
            Typography.SetNumeralAlignment(tb, FontNumeralAlignment.Tabular);
        }
        return tb;
    }

    private UIElement RenderBadge(MagicViewNode node, Color accent)
    {
        Color c = ResolveToneColor(node.Tone, accent);
        var sp = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        if (!string.IsNullOrWhiteSpace(node.Icon))
        {
            sp.Children.Add(new MorphIcon
            {
                IconName = node.Icon,
                IconSize = 11,
                Foreground = Freeze(c),
                Margin = new Thickness(0, 0, 4, 0),
                VerticalAlignment = VerticalAlignment.Center
            });
        }
        sp.Children.Add(new TextBlock
        {
            Text = node.Text ?? string.Empty,
            FontSize = TaoTokens.TypeMicro,
            FontWeight = FontWeights.SemiBold,
            Foreground = Freeze(c),
            VerticalAlignment = VerticalAlignment.Center
        });

        return new Border
        {
            Background = Freeze(Color.FromArgb(0x2E, c.R, c.G, c.B)),
            BorderBrush = Freeze(Color.FromArgb(0x55, c.R, c.G, c.B)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(TaoTokens.RadiusChip),
            Padding = new Thickness(7, 2, 7, 2),
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Left,
            Child = sp
        };
    }

    private UIElement RenderMetric(MagicViewNode node, Color accent)
    {
        var sp = new StackPanel { VerticalAlignment = VerticalAlignment.Center };

        // Label (caption) stored in Placeholder or Subtext? Handle both conventions cleanly:
        // Convention A: Text = value display, Placeholder = label, Unit = unit, Subtext = subtext
        // Convention B: Text = label, Subtext = subtext, Value = numeric value (if Placeholder empty & Text looks like label)
        string label = node.Placeholder ?? string.Empty;
        string valText = node.Text ?? string.Empty;

        if (!string.IsNullOrEmpty(label))
        {
            sp.Children.Add(new TextBlock
            {
                Text = label,
                FontSize = TaoTokens.TypeCaption,
                Foreground = MutedBrush,
                TextTrimming = TextTrimming.CharacterEllipsis
            });
        }

        var valRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 2, 0, 0) };
        var valTb = new TextBlock
        {
            Text = valText,
            FontSize = TaoTokens.TypeHeadline,
            FontWeight = FontWeights.SemiBold,
            Foreground = ResolveToneBrush(node.Tone, accent),
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        Typography.SetNumeralAlignment(valTb, FontNumeralAlignment.Tabular);
        valRow.Children.Add(valTb);

        if (!string.IsNullOrWhiteSpace(node.Unit))
        {
            valRow.Children.Add(new TextBlock
            {
                Text = node.Unit,
                FontSize = TaoTokens.TypeCaption,
                Foreground = MutedBrush,
                VerticalAlignment = VerticalAlignment.Bottom,
                Margin = new Thickness(3, 0, 0, 3)
            });
        }
        sp.Children.Add(valRow);

        if (!string.IsNullOrWhiteSpace(node.Subtext))
        {
            sp.Children.Add(new TextBlock
            {
                Text = node.Subtext,
                FontSize = TaoTokens.TypeMicro,
                Foreground = MutedBrush,
                TextTrimming = TextTrimming.CharacterEllipsis,
                Margin = new Thickness(0, 1, 0, 0)
            });
        }

        return sp;
    }

    private UIElement RenderProgressBar(MagicViewNode node, Color accent)
    {
        double ratio = (double.IsFinite(node.Max) && node.Max > 0 && double.IsFinite(node.Value))
            ? Math.Clamp(node.Value / node.Max, 0.0, 1.0)
            : 0.0;

        var barGrid = new Grid();
        barGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(Math.Max(0.0001, ratio), GridUnitType.Star) });
        barGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(Math.Max(0.0001, 1.0 - ratio), GridUnitType.Star) });

        if (ratio > 0.001)
        {
            var fill = new Border
            {
                Background = ResolveToneBrush(node.Tone, accent),
                CornerRadius = new CornerRadius(TaoTokens.RadiusSm)
            };
            Grid.SetColumn(fill, 0);
            barGrid.Children.Add(fill);
        }

        return new Border
        {
            Height = 6,
            CornerRadius = new CornerRadius(TaoTokens.RadiusSm),
            Background = TrackFill,
            ClipToBounds = true,
            Child = barGrid
        };
    }

    private UIElement RenderProgressRing(MagicViewNode node, Color accent)
    {
        double sz = node.Size > 0 ? Math.Clamp(node.Size, 36, 108) : 68;
        double pct = (double.IsFinite(node.Max) && node.Max > 0 && double.IsFinite(node.Value))
            ? Math.Clamp(node.Value / node.Max * 100.0, 0.0, 100.0)
            : 0.0;

        var host = new Grid
        {
            Width = sz,
            Height = sz,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };

        host.Children.Add(new RingProgressControl
        {
            Width = sz,
            Height = sz,
            StrokeThickness = sz >= 72 ? 5.0 : 4.0,
            Percentage = pct,
            AccentBrush = ResolveToneBrush(node.Tone, accent)
        });

        if (!string.IsNullOrWhiteSpace(node.Text) || !string.IsNullOrWhiteSpace(node.Subtext))
        {
            var center = new StackPanel
            {
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            if (!string.IsNullOrWhiteSpace(node.Text))
            {
                var mainTb = new TextBlock
                {
                    Text = node.Text,
                    FontSize = sz >= 72 ? 15 : (sz >= 56 ? 13 : 11),
                    FontWeight = FontWeights.SemiBold,
                    Foreground = PrimaryBrush,
                    HorizontalAlignment = HorizontalAlignment.Center
                };
                Typography.SetNumeralAlignment(mainTb, FontNumeralAlignment.Tabular);
                center.Children.Add(mainTb);
            }
            if (!string.IsNullOrWhiteSpace(node.Subtext))
            {
                center.Children.Add(new TextBlock
                {
                    Text = node.Subtext,
                    FontSize = TaoTokens.TypeNano,
                    Foreground = MutedBrush,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    Margin = new Thickness(0, 1, 0, 0)
                });
            }
            host.Children.Add(center);
        }

        return host;
    }

    private UIElement RenderButton(MagicViewNode node, Color accent)
    {
        string styleKey = node.ButtonVariant switch
        {
            MagicButtonVariant.Primary => "TaoPrimaryButtonStyle",
            MagicButtonVariant.Danger => "TaoDangerButtonStyle",
            MagicButtonVariant.Subtle => "MagicSubtleButtonStyle",
            _ => "TaoGlassButtonStyle"
        };

        var sp = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };

        if (!string.IsNullOrWhiteSpace(node.Icon))
        {
            sp.Children.Add(new MorphIcon
            {
                IconName = node.Icon,
                IconSize = 12.5,
                Foreground = PrimaryBrush,
                Margin = new Thickness(0, 0, string.IsNullOrEmpty(node.Text) ? 0 : 5, 0),
                VerticalAlignment = VerticalAlignment.Center
            });
        }

        if (!string.IsNullOrEmpty(node.Text))
        {
            sp.Children.Add(new TextBlock
            {
                Text = node.Text,
                FontSize = TaoTokens.TypeBody,
                VerticalAlignment = VerticalAlignment.Center
            });
        }

        var btn = new Button
        {
            Style = TryFindStyle(styleKey),
            Padding = new Thickness(11, 4.5, 11, 4.5),
            Content = sp,
            IsEnabled = node.CanClick,
            ToolTip = string.IsNullOrWhiteSpace(node.ActionHint) ? null : node.ActionHint
        };

        string id = node.Id;
        btn.Click += (_, e) =>
        {
            e.Handled = true;
            _onAction(id, MagicTrigger.Click, null, null, null);
        };
        return btn;
    }

    private UIElement RenderIconButton(MagicViewNode node, Color accent)
    {
        string styleKey = node.ButtonVariant switch
        {
            MagicButtonVariant.Primary => "TaoPrimaryButtonStyle",
            MagicButtonVariant.Danger => "TaoDangerButtonStyle",
            MagicButtonVariant.Subtle => "MagicSubtleButtonStyle",
            _ => "TaoGlassButtonStyle"
        };

        string iconName = string.IsNullOrWhiteSpace(node.Icon) ? "Sparkles" : node.Icon;
        var iconCtrl = new MorphIcon
        {
            IconName = iconName,
            IconSize = 13.5,
            Foreground = node.Tone == MagicTone.Primary ? PrimaryBrush : ResolveToneBrush(node.Tone, accent)
        };

        var btn = new Button
        {
            Style = TryFindStyle(styleKey),
            Width = 28,
            Height = 28,
            Padding = new Thickness(0),
            ToolTip = string.IsNullOrWhiteSpace(node.Text) ? node.ActionHint : node.Text,
            IsEnabled = node.CanClick,
            Content = iconCtrl
        };

        string id = node.Id;
        bool isRefreshIcon = iconName.Equals("RefreshCw", StringComparison.OrdinalIgnoreCase)
            || iconName.Equals("RefreshCcw", StringComparison.OrdinalIgnoreCase)
            || iconName.Equals("RotateCw", StringComparison.OrdinalIgnoreCase);
        btn.Click += (_, e) =>
        {
            e.Handled = true;
            if (isRefreshIcon) TaoMotion.SpinOnce(iconCtrl);
            _onAction(id, MagicTrigger.Click, null, null, null);
        };
        return btn;
    }

    private UIElement RenderToggle(MagicViewNode node, Color accent)
    {
        var dp = new DockPanel { VerticalAlignment = VerticalAlignment.Center };
        var chk = new CheckBox
        {
            Style = TryFindStyle("TaoToggleSwitchStyle"),
            IsChecked = node.Checked,
            IsEnabled = node.CanChange,
            VerticalAlignment = VerticalAlignment.Center
        };

        string id = node.Id;
        chk.Click += (_, e) =>
        {
            e.Handled = true;
            _onAction(id, MagicTrigger.Change, null, chk.IsChecked == true, null);
        };

        DockPanel.SetDock(chk, Dock.Right);
        dp.Children.Add(chk);
        dp.Children.Add(new TextBlock
        {
            Text = node.Text ?? string.Empty,
            FontSize = TaoTokens.TypeBody,
            Foreground = PrimaryBrush,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(0, 0, 8, 0)
        });
        return dp;
    }

    private UIElement RenderTextInput(MagicViewNode node, Color accent)
    {
        string id = node.Id;
        string initialText = _inputDrafts.TryGetValue(id, out var draft) ? draft : (node.Text ?? string.Empty);

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var inputHost = new Grid();
        var placeholder = new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(node.Placeholder) ? "输入内容..." : node.Placeholder,
            FontSize = TaoTokens.TypeBody,
            Foreground = MutedBrush,
            IsHitTestVisible = false,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(10, 0, 8, 0),
            Visibility = string.IsNullOrEmpty(initialText) ? Visibility.Visible : Visibility.Collapsed
        };

        var tb = new TextBox
        {
            Style = TryFindStyle("TaoGlassTextBoxStyle"),
            Text = initialText,
            MaxLength = Math.Clamp(node.MaxLength > 0 ? node.MaxLength : 120, 1, 256),
            FontSize = TaoTokens.TypeBody,
            Height = 28,
            Padding = new Thickness(8, 3, 8, 3),
            VerticalContentAlignment = VerticalAlignment.Center
        };

        void Submit()
        {
            string val = tb.Text.Trim();
            if (string.IsNullOrEmpty(val)) return;
            if (node.ClearOnSubmit)
            {
                _inputDrafts[id] = string.Empty;
                tb.Text = string.Empty;
            }
            _onAction(id, MagicTrigger.Submit, val, null, null);
        }

        tb.TextChanged += (_, _) =>
        {
            _inputDrafts[id] = tb.Text;
            placeholder.Visibility = string.IsNullOrEmpty(tb.Text) ? Visibility.Visible : Visibility.Collapsed;
        };

        tb.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter)
            {
                e.Handled = true;
                Submit();
            }
            else if (e.Key == Key.Escape)
            {
                e.Handled = true;
                _inputDrafts[id] = string.Empty;
                tb.Text = string.Empty;
            }
        };

        tb.GotKeyboardFocus += (_, _) =>
        {
            ActiveFocusedInputId = id;
            ActiveFocusedCaretIndex = tb.CaretIndex;
            _onFocusChanged(id, tb.CaretIndex);
        };
        tb.SelectionChanged += (_, _) =>
        {
            if (tb.IsKeyboardFocused)
            {
                ActiveFocusedCaretIndex = tb.CaretIndex;
                _onFocusChanged(id, tb.CaretIndex);
            }
        };
        tb.LostKeyboardFocus += (_, _) =>
        {
            if (string.Equals(ActiveFocusedInputId, id, StringComparison.Ordinal))
            {
                ActiveFocusedInputId = null;
                _onFocusChanged(null, 0);
            }
        };

        if (string.Equals(ActiveFocusedInputId, id, StringComparison.Ordinal))
        {
            RestoredFocusTextBox = tb;
        }

        inputHost.Children.Add(tb);
        inputHost.Children.Add(placeholder);
        Grid.SetColumn(inputHost, 0);
        grid.Children.Add(inputHost);

        var submitBtn = new Button
        {
            Style = TryFindStyle("TaoGlassButtonStyle"),
            Width = 28,
            Height = 28,
            Padding = new Thickness(0),
            Margin = new Thickness(6, 0, 0, 0),
            ToolTip = "添加",
            IsEnabled = node.CanSubmit,
            Content = new MorphIcon { IconName = "Plus", IconSize = 13, Foreground = PrimaryBrush }
        };
        submitBtn.Click += (_, e) =>
        {
            e.Handled = true;
            Submit();
        };
        Grid.SetColumn(submitBtn, 1);
        grid.Children.Add(submitBtn);

        return grid;
    }

    private UIElement RenderChecklist(MagicViewNode node, Color accent) => RenderPagedRows(node, isChecklist: true, accent);
    private UIElement RenderList(MagicViewNode node, Color accent) => RenderPagedRows(node, isChecklist: false, accent);

    private UIElement RenderFeed(MagicViewNode node, Color accent)
    {
        string nodeId = node.Id;
        int savedPage = _listPages.TryGetValue(nodeId, out var p) ? p : 0;
        var feed = new MagicFeedControl(
            nodeId: nodeId,
            items: node.FeedItems,
            rotateSeconds: node.RotateSeconds,
            cardSize: _cardSize,
            emptyLabel: node.Placeholder ?? "暂无资讯",
            isLoading: _isSourceLoading,
            accentColor: ResolveToneColor(node.Tone == MagicTone.Primary ? MagicTone.Accent : node.Tone, accent),
            initialPage: savedPage,
            onPageChanged: nextPage => _listPages[nodeId] = nextPage,
            onOpenItem: _onOpenFeedItem,
            pinnable: node.FeedPinnable,
            itemsPerPageOverride: node.FeedItemsPerPage,
            onTogglePin: _onToggleFeedPin);
        RenderedFeeds.Add(feed);
        return feed;
    }

    private UIElement RenderPagedRows(MagicViewNode node, bool isChecklist, Color accent)
    {
        var rows = node.Rows.IsDefault ? ImmutableArray<MagicRowView>.Empty : node.Rows;
        var root = new StackPanel();

        if (rows.Length == 0)
        {
            root.Children.Add(new TextBlock
            {
                Text = string.IsNullOrWhiteSpace(node.Placeholder) ? (isChecklist ? "暂无事项" : "暂无记录") : node.Placeholder,
                FontSize = TaoTokens.TypeCaption,
                Foreground = MutedBrush,
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 10, 0, 10)
            });
            return root;
        }

        const int pageSize = 8;
        int totalPages = (rows.Length + pageSize - 1) / pageSize;
        int currentPage = _listPages.TryGetValue(node.Id, out var savedPage)
            ? Math.Clamp(savedPage, 0, totalPages - 1)
            : 0;
        _listPages[node.Id] = currentPage;

        int start = currentPage * pageSize;
        int end = Math.Min(rows.Length, start + pageSize);
        string nodeId = node.Id;

        for (int i = start; i < end; i++)
        {
            var r = rows[i];
            var rowBorder = new Border
            {
                CornerRadius = new CornerRadius(TaoTokens.RadiusMd),
                Padding = new Thickness(6, 4, 4, 4),
                Margin = new Thickness(0, 0, 0, 2),
                Background = Brushes.Transparent
            };

            var dp = new DockPanel { VerticalAlignment = VerticalAlignment.Center };

            Button? removeBtn = null;
            if (node.CanRemoveRow && r.RowId.HasValue)
            {
                Guid rid = r.RowId.Value;
                removeBtn = new Button
                {
                    Style = TryFindStyle("TaoTopBarButtonStyle"),
                    Width = 20,
                    Height = 20,
                    Padding = new Thickness(0),
                    Margin = new Thickness(4, 0, 0, 0),
                    Opacity = 0.0,
                    ToolTip = "移除",
                    Content = new MorphIcon { IconName = "X", IconSize = 10.5, Foreground = MutedBrush }
                };
                removeBtn.Click += (_, e) =>
                {
                    e.Handled = true;
                    _onAction(nodeId, MagicTrigger.RemoveRow, null, null, rid);
                };
                DockPanel.SetDock(removeBtn, Dock.Right);
                dp.Children.Add(removeBtn);
            }

            if (!string.IsNullOrWhiteSpace(r.RightText))
            {
                var rt = new TextBlock
                {
                    Text = r.RightText,
                    FontSize = TaoTokens.TypeCaption,
                    Foreground = MutedBrush,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(6, 0, 2, 0)
                };
                Typography.SetNumeralAlignment(rt, FontNumeralAlignment.Tabular);
                DockPanel.SetDock(rt, Dock.Right);
                dp.Children.Add(rt);
            }

            if (isChecklist)
            {
                var chk = new CheckBox
                {
                    Style = TryFindStyle("MagicChecklistCheckBoxStyle"),
                    IsChecked = r.Checked,
                    IsEnabled = node.CanToggleRow && r.RowId.HasValue,
                    Margin = new Thickness(0, 0, 7, 0)
                };
                if (r.RowId.HasValue)
                {
                    Guid rid = r.RowId.Value;
                    chk.Click += (_, e) =>
                    {
                        e.Handled = true;
                        _onAction(nodeId, MagicTrigger.ToggleRow, null, chk.IsChecked == true, rid);
                    };
                }
                DockPanel.SetDock(chk, Dock.Left);
                dp.Children.Add(chk);
            }

            var textBlock = new TextBlock
            {
                Text = r.Text ?? string.Empty,
                FontSize = TaoTokens.TypeBody,
                Foreground = isChecklist && r.Checked ? MutedBrush : PrimaryBrush,
                TextDecorations = isChecklist && r.Checked ? TextDecorations.Strikethrough : null,
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center
            };
            dp.Children.Add(textBlock);

            rowBorder.Child = dp;
            rowBorder.MouseEnter += (_, _) =>
            {
                rowBorder.Background = HoverFill;
                if (removeBtn != null)
                    TaoMotion.FadeTo(removeBtn, 1.0, TaoDuration.Micro);
            };
            rowBorder.MouseLeave += (_, _) =>
            {
                rowBorder.Background = Brushes.Transparent;
                if (removeBtn != null)
                    TaoMotion.FadeTo(removeBtn, 0.0, TaoDuration.Micro);
            };

            root.Children.Add(rowBorder);
        }

        if (totalPages > 1)
        {
            var pager = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 4, 0, 0)
            };

            var prevBtn = new Button
            {
                Style = TryFindStyle("TaoTopBarButtonStyle"),
                Width = 22,
                Height = 20,
                Padding = new Thickness(0),
                IsEnabled = currentPage > 0,
                Content = new MorphIcon { IconName = "ChevronLeft", IconSize = 11, Foreground = MutedBrush }
            };
            prevBtn.Click += (_, e) =>
            {
                e.Handled = true;
                _listPages[nodeId] = Math.Max(0, currentPage - 1);
                _requestRerender();
            };

            var nextBtn = new Button
            {
                Style = TryFindStyle("TaoTopBarButtonStyle"),
                Width = 22,
                Height = 20,
                Padding = new Thickness(0),
                IsEnabled = currentPage < totalPages - 1,
                Content = new MorphIcon { IconName = "ChevronRight", IconSize = 11, Foreground = MutedBrush }
            };
            nextBtn.Click += (_, e) =>
            {
                e.Handled = true;
                _listPages[nodeId] = Math.Min(totalPages - 1, currentPage + 1);
                _requestRerender();
            };

            var pageLabel = new TextBlock
            {
                Text = $"{currentPage + 1}/{totalPages}",
                FontSize = TaoTokens.TypeMicro,
                Foreground = MutedBrush,
                Margin = new Thickness(6, 0, 6, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
            Typography.SetNumeralAlignment(pageLabel, FontNumeralAlignment.Tabular);

            pager.Children.Add(prevBtn);
            pager.Children.Add(pageLabel);
            pager.Children.Add(nextBtn);
            root.Children.Add(pager);
        }

        return root;
    }

    private UIElement RenderSparkline(MagicViewNode node, Color accent)
    {
        return new MagicSparkline
        {
            Height = node.Size > 0 ? Math.Clamp(node.Size, 24, 80) : 40,
            Values = node.Series,
            StrokeColor = ResolveToneColor(node.Tone, accent)
        };
    }

    private static UIElement RenderSpacer(MagicViewNode node)
    {
        double sz = node.Size > 0 ? Math.Clamp(node.Size, 2, 24) : 6;
        return new Border { Width = sz, Height = sz, Background = Brushes.Transparent, IsHitTestVisible = false };
    }

    private static UIElement RenderDivider()
    {
        return new Border { Height = 1, Background = DividerBrush, Margin = new Thickness(0, 2, 0, 2), IsHitTestVisible = false };
    }

    private static void ApplyCrossAxisAlignment(UIElement el, MagicAlign align, bool isHorizontal)
    {
        if (el is not FrameworkElement fe) return;
        if (isHorizontal)
        {
            fe.VerticalAlignment = align switch
            {
                MagicAlign.Start => VerticalAlignment.Top,
                MagicAlign.End => VerticalAlignment.Bottom,
                MagicAlign.Stretch => VerticalAlignment.Stretch,
                _ => VerticalAlignment.Center
            };
        }
        else
        {
            fe.HorizontalAlignment = align switch
            {
                MagicAlign.Start => HorizontalAlignment.Left,
                MagicAlign.Center => HorizontalAlignment.Center,
                MagicAlign.End => HorizontalAlignment.Right,
                _ => HorizontalAlignment.Stretch
            };
        }
    }

    private static Thickness AddMargin(Thickness existing, double l, double t, double r, double b)
        => new(existing.Left + l, existing.Top + t, existing.Right + r, existing.Bottom + b);

    private Style? TryFindStyle(string key) => _resourceHost.TryFindResource(key) as Style;

    private static Color ResolveToneColor(MagicTone tone, Color accent) => tone switch
    {
        MagicTone.Muted => MutedColor,
        MagicTone.Accent => accent,
        MagicTone.Success => SuccessColor,
        MagicTone.Warning => WarningColor,
        MagicTone.Danger => DangerColor,
        _ => PrimaryColor
    };

    private static Brush ResolveToneBrush(MagicTone tone, Color accent) => tone switch
    {
        MagicTone.Muted => MutedBrush,
        MagicTone.Accent => Freeze(accent),
        MagicTone.Success => SuccessBrush,
        MagicTone.Warning => WarningBrush,
        MagicTone.Danger => DangerBrush,
        _ => PrimaryBrush
    };

    public static Color ParseHexColor(string? hex, Color fallback)
    {
        if (string.IsNullOrWhiteSpace(hex)) return fallback;
        try
        {
            if (ColorConverter.ConvertFromString(hex.Trim()) is Color c) return c;
        }
        catch { }
        return fallback;
    }

    private static SolidColorBrush Freeze(Color c) => BrushCache.GetOrAdd(c, static col =>
    {
        var b = new SolidColorBrush(col);
        b.Freeze();
        return b;
    });
}

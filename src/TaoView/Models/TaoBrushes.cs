namespace TaoView.Models;

/// <summary>
/// Frozen C# mirror of the Themes/Tokens.xaml white text hierarchy and hairline divider,
/// for UI that is built in code-behind instead of XAML.
/// </summary>
public static class TaoBrushes
{
    public static readonly System.Windows.Media.SolidColorBrush TextPrimary = White(0xFF);
    public static readonly System.Windows.Media.SolidColorBrush TextStrong = White(0xE6);
    public static readonly System.Windows.Media.SolidColorBrush TextSecondary = White(0xB3);
    public static readonly System.Windows.Media.SolidColorBrush TextMuted = White(0x99);
    public static readonly System.Windows.Media.SolidColorBrush TextFaint = White(0x66);
    public static readonly System.Windows.Media.SolidColorBrush StrokeDivider = White(0x14);

    private static System.Windows.Media.SolidColorBrush White(byte alpha)
    {
        var brush = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromArgb(alpha, 0xFF, 0xFF, 0xFF));
        brush.Freeze();
        return brush;
    }
}

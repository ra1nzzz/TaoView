namespace TaoView.Models;

/// <summary>
/// C# mirror of Themes/Tokens.xaml Design System 2.0 constants (4pt grid, 16u micro-grid, concentric radii).
/// </summary>
public static class TaoTokens
{
    public const double MicroGridUnitDip = 16.0;
    public const double CardGapDip = 16.0;

    public const int CardSmallCols = 9;    // 9 * 16 = 144 DIP
    public const int CardSmallRows = 9;    // 9 * 16 = 144 DIP
    public const int CardMediumCols = 19;  // 19 * 16 = 304 DIP (9 + 1 + 9)
    public const int CardMediumRows = 9;   // 9 * 16 = 144 DIP
    public const int CardLargeCols = 19;   // 19 * 16 = 304 DIP
    public const int CardLargeRows = 19;   // 19 * 16 = 304 DIP

    public const double RadiusXs = 2.0;
    public const double RadiusSm = 4.0;
    public const double RadiusChip = 6.0;
    public const double RadiusMd = 8.0;
    public const double RadiusLg = 12.0;
    public const double RadiusFloat = 16.0; // L3 Popovers / ContextMenu / Flyouts (16 - 8 = 8 concentric)
    public const double RadiusCard = 24.0;  // L1 Cards (24 - 16 = 8) & L2 Dock (24 - 12 = 12)

    public const double TypeNano = 9.5;
    public const double TypeMicro = 10.5;
    public const double TypeCaption = 11.5;
    public const double TypeBody = 12.5;
    public const double TypeBodyL = 13.5;
    public const double TypeTitle = 15.0;
    public const double TypeTitleL = 17.0;
    public const double TypeHeadline = 22.0;
    public const double TypeDisplay = 34.0;

    public const double FloatPadding = 8.0;
    public const double CardPadding = 16.0;
    public const double DockPadding = 12.0;
}

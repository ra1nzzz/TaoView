using System.Globalization;
using System.Windows;
using System.Windows.Media;
using Brushes = System.Windows.Media.Brushes;

namespace TaoView.Services;

public readonly record struct SingleLineLabelResult(string DisplayText, bool IsTruncated);

/// <summary>
/// Formats desktop icon labels onto a single display line, dropping extra lines or
/// width-overflowing characters and appending a trailing '+' indicator when truncated.
/// </summary>
public static class IconLabelFormatter
{
    public static SingleLineLabelResult FormatSingleLine(
        string? text,
        double maxWidthDip,
        Func<string, double> measureWidth)
    {
        ArgumentNullException.ThrowIfNull(measureWidth);

        if (string.IsNullOrEmpty(text))
        {
            return new SingleLineLabelResult(string.Empty, false);
        }

        int nlIdx = text.IndexOfAny(new[] { '\r', '\n' });
        bool hasLineBreak = nlIdx >= 0;
        string firstLine = hasLineBreak ? text[..nlIdx] : text;

        if (maxWidthDip <= 0)
        {
            return new SingleLineLabelResult("+", true);
        }

        if (!hasLineBreak && measureWidth(firstLine) <= maxWidthDip)
        {
            return new SingleLineLabelResult(firstLine, false);
        }

        if (firstLine.Length == 0)
        {
            return new SingleLineLabelResult("+", true);
        }

        string trimmedFirst = firstLine.TrimEnd();
        if (measureWidth(trimmedFirst + "+") <= maxWidthDip)
        {
            return new SingleLineLabelResult(trimmedFirst + "+", true);
        }

        // Build grapheme-cluster end offsets so we never split surrogate pairs or combining marks.
        int[] starts = StringInfo.ParseCombiningCharacters(firstLine);
        int[] ends = new int[starts.Length + 1];
        ends[0] = 0;
        for (int i = 1; i < starts.Length; i++)
        {
            ends[i] = starts[i];
        }
        ends[^1] = firstLine.Length;

        int lo = 0;
        int hi = ends.Length - 1;
        while (lo < hi)
        {
            int mid = lo + (hi - lo + 1) / 2;
            string candidate = firstLine[..ends[mid]].TrimEnd() + "+";
            if (measureWidth(candidate) <= maxWidthDip)
            {
                lo = mid;
            }
            else
            {
                hi = mid - 1;
            }
        }

        string prefix = firstLine[..ends[lo]].TrimEnd();
        return new SingleLineLabelResult(prefix + "+", true);
    }

    public static SingleLineLabelResult FormatForTextBlock(
        string? text,
        double maxWidthDip,
        Typeface typeface,
        double fontSize,
        double pixelsPerDip)
    {
        double dpi = pixelsPerDip > 0 && !double.IsNaN(pixelsPerDip) ? pixelsPerDip : 1.0;

        double Measure(string s)
        {
            if (string.IsNullOrEmpty(s))
            {
                return 0.0;
            }

            var ft = new FormattedText(
                s,
                CultureInfo.CurrentUICulture,
                FlowDirection.LeftToRight,
                typeface,
                fontSize,
                Brushes.White,
                null,
                TextFormattingMode.Ideal,
                dpi);
            return ft.WidthIncludingTrailingWhitespace;
        }

        return FormatSingleLine(text, maxWidthDip, Measure);
    }
}

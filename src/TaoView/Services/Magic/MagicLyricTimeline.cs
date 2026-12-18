using System.Globalization;

namespace TaoView.Services.Magic;

/// <summary>
/// Pre-parsed, immutable LRC lyric timeline with O(log T) binary search and bounded reference/content caching.
/// Preserves multi-timestamp lines, metadata tag skipping, 128-char truncation, 50 ms tolerance,
/// and first-line fallback before the earliest timestamp.
/// </summary>
internal sealed class MagicLyricTimeline
{
    private const int CacheCapacity = 8;
    private const int MaxCachedCharsTotal = 1_500_000;
    private const double SelectionToleranceSec = 0.05;

    private sealed class CacheEntry
    {
        public required string Source { get; init; }
        public required int ContentHash { get; init; }
        public required MagicLyricTimeline Timeline { get; init; }
    }

    private static readonly object CacheLock = new();
    private static readonly CacheEntry?[] HotSlots = new CacheEntry?[CacheCapacity];
    private static int _nextEvictSlot;

    private readonly double[] _timestamps;
    private readonly string[] _lines;

    public static readonly MagicLyricTimeline Empty = new(Array.Empty<double>(), Array.Empty<string>());

    private MagicLyricTimeline(double[] timestamps, string[] lines)
    {
        _timestamps = timestamps;
        _lines = lines;
    }

    public int Count => _timestamps.Length;

    public static string Evaluate(string? lrcText, double positionSec)
    {
        if (string.IsNullOrWhiteSpace(lrcText))
            return string.Empty;

        var timeline = GetOrParse(lrcText);
        return timeline.Lookup(positionSec);
    }

    public static MagicLyricTimeline GetOrParse(string lrcText)
    {
        // Fast lock-free reference scan (0 B/op on repeated lookup of the same lyric string)
        var slots = HotSlots;
        for (int i = 0; i < slots.Length; i++)
        {
            var entry = Volatile.Read(ref slots[i]);
            if (entry is not null && ReferenceEquals(entry.Source, lrcText))
                return entry.Timeline;
        }

        int hash = ComputeFastSampleHash(lrcText);
        for (int i = 0; i < slots.Length; i++)
        {
            var entry = Volatile.Read(ref slots[i]);
            if (entry is not null &&
                entry.ContentHash == hash &&
                entry.Source.Length == lrcText.Length &&
                string.Equals(entry.Source, lrcText, StringComparison.Ordinal))
            {
                return entry.Timeline;
            }
        }

        var parsed = Parse(lrcText);

        // Cache only bounded-size LRC inputs to keep working set predictable
        if (lrcText.Length <= MaxCachedCharsTotal / 2)
        {
            lock (CacheLock)
            {
                // Double-check under lock
                for (int i = 0; i < slots.Length; i++)
                {
                    var existing = slots[i];
                    if (existing is not null &&
                        (ReferenceEquals(existing.Source, lrcText) ||
                         (existing.ContentHash == hash &&
                          existing.Source.Length == lrcText.Length &&
                          string.Equals(existing.Source, lrcText, StringComparison.Ordinal))))
                    {
                        return existing.Timeline;
                    }
                }

                int totalChars = lrcText.Length;
                for (int i = 0; i < slots.Length; i++)
                {
                    var e = slots[i];
                    if (e is not null) totalChars += e.Source.Length;
                }

                if (totalChars > MaxCachedCharsTotal)
                {
                    for (int i = 0; i < slots.Length; i++)
                        Volatile.Write(ref slots[i], null);
                    _nextEvictSlot = 0;
                }

                int idx = _nextEvictSlot;
                _nextEvictSlot = (idx + 1) % CacheCapacity;
                Volatile.Write(ref slots[idx], new CacheEntry
                {
                    Source = lrcText,
                    ContentHash = hash,
                    Timeline = parsed
                });
            }
        }

        return parsed;
    }

    public string Lookup(double positionSec)
    {
        double[] times = _timestamps;
        int count = times.Length;
        if (count == 0) return string.Empty;

        double target = positionSec + SelectionToleranceSec;
        int lo = 0;
        int hi = count - 1;
        int ans = -1;

        while (lo <= hi)
        {
            int mid = lo + ((hi - lo) >> 1);
            if (times[mid] <= target)
            {
                ans = mid;
                lo = mid + 1;
            }
            else
            {
                hi = mid - 1;
            }
        }

        return ans >= 0 ? _lines[ans] : _lines[0];
    }

    public static MagicLyricTimeline Parse(string lrcText)
    {
        if (string.IsNullOrWhiteSpace(lrcText))
            return Empty;

        int estimatedLines = Math.Clamp(lrcText.Length / 28, 16, 4096);
        var entries = new List<(double TimeSec, string Text)>(estimatedLines);
        Span<double> lineTimes = stackalloc double[16];
        List<double>? overflowTimes = null;

        ReadOnlySpan<char> fullSpan = lrcText.AsSpan();
        int i = 0;
        int len = fullSpan.Length;

        while (i < len)
        {
            int relEnd = fullSpan[i..].IndexOf('\n');
            int lineEnd = relEnd >= 0 ? i + relEnd : len;
            ReadOnlySpan<char> line = fullSpan.Slice(i, lineEnd - i).Trim();
            i = lineEnd + 1;

            if (line.Length < 4 || line[0] != '[') continue;

            int timeCount = 0;
            overflowTimes?.Clear();
            int pos = 0;

            while (pos < line.Length && line[pos] == '[')
            {
                int close = line[pos..].IndexOf(']');
                if (close <= 1) break;
                ReadOnlySpan<char> tag = line.Slice(pos + 1, close - 1);
                if (TryParseLrcTimestamp(tag, out double sec))
                {
                    if (timeCount < lineTimes.Length)
                    {
                        lineTimes[timeCount++] = sec;
                    }
                    else
                    {
                        overflowTimes ??= new List<double>(8);
                        overflowTimes.Add(sec);
                    }
                    pos += close + 1;
                }
                else
                {
                    // Metadata tag like [ti:...], [ar:...], [offset:...]
                    timeCount = 0;
                    overflowTimes?.Clear();
                    break;
                }
            }

            if (timeCount == 0) continue;

            ReadOnlySpan<char> textSpan = line[pos..].Trim();
            if (textSpan.IsEmpty) continue;
            if (textSpan.Length > 128) textSpan = textSpan[..128];
            string lyricLine = textSpan.ToString();

            for (int t = 0; t < timeCount; t++)
                entries.Add((lineTimes[t], lyricLine));

            if (overflowTimes is not null && overflowTimes.Count > 0)
            {
                for (int t = 0; t < overflowTimes.Count; t++)
                    entries.Add((overflowTimes[t], lyricLine));
            }
        }

        if (entries.Count == 0)
            return Empty;

        entries.Sort(static (a, b) => a.TimeSec.CompareTo(b.TimeSec));

        double[] timestamps = new double[entries.Count];
        string[] lines = new string[entries.Count];
        for (int idx = 0; idx < entries.Count; idx++)
        {
            timestamps[idx] = entries[idx].TimeSec;
            lines[idx] = entries[idx].Text;
        }

        return new MagicLyricTimeline(timestamps, lines);
    }

    private static bool TryParseLrcTimestamp(ReadOnlySpan<char> tag, out double seconds)
    {
        seconds = 0;
        int colon = tag.IndexOf(':');
        if (colon <= 0 || colon >= tag.Length - 1) return false;

        if (!int.TryParse(tag[..colon], NumberStyles.None, CultureInfo.InvariantCulture, out int mins) || mins < 0 || mins > 999)
            return false;

        ReadOnlySpan<char> secPart = tag[(colon + 1)..];
        int dot = secPart.IndexOf('.');
        if (dot < 0)
        {
            if (!int.TryParse(secPart, NumberStyles.None, CultureInfo.InvariantCulture, out int secs) || secs < 0 || secs >= 60)
                return false;
            seconds = mins * 60.0 + secs;
            return true;
        }

        if (!int.TryParse(secPart[..dot], NumberStyles.None, CultureInfo.InvariantCulture, out int wholeSec) || wholeSec < 0 || wholeSec >= 60)
            return false;

        ReadOnlySpan<char> fracSpan = secPart[(dot + 1)..];
        if (fracSpan.Length == 0 || fracSpan.Length > 4) return false;
        if (!int.TryParse(fracSpan, NumberStyles.None, CultureInfo.InvariantCulture, out int fracVal))
            return false;

        double divisor = fracSpan.Length switch
        {
            1 => 10.0,
            2 => 100.0,
            3 => 1000.0,
            _ => 10000.0
        };
        seconds = mins * 60.0 + wholeSec + (fracVal / divisor);
        return true;
    }

    private static int ComputeFastSampleHash(string s)
    {
        int len = s.Length;
        int h = len;
        if (len > 0)
        {
            h = (h * 397) ^ s[0];
            h = (h * 397) ^ s[len >> 1];
            h = (h * 397) ^ s[len - 1];
            int step = Math.Max(1, len >> 4);
            for (int i = 0; i < len; i += step)
                h = (h * 397) ^ s[i];
        }
        return h;
    }
}

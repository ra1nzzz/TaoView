using TaoView.Models;

namespace TaoView.Services;

/// <summary>
/// Immutable published snapshot of running windows with O(1) HWND lookup,
/// O(1) PID grouping, allocation-free structural equality checks, and
/// steady-state zero-allocation fingerprint reuse.
/// </summary>
internal sealed class WindowSnapshotIndex
{
    private readonly struct FingerprintStamp
    {
        public readonly nint Hwnd;
        public readonly int ProcessId;
        public readonly byte Flags;
        public readonly string ProcessName;
        public readonly string ExecutablePath;
        public readonly string? PinnedId;
        public readonly string? AppUserModelId;
        public readonly string? AppDisplayName;
        public readonly string Title;

        public FingerprintStamp(WindowItem w)
        {
            Hwnd = w.Hwnd;
            ProcessId = w.ProcessId;
            Flags = PackFlags(w);
            ProcessName = w.ProcessName ?? string.Empty;
            ExecutablePath = w.ExecutablePath ?? string.Empty;
            PinnedId = w.PinnedId;
            AppUserModelId = w.AppUserModelId;
            AppDisplayName = w.AppDisplayName;
            Title = w.Title ?? string.Empty;
        }

        public bool Matches(WindowItem w) =>
            Hwnd == w.Hwnd &&
            ProcessId == w.ProcessId &&
            Flags == PackFlags(w) &&
            (ReferenceEquals(ProcessName, w.ProcessName) || string.Equals(ProcessName, w.ProcessName ?? string.Empty, StringComparison.Ordinal)) &&
            (ReferenceEquals(ExecutablePath, w.ExecutablePath) || string.Equals(ExecutablePath, w.ExecutablePath ?? string.Empty, StringComparison.Ordinal)) &&
            (ReferenceEquals(PinnedId, w.PinnedId) || string.Equals(PinnedId, w.PinnedId, StringComparison.Ordinal)) &&
            (ReferenceEquals(AppUserModelId, w.AppUserModelId) || string.Equals(AppUserModelId, w.AppUserModelId, StringComparison.Ordinal)) &&
            (ReferenceEquals(AppDisplayName, w.AppDisplayName) || string.Equals(AppDisplayName, w.AppDisplayName, StringComparison.Ordinal)) &&
            (ReferenceEquals(Title, w.Title) || string.Equals(Title, w.Title ?? string.Empty, StringComparison.Ordinal));

        private static byte PackFlags(WindowItem w)
        {
            int f = 0;
            if (w.IsActive) f |= 1;
            if (w.IsMinimized) f |= 2;
            if (w.IsMaximized) f |= 4;
            if (w.IsStandaloneApp) f |= 8;
            return (byte)f;
        }
    }

    private sealed class CachedFingerprintEntry
    {
        public readonly FingerprintStamp[] Stamps;
        public readonly string Fingerprint;

        public CachedFingerprintEntry(FingerprintStamp[] stamps, string fingerprint)
        {
            Stamps = stamps;
            Fingerprint = fingerprint;
        }

        public bool Matches(IReadOnlyList<WindowItem> list)
        {
            var stamps = Stamps;
            if (list.Count != stamps.Length) return false;
            for (int i = 0; i < stamps.Length; i++)
            {
                if (!stamps[i].Matches(list[i]))
                    return false;
            }
            return true;
        }
    }

    private static volatile CachedFingerprintEntry? _lastFingerprintCache;

    public static WindowSnapshotIndex Empty { get; } = new(
        Array.Empty<WindowItem>(),
        new Dictionary<nint, WindowItem>(),
        new Dictionary<int, List<WindowItem>>(),
        0,
        0,
        0,
        Array.Empty<FingerprintStamp>());

    public IReadOnlyList<WindowItem> Windows { get; }
    public IReadOnlyDictionary<nint, WindowItem> ByHwnd { get; }
    public IReadOnlyDictionary<int, List<WindowItem>> ByPid { get; }
    public nint ForegroundHwnd { get; }
    public long Generation { get; }
    public ulong StructuralHash { get; }

    private readonly FingerprintStamp[] _stamps;

    private WindowSnapshotIndex(
        IReadOnlyList<WindowItem> windows,
        Dictionary<nint, WindowItem> byHwnd,
        Dictionary<int, List<WindowItem>> byPid,
        nint foregroundHwnd,
        long generation,
        ulong structuralHash,
        FingerprintStamp[] stamps)
    {
        Windows = windows;
        ByHwnd = byHwnd;
        ByPid = byPid;
        ForegroundHwnd = foregroundHwnd;
        Generation = generation;
        StructuralHash = structuralHash;
        _stamps = stamps;
    }

    public static WindowSnapshotIndex Build(IReadOnlyList<WindowItem> windows, long generation)
    {
        if (windows is null || windows.Count == 0)
            return Empty;

        int count = windows.Count;
        var byHwnd = new Dictionary<nint, WindowItem>(count);
        var byPid = new Dictionary<int, List<WindowItem>>(Math.Min(count, 32));
        var stamps = new FingerprintStamp[count];
        nint fg = 0;

        for (int i = 0; i < count; i++)
        {
            var w = windows[i];
            stamps[i] = new FingerprintStamp(w);
            byHwnd[w.Hwnd] = w;
            if (w.IsActive && fg == 0) fg = w.Hwnd;

            if (w.ProcessId > 0)
            {
                if (!byPid.TryGetValue(w.ProcessId, out var pidList))
                {
                    pidList = new List<WindowItem>(2);
                    byPid[w.ProcessId] = pidList;
                }
                pidList.Add(w);
            }
        }

        ulong hash = ComputeStructuralHash(windows);
        return new WindowSnapshotIndex(windows, byHwnd, byPid, fg, generation, hash, stamps);
    }

    public bool TryGetByHwnd(nint hwnd, out WindowItem? item) => ByHwnd.TryGetValue(hwnd, out item);

    public bool HasSameFingerprint(IReadOnlyList<WindowItem> candidate)
    {
        if (candidate is null) return _stamps.Length == 0;
        if (candidate.Count != _stamps.Length) return false;
        if (_stamps.Length == 0) return true;

        ulong candidateHash = ComputeStructuralHash(candidate);
        if (candidateHash != StructuralHash) return false;

        for (int i = 0; i < _stamps.Length; i++)
        {
            if (!_stamps[i].Matches(candidate[i]))
                return false;
        }
        return true;
    }

    public static ulong ComputeStructuralHash(IReadOnlyList<WindowItem> list)
    {
        const ulong fnvOffset = 14695981039346656037UL;
        const ulong fnvPrime = 1099511628211UL;

        ulong h = fnvOffset ^ (ulong)list.Count;
        for (int i = 0; i < list.Count; i++)
        {
            var w = list[i];
            h = (h ^ unchecked((ulong)w.Hwnd.ToInt64())) * fnvPrime;
            h = (h ^ unchecked((ulong)(uint)w.ProcessId)) * fnvPrime;
            ulong flags = (w.IsActive ? 1UL : 0UL)
                | (w.IsMinimized ? 2UL : 0UL)
                | (w.IsMaximized ? 4UL : 0UL)
                | (w.IsStandaloneApp ? 8UL : 0UL);
            h = (h ^ flags) * fnvPrime;
            h = MixString(h, w.ProcessName);
            h = MixString(h, w.ExecutablePath);
            h = MixString(h, w.PinnedId);
            h = MixString(h, w.AppUserModelId);
            h = MixString(h, w.AppDisplayName);
            h = MixString(h, w.Title);
        }
        return h;
    }

    private static ulong MixString(ulong h, string? s)
    {
        const ulong fnvPrime = 1099511628211UL;
        if (string.IsNullOrEmpty(s))
            return (h ^ 0xFFUL) * fnvPrime;

        h = (h ^ (ulong)s.Length) * fnvPrime;
        for (int i = 0; i < s.Length; i++)
        {
            h = (h ^ s[i]) * fnvPrime;
        }
        return h;
    }

    public static string BuildFingerprintCached(IReadOnlyList<WindowItem> list)
    {
        if (list is null || list.Count == 0)
            return string.Empty;

        var cached = _lastFingerprintCache;
        if (cached is not null && cached.Matches(list))
        {
            return cached.Fingerprint;
        }

        int totalLen = 0;
        var stamps = new FingerprintStamp[list.Count];
        for (int i = 0; i < list.Count; i++)
        {
            var w = list[i];
            stamps[i] = new FingerprintStamp(w);
            totalLen += CountInt64Digits(w.Hwnd.ToInt64())
                + 1 + CountInt64Digits(w.ProcessId)
                + 1 + 4 + 1 + (w.ProcessName?.Length ?? 0)
                + 1 + (w.ExecutablePath?.Length ?? 0)
                + 1 + (w.PinnedId?.Length ?? 0)
                + 1 + (w.AppUserModelId?.Length ?? 0)
                + 1 + (w.AppDisplayName?.Length ?? 0)
                + 1 + (w.Title?.Length ?? 0)
                + 1;
        }

        string fp = string.Create(totalLen, list, static (span, items) =>
        {
            int pos = 0;
            for (int i = 0; i < items.Count; i++)
            {
                var w = items[i];
                w.Hwnd.ToInt64().TryFormat(span[pos..], out int written);
                pos += written;
                span[pos++] = '|';
                w.ProcessId.TryFormat(span[pos..], out written);
                pos += written;
                span[pos++] = '|';
                span[pos++] = w.IsActive ? '1' : '0';
                span[pos++] = w.IsMinimized ? '1' : '0';
                span[pos++] = w.IsMaximized ? '1' : '0';
                span[pos++] = w.IsStandaloneApp ? '1' : '0';
                span[pos++] = '|';
                CopyOptional(span, ref pos, w.ProcessName);
                span[pos++] = '|';
                CopyOptional(span, ref pos, w.ExecutablePath);
                span[pos++] = '|';
                CopyOptional(span, ref pos, w.PinnedId);
                span[pos++] = '|';
                CopyOptional(span, ref pos, w.AppUserModelId);
                span[pos++] = '|';
                CopyOptional(span, ref pos, w.AppDisplayName);
                span[pos++] = '|';
                CopyOptional(span, ref pos, w.Title);
                span[pos++] = '\n';
            }
        });

        _lastFingerprintCache = new CachedFingerprintEntry(stamps, fp);
        return fp;
    }

    private static void CopyOptional(Span<char> dst, ref int pos, string? src)
    {
        if (string.IsNullOrEmpty(src)) return;
        src.AsSpan().CopyTo(dst[pos..]);
        pos += src.Length;
    }

    private static int CountInt64Digits(long value)
    {
        if (value == 0) return 1;
        int digits = 0;
        ulong v;
        if (value < 0)
        {
            digits = 1;
            v = unchecked((ulong)(-value));
        }
        else
        {
            v = (ulong)value;
        }
        while (v > 0)
        {
            v /= 10;
            digits++;
        }
        return digits;
    }
}

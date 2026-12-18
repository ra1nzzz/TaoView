using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace TaoView.Native;

internal enum RenderedIconKind : byte
{
    File = 0,
    Aumid = 1,
    Resource = 2,
    LiveHIcon = 3,
    ShellKind = 4,
    WindowsSettings = 5,
    WindowPack = 6
}

internal readonly record struct RenderedIconKey(
    RenderedIconKind Kind,
    string SourceIdentity,
    long SourceRevision,
    int PixelSize,
    int PackRevision,
    int StyleRevision,
    bool IsDock);

internal sealed class RenderedIconKeyComparer : IEqualityComparer<RenderedIconKey>
{
    public static readonly RenderedIconKeyComparer Instance = new();

    public bool Equals(RenderedIconKey x, RenderedIconKey y) =>
        x.Kind == y.Kind &&
        x.SourceRevision == y.SourceRevision &&
        x.PixelSize == y.PixelSize &&
        x.PackRevision == y.PackRevision &&
        x.StyleRevision == y.StyleRevision &&
        x.IsDock == y.IsDock &&
        string.Equals(x.SourceIdentity, y.SourceIdentity, StringComparison.OrdinalIgnoreCase);

    public int GetHashCode(RenderedIconKey obj)
    {
        var hc = new HashCode();
        hc.Add((byte)obj.Kind);
        hc.Add(obj.SourceIdentity, StringComparer.OrdinalIgnoreCase);
        hc.Add(obj.SourceRevision);
        hc.Add(obj.PixelSize);
        hc.Add(obj.PackRevision);
        hc.Add(obj.StyleRevision);
        hc.Add(obj.IsDock);
        return hc.ToHashCode();
    }
}

/// <summary>
/// Bounded LRU cache for frozen rendered <see cref="ImageSource"/> instances with
/// entry-count and estimated decoded-byte budgets plus single-flight deduplication
/// so concurrent identical misses trigger only one extraction/composition.
/// </summary>
internal sealed class RenderedIconCache
{
    private const int DefaultMaxEntries = 512;
    private const long DefaultMaxBytes = 48L * 1024 * 1024;

    private sealed class CacheEntry
    {
        public required RenderedIconKey Key { get; init; }
        public required ImageSource Image { get; init; }
        public required long EstimatedBytes { get; init; }
    }

    private sealed class FlightSlot
    {
        public readonly ManualResetEventSlim Completed = new(false);
        public ImageSource? Result;
        public int Waiters = 1;

        public void ReleaseRef()
        {
            if (Interlocked.Decrement(ref Waiters) == 0)
            {
                Completed.Dispose();
            }
        }
    }

    private readonly int _maxEntries;
    private readonly long _maxBytes;
    private readonly object _lock = new();
    private readonly Dictionary<RenderedIconKey, LinkedListNode<CacheEntry>> _map;
    private readonly LinkedList<CacheEntry> _lru = new();
    private readonly Dictionary<RenderedIconKey, FlightSlot> _inFlight;

    private long _currentBytes;
    private long _hits;
    private long _misses;
    private long _dedupedHits;

    public long Hits => Interlocked.Read(ref _hits);
    public long Misses => Interlocked.Read(ref _misses);
    public long DedupedHits => Interlocked.Read(ref _dedupedHits);
    public long CurrentBytes { get { lock (_lock) return _currentBytes; } }
    public int Count { get { lock (_lock) return _map.Count; } }

    public RenderedIconCache(int maxEntries = DefaultMaxEntries, long maxBytes = DefaultMaxBytes)
    {
        _maxEntries = Math.Max(16, maxEntries);
        _maxBytes = Math.Max(1024 * 1024, maxBytes);
        _map = new Dictionary<RenderedIconKey, LinkedListNode<CacheEntry>>(64, RenderedIconKeyComparer.Instance);
        _inFlight = new Dictionary<RenderedIconKey, FlightSlot>(16, RenderedIconKeyComparer.Instance);
    }

    public bool TryGet(in RenderedIconKey key, out ImageSource? image)
    {
        lock (_lock)
        {
            if (_map.TryGetValue(key, out var node))
            {
                if (!ReferenceEquals(_lru.First, node))
                {
                    _lru.Remove(node);
                    _lru.AddFirst(node);
                }
                Interlocked.Increment(ref _hits);
                image = node.Value.Image;
                return true;
            }
        }

        image = null;
        return false;
    }

    public ImageSource? GetOrAdd(in RenderedIconKey key, Func<ImageSource?> factory, bool cacheResult = true)
    {
        FlightSlot? slotToWait = null;
        FlightSlot? ownedSlot = null;

        lock (_lock)
        {
            if (_map.TryGetValue(key, out var existing))
            {
                if (!ReferenceEquals(_lru.First, existing))
                {
                    _lru.Remove(existing);
                    _lru.AddFirst(existing);
                }
                Interlocked.Increment(ref _hits);
                return existing.Value.Image;
            }

            if (_inFlight.TryGetValue(key, out var existingSlot))
            {
                Interlocked.Increment(ref existingSlot.Waiters);
                slotToWait = existingSlot;
            }
            else
            {
                ownedSlot = new FlightSlot();
                _inFlight[key] = ownedSlot;
                Interlocked.Increment(ref _misses);
            }
        }

        if (slotToWait is not null)
        {
            try
            {
                slotToWait.Completed.Wait();
                Interlocked.Increment(ref _dedupedHits);
                return slotToWait.Result;
            }
            finally
            {
                slotToWait.ReleaseRef();
            }
        }

        ImageSource? produced = null;
        try
        {
            produced = factory();
            if (produced is not null && cacheResult)
            {
                Put(in key, produced);
            }
            return produced;
        }
        finally
        {
            ownedSlot!.Result = produced;
            lock (_lock)
            {
                if (_inFlight.TryGetValue(key, out var cur) && ReferenceEquals(cur, ownedSlot))
                {
                    _inFlight.Remove(key);
                }
            }
            ownedSlot.Completed.Set();
            ownedSlot.ReleaseRef();
        }
    }

    public void Put(in RenderedIconKey key, ImageSource image)
    {
        if (image is null) return;
        long bytes = EstimateBytes(image);

        lock (_lock)
        {
            if (_map.TryGetValue(key, out var existing))
            {
                _currentBytes -= existing.Value.EstimatedBytes;
                _lru.Remove(existing);
                _map.Remove(key);
            }

            var entry = new CacheEntry
            {
                Key = key,
                Image = image,
                EstimatedBytes = bytes
            };
            var node = new LinkedListNode<CacheEntry>(entry);
            _lru.AddFirst(node);
            _map[key] = node;
            _currentBytes += bytes;

            while ((_lru.Count > _maxEntries || _currentBytes > _maxBytes) && _lru.Last is not null)
            {
                var oldest = _lru.Last;
                if (ReferenceEquals(oldest, node)) break;
                _lru.RemoveLast();
                _map.Remove(oldest.Value.Key);
                _currentBytes -= oldest.Value.EstimatedBytes;
            }
        }
    }

    public void RemoveByKindAndIdentity(RenderedIconKind kind, string sourceIdentity)
    {
        lock (_lock)
        {
            if (_map.Count == 0) return;
            List<RenderedIconKey>? toRemove = null;
            foreach (var kv in _map)
            {
                if (kv.Key.Kind == kind &&
                    string.Equals(kv.Key.SourceIdentity, sourceIdentity, StringComparison.OrdinalIgnoreCase))
                {
                    (toRemove ??= new List<RenderedIconKey>(4)).Add(kv.Key);
                }
            }
            if (toRemove is null) return;
            for (int i = 0; i < toRemove.Count; i++)
            {
                if (_map.Remove(toRemove[i], out var node))
                {
                    _currentBytes -= node.Value.EstimatedBytes;
                    _lru.Remove(node);
                }
            }
        }
    }

    public void Clear()
    {
        lock (_lock)
        {
            _map.Clear();
            _lru.Clear();
            _currentBytes = 0;
        }
    }

    internal static long EstimateBytes(ImageSource image)
    {
        if (image is BitmapSource bs)
        {
            long w = Math.Max(1, bs.PixelWidth);
            long h = Math.Max(1, bs.PixelHeight);
            int bpp = Math.Max(1, bs.Format.BitsPerPixel);
            return ((w * bpp + 7) / 8) * h;
        }
        return 64 * 1024;
    }
}

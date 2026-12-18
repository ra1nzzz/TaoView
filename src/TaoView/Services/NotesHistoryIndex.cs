using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using TaoView.Models;

namespace TaoView.Services;

internal sealed record ImmutableVersionRecord(
    string VersionId, int VersionNumber, string Title, string Content,
    DateTime CreatedAtUtc, string Source, string Summary);

internal sealed record ImmutableNoteRecord(
    string Id, string Title, string Content, DateTime CreatedAtUtc, DateTime UpdatedAtUtc,
    bool IsDeleted, string? RemoteSha, int CurrentVersionNumber, long Revision,
    ImmutableArray<ImmutableVersionRecord> Versions);

internal sealed record ImmutableNotesStore(
    int Version, string ActiveNoteId, ImmutableArray<ImmutableNoteRecord> Notes);

/// <summary>
/// Maintains O(1) ID lookup, descending UpdatedAtUtc ordering, revision-keyed immutable internal
/// snapshots for lock-free persistence, and allocation-lean defensive copies for public API callers.
/// </summary>
internal sealed class NotesHistoryIndex
{
    private const string DefaultTitle = "新建便签";
    private const int MaxTitleLength = 28;

    private readonly Dictionary<string, QuickNoteEntry> _byId = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<QuickNoteEntry> _orderedActive = new();
    private readonly Dictionary<string, CachedNoteSnapshot> _immutableCache = new(StringComparer.OrdinalIgnoreCase);

    private readonly record struct CachedNoteSnapshot(
        QuickNoteEntry SourceRef,
        List<QuickNoteVersion>? VersionsRef,
        long Revision, int CurrentVersionNumber, int VersionCount,
        DateTime CreatedAtUtc, DateTime UpdatedAtUtc, bool IsDeleted,
        string? Title, string? Content, string? RemoteSha,
        ImmutableNoteRecord Record)
    {
        public bool Matches(QuickNoteEntry n)
        {
            if (!ReferenceEquals(SourceRef, n)
                || !ReferenceEquals(VersionsRef, n.Versions)
                || Revision != n.Revision
                || CurrentVersionNumber != n.CurrentVersionNumber
                || VersionCount != (n.Versions?.Count ?? 0)
                || CreatedAtUtc != n.CreatedAtUtc
                || UpdatedAtUtc != n.UpdatedAtUtc
                || IsDeleted != n.IsDeleted
                || !StringEqualsFast(Title, n.Title)
                || !StringEqualsFast(Content, n.Content)
                || !StringEqualsFast(RemoteSha, n.RemoteSha))
            {
                return false;
            }
            return VersionsMatch(n.Versions, Record.Versions);
        }

        private static bool VersionsMatch(List<QuickNoteVersion>? live, ImmutableArray<ImmutableVersionRecord> cached)
        {
            int count = live?.Count ?? 0;
            if (count != cached.Length) return false;
            if (live is null) return true;
            for (int i = 0; i < count; i++)
            {
                var v = live[i];
                var c = cached[i];
                if (v is null
                    || v.VersionNumber != c.VersionNumber
                    || v.CreatedAtUtc != c.CreatedAtUtc
                    || !StringEqualsFast(v.VersionId ?? string.Empty, c.VersionId)
                    || !StringEqualsFast(v.Title ?? string.Empty, c.Title)
                    || !StringEqualsFast(v.Content ?? string.Empty, c.Content)
                    || !StringEqualsFast(v.Source ?? "manual", c.Source)
                    || !StringEqualsFast(v.Summary ?? string.Empty, c.Summary))
                {
                    return false;
                }
            }
            return true;
        }

        private static bool StringEqualsFast(string? a, string? b) =>
            ReferenceEquals(a, b) || string.Equals(a, b, StringComparison.Ordinal);
    }

    public int ActiveCount => _orderedActive.Count;

    public void Rebuild(List<QuickNoteEntry> notes)
    {
        _byId.Clear();
        _orderedActive.Clear();
        if (_orderedActive.Capacity < notes.Count) _orderedActive.Capacity = notes.Count;

        for (int i = 0; i < notes.Count; i++)
        {
            var note = notes[i];
            if (note is null || string.IsNullOrEmpty(note.Id)) continue;
            _byId[note.Id] = note;
            if (!note.IsDeleted) _orderedActive.Add(note);
        }

        _orderedActive.Sort(static (a, b) => b.UpdatedAtUtc.CompareTo(a.UpdatedAtUtc));
        _immutableCache.Clear();
    }

    public bool TryGetActive(string noteId, out QuickNoteEntry note)
    {
        if (_byId.TryGetValue(noteId, out var found) && !found.IsDeleted)
        {
            note = found;
            return true;
        }
        note = null!;
        return false;
    }

    public QuickNoteEntry? GetMostRecentActive() =>
        _orderedActive.Count > 0 ? _orderedActive[0] : null;

    public void OnNoteAdded(QuickNoteEntry note)
    {
        _byId[note.Id] = note;
        _immutableCache.Remove(note.Id);
        if (!note.IsDeleted) InsertOrderedActive(note);
    }

    public void OnNoteUpdated(QuickNoteEntry note)
    {
        _byId[note.Id] = note;
        _immutableCache.Remove(note.Id);
        if (note.IsDeleted) { RemoveFromOrderedActive(note); return; }

        int count = _orderedActive.Count;
        if (count > 0 && ReferenceEquals(_orderedActive[0], note) &&
            (count == 1 || note.UpdatedAtUtc >= _orderedActive[1].UpdatedAtUtc))
            return;

        RemoveFromOrderedActive(note);
        InsertOrderedActive(note);
    }

    public void OnNoteDeleted(QuickNoteEntry note)
    {
        _immutableCache.Remove(note.Id);
        RemoveFromOrderedActive(note);
    }

    public IReadOnlyList<QuickNoteEntry> CreateHistorySnapshotCopy()
    {
        int count = _orderedActive.Count;
        if (count == 0) return Array.Empty<QuickNoteEntry>();
        var result = new List<QuickNoteEntry>(count);
        for (int i = 0; i < count; i++) result.Add(CloneNote(_orderedActive[i]));
        return result;
    }

    public ImmutableNotesStore CaptureImmutableStore(int version, string activeNoteId, List<QuickNoteEntry> notes)
    {
        var builder = ImmutableArray.CreateBuilder<ImmutableNoteRecord>(notes.Count);
        for (int i = 0; i < notes.Count; i++)
        {
            var note = notes[i];
            if (note is null) continue;
            if (_immutableCache.TryGetValue(note.Id, out var cached) && cached.Matches(note))
            {
                builder.Add(cached.Record);
                continue;
            }
            var rec = BuildImmutableRecord(note);
            _immutableCache[note.Id] = new CachedNoteSnapshot(
                note, note.Versions,
                note.Revision, note.CurrentVersionNumber, note.Versions?.Count ?? 0,
                note.CreatedAtUtc, note.UpdatedAtUtc, note.IsDeleted,
                note.Title, note.Content, note.RemoteSha, rec);
            builder.Add(rec);
        }
        return new ImmutableNotesStore(version, activeNoteId ?? string.Empty, builder.MoveToImmutable());
    }

    public static IReadOnlyList<QuickNoteVersion> CreateVersionsDescendingCopy(QuickNoteEntry note)
    {
        var versions = note.Versions;
        if (versions is null || versions.Count == 0) return Array.Empty<QuickNoteVersion>();

        int count = versions.Count;
        var result = new List<QuickNoteVersion>(count);
        bool ascending = true;
        for (int i = 1; i < count; i++)
        {
            if (versions[i].VersionNumber < versions[i - 1].VersionNumber) { ascending = false; break; }
        }

        if (ascending)
        {
            for (int i = count - 1; i >= 0; i--) result.Add(CloneVersion(versions[i]));
            return result;
        }

        for (int i = 0; i < count; i++) result.Add(CloneVersion(versions[i]));
        result.Sort(static (a, b) => b.VersionNumber.CompareTo(a.VersionNumber));
        return result;
    }

    public static string DeriveTitle(string? content)
    {
        if (string.IsNullOrEmpty(content)) return DefaultTitle;

        ReadOnlySpan<char> remaining = content.AsSpan();
        while (!remaining.IsEmpty)
        {
            int nl = remaining.IndexOf('\n');
            ReadOnlySpan<char> rawLine;
            if (nl >= 0)
            {
                rawLine = remaining.Slice(0, nl);
                remaining = remaining.Slice(nl + 1);
            }
            else
            {
                rawLine = remaining;
                remaining = ReadOnlySpan<char>.Empty;
            }

            ReadOnlySpan<char> line = rawLine.Trim();
            int start = 0;
            while (start < line.Length && line[start] is '#' or '-' or '*' or '•' or ' ')
                start++;

            if (start >= line.Length) continue;

            ReadOnlySpan<char> clean = line.Slice(start);
            return clean.Length > MaxTitleLength
                ? string.Concat(clean.Slice(0, MaxTitleLength), "…".AsSpan())
                : clean.ToString();
        }
        return DefaultTitle;
    }

    public static QuickNoteEntry CloneNote(QuickNoteEntry n)
    {
        var copy = (QuickNoteEntry)RuntimeHelpers.GetUninitializedObject(typeof(QuickNoteEntry));
        copy.Id = n.Id;
        copy.Title = n.Title;
        copy.Content = n.Content;
        copy.CreatedAtUtc = n.CreatedAtUtc;
        copy.UpdatedAtUtc = n.UpdatedAtUtc;
        copy.IsDeleted = n.IsDeleted;
        copy.RemoteSha = n.RemoteSha;
        copy.CurrentVersionNumber = n.CurrentVersionNumber > 0 ? n.CurrentVersionNumber : 1;
        copy.Revision = n.Revision > 0 ? n.Revision : 1;

        var srcVersions = n.Versions;
        if (srcVersions is null || srcVersions.Count == 0)
        {
            copy.Versions = new List<QuickNoteVersion>();
        }
        else
        {
            var dstVersions = new List<QuickNoteVersion>(srcVersions.Count);
            for (int i = 0; i < srcVersions.Count; i++) dstVersions.Add(CloneVersion(srcVersions[i]));
            copy.Versions = dstVersions;
        }
        return copy;
    }

    public static QuickNoteVersion CloneVersion(QuickNoteVersion v)
    {
        var copy = (QuickNoteVersion)RuntimeHelpers.GetUninitializedObject(typeof(QuickNoteVersion));
        copy.VersionId = v.VersionId;
        copy.VersionNumber = v.VersionNumber;
        copy.Title = v.Title;
        copy.Content = v.Content;
        copy.CreatedAtUtc = v.CreatedAtUtc;
        copy.Source = v.Source;
        copy.Summary = v.Summary;
        return copy;
    }

    private static ImmutableNoteRecord BuildImmutableRecord(QuickNoteEntry note)
    {
        ImmutableArray<ImmutableVersionRecord> versions;
        var srcVersions = note.Versions;
        if (srcVersions is null || srcVersions.Count == 0)
        {
            versions = ImmutableArray<ImmutableVersionRecord>.Empty;
        }
        else
        {
            var vb = ImmutableArray.CreateBuilder<ImmutableVersionRecord>(srcVersions.Count);
            for (int i = 0; i < srcVersions.Count; i++)
            {
                var v = srcVersions[i];
                vb.Add(new ImmutableVersionRecord(
                    v.VersionId ?? string.Empty, v.VersionNumber, v.Title ?? string.Empty,
                    v.Content ?? string.Empty, v.CreatedAtUtc, v.Source ?? "manual", v.Summary ?? string.Empty));
            }
            versions = vb.MoveToImmutable();
        }

        return new ImmutableNoteRecord(
            note.Id ?? string.Empty, note.Title ?? DefaultTitle, note.Content ?? string.Empty,
            note.CreatedAtUtc, note.UpdatedAtUtc, note.IsDeleted, note.RemoteSha,
            note.CurrentVersionNumber > 0 ? note.CurrentVersionNumber : 1,
            note.Revision > 0 ? note.Revision : 1, versions);
    }

    private void InsertOrderedActive(QuickNoteEntry note)
    {
        int count = _orderedActive.Count;
        if (count == 0 || note.UpdatedAtUtc >= _orderedActive[0].UpdatedAtUtc)
        {
            _orderedActive.Insert(0, note);
            return;
        }
        int lo = 1, hi = count;
        while (lo < hi)
        {
            int mid = lo + ((hi - lo) >> 1);
            if (_orderedActive[mid].UpdatedAtUtc < note.UpdatedAtUtc) hi = mid;
            else lo = mid + 1;
        }
        _orderedActive.Insert(lo, note);
    }

    private void RemoveFromOrderedActive(QuickNoteEntry note)
    {
        for (int i = 0; i < _orderedActive.Count; i++)
        {
            if (ReferenceEquals(_orderedActive[i], note)) { _orderedActive.RemoveAt(i); return; }
        }
    }
}

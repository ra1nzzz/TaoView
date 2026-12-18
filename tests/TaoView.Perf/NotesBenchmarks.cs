using System.Reflection;
using TaoView.Models;
using TaoView.Services;

namespace TaoView.Perf;

internal static class NotesBenchmarks
{
    private static readonly Func<string?, string> DeriveTitleDelegate = CreateDeriveTitleDelegate();

    public static IReadOnlyList<BenchmarkCase> CreateCases(int seed)
    {
        string longInput = BenchmarkFixtures.CreateLongNoteText(seed, 10_000);

        string? dir100 = null;
        ConfigService? cfg100 = null;
        NotesService? svc100 = null;
        long rev100 = 0;
        int edit100 = 0;

        string? dir1000 = null;
        ConfigService? cfg1000 = null;
        NotesService? svc1000 = null;
        long rev1000 = 0;
        int edit1000 = 0;

        return new List<BenchmarkCase>
        {
            new()
            {
                Id = "NOTE-01",
                Suite = "notes",
                Name = "NotesService.SaveNoteContent + History (100 notes x 10 vers)",
                TargetNote = "3x faster, >=70% lower history alloc",
                WarmupIterations = 5,
                MeasuredIterations = 40,
                BatchSize = 1,
                Setup = () =>
                {
                    dir100 = BenchmarkFixtures.CreateNotesStoreDirectory(seed, noteCount: 100, versionsPerNote: 10);
                    cfg100 = new ConfigService(dir100);
                    svc100 = new NotesService(cfg100, new GitHubNotesSyncService());
                    rev100 = svc100.GetActiveNote().Revision;
                    edit100 = 0;
                },
                Run = () =>
                {
                    int n = ++edit100;
                    var res = svc100!.SaveNoteContent("note-0000", $"# Bench Edit {n}\nUpdated body {n}", rev100, "bench", flushImmediately: false);
                    if (res.Note is not null) rev100 = res.Note.Revision;
                    var hist = svc100.GetHistoryNotes();
                    return hist.Count;
                },
                Verify = v => v == 100,
                Teardown = () =>
                {
                    svc100?.Dispose();
                    svc100 = null;
                    cfg100 = null;
                    BenchmarkFixtures.SafeDeleteDirectory(dir100);
                    dir100 = null;
                }
            },
            new()
            {
                Id = "NOTE-02",
                Suite = "notes",
                Name = "NotesService.SaveNoteContent + History (1,000 notes x 30 vers)",
                TargetNote = "5x faster",
                WarmupIterations = 2,
                MeasuredIterations = 8,
                BatchSize = 1,
                Setup = () =>
                {
                    dir1000 = BenchmarkFixtures.CreateNotesStoreDirectory(seed + 1, noteCount: 1000, versionsPerNote: 30);
                    cfg1000 = new ConfigService(dir1000);
                    svc1000 = new NotesService(cfg1000, new GitHubNotesSyncService());
                    rev1000 = svc1000.GetActiveNote().Revision;
                    edit1000 = 0;
                },
                Run = () =>
                {
                    int n = ++edit1000;
                    var res = svc1000!.SaveNoteContent("note-0000", $"# Large Edit {n}\nUpdated payload {n}", rev1000, "bench", flushImmediately: false);
                    if (res.Note is not null) rev1000 = res.Note.Revision;
                    var hist = svc1000.GetHistoryNotes();
                    return hist.Count;
                },
                Verify = v => v == 1000,
                Teardown = () =>
                {
                    svc1000?.Dispose();
                    svc1000 = null;
                    cfg1000 = null;
                    BenchmarkFixtures.SafeDeleteDirectory(dir1000);
                    dir1000 = null;
                }
            },
            new()
            {
                Id = "NOTE-03",
                Suite = "notes",
                Name = "NotesService.DeriveTitle (10,000-char multiline input)",
                TargetNote = "10x faster, span-based zero-intermediate alloc",
                WarmupIterations = 20,
                MeasuredIterations = 150,
                BatchSize = 2,
                Run = () =>
                {
                    string title = DeriveTitleDelegate(longInput);
                    return title.Length;
                },
                Verify = v => v > 10 && v <= 30
            }
        };
    }

    private static Func<string?, string> CreateDeriveTitleDelegate()
    {
        var method = typeof(NotesService).GetMethod(
            "DeriveTitle",
            BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public,
            binder: null,
            types: new[] { typeof(string) },
            modifiers: null);
        if (method is null)
        {
            throw new MissingMethodException(nameof(NotesService), "DeriveTitle");
        }
        return method.CreateDelegate<Func<string?, string>>();
    }
}

using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using TaoView.Controls;
using TaoView.Controls.Motion;
using TaoView.Models;
using TaoView.Models.Wallpaper;
using TaoView.Native;
using TaoView.Services;
using TaoView.Services.Api;
using TaoView.Services.Magic;
using TaoView.Services.Wallpaper;
using TaoView.Views;

namespace MagicCoreSelfTest;

internal static class AuditRegressionChecks
{
    private sealed class StubHttpHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;
        public StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) => _responder = responder;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(_responder(request));
    }

    public static async Task RunAsync(Action<string, bool, string?> check, Func<string, Func<Task<bool>>, Task> checkAsync)
    {
        string root = Path.Combine(Path.GetTempPath(), "TaoViewAuditReg-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(root);
        try
        {
            RunH01NsisCheck(check, root);
            RunH03NotesRecoveryChecks(check, root);
            RunH04NotesConflictChecks(check, root);
            RunH05AndH06RecoveryChecks(check, root);
            await checkAsync("P0-H07: UpdateService enforces SHA256SUMS, rejects missing/mismatched/tampered installers", () => RunH07UpdateChecksAsync(root));
            RunM01MagicStoreAtomicityCheck(check, root);
            await checkAsync("P1-M02: MagicWidgetService preserves dirty state on write failure and retries cleanly", () => RunM02MagicDirtyRetryAsync(root));
            RunM04M05M06DesktopChecks(check);
            await checkAsync("P1-M09: RealEsrganService.RunProcessBoundedAsync drains large stdout/stderr without deadlock", RunM09ProcessDrainAsync);
            RunM10ExtensionChecks(check, root);
            await checkAsync("P1-M13: NotesService.Dispose cancels in-flight sync without ObjectDisposedException", () => RunM13NotesDisposeAsync(root));
            RunM14AndUiChecks(check);
            RunWave2ArchPerfRegressionChecks(check);
            await checkAsync("Wave2: LocalHttpParser rejects truncated body and incomplete/trailing state JSON", RunWave2LocalHttpFailClosedAsync);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    private static void RunH01NsisCheck(Action<string, bool, string?> check, string root)
    {
        string? nsiPath = FindRepoRelative("installer", "TaoView.nsi");
        bool nsiSafe = false;
        if (nsiPath != null && File.Exists(nsiPath))
        {
            string text = File.ReadAllText(nsiPath);
            nsiSafe = !text.Contains("RMDir /r", StringComparison.OrdinalIgnoreCase) &&
                      text.Contains("VerifyInstallDir", StringComparison.Ordinal) &&
                      text.Contains("CleanManifestInInstDir", StringComparison.Ordinal) &&
                      text.Contains("portable.flag", StringComparison.OrdinalIgnoreCase);
        }
        check("P0-H01: TaoView.nsi forbids RMDir /r and guards non-empty dirs + portable data", nsiSafe, nsiPath);
    }

    private static void RunH03NotesRecoveryChecks(Action<string, bool, string?> check, string root)
    {
        string dir = Path.Combine(root, "h03-notes");
        Directory.CreateDirectory(dir);
        string notesPath = Path.Combine(dir, "notes.json");

        // 1. Corrupt notes.json must not be overwritten; service enters recovery mode
        const string corruptPayload = "{ \"Version\": 1, \"Notes\": [ CORRUPT_JSON ";
        File.WriteAllText(notesPath, corruptPayload);
        var cfg1 = new ConfigService(dir);
        using (var svc1 = new NotesService(cfg1, new GitHubNotesSyncService()))
        {
            bool recovery = svc1.StorageStatus.IsInRecoveryMode;
            bool preserved = File.ReadAllText(notesPath) == corruptPayload;
            check("P0-H03: Corrupt notes.json enters recovery mode without overwriting original file", recovery && preserved, svc1.StorageStatus.RecoveryWarning);
        }

        // 2. Write failure retains LastSaveError & retry succeeds after unblocking
        string dir2 = Path.Combine(root, "h03-write-fail");
        Directory.CreateDirectory(dir2);
        var cfg2 = new ConfigService(dir2);
        using var svc2 = new NotesService(cfg2, new GitHubNotesSyncService());
        var active = svc2.GetActiveNote();
        string blocker = Path.Combine(dir2, "notes.json.tmp");
        Directory.CreateDirectory(blocker);
        try
        {
            var failRes = svc2.SaveNoteContent(active.Id, "unsaved important text", active.Revision, "editor-a", flushImmediately: true);
            bool failedCleanly = failRes.Outcome == NoteSaveOutcome.StorageError &&
                                 !string.IsNullOrEmpty(svc2.StorageStatus.LastSaveError);
            Directory.Delete(blocker);
            bool retryOk = svc2.FlushPendingSaveNow() && svc2.StorageStatus.LastSaveError is null;
            check("P0-H03: NotesService reports StorageError on write failure and clears only on retry success", failedCleanly && retryOk, null);
        }
        finally
        {
            try { if (Directory.Exists(blocker)) Directory.Delete(blocker, recursive: true); } catch { }
        }
    }

    private static void RunH04NotesConflictChecks(Action<string, bool, string?> check, string root)
    {
        string dir = Path.Combine(root, "h04-conflict");
        Directory.CreateDirectory(dir);
        var cfg = new ConfigService(dir);
        using var svc = new NotesService(cfg, new GitHubNotesSyncService());

        var initial = svc.GetActiveNote();
        var r1 = svc.SaveNoteContent(initial.Id, "Editor A saved content", initial.Revision, "desktop-widget", flushImmediately: true);
        var r2 = svc.SaveNoteContent(initial.Id, "Stale Editor B content", initial.Revision, "preview-window", flushImmediately: true);

        bool canonicalPreserved = svc.GetActiveNote().Content == "Editor A saved content";
        bool conflictCreated = r1.Outcome == NoteSaveOutcome.Saved &&
                               r2.Outcome == NoteSaveOutcome.ConflictCreatedCopy &&
                               r2.ConflictCopy is not null &&
                               svc.GetHistoryNotes().Any(n => n.Id == r2.ConflictCopy.Id && n.Content == "Stale Editor B content");
        check("P0-H04: Stale editor revision creates conflict copy instead of overwriting newer note", canonicalPreserved && conflictCreated, null);
    }

    private static void RunH05AndH06RecoveryChecks(Action<string, bool, string?> check, string root)
    {
        string backupPath = Path.Combine(root, "backup-h06.json");
        BackupStateStore.Update(backupPath, s =>
        {
            s.OriginalTaskbarAutoHide = false;
            s.OriginalDesktopIconsVisible = true;
            s.OriginalMinAnimate = 1;
        });

        var tb = new TaskbarHelper { FindPrimaryTrayFunc = () => 0 };
        var di = new DesktopIconsToggle { FindDesktopListViewFunc = () => 0 };
        var sa = new SystemAnimationHelper { SetMinAnimateFunc = _ => false };

        bool tbFail = !tb.TryRestoreOriginalState(backupPath);
        bool diFail = !di.TryRestoreOriginalState(backupPath);
        bool saFail = !sa.TryRestoreMinimizeAnimation(backupPath);

        var afterFail = BackupStateStore.Load(backupPath);
        bool keptOnFail = afterFail.OriginalTaskbarAutoHide == false &&
                          afterFail.OriginalDesktopIconsVisible == true &&
                          afterFail.OriginalMinAnimate == 1;

        tb.FindPrimaryTrayFunc = () => new nint(0x1001);
        tb.ShowAllTaskbarsFunc = _ => true;
        tb.ApplyAutoHideFunc = _ => true;
        di.FindDesktopListViewFunc = () => new nint(0x1002);
        di.ShowWindowFunc = (_, _) => true;
        sa.SetMinAnimateFunc = _ => true;

        bool tbOk = tb.TryRestoreOriginalState(backupPath);
        bool diOk = di.TryRestoreOriginalState(backupPath);
        bool saOk = sa.TryRestoreMinimizeAnimation(backupPath);

        var afterOk = BackupStateStore.Load(backupPath);
        bool clearedOnSuccess = !afterOk.OriginalTaskbarAutoHide.HasValue &&
                                !afterOk.OriginalDesktopIconsVisible.HasValue &&
                                !afterOk.OriginalMinAnimate.HasValue;

        check("P0-H06: System state helpers retain backup.json on failure and clear only on verified restore",
            tbFail && diFail && saFail && keptOnFail && tbOk && diOk && saOk && clearedOnSuccess, null);

        // P0-H05: NativeStateRecovery restores from backup.json independently of TaoViewServices
        string h05Backup = Path.Combine(root, "backup-h05.json");
        BackupStateStore.Update(h05Backup, s => s.OriginalTaskbarAutoHide = null);
        bool h05Ok = NativeStateRecovery.RestoreFromBackupSafe(h05Backup);
        check("P0-H05: Standalone NativeStateRecovery handles empty/partial backup safely without TaoViewServices", h05Ok, null);
    }

    private static async Task<bool> RunH07UpdateChecksAsync(string root)
    {
        byte[] payload = Encoding.UTF8.GetBytes("FAKE-NSIS-INSTALLER-PAYLOAD");
        string realHash = Convert.ToHexString(SHA256.HashData(payload)).ToLowerInvariant();
        const string assetName = "TaoView-Setup-9.9.9-win-x64.exe";
        const string tag = "v9.9.9";

        // 1. Missing SHA256SUMS.txt -> must fail before ReadyToInstall
        string dir1 = Path.Combine(root, "h07-no-sums");
        Directory.CreateDirectory(dir1);
        using (var upd1 = new UpdateService(new ConfigService(dir1), enableBackgroundSchedule: false, (_, _) => new HttpClient(new StubHttpHandler(req =>
        {
            string url = req.RequestUri!.ToString();
            if (url.Contains("/releases/latest"))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        $"{{\"tag_name\":\"{tag}\",\"draft\":false,\"prerelease\":false,\"assets\":[{{\"name\":\"{assetName}\",\"size\":{payload.Length},\"browser_download_url\":\"https://github.com/ra1nzzz/TaoView-RC/releases/download/{tag}/{assetName}\"}}]}}",
                        Encoding.UTF8, "application/json")
                };
            }
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(payload) };
        }))))
        {
            await upd1.CheckForUpdatesAsync(manual: true);
            var dl1 = await upd1.DownloadLatestInstallerAsync();
            if (dl1.State != UpdateCheckState.Error || upd1.LaunchDownloadedInstaller()) return false;
        }

        // 2. Hash mismatch -> must fail and delete .part
        string dir2 = Path.Combine(root, "h07-bad-hash");
        Directory.CreateDirectory(dir2);
        using (var upd2 = new UpdateService(new ConfigService(dir2), enableBackgroundSchedule: false, (_, _) => new HttpClient(new StubHttpHandler(req =>
        {
            string url = req.RequestUri!.ToString();
            if (url.Contains("/releases/latest"))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        $"{{\"tag_name\":\"{tag}\",\"draft\":false,\"prerelease\":false,\"assets\":[{{\"name\":\"{assetName}\",\"size\":{payload.Length},\"browser_download_url\":\"https://github.com/ra1nzzz/TaoView-RC/releases/download/{tag}/{assetName}\"}},{{\"name\":\"SHA256SUMS.txt\",\"size\":100,\"browser_download_url\":\"https://github.com/ra1nzzz/TaoView-RC/releases/download/{tag}/SHA256SUMS.txt\"}}]}}",
                        Encoding.UTF8, "application/json")
                };
            }
            if (url.EndsWith("SHA256SUMS.txt", StringComparison.OrdinalIgnoreCase))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent($"{new string('0', 64)}  {assetName}\n", Encoding.UTF8, "text/plain")
                };
            }
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(payload) };
        }))))
        {
            await upd2.CheckForUpdatesAsync(manual: true);
            var dl2 = await upd2.DownloadLatestInstallerAsync();
            if (dl2.State != UpdateCheckState.Error) return false;
            if (File.Exists(Path.Combine(dir2, "updates", assetName))) return false;
        }

        // 3. Valid SHA256 -> ReadyToInstall; tampering cached file blocks LaunchDownloadedInstaller and re-check
        string dir3 = Path.Combine(root, "h07-valid-then-tamper");
        Directory.CreateDirectory(dir3);
        Func<int?, TimeSpan, HttpClient> goodFactory = (_, _) => new HttpClient(new StubHttpHandler(req =>
        {
            string url = req.RequestUri!.ToString();
            if (url.Contains("/releases/latest"))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        $"{{\"tag_name\":\"{tag}\",\"draft\":false,\"prerelease\":false,\"assets\":[{{\"name\":\"{assetName}\",\"size\":{payload.Length},\"browser_download_url\":\"https://github.com/ra1nzzz/TaoView-RC/releases/download/{tag}/{assetName}\"}},{{\"name\":\"SHA256SUMS.txt\",\"size\":100,\"browser_download_url\":\"https://github.com/ra1nzzz/TaoView-RC/releases/download/{tag}/SHA256SUMS.txt\"}}]}}",
                        Encoding.UTF8, "application/json")
                };
            }
            if (url.EndsWith("SHA256SUMS.txt", StringComparison.OrdinalIgnoreCase))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent($"{realHash}  {assetName}\n", Encoding.UTF8, "text/plain")
                };
            }
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(payload) };
        }));

        using var upd3 = new UpdateService(new ConfigService(dir3), enableBackgroundSchedule: false, goodFactory);
        await upd3.CheckForUpdatesAsync(manual: true);
        var dl3 = await upd3.DownloadLatestInstallerAsync();
        if (dl3.State != UpdateCheckState.ReadyToInstall) return false;

        string cachedExe = Path.Combine(dir3, "updates", assetName);
        byte[] tampered = (byte[])payload.Clone();
        tampered[0] ^= 0xFF;
        File.WriteAllBytes(cachedExe, tampered);

        if (upd3.LaunchDownloadedInstaller()) return false;
        if (upd3.Latest.State != UpdateCheckState.Error) return false;

        var recheck = await upd3.CheckForUpdatesAsync(manual: true);
        return recheck.State == UpdateCheckState.UpdateAvailable;
    }

    private static void RunM01MagicStoreAtomicityCheck(Action<string, bool, string?> check, string root)
    {
        string dir = Path.Combine(root, "m01-store");
        var store = new MagicStore(dir);
        var id = Guid.NewGuid();
        var compiled = MagicValidator.ValidateAndCompile(
            "{\"schemaVersion\":\"magic-widget-v1\",\"title\":\"Test\",\"state\":{\"txt\":{\"type\":\"string\",\"default\":\"ok\"}},\"root\":{\"type\":\"vstack\",\"children\":[{\"type\":\"text\",\"text\":\"ok\"}]}}",
            id, null, MagicSurface.Widget, MagicTopBarSlot.Center, 29760);

        if (compiled.Value is null)
        {
            check("P1-M01: MagicStore atomic bundle swap leaves no partial dirs and rolls back failed updates", false, compiled.ErrorMessage);
            return;
        }
        var plan = compiled.Value;
        var goodMeta = new MagicWidgetMeta { WidgetId = id.ToString("N"), Title = "Test", Surface = MagicSurface.Widget };
        var goodState = MagicReducer.CreateDefaultState(plan, DateTimeOffset.UtcNow);
        bool savedGood = store.TrySaveWidgetBundle(id, plan.FormattedManifestJson, goodMeta, plan, goodState, out _);

        var oversizedState = MagicReducer.CreateDefaultState(plan, DateTimeOffset.UtcNow);
        oversizedState.Values["txt"] = new string('X', MagicStore.MaxStateBytes + 512);
        var badMeta = new MagicWidgetMeta { WidgetId = id.ToString("N"), Title = "CorruptUpdate", Surface = MagicSurface.Widget };
        bool failedBad = !store.TrySaveWidgetBundle(id, plan.FormattedManifestJson, badMeta, plan, oversizedState, out _);

        bool reloadedGood = store.TryLoadWidget(id, out _, out var afterMeta) && afterMeta.Title == "Test";

        var newFailId = Guid.NewGuid();
        bool newFailedCleanly = !store.TrySaveWidgetBundle(newFailId, plan.FormattedManifestJson, badMeta, plan, oversizedState, out _) &&
                                !Directory.Exists(store.GetWidgetDir(newFailId));

        check("P1-M01: MagicStore atomic bundle swap leaves no partial dirs and rolls back failed updates",
            savedGood && failedBad && reloadedGood && newFailedCleanly, null);
    }

    private static async Task<bool> RunM02MagicDirtyRetryAsync(string root)
    {
        string dir = Path.Combine(root, "m02-dirty");
        Directory.CreateDirectory(dir);
        var cfg = new ConfigService(dir);
        var store = new MagicStore(dir);
        var id = Guid.NewGuid();
        var compiled = MagicValidator.ValidateAndCompile(
            "{\"schemaVersion\":\"magic-widget-v1\",\"title\":\"Counter\",\"state\":{\"cnt\":{\"type\":\"number\",\"default\":0}},\"root\":{\"type\":\"vstack\",\"children\":[{\"type\":\"text\",\"text\":\"ok\"}]}}",
            id, null, MagicSurface.Widget, MagicTopBarSlot.Center, 29760);
        if (compiled.Value is null) return false;
        var plan = compiled.Value;
        var meta = new MagicWidgetMeta { WidgetId = id.ToString("N"), Title = "Counter", Surface = MagicSurface.Widget, Enabled = true };
        var state = MagicReducer.CreateDefaultState(plan, DateTimeOffset.UtcNow);
        if (!store.TrySaveWidgetBundle(id, plan.FormattedManifestJson, meta, plan, state, out _)) return false;

        // Verify MagicStore state save failure & recovery
        string stateTmpBlocker = Path.Combine(store.GetWidgetDir(id), "state.json.tmp");
        Directory.CreateDirectory(stateTmpBlocker);
        state.Values["cnt"] = 42.0;
        bool failSave = !store.TrySaveState(id, plan, state, out _);
        Directory.Delete(stateTmpBlocker);
        bool retrySave = store.TrySaveState(id, plan, state, out _);
        var reloaded = store.LoadStateOrDefault(id, plan, DateTimeOffset.UtcNow);
        await Task.CompletedTask;
        return failSave && retrySave && reloaded.Values["cnt"] is double d && Math.Abs(d - 42.0) < 0.01;
    }

    private static void RunM04M05M06DesktopChecks(Action<string, bool, string?> check)
    {
        // M04: ResolveTargetDesktopPage
        var cards = new List<DesktopCardConfig>
        {
            new() { Id = "c1", Type = WidgetCardType.MagicWidget, MagicWidgetId = "11111111111111111111111111111111", Enabled = true, PageId = 2 }
        };
        int page = WidgetsWindow.ResolveTargetDesktopPage(0, 3, Guid.Parse("11111111111111111111111111111111"), cards);
        bool m04Ok = page == 2;

        // M05: OrderLooseDesktopItems honors SortMode=Name
        var dz = new DesktopZonesSettings { SortMode = DesktopSortMode.Name };
        var items = new List<DesktopFileItem>
        {
            new() { FullPath = @"C:\d\z.txt", DisplayName = "z.txt", Category = DesktopItemCategory.Document, LastModified = DateTime.UtcNow },
            new() { FullPath = @"C:\d\a.txt", DisplayName = "a.txt", Category = DesktopItemCategory.Document, LastModified = DateTime.UtcNow.AddDays(-1) }
        };
        items.Sort((a, b) => DesktopItemsService.CompareDesktopItems(a, b, dz.SortMode));
        var ordered = DesktopItemsService.OrderLooseDesktopItems(items, dz, new HashSet<string>(), new HashSet<string>());
        bool m05Ok = ordered.Count == 2 && ordered[0].DisplayName == "a.txt";

        // M06: RewritePathReferencesInConfig updates all 4 path collections
        string oldP = @"C:\Desktop\old.txt";
        string newP = @"C:\Desktop\new.txt";
        dz.ItemZoneAssignments[oldP] = "zone-docs";
        dz.IconGridPositions[oldP] = new DesktopIconGridPosition { PageId = 0, Col = 5, Row = 6 };
        dz.OverflowStoredPaths.Add(oldP);
        dz.FileCards.Add(new DesktopFileCardConfig { Id = "fc1", FilePaths = new List<string> { oldP } });
        DesktopItemsService.RewritePathReferencesInConfig(dz, oldP, newP);
        bool m06RenameOk = dz.ItemZoneAssignments.ContainsKey(newP) && !dz.ItemZoneAssignments.ContainsKey(oldP) &&
                           dz.IconGridPositions.ContainsKey(newP) && !dz.IconGridPositions.ContainsKey(oldP) &&
                           dz.OverflowStoredPaths.Contains(newP) && !dz.OverflowStoredPaths.Contains(oldP) &&
                           dz.FileCards[0].FilePaths.Contains(newP) && !dz.FileCards[0].FilePaths.Contains(oldP);
        DesktopItemsService.RewritePathReferencesInConfig(dz, newP, null);
        bool m06DeleteOk = dz.ItemZoneAssignments.Count == 0 && dz.IconGridPositions.Count == 0 &&
                           dz.OverflowStoredPaths.Count == 0 && dz.FileCards[0].FilePaths.Count == 0;

        check("P1-M04/M05/M06: Target page resolution, SortMode=Name preservation, and full path reference sync pass",
            m04Ok && m05Ok && m06RenameOk && m06DeleteOk, null);
    }

    private static async Task<bool> RunM09ProcessDrainAsync()
    {
        var psi = new ProcessStartInfo
        {
            FileName = "cmd.exe",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        psi.ArgumentList.Add("/c");
        psi.ArgumentList.Add("for /L %i in (1,1,600) do @(echo OUT_%i & echo ERR_%i 1>&2)");

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var (code, outTail, errTail) = await RealEsrganService.RunProcessBoundedAsync(psi, maxTailChars: 512, cts.Token);
        return code == 0 && outTail.Length <= 512 && errTail.Length <= 512 && outTail.Contains("OUT_600") && errTail.Contains("ERR_600");
    }

    private static void RunM10ExtensionChecks(Action<string, bool, string?> check, string root)
    {
        string dir = Path.Combine(root, "m10-ext");
        Directory.CreateDirectory(dir);
        var cfg = new ConfigService(dir);
        using var mgr = new ExtensionManagerService(cfg, new GitHubNotesSyncService());

        string packDir = Path.Combine(mgr.ExtensionsDirectory, "icon-packs", "lock-test");
        Directory.CreateDirectory(packDir);
        File.WriteAllText(Path.Combine(packDir, "extension.json"),
            "{\"schemaVersion\":1,\"id\":\"lock-test\",\"name\":\"LockTest\",\"version\":\"1.0.0\",\"kind\":\"icon-pack\",\"author\":\"t\",\"description\":\"t\",\"entryPoint\":\"pack.json\"}");
        string lockFile = Path.Combine(packDir, "pack.json");
        File.WriteAllText(lockFile, "{}");
        mgr.ReloadInstalled();

        bool failWhileLocked;
        using (var fs = new FileStream(lockFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            failWhileLocked = !mgr.UninstallExtension("lock-test") && Directory.Exists(packDir);
        }
        bool okAfterUnlock = mgr.UninstallExtension("lock-test") && !Directory.Exists(packDir);

        check("P1-M10: UninstallExtension fails safely when files are locked and succeeds on retry",
            failWhileLocked && okAfterUnlock,
            $"installed={mgr.Installed.Length}, failWhileLocked={failWhileLocked}, okAfterUnlock={okAfterUnlock}, status={mgr.Status.StatusMessage}");
    }

    private static async Task<bool> RunM13NotesDisposeAsync(string root)
    {
        string dir = Path.Combine(root, "m13-dispose");
        Directory.CreateDirectory(dir);
        var cfg = new ConfigService(dir);
        cfg.Update(c =>
        {
            c.NotesSync.Enabled = true;
            c.NotesSync.Repository = "invalid/repo";
        });
        var svc = new NotesService(cfg, new GitHubNotesSyncService());
        Task<NotesSyncResult> syncTask = svc.SyncNowAsync();
        svc.Dispose();
        try
        {
            await syncTask;
        }
        catch (OperationCanceledException) { }
        return true;
    }

    private static void RunM14AndUiChecks(Action<string, bool, string?> check)
    {
        var prev = new TaoViewConfig();
        var next = ConfigChangeClassifier.Snapshot(prev);
        next.NotesSync.LastSyncMessage = "ok";
        next.General.LastUpdateCheckUtc = DateTime.UtcNow;
        var domains = ConfigChangeClassifier.Classify(prev, next);
        bool isolated = (domains & (ConfigChangeDomains.Theme | ConfigChangeDomains.WidgetsLayout |
                                    ConfigChangeDomains.DesktopZones | ConfigChangeDomains.TopBar |
                                    ConfigChangeDomains.Dock | ConfigChangeDomains.Wallpaper)) == 0;
        check("P1-M14: ConfigChangeClassifier isolates NotesSync/Update metadata from UI/Theme domains", isolated, null);

        var notApplied = new WallpaperCraftResult(true, "wp-1", null, Cancelled: false, Applied: false);
        var applied = new WallpaperCraftResult(true, "wp-1", null, Cancelled: false, Applied: true);
        var jobNotApplied = new WallpaperCraftJobState(WallpaperCraftJobStatus.Completed, WallpaperCraftStage.Completed, "stored", 1.0, "wp-1", Applied: false);
        check("P1-M08: WallpaperCraftResult and WallpaperCraftJobState distinguish stored vs applied",
            notApplied.Ok && !notApplied.Applied && applied.Applied && !jobNotApplied.Applied, null);

        TaoMotion.SetMotionOverrideForTests(null);
        try
        {
            TaoMotion.SetAppMotionLevel("full");
            bool fullOk = TaoMotion.IsClientAreaAnimationEnabled && TaoMotion.IsMotionEnabled && TaoMotion.IsAmbientMotionEnabled;

            TaoMotion.SetAppMotionLevel("reduced");
            bool reducedOk = TaoMotion.IsClientAreaAnimationEnabled && TaoMotion.IsMotionEnabled && !TaoMotion.IsAmbientMotionEnabled;

            TaoMotion.SetAppMotionLevel("off");
            bool offOk = !TaoMotion.IsClientAreaAnimationEnabled && !TaoMotion.IsMotionEnabled && !TaoMotion.IsAmbientMotionEnabled;

            TaoMotion.SetAppMotionLevel("auto");
            bool autoOk = TaoMotion.IsClientAreaAnimationEnabled == System.Windows.SystemParameters.ClientAreaAnimation;

            check("MotionLevel: TaoMotion.IsClientAreaAnimationEnabled honors full/reduced/off/auto",
                fullOk && reducedOk && offOk && autoOk,
                $"full={fullOk}, reduced={reducedOk}, off={offOk}, auto={autoOk}");
        }
        finally
        {
            TaoMotion.SetAppMotionLevel("auto");
            TaoMotion.SetMotionOverrideForTests(null);
        }
    }

    private static void RunWave2ArchPerfRegressionChecks(Action<string, bool, string?> check)
    {
        // 1. RuntimeScheduler deterministic fake-time reschedule: T+100 -> T+200 -> T+100 (no fire) -> T+200 (fires)
        long fakeNow = 10_000;
        using var sched = new RuntimeScheduler(maxConcurrency: 2, tickProvider: () => Volatile.Read(ref fakeNow));
        int debounceFires = 0;
        using var debounceSignal = new ManualResetEventSlim(false);
        sched.ScheduleDebounce("resched-debounce", TimeSpan.FromMilliseconds(100), _ =>
        {
            Interlocked.Increment(ref debounceFires);
            debounceSignal.Set();
        });
        sched.ScheduleDebounce("resched-debounce", TimeSpan.FromMilliseconds(200), _ =>
        {
            Interlocked.Increment(ref debounceFires);
            debounceSignal.Set();
        });

        int onceFires = 0;
        using var onceSignal = new ManualResetEventSlim(false);
        sched.ScheduleOnce("resched-once", TimeSpan.FromMilliseconds(100), _ =>
        {
            Interlocked.Increment(ref onceFires);
            onceSignal.Set();
        });
        sched.ScheduleOnce("resched-once", TimeSpan.FromMilliseconds(200), _ =>
        {
            Interlocked.Increment(ref onceFires);
            onceSignal.Set();
        });

        Volatile.Write(ref fakeNow, 10_100);
        int at100 = sched.PumpDueNow();
        bool silentAt100 = at100 == 0 &&
                           Volatile.Read(ref debounceFires) == 0 &&
                           Volatile.Read(ref onceFires) == 0 &&
                           sched.Contains("resched-debounce") &&
                           sched.Contains("resched-once");

        Volatile.Write(ref fakeNow, 10_200);
        int at200 = sched.PumpDueNow();
        bool firedAt200 = at200 == 2 &&
                          debounceSignal.Wait(TimeSpan.FromSeconds(2)) &&
                          onceSignal.Wait(TimeSpan.FromSeconds(2)) &&
                          Volatile.Read(ref debounceFires) == 1 &&
                          Volatile.Read(ref onceFires) == 1;

        check("Wave2: RuntimeScheduler rescheduling to later deadline fires at new deadline (fake-time)",
            silentAt100 && firedAt200,
            $"silentAt100={silentAt100}, at100={at100}, at200={at200}, debounce={debounceFires}, once={onceFires}");

        // 2. ParallaxCompositor overflow-safe output and layer buffer bounds validation
        var validLayer = new ParallaxLayerPixels
        {
            Pixels = new uint[16],
            Width = 4,
            Height = 4,
            Z = 900.0,
            IsOpaquePlate = true
        };
        var validScene = new ParallaxSceneData
        {
            Layers = new[] { validLayer },
            Camera = new ParallaxCameraSpec(),
            SourceWidth = 4,
            SourceHeight = 4
        };
        bool rejectedShortOutput = false;
        try { ParallaxCompositor.RenderFrame(new uint[8], 4, 4, validScene, 0.0, 0.5f, 0.5f, 1.0, 1.0); }
        catch (ArgumentException) { rejectedShortOutput = true; }

        bool rejectedOverflowOutput = false;
        try { ParallaxCompositor.RenderFrame(new uint[16], 65536, 65536, validScene, 0.0, 0.5f, 0.5f, 1.0, 1.0); }
        catch (ArgumentException) { rejectedOverflowOutput = true; }

        var badLayerScene = new ParallaxSceneData
        {
            Layers = new[]
            {
                new ParallaxLayerPixels { Pixels = new uint[4], Width = 4, Height = 4, Z = 900.0, IsOpaquePlate = true }
            },
            Camera = new ParallaxCameraSpec(),
            SourceWidth = 4,
            SourceHeight = 4
        };
        bool rejectedShortLayer = false;
        try { ParallaxCompositor.RenderFrame(new uint[16], 4, 4, badLayerScene, 0.0, 0.5f, 0.5f, 1.0, 1.0); }
        catch (ArgumentException) { rejectedShortLayer = true; }

        check("Wave2: ParallaxCompositor rejects undersized/overflowing output and layer buffers before unsafe kernels",
            rejectedShortOutput && rejectedOverflowOutput && rejectedShortLayer,
            $"shortOut={rejectedShortOutput}, overflowOut={rejectedOverflowOutput}, shortLayer={rejectedShortLayer}");

        // 3. WindowSnapshotIndex detects PID/process change on HWND reuse
        var w1 = new WindowItem { Hwnd = new nint(0x4242), ProcessId = 1001, ProcessName = "appA", ExecutablePath = @"C:\a.exe", Title = "Same" };
        var w2 = new WindowItem { Hwnd = new nint(0x4242), ProcessId = 2002, ProcessName = "appB", ExecutablePath = @"C:\b.exe", Title = "Same" };
        var idx = WindowSnapshotIndex.Build(new[] { w1 }, generation: 1);
        bool detectsHwndReuse = idx.HasSameFingerprint(new[] { w1 }) && !idx.HasSameFingerprint(new[] { w2 });
        check("Wave2: WindowSnapshotIndex includes process identity to detect HWND reuse", detectsHwndReuse, null);
    }

    private static async Task<bool> RunWave2LocalHttpFailClosedAsync()
    {
        byte[] truncatedReq = Encoding.UTF8.GetBytes("POST /api/v1/magic/items HTTP/1.1\r\nHost: 127.0.0.1:29760\r\nContent-Length: 20\r\n\r\n{\"a\":");
        using var ms = new MemoryStream(truncatedReq, writable: false);
        using var parsed = await LocalHttpParser.ReadHttpRequestAsync(ms, 8192, 65536, CancellationToken.None);
        if (parsed is not null) return false;

        var updates = new Dictionary<string, object?>(StringComparer.Ordinal);
        bool incompleteOk = LocalHttpParser.TryParseStateUpdatesUtf8("{\"a\":1"u8, updates, out _, out _, out _);
        bool trailingOk = LocalHttpParser.TryParseStateUpdatesUtf8("{\"a\":1}{\"b\":2}"u8, updates, out _, out _, out _);
        bool validOk = LocalHttpParser.TryParseStateUpdatesUtf8("{\"a\":1,\"persist\":true}"u8, updates, out bool persist, out _, out _);
        return !incompleteOk && !trailingOk && validOk && persist && updates.Count == 1;
    }

    private static string? FindRepoRelative(params string[] segments)
    {
        string? cur = AppContext.BaseDirectory;
        for (int i = 0; i < 8 && !string.IsNullOrEmpty(cur); i++)
        {
            string candidate = Path.Combine(new[] { cur }.Concat(segments).ToArray());
            if (File.Exists(candidate)) return candidate;
            cur = Path.GetDirectoryName(cur);
        }
        return null;
    }
}

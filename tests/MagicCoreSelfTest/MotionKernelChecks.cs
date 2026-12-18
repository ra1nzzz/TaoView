using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using TaoView.Controls.Magic;
using TaoView.Controls.Motion;
using TaoView.Models;
using TaoView.Services;
using TaoView.Views;

namespace MagicCoreSelfTest;

public static class MotionKernelChecks
{
    public static void RunAll(Action<string, bool, string?> check)
    {
        RunDriverRetargetAndSettleChecks(check);
        RunTier0SnapAndLayoutChecks(check);
        RunWindowExitChecks(check);
        RunDockLaunchFeedbackChecks(check);
        RunDockTimeoutFadeRebuildCheck(check);
        RunDockPreviewReentryCheck(check);
        RunMotionOffSnapsActiveTracksCheck(check);
        RunSpringSoftAbsenceCheck(check);
        RunDockBounceAndFisheyeChecks(check);
    }

    private static void RunDriverRetargetAndSettleChecks(Action<string, bool, string?> check)
    {
        bool retargetPreservedVelocity = false;
        bool zeroSubscriptionsAfterSettle = false;
        string? detail = null;

        RunOnSta(() =>
        {
            var key = new object();
            double latest = 0.0;
            bool completed = false;

            TaoSpringDriver.Track(key, TaoMotion.SpringPillSlide, 0.0, 100.0, v => latest = v, () => completed = true);
            TaoSpringDriver.StepForTests(0.016);
            TaoSpringDriver.StepForTests(0.016);
            double posBefore = latest;

            TaoSpringDriver.Track(key, TaoMotion.SpringPillSlide, posBefore, 0.0, v => latest = v, () => completed = true);
            TaoSpringDriver.StepForTests(0.008);
            double posAfter = latest;
            retargetPreservedVelocity = posBefore > 0.5 && posAfter > posBefore;

            for (int i = 0; i < 240 && TaoSpringDriver.ActiveTrackCount > 0; i++)
                TaoSpringDriver.StepForTests(0.016);

            bool hooked = ReadDriverHookedFlag();
            zeroSubscriptionsAfterSettle = completed && TaoSpringDriver.ActiveTrackCount == 0 && !hooked && Math.Abs(latest) < 1e-3;
            detail = $"before={posBefore:F2}, after={posAfter:F2}, active={TaoSpringDriver.ActiveTrackCount}, hooked={hooked}";
        });

        check("MotionKernel: TaoSpringDriver retargeting preserves live velocity", retargetPreservedVelocity, detail);
        check("MotionKernel: TaoSpringDriver has 0 active tracks and 0 Rendering subscriptions after settling", zeroSubscriptionsAfterSettle, detail);
    }

    private static void RunTier0SnapAndLayoutChecks(Action<string, bool, string?> check)
    {
        bool tier0Snaps = false;
        bool zeroLayoutsDuringSpring = false;
        string? detail = null;

        RunOnSta(() =>
        {
            TaoMotion.SetMotionOverrideForTests(null);
            try
            {
                TaoMotion.SetAppMotionLevel("off");
                var host = new Border { Width = 80, Height = 40 };
                double applied = -1.0;
                bool done = false;
                TaoMotion.SpringTo(host, "tier0-snap", TaoMotion.SpringLift, 0.0, 42.0, v => applied = v, () => done = true);
                tier0Snaps = Math.Abs(applied - 42.0) < 1e-6 && done && TaoSpringDriver.ActiveTrackCount == 0;

                TaoMotion.SetAppMotionLevel("full");
                var canvas = new Canvas { Width = 400, Height = 300 };
                var card = new Border { Width = 100, Height = 80 };
                Canvas.SetLeft(card, 20);
                Canvas.SetTop(card, 20);
                canvas.Children.Add(card);
                canvas.Measure(new System.Windows.Size(400, 300));
                canvas.Arrange(new Rect(0, 0, 400, 300));
                canvas.UpdateLayout();

                var rig = TaoMotion.EnsureTransformRig(card);
                canvas.UpdateLayout();
                int layoutCount = 0;
                EventHandler onLayout = (_, _) => layoutCount++;
                card.LayoutUpdated += onLayout;
                try
                {
                    TaoMotion.SpringTo(card, "layout-zero", TaoMotion.SpringPageSlide, 48.0, 0.0, x => rig.Translate.X = x);
                    for (int i = 0; i < 200 && TaoSpringDriver.ActiveTrackCount > 0; i++)
                        TaoSpringDriver.StepForTests(0.016);
                    PumpDispatcher(TimeSpan.FromMilliseconds(20));
                }
                finally { card.LayoutUpdated -= onLayout; }

                zeroLayoutsDuringSpring = layoutCount == 0 && Math.Abs(rig.Translate.X) < 1e-4;
                detail = $"tier0={tier0Snaps}, layouts={layoutCount}, finalX={rig.Translate.X:F4}";
            }
            finally
            {
                TaoMotion.SetAppMotionLevel("auto");
                TaoMotion.SetMotionOverrideForTests(null);
            }
        });

        check("MotionKernel: Tier 0 (off) snaps SpringTo immediately without driver tracks", tier0Snaps, detail);
        check("MotionKernel: LayoutUpdated fires 0 times during transform spring", zeroLayoutsDuringSpring, detail);
    }

    private static void RunWindowExitChecks(Action<string, bool, string?> check)
    {
        bool doubleCloseIgnored = false;
        bool immediateBypassWorks = false;
        bool shutdownBypassWorks = false;
        string? detail = null;

        RunOnSta(() =>
        {
            TaoMotion.SetMotionOverrideForTests(true);
            try
            {
                var surface1 = new Border { Width = 40, Height = 40 };
                var win1 = CreateHiddenTestWindow(surface1);
                bool closed1 = false;
                win1.Closed += (_, _) => closed1 = true;
                TaoMotion.EnableWindowExit(win1, surface1);
                win1.Show();
                PumpDispatcher(TimeSpan.FromMilliseconds(30));

                win1.Close();
                bool firstCanceled = !closed1 && !win1.IsHitTestVisible;
                win1.Close();
                bool secondIgnored = !closed1 && !win1.IsHitTestVisible;
                PumpDispatcher(TimeSpan.FromMilliseconds(260));
                doubleCloseIgnored = firstCanceled && secondIgnored && closed1;

                var surface2 = new Border { Width = 40, Height = 40 };
                var win2 = CreateHiddenTestWindow(surface2);
                bool closed2 = false;
                win2.Closed += (_, _) => closed2 = true;
                TaoMotion.EnableWindowExit(win2, surface2);
                win2.Show();
                PumpDispatcher(TimeSpan.FromMilliseconds(30));
                TaoMotion.CloseWindowImmediate(win2);
                immediateBypassWorks = closed2;

                detail = $"first={firstCanceled}, second={secondIgnored}, closed1={closed1}, immediate={immediateBypassWorks}";
            }
            finally { TaoMotion.SetMotionOverrideForTests(null); }
        });

        RunOnSta(() =>
        {
            TaoMotion.SetMotionOverrideForTests(true);
            try
            {
                var surface = new Border { Width = 40, Height = 40 };
                var win = CreateHiddenTestWindow(surface);
                bool closingFired = false;
                bool closingCanceled = false;
                win.Closing += (_, e) => { closingFired = true; if (e.Cancel) closingCanceled = true; };
                TaoMotion.EnableWindowExit(win, surface);
                win.Show();
                PumpDispatcher(TimeSpan.FromMilliseconds(25));

                Dispatcher.CurrentDispatcher.ShutdownStarted += (_, _) =>
                {
                    win.Close();
                    shutdownBypassWorks = closingFired && !closingCanceled;
                };
                Dispatcher.CurrentDispatcher.BeginInvokeShutdown(DispatcherPriority.Send);
                PumpDispatcher(TimeSpan.FromMilliseconds(50));
            }
            finally { TaoMotion.SetMotionOverrideForTests(null); }
        }, shutdownDispatcher: true);

        check("MotionKernel: EnableWindowExit ignores double Close() and closes after exit completes", doubleCloseIgnored, detail);
        check("MotionKernel: EnableWindowExit bypasses animation on CloseWindowImmediate & dispatcher shutdown",
            immediateBypassWorks && shutdownBypassWorks,
            $"immediate={immediateBypassWorks}, shutdown={shutdownBypassWorks}");
    }

    private static void RunDockLaunchFeedbackChecks(Action<string, bool, string?> check)
    {
        bool survivesRebuild = false;
        bool resolvesOnMatch = false;
        bool timesOutCleanly = false;
        string? detail = null;

        RunOnSta(() =>
        {
            TaoMotion.SetMotionOverrideForTests(false);
            var dock = (DockWindow)RuntimeHelpers.GetUninitializedObject(typeof(DockWindow));
            var flags = BindingFlags.Instance | BindingFlags.NonPublic;
            Type dockType = typeof(DockWindow);
            Type slotType = dockType.GetNestedType("DockSlot", BindingFlags.NonPublic)!;
            Type pendingType = dockType.GetNestedType("PendingLaunch", BindingFlags.NonPublic)!;

            var slotsList = (System.Collections.IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(slotType))!;
            var pendingDict = (System.Collections.IDictionary)Activator.CreateInstance(
                typeof(Dictionary<,>).MakeGenericType(typeof(string), pendingType), StringComparer.Ordinal)!;

            dockType.GetField("_slots", flags)!.SetValue(dock, slotsList);
            dockType.GetField("_pendingLaunches", flags)!.SetValue(dock, pendingDict);
            dockType.GetField("_services", flags)!.SetValue(dock, MinimalDockServicesProxy.Create());

            MethodInfo notePending = dockType.GetMethod("NotePendingLaunch", flags)!;
            MethodInfo reattach = dockType.GetMethod("ReattachPendingDots", flags)!;
            MethodInfo resolve = dockType.GetMethod("ResolvePendingLaunches", flags)!;
            MethodInfo onTimeout = dockType.GetMethod("OnPendingLaunchTimeout", flags)!;
            MethodInfo dispose = dockType.GetMethod("DisposePendingLaunches", flags)!;

            try
            {
                const string exePath = @"C:\Windows\System32\notepad.exe";
                object slot1 = CreateSlot(slotType, "pin:notepad", exePath);
                slotsList.Add(slot1);
                notePending.Invoke(dock, new[] { slot1 });

                slotsList.Clear();
                object slot2 = CreateSlot(slotType, "pin:notepad", exePath);
                slotsList.Add(slot2);
                reattach.Invoke(dock, null);
                survivesRebuild = pendingDict.Count == 1 && slotType.GetProperty("IndicatorDot")!.GetValue(slot2) is Border;

                var running = new List<WindowItem> { new() { ExecutablePath = exePath, ProcessName = "notepad", IsActive = true } };
                resolve.Invoke(dock, new object[] { running });
                resolvesOnMatch = pendingDict.Count == 0;

                object slotTimeout = CreateSlot(slotType, "pin:timeout", @"C:\Apps\SlowApp.exe");
                slotsList.Add(slotTimeout);
                notePending.Invoke(dock, new[] { slotTimeout });
                onTimeout.Invoke(dock, new[] { pendingDict["pin:timeout"]! });
                timesOutCleanly = pendingDict.Count == 0 && slotType.GetProperty("IndicatorDot")!.GetValue(slotTimeout) == null;

                detail = $"rebuild={survivesRebuild}, resolve={resolvesOnMatch}, timeout={timesOutCleanly}";
            }
            finally
            {
                dispose.Invoke(dock, null);
                TaoMotion.SetMotionOverrideForTests(null);
            }
        });

        check("MotionKernel: F9 pending launch survives Dock rebuild, resolves on window match, and clears on timeout",
            survivesRebuild && resolvesOnMatch && timesOutCleanly, detail);
    }

    private static void RunDockTimeoutFadeRebuildCheck(Action<string, bool, string?> check)
    {
        bool noDuplicateDot = false;
        bool removedBeforeFade = false;
        bool noOrphanAfterRebuild = false;
        bool oldDotClearedAfterFade = false;
        string? detail = null;

        RunOnSta(() =>
        {
            TaoMotion.SetMotionOverrideForTests(true);
            var dock = (DockWindow)RuntimeHelpers.GetUninitializedObject(typeof(DockWindow));
            var flags = BindingFlags.Instance | BindingFlags.NonPublic;
            Type dockType = typeof(DockWindow);
            Type slotType = dockType.GetNestedType("DockSlot", BindingFlags.NonPublic)!;
            Type pendingType = dockType.GetNestedType("PendingLaunch", BindingFlags.NonPublic)!;

            var slotsList = (System.Collections.IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(slotType))!;
            var pendingDict = (System.Collections.IDictionary)Activator.CreateInstance(
                typeof(Dictionary<,>).MakeGenericType(typeof(string), pendingType), StringComparer.Ordinal)!;

            dockType.GetField("_slots", flags)!.SetValue(dock, slotsList);
            dockType.GetField("_pendingLaunches", flags)!.SetValue(dock, pendingDict);
            dockType.GetField("_services", flags)!.SetValue(dock, MinimalDockServicesProxy.Create());

            MethodInfo notePending = dockType.GetMethod("NotePendingLaunch", flags)!;
            MethodInfo attachDot = dockType.GetMethod("AttachPendingDot", flags)!;
            MethodInfo reattach = dockType.GetMethod("ReattachPendingDots", flags)!;
            MethodInfo onTimeout = dockType.GetMethod("OnPendingLaunchTimeout", flags)!;
            MethodInfo dispose = dockType.GetMethod("DisposePendingLaunches", flags)!;

            try
            {
                const string key = "pin:fade-rebuild";
                const string exePath = @"C:\Apps\FadeRebuild.exe";
                object slot1 = CreateSlot(slotType, key, exePath);
                slotsList.Add(slot1);
                notePending.Invoke(dock, new[] { slot1 });
                attachDot.Invoke(dock, new[] { slot1 });
                var container1 = (Grid)slotType.GetProperty("Container")!.GetValue(slot1)!;
                noDuplicateDot = container1.Children.Count == 1;

                onTimeout.Invoke(dock, new[] { pendingDict[key]! });
                removedBeforeFade = pendingDict.Count == 0;

                // Simulate RebuildDockItems() mid-fade (during the 190ms fade window)
                slotsList.Clear();
                object slot2 = CreateSlot(slotType, key, exePath);
                slotsList.Add(slot2);
                reattach.Invoke(dock, null);
                var container2 = (Grid)slotType.GetProperty("Container")!.GetValue(slot2)!;
                noOrphanAfterRebuild = slotType.GetProperty("IndicatorDot")!.GetValue(slot2) == null && container2.Children.Count == 0;

                PumpDispatcher(TimeSpan.FromMilliseconds(260));
                oldDotClearedAfterFade = slotType.GetProperty("IndicatorDot")!.GetValue(slot1) == null
                    && container1.Children.Count == 0
                    && slotType.GetProperty("IndicatorDot")!.GetValue(slot2) == null
                    && container2.Children.Count == 0;

                detail = $"noDup={noDuplicateDot}, removedBeforeFade={removedBeforeFade}, noOrphan={noOrphanAfterRebuild}, cleared={oldDotClearedAfterFade}";
            }
            finally
            {
                dispose.Invoke(dock, null);
                TaoMotion.SetMotionOverrideForTests(null);
            }
        });

        check("MotionKernel: F9 timeout fade + Dock rebuild does not leave orphaned pulsing dot",
            noDuplicateDot && removedBeforeFade && noOrphanAfterRebuild && oldDotClearedAfterFade, detail);
    }

    private static void RunDockPreviewReentryCheck(Action<string, bool, string?> check)
    {
        bool timerArmedOnHide = false;
        bool canceledOnReentry = false;
        bool staysVisiblePastStaleTimer = false;
        string? detail = null;

        RunOnSta(() =>
        {
            TaoMotion.SetMotionOverrideForTests(true);
            DockPreviewWindow? preview = null;
            try
            {
                preview = new DockPreviewWindow(headlessForTest: true);
                var flags = BindingFlags.Instance | BindingFlags.NonPublic;
                FieldInfo hideTimerField = typeof(DockPreviewWindow).GetField("_hideTimer", flags)!;
                FieldInfo contentHidingField = typeof(DockPreviewWindow).GetField("_contentHiding", flags)!;

                var windows = new List<WindowItem>
                {
                    new() { Hwnd = 0, Title = "Preview Test", ProcessName = "test" }
                };
                var iconRect = new Rect(-23500, -23000, 48, 48);
                var workArea = new Rect(-24000, -24000, 1920, 1080);

                preview.ShowForSlot("slot-a", windows, iconRect, workArea);
                PumpDispatcher(TimeSpan.FromMilliseconds(25));

                preview.HidePreview();
                var armedTimer = hideTimerField.GetValue(preview) as DispatcherTimer;
                timerArmedOnHide = armedTimer is { IsEnabled: true } && contentHidingField.GetValue(preview) is true;

                PumpDispatcher(TimeSpan.FromMilliseconds(20));
                preview.ShowForSlot("slot-a", windows, iconRect, workArea);
                canceledOnReentry = hideTimerField.GetValue(preview) == null
                    && contentHidingField.GetValue(preview) is false
                    && preview.IsVisible
                    && Math.Abs(preview.CardsPanel.Opacity - 1.0) < 1e-6;

                PumpDispatcher(TimeSpan.FromMilliseconds(140));
                staysVisiblePastStaleTimer = preview.IsVisible && Math.Abs(preview.CardsPanel.Opacity - 1.0) < 1e-6;
                detail = $"armed={timerArmedOnHide}, canceled={canceledOnReentry}, visible={preview.IsVisible}, opacity={preview.CardsPanel.Opacity:F2}";
            }
            finally
            {
                try { preview?.Close(); } catch { }
                TaoMotion.SetMotionOverrideForTests(null);
            }
        });

        check("MotionKernel: DockPreviewWindow quick re-entry cancels _hideTimer and restores CardsPanel.Opacity = 1.0",
            timerArmedOnHide && canceledOnReentry && staysVisiblePastStaleTimer, detail);
    }

    private static void RunMotionOffSnapsActiveTracksCheck(Action<string, bool, string?> check)
    {
        bool activeBeforeOff = false;
        bool snappedToZeroAfterOff = false;
        bool shimmerCollapsedOnOff = false;
        string? detail = null;

        RunOnSta(() =>
        {
            TaoMotion.SetMotionOverrideForTests(null);
            try
            {
                TaoMotion.SetAppMotionLevel("full");
                var host1 = new Border();
                var host2 = new Border();
                double val1 = 0.0;
                double val2 = 10.0;
                bool done1 = false;
                bool done2 = false;

                TaoMotion.SpringTo(host1, "snap-all-1", TaoMotion.SpringLift, 0.0, 100.0, v => val1 = v, () => done1 = true);
                TaoMotion.SpringTo(host2, "snap-all-2", TaoMotion.SpringPageSlide, 10.0, 50.0, v => val2 = v, () => done2 = true);
                TaoSpringDriver.StepForTests(0.016);
                activeBeforeOff = TaoSpringDriver.ActiveTrackCount >= 2 && val1 < 100.0 && val2 < 50.0 && !done1 && !done2;

                var shimmer = new MaterializeShimmerControl { Width = 200, Height = 120, Visibility = Visibility.Visible };
                shimmer.Start();
                FieldInfo sheenField = typeof(MaterializeShimmerControl).GetField("_sheenBand", BindingFlags.Instance | BindingFlags.NonPublic)!;

                TaoMotion.SetAppMotionLevel("off");
                bool hooked = ReadDriverHookedFlag();
                snappedToZeroAfterOff = TaoSpringDriver.ActiveTrackCount == 0
                    && !hooked
                    && done1 && done2
                    && Math.Abs(val1 - 100.0) < 1e-6
                    && Math.Abs(val2 - 50.0) < 1e-6;

                var sheenBand = (Border)sheenField.GetValue(shimmer)!;
                shimmerCollapsedOnOff = sheenBand.Visibility == Visibility.Collapsed;
                shimmer.Stop();

                detail = $"before={activeBeforeOff}, active={TaoSpringDriver.ActiveTrackCount}, hooked={hooked}, v1={val1:F1}, v2={val2:F1}, sheen={sheenBand.Visibility}";
            }
            finally
            {
                TaoMotion.SetAppMotionLevel("auto");
                TaoMotion.SetMotionOverrideForTests(null);
            }
        });

        check("MotionKernel: SetAppMotionLevel(\"off\") snaps active TaoSpringDriver tracks to 0 and halts shimmer",
            activeBeforeOff && snappedToZeroAfterOff && shimmerCollapsedOnOff, detail);
    }

    private static void RunSpringSoftAbsenceCheck(Action<string, bool, string?> check)
    {
        string? repoRoot = FindRepoRoot();
        if (repoRoot == null)
        {
            check("MotionKernel: 0 SpringSoft references outside TaoMotion.cs declaration", false, "repo root not found");
            return;
        }

        string srcRoot = Path.Combine(repoRoot, "src", "TaoView");
        var offenders = new List<string>();
        foreach (string file in Directory.EnumerateFiles(srcRoot, "*.*", SearchOption.AllDirectories))
        {
            if (!file.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) && !file.EndsWith(".xaml", StringComparison.OrdinalIgnoreCase)) continue;
            string rel = Path.GetRelativePath(srcRoot, file).Replace('\\', '/');
            if (rel.StartsWith("bin/", StringComparison.OrdinalIgnoreCase) || rel.StartsWith("obj/", StringComparison.OrdinalIgnoreCase)) continue;

            string[] lines = File.ReadAllLines(file);
            for (int i = 0; i < lines.Length; i++)
            {
                string line = lines[i];
                if (!line.Contains("SpringSoft", StringComparison.Ordinal)) continue;
                bool isDecl = rel.Equals("Controls/Motion/TaoMotion.cs", StringComparison.OrdinalIgnoreCase)
                    && (line.Contains("FrozenSpringSoft", StringComparison.Ordinal) || line.TrimStart().StartsWith("//", StringComparison.Ordinal));
                if (!isDecl) offenders.Add($"{rel}:{i + 1}");
            }
        }

        check("MotionKernel: 0 SpringSoft references outside TaoMotion.cs declaration",
            offenders.Count == 0, offenders.Count == 0 ? null : string.Join(", ", offenders));
    }

    private static void RunDockBounceAndFisheyeChecks(Action<string, bool, string?> check)
    {
        double hop1 = DockWindow.EvaluateLaunchBounceOffsetY(0.17);
        double hop2 = DockWindow.EvaluateLaunchBounceOffsetY(0.46);
        double settled = DockWindow.EvaluateLaunchBounceOffsetY(0.60);
        bool bounceOk = hop1 < -1.0 && hop2 < -0.5 && Math.Abs(settled) < 1e-6;

        double dCenter = DockWindow.FisheyeDisplacementKernel(0.0, 140.0);
        double x0 = DockWindow.FisheyeMapX(180.0, 234.0, 1.0, 0.30, 137.8);
        double x1 = DockWindow.FisheyeMapX(236.0, 234.0, 1.0, 0.30, 137.8);
        double x2 = DockWindow.FisheyeMapX(292.0, 234.0, 1.0, 0.30, 137.8);
        bool fisheyeOk = Math.Abs(dCenter) < 1e-6 && x0 < x1 && x1 < x2;

        check("MotionKernel: Dock launch bounce & analytical fisheye invariants hold",
            bounceOk && fisheyeOk, $"hop1={hop1:F2}, hop2={hop2:F2}, settled={settled:F2}");
    }

    private static object CreateSlot(Type slotType, string slotKey, string exePath)
    {
        object slot = Activator.CreateInstance(slotType)!;
        slotType.GetProperty("SlotKey")!.SetValue(slot, slotKey);
        slotType.GetProperty("Container")!.SetValue(slot, new Grid());
        slotType.GetProperty("IconTile")!.SetValue(slot, new Border());
        slotType.GetProperty("Scale")!.SetValue(slot, new ScaleTransform(1.0, 1.0));
        slotType.GetProperty("Translate")!.SetValue(slot, new TranslateTransform(0.0, 0.0));
        slotType.GetProperty("PinnedItem")!.SetValue(slot, new PinnedAppItem { Name = "Test", ExecutablePath = exePath });
        return slot;
    }

    private static Window CreateHiddenTestWindow(UIElement content) => new()
    {
        Width = 40, Height = 40, Left = -24000, Top = -24000,
        WindowStyle = WindowStyle.None, AllowsTransparency = true,
        Background = System.Windows.Media.Brushes.Transparent,
        ShowInTaskbar = false, ShowActivated = false, Content = content
    };

    private static bool ReadDriverHookedFlag() =>
        typeof(TaoSpringDriver).GetField("_hooked", BindingFlags.Static | BindingFlags.NonPublic)?.GetValue(null) is true;

    private static void PumpDispatcher(TimeSpan duration)
    {
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = duration };
        timer.Tick += (_, _) => { timer.Stop(); frame.Continue = false; };
        timer.Start();
        Dispatcher.PushFrame(frame);
    }

    private static void RunOnSta(Action body, bool shutdownDispatcher = false)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try { body(); }
            catch (Exception ex) { failure = ex; }
            finally { if (shutdownDispatcher) Dispatcher.CurrentDispatcher.InvokeShutdown(); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join(12000);
        if (failure != null)
            throw new InvalidOperationException("STA motion check failed: " + failure.Message, failure);
    }

    private static string? FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "TaoView.sln"))) return dir.FullName;
            dir = dir.Parent;
        }
        return null;
    }

    private sealed class MinimalConfigStub : IConfigService
    {
        public TaoViewConfig Current { get; } = DefaultConfigFactory.CreateDefault();
        public string DataDirectory => Path.GetTempPath();
        public string BackupFilePath => Path.Combine(DataDirectory, "backup.json");
        public event Action<TaoViewConfig>? ConfigChanged { add { } remove { } }
        public void Update(Action<TaoViewConfig> mutate) => mutate(Current);
        public void ResetToDefaults() { }
        public string LoadQuickNotes() => string.Empty;
        public void SaveQuickNotes(string content) { }
    }

    public class MinimalDockServicesProxy : DispatchProxy
    {
        private readonly IConfigService _config = new MinimalConfigStub();
        public static ITaoViewServices Create() => Create<ITaoViewServices, MinimalDockServicesProxy>();
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) =>
            targetMethod?.Name == "get_Config" ? _config : null;
    }
}

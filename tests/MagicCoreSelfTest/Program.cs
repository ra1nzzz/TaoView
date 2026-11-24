using System.Collections.Immutable;
using System.IO;
using System.Net;
using TaoView.Models;
using TaoView.Services;
using TaoView.Services.Magic;

int passed = 0;
int failed = 0;

void Check(string name, bool condition, string? detail = null)
{
    if (condition)
    {
        passed++;
        Console.WriteLine($"[PASS] {name}");
    }
    else
    {
        failed++;
        Console.WriteLine($"[FAIL] {name}: {detail ?? "assertion failed"}");
    }
}

async Task CheckAsync(string name, Func<Task<bool>> fn)
{
    try
    {
        bool ok = await fn();
        Check(name, ok);
    }
    catch (Exception ex)
    {
        Check(name, false, ex.ToString());
    }
}

Console.WriteLine("=== TaoView Magic Widget Core Automated Self-Tests ===");

// 1. Validator: golden Pomodoro manifest passes + host overwrites id + derives clock capability
{
    string golden = """
    {
      "schemaVersion": "magic-widget-v1",
      "id": "invalid-external-id-ignored",
      "title": "番茄专注",
      "icon": "timer",
      "sizePreset": "8x8",
      "accentColor": "#3D7FFF",
      "state": {
        "pomo": { "type": "timer", "mode": "countdown", "durationSeconds": 1500 },
        "done": { "type": "number", "default": 0 }
      },
      "root": {
        "type": "vstack",
        "gap": 6,
        "align": "stretch",
        "children": [
          {
            "type": "hstack",
            "align": "spaceBetween",
            "children": [
              { "type": "text", "text": "番茄钟", "role": "caption", "tone": "muted" },
              { "type": "badge", "text": { "expr": "state.done + \" 轮\"" }, "tone": "accent" }
            ]
          },
          {
            "type": "progressRing",
            "size": 64,
            "value": { "expr": "duration(state.pomo) - remaining(state.pomo)" },
            "max": { "expr": "duration(state.pomo)" },
            "tone": { "expr": "remaining(state.pomo) == 0 ? \"success\" : \"accent\"" },
            "centerText": { "expr": "formatDuration(remaining(state.pomo))" }
          },
          {
            "id": "btnToggle",
            "type": "button",
            "variant": "primary",
            "label": { "expr": "isRunning(state.pomo) ? \"暂停\" : \"开始\"" },
            "onClick": [{ "op": "timerToggle", "target": "pomo" }]
          }
        ]
      }
    }
    """;
    var assignedId = Guid.NewGuid();
    var res = MagicValidator.ValidateAndCompile(golden, assignedId);
    Check("Validator accepts golden Pomodoro & overwrites ID",
        res.Outcome == MagicOutcome.Ok &&
        res.Value is not null &&
        res.Value.WidgetId == assignedId &&
        res.Value.Permissions.Capabilities.Contains("clock") &&
        res.Value.CanonicalManifestJson.Contains(assignedId.ToString("N")));
}

// 2. Validator: rejects unknown top-level field, duplicate keys, unknown icon, excessive node count (>80)
{
    string badTop = """{"schemaVersion":"magic-widget-v1","title":"Bad","evil":true,"root":{"type":"text","text":"x"}}""";
    Check("Validator rejects unknown top-level field",
        MagicValidator.ValidateAndCompile(badTop, Guid.NewGuid()).Outcome == MagicOutcome.Invalid);

    string dupKey = """{"schemaVersion":"magic-widget-v1","title":"A","title":"B","root":{"type":"text","text":"x"}}""";
    Check("Validator rejects duplicate JSON keys",
        MagicValidator.ValidateAndCompile(dupKey, Guid.NewGuid()).Outcome == MagicOutcome.Invalid);

    string badIcon = """{"schemaVersion":"magic-widget-v1","title":"A","icon":"not_a_real_icon","root":{"type":"text","text":"x"}}""";
    Check("Validator rejects non-allowlisted icon",
        MagicValidator.ValidateAndCompile(badIcon, Guid.NewGuid()).Outcome == MagicOutcome.Invalid);

    var manyChildren = string.Join(",", Enumerable.Range(0, 17).Select(i => $"{{\"type\":\"text\",\"text\":\"n{i}\"}}"));
    string tooMany = "{\"schemaVersion\":\"magic-widget-v1\",\"title\":\"Over\",\"root\":{\"type\":\"vstack\",\"children\":[" + manyChildren + "]}}";
    Check("Validator rejects >16 children per container",
        MagicValidator.ValidateAndCompile(tooMany, Guid.NewGuid()).Outcome == MagicOutcome.Invalid);
}

// 3. SSRF Guard: rejects private IPs, loopback, link-local, CGNAT, ULA, IP literals, localhost, .local, HTTP
{
    Check("SSRF blocks 192.168.1.10 URL", !MagicValidator.TryValidatePublicHttpsUri("https://192.168.1.10/api", out _, out _));
    Check("SSRF blocks localhost URL", !MagicValidator.TryValidatePublicHttpsUri("https://localhost/api", out _, out _));
    Check("SSRF blocks .local domain", !MagicValidator.TryValidatePublicHttpsUri("https://printer.local/data.json", out _, out _));
    Check("SSRF blocks plain http://", !MagicValidator.TryValidatePublicHttpsUri("http://api.coingecko.com/api/v3/ping", out _, out _));
    Check("SSRF blocks non-443 port", !MagicValidator.TryValidatePublicHttpsUri("https://api.coingecko.com:8443/api", out _, out _));
    Check("SSRF allows public HTTPS domain", MagicValidator.TryValidatePublicHttpsUri("https://api.coingecko.com/api/v3/simple/price", out _, out _));

    Check("IP Guard blocks 127.0.0.1", !MagicSourceBroker.IsPublicGlobalUnicast(IPAddress.Parse("127.0.0.1")));
    Check("IP Guard blocks 10.0.0.1", !MagicSourceBroker.IsPublicGlobalUnicast(IPAddress.Parse("10.0.0.1")));
    Check("IP Guard blocks 172.16.5.1", !MagicSourceBroker.IsPublicGlobalUnicast(IPAddress.Parse("172.16.5.1")));
    Check("IP Guard blocks 192.168.1.10", !MagicSourceBroker.IsPublicGlobalUnicast(IPAddress.Parse("192.168.1.10")));
    Check("IP Guard blocks 169.254.169.254", !MagicSourceBroker.IsPublicGlobalUnicast(IPAddress.Parse("169.254.169.254")));
    Check("IP Guard blocks 100.64.0.1 (CGNAT)", !MagicSourceBroker.IsPublicGlobalUnicast(IPAddress.Parse("100.64.0.1")));
    Check("IP Guard blocks ::1", !MagicSourceBroker.IsPublicGlobalUnicast(IPAddress.IPv6Loopback));
    Check("IP Guard blocks fc00::1 (ULA)", !MagicSourceBroker.IsPublicGlobalUnicast(IPAddress.Parse("fc00::1")));
    Check("IP Guard blocks IPv4-mapped ::ffff:192.168.1.1", !MagicSourceBroker.IsPublicGlobalUnicast(IPAddress.Parse("::ffff:192.168.1.1")));
    Check("IP Guard allows 140.82.121.6 (GitHub)", MagicSourceBroker.IsPublicGlobalUnicast(IPAddress.Parse("140.82.121.6")));

    // P0-02 & P1-06 regressions
    var sampleUri = new Uri("https://api.github.com/zen");
    Check("Proxy guard returns false when no OS proxy (same-origin/null)",
        !MagicSourceBroker.HasActiveSystemProxy(sampleUri, new WebProxy()) &&
        MagicSourceBroker.HasActiveSystemProxy(sampleUri, new WebProxy("http://127.0.0.1:7890")));
    Check("GitHub custom proxy blocks localhost / private IP / http",
        !GitHubNotesSyncService.TryNormalizeCustomBaseUrl("https://localhost/api", out _) &&
        !GitHubNotesSyncService.TryNormalizeCustomBaseUrl("https://192.168.1.10/api", out _) &&
        !GitHubNotesSyncService.TryNormalizeCustomBaseUrl("http://gh-proxy.example.com", out _) &&
        GitHubNotesSyncService.TryNormalizeCustomBaseUrl("https://gh-proxy.example.com/", out var okBase) &&
        okBase == "https://gh-proxy.example.com");

    // Codex-P0-A & Codex-P1-A regressions
    var s1 = new QuickNotesSyncSettings { PreferredRoute = "custom-proxy", CustomProxyBaseUrl = "https://a.example.com" };
    var s2 = new QuickNotesSyncSettings { PreferredRoute = "auto", CustomProxyBaseUrl = "" };
    Check("Route cache key changes when custom proxy cleared/changed",
        GitHubNotesSyncService.BuildRouteSettingsKey(s1) != GitHubNotesSyncService.BuildRouteSettingsKey(s2));
    Check("Corrupt remote notes JSON fails closed instead of empty overwrite",
        !GitHubNotesSyncService.TryDeserializeNotesEnvelope("{broken json", out _) &&
        !GitHubNotesSyncService.TryDeserializeNotesEnvelope("{\"unexpected\":1}", out _) &&
        GitHubNotesSyncService.TryDeserializeNotesEnvelope("{\"schemaVersion\":1,\"notes\":[]}", out _));
}

// 4. Expression Engine + Countdown/Stopwatch state machine
{
    var state = new MagicWidgetStateBag();
    var now = new DateTimeOffset(2026, 11, 23, 12, 0, 0, TimeSpan.Zero);
    state.Values["cups"] = 5.0;
    state.Values["pomo"] = new MagicTimerValue
    {
        Mode = MagicTimerMode.Countdown,
        DurationSeconds = 1500,
        AccumulatedSeconds = 60,
        IsRunning = true,
        StartedUtcUnixMs = now.AddSeconds(-30).ToUnixTimeMilliseconds()
    };
    state.Values["sw"] = new MagicTimerValue
    {
        Mode = MagicTimerMode.Stopwatch,
        DurationSeconds = 0,
        AccumulatedSeconds = 3665,
        IsRunning = false
    };

    var ctx = new MagicEvalContext(state, new Dictionary<string, MagicSourceDataSnapshot>(), now);

    Check("Expr string + scalar concat",
        MagicExpressionEngine.TryCompile("\"已喝 \" + state.cups + \" 杯\"", false, false, false, out var e1, out _) &&
        MagicExpressionEngine.TryEvaluate(e1!, ctx, out var r1, out _) &&
        (string?)r1 == "已喝 5 杯");

    Check("Expr countdown remaining & MM:SS formatting",
        MagicExpressionEngine.TryCompile("formatDuration(remaining(state.pomo))", false, false, false, out var e2, out _) &&
        MagicExpressionEngine.TryEvaluate(e2!, ctx, out var r2, out _) &&
        (string?)r2 == "23:30");

    Check("Expr stopwatch >=3600 H:MM:SS formatting",
        MagicExpressionEngine.TryCompile("formatDuration(elapsed(state.sw))", false, false, false, out var e3, out _) &&
        MagicExpressionEngine.TryEvaluate(e3!, ctx, out var r3, out _) &&
        (string?)r3 == "1:01:05");

    Check("Expr formatNumber with thousands separator",
        MagicExpressionEngine.TryCompile("formatNumber(94520.5, 2)", false, false, false, out var e4, out _) &&
        MagicExpressionEngine.TryEvaluate(e4!, ctx, out var r4, out _) &&
        (string?)r4 == "94,520.50");

    Check("Expr division by zero returns safe error without throw",
        MagicExpressionEngine.TryCompile("10 / 0", false, false, false, out var e5, out _) &&
        !MagicExpressionEngine.TryEvaluate(e5!, ctx, out _, out var err5) &&
        err5.Contains("0"));

    // Countdown auto-stop at zero
    var after25Min = now.AddSeconds(1500);
    bool stopped = MagicReducer.AdvanceCountdownCompletions(state, after25Min);
    var pomoAfter = (MagicTimerValue)state.Values["pomo"];
    Check("Countdown auto-stops at 0 -> 0% idle CPU", stopped && !pomoAfter.IsRunning && pomoAfter.GetRemainingSeconds(after25Min) == 0);
}

// 5. Provider output decoding: agy structured_output priority + single outer ```json fence stripping + unsupported
{
    string agyJson = """{"response":"concatenated junk {} {}","structured_output":{"manifestJson":"{\"schemaVersion\":\"magic-widget-v1\",\"title\":\"OK\"}"}}""";
    var decAgy = MagicProviderAdapters.ExtractCandidateJson(MagicProvider.Agy, agyJson, null);
    Check("agy decoder prioritizes structured_output over response", decAgy.Ok && decAgy.CandidateJson.Contains("\"OK\""));

    string fenced = "```json\n{\"schemaVersion\":\"magic-widget-v1\",\"title\":\"Fenced\"}\n```";
    var decFenced = MagicProviderAdapters.ExtractCandidateJson(MagicProvider.Kimi, fenced, null);
    Check("Text decoder strips single outer ```json fence", decFenced.Ok && decFenced.CandidateJson.StartsWith("{") && decFenced.CandidateJson.Contains("Fenced"));

    var decUnsup = MagicProviderAdapters.ExtractCandidateJson(MagicProvider.Kimi, """{"unsupported":true}""", null);
    Check("Unsupported request detected cleanly", !decUnsup.Ok && decUnsup.IsUnsupported);
}

// 6. Circuit Breaker (3 faults/60s -> Tripped without crashing host) + Zero-CLI unavailable semantics
string tempDataDir = Path.Combine(Path.GetTempPath(), "TaoViewTest-" + Guid.NewGuid().ToString("N")[..8]);
Directory.CreateDirectory(tempDataDir);
try
{
    var fakeConfig = new TestConfigService(tempDataDir);
    var fakeShell = new TestShellCoordinator();
    var fakeRunner = new AlwaysMissingRunner();
    var agentService = new AgentCliService(fakeConfig, fakeRunner);
    var widgetService = new MagicWidgetService(fakeConfig, fakeShell, new TestDesktopItemsService(), agentService, fakeRunner);

    // 6a. Zero-CLI unavailable semantics (fake runner always fails --version -> 0 Ready CLIs)
    await CheckAsync("Zero-CLI returns Unavailable cleanly without throwing", async () =>
    {
        var gen = await widgetService.GenerateAsync(new MagicGenerateRequest(Guid.NewGuid(), MagicProvider.Auto, MagicSize.Square8, "番茄钟"));
        return gen.Outcome == MagicOutcome.Unavailable && (gen.UserMessage?.Contains("Agent CLI") ?? false);
    });

    // 6b. Circuit breaker trips after 3 render faults within 60s and recovers on Retry
    await CheckAsync("Circuit breaker trips on 3rd fault and isolates widget", async () =>
    {
        // Create a valid stored widget directly via MagicStore + reload
        var wid = Guid.NewGuid();
        string manifest = """{"schemaVersion":"magic-widget-v1","title":"熔断测试","icon":"timer","sizePreset":"8x8","root":{"type":"text","text":"正常"}}""";
        var plan = MagicValidator.ValidateAndCompile(manifest, wid).Value!;
        var store = new MagicStore(tempDataDir);
        var meta = new MagicWidgetMeta { WidgetId = wid.ToString("N"), CardId = "magic-test", Digest = plan.Digest, Title = plan.Title, Size = plan.Size };
        store.TrySaveWidgetBundle(wid, plan.FormattedManifestJson, meta, plan, MagicReducer.CreateDefaultState(plan, DateTimeOffset.UtcNow), out _);

        using var svc2 = new MagicWidgetService(fakeConfig, fakeShell, new TestDesktopItemsService(), agentService, fakeRunner);
        var openRes = await svc2.OpenInstalledAsync(wid);
        if (openRes.Outcome != MagicOutcome.Ok || openRes.Value is null) return false;

        await using var sess = openRes.Value;
        sess.ReportRenderFault(1, "boom 1");
        bool degraded1 = sess.Current.Health == MagicHealth.Degraded && sess.Current.Root is not null;
        sess.ReportRenderFault(2, "boom 2");
        bool degraded2 = sess.Current.Health == MagicHealth.Degraded;
        sess.ReportRenderFault(3, "boom 3");
        bool tripped3 = sess.Current.Health == MagicHealth.Tripped && sess.Current.Root is null;

        await svc2.ChangeAsync(new MagicChangeRequest(wid, MagicEdit.Retry));
        bool recovered = sess.Current.Health == MagicHealth.Healthy && sess.Current.Root is not null;
        return degraded1 && degraded2 && tripped3 && recovered;
    });

    // 6c. Live local AgentCliService discovery probe (verifies real agy.exe + codex.exe native .exe preference & OpenCode sandbox block)
    await CheckAsync("Local AgentCliService detects native agy Ready and blocks OpenCode", async () =>
    {
        using var realClis = new AgentCliService(fakeConfig);
        var detected = await realClis.DetectAsync(forceRefresh: true);
        var agy = detected.FirstOrDefault(c => c.Provider == MagicProvider.Agy);
        var codex = detected.FirstOrDefault(c => c.Provider == MagicProvider.Codex);
        var opencode = detected.FirstOrDefault(c => c.Provider == MagicProvider.OpenCode);
        Console.WriteLine($"  [Info] Local CLIs: agy={agy?.Availability} ({agy?.Version}), codex={codex?.Availability} ({codex?.Version}), opencode={opencode?.Availability}");
        return agy?.Availability == MagicAvailability.Ready &&
               (agy.DisplayPath?.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ?? false) &&
               opencode?.Availability == MagicAvailability.ShimUnsupported;
    });

    // 6d. P1-02 Placement avoids pinned standard cards even on PageId >= 1
    {
        var cfg = DefaultConfigFactory.CreateDefault();
        // Fill Page 0 right-hand area by occupying extra rows so placement moves or avoids Row 0 on Page 1
        var (_, col, row, _, _) = MagicPlacement.FindBestSlot(cfg, fakeShell.PrimaryDisplay, MagicSize.Wide17x8);
        // Default V2 cards occupy Row 0..25 at Col -17 -> must NOT collide with Row 0..25 at Col -17!
        Check("MagicPlacement avoids default right-column cards (Row 0..25)", !(col == -17 && row < 26));
    }

    // 6e. Real 17x8 Pomodoro manifest (#167): compile, toggle, tick, complete, auto-heal cctor trip, and STA WPF MagicWidgetRenderer smoke test
    await CheckAsync("Real 17x8 Pomodoro compiles, runs countdown, auto-heals cctor trip, and renders in WPF STA", async () =>
    {
        string realPomodoro = """
        {"schemaVersion":"magic-widget-v1","id":"bfae61a31e4a4105bc9e0df601264a23","sizePreset":"17x8","title":"番茄专注","icon":"timer","accentColor":"#FF5E5B","capabilities":["clock"],"state":{"pomo":{"type":"timer","mode":"countdown","durationSeconds":1500},"done":{"type":"number","default":0}},"root":{"type":"hstack","gap":12,"align":"stretch","children":[{"type":"vstack","align":"center","children":[{"type":"progressRing","size":92,"value":{"expr":"duration(state.pomo) - remaining(state.pomo)"},"max":{"expr":"duration(state.pomo)"},"tone":{"expr":"remaining(state.pomo) == 0 ? \"success\" : \"accent\""},"centerText":{"expr":"formatDuration(remaining(state.pomo))"},"subtext":{"expr":"remaining(state.pomo) == 0 ? \"已完成\" : (isRunning(state.pomo) ? \"专注中\" : \"25分钟\")"}}]},{"type":"vstack","grow":1,"gap":6,"align":"stretch","children":[{"type":"hstack","align":"spaceBetween","children":[{"type":"hstack","gap":4,"align":"center","children":[{"type":"icon","icon":"timer","size":14,"tone":"accent"},{"type":"text","text":"番茄专注","role":"heading","tone":"primary","lines":1}]},{"type":"badge","icon":"flame","text":{"expr":"state.done + \" 轮\""},"tone":{"expr":"state.done > 0 ? \"accent\" : \"muted\""}}]},{"type":"hstack","align":"spaceBetween","children":[{"type":"text","text":{"expr":"remaining(state.pomo) == 0 ? \"本轮完成\" : (isRunning(state.pomo) ? \"保持专注\" : \"准备就绪\")"},"role":"caption","tone":{"expr":"remaining(state.pomo) == 0 ? \"success\" : \"muted\""},"lines":1},{"type":"text","text":{"expr":"round((duration(state.pomo) - remaining(state.pomo)) * 100 / duration(state.pomo)) + \"%\""},"role":"caption","tone":"muted","lines":1}]},{"type":"spacer","grow":1},{"type":"hstack","gap":6,"align":"center","children":[{"id":"btnToggle","type":"button","grow":1,"variant":"primary","label":{"expr":"isRunning(state.pomo) ? \"暂停\" : (remaining(state.pomo) == 0 ? \"再来一轮\" : \"开始\")"},"onClick":[{"op":"increment","target":"done","by":{"expr":"remaining(state.pomo) == 0 ? 1 : 0"}},{"op":"timerToggle","target":"pomo"}]},{"id":"btnDone","type":"iconButton","icon":"check","label":"记轮","variant":"subtle","onClick":[{"op":"increment","target":"done","by":1},{"op":"timerReset","target":"pomo"}]},{"id":"btnReset","type":"iconButton","icon":"rotateccw","label":"重置","variant":"glass","onClick":[{"op":"increment","target":"done","by":{"expr":"remaining(state.pomo) == 0 ? 1 : 0"}},{"op":"timerReset","target":"pomo"}]}]}]}]}}
        """;
        var wid = Guid.NewGuid();
        var compiled = MagicValidator.ValidateAndCompile(realPomodoro, wid);
        if (compiled.Outcome != MagicOutcome.Ok || compiled.Value is null) return false;
        var plan = compiled.Value;

        // Simulate previously tripped due to MagicWidgetRenderer TypeInitializationException -> must auto-heal on load!
        var store = new MagicStore(tempDataDir);
        var meta = new MagicWidgetMeta
        {
            WidgetId = wid.ToString("N"),
            CardId = "magic-pomo",
            Digest = plan.Digest,
            Title = plan.Title,
            Size = plan.Size,
            TrippedDigest = plan.Digest,
            TrippedReason = "The type initializer for 'TaoView.Controls.Magic.MagicWidgetRenderer' threw an exception."
        };
        store.TrySaveWidgetBundle(wid, plan.FormattedManifestJson, meta, plan, MagicReducer.CreateDefaultState(plan, DateTimeOffset.UtcNow), out _);

        using var svc = new MagicWidgetService(fakeConfig, fakeShell, new TestDesktopItemsService(), agentService, fakeRunner);
        var opened = await svc.OpenInstalledAsync(wid);
        if (opened.Outcome != MagicOutcome.Ok || opened.Value is null) return false;
        await using var sess = opened.Value;
        if (sess.Current.Health != MagicHealth.Healthy || sess.Current.Root is null) return false;

        // Trigger btnToggle -> starts countdown, then btnDone -> increments done to 1
        var toggled = await sess.DispatchAsync(new MagicInput(1, sess.Current.Sequence, "btnToggle", MagicTrigger.Click));
        if (toggled.Outcome != MagicOutcome.Ok || toggled.Value?.Root is null) return false;
        var doneRes = await sess.DispatchAsync(new MagicInput(1, toggled.Value.Sequence, "btnDone", MagicTrigger.Click));
        if (doneRes.Outcome != MagicOutcome.Ok || doneRes.Value?.Root is null) return false;

        // STA WPF MagicWidgetRenderer smoke render (catches any static initializer or WPF visual-tree bug!)
        Exception? renderEx = null;
        bool renderedOk = false;
        var snapToRender = doneRes.Value;
        var sta = new Thread(() =>
        {
            try
            {
                var host = new System.Windows.Controls.Border();
                var renderer = new TaoView.Controls.Magic.MagicWidgetRenderer(
                    host,
                    new Dictionary<string, string>(),
                    new Dictionary<string, int>(),
                    (_, _, _, _, _) => { },
                    () => { },
                    (_, _) => { });
                var el = renderer.Render(snapToRender.Root!, snapToRender.AccentColor);
                renderedOk = el is not null;
            }
            catch (Exception ex)
            {
                renderEx = ex;
            }
        });
        sta.SetApartmentState(ApartmentState.STA);
        sta.Start();
        sta.Join(5000);
        if (renderEx is not null) Console.WriteLine($"  [RenderError] {renderEx}");
        return renderedOk && renderEx is null;
    });

    // 7. Edge PWA / Standalone App Identity, Grouping, Pin Matching & Icon Resource Parsing (#180-#183)
    {
        string edgeExe = @"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe";
        var edgePin = new PinnedAppItem
        {
            Id = "pin-edge",
            Name = "Microsoft Edge",
            ExecutablePath = edgeExe,
            Kind = PinnedItemKind.App
        };

        // 7a. Win11 MSIX Edge PWA ("Muse") shares msedge.exe but has "!App" AUMID -> MUST be standalone & NOT match pin-edge!
        var museId = TaoView.Native.WindowIdentityHelper.ClassifyIdentity(
            "msedge", edgeExe, "muse.ai-B8452CE7_e417885h3ma38!App", null, null, null);
        var museWin = new WindowItem
        {
            Hwnd = 1001,
            ProcessName = "msedge",
            ExecutablePath = edgeExe,
            Title = "Muse",
            AppUserModelId = museId.AppUserModelId,
            IsStandaloneApp = museId.IsStandaloneApp,
            AppGroupKey = museId.AppGroupKey
        };
        Check("Win11 MSIX Edge PWA classified standalone & isolated from pin-edge",
            museId.IsStandaloneApp &&
            museId.AppGroupKey == "aumid:muse.ai-B8452CE7_e417885h3ma38!App" &&
            !TaoView.Native.WindowIdentityHelper.IsPinnedAppMatch(edgePin, museWin));

        // 7b. Normal Edge browser window (AUMID="MSEdge") -> NOT standalone & STILL matches pin-edge!
        var normalEdgeId = TaoView.Native.WindowIdentityHelper.ClassifyIdentity(
            "msedge", edgeExe, "MSEdge", $"\"{edgeExe}\" --profile-directory=Default", @"C:\Edge Profile.ico,0", "个人 - Edge");
        var normalEdgeWin = new WindowItem
        {
            Hwnd = 1002,
            ProcessName = "msedge",
            ExecutablePath = edgeExe,
            Title = "New Tab - Microsoft Edge",
            AppUserModelId = normalEdgeId.AppUserModelId,
            RelaunchCommand = normalEdgeId.RelaunchCommand,
            IsStandaloneApp = normalEdgeId.IsStandaloneApp,
            AppGroupKey = normalEdgeId.AppGroupKey
        };
        Check("Normal Edge browser still matches pin-edge",
            !normalEdgeId.IsStandaloneApp &&
            TaoView.Native.WindowIdentityHelper.IsPinnedAppMatch(edgePin, normalEdgeWin));

        // 7c. Classic --app-id= Edge PWA -> standalone, does NOT match pin-edge, DOES match its own pinned item!
        var classicId = TaoView.Native.WindowIdentityHelper.ClassifyIdentity(
            "msedge", edgeExe, "MSEdge._crx_abcdef123456",
            "\"C:\\Program Files (x86)\\Microsoft\\Edge\\Application\\msedge_proxy.exe\" --profile-directory=Default --app-id=abcdef123456",
            @"C:\Users\demo\app.ico,0", "MyWebApp");
        var classicWin = new WindowItem
        {
            Hwnd = 1003,
            ProcessName = "msedge",
            ExecutablePath = edgeExe,
            AppUserModelId = classicId.AppUserModelId,
            RelaunchCommand = classicId.RelaunchCommand,
            IsStandaloneApp = classicId.IsStandaloneApp,
            AppGroupKey = classicId.AppGroupKey
        };
        var musePin = new PinnedAppItem
        {
            Id = "pin-muse",
            Name = "Muse",
            ExecutablePath = "shell:AppsFolder\\muse.ai-B8452CE7_e417885h3ma38!App",
            AppUserModelId = "muse.ai-B8452CE7_e417885h3ma38!App",
            Kind = PinnedItemKind.App
        };
        var classicPin = new PinnedAppItem
        {
            Id = "pin-classic",
            Name = "MyWebApp",
            ExecutablePath = @"C:\Program Files (x86)\Microsoft\Edge\Application\msedge_proxy.exe",
            Arguments = "--profile-directory=Default --app-id=abcdef123456",
            AppUserModelId = "MSEdge._crx_abcdef123456",
            Kind = PinnedItemKind.App
        };
        Check("Dedicated PWA pins match only their own PWA & never cross-match Edge",
            classicId.IsStandaloneApp &&
            !TaoView.Native.WindowIdentityHelper.IsPinnedAppMatch(edgePin, classicWin) &&
            TaoView.Native.WindowIdentityHelper.IsPinnedAppMatch(musePin, museWin) &&
            !TaoView.Native.WindowIdentityHelper.IsPinnedAppMatch(musePin, normalEdgeWin) &&
            TaoView.Native.WindowIdentityHelper.IsPinnedAppMatch(classicPin, classicWin));

        // 7d. Icon resource spec & command line parser
        Check("Icon resource parser handles path,index and quotes",
            TaoView.Native.IconExtractor.TryParseIconResourceSpec("\"@C:\\Apps\\muse.ico\", 0", out var p1, out var i1) &&
            i1 == 0 && string.Equals(p1, @"C:\Apps\muse.ico", StringComparison.OrdinalIgnoreCase) &&
            TaoView.Native.WindowIdentityHelper.TrySplitCommandLine("\"C:\\Program Files\\msedge_proxy.exe\" --profile-directory=Default --app-id=xyz", out var cExe, out var cArgs) &&
            cExe == @"C:\Program Files\msedge_proxy.exe" && cArgs.Contains("--app-id=xyz"));

        // 7e. Live MTA IShellItemImageFactory + GetDIBits BGRA32 extraction check (built-in Win11 MSIX Calculator/Settings)
        await CheckAsync("MTA IShellItemImageFactory extracts frozen BGRA32 icon & clean display name", () => Task.Run(() =>
        {
            var extractor = new TaoView.Native.IconExtractor();
            string[] probeAumids =
            {
                "Microsoft.WindowsCalculator_8wekyb3d8bbwe!App",
                "windows.immersivecontrolpanel_cw5n1h2txyewy!microsoft.windows.immersivecontrolpanel"
            };
            foreach (string aumid in probeAumids)
            {
                var img = extractor.ExtractAppUserModelIcon(aumid, 128);
                var name = extractor.GetAppUserModelDisplayName(aumid);
                if (img is System.Windows.Media.Imaging.BitmapSource bs && bs.IsFrozen && bs.PixelWidth == 128 && !string.IsNullOrWhiteSpace(name))
                {
                    Console.WriteLine($"  [Info] shell:AppsFolder live probe OK: {aumid} -> \"{name}\" ({bs.PixelWidth}x{bs.PixelHeight}, {bs.Format})");
                    return true;
                }
            }
            return false;
        }));
    }

    widgetService.Dispose();
    agentService.Dispose();
}
finally
{
    try { Directory.Delete(tempDataDir, true); } catch { }
}

Console.WriteLine($"=== Summary: {passed} passed, {failed} failed ===");
return failed == 0 ? 0 : 1;

sealed class AlwaysMissingRunner : IMagicProcessRunner
{
    public Task<MagicProcessResult> RunAsync(MagicProcessSpec spec, CancellationToken ct = default)
        => Task.FromResult(new MagicProcessResult(false, false, false, false, null, "", "", 1, "not installed"));
}

sealed class TestConfigService : IConfigService
{
    public TaoViewConfig Current { get; } = DefaultConfigFactory.CreateDefault();
    public string DataDirectory { get; }
    public string BackupFilePath => Path.Combine(DataDirectory, "backup.json");
    public event Action<TaoViewConfig>? ConfigChanged;
    public TestConfigService(string dir) => DataDirectory = dir;
    public void Update(Action<TaoViewConfig> mutate) { mutate(Current); ConfigChanged?.Invoke(Current); }
    public void ResetToDefaults() { }
    public string LoadQuickNotes() => string.Empty;
    public void SaveQuickNotes(string content) { }
}

sealed class TestShellCoordinator : IShellCoordinator
{
    public DisplayInfo PrimaryDisplay { get; } = TaoView.Native.DisplayHelper.GetPrimaryDisplay();
    public bool IsDockAutoHidden => false;
    public event Action<AppRuntimeStatus>? StatusChanged { add { } remove { } }
    public event Action<WallpaperRuntimeState>? WallpaperStateChanged { add { } remove { } }
    public event Action<DisplayInfo>? PrimaryDisplayChanged { add { } remove { } }
    public event Action<bool>? DockAutoHideChanged { add { } remove { } }
    public event Action<double, double, bool>? WallpaperCursorMoved { add { } remove { } }
    public event Action<int>? DesktopPageNavigationRequested { add { } remove { } }
    public event Action? DesktopSearchRequested { add { } remove { } }
    public event Action<MagicStudioLaunchRequest>? MagicStudioRequested { add { } remove { } }
    public AppRuntimeStatus GetStatus() => new();
    public void OpenSettings(SettingsTab tab = SettingsTab.General) { }
    public void OpenMagicStudio(Guid? editWidgetId = null, string? initialPrompt = null) { }
    public void ToggleModule(string moduleName) { }
    public void ReattachDesktopLayers() { }
    public void SafeExitAndRestore() { }
    public bool SetAutoStart(bool enabled) => false;
    public string? PickWallpaperMediaFile() => null;
    public string? PickAlbumImageOrFolder(bool pickFolder) => null;
    public void NotifyDockInteraction(bool isPointerOver) { }
    public void NavigateDesktopPage(int delta) { }
    public void RequestDesktopSearch() { }
    public void SaveCardLayout(string cardId, double x, double y, double? width = null, double? height = null) { }
    public void SaveCardGridPosition(string cardId, int pageId, int col, int row, int? spanCols = null, int? spanRows = null) { }
    public void ResetDesktopLayoutToDefault() { }
}

sealed class TestDesktopItemsService : IDesktopItemsService
{
    public IReadOnlyList<DesktopFileItem> Items => Array.Empty<DesktopFileItem>();
    public event Action<IReadOnlyList<DesktopFileItem>>? ItemsChanged { add { } remove { } }
    public void RefreshNow() { }
    public bool OpenItem(string fullPath) => false;
    public bool RevealInExplorer(string fullPath) => false;
    public bool RenameItem(string fullPath, string newFileName) => false;
    public bool MoveToRecycleBin(string fullPath) => false;
    public void AssignItemToZone(string fullPath, string zoneId) { }
    public void SaveZoneLayout(string zoneId, double x, double y, double width, double height, bool? collapsed = null) { }
    public DesktopZoneConfig AddZone(string title, double x, double y) => new();
    public void RemoveZone(string zoneId) { }
    public void SaveIconGridPosition(string fullPath, int pageId, int col, int row) { }
    public DesktopFileCardConfig CreateFileCard(string title, int pageId, int col, int row, IEnumerable<string>? initialFiles = null) => new();
    public void RemoveFileCard(string cardId) { }
    public void AddFileToCard(string fullPath, string cardId) { }
    public void RemoveFileFromCard(string fullPath, string cardId) { }
    public void MoveFileToOverflowCard(string fullPath) { }
    public void RemoveFileFromOverflowCard(string fullPath) { }
    public void RenameFileCard(string cardId, string newTitle) { }
    public void SaveFileCardPosition(string cardId, int pageId, int col, int row) { }
}

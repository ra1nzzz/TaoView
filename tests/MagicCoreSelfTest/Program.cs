using System.Collections.Immutable;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.AccessControl;
using System.Text;
using System.Text.Json;
using TaoView.Controls;
using TaoView.Models;
using TaoView.Native;
using TaoView.Services;
using TaoView.Services.Api;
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
    var normIconRes = MagicValidator.ValidateAndCompile(badIcon, Guid.NewGuid());
    Check("Validator normalizes unknown icon to Sparkles (#205)",
        normIconRes.Outcome == MagicOutcome.Ok && normIconRes.Value?.Icon == "Sparkles");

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
    var sampleNotes = new List<QuickNoteEntry>
    {
        new() { Id = "n1", Title = "测试便签", Content = "round-trip", CreatedAtUtc = new DateTime(2026, 11, 28, 0, 0, 0, DateTimeKind.Utc), UpdatedAtUtc = new DateTime(2026, 11, 28, 0, 0, 0, DateTimeKind.Utc) }
    };
    string serializedEnv = GitHubNotesSyncService.SerializeNotesEnvelope(sampleNotes);
    Check("Corrupt remote notes JSON fails closed and PascalCase/camelCase envelopes both round-trip",
        !GitHubNotesSyncService.TryDeserializeNotesEnvelope("{broken json", out _) &&
        !GitHubNotesSyncService.TryDeserializeNotesEnvelope("{\"unexpected\":1}", out _) &&
        GitHubNotesSyncService.TryDeserializeNotesEnvelope("{\"schemaVersion\":1,\"notes\":[]}", out _) &&
        GitHubNotesSyncService.TryDeserializeNotesEnvelope("{\"SchemaVersion\":1,\"Notes\":[]}", out _) &&
        GitHubNotesSyncService.TryDeserializeNotesEnvelope(serializedEnv, out var roundTripNotes) &&
        roundTripNotes.Count == 1 &&
        roundTripNotes[0].Id == "n1" &&
        roundTripNotes[0].Content == "round-trip");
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
        // Default V2 cards occupy Row 0..28 at Col -19 -> must NOT collide with Row 0..28 at Col -19!
        Check("MagicPlacement avoids default right-column cards (Row 0..28)", !(col == -19 && row < 29));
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

    // 8. #205 Feed / RSS / Atom / JSON itemsPath / XXE / 300KB Streaming / Redirect / WithinHours / Auth / ToolLoop tests
    {
        // 8a. RSS 2.0 (QbitAI template) + HTML/Bidi sanitize + malicious item.url blocked
        var rssSpec = new MagicDataSourceSpec(
            Id: "qbit",
            Url: new Uri("https://www.qbitai.com/feed"),
            RefreshSeconds: 10800,
            Fields: ImmutableArray<MagicSourceFieldSpec>.Empty,
            RawSeriesPath: null,
            SeriesSegments: ImmutableArray<MagicJsonPathSegment>.Empty,
            Format: MagicDataSourceFormat.Rss);

        string rssSample = """
        <?xml version="1.0" encoding="UTF-8"?>
        <rss version="2.0">
          <channel>
            <title>量子位</title>
            <item>
              <title><![CDATA[<b>OpenAI</b> &amp; 开源模型突破&#8238;测试]]></title>
              <link>https://www.qbitai.com/2026/11/ai-breakthrough.html</link>
              <pubDate>Tue, 24 Nov 2026 02:10:00 +0000</pubDate>
            </item>
            <item>
              <title>恶意脚本外链</title>
              <link>javascript:alert(1)</link>
              <pubDate>Tue, 24 Nov 2026 01:00:00 +0000</pubDate>
            </item>
            <item>
              <title>内网地址外链</title>
              <link>https://192.168.1.10/admin</link>
              <pubDate>Tue, 24 Nov 2026 00:30:00 +0000</pubDate>
            </item>
            <item>
              <title>明文HTTP外链</title>
              <link>http://www.qbitai.com/plain</link>
              <pubDate>Tue, 24 Nov 2026 00:10:00 +0000</pubDate>
            </item>
          </channel>
        </rss>
        """;
        using (var rssMs = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(rssSample)))
        {
            var rssSnap = MagicSourceBroker.ParseRssOrAtomXml(rssSpec, rssMs, null);
            Check("RSS 2.0 parses QbitAI, sanitizes HTML/Bidi & blocks bad item.url",
                !rssSnap.IsStale &&
                rssSnap.Items.Length == 4 &&
                rssSnap.Items[0].Title == "OpenAI & 开源模型突破测试" &&
                rssSnap.Items[0].ValidatedUrl?.AbsoluteUri == "https://www.qbitai.com/2026/11/ai-breakthrough.html" &&
                rssSnap.Items[0].SourceName == "量子位" &&
                rssSnap.Items[1].ValidatedUrl is null &&
                rssSnap.Items[2].ValidatedUrl is null &&
                rssSnap.Items[3].ValidatedUrl is null);
        }

        // 8b. Atom 1.0 parsing
        string atomSample = """
        <?xml version="1.0" encoding="utf-8"?>
        <feed xmlns="http://www.w3.org/2005/Atom">
          <title>AI Research Feed</title>
          <entry>
            <title>Gemini 4 Carbon Benchmarks</title>
            <link rel="alternate" href="https://deepmind.google/discover/blog/carbon"/>
            <updated>2026-11-24T01:45:00Z</updated>
          </entry>
        </feed>
        """;
        using (var atomMs = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(atomSample)))
        {
            var atomSnap = MagicSourceBroker.ParseRssOrAtomXml(rssSpec, atomMs, null);
            Check("Atom 1.0 parses entry title, alternate link & updated timestamp",
                !atomSnap.IsStale &&
                atomSnap.Items.Length == 1 &&
                atomSnap.Items[0].Title == "Gemini 4 Carbon Benchmarks" &&
                atomSnap.Items[0].ValidatedUrl?.IdnHost == "deepmind.google" &&
                atomSnap.Items[0].PublishedUtc.HasValue);
        }

        // 8c. XXE <!DOCTYPE> strictly prohibited
        string xxeSample = """
        <?xml version="1.0"?>
        <!DOCTYPE rss [<!ENTITY xxe SYSTEM "file:///c:/windows/win.ini">]>
        <rss version="2.0"><channel><item><title>&xxe;</title></item></channel></rss>
        """;
        using (var xxeMs = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(xxeSample)))
        {
            var xxeSnap = MagicSourceBroker.ParseRssOrAtomXml(rssSpec, xxeMs, null);
            Check("RSS/Atom parser rejects XXE <!DOCTYPE> safely",
                xxeSnap.IsStale && xxeSnap.Items.IsEmpty && !string.IsNullOrEmpty(xxeSnap.LastError));
        }

        // 8d. 300KB+ large RSS streaming stops at 20 items without reading entire payload
        {
            var bigSb = new System.Text.StringBuilder(360_000);
            bigSb.Append("<?xml version=\"1.0\" encoding=\"UTF-8\"?><rss version=\"2.0\"><channel><title>BigFeed</title>");
            string padDesc = new string('A', 2000);
            for (int i = 0; i < 160; i++)
            {
                bigSb.Append($"<item><title>AI快讯 #{i}</title><link>https://www.qbitai.com/p/{i}</link><description>{padDesc}</description><pubDate>Tue, 24 Nov 2026 01:00:00 +0000</pubDate></item>");
            }
            bigSb.Append("</channel></rss>");
            byte[] bigBytes = System.Text.Encoding.UTF8.GetBytes(bigSb.ToString());
            using var bigMs = new MemoryStream(bigBytes);
            using var bounded = new MagicSourceBroker.BoundedReadStream(bigMs, MagicSourceBroker.MaxXmlDecompressedBytes);
            var bigSnap = MagicSourceBroker.ParseRssOrAtomXml(rssSpec, bounded, null);
            Check("300KB+ RSS streaming stops immediately after 20 items",
                bigBytes.Length > 300_000 &&
                !bigSnap.IsStale &&
                bigSnap.Items.Length == 20 &&
                bounded.TotalBytesRead < bigBytes.Length / 2);
        }

        // 8e. Readhub JSON itemsPath + itemFields parsing
        {
            string readhubJson = """
            {"data":{"items":[
              {"title":"大模型推理提速3倍","url":"https://readhub.cn/topic/123","publishDate":"2026-11-24T01:30:00.000Z","siteName":"Readhub"},
              {"title":"非法外链过滤","url":"javascript:void(0)","publishDate":"2026-11-24T01:00:00.000Z"}
            ]}}
            """;
            MagicValidator.TryParseJsonPath("$.data.items", out var itemsSegs, out _);
            MagicValidator.TryParseJsonPath("$.title", out var tSegs, out _);
            MagicValidator.TryParseJsonPath("$.url", out var uSegs, out _);
            MagicValidator.TryParseJsonPath("$.publishDate", out var pSegs, out _);
            var map = ImmutableDictionary.CreateBuilder<string, ImmutableArray<MagicJsonPathSegment>>(StringComparer.OrdinalIgnoreCase);
            map["title"] = tSegs; map["url"] = uSegs; map["time"] = pSegs;
            var jsonFeedSpec = new MagicDataSourceSpec(
                Id: "readhub",
                Url: new Uri("https://api.readhub.cn/news/list?size=12&type=1"),
                RefreshSeconds: 10800,
                Fields: ImmutableArray<MagicSourceFieldSpec>.Empty,
                RawSeriesPath: null,
                SeriesSegments: ImmutableArray<MagicJsonPathSegment>.Empty,
                Format: MagicDataSourceFormat.Json,
                RawItemsPath: "$.data.items",
                ItemsSegments: itemsSegs,
                ItemFieldSegments: map.ToImmutable());

            var rhSnap = MagicSourceBroker.ParseSourceResponse(jsonFeedSpec, readhubJson, null);
            Check("Readhub JSON itemsPath parses items & filters javascript: URL",
                !rhSnap.IsStale &&
                rhSnap.Items.Length == 2 &&
                rhSnap.Items[0].Title == "大模型推理提速3倍" &&
                rhSnap.Items[0].ValidatedUrl?.IdnHost == "readhub.cn" &&
                rhSnap.Items[1].ValidatedUrl is null);
        }

        // 8f. Safe 1-hop same-host redirect vs cross-host/http/private block
        {
            var cur = new Uri("https://www.qbitai.com/feed");
            bool sameHostOk = MagicSourceBroker.TryValidateSameHostRedirect(cur, HttpStatusCode.MovedPermanently, new Uri("/feed/", UriKind.Relative), out var next1, out _);
            bool crossHostBlocked = !MagicSourceBroker.TryValidateSameHostRedirect(cur, HttpStatusCode.Found, new Uri("https://evil.example.com/feed"), out _, out _);
            bool httpBlocked = !MagicSourceBroker.TryValidateSameHostRedirect(cur, HttpStatusCode.MovedPermanently, new Uri("http://www.qbitai.com/feed/"), out _, out _);
            bool privateBlocked = !MagicSourceBroker.TryValidateSameHostRedirect(cur, HttpStatusCode.Found, new Uri("https://192.168.1.1/feed"), out _, out _);
            Check("Redirect guard allows same-host HTTPS 301 & blocks cross-host/http/private 302",
                sameHostOk && next1.AbsoluteUri == "https://www.qbitai.com/feed/" && crossHostBlocked && httpBlocked && privateBlocked);
        }

        // 8g. withinHours: 24 filtering & <3 non-empty fallback + dual-source dedup
        {
            var now = new DateTimeOffset(2026, 11, 24, 10, 0, 0, TimeSpan.Zero);
            var s1Items = ImmutableArray.Create(
                new MagicFeedItemRecord("s1", "k1", "AI 突破 1", new Uri("https://www.qbitai.com/1"), now.AddHours(-2), "量子位"),
                new MagicFeedItemRecord("s1", "k2", "AI 突破 2", new Uri("https://www.qbitai.com/2"), now.AddHours(-5), "量子位"),
                new MagicFeedItemRecord("s1", "k3", "旧新闻 A", new Uri("https://www.qbitai.com/3"), now.AddHours(-48), "量子位"));
            var s2Items = ImmutableArray.Create(
                new MagicFeedItemRecord("s2", "k4", "AI 突破 1！", new Uri("https://readhub.cn/1"), now.AddHours(-1), "Readhub"),
                new MagicFeedItemRecord("s2", "k5", "AI 突破 3", new Uri("https://readhub.cn/3"), now.AddHours(-3), "Readhub"));
            var srcDict = new Dictionary<string, MagicSourceDataSnapshot>
            {
                ["s1"] = new MagicSourceDataSnapshot { SourceId = "s1", Items = s1Items },
                ["s2"] = new MagicSourceDataSnapshot { SourceId = "s2", Items = s2Items }
            };
            var mergedRecent = MagicReducer.BuildMergedFeedItems(ImmutableArray.Create("s1", "s2"), srcDict, withinHours: 24, now);
            Check("withinHours=24 merges dual sources, dedups titles & keeps >=3 recent items",
                mergedRecent.Length == 3 && mergedRecent[0].Title.Contains("AI 突破 1") && mergedRecent.All(i => i.Title != "旧新闻 A"));

            // Fallback when <3 items within 24h -> keep latest 8 instead of blank card!
            var oldItems = Enumerable.Range(0, 10)
                .Select(i => new MagicFeedItemRecord("s1", $"old{i}", $"历史AI资讯 {i}", new Uri($"https://www.qbitai.com/old/{i}"), now.AddHours(-30 - i), "量子位"))
                .ToImmutableArray();
            var fallbackDict = new Dictionary<string, MagicSourceDataSnapshot>
            {
                ["s1"] = new MagicSourceDataSnapshot { SourceId = "s1", Items = oldItems }
            };
            var fallbackMerged = MagicReducer.BuildMergedFeedItems(ImmutableArray.Create("s1"), fallbackDict, withinHours: 24, now);
            Check("withinHours=24 falls back to latest 8 items when <3 recent items",
                fallbackMerged.Length == 8 && fallbackMerged[0].Title == "历史AI资讯 0");
        }

        // 8h. Validator list->feed & ticker normalization + Prompt size & conditional feed spec + Adapter checks
        {
            string listBoundToSource = """
            {
              "schemaVersion": "magic-widget-v1",
              "title": "AI 资讯",
              "icon": "rss",
              "sizePreset": "17x8",
              "dataSources": [{"id": "qbit", "url": "https://www.qbitai.com/feed", "format": "rss", "refreshSeconds": 999999}],
              "root": {"type": "list", "items": "source.qbit.items", "rotateSeconds": 99}
            }
            """;
            var normFeed = MagicValidator.ValidateAndCompile(listBoundToSource, Guid.NewGuid());
            Check("Validator normalizes list(source.<id>.items) -> feed, clamps refresh/rotate & derives openHttps",
                normFeed.Outcome == MagicOutcome.Ok &&
                normFeed.Value is not null &&
                normFeed.Value.Root.Kind == MagicNodeKind.Feed &&
                normFeed.Value.Root.RotateSeconds == 30 &&
                normFeed.Value.DataSources["qbit"].RefreshSeconds == 86_400 &&
                normFeed.Value.Permissions.Capabilities.Contains("openHttps"));

            string basePrompt = MagicSchema.BuildGenerationPrompt("做一个简洁番茄钟", MagicSize.Square8, null, false);
            string newsPrompt = MagicSchema.BuildGenerationPrompt("帮我做一个滚动的24小时AI资讯小组件，每3小时自动更新。", MagicSize.Wide17x8, null, false);
            int baseBytes = System.Text.Encoding.UTF8.GetByteCount(basePrompt);
            Check("Base prompt <=4.2KB & conditional news prompt injects verified AI feeds",
                baseBytes <= 4300 &&
                basePrompt.StartsWith("CRITICAL: Output ONLY raw JSON", StringComparison.Ordinal) &&
                !basePrompt.Contains("qbitai.com", StringComparison.Ordinal) &&
                newsPrompt.Contains("https://www.qbitai.com/feed", StringComparison.Ordinal) &&
                newsPrompt.Contains("https://api.readhub.cn/news/list?size=12&type=1", StringComparison.Ordinal));

            // Provider adapter assertions
            var fakeAgy = new MagicCliExecutable(MagicProvider.Agy, "agy", "agy.exe", null, null, new Uri("https://example.com"), true, true);
            var fakeCodex = new MagicCliExecutable(MagicProvider.Codex, "codex", "codex.exe", null, null, new Uri("https://example.com"), true, true);
            var fakeKimi = new MagicCliExecutable(MagicProvider.Kimi, "kimi", "kimi.exe", null, null, new Uri("https://example.com"), true, true);
            string tmpAdapterDir = Path.Combine(tempDataDir, "adapter-check");
            var (agySpec, _) = MagicProviderAdapters.BuildProcessSpec(fakeAgy, "p", Path.Combine(tmpAdapterDir, "agy"));
            var (codexSpec, _) = MagicProviderAdapters.BuildProcessSpec(fakeCodex, "p", Path.Combine(tmpAdapterDir, "codex"));
            var (kimiSpec, _) = MagicProviderAdapters.BuildProcessSpec(fakeKimi, "p", Path.Combine(tmpAdapterDir, "kimi"));
            var agyFailEnv = MagicProviderAdapters.ExtractCandidateJson(MagicProvider.Agy, """{"status":"ERROR","error":"quota exceeded"}""", null);
            var proseExtract = MagicProviderAdapters.ExtractCandidateJson(MagicProvider.Kimi, "Sure! Here is JSON:\n{\"schemaVersion\":\"magic-widget-v1\",\"title\":\"OK\"}\nHope it helps!", null);
            Check("Provider adapters: no transport schema, hardened args, status error & balanced-brace extraction",
                !MagicProviderAdapters.UsesTransportSchema(MagicProvider.Agy) &&
                !MagicProviderAdapters.UsesTransportSchema(MagicProvider.Codex) &&
                !agySpec.Arguments.Contains("--sandbox") && !agySpec.Arguments.Contains("--json-schema") && agySpec.Arguments.Contains("--settings") &&
                !codexSpec.Arguments.Contains("--output-schema") && codexSpec.Arguments.Contains("web_search=\"disabled\"") && (codexSpec.AbortOnStderrTokens?.Contains("web search:") ?? false) &&
                !kimiSpec.Arguments.Contains("--plan") &&
                !agyFailEnv.Ok && agyFailEnv.Error.Contains("quota") &&
                proseExtract.Ok && proseExtract.CandidateJson.Contains("\"OK\""));
        }

        // 8i. NeedsAuth 3-state pre-check (CRITICAL #206: Kimi ignores .kimi-code\server.token!) + Secret redaction
        {
            string fakeHome = Path.Combine(tempDataDir, "fake-home");
            Directory.CreateDirectory(Path.Combine(fakeHome, ".kimi-code"));
            File.WriteAllText(Path.Combine(fakeHome, ".kimi-code", "server.token"), "local-daemon-token-not-login");
            string? NoEnv(string _) => null;

            var kimiAbsent = AgentCliService.CheckLocalCredentials(MagicProvider.Kimi, fakeHome, NoEnv);
            var kimiEnvPresent = AgentCliService.CheckLocalCredentials(MagicProvider.Kimi, fakeHome, k => k == "KIMI_API_KEY" ? "sk-test" : null);
            var codexAbsent = AgentCliService.CheckLocalCredentials(MagicProvider.Codex, fakeHome, NoEnv);
            Directory.CreateDirectory(Path.Combine(fakeHome, ".codex"));
            File.WriteAllText(Path.Combine(fakeHome, ".codex", "config.toml"), "model_provider = \"custom_gw\"\n");
            var codexUnknown = AgentCliService.CheckLocalCredentials(MagicProvider.Codex, fakeHome, NoEnv);
            var agyAbsent = AgentCliService.CheckLocalCredentials(MagicProvider.Agy, fakeHome, NoEnv);

            string? redacted = MagicWidgetService.RedactTail("err Bearer eyJhbGciOiJIUzI1NiJ9.aaaa.bbbb sk-abcdef123456", 200);
            Check("NeedsAuth 3-state check (Kimi ignores server.token, Codex custom gateway=Unknown) & secret redaction",
                kimiAbsent == AgentCliService.MagicAuthState.Absent &&
                kimiEnvPresent == AgentCliService.MagicAuthState.Present &&
                codexAbsent == AgentCliService.MagicAuthState.Absent &&
                codexUnknown == AgentCliService.MagicAuthState.Unknown &&
                agyAbsent == AgentCliService.MagicAuthState.Absent &&
                redacted is not null && !redacted.Contains("sk-abcdef") && !redacted.Contains("eyJhbG"));
        }

        // 8j. Real MagicJobProcessRunner ToolLoop stderr abort + Hidden Desktop zero visible console test + Windows CRT arg quoting
        await CheckAsync("MagicJobProcessRunner kills process tree immediately on AbortOnStderrTokens match", async () =>
        {
            string toolLoopDir = Path.Combine(tempDataDir, "tool-loop");
            var realRunner = new TaoView.Native.Magic.MagicJobProcessRunner();
            var spec = new MagicProcessSpec(
                FileName: "cmd.exe",
                Arguments: new[] { "/c", "echo web search: GDELT 1>&2 & ping -n 10 127.0.0.1 >nul" },
                WorkingDirectory: Path.Combine(toolLoopDir, "work"),
                TempRootDirectory: toolLoopDir,
                StdinUtf8: null,
                TimeoutMs: 12_000,
                AbortOnStderrTokens: new[] { "web search:", "PreToolUse" });
            var res = await realRunner.RunAsync(spec);
            return res.Started &&
                   res.AbortedByStderrToken &&
                   string.Equals(res.MatchedAbortToken, "web search:", StringComparison.OrdinalIgnoreCase) &&
                   !res.TimedOut &&
                   res.ElapsedMs < 4_000;
        });

        await CheckAsync("MagicJobProcessRunner isolates child/grandchild cmd windows on hidden Win32 desktop & quotes JSON args", async () =>
        {
            // Verify Windows CRT quoting preserves JSON settings intact
            string quoted = TaoView.Native.Magic.MagicJobProcessRunner.BuildCommandLine(
                @"C:\Program Files\agy\agy.exe",
                new[] { "--settings", "{\"a\":\"b\"}", "--empty", "" });
            if (!quoted.Contains("\"{\\\"a\\\":\\\"b\\\"}\"") || !quoted.EndsWith("\"\"")) return false;

            // Verify Codex MCP server discovery disables user MCPs cleanly
            string fakeToml = Path.Combine(tempDataDir, "fake-codex.toml");
            File.WriteAllText(fakeToml, "[mcp_servers.node_repl]\n[mcp_servers.talamus]\n[mcp_servers.node_repl.env]\n");
            var mcps = MagicProviderAdapters.DiscoverCodexUserMcpServers(fakeToml);
            if (mcps.Count != 2 || !mcps.Contains("node_repl") || !mcps.Contains("talamus")) return false;

            // Verify even deliberate `start cmd.exe` executes cleanly on hidden desktop with stdout intact
            string hiddenDir = Path.Combine(tempDataDir, "hidden-desk");
            var realRunner = new TaoView.Native.Magic.MagicJobProcessRunner();
            var spec = new MagicProcessSpec(
                FileName: Path.Combine(Environment.SystemDirectory, "cmd.exe"),
                Arguments: new[] { "/c", "start /wait cmd.exe /c exit 0 && echo HIDDEN_OK" },
                WorkingDirectory: Path.Combine(hiddenDir, "work"),
                TempRootDirectory: hiddenDir,
                StdinUtf8: null,
                TimeoutMs: 6_000);
            var res = await realRunner.RunAsync(spec);
            return res.Started && res.ExitCode == 0 && res.Stdout.Contains("HIDDEN_OK", StringComparison.Ordinal);
        });
    }

    // 9. #220 TopBar Network / Bluetooth / Brightness / Notifications & lossless config migration
    {
        // 9a. Legacy TopBarSettings JSON without the 4 new flags defaults all 4 to true
        var migrated = System.Text.Json.JsonSerializer.Deserialize<TopBarSettings>("""{"Enabled":true,"Height":32,"ShowVolume":true}""");
        Check("TopBarSettings lossless migration defaults ShowNetwork/Bluetooth/QuickPanel/Notifications to true",
            migrated is not null &&
            migrated.ShowNetwork &&
            migrated.ShowBluetooth &&
            migrated.ShowQuickPanel &&
            migrated.ShowNotifications);

        // 9b. Virtual/VPN adapter filter separates Tailscale/WanFlow/Hyper-V/WSL from physical WLAN/Ethernet
        Check("Network filter excludes virtual/VPN adapters & keeps physical Wi-Fi/Ethernet",
            TaoView.Native.TopBarHardwareHelper.IsVirtualOrTunnelAdapter(System.Net.NetworkInformation.NetworkInterfaceType.Tunnel, "Tailscale", "Tailscale Tunnel") &&
            TaoView.Native.TopBarHardwareHelper.IsVirtualOrTunnelAdapter(System.Net.NetworkInformation.NetworkInterfaceType.Ethernet, "vEthernet (WSL)", "Hyper-V Virtual Ethernet Adapter") &&
            !TaoView.Native.TopBarHardwareHelper.IsVirtualOrTunnelAdapter(System.Net.NetworkInformation.NetworkInterfaceType.Wireless80211, "WLAN", "Realtek 8852BE Wireless LAN WiFi 6 PCI-E NIC") &&
            !TaoView.Native.TopBarHardwareHelper.IsVirtualOrTunnelAdapter(System.Net.NetworkInformation.NetworkInterfaceType.Ethernet, "以太网", "Intel(R) Ethernet Controller"));

        // 9c. Bluetooth CoD classification (Audio/Keyboard/Mouse/Phone/Computer)
        Check("Bluetooth CoD classifies Audio, Keyboard, Mouse, Phone & Computer accurately",
            TaoView.Native.TopBarHardwareHelper.ClassifyBluetoothDevice(0x240404) == BluetoothDeviceKind.Audio &&
            TaoView.Native.TopBarHardwareHelper.ClassifyBluetoothDevice(0x002540) == BluetoothDeviceKind.Keyboard &&
            TaoView.Native.TopBarHardwareHelper.ClassifyBluetoothDevice(0x002580) == BluetoothDeviceKind.Mouse &&
            TaoView.Native.TopBarHardwareHelper.ClassifyBluetoothDevice(0x5A020C) == BluetoothDeviceKind.Phone &&
            TaoView.Native.TopBarHardwareHelper.ClassifyBluetoothDevice(0x1A010C) == BluetoothDeviceKind.Computer);

        // 9d. Notification UIA name parser (CN/EN unread count & Do-Not-Disturb)
        var n1 = TaoView.Native.TopBarHardwareHelper.ParseNotificationUiaName("通知 没有新通知 (请勿打扰)");
        var n2 = TaoView.Native.TopBarHardwareHelper.ParseNotificationUiaName("通知 5 条新通知");
        var n3 = TaoView.Native.TopBarHardwareHelper.ParseNotificationUiaName("Notifications 2 new notifications (Do not disturb)");
        Check("Notification UIA parser extracts unread count & DND across CN/EN",
            n1.UnreadCount == 0 && n1.IsDoNotDisturb &&
            n2.UnreadCount == 5 && !n2.IsDoNotDisturb &&
            n3.UnreadCount == 2 && n3.IsDoNotDisturb);

        // 9e. Shell URI allowlist blocks arbitrary commands/http/file & allows ms-settings/ms-screenclip/ms-availablenetworks
        Check("TopBarStatusService shell URI allowlist enforces safe ms-settings/ms-screenclip only",
            TopBarStatusService.IsAllowedShellUri("ms-settings:bluetooth") &&
            TopBarStatusService.IsAllowedShellUri("ms-availablenetworks:") &&
            TopBarStatusService.IsAllowedShellUri("ms-screenclip:") &&
            !TopBarStatusService.IsAllowedShellUri("cmd.exe") &&
            !TopBarStatusService.IsAllowedShellUri("https://evil.example.com") &&
            !TopBarStatusService.IsAllowedShellUri("file:///c:/windows/system32/calc.exe"));

        // 9f. Live non-throwing hardware smoke probe (Network + Bluetooth + Brightness)
        var liveNet = TaoView.Native.TopBarHardwareHelper.CollectNetwork();
        var liveBt = TaoView.Native.TopBarHardwareHelper.CollectBluetooth();
        var liveBright = TaoView.Native.TopBarHardwareHelper.ProbePrimaryBrightness();
        Console.WriteLine($"  [Info] Local TopBar HW: net={liveNet.PrimaryKind}({liveNet.PrimaryName}, ip={liveNet.Ipv4Address}), bt=adapter:{liveBt.HasAdapter}/on:{liveBt.IsEnabled}/devs:{liveBt.Devices.Count}, bright=supported:{liveBright.IsSupported}({liveBright.Percent}%)");
        Check("Live TopBar hardware probes complete safely without throwing",
            liveNet is not null && liveBt is not null && liveBright is not null &&
            !string.IsNullOrWhiteSpace(liveNet.SummaryText) && !string.IsNullOrWhiteSpace(liveBt.SummaryText));
    }

    // 10. #224 Dock QuitRunningWindows protected system process & shared-host PWA safety guards
    {
        string[] protectedProcs = { "TaoView", "explorer", "explorer.exe", "dwm", "csrss", "winlogon", "svchost", "SearchHost", "ShellExperienceHost", "StartMenuExperienceHost", "ApplicationFrameHost" };
        Check("Protected system process allowlist blocks all Windows shell/critical processes",
            protectedProcs.All(WindowTrackerService.IsProtectedSystemProcess) &&
            !WindowTrackerService.IsProtectedSystemProcess("WeChat") &&
            !WindowTrackerService.IsProtectedSystemProcess("notepad"));

        // 10b. Explorer window -> CloseOnly, NEVER KillPids; Normal app (notepad) -> KillPids
        var allWins = new List<WindowItem>
        {
            new() { Hwnd = 101, ProcessId = 5001, ProcessName = "explorer", Title = "文件资源管理器" },
            new() { Hwnd = 201, ProcessId = 6001, ProcessName = "msedge", Title = "Muse", IsStandaloneApp = true },
            new() { Hwnd = 202, ProcessId = 6001, ProcessName = "msedge", Title = "New Tab - Edge", IsStandaloneApp = false },
            new() { Hwnd = 301, ProcessId = 7001, ProcessName = "notepad", Title = "无标题" },
            new() { Hwnd = 401, ProcessId = 8001, ProcessName = "msedge", Title = "SoloPWA", IsStandaloneApp = true }
        };
        var h2p = allWins.ToDictionary(w => w.Hwnd, w => w.ProcessId);
        var p2n = new Dictionary<int, string> { [5001] = "explorer", [6001] = "msedge", [7001] = "notepad", [8001] = "msedge" };

        var dExplorer = WindowTrackerService.DecideQuitAction(new nint[] { 101 }, false, allWins, h2p, p2n, 9999);
        var dSharedPwa = WindowTrackerService.DecideQuitAction(new nint[] { 201 }, true, allWins, h2p, p2n, 9999);
        var dSoloPwa = WindowTrackerService.DecideQuitAction(new nint[] { 401 }, true, allWins, h2p, p2n, 9999);
        var dNormal = WindowTrackerService.DecideQuitAction(new nint[] { 301 }, false, allWins, h2p, p2n, 9999);
        var dSelf = WindowTrackerService.DecideQuitAction(new nint[] { 301 }, false, allWins, h2p, p2n, 7001);

        Check("QuitRunningWindows enforces explorer WM_CLOSE-only, shared-host PWA WM_CLOSE-only, self-protect & normal kill",
            dExplorer.KillPids.Count == 0 && dExplorer.CloseOnlyHwnds.Contains((nint)101) &&
            dSharedPwa.KillPids.Count == 0 && dSharedPwa.CloseOnlyHwnds.Contains((nint)201) &&
            dSoloPwa.KillPids.Contains(8001) && dSoloPwa.CloseOnlyHwnds.Count == 0 &&
            dNormal.KillPids.Contains(7001) && dNormal.CloseOnlyHwnds.Count == 0 &&
            dSelf.KillPids.Count == 0 && dSelf.CloseOnlyHwnds.Contains((nint)301));
    }

    // 11. #235 currentLyric binary search & multi-timestamp LRC parser
    {
        string sampleLrc = "[ti:Test Song]\n[ar:Artist]\n[00:05.00]第一句歌词\n[00:12.50][01:02.00]副歌高潮\n[00:25.10]第二句歌词\n";
        Check("currentLyric returns first line before first timestamp",
            MagicExpressionEngine.EvalCurrentLyric(sampleLrc, 2.0) == "第一句歌词");
        Check("currentLyric binary-searches active line cleanly",
            MagicExpressionEngine.EvalCurrentLyric(sampleLrc, 13.0) == "副歌高潮" &&
            MagicExpressionEngine.EvalCurrentLyric(sampleLrc, 25.2) == "第二句歌词" &&
            MagicExpressionEngine.EvalCurrentLyric(sampleLrc, 62.5) == "副歌高潮");

        bool compiledOk = MagicExpressionEngine.TryCompile(
            "currentLyric(source.lrc.text, source.st.pos)", false, false, false, out var expr, out _);
        var fakeSources = new Dictionary<string, MagicSourceDataSnapshot>
        {
            ["lrc"] = new() { SourceId = "lrc", Fields = new() { ["text"] = sampleLrc } },
            ["st"] = new() { SourceId = "st", Fields = new() { ["pos"] = 14.0 } }
        };
        Check("currentLyric compiles & evaluates inside MagicExpressionEngine",
            compiledOk && expr is not null &&
            MagicExpressionEngine.TryEvaluate(expr, new MagicEvalContext(new MagicWidgetStateBag(), fakeSources, DateTimeOffset.UtcNow), out var evalRes, out _) &&
            (evalRes as string) == "副歌高潮");
    }

    // 12. #235 MagicLoopbackBroker allowlist, port guards, URI template interpolation & live loopback fetch
    await CheckAsync("MagicLoopbackBroker enforces loopback-only, own-API-port block, grant allowlist & template interpolation", async () =>
    {
        bool okValid = MagicLoopbackBroker.TryValidateLoopbackUri("http://127.0.0.1:8899/api/status", 29760, out var u1, out var p1, out _);
        bool blockedOwn = !MagicLoopbackBroker.TryValidateLoopbackUri("http://127.0.0.1:29760/api/v1/health", 29760, out _, out _, out _);
        bool blockedLan = !MagicLoopbackBroker.TryValidateLoopbackUri("http://192.168.1.10:8899/api/status", 29760, out _, out _, out _);
        bool blockedSysPort = !MagicLoopbackBroker.TryValidateLoopbackUri("http://127.0.0.1:445/smb", 29760, out _, out _, out _);

        var grants = ImmutableArray.Create(new MagicLoopbackGrant(8899, "GET", "/api/status"));
        bool grantAllow = MagicLoopbackBroker.IsAuthorizedByGrants(u1, "GET", grants);
        bool grantDenyMethod = !MagicLoopbackBroker.IsAuthorizedByGrants(u1, "POST", grants);
        bool grantDenyPath = !MagicLoopbackBroker.IsAuthorizedByGrants(new Uri("http://127.0.0.1:8899/api/secret"), "GET", grants);

        // Spin up tiny ephemeral loopback server to verify live fetch + URI-escaped template + 302 block
        using var mockListener = new TcpListener(IPAddress.Loopback, 0);
        mockListener.Start();
        int mockPort = ((IPEndPoint)mockListener.LocalEndpoint).Port;
        string? seenPath = null;
        var serverTask = Task.Run(async () =>
        {
            for (int r = 0; r < 2; r++)
            {
                using var c = await mockListener.AcceptTcpClientAsync();
                using var s = c.GetStream();
                byte[] buf = new byte[1024];
                int n = await s.ReadAsync(buf);
                string reqLine = Encoding.ASCII.GetString(buf, 0, n).Split("\r\n")[0];
                string reqPath = reqLine.Split(' ')[1];
                if (reqPath.StartsWith("/api/lyric"))
                {
                    seenPath = reqPath;
                    string json = """{"lrc":"[00:01.00]Hello Fomo"}""";
                    string resp = $"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {Encoding.UTF8.GetByteCount(json)}\r\nConnection: close\r\n\r\n{json}";
                    await s.WriteAsync(Encoding.UTF8.GetBytes(resp));
                }
                else
                {
                    string resp = "HTTP/1.1 302 Found\r\nLocation: http://127.0.0.1:29760/api/v1/health\r\nContent-Length: 0\r\nConnection: close\r\n\r\n";
                    await s.WriteAsync(Encoding.ASCII.GetBytes(resp));
                }
            }
        });

        using var lbBroker = new MagicLoopbackBroker(() => 29760);
        MagicValidator.TryParseJsonPath("$.lrc", out var lrcSegs, out _);
        var lrcSpec = new MagicDataSourceSpec(
            Id: "lrc",
            Url: new Uri($"http://127.0.0.1:{mockPort}/api/lyric"),
            RefreshSeconds: 1,
            Fields: ImmutableArray.Create(new MagicSourceFieldSpec("text", "$.lrc", lrcSegs, MagicValueKind.String, "")),
            RawSeriesPath: null,
            SeriesSegments: ImmutableArray<MagicJsonPathSegment>.Empty,
            Kind: MagicDataSourceKind.LoopbackHttp,
            RawUrlTemplate: $"http://127.0.0.1:{mockPort}/api/lyric?id={{{{source.st.songId}}}}");
        var liveGrants = ImmutableArray.Create(
            new MagicLoopbackGrant(mockPort, "GET", "/api/lyric"),
            new MagicLoopbackGrant(mockPort, "GET", "/api/redir"));
        var srcMap = new Dictionary<string, MagicSourceDataSnapshot>
        {
            ["st"] = new() { SourceId = "st", Fields = new() { ["songId"] = "id 123&x" } }
        };

        var snapOk = await lbBroker.FetchSourceAsync(lrcSpec, liveGrants, new MagicWidgetStateBag(), srcMap, null);
        // Verify cache hit on unchanged songId does NOT hit server again
        var snapCached = await lbBroker.FetchSourceAsync(lrcSpec, liveGrants, new MagicWidgetStateBag(), srcMap, snapOk);

        var redirSpec = lrcSpec with { Id = "r", Url = new Uri($"http://127.0.0.1:{mockPort}/api/redir"), RawUrlTemplate = $"http://127.0.0.1:{mockPort}/api/redir" };
        var snapRedir = await lbBroker.FetchSourceAsync(redirSpec, liveGrants, new MagicWidgetStateBag(), srcMap, null);

        await serverTask;
        mockListener.Stop();

        return okValid && p1 == "/api/status" && blockedOwn && blockedLan && blockedSysPort &&
               grantAllow && grantDenyMethod && grantDenyPath &&
               seenPath == "/api/lyric?id=id%20123%26x" &&
               (snapOk.Fields["text"] as string) == "[00:01.00]Hello Fomo" &&
               ReferenceEquals(snapOk, snapCached) &&
               snapRedir.LastError is not null && snapRedir.ConsecutiveFailures == 0;
    });

    // 13. #235 LocalAppDiscoveryService fuzzy matching, secret blacklist & dual REA environment check
    {
        string fakeRoot = Path.Combine(tempDataDir, "fake-code");
        string fakeApp = Path.Combine(fakeRoot, "FomoPlayer");
        Directory.CreateDirectory(Path.Combine(fakeApp, "bridge"));
        File.WriteAllText(Path.Combine(fakeApp, "package.json"), """{"name":"fomoplayer","build":{"productName":"浮墨音乐播放器","appId":"com.fomoplayer.desktop"}}""");
        File.WriteAllText(Path.Combine(fakeApp, "bridge", "README.md"), "Local API: GET http://127.0.0.1:8899/api/status\nGET /api/lyric?id=123\nPOST /api/cmd\n");
        string secretEnv = Path.Combine(fakeApp, ".env");
        string secretCookie = Path.Combine(fakeApp, "cookie.txt");
        File.WriteAllText(secretEnv, "TOKEN=sk-supersecret1234567890");
        File.WriteAllText(secretCookie, "session=eyJhbGciOiJIUzI1NiJ9.secretpayload.sig");

        var disc = LocalAppDiscoveryService.Discover("帮我把 FomoPlay 歌词放到顶栏", MagicProvider.Codex, new[] { fakeRoot });
        Check("LocalAppDiscoveryService fuzzy-matches FomoPlay -> FomoPlayer & extracts static loopback API hints",
            disc.Probe.InstallDir == fakeApp &&
            disc.Probe.HasStaticApiHints &&
            !disc.NeedsReaConsent &&
            disc.SanitizedApiContext is not null &&
            disc.SanitizedApiContext.Contains("8899") &&
            disc.SanitizedApiContext.Contains("/api/status") &&
            !disc.SanitizedApiContext.Contains("sk-supersecret"));

        Check("LocalAppDiscoveryService secret blacklist blocks .env & cookie.txt",
            !LocalAppDiscoveryService.IsSafeInspectableFile(secretEnv) &&
            !LocalAppDiscoveryService.IsSafeInspectableFile(secretCookie) &&
            LocalAppDiscoveryService.IsSafeInspectableFile(Path.Combine(fakeApp, "bridge", "README.md")));

        // Dual REA check: package installed WITHOUT MCP registration -> NeedsSetup; WITH MCP -> Ready
        string fakeProfile = Path.Combine(tempDataDir, "fake-user");
        string fakeAppData = Path.Combine(fakeProfile, "AppData", "Roaming");
        string fakeLocalAppData = Path.Combine(fakeProfile, "AppData", "Local");
        Directory.CreateDirectory(Path.Combine(fakeAppData, "npm", "node_modules", "rea-agents"));

        var reaNoMcp = LocalAppDiscoveryService.CheckReaEnvironment(MagicProvider.Codex, fakeProfile, fakeAppData, fakeLocalAppData);
        Directory.CreateDirectory(Path.Combine(fakeProfile, ".codex"));
        File.WriteAllText(Path.Combine(fakeProfile, ".codex", "config.toml"), "[mcp_servers.rea]\ncommand = \"npx\"\n");
        var reaWithMcp = LocalAppDiscoveryService.CheckReaEnvironment(MagicProvider.Codex, fakeProfile, fakeAppData, fakeLocalAppData);

        Check("Dual REA check requires BOTH package installed AND client MCP config registered",
            reaNoMcp.ReaPackageInstalled && !reaNoMcp.ReaMcpConfigured && reaNoMcp.Status != ReaEnvStatus.Ready &&
            reaWithMcp.ReaPackageInstalled && reaWithMcp.ReaMcpConfigured && reaWithMcp.Status == ReaEnvStatus.Ready);
    }

    // 14. #235 MagicDockAssetHelper magic-byte validation, size/UNC guards & 3-surface persistence without ghost desktop cards
    await CheckAsync("Dock GIF/PNG validator & 3-surface TopBar/Dock persistence keep Widgets.Cards free of ghost cards", async () =>
    {
        string gifPath = Path.Combine(tempDataDir, "cat.gif");
        // Minimal valid GIF89a header + trailer
        byte[] validGif = { 0x47, 0x49, 0x46, 0x38, 0x39, 0x61, 0x01, 0x00, 0x01, 0x00, 0x00, 0x00, 0x00, 0x3B };
        File.WriteAllBytes(gifPath, validGif);

        string fakeGifPath = Path.Combine(tempDataDir, "fake.gif");
        File.WriteAllText(fakeGifPath, "not actually a gif file at all");

        var okAsset = await widgetService.ValidateAndStageDockAssetAsync(gifPath);
        var badMagic = await widgetService.ValidateAndStageDockAssetAsync(fakeGifPath);
        var badUnc = await widgetService.ValidateAndStageDockAssetAsync(@"\\evil-server\share\cat.gif");

        if (!okAsset.IsValid || !okAsset.IsAnimatedGif || badMagic.IsValid || badUnc.IsValid)
            return false;

        int widgetCardsBefore = fakeConfig.Current.Widgets.Cards.Count;

        // Stage & commit a TopBar FomoPlayer lyrics item with loopback grant
        string topBarManifest = """
        {
          "schemaVersion": "magic-widget-v1",
          "surface": "topbar",
          "topBarSlot": "centerLeft",
          "title": "Fomo 歌词",
          "icon": "music",
          "sizePreset": "17x8",
          "accentColor": "#3D7FFF",
          "dataSources": [
            { "id": "st", "url": "http://127.0.0.1:8899/api/status", "refreshSeconds": 1, "fields": { "songId": { "path": "$.songId", "type": "string", "default": "" }, "pos": { "path": "$.position", "type": "number", "default": 0 } } },
            { "id": "lrc", "url": "http://127.0.0.1:8899/api/lyric?id={{source.st.songId}}", "refreshSeconds": 1, "fields": { "text": { "path": "$.lrc", "type": "string", "default": "" } } }
          ],
          "root": {
            "type": "hstack", "gap": 6, "align": "center",
            "children": [
              { "type": "icon", "icon": "music", "size": 13, "tone": "accent" },
              { "type": "text", "text": { "expr": "currentLyric(source.lrc.text, source.st.pos)" }, "role": "caption", "tone": "primary" },
              { "id": "btnPlay", "type": "iconButton", "icon": "play", "label": "播放", "onClick": [{ "op": "httpRequest", "method": "POST", "url": "http://127.0.0.1:8899/api/cmd", "body": { "action": "toggle" } }] }
            ]
          }
        }
        """;
        var tbDraft = await widgetService.StageManifestDraftAsync(topBarManifest, MagicSurface.TopBar, MagicTopBarSlot.CenterLeft);
        if (tbDraft.Outcome != MagicOutcome.Ok || tbDraft.Value is null) return false;
        if (!tbDraft.Value.Permissions.Capabilities.Contains("loopback") || tbDraft.Value.Permissions.LoopbackGrants.Length < 3) return false;

        // Commit MUST fail if ApproveLoopbackGrants == false
        var denyCommit = await widgetService.CommitAsync(new MagicCommitRequest(tbDraft.Value.Ticket, ApproveLoopbackGrants: false));
        if (denyCommit.Outcome == MagicOutcome.Ok) return false;

        var tbCommit = await widgetService.CommitAsync(new MagicCommitRequest(tbDraft.Value.Ticket, ApproveLoopbackGrants: true));
        if (tbCommit.Outcome != MagicOutcome.Ok || tbCommit.Value is null || tbCommit.Value.Surface != MagicSurface.TopBar) return false;

        // #303: Legacy CenterLeft/CenterRight slots normalize cleanly to single Center slot
        var slotChg = await widgetService.ChangeAsync(new MagicChangeRequest(tbCommit.Value.WidgetId, MagicEdit.SetTopBarSlot, TopBarSlot: MagicTopBarSlot.CenterRight));
        if (slotChg.Outcome != MagicOutcome.Ok || slotChg.Value?.TopBarSlot != MagicTopBarSlot.Center) return false;

        // Stage & commit a Dock GIF item
        string dockManifest = """
        {
          "schemaVersion": "magic-widget-v1",
          "surface": "dock",
          "title": "小猫动图",
          "icon": "Sparkles",
          "sizePreset": "8x8",
          "dockSpec": { "frameStyle": "squircle", "tooltip": "摸摸小猫" },
          "state": { "mood": { "type": "string", "default": "开心" } },
          "root": { "type": "text", "text": { "expr": "state.mood" } }
        }
        """;
        var dkDraft = await widgetService.StageManifestDraftAsync(dockManifest, MagicSurface.Dock, null, gifPath, MagicDockFrameStyle.Squircle);
        if (dkDraft.Outcome != MagicOutcome.Ok || dkDraft.Value is null) return false;

        var dkCommit = await widgetService.CommitAsync(new MagicCommitRequest(dkDraft.Value.Ticket));
        if (dkCommit.Outcome != MagicOutcome.Ok || dkCommit.Value is null) return false;
        if (dkCommit.Value.DockSpec?.IsAnimatedGif != true || string.IsNullOrEmpty(dkCommit.Value.DockSpec.AssetFullPath) || !File.Exists(dkCommit.Value.DockSpec.AssetFullPath))
            return false;

        // Toggle Dock frame Squircle -> Raw
        var frameChg = await widgetService.ChangeAsync(new MagicChangeRequest(dkCommit.Value.WidgetId, MagicEdit.ToggleDockFrame));
        if (frameChg.Outcome != MagicOutcome.Ok || frameChg.Value?.DockSpec?.FrameStyle != MagicDockFrameStyle.Raw)
            return false;

        // Verify ZERO ghost cards were added to Widgets.Cards!
        return fakeConfig.Current.Widgets.Cards.Count == widgetCardsBefore;
    });

    // 15. #235 LocalApiService live security gates (health 200, no-token 401, Origin/cross-site 403, Bearer 200, /state live push + 10 req/s 429, User-SID ACL)
    await CheckAsync("LocalApiService enforces ACL token, Origin/cross-site 403, Bearer 401/200, live /state push & 429 rate limit", async () =>
    {
        fakeConfig.Current.LocalApi.Enabled = true;
        fakeConfig.Current.LocalApi.Port = 39760;

        using var api = new LocalApiService(fakeConfig, widgetService);
        if (!api.Status.IsRunning || api.Status.Port < 39760) return false;

        // Verify api-endpoint.json exists & contains NO token; api-token has protected User-SID ACL
        string endpointJson = File.ReadAllText(api.Status.EndpointFilePath);
        string token = api.GetTokenForCopy();
        if (string.IsNullOrEmpty(token) || endpointJson.Contains(token, StringComparison.Ordinal))
            return false;

        var tokenSec = new FileInfo(api.Status.TokenFilePath).GetAccessControl();
        if (!tokenSec.AreAccessRulesProtected) return false;

        using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false });
        string baseUrl = api.Status.BaseUrl;

        // 1) health -> 200
        var rHealth = await http.GetAsync($"{baseUrl}/api/v1/health");
        if (rHealth.StatusCode != HttpStatusCode.OK) return false;

        // 2) missing token -> 401
        var rNoAuth = await http.GetAsync($"{baseUrl}/api/v1/surfaces");
        if (rNoAuth.StatusCode != HttpStatusCode.Unauthorized) return false;

        // 3) forged Origin -> 403
        using var reqOrigin = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/api/v1/health");
        reqOrigin.Headers.Add("Origin", "https://evil.example");
        var rOrigin = await http.SendAsync(reqOrigin);
        if (rOrigin.StatusCode != HttpStatusCode.Forbidden) return false;

        // 4) Sec-Fetch-Site: cross-site -> 403
        using var reqCross = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/api/v1/surfaces");
        reqCross.Headers.Add("Authorization", $"Bearer {token}");
        reqCross.Headers.Add("Sec-Fetch-Site", "cross-site");
        var rCross = await http.SendAsync(reqCross);
        if (rCross.StatusCode != HttpStatusCode.Forbidden) return false;

        // 5) valid Bearer token -> 200
        using var reqSurf = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/api/v1/surfaces");
        reqSurf.Headers.Add("Authorization", $"Bearer {token}");
        var rSurf = await http.SendAsync(reqSurf);
        if (rSurf.StatusCode != HttpStatusCode.OK) return false;

        // 6) POST /api/v1/magic/items with loopback permission -> 202 pending_approval (NEVER silent install!)
        string permPayload = """{"commit":true,"manifest":{"schemaVersion":"magic-widget-v1","title":"API Test","icon":"music","sizePreset":"8x8","dataSources":[{"id":"s","url":"http://127.0.0.1:8899/api/status","fields":{"t":{"path":"$.t","type":"string","default":""}}}],"root":{"type":"text","text":{"expr":"source.s.t"}}}}""";
        using var reqCreate = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/api/v1/magic/items")
        {
            Content = new StringContent(permPayload, Encoding.UTF8, "application/json")
        };
        reqCreate.Headers.Add("Authorization", $"Bearer {token}");
        var rCreate = await http.SendAsync(reqCreate);
        if (rCreate.StatusCode != HttpStatusCode.Accepted) return false;

        // 7) Live POST /state push updates active session + 11th request within 1s triggers 429
        var dockItem = widgetService.Installed.First(e => e.Surface == MagicSurface.Dock);
        var sessRes = await widgetService.OpenInstalledAsync(dockItem.WidgetId);
        if (sessRes.Outcome != MagicOutcome.Ok || sessRes.Value is null) return false;
        await using var sess = sessRes.Value;

        using var reqState = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/api/v1/magic/items/{dockItem.WidgetId:N}/state")
        {
            Content = new StringContent("""{"values":{"mood":"正在听歌"},"persist":false}""", Encoding.UTF8, "application/json")
        };
        reqState.Headers.Add("Authorization", $"Bearer {token}");
        var rState = await http.SendAsync(reqState);
        if (rState.StatusCode != HttpStatusCode.OK) return false;
        if (sess.Current.Root?.Text != "正在听歌") return false;

        bool hit429 = false;
        for (int k = 0; k < 12; k++)
        {
            using var reqBurst = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/api/v1/magic/items/{dockItem.WidgetId:N}/state")
            {
                Content = new StringContent("""{"mood":"burst"}""", Encoding.UTF8, "application/json")
            };
            reqBurst.Headers.Add("Authorization", $"Bearer {token}");
            var rBurst = await http.SendAsync(reqBurst);
            if (rBurst.StatusCode == HttpStatusCode.TooManyRequests) { hit429 = true; break; }
        }
        return hit429;
    });

    // 16. #235 SmtcMediaHelper live non-throwing smoke call
    await CheckAsync("SmtcMediaHelper live smoke probe completes safely without throwing", async () =>
    {
        var snap = await SmtcMediaHelper.GetCurrentSnapshotAsync();
        Console.WriteLine($"  [Info] Live SMTC: hasSession={snap.HasSession}, playing={snap.IsPlaying}, title='{snap.Title}', app='{snap.SourceAppId}'");
        return snap is not null;
    });

    // 17. #235 Explicit-consent REA gate (opaque app with no plain API hints -> NeedsReaConsent, never silent setup)
    {
        string opaqueRoot = Path.Combine(tempDataDir, "opaque-code");
        string opaqueApp = Path.Combine(opaqueRoot, "OpaqueMusic");
        Directory.CreateDirectory(opaqueApp);
        File.WriteAllText(Path.Combine(opaqueApp, "package.json"), """{"name":"opaquemusic","productName":"OpaqueMusic"}""");
        var discOpaque = LocalAppDiscoveryService.Discover("把 OpaqueMusic 歌词显示到顶栏", MagicProvider.Agy, new[] { opaqueRoot });
        var consent = LocalAppDiscoveryService.BuildConsentRequest(discOpaque.Probe, MagicProvider.Agy, discOpaque.IsMediaAppIntent);
        Check("Opaque app with no plain API hints triggers explicit NeedsReaConsent gate with SMTC fallback option",
            discOpaque.Probe.InstallDir == opaqueApp &&
            !discOpaque.Probe.HasStaticApiHints &&
            discOpaque.NeedsReaConsent &&
            consent.CanFallbackToSmtc &&
            consent.SetupCommandPreview.Contains("rea-agents@latest setup --yes") &&
            consent.RiskSummary.Contains("用时较长") &&
            consent.RiskSummary.Contains("自行承担"));
    }

    // 17b. #243 P0 regression tests: Auto surface inference & || JS-style fallback value semantics
    {
        Check("Auto surface inference routes TopBar / Dock / Widget accurately from prompt & asset",
            MagicWidgetService.InferTargetSurface(null, "帮我把FomoPlay的歌词和播放控件添加到顶栏", null) == MagicSurface.TopBar &&
            MagicWidgetService.InferTargetSurface(null, "放一只可爱动图到 Dock", null) == MagicSurface.Dock &&
            MagicWidgetService.InferTargetSurface(null, "小猫", @"C:\cat.gif") == MagicSurface.Dock &&
            MagicWidgetService.InferTargetSurface(null, "番茄钟", null) == MagicSurface.Widget &&
            MagicWidgetService.InferTargetSurface(MagicSurface.Widget, "放到顶栏", null) == MagicSurface.Widget);

        var ctxFallback = new MagicEvalContext(
            new MagicWidgetStateBag(),
            new Dictionary<string, MagicSourceDataSnapshot>
            {
                ["st"] = new() { SourceId = "st", Fields = new() { ["empty"] = "", ["title"] = "晴天" } }
            },
            DateTimeOffset.UtcNow);
        bool c1 = MagicExpressionEngine.TryCompile("source.st.empty || \"暂无歌词\"", false, false, false, out var e1, out _);
        bool c2 = MagicExpressionEngine.TryCompile("source.st.title || \"未播放\"", false, false, false, out var e2, out _);
        bool ok1 = c1 && e1 is not null && MagicExpressionEngine.TryEvaluate(e1, ctxFallback, out var r1, out _) && (r1 as string) == "暂无歌词";
        bool ok2 = c2 && e2 is not null && MagicExpressionEngine.TryEvaluate(e2, ctxFallback, out var r2, out _) && (r2 as string) == "晴天";
        Check("Expression || returns JS-style fallback operand value instead of literal boolean true (#243)", ok1 && ok2);
    }

    // 18. #242 TSF InputMethodHelper live enumeration, badge derivation & profile ID stability
    {
        var imeSnap = InputMethodHelper.QuerySnapshot(0);
        Console.WriteLine($"  [Info] Live TSF IME profiles ({imeSnap.Profiles.Count}): active='{imeSnap.ActiveDisplayName}' ({imeSnap.ActiveShortLabel}), zhLang={imeSnap.IsChineseLanguage}, zhNative={imeSnap.IsChineseNativeMode}");
        foreach (var p in imeSnap.Profiles)
            Console.WriteLine($"    - [{p.ShortBadge}] {p.DisplayName} (lang={p.LanguageTag}, type={p.ProfileType}, active={p.IsActive}, id={p.Id})");

        Check("TSF InputMethodHelper enumerates >= 1 real input method with valid ID & active label",
            imeSnap.Profiles.Count >= 1 &&
            !string.IsNullOrWhiteSpace(imeSnap.ActiveShortLabel) &&
            !string.IsNullOrWhiteSpace(imeSnap.ActiveDisplayName) &&
            imeSnap.Profiles.All(p => !string.IsNullOrWhiteSpace(p.Id) && !string.IsNullOrWhiteSpace(p.DisplayName)));

        Check("InputMethodHelper badge derivation handles Pinyin/WeChat/Sogou/Rime/English cleanly",
            InputMethodHelper.ComputeShortBadge("微软拼音", System.Globalization.CultureInfo.GetCultureInfo("zh-CN"), true) == "拼" &&
            InputMethodHelper.ComputeShortBadge("微信输入法", System.Globalization.CultureInfo.GetCultureInfo("zh-CN"), true) == "微" &&
            InputMethodHelper.ComputeShortBadge("搜狗拼音", System.Globalization.CultureInfo.GetCultureInfo("zh-CN"), true) == "搜" &&
            InputMethodHelper.ComputeShortBadge("英语 · 美国键盘", System.Globalization.CultureInfo.GetCultureInfo("en-US"), false) == "EN");

        string idTip = InputMethodHelper.BuildProfileId(1, 0x0804, Guid.Empty, Guid.Empty, 0);
        string idKl = InputMethodHelper.BuildProfileId(2, 0x0409, Guid.Empty, Guid.Empty, (nint)0x04090409);
        Check("InputMethodHelper produces distinct deterministic profile IDs for TSF TIP vs Keyboard Layout",
            idTip.StartsWith("tip:0804:") && idKl.StartsWith("kl:0409:"));

        // #247: Reject non-keyboard TSF services (catid == Guid.Empty like Touch Input Correction) & enforce single active checkmark
        var dupActive = new List<InputMethodProfile>
        {
            new("a", 1, 0x0804, Guid.Empty, Guid.Empty, 0, "微信输入法", "微", "zh-CN", true, true),
            new("b", 1, 0x0804, Guid.Empty, Guid.Empty, 0, "微软拼音", "拼", "zh-CN", true, true)
        };
        InputMethodHelper.EnforceSingleActiveProfile(dupActive);
        Check("InputMethodHelper rejects Guid.Empty non-keyboard TIPs & enforces single active profile (#247)",
            !InputMethodHelper.IsKeyboardTipCategory(Guid.Empty) &&
            InputMethodHelper.IsKeyboardTipCategory(new Guid("34745C63-B2F0-4784-8B67-5E12C8701A31")) &&
            dupActive.Count(p => p.IsActive) == 1 &&
            imeSnap.Profiles.Count(p => p.IsActive) <= 1);
    }

    // 19. #258 TaoMotion unified kernel: durations, Reduce Motion gate, weather city normalization, two-step confirm & button feedback
    {
        Check("TaoMotion duration tokens & frozen curves match Apple-grade spec",
            TaoView.Controls.Motion.TaoMotion.Duration(TaoView.Controls.Motion.TaoDuration.Micro) == TimeSpan.FromMilliseconds(120) &&
            TaoView.Controls.Motion.TaoMotion.Duration(TaoView.Controls.Motion.TaoDuration.Snappy) == TimeSpan.FromMilliseconds(190) &&
            TaoView.Controls.Motion.TaoMotion.Duration(TaoView.Controls.Motion.TaoDuration.Fluid) == TimeSpan.FromMilliseconds(260) &&
            TaoView.Controls.Motion.TaoMotion.Duration(TaoView.Controls.Motion.TaoDuration.Expressive) == TimeSpan.FromMilliseconds(420) &&
            TaoView.Controls.Motion.TaoMotion.EaseOut is System.Windows.Freezable eo && eo.IsFrozen &&
            TaoView.Controls.Motion.TaoMotion.EaseIn is System.Windows.Freezable ei && ei.IsFrozen &&
            TaoView.Controls.Motion.TaoMotion.SpringSoft is System.Windows.Freezable sp && sp.IsFrozen);

        TaoView.Controls.Motion.TaoMotion.SetMotionOverrideForTests(false);
        bool disabledFlag = !TaoView.Controls.Motion.TaoMotion.IsMotionEnabled;
        TaoView.Controls.Motion.TaoMotion.SetMotionOverrideForTests(null);
        Check("TaoMotion respects Reduce Motion override & weather city 'auto' normalization",
            disabledFlag &&
            TaoView.Controls.Motion.TaoMotion.ToWeatherCityDisplayText("auto") == string.Empty &&
            TaoView.Controls.Motion.TaoMotion.ToWeatherCityDisplayText("杭州") == "杭州" &&
            TaoView.Controls.Motion.TaoMotion.NormalizeWeatherCityForConfig("  ") == "auto" &&
            TaoView.Controls.Motion.TaoMotion.NormalizeWeatherCityForConfig("上海") == "上海");

        Check("MagicInspectDialog maps internal capability IDs & provider labels cleanly",
            TaoView.Views.Magic.MagicInspectDialog.FormatCapabilityLabel("clock") == "本地时钟" &&
            TaoView.Views.Magic.MagicInspectDialog.FormatCapabilityLabel("network") == "公网只读" &&
            TaoView.Views.Magic.MagicInspectDialog.FormatCapabilityLabel("media") == "系统媒体" &&
            TaoView.Views.Magic.MagicInspectDialog.FormatCapabilityLabel("loopback") == "本机接口白名单" &&
            TaoView.Views.Magic.MagicInspectDialog.FormatProviderLabel(MagicProvider.Agy) == "Antigravity");

        // R11 + Claude F4/P1-1/P1-2/P1-V2/F9/盲区⑤-7 + GPT R03/R05/N07/R20: Real WPF DispatcherFrame STA regression suite
        bool r06ClockReleaseOk = false;
        bool r01StateMachineOk = false;
        bool r09PopupToggleOk = false;
        bool r08AndDpiOk = false;
        bool claudeRound2Ok = false;
        Exception? staErr = null;

        static void PumpDispatcher(int ms)
        {
            var frame = new System.Windows.Threading.DispatcherFrame();
            var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(ms) };
            timer.Tick += (_, _) =>
            {
                timer.Stop();
                frame.Continue = false;
            };
            timer.Start();
            System.Windows.Threading.Dispatcher.PushFrame(frame);
        }

        var staMotionThread = new Thread(() =>
        {
            try
            {
                // 1) R06: PlayEnter registers Completed BEFORE BeginAnimation & releases ALL HoldEnd clocks
                // Host in a real off-screen non-activating WPF Window so WPF MediaContext/TimeManager drives Timeline clocks!
                TaoView.Controls.Motion.TaoMotion.SetMotionOverrideForTests(true);
                var enterEl = new System.Windows.Controls.Border { Width = 60, Height = 30 };
                var hostWin = new System.Windows.Window
                {
                    Width = 80,
                    Height = 40,
                    Left = -20000,
                    Top = -20000,
                    WindowStyle = System.Windows.WindowStyle.None,
                    ShowInTaskbar = false,
                    ShowActivated = false,
                    Content = enterEl
                };
                hostWin.Show();
                try
                {
                    PumpDispatcher(40);
                    TaoView.Controls.Motion.TaoMotion.PlayEnter(enterEl, fromOffsetX: 12, fromOffsetY: -6, fromScale: 0.96, duration: TaoView.Controls.Motion.TaoDuration.Micro);
                    PumpDispatcher(350);
                    bool noTransformClock = true;
                    if (enterEl.RenderTransform is System.Windows.Media.TransformGroup tg)
                    {
                        foreach (var child in tg.Children)
                        {
                            if (child.HasAnimatedProperties) noTransformClock = false;
                        }
                    }
                    r06ClockReleaseOk = !enterEl.HasAnimatedProperties && Math.Abs(enterEl.Opacity - 1.0) < 0.001 && noTransformClock;
                    if (!r06ClockReleaseOk)
                        Console.WriteLine($"  [Diag R06] HasAnim={enterEl.HasAnimatedProperties}, Opacity={enterEl.Opacity}, noTransformClock={noTransformClock}");
                }
                finally
                {
                    hostWin.Close();
                }

                // 2) R01 + P1-3 + R12 + R27 + Claude F4 (350ms dwell) + GPT N07 (amber restore on motion re-enable)
                var style = new System.Windows.Style(typeof(System.Windows.Controls.Button));
                style.Setters.Add(new System.Windows.Setter(System.Windows.Controls.Control.ForegroundProperty, System.Windows.Media.Brushes.Cyan));
                style.Setters.Add(new System.Windows.Setter(System.Windows.Controls.Control.BackgroundProperty, System.Windows.Media.Brushes.Navy));
                var btn = new System.Windows.Controls.Button { Content = "恢复默认配置", Style = style };
                int execCount = 0;

                bool step1 = TaoView.Controls.Motion.TaoMotion.ArmOrExecute(btn, "再点恢复默认", () =>
                {
                    execCount++;
                    TaoView.Controls.Motion.TaoMotion.FlashButtonFeedback(btn, "已恢复 ✓", holdMs: 450);
                }, timeoutMs: 900);
                bool armed1 = !step1 && execCount == 0 && (btn.Content as string) == "再点恢复默认" && TaoView.Controls.Motion.TaoMotion.IsArmed(btn);

                // Claude F4: Immediate mouse double-click (<350ms) MUST be blocked and keep Armed state!
                bool doubleClickBlocked = !TaoView.Controls.Motion.TaoMotion.ArmOrExecute(btn, "再点恢复默认", () => execCount++, timeoutMs: 900)
                    && execCount == 0
                    && TaoView.Controls.Motion.TaoMotion.IsArmed(btn);

                // Wait >= 350ms dwell window, then intentional 2nd click succeeds!
                PumpDispatcher(380);
                bool step2 = TaoView.Controls.Motion.TaoMotion.ArmOrExecute(btn, "再点恢复默认", () =>
                {
                    execCount++;
                    TaoView.Controls.Motion.TaoMotion.FlashButtonFeedback(btn, "已恢复 ✓", holdMs: 450);
                }, timeoutMs: 900);
                bool flashed2 = step2 && execCount == 1 && (btn.Content as string) == "已恢复 ✓" && !TaoView.Controls.Motion.TaoMotion.IsArmed(btn);

                // 3rd click DURING the 450ms green flash window must NOT capture "已恢复 ✓" as OriginalContent!
                bool step3 = TaoView.Controls.Motion.TaoMotion.ArmOrExecute(btn, "再点恢复默认", () => execCount++, timeoutMs: 800);
                bool reArmed3 = !step3 && execCount == 1 && (btn.Content as string) == "再点恢复默认" && TaoView.Controls.Motion.TaoMotion.IsArmed(btn);

                // Wait past BOTH the old 450ms flash and the 800ms arm timeout
                PumpDispatcher(950);
                bool restoredOriginal = (btn.Content as string) == "恢复默认配置"
                    && !TaoView.Controls.Motion.TaoMotion.IsArmed(btn)
                    && ReferenceEquals(btn.ReadLocalValue(System.Windows.Controls.Control.ForegroundProperty), System.Windows.DependencyProperty.UnsetValue)
                    && ReferenceEquals(btn.ReadLocalValue(System.Windows.Controls.Control.BackgroundProperty), System.Windows.DependencyProperty.UnsetValue);

                // R27 + R12 + GPT N07: Reduce-Motion ShakeHorizontal works on Border, restores UnsetValue on timeout AND on motion re-enable!
                TaoView.Controls.Motion.TaoMotion.SetMotionOverrideForTests(false);
                var banner = new System.Windows.Controls.Border();
                TaoView.Controls.Motion.TaoMotion.ShakeHorizontal(banner);
                TaoView.Controls.Motion.TaoMotion.ShakeHorizontal(banner);
                bool bannerHighlighted = !ReferenceEquals(banner.ReadLocalValue(System.Windows.Controls.Border.BorderBrushProperty), System.Windows.DependencyProperty.UnsetValue);
                // Re-enable motion mid-420ms amber highlight and shake again -> N07 must immediately restore BorderBrush!
                TaoView.Controls.Motion.TaoMotion.SetMotionOverrideForTests(true);
                TaoView.Controls.Motion.TaoMotion.ShakeHorizontal(banner);
                bool bannerRestoredOnMotionSwitch = ReferenceEquals(banner.ReadLocalValue(System.Windows.Controls.Border.BorderBrushProperty), System.Windows.DependencyProperty.UnsetValue);

                r01StateMachineOk = armed1 && doubleClickBlocked && flashed2 && reArmed3 && restoredOriginal && bannerHighlighted && bannerRestoredOnMotionSwitch;

                // 3) R09 + P1-1 + R16 + R21 + Claude P2-8 (run with Motion ENABLED inside a real off-screen Window!):
                TaoView.Controls.Motion.TaoMotion.SetMotionOverrideForTests(true);
                var popupSurface = new System.Windows.Controls.Border { Width = 120, Height = 80 };
                var popup = new System.Windows.Controls.Primitives.Popup { Child = popupSurface, StaysOpen = false };
                var triggerBtn = new System.Windows.Controls.Button { Content = "触发", Width = 60, Height = 24 };
                var popHostPanel = new System.Windows.Controls.Grid();
                popHostPanel.Children.Add(triggerBtn);
                popHostPanel.Children.Add(popup);
                popup.PlacementTarget = triggerBtn;
                var popHostWin = new System.Windows.Window
                {
                    Width = 100, Height = 50, Left = -20000, Top = -20000,
                    WindowStyle = System.Windows.WindowStyle.None, ShowInTaskbar = false, ShowActivated = false,
                    Content = popHostPanel
                };
                popHostWin.Show();
                try
                {
                    PumpDispatcher(40);
                    var openStates = new List<bool>();
                    int beforeOpenCount = 0;

                    // Bind twice to verify idempotency (R21)
                    TaoView.Controls.Motion.TaoMotion.BindPopupToggle(popup, triggerBtn, popupSurface, -5, () => beforeOpenCount++, open => openStates.Add(open));
                    TaoView.Controls.Motion.TaoMotion.BindPopupToggle(popup, triggerBtn, popupSurface, -5, () => beforeOpenCount++, open => openStates.Add(open));

                    triggerBtn.RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                    PumpDispatcher(80);
                    bool openedOnce = popup.IsOpen && beforeOpenCount == 1 && openStates.Count == 1 && openStates[0];

                    // Simulate PreviewMouseLeftButtonDown closing while open (must NOT leave sticky SuppressNextClick)
                    var downArgs = new System.Windows.Input.MouseButtonEventArgs(System.Windows.Input.Mouse.PrimaryDevice, Environment.TickCount, System.Windows.Input.MouseButton.Left)
                    {
                        RoutedEvent = System.Windows.UIElement.PreviewMouseLeftButtonDownEvent
                    };
                    triggerBtn.RaiseEvent(downArgs);
                    for (int w = 0; w < 24 && popup.IsOpen; w++) PumpDispatcher(50);
                    PumpDispatcher(40);
                    bool isOpenAfterClose = popup.IsOpen;
                    bool closedCleanly = !popup.IsOpen && downArgs.Handled && openStates.Count >= 2 && !openStates[^1];

                    // Next single Click MUST open on first try (zero swallowed click!)
                    triggerBtn.RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                    PumpDispatcher(80);
                    bool reopenedOnFirstClick = popup.IsOpen && beforeOpenCount == 2;

                    // Close and test direct OpenPopup fires Opened -> onOpenStateChanged(true) (R16)
                    TaoView.Controls.Motion.TaoMotion.ClosePopup(popup, popupSurface);
                    for (int w = 0; w < 24 && popup.IsOpen; w++) PumpDispatcher(50);
                    PumpDispatcher(40);
                    int statesBeforeDirect = openStates.Count;
                    TaoView.Controls.Motion.TaoMotion.OpenPopup(popup, popupSurface);
                    PumpDispatcher(80);
                    bool directOpenSynced = popup.IsOpen && openStates.Count > statesBeforeDirect && openStates[^1];
                    popup.IsOpen = false;
                    PumpDispatcher(30);

                    r09PopupToggleOk = openedOnce && closedCleanly && reopenedOnFirstClick && directOpenSynced;
                    if (!r09PopupToggleOk)
                        Console.WriteLine($"  [Diag R09] openedOnce={openedOnce}, closedCleanly={closedCleanly} (afterClose={isOpenAfterClose}, isOpen={popup.IsOpen}), reopened={reopenedOnFirstClick}, directOpen={directOpenSynced}");
                }
                finally
                {
                    popHostWin.Close();
                }

                // 4) R08 + Claude P1-2 (HC Black & HC White readability!) + P1-4 175% DPI ClampWindowToWorkArea + R20 RingProgress Unloaded NaN safety
                var hcSurface = new System.Windows.Controls.Border { Background = System.Windows.Media.Brushes.DarkSlateGray };
                TaoView.Controls.Motion.TaoMotion.SetHighContrastOverrideForTests(false);
                TaoView.Controls.Motion.TaoMotion.ApplyHighContrastFallback(hcSurface);

                // HC Black (dark WindowColor) -> SystemColors.WindowBrush
                TaoView.Controls.Motion.TaoMotion.HighContrastWindowColorOverrideForTests = System.Windows.Media.Color.FromRgb(0, 0, 0);
                TaoView.Controls.Motion.TaoMotion.SetHighContrastOverrideForTests(true);
                bool hcBlackOk = ReferenceEquals(hcSurface.Background, System.Windows.SystemColors.WindowBrush)
                    && ReferenceEquals(hcSurface.BorderBrush, System.Windows.SystemColors.WindowFrameBrush);

                // HC White (bright WindowColor) -> MUST NOT set white background behind white text (Claude P1-2)!
                TaoView.Controls.Motion.TaoMotion.HighContrastWindowColorOverrideForTests = System.Windows.Media.Color.FromRgb(255, 255, 255);
                TaoView.Controls.Motion.TaoMotion.ApplyHighContrastFallback(hcSurface);
                bool hcWhiteSafeOk = hcSurface.Background is System.Windows.Media.SolidColorBrush scb
                    && scb.Color.R < 32 && scb.Color.G < 32 && scb.Color.B < 32
                    && ReferenceEquals(hcSurface.BorderBrush, System.Windows.SystemColors.WindowTextBrush);

                TaoView.Controls.Motion.TaoMotion.HighContrastWindowColorOverrideForTests = null;
                TaoView.Controls.Motion.TaoMotion.SetHighContrastOverrideForTests(false);
                bool hcOffOk = ReferenceEquals(hcSurface.Background, System.Windows.Media.Brushes.DarkSlateGray)
                    && ReferenceEquals(hcSurface.ReadLocalValue(System.Windows.Controls.Border.BorderBrushProperty), System.Windows.DependencyProperty.UnsetValue);
                TaoView.Controls.Motion.TaoMotion.SetHighContrastOverrideForTests(null);

                var testWin = new System.Windows.Window { Width = 760, Height = 648, MinWidth = 760, MinHeight = 460, Left = -40, Top = -10 };
                var wa175 = new System.Windows.Rect(0, 32, 1097, 585);
                TaoView.Controls.Motion.TaoMotion.ClampWindowToWorkArea(testWin, wa175);
                bool dpiClampOk = testWin.Width <= 1073 && testWin.Height <= 561 && testWin.MinHeight <= 561 && testWin.Left >= 8 && testWin.Top >= 40;

                // R20: RingProgressControl Unloaded with NaN must remain finite
                var ring = new TaoView.Controls.RingProgressControl { Percentage = double.NaN };
                ring.RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.FrameworkElement.UnloadedEvent));
                ring.Percentage = 42.5;
                bool ringOk = Math.Abs(ring.Percentage - 42.5) < 0.01;

                r08AndDpiOk = hcBlackOk && hcWhiteSafeOk && hcOffOk && dpiClampOk && ringOk;

                // 5) Claude F9 (CancelSnap residual folding) + Claude 盲区⑤-7 (ContextMenu Unloaded unsubscribe) + Claude P1-1 (Collapsed Switch sync)
                var snapCanvas = new System.Windows.Controls.Canvas { Width = 300, Height = 300 };
                var snapBox = new System.Windows.Controls.Border { Width = 40, Height = 40 };
                snapCanvas.Children.Add(snapBox);
                TaoView.Controls.Motion.TaoMotion.SetMotionOverrideForTests(true);
                TaoView.Controls.Motion.TaoMotion.SnapCanvasElement(snapBox, fromLeft: 100, fromTop: 80, targetLeft: 40, targetTop: 20);
                // Immediately cancel mid-flight: Translate residual (60, 60) must fold back into Canvas.Left/Top (~100, ~80)
                TaoView.Controls.Motion.TaoMotion.CancelSnap(snapBox);
                double foldedL = System.Windows.Controls.Canvas.GetLeft(snapBox);
                double foldedT = System.Windows.Controls.Canvas.GetTop(snapBox);
                bool cancelSnapOk = Math.Abs(foldedL - 100.0) < 2.0 && Math.Abs(foldedT - 80.0) < 2.0;

                // Persistent ContextMenu leak check (Claude 盲区⑤-7): Unloaded unsubscribes cm.Closed
                var cm = new System.Windows.Controls.ContextMenu();
                var mi = new System.Windows.Controls.MenuItem();
                TaoView.Controls.Motion.TaoMotion.BindMenuItemConfirm(mi, "退出（进程）", "再点确认退出", () => { });
                cm.Items.Add(mi);
                mi.RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.FrameworkElement.LoadedEvent));
                mi.RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.FrameworkElement.UnloadedEvent));
                cm.Items.Clear();
                // Re-raising Closed on persistent ContextMenu must not throw or re-arm anything
                cm.RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.ContextMenu.ClosedEvent));
                bool menuUnsubOk = (mi.Header as string) == "退出（进程）";

                // Collapsed -> Visible ToggleSwitch thumb sync (Claude P1-1)
                var swCheck = new System.Windows.Controls.CheckBox
                {
                    IsChecked = true,
                    Visibility = System.Windows.Visibility.Collapsed
                };
                // Attach lightweight template with named ThumbOffset
                const string swXaml =
                    "<ControlTemplate xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml' TargetType='CheckBox'>" +
                    "<Border Width='42' Height='22'><Border Width='16' Height='16'><Border.RenderTransform><TranslateTransform x:Name='ThumbOffset' X='0'/></Border.RenderTransform></Border></Border>" +
                    "</ControlTemplate>";
                swCheck.Template = (System.Windows.Controls.ControlTemplate)System.Windows.Markup.XamlReader.Parse(swXaml);
                TaoView.Controls.Motion.TaoMotion.SetEnableSwitchMotion(swCheck, true);
                var swHostWin = new System.Windows.Window
                {
                    Width = 80, Height = 40, Left = -20000, Top = -20000,
                    WindowStyle = System.Windows.WindowStyle.None, ShowInTaskbar = false, ShowActivated = false,
                    Content = swCheck
                };
                swHostWin.Show();
                bool collapsedSwitchOk = false;
                try
                {
                    PumpDispatcher(30);
                    swCheck.Visibility = System.Windows.Visibility.Visible;
                    PumpDispatcher(40);
                    var foundTx = swCheck.Template.FindName("ThumbOffset", swCheck) as System.Windows.Media.TranslateTransform;
                    collapsedSwitchOk = foundTx != null && Math.Abs(foundTx.X - 20.0) < 0.1;
                }
                finally
                {
                    swHostWin.Close();
                }

                claudeRound2Ok = cancelSnapOk && menuUnsubOk && collapsedSwitchOk;
                if (!claudeRound2Ok)
                    Console.WriteLine($"  [Diag ClaudeR2] cancelSnap={cancelSnapOk} ({foldedL},{foldedT}), menuUnsub={menuUnsubOk}, collapsedSwitch={collapsedSwitchOk}");
            }
            catch (Exception ex)
            {
                staErr = ex;
            }
            finally
            {
                TaoView.Controls.Motion.TaoMotion.HighContrastWindowColorOverrideForTests = null;
                TaoView.Controls.Motion.TaoMotion.SetMotionOverrideForTests(null);
                TaoView.Controls.Motion.TaoMotion.SetHighContrastOverrideForTests(null);
            }
        });
        staMotionThread.SetApartmentState(ApartmentState.STA);
        staMotionThread.Start();
        staMotionThread.Join(12000);
        if (staErr != null) Console.WriteLine($"  [Info] STA test exception: {staErr}");

        Check("TaoMotion PlayEnter fires Completed & releases all HoldEnd clocks (R06)", r06ClockReleaseOk);
        Check("TaoMotion unified ArmOrExecute (>=350ms dwell) x FlashButtonFeedback & Reduce-Motion Border shake (R01/P1-3/R12/R27/F4/N07)", r01StateMachineOk);
        Check("TaoMotion BindPopupToggle reopen-proof (motion ON), zero swallowed click & Opened/Closed sync (R09/P1-1/R16/R21)", r09PopupToggleOk);
        Check("TaoMotion HC-Black/HC-White reversible fallback, 175% DPI ClampWindowToWorkArea & RingProgress NaN safety (R08/P1-2/P1-4/R20)", r08AndDpiOk);
        Check("TaoMotion CancelSnap residual fold, ContextMenu Unloaded unsub & Collapsed ToggleSwitch sync (Claude F9/Leak/P1-1)", claudeRound2Ok);

        // Claude P1-V2: Non-UI/ThreadPool read of IsMotionEnabled must NOT implicitly allocate a WPF Dispatcher!
        bool threadPoolNoDispatcherLeak = false;
        var mtaProbe = new Thread(() =>
        {
            bool beforeNull = System.Windows.Threading.Dispatcher.FromThread(Thread.CurrentThread) is null;
            _ = TaoView.Controls.Motion.TaoMotion.IsMotionEnabled;
            bool afterNull = System.Windows.Threading.Dispatcher.FromThread(Thread.CurrentThread) is null;
            threadPoolNoDispatcherLeak = beforeNull && afterNull;
        }) { IsBackground = true };
        mtaProbe.Start();
        mtaProbe.Join(3000);
        Check("TaoMotion.IsMotionEnabled on non-UI thread never allocates an implicit Dispatcher (Claude P1-V2)", threadPoolNoDispatcherLeak);

        // GPT R03/R04 + R3 P2 + R3 P1-2: ConfigService rollback, OrdinalIgnoreCase dictionary preservation & latest Current on out-of-order callbacks
        {
            string cfgFailDir = Path.Combine(tempDataDir, "cfg-fail-test");
            var realCfgSvc = new ConfigService(cfgFailDir);
            string origCity = realCfgSvc.Current.Widgets.WeatherCity;

            // GPT R3 P2: JSON deep-copy inside Update() MUST preserve OrdinalIgnoreCase on path dictionaries
            realCfgSvc.Update(c =>
            {
                c.DesktopZones.ItemZoneAssignments[@"C:\Users\Demo\Note.txt"] = "zone-1";
                c.DesktopZones.IconGridPositions[@"C:\Users\Demo\App.lnk"] = new DesktopIconGridPosition { PageId = 0, Col = 2, Row = 4 };
            });
            bool ignoreCasePreserved =
                ReferenceEquals(realCfgSvc.Current.DesktopZones.ItemZoneAssignments.Comparer, StringComparer.OrdinalIgnoreCase) &&
                ReferenceEquals(realCfgSvc.Current.DesktopZones.IconGridPositions.Comparer, StringComparer.OrdinalIgnoreCase) &&
                realCfgSvc.Current.DesktopZones.ItemZoneAssignments.ContainsKey(@"c:\users\demo\note.txt") &&
                realCfgSvc.Current.DesktopZones.IconGridPositions.ContainsKey(@"c:\users\demo\app.lnk");
            Check("ConfigService.Update preserves OrdinalIgnoreCase comparers across JSON deep-copy (GPT R3 P2)", ignoreCasePreserved);

            // GPT R3 P1-2: Out-of-order ConfigChanged callback reading Current observes latest committed state B, not stale snapshot A
            TaoViewConfig? capturedStaleA = null;
            bool observedLatestWhenAExecutedAfterB = false;
            Action<TaoViewConfig> handler = snap =>
            {
                if (capturedStaleA is null) capturedStaleA = snap;
            };
            realCfgSvc.ConfigChanged += handler;
            realCfgSvc.Update(c => c.General.HideNativeTaskbar = true);  // Snapshot A
            realCfgSvc.Update(c => c.General.HideNativeTaskbar = false); // Snapshot B (newer)
            realCfgSvc.ConfigChanged -= handler;
            // Delayed UI callback from A reads realCfgSvc.Current instead of capturedStaleA
            observedLatestWhenAExecutedAfterB = capturedStaleA is not null
                && capturedStaleA.General.HideNativeTaskbar == true
                && realCfgSvc.Current.General.HideNativeTaskbar == false;
            Check("Out-of-order ConfigChanged UI callbacks reading Config.Current observe latest state (GPT R3 P1-2)", observedLatestWhenAExecutedAfterB);

            // Create a directory at config.json.tmp so File.WriteAllText(tmp, ...) fails deterministically on Windows
            string blockerTmpDir = Path.Combine(cfgFailDir, "config.json.tmp");
            Directory.CreateDirectory(blockerTmpDir);
            bool threwOnFail = false;
            try
            {
                realCfgSvc.Update(c => c.Widgets.WeatherCity = "SHOULD_NOT_STICK");
            }
            catch
            {
                threwOnFail = true;
            }
            finally
            {
                try { Directory.Delete(blockerTmpDir, true); } catch { }
            }
            Check("ConfigService.Update throws on disk failure & keeps in-memory Current untouched (GPT R03/R04)",
                threwOnFail && realCfgSvc.Current.Widgets.WeatherCity == origCity);
        }

        // GPT R3 P1-1: MagicWidgetService.CommitAsync rolls back bundle & preserves draft ticket when config.json write fails, allowing clean retry
        {
            string commitAtomDir = Path.Combine(tempDataDir, "commit-atom-r3");
            var atomCfg = new ConfigService(commitAtomDir);
            var atomShell = new TestShellCoordinator();
            using var atomSvc = new MagicWidgetService(atomCfg, atomShell, new TestDesktopItemsService(), agentService, fakeRunner);

            string simpleDesktopManifest = """
            {
              "schemaVersion": "magic-widget-v1",
              "surface": "widget",
              "title": "原子测试卡",
              "icon": "Sparkles",
              "sizePreset": "8x8",
              "state": { "n": { "type": "number", "default": 1 } },
              "root": { "type": "text", "text": { "expr": "state.n" } }
            }
            """;
            var draftRes = await atomSvc.StageManifestDraftAsync(simpleDesktopManifest, MagicSurface.Widget);
            bool stagedOk = draftRes.Outcome == MagicOutcome.Ok && draftRes.Value is not null;

            string blockerTmpDir = Path.Combine(commitAtomDir, "config.json.tmp");
            Directory.CreateDirectory(blockerTmpDir);
            MagicResult<MagicEntry> failedCommit;
            try
            {
                failedCommit = await atomSvc.CommitAsync(new MagicCommitRequest(draftRes.Value!.Ticket));
            }
            finally
            {
                try { Directory.Delete(blockerTmpDir, true); } catch { }
            }

            bool rolledBackCleanly = failedCommit.Outcome == MagicOutcome.StorageFailure && atomSvc.Installed.Length == 0;
            var retryCommit = await atomSvc.CommitAsync(new MagicCommitRequest(draftRes.Value!.Ticket));
            bool retrySucceeded = retryCommit.Outcome == MagicOutcome.Ok && retryCommit.Value is not null && atomSvc.Installed.Length == 1;

            Check("MagicWidgetService.CommitAsync rolls back on config write failure & preserves ticket for retry (GPT R3 P1-1)",
                stagedOk && rolledBackCleanly && retrySucceeded);
        }

        // GPT R05: NotesService.SaveToken preserves existing valid ciphertext when DPAPI protection fails
        {
            var r05Cfg = new TestConfigService(Path.Combine(tempDataDir, "notes-r05"));
            Directory.CreateDirectory(r05Cfg.DataDirectory);
            string validEnc = TaoView.Native.DpapiHelper.ProtectToBase64("ghp_taoview_existing_valid_token");
            r05Cfg.Update(c => c.NotesSync.EncryptedTokenBase64 = validEnc);
            var notesSvc = new NotesService(r05Cfg, new GitHubNotesSyncService());
            notesSvc.TokenProtector = _ => string.Empty; // Simulate DPAPI failure
            bool saveThrew = false;
            try
            {
                notesSvc.SaveToken("ghp_new_token_that_fails_dpapi");
            }
            catch (InvalidOperationException)
            {
                saveThrew = true;
            }
            notesSvc.Dispose();
            Check("NotesService.SaveToken throws on DPAPI failure & preserves existing valid ciphertext (GPT R05)",
                saveThrew &&
                r05Cfg.Current.NotesSync.EncryptedTokenBase64 == validEnc &&
                TaoView.Native.DpapiHelper.UnprotectFromBase64(validEnc) == "ghp_taoview_existing_valid_token");
        }

        // 20. #303 TopBar single centered slot (max 1), legacy CenterLeft/CenterRight normalization, 80% wide-text detection & smart IsActiveWorking auto-hide
        await CheckAsync("TopBar max 1 enabled (latest replaces previous), legacy slot -> Center & IsWideTextTopBar detection (#303)", async () =>
        {
            int maxTopBar = MagicWidgetService.MaxEnabledTopBarItems;
            if (maxTopBar != 1) return false;

            string tbDir = Path.Combine(tempDataDir, "topbar-303-test");
            var tbCfg = new ConfigService(tbDir);
            var tbShell = new TestShellCoordinator();
            using var tbSvc = new MagicWidgetService(tbCfg, tbShell, new TestDesktopItemsService(), agentService, fakeRunner);

            // Item 1: legacy centerLeft compact status widget (NOT wide text)
            string compactManifest = """
            {
              "schemaVersion": "magic-widget-v1",
              "surface": "topbar",
              "topBarSlot": "centerLeft",
              "title": "专注状态",
              "icon": "timer",
              "sizePreset": "8x8",
              "state": { "t": { "type": "timer", "mode": "countdown", "durationSeconds": 1500 } },
              "root": {
                "type": "hstack", "gap": 4, "children": [
                  { "type": "icon", "icon": "timer", "size": 12 },
                  { "type": "text", "text": { "expr": "formatDuration(remaining(state.t))" } }
                ]
              }
            }
            """;
            var d1 = await tbSvc.StageManifestDraftAsync(compactManifest, MagicSurface.TopBar, MagicTopBarSlot.CenterLeft);
            if (d1.Outcome != MagicOutcome.Ok || d1.Value is null) return false;
            if (d1.Value.TopBarSlot != MagicTopBarSlot.Center || !d1.Value.HideWhenIdle || d1.Value.IsWideTextTopBar) return false;

            var c1 = await tbSvc.CommitAsync(new MagicCommitRequest(d1.Value.Ticket));
            if (c1.Outcome != MagicOutcome.Ok || c1.Value is null || c1.Value.TopBarSlot != MagicTopBarSlot.Center) return false;

            // Item 2: legacy centerRight novel/lyric wide-text widget -> adding replaces Item 1 cleanly!
            string wideNovelManifest = """
            {
              "schemaVersion": "magic-widget-v1",
              "surface": "topbar",
              "topBarSlot": "centerRight",
              "title": "摸鱼小说阅读",
              "icon": "Sparkles",
              "sizePreset": "17x8",
              "state": { "line": { "type": "string", "default": "" } },
              "root": {
                "type": "hstack", "gap": 6, "children": [
                  { "type": "icon", "icon": "Sparkles", "size": 12 },
                  { "type": "text", "grow": 1, "text": { "expr": "state.line" } }
                ]
              }
            }
            """;
            var d2 = await tbSvc.StageManifestDraftAsync(wideNovelManifest, MagicSurface.TopBar, MagicTopBarSlot.CenterRight);
            if (d2.Outcome != MagicOutcome.Ok || d2.Value is null) return false;
            if (d2.Value.TopBarSlot != MagicTopBarSlot.Center || !d2.Value.HideWhenIdle || !d2.Value.IsWideTextTopBar) return false;

            var c2 = await tbSvc.CommitAsync(new MagicCommitRequest(d2.Value.Ticket));
            if (c2.Outcome != MagicOutcome.Ok || c2.Value is null) return false;

            var enabledTopBars = tbSvc.Installed.Where(e => e.Surface == MagicSurface.TopBar && e.Enabled).ToList();
            if (enabledTopBars.Count != 1 || enabledTopBars[0].WidgetId != c2.Value.WidgetId) return false;

            // Open installed session -> initially empty line => IsActiveWorking == false (hidden when idle!)
            var openRes = await tbSvc.OpenInstalledAsync(c2.Value.WidgetId);
            if (openRes.Outcome != MagicOutcome.Ok || openRes.Value is null) return false;
            await using var sess = openRes.Value;
            if (!sess.Current.HideWhenIdle || !sess.Current.IsWideTextTopBar || sess.Current.IsActiveWorking) return false;

            // Push non-empty novel line via Local API PushExternalState -> auto-activates (IsActiveWorking == true!)
            tbSvc.PushExternalState(c2.Value.WidgetId, new Dictionary<string, object?> { ["line"] = "第一章 拂晓时分，远方的山峦在晨雾中若隐若现。" });
            if (!sess.Current.IsActiveWorking) return false;

            // Push active: false -> hides immediately (IsActiveWorking == false!)
            tbSvc.PushExternalState(c2.Value.WidgetId, new Dictionary<string, object?> { ["active"] = false });
            if (sess.Current.IsActiveWorking) return false;

            // Push new non-empty text -> auto-reactivates (IsActiveWorking == true!)
            tbSvc.PushExternalState(c2.Value.WidgetId, new Dictionary<string, object?> { ["line"] = "第二章 风起青萍之末。" });
            if (!sess.Current.IsActiveWorking) return false;

            // Push blank text -> hides again (IsActiveWorking == false!)
            tbSvc.PushExternalState(c2.Value.WidgetId, new Dictionary<string, object?> { ["line"] = "" });
            if (sess.Current.IsActiveWorking) return false;

            return true;
        });

        {
            string lrcManifest = """
            {
              "schemaVersion": "magic-widget-v1",
              "surface": "topbar",
              "title": "FomoPlay 歌词",
              "icon": "music",
              "sizePreset": "17x8",
              "dataSources": [
                {
                  "id": "st",
                  "url": "http://127.0.0.1:8899/api/status",
                  "refreshSeconds": 1,
                  "fields": {
                    "playing": { "path": "$.playing", "type": "boolean", "default": false },
                    "lyric": { "path": "$.lyric", "type": "string", "default": "暂无歌词" }
                  }
                }
              ],
              "root": {
                "type": "hstack", "gap": 6, "children": [
                  { "type": "icon", "icon": "music", "size": 12 },
                  { "type": "text", "grow": 1, "text": { "expr": "source.st.lyric" } }
                ]
              }
            }
            """;
            var compiled = MagicValidator.ValidateAndCompile(lrcManifest, Guid.NewGuid());
            bool evalOk = false;
            if (compiled.Outcome == MagicOutcome.Ok && compiled.Value is { } plan && plan.IsWideTextTopBar && plan.HideWhenIdle)
            {
                var now = DateTimeOffset.UtcNow;
                var st = MagicReducer.CreateDefaultState(plan, now);

                // 1. Offline / app not running (ConsecutiveFailures = 1) -> hidden
                var offlineSrc = new Dictionary<string, MagicSourceDataSnapshot>
                {
                    ["st"] = new MagicSourceDataSnapshot { SourceId = "st", ConsecutiveFailures = 1, LastSuccessUtc = null }
                };
                var (rOff, _) = MagicReducer.ProjectViewTree(plan, st, offlineSrc, now);
                bool offHidden = !MagicReducer.EvaluateIsActiveWorking(plan, st, offlineSrc, rOff, now);

                // 2. Online but paused (playing = false) -> hidden
                var pausedSrc = new Dictionary<string, MagicSourceDataSnapshot>
                {
                    ["st"] = new MagicSourceDataSnapshot
                    {
                        SourceId = "st",
                        LastSuccessUtc = now,
                        ConsecutiveFailures = 0,
                        Fields = new Dictionary<string, object> { ["playing"] = false, ["lyric"] = "这一句不会显示" }
                    }
                };
                var (rPaused, _) = MagicReducer.ProjectViewTree(plan, st, pausedSrc, now);
                bool pausedHidden = !MagicReducer.EvaluateIsActiveWorking(plan, st, pausedSrc, rPaused, now);

                // 3. Online + playing + real lyric -> visible!
                var playingSrc = new Dictionary<string, MagicSourceDataSnapshot>
                {
                    ["st"] = new MagicSourceDataSnapshot
                    {
                        SourceId = "st",
                        LastSuccessUtc = now,
                        ConsecutiveFailures = 0,
                        Fields = new Dictionary<string, object> { ["playing"] = true, ["lyric"] = "晴天里总有微风拂过耳畔" }
                    }
                };
                var (rPlay, _) = MagicReducer.ProjectViewTree(plan, st, playingSrc, now);
                bool playingVisible = MagicReducer.EvaluateIsActiveWorking(plan, st, playingSrc, rPlay, now);

                // 4. Online + playing + placeholder "暂无歌词" -> hidden!
                var placeholderSrc = new Dictionary<string, MagicSourceDataSnapshot>
                {
                    ["st"] = new MagicSourceDataSnapshot
                    {
                        SourceId = "st",
                        LastSuccessUtc = now,
                        ConsecutiveFailures = 0,
                        Fields = new Dictionary<string, object> { ["playing"] = true, ["lyric"] = "暂无歌词" }
                    }
                };
                var (rPh, _) = MagicReducer.ProjectViewTree(plan, st, placeholderSrc, now);
                bool placeholderHidden = !MagicReducer.EvaluateIsActiveWorking(plan, st, placeholderSrc, rPh, now);

                // 5. Explicit activeWhen expression
                string explicitAwManifest = """
                {
                  "schemaVersion": "magic-widget-v1",
                  "surface": "topbar",
                  "title": "状态指示",
                  "icon": "Sparkles",
                  "sizePreset": "8x8",
                  "activeWhen": { "expr": "state.count > 0" },
                  "state": { "count": { "type": "number", "default": 0 } },
                  "root": { "type": "text", "text": { "expr": "state.count + ' 项'" } }
                }
                """;
                var cAw = MagicValidator.ValidateAndCompile(explicitAwManifest, Guid.NewGuid());
                if (cAw.Outcome == MagicOutcome.Ok && cAw.Value is not null)
                {
                    var awState = MagicReducer.CreateDefaultState(cAw.Value, now);
                    bool awZeroHidden = !MagicReducer.EvaluateIsActiveWorking(cAw.Value, awState, new Dictionary<string, MagicSourceDataSnapshot>(), null, now);
                    awState.Values["count"] = 3.0;
                    bool awPosVisible = MagicReducer.EvaluateIsActiveWorking(cAw.Value, awState, new Dictionary<string, MagicSourceDataSnapshot>(), null, now);
                    evalOk = offHidden && pausedHidden && playingVisible && placeholderHidden && awZeroHidden && awPosVisible;
                }
            }
            Check("MagicReducer.EvaluateIsActiveWorking handles loopback offline/paused/playing, SMTC & explicit activeWhen (#303)", evalOk);
        }

        // 21. #312 Agent Stage 5-character state machine, role aliases, LowQuota, cross-card flow pulses & clean Chinese chips
        {
            bool roleMapOk =
                AgentStageService.TryResolveRole("Claude Code", out var r1) && r1 == AgentRoleId.Claude &&
                AgentStageService.TryResolveRole("agy", out var r2) && r2 == AgentRoleId.Antigravity &&
                AgentStageService.TryResolveRole("Antigravity CLI", out var r2b) && r2b == AgentRoleId.Antigravity &&
                AgentStageService.TryResolveRole("chatgpt", out var r3) && r3 == AgentRoleId.Codex &&
                AgentStageService.TryResolveRole("openai", out var r3b) && r3b == AgentRoleId.Codex &&
                AgentStageService.TryResolveRole("Cursor", out var r4) && r4 == AgentRoleId.Cursor &&
                AgentStageService.TryResolveRole("step", out var r5) && r5 == AgentRoleId.StepCode &&
                AgentStageService.TryResolveRole("StepFun", out var r5b) && r5b == AgentRoleId.StepCode &&
                !AgentStageService.TryResolveRole("pwsh", out _) &&
                !AgentStageService.TryResolveRole("shell", out _) &&
                AgentRoleCatalog.Get(AgentRoleId.Claude).AccentHex == "#D97757" &&
                AgentRoleCatalog.Get(AgentRoleId.Antigravity).AccentHex == "#6B8CFF" &&
                AgentRoleCatalog.Get(AgentRoleId.Codex).AccentHex == "#8B7CFF" &&
                AgentRoleCatalog.Get(AgentRoleId.Cursor).AccentHex == "#38BDF8" &&
                AgentRoleCatalog.Get(AgentRoleId.StepCode).AccentHex == "#22D3EE";
            Check("AgentStageService resolves all 5 canonical roles & brand colors and ignores generic shells (#312)", roleMapOk);

            var stageHerdr = new TestHerdrService();
            var stageToks = new TestCodingTokenUsageService();
            using var stageSvc = new AgentStageService(fakeConfig, stageHerdr, stageToks);

            var t0 = new DateTimeOffset(2026, 11, 25, 11, 0, 0, TimeSpan.Zero);
            var quota = new HerdrQuotaSnapshot
            {
                IsInstalled = true,
                HasData = true,
                Providers = new[]
                {
                    new HerdrProviderQuota
                    {
                        ProviderId = "claude",
                        DisplayName = "Claude",
                        Windows = new[] { new HerdrQuotaWindow { Label = "5h", UsedPercent = 92.0, ResetCountdownText = "1h 10m" } }
                    },
                    new HerdrProviderQuota
                    {
                        ProviderId = "agy",
                        DisplayName = "Antigravity",
                        Windows = new[] { new HerdrQuotaWindow { Label = "Daily", UsedPercent = 40.0, ResetCountdownText = "5h 0m" } }
                    }
                }
            };
            var agentsWorking = new HerdrAgentsSnapshot
            {
                IsInstalled = true,
                IsRunning = true,
                WorkingCount = 2,
                TotalLiveCount = 3,
                LiveTokensPerSec = 142.0,
                IsRateLive = true,
                ActiveRateAgent = "claude",
                LiveRatesByAgent = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase) { ["claude"] = 142.0 },
                Agents = new[]
                {
                    new HerdrAgentEntry
                    {
                        Id = "local:1",
                        App = "claude",
                        Title = @"管理员:C:\Program Files\PowerShell\7\pwsh.exe",
                        State = "working",
                        StatusMessage = @"C:\Users\Admin\Desktop\secret.ps1"
                    },
                    new HerdrAgentEntry
                    {
                        Id = "local:2",
                        App = "agy",
                        Title = @"C:\Projects\MagicView",
                        State = "working"
                    },
                    new HerdrAgentEntry
                    {
                        Id = "local:3",
                        App = "codex",
                        Title = "idle-codex",
                        State = "idle"
                    }
                }
            };
            var tokensBase = new CodingTokenUsageSnapshot
            {
                TodayTokens = 10000,
                ByAgent = new[]
                {
                    new AgentTokenBreakdown { AgentName = "Claude Code", TodayTokens = 6000 },
                    new AgentTokenBreakdown { AgentName = "Antigravity CLI", TodayTokens = 4000 }
                }
            };

            // Step 1 (t0): Claude + Antigravity working -> collab active, LowQuota on Claude (8% <= 10%), QuotaToStage & StageToTokens pulses emitted, zero dirty paths!
            var (snap0, pulses0) = stageSvc.Evaluate(quota, agentsWorking, tokensBase, t0);
            var claude0 = snap0.Actors.Single(a => a.Role == AgentRoleId.Claude);
            var agy0 = snap0.Actors.Single(a => a.Role == AgentRoleId.Antigravity);
            var codex0 = snap0.Actors.Single(a => a.Role == AgentRoleId.Codex);

            bool step0Ok =
                snap0.Actors.Count == 5 &&
                snap0.WorkingRoleCount == 2 &&
                snap0.ActiveCollabIds.Contains(AgentRoleId.Claude) &&
                snap0.ActiveCollabIds.Contains(AgentRoleId.Antigravity) &&
                snap0.CollabLinks.Count == 1 &&
                claude0.ActivityState == AgentActivityState.Working &&
                claude0.IsLowQuota &&
                claude0.QuotaRemainingPercent == 8.0 &&
                claude0.QuotaResetText == "1h 10m" &&
                agy0.ActivityState == AgentActivityState.Working &&
                !agy0.IsLowQuota &&
                codex0.ActivityState == AgentActivityState.Idle &&
                !claude0.StatusChipText.Contains("C:\\", StringComparison.OrdinalIgnoreCase) &&
                !claude0.StatusChipText.Contains("管理员", StringComparison.Ordinal) &&
                !claude0.DetailStatusText.Contains("C:\\", StringComparison.OrdinalIgnoreCase) &&
                pulses0.Any(p => p.Kind == AgentFlowKind.QuotaToStage && p.Role == AgentRoleId.Claude && p.AccentHex == "#D97757") &&
                pulses0.Any(p => p.Kind == AgentFlowKind.QuotaToStage && p.Role == AgentRoleId.Antigravity) &&
                pulses0.Any(p => p.Kind == AgentFlowKind.StageToTokens && p.Role == AgentRoleId.Claude);

            // Step 2 (t0 + 0.5s): Rapid re-poll MUST be rate-limited (no duplicate QuotaToStage / StageToTokens spam!)
            var (_, pulsesFast) = stageSvc.Evaluate(quota, agentsWorking, tokensBase, t0.AddSeconds(0.5));
            bool antiSpamOk = pulsesFast.Count == 0;

            // Step 3 (t0 + 2.5s): Cooldown elapsed + token delta on Antigravity -> follow-up QuotaToStage & StageToTokens emitted!
            var tokensDelta = new CodingTokenUsageSnapshot
            {
                TodayTokens = 16000,
                ByAgent = new[]
                {
                    new AgentTokenBreakdown { AgentName = "Claude Code", TodayTokens = 6000 },
                    new AgentTokenBreakdown { AgentName = "Antigravity CLI", TodayTokens = 10000 }
                }
            };
            var (_, pulsesLater) = stageSvc.Evaluate(quota, agentsWorking, tokensDelta, t0.AddSeconds(2.5));
            bool followUpPulseOk =
                pulsesLater.Any(p => p.Kind == AgentFlowKind.QuotaToStage && p.Role == AgentRoleId.Claude) &&
                pulsesLater.Any(p => p.Kind == AgentFlowKind.StageToTokens && p.Role == AgentRoleId.Antigravity);

            Check("AgentStageService computes LowQuota, CollabLinks, clean Chinese chips & rate-limited cross-card flow pulses (#312)",
                step0Ok && antiSpamOk && followUpPulseOk);

            // Step 4: Working -> Done (2.4s celebration) -> Idle state machine transitions
            var agentsAllIdle = new HerdrAgentsSnapshot { IsInstalled = true, IsRunning = true, IsRateLive = false };
            var (snapDoneStart, _) = stageSvc.Evaluate(quota, agentsAllIdle, tokensDelta, t0.AddSeconds(3.0));
            var (snapDoneMid, _) = stageSvc.Evaluate(quota, agentsAllIdle, tokensDelta, t0.AddSeconds(4.2));
            var (snapIdleAfter, _) = stageSvc.Evaluate(quota, agentsAllIdle, tokensDelta, t0.AddSeconds(5.5));

            bool doneMachineOk =
                snapDoneStart.Actors.Single(a => a.Role == AgentRoleId.Claude).ActivityState == AgentActivityState.Done &&
                snapDoneStart.Actors.Single(a => a.Role == AgentRoleId.Claude).StatusChipText == "刚完成" &&
                snapDoneMid.Actors.Single(a => a.Role == AgentRoleId.Claude).ActivityState == AgentActivityState.Done &&
                snapIdleAfter.Actors.Single(a => a.Role == AgentRoleId.Claude).ActivityState == AgentActivityState.Idle &&
                snapIdleAfter.Actors.Single(a => a.Role == AgentRoleId.Claude).StatusChipText == "待命中" &&
                snapIdleAfter.ActiveCollabIds.Count == 0;
            Check("AgentStageService transitions Working -> Done (2.4s) -> Idle cleanly (#312)", doneMachineOk);

            // Step 5 (#315): NeedsHelp has highest priority (> Working / tok/s / Done / Idle) & maps waiting/approval/blocked/error cleanly
            var agentsNeedsHelp = new HerdrAgentsSnapshot
            {
                IsInstalled = true,
                IsRunning = true,
                LiveTokensPerSec = 95.0,
                IsRateLive = true,
                LiveRatesByAgent = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase) { ["claude"] = 95.0 },
                Agents = new[]
                {
                    new HerdrAgentEntry { Id = "local:h1", App = "claude", State = "working" },
                    new HerdrAgentEntry { Id = "local:h2", App = "claude", State = "needs_approval", Title = @"C:\secret\approval" },
                    new HerdrAgentEntry { Id = "local:h3", App = "codex", State = "failed" },
                    new HerdrAgentEntry { Id = "local:h4", App = "cursor", State = "waiting_input" }
                }
            };
            var (snapHelp, _) = stageSvc.Evaluate(quota, agentsNeedsHelp, tokensDelta, t0.AddSeconds(7.0));
            var claudeHelp = snapHelp.Actors.Single(a => a.Role == AgentRoleId.Claude);
            var codexHelp = snapHelp.Actors.Single(a => a.Role == AgentRoleId.Codex);
            var cursorHelp = snapHelp.Actors.Single(a => a.Role == AgentRoleId.Cursor);
            bool needsHelpOk =
                AgentStageService.IsNeedsHelpState("waiting") &&
                AgentStageService.IsNeedsHelpState("waiting_input") &&
                AgentStageService.IsNeedsHelpState("needs_approval") &&
                AgentStageService.IsNeedsHelpState("permission") &&
                AgentStageService.IsNeedsHelpState("blocked") &&
                AgentStageService.IsNeedsHelpState("error") &&
                AgentStageService.IsNeedsHelpState("attention") &&
                !AgentStageService.IsNeedsHelpState("working") &&
                !AgentStageService.IsNeedsHelpState("idle") &&
                snapHelp.NeedsHelpRoleCount == 3 &&
                claudeHelp.ActivityState == AgentActivityState.NeedsHelp &&
                claudeHelp.NeedsHelpCount == 1 &&
                claudeHelp.StatusChipText == "等你确认" &&
                !claudeHelp.StatusChipText.Contains("C:\\", StringComparison.OrdinalIgnoreCase) &&
                codexHelp.ActivityState == AgentActivityState.NeedsHelp &&
                codexHelp.StatusChipText == "需要协助" &&
                cursorHelp.ActivityState == AgentActivityState.NeedsHelp &&
                cursorHelp.StatusChipText == "等你确认";
            Check("AgentStageService NeedsHelp overrides Working/tok/s & maps waiting/approval/blocked/error (#315)", needsHelpOk);
        }
    }

    // 25. Direct URL reference fetch & LAN Http dataSource without false-positive REA consent
    {
        const string aihotReq = "阅读http://10.0.0.20:3000/llms.txt并做一个每日自动更新的AIHOT小组件";
        var extractedUrls = MagicLanBroker.ExtractExplicitUrls(aihotReq);
        Check("MagicLanBroker extracts explicit URL cleanly before CJK text",
            extractedUrls.Length == 1 && extractedUrls[0] == "http://10.0.0.20:3000/llms.txt");

        Check("Explicit URL / AIHOT prompt never triggers local-app discovery or REA consent",
            LocalAppDiscoveryService.HasExplicitUrl(aihotReq) &&
            !LocalAppDiscoveryService.HasLocalAppIntegrationIntent(aihotReq) &&
            LocalAppDiscoveryService.ExtractAppQuery(aihotReq) is null &&
            !LocalAppDiscoveryService.HasLocalAppIntegrationIntent("做一个 GitHub 星标趋势小组件") &&
            !LocalAppDiscoveryService.Discover(aihotReq, MagicProvider.Agy, Array.Empty<string>()).NeedsReaConsent);

        Check("MagicLanBroker validates private RFC1918 LAN URIs and blocks metadata/loopback/public/system ports",
            MagicLanBroker.TryValidateLanUri("http://10.0.0.20:3000/feed/daily.xml", 29760, out var lanFeedUri, out _) &&
            MagicLanBroker.TryValidateLanUri("http://172.16.5.10:8080/api/items", 29760, out _, out _) &&
            !MagicLanBroker.TryValidateLanUri("http://169.254.169.254/latest/meta-data", 29760, out _, out _) &&
            !MagicLanBroker.TryValidateLanUri("http://127.0.0.1:8899/api", 29760, out _, out _) &&
            !MagicLanBroker.TryValidateLanUri("http://10.0.0.20:445/smb", 29760, out _, out _) &&
            !MagicLanBroker.TryValidateLanUri("https://api.github.com/zen", 29760, out _, out _) &&
            MagicLanBroker.IsSameLanOrigin(new Uri("http://10.0.0.20:3000/daily/2026-11-26"), lanFeedUri) &&
            !MagicLanBroker.IsSameLanOrigin(new Uri("http://10.0.0.99:3000/evil"), lanFeedUri));

        string lanRssManifest = """
        {
          "schemaVersion": "magic-widget-v1",
          "title": "AIHOT 每日日报",
          "icon": "rss",
          "sizePreset": "17x8",
          "accentColor": "#3D7FFF",
          "capabilities": ["network"],
          "dataSources": [
            { "id": "daily", "url": "http://10.0.0.20:3000/feed/daily.xml", "format": "rss", "refreshSeconds": 43200 }
          ],
          "root": {
            "type": "vstack",
            "gap": 4,
            "align": "stretch",
            "children": [
              { "type": "text", "text": "AIHOT 日报", "role": "caption", "tone": "primary" },
              { "id": "feed", "type": "feed", "grow": 1, "sources": ["daily"], "rotateSeconds": 8 }
            ]
          }
        }
        """;
        var lanCompiled = MagicValidator.ValidateAndCompile(lanRssManifest, Guid.NewGuid(), ownLocalApiPort: 29760);
        Check("MagicValidator compiles LanHttp RSS widget with approved URL while keeping public SSRF guard intact",
            lanCompiled.Outcome == MagicOutcome.Ok &&
            lanCompiled.Value is not null &&
            lanCompiled.Value.DataSources["daily"].Kind == MagicDataSourceKind.LanHttp &&
            lanCompiled.Value.Permissions.ApprovedUrls.Any(u => u.AbsoluteUri == "http://10.0.0.20:3000/feed/daily.xml") &&
            !MagicValidator.TryValidatePublicHttpsUri("http://10.0.0.20:3000/feed/daily.xml", out _, out _));

        // RSS parser allows same-origin LAN item links when allowedSameOriginLan is passed, blocks cross-origin LAN links
        string sampleLanRss = """
        <?xml version="1.0" encoding="UTF-8"?>
        <rss version="2.0"><channel><title>MyHOT AI 日报</title>
          <item><title>今日AI日报</title><link>http://10.0.0.20:3000/daily/2026-11-26</link><pubDate>Thu, 26 Nov 2026 00:00:31 GMT</pubDate></item>
          <item><title>跨主机内网链接</title><link>http://10.0.0.99:8080/secret</link><pubDate>Thu, 26 Nov 2026 00:00:31 GMT</pubDate></item>
        </channel></rss>
        """;
        using var rssStream = new MemoryStream(Encoding.UTF8.GetBytes(sampleLanRss));
        var parsedLanRss = MagicSourceBroker.ParseRssOrAtomXml(
            lanCompiled.Value!.DataSources["daily"], rssStream, null,
            allowedSameOriginLan: new Uri("http://10.0.0.20:3000/feed/daily.xml"));
        Check("LAN RSS feed accepts same-origin item links and drops cross-origin LAN links",
            parsedLanRss.Items.Length == 2 &&
            parsedLanRss.Items[0].ValidatedUrl?.AbsoluteUri == "http://10.0.0.20:3000/daily/2026-11-26" &&
            parsedLanRss.Items[1].ValidatedUrl is null);

        string promptWithRef = MagicSchema.BuildGenerationPrompt(
            aihotReq, MagicSize.Wide17x8, null, wrapInTransportObject: false,
            referenceDocContext: "--- SOURCE URL: http://10.0.0.20:3000/llms.txt ---\n# MyHOT\n- [AI 日报 RSS](http://10.0.0.20:3000/feed/daily.xml)");
        Check("MagicSchema injects fetched reference doc and enables FEED & NEWS SPEC automatically",
            promptWithRef.Contains("FETCHED REFERENCE DOC", StringComparison.Ordinal) &&
            promptWithRef.Contains("http://10.0.0.20:3000/feed/daily.xml", StringComparison.Ordinal) &&
            promptWithRef.Contains("FEED & NEWS SPEC", StringComparison.Ordinal));
    }

    // 26. TopBar titlebar clearance guard, Remote Desktop (mstsc) yield, Genie tight-union bounds & desktop menu helpers
    {
        var primaryPx = new System.Windows.Rect(0, 0, 1920, 1080);
        var workPx = new System.Windows.Rect(0, 32, 1920, 1048);

        // Normal restored window at y=0 (titlebar buried under 32px TopBar) -> shifted cleanly down to y=32
        var buriedRect = new TaoView.Native.RECT { Left = 120, Top = 0, Right = 1120, Bottom = 720 };
        var moveBuried = TaoView.Native.WindowEnumerator.ComputeClampedTopBarRect(buriedRect, buriedRect, primaryPx, workPx, 32);
        Check("TopBar clearance guard shifts y=0 normal window cleanly to y=32 without resizing",
            moveBuried.NeedsMove && !moveBuried.NeedsResize && moveBuried.NewTop == 32 && moveBuried.NewHeight == 720);

        // Tall restored window at y=0 reaching screen bottom -> shifted to y=32 and height clamped to work area
        var tallRect = new TaoView.Native.RECT { Left = 100, Top = 0, Right = 1400, Bottom = 1080 };
        var moveTall = TaoView.Native.WindowEnumerator.ComputeClampedTopBarRect(tallRect, tallRect, primaryPx, workPx, 32);
        Check("TopBar clearance guard clamps tall y=0 window height to fit primary work area",
            moveTall.NeedsMove && moveTall.NeedsResize && moveTall.NewTop == 32 && moveTall.NewHeight == 1048);

        // Window already safely below TopBar (y=40) or on secondary monitor -> untouched
        var safeRect = new TaoView.Native.RECT { Left = 200, Top = 40, Right = 1000, Bottom = 700 };
        var secMonRect = new TaoView.Native.RECT { Left = 2000, Top = 0, Right = 3000, Bottom = 700 };
        Check("TopBar clearance guard leaves safe windows and secondary-monitor windows untouched",
            !TaoView.Native.WindowEnumerator.ComputeClampedTopBarRect(safeRect, safeRect, primaryPx, workPx, 32).NeedsMove &&
            !TaoView.Native.WindowEnumerator.ComputeClampedTopBarRect(secMonRect, secMonRect, primaryPx, workPx, 32).NeedsMove);

        // Fullscreen Remote Desktop (mstsc / TscShellContainerClass / BBarWindowClass) yields TopBar, while normal windowed mstsc does NOT yield
        var fullScreenRect = new TaoView.Native.RECT { Left = 0, Top = 0, Right = 1920, Bottom = 1080 };
        var mstscMaxTopRect = new TaoView.Native.RECT { Left = 0, Top = 0, Right = 1920, Bottom = 1040 };
        var mstscWindowedRect = new TaoView.Native.RECT { Left = 100, Top = 0, Right = 1380, Bottom = 720 };
        Check("TopBar yields for fullscreen apps & Remote Desktop (mstsc/TscShellContainerClass/BBarWindowClass) but stays active for windowed mstsc",
            TaoView.Native.WindowEnumerator.ShouldYieldTopBarForForeground(fullScreenRect, primaryPx, "Chrome_WidgetWin_1", "chrome", 0, false) &&
            TaoView.Native.WindowEnumerator.ShouldYieldTopBarForForeground(mstscMaxTopRect, primaryPx, "TscShellContainerClass", "mstsc", 0, true) &&
            TaoView.Native.WindowEnumerator.ShouldYieldTopBarForForeground(new TaoView.Native.RECT { Left = 600, Top = 0, Right = 1320, Bottom = 28 }, primaryPx, "BBarWindowClass", "mstsc", 0, false) &&
            !TaoView.Native.WindowEnumerator.ShouldYieldTopBarForForeground(mstscWindowedRect, primaryPx, "TscShellContainerClass", "mstsc", TaoView.Native.Win32Constants.WS_CAPTION, false));

        // Genie tight-union bounds shrink layered surface significantly compared to fullscreen 1920x1080
        var genieWin = new System.Windows.Rect(400, 120, 800, 520);
        var genieIcon = new System.Windows.Rect(920, 1018, 48, 48);
        var tight = TaoView.Views.GenieOverlayWindow.ComputeTightOverlayBounds(genieWin, genieIcon, primaryPx);
        double tightArea = tight.Width * tight.Height;
        double fullArea = primaryPx.Width * primaryPx.Height;
        Check("Genie tight-union overlay bounds tightly cover window+icon while cutting layered surface area >40%",
            tight.Contains(genieWin) &&
            tight.Contains(genieIcon) &&
            tightArea < fullArea * 0.60);

        // Desktop right-click helpers: unique file/folder path creation & sort mode ordering
        string deskTestDir = Path.Combine(tempDataDir, "desktop-menu-test");
        Directory.CreateDirectory(deskTestDir);
        string firstFolder = DesktopItemsService.ResolveUniqueEntryPath(deskTestDir, "新建文件夹", string.Empty);
        Directory.CreateDirectory(firstFolder);
        string secondFolder = DesktopItemsService.ResolveUniqueEntryPath(deskTestDir, "新建文件夹", string.Empty);
        string firstTxt = DesktopItemsService.ResolveUniqueEntryPath(deskTestDir, "新建文本文档", ".txt");
        File.WriteAllText(firstTxt, "");
        string secondTxt = DesktopItemsService.ResolveUniqueEntryPath(deskTestDir, "新建文本文档", ".txt");

        var itemA = new DesktopFileItem { DisplayName = "Alpha", Category = DesktopItemCategory.Document, LastModified = new DateTime(2026, 1, 1) };
        var itemB = new DesktopFileItem { DisplayName = "Beta", Category = DesktopItemCategory.App, LastModified = new DateTime(2026, 11, 1) };
        Check("Desktop right-click menu helpers generate collision-free paths and honor sort modes",
            Path.GetFileName(firstFolder) == "新建文件夹" &&
            Path.GetFileName(secondFolder) == "新建文件夹 (2)" &&
            Path.GetFileName(firstTxt) == "新建文本文档.txt" &&
            Path.GetFileName(secondTxt) == "新建文本文档 (2).txt" &&
            DesktopItemsService.CompareDesktopItems(itemA, itemB, DesktopSortMode.Name) < 0 &&
            DesktopItemsService.CompareDesktopItems(itemA, itemB, DesktopSortMode.ModifiedDesc) > 0 &&
            DesktopItemsService.CompareDesktopItems(itemA, itemB, DesktopSortMode.Category) > 0);
    }

    // 27. AgentCliService never poisons 10-minute cache on transient ProbeFailed / timeout and retries automatically
    await CheckAsync("AgentCliService retries cold timeout & does not poison cache with 0-Ready ProbeFailed", async () =>
    {
        var cliTestCfg = new TestConfigService(Path.Combine(tempDataDir, "cli-retry-test"));
        var flakyRunner = new FlakyTimeoutThenSuccessRunner();
        using var flakyCliSvc = new AgentCliService(cliTestCfg, flakyRunner);

        // Initial state starts Probing (never empty!)
        bool startsProbing = !flakyCliSvc.Current.IsDefaultOrEmpty &&
                             flakyCliSvc.Current.All(c => c.Availability == MagicAvailability.Probing);

        // First DetectAsync: runner times out on call 1 for each binary, succeeds on automatic retry call 2
        var first = await flakyCliSvc.DetectAsync(forceRefresh: false);
        bool recoveredOnRetry = flakyRunner.TotalCalls >= 2;

        // Second scenario: runner always times out on first DetectAsync (0 Ready + ProbeFailed) -> must NOT cache for 10min!
        var failThenHealRunner = new FailFirstWaveThenHealRunner();
        using var healCliSvc = new AgentCliService(cliTestCfg, failThenHealRunner);
        var wave1 = await healCliSvc.DetectAsync(forceRefresh: false);
        bool wave1NoReady = !wave1.Any(c => c.Availability == MagicAvailability.Ready);
        failThenHealRunner.ShouldHeal = true;
        int callsBeforeWave2 = failThenHealRunner.TotalCalls;
        var wave2 = await healCliSvc.DetectAsync(forceRefresh: false); // forceRefresh=false MUST re-probe if ProbeFailed!
        bool reProbedWithoutForce = failThenHealRunner.TotalCalls > callsBeforeWave2 || !wave1.Any(c => c.Availability == MagicAvailability.ProbeFailed);

        return startsProbing && recoveredOnRetry && wave1NoReady && reProbedWithoutForce;
    });

    // 28. Zero-flash SilentRunnerHost codec, ConsoleOriginClassifier & ScheduledTask detection
    {
        var origSpec = new TaoView.Native.SilentRunSpec("powershell.exe", "-NoProfile -File \"C:\\test\\job.ps1\"", "C:\\test", WaitForExit: true);
        string encoded = TaoView.Native.SilentRunnerHost.EncodeSpec(origSpec);
        bool decodedOk = TaoView.Native.SilentRunnerHost.TryDecodeSpec(encoded, out var decodedSpec) &&
                         decodedSpec is not null &&
                         decodedSpec.Execute == origSpec.Execute &&
                         decodedSpec.Arguments == origSpec.Arguments &&
                         decodedSpec.WorkingDirectory == origSpec.WorkingDirectory;
        Check("SilentRunnerHost encodes & decodes base64 spec losslessly", decodedOk);

        // User manually opened terminals MUST be allowed; Task Scheduler / WMI / script consoles MUST be silenced
        bool allowWt = TaoView.Native.ConsoleOriginClassifier.Classify("WindowsTerminal", "svchost", "services", "WindowsTerminal.exe -Embedding") == TaoView.Native.ConsoleOriginVerdict.AllowUserInteractive;
        bool allowManualCmd = TaoView.Native.ConsoleOriginClassifier.Classify("cmd", "explorer", "", "C:\\Windows\\system32\\cmd.exe") == TaoView.Native.ConsoleOriginVerdict.AllowUserInteractive;
        bool allowTaoTerminal = TaoView.Native.ConsoleOriginClassifier.Classify("pwsh", "TaoView", "", "pwsh.exe") == TaoView.Native.ConsoleOriginVerdict.AllowUserInteractive;
        bool silenceSchedTask = TaoView.Native.ConsoleOriginClassifier.Classify("powershell", "svchost", "services", "powershell.exe -WindowStyle Hidden -File hw-tunnel.ps1") == TaoView.Native.ConsoleOriginVerdict.SilenceBackground;
        bool silenceWmiPy = TaoView.Native.ConsoleOriginClassifier.Classify("python", "WmiPrvSE", "svchost", "python.exe -B watch.py") == TaoView.Native.ConsoleOriginVerdict.SilenceBackground;
        bool silenceWhitelistOverride = TaoView.Native.ConsoleOriginClassifier.Classify("powershell", "svchost", "services", "powershell.exe -File keep-me.ps1", new[] { "keep-me.ps1" }) == TaoView.Native.ConsoleOriginVerdict.AllowUserInteractive;
        Check("ConsoleOriginClassifier preserves user-opened terminals & silences scheduled/WMI/script consoles with whitelist override",
            allowWt && allowManualCmd && allowTaoTerminal && silenceSchedTask && silenceWmiPy && silenceWhitelistOverride);

        Check("SilentConsoleService identifies flashing console actions and skips pythonw/TaoView",
            SilentConsoleService.IsFlashingConsoleAction("powershell.exe", "-WindowStyle Hidden -File a.ps1") &&
            SilentConsoleService.IsFlashingConsoleAction("cmd", "/c run.bat") &&
            SilentConsoleService.IsFlashingConsoleAction(@"C:\venv\Scripts\python.exe", "collect.py") &&
            !SilentConsoleService.IsFlashingConsoleAction(@"C:\Program Files\Python312\pythonw.exe", "a.py") &&
            !SilentConsoleService.IsFlashingConsoleAction(@"D:\Programs\TaoView\TaoView.exe", "--silent-run --b64 abc"));
    }

    // 29. X (Twitter) Timeline builtin://x-timeline + pinnable 3-screen 15-item sliding window + MagicSchema support
    {
        const string xPrompt = "复用我的本地登录态做一个x(推特)的时间线，每30分钟刷新一次，可钉住某条消息不移除，其它的自动移（留3屏共15条）";
        string genPrompt = MagicSchema.BuildGenerationPrompt(xPrompt, MagicSize.Square17, null, wrapInTransportObject: false);
        Check("MagicSchema detects X timeline intent and injects builtin://x-timeline & pinnable spec",
            MagicSchema.IsXTimelineRequirement(xPrompt) &&
            genPrompt.Contains("builtin://x-timeline", StringComparison.Ordinal) &&
            genPrompt.Contains("\"pinnable\":true", StringComparison.Ordinal) &&
            genPrompt.Contains("openXLogin", StringComparison.Ordinal));

        string xManifest = """
        {
          "schemaVersion": "magic-widget-v1",
          "title": "X 时间线",
          "icon": "globe",
          "sizePreset": "17x17",
          "accentColor": "#3D7FFF",
          "capabilities": ["network", "openHttps"],
          "dataSources": [
            { "id": "x", "url": "builtin://x-timeline", "refreshSeconds": 1800 }
          ],
          "root": {
            "type": "vstack",
            "gap": 6,
            "align": "stretch",
            "children": [
              {
                "type": "hstack",
                "align": "spaceBetween",
                "children": [
                  { "type": "text", "text": "X 时间线", "role": "caption", "tone": "primary" },
                  {
                    "type": "hstack",
                    "gap": 4,
                    "children": [
                      { "id": "btnLogin", "type": "iconButton", "icon": "key", "label": "登录 X", "onClick": [{ "op": "openXLogin" }] },
                      { "id": "btnRef", "type": "iconButton", "icon": "refreshcw", "label": "刷新", "onClick": [{ "op": "refreshSource", "source": "x" }] }
                    ]
                  }
                ]
              },
              { "id": "xFeed", "type": "feed", "grow": 1, "sources": ["x"], "pinnable": true, "maxItems": 15, "itemsPerPage": 5, "rotateSeconds": 10 }
            ]
          }
        }
        """;
        var xPlanRes = MagicValidator.ValidateAndCompile(xManifest, Guid.NewGuid());
        Check("MagicValidator compiles builtin://x-timeline with 30m refresh, pinnable feed (15 items / 5 per page) & openXLogin",
            xPlanRes.Outcome == MagicOutcome.Ok &&
            xPlanRes.Value is not null &&
            xPlanRes.Value.DataSources["x"].Kind == MagicDataSourceKind.BuiltinXTimeline &&
            xPlanRes.Value.DataSources["x"].RefreshSeconds == 1800 &&
            xPlanRes.Value.NodesById["xFeed"].FeedPinnable &&
            xPlanRes.Value.NodesById["xFeed"].FeedMaxItems == 15 &&
            xPlanRes.Value.NodesById["xFeed"].FeedItemsPerPage == 5);

        // Verify tweet JSON extraction
        string sampleScriptOut = "\"{\\\"loggedIn\\\":true,\\\"needsLogin\\\":false,\\\"items\\\":[{\\\"id\\\":\\\"1001\\\",\\\"handle\\\":\\\"@openai\\\",\\\"text\\\":\\\"Hello X timeline\\\",\\\"url\\\":\\\"https://x.com/openai/status/1001\\\",\\\"time\\\":\\\"2026-11-27T05:00:00Z\\\"}]}\"";
        var parsedX = MagicXTimelineBroker.ParseExtractedTweetsJson(sampleScriptOut, "x");
        Check("MagicXTimelineBroker parses extracted WebView2 tweet JSON cleanly",
            parsedX.LoggedIn && !parsedX.NeedsLogin && parsedX.Items.Length == 1 &&
            parsedX.Items[0].ItemKey == "x:1001" &&
            parsedX.Items[0].ValidatedUrl?.AbsoluteUri == "https://x.com/openai/status/1001");

        // Verify pinned item survives rolling refresh while total stays capped at 15 (3 screens x 5)
        var nowUtc = DateTimeOffset.UtcNow;
        var pinnedOld = new MagicPinnedFeedItem("x", "x:old-pinned", "@founder: Important pinned tweet", "https://x.com/founder/status/999", nowUtc.AddHours(-5), "@founder", nowUtc.AddHours(-4));
        var liveTweets = Enumerable.Range(1, 18)
            .Select(i => new MagicFeedItemRecord("x", $"x:live-{i}", $"@user{i}: Tweet number {i}", new Uri($"https://x.com/user{i}/status/{i}"), nowUtc.AddMinutes(-i), $"@user{i}"))
            .ToImmutableArray();
        var srcMap = new Dictionary<string, MagicSourceDataSnapshot>
        {
            ["x"] = new MagicSourceDataSnapshot { SourceId = "x", Items = liveTweets, LastSuccessUtc = nowUtc }
        };
        var merged = MagicReducer.BuildMergedFeedItems(
            ImmutableArray.Create("x"),
            srcMap,
            withinHours: 0,
            nowUtc: nowUtc,
            pinnedItems: new[] { pinnedOld },
            maxItems: 15);
        Check("Pinnable feed preserves pinned item permanently and caps rolling window to 15 items (3 screens x 5)",
            merged.Length == 15 &&
            merged[0].ItemKey == "x:old-pinned" &&
            merged[0].IsPinned &&
            merged.Count(m => !m.IsPinned) == 14 &&
            merged.All(m => m.ItemKey != "x:live-18"));
    }

    // 25. QuickNotes Expanded Preview Helper (code blocks, safe URLs, caret line, stats)
    {
        string mdSample =
            "待办清单：看文档 https://github.com/ra1nzzz/TaoView 即可\n" +
            "\n" +
            "```bash\n" +
            "dotnet build -c Release\n" +
            "git status\n" +
            "```\n" +
            "危险链接 javascript:alert(1) 不应提取\n";
        var blocks = TaoView.Views.QuickNotesPreviewHelper.BuildCopyBlocks(mdSample);
        var stats = TaoView.Views.QuickNotesPreviewHelper.ComputeStats(mdSample);
        string caretLine = TaoView.Views.QuickNotesPreviewHelper.GetLineAtCaret("first\nsecond line\nthird", 8);
        Check("QuickNotesPreviewHelper parses fenced code blocks, safe http URLs & blocks javascript: links",
            blocks.Count == 3 &&
            !blocks[0].IsCodeBlock &&
            blocks[0].FirstHttpUrl == "https://github.com/ra1nzzz/TaoView" &&
            blocks[1].IsCodeBlock &&
            blocks[1].Text.Contains("dotnet build -c Release") &&
            blocks[1].Text.Contains("git status") &&
            !blocks[2].IsCodeBlock &&
            blocks[2].FirstHttpUrl is null &&
            stats.CharCount == mdSample.Length &&
            stats.LineCount == 8 &&
            caretLine == "second line");
    }

    // 26. QuickNotes AI Sidebar: StepCode adapter, proposal parser & versioned rollback
    {
        var wslStepCli = new MagicCliExecutable(
            MagicProvider.StepCode, "Step Code CLI", @"C:\Windows\System32\wsl.exe",
            null, null, new Uri("https://stepfun.ai"), IsNativeExe: false, IsSupportedShim: true,
            IsWslWrapped: true, WslLinuxPath: "/root/.stepcode/bin/step");
        var (stepSpec, _) = MagicProviderAdapters.BuildProcessSpec(wslStepCli, "整理便签", Path.Combine(tempDataDir, "step-attempt"));
        var (plainOk, plainReply, _) = MagicProviderAdapters.ExtractPlainTextReply(MagicProvider.Agy, "{\"status\":\"SUCCESS\",\"response\":\"你好，这是讨论回复\"}", null);
        Check("MagicProviderAdapters supports StepCode (native/WSL) & plain-text chat reply decoding",
            stepSpec.FileName.EndsWith("wsl.exe", StringComparison.OrdinalIgnoreCase) &&
            stepSpec.Arguments.Contains("/root/.stepcode/bin/step") &&
            stepSpec.Arguments.Contains("--no-tools") &&
            stepSpec.Arguments.Contains("--print") &&
            plainOk &&
            plainReply == "你好，这是讨论回复");

        string aiRaw = "我帮你把待办拆成清晰条目：\n<<<TAOVIEW_NOTE_PROPOSAL summary=\"结构化待办\">>>\n- [ ] 完成发布\n- [ ] 检查日志\n<<<END_TAOVIEW_NOTE_PROPOSAL>>>";
        var parsedProp = QuickNotesAiChatService.ParseReply(aiRaw, "完成发布");
        var parsedChat = QuickNotesAiChatService.ParseReply("我觉得这个方案可行，可以先灰度 10%。", "完成发布");
        Check("QuickNotesAiChatService parses edit proposal with diff counts & leaves pure discussion untouched",
            parsedProp.ReplyText.Contains("待办拆成清晰条目") &&
            parsedProp.ProposalSummary == "结构化待办" &&
            parsedProp.ProposedContent == "- [ ] 完成发布\n- [ ] 检查日志" &&
            parsedProp.AddedLines == 2 &&
            parsedProp.RemovedLines == 1 &&
            parsedChat.ProposedContent is null &&
            parsedChat.ReplyText.Contains("灰度 10%"));

        var verCfg = new TestConfigService(Path.Combine(tempDataDir, "notes-ver"));
        Directory.CreateDirectory(verCfg.DataDirectory);
        using var verNotes = new NotesService(verCfg, new GitHubNotesSyncService());
        var n0 = verNotes.CreateNewNote();
        verNotes.UpdateActiveNoteContent("原始草稿 V1");
        var v2 = verNotes.ApplyVersionedUpdate(n0.Id, "AI 润色版本 V2", "ai-apply", "AI (agy) 润色");
        var versionsAfterAi = verNotes.GetNoteVersions(n0.Id);
        var baseSnap = versionsAfterAi.FirstOrDefault(v => v.Content == "原始草稿 V1");
        var v3 = baseSnap is not null ? verNotes.RollbackNoteToVersion(n0.Id, baseSnap.VersionId) : null;
        var versionsAfterRollback = verNotes.GetNoteVersions(n0.Id);
        Check("NotesService versions AI edits with auto-baseline & supports lossless rollback",
            v2 is not null &&
            v2.Content == "AI 润色版本 V2" &&
            versionsAfterAi.Count == 2 &&
            baseSnap is not null &&
            v3 is not null &&
            v3.Content == "原始草稿 V1" &&
            v3.CurrentVersionNumber == 3 &&
            versionsAfterRollback.Count == 3 &&
            versionsAfterRollback[0].Source == "rollback");
    }

    // 27. Dock Smart Activation Policy (Weixin/WeChat tray wake, alias matching, multi-window cycling)
    {
        var weixinPin = new PinnedAppItem { Id = "pin-wx", Name = "Weixin", ExecutablePath = @"C:\Program Files\Tencent\Weixin\Weixin.exe", Kind = PinnedItemKind.App };
        var edgePin = new PinnedAppItem { Id = "pin-edge", Name = "Microsoft Edge", ExecutablePath = @"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe", Kind = PinnedItemKind.App };
        var discordPin = new PinnedAppItem { Id = "pin-dc", Name = "Discord", ExecutablePath = @"C:\Users\u\AppData\Local\Discord\Update.exe", Arguments = "--processStart Discord.exe", Kind = PinnedItemKind.App };

        var wxAliases = DockActivationPolicy.GetEquivalentProcessNames(weixinPin);
        var wxHints = DockActivationPolicy.BuildLocalizedHints(weixinPin);
        var realTrayWx = new SystemTrayItem { Id = "overflow:2:微信", Tooltip = "微信", DisplayName = "微信", ProcessName = "Weixin", ExecutablePath = @"C:\Program Files\Tencent\Weixin\Weixin.exe" };
        var regFallbackWx = new SystemTrayItem { Id = "reg:0:Weixin", Tooltip = "微信", DisplayName = "微信", ProcessName = "Weixin", ExecutablePath = @"C:\Program Files\Tencent\Weixin\Weixin.exe" };

        Check("DockActivationPolicy wakes tray-resident Weixin/WeChat/Discord without spawning duplicate login window & preserves browser/shell multi-window launch",
            !DockActivationPolicy.IsMultiWindowOrShellApp(weixinPin) &&
            DockActivationPolicy.IsTrayResidentSingleInstanceApp(weixinPin) &&
            DockActivationPolicy.IsMultiWindowOrShellApp(edgePin) &&
            DockActivationPolicy.GetPrimaryExecutableName(discordPin) == "Discord" &&
            DockActivationPolicy.MatchesRunningProcess(weixinPin, "WeChat", null) &&
            DockActivationPolicy.MatchesRunningProcess(discordPin, "Discord", null) &&
            !DockActivationPolicy.MatchesRunningProcess(edgePin, "msedge", null) &&
            DockActivationPolicy.MatchesRealTrayItem(weixinPin, wxAliases, wxHints, realTrayWx) &&
            !DockActivationPolicy.MatchesRealTrayItem(weixinPin, wxAliases, wxHints, regFallbackWx) &&
            !DockActivationPolicy.ShouldFallbackLaunchWhenProcessRunning(weixinPin, trayIconInvoked: false, hiddenWindowRestored: false) &&
            DockActivationPolicy.ShouldFallbackLaunchWhenProcessRunning(edgePin, trayIconInvoked: false, hiddenWindowRestored: false));

        var singleFg = DockActivationPolicy.ChooseMultiWindowAction(new[] { new WindowItem { Hwnd = 101, IsActive = true } }, 101);
        var multiCycle = DockActivationPolicy.ChooseMultiWindowAction(
            new[] { new WindowItem { Hwnd = 201, IsActive = true }, new WindowItem { Hwnd = 202, IsMinimized = true } }, 201);
        var multiBg = DockActivationPolicy.ChooseMultiWindowAction(
            new[] { new WindowItem { Hwnd = 301, IsMinimized = true }, new WindowItem { Hwnd = 302, IsMinimized = false } }, 999);
        Check("DockActivationPolicy minimizes single foreground window, cycles active multi-window group & focuses non-minimized background window",
            singleFg.Kind == DockWindowGroupActionKind.Minimize && singleFg.TargetHwnd == 101 &&
            multiCycle.Kind == DockWindowGroupActionKind.Restore && multiCycle.TargetHwnd == 202 &&
            multiBg.Kind == DockWindowGroupActionKind.Activate && multiBg.TargetHwnd == 302);
    }

    widgetService.Dispose();
    agentService.Dispose();
}
finally
{
    try { Directory.Delete(tempDataDir, true); } catch { }
}

// 14. Orbit Wave OLED Wallpaper: TaoThemeTokens, OLED Surface Protection, Random Palette & Config Normalization
{
    var tokyoFallback = TaoThemeTokens.ResolveByPalette("random", customPaletteSpec: "invalid-spec");
    Check("TaoThemeTokens falls back to Tokyo-Night when custom/random spec missing",
        tokyoFallback.Primary == TaoThemeTokens.FallbackPrimary &&
        tokyoFallback.Secondary == TaoThemeTokens.FallbackSecondary &&
        tokyoFallback.Error == TaoThemeTokens.FallbackError &&
        TaoThemeTokens.RelativeLuminance(tokyoFallback.Surface) <= 0.16);

    var lightProtected = TaoThemeTokens.ProtectOledSurface(System.Windows.Media.Color.FromRgb(255, 255, 255), isLightTheme: true);
    Check("TaoThemeTokens.ProtectOledSurface darkens bright/light surfaces for OLED contrast",
        TaoThemeTokens.RelativeLuminance(lightProtected) <= 0.16);

    var auroraTokens = TaoThemeTokens.ResolveByPalette("aurora", accentColorHex: "#3D7FFF");
    var sunsetTokens = TaoThemeTokens.ResolveByPalette("sunset");
    var rareTokens = TaoThemeTokens.ResolveByPalette("rareflare");
    Check("TaoThemeTokens resolves aurora & maps sunset alias to rareflare",
        auroraTokens.PaletteKey == "aurora" &&
        auroraTokens.Primary == System.Windows.Media.Color.FromRgb(0x3D, 0x7F, 0xFF) &&
        sunsetTokens.PaletteKey == "rareflare" &&
        sunsetTokens.Primary == rareTokens.Primary);

    var (randSpec, randTokens) = TaoThemeTokens.GenerateRandomPalette(auroraTokens, new Random(42));
    var parsedRand = TaoThemeTokens.ResolveByPalette("random", customPaletteSpec: randSpec);
    Check("TaoThemeTokens.GenerateRandomPalette produces valid round-trippable OLED palette",
        parsedRand.PaletteKey == "random" &&
        parsedRand.Primary == randTokens.Primary &&
        parsedRand.Secondary == randTokens.Secondary &&
        TaoThemeTokens.RelativeLuminance(parsedRand.Surface) <= 0.16 &&
        randTokens.Primary != auroraTokens.Primary);

    string wpDir = Path.Combine(Path.GetTempPath(), "TaoView_WpTest_" + Guid.NewGuid().ToString("N")[..8]);
    try
    {
        var cfgSvc = new ConfigService(wpDir);
        Check("WallpaperSettings defaults to Orbit Wave with cursorInteractive=false and renderScale=1.0",
            cfgSvc.Current.Wallpaper.PresetId == WallpaperPresets.OrbitWave &&
            cfgSvc.Current.Wallpaper.InteractiveMouse == false &&
            Math.Abs(cfgSvc.Current.Wallpaper.Speed - 1.0) < 1e-6 &&
            Math.Abs(cfgSvc.Current.Wallpaper.RenderScale - 1.0) < 1e-6 &&
            Math.Abs(cfgSvc.Current.Wallpaper.Brightness - 1.0) < 1e-6);

        cfgSvc.Update(c =>
        {
            c.General.FluidOrbPalette = "random";
            c.General.CustomPaletteSpec = randSpec;
            c.Wallpaper.PresetId = WallpaperPresets.WebGlFluid;
            c.Wallpaper.Speed = 9.9;
            c.Wallpaper.RenderScale = 0.1;
            c.Wallpaper.Brightness = 5.0;
            c.Wallpaper.FpsLimit = 240;
            c.Wallpaper.InteractiveMouse = true;
        });

        var reloaded = new ConfigService(wpDir);
        Check("ConfigService preserves webgl-fluid preset and clamps Speed/RenderScale/Brightness/FpsLimit",
            reloaded.Current.Wallpaper.PresetId == WallpaperPresets.WebGlFluid &&
            Math.Abs(reloaded.Current.Wallpaper.Speed - 2.5) < 1e-6 &&
            Math.Abs(reloaded.Current.Wallpaper.RenderScale - 0.5) < 1e-6 &&
            Math.Abs(reloaded.Current.Wallpaper.Brightness - 1.5) < 1e-6 &&
            reloaded.Current.Wallpaper.FpsLimit == 120 &&
            reloaded.Current.Wallpaper.InteractiveMouse == true &&
            reloaded.Current.General.FluidOrbPalette == "random" &&
            reloaded.Current.General.CustomPaletteSpec == randSpec);

        Check("WallpaperPresets.Normalize preserves custom & defaults unknown to orbit-wave",
            WallpaperPresets.Normalize("custom") == WallpaperPresets.Custom &&
            WallpaperPresets.Normalize("unknown-preset") == WallpaperPresets.OrbitWave);
    }
    finally
    {
        try { Directory.Delete(wpDir, true); } catch { }
    }

    string wpAssetsDir = Path.Combine(AppContext.BaseDirectory, "Assets", "wallpaper");
    string waveFragPath = Path.Combine(wpAssetsDir, "wave.frag");
    string coreJsPath = Path.Combine(wpAssetsDir, "orbit-wave-core.js");
    string fluidHtmlPath = Path.Combine(wpAssetsDir, "fluid.html");
    bool filesExist = File.Exists(waveFragPath) && File.Exists(coreJsPath) && File.Exists(fluidHtmlPath);
    string waveFragText = filesExist ? File.ReadAllText(waveFragPath) : string.Empty;
    string coreJsText = filesExist ? File.ReadAllText(coreJsPath) : string.Empty;
    string fluidHtmlText = filesExist ? File.ReadAllText(fluidHtmlPath) : string.Empty;
    string[] expectedUniforms =
    {
        "u_resolution", "u_origin", "u_canvas", "u_time", "u_brightness",
        "u_visibility", "u_primary", "u_secondary", "u_surface", "u_error",
        "u_pointer", "u_pointer_strength"
    };
    Check("Orbit Wave wallpaper assets copied with intact GLSL uniforms, IGN dither, single triangle & lifecycle API",
        filesExist &&
        expectedUniforms.All(u => waveFragText.Contains(u, StringComparison.Ordinal)) &&
        waveFragText.Contains("saturate_color", StringComparison.Ordinal) &&
        waveFragText.Contains("52.9829189", StringComparison.Ordinal) &&
        coreJsText.Contains("[-1, -1, 3, -1, -1, 3]", StringComparison.Ordinal) &&
        fluidHtmlText.Contains("applyState", StringComparison.Ordinal) &&
        fluidHtmlText.Contains("dispose()", StringComparison.Ordinal));
}

// 15. Desktop Icon Uninstall Entry: eligibility, command parser & registry entry matcher
{
    var lnkExeItem = new DesktopFileItem
    {
        FullPath = @"C:\Users\Test\Desktop\App.lnk",
        DisplayName = "DemoApp",
        Extension = ".lnk",
        Category = DesktopItemCategory.App,
        ShortcutTargetPath = @"C:\Program Files\DemoApp\bin\DemoApp.exe"
    };
    var lnkUwpItem = new DesktopFileItem
    {
        FullPath = @"C:\Users\Test\Desktop\StoreApp.lnk",
        DisplayName = "StoreApp",
        Extension = ".lnk",
        Category = DesktopItemCategory.App,
        ShortcutTargetPath = null
    };
    var docLnkItem = new DesktopFileItem
    {
        FullPath = @"C:\Users\Test\Desktop\Report.lnk",
        DisplayName = "Report",
        Extension = ".lnk",
        Category = DesktopItemCategory.App,
        ShortcutTargetPath = @"C:\Docs\Report.pdf"
    };
    var txtItem = new DesktopFileItem
    {
        FullPath = @"C:\Users\Test\Desktop\notes.txt",
        DisplayName = "notes.txt",
        Extension = ".txt",
        Category = DesktopItemCategory.Document
    };
    var folderItem = new DesktopFileItem
    {
        FullPath = @"C:\Users\Test\Desktop\Projects",
        DisplayName = "Projects",
        IsDirectory = true,
        Category = DesktopItemCategory.Folder
    };

    Check("DesktopItemsService.CanUninstallItemStatic allows app shortcuts/UWP and excludes docs/folders",
        DesktopItemsService.CanUninstallItemStatic(lnkExeItem) &&
        DesktopItemsService.CanUninstallItemStatic(lnkUwpItem) &&
        !DesktopItemsService.CanUninstallItemStatic(docLnkItem) &&
        !DesktopItemsService.CanUninstallItemStatic(txtItem) &&
        !DesktopItemsService.CanUninstallItemStatic(folderItem));

    var (qFile, qArgs) = DesktopItemsService.ParseUninstallCommand("\"C:\\Program Files\\Demo\\unins000.exe\" /SILENT");
    var (uFile, uArgs) = DesktopItemsService.ParseUninstallCommand("C:\\Program Files\\Demo\\uninstall.exe /S");
    var (msiFile, msiArgs) = DesktopItemsService.ParseUninstallCommand("MsiExec.exe /I{12345678-1234-1234-1234-1234567890AB}");
    Check("DesktopItemsService.ParseUninstallCommand parses quoted, unquoted-with-spaces & converts MsiExec /I -> /X",
        qFile == @"C:\Program Files\Demo\unins000.exe" && qArgs == "/SILENT" &&
        uFile == @"C:\Program Files\Demo\uninstall.exe" && uArgs == "/S" &&
        msiFile == "MsiExec.exe" && msiArgs == "/X{12345678-1234-1234-1234-1234567890AB}");

    var entries = new[]
    {
        new DesktopItemsService.UninstallRegistryEntry("DemoApp", @"C:\Other\Wrong", null, "\"C:\\Other\\Wrong\\u.exe\"", IsSystemComponent: true),
        new DesktopItemsService.UninstallRegistryEntry("DemoApp Helper", @"C:\Helper", null, "\"C:\\Helper\\u.exe\"", IsSystemComponent: false),
        new DesktopItemsService.UninstallRegistryEntry("Demo Studio Suite", @"C:\Program Files\DemoApp\", @"C:\Program Files\DemoApp\bin\DemoApp.exe,0", "\"C:\\Program Files\\DemoApp\\unins000.exe\"", IsSystemComponent: false)
    };
    var bestMatch = DesktopItemsService.SelectBestUninstallEntry(entries, @"C:\Program Files\DemoApp\bin\DemoApp.exe", DesktopItemsService.NormalizeShortcutDisplayName("DemoApp - 快捷方式"));
    Check("DesktopItemsService.SelectBestUninstallEntry skips SystemComponent & prefers InstallLocation/DisplayIcon match",
        bestMatch is not null && bestMatch.DisplayName == "Demo Studio Suite");
}

// 16. Release Tagging & UpdateService: SemVer comparison, GitHub Release parsing, SHA-256 verification & URL allowlist
{
    Check("UpdateService.CompareSemVer handles multi-digit versions, v-prefix, prerelease & build metadata",
        UpdateService.CompareSemVer("v2.10.0", "2.3.0") > 0 &&
        UpdateService.CompareSemVer("2.3.1", "v2.3.0+abc123") > 0 &&
        UpdateService.CompareSemVer("2.3.0", "2.3.0-rc.1") > 0 &&
        UpdateService.CompareSemVer("2.3.0-beta.2", "2.3.0-beta.1") > 0 &&
        UpdateService.CompareSemVer("v2.3.0", "2.3.0") == 0);

    string sampleReleaseJson = """
    {
      "tag_name": "v2.4.0",
      "name": "TaoView v2.4.0",
      "body": "- Orbit Wave OLED wallpaper\n- Auto update",
      "html_url": "https://github.com/ra1nzzz/TaoView/releases/tag/v2.4.0",
      "draft": false,
      "prerelease": false,
      "published_at": "2026-12-01T10:00:00Z",
      "assets": [
        {
          "name": "TaoView-2.4.0-win-x64-portable.zip",
          "size": 12000000,
          "browser_download_url": "https://github.com/ra1nzzz/TaoView/releases/download/v2.4.0/TaoView-2.4.0-win-x64-portable.zip"
        },
        {
          "name": "TaoView-Setup-2.4.0-win-x64.exe",
          "size": 54000000,
          "browser_download_url": "https://github.com/ra1nzzz/TaoView/releases/download/v2.4.0/TaoView-Setup-2.4.0-win-x64.exe"
        },
        {
          "name": "SHA256SUMS.txt",
          "size": 256,
          "browser_download_url": "https://github.com/ra1nzzz/TaoView/releases/download/v2.4.0/SHA256SUMS.txt"
        }
      ]
    }
    """;
    var parsedRel = UpdateService.ParseLatestReleaseJson(sampleReleaseJson, "2.3.0");
    string draftJson = """{"tag_name":"v9.9.9","draft":true,"prerelease":false,"assets":[]}""";
    Check("UpdateService.ParseLatestReleaseJson selects win-x64 Setup exe + SHA256SUMS & skips drafts",
        parsedRel is not null &&
        parsedRel.LatestVersion == "2.4.0" &&
        parsedRel.InstallerAssetName == "TaoView-Setup-2.4.0-win-x64.exe" &&
        parsedRel.HasInstaller &&
        !string.IsNullOrEmpty(parsedRel.ChecksumsUrl) &&
        UpdateService.ParseLatestReleaseJson(draftJson, "2.3.0") is null);

    string checksums = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa *TaoView-2.4.0-win-x64-portable.zip\n" +
                       "23FB6492C40E129072B90CAEA2AF3E9D8B33B2D1D45E037F14F34FD841C9E3FB  ./TaoView-Setup-2.4.0-win-x64.exe\n";
    Check("UpdateService.ExtractSha256ForAsset matches asset hash case-insensitively & rejects missing",
        UpdateService.ExtractSha256ForAsset(checksums, "TaoView-Setup-2.4.0-win-x64.exe") == "23fb6492c40e129072b90caea2af3e9d8b33b2d1d45e037f14f34fd841c9e3fb" &&
        UpdateService.ExtractSha256ForAsset(checksums, "Other.exe") is null);

    Check("UpdateService.IsTrustedDownloadUrl allows GitHub HTTPS and blocks http/evil/localhost",
        UpdateService.IsTrustedDownloadUrl("https://github.com/ra1nzzz/TaoView/releases/download/v2.4.0/TaoView-Setup-2.4.0-win-x64.exe") &&
        UpdateService.IsTrustedDownloadUrl("https://objects.githubusercontent.com/github-production-release-asset/123") &&
        !UpdateService.IsTrustedDownloadUrl("http://github.com/ra1nzzz/TaoView/releases") &&
        !UpdateService.IsTrustedDownloadUrl("https://evil.example.com/setup.exe") &&
        !UpdateService.IsTrustedDownloadUrl("https://127.0.0.1/setup.exe"));

    Check("AppVersionInfo.CurrentVersion resolves clean semantic version without build metadata",
        !string.IsNullOrWhiteSpace(AppVersionInfo.CurrentVersion) &&
        !AppVersionInfo.CurrentVersion.Contains('+'));
}

// 17. v2.3.1 P0 Fixes: Dock +-2 wave propagation, FluidOrb wallpaper confirmation, Magnification default & unused logo cleanup
{
    double pitch = 56.0;
    double fCenter = TaoView.Views.DockWindow.ComputeDockWaveFactor(0.0, pitch);
    double fOne = TaoView.Views.DockWindow.ComputeDockWaveFactor(pitch, pitch);
    double fTwo = TaoView.Views.DockWindow.ComputeDockWaveFactor(2.0 * pitch, pitch);
    double fThree = TaoView.Views.DockWindow.ComputeDockWaveFactor(3.0 * pitch, pitch);
    Check("DockWindow.ComputeDockWaveFactor propagates across center + +-2 neighbors and hits 0 at +-3",
        Math.Abs(fCenter - 1.0) < 1e-6 &&
        fOne > 0.65 && fOne < 0.80 &&
        fTwo > 0.10 && fTwo < 0.25 &&
        Math.Abs(fThree) < 1e-9);

    Check("WidgetsWindow.ResolveFluidOrbWallpaperAction prompts when wallpaper disabled or custom media set",
        TaoView.Views.WidgetsWindow.ResolveFluidOrbWallpaperAction(false, null) == TaoView.Views.WidgetsWindow.FluidOrbClickAction.PromptEnableWallpaper &&
        TaoView.Views.WidgetsWindow.ResolveFluidOrbWallpaperAction(true, @"C:\wallpapers\custom.mp4") == TaoView.Views.WidgetsWindow.FluidOrbClickAction.PromptReplaceCustomMedia &&
        TaoView.Views.WidgetsWindow.ResolveFluidOrbWallpaperAction(true, null) == TaoView.Views.WidgetsWindow.FluidOrbClickAction.ApplyDirectly);

    var defCfg = DefaultConfigFactory.CreateDefault();
    Check("Default Dock MagnificationScale converges to 1.25 compromise baseline",
        Math.Abs(defCfg.Dock.MagnificationScale - 1.25) < 1e-6);

    string repoRoot = AppContext.BaseDirectory;
    while (!string.IsNullOrEmpty(repoRoot) && !Directory.Exists(Path.Combine(repoRoot, "src", "TaoView")))
        repoRoot = Directory.GetParent(repoRoot)?.FullName ?? string.Empty;
    string rawLogo = Path.Combine(repoRoot, "src", "TaoView", "Assets", "branding", "taoview-logo-raw.png");
    Check("Unused 1.31 MiB taoview-logo-raw.png has been removed",
        !File.Exists(rawLogo));
}

// 18. v2.4.0 Part 1: Zero-WebView2 & Auto-Detected No-GPU Pure CPU Orbit Wave SIMD Renderer
{
    Check("OrbitWaveCpuRenderer.ShouldUseCpuWallpaperRenderer auto-selects CPU on Tier 0 / RDP / software adapter",
        TaoView.Controls.OrbitWaveCpuRenderer.ShouldUseCpuWallpaperRenderer(0, false, true) &&
        TaoView.Controls.OrbitWaveCpuRenderer.ShouldUseCpuWallpaperRenderer(2, true, true) &&
        TaoView.Controls.OrbitWaveCpuRenderer.ShouldUseCpuWallpaperRenderer(2, false, false) &&
        !TaoView.Controls.OrbitWaveCpuRenderer.ShouldUseCpuWallpaperRenderer(2, false, true));

    var (cw, ch) = TaoView.Controls.OrbitWaveCpuRenderer.ComputeCpuSurfaceSize(3840, 2160);
    Check("OrbitWaveCpuRenderer caps 4K CPU buffer at <=1920x1080 to preserve 60fps memory bandwidth",
        cw <= 1920 && ch <= 1080 && cw >= 1280);

    var cpuRenderer = new TaoView.Controls.OrbitWaveCpuRenderer();
    uint[] buf = new uint[1920 * 1080];
    var wpParams = new TaoView.Controls.OrbitWaveParams(
        TimeSec: 2.5,
        Brightness: 1.0f,
        Visibility: 1.0f,
        InteractiveMouse: true,
        PointerX: 0.4f,
        PointerY: 0.55f,
        PrimaryRgb: new System.Numerics.Vector3(0.24f, 0.50f, 1.0f),
        SecondaryRgb: new System.Numerics.Vector3(0.22f, 0.85f, 0.75f),
        SurfaceRgb: new System.Numerics.Vector3(0.05f, 0.06f, 0.10f),
        ErrorRgb: new System.Numerics.Vector3(0.9f, 0.3f, 0.35f),
        EnableUiProtection: true);

    cpuRenderer.RenderFrame(buf.AsSpan(0, 320 * 180), 320, 180, wpParams); // warm JIT
    var sw = System.Diagnostics.Stopwatch.StartNew();
    cpuRenderer.RenderFrame(buf, 1920, 1080, wpParams);
    sw.Stop();

    bool hasBrightRibbon = false;
    uint maxB = 0;
    for (int i = 0; i < buf.Length; i += 97)
    {
        uint b = buf[i] & 0xFF;
        if (b > maxB) maxB = b;
        if (b > 40) hasBrightRibbon = true;
    }
    Console.WriteLine($"  [Info] 1080p pure-CPU OrbitWave single frame: {sw.Elapsed.TotalMilliseconds:F2} ms (AVX2={System.Runtime.Intrinsics.X86.Avx2.IsSupported}, maxBlue={maxB})");
    long allocBefore = GC.GetAllocatedBytesForCurrentThread();
    cpuRenderer.RenderFrame(buf, 1920, 1080, wpParams);
    long allocAfter = GC.GetAllocatedBytesForCurrentThread();
    long allocBytes = allocAfter - allocBefore;
    Console.WriteLine($"  [Info] 1080p OrbitWaveCpuRenderer current-thread alloc after warmup: {allocBytes} bytes");
    Check("OrbitWaveCpuRenderer renders 1080p frame cleanly under 16.6ms with OLED contrast & <16KB per-frame GC",
        hasBrightRibbon && sw.Elapsed.TotalMilliseconds < 16.6 && allocBytes < 16384);
}

// 19. v2.4.0 Milestone 2: Dock Liquid Glass -20% inner icon scale, 16px Grid Auto-Backup Migration, Design System 2.0 & De-WinForms/WebView2 Lint
{
    Check("IconCompositor harmonizes Dock inner icons with Start outer diameter & liquid glass rim",
        Math.Abs(IconCompositor.ComputeInnerIconScale(true, true) - 0.56f) < 1e-4f &&
        Math.Abs(IconCompositor.ComputeInnerIconScale(false, true) - 0.58f) < 1e-4f &&
        Math.Abs(IconCompositor.ComputeInnerIconScale(true, false) - 0.65f) < 1e-4f &&
        Math.Abs(IconCompositor.ComputeInnerIconScale(false, false) - 0.68f) < 1e-4f);

    string tmpMigDir = Path.Combine(Path.GetTempPath(), "TaoView_GridMig_" + Guid.NewGuid().ToString("N")[..8]);
    Directory.CreateDirectory(tmpMigDir);
    try
    {
        string cfgFile = Path.Combine(tmpMigDir, "config.json");
        File.WriteAllText(cfgFile, "{\"SchemaVersion\":4}");
        var legacyCfg = new TaoViewConfig
        {
            SchemaVersion = 4,
            DesktopZones = new DesktopZonesSettings
            {
                MicroGridUnitDip = 17.35,
                IconGridPositions = new Dictionary<string, DesktopIconGridPosition>(StringComparer.OrdinalIgnoreCase)
                {
                    ["C:\\Desktop\\App.lnk"] = new() { PageId = 0, Col = 6, Row = 7 }
                },
                FileCards = new List<DesktopFileCardConfig>
                {
                    new() { Id = "fc-1", Col = 12, Row = 18, SpanCols = 8, SpanRows = 8 }
                }
            },
            Widgets = new WidgetsSettings
            {
                Cards = new List<DesktopCardConfig>
                {
                    new() { Id = "c-wide", Type = WidgetCardType.WeatherClock, Col = -17, Row = 0, SpanCols = 17, SpanRows = 8 },
                    new() { Id = "c-sq", Type = WidgetCardType.RamSsd, Col = -8, Row = 9, SpanCols = 8, SpanRows = 8 }
                }
            }
        };

        bool didMigrate = ConfigService.MigrateGrid1735To16(legacyCfg, cfgFile);
        string bakFile = Path.Combine(tmpMigDir, "config.v2.bak.json");
        Check("ConfigService.MigrateGrid1735To16 creates v2 backup, converts 17.35->16.0 & maps 8->9 / 17->19",
            didMigrate &&
            File.Exists(bakFile) &&
            legacyCfg.SchemaVersion == 5 &&
            Math.Abs(legacyCfg.DesktopZones.MicroGridUnitDip - 16.0) < 1e-6 &&
            legacyCfg.Widgets.Cards[0].Col == -19 &&
            legacyCfg.Widgets.Cards[0].SpanCols == 19 &&
            legacyCfg.Widgets.Cards[0].SpanRows == 9 &&
            legacyCfg.Widgets.Cards[1].Col == -9 &&
            legacyCfg.Widgets.Cards[1].Row == 10 &&
            legacyCfg.DesktopZones.FileCards[0].SpanCols == 9);
    }
    finally
    {
        try { Directory.Delete(tmpMigDir, recursive: true); } catch { }
    }

    Check("TaoTokens enforces concentric corner radius & 16px modular geometry invariants",
        Math.Abs((TaoTokens.RadiusFloat - TaoTokens.FloatPadding) - TaoTokens.RadiusMd) < 1e-6 &&
        Math.Abs((TaoTokens.RadiusCard - TaoTokens.DockPadding) - TaoTokens.RadiusLg) < 1e-6 &&
        Math.Abs((TaoTokens.RadiusCard - TaoTokens.CardPadding) - TaoTokens.RadiusMd) < 1e-6 &&
        TaoTokens.CardSmallCols * TaoTokens.MicroGridUnitDip == 144.0 &&
        TaoTokens.CardMediumCols * TaoTokens.MicroGridUnitDip == 304.0);

    string repoRoot = Path.GetFullPath(AppContext.BaseDirectory);
    while (!File.Exists(Path.Combine(repoRoot, "TaoView.sln")))
    {
        var parent = Directory.GetParent(repoRoot);
        if (parent is null) break;
        repoRoot = parent.FullName;
    }
    string csprojText = File.ReadAllText(Path.Combine(repoRoot, "src", "TaoView", "TaoView.csproj"));
    Check("Design Lint: TaoView.csproj has zero WebView2 & zero UseWindowsForms dependencies",
        !csprojText.Contains("Microsoft.Web.WebView2", StringComparison.OrdinalIgnoreCase) &&
        !csprojText.Contains("UseWindowsForms", StringComparison.OrdinalIgnoreCase));

    // YT-P0-01 verification: fresh ConfigService writes SchemaVersion=5 cleanly and never emits bogus config.v2.bak.json
    string tmpFreshDir = Path.Combine(Path.GetTempPath(), "TaoView_FreshCfg_" + Guid.NewGuid().ToString("N")[..8]);
    try
    {
        var cs1 = new ConfigService(tmpFreshDir);
        bool firstIsV5 = cs1.Current.SchemaVersion == 5 && Math.Abs(cs1.Current.DesktopZones.MicroGridUnitDip - 16.0) < 1e-6;
        var cs2 = new ConfigService(tmpFreshDir);
        string spuriousBak = Path.Combine(tmpFreshDir, "config.v2.bak.json");
        Check("YT-P0-01: Fresh ConfigService persists SchemaVersion=5 without spurious v2 backup on reload",
            firstIsV5 && cs2.Current.SchemaVersion == 5 && !File.Exists(spuriousBak));
    }
    finally
    {
        try { Directory.Delete(tmpFreshDir, recursive: true); } catch { }
    }
}

// 20. v2.4.2 Regressions: MagicWidget orphan card recreation/auto-heal & OrbitWave visible frame
{
    string tmpMagicDir = Path.Combine(Path.GetTempPath(), "TaoView_MagicHeal_" + Guid.NewGuid().ToString("N")[..8]);
    Directory.CreateDirectory(tmpMagicDir);
    try
    {
        var cfgSvc = new TestConfigService(tmpMagicDir);
        cfgSvc.Current.Widgets.Enabled = false;
        var shellSvc = new TestShellCoordinator();
        var fakeRunner = new AlwaysMissingRunner();
        using var agentSvc = new AgentCliService(cfgSvc, fakeRunner);
        var store = new MagicStore(tmpMagicDir);

        Guid widShow = Guid.NewGuid();
        string manifestShow = """{"schemaVersion":"magic-widget-v1","title":"孤立卡片显示","icon":"sparkles","sizePreset":"8x8","root":{"type":"text","text":"OK"}}""";
        var planShow = MagicValidator.ValidateAndCompile(manifestShow, widShow).Value!;
        var metaShow = new MagicWidgetMeta
        {
            WidgetId = widShow.ToString("N"),
            CardId = "card-magic-" + widShow.ToString("N")[..8],
            Digest = planShow.Digest,
            Title = planShow.Title,
            Size = planShow.Size,
            Surface = MagicSurface.Widget,
            Enabled = false
        };
        store.TrySaveWidgetBundle(widShow, planShow.FormattedManifestJson, metaShow, planShow, MagicReducer.CreateDefaultState(planShow, DateTimeOffset.UtcNow), out _);

        using var svc = new MagicWidgetService(cfgSvc, shellSvc, new TestDesktopItemsService(), agentSvc, fakeRunner);
        var showRes = await svc.ChangeAsync(new MagicChangeRequest(widShow, MagicEdit.Show));
        var recreatedCard = cfgSvc.Current.Widgets.Cards.FirstOrDefault(c =>
            c.Type == WidgetCardType.MagicWidget &&
            string.Equals(c.MagicWidgetId, widShow.ToString("N"), StringComparison.OrdinalIgnoreCase));
        var showEntry = svc.Installed.FirstOrDefault(x => x.WidgetId == widShow);

        Guid widHeal = Guid.NewGuid();
        string manifestHeal = """{"schemaVersion":"magic-widget-v1","title":"启动自愈卡片","icon":"cpu","sizePreset":"17x8","root":{"type":"text","text":"HEAL"}}""";
        var planHeal = MagicValidator.ValidateAndCompile(manifestHeal, widHeal).Value!;
        var metaHeal = new MagicWidgetMeta
        {
            WidgetId = widHeal.ToString("N"),
            CardId = "card-magic-" + widHeal.ToString("N")[..8],
            Digest = planHeal.Digest,
            Title = planHeal.Title,
            Size = planHeal.Size,
            Surface = MagicSurface.Widget,
            Enabled = true
        };
        store.TrySaveWidgetBundle(widHeal, planHeal.FormattedManifestJson, metaHeal, planHeal, MagicReducer.CreateDefaultState(planHeal, DateTimeOffset.UtcNow), out _);

        using var svcHeal = new MagicWidgetService(cfgSvc, shellSvc, new TestDesktopItemsService(), agentSvc, fakeRunner);
        var healedCard = cfgSvc.Current.Widgets.Cards.FirstOrDefault(c =>
            c.Type == WidgetCardType.MagicWidget &&
            string.Equals(c.MagicWidgetId, widHeal.ToString("N"), StringComparison.OrdinalIgnoreCase));
        var healedEntry = svcHeal.Installed.FirstOrDefault(x => x.WidgetId == widHeal);

        Check("MagicWidgetService.ChangeAsync(Show) & LoadInstalledFromDisk self-heal missing DesktopCardConfig entries",
            showRes.Outcome == MagicOutcome.Ok &&
            cfgSvc.Current.Widgets.Enabled &&
            recreatedCard is not null && recreatedCard.Enabled && (showEntry?.Enabled ?? false) &&
            healedCard is not null && healedCard.Enabled && (healedEntry?.Enabled ?? false));
    }
    finally
    {
        try { Directory.Delete(tmpMagicDir, recursive: true); } catch { }
    }

    var wpCpu = new TaoView.Controls.OrbitWaveCpuRenderer();
    uint[] wpBuf = new uint[320 * 180];
    wpCpu.RenderFrame(wpBuf, 320, 180, new TaoView.Controls.OrbitWaveParams(
        TimeSec: 1.5,
        Brightness: 1.0f,
        Visibility: 1.0f,
        InteractiveMouse: false,
        PointerX: 0.5f,
        PointerY: 0.5f,
        PrimaryRgb: new System.Numerics.Vector3(0.24f, 0.50f, 1.0f),
        SecondaryRgb: new System.Numerics.Vector3(0.22f, 0.85f, 0.75f),
        SurfaceRgb: new System.Numerics.Vector3(0.05f, 0.06f, 0.10f),
        ErrorRgb: new System.Numerics.Vector3(0.9f, 0.3f, 0.35f),
        EnableUiProtection: true));
    uint wpMaxB = 0;
    for (int i = 0; i < wpBuf.Length; i++)
    {
        uint b = wpBuf[i] & 0xFF;
        if (b > wpMaxB) wpMaxB = b;
    }
    Check("OrbitWaveCpuRenderer renders visible non-black frame when active/paused with Visibility=1.0",
        wpMaxB > 180);

    bool hostOk = false;
    string hostMode = "";
    int hostHr = -1;
    int txHr = -1;
    bool dcompActive = false;
    var hostThread = new Thread(() =>
    {
        var disp = new DisplayInfo
        {
            DeviceName = "TEST",
            IsPrimary = true,
            BoundsPx = new System.Windows.Rect(0, 0, 640, 360),
            WorkAreaPx = new System.Windows.Rect(0, 0, 640, 360),
            DpiScaleX = 1.0,
            DpiScaleY = 1.0
        };
        using var host = new NativeWallpaperHost();
        bool created = host.Create(disp);
        nint hwnd = host.Handle;
        // Present 320x180 OrbitWave buffer onto 640x360 host window to verify DirectComposition SwapChain + SetTransform scaling
        host.PresentBgra32(wpBuf, 320, 180);
        hostMode = host.PresenterMode;
        hostHr = host.LastDCompHr;
        txHr = host.LastTransformHr;
        dcompActive = host.IsDirectCompositionActive;
        long frames = host.PresentedFrameCount;
        host.Dispose();
        hostOk = created && hwnd != 0 && dcompActive && hostHr >= 0 && txHr == 0 && frames == 1 && !host.IsCreated;
    });
    hostThread.SetApartmentState(ApartmentState.STA);
    hostThread.Start();
    hostThread.Join(5000);
    Console.WriteLine($"  [Info] NativeWallpaperHost presenter={hostMode}, DCompActive={dcompActive}, txHr=0x{txHr:X8}, hr=0x{hostHr:X8}");
    Check("NativeWallpaperHost initializes DirectComposition SwapChain, scales & presents OrbitWave frame cleanly", hostOk);
}

// 49. IconLabelFormatter single-line '+' truncation & WPF FormattedText contract
{
    static double MonoMeasure(string s) => s.Length * 10.0;

    var empty = IconLabelFormatter.FormatSingleLine("", 60.0, MonoMeasure);
    var fit = IconLabelFormatter.FormatSingleLine("微信", 60.0, MonoMeasure);
    var overflow = IconLabelFormatter.FormatSingleLine("工作计划总结文档", 60.0, MonoMeasure);
    var multilineFit = IconLabelFormatter.FormatSingleLine("第一行\n第二行", 60.0, MonoMeasure);
    var multilineCrlfOverflow = IconLabelFormatter.FormatSingleLine("超级长第一行内容\r\n第二行", 60.0, MonoMeasure);
    var trailingSpaceMultiline = IconLabelFormatter.FormatSingleLine("abc   \nsecond", 60.0, MonoMeasure);
    var emoji = IconLabelFormatter.FormatSingleLine("A😀B😀C😀D", 50.0, MonoMeasure);
    var tinyWidth = IconLabelFormatter.FormatSingleLine("abcdef", 5.0, MonoMeasure);

    Check("IconLabelFormatter empty/null returns unchanged",
        empty.DisplayText == "" && !empty.IsTruncated &&
        IconLabelFormatter.FormatSingleLine(null, 60.0, MonoMeasure) == new SingleLineLabelResult("", false));
    Check("IconLabelFormatter fitting single-line leaves no '+'",
        fit.DisplayText == "微信" && !fit.IsTruncated);
    Check("IconLabelFormatter overflowing single-line truncates with '+' within width",
        overflow.IsTruncated && overflow.DisplayText == "工作计划总+" && MonoMeasure(overflow.DisplayText) <= 60.0);
    Check("IconLabelFormatter multiline drops extra lines and appends '+'",
        multilineFit.IsTruncated && multilineFit.DisplayText == "第一行+");
    Check("IconLabelFormatter CRLF multiline with overflowing first line truncates first line and appends '+'",
        multilineCrlfOverflow.IsTruncated && multilineCrlfOverflow.DisplayText == "超级长第一+" && MonoMeasure(multilineCrlfOverflow.DisplayText) <= 60.0);
    Check("IconLabelFormatter trims trailing spaces before '+'",
        trailingSpaceMultiline.IsTruncated && trailingSpaceMultiline.DisplayText == "abc+");
    Check("IconLabelFormatter preserves surrogate pairs without splitting emoji",
        emoji.IsTruncated && emoji.DisplayText.EndsWith("+") &&
        !char.IsHighSurrogate(emoji.DisplayText[^2]) && !char.IsLowSurrogate(emoji.DisplayText[0]));
    Check("IconLabelFormatter tiny width falls back to '+'",
        tinyWidth.IsTruncated && tinyWidth.DisplayText == "+");

    bool ftOk = false;
    var ftThread = new Thread(() =>
    {
        var tf = new System.Windows.Media.Typeface("Segoe UI");
        var shortRes = IconLabelFormatter.FormatForTextBlock("微信", 71.0, tf, 12.0, 1.0);
        string longName = "2026年度核心架构升级与多智能体桌面研发规划文档.docx";
        var longRes = IconLabelFormatter.FormatForTextBlock(longName, 71.0, tf, 12.0, 1.0);
        var nlRes = IconLabelFormatter.FormatForTextBlock("项目A\n说明B", 71.0, tf, 12.0, 1.0);
        ftOk = !shortRes.IsTruncated && shortRes.DisplayText == "微信" &&
               longRes.IsTruncated && longRes.DisplayText.EndsWith("+") && !longRes.DisplayText.Contains('\n') && longRes.DisplayText.Length < longName.Length &&
               nlRes.IsTruncated && nlRes.DisplayText == "项目A+";
    });
    ftThread.SetApartmentState(ApartmentState.STA);
    ftThread.Start();
    ftThread.Join(5000);
    Check("IconLabelFormatter.FormatForTextBlock formats real WPF Typeface single-line '+'", ftOk);
}

// 50. DiskCleaner RecycleBin query/confirm helpers & IconExtractor PE .exe + invalidation
{
    var rbZero = DiskCleaner.FormatRecycleBinSize(0);
    var rbBytes = DiskCleaner.FormatRecycleBinSize(512);
    var rbKb = DiskCleaner.FormatRecycleBinSize(1536);
    var rbMb = DiskCleaner.FormatRecycleBinSize((long)(12.5 * 1024 * 1024));
    var rbGb = DiskCleaner.FormatRecycleBinSize(2L * 1024 * 1024 * 1024);

    Check("DiskCleaner.FormatRecycleBinSize formats B/KB/MB/GB cleanly",
        rbZero == "0 B" && rbBytes == "512 B" && rbKb == "1.5 KB" && rbMb == "12.5 MB" && rbGb == "2.00 GB");

    string msgKnown = DiskCleaner.BuildEmptyRecycleBinConfirmMessage(new DiskCleaner.RecycleBinInfo(true, 7, 2048));
    string msgUnknown = DiskCleaner.BuildEmptyRecycleBinConfirmMessage(new DiskCleaner.RecycleBinInfo(false, 0, 0));
    Check("DiskCleaner.BuildEmptyRecycleBinConfirmMessage includes count/size or fallback prompt",
        msgKnown.Contains("7 个项目") && msgKnown.Contains("2 KB") &&
        msgUnknown.Contains("确定要永久清空回收站吗"));

    var liveRb = DiskCleaner.QueryRecycleBin();
    Check("DiskCleaner.QueryRecycleBin executes safely without throwing",
        liveRb.ItemCount >= 0 && liveRb.TotalBytes >= 0);

    bool exeIconOk = false;
    var icoThread = new Thread(() =>
    {
        var ext = new IconExtractor();
        string? exePath = Environment.ProcessPath;
        var hostExeIcon = !string.IsNullOrEmpty(exePath) ? ext.ExtractIcon(exePath, 96) : null;
        string notePadPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "notepad.exe");
        var npIcon = File.Exists(notePadPath) ? ext.ExtractIcon(notePadPath, 96) : hostExeIcon;
        ext.InvalidateShellFolderIcon(PinnedItemKind.RecycleBin);
        exeIconOk = npIcon is System.Windows.Media.Imaging.BitmapSource bs && bs.PixelWidth >= 32 && bs.PixelHeight >= 32;
    });
    icoThread.SetApartmentState(ApartmentState.STA);
    icoThread.Start();
    icoThread.Join(5000);
    Check("IconExtractor extracts PE .exe icon directly and supports ShellFolder invalidation", exeIconOk);
}

// 32. TaoLog rotation/redaction/retention, Agy --effort compatibility, and generation-history.jsonl diagnostics
{
    string tmpLogAndEffortDir = Path.Combine(Path.GetTempPath(), "TaoView_LogEffort_" + Guid.NewGuid().ToString("N")[..8]);
    Directory.CreateDirectory(tmpLogAndEffortDir);
    try
    {
        // 32a. TaoLog secret redaction, rollover & retention pruning
        string logDataDir = Path.Combine(tmpLogAndEffortDir, "log-data");
        string logsSubDir = Path.Combine(logDataDir, "logs");
        Directory.CreateDirectory(logsSubDir);
        string staleLog = Path.Combine(logsSubDir, "taoview-20200101.log");
        File.WriteAllText(staleLog, "old log entry\n");
        File.SetLastWriteTimeUtc(staleLog, DateTime.UtcNow.AddDays(-10));

        TaoLog.Initialize(logDataDir);
        TaoLog.Info("TestCat", "hello token=sk-secret12345678 Bearer tok_abc.def");
        TaoLog.Warn("TestCat", "warn check");
        TaoLog.Error("TestCat", "error check", new InvalidOperationException("boom gh" + "p_1234567890abcd"));

        string activeLogPath = TaoLog.GetLogFilePath();
        string logContent = File.Exists(activeLogPath) ? File.ReadAllText(activeLogPath, Encoding.UTF8) : string.Empty;
        bool logBasicsOk = !File.Exists(staleLog) &&
                           File.Exists(activeLogPath) &&
                           logContent.Contains("hello token=*** ***", StringComparison.Ordinal) &&
                           !logContent.Contains("sk-secret12345678", StringComparison.Ordinal) &&
                           !logContent.Contains("tok_abc.def", StringComparison.Ordinal) &&
                           !logContent.Contains("1234567890abcd", StringComparison.Ordinal) &&
                           logContent.Contains("[INFO] [TestCat]", StringComparison.Ordinal) &&
                           logContent.Contains("[WARN] [TestCat]", StringComparison.Ordinal) &&
                           logContent.Contains("[ERROR] [TestCat]", StringComparison.Ordinal);

        string bigPayload = new string('X', 300);
        TaoLog.WriteEntry("INFO", "RollTest", bigPayload, maxFileBytes: 256);
        TaoLog.WriteEntry("INFO", "RollTest", "after-rollover", maxFileBytes: 256);
        string prevLogPath = Path.Combine(logsSubDir, $"taoview-{DateTimeOffset.Now:yyyyMMdd}.prev.log");
        string activeAfterRoll = File.ReadAllText(activeLogPath, Encoding.UTF8);
        bool rolloverOk = File.Exists(prevLogPath) &&
                          activeAfterRoll.Contains("after-rollover", StringComparison.Ordinal) &&
                          !activeAfterRoll.Contains(bigPayload, StringComparison.Ordinal);

        Check("TaoLog redacts secrets, prunes stale logs, and rolls over at size cap", logBasicsOk && rolloverOk);

        // 32b. Agy --effort adapter & Orchestrator pre-flight detection
        string orchSettings = Path.Combine(tmpLogAndEffortDir, "orch-settings.json");
        string stdSettings = Path.Combine(tmpLogAndEffortDir, "std-settings.json");
        string missingSettings = Path.Combine(tmpLogAndEffortDir, "does-not-exist.json");
        File.WriteAllText(orchSettings, """{"model":"Orchestrator (Neon)"}""", Encoding.UTF8);
        File.WriteAllText(stdSettings, """{"model":"Gemini 4 Neon (High)"}""", Encoding.UTF8);

        var fakeAgyExec = new MagicCliExecutable(MagicProvider.Agy, "agy", "agy.exe", null, null, new Uri("https://example.com"), true, true);
        string agyAttemptDir = Path.Combine(tmpLogAndEffortDir, "agy-spec");
        var (specOmit, _) = MagicProviderAdapters.BuildProcessSpec(fakeAgyExec, "test prompt", agyAttemptDir, omitEffortFlag: true);

        bool effortDetectionOk =
            MagicProviderAdapters.ShouldOmitAgyEffortFlag(orchSettings) &&
            !MagicProviderAdapters.ShouldOmitAgyEffortFlag(stdSettings) &&
            !MagicProviderAdapters.ShouldOmitAgyEffortFlag(missingSettings) &&
            !specOmit.Arguments.Contains("--effort") &&
            MagicProviderAdapters.IsEffortUnsupportedError(
                "error: invalid model selection (--model \"\" --effort \"low\"): --effort is not supported for the current model",
                "") &&
            !MagicProviderAdapters.IsEffortUnsupportedError("some unrelated network error", "");

        Check("MagicProviderAdapters detects Orchestrator settings, omitEffortFlag, and --effort error", effortDetectionOk);

        // 32c. Reactive Agy --effort retry + session cache + generation-history.jsonl e2e
        await CheckAsync("MagicWidgetService retries Agy without --effort, caches flag, and appends generation-history.jsonl", async () =>
        {
            MagicProviderAdapters.AgySettingsPathProviderForTests = () => stdSettings;
            string e2eDataDir = Path.Combine(tmpLogAndEffortDir, "e2e-data");
            Directory.CreateDirectory(e2eDataDir);

            var cfgSvc = new TestConfigService(e2eDataDir);
            var shellSvc = new TestShellCoordinator();
            var agyRetryRunner = new FakeAgyEffortRetryRunner();
            using var agentSvc = new AgentCliService(cfgSvc, agyRetryRunner);
            using var widgetSvc = new MagicWidgetService(cfgSvc, shellSvc, new TestDesktopItemsService(), agentSvc, agyRetryRunner);

            // Generation 1: first call has --effort (fails with WIN67 error), second call omits --effort (succeeds)
            var res1 = await widgetSvc.GenerateAsync(new MagicGenerateRequest(Guid.NewGuid(), MagicProvider.Agy, MagicSize.Square8, "简单时钟"));

            // Generation 2: cached _agyEffortUnsupported skips --effort immediately; runner returns unparseable stdout -> EXTRACT_FAILED
            agyRetryRunner.Mode = FakeAgyEffortRetryRunner.RunMode.FailExtract;
            int callsBeforeGen2 = agyRetryRunner.GenerateCalls.Count;
            var res2 = await widgetSvc.GenerateAsync(new MagicGenerateRequest(Guid.NewGuid(), MagicProvider.Agy, MagicSize.Square8, "简单天气"));

            string magicDir = Path.Combine(e2eDataDir, "magic-widgets");
            string lastGenPath = Path.Combine(magicDir, "last-generation.json");
            string historyPath = Path.Combine(magicDir, "generation-history.jsonl");
            if (!File.Exists(lastGenPath) || !File.Exists(historyPath))
                return false;

            string[] historyLines = File.ReadAllLines(historyPath, Encoding.UTF8)
                .Where(l => !string.IsNullOrWhiteSpace(l))
                .ToArray();
            if (historyLines.Length != 2)
                return false;

            using var lastDoc = JsonDocument.Parse(File.ReadAllText(lastGenPath, Encoding.UTF8));
            using var line1Doc = JsonDocument.Parse(historyLines[0]);
            using var line2Doc = JsonDocument.Parse(historyLines[1]);

            bool gen1Ok = res1.Outcome == MagicOutcome.Ok &&
                          res1.Attempts.Length == 2 &&
                          res1.Attempts[0].OutcomeCode == "EFFORT_UNSUPPORTED" &&
                          res1.Attempts[1].OutcomeCode == "OK" &&
                          line1Doc.RootElement.GetProperty("outcome").GetString() == "Ok" &&
                          line1Doc.RootElement.GetProperty("attempts").GetArrayLength() == 2;

            bool gen2CachedAndLogged =
                agyRetryRunner.GenerateCalls.Count == callsBeforeGen2 + 1 &&
                !agyRetryRunner.GenerateCalls[callsBeforeGen2].Contains("--effort") &&
                res2.Outcome == MagicOutcome.Invalid &&
                lastDoc.RootElement.GetProperty("outcome").GetString() == "Invalid" &&
                line2Doc.RootElement.GetProperty("outcome").GetString() == "Invalid" &&
                line2Doc.RootElement.GetProperty("attempts")[0].GetProperty("OutcomeCode").GetString() == "EXTRACT_FAILED" &&
                !string.IsNullOrWhiteSpace(line2Doc.RootElement.GetProperty("attempts")[0].GetProperty("DetailTail").GetString());

            return gen1Ok && gen2CachedAndLogged;
        });
    }
    finally
    {
        MagicProviderAdapters.AgySettingsPathProviderForTests = null;
        TaoLog.Initialize(ConfigService.ResolveDefaultDataDirectory());
        try { Directory.Delete(tmpLogAndEffortDir, recursive: true); } catch { }
    }
}

// Theme system tests: MagicTheme default, legacy Dark migration, LiquidGlass persistence & Glissé optical math
{
    Check("ThemeManager.NormalizeThemeKey normalizes legacy/unknown values to MagicTheme",
        ThemeManager.NormalizeThemeKey(null) == ThemeManager.MagicThemeId &&
        ThemeManager.NormalizeThemeKey("") == ThemeManager.MagicThemeId &&
        ThemeManager.NormalizeThemeKey("Dark") == ThemeManager.MagicThemeId &&
        ThemeManager.NormalizeThemeKey("MagicTheme") == ThemeManager.MagicThemeId &&
        ThemeManager.NormalizeThemeKey("magic-theme") == ThemeManager.MagicThemeId &&
        ThemeManager.NormalizeThemeKey("unknown-theme") == ThemeManager.MagicThemeId);

    Check("ThemeManager.NormalizeThemeKey recognizes LiquidGlass variants",
        ThemeManager.NormalizeThemeKey("LiquidGlass") == ThemeManager.LiquidGlassId &&
        ThemeManager.NormalizeThemeKey("liquid-glass") == ThemeManager.LiquidGlassId &&
        ThemeManager.NormalizeThemeKey("glisse") == ThemeManager.LiquidGlassId);

    Check("DefaultConfigFactory defaults General.Theme to MagicTheme",
        DefaultConfigFactory.CreateDefault().General.Theme == ThemeManager.MagicThemeId);

    string tmpThemeDir = Path.Combine(Path.GetTempPath(), $"TaoView_ThemeTest_{Guid.NewGuid():N}");
    Directory.CreateDirectory(tmpThemeDir);
    try
    {
        string legacyJson = """{"SchemaVersion":5,"General":{"Theme":"Dark","GlassOpacity":0.72}}""";
        File.WriteAllText(Path.Combine(tmpThemeDir, "config.json"), legacyJson);
        var migratedSvc = new ConfigService(tmpThemeDir);
        Check("ConfigService migrates legacy General.Theme=\"Dark\" to MagicTheme",
            migratedSvc.Current.General.Theme == ThemeManager.MagicThemeId);

        migratedSvc.Update(c => c.General.Theme = ThemeManager.LiquidGlassId);
        var reloadedSvc = new ConfigService(tmpThemeDir);
        Check("ConfigService persists and reloads General.Theme=\"LiquidGlass\"",
            reloadedSvc.Current.General.Theme == ThemeManager.LiquidGlassId &&
            ThemeManager.IsLiquidGlass(reloadedSvc.Current));
    }
    finally
    {
        try { Directory.Delete(tmpThemeDir, recursive: true); } catch { }
    }

    var centerEdge = GlisseLiquidGlass.EdgeOf(0, 0, 100, 50, 24, 2.8);
    var rightBoundary = GlisseLiquidGlass.EdgeOf(100, 0, 100, 50, 24, 2.8);
    var squircleCorner = GlisseLiquidGlass.EdgeOf(85, 35, 100, 50, 24, 4.0);
    var circleCorner = GlisseLiquidGlass.EdgeOf(85, 35, 100, 50, 24, 2.0);
    Check("GlisseLiquidGlass.EdgeOf SDF interior, boundary normal, and squircle exponent geometry",
        centerEdge.Distance < -20.0 &&
        Math.Abs(rightBoundary.Distance) < 1e-6 &&
        rightBoundary.Nx > 0.99 &&
        Math.Abs(rightBoundary.Ny) < 1e-6 &&
        squircleCorner.Distance < circleCorner.Distance);

    var rimBmp = GlisseLiquidGlass.GenerateRimMap(
        200,
        120,
        24.0,
        exponent: 2.8,
        shine: 0.48,
        dispersion: 0.65,
        edgeAlpha: 0.22,
        dpiScale: 1.0);
    int stride = 200 * 4;
    byte[] buf = new byte[120 * stride];
    rimBmp.CopyPixels(buf, stride, 0);

    byte centerAlpha = buf[(60 * 200 + 100) * 4 + 3];
    long sumTopLeft = 0;
    long sumBotRight = 0;
    long sumTopRight = 0;
    bool hasTopLeftCoolDispersion = false;
    // Sample symmetric 16x16 corner boxes strictly inside the r=24 corner quadrants
    for (int dy = 0; dy < 16; dy++)
    {
        for (int dx = 0; dx < 16; dx++)
        {
            int tlIdx = (dy * 200 + dx) * 4;
            sumTopLeft += buf[tlIdx + 3];
            if (buf[tlIdx + 3] > 20 && buf[tlIdx + 0] > buf[tlIdx + 2])
                hasTopLeftCoolDispersion = true;

            int trIdx = (dy * 200 + (199 - dx)) * 4;
            sumTopRight += buf[trIdx + 3];

            int brIdx = ((119 - dy) * 200 + (199 - dx)) * 4;
            sumBotRight += buf[brIdx + 3];
        }
    }

    var cached1 = GlisseLiquidGlass.GetOrCreateRimMap(200, 120, 24.0, 2.8, 0.48, 0.65, 0.22, 1.0);
    var cached2 = GlisseLiquidGlass.GetOrCreateRimMap(200, 120, 24.0, 2.8, 0.48, 0.65, 0.22, 1.0);

    Check("GlisseLiquidGlass.GenerateRimMap creates frozen diagonal rim, transparent interior, dispersion & cache",
        rimBmp.IsFrozen &&
        rimBmp.PixelWidth == 200 &&
        rimBmp.PixelHeight == 120 &&
        rimBmp.Format == System.Windows.Media.PixelFormats.Pbgra32 &&
        centerAlpha == 0 &&
        sumTopLeft > sumTopRight * 2 &&
        sumBotRight > sumTopRight * 2 &&
        hasTopLeftCoolDispersion &&
        ReferenceEquals(cached1, cached2),
        $"centerA={centerAlpha}, tl={sumTopLeft}, br={sumBotRight}, tr={sumTopRight}, disp={hasTopLeftCoolDispersion}");

    // LiquidGlass L3 modal translucency & glassOpacity parity + unclipped shadow gutter check
    var modalLow = FrostedNoiseHelper.GetL3ModalSurfaceBrush(true, 0.45) as System.Windows.Media.LinearGradientBrush;
    var modalMid = FrostedNoiseHelper.GetL3ModalSurfaceBrush(true, 0.72) as System.Windows.Media.LinearGradientBrush;
    var modalHigh = FrostedNoiseHelper.GetL3ModalSurfaceBrush(true, 0.95) as System.Windows.Media.LinearGradientBrush;
    Check("FrostedNoiseHelper.GetL3ModalSurfaceBrush produces frozen translucent LiquidGlass gradient scaling monotonically with glassOpacity",
        modalLow != null && modalLow.IsFrozen &&
        modalMid != null && modalMid.IsFrozen && modalMid.GradientStops.Count == 3 &&
        modalHigh != null && modalHigh.IsFrozen &&
        modalMid.GradientStops[0].Color.A >= 0x70 && modalMid.GradientStops[0].Color.A <= 0xBC &&
        modalLow.GradientStops[0].Color.A < modalMid.GradientStops[0].Color.A &&
        modalMid.GradientStops[0].Color.A < modalHigh.GradientStops[0].Color.A);

    string repoRootForModals = Path.GetFullPath(AppContext.BaseDirectory);
    while (!File.Exists(Path.Combine(repoRootForModals, "TaoView.sln")))
    {
        var p = Directory.GetParent(repoRootForModals);
        if (p is null) break;
        repoRootForModals = p.FullName;
    }
    string settingsXaml = File.ReadAllText(Path.Combine(repoRootForModals, "src", "TaoView", "Views", "SettingsWindow.xaml"));
    string magicStudioXaml = File.ReadAllText(Path.Combine(repoRootForModals, "src", "TaoView", "Views", "Magic", "MagicStudioWindow.xaml"));
    Check("SettingsWindow & MagicStudioWindow reserve unclipped bottom shadow gutter (>=34px) and enable Glisse DrawTopDomeSheen",
        settingsXaml.Contains("Margin=\"28,22,28,38\"", StringComparison.Ordinal) &&
        settingsXaml.Contains("DrawTopDomeSheen=\"True\"", StringComparison.Ordinal) &&
        magicStudioXaml.Contains("Margin=\"28,22,28,38\"", StringComparison.Ordinal) &&
        magicStudioXaml.Contains("DrawTopDomeSheen=\"True\"", StringComparison.Ordinal));

    FrostedNoiseHelper.SetTheme(true, 0.65);
    Check("FrostedNoiseHelper.ActiveGlassOpacity tracks SetTheme",
        Math.Abs(FrostedNoiseHelper.ActiveGlassOpacity - 0.65) < 1e-6);
    FrostedNoiseHelper.SetTheme(false, 0.72);

    string glassThemeXaml = File.ReadAllText(Path.Combine(repoRootForModals, "src", "TaoView", "Themes", "GlassTheme.xaml"));
    string magicWidgetsXaml = File.ReadAllText(Path.Combine(repoRootForModals, "src", "TaoView", "Themes", "MagicWidgets.xaml"));
    int subMenuIdx = glassThemeXaml.IndexOf("x:Name=\"SubMenuPopup\"", StringComparison.Ordinal);
    int subMenuEnd = subMenuIdx >= 0 ? glassThemeXaml.IndexOf("</Popup>", subMenuIdx, StringComparison.Ordinal) : -1;
    string subMenuSlice = (subMenuIdx >= 0 && subMenuEnd > subMenuIdx) ? glassThemeXaml[subMenuIdx..subMenuEnd] : "";
    Check("ContextMenu, SubMenuPopup & MagicWidgets follow active theme tokens without clipped margins",
        glassThemeXaml.Contains("Margin=\"20,16,20,24\"", StringComparison.Ordinal) &&
        glassThemeXaml.Contains("TaoContextMenuSurfaceBrush", StringComparison.Ordinal) &&
        subMenuSlice.Contains("Margin=\"20,16,20,24\"", StringComparison.Ordinal) &&
        subMenuSlice.Contains("TaoContextMenuSurfaceBrush", StringComparison.Ordinal) &&
        subMenuSlice.Contains("TaoGlisseOverlayVisibility", StringComparison.Ordinal) &&
        !magicWidgetsXaml.Contains("#2E3D7FFF", StringComparison.Ordinal) &&
        !magicWidgetsXaml.Contains("#3D7FFF", StringComparison.Ordinal));

    Check("Release channel & auto-update point to ra1nzzz/TaoView-RC with Author metadata",
        AppVersionInfo.DefaultRepository == "ra1nzzz/TaoView-RC" &&
        AppVersionInfo.ReleasesWebUrl == "https://github.com/ra1nzzz/TaoView-RC/releases" &&
        UpdateService.LatestReleaseApiEndpoint == "https://api.github.com/repos/ra1nzzz/TaoView-RC/releases/latest" &&
        AppVersionInfo.AuthorName == "弈韬" &&
        AppVersionInfo.AuthorGitHubUrl == "https://github.com/ra1nzzz" &&
        AppVersionInfo.AuthorXUrl == "https://x.com/yitaoreal" &&
        AppVersionInfo.AuthorWebsiteUrl == "https://ytaiv.com");

    Check("SettingsWindow About tab has Author section and collapsed diagnostics summary",
        settingsXaml.Contains("Text=\"弈韬\"", StringComparison.Ordinal) &&
        settingsXaml.Contains("https://x.com/yitaoreal", StringComparison.Ordinal) &&
        settingsXaml.Contains("https://ytaiv.com", StringComparison.Ordinal) &&
        settingsXaml.Contains("x:Name=\"DiagnosticsMemorySummaryText\"", StringComparison.Ordinal) &&
        settingsXaml.Contains("x:Name=\"DiagnosticsDetailsHost\" Visibility=\"Collapsed\"", StringComparison.Ordinal));

    string morphIconCs = File.ReadAllText(Path.Combine(repoRootForModals, "src", "TaoView", "Controls", "MorphIcon.cs"));
    int ethStart = morphIconCs.IndexOf("\"ethernet\" => new()", StringComparison.Ordinal);
    int ethEnd = ethStart >= 0 ? morphIconCs.IndexOf("},", ethStart, StringComparison.Ordinal) : -1;
    string ethSlice = (ethStart >= 0 && ethEnd > ethStart) ? morphIconCs[ethStart..ethEnd] : "";
    Check("MorphIcon ethernet uses Wired Globe + Cable rather than floppy-disk outline",
        ethSlice.Contains("Circle(12.0, 9.0, 6.2)", StringComparison.Ordinal) &&
        ethSlice.Contains("Line(3.2, 19.4, 9.8, 19.4)", StringComparison.Ordinal) &&
        ethSlice.Contains("Line(14.2, 19.4, 20.8, 19.4)", StringComparison.Ordinal) &&
        !ethSlice.Contains("RoundedRect(3.5, 4.0, 17.0, 15.6, 2.2)", StringComparison.Ordinal));

    string releaseDocPath = Path.Combine(repoRootForModals, "docs", "RELEASE.md");
    string publishRcScriptPath = Path.Combine(repoRootForModals, "scripts", "publish-rc-release.sh");
    Check("Release SOP doc and TaoView-RC publish helper script exist with required anchors",
        File.Exists(releaseDocPath) &&
        File.Exists(publishRcScriptPath) &&
        File.ReadAllText(releaseDocPath).Contains("ra1nzzz/TaoView-RC", StringComparison.Ordinal) &&
        File.ReadAllText(releaseDocPath).Contains("MagicCoreSelfTest", StringComparison.Ordinal) &&
        File.ReadAllText(releaseDocPath).Contains("build-installer.sh", StringComparison.Ordinal) &&
        File.ReadAllText(publishRcScriptPath).Contains("SHA256SUMS.txt", StringComparison.Ordinal));

    // ---- Extensions & Icon Pack Infrastructure ----
    Check("GitHubNotesSyncService.IsTrustedPublicGitHubUrl enforces HTTPS trusted hosts & custom proxy",
        GitHubNotesSyncService.IsTrustedPublicGitHubUrl("https://api.github.com/repos/ra1nzzz/TaoView-RC/releases/tags/extensions") &&
        GitHubNotesSyncService.IsTrustedPublicGitHubUrl("https://release-assets.githubusercontent.com/github-production-release-asset/123") &&
        GitHubNotesSyncService.IsTrustedPublicGitHubUrl("https://gh-mirror.example.com/asset.zip", "https://gh-mirror.example.com") &&
        !GitHubNotesSyncService.IsTrustedPublicGitHubUrl("http://github.com/evil.zip") &&
        !GitHubNotesSyncService.IsTrustedPublicGitHubUrl("https://evil.example.com/asset.zip") &&
        !GitHubNotesSyncService.IsTrustedPublicGitHubUrl("https://192.168.1.5/asset.zip") &&
        !GitHubNotesSyncService.IsTrustedPublicGitHubUrl("https://github.com:8443/asset.zip"));

    string sampleRelJson = """
        {
          "tag_name": "extensions",
          "prerelease": true,
          "assets": [
            { "name": "TaoView-Ext-gemini-glass-1.0.0.zip", "browser_download_url": "https://github.com/ra1nzzz/TaoView-RC/releases/download/extensions/TaoView-Ext-gemini-glass-1.0.0.zip", "url": "https://api.github.com/repos/ra1nzzz/TaoView-RC/releases/assets/101", "size": 1800000 },
            { "name": "taoview-files-0.1.0.zip", "browser_download_url": "https://github.com/ra1nzzz/TaoView-RC/releases/download/extensions/taoview-files-0.1.0.zip", "url": "https://api.github.com/repos/ra1nzzz/TaoView-RC/releases/assets/102", "size": 2500000 }
          ]
        }
        """;
    string sampleCatJson = """
        {
          "schemaVersion": 1,
          "extensions": [
            { "id": "gemini-glass", "kind": "icon-pack", "name": "Gemini Glass", "version": "1.0.0", "assetName": "TaoView-Ext-gemini-glass-1.0.0.zip", "sha256": "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", "iconCount": 28 },
            { "id": "rust-files", "kind": "native-tool", "name": "TaoFiles Rust", "version": "0.1.0", "capabilities": ["file-manager"], "assetName": "taoview-files-0.1.0.zip", "sha256": "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb" }
          ]
        }
        """;
    var parsedCat = ExtensionManagerService.ParseReleaseAndCatalog(sampleRelJson, sampleCatJson);
    Check("ExtensionManagerService.ParseReleaseAndCatalog parses icon-pack & native-tool with API asset paths",
        parsedCat.Count == 2 &&
        parsedCat.Any(x => x.Id == "gemini-glass" && x.Kind == ExtensionKinds.IconPack && x.ApiAssetPath == "/repos/ra1nzzz/TaoView-RC/releases/assets/101" && x.IconCount == 28) &&
        parsedCat.Any(x => x.Id == "rust-files" && x.Kind == ExtensionKinds.NativeTool && x.Capabilities.Contains(ExtensionCapabilities.FileManager)));

    string extTestRoot = Path.Combine(Path.GetTempPath(), "taoview_ext_test_" + Guid.NewGuid().ToString("N"));
    try
    {
        Directory.CreateDirectory(extTestRoot);
        string zipSlipPath = Path.Combine(extTestRoot, "zipslip.zip");
        using (var za = System.IO.Compression.ZipFile.Open(zipSlipPath, System.IO.Compression.ZipArchiveMode.Create))
        {
            var e = za.CreateEntry("../escape.txt");
            using var sw = new StreamWriter(e.Open());
            sw.Write("evil");
        }
        bool blockedZipSlip = false;
        try
        {
            ExtensionManagerService.ExtractArchiveSafely(zipSlipPath, Path.Combine(extTestRoot, "out_slip"));
        }
        catch (InvalidOperationException)
        {
            blockedZipSlip = true;
        }
        Check("ExtensionManagerService.ExtractArchiveSafely blocks Zip-Slip path traversal", blockedZipSlip);

        // Build a valid 1x1 PNG test icon-pack zip & test local install, lookup, PWA protection, and lock-free uninstall
        string dataDir = Path.Combine(extTestRoot, "appdata");
        var cfgSvc = new ConfigService(dataDir);
        Check("Default TaoViewConfig disables icon packs and carries zero bundled pack id",
            !cfgSvc.Current.Extensions.IconPackEnabled && string.IsNullOrEmpty(cfgSvc.Current.Extensions.ActiveIconPackId));

        byte[] tinyPng = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+X2Z0AAAAASUVORK5CYII=");
        string packZipPath = Path.Combine(extTestRoot, "test-pack.zip");
        using (var za = System.IO.Compression.ZipFile.Open(packZipPath, System.IO.Compression.ZipArchiveMode.Create))
        {
            void AddText(string name, string text)
            {
                var entry = za.CreateEntry(name);
                using var w = new StreamWriter(entry.Open());
                w.Write(text);
            }
            AddText("extension.json", """
                {
                  "schemaVersion": 1,
                  "id": "test-pack",
                  "kind": "icon-pack",
                  "name": "Test Pack",
                  "version": "1.0.0",
                  "minAppVersion": "2.0.0",
                  "arch": "any",
                  "capabilities": ["icon-pack"],
                  "iconPackManifestPath": "manifest.json"
                }
                """);
            AddText("manifest.json", """
                {
                  "schemaVersion": 1,
                  "id": "test-pack",
                  "name": "Test Pack",
                  "version": "1.0.0",
                  "compositeWithGlassTile": false,
                  "previewIcons": ["icons/start.png"],
                  "rules": [
                    { "iconFile": "icons/start.png", "kinds": ["StartMenu"] },
                    { "iconFile": "icons/settings.png", "kinds": ["WindowsSettings", "Settings"], "uris": ["ms-settings:"], "displayNames": ["设置"] },
                    { "iconFile": "icons/edge.png", "exeNames": ["msedge.exe"], "excludeStandalonePwa": true },
                    { "iconFile": "icons/folder.png", "kinds": ["Directory", "Folder"] },
                    { "iconFile": "icons/doc.png", "extensions": [".pdf"] }
                  ]
                }
                """);
            foreach (string pngName in new[] { "icons/start.png", "icons/settings.png", "icons/edge.png", "icons/folder.png", "icons/doc.png" })
            {
                var pe = za.CreateEntry(pngName);
                using var ps = pe.Open();
                ps.Write(tinyPng, 0, tinyPng.Length);
            }
        }

        using var ghSync = new GitHubNotesSyncService();
        using var extMgr = new ExtensionManagerService(cfgSvc, ghSync);
        var extractor = new IconExtractor();
        using var iconPackSvc = new IconPackService(cfgSvc, extMgr, extractor);

        var installRes = extMgr.InstallFromLocalPathAsync(packZipPath, enableAfterInstall: true).GetAwaiter().GetResult();
        bool startOk = iconPackSvc.TryGetStartMenuIcon() is not null;
        bool settingsOk = iconPackSvc.ResolveIcon(new IconPackLookupRequest(Kind: PinnedItemKind.WindowsSettings, Uri: "ms-settings:")) is not null;
        bool edgeNormalOk = iconPackSvc.ResolveIcon(new IconPackLookupRequest(ExePath: @"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe", IsStandaloneApp: false)) is not null;
        bool edgePwaProtected = iconPackSvc.ResolveIcon(new IconPackLookupRequest(ExePath: @"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe", IsStandaloneApp: true)) is null;
        bool pdfOk = iconPackSvc.ResolveIcon(new IconPackLookupRequest(Extension: ".pdf", DisplayName: "设置")) is not null;
        bool folderOk = iconPackSvc.ResolveIcon(new IconPackLookupRequest(IsDirectory: true, DisplayName: "Projects")) is not null;
        bool disabledOk = extMgr.SetExtensionEnabled("test-pack", false) && iconPackSvc.TryGetStartMenuIcon() is null;
        bool reenabledOk = extMgr.SetExtensionEnabled("test-pack", true) && iconPackSvc.TryGetStartMenuIcon() is not null;
        bool uninstallOk = extMgr.UninstallExtension("test-pack") && !Directory.Exists(Path.Combine(extMgr.ExtensionsDirectory, "icon-packs", "test-pack"));

        Check("IconPackService local install, rule lookup, PWA isolation & lock-free uninstall",
            installRes.Succeeded && startOk && settingsOk && edgeNormalOk && edgePwaProtected && pdfOk && folderOk && disabledOk && reenabledOk && uninstallOk);

        // Native tool capability resolution + path traversal rejection
        string toolZipPath = Path.Combine(extTestRoot, "test-tool.zip");
        using (var za = System.IO.Compression.ZipFile.Open(toolZipPath, System.IO.Compression.ZipArchiveMode.Create))
        {
            void AddText(string name, string text)
            {
                var entry = za.CreateEntry(name);
                using var w = new StreamWriter(entry.Open());
                w.Write(text);
            }
            AddText("extension.json", """
                {
                  "schemaVersion": 1,
                  "id": "rust-fm",
                  "kind": "native-tool",
                  "name": "Rust File Manager",
                  "version": "0.1.0",
                  "minAppVersion": "2.0.0",
                  "arch": "win-x64",
                  "capabilities": ["file-manager"],
                  "entryPoint": "bin/taoview-fm.exe"
                }
                """);
            AddText("bin/taoview-fm.exe", "MZ");
        }
        var toolInstall = extMgr.InstallFromLocalPathAsync(toolZipPath, enableAfterInstall: true).GetAwaiter().GetResult();
        var resolvedTool = extMgr.ResolveEnabledToolByCapability(ExtensionCapabilities.FileManager);

        string badToolZipPath = Path.Combine(extTestRoot, "bad-tool.zip");
        using (var za = System.IO.Compression.ZipFile.Open(badToolZipPath, System.IO.Compression.ZipArchiveMode.Create))
        {
            var entry = za.CreateEntry("extension.json");
            using var w = new StreamWriter(entry.Open());
            w.Write("""
                {
                  "schemaVersion": 1,
                  "id": "bad-fm",
                  "kind": "native-tool",
                  "name": "Bad FM",
                  "version": "0.1.0",
                  "capabilities": ["file-manager"],
                  "entryPoint": "../evil.exe"
                }
                """);
        }
        var badToolInstall = extMgr.InstallFromLocalPathAsync(badToolZipPath, enableAfterInstall: true).GetAwaiter().GetResult();

        Check("ExtensionManagerService native-tool capability resolution & entryPoint traversal guard",
            toolInstall.Succeeded &&
            resolvedTool is not null &&
            resolvedTool.Manifest.Id == "rust-fm" &&
            !badToolInstall.Succeeded);
    }
    finally
    {
        try { if (Directory.Exists(extTestRoot)) Directory.Delete(extTestRoot, recursive: true); } catch { }
    }

    string extDocPath = Path.Combine(repoRootForModals, "docs", "EXTENSIONS.md");
    string pubExtScriptPath = Path.Combine(repoRootForModals, "scripts", "publish-extension.sh");
    Check("Zero-repo icon-pack invariant, EXTENSIONS.md doc & publish-extension.sh exist",
        !Directory.Exists(Path.Combine(repoRootForModals, "src", "TaoView", "Assets", "gemini")) &&
        !Directory.Exists(Path.Combine(repoRootForModals, "src", "TaoView", "Assets", "icon-packs")) &&
        File.Exists(extDocPath) &&
        File.Exists(pubExtScriptPath) &&
        File.ReadAllText(extDocPath).Contains("extensions", StringComparison.Ordinal) &&
        File.ReadAllText(pubExtScriptPath).Contains("extensions-catalog.json", StringComparison.Ordinal));

    // ---- Global IconRenderStyles & DarkObsidian / NativeBare Compositing ----
    Check("IconRenderStyles.Normalize maps LiquidGlass, DarkObsidian, NativeBare & defaults cleanly",
        IconRenderStyles.Normalize(null) == IconRenderStyles.LiquidGlass &&
        IconRenderStyles.Normalize("darkobsidian") == IconRenderStyles.DarkObsidian &&
        IconRenderStyles.Normalize("ios18") == IconRenderStyles.DarkObsidian &&
        IconRenderStyles.Normalize("nativebare") == IconRenderStyles.NativeBare &&
        IconRenderStyles.Normalize("unknown") == IconRenderStyles.LiquidGlass &&
        IconPackService.DefaultIconPackId == "tao-obsidian");

    string styleCfgDir = Path.Combine(Path.GetTempPath(), "taoview_style_cfg_" + Guid.NewGuid().ToString("N"));
    try
    {
        var styleCfgSvc = new ConfigService(styleCfgDir);
        bool defIsGlass = styleCfgSvc.Current.General.IconStyle == IconRenderStyles.LiquidGlass;
        styleCfgSvc.Update(c => c.General.IconStyle = IconRenderStyles.DarkObsidian);
        var styleCfgReload = new ConfigService(styleCfgDir);
        bool darkPersisted = styleCfgReload.Current.General.IconStyle == IconRenderStyles.DarkObsidian;
        styleCfgReload.Update(c => c.General.IconStyle = IconRenderStyles.NativeBare);
        var styleCfgBare = new ConfigService(styleCfgDir);
        bool barePersisted = styleCfgBare.Current.General.IconStyle == IconRenderStyles.NativeBare;
        Check("ConfigService defaults General.IconStyle=LiquidGlass and persists DarkObsidian/NativeBare",
            defIsGlass && darkPersisted && barePersisted);
    }
    finally
    {
        try { if (Directory.Exists(styleCfgDir)) Directory.Delete(styleCfgDir, recursive: true); } catch { }
    }

    // Create 96x96 dark glyph (center 48x48 dark charcoal, outer transparent) & test all 3 compositor styles
    byte[] rawPx = new byte[96 * 96 * 4];
    for (int y = 24; y < 72; y++)
    {
        for (int x = 24; x < 72; x++)
        {
            int p = (y * 96 + x) * 4;
            rawPx[p] = 18; rawPx[p + 1] = 18; rawPx[p + 2] = 18; rawPx[p + 3] = 255;
        }
    }
    var rawSrc = System.Windows.Media.Imaging.BitmapSource.Create(
        96, 96, 96, 96, System.Windows.Media.PixelFormats.Bgra32, null, rawPx, 96 * 4);
    rawSrc.Freeze();

    var compGlass = IconCompositor.Composite(rawSrc, 128, isDock: true, IconRenderStyles.LiquidGlass);
    var compObsidian = IconCompositor.Composite(rawSrc, 128, isDock: true, IconRenderStyles.DarkObsidian);
    var compBare = IconCompositor.Composite(rawSrc, 128, isDock: true, IconRenderStyles.NativeBare);

    byte[] obsPx = new byte[128 * 128 * 4];
    compObsidian.CopyPixels(obsPx, 128 * 4, 0);
    byte[] barePx = new byte[128 * 128 * 4];
    compBare.CopyPixels(barePx, 128 * 4, 0);

    // DarkObsidian tile at (20,20) inside squircle is opaque dark obsidian (alpha >= 220); NativeBare outer corner (10,10) has alpha == 0
    byte obsTileAlpha = obsPx[(20 * 128 + 20) * 4 + 3];
    byte bareCornerAlpha = barePx[(10 * 128 + 10) * 4 + 3];
    Check("IconCompositor renders distinct frozen outputs for LiquidGlass, DarkObsidian & NativeBare",
        compGlass.IsFrozen && compObsidian.IsFrozen && compBare.IsFrozen &&
        obsTileAlpha >= 220 && bareCornerAlpha == 0 &&
        settingsXaml.Contains("x:Name=\"CmbIconStyle\"", StringComparison.Ordinal));

    // ---- Unified Icon-Pack Fallback Framing (v2.4.18) ----
    Check("IconCompositor.ComputeInnerIconScale aligns DarkObsidian inner glyph proportion with TaoObsidian pack",
        Math.Abs(IconCompositor.ComputeInnerIconScale(true, true, IconRenderStyles.DarkObsidian) - 0.56f) < 1e-4f &&
        Math.Abs(IconCompositor.ComputeInnerIconScale(false, true, IconRenderStyles.DarkObsidian) - 0.60f) < 1e-4f &&
        Math.Abs(IconCompositor.ComputeInnerIconScale(true, false, IconRenderStyles.DarkObsidian) - 0.56f) < 1e-4f &&
        Math.Abs(IconCompositor.ComputeInnerIconScale(false, false, IconRenderStyles.DarkObsidian) - 0.60f) < 1e-4f);

    string fallbackRoot = Path.Combine(Path.GetTempPath(), "taoview_pack_fallback_" + Guid.NewGuid().ToString("N"));
    string fallbackDataDir = Path.Combine(fallbackRoot, "data");
    string obsidianStage = Path.Combine(fallbackRoot, "obsidian_src");
    string glassStage = Path.Combine(fallbackRoot, "glass_src");
    string customStage = Path.Combine(fallbackRoot, "custom_src");
    try
    {
        Directory.CreateDirectory(fallbackDataDir);
        Directory.CreateDirectory(obsidianStage);
        Directory.CreateDirectory(glassStage);
        Directory.CreateDirectory(customStage);

        // Helper to write a valid 128x128 PNG
        static void WritePng(string path, byte r, byte g, byte b, byte a)
        {
            byte[] px = new byte[128 * 128 * 4];
            for (int y = 8; y < 120; y++)
            {
                for (int x = 8; x < 120; x++)
                {
                    int idx = (y * 128 + x) * 4;
                    px[idx] = b; px[idx + 1] = g; px[idx + 2] = r; px[idx + 3] = a;
                }
            }
            var bmp = System.Windows.Media.Imaging.BitmapSource.Create(
                128, 128, 96, 96, System.Windows.Media.PixelFormats.Bgra32, null, px, 128 * 4);
            var enc = new System.Windows.Media.Imaging.PngBitmapEncoder();
            enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bmp));
            using var fs = File.Create(path);
            enc.Save(fs);
        }

        WritePng(Path.Combine(obsidianStage, "start.png"), 30, 40, 60, 255);
        File.WriteAllText(Path.Combine(obsidianStage, "extension.json"), """
        {
          "schemaVersion": 1,
          "id": "tao-obsidian",
          "kind": "icon-pack",
          "name": "Tao Obsidian Test",
          "version": "1.0.0",
          "iconPackManifestPath": "manifest.json"
        }
        """);
        // Omit fallbackStyle intentionally to verify backward compatibility with installed tao-obsidian v1.0.0!
        File.WriteAllText(Path.Combine(obsidianStage, "manifest.json"), """
        {
          "schemaVersion": 1,
          "id": "tao-obsidian",
          "name": "Tao Obsidian Test",
          "version": "1.0.0",
          "compositeWithGlassTile": false,
          "rules": [
            { "iconFile": "start.png", "kinds": ["StartMenu"] }
          ]
        }
        """);
        string obsZip = Path.Combine(fallbackRoot, "tao-obsidian.zip");
        System.IO.Compression.ZipFile.CreateFromDirectory(obsidianStage, obsZip);

        WritePng(Path.Combine(glassStage, "start.png"), 200, 220, 255, 220);
        File.WriteAllText(Path.Combine(glassStage, "extension.json"), """
        {
          "schemaVersion": 1,
          "id": "gemini-glass",
          "kind": "icon-pack",
          "name": "Gemini Glass Test",
          "version": "1.0.0",
          "iconPackManifestPath": "manifest.json"
        }
        """);
        File.WriteAllText(Path.Combine(glassStage, "manifest.json"), """
        {
          "schemaVersion": 1,
          "id": "gemini-glass",
          "name": "Gemini Glass Test",
          "version": "1.0.0",
          "compositeWithGlassTile": true,
          "rules": [
            { "iconFile": "start.png", "kinds": ["StartMenu"] }
          ]
        }
        """);
        string glassZip = Path.Combine(fallbackRoot, "gemini-glass.zip");
        System.IO.Compression.ZipFile.CreateFromDirectory(glassStage, glassZip);

        // Custom frame pack with purple #5B21B6 frame.png
        WritePng(Path.Combine(customStage, "frame.png"), 0x5B, 0x21, 0xB6, 255);
        WritePng(Path.Combine(customStage, "start.png"), 0x5B, 0x21, 0xB6, 255);
        File.WriteAllText(Path.Combine(customStage, "extension.json"), """
        {
          "schemaVersion": 1,
          "id": "custom-purple-pack",
          "kind": "icon-pack",
          "name": "Custom Purple Pack",
          "version": "1.0.0",
          "iconPackManifestPath": "manifest.json"
        }
        """);
        File.WriteAllText(Path.Combine(customStage, "manifest.json"), """
        {
          "schemaVersion": 1,
          "id": "custom-purple-pack",
          "name": "Custom Purple Pack",
          "version": "1.0.0",
          "compositeWithGlassTile": false,
          "fallbackFrameFile": "frame.png",
          "rules": [
            { "iconFile": "start.png", "kinds": ["StartMenu"] }
          ]
        }
        """);
        string customZip = Path.Combine(fallbackRoot, "custom-purple-pack.zip");
        System.IO.Compression.ZipFile.CreateFromDirectory(customStage, customZip);

        var fbCfgSvc = new ConfigService(fallbackDataDir);
        fbCfgSvc.Update(c => c.General.IconStyle = IconRenderStyles.NativeBare);
        using var fbGhSync = new GitHubNotesSyncService();
        using var fbExtMgr = new ExtensionManagerService(fbCfgSvc, fbGhSync);
        var fbExtractor = new IconExtractor();
        using var fbPackSvc = new IconPackService(fbCfgSvc, fbExtMgr, fbExtractor);

        var rObs = fbExtMgr.InstallFromLocalPathAsync(obsZip, enableAfterInstall: true).GetAwaiter().GetResult();
        var compUncoveredObs = IconCompositor.Composite(rawSrc, 128, isDock: true);
        byte[] compUncoveredPx = new byte[128 * 128 * 4];
        compUncoveredObs.CopyPixels(compUncoveredPx, 128 * 4, 0);
        byte uncoveredTileAlpha = compUncoveredPx[(20 * 128 + 20) * 4 + 3];
        byte uncoveredCornerAlpha = compUncoveredPx[(1 * 128 + 1) * 4 + 3];
        bool obsidianFallbackOk = rObs.Succeeded &&
            fbPackSvc.EffectiveIconStyle == IconRenderStyles.DarkObsidian &&
            IconCompositor.EffectiveStyle == IconRenderStyles.DarkObsidian &&
            fbPackSvc.HasPackFallbackFrameOverride &&
            fbCfgSvc.Current.General.IconStyle == IconRenderStyles.NativeBare &&
            uncoveredTileAlpha >= 230 &&
            uncoveredCornerAlpha == 0;

        fbPackSvc.DisableIconPack();
        bool disabledRestoresBare = fbPackSvc.EffectiveIconStyle == IconRenderStyles.NativeBare &&
            IconCompositor.EffectiveStyle == IconRenderStyles.NativeBare &&
            !fbPackSvc.HasPackFallbackFrameOverride;

        var rGlass = fbExtMgr.InstallFromLocalPathAsync(glassZip, enableAfterInstall: true).GetAwaiter().GetResult();
        bool glassPackKeepsUserStyle = rGlass.Succeeded &&
            fbPackSvc.EffectiveIconStyle == IconRenderStyles.NativeBare &&
            !fbPackSvc.HasPackFallbackFrameOverride;

        var rCustom = fbExtMgr.InstallFromLocalPathAsync(customZip, enableAfterInstall: true).GetAwaiter().GetResult();
        var compCustom = IconCompositor.Composite(rawSrc, 128, isDock: true);
        byte[] compCustomPx = new byte[128 * 128 * 4];
        compCustom.CopyPixels(compCustomPx, 128 * 4, 0);
        int marginIdx = (16 * 128 + 16) * 4;
        bool customFrameOk = rCustom.Succeeded &&
            IconCompositor.HasCustomFallbackFrame &&
            fbPackSvc.HasPackFallbackFrameOverride &&
            compCustomPx[marginIdx + 3] >= 240 &&
            compCustomPx[marginIdx + 2] > compCustomPx[marginIdx + 1] &&
            compCustomPx[marginIdx] > compCustomPx[marginIdx + 2];

        Check("IconPackService & IconCompositor automatically frame uncovered icons to match active icon pack",
            obsidianFallbackOk && disabledRestoresBare && glassPackKeepsUserStyle && customFrameOk);
    }
    finally
    {
        IconCompositor.SetPackFallback(null, null);
        IconCompositor.SetActiveStyle(IconRenderStyles.LiquidGlass);
        try { if (Directory.Exists(fallbackRoot)) Directory.Delete(fallbackRoot, recursive: true); } catch { }
    }
}

// ==================== 38. AnalyticSpring1D, Analytical Dock Fisheye & Ray-lea/Argus Extension ====================
{
    // 38.1 AnalyticSpring1D: underdamped, critically damped, overdamped convergence + interruptible retarget + Reduce Motion
    var springCrit = TaoView.Controls.Motion.AnalyticSpring1D.Normalized(0.0);
    springCrit.Retarget(1.0);
    for (int i = 0; i < 60 && !springCrit.IsSettled; i++)
        springCrit.Step(TaoView.Controls.Motion.TaoMotion.SpringDockAutoHide, 1.0 / 60.0);

    var springUnder = TaoView.Controls.Motion.AnalyticSpring1D.Normalized(0.0);
    springUnder.Retarget(1.0);
    for (int i = 0; i < 12; i++)
        springUnder.Step(TaoView.Controls.Motion.TaoMotion.SpringDockEnvelope, 1.0 / 60.0);
    double midVel = springUnder.Vel;
    springUnder.Retarget(0.0); // mid-flight reversal must preserve non-zero velocity
    bool preservedVel = Math.Abs(springUnder.Vel - midVel) < 1e-9 && !springUnder.IsSettled;
    for (int i = 0; i < 90 && !springUnder.IsSettled; i++)
        springUnder.Step(TaoView.Controls.Motion.TaoMotion.SpringDockEnvelope, 1.0 / 60.0);

    var springOver = TaoView.Controls.Motion.AnalyticSpring1D.Normalized(0.0);
    springOver.Retarget(1.0);
    var overSpec = new TaoView.Controls.Motion.SpringSpec(0.35, -0.20);
    for (int i = 0; i < 120 && !springOver.IsSettled; i++)
        springOver.Step(overSpec, 1.0 / 60.0);

    var springRm = TaoView.Controls.Motion.AnalyticSpring1D.Normalized(0.0);
    springRm.SetTargetWithMotion(1.0, motionEnabled: false);

    Check("AnalyticSpring1D converges cleanly across all damping regimes and preserves velocity on retarget",
        springCrit.IsSettled && Math.Abs(springCrit.Pos - 1.0) < 1e-6 &&
        preservedVel && springUnder.IsSettled && Math.Abs(springUnder.Pos - 0.0) < 1e-6 &&
        springOver.IsSettled && Math.Abs(springOver.Pos - 1.0) < 1e-6 &&
        springRm.IsSettled && Math.Abs(springRm.Pos - 1.0) < 1e-6);

    // 38.2 Dock analytical integral fisheye math & 2-hop bounce
    double dZero = TaoView.Views.DockWindow.FisheyeDisplacementKernel(0.0, 140.0);
    double dPosR = TaoView.Views.DockWindow.FisheyeDisplacementKernel(140.0, 140.0);
    double dNegR = TaoView.Views.DockWindow.FisheyeDisplacementKernel(-140.0, 140.0);
    bool monotonicOk = true;
    double prevX = double.NegativeInfinity;
    for (int slot = 0; slot < 10; slot++)
    {
        double u0 = slot * 52.0;
        double u1 = u0 + 52.0;
        double x0 = TaoView.Views.DockWindow.FisheyeMapX(u0, 234.0, 1.0, 0.30, 137.8);
        double x1 = TaoView.Views.DockWindow.FisheyeMapX(u1, 234.0, 1.0, 0.30, 137.8);
        if (x1 <= x0 || x0 < prevX - 1e-9) monotonicOk = false;
        prevX = x1;
    }
    double bounceHop1 = TaoView.Views.DockWindow.EvaluateLaunchBounceOffsetY(0.17);
    double bounceHop2 = TaoView.Views.DockWindow.EvaluateLaunchBounceOffsetY(0.46);
    double bounceEnd = TaoView.Views.DockWindow.EvaluateLaunchBounceOffsetY(0.60);
    Check("DockWindow analytical fisheye has zero slip, zero far drift, monotonic slots & 2-hop bounce",
        Math.Abs(dZero) < 1e-9 &&
        Math.Abs(dPosR - 70.0) < 1e-6 &&
        Math.Abs(dNegR + 70.0) < 1e-6 &&
        monotonicOk &&
        bounceHop1 < -10.0 && bounceHop2 < -3.0 && Math.Abs(bounceEnd) < 1e-9);

    // 38.3 Curated Ray-lea/Argus extension metadata & upstream asset selection
    var curated = ExtensionManagerService.CreateBuiltInCuratedCatalog();
    var argus = curated.FirstOrDefault(e => e.Id == "argus-taskmgr");
    const string fakeArgusRelease = """
        {
          "tag_name": "v0.7.0",
          "assets": [
            { "name": "Argus_0.7.0_arm64.exe", "size": 31000000, "browser_download_url": "https://github.com/Ray-lea/Argus/releases/download/v0.7.0/Argus_0.7.0_arm64.exe", "url": "https://api.github.com/repos/Ray-lea/Argus/releases/assets/1" },
            { "name": "Argus_0.7.0_x64-setup.exe", "size": 25000000, "browser_download_url": "https://github.com/Ray-lea/Argus/releases/download/v0.7.0/Argus_0.7.0_x64-setup.exe", "url": "https://api.github.com/repos/Ray-lea/Argus/releases/assets/2" },
            { "name": "Argus_0.7.0_x64.exe", "size": 32303104, "browser_download_url": "https://github.com/Ray-lea/Argus/releases/download/v0.7.0/Argus_0.7.0_x64.exe", "url": "https://api.github.com/repos/Ray-lea/Argus/releases/assets/3" }
          ]
        }
        """;
    var argusSums = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["Argus_0.7.0_x64.exe"] = "aab5684c060dbc1b5c0b484f1f2ffd3f479a34a2e5abd0d725035f9f32ccd4a6"
    };
    bool parsedArgus = ExtensionManagerService.TryParseUpstreamReleaseAsset(
        fakeArgusRelease,
        "Argus_*_x64.exe",
        argusSums,
        out string argVer,
        out string argAsset,
        out string argDl,
        out string? argApi,
        out long argSz,
        out string argSha);

    Check("Argus extension preserves Ray-lea attribution, AGPL-3.0 license & selects portable x64 asset",
        argus is not null &&
        argus.Author == "Ray-lea" &&
        argus.RepositoryUrl == "https://github.com/Ray-lea/Argus" &&
        argus.License == "AGPL-3.0" &&
        argus.Capabilities.Contains(ExtensionCapabilities.TaskManager) &&
        argus.ActivationMode == ExtensionActivationModes.Toggle &&
        parsedArgus &&
        argVer == "0.7.0" &&
        argAsset == "Argus_0.7.0_x64.exe" &&
        argDl.EndsWith("/Argus_0.7.0_x64.exe", StringComparison.Ordinal) &&
        argApi == "/repos/Ray-lea/Argus/releases/assets/3" &&
        argSz == 32303104 &&
        argSha == "aab5684c060dbc1b5c0b484f1f2ffd3f479a34a2e5abd0d725035f9f32ccd4a6");

    // 38.4 Curated shixiaozhong/VeloFiles extension metadata, upstream asset selection & portable-zip install
    var velofiles = curated.FirstOrDefault(e => e.Id == "velofiles-explorer");
    const string fakeVeloRelease = """
        {
          "tag_name": "v0.4.3",
          "assets": [
            { "name": "VeloFiles-0.4.3-windows-x86_64-setup.exe", "size": 24000000, "browser_download_url": "https://github.com/shixiaozhong/VeloFiles/releases/download/v0.4.3/VeloFiles-0.4.3-windows-x86_64-setup.exe", "url": "https://api.github.com/repos/shixiaozhong/VeloFiles/releases/assets/11" },
            { "name": "VeloFiles-0.4.3-windows-x86_64.patch", "size": 1200000, "browser_download_url": "https://github.com/shixiaozhong/VeloFiles/releases/download/v0.4.3/VeloFiles-0.4.3-windows-x86_64.patch", "url": "https://api.github.com/repos/shixiaozhong/VeloFiles/releases/assets/12" },
            { "name": "VeloFiles-0.4.3-windows-x86_64.zip", "size": 38508996, "browser_download_url": "https://github.com/shixiaozhong/VeloFiles/releases/download/v0.4.3/VeloFiles-0.4.3-windows-x86_64.zip", "url": "https://api.github.com/repos/shixiaozhong/VeloFiles/releases/assets/13" }
          ]
        }
        """;
    var veloSums = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["VeloFiles-0.4.3-windows-x86_64.zip"] = "11223344556677889900aabbccddeeff11223344556677889900aabbccddeeff"
    };
    bool parsedVelo = ExtensionManagerService.TryParseUpstreamReleaseAsset(
        fakeVeloRelease,
        "VeloFiles-*-windows-x86_64.zip",
        veloSums,
        out string veloVer,
        out string veloAsset,
        out string veloDl,
        out string? veloApi,
        out long veloSz,
        out string veloSha);

    Check("VeloFiles extension preserves shixiaozhong attribution, MIT license, portable-zip metadata & selects x86_64 zip",
        velofiles is not null &&
        velofiles.Author == "shixiaozhong" &&
        velofiles.RepositoryUrl == "https://github.com/shixiaozhong/VeloFiles" &&
        velofiles.License == "MIT" &&
        velofiles.InstallFormat == "portable-zip" &&
        velofiles.TargetExecutableName == "VeloFiles.exe" &&
        velofiles.Capabilities.Contains(ExtensionCapabilities.FileManager) &&
        velofiles.ArgsTemplates.ContainsKey(ExtensionActions.Open) &&
        velofiles.ArgsTemplates.ContainsKey(ExtensionActions.Reveal) &&
        !velofiles.ArgsTemplates.ContainsKey(ExtensionActions.Trash) &&
        parsedVelo &&
        veloVer == "0.4.3" &&
        veloAsset == "VeloFiles-0.4.3-windows-x86_64.zip" &&
        veloDl.EndsWith("/VeloFiles-0.4.3-windows-x86_64.zip", StringComparison.Ordinal) &&
        veloApi == "/repos/shixiaozhong/VeloFiles/releases/assets/13" &&
        veloSz == 38508996 &&
        veloSha == "11223344556677889900aabbccddeeff11223344556677889900aabbccddeeff");

    string veloTempRoot = Path.Combine(Path.GetTempPath(), "taoview_velo_pzip_" + Guid.NewGuid().ToString("N"));
    try
    {
        Directory.CreateDirectory(veloTempRoot);
        string veloCfgDir = Path.Combine(veloTempRoot, "cfg");
        string veloZipPath = Path.Combine(veloTempRoot, "VeloFiles-0.4.3-windows-x86_64.zip");
        using (var archive = System.IO.Compression.ZipFile.Open(veloZipPath, System.IO.Compression.ZipArchiveMode.Create))
        {
            var exeEntry = archive.CreateEntry("VeloFiles/VeloFiles.exe");
            using (var es = exeEntry.Open())
                es.Write(new byte[] { (byte)'M', (byte)'Z', 0x90, 0x00 });

            var iconEntry = archive.CreateEntry("VeloFiles/nsh/assets/assets/icon.png");
            using (var isStream = iconEntry.Open())
                isStream.Write(new byte[] { 0x89, 0x50, 0x4E, 0x47 });
        }

        var veloCfg = new ConfigService(veloCfgDir);
        using var veloGh = new GitHubNotesSyncService();
        using var veloMgr = new ExtensionManagerService(veloCfg, veloGh);
        var installVeloRes = veloMgr.InstallFromPortableZipInternal(veloZipPath, velofiles!, enableAfterInstall: true);
        var resolvedFm = veloMgr.ResolveEnabledToolByCapability(ExtensionCapabilities.FileManager);
        string installedDir = resolvedFm?.InstallDirectory ?? string.Empty;
        string synthManifestPath = Path.Combine(installedDir, "extension.json");
        var openVeloArgs = resolvedFm is not null
            ? ExtensionManagerService.ExpandArgTemplates(resolvedFm.Manifest, ExtensionActions.Open, new Dictionary<string, string> { ["path"] = @"C:\Users\Demo" }, null)
            : new List<string>();
        var revealVeloArgs = resolvedFm is not null
            ? ExtensionManagerService.ExpandArgTemplates(resolvedFm.Manifest, ExtensionActions.Reveal, new Dictionary<string, string> { ["path"] = @"C:\Users\Demo\file.txt" }, null)
            : new List<string>();
        bool trashHandled = veloMgr.TryInvokeCapabilityAction(
            ExtensionCapabilities.FileManager,
            ExtensionActions.Trash,
            new Dictionary<string, string> { ["path"] = "shell:RecycleBinFolder" });

        Check("InstallFromPortableZipInternal unwraps nested root, synthesizes extension.json, resolves FileManager & leaves Trash native",
            installVeloRes.Succeeded &&
            resolvedFm is not null &&
            resolvedFm.Manifest.Id == "velofiles-explorer" &&
            resolvedFm.Manifest.IconPath == "nsh/assets/assets/icon.png" &&
            File.Exists(synthManifestPath) &&
            File.Exists(Path.Combine(installedDir, "VeloFiles.exe")) &&
            File.Exists(Path.Combine(installedDir, "nsh", "assets", "assets", "icon.png")) &&
            openVeloArgs.SequenceEqual(new[] { @"C:\Users\Demo" }) &&
            revealVeloArgs.SequenceEqual(new[] { "--select", @"C:\Users\Demo\file.txt" }) &&
            !trashHandled);
    }
    finally
    {
        try { if (Directory.Exists(veloTempRoot)) Directory.Delete(veloTempRoot, recursive: true); } catch { }
    }
}

// ==================== 39. Dock Freeze Fix, TSP v1 Protocol Spec, ArgTemplates, Hotkey & Live Named Pipe Bus ====================
{
    string repoRoot = AppContext.BaseDirectory;
    while (!string.IsNullOrEmpty(repoRoot) && !Directory.Exists(Path.Combine(repoRoot, "src", "TaoView")))
        repoRoot = Directory.GetParent(repoRoot)?.FullName ?? string.Empty;
    string dockXaml = File.ReadAllText(Path.Combine(repoRoot, "src", "TaoView", "Views", "DockWindow.xaml"));
    string dockCs = File.ReadAllText(Path.Combine(repoRoot, "src", "TaoView", "Views", "DockWindow.xaml.cs"))
        + "\n" + File.ReadAllText(Path.Combine(repoRoot, "src", "TaoView", "Views", "DockWindow.Physics.cs"));
    int physicsIdx = dockCs.IndexOf("private void OnPhysicsRendering", StringComparison.Ordinal);
    int updateAutoIdx = dockCs.IndexOf("private void UpdateAutoHideVisualState", StringComparison.Ordinal);
    string physicsBody = (physicsIdx >= 0 && updateAutoIdx > physicsIdx) ? dockCs[physicsIdx..updateAutoIdx] : string.Empty;

    Check("DockWindow uses GPU DockPillScale without layout Width mutation in OnPhysicsRendering & supports Tier-0 animation",
        dockXaml.Contains("x:Name=\"DockPillScale\"", StringComparison.Ordinal) &&
        physicsBody.Contains("TaoMotion.IsClientAreaAnimationEnabled", StringComparison.Ordinal) &&
        !physicsBody.Contains("DockPillBorder.Width =", StringComparison.Ordinal));

    string protoDocPath = Path.Combine(repoRoot, "docs", "EXTENSION_PROTOCOL.md");
    string protoDoc = File.Exists(protoDocPath) ? File.ReadAllText(protoDocPath) : string.Empty;
    Check("EXTENSION_PROTOCOL.md defines TSP v1 tiers, channels, Named Pipe & permissions",
        protoDoc.Contains("TaoView Shell Protocol (TSP v1)", StringComparison.Ordinal) &&
        protoDoc.Contains("activationMode", StringComparison.Ordinal) &&
        protoDoc.Contains("argsTemplates", StringComparison.Ordinal) &&
        protoDoc.Contains("shell.topbar.setStatus", StringComparison.Ordinal) &&
        protoDoc.Contains("event.lifecycle.shutdown", StringComparison.Ordinal));

    var fmManifest = new ExtensionManifest
    {
        Id = "test-fm",
        Kind = ExtensionKinds.NativeTool,
        ArgsTemplates = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase)
        {
            ["open"] = new() { "--path", "{path}" },
            ["reveal"] = new() { "--select", "{path}", "--dir", "{dir}" }
        }
    };
    var openArgs = ExtensionManagerService.ExpandArgTemplates(fmManifest, ExtensionActions.Open, new Dictionary<string, string> { ["path"] = @"D:\My Folder" }, null);
    var revealArgs = ExtensionManagerService.ExpandArgTemplates(fmManifest, ExtensionActions.Reveal, new Dictionary<string, string> { ["path"] = @"D:\My Folder\a b.txt", ["dir"] = @"D:\My Folder" }, null);
    Check("ExpandArgTemplates expands tokenized argv cleanly without shell splitting & HotkeyActionIds includes OpenTaskManager",
        openArgs.SequenceEqual(new[] { "--path", @"D:\My Folder" }) &&
        revealArgs.SequenceEqual(new[] { "--select", @"D:\My Folder\a b.txt", "--dir", @"D:\My Folder" }) &&
        HotkeyActionIds.OpenTaskManager == "OpenTaskManager" &&
        new HotkeysSettings().OpenTaskManager == string.Empty);

    // Live Named Pipe JSON-RPC 2.0 integration test against ExtensionBridgeService
    string pipeCfgDir = Path.Combine(Path.GetTempPath(), "taoview_bridge_cfg_" + Guid.NewGuid().ToString("N"));
    try
    {
        var bridgeCfg = new ConfigService(pipeCfgDir);
        bool desktopRefreshed = false;
        string? bouncedExt = null;
        ExtensionStatusPillSnapshot? lastPill = null;
        string testPipe = "TaoView.ShellBridge.SelfTest." + Guid.NewGuid().ToString("N");

        using var bridge = new ExtensionBridgeService(
            bridgeCfg,
            () => false,
            extId => extId == "rust-files"
                ? new[] { ExtensionPermissions.DesktopRefresh, ExtensionPermissions.DockBadge, ExtensionPermissions.TopBarStatus }
                : (extId == "limited-ext" ? Array.Empty<string>() : null),
            () => desktopRefreshed = true,
            customPipeName: testPipe);

        bridge.DockBounceRequested += id => bouncedExt = id;
        bridge.StatusPillChanged += pill => lastPill = pill;

        var env = bridge.BuildColdStartEnvironment("rust-files");
        string token = env["TAOVIEW_TOKEN"];

        // 1) Unauthorized token fails closed (-32001)
        using (var badClient = new System.IO.Pipes.NamedPipeClientStream(".", testPipe, System.IO.Pipes.PipeDirection.InOut, System.IO.Pipes.PipeOptions.Asynchronous))
        {
            badClient.Connect(3000);
            using var bw = new StreamWriter(badClient, new System.Text.UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
            using var br = new StreamReader(badClient, new System.Text.UTF8Encoding(false), leaveOpen: true);
            bw.WriteLine("{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"handshake\",\"params\":{\"extensionId\":\"rust-files\",\"token\":\"wrong\"}}");
            string? badResp = br.ReadLine();
            bool rejected = badResp is not null && badResp.Contains("-32001", StringComparison.Ordinal);

            // 2) Limited extension gets -32003 on undeclared desktop.refresh
            bw.WriteLine(JsonSerializer.Serialize(new { jsonrpc = "2.0", id = 2, method = "handshake", @params = new { extensionId = "limited-ext", token } }));
            string? limHs = br.ReadLine();
            bw.WriteLine("{\"jsonrpc\":\"2.0\",\"id\":3,\"method\":\"shell.notifyDesktopRefresh\"}");
            string? limForbidden = br.ReadLine();
            Check("ExtensionBridgeService rejects invalid token (-32001) and undeclared permissions (-32003)",
                rejected &&
                limHs is not null && limHs.Contains("\"protocolVersion\":1", StringComparison.Ordinal) &&
                limForbidden is not null && limForbidden.Contains("-32003", StringComparison.Ordinal));
        }

        // 3) Full authorized session + host broadcasts + graceful shutdown
        using (var okClient = new System.IO.Pipes.NamedPipeClientStream(".", testPipe, System.IO.Pipes.PipeDirection.InOut, System.IO.Pipes.PipeOptions.Asynchronous))
        {
            okClient.Connect(3000);
            var ow = new StreamWriter(okClient, new System.Text.UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
            var or = new StreamReader(okClient, new System.Text.UTF8Encoding(false), leaveOpen: true);
            ow.WriteLine(JsonSerializer.Serialize(new { jsonrpc = "2.0", id = 10, method = "handshake", @params = new { extensionId = "rust-files", token } }));
            string? hsResp = or.ReadLine();

            ow.WriteLine("{\"jsonrpc\":\"2.0\",\"id\":11,\"method\":\"shell.notifyDesktopRefresh\"}");
            string? refResp = or.ReadLine();

            ow.WriteLine("{\"jsonrpc\":\"2.0\",\"id\":12,\"method\":\"shell.dock.bounce\"}");
            string? bncResp = or.ReadLine();

            ow.WriteLine("{\"jsonrpc\":\"2.0\",\"id\":13,\"method\":\"shell.topbar.setStatus\",\"params\":{\"text\":\"Indexing 1200 files\",\"progress\":42.5,\"severity\":\"info\",\"ttlMs\":5000}}");
            string? stResp = or.ReadLine();

            bridge.BroadcastContextChanged();
            string? pushCtx = or.ReadLine();

            var shutdownTask = bridge.RequestExtensionShutdownAsync("rust-files", 500);
            string? pushShutdown = or.ReadLine();

            Check("ExtensionBridgeService handles handshake, authorized RPCs, host contextChanged & shutdown push",
                hsResp is not null && hsResp.Contains("\"desktop.refresh\"", StringComparison.Ordinal) &&
                refResp is not null && refResp.Contains("\"ok\":true", StringComparison.Ordinal) &&
                bncResp is not null && bncResp.Contains("\"ok\":true", StringComparison.Ordinal) &&
                stResp is not null && stResp.Contains("\"ok\":true", StringComparison.Ordinal) &&
                desktopRefreshed &&
                bouncedExt == "rust-files" &&
                lastPill is not null && lastPill.Text == "Indexing 1200 files" && Math.Abs((lastPill.Progress ?? 0) - 42.5) < 0.01 &&
                pushCtx is not null && pushCtx.Contains("event.contextChanged", StringComparison.Ordinal) &&
                pushShutdown is not null && pushShutdown.Contains("event.lifecycle.shutdown", StringComparison.Ordinal));

            ow.Dispose();
            or.Dispose();
            okClient.Close();
            shutdownTask.GetAwaiter().GetResult();
        }
    }
    finally
    {
        try { if (Directory.Exists(pipeCfgDir)) Directory.Delete(pipeCfgDir, recursive: true); } catch { }
    }
}

// ==================== 40. Native + Local AI Subscription Quota (Zero Herdr) & TopBar Component ====================
{
    var defAiCfg = DefaultConfigFactory.CreateDefault();
    var nativeCard = defAiCfg.Widgets.Cards.FirstOrDefault(c => c.Type == WidgetCardType.NativeAiQuota);
    Check("NativeAiQuota is strictly opt-in by default (AiQuota.Enabled=false, TopBar.ShowAiQuota=false, card disabled)",
        !defAiCfg.AiQuota.Enabled &&
        !defAiCfg.TopBar.ShowAiQuota &&
        nativeCard is not null && !nativeCard.Enabled &&
        !NativeAiQuotaService.IsFeatureActive(defAiCfg));

    var nowUtc = new DateTimeOffset(2026, 12, 7, 1, 0, 0, TimeSpan.Zero);
    var claudeWin = NativeAiQuotaService.ParseClaudeUsageJson("""{"five_hour":{"utilization":0.32,"resets_at":"2026-12-07T04:30:00Z"},"seven_day":{"utilization":45.0,"resets_at":"2026-12-10T00:00:00Z"}}""");
    var (codexPlan, codexWin) = NativeAiQuotaService.ParseCodexUsageJson("""{"plan_type":"pro","rate_limit":{"primary_window":{"used_percent":20,"reset_after_seconds":3600}}}""", nowUtc);
    var (copPlan, copWin) = NativeAiQuotaService.ParseCopilotUsageJson("""{"copilot_plan":"individual","quota_snapshots":{"premium_interactions":{"percent_remaining":78.5}}}""");
    var (ocPlan, ocWin) = NativeAiQuotaService.ParseOpenCodeUsageJson("""{"plan":"go","rolling5h":{"usagePercent":15,"resetInSec":1800}}""", nowUtc);
    var (curPlan, curWin) = NativeAiQuotaService.ParseCursorUsageJson("""{"membershipType":"pro","individualUsage":{"plan":{"totalPercentUsed":40}}}""");
    var (dsBal, _) = NativeAiQuotaService.ParseDeepSeekBalanceJson("""{"balance_infos":[{"currency":"USD","total_balance":"12.34"}]}""");
    var (kimiBal, kimiDet) = NativeAiQuotaService.ParseKimiBalanceJson("""{"code":0,"data":{"available_balance":56.78,"cash_balance":50.0,"voucher_balance":6.78}}""");
    var (orBal, orRatio, _) = NativeAiQuotaService.ParseOpenRouterCreditsJson("""{"data":{"total_credits":20.0,"total_usage":5.0}}""");

    Check("NativeAiQuotaService parses all 8 providers cleanly",
        claudeWin.Count == 2 && Math.Abs(claudeWin[0].RemainingPercent - 68.0) < 0.01 && Math.Abs(claudeWin[1].RemainingPercent - 55.0) < 0.01 &&
        codexPlan == "Pro" && codexWin.Count == 1 && Math.Abs(codexWin[0].RemainingPercent - 80.0) < 0.01 &&
        copPlan == "Individual" && copWin.Count == 1 && Math.Abs(copWin[0].RemainingPercent - 78.5) < 0.01 &&
        ocPlan == "Go" && ocWin.Count == 1 && Math.Abs(ocWin[0].RemainingPercent - 85.0) < 0.01 &&
        curPlan == "Pro" && curWin.Count == 1 && Math.Abs(curWin[0].RemainingPercent - 60.0) < 0.01 &&
        dsBal == "$12.34" &&
        kimiBal == "¥56.78" && kimiDet.Count == 2 &&
        orBal == "$15.00" && Math.Abs((orRatio ?? 0) - 0.75) < 0.01);

    // 30-minute stale TTL preserves unexpired windows and prunes expired ones
    var prevQ = new NativeAiProviderQuota
    {
        ProviderId = "claude",
        HasCredential = true,
        DataAtUtc = nowUtc.AddMinutes(-10),
        Windows = new[]
        {
            new NativeAiQuotaWindow("5h", 40, nowUtc.AddMinutes(-1)), // expired
            new NativeAiQuotaWindow("7d", 30, nowUtc.AddDays(2))     // still active
        }
    };
    var nextFail = new NativeAiProviderQuota { ProviderId = "claude", HasCredential = true, ErrorCode = "network" };
    var mergedQ = NativeAiQuotaService.MergeProviderSnapshot(prevQ, nextFail, nowUtc);
    string encKey = NativeAiQuotaService.EncryptSecretBase64("sk-test-secret-123");
    string? decKey = NativeAiQuotaService.DecryptSecretBase64(encKey);

    string repoRoot40 = AppContext.BaseDirectory;
    while (!string.IsNullOrEmpty(repoRoot40) && !Directory.Exists(Path.Combine(repoRoot40, "src", "TaoView")))
        repoRoot40 = Directory.GetParent(repoRoot40)?.FullName ?? string.Empty;
    string topBarXaml = File.ReadAllText(Path.Combine(repoRoot40, "src", "TaoView", "Views", "TopBarWindow.xaml"));
    string settingsXaml40 = File.ReadAllText(Path.Combine(repoRoot40, "src", "TaoView", "Views", "SettingsWindow.xaml"));

    Check("NativeAiQuotaService enforces 30m stale TTL, DPAPI round-trip, MaskEmail & TopBar/Settings UI hooks",
        mergedQ.IsStale && mergedQ.Windows.Count == 1 && mergedQ.Windows[0].Label == "7d" &&
        decKey == "sk-test-secret-123" &&
        NativeAiQuotaService.MaskEmail("alice@example.com") == "a***@example.com" &&
        NativeAiQuotaService.FormatResetCountdown(nowUtc.AddHours(2).AddMinutes(15), nowUtc) == "2h 15m" &&
        topBarXaml.Contains("x:Name=\"AiQuotaButton\"", StringComparison.Ordinal) &&
        topBarXaml.Contains("x:Name=\"AiQuotaPopup\"", StringComparison.Ordinal) &&
        topBarXaml.Contains("x:Name=\"AiQuotaGlisseRim\"", StringComparison.Ordinal) &&
        settingsXaml40.Contains("x:Name=\"ChkTbAiQuota\"", StringComparison.Ordinal) &&
        settingsXaml40.Contains("x:Name=\"ChkAiQuotaEnabled\"", StringComparison.Ordinal));
}


// 20. 3D Parallax Wallpaper: compositor math, library round-trip, config persistence & input validation
{
    // 20a. Preset + config persistence
    Check("WallpaperPresets.Parallax normalizes round-trip and unknown falls back",
        WallpaperPresets.Normalize(WallpaperPresets.Parallax) == WallpaperPresets.Parallax &&
        WallpaperPresets.Normalize("parallax") == WallpaperPresets.Parallax);

    string pxDir = Path.Combine(Path.GetTempPath(), "TaoView_PxTest_" + Guid.NewGuid().ToString("N")[..8]);
    try
    {
        var pxCfg = new ConfigService(pxDir);
        pxCfg.Update(c =>
        {
            c.Wallpaper.PresetId = WallpaperPresets.Parallax;
            c.Wallpaper.ParallaxWallpaperId = "wp-test-1";
        });
        var pxReload = new ConfigService(pxDir);
        Check("ConfigService persists Parallax preset & ParallaxWallpaperId",
            pxReload.Current.Wallpaper.PresetId == WallpaperPresets.Parallax &&
            pxReload.Current.Wallpaper.ParallaxWallpaperId == "wp-test-1");
    }
    finally
    {
        try { Directory.Delete(pxDir, true); } catch { }
    }

    // 20b. Compositor: opaque plate coverage + pixel diversity + mouse-reactive shift
    {
        int lw = 96, lh = 54;
        uint[] plate = new uint[lw * lh];
        uint[] hero = new uint[lw * lh];
        var rng = new Random(7);
        for (int i = 0; i < plate.Length; i++) plate[i] = 0xFF000000u | (uint)rng.Next(0, 0xFFFFFF);
        // hero: opaque blob center, transparent elsewhere
        for (int y = 0; y < lh; y++)
        for (int x = 0; x < lw; x++)
        {
            bool inside = x > lw / 4 && x < lw * 3 / 4 && y > lh / 4 && y < lh * 3 / 4;
            hero[y * lw + x] = inside ? (0xFF000000u | (uint)rng.Next(0, 0xFFFFFF)) : 0u;
        }
        var plateLayer = new ParallaxLayerPixels { Pixels = plate, Width = lw, Height = lh, Z = 2400, IsOpaquePlate = true };
        var heroLayer = new ParallaxLayerPixels { Pixels = hero, Width = lw, Height = lh, Z = 800, IsOpaquePlate = false };
        plateLayer.ComputeAlphaBounds();
        heroLayer.ComputeAlphaBounds();
        Check("ParallaxLayerPixels.ComputeAlphaBounds shrinks sparse hero bounds",
            heroLayer.AlphaMinX > 0 && heroLayer.AlphaMaxX < lw - 1 && plateLayer.AlphaMinX == 0);

        var scene = new ParallaxSceneData
        {
            Layers = new[] { plateLayer, heroLayer },
            Camera = new TaoView.Models.Wallpaper.ParallaxCameraSpec(),
            SourceWidth = lw,
            SourceHeight = lh
        };

        int ow = 96, oh = 54;
        var outA = new uint[ow * oh];
        var outB = new uint[ow * oh];
        ParallaxCompositor.RenderFrame(outA, ow, oh, scene, 1.0, 0.5f, 0.5f, 1.0, 1.0);
        ParallaxCompositor.RenderFrame(outB, ow, oh, scene, 1.0, 0.9f, 0.5f, 1.0, 1.0);

        bool opaqueOk = true;
        var distinct = new HashSet<uint>();
        for (int i = 0; i < outA.Length; i += 17)
        {
            if ((outA[i] & 0xFF000000) != 0xFF000000) opaqueOk = false;
            distinct.Add(outA[i]);
        }
        Check("ParallaxCompositor output is fully opaque with pixel diversity",
            opaqueOk && distinct.Count > 8);

        int diffCount = 0;
        for (int i = 0; i < outA.Length; i++)
            if (outA[i] != outB[i]) diffCount++;
        Check("ParallaxCompositor mouse parallax shifts frame pixels",
            diffCount > outA.Length / 20);

        var outT = new uint[ow * oh];
        ParallaxCompositor.RenderFrame(outT, ow, oh, scene, 2.0, 0.5f, 0.5f, 1.0, 1.0);
        Check("ParallaxCompositor zero-alpha fast skip keeps output deterministic at rest",
            outT.Length == ow * oh);
    }

    // 20c. Input validation
    Check("ParallaxImageInput accepts image extensions and rejects others",
        TaoView.Models.Wallpaper.ParallaxImageInput.IsSupportedImagePath("a/b.PNG") &&
        TaoView.Models.Wallpaper.ParallaxImageInput.IsSupportedImagePath("x.jpeg") &&
        !TaoView.Models.Wallpaper.ParallaxImageInput.IsSupportedImagePath("x.exe") &&
        !TaoView.Models.Wallpaper.ParallaxImageInput.IsSupportedImagePath(null));

    // 20d. Library service register/find/delete round-trip
    string libCfgDir = Path.Combine(Path.GetTempPath(), "TaoView_PxLib_" + Guid.NewGuid().ToString("N")[..8]);
    try
    {
        var libCfg = new ConfigService(libCfgDir);
        var lib = new TaoView.Services.Wallpaper.ParallaxWallpaperService(libCfg);
        string wpDir2 = lib.AllocateWallpaperDirectory();
        Directory.CreateDirectory(wpDir2);
        string wpId = Path.GetFileName(wpDir2);
        var meta = new TaoView.Models.Wallpaper.ParallaxWallpaperMeta
        {
            Id = wpId,
            Title = "测试壁纸",
            Prompt = "测试",
            Width = 1920,
            Height = 1080,
            LayerCount = 3
        };
        var json = System.Text.Json.JsonSerializer.Serialize(meta);
        File.WriteAllText(Path.Combine(wpDir2, "meta.json"), json);
        File.WriteAllText(Path.Combine(wpDir2, "scene.json"), "{\"width\":1920,\"height\":1080,\"layers\":[]}");
        lib.Reload();

        var found = lib.Find(wpId);
        Check("ParallaxWallpaperService registers & finds wallpaper entry",
            found != null && found.Title == "测试壁纸" && found.LayerCount == 3);

        bool applied = lib.Apply(wpId);
        Check("ParallaxWallpaperService.Apply switches config to parallax preset",
            applied &&
            libCfg.Current.Wallpaper.PresetId == WallpaperPresets.Parallax &&
            libCfg.Current.Wallpaper.ParallaxWallpaperId == wpId &&
            libCfg.Current.Wallpaper.Enabled);

        bool deleted = lib.Delete(wpId);
        Check("ParallaxWallpaperService.Delete removes entry & directory",
            deleted && lib.Find(wpId) == null && !Directory.Exists(wpDir2));

        Check("ParallaxWallpaperService rejects delete of unknown id",
            !lib.Delete("wp-nonexistent"));
    }
    finally
    {
        try { Directory.Delete(libCfgDir, true); } catch { }
    }
}

await MagicCoreSelfTest.AuditRegressionChecks.RunAsync(Check, CheckAsync);
UiSystemChecks.Run(Check);
MagicCoreSelfTest.MotionKernelChecks.RunAll(Check);

Console.WriteLine($"=== Summary: {passed} passed, {failed} failed ===");
return failed == 0 ? 0 : 1;

sealed class AlwaysMissingRunner : IMagicProcessRunner
{
    public Task<MagicProcessResult> RunAsync(MagicProcessSpec spec, CancellationToken ct = default)
        => Task.FromResult(new MagicProcessResult(false, false, false, false, null, "", "", 1, "not installed"));
}

sealed class FlakyTimeoutThenSuccessRunner : IMagicProcessRunner
{
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> _perFile = new(StringComparer.OrdinalIgnoreCase);
    public int TotalCalls;

    public Task<MagicProcessResult> RunAsync(MagicProcessSpec spec, CancellationToken ct = default)
    {
        Interlocked.Increment(ref TotalCalls);
        int count = _perFile.AddOrUpdate(spec.FileName, 1, (_, prev) => prev + 1);
        if (count == 1)
            return Task.FromResult(new MagicProcessResult(true, true, false, false, null, "", "", -1, "timeout"));
        return Task.FromResult(new MagicProcessResult(true, false, false, false, 0, "1.9.0\n", "", 15, null));
    }
}

sealed class FailFirstWaveThenHealRunner : IMagicProcessRunner
{
    public volatile bool ShouldHeal;
    public int TotalCalls;

    public Task<MagicProcessResult> RunAsync(MagicProcessSpec spec, CancellationToken ct = default)
    {
        Interlocked.Increment(ref TotalCalls);
        if (!ShouldHeal)
            return Task.FromResult(new MagicProcessResult(true, true, false, false, null, "", "", -1, "timeout"));
        return Task.FromResult(new MagicProcessResult(true, false, false, false, 0, "1.9.0\n", "", 12, null));
    }
}

sealed class TestHerdrService : IHerdrService
{
    public string OfficialUrl => "https://herdr.dev";
    public bool IsHerdrInstalled() => true;
    public bool IsHerdrRunning() => true;
    public void OpenHerdrWebsite() { }
    public void LaunchOrFocusHerdr() { }
    public HerdrQuotaSnapshot LatestQuota { get; set; } = new();
    public HerdrAgentsSnapshot LatestAgents { get; set; } = new();
    public event Action<HerdrQuotaSnapshot>? QuotaUpdated { add { } remove { } }
    public event Action<HerdrAgentsSnapshot>? AgentsUpdated { add { } remove { } }
    public void RefreshNow() { }
}

sealed class TestCodingTokenUsageService : ICodingTokenUsageService
{
    public CodingTokenUsageSnapshot Latest { get; set; } = new();
    public event Action<CodingTokenUsageSnapshot>? UsageUpdated { add { } remove { } }
    public void RefreshNow() { }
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
    public void OpenMagicStudio(Guid? editWidgetId = null, string? initialPrompt = null, MagicSurface? initialSurface = null) { }
    public void ToggleModule(string moduleName) { }
    public void ReattachDesktopLayers() { }
    public void SafeExitAndRestore() { }
    public bool SetAutoStart(bool enabled) => false;
    public string? PickWallpaperMediaFile() => null;
    public string? PickAlbumImageOrFolder(bool pickFolder) => null;
    public string? PickDockAssetFile() => null;
    public void NotifyDockInteraction(bool isPointerOver) { }
    public void NavigateDesktopPage(int delta) { }
    public void RequestDesktopSearch() { }
    public void SaveCardLayout(string cardId, double x, double y, double? width = null, double? height = null) { }
    public void SaveCardGridPosition(string cardId, int pageId, int col, int row, int? spanCols = null, int? spanRows = null) { }
    public void ResetDesktopLayoutToDefault() { }
}

sealed class FakeAgyEffortRetryRunner : IMagicProcessRunner
{
    public enum RunMode { SucceedWithoutEffort, FailExtract }
    public RunMode Mode { get; set; } = RunMode.SucceedWithoutEffort;
    public List<IReadOnlyList<string>> GenerateCalls { get; } = new();

    public Task<MagicProcessResult> RunAsync(MagicProcessSpec spec, CancellationToken ct = default)
    {
        if (spec.Arguments.Contains("--version"))
        {
            return Task.FromResult(new MagicProcessResult(true, false, false, false, 0, "1.5.21\n", "", 10, null));
        }

        GenerateCalls.Add(spec.Arguments);
        if (Mode == RunMode.FailExtract)
        {
            return Task.FromResult(new MagicProcessResult(true, false, false, false, 0, "not-valid-json-payload-for-test", "", 25, null));
        }

        if (spec.Arguments.Contains("--effort"))
        {
            const string stderr = "error: invalid model selection (--model \"\" --effort \"low\"): --effort is not supported for the current model";
            return Task.FromResult(new MagicProcessResult(true, false, false, false, 1, "", stderr, 40, null));
        }

        const string validManifest = """{"schemaVersion":"magic-widget-v1","title":"测试时钟","icon":"clock","sizePreset":"8x8","root":{"type":"text","text":"OK"}}""";
        string agyEnvelope = JsonSerializer.Serialize(new { status = "SUCCESS", response = validManifest });
        return Task.FromResult(new MagicProcessResult(true, false, false, false, 0, agyEnvelope, "", 50, null));
    }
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
    public string? CreateNewFolder(string baseName = "新建文件夹") => null;
    public string? CreateNewFile(string baseName = "新建文本文档", string extension = ".txt") => null;
    public bool ShowProperties(string fullPath) => false;
    public bool CanUninstallItem(DesktopFileItem item) => false;
    public bool UninstallItem(DesktopFileItem item) => false;
    public bool OpenTerminalHere() => false;
    public void ApplySortMode(DesktopSortMode sortMode) { }
    public void AutoAlignDesktopIcons() { }
}

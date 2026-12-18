using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows;
using TaoView.Controls;
using TaoView.Models;
using TaoView.Models.Wallpaper;
using TaoView.Native.Magic;
using TaoView.Services.Magic;

namespace TaoView.Services.Wallpaper;

public enum WallpaperCraftJobStatus { Running, Completed, Failed, Cancelled }

/// <summary>Snapshot of a wallpaper craft job, broadcast to any listener (studio window,
/// tray notifier) so the job lifecycle is fully decoupled from whoever started it.</summary>
public sealed record WallpaperCraftJobState(
    WallpaperCraftJobStatus Status,
    WallpaperCraftStage Stage,
    string Message,
    double Fraction,
    string? WallpaperId,
    bool Applied = false);

public interface IWallpaperCraftService
{
    bool IsCrafting { get; }
    event EventHandler<WallpaperCraftJobState>? JobStateChanged;
    WallpaperCraftJobState? GetActiveJob();
    void CancelActive();
    Task<WallpaperCraftResult> CraftAsync(
        WallpaperCraftRequest request,
        IProgress<WallpaperCraftProgress>? progress = null,
        CancellationToken ct = default);
}

/// <summary>
/// End-to-end 2.5D parallax wallpaper crafting pipeline:
///   1. Prepare workspace &amp; validate input (dropped image or text prompt)
///   2. (Optional) Native text-to-image via the agy Agent CLI (Nano Banana 3, validated by output file)
///   3. (Optional) Real-ESRGAN super-resolution + unsharp sharpening (graceful skip on failure)
///   4. Agentic RGBA layer decomposition adapted from banana3-25d-parallax (pixel-locked, native alpha)
///   5. Scene synthesis (canonical z-depth bands + living micro-motion frequencies)
///   6. Finalize: layer normalization, preview thumbnail, meta registration into the library
/// The agent works directly inside the persistent wallpaper directory so partial artifacts are never
/// copied around; the whole directory is removed on failure/cancellation.
/// </summary>
public sealed class WallpaperCraftService : IWallpaperCraftService
{
    private const int TotalCraftTimeoutMs = 25 * 60 * 1000; // worst path: base gen + upscale + 15min decompose + margin
    private const int BaseImageGenTimeoutMs = 5 * 60 * 1000;
    private const int DecomposeTimeoutMs = 15 * 60 * 1000; // measured: ~135s/layer x up to 5 layers + inpainting overhead
    private const int MinUsefulImageDimension = 900;

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private readonly IConfigService _config;
    private readonly IAgentCliService _agentClis;
    private readonly IParallaxWallpaperService _library;
    private readonly IRealEsrganService _esrgan;
    private readonly IMagicProcessRunner _runner;
    private int _crafting;
    private CancellationTokenSource? _activeCts;
    private WallpaperCraftJobState? _lastState;
    private readonly object _stateLock = new();

    public bool IsCrafting => Volatile.Read(ref _crafting) == 1;

    public event EventHandler<WallpaperCraftJobState>? JobStateChanged;

    public WallpaperCraftJobState? GetActiveJob()
    {
        lock (_stateLock) return IsCrafting ? _lastState : null;
    }

    public void CancelActive()
    {
        try { _activeCts?.Cancel(); } catch { }
    }

    private void RaiseState(WallpaperCraftJobStatus status, WallpaperCraftStage stage, string message, double fraction, string? wallpaperId, bool applied = false)
    {
        var state = new WallpaperCraftJobState(status, stage, message, fraction, wallpaperId, applied);
        lock (_stateLock) _lastState = state;
        try { JobStateChanged?.Invoke(this, state); } catch { }
    }

    public WallpaperCraftService(
        IConfigService config,
        IAgentCliService agentClis,
        IParallaxWallpaperService library,
        IRealEsrganService esrgan)
        : this(config, agentClis, library, esrgan, new MagicJobProcessRunner())
    {
    }

    internal WallpaperCraftService(
        IConfigService config,
        IAgentCliService agentClis,
        IParallaxWallpaperService library,
        IRealEsrganService esrgan,
        IMagicProcessRunner runner)
    {
        _config = config;
        _agentClis = agentClis;
        _library = library;
        _esrgan = esrgan;
        _runner = runner;
    }

    public async Task<WallpaperCraftResult> CraftAsync(
        WallpaperCraftRequest request,
        IProgress<WallpaperCraftProgress>? progress = null,
        CancellationToken ct = default)
    {
        if (Interlocked.Exchange(ref _crafting, 1) == 1)
        {
            RaiseState(WallpaperCraftJobStatus.Failed, WallpaperCraftStage.Cancelled, "已有壁纸生成任务进行中", 0, null);
            return new WallpaperCraftResult(false, null, "已有壁纸生成任务进行中");
        }

        string? workDir = null;
        bool success = false;
        try
        {
            using var ownCts = new CancellationTokenSource();
            _activeCts = ownCts;
            using var totalCts = CancellationTokenSource.CreateLinkedTokenSource(ct, ownCts.Token);
            totalCts.CancelAfter(TotalCraftTimeoutMs);
            var token = totalCts.Token;

            // Fan out progress: caller's IProgress + broadcast event for detached listeners.
            var callerProgress = progress;
            progress = new Progress<WallpaperCraftProgress>(p =>
            {
                RaiseState(WallpaperCraftJobStatus.Running, p.Stage, p.Message, p.Fraction ?? 0.0, null);
                callerProgress?.Report(p);
            });

            bool hasSource = !string.IsNullOrWhiteSpace(request.SourceImagePath) && File.Exists(request.SourceImagePath);
            string promptText = (request.TextPrompt ?? string.Empty).Trim();
            if (!hasSource && string.IsNullOrEmpty(promptText))
            {
                return Fail(workDir, "请拖入一张图片或描述想要的壁纸画面");
            }

            // ---------- Stage 1: Prepare ----------
            progress?.Report(new WallpaperCraftProgress(WallpaperCraftStage.Preparing, "正在准备壁纸工坊…", 0.02));
            workDir = _library.AllocateWallpaperDirectory();
            string layersDir = Path.Combine(workDir, "layers");
            string originalPath = Path.Combine(workDir, "original.png");

            if (hasSource)
            {
                if (!WallpaperImaging.TryTranscodeToPng(request.SourceImagePath!, originalPath))
                {
                    try { File.Copy(request.SourceImagePath!, originalPath, overwrite: true); } catch { }
                }
                if (!File.Exists(originalPath))
                {
                    return Fail(workDir, "无法读取拖入的图片文件");
                }
            }

            // ---------- Stage 2: Native base image generation (text -> image) ----------
            if (!hasSource)
            {
                progress?.Report(new WallpaperCraftProgress(WallpaperCraftStage.GeneratingBaseImage, "正在构思画面…", 0.06));
                var genRes = await GenerateBaseImageAsync(workDir, promptText, progress, token).ConfigureAwait(false);
                if (!genRes.Ok)
                {
                    return Fail(workDir, genRes.Error ?? "原生生图失败");
                }
            }

            if (!File.Exists(originalPath))
            {
                return Fail(workDir, "生图未产出有效图片");
            }

            // ---------- Stage 3: Optional upscale + sharpen ----------
            string decomposeInput = originalPath;
            bool upscaled = false;
            if (request.EnableUpscale)
            {
                progress?.Report(new WallpaperCraftProgress(WallpaperCraftStage.Upscaling, "正在准备超分引擎…", 0.14));
                var ready = await _esrgan.EnsureReadyAsync(new Progress<string>(m =>
                    progress?.Report(new WallpaperCraftProgress(WallpaperCraftStage.Upscaling, m, 0.16))), token).ConfigureAwait(false);
                if (ready.Ok)
                {
                    var (srcW, srcH) = WallpaperImaging.MeasurePng(originalPath);
                    int shortSide = Math.Min(srcW, srcH);
                    if (srcW > 0 && shortSide < MinUsefulImageDimension * 2)
                    {
                        progress?.Report(new WallpaperCraftProgress(WallpaperCraftStage.Upscaling, "正在超分增强画质…", 0.2));
                        string upOut = Path.Combine(workDir, "upscaled.png");
                        var up = await _esrgan.UpscaleAndSharpenAsync(originalPath, upOut, scale: 2, token).ConfigureAwait(false);
                        if (up.Ok && File.Exists(upOut))
                        {
                            decomposeInput = upOut;
                            upscaled = true;
                        }
                        else
                        {
                            TaoLog.Warn("wallpapercraft", $"upscale skipped: {up.Error}");
                        }
                    }
                }
                else
                {
                    TaoLog.Warn("wallpapercraft", $"esrgan unavailable: {ready.Error}");
                }
            }

            // ---------- Stage 4: Agentic RGBA layer decomposition ----------
            var (baseW, baseH) = WallpaperImaging.MeasurePng(decomposeInput);
            if (baseW <= 0 || baseH <= 0)
            {
                return Fail(workDir, "源图片尺寸无效");
            }

            var decRes = await DecomposeLayersAsync(workDir, decomposeInput, baseW, baseH, progress, token).ConfigureAwait(false);
            if (!decRes.Ok)
            {
                return Fail(workDir, decRes.Error ?? "拆层失败");
            }

            // ---------- Stage 5: Scene synthesis ----------
            progress?.Report(new WallpaperCraftProgress(WallpaperCraftStage.SynthesizingScene, "正在编排景深与律动…", 0.86));
            var layerFiles = Directory.EnumerateFiles(layersDir, "L*.png")
                .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (layerFiles.Count < 2)
            {
                return Fail(workDir, "有效拆层不足（至少需要背景层 + 1 个前景层）");
            }

            if (!NormalizeLayerDimensions(layerFiles, baseW, baseH, out int normW, out int normH))
            {
                return Fail(workDir, "拆层尺寸不一致且无法归一化");
            }

            var scene = ParallaxScene.CreateDefault(normW, normH, layerFiles.Count, request.Intensity);
            string sceneJson = JsonSerializer.Serialize(scene, JsonOptions);
            File.WriteAllText(Path.Combine(workDir, "scene.json"), sceneJson);

            // ---------- Stage 6: Finalize ----------
            progress?.Report(new WallpaperCraftProgress(WallpaperCraftStage.Finalizing, "正在合成预览…", 0.92));
            TryRenderPreview(workDir, scene);

            string title = DeriveTitle(promptText, hasSource);
            var meta = new ParallaxWallpaperMeta
            {
                Id = Path.GetFileName(workDir.TrimEnd(Path.DirectorySeparatorChar)),
                Title = title,
                Prompt = promptText,
                SourceKind = hasSource ? "dropped" : "generated",
                GeneratorProvider = decRes.ProviderName,
                CreatedUtc = DateTimeOffset.UtcNow,
                Width = normW,
                Height = normH,
                LayerCount = layerFiles.Count,
                Upscaled = upscaled,
                Intensity = request.Intensity
            };
            var info = _library.Register(workDir, meta);
            if (info == null)
            {
                return Fail(workDir, "注册壁纸入库失败");
            }

            success = true;
            bool applied = false;
            try { applied = _library.Apply(info.Id); } catch { applied = false; }
            string doneMsg = applied ? "视差壁纸已生成并应用" : "视差壁纸已生成并入库（自动应用未成功）";
            progress?.Report(new WallpaperCraftProgress(WallpaperCraftStage.Completed, doneMsg, 1.0));
            RaiseState(WallpaperCraftJobStatus.Completed, WallpaperCraftStage.Completed, doneMsg, 1.0, info.Id, applied);
            return new WallpaperCraftResult(true, info.Id, null, Cancelled: false, Applied: applied);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested || (_activeCts?.IsCancellationRequested ?? false))
        {
            progress?.Report(new WallpaperCraftProgress(WallpaperCraftStage.Cancelled, "已取消生成"));
            RaiseState(WallpaperCraftJobStatus.Cancelled, WallpaperCraftStage.Cancelled, "已取消生成", 0, null);
            return new WallpaperCraftResult(false, null, "已取消", Cancelled: true);
        }
        catch (OperationCanceledException)
        {
            RaiseState(WallpaperCraftJobStatus.Failed, WallpaperCraftStage.Cancelled, "生成超时，请重试", 0, null);
            return new WallpaperCraftResult(false, null, "生成超时，请重试");
        }
        catch (Exception ex)
        {
            TaoLog.Error("wallpapercraft", "craft failed", ex);
            RaiseState(WallpaperCraftJobStatus.Failed, WallpaperCraftStage.Cancelled, "生成过程出现异常", 0, null);
            return new WallpaperCraftResult(false, null, "生成过程出现异常");
        }
        finally
        {
            _activeCts = null;
            if (!success && workDir != null)
            {
                try { if (Directory.Exists(workDir)) Directory.Delete(workDir, recursive: true); } catch { }
            }
            Interlocked.Exchange(ref _crafting, 0);
        }
    }

    private WallpaperCraftResult Fail(string? workDir, string error)
    {
        RaiseState(WallpaperCraftJobStatus.Failed, WallpaperCraftStage.Cancelled, error, 0, null);
        return new WallpaperCraftResult(false, null, error);
    }

    // ==================== Stage 2: Native text-to-image ====================

    private async Task<(bool Ok, string? Error, string ProviderName)> GenerateBaseImageAsync(
        string workDir, string promptText, IProgress<WallpaperCraftProgress>? progress, CancellationToken ct)
    {
        var display = _services_PrimaryAspectHint();
        string theme = string.IsNullOrWhiteSpace(promptText) ? "dreamy atmospheric landscape with deep spatial layering" : promptText;
        string genPrompt = $$"""
            You are a world-class digital matte painter operating inside an automated wallpaper pipeline.

            TASK: Use your built-in image generation capability to create exactly ONE high-quality desktop wallpaper artwork.

            ART DIRECTION:
            - Theme: {{theme}}
            - Aspect ratio: {{display}} (landscape desktop wallpaper)
            - The scene MUST have clear physical depth separation: a distant background plane, a midground plane, a hero subject plane, and ideally near foreground framing elements. This is critical because the image will be decomposed into parallax layers afterwards.
            - Rich atmospheric lighting, crisp details, zero text, zero watermark, zero logo, zero border/frame.

            STRICT OUTPUT CONTRACT:
            1. Save the final image as "original.png" inside the current working directory (nowhere else).
            2. Do not create any other files.
            3. When completely finished, reply with exactly: IMAGE_DONE

            If your image generation capability is unavailable or quota-blocked, reply with exactly: IMAGE_FAILED <reason>
            """;

        var run = await RunImageAgentChainAsync(
            workDir, genPrompt, BaseImageGenTimeoutMs,
            stage: WallpaperCraftStage.GeneratingBaseImage,
            baseFraction: 0.06, spanFraction: 0.08,
            progress, ct,
            successProbe: () => File.Exists(Path.Combine(workDir, "original.png")),
            harvestMode: HarvestMode.Original).ConfigureAwait(false);
        return run;
    }

    private static string _services_PrimaryAspectHint()
    {
        try
        {
            double w = SystemParameters.PrimaryScreenWidth;
            double h = SystemParameters.PrimaryScreenHeight;
            if (w > 0 && h > 0)
            {
                double ratio = w / h;
                if (ratio > 2.0) return "21:9 ultrawide";
                if (ratio > 1.6) return "16:9";
                if (ratio > 1.4) return "16:10";
                if (ratio > 1.2) return "4:3";
            }
        }
        catch { }
        return "16:9";
    }

    // ==================== Stage 4: Agentic decomposition ====================

    private async Task<(bool Ok, string? Error, string ProviderName)> DecomposeLayersAsync(
        string workDir, string inputImage, int baseW, int baseH,
        IProgress<WallpaperCraftProgress>? progress, CancellationToken ct)
    {
        string inputFileName = Path.GetFileName(inputImage);
        string aspect = baseW / (double)baseH >= 1.0 ? $"{baseW}:{baseH} landscape" : $"{baseW}:{baseH}";

        string decomposePrompt = $$"""
            You are an expert VFX decomposition artist inside an automated 2.5D parallax wallpaper pipeline.
            ALL outputs must be written inside the current working directory, nowhere else.

            INPUT: the flat artwork at "{{inputFileName}}" ({{baseW}}x{{baseH}}, aspect {{aspect}}).

            GOAL: decompose it into pixel-locked native RGBA layers for a real-time 2.5D parallax wallpaper.

            STRICT RULES:
            1. First analyze the scene's real physical depth planes and choose the optimal layer count N (3 to 5 layers — NEVER pad the count artificially, NEVER merge elements at very different depths):
               - 3 layers: clean minimal scenes (background + hero subject + subtle foreground frame)
               - 4 layers: classic far horizon + midground + hero subject + near framing prop
               - 5 layers: rich multi-plane scenes with independent floating micro-elements
            2. Layer L1 = opaque background plate: the full scene with ALL foreground/midground subjects, props, watermarks, logos and distracting reflections REMOVED and seamlessly inpainted with continuous plausible texture all the way to every edge.
            3. Layers L2..LN = native RGBA transparent PNGs, one per physical depth plane ordered far -> near. Demand from your image tool a 100% true transparent alpha background (RGBA PNG, no solid color fill, no white background, no black background, no checkerboard pattern).
            4. PIXEL-LOCK INVARIANT: preserve the exact original framing, perspective, lighting, brushwork and exact pixel coordinates — do not crop, zoom, pan, add borders or shift any element. Every layer MUST be exactly {{baseW}}x{{baseH}} pixels.
            5. Use your built-in image generation/editing capability for every layer, sequentially (never parallel).
            6. Save layers as: layers/L1.png, layers/L2.png, ... layers/LN.png (create the layers folder).

            STRICT OUTPUT CONTRACT:
            - Write only the layer PNG files inside "layers/". Do not write any other files.
            - When completely finished, reply with exactly: PARALLAX_DONE N   (N = actual layer count)
            - If image generation/editing is unavailable or quota-blocked at any point, reply with exactly: PARALLAX_FAILED <reason>
            """;

        var run = await RunImageAgentChainAsync(
            workDir, decomposePrompt, DecomposeTimeoutMs,
            stage: WallpaperCraftStage.Decomposing,
            baseFraction: 0.24, spanFraction: 0.6,
            progress, ct,
            successProbe: () => CountLayerFiles(workDir) >= 2,
            layerProgressDir: Path.Combine(workDir, "layers"),
            harvestMode: HarvestMode.Layers,
            expectedDurationMs: 560_000).ConfigureAwait(false);
        return run;
    }

    private static int CountLayerFiles(string workDir)
    {
        try
        {
            string layersDir = Path.Combine(workDir, "layers");
            return Directory.Exists(layersDir) ? Directory.EnumerateFiles(layersDir, "L*.png").Count() : 0;
        }
        catch
        {
            return 0;
        }
    }

    // ==================== agy brain-media harvesting ====================

    /// <summary>
    /// agy's built-in image generator writes into its own brain media store
    /// (~/.gemini/antigravity-cli/brain/&lt;conversation&gt;/.system_generated/logs/media/step_*.png)
    /// rather than the process working directory. Even when the agent is instructed to copy outputs
    /// over, compliance is imperfect — so after each run we harvest media produced during the run
    /// window as a fallback, ordered by write time (matching the sequential generation order).
    /// </summary>
    private static List<string> HarvestAgyMediaSince(DateTimeOffset sinceUtc)
    {
        var results = new List<string>();
        try
        {
            string brain = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                ".gemini", "antigravity-cli", "brain");
            if (!Directory.Exists(brain)) return results;
            var candidates = new List<(string Path, DateTimeOffset Write)>();
            foreach (var convDir in Directory.EnumerateDirectories(brain))
            {
                string mediaDir = Path.Combine(convDir, ".system_generated", "logs", "media");
                if (!Directory.Exists(mediaDir)) continue;
                foreach (var png in Directory.EnumerateFiles(mediaDir, "*.png"))
                {
                    var write = File.GetLastWriteTimeUtc(png);
                    if (write >= sinceUtc.UtcDateTime.AddSeconds(-2))
                    {
                        candidates.Add((png, write));
                    }
                }
            }
            foreach (var c in candidates.OrderBy(c => c.Write))
            {
                results.Add(c.Path);
            }
        }
        catch { }
        return results;
    }

    private static void CopyHarvestedAsOriginal(List<string> harvested, string workDir)
    {
        if (harvested.Count == 0) return;
        string target = Path.Combine(workDir, "original.png");
        if (File.Exists(target)) return;
        try
        {
            File.Copy(harvested[^1], target, overwrite: true);
        }
        catch { }
    }

    private static void CopyHarvestedAsLayers(List<string> harvested, string workDir)
    {
        if (harvested.Count < 2) return;
        string layersDir = Path.Combine(workDir, "layers");
        try
        {
            // Only harvest when the agent failed to write proper layer files itself.
            if (CountLayerFiles(workDir) >= 2) return;
            Directory.CreateDirectory(layersDir);
            // The newest file is typically the final full-composite render; the decomposition
            // sequence writes L1 first. Keep chronological order; cap at 6 layers.
            int n = Math.Min(6, harvested.Count);
            for (int i = 0; i < n; i++)
            {
                File.Copy(harvested[i], Path.Combine(layersDir, $"L{i + 1}.png"), overwrite: true);
            }
        }
        catch { }
    }

    private enum HarvestMode { None, Original, Layers }

    // ==================== CLI chain runner ====================

    /// <summary>
    /// Runs the agy agent CLI in print mode inside <paramref name="workDir"/> — agy-only by design
    /// since Nano Banana 3 image generation is its exclusive built-in capability.
    /// Output validation is strictly file-based via <paramref name="successProbe"/>.
    /// </summary>
    private async Task<(bool Ok, string? Error, string ProviderName)> RunImageAgentChainAsync(
        string workDir,
        string prompt,
        int timeoutMs,
        WallpaperCraftStage stage,
        double baseFraction,
        double spanFraction,
        IProgress<WallpaperCraftProgress>? progress,
        CancellationToken ct,
        Func<bool> successProbe,
        string? layerProgressDir = null,
        HarvestMode harvestMode = HarvestMode.None,
        int expectedDurationMs = 180_000)
    {
        var clis = await _agentClis.DetectAsync(forceRefresh: false, ct).ConfigureAwait(false);
        var chain = new List<AgentCliInfo>();
        if (!clis.IsDefaultOrEmpty)
        {
            // agy-only by design: Nano Banana 3 image generation is an agy-exclusive built-in
            // capability; codex cannot drive the decomposition/matte-painting workflow.
            var agy = clis.FirstOrDefault(c => c.Provider == MagicProvider.Agy && c.Availability == MagicAvailability.Ready);
            if (agy != null) chain.Add(agy);
        }

        if (chain.Count == 0)
        {
            return (false, "未检测到可用的 agy 引擎（视差壁纸依赖 agy 的 Nano Banana 生图能力，请先安装并登录）", string.Empty);
        }

        string? lastError = null;
        foreach (var cli in chain)
        {
            if (ct.IsCancellationRequested) throw new OperationCanceledException(ct);
            string providerName = cli.Provider.ToString().ToLowerInvariant();
            progress?.Report(new WallpaperCraftProgress(stage, stage == WallpaperCraftStage.Decomposing
                ? $"正在拆层 · {providerName}"
                : $"正在生成画面 · {providerName}", baseFraction));

            var spec = BuildImageAgentSpec(cli, prompt, workDir, timeoutMs);
            if (spec == null)
            {
                lastError = $"{providerName} 可执行文件不可用";
                continue;
            }

            var sw = System.Diagnostics.Stopwatch.StartNew();
            var runStartUtc = DateTimeOffset.UtcNow;
            var runTask = _runner.RunAsync(spec, ct);
            // Sample layer directory for granular progress while the agent works, driven by the
            // cancellable PeriodicTimer primitive rather than imperative timing delays.
            using var progressTimer = new PeriodicTimer(TimeSpan.FromMilliseconds(1200));
            while (!runTask.IsCompleted)
            {
                // Blended progress: a continuous time-based estimate (measured ~135s per layer,
                // ~180s for the base plate) keeps the bar moving during the long silent generation
                // window of each layer, while real file-count milestones take over as they land.
                double timeFrac = baseFraction + spanFraction * Math.Min(0.92, sw.ElapsedMilliseconds / (double)expectedDurationMs);
                if (layerProgressDir != null)
                {
                    int produced = CountLayerFiles(workDir);
                    double fileFrac = produced > 0
                        ? baseFraction + spanFraction * Math.Min(0.9, produced / 4.0)
                        : 0.0;
                    double frac = Math.Max(timeFrac, fileFrac);
                    string msg = produced > 0
                        ? $"正在拆层 · 已产出 {produced} 层"
                        : $"正在拆层 · {providerName}";
                    progress?.Report(new WallpaperCraftProgress(stage, msg, frac));
                }
                else if (sw.ElapsedMilliseconds > 1500)
                {
                    progress?.Report(new WallpaperCraftProgress(stage, stage == WallpaperCraftStage.Decomposing
                        ? $"正在拆层 · {providerName}"
                        : $"正在生成画面 · {providerName}", timeFrac));
                }
                try
                {
                    if (!await progressTimer.WaitForNextTickAsync(ct).ConfigureAwait(false)) break;
                }
                catch (OperationCanceledException) { break; }
            }

            MagicProcessResult res;
            try
            {
                res = await runTask.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                lastError = $"{providerName} 运行异常";
                TaoLog.Warn("wallpapercraft", $"{providerName} run exception: {ex.Message}");
                continue;
            }

            if (!successProbe() && harvestMode != HarvestMode.None)
            {
                var harvested = HarvestAgyMediaSince(runStartUtc);
                if (harvestMode == HarvestMode.Original) CopyHarvestedAsOriginal(harvested, workDir);
                else if (harvestMode == HarvestMode.Layers) CopyHarvestedAsLayers(harvested, workDir);
                if (harvested.Count > 0)
                {
                    TaoLog.Info("wallpapercraft", $"harvested {harvested.Count} media file(s) from agy brain store");
                }
            }

            if (successProbe())
            {
                return (true, null, providerName);
            }

            if (res.TimedOut)
            {
                lastError = $"{providerName} 生成超时";
            }
            else if (!res.Started)
            {
                lastError = $"{providerName} 未能启动";
            }
            else
            {
                string tail = (res.Stdout ?? string.Empty) + "\n" + (res.Stderr ?? string.Empty);
                if (tail.Contains("PARALLAX_FAILED", StringComparison.OrdinalIgnoreCase) ||
                    tail.Contains("IMAGE_FAILED", StringComparison.OrdinalIgnoreCase))
                {
                    lastError = $"{providerName} 生图能力不可用或配额受限";
                }
                else if (tail.Contains("RESOURCE_EXHAUSTED", StringComparison.OrdinalIgnoreCase) ||
                         tail.Contains("429", StringComparison.Ordinal))
                {
                    lastError = $"{providerName} 配额受限，请稍后重试";
                }
                else
                {
                    lastError = $"{providerName} 未产出有效结果";
                }
            }
            TaoLog.Warn("wallpapercraft", $"image agent chain step failed: {lastError}");
        }

        return (false, lastError ?? "生图引擎不可用", string.Empty);
    }

    private MagicProcessSpec? BuildImageAgentSpec(AgentCliInfo cli, string prompt, string workDir, int timeoutMs)
    {
        var exec = ((AgentCliService)_agentClis).GetExecutable(cli.Provider);
        string? exePath = exec?.ExecutablePath;
        if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath))
        {
            return null;
        }

        string fileName = exePath;
        var args = new List<string>();
        if (exec != null && !string.IsNullOrEmpty(exec.UnwrappedNodeExe) && !string.IsNullOrEmpty(exec.UnwrappedNodeEntryScript))
        {
            fileName = exec.UnwrappedNodeExe;
            args.Add(exec.UnwrappedNodeEntryScript);
        }

        switch (cli.Provider)
        {
            case MagicProvider.Agy:
                // Print-mode agentic session with tools enabled; auto-approve confined to this pipeline's
                // throwaway working directory. Writes are contract-scoped to the wallpaper workspace.
                args.Add("--print-timeout");
                args.Add($"{Math.Max(60, timeoutMs / 1000)}s");
                args.Add("--dangerously-skip-permissions");
                args.Add("--disable-slash-commands");
                args.Add("--print=" + prompt);
                break;
            case MagicProvider.Codex:
                args.Add("exec");
                args.Add("--skip-git-repo-check");
                args.Add("--full-auto");
                args.Add("-C");
                args.Add(workDir);
                args.Add("--color");
                args.Add("never");
                args.Add(prompt);
                break;
            default:
                return null;
        }

        string tempRoot = Path.Combine(MagicJobProcessRunner.GetTempBaseRoot(), "wp-" + Guid.NewGuid().ToString("N")[..10]);
        return new MagicProcessSpec(
            FileName: fileName,
            Arguments: args,
            WorkingDirectory: workDir,
            TempRootDirectory: tempRoot,
            StdinUtf8: null,
            TimeoutMs: timeoutMs,
            MaxStdoutBytes: 65_536,
            MaxStderrBytes: 16_384);
    }

    // ==================== Layer normalization & preview ====================

    /// <summary>
    /// Ensures every layer PNG shares identical dimensions (required for pixel-locked compositing).
    /// Small mismatches are rescaled to the dominant size; wildly broken layers are dropped.
    /// Returns false when fewer than 2 coherent layers survive.
    /// </summary>
    private static bool NormalizeLayerDimensions(List<string> layerFiles, int baseW, int baseH, out int normW, out int normH)
    {
        normW = baseW;
        normH = baseH;
        var dims = layerFiles.Select(f => (File: f, Dim: WallpaperImaging.MeasurePng(f))).ToList();
        // L1 defines the canonical frame; fall back to source dims when unreadable.
        var l1 = dims.FirstOrDefault();
        if (l1.Dim.W > 0 && l1.Dim.H > 0)
        {
            normW = l1.Dim.W;
            normH = l1.Dim.H;
        }
        if (normW <= 0 || normH <= 0) return false;

        int survived = 0;
        foreach (var (file, dim) in dims)
        {
            if (dim.W == normW && dim.H == normH)
            {
                survived++;
                continue;
            }
            double scaleDelta = Math.Abs(dim.W / (double)Math.Max(1, normW) - 1.0);
            bool readable = dim.W > 0 && dim.H > 0;
            if (!readable || scaleDelta > 0.5)
            {
                // Broken or severely off-scale layer: remove rather than corrupt alignment.
                try { File.Delete(file); } catch { }
                continue;
            }
            if (!WallpaperImaging.TryResizePng(file, normW, normH))
            {
                try { File.Delete(file); } catch { }
                continue;
            }
            survived++;
        }
        return survived >= 2;
    }

    private void TryRenderPreview(string workDir, ParallaxScene scene)
    {
        try
        {
            var data = ParallaxSceneData.Load(workDir, scene, downscaleToWidth: 480);
            if (data == null) return;
            int w = 480;
            int h = Math.Max(2, (int)Math.Round(w * data.SourceHeight / (double)Math.Max(1, data.SourceWidth)));
            var buf = new uint[w * h];
            ParallaxCompositor.RenderFrame(buf, w, h, data, timeSec: 0.0, pointerX: 0.5f, pointerY: 0.5f, brightness: 1.0, visibility: 1.0);
            WallpaperImaging.SavePbgra32AsPng(buf, w, h, Path.Combine(workDir, "preview.png"));
        }
        catch (Exception ex)
        {
            TaoLog.Warn("wallpapercraft", $"preview render failed: {ex.Message}");
        }
    }

    private static string DeriveTitle(string promptText, bool hasSource)
    {
        string p = promptText.Trim();
        const string auto = "生成3D视差壁纸";
        if (p.StartsWith(auto, StringComparison.Ordinal))
        {
            p = p[auto.Length..].TrimStart('：', ':', '，', ',', ' ');
        }
        if (string.IsNullOrWhiteSpace(p))
        {
            return hasSource ? "自定义视差壁纸" : "AI 视差壁纸";
        }
        return p.Length <= 24 ? p : p[..24] + "…";
    }
}

/// <summary>
/// PNG measurement / transcode / resize / raw-buffer encode helpers shared by the wallpaper pipeline.
/// WPF WIC decode is safe on threadpool threads when bitmaps are frozen before crossing threads.
/// </summary>
public static class WallpaperImaging
{
    public static (int W, int H) MeasurePng(string path)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            var decoder = System.Windows.Media.Imaging.BitmapDecoder.Create(fs, System.Windows.Media.Imaging.BitmapCreateOptions.None, System.Windows.Media.Imaging.BitmapCacheOption.None);
            var frame = decoder.Frames.FirstOrDefault();
            if (frame == null) return (0, 0);
            return (frame.PixelWidth, frame.PixelHeight);
        }
        catch
        {
            return (0, 0);
        }
    }

    public static bool TryTranscodeToPng(string inputPath, string outputPng)
    {
        try
        {
            var bmp = LoadFrozenBitmap(inputPath, decodeWidth: 0);
            if (bmp == null) return false;
            SaveBitmapAsPng(bmp, outputPng);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static bool TryResizePng(string pngPath, int targetW, int targetH)
    {
        try
        {
            var bmp = LoadFrozenBitmap(pngPath, decodeWidth: 0);
            if (bmp == null) return false;
            var scaled = new System.Windows.Media.Imaging.TransformedBitmap(bmp, new System.Windows.Media.ScaleTransform(
                targetW / (double)bmp.PixelWidth, targetH / (double)bmp.PixelHeight));
            scaled.Freeze();
            SaveBitmapAsPng(scaled, pngPath);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static void SavePbgra32AsPng(uint[] pixels, int w, int h, string outputPath)
    {
        // Convert premultiplied uint (blue low byte) buffer into a byte[] PBGRA32 scanout.
        var bytes = new byte[w * h * 4];
        for (int i = 0; i < pixels.Length; i++)
        {
            uint p = pixels[i];
            bytes[i * 4 + 0] = (byte)(p & 0xFF);
            bytes[i * 4 + 1] = (byte)((p >> 8) & 0xFF);
            bytes[i * 4 + 2] = (byte)((p >> 16) & 0xFF);
            bytes[i * 4 + 3] = (byte)((p >> 24) & 0xFF);
        }
        var bmp = System.Windows.Media.Imaging.BitmapSource.Create(w, h, 96, 96, System.Windows.Media.PixelFormats.Pbgra32, null, bytes, w * 4);
        bmp.Freeze();
        SaveBitmapAsPng(bmp, outputPath);
    }

    private static System.Windows.Media.Imaging.BitmapSource? LoadFrozenBitmap(string path, int decodeWidth)
    {
        try
        {
            var bmp = new System.Windows.Media.Imaging.BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad;
            bmp.UriSource = new Uri(path, UriKind.Absolute);
            if (decodeWidth > 0) bmp.DecodePixelWidth = decodeWidth;
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch
        {
            return null;
        }
    }

    private static void SaveBitmapAsPng(System.Windows.Media.Imaging.BitmapSource bmp, string outputPath)
    {
        var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
        encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bmp));
        string tmp = outputPath + ".tmp";
        using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write))
        {
            encoder.Save(fs);
        }
        if (File.Exists(outputPath)) File.Delete(outputPath);
        File.Move(tmp, outputPath);
    }
}

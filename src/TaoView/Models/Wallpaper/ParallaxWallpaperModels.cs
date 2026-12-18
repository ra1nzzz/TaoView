using System.Text.Json.Serialization;

namespace TaoView.Models.Wallpaper;

/// <summary>
/// Persistent 2.5D parallax scene description (scene.json) adapted from the banana3-25d-parallax
/// depth model: layers ordered far -> near, larger Z = farther away = weaker parallax drift.
/// Micro-motion frequencies are in Hz (cycles per second), amplitudes in normalized scene units
/// (fraction of layer width/height at z=0 reference plane).
/// </summary>
public sealed class ParallaxScene
{
    public int Version { get; set; } = 1;
    public int Width { get; set; }
    public int Height { get; set; }
    /// <summary>low | medium | high — stereoscopic intensity preset.</summary>
    public string Intensity { get; set; } = "medium";
    public List<ParallaxSceneLayer> Layers { get; set; } = new();
    public ParallaxCameraSpec Camera { get; set; } = new();

    public static ParallaxScene CreateDefault(int width, int height, int layerCount, string intensity = "medium")
    {
        // Canonical depth bands adapted from banana3-25d-parallax prompting-and-depth-guide:
        // far horizon 2200-2600 / midground 1200-1600 / hero 800-1000 / extreme foreground 540-680.
        double[] zBands = layerCount switch
        {
            <= 2 => new[] { 2400.0, 900.0 },
            3 => new[] { 2400.0, 1500.0, 800.0 },
            4 => new[] { 2400.0, 1600.0, 960.0, 620.0 },
            5 => new[] { 2500.0, 1700.0, 1200.0, 900.0, 600.0 },
            _ => new[] { 2600.0, 1800.0, 1300.0, 1000.0, 780.0, 580.0 }
        };

        var layers = new List<ParallaxSceneLayer>();
        for (int i = 0; i < layerCount; i++)
        {
            double z = zBands[Math.Min(i, zBands.Length - 1)];
            var layer = new ParallaxSceneLayer
            {
                File = $"layers/L{i + 1}.png",
                Z = z,
                BlurSigma = i == 0 ? 1.0 : 0.0
            };

            // Living micro-motion on mid/hero layers (never on the opaque background plate):
            // independent slow frequencies per axis so motion never visibly repeats in sync.
            if (i == 1 && layerCount >= 3)
            {
                layer.Motion = new ParallaxLayerMotion
                {
                    BobX = 4.0, BobXFreq = 0.050,
                    BobY = 6.0, BobYFreq = 0.073
                };
            }
            else if (i == 2 && layerCount >= 3)
            {
                layer.Motion = new ParallaxLayerMotion
                {
                    BobY = 5.0, BobYFreq = 0.091,
                    RotDeg = 0.6, RotFreq = 0.043
                };
            }
            else if (i >= 3)
            {
                layer.Motion = new ParallaxLayerMotion
                {
                    BobX = 5.0, BobXFreq = 0.037 + i * 0.011,
                    BobY = 7.0, BobYFreq = 0.061 + i * 0.013
                };
            }
            layers.Add(layer);
        }

        var scene = new ParallaxScene
        {
            Width = width,
            Height = height,
            Intensity = intensity,
            Layers = layers,
            Camera = ParallaxCameraSpec.ForIntensity(intensity)
        };
        return scene;
    }
}

public sealed class ParallaxSceneLayer
{
    /// <summary>Layer image path relative to the wallpaper root directory.</summary>
    public string File { get; set; } = string.Empty;
    /// <summary>Depth plane distance; larger = farther = weaker parallax.</summary>
    public double Z { get; set; } = 1000.0;
    /// <summary>Optical depth-of-field blur hint (applied at load time, background plate only).</summary>
    public double BlurSigma { get; set; }
    public ParallaxLayerMotion? Motion { get; set; }
    /// <summary>User tuning: extra zoom multiplier for this layer (1 = as-generated).</summary>
    public double UserScale { get; set; } = 1.0;
    /// <summary>User tuning: horizontal shift as a fraction of frame width (+ = right).</summary>
    public double UserOffsetX { get; set; }
    /// <summary>User tuning: vertical shift as a fraction of frame height (+ = down).</summary>
    public double UserOffsetY { get; set; }
}

public sealed class ParallaxLayerMotion
{
    /// <summary>Horizontal bob amplitude in device-independent pixels at reference scale.</summary>
    public double BobX { get; set; }
    /// <summary>Horizontal bob frequency in Hz.</summary>
    public double BobXFreq { get; set; }
    public double BobY { get; set; }
    public double BobYFreq { get; set; }
    /// <summary>Rotation sway amplitude in degrees.</summary>
    public double RotDeg { get; set; }
    public double RotFreq { get; set; }
}

public sealed class ParallaxCameraSpec
{
    /// <summary>Mouse-driven horizontal parallax travel at the nearest plane (DIP at reference scale).</summary>
    public double AmpX { get; set; } = 44.0;
    public double AmpY { get; set; } = 14.0;
    /// <summary>Base overscan zoom so layer edges never pull into frame at max drift.</summary>
    public double BaseZoom { get; set; } = 1.14;

    public static ParallaxCameraSpec ForIntensity(string? intensity) => intensity?.Trim().ToLowerInvariant() switch
    {
        "low" => new ParallaxCameraSpec { AmpX = 24.0, AmpY = 8.0, BaseZoom = 1.10 },
        "high" => new ParallaxCameraSpec { AmpX = 68.0, AmpY = 22.0, BaseZoom = 1.22 },
        _ => new ParallaxCameraSpec { AmpX = 44.0, AmpY = 14.0, BaseZoom = 1.14 }
    };
}

/// <summary>
/// Library metadata for one crafted parallax wallpaper (meta.json inside each wallpaper directory).
/// </summary>
public sealed class ParallaxWallpaperMeta
{
    public string Id { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string Prompt { get; set; } = string.Empty;
    /// <summary>dropped | generated — whether the base image came from a user file or native AI generation.</summary>
    public string SourceKind { get; set; } = "dropped";
    public string GeneratorProvider { get; set; } = string.Empty;
    public DateTimeOffset CreatedUtc { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
    public int LayerCount { get; set; }
    public bool Upscaled { get; set; }
    public string Intensity { get; set; } = "medium";
}

/// <summary>Runtime snapshot of one library entry handed to UI layers.</summary>
public sealed record ParallaxWallpaperInfo(
    string Id,
    string Title,
    string Prompt,
    string SourceKind,
    DateTimeOffset CreatedUtc,
    int Width,
    int Height,
    int LayerCount,
    string DirectoryPath,
    string? PreviewImagePath);

public enum WallpaperCraftStage
{
    Preparing,
    GeneratingBaseImage,
    Upscaling,
    Decomposing,
    SynthesizingScene,
    Finalizing,
    Completed,
    Failed,
    Cancelled
}

public sealed record WallpaperCraftProgress(
    WallpaperCraftStage Stage,
    string Message,
    double? Fraction = null);

public sealed record WallpaperCraftRequest(
    string? SourceImagePath,
    string? TextPrompt,
    string Intensity,
    bool EnableUpscale,
    string RequestedBy);

public sealed record WallpaperCraftResult(
    bool Ok,
    string? WallpaperId,
    string? ErrorMessage,
    bool Cancelled = false,
    bool Applied = false);

/// <summary>Image file extensions accepted for drag-in / picker wallpaper crafting.</summary>
public static class ParallaxImageInput
{
    public static readonly HashSet<string> Extensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".webp", ".bmp", ".gif", ".tif", ".tiff"
    };

    public static bool IsSupportedImagePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        return Extensions.Contains(System.IO.Path.GetExtension(path));
    }
}

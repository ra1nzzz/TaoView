using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using TaoView.Models.Wallpaper;
using TaoView.Native;

namespace TaoView.Controls;

/// <summary>
/// Decoded pixel data for one parallax layer (premultiplied BGRA32, blue in low byte).
/// </summary>
public sealed class ParallaxLayerPixels
{
    public required uint[] Pixels { get; init; }
    public required int Width { get; init; }
    public required int Height { get; init; }
    public required double Z { get; init; }
    public ParallaxLayerMotion? Motion { get; init; }
    public double UserScale { get; set; } = 1.0;
    public double UserOffsetX { get; set; }
    public double UserOffsetY { get; set; }
    public bool IsOpaquePlate { get; init; }

    // Source-space alpha bounding box (inclusive min / exclusive max); computed at load.
    // Sparse foreground layers often cover a fraction of the frame — clipping the scan region
    // to this box (forward-transformed) is the single largest compositor saving.
    public int AlphaMinX { get; set; }
    public int AlphaMinY { get; set; }
    public int AlphaMaxX { get; set; }
    public int AlphaMaxY { get; set; }

    public void ComputeAlphaBounds()
    {
        if (Pixels is null || Width <= 0 || Height <= 0 || Width > Pixels.Length / Height)
        {
            throw new ArgumentException($"Layer pixel buffer length {Pixels?.Length ?? 0} is invalid for {Width}x{Height}.");
        }
        int minX = Width, minY = Height, maxX = -1, maxY = -1;
        for (int y = 0; y < Height; y++)
        {
            int row = y * Width;
            for (int x = 0; x < Width; x++)
            {
                if ((Pixels[row + x] & 0xFF000000) != 0)
                {
                    if (x < minX) minX = x;
                    if (x > maxX) maxX = x;
                    if (y < minY) minY = y;
                    if (y > maxY) maxY = y;
                }
            }
        }
        if (maxX < 0)
        {
            AlphaMinX = AlphaMinY = 0;
            AlphaMaxX = AlphaMaxY = 0;
        }
        else
        {
            AlphaMinX = minX;
            AlphaMinY = minY;
            AlphaMaxX = maxX + 1;
            AlphaMaxY = maxY + 1;
        }
    }
}

/// <summary>
/// Fully decoded parallax scene ready for real-time compositing.
/// Layers are ordered far -> near (painter's order: index 0 drawn first).
/// </summary>
public sealed class ParallaxSceneData
{
    public required ParallaxLayerPixels[] Layers { get; init; }
    public required ParallaxCameraSpec Camera { get; init; }
    public int SourceWidth { get; init; }
    public int SourceHeight { get; init; }

    /// <summary>
    /// Loads a scene from disk: resolves layer image paths relative to <paramref name="wallpaperDir"/>,
    /// decodes to premultiplied BGRA32 and applies optional depth-of-field blur on the background plate.
    /// Returns null when any required layer is missing or undecodable.
    /// </summary>
    public static ParallaxSceneData? Load(string wallpaperDir, ParallaxScene scene, int downscaleToWidth = 0)
    {
        if (scene.Layers.Count == 0) return null;
        var layers = new List<ParallaxLayerPixels>();
        int srcW = 0, srcH = 0;
        for (int i = 0; i < scene.Layers.Count; i++)
        {
            var spec = scene.Layers[i];
            string path = Path.IsPathRooted(spec.File) ? spec.File : Path.Combine(wallpaperDir, spec.File.Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(path)) return null;

            var decoded = DecodeToPbgra32(path, downscaleToWidth);
            if (decoded is null) return null;
            var (pixels, w, h) = decoded.Value;
            if (i == 0)
            {
                srcW = w;
                srcH = h;
            }
            else if (w != srcW || h != srcH)
            {
                // All layers must share identical dimensions so zero-offset alignment stays pixel-locked.
                return null;
            }

            if (i == 0 && spec.BlurSigma > 0.01)
            {
                ApplyGaussianBlurInPlace(pixels, w, h, spec.BlurSigma);
            }

            var layerPx = new ParallaxLayerPixels
            {
                Pixels = pixels,
                Width = w,
                Height = h,
                Z = spec.Z,
                Motion = spec.Motion,
                UserScale = spec.UserScale,
                UserOffsetX = spec.UserOffsetX,
                UserOffsetY = spec.UserOffsetY,
                IsOpaquePlate = i == 0
            };
            layerPx.ComputeAlphaBounds();
            layers.Add(layerPx);
        }

        return new ParallaxSceneData
        {
            Layers = layers.ToArray(),
            Camera = scene.Camera,
            SourceWidth = srcW,
            SourceHeight = srcH
        };
    }

    private static (uint[] Pixels, int W, int H)? DecodeToPbgra32(string path, int downscaleToWidth)
    {
        try
        {
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.UriSource = new Uri(path, UriKind.Absolute);
            if (downscaleToWidth > 0) bmp.DecodePixelWidth = downscaleToWidth;
            bmp.EndInit();
            bmp.Freeze();

            BitmapSource pbgra = bmp.Format == PixelFormats.Pbgra32
                ? bmp
                : new FormatConvertedBitmap(bmp, PixelFormats.Pbgra32, null, 0.0);
            int w = pbgra.PixelWidth;
            int h = pbgra.PixelHeight;
            if (w <= 0 || h <= 0) return null;
            var buf = new uint[w * h];
            pbgra.CopyPixels(buf, w * 4, 0);
            return (buf, w, h);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Separable Gaussian approximation (3 box passes) applied in place; alpha-aware premultiplied blur.
    /// Delegates to sliding-window O(1)-per-pixel pooled box blur kernel.
    /// </summary>
    private static void ApplyGaussianBlurInPlace(uint[] pixels, int w, int h, double sigma) =>
        ParallaxBoxBlur.ApplyGaussianBlurInPlace(pixels, w, h, sigma);
}

/// <summary>
/// Real-time 2.5D parallax CPU compositor presenting into the same BGRA32 buffers as Orbit Wave.
/// Per frame each layer gets an affine inverse-mapped bilinear sample (scale + rotation sway + translation)
/// composited back-to-front with premultiplied source-over blending.
/// Depth model adapted from banana3-25d-parallax: depthFactor = zRef/z so nearer planes drift further.
/// Zero per-frame allocations; rows parallelized across cores.
/// </summary>
public static class ParallaxCompositor
{
    private const double ZReference = 900.0;
    private const double AmpReferenceWidth = 1920.0;

    /// <summary>
    /// Renders one frame. pointerX/pointerY are smoothed normalized cursor positions in [0,1].
    /// </summary>
    public static void RenderFrame(
        uint[] output, int outW, int outH,
        ParallaxSceneData scene,
        double timeSec,
        float pointerX, float pointerY,
        double brightness, double visibility)
    {
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(scene);
        if (outW <= 0 || outH <= 0) return;
        if (outW > output.Length / outH)
            throw new ArgumentException($"Output buffer length {output.Length} is smaller than {outW}x{outH}.", nameof(output));

        int pixelCount = outW * outH;
        var layers = scene.Layers;
        if (layers is null || layers.Length == 0)
        {
            Array.Clear(output, 0, pixelCount);
            return;
        }

        for (int i = 0; i < layers.Length; i++)
        {
            var l = layers[i] ?? throw new ArgumentException($"Parallax layer {i} is null.", nameof(scene));
            if (l.Pixels is null || l.Width <= 0 || l.Height <= 0 || l.Width > l.Pixels.Length / l.Height)
            {
                throw new ArgumentException(
                    $"Parallax layer {i} pixel buffer length {l.Pixels?.Length ?? 0} is invalid for {l.Width}x{l.Height}.",
                    nameof(scene));
            }
        }

        double brightnessFactor = brightness * visibility;
        if (brightnessFactor <= 0.004)
        {
            Array.Clear(output, 0, pixelCount);
            return;
        }

        bool needBrightness = brightness < 0.999 || visibility < 0.999;
        bool firstOverwritesFullFrame = layers[0].IsOpaquePlate;
        if (!firstOverwritesFullFrame)
        {
            ParallaxPixelKernels.ClearBuffer(output, outW, outH);
        }

        double ampScale = outW / AmpReferenceWidth;
        double mouseX = (pointerX - 0.5f) * 2.0;
        double mouseY = (pointerY - 0.5f) * 2.0;
        double cam = scene.Camera.BaseZoom;

        double outCx = outW * 0.5;
        double outCy = outH * 0.5;
        bool brightnessApplied = false;

        for (int li = 0; li < layers.Length; li++)
        {
            var layer = layers[li];
            double depthFactor = ZReference / Math.Max(220.0, layer.Z);

            // Cover-fit scale so the layer always spans the full frame, times overscan zoom.
            double coverScale = Math.Max((double)outW / layer.Width, (double)outH / layer.Height);
            double s = coverScale * cam * (layer.UserScale <= 0.05 ? 1.0 : layer.UserScale);

            // Mouse parallax: foreground planes counter-shift hardest (camera-look feel).
            double tx = -mouseX * scene.Camera.AmpX * ampScale * depthFactor;
            double ty = -mouseY * scene.Camera.AmpY * ampScale * depthFactor;
            double rotDeg = 0.0;

            var motion = layer.Motion;
            if (motion != null)
            {
                double t = timeSec;
                if (motion.BobX != 0.0 && motion.BobXFreq > 0.0)
                    tx += motion.BobX * ampScale * Math.Sin(2.0 * Math.PI * motion.BobXFreq * t + li * 1.7);
                if (motion.BobY != 0.0 && motion.BobYFreq > 0.0)
                    ty += motion.BobY * ampScale * Math.Sin(2.0 * Math.PI * motion.BobYFreq * t + li * 2.3);
                if (motion.RotDeg != 0.0 && motion.RotFreq > 0.0)
                    rotDeg = motion.RotDeg * Math.Sin(2.0 * Math.PI * motion.RotFreq * t + li * 0.9);
            }

            // User tuning offsets are frame-relative and applied after all procedural motion.
            tx += layer.UserOffsetX * outW;
            ty += layer.UserOffsetY * outH;

            bool overwriteDst = li == 0 && firstOverwritesFullFrame;
            bool fuseBrightness = overwriteDst && layers.Length == 1 && needBrightness;
            CompositeLayer(
                output, outW, outH, layer, s, rotDeg, tx, ty, outCx, outCy,
                overwriteDst, brightnessFactor, fuseBrightness, out bool fusedDone);
            if (fusedDone) brightnessApplied = true;
        }

        if (needBrightness && !brightnessApplied)
        {
            ParallaxPixelKernels.ApplyBrightnessInPlace(output, outW, outH, brightnessFactor);
        }
    }

    /// <summary>
    /// Inverse-mapped bilinear compositing of one premultiplied layer over the output buffer.
    /// Dispatches to specialized identity, integer-shift, no-rotation, or general affine kernels.
    /// </summary>
    private static void CompositeLayer(
        uint[] output, int outW, int outH,
        ParallaxLayerPixels layer,
        double s, double rotDeg, double tx, double ty,
        double outCx, double outCy,
        bool overwriteDst,
        double brightnessFactor,
        bool fuseBrightness,
        out bool brightnessApplied)
    {
        brightnessApplied = false;
        int srcW = layer.Width;
        int srcH = layer.Height;
        uint[] src = layer.Pixels;
        double srcCx = srcW * 0.5;
        double srcCy = srcH * 0.5;

        bool noRotation = Math.Abs(rotDeg) < 1e-6;
        bool unitScale = noRotation && Math.Abs(s - 1.0) < 1e-6;

        // Output-space scan clip for non-opaque layers
        int clipMinX = 0, clipMinY = 0, clipMaxX = outW, clipMaxY = outH;
        if (!layer.IsOpaquePlate)
        {
            if (layer.AlphaMaxX <= layer.AlphaMinX || layer.AlphaMaxY <= layer.AlphaMinY) return;

            double radClip = rotDeg * Math.PI / 180.0;
            double fwdCos = Math.Cos(radClip) * s;
            double fwdSin = Math.Sin(radClip) * s;
            double minOx = double.MaxValue, minOy = double.MaxValue, maxOx = double.MinValue, maxOy = double.MinValue;
            for (int ci = 0; ci < 4; ci++)
            {
                double cx = (ci & 1) == 0 ? layer.AlphaMinX - srcCx : layer.AlphaMaxX - srcCx;
                double cy = (ci & 2) == 0 ? layer.AlphaMinY - srcCy : layer.AlphaMaxY - srcCy;
                double ox = fwdCos * cx - fwdSin * cy + outCx + tx;
                double oy = fwdSin * cx + fwdCos * cy + outCy + ty;
                if (ox < minOx) minOx = ox;
                if (ox > maxOx) maxOx = ox;
                if (oy < minOy) minOy = oy;
                if (oy > maxOy) maxOy = oy;
            }
            clipMinX = Math.Max(0, (int)Math.Floor(minOx) - 1);
            clipMinY = Math.Max(0, (int)Math.Floor(minOy) - 1);
            clipMaxX = Math.Min(outW, (int)Math.Ceiling(maxOx) + 1);
            clipMaxY = Math.Min(outH, (int)Math.Ceiling(maxOy) + 1);
            if (clipMaxX <= clipMinX || clipMaxY <= clipMinY) return;
        }

        if (unitScale)
        {
            double shiftX = outCx + tx - srcCx;
            double shiftY = outCy + ty - srcCy;
            int dx = (int)Math.Round(shiftX);
            int dy = (int)Math.Round(shiftY);
            if (Math.Abs(shiftX - dx) < 1e-5 && Math.Abs(shiftY - dy) < 1e-5)
            {
                if (overwriteDst)
                {
                    if (dx == 0 && dy == 0 && srcW == outW && srcH == outH)
                    {
                        ParallaxPixelKernels.CopyIdentityOpaque(src, output, outW, outH, brightnessFactor, fuseBrightness);
                    }
                    else
                    {
                        ParallaxPixelKernels.CompositeIntegerShiftOpaque(src, srcW, srcH, output, outW, outH, dx, dy, brightnessFactor, fuseBrightness);
                    }
                    brightnessApplied = fuseBrightness;
                    return;
                }

                ParallaxPixelKernels.CompositeIntegerShiftBlend(
                    src, srcW, srcH, output, outW, outH, dx, dy,
                    clipMinX, clipMaxX, clipMinY, clipMaxY, overwriteDst: false);
                return;
            }
        }

        if (noRotation)
        {
            ParallaxPixelKernels.CompositeNoRotation(
                src, srcW, srcH, output, outW, outH,
                1.0 / s, outCx + tx, outCy + ty, srcCx, srcCy,
                clipMinX, clipMaxX, clipMinY, clipMaxY, overwriteDst);
            return;
        }

        double rad = rotDeg * Math.PI / 180.0;
        double cos = Math.Cos(rad) / s;
        double sin = Math.Sin(rad) / s;
        ParallaxPixelKernels.CompositeGeneralAffine(
            src, srcW, srcH, output, outW, outH,
            cos, sin, outCx + tx, outCy + ty, srcCx, srcCy,
            clipMinX, clipMaxX, clipMinY, clipMaxY, overwriteDst);
    }
}

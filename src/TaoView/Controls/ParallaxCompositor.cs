using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using TaoView.Models.Wallpaper;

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
    /// Runs once at load time so cost is irrelevant to frame budget.
    /// </summary>
    private static void ApplyGaussianBlurInPlace(uint[] pixels, int w, int h, double sigma)
    {
        int radius = Math.Clamp((int)Math.Round(sigma * 2.0), 1, 8);
        var tmp = new uint[pixels.Length];
        for (int pass = 0; pass < 3; pass++)
        {
            // Horizontal
            Parallel.For(0, h, y =>
            {
                int row = y * w;
                for (int x = 0; x < w; x++)
                {
                    uint sumB = 0, sumG = 0, sumR = 0, sumA = 0;
                    int count = 0;
                    for (int k = -radius; k <= radius; k++)
                    {
                        int xx = x + k;
                        if (xx < 0 || xx >= w) continue;
                        uint p = pixels[row + xx];
                        sumB += p & 0xFF;
                        sumG += (p >> 8) & 0xFF;
                        sumR += (p >> 16) & 0xFF;
                        sumA += (p >> 24) & 0xFF;
                        count++;
                    }
                    tmp[row + x] = (sumB / (uint)count) | ((sumG / (uint)count) << 8) | ((sumR / (uint)count) << 16) | ((sumA / (uint)count) << 24);
                }
            });
            // Vertical back into pixels
            Parallel.For(0, h, y =>
            {
                for (int x = 0; x < w; x++)
                {
                    uint sumB = 0, sumG = 0, sumR = 0, sumA = 0;
                    int count = 0;
                    for (int k = -radius; k <= radius; k++)
                    {
                        int yy = y + k;
                        if (yy < 0 || yy >= h) continue;
                        uint p = tmp[yy * w + x];
                        sumB += p & 0xFF;
                        sumG += (p >> 8) & 0xFF;
                        sumR += (p >> 16) & 0xFF;
                        sumA += (p >> 24) & 0xFF;
                        count++;
                    }
                    pixels[y * w + x] = (sumB / (uint)count) | ((sumG / (uint)count) << 8) | ((sumR / (uint)count) << 16) | ((sumA / (uint)count) << 24);
                }
            });
        }
    }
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
        Array.Clear(output, 0, outW * outH);
        var layers = scene.Layers;
        if (layers.Length == 0) return;

        double ampScale = outW / AmpReferenceWidth;
        double mouseX = (pointerX - 0.5f) * 2.0;
        double mouseY = (pointerY - 0.5f) * 2.0;
        double cam = scene.Camera.BaseZoom;

        double outCx = outW * 0.5;
        double outCy = outH * 0.5;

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

            CompositeLayer(output, outW, outH, layer, s, rotDeg, tx, ty, outCx, outCy);
        }

        if (brightness < 0.999 || visibility < 0.999)
        {
            ApplyBrightness(output, outW, outH, brightness * visibility);
        }
    }

    /// <summary>
    /// Inverse-mapped bilinear compositing of one premultiplied layer over the output buffer.
    /// The layer center is pinned to the output center, then translated by (tx, ty) in output pixels,
    /// rotated by rotDeg around the center and scaled by s (output px per source px).
    /// </summary>
    private static void CompositeLayer(
        uint[] output, int outW, int outH,
        ParallaxLayerPixels layer,
        double s, double rotDeg, double tx, double ty,
        double outCx, double outCy)
    {
        double rad = rotDeg * Math.PI / 180.0;
        double cos = Math.Cos(rad) / s;
        double sin = Math.Sin(rad) / s;
        double srcCx = layer.Width * 0.5;
        double srcCy = layer.Height * 0.5;

        // Forward map: out = R * s * (src - srcC) + outC + t
        // Inverse map: src = R^-1 * (out - outC - t) / s + srcC
        //   sx =  cos * ox + sin * oy + srcCx
        //   sy = -sin * ox + cos * oy + srcCy   where o = out - outC - t
        int srcW = layer.Width;
        int srcH = layer.Height;
        uint[] src = layer.Pixels;

        // Output-space scan clip: forward-transform the source alpha bbox corners and expand
        // by one pixel for bilinear bleed. Sparse foreground layers skip most of the frame.
        int clipMinX = 0, clipMinY = 0, clipMaxX = outW, clipMaxY = outH;
        if (!layer.IsOpaquePlate && layer.AlphaMaxX > layer.AlphaMinX)
        {
            double fwdCos = Math.Cos(rad) * s;
            double fwdSin = Math.Sin(rad) * s;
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

        int cMinX = clipMinX, cMaxX = clipMaxX;
        Parallel.For(clipMinY, clipMaxY, y =>
        {
            double oy = y - outCy - ty;
            // Row-start source coords at x = 0
            double sxRow = sin * oy + cos * (0.0 - outCx - tx) + srcCx;
            double syRow = cos * oy - sin * (0.0 - outCx - tx) + srcCy;
            // Per-pixel increments along +x
            double dxs = cos;
            double dys = -sin;

            int outRow = y * outW;
            for (int x = cMinX; x < cMaxX; x++)
            {
                double sx = sxRow + x * dxs;
                double sy = syRow + x * dys;

                int x0 = (int)Math.Floor(sx);
                int y0 = (int)Math.Floor(sy);
                if (x0 < -1 || y0 < -1 || x0 >= srcW || y0 >= srcH) continue;

                double fx = sx - x0;
                double fy = sy - y0;

                uint c00 = Sample(src, srcW, srcH, x0, y0);
                uint c10 = Sample(src, srcW, srcH, x0 + 1, y0);
                uint c01 = Sample(src, srcW, srcH, x0, y0 + 1);
                uint c11 = Sample(src, srcW, srcH, x0 + 1, y0 + 1);

                // Fast skip when all four taps are fully transparent (sparse foreground interiors).
                if ((c00 & 0xFF000000) == 0 && (c10 & 0xFF000000) == 0 && (c01 & 0xFF000000) == 0 && (c11 & 0xFF000000) == 0) continue;

                double w00 = (1.0 - fx) * (1.0 - fy);
                double w10 = fx * (1.0 - fy);
                double w01 = (1.0 - fx) * fy;
                double w11 = fx * fy;

                double b = w00 * (c00 & 0xFF) + w10 * (c10 & 0xFF) + w01 * (c01 & 0xFF) + w11 * (c11 & 0xFF);
                double g = w00 * ((c00 >> 8) & 0xFF) + w10 * ((c10 >> 8) & 0xFF) + w01 * ((c01 >> 8) & 0xFF) + w11 * ((c11 >> 8) & 0xFF);
                double r = w00 * ((c00 >> 16) & 0xFF) + w10 * ((c10 >> 16) & 0xFF) + w01 * ((c01 >> 16) & 0xFF) + w11 * ((c11 >> 16) & 0xFF);
                double a = w00 * ((c00 >> 24) & 0xFF) + w10 * ((c10 >> 24) & 0xFF) + w01 * ((c01 >> 24) & 0xFF) + w11 * ((c11 >> 24) & 0xFF);

                if (a <= 0.5) continue;

                // Premultiplied source-over: out = src + dst * (1 - srcA/255)
                int idx = outRow + x;
                uint dst = output[idx];
                double inv = 1.0 - a / 255.0;
                // Round-to-nearest: bilinear weights sum to 1.0 within a few ulps, and truncating
                // would turn a mathematically-opaque 254.999… alpha into a visible 254 transparency leak.
                uint db = (uint)(b + (dst & 0xFF) * inv + 0.5);
                uint dg = (uint)(g + ((dst >> 8) & 0xFF) * inv + 0.5);
                uint dr = (uint)(r + ((dst >> 16) & 0xFF) * inv + 0.5);
                uint da = (uint)(a + ((dst >> 24) & 0xFF) * inv + 0.5);
                output[idx] = ClampU(db) | (ClampU(dg) << 8) | (ClampU(dr) << 16) | (ClampU(da) << 24);
            }
        });
    }

    private static uint Sample(uint[] src, int w, int h, int x, int y)
    {
        if ((uint)x >= (uint)w || (uint)y >= (uint)h) return 0;
        return src[y * w + x];
    }

    private static uint ClampU(uint v) => v > 255 ? 255u : v;

    private static void ApplyBrightness(uint[] output, int outW, int outH, double factor)
    {
        factor = Math.Clamp(factor, 0.0, 1.5);
        int len = outW * outH;
        if (factor <= 0.004)
        {
            Array.Clear(output, 0, len);
            return;
        }
        // 256-entry LUT so the pass is pure memory bandwidth.
        var lut = new byte[256];
        for (int i = 0; i < 256; i++) lut[i] = (byte)Math.Min(255, (int)Math.Round(i * factor));
        Parallel.For(0, outH, y =>
        {
            int row = y * outW;
            for (int x = 0; x < outW; x++)
            {
                uint p = output[row + x];
                uint b = lut[p & 0xFF];
                uint g = lut[(p >> 8) & 0xFF];
                uint r = lut[(p >> 16) & 0xFF];
                uint a = lut[(p >> 24) & 0xFF];
                output[row + x] = b | (g << 8) | (r << 16) | (a << 24);
            }
        });
    }
}

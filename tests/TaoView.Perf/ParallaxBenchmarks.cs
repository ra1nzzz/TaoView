using System.Reflection;
using TaoView.Controls;
using TaoView.Models.Wallpaper;

namespace TaoView.Perf;

internal static class ParallaxBenchmarks
{
    private static readonly Action<uint[], int, int, double> BlurInPlaceDelegate = CreateBlurDelegate();

    public static IReadOnlyList<BenchmarkCase> CreateCases(int seed)
    {
        const int wHalf = 960, hHalf = 540;
        const int wFull = 1920, hFull = 1080;

        uint[] outHalf = new uint[wHalf * hHalf];
        uint[] outFull = new uint[wFull * hFull];

        var sceneIdentity = new ParallaxSceneData
        {
            SourceWidth = wHalf,
            SourceHeight = hHalf,
            Camera = new ParallaxCameraSpec { AmpX = 0, AmpY = 0, BaseZoom = 1.0 },
            Layers = new[]
            {
                BenchmarkFixtures.CreateParallaxLayerPixels(seed + 1, wHalf, hHalf, isOpaquePlate: true, 1.0, 900.0)
            }
        };

        var sceneIntShift = new ParallaxSceneData
        {
            SourceWidth = wFull,
            SourceHeight = hFull,
            Camera = new ParallaxCameraSpec { AmpX = 24.0, AmpY = 12.0, BaseZoom = 1.0 },
            Layers = new[]
            {
                BenchmarkFixtures.CreateParallaxLayerPixels(seed + 2, wFull, hFull, isOpaquePlate: true, 1.0, 900.0)
            }
        };

        var scene3Layers = new ParallaxSceneData
        {
            SourceWidth = wFull,
            SourceHeight = hFull,
            Camera = ParallaxCameraSpec.ForIntensity("medium"),
            Layers = new[]
            {
                BenchmarkFixtures.CreateParallaxLayerPixels(seed + 10, wFull, hFull, isOpaquePlate: true, 1.0, 2400.0),
                BenchmarkFixtures.CreateParallaxLayerPixels(seed + 11, wFull, hFull, isOpaquePlate: false, 0.45, 1500.0,
                    new ParallaxLayerMotion { BobX = 4.0, BobXFreq = 0.05, BobY = 6.0, BobYFreq = 0.073 }),
                BenchmarkFixtures.CreateParallaxLayerPixels(seed + 12, wFull, hFull, isOpaquePlate: false, 0.25, 800.0,
                    new ParallaxLayerMotion { BobY = 5.0, BobYFreq = 0.091, RotDeg = 0.6, RotFreq = 0.043 })
            }
        };

        var scene5Layers = new ParallaxSceneData
        {
            SourceWidth = wFull,
            SourceHeight = hFull,
            Camera = ParallaxCameraSpec.ForIntensity("medium"),
            Layers = new[]
            {
                BenchmarkFixtures.CreateParallaxLayerPixels(seed + 20, wFull, hFull, isOpaquePlate: true, 1.0, 2500.0),
                BenchmarkFixtures.CreateParallaxLayerPixels(seed + 21, wFull, hFull, isOpaquePlate: false, 0.50, 1700.0),
                BenchmarkFixtures.CreateParallaxLayerPixels(seed + 22, wFull, hFull, isOpaquePlate: false, 0.35, 1200.0),
                BenchmarkFixtures.CreateParallaxLayerPixels(seed + 23, wFull, hFull, isOpaquePlate: false, 0.20, 900.0),
                BenchmarkFixtures.CreateParallaxLayerPixels(seed + 24, wFull, hFull, isOpaquePlate: false, 0.12, 600.0)
            }
        };

        var sceneRotate = new ParallaxSceneData
        {
            SourceWidth = wFull,
            SourceHeight = hFull,
            Camera = new ParallaxCameraSpec { AmpX = 0, AmpY = 0, BaseZoom = 1.12 },
            Layers = new[]
            {
                BenchmarkFixtures.CreateParallaxLayerPixels(seed + 30, wFull, hFull, isOpaquePlate: true, 1.0, 900.0,
                    new ParallaxLayerMotion { RotDeg = 2.5, RotFreq = 0.25 })
            }
        };

        var sceneSparse10 = new ParallaxSceneData
        {
            SourceWidth = wFull,
            SourceHeight = hFull,
            Camera = ParallaxCameraSpec.ForIntensity("medium"),
            Layers = new[]
            {
                BenchmarkFixtures.CreateParallaxLayerPixels(seed + 40, wFull, hFull, isOpaquePlate: false, 0.10, 900.0)
            }
        };

        var blurSrcHalf = BenchmarkFixtures.CreateParallaxLayerPixels(seed + 50, wHalf, hHalf, isOpaquePlate: true, 1.0, 900.0).Pixels;
        uint[] blurWorkHalf = new uint[blurSrcHalf.Length];

        const int halfCenterIdx = (hHalf / 2) * wHalf + (wHalf / 2);
        const int fullCenterIdx = (hFull / 2) * wFull + (wFull / 2);

        return new List<BenchmarkCase>
        {
            new()
            {
                Id = "PAR-01",
                Suite = "parallax",
                Name = "ParallaxCompositor.RenderFrame (960x540 opaque identity)",
                TargetNote = "10x faster, 0 B/op",
                WarmupIterations = 4,
                MeasuredIterations = 20,
                BatchSize = 1,
                IsMultiThreaded = true,
                Run = () =>
                {
                    ParallaxCompositor.RenderFrame(outHalf, wHalf, hHalf, sceneIdentity, 0.0, 0.5f, 0.5f, 1.0, 1.0);
                    return outHalf[halfCenterIdx];
                },
                Verify = v => (v & 0xFF000000) != 0
            },
            new()
            {
                Id = "PAR-02",
                Suite = "parallax",
                Name = "ParallaxCompositor.RenderFrame (1920x1080 integer shift)",
                TargetNote = "5x faster, 0 B/op",
                WarmupIterations = 2,
                MeasuredIterations = 12,
                BatchSize = 1,
                IsMultiThreaded = true,
                Run = () =>
                {
                    ParallaxCompositor.RenderFrame(outFull, wFull, hFull, sceneIntShift, 0.0, 1.0f, 1.0f, 1.0, 1.0);
                    return outFull[fullCenterIdx];
                },
                Verify = v => (v & 0xFF000000) != 0
            },
            new()
            {
                Id = "PAR-03",
                Suite = "parallax",
                Name = "ParallaxCompositor.RenderFrame (1920x1080 3-layer)",
                TargetNote = "2x faster, p99 <= 16ms",
                WarmupIterations = 2,
                MeasuredIterations = 10,
                BatchSize = 1,
                IsMultiThreaded = true,
                Run = () =>
                {
                    ParallaxCompositor.RenderFrame(outFull, wFull, hFull, scene3Layers, 1.25, 0.65f, 0.42f, 1.0, 1.0);
                    return outFull[fullCenterIdx];
                },
                Verify = v => (v & 0xFF000000) != 0
            },
            new()
            {
                Id = "PAR-04",
                Suite = "parallax",
                Name = "ParallaxCompositor.RenderFrame (1920x1080 5-layer)",
                TargetNote = "2x faster",
                WarmupIterations = 2,
                MeasuredIterations = 8,
                BatchSize = 1,
                IsMultiThreaded = true,
                Run = () =>
                {
                    ParallaxCompositor.RenderFrame(outFull, wFull, hFull, scene5Layers, 2.5, 0.35f, 0.58f, 1.0, 1.0);
                    return outFull[fullCenterIdx];
                },
                Verify = v => (v & 0xFF000000) != 0
            },
            new()
            {
                Id = "PAR-05",
                Suite = "parallax",
                Name = "ParallaxCompositor.RenderFrame (1920x1080 2.5deg rotation)",
                TargetNote = "1.5x faster",
                WarmupIterations = 2,
                MeasuredIterations = 10,
                BatchSize = 1,
                IsMultiThreaded = true,
                Run = () =>
                {
                    ParallaxCompositor.RenderFrame(outFull, wFull, hFull, sceneRotate, 1.0, 0.5f, 0.5f, 1.0, 1.0);
                    return outFull[fullCenterIdx];
                },
                Verify = v => (v & 0xFF000000) != 0
            },
            new()
            {
                Id = "PAR-06",
                Suite = "parallax",
                Name = "ParallaxCompositor.RenderFrame (1920x1080 10% sparse alpha)",
                TargetNote = "2x faster",
                WarmupIterations = 3,
                MeasuredIterations = 15,
                BatchSize = 1,
                IsMultiThreaded = true,
                Run = () =>
                {
                    ParallaxCompositor.RenderFrame(outFull, wFull, hFull, sceneSparse10, 0.5, 0.55f, 0.45f, 1.0, 1.0);
                    return outFull[fullCenterIdx];
                },
                Verify = v => (v & 0xFF000000) != 0
            },
            new()
            {
                Id = "PAR-07",
                Suite = "parallax",
                Name = "ParallaxCompositor.RenderFrame (1920x1080 brightness 0.65)",
                TargetNote = "2x faster",
                WarmupIterations = 2,
                MeasuredIterations = 10,
                BatchSize = 1,
                IsMultiThreaded = true,
                Run = () =>
                {
                    ParallaxCompositor.RenderFrame(outFull, wFull, hFull, sceneIntShift, 0.0, 0.5f, 0.5f, 0.65, 1.0);
                    return outFull[fullCenterIdx];
                },
                Verify = v => (v & 0xFF000000) != 0
            },
            new()
            {
                Id = "PAR-08",
                Suite = "parallax",
                Name = "ParallaxSceneData.ApplyGaussianBlurInPlace (960x540 r=8)",
                TargetNote = "5-10x faster sliding-window blur",
                WarmupIterations = 2,
                MeasuredIterations = 8,
                BatchSize = 1,
                IsMultiThreaded = true,
                Run = () =>
                {
                    Array.Copy(blurSrcHalf, blurWorkHalf, blurSrcHalf.Length);
                    BlurInPlaceDelegate(blurWorkHalf, wHalf, hHalf, 4.0);
                    return blurWorkHalf[halfCenterIdx];
                },
                Verify = v => (v & 0xFF000000) != 0
            }
        };
    }

    private static Action<uint[], int, int, double> CreateBlurDelegate()
    {
        var method = typeof(ParallaxSceneData).GetMethod(
            "ApplyGaussianBlurInPlace",
            BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public,
            binder: null,
            types: new[] { typeof(uint[]), typeof(int), typeof(int), typeof(double) },
            modifiers: null);
        if (method is null)
        {
            throw new MissingMethodException(nameof(ParallaxSceneData), "ApplyGaussianBlurInPlace");
        }
        return method.CreateDelegate<Action<uint[], int, int, double>>();
    }
}

using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using TaoView.Controls.Motion;
using Brushes = System.Windows.Media.Brushes;
using Image = System.Windows.Controls.Image;

namespace TaoView.Controls.Magic;

/// <summary>
/// Safe, zero-idle-CPU native WPF animated GIF / static PNG control for Magic Panel Dock items.
/// - Validates magic bytes (GIF87a / GIF89a / PNG), rejects UNC paths &amp; reparse points, caps size &lt;= 4 MiB.
/// - Pre-composites up to 60 frames into frozen &lt;=128x128 Pbgra32 BitmapSources so runtime playback allocates 0 bytes.
/// - Stops its DispatcherTimer immediately on fullscreen, hidden Dock, unload, static images, or user pause -&gt; 0.00% idle CPU.
/// </summary>
public sealed class MagicGifImage : Border
{
    public const int MaxAssetBytes = 4 * 1024 * 1024;
    public const int MaxFrames = 60;
    public const int MaxDecodeDim = 128;
    public const int MinFrameDelayMs = 50;

    private readonly Image _image;
    private BitmapSource[] _frames = Array.Empty<BitmapSource>();
    private int[] _delaysMs = Array.Empty<int>();
    private DispatcherTimer? _timer;
    private int _frameIndex;
    private bool _isPaused;
    private bool _disposed;
    private string? _loadedPath;

    public bool HasFrames => _frames.Length > 0;
    public bool IsAnimated => _frames.Length > 1;
    public bool IsPaused => _isPaused;

    public MagicGifImage()
    {
        Background = Brushes.Transparent;
        _image = new Image
        {
            Stretch = Stretch.Uniform,
            SnapsToDevicePixels = true
        };
        RenderOptions.SetBitmapScalingMode(_image, BitmapScalingMode.HighQuality);
        Child = _image;

        Loaded += (_, _) =>
        {
            TaoMotion.StaticPropertyChanged -= OnMotionStateChanged;
            TaoMotion.StaticPropertyChanged += OnMotionStateChanged;
            SyncTimer();
        };
        Unloaded += (_, _) =>
        {
            TaoMotion.StaticPropertyChanged -= OnMotionStateChanged;
            StopTimer();
        };
        IsVisibleChanged += (_, _) => SyncTimer();
    }

    private void OnMotionStateChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(TaoMotion.IsMotionEnabled) || _disposed) return;
        if (Dispatcher.CheckAccess())
            SyncTimer();
        else
            Dispatcher.BeginInvoke(SyncTimer);
    }

    public bool LoadFromFile(string? path)
    {
        if (_disposed) return false;
        if (string.Equals(_loadedPath, path, StringComparison.OrdinalIgnoreCase) && _frames.Length > 0)
        {
            SyncTimer();
            return true;
        }

        StopTimer();
        _frames = Array.Empty<BitmapSource>();
        _delaysMs = Array.Empty<int>();
        _frameIndex = 0;
        _loadedPath = null;
        _image.Source = null;

        if (string.IsNullOrWhiteSpace(path)) return false;

        try
        {
            string fullPath = Path.GetFullPath(path);
            if (fullPath.StartsWith(@"\\", StringComparison.Ordinal)) return false; // reject UNC
            if (!File.Exists(fullPath)) return false;

            var fi = new FileInfo(fullPath);
            if ((fi.Attributes & FileAttributes.ReparsePoint) != 0) return false;
            if (fi.Length <= 8 || fi.Length > MaxAssetBytes) return false;

            byte[] bytes;
            using (var fs = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                bytes = new byte[fi.Length];
                int read = 0;
                while (read < bytes.Length)
                {
                    int n = fs.Read(bytes, read, bytes.Length - read);
                    if (n <= 0) break;
                    read += n;
                }
                if (read < 8) return false;
            }

            if (IsGifMagic(bytes))
            {
                DecodeGifFrames(bytes);
            }
            else if (IsPngMagic(bytes))
            {
                DecodeStaticPng(bytes);
            }
            else
            {
                return false;
            }

            if (_frames.Length == 0) return false;
            _loadedPath = fullPath;
            _image.Source = _frames[0];
            SyncTimer();
            return true;
        }
        catch
        {
            _frames = Array.Empty<BitmapSource>();
            _delaysMs = Array.Empty<int>();
            _image.Source = null;
            return false;
        }
    }

    public void SetPaused(bool paused)
    {
        if (_isPaused == paused) return;
        _isPaused = paused;
        SyncTimer();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        StopTimer();
        _frames = Array.Empty<BitmapSource>();
        _delaysMs = Array.Empty<int>();
        _image.Source = null;
    }

    private void DecodeStaticPng(byte[] bytes)
    {
        using var ms = new MemoryStream(bytes, writable: false);
        var bmp = new BitmapImage();
        bmp.BeginInit();
        bmp.CacheOption = BitmapCacheOption.OnLoad;
        bmp.DecodePixelWidth = MaxDecodeDim;
        bmp.StreamSource = ms;
        bmp.EndInit();
        bmp.Freeze();
        _frames = new BitmapSource[] { bmp };
        _delaysMs = new[] { 1000 };
    }

    private void DecodeGifFrames(byte[] bytes)
    {
        using var ms = new MemoryStream(bytes, writable: false);
        var decoder = new GifBitmapDecoder(ms, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
        if (decoder.Frames.Count == 0) return;

        int logicalW = decoder.Frames[0].PixelWidth;
        int logicalH = decoder.Frames[0].PixelHeight;
        try
        {
            if (decoder.Metadata is BitmapMetadata globalMeta)
            {
                if (globalMeta.ContainsQuery("/logscrdesc/Width"))
                    logicalW = Convert.ToInt32(globalMeta.GetQuery("/logscrdesc/Width"));
                if (globalMeta.ContainsQuery("/logscrdesc/Height"))
                    logicalH = Convert.ToInt32(globalMeta.GetQuery("/logscrdesc/Height"));
            }
        }
        catch { }

        if (logicalW <= 0) logicalW = Math.Max(1, decoder.Frames[0].PixelWidth);
        if (logicalH <= 0) logicalH = Math.Max(1, decoder.Frames[0].PixelHeight);

        double scale = Math.Min(1.0, (double)MaxDecodeDim / Math.Max(logicalW, logicalH));
        int targetW = Math.Max(1, (int)Math.Round(logicalW * scale));
        int targetH = Math.Max(1, (int)Math.Round(logicalH * scale));

        int total = Math.Min(decoder.Frames.Count, MaxFrames);
        var frames = new List<BitmapSource>(total);
        var delays = new List<int>(total);

        BitmapSource? prevComposed = null;
        int prevDisposal = 0;

        for (int i = 0; i < total; i++)
        {
            var rawFrame = decoder.Frames[i];
            int left = 0, top = 0, delayMs = 100, disposal = 0;
            try
            {
                if (rawFrame.Metadata is BitmapMetadata fm)
                {
                    if (fm.ContainsQuery("/imgdesc/Left")) left = Convert.ToInt32(fm.GetQuery("/imgdesc/Left"));
                    if (fm.ContainsQuery("/imgdesc/Top")) top = Convert.ToInt32(fm.GetQuery("/imgdesc/Top"));
                    if (fm.ContainsQuery("/grctlext/Delay"))
                    {
                        int cs = Convert.ToInt32(fm.GetQuery("/grctlext/Delay"));
                        delayMs = cs > 0 ? cs * 10 : 100;
                    }
                    if (fm.ContainsQuery("/grctlext/Disposal"))
                        disposal = Convert.ToInt32(fm.GetQuery("/grctlext/Disposal"));
                }
            }
            catch { }

            delayMs = Math.Clamp(delayMs, MinFrameDelayMs, 5000);

            var dv = new DrawingVisual();
            RenderOptions.SetBitmapScalingMode(dv, BitmapScalingMode.HighQuality);
            using (var dc = dv.RenderOpen())
            {
                if (prevComposed != null && prevDisposal != 2)
                {
                    dc.DrawImage(prevComposed, new Rect(0, 0, targetW, targetH));
                }
                var dstRect = new Rect(
                    left * scale,
                    top * scale,
                    rawFrame.PixelWidth * scale,
                    rawFrame.PixelHeight * scale);
                dc.DrawImage(rawFrame, dstRect);
            }

            var rtb = new RenderTargetBitmap(targetW, targetH, 96, 96, PixelFormats.Pbgra32);
            rtb.Render(dv);
            rtb.Freeze();

            frames.Add(rtb);
            delays.Add(delayMs);

            if (disposal != 3)
            {
                prevComposed = rtb;
            }
            prevDisposal = disposal;
        }

        _frames = frames.ToArray();
        _delaysMs = delays.ToArray();
    }

    private void SyncTimer()
    {
        if (_disposed || _isPaused || !IsLoaded || !IsVisible || _frames.Length <= 1 || !TaoMotion.IsAmbientMotionEnabled)
        {
            StopTimer();
            if (_frames.Length > 0 && !TaoMotion.IsAmbientMotionEnabled)
            {
                _frameIndex = 0;
                _image.Source = _frames[0];
            }
            return;
        }

        int delay = _delaysMs[Math.Clamp(_frameIndex, 0, _delaysMs.Length - 1)];
        if (_timer == null)
        {
            _timer = new DispatcherTimer(DispatcherPriority.Render)
            {
                Interval = TimeSpan.FromMilliseconds(delay)
            };
            _timer.Tick += OnFrameTick;
        }
        else
        {
            _timer.Interval = TimeSpan.FromMilliseconds(delay);
        }

        if (!_timer.IsEnabled) _timer.Start();
    }

    private void StopTimer()
    {
        if (_timer != null && _timer.IsEnabled)
        {
            _timer.Stop();
        }
    }

    private void OnFrameTick(object? sender, EventArgs e)
    {
        if (_disposed || _isPaused || !IsLoaded || !IsVisible || _frames.Length <= 1 || !TaoMotion.IsAmbientMotionEnabled)
        {
            StopTimer();
            return;
        }

        _frameIndex = (_frameIndex + 1) % _frames.Length;
        _image.Source = _frames[_frameIndex];
        int nextDelay = _delaysMs[_frameIndex];
        if (_timer != null && Math.Abs(_timer.Interval.TotalMilliseconds - nextDelay) >= 1)
        {
            _timer.Interval = TimeSpan.FromMilliseconds(nextDelay);
        }
    }

    private static bool IsGifMagic(byte[] b) =>
        b.Length >= 6 &&
        b[0] == (byte)'G' && b[1] == (byte)'I' && b[2] == (byte)'F' &&
        b[3] == (byte)'8' && (b[4] == (byte)'7' || b[4] == (byte)'9') && b[5] == (byte)'a';

    private static bool IsPngMagic(byte[] b) =>
        b.Length >= 8 &&
        b[0] == 0x89 && b[1] == 0x50 && b[2] == 0x4E && b[3] == 0x47 &&
        b[4] == 0x0D && b[5] == 0x0A && b[6] == 0x1A && b[7] == 0x0A;
}

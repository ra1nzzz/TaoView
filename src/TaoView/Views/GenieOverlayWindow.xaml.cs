using System.Diagnostics;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Media3D;
using TaoView.Controls.Motion;
using TaoView.Models;
using TaoView.Native;
using TaoView.Services;
using Brushes = System.Windows.Media.Brushes;
using Point = System.Windows.Point;

namespace TaoView.Views;

/// <summary>
/// Fullscreen transparent, click-through hardware-accelerated overlay shown ONLY during 420-450ms Genie animations.
/// Stays Hidden with zero GPU usage and zero retained bitmaps when idle.
/// </summary>
public partial class GenieOverlayWindow : Window
{
    private readonly ITaoViewServices _services;
    private readonly Stopwatch _clock = new();

    private GenieAnimationRequest? _activeRequest;
    private ImageBrush? _activeBrush;
    private Point3DCollection? _positions;
    private int _cols;
    private int _rows;
    private double _overlayLeft;
    private double _overlayTop;
    private double _overlayWidth;
    private double _overlayHeight;
    private bool _isRendering;

    public GenieOverlayWindow(ITaoViewServices services)
    {
        _services = services;
        InitializeComponent();

        _services.Genie.PlayRequested += OnPlayRequested;
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        var hwnd = DwmGlassHelper.GetHwnd(this);
        DwmGlassHelper.SetToolWindow(hwnd, noActivate: true, clickThrough: true);
        DwmGlassHelper.SetClickThrough(hwnd, true);
    }

    protected override void OnClosed(EventArgs e)
    {
        StopAndCleanup();
        _services.Genie.PlayRequested -= OnPlayRequested;
        base.OnClosed(e);
    }

    private void OnPlayRequested(GenieAnimationRequest req)
    {
        if (req.Snapshot == null) return;
        Dispatcher.BeginInvoke(() => StartGenieAnimation(req));
    }

    private void StartGenieAnimation(GenieAnimationRequest req)
    {
        StopAndCleanup();
        if (!TaoMotion.IsMotionEnabled) return;

        var primary = _services.Shell.PrimaryDisplay.BoundsDip;
        if (primary.Width <= 0 || primary.Height <= 0)
        {
            primary = new Rect(0, 0, SystemParameters.PrimaryScreenWidth, SystemParameters.PrimaryScreenHeight);
        }

        // Cover union of primary display, window bounds, and target icon bounds
        Rect cover = primary;
        if (!req.WindowBoundsDip.IsEmpty && req.WindowBoundsDip.Width > 0)
            cover.Union(req.WindowBoundsDip);
        if (!req.TargetIconBoundsDip.IsEmpty && req.TargetIconBoundsDip.Width > 0)
            cover.Union(req.TargetIconBoundsDip);

        _overlayLeft = cover.Left;
        _overlayTop = cover.Top;
        _overlayWidth = Math.Max(320, cover.Width);
        _overlayHeight = Math.Max(200, cover.Height);

        Left = _overlayLeft;
        Top = _overlayTop;
        Width = _overlayWidth;
        Height = _overlayHeight;

        OrthoCam.Position = new Point3D(_overlayWidth * 0.5, _overlayHeight * 0.5, 100.0);
        OrthoCam.Width = _overlayWidth;

        _cols = Math.Clamp(req.MeshColumns, 8, 32);
        _rows = Math.Clamp(req.MeshRows, 12, 48);

        BuildStaticMeshTopology(_cols, _rows);

        _activeBrush = new ImageBrush(req.Snapshot)
        {
            Stretch = Stretch.Fill,
            TileMode = TileMode.None,
            ViewportUnits = BrushMappingMode.RelativeToBoundingBox,
            Viewport = new Rect(0, 0, 1, 1)
        };
        RenderOptions.SetBitmapScalingMode(_activeBrush, BitmapScalingMode.HighQuality);

        // EmissiveMaterial preserves true window colors without 3D lighting darkening
        var mat = new EmissiveMaterial(_activeBrush);
        GenieModel.Material = mat;
        GenieModel.BackMaterial = mat;

        _activeRequest = req;
        UpdateMeshForProgress(req.IsMinimize ? 0.0 : 1.0);

        Visibility = Visibility.Visible;
        if (!IsLoaded)
        {
            Show();
        }
        else
        {
            // Ensure HWND remains click-through every time it becomes visible
            var hwnd = DwmGlassHelper.GetHwnd(this);
            if (hwnd != 0) DwmGlassHelper.SetClickThrough(hwnd, true);
        }

        _clock.Restart();
        _isRendering = true;
        CompositionTarget.Rendering += OnFrameRendering;
    }

    private void BuildStaticMeshTopology(int cols, int rows)
    {
        int vertCount = (cols + 1) * (rows + 1);
        _positions = new Point3DCollection(vertCount);
        var uvs = new PointCollection(vertCount);
        var indices = new Int32Collection(cols * rows * 6);

        for (int r = 0; r <= rows; r++)
        {
            double v = (double)r / rows;
            for (int c = 0; c <= cols; c++)
            {
                double u = (double)c / cols;
                _positions.Add(new Point3D(0, 0, 0));
                uvs.Add(new Point(u, v));
            }
        }

        for (int r = 0; r < rows; r++)
        {
            for (int c = 0; c < cols; c++)
            {
                int i00 = r * (cols + 1) + c;
                int i10 = i00 + 1;
                int i01 = i00 + (cols + 1);
                int i11 = i01 + 1;

                indices.Add(i00);
                indices.Add(i01);
                indices.Add(i11);

                indices.Add(i00);
                indices.Add(i11);
                indices.Add(i10);
            }
        }

        uvs.Freeze();
        indices.Freeze();

        GenieMesh.Positions = _positions;
        GenieMesh.TextureCoordinates = uvs;
        GenieMesh.TriangleIndices = indices;
    }

    private void OnFrameRendering(object? sender, EventArgs e)
    {
        if (!_isRendering || _activeRequest == null)
        {
            StopAndCleanup();
            return;
        }

        double durationMs = Math.Clamp(_activeRequest.DurationMs, 160, 1200);
        double rawT = _clock.Elapsed.TotalMilliseconds / durationMs;

        if (rawT >= 1.0)
        {
            StopAndCleanup();
            return;
        }

        // Minimize goes 0 -> 1 (window into dock icon); Restore goes 1 -> 0 (dock icon out to window)
        double genieProgress = _activeRequest.IsMinimize ? rawT : (1.0 - rawT);
        UpdateMeshForProgress(genieProgress);
    }

    private void UpdateMeshForProgress(double p)
    {
        if (_activeRequest == null || _positions == null) return;

        p = Math.Clamp(p, 0.0, 1.0);

        Rect win = _activeRequest.WindowBoundsDip;
        Rect icon = _activeRequest.TargetIconBoundsDip;

        // Convert to local overlay DIP coordinates
        double winL = win.Left - _overlayLeft;
        double winR = win.Right - _overlayLeft;
        double winT = win.Top - _overlayTop;
        double winB = win.Bottom - _overlayTop;

        double iconL = icon.Left - _overlayLeft;
        double iconR = icon.Right - _overlayLeft;
        double iconT = icon.Top - _overlayTop;
        double iconB = icon.Bottom - _overlayTop;

        // Phase 1: Funnel pinch of left/right edges into Dock icon horizontal span
        double pinchT = SmoothStep(0.0, 0.56, p);
        // Phase 2: Vertical suck-in slide along eased cubic curve
        double slideT = EaseInOutCubic(Clamp01((p - 0.16) / 0.84));
        double bottomSlideT = EaseOutCubic(Clamp01(p * 1.22));
        // Tail convergence ensures the top edge fully enters the icon at the end
        double endCollapseT = SmoothStep(0.76, 1.0, p);

        double curTopY = Lerp(winT, iconT, slideT);
        double curBotY = Lerp(winB, iconB, bottomSlideT);
        double verticalSpan = Math.Max(1.0, Math.Abs(iconB - winT));

        int idx = 0;
        for (int r = 0; r <= _rows; r++)
        {
            double v = (double)r / _rows;
            double screenY = Lerp(curTopY, curBotY, v);

            // Normalized progress along funnel axis (0 at original window top, 1 at dock icon)
            double yNorm = Clamp01(Math.Abs(screenY - winT) / verticalSpan);
            // Smooth cubic-Bezier-like cosine S-curve funnel profile
            double curved = Math.Pow(yNorm, 1.32);
            double funnel = 0.5 - 0.5 * Math.Cos(Math.PI * curved);
            double edgeBlend = Math.Max(funnel * pinchT, endCollapseT);

            // Add subtle horizontal Bezier bow near the neck for classic liquid genie feel
            double neckPull = Math.Sin(Math.PI * yNorm) * pinchT * (1.0 - endCollapseT) * 0.10;
            double rowLeft = Lerp(winL, iconL, Clamp01(edgeBlend + neckPull));
            double rowRight = Lerp(winR, iconR, Clamp01(edgeBlend + neckPull));

            // Flip Y into WPF Viewport3D (+Y up)
            double y3D = _overlayHeight - screenY;

            for (int c = 0; c <= _cols; c++)
            {
                double u = (double)c / _cols;
                double x3D = Lerp(rowLeft, rowRight, u);
                _positions[idx++] = new Point3D(x3D, y3D, 0.0);
            }
        }

        // Seamless fade near icon endpoint
        if (_activeBrush != null)
        {
            double opacity = p > 0.86 ? 1.0 - ((p - 0.86) / 0.14) : 1.0;
            _activeBrush.Opacity = Math.Clamp(opacity, 0.0, 1.0);
        }
    }

    private void StopAndCleanup()
    {
        if (_isRendering)
        {
            CompositionTarget.Rendering -= OnFrameRendering;
            _isRendering = false;
        }

        _clock.Stop();
        _activeRequest = null;

        GenieModel.Material = null;
        GenieModel.BackMaterial = null;
        if (_activeBrush != null)
        {
            _activeBrush.ImageSource = null;
            _activeBrush = null;
        }

        GenieMesh.Positions = null;
        GenieMesh.TextureCoordinates = null;
        GenieMesh.TriangleIndices = null;
        _positions = null;

        Visibility = Visibility.Hidden;
    }

    private static double Lerp(double a, double b, double t) => a + (b - a) * t;
    private static double Clamp01(double v) => v < 0 ? 0 : (v > 1 ? 1 : v);

    private static double SmoothStep(double edge0, double edge1, double x)
    {
        double t = Clamp01((x - edge0) / Math.Max(1e-6, edge1 - edge0));
        return t * t * (3.0 - 2.0 * t);
    }

    private static double EaseOutCubic(double t)
    {
        double u = 1.0 - t;
        return 1.0 - u * u * u;
    }

    private static double EaseInOutCubic(double t)
    {
        return t < 0.5 ? 4.0 * t * t * t : 1.0 - Math.Pow(-2.0 * t + 2.0, 3.0) * 0.5;
    }
}

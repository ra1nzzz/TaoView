using System.Windows.Media;

namespace TaoView.Controls.Motion;

/// <summary>
/// One shared <see cref="CompositionTarget.Rendering"/> subscription for every live analytic spring.
/// Duplicate frame times are ignored, dt is clamped to 1–50 ms, and a dead target snaps then drops.
/// </summary>
public static class TaoSpringDriver
{
    public const double MinDtSeconds = 0.001;
    public const double MaxDtSeconds = 0.05;

    private static readonly object Gate = new();
    private static readonly List<SpringTrack> Tracks = new();
    private static bool _hooked;
    private static bool _hasFrameTime;
    private static TimeSpan _lastFrameTime;

    internal static int ActiveTrackCount
    {
        get { lock (Gate) return Tracks.Count; }
    }

    internal static int StepCallCountForTests { get; private set; }

    public static void Track(
        object target,
        SpringSpec spec,
        double from,
        double to,
        Action<double> apply,
        Action? completed = null,
        double posEps = 0.0015,
        double velEps = 0.02,
        bool preserveVelocity = true)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(apply);
        if (double.IsNaN(from) || double.IsNaN(to)) return;

        var weak = new WeakReference<object>(target);
        lock (Gate)
        {
            SpringTrack? live = Find(target);
            if (live is null)
            {
                var spring = AnalyticSpring1D.Create(from, posEps, velEps);
                spring.Retarget(to);
                Tracks.Add(new SpringTrack(weak, spec, spring, apply, completed));
            }
            else
            {
                live.Spec = spec;
                live.Apply = apply;
                live.Completed = completed;
                if (!preserveVelocity)
                    live.Spring.Reset(from, 0.0);
                live.Spring.Retarget(to);
            }
            EnsureHooked();
        }
    }

    /// <summary>Advances every live spring by <paramref name="dtSeconds"/> without a rendering clock.</summary>
    public static void StepForTests(double dtSeconds)
    {
        StepCallCountForTests++;
        List<Sample> samples;
        lock (Gate)
            samples = StepUnlocked(Math.Clamp(dtSeconds, MinDtSeconds, MaxDtSeconds));
        Flush(samples);
    }

    public static void SnapTarget(object target)
    {
        SpringTrack? live;
        lock (Gate)
        {
            live = Find(target);
            if (live is not null)
                Tracks.Remove(live);
            if (Tracks.Count == 0)
                Unhook();
        }
        live?.Snap();
    }

    public static void SnapAll()
    {
        List<SpringTrack> toSnap;
        lock (Gate)
        {
            if (Tracks.Count == 0)
            {
                Unhook();
                return;
            }
            toSnap = new List<SpringTrack>(Tracks);
            Tracks.Clear();
            Unhook();
        }
        foreach (SpringTrack track in toSnap)
        {
            if (track.Target.TryGetTarget(out _))
                track.Snap();
        }
    }

    private static void OnRendering(object? sender, EventArgs e)
    {
        List<Sample> samples;
        lock (Gate)
        {
            if (Tracks.Count == 0)
            {
                Unhook();
                return;
            }

            double dt;
            if (e is RenderingEventArgs re)
            {
                if (_hasFrameTime && re.RenderingTime == _lastFrameTime)
                    return;
                dt = _hasFrameTime
                    ? (re.RenderingTime - _lastFrameTime).TotalSeconds
                    : MinDtSeconds;
                _lastFrameTime = re.RenderingTime;
                _hasFrameTime = true;
            }
            else
            {
                dt = MinDtSeconds;
            }

            if (dt <= 0.0)
                return;
            samples = StepUnlocked(Math.Clamp(dt, MinDtSeconds, MaxDtSeconds));
        }
        Flush(samples);
    }

    private static List<Sample> StepUnlocked(double dt)
    {
        var samples = new List<Sample>(Tracks.Count);
        for (int i = Tracks.Count - 1; i >= 0; i--)
        {
            SpringTrack track = Tracks[i];
            if (!track.Target.TryGetTarget(out _))
            {
                Tracks.RemoveAt(i);
                continue;
            }

            track.Spring.Step(track.Spec, dt);
            bool settled = track.Spring.IsSettled;
            samples.Add(new Sample(track.Apply, track.Spring.Pos, settled ? track.Completed : null));
            if (settled)
                Tracks.RemoveAt(i);
        }

        if (Tracks.Count == 0)
            Unhook();
        return samples;
    }

    private static void Flush(List<Sample> samples)
    {
        foreach (Sample sample in samples)
        {
            try { sample.Apply(sample.Pos); }
            catch { }
            if (sample.Completed is null) continue;
            try { sample.Completed(); }
            catch { }
        }
    }

    private static SpringTrack? Find(object target)
    {
        for (int i = 0; i < Tracks.Count; i++)
        {
            if (Tracks[i].Target.TryGetTarget(out object? live) && ReferenceEquals(live, target))
                return Tracks[i];
        }
        return null;
    }

    private static void EnsureHooked()
    {
        if (_hooked || Tracks.Count == 0) return;
        CompositionTarget.Rendering += OnRendering;
        _hooked = true;
        _hasFrameTime = false;
    }

    private static void Unhook()
    {
        if (!_hooked) return;
        CompositionTarget.Rendering -= OnRendering;
        _hooked = false;
        _hasFrameTime = false;
    }

    private readonly record struct Sample(Action<double> Apply, double Pos, Action? Completed);

    private sealed class SpringTrack
    {
        public SpringTrack(WeakReference<object> target, SpringSpec spec, AnalyticSpring1D spring, Action<double> apply, Action? completed)
        {
            Target = target;
            Spec = spec;
            Spring = spring;
            Apply = apply;
            Completed = completed;
        }

        public WeakReference<object> Target { get; }
        public SpringSpec Spec { get; set; }
        public AnalyticSpring1D Spring;
        public Action<double> Apply { get; set; }
        public Action? Completed { get; set; }

        public void Snap()
        {
            Spring.Snap(Spring.Target);
            try { Apply(Spring.Pos); }
            catch { }
            try { Completed?.Invoke(); }
            catch { }
        }
    }
}

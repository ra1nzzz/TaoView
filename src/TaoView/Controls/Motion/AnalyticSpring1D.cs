namespace TaoView.Controls.Motion;

/// <summary>
/// Closed-form damped harmonic oscillator specification.
/// </summary>
public readonly record struct SpringSpec(double DurationSeconds, double Bounce)
{
    public double Omega => DurationSeconds > 1e-6 ? (2.0 * Math.PI / DurationSeconds) : 0.0;

    public double Zeta => Bounce >= 0.0
        ? Math.Max(0.05, 1.0 - Bounce)
        : 1.0 / Math.Max(0.05, 1.0 + Bounce);

    public (double NextPos, double NextVel) Sample(double pos, double vel, double target, double dt)
    {
        if (DurationSeconds <= 1e-6) return (target, 0.0);
        if (dt <= 0.0) return (pos, vel);

        double w = Omega;
        double zeta = Zeta;
        double x0 = pos - target;
        double x, v;

        if (Math.Abs(zeta - 1.0) < 1e-4)
        {
            double e = Math.Exp(-w * dt);
            double c = vel + w * x0;
            x = (x0 + c * dt) * e;
            v = (vel - w * c * dt) * e;
        }
        else if (zeta < 1.0)
        {
            double wd = w * Math.Sqrt(1.0 - zeta * zeta);
            double e = Math.Exp(-zeta * w * dt);
            double b = (vel + zeta * w * x0) / wd;
            double cos = Math.Cos(wd * dt);
            double sin = Math.Sin(wd * dt);
            x = e * (x0 * cos + b * sin);
            v = e * ((b * wd - x0 * zeta * w) * cos - (x0 * wd + b * zeta * w) * sin);
        }
        else
        {
            double s = Math.Sqrt(zeta * zeta - 1.0);
            double r1 = -w * (zeta - s);
            double r2 = -w * (zeta + s);
            double c2 = (vel - r1 * x0) / (r2 - r1);
            double c1 = x0 - c2;
            double e1 = Math.Exp(r1 * dt);
            double e2 = Math.Exp(r2 * dt);
            x = c1 * e1 + c2 * e2;
            v = c1 * r1 * e1 + c2 * r2 * e2;
        }

        return (target + x, v);
    }
}

/// <summary>
/// Interruptible 1D analytical spring. <see cref="Retarget"/> keeps the live velocity.
/// </summary>
public struct AnalyticSpring1D
{
    public double Pos { get; private set; }
    public double Vel { get; private set; }
    public double Target { get; private set; }
    public bool IsSettled { get; private set; }
    public double PosEps { get; }
    public double VelEps { get; }

    private AnalyticSpring1D(double value, double posEps, double velEps)
    {
        Pos = value;
        Vel = 0.0;
        Target = value;
        IsSettled = true;
        PosEps = posEps;
        VelEps = velEps;
    }

    public static AnalyticSpring1D Create(double value, double posEps = 0.05, double velEps = 0.5) =>
        new(value, posEps, velEps);

    public static AnalyticSpring1D Normalized(double value) =>
        new(value, 0.0015, 0.015);

    public void Snap(double value)
    {
        Pos = value;
        Vel = 0.0;
        Target = value;
        IsSettled = true;
    }

    public void Retarget(double target)
    {
        Target = target;
        if (Math.Abs(Pos - target) > PosEps || Math.Abs(Vel) > VelEps)
            IsSettled = false;
        else
        {
            Pos = target;
            Vel = 0.0;
            IsSettled = true;
        }
    }

    /// <summary>Adds <paramref name="dv"/> to velocity and wakes a settled spring.</summary>
    public void Impulse(double dv)
    {
        Vel += dv;
        if (Math.Abs(Pos - Target) > PosEps || Math.Abs(Vel) > VelEps)
            IsSettled = false;
        else
        {
            Pos = Target;
            Vel = 0.0;
            IsSettled = true;
        }
    }

    /// <summary>Sets position and velocity. The current target is kept.</summary>
    public void Reset(double pos, double vel)
    {
        Pos = pos;
        Vel = vel;
        if (Math.Abs(Pos - Target) > PosEps || Math.Abs(Vel) > VelEps)
            IsSettled = false;
        else
        {
            Pos = Target;
            Vel = 0.0;
            IsSettled = true;
        }
    }

    public bool Step(SpringSpec spring, double dt)
    {
        if (IsSettled || dt <= 0.0) return false;
        var (nextPos, nextVel) = spring.Sample(Pos, Vel, Target, dt);
        if (Math.Abs(nextPos - Target) <= PosEps && Math.Abs(nextVel) <= VelEps)
        {
            Pos = Target;
            Vel = 0.0;
            IsSettled = true;
        }
        else
        {
            Pos = nextPos;
            Vel = nextVel;
        }
        return true;
    }

    public void SetTargetWithMotion(double target, bool motionEnabled)
    {
        if (!motionEnabled) Snap(target);
        else Retarget(target);
    }

    public bool StepWithMotion(SpringSpec spring, double dt, bool motionEnabled)
    {
        if (!motionEnabled)
        {
            bool changed = !IsSettled || Math.Abs(Pos - Target) > 0.0 || Vel != 0.0;
            Snap(Target);
            return changed;
        }
        return Step(spring, dt);
    }
}

/// <summary>Independent X/Y pair sharing one <see cref="SpringSpec"/> per step.</summary>
public struct AnalyticSpring2D
{
    public AnalyticSpring1D X;
    public AnalyticSpring1D Y;

    public bool IsSettled => X.IsSettled && Y.IsSettled;

    public static AnalyticSpring2D Create(double x, double y, double posEps = 0.05, double velEps = 0.5) =>
        new()
        {
            X = AnalyticSpring1D.Create(x, posEps, velEps),
            Y = AnalyticSpring1D.Create(y, posEps, velEps)
        };

    public static AnalyticSpring2D Normalized(double x, double y) =>
        new()
        {
            X = AnalyticSpring1D.Normalized(x),
            Y = AnalyticSpring1D.Normalized(y)
        };

    public void Snap(double x, double y)
    {
        X.Snap(x);
        Y.Snap(y);
    }

    public void Retarget(double x, double y)
    {
        X.Retarget(x);
        Y.Retarget(y);
    }

    public void Impulse(double dvx, double dvy)
    {
        X.Impulse(dvx);
        Y.Impulse(dvy);
    }

    public void Reset(double x, double y, double vx, double vy)
    {
        X.Reset(x, vx);
        Y.Reset(y, vy);
    }

    public bool Step(SpringSpec spring, double dt)
    {
        bool movedX = X.Step(spring, dt);
        bool movedY = Y.Step(spring, dt);
        return movedX || movedY;
    }

    public void SetTargetWithMotion(double x, double y, bool motionEnabled)
    {
        X.SetTargetWithMotion(x, motionEnabled);
        Y.SetTargetWithMotion(y, motionEnabled);
    }
}

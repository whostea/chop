namespace Chop;

/// <summary>Frame-rate independent easing helpers (the FInterpTo / spring family).</summary>
static class Anim
{
    /// <summary>Set whenever something is still moving, so the window keeps rendering frames.</summary>
    public static bool Busy;

    /// <summary>Exponential approach (FInterpTo): covers the same fraction of the distance per second at any frame rate.</summary>
    public static float To(float cur, float target, float speed, float dt)
    {
        float d = target - cur;
        if (Math.Abs(d) < 1e-4f) return target;
        Busy = true;
        return cur + d * (1 - MathF.Exp(-speed * dt));
    }

    public static double To(double cur, double target, double speed, double dt, double eps = 1e-6)
    {
        double d = target - cur;
        if (Math.Abs(d) < eps) return target;
        Busy = true;
        return cur + d * (1 - Math.Exp(-speed * dt));
    }
}

/// <summary>
/// Damped spring towards a target. K is stiffness, D the damping ratio:
/// 1 = critically damped (no overshoot), below 1 = bouncy.
/// </summary>
sealed class Spring
{
    public float X, V, T;
    public float K, D;

    public Spring(float x = 0, float k = 300, float d = 1) { X = T = x; K = k; D = d; }

    public void Snap(float x) { X = T = x; V = 0; }

    public float Step(float dt)
    {
        if (X == T && V == 0) return X;
        float c = 2 * D * MathF.Sqrt(K);
        // Semi-implicit Euler with small substeps stays stable for stiff springs and long frames.
        int n = Math.Clamp((int)MathF.Ceiling(dt * 480), 1, 48);
        float h = dt / n;
        for (int i = 0; i < n; i++)
        {
            V += (K * (T - X) - c * V) * h;
            X += V * h;
        }
        float scale = Math.Max(1f, Math.Abs(T));
        if (Math.Abs(T - X) < 1e-3f * scale && Math.Abs(V) < 1e-2f * scale) { X = T; V = 0; }
        else Anim.Busy = true;
        return X;
    }

    /// <summary>Set the target and advance one frame.</summary>
    public float To(float target, float dt) { T = target; return Step(dt); }
}

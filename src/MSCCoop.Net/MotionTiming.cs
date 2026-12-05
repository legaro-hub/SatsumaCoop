using System;

namespace MSCCoop.Net;

// Shared by the actual player and carried-object sample paths. Guard time before dividing:
// a clock rebase can make a new cadence tick have the same timestamp as the previous sample.
public static class MotionTiming
{
    public static Vec3 EstimateVelocity(Vec3 displacement, double elapsed)
    {
        if (double.IsNaN(elapsed) || double.IsInfinity(elapsed) || elapsed <= 0) return default;
        var dt = (float)elapsed;
        if (float.IsNaN(dt) || float.IsInfinity(dt) || dt <= 0) return default;
        var velocity = new Vec3(displacement.X / dt, displacement.Y / dt, displacement.Z / dt);
        if (!Finite(velocity.X) || !Finite(velocity.Y) || !Finite(velocity.Z)) return default;
        return velocity;
    }

    static bool Finite(float value) => !float.IsNaN(value) && !float.IsInfinity(value);
}

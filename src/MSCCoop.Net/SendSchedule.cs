using System;

namespace MSCCoop.Net;

// A phase-preserving timer for one fresh state send per frame. Missed ticks are skipped,
// never replayed as stale catch-up packets. Callers use a fixed positive interval.
public struct SendSchedule
{
    const double Tolerance = 1e-9;
    bool started;
    double next;
    double last;

    public void Clear()
    {
        started = false;
        next = last = 0;
    }

    public bool TryAdvance(double time, double interval)
    {
        if (!Finite(time) || time < 0 || !Finite(interval) || interval <= 0) return false;
        var following = time + interval;
        if (!Finite(following) || following <= time) return false;
        if (!started)
        {
            started = true;
            last = time;
            next = following;
            return true;
        }
        if (time < last)
        {
            // Clock resync must not replay old deadlines or send a duplicate immediately.
            last = time;
            next = following;
            return false;
        }
        last = time;
        if (time + Tolerance < next) return false;
        var missed = Math.Floor(Math.Max(0, time - next + Tolerance) / interval);
        next += (missed + 1) * interval;
        if (!Finite(next) || next <= time) next = following;
        return true;
    }

    static bool Finite(double value) => !double.IsNaN(value) && !double.IsInfinity(value);
}

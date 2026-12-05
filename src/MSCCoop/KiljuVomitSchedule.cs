using System;

namespace MSCCoop;

// First completed alcoholic kilju bottle arms exactly two delayed episodes.
// The runtime owns the visual episode duration; sleeping is deliberately not a blocker.
sealed class KiljuVomitSchedule
{
    readonly Random random;
    public KiljuVomitSchedule(Random random)
    {
        if (random == null) throw new ArgumentNullException("random");
        this.random = random;
    }
    public bool Armed { get; private set; }
    public bool Active { get; private set; }
    public int Remaining { get; private set; }
    public int Started { get; private set; }
    public double DueAt { get; private set; }
    double lastTime;
    bool hasTime;
    static bool Finite(double value) => !double.IsNaN(value) && !double.IsInfinity(value);
    int Delay() => random.Next(30, 181);
    public bool CompleteBottle(double now)
    {
        if (Armed || !Finite(now) || now < 0) return false;
        Armed = true; Remaining = 2; Active = false; Started = 0;
        DueAt = now + Delay(); lastTime = now; hasTime = true; return true;
    }
    // Returns the blocked time so a visible episode can pause too. Countdown
    // and effects pause for death/knockout, never for cooperative sleep.
    public double Advance(double now, bool blocked)
    {
        if (!Armed || !Finite(now) || now < 0) return 0;
        if (!hasTime || now < lastTime) { lastTime = now; hasTime = true; return 0; }
        double elapsed = now - lastTime; lastTime = now;
        if (!blocked) return 0;
        if (!Active && Remaining > 0) DueAt += elapsed;
        return elapsed;
    }
    public bool TryStart(double now, bool blocked, bool otherEpisode)
    {
        if (!Armed || Active || Remaining == 0 || blocked || otherEpisode || !Finite(now) || now < 0 || now < DueAt) return false;
        Active = true; Remaining--; Started++; DueAt = double.PositiveInfinity; lastTime = now; hasTime = true; return true;
    }
    public bool Finish(double now)
    {
        if (!Active || !Finite(now) || now < 0) return false;
        Active = false; DueAt = Remaining > 0 ? now + Delay() : double.PositiveInfinity;
        lastTime = now; hasTime = true; return true;
    }
    public void Reset()
    {
        Armed = Active = hasTime = false; Remaining = Started = 0; DueAt = lastTime = 0;
    }
}

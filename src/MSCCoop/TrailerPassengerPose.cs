using System;
using MSCCoop.Net;

namespace MSCCoop;

// FLATBED's floor top is Bed-local Y=.11094. The anchor stays nine millimetres
// above it; leaning/crouching changes the eyes, never the two planted foot spots.
static class TrailerPassengerPose
{
    public const float DeckY = .12f, StandingEyes = 1.42f, CrouchDrop = .70f, LeanReach = .28f;
    public const float SeatX = .60f, SeatZ = 1.80f, FootHalfWidth = .18f;
    public static bool IsTrailer(string name) { return name == "FLATBED"; }
    public static Vec3 Feet(byte index) { return new Vec3(index == 0 ? -SeatX : SeatX, DeckY, SeatZ); }
    public static Vec3 Eyes(byte index, float crouch, Vec3 lean)
    {
        var feet = Feet(index); crouch = Unit(crouch);
        lean.Y = 0;
        if (!Finite(lean.X) || !Finite(lean.Z)) lean = default(Vec3);
        float length = lean.Magnitude;
        if (length > LeanReach) lean = lean * (LeanReach / length);
        return feet + new Vec3(lean.X, StandingEyes - CrouchDrop * crouch, lean.Z);
    }
    public static byte Index(Vec3 eyes) { return eyes.X >= 0 ? (byte)1 : (byte)0; }
    public static Vec3 ClampEyes(Vec3 eyes)
    {
        var index = Index(eyes); var feet = Feet(index);
        return Eyes(index, Crouch(eyes), new Vec3(eyes.X - feet.X, 0, eyes.Z - feet.Z));
    }
    public static float Crouch(Vec3 eyes) { return Unit((DeckY + StandingEyes - eyes.Y) / CrouchDrop); }
    public static Vec3 Lean(Vec3 eyes)
    {
        var clamped = ClampEyes(eyes); var feet = Feet(Index(clamped));
        return new Vec3(clamped.X - feet.X, 0, clamped.Z - feet.Z);
    }
    public static float Approach(float value, float target, float seconds, float speed)
    {
        if (!Finite(value)) value = 0;
        if (!Finite(target)) target = 0;
        if (!Finite(seconds) || seconds < 0 || !Finite(speed) || speed < 0) return value;
        float step = Math.Min(seconds, .1f) * speed;
        return value < target ? Math.Min(value + step, target) : Math.Max(value - step, target);
    }
    static float Unit(float value) { return !Finite(value) ? 0 : Math.Max(0, Math.Min(1, value)); }
    static bool Finite(float value) { return !float.IsNaN(value) && !float.IsInfinity(value); }
}

// Native input mapping: Crouch cycles three heights; ReachLeft is the game's
// held forward lean. This state never consumes walking axes or changes mouse look.
sealed class TrailerPassengerMotion
{
    public int CrouchLevel { get; private set; }
    public float Crouch { get; private set; }
    public float Lean { get; private set; }
    public void Reset() { CrouchLevel = 0; Crouch = Lean = 0; }
    public void Advance(float seconds, bool crouchDown, bool reachHeld, bool jumpDown)
    {
        if (crouchDown) CrouchLevel = (CrouchLevel + 1) % 3;
        if (jumpDown) CrouchLevel = 0;
        Crouch = TrailerPassengerPose.Approach(Crouch, CrouchLevel * .5f, seconds, 3.34f);
        Lean = TrailerPassengerPose.Approach(Lean, reachHeld ? 1 : 0, seconds, 3.34f);
    }
}

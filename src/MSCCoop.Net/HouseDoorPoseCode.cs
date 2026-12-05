using System;

namespace MSCCoop.Net;

// Settled door rotations are sampled from the same native clips on every peer.
// Quantization avoids treating insignificant floating-point noise as a repair.
public static class HouseDoorPoseCode
{
    const int Bits = 10;
    const int Steps = (1 << Bits) - 1;
    public static bool Valid(ulong value) => (value >> (1 + 4 * Bits)) == 0;

    public static bool TryEncode(bool open, float x, float y, float z, float w, out ulong value)
    {
        value = 0;
        if (!Finite(x) || !Finite(y) || !Finite(z) || !Finite(w)) return false;
        double length = Math.Sqrt((double)x*x + (double)y*y + (double)z*z + (double)w*w);
        if (length < .5 || length > 2) return false;
        // q and -q represent the same rotation, including 180-degree endpoints.
        double sign = w < 0 || w == 0 && (z < 0 || z == 0 && (y < 0 || y == 0 && x < 0)) ? -1 : 1;
        double scale = sign / length;
        value = open ? 1UL : 0UL;
        value |= Quantize(x*scale) << 1;
        value |= Quantize(y*scale) << (1+Bits);
        value |= Quantize(z*scale) << (1+2*Bits);
        value |= Quantize(w*scale) << (1+3*Bits);
        return true;
    }

    static ulong Quantize(double component) => (ulong)Math.Max(0, Math.Min(Steps,
        (int)Math.Round((component + 1) * .5 * Steps, MidpointRounding.AwayFromZero)));
    static bool Finite(float value) => !float.IsNaN(value) && !float.IsInfinity(value);
}

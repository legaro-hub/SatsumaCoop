using System;
namespace MSCCoop;

// Personal stress only. Existing native gains and relief keep their own writers.
static class CompanyStressMath
{
    public const float FullDistance = 100f, OuterDistance = 200f;
    public const float PerPeerPerSecond = .08f, MaxStep = .25f, PoseLifetime = 6f, MaxTotalWeight = 4f;
    public static bool Finite(float value) => !float.IsNaN(value) && !float.IsInfinity(value);
    public static float Weight(float distance)
    {
        if (!Finite(distance) || distance < 0 || distance >= OuterDistance) return 0;
        return distance <= FullDistance ? 1 : (OuterDistance - distance) / (OuterDistance - FullDistance);
    }
    public static float Multiplier(float peerStress)
    {
        if (!Finite(peerStress)) return 1;
        float x = Math.Max(0, Math.Min(100f, peerStress)) / 100f;
        return 1 + x * x * (3 - 2 * x);
    }
    public static float WeightedPeer(float distance, float peerStress) => Weight(distance) * Multiplier(peerStress);
    public static float Rate(float totalWeight) => !Finite(totalWeight) || totalWeight <= 0 ? 0 : Math.Min(MaxTotalWeight, totalWeight) * PerPeerPerSecond;
    public static float Gain(float totalWeight, float deltaTime)
    {
        if (!Finite(totalWeight) || !Finite(deltaTime) || totalWeight <= 0 || deltaTime <= 0) return 0;
        return Rate(totalWeight) * Math.Min(MaxStep, deltaTime);
    }
    public static float Add(float current, float amount)
    {
        if (!Finite(current) || !Finite(amount) || amount <= 0) return current;
        return Math.Max(current, Math.Min(100f, current + amount));
    }
}

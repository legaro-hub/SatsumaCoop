using UnityEngine;

namespace MSCCoop;

// First placement only. The existing upper capsule sweep remains necessary for
// static obstacles; these spheres cover its otherwise untested lower band.
static class MopedSpawnClearance
{
    public static bool IsClear(Vector3 floor, Quaternion yawRotation, Transform original)
    {
        if (original == null) return false;
        var center = floor + Vector3.up * .25f;
        var forward = yawRotation * Vector3.forward * .55f;
        for (int i = -1; i <= 1; i++)
        {
            var hits = Physics.OverlapSphere(center + forward * i, .75f);
            if (hits == null) return false;
            foreach (var hit in hits)
                if (hit != null && !hit.isTrigger && hit.attachedRigidbody != null && !hit.transform.IsChildOf(original))
                    return false;
        }
        return true;
    }
}

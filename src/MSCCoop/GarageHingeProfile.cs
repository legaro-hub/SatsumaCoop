using System;
using UnityEngine;
namespace MSCCoop;

// Native level2 has two sibling door/contact-pivot pairs, not a child pivot
// beneath the connected body. The serialized closed rotations are identity.
// This profile only recognizes that authored frame; it never mutates physics.
internal static class GarageHingeProfile
{
    const string ParentPath = "YARD/Building/Garage/GarageDoors";
    const float Epsilon = .0001f;
    static bool Finite(float value) => !float.IsNaN(value) && !float.IsInfinity(value);
    static bool Near(float value, float expected) => Finite(value) && Math.Abs(value - expected) <= Epsilon;
    static bool Near(Vector3 value, Vector3 expected) => Near(value.x, expected.x) && Near(value.y, expected.y) && Near(value.z, expected.z);
    static bool Identity(Quaternion value) => Near(value.x, 0) && Near(value.y, 0) && Near(value.z, 0) && Near(Math.Abs(value.w), 1);
    static string PathOf(Transform value)
    { string path = value.name; for (var parent = value.parent; parent != null; parent = parent.parent) path = parent.name + "/" + path; return path; }
    internal static bool TryGetClosedWorldRotation(HingeJoint joint, Rigidbody body, Rigidbody anchor, out Quaternion rotation)
    {
        rotation = Quaternion.identity;
        if (joint == null || body == null || anchor == null || joint.gameObject != body.gameObject || joint.connectedBody != anchor) return false;
        var parent = body.transform.parent;
        if (parent == null || anchor.transform.parent != parent || PathOf(parent) != ParentPath || !anchor.isKinematic || anchor.useGravity) return false;
        bool left = body.gameObject.name == "DoorLeft", right = body.gameObject.name == "DoorRight";
        if (!left && !right || anchor.gameObject.name != (left ? "ContactPivotLeft" : "ContactPivotRight")) return false;
        if (!Near(joint.axis, Vector3.forward) || !Near(joint.anchor, Vector3.zero) || !Near(joint.connectedAnchor, Vector3.zero) ||
            !joint.useLimits || joint.useMotor || joint.useSpring) return false;
        var limits = joint.limits;
        if (!Near(limits.min, left ? 0 : -100) || !Near(limits.max, left ? 100 : 0)) return false;
        if (!Identity(anchor.transform.localRotation) || !Near(anchor.transform.localScale, Vector3.one) || !Near(body.transform.localScale, Vector3.one)) return false;
        // Body.localRotation can already contain the native saved open angle.
        // ContactPivot and BODY share a parent and authored identity rotation.
        var closed = parent.rotation;
        float length = closed.x * closed.x + closed.y * closed.y + closed.z * closed.z + closed.w * closed.w;
        if (!Finite(length) || length < .98f || length > 1.02f) return false;
        rotation = closed; return true;
    }
}

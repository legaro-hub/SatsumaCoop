using System.Collections.Generic;
using MSCCoop.Net;
using UnityEngine;

namespace MSCCoop;

sealed partial class ObjectSync
{
    sealed class NativeLogUse
    {
        public Session Session;
        public int UntilStep;
        public ushort OwnerSequence;
        public uint ClaimSequence;
    }
    readonly Dictionary<NetObject, NativeLogUse> nativeLogUses = new();

    // An ordinary unheld claim: the native axe never pretends that the log is in a hand.
    // Attached children share the canonical epoch but must also have actually left proxy physics.
    public bool PrepareNativeLogCut(GameObject rootObject, GameObject halfObject)
    {
        if (!Active || !worldReady || rootObject == null || halfObject == null) return false;
        var root = registry.Find(rootObject); var half = registry.Find(halfObject);
        var rootBody = rootObject.GetComponent<Rigidbody>(); var halfBody = halfObject.GetComponent<Rigidbody>();
        var joint = halfObject.GetComponent<FixedJoint>();
        if (root == null || half == null || root.FixedAnchor || root.HostControlled || root.AttachedTo != null ||
            root.Owner.Held || rootBody == null || halfBody == null || joint == null || joint.connectedBody != rootBody)
            return false;
        if (authority.TryGetClaim(root.Id, out var before) && before.Held) return false;
        if (!nativeLogUses.TryGetValue(root, out var use) || use.Session != session)
            nativeLogUses[root] = use = new NativeLogUse { Session = session };
        bool hadClaim = authority.TryGetClaim(root.Id, out before);
        ClaimForUse(root);
        if (!hadClaim && authority.TryGetClaim(root.Id, out var claim) && !claim.Held) use.ClaimSequence = claim.RequestSequence;
        use.UntilStep = fixedStep + 3; use.OwnerSequence = root.Owner.Seq;
        if (root.Owner.Owner == Local && !root.Owner.Held) root.RestSteps = 0;
        return IsPhysicsWriterReady(root) && IsPhysicsWriterReady(half) && half.AttachedTo == root &&
            !root.Pending && !half.Pending && !root.Proxy && !half.Proxy && !rootBody.isKinematic && !halfBody.isKinematic;
    }

    public void CancelNativeLogCut(GameObject rootObject)
    {
        if (rootObject == null) return;
        var root = registry.Find(rootObject);
        if (root == null || !nativeLogUses.TryGetValue(root, out var use)) return;
        nativeLogUses.Remove(root);
        // A subsequent real pickup has a different request token and must survive cancellation.
        if (use.Session == session && use.ClaimSequence != 0 && authority.TryGetClaim(root.Id, out var claim) &&
            !claim.Held && claim.RequestSequence == use.ClaimSequence) CancelLocalClaim(root);
    }

    bool NativeLogCutKeepsRest(NetObject obj)
    {
        if (!nativeLogUses.TryGetValue(obj, out var use)) return false;
        if (use.Session != session || fixedStep > use.UntilStep || obj.Owner.Seq != use.OwnerSequence ||
            obj.Owner.Owner != Local || obj.Owner.Held)
        { nativeLogUses.Remove(obj); return false; }
        return true;
    }
}

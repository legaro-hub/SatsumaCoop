using System;
using System.Collections.Generic;
using UnityEngine;
namespace MSCCoop;

// A loose load is simulated with its actual supporting carrier. No transform parenting,
// joints or attachment data are introduced. Only the host chooses a load's physics writer.
sealed class CargoSupportAuthority
{
    const float MaxGap = .25f, Penetration = .12f;
    const int MissLimit = 3;
    sealed class Binding { public NetObject Carrier; public int Misses; }
    readonly Dictionary<NetObject, Binding> bindings = new();
    public void Clear() => bindings.Clear();
    public void Remove(NetObject cargo) { if (cargo != null) bindings.Remove(cargo); }
    internal static bool IsCarrierName(string name) => name == "BOAT" || name == "FLATBED";
    internal static bool SurfaceSupports(float normalY, float bottomGap) =>
        !float.IsNaN(normalY) && !float.IsInfinity(normalY) && !float.IsNaN(bottomGap) && !float.IsInfinity(bottomGap) &&
        normalY > .5f && bottomGap >= -Penetration && bottomGap <= MaxGap;
    internal static byte EffectiveOwner(byte owner) => owner == MSCCoop.Net.Ownership.NoOwner ? (byte)0 : owner;
    internal static bool TryTransfer(MSCCoop.Net.Ownership table, uint id, byte actor, out MSCCoop.Net.OwnerInfo owner)
    {
        owner = table.Get(id);
        if (actor >= MSCCoop.Net.Protocol.MaxPlayers || owner.Held || owner.Owner == actor) return false;
        if (owner.IsOwned && !table.Release(id, owner.Owner, out _)) return false;
        return table.TryClaim(id, actor, false, out owner);
    }
    public static bool Eligible(NetObject cargo) => ReplicaCollisionGuard.Eligible(cargo) && !cargo.Owner.Held &&
        cargo.Go.name != "FLATBED" && cargo.Go.activeInHierarchy &&
        (cargo.Proxy || cargo.Go.GetComponent<Rigidbody>() is { isKinematic: false });
    public bool IsBound(NetObject cargo) => bindings.ContainsKey(cargo);
    public bool Observe(NetObject cargo, NetObject support, out NetObject carrier)
    {
        carrier = null;
        if (!Eligible(cargo)) { Remove(cargo); return false; }
        if (support != null)
        {
            if (!bindings.TryGetValue(cargo, out var item)) bindings[cargo] = item = new Binding();
            item.Carrier = support; item.Misses = 0; carrier = support; return true;
        }
        if (bindings.TryGetValue(cargo, out var previous))
        {
            if (previous.Carrier?.Go != null && ++previous.Misses < MissLimit) { carrier = previous.Carrier; return true; }
            bindings.Remove(cargo);
        }
        return false;
    }
    public bool TryFind(NetObject cargo, Bounds bounds, ObjectRegistry registry, out NetObject carrier)
    {
        carrier = null;
        if (!Eligible(cargo)) return false;
        // Cast from inside the cargo's bounds and skip its shapes. The nearest other solid
        // surface must be the floor, not a vehicle intersecting an AABB from the side.
        var origin = bounds.center + Vector3.up * .01f;
        float remaining = bounds.extents.y + MaxGap + .02f;
        var ownBody = cargo.Go.GetComponent<Rigidbody>();
        RaycastHit floor = default; bool found = false;
        // Unity 5.0 has no RaycastNonAlloc. Bounded repeated nearest-hit rays avoid
        // allocating RaycastAll arrays and never cross an unrelated solid surface.
        for (int attempt = 0; attempt < 8 && remaining > 0; attempt++)
        {
            if (!Physics.Raycast(origin, Vector3.down, out var hit, remaining)) return false;
            var collider = hit.collider;
            if (collider == null || hit.distance < 0 || float.IsNaN(hit.distance) || float.IsInfinity(hit.distance)) return false;
            if (collider.enabled && !collider.isTrigger && collider.attachedRigidbody != ownBody) { floor = hit; found = true; break; }
            float advance = hit.distance + .001f;
            origin += Vector3.down * advance; remaining -= advance;
        }
        if (!found) return false;
        if (!SurfaceSupports(floor.normal.y, bounds.min.y - floor.point.y)) return false;
        var body = floor.collider.attachedRigidbody;
        if (body == null) return false;
        var obj = registry.Find(body.gameObject);
        while (obj?.AttachedTo != null) obj = obj.AttachedTo;
        if (obj == null || obj == cargo || !(obj.IsVehicle || IsCarrierName(obj.Go.name))) return false;
        carrier = obj; return true;
    }
    public bool Seed(NetObject cargo, NetObject carrier)
    {
        if (!Eligible(cargo) || carrier?.Go == null) return false;
        var body = cargo.Go.GetComponent<Rigidbody>(); var support = carrier.Go.GetComponent<Rigidbody>();
        if (body == null || body.isKinematic || support == null) return false;
        var velocity = support.GetPointVelocity(body.worldCenterOfMass); var angular = support.angularVelocity;
        if (!Finite(velocity) || !Finite(angular) || velocity.sqrMagnitude > 150 * 150 || angular.sqrMagnitude > 100 * 100) return false;
        body.velocity = velocity; body.angularVelocity = angular; body.WakeUp(); return true;
    }
    static bool Finite(Vector3 v) => !float.IsNaN(v.x) && !float.IsInfinity(v.x) && !float.IsNaN(v.y) && !float.IsInfinity(v.y) && !float.IsNaN(v.z) && !float.IsInfinity(v.z);
}

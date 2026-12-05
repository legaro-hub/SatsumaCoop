using System.Collections.Generic;

namespace MSCCoop;

partial class ObjectSync
{
    sealed class NativeDrop { public int AfterStep; public UnityEngine.Rigidbody Body; }
    readonly Dictionary<NetObject, NativeDrop> nativeDrops = new();
    readonly List<NetObject> dueNativeDrops = new();

    void QueueNativeDrop(NetObject obj)
    {
        if (obj.Owner.Owner != Local) { CancelLocalClaim(obj); return; }
        // AddForce is integrated by PhysX after FixedUpdate. Keep the existing
        // sole writer through one solver step before capturing the final seed.
        if (IsPhysicsWriterReady(obj) && Body(obj) != null && obj.AttachedTo == null)
        {
            if (!nativeDrops.ContainsKey(obj)) nativeDrops[obj] = new NativeDrop { AfterStep = fixedStep + 2, Body = Body(obj) };
            return;
        }
        Claim(obj, held: false);
    }

    void NativeDropFixedUpdate()
    {
        dueNativeDrops.Clear();
        foreach (var pair in nativeDrops)
            if (fixedStep >= pair.Value.AfterStep) dueNativeDrops.Add(pair.Key);
        foreach (var obj in dueNativeDrops)
        {
            if (obj.Go == null || registry.Find(obj.Id) != obj || obj.AttachedTo != null ||
                obj.Owner.Owner != Local || !obj.Owner.Held)
            {
                nativeDrops.Remove(obj);
                continue;
            }
            // Unequipping an item re-enters Set pivot 2 and can renew its held claim.
            // A drop during that transaction must survive until its grant is ready.
            // A new native pickup/death/scene change cancels this ticket separately.
            var body = Body(obj);
            if (body != null && !ReferenceEquals(body, nativeDrops[obj].Body)) { nativeDrops.Remove(obj); continue; }
            if (body == null || !IsPhysicsWriterReady(obj)) continue;
            nativeDrops.Remove(obj);
            Claim(obj, held: false);
        }
        dueNativeDrops.Clear();
    }

    void CancelNativeDrop(NetObject obj) => nativeDrops.Remove(obj);
    void ClearNativeDrops() { nativeDrops.Clear(); dueNativeDrops.Clear(); }
}

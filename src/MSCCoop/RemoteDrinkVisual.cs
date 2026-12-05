using System;
using System.Collections.Generic;
using UnityEngine;

namespace MSCCoop;

// Render-only hand props. No native Use/Drink actions or personal needs are replayed.
sealed class RemoteDrinkVisual : IDisposable
{
    sealed class Shown { public GameObject Object; public Transform Hand; public byte Kind; public double Until; }
    readonly Dictionary<ulong, Shown> shown = new();
    readonly List<ulong> remove = new();
    public Func<ulong, Transform> RemoteHand { get; set; }
    public int Created { get; private set; }
    public int MissingHand { get; private set; }
    public int Count => shown.Count;

    public void Show(ulong actor, byte kind, double until)
    {
        if (actor == 0 || kind > 3) return;
        if (kind == 0) { Remove(actor); return; }
        var hand = RemoteHand == null ? null : RemoteHand(actor);
        if (hand == null) { MissingHand++; return; }
        Shown item;
        if (shown.TryGetValue(actor, out item) && (item.Object == null || item.Hand != hand || item.Kind != kind)) { Remove(actor); item = null; }
        if (item == null)
        {
            var prop = MenuAvatarAsset.CreateProp(kind == 1 ? "beer_bottle" : kind == 2 ? "shot_glass" : "coffee_cup", hand);
            if (prop == null) return;
            prop.name = "SatsumaCoop Drink " + actor;
            prop.transform.localPosition = new Vector3(.02f, .01f, .035f);
            prop.transform.localRotation = Quaternion.Euler(0, 0, 90);
            item = new Shown { Object = prop, Hand = hand, Kind = kind }; shown.Add(actor, item); Created++;
        }
        item.Until = until;
    }
    public void Update(double now)
    {
        remove.Clear();
        foreach (var pair in shown)
            if (pair.Value.Object == null || pair.Value.Hand == null || now >= pair.Value.Until) remove.Add(pair.Key);
        foreach (var actor in remove) Remove(actor);
    }
    public void Remove(ulong actor)
    {
        Shown item;
        if (!shown.TryGetValue(actor, out item)) return;
        if (item.Object != null) UnityEngine.Object.Destroy(item.Object);
        shown.Remove(actor);
    }
    public void Dispose()
    {
        foreach (var pair in shown) if (pair.Value.Object != null) UnityEngine.Object.Destroy(pair.Value.Object);
        shown.Clear(); remove.Clear();
    }
}

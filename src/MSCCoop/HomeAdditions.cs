using System;
using HutongGames.PlayMaker;
using UnityEngine;
using MSCLoader;
namespace MSCCoop;

static class HomeAdditions
{
    internal static Transform Find(string path)
    {
        foreach (Transform t in Resources.FindObjectsOfTypeAll(typeof(Transform)))
            if (t != null && t.gameObject.hideFlags == HideFlags.None && PathOf(t) == path) return t;
        return null;
    }
    static string PathOf(Transform t) => t.parent == null ? t.name : PathOf(t.parent) + "/" + t.name;
    public static void Ensure()
    {
        AddBed("YARD/Building/LIVINGROOM/sofa_wood/sofa_pillow", "Сон на диване");
        // The parents' bed remains non-interactive, as in the original game.
        AddTesterCredit();
    }
    static void AddBed(string targetPath, string name)
    {
        var target = Find(targetPath); if (target == null || target.Find(name) != null) return;
        var source = Find("YARD/Building/BEDROOM1/LOD_bedroom1/Sleep");
        var sourceBed = Find("YARD/Building/BEDROOM1/boybed");
        if (source == null || sourceBed == null) return;
        var trigger = source.Find("SleepTrigger");
        if (trigger == null || trigger.GetComponent<PlayMakerFSM>() == null) return;
        var targetBoxes = target.GetComponents<BoxCollider>(); if (targetBoxes.Length == 0) return;
        // First sofa box is the cushion; the other is the tall backrest.
        var bounds = targetBoxes[0].bounds; var targetAnchor = new Vector3(bounds.center.x, bounds.max.y, bounds.center.z);
        var renderers = sourceBed.GetComponentsInChildren<Renderer>(true);
        if (renderers.Length == 0) return;
        var original = renderers[0].bounds; foreach (var renderer in renderers) original.Encapsulate(renderer.bounds);
        var sourceAnchor = new Vector3(original.center.x, original.max.y, original.center.z);
        var rotation = target.rotation * Quaternion.Inverse(sourceBed.rotation);
        var clone = (GameObject)UnityEngine.Object.Instantiate(source.gameObject);
        clone.SetActive(false); clone.name = name;
        clone.transform.SetParent(target, true);
        clone.transform.rotation = rotation * source.rotation;
        clone.transform.position = targetAnchor + rotation * (source.position - sourceAnchor);
        var fsm = clone.transform.Find("SleepTrigger").GetComponent<PlayMakerFSM>();
        // Instantiate remaps references inside the cloned sleep hierarchy. Player/clock remain
        // references to the local native objects; no physical bed or player is duplicated.
        var pivot = fsm.FsmVariables.FindFsmGameObject("AnimPivot"); if (pivot != null) pivot.Value = clone.transform.Find("AnimPivot").gameObject;
        foreach (var state in fsm.FsmStates)
            foreach (var action in state.Actions)
                if (action is HutongGames.PlayMaker.Actions.SetStringValue set && set.stringValue.Value == "SLEEP") set.stringValue.Value = "СПАТЬ";
        clone.SetActive(true);
        ModConsole.Print("Кооператив: добавлено место для сна — " + name + ".");
    }
    static void AddTesterCredit()
    {
        var memorial = Find("PERAJARVI/CHURCH/LOD/memorial");
        if (memorial == null) return;
        // Name 1 is the lowest name on the main face (Toni Erkkilä). Name 21
        // is the separate IN MEMORY OF TESTERS motto on the lower stone.
        var reference = memorial.Find("Name 1");
        if (reference == null || reference.GetComponent<TextMesh>() == null) return;
        var bottom = -.08f; // Native line height fallback while the church LOD is inactive.
        foreach (var native in memorial.GetComponentsInChildren<TextMesh>(true))
        {
            var t = native.transform;
            if (t.parent != memorial || !(t.name == "Name" || t.name.StartsWith("Name ", StringComparison.Ordinal))) continue;
            if (Quaternion.Angle(t.rotation, reference.rotation) > 1f ||
                Mathf.Abs(Vector3.Dot(t.position - reference.position, reference.forward)) > .025f) continue;
            bottom = Mathf.Min(bottom, reference.InverseTransformPoint(t.position).y - .08f);
            var renderer = native.GetComponent<Renderer>();
            if (renderer == null || renderer.bounds.size.sqrMagnitude < 1e-8f) continue;
            var bounds = renderer.bounds;
            for (var corner = 0; corner < 8; corner++)
            {
                var point = bounds.center + new Vector3((corner & 1) == 0 ? -bounds.extents.x : bounds.extents.x,
                    (corner & 2) == 0 ? -bounds.extents.y : bounds.extents.y,
                    (corner & 4) == 0 ? -bounds.extents.z : bounds.extents.z);
                bottom = Mathf.Min(bottom, reference.InverseTransformPoint(point).y);
            }
        }
        // Reuse the old mod label if Ensure is called again; original game names stay intact.
        var label = memorial.Find("SatsumaCoop testers") ?? memorial.Find("SatsumaCoop tester");
        var go = label == null ? new GameObject("SatsumaCoop testers") : label.gameObject;
        go.name = "SatsumaCoop testers";
        go.transform.SetParent(memorial, false);
        go.transform.localScale = reference.localScale;
        go.transform.rotation = reference.rotation;
        go.transform.position = reference.TransformPoint(new Vector3(0, bottom - .045f, -.003f));
        var text = go.GetComponent<TextMesh>() ?? go.AddComponent<TextMesh>();
        if (text.font == null) text.font = Font.CreateDynamicFontFromOSFont("Arial", 64);
        text.fontSize = 64; text.characterSize = .0065f; text.lineSpacing = 1.1f;
        text.anchor = TextAnchor.UpperCenter; text.alignment = TextAlignment.Center;
        text.text = "Тестеры коопа:\nДед Хасан\nDook'Aleys\nГовяжья Голова";
        text.color = new Color(.83f, .81f, .73f);
        go.GetComponent<Renderer>().sharedMaterial = text.font.material;
    }
}

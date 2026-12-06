using System.Collections.Generic;
using UnityEngine;

namespace MSCCoop;

// Render-only copies of the three native helmet meshes. Never instantiate the
// physical item: its Use/Paint/physics and local first-person Logic stay outside
// a remote avatar. Native meshes/textures are borrowed; materials are owned.
sealed class NativeHelmetVisual
{
    readonly Transform head;
    readonly Quaternion mountRotation;
    readonly List<Material> materials = new List<Material>();
    GameObject template, visual;
    int meshCount;
    public bool Visible => visual != null && visual.activeInHierarchy && meshCount == 3;
    public int MeshCount => visual == null ? 0 : meshCount;

    public NativeHelmetVisual(Transform head, Quaternion neutralFacing)
    {
        this.head = head;
        // The native shell uses +Z up and -Y forward (the visor faces -Y).
        // Calibrate against this avatar's neutral game-facing frame, rather
        // than copying the physical item's arbitrary lying/equipped rotation.
        mountRotation = head == null ? Quaternion.identity : Quaternion.Inverse(head.rotation) * neutralFacing * Quaternion.Euler(-90f, 0, 0);
    }

    static bool Part(Transform part)
    {
        if (part == null || part.GetComponent<MeshFilter>()?.sharedMesh == null) return false;
        var renderer = part.GetComponent<MeshRenderer>();
        if (renderer == null) return false;
        var source = renderer.sharedMaterials;
        if (source == null || source.Length == 0 || source.Length > 8) return false;
        foreach (var material in source) if (material == null) return false;
        return true;
    }

    public bool Set(GameObject nativePhysicalTemplateOrNull)
    {
        if (nativePhysicalTemplateOrNull != null && nativePhysicalTemplateOrNull == template && visual != null) return true;
        Clear();
        if (nativePhysicalTemplateOrNull == null) return true;
        if (head == null) return false;
        var source = nativePhysicalTemplateOrNull.transform;
        var shell = source.Find("helmet_shell"); var lining = source.Find("helmet_lining");
        var pivot = source.Find("VisorPivot"); var visor = source.Find("VisorPivot/helmet_visor");
        if (!Part(shell) || !Part(lining) || pivot == null || !Part(visor)) return false;
        bool complete = false;
        try
        {
            visual = NewObject("SatsumaCoop Remote Helmet", head);
            visual.SetActive(false);
            visual.transform.localPosition = Vector3.zero;
            visual.transform.localRotation = mountRotation;
            visual.transform.localScale = Vector3.one;
            CopyMesh(shell, visual.transform); CopyMesh(lining, visual.transform);
            var visorPivot = NewObject("VisorPivot", visual.transform);
            CopyTransform(pivot, visorPivot.transform);
            CopyMesh(visor, visorPivot.transform);
            template = nativePhysicalTemplateOrNull;
            visual.SetActive(true); complete = true; return true;
        }
        finally { if (!complete) Clear(); }
    }

    static GameObject NewObject(string name, Transform parent)
    {
        var go = new GameObject(name) { hideFlags = HideFlags.DontSave, layer = 0 };
        go.transform.SetParent(parent, false); return go;
    }
    static void CopyTransform(Transform source, Transform target)
    {
        target.localPosition = source.localPosition; target.localRotation = source.localRotation; target.localScale = source.localScale;
    }
    void CopyMesh(Transform source, Transform parent)
    {
        var copy = NewObject(source.name, parent); CopyTransform(source, copy.transform);
        copy.AddComponent<MeshFilter>().sharedMesh = source.GetComponent<MeshFilter>().sharedMesh;
        var renderer = copy.AddComponent<MeshRenderer>();
        var originals = source.GetComponent<MeshRenderer>().sharedMaterials;
        var owned = new Material[originals.Length];
        for (int i = 0; i < owned.Length; i++)
        {
            owned[i] = new Material(originals[i]) { hideFlags = HideFlags.DontSave };
            materials.Add(owned[i]);
        }
        renderer.sharedMaterials = owned; renderer.enabled = true; meshCount++;
    }
    void Clear()
    {
        if (visual != null) { visual.SetActive(false); Object.Destroy(visual); }
        visual = template = null; meshCount = 0;
        foreach (var material in materials) if (material != null) Object.Destroy(material);
        materials.Clear();
    }
    public void Dispose() => Clear();
}

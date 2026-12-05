using System;
using UnityEngine;

namespace MSCCoop;

// Copy only the original menu's English font/rendering, never its Continue FSM.
sealed class NativeMultiplayerEntry(Action opened)
{
    GameObject root;
    Transform gfx;
    Vector3 scale;
    BoxCollider hitbox;
    bool boundsReady;
    public bool Available => root != null;

    public void Update(bool visible)
    {
        if (root == null) Create();
        if (root == null) return;
        if (root.activeSelf != visible) root.SetActive(visible);
        if (!visible) return;
        if (!boundsReady)
        {
            var renderer = gfx.GetComponent<Renderer>();
            if (renderer == null || renderer.bounds.size.sqrMagnitude < .0000001f) return;
            var bounds = renderer.bounds;
            Vector3 min = new(float.MaxValue,float.MaxValue,float.MaxValue), max = new(float.MinValue,float.MinValue,float.MinValue);
            for (int i = 0; i < 8; i++)
            {
                Vector3 p = bounds.center + Vector3.Scale(bounds.extents,new Vector3((i&1)==0?-1:1,(i&2)==0?-1:1,(i&4)==0?-1:1));
                p = root.transform.InverseTransformPoint(p);
                min = Vector3.Min(min,p); max = Vector3.Max(max,p);
            }
            hitbox.center = (min+max)*.5f;
            hitbox.size = max-min+new Vector3(.012f,.008f,.012f);
            boundsReady = true;
        }
        var camera = Camera.main;
        bool hover = camera != null && Physics.Raycast(camera.ScreenPointToRay(Input.mousePosition),out var hit,100,1<<root.layer) && hit.collider == hitbox;
        gfx.localScale = scale * (hover ? .9f : 1f);
        if (hover && Input.GetMouseButtonDown(0)) opened();
    }

    void Create()
    {
        var buttons = GameObject.Find("Interface/Buttons");
        if (buttons == null) return;
        var continueTransform = buttons.transform.Find("ButtonContinue");
        var newGameTransform = buttons.transform.Find("ButtonNewgame");
        if (continueTransform == null || newGameTransform == null) return;
        var original = continueTransform.gameObject; var newGame = newGameTransform.gameObject;
        var front = continueTransform.Find("GFX");
        var text = front == null ? null : front.GetComponent<TextMesh>();
        if (text == null) foreach (var candidate in original.GetComponentsInChildren<TextMesh>(true))
            if (candidate.gameObject.name != "Shadow") { text = candidate; break; }
        if (text == null || text.font == null || text.GetComponent<Renderer>() == null) return;
        root = new GameObject("SatsumaCoop.ButtonMultiplayer"); root.layer = original.layer;
        root.transform.parent = original.transform.parent;
        root.transform.localPosition = original.transform.localPosition + new Vector3(0,Mathf.Abs(original.transform.localPosition.y-newGame.transform.localPosition.y),0);
        root.transform.localRotation = original.transform.localRotation;
        root.transform.localScale = original.transform.localScale;
        var copied = Copy(text,root.transform,"GFX");
        gfx = copied.transform; scale = gfx.localScale;
        foreach (var shadow in original.GetComponentsInChildren<TextMesh>(true))
            if (shadow != text) Copy(shadow,root.transform,"Shadow");
        hitbox = root.AddComponent<BoxCollider>();
        hitbox.size = new Vector3(.3f,.06f,.02f);
    }

    static TextMesh Copy(TextMesh source,Transform parent,string name)
    {
        var go = new GameObject(name); go.layer = parent.gameObject.layer; go.transform.parent = parent;
        go.transform.localPosition = source.transform.localPosition;
        go.transform.localRotation = source.transform.localRotation;
        go.transform.localScale = source.transform.localScale;
        var copy = go.AddComponent<TextMesh>();
        copy.font = source.font; copy.fontSize = source.fontSize; copy.characterSize = source.characterSize;
        copy.fontStyle = source.fontStyle; copy.anchor = source.anchor; copy.alignment = source.alignment;
        copy.lineSpacing = source.lineSpacing; copy.richText = source.richText; copy.color = source.color;
        copy.text = "MULTIPLAYER";
        copy.GetComponent<Renderer>().sharedMaterials = source.GetComponent<Renderer>().sharedMaterials;
        return copy;
    }

    public void Dispose() { if (root != null) UnityEngine.Object.Destroy(root); root = null; gfx = null; hitbox = null; boundsReady = false; }
}

using System;
using System.Collections.Generic;
using MSCCoop.Net;
using UnityEngine;

namespace MSCCoop;

// The original menu car, backdrop, paint and turntable remain native. Only
// render-only people and a grill are added; no native scripts are cloned.
sealed class CoopMenuScene(NetRunner runner)
{
    readonly MenuAvatarAsset.Model[] models = new MenuAvatarAsset.Model[Protocol.MaxPlayers];
    readonly byte[] looks = { 255, 255, 255 };
    readonly Transform[] hips = new Transform[Protocol.MaxPlayers];
    readonly string[] labels = new string[Protocol.MaxPlayers];
    readonly Dictionary<Renderer, bool> hidden = new();
    readonly Dictionary<Collider, bool> blocked = new();
    static readonly string[] ReplacedGroups = { "Interface/Buttons", "InterfaceActive/ColorButtonsNew", "Interface/Songs", "InterfaceActive/Mute", "Scene/Quad 7/images 0", "Scene/Quad 7/images 1", "Scene/Quad 7/images 2" };
    GameObject root, actors, grill;
    Transform car;
    Camera nativeCamera, camera;
    RenderTexture image;
    GUIStyle nameStyle, shadowStyle;
    Vector3 driverSeat, leftGrip, rightGrip, leftFoot, rightFoot;
    bool hasWheelContacts, hasPedalContacts;
    float groundY;
    int renderedFrame = -1;
    bool nativeVisible;
    public RenderTexture Image => image;

    public void Update()
    {
        if (root == null && !Build()) return;
        if (car == null || nativeCamera == null || camera == null) return;
        bool connected = runner.Active && runner.Session.State == SessionState.Connected;
        var profiles = runner.Profiles.Players;
        int role = 0;
        for (byte slot = 0; slot < models.Length; slot++)
        {
            bool present = connected ? runner.Session.Players[slot] != null : slot == 0;
            if (!present)
            {
                if (models[slot] != null) models[slot].Dispose();
                models[slot] = null; hips[slot] = null; looks[slot] = 255; labels[slot] = null; continue;
            }
            var profile = connected ? profiles[slot] : null;
            byte look = connected && slot != runner.Session.LocalSlot ? profile != null ? profile.Look : (byte)0 : runner.PlayerLook;
            string name = connected && slot != runner.Session.LocalSlot ? profile != null ? profile.Name : runner.Session.Players[slot].Name : runner.PlayerName;
            if (models[slot] == null || looks[slot] != look)
            {
                if (models[slot] != null) models[slot].Dispose();
                models[slot] = MenuAvatarAsset.Create(actors.transform, look);
                looks[slot] = look;
                hips[slot] = null;
                if (models[slot] != null)
                {
                    SetLayer(models[slot].Root,car.gameObject.layer);
                    foreach (var bone in models[slot].Root.GetComponentsInChildren<Transform>(true)) if (bone.name == "pelvis") { hips[slot] = bone; break; }
                }
            }
            if (models[slot] != null)
            {
                var t = models[slot].Root.transform;
                t.localPosition = role == 0 ? Vector3.zero : role == 1 ? new Vector3(.98f,groundY,.90f) : new Vector3(-1.35f,groundY,-.65f);
                t.localRotation = Quaternion.Euler(0,role == 0 ? 0 : 270,0);
                models[slot].SetRole(role == 0 ? 3 : role == 1 ? 4 : 0,Time.unscaledTime);
                if (role == 0 && hips[slot] != null)
                {
                    t.localPosition += driverSeat+new Vector3(0,models[slot].DriverSeatYOffset,0)-car.InverseTransformPoint(hips[slot].position);
                    if (hasWheelContacts) models[slot].ApplyDriverContacts(car.TransformPoint(leftGrip),car.TransformPoint(rightGrip),car.TransformPoint(leftFoot),car.TransformPoint(rightFoot),hasPedalContacts);
                }
            }
            role++;
            labels[slot] = name;
        }
        if (grill != null) grill.SetActive(role >= 3 && !nativeVisible);
        ApplyVisibility();
        camera.transform.position = nativeCamera.transform.position;
        camera.transform.rotation = nativeCamera.transform.rotation;
        camera.fieldOfView = nativeCamera.fieldOfView;
        camera.orthographicSize = nativeCamera.orthographicSize;
        if (renderedFrame != Time.frameCount)
        {
            renderedFrame = Time.frameCount;
            var activeTexture=RenderTexture.active;
            try { camera.Render(); }
            finally { RenderTexture.active=activeTexture; }
        }
    }

    bool Build()
    {
        var source = GameObject.Find("Scene/Car/MenuCar");
        nativeCamera = Camera.main;
        if (source == null || nativeCamera == null) return false;
        car = source.transform;
        // Bounds are measured in the original car's frame, including its native
        // scale. Seat placement therefore follows the actual menu upholstery.
        groundY = LocalBounds(source).min.y;
        var seat = car.Find("_Interior/seats_driver_bottom");
        if (seat != null)
        {
            var bounds = LocalBounds(seat.gameObject,false);
            // The pelvis is supported by the cushion after the native leg IK.
            // The curved upper spine clears both the seat back and the roof
            // on all six native bodies without changing their scale.
            driverSeat = new Vector3(bounds.center.x,bounds.max.y+.08f,bounds.center.z-.015f);
        }
        else driverSeat = new Vector3(-.35f,.45f,-.30f);
        BindDriverContacts();
        root = new GameObject("SatsumaCoop.MenuPreview");
        root.hideFlags = HideFlags.HideAndDontSave;
        var cameraObject = new GameObject("NativeMenuPreviewCamera");
        cameraObject.transform.SetParent(root.transform,false);
        camera = cameraObject.AddComponent<Camera>();
        camera.CopyFrom(nativeCamera); camera.enabled = false;
        camera.rect = new Rect(0,0,1,1);
        image = new RenderTexture(Screen.width,Screen.height,24,RenderTextureFormat.ARGB32) { hideFlags = HideFlags.HideAndDontSave };
        image.Create(); camera.targetTexture = image;
        actors = new GameObject("CoopMenuPeople");
        actors.hideFlags = HideFlags.HideAndDontSave;
        actors.transform.SetParent(car,false);
        grill = MenuAvatarAsset.CreateProp("grill",actors.transform);
        if (grill != null)
        {
            grill.transform.localPosition = new Vector3(-1.8f,groundY,-.65f);
            grill.transform.localRotation = Quaternion.Euler(0,180,0);
            SetLayer(grill,car.gameObject.layer); grill.SetActive(false);
        }
        foreach (var path in ReplacedGroups)
        {
            var group = GameObject.Find(path); if (group == null) continue;
            foreach (var renderer in group.GetComponentsInChildren<Renderer>(true)) if (!hidden.ContainsKey(renderer)) hidden[renderer] = renderer.enabled;
            if (path != "Interface/Buttons") foreach (var collider in group.GetComponentsInChildren<Collider>(true)) if (!blocked.ContainsKey(collider)) blocked[collider] = collider.enabled;
        }
        ApplyVisibility();
        return true;
    }

    void BindDriverContacts()
    {
        var wheel = car.Find("_Parts/steering/pivot/steering_column/steering_wheel 1");
        if (wheel != null && wheel.gameObject.activeInHierarchy && wheel.GetComponent<MeshFilter>()?.sharedMesh != null)
        {
            // Exact native rim plane and median radius, independent of the
            // steering mesh's authored rotation or the turntable's current yaw.
            var centre = wheel.TransformPoint(new Vector3(0,0,.034928f));
            var normal = wheel.TransformDirection(Vector3.forward).normalized;
            var across = Vector3.ProjectOnPlane(car.right,normal).normalized;
            var up = Vector3.Cross(normal,across).normalized;
            if (Vector3.Dot(up,car.up)<0) up = -up;
            float radius = Vector3.Distance(wheel.TransformPoint(new Vector3(.185f,0,.034928f)),centre);
            leftGrip = car.InverseTransformPoint(centre-across*(radius*.866f)+up*(radius*.5f)+normal*.015f);
            rightGrip = car.InverseTransformPoint(centre+across*(radius*.866f)+up*(radius*.5f)+normal*.015f);
            hasWheelContacts = radius>.05f && across.sqrMagnitude>.9f;
        }
        var clutch = car.Find("_Parts/steering/steering_column4");
        var throttle = car.Find("_Parts/steering/steering_column6");
        hasPedalContacts = clutch != null && throttle != null && clutch.gameObject.activeInHierarchy && throttle.gameObject.activeInHierarchy;
        if (hasPedalContacts)
        {
            // Native distal pad faces, excluding their long mounting levers.
            // These ankle-to-front-sole offsets retain the authored shoe pose.
            var leftContact = clutch.TransformPoint(new Vector3(.001087f,-.121086f,-.31994949f));
            var rightContact = throttle.TransformPoint(new Vector3(-.02766061f,-.16759246f,-.10258985f));
            leftFoot = car.InverseTransformPoint(leftContact)+new Vector3(.09104182f,-.11068985f,-.09689560f);
            rightFoot = car.InverseTransformPoint(rightContact)+new Vector3(.00803095f,-.07536025f,-.15519769f);
        }
    }

    Bounds LocalBounds(GameObject source,bool includeChildren = true)
    {
        bool found = false; Bounds result = new Bounds(Vector3.zero,Vector3.zero);
        foreach (var filter in includeChildren ? source.GetComponentsInChildren<MeshFilter>(true) : source.GetComponents<MeshFilter>())
        {
            var renderer = filter.GetComponent<Renderer>(); var mesh = filter.sharedMesh;
            if (mesh == null || renderer == null || !renderer.enabled || !renderer.gameObject.activeInHierarchy) continue;
            // Native menu meshes may retain unused vertices from their export.
            // Mesh/Renderer.bounds then enclose the car rather than this cushion.
            // Only indexed, actually rendered vertices define its seating surface.
            var vertices = mesh.vertices;
            for (int sub = 0; sub < mesh.subMeshCount; sub++) foreach (int index in mesh.GetTriangles(sub))
            {
                var point = car.InverseTransformPoint(filter.transform.TransformPoint(vertices[index]));
                if (!found) { result = new Bounds(point,Vector3.zero); found = true; } else result.Encapsulate(point);
            }
        }
        return result;
    }

    // Used while capturing the original menu for the reverse transition.
    public void ShowNative(bool value)
    {
        nativeVisible = value;
        ApplyVisibility();
    }

    void ApplyVisibility()
    {
        if (actors != null) actors.SetActive(!nativeVisible);
        foreach (var pair in hidden) if (pair.Key != null) pair.Key.enabled = nativeVisible && pair.Value;
        foreach (var pair in blocked) if (pair.Key != null) pair.Key.enabled = nativeVisible && pair.Value;
    }

    static void SetLayer(GameObject go,int layer)
    {
        go.layer = layer;
        foreach (Transform child in go.transform) SetLayer(child.gameObject,layer);
    }

    public void DrawNames(Rect area,GUIStyle style)
    {
        if (camera == null || root == null) return;
        if (nameStyle == null)
        {
            nameStyle = new GUIStyle(style) { alignment = TextAnchor.MiddleCenter,fontSize = 17,fontStyle = FontStyle.BoldAndItalic,richText = false };
            nameStyle.normal.textColor = new Color(1f,.91f,.35f);
            shadowStyle = new GUIStyle(nameStyle); shadowStyle.normal.textColor = Color.black;
        }
        for (int i = 0; i < models.Length; i++)
        {
            var model = models[i]; if (model == null || labels[i] == null || model.Head == null) continue;
            Vector3 point = camera.WorldToViewportPoint(model.Head.position+car.up*.75f);
            if (point.z <= 0) continue;
            var rect = new Rect(area.x+point.x*area.width-115,area.y+(1-point.y)*area.height-20,230,40);
            GUI.Label(new Rect(rect.x+1,rect.y+1,rect.width,rect.height),labels[i],shadowStyle);
            GUI.Label(rect,labels[i],nameStyle);
        }
    }

    public void Dispose()
    {
        nativeVisible = true; ApplyVisibility();
        foreach (var model in models) if (model != null) model.Dispose();
        Array.Clear(models,0,models.Length); Array.Clear(hips,0,hips.Length);
        if (actors != null) UnityEngine.Object.Destroy(actors);
        if (image != null)
        {
            if (camera != null && camera.targetTexture == image) camera.targetTexture=null;
            if (RenderTexture.active == image) RenderTexture.active=null;
            image.Release(); UnityEngine.Object.Destroy(image); image = null;
        }
        if (root != null) UnityEngine.Object.Destroy(root);
        hidden.Clear(); blocked.Clear(); root = actors = grill = null; car = null; camera = nativeCamera = null;
    }
}

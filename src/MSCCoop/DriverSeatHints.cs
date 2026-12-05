using System;
using System.Collections.Generic;
using HutongGames.PlayMaker;
using UnityEngine;

namespace MSCCoop;

// Presentation and passenger-prompt priority only. Native DriveTrigger FSMs keep
// ownership of the DrivingMode key, GUIdrive, seat validation and driver entry.
sealed class DriverSeatHints(ObjectRegistry registry)
{
    sealed class Driver
    {
        public NetObject Vehicle;
        public PlayMakerFSM Fsm;
        public BoxCollider Area;
        public Transform Head;
        public FsmGameObject HeadVariable;
    }
    readonly List<Driver> drivers = new();
    readonly List<GUITexture> nativeIcons = new();
    Transform player;
    CharacterController controller;
    FsmGameObject pov;
    FsmString currentVehicle;
    FsmBool nativeDrive, playerStop, inMenu;
    Driver hovered;
    Texture2D wheel;
    GUIStyle caption;
    Font font;
    public Func<bool> IsLocallyDead { get; set; }
    public bool Hovered => hovered != null;
    public uint HoveredVehicle => hovered?.Vehicle == null ? 0 : hovered.Vehicle.Id;
    public int Count => drivers.Count;

    internal static bool Supported(string name) => name != null &&
        (name.StartsWith("SATSUMA(", StringComparison.OrdinalIgnoreCase) ||
         name.StartsWith("HAYOSIKO(", StringComparison.OrdinalIgnoreCase) ||
         name.StartsWith("GIFU(", StringComparison.OrdinalIgnoreCase) ||
         name.StartsWith("FERNDALE(", StringComparison.OrdinalIgnoreCase) ||
         name.StartsWith("RCO_RUSCKO", StringComparison.OrdinalIgnoreCase) ||
         name == "BOAT" ||
         name.StartsWith("KEKMET(", StringComparison.OrdinalIgnoreCase) ||
         name.StartsWith("COMBINE(", StringComparison.OrdinalIgnoreCase) ||
         name.StartsWith("JONNEZ ES", StringComparison.OrdinalIgnoreCase));

    public void OnGameReady()
    {
        ClearScene();
        var actor = GameObject.Find("PLAYER");
        if (actor == null) return;
        player = actor.transform; controller = actor.GetComponent<CharacterController>();
        var globals = PlayMakerGlobals.Instance.Variables;
        pov = globals.FindFsmGameObject("POV");
        currentVehicle = globals.FindFsmString("PlayerCurrentVehicle");
        nativeDrive = globals.FindFsmBool("GUIdrive");
        playerStop = globals.FindFsmBool("PlayerStop");
        inMenu = globals.FindFsmBool("PlayerInMenu");
        foreach (var obj in registry.Objects)
        {
            if (obj?.Go == null || !Supported(obj.Go.name)) continue;
            // Body fragments and NPC vehicles cannot contribute a driver hint.
            if (obj.Go.transform.parent != null) continue;
            foreach (var fsm in obj.Go.GetComponentsInChildren<PlayMakerFSM>(true))
            {
                if (fsm == null || fsm.FsmName != "PlayerTrigger" || fsm.gameObject.name != "DriveTrigger" ||
                    !HasState(fsm, "Press return") || !HasState(fsm, "Player in car") ||
                    !HasState(fsm, "Create player")) continue;
                var box = fsm.GetComponent<BoxCollider>();
                if (box == null) continue;
                Transform head = null;
                var variable = fsm.FsmVariables.FindFsmGameObject("DriverHeadPivot");
                if (variable?.Value != null && variable.Value.transform.IsChildOf(obj.Go.transform)) head = variable.Value.transform;
                if (head == null) foreach (var candidate in obj.Go.GetComponentsInChildren<Transform>(true))
                    if (candidate.name == "DriverHeadPivot") { head = candidate; break; }
                drivers.Add(new Driver { Vehicle = obj, Fsm = fsm, Area = box, Head = head, HeadVariable = variable });
                break;
            }
        }
        // If a known native wheel widget is visible, retain it rather than
        // drawing a second symbol over the game's HUD. Never alter its flags.
        foreach (GUITexture icon in Resources.FindObjectsOfTypeAll(typeof(GUITexture)))
            if (icon != null && icon.gameObject.hideFlags == HideFlags.None &&
                (DriveIconName(icon.name) || icon.texture != null && DriveIconName(icon.texture.name))) nativeIcons.Add(icon);
    }

    static bool HasState(PlayMakerFSM fsm, string name)
    {
        foreach (var state in fsm.Fsm.States) if (state.Name == name) return true;
        return false;
    }

    internal static bool DriveIconName(string name)
    {
        if (name == null) return false;
        name = name.Replace("_", "").Replace(" ", "").Replace("-", "").ToLowerInvariant();
        return name == "drive" || name == "guidrive" || name == "driving" || name == "drivingmode" ||
            name == "drivingicon" || name == "driveicon" || name == "steeringwheel" || name == "iconsteeringwheel";
    }

    public void Update()
    {
        hovered = null;
        if (Application.loadedLevelName != "GAME" || player == null || controller == null || !controller.enabled ||
            pov?.Value == null || currentVehicle == null || !string.IsNullOrEmpty(currentVehicle.Value) ||
            playerStop != null && playerStop.Value || inMenu != null && inMenu.Value || IsLocallyDead?.Invoke() == true) return;
        var eye = pov.Value.transform;
        if (!eye.IsChildOf(player)) return;
        float closest = float.PositiveInfinity;
        foreach (var driver in drivers)
        {
            if (driver.Vehicle.Go == null || driver.Fsm == null || driver.Area == null || !driver.Area.enabled ||
                !driver.Fsm.enabled || !driver.Fsm.gameObject.activeInHierarchy || !driver.Fsm.Fsm.Started ||
                driver.Fsm.ActiveStateName != "Press return") continue;
            // The authored driver trigger remains the spatial gate. An aimed
            // driver's head additionally keeps the hint off the passenger side.
            if (!driver.Area.bounds.Intersects(controller.bounds)) continue;
            var head = driver.HeadVariable?.Value != null && driver.HeadVariable.Value.transform.IsChildOf(driver.Vehicle.Go.transform) ?
                driver.HeadVariable.Value.transform : driver.Head;
            var target = head != null ? head.position : driver.Area.transform.TransformPoint(driver.Area.center);
            if (!AimedAt(eye.position, eye.forward, target, out var distance)) continue;
            if (distance < closest) { closest = distance; hovered = driver; }
        }
    }

    internal static bool AimedAt(Vector3 eye, Vector3 forward, Vector3 target, out float distanceSquared)
    {
        // Pure geometry, independent of the native physics/render loop. A .36m
        // target at the real driver's head is much narrower than a whole cabin.
        float x = target.x - eye.x, y = target.y - eye.y, z = target.z - eye.z;
        distanceSquared = x*x + y*y + z*z;
        float length = forward.x*forward.x + forward.y*forward.y + forward.z*forward.z;
        if (!Finite(distanceSquared) || !Finite(length) || length < .001f || distanceSquared > 2.2f*2.2f) return false;
        float along = (x*forward.x + y*forward.y + z*forward.z) / (float)Math.Sqrt(length);
        if (along < .05f) return false;
        float perpendicular = distanceSquared - along*along;
        return perpendicular <= .36f*.36f && along*along >= distanceSquared * .49f;
    }
    static bool Finite(float value) => !float.IsNaN(value) && !float.IsInfinity(value);

    bool NativeWheelVisible()
    {
        if (nativeDrive == null || !nativeDrive.Value) return false;
        foreach (var icon in nativeIcons)
            if (icon != null && icon.enabled && icon.gameObject.activeInHierarchy && icon.texture != null && icon.color.a > .01f) return true;
        // Some game builds keep the wheel in a differently named GUITexture.
        // The native GUIdrive prompt is then authoritative; do not duplicate it.
        return nativeIcons.Count == 0;
    }
    public void Draw(bool visible)
    {
        if (!visible || hovered == null || NativeWheelVisible()) return;
        if (Event.current.type != EventType.Repaint) return;
        if (wheel == null) wheel = MakeWheel();
        if (caption == null)
        {
            font = Font.CreateDynamicFontFromOSFont("Arial", 14);
            caption = new GUIStyle(GUI.skin.label) { font = font, fontSize = 14, alignment = TextAnchor.MiddleCenter };
            caption.normal.textColor = Color.white;
        }
        float scale = Mathf.Clamp(Screen.height / 900f, .65f, 1.3f), size = 42*scale;
        float x = Screen.width*.5f-size*.5f, y = Screen.height*.5f+22*scale;
        var old = GUI.color; GUI.color = Color.white;
        GUI.DrawTexture(new Rect(x,y,size,size),wheel,ScaleMode.ScaleToFit,true);
        GUI.Label(new Rect(Screen.width*.5f-100*scale,y+size,200*scale,24*scale),"ВОДИТЕЛЬ",caption);
        GUI.color = old;
    }

    static Texture2D MakeWheel()
    {
        const int size = 96;
        var texture = new Texture2D(size,size,TextureFormat.RGBA32,false) { name = "SatsumaCoop steering wheel", filterMode = FilterMode.Bilinear, wrapMode = TextureWrapMode.Clamp, hideFlags = HideFlags.HideAndDontSave };
        var pixels = new Color[size*size];
        for (int y=0;y<size;y++) for (int x=0;x<size;x++)
        {
            float white=0,black=0;
            for(int sy=0;sy<2;sy++)for(int sx=0;sx<2;sx++)
            {
                float px=(x+(sx+.5f)*.5f)/size-.5f, py=(y+(sy+.5f)*.5f)/size-.5f;
                float radius=(float)Math.Sqrt(px*px+py*py);
                float shape=Math.Min(Math.Abs(radius-.36f)-.047f,radius-.087f);
                shape=Math.Min(shape,Segment(px,py,-.073f,.018f,-.292f,.16f)-.029f);
                shape=Math.Min(shape,Segment(px,py,.073f,.018f,.292f,.16f)-.029f);
                shape=Math.Min(shape,Segment(px,py,0,-.065f,0,-.34f)-.029f);
                if(shape<=0)white+=.25f;else if(shape<=.018f)black+=.25f;
            }
            float alpha=white+black;float color=alpha>0?white/alpha:0;
            pixels[y*size+x]=new Color(color,color,color,alpha);
        }
        texture.SetPixels(pixels);texture.Apply(false,true);return texture;
    }
    static float Segment(float x,float y,float ax,float ay,float bx,float by)
    {
        float dx=bx-ax,dy=by-ay,t=((x-ax)*dx+(y-ay)*dy)/(dx*dx+dy*dy);
        t=t<0?0:t>1?1:t;float ex=x-(ax+dx*t),ey=y-(ay+dy*t);return(float)Math.Sqrt(ex*ex+ey*ey);
    }
    public void ClearScene()
    {
        hovered=null;drivers.Clear();nativeIcons.Clear();player=null;controller=null;
        pov=null;currentVehicle=null;nativeDrive=playerStop=inMenu=null;
    }
    public void Dispose()
    {
        ClearScene();if(wheel!=null)UnityEngine.Object.Destroy(wheel);wheel=null;
        if(font!=null)UnityEngine.Object.Destroy(font);font=null;caption=null;
    }
}

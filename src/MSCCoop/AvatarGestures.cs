using MSCCoop.Net;
using UnityEngine;

namespace MSCCoop;

// The walkers' rig has a single bone for all fingers, so no hand shape (a raised thumb or a middle
// finger) can be posed on it. The arm movements come from other NPCs on the same rig instead: the
// game animates an NPC's arm from an Animation on that arm's collar bone, or both arms from the upper
// spine, and a clip taken from there plays the same way on the same bone of the avatar.
// Smoking props and the sole urine visual/audio are owned by their dedicated renderers.
sealed class AvatarGestures
{
    const float Fade = 0.15f;
    const string Spine = "pelvis/spine_middle/spine_upper";
    const string RightArm = Spine + "/collar_right";
    const string LeftArm = Spine + "/collar_left";
    const string LeftFingers = LeftArm + "/shoulder_left/arm_left/hand_left/finger_left";
    const string SmokerArm = "JOBS/HouseShit1/LOD/ShitNPC/ShitMan1/skeleton/pelvis/RotationPivot/spine_middle/spine_upper/collar_left";

    sealed class Move
    {
        public Animation Target;
        public string On;
        public string Off;
        public string Idle;
        public bool Hold;
    }

    readonly Move[] moves = new Move[(int)Gesture.Vomit + 1];
    Gesture current;

    public bool Has(Gesture gesture) => (int)gesture < moves.Length && moves[(int)gesture]?.Target != null;

    public static AvatarGestures Create(Transform root, Transform skeleton, Quaternion modelRotation)
    {
        var gestures = new AvatarGestures();
        // An old man shaking his fist from a window is the nearest the game has to an insult.
        gestures.Add(Gesture.Finger, skeleton, LeftArm, "PERAJARVI/HouseRintamaCrazy/Watcher/Oldman/Man/skeleton/" + LeftArm, "oldman_fist", null, WrapMode.Once);
        gestures.Add(Gesture.Hitchhike, skeleton, RightArm, "DRAGRACE/LOD/DRAGSTRIP/Sender/Pivot/Char/skeleton/" + RightArm, "drag_worker_pointright_on", "drag_worker_pointright_off", WrapMode.ClampForever);
        gestures.Add(Gesture.Hit, skeleton, RightArm, "DANCEHALL/Functions/FIGHTER/Fighter/Pivot/Char/skeleton/" + RightArm, "fighter_right_hit_jaw", null, WrapMode.Once);
        gestures.Add(Gesture.Push, skeleton, Spine, "DANCEHALL/Functions/GUARD/Guard/Pivot/Char/skeleton/" + Spine, "guard_hands_grab", "guard_hands_throw", WrapMode.ClampForever);
        gestures.Add(Gesture.Smoke, skeleton, LeftArm, SmokerArm, "fat_handsleft_smoke", null, WrapMode.Loop);
        // Avatar owns the explicit layer-0 cigarette/ember/smoke visual and its lifetime.
        // UrinationSync owns the sole remote stream and positional audio emitter.
        return gestures;
    }

    void Add(Gesture gesture, Transform skeleton, string bone, string sourcePath, string on, string off, WrapMode wrap)
    {
        var target = skeleton.Find(bone);
        var source = FindInScene(sourcePath);
        var sourceAnimation = source == null ? null : source.GetComponent<Animation>();
        if (target == null || sourceAnimation == null || sourceAnimation[on] == null || off != null && sourceAnimation[off] == null)
            return;
        var animation = target.GetComponent<Animation>();
        if (animation == null)
            animation = target.gameObject.AddComponent<Animation>();
        var idle = animation.clip == null ? null : animation.clip.name;
        animation.AddClip(sourceAnimation[on].clip, on);
        animation[on].wrapMode = wrap;
        if (off != null)
        {
            animation.AddClip(sourceAnimation[off].clip, off);
            animation[off].wrapMode = WrapMode.Once;
        }
        moves[(int)gesture] = new Move { Target = animation, On = on, Off = off, Idle = idle, Hold = wrap != WrapMode.Once };
    }

    public void Set(Gesture gesture)
    {
        if (gesture == current)
            return;
        var previous = moves[(int)current];
        if (previous != null)
        {
            if (previous.Hold && previous.Target != null)
                End(previous);
        }
        current = gesture;
        var next = moves[(int)gesture];
        if (next == null)
            return;
        if (next.Target == null)
            return;
        next.Target.CrossFade(next.On, Fade);
        if (!next.Hold && next.Idle != null)
            next.Target.CrossFadeQueued(next.Idle, Fade, QueueMode.CompleteOthers);
    }

    static void End(Move move)
    {
        if (move.Off == null)
        {
            if (move.Idle != null)
                move.Target.CrossFade(move.Idle, Fade);
            else
                move.Target.Stop(move.On);
            return;
        }
        move.Target.CrossFade(move.Off, Fade);
        if (move.Idle != null)
            move.Target.CrossFadeQueued(move.Idle, Fade, QueueMode.CompleteOthers);
    }

    // NPCs that only appear for events (the drag race, the window watcher) are switched off, and
    // GameObject.Find does not see inactive objects.
    static Transform FindInScene(string path)
    {
        var slash = path.IndexOf('/');
        var rootName = path.Substring(0, slash);
        foreach (Transform t in Resources.FindObjectsOfTypeAll(typeof(Transform)))
        {
            if (t.parent != null || t.name != rootName || t.gameObject.hideFlags != HideFlags.None)
                continue;
            var found = t.Find(path.Substring(slash + 1));
            if (found != null)
                return found;
        }
        return null;
    }
}

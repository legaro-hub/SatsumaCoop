using System.Collections.Generic;
using MSCCoop.Net;
using MSCLoader;
using UnityEngine;

namespace MSCCoop;

// A remote player is drawn with a copy of one of the town's walking NPCs, stripped of everything
// but its mesh and skeleton so the copy runs no game logic (crime triggers, look-at, ragdoll).
sealed class Avatar
{
    const string StandClip = "fat_standing";
    const string WalkClip = "fat_walk";
    const float WalkClipSpeed = 1.3f;
    const float WalkThreshold = 0.25f;
    const float CrossFade = 0.2f;
    const float NameTagHeight = 2.05f;
    const float NameTagAboveEyes = 0.4f;
    const string SkeletonName = "skeleton";
    const float NameTagReferenceDistance = 8f;
    const float LookSmoothing = 12f;
    const float ChestShareOfPitch = 0.4f;
    const float CrouchDepth = 0.42f;
    const float CrouchLean = 20f;
    const float CrouchSpeed = 6f;
    const float GestureSpeed = 8f;

    // Traffic drivers share the walkers' rig but have no animation: their skeleton is posed seated.
    const string SeatedTemplate = "VehiclesHighway/FITTAN/LOD/Passengers/Driver/skeleton";
    const string ChairTemplate = "CABIN/Cabin/Ventti/PIG/VenttiPig/Pivot/Char/skeleton";

    public byte Look { get; private set; }

    readonly GameObject root;
    readonly SkinnedMeshRenderer[] poseRenderers;
    readonly Bounds[] originalRendererBounds;
    readonly int[] boundsBones;
    readonly Animation animation;
    readonly Transform nameTag;
    readonly Transform[] bones;
    readonly Pose[] standingPose;
    readonly Pose[] seatedPose;
    readonly Pose[] chairPose;
    Pose[] busPose;
    Pose[] trailerPose;
    bool trailerRiding, trailerAnimationWasEnabled;
    Transform trailerFrame;
    Vector3 trailerEyes, trailerFeet, trailerLean;
    float trailerCrouch;
    readonly Vector3[] trailerFootTargets = new Vector3[2];
    readonly Quaternion[] trailerFootRotations = new Quaternion[2];
    readonly int chairBoneCount;
    public string DebugSeatPose => "trailerPose=" + trailerRiding + "; trailerCrouch=" + trailerCrouch.ToString("F2", System.Globalization.CultureInfo.InvariantCulture) + "; trailerFootError=" + TrailerFootError().ToString("F4", System.Globalization.CultureInfo.InvariantCulture) + "; tablePose=" + (seated && chairSeated && chairPose != null) + "; chairBones=" + chairBoneCount +
        "; vehicle=" + (vehiclePose == null ? "none" : vehiclePose.Name) + "; eyeError=" + DebugVehicleHeadError.ToString("F4") + "; hipError=" + DebugVehicleHipError.ToString("F4") + "; footError=" + DebugVehicleFootError.ToString("F4") + "; handError=" + DebugVehicleHandError.ToString("F4") + "; kicks=" + DebugMopedKickCount + "; wrist=" + wristThrottle.ToString("F2") + "; lookYaw=" + lookYaw.ToString("F1") + "; driver=" + (hasVehicleTargets && vehicleTargets.Driver) + "; eyeTarget=" + seatedEyes.ToString("F3") + "; hipTarget=" + vehicleTargets.Hips.ToString("F3") + "; footTargets=" + vehicleTargets.LeftFoot.ToString("F3") + "/" + vehicleTargets.RightFoot.ToString("F3") + "; headY=" + (head < 0 ? "missing" : bones[head].position.y.ToString("F3", System.Globalization.CultureInfo.InvariantCulture)) +
        "; kneeY=" + (knees[0] < 0 ? "missing" : bones[knees[0]].position.y.ToString("F3", System.Globalization.CultureInfo.InvariantCulture)) + "," +
        (knees[1] < 0 ? "missing" : bones[knees[1]].position.y.ToString("F3", System.Globalization.CultureInfo.InvariantCulture));
    bool chairSeated;
    Pose[] SittingPose => chairSeated && chairPose != null ? chairPose : seatedPose ?? standingPose;
    Pose[] VehicleBasePose => vehiclePose?.IsMoped == true ? standingPose : vehiclePose?.IsBus == true ? busPose ?? SittingPose : SittingPose;
    Pose[] CurrentPose => trailerRiding && trailerPose != null ? trailerPose : seated ? VehicleBasePose : standingPose;
    readonly Vector3 modelOffset;
    readonly Quaternion modelRotation;
    readonly int head;
    readonly NativeHelmetVisual helmetVisual;
    readonly int chest;
    readonly int spineMiddle;
    readonly int[] torsoChain;
    readonly Quaternion[] footNeutral = new Quaternion[2];
    VehicleAvatarPose vehiclePose;
    VehicleAvatarPose.Targets vehicleTargets;
    bool hasVehicleTargets;
    float lookYaw, wristThrottle;
    float kickStarted = float.NegativeInfinity;
    public float DebugVehicleHeadError { get; private set; }
    public float DebugVehicleHipError { get; private set; }
    public float DebugVehicleFootError { get; private set; }
    public float DebugVehicleHandError { get; private set; }
    public int DebugMopedKickCount { get; private set; }
    readonly int headPivot = -1;
    readonly int pelvis;
    readonly int[] thighs;
    readonly int[] knees;
    readonly int[] ankles;
    readonly int[] upperArms;
    readonly int[] forearms;
    readonly int[] hands;
    readonly bool[] armChains = new bool[2];
    Quaternion facing = Quaternion.identity;
    float pitch;
    float crouch;
    bool crouching;
    AvatarGestures clips;
    Gesture gesture;
    Gesture shown;
    float gestureWeight;
    string playing;
    bool seated;
    Vector3 seatedEyes;
    Transform viewCamera;
    bool dead, corpsePositionReady, corpseGroundReady, hasWorldPose;
    Vector3 corpseFeet;
    Quaternion corpseFacing;
    float corpseHeight;
    TextMesh lifeLabel; string aliveLabel; Color aliveLabelColor;
    public bool Dead => dead;
    public bool HelmetVisible => helmetVisual != null && helmetVisual.Visible;
    public int HelmetMeshCount => helmetVisual == null ? 0 : helmetVisual.MeshCount;
    public void SetHelmet(GameObject nativePhysicalTemplateOrNull) => helmetVisual?.Set(dead ? null : nativePhysicalTemplateOrNull);
    public void SetDead(bool value)
    {
        if (dead == value) return;
        dead = value; corpsePositionReady = corpseGroundReady = false;
        if (dead) helmetVisual?.Set(null);
        gesture = shown = Gesture.None; gestureWeight = pitch = crouch = lookYaw = 0; kickStarted = float.NegativeInfinity;
        smokeRequested = vomitRequested = false; StopSmoking(); StopUrination();
        if (vomit != null) vomit.Update(Vector3.zero, Vector3.forward, false); clips.Set(Gesture.None);
        if (lifeLabel == null)
        {
            lifeLabel = nameTag.GetComponent<TextMesh>();
            if (lifeLabel != null) { aliveLabel = lifeLabel.text; aliveLabelColor = lifeLabel.color; }
        }
        if (lifeLabel != null) { lifeLabel.text = aliveLabel + (dead ? " [погиб]" : ""); lifeLabel.color = dead ? new Color(1f, .35f, .3f) : aliveLabelColor; }
        animation.Stop(); playing = null; Stand();
        if (dead)
        {
            if (animation[StandClip] != null) { animation.Play(StandClip); animation[StandClip].normalizedTime = 0; animation.Sample(); animation.Stop(); }
            animation.enabled = false;
        }
        else animation.enabled = true;
        if (hasWorldPose && dead) ApplyDead(root.transform.position - facing * modelOffset, facing, null);
    }
    public void UpdateDead(Transform camera) { if (dead && corpsePositionReady) ApplyDead(corpseFeet, corpseFacing, camera); }
    void ApplyDead(Vector3 position, Quaternion rotation, Transform camera)
    {
        if (!corpsePositionReady) { corpseFeet = position; corpseFacing = rotation; corpseHeight = 0; corpsePositionReady = true; }
        root.transform.position = corpseFeet + corpseFacing * modelOffset + Vector3.up * corpseHeight;
        root.transform.rotation = corpseFacing * Quaternion.Euler(90f, 0, 0) * modelRotation;
        if (!corpseGroundReady)
        {
            float lowest = float.PositiveInfinity;
            foreach (var bone in bones) if (bone != null) lowest = Mathf.Min(lowest, bone.position.y);
            if (!float.IsInfinity(lowest)) corpseHeight = Mathf.Clamp(corpseFeet.y + .12f - lowest, -2f, 2f);
            root.transform.position += Vector3.up * corpseHeight; corpseGroundReady = true;
        }
        nameTag.position = corpseFeet + Vector3.up * .7f;
        if (camera != null) { nameTag.rotation = camera.rotation; float scale = Mathf.Clamp(Vector3.Distance(camera.position, nameTag.position) / NameTagReferenceDistance, .2f, 2f); nameTag.localScale = new Vector3(scale, scale, scale); }
    }
    VomitJet vomit;
    bool vomitRequested;
    public bool VomitVisible => vomit != null && vomit.Visible;
    public float VomitLength => vomit == null ? 0 : vomit.Length;

    public bool UrinationVisible { get; private set; }
    public Vector3 UrinationOrigin { get; private set; }
    public void SetUrinationVisual(bool active, Vector3 origin) { UrinationVisible = active; UrinationOrigin = origin; }
    public bool TryGetUrinationPose(out Vector3 position, out Quaternion rotation)
    { position = seatedEyes; rotation = facing; return hasWorldPose && !dead && !seated; }
    public Transform RightHand => hands[1] >= 0 ? bones[hands[1]] : null;


    const string NativeSmokingProp = "JOBS/HouseShit1/LOD/ShitNPC/ShitMan1/skeleton/pelvis/RotationPivot/spine_middle/spine_upper/collar_left/shoulder_left/arm_left/hand_left/finger_left/SmokingLeft";
    GameObject cigarette;
    Transform cigaretteTip;
    ParticleSystem cigaretteSmoke;
    Material smokeMaterial;
    readonly List<Material> cigaretteMaterials = new();
    bool smokeRequested, triedSmokingModel;
    float nextSmoke;
    public bool DebugSmokingVisible => cigarette != null && cigarette.activeInHierarchy;
    public int DebugSmokeAlive => cigaretteSmoke == null ? 0 : cigaretteSmoke.particleCount;
    public bool DebugSmokingNativeModel { get; private set; }
    public bool DebugEmberVisible => cigaretteTip != null && cigaretteTip.gameObject.activeInHierarchy;
    public Vector3 SmokingOrigin { get; private set; }

    static Transform FindNativeSmoking()
    {
        foreach (Transform t in Resources.FindObjectsOfTypeAll(typeof(Transform)))
            if (t.parent == null && t.name == "JOBS" && t.gameObject.hideFlags == HideFlags.None)
            {
                var source = t.Find(NativeSmokingProp.Substring(5)); if (source != null) return source;
            }
        return null;
    }
    // Build only MeshFilter/MeshRenderer components. No native script, FSM, collider,
    // Rigidbody, item identity or legacy particle simulation ever enters the avatar.
    static GameObject CopySmokingMeshes(Transform source)
    {
        var copy = new GameObject(source.name); copy.layer = 0;
        copy.transform.localPosition = source.localPosition; copy.transform.localRotation = source.localRotation; copy.transform.localScale = source.localScale;
        var mesh = source.GetComponent<MeshFilter>(); var renderer = source.GetComponent<MeshRenderer>();
        if (mesh != null && renderer != null)
        {
            copy.AddComponent<MeshFilter>().sharedMesh = mesh.sharedMesh;
            var visual = copy.AddComponent<MeshRenderer>(); visual.sharedMaterials = renderer.sharedMaterials; visual.enabled = true;
        }
        for (var i = 0; i < source.childCount; i++)
        {
            var original = source.GetChild(i); var child = CopySmokingMeshes(original); child.transform.SetParent(copy.transform, false);
            child.transform.localPosition = original.localPosition; child.transform.localRotation = original.localRotation; child.transform.localScale = original.localScale;
        }
        return copy;
    }
    void CreateSmoking()
    {
        triedSmokingModel = true;
        var hand = hands[0] >= 0 ? bones[hands[0]] : null; if (hand == null) return;
        var fingers = hand.Find("finger_left") ?? hand;
        var source = FindNativeSmoking(); Material nativeSmoke = null;
        if (source != null)
        {
            cigarette = CopySmokingMeshes(source); cigarette.transform.SetParent(fingers, false);
            cigarette.transform.localPosition = source.localPosition; cigarette.transform.localRotation = source.localRotation; cigarette.transform.localScale = source.localScale;
            cigaretteTip = cigarette.transform.Find("Cigarette/Shaft/RedHot");
            var smoke = source.Find("Cigarette/Shaft/Smoke"); var renderer = smoke == null ? null : smoke.GetComponent<Renderer>();
            if (renderer != null) nativeSmoke = renderer.sharedMaterial;
            DebugSmokingNativeModel = cigarette.GetComponentsInChildren<MeshRenderer>(true).Length > 0;
        }
        if (!DebugSmokingNativeModel)
        {
            if (cigarette != null) Object.Destroy(cigarette);
            cigarette = new GameObject("SatsumaCoop Cigarette"); cigarette.layer = 0; cigarette.transform.SetParent(fingers, false);
            cigarette.transform.localPosition = new Vector3(.02f, .01f, .025f); cigarette.transform.localRotation = Quaternion.Euler(0, 0, 90);
            AddCigaretteCylinder("Filter", new Color(.65f, .38f, .14f), -.025f, .02f);
            AddCigaretteCylinder("Paper", new Color(.92f, .9f, .82f), .015f, .06f);
            cigaretteTip = AddCigaretteCylinder("Ember", new Color(1, .16f, .025f), .046f, .003f).transform;
        }
        if (cigaretteTip == null) cigaretteTip = cigarette.transform;
        var effect = new GameObject("SatsumaCoop Cigarette Smoke"); effect.layer = 0; effect.transform.SetParent(root.transform, false);
        cigaretteSmoke = effect.AddComponent<ParticleSystem>();
        cigaretteSmoke.playOnAwake = false; cigaretteSmoke.loop = true; cigaretteSmoke.emissionRate = 0;
        cigaretteSmoke.maxParticles = 24; cigaretteSmoke.startLifetime = 1.8f; cigaretteSmoke.startSize = .025f; cigaretteSmoke.startSpeed = .08f;
        cigaretteSmoke.startColor = new Color(.7f, .7f, .7f, .23f); cigaretteSmoke.simulationSpace = ParticleSystemSimulationSpace.World;
        var particleRenderer = effect.GetComponent<ParticleSystemRenderer>();
        if (nativeSmoke != null) particleRenderer.sharedMaterial = nativeSmoke;
        else
        {
            var shader = Shader.Find("Particles/Alpha Blended") ?? Shader.Find("Sprites/Default");
            if (shader != null) { smokeMaterial = new Material(shader) { hideFlags = HideFlags.DontSave }; particleRenderer.sharedMaterial = smokeMaterial; }
        }
        cigaretteSmoke.Stop(); cigaretteSmoke.Clear(); cigarette.SetActive(false);
    }
    GameObject AddCigaretteCylinder(string name, Color color, float center, float length)
    {
        var go = GameObject.CreatePrimitive(PrimitiveType.Cylinder); go.name = name; go.layer = 0;
        var collider = go.GetComponent<Collider>(); if (collider != null) Object.DestroyImmediate(collider);
        go.transform.SetParent(cigarette.transform, false); go.transform.localPosition = new Vector3(0, center, 0); go.transform.localScale = new Vector3(.007f, length * .5f, .007f);
        var shader = Shader.Find("Unlit/Color") ?? Shader.Find("Diffuse");
        if (shader != null) { var material = new Material(shader) { color = color, hideFlags = HideFlags.DontSave }; cigaretteMaterials.Add(material); go.GetComponent<Renderer>().sharedMaterial = material; }
        return go;
    }
    void UpdateSmoking()
    {
        if (!smokeRequested) { StopSmoking(); return; }
        if (!triedSmokingModel) CreateSmoking();
        if (cigarette == null || cigaretteTip == null) return;
        if (!cigarette.activeSelf) { cigarette.SetActive(true); nextSmoke = Time.time; if (cigaretteSmoke != null) cigaretteSmoke.Play(); }
        SmokingOrigin = cigaretteTip.position;
        if (cigaretteSmoke == null || Time.time < nextSmoke) return;
        nextSmoke = Time.time + .12f;
        // Explicit bounded emission is independent of native NPC/player smoking FSMs.
        cigaretteSmoke.Emit(SmokingOrigin, Vector3.up * .09f + facing * new Vector3(Mathf.Sin(Time.time * 2) * .015f, 0, .012f), .025f, 1.8f, new Color32(185, 185, 185, 55));
    }
    void StopSmoking()
    {
        if (cigarette != null && cigarette.activeSelf) cigarette.SetActive(false);
        if (cigaretteSmoke != null && cigaretteSmoke.isPlaying) { cigaretteSmoke.Stop(); cigaretteSmoke.Clear(); }
    }

    struct Pose
    {
        public bool Valid;
        public Vector3 Position;
        public Quaternion Rotation;
    }

    Avatar(GameObject root, Animation animation, Transform nameTag, Transform[] bones, Pose[] standingPose, Pose[] seatedPose, Pose[] chairPose,
        Vector3 modelOffset, Quaternion modelRotation)
    {
        this.modelOffset = modelOffset;
        this.modelRotation = modelRotation;
        this.root = root;
        poseRenderers=root.GetComponentsInChildren<SkinnedMeshRenderer>(true);originalRendererBounds=new Bounds[poseRenderers.Length];
        for(int i=0;i<poseRenderers.Length;i++)originalRendererBounds[i]=poseRenderers[i].localBounds;
        this.animation = animation;
        this.nameTag = nameTag;
        this.bones = bones;
        this.standingPose = standingPose;
        this.seatedPose = seatedPose;
        this.chairPose = chairPose;
        if (chairPose != null) foreach (var pose in chairPose) if (pose.Valid) chairBoneCount++;
        // The head's parent is numbered per walker ("HeadPivot 1", "HeadPivot 2"); the head bone is not.
        head = System.Array.FindIndex(bones, b => b.name == "head");
        if (head >= 0) helmetVisual = new NativeHelmetVisual(bones[head], root.transform.rotation * Quaternion.Inverse(modelRotation));
        chest = System.Array.FindIndex(bones, b => b.name == "spine_upper");
        spineMiddle = Bone("spine_middle");

        pelvis = Bone("pelvis");
        thighs = new[] { Bone("thig_left"), Bone("thig_right") };
        knees = new[] { Bone("knee_left"), Bone("knee_right") };
        ankles = new[] { Bone("ankle_left"), Bone("ankle_right") };
        upperArms = new[] { Bone("shoulder_left"), Bone("shoulder_right") };
        forearms = new[] { Bone("arm_left"), Bone("arm_right") };
        hands = new[] { Bone("hand_left"), Bone("hand_right") };
        boundsBones=new[]{pelvis,head,knees[0],knees[1],ankles[0],ankles[1],hands[0],hands[1]};
        var torso = new List<int>();
        if (head >= 0) for (var t = bones[head]; t != null && (pelvis < 0 || t != bones[pelvis]); t = t.parent)
        { int index = System.Array.IndexOf(bones,t); if(index < 0)break;torso.Add(index); }
        torsoChain = torso.ToArray();
        for(int i=0;i<2;i++)if(ankles[i]>=0)footNeutral[i]=Quaternion.Inverse(root.transform.rotation)*bones[ankles[i]].rotation;
        // The arms are solved as two-bone chains, which only holds if the rig nests them that way.
        for (var i = 0; i < 2; i++)
        {
            armChains[i] = upperArms[i] >= 0 && forearms[i] >= 0 && hands[i] >= 0
                && bones[forearms[i]].parent == bones[upperArms[i]] && bones[hands[i]].parent == bones[forearms[i]];
        }
        if (!armChains[0] || !armChains[1])
            ModConsole.Warning("Кооператив: у модели игрока другое строение рук. Жесты недоступны.");

        // HeadPivot is what the NPC's look-at FSM aims at its target, so it is aimed the same way here.
        if (head >= 0)
        {
            var pivot = System.Array.IndexOf(bones, bones[head].parent);
            if (pivot >= 0 && bones[pivot].name.StartsWith("HeadPivot"))
                headPivot = pivot;
        }
    }

    public static Avatar Create(byte slot, string name, byte look)
    {
        if (!PlayerLooks.Valid(look)) return null;
        var walkers = GameObject.Find("HUMANS/Randomizer/Walkers");
        var template = walkers == null ? null : walkers.transform.Find(PlayerLooks.NativeNames[look] + "/Pivot/Char");
        if (template == null)
        {
            ModConsole.Error("Кооператив: не найдена модель персонажа для " + name + ".");
            return null;
        }

        // The walker's root decides where it stands and which way it faces; Char sits under it at an offset.
        var walker = template.parent.parent;
        var inverse = Quaternion.Inverse(walker.rotation);
        var modelOffset = inverse * (template.position - walker.position);
        var modelRotation = inverse * template.rotation;

        var copy = (GameObject)Object.Instantiate(template.gameObject);
        copy.name = "MSCCoop Player " + slot;
        foreach (var joint in copy.GetComponentsInChildren<Joint>(true))
            Object.DestroyImmediate(joint);
        foreach (var behaviour in copy.GetComponentsInChildren<MonoBehaviour>(true))
            Object.DestroyImmediate(behaviour);
        foreach (var collider in copy.GetComponentsInChildren<Collider>(true))
            Object.DestroyImmediate(collider);
        foreach (var body in copy.GetComponentsInChildren<Rigidbody>(true))
            Object.DestroyImmediate(body);
        if (!PlayerLooks.ApplyClothing(copy, look))
        {
            Object.Destroy(copy);
            ModConsole.Error("Кооператив: не найдена штатная одежда для " + PlayerLooks.Names[look] + ".");
            return null;
        }
        copy.SetActive(true);

        var skeleton = copy.transform.Find(SkeletonName);
        var animation = copy.GetComponentInChildren<Animation>();
        if (skeleton == null || animation == null || animation[StandClip] == null || animation[WalkClip] == null)
        {
            Object.Destroy(copy);
            ModConsole.Error("Кооператив: несовместимый скелет или анимации для " + PlayerLooks.Names[look] + ".");
            return null;
        }
        var bones = skeleton.GetComponentsInChildren<Transform>(true);
        var standing = new Pose[bones.Length];
        for (var i = 0; i < bones.Length; i++)
            standing[i] = new Pose { Valid = true, Position = bones[i].localPosition, Rotation = bones[i].localRotation };

        var avatar = new Avatar(copy, animation, CreateNameTag(copy.transform, name),
            bones, standing, CaptureSeatedPose(skeleton, bones), CaptureChairPose(skeleton, bones), modelOffset, modelRotation);
        avatar.busPose = CaptureNativePose(skeleton,bones,"NPC_CARS/BUS/LOD/Passengers/Markku/Pivot/skeleton","пассажира автобуса");
        avatar.Look = look;
        avatar.clips = AvatarGestures.Create(copy.transform, skeleton, modelRotation);
        return avatar;
    }

    public void Apply(Vector3 position, Quaternion rotation, Vector3 velocity, PlayerFlags flags, Gesture gesture, Transform camera, bool chair = false, Transform trailer = null, VehicleAvatarPose vehicle = null)
    {
        if (dead) { ApplyDead(position, rotation, camera); return; }
        hasWorldPose = true;
        this.gesture = gesture;
        vomitRequested = gesture == Gesture.Vomit;
        smokeRequested = gesture == Gesture.Smoke;
        if (!smokeRequested) StopSmoking();
        clips.Set(gesture);
        var inVehicle = (flags & PlayerFlags.InVehicle) != 0;
        vehiclePose = inVehicle && trailer == null ? vehicle : null;
        hasVehicleTargets = false;
        if(vehiclePose==null)kickStarted=float.NegativeInfinity;
        crouching = !inVehicle && (flags & PlayerFlags.Crouching) != 0;
        facing = rotation; viewCamera = camera; seatedEyes = position;
        root.transform.position = position + rotation * modelOffset;
        root.transform.rotation = rotation * modelRotation;
        nameTag.position = position + Vector3.up * (inVehicle ? NameTagAboveEyes : NameTagHeight);
        if (camera != null)
        {
            nameTag.rotation = camera.rotation;
            var scale = Mathf.Clamp(Vector3.Distance(camera.position, nameTag.position) / NameTagReferenceDistance, 0.2f, 2f);
            nameTag.localScale = new Vector3(scale, scale, scale);
        }

        if (inVehicle && trailer != null)
        {
            ApplyTrailer(trailer, position);
            return;
        }
        EndTrailer();
        if (inVehicle && (vehiclePose != null || (chair ? chairPose ?? seatedPose : seatedPose) != null))
        {
            Sit(chair);
            SetPose(VehicleBasePose);
            ResetPoseBones();
            hasVehicleTargets = vehiclePose != null && vehiclePose.Evaluate(position,rotation,out vehicleTargets);
            // In a vehicle the position is the player's eyes, so the head is put there.
            if (inVehicle && head >= 0)
                root.transform.position += position - bones[head].position;
            return;
        }
        if (seated)
            Stand();
        ResetPoseBones();

        var speed = new Vector2(velocity.x, velocity.z).magnitude;
        if (speed > WalkThreshold)
        {
            Play(WalkClip);
            animation[WalkClip].speed = speed / WalkClipSpeed;
        }
        else
            Play(StandClip);
    }

    // Runs after animation has posed the skeleton. ResetPoseBones put every bone touched here back
    // to its pose in Update, so these adjustments cannot pile up on bones a clip does not key.
    public void LateUpdate(float targetPitch, float deltaTime, float targetLookYaw = 0)
    {
        if (dead) return;
        pitch = Mathf.Lerp(pitch, Mathf.Clamp(targetPitch,-35f,45f), Mathf.Min(1f, deltaTime * LookSmoothing));
        lookYaw = Mathf.Lerp(lookYaw, Mathf.Clamp(targetLookYaw,-65f,65f), Mathf.Min(1f,deltaTime*LookSmoothing));
        crouch = Mathf.MoveTowards(crouch, crouching && !seated ? 1f : 0f, deltaTime * CrouchSpeed);
        var right = facing * Vector3.right;

        if (trailerRiding) BraceTrailer(right);
        else if (crouch > 0)
            Crouch(right);
        if (chest >= 0)
            bones[chest].rotation = Quaternion.AngleAxis(pitch * ChestShareOfPitch, right) * bones[chest].rotation;

        // The last gesture stays posed while it fades out, so letting go of a key does not snap the arm down.
        if (gesture != Gesture.None)
            shown = gesture;
        gestureWeight = Mathf.MoveTowards(gestureWeight, gesture != Gesture.None ? 1f : 0f, deltaTime * GestureSpeed);
        if (gestureWeight > 0 && (trailerRiding || !clips.Has(shown)))
            PoseArms(right);
        if (headPivot >= 0)
            bones[headPivot].rotation = facing * Quaternion.Euler(pitch, lookYaw, 0);
        else if (head >= 0)
            bones[head].rotation = Quaternion.AngleAxis(pitch * (1 - ChestShareOfPitch), right) * bones[head].rotation;
        if (vomitRequested && chest >= 0) bones[chest].rotation = Quaternion.AngleAxis(28f * gestureWeight, right) * bones[chest].rotation;
        // Chest/head pitch and seated gestures move the head after Apply. Keep the
        // final posed head at the exact vehicle-frame eye anchor, including boat sway.
        if (seated && hasVehicleTargets) ApplyVehicleContacts(deltaTime);
        else if (seated && head >= 0)
        {
            root.transform.position += seatedEyes - bones[head].position;
            nameTag.position = seatedEyes + Vector3.up * NameTagAboveEyes;
            if (viewCamera != null)
            {
                nameTag.rotation = viewCamera.rotation;
                var scale = Mathf.Clamp(Vector3.Distance(viewCamera.position, nameTag.position) / NameTagReferenceDistance, .2f, 2f);
                nameTag.localScale = new Vector3(scale, scale, scale);
            }
        }
        if (trailerRiding) AnchorTrailer();
        UpdateSmoking();
        if (vomitRequested && vomit == null) vomit = new VomitJet(root.transform);
        if (vomit != null)
        {
            var forward = facing * Vector3.forward;
            var mouth = (head >= 0 ? bones[head].position : root.transform.position + Vector3.up * 1.6f) + forward * .12f - Vector3.up * .05f;
            vomit.Update(mouth, forward, vomitRequested);
        }
    }

    public void StartMopedKick() { kickStarted = Time.time; DebugMopedKickCount++; }
    void ApplyVehicleContacts(float deltaTime)
    {
        if(pelvis<0||head<0)return;
        var t=vehicleTargets;
        root.transform.position+=t.Hips-bones[pelvis].position;
        int torsoMiddle=chest>=0?chest:spineMiddle;
        if(torsoMiddle>=0)
        {
            float reach=Vector3.Distance(bones[pelvis].position,bones[torsoMiddle].position)+Vector3.Distance(bones[torsoMiddle].position,bones[head].position);
            float required=Vector3.Distance(t.Hips,seatedEyes);
            float stretch=reach>.01f?Mathf.Clamp(required/(reach*.99f),1f,1.25f):1f;
            if(stretch>1f)foreach(int index in torsoChain)bones[index].localPosition*=stretch;
            SolveSeatLimb(bones[pelvis],bones[torsoMiddle],bones[head],seatedEyes,t.Forward);
        }
        if(headPivot>=0)bones[headPivot].rotation=facing*Quaternion.Euler(pitch,lookYaw,0);
        DebugVehicleHeadError=Vector3.Distance(bones[head].position,seatedEyes);
        DebugVehicleHipError=Vector3.Distance(bones[pelvis].position,t.Hips);
        DebugVehicleFootError=0;
        for(int i=0;i<2;i++)
        {
            var target=i==0?t.LeftFoot:t.RightFoot;
            if(i==1&&t.Moped)target+=t.Up*VehicleAvatarPose.KickLift(Time.time-kickStarted);
            if(thighs[i]>=0&&knees[i]>=0&&ankles[i]>=0)
            {
                SolveSeatLimb(bones[thighs[i]],bones[knees[i]],bones[ankles[i]],target,t.Forward+t.Right*(t.Moped?(i==0?-.3f:.3f):0));
                bones[ankles[i]].rotation=root.transform.rotation*footNeutral[i];
                DebugVehicleFootError=Mathf.Max(DebugVehicleFootError,Vector3.Distance(bones[ankles[i]].position,target));
            }
        }
        DebugVehicleHandError=0;
        if(gesture==Gesture.None&&gestureWeight<.01f)
        {
            for(int i=0;i<2;i++)if(armChains[i])
                SolveSeatLimb(bones[upperArms[i]],bones[forearms[i]],bones[hands[i]],i==0?t.LeftHand:t.RightHand,-t.Up+t.Right*(i==0?-.3f:.3f));
            for(int i=0;i<2;i++)if(hands[i]>=0)DebugVehicleHandError=Mathf.Max(DebugVehicleHandError,Vector3.Distance(bones[hands[i]].position,i==0?t.LeftHand:t.RightHand));
            if(t.Moped&&hands[1]>=0)
            {
                wristThrottle=Mathf.MoveTowards(wristThrottle,t.Throttle,Mathf.Max(0,deltaTime)*8f);
                bones[hands[1]].rotation=Quaternion.AngleAxis(-100f*wristThrottle,t.WristAxis)*bones[hands[1]].rotation;
            }
        }
        nameTag.position=seatedEyes+t.Up*NameTagAboveEyes;
        UpdateVehicleBounds();
    }
    void UpdateVehicleBounds()
    {
        for(int i=0;i<poseRenderers.Length;i++)
        {
            var renderer=poseRenderers[i];if(renderer==null)continue;var bounds=originalRendererBounds[i];
            foreach(var index in boundsBones)
                if(index>=0)bounds.Encapsulate(new Bounds(renderer.transform.InverseTransformPoint(bones[index].position),Vector3.one*.28f));
            renderer.localBounds=bounds;
        }
    }
    void RestoreVehicleBounds()
    { for(int i=0;i<poseRenderers.Length;i++)if(poseRenderers[i]!=null)poseRenderers[i].localBounds=originalRendererBounds[i]; }
    static void SolveSeatLimb(Transform upper,Transform middle,Transform end,Vector3 target,Vector3 bendHint)
    {
        var start=upper.position;
        if(!VehiclePoseLimbMath.Solve(ToVec(start),ToVec(middle.position),ToVec(end.position),ToVec(target),ToVec(bendHint),out var joint,out var reached))return;
        upper.rotation=Quaternion.FromToRotation(middle.position-start,ToVector(joint)-start)*upper.rotation;
        middle.rotation=Quaternion.FromToRotation(end.position-middle.position,ToVector(reached)-middle.position)*middle.rotation;
    }
    static Vec3 ToVec(Vector3 v)=>new Vec3(v.x,v.y,v.z);
    static Vector3 ToVector(Vec3 v)=>new Vector3(v.X,v.Y,v.Z);

    // A trailer passenger braces on the actual Bed rather than borrowing a car
    // driver's knees/steering-wheel pose. Only eyes/upper body move; both feet
    // keep the same two spots in the current Bed render frame.
    void ApplyTrailer(Transform frame, Vector3 eyes)
    {
        if (!trailerRiding)
        {
            if (seated) Stand();
            trailerAnimationWasEnabled = animation.enabled;
            animation.enabled = true;
            animation.Stop();
            if (trailerPose == null)
            {
                animation.Play(StandClip); animation[StandClip].normalizedTime = 0;
                animation.Sample(); animation.Stop();
                trailerPose = new Pose[bones.Length];
                for (int i = 0; i < bones.Length; i++)
                    trailerPose[i] = new Pose { Valid = true, Position = bones[i].localPosition, Rotation = bones[i].localRotation };
            }
            trailerRiding = true; crouch = 0;
            SetPose(trailerPose);
        }
        animation.enabled = false; playing = null;
        trailerFrame = frame;
        var eyeLocal = frame.InverseTransformPoint(eyes);
        var local = TrailerPassengerPose.ClampEyes(new Vec3(eyeLocal.x, eyeLocal.y, eyeLocal.z));
        var feet = TrailerPassengerPose.Feet(TrailerPassengerPose.Index(local));
        trailerEyes = frame.TransformPoint(new Vector3(local.X, local.Y, local.Z));
        trailerFeet = frame.TransformPoint(new Vector3(feet.X, feet.Y, feet.Z));
        trailerCrouch = TrailerPassengerPose.Crouch(local);
        var lean = TrailerPassengerPose.Lean(local);
        trailerLean = frame.TransformDirection(new Vector3(lean.X, 0, lean.Z));
        root.transform.position = trailerFeet + facing * modelOffset;
        root.transform.rotation = facing * modelRotation;
        ResetPoseBones();
        for (int i = 0; i < 2; i++)
        {
            ResetBone(ankles[i]);
            if (ankles[i] >= 0) trailerFootRotations[i] = bones[ankles[i]].rotation;
            trailerFootTargets[i] = trailerFeet + facing * Vector3.right * (i == 0 ? -TrailerPassengerPose.FootHalfWidth : TrailerPassengerPose.FootHalfWidth) +
                facing * Vector3.forward * (i == 0 ? .035f : -.035f) + frame.up * .08f;
        }
    }

    void BraceTrailer(Vector3 right)
    {
        var forward = facing * Vector3.forward;
        float leanForward = Vector3.Dot(trailerLean, forward) / TrailerPassengerPose.LeanReach;
        float leanSide = Vector3.Dot(trailerLean, right) / TrailerPassengerPose.LeanReach;
        if (pelvis >= 0)
            bones[pelvis].rotation = Quaternion.AngleAxis(6f + trailerCrouch * 18f + leanForward * 6f, right) * bones[pelvis].rotation;
        if (chest >= 0)
            bones[chest].rotation = Quaternion.AngleAxis(leanForward * 12f, right) *
                Quaternion.AngleAxis(-leanSide * 14f, forward) * bones[chest].rotation;
        // Hands rest near the thighs instead of reaching for an invisible wheel.
        if (gesture == Gesture.None && gestureWeight < .01f)
        {
            Reach(0, (-trailerFrame.up + forward * .22f - right * .08f).normalized, .68f, 1f);
            Reach(1, (-trailerFrame.up + forward * .22f + right * .08f).normalized, .68f, 1f);
        }
    }

    void AnchorTrailer()
    {
        if (trailerFrame == null) return;
        if (head >= 0) root.transform.position += trailerEyes - bones[head].position;
        var forward = facing * Vector3.forward;
        for (int i = 0; i < 2; i++)
            if (thighs[i] >= 0 && knees[i] >= 0 && ankles[i] >= 0)
            {
                SolveLimb(bones[thighs[i]], bones[knees[i]], bones[ankles[i]], trailerFootTargets[i], forward);
                bones[ankles[i]].rotation = trailerFootRotations[i];
            }
        nameTag.position = trailerEyes + trailerFrame.up * NameTagAboveEyes;
    }

    float TrailerFootError()
    {
        if (!trailerRiding) return 0;
        float error = 0;
        for (int i = 0; i < 2; i++) if (ankles[i] >= 0)
            error = Mathf.Max(error, Vector3.Distance(bones[ankles[i]].position, trailerFootTargets[i]));
        return error;
    }

    void EndTrailer()
    {
        if (!trailerRiding) return;
        trailerRiding = false; trailerFrame = null; trailerCrouch = 0; trailerLean = Vector3.zero;
        animation.enabled = trailerAnimationWasEnabled;
        SetPose(standingPose);
    }

    // Used where the scene had no clip for a gesture: the arm reaches in a direction instead.
    void PoseArms(Vector3 right)
    {
        var look = facing * Quaternion.Euler(pitch, 0, 0) * Vector3.forward;
        switch (shown)
        {
            case Gesture.Finger:
                Reach(1, (look + Vector3.up * 0.35f).normalized, 0.95f);
                break;
            case Gesture.Hitchhike:
                Reach(1, (right + look * 0.3f).normalized, 0.98f);
                break;
            case Gesture.Hit:
                Reach(1, look, 0.98f);
                break;
            case Gesture.Smoke:
                Reach(0, (look * .25f + Vector3.up * .6f + right * .15f).normalized, .6f);
                break;
            case Gesture.Vomit:
                Reach(0, (look * .25f - Vector3.up * .8f).normalized, .6f);
                Reach(1, (look * .25f - Vector3.up * .8f).normalized, .6f);
                break;
            case Gesture.Push:
                Reach(0, look, 0.8f);
                Reach(1, look, 0.8f);
                break;
        }
    }

    void Reach(int side, Vector3 direction, float extension, float weight = -1)
    {
        if (!armChains[side])
            return;
        var upper = bones[upperArms[side]];
        var lower = bones[forearms[side]];
        var hand = bones[hands[side]];
        var upperBefore = upper.localRotation;
        var lowerBefore = lower.localRotation;

        var length = Vector3.Distance(upper.position, lower.position) + Vector3.Distance(lower.position, hand.position);
        SolveLimb(upper, lower, hand, upper.position + direction * (length * extension), Vector3.down);

        // Blended in local space: the forearm's solved rotation is relative to the solved upper arm.
        float blend = weight < 0 ? gestureWeight : weight;
        upper.localRotation = Quaternion.Slerp(upperBefore, upper.localRotation, blend);
        lower.localRotation = Quaternion.Slerp(lowerBefore, lower.localRotation, blend);
    }

    // There is no crouch clip for NPCs, so the skeleton is lowered with the feet kept where the
    // animation put them and each leg solved as a two-bone chain bending the knee forward.
    void Crouch(Vector3 right)
    {
        var leftFoot = ankles[0] >= 0 ? bones[ankles[0]].position : Vector3.zero;
        var rightFoot = ankles[1] >= 0 ? bones[ankles[1]].position : Vector3.zero;

        bones[0].position -= Vector3.up * (CrouchDepth * crouch);
        if (pelvis >= 0)
            bones[pelvis].rotation = Quaternion.AngleAxis(CrouchLean * crouch, right) * bones[pelvis].rotation;

        var forward = facing * Vector3.forward;
        for (var i = 0; i < 2; i++)
        {
            if (thighs[i] >= 0 && knees[i] >= 0 && ankles[i] >= 0)
                SolveLimb(bones[thighs[i]], bones[knees[i]], bones[ankles[i]], i == 0 ? leftFoot : rightFoot, forward);
        }
    }

    static void SolveLimb(Transform thigh, Transform knee, Transform ankle, Vector3 target, Vector3 bendHint)
    {
        var hip = thigh.position;
        var upper = Vector3.Distance(hip, knee.position);
        var lower = Vector3.Distance(knee.position, ankle.position);
        var toTarget = target - hip;
        var reach = Mathf.Clamp(toTarget.magnitude, 0.01f, upper + lower - 0.001f);
        var direction = toTarget.normalized;

        var along = (upper * upper - lower * lower + reach * reach) / (2 * reach);
        var side = Mathf.Sqrt(Mathf.Max(upper * upper - along * along, 0));
        var bend = (bendHint - Vector3.Dot(bendHint, direction) * direction).normalized;
        var kneeTarget = hip + direction * along + bend * side;

        thigh.rotation = Quaternion.FromToRotation(knee.position - hip, kneeTarget - hip) * thigh.rotation;
        knee.rotation = Quaternion.FromToRotation(ankle.position - knee.position, target - knee.position) * knee.rotation;
    }

    void StopUrination() => UrinationVisible = false;


    public void Destroy()
    {
        helmetVisual?.Dispose();
        if (vomit != null) vomit.Destroy();
        StopSmoking();
        if (smokeMaterial != null) Object.Destroy(smokeMaterial);
        foreach (var material in cigaretteMaterials) if (material != null) Object.Destroy(material);
        cigaretteMaterials.Clear();
        StopUrination();
        Object.Destroy(root);
    }

    void ResetPoseBones()
    {
        var pose = CurrentPose;
        if (pose[0].Valid)
            bones[0].localPosition = pose[0].Position;
        ResetBone(head);
        ResetBone(chest);
        ResetBone(pelvis);
        for (var i = 0; i < 2; i++)
        {
            ResetBone(thighs[i]);
            ResetBone(knees[i]);
            ResetBone(upperArms[i]);
            ResetBone(forearms[i]);
        }
    }

    int Bone(string name) => System.Array.FindIndex(bones, b => b.name == name);

    void ResetBone(int i)
    {
        var pose = CurrentPose;
        if (i >= 0 && pose[i].Valid)
            bones[i].localRotation = pose[i].Rotation;
    }

    void Sit(bool chair)
    {
        EndTrailer();
        if (seated && chairSeated == chair)
            return;
        seated = true; chairSeated = chair;
        animation.Stop();
        playing = null;
        SetPose(VehicleBasePose);
    }

    void Stand()
    {
        EndTrailer();
        seated = chairSeated = false;
        RestoreVehicleBounds();
        SetPose(standingPose);
    }

    void SetPose(Pose[] pose)
    {
        for (var i = 0; i < bones.Length; i++)
        {
            if (!pose[i].Valid)
                continue;
            bones[i].localPosition = pose[i].Position;
            bones[i].localRotation = pose[i].Rotation;
        }
    }

    void Play(string clip)
    {
        if (clip == playing || animation[clip] == null)
            return;
        playing = clip;
        animation.CrossFade(clip, CrossFade);
    }

    static Pose[] CaptureSeatedPose(Transform skeleton, Transform[] bones) => CaptureNativePose(skeleton, bones, "TRAFFIC/" + SeatedTemplate, "водителя");
    static Pose[] CaptureChairPose(Transform skeleton, Transform[] bones) => CaptureNativePose(skeleton, bones, ChairTemplate, "за столом");

    static Pose[] CaptureNativePose(Transform skeleton, Transform[] bones, string path, string description)
    {
        Transform source = null;
        int slash = path.IndexOf('/'); string rootName = path.Substring(0, slash);
        foreach (Transform root in Resources.FindObjectsOfTypeAll(typeof(Transform)))
            if (root != null && root.parent == null && root.name == rootName && root.gameObject.hideFlags == HideFlags.None)
            { source = root.Find(path.Substring(slash + 1)); if (source != null) break; }
        if (source == null)
        {
            ModConsole.Warning("Кооператив: не найдена штатная сидячая поза " + description + ".");
            return null;
        }

        var byPath = new Dictionary<string, Transform>();
        foreach (var t in source.GetComponentsInChildren<Transform>(true))
            byPath[RelativePath(source, t)] = t;

        var pose = new Pose[bones.Length];
        for (var i = 0; i < bones.Length; i++)
        {
            if (byPath.TryGetValue(RelativePath(skeleton, bones[i]), out var match))
                pose[i] = new Pose { Valid = true, Position = match.localPosition, Rotation = match.localRotation };
        }
        return pose;
    }

    static string RelativePath(Transform root, Transform t)
    {
        var path = "";
        for (var current = t; current != root; current = current.parent)
        {
            var name = current.name.StartsWith("HeadPivot") ? "HeadPivot" : current.name;
            path = name + "/" + path;
        }
        return path;
    }

    static Transform CreateNameTag(Transform parent, string name)
    {
        var go = new GameObject("NameTag");
        go.transform.SetParent(parent, false);
        go.transform.localPosition = new Vector3(0, NameTagHeight, 0);
        var text = go.AddComponent<TextMesh>();
        text.font = (Font)Resources.GetBuiltinResource(typeof(Font), "Arial.ttf");
        text.text = name;
        text.fontSize = 64;
        text.characterSize = 0.01f;
        text.anchor = TextAnchor.LowerCenter;
        text.alignment = TextAlignment.Center;
        text.color = Color.white;
        go.GetComponent<MeshRenderer>().material = text.font.material;
        return go.transform;
    }
}

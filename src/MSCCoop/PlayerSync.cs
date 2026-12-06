using System.Collections.Generic;
using HutongGames.PlayMaker;
using MSCCoop.Net;
using MSCLoader;
using UnityEngine;

namespace MSCCoop;

sealed class PlayerSync(ObjectRegistry registry, PassengerSeat passenger)
{
    const double SendInterval = 0.05;
    const float CrouchDrop = 0.35f;
    public byte LocalLook { get; set; }
    public System.Func<bool> IsVomiting { get; set; }
    public System.Func<bool> IsCustomSeated { get; set; }
    public event System.Action<byte, Vector3, float, bool> PoseObserved;
    readonly Vector3[] worldPositions = new Vector3[Protocol.MaxPlayers];
    readonly float[] worldYaws = new float[Protocol.MaxPlayers];
    readonly bool[] hasWorldPose = new bool[Protocol.MaxPlayers];
    readonly bool[] seatedWorldPose = new bool[Protocol.MaxPlayers];

    // The game's gestures run in PLAYER's PlayerFunctions FSM. Hitchhiking and pushing stay in a state
    // until the key is pressed again; the middle finger and a punch pass through their state in one
    // frame and leave an animation playing, so those are held for the length of that animation.
    const string FunctionsPath = "PLAYER/Pivot/AnimPivot/Camera/FPSCamera";
    const float FallbackMoment = 0.5f;

    readonly SnapshotBuffer[] buffers = new SnapshotBuffer[Protocol.MaxPlayers];
    readonly MotionState[] renderStates = new MotionState[Protocol.MaxPlayers];
    readonly bool[] hasRenderState = new bool[Protocol.MaxPlayers];
    readonly Vec3[] observedFramePositions = new Vec3[Protocol.MaxPlayers];
    readonly float[] observedFrameYaws = new float[Protocol.MaxPlayers];
    readonly uint[] observedFrames = new uint[Protocol.MaxPlayers];
    readonly Avatar[] avatars = new Avatar[Protocol.MaxPlayers];
    readonly GameObject[] helmetTemplates = new GameObject[Protocol.MaxPlayers];
    readonly PlayerFlags[] flags = new PlayerFlags[Protocol.MaxPlayers];
    readonly uint[] frames = new uint[Protocol.MaxPlayers];
    readonly float[] pitches = new float[Protocol.MaxPlayers];
    readonly float[] lookYaws = new float[Protocol.MaxPlayers];
    readonly VehicleAvatarPose[] vehiclePoses = new VehicleAvatarPose[Protocol.MaxPlayers];
    readonly PlayerState[] lastObservedStates = new PlayerState[Protocol.MaxPlayers];
    readonly MopedKickGate kickGate = new MopedKickGate();
    readonly List<KickHook> kickHooks = new List<KickHook>();
    uint kickSequence;
    int nativeKickAttempts,kickSent,kickReceived,kickRejected;
    public string DebugMopedKickStatus => "mopedKickHooks=" + kickHooks.Count + "; nativeAttempts=" + nativeKickAttempts + "; sent=" + kickSent + "; received=" + kickReceived + "; rejected=" + kickRejected;
    readonly Gesture[] gestures = new Gesture[Protocol.MaxPlayers];
    Session session;
    Transform player;
    NetObject boat, trailer;
    Transform trailerBed;
    CharacterController controller;
    FsmGameObject pov;
    FsmString currentVehicle;
    FsmBool inMenu;
    PlayMakerFSM functions;
    PlayMakerFSM urinate;
    FsmGameObject urineFluid;
    FsmFloat playerUrine;
    GameObject smoking;
    Gesture moment;
    float momentUntil;
    float standingEyes;
    Vector3 lastPosition;
    uint lastFrame;
    double lastSendTime = double.NaN;
    SendSchedule sendSchedule;
    readonly double[] lastAcceptedTime = new double[Protocol.MaxPlayers];
    readonly bool[] hasAcceptedTime = new bool[Protocol.MaxPlayers];
    readonly bool[] deadPlayers = new bool[Protocol.MaxPlayers];
    // Called only with the canonical wear state; no local HUD/global helmet flag
    // is involved. Keep the template while a skin/avatar is being recreated.
    public void SetRemoteHelmet(byte actor, GameObject nativePhysicalTemplateOrNull)
    {
        if (actor >= avatars.Length || session == null || actor == session.LocalSlot) return;
        helmetTemplates[actor] = deadPlayers[actor] ? null : nativePhysicalTemplateOrNull;
        avatars[actor]?.SetHelmet(helmetTemplates[actor]);
    }
    public bool RemoteHelmetVisible(byte actor) => actor < avatars.Length && avatars[actor] != null && avatars[actor].HelmetVisible;
    public int RemoteHelmetMeshCount(byte actor) => actor < avatars.Length && avatars[actor] != null ? avatars[actor].HelmetMeshCount : 0;
    public void SetRemoteDead(byte slot, bool dead, double eventHostTime)
    {
        if (slot >= Protocol.MaxPlayers || session == null || slot == session.LocalSlot) return;
        deadPlayers[slot] = dead; buffers[slot].Clear(); frames[slot] = 0;
        if (dead) { helmetTemplates[slot] = null; avatars[slot]?.SetHelmet(null); }
        hasAcceptedTime[slot] = true; lastAcceptedTime[slot] = System.Math.Max(lastAcceptedTime[slot], eventHostTime);
        avatars[slot]?.SetDead(dead);
    }


    public Transform TryGetRemoteHand(ulong id)
    {
        if (session == null) return null;
        for (int i = 0; i < session.Players.Length; i++)
            if (session.Players[i] != null && session.Players[i].Id == id && i != session.LocalSlot) return avatars[i]?.RightHand;
        return null;
    }

    public void Init()
    {
        for (var i = 0; i < buffers.Length; i++)
            buffers[i] = new SnapshotBuffer();
    }

    public void Attach(Session newSession)
    {
        if (session != null) { session.MessageReceived -= OnMessage; session.PlayerLeft -= OnPlayerLeft; }
        System.Array.Clear(helmetTemplates, 0, helmetTemplates.Length);
        foreach (var avatar in avatars) avatar?.SetHelmet(null);
        RemoveKickHooks(); kickGate.Clear(); kickSequence=0;
        session = newSession;
        sendSchedule.Clear();
        session.MessageReceived += OnMessage;
        session.PlayerLeft += OnPlayerLeft;
    }

    public void Detach()
    {
        if (session != null) { session.MessageReceived -= OnMessage; session.PlayerLeft -= OnPlayerLeft; }
        RemoveKickHooks();kickGate.Clear();kickSequence=0;
        session = null;
        RemoveAll();
    }

    public void OnLevelLoaded()
    {
        RemoveKickHooks();kickGate.Clear();kickSequence=0;
        sendSchedule.Clear();
        RemoveAll();
        player = null; boat = trailer = null; trailerBed = null;
    }

    // PLAYER stays inactive until the level has finished its own loading, so it is looked up from PostLoad.
    public void OnGameReady()
    {
        var go = GameObject.Find("PLAYER");
        if (go == null)
            return;
        player = go.transform;
        boat = trailer = null; trailerBed = null;
        foreach (var obj in registry.Objects)
        {
            if (obj.Go == null) continue;
            if (obj.Go.name == "BOAT") boat = obj;
            else if (TrailerPassengerPose.IsTrailer(obj.Go.name)) { trailer = obj; trailerBed = obj.Go.transform.Find("Bed"); }
        }
        controller = go.GetComponent<CharacterController>();
        standingEyes = 0;
        var globals = PlayMakerGlobals.Instance.Variables;
        pov = globals.FindFsmGameObject("POV");
        currentVehicle = globals.FindFsmString("PlayerCurrentVehicle");
        inMenu = globals.FindFsmBool("PlayerInMenu");
        moment = Gesture.None;
        HookGestures();
        HookMopedKicks();
        lastSendTime = double.NaN;
    }

    public void ResetLocalMotion()
    {
        lastSendTime = double.NaN; lastFrame = 0; sendSchedule.Clear();
        if (player != null) lastPosition = player.position;
        moment = Gesture.None; momentUntil = 0; standingEyes = 0;
    }

    public void Update(float deltaTime)
    {
        if (session == null || session.State != SessionState.Connected || player == null)
            return;

        var hostTime = session.HostTime;
        var camera = pov.Value == null ? null : pov.Value.transform;
        for (var slot = 0; slot < avatars.Length; slot++)
        {
            var avatar = avatars[slot];
            if (avatar == null)
                continue;
            if (deadPlayers[slot]) avatar.UpdateDead(camera);
            var buffer = buffers[slot];
            buffer.AdvanceDelay(deltaTime);
            if (!buffer.Sample(hostTime - buffer.Delay, out var m))
                continue;
            renderStates[slot] = m; hasRenderState[slot] = true;
            // Vehicle proxies are interpolated later in NetRunner.Update. Resolve their
            // local-space passenger sample in LateUpdate against the final render frame.
            if (!PlayerFrameMath.RenderInLateUpdate(frames[slot])) ApplyRenderState(slot, m, camera);
        }
    }

    void Send(double hostTime, Channel channel = Channel.State)
    {
        // Dying replaces the player's controller with a ragdoll until the game reloads.
        if (controller == null)
            return;
        var position = player.position + controller.center - Vector3.up * (controller.height * 0.5f);
        var yaw = player.eulerAngles.y;
        NetObject vehicle = null;
        // BUS is nested below NPC_CARS; the scene root is not the seated vehicle.
        for (var parent = player.parent; parent != null; parent = parent.parent)
        {
            var candidate = registry.Find(parent.gameObject);
            if (candidate == null || !candidate.IsVehicle && candidate != boat) continue;
            vehicle = candidate; break;
        }
        if (boat != null && boat.Go != null && currentVehicle.Value == "Boat") vehicle = boat;
        var passengerFrame = passenger.SeatedVehicle == 0 ? null : registry.Find(passenger.SeatedVehicle);
        if (passengerFrame != null) vehicle = passengerFrame;
        uint frame = 0;
        if (vehicle != null && (vehicle.IsVehicle || vehicle == boat || vehicle == trailer && trailerBed != null))
        {
            // Seats differ per vehicle and PLAYER's feet are meaningless while seated; the eyes are not.
            var t = PassengerFrame(vehicle);
            position = t.InverseTransformPoint(pov.Value != null ? pov.Value.transform.position : position);
            yaw = PlayerFrameMath.Yaw(PlayerFrameMath.InverseDirection(ToNet(t.rotation), ToNet(player.forward)));
            frame = vehicle.Id;
        }

        // A pub chair is a world-space seat: InVehicle tells Avatar that Position is its eyes.
        if (frame == 0 && IsCustomSeated != null && IsCustomSeated() && pov.Value != null)
            position = pov.Value.transform.position;

        var velocity = frame != lastFrame
            ? default(Vec3)
            : MotionTiming.EstimateVelocity(ToNet(position - lastPosition), hostTime - lastSendTime);
        lastPosition = position;
        lastFrame = frame;
        lastSendTime = hostTime;

        var state = new PlayerState
        {
            Slot = session.LocalSlot,
            Look = LocalLook,
            Time = hostTime,
            Position = ToNet(position),
            Velocity = velocity,
            Yaw = yaw,
            Pitch = Pitch(vehicle == null ? null : PassengerFrame(vehicle)),
            LookYaw = CameraLookYaw(),
            Flags = LocalFlags(),
            Gesture = LocalGesture(frame != 0 || passenger.Seated),
            Vehicle = frame,
        };
        Observe(state);
        state.Write(session.BeginMessage(MessageType.PlayerState));
        session.Broadcast(channel);
    }

    void OnMessage(Connection from, MessageType type, BitReader reader)
    {
        if(type==MopedKickEvent.Type){OnMopedKick(from,reader);return;}
        if (type != MessageType.PlayerState)
            return;
        var state = PlayerState.Read(reader);
        if (reader.Overflow || session == null || from == null || !from.Established || !PlayerLooks.Valid(state.Look) || state.Slot >= Protocol.MaxPlayers || state.Slot == session.LocalSlot ||
            !session.IsHost && from != session.HostConnection || hasAcceptedTime[state.Slot] && state.Time <= lastAcceptedTime[state.Slot])
            return;

        if (session.IsHost)
        {
            if (state.Slot != from.Slot)
                return;
            state.Write(session.BeginMessage(MessageType.PlayerState));
            session.Broadcast(Channel.State, from);
        }

        var info = session.Players[state.Slot];
        if (player == null || info == null)
            return;
        Observe(state);
        hasAcceptedTime[state.Slot] = true; lastAcceptedTime[state.Slot] = state.Time;
        if (avatars[state.Slot] != null && avatars[state.Slot].Look != state.Look)
        { avatars[state.Slot].Destroy(); avatars[state.Slot] = null; }
        if (avatars[state.Slot] == null || frames[state.Slot] != state.Vehicle)
        {
            if (avatars[state.Slot] == null)
            {
                avatars[state.Slot] = Avatar.Create(state.Slot, info.Name, state.Look);
                avatars[state.Slot]?.SetDead(deadPlayers[state.Slot]);
                avatars[state.Slot]?.SetHelmet(helmetTemplates[state.Slot]);
            }
            buffers[state.Slot].Clear(); hasRenderState[state.Slot] = false;
            frames[state.Slot] = state.Vehicle;
            vehiclePoses[state.Slot] = null;
        }
        buffers[state.Slot].Add(state.Time, session.HostTime, new MotionState
        {
            Position = state.Position,
            Velocity = state.Velocity,
            Rotation = PlayerState.YawRotation(state.Yaw),
        });
        flags[state.Slot] = state.Flags;
        gestures[state.Slot] = state.Gesture;
        pitches[state.Slot] = state.Pitch;
        lookYaws[state.Slot] = state.LookYaw;
    }

    void Observe(PlayerState state)
    {
        lastObservedStates[state.Slot]=state;
        var position = ToUnity(state.Position); float yaw = state.Yaw;
        if (state.Vehicle != 0)
        {
            var vehicle = registry.Find(state.Vehicle); if (vehicle?.Go == null) return;
            var frame = PassengerFrame(vehicle);
            position = frame.TransformPoint(position);
            yaw = PlayerFrameMath.Yaw(ToNet(frame.rotation * ToUnity(PlayerState.YawRotation(state.Yaw)) * Vector3.forward));
        }
        if (float.IsNaN(position.x) || float.IsNaN(position.y) || float.IsNaN(position.z) || float.IsInfinity(position.x) ||
            float.IsInfinity(position.y) || float.IsInfinity(position.z) || float.IsNaN(yaw) || float.IsInfinity(yaw)) return;
        observedFramePositions[state.Slot] = state.Position; observedFrameYaws[state.Slot] = state.Yaw;
        observedFrames[state.Slot] = state.Vehicle;
        worldPositions[state.Slot] = position; worldYaws[state.Slot] = Mathf.Repeat(yaw, 360);
        bool seated = (state.Flags & PlayerFlags.InVehicle) != 0;
        seatedWorldPose[state.Slot] = seated; hasWorldPose[state.Slot] = true;
        PoseObserved?.Invoke(state.Slot, position, worldYaws[state.Slot], seated);
    }
    public bool TryGetWorldPose(byte slot, out Vector3 position, out float yaw, out bool inVehicle)
    {
        position = Vector3.zero; yaw = 0; inVehicle = false;
        if (session == null || slot >= Protocol.MaxPlayers || !hasWorldPose[slot] || deadPlayers[slot]) return false;
        position = worldPositions[slot]; yaw = worldYaws[slot]; inVehicle = seatedWorldPose[slot];
        if (observedFrames[slot] != 0)
        {
            var obj = registry.Find(observedFrames[slot]); if (obj?.Go == null) return false;
            var frame = PassengerFrame(obj);
            position = frame.TransformPoint(ToUnity(observedFramePositions[slot]));
            yaw = PlayerFrameMath.Yaw(ToNet(frame.rotation * ToUnity(PlayerState.YawRotation(observedFrameYaws[slot])) * Vector3.forward));
        }
        return true;
    }
    public bool TryGetUrinationPose(byte actor, out Vector3 position, out Quaternion rotation)
    {
        position = Vector3.zero; rotation = Quaternion.identity;
        if (session == null || session.State != SessionState.Connected || actor >= Protocol.MaxPlayers || session.Players[actor] == null || deadPlayers[actor]) return false;
        if (actor != session.LocalSlot) return avatars[actor] != null && avatars[actor].TryGetUrinationPose(out position, out rotation);
        if (player == null || controller == null || !player.gameObject.activeInHierarchy || passenger.Seated || currentVehicle != null && !string.IsNullOrEmpty(currentVehicle.Value) || IsCustomSeated != null && IsCustomSeated()) return false;
        position = player.position + controller.center - Vector3.up * (controller.height * .5f); rotation = Quaternion.Euler(0, player.eulerAngles.y, 0); return true;
    }
    public void SetUrinationVisual(byte actor, bool active, Vector3 origin)
    { if (actor < avatars.Length && avatars[actor] != null) avatars[actor].SetUrinationVisual(active, origin); }

    public uint SeatedVehicleFrame(byte actor)
    {
        if(session==null||session.State!=SessionState.Connected||actor>=Protocol.MaxPlayers||session.Players[actor]==null||deadPlayers[actor])return 0;
        if(actor==session.LocalSlot)
            return player!=null&&controller!=null&&player.gameObject.activeInHierarchy&&
                (!string.IsNullOrEmpty(currentVehicle?.Value)||passenger.Seated)?lastFrame:0;
        return hasWorldPose[actor]&&seatedWorldPose[actor]?observedFrames[actor]:0;
    }

    public bool IsSeatOccupied(uint vehicleId, Vector3 seatWorldEyes)
    {
        if (session == null || vehicleId == 0) return false;
        for (byte slot = 0; slot < Protocol.MaxPlayers; slot++)
        {
            if (slot == session.LocalSlot || session.Players[slot] == null || deadPlayers[slot] || !hasWorldPose[slot] ||
                frames[slot] != vehicleId || (flags[slot] & PlayerFlags.InVehicle) == 0) continue;
            if (TryGetWorldPose(slot, out var current, out _, out _) && (current - seatWorldEyes).sqrMagnitude < .35f * .35f) return true;
        }
        return false;
    }
    public bool RestoreOnFoot(Vector3 feet, float yaw)
    {
        if (player == null || controller == null) return false;
        controller.enabled = false; player.parent = null;
        player.position = feet - controller.center + Vector3.up * (controller.height * .5f);
        player.rotation = Quaternion.Euler(0, yaw, 0);
        var globals = PlayMakerGlobals.Instance.Variables;
        foreach (var name in new[] { "PlayerSeated", "PlayerStop" })
        { var value = globals.FindFsmBool(name); if (value != null) value.Value = false; }
        if (currentVehicle != null) currentVehicle.Value = "";
        var crouch = player.gameObject.GetPlayMaker("Crouch");
        var inCar = crouch?.FsmVariables.FindFsmBool("PlayerInCar"); if (inCar != null) inCar.Value = false;
        controller.enabled = true; ResetLocalMotion(); return true;
    }

    void ApplyRenderState(int slot, MotionState motion, Transform camera)
    {
        var avatar = avatars[slot]; if (avatar == null) return;
        var position = ToUnity(motion.Position); var rotation = ToUnity(motion.Rotation);
        VehicleAvatarPose profile = null;
        if (frames[slot] != 0)
        {
            var vehicle = registry.Find(frames[slot]);
            // An unresolved/destroyed vehicle frame is not a world-space position.
            if (vehicle?.Go == null) return;
            var frame = PassengerFrame(vehicle);
            position = frame.TransformPoint(position); rotation = frame.rotation * rotation;
            if(VehicleAvatarPose.Supported(vehicle.Go.name))
            { if(vehiclePoses[slot]==null)vehiclePoses[slot]=new VehicleAvatarPose(vehicle);profile=vehiclePoses[slot]; }
        }
        avatar.Apply(position, rotation, ToUnity(motion.Velocity), flags[slot], gestures[slot], camera,
            UsesTablePose(frames[slot], flags[slot]),
            trailer != null && frames[slot] == trailer.Id ? trailerBed : null, profile);
    }

    public void LateUpdate(float deltaTime)
    {
        // Sample only after PassengerSeat.LateUpdate has fixed the current frame's
        // final eye anchor. There is one scheduler and one send point per frame.
        if (session != null && session.State == SessionState.Connected && player != null)
        {
            var hostTime = session.HostTime;
            if (sendSchedule.TryAdvance(hostTime, SendInterval)) Send(hostTime);
        }
        var camera = pov?.Value == null ? null : pov.Value.transform;
        for (var slot = 0; slot < avatars.Length; slot++)
        {
            if (hasRenderState[slot] && PlayerFrameMath.RenderInLateUpdate(frames[slot]))
                ApplyRenderState(slot, renderStates[slot], camera);
            avatars[slot]?.LateUpdate(pitches[slot], deltaTime, lookYaws[slot]);
        }
    }

    // Taken from where the camera looks, not from one transform's angles: which object in the
    // player's hierarchy carries the vertical look is an implementation detail of the game.
    float Pitch(Transform frame)
    {
        if (pov.Value == null) return 0;
        var forward = ToNet(pov.Value.transform.forward);
        if (frame != null) forward = PlayerFrameMath.InverseDirection(ToNet(frame.rotation), forward);
        return PlayerFrameMath.Pitch(forward);
    }

    float CameraLookYaw()
    {
        if(player==null||pov?.Value==null)return 0;
        var direction=player.InverseTransformDirection(pov.Value.transform.forward);
        float value=Mathf.Atan2(direction.x,direction.z)*Mathf.Rad2Deg;
        return float.IsNaN(value)||float.IsInfinity(value)?0:Mathf.Clamp(value,-65,65);
    }
    sealed class KickAttemptAction : FsmStateAction
    {
        public System.Action Callback;
        public override void OnEnter(){Callback?.Invoke();Finish();}
    }
    sealed class KickHook { public PlayMakerFSM Fsm; public FsmState State; public KickAttemptAction Action; }
    void HookMopedKicks()
    {
        RemoveKickHooks();
        foreach(var obj in registry.Objects)
        {
            if(obj.Go==null||!VehicleAvatarPose.IsMopedName(obj.Go.name))continue;
            var fsm=obj.Go.transform.Find("Starter")?.gameObject.GetPlayMaker("Starter");
            var state=fsm?.GetState("Start or not");if(state==null)continue;
            bool native=false;
            foreach(var action in state.Actions)if(action is HutongGames.PlayMaker.Actions.PlayAnimation play&&play.animName.Value=="jonnez_crank")native=true;
            if(!native)continue;
            var hook=new KickAttemptAction {Callback=()=>NativeMopedKick(obj)};hook.Init(state);
            var actions=new FsmStateAction[state.Actions.Length+1];actions[0]=hook;System.Array.Copy(state.Actions,0,actions,1,state.Actions.Length);state.Actions=actions;
            kickHooks.Add(new KickHook {Fsm=fsm,State=state,Action=hook});
        }
    }
    void RemoveKickHooks()
    {
        foreach(var hook in kickHooks)
        {
            hook.Action.Callback=null;
            if(hook.Fsm==null||hook.State==null)continue;
            var remaining=new List<FsmStateAction>();foreach(var action in hook.State.Actions)if(action!=hook.Action)remaining.Add(action);
            hook.State.Actions=remaining.ToArray();
        }
        kickHooks.Clear();
    }
    void NativeMopedKick(NetObject bike)
    {
        if(session==null||session.State!=SessionState.Connected||session.HoldGameMessages||player==null||controller==null||
            !player.gameObject.activeInHierarchy||bike?.Go==null||string.IsNullOrEmpty(currentVehicle?.Value)||kickSequence==uint.MaxValue)return;
        bool belongs=false;for(var parent=player.parent;parent!=null;parent=parent.parent)if(parent==bike.Go.transform){belongs=true;break;}
        if(!belongs)return; // Replicated engine FSMs never create another actor's attempt.
        nativeKickAttempts++;
        Send(session.HostTime,Channel.Control); // Ordered canonical frame before the attempt.
        var packet=new MopedKickEvent.Packet {Actor=session.LocalSlot,Vehicle=bike.Id,Sequence=++kickSequence};
        if(session.IsHost){if(AcceptMopedKick(packet,session.LocalSlot)){kickSent++;RelayMopedKick(packet,null);}else kickRejected++;}
        else{MopedKickEvent.Write(session.BeginMessage(MopedKickEvent.Type),packet);session.Send(session.HostConnection,Channel.Control);kickSent++;}
    }
    bool AcceptMopedKick(MopedKickEvent.Packet packet,byte sender)
    {
        var obj=registry.Find(packet.Vehicle);
        bool live=packet.Actor<Protocol.MaxPlayers&&session.Players[packet.Actor]!=null&&!deadPlayers[packet.Actor]&&
            hasWorldPose[packet.Actor]&&seatedWorldPose[packet.Actor];
        var head=obj?.Go==null?null:obj.Go.transform.Find("LOD/DriverHeadPivot");
        live = live && head!=null && TryGetWorldPose(packet.Actor,out var actorEyes,out _,out _) && Vector3.Distance(actorEyes,head.position)<.60f;
        return kickGate.Accept(packet,sender,packet.Actor<Protocol.MaxPlayers?observedFrames[packet.Actor]:0,
            obj==null?Ownership.NoOwner:obj.Owner.Owner,live,obj?.Go!=null&&VehicleAvatarPose.IsMopedName(obj.Go.name),session.Now);
    }
    void RelayMopedKick(MopedKickEvent.Packet packet,Connection sender)
    {
        // Re-forward the authenticated pose on this same reliable stream: a
        // first attempt cannot overtake the driver's unreliable seat snapshot.
        lastObservedStates[packet.Actor].Write(session.BeginMessage(MessageType.PlayerState));session.Broadcast(Channel.Control,sender);
        MopedKickEvent.Write(session.BeginMessage(MopedKickEvent.Type),packet);session.Broadcast(Channel.Control,sender);
    }
    void OnMopedKick(Connection from,BitReader reader)
    {
        if(session==null||session.State!=SessionState.Connected||session.HoldGameMessages||from==null||!from.Established||from.Loading||
            !session.IsHost&&from!=session.HostConnection||!MopedKickEvent.Read(reader,out var packet))return;
        byte sender=session.IsHost?from.Slot:packet.Actor;
        if(!AcceptMopedKick(packet,sender)){kickRejected++;return;}
        kickReceived++;avatars[packet.Actor]?.StartMopedKick();
        if(session.IsHost)RelayMopedKick(packet,from);
    }

    void HookGestures()
    {
        var camera = GameObject.Find(FunctionsPath);
        functions = camera == null ? null : camera.GetPlayMaker("PlayerFunctions");
        if (functions == null)
            return;
        var piss = camera.transform.Find("Piss");
        urinate = piss == null ? null : piss.gameObject.GetPlayMaker("Logic");
        urineFluid = urinate?.FsmVariables.FindFsmGameObject("Fluid");
        playerUrine = PlayMakerGlobals.Instance.Variables.FindFsmFloat("PlayerUrine");
        var cigarette = camera.transform.Find("FPSCamera/Smoking");
        smoking = cigarette == null ? null : cigarette.gameObject;
        var finger = ClipLength(camera.transform, "FPSCamera/MiddleFinger/Pivot", "middlefinger");
        var fist = ClipLength(camera.transform, "FPSCamera/Fist/Pivot", "fist_throw");
        functions.FsmInject("Finger", () => Moment(Gesture.Finger, finger), index: 0);
        functions.FsmInject("Fist", () => Moment(Gesture.Hit, fist), index: 0);
    }

    static float ClipLength(Transform root, string path, string clip)
    {
        var target = root.Find(path);
        var animation = target == null ? null : target.GetComponent<Animation>();
        var state = animation == null ? null : animation[clip];
        return state == null ? FallbackMoment : state.length;
    }

    void Moment(Gesture gesture, float length)
    {
        moment = gesture;
        momentUntil = Time.time + length;
    }

    Gesture LocalGesture(bool seated)
    {
        if (IsVomiting != null && IsVomiting()) return Gesture.Vomit;
        if (inMenu != null && inMenu.Value)
            return Gesture.None;
        if (Time.time < momentUntil && (!seated || moment == Gesture.Finger))
            return moment;
        if (!seated && functions != null)
        {
            switch (functions.ActiveStateName)
            {
                case "Finger 2":
                case "Thumb Up":
                    return Gesture.Hitchhike;
                case "On":
                    return Gesture.Push;
            }
        }
        // The stream runs in these states of the game's Piss logic; the cigarette is out while
        // its Smoking object is active.
        if (urinate != null && urinate.gameObject.activeInHierarchy && playerUrine != null && playerUrine.Value > 0 &&
            urineFluid != null && urineFluid.Value != null && urineFluid.Value.activeInHierarchy)
        {
            var state = urinate.ActiveStateName;
            if (state == "Full power" || state == "Pump" || state == "State 4")
                return Gesture.Urinate;
        }
        return smoking != null && smoking.activeSelf ? Gesture.Smoke : Gesture.None;
    }

    Transform PassengerFrame(NetObject obj) => obj == trailer && trailerBed != null ? trailerBed : BoatPassengerFrame.Resolve(obj);

    // Only the custom pub chairs use world-space seated eyes. Native vehicle seats retain their own pose.
    static bool UsesTablePose(uint frame, PlayerFlags flags) => frame == 0 && (flags & PlayerFlags.InVehicle) != 0;

    PlayerFlags LocalFlags()
    {
        if (passenger.IsTrailerSeated)
            return PlayerFlags.InVehicle | (passenger.TrailerCrouchAmount > .15f ? PlayerFlags.Crouching : PlayerFlags.None);
        if (!string.IsNullOrEmpty(currentVehicle.Value) || passenger.Seated || IsCustomSeated != null && IsCustomSeated())
            return PlayerFlags.InVehicle;
        if (pov.Value == null)
            return PlayerFlags.None;
        var feet = player.position.y + controller.center.y - controller.height * 0.5f;
        var eyes = pov.Value.transform.position.y - feet;
        standingEyes = Mathf.Max(standingEyes, eyes);
        return eyes < standingEyes - CrouchDrop ? PlayerFlags.Crouching : PlayerFlags.None;
    }

    void OnPlayerLeft(PlayerInfo player) => Remove(player.Slot);
    void Remove(byte slot)
    {
        if (slot >= avatars.Length) return;
        helmetTemplates[slot] = null;
        hasWorldPose[slot] = false; seatedWorldPose[slot] = false; hasRenderState[slot] = false;
        observedFrames[slot] = 0; observedFramePositions[slot] = default(Vec3); observedFrameYaws[slot] = 0;
        hasAcceptedTime[slot] = false; lastAcceptedTime[slot] = 0; deadPlayers[slot] = false;
        if (avatars[slot] != null) avatars[slot].Destroy();
        avatars[slot] = null;
        gestures[slot] = Gesture.None; lookYaws[slot]=0; vehiclePoses[slot]=null; kickGate.Remove(slot);
        buffers[slot].Clear();
    }

    void RemoveAll()
    {
        for (byte i = 0; i < avatars.Length; i++)
            Remove(i);
    }

    static Vec3 ToNet(Vector3 v) => new(v.x, v.y, v.z);
    static Quat ToNet(Quaternion q) => new(q.x, q.y, q.z, q.w);
    static Vector3 ToUnity(Vec3 v) => new(v.X, v.Y, v.Z);
    static Quaternion ToUnity(Quat q) => new(q.X, q.Y, q.Z, q.W);
}

// Pure frame calculations are also exercised by headless tests; they never invoke Unity.
static class PlayerFrameMath
{
    public static bool RenderInLateUpdate(uint vehicle) => vehicle != 0;
    static bool Finite(float value) => !float.IsNaN(value) && !float.IsInfinity(value);
    public static Vec3 InverseDirection(Quat rotation, Vec3 direction)
    {
        if (!Finite(rotation.X) || !Finite(rotation.Y) || !Finite(rotation.Z) || !Finite(rotation.W) ||
            !Finite(direction.X) || !Finite(direction.Y) || !Finite(direction.Z)) return default(Vec3);
        var q = rotation.Normalized; var inverse = new Quat(-q.X, -q.Y, -q.Z, q.W);
        var v = inverse * new Quat(direction.X, direction.Y, direction.Z, 0) * q;
        return new Vec3(v.X, v.Y, v.Z);
    }
    public static float Yaw(Vec3 direction)
    {
        if (!Finite(direction.X) || !Finite(direction.Z)) return 0;
        double degrees = System.Math.Atan2(direction.X, direction.Z) * (180 / System.Math.PI);
        return (float)(degrees < 0 ? degrees + 360 : degrees);
    }
    public static float Pitch(Vec3 direction)
    {
        if (!Finite(direction.X) || !Finite(direction.Y) || !Finite(direction.Z)) return 0;
        double horizontal = System.Math.Sqrt((double)direction.X * direction.X + (double)direction.Z * direction.Z);
        return (float)(-System.Math.Atan2(direction.Y, horizontal) * (180 / System.Math.PI));
    }
}

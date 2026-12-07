using System.Collections.Generic;
using HutongGames.PlayMaker;
using MSCCoop.Net;
using MSCLoader;
using UnityEngine;

namespace MSCCoop;

// Distributed physics authority: whoever moves an object simulates it and streams it, everyone
// else follows a kinematic copy. The host arbitrates ownership; unowned world
// objects have one effective writer on the host.
sealed partial class ObjectSync
{
    const double SendInterval = 0.05;
    const float ClaimSpeed = 0.15f;
    const float ClaimAngularSpeed = 0.5f;
    const float RestSpeed = 0.05f;
    const float RestAngularSpeed = 0.1f;
    const int RestStepsToRelease = 16;
    const int BodyCheckInterval = 50;
    const int MaxPacketsPerSend = 2;
    const int SnapshotChunk = 150;
    const int VehicleSendDivider = 2;
    const float RpmSmoothing = 0.3f;
    const float LoadReach = 0.5f;
    const float PushRange = 10f;
    const float PushMargin = 0.05f;
    const string DeliveryPrefix = "s:STORE/Boxes/";
    const double DeliveryCheckInterval = 1;
    const int AttachCheckInterval = 50;
    const int AttachedCountBits = 6;
    const int MaxAttachedPerVehicle = (1 << AttachedCountBits) - 1;
    const float LocalRange = 8f;
    const int LocalBits = 16;
    const float LocalSmoothing = 0.25f;
    const float LocalRefreshSeconds = 1f;
    const string ReanchorEvent = "MSCCOOP_REANCHOR";
    const string StartEngineEvent = "MSCCOOP_START_ENGINE";

    static readonly string[] EngineRunningStates = { "Start engine", "Crank up", "Running", "Motor running", "Start" };

    // The pickup ray ignores the layer the game itself gives an item while it is in a hand.
    const int HeldElsewhereLayer = 16;

    const string HandPath = "PLAYER/Pivot/AnimPivot/Camera/FPSCamera/1Hand_Assemble/Hand";
    static readonly string[] PickupStates = { "Set pivot", "Set pivot 2", "Tool picked" };
    static readonly string[] DropStates = { "Drop part", "Drop part 2", "Drop tool" };
    const string DriveState = "Player in car";
    // Passing out leaves the driver's seat of most vehicles through its own state, not Create player.
    static readonly string[] LeaveStates = { "Create player", "Create player 2", "Passout" };
    const string LeaveEvent = "MSCCOOP_LEAVE_SEAT";
    const double SeatCheckInterval = 1;

    readonly ObjectRegistry registry = new();
    readonly Ownership table = new();
    readonly NativeRouteBus routeBus = new();
    readonly BoatRigSync boatRig = new();
    readonly GifuParkingSync gifuParking;
    readonly ReplicaCollisionGuard replicaCollisions = new();
    readonly CargoSupportAuthority cargoSupports = new();
    readonly Dictionary<NetObject, int> cargoSeeds = new();
    readonly List<Connection> pendingSnapshots = new();
    readonly List<NetObject> deliveries = new();
    readonly List<bool> delivered = new();
    double nextDeliveryCheck;
    readonly List<KeyValuePair<uint, OwnerInfo>> released = new();
    readonly List<NetObject> claimNextStep = new();
    readonly List<Collider> boundsColliders = new();
    readonly List<NetObject> attached = new();
    sealed class ProxyJoint
    {
        public Joint Joint;
        public Rigidbody Body, ConnectedBody;
        public Quaternion ReferenceRotation;
        public bool HasReferenceRotation;
        public Vector3 ConnectedAnchor;
        public bool AutoConfigure;
        public float BreakForce, BreakTorque;
    }
    sealed class HingeAngleFrame
    {
        public HingeJoint Joint;
        public Rigidbody Body, Anchor;
        public Quaternion NeutralRelative;
        public float Offset, NativeMin, NativeMax;
        public bool Adjusted, Pending, Reframed, NativePanel;
        public int NativeRestores;
        public int AfterStep;
    }
    readonly Dictionary<HingeJoint, HingeAngleFrame> hingeAngles = new();
    readonly List<HingeJoint> staleAngleFrames = new();
    sealed class HingeCollider
    {
        public Collider Collider;
        public bool Trigger, Convex;
    }
    sealed class HingeMotion
    {
        public NetObject Part, Anchor;
        public byte Owner;
        public Vector3 Position;
        public Quaternion Rotation;
        public bool HasPose, CollisionsIsolated;
        public int HandoffLatchReleases;
        public int PreparePhase, PrepareAfterStep, CompletedPreparations;
        public float CreatedCanonical, FirstSolverAngle, FirstSolverCanonical;
        public ProxyJoint PreparedHinge;
        public HingeAngleFrame PreparedFrame;
        public HingeJoint ForceSuspendedHinge;
        public JointLimits PreparedLimits;
        public bool ForceFlagsSuspended, PreparedUseLimits, PreparedUseMotor, PreparedUseSpring;
        public int ForceFlagRestores;
        public readonly List<ProxyJoint> HandoffLatches = new();
        public readonly List<ProxyJoint> Joints = new();
        public readonly List<HingeCollider> Collisions = new();
    }
    readonly Dictionary<NetObject, HingeMotion> hingeMotions = new();
    sealed class RecentHold { public byte Actor; public double ReleasedAt; }
    readonly Dictionary<NetObject, RecentHold> recentHolds = new();
    readonly List<NetObject> staleHinges = new();
    Session session;
    PlayMakerFSM pickUp;
    FsmGameObject pickedObject;
    bool built;
    bool worldReady;
    int fixedStep;
    int sendCursor;
    int sendTick;
    SendSchedule sendSchedule;
    double nextSeatCheck;
    FsmString currentVehicle;

    public ObjectSync(){gifuParking=new GifuParkingSync(registry,this);PhysicsWriterPreparing+=gifuParking.Preparing;}
    public bool IsGifuParkingUse(PlayMakerFSM fsm)=>GifuParkingSync.Claims(fsm);
    public bool TryPublishGifuParking(PlayMakerFSM fsm,int index,out ushort epoch)=>gifuParking.TryPublish(fsm,index,out epoch);
    public bool AcceptGifuParking(Connection from,int index,ushort epoch,uint sequence)=>gifuParking.Accept(from,index,epoch,sequence);
    public bool ReceiveGifuParkingSeed(Connection from,int index,ushort epoch,uint ack)=>gifuParking.ReceiveSeed(from,index,epoch,ack);
    public bool IsGifuParkingDependencyReady(NetObject obj)=>gifuParking.DependencyReady(obj);
    public void PrepareGifuParkingReplay(int index,ushort epoch)=>gifuParking.ObserveToggle(index,epoch);
    public string GifuParkingReplayEvent(int index)=>gifuParking.ReplayEvent(index);
    public void DumpGifuParking(System.IO.TextWriter writer)=>gifuParking.Dump(writer);

    bool Active => session != null && session.State == SessionState.Connected && built;
    byte Local => session.LocalSlot;

    public ObjectRegistry Registry => registry;

    public void Attach(Session newSession)
    {
        session = newSession;
        sendSchedule.Clear();
        recentHolds.Clear();
        table.Clear();
        ClearAuthority();
        ResetSnapshotTransmission();
        session.MessageReceived += OnMessage;
        session.PlayerLeft += OnPlayerLeft;
    }

    public void Detach()
    {
        gifuParking.Clear();
        if (session != null) { session.MessageReceived -= OnMessage; session.PlayerLeft -= OnPlayerLeft; }
        ResetTrailer(); recoveryInstalled.Clear(); nextRecoveryStatus = 0;
        ClearAuthority();
        ClearNativeDrops();
        boundsColliders.Clear();
        ResetSnapshotTransmission();
        boatRig.Clear();
        RestoreAllHingeJoints();
        hingeMotions.Clear();
        recentHolds.Clear();
        foreach (var obj in registry.Objects)
        {
            EndProxy(obj);
            if (obj.Go == null) continue;
            if (!obj.IsVehicle && obj.Go.layer == HeldElsewhereLayer && (pickedObject == null || pickedObject.Value != obj.Go))
                obj.Go.layer = obj.Layer;
            if (obj.SeatTriggers != null)
                foreach (var trigger in obj.SeatTriggers)
                    if (trigger != null) trigger.enabled = true;
        }
        replicaCollisions.Clear(); cargoSupports.Clear(); cargoSeeds.Clear();
        routeBus.Clear();
        session = null;
        built = false;
    }

    public void OnLevelLoaded()
    {
        gifuParking.Clear();
        ClearAuthority();
        ClearNativeDrops();
        boundsColliders.Clear();
        ResetSnapshotTransmission();
        boatRig.Clear();
        replicaCollisions.Clear(); cargoSupports.Clear(); cargoSeeds.Clear(); routeBus.Clear();
        ResetTrailer(); recoveryInstalled.Clear(); nextRecoveryStatus = 0;
        built = false;
        sendSchedule.Clear();
        worldReady = false;
        attached.Clear();
        recentHolds.Clear();
        RestoreAllHingeJoints();
        hingeMotions.Clear();
        hingeAngles.Clear(); staleAngleFrames.Clear();
        if (Application.loadedLevelName == "GAME" && session != null)
            registry.CaptureAwake();
        else
            registry.Clear();
    }

    public void OnSceneCloned()
    {
        if (Application.loadedLevelName == "GAME" && session != null && !built)
            registry.CaptureAwake();
    }

    public void OnGameReady()
    {
        if (session == null)
            return;
        registry.Build();
        built = true;
        gifuParking.Bind(session);
        if (!boatRig.Bind(registry, session, table))
            ModConsole.Error("Кооператив: не найдена штатная физическая сборка лодки. Проверьте версию игры.");
        routeBus.Bind(registry, session.IsHost);
        if (routeBus.Object != null)
        {
            var bus = routeBus.Object;
            if (session.IsHost)
            {
                table.TryClaim(bus.Id, 0, true, out var owner);
                ApplyOwner(bus, owner);
            }
            else ApplyOwner(bus, new OwnerInfo { Owner = 0, Held = true });
        }
        HookPickup();
        FindDeliveries();
        currentVehicle = PlayMakerGlobals.Instance.Variables.FindFsmString("PlayerCurrentVehicle");
        HookVehicles();
        BindTrailer();
        BindAuthority();
        ModConsole.Print("Кооператив: предметов для синхронизации: " + registry.Objects.Count + ".");

        if (session.IsHost)
        {
            worldReady = true;
            FlushPendingSnapshots();
            return;
        }
        var w = session.BeginMessage(MessageType.ObjectHello);
        w.WriteUShort((ushort)registry.Objects.Count);
        w.WriteUInt(registry.Hash);
        w.WriteUShort((ushort)registry.Fsms.Count);
        w.WriteUInt(registry.FsmHash);
        session.Send(session.HostConnection, Channel.Control);
    }

    public void FixedUpdate()
    {
        if (!Active)
            return;
        fixedStep++;
        NativeDropFixedUpdate();
        AuthorityFixedUpdate();
        boatRig.FixedUpdate();
        routeBus.Enforce();
        for (var i = 0; i < claimNextStep.Count; i++)
            Claim(claimNextStep[i], held: false);
        claimNextStep.Clear();
        var hostTime = session.HostTime;
        var dt = Time.fixedDeltaTime;

        var objects = registry.Objects;
        for (var i = objects.Count - 1; i >= 0; i--)
        {
            var obj = objects[i];
            if (obj.Go == null)
            {
                Gone(obj);
                continue;
            }
            if (IsNativeWearableSuspended(obj)) continue;
            if (boatRig.Manages(obj)) continue;
            var body = Body(obj);
            EnforceAuthority(obj);
            if (hingeMotions.ContainsKey(obj)) continue;
            if (!obj.IsVehicle && fixedStep >= obj.NextAttachCheck)
                UpdateAttachment(obj, body);
            if (fixedStep % 5 == 0)
            {
                replicaCollisions.Update(obj, Local);
                UpdateCargoSupport(obj);
            }
            if (cargoSeeds.TryGetValue(obj, out var seedDeadline))
            {
                if (obj.Owner.Owner != Local || obj.Owner.Held || fixedStep > seedDeadline || TrySeedCargo(obj)) cargoSeeds.Remove(obj);
            }
            if (obj.AttachedTo != null)
                continue;
            if (obj.Proxy)
            {
                ApplyProxy(obj, body, hostTime, dt);
                continue;
            }
            if (body == null || body.isKinematic)
                continue;

            if (obj.Owner.Owner == Local)
            {
                if (!obj.Owner.Held && !cargoSupports.IsBound(obj) && !(obj == flatbed && hitchReady && hitchAttached))
                    TrackRest(obj, body);
            }
            else if (session.IsHost && !obj.Owner.IsOwned && worldReady && !body.IsSleeping()
                && (body.velocity.sqrMagnitude > ClaimSpeed * ClaimSpeed
                    || body.angularVelocity.sqrMagnitude > ClaimAngularSpeed * ClaimAngularSpeed))
            {
                ClaimMoving(obj);
            }
        }

        kekmetRig.FixedUpdate();
        UpdateHingeMotions();
        for (var i = 0; i < attached.Count; i++)
        {
            var obj = attached[i];
            if (hingeMotions.ContainsKey(obj)) continue;
            var body = Body(obj);
            if (body == null)
                continue;
            if (IsPhysicsWriterReady(obj.AttachedTo))
            {
                EndProxy(obj);
                continue;
            }
            if (!obj.Proxy)
            {
                CaptureLocalPose(obj);
                BeginProxy(obj);
            }
            FollowVehicle(obj, body);
        }
    }

    void UpdateCargoSupport(NetObject cargo)
    {
        if (!session.IsHost && cargo.Owner.Owner != Local || !CargoSupportAuthority.Eligible(cargo)) { cargoSupports.Remove(cargo); return; }
        NetObject support = null;
        if (TryGetBounds(cargo.Go, out var bounds)) cargoSupports.TryFind(cargo, bounds, registry, out support);
        if (!cargoSupports.Observe(cargo, support, out var carrier)) return;
        if (!session.IsHost) return; // Local observation only prevents redundant rest releases; the host arbitrates.
        var actor = CargoSupportAuthority.EffectiveOwner(carrier.Owner.Owner);
        if (actor >= Protocol.MaxPlayers) return;
        cargo.RestSteps = 0;
        if (cargo.Owner.Owner == actor && !cargo.Owner.Held) return;
        // Only the host may transfer an unheld load. Publish only the final owner revision;
        // a delayed release/state from the old writer cannot claim it back.
        var current = table.Get(cargo.Id);
        if (current.Held) { cargoSupports.Remove(cargo); return; }
        TransferCanonical(cargo, actor, false);
    }

    bool TrySeedCargo(NetObject cargo)
    {
        return cargo.Owner.Owner == Local && TryGetBounds(cargo.Go, out var bounds) &&
            cargoSupports.TryFind(cargo, bounds, registry, out var carrier) &&
            CargoSupportAuthority.EffectiveOwner(carrier.Owner.Owner) == Local && cargoSupports.Seed(cargo, carrier);
    }
    void RequestCargoSeed(NetObject cargo)
    {
        if (!CargoSupportAuthority.Eligible(cargo) || cargo.Owner.Owner != Local) return;
        if (!TrySeedCargo(cargo)) cargoSeeds[cargo] = fixedStep + 10;
    }

    // Body panels, doors, seats, the battery and the fuel tank stay rigidbodies after they are
    // installed and are jointed to the car, and an engine block on the hoist is jointed to the hoist.
    // Owned or interpolated apart from what it is jointed to, a joint pulls that body towards a part
    // that lags behind it, so a jointed part moves with whoever owns the body it hangs on.
    void UpdateAttachment(NetObject obj, Rigidbody body)
    {
        if (boatRig.Manages(obj)) return;
        obj.NextAttachCheck = fixedStep + AttachCheckInterval;
        // A joint does not move a kinematic body: the pivot the hoist's chain hangs from holds the hook,
        // it does not follow it.
        var gameKinematic = body != null && body.isKinematic && !obj.Proxy && obj.AttachedTo == null;
        var joint = body == null || gameKinematic ? null : obj.Go.GetComponent<Joint>();
        var parent = joint == null || joint.connectedBody == null ? null : registry.Find(joint.connectedBody.gameObject);
        // A door hinged to a fixed pivot swings on its own and is synced like any free body.
        if (parent == obj || parent?.AttachedTo == obj || parent != null && parent.FixedAnchor)
            parent = null;
        if (parent != null) replicaCollisions.Restore(obj);
        if (parent == obj.AttachedTo)
            return;
        if (Diagnostics.Logging)
            Diagnostics.Log("attach " + obj.Id.ToString("x8") + " " + obj.Key + " -> " + (parent == null ? "none" : parent.Key));
        if (obj.AttachedTo != null)
            Unattach(obj);
        if (parent == null)
        {
            if (IsPhysicsWriterReady(obj)) EndProxy(obj);
            else BeginProxy(obj);
            return;
        }
        obj.AttachedTo = parent;
        parent.Vehicle?.Attached.Add(obj);
        attached.Add(obj);
        CaptureLocalPose(obj);
        if (obj.Owner.Owner == Local) Release(obj,withPose:false);
        else CancelLocalClaim(obj);
    }

    void Unattach(NetObject obj)
    {
        if (hingeMotions.TryGetValue(obj, out var motion)) RestoreHingeJoint(motion);
        hingeMotions.Remove(obj);
        obj.AttachedTo.Vehicle?.Attached.Remove(obj);
        attached.Remove(obj);
        obj.AttachedTo = null;
    }

    static void CaptureLocalPose(NetObject obj)
    {
        var vehicle = obj.AttachedTo.Go.transform;
        var inverse = Quaternion.Inverse(vehicle.rotation);
        obj.LocalPosition = obj.LocalPositionTarget = inverse * (obj.Go.transform.position - vehicle.position);
        obj.LocalRotation = obj.LocalRotationTarget = inverse * obj.Go.transform.rotation;
    }

    // Placed from the pose the car is being moved to, not from where it is, so car and part arrive together.
    static void FollowVehicle(NetObject obj, Rigidbody body)
    {
        if (!body.isKinematic)
        {
            obj.GameKinematic = false;
            body.isKinematic = true;
        }
        var vehicle = obj.AttachedTo;
        var position = vehicle.HasTarget ? vehicle.TargetPosition : vehicle.Go.transform.position;
        var rotation = vehicle.HasTarget ? vehicle.TargetRotation : vehicle.Go.transform.rotation;
        obj.LocalPosition = Vector3.Lerp(obj.LocalPosition, obj.LocalPositionTarget, LocalSmoothing);
        obj.LocalRotation = Quaternion.Slerp(obj.LocalRotation, obj.LocalRotationTarget, LocalSmoothing);
        body.MovePosition(position + rotation * obj.LocalPosition);
        body.MoveRotation(rotation * obj.LocalRotation);
    }


    // Hinges have their own short-lived authority, independently of who drives
    // the car. Otherwise FollowVehicle makes a passenger's kinematic door unable
    // to open, and parked cars never send their local panel angles at all.
    public NetObject FindHingedPart(PlayMakerFSM fsm)
    {
        var own = registry.Find(fsm.gameObject);
        if (own != null) return own;
        foreach (var name in new[] { "Door", "Bootlid", "Hood" })
        {
            var value = fsm.FsmVariables.FindFsmGameObject(name);
            var part = value == null ? null : registry.Find(value.Value);
            if (part != null) return part;
        }
        for (var t = fsm.transform.parent; t != null; t = t.parent)
        {
            var part = registry.Find(t.gameObject);
            if (part != null) return part;
        }
        return null;
    }
    NetObject HingeAnchor(NetObject part)
    {
        if (part == null || part.Go == null) return null;
        var hinge = part.Go.GetComponent<HingeJoint>();
        if (hinge == null) return null;
        if (hinge.connectedBody != null) return registry.Find(hinge.connectedBody.gameObject);
        if (hingeMotions.TryGetValue(part, out var motion) && (motion.Owner != Local || motion.PreparePhase != 0))
            foreach (var flag in motion.Joints) if (flag.Joint == hinge) return motion.Anchor;
        return null;
    }
    public bool BeginHingedMotion(NetObject part, byte owner)
    {
        var anchor = HingeAnchor(part);
        if (!Active || anchor == null || owner >= Protocol.MaxPlayers || hingeMotions.Count >= 64 && !hingeMotions.ContainsKey(part)) return false;
        if (!hingeMotions.TryGetValue(part, out var motion)) hingeMotions[part] = motion = new HingeMotion { Part = part };
        bool wasProxy = part.Proxy || motion.Joints.Count != 0;
        CancelHingePreparation(motion);
        motion.Anchor = anchor;
        motion.Owner = owner;
        motion.HasPose = false;
        var partBody = Body(part); var anchorBody = Body(anchor);
        var anchorRotation = anchorBody == null ? anchor.Go.transform.rotation : anchorBody.rotation;
        var anchorPosition = anchorBody == null ? anchor.Go.transform.position : anchorBody.position;
        var inverse = Quaternion.Inverse(anchorRotation);
        motion.Position = inverse * ((partBody == null ? part.Go.transform.position : partBody.position) - anchorPosition);
        motion.Rotation = inverse * (partBody == null ? part.Go.transform.rotation : partBody.rotation);
        motion.HandoffLatches.Clear();
        if (owner == Local)
        {
            // A proxy-born open latch has been disconnected while kinematic. Its
            // reaction can be shared with the hinge after reconnect, so the native
            // closing torque no longer breaks it at its authored threshold. Keep
            // only these inherited constraint identities for exact torque entry.
            foreach (var flag in motion.Joints)
                if (flag.Joint != null && flag.Joint is FixedJoint && flag.Joint.gameObject == part.Go && flag.BreakForce == float.PositiveInfinity &&
                    flag.BreakTorque > 0 && flag.BreakTorque <= 1000 && motion.HandoffLatches.Count < 16)
                    motion.HandoffLatches.Add(flag);
            if (wasProxy && BeginHingePreparation(motion)) return true;
            RestoreHingeJoint(motion, true); EndProxy(part);
        }
        else { BeginProxy(part); ProtectHingeJoint(motion); }
        return true;
    }
    public bool TryGetHingeOwner(NetObject part, out byte owner)
    {
        owner = Ownership.NoOwner;
        if (part == null || !hingeMotions.TryGetValue(part, out var motion) || HingeAnchor(part) != motion.Anchor) return false;
        owner = motion.Owner;
        return true;
    }
    public bool TryGetHingedPose(NetObject part, out uint anchorId, out Vec3 position, out Quat rotation)
    {
        anchorId = 0; position = default; rotation = default;
        var anchor = HingeAnchor(part);
        if (anchor == null || part.Go == null || IsHingePreparing(part)) return false;
        // Both poses must refer to the same physics tick. Interpolated scene
        // transforms can still show the preceding frame when a native latch fires.
        var partBody = Body(part); var anchorBody = Body(anchor);
        var anchorRotation = anchorBody == null ? anchor.Go.transform.rotation : anchorBody.rotation;
        var anchorPosition = anchorBody == null ? anchor.Go.transform.position : anchorBody.position;
        var inverse = Quaternion.Inverse(anchorRotation);
        var local = inverse * ((partBody == null ? part.Go.transform.position : partBody.position) - anchorPosition);
        if (local.sqrMagnitude > LocalRange * LocalRange) return false;
        anchorId = anchor.Id;
        position = ToNet(local);
        rotation = ToNet(inverse * (partBody == null ? part.Go.transform.rotation : partBody.rotation));
        return true;
    }
    public bool SetHingedPose(NetObject part, byte owner, uint anchorId, Vec3 position, Quat rotation)
    {
        if (!hingeMotions.TryGetValue(part, out var motion) || motion.Owner != owner || owner == Local || motion.Anchor == null || motion.Anchor.Id != anchorId || HingeAnchor(part) != motion.Anchor) return false;
        var p = ToUnity(position); var q = ToUnity(rotation);
        var norm = q.x * q.x + q.y * q.y + q.z * q.z + q.w * q.w;
        if (float.IsNaN(p.sqrMagnitude) || float.IsInfinity(p.sqrMagnitude) || p.sqrMagnitude > LocalRange * LocalRange || float.IsNaN(norm) || float.IsInfinity(norm) || norm < .5f || norm > 2f) return false;
        var scale = 1f / Mathf.Sqrt(norm);
        motion.Position = p;
        motion.Rotation = new Quaternion(q.x * scale, q.y * scale, q.z * scale, q.w * scale);
        motion.HasPose = true;
        return true;
    }
    public bool ApplyHingedTerminalPose(NetObject part, byte owner, uint anchorId, Vec3 position, Quat rotation)
    {
        if (!SetHingedPose(part, owner, anchorId, position, rotation)) return false;
        var motion = hingeMotions[part]; var body = Body(part);
        if (body == null) return false;
        var anchorBody = Body(motion.Anchor);
        var at = anchorBody == null ? motion.Anchor.Go.transform.position : anchorBody.position;
        var facing = anchorBody == null ? motion.Anchor.Go.transform.rotation : anchorBody.rotation;
        body.position = at + facing * motion.Position; body.rotation = facing * motion.Rotation;
        return true;
    }

    // A kinematic remote panel must not push a locally dynamic car through its
    // constraints. Merely making the hinge unbreakable would catapult the car.
    // Keep the native Joint components for HasComponent/limits, but isolate their
    // physics connections while the copy follows the owner's relative pose.
    HingeAngleFrame HingeFrame(HingeJoint joint)
    {
        if (joint == null) return null;
        if (hingeAngles.TryGetValue(joint, out var saved)) return saved;
        var body = joint.GetComponent<Rigidbody>(); var anchor = joint.connectedBody;
        if (body == null || anchor == null || hingeAngles.Count >= 256) return null;
        // These native panels close by setting their rotation to zero relative
        // to the assembly pivot. That authored frame remains exact even when
        // Unity 5 reports raw angle 180, or a saved panel is latched wide open.
        var pivot = body.transform.parent;
        string name = body.gameObject.name;
        bool satsuma = name == "door left(Clone)" || name == "door right(Clone)" || name == "hood(Clone)" || name == "bootlid(Clone)";
        bool serializedNative = ObjectRegistry.TryGetNativeHingeClosedLocalRotation(body.gameObject, out var authoredLocal);
        // Garage leaves hang from sibling fixed ContactPivots, unlike car
        // panels whose assembly pivot is below the connected body. Their exact
        // authored closed frame must also bypass the generic signed-angle clamp.
        bool garagePanel = GarageHingeProfile.TryGetClosedWorldRotation(joint, body, anchor, out var garageClosed);
        bool nativePanel = garagePanel || pivot != null && pivot.IsChildOf(anchor.transform) && (satsuma || serializedNative);
        var zero = garagePanel ? garageClosed : nativePanel ? pivot.rotation * (satsuma ? Quaternion.identity : authoredLocal) : Quaternion.AngleAxis(-joint.angle, body.rotation * joint.axis) * body.rotation;
        var limits = joint.limits;
        saved = new HingeAngleFrame { Joint = joint, Body = body, Anchor = anchor,
            NeutralRelative = Quaternion.Inverse(anchor.rotation) * zero, NativeMin = limits.min, NativeMax = limits.max, NativePanel = nativePanel };
        if (nativePanel) saved.Offset = StableHingeOffset(joint.angle, CanonicalHingeAngle(saved));
        hingeAngles[joint] = saved;
        return saved;
    }
    static float StableHingeOffset(float rawAngle, float canonicalAngle)
    {
        float offset = Mathf.DeltaAngle(rawAngle, canonicalAngle);
        // Both representations name the same boundary. Quaternion roundoff at
        // a closed native panel must not leave [179.99999, 259.99999] to clamp.
        return Mathf.Abs(Mathf.Abs(offset) - 180) < .02f ? 180 : offset;
    }
    static float CanonicalHingeAngle(HingeAngleFrame frame)
    {
        if (frame == null || frame.Joint == null || frame.Body == null || frame.Anchor == null) return 0;
        var delta = Quaternion.Inverse(frame.Anchor.rotation * frame.NeutralRelative) * frame.Body.rotation;
        var axis = frame.Joint.axis.normalized;
        float sin = delta.x * axis.x + delta.y * axis.y + delta.z * axis.z;
        return Mathf.DeltaAngle(0, 2 * Mathf.Atan2(sin, delta.w) * Mathf.Rad2Deg);
    }
    static void NativeHingeLimits(HingeAngleFrame frame)
    {
        if (frame == null || frame.Joint == null || !frame.Adjusted) return;
        var limits = frame.Joint.limits; limits.min = frame.NativeMin; limits.max = frame.NativeMax;
        frame.Joint.limits = limits; frame.Adjusted = false;
    }
    static void CaptureHingeLimits(HingeAngleFrame frame)
    {
        if (frame == null || frame.Joint == null || frame.Adjusted) return;
        var limits = frame.Joint.limits; frame.NativeMin = limits.min; frame.NativeMax = limits.max;
    }
    static void ApplyHingeLimits(HingeAngleFrame frame)
    {
        if (frame == null || frame.NativePanel || !frame.Reframed || frame.Joint == null || frame.Body == null || frame.Anchor == null || frame.Joint.connectedBody != frame.Anchor) return;
        var limits = frame.Joint.limits;
        float minimum = frame.NativeMin - frame.Offset, maximum = frame.NativeMax - frame.Offset;
        // Raw +180 and -180 are the same hinge orientation. Choose the
        // equivalent interval that fits Unity's legal signed limits.
        if (minimum < -180 && maximum <= -180) { minimum += 360; maximum += 360; }
        else if (maximum > 180 && minimum >= 180) { minimum -= 360; maximum -= 360; }
        limits.min = Mathf.Clamp(minimum, -180, 180);
        limits.max = Mathf.Clamp(maximum, limits.min, 180);
        frame.Joint.limits = limits; frame.Adjusted = true;
    }
    void UpdateHingeAngles(NetObject part)
    {
        if (part?.Go == null) return;
        foreach (var joint in part.Go.GetComponents<HingeJoint>())
        {
            var frame = HingeFrame(joint);
            // Fresh native assembly has not rebuilt an angular reference. In particular,
            // its first raw angle may be transient 180 before the first PhysX step.
            // Compensation is needed only after our own proxy disconnect/reconnect.
            if (frame == null || frame.NativePanel || !frame.Reframed || joint.connectedBody != frame.Anchor) continue;
            if (!frame.Pending || fixedStep >= frame.AfterStep)
            {
                frame.Offset = StableHingeOffset(joint.angle, CanonicalHingeAngle(frame));
                frame.Pending = false;
            }
            ApplyHingeLimits(frame);
        }
    }
    public bool IsHingePreparing(NetObject part) => part != null && hingeMotions.TryGetValue(part, out var motion) && motion.PreparePhase != 0;
    bool AnyHingePreparing()
    {
        foreach (var motion in hingeMotions.Values) if (motion.PreparePhase != 0) return true;
        return false;
    }
    static void SetBodyPose(Rigidbody body, Vector3 position, Quaternion rotation)
    {
        // Unity 5 joint creation and native GetRotation can read Transform rather
        // than the interpolated Rigidbody pose. Synchronize both explicitly.
        body.transform.position = position; body.transform.rotation = rotation;
        body.position = position; body.rotation = rotation;
    }
    bool BeginHingePreparation(HingeMotion motion)
    {
        var body = Body(motion.Part);
        if (body == null || motion.Anchor?.Go == null) return false;
        if (motion.Joints.Count == 0) ProtectHingeJoint(motion);
        foreach (var flag in motion.Joints)
            if (flag.Joint is HingeJoint hinge && hinge != null && flag.ConnectedBody != null &&
                hingeAngles.TryGetValue(hinge, out var frame) && frame.NativePanel && frame.Anchor != null)
            {
                motion.PreparedHinge = flag; motion.PreparedFrame = frame;
                motion.PreparePhase = 1; motion.PrepareAfterStep = fixedStep + 2;
                body.isKinematic = true;
                SetPreparedClosedPose(motion);
                return true;
            }
        return false;
    }
    void SetPreparedClosedPose(HingeMotion motion)
    {
        var flag = motion.PreparedHinge; var frame = motion.PreparedFrame;
        if (flag?.Joint == null || frame?.Body == null || frame.Anchor == null) return;
        var rotation = frame.Anchor.rotation * frame.NeutralRelative;
        var worldAnchor = frame.Anchor.position + frame.Anchor.rotation * flag.ConnectedAnchor;
        SetBodyPose(frame.Body, worldAnchor - rotation * flag.Joint.anchor, rotation);
    }
    void RestorePreparedDisplayPose(HingeMotion motion)
    {
        var body = motion.Part?.Go == null ? null : Body(motion.Part);
        var anchorBody = motion.Anchor?.Go == null ? null : Body(motion.Anchor);
        if (body == null || motion.Anchor?.Go == null) return;
        var position = anchorBody == null ? motion.Anchor.Go.transform.position : anchorBody.position;
        var rotation = anchorBody == null ? motion.Anchor.Go.transform.rotation : anchorBody.rotation;
        SetBodyPose(body, position + rotation * motion.Position, rotation * motion.Rotation);
    }
    static void SuspendPreparedHingeForces(HingeMotion motion, HingeJoint joint)
    {
        // A native hatch can be latched at limits such as [80,85]. Keeping
        // those forces active at the temporary closed reference pushes its car.
        // Capture the replacement's exact native settings before disabling them.
        motion.ForceSuspendedHinge = joint; motion.PreparedLimits = joint.limits;
        motion.PreparedUseLimits = joint.useLimits; motion.PreparedUseMotor = joint.useMotor; motion.PreparedUseSpring = joint.useSpring;
        motion.ForceFlagsSuspended = true;
        joint.useLimits = joint.useMotor = joint.useSpring = false;
    }
    static void RestorePreparedHingeForces(HingeMotion motion)
    {
        if (!motion.ForceFlagsSuspended) return;
        var joint = motion.ForceSuspendedHinge;
        motion.ForceSuspendedHinge = null; motion.ForceFlagsSuspended = false;
        if (joint == null) return;
        joint.limits = motion.PreparedLimits;
        joint.useLimits = motion.PreparedUseLimits; joint.useMotor = motion.PreparedUseMotor; joint.useSpring = motion.PreparedUseSpring;
        motion.ForceFlagRestores++;
    }
    void CancelHingePreparation(HingeMotion motion)
    {
        if (motion.PreparePhase != 0) RestorePreparedDisplayPose(motion);
        // Restore only the captured replacement, never a new native component.
        // Removal, death and disconnect may cancel either preparation phase.
        RestorePreparedHingeForces(motion);
        motion.PreparePhase = 0; motion.PreparedHinge = null; motion.PreparedFrame = null;
    }
    public void CancelHingedPreparation(NetObject part)
    {
        if (part == null || !hingeMotions.TryGetValue(part, out var motion) || motion.PreparePhase == 0) return;
        CancelHingePreparation(motion); RestoreHingeJoint(motion); EndProxy(part);
    }
    void AdvanceHingePreparations()
    {
        foreach (var motion in hingeMotions.Values)
        {
            if (motion.PreparePhase == 0) continue;
            var flag = motion.PreparedHinge; var frame = motion.PreparedFrame;
            if (motion.Owner != Local || motion.Part?.Go == null || motion.Anchor?.Go == null ||
                flag?.Joint == null || frame?.Body == null || frame.Anchor == null || frame.Joint != flag.Joint)
            { CancelHingePreparation(motion); RestoreHingeJoint(motion); if (motion.Part?.Go != null) EndProxy(motion.Part); continue; }
            if (fixedStep < motion.PrepareAfterStep) continue;
            if (motion.PreparePhase == 1)
            {
                // A real physics step has observed the authored closed pose.
                // Now create the native constraint while BOTH poses are closed.
                SetPreparedClosedPose(motion);
                RebuildNativeHinge(flag, frame);
                SuspendPreparedHingeForces(motion, frame.Joint);
                motion.CreatedCanonical = CanonicalHingeAngle(frame);
                flag.Joint.autoConfigureConnectedAnchor = false;
                flag.Joint.connectedBody = flag.ConnectedBody;
                flag.Joint.autoConfigureConnectedAnchor = flag.AutoConfigure;
                flag.Joint.connectedAnchor = flag.ConnectedAnchor;
                flag.Joint.breakForce = flag.BreakForce; flag.Joint.breakTorque = flag.BreakTorque;
                motion.PreparePhase = 2; motion.PrepareAfterStep = fixedStep + 2;
                continue;
            }
            // PhysX has also created the replacement's closed angular reference.
            motion.FirstSolverAngle = frame.Joint.angle;
            motion.FirstSolverCanonical = CanonicalHingeAngle(frame);
            RestorePreparedDisplayPose(motion);
            // Return force flags only at the restored display pose, before
            // reconnecting latches or making the native body dynamic.
            RestorePreparedHingeForces(motion);
            foreach (var saved in motion.Joints)
            {
                if (saved.Joint == null || saved.Joint == frame.Joint) continue;
                saved.Joint.autoConfigureConnectedAnchor = false;
                saved.Joint.connectedBody = saved.ConnectedBody;
                saved.Joint.autoConfigureConnectedAnchor = saved.AutoConfigure;
                saved.Joint.connectedAnchor = saved.ConnectedAnchor;
                saved.Joint.breakForce = saved.BreakForce; saved.Joint.breakTorque = saved.BreakTorque;
            }
            // Do not reconnect the new Hinge again at the restored open pose.
            motion.Joints.Clear(); RestoreHingeColliders(motion);
            frame.Reframed = frame.Pending = frame.Adjusted = false; frame.NativeRestores++;
            motion.PreparePhase = 0; motion.PreparedHinge = null; motion.PreparedFrame = null; motion.CompletedPreparations++;
            EndProxy(motion.Part);
        }
    }
    public string DescribeHingeAngles(NetObject part)
    {
        if (part?.Go == null) return "";
        var text = new System.Text.StringBuilder();
        if (hingeMotions.TryGetValue(part, out var motion))
        {
            text.Append("preparing=").Append(motion.PreparePhase).Append(" fixed=").Append(fixedStep).Append(" after=").Append(motion.PrepareAfterStep)
                .Append(" prepared=").Append(motion.CompletedPreparations).Append(" createdCanonical=").Append(motion.CreatedCanonical)
                .Append(" firstSolverAngle=").Append(motion.FirstSolverAngle).Append(" firstSolverCanonical=").Append(motion.FirstSolverCanonical).Append("; ");
            text.Append("forceSuspended=").Append(motion.ForceFlagsSuspended).Append(" forceRestores=").Append(motion.ForceFlagRestores).Append("; ");
            text.Append("handoffLatchReleases=").Append(motion.HandoffLatchReleases).Append(" inheritedLatches=").Append(motion.HandoffLatches.Count).Append("; ");
            if (motion.HasPose) text.Append("targetQ=").Append(motion.Rotation).Append("; ");
        }
        foreach (var joint in part.Go.GetComponents<HingeJoint>())
        {
            if (!hingeAngles.TryGetValue(joint, out var frame)) continue;
            var limits = joint.limits;
            if (text.Length != 0) text.Append("; ");
            text.Append("bodyQ=").Append(frame.Body == null ? Quaternion.identity : frame.Body.rotation).Append(" transformQ=").Append(part.Go.transform.rotation)
                .Append(" angle=").Append(joint.angle.ToString("F2", System.Globalization.CultureInfo.InvariantCulture))
                .Append(" canonical=").Append(frame.Body == null || frame.Anchor == null ? "?" : CanonicalHingeAngle(frame).ToString("F2", System.Globalization.CultureInfo.InvariantCulture))
                .Append(" offset=").Append(frame.Offset.ToString("F2", System.Globalization.CultureInfo.InvariantCulture))
                .Append(" reframed=").Append(frame.Reframed).Append(" authored=").Append(frame.NativePanel).Append(" restores=").Append(frame.NativeRestores)
                .Append(" native=[").Append(frame.NativeMin).Append(',').Append(frame.NativeMax)
                .Append("] solver=[").Append(limits.min).Append(',').Append(limits.max).Append(']');
        }
        return text.ToString();
    }
    void PruneHingeAngles()
    {
        staleAngleFrames.Clear();
        foreach (var pair in hingeAngles)
            if (pair.Key == null || pair.Value.Body == null || pair.Value.Anchor == null) staleAngleFrames.Add(pair.Key);
        foreach (var joint in staleAngleFrames) hingeAngles.Remove(joint);
    }

    void ProtectHingeJoint(HingeMotion motion)
    {
        if (motion.Part.Go == null) return;
        // A kinematic replica must not push the local car or other local bodies.
        // Keep raycast interaction available using trigger-only proxy colliders.
        // Unity 5.0 cannot query and restore prior IgnoreCollision pairs.
        if (!motion.CollisionsIsolated)
        {
            motion.CollisionsIsolated = true;
            foreach (var collider in motion.Part.Go.GetComponentsInChildren<Collider>(true))
            {
                if (collider == null || collider.isTrigger) continue;
                var mesh = collider as MeshCollider;
                motion.Collisions.Add(new HingeCollider { Collider = collider, Trigger = collider.isTrigger, Convex = mesh != null && mesh.convex });
                if (mesh != null && !mesh.convex) mesh.convex = true;
                collider.isTrigger = true;
            }
        }
        for (int i = motion.Joints.Count - 1; i >= 0; i--) if (motion.Joints[i].Joint == null) motion.Joints.RemoveAt(i);
        foreach (var joint in motion.Part.Go.GetComponents<Joint>())
        {
            if (joint is HingeJoint physicalHinge)
            {
                var frame = HingeFrame(physicalHinge); CaptureHingeLimits(frame); NativeHingeLimits(frame);
            }
            ProxyJoint flag = null;
            foreach (var saved in motion.Joints) if (saved.Joint == joint) { flag = saved; break; }
            if (flag == null)
            {
                flag = new ProxyJoint { Joint = joint, ConnectedBody = joint.connectedBody, ConnectedAnchor = joint.connectedAnchor,
                    AutoConfigure = joint.autoConfigureConnectedAnchor, BreakForce = joint.breakForce, BreakTorque = joint.breakTorque };
                var ownBody = joint.GetComponent<Rigidbody>(); flag.Body = ownBody;
                if (ownBody != null && joint.connectedBody != null)
                {
                    var zero = ownBody.rotation;
                    if (joint is HingeJoint hinge)
                        zero = Quaternion.AngleAxis(-hinge.angle, ownBody.rotation * joint.axis) * ownBody.rotation;
                    flag.ReferenceRotation = Quaternion.Inverse(joint.connectedBody.rotation) * zero;
                    flag.HasReferenceRotation = true;
                }
                motion.Joints.Add(flag);
            }
            else if (joint.connectedBody != null)
            {
                // A native latch may have reconnected itself since the last fixed step.
                flag.ConnectedBody = joint.connectedBody; flag.ConnectedAnchor = joint.connectedAnchor;
            }
            if (!float.IsInfinity(joint.breakForce) && !float.IsNaN(joint.breakForce)) flag.BreakForce = joint.breakForce;
            if (!float.IsInfinity(joint.breakTorque) && !float.IsNaN(joint.breakTorque)) flag.BreakTorque = joint.breakTorque;
            joint.autoConfigureConnectedAnchor = false;
            joint.connectedBody = null;
            joint.connectedAnchor = motion.Part.Go.transform.TransformPoint(joint.anchor);
            joint.breakForce = joint.breakTorque = float.PositiveInfinity;
        }
    }
    // connectedBody alone leaves Unity 5's old solver reference behind. At a
    // handoff from Update, create a native constraint in the authored closed
    // frame. Add before removing so HasComponent never observes an absent hinge.
    // FixedUpdate never requests this replacement or runs DestroyImmediate.
    void RebuildNativeHinge(ProxyJoint flag, HingeAngleFrame frame)
    {
        var old = flag.Joint as HingeJoint;
        if (old == null || frame.Body == null) return;
        var replacement = old.gameObject.AddComponent<HingeJoint>();
        replacement.autoConfigureConnectedAnchor = false;
        replacement.anchor = old.anchor; replacement.axis = old.axis;
        replacement.enableCollision = old.enableCollision;
        replacement.enablePreprocessing = old.enablePreprocessing;
        replacement.useMotor = old.useMotor; replacement.motor = old.motor;
        replacement.useSpring = old.useSpring; replacement.spring = old.spring;
        var limits = old.limits; limits.min = frame.NativeMin; limits.max = frame.NativeMax;
        replacement.limits = limits; replacement.useLimits = old.useLimits;
        replacement.connectedAnchor = flag.ConnectedAnchor;
        replacement.breakForce = flag.BreakForce; replacement.breakTorque = flag.BreakTorque;
        var seen = new HashSet<PlayMakerFSM>();
        foreach (var fsm in registry.Fsms) RebindHingeReference(fsm, old, replacement, seen);
        foreach (var fsm in old.gameObject.GetComponents<PlayMakerFSM>()) RebindHingeReference(fsm, old, replacement, seen);
        hingeAngles.Remove(old); frame.Joint = replacement; hingeAngles[replacement] = frame; flag.Joint = replacement;
        UnityEngine.Object.DestroyImmediate(old);
    }
    static void RebindHingeReference(PlayMakerFSM fsm, HingeJoint old, HingeJoint replacement, HashSet<PlayMakerFSM> seen)
    {
        if (fsm == null || !seen.Add(fsm)) return;
        foreach (var variable in fsm.FsmVariables.ObjectVariables)
            if (variable != null && variable.Value is HingeJoint joint && joint == old) variable.Value = replacement;
    }
    void RestoreHingeJoint(HingeMotion motion, bool rebuildNative = false)
    {
        CancelHingePreparation(motion);
        foreach (var flag in motion.Joints)
        {
            if (flag.Joint == null) continue;
            if (!float.IsInfinity(flag.Joint.breakForce) && !float.IsNaN(flag.Joint.breakForce)) flag.BreakForce = flag.Joint.breakForce;
            if (!float.IsInfinity(flag.Joint.breakTorque) && !float.IsNaN(flag.Joint.breakTorque)) flag.BreakTorque = flag.Joint.breakTorque;
            // Recreate an authored panel's native angular frame in the same closed
            // pose used by native assembly. All assignments are synchronous while
            // this proxy is still kinematic; no PhysX step sees the temporary pose.
            var body = flag.Body;
            HingeAngleFrame nativeFrame = null;
            if (flag.Joint is HingeJoint nativeHinge && hingeAngles.TryGetValue(nativeHinge, out var savedFrame) && savedFrame.NativePanel && savedFrame.Anchor != null)
                nativeFrame = savedFrame;
            if (nativeFrame != null) NativeHingeLimits(nativeFrame);
            var position = body == null ? Vector3.zero : body.position;
            var rotation = body == null ? Quaternion.identity : body.rotation;
            if (body != null && flag.ConnectedBody != null && (nativeFrame != null || flag.Joint is not HingeJoint && flag.HasReferenceRotation))
            {
                var zero = flag.ConnectedBody.rotation * (nativeFrame == null ? flag.ReferenceRotation : nativeFrame.NeutralRelative);
                var worldAnchor = body.position + body.rotation * flag.Joint.anchor;
                body.rotation = zero; body.position = worldAnchor - zero * flag.Joint.anchor;
            }
            if (rebuildNative && nativeFrame != null && body != null && flag.ConnectedBody != null)
                RebuildNativeHinge(flag, nativeFrame);
            flag.Joint.autoConfigureConnectedAnchor = false;
            flag.Joint.connectedBody = flag.ConnectedBody;
            flag.Joint.autoConfigureConnectedAnchor = flag.AutoConfigure;
            flag.Joint.connectedAnchor = flag.ConnectedAnchor;
            flag.Joint.breakForce = flag.BreakForce; flag.Joint.breakTorque = flag.BreakTorque;
            if (body != null) { body.position = position; body.rotation = rotation; }
            if (flag.Joint is HingeJoint restoredHinge && hingeAngles.TryGetValue(restoredHinge, out var frame))
            {
                if (frame.NativePanel)
                {
                    // Its original native closed reference and native bounds are
                    // restored together. Unity's accumulated angle getter is not
                    // used to move the solver's legal interval after handoff.
                    frame.Reframed = frame.Pending = frame.Adjusted = false;
                    frame.NativeRestores++;
                }
                else
                {
                    frame.Offset = CanonicalHingeAngle(frame);
                    frame.Reframed = true; frame.Pending = true; frame.AfterStep = fixedStep + 2;
                    ApplyHingeLimits(frame);
                }
            }
        }
        motion.Joints.Clear();
        RestoreHingeColliders(motion);
    }
    static void RestoreHingeColliders(HingeMotion motion)
    {
        foreach (var pair in motion.Collisions)
            if (pair.Collider != null)
            {
                pair.Collider.isTrigger = pair.Trigger;
                var mesh = pair.Collider as MeshCollider; if (mesh != null) mesh.convex = pair.Convex;
            }
        motion.Collisions.Clear(); motion.CollisionsIsolated = false;
    }
    void RestoreAllHingeJoints()
    {
        foreach (var motion in hingeMotions.Values) RestoreHingeJoint(motion, true);
    }
    // Native latch actions must see their original connections/auto-anchor mode.
    // They execute during Update; isolate again before the following physics step.
    public void PrepareHingedNativeState(NetObject part)
    {
        if (part?.Go == null || IsHingePreparing(part)) return;
        if (hingeMotions.TryGetValue(part, out var motion) && motion.Owner != Local) RestoreHingeJoint(motion);
        // Native SetHingeJointLimits always sees and writes canonical bounds.
        foreach (var joint in part.Go.GetComponents<HingeJoint>()) NativeHingeLimits(HingeFrame(joint));
    }
    // Native open latches use a small breakTorque and are broken by the
    // writer's closing torque. Kinematic proxy latches cannot break, so remove
    // only those FixedJoints before torque/latch replay. The real HingeJoint and
    // native HasComponent/Removal contract remain intact.
    static bool IsNativeOpenLatch(float breakForce, float breakTorque, float nativeOpenTorque)
    {
        return breakForce == float.PositiveInfinity && !float.IsNaN(breakTorque) && !float.IsInfinity(breakTorque) &&
            !float.IsNaN(nativeOpenTorque) && !float.IsInfinity(nativeOpenTorque) &&
            nativeOpenTorque > 0 && nativeOpenTorque <= 1000 && breakTorque > 0 && breakTorque <= 1000 &&
            Mathf.Abs(breakTorque - nativeOpenTorque) <= .01f;
    }
    public void PrepareHingedProxyLatch(NetObject part, float handoffOpenLatchTorque = -1)
    {
        if (part?.Go == null || !hingeMotions.TryGetValue(part, out var motion) || motion.PreparePhase != 0) return;
        if (motion.Owner == Local)
        {
            // Only a just-acquired proxy latch from this handoff is eligible,
            // only at a native torque state and with its exact authored threshold.
            // Closed 12000-strength latches and newly-created local latches stay.
            if (handoffOpenLatchTorque <= 0) return;
            foreach (var flag in motion.HandoffLatches)
                if (flag.Joint != null && flag.Joint is FixedJoint latch && latch.gameObject == part.Go && IsNativeOpenLatch(flag.BreakForce, flag.BreakTorque, handoffOpenLatchTorque) &&
                    IsNativeOpenLatch(latch.breakForce, latch.breakTorque, handoffOpenLatchTorque))
                { UnityEngine.Object.DestroyImmediate(latch); motion.HandoffLatchReleases++; }
            motion.HandoffLatches.Clear();
            return;
        }
        RestoreHingeJoint(motion);
        foreach (var latch in part.Go.GetComponents<FixedJoint>()) UnityEngine.Object.DestroyImmediate(latch);
    }
    public void IsolateHingedProxy(NetObject part)
    {
        if (part?.Go == null || IsHingePreparing(part)) return;
        foreach (var joint in part.Go.GetComponents<HingeJoint>()) CaptureHingeLimits(HingeFrame(joint));
        if (hingeMotions.TryGetValue(part, out var motion) && motion.Owner != Local) ProtectHingeJoint(motion);
        else UpdateHingeAngles(part);
    }
    public void PrepareHingedRemoval(NetObject part)
    {
        if (part == null || !hingeMotions.TryGetValue(part, out var motion)) return;
        RestoreHingeJoint(motion); hingeMotions.Remove(part); EndProxy(part);
        if (part.Go != null) foreach (var joint in part.Go.GetComponents<HingeJoint>()) hingeAngles.Remove(joint);
    }
    void UpdateHingeMotions()
    {
        if ((fixedStep & 63) == 0) PruneHingeAngles();
        staleHinges.Clear();
        foreach (var item in hingeMotions)
        {
            var motion = item.Value; var part = motion.Part;
            if (part.Go == null || motion.Anchor?.Go == null || HingeAnchor(part) != motion.Anchor) { staleHinges.Add(part); continue; }
            var body = Body(part);
            if (body == null) { staleHinges.Add(part); continue; }
            if (motion.PreparePhase != 0) { SetPreparedClosedPose(motion); continue; }
            if (motion.Owner == Local) { RestoreHingeJoint(motion); EndProxy(part); UpdateHingeAngles(part); continue; }
            ProtectHingeJoint(motion);
            if (!part.Proxy) BeginProxy(part);
            if (!body.isKinematic) { part.GameKinematic = false; body.isKinematic = true; }
            var anchor = motion.Anchor;
            var anchorBody = Body(anchor);
            var position = anchor.Proxy && anchor.HasTarget ? anchor.TargetPosition : anchorBody == null ? anchor.Go.transform.position : anchorBody.position;
            var rotation = anchor.Proxy && anchor.HasTarget ? anchor.TargetRotation : anchorBody == null ? anchor.Go.transform.rotation : anchorBody.rotation;
            // This isolated kinematic copy is an exact presentation follower.
            // Unity 5 can retain the old Transform when MoveRotation first takes
            // over a cold native hinge, even with an accepted nonzero target.
            // Write both poses; the local owner keeps native dynamic physics.
            SetBodyPose(body, position + rotation * motion.Position, rotation * motion.Rotation);
        }
        foreach (var part in staleHinges) { RestoreHingeJoint(hingeMotions[part]); hingeMotions.Remove(part); if (part.Go != null) EndProxy(part); }
    }

    public void Update()
    {
        if (!Active)
            return;
        gifuParking.Update();
        boatRig.Update();
        UpdateTrailer();
        AdvanceHingePreparations();
        if (session.IsHost) FlushPendingSnapshots();
        var hostTime = session.HostTime;
        if (hostTime >= nextSeatCheck)
        {
            nextSeatCheck = hostTime + SeatCheckInterval;
            CheckSeats();
        }
        if (hostTime >= nextDeliveryCheck)
        {
            nextDeliveryCheck = hostTime + DeliveryCheckInterval;
            CheckDeliveries();
        }
        if (!sendSchedule.TryAdvance(hostTime, SendInterval))
            return;
        AuthorityUpdate();
        SendStates(hostTime);
        if (++sendTick % VehicleSendDivider == 0)
            SendVehicles();
    }

    void SendVehicles()
    {
        BitWriter w = null;
        var countPosition = 0;
        var count = 0;
        foreach (var obj in registry.Objects)
        {
            var v = obj.Vehicle;
            if (v == null || !IsPhysicsWriterReady(obj) || !obj.Owner.Held || v.Drivetrain == null || v.Controller == null)
                continue;
            if (w == null)
            {
                w = session.BeginMessage(MessageType.VehicleStates);
                w.WriteBool(false);
                w.Write(Local, ObjectMessages.SlotBits);
                countPosition = w.BitPosition;
                w.Write(0, ObjectMessages.CountBits);
            }
            WriteVehicle(w, obj.Id, obj.Owner.Seq, v.Drivetrain.rpm, v.Drivetrain.throttle, v.Controller.brake, v.Controller.steering, v.Drivetrain.gear, IsEngineRunning(v));
            WriteAttached(w, obj);
            count++;
        }
        if (w == null)
            return;
        w.Patch(countPosition, (uint)count, ObjectMessages.CountBits);
        session.Broadcast(Channel.State);
    }

    void SendFinalVehiclePose(NetObject obj)
    {
        var v=obj.Vehicle;
        if(v==null||v.Drivetrain==null||v.Controller==null)return;
        var w=session.BeginMessage(MessageType.VehicleStates);w.WriteBool(true);
        w.Write(Local,ObjectMessages.SlotBits);w.Write(1,ObjectMessages.CountBits);
        WriteVehicle(w,obj.Id,obj.Owner.Seq,v.Drivetrain.rpm,v.Drivetrain.throttle,v.Controller.brake,v.Controller.steering,v.Drivetrain.gear,IsEngineRunning(v));
        WriteAttached(w,obj,true);
        if(session.IsHost)session.Broadcast(Channel.Control);else session.Send(session.HostConnection,Channel.Control);
    }

    static bool IsEngineRunning(VehicleParts v) =>
        v.Starter != null && System.Array.IndexOf(EngineRunningStates, v.Starter.ActiveStateName) >= 0;

    static void WriteVehicle(BitWriter w, uint id, ushort epoch, float rpm, float throttle, float brake, float steering, int gear, bool running)
    {
        w.WriteUInt(id);
        w.WriteUShort(epoch);
        Quantize.WriteRanged(w, rpm, 0, 10000, 14);
        Quantize.WriteRanged(w, throttle, 0, 1, 8);
        Quantize.WriteRanged(w, brake, 0, 1, 8);
        Quantize.WriteRanged(w, steering, -1, 1, 8);
        w.Write((uint)Mathf.Clamp(gear, 0, 15), 4);
        w.WriteBool(running);
    }

    // Doors, hood and boot lid swing on their hinges, so the driver sends where each part sits on
    // the car whenever it moved, and every part now and then in case a packet was lost.
    void WriteAttached(BitWriter w, NetObject vehicle, bool force = false)
    {
        var countPosition = w.BitPosition;
        w.Write(0, AttachedCountBits);
        var count = 0;
        var t = vehicle.Go.transform;
        var inverse = Quaternion.Inverse(t.rotation);
        var now = Time.time;
        foreach (var part in vehicle.Vehicle.Attached)
        {
            if (hingeMotions.ContainsKey(part)) continue;
            if (count == MaxAttachedPerVehicle)
                break;
            var position = inverse * (part.Go.transform.position - t.position);
            var rotation = inverse * part.Go.transform.rotation;
            if (!force && now - part.LastLocalSend < LocalRefreshSeconds
                && (position - part.LastSentLocalPosition).sqrMagnitude < 1e-6f
                && Quaternion.Angle(rotation, part.LastSentLocalRotation) < 0.25f)
                continue;
            part.LastSentLocalPosition = position;
            part.LastSentLocalRotation = rotation;
            part.LastLocalSend = now;
            WriteLocalPose(w, part.Id, ToNet(position), ToNet(rotation));
            count++;
        }
        w.Patch(countPosition, (uint)count, AttachedCountBits);
    }

    static void WriteLocalPose(BitWriter w, uint id, Vec3 position, Quat rotation)
    {
        w.WriteUInt(id);
        Quantize.WriteVector(w, position, LocalRange, LocalBits);
        Quantize.WriteRotation(w, rotation, ObjectMessages.RotationBits);
    }

    void ReadVehicles(Connection from, BitReader r)
    {
        var final = r.ReadBool();
        var owner = (byte)r.Read(ObjectMessages.SlotBits);
        var count = (int)r.Read(ObjectMessages.CountBits);
        if (r.Overflow || session.IsHost && (from == null || owner != from.Slot) || !session.IsHost && from != session.HostConnection)
            return;

        BitWriter relay = null;
        var relayCountPosition = 0;
        var relayCount = 0;
        for (var i = 0; i < count; i++)
        {
            var id = r.ReadUInt();
            var epoch = r.ReadUShort();
            var rpm = Quantize.ReadRanged(r, 0, 10000, 14);
            var throttle = Quantize.ReadRanged(r, 0, 1, 8);
            var brake = Quantize.ReadRanged(r, 0, 1, 8);
            var steering = Quantize.ReadRanged(r, -1, 1, 8);
            var gear = (int)r.Read(4);
            var running = r.ReadBool();
            var attachedCount = (int)r.Read(AttachedCountBits);
            if (r.Overflow)
                return;
            var obj = registry.Find(id);
            var valid = obj?.Vehicle != null && EffectivePhysicsWriter(obj) == owner && obj.Owner.Seq == epoch && obj.Proxy;
            if (valid)
            {
                var v = obj.Vehicle;
                v.Rpm = rpm;
                v.Throttle = throttle;
                v.Brake = brake;
                v.Steering = steering;
                v.Gear = gear;
                v.RemoteRunning = running;
                v.HasState = true;
            }

            var relaying = valid && session.IsHost && session.Connections.Count > 1;
            if (relaying)
            {
                if (relay == null)
                {
                    relay = session.BeginMessage(MessageType.VehicleStates);
                    relay.WriteBool(final);
                    relay.Write(owner, ObjectMessages.SlotBits);
                    relayCountPosition = relay.BitPosition;
                    relay.Write(0, ObjectMessages.CountBits);
                }
                WriteVehicle(relay, id, epoch, rpm, throttle, brake, steering, gear, running);
                relay.Write((uint)attachedCount, AttachedCountBits);
                relayCount++;
            }
            for (var j = 0; j < attachedCount; j++)
            {
                var partId = r.ReadUInt();
                var position = Quantize.ReadVector(r, LocalRange, LocalBits);
                var rotation = Quantize.ReadRotation(r, ObjectMessages.RotationBits);
                if (r.Overflow)
                    return;
                if (!valid)
                    continue;
                if (relaying)
                    WriteLocalPose(relay, partId, position, rotation);
                var part = registry.Find(partId);
                if (part?.AttachedTo != obj || hingeMotions.ContainsKey(part))
                    continue;
                part.LocalPositionTarget = ToUnity(position);
                part.LocalRotationTarget = ToUnity(rotation);
            }
        }
        if (relay == null)
            return;
        relay.Patch(relayCountPosition, (uint)relayCount, ObjectMessages.CountBits);
        session.Broadcast(final?Channel.Control:Channel.State, from);
    }

    static void ApplyVehicle(VehicleParts v)
    {
        // The game switches these back on itself, e.g. when the engine starts.
        if (v.Drivetrain != null && v.Drivetrain.enabled)
        {
            v.DrivetrainWasEnabled = true;
            v.Drivetrain.enabled = false;
        }
        if (v.Controller != null && v.Controller.enabled)
        {
            v.ControllerWasEnabled = true;
            v.Controller.enabled = false;
        }
        foreach (var fsm in v.DriverOnly)
            fsm.enabled = false;
        if (!v.HasState || v.Drivetrain == null)
            return;
        ApplyEngine(v);
        v.Drivetrain.rpm = Mathf.Lerp(v.Drivetrain.rpm, v.Rpm, RpmSmoothing);
        v.Drivetrain.throttle = v.Throttle;
        if (v.Gear < v.Drivetrain.gearRatios.Length)
            v.Drivetrain.gear = v.Gear;
        if (v.Controller != null)
        {
            v.Controller.brake = v.Brake;
            v.Controller.brakeKey = v.Brake > 0.1f;
            v.Controller.steering = v.Steering;
        }
        foreach (var wheel in v.Wheels)
            wheel.steering = v.Steering;
    }

    // Starting is a random roll on the driver's machine, so a running engine is entered directly
    // through the state that follows a successful start. Stopping needs nothing: the driver's rpm
    // falls below the game's own stall threshold.
    static void ApplyEngine(VehicleParts v)
    {
        if (!v.RemoteRunning)
        {
            v.StartSent = false;
            return;
        }
        if (v.StartSent || v.Starter == null)
            return;
        v.StartSent = true;
        if (!IsEngineRunning(v))
            v.Starter.SendEvent(StartEngineEvent);
    }

    const float RecentlyHeldSeconds = 3f;

    // The click that assembles a part also drops it from the hand, and the assembly state only runs
    // after a short wait, so by then the part is no longer held.
    public bool WasRecentlyHeldLocally(NetObject obj) =>
        obj.Owner.Owner == Local && obj.Owner.Held || Time.time - obj.LastHeldLocally < RecentlyHeldSeconds;

    // Without a pose: an assembled part is placed by the assembly itself, not by its last world pose.
    public void ReleaseWithoutPose(NetObject obj)
    {
        CancelNativeDrop(obj);
        if (obj.Owner.Owner == Local)
            Release(obj, withPose: false);
    }

    // Actual local death releases physics without publishing a stale transform.
    public void ReleaseLocalOwnership()
    {
        ClearNativeDrops();
        if (!Active) return;
        foreach (var motion in hingeMotions.Values) if (motion.Owner == Local) CancelHingePreparation(motion);
        boatRig.ReleaseLocal();
        foreach (var obj in registry.Objects)
        {
            if(obj.Go==null||obj.HostControlled||boatRig.Manages(obj))continue;
            if(obj.Owner.Owner==Local)Release(obj,withPose:false);else CancelLocalClaim(obj);
        }
    }

    // Used before a remote assembly takes the part out of physics on this machine.
    public void TakeOutOfProxy(NetObject obj)
    {
        CancelNativeDrop(obj);
        // The native assembly immediately removes this body and places the part
        // by its parent; do not make proxy interpolation fight that placement.
        var restore=restoringAuthority;restoringAuthority=true;
        try{EndProxy(obj);}finally{restoringAuthority=restore;}
        if (!obj.IsVehicle && obj.Go.layer == HeldElsewhereLayer)
            obj.Go.layer = obj.Layer;
    }

    // Assembly destroys a part's rigidbody and removal adds a new one.
    public void RefreshBody(NetObject obj)
    {
        obj.Body = null;
        obj.NextBodyCheck = 0;
        obj.NextAttachCheck = 0;
    }

    public void ClaimNextStep(NetObject obj)
    {
        RefreshBody(obj);
        claimNextStep.Add(obj);
    }

    // A jack and whatever sits on its lift: the body of a jointed part is the vehicle it is fitted to.
    public void ClaimLoad(Transform tool, Transform lift)
    {
        ClaimForUse(registry.Find(tool.gameObject));
        foreach (var collider in Physics.OverlapSphere(lift.position, LoadReach))
        {
            var body = collider.attachedRigidbody;
            var load = body == null ? null : registry.Find(body.gameObject);
            while (load != null && load.AttachedTo != null)
                load = load.AttachedTo;
            ClaimForUse(load);
        }
    }

    // Never takes an object another player is simulating; one this machine already simulates stays
    // claimed while it keeps being used.
    void ClaimForUse(NetObject obj)
    {
        if (obj == null)
            return;
        if (!obj.Owner.IsOwned)
            Claim(obj, held: false);
        else if (obj.Owner.Owner == Local)
            obj.RestSteps = 0;
    }

    // Food that is eaten, bottles that are emptied and parts some assemblies replace with a fixed
    // mesh destroy themselves on the machine where it happened.
    void Gone(NetObject obj)
    {
        CancelNativeDrop(obj);
        authority.Cancel(obj.Id); physicsReady.Remove(obj.Id); grantAfterStep.Remove(obj.Id); requestRetry.Remove(obj.Id);
        transfers.Remove(obj.Id); revoked.Remove(obj.Id); revokeAckAfterStep.Remove(obj.Id); authorityFrames.Remove(obj.Id);
        recentHolds.Remove(obj); cargoSupports.Remove(obj); cargoSeeds.Remove(obj);
        replicaCollisions.Restore(obj);
        if (obj.AttachedTo != null)
            Unattach(obj);
        registry.Remove(obj);
        if (obj.DestroyedByNetwork)
            return;
        if (Diagnostics.Logging)
            Diagnostics.Log("gone " + obj.Id.ToString("x8") + " " + obj.Key);
        session.BeginMessage(MessageType.ObjectGone).WriteUInt(obj.Id);
        session.Broadcast(Channel.Control);
    }

    // Parts ordered by mail come as boxes that are switched on at the post office, but only on the
    // machine of the player who ordered and paid, since the order form, its timer and the payment are
    // that player's. A box switched on anywhere is switched on everywhere, where it was put down.
    void FindDeliveries()
    {
        deliveries.Clear();
        delivered.Clear();
        foreach (var obj in registry.Objects)
        {
            if (!obj.Key.StartsWith(DeliveryPrefix))
                continue;
            deliveries.Add(obj);
            delivered.Add(obj.Go.activeSelf);
        }
    }

    void CheckDeliveries()
    {
        for (var i = 0; i < deliveries.Count; i++)
        {
            var obj = deliveries[i];
            var shown = obj.Go != null && obj.Go.activeSelf;
            if (shown && !delivered[i])
            {
                var w = session.BeginMessage(MessageType.ObjectShown);
                w.WriteUInt(obj.Id);
                ObjectMessages.WritePose(w, ToNet(obj.Go.transform.position), ToNet(obj.Go.transform.rotation));
                session.Broadcast(Channel.Control);
            }
            delivered[i] = shown;
        }
    }

    void HandleShown(Connection from, uint id, Vec3 position, Quat rotation)
    {
        if (session.IsHost && session.Connections.Count > 1)
        {
            var w = session.BeginMessage(MessageType.ObjectShown);
            w.WriteUInt(id);
            ObjectMessages.WritePose(w, position, rotation);
            session.Broadcast(Channel.Control, from);
        }
        var index = deliveries.FindIndex(o => o.Id == id);
        if (index < 0 || deliveries[index].Go == null || deliveries[index].Go.activeSelf)
            return;
        delivered[index] = true;
        deliveries[index].Go.SetActive(true);
        SetPose(deliveries[index], position, rotation);
    }

    void HandleGone(Connection from, uint id)
    {
        if (boatRig.Manages(registry.Find(id))) return;
        if (registry.Find(id)?.HostControlled == true && session.IsHost) return;
        if (session.IsHost && session.Connections.Count > 1)
        {
            session.BeginMessage(MessageType.ObjectGone).WriteUInt(id);
            session.Broadcast(Channel.Control, from);
        }
        var obj = registry.Find(id);
        if (obj == null || obj.Go == null)
            return;
        obj.DestroyedByNetwork = true;
        ReleaseChildren(obj.Go.transform);
        Object.Destroy(obj.Go);
    }

    // A delivered box holds its part as a child until it is opened. Where the box was destroyed by
    // the network, the part must not go with it: it comes out of the box the way opening releases it.
    void ReleaseChildren(Transform parent)
    {
        for (var i = parent.childCount - 1; i >= 0; i--)
        {
            var child = parent.GetChild(i);
            if (registry.Find(child.gameObject) == null)
            {
                ReleaseChildren(child);
                continue;
            }
            child.SetParent(null, true);
            child.gameObject.SetActive(true);
        }
    }

    void TrackRest(NetObject obj, Rigidbody body)
    {
        if (NativeLogCutKeepsRest(obj)) { obj.RestSteps = 0; return; }
        if (body.IsSleeping() || body.velocity.sqrMagnitude < RestSpeed * RestSpeed
            && body.angularVelocity.sqrMagnitude < RestAngularSpeed * RestAngularSpeed)
        {
            if (++obj.RestSteps >= RestStepsToRelease)
                Release(obj, withPose: true);
        }
        else
        {
            obj.RestSteps = 0;
        }
    }

    void Claim(NetObject obj, bool held)
    {
        if (boatRig.RequestClaim(obj, held)) return;
        if (obj == null || obj.HostControlled || IsNativeWearableSuspended(obj)) return;
        if (held) { cargoSupports.Remove(obj); cargoSeeds.Remove(obj); }
        if (obj.AttachedTo != null)
        {
            UpdateAttachment(obj, Body(obj));
            if (obj.AttachedTo != null) return;
        }
        obj.RestSteps=0; QueueLocalClaim(obj,held);
    }

    // A proxy is moved kinematically, so here it shoves whatever it touches with unlimited force: a
    // garage door it brushes is torn off its hinges on this machine only. What a proxy pushes goes to
    // whoever simulates the proxy, where the push is real.
    void ClaimMoving(NetObject obj)
    {
        var pusher = FindPusher(obj);
        if (pusher == Ownership.NoOwner)
        {
            // NoOwner already has host0 as its canonical physics writer. Reclaiming
            // distant moving world bodies would fail the player reach check and
            // freeze/rearm them every Fixed before the native solver can advance.
            if(session.IsHost&&!obj.Owner.IsOwned&&EffectivePhysicsWriter(obj)==Local&&IsPhysicsWriterReady(obj))return;
            Claim(obj, held: false);
            return;
        }
        if (session.IsHost) TransferCanonical(obj,pusher,false);
    }

    byte FindPusher(NetObject obj)
    {
        if (!TryGetBounds(obj.Go, out var bounds))
            return Ownership.NoOwner;
        bounds.Expand(PushMargin);
        var position = obj.Go.transform.position;
        foreach (var other in registry.Objects)
        {
            if (!other.Proxy || other == obj || other.Go == null
                || (other.Go.transform.position - position).sqrMagnitude > PushRange * PushRange)
                continue;
            var root = other;
            while (root.AttachedTo != null)
                root = root.AttachedTo;
            if (root.Owner.IsOwned && root.Owner.Owner != Local && TryGetBounds(other.Go, out var reach) && reach.Intersects(bounds))
                return root.Owner.Owner;
        }
        return Ownership.NoOwner;
    }

    bool TryGetBounds(GameObject go, out Bounds bounds)
    {
        boundsColliders.Clear();
        bounds = default;
        if (go == null) return false;
        var body = go.GetComponent<Rigidbody>();
        var found = false;
        go.GetComponentsInChildren<Collider>(false, boundsColliders);
        foreach (var collider in boundsColliders)
        {
            if (collider == null || collider.attachedRigidbody != body || !replicaCollisions.WasSolid(collider)) continue;
            Bounds shape;
            var mesh = collider as MeshCollider;
            if (!collider.enabled)
            {
                // Concave replica meshes are disabled by the collision guard, but their native
                // shape still defines placement and support. Never enable it to measure bounds.
                if (mesh == null || mesh.sharedMesh == null) continue;
                shape = TransformBounds(mesh.transform, mesh.sharedMesh.bounds);
            }
            else shape = collider.bounds;
            if (found) bounds.Encapsulate(shape); else bounds = shape;
            found = true;
        }
        return found;
    }

    static Bounds TransformBounds(Transform transform, Bounds local)
    {
        var ex = transform.TransformVector(new Vector3(local.extents.x, 0, 0));
        var ey = transform.TransformVector(new Vector3(0, local.extents.y, 0));
        var ez = transform.TransformVector(new Vector3(0, 0, local.extents.z));
        var extent = new Vector3(Mathf.Abs(ex.x) + Mathf.Abs(ey.x) + Mathf.Abs(ez.x),
            Mathf.Abs(ex.y) + Mathf.Abs(ey.y) + Mathf.Abs(ez.y), Mathf.Abs(ex.z) + Mathf.Abs(ey.z) + Mathf.Abs(ez.z));
        return new Bounds(transform.TransformPoint(local.center), extent * 2);
    }

    public bool TryRecoveryBounds(uint id, out Bounds bounds)
    {
        var obj = registry.Find(id);
        bounds = default;
        if (obj?.Go == null) return false;
        if (TryGetBounds(obj.Go, out bounds)) return true;
        bool found = false;
        foreach (var renderer in obj.Go.GetComponentsInChildren<Renderer>())
        {
            Rigidbody body = null;
            for (var t = renderer.transform; t != null; t = t.parent)
            { body = t.GetComponent<Rigidbody>(); if (body != null) break; }
            if (body != obj.Go.GetComponent<Rigidbody>()) continue;
            if (found) bounds.Encapsulate(renderer.bounds); else bounds = renderer.bounds;
            found = true;
        }
        return found;
    }

    void Release(NetObject obj, bool withPose)
    {
        if (obj == null || IsNativeWearableSuspended(obj) || boatRig.Manages(obj) || obj.HostControlled || session.IsHost && cargoSupports.IsBound(obj)) return;
        obj.RestSteps=0; QueueLocalRelease(obj);
    }

    void SendStates(double hostTime)
    {
        var objects = registry.Objects;
        if (objects.Count == 0)
            return;
        var packets = 0;
        var start = sendCursor;
        BitWriter w = null;
        var countPosition = 0;
        var count = 0;
        for (var n = 0; n < objects.Count; n++)
        {
            var index = (start + n) % objects.Count;
            var obj = objects[index];
            if (IsNativeWearableSuspended(obj) || boatRig.Manages(obj) || !IsPhysicsWriterReady(obj) || obj.Proxy || obj.AttachedTo != null || hingeMotions.ContainsKey(obj))
                continue;
            var body = Body(obj);
            if (body == null || !obj.Owner.Held && (body.isKinematic || body.IsSleeping()))
                continue;

            if (w != null && w.BitPosition + ObjectMessages.MaxStateBits > Protocol.MaxUnreliableBytes * 8)
            {
                FinishStates(w, countPosition, count);
                w = null;
                if (++packets == MaxPacketsPerSend)
                {
                    sendCursor = index;
                    return;
                }
            }
            if (w == null)
            {
                w = BeginStates(hostTime, Local, out countPosition);
                count = 0;
            }
            // The game carries some held objects kinematically, the engine block for one, so their
            // pose comes from the transform and their velocity from the previous send.
            var carried = body.isKinematic;
            var position = carried ? obj.Go.transform.position : body.position;
            var velocity = carried
                ? MotionTiming.EstimateVelocity(ToNet(position - obj.LastSentPosition), hostTime - obj.LastSentTime)
                : ToNet(body.velocity);
            obj.LastSentPosition = position;
            obj.LastSentTime = hostTime;
            new ObjectState
            {
                Id = obj.Id,
                OwnerSequence = obj.Owner.Seq,
                Position = ToNet(position),
                Rotation = ToNet(carried ? obj.Go.transform.rotation : body.rotation),
                Velocity = velocity,
                AngularVelocity = ToNet(carried ? Vector3.zero : body.angularVelocity),
            }.Write(w);
            count++;
        }
        if (w != null)
            FinishStates(w, countPosition, count);
        sendCursor = 0;
    }

    BitWriter BeginStates(double hostTime, byte owner, out int countPosition)
    {
        var w = session.BeginMessage(MessageType.ObjectStates);
        w.WriteUInt((uint)(long)(hostTime * 1000));
        w.Write(owner, ObjectMessages.SlotBits);
        countPosition = w.BitPosition;
        w.Write(0, ObjectMessages.CountBits);
        return w;
    }

    void FinishStates(BitWriter w, int countPosition, int count)
    {
        w.Patch(countPosition, (uint)count, ObjectMessages.CountBits);
        session.Broadcast(Channel.State);
    }

    void OnMessage(Connection from, MessageType type, BitReader r)
    {
        if (boatRig.OnMessage(from, type, r)) return;
        if (kekmetRig.OnMessage(from,type,r)) return;
        switch (type)
        {
            case MessageType.TrailerHitch:
                ReadHitch(from, r);
                break;
            case MessageType.ObjectHello when session.IsHost:
                var count = r.ReadUShort();
                var hash = r.ReadUInt();
                var fsmCount = r.ReadUShort();
                var fsmHash = r.ReadUInt();
                if (!built || !worldReady)
                {
                    DeferSnapshot(from);
                    break;
                }
                if (count != registry.Objects.Count || hash != registry.Hash)
                    ModConsole.Warning("Кооператив: у игрока " + from.Slot + " предметов " + count + ", у хоста " + registry.Objects.Count + ". Часть предметов не будет синхронизироваться. Проверьте версии и набор модов.");
                if (fsmCount != registry.Fsms.Count || fsmHash != registry.FsmHash)
                    ModConsole.Warning("Кооператив: у игрока " + from.Slot + " механизмов " + fsmCount + ", у хоста " + registry.Fsms.Count + ". Часть деталей не будет синхронизироваться.");
                SendSnapshot(from);
                break;
            case MessageType.ObjectSnapshot when !session.IsHost && from == session.HostConnection:
                ReadSnapshot(r);
                break;
            case MessageType.ObjectClaim when session.IsHost:
                if (from != null && from.Slot < Protocol.MaxPlayers && ObjectAuthorityMessages.TryReadClaim(r,out var claimIntent)) HandleAuthorityClaim(from.Slot,claimIntent);
                break;
            case MessageType.ObjectRelease when session.IsHost:
                if (from != null && from.Slot < Protocol.MaxPlayers && ObjectAuthorityMessages.TryReadRelease(r,out var releaseIntent)) HandleAuthorityRelease(from.Slot,releaseIntent);
                break;
            case MessageType.ObjectOwner when !session.IsHost:
                ReadOwnerCommit(from,r);
                break;
            case MessageType.ObjectRevoke:
                ReadRevoke(from,r); break;
            case MessageType.ObjectRevokeAck:
                ReadRevokeAck(from,r); break;
            case MessageType.ObjectStates:
                ReadStates(from, r);
                break;
            case MessageType.VehicleStates:
                ReadVehicles(from, r);
                break;
            case MessageType.ObjectGone:
                var goneId = r.ReadUInt();
                if (!r.Overflow)
                    HandleGone(from, goneId);
                break;
            case MessageType.ObjectShown:
                var shownId = r.ReadUInt();
                ObjectMessages.ReadPose(r, out var shownPosition, out var shownRotation);
                if (!r.Overflow)
                    HandleShown(from, shownId, shownPosition, shownRotation);
                break;
        }
    }



    public bool WasRecentlyHeld(NetObject obj, byte actor, double maxAgeSeconds)
    {
        if (!Active || obj == null || obj.Go == null || actor >= Protocol.MaxPlayers ||
            double.IsNaN(maxAgeSeconds) || double.IsInfinity(maxAgeSeconds) || maxAgeSeconds <= 0 ||
            !recentHolds.TryGetValue(obj, out var hold) || hold.Actor != actor ||
            obj.Owner.IsOwned && obj.Owner.Owner != actor) return false;
        double age = session.Now - hold.ReleasedAt;
        return age >= 0 && age <= System.Math.Min(1.0, maxAgeSeconds);
    }

    void ApplyOwner(NetObject obj, OwnerInfo info)
    {
        if (boatRig.Manages(obj)) return;
        if (!NativeRouteBus.OwnerAllowed(obj.HostControlled, info.Owner, info.Held)) return;
        var previous = obj.Owner;
        if (info.Held) { cargoSupports.Remove(obj); cargoSeeds.Remove(obj); }
        if (info.IsOwned && info.Held) recentHolds.Remove(obj);
        else if (previous.IsOwned && previous.Held)
            recentHolds[obj] = new RecentHold { Actor = previous.Owner, ReleasedAt = session.Now };
        if (info.IsOwned && recentHolds.TryGetValue(obj, out var recent) && recent.Actor != info.Owner)
            recentHolds.Remove(obj);
        if (Diagnostics.Logging)
            Diagnostics.Log("owner " + obj.Id.ToString("x8") + " " + obj.Key + " -> " + info.Owner + " seq=" + info.Seq + " held=" + info.Held);
        if (!ObjectAuthorityMessages.SameOwner(obj.Owner,info)) physicsReady.Remove(obj.Id);
        obj.Owner = info;
        obj.RestSteps = 0;
        if (obj.AttachedTo != null || hingeMotions.ContainsKey(obj))
            return;
        var heldElsewhere = info.IsOwned && info.Owner != Local && info.Held;
        if (obj.SeatTriggers != null)
        {
            foreach (var trigger in obj.SeatTriggers)
                trigger.enabled = !heldElsewhere;
        }
        // Two players got in at the same moment and the other one was given the seat.
        var drive = obj.Vehicle?.Drive;
        if (heldElsewhere && drive != null && drive.ActiveStateName == DriveState)
            drive.SendEvent(LeaveEvent);

        if (!IsPhysicsWriterReady(obj))
        {
            BeginProxy(obj);
            // A delayed local grant must preserve the layer chosen by the native hand.
            if (!obj.IsVehicle && (heldElsewhere || pickedObject == null || pickedObject.Value != obj.Go))
                obj.Go.layer = heldElsewhere ? HeldElsewhereLayer : obj.Layer;
            if (heldElsewhere && pickedObject != null && pickedObject.Value == obj.Go)
                pickUp.SendEvent("PROCEED Drop");
        }
        else
        {
            EndProxy(obj);
            if (!obj.IsVehicle && obj.Go.layer == HeldElsewhereLayer && (pickedObject == null || pickedObject.Value != obj.Go))
                obj.Go.layer = obj.Layer;
        }
    }

    void DropDeniedPickup(NetObject obj)
    {
        if(pickedObject!=null&&pickedObject.Value==obj.Go)pickUp.SendEvent("PROCEED Drop");
        var drive=obj.Vehicle?.Drive;
        if(drive!=null&&drive.ActiveStateName==DriveState)drive.SendEvent(LeaveEvent);
    }

    void ReadStates(Connection from, BitReader r)
    {
        var time = r.ReadUInt() / 1000.0;
        var owner = (byte)r.Read(ObjectMessages.SlotBits);
        var count = (int)r.Read(ObjectMessages.CountBits);
        if (r.Overflow || session.IsHost && (from == null || owner != from.Slot) || !session.IsHost && from != session.HostConnection)
            return;

        BitWriter relay = null;
        var relayCountPosition = 0;
        var relayCount = 0;

        for (var i = 0; i < count; i++)
        {
            var state = ObjectState.Read(r);
            if (r.Overflow)
                return;
            var obj = registry.Find(state.Id);
            if (obj == null || IsNativeWearableSuspended(obj) || boatRig.Manages(obj) || EffectivePhysicsWriter(obj) != owner || state.OwnerSequence != obj.Owner.Seq || !obj.Proxy || hingeMotions.ContainsKey(obj))
                continue;
            if(!authorityFrames.TryGetValue(obj.Id,out var previousFrame)||previousFrame.Owner.Seq!=obj.Owner.Seq||time>=previousFrame.Time)
                authorityFrames[obj.Id] = new ObjectAuthoritySeed { Id=obj.Id, Owner=obj.Owner, Time=time, Position=state.Position, Rotation=state.Rotation, Velocity=state.Velocity, AngularVelocity=state.AngularVelocity };
            obj.Buffer.Add(time, session.HostTime, new MotionState
            {
                Position = state.Position,
                Rotation = state.Rotation,
                Velocity = state.Velocity,
                AngularVelocity = state.AngularVelocity,
            });

            if (!session.IsHost || session.Connections.Count < 2)
                continue;
            if (relay == null)
            {
                relay = BeginStates(time, owner, out relayCountPosition);
                relayCount = 0;
            }
            state.Write(relay);
            relayCount++;
        }

        if (relay != null)
        {
            relay.Patch(relayCountPosition, (uint)relayCount, ObjectMessages.CountBits);
            session.Broadcast(Channel.State, from);
        }
    }

    public void LateUpdate()
    {
        if(!Active)return;
        boatRig.LateUpdate();
        foreach(var obj in registry.Objects)EnforceAuthority(obj);
        kekmetRig.ReplicaFollowRoot();
    }

    void OnPlayerLeft(PlayerInfo player)
    {
        boatRig.PlayerLeft(player.Slot);
        foreach (var motion in hingeMotions.Values) CancelHingePreparation(motion);
        recentHolds.Clear(); cargoSupports.Clear(); cargoSeeds.Clear();
        staleHinges.Clear();
        foreach (var item in hingeMotions) if (item.Value.Owner == player.Slot) staleHinges.Add(item.Key);
        foreach (var part in staleHinges) { RestoreHingeJoint(hingeMotions[part]); hingeMotions.Remove(part); EndProxy(part); }
        if (session == null || !session.IsHost)
            return;
        AuthorityPlayerLeft(player.Slot);
        released.Clear();
        table.ReleaseAll(player.Slot, released);
        foreach (var pair in released)
        {
            var obj = registry.Find(pair.Key);
            if (obj == null)
                continue;
            var seed=kekmetRig.Manages(obj)?kekmetRig.BeforeFreeze(obj):CaptureAuthoritySeed(obj);
            if(kekmetRig.Manages(obj))kekmetRig.SendBeforeAck(obj,null,0);
            seed.Owner=pair.Value;
            transfers.Remove(obj.Id); revoked.Remove(obj.Id); revokeAckAfterStep.Remove(obj.Id);
            PublishOwnerCommit(obj,new ObjectOwnerCommit{Seed=seed,Requester=Ownership.NoOwner,Accepted=true});
        }
    }

    void HookPickup()
    {
        var hand = GameObject.Find(HandPath);
        pickUp = hand == null ? null : hand.GetPlayMaker("PickUp");
        if (pickUp == null)
        {
            ModConsole.Error("Кооператив: не найдена логика подбора. Предметы в руках не будут синхронизироваться.");
            return;
        }
        pickedObject = pickUp.FsmVariables.FindFsmGameObject("PickedObject");
        foreach (var state in PickupStates)
            pickUp.FsmInject(state, OnLocalPickup, index: 0);
        foreach (var state in DropStates)
            pickUp.FsmInject(state, OnLocalDrop, index: 0);
    }

    // Entering the driver's seat holds the vehicle; nobody else can drive it until the driver gets out.
    void HookVehicles()
    {
        foreach (var obj in registry.Objects)
        {
            if (!obj.IsVehicle || obj.HostControlled)
                continue;
            obj.Vehicle.Lod?.AddSharedGlobalTransition(ReanchorEvent, "OFF");
            obj.Vehicle.Starter?.AddSharedGlobalTransition(StartEngineEvent, "Start engine");
            foreach (var fsm in obj.Go.GetComponentsInChildren<PlayMakerFSM>(true))
            {
                if (fsm.FsmName != "PlayerTrigger" || fsm.gameObject.name != "DriveTrigger")
                    continue;
                var vehicle = obj;
                fsm.FsmInject(DriveState, () => OnDrive(vehicle, true), index: 0);
                foreach (var state in LeaveStates)
                {
                    if (fsm.GetState(state) == null)
                        continue;
                    fsm.FsmInject(state, () => OnDrive(vehicle, false), index: 0);
                    if (obj.Vehicle.Drive == null)
                        fsm.AddSharedGlobalTransition(LeaveEvent, state);
                    obj.Vehicle.Drive = fsm;
                }
                obj.SeatTriggers = fsm.GetComponents<Collider>();
            }
        }
    }

    // A driver who dies or is moved out of the seat by the game never passes the seat's leave state,
    // and would keep the vehicle locked for everyone. Two checks apart, since the seat is claimed a
    // moment before the game names the current vehicle.
    void CheckSeats()
    {
        if (currentVehicle == null)
            return;
        var seated = !string.IsNullOrEmpty(currentVehicle.Value);
        foreach (var obj in registry.Objects)
        {
            var v = obj.Vehicle;
            if (v == null || obj.HostControlled || obj.Owner.Owner != Local || !obj.Owner.Held)
                continue;
            if (seated)
            {
                v.EmptySeatChecks = 0;
                continue;
            }
            if (++v.EmptySeatChecks < 2)
                continue;
            v.EmptySeatChecks = 0;
            Claim(obj, held: false);
        }
    }

    public void SetNativeDriver(NetObject vehicle, bool driving)
    {
        if (vehicle?.Go == null || registry.Find(vehicle.Id) != vehicle) return;
        OnDrive(vehicle, driving);
    }

    void OnDrive(NetObject vehicle, bool driving)
    {
        if (!Active || vehicle.HostControlled || vehicle.Owner.Owner == Local && vehicle.Owner.Held == driving)
            return;
        if (driving || vehicle.Owner.Owner == Local) Claim(vehicle,held:driving);
        else CancelLocalClaim(vehicle);
    }

    void OnLocalPickup()
    {
        if (!Active)
            return;
        var obj = registry.Find(pickedObject.Value);
        if (Diagnostics.Logging)
            Diagnostics.Log("pickup " + (pickedObject.Value == null ? "null" : pickedObject.Value.name) + (obj == null ? " UNREGISTERED" : " " + obj.Key));
        if (obj == null)
            return;
        CancelNativeDrop(obj);
        obj.LastHeldLocally = Time.time;
        Claim(obj, held: true);
    }

    void OnLocalDrop()
    {
        if (!Active)
            return;
        var obj = registry.Find(pickedObject.Value);
        if (Diagnostics.Logging)
            Diagnostics.Log("drop " + (pickedObject.Value == null ? "null" : pickedObject.Value.name) + (obj == null ? " UNREGISTERED" : " " + obj.Key));
        if (obj == null)
            return;
        obj.LastHeldLocally = Time.time;
        QueueNativeDrop(obj);
    }

    void ApplyProxy(NetObject obj, Rigidbody body, double hostTime, float dt)
    {
        // Installed parts no longer have a body and are placed by native assembly.
        if(body==null)return;
        // The game toggles some bodies itself, e.g. the Satsuma while a tool is in hand.
        if (body != null && !body.isKinematic)
        {
            obj.GameKinematic = false;
            body.isKinematic = true;
        }
        if (obj.Vehicle != null)
            ApplyVehicle(obj.Vehicle);

        var buffer = obj.Buffer;
        if (buffer.Count == 0)
            return;
        buffer.AdvanceDelay(dt);
        if (!buffer.Sample(hostTime - buffer.Delay, out var m))
            return;
        obj.TargetPosition = ToUnity(m.Position);
        obj.TargetRotation = ToUnity(m.Rotation);
        obj.HasTarget = true;
        if (body != null)
        {
            body.MovePosition(obj.TargetPosition);
            body.MoveRotation(obj.TargetRotation);
        }
        else
        {
            obj.Go.transform.position = ToUnity(m.Position);
            obj.Go.transform.rotation = ToUnity(m.Rotation);
        }
    }

    void BeginProxy(NetObject obj)
    {
        if (boatRig.Manages(obj)) return;
        gifuParking.Freeze(obj);
        if (obj.Proxy)
            return;
        obj.Proxy = true;
        obj.HasTarget = false;
        obj.Buffer ??= new SnapshotBuffer();
        obj.Buffer.Clear();
        var v = obj.Vehicle;
        if (v != null)
        {
            v.HasState = false;
            v.RemoteRunning = false;
            v.StartSent = false;
            if (v.Drivetrain != null)
            {
                v.DrivetrainWasEnabled = v.Drivetrain.enabled;
                v.Drivetrain.enabled = false;
            }
            if (v.Controller != null)
            {
                v.ControllerWasEnabled = v.Controller.enabled;
                v.Controller.enabled = false;
            }
        }
        var body = Body(obj);
        replicaCollisions.Update(obj, Local);
        if (body == null)
            return;
        obj.GameKinematic = body.isKinematic;
        obj.GameInterpolation = body.interpolation;
        body.isKinematic = true;
        body.interpolation = RigidbodyInterpolation.Interpolate;
    }

    void EndProxy(NetObject obj)
    {
        if (boatRig.Manages(obj)) return;
        if (!restoringAuthority && Active && !hingeMotions.ContainsKey(obj) && !IsPhysicsWriterReady(obj)) { EnforceAuthority(obj); return; }
        replicaCollisions.Restore(obj);
        if (!obj.Proxy)
        {
            gifuParking.Committed(obj);
            return;
        }
        obj.Proxy = false;
        var v = obj.Vehicle;
        if (v != null)
        {
            if (v.Drivetrain != null)
                v.Drivetrain.enabled = v.DrivetrainWasEnabled;
            if (v.Controller != null)
                v.Controller.enabled = v.ControllerWasEnabled;
            foreach (var fsm in v.DriverOnly)
                fsm.enabled = true;
            if (!obj.HostControlled) Reanchor(obj, v);
        }
        var body = Body(obj);
        if (body == null)
            return;
        body.isKinematic = obj.GameKinematic;
        body.interpolation = obj.GameInterpolation;
        gifuParking.Committed(obj);
    }

    // Out of view range the game pins a parked vehicle to the world with a joint at the spot where it
    // left the range. A vehicle someone else drove away from there would be pulled back once it is
    // simulated here again, so the pin is set again where the vehicle is now.
    static void Reanchor(NetObject obj, VehicleParts v)
    {
        if (v.Lod == null || v.Lod.ActiveStateName != "OFF")
            return;
        foreach (var joint in obj.Go.GetComponents<FixedJoint>())
        {
            if (joint.connectedBody == null)
                Object.DestroyImmediate(joint);
        }
        v.Lod.SendEvent(ReanchorEvent);
    }

    // A part without a rigidbody is bolted onto something and placed by its parent; a world pose
    // from another machine would shift it relative to that parent.
    void SetPose(NetObject obj, Vec3 position, Quat rotation)
    {
        if (boatRig.Manages(obj)) return;
        if (hingeMotions.ContainsKey(obj)) return;
        var body = Body(obj);
        if (body == null)
            return;
        obj.Go.transform.position = ToUnity(position);
        obj.Go.transform.rotation = ToUnity(rotation);
        if (body.isKinematic)
            return;
        body.velocity = Vector3.zero;
        body.angularVelocity = Vector3.zero;
        body.Sleep();
    }

    // The game destroys a part's rigidbody when it is bolted on and adds a new one when it comes off.
    Rigidbody Body(NetObject obj)
    {
        if (obj.Body == null && fixedStep >= obj.NextBodyCheck)
        {
            obj.Body = obj.Go == null ? null : obj.Go.GetComponent<Rigidbody>();
            obj.NextBodyCheck = fixedStep + BodyCheckInterval;
        }
        return obj.Body;
    }


    public System.Func<bool> RecoveryTransactionsSettled { get; set; }
    readonly Dictionary<GameObject, List<FsmBool>> recoveryInstalled = new();
    double nextRecoveryStatus;

    void RefreshRecoveryStatuses()
    {
        if (session.Now < nextRecoveryStatus) return;
        nextRecoveryStatus = session.Now + .5; recoveryInstalled.Clear();
        foreach (var fsm in registry.Fsms)
        {
            if (fsm == null || fsm.FsmName != "Data") continue;
            var part = fsm.FsmVariables.FindFsmGameObject("ThisPart")?.Value;
            if (part == null) part = fsm.gameObject;
            var installed = fsm.FsmVariables.FindFsmBool("Installed"); var bolted = fsm.FsmVariables.FindFsmBool("Bolted");
            if (installed == null && bolted == null) continue;
            if (!recoveryInstalled.TryGetValue(part, out var flags)) recoveryInstalled[part] = flags = new List<FsmBool>();
            if (installed != null) flags.Add(installed); if (bolted != null) flags.Add(bolted);
        }
    }

    public bool CanRecoverLooseObject(uint id)
    {
        if (!Active || RecoveryTransactionsSettled?.Invoke() == false) return false;
        var obj = registry.Find(id);
        if (obj == null || obj.Go == null || !obj.Go.activeInHierarchy || obj.IsVehicle || obj.Go.name == "BOAT" ||
            obj.FixedAnchor || obj.Owner.Held || obj.Owner.IsOwned && obj.Owner.Owner != Local || obj.Pending || transfers.ContainsKey(obj.Id) || obj.AttachedTo != null || hingeMotions.ContainsKey(obj) ||
            ObjectRegistry.IsNativeHingeBody(obj.Go) || obj.Go.GetComponent<Joint>() != null) return false;
        RefreshRecoveryStatuses();
        if (recoveryInstalled.TryGetValue(obj.Go, out var flags)) foreach (var flag in flags) if (flag.Value) return false;
        var body = Body(obj);
        if (body == null || body.isKinematic && !obj.Proxy) return false;
        for (var parent = obj.Go.transform.parent; parent != null; parent = parent.parent)
            if (parent.name == "PLAYER" || parent.GetComponent<CarDynamics>() != null || parent.name == "BOAT") return false;
        return true;
    }

    public bool TryRecoverLooseObject(uint id, Vector3 position, Quaternion rotation)
    {
        if (!Active || !session.IsHost || !CanRecoverLooseObject(id) || !FiniteVector(position) || !FiniteRotation(rotation)) return false;
        var obj = registry.Find(id);
        FreezeAuthority(obj);
        cargoSupports.Remove(obj); cargoSeeds.Remove(obj);
        // Force a new owner revision even for a resting object; an equal revision would
        // legitimately discard the recovery pose on peers. No clone or item-number changes.
        if (obj.Owner.IsOwned)
        {
            if (!table.Release(id, obj.Owner.Owner, out var previousOwner)) return false;
            ApplyOwner(obj, previousOwner);
        }
        if (!table.TryClaim(id, Local, false, out var claimed)) return false;
        ApplyOwner(obj, claimed);
        obj.Buffer?.Clear(); obj.HasTarget = false; obj.Pending = false;
        obj.LastSentTime = double.NaN; obj.LastSentPosition = position; obj.RestSteps = 0;
        SetPose(obj, ToNet(position), ToNet(rotation));
        if (!table.Release(id, Local, out var releasedOwner)) return false;
        ApplyOwner(obj, releasedOwner);
        var recoveredSeed=new ObjectAuthoritySeed{Id=id,Owner=releasedOwner,Time=session.HostTime,Position=ToNet(position),Rotation=ToNet(rotation)};
        PublishOwnerCommit(obj,new ObjectOwnerCommit{Seed=recoveredSeed,Requester=Ownership.NoOwner,Accepted=true});
        return true;
    }

    static bool FiniteVector(Vector3 v) => FiniteFloat(v.x) && FiniteFloat(v.y) && FiniteFloat(v.z);
    static bool FiniteRotation(Quaternion q) => FiniteFloat(q.x) && FiniteFloat(q.y) && FiniteFloat(q.z) && FiniteFloat(q.w) &&
        q.x*q.x + q.y*q.y + q.z*q.z + q.w*q.w > .5f && q.x*q.x + q.y*q.y + q.z*q.z + q.w*q.w < 1.5f;
    static bool FiniteFloat(float v) => !float.IsNaN(v) && !float.IsInfinity(v);

    // Native proof: FLATBED#Detach connects its CharacterJoint either to the
    // tractor or to FLATBED/HookTarget/DetachPivot. There is no transform parent.
    public System.Func<byte, Vector3?> ActorWorldPosition { get; set; }
    NetObject flatbed, hitchTractor;
    PlayMakerFSM hitchDistance, hitchDetach, hitchRemove;
    FsmBool nativeTrailerAttached;
    Joint hitchJoint;
    Rigidbody hitchPivot;
    FixedJoint hitchPivotJoint;
    bool hitchReady, hitchAttached, hitchApplying, hitchDistanceWasEnabled, hitchPendingApply, hitchPendingPose, hitchAwaitingDecision;
    Vec3 hitchApplyPosition; Quat hitchApplyRotation;
    uint hitchEpoch, hitchRevision, hitchSequence;
    readonly uint[] hitchLastRequest = new uint[Protocol.MaxPlayers];
    readonly bool[] hitchLastAccepted = new bool[Protocol.MaxPlayers];
    double nextHitchSnapshot;
    readonly HashSet<PlayMakerFSM> hitchHooks = new();
    public int HitchAccepted { get; private set; }
    public int HitchRejected { get; private set; }
    public int HitchTopologyRepairs { get; private set; }
    public string TrailerStatus => "Сцепка: готова=" + hitchReady + "; соединена=" + hitchAttached + "; ревизия=" + hitchRevision + "; принято=" + HitchAccepted + "; отклонено=" + HitchRejected;

    void ResetTrailer()
    {
        if (hitchDistance != null) hitchDistance.enabled = hitchDistanceWasEnabled;
        flatbed = hitchTractor = null; hitchDistance = hitchDetach = hitchRemove = null;
        nativeTrailerAttached = null; hitchJoint = null; hitchPivot = null; hitchPivotJoint = null;
        hitchReady = hitchAttached = hitchApplying = hitchPendingApply = hitchPendingPose = hitchAwaitingDecision = false;
        hitchEpoch = hitchRevision = hitchSequence = 0; nextHitchSnapshot = 0;
        System.Array.Clear(hitchLastRequest, 0, hitchLastRequest.Length);
        System.Array.Clear(hitchLastAccepted, 0, hitchLastAccepted.Length);
        hitchHooks.RemoveWhere(fsm => fsm == null);
    }

    void BindTrailer()
    {
        foreach (var obj in registry.Objects)
        {
            if (obj.Go == null) continue;
            if (obj.Go.name == "FLATBED") flatbed = obj;
            else if (obj.Go.name == "KEKMET(350-400psi)") hitchTractor = obj;
        }
        if (flatbed?.Go == null || hitchTractor?.Go == null) return;
        hitchDetach = flatbed.Go.GetPlayMaker("Detach");
        var hook = hitchTractor.Go.transform.Find("Trailer/Hook");
        var remove = hitchTractor.Go.transform.Find("Trailer/Remove");
        hitchDistance = hook == null ? null : hook.GetPlayMaker("Distance");
        hitchRemove = remove == null ? null : remove.GetPlayMaker("Use");
        hitchJoint = flatbed.Go.GetComponent<Joint>();
        hitchPivot = flatbed.Go.transform.Find("HookTarget/DetachPivot")?.GetComponent<Rigidbody>();
        hitchPivotJoint = hitchPivot == null ? null : hitchPivot.GetComponent<FixedJoint>();
        nativeTrailerAttached = hitchDistance?.FsmVariables.FindFsmBool("TrailerAttached");
        if (hitchDistance == null || hitchDetach == null || hitchJoint == null ||
            hitchJoint.GetType().Name != "CharacterJoint" || hitchPivot == null || hitchPivotJoint == null || nativeTrailerAttached == null) return;
        hitchDistanceWasEnabled = hitchDistance.enabled;
        if (!session.IsHost) hitchDistance.enabled = false;
        InstallTrailerHooks();
    }

    void InstallTrailerHooks()
    {
        if (hitchDistance != null && hitchDistance.GetState("State 3") != null && hitchHooks.Add(hitchDistance))
        {
            hitchDistance.FsmInject("State 3", () => LocalHitch(true), index: 1);
            hitchDistance.AddSharedGlobalTransition("MSCCOOP_HITCH_ATTACHED", "State 3");
        }
        if (hitchRemove != null && hitchRemove.GetState("Close door") is { } close && hitchHooks.Add(hitchRemove))
        {
            // Native sends TRAILERDETACH and GLOBALEVENT before deactivating this handle.
            hitchRemove.FsmInject("Close door", () => LocalHitch(false), index: System.Math.Max(0, close.Actions.Length - 1));
            hitchRemove.AddSharedGlobalTransition("MSCCOOP_HITCH_DETACH", "Close door");
        }
    }

    void UpdateTrailer()
    {
        if (flatbed?.Go == null || hitchTractor?.Go == null || hitchDistance == null || hitchDetach == null || hitchJoint == null) return;
        InstallTrailerHooks();
        if (hitchPendingApply && hitchDetach.Fsm.Started) ApplyNativeHitch(hitchAttached, hitchPendingPose, hitchApplyPosition, hitchApplyRotation);
        if (!hitchReady && session.IsHost)
        {
            var state = hitchDistance.ActiveStateName;
            if (!hitchDistance.Fsm.Started || state == "State 4" || state == "State 5" || state == "Initialize" || state == "State?") return;
            hitchEpoch = unchecked((uint)System.Environment.TickCount); if (hitchEpoch == 0) hitchEpoch = 1;
            hitchRevision = 1; hitchReady = true; hitchAttached = nativeTrailerAttached.Value;
            ApplyNativeHitch(hitchAttached, false, default(Vec3), default(Quat));
            SendHitchState(null, Ownership.NoOwner, 0, false);
        }
        if (!hitchReady) { if (!session.IsHost) hitchDistance.enabled = false; return; }
        if (!hitchAwaitingDecision && !hitchPendingApply) EnsureNativeHitchTopology(hitchAttached);
        var physicsActor = hitchTractor.Owner.IsOwned ? hitchTractor.Owner.Owner : (byte)0;
        hitchDistance.enabled = hitchDistanceWasEnabled && physicsActor == Local;
        if (session.IsHost && hitchAttached && flatbed.Owner.Owner != physicsActor && !flatbed.Owner.Held)
        {
            TransferCanonical(flatbed,physicsActor,false);
        }
        if (session.IsHost && session.Now >= nextHitchSnapshot)
        { nextHitchSnapshot = session.Now + 1; SendHitchState(null, Ownership.NoOwner, 0, false); }
    }

    void LocalHitch(bool attachedNow)
    {
        if (hitchApplying || !Active || !hitchReady || hitchSequence == uint.MaxValue || flatbed?.Go == null) return;
        uint sequence = ++hitchSequence;
        var position = ToNet(flatbed.Go.transform.position); var rotation = ToNet(flatbed.Go.transform.rotation);
        if (session.IsHost) HandleHitchIntent(null, Local, hitchEpoch, sequence, attachedNow, position, rotation);
        else
        {
            var writer = session.BeginMessage(MessageType.TrailerHitch);
            writer.WriteByte(0); writer.WriteUInt(hitchEpoch); writer.WriteUInt(sequence); writer.WriteUInt(flatbed.Id); writer.WriteBool(attachedNow);
            ObjectMessages.WritePose(writer, position, rotation);
            hitchAwaitingDecision = session.Send(session.HostConnection, Channel.Control);
            if (!hitchAwaitingDecision) ApplyNativeHitch(hitchAttached, false, default(Vec3), default(Quat));
        }
    }

    void HandleHitchIntent(Connection from, byte actor, uint epoch, uint sequence, bool attachedNow, Vec3 position, Quat rotation)
    {
        if (!session.IsHost || !hitchReady || actor >= Protocol.MaxPlayers || epoch != hitchEpoch || sequence == 0) return;
        if (sequence <= hitchLastRequest[actor])
        { SendHitchState(from, actor, sequence, sequence == hitchLastRequest[actor] && hitchLastAccepted[actor]); return; }
        if (sequence - hitchLastRequest[actor] > 4096) return;
        hitchLastRequest[actor] = sequence;
        bool allowed;
        if (attachedNow)
        {
            var hook = hitchTractor.Go.transform.Find("Trailer/Hook");
            var target = flatbed.Go.transform.Find("HookTarget");
            var authority = hitchTractor.Owner.IsOwned ? hitchTractor.Owner.Owner : (byte)0;
            allowed = actor == authority && hook != null && target != null && (hook.position - target.position).sqrMagnitude <= .55f * .55f;
        }
        else
        {
            var actorPosition = actor == Local ? GameObject.Find("PLAYER")?.transform.position : ActorWorldPosition?.Invoke(actor);
            var handle = hitchTractor.Go.transform.Find("Trailer/Remove");
            allowed = actorPosition.HasValue && handle != null && (actorPosition.Value - handle.position).sqrMagnitude <= 3f * 3f;
        }
        hitchLastAccepted[actor] = allowed && hitchRevision != uint.MaxValue;
        if (!allowed || hitchRevision == uint.MaxValue)
        { HitchRejected++; SendHitchState(from, actor, sequence, false); return; }
        if (hitchAttached != attachedNow)
        {
            hitchAttached = attachedNow; hitchRevision++;
            // The sender's pose is used only if it currently owns this physical body.
            bool usePose = actor == flatbed.Owner.Owner;
            ApplyNativeHitch(attachedNow, usePose, position, rotation);
            if (!attachedNow && flatbed.Owner.IsOwned) TransferCanonical(flatbed,Ownership.NoOwner,false);
        }
        EnsureNativeHitchTopology(hitchAttached);
        HitchAccepted++; SendHitchState(null, actor, sequence, true);
    }

    void SendHitchState(Connection to, byte actor, uint sequence, bool accepted)
    {
        if (!hitchReady || flatbed?.Go == null) return;
        var writer = session.BeginMessage(MessageType.TrailerHitch);
        writer.WriteByte(1); writer.WriteUInt(hitchEpoch); writer.WriteUInt(hitchRevision); writer.WriteUInt(flatbed.Id); writer.WriteBool(hitchAttached);
        ObjectMessages.WritePose(writer, ToNet(flatbed.Go.transform.position), ToNet(flatbed.Go.transform.rotation));
        writer.WriteByte(actor); writer.WriteUInt(sequence); writer.WriteBool(accepted);
        if (to == null) session.Broadcast(Channel.Control); else session.Send(to, Channel.Control);
    }

    void ReadHitch(Connection from, BitReader reader)
    {
        byte mode = reader.ReadByte(); uint epoch = reader.ReadUInt(); uint revisionOrSequence = reader.ReadUInt(); uint id = reader.ReadUInt(); bool attachedNow = reader.ReadBool();
        ObjectMessages.ReadPose(reader, out var position, out var rotation);
        byte actor = Ownership.NoOwner; uint ack = 0; bool accepted = false;
        if (mode == 1) { actor = reader.ReadByte(); ack = reader.ReadUInt(); accepted = reader.ReadBool(); }
        if (reader.Overflow || mode > 1 || epoch == 0 || revisionOrSequence == 0 || flatbed?.Go == null || id != flatbed.Id ||
            reader.RemainingBits >= 8 || reader.Read(reader.RemainingBits) != 0 || reader.Overflow) return;
        if (mode == 0)
        { if (session.IsHost && from != null) HandleHitchIntent(from, from.Slot, epoch, revisionOrSequence, attachedNow, position, rotation); return; }
        if (session.IsHost || from != session.HostConnection || actor >= Protocol.MaxPlayers && actor != Ownership.NoOwner ||
            hitchReady && epoch != hitchEpoch || hitchReady && revisionOrSequence < hitchRevision) return;
        bool changed = !hitchReady || revisionOrSequence > hitchRevision;
        bool ownDecision = actor == Local && ack == hitchSequence;
        bool rejectedPrediction = ownDecision && !accepted;
        if (ownDecision) hitchAwaitingDecision = false;
        hitchEpoch = epoch; hitchRevision = revisionOrSequence; hitchAttached = attachedNow; hitchReady = true;
        if (changed || rejectedPrediction) ApplyNativeHitch(attachedNow, changed, position, rotation);
        else if (!hitchAwaitingDecision && !hitchPendingApply) EnsureNativeHitchTopology(attachedNow);
    }

    void ApplyNativeHitch(bool attachedNow, bool usePose, Vec3 position, Quat rotation)
    {
        if (hitchDetach == null || !hitchDetach.Fsm.Started || hitchJoint == null || hitchPivot == null)
        { hitchPendingApply = true; hitchPendingPose = usePose; hitchApplyPosition = position; hitchApplyRotation = rotation; return; }
        hitchPendingApply = hitchPendingPose = false;
        hitchApplying = true;
        try
        {
            if (usePose) SetPose(flatbed, position, rotation);
            hitchDetach.SendEvent(attachedNow ? "TRAILERATTACH" : "TRAILERDETACH");
            // Pin topology is always native, including kinematic proxies. A stale tractor
            // connectedBody must never survive an acknowledged uncouple.
            EnsureNativeHitchTopology(attachedNow);
            nativeTrailerAttached.Value = attachedNow;
            bool wasEnabled = hitchDistance.enabled; hitchDistance.enabled = true;
            hitchDistance.SendEvent(attachedNow ? "MSCCOOP_HITCH_ATTACHED" : "GLOBALEVENT");
            hitchDistance.enabled = wasEnabled;
            if (!attachedNow)
            {
                if (hitchRemove != null && hitchRemove.Fsm.Started && hitchRemove.GetState("Close door") != null)
                { hitchRemove.gameObject.SetActive(true); hitchRemove.SendEvent("MSCCOOP_HITCH_DETACH"); }
            }
        }
        finally { hitchApplying = false; }
    }

    void EnsureNativeHitchTopology(bool attachedNow)
    {
        if (flatbed?.Go == null || hitchTractor?.Go == null || hitchJoint == null || hitchPivot == null || hitchPivotJoint == null) return;
        var ownBody = flatbed.Go.GetComponent<Rigidbody>();
        var expected = attachedNow ? hitchTractor.Go.GetComponent<Rigidbody>() : hitchPivot;
        if (ownBody == null || expected == null) return;
        // Serialized FixedJoint102010 connects DetachPivot91238 back to FLATBED90406;
        // it is NOT a world pin. CharacterJoint102292 selects tractor or that self pivot.
        if (hitchPivotJoint.connectedBody != ownBody) { hitchPivotJoint.connectedBody = ownBody; HitchTopologyRepairs++; }
        if (hitchJoint.connectedBody != expected) { hitchJoint.connectedBody = expected; HitchTopologyRepairs++; }
    }

    public bool PrepareNativeVehicleSave()
    {
        if (!Active || !session.IsHost || flatbed == null) return true;
        if (!hitchReady || nativeTrailerAttached == null || hitchDistance == null) return false;
        nativeTrailerAttached.Value = hitchAttached;
        bool enabled = hitchDistance.enabled; bool applying = hitchApplying; hitchDistance.enabled = true; hitchApplying = true;
        try
        {
            hitchDistance.SendEvent("SAVEGAME");
            // Prepare may be followed by a cancelled save. Leave the native watch usable;
            // the real SAVEGAME broadcast will enter its normal terminal save state again.
            hitchDistance.SendEvent(hitchAttached ? "MSCCOOP_HITCH_ATTACHED" : "GLOBALEVENT");
        }
        finally { hitchDistance.enabled = enabled; hitchApplying = applying; }
        return true;
    }


    public void DumpTrailer(System.IO.TextWriter writer)
    {
        writer.WriteLine(TrailerStatus);
        writer.WriteLine("flatbedId\ttractorId\tnativeFlag\tconnectedBody\tselfPivot\tproxy\towner\tworldPosition\tpivotWorld\ttopologyRepairs\tpivotFixedConnectedBody\ttractorHookWorld\tflatbedHookWorld\ttractorEuler\tflatbedEuler");
        writer.WriteLine((flatbed == null ? 0 : flatbed.Id) + "\t" + (hitchTractor == null ? 0 : hitchTractor.Id) + "\t" + nativeTrailerAttached?.Value + "\t" +
            (hitchJoint?.connectedBody == null ? "none" : hitchJoint.connectedBody.name) + "\t" + (hitchJoint != null && hitchJoint.connectedBody == hitchPivot) + "\t" +
            flatbed?.Proxy + "\t" + flatbed?.Owner.Owner + "\t" + (flatbed?.Go == null ? "none" : flatbed.Go.transform.position.ToString("F3")) + "\t" +
            (hitchPivot == null ? "none" : hitchPivot.position.ToString("F3")) + "\t" + HitchTopologyRepairs + "\t" +
            (hitchPivotJoint?.connectedBody == null ? "none" : hitchPivotJoint.connectedBody.name) + "\t" +
            (hitchDistance == null ? "none" : hitchDistance.transform.position.ToString("F4")) + "\t" +
            (flatbed?.Go == null ? "none" : flatbed.Go.transform.Find("HookTarget").position.ToString("F4")) + "\t" +
            (hitchTractor?.Go == null ? "none" : hitchTractor.Go.transform.eulerAngles.ToString("F3")) + "\t" +
            (flatbed?.Go == null ? "none" : flatbed.Go.transform.eulerAngles.ToString("F3")));
    }

    static Vec3 ToNet(Vector3 v) => new(v.x, v.y, v.z);
    static Quat ToNet(Quaternion q) => new(q.x, q.y, q.z, q.w);
    static Vector3 ToUnity(Vec3 v) => new(v.X, v.Y, v.Z);
    static Quaternion ToUnity(Quat q) => new(q.X, q.Y, q.Z, q.W);
}

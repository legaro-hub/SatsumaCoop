using System;
using System.Collections.Generic;
using System.IO;
using HutongGames.PlayMaker;
using MSCLoader;
using MSCCoop.Net;
using UnityEngine;

namespace MSCCoop;

// The game only ever seats a driver. Anyone else in a cabin is a walking character that a moving
// vehicle slides out from under, so the cabin offers a passenger seat mirrored from the driver's,
// entered with the same button and held the same way the game holds a driver: parented to the
// vehicle with player movement stopped.
sealed class PassengerSeat(ObjectRegistry registry)
{
    const string Button = "DrivingMode";
    const string Prompt = "ПАССАЖИР";
    const string InCabinState = "Press return";
    const float ExitSideways = 1.3f;

    sealed class Cabin
    {
        public NetObject Vehicle;
        public PlayMakerFSM Trigger;
        public PlayMakerFSM Drive;
        public Transform DriverHead;
        public BoxCollider Area;
        public bool Boat, Trailer;
        public byte Index;
        public Transform Bed, RequiredPart;
        public SatsumaSeatAssembly[] AssemblySeats;
        public MeshCollider BowBench;
        public Transform BoatHull;
        public Vector3 BoatEyes;
    }

    readonly List<Cabin> cabins = new();
    Session session;
    SeatClaimLedger seatLedger;
    SeatClaimState canonicalSeats;
    SeatClaimIntent pendingSeat;
    SeatClaimDecision pendingDecision;
    bool hasPending, hasDecision, applyingSeatState;
    uint seatSequence;
    uint[] seatCatalogue = new uint[0];
    double pendingSince, nextSeatSnapshot;
    public Func<bool> DriverHoverBlocked { get; set; }
    readonly TrailerPassengerMotion trailerMotion = new TrailerPassengerMotion();
    public bool IsTrailerSeated => seated != null && seated.Trailer;
    public float TrailerCrouchAmount => IsTrailerSeated ? trailerMotion.Crouch : 0;
    public Func<uint, Vector3, bool> SeatOccupied { get; set; }
    public Func<byte, Vector3?> ActorWorldPosition { get; set; }
    public uint SeatedVehicle => seated?.Vehicle == null ? 0 : seated.Vehicle.Id;
    public float SeatYaw => seat == null ? 0 : seat.localEulerAngles.y;
    public byte SeatedIndex => seated == null ? (byte)0 : seated.Index;
    public bool IsCustomSeated => Seated;
    public int SeatAccepted { get; private set; }
    public int SeatRejected { get; private set; }
    public int SeatRevoked { get; private set; }
    byte Local => session == null ? (byte)0 : session.LocalSlot;
    readonly HashSet<PlayMakerFSM> boatHooks = new();
    GameObject boatDriver;
    public Action<NetObject, bool> NativeDriverChanged { get; set; }
    public Func<bool> IsLocallyDead { get; set; }
    Transform player;
    FsmGameObject pov;
    FsmBool playerStop;
    FsmString currentVehicle;
    FsmString interaction;
    FsmBool driverPrompt;
    Cabin seated;
    NativePassengerCabinExit pendingCabinExit;
    string cabinExitStatus = "none";
    Transform seat;
    Vector3 seatedOffset;
    bool prompting;
    sealed class ControlFlag { public Behaviour Control; public bool WasEnabled; }
    readonly List<ControlFlag> seatedControls = new();
    CharacterController seatedController;
    bool controllerWasEnabled, stopWasSet, pendingBodyRestore;
    float boardingSide = 1;
    Vector3 entryBeforeSit;
    public Vector3 LastExitWorld { get; private set; }

    public bool Seated => seated != null;
    public int Count => cabins.Count;
    public string DebugStatus => "Пассажир: мест=" + cabins.Count + "; сидит=" + Seated + "; транспорт=" + (seated?.Vehicle.Go == null ? "" : seated.Vehicle.Go.name);

    public void Attach(Session newSession)
    {
        Detach(); session = newSession;
        session.MessageReceived += OnSeatMessage; session.PlayerLeft += OnSeatPlayerLeft;
        ResetSeatClaims();
    }

    public void Detach()
    {
        ClearPassengerPrompt();
        if (Seated) StandInternal(false);
        if (session != null) { session.MessageReceived -= OnSeatMessage; session.PlayerLeft -= OnSeatPlayerLeft; }
        session = null; ResetSeatClaims();
        if (pendingBodyRestore && !NativeOwnsStoppedBody()) RestorePassengerBody();
        CompletePassengerExit();
    }

    void ResetSeatClaims()
    {
        seatLedger = null; canonicalSeats = default(SeatClaimState); seatCatalogue = new uint[0];
        seatSequence = 0; nextSeatSnapshot = 0; ClearPendingSeat();
    }

    void InitializeSeatClaims()
    {
        var ids = new List<uint>();
        foreach (var cabin in cabins) if (!ids.Contains(cabin.Vehicle.Id)) ids.Add(cabin.Vehicle.Id);
        seatCatalogue = ids.ToArray();
        if (session == null || !session.IsHost || ids.Count == 0) return;
        uint epoch = unchecked((uint)Environment.TickCount); if (epoch == 0) epoch = 1;
        seatLedger = new SeatClaimLedger(epoch, seatCatalogue); canonicalSeats = seatLedger.State;
        SendSeatState(null);
    }

    void ClearPendingSeat()
    { hasPending = hasDecision = false; pendingSeat = default(SeatClaimIntent); pendingDecision = default(SeatClaimDecision); }

    bool RequestSit(Cabin cabin)
    {
        if (session == null || session.State != SessionState.Connected || canonicalSeats.Epoch == 0 || hasPending || Seated ||
            !SeatAvailable(cabin) || seatSequence == uint.MaxValue || IsLocallyDead?.Invoke() == true) return false;
        pendingSeat = new SeatClaimIntent { Epoch = canonicalSeats.Epoch, Sequence = ++seatSequence,
            Kind = SeatClaimKind.Acquire, VehicleId = cabin.Vehicle.Id, SeatIndex = cabin.Index };
        hasPending = true; hasDecision = false; pendingSince = session.Now;
        if (session.IsHost) HandleSeatIntent(null, Local, pendingSeat);
        else if (!SendSeatIntent(pendingSeat)) { ClearPendingSeat(); return false; }
        return true;
    }

    bool SendSeatIntent(SeatClaimIntent intent)
    {
        SeatClaimMessages.WriteIntent(session.BeginMessage(MessageType.PassengerSeatIntent), intent);
        return session.Send(session.HostConnection, Channel.Control);
    }

    void ReleaseSeatClaim()
    {
        if (applyingSeatState || session == null || session.State != SessionState.Connected || canonicalSeats.Epoch == 0) return;
        if (session.IsHost)
        {
            if (seatLedger != null && seatLedger.ReleaseActor(Local)) { canonicalSeats = seatLedger.State; SendSeatState(null); }
            return;
        }
        if (seatSequence == uint.MaxValue) return;
        pendingSeat = new SeatClaimIntent { Epoch = canonicalSeats.Epoch, Sequence = ++seatSequence, Kind = SeatClaimKind.Release };
        hasPending = true; hasDecision = false; pendingSince = session.Now;
        SendSeatIntent(pendingSeat); // A failed send remains pending and is retried below.
    }

    public void ReleaseActor(byte actor)
    {
        if (session == null || !session.IsHost || seatLedger == null || actor >= Protocol.MaxPlayers) return;
        if (seatLedger.ReleaseActor(actor)) { canonicalSeats = seatLedger.State; SendSeatState(null); }
        if (actor == Local) { ClearPendingSeat(); StandInternal(IsLocallyDead?.Invoke() == true); }
    }
    void OnSeatPlayerLeft(PlayerInfo info) => ReleaseActor(info.Slot);

    Cabin FindCabin(uint id, byte index)
    { foreach (var cabin in cabins) if (cabin.Vehicle.Id == id && cabin.Index == index) return cabin; return null; }

    bool RemoteNearEntry(Cabin cabin, Vector3 feet)
    {
        var root = cabin.Vehicle.Go.transform;
        EntryProfile(cabin.Vehicle.Go.name, out var outward, out var half);
        var head = SeatHead(cabin); var centre = EntryCentre(cabin, head, outward); var local = root.InverseTransformPoint(feet);
        if (!cabin.Boat && !cabin.Trailer && local.x * Mathf.Sign(head.x) <= .08f) return false;
        if (Mathf.Abs(local.x - centre.x) > half.x + .15f || Mathf.Abs(local.z - centre.z) > half.z + .15f) return false;
        EntryVerticalInterval(cabin, centre, half, out var low, out var high, true);
        return VerticalIntervalsOverlap(feet.y - .15f, feet.y + 1.90f, low, high);
    }

    void HandleSeatIntent(Connection from, byte actor, SeatClaimIntent intent)
    {
        if (session == null || !session.IsHost || seatLedger == null || actor >= Protocol.MaxPlayers) return;
        bool allowed = intent.Kind == SeatClaimKind.Release;
        var cabin = FindCabin(intent.VehicleId, intent.SeatIndex);
        if (intent.Kind == SeatClaimKind.Acquire && cabin != null &&
            (actor == Local ? SeatAvailable(cabin) : RemoteSeatAvailable(cabin)))
        {
            var actorPosition = actor == Local ? player?.position : ActorWorldPosition?.Invoke(actor);
            allowed = actorPosition.HasValue && (actor == Local ? InEntryBox(cabin) : RemoteNearEntry(cabin, actorPosition.Value));
            if (SeatOccupied?.Invoke(cabin.Vehicle.Id, cabin.Vehicle.Go.transform.TransformPoint(SeatHead(cabin))) == true) allowed = false;
        }
        SeatClaimDecision decision; bool duplicate;
        bool accepted = allowed ? seatLedger.TryApply(actor, intent, out decision, out duplicate) :
            seatLedger.Reject(actor, intent, out decision, out duplicate);
        if (!SeatClaimMessages.ValidDecision(decision)) return;
        if (!duplicate) { if (accepted) SeatAccepted++; else SeatRejected++; }
        canonicalSeats = seatLedger.State; SendSeatState(null);
        if (actor == Local) { pendingDecision = decision; hasDecision = true; CompletePendingSeat(); }
        else
        {
            var writer = session.BeginMessage(MessageType.PassengerSeatState); writer.WriteByte(1);
            SeatClaimMessages.WriteDecision(writer, decision); session.Send(from, Channel.Control);
        }
    }

    void SendSeatState(Connection to)
    {
        if (session == null || !session.IsHost || seatLedger == null) return;
        var writer = session.BeginMessage(MessageType.PassengerSeatState); writer.WriteByte(0);
        SeatClaimMessages.WriteState(writer, seatLedger.State);
        if (to == null) session.Broadcast(Channel.Control); else session.Send(to, Channel.Control);
    }

    void OnSeatMessage(Connection from, MessageType type, BitReader reader)
    {
        if (session == null || session.State != SessionState.Connected || from == null || !from.Established) return;
        if (type == MessageType.PassengerSeatIntent)
        {
            if (session.IsHost && SeatClaimMessages.TryReadIntent(reader, out var intent)) HandleSeatIntent(from, from.Slot, intent);
            return;
        }
        if (type != MessageType.PassengerSeatState || session.IsHost || from != session.HostConnection) return;
        byte mode = reader.ReadByte(); if (reader.Overflow) return;
        if (mode == 0)
        {
            if (!SeatClaimMessages.TryReadState(reader, seatCatalogue, out var state) ||
                canonicalSeats.Epoch != 0 && (state.Epoch != canonicalSeats.Epoch || state.Revision < canonicalSeats.Revision)) return;
            canonicalSeats = state; ApplySeatState(); CompletePendingSeat();
        }
        else if (mode == 1 && SeatClaimMessages.TryReadDecision(reader, out var decision) && hasPending &&
            decision.Actor == Local && decision.Epoch == pendingSeat.Epoch && decision.Sequence == pendingSeat.Sequence)
        { pendingDecision = decision; hasDecision = true; CompletePendingSeat(); }
    }

    void ApplySeatState()
    {
        if (seated == null) return;
        var a = canonicalSeats.Get(Local);
        if (a.VehicleId == seated.Vehicle.Id && a.SeatIndex == seated.Index) return;
        applyingSeatState = true;
        try { StandInternal(IsLocallyDead?.Invoke() == true); }
        finally { applyingSeatState = false; }
    }

    void CompletePendingSeat()
    {
        if (!hasPending || !hasDecision || canonicalSeats.Epoch != pendingDecision.Epoch || canonicalSeats.Revision < pendingDecision.SnapshotRevision) return;
        var intent = pendingSeat; var decision = pendingDecision; ClearPendingSeat();
        if (!decision.Accepted || intent.Kind == SeatClaimKind.Release) return;
        var allocation = canonicalSeats.Get(Local);
        var cabin = FindCabin(intent.VehicleId, intent.SeatIndex);
        // A late successful acquire receipt must never reseat after death, release or disconnect.
        if (allocation.VehicleId != intent.VehicleId || allocation.SeatIndex != intent.SeatIndex || IsLocallyDead?.Invoke() == true ||
            Seated || player == null || currentVehicle == null || !string.IsNullOrEmpty(currentVehicle.Value) || cabin == null ||
            !SeatAvailable(cabin) || !InEntryBox(cabin)) { ReleaseSeatClaim(); return; }
        Sit(cabin);
    }

    void UpdateSeatClaims()
    {
        if (session == null || session.State != SessionState.Connected) return;
        if (IsLocallyDead?.Invoke() == true && (Seated || hasPending && pendingSeat.Kind == SeatClaimKind.Acquire)) { ExitForDeath(); return; }
        if (session.IsHost && seatLedger != null)
        {
            int revoked = ReleaseInvalidClaims(seatLedger, InvalidNativeSeat);
            if (revoked != 0)
            {
                SeatRevoked += revoked; canonicalSeats = seatLedger.State;
                SendSeatState(null); ApplySeatState();
            }
        }
        if (session.IsHost && seatLedger != null && session.Now >= nextSeatSnapshot)
        { nextSeatSnapshot = session.Now + 1; canonicalSeats = seatLedger.State; SendSeatState(null); }
        if (hasPending && session.Now - pendingSince >= 2)
        {
            if (pendingSeat.Kind == SeatClaimKind.Release) { pendingSince = session.Now; if (!session.IsHost) SendSeatIntent(pendingSeat); }
            else if (session.Now - pendingSince >= 10) { ClearPendingSeat(); ReleaseSeatClaim(); }
        }
        if (!hasPending && !Seated && canonicalSeats.Epoch != 0 && canonicalSeats.Get(Local).VehicleId != 0) ReleaseSeatClaim();
    }

    // Structural seat validity is independent of host render/LOD distance.
    bool InvalidNativeSeat(SeatClaimAllocation allocation)
    {
        var cabin = FindCabin(allocation.VehicleId, allocation.SeatIndex);
        if (cabin?.Vehicle.Go == null) return true;
        return cabin.Vehicle.Go.name.StartsWith("SATSUMA", StringComparison.Ordinal) &&
            !SatsumaSeatAssembly.AnyInstalledAndFastened(cabin.AssemblySeats);
    }
    internal static int ReleaseInvalidClaims(SeatClaimLedger ledger, Predicate<SeatClaimAllocation> invalid)
    {
        if (ledger == null || invalid == null) return 0;
        int released = 0;
        for (byte actor = 0; actor < Protocol.MaxPlayers; actor++)
        {
            var allocation = ledger.State.Get(actor);
            if (allocation.VehicleId != 0 && invalid(allocation) && ledger.ReleaseActor(actor)) released++;
        }
        return released;
    }

    public void OnLevelLoaded()
    {
        if (Seated) StandInternal(false);
        ResetSeatClaims();
        cabins.Clear();
        boatHooks.RemoveWhere(fsm => fsm == null);
        boatDriver = null;
        pendingCabinExit = null; cabinExitStatus = "level-cleared";
        seated = null;
        player = null;
        seatedController = null; seatedControls.Clear(); controllerWasEnabled = false; pendingBodyRestore = false;
    }

    public void OnGameReady()
    {
        var go = GameObject.Find("PLAYER");
        if (go == null)
            return;
        player = go.transform;
        var globals = PlayMakerGlobals.Instance.Variables;
        pov = globals.FindFsmGameObject("POV");
        playerStop = globals.FindFsmBool("PlayerStop");
        currentVehicle = globals.FindFsmString("PlayerCurrentVehicle");
        interaction = globals.FindFsmString("GUIinteraction");
        driverPrompt = globals.FindFsmBool("GUIdrive");

        cabins.Clear();
        foreach (var obj in registry.Objects)
        {
            if (obj.Go == null || Excluded(obj.Go.name))
                continue;
            if (obj.Go.name == "FLATBED")
            {
                var bed = obj.Go.transform.Find("Bed");
                if (bed != null) for (byte index = 0; index < 2; index++)
                    cabins.Add(new Cabin { Vehicle = obj, Trailer = true, Bed = bed, Index = index });
                continue;
            }
            bool boat = obj.Go.name == "BOAT";
            if ((!obj.IsVehicle && !boat) || !EntryProfile(obj.Go.name, out _, out _))
                continue;
            PlayMakerFSM trigger = null, drive = null;
            foreach (var fsm in obj.Go.GetComponentsInChildren<PlayMakerFSM>(true))
            {
                if (fsm.FsmName != "PlayerTrigger")
                    continue;
                if (fsm.gameObject.name == "DriveTrigger")
                    drive = fsm;
                else if (fsm.gameObject.name == "PlayerTrigger")
                    trigger = fsm;
            }
            var head = drive == null ? null : DriverHead(obj.Go.transform, drive);
            if (trigger != null && head != null)
            {
                var cabin = new Cabin { Vehicle = obj, Trigger = trigger, Drive = drive, DriverHead = head,
                    Area = trigger.GetComponent<BoxCollider>(), Boat = boat,
                    BowBench = boat ? obj.Go.transform.Find("GFX/Colliders/boat_coll_006")?.GetComponent<MeshCollider>() : null };
                if(boat)
                {
                    cabin.BoatHull=BoatPassengerFrame.Resolve(obj);
                    cabin.BoatEyes=BoatPassengerFrame.BenchEyesInHull(cabin.BowBench,cabin.BoatHull,0);
                }
                if (obj.Go.name.StartsWith("SATSUMA", StringComparison.Ordinal))
                    cabin.AssemblySeats = new[] {
                        SatsumaSeatAssembly.Bind(obj.Go.transform,"Interior/TriggersSeatPassenger/trigger_seat_passenger",4),
                        SatsumaSeatAssembly.Bind(obj.Go.transform,"Interior/TriggersSeatPassenger/trigger_bucket_seat_passenger",4) };
                cabins.Add(cabin);
                if (boat) cabins.Add(new Cabin { Vehicle = obj, Trigger = trigger, Drive = drive, DriverHead = head,
                    Area = cabin.Area, Boat = true, BowBench = cabin.BowBench, Index = 1,
                    BoatHull=cabin.BoatHull, BoatEyes=BoatPassengerFrame.BenchEyesInHull(cabin.BowBench,cabin.BoatHull,1) });
                else if (obj.Go.name.StartsWith("SATSUMA", StringComparison.Ordinal))
                {
                    var rear = obj.Go.transform.Find("Interior/pivot_seat_rear");
                    if (rear != null) cabins.Add(new Cabin { Vehicle = obj, Trigger = trigger, Drive = drive, DriverHead = head,
                        Area = cabin.Area, RequiredPart = rear, Index = 1,
                        AssemblySeats = new[] { SatsumaSeatAssembly.Bind(obj.Go.transform,"Interior/trigger_seat_rear",2) } });
                }
                if (boat) HookBoatDriver(obj, drive);
            }
        }
        InitializeSeatClaims();
    }

    void HookBoatDriver(NetObject obj, PlayMakerFSM drive)
    {
        if (drive == null || drive.GetState("Player in car") == null || drive.GetState("Create player") == null ||
            drive.GetState("Passout") == null) return;
        if (boatHooks.Add(drive))
        {
            var root = obj.Go;
            // Native entry enables BOAT/Controls only for this local driver. Rigidbody proxies
            // on the other peer follow its owner; do not activate the other player's controls.
            drive.FsmInject("Player in car", () => BoatDriverChanged(root, true), index: 0);
            drive.FsmInject("Create player", () => BoatDriverChanged(root, false), index: 0);
            drive.FsmInject("Passout", () => BoatDriverChanged(root, false), index: 0);
            drive.AddSharedGlobalTransition("MSCCOOP_LEAVE_SEAT", "Create player");
        }
        if (drive.ActiveStateName == "Player in car" && currentVehicle.Value == "Boat")
            BoatDriverChanged(obj.Go, true);
    }

    void BoatDriverChanged(GameObject root, bool driving)
    {
        var obj = root == null ? null : registry.Find(root);
        if (obj == null) return;
        boatDriver = driving ? root : null;
        NativeDriverChanged?.Invoke(obj, driving);
    }

    internal static bool Excluded(string name) =>
        name == null || name.StartsWith("KEKMET", StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith("COMBINE", StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith("JONNEZ", StringComparison.OrdinalIgnoreCase);

    // Most drive triggers name the driver's head pivot in a variable; the Satsuma fills it in later and
    // the Gifu has none, but every one of them has an object of that name.
    static Transform DriverHead(Transform vehicle, PlayMakerFSM drive)
    {
        var head = drive.FsmVariables.FindFsmGameObject("DriverHeadPivot");
        if (head != null && head.Value != null)
            return head.Value.transform;
        foreach (var t in vehicle.GetComponentsInChildren<Transform>(true))
        {
            if (t.name == "DriverHeadPivot")
                return t;
        }
        return null;
    }

    public void Update()
    {
        if (player == null)
            return;
        UpdateSeatClaims();
        if (pendingBodyRestore)
        {
            if (!NativeOwnsStoppedBody() && playerStop != null && !playerStop.Value) RestorePassengerBody();
            else HoldPassengerBody();
            if (pendingBodyRestore) return;
        }
        CompletePassengerExit();
        if (session == null || session.State != SessionState.Connected) { ClearPassengerPrompt(); return; }
        if (boatDriver != null && currentVehicle.Value != "Boat" && !player.IsChildOf(boatDriver.transform))
            BoatDriverChanged(boatDriver, false);
        if (seated != null)
        {
            if (seat == null || cInput.GetKeyDown(Button))
                Stand();
            else
            {
                HoldPassengerBody();
                if (seated.Vehicle.Go == null || !seated.Vehicle.Go.activeInHierarchy ||
                    (seated.Trailer ? seated.Bed == null : !SeatAvailable(seated))) { Stand(); return; }
                UpdateTrailerPoseInput();
                AnchorPassengerEyes();
            }
            return;
        }

        var cabin = string.IsNullOrEmpty(currentVehicle.Value) ? CabinOffered() : null;
        if (cabin == null)
        {
            if (prompting && interaction.Value == Prompt)
                interaction.Value = "";
            prompting = false;
            return;
        }
        if (string.IsNullOrEmpty(interaction.Value) || interaction.Value == Prompt)
        {
            interaction.Value = Prompt;
            prompting = true;
        }
        if (!hasPending && cInput.GetKeyDown(Button))
            RequestSit(cabin);
    }

    void ClearPassengerPrompt()
    {
        if (prompting && interaction != null && interaction.Value == Prompt) interaction.Value = "";
        prompting = false;
    }

    // Resolve the actual POV after the boat proxy has moved, rather than reusing a
    // standing-camera offset captured before boarding (or before native crouch/swim).
    void AnchorPassengerEyes()
    {
        if (seated == null || seated.Vehicle.Go == null || player == null || seat == null) return;
        seat.localPosition = seated.Trailer ? TrailerEyes(seated) : SeatPosition(seated);
        seat.localRotation = SeatRotation(seated);
        var eyes = pov?.Value == null ? null : pov.Value.transform;
        if (eyes != null && eyes.IsChildOf(player)) player.position += seat.position - eyes.position;
    }

    void UpdateTrailerPoseInput()
    {
        if (!IsTrailerSeated) return;
        bool menu = PlayMakerGlobals.Instance.Variables.FindFsmBool("PlayerInMenu")?.Value == true;
        trailerMotion.Advance(Time.deltaTime, !menu && cInput.GetKeyDown("Crouch"),
            !menu && cInput.GetKey("ReachLeft"), !menu && cInput.GetKeyDown("Jump"));
    }

    Vector3 TrailerEyes(Cabin cabin)
    {
        var direction = cabin.Bed.InverseTransformDirection(player.forward); direction.y = 0;
        if (direction.sqrMagnitude > .0001f) direction.Normalize(); else direction = Vector3.forward;
        var lean = direction * (TrailerPassengerPose.LeanReach * trailerMotion.Lean);
        var value = TrailerPassengerPose.Eyes(cabin.Index, trailerMotion.Crouch, new MSCCoop.Net.Vec3(lean.x, 0, lean.z));
        return new Vector3(value.X, value.Y, value.Z);
    }

    public void LateUpdate()
    {
        if (seated == null || player == null || seat == null) return;
        HoldPassengerBody(); AnchorPassengerEyes();
    }

    // The native cabin is only a prerequisite. The actual interaction is a small box
    // beside the passenger seat, never the driver's half of the vehicle.

    // A remote actor's authenticated pose/seat claim must not depend on the host's
    // render-distance LOD. Local offers still require the live native FSMs below.
    bool RemoteSeatAvailable(Cabin cabin)
    {
        if (cabin.Vehicle.Go == null || !cabin.Vehicle.Go.activeInHierarchy) return false;
        if (cabin.Trailer) return cabin.Bed != null && Vector3.Dot(cabin.Bed.up, Vector3.up) > .90f;
        if (cabin.Vehicle.Go.name.StartsWith("SATSUMA", StringComparison.Ordinal) &&
            !SatsumaSeatAssembly.AnyInstalledAndFastened(cabin.AssemblySeats)) return false;
        return NativePassengerCabinExit.MatchesBinding(cabin.Vehicle.Go.transform, cabin.Trigger,
            cabin.Drive, cabin.Area, cabin.DriverHead);
    }

    bool SeatAvailable(Cabin cabin)
    {
        if (cabin.Vehicle.Go == null || !cabin.Vehicle.Go.activeInHierarchy) return false;
        if (cabin.Trailer) return cabin.Bed != null && Vector3.Dot(cabin.Bed.up, Vector3.up) > .90f;
        if (cabin.Vehicle.Go.name.StartsWith("SATSUMA", StringComparison.Ordinal) &&
            !SatsumaSeatAssembly.AnyAvailable(cabin.AssemblySeats)) return false;
        return cabin.Trigger != null && cabin.Trigger.enabled && cabin.Trigger.gameObject.activeInHierarchy &&
            cabin.Trigger.Fsm.Started && cabin.Drive != null && cabin.Drive.enabled && cabin.Drive.Fsm.Started;
    }

    bool AllocatedToOther(Cabin cabin)
    {
        if (canonicalSeats.Epoch == 0) return false;
        for (byte actor = 0; actor < Protocol.MaxPlayers; actor++)
        { var a = canonicalSeats.Get(actor); if (actor != Local && a.VehicleId == cabin.Vehicle.Id && a.SeatIndex == cabin.Index) return true; }
        return false;
    }

    Cabin CabinOffered()
    {
        if (DriverHoverBlocked?.Invoke() == true) return null;
        if (driverPrompt != null && driverPrompt.Value || IsLocallyDead?.Invoke() == true || hasPending) return null;
        Cabin best = null; float score = float.PositiveInfinity;
        foreach (var cabin in cabins)
        {
            if (!SeatAvailable(cabin) || AllocatedToOther(cabin) || !InEntryBox(cabin)) continue;
            if (!cabin.Trailer && (!CabinStateAllowsEntry(cabin.Vehicle.Go.name, cabin.Boat, cabin.Trigger.ActiveStateName) ||
                cabin.Drive.ActiveStateName == InCabinState)) continue;
            float distance = (cabin.Vehicle.Go.transform.TransformPoint(SeatHead(cabin)) - pov.Value.transform.position).sqrMagnitude;
            if (distance < score) { best = cabin; score = distance; }
        }
        return best;
    }

    internal static bool CabinStateAllowsEntry(string name, bool boat, string state) =>
        boat || state == InCabinState ||
        // Gifu's elevated native trigger starts above its ground-level passenger entry.
        // Never force Press return: that state reparents native objects and changes PlayerInCar.
        // The initialized active cabin/drive and all exact passenger-side body/XZ/view gates
        // remain mandatory in CabinOffered and InEntryBox. Only this known idle state is allowed.
        (name == "GIFU(750/450psi)" && state == "Wait for player");

    static bool EntryProfile(string name, out float outward, out Vector3 half)
    {
        outward = .20f;
        half = Vector3.zero;
        if (name == null || Excluded(name)) return false;
        if (name.StartsWith("SATSUMA", StringComparison.OrdinalIgnoreCase)) half = new Vector3(.34f, .65f, .42f);
        else if (name.StartsWith("HAYOSIKO", StringComparison.OrdinalIgnoreCase)) { outward = .22f; half = new Vector3(.36f, .75f, .48f); }
        else if (name.StartsWith("FERNDALE", StringComparison.OrdinalIgnoreCase)) { outward = .22f; half = new Vector3(.38f, .70f, .50f); }
        else if (name.StartsWith("RCO_RUSCKO", StringComparison.OrdinalIgnoreCase)) { outward = .18f; half = new Vector3(.30f, .65f, .40f); }
        else if (name.StartsWith("GIFU", StringComparison.OrdinalIgnoreCase)) { outward = .25f; half = new Vector3(.42f, .85f, .55f); }
        else if (name == "BOAT") { outward = 0; half = new Vector3(.40f, .75f, .55f); }
        else if (name == "FLATBED") { outward = .85f; half = new Vector3(.42f, .90f, .60f); }
        else return false;
        return true;
    }

    Vector3 EyeOffset() => player == null || pov?.Value == null ? Vector3.zero :
        player.InverseTransformPoint(pov.Value.transform.position);

    Vector3 EntryCentre(Cabin cabin, Vector3 head, float outward)
    {
        var centre = head;
        // Entry is measured at the native cabin, not the much lower root of a seated player.
        // Keep only its height: the horizontal box remains our small passenger-side profile.
        if (!cabin.Boat && !cabin.Trailer && cabin.Area != null)
            centre.y = cabin.Vehicle.Go.transform.InverseTransformPoint(cabin.Area.transform.TransformPoint(cabin.Area.center)).y;
        if (cabin.Trailer)
        {
            // Boarding remains reachable from the ground beside the bed, even
            // though the attached rider now stands higher than the old car pose.
            centre.y = cabin.Vehicle.Go.transform.InverseTransformPoint(
                cabin.Bed.TransformPoint(new Vector3(cabin.Index == 0 ? -.60f : .60f, .77f, 1.80f))).y;
        }
        if (cabin.Boat)
        {
            float side = cabin.Index == 0 ? -1 : 1;
            if (side == 0) side = 1;
            centre.x += side * .85f;
        }
        else centre.x += Mathf.Sign(head.x) * outward;
        return centre;
    }

    bool InEntryBox(Cabin cabin)
    {
        if (pov?.Value == null || !EntryProfile(cabin.Vehicle.Go.name, out var outward, out var half)) return false;
        var root = cabin.Vehicle.Go.transform;
        var head = SeatHead(cabin);
        var local = root.InverseTransformPoint(player.position);
        // Mirrored car seats have positive X here. Never offer at the centre or on the driver's side.
        if (!cabin.Boat && !cabin.Trailer && (Mathf.Abs(head.x) < .1f || local.x * Mathf.Sign(head.x) <= .08f)) return false;
        var delta = local - EntryCentre(cabin, head, outward);
        if (Mathf.Abs(delta.x) > half.x || Mathf.Abs(delta.z) > half.z ||
            !CapsuleReachesEntry(cabin, EntryCentre(cabin, head, outward), half)) return false;
        var camera = pov.Value.transform;
        var toSeat = root.TransformPoint(head) - camera.position;
        if (toSeat.sqrMagnitude > 1.8f * 1.8f) return false;
        // A standing player looks down at a low car seat. Test horizontal facing so entry
        // does not require crouching or a steep camera pitch before pressing the button.
        toSeat.y = 0;
        var facing = camera.forward; facing.y = 0;
        return toSeat.sqrMagnitude <= .35f * .35f || Vector3.Dot(facing.normalized, toSeat.normalized) >= .15f;
    }

    internal static bool VerticalIntervalsOverlap(float playerMin, float playerMax, float entryMin, float entryMax) =>
        Finite(playerMin) && Finite(playerMax) && Finite(entryMin) && Finite(entryMax) &&
        playerMin <= playerMax && entryMin <= entryMax && playerMax >= entryMin && playerMin <= entryMax;

    internal static bool BodyReachesVerticalInterval(float capsuleMin, float capsuleMax, float eyeY, float entryMin, float entryMax)
    {
        if (!Finite(capsuleMin) || !Finite(capsuleMax) || !Finite(eyeY) || capsuleMin > capsuleMax) return false;
        const float margin = .10f;
        float top = capsuleMax > eyeY ? capsuleMax : eyeY;
        return VerticalIntervalsOverlap(capsuleMin - margin, top + margin, entryMin, entryMax);
    }

    static bool Finite(float value) => !float.IsNaN(value) && !float.IsInfinity(value);

    void EntryVerticalInterval(Cabin cabin, Vector3 centre, Vector3 half, out float low, out float high, bool authority = false)
    {
        if (!cabin.Boat && !cabin.Trailer && cabin.Area != null)
        {
            // Native Press return remains required; use the actual native cabin's vertical span.
            // Checking PLAYER's root against its centre rejected a standing Gifu passenger.
            if (authority)
            {
                if (!NativePassengerCabinExit.TryAreaWorldY(cabin.Area, out low, out high)) low = high = float.NaN;
                return;
            }
            var bounds = cabin.Area.bounds; low = bounds.min.y; high = bounds.max.y;
        }
        else
        {
            // The stern trigger does not cover the bow. Its small forward entry box also
            // accepts a swimmer whose capsule/eyes reach the bench while the feet are lower.
            float y = cabin.Vehicle.Go.transform.TransformPoint(centre).y;
            float reach = half.y * Mathf.Abs(cabin.Vehicle.Go.transform.lossyScale.y);
            low = y - reach; high = y + reach;
        }
    }

    bool CapsuleReachesEntry(Cabin cabin, Vector3 centre, Vector3 half)
    {
        var capsule = player.GetComponent<CharacterController>();
        if (capsule == null || !capsule.enabled) return false;
        EntryVerticalInterval(cabin, centre, half, out var low, out var high);
        var eye = pov?.Value == null ? null : pov.Value.transform;
        if (eye == null || !eye.IsChildOf(player)) return false;
        var bounds = capsule.bounds;
        // Native PLAYER uses a short 0.5m collision capsule, while its standing POV is
        // about 1.4m above the root. Reach is the body segment up to that actual eye,
        // not an assumed upright controller height. XZ, native cabin, distance and look
        // checks are still applied separately by InEntryBox/Offered.
        return BodyReachesVerticalInterval(bounds.min.y, bounds.max.y, eye.position.y, low, high);
    }

    static Vector3 SeatHead(Cabin cabin)
    {
        var vehicle = cabin.Vehicle.Go.transform;
        if (cabin.Trailer)
        {
            var eyes = TrailerPassengerPose.Eyes(cabin.Index, 0, default(MSCCoop.Net.Vec3));
            return vehicle.InverseTransformPoint(cabin.Bed.TransformPoint(new Vector3(eyes.X, eyes.Y, eyes.Z)));
        }
        if(cabin.Boat)
            return vehicle.InverseTransformPoint(SeatFrame(cabin).TransformPoint(cabin.BoatEyes));
        var head = vehicle.InverseTransformPoint(cabin.DriverHead.position);
        head.x = -head.x;
        if (cabin.RequiredPart != null) head.z = vehicle.InverseTransformPoint(cabin.RequiredPart.position).z;
        return head;
    }

    static Transform SeatFrame(Cabin cabin) => cabin.Trailer && cabin.Bed != null ? cabin.Bed :
        cabin.Boat && cabin.BoatHull!=null ? cabin.BoatHull : cabin.Vehicle.Go.transform;
    static Vector3 SeatPosition(Cabin cabin)
    {
        if (cabin.Trailer)
        { var eyes = TrailerPassengerPose.Eyes(cabin.Index, 0, default(MSCCoop.Net.Vec3)); return new Vector3(eyes.X, eyes.Y, eyes.Z); }
        return cabin.Boat ? cabin.BoatEyes : SeatHead(cabin);
    }

    static Quaternion SeatRotation(Cabin cabin)
    {
        if (cabin.Trailer) return Quaternion.identity;
        if (cabin.Boat) return Quaternion.Euler(0, 180, 0);
        var rotation = Quaternion.Inverse(cabin.Vehicle.Go.transform.rotation) * cabin.DriverHead.rotation;
        return new Quaternion(rotation.x, -rotation.y, -rotation.z, rotation.w);
    }

    void Sit(Cabin cabin)
    {
        if (pov.Value == null)
            return;
        if (prompting && interaction.Value == Prompt)
            interaction.Value = "";
        prompting = false;

        pendingCabinExit = null; // A new genuine seat supersedes cleanup from an older exit.
        trailerMotion.Reset();
        var vehicle = cabin.Vehicle.Go.transform;
        var head = SeatHead(cabin);
        seat = new GameObject("MSCCoop Passenger").transform;
        seat.SetParent(SeatFrame(cabin), false);
        seat.localPosition = SeatPosition(cabin);
        seat.localRotation = SeatRotation(cabin);

        var eyes = player.InverseTransformPoint(pov.Value.transform.position);
        entryBeforeSit = player.position;
        boardingSide = Mathf.Sign(vehicle.InverseTransformPoint(player.position).x - head.x);
        if (boardingSide == 0) boardingSide = 1;
        stopWasSet = playerStop.Value;
        SavePassengerBody();
        playerStop.Value = true;
        player.SetParent(seat, false);
        player.localRotation = Quaternion.identity;
        seatedOffset = -eyes;
        player.localPosition = seatedOffset;
        seated = cabin;
    }

    public void ExitForDeath()
    {
        ClearPendingSeat();
        if (seated != null) StandInternal(true);
        ReleaseSeatClaim();
        if (player == null) return;
        // Exact registered vehicle and actual PLAYER/POV hierarchy only. This includes
        // KEKMET, COMBINE and both JONNEZ drivers, without offering passenger seats there.
        foreach (var obj in registry.Objects)
        {
            if (obj.Go == null || !obj.IsVehicle && obj.Go.name != "BOAT" ||
                !player.IsChildOf(obj.Go.transform) && (pov?.Value == null || !pov.Value.transform.IsChildOf(obj.Go.transform))) continue;
            foreach (var drive in obj.Go.GetComponentsInChildren<PlayMakerFSM>(true))
            {
                if (drive.FsmName != "PlayerTrigger" || drive.gameObject.name != "DriveTrigger" ||
                    !drive.enabled || !drive.Fsm.Started || drive.GetState("Create player") == null) continue;
                drive.AddSharedGlobalTransition("MSCCOOP_DEATH_LEAVE", "Create player");
                drive.SendEvent("MSCCOOP_DEATH_LEAVE");
                return;
            }
        }
    }

    byte SeatOccupant(Cabin cabin)
    { for (byte a = 0; a < Protocol.MaxPlayers; a++) { var seat = canonicalSeats.Get(a); if (seat.VehicleId == cabin.Vehicle.Id && seat.SeatIndex == cabin.Index) return a; } return Ownership.NoOwner; }

    public void Dump(TextWriter writer)
    {
        writer.WriteLine(DebugStatus + "; revoked=" + SeatRevoked);
        var controller = player == null ? null : player.GetComponent<CharacterController>();
        writer.WriteLine("CONTROLS\tcontroller=" + (controller == null ? "нет" : controller.enabled.ToString()) +
            "\tcontrollerHeight=" + (controller == null ? "нет" : controller.height.ToString("F3", System.Globalization.CultureInfo.InvariantCulture)) +
            "\tcontrollerCenter=" + (controller == null ? "нет" : controller.center.ToString("F3")) +
            "\tpovWorld=" + (pov?.Value == null ? "нет" : pov.Value.transform.position.ToString("F3")) +
            "\tsavedController=" + controllerWasEnabled + "\tsavedControls=" + seatedControls.Count + "\tpendingRestore=" + pendingBodyRestore + "\ttrailer=" + IsTrailerSeated + "\ttrailerCrouch=" + trailerMotion.Crouch + "\ttrailerLean=" + trailerMotion.Lean + "\tlastExitWorld=" + LastExitWorld.ToString("F3") + "\tcabinExit=" + cabinExitStatus);
        writer.WriteLine("objectId\tname\tboat\tcabinState\tdriverState\tactive\theadLocal\tseatEyeWorld\tplayerRootWorld\tstandingEntryWorld\tentryHalfLocal\teligible\tcapsuleWorldY\tentryWorldY\tverticalOverlap\tbodyWorldY\tcabinStateAllowed");
        foreach (var cabin in cabins)
        {
            if (cabin.Vehicle.Go == null) continue;
            var root = cabin.Vehicle.Go.transform;
            var head = SeatHead(cabin);
            var eyeWorld = root.TransformPoint(head);
            var playerWorld = eyeWorld - root.rotation * SeatRotation(cabin) * EyeOffset();
            EntryProfile(cabin.Vehicle.Go.name, out var outward, out var half);
            var entryCentre = EntryCentre(cabin, head, outward);
            var entryWorld = root.TransformPoint(entryCentre);
            EntryVerticalInterval(cabin, entryCentre, half, out var low, out var high);
            var capsuleBounds = controller == null ? default(Bounds) : controller.bounds;
            string capsuleY = controller == null || !controller.enabled ? "disabled" : capsuleBounds.min.y.ToString("F3", System.Globalization.CultureInfo.InvariantCulture) + "," + capsuleBounds.max.y.ToString("F3", System.Globalization.CultureInfo.InvariantCulture);
            writer.WriteLine(cabin.Vehicle.Id + "\t" + cabin.Vehicle.Go.name + "\t" + cabin.Boat + "\t" +
                (cabin.Trigger == null ? "trailer" : cabin.Trigger.ActiveStateName) + "\t" + cabin.Drive?.ActiveStateName + "\t" + cabin.Vehicle.Go.activeInHierarchy + "\t" +
                head.ToString("F3") + "\t" + eyeWorld.ToString("F3") + "\t" + playerWorld.ToString("F3") + "\t" +
                entryWorld.ToString("F3") + "\t" + half.ToString("F3") + "\t" + InEntryBox(cabin) + "\t" + capsuleY + "\t" +
                low.ToString("F3", System.Globalization.CultureInfo.InvariantCulture) + "," + high.ToString("F3", System.Globalization.CultureInfo.InvariantCulture) + "\t" + CapsuleReachesEntry(cabin, entryCentre, half) + "\t" +
                (controller == null || !controller.enabled || pov?.Value == null ? "disabled" :
                (capsuleBounds.min.y - .10f).ToString("F3", System.Globalization.CultureInfo.InvariantCulture) + "," +
                (Mathf.Max(capsuleBounds.max.y, pov.Value.transform.position.y) + .10f).ToString("F3", System.Globalization.CultureInfo.InvariantCulture)) + "\t" +
                CabinStateAllowsEntry(cabin.Vehicle.Go.name, cabin.Boat, cabin.Trigger?.ActiveStateName) + "\tseat=" + cabin.Index + "\toccupant=" + SeatOccupant(cabin) + "\ttrailer=" + cabin.Trailer);
        }
    }

    void SavePassengerBody()
    {
        seatedController = player.GetComponent<CharacterController>();
        controllerWasEnabled = seatedController != null && seatedController.enabled;
        seatedControls.Clear();
        // These are the exact components disabled by native PLAYER#Stopping / Stop.
        foreach (var behaviour in player.GetComponents<MonoBehaviour>())
        {
            var name = behaviour.GetType().Name;
            if (name != "CharacterMotor" && name != "FPSInputController") continue;
            seatedControls.Add(new ControlFlag { Control = behaviour, WasEnabled = behaviour.enabled });
        }
        // The native crouch/reach rig can keep moving the camera after boarding from
        // water, even though its CharacterMotor is stopped. Pause only these exact
        // PLAYER pose FSMs; swimming, needs, death and the actual mouse look stay native.
        // Restore every enabled flag to the value saved before this passenger seat.
        foreach (var fsm in player.GetComponents<PlayMakerFSM>())
            if (OwnsPassengerPoseFsm(fsm.FsmName)) seatedControls.Add(new ControlFlag { Control = fsm, WasEnabled = fsm.enabled });
        HoldPassengerBody();
    }

    internal static bool OwnsPassengerPoseFsm(string name) =>
        name == "Stopping" || name == "Crouch" || name == "Reach";

    void HoldPassengerBody()
    {
        if (seatedController != null) seatedController.enabled = false;
        foreach (var flag in seatedControls) if (flag.Control != null) flag.Control.enabled = false;
    }

    bool NativeOwnsStoppedBody()
    {
        var globals = PlayMakerGlobals.Instance.Variables;
        if (globals.FindFsmBool("PlayerSleeps")?.Value == true) return true;
        var systems = GameObject.Find("Systems");
        if (systems == null) return false;
        var dead = systems.transform.Find("Death"); var knocked = systems.transform.Find("KnockOut");
        var knockout = knocked == null ? null : knocked.GetComponent<PlayMakerFSM>();
        var deathLogic = dead == null ? null : dead.GetComponent<PlayMakerFSM>();
        bool deadNow = IsLocallyDead != null ? IsLocallyDead() : deathLogic != null && dead.gameObject.activeInHierarchy && deathLogic.Fsm.Started && !string.IsNullOrEmpty(deathLogic.ActiveStateName);
        return deadNow || knockout != null &&
            LocalAlcoholFix.KnockoutBusy(knockout.ActiveStateName, knocked.gameObject.activeInHierarchy && knockout.enabled && knockout.Fsm.Started);
    }

    internal static float StandingRootY(float ground, float height, float radius, float centreY, float scaleY) =>
        ground + (Math.Max(height * .5f, radius) - centreY) * Math.Abs(scaleY) + .10f;

    Vector3 SafeExitPosition(Cabin cabin)
    {
        if (cabin.Vehicle.Go == null) return entryBeforeSit;
        var vehicle = cabin.Vehicle.Go.transform;
        var head = SeatHead(cabin);
        var local = head;
        local.x += (cabin.Boat ? boardingSide : Mathf.Sign(head.x)) * (cabin.Boat ? 1.05f : ExitSideways);
        EntryProfile(cabin.Vehicle.Go.name, out var outward, out _);
        local.y = EntryCentre(cabin, head, outward).y;
        var position = vehicle.TransformPoint(local) + Vector3.up * .10f;
        float ground = float.NegativeInfinity;
        foreach (var hit in Physics.RaycastAll(position + Vector3.up * 2.5f, Vector3.down, 8, ~(1 << 2)))
        {
            if (hit.collider == null || hit.collider.isTrigger || hit.collider.transform.IsChildOf(vehicle) ||
                hit.collider.transform.IsChildOf(player)) continue;
            // A boat exit may enter the water, but must never snap to a deep lake bed.
            if (cabin.Boat && hit.point.y < position.y - .5f) continue;
            if (hit.point.y > ground) ground = hit.point.y;
        }
        if (!float.IsNegativeInfinity(ground) && seatedController != null)
            position.y = StandingRootY(ground, seatedController.height, seatedController.radius,
                seatedController.center.y, player.lossyScale.y);
        return position;
    }

    void RestorePassengerBody()
    {
        if (seatedController != null) seatedController.enabled = controllerWasEnabled;
        foreach (var flag in seatedControls) if (flag.Control != null) flag.Control.enabled = flag.WasEnabled;
        seatedController = null; seatedControls.Clear(); pendingBodyRestore = false;
    }

    public void Stand()
    {
        ClearPendingSeat(); StandInternal(false); ReleaseSeatClaim();
    }

    void StandInternal(bool forDeath)
    {
        if (seated == null) return;
        trailerMotion.Reset();
        // OnLevelLoaded runs after Unity has destroyed the old scene. A managed
        // Cabin may survive that callback; never call a destroyed PLAYER transform.
        if (player == null)
        {
            if (seat != null) UnityEngine.Object.Destroy(seat.gameObject);
            seat = null; seated = null; seatedController = null; seatedControls.Clear(); pendingBodyRestore = false;
            return;
        }
        bool restore = !forDeath && !NativeOwnsStoppedBody();
        // Keep the body disabled while unparenting and placing it beside the door/bow.
        // Re-enabling a seated root 1.4m below deck used to kick dynamic boats away.
        HoldPassengerBody();
        var position = SafeExitPosition(seated);
        player.SetParent(null, true);
        player.rotation = Quaternion.Euler(0, player.eulerAngles.y, 0);
        player.position = position;
        LastExitWorld = position;
        pendingCabinExit = seated.Trailer ? null : new NativePassengerCabinExit(player,
            seated.Vehicle.Go == null ? null : seated.Vehicle.Go.transform, seated.Trigger, seated.Drive, seated.Area);
        if (restore)
        {
            playerStop.Value = stopWasSet;
            RestorePassengerBody();
        }
        else pendingBodyRestore = true; // Death/sleep own the stop now; restore only after their native release.
        if (seat != null) UnityEngine.Object.Destroy(seat.gameObject);
        seat = null; seated = null;
        CompletePassengerExit();
    }

    void CompletePassengerExit()
    {
        if (pendingCabinExit == null) return;
        bool anotherCabin = false;
        var controller = player == null ? null : player.GetComponent<CharacterController>();
        if (!Seated && player != null && controller != null)
            foreach (var cabin in cabins)
                if (cabin.Area != null && cabin.Area.enabled && cabin.Area.gameObject.activeInHierarchy &&
                    cabin.Trigger != null && cabin.Trigger.enabled && cabin.Trigger.Fsm.Started &&
                    cabin.Trigger.ActiveStateName == InCabinState &&
                    // The completed cabin is already outside; only a different actual
                    // contact can own the native flag now. Shared front/rear profiles
                    // of the same outer trigger are naturally disjoint here too.
                    !NativePassengerCabinExit.Outside(cabin.Area, controller))
                { anotherCabin = true; break; }
        bool busy = pendingBodyRestore || NativeOwnsStoppedBody() || IsLocallyDead?.Invoke() == true ||
            playerStop != null && playerStop.Value;
        bool done = pendingCabinExit.TryComplete(Seated, busy, currentVehicle?.Value, pov?.Value, anotherCabin);
        cabinExitStatus = pendingCabinExit.Status;
        if (done) pendingCabinExit = null;
    }
}

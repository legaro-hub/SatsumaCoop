using System;
using System.Collections.Generic;
using System.IO;
using HutongGames.PlayMaker;
using HutongGames.PlayMaker.Actions;
using MSCCoop.Net;
using MSCLoader;
using UnityEngine;

namespace MSCCoop;

// Only Systems/Death's local-player FSM is intercepted. Native cause selection, ragdoll,
// photograph, obituary screen and needs reset remain native; a coop death never saves,
// deletes a save, changes scene, or stops the other player's world.
sealed class DeathSync
{
    const string DeathPath = "Systems/Death";
    const string DeathName = "Activate Dead Body";
    const string RespawnState = "SATSUMACOOP_LOCAL_RESPAWN";
    const string ResumeEvent = "SATSUMACOOP_LIFE_RESUME";
    const string NativeContinue = "SATSUMACOOP_LIFE_NATIVE";

    sealed class Guard(FsmStateAction original, Func<bool> blocked, Action whenBlocked) : FsmStateAction
    {
        public override void Init(FsmState state) { base.Init(state); original.Init(state); }
        public override void OnEnter()
        {
            if (blocked()) { whenBlocked?.Invoke(); Finish(); }
            else { original.OnEnter(); Finish(); }
        }
    }
    sealed class Barrier(Action enter) : FsmStateAction
    {
        public override void OnEnter() => enter();
    }
    sealed class ActionSet { public FsmState State; public FsmStateAction[] Original; }
    sealed class TransitionFlag { public FsmTransition Transition; public string Target; }
    sealed class TransformFlag
    {
        public Transform Transform, Parent;
        public Vector3 Position, Scale;
        public Quaternion Rotation;
        public bool Active;
    }
    sealed class EnabledFlag { public Behaviour Behaviour; public bool Enabled; }
    sealed class ColliderFlag { public Collider Collider; public bool Enabled; }
    sealed class BodyFlag { public Rigidbody Body; public bool Kinematic, Gravity; }
    sealed class JointFlag
    {
        public GameObject Go; public FixedJoint Joint; public Rigidbody Connected;
        public Vector3 Anchor, ConnectedAnchor; public float Force, Torque; public bool Auto;
    }
    readonly List<ActionSet> actions = new();
    readonly List<TransitionFlag> transitions = new();
    readonly Dictionary<Transform, TransformFlag> neutral = new();
    readonly Dictionary<Transform, TransformFlag> moved = new();
    readonly Dictionary<GameObject, bool> activation = new();
    readonly List<EnabledFlag> behaviours = new();
    readonly List<ColliderFlag> colliders = new();
    readonly List<BodyFlag> bodies = new();
    readonly List<EnabledFlag> walkingBehaviours = new();
    readonly List<ColliderFlag> walkingColliders = new();
    readonly List<JointFlag> joints = new();
    readonly Dictionary<PlayMakerFSM, FsmTransition[]> resetGlobals = new();
    readonly uint[] revisions = new uint[Protocol.MaxPlayers];
    readonly bool[] dead = new bool[Protocol.MaxPlayers];
    Session session;
    PlayMakerFSM deathFsm, setup, simulation;
    FsmState[] nativeStates;
    FsmTransition[] simulationGlobals;
    Transform player, cemetery;
    GameObject walkingPov;
    bool hooked, failed, originalEnabled, pendingRespawn, restoring;
    float originalTimeScale = 1, originalListenerVolume = 1;
    float? originalGameVolume;
    bool originalListenerPause;
    int dangerousCount, savedControllers;
    string audit = "Не проверено";
    public Action<byte, bool, double> RemoteDead { get; set; }
    public Action LocalDeathStarted { get; set; }
    public Action ExitTransport { get; set; }
    public bool LocalDead => session != null && dead[session.LocalSlot];
    public bool IsDead(byte actor) => session != null && actor < dead.Length && dead[actor];
    public bool CanRespawn => LocalDead && hooked && deathFsm != null && deathFsm.ActiveStateName == "State 2";
    public string GuardAudit => audit;
    public int Deaths { get; private set; }
    public int Respawns { get; private set; }
    public int Rejected { get; private set; }
    public string DebugStatus => "Смерть: защита=" + hooked + "; ошибка=" + failed + "; умер=" + LocalDead +
        "; можно встать=" + CanRespawn + "; смертей=" + Deaths + "; возрождений=" + Respawns +
        "; отклонено=" + Rejected + "; нативное состояние=" + (deathFsm == null ? "—" : deathFsm.ActiveStateName) +
        "; кладбище=" + (cemetery == null ? "не найдено" : Path(cemetery)) + "; контроллеров сохранено=" + savedControllers;
    bool Protected => session != null && Application.loadedLevelName == "GAME";
    bool Active => Protected && session.State == SessionState.Connected && hooked;

    public void Attach(Session value)
    {
        Detach(); session = value;
        session.MessageReceived += OnMessage;
        session.PlayerLeft += OnPlayerLeft;
        Array.Clear(revisions, 0, revisions.Length); Array.Clear(dead, 0, dead.Length);
        Deaths = Respawns = Rejected = 0;
    }
    public void Detach()
    {
        if (session != null)
        {
            session.MessageReceived -= OnMessage; session.PlayerLeft -= OnPlayerLeft;
            if (LocalDead && hooked && player != null && cemetery != null) RestorePlayer(false);
        }
        RestoreHooks(); session = null;
        Array.Clear(dead, 0, dead.Length); Array.Clear(revisions, 0, revisions.Length);
    }
    public void OnLevelLoaded()
    {
        RestoreHooks(); deathFsm = setup = simulation = null; player = cemetery = null; walkingPov = null;
        neutral.Clear(); moved.Clear(); activation.Clear(); behaviours.Clear(); colliders.Clear(); bodies.Clear(); joints.Clear();
        walkingBehaviours.Clear(); walkingColliders.Clear();
        Array.Clear(dead, 0, dead.Length); Array.Clear(revisions, 0, revisions.Length);
    }
    public void OnGameReady()
    {
        if (session == null || Application.loadedLevelName != "GAME") return;
        foreach (PlayMakerFSM fsm in Resources.FindObjectsOfTypeAll(typeof(PlayMakerFSM)))
        {
            if (fsm == null || fsm.gameObject.hideFlags != HideFlags.None) continue;
            var path = Path(fsm.transform);
            if (path == DeathPath && fsm.FsmName == DeathName) deathFsm = fsm;
            if (path == "Systems/Setup Game" && fsm.FsmName == "WaitPlayer") setup = fsm;
            if (path == "Database/PlayerDatabase" && fsm.FsmName == "Simulation") simulation = fsm;
        }
        if (deathFsm == null) { Fail("Не найдена штатная логика смерти игрока."); return; }
        originalEnabled = deathFsm.enabled;
        deathFsm.enabled = false; // Fail closed until every destructive branch is guarded.
        try
        {
            if (!deathFsm.Fsm.Initialized) deathFsm.Fsm.Init(deathFsm);
            if (setup == null || simulation == null) throw new InvalidOperationException("Не найдены нативные точки возрождения/симуляции.");
            cemetery = setup.FsmVariables.FindFsmGameObject("DeathSpawn")?.Value?.transform;
            player = setup.FsmVariables.FindFsmGameObject("Player")?.Value?.transform;
            if (player == null || cemetery == null) throw new InvalidOperationException("Не найдены игрок или родная точка кладбища.");
            walkingPov = PlayMakerGlobals.Instance.Variables.FindFsmGameObject("POV")?.Value;
            foreach (var t in player.GetComponentsInChildren<Transform>(true)) neutral[t] = Capture(t);
            walkingBehaviours.Clear(); walkingColliders.Clear();
            foreach (var behaviour in player.GetComponents<Behaviour>())
                if (behaviour.GetType().Name == "FPSInputController" || behaviour.GetType().Name == "CharacterMotor")
                    walkingBehaviours.Add(new EnabledFlag { Behaviour = behaviour, Enabled = behaviour.enabled });
            var walkingController = player.GetComponent<CharacterController>();
            if (walkingController != null) walkingColliders.Add(new ColliderFlag { Collider = walkingController, Enabled = walkingController.enabled });
            Require("Permadeath 2"); Require("Permadeath"); Require("State 3"); Require("State 2"); Require("Mute audio");
            Require("Delete saves"); Require("Delete saves 2"); Require("Save all"); Require("Load menu"); Require("Load menu 2");
            if (simulation.GetState("Safe clamp") == null) throw new InvalidOperationException("Не найдена нативная симуляция Safe clamp.");
            InstallGuards();
            hooked = true; failed = false;
            deathFsm.enabled = originalEnabled;
            ModConsole.Print("Кооператив: смерть игрока защищена. Enter на штатном экране возвращает только умершего на кладбище.");
        }
        catch (Exception e) { Fail(e.Message); }
    }
    void Require(string state)
    {
        if (deathFsm.GetState(state) == null) throw new InvalidOperationException("Неизвестный профиль смерти: " + state);
    }
    void Fail(string reason)
    {
        failed = true; hooked = false;
        if (deathFsm != null) deathFsm.enabled = false;
        audit = "Защита не установлена; смерть отключена до выхода из кооператива: " + reason;
        ModConsole.Error("Кооператив: " + audit);
    }
    void InstallGuards()
    {
        nativeStates = deathFsm.FsmStates;
        var auditLines = new List<string>();
        int deletes = 0, loads = 0, controllers = 0, saves = 0, perma = 0;
        foreach (var state in nativeStates)
        {
            var original = state.Actions;
            if (original == null) throw new InvalidOperationException("Не загружены действия: " + state.Name);
            var changed = (FsmStateAction[])original.Clone();
            actions.Add(new ActionSet { State = state, Original = original });
            for (int i = 0; i < changed.Length; i++)
            {
                var action = changed[i]; if (action == null) continue;
                string type = action.GetType().Name;
                Func<bool> block = null; Action onBlock = null;
                if (action is BoolTest && (state.Name == "Permadeath 2" || state.Name == "Permadeath"))
                {
                    perma++; block = () => Protected; bool first = state.Name == "Permadeath 2";
                    onBlock = () => { if (first) BeginDeath(); deathFsm.SendEvent("SAVE"); };
                }
                else if (type == "Delete" || type == "LoadLevel" || type == "ApplicationQuit" || type == "SetTimeScale" ||
                    type == "SetAudioListenerVolume" || type == "AudioListenerPause" || type == "MasterAudioGroupMute" ||
                    state.Name == "Save all" && action is SendEvent || state.Name == "Mute audio" && action is SetIsKinematic)
                {
                    if (type == "Delete") deletes++;
                    if (type == "LoadLevel") loads++;
                    if (state.Name == "Save all" && action is SendEvent) saves++;
                    dangerousCount++; auditLines.Add(state.Name + "/" + i + ": " + type + " → блокировано в кооперативе");
                    block = () => Protected;
                }
                else if (action is DestroyComponent destroy && destroy.component != null &&
                    (destroy.component.Value == "FPSInputController" || destroy.component.Value == "CharacterMotor" || destroy.component.Value == "CharacterController"))
                {
                    controllers++; block = () => Protected;
                    onBlock = () => PreserveController(destroy);
                }
                if (block != null)
                {
                    var wrapper = new Guard(action, block, onBlock) { Enabled = action.Enabled };
                    wrapper.Init(state); changed[i] = wrapper;
                }
            }
            state.Actions = changed;
        }
        if (deletes != 4 || loads != 2 || controllers != 3 || saves != 1 || perma != 2)
            throw new InvalidOperationException("Профиль смерти не совпадает: Delete=" + deletes + ", Load=" + loads + ", контроллеров=" + controllers + ", Save=" + saves + ", Perma=" + perma);
        var respawn = new FsmState(deathFsm.Fsm) { Name = RespawnState };
        var enter = new Barrier(() => { if (Protected) pendingRespawn = true; else deathFsm.SendEvent(NativeContinue); }) { Enabled = true };
        enter.Init(respawn); respawn.Actions = new FsmStateAction[] { enter };
        respawn.Transitions = new[] { new FsmTransition { FsmEvent = FsmEvent.GetFsmEvent(NativeContinue), ToState = "Icon" } };
        var states = new List<FsmState>(nativeStates) { respawn }; deathFsm.Fsm.States = states.ToArray();
        foreach (var t in deathFsm.GetState("Mute audio").Transitions)
            if (t.ToState == "Icon") { transitions.Add(new TransitionFlag { Transition = t, Target = t.ToState }); t.ToState = RespawnState; }
        if (transitions.Count != 1) throw new InvalidOperationException("Не найдено завершение штатного экрана смерти.");
        simulationGlobals = (FsmTransition[])simulation.Fsm.GlobalTransitions.Clone();
        simulation.AddSharedGlobalTransition(ResumeEvent, "Safe clamp");
        audit = "Только " + DeathPath + "#" + DeathName + "; Delete=4; LoadLevel=2; Saveall=1; preservedControllers=3; permaRoutes=2\n" + string.Join("\n", auditLines.ToArray());
    }
    void PreserveController(DestroyComponent action)
    {
        var go = deathFsm.Fsm.GetOwnerDefaultTarget(action.gameObject);
        if (go == null) return;
        var component = go.GetComponent(action.component.Value);
        if (component is Behaviour behaviour) { behaviours.Add(new EnabledFlag { Behaviour = behaviour, Enabled = behaviour.enabled }); behaviour.enabled = false; }
        else if (component is Collider collider) { colliders.Add(new ColliderFlag { Collider = collider, Enabled = collider.enabled }); collider.enabled = false; }
        savedControllers++;
    }
    void BeginDeath()
    {
        if (restoring || !Protected || LocalDead) return;
        try { ExitTransport?.Invoke(); LocalDeathStarted?.Invoke(); }
        catch (Exception e) { ModConsole.Warning("Кооператив: освобождение управления при смерти: " + e.Message); }
        moved.Clear(); activation.Clear(); behaviours.Clear(); colliders.Clear(); bodies.Clear(); joints.Clear();
        savedControllers = 0; pendingRespawn = false;
        originalTimeScale = Time.timeScale; originalListenerVolume = AudioListener.volume; originalListenerPause = AudioListener.pause;
        var gameVolume = PlayMakerGlobals.Instance.Variables.FindFsmFloat("GameVolume");
        originalGameVolume = gameVolume != null && !float.IsNaN(gameVolume.Value) && !float.IsInfinity(gameVolume.Value) ? (float?)gameVolume.Value : null;
        foreach (var state in nativeStates)
            foreach (var action in FindOriginalActions(state))
            {
                if (action is SetParent parent) SaveMoved(deathFsm.Fsm.GetOwnerDefaultTarget(parent.gameObject));
                if (action is ActivateGameObject activate)
                {
                    var go = deathFsm.Fsm.GetOwnerDefaultTarget(activate.gameObject);
                    if (go != null) foreach (var t in activate.recursive.Value ? go.GetComponentsInChildren<Transform>(true) : new[] { go.transform })
                        if (!activation.ContainsKey(t.gameObject)) activation[t.gameObject] = t.gameObject.activeSelf;
                }
                if (action is DestroyComponent destroy && destroy.component.Value == "FixedJoint")
                {
                    var go = deathFsm.Fsm.GetOwnerDefaultTarget(destroy.gameObject);
                    if (go == null) continue;
                    foreach (var t in go.GetComponentsInChildren<Transform>(true)) SaveMoved(t.gameObject);
                    foreach (var body in go.GetComponentsInChildren<Rigidbody>(true))
                        if (!bodies.Exists(flag => flag.Body == body)) bodies.Add(new BodyFlag { Body = body, Kinematic = body.isKinematic, Gravity = body.useGravity });
                    var joint = go.GetComponent<FixedJoint>();
                    if (joint == null || joints.Exists(j => j.Joint == joint)) continue;
                    joints.Add(new JointFlag { Go = go, Joint = joint, Connected = joint.connectedBody, Anchor = joint.anchor,
                        ConnectedAnchor = joint.connectedAnchor, Auto = joint.autoConfigureConnectedAnchor, Force = joint.breakForce, Torque = joint.breakTorque });

                }
            }
        SaveMoved(player.gameObject);
        Publish(true); Deaths++;
    }
    IEnumerable<FsmStateAction> FindOriginalActions(FsmState state)
    {
        foreach (var set in actions) if (set.State == state) return set.Original;
        return state.Actions;
    }
    void SaveMoved(GameObject go)
    {
        if (go == null || moved.ContainsKey(go.transform)) return;
        moved[go.transform] = neutral.TryGetValue(go.transform, out var baseline) ? baseline : Capture(go.transform);
    }
    static TransformFlag Capture(Transform t) => new() { Transform = t, Parent = t.parent, Position = t.localPosition,
        Rotation = t.localRotation, Scale = t.localScale, Active = t.gameObject.activeSelf };
    public void Update()
    {
        if (!Active) return;
        if (LocalDead)
        {
            // Death has no right to pause the host world or the network runner.
            if (Time.timeScale == 0) Time.timeScale = originalTimeScale > 0 ? originalTimeScale : 1;
            if (AudioListener.pause && !originalListenerPause) AudioListener.pause = false;
        }
        if (pendingRespawn) { pendingRespawn = false; RestorePlayer(true); }
    }
    public bool Respawn()
    {
        if (!Active || !CanRespawn) return false;
        deathFsm.SendEvent("FINISHED"); return true;
    }
    void RestorePlayer(bool announce)
    {
        if (restoring || player == null || cemetery == null) return;
        restoring = true;
        try
        {
            deathFsm.Fsm.Stop(); deathFsm.gameObject.SetActive(false);
            foreach (var pair in activation) if (pair.Key != null && pair.Key != deathFsm.gameObject) pair.Key.SetActive(false);
            foreach (var flag in moved.Values)
            {
                if (flag.Transform == null || flag.Transform == player) continue;
                flag.Transform.parent = flag.Parent;
                flag.Transform.localPosition = flag.Position; flag.Transform.localRotation = flag.Rotation; flag.Transform.localScale = flag.Scale;
            }
            foreach (var flag in joints)
            {
                if (flag.Go == null) continue;
                var joint = flag.Joint != null ? flag.Joint : flag.Go.AddComponent<FixedJoint>();
                joint.autoConfigureConnectedAnchor = false; joint.connectedBody = flag.Connected; joint.anchor = flag.Anchor;
                joint.autoConfigureConnectedAnchor = flag.Auto; joint.connectedAnchor = flag.ConnectedAnchor;
                joint.breakForce = flag.Force; joint.breakTorque = flag.Torque;
            }
            foreach (var flag in bodies) if (flag.Body != null)
            {
                flag.Body.velocity = Vector3.zero; flag.Body.angularVelocity = Vector3.zero;
                flag.Body.isKinematic = flag.Kinematic; flag.Body.useGravity = flag.Gravity;
            }
            var globals = PlayMakerGlobals.Instance.Variables;
            foreach (var name in new[] { "PlayerSeated", "PlayerStop", "PlayerInMenu", "PlayerComputer", "PlayerInWater", "PlayerSleeping", "PlayerHelmet" })
            { var value = globals.FindFsmBool(name); if (value != null) value.Value = false; }
            var vehicle = globals.FindFsmString("PlayerCurrentVehicle"); if (vehicle != null) vehicle.Value = "";
            var pov = globals.FindFsmGameObject("POV"); if (pov != null && walkingPov != null) pov.Value = walkingPov;
            foreach (var value in deathFsm.FsmVariables.BoolVariables) value.Value = false;
            var wasDead = setup.FsmVariables.FindFsmBool("PlayerDead"); if (wasDead != null) wasDead.Value = false;
            player.parent = null; player.position = cemetery.position; player.rotation = cemetery.rotation; player.localScale = Vector3.one;
            foreach (var pair in activation) if (pair.Key != null && pair.Key != deathFsm.gameObject) pair.Key.SetActive(pair.Value);
            player.gameObject.SetActive(true);
            if (walkingPov != null) walkingPov.SetActive(true);
            foreach (var flag in behaviours) if (flag.Behaviour != null) flag.Behaviour.enabled = flag.Enabled;
            foreach (var flag in colliders) if (flag.Collider != null) flag.Collider.enabled = flag.Enabled;
            // A death while driving can preserve a disabled walking controller.
            // Return to the neutral walking state, never the transient seated flags.
            foreach (var flag in walkingBehaviours) if (flag.Behaviour != null) flag.Behaviour.enabled = flag.Enabled;
            foreach (var flag in walkingColliders) if (flag.Collider != null) flag.Collider.enabled = flag.Enabled;
            foreach (var behaviour in player.GetComponentsInChildren<Behaviour>(true))
                if (behaviour != null && behaviour.GetType().Name == "ScreenOverlay") behaviour.enabled = false;
            ResetMotorMotion();
            ResetNativePlayerStates();
            Time.timeScale = originalTimeScale > 0 ? originalTimeScale : 1;
            AudioListener.volume = originalListenerVolume; AudioListener.pause = originalListenerPause;
            var volume = globals.FindFsmFloat("GameVolume"); if (volume != null && originalGameVolume.HasValue) volume.Value = originalGameVolume.Value;
            Cursor.lockState = CursorLockMode.Locked; Cursor.visible = false;
            if (announce) { Publish(false); Respawns++; }
            else if (session != null) dead[session.LocalSlot] = false;
            ModConsole.Print("Кооператив: игрок восстановлен на кладбище. Мир продолжает работать.");
        }
        catch (Exception e)
        {
            failed = true; ModConsole.Error("Кооператив: не удалось восстановить игрока: " + e.Message);
        }
        finally { restoring = false; }
    }
    void ResetMotorMotion()
    {
        // Installed Assembly-UnityScript metadata: SetVelocity resets grounded and both
        // movement velocity fields. Forget a moving vehicle platform before walking again.
        var motor = player.GetComponent("CharacterMotor");
        if (motor == null) return;
        var type = motor.GetType();
        type.GetMethod("SetVelocity", new[] { typeof(Vector3) })?.Invoke(motor, new object[] { Vector3.zero });
        type.GetField("inputMoveDirection")?.SetValue(motor, Vector3.zero);
        type.GetField("inputJump")?.SetValue(motor, false);
        var platform = type.GetField("movingPlatform")?.GetValue(motor);
        if (platform != null)
        {
            var pt = platform.GetType();
            pt.GetField("activePlatform")?.SetValue(platform, null);
            pt.GetField("hitPlatform")?.SetValue(platform, null);
            pt.GetField("platformVelocity")?.SetValue(platform, Vector3.zero);
            pt.GetField("newPlatform")?.SetValue(platform, false);
        }
    }
    void ResetNativePlayerStates()
    {
        // These terminal native fatal states expect a scene reload in single player.
        foreach (var fsm in player.GetComponentsInChildren<PlayMakerFSM>(true))
        {
            if (fsm == null || !fsm.Fsm.Started) continue;
            string target = null, path = Path(fsm.transform);
            if (path == "PLAYER" && fsm.FsmName == "Swim") target = "Walk";
            if (path == "PLAYER" && fsm.FsmName == "Crouch") { var flag = fsm.FsmVariables.FindFsmBool("PlayerInCar"); if (flag != null) flag.Value = false; target = "Wait key"; }
            if (path == "PLAYER/Swimming" && fsm.FsmName == "Depth") target = "State 1";
            if (path == "PLAYER/Pivot/AnimPivot/Camera/FPSCamera/FPSCamera" && fsm.FsmName == "Death") target = "State 2";
            if (path == "PLAYER/Pivot/AnimPivot/Camera/FPSCamera/FPSCamera" && fsm.FsmName == "Blindness") target = "State 3";
            if (path == "PLAYER/Pivot/AnimPivot/Camera/FPSCamera/FPSCamera/DeathBee" && fsm.FsmName == "Die") target = "State 1";
            if (target != null)
            {
                if (!resetGlobals.ContainsKey(fsm))
                {
                    resetGlobals[fsm] = (FsmTransition[])fsm.Fsm.GlobalTransitions.Clone();
                    fsm.AddSharedGlobalTransition(ResumeEvent, target);
                }
                fsm.SendEvent(ResumeEvent);
            }
        }
        if (simulation != null && simulation.Fsm.Started) simulation.SendEvent(ResumeEvent);
    }
    void Publish(bool value)
    {
        if (session == null) return;
        byte slot = session.LocalSlot; dead[slot] = value; revisions[slot]++; if (revisions[slot] == 0) revisions[slot]++;
        uint timeMs = (uint)(long)(session.HostTime * 1000); double eventTime = timeMs / 1000.0;
        RemoteDead?.Invoke(slot, value, eventTime);
        var w = session.BeginMessage(MessageType.PlayerLife); Write(w, slot, revisions[slot], value, timeMs);
        if (session.IsHost) session.Broadcast(Channel.Control); else session.Send(session.HostConnection, Channel.Control);
    }
    static void Write(BitWriter w, byte slot, uint revision, bool value, uint timeMs) { w.WriteByte(slot); w.WriteUInt(revision); w.WriteBool(value); w.WriteUInt(timeMs); }
    void OnMessage(Connection from, MessageType type, BitReader r)
    {
        if (type != MessageType.PlayerLife || !Active || from == null || !from.Established) return;
        byte slot = r.ReadByte(); uint revision = r.ReadUInt(); bool value = r.ReadBool(); uint timeMs = r.ReadUInt(); double eventTime = timeMs / 1000.0;
        if (r.Overflow || r.RemainingBits > 7 || slot >= Protocol.MaxPlayers || slot == session.LocalSlot || revision == 0 || Math.Abs(eventTime - session.HostTime) > 5 ||
            session.IsHost && from.Slot != slot || !session.IsHost && from != session.HostConnection ||
            revisions[slot] != 0 && unchecked((int)(revision - revisions[slot])) <= 0) { Rejected++; return; }
        revisions[slot] = revision; dead[slot] = value; RemoteDead?.Invoke(slot, value, eventTime);
        if (session.IsHost) { Write(session.BeginMessage(MessageType.PlayerLife), slot, revision, value, timeMs); session.Broadcast(Channel.Control, from); }
    }
    void OnPlayerLeft(PlayerInfo playerInfo)
    {
        if (playerInfo.Slot >= dead.Length) return;
        dead[playerInfo.Slot] = false; revisions[playerInfo.Slot] = 0; RemoteDead?.Invoke(playerInfo.Slot, false, session == null ? 0 : session.HostTime);
    }
    void RestoreHooks()
    {
        if (deathFsm != null)
        {
            foreach (var set in actions) if (set.State != null) set.State.Actions = set.Original;
            foreach (var flag in transitions) flag.Transition.ToState = flag.Target;
            if (nativeStates != null) deathFsm.Fsm.States = nativeStates;
            deathFsm.enabled = failed && deathFsm.gameObject.activeInHierarchy ? false : originalEnabled;
        }
        if (simulation != null && simulationGlobals != null) simulation.Fsm.GlobalTransitions = simulationGlobals;
        foreach (var pair in resetGlobals) if (pair.Key != null) pair.Key.Fsm.GlobalTransitions = pair.Value;
        resetGlobals.Clear();
        actions.Clear(); transitions.Clear(); nativeStates = null; simulationGlobals = null;
        hooked = failed = pendingRespawn = false; dangerousCount = 0;
    }
    public void Dump(TextWriter writer)
    {
        writer.WriteLine(DebugStatus); writer.WriteLine(GuardAudit);
        for (byte i = 0; i < dead.Length; i++) writer.WriteLine("L\t" + i + "\t" + dead[i] + "\t" + revisions[i]);
        writer.WriteLine("W\ttimeScale=" + Time.timeScale + "\tlistenerVolume=" + AudioListener.volume + "\tlistenerPause=" + AudioListener.pause);
        if (player != null)
        {
            writer.WriteLine("P\t" + Path(player) + "\tposition=" + player.position + "\trotation=" + player.rotation +
                "\tactive=" + player.gameObject.activeInHierarchy + "\tparent=" + (player.parent == null ? "—" : Path(player.parent)));
            foreach (var name in new[] { "FPSInputController", "CharacterMotor", "CharacterController" })
            {
                var component = player.GetComponent(name);
                var enabled = component is Behaviour b ? b.enabled.ToString() : component is Collider c ? c.enabled.ToString() : "—";
                writer.WriteLine("C\t" + name + "\tpresent=" + (component != null) + "\tenabled=" + enabled);
                if (component != null && name == "CharacterMotor")
                {
                    var type = component.GetType();
                    writer.WriteLine("M\tinput=" + type.GetField("inputMoveDirection")?.GetValue(component) +
                        "\tjump=" + type.GetField("inputJump")?.GetValue(component) + "\tgrounded=" + type.GetField("grounded")?.GetValue(component));
                }
            }
        }
        if (cemetery != null) writer.WriteLine("S\t" + Path(cemetery) + "\tposition=" + cemetery.position + "\trotation=" + cemetery.rotation + "\tactive=" + cemetery.gameObject.activeInHierarchy);
        var globals = PlayMakerGlobals.Instance.Variables;
        writer.WriteLine("G\tstop=" + globals.FindFsmBool("PlayerStop")?.Value + "\tseated=" + globals.FindFsmBool("PlayerSeated")?.Value +
            "\tmenu=" + globals.FindFsmBool("PlayerInMenu")?.Value + "\tvehicle=" + globals.FindFsmString("PlayerCurrentVehicle")?.Value +
            "\tpov=" + (globals.FindFsmGameObject("POV")?.Value == null ? "—" : Path(globals.FindFsmGameObject("POV").Value.transform)) +
            "\tsavedDead=" + setup?.FsmVariables.FindFsmBool("PlayerDead")?.Value);

    }
    static string Path(Transform t) => t.parent == null ? t.name : Path(t.parent) + "/" + t.name;
}

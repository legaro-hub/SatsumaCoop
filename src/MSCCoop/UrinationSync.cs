using System;
using HutongGames.PlayMaker;
using MSCCoop.Net;
using MSCLoader;
using UnityEngine;
namespace MSCCoop;

// Native first-person state is sampled read-only. Only compact source parameters
// travel over the network. Only other actors get a bounded visual replica;
// there are no surface/collection mechanics and local native output is unchanged.
#pragma warning disable 618 // The installed Unity 5 game uses its legacy emitter.
sealed class UrinationSync(PlayerSync players)
{
    readonly UrinationState[] states = new UrinationState[Protocol.MaxPlayers];
    readonly uint[] received = new uint[Protocol.MaxPlayers]; readonly double[] receivedAt = new double[Protocol.MaxPlayers];
    readonly UrineSurfaceFlow[] flows = new UrineSurfaceFlow[Protocol.MaxPlayers];
    Session session; PlayMakerFSM logic; FsmGameObject fluid, nativeSound; FsmFloat urine; FsmBool inMenu;
    ParticleEmitter emitter; ParticleAnimator animator; AudioSource sourceSound;
    bool ready, menu; uint sequence, seed; byte lastMode; double sendAt, nativeRetryAt;
    public int Sent { get; private set; }
    public int Applied { get; private set; }
    public int Rejected { get; private set; }
    public string DebugStatus
    {
        get { string result = "Струя: передано=" + Sent + "; принято=" + Applied + "; отклонено=" + Rejected + "; emitter=" + emitter?.name + "; native=" + logic?.ActiveStateName + "; emit=" + (emitter != null && emitter.emit) + "; emission=" + (emitter == null ? 0 : emitter.maxEmission) + "; localVelocity=" + (emitter == null ? Vector3.zero : emitter.localVelocity) + "; worldVelocity=" + (emitter == null ? Vector3.zero : emitter.worldVelocity) + "; force=" + (animator == null ? Vector3.zero : animator.force); for (int i = 0; i < flows.Length; i++) if (flows[i] != null) result += "\n" + i + ": " + flows[i].DebugStatus; return result; }
    }
    bool Active => ready && session != null && session.State == SessionState.Connected;
    static uint Next(ref uint value) { value++; if (value == 0) value++; return value; }
    public void Attach(Session value)
    { Detach(); session = value; session.MessageReceived += Receive; session.PlayerLeft += Left; Sent = Applied = Rejected = 0; }
    public void Detach()
    {
        if (session != null) { session.MessageReceived -= Receive; session.PlayerLeft -= Left; }
        Cleanup(); session = null;
    }
    public void OnLevelLoaded() => Cleanup();
    void ClearFlows()
    {
        for (byte i = 0; i < flows.Length; i++) { flows[i]?.Destroy(); flows[i] = null; players.SetUrinationVisual(i, false, Vector3.zero); }
    }
    void Cleanup()
    {
        ClearFlows(); Array.Clear(states, 0, states.Length); Array.Clear(received, 0, received.Length); Array.Clear(receivedAt, 0, receivedAt.Length);
        ready = menu = false; logic = null; fluid = nativeSound = null; urine = null; inMenu = null; emitter = null; animator = null; sourceSound = null;
        sequence = seed = 0; lastMode = 0; sendAt = nativeRetryAt = 0;
    }
    public void OnGameReady()
    {
        if (session == null) return;
        var player = GameObject.Find("PLAYER"); var piss = player == null ? null : player.transform.Find("Pivot/AnimPivot/Camera/FPSCamera/Piss");
        logic = piss == null ? null : piss.gameObject.GetPlayMaker("Logic");
        fluid = logic?.FsmVariables.FindFsmGameObject("Fluid"); nativeSound = logic?.FsmVariables.FindFsmGameObject("Sound");
        var nativeFluid = fluid?.Value == null ? null : fluid.Value.transform.Find("Fluid");
        emitter = nativeFluid == null ? null : nativeFluid.GetComponent<ParticleEmitter>(); animator = emitter == null ? null : emitter.GetComponent<ParticleAnimator>();
        sourceSound = nativeSound?.Value == null ? null : nativeSound.Value.GetComponent<AudioSource>();
        var globals = PlayMakerGlobals.Instance.Variables; urine = globals.FindFsmFloat("PlayerUrine"); inMenu = globals.FindFsmBool("PlayerInMenu"); ready = true;
    }
    UrinationState Sample()
    {
        if (logic == null || emitter == null || urine == null || !players.TryGetUrinationPose(session.LocalSlot, out var feet, out var facing)) return default(UrinationState);
        byte mode = UrinationState.NativeMode(logic.ActiveStateName, fluid?.Value != null && fluid.Value.activeInHierarchy && emitter.gameObject.activeInHierarchy,
            emitter.emit && emitter.enabled, urine.Value, emitter.maxEmission, inMenu != null && inMenu.Value);
        if (mode == 0) return default(UrinationState);
        if (lastMode == 0 || seed == 0) { seed = Fnv.Hash32("urine:" + session.LocalSlot + ":" + session.Now.ToString("R", System.Globalization.CultureInfo.InvariantCulture)); if (seed == 0) seed = 1; }
        var inverse = Quaternion.Inverse(facing);
        var speed = emitter.worldVelocity + emitter.transform.TransformDirection(emitter.localVelocity);
        var acceleration = animator == null ? Physics.gravity : animator.force;
        var result = new UrinationState { Mode = mode, Seed = seed, Origin = ToNet(inverse * (emitter.transform.position - feet)), Velocity = ToNet(inverse * speed), Gravity = ToNet(inverse * acceleration),
            Emission = Mathf.Clamp(emitter.maxEmission, .001f, 4096), Size = Mathf.Clamp(emitter.maxSize, .001f, .1f), Life = Mathf.Clamp(emitter.maxEnergy, .05f, 3),
            Sound = nativeSound?.Value != null && nativeSound.Value.activeInHierarchy && sourceSound != null && sourceSound.isPlaying };
        return result.Valid ? result : default(UrinationState);
    }
    void Send(UrinationWire.Packet packet, Channel channel, Connection except = null)
    {
        var writer = session.BeginMessage(UrinationWire.Message); UrinationWire.Write(writer, packet);
        if (writer.Overflow) { Rejected++; return; }
        if (session.IsHost) session.Broadcast(channel, except); else session.Send(session.HostConnection, channel); Sent++;
    }
    public void LateUpdate(float deltaTime)
    {
        if (!Active) return;
        if (emitter == null && session.Now >= nativeRetryAt) { nativeRetryAt = session.Now + .5; OnGameReady(); }
        bool nowMenu = inMenu != null && inMenu.Value;
        if (nowMenu && !menu) ClearFlows(); menu = nowMenu;
        var local = Sample(); byte actor = session.LocalSlot; states[actor] = local; receivedAt[actor] = session.Now;
        bool changedMode = local.Mode != lastMode;
        if (changedMode || local.Mode != 0 && session.Now >= sendAt)
        {
            sendAt = session.Now + .1; Send(new UrinationWire.Packet { Actor = actor, Sequence = Next(ref sequence), Value = local }, changedMode ? Channel.Control : Channel.State);
        }
        lastMode = local.Mode;
        if (nowMenu) return;
        for (byte i = 0; i < flows.Length; i++)
        {
            var value = states[i]; bool pose = players.TryGetUrinationPose(i, out var feet, out var facing);
            if (!pose || i != actor && session.Now - receivedAt[i] > .75) value = default(UrinationState);
            // First-person fluid, renderer and sound remain entirely native.
            if (i == actor) { players.SetUrinationVisual(i, value.Mode != 0, feet + facing * ToUnity(value.Origin)); continue; }
            if (flows[i] == null && value.Mode != 0) flows[i] = new UrineSurfaceFlow(i, sourceSound == null ? null : sourceSound.clip);
            var flow = flows[i]; if (flow == null) continue;
            if (value.Mode == 0) flow.Stop(); else flow.Set(value, feet, facing);
            flow.Update(deltaTime); players.SetUrinationVisual(i, value.Mode != 0, flow.Origin);
        }
    }
    void Receive(Connection from, MessageType type, BitReader reader)
    {
        if (type != UrinationWire.Message || !Active) return;
        if (!UrinationWire.Read(reader, out var packet)) { Rejected++; return; }
        bool relay = !session.IsHost && from == session.HostConnection;
        bool connected = from != null && from.Established && packet.Actor < session.Players.Length && session.Players[packet.Actor] != null;
        bool alive = players.TryGetWorldPose(packet.Actor, out _, out _, out var seated) && !seated;
        if (!session.IsHost && !relay || !UrinationWire.Accept(from == null ? Ownership.NoOwner : from.Slot, relay, packet.Actor, packet.Sequence, received[packet.Actor], connected, alive, packet.Value)) { Rejected++; return; }
        received[packet.Actor] = packet.Sequence; receivedAt[packet.Actor] = session.Now; states[packet.Actor] = packet.Value; Applied++;
        if (session.IsHost) Send(packet, packet.Value.Mode == 0 ? Channel.Control : Channel.State, from);
    }
    void Left(PlayerInfo player)
    {
        byte at = player.Slot; if (at >= flows.Length) return; flows[at]?.Destroy(); flows[at] = null; states[at] = default(UrinationState); received[at] = 0; receivedAt[at] = 0;
        players.SetUrinationVisual(at, false, Vector3.zero);
    }
    static Vec3 ToNet(Vector3 v) => new Vec3(v.x, v.y, v.z);
    static Vector3 ToUnity(Vec3 v) => new Vector3(v.X, v.Y, v.Z);
}
#pragma warning restore 618

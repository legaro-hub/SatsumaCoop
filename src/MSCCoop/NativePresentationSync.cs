using System;
using System.Collections.Generic;
using System.IO;
using HutongGames.PlayMaker;
using HutongGames.PlayMaker.Actions;
using MSCCoop.Net;
using MSCLoader;
using UnityEngine;

namespace MSCCoop;

// Exact native pike appearance and actor-only drink presentation. The host chooses
// cooking/spoil states; native personal eating/drinking effects remain on their actor.
sealed class NativePresentationSync(ObjectRegistry registry)
{
    const MessageType Wire = (MessageType)129;
    const byte Version = 1, FishSnapshot = 0, DrinkIntent = 1, DrinkState = 2;
    const int MaxFishBatch = 32, MaxDeferred = 256;
    static readonly string[] FishStates = { "", "Bad", "Grilled", "Done 2" };
    sealed class Fish
    {
        public NetObject Object; public PlayMakerFSM Use; public FsmInt Type;
        public Material[] Raw; public Renderer Renderer; public uint Revision = 1, Received; public int Last = -1;
    }
    sealed class Flag { public PlayMakerFSM Fsm; public FsmState State; public FsmStateAction Action; public bool Enabled, CurrentAtBind; public float EntryTime, ResumeTime; public ActiveActionPause Pause; }
    sealed class Drink { public uint Revision = 1, Sequence; public byte Kind; public double Until; }
    internal struct FishValue { public uint Id, Revision; public byte Type; }
    internal struct DrinkValue { public uint Epoch, Sequence; public byte Actor, Kind; }
    readonly Dictionary<uint, Fish> fish = new();
    readonly Dictionary<uint, FishValue> deferred = new();
    readonly List<uint> remove = new();
    readonly List<Flag> flags = new();
    readonly HashSet<FsmStateAction> paused = new();
    readonly Dictionary<Connection, uint> drinkSequences = new();
    readonly Dictionary<Connection, double> drinkTimes = new();
    readonly Drink[] drinks = { new(), new(), new() };
    readonly RemoteDrinkVisual visuals = new();
    Session session; PlayMakerFSM localDrink; FsmBool localDrinking;
    GameObject beer, shot, coffee, granny, homeCoffee;
    bool ready; uint epoch, epochSerial, receivedEpoch, localSequence; byte lastLocalKind = 255;
    double nextScan, nextFull, nextLocal;
    public Func<ulong, Transform> RemoteHand { get => visuals.RemoteHand; set => visuals.RemoteHand = value; }
    public Func<byte, bool> IsDead { get; set; }
    public int Sent { get; private set; }
    public int Applied { get; private set; }
    public int Rejected { get; private set; }
    public string DebugStatus => "ready=" + ready + "; fish=" + fish.Count + "; sent=" + Sent + "; applied=" + Applied + "; rejected=" + Rejected + "; drinkProps=" + visuals.Count + "; missingHand=" + visuals.MissingHand;
    bool Active => ready && session != null && session.State == SessionState.Connected;
    bool Dead(byte actor) => IsDead != null && IsDead(actor);

    public void Attach(Session value) { Detach(); session = value; if (session != null) { session.MessageReceived += OnMessage; session.PlayerLeft += OnPlayerLeft; } }
    public void Detach() { if (session != null) { session.MessageReceived -= OnMessage; session.PlayerLeft -= OnPlayerLeft; } Release(); session = null; }
    public void OnLevelLoaded() { Release(); }
    void Release()
    {
        ready = false;
        // Restore exact cached running actions as well as future native entries.
        foreach (var flag in flags) { flag.Action.Enabled = flag.Enabled; if (flag.Pause != null) flag.Pause.Restore(); }
        var resume = new List<Flag>();
        foreach (var flag in flags)
        {
            if (!flag.Enabled || flag.Fsm == null || !flag.Fsm.Fsm.Started || flag.Fsm.Fsm.ActiveState != flag.State) continue;
            // Same native entry: its completed one-shot actions must not repeat.
            // A new proxy entry skipped disabled actions and has no OnEnter cache.
            if (flag.CurrentAtBind && flag.State.RealStartTime == flag.EntryTime || flag.State.ActiveActions.Contains(flag.Action)) continue;
            flag.ResumeTime = flag.State.RealStartTime;
            flag.Action.Active = flag.Action.Entered = true; flag.Action.Finished = false;
            flag.State.ActiveActions.Add(flag.Action); resume.Add(flag);
        }
        // All action arrays/caches are restored before the first native callback.
        foreach (var flag in resume)
            if (flag.Fsm != null && flag.Fsm.Fsm.ActiveState == flag.State && flag.State.RealStartTime == flag.ResumeTime)
            { flag.Action.Init(flag.State); flag.Action.OnEnter(); }
        flags.Clear(); paused.Clear(); fish.Clear(); deferred.Clear(); remove.Clear(); drinkSequences.Clear(); drinkTimes.Clear(); visuals.Dispose();
        foreach (var drink in drinks) { drink.Kind = 0; drink.Revision = 1; drink.Sequence = 0; drink.Until = 0; }
        localDrink = null; localDrinking = null; beer = shot = coffee = granny = homeCoffee = null;
        epoch = receivedEpoch = localSequence = 0; lastLocalKind = 255; nextScan = nextFull = nextLocal = 0;
    }
    public void OnGameReady()
    {
        if (session == null) return;
        epochSerial++; if (epochSerial == 0) epochSerial++;
        epoch = session.IsHost ? epochSerial : 0;
        var player = GameObject.Find("PLAYER");
        if (player != null)
        {
            var t = player.transform.Find("Pivot/AnimPivot/Camera/FPSCamera/FPSCamera/Drink");
            if (t != null) localDrink = t.gameObject.GetPlayMaker("Drink");
        }
        if (localDrink != null)
        {
            localDrinking = FsmVariables.GlobalVariables.FindFsmBool("PlayerDrinkOn");
            if (localDrinking == null) localDrinking = localDrink.FsmVariables.FindFsmBool("PlayerDrinkOn");
            beer = Prop("BeerBottle"); shot = Prop("ShotGlass"); coffee = Prop("Coffee"); granny = Prop("CoffeeGranny"); homeCoffee = Prop("HandCoffeeHome");
        }
        ready = true; Scan();
    }
    GameObject Prop(string name) => localDrink.FsmVariables.FindFsmGameObject(name)?.Value;
    void OnPlayerLeft(PlayerInfo player)
    {
        visuals.Remove(player.Id);
        if (player.Slot < drinks.Length) { drinks[player.Slot].Kind = 0; drinks[player.Slot].Until = 0; }
        remove.Clear();
        var lost = new List<Connection>();
        foreach (var connection in drinkSequences.Keys) if (!connection.Established || connection.Slot == player.Slot) lost.Add(connection);
        foreach (var connection in lost) { drinkSequences.Remove(connection); drinkTimes.Remove(connection); }
    }
    void Pause(PlayMakerFSM fsm, FsmState state, FsmStateAction action)
    {
        if (session.IsHost || action == null || !paused.Add(action)) return;
        flags.Add(new Flag { Fsm = fsm, State = state, Action = action, Enabled = action.Enabled,
            CurrentAtBind = fsm.Fsm.ActiveState == state, EntryTime = state.RealStartTime,
            Pause = ActiveActionPause.Pause(state, action) }); action.Enabled = false;
    }
    void Scan()
    {
        foreach (var obj in registry.Objects)
        {
            if (obj.Go == null || fish.ContainsKey(obj.Id) || obj.Go.name.IndexOf("pike", StringComparison.OrdinalIgnoreCase) < 0) continue;
            var use = obj.Go.GetPlayMaker("Use"); var fire = obj.Go.GetPlayMaker("Fire");
            if (use == null || fire == null || !use.Fsm.Started || !fire.Fsm.Started ||
                use.FsmVariables.FindFsmFloat("SpoilingRate") == null || use.FsmVariables.FindFsmFloat("Condition") == null ||
                fire.FsmVariables.FindFsmFloat("GrillingTime") == null || fire.FsmVariables.FindFsmFloat("BurnTime") == null) continue;
            var type = use.FsmVariables.FindFsmInt("Type");
            if (type == null || use.GetState("Bad") == null || use.GetState("Grilled") == null || use.GetState("Done 2") == null) continue;
            // These names and states are unique to the installed native pike0 profile.
            if (obj.Go.name.IndexOf("pike", StringComparison.OrdinalIgnoreCase) < 0) continue;
            var renderer = obj.Go.GetComponent<Renderer>(); if (renderer == null) renderer = obj.Go.GetComponentInChildren<Renderer>();
            if (renderer == null || type.Value < 0 || type.Value > 3) continue;
            var item = new Fish { Object = obj, Use = use, Type = type, Renderer = renderer, Raw = renderer.sharedMaterials };
            fish.Add(obj.Id, item);
            if (!session.IsHost)
            {
                foreach (var state in fire.FsmStates) foreach (var action in state.Actions) Pause(fire, state, action);
                foreach (var state in use.FsmStates) foreach (var action in state.Actions)
                    if (action is FloatCompare compare && compare.float1?.Name == "Condition") Pause(use, state, action);
            }
            FishValue pending;
            if (deferred.TryGetValue(obj.Id, out pending)) { Apply(item, pending); deferred.Remove(obj.Id); }
        }
        remove.Clear(); foreach (var pair in fish) if (pair.Value.Object.Go == null) remove.Add(pair.Key);
        foreach (var id in remove) fish.Remove(id);
    }
    public void Update()
    {
        if (!Active) return;
        if (session.Now >= nextScan) { nextScan = session.Now + .5; Scan(); }
        byte kind = ReadLocalKind();
        if (kind != lastLocalKind || session.Now >= nextLocal)
        {
            if (session.IsHost || receivedEpoch != 0)
            {
                localSequence++; if (localSequence == 0) localSequence++;
                if (session.IsHost) SetDrink(session.LocalSlot, kind);
                else SendDrinkIntent(kind);
                lastLocalKind = kind; nextLocal = session.Now + 1;
            }
        }
        if (session.IsHost)
        {
            foreach (var pair in fish)
            {
                var f = pair.Value; int value = f.Type.Value;
                if (value < 0 || value > 3 || value == f.Last) continue;
                if (f.Last >= 0) { if (f.Revision == uint.MaxValue) continue; f.Revision++; }
                f.Last = value; SendFish(new[] { new FishValue { Id = pair.Key, Revision = f.Revision, Type = (byte)value } });
            }
            for (byte actor = 0; actor < drinks.Length; actor++)
                if (drinks[actor].Kind != 0 && (session.Players[actor] == null || Dead(actor) || session.Now >= drinks[actor].Until)) SetDrink(actor, 0);
            if (session.Now >= nextFull)
            {
                nextFull = session.Now + 1;
                var batch = new List<FishValue>(MaxFishBatch);
                foreach (var pair in fish)
                {
                    var f = pair.Value; if (f.Last < 0) continue;
                    batch.Add(new FishValue { Id = pair.Key, Revision = f.Revision, Type = (byte)f.Last });
                    if (batch.Count == MaxFishBatch) { SendFish(batch.ToArray()); batch.Clear(); }
                }
                // Empty snapshots also establish the host's scene epoch for drink intents.
                SendFish(batch.ToArray());
                for (byte actor = 0; actor < drinks.Length; actor++) SendDrinkState(actor);
            }
        }
        visuals.Update(session.Now);
    }
    public void LateUpdate() { if (Active) visuals.Update(session.Now); }
    byte ReadLocalKind()
    {
        if (Dead(session.LocalSlot) || localDrink == null || localDrinking == null || !localDrinking.Value) return 0;
        if (beer != null && beer.activeInHierarchy) return 1;
        if (shot != null && shot.activeInHierarchy) return 2;
        if ((coffee != null && coffee.activeInHierarchy) || (granny != null && granny.activeInHierarchy) || (homeCoffee != null && homeCoffee.activeInHierarchy)) return 3;
        return 0;
    }
    void SendDrinkIntent(byte kind)
    {
        var w = session.BeginMessage(Wire); w.WriteByte(Version); w.WriteByte(DrinkIntent); w.WriteUInt(receivedEpoch); w.WriteUInt(localSequence); w.WriteByte(kind);
        if (!w.Overflow && session.HostConnection != null && session.Send(session.HostConnection, Channel.Control)) Sent++;
    }
    void SetDrink(byte actor, byte kind)
    {
        if (actor >= drinks.Length || kind > 3) return;
        var d = drinks[actor];
        if (d.Kind != kind) { if (d.Revision == uint.MaxValue) return; d.Revision++; d.Kind = kind; }
        d.Until = session.Now + 3; Show(actor, kind); SendDrinkState(actor);
    }
    void Show(byte actor, byte kind)
    {
        if (actor == session.LocalSlot || actor >= session.Players.Length || session.Players[actor] == null) return;
        visuals.Show(session.Players[actor].Id, Dead(actor) ? (byte)0 : kind, session.Now + 3);
    }
    void SendDrinkState(byte actor)
    {
        var d = drinks[actor]; var w = session.BeginMessage(Wire); w.WriteByte(Version); w.WriteByte(DrinkState); w.WriteUInt(epoch); w.WriteByte(actor); w.WriteUInt(d.Revision); w.WriteByte(d.Kind);
        if (!w.Overflow) { session.Broadcast(Channel.Control); Sent++; }
    }
    void SendFish(FishValue[] values)
    {
        var w = session.BeginMessage(Wire); WriteFish(w, epoch, values);
        if (!w.Overflow) { session.Broadcast(Channel.Control); Sent++; }
    }
    internal static void WriteFish(BitWriter w, uint epoch, FishValue[] values)
    {
        w.WriteByte(Version); w.WriteByte(FishSnapshot); w.WriteUInt(epoch); w.WriteByte((byte)values.Length);
        foreach (var value in values) { w.WriteUInt(value.Id); w.WriteUInt(value.Revision); w.WriteByte(value.Type); }
    }
    internal static bool ReadFish(BitReader r, out uint epoch, out FishValue[] values)
    {
        epoch = r.ReadUInt(); int count = r.ReadByte(); values = null;
        if (r.Overflow || epoch == 0 || count > MaxFishBatch || r.RemainingBits != count * 72) return false;
        var next = new FishValue[count]; var ids = new HashSet<uint>();
        for (int i = 0; i < count; i++)
        {
            var value = new FishValue { Id = r.ReadUInt(), Revision = r.ReadUInt(), Type = r.ReadByte() };
            if (r.Overflow || value.Id == 0 || value.Revision == 0 || value.Type > 3 || !ids.Add(value.Id)) return false;
            next[i] = value;
        }
        if (r.Overflow || r.RemainingBits != 0) return false;
        values = next; return true;
    }
    internal static bool ReadDrink(BitReader r, bool state, out DrinkValue value)
    {
        value = new DrinkValue { Epoch = r.ReadUInt() };
        if (state) value.Actor = r.ReadByte();
        value.Sequence = r.ReadUInt(); value.Kind = r.ReadByte();
        return !r.Overflow && r.RemainingBits == 0 && value.Epoch != 0 && value.Sequence != 0 && value.Kind <= 3 && (!state || value.Actor < Protocol.MaxPlayers);
    }
    internal static bool ValidGuestActor(byte actor, byte local, bool present, bool loading, bool dead, uint incomingEpoch, uint hostEpoch)
        => actor < Protocol.MaxPlayers && actor != local && present && !loading && !dead && incomingEpoch != 0 && incomingEpoch == hostEpoch;
    internal static bool StateFromHost(bool localIsHost, bool exactHost) => !localIsHost && exactHost;
    internal static bool ValidEpoch(uint current, uint incoming) => incoming != 0 && incoming >= current;
    bool AcceptEpoch(uint incoming)
    {
        if (!ValidEpoch(receivedEpoch, incoming)) return false;
        if (incoming > receivedEpoch)
        {
            receivedEpoch = incoming; deferred.Clear();
            foreach (var pair in fish) pair.Value.Received = 0;
            foreach (var drink in drinks) { drink.Sequence = 0; drink.Kind = 0; }
            visuals.Dispose();
        }
        return true;
    }
    void OnMessage(Connection from, MessageType type, BitReader r)
    {
        if (type != Wire || !Active || from == null || !from.Established || !session.Connections.Contains(from)) return;
        byte version = r.ReadByte(), kind = r.ReadByte();
        if (r.Overflow || version != Version) { Rejected++; return; }
        if (kind == FishSnapshot)
        {
            uint incoming; FishValue[] values;
            if (!StateFromHost(session.IsHost, from == session.HostConnection) || !ReadFish(r, out incoming, out values) || !AcceptEpoch(incoming)) { Rejected++; return; }
            foreach (var value in values)
            {
                Fish f;
                if (fish.TryGetValue(value.Id, out f)) Apply(f, value);
                else if (deferred.Count < MaxDeferred || deferred.ContainsKey(value.Id))
                {
                    FishValue old; if (!deferred.TryGetValue(value.Id, out old) || value.Revision > old.Revision) deferred[value.Id] = value;
                }
            }
            return;
        }
        DrinkValue v;
        if ((kind != DrinkIntent && kind != DrinkState) || !ReadDrink(r, kind == DrinkState, out v)) { Rejected++; return; }
        if (kind == DrinkIntent)
        {
            if (!session.IsHost || !ValidGuestActor(from.Slot, session.LocalSlot, from.Slot < session.Players.Length && session.Players[from.Slot] != null, from.Loading, from.Slot < Protocol.MaxPlayers && Dead(from.Slot), v.Epoch, epoch)) { Rejected++; return; }
            uint previous; double last;
            if (drinkSequences.TryGetValue(from, out previous) && v.Sequence <= previous) return;
            if (drinkTimes.TryGetValue(from, out last) && session.Now - last < .08) { Rejected++; return; }
            drinkSequences[from] = v.Sequence; drinkTimes[from] = session.Now; SetDrink(from.Slot, v.Kind); return;
        }
        if (!StateFromHost(session.IsHost, from == session.HostConnection) || !AcceptEpoch(v.Epoch)) { Rejected++; return; }
        var drinkState = drinks[v.Actor];
        if (v.Sequence < drinkState.Sequence || (v.Sequence == drinkState.Sequence && v.Kind != drinkState.Kind)) { Rejected++; return; }
        drinkState.Sequence = v.Sequence; drinkState.Kind = v.Kind; Show(v.Actor, v.Kind); Applied++;
    }
    void Apply(Fish f, FishValue value)
    {
        if (value.Revision < f.Received || (value.Revision == f.Received && f.Type.Value != value.Type)) { Rejected++; return; }
        if (value.Revision == f.Received) return;
        f.Type.Value = value.Type;
        if (value.Type == 0) { f.Renderer.sharedMaterials = f.Raw; f.Object.Go.name = "pike(itemx)"; }
        else
        {
            var state = f.Use.GetState(FishStates[value.Type]);
            foreach (var action in state.Actions)
            {
                // Invoke only the exact native presentation actions, never the state,
                // needs, timers, sound, Fire, food consumption or object destruction.
                if (action is SetMaterial || action is SetName)
                {
                    bool finished = action.Finished, active = action.Active, entered = action.Entered;
                    try { action.Init(state); action.OnEnter(); }
                    finally { action.Finished = finished; action.Active = active; action.Entered = entered; }
                }
            }
        }
        f.Received = value.Revision; Applied++;
    }
    public void Dump(TextWriter w)
    {
        w.WriteLine("PRESENTATION\t" + DebugStatus + "\tepoch=" + epoch + "/" + receivedEpoch);
        foreach (var pair in fish) w.WriteLine("FISH\t" + pair.Key + "\t" + pair.Value.Type.Value + "\trevision=" + pair.Value.Revision + "/" + pair.Value.Received + "\tname=" + (pair.Value.Object.Go == null ? "—" : pair.Value.Object.Go.name));
        for (byte actor = 0; actor < drinks.Length; actor++) w.WriteLine("DRINK\t" + actor + "\tkind=" + drinks[actor].Kind + "\trevision=" + drinks[actor].Revision + "/" + drinks[actor].Sequence);
    }
}

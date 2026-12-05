using System.Collections.Generic;
using HutongGames.PlayMaker;
using MSCCoop.Net;
using UnityEngine;

namespace MSCCoop;

// Fuel, fluids and charge live in FsmFloats that change on whichever machine burns, pours or charges
// them. Like money, every machine reports its local change as a delta and the host owns the total,
// so refuelling on one machine and burning fuel on the driver's machine both count.
sealed class SharedValueSync(ObjectRegistry registry)
{
    const double SendInterval = 0.5;
    const double FullInterval = 10;
    const float Epsilon = 0.0001f;
    const int MaxPerMessage = 120;
    const MessageType SaveBarrierMessage = (MessageType)128;

    static readonly string[] SharedNames =
    {
        "FuelLevel", "FuelOil", "FluidCoolant", "FluidDiesel", "FluidGasoline", "FluidOil", "FluidUrine",
        "ClutchFluid", "BrakeFluidF", "BrakeFluidR", "Water", "Oil", "OilContamination", "OilGrade",
        "Charge", "Fluid",
    };

    sealed class Shared(uint id, FsmFloat value)
    {
        public readonly uint Id = id;
        public readonly FsmFloat Value = value;
        public float Last = value.Value;
        public bool Dirty;
    }

    readonly List<Shared> values = new();
    readonly Dictionary<uint, Shared> byId = new();
    Session session;
    double nextSend;
    double nextFull;
    bool ready;
    uint saveSerial, saveBarrier;
    double saveRetry;
    readonly Dictionary<Connection, bool> savePeers = new();

    public void Dump(System.IO.TextWriter w)
    {
        foreach (var s in values)
            w.WriteLine("S\t" + s.Id.ToString("x8") + "\t" + s.Value.Name + "\t" + s.Value.Value.ToString("0.0000") + "\tlast=" + s.Last.ToString("0.0000"));
    }

    public void Attach(Session newSession)
    {
        if (session != null) session.MessageReceived -= OnMessage;
        session = newSession;
        if (session != null) session.MessageReceived += OnMessage;
    }

    public void Detach()
    {
        if (session != null) session.MessageReceived -= OnMessage;
        session = null;
        values.Clear();
        byId.Clear();
        ready = false; saveBarrier = 0; saveRetry = 0; savePeers.Clear();
    }

    public void OnLevelLoaded()
    {
        values.Clear();
        byId.Clear();
        ready = false; saveBarrier = 0; saveRetry = 0; savePeers.Clear();
    }

    public void OnGameReady()
    {
        if (session == null)
            return;
        foreach (var fsm in registry.Fsms)
        {
            if (fsm.FsmName != "Data" || !registry.TryGetFsmId(fsm, out var fsmId))
                continue;
            if (DynamicItemSync.OwnsContentFsm(fsm))
                continue;
            foreach (var v in fsm.FsmVariables.FloatVariables)
            {
                if (System.Array.IndexOf(SharedNames, v.Name) < 0)
                    continue;
                var shared = new Shared(Fnv.Hash32(v.Name, fsmId), v);
                if (byId.ContainsKey(shared.Id))
                    continue;
                values.Add(shared);
                byId[shared.Id] = shared;
            }
        }
        ready = true;
    }

    public void Update()
    {
        if (session == null || session.State != SessionState.Connected || !ready || values.Count == 0 || session.Now < nextSend) return;
        nextSend = session.Now + SendInterval;
        if (session.IsHost && session.Now >= nextFull)
        {
            nextFull = session.Now + FullInterval;
            foreach (var s in values) s.Dirty = true;
        }
        FlushLocalDeltas();
    }

    // Used by the save barrier as well as ordinary periodic synchronization.
    // Last/Dirty advance only after the reliable transport accepts the batch.
    public bool FlushLocalDeltas()
    {
        if (session == null || session.State != SessionState.Connected || !ready) return false;
        foreach (var s in values)
            if (!Finite(s.Value.Value) || !Finite(s.Last) || !Finite(s.Value.Value - s.Last)) return false;
        foreach (var s in values)
        {
            if (Mathf.Abs(s.Value.Value - s.Last) > Epsilon) s.Dirty = true;
            if (session.IsHost) s.Last = s.Value.Value;
        }
        return Send(session.IsHost ? MessageType.SharedTotals : MessageType.SharedDeltas, dirtyOnly: true);
    }
    bool Send(MessageType type, bool dirtyOnly)
    {
        var start = 0;
        while (start < values.Count)
        {
            var w = session.BeginMessage(type);
            var countPosition = w.BitPosition;
            w.Write(0, 8);
            var batch = new List<Shared>(MaxPerMessage);
            var i = start;
            for (; i < values.Count && batch.Count < MaxPerMessage; i++)
            {
                var s = values[i];
                if (dirtyOnly && !s.Dirty) continue;
                w.WriteUInt(s.Id);
                w.WriteFloat(type == MessageType.SharedDeltas ? s.Value.Value - s.Last : s.Value.Value);
                batch.Add(s);
            }
            start = i;
            if (batch.Count == 0) return true;
            w.Patch(countPosition, (uint)batch.Count, 8);
            bool accepted = !w.Overflow;
            if (accepted)
            {
                if (session.IsHost) session.Broadcast(Channel.Control);
                else accepted = session.HostConnection != null && session.Send(session.HostConnection, Channel.Control);
            }
            if (!accepted) return false;
            foreach (var s in batch)
            {
                s.Dirty = false;
                if (type == MessageType.SharedDeltas) s.Last = s.Value.Value;
            }
        }
        return true;
    }
    bool SendSaveBarrier(Connection to, byte mode, uint token)
    {
        if (to == null || !to.Established || token == 0) return false;
        var w = session.BeginMessage(SaveBarrierMessage);
        w.WriteByte(1); w.WriteByte(mode); w.WriteUInt(token);
        return !w.Overflow && session.Send(to, Channel.Control);
    }
    void ReadSaveBarrier(Connection from, BitReader r)
    {
        if (r.Overflow || r.RemainingBits != 48) { r.Invalidate(); return; }
        var version = r.ReadByte(); var mode = r.ReadByte(); var token = r.ReadUInt();
        if (version != 1 || mode > 1 || token == 0 || r.Overflow || r.RemainingBits != 0) { r.Invalidate(); return; }
        if (session.IsHost)
        {
            if (mode == 1 && token == saveBarrier && savePeers.ContainsKey(from) && !from.Loading) savePeers[from] = true;
            return;
        }
        if (mode != 0 || from != session.HostConnection || !ready) return;
        // Both messages use ordered reliable Control: all local deltas precede ACK.
        if (FlushLocalDeltas()) SendSaveBarrier(from, 1, token);
    }
    public bool PrepareNativeSave()
    {
        if (session == null || session.State != SessionState.Connected || !session.IsHost) return true;
        if (!ready || !FlushLocalDeltas()) return false;
        if (saveBarrier == 0)
        {
            saveSerial++; if (saveSerial == 0) saveSerial++;
            saveBarrier = saveSerial; saveRetry = 0; savePeers.Clear();
        }
        // Loading or disconnected network worlds cannot be resource writers.
        // Bind to exact Connection instances so a reused slot cannot ACK a predecessor.
        var removed = new List<Connection>();
        foreach (var peer in savePeers.Keys)
            if (!peer.Established || peer.Loading || !session.Connections.Contains(peer)) removed.Add(peer);
        foreach (var peer in removed) savePeers.Remove(peer);
        foreach (var peer in session.Connections)
            if (peer.Established && !peer.Loading && !savePeers.ContainsKey(peer)) savePeers.Add(peer, false);
        bool complete = true;
        foreach (var pair in savePeers) if (!pair.Value) complete = false;
        if (!complete)
        {
            if (session.Now >= saveRetry)
            {
                saveRetry = session.Now + .25;
                foreach (var pair in savePeers) if (!pair.Value) SendSaveBarrier(pair.Key, 0, saveBarrier);
            }
            return false;
        }
        // Every remote delta was handled before its ACK; publish the final host total.
        if (!FlushLocalDeltas()) return false;
        saveBarrier = 0; savePeers.Clear(); return true;
    }

    static bool Finite(float value) => !float.IsNaN(value) && !float.IsInfinity(value);
    sealed class Incoming
    {
        public Shared Value;
        public float Next, Last;
    }
    void OnMessage(Connection from, MessageType type, BitReader r)
    {
        if (type != MessageType.SharedDeltas && type != MessageType.SharedTotals && type != SaveBarrierMessage)
            return;
        // Session authenticates the transport identity. A guest may contribute
        // its manual/native delta; only the connected host publishes totals.
        if (session == null || session.State != SessionState.Connected || from == null ||
            !from.Established || !session.Connections.Contains(from)) return;
        if (type == SaveBarrierMessage) { ReadSaveBarrier(from, r); return; }
        if (type == MessageType.SharedDeltas)
        {
            if (!session.IsHost || from.Slot == session.LocalSlot || from.Slot >= Protocol.MaxPlayers) return;
        }
        else if (session.IsHost || from != session.HostConnection) return;

        var count = (int)r.Read(8);
        if (r.Overflow || count <= 0 || count > MaxPerMessage || r.RemainingBits != count * 64)
        { r.Invalidate(); return; }
        var pending = new Incoming[count];
        var ids = new HashSet<uint>();
        for (var i = 0; i < count; i++)
        {
            var id = r.ReadUInt();
            var value = r.ReadFloat();
            if (r.Overflow || !Finite(value) || !ids.Add(id)) { r.Invalidate(); return; }
            if (!byId.TryGetValue(id, out var s)) continue;
            if (!Finite(s.Value.Value) || !Finite(s.Last)) { r.Invalidate(); return; }
            // Validate every result before writing the first native variable.
            // A malformed later entry must never leave a partial fluid update.
            var unsent = s.Value.Value - s.Last;
            var next = type == MessageType.SharedDeltas ? s.Value.Value + value : value + unsent;
            if (!Finite(unsent) || !Finite(next)) { r.Invalidate(); return; }
            pending[i] = new Incoming { Value = s, Next = next,
                Last = type == MessageType.SharedDeltas ? next : value };
        }
        if (r.Overflow || r.RemainingBits != 0) { r.Invalidate(); return; }
        foreach (var incoming in pending)
        {
            if (incoming == null) continue;
            incoming.Value.Value.Value = incoming.Next;
            incoming.Value.Last = incoming.Last;
            if (type == MessageType.SharedDeltas) incoming.Value.Dirty = true;
        }
    }

}

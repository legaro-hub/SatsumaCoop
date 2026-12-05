using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using HutongGames.PlayMaker;
using MSCCoop.Net;
using MSCLoader;
using UnityEngine;

namespace MSCCoop;

// Native collisions remain the only source of dents. This module copies the resulting local-space
// vertices, rather than replaying a collision with a different native random roll on the proxy.
sealed class DamageSync(ObjectRegistry registry, ObjectSync objects)
{
    const int ChunkVertices = 240;
    const int MaxVertices = 65535;
    const int MaxChunks = 274;
    const float PositionLimit = 12f;
    const double ScanInterval = .25;
    const double FullInterval = 30;
    const double ValuesInterval = .5;
    const float WearEpsilon = .00001f;
    const int MeshBudget = 4;
    const int MaxSeedValues = 128;
    static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    static readonly Color32[] NoColors = new Color32[0];
    static readonly BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
    static readonly FieldInfo DeformVertices = typeof(Deformable).GetField("vertices", Private);
    static readonly FieldInfo DeformColors = typeof(Deformable).GetField("colors", Private);
    static readonly FieldInfo DeformDirty = typeof(Deformable).GetField("meshUpdate", Private);
    static readonly FieldInfo Damage2Filters = typeof(CarDamage2).GetField("meshfilters", Private);

    sealed class Native
    {
        public uint Id;
        public Behaviour Component;
        public readonly uint[] RepairSequence = new uint[Protocol.MaxPlayers];
        public NetObject Anchor;
        public bool Suppressed;
        public bool Enabled;
        public float Original;
    }
    sealed class Pending
    {
        public uint Revision;
        public ushort Epoch;
        public byte Writer;
        public ushort Chunks;
        public ushort Next;
        public Vector3[] Vertices;
        public Color32[] Colors;
    }
    sealed class Outgoing
    {
        public Vector3[] Vertices;
        public Color32[] Colors;
        public readonly List<int> Indices = new();
        public int Cursor;
        public uint Revision;
        public ushort Epoch;
        public byte Writer;
        public bool ColorsPresent;
    }
    sealed class Surface
    {
        public uint Id;
        public string Key;
        public Native Source;
        public MeshFilter Filter;
        public MeshCollider Collider;
        public bool ColliderOnly;
        public Mesh Mesh;
        public Vector3[] Base;
        public Vector3[] Last;
        public Color32[] LastColors;
        public double NextFull;
        public uint SentRevision;
        public uint ReceivedRevision;
        public ushort ReceivedEpoch;
        public byte ReceivedWriter = 255;
        public uint CanonicalRevision;
        public Pending Pending;
        public Outgoing Out;
    }
    sealed class Wear
    {
        public uint Id;
        public string Key;
        public FsmFloat Value;
        public PlayMakerFSM Fsm;
        public NetObject Anchor;
        public float Last;
        public float Total;
        public float Min = -1000, Max = 1000, MaxDelta = 200;
        public bool DamageIncreases, OwnerOnly;
        public float PendingDelta;
        public bool HasPending;
        public uint SentSequence;
        public ushort PendingEpoch;
        public double NextRetry;
        public readonly uint[] GuestSequence = new uint[Protocol.MaxPlayers];
        public readonly Connection[] GuestConnection = new Connection[Protocol.MaxPlayers];
        public readonly RepairRetry[] RepairRetries = new RepairRetry[Protocol.MaxPlayers];
        public uint Revision;
        public uint ReceivedRevision;
        public double NextFull;
        public NetObject FrozenObject;
        public Connection FrozenHost;
        public ushort FrozenEpoch;
        public float FrozenTail;
    }

    sealed class RepairRetry { public uint Sequence; public float Delta; }

    struct SeedValue { public uint Id, Revision, Receipt; public float Total; }
    sealed class WearSeed
    {
        public NetObject Object;
        public byte Actor;
        public ushort Epoch;
        public uint Token;
        public Connection Peer;
        public bool Acknowledged;
        public double Retry;
        public readonly List<SeedValue> Values = new();
    }

    readonly List<Native> natives = new();
    readonly Dictionary<uint, Native> byNative = new();
    readonly List<Surface> surfaces = new();
    readonly Dictionary<uint, Surface> bySurface = new();
    readonly HashSet<MeshFilter> seenFilters = new();
    readonly HashSet<MeshCollider> seenColliders = new();
    readonly HashSet<uint> ambiguous = new();
    readonly List<Wear> values = new();
    readonly Dictionary<uint, Wear> byValue = new();
    readonly Dictionary<Connection, bool> savePeers = new();
    readonly Dictionary<uint, WearSeed> wearSeeds = new();
    Session session;
    NetObject satsuma;
    bool ready;
    double nextScan;
    double nextValues;
    int sendCursor;
    uint repairSequence;
    uint saveSerial, saveBarrier, guestSaveBarrier;
    uint seedSerial;
    double saveRetry, guestSaveRetry;
    public int RepairsRequested { get; private set; }
    public int RepairsApplied { get; private set; }
    public int Sent { get; private set; }
    public int Applied { get; private set; }
    public int VerticesApplied { get; private set; }
    public int ValuesApplied { get; private set; }
    public int Rejected { get; private set; }
    public int Unsupported { get; private set; }
    public int MeshCount => surfaces.Count;
    public int WearCount => values.Count;
    public string LastChangedMesh { get; private set; } = "";
    public string DebugStatus => "Повреждения: сеток=" + MeshCount + "; износ=" + WearCount +
        "; источников=" + natives.Count + "; отправлено=" + Sent + "; применено=" + Applied +
        "; вершин=" + VerticesApplied + "; износПрименён=" + ValuesApplied + "; отклонено=" + Rejected +
        "; безПоддержки=" + Unsupported + "; ремонт=" + RepairsRequested + "/" + RepairsApplied + "; последняя=" + LastChangedMesh;
    bool Active => ready && session != null && session.State == SessionState.Connected;

    public void Attach(Session value)
    {
        if (session != null)
        {
            session.MessageReceived -= OnMessage;
            objects.PhysicsWriterFreezing -= Freezing;
            objects.PhysicsWriterPreparing -= Preparing;
        }
        session = value;
        session.MessageReceived += OnMessage;
        objects.PhysicsWriterFreezing += Freezing;
        objects.PhysicsWriterPreparing += Preparing;
        Sent = Applied = VerticesApplied = ValuesApplied = Rejected = Unsupported = 0;
        nextScan = nextValues = 0;
    }

    public void Detach()
    {
        if (session != null)
            session.MessageReceived -= OnMessage;
        objects.PhysicsWriterFreezing -= Freezing;
        objects.PhysicsWriterPreparing -= Preparing;
        RestoreNatives();
        session = null;
        Clear();
    }

    public void OnLevelLoaded()
    {
        RestoreNatives();
        Clear();
    }

    void Clear()
    {
        ready = false;
        saveBarrier = guestSaveBarrier = 0;
        saveRetry = guestSaveRetry = 0;
        savePeers.Clear();
        wearSeeds.Clear();
        natives.Clear();
        byNative.Clear();
        repairSequence = 0;
        surfaces.Clear();
        bySurface.Clear();
        seenFilters.Clear();
        seenColliders.Clear();
        ambiguous.Clear();
        values.Clear();
        byValue.Clear();
        satsuma = null;
        sendCursor = 0;
    }

    public void OnGameReady()
    {
        RestoreNatives();
        Clear();
        if (session == null)
            return;
        foreach (var obj in registry.Objects)
            if (obj.IsVehicle && obj.Go != null && obj.Go.name.StartsWith("SATSUMA", StringComparison.Ordinal))
                satsuma = obj;
        foreach (CarDamage damage in Resources.FindObjectsOfTypeAll(typeof(CarDamage)))
        {
            var source = AddNative(damage);
            if (source == null) continue;
            var filters = damage.meshFilters;
            if (filters == null || filters.Length == 0)
                filters = damage.GetComponentsInChildren<MeshFilter>(true);
            foreach (var filter in filters) AddSurface(source, filter, null, false);
            if (damage.meshCollider != null) AddSurface(source, null, damage.meshCollider, true);
        }
        foreach (CarDamage2 damage in Resources.FindObjectsOfTypeAll(typeof(CarDamage2)))
        {
            var source = AddNative(damage);
            if (source == null) continue;
            var filters = Damage2Filters == null ? null : Damage2Filters.GetValue(damage) as MeshFilter[];
            if (filters == null || filters.Length == 0) filters = damage.optionalMeshList;
            if (filters == null || filters.Length == 0) filters = damage.GetComponentsInChildren<MeshFilter>(true);
            foreach (var filter in filters) AddSurface(source, filter, null, false);
        }
        foreach (Deformable damage in Resources.FindObjectsOfTypeAll(typeof(Deformable)))
        {
            var source = AddNative(damage);
            if (source == null) continue;
            var filter = damage.meshFilter != null ? damage.meshFilter : damage.GetComponent<MeshFilter>();
            var collider = damage.DeformMeshCollider ? damage.GetComponent<MeshCollider>() : null;
            AddSurface(source, filter, collider, false);
        }
        BuildWear();
        ready = true;
        nextScan = nextValues = 0;
        ModConsole.Print("Кооператив: повреждения — сеток " + MeshCount + ", штатных источников " + natives.Count +
            ", первичных значений износа " + WearCount + ", без поддержки " + Unsupported + ".");
    }

    Native AddNative(Behaviour component)
    {
        if (component == null || component.gameObject.hideFlags != HideFlags.None)
            return null;
        var anchor = FindAnchor(component.transform);
        if (anchor == null)
            return null; // No traffic/NPC/asset meshes outside the existing object registry.
        var sameTypeIndex = 0;
        foreach (var other in component.GetComponents<Behaviour>())
        {
            if (other == component) break;
            if (other.GetType() == component.GetType()) sameTypeIndex++;
        }
        var id = Fnv.Hash32(anchor.Key + "/native-damage/" + RelativePath(anchor.Go.transform, component.transform) +
            ":" + component.GetType().FullName + ":" + sameTypeIndex);
        var item = new Native { Id = id, Component = component, Anchor = anchor };
        if (!byNative.ContainsKey(id)) byNative.Add(id, item);
        natives.Add(item);
        return item;
    }

    NetObject FindAnchor(Transform transform)
    {
        for (var t = transform; t != null; t = t.parent)
        {
            var obj = registry.Find(t.gameObject);
            if (obj != null) return obj;
        }
        return null;
    }

    static string RelativePath(Transform root, Transform transform)
    {
        var path = "";
        for (var t = transform; t != null && t != root; t = t.parent)
        {
            var duplicate = 0;
            if (t.parent != null)
                for (var i = 0; i < t.GetSiblingIndex(); i++)
                    if (t.parent.GetChild(i).name == t.name) duplicate++;
            var part = t.name + (duplicate == 0 ? "" : "[" + duplicate + "]");
            path = path.Length == 0 ? part : part + "/" + path;
        }
        return path;
    }

    void AddSurface(Native source, MeshFilter filter, MeshCollider collider, bool colliderOnly)
    {
        if (colliderOnly ? collider == null || !seenColliders.Add(collider) : filter == null || !seenFilters.Add(filter))
            return;
        try
        {
            var transform = colliderOnly ? collider.transform : filter.transform;
            var anchor = FindAnchor(transform) ?? source.Anchor;
            var mesh = colliderOnly ? collider.sharedMesh : filter.mesh;
            if (mesh == null || mesh.vertexCount == 0 || mesh.vertexCount > MaxVertices)
            {
                Unsupported++;
                return;
            }
            var meshName = colliderOnly ? "collision" : mesh.name.Replace(" Instance", "");
            var key = anchor.Key + "/damage/" + RelativePath(anchor.Go.transform, transform) +
                (colliderOnly ? ":collider:" : ":render:") + meshName + ":" + mesh.vertexCount + ":" + mesh.subMeshCount;
            var id = Fnv.Hash32(key);
            if (ambiguous.Contains(id)) { Unsupported++; return; }
            if (bySurface.TryGetValue(id, out var previous))
            {
                surfaces.Remove(previous);
                bySurface.Remove(id);
                ambiguous.Add(id);
                Unsupported += 2;
                return;
            }
            var vertices = mesh.vertices;
            var colors = mesh.colors32;
            var surface = new Surface
            {
                Id = id, Key = key, Source = source, Filter = filter, Collider = collider,
                ColliderOnly = colliderOnly, Mesh = mesh, Base = (Vector3[])vertices.Clone(), Last = vertices,
                LastColors = colors.Length == vertices.Length ? colors : null,
            };
            surfaces.Add(surface);
            bySurface.Add(id, surface);
        }
        catch (Exception e)
        {
            Unsupported++;
            ModConsole.Warning("Кооператив: сетка повреждений недоступна: " + e.Message);
        }
    }

    void BuildWear()
    {
        foreach (var fsm in registry.Fsms)
        {
            if (fsm == null || !registry.TryGetFsmId(fsm, out var fsmId)) continue;
            var key = registry.FsmKey(fsm);
            foreach (var value in fsm.FsmVariables.FloatVariables)
            {
                var mechanical = fsm.FsmName == "Data" && key.IndexOf("/CarSimulation/MechanicalWear#Data", StringComparison.Ordinal) >= 0 && value.Name.StartsWith("Wear", StringComparison.Ordinal);
                var status = fsm.FsmName == "Data" && key.IndexOf("Database/PartsStatus/", StringComparison.Ordinal) >= 0 && value.Name == "Wear";
                var tire = fsm.FsmName == "Use" && value.Name == "TireHealth";
                var oilfilter = fsm.FsmName == "Data" && key.IndexOf("Database/PartsStatus/Oilfilter#Data", StringComparison.Ordinal) >= 0 && value.Name == "Dirt";
                var oilpan = fsm.FsmName == "Oil" && key.IndexOf("/CarSimulation/Engine/Oil#Oil", StringComparison.Ordinal) >= 0 && value.Name == "LeakOilpan";
                if (!mechanical && !status && !tire && !oilfilter && !oilpan) continue;
                var anchor = tire ? FindAnchor(fsm.transform) : satsuma;
                if (anchor == null) { Unsupported++; continue; }
                var id = Fnv.Hash32("damage-wear:" + value.Name, fsmId);
                if (byValue.ContainsKey(id)) { Unsupported++; continue; }
                var entry = new Wear { Id = id, Key = key + "/" + value.Name, Value = value, Fsm = fsm,
                    Anchor = anchor, Last = value.Value, Total = value.Value };
                // Native Use.Load clamps TireHealth to 0..100. Use.Status clamps filter Dirt
                // to 1..1000, while its database keeps 0 as the not-yet-installed sentinel.
                // Only Data.Dirt is primary; Use.Dirt/GetFsmFloat and Engine.Oil.Dirt are mirrors.
                if (tire) { entry.Min = 0; entry.Max = 100; entry.MaxDelta = 100; entry.OwnerOnly = true; }
                if (oilfilter) { entry.Min = 0; entry.Max = 1000; entry.MaxDelta = 1000; entry.DamageIncreases = true; entry.OwnerOnly = true; }
                // Native Oilpan leak is clamp(Tightness / 1000, 0, 1), not Dipstick.Use.Leak
                // (an unused legacy variable). Its result is copied only from the physics writer.
                if (oilpan) { entry.Min = 0; entry.Max = 1; entry.MaxDelta = 1; entry.OwnerOnly = true; }
                values.Add(entry);
                byValue.Add(id, entry);
            }
        }
    }

    static bool IsDegradation(Wear value, float delta) => value.DamageIncreases ? delta > 0 : delta < 0;
    static bool MayChange(Wear value, float delta, bool isOwner) => isOwner || !value.OwnerOnly && !IsDegradation(value, delta);
    static float ClampWear(Wear value, float total) => Mathf.Clamp(total, value.Min, value.Max);

    byte Writer(NetObject anchor, out ushort epoch)
    {
        epoch = 0;
        if (anchor == null) return 0;
        if (objects.TryGetHingeOwner(anchor, out var hinge))
        {
            epoch = anchor.Owner.Seq;
            return hinge;
        }
        var count = 0;
        while (anchor.AttachedTo != null && count++ < 16) anchor = anchor.AttachedTo;
        epoch = anchor.Owner.Seq;
        return anchor.Owner.IsOwned ? anchor.Owner.Owner : (byte)0;
    }

    bool LocalWriter(NetObject anchor)
    {
        if(Writer(anchor,out _)!=session.LocalSlot)return false;
        if(anchor==null)return session.IsHost;
        // Independent doors retain their native hinge authority; the connected
        // car may correctly remain a replica on the door user's machine.
        if(objects.TryGetHingeOwner(anchor,out var hinge))return hinge==session.LocalSlot&&!objects.IsHingePreparing(anchor);
        return objects.IsPhysicsWriterReady(anchor);
    }

    void Suppress(Native item, bool suppress)
    {
        if (item.Component == null) return;
        if (suppress && !item.Suppressed)
        {
            item.Enabled = item.Component.enabled;
            if (item.Component is CarDamage damage) { item.Original = damage.minForce; damage.minForce = float.MaxValue; }
            else if (item.Component is CarDamage2 second) { item.Original = second.maxMoveDelta; second.maxMoveDelta = 0; }
            else if (item.Component is Deformable deform) { item.Original = deform.Hardness; deform.Hardness = float.MaxValue; }
            item.Suppressed = true;
        }
        if (suppress)
            item.Component.enabled = false;
        else if (item.Suppressed)
        {
            if (item.Component is CarDamage damage) damage.minForce = item.Original;
            else if (item.Component is CarDamage2 second) second.maxMoveDelta = item.Original;
            else if (item.Component is Deformable deform) deform.Hardness = item.Original;
            item.Component.enabled = item.Enabled;
            item.Suppressed = false;
        }
    }

    void RestoreNatives()
    {
        foreach (var item in natives) Suppress(item, false);
    }

    public void Update()
    {
        if (!Active) return;
        foreach (var item in natives)
        {
            Suppress(item, !LocalWriter(item.Anchor));
            // Fleetari/repair tools set the native repair flag. On a proxy the native Update is
            // suspended, so route that request to the physical writer instead of losing it.
            if (item.Suppressed && item.Component is CarDamage damage && damage.repair)
            {
                damage.repair = false;
                RequestRepair(item);
            }
        }
        // A non-owner's local wear calculation must never become a second network delta.
        foreach (var value in values)
        {
            if (!MayChange(value, value.Value.Value - value.Last, LocalWriter(value.Anchor)))
                value.Value.Value = value.Last;
        }
        if (session.Now >= nextValues)
        {
            nextValues = session.Now + ValuesInterval;
            UpdateWear();
        }
        ContinueGuestSave();
        ContinueHandoff();
    }

    public void LateUpdate()
    {
        if (!Active) return;
        if (session.Now >= nextScan)
        {
            nextScan = session.Now + ScanInterval;
            foreach (var surface in surfaces) Capture(surface);
        }
        for (var sent = 0; sent < MeshBudget && surfaces.Count > 0; sent++)
        {
            Surface found = null;
            for (var checkedCount = 0; checkedCount < surfaces.Count; checkedCount++)
            {
                sendCursor = (sendCursor + 1) % surfaces.Count;
                if (surfaces[sendCursor].Out != null) { found = surfaces[sendCursor]; break; }
            }
            if (found == null) break;
            SendChunk(found);
        }
    }

    void Capture(Surface surface)
    {
        var writer = Writer(surface.Source.Anchor, out var epoch);
        if (writer != session.LocalSlot)
        {
            surface.Out = null;
            return;
        }
        if (surface.Out != null) return;
        var mesh = surface.ColliderOnly ? surface.Collider == null ? null : surface.Collider.sharedMesh :
            surface.Filter == null ? null : surface.Filter.sharedMesh;
        if (mesh == null || mesh.vertexCount != surface.Base.Length) return;
        surface.Mesh = mesh;
        var vertices = mesh.vertices;
        var colors = mesh.colors32;
        var hasColors = colors.Length == vertices.Length;
        var full = session.Now >= surface.NextFull;
        var outgoing = new Outgoing { Vertices = vertices, Colors = hasColors ? colors : null,
            ColorsPresent = hasColors, Writer = writer, Epoch = epoch };
        for (var i = 0; i < vertices.Length; i++)
        {
            if (!ValidVertex(surface, i, vertices[i])) { Rejected++; return; }
            if (full || !hasColors && surface.LastColors != null || (vertices[i] - surface.Last[i]).sqrMagnitude > .00000001f ||
                hasColors && (surface.LastColors == null || !Same(colors[i], surface.LastColors[i])))
                outgoing.Indices.Add(i);
        }
        if (outgoing.Indices.Count == 0) return;
        if (session.IsHost) outgoing.Revision = ++surface.CanonicalRevision;
        else outgoing.Revision = ++surface.SentRevision;
        if (outgoing.Revision == 0) outgoing.Revision = 1;
        surface.Out = outgoing;
        surface.NextFull = session.Now + FullInterval;
    }

    void SendChunk(Surface surface)
    {
        var outgoing = surface.Out;
        if (outgoing == null) return;
        var writer = Writer(surface.Source.Anchor, out var epoch);
        if (writer != outgoing.Writer || epoch != outgoing.Epoch || writer != session.LocalSlot)
        {
            surface.Out = null;
            return;
        }
        var count = Math.Min(ChunkVertices, outgoing.Indices.Count - outgoing.Cursor);
        var message = session.BeginMessage(MessageType.DamageMesh);
        message.WriteUInt(surface.Id);
        message.WriteByte(outgoing.Writer);
        message.Write((uint)outgoing.Epoch, 16);
        message.WriteUInt(outgoing.Revision);
        message.Write((uint)surface.Base.Length, 16);
        message.Write((uint)(outgoing.Cursor / ChunkVertices), 16);
        message.Write((uint)((outgoing.Indices.Count + ChunkVertices - 1) / ChunkVertices), 16);
        message.Write((uint)count, 16);
        message.WriteByte(outgoing.ColorsPresent ? (byte)1 : (byte)0);
        for (var i = 0; i < count; i++)
        {
            var index = outgoing.Indices[outgoing.Cursor + i];
            message.Write((uint)index, 16);
            WriteVector(message, outgoing.Vertices[index]);
            if (outgoing.ColorsPresent) WriteColor(message, outgoing.Colors[index]);
        }
        if (session.IsHost) session.Broadcast(Channel.Control);
        else session.Send(session.HostConnection, Channel.Control);
        Sent++;
        outgoing.Cursor += count;
        if (outgoing.Cursor >= outgoing.Indices.Count)
        {
            surface.Last = outgoing.Vertices;
            surface.LastColors = outgoing.Colors;
            surface.Out = null;
        }
    }

    static Color32[] WhiteColors(int count)
    {
        var colors = new Color32[count];
        for (var i = 0; i < count; i++) colors[i] = new Color32(255, 255, 255, 255);
        return colors;
    }

    static bool Same(Color32 a, Color32 b) => a.r == b.r && a.g == b.g && a.b == b.b && a.a == b.a;
    static bool Finite(float value) => !float.IsNaN(value) && !float.IsInfinity(value);
    static void WriteVector(BitWriter writer, Vector3 value) { writer.WriteFloat(value.x); writer.WriteFloat(value.y); writer.WriteFloat(value.z); }
    static Vector3 ReadVector(BitReader reader) => new(reader.ReadFloat(), reader.ReadFloat(), reader.ReadFloat());
    static void WriteColor(BitWriter writer, Color32 color) { writer.WriteByte(color.r); writer.WriteByte(color.g); writer.WriteByte(color.b); writer.WriteByte(color.a); }
    static Color32 ReadColor(BitReader reader) => new(reader.ReadByte(), reader.ReadByte(), reader.ReadByte(), reader.ReadByte());
    static bool ValidVertex(Surface surface, int index, Vector3 value) => Finite(value.x) && Finite(value.y) && Finite(value.z) &&
        (value - surface.Base[index]).sqrMagnitude <= PositionLimit * PositionLimit;

    void OnMessage(Connection from, MessageType type, BitReader reader)
    {
        if (type != MessageType.DamageMesh && type != MessageType.DamageValues) return;
        if (!Active || from == null || !from.Established || (!session.IsHost && from != session.HostConnection)) { Rejected++; return; }
        if (type == MessageType.DamageMesh) ReadMesh(from, reader);
        else ReadWear(from, reader);
    }

    void ReadMesh(Connection from, BitReader reader)
    {
        var id = reader.ReadUInt();
        var writer = reader.ReadByte();
        var epoch = (ushort)reader.Read(16);
        var revision = reader.ReadUInt();
        var vertexCount = (int)reader.Read(16);
        var chunk = (ushort)reader.Read(16);
        var chunks = (ushort)reader.Read(16);
        var count = (int)reader.Read(16);
        var flags = reader.ReadByte();
        if (reader.Overflow || !bySurface.TryGetValue(id, out var surface) || vertexCount != surface.Base.Length ||
            writer >= Protocol.MaxPlayers || revision == 0 || chunks == 0 || chunks > MaxChunks || chunk >= chunks ||
            count == 0 || count > ChunkVertices || flags > 1) { Rejected++; return; }
        var owner = Writer(surface.Source.Anchor, out var ownerEpoch);
        if (writer != owner || epoch != ownerEpoch || session.IsHost && from.Slot != writer || !session.IsHost && writer == session.LocalSlot)
        { Rejected++; surface.Pending = null; return; }
        if (surface.ReceivedEpoch != epoch || surface.ReceivedWriter != writer)
        {
            surface.ReceivedEpoch = epoch;
            surface.ReceivedWriter = writer;
            surface.ReceivedRevision = 0;
            surface.Pending = null;
        }
        if (revision <= surface.ReceivedRevision) { Rejected++; return; }
        if (chunk == 0)
        {
            surface.Pending = new Pending { Revision = revision, Epoch = epoch, Writer = writer, Chunks = chunks,
                Vertices = (Vector3[])surface.Last.Clone(),
                Colors = flags != 0 ? surface.LastColors == null ? WhiteColors(vertexCount) : (Color32[])surface.LastColors.Clone() : null };
        }
        var pending = surface.Pending;
        if (pending == null || pending.Revision != revision || pending.Epoch != epoch || pending.Writer != writer ||
            pending.Chunks != chunks || pending.Next != chunk || (pending.Colors != null) != (flags != 0))
        { Rejected++; surface.Pending = null; return; }
        for (var i = 0; i < count; i++)
        {
            var index = (int)reader.Read(16);
            var position = ReadVector(reader);
            var color = flags != 0 ? ReadColor(reader) : new Color32();
            if (reader.Overflow || index >= vertexCount || !ValidVertex(surface, index, position))
            { Rejected++; surface.Pending = null; return; }
            pending.Vertices[index] = position;
            if (pending.Colors != null) pending.Colors[index] = color;
        }
        pending.Next++;
        if (pending.Next < pending.Chunks) return;
        surface.Pending = null;
        surface.ReceivedRevision = revision;
        ApplyMesh(surface, pending.Vertices, pending.Colors);
        if (session.IsHost)
        {
            // Exactly two peers: the only remote peer is already the native writer, so echoing a
            // stale whole surface back could erase its next unsent collision. The host retains the
            // canonical surface for handover and future snapshots instead.
            surface.CanonicalRevision++;
        }
    }

    void ApplyMesh(Surface surface, Vector3[] vertices, Color32[] colors)
    {
        var mesh = surface.ColliderOnly ? surface.Collider == null ? null : surface.Collider.sharedMesh :
            surface.Filter == null ? null : surface.Filter.sharedMesh;
        if (mesh == null || mesh.vertexCount != vertices.Length) { Rejected++; return; }
        mesh.vertices = vertices;
        mesh.colors32 = colors ?? NoColors;
        mesh.RecalculateNormals();
        mesh.RecalculateBounds();
        if (surface.Collider != null)
        {
            surface.Collider.sharedMesh = null;
            surface.Collider.sharedMesh = mesh;
        }
        foreach (var native in natives)
        {
            if (surface.ColliderOnly || native.Component is not Deformable deform ||
                (deform.meshFilter != null ? deform.meshFilter : deform.GetComponent<MeshFilter>()) != surface.Filter) continue;
            // Native Deformable mutates these arrays in place. Its cache must not alias our
            // last-sent baseline, otherwise the next owner collision would be invisible to diffing.
            DeformVertices?.SetValue(deform, (Vector3[])vertices.Clone());
            DeformColors?.SetValue(deform, colors == null ? NoColors : (Color32[])colors.Clone());
            DeformDirty?.SetValue(deform, false);
        }
        surface.Mesh = mesh;
        surface.Last = vertices;
        surface.LastColors = colors;
        Applied++;
        VerticesApplied += vertices.Length;
        LastChangedMesh = surface.Key;
    }

    void UpdateWear()
    {
        foreach (var value in values)
            UpdateWearValue(value);
    }

    void UpdateWearValue(Wear value)
    {
        if (value.FrozenObject != null) { ContinueFrozenWear(value); return; }
        var current = value.Value.Value;
        if (!Finite(current)) { value.Value.Value = value.Last; Rejected++; return; }
        current = ClampWear(value, current);
        value.Value.Value = current;
        var delta = current - value.Last;
        if (!MayChange(value, delta, LocalWriter(value.Anchor))) { value.Value.Value = value.Last; delta = 0; }
        if (session.IsHost)
        {
            if (Mathf.Abs(delta) > WearEpsilon)
            {
                value.Total = ClampWear(value, value.Total + delta);
                value.Value.Value = value.Last = value.Total;
                value.Revision++;
                SendWearTotal(value);
            }
            else if (session.Now >= value.NextFull)
                SendWearTotal(value);
        }
        else if (!value.HasPending && Mathf.Abs(delta) > WearEpsilon)
        {
            if (Mathf.Abs(delta) > value.MaxDelta) { value.Value.Value = value.Last; Rejected++; return; }
            value.PendingDelta = delta;
            value.HasPending = true;
            value.SentSequence++;
            if (value.SentSequence == 0) value.SentSequence = 1;
            value.Last = current;
            Writer(value.Anchor, out value.PendingEpoch);
            value.NextRetry = 0;
        }
        if (!session.IsHost && value.HasPending && session.Now >= value.NextRetry)
            SendWearDelta(value);
    }

    void SendWearDelta(Wear value)
    {
        value.NextRetry = session.Now + ValuesInterval;
        var host = session.HostConnection;
        if (host == null || !host.Established) return;
        var message = session.BeginMessage(MessageType.DamageValues);
        message.WriteByte(0);
        message.WriteUInt(value.Id);
        message.WriteUInt(value.SentSequence);
        message.Write((uint)value.PendingEpoch, 16);
        message.WriteFloat(value.PendingDelta);
        if (session.Send(host, Channel.Control)) Sent++;
    }

    static uint GuestReceipt(Wear value, Connection peer)
    {
        if (!ReferenceEquals(value.GuestConnection[peer.Slot], peer))
        {
            value.GuestConnection[peer.Slot] = peer;
            value.GuestSequence[peer.Slot] = 0;
            value.RepairRetries[peer.Slot] = null;
        }
        return value.GuestSequence[peer.Slot];
    }

    void SendWearTotal(Wear value)
    {
        foreach (var peer in session.Connections)
        {
            if (!peer.Established || peer.Slot >= Protocol.MaxPlayers) continue;
            // Sequence numbers belong to a connection, never to the shared part. A
            // receipt for another guest must not discard this guest's pending wear.
            var message = session.BeginMessage(MessageType.DamageValues);
            message.WriteByte(1);
            message.WriteUInt(value.Id);
            message.WriteUInt(value.Revision);
            message.WriteUInt(GuestReceipt(value, peer));
            message.WriteFloat(value.Total);
            if (session.Send(peer, Channel.Control)) Sent++;
        }
        value.NextFull = session.Now + 5;
    }


    static NetObject WearRoot(NetObject anchor)
    {
        int depth = 0;
        while (anchor?.AttachedTo != null && depth++ < 16) anchor = anchor.AttachedTo;
        return anchor;
    }

    bool HasWear(NetObject obj)
    {
        if (obj == null) return false;
        foreach (var value in values) if (WearRoot(value.Anchor) == obj) return true;
        return false;
    }

    static void ClearFrozenWear(Wear value)
    {
        value.FrozenObject = null; value.FrozenHost = null; value.FrozenEpoch = 0; value.FrozenTail = 0;
    }

    void ContinueFrozenWear(Wear value)
    {
        if (value.FrozenObject == null || session.IsHost) return;
        if (value.FrozenHost != session.HostConnection || !CurrentSavePeer(value.FrozenHost)) return;
        if (!value.HasPending && Mathf.Abs(value.FrozenTail) > WearEpsilon)
        {
            // One outstanding delta plus one immutable tail is the entire journal.
            // Never recapture replica floats after the solver was frozen.
            var delta = value.FrozenTail; value.FrozenTail = 0;
            value.PendingDelta = delta; value.HasPending = true;
            value.SentSequence++; if (value.SentSequence == 0) value.SentSequence = 1;
            value.PendingEpoch = value.FrozenEpoch; value.NextRetry = 0;
            var unsent = value.Value.Value - value.Last;
            if (!Finite(unsent) || !MayChange(value, unsent, false)) unsent = 0;
            value.Last += delta; value.Value.Value = value.Last + unsent;
        }
        if (value.HasPending && session.Now >= value.NextRetry) SendWearDelta(value);
        if (!value.HasPending && Mathf.Abs(value.FrozenTail) <= WearEpsilon)
        {
            var actor = Writer(value.Anchor, out var epoch);
            if (actor != session.LocalSlot || epoch != value.FrozenEpoch) ClearFrozenWear(value);
        }
    }

    void Freezing(NetObject obj)
    {
        if (!Active || obj == null) return;
        foreach (var value in values)
        {
            if (WearRoot(value.Anchor) != obj || !LocalWriter(value.Anchor)) continue;
            UpdateWearValue(value);
            if (session.IsHost || value.FrozenObject != null) continue;
            var tail = value.Value.Value - value.Last;
            if (!Finite(tail) || Mathf.Abs(tail) > value.MaxDelta) { Rejected++; value.Value.Value = value.Last; tail = 0; }
            value.FrozenObject = obj; value.FrozenHost = session.HostConnection;
            Writer(value.Anchor, out value.FrozenEpoch); value.FrozenTail = tail;
            // The immutable journal now owns this tail. Remove it from the
            // native scratch value so an incoming total cannot preserve the
            // same positive repair a second time as newly unsent work.
            value.Value.Value = value.Last;
        }
    }

    public bool IsPhysicsWriterFreezeReady(NetObject obj)
    {
        if (!HasWear(obj)) return true;
        if (!Active) return false;
        foreach (var value in values)
        {
            if (value.FrozenObject != obj && WearRoot(value.Anchor) != obj) continue;
            if (value.FrozenObject == obj) ContinueFrozenWear(value);
            else UpdateWearValue(value); // A non-owner may have a legitimate repair awaiting its receipt.
            if (value.HasPending || Mathf.Abs(value.FrozenTail) > WearEpsilon) return false;
        }
        return true;
    }

    public bool IsPhysicsWriterDependencyReady(NetObject obj)
    {
        if (!HasWear(obj)) return true;
        if (!Active) return false;
        if (objects.EffectivePhysicsWriter(obj) != session.LocalSlot) return false;
        if (session.IsHost) return true; // The host owns the canonical additive ledger.
        if (!wearSeeds.TryGetValue(obj.Id, out var seed) || seed.Peer != session.HostConnection ||
            !CurrentSavePeer(seed.Peer) || seed.Actor != session.LocalSlot || seed.Epoch != obj.Owner.Seq) return false;
        foreach (var value in values)
            if (value.FrozenObject == obj && (value.HasPending || Mathf.Abs(value.FrozenTail) > WearEpsilon)) return false;
        return true;
    }

    void Preparing(NetObject obj, byte actor, ushort epoch)
    {
        if (!Active || !HasWear(obj)) return;
        if (actor == Ownership.NoOwner) actor = 0;
        if (session.IsHost)
        {
            if (wearSeeds.TryGetValue(obj.Id, out var same) && same.Actor == actor && same.Epoch == epoch) return;
            var seed = new WearSeed { Object = obj, Actor = actor, Epoch = epoch };
            seedSerial++; if (seedSerial == 0) seedSerial++;
            seed.Token = seedSerial;
            if (actor != session.LocalSlot)
                foreach (var peer in session.Connections) if (CurrentSavePeer(peer) && peer.Slot == actor) { seed.Peer = peer; break; }
            foreach (var value in values)
                if (WearRoot(value.Anchor) == obj)
                {
                    if (seed.Values.Count == MaxSeedValues) { Rejected++; return; }
                    seed.Values.Add(new SeedValue { Id = value.Id, Revision = value.Revision,
                        Receipt = seed.Peer == null ? 0 : GuestReceipt(value, seed.Peer), Total = value.Total });
                }
            wearSeeds[obj.Id] = seed;
            if (seed.Peer != null) SendWearSeed(seed);
        }
        else
            foreach (var value in values)
                if (value.FrozenObject == obj && !value.HasPending && Mathf.Abs(value.FrozenTail) <= WearEpsilon) ClearFrozenWear(value);
    }

    bool SendWearSeed(WearSeed seed)
    {
        seed.Retry = session.Now + .25;
        if (!CurrentSavePeer(seed.Peer)) return false;
        var writer = session.BeginMessage(MessageType.DamageValues);
        writer.WriteByte(4); writer.WriteByte(1); writer.WriteUInt(seed.Object.Id); writer.WriteByte(seed.Actor);
        writer.Write(seed.Epoch, 16); writer.WriteUInt(seed.Token); writer.WriteByte((byte)seed.Values.Count);
        foreach (var value in seed.Values)
        { writer.WriteUInt(value.Id); writer.WriteUInt(value.Revision); writer.WriteUInt(value.Receipt); writer.WriteFloat(value.Total); }
        return !writer.Overflow && session.Send(seed.Peer, Channel.Control);
    }

    bool SendWearSeedReceipt(WearSeed seed)
    {
        seed.Retry = session.Now + .25;
        if (!CurrentSavePeer(seed.Peer)) return false;
        var writer = session.BeginMessage(MessageType.DamageValues);
        writer.WriteByte(5); writer.WriteByte(1); writer.WriteUInt(seed.Object.Id); writer.WriteUInt(seed.Token);
        writer.WriteByte(seed.Actor); writer.Write(seed.Epoch, 16);
        return !writer.Overflow && session.Send(seed.Peer, Channel.Control);
    }

    static bool SameSeed(WearSeed a, WearSeed b)
    {
        if (a.Actor != b.Actor || a.Epoch != b.Epoch || a.Values.Count != b.Values.Count) return false;
        for (int i = 0; i < a.Values.Count; i++)
        {
            var x = a.Values[i]; var y = b.Values[i];
            if (x.Id != y.Id || x.Revision != y.Revision || x.Receipt != y.Receipt || x.Total != y.Total) return false;
        }
        return true;
    }

    void ReadWearSeed(Connection from, BitReader reader)
    {
        if (session.IsHost || from != session.HostConnection || !CurrentSavePeer(from)) { Rejected++; return; }
        var version = reader.ReadByte(); var id = reader.ReadUInt(); var actor = reader.ReadByte();
        var epoch = (ushort)reader.Read(16); var token = reader.ReadUInt(); int count = reader.ReadByte();
        var obj = registry.Find(id);
        if (reader.Overflow || version != 1 || actor != session.LocalSlot || token == 0 || count == 0 || count > MaxSeedValues ||
            reader.RemainingBits != count * 128 || obj == null || !HasWear(obj) ||
            epoch != obj.Owner.Seq && !Seq.IsNewer(epoch, obj.Owner.Seq) ||
            epoch == obj.Owner.Seq && objects.EffectivePhysicsWriter(obj) != actor) { Rejected++; return; }
        var seed = new WearSeed { Object = obj, Actor = actor, Epoch = epoch, Token = token, Peer = from };
        var seen = new HashSet<uint>();
        foreach (var value in values) if (WearRoot(value.Anchor) == obj) seen.Add(value.Id);
        if (seen.Count != count) { Rejected++; return; }
        for (int i = 0; i < count; i++)
        {
            var value = new SeedValue { Id = reader.ReadUInt(), Revision = reader.ReadUInt(), Receipt = reader.ReadUInt(), Total = reader.ReadFloat() };
            if (reader.Overflow || !seen.Remove(value.Id) || !byValue.TryGetValue(value.Id, out var native) ||
                !Finite(value.Total) || value.Total < native.Min || value.Total > native.Max) { Rejected++; return; }
            seed.Values.Add(value);
        }
        if (reader.Overflow || reader.RemainingBits != 0 || seen.Count != 0) { Rejected++; return; }
        if (wearSeeds.TryGetValue(id, out var previous))
        {
            if (previous.Peer != from || previous.Token == token && !SameSeed(previous, seed) ||
                previous.Token != token && unchecked((int)(token - previous.Token)) <= 0) { Rejected++; return; }
            if (previous.Token == token) { previous.Acknowledged = SendWearSeedReceipt(previous); return; }
        }
        // A newer ordinary host total may overtake a retried seed. Keep that
        // newer canonical value; the authenticated seed still proves this epoch.
        foreach (var value in seed.Values)
        {
            var native = byValue[value.Id];
            if (value.Revision >= native.ReceivedRevision) ApplyWearTotal(native, value.Revision, value.Receipt, value.Total);
        }
        wearSeeds[id] = seed; seed.Acknowledged = SendWearSeedReceipt(seed);
    }

    void ReadWearSeedReceipt(Connection from, BitReader reader)
    {
        if (!session.IsHost || !CurrentSavePeer(from) || reader.RemainingBits != 96) { Rejected++; return; }
        var version = reader.ReadByte(); var id = reader.ReadUInt(); var token = reader.ReadUInt();
        var actor = reader.ReadByte(); var epoch = (ushort)reader.Read(16);
        if (reader.Overflow || version != 1 || token == 0 || !wearSeeds.TryGetValue(id, out var seed) ||
            seed.Peer != from || seed.Token != token || seed.Actor != actor || actor != from.Slot || seed.Epoch != epoch)
        { Rejected++; return; }
        seed.Acknowledged = true;
    }

    void ContinueHandoff()
    {
        foreach (var value in values) if (value.FrozenObject != null) ContinueFrozenWear(value);
        foreach (var seed in wearSeeds.Values)
        {
            if (seed.Acknowledged || seed.Peer == null || session.Now < seed.Retry) continue;
            if (session.IsHost)
            {
                if (seed.Object.Owner.Seq == seed.Epoch && objects.EffectivePhysicsWriter(seed.Object) == seed.Actor) SendWearSeed(seed);
            }
            else if (seed.Peer == session.HostConnection) seed.Acknowledged = SendWearSeedReceipt(seed);
        }
    }

    void ApplyWearTotal(Wear value, uint revision, uint acknowledgement, float total)
    {
        var unsent = value.Value.Value - value.Last;
        if (!Finite(unsent) || !MayChange(value, unsent, LocalWriter(value.Anchor))) unsent = 0;
        if (value.HasPending && acknowledgement >= value.SentSequence)
        { value.HasPending = false; value.PendingDelta = 0; }
        value.Total = total; value.ReceivedRevision = revision;
        value.Last = total + (value.HasPending ? value.PendingDelta : 0);
        value.Value.Value = value.Last + unsent; ValuesApplied++;
    }

    void SendRepairRebase(Connection peer, Wear value, RepairRetry retry, ushort rejectedEpoch, ushort currentEpoch)
    {
        var writer = session.BeginMessage(MessageType.DamageValues);
        writer.WriteByte(6); writer.WriteByte(1); writer.WriteUInt(value.Id); writer.WriteUInt(retry.Sequence);
        writer.Write(rejectedEpoch, 16); writer.Write(currentEpoch, 16); writer.WriteUInt(value.Revision);
        writer.WriteFloat(retry.Delta); writer.WriteFloat(value.Total);
        if (!writer.Overflow && session.Send(peer, Channel.Control)) Sent++;
    }

    void ReadRepairRebase(Connection from, BitReader reader)
    {
        if (session.IsHost || from != session.HostConnection || !CurrentSavePeer(from) || reader.RemainingBits != 200)
        { Rejected++; return; }
        var version = reader.ReadByte(); var id = reader.ReadUInt(); var sequence = reader.ReadUInt();
        var rejectedEpoch = (ushort)reader.Read(16); var currentEpoch = (ushort)reader.Read(16);
        var revision = reader.ReadUInt(); var delta = reader.ReadFloat(); var total = reader.ReadFloat();
        if (reader.Overflow || version != 1 || sequence == 0 || !byValue.TryGetValue(id, out var value) ||
            !value.HasPending || sequence != value.SentSequence || rejectedEpoch != value.PendingEpoch ||
            !Seq.IsNewer(currentEpoch, rejectedEpoch) || !Finite(delta) || delta != value.PendingDelta ||
            !MayChange(value, delta, false) || !Finite(total) || total < value.Min || total > value.Max)
        { Rejected++; return; }
        // NOT_APPLIED is not an ordinary ACK. Preserve the immutable operation ID
        // and delta, rebase on a current host total, then resubmit in its epoch.
        if (revision >= value.ReceivedRevision) ApplyWearTotal(value, revision, 0, total);
        value.PendingEpoch = currentEpoch; value.NextRetry = 0;
        SendWearDelta(value);
    }

    bool CurrentSavePeer(Connection peer) => peer != null && peer.Established && !peer.Loading &&
        peer.Slot < Protocol.MaxPlayers && peer.Slot != session.LocalSlot && session.Connections.Contains(peer) &&
        session.Players[peer.Slot] != null && session.Players[peer.Slot].Id == peer.Id;

    bool SendSaveBarrier(Connection peer, byte mode, uint token)
    {
        if (peer == null || !peer.Established || token == 0) return false;
        var writer = session.BeginMessage(MessageType.DamageValues);
        writer.WriteByte(3); writer.WriteByte(1); writer.WriteByte(mode); writer.WriteUInt(token);
        return !writer.Overflow && session.Send(peer, Channel.Control);
    }

    bool FlushWearForSave()
    {
        // Native wear can change between the normal half-second polling ticks. A
        // barrier must sample that work and wait for its own canonical receipt.
        UpdateWear();
        foreach (var value in values)
            if (value.HasPending || Mathf.Abs(value.FrozenTail) > WearEpsilon || !Finite(value.Value.Value) || Mathf.Abs(value.Value.Value - value.Last) > WearEpsilon)
                return false;
        return true;
    }

    void ContinueGuestSave()
    {
        if (!Active || session.IsHost || guestSaveBarrier == 0 || session.Now < guestSaveRetry) return;
        guestSaveRetry = session.Now + .25;
        if (!FlushWearForSave()) return;
        // The native deltas were applied and acknowledged first. This receipt is
        // on the same ordered reliable channel; no delta is replayed by the gate.
        if (SendSaveBarrier(session.HostConnection, 1, guestSaveBarrier)) guestSaveBarrier = 0;
    }

    void ReadSaveBarrier(Connection from, BitReader reader)
    {
        if (!CurrentSavePeer(from) || reader.Overflow || reader.RemainingBits != 48) { Rejected++; return; }
        var version = reader.ReadByte(); var mode = reader.ReadByte(); var token = reader.ReadUInt();
        if (version != 1 || mode > 2 || token == 0 || reader.Overflow || reader.RemainingBits != 0) { Rejected++; return; }
        if (session.IsHost)
        {
            if (mode == 1 && token == saveBarrier && savePeers.ContainsKey(from)) savePeers[from] = true;
            else Rejected++;
            return;
        }
        if (from != session.HostConnection || mode == 1) { Rejected++; return; }
        if (mode == 2)
        {
            if (guestSaveBarrier == token) { guestSaveBarrier = 0; guestSaveRetry = 0; }
            return;
        }
        if (guestSaveBarrier != token) { guestSaveBarrier = token; guestSaveRetry = 0; }
        ContinueGuestSave();
    }

    public bool PrepareNativeSave()
    {
        if (session == null || session.State != SessionState.Connected) return true;
        if (!session.IsHost || !ready || !FlushWearForSave()) return false;
        bool started = saveBarrier == 0;
        if (started)
        {
            saveSerial++; if (saveSerial == 0) saveSerial++;
            saveBarrier = saveSerial; saveRetry = 0; savePeers.Clear();
        }
        var removed = new List<Connection>();
        foreach (var peer in savePeers.Keys) if (!CurrentSavePeer(peer)) removed.Add(peer);
        foreach (var peer in removed) savePeers.Remove(peer);
        bool joined = false;
        foreach (var peer in session.Connections)
            if (CurrentSavePeer(peer) && !savePeers.ContainsKey(peer)) { savePeers.Add(peer, false); joined = true; }
        if (joined && !started)
        {
            // A new connection in a reused slot must answer a new token. An ACK
            // addressed to the departed instance cannot authorize this save.
            saveSerial++; if (saveSerial == 0) saveSerial++;
            saveBarrier = saveSerial; saveRetry = 0;
            foreach (var peer in session.Connections) if (savePeers.ContainsKey(peer)) savePeers[peer] = false;
        }
        bool complete = true;
        foreach (var pair in savePeers) if (!pair.Value) complete = false;
        if (!complete && session.Now >= saveRetry)
        {
            saveRetry = session.Now + .25;
            foreach (var pair in savePeers) if (!pair.Value) SendSaveBarrier(pair.Key, 0, saveBarrier);
        }
        // Keep a completed attempt latched while neighboring asynchronous save
        // gates settle. The native save boundary or cancellation clears it.
        return complete;
    }

    public void CancelSavePreparation()
    {
        if (session != null && session.IsHost && saveBarrier != 0)
            foreach (var peer in savePeers.Keys) if (CurrentSavePeer(peer)) SendSaveBarrier(peer, 2, saveBarrier);
        saveBarrier = guestSaveBarrier = 0;
        saveRetry = guestSaveRetry = 0;
        savePeers.Clear();
    }

    void ReadWear(Connection from, BitReader reader)
    {
        var kind = reader.ReadByte();
        if (kind == 3) { ReadSaveBarrier(from, reader); return; }
        if (kind == 4) { ReadWearSeed(from, reader); return; }
        if (kind == 5) { ReadWearSeedReceipt(from, reader); return; }
        if (kind == 6) { ReadRepairRebase(from, reader); return; }
        var id = reader.ReadUInt();
        var sequence = reader.ReadUInt();
        if (kind == 2) { ReadRepair(from, reader, id, sequence); return; }
        if (!byValue.TryGetValue(id, out var value)) { Rejected++; return; }
        if (session.IsHost && kind == 0)
        {
            var epoch = (ushort)reader.Read(16);
            var delta = reader.ReadFloat();
            var owner = Writer(value.Anchor, out var ownerEpoch);
            if (reader.Overflow || !Finite(delta) || Mathf.Abs(delta) > value.MaxDelta || sequence == 0 ||
                from.Slot == session.LocalSlot || from.Slot >= Protocol.MaxPlayers || !session.Connections.Contains(from))
            { Rejected++; return; }
            if (sequence <= GuestReceipt(value, from))
            { SendWearTotal(value); return; }
            var retry = value.RepairRetries[from.Slot];
            // Stop-and-wait permits one unresolved repair per connection/value.
            // A changed payload or a future ID cannot replace that operation.
            if (retry != null && (retry.Sequence != sequence || retry.Delta != delta)) { Rejected++; return; }
            if (retry != null && epoch != ownerEpoch && !Seq.IsNewer(ownerEpoch, epoch)) { Rejected++; return; }
            if (epoch != ownerEpoch && MayChange(value, delta, false) && Seq.IsNewer(ownerEpoch, epoch))
            {
                if (retry == null) value.RepairRetries[from.Slot] = retry = new RepairRetry { Sequence = sequence, Delta = delta };
                Rejected++; SendRepairRebase(from, value, retry, epoch, ownerEpoch); return;
            }
            if (epoch != ownerEpoch || !MayChange(value, delta, from.Slot == owner))
            {
                // A handover can overtake an in-flight delta. Acknowledge rejection as well, so
                // the former writer can discard that pending delta and keep sending future repairs.
                value.GuestSequence[from.Slot] = sequence;
                value.RepairRetries[from.Slot] = null;
                Rejected++;
                SendWearTotal(value);
                return;
            }
            value.GuestSequence[from.Slot] = sequence;
            value.RepairRetries[from.Slot] = null;
            // Include an unsampled host repair before committing the guest's wear delta.
            var local = value.Value.Value - value.Last;
            if (Finite(local) && MayChange(value, local, owner == session.LocalSlot)) value.Total += local;
            value.Total = ClampWear(value, value.Total + delta);
            value.Value.Value = value.Last = value.Total;
            value.Revision++;
            ValuesApplied++;
            SendWearTotal(value);
        }
        else if (!session.IsHost && kind == 1)
        {
            var acknowledgement = reader.ReadUInt();
            var total = reader.ReadFloat();
            if (reader.Overflow || !Finite(total) || total < value.Min || total > value.Max || sequence < value.ReceivedRevision)
            { Rejected++; return; }
            ApplyWearTotal(value, sequence, acknowledgement, total);
        }
        else Rejected++;
    }

    void RequestRepair(Native item)
    {
        repairSequence++;
        if (repairSequence == 0) repairSequence = 1;
        RepairsRequested++;
        if (session.IsHost) RouteRepair(item, session.LocalSlot, repairSequence);
        else SendRepair(item, session.LocalSlot, repairSequence, false);
    }

    void SendRepair(Native item, byte origin, uint sequence, bool command)
    {
        Writer(item.Anchor, out var epoch);
        var message = session.BeginMessage(MessageType.DamageValues);
        message.WriteByte(2);
        message.WriteUInt(item.Id);
        message.WriteUInt(sequence);
        message.WriteByte(origin);
        message.WriteByte(command ? (byte)1 : (byte)0);
        message.Write((uint)epoch, 16);
        if (session.IsHost) session.Broadcast(Channel.Control);
        else session.Send(session.HostConnection, Channel.Control);
        Sent++;
    }

    void RouteRepair(Native item, byte origin, uint sequence)
    {
        if (sequence <= item.RepairSequence[origin]) return;
        item.RepairSequence[origin] = sequence;
        if (LocalWriter(item.Anchor))
        {
            ((CarDamage)item.Component).repair = true;
            RepairsApplied++;
        }
        else SendRepair(item, origin, sequence, true);
    }

    void ReadRepair(Connection from, BitReader reader, uint id, uint sequence)
    {
        var origin = reader.ReadByte();
        var command = reader.ReadByte();
        var epoch = (ushort)reader.Read(16);
        if (reader.Overflow || origin >= Protocol.MaxPlayers || sequence == 0 || !byNative.TryGetValue(id, out var item) ||
            item.Component is not CarDamage damage || command > 1)
        { Rejected++; return; }
        Writer(item.Anchor, out var currentEpoch);
        if (session.IsHost)
        {
            if (command != 0 || origin != from.Slot) { Rejected++; return; }
            // A repair is safe across a lease change: the host selects the current writer here.
            RouteRepair(item, origin, sequence);
        }
        else
        {
            if (command != 1 || epoch != currentEpoch || !LocalWriter(item.Anchor)) { Rejected++; return; }
            if (sequence <= item.RepairSequence[origin]) return;
            item.RepairSequence[origin] = sequence;
            damage.repair = true;
            RepairsApplied++;
        }
    }

    static uint MeshHash(Vector3[] vertices, Color32[] colors)
    {
        var hash = 2166136261u;
        foreach (var point in vertices)
        {
            hash = unchecked((hash ^ (uint)point.x.GetHashCode()) * 16777619u);
            hash = unchecked((hash ^ (uint)point.y.GetHashCode()) * 16777619u);
            hash = unchecked((hash ^ (uint)point.z.GetHashCode()) * 16777619u);
        }
        if (colors != null)
            foreach (var color in colors)
            {
                var packed = (uint)color.r | (uint)color.g << 8 | (uint)color.b << 16 | (uint)color.a << 24;
                hash = unchecked((hash ^ packed) * 16777619u);
            }
        return hash;
    }


    public void Dump(TextWriter writer)
    {
        writer.WriteLine(DebugStatus);
        foreach (var native in natives)
            if (native.Component != null) writer.WriteLine("N\t" + native.Id.ToString("x8") + "\t" + native.Component.GetType().Name + "\tanchor=" + native.Anchor.Id.ToString("x8") + "\tsuppressed=" + native.Suppressed);
        foreach (var surface in surfaces)
        {
            double sumX = 0, sumY = 0, sumZ = 0;
            for (var i = 0; i < surface.Last.Length; i++) { sumX += surface.Last[i].x; sumY += surface.Last[i].y; sumZ += surface.Last[i].z; }
            writer.WriteLine("M\t" + surface.Id.ToString("x8") + "\t" + surface.Source.Component.GetType().Name + "\t" +
                surface.Last.Length + "\thash=" + MeshHash(surface.Last, surface.LastColors).ToString("x8") + "\t" + sumX.ToString("R", Inv) + "\t" + sumY.ToString("R", Inv) + "\t" + sumZ.ToString("R", Inv) + "\t" + surface.Key);
        }
        foreach (var value in values)
            writer.WriteLine("W\t" + value.Id.ToString("x8") + "\t" + value.Value.Value.ToString("R", Inv) + "\t" + value.Key +
                "\tpending=" + value.HasPending + ":" + value.SentSequence + ":" + value.PendingEpoch + ":" + value.PendingDelta.ToString("R", Inv) +
                "\tfrozen=" + (value.FrozenObject == null ? 0 : value.FrozenObject.Id) + ":" + value.FrozenEpoch + ":" + value.FrozenTail.ToString("R", Inv));
        foreach (var seed in wearSeeds.Values)
            writer.WriteLine("WS\t" + seed.Object.Id.ToString("x8") + "\tactor=" + seed.Actor + "\tepoch=" + seed.Epoch +
                "\ttoken=" + seed.Token + "\tack=" + seed.Acknowledged + "\tvalues=" + seed.Values.Count);
    }
}

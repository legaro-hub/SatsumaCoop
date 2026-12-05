using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using HutongGames.PlayMaker;
using HutongGames.PlayMaker.Actions;
using MSCCoop.Net;
using MSCLoader;
using UnityEngine;

namespace MSCCoop;

// Only native presentation targets from the installed scene are catalogued.
// This module never writes rpm, fuel, wear, a clock FSM, a save or a native input.
sealed class VehicleInstrumentSync(ObjectRegistry registry, ObjectSync objects)
{
    const byte Rotation = 0, Position = 1, Text = 2, Lamp = 3;
    public const int MaxEntries = 16, MaxText = 24;
    const int MaxVehicles = 12, MaxChannels = 96;
    sealed class Spec(string vehicle, string anchor, string relative, byte kind)
    { public readonly string Vehicle = vehicle, Anchor = anchor, Relative = relative; public readonly byte Kind = kind; }
    // Extracted from vehicle-instruments-native-profile/targets.json: 92 native
    // FSMs, zero decode errors. OdometerSync owns persisted counters and their drums.
    static readonly Spec[] Specs = {
        new Spec("KEKMET(350-400psi)", "", "LOD/Dashboard/Gauges/Temp/needle_small", Rotation),
        new Spec("SATSUMA(557kg, 248)", "extra gauges(xxxxx)", "PivotOilPress/needle", Rotation),
        new Spec("GIFU(750/450psi)", "", "LOD/Dashboard/Gauges/Speedometer/needle", Rotation),
        new Spec("SATSUMA(557kg, 248)", "dashboard meters(Clone)", "Gauges/Speedometer/needle_large", Rotation),
        new Spec("SATSUMA(557kg, 248)", "clock gauge(Clone)", "ClockCar/minute/needle_minute", Rotation),
        new Spec("SATSUMA(557kg, 248)", "clock gauge(Clone)", "ClockCar/hour/needle_hour", Rotation),
        new Spec("GIFU(750/450psi)", "", "LOD/Dashboard/Gauges/Air Pressure/needle", Rotation),
        new Spec("RCO_RUSCKO12(270)", "", "LOD/Dashboard/Gauges/NeedleFuel/Needle", Rotation),
        new Spec("FERNDALE(1630kg)", "", "LOD/Dashboard/Gauges/NeedleTemp/Needle", Position),
        new Spec("JONNEZ ES(Clone)", "", "LOD/Suspension/Steering/SteeringPivot/Gauge/Speedometer/Needle", Rotation),
        new Spec("GIFU(750/450psi)", "", "LOD/Dashboard/Gauges/Tachometer/needle", Rotation),
        new Spec("SATSUMA(557kg, 248)", "fuel mixture gauge(xxxxx)", "mesh/AirFuel/Pivot", Rotation),
        new Spec("SATSUMA(557kg, 248)", "fuel mixture gauge(xxxxx)", "mesh/AirFuel/LCD", Text),
        new Spec("SATSUMA(557kg, 248)", "dashboard meters(Clone)", "Gauges/Temp/needle_small", Rotation),
        new Spec("FERNDALE(1630kg)", "", "LOD/Dashboard/Gauges/NeedleFuel/Needle", Position),
        new Spec("SATSUMA(557kg, 248)", "extra gauges(xxxxx)", "PivotWaterPress/needle", Rotation),
        new Spec("GIFU(750/450psi)", "", "LOD/Dashboard/Gauges/Clock/hour/needle_hour", Rotation),
        new Spec("GIFU(750/450psi)", "", "LOD/Dashboard/Gauges/Clock/minute/needle_minute", Rotation),
        new Spec("FERNDALE(1630kg)", "", "LOD/Dashboard/Gauges/Tachometer/Pivot/needle", Rotation),
        new Spec("SATSUMA(557kg, 248)", "dashboard meters(Clone)", "Gauges/Fuel/needle_small", Rotation),
        new Spec("HAYOSIKO(1500kg, 250)", "", "LOD/Dashboard/Gauges/NeedleSpeedometer/Needle", Rotation),
        new Spec("GIFU(750/450psi)", "", "LOD/Dashboard/Gauges/Fuel/needle", Rotation),
        new Spec("FERNDALE(1630kg)", "", "LOD/Dashboard/Gauges/NeedleSpeedometer/Needle", Position),
        new Spec("KEKMET(350-400psi)", "", "LOD/Dashboard/Gauges/Fuel/needle_small", Rotation),
        new Spec("HAYOSIKO(1500kg, 250)", "", "LOD/Dashboard/Gauges/NeedleTemp/Needle", Rotation),
        new Spec("COMBINE(350-400psi)", "", "LOD/Dashboard/Gauges/Speedometer/needle_large", Rotation),
        new Spec("KEKMET(350-400psi)", "", "LOD/Dashboard/Gauges/Tachometer/needle_large", Rotation),
        new Spec("SATSUMA(557kg, 248)", "tachometer(xxxx2)", "Pivot/GFX/NeedlePivot/tachometer_needle", Rotation),
        new Spec("GIFU(750/450psi)", "", "LOD/Dashboard/Gauges/Temp/needle", Rotation),
        new Spec("GIFU(750/450psi)", "", "LOD/ShitTank/LitreGauge/needle_large", Rotation),
        new Spec("HAYOSIKO(1500kg, 250)", "", "LOD/Dashboard/Gauges/NeedleFuel/Needle", Rotation),
        new Spec("RCO_RUSCKO12(270)", "", "LOD/Dashboard/Gauges/NeedleSpeedometer/Needle", Rotation),
        new Spec("SATSUMA(557kg, 248)", "extra gauges(xxxxx)", "PivotVolt/needle", Rotation),
        new Spec("SATSUMA(557kg, 248)", "tachometer(xxxx1)", "Pivot/GFX/NeedlePivot/tachometer_needle", Rotation),
        new Spec("RCO_RUSCKO12(270)", "", "LOD/Dashboard/Gauges/NeedleTemp/Needle", Rotation),
        new Spec("SATSUMA(557kg, 248)", "dashboard meters(Clone)", "Warnings/Indicators/BlinkRight", Lamp),
        new Spec("SATSUMA(557kg, 248)", "dashboard meters(Clone)", "Warnings/Indicators/BlinkLeft", Lamp),
        new Spec("SATSUMA(557kg, 248)", "dashboard meters(Clone)", "Warnings/HiBeam", Lamp),
        new Spec("SATSUMA(557kg, 248)", "dashboard meters(Clone)", "Warnings/Oil", Lamp),
    };
    public struct InstrumentState
    { public uint Id; public byte Kind; public float A, B, C, D; public string Value; }
    sealed class Entry
    {
        public uint Id; public byte Kind; public string Label;
        public Transform Source, Anchor; public TextMesh MeshText;
        public Renderer Renderer; public bool WasVisible; public GameObject Copy;
        public InstrumentState Target; public bool HasTarget, Displayed; public byte Actor;
        public Quaternion DisplayRotation; public Vector3 DisplayPosition;
        public readonly uint[] LastSequence = new uint[Protocol.MaxPlayers];
    }
    sealed class Profile
    {
        public NetObject Vehicle; public string NativeName; public GameObject Root;
        public readonly List<Entry> Entries = new(); public readonly Dictionary<uint, Entry> ById = new();
        public readonly InstrumentState[] SendBuffer = new InstrumentState[MaxEntries];
        public bool Proxy; public double ReceiveWindow; public int ReceiveCount;
    }
    // These six native writers run in LateUpdate too. Suppress only their
    // presentation write on a proxy, regardless of MonoBehaviour update order.
    sealed class LateSpec(string vehicle, string relative, string fsm, string state, int index, byte kind)
    { public readonly string Vehicle=vehicle, Relative=relative, Fsm=fsm, State=state; public readonly int Index=index; public readonly byte Kind=kind; }
    static readonly LateSpec[] LateSpecs = {
        new LateSpec("FERNDALE(1630kg)", "LOD/Dashboard/Gauges/NeedleTemp", "Temp", "Speed", 3, Position),
        new LateSpec("FERNDALE(1630kg)", "LOD/Dashboard/Gauges/NeedleFuel", "Temp", "Speed", 3, Position),
        new LateSpec("FERNDALE(1630kg)", "LOD/Dashboard/Gauges/Tachometer/Pivot", "RPM", "State 1", 3, Rotation),
        new LateSpec("FERNDALE(1630kg)", "LOD/Dashboard/Gauges/NeedleSpeedometer", "Speed", "Speed", 4, Position),
        new LateSpec("GIFU(750/450psi)", "LOD/Dashboard/Gauges/Clock", "Time", "Set time 2", 0, Rotation),
        new LateSpec("GIFU(750/450psi)", "LOD/Dashboard/Gauges/Clock", "Time", "Set time 2", 1, Rotation),
    };
    sealed class NativeVisualGuard(VehicleInstrumentSync owner, Profile profile, FsmStateAction original) : FsmStateAction
    {
        public FsmStateAction Original => original;
        public override void Init(FsmState state) { base.Init(state); original.Init(state); }
        // All exact guarded actions are everyFrame=true SetRotation/SetPosition.
        // Neither action caches a transform or completes in OnEnter in that mode.
        public override void OnEnter() { if (!owner.Active || !profile.Proxy) original.OnEnter(); }
        public override void OnUpdate() { if (!owner.Active || !profile.Proxy) original.OnUpdate(); }
        public override void OnLateUpdate() { if (!owner.Active || !profile.Proxy) original.OnLateUpdate(); }
        public override void OnExit() { original.OnExit(); }
    }
    sealed class SavedWriter { public PlayMakerFSM Fsm; public FsmState State; public FsmStateAction[] Original; }
    readonly List<SavedWriter> nativeWriters = new();
    readonly Dictionary<uint, Profile> profiles = new();
    Session session; bool ready; uint sequence; double nextSend, nextDiscover;
    public int Sent { get; private set; }
    public int Applied { get; private set; }
    public int Rejected { get; private set; }
    public int Unknown { get; private set; }
    public int Channels { get { int n = 0; foreach (var p in profiles.Values) n += p.Entries.Count; return n; } }
    bool Active => ready && session != null && session.State == SessionState.Connected;
    public string DebugStatus => "Приборы: транспорт=" + profiles.Count + "; показаний=" + Channels + "; передано=" + Sent + "; применено=" + Applied + "; отклонено=" + Rejected + "; неизвестно=" + Unknown;
    public void Attach(Session value) { Detach(); session = value; session.MessageReceived += Receive; Sent = Applied = Rejected = Unknown = 0; }
    public void Detach() { if (session != null) session.MessageReceived -= Receive; Cleanup(); session = null; }
    public void OnLevelLoaded() => Cleanup();
    public void OnGameReady() { if (session == null) return; ready = true; Discover(); }
    void Cleanup()
    {
        foreach (var p in profiles.Values) { SetProxy(p, false); if (p.Root != null) UnityEngine.Object.Destroy(p.Root); }
        for (int i=nativeWriters.Count-1;i>=0;i--)
        {
            var saved=nativeWriters[i];if(saved.Fsm==null)continue;
            var active=saved.State.ActiveActions;
            for(int j=0;j<active.Count;j++)if(active[j] is NativeVisualGuard guard)
            {
                var original=guard.Original;original.Active=guard.Active;original.Entered=guard.Entered;original.Finished=guard.Finished;active[j]=original;
            }
            saved.State.Actions=saved.Original;
        }
        nativeWriters.Clear(); profiles.Clear(); ready = false; nextSend = nextDiscover = 0; sequence = 0;
    }
    byte Writer(Profile p) => objects.Registry.Find(p.Vehicle.Id) != p.Vehicle ? Ownership.NoOwner : objects.EffectivePhysicsWriter(p.Vehicle);
    static string NativeName(string name) => name == "JONNEZ ES COOP 2" || name == "JONNEZ ES COOP 3" ? "JONNEZ ES(Clone)" : name;
    static bool KnownVehicle(string name) { foreach (var s in Specs) if (s.Vehicle == name) return true; return false; }
    void Discover()
    {
        if (!Active) return;
        foreach (var obj in registry.Objects)
        {
            if (obj.Go == null || !obj.IsVehicle || !KnownVehicle(NativeName(obj.Go.name))) continue;
            if (!profiles.TryGetValue(obj.Id, out var p))
            {
                if (profiles.Count >= MaxVehicles) break;
                p = new Profile { Vehicle = obj, NativeName = NativeName(obj.Go.name), Root = new GameObject("SatsumaCoopInstrumentVisuals") };
                p.Root.transform.parent = obj.Go.transform; p.Root.transform.localPosition = Vector3.zero; p.Root.transform.localRotation = Quaternion.identity;
                profiles.Add(obj.Id, p);
            }
            foreach (var spec in Specs)
            {
                if (spec.Vehicle != p.NativeName) continue;
                Transform anchor = obj.Go.transform;
                if (spec.Anchor.Length != 0)
                {
                    anchor = null;
                    foreach (var part in registry.Objects) if (part.Go != null && part.Go.name == spec.Anchor)
                    { anchor = part.Go.transform; if (part.Go.activeSelf) break; }
                }
                if (anchor == null) continue;
                string label = spec.Anchor + "/" + spec.Relative;
                uint id = Fnv.Hash32("instrument:" + obj.Key + "/" + label + "/" + spec.Kind);
                var target = spec.Relative.Length == 0 ? anchor : anchor.Find(spec.Relative);
                if (target == null || target.GetComponent<Rigidbody>() != null || target.GetComponent<Collider>() != null) continue;
                p.ById.TryGetValue(id, out var previous);
                if (previous != null && previous.Source == target) continue;
                if (previous != null)
                {
                    if (previous.Renderer != null) previous.Renderer.enabled = previous.WasVisible;
                    if (previous.Copy != null) UnityEngine.Object.Destroy(previous.Copy);
                    p.ById.Remove(id); p.Entries.Remove(previous);
                }
                if (p.Entries.Count >= MaxChannels) continue;
                var e = new Entry { Id = id, Kind = spec.Kind, Label = label, Source = target, Anchor = anchor };
                if (e.Kind == Text) { e.MeshText = target.GetComponent<TextMesh>(); if (e.MeshText == null) continue; }
                if (e.Kind == Lamp)
                {
                    var filter = target.GetComponent<MeshFilter>(); e.Renderer = target.GetComponent<MeshRenderer>();
                    if (filter == null || filter.sharedMesh == null || e.Renderer == null) continue;
                    e.WasVisible = e.Renderer.enabled;
                    // A mesh-only replica can show an authoritative lamp without
                    // enabling the guest's electrical FSM or any inactive LOD.
                    e.Copy = new GameObject("Lamp " + id); e.Copy.layer = target.gameObject.layer;
                    e.Copy.transform.parent = p.Root.transform; e.Copy.AddComponent<MeshFilter>().sharedMesh = filter.sharedMesh;
                    e.Copy.AddComponent<MeshRenderer>().sharedMaterials = e.Renderer.sharedMaterials; e.Copy.SetActive(false);
                }
                if (previous != null) Array.Copy(previous.LastSequence, e.LastSequence, e.LastSequence.Length);
                p.Entries.Add(e); p.ById.Add(id, e);
                if (p.Proxy && e.Renderer != null) e.Renderer.enabled = false;
            }
            GuardLateWriters(p);
        }
    }
    void GuardLateWriters(Profile profile)
    {
        foreach(var spec in LateSpecs)
        {
            if(spec.Vehicle!=profile.NativeName||profile.Vehicle.Go==null)continue;
            var at=profile.Vehicle.Go.transform.Find(spec.Relative);if(at==null)continue;
            PlayMakerFSM fsm=null;
            foreach(var candidate in at.GetComponents<PlayMakerFSM>())if(candidate.FsmName==spec.Fsm){fsm=candidate;break;}
            // Inactive/unstarted LODs are retried by normal discovery; never run one.
            if(fsm==null||!fsm.Fsm.Started)continue;
            var state=fsm.GetState(spec.State);if(state==null||state.Actions==null||state.Actions.Length<=spec.Index)continue;
            var original=state.Actions[spec.Index];if(original is NativeVisualGuard)continue;
            FsmOwnerDefault target;
            if(spec.Kind==Rotation&&original is SetRotation rotation&&rotation.everyFrame&&rotation.lateUpdate)target=rotation.gameObject;
            else if(spec.Kind==Position&&original is SetPosition position&&position.everyFrame&&position.lateUpdate)target=position.gameObject;
            else continue;
            var go=fsm.Fsm.GetOwnerDefaultTarget(target);if(go==null)continue;
            bool known=false;foreach(var e in profile.Entries)if(e.Kind==spec.Kind&&e.Source==go.transform){known=true;break;}
            if(!known)continue;
            bool saved=false;foreach(var item in nativeWriters)if(item.State==state){saved=true;break;}
            if(!saved)nativeWriters.Add(new SavedWriter{Fsm=fsm,State=state,Original=state.Actions});
            var changed=(FsmStateAction[])state.Actions.Clone();
            var guard=new NativeVisualGuard(this,profile,original){Enabled=original.Enabled};guard.Init(state);
            guard.Active=original.Active;guard.Entered=original.Entered;guard.Finished=original.Finished;
            changed[spec.Index]=guard;state.Actions=changed;ReplaceActive(state,original,guard);
        }
    }
    // PlayMaker caches active actions separately from State.Actions. A hot
    // wrapper must replace that exact reference too without re-entering the FSM.
    static void ReplaceActive(FsmState state,FsmStateAction original,FsmStateAction replacement)
    {
        var active=state.ActiveActions;for(int i=0;i<active.Count;i++)if(ReferenceEquals(active[i],original))active[i]=replacement;
    }
    void SetProxy(Profile p, bool value)
    {
        if (p.Proxy == value) return; p.Proxy = value;
        foreach (var e in p.Entries)
        {
            if (e.Renderer != null)
            {
                if (value) { e.WasVisible = e.Renderer.enabled; e.Renderer.enabled = false; }
                else e.Renderer.enabled = e.WasVisible;
            }
            if (!value) { e.HasTarget = e.Displayed = false; if (e.Copy != null) e.Copy.SetActive(false); }
        }
    }
    static bool Finite(float value) => !float.IsNaN(value) && !float.IsInfinity(value);
    public static bool ValidState(InstrumentState s)
    {
        if (s.Id == 0 || s.Kind > Lamp) return false;
        if (s.Kind == Text)
        {
            if (s.Value == null || s.Value.Length > MaxText) return false;
            foreach (char c in s.Value) if (char.IsControl(c) || char.IsSurrogate(c)) return false;
            return true;
        }
        if (!Finite(s.A) || !Finite(s.B) || !Finite(s.C) || !Finite(s.D)) return false;
        if (s.Kind == Rotation) { float n = s.A*s.A+s.B*s.B+s.C*s.C+s.D*s.D; return n >= .5f && n <= 2; }
        if (s.Kind == Position) return Math.Abs(s.A) <= 50 && Math.Abs(s.B) <= 50 && Math.Abs(s.C) <= 50;
        return s.A == 0 || s.A == 1;
    }
    static bool Visible(Entry e)
    {
        if (e.Source == null || e.Renderer == null || !e.Renderer.enabled) return false;
        for (var at = e.Source; at != null; at = at.parent)
        {
            if (!at.gameObject.activeSelf && at.name != "LOD" && !at.name.StartsWith("LOD_", StringComparison.Ordinal)) return false;
            if (at == e.Anchor) break;
        }
        return true;
    }
    static bool Capture(Entry e, out InstrumentState state)
    {
        state = new InstrumentState { Id = e.Id, Kind = e.Kind };
        if (e.Source == null) return false;
        if (e.Kind == Rotation) { var q = e.Source.localRotation; state.A=q.x; state.B=q.y; state.C=q.z; state.D=q.w; }
        else if (e.Kind == Position) { var v = e.Source.localPosition; state.A=v.x; state.B=v.y; state.C=v.z; }
        else if (e.Kind == Text) { if (e.MeshText == null) return false; state.Value = e.MeshText.text; }
        else state.A = Visible(e) ? 1 : 0;
        return ValidState(state);
    }
    public void Update()
    {
        if (!Active) return;
        if (session.Now >= nextDiscover) { nextDiscover = session.Now + 2; Discover(); }
        foreach (var p in profiles.Values) SetProxy(p, Writer(p) != session.LocalSlot || !objects.IsPhysicsWriterReady(p.Vehicle));
        if (session.Now < nextSend) return; nextSend = session.Now + .05;
        foreach (var p in profiles.Values)
        {
            if (p.Proxy || p.Vehicle.Go == null) continue;
            int count = 0;
            foreach (var e in p.Entries)
            {
                if (!Capture(e, out var state)) continue;
                p.SendBuffer[count++] = state;
                if (count == MaxEntries) { Send(p, session.LocalSlot, NextSequence(), p.SendBuffer, count); count = 0; }
            }
            if (count != 0) Send(p, session.LocalSlot, NextSequence(), p.SendBuffer, count);
        }
    }
    uint NextSequence() { sequence++; if (sequence == 0) sequence++; return sequence; }
    public static void WritePacket(BitWriter w, uint id, byte actor, uint revision, InstrumentState[] states, int count)
    {
        w.WriteByte(1); w.WriteUInt(id); w.WriteByte(actor); w.WriteUInt(revision); w.WriteByte((byte)count);
        for (int i=0;i<count;i++)
        {
            var s=states[i]; w.WriteUInt(s.Id); w.WriteByte(s.Kind);
            if (s.Kind == Text) w.WriteString(s.Value, MaxText);
            else if (s.Kind == Lamp) w.WriteByte((byte)s.A);
            else { w.WriteFloat(s.A); w.WriteFloat(s.B); w.WriteFloat(s.C); if(s.Kind==Rotation)w.WriteFloat(s.D); }
        }
    }
    void Send(Profile p, byte actor, uint revision, InstrumentState[] states, int count, Connection except = null)
    {
        var w=session.BeginMessage(MessageType.VehicleInstruments); WritePacket(w,p.Vehicle.Id,actor,revision,states,count);
        if (w.Overflow) { Rejected++; return; } session.Broadcast(Channel.State,except); Sent++;
    }
    public static bool TryReadPacket(BitReader r, out uint id, out byte actor, out uint revision, out InstrumentState[] states)
    {
        byte version=r.ReadByte();id=r.ReadUInt();actor=r.ReadByte();revision=r.ReadUInt();int count=r.ReadByte();states=null;
        if (r.Overflow||version!=1||id==0||actor>=Protocol.MaxPlayers||revision==0||count==0||count>MaxEntries)return false;
        var result=new InstrumentState[count];
        for(int i=0;i<count;i++)
        {
            var s=new InstrumentState{Id=r.ReadUInt(),Kind=r.ReadByte()};
            if(s.Kind> Lamp)return false;
            if(s.Kind==Text)s.Value=r.ReadString(MaxText);
            else if(s.Kind==Lamp)s.A=r.ReadByte();
            else {s.A=r.ReadFloat();s.B=r.ReadFloat();s.C=r.ReadFloat();if(s.Kind==Rotation)s.D=r.ReadFloat();}
            if(r.Overflow||!ValidState(s))return false;
            for(int j=0;j<i;j++)if(result[j].Id==s.Id)return false;
            result[i]=s;
        }
        if(r.Overflow||r.RemainingBits>7)return false;
        states=result;return true;
    }
    public static bool Newer(uint value,uint previous)=>value!=0&&(previous==0||unchecked((int)(value-previous))>0);
    public void Receive(Connection from, MessageType type, BitReader r)
    {
        if(type!=MessageType.VehicleInstruments)return;
        if(!Active||from==null||!from.Established||!TryReadPacket(r,out var id,out var actor,out var revision,out var states)||
           !profiles.TryGetValue(id,out var p)||Writer(p)!=actor||actor==session.LocalSlot||
           (session.IsHost?from.Slot!=actor:from!=session.HostConnection)){Rejected++;return;}
        if(session.Now-p.ReceiveWindow>=1){p.ReceiveWindow=session.Now;p.ReceiveCount=0;}
        if(++p.ReceiveCount>64){Rejected++;return;}
        foreach(var s in states)if(!p.ById.TryGetValue(s.Id,out var e)||e.Kind!=s.Kind){Unknown++;Rejected++;return;}
        if(!AcceptTargets(p,actor,revision,states))return;
        SetProxy(p,true);
        if(session.IsHost)Send(p,actor,revision,states,states.Length,from);
        Applied++;
    }
    // Per-entry ordering permits separately bounded chunks to arrive out of order.
    // Validate the entire known catalogue before changing any target.
    static bool AcceptTargets(Profile p, byte actor, uint revision, InstrumentState[] states)
    {
        if(actor>=Protocol.MaxPlayers||revision==0)return false;
        foreach(var s in states)if(!p.ById.TryGetValue(s.Id,out var e)||e.Kind!=s.Kind)return false;
        bool changed=false;
        foreach(var s in states)
        {
            var e=p.ById[s.Id];if(!Newer(revision,e.LastSequence[actor]))continue;
            e.LastSequence[actor]=revision;e.Target=s;e.Actor=actor;e.HasTarget=true;changed=true;
        }
        return changed;
    }
    static bool LocalLampReady(Profile p, Entry e)
    {
        if(p.Vehicle.Go==null||e.Anchor==null||!e.Anchor.gameObject.activeInHierarchy)return false;
        var lod=p.Vehicle.Go.transform.Find("LOD");return lod==null||lod.gameObject.activeInHierarchy;
    }
    public void LateUpdate()
    {
        if(!Active)return;
        foreach(var p in profiles.Values)
        {
            byte writer=Writer(p);SetProxy(p,writer!=session.LocalSlot);if(!p.Proxy)continue;
            foreach(var e in p.Entries)
            {
                if(e.Renderer!=null)e.Renderer.enabled=false;
                if(!e.HasTarget||e.Actor!=writer||e.Source==null){if(e.Copy!=null)e.Copy.SetActive(false);continue;}
                var s=e.Target;
                if(e.Kind==Rotation)
                {
                    float n=Mathf.Sqrt(s.A*s.A+s.B*s.B+s.C*s.C+s.D*s.D);
                    var q=new Quaternion(s.A/n,s.B/n,s.C/n,s.D/n);
                    // Cache displayed pose independently: native Update may write
                    // its own locally calculated angle before every LateUpdate.
                    if(!e.Displayed)e.DisplayRotation=e.Source.localRotation;
                    e.DisplayRotation=Quaternion.Slerp(e.DisplayRotation,q,Mathf.Clamp01(Time.deltaTime*40));e.Source.localRotation=e.DisplayRotation;
                }
                else if(e.Kind==Position)
                {
                    var v=new Vector3(s.A,s.B,s.C);if(!e.Displayed)e.DisplayPosition=e.Source.localPosition;
                    e.DisplayPosition=Vector3.Lerp(e.DisplayPosition,v,Mathf.Clamp01(Time.deltaTime*40));e.Source.localPosition=e.DisplayPosition;
                }
                else if(e.Kind==Text){if(e.MeshText!=null&&e.MeshText.text!=s.Value)e.MeshText.text=s.Value;}
                else if(e.Copy!=null)
                {
                    e.Copy.transform.position=e.Source.position;e.Copy.transform.rotation=e.Source.rotation;e.Copy.transform.localScale=e.Source.lossyScale;
                    e.Copy.SetActive(s.A==1&&LocalLampReady(p,e));
                }
                e.Displayed=true;
            }
        }
    }
    public void Dump(TextWriter w)
    {
        w.WriteLine(DebugStatus);w.WriteLine("vehicleId\twriter\tproxy\tentryId\tkind\tlabel\tremote\ta\tb\tc\td\ttext\tlampVisible\tactualA\tactualB\tactualC\tactualD\tactualText\tsourceActive\tnativeRendererEnabled");
        foreach(var p in profiles.Values)foreach(var e in p.Entries)
        {
            Capture(e,out var local);var s=p.Proxy&&e.HasTarget?e.Target:local;
            w.WriteLine(p.Vehicle.Id+"\t"+(session==null?7:Writer(p))+"\t"+p.Proxy+"\t"+e.Id+"\t"+e.Kind+"\t"+e.Label+"\t"+e.HasTarget+"\t"+
                s.A.ToString("R",CultureInfo.InvariantCulture)+"\t"+s.B.ToString("R",CultureInfo.InvariantCulture)+"\t"+s.C.ToString("R",CultureInfo.InvariantCulture)+"\t"+s.D.ToString("R",CultureInfo.InvariantCulture)+"\t"+s.Value+"\t"+(e.Copy!=null&&e.Copy.activeInHierarchy)+"\t"+
                local.A.ToString("R",CultureInfo.InvariantCulture)+"\t"+local.B.ToString("R",CultureInfo.InvariantCulture)+"\t"+local.C.ToString("R",CultureInfo.InvariantCulture)+"\t"+local.D.ToString("R",CultureInfo.InvariantCulture)+"\t"+local.Value+"\t"+(e.Source!=null&&e.Source.gameObject.activeInHierarchy)+"\t"+(e.Renderer!=null&&e.Renderer.enabled));
        }
    }
}

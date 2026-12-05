using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using HutongGames.PlayMaker;
using MSCCoop.Net;
using UnityEngine;
namespace MSCCoop;

// Native Cooling remains the simulation. Exactly one acknowledged physics
// writer advances it; replicas retain the native Data/save FSMs unchanged.
sealed class VehicleThermalSync(ObjectRegistry registry,ObjectSync objects)
{
    const MessageType Message=(MessageType)126;
    const uint FinalReport=uint.MaxValue;
    sealed class Counter
    {
        public NetObject Vehicle;public PlayMakerFSM Fsm;public bool OriginalEnabled,Suspended;
        public FsmFloat Temperature,Coolant,Heat,Water,Pressure;
        public VehicleThermalState Canonical,LastSent;public bool HasCanonical;
        public byte Actor,ReportActor=Ownership.NoOwner;public ushort Epoch,ReportEpoch;
        public uint LocalSequence,Revision,SeenRevision,LastReport,LastBarrier;public double NextSend;
        public bool HasFrozen,HasPendingFinal,FrozenSuspends,AwaitingFinal,WriterActivated;
        public VehicleThermalPacket Frozen,PendingFinal;public Connection FrozenPeer,FinalPeer,CanonicalPeer;
        public byte FinalActor,NextActor;public ushort FinalEpoch,NextEpoch;public uint FinalBarrier;
        public double FinalRetry,DebtRetry;
    }
    readonly Dictionary<uint,Counter> counters=new Dictionary<uint,Counter>();
    Session session;bool ready;double discoverAt,nextFull,barrierRetry;uint barrier,barrierSerial;
    public int Sent{get;private set;}public int Applied{get;private set;}public int Rejected{get;private set;}
    public string DebugStatus=>"Охлаждение: систем="+counters.Count+"; передано="+Sent+"; принято="+Applied+"; отклонено="+Rejected;
    bool Active=>ready&&session!=null&&session.State==SessionState.Connected;
    static uint Next(ref uint value){value++;if(value==0)value++;return value;}
    uint NextBarrier(){uint value=Next(ref barrierSerial);if(value==FinalReport)value=Next(ref barrierSerial);return value;}
    bool Current(Connection peer)=>peer!=null&&peer.Established&&session.Connections.Contains(peer)&&peer.Slot<Protocol.MaxPlayers&&session.Players[peer.Slot]!=null&&session.Players[peer.Slot].Id==peer.Id;
    Connection Peer(byte actor){foreach(var peer in session.Connections)if(peer.Slot==actor&&Current(peer))return peer;return null;}
    public void Attach(Session value)
    {
        Detach();session=value;if(session==null)return;session.MessageReceived+=Receive;
        objects.PhysicsWriterFreezing+=Freezing;objects.PhysicsWriterPreparing+=Preparing;Sent=Applied=Rejected=0;
    }
    public void Detach()
    {
        if(session!=null)session.MessageReceived-=Receive;objects.PhysicsWriterFreezing-=Freezing;objects.PhysicsWriterPreparing-=Preparing;Cleanup();session=null;
    }
    public void OnLevelLoaded()=>Cleanup();
    public void OnGameReady(){if(session==null)return;ready=true;Discover();}
    void Cleanup()
    {
        foreach(var c in counters.Values)if(c.Fsm!=null)c.Fsm.enabled=c.OriginalEnabled;
        counters.Clear();ready=false;discoverAt=nextFull=barrierRetry=0;barrier=barrierSerial=0;
    }
    static bool Profile(string name,out VehicleThermalProfile profile,out string path,out string temperature)
    {
        profile=VehicleThermalProfile.Satsuma;path=temperature=null;
        switch(name)
        {
            case "SATSUMA(557kg, 248)":path="CarSimulation/Car/Cooling";temperature="Temp";return true;
            case "GIFU(750/450psi)":profile=VehicleThermalProfile.Gifu;path="Simulation/Cooling";temperature="EngineTemp";return true;
            case "HAYOSIKO(1500kg, 250)":profile=VehicleThermalProfile.Hayosiko;path="LOD/Simulation/Cooling";temperature="VanEngineTemp";return true;
            case "FERNDALE(1630kg)":profile=VehicleThermalProfile.Ferndale;path="LOD/Simulation/Cooling";temperature="EngineTemp";return true;
            case "RCO_RUSCKO12(270)":profile=VehicleThermalProfile.Ruscko;path="LOD/Simulation/Cooling";temperature="EngineTemp";return true;
            default:return false;
        }
    }
    void Discover()
    {
        if(!Active)return;
        foreach(var vehicle in registry.Objects)
        {
            if(vehicle==null||vehicle.Go==null||!vehicle.IsVehicle||counters.ContainsKey(vehicle.Id)||!Profile(vehicle.Go.name,out var profile,out var path,out var temp))continue;
            var target=vehicle.Go.transform.Find(path);if(target==null)continue;PlayMakerFSM fsm=null;
            foreach(var candidate in target.GetComponents<PlayMakerFSM>())if(candidate.FsmName=="Cooling"){fsm=candidate;break;}
            // Native load must finish before the host captures its persisted seed.
            if(fsm==null||!fsm.Fsm.Started)continue;
            var vars=fsm.FsmVariables;var c=new Counter{Vehicle=vehicle,Fsm=fsm,OriginalEnabled=fsm.enabled,Temperature=vars.FindFsmFloat(temp),Heat=vars.FindFsmFloat("Heat"),Actor=objects.EffectivePhysicsWriter(vehicle),Epoch=vehicle.Owner.Seq,Canonical=new VehicleThermalState{Profile=profile}};
            if(profile==VehicleThermalProfile.Satsuma){c.Coolant=vars.FindFsmFloat("CoolantTemp");c.Pressure=vars.FindFsmFloat("WaterPressurePSI");}
            if(profile!=VehicleThermalProfile.Ruscko)c.Water=vars.FindFsmFloat("WaterLevel");
            if(c.Temperature==null||c.Heat==null||profile==VehicleThermalProfile.Satsuma&&(c.Coolant==null||c.Pressure==null)||profile!=VehicleThermalProfile.Ruscko&&c.Water==null)continue;
            if(session.IsHost)
            {
                if(!Capture(c,out var initial))continue;c.Canonical=initial;c.HasCanonical=true;c.Revision=1;
            }
            // A client never derives a canonical seed from its local loaded car.
            counters.Add(vehicle.Id,c);Enforce(c);
        }
    }
    bool Matches(Counter c)=>!c.AwaitingFinal&&c.HasCanonical&&c.Epoch==c.Vehicle.Owner.Seq&&c.Actor==objects.EffectivePhysicsWriter(c.Vehicle);
    bool MayAdvance(Counter c)=>Active&&!c.Suspended&&Matches(c)&&objects.IsPhysicsWriterReady(c.Vehicle)&&c.Actor==session.LocalSlot;
    // Core asks this only immediately before Preparing/EndProxy in Fixed. It
    // must not be folded into IsPhysicsWriterReady (which MayAdvance uses).
    public bool IsPhysicsWriterDependencyReady(NetObject vehicle)
    {
        if(vehicle==null||vehicle.Go==null||!vehicle.IsVehicle||!Profile(vehicle.Go.name,out _,out _,out _))return true;
        return Active&&counters.TryGetValue(vehicle.Id,out var c)&&Matches(c);
    }
    static bool Capture(Counter c,out VehicleThermalState value)
    {
        value=new VehicleThermalState{Profile=c.Canonical.Profile,Temperature=c.Temperature.Value,Heat=c.Heat.Value,CoolantTemperature=c.Coolant==null?0:c.Coolant.Value,WaterLevel=c.Water==null?0:c.Water.Value,WaterPressure=c.Pressure==null?0:c.Pressure.Value};return VehicleThermalMessages.ValidState(value);
    }
    static void Apply(Counter c)
    {
        if(!c.HasCanonical)return;c.Temperature.Value=c.Canonical.Temperature;c.Heat.Value=c.Canonical.Heat;
        if(c.Coolant!=null)c.Coolant.Value=c.Canonical.CoolantTemperature;if(c.Water!=null)c.Water.Value=c.Canonical.WaterLevel;if(c.Pressure!=null)c.Pressure.Value=c.Canonical.WaterPressure;
    }
    void Enforce(Counter c)
    {
        bool advance=MayAdvance(c);if(advance)c.WriterActivated=true;
        if(!advance){c.Fsm.enabled=false;Apply(c);return;}
        if(c.Fsm.enabled!=c.OriginalEnabled)
        {
            // Seed precedes native OnEnable. Reapply afterward as an immediate
            // native entry may reset a scratch float before the first Update.
            Apply(c);c.Fsm.enabled=c.OriginalEnabled;Apply(c);
        }
    }
    bool Send(VehicleThermalPacket packet,Connection to=null)
    {
        if(to!=null&&!Current(to))return false;
        var w=session.BeginMessage(Message);VehicleThermalMessages.Write(w,packet);if(w.Overflow){Rejected++;return false;}
        bool sent;
        if(to!=null)sent=session.Send(to,Channel.Control);
        else if(session.IsHost)
        {
            sent=true;foreach(var peer in session.Connections)if(Current(peer)&&!session.Send(peer,Channel.Control))sent=false;
        }
        else sent=Current(session.HostConnection)&&session.Send(session.HostConnection,Channel.Control);
        if(sent)Sent++;return sent;
    }
    void Snapshot(Counter c,uint ack=0)
    {
        if(!c.HasCanonical||c.AwaitingFinal)return;Send(new VehicleThermalPacket{Mode=VehicleThermalMode.Snapshot,Vehicle=c.Vehicle.Id,Actor=c.Actor,Epoch=c.Epoch,Sequence=Next(ref c.Revision),Barrier=ack,State=c.Canonical});
    }
    void ClearFrozen(Counter c)
    {c.HasFrozen=c.HasPendingFinal=c.FrozenSuspends=false;c.FrozenPeer=null;c.Frozen=c.PendingFinal=default(VehicleThermalPacket);c.FinalRetry=0;}
    void RetryFinal(Counter c,bool force=false)
    {
        if(!c.HasPendingFinal)return;
        if(c.FrozenPeer!=session.HostConnection||!Current(c.FrozenPeer)){ClearFrozen(c);return;}
        if(!force&&session.Now<c.FinalRetry)return;c.FinalRetry=session.Now+.1;
        if(Send(c.PendingFinal,c.FrozenPeer)){c.LastSent=c.PendingFinal.State;c.HasPendingFinal=false;}
    }
    void FlushFrozen(Counter c,uint token)
    {
        if(!c.HasFrozen&&!c.WriterActivated&&c.HasCanonical&&c.Actor==session.LocalSlot&&c.CanonicalPeer==session.HostConnection&&Current(c.CanonicalPeer))
        {
            // A grant can be revoked before native Cooling was ever enabled.
            // In that case the authenticated adopted seed is its final frame;
            // local replica floats have never been an authoritative source.
            c.FrozenPeer=c.CanonicalPeer;c.Frozen=new VehicleThermalPacket{Mode=VehicleThermalMode.Report,Vehicle=c.Vehicle.Id,Actor=session.LocalSlot,Epoch=c.Epoch,Sequence=Next(ref c.LocalSequence),Barrier=FinalReport,State=c.Canonical};c.HasFrozen=c.FrozenSuspends=true;
        }
        if(!c.HasFrozen||c.FrozenPeer!=session.HostConnection||!Current(c.FrozenPeer))return;
        // Never recapture replica values after ObjectOwner has changed. A fresh
        // host debt/save token gets a fresh sequence over the immutable frame.
        var report=c.Frozen;report.Barrier=token;report.Sequence=Next(ref c.LocalSequence);
        c.PendingFinal=report;c.HasPendingFinal=true;RetryFinal(c,true);
    }
    void CaptureLocal(Counter c,bool force,uint ack=0)
    {
        if(!session.IsHost&&c.HasPendingFinal)return;
        if(!Capture(c,out var value)){Rejected++;return;}
        if(session.IsHost)
        {
            bool changed=!c.HasCanonical||!VehicleThermalMessages.Same(value,c.Canonical);c.Canonical=value;c.HasCanonical=true;c.Actor=objects.EffectivePhysicsWriter(c.Vehicle);c.Epoch=c.Vehicle.Owner.Seq;
            if(changed||force)Snapshot(c,ack);
        }
        else if(force||!VehicleThermalMessages.Same(value,c.LastSent))
        {
            var report=new VehicleThermalPacket{Mode=VehicleThermalMode.Report,Vehicle=c.Vehicle.Id,Actor=session.LocalSlot,Epoch=c.Vehicle.Owner.Seq,Sequence=Next(ref c.LocalSequence),Barrier=ack,State=value};
            if(Send(report))c.LastSent=value;
        }
    }
    void Freezing(NetObject vehicle)
    {
        if(!Active||!counters.TryGetValue(vehicle.Id,out var c)||objects.EffectivePhysicsWriter(vehicle)!=session.LocalSlot||!Matches(c))return;
        if(session.IsHost)CaptureLocal(c,true);
        else if(Capture(c,out var value))
        {
            ClearFrozen(c);c.FrozenPeer=session.HostConnection;
            c.Frozen=new VehicleThermalPacket{Mode=VehicleThermalMode.Report,Vehicle=vehicle.Id,Actor=session.LocalSlot,Epoch=vehicle.Owner.Seq,Sequence=Next(ref c.LocalSequence),Barrier=FinalReport,State=value};
            c.HasFrozen=c.HasPendingFinal=c.FrozenSuspends=true;c.PendingFinal=c.Frozen;
            // Preserve the actual writer frame locally even if Send rejected it.
            c.Canonical=value;c.HasCanonical=true;RetryFinal(c,true);
        }
        else Rejected++;
        c.Suspended=true;c.Fsm.enabled=false;
    }
    void CompleteDebt(Counter c,VehicleThermalState value)
    {
        c.Canonical=value;c.HasCanonical=true;c.Actor=c.NextActor;c.Epoch=c.NextEpoch;
        c.AwaitingFinal=false;c.FinalPeer=null;c.FinalBarrier=0;c.Suspended=false;
        Apply(c);Snapshot(c);Enforce(c);
    }
    void RetryDebt(Counter c,bool force=false)
    {
        if(!c.AwaitingFinal)return;
        // A disconnected connection cannot supply another frame. Only then may
        // the successor adopt the last authenticated canonical sample.
        if(!Current(c.FinalPeer)){CompleteDebt(c,c.Canonical);return;}
        if(!force&&session.Now<c.DebtRetry)return;c.DebtRetry=session.Now+.25;
        Send(new VehicleThermalPacket{Mode=VehicleThermalMode.FlushRequest,Barrier=c.FinalBarrier},c.FinalPeer);
    }
    void Preparing(NetObject vehicle,byte actor,ushort epoch)
    {
        if(!Active||!counters.TryGetValue(vehicle.Id,out var c))return;if(actor==Ownership.NoOwner)actor=0;c.LastBarrier=0;
        if(session.IsHost)
        {
            if(c.AwaitingFinal)
            {
                if(c.NextActor!=actor||c.NextEpoch!=epoch){c.NextActor=actor;c.NextEpoch=epoch;c.FinalBarrier=NextBarrier();}
                RetryDebt(c,true);return;
            }
            var peer=c.Actor==session.LocalSlot?null:Peer(c.Actor);
            if(peer!=null&&(c.Actor!=actor||c.Epoch!=epoch))
            {
                c.FinalPeer=peer;c.FinalActor=c.Actor;c.FinalEpoch=c.Epoch;c.NextActor=actor;c.NextEpoch=epoch;
                c.FinalBarrier=NextBarrier();c.AwaitingFinal=true;c.Suspended=true;c.Fsm.enabled=false;
                // The core may publish ObjectOwner now; its new writer stays
                // frozen on the existing thermal dependency until this receipt.
                RetryDebt(c,true);return;
            }
            c.Actor=actor;c.Epoch=epoch;c.Suspended=false;Snapshot(c);
        }
        else
        {
            c.Suspended=!c.HasCanonical||c.Actor!=actor||c.Epoch!=epoch;
            if(!c.Suspended)c.FrozenSuspends=false;
        }
        Apply(c);Enforce(c);
    }
    public void Update()
    {
        if(!Active)return;if(session.Now>=discoverAt){discoverAt=session.Now+1;Discover();}
        bool full=session.Now>=nextFull;if(full)nextFull=session.Now+1;
        foreach(var c in counters.Values)
        {
            if(session.IsHost)RetryDebt(c);else RetryFinal(c);
            if(MayAdvance(c)&&session.Now>=c.NextSend){c.NextSend=session.Now+.1;CaptureLocal(c,full);}
            else if(session.IsHost&&full)Snapshot(c);
            Enforce(c);
        }
    }
    public void LateUpdate(){if(Active)foreach(var c in counters.Values)Enforce(c);}
    void Receive(Connection from,MessageType type,BitReader reader)
    {
        if(type!=Message||!Active)return;if(!VehicleThermalMessages.TryRead(reader,out var p)){Rejected++;return;}
        if(p.Mode==VehicleThermalMode.FlushRequest)
        {
            if(session.IsHost||from!=session.HostConnection||!Current(from)||p.Barrier==FinalReport){Rejected++;return;}
            foreach(var c in counters.Values){if(MayAdvance(c))CaptureLocal(c,true,p.Barrier);else FlushFrozen(c,p.Barrier);}return;
        }
        if(!counters.TryGetValue(p.Vehicle,out var counter)||p.State.Profile!=counter.Canonical.Profile){Rejected++;return;}
        if(p.Mode==VehicleThermalMode.Report)
        {
            bool debt=counter.AwaitingFinal&&from==counter.FinalPeer&&p.Actor==counter.FinalActor&&p.Epoch==counter.FinalEpoch&&p.Barrier==counter.FinalBarrier;
            if(!session.IsHost||!Current(from)||p.Actor!=from.Slot||counter.AwaitingFinal&&!debt||!debt&&(p.Actor!=objects.EffectivePhysicsWriter(counter.Vehicle)||p.Epoch!=counter.Vehicle.Owner.Seq)||counter.ReportActor==p.Actor&&counter.ReportEpoch==p.Epoch&&p.Sequence<=counter.LastReport){Rejected++;return;}
            counter.ReportActor=p.Actor;counter.ReportEpoch=p.Epoch;counter.LastReport=p.Sequence;
            if(debt){CompleteDebt(counter,p.State);Applied++;return;}
            counter.Canonical=p.State;counter.HasCanonical=true;counter.Actor=p.Actor;counter.Epoch=p.Epoch;
            if(barrier!=0&&p.Barrier==barrier)counter.LastBarrier=barrier;Apply(counter);Enforce(counter);Snapshot(counter,p.Barrier);Applied++;return;
        }
        if(session.IsHost||!Current(from)||from!=session.HostConnection||p.Sequence<=counter.SeenRevision||p.Epoch!=counter.Vehicle.Owner.Seq&&!Seq.IsNewer(p.Epoch,counter.Vehicle.Owner.Seq)||counter.HasCanonical&&p.Epoch!=counter.Epoch&&!Seq.IsNewer(p.Epoch,counter.Epoch)||p.Epoch==counter.Vehicle.Owner.Seq&&p.Actor!=objects.EffectivePhysicsWriter(counter.Vehicle)){Rejected++;return;}
        bool ownLive=MayAdvance(counter)&&p.Actor==session.LocalSlot&&p.Epoch==counter.Epoch;
        if(counter.Actor!=p.Actor||counter.Epoch!=p.Epoch)counter.WriterActivated=false;
        bool frozenOwn=counter.HasFrozen&&counter.FrozenSuspends&&counter.FrozenPeer==from&&counter.Frozen.Actor==p.Actor&&counter.Frozen.Epoch==p.Epoch;
        counter.CanonicalPeer=from;counter.SeenRevision=p.Sequence;counter.Canonical=frozenOwn?counter.Frozen.State:p.State;counter.HasCanonical=true;counter.Actor=p.Actor;counter.Epoch=p.Epoch;
        if(counter.HasFrozen&&p.Epoch!=counter.Frozen.Epoch&&Seq.IsNewer(p.Epoch,counter.Frozen.Epoch))ClearFrozen(counter);
        if(Matches(counter)&&!(counter.HasFrozen&&counter.FrozenSuspends&&p.Epoch==counter.Frozen.Epoch))counter.Suspended=false;
        if(!ownLive)Apply(counter);Enforce(counter);Applied++;
    }
    public bool PrepareNativeSave()
    {
        if(!Active||!session.IsHost)return true;bool external=false;
        foreach(var c in counters.Values){if(!Matches(c)||objects.EffectivePhysicsWriter(c.Vehicle)==session.LocalSlot&&!objects.IsPhysicsWriterReady(c.Vehicle))return false;if(c.Actor!=session.LocalSlot)external=true;}
        if(external&&barrier==0){barrier=NextBarrier();barrierRetry=0;}bool complete=true;
        foreach(var c in counters.Values)if(c.Actor!=session.LocalSlot&&c.LastBarrier!=barrier)complete=false;
        if(!complete){if(session.Now>=barrierRetry){barrierRetry=session.Now+.25;Send(new VehicleThermalPacket{Mode=VehicleThermalMode.FlushRequest,Barrier=barrier});}return false;}
        foreach(var c in counters.Values){if(MayAdvance(c))CaptureLocal(c,false);Apply(c);}barrier=0;foreach(var c in counters.Values)c.LastBarrier=0;return true;
    }
    public void Dump(TextWriter output)
    {
        output.WriteLine(DebugStatus);output.WriteLine("vehicleId\tprofile\tactor\tepoch\tready\tcanonical\tfinalPending\tfinalDebt\tnativeEnabled\ttemperature\tcoolant\theat\twater\tpressure");
        foreach(var c in counters.Values)output.WriteLine(c.Vehicle.Id+"\t"+c.Canonical.Profile+"\t"+c.Actor+"\t"+c.Epoch+"\t"+objects.IsPhysicsWriterReady(c.Vehicle)+"\t"+c.HasCanonical+"\t"+c.HasPendingFinal+"\t"+c.AwaitingFinal+"\t"+c.Fsm.enabled+"\t"+c.Canonical.Temperature.ToString("R",CultureInfo.InvariantCulture)+"\t"+c.Canonical.CoolantTemperature.ToString("R",CultureInfo.InvariantCulture)+"\t"+c.Canonical.Heat.ToString("R",CultureInfo.InvariantCulture)+"\t"+c.Canonical.WaterLevel.ToString("R",CultureInfo.InvariantCulture)+"\t"+c.Canonical.WaterPressure.ToString("R",CultureInfo.InvariantCulture));
    }
}

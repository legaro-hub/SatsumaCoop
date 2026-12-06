using System;
using System.Collections.Generic;
using System.IO;
using HutongGames.PlayMaker;
using HutongGames.PlayMaker.Actions;
using MSCCoop.Net;
using MSCLoader;
using UnityEngine;

namespace MSCCoop;

sealed class HelmetSync
{
    const string ResetUse="SATSUMACOOP_HELMET_WAIT";
    readonly ObjectRegistry registry;readonly ObjectSync objects;readonly PlayerSync players;readonly PlayerPositionSync profiles;readonly GameFlow flow;
    readonly NativeHelmetSetup setup;readonly HelmetCampaignStore store;readonly HelmetSession link=new();
    sealed class Item
    {public HelmetId Id;public GameObject Go;public PlayMakerFSM Use;public NetObject Object;public byte Wearer=HelmetCatalogue.Nobody;public Vector3 SafePosition;public Quaternion SafeRotation;public bool Placed;}
    sealed class Hook
    {public PlayMakerFSM Fsm;public FsmState State;public FsmStateAction Original,Replacement;public FsmTransition[] Globals;}
    readonly Item[] items=new Item[HelmetCatalogue.Count];readonly List<Hook> hooks=new();
    readonly Vector3[] actorPositions=new Vector3[Protocol.MaxPlayers];readonly float[] actorYaws=new float[Protocol.MaxPlayers];readonly bool[] hasActor=new bool[Protocol.MaxPlayers];
    readonly HelmetId[] restoring=new HelmetId[Protocol.MaxPlayers];readonly string[] saveWearers=new string[HelmetCatalogue.Count];
    HelmetCampaignRecord[] loaded,staged;Session session;bool ready,metadataBad,prepared;HelmetId localEquip=HelmetId.None;
    public Func<bool> IsLocallyDead;public Func<byte,bool> IsDead;
    bool Operational=>ready&&session!=null&&(session.IsHost?setup.DefaultPositionsReady:link.HasHostAvailability&&link.HostAvailable);
    public string DebugStatus=>"Шлемы: "+(Operational?"3 общих":"отключены")+"; epoch="+link.State.Epoch+"; revision="+link.State.Revision+"; local="+localEquip+"; life="+link.LocalLife+"; dead="+link.LocalLifeDead+"; save="+link.ClosingForSave+"; отказов="+link.Rejected+"; "+setup.Failure;
    public HelmetSync(ObjectRegistry registry,ObjectSync objects,PlayerSync players,PlayerPositionSync profiles,GameFlow flow,string directory)
    {
        this.registry=registry;this.objects=objects;this.players=players;this.profiles=profiles;this.flow=flow;setup=new NativeHelmetSetup(registry);store=new HelmetCampaignStore(Path.Combine(directory,"helmets"));
        link.Access=Access;link.NativeStatus=NativeStatus;link.LocalDecision+=_=>ResetUses();link.SaveClosing+=CaptureWearers;
        flow.WorldStarting+=LoadWorld;flow.BeforeHostSave+=CaptureSave;flow.HostSaveCompleted+=SaveCompleted;players.PoseObserved+=ObserveActor;
        profiles.IdentityReady+=RetireSavedWearForActor;
        for(byte id=1;id<=HelmetCatalogue.Count;id++)items[id-1]=new Item{Id=(HelmetId)id};
    }
    public void Attach(Session value){Detach();session=value;link.Attach(value);}
    public void Detach()
    {
        ResetUses();
        RestoreHooks();
        var white=items[0];
        if(ready&&white.Go!=null&&session!=null&&link.State.White!=session.LocalSlot)
        {white.Go.transform.SetParent(null,true);white.Go.transform.position=DropPosition(white.Wearer,white.SafePosition);white.Go.transform.rotation=white.SafeRotation;white.Go.SetActive(true);}
        link.Detach();ready=prepared=false;localEquip=HelmetId.None;session=null;setup.Cleanup();Array.Clear(hasActor,0,hasActor.Length);
    }
    public void OnLevelLoaded(){RestoreHooks();link.ClearWorld();ready=prepared=false;localEquip=HelmetId.None;setup.Cleanup();Array.Clear(hasActor,0,hasActor.Length);}
    void LoadWorld(string world)
    {
        staged=null;loaded=null;metadataBad=false;Array.Clear(saveWearers,0,saveWearers.Length);
        if(session==null||!session.IsHost||!PlayerLocationStore.ValidKey(world))return;
        try{loaded=store.Load(world);}catch(Exception e){metadataBad=true;ModConsole.Warning("Кооператив: шлемы этого сохранения не загружены: "+e.Message);}
    }
    // Called before generic ObjectRegistry.Build, after native world loading.
    public void PrepareBeforeRegistry()
    {
        if(session==null||prepared)return;prepared=true;
        if(!setup.Prepare(session.IsHost&&loaded==null&&!metadataBad))return;
        if(metadataBad)setup.DisableForLoad("Повреждён sidecar шлемов; общие шлемы отключены на эту загрузку");
        try
        {
            for(int i=0;i<items.Length;i++)
            {
                var item=items[i];item.Go=setup.Item(item.Id);item.Use=setup.Use(item.Id);item.Wearer=HelmetCatalogue.Nobody;
                if(session.IsHost&&loaded!=null)
                {item.Go.transform.position=ToUnity(loaded[i].Position);item.Go.transform.rotation=ToUnity(loaded[i].Rotation);}
                item.SafePosition=item.Go.transform.position;item.SafeRotation=item.Go.transform.rotation;
                item.Placed=session.IsHost||i==0;
                InstallUse(item);
            }
            var remove=setup.Logic.GetState("State 1");var native=remove.Actions[5] as GetButtonDown;
            if(native==null||native.buttonName?.Value!="Use"||native.sendEvent?.Name!="OFF")throw new InvalidOperationException("Не совпало штатное действие снятия шлема");
            Replace(setup.Logic,remove,5,new RemoveAction(this));
            if(session.IsHost)setup.ActivateCopies();
        }
        catch(Exception e){RestoreHooks();setup.Cleanup();ModConsole.Warning("Кооператив: синхронизация шлемов отключена: "+e.Message);}
    }
    public void OnGameReady()
    {
        ready=setup.Ready;localEquip=HelmetId.None;
        if(ready)foreach(var item in items){item.Object=registry.Find(item.Go);if(item.Object==null)ready=false;}
        if(!ready){RestoreHooks();setup.Cleanup();}
        link.BeginWorld();
        if(ready&&session.IsHost&&!setup.DefaultPositionsReady)DisableUnavailable();
        if(!ready)ModConsole.Warning("Кооператив: три общих шлема недоступны; штатный белый шлем не изменён.");
    }
    sealed class UseAction(HelmetSync owner,HelmetId id):FsmStateAction
    {public override void OnEnter(){owner.RequestWear(id);Finish();}}
    sealed class RemoveAction(HelmetSync owner):FsmStateAction
    {public override void OnEnter(){Poll();}public override void OnUpdate(){Poll();}void Poll(){if(cInput.GetButtonDown("Use"))owner.RequestRemove();}}
    void InstallUse(Item item)
    {
        var state=item.Use.GetState("State 3");if(state==null||state.Actions.Length!=1||state.Actions[0] is not SendEventByName)throw new InvalidOperationException("Use шлема изменён");
        var globals=(FsmTransition[])item.Use.Fsm.GlobalTransitions.Clone();item.Use.AddSharedGlobalTransition(ResetUse,"Wait player");
        Replace(item.Use,state,0,new UseAction(this,item.Id));hooks[hooks.Count-1].Globals=globals;
    }
    void Replace(PlayMakerFSM fsm,FsmState state,int index,FsmStateAction replacement)
    {
        var actions=(FsmStateAction[])state.Actions.Clone();var original=actions[index];replacement.Init(state);replacement.Enabled=original.Enabled;actions[index]=replacement;state.Actions=actions;
        int active=state.ActiveActions.IndexOf(original);if(active>=0){replacement.Entered=original.Entered;replacement.Active=original.Active;replacement.Finished=original.Finished;state.ActiveActions[active]=replacement;}
        hooks.Add(new Hook{Fsm=fsm,State=state,Original=original,Replacement=replacement});
    }
    void RestoreHooks()
    {
        foreach(var hook in hooks)if(hook.Fsm!=null)
        {
            var actions=(FsmStateAction[])hook.State.Actions.Clone();int index=Array.IndexOf(actions,hook.Replacement);if(index>=0){actions[index]=hook.Original;hook.State.Actions=actions;}
            index=hook.State.ActiveActions.IndexOf(hook.Replacement);if(index>=0)hook.State.ActiveActions[index]=hook.Original;
            if(hook.Globals!=null)
            {
                if(hook.Fsm.Fsm.Started&&hook.Fsm.ActiveStateName=="State 3")
                {var cleanup=hook.Fsm.gameObject.AddComponent<UseResetCleanup>();cleanup.Fsm=hook.Fsm;cleanup.Globals=hook.Globals;}
                else hook.Fsm.Fsm.GlobalTransitions=hook.Globals;
            }
        }
        hooks.Clear();
    }
    sealed class UseResetCleanup:MonoBehaviour
    {
        public PlayMakerFSM Fsm;public FsmTransition[] Globals;
        void Update()
        {
            if(Fsm==null){UnityEngine.Object.Destroy(this);return;}
            if(Fsm.ActiveStateName=="State 3"){Fsm.SendEvent(ResetUse);return;}
            Fsm.Fsm.GlobalTransitions=Globals;UnityEngine.Object.Destroy(this);
        }
    }
    void RequestWear(HelmetId id)
    {
        if(!Operational||IsLocallyDead?.Invoke()==true||!setup.Binding.Ready||!link.Request(id,HelmetWearAction.Wear)){ResetUses();return;}
        // Native equip also drops the held item. Start that same native drop now
        // so the host can settle item authority before granting the wearable.
        GameObject.Find("PLAYER")?.GetPlayMaker("PickUp")?.SendEvent("PROCEED Drop");
    }
    void RequestRemove()
    {
        if(!Operational)return;
        if(localEquip!=HelmetId.None)link.Request(localEquip,HelmetWearAction.Remove);
        else if(setup.LocalWorn.Value)setup.Binding.TryStartRemove();
    }
    void ResetUses(){foreach(var item in items)if(item.Use!=null&&item.Use.Fsm.Started&&item.Use.ActiveStateName=="State 3")item.Use.SendEvent(ResetUse);}
    void ObserveActor(byte actor,Vector3 position,float yaw,bool seated){if(actor<Protocol.MaxPlayers){actorPositions[actor]=position;actorYaws[actor]=yaw;hasActor[actor]=true;}}
    HelmetAccess Access(byte actor,HelmetId id,HelmetWearAction action)
    {
        if(!Operational||actor>=Protocol.MaxPlayers||session.Players[actor]==null||IsDead?.Invoke(actor)==true)return HelmetAccess.Denied;
        if(action==HelmetWearAction.Remove)return link.State.Wearer(id)==actor?HelmetAccess.Allowed:HelmetAccess.Denied;
        var item=items[(int)id-1];if(item.Go==null||link.State.Wearer(id)!=HelmetCatalogue.Nobody)return HelmetAccess.Denied;
        bool nativeReady=actor==session.LocalSlot?setup.Binding.Ready:link.NativeFor(actor).Available&&link.NativeFor(actor).CanEquip;
        if(!nativeReady)return HelmetAccess.Pending;
        if(restoring[actor]!=id&&(!players.TryGetWorldPose(actor,out var p,out _,out _)||(p-item.Go.transform.position).sqrMagnitude>9))return HelmetAccess.Denied;
        return objects.PrepareNativeHelmet(actor,item.Object);
    }
    HelmetNativeStatus NativeStatus()
    {
        if(!ready||session==null||session.IsHost&&!setup.DefaultPositionsReady)return new HelmetNativeStatus{Available=false,Idle=true,Worn=HelmetId.None};
        bool idle=objects.NativeHelmetWorldReady&&setup.Binding.Ready&&!link.RequestPending;foreach(var item in items)if(objects.NativeHelmetSuspended(item.Object))idle=false;
        return new HelmetNativeStatus{Available=true,Idle=idle,CanEquip=objects.NativeHelmetWorldReady&&setup.Binding.Ready,Worn=setup.LocalWorn.Value?setup.Binding.Selected:HelmetId.None};
    }
    public void Update()
    {
        if(session==null||session.State!=SessionState.Connected)return;
        link.Update();if(!ready)return;
        if(link.HasHostAvailability&&!link.HostAvailable){DisableUnavailable();return;}
        if(!Operational)return;
        Reconcile();if(session.IsHost&&!link.ClosingForSave)RestoreSavedWearers();
    }
    public void LateUpdate(){if(Operational&&session.State==SessionState.Connected)Reconcile();}
    void DisableUnavailable()
    {
        // A guarded placement failure must not change registry cardinality or
        // leave guests showing objects absent on the host. Native white Use is
        // restored; the two registered inactive extras live until scene cleanup.
        ResetUses();RestoreHooks();
        for(int i=1;i<items.Length;i++)if(items[i].Go!=null)items[i].Go.SetActive(false);
    }
    void Reconcile()
    {
        if(!session.IsHost&&objects.NativeHelmetWorldReady)
            foreach(var item in items)
            {
                if(item.Placed||!objects.TryNativeHelmetPose(item.Object,out var position,out var rotation))continue;
                item.Go.transform.position=position;item.Go.transform.rotation=rotation;
                var body=item.Go.GetComponent<Rigidbody>();body.position=position;body.rotation=rotation;
                item.SafePosition=position;item.SafeRotation=rotation;item.Placed=true;
                if(link.State.Wearer(item.Id)==HelmetCatalogue.Nobody&&!objects.NativeHelmetSuspended(item.Object))item.Go.SetActive(true);
            }
        foreach(var item in items)
        {
            if(item.Go==null||item.Object==null)continue;byte wearer=link.State.Wearer(item.Id);
            if(wearer!=HelmetCatalogue.Nobody)
            {
                if(!objects.NativeHelmetSuspended(item.Object))
                {
                    item.SafePosition=item.Go.transform.position;item.SafeRotation=item.Go.transform.rotation;
                    if(!objects.SuspendNativeHelmet(item.Object))continue;
                }
                item.Wearer=wearer;
                if(wearer==session.LocalSlot&&localEquip==HelmetId.None&&IsLocallyDead?.Invoke()!=true)
                    if(setup.Binding.TryStartEquip(item.Id))localEquip=item.Id;
                item.Go.SetActive(false);
            }
            else if(objects.NativeHelmetSuspended(item.Object))
            {
                if(localEquip==item.Id)
                {
                    setup.Binding.TryStartRemove();
                    if(!setup.Binding.Ready){item.Go.SetActive(false);continue;}
                    localEquip=HelmetId.None;setup.Binding.TryRestoreDefault();
                }
                var position=item.SafePosition;var rotation=item.SafeRotation;
                if(session.IsHost)position=DropPosition(item.Wearer,position);
                item.Go.transform.SetParent(null,true);
                if(!objects.ResumeNativeHelmet(item.Object,position,rotation)){item.Go.SetActive(false);continue;}
                item.Go.SetActive(true);item.Wearer=HelmetCatalogue.Nobody;ResetUses();
            }
        }
        for(byte actor=0;actor<Protocol.MaxPlayers;actor++)
        {
            if(actor==session.LocalSlot)continue;var id=link.State.WornBy(actor);
            players.SetRemoteHelmet(actor,IsDead?.Invoke(actor)==true||id==HelmetId.None?null:setup.Item(id));
        }
    }
    static bool ClearDrop(Vector3 point)
    {
        foreach(var collider in Physics.OverlapSphere(point,.24f))
        {
            if(collider==null||collider.isTrigger)continue;
            bool player=false;for(var t=collider.transform;t!=null;t=t.parent)if(t.name=="PLAYER"){player=true;break;}
            if(!player)return false;
        }
        return true;
    }
    Vector3 DropPosition(byte actor,Vector3 fallback)
    {
        if(actor>=Protocol.MaxPlayers||!hasActor[actor])return fallback;
        var rotation=Quaternion.Euler(0,actorYaws[actor],0);
        foreach(var offset in new[]{new Vector3(0,.5f,1.3f),new Vector3(1.3f,.5f,0),new Vector3(-1.3f,.5f,0),new Vector3(0,.5f,2.6f)})
        {var point=actorPositions[actor]+rotation*offset;if(ClearDrop(point))return point;}
        return fallback;
    }
    void RestoreSavedWearers()
    {
        if(loaded==null)return;
        for(int i=0;i<loaded.Length;i++)
        {
            if(string.IsNullOrEmpty(loaded[i].Wearer))continue;
            var item=items[i];if(item.Object==null)continue;
            if(link.State.Wearer(item.Id)!=HelmetCatalogue.Nobody||item.Object.Owner.Held){loaded[i].Wearer="";continue;}
            for(byte actor=0;actor<Protocol.MaxPlayers;actor++)
            {
                if(profiles.IdentityForSlot(actor)!=loaded[i].Wearer)continue;
                restoring[actor]=item.Id;bool restored=link.RestoreActualWearer(actor,item.Id);restoring[actor]=HelmetId.None;
                if(restored)loaded[i].Wearer="";break;
            }
        }
    }
    void CaptureWearers(HelmetWearState state)
    {
        for(int i=0;i<items.Length;i++)
        {
            byte actor=state.Wearer(items[i].Id);saveWearers[i]=actor<Protocol.MaxPlayers?profiles.IdentityForSlot(actor):"";
            if(actor<Protocol.MaxPlayers&&!PlayerLocationStore.ValidIdentity(saveWearers[i]))throw new InvalidOperationException("Не определён профиль носящего шлем");
        }
    }
    public bool PrepareNativeSave()
    {
        if(!Operational||!session.IsHost)return true;
        if(!link.ClosingForSave)
            for(byte id=1;id<=HelmetCatalogue.Count;id++)
            {byte wearer=link.State.Wearer((HelmetId)id);if(wearer<Protocol.MaxPlayers&&!PlayerLocationStore.ValidIdentity(profiles.IdentityForSlot(wearer)))return false;}
        if(!link.BeginSave())return false;Update();if(!link.SaveReady)return false;
        foreach(var item in items)if(objects.NativeHelmetSuspended(item.Object)||!item.Go.activeInHierarchy)return false;
        return true;
    }
    void CaptureSave()
    {
        staged=null;
        if(!Operational||!session.IsHost)return;
        if(!link.SaveReady)throw new InvalidOperationException("Нативные шлемы ещё не завершили снятие перед сохранением");
        staged=new HelmetCampaignRecord[items.Length];
        for(int i=0;i<items.Length;i++)staged[i]=new HelmetCampaignRecord{Id=items[i].Id,Position=ToNet(items[i].Go.transform.position),Rotation=ToNet(items[i].Go.transform.rotation),Wearer=saveWearers[i]??""};
        HelmetCampaignStore.Encode(flow.WorldKey,staged);
    }
    void SaveCompleted(string world)
    {
        if(staged==null)return;
        try{store.Save(world,staged);}catch(Exception e){ModConsole.Error("Кооператив: прогресс шлемов не сохранён: "+e.Message);}
        staged=null;
    }
    public void CancelSavePreparation()
    {
        staged=null;
        if(ready&&session!=null&&session.IsHost&&link.ClosingForSave)
        {
            loaded=new HelmetCampaignRecord[items.Length];
            for(int i=0;i<items.Length;i++)loaded[i]=new HelmetCampaignRecord{Id=items[i].Id,Position=ToNet(items[i].SafePosition),Rotation=ToNet(items[i].SafeRotation),Wearer=saveWearers[i]??""};
        }
        link.CancelSave();
    }
    public void SetActorDead(byte actor,bool dead)
    {
        link.SetActorDead(actor,dead);
        if(dead)RetireSavedWearForActor(actor);
    }
    void RetireSavedWearForActor(byte actor)
    {
        if(session==null||!session.IsHost||!link.HasActorDied(actor))return;
        string identity=profiles.IdentityForSlot(actor);if(!PlayerLocationStore.ValidIdentity(identity))return;
        for(int i=0;i<saveWearers.Length;i++)if(saveWearers[i]==identity)saveWearers[i]="";
        if(loaded!=null)for(int i=0;i<loaded.Length;i++)if(loaded[i].Wearer==identity)loaded[i].Wearer="";
        if(staged!=null)for(int i=0;i<staged.Length;i++)if(staged[i].Wearer==identity)staged[i].Wearer="";
    }
    public void Dump(TextWriter writer)
    {
        writer.WriteLine(DebugStatus);
        foreach(var item in items)writer.WriteLine("HELMET\t"+item.Id+"\tid="+(item.Object?.Id??0)+"\twearer="+link.State.Wearer(item.Id)+"\tactive="+(item.Go!=null&&item.Go.activeInHierarchy)+"\tsuspended="+objects.NativeHelmetSuspended(item.Object));
    }
    static Vec3 ToNet(Vector3 v)=>new(){X=v.x,Y=v.y,Z=v.z};static Quat ToNet(Quaternion q)=>new(){X=q.x,Y=q.y,Z=q.z,W=q.w};
    static Vector3 ToUnity(Vec3 v)=>new(v.X,v.Y,v.Z);static Quaternion ToUnity(Quat q)=>new(q.X,q.Y,q.Z,q.W);
}

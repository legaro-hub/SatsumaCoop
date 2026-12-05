using System;
using System.Collections.Generic;
using System.IO;
using HutongGames.PlayMaker;
using HutongGames.PlayMaker.Actions;
using MSCCoop.Net;
using MSCLoader;
using UnityEngine;
namespace MSCCoop;

// Host debts, individual payer. Native filling and the payer's personal shopping
// cart remain native; no remote Purchase/cart replay is performed by this module.
sealed class SharedPaymentSync(ObjectRegistry registry,MoneySync money)
{
    const string RegisterPath="STORE/StoreCashRegister/Register";
    static readonly string[] PumpPaths={"STORE/LOD/Pumps/GasolinePump98/Functions/Trigger98","STORE/LOD/Pumps/GasolinePumpD/Functions/TriggerD","STORE/LOD/Pumps/GasolinePumpPÖ/Functions/TriggerPÖ"};
    static readonly string[] DebtNames={"FuelPurchase","DieselPurchase","FuelOilPurchase"};
    static readonly HashSet<PlayMakerFSM> ownedPayments=new();
    static uint epochCounter=unchecked((uint)Environment.TickCount);
    sealed class Entry
    {
        public PlayMakerFSM Fsm;public FsmState State,Native,Replay;public FsmStateAction[] Actions;public FsmTransition[] Transitions;public string Event;
        public SharedPaymentAction Action;public byte Pump;
    }
    sealed class Gate(SharedPaymentSync owner,Entry entry):FsmStateAction
    {public override void OnEnter(){owner.Queue(entry);Finish();}}
    sealed class Pending{public SharedPaymentIntent Intent;public Entry Entry;public double Sent;}
    sealed class Flag{public PlayMakerFSM Fsm;public bool Enabled;}
    sealed class Marker{public FsmState State;public FsmStateAction Action;}
    sealed class BillCleared(SharedPaymentSync owner,int bill):FsmStateAction{public override void OnEnter(){owner.clearPending[bill]=false;Finish();}}
    readonly List<Entry> entries=new();readonly List<Flag> flags=new();readonly List<Marker> markers=new();readonly bool[] clearPending=new bool[2];readonly double[] clearRetry=new double[2];
    readonly double[] poseTimes=new double[Protocol.MaxPlayers],meterTimes=new double[3];readonly ulong[] poseIds=new ulong[Protocol.MaxPlayers];
    readonly List<Entry> queue=new();readonly PlayMakerFSM[] pumps=new PlayMakerFSM[3],billSystems=new PlayMakerFSM[2],billPapers=new PlayMakerFSM[2];
    readonly FsmFloat[] meters=new FsmFloat[3],prices=new FsmFloat[3],debts=new FsmFloat[3];
    readonly Entry[] begin=new Entry[3],end=new Entry[3];
    readonly GameObject[] envelopes=new GameObject[2];
    Session session;PlayMakerFSM register,phoneData;FsmFloat cart,window,total;SharedPaymentLedger ledger;SharedPaymentState canonical;
    string bindFailure="not bound";Entry fuelEntry;Pending pending;bool sceneReady,ready,gotState;uint sequence,lastPublished;double nextScan,nextState,nextMeter,nextCapture;int localPump=-1;bool ending;
    public Func<byte,bool> ActorAlive{get;set;}
    public Func<byte,Vector3?> ActorWorldPosition{get;set;}
    public int Accepted{get;private set;}public int Rejected{get;private set;}
    public string DebugStatus=>"Общие платежи: сцена="+sceneReady+"; готов="+ready+"; epoch="+canonical.Epoch+"; ревизия="+canonical.Revision+"; pump="+localPump+"; очередь="+queue.Count+"; принято="+Accepted+"; отказов="+Rejected+"; binding="+bindFailure;
    bool Active=>sceneReady&&ready&&session!=null&&session.State==SessionState.Connected;
    bool HaveState=>Active&&(session.IsHost||gotState);
    public static bool OwnsPayment(PlayMakerFSM fsm)=>fsm!=null&&ownedPayments.Contains(fsm);
    public void Attach(Session value){Detach();session=value;if(session!=null){session.MessageReceived+=OnMessage;session.PlayerLeft+=OnPlayerLeft;}}
    public void Detach(){sceneReady=false;if(session!=null){session.MessageReceived-=OnMessage;session.PlayerLeft-=OnPlayerLeft;}Reset();session=null;}
    public void OnLevelLoaded(){sceneReady=false;Reset();}
    void Reset()
    {
        ready=false;
        foreach(var m in markers)NativeFsmActionAppend.Remove(m.State,m.Action);markers.Clear();Array.Clear(clearPending,0,2);Array.Clear(clearRetry,0,2);
        // Restore arrays first. Native cleanup is resumed only after every gate
        // and hot active-action reference has been removed.
        var resume=new List<Entry>();
        foreach(var e in entries)
        {
            ownedPayments.Remove(e.Fsm);if(e.Fsm==null)continue;
            if(e.Fsm.ActiveStateName==e.State.Name||e.Fsm.ActiveStateName==e.Native.Name)resume.Add(e);
            e.State.Actions=e.Actions;e.State.Transitions=e.Transitions;e.State.ActiveActions.Clear();foreach(var action in e.Actions)action.Init(e.State);if(e.Replay!=null&&e.Replay!=e.State)foreach(var action in e.Replay.Actions)action.Init(e.Replay);
            var states=new List<FsmState>(e.Fsm.Fsm.States);states.Remove(e.Native);e.Fsm.Fsm.States=states.ToArray();
            var transitions=new List<FsmTransition>();foreach(var t in e.Fsm.Fsm.GlobalTransitions)if(t.EventName!=e.Event&&t.EventName!=e.Event+"_CANCEL")transitions.Add(t);e.Fsm.Fsm.GlobalTransitions=transitions.ToArray();
        }
        foreach(var flag in flags)if(flag.Fsm!=null)flag.Fsm.enabled=flag.Enabled;
        foreach(var e in resume)if(e.Fsm!=null&&e.Fsm.Fsm.Started){string restore=e.Event+"_RESTORE";string target=e.Action==SharedPaymentAction.PumpEnd?e.State.Name:e.Action==SharedPaymentAction.Electricity||e.Action==SharedPaymentAction.Phone?"Close":"Wait player";e.Fsm.AddSharedGlobalTransition(restore,target);e.Fsm.SendEvent(restore);var keep=new List<FsmTransition>();foreach(var t in e.Fsm.Fsm.GlobalTransitions)if(t.EventName!=restore)keep.Add(t);e.Fsm.Fsm.GlobalTransitions=keep.ToArray();}
        entries.Clear();flags.Clear();queue.Clear();pending=null;ledger=null;register=null;cart=window=total=null;fuelEntry=null;
        Array.Clear(pumps,0,3);Array.Clear(meters,0,3);Array.Clear(prices,0,3);Array.Clear(debts,0,3);Array.Clear(begin,0,3);Array.Clear(end,0,3);Array.Clear(meterTimes,0,3);
        Array.Clear(billSystems,0,2);Array.Clear(billPapers,0,2);Array.Clear(envelopes,0,2);Array.Clear(poseIds,0,poseIds.Length);Array.Clear(poseTimes,0,poseTimes.Length);
        phoneData=null;canonical=default(SharedPaymentState);gotState=false;sequence=lastPublished=0;nextScan=nextState=nextMeter=nextCapture=0;localPump=-1;ending=false;Accepted=Rejected=0;
    }
    static string PathOf(Transform t){string path=t.name;for(var p=t.parent;p!=null;p=p.parent)path=p.name+"/"+path;return path;}
    static FsmFloat Float(PlayMakerFSM f,string name)=>f==null?null:f.FsmVariables.FindFsmFloat(name);
    static float Value(PlayMakerFSM f,string name)=>Float(f,name).Value;
    public void OnGameReady(){if(sceneReady)return;Reset();sceneReady=true;if(session!=null)TryBind();}
    void TryBind()
    {if(!sceneReady||session==null||session.State!=SessionState.Connected)return;try{TryBindNative();}catch(Exception error){string phase=bindFailure;Reset();bindFailure=phase+"; exception="+error.GetType().Name+" "+error.Message;nextScan=session.Now+1;}}
    void TryBindNative()
    {
        // Button/Logic FSMs are intentionally absent from ObjectRegistry.Fsms.
        // Resolve only exact scene paths, including native sleeping LODs.
        var map=new Dictionary<string,PlayMakerFSM>();
        foreach(var f in Resources.FindObjectsOfTypeAll<PlayMakerFSM>())
        {if(f==null||f.gameObject.hideFlags!=HideFlags.None)continue;string path=PathOf(f.transform);if(path==RegisterPath||Array.IndexOf(PumpPaths,path)>=0||path=="Systems/ElectricityBills"||path=="Systems/PhoneBills"||path=="Sheets/ElectricityBill/Pay"||path=="Sheets/PhoneBill/Pay"||path=="Sheets/PhoneBill"){if(!f.Fsm.Initialized)f.Fsm.Init(f);map[path+"#"+f.FsmName]=f;}}
        var found=new List<string>();foreach(var pair in map)found.Add(pair.Key+"[init="+pair.Value.Fsm.Initialized+",started="+pair.Value.Fsm.Started+",active="+pair.Value.gameObject.activeInHierarchy+"]");bindFailure="native catalogue: "+string.Join(";",found.ToArray());
        if(!map.TryGetValue(RegisterPath+"#Data",out register)||!register.Fsm.Started||!map.TryGetValue("Systems/ElectricityBills#Data",out billSystems[0])||!map.TryGetValue("Systems/PhoneBills#Data",out billSystems[1])||
            !map.TryGetValue("Sheets/ElectricityBill/Pay#Button",out billPapers[0])||!map.TryGetValue("Sheets/PhoneBill/Pay#Button",out billPapers[1]))return;
        cart=Float(register,"PriceTotal");window=Float(register,"BrokenWindow");total=Float(register,"Total");
        var cashCheck=register.GetState("Check money");
        bindFailure="register Check money/PriceTotal/BrokenWindow/Total: "+(cashCheck==null?"missing state":string.Join(",",Array.ConvertAll(cashCheck.Actions,a=>a==null?"null":a.GetType().Name)))+"; vars="+(cart!=null)+","+(window!=null)+","+(total!=null);
        if(cart==null||window==null||total==null||cashCheck==null||cashCheck.Actions.Length<1||cashCheck.Actions[0] is not FloatCompare compare||compare.float1==null||compare.float2==null||compare.float1.Name!="Total"||compare.float2.Name!="PlayerMoney")return;
        for(int i=0;i<3;i++)
        {
            bindFailure="pump profile "+PumpPaths[i];
            if(!map.TryGetValue(PumpPaths[i]+"#Use",out pumps[i])||pumps[i].GetState("Activate hand")==null||pumps[i].GetState("State 2")==null)return;
            meters[i]=Float(pumps[i],"Fuel");prices[i]=Float(pumps[i],"FuelPrice");debts[i]=Float(register,DebtNames[i]);bindFailure+="; Fuel="+(meters[i]==null?"missing":meters[i].Value.ToString())+"; price="+(prices[i]==null?"missing":prices[i].Value.ToString())+"; debt="+(debts[i]==null?"missing":debts[i].Value.ToString());if(meters[i]==null||prices[i]==null||debts[i]==null||!SharedPaymentMessages.Range(prices[i].Value,1000)||prices[i].Value<=0)return;
        }
        for(int i=0;i<2;i++)
        {
            var f=billSystems[i];bindFailure="bill profile "+i+"; systemStarted="+f.Fsm.Started;var date=billPapers[i].GetState("Date");var bill=f.FsmVariables.FindFsmGameObject("Bill");
            if(!f.Fsm.Started||date==null||billPapers[i].GetState("Check money")==null||f.GetState("Pay bills")==null||bill==null||bill.Value==null||Float(f,"UnpaidBills")==null||Float(f,"WaitCutoff")==null)return;
            envelopes[i]=bill.Value;bool debit=false,clear=false;
            foreach(var a in date.Actions){if(a is FloatSubtract sub&&sub.floatVariable.Name=="PlayerMoney")debit=true;if(a is SendEvent send&&send.sendEvent.Name=="GLOBALEVENT"&&send.eventTarget.target==FsmEventTarget.EventTarget.GameObjectFSM&&send.eventTarget.gameObject.GameObject.Value==f.gameObject)clear=true;}
            bindFailure+="; Date debit="+debit+"; exact clear="+clear;if(!debit||!clear)return;
        }
        bindFailure="phone Minutes/Connects or paper CostBase/CostConnection/CostPerMinute missing";
        if(Float(billSystems[1],"Minutes")==null||Float(billSystems[1],"Connects")==null||!map.TryGetValue("Sheets/PhoneBill#Data",out phoneData)||Float(phoneData,"CostBase")==null||Float(phoneData,"CostConnection")==null||Float(phoneData,"CostPerMinute")==null)return;
        var initial=new SharedPaymentState{Epoch=++epochCounter,Revision=1,FuelRevision=1,ElectricityRevision=1,PhoneRevision=1,Litres=new float[3],Debts=new float[3],Prices=new float[3],PumpActors=new byte[3],PumpLeases=new uint[]{1,1,1}};
        if(initial.Epoch==0)initial.Epoch=++epochCounter;
        for(int i=0;i<3;i++){initial.Prices[i]=prices[i].Value;initial.Debts[i]=debts[i].Value;initial.Litres[i]=debts[i].Value/prices[i].Value;initial.PumpActors[i]=SharedPaymentMessages.NoActor;}
        ReadBills(ref initial,phoneData);
        bindFailure="invalid initial debts: "+string.Join(",",Array.ConvertAll(initial.Debts,x=>x.ToString()))+"; bills="+initial.Electricity+","+initial.Phone;
        if(!SharedPaymentMessages.Valid(initial))return;
        // Nothing is altered before every required native profile validates.
        try
        {
        fuelEntry=Hook(register,"Check money",SharedPaymentAction.Fuel,0);
        for(byte i=0;i<3;i++){begin[i]=Hook(pumps[i],"Activate hand",SharedPaymentAction.PumpBegin,i);end[i]=Hook(pumps[i],"State 2",SharedPaymentAction.PumpEnd,i);}
        for(byte i=0;i<2;i++)
        {
            Hook(billPapers[i],"Check money",i==0?SharedPaymentAction.Electricity:SharedPaymentAction.Phone,0);
            ownedPayments.Add(billPapers[i]);
            if(session.IsHost){var marker=new BillCleared(this,i);var state=billSystems[i].GetState("Pay bills");markers.Add(new Marker{State=state,Action=marker});NativeFsmActionAppend.Append(state,marker);}
            if(!session.IsHost){flags.Add(new Flag{Fsm=billSystems[i],Enabled=billSystems[i].enabled});billSystems[i].enabled=false;}
        }
        ready=true;bindFailure="ready";if(session.IsHost){ledger=new SharedPaymentLedger(initial);canonical=ledger.State;gotState=true;Publish();}
        }
        catch(Exception error){Reset();bindFailure="hook failure: "+error.GetType().Name+" "+error.Message;nextScan=session.Now+1;ModConsole.Warning("Кооператив: общие платежи ожидают native FSM: "+error.Message);}
    }
    void ReadBills(ref SharedPaymentState s,PlayMakerFSM phone=null)
    {
        s.ElectricityDue=Value(billSystems[0],"UnpaidBills")>0;s.Electricity=s.ElectricityDue?Value(billSystems[0],"UnpaidBills"):0;
        s.PhoneDue=s.PhoneDue||envelopes[1].activeSelf||Value(billSystems[1],"UnpaidBills")>0;
        if(phone==null)phone=phoneData;
        // Exact native paper Totals arithmetic; the sheet can be inactive.
        float price=Value(billSystems[1],"Minutes")*Value(phone,"CostPerMinute")+Value(billSystems[1],"Connects")*Value(phone,"CostConnection")+Value(phone,"CostBase");
        s.Phone=s.PhoneDue?Math.Min(999999,Math.Max(0,price)):0;
    }
    Entry Hook(PlayMakerFSM f,string stateName,SharedPaymentAction action,byte pump)
    {
        var state=f.GetState(stateName);var e=new Entry{Fsm=f,State=state,Actions=state.Actions,Transitions=state.Transitions,Action=action,Pump=pump,Event="SATCOOP_SHARED_PAY_"+entries.Count};
        var native=new List<FsmStateAction>();
        var replay=action==SharedPaymentAction.Electricity||action==SharedPaymentAction.Phone?f.GetState("Date"):state;e.Replay=replay;
        foreach(var a in replay.Actions)
        {
            if(action==SharedPaymentAction.Electricity||action==SharedPaymentAction.Phone)
            {if(a is FloatSubtract sub&&sub.floatVariable.Name=="PlayerMoney")continue;if(a is SendEvent send&&send.sendEvent.Name=="GLOBALEVENT")continue;}
            native.Add(a);
        }
        e.Native=new FsmState(f.Fsm){Name=e.Event+"_NATIVE",Actions=native.ToArray(),Transitions=replay.Transitions};entries.Add(e);foreach(var a in native)a.Init(e.Native);
        var gate=new Gate(this,e);gate.Init(state);state.Actions=new FsmStateAction[]{gate};state.Transitions=new FsmTransition[0];state.ActiveActions.Clear();
        f.Fsm.States=new List<FsmState>(f.Fsm.States){e.Native}.ToArray();f.AddSharedGlobalTransition(e.Event,e.Native.Name);f.AddSharedGlobalTransition(e.Event+"_CANCEL",action<=SharedPaymentAction.Phone&&action!=SharedPaymentAction.Fuel?"Close":"Wait player");return e;
    }
    void Enter(Entry e){if(e?.Fsm!=null)e.Fsm.SendEvent(e.Event);}
    void Cancel(Entry e){if(e?.Fsm!=null&&e.Fsm.ActiveStateName==e.State.Name)e.Fsm.SendEvent(e.Event+"_CANCEL");}
    void Queue(Entry e)
    {
        if(!HaveState){Cancel(e);return;}
        if(e.Action==SharedPaymentAction.Fuel&&FuelTotal()<=.0001f){Enter(e);return;}
        if(e.Action==SharedPaymentAction.PumpEnd)ending=true;
        if(queue.Count<8&&!queue.Contains(e))queue.Add(e);else Cancel(e);
    }
    public bool Request(SharedPaymentAction action)
    {foreach(var e in entries)if(e.Action==action&&action<=SharedPaymentAction.Phone){Queue(e);return HaveState;}return false;}
    float FuelTotal()=>canonical.Debts==null?0:canonical.Debts[0]+canonical.Debts[1]+canonical.Debts[2];
    public void ObserveActorPose(byte actor,Vector3 position,float yaw,bool inVehicle)
    {if(!Active||actor>=Protocol.MaxPlayers||session.Players[actor]==null||!Finite(position)||float.IsNaN(yaw)||float.IsInfinity(yaw))return;poseIds[actor]=session.Players[actor].Id;poseTimes[actor]=session.Now;}
    static bool Finite(Vector3 v)=>SharedPaymentMessages.Range(Math.Abs(v.x),20000)&&SharedPaymentMessages.Range(Math.Abs(v.y),20000)&&SharedPaymentMessages.Range(Math.Abs(v.z),20000);
    bool Near(byte actor,Transform target,float range)
    {
        if(target==null||actor>=Protocol.MaxPlayers||session.Players[actor]==null||poseIds[actor]!=session.Players[actor].Id||session.Now<poseTimes[actor]||session.Now-poseTimes[actor]>6||ActorAlive==null||ActorWorldPosition==null)return false;
        try{var p=ActorWorldPosition(actor);return ActorAlive(actor)&&p.HasValue&&Finite(p.Value)&&Finite(target.position)&&(p.Value-target.position).sqrMagnitude<=range*range;}catch{return false;}
    }
    bool Current(Connection c)=>c!=null&&c.Established&&!c.Loading&&c.Slot>0&&c.Slot<Protocol.MaxPlayers&&session.Connections.Contains(c)&&session.Players[c.Slot]!=null&&session.Players[c.Slot].Id==c.Id;
    uint Revision(SharedPaymentAction action,byte pump)=>action==SharedPaymentAction.Fuel?canonical.FuelRevision:action==SharedPaymentAction.Electricity?canonical.ElectricityRevision:action==SharedPaymentAction.Phone?canonical.PhoneRevision:canonical.PumpLeases[pump];
    void Send(SharedPaymentIntent intent){SharedPaymentMessages.WriteIntent(session.BeginMessage(SharedPaymentMessages.Type),intent);session.Send(session.HostConnection,Channel.Control);}
    void Submit(Entry e,bool meter)
    {
        if(sequence==uint.MaxValue)return;uint wallet=0;if(!meter&&e.Action<=SharedPaymentAction.Phone&&!money.PreparePayment(out wallet))return;
        var m=new SharedPaymentIntent{Epoch=canonical.Epoch,Sequence=++sequence,Action=meter?SharedPaymentAction.PumpMeter:e.Action,Pump=e.Pump,Revision=Revision(meter?SharedPaymentAction.PumpMeter:e.Action,e.Pump),WalletSequence=wallet};
        if(meter||e.Action==SharedPaymentAction.PumpEnd)m.Meter=Math.Max(canonical.Litres[e.Pump],meters[e.Pump].Value);if(e.Action==SharedPaymentAction.Fuel&&!meter)m.Reserve=Math.Max(0,cart.Value+window.Value);
        if(!SharedPaymentMessages.Valid(m)){Rejected++;if(!meter)Cancel(e);return;}
        pending=new Pending{Intent=m,Entry=e,Sent=session.Now};if(session.IsHost)Apply(session.LocalSlot,m,null);else Send(m);
    }
    void Apply(byte actor,SharedPaymentIntent m,Connection from)
    {
        var target=m.Action>=SharedPaymentAction.PumpBegin?pumps[m.Pump].transform:m.Action==SharedPaymentAction.Fuel?register.transform:envelopes[(int)m.Action-1].transform;
        // Releasing only the authenticated actor's current lease must remain
        // possible after native distance/drop. Meter/start/payment still need proximity.
        bool allowed=!session.HoldGameMessages&&(m.Action==SharedPaymentAction.PumpEnd||Near(actor,target,m.Action>=SharedPaymentAction.PumpBegin?4:3));
        if((m.Action==SharedPaymentAction.PumpMeter||m.Action==SharedPaymentAction.PumpEnd)&&allowed)
        {double elapsed=Math.Max(.25,session.Now-meterTimes[m.Pump]);allowed=m.Meter-canonical.Litres[m.Pump]<=elapsed*20+1;}
        bool ok=ledger.Apply(actor,m,allowed,money.TryDebit,out var receipt,out var duplicate);
        if(receipt.Epoch==0){Rejected++;return;}
        if(ok&&!duplicate)
        {
            Accepted++;canonical=ledger.State;
            if(m.Action==SharedPaymentAction.PumpBegin||m.Action==SharedPaymentAction.PumpMeter)meterTimes[m.Pump]=session.Now;
            if(m.Action==SharedPaymentAction.Electricity||m.Action==SharedPaymentAction.Phone)ClearBill((int)m.Action-1);
            ApplyNative();
        }
        else if(!ok)Rejected++;
        Publish();if(from==null)AcceptReceipt(receipt);else{SharedPaymentMessages.WriteReceipt(session.BeginMessage(SharedPaymentMessages.Type),receipt);session.Send(from,Channel.Control);}
    }
    void ClearBill(int i)
    {
        // Only the canonical host invokes native shared service reset. Guests
        // mirror its fields; the approved payer runs personal paper/sound only.
        clearPending[i]=true;clearRetry[i]=0;TryClearBill(i);
    }
    void TryClearBill(int i)
    {
        if(!clearPending[i]||session.Now<clearRetry[i])return;clearRetry[i]=session.Now+.5;
        try{billSystems[i].SendEvent("GLOBALEVENT");}catch(Exception e){ModConsole.Warning("Кооператив: оплата принята, native очистка счёта будет повторена: "+e.Message);}
    }
    void AcceptReceipt(SharedPaymentReceipt receipt)
    {
        if(pending==null||receipt.Actor!=session.LocalSlot||receipt.Epoch!=pending.Intent.Epoch||receipt.Sequence!=pending.Intent.Sequence||receipt.Action!=pending.Intent.Action||receipt.Pump!=pending.Intent.Pump)return;
        var p=pending;pending=null;
        if(receipt.Action==SharedPaymentAction.PumpMeter)return;
        if(!receipt.Accepted){Cancel(p.Entry);if(receipt.Action==SharedPaymentAction.PumpEnd){localPump=-1;ending=false;Enter(p.Entry);}return;}
        if(receipt.Action==SharedPaymentAction.PumpBegin){localPump=receipt.Pump;meters[localPump].Value=canonical.Litres[localPump];ending=false;Enter(p.Entry);}
        else if(receipt.Action==SharedPaymentAction.PumpEnd){localPump=-1;ending=false;Enter(p.Entry);}
        else if(receipt.Action==SharedPaymentAction.Fuel)
        {
            // Recompute the native total with the payer's own cart intact, then
            // let native Check money decide whether that cart can be bought.
            total.Value=cart.Value+window.Value;Enter(p.Entry);
        }
        else Enter(p.Entry);
    }
    void Publish()
    {
        if(!Active||ledger==null)return;canonical=ledger.State;SharedPaymentMessages.WriteState(session.BeginMessage(SharedPaymentMessages.Type),canonical);session.Broadcast(Channel.Control);lastPublished=canonical.Revision;nextState=session.Now+1;
    }
    void ApplyNative()
    {
        if(!HaveState)return;
        if(localPump>=0&&canonical.PumpActors[localPump]!=session.LocalSlot){var cleanup=end[localPump];localPump=-1;ending=false;queue.Remove(cleanup);if(pending!=null&&pending.Intent.Action>=SharedPaymentAction.PumpBegin)pending=null;Enter(cleanup);}
        for(int i=0;i<3;i++)
        {debts[i].Value=canonical.Debts[i];if(canonical.PumpActors[i]!=session.LocalSlot||localPump!=i)meters[i].Value=canonical.Litres[i];}
        if(!session.IsHost)
        {
            Float(billSystems[0],"UnpaidBills").Value=canonical.Electricity;
            if(envelopes[0].activeSelf!=canonical.ElectricityDue)envelopes[0].SetActive(canonical.ElectricityDue);if(envelopes[1].activeSelf!=canonical.PhoneDue)envelopes[1].SetActive(canonical.PhoneDue);
            if(!canonical.ElectricityDue){Float(billSystems[0],"WaitCutoff").Value=0;if(envelopes[0].activeSelf)envelopes[0].SetActive(false);}
            if(!canonical.PhoneDue){Float(billSystems[1],"UnpaidBills").Value=0;Float(billSystems[1],"WaitCutoff").Value=0;Float(billSystems[1],"Minutes").Value=0;Float(billSystems[1],"Connects").Value=0;if(envelopes[1].activeSelf)envelopes[1].SetActive(false);}
        }
    }
    public void Update()
    {
        if(!sceneReady||session==null||session.State!=SessionState.Connected)return;
        if(!ready){if(session.Now>=nextScan){nextScan=session.Now+1;TryBind();}return;}if(!HaveState)return;
        if(session.IsHost)
        {
            if(ActorAlive!=null){var state=ledger.State;for(int i=0;i<3;i++)if(state.PumpActors[i]<Protocol.MaxPlayers){bool alive;try{alive=ActorAlive(state.PumpActors[i]);}catch{alive=false;}if(!alive)ledger.DropActor(state.PumpActors[i]);}}
            if(session.Now>=nextCapture){nextCapture=session.Now+.25;TryClearBill(0);TryClearBill(1);var native=canonical;ReadBills(ref native);if(clearPending[0]){native.Electricity=0;native.ElectricityDue=false;}if(clearPending[1]){native.Phone=0;native.PhoneDue=false;}ledger.CommitBills(native.Electricity,native.ElectricityDue,native.Phone,native.PhoneDue); }
            if(ledger.State.Revision!=lastPublished||session.Now>=nextState)Publish();
        }
        if(pending!=null){if(session.Now-pending.Sent>=.5){pending.Sent=session.Now;if(session.IsHost)Apply(session.LocalSlot,pending.Intent,null);else Send(pending.Intent);}return;}
        if(localPump>=0&&!ending&&session.Now>=nextMeter)
        {
            nextMeter=session.Now+.25;
            if(meters[localPump].Value>canonical.Litres[localPump]+.0001f){Submit(end[localPump],true);return;}
        }
        if(queue.Count>0){var e=queue[0];if(e.Action<=SharedPaymentAction.Phone&&!money.PreparePayment(out _))return;queue.RemoveAt(0);Submit(e,false);}
    }
    public void LateUpdate()=>ApplyNative();
    public bool PrepareNativeSave()
    {if(!Active)return true;if(!session.IsHost)return false;ApplyNative();return pending==null&&queue.Count==0&&ledger!=null&&!ledger.AnyPump&&!clearPending[0]&&!clearPending[1];}
    void OnPlayerLeft(PlayerInfo player)
    {if(player==null||player.Slot>=Protocol.MaxPlayers)return;poseIds[player.Slot]=0;poseTimes[player.Slot]=0;if(ledger!=null){ledger.ForgetActor(player.Slot);Publish();}}
    void OnMessage(Connection from,MessageType type,BitReader r)
    {
        if(type!=SharedPaymentMessages.Type||!Active||from==null)return;
        // Recreate a reader including the mode; no mutation before full decode.
        if(r.RemainingBits>1024){Rejected++;return;}var bytes=new byte[(r.RemainingBits+7)/8];for(int i=0;i<bytes.Length;i++)bytes[i]=r.ReadByte();if(r.Overflow||bytes.Length==0){Rejected++;return;}var reader=new BitReader(bytes,bytes.Length);
        if(session.IsHost)
        {if(!Current(from)||bytes[0]!=1||!SharedPaymentMessages.ReadIntent(reader,out var intent)||intent.Epoch!=canonical.Epoch){Rejected++;return;}Apply(from.Slot,intent,from);}
        else if(from==session.HostConnection&&from.Established)
        {
            if(bytes[0]==0&&SharedPaymentMessages.ReadState(reader,out var state))
            {if(gotState&&(state.Epoch!=canonical.Epoch||state.Revision<canonical.Revision)){Rejected++;return;}canonical=state;gotState=true;ApplyNative();}
            else if(bytes[0]==2&&SharedPaymentMessages.ReadReceipt(reader,out var receipt))AcceptReceipt(receipt);
            else Rejected++;
        }
    }
    public void Dump(TextWriter w)
    {w.WriteLine(DebugStatus);if(register!=null)w.WriteLine("REGISTER\t"+registry.FsmKey(register));if(!HaveState)return;for(int i=0;i<3;i++)w.WriteLine("PUMP\t"+i+"\t"+PumpPaths[i]+"\tactor="+canonical.PumpActors[i]+"\tlease="+canonical.PumpLeases[i]+"\tlitres="+canonical.Litres[i]+"\tdebt="+canonical.Debts[i]+"\tnative="+meters[i].Value);w.WriteLine("BILLS\telectricity="+canonical.Electricity+"\tphone="+canonical.Phone+"\tfines=unsupported actor attribution");}
}

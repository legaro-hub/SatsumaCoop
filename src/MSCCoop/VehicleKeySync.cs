using System;
using System.Collections.Generic;
using System.IO;
using HutongGames.PlayMaker;
using HutongGames.PlayMaker.Actions;
using MSCCoop.Net;
using MSCLoader;
using UnityEngine;
namespace MSCCoop;

// Native globals remain the sole ignition inputs. No vehicle, key mesh or screwdriver FSM is replayed.
sealed class VehicleKeySync
{
 const MessageType IntentType=(MessageType)111,StateType=(MessageType)112;
 static readonly string[] Names={"PlayerKeyHayosiko","PlayerKeyGifu","PlayerKeyFerndale","PlayerKeySatsuma"};
 const string VenttiPath="CABIN/Cabin/Ventti/Table/GameManager",ReturnPath="REPAIRSHOP/Order";
 readonly PlayerSync players;readonly PlayerPositionSync profiles;readonly GameFlow flow;readonly VehicleKeyFileStore store;
 readonly FsmInt[] keys=new FsmInt[4];readonly uint[] lastSequence=new uint[Protocol.MaxPlayers];readonly List<Hook> hooks=new();readonly List<PlayMakerFSM> hookCandidates=new();bool discovered;
 Session session;FsmInt ruscko;VehicleKeyLedger ledger;VehicleKeyWire.State received;Transform ventti;
 bool ready,closingForSave,nativeRusckoSeed,loadedOwnerKnown,badOwnerMetadata;string loadedOwner,stagedOwner;
 byte lastNativeMask,queuedGrants,queuedReward;uint epoch,sequence,pendingSequence,pendingGeneration;byte pendingGrants,pendingReward;
 double nextSnapshot,nextRetry,nextHook;uint queuedGeneration;
 public int Grants{get;private set;}public int PrivateGrants{get;private set;}public int Revocations{get;private set;}public int Rejected{get;private set;}public int GuestReturnEvents{get;private set;}
 public string DebugStatus=>"Ключи: общие="+(ledger!=null?ledger.Shared:received.Shared)+"; личный Ruscko="+OwnRuscko+"; выдач="+Grants+"; отзывов Fleetari="+Revocations+"; профилей награды="+PrivateGrants;
 bool OwnRuscko=>session!=null&&(session.IsHost?ledger!=null&&ledger.RusckoOwner.Length>0&&ledger.RusckoOwner==profiles.IdentityForSlot(session.LocalSlot):received.RusckoMine);
 public VehicleKeySync(ObjectRegistry registry,PlayerSync players,PlayerPositionSync profiles,GameFlow flow,string directory)
 {
  this.players=players;this.profiles=profiles;this.flow=flow;store=new VehicleKeyFileStore(Path.Combine(directory,"vehicle-keys"));
  flow.WorldStarting+=LoadWorld;flow.BeforeHostSave+=CaptureForSave;flow.HostSaveCompleted+=SaveCompleted;profiles.IdentityReady+=IdentityReady;
 }
 public void Attach(Session value){Detach();session=value;if(session!=null){session.MessageReceived+=OnMessage;session.PlayerLeft+=OnLeft;}}
 public void Detach(){if(session!=null){session.MessageReceived-=OnMessage;session.PlayerLeft-=OnLeft;}RestoreHooks();session=null;ready=closingForSave=false;ledger=null;ruscko=null;Array.Clear(keys,0,keys.Length);ResetWire();}
 public void OnLevelLoaded(){RestoreHooks();ready=closingForSave=false;ledger=null;ruscko=null;ventti=null;Array.Clear(keys,0,keys.Length);ResetWire();}
 void ResetWire(){received=default(VehicleKeyWire.State);epoch=sequence=pendingSequence=pendingGeneration=queuedGeneration=0;queuedGrants=queuedReward=pendingGrants=pendingReward=lastNativeMask=0;Array.Clear(lastSequence,0,lastSequence.Length);nextSnapshot=nextRetry=nextHook=0;}
 void LoadWorld(string world)
 {
  stagedOwner=loadedOwner=null;loadedOwnerKnown=badOwnerMetadata=false;ledger=null;closingForSave=false;ResetWire();
  if(session==null||!session.IsHost||!PlayerLocationStore.ValidKey(world))return;
  try{loadedOwner=store.Load(world);loadedOwnerKnown=loadedOwner!=null;}
  catch(Exception e){badOwnerMetadata=true;loadedOwner="";loadedOwnerKnown=true;ModConsole.Warning("Кооператив: личный ключ Ruscko не восстановлен: "+e.Message);}
 }
 public void OnGameReady()
 {
  if(session==null)return;var vars=PlayMakerGlobals.Instance.Variables;
  for(int i=0;i<keys.Length;i++)keys[i]=vars.FindFsmInt(Names[i]);ruscko=vars.FindFsmInt("PlayerKeyRuscko");
  ready=ruscko!=null;foreach(var key in keys)ready&=key!=null;if(!ready){ModConsole.Warning("Кооператив: штатные флаги ключей транспорта не найдены.");return;}
  closingForSave=false;nativeRusckoSeed=ruscko.Value==1;lastNativeMask=ReadMask();InitializeHost();
  // A cloned host save is not evidence that this guest won the NPC's car.
  if(!session.IsHost)ruscko.Value=0;
  DiscoverHooks();WriteNative();if(session.IsHost)PublishAll();
 }
 void InitializeHost()
 {
  if(!ready||session==null||!session.IsHost||ledger!=null||!PlayerLocationStore.ValidKey(flow.WorldKey))return;
  string owner=loadedOwnerKnown?loadedOwner:"";
  if(!loadedOwnerKnown&&nativeRusckoSeed){owner=profiles.IdentityForSlot(session.LocalSlot);if(!PlayerLocationStore.ValidIdentity(owner))return;}
  ledger=new VehicleKeyLedger(ReadMask(),owner??"");epoch=(uint)new System.Random().Next(1,int.MaxValue);
 }
 void IdentityReady(byte actor){if(!ready||session==null||!session.IsHost)return;InitializeHost();PublishAll();}
 void OnLeft(PlayerInfo player){if(player.Slot<lastSequence.Length)lastSequence[player.Slot]=0;}
 byte ReadMask(){byte mask=0;for(int i=0;i<keys.Length;i++)if(keys[i]!=null&&keys[i].Value==1)mask|=(byte)(1<<i);return mask;}
 void WriteNative()
 {
  if(!ready||session==null)return;byte mask=session.IsHost?(ledger==null?ReadMask():ledger.Shared):received.Shared;
  if(!session.IsHost&&received.Epoch==0)mask=lastNativeMask;
  for(int i=0;i<keys.Length;i++)keys[i].Value=(mask&(1<<i))!=0?1:0;
  ruscko.Value=OwnRuscko?1:0;lastNativeMask=mask;
 }
 // Capture native one-shot grants before the canonical write, including callbacks
 // running after our Update. A received snapshot must not erase a fresh local award.
 bool ObserveNative()
 {
  byte rising=(byte)(ReadMask()&~lastNativeMask);if(rising==0)return false;
  if(session.IsHost)
  {
   if(ledger==null)return false;uint before=ledger.Revision;
   if(ledger.Grant(rising,ledger.FerndaleGeneration)&&ledger.Revision!=before)Grants++;
   return ledger.Revision!=before;
  }
  queuedGrants|=rising;queuedGeneration=received.Generation;return false;
 }
 public void Update()
 {
  if(!ready||session==null||session.State!=SessionState.Connected||closingForSave)return;
  InitializeHost();if(session.Now>=nextHook&&hooks.Count<3){nextHook=session.Now+.5;DiscoverHooks();}
  bool changed=ObserveNative();WriteNative();
  if(session.IsHost)
  {
   if(ledger!=null&&(changed||session.Now>=nextSnapshot)){nextSnapshot=session.Now+1;PublishAll();}
  }
  else SendPending();
 }
 public void LateUpdate()
 {
  if(!ready||session==null||session.State!=SessionState.Connected||closingForSave)return;
  bool changed=ObserveNative();WriteNative();if(changed)PublishAll();
 }
 void SendPending()
 {
  if(received.Epoch==0||session.HostConnection==null||session.Now<nextRetry)return;
  if(pendingSequence==0)
  {
   if(queuedGrants==0&&queuedReward==0||sequence==uint.MaxValue)return;
   pendingSequence=++sequence;pendingGeneration=queuedGeneration==0?received.Generation:queuedGeneration;
   pendingGrants=queuedGrants;pendingReward=queuedReward;queuedGrants=queuedReward=0;
  }
  var intent=new VehicleKeyWire.Intent{World=flow.WorldKey,Epoch=received.Epoch,Sequence=pendingSequence,Generation=pendingGeneration,Grants=pendingGrants,Reward=pendingReward};
  if(!VehicleKeyWire.Valid(intent))return;
  VehicleKeyWire.Write(session.BeginMessage(IntentType),intent);session.Send(session.HostConnection,Channel.Control);nextRetry=session.Now+1;
 }
 void PublishAll()
 {
  if(!ready||session==null||!session.IsHost||ledger==null)return;
  foreach(var c in session.Connections)if(c.Established&&c.Slot<Protocol.MaxPlayers)
  {
   string identity=profiles.IdentityForSlot(c.Slot);
   var s=new VehicleKeyWire.State{World=flow.WorldKey,Epoch=epoch,Revision=ledger.Revision,Generation=ledger.FerndaleGeneration,Ack=lastSequence[c.Slot],Shared=ledger.Shared,RusckoAssigned=ledger.RusckoOwner.Length>0,RusckoMine=ledger.RusckoOwner.Length>0&&ledger.RusckoOwner==identity};
   VehicleKeyWire.Write(session.BeginMessage(StateType),s);session.Send(c,Channel.Control);
  }
 }
 void OnMessage(Connection from,MessageType type,BitReader reader)
 {
  if(!ready||closingForSave||session==null||session.State!=SessionState.Connected||from==null||!from.Established)return;
  if(type==IntentType&&session.IsHost)
  {
   if(ledger==null||from.Loading||from.Slot>=Protocol.MaxPlayers||!VehicleKeyWire.Read(reader,out VehicleKeyWire.Intent i)||i.World!=flow.WorldKey||i.Epoch!=epoch){Rejected++;return;}
   if(i.Sequence<=lastSequence[from.Slot]){PublishAll();return;}
   if(i.Sequence!=lastSequence[from.Slot]+1){Rejected++;return;}
   lastSequence[from.Slot]=i.Sequence;uint before=ledger.Revision;
   if(!ledger.Grant(i.Grants,i.Generation))Rejected++;else if(ledger.Revision!=before)Grants++;
   if(i.Reward!=0)
   {
    string identity=profiles.IdentityForSlot(from.Slot);uint privateBefore=ledger.Revision;
    if(!NearVentti(from.Slot)||!ledger.ClaimRuscko(identity))Rejected++;else if(ledger.Revision!=privateBefore)PrivateGrants++;
   }
   WriteNative();PublishAll();
  }
  else if(type==StateType&&!session.IsHost&&from==session.HostConnection)
  {
   if(!VehicleKeyWire.Read(reader,out VehicleKeyWire.State s)||s.World!=flow.WorldKey||received.Epoch!=0&&s.Epoch!=received.Epoch||s.Revision<received.Revision||s.Ack>sequence||s.Ack<received.Ack){Rejected++;return;}
   ObserveNative();
   if(received.Generation!=0&&s.Generation!=received.Generation)queuedGrants=(byte)(queuedGrants&~VehicleKeyLedger.Ferndale);
   received=s;if(pendingSequence!=0&&s.Ack>=pendingSequence){pendingSequence=0;pendingGrants=pendingReward=0;nextRetry=0;}
   if(s.RusckoAssigned&&!s.RusckoMine)queuedReward=0;
   WriteNative();
  }
 }
 bool NearVentti(byte actor)=>ventti!=null&&players!=null&&players.TryGetWorldPose(actor,out var p,out _,out _)&&(p-ventti.position).sqrMagnitude<=36;
 void NativeReward(byte source)
 {
  if(!ready||closingForSave||session==null)return;
  if(source==3)
  {
   if(session.IsHost&&ledger!=null){uint before=ledger.Revision;ledger.ReturnFerndale();if(before!=ledger.Revision){Revocations++;WriteNative();PublishAll();}}
   else GuestReturnEvents++; // Order job controller is host-authoritative; a guest cannot revoke everyone's loan.
   return;
  }
  if(ruscko.Value!=1)return;
  if(session.IsHost&&ledger!=null)
  {
   uint before=ledger.Revision;if(ledger.ClaimRuscko(profiles.IdentityForSlot(session.LocalSlot))&&before!=ledger.Revision){PrivateGrants++;PublishAll();}
  }
  else{queuedReward=source;queuedGeneration=received.Generation;nextRetry=0;}
  WriteNative();
 }
 sealed class Hook{public PlayMakerFSM Fsm;public FsmState State;public SetIntValue Original;public RewardAction Guard;}
 sealed class RewardAction(VehicleKeySync owner,SetIntValue native,byte source):FsmStateAction
 {
  public override void OnEnter(){if(native.Enabled){native.Init(State);native.OnEnter();owner.NativeReward(source);}Finish();}
 }
 void DiscoverHooks()
 {
  // These are fixed scene controllers. Keep lazy/inactive candidates without
  // rescanning every loaded asset while the player is far from the NPC table.
  if(!discovered)
  {
   discovered=true;
   foreach(PlayMakerFSM fsm in Resources.FindObjectsOfTypeAll(typeof(PlayMakerFSM)))
   {
    if(fsm==null||fsm.FsmName!="Use"&&fsm.FsmName!="Data")continue;
    string path=PathOf(fsm.transform);
    if(fsm.FsmName=="Use"&&path==VenttiPath||fsm.FsmName=="Data"&&path==ReturnPath)hookCandidates.Add(fsm);
   }
  }
  foreach(var fsm in hookCandidates)
  {
   if(fsm==null||!fsm.Fsm.Started)continue;
   if(fsm.FsmName=="Use"){ventti=fsm.transform;HookReward(fsm,"Win car","PlayerKeyRuscko",1,1);HookReward(fsm,"Win house","PlayerKeyRuscko",1,2);}
   else HookReward(fsm,"State 2","PlayerKeyFerndale",0,3);
  }
 }
 void HookReward(PlayMakerFSM fsm,string name,string variable,int value,byte source)
 {
  var state=fsm.GetState(name);if(state==null)return;foreach(var old in hooks)if(old.Fsm==fsm&&old.State==state)return;
  var actions=new List<FsmStateAction>(state.Actions);
  for(int i=0;i<actions.Count;i++)if(actions[i] is SetIntValue native&&native.Enabled&&!native.everyFrame&&native.intVariable?.Name==variable&&native.intValue!=null&&!native.intValue.UseVariable&&native.intValue.Value==value)
  {
   var guard=new RewardAction(this,native,source);guard.Init(state);guard.Enabled=true;actions[i]=guard;state.Actions=actions.ToArray();
   int active=state.ActiveActions.IndexOf(native);if(active>=0){guard.Entered=native.Entered;guard.Active=native.Active;guard.Finished=native.Finished;state.ActiveActions[active]=guard;}
   hooks.Add(new Hook{Fsm=fsm,State=state,Original=native,Guard=guard});return;
  }
 }
 void RestoreHooks()
 {
  foreach(var hook in hooks)if(hook.Fsm!=null)
  {
   var actions=new List<FsmStateAction>(hook.State.Actions);int at=actions.IndexOf(hook.Guard);if(at>=0){actions[at]=hook.Original;hook.State.Actions=actions.ToArray();}
   at=hook.State.ActiveActions.IndexOf(hook.Guard);if(at>=0)hook.State.ActiveActions[at]=hook.Original;
  }
  hooks.Clear();hookCandidates.Clear();discovered=false;ventti=null;
 }
 static string PathOf(Transform t){string p=t.name;while(t.parent!=null){t=t.parent;p=t.name+"/"+p;}return p;}
 void CaptureForSave(){if(session==null||!session.IsHost||ledger==null)return;Update();WriteNative();stagedOwner=ledger.RusckoOwner;closingForSave=true;}
 public void CancelSavePreparation(){closingForSave=false;stagedOwner=null;}
 void SaveCompleted(string world){if(stagedOwner==null)return;try{store.Save(world,stagedOwner);}catch(Exception e){ModConsole.Warning("Кооператив: личный ключ Ruscko не сохранён: "+e.Message);}stagedOwner=null;}
 public void Dump(TextWriter w)
 {
  w.WriteLine("world\tready\tepoch\trevision\tsharedMask\tFerndaleGeneration\tRusckoMine\tRusckoOwner\tmetadataBad\tguestReturnEvents\thooks");
  w.WriteLine(flow.WorldKey+"\t"+ready+"\t"+(session!=null&&session.IsHost?epoch:received.Epoch)+"\t"+(ledger?.Revision??received.Revision)+"\t"+(ledger?.Shared??received.Shared)+"\t"+(ledger?.FerndaleGeneration??received.Generation)+"\t"+OwnRuscko+"\t"+(ledger==null?"":ledger.RusckoOwner)+"\t"+badOwnerMetadata+"\t"+GuestReturnEvents+"\t"+hooks.Count);
  for(int i=0;i<keys.Length;i++)w.WriteLine("NATIVE\t"+Names[i]+"\t"+(keys[i]==null?-1:keys[i].Value));w.WriteLine("NATIVE\tPlayerKeyRuscko\t"+(ruscko==null?-1:ruscko.Value));
 }
}

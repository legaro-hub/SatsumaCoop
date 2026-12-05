using System;
using System.Collections.Generic;
using System.IO;
using HutongGames.PlayMaker;
using HutongGames.PlayMaker.Actions;
using MSCCoop.Net;
using MSCLoader;
using UnityEngine;
namespace MSCCoop;

// Only the nine native animated home doors. Native clips, key checks, colliders
// and DoorOpen actions remain intact. A completed clip is sampled at its authored endpoint;
// no physics body or save is written.
sealed class HouseDoorSync(ObjectRegistry registry) : IResyncSection
{
 const string OpenEvent="SATSUMACOOP_HOUSE_OPEN",CloseEvent="SATSUMACOOP_HOUSE_CLOSE";
 sealed class Door
 {
  public PlayMakerFSM Fsm;public FsmBool Open;public FsmGameObject Pivot;
  public FsmState OpenState,CloseState,InputState;public FsmStateAction OpenHook,CloseHook,InputHook;public bool UserGesture;
  public bool? Expected,Settled;public PlayAnimation OpenAnimation,CloseAnimation;
  public GameObject AnimationTarget;public Animation Animation;public AnimationClip OpenClip,CloseClip;
  public Quaternion OpenEndpoint,CloseEndpoint;public bool HaveOpenEndpoint,HaveCloseEndpoint;
 }
 sealed class Entered(HouseDoorSync owner,int door,bool open):FsmStateAction
 {public override void OnEnter(){owner.Native(door,open);Finish();}}
 sealed class InputEntered(Door door):FsmStateAction {public override void OnEnter(){door.UserGesture=true;Finish();}}
 readonly Door[] doors=new Door[HouseDoorWire.Count];
 readonly uint[] receivedSequence=new uint[Protocol.MaxPlayers];
 Session session;HouseDoorLedger ledger=new();HouseDoorReplica replica=new();uint epoch;double nextSnapshot;
 public int Sent{get;private set;}public int Applied{get;private set;}public int Rejected{get;private set;}public int EndpointSamples{get;private set;}
 bool Active=>session!=null&&session.State==SessionState.Connected&&Application.loadedLevelName=="GAME";
 byte IResyncSection.Id=>1;
 bool Comparable()
 {
  if(!Active)return false;
  for(int i=0;i<doors.Length;i++)
  {
   var door=doors[i];
   if(!Ready(door)||!session.IsHost&&replica.Pending(i)||!BindAnimation(door)||
      door.Fsm.ActiveStateName=="Open door"||door.Fsm.ActiveStateName=="Close door"||door.Animation.isPlaying)return false;
  }
  return true;
 }
 bool IResyncSection.Ready=>Comparable();
 bool IResyncSection.Read(List<ResyncEntry> into)
 {
  // Compare the settled native flag AND the displayed pivot. Comparing only the
  // network target would hide a clip that never reached its endpoint.
  if(!Comparable())return false;
  int start=into.Count;
  for(int i=0;i<doors.Length;i++)
  {
   var door=doors[i];
   var q=door.AnimationTarget.transform.localRotation;
   if(!HouseDoorPoseCode.TryEncode(door.Open.Value,q.x,q.y,q.z,q.w,out var value))
   {into.RemoveRange(start,into.Count-start);return false;}
   into.Add(new ResyncEntry((uint)i+1,value));
  }
  return true;
 }
 bool IResyncSection.Apply(uint key,ulong value)
 {
  if(!Active||session.IsHost||key<1||key>doors.Length||!HouseDoorPoseCode.Valid(value))return false;
  int index=(int)key-1;var door=doors[index];
  if(!Ready(door)||replica.Pending(index)||door.Fsm.ActiveStateName=="Open door"||
     door.Fsm.ActiveStateName=="Close door"||!BindAnimation(door)||door.Animation.isPlaying)return false;
  bool open=(value&1)!=0;
  // A stale repair must not overtake the ordered canonical door snapshot.
  if((replica.Known&(1<<index))==0||((replica.Opens&(1<<index))!=0)!=open)return false;
  Apply(index,open);
  return true;
 }
 public void Attach(Session value)
 {
  Detach();session=value;if(session==null)return;
  session.MessageReceived+=Receive;session.PlayerJoined+=Joined;session.PlayerLeft+=Left;
 }
 public void Detach()
 {
  if(session!=null){session.MessageReceived-=Receive;session.PlayerJoined-=Joined;session.PlayerLeft-=Left;}
  Reset();session=null;
 }
 public void Reset()
 {
  foreach(var door in doors)if(door!=null){NativeFsmActionAppend.Remove(door.OpenState,door.OpenHook);NativeFsmActionAppend.Remove(door.CloseState,door.CloseHook);NativeFsmActionAppend.Remove(door.InputState,door.InputHook);}
  Array.Clear(doors,0,doors.Length);Array.Clear(receivedSequence,0,receivedSequence.Length);
  ledger=new HouseDoorLedger();replica=new HouseDoorReplica();epoch=(uint)new System.Random().Next(1,int.MaxValue);nextSnapshot=0;
 }
 static string PathOf(Transform value){string path=value.name;for(var p=value.parent;p!=null;p=p.parent)path=p.name+"/"+path;return path;}
 internal static int Profile(string key)
 {for(int i=0;i<HouseDoorWire.Count;i++)if(key=="s:"+HouseDoorWire.Paths[i]+"#Use")return i;return -1;}
 static bool NativeState(FsmState state,bool open)
 {
  if(state==null)return false;bool animation=false,flag=false;
  foreach(var action in state.Actions)
  {
   if(action is PlayAnimation play&&play.animName!=null&&!string.IsNullOrEmpty(play.animName.Value))animation=true;
   if(action is SetBoolValue set&&set.boolVariable!=null&&set.boolVariable.Name=="DoorOpen"&&set.boolValue!=null&&set.boolValue.Value==open&&!set.everyFrame)flag=true;
  }
  return animation&&flag;
 }
 static PlayAnimation AnimationAction(FsmState state){foreach(var action in state.Actions)if(action is PlayAnimation play)return play;return null;}
 public bool Register(PlayMakerFSM fsm)
 {
  if(fsm==null||fsm.FsmName!="Use")return false;int index=Profile(registry.FsmKey(fsm));if(index<0)return false;
  if(doors[index]!=null)return true;
  var open=fsm.FsmVariables.FindFsmBool("DoorOpen");var pivot=fsm.FsmVariables.FindFsmGameObject("Pivot");
  var a=fsm.GetState("Open door");var b=fsm.GetState("Close door");var input=fsm.GetState("Check position");
  if(open==null||pivot==null||input==null||fsm.transform.parent==null||!NativeState(a,true)||!NativeState(b,false))
  {ModConsole.Warning("Кооператив: изменилась штатная структура двери дома: "+registry.FsmKey(fsm));return true;}
  var door=new Door{Fsm=fsm,Open=open,Pivot=pivot,OpenState=a,CloseState=b,InputState=input,OpenAnimation=AnimationAction(a),CloseAnimation=AnimationAction(b)};doors[index]=door;
  door.OpenHook=new Entered(this,index,true);door.CloseHook=new Entered(this,index,false);door.InputHook=new InputEntered(door);
  var inputActions=new FsmStateAction[input.Actions.Length+1];door.InputHook.Init(input);inputActions[0]=door.InputHook;Array.Copy(input.Actions,0,inputActions,1,input.Actions.Length);input.Actions=inputActions;
  NativeFsmActionAppend.Append(a,door.OpenHook);NativeFsmActionAppend.Append(b,door.CloseHook);
  fsm.AddSharedGlobalTransition(OpenEvent,"Open door");fsm.AddSharedGlobalTransition(CloseEvent,"Close door");return true;
 }
 bool Ready(Door door)=>door?.Fsm!=null&&door.Fsm.enabled&&door.Fsm.gameObject.activeInHierarchy&&door.Fsm.Fsm.Started&&
  door.Pivot.Value==door.Fsm.transform.parent.gameObject&&door.Fsm.ActiveStateName!="Get pivot";
 void Native(int index,bool open)
 {
  var door=doors[index];if(door==null)return;door.Settled=null;
  if(door.Expected.HasValue&&door.Expected.Value==open){door.Expected=null;door.UserGesture=false;return;}
  door.Expected=null;bool user=door.UserGesture;door.UserGesture=false;if(!Active||!Ready(door))return;
  if(session.IsHost){ledger.Observe(index,open);nextSnapshot=0;}
  else if(user){replica.Native(index,open);Flush();}
 }
 void Flush()
 {
  if(!Active||session.IsHost||session.HostConnection==null||!session.HostConnection.Established)return;
  for(int i=0;i<doors.Length;i++)
  {
   var p=replica.Candidate(i);if(p==null)continue;HouseDoorWire.Write(session.BeginMessage(HouseDoorWire.Message),p);
   if(!session.Send(session.HostConnection,Channel.Control))return;replica.Sent(p);Sent++;
  }
 }
 void Joined(PlayerInfo player){if(player.Slot<receivedSequence.Length)receivedSequence[player.Slot]=0;nextSnapshot=0;}
 void Left(PlayerInfo player){if(player.Slot<receivedSequence.Length)receivedSequence[player.Slot]=0;}
 bool CurrentPeer(Connection peer)=>peer!=null&&session.Connections.Contains(peer)&&peer.Established&&peer.Slot<Protocol.MaxPlayers&&session.Players[peer.Slot]!=null&&session.Players[peer.Slot].Id==peer.Id;
 void Snapshot()
 {
  foreach(var peer in session.Connections)
  {
   if(!CurrentPeer(peer)||peer.Loading)continue;
   HouseDoorWire.Write(session.BeginMessage(HouseDoorWire.Message),ledger.Snapshot(epoch,receivedSequence[peer.Slot]));
   if(session.Send(peer,Channel.Control))Sent++;else nextSnapshot=0;
  }
 }
 public void Update()
 {
  if(!Active)return;
  if(session.IsHost)
  {
   for(int i=0;i<doors.Length;i++)if(Ready(doors[i])){if((ledger.Known&(1<<i))==0)ledger.Observe(i,doors[i].Open.Value);else Apply(i,(ledger.Opens&(1<<i))!=0);}
   if(session.Now>=nextSnapshot){nextSnapshot=session.Now+.5;Snapshot();}
  }
  else{Flush();for(int i=0;i<doors.Length;i++)if(!replica.Pending(i)&&(replica.Known&(1<<i))!=0)Apply(i,(replica.Opens&(1<<i))!=0);}
 }
 void Apply(int index,bool open)
 {
  var door=doors[index];if(!Ready(door))return;
  if(door.Open.Value==open){Settle(door,open);return;}
  door.Expected=open;door.Fsm.SendEvent(open?OpenEvent:CloseEvent);Applied++;
 }
 // Legacy PlayAnimation uses CrossFade and finishes when its state is disabled.
 // A final rendered frame can therefore retain a partial blend on different peers.
 // Sample the original clip only after native playback ends, never during a swing.
 bool BindAnimation(Door door)
 {
  var target=door.Fsm.Fsm.GetOwnerDefaultTarget(door.OpenAnimation.gameObject);
  if(target==null||target!=door.Pivot.Value||door.Fsm.Fsm.GetOwnerDefaultTarget(door.CloseAnimation.gameObject)!=target)return false;
  if(door.AnimationTarget==target&&door.Animation!=null&&door.OpenClip!=null&&door.CloseClip!=null)return true;
  var animation=target.GetComponent<Animation>();if(animation==null)return false;
  var open=animation.GetClip(door.OpenAnimation.animName.Value);var close=animation.GetClip(door.CloseAnimation.animName.Value);
  if(open==null||close==null||!ValidLength(open.length)||!ValidLength(close.length))return false;
  door.AnimationTarget=target;door.Animation=animation;door.OpenClip=open;door.CloseClip=close;
  door.HaveOpenEndpoint=door.HaveCloseEndpoint=false;door.Settled=null;return true;
 }
 static bool ValidLength(float value)=>!float.IsNaN(value)&&!float.IsInfinity(value)&&value>0&&value<=10;
 static bool SameRotation(Quaternion a,Quaternion b)
 {
  float x=a.x-b.x,y=a.y-b.y,z=a.z-b.z,w=a.w-b.w;
  if(x*x+y*y+z*z+w*w<=1e-10f)return true;
  x=a.x+b.x;y=a.y+b.y;z=a.z+b.z;w=a.w+b.w;return x*x+y*y+z*z+w*w<=1e-10f;
 }
 void Settle(Door door,bool open)
 {
  string state=door.Fsm.ActiveStateName;
  if(state=="Open door"||state=="Close door"||!BindAnimation(door)||door.Animation.isPlaying)return;
  bool known=open?door.HaveOpenEndpoint:door.HaveCloseEndpoint;
  var endpoint=open?door.OpenEndpoint:door.CloseEndpoint;
  if(door.Settled==open&&known&&SameRotation(door.AnimationTarget.transform.localRotation,endpoint))return;
  var clip=open?door.OpenClip:door.CloseClip;clip.SampleAnimation(door.AnimationTarget,clip.length);EndpointSamples++;
  if(open){door.OpenEndpoint=door.AnimationTarget.transform.localRotation;door.HaveOpenEndpoint=true;}
  else{door.CloseEndpoint=door.AnimationTarget.transform.localRotation;door.HaveCloseEndpoint=true;}
  door.Settled=open;
 }
 void Receive(Connection from,MessageType type,BitReader reader)
 {
  if(type!=HouseDoorWire.Message||!Active)return;
  if(!CurrentPeer(from)||from.Loading||!HouseDoorWire.Read(reader,out var p)){Rejected++;return;}
  if(session.IsHost)
  {
   if(p.Kind!=0||p.Epoch!=epoch||from.Slot==session.LocalSlot){Rejected++;return;}
   if(p.Sequence<=receivedSequence[from.Slot]){nextSnapshot=0;return;}
   if(p.Sequence!=receivedSequence[from.Slot]+1){Rejected++;return;}
   receivedSequence[from.Slot]=p.Sequence;ledger.Observe(p.Door,p.Open);Apply(p.Door,p.Open);nextSnapshot=0;
  }
  else
  {
   if(from!=session.HostConnection||p.Kind!=1||!replica.Accept(p)){Rejected++;return;}
   Flush();for(int i=0;i<doors.Length;i++)if(!replica.Pending(i)&&(replica.Known&(1<<i))!=0)Apply(i,(replica.Opens&(1<<i))!=0);
  }
 }
 public void Dump(TextWriter writer)
 {
  writer.WriteLine("house epoch="+(session!=null&&session.IsHost?epoch:replica.Epoch)+" sent="+Sent+" applied="+Applied+" rejected="+Rejected+" endpointSamples="+EndpointSamples);
  for(int i=0;i<doors.Length;i++)writer.WriteLine(i+"\t"+HouseDoorWire.Paths[i]+"\tbound="+(doors[i]!=null)+"\tready="+Ready(doors[i])+"\topen="+(doors[i]?.Open.Value??false)+"\tpending="+replica.Pending(i)+"\trevision="+(session!=null&&session.IsHost?ledger.Revision[i]:replica.Revision[i]));
 }
}

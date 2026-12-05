using System;
using MSCCoop.Net;
namespace MSCCoop;

// A personal native scalar, never another player's computed social rate. The
// host authenticates the original actor and relays snapshots without echoing them.
sealed class CompanyStressSignal
{
 internal const MessageType Message=(MessageType)131;
 internal const double Interval=.5,Lifetime=6;
 internal struct Sample { public uint Epoch,Sequence;public byte Actor;public float Stress; }
 readonly Sample[] samples=new Sample[Protocol.MaxPlayers];
 readonly double[] receivedAt=new double[Protocol.MaxPlayers];
 readonly bool[] observed=new bool[Protocol.MaxPlayers];
 Session session;bool worldReady;uint serial,epoch,sequence;double nextSend;
 public int Sent{get;private set;}public int Accepted{get;private set;}public int Rejected{get;private set;}
 public void Attach(Session value){Detach();session=value;if(session!=null){session.MessageReceived+=Receive;session.PlayerLeft+=Left;}}
 public void Detach(){if(session!=null){session.MessageReceived-=Receive;session.PlayerLeft-=Left;}session=null;OnLevelLoaded();}
 void Clear(){Array.Clear(samples,0,samples.Length);Array.Clear(receivedAt,0,receivedAt.Length);Array.Clear(observed,0,observed.Length);sequence=0;nextSend=0;}
 public void OnLevelLoaded(){worldReady=false;epoch=0;Clear();}
 public void OnGameReady(){OnLevelLoaded();if(session==null)return;if(session.IsHost){if(serial==uint.MaxValue)return;epoch=++serial;}worldReady=true;}
 bool Active=>worldReady&&session!=null&&session.State==SessionState.Connected&&!session.HoldGameMessages;
 static bool Finite(float value)=>!float.IsNaN(value)&&!float.IsInfinity(value);
 internal static bool Valid(Sample s)=>s.Epoch!=0&&s.Sequence!=0&&s.Actor<Protocol.MaxPlayers&&Finite(s.Stress)&&s.Stress>=0&&s.Stress<=100;
 internal static void Write(BitWriter w,Sample s){if(w==null)throw new ArgumentNullException("w");if(!Valid(s))throw new ArgumentException("stress sample");w.WriteByte(1);w.WriteUInt(s.Epoch);w.WriteByte(s.Actor);w.WriteUInt(s.Sequence);w.WriteFloat(s.Stress);}
 internal static bool TryRead(BitReader r,out Sample s)
 {
  s=default(Sample);if(r==null||r.Overflow||r.RemainingBits!=112){if(r!=null)r.Invalidate();return false;}
  byte version=r.ReadByte();var value=new Sample{Epoch=r.ReadUInt(),Actor=r.ReadByte(),Sequence=r.ReadUInt(),Stress=r.ReadFloat()};
  if(version!=1||r.Overflow||r.RemainingBits!=0||!Valid(value)){r.Invalidate();return false;}s=value;return true;
 }
 bool Current(Connection from)
 {
  if(from==null||!from.Established||from.Loading||from.Slot>=Protocol.MaxPlayers||session.Players[from.Slot]==null||session.Players[from.Slot].Id!=from.Id)return false;
  foreach(var c in session.Connections)if(c==from)return true;return false;
 }
 void Left(PlayerInfo player){if(player.Slot<observed.Length){observed[player.Slot]=false;samples[player.Slot]=default(Sample);receivedAt[player.Slot]=0;}}
 void Store(Sample value){samples[value.Actor]=value;receivedAt[value.Actor]=session.Now;observed[value.Actor]=true;Accepted++;}
 void Send(Sample value,Connection except=null){Write(session.BeginMessage(Message),value);if(session.IsHost)session.Broadcast(Channel.State,except);else session.Send(session.HostConnection,Channel.State);Sent++;}
 public void Update(float localStress)
 {
  if(!Active||epoch==0||sequence==uint.MaxValue||!Finite(localStress)||session.Now<nextSend)return;
  if(!session.IsHost&&!Current(session.HostConnection))return;
  nextSend=session.Now+Interval;var value=new Sample{Epoch=epoch,Sequence=++sequence,Actor=session.LocalSlot,Stress=Math.Max(0,Math.Min(100,localStress))};
  if(!Valid(value))return;Send(value);
 }
 void Receive(Connection from,MessageType type,BitReader reader)
 {
  if(type!=Message||!Active)return;
  if(!Current(from)||!TryRead(reader,out var value)){Rejected++;return;}
  if(session.IsHost)
  {
   if(value.Epoch!=epoch||value.Actor!=from.Slot||value.Actor==session.LocalSlot||observed[value.Actor]&&value.Sequence<=samples[value.Actor].Sequence){Rejected++;return;}
   Store(value);Send(value,from);
  }
  else
  {
   if(from!=session.HostConnection||value.Actor==session.LocalSlot||session.Players[value.Actor]==null){Rejected++;return;}
   if(value.Epoch!=epoch)
   {
    // Only the actual host's own sample may introduce a new scene epoch.
    if(value.Actor!=0||epoch!=0&&value.Epoch<epoch){Rejected++;return;}
    Clear();epoch=value.Epoch;
   }
   if(observed[value.Actor]&&value.Sequence<=samples[value.Actor].Sequence){Rejected++;return;}
   Store(value);
  }
 }
 public bool TryGet(byte actor,out float stress)
 {
  stress=0;if(!Active||actor>=observed.Length||actor==session.LocalSlot||session.Players[actor]==null||!observed[actor]||session.Now<receivedAt[actor]||session.Now-receivedAt[actor]>Lifetime)return false;
  if(!session.IsHost&&!Current(session.HostConnection))return false;
  foreach(var c in session.Connections)if(c.Slot==actor&&(!c.Established||c.Loading))return false;
  stress=samples[actor].Stress;return true;
 }
}

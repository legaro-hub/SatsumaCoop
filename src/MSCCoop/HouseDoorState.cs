using System;
using MSCCoop.Net;
namespace MSCCoop;

// Fixed native-house catalog; the packet cannot select arbitrary objects/events.
static class HouseDoorWire
{
 public const MessageType Message=(MessageType)132;
 public const int Count=9, All=(1<<Count)-1;
 public static readonly string[] Paths={
  "YARD/Building/BATHROOM/DoorBathroom/Pivot/Handle",
  "YARD/Building/BEDROOM1/DoorBedroom1/Pivot/Handle",
  "YARD/Building/BEDROOM2/DoorBedroom2/Pivot/Handle",
  "YARD/Building/KITCHEN/DoorPantry/Pivot/Handle",
  "YARD/Building/LIVINGROOM/DoorFront/Pivot/Handle",
  "YARD/Building/LIVINGROOM/DoorWC/Pivot/Handle",
  "YARD/Building/MIDDLEROOM/DoorMiddleroom/Pivot/Handle",
  "YARD/Building/MIDDLEROOM/DoorRear/Pivot/Handle",
  "YARD/Building/SAUNA/DoorSauna/Pivot/Handle"};
 public sealed class Packet
 {
  public byte Kind, Door; public uint Epoch, Sequence; public bool Open;
  public int Known, Opens; public uint[] Revisions;
 }
 public static bool Valid(Packet p)
 {
  if(p==null||p.Kind>1||p.Epoch==0)return false;
  if(p.Kind==0)return p.Sequence!=0&&p.Door<Count&&p.Known==0&&p.Opens==0&&p.Revisions==null;
  if(p.Door!=0||p.Open||p.Revisions==null||p.Revisions.Length!=Count||(p.Known&~All)!=0||(p.Opens&~p.Known)!=0)return false;
  for(int i=0;i<Count;i++)if(((p.Known&(1<<i))!=0)!=(p.Revisions[i]!=0))return false;
  return true;
 }
 public static void Write(BitWriter w,Packet p)
 {
  if(!Valid(p))throw new ArgumentException("Invalid house-door packet");
  w.WriteByte(p.Kind);w.WriteUInt(p.Epoch);w.WriteUInt(p.Sequence);
  if(p.Kind==0){w.WriteByte(p.Door);w.WriteByte(p.Open?(byte)1:(byte)0);}
  else{w.WriteUShort((ushort)p.Known);w.WriteUShort((ushort)p.Opens);for(int i=0;i<Count;i++)w.WriteUInt(p.Revisions[i]);}
 }
 public static bool Read(BitReader r,out Packet p)
 {
  p=new Packet{Kind=r.ReadByte(),Epoch=r.ReadUInt(),Sequence=r.ReadUInt()};
  if(p.Kind==0){p.Door=r.ReadByte();byte b=r.ReadByte();if(b>1)return false;p.Open=b==1;}
  else if(p.Kind==1){p.Known=r.ReadUShort();p.Opens=r.ReadUShort();p.Revisions=new uint[Count];for(int i=0;i<Count;i++)p.Revisions[i]=r.ReadUInt();}
  return !r.Overflow&&r.RemainingBits==0&&Valid(p);
 }
}

// Host serializes simultaneous native actions. Client prediction is retained only
// until its latest intent is acknowledged; full snapshots repair late joins.
sealed class HouseDoorLedger
{
 public readonly uint[] Revision=new uint[HouseDoorWire.Count];
 public int Known{get;private set;} public int Opens{get;private set;}
 public void Observe(int door,bool open)
 {
  int bit=1<<door;if((Known&bit)!=0&&((Opens&bit)!=0)==open)return;
  if(Revision[door]==uint.MaxValue)return;
  Revision[door]++;Known|=bit;if(open)Opens|=bit;else Opens&=~bit;
 }
 public HouseDoorWire.Packet Snapshot(uint epoch,uint ack)=>new HouseDoorWire.Packet{Kind=1,Epoch=epoch,Sequence=ack,Known=Known,Opens=Opens,Revisions=(uint[])Revision.Clone()};
}
sealed class HouseDoorReplica
{
 public readonly uint[] Revision=new uint[HouseDoorWire.Count], SentAt=new uint[HouseDoorWire.Count];
 public readonly bool[] Dirty=new bool[HouseDoorWire.Count], Desired=new bool[HouseDoorWire.Count];
 public uint Epoch{get;private set;} public uint Sequence{get;private set;} public uint Ack{get;private set;}
 public int Known{get;private set;} public int Opens{get;private set;}
 public void Native(int door,bool open){Desired[door]=open;Dirty[door]=true;}
 public bool Pending(int door)=>Dirty[door]||SentAt[door]>Ack;
 public HouseDoorWire.Packet Candidate(int door)
 {
  if(!Dirty[door]||Epoch==0||Sequence==uint.MaxValue||Sequence-Ack>=32)return null;
  return new HouseDoorWire.Packet{Kind=0,Epoch=Epoch,Sequence=Sequence+1,Door=(byte)door,Open=Desired[door]};
 }
 public void Sent(HouseDoorWire.Packet p){if(p==null||p.Sequence!=Sequence+1||p.Epoch!=Epoch)return;Sequence=p.Sequence;SentAt[p.Door]=p.Sequence;Dirty[p.Door]=Desired[p.Door]!=p.Open;}
 public bool Accept(HouseDoorWire.Packet p)
 {
  if(!HouseDoorWire.Valid(p)||p.Kind!=1||Epoch!=0&&p.Epoch!=Epoch||p.Sequence>Ack&&p.Sequence>Sequence||p.Sequence<Ack)return false;
  for(int i=0;i<Revision.Length;i++)if(p.Revisions[i]<Revision[i]||p.Revisions[i]==Revision[i]&&((p.Opens^Opens)&(1<<i))!=0)return false;
  Epoch=p.Epoch;Ack=p.Sequence;Known=p.Known;Opens=p.Opens;Array.Copy(p.Revisions,Revision,Revision.Length);return true;
 }
}

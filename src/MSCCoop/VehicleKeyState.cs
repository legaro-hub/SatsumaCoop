using System;
using System.IO;
using MSCCoop.Net;
namespace MSCCoop;

// Four native transport globals; Ruscko is deliberately outside this shared mask.
sealed class VehicleKeyLedger
{
 public const byte Hayosiko=1,Gifu=2,Ferndale=4,Satsuma=8,All=15;
 public byte Shared {get;private set;} public string RusckoOwner {get;private set;}
 public uint Revision {get;private set;}=1;public uint FerndaleGeneration {get;private set;}=1;
 public VehicleKeyLedger(byte initial,string owner){if((initial&~All)!=0||owner==null||owner.Length>0&&!PlayerLocationStore.ValidIdentity(owner))throw new ArgumentException("Invalid key state");Shared=initial;RusckoOwner=owner;}
 public bool Grant(byte mask,uint generation)
 {
  if((mask&~All)!=0||(mask&Ferndale)!=0&&(Shared&Ferndale)==0&&generation!=FerndaleGeneration)return false;
  byte next=(byte)(Shared|mask);if(next==Shared)return true;if(Revision==uint.MaxValue||((next^Shared)&Ferndale)!=0&&FerndaleGeneration==uint.MaxValue)return false;
  if(((next^Shared)&Ferndale)!=0)FerndaleGeneration++;Shared=next;Revision++;return true;
 }
 public bool ReturnFerndale()
 {
  if((Shared&Ferndale)==0)return true;if(Revision==uint.MaxValue||FerndaleGeneration==uint.MaxValue)return false;
  Shared=(byte)(Shared&~Ferndale);FerndaleGeneration++;Revision++;return true;
 }
 public bool ClaimRuscko(string identity)
 {
  if(!PlayerLocationStore.ValidIdentity(identity))return false;if(RusckoOwner.Length>0)return RusckoOwner==identity;if(Revision==uint.MaxValue)return false;
  RusckoOwner=identity;Revision++;return true;
 }
}
static class VehicleKeyWire
{
 public struct State{public string World;public uint Epoch,Revision,Generation,Ack;public byte Shared;public bool RusckoAssigned,RusckoMine;}
 public struct Intent{public string World;public uint Epoch,Sequence,Generation;public byte Grants,Reward;}
 static bool Tail(BitReader r)=>!r.Overflow&&r.RemainingBits<=7&&r.Read(r.RemainingBits)==0&&!r.Overflow;
 public static bool Valid(State s)=>PlayerLocationStore.ValidKey(s.World)&&s.Epoch!=0&&s.Revision!=0&&s.Generation!=0&&(s.Shared&~VehicleKeyLedger.All)==0&&(!s.RusckoMine||s.RusckoAssigned);
 public static bool Valid(Intent i)=>PlayerLocationStore.ValidKey(i.World)&&i.Epoch!=0&&i.Sequence!=0&&i.Generation!=0&&(i.Grants&~VehicleKeyLedger.All)==0&&i.Reward<=2&&(i.Grants!=0||i.Reward!=0);
 public static void Write(BitWriter w,State s){w.WriteString(s.World,64);w.WriteUInt(s.Epoch);w.WriteUInt(s.Revision);w.WriteUInt(s.Generation);w.WriteUInt(s.Ack);w.WriteByte(s.Shared);w.WriteBool(s.RusckoAssigned);w.WriteBool(s.RusckoMine);}
 public static void Write(BitWriter w,Intent i){w.WriteString(i.World,64);w.WriteUInt(i.Epoch);w.WriteUInt(i.Sequence);w.WriteUInt(i.Generation);w.WriteByte(i.Grants);w.WriteByte(i.Reward);}
 public static bool Read(BitReader r,out State s){s=new State{World=r.ReadString(64),Epoch=r.ReadUInt(),Revision=r.ReadUInt(),Generation=r.ReadUInt(),Ack=r.ReadUInt(),Shared=r.ReadByte(),RusckoAssigned=r.ReadBool(),RusckoMine=r.ReadBool()};if(Tail(r)&&Valid(s))return true;s=default(State);return false;}
 public static bool Read(BitReader r,out Intent i){i=new Intent{World=r.ReadString(64),Epoch=r.ReadUInt(),Sequence=r.ReadUInt(),Generation=r.ReadUInt(),Grants=r.ReadByte(),Reward=r.ReadByte()};if(Tail(r)&&Valid(i))return true;i=default(Intent);return false;}
}
sealed class VehicleKeyFileStore(string directory)
{
 string FileName(string world){if(!PlayerLocationStore.ValidKey(world))throw new ArgumentException("Invalid key world");return Path.Combine(directory,world+".keys");}
 public string Load(string world)
 {
  string f=FileName(world);if(!File.Exists(f))return null;if(new FileInfo(f).Length>256)throw new IOException("Vehicle key metadata too large");
  var lines=File.ReadAllLines(f);if(lines.Length!=2||lines[0]!="SATCOOP_VEHICLE_KEYS_1"||lines[1].Length>0&&!PlayerLocationStore.ValidIdentity(lines[1]))throw new IOException("Invalid vehicle key metadata");return lines[1];
 }
 public void Save(string world,string owner)
 {
  string f=FileName(world);if(owner==null||owner.Length>0&&!PlayerLocationStore.ValidIdentity(owner))throw new IOException("Invalid vehicle key owner");
  Directory.CreateDirectory(directory);string temp=f+".tmp-"+Guid.NewGuid().ToString("N").Substring(0,8);File.WriteAllLines(temp,new[]{"SATCOOP_VEHICLE_KEYS_1",owner});if(File.Exists(f))File.Replace(temp,f,f+".bak");else File.Move(temp,f);
 }
}

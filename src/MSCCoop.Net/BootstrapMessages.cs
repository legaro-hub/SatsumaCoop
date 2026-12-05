using System;
using System.Collections.Generic;
namespace MSCCoop.Net;

// Infrastructure only: no caller may admit a peer merely because bytes arrived.
public enum BootstrapSection : byte
{
 NativeCheckpoint,IdentityCatalog,BirthsAndTombstones,AssemblyAndBolts,ObjectMotionAuthority,RigsCargoHitch,
 DamageGlassWear,FluidsThermalsElectricity,VehicleControlsCountersRadio,ClockWeather,NpcsPhoneQuests,
 ItemContentsCoffeeUrine,PlayersLifeMoneyKeysPositions,WorldMechanismsLighting,CardsSleepHoist,Presentation
}
public enum BootstrapKind : byte { Begin,Chunk,Finish,Journal,Seal,Acknowledge,Abort,Commit }
public struct BootstrapSectionInfo { public BootstrapSection Section; public uint Length,Hash; }
public sealed class BootstrapDescriptor
{
 public ulong Peer,Cut; public uint Generation,CheckpointHash; public string World;
 public BootstrapSectionInfo[] Sections;
}
public sealed class BootstrapPacket
{
 public BootstrapKind Kind;public ulong Peer,Cursor;public uint Generation,Hash,Validated,Offset;
 public BootstrapDescriptor Descriptor;public BootstrapSection Section;public byte[] Data;public byte Reason;
}
public static class BootstrapMessages
{
 public const MessageType Message=(MessageType)124;
 public const int SectionCount=16,MaxSectionBytes=16*1024*1024,MaxTotalBytes=64*1024*1024,MaxChunkBytes=8192;
 public const uint AllSections=0xffff;
 public static bool WorldKey(string key){if(key==null||key.Length!=64||key==new string('0',64))return false;foreach(char c in key)if(!(c>='0'&&c<='9'||c>='a'&&c<='f'))return false;return true;}
 public static bool Valid(BootstrapDescriptor d)
 {
  if(d==null||d.Peer==0||d.Generation==0||d.Cut==ulong.MaxValue||!WorldKey(d.World)||d.Sections==null||d.Sections.Length!=SectionCount)return false;
  uint mask=0;long total=0;
  foreach(var s in d.Sections){uint bit=(byte)s.Section<SectionCount?1u<<(byte)s.Section:0;if(bit==0||(mask&bit)!=0||s.Length>MaxSectionBytes)return false;mask|=bit;total+=s.Length;if(total>MaxTotalBytes)return false;}
  return mask==AllSections&&total>0;
 }
 public static uint ManifestHash(BootstrapDescriptor d)
 {
  if(!Valid(d))throw new ArgumentException("bootstrap descriptor");uint h=Fnv.Offset32;
  for(int i=0;i<d.World.Length;i++){h^=d.World[i];h*=16777619;}
  h=Word(h,(uint)d.Peer);h=Word(h,(uint)(d.Peer>>32));h=Word(h,d.Generation);h=Word(h,d.CheckpointHash);h=Word(h,(uint)d.Cut);h=Word(h,(uint)(d.Cut>>32));
  for(int id=0;id<SectionCount;id++)foreach(var s in d.Sections)if((byte)s.Section==id){h=Word(h,(uint)id);h=Word(h,s.Length);h=Word(h,s.Hash);break;}return h;
 }
 static uint Word(uint h,uint value){for(int i=0;i<4;i++){h^=(byte)value;h*=16777619;value>>=8;}return h;}
 public static BootstrapDescriptor Copy(BootstrapDescriptor d)=>new BootstrapDescriptor{Peer=d.Peer,Generation=d.Generation,CheckpointHash=d.CheckpointHash,World=d.World,Cut=d.Cut,Sections=(BootstrapSectionInfo[])d.Sections.Clone()};
 public static bool Valid(BootstrapPacket p)
 {
  if(p==null||p.Peer==0||p.Generation==0||(byte)p.Kind>7)return false;
  switch(p.Kind){case BootstrapKind.Begin:return Valid(p.Descriptor)&&p.Descriptor.Peer==p.Peer&&p.Descriptor.Generation==p.Generation;
   case BootstrapKind.Chunk:return (byte)p.Section<SectionCount&&p.Offset<=MaxSectionBytes&&p.Data!=null&&p.Data.Length>0&&p.Data.Length<=MaxChunkBytes&&p.Data.Length<=MaxSectionBytes-p.Offset;
   case BootstrapKind.Journal:return p.Cursor!=0&&p.Cursor!=ulong.MaxValue&&p.Data!=null&&p.Data.Length>0&&p.Data.Length<=MaxChunkBytes;
   case BootstrapKind.Commit:case BootstrapKind.Acknowledge:return p.Validated==AllSections&&p.Cursor!=ulong.MaxValue;
   case BootstrapKind.Seal:return p.Cursor!=ulong.MaxValue;
   case BootstrapKind.Abort:return p.Reason>0&&p.Reason<=16;
   default:return true;}
 }
 public static void Write(BitWriter w,BootstrapPacket p)
 {
  if(w==null)throw new ArgumentNullException("w");if(!Valid(p))throw new ArgumentException("bootstrap packet");
  w.WriteByte(1);w.WriteByte((byte)p.Kind);w.WriteULong(p.Peer);w.WriteUInt(p.Generation);
  switch(p.Kind){case BootstrapKind.Begin:var d=p.Descriptor;w.WriteString(d.World,64);w.WriteUInt(d.CheckpointHash);w.WriteULong(d.Cut);w.WriteByte((byte)d.Sections.Length);foreach(var s in d.Sections){w.WriteByte((byte)s.Section);w.WriteUInt(s.Length);w.WriteUInt(s.Hash);}break;
   case BootstrapKind.Chunk:w.WriteByte((byte)p.Section);w.WriteUInt(p.Offset);w.WriteUShort((ushort)p.Data.Length);w.WriteBytes(p.Data,0,p.Data.Length);break;
   case BootstrapKind.Journal:w.WriteULong(p.Cursor);w.WriteUShort((ushort)p.Data.Length);w.WriteBytes(p.Data,0,p.Data.Length);break;
   case BootstrapKind.Finish:w.WriteUInt(p.Hash);break;
   case BootstrapKind.Seal:w.WriteULong(p.Cursor);break;
   case BootstrapKind.Commit:case BootstrapKind.Acknowledge:w.WriteUInt(p.Hash);w.WriteUInt(p.Validated);w.WriteULong(p.Cursor);break;
   case BootstrapKind.Abort:w.WriteByte(p.Reason);break;}
 }
 public static bool TryRead(BitReader r,out BootstrapPacket packet)
 {
  packet=null;if(r==null||r.Overflow||r.RemainingBits<112)return Fail(r);byte version=r.ReadByte();var p=new BootstrapPacket{Kind=(BootstrapKind)r.ReadByte(),Peer=r.ReadULong(),Generation=r.ReadUInt()};
  switch(p.Kind){case BootstrapKind.Begin:
    var d=new BootstrapDescriptor{Peer=p.Peer,Generation=p.Generation,World=r.ReadString(64),CheckpointHash=r.ReadUInt(),Cut=r.ReadULong()};int count=r.ReadByte();if(r.Overflow||count!=SectionCount||r.RemainingBits!=count*72)return Fail(r);d.Sections=new BootstrapSectionInfo[count];for(int i=0;i<count;i++)d.Sections[i]=new BootstrapSectionInfo{Section=(BootstrapSection)r.ReadByte(),Length=r.ReadUInt(),Hash=r.ReadUInt()};p.Descriptor=d;break;
   case BootstrapKind.Chunk:p.Section=(BootstrapSection)r.ReadByte();p.Offset=r.ReadUInt();if(!ReadData(r,out p.Data))return Fail(r);break;
   case BootstrapKind.Journal:p.Cursor=r.ReadULong();if(!ReadData(r,out p.Data))return Fail(r);break;
   case BootstrapKind.Finish:p.Hash=r.ReadUInt();break;
   case BootstrapKind.Seal:p.Cursor=r.ReadULong();break;
   case BootstrapKind.Commit:case BootstrapKind.Acknowledge:p.Hash=r.ReadUInt();p.Validated=r.ReadUInt();p.Cursor=r.ReadULong();break;
   case BootstrapKind.Abort:p.Reason=r.ReadByte();break;
   default:return Fail(r);}
  if(version!=1||r.Overflow||r.RemainingBits!=0||!Valid(p))return Fail(r);packet=p;return true;
 }
 static bool ReadData(BitReader r,out byte[] data){data=null;int length=r.ReadUShort();if(r.Overflow||length<1||length>MaxChunkBytes||r.RemainingBits!=length*8)return false;data=new byte[length];r.ReadBytes(data,0,length);return !r.Overflow;}
 static bool Fail(BitReader r){if(r!=null)r.Invalidate();return false;}
}

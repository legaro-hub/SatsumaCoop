using System;
using MSCCoop.Net;
namespace MSCCoop;

static class MopedKickEvent
{
    public const MessageType Type=(MessageType)116;
    public struct Packet { public byte Actor; public uint Vehicle, Sequence; }
    public static bool Valid(Packet p)=>p.Actor<Protocol.MaxPlayers&&p.Vehicle!=0&&p.Sequence!=0;
    public static void Write(BitWriter writer,Packet p)
    {
        if(!Valid(p))throw new ArgumentException("Invalid moped kick");
        writer.WriteByte(p.Actor);writer.WriteUInt(p.Vehicle);writer.WriteUInt(p.Sequence);
    }
    public static bool Read(BitReader reader,out Packet p)
    {
        p=new Packet {Actor=reader.ReadByte(),Vehicle=reader.ReadUInt(),Sequence=reader.ReadUInt()};
        return !reader.Overflow&&reader.RemainingBits<=7&&reader.Read(reader.RemainingBits)==0&&!reader.Overflow&&Valid(p);
    }
}
sealed class MopedKickGate
{
    readonly uint[] sequences=new uint[Protocol.MaxPlayers];
    readonly double[] times=new double[Protocol.MaxPlayers];
    readonly bool[] seen=new bool[Protocol.MaxPlayers];
    public void Clear(){Array.Clear(sequences,0,sequences.Length);Array.Clear(seen,0,seen.Length);}
    public void Remove(byte actor){if(actor<sequences.Length){sequences[actor]=0;seen[actor]=false;}}
    public bool Accept(MopedKickEvent.Packet p,byte sender,uint currentFrame,byte owner,bool live,bool isMoped,double now)
    {
        if(!MopedKickEvent.Valid(p)||sender!=p.Actor||!live||!isMoped||currentFrame!=p.Vehicle||
            owner!=Ownership.NoOwner&&owner!=p.Actor||double.IsNaN(now)||double.IsInfinity(now)||
            p.Sequence<=sequences[p.Actor]||seen[p.Actor]&&(now<times[p.Actor]||now-times[p.Actor]<.20))return false;
        sequences[p.Actor]=p.Sequence;times[p.Actor]=now;seen[p.Actor]=true;return true;
    }
}

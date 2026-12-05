using System;
using System.Collections.Generic;
namespace MSCCoop.Net;

public enum SharedPaymentAction : byte { Fuel=0, Electricity=1, Phone=2, PumpBegin=3, PumpMeter=4, PumpEnd=5 }
public struct SharedPaymentIntent
{
    public uint Epoch,Sequence,Revision,WalletSequence;
    public SharedPaymentAction Action;
    public byte Pump;
    public float Meter,Reserve;
}
public struct SharedPaymentReceipt
{
    public uint Epoch,Sequence,Revision;
    public byte Actor,Pump;
    public SharedPaymentAction Action;
    public bool Accepted;
    public float Debited;
}
public struct SharedPaymentState
{
    public uint Epoch,Revision,FuelRevision,ElectricityRevision,PhoneRevision;
    public float[] Litres,Debts,Prices;
    public byte[] PumpActors;
    public uint[] PumpLeases;
    public float Electricity,Phone;
    public bool ElectricityDue,PhoneDue;
    public SharedPaymentState Copy()
    {
        var s=this;s.Litres=(float[])Litres.Clone();s.Debts=(float[])Debts.Clone();s.Prices=(float[])Prices.Clone();
        s.PumpActors=(byte[])PumpActors.Clone();s.PumpLeases=(uint[])PumpLeases.Clone();return s;
    }
}
// Fixed local catalogue only: three fuel meters and two shared household bills.
// No peer-selected amount, actor, path or native event can settle a debt.
public static class SharedPaymentMessages
{
    public const MessageType Type=(MessageType)135;
    public const byte NoActor=7;
    public const float Maximum=100000000,MaximumLitres=10000;
    public static bool Range(float value,float max)=>!float.IsNaN(value)&&!float.IsInfinity(value)&&value>=0&&value<=max;
    public static bool Valid(SharedPaymentIntent m)
    {
        if(m.Epoch==0||m.Sequence==0||m.Revision==0||(byte)m.Action>5||!Range(m.Meter,MaximumLitres)||!Range(m.Reserve,Maximum))return false;
        if(m.Action<=SharedPaymentAction.Phone)return m.Pump==0&&m.Meter==0&&(m.Action==SharedPaymentAction.Fuel||m.Reserve==0);
        return m.Pump<3&&m.WalletSequence==0&&m.Reserve==0&&(m.Action!=SharedPaymentAction.PumpBegin||m.Meter==0);
    }
    public static bool Valid(SharedPaymentReceipt m)=>m.Epoch!=0&&m.Sequence!=0&&m.Revision!=0&&m.Actor<Protocol.MaxPlayers&&(byte)m.Action<=5&&m.Pump<3&&Range(m.Debited,Maximum)&&
        (m.Accepted&&m.Action<=SharedPaymentAction.Phone||m.Debited==0);
    public static bool Valid(SharedPaymentState s)
    {
        if(s.Epoch==0||s.Revision==0||s.FuelRevision==0||s.ElectricityRevision==0||s.PhoneRevision==0||s.Litres==null||s.Debts==null||s.Prices==null||s.PumpActors==null||s.PumpLeases==null||
            s.Litres.Length!=3||s.Debts.Length!=3||s.Prices.Length!=3||s.PumpActors.Length!=3||s.PumpLeases.Length!=3||!Range(s.Electricity,Maximum)||!Range(s.Phone,Maximum))return false;
        double total=0;for(int i=0;i<3;i++){for(int j=0;j<i;j++)if(s.PumpActors[i]<Protocol.MaxPlayers&&s.PumpActors[i]==s.PumpActors[j])return false;if(!Range(s.Litres[i],MaximumLitres)||!Range(s.Debts[i],Maximum)||!Range(s.Prices[i],1000)||s.Prices[i]<=0||s.PumpLeases[i]==0||(s.PumpActors[i]>=Protocol.MaxPlayers&&s.PumpActors[i]!=NoActor))return false;total+=s.Debts[i];}
        return total<=Maximum&&(!s.ElectricityDue?s.Electricity==0:true)&&(!s.PhoneDue?s.Phone==0:true);
    }
    static bool Tail(BitReader r)=>!r.Overflow&&r.RemainingBits<8&&r.Read(r.RemainingBits)==0&&!r.Overflow;
    public static void WriteIntent(BitWriter w,SharedPaymentIntent m){if(!Valid(m))throw new ArgumentException("Invalid payment intent");w.WriteByte(1);w.WriteUInt(m.Epoch);w.WriteUInt(m.Sequence);w.WriteByte((byte)m.Action);w.WriteByte(m.Pump);w.WriteUInt(m.Revision);w.WriteUInt(m.WalletSequence);w.WriteFloat(m.Meter);w.WriteFloat(m.Reserve);}
    public static bool ReadIntent(BitReader r,out SharedPaymentIntent m)
    {m=default(SharedPaymentIntent);var x=new SharedPaymentIntent();byte mode=r.ReadByte();x.Epoch=r.ReadUInt();x.Sequence=r.ReadUInt();x.Action=(SharedPaymentAction)r.ReadByte();x.Pump=r.ReadByte();x.Revision=r.ReadUInt();x.WalletSequence=r.ReadUInt();x.Meter=r.ReadFloat();x.Reserve=r.ReadFloat();if(mode!=1||!Tail(r)||!Valid(x)){r.Invalidate();return false;}m=x;return true;}
    public static void WriteReceipt(BitWriter w,SharedPaymentReceipt m){if(!Valid(m))throw new ArgumentException("Invalid payment receipt");w.WriteByte(2);w.WriteUInt(m.Epoch);w.WriteUInt(m.Sequence);w.WriteByte(m.Actor);w.WriteByte((byte)m.Action);w.WriteByte(m.Pump);w.WriteUInt(m.Revision);w.WriteBool(m.Accepted);w.WriteFloat(m.Debited);}
    public static bool ReadReceipt(BitReader r,out SharedPaymentReceipt m)
    {m=default(SharedPaymentReceipt);var x=new SharedPaymentReceipt();byte mode=r.ReadByte();x.Epoch=r.ReadUInt();x.Sequence=r.ReadUInt();x.Actor=r.ReadByte();x.Action=(SharedPaymentAction)r.ReadByte();x.Pump=r.ReadByte();x.Revision=r.ReadUInt();x.Accepted=r.ReadBool();x.Debited=r.ReadFloat();if(mode!=2||!Tail(r)||!Valid(x)){r.Invalidate();return false;}m=x;return true;}
    public static void WriteState(BitWriter w,SharedPaymentState s)
    {if(!Valid(s))throw new ArgumentException("Invalid payment state");w.WriteByte(0);w.WriteUInt(s.Epoch);w.WriteUInt(s.Revision);w.WriteUInt(s.FuelRevision);w.WriteUInt(s.ElectricityRevision);w.WriteUInt(s.PhoneRevision);for(int i=0;i<3;i++){w.WriteFloat(s.Litres[i]);w.WriteFloat(s.Debts[i]);w.WriteFloat(s.Prices[i]);w.WriteByte(s.PumpActors[i]);w.WriteUInt(s.PumpLeases[i]);}w.WriteFloat(s.Electricity);w.WriteFloat(s.Phone);w.WriteBool(s.ElectricityDue);w.WriteBool(s.PhoneDue);}
    public static bool ReadState(BitReader r,out SharedPaymentState s)
    {s=default(SharedPaymentState);var x=new SharedPaymentState{Litres=new float[3],Debts=new float[3],Prices=new float[3],PumpActors=new byte[3],PumpLeases=new uint[3]};byte mode=r.ReadByte();x.Epoch=r.ReadUInt();x.Revision=r.ReadUInt();x.FuelRevision=r.ReadUInt();x.ElectricityRevision=r.ReadUInt();x.PhoneRevision=r.ReadUInt();for(int i=0;i<3;i++){x.Litres[i]=r.ReadFloat();x.Debts[i]=r.ReadFloat();x.Prices[i]=r.ReadFloat();x.PumpActors[i]=r.ReadByte();x.PumpLeases[i]=r.ReadUInt();}x.Electricity=r.ReadFloat();x.Phone=r.ReadFloat();x.ElectricityDue=r.ReadBool();x.PhoneDue=r.ReadBool();if(mode!=0||!Tail(r)||!Valid(x)){r.Invalidate();return false;}s=x;return true;}
}

public sealed class SharedPaymentLedger
{
    public const int ReceiptCapacity=1024;
    struct Saved{public SharedPaymentIntent Intent;public SharedPaymentReceipt Receipt;}
    readonly Dictionary<ulong,Saved> receipts=new Dictionary<ulong,Saved>();readonly Queue<ulong> order=new Queue<ulong>();
    readonly uint[] sequences=new uint[Protocol.MaxPlayers];SharedPaymentState state;
    public SharedPaymentLedger(SharedPaymentState initial){if(!SharedPaymentMessages.Valid(initial))throw new ArgumentException("Invalid initial debts");state=initial.Copy();}
    public SharedPaymentState State=>state.Copy();public int ReceiptCount=>receipts.Count;
    public bool CommitBills(float electricity,bool electricityDue,float phone,bool phoneDue)
    {
        if(!SharedPaymentMessages.Range(electricity,SharedPaymentMessages.Maximum)||!SharedPaymentMessages.Range(phone,SharedPaymentMessages.Maximum))return false;
        if(!electricityDue)electricity=0;if(!phoneDue)phone=0;
        bool e=electricity!=state.Electricity||electricityDue!=state.ElectricityDue,p=phone!=state.Phone||phoneDue!=state.PhoneDue;
        if(!e&&!p)return true;if(state.Revision==uint.MaxValue||e&&state.ElectricityRevision==uint.MaxValue||p&&state.PhoneRevision==uint.MaxValue)return false;
        if(e){state.Electricity=electricity;state.ElectricityDue=electricityDue;state.ElectricityRevision++;}if(p){state.Phone=phone;state.PhoneDue=phoneDue;state.PhoneRevision++;}state.Revision++;return true;
    }
    public bool AnyPump {get{for(int i=0;i<3;i++)if(state.PumpActors[i]!=SharedPaymentMessages.NoActor)return true;return false;}}
    public bool DropActor(byte actor)
    {
        if(actor>=Protocol.MaxPlayers)return false;bool changed=false;for(int i=0;i<3;i++)if(state.PumpActors[i]==actor&&(state.PumpLeases[i]==uint.MaxValue||state.Revision==uint.MaxValue))return false;
        for(int i=0;i<3;i++)if(state.PumpActors[i]==actor){if(state.PumpLeases[i]==uint.MaxValue||state.Revision==uint.MaxValue)return false;state.PumpActors[i]=SharedPaymentMessages.NoActor;state.PumpLeases[i]++;changed=true;}
        if(changed)state.Revision++;return true;
    }
    public void ForgetActor(byte actor)
    {
        DropActor(actor);if(actor>=Protocol.MaxPlayers)return;sequences[actor]=0;var remove=new List<ulong>();foreach(var key in receipts.Keys)if((byte)(key>>32)==actor)remove.Add(key);foreach(var key in remove)receipts.Remove(key);var keep=new Queue<ulong>();while(order.Count>0){ulong key=order.Dequeue();if((byte)(key>>32)!=actor)keep.Enqueue(key);}while(keep.Count>0)order.Enqueue(keep.Dequeue());
    }
    static bool Same(SharedPaymentIntent a,SharedPaymentIntent b)=>a.Epoch==b.Epoch&&a.Sequence==b.Sequence&&a.Revision==b.Revision&&a.WalletSequence==b.WalletSequence&&a.Action==b.Action&&a.Pump==b.Pump&&a.Meter==b.Meter&&a.Reserve==b.Reserve;
    // Permission and debit callbacks are runtime-owned. All packet validation and
    // revision/overflow checks precede either callback or state mutation.
    public bool Apply(byte actor,SharedPaymentIntent m,bool allowed,Func<byte,float,uint,float,bool> debit,out SharedPaymentReceipt result,out bool duplicate)
    {
        result=default(SharedPaymentReceipt);duplicate=false;if(actor>=Protocol.MaxPlayers||!SharedPaymentMessages.Valid(m)||m.Epoch!=state.Epoch)return false;
        ulong key=((ulong)actor<<32)|m.Sequence;Saved old;
        if(receipts.TryGetValue(key,out old)){if(Same(old.Intent,m)){result=old.Receipt;duplicate=true;return result.Accepted;}return false;}
        result=new SharedPaymentReceipt{Epoch=state.Epoch,Sequence=m.Sequence,Actor=actor,Action=m.Action,Pump=m.Pump,Revision=state.Revision};
        if(m.Sequence<=sequences[actor])return false;sequences[actor]=m.Sequence;
        var next=state.Copy();float cost=0;bool ok=allowed&&state.Revision!=uint.MaxValue;
        switch(m.Action)
        {
            case SharedPaymentAction.PumpBegin:
                ok=ok&&m.Revision==state.PumpLeases[m.Pump]&&state.PumpActors[m.Pump]==SharedPaymentMessages.NoActor&&state.PumpLeases[m.Pump]!=uint.MaxValue;
                for(int i=0;i<3;i++)if(state.PumpActors[i]==actor)ok=false;
                if(ok){next.PumpActors[m.Pump]=actor;next.PumpLeases[m.Pump]++;}break;
            case SharedPaymentAction.PumpMeter:
                ok=ok&&m.Revision==state.PumpLeases[m.Pump]&&state.PumpActors[m.Pump]==actor&&m.Meter>=state.Litres[m.Pump]&&state.FuelRevision!=uint.MaxValue;
                if(ok){next.Litres[m.Pump]=m.Meter;next.Debts[m.Pump]=m.Meter*state.Prices[m.Pump];next.FuelRevision++;ok=SharedPaymentMessages.Valid(next);}break;
            case SharedPaymentAction.PumpEnd:
                ok=ok&&m.Revision==state.PumpLeases[m.Pump]&&state.PumpActors[m.Pump]==actor&&state.PumpLeases[m.Pump]!=uint.MaxValue&&m.Meter>=state.Litres[m.Pump]&&(m.Meter==state.Litres[m.Pump]||state.FuelRevision!=uint.MaxValue);
                if(ok){if(m.Meter!=state.Litres[m.Pump]){next.Litres[m.Pump]=m.Meter;next.Debts[m.Pump]=m.Meter*state.Prices[m.Pump];next.FuelRevision++;}next.PumpActors[m.Pump]=SharedPaymentMessages.NoActor;next.PumpLeases[m.Pump]++;ok=SharedPaymentMessages.Valid(next);}break;
            case SharedPaymentAction.Fuel:
                ok=ok&&!AnyPump&&m.Revision==state.FuelRevision&&state.FuelRevision!=uint.MaxValue;
                for(int i=0;i<3;i++){cost+=state.Debts[i];next.Litres[i]=next.Debts[i]=0;}
                if(ok)next.FuelRevision++;break;
            case SharedPaymentAction.Electricity:
                ok=ok&&state.ElectricityDue&&m.Revision==state.ElectricityRevision&&state.ElectricityRevision!=uint.MaxValue;cost=state.Electricity;
                if(ok){next.Electricity=0;next.ElectricityDue=false;next.ElectricityRevision++;}break;
            case SharedPaymentAction.Phone:
                ok=ok&&state.PhoneDue&&m.Revision==state.PhoneRevision&&state.PhoneRevision!=uint.MaxValue;cost=state.Phone;
                if(ok){next.Phone=0;next.PhoneDue=false;next.PhoneRevision++;}break;
        }
        if(m.Action<=SharedPaymentAction.Phone)ok=ok&&cost>0&&SharedPaymentMessages.Range(cost,SharedPaymentMessages.Maximum)&&debit!=null&&debit(actor,cost,m.WalletSequence,m.Reserve);
        if(ok){next.Revision++;state=next;result.Accepted=true;result.Debited=cost;result.Revision=state.Revision;}
        if(order.Count>=ReceiptCapacity){ulong gone=order.Dequeue();receipts.Remove(gone);}order.Enqueue(key);receipts[key]=new Saved{Intent=m,Receipt=result};return result.Accepted;
    }
}

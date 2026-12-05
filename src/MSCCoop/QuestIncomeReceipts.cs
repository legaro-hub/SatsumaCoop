using System;
using System.Collections.Generic;
using MSCCoop.Net;
namespace MSCCoop;

// Taxable native quest income follows the successful wallet collector, never an observer.
// This is an application ACK over the existing quest intent channel, not another cash credit.
sealed class QuestIncomeReceipts
{
    const MessageType Type=(MessageType)69;
    const int Capacity=32;
    const double Retry=.5;
    internal sealed class Ticket
    {
        internal Session Session;internal Connection Peer;internal byte Actor;
        internal uint Sequence;internal float Amount;internal bool Committed;
    }
    readonly Dictionary<Connection,List<Ticket>> pending=new();
    readonly List<Connection> remove=new();
    Session session;uint issued,received;double nextRetry;
    public Func<float> ReadLocalIncome{get;set;}
    public Action<float> WriteLocalIncome{get;set;}
    internal int PendingCount{get{int n=0;foreach(var list in pending.Values)n+=list.Count;return n;}}
    public void Attach(Session value){Detach();session=value;}
    public void Detach(){pending.Clear();remove.Clear();session=null;issued=received=0;nextRetry=0;}
    bool Active=>session!=null&&session.State==SessionState.Connected&&!session.HoldGameMessages;
    static bool Amount(float value)=>!float.IsNaN(value)&&!float.IsInfinity(value)&&value>0&&value<=100000;
    bool CanAdd(float amount,out float total)
    {
        total=0;if(ReadLocalIncome==null||WriteLocalIncome==null)return false;
        float value;try{value=ReadLocalIncome();}catch{return false;}
        if(float.IsNaN(value)||float.IsInfinity(value))return false;
        total=value+amount;return!float.IsNaN(total)&&!float.IsInfinity(total);
    }
    bool Current(Connection peer)
    {
        return peer!=null&&peer.Established&&!peer.Loading&&peer.Slot<Protocol.MaxPlayers&&session!=null&&
            session.Connections.Contains(peer)&&session.Players[peer.Slot]!=null&&session.Players[peer.Slot].Id==peer.Id;
    }
    Connection Peer(byte actor)
    {
        foreach(var peer in session.Connections)if(peer.Slot==actor&&Current(peer))return peer;return null;
    }
    public bool TryReserve(byte actor,float amount,out Ticket ticket)
    {
        ticket=null;if(!Active||!session.IsHost||!Amount(amount)||actor>=Protocol.MaxPlayers||session.Players[actor]==null)return false;
        if(actor==session.LocalSlot)
        {
            float total;if(!CanAdd(amount,out total))return false;
            ticket=new Ticket{Session=session,Actor=actor,Amount=amount};return true;
        }
        var peer=Peer(actor);if(peer==null||issued==uint.MaxValue)return false;
        if(!pending.TryGetValue(peer,out var list)){list=new List<Ticket>();pending.Add(peer,list);}
        if(list.Count>=Capacity)return false;
        ticket=new Ticket{Session=session,Peer=peer,Actor=actor,Amount=amount,Sequence=++issued};list.Add(ticket);return true;
    }
    public void Cancel(Ticket ticket)
    {
        if(ticket==null||ticket.Committed||ticket.Session!=session||ticket.Peer==null)return;
        if(pending.TryGetValue(ticket.Peer,out var list)){list.Remove(ticket);if(list.Count==0)pending.Remove(ticket.Peer);}
    }
    public void Commit(Ticket ticket)
    {
        if(ticket==null||ticket.Committed||ticket.Session!=session)throw new InvalidOperationException("Invalid quest income reservation");
        if(ticket.Peer==null)
        {
            float total;if(!CanAdd(ticket.Amount,out total))throw new InvalidOperationException("Quest income changed during wallet credit");
            WriteLocalIncome(total);ticket.Committed=true;return;
        }
        ticket.Committed=true;nextRetry=0;Update();
    }
    public void Update()
    {
        if(session==null||!session.IsHost)return;
        remove.Clear();foreach(var pair in pending)if(!session.Connections.Contains(pair.Key)||pair.Key.Slot>=Protocol.MaxPlayers||session.Players[pair.Key.Slot]==null||session.Players[pair.Key.Slot].Id!=pair.Key.Id)remove.Add(pair.Key);
        foreach(var peer in remove)pending.Remove(peer);
        if(!Active||session.Now<nextRetry)return;nextRetry=session.Now+Retry;
        foreach(var pair in pending)
        {
            if(!Current(pair.Key))continue;
            // Never send a later receipt past an earlier failed Control enqueue.
            foreach(var ticket in pair.Value)
            {
                if(!ticket.Committed)break;
                var w=session.BeginMessage(Type);w.WriteByte(2);w.WriteUInt(ticket.Sequence);w.WriteFloat(ticket.Amount);
                if(!session.Send(pair.Key,Channel.Control))break;
            }
        }
    }
    public bool Receive(Connection from,byte kind,BitReader reader)
    {
        if(!Active)return false;
        uint sequence=reader.ReadUInt();
        if(kind==2)
        {
            float amount=reader.ReadFloat();
            if(session.IsHost||from!=session.HostConnection||!Current(from)||reader.Overflow||reader.RemainingBits!=0||sequence==0||!Amount(amount))return false;
            if(sequence>received)
            {
                float total;if(!CanAdd(amount,out total))return false;
                WriteLocalIncome(total);received=sequence; // ACK only after the actual local income write.
            }
            var w=session.BeginMessage(Type);w.WriteByte(3);w.WriteUInt(sequence);session.Send(from,Channel.Control);return true;
        }
        if(kind!=3||!session.IsHost||!Current(from)||reader.Overflow||reader.RemainingBits!=0||sequence==0)return false;
        if(!pending.TryGetValue(from,out var list))return true;
        for(int i=0;i<list.Count;i++)if(list[i].Sequence==sequence&&list[i].Committed){list.RemoveAt(i);break;}
        if(list.Count==0)pending.Remove(from);return true;
    }
}

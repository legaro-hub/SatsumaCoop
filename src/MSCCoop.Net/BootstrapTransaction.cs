using System;
using System.Collections.Generic;
namespace MSCCoop.Net;

// A verified transfer is still not admission. Unity applies/validates all sections
// while the joining world is quarantined, then the host validates a final receipt.
public sealed class BootstrapTransaction
{
 public enum Phase { Waiting,Receiving,Received,Validated,Applied,AwaitingCommit,Ready,Aborted }
 public const int MaxJournalBytes=8*1024*1024,MaxJournalMessages=8192;
 readonly ulong host,peer;readonly uint generation;readonly string world;readonly double began,deadline;
 readonly byte[][] data=new byte[BootstrapMessages.SectionCount][];readonly int[] received=new int[BootstrapMessages.SectionCount];
 readonly Queue<BootstrapPacket> journal=new Queue<BootstrapPacket>();
 BootstrapDescriptor descriptor;uint validated;ulong queuedCursor,appliedCursor,sealedCursor;bool sealedJournal;int journalBytes,journalMessages;
 public Phase State{get;private set;}public string Error{get;private set;}public uint ValidatedSections=>validated;public ulong AppliedCursor=>appliedCursor;
 public BootstrapDescriptor Descriptor=>descriptor==null?null:BootstrapMessages.Copy(descriptor);
 public BootstrapTransaction(ulong host,ulong peer,string world,uint generation,double now,double timeout)
 {
  if(host==0||peer==0||host==peer||generation==0||!BootstrapMessages.WorldKey(world)||!Time(now)||!Time(timeout)||timeout<=0||timeout>300)throw new ArgumentException("bootstrap identity/deadline");
  this.host=host;this.peer=peer;this.world=world;this.generation=generation;began=now;deadline=now+timeout;
 }
 static bool Time(double value)=>!double.IsNaN(value)&&!double.IsInfinity(value)&&value>=0;
 public bool Tick(double now){if(State==Phase.Aborted)return false;if(State==Phase.Ready)return true;if(!Time(now)||now<began||now>=deadline)return Abort("bootstrap timeout");return true;}
 bool Abort(string error){State=Phase.Aborted;Error=error;for(int i=0;i<data.Length;i++)data[i]=null;journal.Clear();journalBytes=journalMessages=0;return false;}
 BootstrapSectionInfo Info(int id){foreach(var s in descriptor.Sections)if((byte)s.Section==id)return s;throw new InvalidOperationException();}
 bool SameDescriptor(BootstrapDescriptor d)=>BootstrapMessages.Valid(d)&&BootstrapMessages.ManifestHash(d)==BootstrapMessages.ManifestHash(descriptor)&&d.Peer==descriptor.Peer&&d.Generation==descriptor.Generation;
 public bool Receive(ulong source,BootstrapPacket packet,double now)
 {
  if(!Tick(now)||source!=host)return false;
  if(!BootstrapMessages.Valid(packet)||packet.Peer!=peer)return Abort("invalid bootstrap envelope");
  if(packet.Generation!=generation)return false;
  if(packet.Kind==BootstrapKind.Begin)
  {
   var d=packet.Descriptor;if(d.World!=world)return Abort("wrong world");
   if(State!=Phase.Waiting)return descriptor!=null&&SameDescriptor(d)||Abort("conflicting bootstrap begin");
   descriptor=BootstrapMessages.Copy(d);queuedCursor=appliedCursor=d.Cut;State=Phase.Receiving;
   foreach(var s in d.Sections)data[(byte)s.Section]=new byte[s.Length];return true;
  }
  if(descriptor==null||packet.Generation!=descriptor.Generation)return false; // stale transaction cannot replace the current one.
  if(packet.Kind==BootstrapKind.Abort)return Abort("host aborted bootstrap");
  if(State==Phase.Ready)return false;
  switch(packet.Kind)
  {
   case BootstrapKind.Commit:
    if(State!=Phase.AwaitingCommit||packet.Hash!=BootstrapMessages.ManifestHash(descriptor)||packet.Validated!=BootstrapMessages.AllSections||packet.Cursor!=sealedCursor)return Abort("invalid host admission commit");State=Phase.Ready;return true;
   case BootstrapKind.Chunk:
    if(State!=Phase.Receiving)return Abort("chunk after baseline completion");int id=(byte)packet.Section;var bytes=data[id];int offset=(int)packet.Offset;
    if(offset>received[id]||packet.Data.Length>bytes.Length-offset)return Abort("chunk offset/length");
    if(offset<received[id]){if(packet.Data.Length>received[id]-offset)return Abort("partial duplicate chunk");for(int i=0;i<packet.Data.Length;i++)if(bytes[offset+i]!=packet.Data[i])return Abort("conflicting duplicate chunk");return true;}
    Buffer.BlockCopy(packet.Data,0,bytes,offset,packet.Data.Length);received[id]+=packet.Data.Length;return true;
   case BootstrapKind.Finish:
    if(State!=Phase.Receiving)return (byte)State>=(byte)Phase.Received&&packet.Hash==BootstrapMessages.ManifestHash(descriptor);
    if(packet.Hash!=BootstrapMessages.ManifestHash(descriptor))return Abort("manifest digest");
    for(int i=0;i<data.Length;i++)if(received[i]!=data[i].Length||Fnv.Hash32(data[i],0,data[i].Length)!=Info(i).Hash)return Abort("incomplete/corrupt baseline");
    State=Phase.Received;return true;
   case BootstrapKind.Journal:
    if(sealedJournal||packet.Cursor!=queuedCursor+1||journalMessages>=MaxJournalMessages||packet.Data.Length>MaxJournalBytes-journalBytes)return Abort("journal sequence/budget");
    var copy=(byte[])packet.Data.Clone();journal.Enqueue(new BootstrapPacket{Kind=BootstrapKind.Journal,Peer=peer,Generation=descriptor.Generation,Cursor=packet.Cursor,Data=copy});queuedCursor=packet.Cursor;journalBytes+=copy.Length;journalMessages++;return true;
   case BootstrapKind.Seal:
    if(sealedJournal)return packet.Cursor==sealedCursor||Abort("conflicting journal seal");
    if(packet.Cursor!=queuedCursor)return Abort("journal seal gap");sealedJournal=true;sealedCursor=packet.Cursor;return true;
   default:return Abort("unexpected bootstrap direction");
  }
 }
 public bool ValidateSection(BootstrapSection section,Func<byte[],bool> validate)
 {
  if(State!=Phase.Received&&State!=Phase.Validated)return false;int id=(byte)section;if(id>=data.Length||validate==null)return Abort("missing section validator");uint bit=1u<<id;if((validated&bit)!=0)return true;
  try{if(!validate((byte[])data[id].Clone()))return Abort("semantic section validation failed");}catch{return Abort("semantic section validation threw");}
  validated|=bit;if(validated==BootstrapMessages.AllSections)State=Phase.Validated;return true;
 }
 public bool ApplyBaseline(Func<bool> apply)
 {
  if(State!=Phase.Validated||apply==null)return false;
  try{if(!apply())return Abort("baseline application failed");}catch{return Abort("baseline application threw");}
  State=Phase.Applied;return true;
 }
 public bool DrainJournal(Func<byte[],bool> apply)
 {
  if(State!=Phase.Applied||apply==null)return false;
  while(journal.Count!=0)
  {
   var item=journal.Peek();if(item.Cursor!=appliedCursor+1)return Abort("journal apply sequence");
   try{if(!apply((byte[])item.Data.Clone()))return Abort("journal application failed");}catch{return Abort("journal application threw");}
   journal.Dequeue();journalBytes-=item.Data.Length;appliedCursor=item.Cursor;
  }
  return true;
 }
 public bool TryAcknowledge(out BootstrapPacket acknowledgement)
 {
  acknowledgement=null;if(State!=Phase.Applied&&State!=Phase.AwaitingCommit||!sealedJournal||journal.Count!=0||appliedCursor!=sealedCursor||validated!=BootstrapMessages.AllSections)return false;
  acknowledgement=new BootstrapPacket{Kind=BootstrapKind.Acknowledge,Peer=peer,Generation=descriptor.Generation,Hash=BootstrapMessages.ManifestHash(descriptor),Validated=validated,Cursor=appliedCursor};State=Phase.AwaitingCommit;return true;
 }
}
public sealed class BootstrapAdmission
{
 readonly BootstrapDescriptor descriptor;ulong cursor;bool sealedJournal;
 public bool Ready{get;private set;}public bool Acknowledged{get;private set;}
 public BootstrapAdmission(BootstrapDescriptor descriptor){if(!BootstrapMessages.Valid(descriptor))throw new ArgumentException("descriptor");this.descriptor=BootstrapMessages.Copy(descriptor);}
 public bool Seal(ulong cursor){if(sealedJournal)return this.cursor==cursor;if(cursor<descriptor.Cut||cursor==ulong.MaxValue)return false;this.cursor=cursor;sealedJournal=true;return true;}
 public bool Acknowledge(ulong source,BootstrapPacket packet)
 {
  if(!sealedJournal||source!=descriptor.Peer||!BootstrapMessages.Valid(packet)||packet.Kind!=BootstrapKind.Acknowledge||packet.Peer!=descriptor.Peer||packet.Generation!=descriptor.Generation||packet.Hash!=BootstrapMessages.ManifestHash(descriptor)||packet.Cursor!=cursor||packet.Validated!=BootstrapMessages.AllSections)return false;
  Acknowledged=true;return true;
 }
 public bool TryCommit(out BootstrapPacket packet)
 {
  packet=null;if(!Acknowledged)return false;packet=new BootstrapPacket{Kind=BootstrapKind.Commit,Peer=descriptor.Peer,Generation=descriptor.Generation,Hash=BootstrapMessages.ManifestHash(descriptor),Validated=BootstrapMessages.AllSections,Cursor=cursor};return true;
 }
 public bool CommitSubmitted(bool accepted){if(!Acknowledged||!accepted)return false;Ready=true;return true;}
}

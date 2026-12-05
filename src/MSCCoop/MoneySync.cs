using System;
using System.Collections.Generic;
using System.IO;
using HutongGames.PlayMaker;
using MSCCoop.Net;
using MSCLoader;
namespace MSCCoop;
// Native PlayerMoney is local. Host shadows are used only for persistence and named transactions.
sealed class MoneySync
{
 readonly PlayerPositionSync profiles; readonly WalletFileStore store;
 readonly PersonalWallets wallets=new(Protocol.MaxPlayers);
 readonly string[] keys=new string[Protocol.MaxPlayers];
 readonly Dictionary<uint,float> pending=new(); readonly List<uint> acknowledged=new(); readonly List<uint> retransmit=new(128);
 Dictionary<string,float> saved=new(StringComparer.Ordinal),captured;
 bool closingForSave; Session session; FsmFloat money; float last; uint sequence,revision,acknowledgedSequence; bool initialized; double nextSnapshot,nextDeltaRetry;
 public MoneySync(GameFlow flow,PlayerPositionSync identities,string directory){profiles=identities;store=new WalletFileStore(directory);flow.WorldStarting+=LoadWorld;flow.BeforeHostSave+=CaptureForSave;flow.HostSaveCompleted+=SaveCompleted;profiles.IdentityReady+=IdentityReady;}
 public bool Ready=>money!=null&&initialized;
 public string DebugStatus=>"Деньги: отдельные кошельки; готов="+Ready+"; баланс="+(money==null?0:money.Value)+"; ожидают="+pending.Count;
 public float LocalBalance=>money==null?0:money.Value;
 public void Attach(Session value){Detach();session=value;if(session!=null)session.MessageReceived+=OnMessage;}
 public void Detach(){if(session!=null)session.MessageReceived-=OnMessage;session=null;money=null;initialized=false;closingForSave=false;pending.Clear();for(int i=0;i<keys.Length;i++)keys[i]=null;sequence=revision=acknowledgedSequence=0;nextDeltaRetry=0;retransmit.Clear();}
 public void OnLevelLoaded(){closingForSave=false;money=null;initialized=false;pending.Clear();nextDeltaRetry=0;retransmit.Clear();}
 void LoadWorld(string world){closingForSave=false;for(int i=0;i<keys.Length;i++)keys[i]=null;captured=null;saved=new Dictionary<string,float>(StringComparer.Ordinal);if(session==null||!session.IsHost)return;try{saved=store.Load(world);}catch(Exception e){ModConsole.Warning("Кооператив: кошельки этого мира не прочитаны: "+e.Message);}}
 public void OnGameReady(){closingForSave=false;if(session==null)return;money=PlayMakerGlobals.Instance.Variables.FindFsmFloat("PlayerMoney");if(money==null)return;sequence=revision=acknowledgedSequence=0;pending.Clear();nextDeltaRetry=0;retransmit.Clear();if(session.IsHost){for(byte a=0;a<Protocol.MaxPlayers;a++)Initialize(a);initialized=wallets.Ready(session.LocalSlot);last=money.Value;}else{money.Value=last=0;initialized=false;}}
 void IdentityReady(byte a){if(money!=null&&session!=null&&session.IsHost)Initialize(a);}
 void Initialize(byte a){if(closingForSave)return;string key=profiles.IdentityForSlot(a);if(a>=Protocol.MaxPlayers||!WalletFileStore.ValidIdentity(key)||session.Players[a]==null)return;if(keys[a]==key&&wallets.Ready(a)){SendTotal(a);return;}float value;if(a==session.LocalSlot)value=money.Value;else if(!saved.TryGetValue(key,out value))value=PersonalWallets.StartingMoney;if(!wallets.Initialize(a,value))return;keys[a]=key;saved[key]=value;if(a==session.LocalSlot)initialized=true;SendTotal(a);}
 void ObserveHost(){if(closingForSave||money==null||session==null||!session.IsHost||!initialized)return;if(!wallets.Observe(session.LocalSlot,money.Value))money.Value=wallets.Balance(session.LocalSlot);last=money.Value;Remember(session.LocalSlot);}
 void Remember(byte a){if(a<keys.Length&&keys[a]!=null&&wallets.Ready(a))saved[keys[a]]=wallets.Balance(a);}
 public void Update(){if(closingForSave||money==null||session==null||session.State!=SessionState.Connected)return;if(session.IsHost){ObserveHost();if(session.Now>=nextSnapshot){nextSnapshot=session.Now+1;for(byte a=0;a<Protocol.MaxPlayers;a++)if(session.Players[a]!=null)Initialize(a);}return;}if(!initialized)return;RetryPendingDeltas();if(pending.Count>=128)return;float delta=money.Value-last;if(Math.Abs(delta)<.001f)return;if(!PersonalWallets.Valid(money.Value)||!PersonalWallets.Valid(delta)||sequence==uint.MaxValue){money.Value=last;return;}uint id=++sequence;pending[id]=delta;last=money.Value;SendDelta(id,delta);if(nextDeltaRetry<=session.Now)nextDeltaRetry=session.Now+.5;}
 void SendDelta(uint id,float delta){var w=session.BeginMessage(MessageType.MoneyDelta);w.WriteUInt(id);w.WriteFloat(delta);session.Send(session.HostConnection,Channel.Control);}
 // Reliable submission can still be rejected during a canceled save. Replay only
 // the same unacknowledged intent IDs; the host wallet ledger is idempotent.
 void RetryPendingDeltas(){if(pending.Count==0||session.Now<nextDeltaRetry)return;nextDeltaRetry=session.Now+.5;retransmit.Clear();foreach(var id in pending.Keys)retransmit.Add(id);retransmit.Sort();for(int i=0;i<retransmit.Count&&i<16;i++){uint id=retransmit[i];if(pending.TryGetValue(id,out var delta))SendDelta(id,delta);}}
 void OnMessage(Connection from,MessageType type,BitReader r){if(closingForSave||money==null||session==null||session.State!=SessionState.Connected)return;if(type==MessageType.MoneyDelta&&session.IsHost){uint id=r.ReadUInt();float delta=r.ReadFloat();if(from==null||!from.Established||r.Overflow||r.RemainingBits>7||from.Slot>=Protocol.MaxPlayers||!PersonalWallets.Valid(delta))return;if(!wallets.Ready(from.Slot))Initialize(from.Slot);if(wallets.Delta(from.Slot,id,delta))Remember(from.Slot);SendTotal(from.Slot);}else if(type==MessageType.MoneyTotal&&!session.IsHost){byte actor=r.ReadByte();uint rev=r.ReadUInt(),ack=r.ReadUInt();float value=r.ReadFloat();if(from!=session.HostConnection||r.Overflow||r.RemainingBits>7||actor!=session.LocalSlot||rev==0||!PersonalWallets.Valid(value)||rev<revision||ack<acknowledgedSequence||ack>sequence)return;float unsent=initialized?money.Value-last:0,unconfirmed=0;acknowledged.Clear();foreach(var pair in pending)if(pair.Key<=ack)acknowledged.Add(pair.Key);else unconfirmed+=pair.Value;float adjusted=value+unconfirmed;if(!PersonalWallets.Valid(adjusted)||!PersonalWallets.Valid(adjusted+unsent))return;foreach(uint id in acknowledged)pending.Remove(id);revision=rev;acknowledgedSequence=ack;last=adjusted;money.Value=adjusted+unsent;initialized=true;}}
 void SendTotal(byte a){if(session==null||!session.IsHost||!wallets.Ready(a)||a==session.LocalSlot||session.Players[a]==null)return;Connection target=null;foreach(var c in session.Connections)if(c.Id==session.Players[a].Id){target=c;break;}if(target==null||!target.Established)return;var w=session.BeginMessage(MessageType.MoneyTotal);w.WriteByte(a);w.WriteUInt(wallets.Revision(a));w.WriteUInt(wallets.Sequence(a));w.WriteFloat(wallets.Balance(a));session.Send(target,Channel.Control);}
 public float Balance(byte a){ObserveHost();return wallets.Balance(a);}
 // Native personal deltas must be acknowledged before a named shared payment.
 public bool PreparePayment(out uint appliedSequence){appliedSequence=0;if(closingForSave||!Ready||session==null||session.State!=SessionState.Connected)return false;Update();if(session.IsHost){appliedSequence=wallets.Sequence(session.LocalSlot);return true;}appliedSequence=sequence;return pending.Count==0&&acknowledgedSequence==sequence&&Math.Abs(money.Value-last)<.001f;}
 public bool TryDebit(byte actor,float amount,uint expectedSequence,float reserve=0){if(closingForSave||session==null||!session.IsHost||actor>=Protocol.MaxPlayers||session.Players[actor]==null)return false;ObserveHost();if(wallets.Sequence(actor)!=expectedSequence||!wallets.TryDebit(actor,amount,reserve))return false;try{ApplyBalance(actor);}catch(Exception e){ModConsole.Warning("Кооператив: платёж списан, баланс будет повторён: "+e.Message);}return true;}
 public bool Credit(byte a,float amount){if(closingForSave||session==null||!session.IsHost)return false;ObserveHost();if(!wallets.Credit(a,amount))return false;ApplyBalance(a);return true;}
 public bool CreditPair(byte a,float x,byte b,float y){if(closingForSave||session==null||!session.IsHost)return false;ObserveHost();if(!wallets.CreditPair(a,x,b,y))return false;ApplyBalance(a);ApplyBalance(b);return true;}
 public bool Escrow(byte a,byte b,float amount){if(closingForSave||session==null||!session.IsHost)return false;ObserveHost();if(wallets.Balance(a)+amount>PersonalWallets.Maximum||wallets.Balance(b)+amount>PersonalWallets.Maximum||!wallets.Escrow(a,b,amount))return false;ApplyBalance(a);ApplyBalance(b);return true;}
 void ApplyBalance(byte a){Remember(a);if(a==session.LocalSlot&&money!=null)money.Value=last=wallets.Balance(a);else SendTotal(a);}
 public void CaptureForSave(){if(closingForSave||session==null||!session.IsHost)return;ObserveHost();for(byte a=0;a<Protocol.MaxPlayers;a++)Remember(a);captured=new Dictionary<string,float>(saved,StringComparer.Ordinal);closingForSave=true;}
 public void CancelSavePreparation(){closingForSave=false;captured=null;}
 void SaveCompleted(string world){if(captured==null)return;try{store.Save(world,captured);}catch(Exception e){ModConsole.Warning("Кооператив: не удалось сохранить отдельные кошельки: "+e.Message);}captured=null;}
 public void Dump(TextWriter w){w.WriteLine("local\t"+DebugStatus+"\tclosing="+closingForSave);w.WriteLine("actor\tready\tbalance\tsequence\trevision\tidentity");for(byte a=0;a<Protocol.MaxPlayers;a++)w.WriteLine(a+"\t"+wallets.Ready(a)+"\t"+wallets.Balance(a)+"\t"+wallets.Sequence(a)+"\t"+wallets.Revision(a)+"\t"+keys[a]);}
}

using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using MSCCoop.Net;
namespace MSCCoop;

// A display name lives inside this one native campaign, never in a filename or slot.
// Local menu drafts, committed save metadata and a guest's host title are separate.
sealed class CampaignIdentity
{
    public const string Tag="SATCOOP_CAMPAIGN_NAME",Fallback="Лето 1995";
    public const string DaysTag="SATCOOP_CAMPAIGN_DAYS",WeekdayTag="SATCOOP_CAMPAIGN_DAYS_WEEKDAY",PendingTag="SATCOOP_CAMPAIGN_DAYS_PENDING";
    const long MaxSaveBytes=64L*1024*1024;
    internal interface ITagStore {bool Exists(string file);string Read(string file);void Write(string file,string value);bool ExistsInt(string file,string tag);int ReadInt(string file,string tag);void WriteInt(string file,string tag,int value);}
    sealed class NativeTagStore:ITagStore
    {
        [MethodImpl(MethodImplOptions.NoInlining)]public bool Exists(string file)=>ES2.Exists(file+"?tag="+Tag);
        [MethodImpl(MethodImplOptions.NoInlining)]public string Read(string file)=>ES2.Load<string>(file+"?tag="+Tag);
        [MethodImpl(MethodImplOptions.NoInlining)]public void Write(string file,string value)=>ES2.Save<string>(value,file+"?tag="+Tag);
        [MethodImpl(MethodImplOptions.NoInlining)]public bool ExistsInt(string file,string tag)=>ES2.Exists(file+"?tag="+tag);
        [MethodImpl(MethodImplOptions.NoInlining)]public int ReadInt(string file,string tag)=>ES2.Load<int>(file+"?tag="+tag);
        [MethodImpl(MethodImplOptions.NoInlining)]public void WriteInt(string file,string tag,int value)=>ES2.Save<int>(value,file+"?tag="+tag);
    }
    readonly ITagStore store;readonly Func<string,string> readWorld;
    Session session;string saveRoot,localName,localWorld,draft,remoteName,expectedRemoteWorld,expectedRemoteName,freshPreviousWorld,freshDayWorld;
    int localDays=-1,remoteDays=-1;byte localStartMode,remoteStartMode;bool startFreshPending;
    bool loaded,draftSet,freshPrepared,remoteReceived;Connection remoteSource;
    uint generation,revision,receivedGeneration,receivedRevision;
    CampaignNameState current;bool hasCurrent;double nextSeed,nextRetry;
    sealed class Debt(Connection peer,CampaignNameState state){public readonly Connection Peer=peer;public readonly CampaignNameState State=state;}
    readonly List<Debt> debts=new();
    public CampaignIdentity():this(new NativeTagStore(),WorldIdentity.ReadExisting){}
    internal CampaignIdentity(ITagStore store,Func<string,string> readWorld)
    {this.store=store??throw new ArgumentNullException("store");this.readWorld=readWorld??throw new ArgumentNullException("readWorld");}
    public string Name(string root)
    {
        if(session!=null&&!session.IsHost)return remoteName??Fallback;
        if(draftSet)return draft;
        LoadLocal(root);return localName??Fallback;
    }
    public int Days(string root)
    {if(session!=null&&!session.IsHost)return remoteDays;if(freshPrepared||startFreshPending)return -1;LoadLocal(root);return localDays;}
    public byte StartMode(string root)
    {if(session!=null&&!session.IsHost)return remoteStartMode;return localStartMode!=CampaignNameMessages.StartUnknown?localStartMode:File.Exists(Path.Combine(root,WorldIdentity.FileName))?CampaignNameMessages.StartContinue:CampaignNameMessages.StartFresh;}
    public bool TrySetStartMode(bool fresh)
    {if(session!=null&&!session.IsHost)return false;localStartMode=fresh?CampaignNameMessages.StartFresh:CampaignNameMessages.StartContinue;startFreshPending=fresh;if(!fresh){freshPrepared=false;freshPreviousWorld=freshDayWorld=null;}return true;}
    public void ResetStartMode(){localStartMode=CampaignNameMessages.StartUnknown;startFreshPending=freshPrepared=false;freshPreviousWorld=freshDayWorld=null;}
    public bool TrySetDraft(string value)
    {
        if(session!=null&&!session.IsHost)return false;
        var name=CampaignNameMessages.Sanitize(value);if(!CampaignNameMessages.ValidName(name))return false;
        draft=name;draftSet=true;return true;
    }
    public void PrepareFresh()
    {if(session!=null&&!session.IsHost)return;LoadLocal(saveRoot);freshDayWorld=null;freshPreviousWorld=localWorld;freshPrepared=true;localStartMode=CampaignNameMessages.StartFresh;startFreshPending=true;if(!draftSet){draft=Fallback;draftSet=true;}}
    public void InvalidateLocal(){loaded=false;localName=localWorld=freshDayWorld=null;localDays=-1;}
    void LoadLocal(string root)
    {
        if(loaded&&saveRoot==root)return;saveRoot=root;loaded=true;localName=Fallback;localWorld="";localDays=-1;
        try{localName=ReadExisting(root,store)??Fallback;localWorld=readWorld(root)??"";}catch{localName=Fallback;localWorld="";}
        try{localDays=ReadDays(root,store);}catch{localDays=-1;}
    }
    public void Attach(Session value,string root)
    {
        InvalidateLocal();session=value;saveRoot=root;debts.Clear();hasCurrent=false;nextSeed=nextRetry=0;revision=0;
        remoteDays=-1;remoteStartMode=CampaignNameMessages.StartUnknown;remoteName=expectedRemoteWorld=expectedRemoteName=null;remoteReceived=false;remoteSource=null;receivedGeneration=receivedRevision=0;
        generation=BitConverter.ToUInt32(Guid.NewGuid().ToByteArray(),0);if(generation==0)generation=1;
    }
    public void Detach()
    {
        session=null;freshDayWorld=null;debts.Clear();hasCurrent=false;remoteDays=-1;remoteStartMode=CampaignNameMessages.StartUnknown;remoteName=expectedRemoteWorld=expectedRemoteName=null;remoteSource=null;remoteReceived=false;
        receivedGeneration=receivedRevision=0;nextSeed=nextRetry=0;
    }
    public string CommitHost(string root,string world,Action backup)
    {
        if(session==null||!session.IsHost)throw new IOException("Только хозяин может записать название кампании.");
        string name=draftSet?draft:ReadExisting(root,store)??Fallback;
        if(freshPrepared&&WorldIdentity.Valid(freshPreviousWorld)&&freshPreviousWorld==world)throw new IOException("Новая кампания ещё не записала новый штатный мир.");
        bool provedFresh=freshPrepared;
        if(provedFresh||freshDayWorld!=world)freshDayWorld=null;
        // Native GenerateID precedes the SUN defaults. Only GameReady can prove day zero.
        int days=provedFresh?-1:ReadDays(root,store);
        var committed=CommitMetadata(root,world,name,days,backup,store,readWorld);
        saveRoot=root;localName=committed;localWorld=world;localDays=ReadDays(root,store);loaded=true;draft=null;draftSet=freshPrepared=false;startFreshPending=false;freshPreviousWorld=null;
        if(provedFresh)freshDayWorld=world;
        hasCurrent=false;nextSeed=0;return committed;
    }
    // This proof exists only in this live fresh-start attempt and is consumed once, even on failure.
    public bool CompleteFreshDays(string root,string world,int nativeDay,Action backup)
    {
        string expected=freshDayWorld;freshDayWorld=null;
        if(expected==null||session==null||!session.IsHost)return false;
        localDays=-1;hasCurrent=false;nextSeed=0;
        if(expected!=world||world!=localWorld||saveRoot!=root||!WorldIdentity.Valid(world))return false;
        var file=SavePath(root,true);
        if(readWorld(root)!=world||nativeDay!=1||!store.ExistsInt(file,"WorldDay")||store.ReadInt(file,"WorldDay")!=1)return false;
        CommitMetadata(root,world,localName??Fallback,0,backup,store,readWorld);
        localDays=ReadDays(root,store);
        if(localDays!=0)throw new IOException("Нулевой день новой кампании не подтверждён.");
        return true;
    }
    public void EnterMenu(){freshDayWorld=null;expectedRemoteWorld=expectedRemoteName=null;}
    public void ObserveDays(string world,int days)
    {if(freshDayWorld!=null&&world!=freshDayWorld)freshDayWorld=null;if(session!=null&&session.IsHost&&world==localWorld&&days>=-1&&days<=CampaignNameMessages.MaxDays)localDays=days;}
    public void MarkSavePending(string root,string world,Action backup)
    {
        freshDayWorld=null;
        if(session==null||!session.IsHost||world!=localWorld)throw new IOException("Неверный мир для начала сохранения счётчика дней.");
        var file=SavePath(root,true);if(readWorld(root)!=world)throw new IOException("Мир изменился до начала сохранения счётчика дней.");
        if(store.ExistsInt(file,PendingTag)&&store.ReadInt(file,PendingTag)==1)return;
        backup();if(readWorld(root)!=world)throw new IOException("Мир изменился после резервной копии журнала дней.");
        var before=File.ReadAllBytes(file);
        try{store.WriteInt(file,PendingTag,1);if(readWorld(root)!=world||!store.ExistsInt(file,PendingTag)||store.ReadInt(file,PendingTag)!=1)throw new IOException("Журнал дней не подтверждён.");}
        catch(Exception e)
        {
            try{File.WriteAllBytes(file,before);if(!Same(File.ReadAllBytes(file),before))throw new IOException("Байты сохранения не восстановились.");}
            catch(Exception restore){throw new IOException("Журнал дней не записан, восстановление сохранения не подтверждено.",restore);}
            throw new IOException("Журнал дней не записан; исходные байты сохранения восстановлены.",e);
        }
    }
    public void SaveDays(string root,string world,int days,int weekday,Action backup)
    {
        freshDayWorld=null;
        if(session==null||!session.IsHost||world!=localWorld)throw new IOException("Неверный мир для счётчика дней.");
        var file=SavePath(root,true);
        if(weekday<1||weekday>7||!store.ExistsInt(file,"WorldDay")||store.ReadInt(file,"WorldDay")!=weekday)days=-1;
        CommitMetadata(root,world,localName??Fallback,days,backup,store,readWorld);localDays=ReadDays(root,store);hasCurrent=false;nextSeed=0;
    }
    public void ValidateSaved(string root,string world)
    {
        if(!WorldIdentity.Valid(world)||readWorld(root)!=world)throw new IOException("Название относится к другому миру.");
        if(ReadDays(root,store)!=localDays)throw new IOException("Счётчик дней после сохранения не подтверждён.");
        if((ReadExisting(root,store)??Fallback)!=(localName??Fallback))throw new IOException("Название кампании после сохранения не подтверждено.");
    }
    public void UseTransferred(string root,string world)
    {
        if(session==null||session.IsHost||!WorldIdentity.Valid(world)||readWorld(root)!=world)throw new IOException("Неверный мир для названия кампании хозяина.");
        expectedRemoteWorld=world;expectedRemoteName=remoteName=ReadExisting(root,store)??Fallback;remoteDays=ReadDays(root,store);
    }
    bool Active=>session!=null&&session.State==SessionState.Connected;
    bool CurrentPeer(Connection peer)=>peer!=null&&peer.Established&&session.Connections.Contains(peer)&&peer.Slot<Protocol.MaxPlayers&&session.Players[peer.Slot]!=null&&session.Players[peer.Slot].Id==peer.Id;
    CampaignNameState State(string root)
    {
        string name=Name(root);int days=Days(root);byte mode=StartMode(root);string world=draftSet||freshPrepared?"":localWorld??"";
        if(!hasCurrent||current.Name!=name||current.WorldKey!=world||current.Days!=days||current.StartMode!=mode)
        {
            revision++;if(revision==0)revision++;
            current=new CampaignNameState{Generation=generation,Revision=revision,WorldKey=world,Name=name,Days=days,StartMode=mode};hasCurrent=true;
        }
        return current;
    }
    bool Send(Debt debt)
    {var w=session.BeginMessage(CampaignNameMessages.Type);CampaignNameMessages.Write(w,debt.State);return session.Send(debt.Peer,Channel.Control);}
    void Queue(Connection peer,CampaignNameState state)
    {
        if(!CurrentPeer(peer))return;
        for(int i=debts.Count-1;i>=0;i--)if(ReferenceEquals(debts[i].Peer,peer))debts.RemoveAt(i);
        var debt=new Debt(peer,state);if(!Send(debt)&&debts.Count<Protocol.MaxPlayers)debts.Add(debt);
    }
    public void Update(string root)
    {
        if(!Active||!session.IsHost)return;
        var state=State(root);
        if(session.Now>=nextRetry)
        {
            nextRetry=session.Now+.25;
            for(int i=debts.Count-1;i>=0;i--)
            {
                var debt=debts[i];
                if(!CurrentPeer(debt.Peer)||debt.State.Generation!=state.Generation||debt.State.Revision!=state.Revision||Send(debt))debts.RemoveAt(i);
            }
        }
        if(session.Now<nextSeed)return;nextSeed=session.Now+1;
        foreach(var peer in session.Connections)Queue(peer,state);
    }
    public void OnMessage(Connection from,BitReader reader)
    {
        if(!Active||session.IsHost||!ReferenceEquals(from,session.HostConnection)||!CurrentPeer(from))return;
        if(!CampaignNameMessages.TryRead(reader,out var state))return;
        // The transferred native save is the title baseline once a world is known.
        // A delayed lobby draft must never rewind its committed name.
        if(expectedRemoteWorld!=null&&(state.WorldKey!=expectedRemoteWorld||state.Name!=expectedRemoteName))return;
        if(!ReferenceEquals(remoteSource,from)){remoteSource=from;remoteReceived=false;receivedGeneration=receivedRevision=0;}
        if(remoteReceived&&(state.Generation!=receivedGeneration||unchecked((int)(state.Revision-receivedRevision))<=0))return;
        remoteReceived=true;receivedGeneration=state.Generation;receivedRevision=state.Revision;remoteName=state.Name;remoteDays=state.Days;remoteStartMode=state.StartMode;
    }
    public string DebugStatus=>"draft="+draftSet+";fresh="+freshPrepared+";freshDayPending="+(freshDayWorld!=null)+";remote="+remoteReceived+";revision="+(session!=null&&session.IsHost?revision:receivedRevision)+";days="+(session!=null&&!session.IsHost?remoteDays:localDays)+";mode="+(session!=null&&!session.IsHost?remoteStartMode:localStartMode)+";debt="+debts.Count;
    static string SavePath(string root,bool required)
    {
        if(string.IsNullOrEmpty(root)||!Path.IsPathRooted(root)||root.IndexOf('?')>=0||root.IndexOf('#')>=0)throw new IOException("Некорректная папка названия кампании.");
        var file=Path.Combine(Path.GetFullPath(root),WorldIdentity.FileName);
        if(!File.Exists(file)){if(required)throw new IOException("Не найдено штатное сохранение кампании.");return null;}
        long length=new FileInfo(file).Length;if(length<=0||length>MaxSaveBytes)throw new IOException("Недопустимый размер сохранения кампании.");return file;
    }
    internal static string ReadExisting(string root,ITagStore store)
    {
        var file=SavePath(root,false);if(file==null)return null;
        try
        {
            if(!store.Exists(file))return null;var value=store.Read(file);
            if(!CampaignNameMessages.ValidName(value))throw new IOException("Повреждено название кампании в сохранении.");return value;
        }
        catch(IOException){throw;}catch(Exception e){throw new IOException("Не удалось прочитать название кампании.",e);}
    }
    internal static int ReadDays(string root,ITagStore store)
    {
        var file=SavePath(root,false);if(file==null||!store.ExistsInt(file,DaysTag))return -1;
        int days=store.ReadInt(file,DaysTag);if(days< -1||days>CampaignNameMessages.MaxDays)throw new IOException("Повреждён счётчик дней кампании.");
        if(days<0)return -1;
        if(!store.ExistsInt(file,PendingTag)||store.ReadInt(file,PendingTag)!=0)return -1;
        if(!store.ExistsInt(file,WeekdayTag)||!store.ExistsInt(file,"WorldDay"))return -1;
        int native=store.ReadInt(file,"WorldDay"),baseline=store.ReadInt(file,WeekdayTag);
        return native>=1&&native<=7&&native==baseline?days:-1;
    }
    internal static string CommitMetadata(string root,string world,string name,int days,Action backup,ITagStore store,Func<string,string> readWorld)
    {
        if(!WorldIdentity.Valid(world)||!CampaignNameMessages.ValidName(name)||days< -1||days>CampaignNameMessages.MaxDays||backup==null||store==null||readWorld==null)throw new IOException("Недопустимые метаданные кампании.");
        var file=SavePath(root,true);if(readWorld(root)!=world)throw new IOException("Мир изменился до записи метаданных.");
        int weekday=store.ExistsInt(file,"WorldDay")?store.ReadInt(file,"WorldDay"):0;
        if(days>=0&&(weekday<1||weekday>7))days=-1;
        int baseline=days>=0?weekday:0;
        bool same=ReadExisting(root,store)==name&&store.ExistsInt(file,DaysTag)&&store.ReadInt(file,DaysTag)==days&&store.ExistsInt(file,WeekdayTag)&&store.ReadInt(file,WeekdayTag)==baseline&&store.ExistsInt(file,PendingTag)&&store.ReadInt(file,PendingTag)==0;
        if(same)return name;
        backup();if(readWorld(root)!=world)throw new IOException("Мир изменился после резервной копии метаданных.");
        if((store.ExistsInt(file,"WorldDay")?store.ReadInt(file,"WorldDay"):0)!=weekday)throw new IOException("Штатный день изменился до записи метаданных.");
        var before=File.ReadAllBytes(file);
        try
        {
            if(ReadExisting(root,store)!=name)store.Write(file,name);
            if(!store.ExistsInt(file,DaysTag)||store.ReadInt(file,DaysTag)!=days)store.WriteInt(file,DaysTag,days);
            if(!store.ExistsInt(file,WeekdayTag)||store.ReadInt(file,WeekdayTag)!=baseline)store.WriteInt(file,WeekdayTag,baseline);
            if(!store.ExistsInt(file,PendingTag)||store.ReadInt(file,PendingTag)!=0)store.WriteInt(file,PendingTag,0);
            if(readWorld(root)!=world||ReadExisting(root,store)!=name||!store.ExistsInt(file,DaysTag)||store.ReadInt(file,DaysTag)!=days||!store.ExistsInt(file,WeekdayTag)||store.ReadInt(file,WeekdayTag)!=baseline||!store.ExistsInt(file,PendingTag)||store.ReadInt(file,PendingTag)!=0||(store.ExistsInt(file,"WorldDay")?store.ReadInt(file,"WorldDay"):0)!=weekday)throw new IOException("Запись метаданных кампании не подтверждена.");
        }
        catch(Exception e)
        {
            try{File.WriteAllBytes(file,before);if(!Same(File.ReadAllBytes(file),before))throw new IOException("Байты сохранения не восстановились.");}
            catch(Exception restore){throw new IOException("Метаданные не записаны, восстановление сохранения не подтверждено.",restore);}
            throw new IOException("Метаданные не записаны; исходные байты сохранения восстановлены.",e);
        }
        return name;
    }
    static bool Same(byte[] a,byte[] b){if(a.Length!=b.Length)return false;for(int i=0;i<a.Length;i++)if(a[i]!=b[i])return false;return true;}
    internal static string Commit(string root,string world,string name,Action backup,ITagStore store,Func<string,string> readWorld)
    {
        if(!WorldIdentity.Valid(world)||!CampaignNameMessages.ValidName(name)||backup==null||store==null||readWorld==null)throw new IOException("Недопустимое название или контекст кампании.");
        var file=SavePath(root,true);if(readWorld(root)!=world)throw new IOException("Сохраняемый мир изменился до записи названия.");
        if(ReadExisting(root,store)==name)return name;
        backup();
        if(readWorld(root)!=world)throw new IOException("Мир изменился после резервной копии названия.");
        if(ReadExisting(root,store)==name)return name;
        var before=File.ReadAllBytes(file);
        try
        {
            store.Write(file,name);
            if(readWorld(root)!=world||ReadExisting(root,store)!=name)throw new IOException("Запись названия кампании не подтверждена.");
        }
        catch(Exception e)
        {
            try{File.WriteAllBytes(file,before);if(!Same(File.ReadAllBytes(file),before))throw new IOException("Байты сохранения не восстановились.");}
            catch(Exception restore){throw new IOException("Запись названия и откат не подтверждены; используйте резервную копию.",restore);}
            throw new IOException("Название не записано; исходное сохранение восстановлено.",e);
        }
        return name;
    }
}

using System;
using System.Collections.Generic;
using System.Globalization;
using HutongGames.PlayMaker;
using MSCCoop.Net;
using MSCLoader;
using UnityEngine;

namespace MSCCoop;

// Native PlayMaker chooses the variation first. This hook observes the resulting AudioSource clip;
// the receiver plays that exact asset, never a second native random choice or the speaker's FSM.
sealed class VoiceSync
{
    const string FunctionsPath = "PLAYER/Pivot/AnimPivot/Camera/FPSCamera";
    const string SpeechPath = FunctionsPath + "/SpeakDatabase";
    const string TestEvent = "SATCOOP_TEST_SWEAR";
    const double MinInterval = .25;
    const float VoiceRange = 40;
    static readonly string[] GroupNames = { "Swearing", "Drunk", "Fuck" };
    static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    sealed class ClipEntry
    {
        public uint Id;
        public AudioClip Clip;
        public string Name;
    }
    sealed class Watch
    {
        public MasterAudioPlaySound Action;
        public string Group;
    }
    sealed class Capture
    {
        public Watch Watch;
        public string Variation;
        public float Deadline;
    }
    sealed class Incoming
    {
        public ClipEntry Clip;
        public byte Volume;
        public byte Pitch;
        public double Deadline;
    }

    readonly Dictionary<string, MasterAudioGroup> groups = new(StringComparer.Ordinal);
    readonly Dictionary<string, SoundGroupVariation[]> variations = new(StringComparer.Ordinal);
    readonly Dictionary<uint, ClipEntry> clips = new();
    readonly HashSet<uint> ambiguous = new();
    readonly HashSet<PlayMakerFSM> hooked = new();
    readonly List<Capture> captures = new();
    readonly AudioSource[] sources = new AudioSource[Protocol.MaxPlayers];
    readonly Transform[] avatarRoots = new Transform[Protocol.MaxPlayers];
    readonly Transform[] mouths = new Transform[Protocol.MaxPlayers];
    readonly Incoming[] waiting = new Incoming[Protocol.MaxPlayers];
    readonly double[] lastAccepted = new double[Protocol.MaxPlayers];
    Session session;
    PlayMakerFSM speech;
    AudioSource lastNativeSource;
    byte lastRemoteSlot;
    double lastLocalSend = double.NegativeInfinity;
    PlayMakerFSM restoreSpeech;
    int restoreSpeechFrame;
    bool ready;

    public int Sent { get; private set; }
    public int Received { get; private set; }
    public int Played { get; private set; }
    public int Rejected { get; private set; }
    public int Hooked { get; private set; }
    public int CatalogCount => clips.Count;
    public int AmbiguousCount => ambiguous.Count;
    public uint LastLocalClipId { get; private set; }
    public uint LastRemoteClipId { get; private set; }
    public string LastLocalClip { get; private set; } = "";
    public string LastRemoteClip { get; private set; } = "";
    public string LastRejectReason { get; private set; } = "";
    public bool LastNativePlaying => lastNativeSource != null && lastNativeSource.isPlaying;
    public bool LastRemotePlaying => sources[lastRemoteSlot] != null && sources[lastRemoteSlot].isPlaying;
    public Vector3 LastRemotePosition => sources[lastRemoteSlot] == null ? Vector3.zero : sources[lastRemoteSlot].transform.position;
    public float LastRemoteSpatialBlend => sources[lastRemoteSlot] == null ? 0 : sources[lastRemoteSlot].spatialBlend;
    public string DebugStatus => "Голос: клипов=" + clips.Count + "; перехватов=" + Hooked +
        "; отправлено=" + Sent + "; принято=" + Received + "; воспроизведено=" + Played + "; отклонено=" + Rejected +
        "; локальный=" + LastLocalClipId.ToString("x8") + "/" + LastLocalClip +
        "; удалённый=" + LastRemoteClipId.ToString("x8") + "/" + LastRemoteClip +
        "; источникИграет=" + LastRemotePlaying + "; 3D=" + LastRemoteSpatialBlend.ToString("F1", Inv) +
        "; позиция=" + LastRemotePosition.ToString("F2") + "; причина=" + LastRejectReason;

    bool Active => ready && session != null && session.State == SessionState.Connected;

    public void Attach(Session value)
    {
        if (session != null)
        {
            session.MessageReceived -= OnMessage;
            session.PlayerLeft -= OnPlayerLeft;
        }
        session = value;
        session.MessageReceived += OnMessage;
        session.PlayerLeft += OnPlayerLeft;
        for (var i = 0; i < lastAccepted.Length; i++)
            lastAccepted[i] = double.NegativeInfinity;
        lastLocalSend = double.NegativeInfinity;
        Sent = Received = Played = Rejected = 0;
        LastLocalClip = LastRemoteClip = LastRejectReason = "";
        LastLocalClipId = LastRemoteClipId = 0;
    }

    public void Detach()
    {
        if (session != null)
        {
            session.MessageReceived -= OnMessage;
            session.PlayerLeft -= OnPlayerLeft;
        }
        session = null;
        ClearPlayback();
    }

    public void OnLevelLoaded()
    {
        ClearPlayback();
        ready = false;
        speech = null;
        groups.Clear();
        variations.Clear();
        clips.Clear();
        ambiguous.Clear();
        Hooked = 0;
        hooked.RemoveWhere(fsm => fsm == null);
    }

    public void OnGameReady()
    {
        var go = GameObject.Find(SpeechPath);
        speech = go == null ? null : go.GetPlayMaker("Speech");
        if (speech == null || speech.GetState("Swear") == null)
        {
            ModConsole.Warning("Кооператив: штатная система реплик игрока не найдена.");
            return;
        }
        BuildCatalog();
        HookSpeech(speech, new[] { "Swear", "Drunk speech" });
        speech.AddSharedGlobalTransition(TestEvent, "Swear");
        var camera = GameObject.Find(FunctionsPath);
        var functions = camera == null ? null : camera.GetPlayMaker("PlayerFunctions");
        if (functions != null)
            HookSpeech(functions, new[] { "Finger" });
        ready = true;
        ModConsole.Print("Кооператив: голосовых клипов " + clips.Count + ", перехватов " + Hooked +
            ", неоднозначных имён " + ambiguous.Count + ".");
    }

    void BuildCatalog()
    {
        groups.Clear();
        variations.Clear();
        clips.Clear();
        ambiguous.Clear();
        var candidates = new List<AudioClip>();
        foreach (var name in GroupNames)
        {
            var group = MasterAudio.GrabGroup(name, false);
            if (group == null)
                continue;
            groups[name] = group;
            var list = group.GetComponentsInChildren<SoundGroupVariation>(true);
            variations[name] = list;
            foreach (var variation in list)
            {
                var source = variation.VarAudio;
                if (source != null && source.clip != null && !candidates.Contains(source.clip))
                    candidates.Add(source.clip);
            }
        }
        candidates.Sort((a, b) => StringComparer.Ordinal.Compare(a.name, b.name));
        foreach (var clip in candidates)
            AddClip(clip);
    }

    void AddClip(AudioClip clip)
    {
        if (clip == null || string.IsNullOrEmpty(clip.name) || clip.length <= 0 || clip.length > 60)
            return;
        var id = ClipIdForName(clip.name);
        if (ambiguous.Contains(id))
            return;
        if (clips.TryGetValue(id, out var previous))
        {
            if (previous.Clip == clip)
                return;
            // Equal asset names on different assets are ambiguous too; do not pick one by load order.
            clips.Remove(id);
            ambiguous.Add(id);
            return;
        }
        clips[id] = new ClipEntry { Id = id, Name = clip.name, Clip = clip };
    }

    public static uint ClipIdForName(string name) => Fnv.Hash32("voice:" + name);

    void HookSpeech(PlayMakerFSM fsm, string[] stateNames)
    {
        if (!hooked.Add(fsm))
            return;
        foreach (var stateName in stateNames)
        {
            var state = fsm.GetState(stateName);
            if (state == null)
                continue;
            var actions = state.Actions;
            for (var i = 0; i < actions.Length; i++)
            {
                if (actions[i] is not MasterAudioPlaySound sound || Array.IndexOf(GroupNames, sound.soundGroupName.Value) < 0)
                    continue;
                var watch = new Watch { Action = sound, Group = sound.soundGroupName.Value };
                // Immediately after the native action, not at state entry before RandomInt.
                fsm.FsmInject(stateName, () => CaptureNative(watch), index: i + 1);
                Hooked++;
            }
        }
    }

    void CaptureNative(Watch watch)
    {
        if (!Active)
            return;
        var capture = new Capture
        {
            Watch = watch,
            Variation = watch.Action.variationName.Value,
            Deadline = Time.realtimeSinceStartup + .6f,
        };
        // MasterAudio may schedule AudioSource.Play for LateUpdate. Keep this exact selected
        // variation while it starts, rather than asking the native FSM to choose another line.
        if (!TryCapture(capture))
        {
            if (captures.Count == 4)
                captures.RemoveAt(0);
            captures.Add(capture);
        }
    }

    bool TryCapture(Capture capture)
    {
        if (!variations.TryGetValue(capture.Watch.Group, out var list))
            return false;
        SoundGroupVariation chosen = null;
        foreach (var variation in list)
        {
            if (variation == null)
                continue;
            if (!string.IsNullOrEmpty(capture.Variation) && variation.name != capture.Variation)
                continue;
            var source = variation.VarAudio;
            var parameters = variation.PlaySoundParm;
            if (source == null || source.clip == null ||
                (!source.isPlaying && !variation.IsPlaying && !variation.IsWaitingForDelay &&
                 (parameters == null || !parameters.IsPlaying)))
                continue;
            if (chosen == null || variation.LastTimePlayed > chosen.LastTimePlayed)
                chosen = variation;
        }
        if (chosen == null)
            return false;
        var audio = chosen.VarAudio;
        var id = ClipIdForName(audio.clip.name);
        if (!clips.TryGetValue(id, out var clip) || clip.Clip != audio.clip)
        {
            // A resource-backed native variation may have loaded only on first use. Register only
            // a clip reached through one of our three native voice groups, never arbitrary assets.
            AddClip(audio.clip);
            if (!clips.TryGetValue(id, out clip) || clip.Clip != audio.clip)
                return false;
        }
        lastNativeSource = audio;
        LastLocalClip = clip.Name;
        LastLocalClipId = id;
        if (session.Now - lastLocalSend < MinInterval)
        {
            Reject("слишком частая локальная реплика");
            return true;
        }
        lastLocalSend = session.Now;
        var volume = (byte)Mathf.RoundToInt(Mathf.Clamp01(audio.volume) * 255);
        var pitch = (byte)Mathf.RoundToInt(Mathf.Clamp(audio.pitch, .5f, 2f) * 64);
        WriteVoice(session.LocalSlot, id, volume, pitch);
        session.Broadcast(Channel.Control);
        Sent++;
        return true;
    }

    void WriteVoice(byte slot, uint id, byte volume, byte pitch)
    {
        var writer = session.BeginMessage(MessageType.PlayerVoice);
        writer.WriteByte(slot);
        writer.WriteUInt(id);
        writer.WriteByte(volume);
        writer.WriteByte(pitch);
    }

    void OnMessage(Connection from, MessageType type, BitReader reader)
    {
        if (type != MessageType.PlayerVoice)
            return;
        var slot = reader.ReadByte();
        var id = reader.ReadUInt();
        var volume = reader.ReadByte();
        var pitch = reader.ReadByte();
        if (!Active || reader.Overflow || slot >= Protocol.MaxPlayers || pitch < 32 || pitch > 128 ||
            session.Players[slot] == null || slot == session.LocalSlot || from == null || !from.Established)
        {
            Reject("недопустимый голосовой пакет");
            return;
        }
        if ((session.IsHost && from.Slot != slot) || (!session.IsHost && from != session.HostConnection))
        {
            Reject("неверный отправитель голоса");
            return;
        }
        if (!clips.TryGetValue(id, out var clip))
        {
            Reject("неизвестный клип " + id.ToString("x8"));
            return;
        }
        if (session.Now - lastAccepted[slot] < MinInterval)
        {
            Reject("слишком частая удалённая реплика");
            return;
        }
        lastAccepted[slot] = session.Now;
        if (session.IsHost)
        {
            WriteVoice(slot, id, volume, pitch);
            session.Broadcast(Channel.Control, from); // Never echo the native line to its speaker.
        }
        Received++;
        LastRemoteClip = clip.Name;
        LastRemoteClipId = id;
        lastRemoteSlot = slot;
        waiting[slot] = new Incoming { Clip = clip, Volume = volume, Pitch = pitch, Deadline = session.Now + 2 };
        StartWaiting(slot);
    }

    public void Update()
    {
        if (restoreSpeech != null && Time.frameCount > restoreSpeechFrame)
        {
            restoreSpeech.enabled = false;
            restoreSpeech = null;
        }
        if (!Active)
            return;
        for (var i = captures.Count - 1; i >= 0; i--)
        {
            if (TryCapture(captures[i]))
                captures.RemoveAt(i);
            else if (Time.realtimeSinceStartup > captures[i].Deadline)
            {
                captures.RemoveAt(i);
                Reject("не удалось прочитать выбранный штатный клип");
            }
        }
        for (byte slot = 0; slot < sources.Length; slot++)
        {
            if (waiting[slot] != null)
            {
                if (session.Now > waiting[slot].Deadline)
                {
                    waiting[slot] = null;
                    Reject("не найден персонаж для реплики");
                }
                else
                    StartWaiting(slot);
            }
            if (sources[slot] != null && ResolveMouth(slot, out var position))
                sources[slot].transform.position = position;
        }
    }

    void StartWaiting(byte slot)
    {
        var incoming = waiting[slot];
        if (incoming == null || !ResolveMouth(slot, out var position))
            return;
        var source = sources[slot];
        if (source == null)
        {
            var go = new GameObject("SatsumaCoop Voice " + slot);
            source = go.AddComponent<AudioSource>();
            source.playOnAwake = false;
            source.loop = false;
            source.spatialBlend = 1;
            source.rolloffMode = AudioRolloffMode.Linear;
            source.minDistance = 1.5f;
            source.maxDistance = VoiceRange;
            source.dopplerLevel = 0;
            sources[slot] = source;
        }
        source.transform.position = position;
        source.Stop();
        source.clip = incoming.Clip.Clip;
        source.volume = incoming.Volume / 255f;
        source.pitch = incoming.Pitch / 64f;
        source.Play();
        waiting[slot] = null;
        Played++;
    }

    bool ResolveMouth(byte slot, out Vector3 position)
    {
        position = Vector3.zero;
        if (avatarRoots[slot] == null)
        {
            var go = GameObject.Find("MSCCoop Player " + slot);
            if (go == null)
                return false;
            avatarRoots[slot] = go.transform;
            foreach (var child in go.GetComponentsInChildren<Transform>(true))
            {
                if (child.name == "head")
                {
                    mouths[slot] = child;
                    break;
                }
            }
        }
        position = mouths[slot] != null ? mouths[slot].position : avatarRoots[slot].position + Vector3.up * 1.6f;
        return true;
    }

    // Test helper uses the native random/translation/audio actions even while the autonomous bot
    // has disabled keyboard-reading FSMs. Restore that disabled state on the following frame.
    public bool TestSwear()
    {
        if (!Active || speech == null || !speech.gameObject.activeInHierarchy)
            return false;
        if (!speech.enabled)
        {
            restoreSpeech = speech;
            restoreSpeechFrame = Time.frameCount;
            speech.enabled = true;
        }
        speech.SendEvent(TestEvent);
        return true;
    }

    void Reject(string reason)
    {
        Rejected++;
        LastRejectReason = reason;
    }

    void OnPlayerLeft(PlayerInfo player) => Remove(player.Slot);

    void Remove(byte slot)
    {
        if (slot >= sources.Length)
            return;
        if (sources[slot] != null)
        {
            sources[slot].Stop();
            UnityEngine.Object.Destroy(sources[slot].gameObject);
        }
        sources[slot] = null;
        avatarRoots[slot] = mouths[slot] = null;
        waiting[slot] = null;
        lastAccepted[slot] = double.NegativeInfinity;
    }

    void ClearPlayback()
    {
        if (restoreSpeech != null)
            restoreSpeech.enabled = false;
        restoreSpeech = null;
        captures.Clear();
        lastNativeSource = null;
        for (byte slot = 0; slot < sources.Length; slot++)
            Remove(slot);
    }
}

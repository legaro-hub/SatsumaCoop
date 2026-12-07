using System;
using System.Collections.Generic;
using System.IO;
using HutongGames.PlayMaker;
using MSCCoop.Net;
using MSCLoader;
using UnityEngine;

namespace MSCCoop;

// A host packet burst is synchronous: native activation and parenting cannot
// change between its reads. Reuse ancestor results only inside that burst.
// BeginTick drops every result before the next snapshot, including reparented NPCs.
sealed class TickPresenceCache<T> where T : class
{
    readonly Func<T, T> parent;
    readonly Predicate<T> locallyPresent;
    readonly Dictionary<T, bool> values = new();
    readonly List<T> path = new();

    public TickPresenceCache(Func<T, T> getParent, Predicate<T> isLocallyPresent)
    {
        parent = getParent;
        locallyPresent = isLocallyPresent;
    }

    public void BeginTick() { values.Clear(); path.Clear(); }

    public bool IsPresent(T node)
    {
        path.Clear();
        bool present = true;
        for (var current = node; current != null; current = parent(current))
        {
            if (values.TryGetValue(current, out var cached)) { present = cached; break; }
            path.Add(current);
            if (!locallyPresent(current)) { present = false; break; }
        }
        foreach (var item in path) values[item] = present;
        return present;
    }
}

// NPC simulation belongs to the host. A guest receives poses and native animation clips;
// ragdoll bodies are driven individually, rather than running a second physics simulation.
sealed class NpcSync
{
    const int MaxActors = 128, MaxNodes = 2048, BatchSize = 12;
    const double Tick = .1, InactiveTick = 1;
    const float GuestLodDistanceSquared = 150f * 150f;
    static readonly string[] Roots = { "HUMANS", "JOBS", "YARD", "STORE", "REPAIRSHOP", "COPS", "DANCEHALL", "CHURCH", "SOCCER", "KILJUGUY", "INSPECTION", "JAIL", "CABIN", "RALLY" };
    static readonly string[] MotionActions = { "Translate", "MoveTowards", "SetPosition", "SetRotation", "SetEulerAngles", "Rotate", "LookAt", "SmoothLookAt", "SmoothLookAtDirection", "iTweenMoveTo", "iTweenMoveBy", "iTweenRotateTo", "iTweenLookTo", "NavMeshAgentMove", "NavMeshAgentSetDestination", "PlayAnimation", "CrossFadeAnimation", "SetAnimationSpeed", "AnimateFloat", "RigidbodyMovePosition", "RigidbodyMoveRotation" };

    sealed class Node
    {
        public uint Id;
        public string Path;
        public Transform Root;
        public Animation Animation;
        public Rigidbody Body;
        public bool IsActor, TrackActive, ActiveSelf, Target, DynamicBody, Visible, AnimationEnabled;
        public Vector3 Position;
        public Quaternion Rotation;
        public uint Clip, LastFrame;
        public float ClipTime, ClipSpeed;
        public double NextSend;
        public readonly Dictionary<uint, AnimationState> Clips = new();
    }
    struct PacketValue
    {
        public Vector3 Position;
        public Quaternion Rotation;
        public bool Visible, ActiveSelf, DynamicBody, AnimationEnabled;
        public uint Clip;
        public float ClipTime, ClipSpeed;
    }
    readonly List<Node> nodes = new();
    readonly TickPresenceCache<Transform> presence = new(t => t != null ? t.parent : null, t => t != null && (t.gameObject.activeSelf || IsLod(t)));
    readonly Dictionary<uint, Node> byId = new();
    sealed class MotionSkip : FsmStateAction
    {
        public MotionReplacement Binding;
        public override void OnEnter()
        {
            if(Binding!=null){Binding.ProxyEntered=true;Binding.ProxyEntryTime=Binding.State.RealStartTime;}
            Finish();
        }
    }
    sealed class MotionReplacement
    {
        public Fsm Controller; public FsmState State; public FsmStateAction Replacement;
        public bool WasActive,WasEntered,WasFinished,ActiveAtBind,ProxyEntered;
        public float BoundEntryTime,ProxyEntryTime,RestoreEntryTime;
    }
    readonly Dictionary<FsmStateAction, MotionReplacement> actions = new();
    readonly HashSet<PlayMakerFSM> failedControllers = new();
    readonly Dictionary<Rigidbody, bool> bodies = new();
    readonly Dictionary<Behaviour, bool> behaviours = new();
    readonly List<PlayMakerFSM> pendingControllers = new();
    readonly HashSet<PlayMakerFSM> queuedControllers = new();
    readonly Dictionary<PlayMakerFSM, double> controllerRetry = new();
    bool guestAuthorityConfigured;
    int controllerCursor;
    Session session;
    Transform localPlayer;
    uint manifest, frame;
    bool ready, matched;
    double nextTick, nextManifest;
    public int Actors { get; private set; }
    public int Unsupported { get; private set; }
    public int Received { get; private set; }
    public int Sent { get; private set; }
    public int Rejected { get; private set; }
    public string DebugStatus => "NPC: персонажей=" + Actors + "; узлов=" + nodes.Count + "; отправлено=" + Sent + "; принято=" + Received + "; отклонено=" + Rejected + "; пропущено=" + Unsupported + "; отложенных=" + pendingControllers.Count + "; каталог=" + manifest.ToString("x8") + "; совпал=" + matched;

    public void Attach(Session value)
    {
        Detach(); session = value; session.MessageReceived += OnMessage;
        Actors = Unsupported = Received = Sent = Rejected = 0;
    }
    public void Detach()
    {
        if (session != null) session.MessageReceived -= OnMessage;
        Reset(); session = null;
    }
    public void OnLevelLoaded() => Reset();
    void Reset()
    {
        ready=false;
        presence.BeginTick();
        var resume=new List<KeyValuePair<FsmStateAction,MotionReplacement>>();
        foreach (var p in actions)
            if(RestoreMotionReferences(p.Key,p.Value))resume.Add(p);
        // Every array/cache is restored before a native OnEnter can switch states.

        foreach (var p in bodies) if (p.Key != null) { p.Key.isKinematic = p.Value; if (!p.Value) { p.Key.velocity = Vector3.zero; p.Key.angularVelocity = Vector3.zero; } }
        foreach (var p in behaviours) if (p.Key != null) p.Key.enabled = p.Value;
        foreach(var p in resume)
            try{ResumeMotion(p.Key,p.Value);}catch(Exception e){ModConsole.Warning("Кооператив: не удалось возобновить движение NPC: "+e.Message);}
        actions.Clear(); failedControllers.Clear(); bodies.Clear(); behaviours.Clear(); nodes.Clear(); byId.Clear();
        pendingControllers.Clear(); queuedControllers.Clear(); controllerRetry.Clear(); guestAuthorityConfigured = false; controllerCursor = 0;
        ready = matched = false; manifest = frame = 0; nextTick = nextManifest = 0;
        Actors = Unsupported = 0; localPlayer = null;
    }

    static bool CurrentEntry(MotionReplacement binding)
    {
        return binding.Controller!=null&&binding.Controller.Started&&ReferenceEquals(binding.Controller.ActiveState,binding.State);
    }
    static bool RestoreMotionReferences(FsmStateAction original,MotionReplacement binding)
    {
        var state=binding.State;var replacement=binding.Replacement;
        var restored=(FsmStateAction[])state.Actions.Clone();
        for(int i=0;i<restored.Length;i++)if(ReferenceEquals(restored[i],replacement))restored[i]=original;
        state.Actions=restored;
        bool current=CurrentEntry(binding);float entry=state.RealStartTime;
        bool cached=current&&binding.ActiveAtBind&&!binding.ProxyEntered&&entry==binding.BoundEntryTime;
        bool enteredProxy=current&&binding.ProxyEntered&&entry==binding.ProxyEntryTime;
        bool resume=enteredProxy&&!cached;
        original.Active=binding.WasActive;original.Entered=binding.WasEntered;original.Finished=binding.WasFinished;
        if(resume){original.Active=true;original.Entered=true;original.Finished=false;binding.RestoreEntryTime=entry;}
        var active=state.ActiveActions;int at=active.IndexOf(replacement);if(at>=0)active[at]=original;
        // Finished proxy skips may already have been removed from ActiveActions.
        // Put back an unfinished original in its native relative order.
        if((cached&&!original.Finished||resume)&&!active.Contains(original))
        {
            int index=Array.IndexOf(restored,original),insert=active.Count;
            for(int i=0;i<active.Count;i++){int other=Array.IndexOf(restored,active[i]);if(other>=0&&other>index){insert=i;break;}}
            active.Insert(insert,original);
        }
        return resume;
    }
    static void ResumeMotion(FsmStateAction original,MotionReplacement binding)
    {
        if(!CurrentEntry(binding)||binding.State.RealStartTime!=binding.RestoreEntryTime)return;
        original.Init(binding.State);original.OnEnter();
    }

    public void OnGameReady()
    {
        Reset();
        if (session == null) return;
        var player = GameObject.Find("PLAYER");
        if (player != null) localPlayer = player.transform;
        var candidates = new List<Animation>();
        foreach (Animation a in Resources.FindObjectsOfTypeAll(typeof(Animation)))
        {
            if (a == null || a.gameObject.hideFlags != HideFlags.None ||
                SkeletonOf(a.transform) == null) continue;
            var top = a.transform.root;
            if (Array.IndexOf(Roots, top.name) < 0 || top.gameObject.activeSelf && !top.gameObject.activeInHierarchy) continue;
            // Only Uncle's branch in the yard is a person. The home also contains animated items.
            if (top.name == "YARD" && !PathOf(a.transform).StartsWith("YARD/UNCLE/")) continue;
            candidates.Add(a);
        }
        candidates.Sort((a, b) => string.CompareOrdinal(PathOf(a.transform), PathOf(b.transform)));
        var seen = new HashSet<Transform>();
        foreach (var a in candidates)
        {
            var skeleton = SkeletonOf(a.transform);
            var root = skeleton == null ? null : skeleton.parent;
            if (root == null) { Unsupported++; continue; }
            if ((root.name == "Char" || root.parent != null && root.parent.name == "Pivot") && root.parent != null) root = root.parent;
            if (root.name == "Pivot" && root.parent != null) root = root.parent;
            if (!seen.Add(root)) continue;
            if (Actors >= MaxActors) { Unsupported++; continue; }
            var n = Add(root, true, a, root.GetComponent<Rigidbody>());
            if (n == null) continue;
            n.TrackActive = true;
            Actors++;
            AddClips(n, a);
            foreach (var body in root.GetComponentsInChildren<Rigidbody>(true))
            {
                if (body.transform != root)
                { var part = Add(body.transform, false, null, body); if (part != null) part.TrackActive = true; }
            }
            foreach (var animation in root.GetComponentsInChildren<Animation>(true))
            {
                if (animation == a) continue;
                var layer = Add(animation.transform, false, animation, animation.GetComponent<Rigidbody>());
                if (layer != null) { layer.Animation = animation; layer.TrackActive = true; AddClips(layer, animation); }
            }
            TrackActivationPath(root, skeleton);
            foreach (var renderer in root.GetComponentsInChildren<SkinnedMeshRenderer>(true))
                TrackActivationPath(root, renderer.transform);
            // Live meshes and ragdolls are separate native activation branches. Bones alone
            // cannot represent the transition from a standing person to a physical ragdoll.
            foreach (var t in root.GetComponentsInChildren<Transform>(true))
            {
                if (t == skeleton || t.name.IndexOf("ragdoll", StringComparison.OrdinalIgnoreCase) >= 0 || t.name.IndexOf("rag doll", StringComparison.OrdinalIgnoreCase) >= 0)
                { var activation = Add(t, false, null, t.GetComponent<Rigidbody>()); if (activation != null) activation.TrackActive = true; }
            }
        }
        nodes.Sort((a, b) => string.CompareOrdinal(a.Path, b.Path));
        manifest = Fnv.Offset32;
        foreach (var n in nodes)
        {
            manifest = Fnv.Hash32(n.Path, manifest);
            var ids = new List<uint>(n.Clips.Keys); ids.Sort();
            foreach (uint id in ids) manifest = Fnv.Hash32(id.ToString("x8"), manifest);
        }
        matched = session.IsHost; ready = true;
        if (Unsupported > 0) ModConsole.Warning("Кооператив: NPC вне поддерживаемого каталога: " + Unsupported + ".");
    }

    static Transform SkeletonOf(Transform transform)
    {
        // Static/sitting NPCs often animate only a hand, head or pelvis. Their skeleton root
        // has no Animation component, so selecting only Animation-on-skeleton loses the actor.
        for (var t = transform; t != null; t = t.parent)
            if (t.name == "skeleton" || t.Find("pelvis") != null && t.Find("bodymesh") != null)
                return t;
        return null;
    }

    void TrackActivationPath(Transform actor, Transform leaf)
    {
        for (var t = leaf; t != null && t != actor; t = t.parent)
        {
            var node = Add(t, false, null, t.GetComponent<Rigidbody>());
            if (node != null) node.TrackActive = true;
        }
    }

    static bool IsLod(Transform transform) => transform.name == "LOD" || transform.name.StartsWith("LOD_", StringComparison.Ordinal);

    void AddClips(Node node, Animation animation)
    {
        var ambiguous = new HashSet<uint>();
        foreach (AnimationState state in animation)
        {
            uint id = Fnv.Hash32("npc-clip:" + state.name);
            if (node.Clips.ContainsKey(id)) ambiguous.Add(id); else node.Clips[id] = state;
        }
        foreach (uint id in ambiguous) { node.Clips.Remove(id); Unsupported++; }
    }

    Node Add(Transform root, bool actor, Animation animation, Rigidbody body)
    {
        if (nodes.Count >= MaxNodes) { Unsupported++; return null; }
        string path = PathOf(root); uint id = Fnv.Hash32("npc:" + path);
        if (byId.TryGetValue(id, out var existing))
        { if (existing.Root == root) return existing; Unsupported++; return null; }
        var n = new Node { Id = id, Path = path, Root = root, IsActor = actor, Animation = animation, Body = body };
        nodes.Add(n); byId[id] = n; return n;
    }

    void TakeGuestAuthority()
    {
        if (guestAuthorityConfigured) return;
        guestAuthorityConfigured = true;
        foreach (var n in nodes)
        {
            if (n.Body != null && !bodies.ContainsKey(n.Body)) { bodies[n.Body] = n.Body.isKinematic; n.Body.isKinematic = true; }
            if (n.Animation != null && !behaviours.ContainsKey(n.Animation)) behaviours[n.Animation] = n.Animation.enabled;
            if (!n.IsActor || n.Root == null) continue;
            foreach (var fsm in n.Root.GetComponentsInChildren<PlayMakerFSM>(true))
                if (fsm != null && queuedControllers.Add(fsm)) pendingControllers.Add(fsm);
            foreach (var behaviour in n.Root.GetComponentsInChildren<Behaviour>(true))
            {
                if (behaviour == null || behaviours.ContainsKey(behaviour)) continue;
                var name = behaviour.GetType().Name;
                if (name == "NavMeshAgent" || name == "AIPath" || name == "NPCMotor" || name == "RandomWalker")
                { behaviours[behaviour] = behaviour.enabled; behaviour.enabled = false; }
            }
        }
    }

    // Lazy native controllers are discovered once, then initialized under a per-frame budget.
    void ContinueGuestAuthority()
    {
        for (int checkedCount = 0; checkedCount < 8 && pendingControllers.Count > 0; checkedCount++)
        {
            if (controllerCursor >= pendingControllers.Count) controllerCursor = 0;
            var fsm = pendingControllers[controllerCursor];
            if (fsm == null) { pendingControllers.RemoveAt(controllerCursor); continue; }
            if (fsm.Fsm == null || !fsm.Fsm.Started || !fsm.gameObject.activeInHierarchy ||
                controllerRetry.TryGetValue(fsm, out var retry) && session.Now < retry) { controllerCursor++; continue; }
            try
            {
                var states = fsm.FsmStates;
                if (states == null) { controllerRetry[fsm] = session.Now + 10; controllerCursor++; continue; }
                bool complete = true;
                foreach (var state in states)
                {
                    if (state == null) continue;
                    var nativeActions = state.Actions;
                    if (nativeActions == null) { complete = false; continue; }
                    foreach (var action in nativeActions)
                        if (action != null && Array.IndexOf(MotionActions, action.GetType().Name) >= 0 && !actions.ContainsKey(action))
                        {
                            // Disabling Enabled only affects the next state entry in this PlayMaker.
                            // Replace its live cached callback too; Skip has the same completion as a disabled native action.
                            var binding=new MotionReplacement{Controller=fsm.Fsm,State=state,WasActive=action.Active,WasEntered=action.Entered,WasFinished=action.Finished,
                                BoundEntryTime=state.RealStartTime,ActiveAtBind=state.ActiveActions.Contains(action)};
                            var replacement = new MotionSkip { Binding=binding, Enabled = action.Enabled, Active = action.Active, Entered = action.Entered, Finished = true }; replacement.Init(state);
                            binding.Replacement=replacement;
                            var changed = (FsmStateAction[])state.Actions.Clone();
                            for (int i = 0; i < changed.Length; i++) if (changed[i] == action) changed[i] = replacement;
                            int at = state.ActiveActions.IndexOf(action); if (at >= 0) state.ActiveActions[at] = replacement;
                            state.Actions = changed; actions[action] = binding;
                        }
                }
                if (complete) { controllerRetry.Remove(fsm); pendingControllers.RemoveAt(controllerCursor); }
                else { controllerRetry[fsm] = session.Now + 10; controllerCursor++; }
            }
            catch (Exception e)
            {
                controllerRetry[fsm] = session.Now + 10;
                controllerCursor++;
                if (failedControllers.Add(fsm))
                {
                    Unsupported++;
                    ModConsole.Warning("Кооператив: пропущен контроллер NPC " + PathOf(fsm.transform) + "/" + fsm.FsmName + ": " + e.Message);
                }
            }
        }
    }

    public void Update()
    {
        if (!ready || session == null || session.State != SessionState.Connected) return;
        if (!session.IsHost) { if (matched) ContinueGuestAuthority(); return; }
        if (session.Now >= nextManifest)
        {
            nextManifest = session.Now + 2;
            var w = session.BeginMessage(MessageType.NpcManifest);
            w.WriteUInt(manifest); w.WriteUInt((uint)nodes.Count); session.Broadcast(Channel.Control);
        }
        if (session.Now < nextTick) return;
        nextTick = session.Now + Tick; frame++;
        presence.BeginTick();
        var send = new List<Node>();
        foreach (var n in nodes)
        {
            if (n.Root == null) continue;
            bool dynamicBody = n.Body != null && !n.Body.isKinematic;
            if (session.Now < n.NextSend) continue;
            n.NextSend = session.Now + (n.Root.gameObject.activeInHierarchy && (n.IsActor || n.Animation != null || dynamicBody) ? Tick : InactiveTick);
            send.Add(n);
        }
        for (int at = 0; at < send.Count; at += BatchSize)
        {
            int count = Math.Min(BatchSize, send.Count - at);
            var w = session.BeginMessage(MessageType.NpcStates);
            w.WriteUInt(manifest); w.WriteUInt(frame); w.WriteByte((byte)count);
            for (int i = 0; i < count; i++) Write(w, send[at + i]);
            session.Broadcast(Channel.State); Sent += count;
        }
    }

    void Write(BitWriter w, Node n)
    {
        var p = n.Root.position; var q = n.Root.rotation;
        w.WriteUInt(n.Id);
        int flags = presence.IsPresent(n.Root) ? 1 : 0;
        if (n.Body != null && !n.Body.isKinematic) flags |= 2;
        if (n.Animation != null && n.Animation.enabled) flags |= 4;
        if (n.Root.gameObject.activeSelf) flags |= 8;
        w.WriteByte((byte)flags);
        w.WriteFloat(p.x); w.WriteFloat(p.y); w.WriteFloat(p.z);
        w.WriteFloat(q.x); w.WriteFloat(q.y); w.WriteFloat(q.z); w.WriteFloat(q.w);
        uint clip = 0; float time = 0, speed = 0;
        if (n.Animation != null && n.Animation.enabled)
            foreach (var pair in n.Clips)
                if (n.Animation.IsPlaying(pair.Value.name))
                { clip = pair.Key; time = Mathf.Repeat(pair.Value.normalizedTime, 1); speed = pair.Value.speed; break; }
        w.WriteUInt(clip); w.WriteFloat(time); w.WriteFloat(speed);
    }

    void OnMessage(Connection from, MessageType type, BitReader r)
    {
        if (type != MessageType.NpcManifest && type != MessageType.NpcStates || !ready || session == null || session.IsHost || session.State != SessionState.Connected || from != session.HostConnection) return;
        uint hash = r.ReadUInt();
        if (type == MessageType.NpcManifest)
        {
            uint count = r.ReadUInt();
            if (r.Overflow || hash != manifest || count != nodes.Count)
            {
                Rejected++;
                if (matched) { Reset(); ModConsole.Warning("Кооператив: каталог NPC не совпал; синхронизация NPC остановлена."); }
                return;
            }
            if (!matched) matched = true;
            TakeGuestAuthority();
            return;
        }
        uint seq = r.ReadUInt(); int number = r.ReadByte();
        if (hash != manifest || !matched || number < 1 || number > BatchSize) { Rejected++; return; }
        // Validate the entire packet before touching any live object.
        var changes = new List<Node>(number); var values = new List<PacketValue>(number);
        for (int i = 0; i < number; i++)
        {
            uint id = r.ReadUInt(); byte flags = r.ReadByte();
            var p = new Vector3(r.ReadFloat(), r.ReadFloat(), r.ReadFloat());
            var q = new Quaternion(r.ReadFloat(), r.ReadFloat(), r.ReadFloat(), r.ReadFloat());
            uint clip = r.ReadUInt(); float time = r.ReadFloat(), speed = r.ReadFloat();
            float norm = q.x * q.x + q.y * q.y + q.z * q.z + q.w * q.w;
            if (r.Overflow || flags > 15 || !Finite(p.x) || !Finite(p.y) || !Finite(p.z) || p.sqrMagnitude > 400000000f || !Finite(norm) || norm < .5f || norm > 2 || !Finite(time) || time < 0 || time > 1 || !Finite(speed) || Mathf.Abs(speed) > 20 || !byId.TryGetValue(id, out var n) || clip != 0 && !n.Clips.ContainsKey(clip))
            { Rejected++; return; }
            float scale = 1 / Mathf.Sqrt(norm); q = new Quaternion(q.x * scale, q.y * scale, q.z * scale, q.w * scale);
            changes.Add(n); values.Add(new PacketValue { Position = p, Rotation = q, Visible = (flags & 1) != 0, ActiveSelf = (flags & 8) != 0, DynamicBody = (flags & 2) != 0, AnimationEnabled = (flags & 4) != 0, Clip = clip, ClipTime = time, ClipSpeed = speed });
        }
        for (int i = 0; i < changes.Count; i++)
        {
            var n = changes[i]; var v = values[i];
            if (n.Target && unchecked((int)(seq - n.LastFrame)) <= 0) continue;
            n.LastFrame = seq; n.Position = v.Position; n.Rotation = v.Rotation;
            n.Visible = v.Visible; n.ActiveSelf = v.ActiveSelf; n.DynamicBody = v.DynamicBody; n.AnimationEnabled = v.AnimationEnabled;
            n.Clip = v.Clip; n.ClipTime = v.ClipTime; n.ClipSpeed = v.ClipSpeed; n.Target = true; Received++;
        }
    }

    public void LateUpdate(float delta)
    {
        if (!ready || !matched || session == null || session.IsHost) return;
        foreach (var n in nodes)
        {
            if (!n.Target || n.Root == null) continue;
            // A native death FSM can attempt to enable guest physics again after discovery.
            if (n.Body != null && !n.Body.isKinematic) n.Body.isKinematic = true;
            if (n.TrackActive && !n.IsActor && n.Root.gameObject.activeSelf != n.ActiveSelf) n.Root.gameObject.SetActive(n.ActiveSelf);
            if (n.IsActor)
            {
                if (n.Root.gameObject.activeSelf != n.Visible) n.Root.gameObject.SetActive(n.Visible);
                if (!n.Visible) continue;
                // Wake only nearby known LODs. Forcing every town/quest LOD on would
                // activate whole map branches even while the guest stays at the garage.
                if (localPlayer != null && (n.Position - localPlayer.position).sqrMagnitude <= GuestLodDistanceSquared)
                    for (var p = n.Root.parent; p != null && p.parent != null; p = p.parent)
                        if (IsLod(p) && !p.gameObject.activeSelf) p.gameObject.SetActive(true);
            }
            if (n.IsActor || n.DynamicBody)
            {
                float t = (n.Root.position - n.Position).sqrMagnitude > 9 ? 1 : Mathf.Min(1, delta * 16);
                n.Root.position = Vector3.Lerp(n.Root.position, n.Position, t);
                n.Root.rotation = Quaternion.Slerp(n.Root.rotation, n.Rotation, t);
            }
            if (n.Animation == null || !n.Root.gameObject.activeInHierarchy) continue;
            n.Animation.enabled = n.AnimationEnabled;
            if (n.Clip == 0) { if (n.Animation.isPlaying) n.Animation.Stop(); FollowPresentationPose(n, delta); continue; }
            var clip = n.Clips[n.Clip];
            if (!n.Animation.IsPlaying(clip.name)) n.Animation.Play(clip.name);
            clip.speed = n.ClipSpeed;
            float distance = Mathf.Abs(clip.normalizedTime % 1 - n.ClipTime);
            if (distance > .15f && distance < .85f) clip.normalizedTime = n.ClipTime;
            FollowPresentationPose(n, delta);
        }
    }

    static void FollowPresentationPose(Node n, float delta)
    {
        // Teimo moves between the store and pub by animating this separate pivot.
        // Its final host pose still matters after the one-shot clip has stopped.
        if (n.IsActor || n.DynamicBody || n.Body != null || n.Animation == null ||
            n.Animation.transform != n.Root || n.Path != "STORE/TeimoInShop/Pivot") return;
        float t = (n.Root.position - n.Position).sqrMagnitude > 9 ? 1 : Mathf.Min(1, delta * 16);
        n.Root.position = Vector3.Lerp(n.Root.position, n.Position, t);
        n.Root.rotation = Quaternion.Slerp(n.Root.rotation, n.Rotation, t);
    }

    public void Dump(TextWriter w)
    {
        w.WriteLine(DebugStatus);
        foreach (var n in nodes)
            if (n.Root != null) w.WriteLine(n.Id.ToString("x8") + "\t" + n.Path + "\t" + n.Root.gameObject.activeInHierarchy + "\t" + n.Root.position.ToString("F3") + "\t" + n.Root.eulerAngles.ToString("F2") + "\t" + n.Clip.ToString("x8"));
    }
    static bool Finite(float v) => !float.IsNaN(v) && !float.IsInfinity(v);
    static string PathOf(Transform t)
    {
        string path = "";
        for (; t != null; t = t.parent)
        {
            int duplicate = 0;
            if (t.parent != null) for (int i = 0; i < t.GetSiblingIndex(); i++) if (t.parent.GetChild(i).name == t.name) duplicate++;
            string name = t.name + (duplicate == 0 ? "" : "[" + duplicate + "]");
            path = path.Length == 0 ? name : name + "/" + path;
        }
        return path;
    }
}

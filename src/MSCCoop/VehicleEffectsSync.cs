using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using HutongGames.PlayMaker;
using MSCCoop.Net;
using MSCLoader;
using UnityEngine;

namespace MSCCoop;

// Replicates presentation from the physics writer. It never advances fuel, wear,
// ignition, temperature or fire damage on behalf of another player.
sealed partial class VehicleEffectsSync(ObjectRegistry registry, ObjectSync objects)
{
    const int MaxVehicles = 16, MaxEntries = 48, MaxChannels = 128;
    const byte Audio = 0, Legacy = 1, Particle = 2, Wiper = 3, Lamp = 4, Xmas = 5;
    const string ReplicaName = "SatsumaCoopVehicleEffects";
    static readonly string[] EngineFields = { "engineThrottleSource", "engineNoThrottleSource", "startEngineSource", "transmissionSource", "windSource" };
    // Exact native engine/exhaust nodes used by PlayMaker, in addition to the
    // generated SoundController sources. No radio, PLAYER or scene-audio scan.
    static readonly string[] NativeAudioPaths = {
        "GFX/Audio/Engine/1", "GFX/Audio/Engine/2", "GFX/Audio",
        "LOD/AudioEngineGifu/Low", "LOD/AudioEngineGifu/Med", "LOD/AudioEngineGifu/High", "LOD/AudioEngineGifu/Coast",
        "AudioEngineSatsuma/Low", "AudioEngineSatsuma/Med", "AudioEngineSatsuma/High",
        "CarSimulation/Exhaust/FromPipe", "CarSimulation/Exhaust/FromMuffler", "CarSimulation/Exhaust/FromHeaders", "CarSimulation/Exhaust/FromEngine",
        "Sounds/StarterSound", "CarSimulation/Car/Cooling/RadiatorFans/FanSound", "CarSimulation/Engine/SoundPinging",
        "LOD/Sounds/sound_exhaust", "LOD/Sounds/Motor_starting", "Exhaust", "Starter", "LOD/EngineSound" };
    static readonly BindingFlags PrivateInstance = BindingFlags.Instance | BindingFlags.NonPublic;
    public struct EffectState { public uint Id; public byte Kind, Flags; public float A, B; }
    sealed class Entry
    {
        public uint Id; public byte Kind; public string Label;
        public AudioSource Sound, SoundCopy; public bool WasMuted, AudioRequested;
        public Light Light, LightCopy; public bool LightEnabled; public float LightIntensity, LightRange;
        public ParticleEmitter Emitter, EmitterCopy;
        public ParticleSystem Particle, ParticleCopy;
        public Renderer Renderer; public bool WasVisible;
        public GameObject Copy; public Transform Source;
        public XmasLightSync Xmas;
        public PlayMakerFSM Function; public bool FunctionEnabled;
        public FsmFloat Position, Rotation; public FsmBool On;
        public readonly List<Transform> Blades = new(); public bool Ruscko;
        public object Rain; public FieldInfo Rain1, Rain2;
        public EffectState Target; public bool HasTarget, Alive;
        public readonly uint[] LastSequence = new uint[Protocol.MaxPlayers];
        public float LastPosition, LastDelta; public AudioSource WiperSound;
    }
    sealed class Profile
    {
        public NetObject Vehicle; public GameObject Root;
        public readonly List<Entry> Entries = new();
        public readonly Dictionary<uint, Entry> ById = new();
        public readonly uint[] LastSequence = new uint[Protocol.MaxPlayers];
        public bool Proxy; public double ReceiveWindow; public int ReceiveCount;
    }
    readonly Dictionary<uint, Profile> profiles = new();
    readonly HashSet<PlayMakerFSM> wipers = new();
    Session session; bool ready; uint sequence;
    double nextSend, nextDiscover;
    public int Sent { get; private set; }
    public int Applied { get; private set; }
    public int Rejected { get; private set; }
    public int Unknown { get; private set; }
    bool Active => ready && session != null && session.State == SessionState.Connected;
    public string DebugStatus => "Эффекты транспорта: машин=" + profiles.Count + "; передано=" + Sent + "; применено=" + Applied + "; отклонено=" + Rejected + "; неизвестно=" + Unknown;
    public void Attach(Session value) { Detach(); session = value; session.MessageReceived += Receive; }
    public void Detach()
    {
        if (session != null) session.MessageReceived -= Receive;
        Cleanup(); session = null; ready = false; sequence = 0;
    }
    public void OnLevelLoaded() { Cleanup(); ready = false; sequence = 0; nextSend = nextDiscover = 0; }
    public void OnGameReady() { if (session == null) return; ready = true; Discover(); }
    void Cleanup()
    {
        foreach (var p in profiles.Values)
        {
            SetProxy(p, false);
            foreach (var e in p.Entries) e.Xmas?.Dispose();
            if (p.Root != null) UnityEngine.Object.Destroy(p.Root);
        }
        profiles.Clear(); wipers.Clear();
    }
    byte Writer(Profile p) => objects.Registry.Find(p.Vehicle.Id) != p.Vehicle ? Ownership.NoOwner : objects.EffectivePhysicsWriter(p.Vehicle);
    bool LocalWriter(Profile p) => Writer(p)==session.LocalSlot && objects.IsPhysicsWriterReady(p.Vehicle);
    internal static bool SupportsProfile(bool nativeVehicle,string name,bool hostControlled) => nativeVehicle || name=="BOAT" || hostControlled;
    void Discover()
    {
        if (!Active) return;
        foreach (var obj in registry.Objects)
        {
            if (obj.Go == null || !SupportsProfile(obj.IsVehicle,obj.Go.name,obj.HostControlled)) continue;
            if (!profiles.TryGetValue(obj.Id, out var p))
            {
                if (profiles.Count >= MaxVehicles) break;
                p = new Profile { Vehicle = obj, Root = new GameObject(ReplicaName) };
                p.Root.transform.parent = obj.Go.transform; p.Root.transform.localPosition = Vector3.zero; p.Root.transform.localRotation = Quaternion.identity;
                profiles.Add(obj.Id, p);
            }
            AddXmas(p);
            var controller = obj.Go.GetComponent<SoundController>();
            if (controller != null)
                foreach (var name in EngineFields)
                {
                    var field = typeof(SoundController).GetField(name, PrivateInstance);
                    var source = field == null ? null : field.GetValue(controller) as AudioSource;
                    if (source != null) AddSound(p, "engine/" + name, source);
                }
            foreach (var path in NativeAudioPaths)
            {
                string label = NativeAudioLabel(obj.Go.name, path); if (label == null) continue;
                var node = obj.Go.transform.Find(path);
                var sound = node == null ? null : node.GetComponent<AudioSource>();
                if (sound != null) AddSound(p, label, sound);
            }
            foreach (var lamp in obj.Go.GetComponentsInChildren<Light>(true))
                if (!lamp.transform.IsChildOf(p.Root.transform) && NativeLightPath(obj.Go.name, PlainRelative(obj.Go.transform, lamp.transform))) AddLight(p, lamp);
            foreach (var emitter in obj.Go.GetComponentsInChildren<ParticleEmitter>(true))
                if (!emitter.transform.IsChildOf(p.Root.transform) && FxPath(Relative(obj.Go.transform, emitter.transform))) AddParticle(p, emitter, null);
            foreach (var particle in obj.Go.GetComponentsInChildren<ParticleSystem>(true))
                if (!particle.transform.IsChildOf(p.Root.transform) && FxPath(Relative(obj.Go.transform, particle.transform))) AddParticle(p, null, particle);
        }
        foreach (var fsm in registry.Fsms)
        {
            if (fsm == null || fsm.FsmName != "Use" || fsm.gameObject.name != "ButtonWipers") continue;
            var function = fsm.gameObject.GetPlayMaker("Function");
            if (function == null || wipers.Contains(function)) continue;
            var pos = function.FsmVariables.FindFsmFloat("WiperPos"); var rot = function.FsmVariables.FindFsmFloat("WiperRot");
            if (pos == null || rot == null) continue;
            var blades = new List<Transform>();
            foreach (var name in new[] { "WipersLeft", "WipersRight" })
            { var value = function.FsmVariables.FindFsmGameObject(name)?.Value; if (value != null) blades.Add(value.transform); }
            if (blades.Count == 0) continue;
            Profile owner = null;
            foreach (var p in profiles.Values) if (blades[0].IsChildOf(p.Vehicle.Go.transform)) { owner = p; break; }
            if (owner == null) continue;
            var entry = new Entry { Kind = Wiper, Label = "wipers", Source = function.transform, Function = function, FunctionEnabled = function.enabled,
                Position = pos, Rotation = rot, On = function.FsmVariables.FindFsmBool("On"), Ruscko = owner.Vehicle.Go.name.StartsWith("RCO_RUSCKO", StringComparison.Ordinal) };
            entry.Blades.AddRange(blades);
            entry.Rain = function.FsmVariables.FindFsmObject("RainScript")?.Value;
            if (entry.Rain != null) { entry.Rain1 = entry.Rain.GetType().GetField("wiper1Position"); entry.Rain2 = entry.Rain.GetType().GetField("wiper2Position"); }
            if (Add(owner, entry))
            {
                wipers.Add(function);
                var group = MasterAudio.GrabGroup("CarFoley", false);
                if (group != null) foreach (var variation in group.GetComponentsInChildren<SoundGroupVariation>(true))
                    if (variation.name == "wiper_loop" && variation.VarAudio != null && variation.VarAudio.clip != null)
                    {
                        var audioGo = new GameObject("WiperAudio"); audioGo.transform.parent = owner.Root.transform; audioGo.transform.localPosition = Vector3.zero;
                        entry.WiperSound = audioGo.AddComponent<AudioSource>(); entry.WiperSound.clip = variation.VarAudio.clip;
                        entry.WiperSound.playOnAwake = false; entry.WiperSound.loop = false; entry.WiperSound.spatialBlend = 1;
                        entry.WiperSound.minDistance = 1; entry.WiperSound.maxDistance = 30; entry.WiperSound.volume = .65f; entry.WiperSound.pitch = 2.2f; break;
                    }
            }
        }
    }
    bool Add(Profile p, Entry entry)
    {
        entry.Id = Fnv.Hash32("vehiclefx:" + p.Vehicle.Key + "/" + entry.Label);
        if (p.ById.ContainsKey(entry.Id) || p.Entries.Count >= MaxChannels) return false;
        p.Entries.Add(entry); p.ById.Add(entry.Id, entry); return true;
    }
    // Exact installed-game lighting branches. Dashboard instrument lamps belong
    // to VehicleInstrumentSync; PLAYER-owned torches never enter this catalogue.
    internal static bool NativeLightPath(string vehicle, string path)
    {
        if (vehicle == null || path == null || path.StartsWith("PLAYER/", StringComparison.Ordinal) || path.Contains("/PLAYER/") || path.Contains("MSCCoop")) return false;
        if (vehicle == "JONNEZ ES(Clone)" || vehicle == "JONNEZ ES COOP 2" || vehicle == "JONNEZ ES COOP 3")
            return path == "LOD/Suspension/Steering/SteeringPivot/Headlight/Electricity/PowerON/BeamsShort";
        // The scheduled bus is already host-simulated by NativeRouteBus. Its
        // beams also react to AI raycasts, so matching world time is insufficient.
        if (vehicle == "BUS") return path.StartsWith("CarLightsAI/DrivingLights/", StringComparison.Ordinal);
        bool car = vehicle == "FERNDALE(1630kg)" || vehicle == "GIFU(750/450psi)" ||
            vehicle == "HAYOSIKO(1500kg, 250)" || vehicle == "RCO_RUSCKO12(270)";
        if (car && path.StartsWith("LOD/Electricity/PowerON/", StringComparison.Ordinal)) return true;
        if (vehicle == "GIFU(750/450psi)" && (path.StartsWith("LOD/Electricity/Driving/", StringComparison.Ordinal) ||
            path == "LOD/work_lights/WorkLightLeft" || path == "LOD/work_lights/WorkLightRight" ||
            path == "LOD/Beacon/BeaconLeft/LightDomeON/Light" || path == "LOD/Beacon/BeaconRight/LightDomeON/Light")) return true;
        // These are actual Unity Light components. The mesh-only warning lamps
        // handled by VehicleInstrumentSync are different native targets.
        if (vehicle == "RCO_RUSCKO12(270)" && (path == "LOD/Dashboard/Indicators/indicator_oil" ||
            path == "LOD/Dashboard/Indicators/indicator_brake" || path == "LOD/Dashboard/Indicators/indicator_lights" ||
            path == "LOD/Dashboard/Indicators/indicator_hibeams")) return true;
        if (vehicle == "FERNDALE(1630kg)" && path == "LOD/Dashboard/Indicators/LineLockLight") return true;
        if (vehicle == "SATSUMA(557kg, 248)")
            return path.StartsWith("Electricity/PowerON/", StringComparison.Ordinal) || path == "Interior/InteriorLight/Light" ||
                path == "Dashboard/Steering/steering_column2/tachometer(xxxx1)/Pivot/GFX/tachometer_lamp/ShiftLight";
        bool tractor = vehicle == "KEKMET(350-400psi)" || vehicle == "COMBINE(350-400psi)";
        if (tractor && (path.StartsWith("LOD/Electrics/BeamsShort/", StringComparison.Ordinal) || path.StartsWith("LOD/Electrics/BeamsLong/", StringComparison.Ordinal))) return true;
        return (car || tractor) && path == "LOD/InteriorLight/Light";
    }
    static string PlainRelative(Transform root, Transform child)
    {
        var names = new List<string>();
        for (var at = child; at != null && at != root; at = at.parent) names.Add(at.name);
        names.Reverse(); return string.Join("/", names.ToArray());
    }
    void AddXmas(Profile p)
    {
        const string label = "xmas/" + XmasLightSync.RelativePath;
        uint id = Fnv.Hash32("vehiclefx:" + p.Vehicle.Key + "/" + label);
        if (p.ById.ContainsKey(id)) return;
        var native = XmasLightSync.TryCreate(p.Vehicle.Go, () => !Active || Writer(p) == session.LocalSlot);
        if (native == null) return;
        var entry = new Entry { Kind = Xmas, Label = label, Source = native.Source, Xmas = native };
        if (!Add(p, entry)) { native.Dispose(); return; }
        if (p.Proxy) native.SetReplica(true);
    }
    void AddLight(Profile p, Light light)
    {
        if (light.type != LightType.Point && light.type != LightType.Spot) return;
        var label = "lamp/" + Relative(p.Vehicle.Go.transform, light.transform);
        var id = Fnv.Hash32("vehiclefx:" + p.Vehicle.Key + "/" + label); if (p.ById.ContainsKey(id)) return;
        var e = new Entry { Kind = Lamp, Label = label, Light = light, Source = light.transform,
            LightEnabled = light.enabled, LightIntensity = light.intensity, LightRange = light.range };
        if (!Add(p, e)) return;
        var go = new GameObject("Lamp " + e.Id); go.SetActive(false); go.transform.parent = p.Root.transform; e.Copy = go;
        var copy = go.AddComponent<Light>(); e.LightCopy = copy;
        copy.type = light.type; copy.color = light.color; copy.spotAngle = light.spotAngle; copy.cullingMask = light.cullingMask;
        copy.cookie = light.cookie; copy.cookieSize = light.cookieSize; copy.flare = light.flare;
        copy.shadows = light.shadows; copy.shadowStrength = light.shadowStrength; copy.renderMode = light.renderMode;
        copy.intensity = 0; copy.range = light.range; copy.enabled = false;
        if (p.Proxy) light.enabled = false;
    }
    internal static string NativeAudioLabel(string vehicle, string path)
    {
        if (vehicle == "BOAT")
        {
            if (path == "GFX/Audio/Engine/1") return "engine/boat/1";
            if (path == "GFX/Audio/Engine/2") return "engine/boat/2";
            return path == "GFX/Audio" ? "engine/boat/starter" : null;
        }
        bool native = false;
        if (vehicle == "GIFU(750/450psi)")
            native = path == "LOD/AudioEngineGifu/Low" || path == "LOD/AudioEngineGifu/Med" || path == "LOD/AudioEngineGifu/High" || path == "LOD/AudioEngineGifu/Coast";
        else if (vehicle == "SATSUMA(557kg, 248)")
            native = path == "AudioEngineSatsuma/Low" || path == "AudioEngineSatsuma/Med" || path == "AudioEngineSatsuma/High" ||
                path == "CarSimulation/Exhaust/FromPipe" || path == "CarSimulation/Exhaust/FromMuffler" || path == "CarSimulation/Exhaust/FromHeaders" || path == "CarSimulation/Exhaust/FromEngine" ||
                path == "Sounds/StarterSound" || path == "CarSimulation/Car/Cooling/RadiatorFans/FanSound" || path == "CarSimulation/Engine/SoundPinging";
        else if (vehicle == "HAYOSIKO(1500kg, 250)" || vehicle == "KEKMET(350-400psi)")
            native = path == "LOD/Sounds/sound_exhaust" || path == "LOD/Sounds/Motor_starting";
        else if (vehicle == "FERNDALE(1630kg)") native = path == "Exhaust";
        else if (vehicle == "BUS") native = path == "LOD/EngineSound";
        else if (vehicle == "JONNEZ ES(Clone)" || vehicle == "JONNEZ ES COOP 2" || vehicle == "JONNEZ ES COOP 3") native = path == "Starter";
        return native ? "engine/native/" + path : null;
    }
    // A snapshot that still reports a non-looping sound must not play it twice
    // after the replica reaches the end. Loops may restart after a local underrun.
    internal static bool ShouldStartAudio(bool requested, bool loop, bool playing, bool wasRequested, bool clipChanged)
        => requested && (!wasRequested || clipChanged || loop && !playing);
    void AddSound(Profile p, string label, AudioSource source)
    {
        uint id = Fnv.Hash32("vehiclefx:" + p.Vehicle.Key + "/" + label); if (p.ById.ContainsKey(id)) return;
        var entry = new Entry { Kind = Audio, Label = label, Sound = source, WasMuted = source.mute, Source = source.transform };
        if (!Add(p, entry)) return;
        var go = new GameObject("Audio " + label.Replace('/', '_')); go.transform.parent = p.Root.transform;
        entry.Copy = go; entry.SoundCopy = go.AddComponent<AudioSource>();
        var copy = entry.SoundCopy; copy.clip = source.clip; copy.loop = source.loop; copy.playOnAwake = false;
        copy.spatialBlend = 1; copy.minDistance = source.minDistance; copy.maxDistance = source.maxDistance; copy.rolloffMode = source.rolloffMode;
        copy.dopplerLevel = source.dopplerLevel; copy.volume = 0; go.SetActive(false);
    }
    // ParticleSystem may share a GO with an incidental MeshRenderer. The first
    // Renderer is not its rendering component. Ambiguous/missing typed targets
    // stay null and bootstrap readback rejects them; never borrow another GO.
    static Renderer SystemParticleRenderer0318(Component component)
    {
        if(component==null||component.GetType()!=typeof(ParticleSystem))return null;
        var all=component.GetComponents<Renderer>();if(all==null||all.Length<1||all.Length>16)return null;
        Renderer selected=null;
        foreach(var renderer in all)
        {
            if(renderer==null||!ReferenceEquals(renderer.gameObject,component.gameObject))return null;
            if(renderer.GetType()!=typeof(ParticleSystemRenderer))continue;
            if(!ReferenceEquals(selected,null))return null;selected=renderer;
        }
        return selected;
    }
    void AddParticle(Profile p, ParticleEmitter emitter, ParticleSystem particle)
    {
        var component = (Component)emitter ?? particle;
        // Native driving reparents the local PLAYER beneath a vehicle. Its
        // cigarette/breath effects remain player effects, never vehicle exhaust.
        for (var at = component.transform; at != null && at != p.Vehicle.Go.transform; at = at.parent)
            if (at.name == "PLAYER" || at.name.StartsWith("MSCCoop", StringComparison.Ordinal)) return;
        var label = (emitter == null ? "particle/" : "emitter/") + Relative(p.Vehicle.Go.transform, component.transform);
        uint id = Fnv.Hash32("vehiclefx:" + p.Vehicle.Key + "/" + label); if (p.ById.ContainsKey(id)) return;
        var renderer = particle==null?component.GetComponent<Renderer>():SystemParticleRenderer0318(component);
        var entry = new Entry { Kind = emitter == null ? Particle : Legacy, Label = label, Emitter = emitter, Particle = particle,
            Renderer = renderer, WasVisible = renderer != null && renderer.enabled, Source = component.transform };
        if (!Add(p, entry)) return;
        var copy = (GameObject)UnityEngine.Object.Instantiate(component.gameObject); copy.SetActive(false); copy.name = "Particle " + entry.Id;
        // Each native particle node gets one visual copy. Child nodes are copied separately.
        for (int i = copy.transform.childCount - 1; i >= 0; i--) UnityEngine.Object.DestroyImmediate(copy.transform.GetChild(i).gameObject);
        foreach (var part in copy.GetComponents<Component>())
            if (part != null && part is not Transform && part is not Renderer && part is not MeshFilter && part is not ParticleSystem && part is not ParticleEmitter && part is not ParticleAnimator)
                UnityEngine.Object.DestroyImmediate(part);
        copy.transform.parent = p.Root.transform; entry.Copy = copy;
        entry.EmitterCopy = copy.GetComponent<ParticleEmitter>(); entry.ParticleCopy = copy.GetComponent<ParticleSystem>();
        var copyRenderer = particle==null?copy.GetComponent<Renderer>():SystemParticleRenderer0318(entry.ParticleCopy); if (copyRenderer != null) copyRenderer.enabled = true;
    }
    static bool FxPath(string path)
    {
        path = path.ToLowerInvariant();
        return path.Contains("exhaust") || path.Contains("smok") || path.Contains("steam") || path.Contains("flame") || path.Contains("fire") || path.Contains("particlesim");
    }
    static string Relative(Transform root, Transform child)
    {
        var parts = new List<string>();
        for (var at = child; at != null && at != root; at = at.parent) parts.Add(at.name + "[" + at.GetSiblingIndex().ToString(CultureInfo.InvariantCulture) + "]");
        parts.Reverse(); return string.Join("/", parts.ToArray());
    }
    void SetProxy(Profile p, bool value)
    {
        if (p.Proxy == value) return; p.Proxy = value;
        foreach (var e in p.Entries)
        {
            e.Xmas?.SetReplica(value);
            if (e.Sound != null) e.Sound.mute = value || e.WasMuted;
            if (e.Light != null)
            {
                if (value) { e.LightEnabled = e.Light.enabled; e.LightIntensity = e.Light.intensity; e.LightRange = e.Light.range; e.Light.enabled = false; }
                else { e.Light.enabled = e.LightEnabled; e.Light.intensity = e.LightIntensity; e.Light.range = e.LightRange; }
            }
            if (e.Renderer != null) e.Renderer.enabled = !value && e.WasVisible;
            if (e.Function != null)
            {
                bool on = e.HasTarget ? (e.Target.Flags & 2) != 0 : e.On != null && e.On.Value;
                if (!value && e.On != null) e.On.Value = on;
                e.Function.enabled = !value && (e.FunctionEnabled || on);
            }
            if (!value && e.Copy != null) e.Copy.SetActive(false);
            if (!value) { e.HasTarget = e.Alive = e.AudioRequested = false; if (e.WiperSound != null) e.WiperSound.Stop(); e.LastDelta = 0; }
        }
    }
    public void Update()
    {
        if (!Active) return;
        if (session.Now >= nextDiscover) { nextDiscover = session.Now + 1; Discover(); }
        if (session.Now < nextSend || sequence == uint.MaxValue) return;
        nextSend = session.Now + .1;
        foreach (var p in profiles.Values)
        {
            bool proxy = !LocalWriter(p); SetProxy(p, proxy);
            if (proxy || p.Vehicle.Go == null) continue;
            var states = new List<EffectState>(); foreach (var e in p.Entries) if (Capture(e, out var state)) states.Add(state);
            if (states.Count == 0) continue;
            for (int first = 0; first < states.Count && sequence != uint.MaxValue; first += MaxEntries)
            {
                int count = Math.Min(MaxEntries, states.Count - first); var chunk = new EffectState[count]; states.CopyTo(first, chunk, 0, count);
                Write(p.Vehicle.Id, session.LocalSlot, ++sequence, chunk); session.Broadcast(Channel.State); Sent++;
            }
        }
    }
    static bool Capture(Entry e, out EffectState state)
    {
        state = new EffectState { Id = e.Id, Kind = e.Kind };
        bool active = e.Source != null && e.Source.gameObject.activeInHierarchy;
        // Some native exhaust controllers hide an always-emitting node through
        // its Renderer. Do not display that hidden native effect on the peer.
        if (e.Kind == Legacy || e.Kind == Particle) active = active && (e.Renderer == null || e.Renderer.enabled);
        if (active) state.Flags = 1;
        if (e.Kind == Audio)
        {
            if (e.Sound == null) return false;
            if (e.Sound.isPlaying && !e.Sound.mute) state.Flags |= 2;
            state.A = Mathf.Clamp01(e.Sound.volume); state.B = Mathf.Clamp(e.Sound.pitch, 0, 4);
        }
        else if (e.Kind == Legacy)
        {
            if (e.Emitter == null) return false;
            if (e.Emitter.emit) state.Flags |= 2; if (e.Emitter.particleCount > 0) state.Flags |= 4;
            state.A = Mathf.Clamp(e.Emitter.minEmission, 0, 5000); state.B = Mathf.Clamp(e.Emitter.maxEmission, state.A, 5000);
        }
        else if (e.Kind == Particle)
        {
            if (e.Particle == null) return false;
            if (e.Particle.enableEmission) state.Flags |= 2; if (e.Particle.particleCount > 0) state.Flags |= 4;
            state.A = Mathf.Clamp(e.Particle.emissionRate, 0, 5000); state.B = Mathf.Clamp(e.Particle.particleCount, 0, 10000);
        }
        else if (e.Kind == Xmas)
        {
            if (e.Xmas == null) return false;
            state.A = e.Xmas.Phase;
        }
        else if (e.Kind == Lamp)
        {
            if (e.Light == null) return false;
            if (e.Light.enabled) state.Flags |= 2;
            state.A = Mathf.Clamp(e.Light.intensity, 0, 64); state.B = Mathf.Clamp(e.Light.range, 0, 1000);
        }
        else
        {
            if (e.Function == null) return false;
            if (e.On != null && e.On.Value) state.Flags |= 2;
            state.A = Mathf.Clamp(e.Position.Value, 0, 1.1f); state.B = Mathf.Clamp(e.Rotation.Value, -180, 180);
        }
        return ValidState(state);
    }
    void Write(uint id, byte actor, uint revision, EffectState[] states)
    {
        var w = session.BeginMessage(MessageType.VehicleEffects); w.WriteByte(1); w.WriteUInt(id); w.WriteByte(actor); w.WriteUInt(revision); w.WriteByte((byte)states.Length);
        foreach (var s in states) { w.WriteUInt(s.Id); w.WriteByte(s.Kind); w.WriteByte(s.Flags); w.WriteFloat(s.A); w.WriteFloat(s.B); }
    }
    public static bool TryReadPacket(BitReader r, out uint id, out byte actor, out uint revision, out EffectState[] states)
    {
        byte version = r.ReadByte(); id = r.ReadUInt(); actor = r.ReadByte(); revision = r.ReadUInt(); int count = r.ReadByte(); states = null;
        if (r.Overflow || version != 1 || id == 0 || actor >= Protocol.MaxPlayers || revision == 0 || count == 0 || count > MaxEntries) return false;
        var result = new EffectState[count]; var ids = new HashSet<uint>();
        for (int i = 0; i < count; i++)
        {
            result[i] = new EffectState { Id = r.ReadUInt(), Kind = r.ReadByte(), Flags = r.ReadByte(), A = r.ReadFloat(), B = r.ReadFloat() };
            if (r.Overflow || !ValidState(result[i]) || !ids.Add(result[i].Id)) return false;
        }
        if (r.Overflow || r.RemainingBits > 7) return false;
        states = result; return true;
    }
    static bool ValidState(EffectState s)
    {
        if (s.Id == 0 || s.Kind > Xmas || (s.Flags & ~7) != 0 || float.IsNaN(s.A) || float.IsInfinity(s.A) || float.IsNaN(s.B) || float.IsInfinity(s.B)) return false;
        if (s.Kind == Audio) return (s.Flags & 4) == 0 && s.A >= 0 && s.A <= 1 && s.B >= 0 && s.B <= 4;
        if (s.Kind == Legacy) return s.A >= 0 && s.A <= 5000 && s.B >= s.A && s.B <= 5000;
        if (s.Kind == Particle) return s.A >= 0 && s.A <= 5000 && s.B >= 0 && s.B <= 10000;
        if (s.Kind == Xmas) return (s.Flags & ~1) == 0 && s.A >= 0 && s.A <= 4 && s.A == (int)s.A && s.B == 0;
        if (s.Kind == Lamp) return (s.Flags & 4) == 0 && s.A >= 0 && s.A <= 64 && s.B >= 0 && s.B <= 1000;
        return (s.Flags & 4) == 0 && s.A >= 0 && s.A <= 1.1f && s.B >= -180 && s.B <= 180;
    }
    void Receive(Connection from, MessageType type, BitReader r)
    {
        if (type != MessageType.VehicleEffects) return;
        if (!Active || from == null || !from.Established || !TryReadPacket(r, out var id, out var actor, out var revision, out var states) ||
            !profiles.TryGetValue(id, out var p) || Writer(p) != actor || actor == session.LocalSlot ||
            (session.IsHost ? from.Slot != actor : from != session.HostConnection)) { Rejected++; return; }
        if (session.Now - p.ReceiveWindow >= 1) { p.ReceiveWindow = session.Now; p.ReceiveCount = 0; }
        if (++p.ReceiveCount > 64) { Rejected++; return; }
        foreach (var state in states) if (p.ById.TryGetValue(state.Id, out var known) && known.Kind != state.Kind) { Rejected++; return; }
        if (revision > p.LastSequence[actor]) p.LastSequence[actor] = revision; SetProxy(p, true);
        bool changed = false;
        foreach (var state in states)
        {
            if (!p.ById.TryGetValue(state.Id, out var entry)) { Unknown++; continue; }
            if (revision <= entry.LastSequence[actor]) continue;
            entry.LastSequence[actor] = revision; entry.Target = state; entry.HasTarget = true; changed = true;
        }
        if (!changed) return;
        if (session.IsHost) { Write(id, actor, revision, states); session.Broadcast(Channel.State, from); }
        Applied++;
    }
    public void LateUpdate()
    {
        if (!Active) return;
        foreach (var p in profiles.Values)
        {
            bool proxy = !LocalWriter(p); SetProxy(p, proxy); if (!proxy) continue;
            foreach (var e in p.Entries)
            {
                e.Xmas?.EnforceReplica();
                if (e.Sound != null) e.Sound.mute = true; if (e.Renderer != null) e.Renderer.enabled = false;
                if (e.Function != null) e.Function.enabled = false;
                if (e.Light != null) e.Light.enabled = false;
                if (!e.HasTarget) continue; var s = e.Target; bool active = (s.Flags & 1) != 0, emit = (s.Flags & 2) != 0, alive = (s.Flags & 4) != 0;
                if (e.Copy != null && e.Source != null) { e.Copy.transform.position = e.Source.position; e.Copy.transform.rotation = e.Source.rotation; }
                if (e.Kind == Audio && e.SoundCopy != null && e.Sound != null)
                {
                    var copy = e.SoundCopy; bool clipChanged = copy.clip != e.Sound.clip;
                    if (clipChanged) copy.clip = e.Sound.clip;
                    e.Copy.SetActive(active); copy.volume = s.A; copy.pitch = s.B; copy.loop = e.Sound.loop;
                    bool requested = active && emit;
                    if (copy.clip != null && ShouldStartAudio(requested, copy.loop, copy.isPlaying, e.AudioRequested, clipChanged)) copy.Play();
                    else if (!requested && copy.isPlaying) copy.Stop();
                    e.AudioRequested = requested;
                }
                else if (e.Kind == Legacy && e.EmitterCopy != null)
                {
                    e.EmitterCopy.minEmission = s.A; e.EmitterCopy.maxEmission = s.B; e.EmitterCopy.emit = active && emit;
                    e.Copy.SetActive(active && (emit || alive)); if (active && alive && !emit && !e.Alive) e.EmitterCopy.Emit(4);
                }
                else if (e.Kind == Particle && e.ParticleCopy != null)
                {
                    e.ParticleCopy.emissionRate = s.A; e.ParticleCopy.enableEmission = active && emit; e.Copy.SetActive(active && (emit || alive));
                    if (active && (emit || alive) && !e.ParticleCopy.isPlaying) e.ParticleCopy.Play();
                    if (active && alive && !emit && !e.Alive) e.ParticleCopy.Emit(Mathf.Clamp((int)s.B, 1, 32));
                }
                else if (e.Kind == Xmas && e.Xmas != null)
                {
                    e.Xmas.Apply((byte)s.A, active);
                }
                else if (e.Kind == Lamp && e.LightCopy != null)
                {
                    e.LightCopy.intensity = s.A; e.LightCopy.range = s.B; e.LightCopy.enabled = emit;
                    e.Copy.SetActive(active);
                }
                else if (e.Kind == Wiper && e.Function != null)
                {
                    if (e.On != null) e.On.Value = emit;
                    float movement = s.A - e.LastPosition;
                    if (active && emit && Mathf.Abs(movement) > .005f)
                    {
                        if (e.WiperSound != null && (Mathf.Abs(e.LastDelta) < .001f || Mathf.Sign(movement) != Mathf.Sign(e.LastDelta))) e.WiperSound.Play();
                        e.LastDelta = movement;
                    }
                    if (!active || !emit) e.LastDelta = 0;
                    e.LastPosition = s.A;
                    e.Position.Value = Mathf.Lerp(e.Position.Value, s.A, Mathf.Clamp01(Time.deltaTime * 25));
                    e.Rotation.Value = Mathf.Lerp(e.Rotation.Value, s.B, Mathf.Clamp01(Time.deltaTime * 25));
                    foreach (var blade in e.Blades) if (blade != null) blade.localRotation = Quaternion.Euler(0, e.Ruscko ? e.Rotation.Value : 0, e.Ruscko ? 0 : e.Rotation.Value);
                    if (e.Rain != null) { if (e.Rain1 != null) e.Rain1.SetValue(e.Rain, e.Position.Value); if (e.Rain2 != null) e.Rain2.SetValue(e.Rain, e.Position.Value); }
                }
                e.Alive = alive;
            }
        }
    }
    public void Dump(TextWriter w)
    {
        w.WriteLine(DebugStatus);
        w.WriteLine("vehicleId\twriter\tproxy\tentryId\tkind\tlabel\thasTarget\tflags\ta\tb\tcopyActive\tnativeActive\tnativeRendererEnabled\tcopyRendererEnabled\tnativeLightEnabled\tcopyLightEnabled\txmasNativeState\txmasNativeEnabled");
        foreach (var p in profiles.Values) foreach (var e in p.Entries)
        {
            Capture(e, out var local); var s = p.Proxy && e.HasTarget ? e.Target : local;
            w.WriteLine(p.Vehicle.Id + "\t" + (session == null ? 7 : Writer(p)) + "\t" + p.Proxy + "\t" + e.Id + "\t" + e.Kind + "\t" + e.Label + "\t" + e.HasTarget + "\t" + s.Flags + "\t" + s.A + "\t" + s.B + "\t" +
                (e.Copy != null && e.Copy.activeInHierarchy) + "\t" + (e.Source != null && e.Source.gameObject.activeInHierarchy) + "\t" + (e.Renderer != null && e.Renderer.enabled) + "\t" +
                (e.Copy != null && e.Copy.GetComponent<Renderer>() != null && e.Copy.GetComponent<Renderer>().enabled) + "\t" + (e.Light != null && e.Light.enabled) + "\t" + (e.LightCopy != null && e.LightCopy.enabled) + "\t" +
                (e.Xmas == null ? "" : e.Xmas.NativeState) + "\t" + (e.Xmas != null && e.Xmas.NativeEnabled));
        }
    }
}

using System;
using MSCCoop.Net;
using UnityEngine;
namespace MSCCoop;

// Remote display only. No raycasts, colliders, physical forces, surface marks,
// runoff, resource changes or save objects. The local emitter stays native.
sealed class UrineSurfaceFlow
{
    public const int MaxDroplets = 96;
    const float Step = 1f / 24;
    const int ArcVertices = 9;
    struct Drop { public bool Active; public Vector3 Position, Velocity; public float Age, Life, Size; }
    readonly Drop[] drops = new Drop[MaxDroplets];
    readonly ParticleSystem.Particle[] particles = new ParticleSystem.Particle[MaxDroplets];
    readonly GameObject root; readonly ParticleSystem spray; readonly LineRenderer line;
    readonly Material sprayMaterial; readonly Texture2D texture; readonly AudioSource sound;
    UrinationState state; Vector3 origin, velocity, gravity; float accumulator, emissionCarry; uint random;
    int dropCursor;
    public int Droplets { get; private set; }
    public bool Visible => state.Mode != 0 && (line.enabled || Droplets > 0);
    public Vector3 Origin => origin;
    public string DebugStatus => "mode=" + state.Mode + "; emission=" + state.Emission.ToString("0.0") + "; drops=" + Droplets;
    public UrineSurfaceFlow(byte actor, AudioClip clip)
    {
        root = new GameObject("SatsumaCoop Urine " + actor) { hideFlags = HideFlags.DontSave }; root.layer = 0;
        texture = new Texture2D(32, 32, TextureFormat.RGBA32, false) { hideFlags = HideFlags.DontSave, wrapMode = TextureWrapMode.Clamp };
        var pixels = new Color[1024];
        for (int y = 0; y < 32; y++) for (int x = 0; x < 32; x++)
        { float dx = (x - 15.5f) / 15.5f, dy = (y - 15.5f) / 15.5f; pixels[y * 32 + x] = new Color(1, 1, 1, Mathf.Clamp01((1 - dx * dx - dy * dy) * 2)); }
        texture.SetPixels(pixels); texture.Apply();
        var shader = Shader.Find("Particles/Alpha Blended") ?? Shader.Find("Sprites/Default");
        sprayMaterial = new Material(shader) { hideFlags = HideFlags.DontSave, mainTexture = texture };
        if (sprayMaterial.HasProperty("_TintColor")) sprayMaterial.SetColor("_TintColor", new Color(.5f, .5f, .5f, .5f));
        var mist = new GameObject("Droplets"); mist.layer = 0; mist.transform.SetParent(root.transform, false);
        spray = mist.AddComponent<ParticleSystem>(); spray.playOnAwake = false; spray.enableEmission = false; spray.maxParticles = MaxDroplets;
        spray.simulationSpace = ParticleSystemSimulationSpace.World; spray.Play(); spray.Pause();
        var renderer = mist.GetComponent<ParticleSystemRenderer>(); renderer.sharedMaterial = sprayMaterial; renderer.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off; renderer.receiveShadows = false;
        line = root.AddComponent<LineRenderer>(); line.useWorldSpace = true; line.material = sprayMaterial; line.SetVertexCount(ArcVertices); line.enabled = false;
        line.SetColors(new Color(.84f, .75f, .24f, .45f), new Color(.84f, .75f, .24f, .12f));
        sound = root.AddComponent<AudioSource>(); sound.clip = clip; sound.loop = true; sound.playOnAwake = false; sound.spatialBlend = 1;
        sound.minDistance = 1; sound.maxDistance = 20; sound.rolloffMode = AudioRolloffMode.Logarithmic; sound.dopplerLevel = 0; sound.volume = .65f;
    }
    public void Set(UrinationState value, Vector3 feet, Quaternion facing)
    {
        if (value.Mode != 0 && (state.Mode == 0 || state.Seed != value.Seed)) random = value.Seed;
        state = value; origin = feet + facing * ToUnity(value.Origin); velocity = facing * ToUnity(value.Velocity); gravity = facing * ToUnity(value.Gravity);
        root.transform.position = origin;
        if (state.Mode != 0 && state.Sound && sound.clip != null) { if (!sound.isPlaying) sound.Play(); }
        else if (sound.isPlaying) sound.Stop();
        if (!state.Strong) line.enabled = false;
    }
    public void Stop() { state = default(UrinationState); line.enabled = false; if (sound.isPlaying) sound.Stop(); }
    public void Update(float deltaTime)
    {
        accumulator = Mathf.Min(accumulator + Mathf.Max(0, deltaTime), Step * 2);
        if (accumulator >= Step) { accumulator -= Step; Simulate(); if (accumulator >= Step) accumulator = 0; }
        int count = 0;
        for (int i = 0; i < drops.Length; i++)
        {
            var d = drops[i]; if (!d.Active) continue;
            particles[count++] = new ParticleSystem.Particle { position = d.Position + d.Velocity * accumulator, velocity = Vector3.zero,
                lifetime = 1, startLifetime = 1, size = d.Size, color = new Color32(218, 198, 71, 180) };
        }
        spray.SetParticles(particles, count);
        if (state.Strong)
        {
            line.enabled = true; float width = Mathf.Clamp(state.Size * .6f, .006f, .016f); line.SetWidth(width, width * .45f);
            for (int i = 0; i < ArcVertices; i++)
            { float t = i * .08f; line.SetPosition(i, origin + velocity * t + gravity * (.5f * t * t)); }
        }
    }
    void Simulate()
    {
        if (state.Mode != 0)
        {
            emissionCarry += UrineFlowMath.VisualRate(state) * Step;
            while (emissionCarry >= 1) { emissionCarry--; Spawn(); }
        }
        Droplets = 0;
        for (int i = 0; i < drops.Length; i++)
        {
            var d = drops[i]; if (!d.Active) continue; d.Age += Step;
            if (d.Age >= d.Life) { d.Active = false; drops[i] = d; continue; }
            var acceleration = state.Mode == 0 ? Physics.gravity : gravity;
            d.Position += d.Velocity * Step + acceleration * (.5f * Step * Step); d.Velocity += acceleration * Step; drops[i] = d; Droplets++;
        }
    }
    void Spawn()
    {
        for (int n = 0; n < drops.Length; n++)
        {
            int at = dropCursor; dropCursor = (dropCursor + 1) % drops.Length; if (drops[at].Active) continue;
            var jitter = new Vector3(UrineFlowMath.Random(ref random) - .5f, UrineFlowMath.Random(ref random) - .5f, UrineFlowMath.Random(ref random) - .5f) * .025f;
            drops[at] = new Drop { Active = true, Position = origin, Velocity = velocity + jitter, Life = Mathf.Max(.8f, state.Life), Size = Mathf.Clamp(state.Size, .006f, .024f) }; return;
        }
    }
    public void Destroy()
    { Stop(); UnityEngine.Object.Destroy(root); UnityEngine.Object.Destroy(sprayMaterial); UnityEngine.Object.Destroy(texture); }
    static Vector3 ToUnity(Vec3 v) => new Vector3(v.X, v.Y, v.Z);
}

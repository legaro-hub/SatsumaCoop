using UnityEngine;

namespace MSCCoop;

// A bounded visual effect shared by the local camera and remote avatar mouths.
// The arc stops at solid scenery; droplets are presentation only, never items or bodies.
sealed class VomitJet
{
    const int Rings = 28, Sides = 8;
    readonly GameObject root;
    readonly MeshRenderer stream;
    readonly Mesh mesh;
    readonly ParticleSystem drops, splashes;
    readonly Material material, particleMaterial;
    readonly Texture2D texture, streamTexture;
    readonly AudioSource sound;
    readonly Vector3[] points = new Vector3[Rings];
    readonly Vector3[] vertices = new Vector3[Rings * Sides];
    readonly Color32[] colors = new Color32[Rings * Sides];
    float nextDrop, nextSplash, nextSound;
    bool wasActive;
    uint randomState = 0x9e3779b9u;
    public bool Visible => stream != null && stream.enabled;
    public float Length { get; private set; }
    public Vector3 Origin { get; private set; }
    public int ParticleCount => (drops == null ? 0 : drops.particleCount) + (splashes == null ? 0 : splashes.particleCount);
    public int SplashParticleCount => splashes == null ? 0 : splashes.particleCount;
    public bool ParticlesPlaying => drops != null && drops.isPlaying && splashes != null && splashes.isPlaying;

    public VomitJet(Transform parent)
    {
        root = new GameObject("SatsumaCoop Vomit Jet"); root.layer = 0; root.transform.SetParent(parent, false);
        var shader = Shader.Find("Particles/Alpha Blended") ?? Shader.Find("Sprites/Default");
        if (shader == null) { root.SetActive(false); return; }
        material = new Material(shader) { hideFlags = HideFlags.DontSave };
        particleMaterial = new Material(shader) { hideFlags = HideFlags.DontSave };
        streamTexture = new Texture2D(2, 2, TextureFormat.RGBA32, false) { hideFlags = HideFlags.DontSave };
        streamTexture.SetPixels(new[] { Color.white, Color.white, Color.white, Color.white }); streamTexture.Apply();
        material.mainTexture = streamTexture;
        texture = new Texture2D(16, 16, TextureFormat.RGBA32, false) { hideFlags = HideFlags.DontSave };
        var pixels = new Color[256];
        for (int y = 0; y < 16; y++) for (int x = 0; x < 16; x++)
        {
            float dx = (x - 7.5f) / 7.5f, dy = (y - 7.5f) / 7.5f;
            pixels[y * 16 + x] = new Color(1, 1, 1, Mathf.Clamp01((1 - dx * dx - dy * dy) * 3));
        }
        texture.SetPixels(pixels); texture.Apply(); particleMaterial.mainTexture = texture;
        if (material.HasProperty("_TintColor")) material.SetColor("_TintColor", new Color(.5f, .5f, .5f, .5f));
        if (particleMaterial.HasProperty("_TintColor")) particleMaterial.SetColor("_TintColor", new Color(.5f, .5f, .5f, .5f));
        mesh = new Mesh { name = "SatsumaCoop uneven vomit stream", hideFlags = HideFlags.DontSave };
        mesh.MarkDynamic();
        var uv = new Vector2[vertices.Length];
        var indices = new int[(Rings - 1) * Sides * 6]; int triangle = 0;
        for (int i = 0; i < Rings; i++) for (int j = 0; j < Sides; j++)
        {
            uv[i * Sides + j] = new Vector2(j / (float)Sides, i / (float)(Rings - 1));
            if (i == Rings - 1) continue;
            int a = i * Sides + j, b = i * Sides + (j + 1) % Sides, c = a + Sides, d = b + Sides;
            indices[triangle++] = a; indices[triangle++] = c; indices[triangle++] = b;
            indices[triangle++] = b; indices[triangle++] = c; indices[triangle++] = d;
        }
        mesh.vertices = vertices; mesh.uv = uv; mesh.triangles = indices;
        root.AddComponent<MeshFilter>().sharedMesh = mesh;
        stream = root.AddComponent<MeshRenderer>(); stream.sharedMaterial = material; stream.enabled = false;
        drops = CreateParticles("Large droplets", 96, .12f, .4f, 1.05f);
        splashes = CreateParticles("Impact splashes", 256, .14f, .36f, 1.1f);
        var group = MasterAudio.GrabGroup("PlayerMisc", false);
        if (group != null) foreach (var variation in group.GetComponentsInChildren<SoundGroupVariation>(true))
            if (variation.name == "puke01" && variation.VarAudio != null && variation.VarAudio.clip != null)
            {
                var audioObject = new GameObject("Vomit sound"); audioObject.transform.SetParent(root.transform, false);
                sound = audioObject.AddComponent<AudioSource>(); sound.clip = variation.VarAudio.clip; sound.playOnAwake = false;
                sound.spatialBlend = 1; sound.minDistance = 1; sound.maxDistance = 35; sound.volume = .65f; break;
            }
    }
    ParticleSystem CreateParticles(string name, int maximum, float size, float lifetime, float gravity)
    {
        var go = new GameObject(name); go.layer = 0; go.transform.SetParent(root.transform, false);
        var system = go.AddComponent<ParticleSystem>(); system.playOnAwake = false; system.loop = true; system.enableEmission = false;
        system.startLifetime = lifetime; system.startSize = size; system.startSpeed = 0; system.gravityModifier = gravity;
        system.maxParticles = maximum; system.simulationSpace = ParticleSystemSimulationSpace.World;
        go.GetComponent<ParticleSystemRenderer>().sharedMaterial = particleMaterial;
        system.Stop(); system.Clear();
        return system;
    }
    // Do not advance Unity's gameplay random sequence for a cosmetic effect.
    float Random01()
    {
        randomState ^= randomState << 13; randomState ^= randomState >> 17; randomState ^= randomState << 5;
        return (randomState & 0x00ffffffu) / 16777216f;
    }
    static bool Finite(Vector3 v) => !float.IsNaN(v.x) && !float.IsInfinity(v.x) && !float.IsNaN(v.y) && !float.IsInfinity(v.y) && !float.IsNaN(v.z) && !float.IsInfinity(v.z);
    Color32 DropColor() => new Color32((byte)(135 + 35 * Random01()), (byte)(150 + 30 * Random01()), (byte)(25 + 25 * Random01()), 240);
    void StopParticles()
    {
        if (drops != null) { drops.Stop(); drops.Clear(); }
        if (splashes != null) { splashes.Stop(); splashes.Clear(); }
    }
    public void Update(Vector3 origin, Vector3 forward, bool active)
    {
        if (stream == null) return;
        if (!active || !Finite(origin))
        {
            stream.enabled = false; Length = 0;
            if (wasActive) StopParticles();
            wasActive = false; nextDrop = nextSplash = nextSound = 0;
            if (sound != null && sound.isPlaying) sound.Stop();
            return;
        }
        Origin = origin; stream.enabled = true;
        // Emit on a stopped Unity 5 ParticleSystem does not reliably advance its
        // particles. Explicitly run both systems, with automatic emission off.
        if (!wasActive) { drops.Play(); splashes.Play(); wasActive = true; }
        if (sound != null)
        {
            sound.transform.position = origin;
            if (Time.time >= nextSound) { sound.Play(); nextSound = Time.time + sound.clip.length + .25f; }
        }
        var aim = Finite(forward) && forward.sqrMagnitude > .0001f ? forward.normalized : Vector3.forward;
        var direction = Vector3.ProjectOnPlane(aim, Vector3.up).normalized;
        if (direction.sqrMagnitude < .5f) direction = Vector3.forward;
        var right = Vector3.Cross(Vector3.up, direction).normalized;
        float speed = 3.3f + .18f * Mathf.Sin(Time.time * 8) + .12f * Mathf.Sin(Time.time * 19);
        float lift = Mathf.Clamp(-.08f + aim.y * .75f, -.55f, .18f);
        var velocity = direction * speed + Vector3.up * lift;
        var previous = origin; bool stopped = false; Vector3 normal = Vector3.up;
        int last = Rings - 1; points[0] = origin;
        for (int i = 1; i < Rings; i++)
        {
            float t = i * .025f;
            var point = origin + direction * Mathf.Min(speed * t, 1.95f) + Vector3.up * (velocity.y * t - 4.905f * t * t);
            point += right * (Mathf.Sin(Time.time * 17 - i * .72f) * .045f * Mathf.Min(1, t * 5));
            var segment = point - previous;
            if (segment.sqrMagnitude > .000001f && Physics.Raycast(previous, segment.normalized, out var hit, segment.magnitude, ~(1 << 2)))
            {
                bool solid = hit.collider != null && !hit.collider.isTrigger;
                // Unity 5 has no public RaycastNonAlloc. Ignore trigger hits and
                // choose the nearest solid hit only in that uncommon fallback.
                if (!solid)
                {
                    var hits = Physics.RaycastAll(previous, segment.normalized, segment.magnitude, ~(1 << 2));
                    float nearest = float.PositiveInfinity;
                    foreach (var candidate in hits)
                        if (candidate.collider != null && !candidate.collider.isTrigger && candidate.distance < nearest)
                        { hit = candidate; nearest = candidate.distance; solid = true; }
                }
                if (solid) { point = hit.point; normal = hit.normal.normalized; stopped = true; }
            }
            points[i] = point; previous = point;
            if (stopped) { last = i; break; }
        }
        for (int i = last + 1; i < Rings; i++) points[i] = previous;
        Length = Vector3.Distance(origin, previous);
        DrawStream(last, normal, stopped);
        if (Time.time >= nextDrop)
        {
            nextDrop = Time.time + .035f;
            for (int j = 0; j < 3; j++)
            {
                int at = Mathf.Clamp(1 + (int)(Random01() * last * .75f), 1, last);
                var point = points[at];
                var drift = direction * (.4f + .5f * Random01()) + right * ((Random01() - .5f) * 1.2f) - Vector3.up * (.2f + .7f * Random01());
                drops.Emit(point + right * ((Random01() - .5f) * .15f), drift, .09f + .09f * Random01(), .24f + .18f * Random01(), DropColor());
            }
        }
        if (stopped && Time.time >= nextSplash)
        {
            nextSplash = Time.time + .05f;
            var side = Vector3.Cross(normal, Mathf.Abs(normal.y) > .9f ? Vector3.forward : Vector3.up).normalized;
            var along = Vector3.Cross(normal, side).normalized;
            for (int j = 0; j < 14; j++)
            {
                float angle = Random01() * Mathf.PI * 2;
                var radial = side * Mathf.Cos(angle) + along * Mathf.Sin(angle);
                var bounce = normal * (2.8f + 1.2f * Random01()) + radial * (.6f + 1.8f * Random01());
                splashes.Emit(previous + normal * .035f + radial * (.04f * Random01()), bounce, .08f + .12f * Random01(), .22f + .2f * Random01(), DropColor());
            }
            // A few broad wet flecks make the contact readable at avatar distance.
            for (int j = 0; j < 3; j++) splashes.Emit(previous + normal * .045f, normal * (.3f + .5f * Random01()) + side * ((Random01() - .5f) * 2), .23f + .15f * Random01(), .12f + .09f * Random01(), DropColor());
        }
    }
    void DrawStream(int last, Vector3 impactNormal, bool stopped)
    {
        for (int i = 0; i < Rings; i++)
        {
            int at = Mathf.Min(i, last);
            var tangent = at == last ? points[at] - points[Mathf.Max(0, at - 1)] : points[at + 1] - points[at];
            if (tangent.sqrMagnitude < .000001f) tangent = Vector3.forward;
            tangent.Normalize();
            var across = Vector3.Cross(tangent, Vector3.up);
            if (across.sqrMagnitude < .01f) across = Vector3.Cross(tangent, Vector3.right);
            across.Normalize(); var up = Vector3.Cross(across, tangent).normalized;
            float fraction = at / (float)Mathf.Max(1, last);
            float pulse = 1 + .21f * Mathf.Sin(Time.time * 19 - at * .93f) + .12f * Mathf.Sin(Time.time * 31 - at * 1.7f);
            float radius = Mathf.Lerp(.115f, .065f, fraction) * pulse;
            if (i > last) radius = 0;
            for (int j = 0; j < Sides; j++)
            {
                float angle = j * Mathf.PI * 2 / Sides;
                float lumpy = 1 + .11f * Mathf.Sin(at * 1.13f + j * 2.3f + Time.time * 11);
                var offset = (across * Mathf.Cos(angle) + up * (Mathf.Sin(angle) * .83f)) * (radius * lumpy);
                var point = points[at] + offset;
                if (stopped && at >= last - 1)
                {
                    float behind = Vector3.Dot(point - points[last], impactNormal);
                    if (behind < .008f) point += impactNormal * (.008f - behind);
                }
                vertices[i * Sides + j] = root.transform.InverseTransformPoint(point);
                float shade = .86f + .13f * Mathf.Sin(angle + .7f) + .05f * Mathf.Sin(at * .8f - Time.time * 8);
                colors[i * Sides + j] = new Color32((byte)(155 * shade), (byte)(167 * shade), (byte)(30 + 13 * Mathf.Abs(Mathf.Sin(at * .6f))), 248);
            }
        }
        mesh.vertices = vertices; mesh.colors32 = colors; mesh.RecalculateBounds();
    }
    public void Destroy()
    {
        StopParticles();
        if (root != null) Object.Destroy(root);
        if (mesh != null) Object.Destroy(mesh);
        if (material != null) Object.Destroy(material);
        if (particleMaterial != null) Object.Destroy(particleMaterial);
        if (texture != null) Object.Destroy(texture);
        if (streamTexture != null) Object.Destroy(streamTexture);
    }
}

using System;
using UnityEngine;

namespace MSCCoop;

// Six native walkers share the same rig. The additional outfits replace only
// their existing shirt material; the native face, pants, skeleton and clips stay intact.
static class PlayerLooks
{
    public const int Count = 12;
    public static readonly string[] Names =
    {
        "Кале", "Юлли", "Кристиан", "Унто", "Альпо", "Рауно",
        "Кале — другой наряд", "Юлли — другой наряд", "Кристиан — другой наряд",
        "Унто — другой наряд", "Альпо — другой наряд", "Рауно — другой наряд"
    };
    public static readonly string[] NativeNames =
    {
        "Kale", "Julli", "Kristian", "Unto", "Alpo", "Rauno",
        "Kale", "Julli", "Kristian", "Unto", "Alpo", "Rauno"
    };
    // Every replacement is referenced by a native bodymesh in the installed scene.
    static readonly string[] shirts =
    {
        null, null, null, null, null, null,
        "char_shirt02", "char_shirt05", "char_shirt07", "char_shirt09", "char_shirt12", "char_shirt14"
    };
    public static bool Valid(int value) => value >= 0 && value < Count;
    public static string Shirt(int look) => Valid(look) ? shirts[look] : null;

    public static bool ApplyClothing(GameObject clone, int look)
    {
        if (clone == null || !Valid(look)) return false;
        var wanted = shirts[look];
        if (wanted == null) return true;
        Material replacement = null;
        foreach (Material material in Resources.FindObjectsOfTypeAll(typeof(Material)))
            if (material != null && material.name == wanted) { replacement = material; break; }
        if (replacement == null) return false;
        bool applied = false;
        foreach (var renderer in clone.GetComponentsInChildren<SkinnedMeshRenderer>(true))
        {
            // This exact native bodymesh layout is shirt/pants/face. Accessories
            // sometimes share shirt textures, so their renderers are not changed.
            if (renderer.name != "bodymesh") continue;
            var materials = renderer.sharedMaterials;
            if (materials.Length != 3 || materials[0] == null || materials[1] == null || materials[2] == null ||
                !materials[0].name.StartsWith("char_shirt", StringComparison.Ordinal) ||
                !materials[1].name.StartsWith("char_pants", StringComparison.Ordinal) ||
                !materials[2].name.StartsWith("char_face", StringComparison.Ordinal)) continue;
            materials[0] = replacement;
            // Assign a renderer-local array; never modify a native shared Material.
            renderer.sharedMaterials = materials;
            applied = true;
        }
        return applied;
    }

    static readonly Texture2D[] portraits = new Texture2D[Count];
    public static Texture2D Portrait(int look)
    {
        if (!Valid(look)) return null;
        if (portraits[look] != null) return portraits[look];
        using (var stream = typeof(PlayerLooks).Assembly.GetManifestResourceStream("SatsumaCoop.Look" + look))
        {
            if (stream == null) return null;
            var bytes = new byte[stream.Length]; int at = 0, read;
            while (at < bytes.Length && (read = stream.Read(bytes, at, bytes.Length - at)) > 0) at += read;
            if (at != bytes.Length) return null;
            var texture = new Texture2D(2, 2);
            if (!texture.LoadImage(bytes)) { UnityEngine.Object.Destroy(texture); return null; }
            portraits[look] = texture; return texture;
        }
    }
}

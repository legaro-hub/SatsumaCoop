using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace MSCCoop;

// Sidecar metadata only: this class never writes an MSC save or client scratch save.
sealed class PlayerLocationStore(string directory)
{
    const uint Magic = 0x31534C50;
    public const int MaxPlayers = 64, MaxFileBytes = 8192;
    public struct Location
    {
        public string Identity;
        public float X, Y, Z, Yaw;
    }
    public static bool ValidKey(string key)
    {
        if (key == null || key.Length != 64) return false;
        foreach (char c in key) if (!(c >= '0' && c <= '9' || c >= 'a' && c <= 'f')) return false;
        return true;
    }
    public static bool ValidIdentity(string identity)
    {
        if (identity == null) return false;
        if (identity.StartsWith("lan:", StringComparison.Ordinal))
        {
            if (identity.Length != 36) return false;
            for (int i = 4; i < identity.Length; i++)
                if (!(identity[i] >= '0' && identity[i] <= '9' || identity[i] >= 'a' && identity[i] <= 'f')) return false;
            return identity.Substring(4) != new string('0', 32);
        }
        if (!identity.StartsWith("steam:", StringComparison.Ordinal) || identity.Length < 7 || identity.Length > 26) return false;
        ulong id; return ulong.TryParse(identity.Substring(6), out id) && id != 0 && identity.Substring(6) == id.ToString(System.Globalization.CultureInfo.InvariantCulture);
    }
    public static bool Valid(Location value) => ValidIdentity(value.Identity) && Finite(value.X) && Finite(value.Y) && Finite(value.Z) &&
        Finite(value.Yaw) && Math.Abs(value.X) <= 5000 && Math.Abs(value.Z) <= 5000 && value.Y >= -100 && value.Y <= 1000 && value.Yaw >= 0 && value.Yaw < 360;
    static bool Finite(float value) => !float.IsNaN(value) && !float.IsInfinity(value);
    public static string WorldFingerprint(string saveRoot)
    {
        var path = Path.Combine(saveRoot, "defaultES2File.txt");
        if (!File.Exists(path)) return null;
        using (var stream = File.OpenRead(path))
        {
            if (stream.Length == 0 || stream.Length > 64 * 1024 * 1024) return null;
            using (var hash = SHA256.Create())
            {
                var bytes = hash.ComputeHash(stream); var result = new StringBuilder(64);
                foreach (var b in bytes) result.Append(b.ToString("x2")); return result.ToString();
            }
        }
    }
    public static string LocalProfile(string dataDir)
    {
        var path = Path.Combine(dataDir, "player-profile-id.txt");
        if (File.Exists(path))
        {
            if (new FileInfo(path).Length > 80) throw new IOException("Повреждён идентификатор профиля игрока.");
            var old = File.ReadAllText(path).Trim();
            if (!ValidIdentity("lan:" + old)) throw new IOException("Повреждён идентификатор профиля игрока.");
            return old;
        }
        Directory.CreateDirectory(dataDir);
        var profile = Guid.NewGuid().ToString("N");
        using (var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        using (var writer = new StreamWriter(stream, Encoding.ASCII)) writer.Write(profile);
        return profile;
    }
    public Dictionary<string, Location> Load(string worldKey)
    {
        if (!ValidKey(worldKey)) return new Dictionary<string, Location>();
        var path = Path.Combine(directory, worldKey + ".positions");
        if (!File.Exists(path)) return new Dictionary<string, Location>();
        if (new FileInfo(path).Length > MaxFileBytes) throw new IOException("Слишком большой файл позиций игроков.");
        return Decode(File.ReadAllBytes(path), worldKey);
    }
    public void Save(string worldKey, ICollection<Location> locations)
    {
        var bytes = Encode(worldKey, locations);
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, worldKey + ".positions");
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(temporary, bytes);
            if (File.Exists(path)) File.Replace(temporary, path, path + ".bak");
            else File.Move(temporary, path);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
    public static byte[] Encode(string worldKey, ICollection<Location> locations)
    {
        if (!ValidKey(worldKey) || locations == null || locations.Count > MaxPlayers) throw new IOException("Недопустимый набор позиций.");
        using (var stream = new MemoryStream())
        using (var writer = new BinaryWriter(stream))
        {
            writer.Write(Magic); writer.Write((byte)1); writer.Write(Encoding.ASCII.GetBytes(worldKey)); writer.Write((byte)locations.Count);
            var seen = new HashSet<string>();
            foreach (var location in locations)
            {
                if (!Valid(location) || !seen.Add(location.Identity)) throw new IOException("Недопустимая позиция или повтор профиля.");
                var identity = Encoding.ASCII.GetBytes(location.Identity); writer.Write((byte)identity.Length); writer.Write(identity);
                writer.Write(location.X); writer.Write(location.Y); writer.Write(location.Z); writer.Write(location.Yaw);
            }
            return stream.ToArray();
        }
    }
    public static Dictionary<string, Location> Decode(byte[] bytes, string worldKey)
    {
        if (!ValidKey(worldKey) || bytes == null || bytes.Length > MaxFileBytes) throw new IOException("Недопустимый файл позиций.");
        try
        {
            using (var stream = new MemoryStream(bytes, false))
            using (var reader = new BinaryReader(stream))
            {
                if (reader.ReadUInt32() != Magic || reader.ReadByte() != 1 || Encoding.ASCII.GetString(reader.ReadBytes(64)) != worldKey)
                    throw new IOException("Позиции принадлежат другому сохранению.");
                int count = reader.ReadByte(); if (count > MaxPlayers) throw new IOException("Слишком много профилей.");
                var result = new Dictionary<string, Location>();
                for (int i = 0; i < count; i++)
                {
                    int length = reader.ReadByte(); if (length < 7 || length > 36) throw new IOException("Недопустимая длина профиля.");
                    var identityBytes = reader.ReadBytes(length); if (identityBytes.Length != length) throw new EndOfStreamException();
                    foreach (var b in identityBytes) if (b > 127) throw new IOException("Недопустимый профиль.");
                    var value = new Location { Identity = Encoding.ASCII.GetString(identityBytes), X = reader.ReadSingle(), Y = reader.ReadSingle(), Z = reader.ReadSingle(), Yaw = reader.ReadSingle() };
                    if (!Valid(value) || result.ContainsKey(value.Identity)) throw new IOException("Недопустимая позиция или повтор профиля.");
                    result.Add(value.Identity, value);
                }
                if (stream.Position != stream.Length) throw new IOException("Лишние данные в файле позиций.");
                return result;
            }
        }
        catch (EndOfStreamException) { throw new IOException("Неполный файл позиций."); }
    }
}

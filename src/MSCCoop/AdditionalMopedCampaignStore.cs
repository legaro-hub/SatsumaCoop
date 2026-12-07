using System;
using System.IO;
using System.IO.IsolatedStorage;
using System.Security.Cryptography;
using System.Text;
using MSCCoop.Net;

namespace MSCCoop;

struct AdditionalMopedRecord
{
    public byte Id; // Exactly the existing physical copy IDs 2 and 3.
    public Vec3 Position;
    public Quat Rotation;
}

// Separate mod metadata. Never reads or writes a native MSC/Jonnez ES2 key.
sealed class AdditionalMopedCampaignStore(string directory)
{
    const uint Magic = 0x31504f4d; // MOP1
    const int PayloadBytes = 128, FileBytes = PayloadBytes + 32;
    static bool Finite(float value) => !float.IsNaN(value) && !float.IsInfinity(value);
    public static bool Valid(AdditionalMopedRecord value)
    {
        var p = value.Position; var q = value.Rotation;
        float length = q.X * q.X + q.Y * q.Y + q.Z * q.Z + q.W * q.W;
        return (value.Id == 2 || value.Id == 3) && Finite(p.X) && Finite(p.Y) && Finite(p.Z) &&
            Math.Abs(p.X) <= 5000 && Math.Abs(p.Z) <= 5000 && p.Y >= -100 && p.Y <= 1000 &&
            Finite(q.X) && Finite(q.Y) && Finite(q.Z) && Finite(q.W) && Finite(length) && length >= .9f && length <= 1.1f;
    }
    static void CheckWorld(string world)
    { if (!PlayerLocationStore.ValidKey(world)) throw new IOException("Неизвестный мир дополнительных мопедов."); }
    static string Digest(byte[] bytes)
    {
        using (var sha = SHA256.Create())
        { var b = sha.ComputeHash(bytes); var text = new StringBuilder(64); foreach (byte value in b) text.Append(value.ToString("x2")); return text.ToString(); }
    }
    // Some Unity Mono builds map missing file/path errors to IsolatedStorageException.
    // Prove absence with an exact directory lookup; Exists(false) also hides access errors.
    static bool MissingEntry(string path)
    {
        string entry = Path.GetFullPath(path);
        for (int depth = 0; depth < 128; depth++)
        {
            string parent = Path.GetDirectoryName(entry);
            if (string.IsNullOrEmpty(parent) || parent == entry) return false;
            if (Directory.Exists(parent))
            {
                string leaf = Path.GetFileName(entry);
                if (leaf.Length == 0 || leaf.IndexOf('*') >= 0 || leaf.IndexOf('?') >= 0) return false;
                return Directory.GetFileSystemEntries(parent, leaf).Length == 0;
            }
            entry = parent;
        }
        return false;
    }
    public AdditionalMopedRecord[] Load(string world, out string revision)
    {
        CheckWorld(world); revision = ""; byte[] bytes;
        string path = Path.Combine(directory, world + ".mopeds");
        try
        {
            using (var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                if (file.Length != FileBytes) throw new IOException("Неверный размер файла дополнительных мопедов.");
                bytes = new byte[FileBytes]; int at = 0;
                while (at < bytes.Length) { int n = file.Read(bytes, at, bytes.Length - at); if (n == 0) throw new EndOfStreamException(); at += n; }
                if (file.ReadByte() != -1) throw new IOException("Файл дополнительных мопедов изменился при чтении.");
            }
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
        catch (IsolatedStorageException) { if (MissingEntry(path)) return null; throw; }
        var result = Decode(bytes, world); revision = Digest(bytes); return result;
    }
    // Compare the loaded revision under an exclusive sidecar lock, so another
    // save/load or newly corrupt metadata cannot be silently overwritten.
    public string Save(string world, AdditionalMopedRecord[] values, string expectedRevision)
    {
        byte[] bytes = Encode(world, values);
        if (expectedRevision == null || expectedRevision.Length != 0 && !PlayerLocationStore.ValidKey(expectedRevision))
            throw new IOException("Неизвестная версия данных дополнительных мопедов.");
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, world + ".mopeds");
        string temporary = Path.Combine(directory, "mop-" + Guid.NewGuid().ToString("N") + ".tmp");
        using (var guard = new FileStream(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
        {
            string actual; Load(world, out actual);
            if (actual != expectedRevision) throw new IOException("Данные дополнительных мопедов изменились после загрузки.");
            try
            {
                using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None)) file.Write(bytes, 0, bytes.Length);
                if (File.Exists(path)) File.Replace(temporary, path, null); else File.Move(temporary, path);
            }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
        }
        return Digest(bytes);
    }
    public static byte[] Encode(string world, AdditionalMopedRecord[] values)
    {
        CheckWorld(world);
        if (values == null || values.Length != 2 || values[0].Id != 2 || values[1].Id != 3 || !Valid(values[0]) || !Valid(values[1]))
            throw new IOException("Неполный набор или неверная поза дополнительных мопедов.");
        byte[] payload;
        using (var stream = new MemoryStream()) using (var writer = new BinaryWriter(stream))
        {
            writer.Write(Magic); writer.Write((byte)1); writer.Write(Encoding.ASCII.GetBytes(world)); writer.Write((byte)2);
            foreach (var value in values)
            {
                writer.Write(value.Id); writer.Write(value.Position.X); writer.Write(value.Position.Y); writer.Write(value.Position.Z);
                writer.Write(value.Rotation.X); writer.Write(value.Rotation.Y); writer.Write(value.Rotation.Z); writer.Write(value.Rotation.W);
            }
            payload = stream.ToArray();
        }
        if (payload.Length != PayloadBytes) throw new IOException("Неверный размер данных дополнительных мопедов.");
        using (var sha = SHA256.Create())
        {
            byte[] sum = sha.ComputeHash(payload), result = new byte[FileBytes];
            Buffer.BlockCopy(payload, 0, result, 0, payload.Length); Buffer.BlockCopy(sum, 0, result, payload.Length, sum.Length); return result;
        }
    }
    public static AdditionalMopedRecord[] Decode(byte[] bytes, string world)
    {
        CheckWorld(world);
        if (bytes == null || bytes.Length != FileBytes) throw new IOException("Неверный файл дополнительных мопедов.");
        using (var sha = SHA256.Create())
        { var sum = sha.ComputeHash(bytes, 0, PayloadBytes); for (int i = 0; i < sum.Length; i++) if (sum[i] != bytes[PayloadBytes + i]) throw new IOException("Повреждена контрольная сумма дополнительных мопедов."); }
        using (var stream = new MemoryStream(bytes, 0, PayloadBytes, false)) using (var reader = new BinaryReader(stream))
        {
            if (reader.ReadUInt32() != Magic || reader.ReadByte() != 1 || Encoding.ASCII.GetString(reader.ReadBytes(64)) != world || reader.ReadByte() != 2)
                throw new IOException("Дополнительные мопеды принадлежат другому миру или формату.");
            var result = new AdditionalMopedRecord[2];
            for (int i = 0; i < result.Length; i++)
            {
                var value = new AdditionalMopedRecord { Id = reader.ReadByte(), Position = new Vec3 { X = reader.ReadSingle(), Y = reader.ReadSingle(), Z = reader.ReadSingle() },
                    Rotation = new Quat { X = reader.ReadSingle(), Y = reader.ReadSingle(), Z = reader.ReadSingle(), W = reader.ReadSingle() } };
                if (value.Id != i + 2 || !Valid(value)) throw new IOException("Повтор ID или неверная поза дополнительных мопедов.");
                result[i] = value;
            }
            if (stream.Position != PayloadBytes) throw new IOException("Лишние данные дополнительных мопедов."); return result;
        }
    }
}

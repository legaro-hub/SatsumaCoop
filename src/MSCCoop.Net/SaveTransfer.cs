using System;
using System.Collections.Generic;

namespace MSCCoop.Net;

public sealed class SaveFile(string name, byte[] data)
{
    public readonly string Name = name;
    public readonly byte[] Data = data;
}
public static class SaveTransfer
{
    public const int ChunkBytes = 12 * 1024;
    public const int MaxFileBytes = 16 * 1024 * 1024;
    public const int MaxTotalBytes = 64 * 1024 * 1024;
    public const int MaxFiles = 32;
    public const int MaxNameChars = 64;

    // Kept for source compatibility; game-flow code should check TrySend before StartGame.
    public static void Send(Session session, Connection to, List<SaveFile> files) => TrySend(session, to, files);
    public static bool TrySend(Session session, Connection to, List<SaveFile> files)
    {
        if (session == null || to == null || files == null || files.Count > MaxFiles) return false;
        int total = 0;
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in files)
        {
            if (file == null || !IsSafeName(file.Name) || file.Data == null || file.Data.Length > MaxFileBytes
                || file.Data.Length > MaxTotalBytes - total || !names.Add(file.Name)) return false;
            total += file.Data.Length;
        }
        session.BeginMessage(MessageType.SaveBegin);
        if (!session.Send(to, Channel.Bulk)) return false;
        foreach (var file in files)
        {
            int offset = 0;
            do
            {
                int count = Math.Min(ChunkBytes, file.Data.Length - offset);
                var w = session.BeginMessage(MessageType.SaveChunk);
                w.WriteString(file.Name, MaxNameChars); w.WriteUInt((uint)file.Data.Length);
                w.WriteUInt((uint)offset); w.WriteUShort((ushort)count); w.WriteBytes(file.Data, offset, count);
                if (!session.Send(to, Channel.Bulk)) return false;
                offset += count;
            } while (offset < file.Data.Length);
        }
        var done = session.BeginMessage(MessageType.SaveComplete);
        done.WriteByte((byte)files.Count); done.WriteUInt(Hash(files));
        return session.Send(to, Channel.Bulk);
    }
    public static bool IsSafeName(string name)
    {
        if (string.IsNullOrEmpty(name) || name.Length < 5 || name.Length > MaxNameChars
            || !name.EndsWith(".txt", StringComparison.Ordinal) || name.StartsWith(".", StringComparison.Ordinal)
            || name[0] == ' ' || name.IndexOf("..", StringComparison.Ordinal) >= 0) return false;
        foreach (char c in name)
            if (!(c >= 'a' && c <= 'z' || c >= 'A' && c <= 'Z' || c >= '0' && c <= '9'
                || c == '_' || c == '-' || c == '.' || c == ' ')) return false;
        string stem = name.Substring(0, name.IndexOf('.')).TrimEnd(' ', '.').ToUpperInvariant();
        if (stem == "CON" || stem == "PRN" || stem == "AUX" || stem == "NUL") return false;
        if (stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal) || stem.StartsWith("LPT", StringComparison.Ordinal))
            && stem[3] >= '1' && stem[3] <= '9') return false;
        return true;
    }
    public static uint Hash(List<SaveFile> files)
    {
        var sorted = new List<SaveFile>(files);
        sorted.Sort((a, b) => string.CompareOrdinal(a.Name, b.Name));
        uint hash = Fnv.Offset32;
        foreach (var file in sorted)
        {
            for (int i = 0; i < file.Name.Length; i++) { hash ^= file.Name[i]; hash *= 16777619; }
            hash = Fnv.Hash32(file.Data, 0, file.Data.Length, hash);
        }
        return hash;
    }
}
public sealed class SaveReceiver
{
    readonly Dictionary<string, byte[]> files = new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<string, int> received = new(StringComparer.OrdinalIgnoreCase);
    int totalBytes;
    public void Reset() { files.Clear(); received.Clear(); totalBytes = 0; }
    public bool HandleChunk(BitReader r)
    {
        if (r == null) return false;
        string name = r.ReadString(SaveTransfer.MaxNameChars);
        uint total = r.ReadUInt(), offset = r.ReadUInt(); int count = r.ReadUShort();
        // No uint addition overflow; verify payload before allocating or modifying state.
        if (r.Overflow || !SaveTransfer.IsSafeName(name) || total > SaveTransfer.MaxFileBytes
            || count > SaveTransfer.ChunkBytes || offset > total || (uint)count > total - offset
            || r.RemainingBits < count * 8 || (count == 0 && total != 0)) return false;
        byte[] data;
        if (!files.TryGetValue(name, out data))
        {
            if (files.Count >= SaveTransfer.MaxFiles || offset != 0 || total > SaveTransfer.MaxTotalBytes - totalBytes) return false;
            data = new byte[(int)total]; files.Add(name, data); received.Add(name, 0); totalBytes += data.Length;
        }
        if (data.Length != total || (uint)received[name] != offset) return false;
        r.ReadBytes(data, (int)offset, count); received[name] += count;
        return !r.Overflow;
    }
    public bool Complete(BitReader r, out List<SaveFile> result)
    {
        result = null; if (r == null) return false;
        int count = r.ReadByte(); uint hash = r.ReadUInt();
        if (r.Overflow || count > SaveTransfer.MaxFiles || count != files.Count) return false;
        var list = new List<SaveFile>(files.Count);
        foreach (var pair in files)
        {
            if (received[pair.Key] != pair.Value.Length) return false;
            list.Add(new SaveFile(pair.Key, pair.Value));
        }
        if (SaveTransfer.Hash(list) != hash) return false;
        result = list; return true;
    }
}

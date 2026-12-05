using System;
using System.Collections.Generic;

namespace MSCCoop.Net;

public struct ResyncEntry
{
    public uint Key;
    public ulong Value;
    public ResyncEntry(uint key, ulong value) { Key = key; Value = value; }
}

public enum ResyncKind : byte { Digest, Inspect, Details, Repair, Values }

public struct ResyncPacket
{
    public ResyncKind Kind;
    public byte Section;
    public uint Epoch, Round, Token;
    public int Count, Offset;
    public ulong Digest;
    public bool Forced;
    public ResyncEntry[] Entries;
    public uint[] Keys;
}

// Optional semantic state repair. Values are adapter-defined canonical scalars;
// this protocol never carries FSM events, purchases or other repeatable actions.
public static class ResyncMessages
{
    public const MessageType Type = (MessageType)137;
    public const byte Version = 1;
    public const int MaxSections = 8, MaxEntries = 512, PageEntries = 32;
    public const int HeaderBytes = 15, MaxBytes = 20 + PageEntries * 12;

    public static bool Valid(ResyncPacket p)
    {
        if (p.Epoch == 0 || p.Section == 0 || p.Section > MaxSections) return false;
        switch (p.Kind)
        {
            case ResyncKind.Digest:
                return p.Round != 0 && p.Token == 0 && p.Count >= 0 && p.Count <= MaxEntries &&
                    p.Offset == 0 && p.Entries == null && p.Keys == null;
            case ResyncKind.Inspect:
                return p.Token != 0 && p.Count == 0 && p.Offset == 0 && p.Digest == 0 &&
                    !p.Forced && p.Entries == null && p.Keys == null;
            case ResyncKind.Details:
                if (p.Round == 0 || p.Token == 0 || p.Count < 0 || p.Count > MaxEntries ||
                    p.Offset < 0 || p.Offset > p.Count || p.Offset % PageEntries != 0 ||
                    p.Digest != 0 || p.Forced || p.Keys != null || p.Entries == null ||
                    p.Entries.Length != Math.Min(PageEntries, p.Count - p.Offset)) return false;
                return (p.Count == 0 || p.Offset < p.Count) && Unique(p.Entries);
            case ResyncKind.Repair:
                return p.Round != 0 && p.Token != 0 && p.Count == 0 && p.Offset == 0 &&
                    p.Digest == 0 && !p.Forced && p.Entries == null && p.Keys != null &&
                    p.Keys.Length > 0 && p.Keys.Length <= PageEntries && Unique(p.Keys);
            case ResyncKind.Values:
                return p.Round != 0 && p.Token != 0 && p.Count == 0 && p.Offset == 0 &&
                    p.Digest == 0 && !p.Forced && p.Keys == null && p.Entries != null &&
                    p.Entries.Length > 0 && p.Entries.Length <= PageEntries && Unique(p.Entries);
            default: return false;
        }
    }

    static bool Unique(ResyncEntry[] entries)
    {
        for (int i = 0; i < entries.Length; i++)
        {
            if (entries[i].Key == 0) return false;
            for (int j = 0; j < i; j++) if (entries[j].Key == entries[i].Key) return false;
        }
        return true;
    }

    static bool Unique(uint[] keys)
    {
        for (int i = 0; i < keys.Length; i++)
        {
            if (keys[i] == 0) return false;
            for (int j = 0; j < i; j++) if (keys[j] == keys[i]) return false;
        }
        return true;
    }

    public static int PacketBytes(ResyncPacket p)
    {
        switch (p.Kind)
        {
            case ResyncKind.Digest: return HeaderBytes + 11;
            case ResyncKind.Inspect: return HeaderBytes;
            case ResyncKind.Details: return HeaderBytes + 5 + (p.Entries == null ? 0 : p.Entries.Length * 12);
            case ResyncKind.Repair: return HeaderBytes + 1 + (p.Keys == null ? 0 : p.Keys.Length * 4);
            case ResyncKind.Values: return HeaderBytes + 1 + (p.Entries == null ? 0 : p.Entries.Length * 12);
            default: return 0;
        }
    }

    public static void Write(BitWriter w, ResyncPacket p)
    {
        if (w == null) throw new ArgumentNullException("w");
        if (!Valid(p) || w.Overflow || w.RemainingBits < PacketBytes(p) * 8)
            throw new ArgumentException("Invalid resync packet or insufficient capacity.");
        w.WriteByte(Version); w.WriteByte((byte)p.Kind); w.WriteByte(p.Section);
        w.WriteUInt(p.Epoch); w.WriteUInt(p.Round); w.WriteUInt(p.Token);
        switch (p.Kind)
        {
            case ResyncKind.Digest:
                w.WriteUShort((ushort)p.Count); w.WriteULong(p.Digest); w.WriteByte(p.Forced ? (byte)1 : (byte)0); break;
            case ResyncKind.Details:
                w.WriteUShort((ushort)p.Count); w.WriteUShort((ushort)p.Offset); WriteEntries(w, p.Entries); break;
            case ResyncKind.Repair:
                w.WriteByte((byte)p.Keys.Length); foreach (uint key in p.Keys) w.WriteUInt(key); break;
            case ResyncKind.Values: WriteEntries(w, p.Entries); break;
        }
    }

    static void WriteEntries(BitWriter w, ResyncEntry[] entries)
    {
        w.WriteByte((byte)entries.Length);
        foreach (var e in entries) { w.WriteUInt(e.Key); w.WriteULong(e.Value); }
    }

    static bool ReadEntries(BitReader r, out ResyncEntry[] entries)
    {
        entries = null; int count = r.ReadByte();
        if (r.Overflow || count > PageEntries || r.RemainingBits != count * 96) return false;
        entries = new ResyncEntry[count];
        for (int i = 0; i < count; i++) entries[i] = new ResyncEntry(r.ReadUInt(), r.ReadULong());
        return !r.Overflow;
    }

    public static bool TryRead(BitReader r, out ResyncPacket packet)
    {
        packet = default(ResyncPacket);
        if (r == null) return false;
        if (r.Overflow || r.RemainingBits < HeaderBytes * 8 || r.RemainingBits > MaxBytes * 8) return Fail(r);
        byte version = r.ReadByte();
        var p = new ResyncPacket { Kind = (ResyncKind)r.ReadByte(), Section = r.ReadByte(),
            Epoch = r.ReadUInt(), Round = r.ReadUInt(), Token = r.ReadUInt() };
        switch (p.Kind)
        {
            case ResyncKind.Digest:
                p.Count = r.ReadUShort(); p.Digest = r.ReadULong(); byte force = r.ReadByte();
                if (force > 1) return Fail(r); p.Forced = force == 1; break;
            case ResyncKind.Inspect: break;
            case ResyncKind.Details:
                p.Count = r.ReadUShort(); p.Offset = r.ReadUShort();
                if (!ReadEntries(r, out p.Entries)) return Fail(r); break;
            case ResyncKind.Repair:
                int count = r.ReadByte();
                if (count < 1 || count > PageEntries || r.RemainingBits != count * 32) return Fail(r);
                p.Keys = new uint[count]; for (int i = 0; i < count; i++) p.Keys[i] = r.ReadUInt(); break;
            case ResyncKind.Values: if (!ReadEntries(r, out p.Entries)) return Fail(r); break;
            default: return Fail(r);
        }
        if (version != Version || r.Overflow || r.RemainingBits != 0 || !Valid(p)) return Fail(r);
        packet = p; return true;
    }

    static bool Fail(BitReader r) { r.Invalidate(); return false; }

    // Order-independent digest; sorting and validating one bounded capture also
    // prevents duplicate keys from hiding a catalog mismatch.
    public static bool Canonicalize(List<ResyncEntry> entries, out ulong digest)
    {
        digest = 14695981039346656037UL;
        if (entries == null || entries.Count > MaxEntries) return false;
        entries.Sort((a, b) => a.Key.CompareTo(b.Key));
        uint previous = 0;
        foreach (var entry in entries)
        {
            if (entry.Key == 0 || entry.Key == previous) return false;
            previous = entry.Key;
            ulong key = entry.Key, value = entry.Value;
            for (int i = 0; i < 4; i++) { digest = unchecked((digest ^ (byte)key) * 1099511628211UL); key >>= 8; }
            for (int i = 0; i < 8; i++) { digest = unchecked((digest ^ (byte)value) * 1099511628211UL); value >>= 8; }
        }
        return true;
    }
}

using System;
using System.Text;

namespace MSCCoop.Net;

public struct CampaignNameState
{
    public uint Generation, Revision;
    public int Days;
    public byte StartMode;
    public string WorldKey, Name;
}

// Optional campaign display metadata. This codec does not admit a player or alter save identity.
public static class CampaignNameMessages
{
    public const MessageType Type = (MessageType)136;
    public const int MaxNameChars = 40, MaxWorldKeyChars = 64;
    public const int MinBytes = 17, MaxBytes = 223, MaxDays = 1000000;
    public const byte StartUnknown = 0, StartContinue = 1, StartFresh = 2;

    // Strip controls, rich-text brackets and malformed surrogate units; preserve valid pairs.
    // Limit counts UTF-16 code units, matching BitWriter.WriteString. Whitespace inside stays intact.
    public static string Sanitize(string value)
    {
        if (string.IsNullOrEmpty(value)) return string.Empty;
        var result = new StringBuilder(MaxNameChars);
        for (int i = 0; i < value.Length; i++)
        {
            char c = value[i];
            if (char.IsControl(c) || c == '<' || c == '>' || UnsafeDisplayChar(c)) continue;
            if (result.Length == 0 && char.IsWhiteSpace(c)) continue;
            if (char.IsHighSurrogate(c))
            {
                if (i + 1 >= value.Length || !char.IsLowSurrogate(value[i + 1])) continue;
                if (result.Length + 2 > MaxNameChars) break;
                result.Append(c); result.Append(value[++i]);
            }
            else if (!char.IsLowSurrogate(c))
            {
                if (result.Length == MaxNameChars) break;
                result.Append(c);
            }
        }
        return result.ToString().Trim();
    }

    // Single-line titles exclude explicit Unicode line and bidirectional controls.
    // Keep ZWJ (U+200D), which joins valid emoji and script glyph sequences.
    static bool UnsafeDisplayChar(char c) => c == 0x2028 || c == 0x2029 || c == 0x061c ||
        c == 0x200e || c == 0x200f || c >= 0x202a && c <= 0x202e ||
        c >= 0x2066 && c <= 0x2069;

    public static bool ValidName(string value) => value != null && value.Length != 0 &&
        value.Length <= MaxNameChars && string.Equals(value, Sanitize(value), StringComparison.Ordinal);

    public static bool ValidWorldKey(string value)
    {
        if (value == null) return false;
        if (value.Length == 0) return true;
        if (value.Length != MaxWorldKeyChars) return false;
        bool nonzero = false;
        foreach (char c in value)
        {
            if (!(c >= '0' && c <= '9' || c >= 'a' && c <= 'f')) return false;
            nonzero |= c != '0';
        }
        return nonzero;
    }

    public static bool Valid(CampaignNameState value) => value.Generation != 0 && value.Revision != 0 &&
        ValidWorldKey(value.WorldKey) && ValidName(value.Name) && value.Days >= -1 && value.Days <= MaxDays && value.StartMode <= StartFresh;

    // UInt Generation, UInt Revision, byte length + UTF16 WorldKey, byte length + UTF16 Name, signed Int32 Days, byte StartMode.
    // -1 is unknown; encode its exact two's-complement bits through the UInt wire primitive.
    public static void Write(BitWriter writer, CampaignNameState value)
    {
        if (writer == null) throw new ArgumentNullException("writer");
        if (!Valid(value)) throw new ArgumentException("Invalid campaign name metadata", "value");
        writer.WriteUInt(value.Generation); writer.WriteUInt(value.Revision);
        writer.WriteString(value.WorldKey, MaxWorldKeyChars); writer.WriteString(value.Name, MaxNameChars);
        writer.WriteUInt(unchecked((uint)value.Days)); writer.WriteByte(value.StartMode);
    }

    public static bool TryRead(BitReader reader, out CampaignNameState value)
    {
        value = default;
        if (reader == null) return false;
        var candidate = new CampaignNameState
        {
            Generation = reader.ReadUInt(), Revision = reader.ReadUInt(),
            WorldKey = reader.ReadString(MaxWorldKeyChars), Name = reader.ReadString(MaxNameChars),
            Days = unchecked((int)reader.ReadUInt()), StartMode = reader.ReadByte()
        };
        if (reader.Overflow || reader.RemainingBits != 0 || !Valid(candidate))
        { reader.Invalidate(); return false; }
        value = candidate; return true;
    }
}

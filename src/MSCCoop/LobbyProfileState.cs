using System;
using System.Text;
using MSCCoop.Net;

namespace MSCCoop;

// Small, bounded lobby packets. Only the host publishes the roster.
sealed class LobbyProfile
{
    public byte Slot, Look;
    public string Name;
    public bool Ready;
}

static class LobbyProfileState
{
    public const MessageType IntentMessage = (MessageType)117;
    public const MessageType SnapshotMessage = (MessageType)118;

    public static string CleanName(string value)
    {
        var result = new StringBuilder();
        if (value != null)
            for (int i = 0; i < value.Length && result.Length < Protocol.MaxNameChars; i++)
            {
                char ch = value[i];
                if (char.IsControl(ch) || ch == '<' || ch == '>') continue;
                if (char.IsHighSurrogate(ch))
                {
                    if (i + 1 < value.Length && char.IsLowSurrogate(value[i + 1]) && result.Length + 2 <= Protocol.MaxNameChars)
                    { result.Append(ch).Append(value[++i]); }
                }
                else if (!char.IsLowSurrogate(ch)) result.Append(ch);
            }
        string name = result.ToString().Trim();
        return name.Length == 0 ? "Игрок" : name;
    }

    public static bool ValidName(string value) => value != null && value == CleanName(value);
    public static bool Newer(ushort value, ushort previous) => unchecked((short)(value - previous)) > 0;
    public static bool Newer(uint value, uint previous) => unchecked((int)(value - previous)) > 0;

    public static void WriteProfile(BitWriter writer, LobbyProfile profile)
    {
        writer.WriteByte(profile.Slot);
        writer.WriteString(profile.Name, Protocol.MaxNameChars);
        writer.WriteByte(profile.Look);
        writer.WriteByte(profile.Ready ? (byte)1 : (byte)0);
    }

    public static LobbyProfile ReadProfile(BitReader reader)
    {
        byte slot = reader.ReadByte();
        string name = reader.ReadString(Protocol.MaxNameChars);
        byte look = reader.ReadByte(), ready = reader.ReadByte();
        if (reader.Overflow || slot >= Protocol.MaxPlayers || !ValidName(name) || look >= Protocol.MaxPlayerLooks || ready > 1) return null;
        return new LobbyProfile { Slot = slot, Name = name, Look = look, Ready = ready != 0 };
    }
}

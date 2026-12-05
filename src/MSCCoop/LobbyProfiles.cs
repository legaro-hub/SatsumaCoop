using System;
using MSCCoop.Net;

namespace MSCCoop;

sealed class LobbyProfiles(NetRunner runner)
{
    readonly LobbyProfile[] profiles = new LobbyProfile[Protocol.MaxPlayers];
    readonly ushort[] accepted = new ushort[Protocol.MaxPlayers];
    readonly bool[] hasSequence = new bool[Protocol.MaxPlayers];
    Session session;
    ushort sequence;
    uint epoch, revision;
    bool receivedSnapshot, desiredReady, submitted, dirty;
    string submittedName;
    byte submittedLook;
    double sendAt;
    static uint nextEpoch;

    public LobbyProfile[] Players => profiles;
    public bool LocalReady => session != null && session.State == SessionState.Connected && profiles[session.LocalSlot] != null && profiles[session.LocalSlot].Ready;
    public bool CanStart
    {
        get
        {
            if (session == null || !session.IsHost || session.State != SessionState.Connected) return false;
            for (int i = 0; i < session.Players.Length; i++)
                if (session.Players[i] != null && (profiles[i] == null || !profiles[i].Ready)) return false;
            return profiles[0] != null;
        }
    }

    public void Attach(Session value)
    {
        Detach(); session = value;
        epoch = ++nextEpoch; revision = 0;
        session.PlayerJoined += Joined;
        session.PlayerLeft += Left;
        session.MessageReceived += Message;
    }

    public void Detach()
    {
        if (session != null)
        { session.PlayerJoined -= Joined; session.PlayerLeft -= Left; session.MessageReceived -= Message; }
        session = null;
        Array.Clear(profiles, 0, profiles.Length);
        Array.Clear(accepted, 0, accepted.Length);
        Array.Clear(hasSequence, 0, hasSequence.Length);
        sequence = 0; receivedSnapshot = desiredReady = submitted = dirty = false;
        submittedName = null; submittedLook = 0; sendAt = 0;
    }

    public void SetReady(bool ready)
    {
        desiredReady = ready; dirty = true; sendAt = 0;
    }

    public void Update()
    {
        if (session == null || session.State != SessionState.Connected) return;
        string name = LobbyProfileState.CleanName(runner.PlayerName);
        byte look = runner.PlayerLook;
        if (!submitted || name != submittedName || look != submittedLook)
        {
            if (submitted) desiredReady = false;
            submittedName = name; submittedLook = look; submitted = true; dirty = true;
            sendAt = session.Now + .18;
        }
        if (!dirty || session.Now < sendAt) return;
        dirty = false;
        var own = new LobbyProfile { Slot = session.LocalSlot, Name = name, Look = look, Ready = desiredReady };
        if (session.IsHost) Accept(own);
        else
        {
            var host = session.HostConnection;
            if (host == null || !host.Established) { dirty = true; return; }
            var writer = session.BeginMessage(LobbyProfileState.IntentMessage);
            writer.WriteUShort(++sequence);
            LobbyProfileState.WriteProfile(writer, own);
            session.Send(host, Channel.Control);
        }
    }

    void Joined(PlayerInfo player)
    {
        if (!session.IsHost) return;
        profiles[player.Slot] = new LobbyProfile { Slot = player.Slot, Name = LobbyProfileState.CleanName(player.Name), Look = 0 };
        hasSequence[player.Slot] = false;
        // A changed roster must be acknowledged by everyone before a new start.
        foreach (var profile in profiles) if (profile != null) profile.Ready = false;
        desiredReady = false;
        Publish();
    }

    void Left(PlayerInfo player)
    {
        profiles[player.Slot] = null;
        hasSequence[player.Slot] = false;
        if (!session.IsHost) return;
        foreach (var profile in profiles) if (profile != null) profile.Ready = false;
        desiredReady = false;
        Publish();
    }

    void Accept(LobbyProfile profile)
    {
        var previous = profiles[profile.Slot];
        if (previous != null && (previous.Name != profile.Name || previous.Look != profile.Look)) profile.Ready = false;
        profiles[profile.Slot] = profile;
        session.UpdatePlayerName(profile.Slot, profile.Name);
        if (profile.Slot == session.LocalSlot) desiredReady = profile.Ready;
        Publish();
    }

    void Publish()
    {
        if (!session.IsHost) return;
        var writer = session.BeginMessage(LobbyProfileState.SnapshotMessage);
        writer.WriteUInt(epoch); writer.WriteUInt(++revision);
        byte count = 0;
        foreach (var profile in profiles) if (profile != null && session.Players[profile.Slot] != null) count++;
        writer.WriteByte(count);
        foreach (var profile in profiles)
            if (profile != null && session.Players[profile.Slot] != null) LobbyProfileState.WriteProfile(writer, profile);
        session.Broadcast(Channel.Control);
    }

    void Message(Connection from, MessageType type, BitReader reader)
    {
        if (type == LobbyProfileState.IntentMessage && session.IsHost)
        {
            ushort seq = reader.ReadUShort();
            var profile = LobbyProfileState.ReadProfile(reader);
            if (profile == null || reader.Overflow || reader.RemainingBits != 0 || !from.Established || profile.Slot != from.Slot ||
                profile.Slot == 0 || session.Players[profile.Slot] == null || session.Players[profile.Slot].Id != from.Id ||
                (hasSequence[profile.Slot] && !LobbyProfileState.Newer(seq, accepted[profile.Slot]))) return;
            accepted[profile.Slot] = seq; hasSequence[profile.Slot] = true;
            Accept(profile);
        }
        else if (type == LobbyProfileState.SnapshotMessage && !session.IsHost)
        {
            uint newEpoch = reader.ReadUInt(), newRevision = reader.ReadUInt();
            byte count = reader.ReadByte();
            if (!from.Established || from != session.HostConnection || count == 0 || count > Protocol.MaxPlayers ||
                (receivedSnapshot && (newEpoch != epoch || !LobbyProfileState.Newer(newRevision, revision)))) return;
            var incoming = new LobbyProfile[Protocol.MaxPlayers];
            for (int i = 0; i < count; i++)
            {
                var profile = LobbyProfileState.ReadProfile(reader);
                if (profile == null || incoming[profile.Slot] != null || session.Players[profile.Slot] == null) return;
                incoming[profile.Slot] = profile;
            }
            if (reader.Overflow || reader.RemainingBits != 0 || incoming[0] == null || incoming[session.LocalSlot] == null) return;
            for (int i = 0; i < profiles.Length; i++)
            {
                if (session.Players[i] != null && incoming[i] == null) return;
            }
            epoch = newEpoch; revision = newRevision; receivedSnapshot = true;
            for (byte i = 0; i < profiles.Length; i++)
            {
                profiles[i] = incoming[i];
                if (incoming[i] != null) session.UpdatePlayerName(i, incoming[i].Name);
            }
        }
    }
}

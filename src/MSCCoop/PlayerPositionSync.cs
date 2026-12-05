using System;
using System.Collections.Generic;
using System.IO;
using MSCCoop.Net;
using MSCLoader;
using UnityEngine;

namespace MSCCoop;

// Guest positions are restored alongside the exact completed world snapshot; the
// host keeps the native save's spawn instead of a potentially displaced fallback. LAN
// identities are random local profiles, bound to authenticated session slots;
// neither a transient transport id nor a display name is a persistence key.
sealed class PlayerPositionSync
{
    const MessageType RestoreType = (MessageType)101, ProfileType = (MessageType)102;
    readonly PlayerSync players;
    readonly GameFlow flow;
    readonly PlayerLocationStore store;
    readonly string profile;
    readonly string[] identities = new string[Protocol.MaxPlayers];
    readonly bool[] restored = new bool[Protocol.MaxPlayers];
    readonly Dictionary<string, PlayerLocationStore.Location> locations = new();
    readonly Dictionary<string, PlayerLocationStore.Location> staged = new();
    Session session;
    bool steam, ready, restoreQueued;
    int restoreAfterFrame;
    PlayerPositionWire.Restore queued;
    uint sequence, received;
    double nextProfile;
    public Action ExitTransport { get; set; }
    public Func<bool> IsLocallyDead { get; set; }
    public event Action<byte> IdentityReady;
    public string WorldKey => flow.WorldKey;
    public string IdentityForSlot(byte slot) => slot < identities.Length ? identities[slot] : null;
    public string DebugStatus => "Позиции: мир=" + (WorldKey ?? "—") + "; профилей=" + locations.Count + "; восстановлено=" + Restores + "; отказов=" + Rejected;
    public int Restores { get; private set; }
    public int Rejected { get; private set; }
    public PlayerPositionSync(PlayerSync playerSync, GameFlow gameFlow, string dataDir)
    {
        players = playerSync; flow = gameFlow;
        store = new PlayerLocationStore(Path.Combine(dataDir, "player-positions"));
        profile = PlayerLocationStore.LocalProfile(dataDir);
        flow.WorldStarting += OnWorldStarting;
        flow.BeforeHostSave += CaptureForSave;
        flow.HostSaveCompleted += SaveCompleted;
    }
    public void Attach(Session value, bool steamIdentity)
    {
        Detach(); session = value; steam = steamIdentity;
        if (session == null) return;
        session.MessageReceived += OnMessage; session.PlayerJoined += OnJoined; session.PlayerLeft += OnLeft;
        UpdateIdentities();
    }
    public void Detach()
    {
        if (session != null) { session.MessageReceived -= OnMessage; session.PlayerJoined -= OnJoined; session.PlayerLeft -= OnLeft; }
        session = null; ready = restoreQueued = false; nextProfile = 0; sequence = received = 0;
        Array.Clear(identities, 0, identities.Length); Array.Clear(restored, 0, restored.Length); locations.Clear();
        // Staged metadata survives a normal save -> menu teardown until Flow
        // observes the completed native file. An ordinary disconnect never stages it.
    }
    public void OnLevelLoaded()
    {
        ready = restoreQueued = false; Array.Clear(restored, 0, restored.Length); received = 0;
    }
    public void OnGameReady() { ready = true; OnWorldStarting(WorldKey); }
    void OnWorldStarting(string world)
    {
        Array.Clear(restored, 0, restored.Length); locations.Clear(); restoreQueued = false; received = 0;
        if (session == null || !session.IsHost || !PlayerLocationStore.ValidKey(world)) return;
        try { foreach (var pair in store.Load(world)) locations[pair.Key] = pair.Value; }
        catch (Exception e) { Rejected++; ModConsole.Warning("Кооператив: позиции этого сохранения пропущены: " + e.Message); }
    }
    void SetIdentity(byte slot, string identity)
    {
        if (slot >= identities.Length || !PlayerLocationStore.ValidIdentity(identity) || identities[slot] == identity) return;
        identities[slot] = identity; IdentityReady?.Invoke(slot);
    }
    void UpdateIdentities()
    {
        if (session == null || session.State != SessionState.Connected) return;
        if (steam)
        {
            foreach (var player in session.Players) if (player != null) SetIdentity(player.Slot, "steam:" + player.Id.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }
        else if (session.IsHost) SetIdentity(session.LocalSlot, "lan:" + profile);
        else if (identities[session.LocalSlot] == null && session.Now >= nextProfile && session.HostConnection != null && session.HostConnection.Established)
        {
            nextProfile = session.Now + 1;
            PlayerPositionWire.WriteProfile(session.BeginMessage(ProfileType), false, true, profile);
            session.Send(session.HostConnection, Channel.Control);
        }
    }
    void OnJoined(PlayerInfo player) { if (steam) SetIdentity(player.Slot, "steam:" + player.Id.ToString(System.Globalization.CultureInfo.InvariantCulture)); }
    void OnLeft(PlayerInfo player) { identities[player.Slot] = null; restored[player.Slot] = false; }
    public void Update()
    {
        if (session == null || session.State != SessionState.Connected) return;
        UpdateIdentities();
        if (!ready || !PlayerLocationStore.ValidKey(WorldKey)) return;
        if (restoreQueued && Time.frameCount >= restoreAfterFrame)
        {
            restoreQueued = false;
            if (IsLocallyDead == null || !IsLocallyDead())
            {
                var location = queued.Location;
                if (SafeFeet(new Vector3(location.X, location.Y, location.Z), out var feet) && players.RestoreOnFoot(feet, location.Yaw)) Restores++;
                else { Rejected++; ModConsole.Warning("Кооператив: сохранённая позиция небезопасна; оставлена штатная точка появления."); }
            }
        }
        if (!session.IsHost || !flow.AllPlayersReady) return;
        foreach (var player in session.Players)
        {
            if (player == null || restored[player.Slot] || identities[player.Slot] == null) continue;
            restored[player.Slot] = true;
            // Native Continue already places the host at the saved toilet. A nearby
            // sidecar fallback can be across a wall and must not overwrite that spawn.
            if (player.Slot == session.LocalSlot) continue;
            if (!locations.TryGetValue(identities[player.Slot], out var location)) continue;
            var message = new PlayerPositionWire.Restore { Sequence = ++sequence, Slot = player.Slot, World = WorldKey, Location = location };
            foreach (var connection in session.Connections) if (connection.Established && connection.Slot == player.Slot)
            { PlayerPositionWire.WriteRestore(session.BeginMessage(RestoreType), message); if (!session.Send(connection, Channel.Control)) restored[player.Slot] = false; break; }
        }
    }
    void QueueRestore(PlayerPositionWire.Restore message)
    {
        ExitTransport?.Invoke(); queued = message; restoreQueued = true; restoreAfterFrame = Time.frameCount + 2;
    }
    public void CaptureForSave()
    {
        if (session == null || !session.IsHost || !ready || !PlayerLocationStore.ValidKey(WorldKey)) return;
        staged.Clear(); foreach (var pair in locations) staged[pair.Key] = pair.Value;
        foreach (var player in session.Players)
        {
            if (player == null || identities[player.Slot] == null || player.Slot == session.LocalSlot && IsLocallyDead != null && IsLocallyDead()) continue;
            if (!players.TryGetWorldPose(player.Slot, out var position, out var yaw, out var inVehicle)) continue;
            // Every actor needs nearby fallback, including an on-foot player close to a vehicle.
            if (!PlayerPositionFallback.TryFind(new PlayerPositionFallback.Point(position.x, position.y, position.z), ProbeSaveGround, out var safe))
            {
                ModConsole.Warning("Кооператив: для игрока «" + player.Name + "» не найдена безопасная точка в радиусе 3,5 м; " +
                    (staged.ContainsKey(identities[player.Slot]) ? "оставлена предыдущая сохранённая позиция." : "при следующем входе будет штатная точка появления."));
                continue;
            }
            var feet = new Vector3(safe.X, safe.Y, safe.Z);
            var location = new PlayerLocationStore.Location { Identity = identities[player.Slot], X = feet.x, Y = feet.y, Z = feet.z, Yaw = yaw };
            if (PlayerLocationStore.Valid(location) && (staged.ContainsKey(location.Identity) || staged.Count < PlayerLocationStore.MaxPlayers)) staged[location.Identity] = location;
        }
    }
    void SaveCompleted(string world)
    {
        if (staged.Count == 0 || !PlayerLocationStore.ValidKey(world)) return;
        try { store.Save(world, staged.Values); ModConsole.Print("Кооператив: позиции игроков сохранены отдельно от мира."); }
        catch (Exception e) { Rejected++; ModConsole.Warning("Кооператив: не удалось сохранить позиции игроков: " + e.Message); }
        staged.Clear();
    }
    static bool ProbeSaveGround(PlayerPositionFallback.Point candidate, out PlayerPositionFallback.Point safe)
    {
        bool found = SafeFeet(new Vector3(candidate.X, candidate.Y, candidate.Z), out var feet);
        safe = new PlayerPositionFallback.Point(feet.x, feet.y, feet.z); return found;
    }
    static bool SafeFeet(Vector3 candidate, out Vector3 feet)
    {
        feet = candidate;
        if (float.IsNaN(candidate.x) || float.IsNaN(candidate.y) || float.IsNaN(candidate.z) ||
            Mathf.Abs(candidate.x) > 5000 || Mathf.Abs(candidate.z) > 5000 || candidate.y < -100 || candidate.y > 1000) return false;
        float highest = float.NegativeInfinity;
        foreach (var hit in Physics.RaycastAll(candidate + Vector3.up * .8f, Vector3.down, 12))
        {
            var collider = hit.collider; if (collider == null || collider.isTrigger) continue;
            var root = collider.transform.root;
            if (root.name == "PLAYER" || root.name == "BOAT" || root.GetComponent<CarDynamics>() != null || collider.GetComponentInParent<Rigidbody>() != null) continue;
            if (hit.normal.y < .5f || hit.point.y <= -4.3f || hit.point.y > candidate.y + .5f) continue;
            if (hit.point.y > highest) highest = hit.point.y;
        }
        if (float.IsNegativeInfinity(highest)) return false;
        feet.y = highest + .08f;
        foreach (float height in new[] { .35f, .95f, 1.65f })
            foreach (var collider in Physics.OverlapSphere(feet + Vector3.up * height, .26f))
                if (collider != null && !collider.isTrigger && collider.transform.root.name != "PLAYER") return false;
        return true;
    }
    void OnMessage(Connection from, MessageType type, BitReader reader)
    {
        if (session == null || from == null || !from.Established) return;
        if (type == ProfileType)
        {
            if (steam || !PlayerPositionWire.ReadProfile(reader, out var ack, out var accepted, out var incoming)) { Rejected++; return; }
            if (session.IsHost)
            {
                if (ack || from.Slot == session.LocalSlot || from.Slot >= Protocol.MaxPlayers) { Rejected++; return; }
                string identity = "lan:" + incoming; bool unique = true;
                for (byte slot = 0; slot < identities.Length; slot++) if (slot != from.Slot && identities[slot] == identity) unique = false;
                // A slot cannot switch identity within a connection.
                if (identities[from.Slot] != null && identities[from.Slot] != identity) unique = false;
                if (unique) SetIdentity(from.Slot, identity); else Rejected++;
                PlayerPositionWire.WriteProfile(session.BeginMessage(ProfileType), true, unique, incoming); session.Send(from, Channel.Control);
            }
            else
            {
                if (from != session.HostConnection || !ack || incoming != profile) { Rejected++; return; }
                if (accepted) SetIdentity(session.LocalSlot, "lan:" + profile);
                else { ModConsole.Error("Кооператив: этот профиль IP уже используется другим подключённым игроком. Используйте отдельную установку профиля."); session.Leave(); }
            }
            return;
        }
        if (type != RestoreType) return;
        if (session.IsHost || from != session.HostConnection || !ready || !PlayerPositionWire.ReadRestore(reader, identities[session.LocalSlot], WorldKey, session.LocalSlot, out var restore) || restore.Sequence <= received)
        { Rejected++; return; }
        received = restore.Sequence; QueueRestore(restore);
    }
    public void Dump(TextWriter writer)
    {
        writer.WriteLine("world\t" + WorldKey + "\tready\t" + ready + "\tqueued\t" + restoreQueued + "\trestores\t" + Restores + "\trejected\t" + Rejected);
        for (byte slot = 0; slot < identities.Length; slot++) writer.WriteLine("slot\t" + slot + "\tidentity\t" + identities[slot] + "\trestored\t" + restored[slot]);
    }
}

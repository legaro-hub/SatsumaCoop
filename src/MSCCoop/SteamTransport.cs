using System;
using System.Collections.Generic;
using MSCCoop.Net;
using Steamworks;

namespace MSCCoop;

sealed class SteamTransport : ITransport
{
    const int ChannelCount = 3;
    const int MaxPacketsPerReceive = 64;
    const double CloseDelay = 1;
    const int EpochCloseBudget = 32, EpochPacketBudget = 64;
    const uint EpochByteBudget = 1024 * 1024, MaxSteamPacketBytes = 1024 * 1024;
    const int MaxPendingRequests = 16;
    const double RequestLifetime = 5, RequestCheckInterval = .1;

    readonly Func<ulong, bool> isAllowed;
    readonly Func<ulong> currentLobby;
    sealed class PendingRequest { public ulong Lobby; public double Expires, NextCheck; }
    readonly Dictionary<ulong, PendingRequest> requests = new();
    ulong observedLobby;
    int acceptedRequests, expiredRequests, drainedPackets, deferredFailures;
    bool admissionBlocked;
    int drainChannel;
    byte[] epochDiscard;
    readonly HashSet<ulong> epochClosing = new();
    internal bool AdmissionReady => !disposed && RefreshLobby() != 0 && !admissionBlocked;
    public string LastError { get; private set; } = "";
    public string DebugStatus => "Steam P2P: лобби=" + observedLobby + "; ожидают допуска=" + requests.Count + "; приняты=" + acceptedRequests + "; истекли=" + expiredRequests + "; очистка=" + admissionBlocked + "; отброшено старых=" + drainedPackets + "; отложено ошибок=" + deferredFailures + (LastError.Length == 0 ? "" : "; " + LastError);
    readonly Callback<P2PSessionRequest_t> sessionRequest;
    readonly Callback<P2PSessionConnectFail_t> connectFail;
    readonly byte[] discard = new byte[Protocol.MaxReliableBytes];
    readonly Dictionary<ulong, double> pendingClose = new();
    readonly HashSet<ulong> peers = new();
    int nextChannel;
    double now;
    bool disposed;

    public SteamTransport(Func<ulong, bool> isAllowed, Func<ulong> currentLobby = null)
    {
        this.isAllowed = isAllowed ?? throw new ArgumentNullException(nameof(isAllowed));
        this.currentLobby = currentLobby ?? (() => 1UL);
        LocalId = SteamUser.GetSteamID().m_SteamID;
        sessionRequest = Callback<P2PSessionRequest_t>.Create(r =>
        {
            var peer = r.m_steamIDRemote.m_SteamID;
            if (disposed || peer == 0 || peer == LocalId) return;
            ulong lobby = RefreshLobby();
            if (lobby == 0) return;
            if (!admissionBlocked && this.isAllowed(peer) && Accept(peer)) return;
            // Lobby membership can reach this machine after Steam's P2P request.
            // Retain only the request, never authorize it on a timer alone.
            if (!requests.ContainsKey(peer) && requests.Count < MaxPendingRequests)
                requests.Add(peer, new PendingRequest { Lobby = lobby, Expires = now + RequestLifetime, NextCheck = now + RequestCheckInterval });
        });
        connectFail = Callback<P2PSessionConnectFail_t>.Create(r =>
        {
            var peer = r.m_steamIDRemote.m_SteamID;
            if (!disposed && RefreshLobby() != 0 && !admissionBlocked && peers.Contains(peer) && this.isAllowed(peer))
            {
                LastError = DescribeFailure(r.m_eP2PSessionError);
                // The callback contains only a Steam ID, not a lobby/connection
                // generation. A fresh channel can already be opening or active.
                // Trust a current SDK error; an error-free current state leaves
                // the decision to ordinary Session handshake/activity timeouts.
                if (SteamNetworking.GetP2PSessionState(new CSteamID(peer), out var state) && state.m_eP2PSessionError == 0)
                { deferredFailures++; return; }
                PeerLost?.Invoke(peer);
            }
        });
    }

    ulong RefreshLobby()
    {
        ulong lobby = currentLobby();
        if (lobby != observedLobby)
        {
            // Retire old endpoints before admitting traffic for this lobby.
            // New Send/Accept must not cancel an old generation's delayed Close.
            foreach (var peer in peers) epochClosing.Add(peer);
            foreach (var peer in pendingClose.Keys) epochClosing.Add(peer);
            foreach (var peer in requests.Keys) epochClosing.Add(peer);
            peers.Clear(); pendingClose.Clear(); requests.Clear();
            observedLobby = lobby; admissionBlocked = true; drainChannel = 0; nextChannel = 0;
            if (lobby != 0) LastError = "";
        }
        return lobby;
    }
    bool Accept(ulong peer)
    {
        if (admissionBlocked || !SteamNetworking.AcceptP2PSessionWithUser(new CSteamID(peer))) return false;
        pendingClose.Remove(peer); requests.Remove(peer); peers.Add(peer); acceptedRequests++; return true;
    }
    internal static string DescribeFailure(byte reason) => reason switch
    {
        1 => "Steam: у напарника не запущена эта игра (код 1).",
        2 => "Steam: не подтверждено право на запуск игры (код 2).",
        3 => "Steam: напарник не подключён к Steam (код 3).",
        4 => "Steam: напарник не ответил на запрос сетевого канала (код 4).",
        _ => "Steam: ошибка сетевого канала (код " + reason + ").",
    };
    public ulong LocalId { get; }
    public event Action<ulong> PeerLost;

    public bool Send(ulong peer, Channel channel, byte[] data, int length)
    {
        if (disposed || RefreshLobby() == 0 || admissionBlocked || peer == 0 || peer == LocalId || !isAllowed(peer) || data == null ||
            length <= 0 || length > data.Length || length > (channel == Channel.State ? Protocol.MaxUnreliableBytes : Protocol.MaxReliableBytes) || (int)channel < 0 || (int)channel >= ChannelCount)
            return false;
        pendingClose.Remove(peer);
        peers.Add(peer);
        var type = channel == Channel.State ? EP2PSend.k_EP2PSendUnreliable : EP2PSend.k_EP2PSendReliable;
        return SteamNetworking.SendP2PPacket(new CSteamID(peer), data, (uint)length, type, (int)channel);
    }

    public bool Receive(byte[] buffer, out ulong peer, out Channel channel, out int length)
    {
        peer = 0;
        channel = 0;
        length = 0;
        if (disposed || RefreshLobby() == 0 || admissionBlocked || buffer == null || buffer.Length == 0) return false;
        int examined = 0;
        int start = nextChannel;
        for (var n = 0; n < ChannelCount; n++)
        {
            var ch = (start + n) % ChannelCount;
            while (SteamNetworking.IsP2PPacketAvailable(out var size, ch))
            {
                var target = size <= buffer.Length ? buffer : discard;
                if (!SteamNetworking.ReadP2PPacket(target, (uint)target.Length, out size, out var remote, ch))
                    break;
                nextChannel = (ch + 1) % ChannelCount;
                // Steam can keep an already accepted P2P session open after a lobby member leaves.
                // Such packets must not refresh Session.LastReceived and keep the old player alive.
                if (target != discard && size <= buffer.Length && remote.m_SteamID != LocalId && isAllowed(remote.m_SteamID))
                {
                    peer = remote.m_SteamID;
                    peers.Add(peer);
                    channel = (Channel)ch;
                    length = (int)size;
                    return true;
                }
                if (++examined >= MaxPacketsPerReceive) return false;
            }
        }
        return false;
    }

    // Closing immediately would discard a Disconnect message still queued for that peer.
    public void Close(ulong peer)
    {
        if (!disposed && peer != 0 && peer != LocalId)
        { requests.Remove(peer); pendingClose[peer] = now + CloseDelay; }
    }

    public void Update(double time)
    {
        if (disposed) return;
        now = time;
        ulong lobby = RefreshLobby();
        if (admissionBlocked && !DrainPreviousEpoch()) return;
        if (requests.Count != 0)
        {
            var removed = new List<ulong>();
            foreach (var pair in requests)
            {
                var pending = pair.Value;
                if (lobby == 0 || pending.Lobby != lobby || now >= pending.Expires)
                { removed.Add(pair.Key); expiredRequests++; continue; }
                if (now < pending.NextCheck) continue;
                pending.NextCheck = now + RequestCheckInterval;
                if (isAllowed(pair.Key) && SteamNetworking.AcceptP2PSessionWithUser(new CSteamID(pair.Key)))
                { pendingClose.Remove(pair.Key); peers.Add(pair.Key); acceptedRequests++; removed.Add(pair.Key); }
            }
            foreach (var peer in removed) requests.Remove(peer);
        }
        if (pendingClose.Count == 0) return;
        var expired = new List<ulong>();
        foreach (var pair in pendingClose)
            if (pair.Value <= now) expired.Add(pair.Key);
        foreach (var peer in expired)
        {
            SteamNetworking.CloseP2PSessionWithUser(new CSteamID(peer));
            pendingClose.Remove(peer);
            peers.Remove(peer);
        }
    }

    bool DrainPreviousEpoch()
    {
        // Bounded endpoint teardown. Keep the barrier until every tracked old
        // endpoint has been closed, including across another rapid lobby change.
        if (epochClosing.Count != 0)
        {
            var batch = new List<ulong>();
            foreach (var peer in epochClosing) { batch.Add(peer); if (batch.Count == EpochCloseBudget) break; }
            foreach (var peer in batch)
            {
                SteamNetworking.CloseP2PSessionWithUser(new CSteamID(peer));
                epochClosing.Remove(peer);
            }
            if (epochClosing.Count != 0) return false;
        }
        int packets = 0, emptyChannels = 0;
        uint bytes = 0;
        while (emptyChannels < ChannelCount)
        {
            if (!SteamNetworking.IsP2PPacketAvailable(out var size, drainChannel))
            { emptyChannels++; drainChannel = (drainChannel + 1) % ChannelCount; continue; }
            if (size > MaxSteamPacketBytes)
            { LastError = "Steam: размер пакета при очистке превышает допустимый предел."; return false; }
            if (packets == EpochPacketBudget || size > EpochByteBudget - bytes) return false;
            var target = discard;
            if (size > target.Length)
            {
                if (epochDiscard == null || epochDiscard.Length < size) epochDiscard = new byte[(int)size];
                target = epochDiscard;
            }
            if (!SteamNetworking.ReadP2PPacket(target, size, out var read, out var remote, drainChannel))
            { LastError = "Steam: не удалось очистить очередь предыдущего лобби."; return false; }
            drainedPackets++; packets++; bytes += read; emptyChannels = 0;
            drainChannel = (drainChannel + 1) % ChannelCount;
        }
        // A complete empty pass over all SDK channels is mandatory. A budget
        // exit never sets this flag or admits a handshake/message prematurely.
        admissionBlocked = false;
        return true;
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        sessionRequest.Dispose();
        connectFail.Dispose();
        foreach (var peer in peers)
        {
            // During application shutdown the game's own Steam manager may have shut the API down first.
            try { SteamNetworking.CloseP2PSessionWithUser(new CSteamID(peer)); }
            catch (InvalidOperationException) { }
        }
        foreach (var peer in epochClosing)
        { try { SteamNetworking.CloseP2PSessionWithUser(new CSteamID(peer)); } catch (InvalidOperationException) { } }
        epochClosing.Clear(); epochDiscard = null;
        peers.Clear();
        pendingClose.Clear();
        requests.Clear();
    }
}

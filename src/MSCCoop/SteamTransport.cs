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
    const int MaxPendingRequests = 16;
    const double RequestLifetime = 5, RequestCheckInterval = .1;

    readonly Func<ulong, bool> isAllowed;
    readonly Func<ulong> currentLobby;
    sealed class PendingRequest { public ulong Lobby; public double Expires, NextCheck; }
    readonly Dictionary<ulong, PendingRequest> requests = new();
    ulong observedLobby;
    int acceptedRequests, expiredRequests;
    public string LastError { get; private set; } = "";
    public string DebugStatus => "Steam P2P: лобби=" + observedLobby + "; ожидают допуска=" + requests.Count + "; приняты=" + acceptedRequests + "; истекли=" + expiredRequests + (LastError.Length == 0 ? "" : "; " + LastError);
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
            if (this.isAllowed(peer) && Accept(peer)) return;
            // Lobby membership can reach this machine after Steam's P2P request.
            // Retain only the request, never authorize it on a timer alone.
            if (!requests.ContainsKey(peer) && requests.Count < MaxPendingRequests)
                requests.Add(peer, new PendingRequest { Lobby = lobby, Expires = now + RequestLifetime, NextCheck = now + RequestCheckInterval });
        });
        connectFail = Callback<P2PSessionConnectFail_t>.Create(r =>
        {
            var peer = r.m_steamIDRemote.m_SteamID;
            if (!disposed && RefreshLobby() != 0 && peers.Contains(peer) && this.isAllowed(peer))
            { LastError = DescribeFailure(r.m_eP2PSessionError); PeerLost?.Invoke(peer); }
        });
    }

    ulong RefreshLobby()
    {
        ulong lobby = currentLobby();
        if (lobby != observedLobby)
        {
            observedLobby = lobby; requests.Clear();
            if (lobby != 0) LastError = "";
        }
        return lobby;
    }
    bool Accept(ulong peer)
    {
        if (!SteamNetworking.AcceptP2PSessionWithUser(new CSteamID(peer))) return false;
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
        if (disposed || RefreshLobby() == 0 || peer == 0 || peer == LocalId || !isAllowed(peer) || data == null ||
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
        if (disposed || RefreshLobby() == 0 || buffer == null || buffer.Length == 0) return false;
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
        peers.Clear();
        pendingClose.Clear();
        requests.Clear();
    }
}

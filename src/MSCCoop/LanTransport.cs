using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Threading;
using MSCCoop.Net;

namespace MSCCoop;

// Three-player host-star IPv4 transport. TCP frames are [u16 length][u8 channel][payload].
// Client identity is [u64 id][u16 local UDP port]. The host replies with a private
// random UDP cookie over TCP. UDP [id|cookie|channel|payload] is State-only; its
// endpoint is learned through NAT only with the cookie and the TCP peer's IP.
// This protocol has no authentication/encryption: use only with a trusted peer.
sealed class LanTransport : ITransport, IDisconnectTransport
{
    public const int DefaultPort = 27250;
    public const ulong HostId = 1;
    const byte IdentChannel = 255;
    const int TcpHeader = 3, UdpHeader = 17;
    const int InboxSize = 4 * Protocol.MaxReliableBytes;
    const int MaxPeers = Protocol.MaxRemotePlayers, MaxQueuedBytes = 8 * 1024 * 1024, MaxQueuedFrames = 1024;
    const int FlushBudget = 64 * 1024;
    const double IdentityTimeout = 5;
    const int GracefulCloseMilliseconds = 1000, MaxGracefulCloses = 8;
    const int GracefulReadBudget = MaxQueuedBytes + InboxSize;
    static int gracefulCloses;
    // The game's legacy crypto provider does not expose IDisposable. Keep one
    // process-lifetime instance rather than allocating a native provider per join.
    static readonly RNGCryptoServiceProvider cookieRandom = new();

    sealed class PendingSend { public byte[] Data; public int Offset; }
    sealed class Peer
    {
        public ulong Id;
        public Socket Tcp;
        public EndPoint Udp;
        public IPAddress RemoteAddress;
        public ulong Cookie;
        public double AcceptedAt;
        public readonly byte[] Inbox = new byte[InboxSize];
        public int InboxCount;
        public readonly Queue<PendingSend> Outbox = new();
        public int QueuedBytes;
        public bool WriteFailed, TerminalQueued;
        public int CloseStarted;
    }
    readonly bool isHost;
    readonly Socket udp, listener;
    readonly List<Peer> peers = new();
    readonly byte[] frame = new byte[Protocol.MaxReliableBytes + UdpHeader];
    EndPoint hostUdp;
    IAsyncResult pendingConnect;
    Socket connecting;
    EndPoint receiveFrom = new IPEndPoint(IPAddress.Any, 0);
    bool disposed;

    LanTransport(ulong localId, bool isHost)
    {
        LocalId = localId; this.isHost = isHost;
        udp = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        udp.Blocking = false;
        try { udp.IOControl(-1744830452, new byte[] { 0 }, null); }
        catch (SocketException) { }
        catch (NotSupportedException) { }
        if (isHost) listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
    }
    public ulong LocalId { get; }
    public event Action<ulong> PeerLost;
    internal int BoundPort => ((IPEndPoint)udp.LocalEndPoint).Port;
    internal int PeerCount => peers.Count;
    internal int PendingBytes
    {
        get { int total = 0; foreach (var p in peers) total += p.QueuedBytes; return total; }
    }
    public static LanTransport Listen(int port)
    {
        if (port < 0 || port > 65535) throw new ArgumentOutOfRangeException(nameof(port));
        var t = new LanTransport(HostId, true);
        try
        {
            t.listener.Bind(new IPEndPoint(IPAddress.Any, port)); t.listener.Listen(4); t.listener.Blocking = false;
            t.udp.Bind(new IPEndPoint(IPAddress.Any, ((IPEndPoint)t.listener.LocalEndPoint).Port));
            return t;
        }
        catch { t.Dispose(); throw; }
    }
    public static LanTransport Connect(IPAddress address, int port)
    {
        if (address == null || address.AddressFamily != AddressFamily.InterNetwork)
            throw new ArgumentException("Требуется IPv4-адрес.", nameof(address));
        if (port <= 0 || port > 65535) throw new ArgumentOutOfRangeException(nameof(port));
        ulong id;
        do { id = NewCookie(); } while (id == HostId);
        var t = new LanTransport(id, false);
        try
        {
            t.udp.Bind(new IPEndPoint(IPAddress.Any, 0)); t.hostUdp = new IPEndPoint(address, port);
            t.connecting = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            t.pendingConnect = t.connecting.BeginConnect(new IPEndPoint(address, port), null, null);
            return t;
        }
        catch { t.Dispose(); throw; }
    }
    public bool Send(ulong peerId, Channel channel, byte[] data, int length)
    {
        if (disposed || data == null || length <= 0 || length > data.Length) return false;
        if (channel == Channel.State)
        {
            if (length > Protocol.MaxUnreliableBytes) return false;
            var statePeer = Find(peerId);
            var target = isHost ? statePeer?.Udp : (peerId == HostId ? hostUdp : null);
            if (target == null || statePeer == null || statePeer.Cookie == 0 || statePeer.WriteFailed || statePeer.TerminalQueued) return false;
            WriteULong(frame, 0, LocalId); WriteULong(frame, 8, statePeer.Cookie); frame[16] = (byte)Channel.State;
            Buffer.BlockCopy(data, 0, frame, UdpHeader, length);
            try { return udp.SendTo(frame, length + UdpHeader, SocketFlags.None, target) == length + UdpHeader; }
            catch (SocketException) { return false; }
            catch (ObjectDisposedException) { return false; }
        }
        if (channel != Channel.Control && channel != Channel.Bulk) return false;
        var peer = Find(peerId);
        return peer != null && SendFrame(peer, (byte)channel, data, length);
    }
    public bool SendDisconnect(ulong peerId, byte[] data, int length)
    {
        // Reserved final frame is only available to the exact Session Disconnect.
        if (disposed || data == null || length != 4 || data.Length < length ||
            data[0] != (byte)(Protocol.Magic & 255) || data[1] != (byte)(Protocol.Magic >> 8) ||
            data[2] != Protocol.Version || data[3] != (byte)MessageType.Disconnect) return false;
        var peer = Find(peerId);
        if (peer == null || peer.WriteFailed || peer.TerminalQueued) return false;
        // The socket may already contain the prefix of this ONE frame. Keep its
        // full byte array and exact offset; discarding that suffix would corrupt
        // the stream before Disconnect. All remaining frames are not yet begun.
        PendingSend partial = peer.Outbox.Count == 0 ? null : peer.Outbox.Peek();
        if (partial != null && partial.Offset == 0) partial = null;
        peer.Outbox.Clear(); peer.QueuedBytes = 0;
        if (partial != null)
        {
            peer.Outbox.Enqueue(partial);
            peer.QueuedBytes = partial.Data.Length - partial.Offset;
        }
        var copy = new byte[length + TcpHeader];
        copy[0] = (byte)length; copy[1] = (byte)(length >> 8); copy[2] = (byte)Channel.Control;
        Buffer.BlockCopy(data, 0, copy, TcpHeader, length);
        peer.Outbox.Enqueue(new PendingSend { Data = copy }); peer.QueuedBytes += copy.Length;
        peer.TerminalQueued = true;
        // Session immediately calls Close. Its existing bounded owner completes
        // partial + final frame, ShutdownSend, drains unread input, then closes.
        if (Flush(peer, FlushBudget)) return true;
        FailWrite(peer); return false;
    }

    public bool Receive(byte[] buffer, out ulong peer, out Channel channel, out int length)
    {
        peer = 0; channel = 0; length = 0;
        if (disposed || buffer == null) return false;
        for (int attempt = 0; attempt < 16 && udp.Available > 0; attempt++)
        {
            int size;
            try { size = udp.ReceiveFrom(frame, ref receiveFrom); }
            catch (SocketException e) { if (WouldBlock(e)) break; else continue; }
            if (size < UdpHeader || size - UdpHeader > Protocol.MaxUnreliableBytes
                || size - UdpHeader > buffer.Length || frame[16] != (byte)Channel.State) continue;
            var sender = ReadULong(frame, 0);
            var p = isHost ? Find(sender) : (sender == HostId ? Find(HostId) : null);
            if (p == null || p.Cookie == 0 || ReadULong(frame, 8) != p.Cookie) continue;
            if (isHost)
            {
                var endpoint = receiveFrom as IPEndPoint;
                if (endpoint == null || !endpoint.Address.Equals(p.RemoteAddress)) continue;
                if (p.Udp == null) p.Udp = new IPEndPoint(endpoint.Address, endpoint.Port);
                if (!p.Udp.Equals(receiveFrom)) continue;
            }
            else if (!hostUdp.Equals(receiveFrom)) continue;
            if (size == UdpHeader) continue; // Authenticated UDP registration, no game message.
            Buffer.BlockCopy(frame, UdpHeader, buffer, 0, size - UdpHeader);
            peer = sender; channel = Channel.State; length = size - UdpHeader; return true;
        }
        for (var i = peers.Count - 1; i >= 0; i--)
        {
            if (i >= peers.Count) continue;
            var p = peers[i];
            bool pumped = false;
            bool malformed; byte ch; int count;
            while (true)
            {
                // A previous Receive may have buffered several complete frames.
                // Deliver those before observing FIN; otherwise a queued native
                // Disconnect behind another frame is discarded as PeerLost.
                if (!PopFrame(p, buffer, out ch, out count, out malformed))
                {
                    if (malformed) { Lose(p); break; }
                    if (pumped) { if (p.WriteFailed) Lose(p); break; }
                    pumped = true;
                    if (!Pump(p)) { Lose(p); break; }
                    continue;
                }
                if (ch == IdentChannel)
                {
                    if (!isHost)
                    {
                        p.Cookie = ReadULong(buffer, 0);
                        if (p.Cookie == 0 || !RegisterUdp(p)) { Lose(p); break; }
                        continue;
                    }
                    ulong id = ReadULong(buffer, 0); int port = buffer[8] | buffer[9] << 8;
                    if (id == 0 || id == HostId || Find(id) != null || port == 0) { Lose(p); break; }
                    var remote = p.Tcp.RemoteEndPoint as IPEndPoint;
                    if (remote == null) { Lose(p); break; }
                    p.Id = id; p.RemoteAddress = remote.Address; p.Cookie = NewCookie();
                    var reply = new byte[8]; WriteULong(reply, 0, p.Cookie);
                    if (!SendFrame(p, IdentChannel, reply, reply.Length)) break;
                    continue;
                }
                if (p.Id == 0) { Lose(p); break; }
                peer = p.Id; channel = (Channel)ch; length = count; return true;
            }
        }
        return false;
    }
    public void Close(ulong peerId)
    {
        var p = Find(peerId); if (p == null) return;
        peers.Remove(p);
        // Detach ownership before queuing: the main thread will never touch this
        // socket again. Closing a TCP socket with unread peer data can reset the
        // connection and discard a Disconnect that Send already accepted.
        if (p.WriteFailed || Interlocked.Increment(ref gracefulCloses) > MaxGracefulCloses)
        {
            if (!p.WriteFailed) Interlocked.Decrement(ref gracefulCloses);
            p.Tcp.Close(); return;
        }
        p.CloseStarted = Environment.TickCount;
        if (!ThreadPool.QueueUserWorkItem(GracefulClose, p))
        { Interlocked.Decrement(ref gracefulCloses); p.Tcp.Close(); }
    }
    static void GracefulClose(object state)
    {
        var p = (Peer)state;
        bool shutdown = false;
        int remaining = GracefulReadBudget;
        try
        {
            while ((uint)(Environment.TickCount - p.CloseStarted) < GracefulCloseMilliseconds && remaining > 0)
            {
                if (!Flush(p, FlushBudget)) return;
                if (!shutdown && p.Outbox.Count == 0)
                { p.Tcp.Shutdown(SocketShutdown.Send); shutdown = true; }
                for (int reads = 0; reads < 8 && remaining > 0 && p.Tcp.Poll(0, SelectMode.SelectRead); reads++)
                {
                    int count = p.Tcp.Receive(p.Inbox, 0, Math.Min(p.Inbox.Length, remaining), SocketFlags.None);
                    if (count == 0) return;
                    remaining -= count;
                }
                Thread.Sleep(1);
            }
        }
        catch (SocketException) { }
        catch (ObjectDisposedException) { }
        finally
        {
            p.Outbox.Clear(); p.QueuedBytes = 0; p.Tcp.Close();
            Interlocked.Decrement(ref gracefulCloses);
        }
    }
    public void Update(double now)
    {
        if (disposed) return;
        if (isHost)
        {
            for (int accepted = 0; accepted < 4; accepted++)
            {
                if (!listener.Poll(0, SelectMode.SelectRead)) break;
                Socket socket;
                try { socket = listener.Accept(); }
                catch (SocketException e) { if (WouldBlock(e)) break; else return; }
                if (peers.Count >= MaxPeers) { socket.Close(); continue; }
                socket.NoDelay = true; socket.Blocking = false;
                peers.Add(new Peer { Tcp = socket, AcceptedAt = now, RemoteAddress = ((IPEndPoint)socket.RemoteEndPoint).Address });
            }
        }
        else if (pendingConnect != null && pendingConnect.IsCompleted)
        {
            try
            {
                connecting.EndConnect(pendingConnect); connecting.Blocking = false;
                var host = new Peer { Id = HostId, Tcp = connecting, Udp = hostUdp, AcceptedAt = now };
                peers.Add(host);
                var ident = new byte[10]; WriteULong(ident, 0, LocalId);
                ident[8] = (byte)BoundPort; ident[9] = (byte)(BoundPort >> 8);
                SendFrame(host, IdentChannel, ident, ident.Length);
            }
            catch (SocketException) { connecting.Close(); }
            pendingConnect = null; connecting = null;
        }
        for (int i = peers.Count - 1; i >= 0; i--)
        {
            if (i >= peers.Count) continue;
            var p = peers[i];
            if (p.Id == 0 && now - p.AcceptedAt > IdentityTimeout) { Lose(p); continue; }
            if (!p.WriteFailed && !Flush(p, FlushBudget)) FailWrite(p);
        }
    }
    public void Dispose()
    {
        if (disposed) return; disposed = true;
        foreach (var p in peers) p.Tcp.Close();
        peers.Clear(); connecting?.Close(); listener?.Close(); udp.Close();
    }
    bool SendFrame(Peer peer, byte channel, byte[] data, int length)
    {
        if (length <= 0 || length > Protocol.MaxReliableBytes || data == null || length > data.Length) return false;
        if (peer.WriteFailed || peer.TerminalQueued) return false;
        if (!Flush(peer, FlushBudget)) { FailWrite(peer); return false; }
        if (peer.Outbox.Count >= MaxQueuedFrames || length + TcpHeader > MaxQueuedBytes - peer.QueuedBytes) return false;
        var copy = new byte[length + TcpHeader];
        copy[0] = (byte)length; copy[1] = (byte)(length >> 8); copy[2] = channel;
        Buffer.BlockCopy(data, 0, copy, TcpHeader, length);
        peer.Outbox.Enqueue(new PendingSend { Data = copy }); peer.QueuedBytes += copy.Length;
        // Eager but nonblocking: SaveBegin must leave before a Unity level load blocks Update.
        if (Flush(peer, FlushBudget)) return true;
        FailWrite(peer); return false;
    }
    static void FailWrite(Peer peer)
    {
        // A failed send does not invalidate complete frames already received.
        // Keep the read side until Receive drains them and observes EOF/error.
        peer.WriteFailed = true; peer.Outbox.Clear(); peer.QueuedBytes = 0;
    }
    static bool Flush(Peer p, int budget)
    {
        try
        {
            for (int calls = 0; calls < 32 && budget > 0 && p.Outbox.Count > 0; calls++)
            {
                var pending = p.Outbox.Peek();
                int count = Math.Min(budget, pending.Data.Length - pending.Offset);
                int sent = p.Tcp.Send(pending.Data, pending.Offset, count, SocketFlags.None);
                if (sent == 0) return false;
                pending.Offset += sent; p.QueuedBytes -= sent; budget -= sent;
                if (pending.Offset == pending.Data.Length) p.Outbox.Dequeue();
            }
            return true;
        }
        catch (SocketException e) { return WouldBlock(e); }
        catch (ObjectDisposedException) { return false; }
    }
    static bool WouldBlock(SocketException e) => e.SocketErrorCode == SocketError.WouldBlock
        || e.SocketErrorCode == SocketError.IOPending || e.SocketErrorCode == SocketError.NoBufferSpaceAvailable;
    static bool Pump(Peer p)
    {
        try
        {
            int available = p.Tcp.Available;
            if (available == 0)
            {
                if (!p.Tcp.Poll(0, SelectMode.SelectRead)) return true;
                available = p.Tcp.Available; if (available == 0) return false;
            }
            // A full inbox contains at least one complete bounded frame. Let PopFrame
            // consume it before reading more; do not drop a valid large save burst.
            int space = InboxSize - p.InboxCount; if (space <= 0) return true;
            int received = p.Tcp.Receive(p.Inbox, p.InboxCount, Math.Min(available, space), SocketFlags.None);
            if (received == 0) return false;
            p.InboxCount += received; return true;
        }
        catch (SocketException e) { return WouldBlock(e); }
        catch (ObjectDisposedException) { return false; }
    }
    bool PopFrame(Peer p, byte[] buffer, out byte channel, out int length, out bool malformed)
    {
        channel = 0; length = 0; malformed = false;
        if (p.InboxCount < TcpHeader) return false;
        int size = p.Inbox[0] | p.Inbox[1] << 8; byte ch = p.Inbox[2];
        bool identity = ch == IdentChannel;
        if (size <= 0 || size > Protocol.MaxReliableBytes || size > buffer.Length
            || (identity ? (isHost ? (p.Id != 0 || size != 10) : (p.Id != HostId || p.Cookie != 0 || size != 8))
                : (ch != (byte)Channel.Control && ch != (byte)Channel.Bulk)))
        { malformed = true; return false; }
        if (p.InboxCount < TcpHeader + size) return false;
        channel = ch; length = size;
        Buffer.BlockCopy(p.Inbox, TcpHeader, buffer, 0, size);
        p.InboxCount -= TcpHeader + size;
        Buffer.BlockCopy(p.Inbox, TcpHeader + size, p.Inbox, 0, p.InboxCount); return true;
    }
    void Lose(Peer p)
    {
        if (!peers.Remove(p)) return;
        p.Tcp.Close(); if (p.Id != 0) PeerLost?.Invoke(p.Id);
    }
    Peer Find(ulong id) { foreach (var p in peers) if (p.Id == id) return p; return null; }
    bool RegisterUdp(Peer host)
    {
        WriteULong(frame, 0, LocalId); WriteULong(frame, 8, host.Cookie); frame[16] = (byte)Channel.State;
        try { return udp.SendTo(frame, UdpHeader, SocketFlags.None, hostUdp) == UdpHeader; }
        catch (SocketException e) { return WouldBlock(e); }
    }
    static ulong NewCookie()
    {
        var bytes = new byte[8];
        ulong value;
        do { cookieRandom.GetBytes(bytes); value = ReadULong(bytes, 0); } while (value == 0);
        return value;
    }
    static void WriteULong(byte[] b, int offset, ulong value)
    { for (var i = 0; i < 8; i++) b[offset + i] = (byte)(value >> (8 * i)); }
    static ulong ReadULong(byte[] b, int offset)
    { ulong value = 0; for (var i = 0; i < 8; i++) value |= (ulong)b[offset + i] << (8 * i); return value; }
}

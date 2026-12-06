using System;
using System.Collections.Generic;

namespace MSCCoop.Net;

public sealed class SimulatedTransport : ITransport, IDisconnectTransport, IDisposable
{
    struct Pending
    {
        public double Due;
        public ulong Peer;
        public Channel Channel;
        public byte[] Data;
        public int Length;
    }

    readonly ITransport inner;
    readonly Random random;
    readonly List<Pending> pending = new();
    readonly Stack<byte[]> pool = new();
    double now;
    double lastReliableDue;
    bool disposed;

    public SimulatedTransport(ITransport inner, int seed = 1)
    {
        this.inner = inner;
        random = new Random(seed);
        inner.PeerLost += OnPeerLost;
    }

    void OnPeerLost(ulong peer) { if (!disposed) PeerLost?.Invoke(peer); }

    // This wrapper owns its queue and event subscription, never the reusable
    // inner Steam transport. A later lobby creates a fresh wrapper.
    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        inner.PeerLost -= OnPeerLost;
        pending.Clear(); pool.Clear(); PeerLost = null;
    }

    public double Latency { get; set; }
    public double Jitter { get; set; }
    public double Loss { get; set; }
    public double Duplicate { get; set; }
    public bool Enabled => Latency > 0 || Jitter > 0 || Loss > 0 || Duplicate > 0;

    public ulong LocalId => inner.LocalId;
    public event Action<ulong> PeerLost;

    public bool Send(ulong peer, Channel channel, byte[] data, int length)
    {
        if (disposed) return false;
        if (!Enabled && pending.Count == 0)
            return inner.Send(peer, channel, data, length);

        if (channel == Channel.State)
        {
            if (random.NextDouble() < Loss)
                return true;
            Enqueue(now + Latency + random.NextDouble() * Jitter, peer, channel, data, length);
            if (random.NextDouble() < Duplicate)
                Enqueue(now + Latency + random.NextDouble() * Jitter, peer, channel, data, length);
            return true;
        }

        lastReliableDue = Math.Max(now + Latency, lastReliableDue);
        Enqueue(lastReliableDue, peer, channel, data, length);
        return true;
    }

    public bool SendDisconnect(ulong peer, byte[] data, int length)
    {
        if (disposed || data == null || length != 4 || data.Length < length ||
            data[0] != (byte)(Protocol.Magic & 255) || data[1] != (byte)(Protocol.Magic >> 8) ||
            data[2] != Protocol.Version || data[3] != (byte)MessageType.Disconnect) return false;
        CancelPending(peer);
        // Teardown must leave before Close even if simulated latency is enabled.
        // Steam/non-capable transports retain their ordinary reliable send policy.
        var terminal = inner as IDisconnectTransport;
        return terminal != null ? terminal.SendDisconnect(peer, data, length) : inner.Send(peer, Channel.Control, data, length);
    }

    void CancelPending(ulong peer)
    {
        int kept = 0;
        for (int i = 0; i < pending.Count; i++)
        {
            var value = pending[i];
            if (value.Peer == peer) pool.Push(value.Data);
            else pending[kept++] = value;
        }
        pending.RemoveRange(kept, pending.Count - kept);
    }

    public bool Receive(byte[] buffer, out ulong peer, out Channel channel, out int length)
    {
        if (!disposed) return inner.Receive(buffer, out peer, out channel, out length);
        peer = 0; channel = 0; length = 0; return false;
    }

    public void Close(ulong peer) { if (!disposed) { CancelPending(peer); inner.Close(peer); } }

    public void Update(double time)
    {
        if (disposed) return;
        now = time;
        var kept = 0;
        for (var i = 0; i < pending.Count; i++)
        {
            var p = pending[i];
            if (p.Due <= now)
            {
                inner.Send(p.Peer, p.Channel, p.Data, p.Length);
                pool.Push(p.Data);
            }
            else
            {
                pending[kept++] = p;
            }
        }
        pending.RemoveRange(kept, pending.Count - kept);
        inner.Update(time);
    }

    void Enqueue(double due, ulong peer, Channel channel, byte[] data, int length)
    {
        var copy = pool.Count > 0 ? pool.Pop() : new byte[Protocol.MaxReliableBytes];
        if (copy.Length < length)
            copy = new byte[length];
        System.Buffer.BlockCopy(data, 0, copy, 0, length);
        pending.Add(new Pending { Due = due, Peer = peer, Channel = channel, Data = copy, Length = length });
    }
}

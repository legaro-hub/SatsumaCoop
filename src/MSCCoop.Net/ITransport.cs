using System;

namespace MSCCoop.Net;

public interface ITransport
{
    ulong LocalId { get; }

    event Action<ulong> PeerLost;

    bool Send(ulong peer, Channel channel, byte[] data, int length);
    bool Receive(byte[] buffer, out ulong peer, out Channel channel, out int length);
    void Close(ulong peer);
    void Update(double now);
}

// Optional explicit-teardown path. It may discard whole reliable packets that
// have not started, but must preserve a partially transmitted stream frame.
// Acceptance is queue ownership, never proof that the remote peer received it.
public interface IDisconnectTransport
{
    bool SendDisconnect(ulong peer, byte[] data, int length);
}

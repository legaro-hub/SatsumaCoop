using System;
using System.IO;
using MSCCoop.Net;
using UnityEngine;

namespace MSCCoop;

// Authentication and world lifetime stay on the Unity side. The bounded core
// compares actual adapter state and confirms repairs only after reading it back.
sealed class WorldResync(IResyncSection doors)
{
    Session session;
    ResyncController controller;
    readonly Connection[] peers = new Connection[Protocol.MaxPlayers];
    bool ready;
    long rejected;
    bool Active => ready && session != null && session.State == SessionState.Connected &&
        Application.loadedLevelName == "GAME" && !session.HoldGameMessages;

    public void Attach(Session value)
    {
        Detach(); session = value;
        if (session != null) session.MessageReceived += Receive;
    }
    public void Detach()
    {
        if (session != null) session.MessageReceived -= Receive;
        OnLevelLoaded(); session = null;
    }
    public void OnLevelLoaded()
    {
        ready = false; controller = null; rejected = 0;
        Array.Clear(peers, 0, peers.Length);
    }
    public void OnGameReady() { ready = true; }
    void Create(uint epoch)
    {
        controller = new ResyncController(session.IsHost, session.LocalSlot, 0, epoch, Send);
        controller.Add(doors);
        Array.Clear(peers, 0, peers.Length);
        UpdatePeers();
    }
    bool Current(Connection peer) => peer != null && peer.Established && !peer.Loading &&
        session.Connections.Contains(peer) && peer.Slot < Protocol.MaxPlayers &&
        session.Players[peer.Slot] != null && session.Players[peer.Slot].Id == peer.Id;
    Connection Find(byte slot)
    {
        foreach (var peer in session.Connections)
            if (peer.Slot == slot && Current(peer)) return peer;
        return null;
    }
    void UpdatePeers()
    {
        for (byte slot = 0; slot < peers.Length; slot++)
        {
            if (slot == session.LocalSlot || !session.IsHost && slot != 0) continue;
            var peer = Find(slot);
            if (ReferenceEquals(peer, peers[slot])) continue;
            // A reused slot is a new peer, with no inherited repair permissions.
            if (peers[slot] != null) controller.SetPeer(slot, false);
            peers[slot] = peer;
            if (peer != null) controller.SetPeer(slot, true);
        }
    }
    bool Send(byte slot, ResyncPacket packet)
    {
        if (!Active || !session.IsHost && slot != 0) return false;
        var peer = Find(slot);
        if (peer == null) return false;
        ResyncMessages.Write(session.BeginMessage(ResyncMessages.Type), packet);
        return session.Send(peer, Channel.Control);
    }
    void Receive(Connection from, MessageType type, BitReader reader)
    {
        if (type != ResyncMessages.Type || !Active) return;
        if (!Current(from) || !session.IsHost && from != session.HostConnection ||
            !ResyncMessages.TryRead(reader, out var packet)) { rejected++; return; }
        if (controller == null)
        {
            // A guest learns the epoch only from its established host's digest.
            if (session.IsHost || packet.Kind != ResyncKind.Digest) { rejected++; return; }
            Create(packet.Epoch);
        }
        UpdatePeers();
        controller.Receive(from.Slot, packet, session.Now);
    }
    public void Update()
    {
        if (!Active) return;
        if (controller == null)
        {
            if (!session.IsHost) return;
            Create((uint)new System.Random().Next(1, int.MaxValue));
        }
        UpdatePeers(); controller.Tick(session.Now);
    }
    public bool Request() => Active && controller != null && controller.Request(0, session.Now);
    public string Status => controller == null ? "Сверка дверей: ожидаем готовности мира." :
        "Сверка дверей: проверок " + controller.Reads + ", подтверждено исправлений " + controller.Confirmed +
        ", ожидают " + controller.PendingSections + ", не удалось " + controller.Failed + ".";
    public void Dump(TextWriter writer)
    {
        writer.WriteLine(Status);
        if (controller == null) return;
        writer.WriteLine("epoch=" + controller.Epoch + " reads=" + controller.Reads + " rounds=" + controller.DigestRounds +
            " requested=" + controller.Requests + " accepted=" + controller.ApplyAccepted + " confirmed=" + controller.Confirmed +
            " failed=" + controller.Failed + " rejected=" + (rejected + controller.RejectedPackets) +
            " readFailures=" + controller.ReadFailures + " catalogMismatch=" + controller.CatalogMismatches +
            " queued=" + controller.QueuedPackets + " overflows=" + controller.QueueOverflows + " error=" + controller.LastError);
    }
}

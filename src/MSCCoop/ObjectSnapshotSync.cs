using System;
using MSCCoop.Net;
using MSCLoader;

namespace MSCCoop;

partial class ObjectSync
{
    const double SnapshotRetryInterval = .25;
    double nextSnapshotRetry, nextSnapshotWarning;

    void ResetSnapshotTransmission()
    {
        pendingSnapshots.Clear();
        nextSnapshotRetry = nextSnapshotWarning = 0;
    }

    bool CurrentSnapshotConnection(Connection to)
    {
        if (to == null || !to.Established || to.Slot >= Protocol.MaxPlayers ||
            session.Players[to.Slot] == null || session.Players[to.Slot].Id != to.Id) return false;
        foreach (var current in session.Connections) if (ReferenceEquals(current, to)) return true;
        return false;
    }

    void PruneSnapshotConnections()
    {
        for (int i = pendingSnapshots.Count - 1; i >= 0; i--)
            if (!CurrentSnapshotConnection(pendingSnapshots[i])) pendingSnapshots.RemoveAt(i);
    }

    void DeferSnapshot(Connection to)
    {
        PruneSnapshotConnections();
        if (CurrentSnapshotConnection(to) && !pendingSnapshots.Contains(to) && pendingSnapshots.Count < Protocol.MaxPlayers)
            pendingSnapshots.Add(to);
        nextSnapshotRetry = session.Now + SnapshotRetryInterval;
    }

    void FlushPendingSnapshots()
    {
        if (pendingSnapshots.Count == 0) return;
        PruneSnapshotConnections();
        if (!worldReady || pendingSnapshots.Count == 0 || session.Now < nextSnapshotRetry || AnyHingePreparing()) return;
        // Clear before sending: a still-blocked snapshot may enqueue its retry.
        var pending = pendingSnapshots.ToArray();
        pendingSnapshots.Clear();
        foreach (var connection in pending)
            if (CurrentSnapshotConnection(connection)) SendSnapshot(connection);
    }

    bool TryPrepareSnapshot(out ObjectAuthoritySeed[] seeds)
    {
        var objects = registry.Objects;
        seeds = new ObjectAuthoritySeed[objects.Count];
        for (int i = 0; i < objects.Count; i++)
        {
            var obj = objects[i];
            // Preserve raw fields for diagnostics instead of losing them to default.
            var seed = CaptureAuthoritySeedRaw(obj);
            seed.Owner = table.Get(obj.Id);
            if (seed.Id != obj.Id || !ObjectAuthorityMessages.ValidSeed(seed))
            {
                if (session.Now >= nextSnapshotWarning)
                {
                    nextSnapshotWarning = session.Now + 5;
                    ModConsole.Warning("Кооператив: снимок мира отложен: " + obj.Key + " id=" + obj.Id.ToString("x8") +
                        "; seedId=" + seed.Id.ToString("x8") + "; owner=" + seed.Owner.Owner + "/" + seed.Owner.Seq + "/" + seed.Owner.Held +
                        "; time=" + seed.Time + "; p=" + seed.Position.X + "," + seed.Position.Y + "," + seed.Position.Z +
                        "; q=" + seed.Rotation.X + "," + seed.Rotation.Y + "," + seed.Rotation.Z + "," + seed.Rotation.W +
                        "; v=" + seed.Velocity.X + "," + seed.Velocity.Y + "," + seed.Velocity.Z +
                        "; w=" + seed.AngularVelocity.X + "," + seed.AngularVelocity.Y + "," + seed.AngularVelocity.Z +
                        ". Вход гостя ожидает полного состояния мира.");
                }
                seeds = null;
                return false;
            }
            seeds[i] = seed;
        }
        return true;
    }

    void SendSnapshot(Connection to)
    {
        if (!CurrentSnapshotConnection(to)) return;
        if (!worldReady || AnyHingePreparing() || !TryPrepareSnapshot(out var seeds))
        {
            DeferSnapshot(to);
            return;
        }
        // No snapshot chunk is sent until every registered object is valid.
        boatRig.SendAuthority(to);
        for (int start = 0; start < seeds.Length || start == 0; start += SnapshotChunk)
        {
            int end = Math.Min(start + SnapshotChunk, seeds.Length);
            var w = session.BeginMessage(MessageType.ObjectSnapshot);
            w.WriteBool(end == seeds.Length);
            w.WriteUShort((ushort)(end - start));
            for (int i = start; i < end; i++) ObjectAuthorityMessages.WriteSeed(w, seeds[i]);
            if (!session.Send(to, Channel.Bulk)) { DeferSnapshot(to); return; }
            if (end == seeds.Length) break;
        }
        pendingSnapshots.Remove(to);
    }

    void ReadSnapshot(BitReader r)
    {
        var last=r.ReadBool();var count=r.ReadUShort();
        if(r.Overflow||count>SnapshotChunk||r.RemainingBits < count*ObjectAuthorityMessages.SeedBytes*8||r.RemainingBits-count*ObjectAuthorityMessages.SeedBytes*8>=8)return;
        var chunk=new ObjectAuthoritySeed[count];var bytes=new byte[ObjectAuthorityMessages.SeedBytes];
        for(int i=0;i<count;i++)
        {
            r.ReadBytes(bytes,0,bytes.Length);
            if(!ObjectAuthorityMessages.TryReadSeed(new BitReader(bytes,bytes.Length),out chunk[i]))return;
        }
        if(r.Overflow||r.Read(r.RemainingBits)!=0||r.Overflow)return;
        for(int i=0;i<count;i++)
        {
            var seed=chunk[i];var obj=registry.Find(seed.Id);if(obj==null||boatRig.Manages(obj))continue;
            AcceptOwnerCommit(obj,new ObjectOwnerCommit{Seed=seed,Requester=Ownership.NoOwner,Accepted=true});
        }
        if(last){worldReady=true;ModConsole.Print("Кооператив: состояние мира получено.");}
    }

}

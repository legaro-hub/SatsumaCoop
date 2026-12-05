using System;
using System.Collections.Generic;

namespace MSCCoop.Net;

public interface IResyncSection
{
    byte Id { get; }
    // False while loading, moving or otherwise unable to provide comparable state.
    bool Ready { get; }
    // Read the applied game state, not the last packet/desired target. At most 512
    // unique nonzero keys. Canonicalize continuous values in the adapter itself.
    bool Read(List<ResyncEntry> entries);
    // Idempotent state correction only: no Toggle, payment or reward events.
    // True means accepted for application, never proof that application finished.
    bool Apply(uint key, ulong value);
}

// Small, session-scoped repair service. The caller authenticates the connection
// before supplying its slot and recreates this object for a new world/host epoch.
// An epoch learned by a guest must come from its established host connection.
public sealed class ResyncController
{
    public const double Interval = 10, Timeout = 20, Cooldown = 2, ReadbackDelay = .5, ApplyRetry = 1.5;
    public const int Strikes = 2, MaxQueuedPackets = 64, MaxQueuedJobs = 32;
    public const int MaxPacketsPerTick = 2, MaxBytesPerTick = 1024, MaxAppliesPerTick = 8, MaxApplyAttempts = 3;
    const uint MaxSequenceAdvance = 4096;
    readonly bool host;
    readonly byte local, hostSlot;
    readonly uint epoch;
    readonly Func<byte, ResyncPacket, bool> send;
    readonly bool[] peers = new bool[Protocol.MaxPlayers];
    readonly List<Section> sections = new List<Section>();
    readonly Dictionary<byte, Section> byId = new Dictionary<byte, Section>();
    readonly Queue<Outbound> outgoing = new Queue<Outbound>();
    readonly Queue<Job> jobs = new Queue<Job>();
    readonly List<ResyncEntry> scratch = new List<ResyncEntry>();
    double clock;
    uint nextToken;
    int captureCursor;

    sealed class Section
    {
        public IResyncSection Adapter;
        public uint Round, LastDigestRound;
        public double NextCapture, CooldownUntil;
        public bool Force, Manual, DigestWaiting;
        public ResyncPacket Heard;
        public int Mismatches;
        public Pending Pending;
        public readonly Offer[] Offers = new Offer[Protocol.MaxPlayers];
        public readonly uint[] LastTokens = new uint[Protocol.MaxPlayers];
        public readonly double[] NextInspect = new double[Protocol.MaxPlayers];
    }
    sealed class Offer
    {
        public uint Token, Round;
        public double Until;
        public readonly HashSet<uint> Keys = new HashSet<uint>();
    }
    sealed class Pending
    {
        public uint Token, Round;
        public double Until, NextRead;
        public ResyncEntry[] Entries;
        public int Received;
        public bool Compare;
        public readonly Dictionary<uint, Item> Items = new Dictionary<uint, Item>();
    }
    sealed class Item
    {
        public uint Key;
        public ulong Value;
        public bool Answered, Confirmed;
        public int Attempts;
        public double NextApply;
    }
    struct Outbound { public byte Peer; public ResyncPacket Packet; public double Until; }
    struct Job { public byte Peer; public ResyncPacket Packet; public double Until; }

    public uint Epoch => epoch;
    public long RejectedPackets { get; private set; }
    public long ReadFailures { get; private set; }
    public long Reads { get; private set; }
    public long DigestRounds { get; private set; }
    public long Requests { get; private set; }
    public long ApplyAccepted { get; private set; }
    public long Confirmed { get; private set; }
    public long Failed { get; private set; }
    public long CatalogMismatches { get; private set; }
    public long QueueOverflows { get; private set; }
    public string LastError { get; private set; }
    public int QueuedPackets => outgoing.Count;
    public int PendingSections { get { int count = 0; foreach (var s in sections) if (s.Pending != null || s.Manual) count++; return count; } }

    public ResyncController(bool host, byte localSlot, byte hostSlot, uint epoch, Func<byte, ResyncPacket, bool> send)
    {
        if (epoch == 0 || localSlot >= Protocol.MaxPlayers || hostSlot >= Protocol.MaxPlayers ||
            host != (localSlot == hostSlot) || send == null) throw new ArgumentException("Invalid resync session.");
        this.host = host; local = localSlot; this.hostSlot = hostSlot; this.epoch = epoch; this.send = send;
        peers[hostSlot] = true;
    }

    public void Add(IResyncSection section)
    {
        if (section == null || section.Id == 0 || section.Id > ResyncMessages.MaxSections || byId.ContainsKey(section.Id))
            throw new ArgumentException("Invalid/duplicate resync section.");
        var state = new Section { Adapter = section };
        byId.Add(section.Id, state); sections.Add(state);
    }

    public void SetPeer(byte slot, bool present)
    {
        if (slot >= Protocol.MaxPlayers || slot == local || !host && slot != hostSlot) return;
        peers[slot] = present;
        int queued = outgoing.Count;
        while (queued-- > 0) { var item = outgoing.Dequeue(); if (item.Peer != slot) outgoing.Enqueue(item); }
        queued = jobs.Count;
        while (queued-- > 0) { var item = jobs.Dequeue(); if (item.Peer != slot) jobs.Enqueue(item); }
        foreach (var s in sections)
        {
            s.Offers[slot] = null; s.LastTokens[slot] = 0; s.NextInspect[slot] = 0;
            if (host && present) s.NextCapture = 0;
            if (!host) { s.Pending = null; s.Manual = s.DigestWaiting = false; s.LastDigestRound = 0; s.Mismatches = 0; }
        }
    }

    static bool TimeValid(double now) => !double.IsNaN(now) && !double.IsInfinity(now) && now >= 0;
    bool Time(double now) { if (!TimeValid(now) || now < clock) return false; clock = now; return true; }
    // The first authenticated round may be large when joining a long-running
    // world. Only subsequent advances are bounded; zero and wrap are rejected.
    static bool Advances(uint value, uint previous) => value != 0 &&
        (previous == 0 || value > previous && value - previous <= MaxSequenceAdvance);
    bool Ready(Section s)
    {
        try { return s.Adapter.Ready; }
        catch (Exception e) { LastError = "section readiness: " + e.Message; return false; }
    }

    public bool Request(byte section, double now)
    {
        if (!Time(now)) return false;
        bool accepted = false;
        foreach (var s in sections)
        {
            if (section != 0 && s.Adapter.Id != section || now < s.CooldownUntil || s.Pending != null) continue;
            if (host) { s.Force = true; s.NextCapture = 0; s.CooldownUntil = now + Cooldown; }
            else s.Manual = true;
            accepted = true;
        }
        return accepted;
    }

    public bool Receive(byte source, ResyncPacket packet, double now)
    {
        if (!Time(now) || source >= Protocol.MaxPlayers || source == local || !peers[source] ||
            !ResyncMessages.Valid(packet) || packet.Epoch != epoch || !byId.TryGetValue(packet.Section, out var s))
            return Reject();
        if (host)
        {
            if (packet.Kind != ResyncKind.Inspect && packet.Kind != ResyncKind.Repair || jobs.Count >= MaxQueuedJobs) return Reject();
            if (packet.Kind == ResyncKind.Inspect)
            {
                if (!Advances(packet.Token, s.LastTokens[source]) || now < s.NextInspect[source]) return Reject();
                s.LastTokens[source] = packet.Token; s.NextInspect[source] = now + Cooldown;
            }
            else
            {
                var offer = s.Offers[source];
                if (offer == null || packet.Token != offer.Token || packet.Round != offer.Round || now >= offer.Until) return Reject();
                foreach (uint key in packet.Keys) if (!offer.Keys.Contains(key)) return Reject();
                // A key can be repaired only once in an offer, even if a request is duplicated.
                foreach (uint key in packet.Keys) offer.Keys.Remove(key);
            }
            if (packet.Keys != null) packet.Keys = (uint[])packet.Keys.Clone();
            jobs.Enqueue(new Job { Peer = source, Packet = packet, Until = now + Timeout }); return true;
        }
        if (source != hostSlot) return Reject();
        if (packet.Kind == ResyncKind.Digest)
        {
            if (!Advances(packet.Round, s.LastDigestRound)) return Reject();
            s.LastDigestRound = packet.Round; s.Heard = packet; s.DigestWaiting = true; return true;
        }
        var pending = s.Pending;
        if (pending == null || packet.Token != pending.Token || now >= pending.Until) return Reject();
        if (packet.Kind == ResyncKind.Details)
        {
            if (pending.Entries == null)
            {
                if (packet.Offset != 0 || pending.Round != 0) return Reject();
                pending.Round = packet.Round; pending.Entries = new ResyncEntry[packet.Count];
            }
            if (pending.Round != packet.Round || pending.Entries.Length != packet.Count || packet.Offset != pending.Received || pending.Compare || pending.Items.Count != 0)
                return Reject();
            Array.Copy(packet.Entries, 0, pending.Entries, pending.Received, packet.Entries.Length);
            pending.Received += packet.Entries.Length;
            if (pending.Received == pending.Entries.Length)
            {
                var check = new List<ResyncEntry>(pending.Entries);
                if (!ResyncMessages.Canonicalize(check, out _)) { Abort(s, "duplicate/invalid detail catalog"); return Reject(); }
                pending.Entries = check.ToArray(); pending.Compare = true;
            }
            return true;
        }
        if (packet.Kind != ResyncKind.Values || packet.Round != pending.Round || pending.Compare || pending.Items.Count == 0) return Reject();
        foreach (var entry in packet.Entries)
            if (!pending.Items.TryGetValue(entry.Key, out var item) || item.Answered) return Reject();
        foreach (var entry in packet.Entries)
        {
            var item = pending.Items[entry.Key]; item.Value = entry.Value; item.Answered = true; item.NextApply = now;
        }
        return true;
    }

    bool Reject() { RejectedPackets++; return false; }

    public void Tick(double now)
    {
        if (!Time(now)) return;
        try
        {
            if (host) HostTick(); else ClientTick();
        }
        finally { Flush(); }
    }

    bool Read(Section s, out ResyncEntry[] entries, out ulong digest)
    {
        entries = null; digest = 0;
        if (!Ready(s)) return false;
        scratch.Clear(); Reads++;
        try
        {
            if (!s.Adapter.Read(scratch) || !ResyncMessages.Canonicalize(scratch, out digest))
            { ReadFailures++; LastError = "section " + s.Adapter.Id + " could not be captured"; return false; }
            entries = scratch.ToArray(); return true;
        }
        catch (Exception e) { ReadFailures++; LastError = "section capture: " + e.Message; return false; }
    }

    uint Round(Section s)
    {
        if (s.Round == uint.MaxValue) { LastError = "resync round exhausted; recreate session service"; return 0; }
        return ++s.Round;
    }

    void HostTick()
    {
        // One adapter capture per tick, including requested repairs.
        int queued = jobs.Count;
        while (queued-- > 0)
        {
            var job = jobs.Dequeue(); if (!peers[job.Peer] || clock >= job.Until) continue;
            var s = byId[job.Packet.Section];
            if (!Ready(s)) { jobs.Enqueue(job); continue; }
            if (!Read(s, out var entries, out _)) { jobs.Enqueue(job); return; }
            if (job.Packet.Kind == ResyncKind.Inspect) OfferDetails(s, job.Peer, job.Packet.Token, entries);
            else OfferValues(s, job, entries);
            return;
        }
        for (int i = 0; i < sections.Count; i++)
        {
            var s = sections[captureCursor]; captureCursor = (captureCursor + 1) % sections.Count;
            if (clock < s.NextCapture || !Ready(s)) continue;
            s.NextCapture = clock + Interval;
            if (!Read(s, out var entries, out var digest)) return;
            uint round = Round(s); if (round == 0) return;
            for (byte peer = 0; peer < peers.Length; peer++)
                if (peer != local && peers[peer]) Enqueue(peer, new ResyncPacket { Kind = ResyncKind.Digest,
                    Section = s.Adapter.Id, Epoch = epoch, Round = round, Count = entries.Length, Digest = digest, Forced = s.Force });
            s.Force = false; DigestRounds++; return;
        }
    }

    void OfferDetails(Section s, byte peer, uint token, ResyncEntry[] entries)
    {
        int pages = Math.Max(1, (entries.Length + ResyncMessages.PageEntries - 1) / ResyncMessages.PageEntries);
        if (pages > MaxQueuedPackets - outgoing.Count) { QueueOverflows++; return; }
        uint round = Round(s); if (round == 0) return;
        var offer = new Offer { Token = token, Round = round, Until = clock + Timeout };
        foreach (var entry in entries) offer.Keys.Add(entry.Key);
        s.Offers[peer] = offer;
        for (int offset = 0; offset < entries.Length || offset == 0; offset += ResyncMessages.PageEntries)
        {
            int count = Math.Min(ResyncMessages.PageEntries, entries.Length - offset); var page = new ResyncEntry[count];
            Array.Copy(entries, offset, page, 0, count);
            Enqueue(peer, new ResyncPacket { Kind = ResyncKind.Details, Section = s.Adapter.Id, Epoch = epoch,
                Round = round, Token = token, Count = entries.Length, Offset = offset, Entries = page });
            if (count == 0) break;
        }
    }

    void OfferValues(Section s, Job job, ResyncEntry[] actual)
    {
        var offer = s.Offers[job.Peer];
        if (offer == null || offer.Token != job.Packet.Token || offer.Round != job.Packet.Round || clock >= offer.Until) return;
        var values = new ResyncEntry[job.Packet.Keys.Length];
        for (int i = 0; i < values.Length; i++)
        {
            bool found = false;
            foreach (var entry in actual) if (entry.Key == job.Packet.Keys[i]) { values[i] = entry; found = true; break; }
            if (!found) { LastError = "repair key disappeared during capture"; return; }
        }
        Enqueue(job.Peer, new ResyncPacket { Kind = ResyncKind.Values, Section = s.Adapter.Id, Epoch = epoch,
            Round = offer.Round, Token = offer.Token, Entries = values });
    }

    void ClientTick()
    {
        int applies = 0;
        foreach (var s in sections)
        {
            var p = s.Pending;
            if (p != null && clock >= p.Until) { Abort(s, "repair timed out before readback"); p = null; }
            if (p == null && s.Manual && clock >= s.CooldownUntil && Ready(s)) Start(s);
            p = s.Pending;
            if (p == null || p.Compare || !Ready(s)) continue;
            foreach (var item in p.Items.Values)
            {
                if (applies >= MaxAppliesPerTick) break;
                if (!item.Answered || item.Confirmed || item.Attempts >= MaxApplyAttempts || clock < item.NextApply) continue;
                applies++; item.Attempts++; item.NextApply = clock + ApplyRetry;
                try { if (s.Adapter.Apply(item.Key, item.Value)) ApplyAccepted++; }
                catch (Exception e) { LastError = "section apply: " + e.Message; }
                if (p.NextRead == 0) p.NextRead = clock + ReadbackDelay;
            }
        }
        // Never capture more than one section per frame, even after manual requests.
        foreach (var s in sections)
        {
            var p = s.Pending;
            if (p == null || !Ready(s)) continue;
            if (p.Compare)
            {
                if (Read(s, out var actual, out _)) Compare(s, actual);
                return;
            }
            if (p.Items.Count != 0 && p.NextRead > 0 && clock >= p.NextRead)
            {
                p.NextRead = clock + ReadbackDelay;
                if (Read(s, out var actual, out _)) Confirm(s, actual);
                return;
            }
        }
        foreach (var s in sections)
        {
            if (!s.DigestWaiting || !Ready(s) || s.Pending != null) continue;
            if (!Read(s, out var actual, out var digest)) return;
            s.DigestWaiting = false;
            if (actual.Length == s.Heard.Count && digest == s.Heard.Digest) s.Mismatches = 0;
            else if (++s.Mismatches >= Strikes || s.Heard.Forced)
                if (clock >= s.CooldownUntil) Start(s);
            return;
        }
    }

    void Start(Section s)
    {
        if (!peers[hostSlot] || nextToken == uint.MaxValue) return;
        uint token = ++nextToken;
        if (!Enqueue(hostSlot, new ResyncPacket { Kind = ResyncKind.Inspect, Section = s.Adapter.Id, Epoch = epoch,
            Round = s.LastDigestRound, Token = token })) return;
        s.Pending = new Pending { Token = token, Until = clock + Timeout };
        s.Manual = false; s.DigestWaiting = false; Requests++;
    }

    void Compare(Section s, ResyncEntry[] actual)
    {
        var p = s.Pending; var here = new Dictionary<uint, ulong>();
        foreach (var entry in actual) here.Add(entry.Key, entry.Value);
        foreach (var target in p.Entries)
        {
            if (!here.TryGetValue(target.Key, out var value) || target.Value != value)
                p.Items.Add(target.Key, new Item { Key = target.Key });
            here.Remove(target.Key);
        }
        if (here.Count != 0) { CatalogMismatches++; Abort(s, "local catalog has extra keys; adapter cannot delete them"); return; }
        p.Compare = false;
        if (p.Items.Count == 0) { Complete(s); return; }
        int pages = (p.Items.Count + ResyncMessages.PageEntries - 1) / ResyncMessages.PageEntries;
        if (pages > MaxQueuedPackets - outgoing.Count) { QueueOverflows++; Abort(s, "repair queue full"); return; }
        var keys = new List<uint>(p.Items.Keys); keys.Sort();
        for (int start = 0; start < keys.Count; start += ResyncMessages.PageEntries)
        {
            var page = keys.GetRange(start, Math.Min(ResyncMessages.PageEntries, keys.Count - start)).ToArray();
            Enqueue(hostSlot, new ResyncPacket { Kind = ResyncKind.Repair, Section = s.Adapter.Id, Epoch = epoch,
                Round = p.Round, Token = p.Token, Keys = page });
        }
    }

    void Confirm(Section s, ResyncEntry[] actual)
    {
        var p = s.Pending; int done = 0; bool exhausted = false;
        foreach (var item in p.Items.Values)
        {
            if (!item.Confirmed && item.Answered && item.Attempts > 0)
                foreach (var entry in actual)
                    if (entry.Key == item.Key && entry.Value == item.Value) { item.Confirmed = true; Confirmed++; break; }
            if (item.Confirmed) done++;
            else if (item.Attempts >= MaxApplyAttempts && clock >= item.NextApply) exhausted = true;
        }
        if (done == p.Items.Count) Complete(s);
        else if (exhausted) Abort(s, "game state still differs after bounded correction attempts");
    }

    void Complete(Section s)
    { s.Pending = null; s.Mismatches = 0; s.CooldownUntil = clock + Cooldown; }
    void Abort(Section s, string error)
    {
        var p = s.Pending; long failures = 0;
        if (p != null) foreach (var item in p.Items.Values) if (!item.Confirmed) failures++;
        Failed += Math.Max(1, failures); s.Pending = null; s.Manual = false;
        s.CooldownUntil = clock + Cooldown; LastError = "section " + s.Adapter.Id + ": " + error;
    }

    bool Enqueue(byte peer, ResyncPacket packet)
    {
        if (outgoing.Count >= MaxQueuedPackets) { QueueOverflows++; return false; }
        outgoing.Enqueue(new Outbound { Peer = peer, Packet = packet, Until = clock + Timeout }); return true;
    }

    void Flush()
    {
        int sent = 0, bytes = 0;
        while (outgoing.Count > 0 && sent < MaxPacketsPerTick)
        {
            var item = outgoing.Peek();
            if (!peers[item.Peer] || clock >= item.Until) { outgoing.Dequeue(); continue; }
            int size = ResyncMessages.PacketBytes(item.Packet);
            if (size > MaxBytesPerTick - bytes) return;
            try { if (!send(item.Peer, item.Packet)) return; }
            catch (Exception e) { LastError = "resync transport: " + e.Message; return; }
            outgoing.Dequeue(); sent++; bytes += size;
        }
    }
}

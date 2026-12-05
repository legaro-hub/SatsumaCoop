using System;
using MSCCoop.Net;
namespace MSCCoop;

static class PubCardWire
{
    public const MessageType Intent = (MessageType)105, State = (MessageType)106;
    public enum Action : byte { Dealer, Player, Leave, Swap, Stake, Start, Hit, Stand }
    public static void Write(BitWriter w, PubVenttiGame.Snapshot s)
    {
        w.WriteUInt(s.Epoch); w.WriteUInt(s.Revision); w.WriteUInt(s.RoundId);
        w.WriteByte(s.Dealer); w.WriteByte(s.Player); w.WriteUShort((ushort)s.Stake);
        w.WriteByte((byte)s.Phase); w.WriteByte((byte)s.Result); w.WriteBool(s.SettlementPending);
        var d = s.DealerCards; var p = s.PlayerCards;
        w.WriteByte((byte)d.Length); foreach (byte c in d) w.WriteByte(c);
        w.WriteByte((byte)p.Length); foreach (byte c in p) w.WriteByte(c);
    }
    public static bool Read(BitReader r, out PubVenttiGame.Snapshot snapshot)
    {
        snapshot = null;
        uint epoch = r.ReadUInt(), revision = r.ReadUInt(), round = r.ReadUInt();
        byte dealer = r.ReadByte(), player = r.ReadByte(); int stake = r.ReadUShort();
        var phase = (PubVenttiGame.Phase)r.ReadByte(); var result = (PubVenttiGame.Result)r.ReadByte(); bool pending = r.ReadBool();
        int dc = r.ReadByte(); if (r.Overflow || dc > PubVenttiGame.MaxHandCards) return false;
        var d = new byte[dc]; for (int i = 0; i < dc; i++) d[i] = r.ReadByte();
        int pc = r.ReadByte(); if (r.Overflow || pc > PubVenttiGame.MaxHandCards) return false;
        var p = new byte[pc]; for (int i = 0; i < pc; i++) p[i] = r.ReadByte();
        return !r.Overflow && r.RemainingBits <= 7 && r.Read(r.RemainingBits) == 0 && !r.Overflow && PubVenttiGame.Snapshot.TryCreate(epoch, revision, round, dealer, player, stake, phase, result, pending, d, p, out snapshot);
    }
}

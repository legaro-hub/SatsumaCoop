using System;
using System.Collections.Generic;

namespace MSCCoop;

// Separate two-human table. No Unity, NPC Ventti, network or wallet side effects.
// The runtime escrows both stakes before StartRound and atomically credits both
// settlement recipients before AckSettlement. A pending settlement blocks play.
sealed class PubVenttiGame
{
    public const byte NoActor = 255, HiddenCard = 255;
    public const int MaxActors = 3, MaxHandCards = 21;
    public enum Phase { BetweenRounds, PlayerTurn, DealerTurn, Settled }
    public enum Result { None, DealerWin, PlayerWin, Push, Aborted }
    public struct Settlement
    {
        public uint Id;
        public byte Dealer, Player;
        public int Stake, DealerCredit, PlayerCredit;
        public Result Result;
    }
    public sealed class Snapshot
    {
        readonly byte[] dealerCards, playerCards;
        public uint Epoch { get; private set; }
        public uint Revision { get; private set; }
        public uint RoundId { get; private set; }
        public byte Dealer { get; private set; }
        public byte Player { get; private set; }
        public int Stake { get; private set; }
        public Phase Phase { get; private set; }
        public Result Result { get; private set; }
        public bool SettlementPending { get; private set; }
        public byte[] DealerCards => (byte[])dealerCards.Clone();
        public byte[] PlayerCards => (byte[])playerCards.Clone();
        public int DealerScore => Array.IndexOf(dealerCards, HiddenCard) >= 0 ? -1 : Score(dealerCards);
        public int PlayerScore => Score(playerCards);
        Snapshot(uint epoch, uint revision, uint round, byte dealer, byte player, int stake, Phase phase, Result result, bool pending, byte[] dealerHand, byte[] playerHand)
        {
            Epoch = epoch; Revision = revision; RoundId = round; Dealer = dealer; Player = player; Stake = stake;
            Phase = phase; Result = result; SettlementPending = pending;
            dealerCards = (byte[])dealerHand.Clone(); playerCards = (byte[])playerHand.Clone();
        }
        public static bool TryCreate(uint epoch, uint revision, uint round, byte dealer, byte player, int stake,
            Phase phase, Result result, bool pending, byte[] dealerCards, byte[] playerCards, out Snapshot snapshot)
        {
            snapshot = null;
            if (epoch == 0 || revision == 0 || !SeatActor(dealer) || !SeatActor(player) || dealer != NoActor && dealer == player ||
                !ValidStake(stake) || (int)phase < 0 || phase > Phase.Settled || (int)result < 0 || result > Result.Aborted ||
                dealerCards == null || playerCards == null || dealerCards.Length > MaxHandCards || playerCards.Length > MaxHandCards || dealerCards.Length + playerCards.Length > 52) return false;
            if (phase == Phase.BetweenRounds)
            {
                if (dealerCards.Length != 0 || playerCards.Length != 0 || result != Result.None || pending) return false;
            }
            else
            {
                if (round == 0 || dealerCards.Length < 2 || playerCards.Length < 2 || phase != Phase.Settled && (dealer == NoActor || player == NoActor)) return false;
                if (phase == Phase.Settled ? result == Result.None : result != Result.None || pending) return false;
            }
            var seen = new bool[52]; int hidden = 0;
            for (int i = 0; i < dealerCards.Length; i++)
            {
                byte card = dealerCards[i];
                if (card == HiddenCard)
                { if (phase != Phase.PlayerTurn || i != 1 || ++hidden > 1 || dealerCards.Length != 2) return false; continue; }
                if (card >= 52 || seen[card]) return false; seen[card] = true;
            }
            foreach (byte card in playerCards) { if (card >= 52 || seen[card]) return false; seen[card] = true; }
            if (phase == Phase.PlayerTurn && hidden != 1 || phase != Phase.PlayerTurn && hidden != 0) return false;
            if (phase == Phase.PlayerTurn && Score(playerCards) > 21 || phase == Phase.DealerTurn && (Score(playerCards) > 21 || Score(dealerCards) > 21)) return false;
            if (phase == Phase.Settled && result != Result.Aborted)
            {
                int p = Score(playerCards), d = Score(dealerCards);
                var expected = p > 21 ? Result.DealerWin : d > 21 ? Result.PlayerWin : p > d ? Result.PlayerWin : p < d ? Result.DealerWin : Result.Push;
                if (result != expected) return false;
            }
            snapshot = new Snapshot(epoch, revision, round, dealer, player, stake, phase, result, pending, dealerCards, playerCards); return true;
        }
    }
    readonly Random random;
    readonly byte[] deck = new byte[52];
    readonly List<byte> dealerCards = new(), playerCards = new();
    int nextCard;
    Settlement settlement;
    bool pending;
    public uint Epoch { get; private set; }
    public uint Revision { get; private set; }
    public uint RoundId { get; private set; }
    public byte Dealer { get; private set; }
    public byte Player { get; private set; }
    public int Stake { get; private set; }
    public Phase CurrentPhase { get; private set; }
    public Result CurrentResult { get; private set; }
    public bool SettlementPending => pending;
    bool Mutable => Revision != uint.MaxValue;
    bool Arrange => !pending && (CurrentPhase == Phase.BetweenRounds || CurrentPhase == Phase.Settled);
    public PubVenttiGame(Random random, uint epoch = 1)
    {
        if (random == null || epoch == 0) throw new ArgumentException("Требуются генератор карт и эпоха стола.");
        this.random = random; Epoch = epoch; Revision = 1; Dealer = Player = NoActor; Stake = 50;
    }
    static bool Actor(byte actor) => actor < MaxActors;
    static bool SeatActor(byte actor) => Actor(actor) || actor == NoActor;
    public static bool ValidStake(int amount) => amount == 50 || amount == 100 || amount == 200 || amount == 300 || amount == 400 || amount == 500 || amount == 1000 || amount == 2500 || amount == 5000;
    public bool Claim(byte actor, bool dealerSeat)
    {
        if (!Mutable || !Arrange || !Actor(actor) || Dealer == actor || Player == actor || (dealerSeat ? Dealer : Player) != NoActor) return false;
        ClearFinishedDisplay();
        if (dealerSeat) Dealer = actor; else Player = actor;
        Revision++; return true;
    }
    public bool Release(byte actor)
    {
        if (!Mutable || !Actor(actor) || Dealer != actor && Player != actor) return false;
        if ((CurrentPhase == Phase.PlayerTurn || CurrentPhase == Phase.DealerTurn) && Revision >= uint.MaxValue - 1) return false;
        if (CurrentPhase == Phase.PlayerTurn || CurrentPhase == Phase.DealerTurn) AbortRound();
        if (!Mutable) return false;
        ClearFinishedDisplay();
        if (Dealer == actor) Dealer = NoActor; if (Player == actor) Player = NoActor;
        Revision++; return true;
    }
    public bool Swap(byte actor)
    {
        if (!Mutable || !Arrange || !Actor(actor) || actor != Dealer && actor != Player) return false;
        ClearFinishedDisplay();
        var old = Dealer; Dealer = Player; Player = old; Revision++; return true;
    }
    public bool SetStake(byte actor, int amount)
    {
        if (!Mutable || !Arrange || actor != Dealer || !Actor(actor) || !ValidStake(amount)) return false;
        if (Stake != amount) { ClearFinishedDisplay(); Stake = amount; Revision++; } return true;
    }
    void ClearFinishedDisplay()
    {
        if (CurrentPhase != Phase.Settled || pending) return;
        dealerCards.Clear(); playerCards.Clear(); CurrentPhase = Phase.BetweenRounds; CurrentResult = Result.None;
    }
    public bool CanStartRound(byte actor) => Mutable && Arrange && Actor(actor) && actor == Player && Dealer != NoActor && Player != NoActor && RoundId != uint.MaxValue;
    public bool StartRound(byte actor)
    {
        if (!CanStartRound(actor)) return false;
        for (byte i = 0; i < deck.Length; i++) deck[i] = i;
        for (int i = deck.Length - 1; i > 0; i--)
        {
            int j = random.Next(i + 1);
            if (j < 0 || j > i) throw new InvalidOperationException("Генератор карт вернул недопустимое значение.");
            byte old = deck[i]; deck[i] = deck[j]; deck[j] = old;
        }
        nextCard = 0; dealerCards.Clear(); playerCards.Clear();
        playerCards.Add(Draw()); dealerCards.Add(Draw()); playerCards.Add(Draw()); dealerCards.Add(Draw());
        RoundId++; CurrentPhase = Phase.PlayerTurn; CurrentResult = Result.None; settlement = default(Settlement);
        Revision++; return true;
    }
    byte Draw()
    {
        if (nextCard >= deck.Length) throw new InvalidOperationException("Колода исчерпана.");
        return deck[nextCard++];
    }
    public bool Hit(byte actor)
    {
        if (!Mutable || !Actor(actor) || pending) return false;
        var hand = CurrentPhase == Phase.PlayerTurn && actor == Player ? playerCards : CurrentPhase == Phase.DealerTurn && actor == Dealer ? dealerCards : null;
        if (hand == null || Score(hand.ToArray()) >= 21 || hand.Count >= MaxHandCards) return false;
        hand.Add(Draw()); Revision++;
        if (Score(hand.ToArray()) > 21) Settle(hand == playerCards ? Result.DealerWin : Result.PlayerWin);
        return true;
    }
    public bool Stand(byte actor)
    {
        if (!Mutable || !Actor(actor) || pending) return false;
        if (CurrentPhase == Phase.PlayerTurn && actor == Player) { CurrentPhase = Phase.DealerTurn; Revision++; return true; }
        if (CurrentPhase != Phase.DealerTurn || actor != Dealer) return false;
        int p = Score(playerCards.ToArray()), d = Score(dealerCards.ToArray());
        Revision++; Settle(p > d ? Result.PlayerWin : p < d ? Result.DealerWin : Result.Push); return true;
    }
    public bool AbortRound()
    {
        if (!Mutable || pending || CurrentPhase != Phase.PlayerTurn && CurrentPhase != Phase.DealerTurn) return false;
        Revision++; Settle(Result.Aborted); return true;
    }
    void Settle(Result result)
    {
        CurrentPhase = Phase.Settled; CurrentResult = result; pending = true;
        settlement = new Settlement { Id = RoundId, Dealer = Dealer, Player = Player, Stake = Stake, Result = result,
            DealerCredit = result == Result.DealerWin ? Stake * 2 : result == Result.Push || result == Result.Aborted ? Stake : 0,
            PlayerCredit = result == Result.PlayerWin ? Stake * 2 : result == Result.Push || result == Result.Aborted ? Stake : 0 };
    }
    public bool TryPeekSettlement(out Settlement value) { value = settlement; return pending; }
    public bool AckSettlement(uint id)
    {
        if (!Mutable || !pending || id == 0 || id != settlement.Id) return false;
        pending = false; Revision++; return true;
    }
    public Snapshot GetSnapshot()
    {
        var dealer = dealerCards.ToArray();
        if (CurrentPhase == Phase.PlayerTurn && dealer.Length > 1) dealer[1] = HiddenCard;
        Snapshot snapshot;
        if (!Snapshot.TryCreate(Epoch, Revision, RoundId, Dealer, Player, Stake, CurrentPhase, CurrentResult, pending, dealer, playerCards.ToArray(), out snapshot))
            throw new InvalidOperationException("Нарушена логика карточного стола.");
        return snapshot;
    }
    public static int Score(byte[] cards)
    {
        if (cards == null || cards.Length > MaxHandCards) throw new ArgumentException("Недопустимая рука.");
        int total = 0, aces = 0;
        foreach (byte card in cards)
        {
            if (card >= 52) throw new ArgumentException("Недопустимая карта.");
            int rank = card % 13;
            if (rank == 0) { total += 11; aces++; } else total += Math.Min(rank + 1, 10);
        }
        while (total > 21 && aces-- > 0) total -= 10;
        return total;
    }
}

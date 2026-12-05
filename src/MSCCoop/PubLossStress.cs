namespace MSCCoop;

// A local observer of the authoritative human pub table. A result snapshot alone
// is not evidence that this connection played the round (late join/rejoin).
sealed class PubLossStress
{
    public const float Penalty = 5f;
    uint epoch, revision, round;
    byte dealer, player;
    bool armed;

    public void Reset()
    {
        epoch = revision = round = 0;
        dealer = player = PubVenttiGame.NoActor;
        armed = false;
    }

    public float Observe(PubVenttiGame.Snapshot state, byte local)
    {
        if (state == null || local >= PubVenttiGame.MaxActors) return 0;
        if (state.Epoch != epoch)
        {
            Reset();
            epoch = state.Epoch;
        }
        if (state.Revision <= revision) return 0;
        revision = state.Revision;

        if (state.Phase == PubVenttiGame.Phase.PlayerTurn || state.Phase == PubVenttiGame.Phase.DealerTurn)
        {
            // Record the actual roles before any result, leave or role swap.
            if (state.Dealer == local || state.Player == local)
            {
                armed = true; round = state.RoundId;
                dealer = state.Dealer; player = state.Player;
            }
            else armed = false;
            return 0;
        }
        if (!armed) return 0;
        if (state.RoundId != round || state.Phase != PubVenttiGame.Phase.Settled)
        {
            armed = false;
            return 0;
        }
        if (state.SettlementPending) return 0;
        armed = false; // Consume once, including a draw or an aborted round.
        // A participant can leave while settlement is waiting for the wallets.
        // That clears their seat, but does not change who played this round.
        if (state.Dealer != dealer && state.Dealer != PubVenttiGame.NoActor ||
            state.Player != player && state.Player != PubVenttiGame.NoActor) return 0;
        byte loser = state.Result == PubVenttiGame.Result.DealerWin ? player :
            state.Result == PubVenttiGame.Result.PlayerWin ? dealer : PubVenttiGame.NoActor;
        return loser == local ? Penalty : 0;
    }
}

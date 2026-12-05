using System;
using System.IO;
using System.Globalization;
using HutongGames.PlayMaker;
using HutongGames.PlayMaker.Actions;
using MSCCoop.Net;
using MSCLoader;
using UnityEngine;
namespace MSCCoop;

// Adds only the current frame's social gain to the live native global. Never
// caches/restores a base value, so native cigarettes, swearing, chopping and
// sauna relief remain effective for each player independently.
sealed class CompanyStress
{
    readonly PlayerSync players;
    readonly CompanyStressSignal signals = new();
    readonly double[] observedAt = new double[Protocol.MaxPlayers];
    readonly bool[] observed = new bool[Protocol.MaxPlayers];
    Session session;
    Transform player;
    FsmFloat stress;
    FsmBool inMenu, sleeps;
    bool ready;
    readonly PlayMakerFSM[] saunaTriggers = new PlayMakerFSM[2];
    readonly FloatSubtract[] saunaRelief = new FloatSubtract[2];
    public bool SaunaRelaxing { get; private set; }
    public Func<bool> IsLocallyDead { get; set; }
    public Func<byte, bool> IsDead { get; set; }
    public Func<bool> IsSleeping { get; set; }
    public float Rate { get; private set; }
    public int NearbyPlayers { get; private set; }
    public double SocialAdded { get; private set; }
    public int PubLosses { get; private set; }
    public bool Bound => ready && player != null && stress != null;
    public string DebugStatus => "Стресс: рядом=" + NearbyPlayers + "; от компании=" + (Rate * 60).ToString("F2", CultureInfo.InvariantCulture) + "/мин; добавлено=" + SocialAdded.ToString("F3", CultureInfo.InvariantCulture) + "; проигрышей=" + PubLosses;
    public CompanyStress(PlayerSync players)
    {
        this.players = players;
        players.PoseObserved += Observe;
    }
    public void Attach(Session value)
    {
        Detach(); session = value; signals.Attach(value);
        if (session != null) session.PlayerLeft += OnPlayerLeft;
    }
    public void Detach()
    {
        if (session != null) session.PlayerLeft -= OnPlayerLeft;
        session = null; signals.Detach(); ResetObservations();
    }
    public void Dispose() { Detach(); players.PoseObserved -= Observe; }
    public void OnLevelLoaded()
    {
        signals.OnLevelLoaded();
        ready = false; player = null; stress = null; inMenu = sleeps = null;
        Array.Clear(saunaTriggers, 0, saunaTriggers.Length); Array.Clear(saunaRelief, 0, saunaRelief.Length);
        SocialAdded = 0; PubLosses = 0; ResetObservations();
    }
    public void OnGameReady()
    {
        var go = GameObject.Find("PLAYER");
        var globals = PlayMakerGlobals.Instance.Variables;
        player = go == null ? null : go.transform;
        stress = globals.FindFsmFloat("PlayerStress");
        inMenu = globals.FindFsmBool("PlayerInMenu"); sleeps = globals.FindFsmBool("PlayerSleeps");
        ready = player != null && stress != null;
        if (ready && Application.loadedLevelName == "GAME" && !Application.isLoadingLevel) signals.OnGameReady();
        BindSauna(0, "YARD/Building/SAUNA/Sauna/CrouchTrigger");
        BindSauna(1, "COTTAGE/Sauna/CrouchTrigger");
    }
    void BindSauna(int index, string path)
    {
        saunaTriggers[index] = null; saunaRelief[index] = null;
        var target = HomeAdditions.Find(path);
        var fsm = target == null ? null : target.gameObject.GetPlayMaker("PlayerTrigger");
        var state = fsm == null ? null : fsm.GetState("Press return");
        if (state == null) return;
        foreach (var action in state.Actions)
            if (action is FloatSubtract sub && sub.floatVariable?.Name == "PlayerStress" &&
                sub.subtract?.Name == "Multiplier" && sub.everyFrame && sub.perSecond)
            { saunaTriggers[index] = fsm; saunaRelief[index] = sub; break; }
    }
    bool NativeSaunaRelief()
    {
        for (int i = 0; i < saunaTriggers.Length; i++)
        {
            var fsm = saunaTriggers[i]; var sub = saunaRelief[i];
            if (fsm == null || !fsm.enabled || !fsm.gameObject.activeInHierarchy || !fsm.Fsm.Started ||
                fsm.ActiveStateName != "Press return" || sub == null || !sub.Enabled) continue;
            float amount = sub.subtract.Value;
            if (CompanyStressMath.Finite(amount) && amount > 0) return true;
        }
        return false;
    }
    void ResetObservations()
    {
        Array.Clear(observed, 0, observed.Length); Array.Clear(observedAt, 0, observedAt.Length);
        Rate = 0; NearbyPlayers = 0; SaunaRelaxing = false;
    }
    void OnPlayerLeft(PlayerInfo info)
    {
        if (info.Slot < observed.Length) observed[info.Slot] = false;
    }
    void Observe(byte slot, Vector3 position, float yaw, bool seated)
    {
        if (session == null || slot >= observed.Length) return;
        observed[slot] = true; observedAt[slot] = session.Now;
    }
    bool Active => Bound && Application.loadedLevelName == "GAME" && !Application.isLoadingLevel &&
        session != null && session.State == SessionState.Connected && !session.HoldGameMessages &&
        !(IsLocallyDead != null && IsLocallyDead());
    bool PeerReady(byte slot)
    {
        if (slot == session.LocalSlot || session.Players[slot] == null || IsDead != null && IsDead(slot) || !observed[slot] ||
            session.Now < observedAt[slot] || session.Now - observedAt[slot] > CompanyStressMath.PoseLifetime) return false;
        // Guests receive the third player's poses through the host. A loading
        // host cannot supply live world poses for either remote player.
        if (!session.IsHost && (session.HostConnection == null || !session.HostConnection.Established || session.HostConnection.Loading)) return false;
        foreach (var connection in session.Connections)
            if (connection.Slot == slot && (!connection.Established || connection.Loading)) return false;
        return true;
    }
    public void Update()
    {
        Rate = 0; NearbyPlayers = 0; SaunaRelaxing = false;
        if (!Active) return;
        signals.Update(stress.Value);
        if (Time.timeScale <= 0 || Time.deltaTime <= 0 || inMenu != null && inMenu.Value ||
            sleeps != null && sleeps.Value || IsSleeping != null && IsSleeping()) return;
        float weight = 0;
        for (byte slot = 0; slot < Protocol.MaxPlayers; slot++)
        {
            if (!PeerReady(slot) || !players.TryGetWorldPose(slot, out var pose, out _, out _)) continue;
            signals.TryGet(slot, out var peerStress); // Missing/stale scalar keeps the original base rate.
            float w = CompanyStressMath.WeightedPeer(Vector3.Distance(player.position, pose), peerStress);
            if (w <= 0) continue;
            weight += w; NearbyPlayers++;
        }
        SaunaRelaxing = NativeSaunaRelief();
        if (SaunaRelaxing) return; // Native sauna alone subtracts stress; never double its relief.
        Rate = CompanyStressMath.Rate(weight);
        float amount = CompanyStressMath.Gain(weight, Time.deltaTime);
        float before = stress.Value;
        stress.Value = CompanyStressMath.Add(before, amount);
        if (CompanyStressMath.Finite(before)) SocialAdded += Math.Max(0, stress.Value - before);
    }
    public void AddPubLoss(float amount)
    {
        if (!Active || !CompanyStressMath.Finite(stress.Value) || !CompanyStressMath.Finite(amount) || amount <= 0) return;
        stress.Value = CompanyStressMath.Add(stress.Value, amount); PubLosses++;
    }
    public void Dump(TextWriter writer)
    {
        writer.WriteLine("bound\tstress\tnearby\tratePerSecond\tsocialAdded\tpubLosses\tsaunaRelaxing");
        writer.WriteLine(Bound + "\t" + (stress == null ? "" : stress.Value.ToString("R", CultureInfo.InvariantCulture)) + "\t" + NearbyPlayers + "\t" + Rate.ToString("R", CultureInfo.InvariantCulture) + "\t" + SocialAdded.ToString("R", CultureInfo.InvariantCulture) + "\t" + PubLosses + "\t" + SaunaRelaxing);
    }
}

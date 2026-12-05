using System;
using System.Collections.Generic;
using System.IO;
using HutongGames.PlayMaker;
using MSCCoop.Net;
using MSCLoader;
using UnityEngine;
namespace MSCCoop;

// A separate human table. Never enters or changes the NPC Ventti FSMs.
sealed class PubCardSync(PlayerSync players, MoneySync money)
{
    readonly uint[] sequences = new uint[Protocol.MaxPlayers];
    readonly List<Behaviour> controls = new(); readonly List<bool> enabledControls = new();
    readonly List<GameObject> cardVisuals = new();
    readonly PubTableControls tableControls = new();
    readonly PubLossStress lossStress = new();
    readonly List<Material> cardMaterials = new();
    Session session; PubVenttiGame game; PubVenttiGame.Snapshot view;
    Transform player, table; readonly Transform[] chairs = new Transform[2];
    FsmBool stop, inMenu, sleeps; FsmString vehicle; FsmGameObject pov;
    CharacterController capsule; bool capsuleEnabled, oldStop, focused = true;
    int localSeat = -1; Vector3 entry, seatedEyes; bool pendingControlRestore;
    uint sequence, renderedRevision; double nextState; bool ready, closingForSave;
    string notice = ""; System.Action queued;
    Font font; GUIStyle label;
    public Func<bool> IsLocallyDead { get; set; }
    public event Action<float> StressPenalty;
    public bool Seated => localSeat >= 0;
    public string DebugStatus => "Карты: стол=" + (table != null) + "; место=" + localSeat + "; ревизия=" + (view == null ? 0 : view.Revision) + "; " + notice;
    public PubVenttiGame.Snapshot Snapshot => view;

    public void Attach(Session value)
    {
        Detach(); session = value; sequence = 0; closingForSave = false; Array.Clear(sequences, 0, sequences.Length);
        session.MessageReceived += OnMessage; session.PlayerLeft += OnPlayerLeft;
        game = session.IsHost ? new PubVenttiGame(new System.Random(), (uint)new System.Random().Next(1, int.MaxValue)) : null;
        if (game != null) AcceptView(game.GetSnapshot()); nextState = 0;
    }
    public void Detach()
    {
        if (session != null) { PrepareForSave(); session.MessageReceived -= OnMessage; session.PlayerLeft -= OnPlayerLeft; }
        StandLocal(); ClearVisuals(); tableControls.Clear(); lossStress.Reset(); session = null; game = null; view = null; ready = false; closingForSave = false; queued = null;
    }
    public void OnLevelLoaded()
    {
        StandLocal(); RestoreControls(); ClearVisuals(); tableControls.Clear(); ready = false; closingForSave = false; player = table = null; chairs[0] = chairs[1] = null;
        if (game != null) { game.Release(0); game.Release(1); game.Release(2); Settle(); AcceptView(game.GetSnapshot()); }
    }
    public void OnGameReady()
    {
        closingForSave = false;
        if (session != null && session.IsHost && game == null) { game = new PubVenttiGame(new System.Random(), (uint)new System.Random().Next(1, int.MaxValue)); AcceptView(game.GetSnapshot()); }
        var p = GameObject.Find("PLAYER"); var t = HomeAdditions.Find("STORE/LOD/GFX_Pub/table_pub 6");
        var d = HomeAdditions.Find("STORE/LOD/GFX_Pub/chair_pub 2"); var h = HomeAdditions.Find("STORE/LOD/GFX_Pub/chair_pub 3");
        if (p == null || t == null || d == null || h == null) { ModConsole.Warning("Кооператив: свободный карточный стол в пабе не найден."); return; }
        player = p.transform; table = t; chairs[0] = d; chairs[1] = h;
        tableControls.Bind(table,chairs[0],chairs[1]);
        var g = PlayMakerGlobals.Instance.Variables;
        stop = g.FindFsmBool("PlayerStop"); inMenu = g.FindFsmBool("PlayerInMenu"); sleeps = g.FindFsmBool("PlayerSleeps"); vehicle = g.FindFsmString("PlayerCurrentVehicle"); pov = g.FindFsmGameObject("POV");
        ready = stop != null && vehicle != null && pov != null; renderedRevision = 0; nextState = 0;
    }
    public void SetFocus(bool value) => focused = value;
    bool Active => ready && session != null && session.State == SessionState.Connected;
    bool Near(byte actor)
    {
        return table != null && players.TryGetWorldPose(actor, out var pose, out _, out _) && (pose - table.position).sqrMagnitude <= 16;
    }
    public void Update()
    {
        if (pendingControlRestore && (player == null || !NativeOwnsBody() && (stop == null || !stop.Value))) RestoreControls();
        if (!Active) return;
        if (queued != null) { var action = queued; queued = null; action(); }
        if (session.IsHost)
        {
            Settle();
            if (session.Now >= nextState) { nextState = session.Now + 1; Publish(); }
        }
        if (Seated && (IsLocallyDead != null && IsLocallyDead() || sleeps != null && sleeps.Value)) ExitForDeath();
        ReconcileSeat();
        if (Seated) HoldLocal();
        bool allowInput=focused && !(inMenu != null && inMenu.Value);
        tableControls.Update(pov.Value == null ? null : pov.Value.transform,player,view,session.LocalSlot,Seated,allowInput && (Seated || Near(session.LocalSlot)),Request);
        if (!allowInput) return;
        if (!Seated && !stop.Value && string.IsNullOrEmpty(vehicle.Value) && Near(session.LocalSlot) && Input.GetKeyDown(KeyCode.F6))
            Request((player.position - chairs[0].position).sqrMagnitude <= (player.position - chairs[1].position).sqrMagnitude ? PubCardWire.Action.Dealer : PubCardWire.Action.Player);
        if (!Seated) return;
        if (Input.GetKeyDown(KeyCode.Backspace)) Request(PubCardWire.Action.Leave);

    }
    public bool Request(PubCardWire.Action action, ushort amount = 0)
    {
        if (!Active || closingForSave || view == null || sequence == uint.MaxValue) return false;
        money.Update(); // Send native spending first, before accepting a new stake on the same reliable stream.
        uint id = ++sequence;
        if (session.IsHost) return Apply(session.LocalSlot, view.Epoch, view.Revision, id, action, amount);
        var w = session.BeginMessage(PubCardWire.Intent); w.WriteUInt(view.Epoch); w.WriteUInt(view.Revision); w.WriteUInt(id); w.WriteByte((byte)action); w.WriteUShort(amount);
        session.Send(session.HostConnection, Channel.Control); return true;
    }
    bool Apply(byte actor, uint epoch, uint revision, uint id, PubCardWire.Action action, ushort amount)
    {
        if (game == null || actor >= Protocol.MaxPlayers || id == 0 || id != sequences[actor] + 1 || action > PubCardWire.Action.Stand) return false;
        sequences[actor] = id;
        if (closingForSave && action != PubCardWire.Action.Leave) return false;
        if (epoch != game.Epoch || action != PubCardWire.Action.Leave && revision != game.Revision) { notice = "Стол обновился. Повторите действие."; Publish(); return false; }
        if (action != PubCardWire.Action.Leave && (!Near(actor) || session.Players[actor] == null)) return false;
        bool ok;
        switch (action)
        {
            case PubCardWire.Action.Dealer: ok = game.Claim(actor, true); break;
            case PubCardWire.Action.Player: ok = game.Claim(actor, false); break;
            case PubCardWire.Action.Leave: ok = game.Release(actor); break;
            case PubCardWire.Action.Swap: ok = game.Swap(actor); break;
            case PubCardWire.Action.Stake: ok = game.SetStake(actor, amount); break;
            case PubCardWire.Action.Start:
                ok = game.CanStartRound(actor);
                if (ok && game.Stake > 0) ok = money.Escrow(game.Dealer, game.Player, game.Stake);
                if (ok && !game.StartRound(actor)) { if (game.Stake > 0) money.CreditPair(game.Dealer, game.Stake, game.Player, game.Stake); ok = false; }
                break;
            case PubCardWire.Action.Hit: ok = game.Hit(actor); break;
            default: ok = game.Stand(actor); break;
        }
        Settle(); notice = ok ? "" : "Действие недоступно: проверьте очередь хода, места и деньги."; Publish(); return ok;
    }
    void Settle()
    {
        if (game == null || !game.TryPeekSettlement(out var s)) return;
        if (s.Stake == 0 || money.CreditPair(s.Dealer, s.DealerCredit, s.Player, s.PlayerCredit)) game.AckSettlement(s.Id);
    }
    public bool ReadyToSave() { if (game == null) return true; game.AbortRound(); Settle(); return !game.SettlementPending; }
    public void PrepareForSave()
    {
        closingForSave = true; queued = null;
        if (game != null) { game.AbortRound(); Settle(); AcceptView(game.GetSnapshot()); }
        StandLocal();
    }
    // A canceled native save keeps the aborted/refunded round; it only reopens input.
    public void CancelSavePreparation() { closingForSave = false; queued = null; }
    public void ExitForDeath()
    {
        if (Active && view != null && (view.Dealer == session.LocalSlot || view.Player == session.LocalSlot)) Request(PubCardWire.Action.Leave);
        StandLocal();
    }
    void OnPlayerLeft(PlayerInfo p)
    {
        if (p.Slot < sequences.Length) sequences[p.Slot] = 0;
        if (game == null) return;
        game.Release(p.Slot); Settle(); Publish();
    }
    void Publish()
    {
        if (game == null) return;
        AcceptView(game.GetSnapshot()); var w = session.BeginMessage(PubCardWire.State); PubCardWire.Write(w, view); session.Broadcast(Channel.Control);
    }
    void OnMessage(Connection from, MessageType type, BitReader r)
    {
        if (!Active || from == null || !from.Established) return;
        if (type == PubCardWire.Intent && session.IsHost)
        {
            uint epoch = r.ReadUInt(), rev = r.ReadUInt(), id = r.ReadUInt(); var action = (PubCardWire.Action)r.ReadByte(); ushort amount = r.ReadUShort();
            if (!r.Overflow && r.RemainingBits <= 7 && !from.Loading) Apply(from.Slot, epoch, rev, id, action, amount);
        }
        else if (type == PubCardWire.State && !session.IsHost && from == session.HostConnection && PubCardWire.Read(r, out var state))
        {
            if (view == null || state.Epoch == view.Epoch && state.Revision >= view.Revision) AcceptView(state);
        }
    }
    void AcceptView(PubVenttiGame.Snapshot state)
    {
        view = state;
        float penalty = lossStress.Observe(state, session.LocalSlot);
        if (penalty > 0) StressPenalty?.Invoke(penalty);
    }
    void ReconcileSeat()
    {
        if (view == null) return;
        int wanted = closingForSave || IsLocallyDead != null && IsLocallyDead() || sleeps != null && sleeps.Value ? -1 : view.Dealer == session.LocalSlot ? 0 : view.Player == session.LocalSlot ? 1 : -1;
        if (wanted != localSeat)
        {
            StandLocal();
            if (wanted >= 0 && !pendingControlRestore && !stop.Value && string.IsNullOrEmpty(vehicle.Value)) SitLocal(wanted);
            else if (wanted >= 0) Request(PubCardWire.Action.Leave);
        }
        if (renderedRevision != view.Revision) { renderedRevision = view.Revision; RenderCards(); }
    }
    void SitLocal(int index)
    {
        if (pov.Value == null) return;
        entry = player.position; oldStop = stop.Value; controls.Clear(); enabledControls.Clear();
        foreach (var b in player.GetComponentsInChildren<Behaviour>(true))
        {
            string n = b.GetType().Name; if (n != "CharacterMotor" && n != "FPSInputController" && n != "PlatformInputController") continue;
            controls.Add(b); enabledControls.Add(b.enabled); b.enabled = false;
        }
        // Pause only the same native body/pose FSMs as passenger seats, retaining their flags.
        // Native Stopping controls locomotion, not mouse look; the camera remains native.
        foreach (var fsm in player.GetComponents<PlayMakerFSM>())
            if (PassengerSeat.OwnsPassengerPoseFsm(fsm.FsmName)) { controls.Add(fsm); enabledControls.Add(fsm.enabled); fsm.enabled=false; }
        capsule = player.GetComponent<CharacterController>(); capsuleEnabled = capsule != null && capsule.enabled; if (capsule != null) capsule.enabled = false;
        var forward = table.position - chairs[index].position; forward.y = 0;
        // Set the initial facing once. Resetting yaw every frame fights native mouse look.
        player.SetParent(null,true); player.rotation=Quaternion.LookRotation(forward.normalized,Vector3.up);
        seatedEyes = chairs[index].position + Vector3.up * .68f;
        localSeat = index; HoldLocal();
    }
    void HoldLocal()
    {
        if (player == null || !Seated) return;
        if (capsule != null) capsule.enabled = false;
        foreach (var b in controls) if (b != null) b.enabled = false;
        stop.Value = true;
        // Anchor the actual POV, allowing its native yaw and pitch to remain free.
        if (pov?.Value != null) player.position += seatedEyes-pov.Value.transform.position;
    }
    public void LateUpdate()
    {
        if (Active && Seated) HoldLocal();
    }
    bool NativeOwnsBody() => IsLocallyDead != null && IsLocallyDead() || sleeps != null && sleeps.Value;
    void RestoreControls()
    {
        for (int i=0;i<controls.Count;i++) if (controls[i]!=null) controls[i].enabled=enabledControls[i];
        if (capsule!=null) capsule.enabled=capsuleEnabled;
        controls.Clear(); enabledControls.Clear(); capsule=null; pendingControlRestore=false;
    }
    void StandLocal()
    {
        if (!Seated) return;
        localSeat = -1;
        if (player != null) { player.SetParent(null, true); player.position = entry; }
        if (player == null) { RestoreControls(); return; }
        if (!NativeOwnsBody())
        {
            if (stop != null) stop.Value=oldStop;
            RestoreControls();
        }
        else pendingControlRestore=true; // Death/sleep own control flags until native respawn/wake.
    }
    void ClearVisuals() { foreach (var g in cardVisuals) if (g != null) UnityEngine.Object.Destroy(g); cardVisuals.Clear(); foreach (var m in cardMaterials) if (m != null) UnityEngine.Object.Destroy(m); cardMaterials.Clear(); }
    void RenderCards()
    {
        ClearVisuals(); if (view == null || table == null) return;
        var forward = chairs[0].position - table.position; forward.y = 0; forward.Normalize(); var right = Vector3.Cross(Vector3.up, forward);
        RenderHand(view.DealerCards, 1, forward, right); RenderHand(view.PlayerCards, -1, forward, right);
        tableControls.Refresh(view);
    }
    static string Card(byte card)
    {
        if (card == 255) return "?";
        string[] ranks = { "A", "2", "3", "4", "5", "6", "7", "8", "9", "10", "J", "Q", "K" };
        string[] suits = { "♠", "♥", "♦", "♣" }; return ranks[card % 13] + suits[card / 13];
    }
    void RenderHand(byte[] hand, int side, Vector3 forward, Vector3 right)
    {
        for (int i = 0; i < hand.Length; i++)
        {
            var g = GameObject.CreatePrimitive(PrimitiveType.Cube); g.name = "SatsumaCoop карта"; UnityEngine.Object.Destroy(g.GetComponent<Collider>());
            g.transform.position = new Vector3(table.position.x, tableControls.Surface + .003f + i * .0004f, table.position.z) + forward * side * .19f + right * ((i - (hand.Length - 1) * .5f) * Mathf.Min(.055f,.52f/Mathf.Max(1,hand.Length-1)));
            g.transform.rotation = Quaternion.LookRotation(forward, Vector3.up); g.transform.localScale = new Vector3(.085f, .002f, .125f);
            var material = g.GetComponent<Renderer>().material; cardMaterials.Add(material); material.color = hand[i] == 255 ? new Color(.15f,.23f,.5f) : new Color(.94f,.91f,.8f); cardVisuals.Add(g);
            if (font == null) font = Font.CreateDynamicFontFromOSFont("Arial", 32);
            var text = new GameObject("Номинал карты"); cardVisuals.Add(text); text.transform.position = g.transform.position + Vector3.up * .002f;
            text.transform.rotation = Quaternion.LookRotation(Vector3.down, forward * side); var mesh = text.AddComponent<TextMesh>();
            mesh.font = font; mesh.text = Card(hand[i]); mesh.fontSize = 32; mesh.characterSize = .015f; mesh.anchor = TextAnchor.MiddleCenter;
            mesh.color = hand[i] != 255 && (hand[i] / 13 == 1 || hand[i] / 13 == 2) ? Color.red : Color.black;
            text.GetComponent<Renderer>().material = font.material;
        }
    }
    string ActorName(byte actor) => actor < Protocol.MaxPlayers && session.Players[actor] != null ? session.Players[actor].Name : "свободно";
    static string Cards(byte[] cards) { var s = new string[cards.Length]; for (int i = 0; i < cards.Length; i++) s[i] = Card(cards[i]); return string.Join("  ", s); }
    public void Draw(bool visible)
    {
        if (!visible || !Active || view == null || !Seated && !Near(session.LocalSlot)) return;
        if(font==null)font=Font.CreateDynamicFontFromOSFont("Arial",16);
        label ??= new GUIStyle(GUI.skin.label) { font=font,fontSize=16,alignment=TextAnchor.MiddleCenter,wordWrap=true };
        string hint=tableControls.Prompt;
        if(string.IsNullOrEmpty(hint) && Seated)hint="Наведитесь на колоду, деньги или отметку «Хватит». Backspace — встать";
        if(notice.Length>0)hint=notice+"\n"+hint;
        if(hint.Length>0)GUI.Label(new Rect(Mathf.Max(8,(Screen.width-560)*.5f),Screen.height-70,Mathf.Min(560,Screen.width-16),62),hint,label);
    }
    public void Dump(TextWriter w) { w.WriteLine(DebugStatus); if (view != null) w.WriteLine("epoch=" + view.Epoch + " revision=" + view.Revision + " round=" + view.RoundId + " dealer=" + view.Dealer + " player=" + view.Player + " stake=" + view.Stake + " phase=" + view.Phase); }
}

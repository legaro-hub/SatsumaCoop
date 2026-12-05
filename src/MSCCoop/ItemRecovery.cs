using System;
using System.Collections.Generic;
using HutongGames.PlayMaker;
using MSCCoop.Net;
using UnityEngine;
namespace MSCCoop;

sealed class ItemRecovery(ObjectSync objects)
{
    const MessageType Intent = (MessageType)103, Result = (MessageType)104;
    readonly uint[] last = new uint[Protocol.MaxPlayers]; readonly double[] next = new double[Protocol.MaxPlayers];
    Session session; uint sequence; bool ready;
    public string Notice { get; private set; } = "Выберите потерянную вещь: она вернётся рядом с вами без создания копии.";
    public void Attach(Session value) { Detach(); session = value; sequence = 0; Array.Clear(last,0,last.Length); Array.Clear(next,0,next.Length); session.MessageReceived += OnMessage; }
    public void Detach() { if (session != null) session.MessageReceived -= OnMessage; session = null; ready = false; }
    public void OnLevelLoaded() => ready = false;
    public void OnGameReady() => ready = true;
    bool Active => ready && session != null && session.State == SessionState.Connected;
    public List<NetObject> List(string search)
    {
        var result = new List<NetObject>(); if (!Active) return result;
        foreach (var o in objects.Registry.Objects)
            if (objects.CanRecoverLooseObject(o.Id) && (string.IsNullOrEmpty(search) || o.Go.name.IndexOf(search,StringComparison.OrdinalIgnoreCase) >= 0 || RecoveryNames.Display(o.Go.name).IndexOf(search,StringComparison.OrdinalIgnoreCase) >= 0)) result.Add(o);
        result.Sort((a,b) => string.Compare(RecoveryNames.Display(a.Go.name),RecoveryNames.Display(b.Go.name),StringComparison.OrdinalIgnoreCase)); return result;
    }
    public bool Request(uint id)
    {
        if (!Active || sequence == uint.MaxValue) return false;
        uint seq = ++sequence;
        if (session.IsHost) return Recover(null,session.LocalSlot,seq,id);
        var w = session.BeginMessage(Intent); w.WriteUInt(seq); w.WriteUInt(id); session.Send(session.HostConnection,Channel.Control);
        Notice = "Хозяин проверяет и возвращает выбранный предмет…"; return true;
    }
    bool Recover(Connection from, byte actor, uint seq, uint id)
    {
        if (actor >= Protocol.MaxPlayers || seq == 0 || seq <= last[actor]) return false;
        last[actor] = seq;
        bool ok = false; string reason;
        if (session.Now < next[actor]) reason = "Подождите две секунды перед следующим возвратом.";
        else
        {
            next[actor] = session.Now + 2;
            if (!objects.CanRecoverLooseObject(id)) reason = "Предмет занят, установлен, уничтожен или больше недоступен.";
            else if (!FindLanding(actor,objects.Registry.Find(id),out var position)) reason = "Рядом с вами нет безопасного свободного места. Выйдите на ровную площадку.";
            else { ok = objects.TryRecoverLooseObject(id,position,objects.Registry.Find(id).Go.transform.rotation); reason = ok ? "Предмет возвращён рядом с вами. Копии не создавались." : "Не удалось передать предмет. Повторите после окончания взаимодействия."; }
        }
        if (from == null) Notice = reason;
        else { var w = session.BeginMessage(Result); w.WriteUInt(seq); w.WriteUInt(id); w.WriteBool(ok); w.WriteString(reason,150); session.Send(from,Channel.Control); }
        return ok;
    }
    bool FindLanding(byte actor, NetObject obj, out Vector3 position)
    {
        position = Vector3.zero;
        // The authenticated connection slot selects the destination. Never accept coordinates from the request.
        if (obj?.Go == null || !RecoveryPlacement.TryOrigin(actor, slot =>
        {
            var pose=objects.ActorWorldPosition?.Invoke(slot);
            return pose.HasValue ? (Vec3?)new Vec3(pose.Value.x,pose.Value.y,pose.Value.z) : null;
        },out var originPose)) return false;
        var origin=new Vector3(originPose.X,originPose.Y,originPose.Z);
        if (!objects.TryRecoveryBounds(obj.Id,out var box)) return false;
        if (box.size.magnitude > 5) return false;
        var extents = box.extents; var offset = box.center - obj.Go.transform.position;
        for (int ring=0;ring<3;ring++) for (int sector=0;sector<12;sector++)
        {
            var candidatePose=RecoveryPlacement.Candidate(originPose,extents.x,extents.z,ring,sector);
            var test=new Vector3(candidatePose.X,candidatePose.Y,candidatePose.Z);
            var hits = Physics.RaycastAll(test+Vector3.up*.35f,Vector3.down,3.8f);
            Array.Sort(hits,(a,b)=>a.distance.CompareTo(b.distance));
            foreach (var hit in hits)
            {
                if (hit.collider == null || hit.collider.isTrigger || hit.collider.attachedRigidbody != null || hit.normal.y<.85f || hit.point.y>origin.y+.25f) continue;
                var centre = hit.point+Vector3.up*(extents.y+.055f); var candidate = new Bounds(centre,box.size+Vector3.one*.02f); bool blocked = false;
                foreach (var obstacle in Physics.OverlapSphere(centre,extents.magnitude+.1f))
                {
                    if (obstacle == null || obstacle == hit.collider || obstacle.isTrigger || obstacle.transform.IsChildOf(obj.Go.transform)) continue;
                    if (candidate.Intersects(obstacle.bounds)) { blocked=true; break; }
                }
                if (!blocked) foreach (var actorInfo in session.Players)
                {
                    if (actorInfo == null) continue;
                    var other = objects.ActorWorldPosition?.Invoke(actorInfo.Slot);
                    if (other.HasValue && candidate.SqrDistance(other.Value-Vector3.up*.7f)<.8f*.8f) { blocked=true; break; }
                }
                if (!blocked) { position=centre-offset; return true; }
                break;
            }
        }
        return false;
    }
    void OnMessage(Connection from,MessageType type,BitReader r)
    {
        if (!Active || from==null || !from.Established || from.Loading) return;
        if (type==Intent && session.IsHost)
        { uint seq=r.ReadUInt(),id=r.ReadUInt(); if (!r.Overflow && r.RemainingBits<=7) Recover(from,from.Slot,seq,id); }
        else if (type==Result && !session.IsHost && from==session.HostConnection)
        { uint seq=r.ReadUInt(); r.ReadUInt(); r.ReadBool(); string reason=r.ReadString(150); if (!r.Overflow && r.RemainingBits<=7 && seq==sequence) Notice=reason; }
    }
}

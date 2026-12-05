using System;
using System.Collections.Generic;
using System.IO;
using MSCCoop.Net;
using UnityEngine;

namespace MSCCoop;

enum BoatRigMode { Unbound, Replica, PendingWriter, Writer }

// BOAT is not one Rigidbody: the buoyancy root, fixed-jointed hull and spring
// camera body must cross an authority boundary together. No native joint is
// replaced, disconnected or reconfigured here. Generic ObjectSync must skip all
// three bodies, including its attached-body pass and rest-ownership release.
sealed class BoatRigPhysics
{
    static readonly string[] WriterKeys = {
        "#Y Velocity", "#Rise Front", "GFX/Audio/Engine#Simulation",
        "Controls#Steering", "Controls#ThrottleSteer", "Controls#Throttle"
    };
    sealed class SavedBody
    {
        public NetObject Object, AttachedTo;
        public Rigidbody Body, OriginalBody;
        public bool Kinematic, Gravity, Proxy, HasTarget;
        public RigidbodyInterpolation Interpolation;
        public Vector3 TargetPosition;
        public Quaternion TargetRotation;
    }
    sealed class SavedWriter { public PlayMakerFSM Fsm; public bool Enabled; }
    readonly BoatEngineContinuation engine = new BoatEngineContinuation();
    readonly List<SavedBody> bodies = new List<SavedBody>(3);
    readonly List<SavedWriter> writers = new List<SavedWriter>(6);
    BoatRigFrame lastFrame, pendingFrame;
    public NetObject Root { get; private set; }
    public NetObject Hull { get; private set; }
    public NetObject Head { get; private set; }
    public BoatRigMode Mode { get; private set; }
    public bool WriterReady { get { return Mode == BoatRigMode.Writer; } }

    public bool Bind(ObjectRegistry registry)
    {
        DisposeRestore();
        if (registry == null) return false;
        NetObject root = null, hull = null, head = null;
        foreach (var obj in registry.Objects)
        {
            if (obj == null || obj.Go == null || obj.Go.name != "BOAT" || obj.Go.transform.parent != null) continue;
            if (root != null) return false;
            root = obj;
        }
        if (root == null) return false;
        var hullTransform = root.Go.transform.Find("GFX");
        var headTransform = root.Go.transform.Find("GFX/DriverHeadPivot");
        if (hullTransform == null || headTransform == null) return false;
        hull = registry.Find(hullTransform.gameObject); head = registry.Find(headTransform.gameObject);
        if (hull == null || head == null || root == hull || root == head || hull == head) return false;
        var rootBody = root.Go.GetComponent<Rigidbody>();
        var hullBody = hull.Go.GetComponent<Rigidbody>();
        var headBody = head.Go.GetComponent<Rigidbody>();
        var fixedJoint = hull.Go.GetComponent<FixedJoint>();
        var headJoint = head.Go.GetComponent<ConfigurableJoint>();
        if (rootBody == null || hullBody == null || headBody == null || fixedJoint == null || headJoint == null ||
            fixedJoint.connectedBody != rootBody || headJoint.connectedBody != hullBody) return false;
        var foundWriters = new List<SavedWriter>(WriterKeys.Length);
        foreach (var key in WriterKeys)
        {
            int split = key.IndexOf('#');
            string path = key.Substring(0, split), name = key.Substring(split + 1);
            var transform = path.Length == 0 ? root.Go.transform : root.Go.transform.Find(path);
            if (transform == null) return false;
            PlayMakerFSM found = null;
            foreach (var fsm in transform.GetComponents<PlayMakerFSM>())
                if (fsm != null && fsm.FsmName == name)
                { if (found != null) return false; found = fsm; }
            if (found == null) return false;
            foundWriters.Add(new SavedWriter { Fsm = found, Enabled = found.enabled });
        }
        if (!engine.Bind(root)) { engine.Clear(); return false; }
        var initial = CaptureBodies(rootBody, hullBody, headBody);
        initial.Engine = engine.Capture();
        if (!BoatRigCodec.ValidFrame(initial)) { engine.Clear(); return false; }
        Root = root; Hull = hull; Head = head;
        Save(root, rootBody); Save(hull, hullBody); Save(head, headBody);
        writers.AddRange(foundWriters);
        Hull.AttachedTo = Root; Head.AttachedTo = Hull;
        lastFrame = initial;
        Mode = BoatRigMode.Replica;
        FreezeAndMute();
        return true;
    }

    void Save(NetObject obj, Rigidbody body)
    {
        bodies.Add(new SavedBody { Object = obj, Body = body, OriginalBody = obj.Body,
            AttachedTo = obj.AttachedTo, Kinematic = body.isKinematic, Gravity = body.useGravity,
            Interpolation = body.interpolation, Proxy = obj.Proxy, HasTarget = obj.HasTarget,
            TargetPosition = obj.TargetPosition, TargetRotation = obj.TargetRotation });
        obj.Body = body;
    }
    bool Alive
    {
        get { return bodies.Count == 3 && Root != null && Hull != null && Head != null &&
            Root.Go != null && Hull.Go != null && Head.Go != null &&
            bodies[0].Body != null && bodies[1].Body != null && bodies[2].Body != null; }
    }
    public bool Manages(NetObject obj)
    { return Mode != BoatRigMode.Unbound && obj != null && (obj == Root || obj == Hull || obj == Head); }

    public BoatRigFrame Capture()
    {
        if (!Alive) return default(BoatRigFrame);
        // Kinematic replica velocities are deliberately zero; use the accepted
        // common sample instead, so a takeover does not erase the carrier speed.
        if (Mode != BoatRigMode.Writer) return Mode == BoatRigMode.PendingWriter ? pendingFrame : lastFrame;
        var frame = CaptureBodies(bodies[0].Body, bodies[1].Body, bodies[2].Body);
        frame.Engine = engine.Capture();
        return frame;
    }
    static BoatRigBody CaptureBody(Rigidbody body)
    {
        return new BoatRigBody { Position = Net(body.position), Rotation = Net(body.rotation),
            Velocity = Net(body.GetPointVelocity(body.position)), AngularVelocity = Net(body.angularVelocity) };
    }
    static BoatRigFrame CaptureBodies(Rigidbody root, Rigidbody hull, Rigidbody head)
    {
        var r = CaptureBody(root); var h = CaptureBody(hull); var c = CaptureBody(head);
        return new BoatRigFrame { Root = r, Hull = BoatRigPoseMath.Relative(r, h), Head = BoatRigPoseMath.Relative(h, c) };
    }

    public bool QueueWriter(bool local, BoatRigFrame seed)
    {
        if (!Alive || !BoatRigCodec.ValidFrame(seed)) return false;
        // Freeze ALL bodies before changing ANY pose or resuming native actions.
        // Even a writer-to-writer refresh cannot leave a mixed dynamic joint pair.
        FreezeAndMute();
        engine.BeginAdoption();
        if (!local)
        {
            Mode = BoatRigMode.Replica;
            lastFrame = seed;
            Place(seed);
            return true;
        }
        pendingFrame = BoatRigPoseMath.RestSeed(seed);
        Mode = BoatRigMode.PendingWriter;
        Place(pendingFrame);
        return true;
    }

    public void FixedUpdate()
    {
        if (Mode == BoatRigMode.Unbound) return;
        if (Mode == BoatRigMode.Replica) { EnforceReplica(); return; }
        if (Mode != BoatRigMode.PendingWriter || !Alive) { if (!Alive) FreezeAndMute(); return; }
        FreezeAndMute();
        Place(pendingFrame);
        if (!engine.Adopt(pendingFrame.Engine)) return;
        // Native LOD OFF freezes only the root; the inactive GFX hierarchy does
        // not simulate its children. At LOD ON the root must be dynamic even if
        // it was kinematic when Bind originally ran at a distance.
        bool rootKinematic = !Hull.Go.activeInHierarchy;
        for (int i = 0; i < bodies.Count; i++)
        {
            var saved = bodies[i];
            saved.Body.useGravity = saved.Gravity;
            saved.Body.interpolation = saved.Interpolation;
            saved.Body.isKinematic = i == 0 && rootKinematic;
        }
        BoatRigBody r, h, c;
        BoatRigPoseMath.World(pendingFrame, out r, out h, out c);
        SeedVelocity(bodies[0].Body, r); SeedVelocity(bodies[1].Body, h); SeedVelocity(bodies[2].Body, c);
        foreach (var saved in bodies) saved.Object.Proxy = false;
        lastFrame = pendingFrame;
        Mode = BoatRigMode.Writer;
        RestoreWriters();
    }

    public bool ApplyReplica(BoatRigFrame frame)
    {
        if (!Alive || Mode != BoatRigMode.Replica || !BoatRigCodec.ValidFrame(frame)) return false;
        FreezeAndMute();
        lastFrame = frame;
        Place(frame);
        return true;
    }
    public void EnforceReplica()
    {
        if (Mode != BoatRigMode.Replica && Mode != BoatRigMode.PendingWriter) return;
        FreezeAndMute();
    }
    void FreezeAndMute()
    {
        foreach (var saved in writers) if (saved.Fsm != null && saved.Fsm.enabled) saved.Fsm.enabled = false;
        foreach (var saved in bodies)
        {
            var body = saved.Body;
            if (body == null) continue;
            if (!body.isKinematic) body.isKinematic = true;
            if (body.useGravity) body.useGravity = false;
            if (body.interpolation != RigidbodyInterpolation.None) body.interpolation = RigidbodyInterpolation.None;
            saved.Object.Proxy = true;
        }
    }
    void RestoreWriters()
    { foreach (var saved in writers) if (saved.Fsm != null) saved.Fsm.enabled = saved.Enabled; }
    void Place(BoatRigFrame frame)
    {
        BoatRigBody r, h, c;
        BoatRigPoseMath.World(frame, out r, out h, out c);
        SetPose(bodies[0], r); SetPose(bodies[1], h); SetPose(bodies[2], c);
    }
    static void SetPose(SavedBody saved, BoatRigBody value)
    {
        var p = Unity(value.Position); var q = Unity(value.Rotation);
        saved.Body.position = p; saved.Body.rotation = q;
        saved.Body.transform.position = p; saved.Body.transform.rotation = q;
        saved.Object.HasTarget = true; saved.Object.TargetPosition = p; saved.Object.TargetRotation = q;
    }
    static void SeedVelocity(Rigidbody body, BoatRigBody value)
    {
        if (body.isKinematic) return;
        var angular = Unity(value.AngularVelocity);
        body.angularVelocity = angular;
        body.velocity = Unity(value.Velocity) + Vector3.Cross(angular, body.worldCenterOfMass - body.position);
        body.WakeUp();
    }
    public void DisposeRestore()
    {
        if (Mode == BoatRigMode.Unbound && bodies.Count == 0) { engine.Clear(); return; }
        // Restore a strain-free assembly around its CURRENT root, never an old
        // world position. Joints and their authored settings remain untouched.
        BoatRigFrame seed = default(BoatRigFrame);
        bool place = Alive;
        if (place) { seed = BoatRigPoseMath.RestSeed(Capture()); place = BoatRigCodec.ValidFrame(seed); }
        FreezeAndMute();
        if (place) { Place(seed); engine.BeginAdoption(); engine.Adopt(seed.Engine); }
        foreach (var saved in bodies)
        {
            if (saved.Body != null)
            {
                saved.Body.useGravity = saved.Gravity;
                saved.Body.interpolation = saved.Interpolation;
                saved.Body.isKinematic = saved.Kinematic;
            }
        }
        if (place)
        {
            BoatRigBody r, h, c; BoatRigPoseMath.World(seed, out r, out h, out c);
            SeedVelocity(bodies[0].Body, r); SeedVelocity(bodies[1].Body, h); SeedVelocity(bodies[2].Body, c);
        }
        foreach (var saved in bodies)
        {
            saved.Object.Body = saved.OriginalBody; saved.Object.AttachedTo = saved.AttachedTo;
            saved.Object.Proxy = saved.Proxy; saved.Object.HasTarget = saved.HasTarget;
            saved.Object.TargetPosition = saved.TargetPosition; saved.Object.TargetRotation = saved.TargetRotation;
        }
        RestoreWriters();
        writers.Clear(); bodies.Clear(); engine.Clear(); Root = Hull = Head = null;
        lastFrame = pendingFrame = default(BoatRigFrame); Mode = BoatRigMode.Unbound;
    }
    public string DebugStatus
    { get { return "BOAT rig=" + Mode + " bodies=" + bodies.Count + " writers=" + writers.Count; } }
    public void Dump(TextWriter writer)
    {
        if (writer == null) return;
        writer.WriteLine("mode\tpath\tproxy\tkinematic\tgravity\tinterpolation\tposition\tvelocity\tangular");
        foreach (var saved in bodies)
        {
            var body = saved.Body; if (body == null) continue;
            writer.WriteLine(Mode + "\t" + saved.Object.Go.name + "\t" + saved.Object.Proxy + "\t" + body.isKinematic + "\t" +
                body.useGravity + "\t" + body.interpolation + "\t" + body.position + "\t" + body.velocity + "\t" + body.angularVelocity);
        }
    }
    static Vec3 Net(Vector3 v) { return new Vec3(v.x, v.y, v.z); }
    static Quat Net(Quaternion v) { return new Quat(v.x, v.y, v.z, v.w).Normalized; }
    static Vector3 Unity(Vec3 v) { return new Vector3(v.X, v.Y, v.Z); }
    static Quaternion Unity(Quat v) { v = v.Normalized; return new Quaternion(v.X, v.Y, v.Z, v.W); }
}

// Pure frame algebra is shared by capture, rendering and handoff. No Unity
// callbacks, transform interpolation or native physics calls are needed to test it.
static class BoatRigPoseMath
{
    internal static readonly Vec3 HeadRestPosition = new Vec3(-.0649999976f, .6919999719f, 1.3630000353f);
    internal static readonly Quat HeadRestRotation = new Quat(-.000174456596f, -.0000436157752f, .001032486907f, .999999523f).Normalized;
    internal static Vec3 Cross(Vec3 a, Vec3 b)
    { return new Vec3(a.Y * b.Z - a.Z * b.Y, a.Z * b.X - a.X * b.Z, a.X * b.Y - a.Y * b.X); }
    internal static Vec3 Rotate(Quat q, Vec3 v)
    {
        q = q.Normalized;
        var u = new Vec3(q.X, q.Y, q.Z); var uv = Cross(u, v);
        return v + uv * (2f * q.W) + Cross(u, uv) * 2f;
    }
    static Quat Inverse(Quat q) { q = q.Normalized; return new Quat(-q.X, -q.Y, -q.Z, q.W); }
    internal static BoatRigBody Compose(BoatRigBody parent, BoatRigBody local)
    {
        var offset = Rotate(parent.Rotation, local.Position);
        return new BoatRigBody { Position = parent.Position + offset,
            Rotation = (parent.Rotation * local.Rotation).Normalized,
            Velocity = parent.Velocity + Cross(parent.AngularVelocity, offset) + Rotate(parent.Rotation, local.Velocity),
            AngularVelocity = parent.AngularVelocity + Rotate(parent.Rotation, local.AngularVelocity) };
    }
    internal static BoatRigBody Relative(BoatRigBody parent, BoatRigBody child)
    {
        var inverse = Inverse(parent.Rotation); var offset = child.Position - parent.Position;
        return new BoatRigBody { Position = Rotate(inverse, offset), Rotation = (inverse * child.Rotation).Normalized,
            Velocity = Rotate(inverse, child.Velocity - parent.Velocity - Cross(parent.AngularVelocity, offset)),
            AngularVelocity = Rotate(inverse, child.AngularVelocity - parent.AngularVelocity) };
    }
    internal static BoatRigFrame RestSeed(BoatRigFrame seed)
    {
        seed.Hull = new BoatRigBody { Rotation = Quat.Identity };
        seed.Head = new BoatRigBody { Position = HeadRestPosition, Rotation = HeadRestRotation };
        return seed;
    }
    internal static void World(BoatRigFrame frame, out BoatRigBody root, out BoatRigBody hull, out BoatRigBody head)
    { root = frame.Root; hull = Compose(root, frame.Hull); head = Compose(hull, frame.Head); }
}

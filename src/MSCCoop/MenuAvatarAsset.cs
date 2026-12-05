using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using UnityEngine;

namespace MSCCoop;

// Native mesh/texture subset embedded at build time. It does not load GAME,
// instantiate native prefabs, or attach game scripts, colliders and rigidbodies.
static class MenuAvatarAsset
{
    public const string ResourceName = "SatsumaCoop.MenuAvatar";
    public static readonly string[] PropKeys = { "satsuma_body", "hub", "beer_crate", "grill", "sausage", "beer_bottle", "cigarette", "coffee_cup", "shot_glass", "fish", "screwdriver" };
    static Data data;
    static Mesh[] meshes;
    static Material[] materials;
    static Texture2D[] textures;
    static bool attempted;

    public static Model Create(Transform parent, byte look)
    {
        if (look >= 12 || !Ensure()) return null;
        var root = Instantiate(data.Models[data.Looks[look].Model], parent);
        if (data.Looks[look].Shirt >= 0)
        {
            foreach (var r in root.GetComponentsInChildren<SkinnedMeshRenderer>(true))
            {
                var m = r.sharedMaterials;
                if (m.Length == 3) { m[0] = materials[data.Looks[look].Shirt]; r.sharedMaterials = m; }
            }
        }
        return new Model(root, data.Looks[look].Model);
    }

    public static GameObject CreateProp(string key, Transform parent)
    {
        if (!Ensure() || key == null) return null;
        bool allowed = false;
        for (int i = 0; i < PropKeys.Length; i++) if (PropKeys[i] == key) { allowed = true; break; }
        if (!allowed) return null;
        for (int i = 6; i < data.Models.Length; i++) if (data.Models[i].Name == key)
        {
            var root = Instantiate(data.Models[i], parent);
            // Native authored rotations/scales are retained. The wrapper origin
            // is the horizontal centre at the bottom of the rendered mesh.
            bool found = false; Bounds bounds = new Bounds();
            foreach (var filter in root.GetComponentsInChildren<MeshFilter>(true))
            {
                var b = filter.sharedMesh.bounds;
                for (int c = 0; c < 8; c++)
                {
                    var p = b.center + Vector3.Scale(b.extents, new Vector3((c & 1) == 0 ? -1 : 1, (c & 2) == 0 ? -1 : 1, (c & 4) == 0 ? -1 : 1));
                    p = root.transform.InverseTransformPoint(filter.transform.TransformPoint(p));
                    if (!found) { bounds = new Bounds(p, Vector3.zero); found = true; } else bounds.Encapsulate(p);
                }
            }
            if (found) root.transform.GetChild(0).localPosition -= new Vector3(bounds.center.x, bounds.min.y, bounds.center.z);
            if (key == "grill") OpenGrill(root);
            return root;
        }
        return null;
    }

    // There is no native lid-use FSM. This is a menu-only pose around the
    // exact authored CoverPivot, applied after floor normalization.
    public static bool OpenGrill(GameObject grill)
    {
        if (grill == null) return false;
        foreach (var t in grill.GetComponentsInChildren<Transform>(true))
            if (t.name == "CoverPivot") { t.localRotation = Quaternion.AngleAxis(110f, Vector3.up); return true; }
        return false;
    }
    internal static float GrillSweep(float time)
    {
        if (float.IsNaN(time) || float.IsInfinity(time)) return 0;
        return (float)Math.Sin((double)time * 1.5) * .06f;
    }

    internal static readonly float[] DriverUpper = { 52.7557f, 38.8065f, 50.9604f, 60f, 38.8065f, 52.7557f };
    internal static readonly float[] DriverHipOffset = { -.0251394f, -.0723298f, -.0318096f, .0041948f, -.0723298f, -.0251394f };
    static readonly string[] DriverBoneNames = { "skeleton", "pelvis", "spine_middle", "spine_upper", "collar_right", "thig_left", "knee_left", "ankle_left", "shoulder_right", "arm_right", "hand_right", "fingers_right", "collar_left", "shoulder_left", "arm_left", "thig_right", "knee_right", "ankle_right", "hand_left", "finger_left", "HeadPivot", "head" };
    static readonly Vector3[] DriverBonePositions = { new Vector3(0.00000000f,0.00000000f,0.00000000f), new Vector3(-0.0245305374f,-0.0000746272490f,0.0309234597f), new Vector3(-0.109999999f,0.0130000003f,0.00200000009f), new Vector3(-0.276006758f,0.0319930390f,0.000970494701f), new Vector3(-0.269926488f,-0.0000491927785f,-0.0000957213342f), new Vector3(-0.0360765457f,-0.110252015f,0.0775787607f), new Vector3(-0.425623894f,0.0000424981117f,0.0000711530447f), new Vector3(-0.458335996f,0.0000479663795f,0.00000382121652f), new Vector3(-0.200453460f,0.000121243298f,0.000153996050f), new Vector3(-0.360517323f,-0.000282607973f,0.000937096775f), new Vector3(-0.264272451f,-0.0000326111913f,-0.0000895708799f), new Vector3(-0.0952967629f,-0.0000882074237f,-0.00000553950667f), new Vector3(-0.269928873f,-0.0000921344035f,-0.0000615417957f), new Vector3(-0.192043662f,-0.00412849337f,0.0330153666f), new Vector3(-0.359687150f,0.00192680117f,-0.00161085650f), new Vector3(-0.00976198260f,0.109624505f,0.103933066f), new Vector3(-0.429381847f,0.000752255321f,-0.000750664622f), new Vector3(-0.458364189f,0.0000272579491f,-0.0000289827585f), new Vector3(-0.246491045f,0.00237649120f,-0.00344664603f), new Vector3(-0.0951819494f,0.0000122473575f,0.0000135325827f), new Vector3(-0.270197153f,0.000649494526f,0.0000663567334f), new Vector3(0.00000000f,0.00000000f,0.00000000f) };
    static readonly Quaternion[] DriverBoneRotations = { new Quaternion(-0.707106829f,0.00000000f,0.00000000f,0.707106829f), new Quaternion(0.620977104f,0.318925589f,-0.328375012f,0.636273324f), new Quaternion(-0.0000261179557f,0.000566291565f,-0.0496368334f,0.998767197f), new Quaternion(-0.0181923006f,-0.0353211612f,-0.260547340f,0.964643240f), new Quaternion(-0.161922172f,-0.835241139f,0.0474124625f,0.523359954f), new Quaternion(0.173802122f,-0.638487875f,-0.703871191f,-0.258246779f), new Quaternion(-0.0771966055f,0.0985280424f,0.738765240f,0.662237763f), new Quaternion(-0.0443839654f,0.0382707268f,-0.883627057f,0.464509040f), new Quaternion(0.183917299f,-0.414306492f,-0.459090412f,0.764042258f), new Quaternion(0.219778687f,-0.317073256f,-0.560902536f,0.732495964f), new Quaternion(-0.372068018f,0.0542901717f,-0.0186150614f,0.926429451f), new Quaternion(-0.0211672578f,-0.453846037f,-0.0931754112f,0.885942519f), new Quaternion(0.144939274f,0.790877938f,0.0746029839f,0.589863598f), new Quaternion(-0.157288656f,0.0663176775f,-0.687391162f,0.705943167f), new Quaternion(0.178435355f,-0.0127501432f,-0.359541357f,0.915821135f), new Quaternion(-0.235368952f,0.647754312f,0.719431520f,0.0862217396f), new Quaternion(0.00227809930f,-0.156013742f,0.570221484f,0.806537092f), new Quaternion(0.0259938352f,-0.0525258854f,-0.633228898f,0.771742582f), new Quaternion(-0.322227776f,-0.0324880220f,-0.0263196230f,0.945738435f), new Quaternion(-0.344107509f,0.536472023f,0.229283527f,0.735674500f), new Quaternion(0.436069697f,-0.549080431f,-0.484990090f,-0.522626638f), new Quaternion(0.499999762f,-0.500000000f,-0.500000000f,0.500000298f) };

    internal static float MechanicTurn(float time)
    {
        if (float.IsNaN(time) || float.IsInfinity(time)) return 0;
        return (float)Math.Sin((double)time * 4) * 18f;
    }

    public sealed class Model : IDisposable
    {
        public GameObject Root { get; private set; }
        public Transform Head { get; private set; }
        public float DriverSeatYOffset => DriverHipOffset[nativeModel];
        readonly int nativeModel;
        public Transform LeftHand { get; private set; }
        public Transform RightHand { get; private set; }
        readonly Transform[] bones;
        readonly Quaternion[] rest;
        readonly Vector3[] restPositions;
        readonly Transform leftUpper, leftFore, rightUpper, rightFore, chest;
        readonly Transform leftThigh, leftKnee, leftAnkle, rightThigh, rightKnee, rightAnkle;
        readonly GameObject sausage, beer, cigarette, screwdriver;
        int role = -1;
        internal Model(GameObject root, int nativeModel)
        {
            this.nativeModel = nativeModel >= 0 && nativeModel < DriverUpper.Length ? nativeModel : 0;
            Root = root; bones = root.GetComponentsInChildren<Transform>(true); rest = new Quaternion[bones.Length]; restPositions = new Vector3[bones.Length];
            for (int i = 0; i < bones.Length; i++) { rest[i] = bones[i].localRotation; restPositions[i] = bones[i].localPosition; }
            Head = Find("head"); LeftHand = Find("hand_left"); RightHand = Find("hand_right");
            leftUpper = Find("shoulder_left"); leftFore = Find("arm_left"); rightUpper = Find("shoulder_right"); rightFore = Find("arm_right"); chest = Find("spine_upper");
            leftThigh = Find("thig_left"); leftKnee = Find("knee_left"); leftAnkle = Find("ankle_left"); rightThigh = Find("thig_right"); rightKnee = Find("knee_right"); rightAnkle = Find("ankle_right");
            sausage = Attach("sausage", RightHand); beer = Attach("beer_bottle", RightHand); cigarette = Attach("cigarette", RightHand); screwdriver = Attach("screwdriver", RightHand);
            SetRole(0, 0);
        }
        Transform Find(string name) { for (int i = 0; i < bones.Length; i++) if (bones[i].name == name) return bones[i]; if (name == "HeadPivot") for (int i = 0; i < bones.Length; i++) if (bones[i].name.StartsWith("HeadPivot", StringComparison.Ordinal)) return bones[i]; return null; }
        static GameObject Attach(string key, Transform hand)
        {
            if (hand == null) return null;
            var prop = CreateProp(key, hand);
            if (prop != null) { prop.transform.localPosition = Vector3.zero; prop.transform.localRotation = Quaternion.identity; prop.SetActive(false); }
            return prop;
        }
        public void SetRole(int connectedIndex, float time)
        {
            if (Root == null) return;
            if (float.IsNaN(time) || float.IsInfinity(time)) time = 0;
            int next = connectedIndex >= 0 && connectedIndex <= 4 ? connectedIndex : -1;
            if (role != next)
            {
                role = next; if (screwdriver != null) screwdriver.SetActive(role == 4); if (sausage != null) sausage.SetActive(role == 0); if (beer != null) beer.SetActive(role == 1); if (cigarette != null) { cigarette.SetActive(role == 2 || role == 4); cigarette.transform.SetParent(role == 4 ? LeftHand : RightHand, false); }
            }
            for (int i = 1; i < bones.Length; i++) { bones[i].localRotation = rest[i]; bones[i].localPosition = restPositions[i]; }
            if (role == 3)
            {
                for (int i = 0; i < DriverBoneNames.Length; i++)
                {
                    var bone = Find(DriverBoneNames[i]); if (bone == null) continue;
                    bone.localPosition = DriverBonePositions[i]; bone.localRotation = DriverBoneRotations[i];
                }
                // Native menu cushion/backrest/roof fit: curve the upper spine and
                // counter-rotate the neck, retaining the native pelvis and limb lengths.
                Vector3 leftTarget = LeftHand != null ? LeftHand.position : Vector3.zero;
                Vector3 rightTarget = RightHand != null ? RightHand.position : Vector3.zero;
                Quaternion leftRotation = LeftHand != null ? LeftHand.rotation : Quaternion.identity;
                Quaternion rightRotation = RightHand != null ? RightHand.rotation : Quaternion.identity;
                var upperSpine = Find("spine_upper");
                if (upperSpine != null) upperSpine.rotation = Quaternion.AngleAxis(DriverUpper[nativeModel], Root.transform.right) * upperSpine.rotation;
                var headPivot = Find("HeadPivot");
                if (headPivot != null) headPivot.rotation = Quaternion.AngleAxis(25f - DriverUpper[nativeModel], Root.transform.right) * headPivot.rotation;
                Aim(leftUpper, leftFore, LeftHand, leftTarget, Root.transform.TransformDirection(DriverArmPole(true)));
                Aim(rightUpper, rightFore, RightHand, rightTarget, Root.transform.TransformDirection(DriverArmPole(false)));
                if (LeftHand != null) LeftHand.rotation = leftRotation;
                if (RightHand != null) RightHand.rotation = rightRotation;
                // A small visual starter-hand twitch follows the solved native reach.
                if (rightFore != null) rightFore.localRotation *= Quaternion.Euler(0, 0, Mathf.Sin(time * 5f) * 3f);
                return;
            }
            if (role == 0) { PoseGrill(time); return; }
            float sway = Mathf.Sin(time * .65f) * .012f;
            if (chest != null) chest.localRotation *= Quaternion.Euler(0, Mathf.Sin(time * .4f) * 2f, 0);
            var frame = Root.transform;
            Vector3 left = frame.TransformPoint(new Vector3(-.25f, .9f + sway, .15f));
            if (role == 4)
            {
                if (chest != null) chest.rotation = Quaternion.AngleAxis(35f, frame.right) * chest.rotation;
                if (Head != null) Head.rotation = Quaternion.AngleAxis(20f, frame.right) * Head.rotation;
                left = Head != null ? Head.position + frame.forward * .12f - frame.right * .12f : frame.TransformPoint(new Vector3(-.2f, 1.3f, .35f));
            }
            Vector3 right = frame.TransformPoint(role == 4 ? new Vector3(.22f, .98f + sway, .57f) : role == 0 ? new Vector3(.3f, .92f + sway, .43f) : role == 1 ? new Vector3(.11f, 1.36f + sway, .18f) : new Vector3(.13f, 1.44f + sway, .16f));
            Aim(leftUpper, leftFore, LeftHand, left, frame.forward);
            Aim(rightUpper, rightFore, RightHand, right, frame.forward);
            if (beer != null) { beer.transform.rotation = frame.rotation * Quaternion.Euler(-15f + Mathf.Sin(time * .5f) * 3f, 0, 0); beer.transform.position = right - frame.up * .02f; }
            if (cigarette != null) { cigarette.transform.rotation = frame.rotation * Quaternion.Euler(90f, 0, 0); cigarette.transform.position = role == 4 ? left : right; }
            if (role == 4 && screwdriver != null && RightHand != null)
            {
                // Native tool mesh: handle at +X (.11), shaft/tip toward -X.
                // Grip follows the solved hand, while its axis turns into the engine.
                var tool = screwdriver.transform; var mesh = tool.GetChild(0);
                Vector3 nativeAxis = mesh.localRotation * Vector3.left;
                tool.rotation = frame.rotation * Quaternion.FromToRotation(nativeAxis, new Vector3(0, -.55f, 1).normalized) * Quaternion.AngleAxis(MechanicTurn(time), nativeAxis);
                Vector3 grip = RightHand.TransformPoint(new Vector3(-.055f, 0, 0));
                tool.position += grip - mesh.TransformPoint(new Vector3(.11f, 0, 0));
            }
            if (sausage != null) { sausage.transform.rotation = frame.rotation * Quaternion.Euler(0, 0, 90f); sausage.transform.position = right; }
        }
        void PoseGrill(float time)
        {
            var frame = Root.transform;
            Vector3 leftFoot = leftAnkle != null ? leftAnkle.position : Vector3.zero;
            Vector3 rightFoot = rightAnkle != null ? rightAnkle.position : Vector3.zero;
            Quaternion leftFootRotation = leftAnkle != null ? leftAnkle.rotation : Quaternion.identity;
            Quaternion rightFootRotation = rightAnkle != null ? rightAnkle.rotation : Quaternion.identity;
            // The native bowl rim is only .378 m above its feet. Bend the knees
            // and curve the torso to reach it, retaining all authored limb lengths.
            var skeleton = Find("skeleton");
            if (skeleton != null) skeleton.position -= frame.TransformVector(new Vector3(0, .24f, 0));
            var middle = Find("spine_middle");
            if (middle != null) middle.rotation = Quaternion.AngleAxis(65f, frame.right) * middle.rotation;
            if (chest != null) chest.rotation = Quaternion.AngleAxis(15f, frame.right) * chest.rotation;
            Aim(leftThigh, leftKnee, leftAnkle, leftFoot, frame.forward);
            Aim(rightThigh, rightKnee, rightAnkle, rightFoot, frame.forward);
            if (leftAnkle != null) leftAnkle.rotation = leftFootRotation;
            if (rightAnkle != null) rightAnkle.rotation = rightFootRotation;
            Aim(leftUpper, leftFore, LeftHand, frame.TransformPoint(new Vector3(-.22f, .68f, .22f)), frame.forward);
            Vector3 target = frame.TransformPoint(new Vector3(.08f + GrillSweep(time), .43f, .45f));
            Aim(rightUpper, rightFore, RightHand, target, frame.forward);
            if (sausage != null && RightHand != null)
            {
                // Native sausage is .193 m along its Y axis. Hold one end while
                // its centre sweeps +/-6 cm above the coals, clear of the bowl rim.
                var prop = sausage.transform; var mesh = prop.GetChild(0);
                prop.rotation = frame.rotation * Quaternion.Euler(0, 0, -90f);
                prop.position += RightHand.position - mesh.TransformPoint(new Vector3(0, .08f, 0));
            }
        }

        // Called after the scene has aligned the actual pelvis with the native cushion.
        // Existing limb lengths are retained: Aim clamps unreachable targets, never scales bones.
        public void ApplyDriverContacts(Vector3 leftHandWorld, Vector3 rightHandWorld, Vector3 leftFootWorld, Vector3 rightFootWorld, bool hasFeet)
        {
            if (Root == null || role != 3) return;
            var frame = Root.transform;
            Quaternion leftWrist = LeftHand != null ? LeftHand.rotation : Quaternion.identity;
            Quaternion rightWrist = RightHand != null ? RightHand.rotation : Quaternion.identity;
            if (FiniteWorld(leftHandWorld)) Aim(leftUpper, leftFore, LeftHand, leftHandWorld, frame.TransformDirection(DriverArmPole(true)));
            if (FiniteWorld(rightHandWorld)) Aim(rightUpper, rightFore, RightHand, rightHandWorld, frame.TransformDirection(DriverArmPole(false)));
            if (LeftHand != null) LeftHand.rotation = leftWrist;
            if (RightHand != null) RightHand.rotation = rightWrist;
            if (!hasFeet) return;
            Quaternion leftFootRotation = leftAnkle != null ? leftAnkle.rotation : Quaternion.identity;
            Quaternion rightFootRotation = rightAnkle != null ? rightAnkle.rotation : Quaternion.identity;
            if (FiniteWorld(leftFootWorld)) Aim(leftThigh, leftKnee, leftAnkle, leftFootWorld, frame.forward);
            if (FiniteWorld(rightFootWorld)) Aim(rightThigh, rightKnee, rightAnkle, rightFootWorld, frame.forward);
            if (leftAnkle != null) leftAnkle.rotation = leftFootRotation;
            if (rightAnkle != null) rightAnkle.rotation = rightFootRotation;
        }
        // Elbows stay below the shoulders and slightly outside the body. A
        // forward-only pole can flip them above the rim on these native rigs.
        internal static Vector3 DriverArmPole(bool left) => new Vector3(left ? -.35f : .35f, -1f, -.2f).normalized;
        static bool FiniteWorld(Vector3 p) => !float.IsNaN(p.x) && !float.IsNaN(p.y) && !float.IsNaN(p.z) && !float.IsInfinity(p.x) && !float.IsInfinity(p.y) && !float.IsInfinity(p.z);
        static void Aim(Transform upper, Transform fore, Transform hand, Vector3 target, Vector3 bend)
        {
            if (upper == null || fore == null || hand == null) return;
            Vector3 origin = upper.position; float a = Vector3.Distance(origin, fore.position), b = Vector3.Distance(fore.position, hand.position);
            Vector3 delta = target - origin; float distance = delta.magnitude;
            if (a < .001f || b < .001f || distance < .001f) return;
            distance = Mathf.Clamp(distance, Mathf.Abs(a - b) + .001f, a + b - .001f); Vector3 direction = delta.normalized;
            float along = (a * a + distance * distance - b * b) / (2 * distance);
            Vector3 perpendicular = Vector3.ProjectOnPlane(bend, direction).normalized;
            if (perpendicular.sqrMagnitude < .01f) perpendicular = Vector3.Cross(direction, Vector3.up).normalized;
            Vector3 elbow = origin + direction * along + perpendicular * Mathf.Sqrt(Mathf.Max(0, a * a - along * along));
            upper.rotation = Quaternion.FromToRotation(fore.position - origin, elbow - origin) * upper.rotation;
            fore.rotation = Quaternion.FromToRotation(hand.position - fore.position, target - fore.position) * fore.rotation;
        }
        public void Dispose() { if (Root != null) UnityEngine.Object.Destroy(Root); Root = null; Head = LeftHand = RightHand = null; }
    }

    static bool Ensure()
    {
        if (data != null) return true;
        if (attempted) return false;
        attempted = true;
        try
        {
            using (var stream = typeof(MenuAvatarAsset).Assembly.GetManifestResourceStream(ResourceName))
            {
                if (stream == null) throw new FormatException("Missing embedded menu model");
                data = ReadData(stream);
            }
            textures = new Texture2D[data.Textures.Length];
            for (int i = 0; i < textures.Length; i++)
            {
                var t = new Texture2D(2, 2, TextureFormat.ARGB32, false); t.hideFlags = HideFlags.HideAndDontSave; textures[i] = t; t.name = "Menu " + data.Textures[i].Name;
                if (!t.LoadImage(data.Textures[i].Png)) throw new FormatException("Menu texture");
                textures[i] = t;
            }
            materials = new Material[data.Materials.Length];
            for (int i = 0; i < materials.Length; i++)
            {
                var d = data.Materials[i]; var shader = Shader.Find(d.Transparent ? "Transparent/Diffuse" : "Diffuse");
                if (shader == null) shader = Shader.Find("Standard");
                var m = new Material(shader); m.hideFlags = HideFlags.HideAndDontSave; m.name = "Menu " + d.Name; m.color = d.Color;
                if (d.Texture >= 0) m.mainTexture = textures[d.Texture]; m.mainTextureScale = d.Scale; m.mainTextureOffset = d.Offset; materials[i] = m;
            }
            meshes = new Mesh[data.Meshes.Length];
            for (int i = 0; i < meshes.Length; i++)
            {
                var d = data.Meshes[i]; var m = new Mesh(); m.hideFlags = HideFlags.HideAndDontSave; m.name = "Menu " + d.Name; m.vertices = d.Vertices; m.normals = d.Normals; m.uv = d.Uv;
                if (d.Bind.Length > 0) { m.boneWeights = d.Weights; m.bindposes = d.Bind; }
                m.subMeshCount = d.Triangles.Length; for (int s = 0; s < d.Triangles.Length; s++) m.SetTriangles(d.Triangles[s], s);
                m.RecalculateBounds(); meshes[i] = m;
            }
            return true;
        }
        catch (Exception e)
        {
            if (meshes != null) foreach (var m in meshes) if (m != null) UnityEngine.Object.Destroy(m);
            if (materials != null) foreach (var m in materials) if (m != null) UnityEngine.Object.Destroy(m);
            if (textures != null) foreach (var t in textures) if (t != null) UnityEngine.Object.Destroy(t);
            data = null; meshes = null; materials = null; textures = null;
            Debug.LogWarning("SatsumaCoop: модель меню недоступна: " + e.Message); return false;
        }
    }
    static GameObject Instantiate(ModelData d, Transform parent)
    {
        var root = new GameObject("Menu " + d.Name); root.transform.SetParent(parent, false);
        var nodes = new Transform[d.Nodes.Length];
        for (int i = 0; i < nodes.Length; i++)
        {
            var n = d.Nodes[i]; var t = new GameObject(n.Name).transform; t.SetParent(n.Parent < 0 ? root.transform : nodes[n.Parent], false);
            t.localPosition = n.Position; t.localRotation = n.Rotation; t.localScale = n.Scale; nodes[i] = t;
        }
        for (int i = 0; i < d.Renderers.Length; i++)
        {
            var r = d.Renderers[i]; var mats = new Material[r.Materials.Length]; for (int j = 0; j < mats.Length; j++) mats[j] = materials[r.Materials[j]];
            if (r.Bones.Length > 0)
            {
                var renderer = nodes[r.Node].gameObject.AddComponent<SkinnedMeshRenderer>(); var bones = new Transform[r.Bones.Length]; for (int j = 0; j < bones.Length; j++) bones[j] = nodes[r.Bones[j]];
                renderer.sharedMesh = meshes[r.Mesh]; renderer.sharedMaterials = mats; renderer.bones = bones; renderer.rootBone = nodes[r.Root]; renderer.updateWhenOffscreen = true; renderer.localBounds = new Bounds(Vector3.zero, new Vector3(4, 4, 4));
            }
            else { nodes[r.Node].gameObject.AddComponent<MeshFilter>().sharedMesh = meshes[r.Mesh]; nodes[r.Node].gameObject.AddComponent<MeshRenderer>().sharedMaterials = mats; }
        }
        return root;
    }

    internal sealed class Data { public TextureData[] Textures; public MaterialData[] Materials; public MeshData[] Meshes; public ModelData[] Models; public LookData[] Looks; }
    internal sealed class TextureData { public string Name; public byte[] Png; }
    internal sealed class MaterialData { public string Name; public Color Color; public int Texture; public Vector2 Scale, Offset; public bool Transparent; }
    internal sealed class MeshData { public string Name; public Vector3[] Vertices, Normals; public Vector2[] Uv; public BoneWeight[] Weights; public Matrix4x4[] Bind; public int[][] Triangles; }
    internal sealed class ModelData { public string Name; public NodeData[] Nodes; public RendererData[] Renderers; }
    internal sealed class NodeData { public string Name; public int Parent; public Vector3 Position, Scale; public Quaternion Rotation; }
    internal sealed class RendererData { public int Node, Mesh, Root; public int[] Bones, Materials; }
    internal struct LookData { public int Model, Shirt; }
    internal static Data ReadData(Stream stream)
    {
        var r = new BinaryReader(stream, Encoding.UTF8); var magic = r.ReadBytes(8);
        if (Encoding.ASCII.GetString(magic) != "SCMENU01" || r.ReadInt32() != 1) throw new FormatException("Menu format");
        var d = new Data(); d.Textures = new TextureData[Count(r, 1, 128)]; int totalTextureBytes = 0;
        byte[] pngMagic = { 137, 80, 78, 71, 13, 10, 26, 10 };
        for (int i = 0; i < d.Textures.Length; i++)
        {
            string name = Text(r); int length = Count(r, 8, 8 * 1024 * 1024); totalTextureBytes += length; if (totalTextureBytes > 32 * 1024 * 1024) throw new FormatException("Menu texture budget");
            var bytes = r.ReadBytes(length); if (bytes.Length != length) throw new EndOfStreamException(); for (int p = 0; p < 8; p++) if (bytes[p] != pngMagic[p]) throw new FormatException("Menu PNG"); d.Textures[i] = new TextureData { Name = name, Png = bytes };
        }
        d.Materials = new MaterialData[Count(r, 1, 256)];
        for (int i = 0; i < d.Materials.Length; i++)
        {
            var m = new MaterialData(); m.Name = Text(r); m.Color = new Color(Number(r, 8), Number(r, 8), Number(r, 8), Number(r, 1)); m.Texture = Index(r, d.Textures.Length, true); m.Scale = new Vector2(Number(r, 100), Number(r, 100)); m.Offset = new Vector2(Number(r, 100), Number(r, 100)); byte flag = r.ReadByte(); if (flag > 1) throw new FormatException("Menu flag"); m.Transparent = flag != 0; d.Materials[i] = m;
        }
        d.Meshes = new MeshData[Count(r, 1, 128)];
        for (int i = 0; i < d.Meshes.Length; i++)
        {
            var m = new MeshData(); m.Name = Text(r); int n = Count(r, 1, 65000); m.Vertices = new Vector3[n]; m.Normals = new Vector3[n]; m.Uv = new Vector2[n];
            for (int v = 0; v < n; v++) { m.Vertices[v] = Vector(r, 8192); m.Normals[v] = Vector(r, 2); m.Uv[v] = new Vector2(Number(r, 1024), Number(r, 1024)); }
            int bones = Count(r, 0, 128); m.Bind = new Matrix4x4[bones]; m.Weights = bones == 0 ? new BoneWeight[0] : new BoneWeight[n];
            if (bones > 0) for (int v = 0; v < n; v++)
            {
                var w = new BoneWeight(); w.boneIndex0 = Index(r, bones, false); w.boneIndex1 = Index(r, bones, false); w.boneIndex2 = Index(r, bones, false); w.boneIndex3 = Index(r, bones, false);
                w.weight0 = Weight(r); w.weight1 = Weight(r); w.weight2 = Weight(r); w.weight3 = Weight(r); if (Math.Abs(w.weight0 + w.weight1 + w.weight2 + w.weight3 - 1) > .003f) throw new FormatException("Menu weight sum"); m.Weights[v] = w;
            }
            for (int b = 0; b < bones; b++) { var matrix = new Matrix4x4(); for (int a = 0; a < 16; a++) matrix[a / 4, a % 4] = Number(r, 8192); m.Bind[b] = matrix; }
            m.Triangles = new int[Count(r, 1, 16)][];
            for (int s = 0; s < m.Triangles.Length; s++) { int count = Count(r, 3, 600000); if (count % 3 != 0) throw new FormatException("Menu triangles"); var t = new int[count]; for (int v = 0; v < count; v++) t[v] = Index(r, n, false); m.Triangles[s] = t; }
            d.Meshes[i] = m;
        }
        d.Models = new ModelData[Count(r, 16, 32)]; var names = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < d.Models.Length; i++)
        {
            var m = new ModelData(); m.Name = Text(r); if (!names.Add(m.Name)) throw new FormatException("Menu model name"); m.Nodes = new NodeData[Count(r, 1, 512)];
            for (int n = 0; n < m.Nodes.Length; n++)
            {
                var a = new NodeData(); a.Name = Text(r); a.Parent = r.ReadInt32(); if (n == 0 ? a.Parent != -1 : a.Parent < 0 || a.Parent >= n) throw new FormatException("Menu hierarchy"); a.Position = Vector(r, 8192); a.Rotation = Rotation(r); a.Scale = Vector(r, 100); m.Nodes[n] = a;
            }
            m.Renderers = new RendererData[Count(r, 1, 64)];
            for (int s = 0; s < m.Renderers.Length; s++)
            {
                var a = new RendererData(); a.Node = Index(r, m.Nodes.Length, false); a.Mesh = Index(r, d.Meshes.Length, false); a.Root = Index(r, m.Nodes.Length, true); a.Bones = new int[Count(r, 0, 128)]; for (int b = 0; b < a.Bones.Length; b++) a.Bones[b] = Index(r, m.Nodes.Length, false);
                if (a.Bones.Length != d.Meshes[a.Mesh].Bind.Length || (a.Bones.Length > 0 && a.Root < 0)) throw new FormatException("Menu bones"); a.Materials = new int[Count(r, 1, 16)]; for (int b = 0; b < a.Materials.Length; b++) a.Materials[b] = Index(r, d.Materials.Length, false); if (a.Materials.Length != d.Meshes[a.Mesh].Triangles.Length) throw new FormatException("Menu submeshes"); m.Renderers[s] = a;
            }
            d.Models[i] = m;
        }
        d.Looks = new LookData[Count(r, 12, 12)]; for (int i = 0; i < 12; i++) { d.Looks[i].Model = Index(r, 6, false); d.Looks[i].Shirt = Index(r, d.Materials.Length, true); }
        for (int i = 0; i < PropKeys.Length; i++) if (!names.Contains(PropKeys[i])) throw new FormatException("Menu prop missing");
        if (r.Read() != -1) throw new FormatException("Menu trailing bytes"); return d;
    }
    static int Count(BinaryReader r, int min, int max) { int n = r.ReadInt32(); if (n < min || n > max) throw new FormatException("Menu count"); return n; }
    static int Index(BinaryReader r, int count, bool optional) { int n = r.ReadInt32(); if (n < (optional ? -1 : 0) || n >= count) throw new FormatException("Menu index"); return n; }
    static string Text(BinaryReader r) { int n = r.ReadUInt16(); if (n == 0 || n > 4096) throw new FormatException("Menu text"); byte[] b = r.ReadBytes(n); if (b.Length != n) throw new EndOfStreamException(); return new UTF8Encoding(false, true).GetString(b); }
    static float Number(BinaryReader r, float max) { float x = r.ReadSingle(); if (float.IsNaN(x) || float.IsInfinity(x) || Math.Abs(x) > max) throw new FormatException("Menu number"); return x; }
    static float Weight(BinaryReader r) { float x = Number(r, 1); if (x < 0) throw new FormatException("Menu weight"); return x; }
    static Vector3 Vector(BinaryReader r, float max) => new Vector3(Number(r, max), Number(r, max), Number(r, max));
    static Quaternion Rotation(BinaryReader r) { var q = new Quaternion(Number(r, 1.01f), Number(r, 1.01f), Number(r, 1.01f), Number(r, 1.01f)); float n = q.x * q.x + q.y * q.y + q.z * q.z + q.w * q.w; if (n < .98f || n > 1.02f) throw new FormatException("Menu rotation"); return q; }
}

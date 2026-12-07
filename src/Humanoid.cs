using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace UnityModelTool
{
    /// <summary>
    /// The part of a Unity humanoid Avatar asset needed to play humanoid ("muscle") clips: the human skeleton,
    /// each bone's muscle axes (PreQ / PostQ / sign / limits), which skeleton node is which human bone,
    /// the bone masses and the human scale.
    ///
    /// How Unity turns a humanoid clip into a pose (Mecanim), as implemented here:
    /// 1. Each human bone gets its local rotation from its 3 muscle values (x = twist, y, z):
    ///    angle = muscle * (muscle &lt; 0 ? -min : max), then
    ///    local = PreQ * SwingTwist(tan(sign * angle / 2)) * inverse(PostQ).
    ///    With all muscles at 0 this gives the avatar's T-pose (checked by <see cref="Check"/>).
    /// 2. The body (RootT / RootQ curves) is the mass centre and orientation of the whole posed body, in units of the
    ///    human scale. The hips are moved so the posed body's mass centre and orientation match it.
    /// </summary>
    public sealed class HumanAvatar
    {
        // Mecanim's 25 body bones, then 15 per hand (thumb, index, middle, ring, little × proximal/intermediate/distal)
        public const int Hips = 0, LeftUpperLeg = 1, RightUpperLeg = 2, LeftUpperArm = 14, RightUpperArm = 15;
        public const int BodyBones = 25, Slots = 55;

        public string Name;
        public int[] Parent;          // human skeleton node -> parent node (-1: root)
        public int[] AxesOf;          // human skeleton node -> axes index (-1: none)
        public string[] PathOf;       // human skeleton node -> transform path under the Animator (null: unknown)
        public V3[] PoseT; public Quat[] PoseQ; public V3[] PoseS;   // T-pose, local
        public Quat[] PreQ, PostQ;
        public V3[] Sgn, Min, Max;
        public int[] Bone = new int[Slots];   // human bone slot -> human skeleton node (-1: not mapped)
        public float[] Mass = new float[BodyBones];
        public float Scale = 1;
        public V3 RootT; public Quat RootQ = Quat.Identity;

        /// <summary>Reads the Avatar document's body (the "Avatar:" map of a .asset file).</summary>
        public static HumanAvatar Load(YNode avatar)
        {
            var a = new HumanAvatar { Name = avatar["m_Name"].Str };
            var human = avatar["m_Avatar"]["m_Human"]["data"];
            var skel = human["m_Skeleton"]["data"];
            var nodes = skel["m_Node"].Items.ToList();
            int n = nodes.Count;
            if (n == 0) throw new Exception("avatar has no human skeleton (not a humanoid avatar)");
            a.Parent = nodes.Select(x => x["m_ParentId"].I).ToArray();
            a.AxesOf = nodes.Select(x => x["m_AxesId"].I).ToArray();
            var ids = Ints(skel["m_ID"]);

            // node paths: m_TOS maps the CRC32 of each path to the path
            var tos = new Dictionary<uint, string>();
            if (avatar["m_TOS"].Map != null)
                foreach (var kv in avatar["m_TOS"].Map)
                    if (uint.TryParse(kv.Key, out uint h)) tos[h] = kv.Value.Str;
            a.PathOf = new string[n];
            for (int i = 0; i < n && i < ids.Length; i++) a.PathOf[i] = tos.TryGetValue((uint)ids[i], out string p) ? p : null;

            var axes = skel["m_AxesArray"].Items.ToList();
            a.PreQ = axes.Select(x => x["m_PreQ"].Q.Normalized).ToArray();
            a.PostQ = axes.Select(x => x["m_PostQ"].Q.Normalized).ToArray();
            a.Sgn = axes.Select(x => x["m_Sgn"].V3).ToArray();
            a.Min = axes.Select(x => x["m_Limit"]["m_Min"].V3).ToArray();
            a.Max = axes.Select(x => x["m_Limit"]["m_Max"].V3).ToArray();

            var pose = human["m_SkeletonPose"]["data"]["m_X"].Items.ToList();
            a.PoseT = pose.Select(x => x["t"].V3).ToArray();
            a.PoseQ = pose.Select(x => x["q"].Q.Normalized).ToArray();
            a.PoseS = pose.Select(x => x["s"].V3).ToArray();

            for (int i = 0; i < Slots; i++) a.Bone[i] = -1;
            var body = Ints(human["m_HumanBoneIndex"]);
            for (int i = 0; i < Math.Min(BodyBones, body.Length); i++) a.Bone[i] = body[i];
            var lh = Ints(human["m_LeftHand"]["data"]["m_HandBoneIndex"]);
            var rh = Ints(human["m_RightHand"]["data"]["m_HandBoneIndex"]);
            for (int i = 0; i < 15; i++)
            {
                if (i < lh.Length) a.Bone[BodyBones + i] = lh[i];
                if (i < rh.Length) a.Bone[BodyBones + 15 + i] = rh[i];
            }
            int m = 0;
            foreach (var v in human["m_HumanBoneMass"].Items) { if (m < BodyBones) a.Mass[m] = v.F; m++; }
            a.Scale = human.Has("m_Scale") ? human["m_Scale"].F : 1;
            a.RootT = human["m_RootX"]["t"].V3;
            a.RootQ = human["m_RootX"]["q"].Q.Normalized;
            if (a.Bone[Hips] < 0) throw new Exception("avatar has no hips bone");
            return a;
        }

        static int[] Ints(YNode hex)
        {
            var b = hex.Hex();
            var r = new int[b.Length / 4];
            for (int i = 0; i < r.Length; i++) r[i] = BitConverter.ToInt32(b, i * 4);
            return r;
        }

        // ------------------------------------------------------------ muscles

        /// <summary>Muscle attribute name (as written in clips) -> human bone slot * 3 + axis (0 = x/twist, 1 = y, 2 = z).</summary>
        public static readonly Dictionary<string, int> Muscles = BuildMuscles();

        static Dictionary<string, int> BuildMuscles()
        {
            var d = new Dictionary<string, int>();
            void Add(int slot, string x, string y, string z)
            {
                if (x != null) d[x] = slot * 3;
                if (y != null) d[y] = slot * 3 + 1;
                if (z != null) d[z] = slot * 3 + 2;
            }
            foreach (var (side, o) in new[] { ("Left", 0), ("Right", 1) })
            {
                Add(1 + o, $"{side} Upper Leg Twist In-Out", $"{side} Upper Leg In-Out", $"{side} Upper Leg Front-Back");
                Add(3 + o, $"{side} Lower Leg Twist In-Out", null, $"{side} Lower Leg Stretch");
                Add(5 + o, null, $"{side} Foot Twist In-Out", $"{side} Foot Up-Down");
                Add(12 + o, null, $"{side} Shoulder Front-Back", $"{side} Shoulder Down-Up");
                Add(14 + o, $"{side} Arm Twist In-Out", $"{side} Arm Front-Back", $"{side} Arm Down-Up");
                Add(16 + o, $"{side} Forearm Twist In-Out", null, $"{side} Forearm Stretch");
                Add(18 + o, null, $"{side} Hand In-Out", $"{side} Hand Down-Up");
                Add(20 + o, null, null, $"{side} Toes Up-Down");
                Add(22 + o, null, $"{side} Eye In-Out", $"{side} Eye Down-Up");
                string[] fingers = { "Thumb", "Index", "Middle", "Ring", "Little" };
                for (int f = 0; f < 5; f++)
                {
                    int s = BodyBones + o * 15 + f * 3;
                    string p = $"{side}Hand.{fingers[f]}.";
                    Add(s, null, p + "Spread", p + "1 Stretched");
                    Add(s + 1, null, null, p + "2 Stretched");
                    Add(s + 2, null, null, p + "3 Stretched");
                }
            }
            Add(7, "Spine Twist Left-Right", "Spine Left-Right", "Spine Front-Back");
            Add(8, "Chest Twist Left-Right", "Chest Left-Right", "Chest Front-Back");
            Add(9, "UpperChest Twist Left-Right", "UpperChest Left-Right", "UpperChest Front-Back");
            Add(10, "Neck Turn Left-Right", "Neck Tilt Left-Right", "Neck Nod Down-Up");
            Add(11, "Head Turn Left-Right", "Head Tilt Left-Right", "Head Nod Down-Up");
            Add(24, null, "Jaw Left-Right", "Jaw Close");
            return d;
        }

        /// <summary>Local rotation of human skeleton node <paramref name="node"/> for muscle values (x, y, z).</summary>
        public Quat MuscleRotation(int node, float mx, float my, float mz)
        {
            int a = AxesOf[node];
            if (a < 0 || a >= PreQ.Length) return PoseQ[node];
            float hx = HalfTan(Unproject(mx, Min[a].X, Max[a].X) * Sgn[a].X);
            float hy = HalfTan(Unproject(my, Min[a].Y, Max[a].Y) * Sgn[a].Y);
            float hz = HalfTan(Unproject(mz, Min[a].Z, Max[a].Z) * Sgn[a].Z);
            // swing (y, z) * twist (x), parameterised by half-angle tangents
            var zy = new Quat(hx, hy + hx * hz, hz - hx * hy, 1).Normalized;
            return (PreQ[a] * zy * Conj(PostQ[a])).Normalized;
        }

        /// <summary>Inverse of <see cref="MuscleRotation"/>: the muscle values (x, y, z) giving local rotation <paramref name="q"/>.</summary>
        public float[] MusclesOf(int node, Quat q)
        {
            int a = AxesOf[node];
            var r = new float[3];
            if (a < 0) return r;
            var zy = (Conj(PreQ[a]) * q * PostQ[a]).Normalized;
            if (zy.W < 0) zy = zy.Negated;
            float X = zy.X / zy.W, Y = zy.Y / zy.W, Z = zy.Z / zy.W;
            float tx = X, d = 1 + tx * tx;
            float ty = (Y - tx * Z) / d, tz = (Z + tx * Y) / d;
            float[] t = { tx, ty, tz };
            V3 sg = Sgn[a], mn = Min[a], mx = Max[a];
            float[] sgn = { sg.X, sg.Y, sg.Z }, min = { mn.X, mn.Y, mn.Z }, max = { mx.X, mx.Y, mx.Z };
            for (int k = 0; k < 3; k++)
            {
                float angle = 2 * (float)Math.Atan(t[k]) * sgn[k];
                r[k] = angle >= 0 ? (max[k] != 0 ? angle / max[k] : 0) : (min[k] != 0 ? -angle / min[k] : 0);
            }
            return r;
        }

        static float Unproject(float m, float min, float max) => m < 0 ? -m * min : m * max;
        static float HalfTan(float a) => (float)Math.Tan(Math.Max(-Math.PI * 0.49, Math.Min(Math.PI * 0.49, a * 0.5)));
        public static Quat Conj(Quat q) => new Quat(-q.X, -q.Y, -q.Z, q.W);

        // ------------------------------------------------------------ body (mass centre + orientation)

        /// <summary>
        /// Mass centre of the body from the global positions of the human bones: each bone's mass sits halfway between
        /// the bone and the next bone of its segment (hips and the hands/feet/head ends sit on the bone itself).
        /// </summary>
        public V3 MassCenter(Func<int, V3?> slotPos)
        {
            double x = 0, y = 0, z = 0, w = 0;
            for (int i = 0; i < BodyBones; i++)
            {
                if (Mass[i] <= 0) continue;
                var p = slotPos(i);
                if (p == null) continue;
                V3 c = p.Value;
                int next = SegmentEnd[i];
                if (next >= 0 && slotPos(next) is V3 q) c = (c + q) * 0.5f;
                x += c.X * Mass[i]; y += c.Y * Mass[i]; z += c.Z * Mass[i]; w += Mass[i];
            }
            return w > 0 ? new V3((float)(x / w), (float)(y / w), (float)(z / w)) : V3.Zero;
        }

        /// <summary>For each body bone, the bone at the far end of its segment (-1: none).</summary>
        static readonly int[] SegmentEnd =
        {
            -1,      // hips
            3, 4,    // upper legs -> lower legs
            5, 6,    // lower legs -> feet
            -1, -1,  // feet
            8,       // spine -> chest
            10,      // chest -> neck (upper chest when mapped is handled by its own mass)
            10,      // upper chest -> neck
            11,      // neck -> head
            -1,      // head
            14, 15,  // shoulders -> upper arms
            16, 17,  // upper arms -> lower arms
            18, 19,  // lower arms -> hands
            -1, -1,  // hands
            -1, -1, -1, -1, -1,
        };

        /// <summary>Body orientation: up from the hips (between the upper legs) to between the upper arms, right from left to right limbs.</summary>
        public static Quat BodyOrientation(V3 lul, V3 rul, V3 lua, V3 rua)
        {
            V3 up = ((lua + rua) * 0.5f - (lul + rul) * 0.5f).Normalized;
            V3 right = ((rul - lul) + (rua - lua)).Normalized;
            V3 forward = Cross(right, up).Normalized;
            right = Cross(up, forward).Normalized;
            return FromBasis(right, up, forward);
        }

        public static V3 Cross(V3 a, V3 b) => new V3(a.Y * b.Z - a.Z * b.Y, a.Z * b.X - a.X * b.Z, a.X * b.Y - a.Y * b.X);

        /// <summary>Rotation whose x, y and z axes are the given orthonormal vectors.</summary>
        public static Quat FromBasis(V3 x, V3 y, V3 z)
        {
            float m00 = x.X, m10 = x.Y, m20 = x.Z, m01 = y.X, m11 = y.Y, m21 = y.Z, m02 = z.X, m12 = z.Y, m22 = z.Z;
            float tr = m00 + m11 + m22;
            Quat q;
            if (tr > 0) { float s = (float)Math.Sqrt(tr + 1) * 2; q = new Quat((m21 - m12) / s, (m02 - m20) / s, (m10 - m01) / s, 0.25f * s); }
            else if (m00 > m11 && m00 > m22) { float s = (float)Math.Sqrt(1 + m00 - m11 - m22) * 2; q = new Quat(0.25f * s, (m01 + m10) / s, (m02 + m20) / s, (m21 - m12) / s); }
            else if (m11 > m22) { float s = (float)Math.Sqrt(1 + m11 - m00 - m22) * 2; q = new Quat((m01 + m10) / s, 0.25f * s, (m12 + m21) / s, (m02 - m20) / s); }
            else { float s = (float)Math.Sqrt(1 + m22 - m00 - m11) * 2; q = new Quat((m02 + m20) / s, (m12 + m21) / s, 0.25f * s, (m10 - m01) / s); }
            return q.Normalized;
        }

        public static V3 Rotate(Quat q, V3 v) => M4.Rotation(q).MultiplyVector(v);

        // ------------------------------------------------------------ self-check

        /// <summary>
        /// Checks the formulas against facts stored in the avatar: zero muscles must give the T-pose rotations,
        /// and the T-pose's mass centre / orientation must equal m_RootX. Returns a readable report.
        /// </summary>
        public string Check()
        {
            var sb = new StringBuilder();
            sb.AppendLine($"{Name}: {Parent.Length} human skeleton nodes, {PreQ.Length} axes, scale {Scale}");
            double worst = 0; int worstNode = -1;
            for (int i = 0; i < Parent.Length; i++)
            {
                if (AxesOf[i] < 0) continue;
                var q = MuscleRotation(i, 0, 0, 0);
                double d = 1 - Math.Abs(Quat.Dot(q, PoseQ[i]));
                if (d > worst) { worst = d; worstNode = i; }
            }
            sb.AppendLine($"zero muscles vs T-pose: worst 1-|dot| = {worst:0.000000} (node {worstNode} {(worstNode >= 0 ? PathOf[worstNode] : "")})");

            var g = new M4[Parent.Length];
            for (int i = 0; i < g.Length; i++)
            {
                var l = M4.TRS(PoseT[i], PoseQ[i], PoseS[i]);
                g[i] = Parent[i] >= 0 ? g[Parent[i]] * l : l;
            }
            V3? Pos(int slot) => Bone[slot] >= 0 ? g[Bone[slot]].MultiplyPoint(V3.Zero) : (V3?)null;
            var com = MassCenter(Pos);
            var q0 = BodyOrientation(Pos(LeftUpperLeg).Value, Pos(RightUpperLeg).Value, Pos(LeftUpperArm).Value, Pos(RightUpperArm).Value);
            sb.AppendLine($"T-pose mass centre {Fmt(com)} vs m_RootX.t {Fmt(RootT)}");
            sb.AppendLine($"T-pose orientation {Fmt(q0)} vs m_RootX.q {Fmt(RootQ)}  (1-|dot| {1 - Math.Abs(Quat.Dot(q0, RootQ)):0.000000})");
            // muscle values of the T-pose (Unity: arms Down-Up ≈ 0.4, legs Front-Back ≈ 0.6, Stretch ≈ 1, rest ≈ 0)
            var names = Muscles.ToDictionary(kv => kv.Value, kv => kv.Key);
            for (int s = 1; s < BodyBones; s++)
            {
                if (Bone[s] < 0) continue;
                var mu = MusclesOf(Bone[s], PoseQ[Bone[s]]);
                for (int k = 0; k < 3; k++)
                    if (names.TryGetValue(s * 3 + k, out string nm)) sb.Append($"{nm} {mu[k]:0.00}; ");
            }
            sb.AppendLine();
            var hips = Pos(Hips).Value;
            sb.AppendLine($"hips {Fmt(hips)}; mass {Mass.Sum():0.###} over {Mass.Count(x => x > 0)} bones");
            for (int i = 0; i < Slots; i++) if (Bone[i] >= 0) sb.Append(i).Append('=').Append(PathOf[Bone[i]]?.Split('/').Last()).Append(' ');
            return sb.ToString();
        }

        static string Fmt(V3 v) => $"({v.X:0.0000}, {v.Y:0.0000}, {v.Z:0.0000})";
        static string Fmt(Quat q) => $"({q.X:0.0000}, {q.Y:0.0000}, {q.Z:0.0000}, {q.W:0.0000})";
    }
}

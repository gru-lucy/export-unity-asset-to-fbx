using System;
using System.Collections.Generic;

namespace UnityModelTool
{
    // All scene data inside the tool is kept in UNITY space: left-handed, Y up, Z forward, metres.
    // Readers convert into it (FBX is right-handed: X is mirrored) and writers convert out of it.

    public struct V2
    {
        public float X, Y;
        public V2(float x, float y) { X = x; Y = y; }
    }

    public struct V3
    {
        public float X, Y, Z;
        public V3(float x, float y, float z) { X = x; Y = y; Z = z; }
        public static readonly V3 Zero = new V3(0, 0, 0), One = new V3(1, 1, 1);
        public static V3 operator +(V3 a, V3 b) => new V3(a.X + b.X, a.Y + b.Y, a.Z + b.Z);
        public static V3 operator -(V3 a, V3 b) => new V3(a.X - b.X, a.Y - b.Y, a.Z - b.Z);
        public static V3 operator *(V3 a, float s) => new V3(a.X * s, a.Y * s, a.Z * s);
        public float Length => (float)Math.Sqrt(X * X + Y * Y + Z * Z);
        public V3 Normalized { get { float l = Length; return l > 1e-12f ? this * (1f / l) : new V3(0, 1, 0); } }
        public static V3 Min(V3 a, V3 b) => new V3(Math.Min(a.X, b.X), Math.Min(a.Y, b.Y), Math.Min(a.Z, b.Z));
        public static V3 Max(V3 a, V3 b) => new V3(Math.Max(a.X, b.X), Math.Max(a.Y, b.Y), Math.Max(a.Z, b.Z));
        public static V3 Lerp(V3 a, V3 b, float t) => a + (b - a) * t;
        /// <summary>Mirror X: converts between Unity (left-handed) and FBX/WPF (right-handed) space.</summary>
        public V3 MirrorX => new V3(-X, Y, Z);
    }

    public struct Quat
    {
        public float X, Y, Z, W;
        public Quat(float x, float y, float z, float w) { X = x; Y = y; Z = z; W = w; }
        public static readonly Quat Identity = new Quat(0, 0, 0, 1);

        public static Quat operator *(Quat a, Quat b) => new Quat(
            a.W * b.X + a.X * b.W + a.Y * b.Z - a.Z * b.Y,
            a.W * b.Y - a.X * b.Z + a.Y * b.W + a.Z * b.X,
            a.W * b.Z + a.X * b.Y - a.Y * b.X + a.Z * b.W,
            a.W * b.W - a.X * b.X - a.Y * b.Y - a.Z * b.Z);

        public static float Dot(Quat a, Quat b) => a.X * b.X + a.Y * b.Y + a.Z * b.Z + a.W * b.W;
        public Quat Negated => new Quat(-X, -Y, -Z, -W);

        public Quat Normalized
        {
            get
            {
                float l = (float)Math.Sqrt(X * X + Y * Y + Z * Z + W * W);
                return l > 1e-12f ? new Quat(X / l, Y / l, Z / l, W / l) : Identity;
            }
        }

        /// <summary>Mirror X: (x, -y, -z, w) converts a rotation between Unity and right-handed space.</summary>
        public Quat MirrorX => new Quat(X, -Y, -Z, W);

        public static Quat Axis(int axis, float degrees)
        {
            double h = degrees * Math.PI / 360.0;
            float s = (float)Math.Sin(h), c = (float)Math.Cos(h);
            return axis == 0 ? new Quat(s, 0, 0, c) : axis == 1 ? new Quat(0, s, 0, c) : new Quat(0, 0, s, c);
        }

        /// <summary>
        /// Euler angles (degrees) applied in the given order, using Unity's RotationOrder numbering:
        /// 0 XYZ, 1 XZY, 2 YZX, 3 YXZ, 4 ZXY (Unity's default, Quaternion.Euler), 5 ZYX. "XYZ" means X is applied
        /// first. The same numbering is FBX's EFbxRotationOrder (0 = eEulerXYZ, FBX's default).
        /// </summary>
        public static Quat Euler(float x, float y, float z, int order)
        {
            Quat qx = Axis(0, x), qy = Axis(1, y), qz = Axis(2, z);
            switch (order)
            {
                case 0: return qz * qy * qx;
                case 1: return qy * qz * qx;
                case 2: return qx * qz * qy;
                case 3: return qz * qx * qy;
                case 5: return qx * qy * qz;
                default: return qy * qx * qz; // 4 ZXY
            }
        }

        /// <summary>Euler XYZ (X applied first, FBX's default order) in degrees, closest to <paramref name="near"/>.</summary>
        public V3 ToEulerXYZ(V3 near)
        {
            // rotation matrix R = Rz * Ry * Rx
            M4 m = M4.Rotation(this);
            double sy = -m.M[2, 0];
            sy = Math.Max(-1.0, Math.Min(1.0, sy));
            double ex, ey, ez;
            ey = Math.Asin(sy);
            if (Math.Abs(sy) < 0.99999)
            {
                ex = Math.Atan2(m.M[2, 1], m.M[2, 2]);
                ez = Math.Atan2(m.M[1, 0], m.M[0, 0]);
            }
            else
            {
                ex = Math.Atan2(-m.M[1, 2], m.M[1, 1]);
                ez = 0;
            }
            const double r = 180.0 / Math.PI;
            var a = new V3((float)(ex * r), (float)(ey * r), (float)(ez * r));
            var b = new V3(a.X + 180f, 180f - a.Y, a.Z + 180f); // the other solution
            a = Unwrap(a, near);
            b = Unwrap(b, near);
            return Dist(a, near) <= Dist(b, near) ? a : b;
        }

        static float Wrap(float v, float near)
        {
            while (v - near > 180f) v -= 360f;
            while (v - near < -180f) v += 360f;
            return v;
        }

        static V3 Unwrap(V3 v, V3 near) => new V3(Wrap(v.X, near.X), Wrap(v.Y, near.Y), Wrap(v.Z, near.Z));
        static float Dist(V3 a, V3 b) => Math.Abs(a.X - b.X) + Math.Abs(a.Y - b.Y) + Math.Abs(a.Z - b.Z);

        public static Quat Slerp(Quat a, Quat b, float t)
        {
            float d = Dot(a, b);
            if (d < 0) { b = b.Negated; d = -d; }
            if (d > 0.9995f)
                return new Quat(a.X + (b.X - a.X) * t, a.Y + (b.Y - a.Y) * t, a.Z + (b.Z - a.Z) * t, a.W + (b.W - a.W) * t).Normalized;
            double th = Math.Acos(d), s = Math.Sin(th);
            float wa = (float)(Math.Sin((1 - t) * th) / s), wb = (float)(Math.Sin(t * th) / s);
            return new Quat(a.X * wa + b.X * wb, a.Y * wa + b.Y * wb, a.Z * wa + b.Z * wb, a.W * wa + b.W * wb);
        }
    }

    /// <summary>4x4 matrix, M[row, col], column vectors (p' = M * p), like Unity's Matrix4x4.</summary>
    public struct M4
    {
        public double[,] M;

        public static M4 Identity
        {
            get
            {
                var m = new M4 { M = new double[4, 4] };
                for (int i = 0; i < 4; i++) m.M[i, i] = 1;
                return m;
            }
        }

        public static M4 operator *(M4 a, M4 b)
        {
            var r = new M4 { M = new double[4, 4] };
            for (int i = 0; i < 4; i++)
                for (int j = 0; j < 4; j++)
                {
                    double s = 0;
                    for (int k = 0; k < 4; k++) s += a.M[i, k] * b.M[k, j];
                    r.M[i, j] = s;
                }
            return r;
        }

        public static M4 Translation(V3 t)
        {
            var m = Identity;
            m.M[0, 3] = t.X; m.M[1, 3] = t.Y; m.M[2, 3] = t.Z;
            return m;
        }

        public static M4 Scale(V3 s)
        {
            var m = Identity;
            m.M[0, 0] = s.X; m.M[1, 1] = s.Y; m.M[2, 2] = s.Z;
            return m;
        }

        public static M4 Rotation(Quat q)
        {
            q = q.Normalized;
            double x = q.X, y = q.Y, z = q.Z, w = q.W;
            var m = Identity;
            m.M[0, 0] = 1 - 2 * (y * y + z * z); m.M[0, 1] = 2 * (x * y - z * w); m.M[0, 2] = 2 * (x * z + y * w);
            m.M[1, 0] = 2 * (x * y + z * w); m.M[1, 1] = 1 - 2 * (x * x + z * z); m.M[1, 2] = 2 * (y * z - x * w);
            m.M[2, 0] = 2 * (x * z - y * w); m.M[2, 1] = 2 * (y * z + x * w); m.M[2, 2] = 1 - 2 * (x * x + y * y);
            return m;
        }

        public static M4 TRS(V3 t, Quat r, V3 s) => Translation(t) * Rotation(r) * Scale(s);

        public V3 MultiplyPoint(V3 p) => new V3(
            (float)(M[0, 0] * p.X + M[0, 1] * p.Y + M[0, 2] * p.Z + M[0, 3]),
            (float)(M[1, 0] * p.X + M[1, 1] * p.Y + M[1, 2] * p.Z + M[1, 3]),
            (float)(M[2, 0] * p.X + M[2, 1] * p.Y + M[2, 2] * p.Z + M[2, 3]));

        public V3 MultiplyVector(V3 p) => new V3(
            (float)(M[0, 0] * p.X + M[0, 1] * p.Y + M[0, 2] * p.Z),
            (float)(M[1, 0] * p.X + M[1, 1] * p.Y + M[1, 2] * p.Z),
            (float)(M[2, 0] * p.X + M[2, 1] * p.Y + M[2, 2] * p.Z));

        /// <summary>Mirror X on both sides (S M S): converts a transform between Unity and right-handed space.</summary>
        public M4 MirrorX
        {
            get
            {
                var r = new M4 { M = (double[,])M.Clone() };
                for (int i = 0; i < 4; i++)
                    for (int j = 0; j < 4; j++)
                        if ((i == 0) != (j == 0)) r.M[i, j] = -r.M[i, j];
                return r;
            }
        }

        public M4 Inverse()
        {
            var a = (double[,])M.Clone();
            var inv = Identity.M;
            for (int c = 0; c < 4; c++)
            {
                int p = c;
                for (int r = c + 1; r < 4; r++) if (Math.Abs(a[r, c]) > Math.Abs(a[p, c])) p = r;
                if (Math.Abs(a[p, c]) < 1e-20) return Identity;
                for (int k = 0; k < 4; k++)
                {
                    double t = a[c, k]; a[c, k] = a[p, k]; a[p, k] = t;
                    t = inv[c, k]; inv[c, k] = inv[p, k]; inv[p, k] = t;
                }
                double d = a[c, c];
                for (int k = 0; k < 4; k++) { a[c, k] /= d; inv[c, k] /= d; }
                for (int r = 0; r < 4; r++)
                {
                    if (r == c) continue;
                    double f = a[r, c];
                    if (f == 0) continue;
                    for (int k = 0; k < 4; k++) { a[r, k] -= f * a[c, k]; inv[r, k] -= f * inv[c, k]; }
                }
            }
            return new M4 { M = inv };
        }

        /// <summary>Splits into translation, rotation and scale (shear is dropped).</summary>
        public void Decompose(out V3 t, out Quat r, out V3 s)
        {
            t = new V3((float)M[0, 3], (float)M[1, 3], (float)M[2, 3]);
            var c0 = new V3((float)M[0, 0], (float)M[1, 0], (float)M[2, 0]);
            var c1 = new V3((float)M[0, 1], (float)M[1, 1], (float)M[2, 1]);
            var c2 = new V3((float)M[0, 2], (float)M[1, 2], (float)M[2, 2]);
            float sx = c0.Length, sy = c1.Length, sz = c2.Length;
            // a mirrored matrix: put the flip on X
            double det = M[0, 0] * (M[1, 1] * M[2, 2] - M[1, 2] * M[2, 1]) - M[0, 1] * (M[1, 0] * M[2, 2] - M[1, 2] * M[2, 0])
                       + M[0, 2] * (M[1, 0] * M[2, 1] - M[1, 1] * M[2, 0]);
            if (det < 0) sx = -sx;
            s = new V3(sx, sy, sz);
            if (Math.Abs(sx) < 1e-12f || sy < 1e-12f || sz < 1e-12f) { r = Quat.Identity; return; }
            c0 = c0 * (1f / sx); c1 = c1 * (1f / sy); c2 = c2 * (1f / sz);
            double m00 = c0.X, m11 = c1.Y, m22 = c2.Z, tr = m00 + m11 + m22;
            double qw, qx, qy, qz;
            if (tr > 0)
            {
                double S = Math.Sqrt(tr + 1.0) * 2;
                qw = 0.25 * S; qx = (c1.Z - c2.Y) / S; qy = (c2.X - c0.Z) / S; qz = (c0.Y - c1.X) / S;
            }
            else if (m00 > m11 && m00 > m22)
            {
                double S = Math.Sqrt(1.0 + m00 - m11 - m22) * 2;
                qw = (c1.Z - c2.Y) / S; qx = 0.25 * S; qy = (c1.X + c0.Y) / S; qz = (c2.X + c0.Z) / S;
            }
            else if (m11 > m22)
            {
                double S = Math.Sqrt(1.0 + m11 - m00 - m22) * 2;
                qw = (c2.X - c0.Z) / S; qx = (c1.X + c0.Y) / S; qy = 0.25 * S; qz = (c2.Y + c1.Z) / S;
            }
            else
            {
                double S = Math.Sqrt(1.0 + m22 - m00 - m11) * 2;
                qw = (c0.Y - c1.X) / S; qx = (c2.X + c0.Z) / S; qy = (c2.Y + c1.Z) / S; qz = 0.25 * S;
            }
            r = new Quat((float)qx, (float)qy, (float)qz, (float)qw).Normalized;
        }

        /// <summary>Column-major 16 values (FBX and glTF order).</summary>
        public double[] ToColumnMajor()
        {
            var a = new double[16];
            for (int c = 0; c < 4; c++)
                for (int r = 0; r < 4; r++) a[c * 4 + r] = M[r, c];
            return a;
        }

        public static M4 FromColumnMajor(double[] a, int offset = 0)
        {
            var m = new M4 { M = new double[4, 4] };
            for (int c = 0; c < 4; c++)
                for (int r = 0; r < 4; r++) m.M[r, c] = a[offset + c * 4 + r];
            return m;
        }
    }

    // ------------------------------------------------------------------ scene

    public class SceneNode
    {
        public string Name;
        public int Parent = -1;
        public List<int> Children = new List<int>();
        public V3 T = V3.Zero;
        public Quat R = Quat.Identity;
        public V3 S = V3.One;
        public bool Active = true;
        /// <summary>Mesh drawn by this node (-1: none). For skinned meshes <see cref="Bones"/> is set.</summary>
        public int Mesh = -1;
        public List<int> Materials = new List<int>();
        /// <summary>Skinned meshes: the node of each bone, in the order the mesh's bone indices use (-1: missing).</summary>
        public int[] Bones;
    }

    public class MeshData
    {
        public string Name;
        public V3[] Positions;
        public V3[] Normals;   // may be null
        public V2[] Uv;        // may be null (Unity convention: V up)
        /// <summary>Triangle lists, one per sub-mesh (material slot). Unity winding (clockwise front).</summary>
        public List<int[]> SubMeshes = new List<int[]>();
        /// <summary>Per vertex: 4 bone indices and 4 weights (null for static meshes).</summary>
        public int[] BoneIndex;
        public float[] BoneWeight;
        /// <summary>Unity bind poses: bone world-to-local * mesh local-to-world at bind time.</summary>
        public M4[] BindPoses;
        /// <summary>Model files: the name of each bone (in bone-index order), to match a prefab's bone list.</summary>
        public string[] BoneNames;
        public bool Skinned => BoneIndex != null && BindPoses != null && BindPoses.Length > 0;
    }

    public class MaterialData
    {
        public string Name;
        /// <summary>Colour texture file (absolute path), or null.</summary>
        public string Texture;
        /// <summary>Separate alpha texture (Grim Soul's _AlphaR: alpha in the red channel), or null.</summary>
        public string AlphaTexture;
        /// <summary>Embedded image bytes when the texture has no file (FBX "Content").</summary>
        public byte[] TextureBytes;
        public float[] Color = { 1, 1, 1, 1 };
        public float Cutoff = 0.5f;
        public bool AlphaCut;
        /// <summary>Always-transparent shader (ghosts, glows, auras): the viewer draws it see-through, after solid parts.</summary>
        public bool Effect;
    }

    /// <summary>One animated node in a clip: keys baked at the clip's frame rate (any of T/R/S may be null).</summary>
    public class Track
    {
        public int Node;
        public float[] Times;
        public V3[] T;
        public Quat[] R;
        public V3[] S;
    }

    public class Clip
    {
        public string Name;
        public float Length;
        public float Fps = 30;
        public bool Loop;
        /// <summary>Humanoid (muscle) clip, solved to bone rotations with the Animator's Avatar.</summary>
        public bool Humanoid;
        /// <summary>FBX takes: time (s) in the file where the clip starts (its tracks' time 0).</summary>
        public float Start;
        public List<Track> Tracks = new List<Track>();
    }

    public class Scene
    {
        public string Name;
        public List<SceneNode> Nodes = new List<SceneNode>();
        public List<MeshData> Meshes = new List<MeshData>();
        public List<MaterialData> Materials = new List<MaterialData>();
        public List<Clip> Clips = new List<Clip>();
        /// <summary>Humanoid clips the controller uses that could not be played (no usable humanoid Avatar).</summary>
        public int HumanoidClips;
        /// <summary>Nodes with an Animator / Animation component, with the guid of their Avatar (null: none).</summary>
        public List<(int node, string avatarGuid)> AnimatorNodes = new List<(int, string)>();
        /// <summary>Guids of the model files and mesh assets the scene was built from.</summary>
        public HashSet<string> SourceGuids = new HashSet<string>();
        /// <summary>Set by the FBX importer: node 0 is a wrapper holding the file's axis conversion and unit scale.</summary>
        public bool FbxWrapper;
        public double FbxUnit = 1;
        public M4 FbxAxes = M4.Identity;

        public int AddNode(string name, int parent)
        {
            var n = new SceneNode { Name = name, Parent = parent };
            Nodes.Add(n);
            int i = Nodes.Count - 1;
            if (parent >= 0) Nodes[parent].Children.Add(i);
            return i;
        }

        public M4 Local(int i)
        {
            var n = Nodes[i];
            return M4.TRS(n.T, n.R, n.S);
        }

        /// <summary>World matrices of every node from their current T/R/S (parents always come before children).</summary>
        public M4[] WorldMatrices()
        {
            var w = new M4[Nodes.Count];
            for (int i = 0; i < Nodes.Count; i++)
                w[i] = Nodes[i].Parent >= 0 ? w[Nodes[i].Parent] * Local(i) : Local(i);
            return w;
        }

        /// <summary>Path from the root's children down, as Unity animation paths use ("Rig/Hips/Spine").</summary>
        public string PathOf(int i)
        {
            var parts = new List<string>();
            while (i >= 0 && Nodes[i].Parent >= 0) { parts.Add(Nodes[i].Name); i = Nodes[i].Parent; }
            parts.Reverse();
            return string.Join("/", parts);
        }

        /// <summary>Puts every node back at its rest T/R/S (saved by <see cref="SaveRest"/>).</summary>
        public void RestorePose(V3[] t, Quat[] r, V3[] s)
        {
            for (int i = 0; i < Nodes.Count; i++) { Nodes[i].T = t[i]; Nodes[i].R = r[i]; Nodes[i].S = s[i]; }
        }

        public void SaveRest(out V3[] t, out Quat[] r, out V3[] s)
        {
            t = new V3[Nodes.Count]; r = new Quat[Nodes.Count]; s = new V3[Nodes.Count];
            for (int i = 0; i < Nodes.Count; i++) { t[i] = Nodes[i].T; r[i] = Nodes[i].R; s[i] = Nodes[i].S; }
        }

        /// <summary>Poses the nodes for a clip at a time (linear between baked keys).</summary>
        public void Pose(Clip clip, float time)
        {
            foreach (var tr in clip.Tracks)
            {
                int n = tr.Times.Length;
                if (n == 0) continue;
                int k = 0;
                while (k < n - 1 && tr.Times[k + 1] <= time) k++;
                int k2 = Math.Min(k + 1, n - 1);
                float span = tr.Times[k2] - tr.Times[k];
                float f = span > 1e-6f ? Math.Max(0, Math.Min(1, (time - tr.Times[k]) / span)) : 0f;
                var node = Nodes[tr.Node];
                if (tr.T != null) node.T = V3.Lerp(tr.T[k], tr.T[k2], f);
                if (tr.R != null) node.R = Quat.Slerp(tr.R[k], tr.R[k2], f);
                if (tr.S != null) node.S = V3.Lerp(tr.S[k], tr.S[k2], f);
            }
        }
    }
}

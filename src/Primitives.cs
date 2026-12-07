using System;
using System.Collections.Generic;

namespace UnityModelTool
{
    /// <summary>
    /// Unity's built-in meshes (referenced as {fileID: N, guid: 0000000000000000e000000000000000}), generated with
    /// Unity's sizes: Cube 1 m, Sphere 1 m across, Cylinder and Capsule 2 m tall and 1 m across, Plane 10 x 10 m
    /// facing +Y, Quad 1 x 1 m facing -Z.
    /// </summary>
    public static class Primitives
    {
        static readonly Dictionary<long, MeshData> Cache = new Dictionary<long, MeshData>();

        public static MeshData ByFileId(long id)
        {
            lock (Cache)
            {
                if (Cache.TryGetValue(id, out var m)) return m;
                switch (id)
                {
                    case 10202: m = Cube(); break;
                    case 10206: m = Lathe("Cylinder", CylinderProfile(), 24); break;
                    case 10207: m = Lathe("Sphere", SphereProfile(0, 0.5f, 0.5f, -90, 90, 16), 24); break;
                    case 10208: m = Lathe("Capsule", CapsuleProfile(), 24); break;
                    case 10209: m = Plane(); break;
                    case 10210: m = Quad(); break;
                    default: m = null; break;
                }
                Cache[id] = m;
                return m;
            }
        }

        sealed class Builder
        {
            public readonly List<V3> P = new List<V3>(), N = new List<V3>();
            public readonly List<V2> Uv = new List<V2>();
            public readonly List<int> Tri = new List<int>();
            public int V(V3 p, V3 n, float u, float v) { P.Add(p); N.Add(n); Uv.Add(new V2(u, v)); return P.Count - 1; }

            /// <summary>Adds a triangle wound so its front faces along its vertex normals (Unity: cross(b-a, c-a) points out).</summary>
            public void T(int a, int b, int c)
            {
                V3 pa = P[a], e1 = P[b] - pa, e2 = P[c] - pa;
                V3 n = N[a] + N[b] + N[c];
                var cr = HumanAvatar.Cross(e1, e2);
                if (cr.X * cr.X + cr.Y * cr.Y + cr.Z * cr.Z < 1e-14f) return;   // degenerate (pole)
                if (cr.X * n.X + cr.Y * n.Y + cr.Z * n.Z >= 0) { Tri.Add(a); Tri.Add(b); Tri.Add(c); }
                else { Tri.Add(a); Tri.Add(c); Tri.Add(b); }
            }

            public MeshData Mesh(string name)
            {
                var m = new MeshData { Name = name, Positions = P.ToArray(), Normals = N.ToArray(), Uv = Uv.ToArray() };
                m.SubMeshes.Add(Tri.ToArray());
                return m;
            }
        }

        static MeshData Cube()
        {
            var b = new Builder();
            V3[] axes = { new V3(1, 0, 0), new V3(-1, 0, 0), new V3(0, 1, 0), new V3(0, -1, 0), new V3(0, 0, 1), new V3(0, 0, -1) };
            foreach (var n in axes)
            {
                // two in-plane directions for this face
                V3 u = Math.Abs(n.Y) > 0.5f ? new V3(1, 0, 0) : new V3(0, 1, 0);
                V3 v = HumanAvatar.Cross(n, u);
                int[] q = new int[4];
                for (int i = 0; i < 4; i++)
                {
                    float su = i == 1 || i == 2 ? 0.5f : -0.5f, sv = i >= 2 ? 0.5f : -0.5f;
                    q[i] = b.V(n * 0.5f + u * su + v * sv, n, su + 0.5f, sv + 0.5f);
                }
                b.T(q[0], q[1], q[2]); b.T(q[0], q[2], q[3]);
            }
            return b.Mesh("Cube");
        }

        static MeshData Plane()
        {
            var b = new Builder();
            const int n = 10;
            for (int z = 0; z <= n; z++)
                for (int x = 0; x <= n; x++)
                    b.V(new V3(5 - x, 0, 5 - z), new V3(0, 1, 0), x / (float)n, z / (float)n);
            for (int z = 0; z < n; z++)
                for (int x = 0; x < n; x++)
                {
                    int i = z * (n + 1) + x;
                    b.T(i, i + 1, i + n + 2); b.T(i, i + n + 2, i + n + 1);
                }
            return b.Mesh("Plane");
        }

        static MeshData Quad()
        {
            var b = new Builder();
            var nrm = new V3(0, 0, -1);
            int a = b.V(new V3(-0.5f, -0.5f, 0), nrm, 0, 0), c = b.V(new V3(0.5f, -0.5f, 0), nrm, 1, 0);
            int d = b.V(new V3(-0.5f, 0.5f, 0), nrm, 0, 1), e = b.V(new V3(0.5f, 0.5f, 0), nrm, 1, 1);
            b.T(a, e, c); b.T(e, a, d);
            return b.Mesh("Quad");
        }

        // ---- solids of revolution around Y: a profile of (radius, y, normal radial, normal y, v)

        struct ProfilePoint { public float R, Y, NR, NY, V; }

        static List<ProfilePoint> SphereProfile(float y0, float yOffset, float radius, float fromDeg, float toDeg, int steps)
        {
            var list = new List<ProfilePoint>();
            for (int i = 0; i <= steps; i++)
            {
                double a = (fromDeg + (toDeg - fromDeg) * i / steps) * Math.PI / 180;
                float c = (float)Math.Cos(a), s = (float)Math.Sin(a);
                list.Add(new ProfilePoint { R = radius * c, Y = y0 + radius * s * (yOffset / 0.5f), NR = c, NY = s, V = i / (float)steps });
            }
            return list;
        }

        static List<ProfilePoint> CapsuleProfile()
        {
            var list = new List<ProfilePoint>();
            foreach (var p in SphereProfile(-0.5f, 0.5f, 0.5f, -90, 0, 8)) list.Add(p);
            foreach (var p in SphereProfile(0.5f, 0.5f, 0.5f, 0, 90, 8)) list.Add(p);
            for (int i = 0; i < list.Count; i++) { var p = list[i]; p.V = (p.Y + 1) / 2; list[i] = p; }
            return list;
        }

        static List<ProfilePoint> CylinderProfile() => new List<ProfilePoint>
        {
            new ProfilePoint { R = 0.5f, Y = -1, NR = 1, NY = 0, V = 0 },
            new ProfilePoint { R = 0.5f, Y = 1, NR = 1, NY = 0, V = 1 },
        };

        static MeshData Lathe(string name, List<ProfilePoint> profile, int segments)
        {
            var b = new Builder();
            int ring = segments + 1;
            foreach (var p in profile)
                for (int s = 0; s <= segments; s++)
                {
                    double a = 2 * Math.PI * s / segments;
                    float c = (float)Math.Cos(a), sn = (float)Math.Sin(a);
                    b.V(new V3(p.R * c, p.Y, p.R * sn), new V3(p.NR * c, p.NY, p.NR * sn).Normalized, s / (float)segments, p.V);
                }
            for (int i = 0; i + 1 < profile.Count; i++)
                for (int s = 0; s < segments; s++)
                {
                    int a0 = i * ring + s, a1 = a0 + 1, b0 = a0 + ring, b1 = b0 + 1;
                    b.T(a0, a1, b1); b.T(a0, b1, b0);
                }
            if (name == "Cylinder")
                foreach (float y in new[] { -1f, 1f })
                {
                    var n = new V3(0, y, 0);
                    int center = b.V(new V3(0, y, 0), n, 0.5f, 0.5f);
                    int first = b.P.Count;
                    for (int s = 0; s <= segments; s++)
                    {
                        double a = 2 * Math.PI * s / segments;
                        float c = (float)Math.Cos(a), sn = (float)Math.Sin(a);
                        b.V(new V3(0.5f * c, y, 0.5f * sn), n, 0.5f + 0.5f * c, 0.5f + 0.5f * sn);
                    }
                    for (int s = 0; s < segments; s++) b.T(center, first + s, first + s + 1);
                }
            return b.Mesh(name);
        }
    }
}

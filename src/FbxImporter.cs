using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace UnityModelTool
{
    /// <summary>
    /// Reads an FBX file (binary or ASCII, any exporter: Blender, Maya, Max, Unity) into a <see cref="Scene"/> in Unity
    /// space. The file's axis system and unit go into an extra root node named after the file, as Unity's importer
    /// does; pivots/pre-rotations are folded into each node's transform; animations are baked at the file's frame rate.
    /// </summary>
    public static class FbxImporter
    {
        const double TicksPerSecond = 46186158000.0;

        sealed class Obj
        {
            public long Id;
            public string Name, Class, SubClass;
            public FbxNode Node;
            public Dictionary<string, FbxNode> Props = new Dictionary<string, FbxNode>();
        }

        sealed class Link { public long Child, Parent; public string Prop; public bool OP; }

        public static Scene Read(string path)
        {
            var top = FbxIO.Read(path);
            var objects = new Dictionary<long, Obj>();
            var objNode = top.FirstOrDefault(n => n.Name == "Objects");
            if (objNode == null) throw new InvalidDataException("not an FBX 7 file (no Objects section)");
            foreach (var n in objNode.Children)
            {
                var o = new Obj { Id = n.L(0), Name = CleanName(n.S(1)), SubClass = n.S(2), Class = n.Name, Node = n };
                var p70 = n.Child("Properties70") ?? n.Child("Properties60");
                if (p70 != null) foreach (var p in p70.Children) o.Props[p.S(0)] = p;
                objects[o.Id] = o;
            }
            var links = new List<Link>();
            var con = top.FirstOrDefault(n => n.Name == "Connections");
            if (con != null)
                foreach (var c in con.Children)
                    if (c.Name == "C" || c.Name == "Connect")
                        links.Add(new Link { OP = c.S(0) == "OP", Child = c.L(1), Parent = c.L(2), Prop = c.Props.Count > 3 ? c.S(3) : null });

            IEnumerable<Obj> ChildrenOf(long id, string cls) =>
                links.Where(l => l.Parent == id && objects.ContainsKey(l.Child)).Select(l => objects[l.Child]).Where(o => cls == null || o.Class == cls);
            IEnumerable<Obj> ParentsOf(long id, string cls) =>
                links.Where(l => l.Child == id && objects.ContainsKey(l.Parent)).Select(l => objects[l.Parent]).Where(o => cls == null || o.Class == cls);

            // ---- global settings
            var gs = top.FirstOrDefault(n => n.Name == "GlobalSettings");
            var g = new Dictionary<string, FbxNode>();
            var gp = gs?.Child("Properties70");
            if (gp != null) foreach (var p in gp.Children) g[p.S(0)] = p;
            int GInt(string k, int d) => g.TryGetValue(k, out var p) ? (int)p.L(4) : d;
            double GDbl(string k, double d) => g.TryGetValue(k, out var p) ? p.D(4) : d;
            double unit = GDbl("UnitScaleFactor", 1.0) / 100.0;
            if (unit <= 0) unit = 0.01;
            M4 axes = AxisMatrix(GInt("UpAxis", 1), GInt("UpAxisSign", 1), GInt("FrontAxis", 2), GInt("FrontAxisSign", 1),
                                 GInt("CoordAxis", 0), GInt("CoordAxisSign", 1));
            double fps = FrameRate(GInt("TimeMode", 0), GDbl("CustomFrameRate", 30));

            var scene = new Scene { Name = Path.GetFileNameWithoutExtension(path) };
            var models = objects.Values.Where(o => o.Class == "Model").ToList();
            var tops = models.Where(m => !ParentsOf(m.Id, "Model").Any()).ToList();
            // one top model in a Y-up metre file: it is the root itself (no wrapper node, as the file came from Unity)
            bool plain = tops.Count == 1 && Math.Abs(unit - 1) < 1e-6 && IsIdentity(axes);
            int root = -1;
            scene.FbxWrapper = !plain;
            scene.FbxUnit = unit;
            scene.FbxAxes = axes;
            if (!plain)
            {
                root = scene.AddNode(scene.Name, -1);
                SetFromFbxMatrix(scene.Nodes[root], axes * M4.Scale(new V3((float)unit, (float)unit, (float)unit)));
            }

            // ---- models, parents first
            var nodeOf = new Dictionary<long, int>();
            void AddModel(Obj m, int parent)
            {
                if (nodeOf.ContainsKey(m.Id)) return;
                int i = scene.AddNode(m.Name, parent);
                nodeOf[m.Id] = i;
                SetFromFbxMatrix(scene.Nodes[i], LocalMatrix(m, null));
                if (m.Props.TryGetValue("Visibility", out var vis) && vis.D(4) == 0) scene.Nodes[i].Active = false;
                foreach (var c in ChildrenOf(m.Id, "Model")) AddModel(c, i);
            }
            foreach (var m in tops) AddModel(m, root);
            if (root < 0 && scene.Nodes.Count > 0) root = 0;
            foreach (var m in models) AddModel(m, root); // any left (cycles): under the root
            if (scene.Nodes.Count == 0) scene.AddNode(scene.Name, -1);
            if (root < 0) root = 0;

            // ---- materials (shared across models)
            var matIndex = new Dictionary<long, int>();
            int MaterialOf(Obj mat)
            {
                if (matIndex.TryGetValue(mat.Id, out int mi)) return mi;
                var md = new MaterialData { Name = mat.Name };
                if (mat.Props.TryGetValue("DiffuseColor", out var dc) || mat.Props.TryGetValue("Diffuse", out dc))
                    md.Color = new[] { (float)dc.D(4), (float)dc.D(5), (float)dc.D(6), 1f };
                var texLinks = links.Where(l => l.Parent == mat.Id && objects.ContainsKey(l.Child) && objects[l.Child].Class == "Texture").ToList();
                var diffuse = texLinks.FirstOrDefault(l => l.Prop == "DiffuseColor") ?? texLinks.FirstOrDefault(l => l.Prop != null && l.Prop.ToLowerInvariant().Contains("color")) ?? texLinks.FirstOrDefault();
                if (diffuse != null)
                {
                    var tex = objects[diffuse.Child];
                    ResolveTexture(tex, ChildrenOf(tex.Id, "Video").FirstOrDefault(), path, md);
                    md.AlphaCut = texLinks.Any(l => l.Prop == "TransparentColor" || l.Prop == "TransparencyFactor");
                }
                scene.Materials.Add(md);
                matIndex[mat.Id] = scene.Materials.Count - 1;
                return scene.Materials.Count - 1;
            }

            // ---- geometry
            foreach (var geo in objects.Values.Where(o => o.Class == "Geometry" && o.SubClass == "Mesh"))
            {
                foreach (var model in ParentsOf(geo.Id, "Model"))
                {
                    int node = nodeOf[model.Id];
                    var mats = links.Where(l => l.Parent == model.Id && objects.ContainsKey(l.Child) && objects[l.Child].Class == "Material")
                                    .Select(l => MaterialOf(objects[l.Child])).ToList();
                    var skin = ChildrenOf(geo.Id, "Deformer").FirstOrDefault(d => d.SubClass == "Skin");
                    var mesh = ReadGeometry(geo, model, skin, ChildrenOf, out int[] bones, nodeOf, mats.Count);
                    if (mesh == null) continue;
                    scene.Meshes.Add(mesh);
                    var sn = scene.Nodes[node];
                    if (sn.Mesh >= 0)
                    {
                        // a model with two geometries: hang the second on a child node
                        int extra = scene.AddNode(model.Name + "_" + mesh.Name, node);
                        sn = scene.Nodes[extra];
                    }
                    sn.Mesh = scene.Meshes.Count - 1;
                    sn.Materials = mats.Count > 0 ? mats : new List<int> { -1 };
                    if (mesh.Skinned) sn.Bones = bones;
                }
            }

            // ---- animation stacks
            foreach (var stack in objects.Values.Where(o => o.Class == "AnimationStack"))
            {
                var layer = ChildrenOf(stack.Id, "AnimationLayer").FirstOrDefault();
                if (layer == null) continue;
                var clip = ReadStack(stack, layer, links, objects, nodeOf, fps, scene);
                if (clip != null && clip.Tracks.Count > 0) scene.Clips.Add(clip);
            }
            return scene;
        }

        static bool IsIdentity(M4 m)
        {
            for (int r = 0; r < 4; r++)
                for (int c = 0; c < 4; c++)
                    if (Math.Abs(m.M[r, c] - (r == c ? 1 : 0)) > 1e-9) return false;
            return true;
        }

        static string CleanName(string s)
        {
            int z = s.IndexOf("\0\u0001", StringComparison.Ordinal);
            if (z >= 0) return s.Substring(0, z);
            int c = s.IndexOf("::", StringComparison.Ordinal);
            return c >= 0 ? s.Substring(c + 2) : s;
        }

        static double FrameRate(int mode, double custom)
        {
            switch (mode)
            {
                case 1: return 120; case 2: return 100; case 3: return 60; case 4: return 50; case 5: return 48;
                case 6: return 30; case 7: case 8: return 30; case 9: return 29.97; case 10: return 25; case 11: return 24;
                case 13: return 96; case 14: return 72; case 15: return 59.94; case 16: return 119.88;
                case 12: return custom > 0 ? custom : 30;
                default: return 30;
            }
        }

        /// <summary>Maps the file's axes onto Y up, Z front, X right (all in right-handed FBX space).</summary>
        static M4 AxisMatrix(int up, int upSign, int front, int frontSign, int coord, int coordSign)
        {
            if (up == 1 && upSign == 1 && front == 2 && frontSign == 1 && coord == 0 && coordSign == 1) return M4.Identity;
            if (up < 0 || up > 2 || front < 0 || front > 2 || coord < 0 || coord > 2 || up == front || up == coord || front == coord) return M4.Identity;
            // rows of the matrix: target X takes file coord axis, Y the up axis, Z the front axis
            var m = M4.Identity;
            for (int c = 0; c < 3; c++) { m.M[0, c] = 0; m.M[1, c] = 0; m.M[2, c] = 0; }
            m.M[0, coord] = coordSign >= 0 ? 1 : -1;
            m.M[1, up] = upSign >= 0 ? 1 : -1;
            m.M[2, front] = frontSign >= 0 ? 1 : -1;
            // a left-handed result would mirror the model: fix it by flipping the front axis
            double det = m.M[0, 0] * (m.M[1, 1] * m.M[2, 2] - m.M[1, 2] * m.M[2, 1]) - m.M[0, 1] * (m.M[1, 0] * m.M[2, 2] - m.M[1, 2] * m.M[2, 0])
                       + m.M[0, 2] * (m.M[1, 0] * m.M[2, 1] - m.M[1, 1] * m.M[2, 0]);
            if (det < 0) for (int c = 0; c < 3; c++) m.M[2, c] = -m.M[2, c];
            return m;
        }

        /// <summary>Converts an FBX-space local matrix into the node's Unity T/R/S.</summary>
        static void SetFromFbxMatrix(SceneNode n, M4 fbxLocal)
        {
            fbxLocal.MirrorX.Decompose(out V3 t, out Quat r, out V3 s);
            n.T = t; n.R = r; n.S = s;
        }

        static V3 Vec(Obj o, string name, V3 d, Dictionary<string, V3> over = null)
        {
            if (over != null && over.TryGetValue(name, out V3 v)) return v;
            return o.Props.TryGetValue(name, out var p) ? new V3((float)p.D(4), (float)p.D(5), (float)p.D(6)) : d;
        }

        /// <summary>
        /// FBX's full local transform: T * Roff * Rp * Rpre * R * Rpost^-1 * Rp^-1 * Soff * Sp * S * Sp^-1.
        /// <paramref name="over"/> replaces animated values (Lcl Translation / Rotation / Scaling).
        /// </summary>
        static M4 LocalMatrix(Obj m, Dictionary<string, V3> over)
        {
            int order = m.Props.TryGetValue("RotationOrder", out var ro) ? (int)ro.L(4) : 0;
            V3 t = Vec(m, "Lcl Translation", V3.Zero, over), r = Vec(m, "Lcl Rotation", V3.Zero, over), s = Vec(m, "Lcl Scaling", V3.One, over);
            V3 roff = Vec(m, "RotationOffset", V3.Zero), rp = Vec(m, "RotationPivot", V3.Zero);
            V3 pre = Vec(m, "PreRotation", V3.Zero), post = Vec(m, "PostRotation", V3.Zero);
            V3 soff = Vec(m, "ScalingOffset", V3.Zero), sp = Vec(m, "ScalingPivot", V3.Zero);
            bool rotActive = !m.Props.TryGetValue("RotationActive", out var ra) || ra.L(4) != 0;
            if (!m.Props.ContainsKey("RotationActive")) rotActive = true;
            M4 R = M4.Rotation(Quat.Euler(r.X, r.Y, r.Z, order));
            M4 Pre = rotActive ? M4.Rotation(Quat.Euler(pre.X, pre.Y, pre.Z, 0)) : M4.Identity;
            M4 Post = rotActive ? M4.Rotation(Quat.Euler(post.X, post.Y, post.Z, 0)) : M4.Identity;
            return M4.Translation(t) * M4.Translation(roff) * M4.Translation(rp) * Pre * R * Post.Inverse() * M4.Translation(rp * -1f)
                 * M4.Translation(soff) * M4.Translation(sp) * M4.Scale(s) * M4.Translation(sp * -1f);
        }

        static M4 GeometricMatrix(Obj m)
        {
            V3 t = Vec(m, "GeometricTranslation", V3.Zero), r = Vec(m, "GeometricRotation", V3.Zero), s = Vec(m, "GeometricScaling", V3.One);
            return M4.Translation(t) * M4.Rotation(Quat.Euler(r.X, r.Y, r.Z, 0)) * M4.Scale(s);
        }

        // ---------------------------------------------------------------- textures

        static void ResolveTexture(Obj tex, Obj video, string fbxPath, MaterialData md)
        {
            string dir = Path.GetDirectoryName(Path.GetFullPath(fbxPath));
            var names = new List<string>();
            foreach (var n in new[] { tex.Node, video?.Node })
            {
                if (n == null) continue;
                foreach (string key in new[] { "RelativeFilename", "FileName", "Filename" })
                {
                    var c = n.Child(key);
                    if (c != null && c.S(0).Length > 0) names.Add(c.S(0));
                }
            }
            if (video != null && video.Props.TryGetValue("Path", out var pp)) names.Add(pp.S(4));
            foreach (string raw in names)
            {
                string name = raw.Replace('/', Path.DirectorySeparatorChar).Replace('\\', Path.DirectorySeparatorChar);
                try
                {
                    string cand = Path.IsPathRooted(name) ? name : Path.Combine(dir, name);
                    if (File.Exists(cand)) { md.Texture = Path.GetFullPath(cand); return; }
                    string file = Path.GetFileName(name);
                    if (file.Length == 0) continue;
                    cand = Path.Combine(dir, file);
                    if (File.Exists(cand)) { md.Texture = cand; return; }
                    var found = Directory.EnumerateFiles(dir, file, SearchOption.AllDirectories).FirstOrDefault();
                    if (found != null) { md.Texture = found; return; }
                }
                catch (ArgumentException) { }
                catch (IOException) { }
            }
            // embedded image
            var content = video?.Node.Child("Content");
            if (content != null && content.P(0) is byte[] bytes && bytes.Length > 0)
            {
                md.TextureBytes = bytes;
                md.Texture = names.Count > 0 ? Path.GetFileName(names[0].Replace('\\', '/')) : tex.Name + ".png";
            }
        }

        // ---------------------------------------------------------------- geometry

        static MeshData ReadGeometry(Obj geo, Obj model, Obj skin, Func<long, string, IEnumerable<Obj>> childrenOf,
                                     out int[] bones, Dictionary<long, int> nodeOf, int materialCount)
        {
            bones = null;
            var n = geo.Node;
            var vNode = n.Child("Vertices");
            var pNode = n.Child("PolygonVertexIndex");
            if (vNode == null || pNode == null) return null;
            double[] cps = vNode.Doubles();
            int[] pvi = pNode.Ints();
            int cpCount = cps.Length / 3;
            M4 geom = GeometricMatrix(model);
            M4 geomNormal = geom.Inverse();
            // normals transform with the inverse transpose
            var nt = new M4 { M = new double[4, 4] };
            for (int r = 0; r < 4; r++) for (int c = 0; c < 4; c++) nt.M[r, c] = geomNormal.M[c, r];

            // polygons
            var polyStart = new List<int>();
            var cpOf = new int[pvi.Length];
            int ps = 0;
            for (int i = 0; i < pvi.Length; i++)
            {
                int v = pvi[i];
                if (i == ps) polyStart.Add(i);
                if (v < 0) { v = ~v; ps = i + 1; }
                cpOf[i] = v;
            }
            int polyCount = polyStart.Count;
            var polyOf = new int[pvi.Length];
            for (int p = 0; p < polyCount; p++)
            {
                int end = p + 1 < polyCount ? polyStart[p + 1] : pvi.Length;
                for (int i = polyStart[p]; i < end; i++) polyOf[i] = p;
            }

            double[] Layer(string element, string data, string index, int dim, int pv)
            {
                var le = n.All(element).FirstOrDefault();
                if (le == null) return null;
                var dn = le.Child(data);
                if (dn == null) return null;
                double[] values = dn.Doubles();
                string map = le.Child("MappingInformationType")?.S(0) ?? "ByPolygonVertex";
                string refType = le.Child("ReferenceInformationType")?.S(0) ?? "Direct";
                int[] idx = refType == "Direct" ? null : le.Child(index)?.Ints();
                var o = new double[pv * dim];
                for (int i = 0; i < pv; i++)
                {
                    int k;
                    switch (map)
                    {
                        case "ByPolygonVertex": k = i; break;
                        case "ByVertice": case "ByVertex": case "ByControlPoint": k = cpOf[i]; break;
                        case "ByPolygon": k = polyOf[i]; break;
                        default: k = 0; break; // AllSame
                    }
                    if (idx != null) k = k < idx.Length ? idx[k] : 0;
                    if (k < 0 || (k + 1) * dim > values.Length) continue;
                    for (int d = 0; d < dim; d++) o[i * dim + d] = values[k * dim + d];
                }
                return o;
            }

            double[] normals = Layer("LayerElementNormal", "Normals", "NormalsIndex", 3, pvi.Length)
                            ?? Layer("LayerElementNormal", "Normals", "NormalIndex", 3, pvi.Length);
            double[] uvs = Layer("LayerElementUV", "UV", "UVIndex", 2, pvi.Length);

            // per-polygon material slot
            int[] polyMat = new int[polyCount];
            var lm = n.All("LayerElementMaterial").FirstOrDefault();
            if (lm != null)
            {
                int[] m = lm.Child("Materials")?.Ints() ?? new int[0];
                string map = lm.Child("MappingInformationType")?.S(0) ?? "AllSame";
                for (int p = 0; p < polyCount; p++)
                    polyMat[p] = map == "AllSame" ? (m.Length > 0 ? m[0] : 0) : (p < m.Length ? m[p] : 0);
            }
            int subCount = Math.Max(1, Math.Max(materialCount, polyMat.Length > 0 ? polyMat.Max() + 1 : 1));

            // unique Unity vertices per (control point, normal, uv)
            var key = new Dictionary<(int, long, long, long, long, long), int>();
            var pos = new List<V3>();
            var nrm = new List<V3>();
            var uv = new List<V2>();
            var cpList = new List<int>();
            var unityIndex = new int[pvi.Length];
            for (int i = 0; i < pvi.Length; i++)
            {
                int cp = cpOf[i];
                V3 nn = normals != null ? new V3((float)normals[i * 3], (float)normals[i * 3 + 1], (float)normals[i * 3 + 2]) : V3.Zero;
                V2 tt = uvs != null ? new V2((float)uvs[i * 2], (float)uvs[i * 2 + 1]) : new V2(0, 0);
                var k = (cp, Q(nn.X), Q(nn.Y), Q(nn.Z), Q(tt.X), Q(tt.Y));
                if (!key.TryGetValue(k, out int vi))
                {
                    vi = pos.Count;
                    key[k] = vi;
                    V3 p = cp * 3 + 2 < cps.Length ? new V3((float)cps[cp * 3], (float)cps[cp * 3 + 1], (float)cps[cp * 3 + 2]) : V3.Zero;
                    pos.Add(geom.MultiplyPoint(p).MirrorX);
                    nrm.Add(nt.MultiplyVector(nn).Normalized.MirrorX);
                    uv.Add(tt);
                    cpList.Add(cp);
                }
                unityIndex[i] = vi;
            }

            var mesh = new MeshData { Name = geo.Name.Length > 0 ? geo.Name : model.Name, Positions = pos.ToArray() };
            if (normals != null) mesh.Normals = nrm.ToArray();
            if (uvs != null) mesh.Uv = uv.ToArray();
            var subs = new List<int>[subCount];
            for (int s = 0; s < subCount; s++) subs[s] = new List<int>();
            for (int p = 0; p < polyCount; p++)
            {
                int start = polyStart[p], end = p + 1 < polyCount ? polyStart[p + 1] : pvi.Length;
                int sm = Math.Max(0, Math.Min(subCount - 1, polyMat[p]));
                for (int i = start + 1; i + 1 < end; i++)
                {
                    // FBX counter-clockwise -> Unity clockwise after the X mirror
                    subs[sm].Add(unityIndex[start]);
                    subs[sm].Add(unityIndex[i + 1]);
                    subs[sm].Add(unityIndex[i]);
                }
            }
            foreach (var s in subs) mesh.SubMeshes.Add(s.ToArray());

            // ---- skin
            if (skin != null)
            {
                var clusters = childrenOf(skin.Id, "Deformer").Where(c => c.SubClass == "Cluster").ToList();
                var boneList = new List<int>();
                var binds = new List<M4>();
                var cpWeights = new List<(int bone, float w)>[cpCount];
                foreach (var cl in clusters)
                {
                    var boneModel = childrenOf(cl.Id, "Model").FirstOrDefault();
                    if (boneModel == null || !nodeOf.TryGetValue(boneModel.Id, out int bn)) continue;
                    int bi = boneList.Count;
                    boneList.Add(bn);
                    double[] tl = cl.Node.Child("TransformLink")?.Doubles();
                    double[] tm = cl.Node.Child("Transform")?.Doubles();
                    // in the file, Transform already is inverse(bone at bind) * mesh at bind: Unity's bind pose
                    // (the SDK's GetTransformMatrix returns TransformLink * Transform, the mesh's world matrix)
                    M4 link = tl != null && tl.Length >= 16 ? M4.FromColumnMajor(tl) : M4.Identity;
                    M4 bind = tm != null && tm.Length >= 16 ? M4.FromColumnMajor(tm) : link.Inverse();
                    binds.Add(bind.MirrorX);
                    int[] idx = cl.Node.Child("Indexes")?.Ints() ?? new int[0];
                    double[] w = cl.Node.Child("Weights")?.Doubles() ?? new double[0];
                    for (int k = 0; k < idx.Length && k < w.Length; k++)
                    {
                        int cp = idx[k];
                        if (cp < 0 || cp >= cpCount || w[k] <= 0) continue;
                        (cpWeights[cp] ?? (cpWeights[cp] = new List<(int, float)>())).Add((bi, (float)w[k]));
                    }
                }
                if (boneList.Count > 0)
                {
                    bones = boneList.ToArray();
                    mesh.BindPoses = binds.ToArray();
                    int vc = pos.Count;
                    mesh.BoneIndex = new int[vc * 4];
                    mesh.BoneWeight = new float[vc * 4];
                    for (int v = 0; v < vc; v++)
                    {
                        var list = cpWeights[cpList[v]];
                        if (list == null) { mesh.BoneWeight[v * 4] = 1; continue; }
                        var top = list.OrderByDescending(x => x.w).Take(4).ToList();
                        float sum = top.Sum(x => x.w);
                        for (int k = 0; k < top.Count; k++)
                        {
                            mesh.BoneIndex[v * 4 + k] = top[k].bone;
                            mesh.BoneWeight[v * 4 + k] = sum > 0 ? top[k].w / sum : 0;
                        }
                    }
                }
            }
            return mesh;
        }

        static long Q(float v) => (long)Math.Round(v * 100000.0);

        // ---------------------------------------------------------------- animation

        sealed class FCurve
        {
            public double[] T; // seconds
            public float[] V;
            public bool[] Step;

            public float Eval(double t)
            {
                if (T.Length == 0) return 0;
                if (t <= T[0]) return V[0];
                if (t >= T[T.Length - 1]) return V[V.Length - 1];
                int lo = 0, hi = T.Length - 1;
                while (hi - lo > 1)
                {
                    int mid = (lo + hi) / 2;
                    if (T[mid] <= t) lo = mid; else hi = mid;
                }
                if (Step[lo]) return V[lo];
                double f = (t - T[lo]) / Math.Max(1e-9, T[hi] - T[lo]);
                return (float)(V[lo] + (V[hi] - V[lo]) * f);
            }
        }

        static Clip ReadStack(Obj stack, Obj layer, List<Link> links, Dictionary<long, Obj> objects, Dictionary<long, int> nodeOf, double fps, Scene scene)
        {
            // curve nodes of this layer -> (model, property) -> component curves
            var anim = new Dictionary<long, Dictionary<string, (FCurve[] c, V3 def)>>();
            double tMin = double.MaxValue, tMax = double.MinValue;
            foreach (var l in links.Where(x => x.Parent == layer.Id && objects.ContainsKey(x.Child)))
            {
                var cn = objects[l.Child];
                if (cn.Class != "AnimationCurveNode") continue;
                var target = links.FirstOrDefault(x => x.Child == cn.Id && x.OP && objects.ContainsKey(x.Parent) && objects[x.Parent].Class == "Model");
                if (target == null || (target.Prop != "Lcl Translation" && target.Prop != "Lcl Rotation" && target.Prop != "Lcl Scaling")) continue;
                var curves = new FCurve[3];
                var def = new V3(
                    cn.Props.TryGetValue("d|X", out var dx) ? (float)dx.D(4) : float.NaN,
                    cn.Props.TryGetValue("d|Y", out var dy) ? (float)dy.D(4) : float.NaN,
                    cn.Props.TryGetValue("d|Z", out var dz) ? (float)dz.D(4) : float.NaN);
                foreach (var cl in links.Where(x => x.Parent == cn.Id && objects.ContainsKey(x.Child) && objects[x.Child].Class == "AnimationCurve"))
                {
                    int axis = cl.Prop == "d|X" || cl.Prop == "X" ? 0 : cl.Prop == "d|Y" || cl.Prop == "Y" ? 1 : cl.Prop == "d|Z" || cl.Prop == "Z" ? 2 : -1;
                    if (axis < 0) continue;
                    var cv = ReadCurve(objects[cl.Child].Node);
                    if (cv == null) continue;
                    curves[axis] = cv;
                    tMin = Math.Min(tMin, cv.T[0]);
                    tMax = Math.Max(tMax, cv.T[cv.T.Length - 1]);
                }
                if (curves.All(c => c == null)) continue;
                if (!anim.TryGetValue(target.Parent, out var props)) anim[target.Parent] = props = new Dictionary<string, (FCurve[], V3)>();
                props[target.Prop] = (curves, def);
            }
            if (anim.Count == 0) return null;

            double start = tMin, stop = tMax;
            if (stack.Props.TryGetValue("LocalStart", out var ls) && stack.Props.TryGetValue("LocalStop", out var le) && le.L(4) > ls.L(4))
            {
                start = ls.L(4) / TicksPerSecond;
                stop = le.L(4) / TicksPerSecond;
            }
            var clip = new Clip { Name = stack.Name, Fps = (float)fps, Length = (float)Math.Max(0, stop - start), Start = (float)start };
            int frames = Math.Max(2, (int)Math.Ceiling(clip.Length * fps - 1e-4) + 1);

            foreach (var kv in anim)
            {
                if (!nodeOf.TryGetValue(kv.Key, out int node)) continue;
                var model = objects[kv.Key];
                var tr = new Track { Node = node, Times = new float[frames], T = new V3[frames], R = new Quat[frames], S = new V3[frames] };
                var over = new Dictionary<string, V3>();
                for (int f = 0; f < frames; f++)
                {
                    double t = Math.Min(f / fps, clip.Length);
                    tr.Times[f] = (float)t;
                    over.Clear();
                    foreach (var p in kv.Value)
                    {
                        V3 baseV = Vec(model, p.Key, p.Key == "Lcl Scaling" ? V3.One : V3.Zero);
                        var c = p.Value.c;
                        V3 d = p.Value.def;
                        float x = c[0] != null ? c[0].Eval(start + t) : float.IsNaN(d.X) ? baseV.X : d.X;
                        float y = c[1] != null ? c[1].Eval(start + t) : float.IsNaN(d.Y) ? baseV.Y : d.Y;
                        float z = c[2] != null ? c[2].Eval(start + t) : float.IsNaN(d.Z) ? baseV.Z : d.Z;
                        over[p.Key] = new V3(x, y, z);
                    }
                    LocalMatrix(model, over).MirrorX.Decompose(out tr.T[f], out tr.R[f], out tr.S[f]);
                    if (f > 0 && Quat.Dot(tr.R[f - 1], tr.R[f]) < 0) tr.R[f] = tr.R[f].Negated;
                }
                clip.Tracks.Add(tr);
            }
            return clip;
        }

        static FCurve ReadCurve(FbxNode n)
        {
            long[] times = n.Child("KeyTime")?.Longs();
            var vn = n.Child("KeyValueFloat") ?? n.Child("KeyValueDouble") ?? n.Child("KeyValue");
            if (times == null || vn == null || times.Length == 0) return null;
            double[] vals = vn.Doubles();
            int count = Math.Min(times.Length, vals.Length);
            var c = new FCurve { T = new double[count], V = new float[count], Step = new bool[count] };
            for (int i = 0; i < count; i++) { c.T[i] = times[i] / TicksPerSecond; c.V[i] = (float)vals[i]; }
            // interpolation flags are stored per attribute; KeyAttrRefCount says how many keys share each one
            int[] flags = n.Child("KeyAttrFlags")?.Ints();
            int[] refs = n.Child("KeyAttrRefCount")?.Ints();
            if (flags != null && refs != null)
            {
                int k = 0;
                for (int a = 0; a < flags.Length && a < refs.Length; a++)
                    for (int r = 0; r < refs[a] && k < count; r++, k++) c.Step[k] = (flags[a] & 0x2) != 0;
            }
            return c;
        }
    }
}

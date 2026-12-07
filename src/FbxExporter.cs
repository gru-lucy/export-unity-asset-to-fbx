using System;
using System.Collections.Generic;
using System.Linq;

namespace UnityModelTool
{
    /// <summary>
    /// Writes a <see cref="Scene"/> as a binary FBX 7.4 file: node hierarchy (bones as LimbNodes), meshes with normals,
    /// UVs and material slots, skin clusters + bind pose, materials with their texture files and one animation stack
    /// per clip. The file is Y-up, right-handed, 1 unit = 1 metre: Unity, Blender and Maya import it at the right size.
    /// </summary>
    public static class FbxExporter
    {
        const long TicksPerSecond = 46186158000L;

        /// <param name="textureFile">Gives the texture file (path relative to the .fbx) to use for a material, or null.</param>
        public static void Write(Scene scene, string path, Func<int, string> textureFile)
        {
            new Builder(scene, textureFile, path).Write();
        }

        sealed class Builder
        {
            readonly Scene _s;
            readonly Func<int, string> _textureFile;
            readonly string _path;
            long _nextId = 1000000;
            readonly FbxNode _objects = new FbxNode("Objects");
            readonly FbxNode _connections = new FbxNode("Connections");
            readonly Dictionary<string, int> _counts = new Dictionary<string, int>();
            long[] _modelId;
            readonly Dictionary<int, long> _materialId = new Dictionary<int, long>();
            long _defaultMaterial;

            public Builder(Scene s, Func<int, string> textureFile, string path)
            {
                _s = s;
                _textureFile = textureFile;
                _path = path;
            }

            long Id() => _nextId++;

            void Count(string type) { _counts.TryGetValue(type, out int c); _counts[type] = c + 1; }

            void OO(long child, long parent) => _connections.Add("C", "OO", child, parent);
            void OP(long child, long parent, string prop) => _connections.Add("C", "OP", child, parent, prop);

            static FbxNode P(string name, string type, string label, string flags, params object[] values)
            {
                var n = new FbxNode("P", name, type, label, flags);
                n.Props.AddRange(values);
                return n;
            }

            public void Write()
            {
                var world = _s.WorldMatrices();
                var isBone = new bool[_s.Nodes.Count];
                foreach (var n in _s.Nodes)
                    if (n.Bones != null)
                        foreach (int b in n.Bones) if (b >= 0) isBone[b] = true;

                // ---- models
                _modelId = new long[_s.Nodes.Count];
                for (int i = 0; i < _s.Nodes.Count; i++)
                {
                    var n = _s.Nodes[i];
                    long id = _modelId[i] = Id();
                    string kind = n.Mesh >= 0 ? "Mesh" : isBone[i] ? "LimbNode" : "Null";
                    var m = _objects.Add("Model", id, n.Name + "\0\u0001Model", kind);
                    m.Add("Version", 232);
                    var props = m.Add("Properties70");
                    V3 t = n.T.MirrorX;
                    V3 r = n.R.MirrorX.ToEulerXYZ(V3.Zero);
                    props.Add(P("RotationActive", "bool", "", "", 1));
                    props.Add(P("InheritType", "enum", "", "", 1));
                    props.Add(P("ScalingMax", "Vector3D", "Vector", "", 0.0, 0.0, 0.0));
                    props.Add(P("DefaultAttributeIndex", "int", "Integer", "", 0));
                    props.Add(P("Lcl Translation", "Lcl Translation", "", "A", (double)t.X, (double)t.Y, (double)t.Z));
                    props.Add(P("Lcl Rotation", "Lcl Rotation", "", "A", (double)r.X, (double)r.Y, (double)r.Z));
                    props.Add(P("Lcl Scaling", "Lcl Scaling", "", "A", (double)n.S.X, (double)n.S.Y, (double)n.S.Z));
                    if (!n.Active) props.Add(P("Visibility", "Visibility", "", "A", 0.0));
                    m.Add("MultiLayer", 0);
                    m.Add("MultiTake", 0);
                    m.Add("Shading", true);
                    m.Add("Culling", "CullingOff");
                    Count("Model");
                    OO(id, n.Parent >= 0 ? _modelId[n.Parent] : 0);

                    if (kind != "Mesh")
                    {
                        long attr = Id();
                        var a = _objects.Add("NodeAttribute", attr, n.Name + "\0\u0001NodeAttribute", kind);
                        if (kind == "LimbNode")
                        {
                            a.Add("Properties70").Add(P("Size", "double", "Number", "", 3.0));
                            a.Add("TypeFlags", "Skeleton");
                        }
                        else a.Add("TypeFlags", "Null");
                        Count("NodeAttribute");
                        OO(attr, id);
                    }
                }

                // ---- meshes, materials, skins
                for (int i = 0; i < _s.Nodes.Count; i++)
                    if (_s.Nodes[i].Mesh >= 0) AddMesh(i, world);

                // ---- animations
                var stacks = new List<(string name, long stop)>();
                foreach (var clip in _s.Clips) stacks.Add(AddClip(clip));

                // ---- file
                var top = new List<FbxNode>();
                var header = new FbxNode("FBXHeaderExtension");
                header.Add("FBXHeaderVersion", 1003);
                header.Add("FBXVersion", FbxIO.Version);
                header.Add("EncryptionType", 0);
                var ts = header.Add("CreationTimeStamp");
                var now = DateTime.Now;
                ts.Add("Version", 1000); ts.Add("Year", now.Year); ts.Add("Month", now.Month); ts.Add("Day", now.Day);
                ts.Add("Hour", now.Hour); ts.Add("Minute", now.Minute); ts.Add("Second", now.Second); ts.Add("Millisecond", 0);
                header.Add("Creator", "Unity Model Tool");
                top.Add(header);
                top.Add(new FbxNode("FileId", FbxIO.FileIdBytes));
                top.Add(new FbxNode("CreationTime", FbxIO.CreationTime));
                top.Add(new FbxNode("Creator", "Unity Model Tool"));

                var gs = new FbxNode("GlobalSettings");
                gs.Add("Version", 1000);
                var gp = gs.Add("Properties70");
                gp.Add(P("UpAxis", "int", "Integer", "", 1));
                gp.Add(P("UpAxisSign", "int", "Integer", "", 1));
                gp.Add(P("FrontAxis", "int", "Integer", "", 2));
                gp.Add(P("FrontAxisSign", "int", "Integer", "", 1));
                gp.Add(P("CoordAxis", "int", "Integer", "", 0));
                gp.Add(P("CoordAxisSign", "int", "Integer", "", 1));
                gp.Add(P("OriginalUpAxis", "int", "Integer", "", 1));
                gp.Add(P("OriginalUpAxisSign", "int", "Integer", "", 1));
                gp.Add(P("UnitScaleFactor", "double", "Number", "", 100.0));
                gp.Add(P("OriginalUnitScaleFactor", "double", "Number", "", 100.0));
                gp.Add(P("AmbientColor", "ColorRGB", "Color", "", 0.0, 0.0, 0.0));
                gp.Add(P("DefaultCamera", "KString", "", "", "Producer Perspective"));
                gp.Add(P("TimeMode", "enum", "", "", 6));
                gp.Add(P("TimeProtocol", "enum", "", "", 2));
                gp.Add(P("SnapOnFrameMode", "enum", "", "", 0));
                gp.Add(P("TimeSpanStart", "KTime", "Time", "", 0L));
                gp.Add(P("TimeSpanStop", "KTime", "Time", "", stacks.Count > 0 ? stacks.Max(x => x.stop) : TicksPerSecond));
                gp.Add(P("CustomFrameRate", "double", "Number", "", 30.0));
                top.Add(gs);

                var docs = new FbxNode("Documents");
                docs.Add("Count", 1);
                var doc = docs.Add("Document", Id(), "Scene", "Scene");
                var dp = doc.Add("Properties70");
                dp.Add(P("SourceObject", "object", "", ""));
                dp.Add(P("ActiveAnimStackName", "KString", "", "", stacks.Count > 0 ? stacks[0].name : ""));
                doc.Add("RootNode", 0L);
                top.Add(docs);
                top.Add(new FbxNode("References"));

                var defs = new FbxNode("Definitions");
                defs.Add("Version", 100);
                defs.Add("Count", _counts.Values.Sum() + 1);
                defs.Add("ObjectType", "GlobalSettings").Add("Count", 1);
                foreach (var kv in _counts) defs.Add("ObjectType", kv.Key).Add("Count", kv.Value);
                top.Add(defs);
                top.Add(_objects);
                top.Add(_connections);

                var takes = new FbxNode("Takes");
                takes.Add("Current", stacks.Count > 0 ? stacks[0].name : "");
                foreach (var st in stacks)
                {
                    var tk = takes.Add("Take", st.name);
                    tk.Add("FileName", st.name + ".tak");
                    tk.Add("LocalTime", 0L, st.stop);
                    tk.Add("ReferenceTime", 0L, st.stop);
                }
                top.Add(takes);
                FbxIO.WriteBinary(_path, top);
            }

            // ---------------------------------------------------------------- mesh

            void AddMesh(int nodeIndex, M4[] world)
            {
                var node = _s.Nodes[nodeIndex];
                var mesh = _s.Meshes[node.Mesh];
                long gid = Id();
                var g = _objects.Add("Geometry", gid, mesh.Name + "\0\u0001Geometry", "Mesh");
                Count("Geometry");
                OO(gid, _modelId[nodeIndex]);

                int n = mesh.Positions.Length;
                var verts = new double[n * 3];
                for (int v = 0; v < n; v++)
                {
                    V3 p = mesh.Positions[v].MirrorX;
                    verts[v * 3] = p.X; verts[v * 3 + 1] = p.Y; verts[v * 3 + 2] = p.Z;
                }

                // unique materials in slot order; each sub-mesh points at its slot's entry
                var used = new List<long>();
                var subToMat = new int[mesh.SubMeshes.Count];
                for (int sm = 0; sm < mesh.SubMeshes.Count; sm++)
                {
                    int slot = node.Materials.Count == 0 ? -1 : node.Materials[Math.Min(sm, node.Materials.Count - 1)];
                    long mid = MaterialId(slot);
                    int at = used.IndexOf(mid);
                    if (at < 0) { used.Add(mid); at = used.Count - 1; }
                    subToMat[sm] = at;
                }
                foreach (long mid in used) OO(mid, _modelId[nodeIndex]);

                var poly = new List<int>();
                var polyMat = new List<int>();
                var normals = new List<double>();
                var uvIndex = new List<int>();
                for (int sm = 0; sm < mesh.SubMeshes.Count; sm++)
                {
                    int[] tri = mesh.SubMeshes[sm];
                    for (int k = 0; k + 2 < tri.Length; k += 3)
                    {
                        // Unity winding is clockwise; mirroring X needs the opposite order
                        int a = tri[k], b = tri[k + 2], c = tri[k + 1];
                        poly.Add(a); poly.Add(b); poly.Add(-c - 1);
                        polyMat.Add(subToMat[sm]);
                        foreach (int v in new[] { a, b, c })
                        {
                            if (mesh.Normals != null)
                            {
                                V3 nn = mesh.Normals[v].MirrorX;
                                normals.Add(nn.X); normals.Add(nn.Y); normals.Add(nn.Z);
                            }
                            uvIndex.Add(v);
                        }
                    }
                }

                g.Add("Vertices", verts);
                g.Add("PolygonVertexIndex", poly.ToArray());
                g.Add("GeometryVersion", 124);
                var layer = new FbxNode("Layer", 0);
                layer.Add("Version", 100);
                if (mesh.Normals != null)
                {
                    var le = g.Add("LayerElementNormal", 0);
                    le.Add("Version", 101);
                    le.Add("Name", "");
                    le.Add("MappingInformationType", "ByPolygonVertex");
                    le.Add("ReferenceInformationType", "Direct");
                    le.Add("Normals", normals.ToArray());
                    var l = layer.Add("LayerElement");
                    l.Add("Type", "LayerElementNormal"); l.Add("TypedIndex", 0);
                }
                if (mesh.Uv != null)
                {
                    var uv = new double[n * 2];
                    for (int v = 0; v < n; v++) { uv[v * 2] = mesh.Uv[v].X; uv[v * 2 + 1] = mesh.Uv[v].Y; }
                    var le = g.Add("LayerElementUV", 0);
                    le.Add("Version", 101);
                    le.Add("Name", "UVMap");
                    le.Add("MappingInformationType", "ByPolygonVertex");
                    le.Add("ReferenceInformationType", "IndexToDirect");
                    le.Add("UV", uv);
                    le.Add("UVIndex", uvIndex.ToArray());
                    var l = layer.Add("LayerElement");
                    l.Add("Type", "LayerElementUV"); l.Add("TypedIndex", 0);
                }
                {
                    var le = g.Add("LayerElementMaterial", 0);
                    le.Add("Version", 101);
                    le.Add("Name", "");
                    bool same = polyMat.Distinct().Count() <= 1;
                    le.Add("MappingInformationType", same ? "AllSame" : "ByPolygon");
                    le.Add("ReferenceInformationType", "IndexToDirect");
                    le.Add("Materials", same ? new[] { 0 } : polyMat.ToArray());
                    var l = layer.Add("LayerElement");
                    l.Add("Type", "LayerElementMaterial"); l.Add("TypedIndex", 0);
                }
                g.Add(layer);

                if (mesh.Skinned && node.Bones != null) AddSkin(nodeIndex, mesh, gid, world);
            }

            void AddSkin(int nodeIndex, MeshData mesh, long geometry, M4[] world)
            {
                var node = _s.Nodes[nodeIndex];
                long skin = Id();
                var sk = _objects.Add("Deformer", skin, "\0\u0001Deformer", "Skin");
                sk.Add("Version", 101);
                sk.Add("Link_DeformAcuracy", 50.0);
                Count("Deformer");
                OO(skin, geometry);

                M4 meshWorld = world[nodeIndex];
                double[] meshMat = meshWorld.MirrorX.ToColumnMajor();
                var pose = new List<(long model, double[] m)> { (_modelId[nodeIndex], meshMat) };
                var poseNodes = new HashSet<long> { _modelId[nodeIndex] };

                int boneCount = Math.Min(node.Bones.Length, mesh.BindPoses.Length);
                var idx = new List<int>[boneCount];
                var wts = new List<double>[boneCount];
                for (int b = 0; b < boneCount; b++) { idx[b] = new List<int>(); wts[b] = new List<double>(); }
                for (int v = 0; v < mesh.Positions.Length; v++)
                    for (int k = 0; k < 4; k++)
                    {
                        int b = mesh.BoneIndex[v * 4 + k];
                        float w = mesh.BoneWeight[v * 4 + k];
                        if (w <= 0 || b < 0 || b >= boneCount) continue;
                        idx[b].Add(v);
                        wts[b].Add(w);
                    }

                for (int b = 0; b < boneCount; b++)
                {
                    int bone = node.Bones[b];
                    if (bone < 0) continue;
                    // the bone's world matrix when the mesh was bound: mesh world * inverse(bind pose)
                    M4 boneBind = meshWorld * mesh.BindPoses[b].Inverse();
                    double[] link = boneBind.MirrorX.ToColumnMajor();
                    long cl = Id();
                    var c = _objects.Add("Deformer", cl, _s.Nodes[bone].Name + "\0\u0001SubDeformer", "Cluster");
                    c.Add("Version", 100);
                    c.Add("UserData", "", "");
                    c.Add("Indexes", idx[b].ToArray());
                    c.Add("Weights", wts[b].ToArray());
                    // the file's Transform is inverse(bone at bind) * mesh at bind, i.e. the bind pose itself
                    c.Add("Transform", mesh.BindPoses[b].MirrorX.ToColumnMajor());
                    c.Add("TransformLink", link);
                    Count("Deformer");
                    OO(cl, skin);
                    OO(_modelId[bone], cl);
                    if (poseNodes.Add(_modelId[bone])) pose.Add((_modelId[bone], link));
                }

                long pid = Id();
                var p = _objects.Add("Pose", pid, node.Name + "_BindPose\0\u0001Pose", "BindPose");
                p.Add("Type", "BindPose");
                p.Add("Version", 100);
                p.Add("NbPoseNodes", pose.Count);
                foreach (var pn in pose)
                {
                    var x = p.Add("PoseNode");
                    x.Add("Node", pn.model);
                    x.Add("Matrix", pn.m);
                }
                Count("Pose");
            }

            long MaterialId(int index)
            {
                if (index < 0)
                {
                    if (_defaultMaterial == 0) _defaultMaterial = NewMaterial("Default", new float[] { 0.8f, 0.8f, 0.8f, 1 }, null, false);
                    return _defaultMaterial;
                }
                if (_materialId.TryGetValue(index, out long id)) return id;
                var m = _s.Materials[index];
                id = NewMaterial(m.Name, m.Color, _textureFile(index), m.AlphaCut);
                _materialId[index] = id;
                return id;
            }

            long NewMaterial(string name, float[] color, string texture, bool alpha)
            {
                long id = Id();
                var m = _objects.Add("Material", id, name + "\0\u0001Material", "");
                m.Add("Version", 102);
                m.Add("ShadingModel", "lambert");
                m.Add("MultiLayer", 0);
                var p = m.Add("Properties70");
                p.Add(P("DiffuseColor", "Color", "", "A", (double)color[0], (double)color[1], (double)color[2]));
                p.Add(P("DiffuseFactor", "Number", "", "A", 1.0));
                p.Add(P("Diffuse", "Vector3D", "Vector", "", (double)color[0], (double)color[1], (double)color[2]));
                Count("Material");
                if (texture != null)
                {
                    string abs = System.IO.Path.GetFullPath(System.IO.Path.Combine(System.IO.Path.GetDirectoryName(_path), texture));
                    string texName = System.IO.Path.GetFileNameWithoutExtension(texture);
                    long vid = Id();
                    var v = _objects.Add("Video", vid, texName + "\0\u0001Video", "Clip");
                    v.Add("Type", "Clip");
                    v.Add("Properties70").Add(P("Path", "KString", "XRefUrl", "", abs));
                    v.Add("UseMipMap", 0);
                    v.Add("Filename", abs);
                    v.Add("RelativeFilename", texture);
                    Count("Video");

                    long tid = Id();
                    var t = _objects.Add("Texture", tid, texName + "\0\u0001Texture", "");
                    t.Add("Type", "TextureVideoClip");
                    t.Add("Version", 202);
                    t.Add("TextureName", texName + "\0\u0001Texture");
                    var tp = t.Add("Properties70");
                    tp.Add(P("UseMaterial", "bool", "", "", 1));
                    if (alpha) tp.Add(P("AlphaSource", "enum", "", "", 2));
                    t.Add("Media", texName + "\0\u0001Video");
                    t.Add("FileName", abs);
                    t.Add("RelativeFilename", texture);
                    t.Add("ModelUVTranslation", 0.0, 0.0);
                    t.Add("ModelUVScaling", 1.0, 1.0);
                    t.Add("Texture_Alpha_Source", alpha ? "Alpha_Black" : "None");
                    t.Add("Cropping", 0, 0, 0, 0);
                    Count("Texture");
                    OO(vid, tid);
                    OP(tid, id, "DiffuseColor");
                    if (alpha) OP(tid, id, "TransparentColor");
                }
                return id;
            }

            // ---------------------------------------------------------------- animation

            (string, long) AddClip(Clip clip)
            {
                long stop = (long)Math.Round(clip.Length * TicksPerSecond);
                long sid = Id();
                var st = _objects.Add("AnimationStack", sid, clip.Name + "\0\u0001AnimStack", "");
                var sp = st.Add("Properties70");
                sp.Add(P("LocalStart", "KTime", "Time", "", 0L));
                sp.Add(P("LocalStop", "KTime", "Time", "", stop));
                sp.Add(P("ReferenceStart", "KTime", "Time", "", 0L));
                sp.Add(P("ReferenceStop", "KTime", "Time", "", stop));
                Count("AnimationStack");

                long lid = Id();
                _objects.Add("AnimationLayer", lid, "BaseLayer\0\u0001AnimLayer", "");
                Count("AnimationLayer");
                OO(lid, sid);

                foreach (var tr in clip.Tracks)
                {
                    long[] times = tr.Times.Select(t => (long)Math.Round(t * (double)TicksPerSecond)).ToArray();
                    long model = _modelId[tr.Node];
                    if (tr.T != null)
                        AddCurves(lid, model, "T", "Lcl Translation", times, tr.T.Select(v => v.MirrorX).ToArray());
                    if (tr.R != null)
                    {
                        var e = new V3[tr.R.Length];
                        V3 near = V3.Zero;
                        for (int k = 0; k < e.Length; k++) { e[k] = tr.R[k].MirrorX.ToEulerXYZ(near); near = e[k]; }
                        AddCurves(lid, model, "R", "Lcl Rotation", times, e);
                    }
                    if (tr.S != null) AddCurves(lid, model, "S", "Lcl Scaling", times, tr.S);
                }
                return (clip.Name, stop);
            }

            void AddCurves(long layer, long model, string kind, string prop, long[] times, V3[] values)
            {
                long cn = Id();
                var node = _objects.Add("AnimationCurveNode", cn, kind + "\0\u0001AnimCurveNode", "");
                var p = node.Add("Properties70");
                p.Add(P("d|X", "Number", "", "A", (double)values[0].X));
                p.Add(P("d|Y", "Number", "", "A", (double)values[0].Y));
                p.Add(P("d|Z", "Number", "", "A", (double)values[0].Z));
                Count("AnimationCurveNode");
                OO(cn, layer);
                OP(cn, model, prop);
                for (int axis = 0; axis < 3; axis++)
                {
                    var v = values.Select(x => axis == 0 ? x.X : axis == 1 ? x.Y : x.Z).ToArray();
                    long cid = Id();
                    var c = _objects.Add("AnimationCurve", cid, "\0\u0001AnimCurve", "");
                    c.Add("Default", (double)v[0]);
                    c.Add("KeyVer", 4008);
                    c.Add("KeyTime", times);
                    c.Add("KeyValueFloat", v);
                    c.Add("KeyAttrFlags", new[] { 0x00000104 }); // linear interpolation
                    c.Add("KeyAttrDataFloat", new[] { 0f, 0f, BitConverter.ToSingle(BitConverter.GetBytes(218434821), 0), 0f });
                    c.Add("KeyAttrRefCount", new[] { times.Length });
                    Count("AnimationCurve");
                    OP(cid, cn, axis == 0 ? "d|X" : axis == 1 ? "d|Y" : "d|Z");
                }
            }
        }
    }
}

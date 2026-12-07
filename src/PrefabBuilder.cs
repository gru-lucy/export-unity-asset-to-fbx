using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;

namespace UnityModelTool
{
    /// <summary>
    /// Reading prefabs and scenes in any project layout: the hierarchy can come from the file's own objects, from
    /// nested prefab instances and prefab variants (any depth), and from model files (FBX) placed as instances.
    /// Instance overrides (position, rotation, scale, name, active, materials, mesh, controller) are applied.
    ///
    /// How Unity links these (2018.3+ prefab format):
    /// - a PrefabInstance names its source (m_SourcePrefab) and lists m_Modifications on objects of the source, each
    ///   target being {fileID in the source asset, guid of the source asset};
    /// - the instance's objects exist in the outer file under fileID = (instance fileID XOR source fileID), and the ones
    ///   the outer file needs (to parent or add things to) are written as "stripped" stubs with that fileID;
    /// - model files have no YAML: their fileIDs map to object names in the model's .meta.
    /// </summary>
    public partial class UnityReader
    {
        const long IdMask = 0x7FFFFFFFFFFFFFFF;

        /// <summary>A node of the hierarchy being built (written to the Scene parents-first at the end).</summary>
        sealed class TNode
        {
            public string Name = "node";
            public V3 T = V3.Zero, S = V3.One;
            public Quat R = Quat.Identity;
            public bool Active = true;
            public int Parent = -1;
            public readonly List<int> Children = new List<int>();
            public Comp Comp;
        }

        /// <summary>A reference ({fileID, guid}) plus the file it was written in, for references without a GUID.</summary>
        struct Ref
        {
            public long FileId; public string Guid, File;
            public static Ref Of(YNode n, string file) => new Ref { FileId = n.FileId, Guid = n.Guid, File = file };
        }

        /// <summary>The renderer and animation components of a node.</summary>
        sealed class Comp
        {
            public bool Renderer, Skinned, Enabled = true;
            public Ref? Mesh;                       // Unity reference (wins over ModelMesh)
            public MeshData ModelMesh;              // mesh of a model-file instance
            public List<Ref?> Materials = new List<Ref?>();
            public List<MaterialData> ModelMaterials;
            public int[] Bones;                     // build-node indices, -1 missing
            public bool Animator, Animation;
            public Ref? Controller, Avatar;
            public List<Ref> Clips = new List<Ref>();
            public List<ClipRef> Picked;            // clips chosen by the user ("Add animations...")
            public List<ClipRef> Timeline = new List<ClipRef>();   // clips Timeline tracks play on this Animator
        }

        /// <summary>The objects of one instantiated asset: its fileIDs and its nested assets' (guid, fileID) -> node.</summary>
        sealed class Built
        {
            public readonly List<int> Roots = new List<int>();
            public readonly Dictionary<long, int> Local = new Dictionary<long, int>();
            public readonly Dictionary<(string, long), int> Deep = new Dictionary<(string, long), int>();
        }

        sealed class Build
        {
            public readonly List<TNode> Nodes = new List<TNode>();
            /// <summary>(asset guid, fileID) -> component kind ("Renderer", "Animator"...), to route m_Enabled overrides.</summary>
            public readonly Dictionary<(string, long), string> Kinds = new Dictionary<(string, long), string>();
            public string Name;
            /// <summary>Guids of the model files and mesh assets this prefab is built from (to find sibling prefabs).</summary>
            public readonly HashSet<string> Sources = new HashSet<string>();
            /// <summary>Timeline tracks bound to nodes: (.playable guid, track fileID, node).</summary>
            public readonly List<(string playable, long track, int node)> TimelineBindings = new List<(string, long, int)>();
            public int Add(TNode n) { Nodes.Add(n); return Nodes.Count - 1; }
            public Comp CompOf(int n) => Nodes[n].Comp ?? (Nodes[n].Comp = new Comp());
            public void SetParent(int child, int parent)
            {
                var c = Nodes[child];
                if (c.Parent >= 0) Nodes[c.Parent].Children.Remove(child);
                c.Parent = parent;
                if (parent >= 0) Nodes[parent].Children.Add(child);
            }
        }

        static bool IsYamlScene(string path) =>
            path.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".unity", StringComparison.OrdinalIgnoreCase);

        // ---------------------------------------------------------------- entry points

        /// <summary>Reads a .prefab or .unity scene (with nested prefabs and model instances) into a scene.</summary>
        public Scene ReadPrefab(string path)
        {
            var b = new Build { Name = Path.GetFileNameWithoutExtension(path) };
            string own = GuidOf(path);
            if (own != null) b.Sources.Add(own);
            var top = Instantiate(b, path, own, 0);
            if (top.Roots.Count == 0) throw new Exception("no root Transform");
            return Emit(b, top);
        }

        /// <summary>
        /// Reads a model file the way Unity imports it: its hierarchy, materials remapped to the project's .mat files,
        /// and the clips Unity cuts from its takes.
        /// </summary>
        public Scene ReadModelFile(string path)
        {
            var b = new Build { Name = Path.GetFileNameWithoutExtension(path) };
            var top = Instantiate(b, path, GuidOf(path), 0);
            var scene = Emit(b, top);
            var model = Model(path);
            var byName = NodeNames(scene, 0);
            foreach (var def in model.Clips())
            {
                var c = model.Cut(def);
                if (c != null) { Retarget(c, model, byName, 0, scene); if (c.Tracks.Count > 0) scene.Clips.Add(c); }
            }
            return scene;
        }

        string GuidOf(string path)
        {
            try
            {
                foreach (string l in File.ReadLines(path + ".meta").Take(4))
                    if (l.StartsWith("guid:", StringComparison.Ordinal)) return l.Substring(5).Trim();
            }
            catch (IOException) { }
            return "?" + path;
        }

        // ---------------------------------------------------------------- building

        Built Instantiate(Build b, string path, string guid, int depth)
        {
            if (depth > 10) throw new Exception("prefab nesting too deep (a prefab that contains itself?)");
            if (ModelAsset.IsModelFile(path)) { if (guid != null) b.Sources.Add(guid); return InstantiateModel(b, path, guid); }
            if (!IsYamlScene(path)) throw new Exception("not a prefab, scene or model file: " + Path.GetFileName(path));
            return InstantiateYaml(b, path, guid, depth);
        }

        Built InstantiateModel(Build b, string path, string guid)
        {
            var model = Model(path);
            var s = model.Scene;
            var res = new Built();
            var map = new int[s.Nodes.Count];
            for (int i = 0; i < s.Nodes.Count; i++)
            {
                var n = s.Nodes[i];
                map[i] = b.Add(new TNode { Name = n.Name, T = n.T, R = n.R, S = n.S, Active = n.Active });
                if (n.Parent >= 0) b.SetParent(map[i], map[n.Parent]);
                else res.Roots.Add(map[i]);
            }
            for (int i = 0; i < s.Nodes.Count; i++)
            {
                var n = s.Nodes[i];
                if (n.Mesh < 0) continue;
                var c = b.CompOf(map[i]);
                c.Renderer = true;
                c.ModelMesh = s.Meshes[n.Mesh];
                c.Skinned = n.Bones != null && c.ModelMesh.Skinned;
                c.ModelMaterials = n.Materials.Select(m => ModelMaterial(model, m)).ToList();
                if (c.Skinned) c.Bones = n.Bones.Select(x => x >= 0 ? map[x] : -1).ToArray();
            }
            // the model's fileIDs (from its .meta) -> nodes
            foreach (var kv in model.Ids)
            {
                int node = model.NodeOf(kv.Key);
                if (node < 0) continue;
                res.Local[kv.Key] = map[node];
                b.Kinds[(guid, kv.Key)] = KindOf(kv.Value.cls);
                if (kv.Value.cls == 95 || kv.Value.cls == 111) b.CompOf(map[node]).Animator = kv.Value.cls == 95;
            }
            if (!res.Local.ContainsKey(400000)) res.Local[400000] = map[0];   // legacy root transform id when the meta has no table
            foreach (var kv in res.Local) res.Deep[(guid, kv.Key)] = kv.Value;
            return res;
        }

        static string KindOf(int cls) =>
            cls == 23 || cls == 137 || cls == 33 ? "Renderer" : cls == 95 ? "Animator" : cls == 111 ? "Animation" : null;

        /// <summary>A model's material as Unity uses it: remapped (externalObjects), an extracted .mat of that name, or the file's own.</summary>
        MaterialData ModelMaterial(ModelAsset model, int index)
        {
            if (index < 0 || index >= model.Scene.Materials.Count) return null;
            var own = model.Scene.Materials[index];
            try
            {
                if (model.ExternalMaterials.TryGetValue(own.Name, out var ext))
                {
                    var m = MaterialFromRef(new Ref { FileId = ext.fileId, Guid = ext.guid });
                    if (m != null) return m;
                }
                string mat = FindMaterialFile(own.Name, Path.GetDirectoryName(model.Path));
                if (mat != null)
                {
                    var doc = Docs(mat).FirstOrDefault(d => d.Type == "Material");
                    if (doc != null) return ReadMaterial(doc.Body);
                }
            }
            catch (Exception e) { lock (Warnings) Warnings.Add($"{Path.GetFileName(model.Path)}: material {own.Name}: {e.Message}"); }
            return own;
        }

        /// <summary>Unity's material search for model files: a "Materials" folder next to the model or above it, then anywhere.</summary>
        string FindMaterialFile(string name, string dir)
        {
            string file = name + ".mat";
            for (string d = dir; d != null && d.Length >= _index.Root.Length; d = Path.GetDirectoryName(d))
            {
                string p = Path.Combine(d, "Materials", file);
                if (File.Exists(p)) return p;
                p = Path.Combine(d, file);
                if (File.Exists(p)) return p;
            }
            return _index.FindByFileName(file);
        }

        Built InstantiateYaml(Build b, string path, string guid, int depth)
        {
            var docs = Docs(path);
            var res = new Built();
            var instances = new Dictionary<long, (Built built, string guid)>();

            // 1. nested prefab / model instances, with their overrides
            foreach (var d in docs.Where(x => x.Type == "PrefabInstance"))
            {
                var mod = d.Body["m_Modification"];
                string sguid = d.Body["m_SourcePrefab"].Guid;
                string spath = _index.PathOf(sguid);
                if (spath == null) { Warn($"{b.Name}: nested prefab/model not found (guid {sguid}, not in this folder)"); continue; }
                Built inner;
                try { inner = Instantiate(b, spath, sguid, depth + 1); }
                catch (Exception e) { Warn($"{b.Name}: {Path.GetFileName(spath)}: {e.Message}"); continue; }
                instances[d.FileId] = (inner, sguid);
                foreach (var kv in inner.Local)
                {
                    res.Local[(d.FileId ^ kv.Key) & IdMask] = kv.Value;
                    if (!res.Deep.ContainsKey((sguid, kv.Key))) res.Deep[(sguid, kv.Key)] = kv.Value;
                }
                foreach (var kv in inner.Deep) if (!res.Deep.ContainsKey(kv.Key)) res.Deep[kv.Key] = kv.Value;
                ApplyModifications(b, mod, sguid, inner, path);
            }

            // 2. own objects; stripped stubs point at instance objects
            var transforms = new List<UDoc>();
            foreach (var d in docs)
            {
                long inst = d.Body["m_PrefabInstance"].FileId;
                if (inst != 0)
                {
                    if (!instances.TryGetValue(inst, out var ins)) continue;
                    var src = d.Body["m_CorrespondingSourceObject"];
                    if ((src.Guid == ins.guid && ins.built.Local.TryGetValue(src.FileId, out int n)) || ins.built.Deep.TryGetValue((src.Guid, src.FileId), out n))
                        res.Local[d.FileId] = n;
                    continue;
                }
                if (d.Type == "Transform" || d.Type == "RectTransform") transforms.Add(d);
            }
            var byId = new Dictionary<long, UDoc>();
            foreach (var d in docs) byId[d.FileId] = d;
            foreach (var t in transforms)
            {
                var n = new TNode
                {
                    T = t.Body["m_LocalPosition"].V3,
                    R = t.Body["m_LocalRotation"].Q,
                    S = t.Body.Has("m_LocalScale") ? t.Body["m_LocalScale"].V3 : V3.One,
                };
                long goId = t.Body["m_GameObject"].FileId;
                if (byId.TryGetValue(goId, out UDoc go))
                {
                    n.Name = go.Body["m_Name"].Str;
                    n.Active = go.Body["m_IsActive"].Str != "0";
                }
                int i = b.Add(n);
                res.Local[t.FileId] = i;
                if (goId != 0) res.Local[goId] = i;
            }

            // 3. parents: own transforms by m_Father, instance roots by m_TransformParent
            foreach (var t in transforms)
            {
                int i = res.Local[t.FileId];
                long father = t.Body["m_Father"].FileId;
                if (father != 0 && res.Local.TryGetValue(father, out int p) && p != i) b.SetParent(i, p);
                else res.Roots.Add(i);
            }
            foreach (var d in docs.Where(x => x.Type == "PrefabInstance"))
            {
                if (!instances.TryGetValue(d.FileId, out var ins)) continue;
                long parent = d.Body["m_Modification"]["m_TransformParent"].FileId;
                if (parent != 0 && res.Local.TryGetValue(parent, out int p)) foreach (int r in ins.built.Roots) b.SetParent(r, p);
                else res.Roots.AddRange(ins.built.Roots);
            }

            // 4. components (own ones, including ones added to instance objects)
            foreach (var d in docs)
            {
                if (d.Body["m_PrefabInstance"].FileId != 0) continue;
                string kind = d.Type == "SkinnedMeshRenderer" || d.Type == "MeshRenderer" || d.Type == "MeshFilter" ? "Renderer"
                            : d.Type == "Animator" ? "Animator" : d.Type == "Animation" ? "Animation" : null;
                if (kind == null) continue;
                if (!res.Local.TryGetValue(d.Body["m_GameObject"].FileId, out int node)) continue;
                res.Local[d.FileId] = node;
                b.Kinds[(guid, d.FileId)] = kind;
                var c = b.CompOf(node);
                var body = d.Body;
                switch (d.Type)
                {
                    case "SkinnedMeshRenderer":
                        c.Renderer = true; c.Skinned = true;
                        c.Enabled = body["m_Enabled"].Str != "0";
                        c.Mesh = Ref.Of(body["m_Mesh"], path); c.ModelMesh = null;
                        c.Materials = body["m_Materials"].Items.Select(m => (Ref?)Ref.Of(m, path)).ToList();
                        c.Bones = body["m_Bones"].Items.Select(x => res.Local.TryGetValue(x.FileId, out int bn) ? bn : -1).ToArray();
                        break;
                    case "MeshRenderer":
                        c.Renderer = true;
                        c.Enabled = body["m_Enabled"].Str != "0";
                        c.Materials = body["m_Materials"].Items.Select(m => (Ref?)Ref.Of(m, path)).ToList();
                        break;
                    case "MeshFilter":
                        c.Mesh = Ref.Of(body["m_Mesh"], path); c.ModelMesh = null;
                        break;
                    case "Animator":
                        c.Animator = true;
                        c.Controller = Ref.Of(body["m_Controller"], path);
                        c.Avatar = Ref.Of(body["m_Avatar"], path);
                        break;
                    case "Animation":
                        c.Animation = true;
                        foreach (var a in body["m_Animations"].Items) c.Clips.Add(Ref.Of(a, path));
                        c.Clips.Add(Ref.Of(body["m_Animation"], path));
                        break;
                }
            }
            // Timelines (PlayableDirector): which Animator each track animates
            foreach (var d in docs.Where(x => x.Type == "PlayableDirector" && x.Body["m_PrefabInstance"].FileId == 0))
            {
                string pg = d.Body["m_PlayableAsset"].Guid;
                if (string.IsNullOrEmpty(pg)) continue;
                foreach (var bnd in d.Body["m_SceneBindings"].Items)
                    if (bnd["value"].FileId != 0 && res.Local.TryGetValue(bnd["value"].FileId, out int bn))
                        b.TimelineBindings.Add((pg, bnd["key"].FileId, bn));
            }
            // a MeshFilter without a MeshRenderer draws nothing
            foreach (var t in transforms)
            {
                var c = b.Nodes[res.Local[t.FileId]].Comp;
                if (c != null && !c.Renderer) { c.Mesh = null; }
            }

            foreach (var kv in res.Local) res.Deep[(guid, kv.Key)] = kv.Value;
            return res;
        }

        /// <summary>Applies a PrefabInstance's overrides to the instantiated source.</summary>
        void ApplyModifications(Build b, YNode mod, string sguid, Built inner, string file)
        {
            foreach (var m in mod["m_Modifications"].Items)
            {
                var target = m["target"];
                string tg = target.Guid;
                if (!((tg == sguid && inner.Local.TryGetValue(target.FileId, out int node)) || inner.Deep.TryGetValue((tg, target.FileId), out node))) continue;
                string prop = m["propertyPath"].Str, val = m["value"].Str;
                var n = b.Nodes[node];
                float F() => float.TryParse(val, NumberStyles.Float, CultureInfo.InvariantCulture, out float f) ? f : 0;
                b.Kinds.TryGetValue((tg, target.FileId), out string kind);
                switch (prop)
                {
                    case "m_LocalPosition.x": n.T.X = F(); break;
                    case "m_LocalPosition.y": n.T.Y = F(); break;
                    case "m_LocalPosition.z": n.T.Z = F(); break;
                    case "m_LocalRotation.x": n.R.X = F(); break;
                    case "m_LocalRotation.y": n.R.Y = F(); break;
                    case "m_LocalRotation.z": n.R.Z = F(); break;
                    case "m_LocalRotation.w": n.R.W = F(); break;
                    case "m_LocalScale.x": n.S.X = F(); break;
                    case "m_LocalScale.y": n.S.Y = F(); break;
                    case "m_LocalScale.z": n.S.Z = F(); break;
                    case "m_Name": n.Name = val; break;
                    case "m_IsActive": n.Active = val != "0"; break;
                    case "m_Enabled":
                        if (kind == "Renderer") b.CompOf(node).Enabled = val != "0";
                        break;
                    case "m_Mesh":
                        { var c = b.CompOf(node); c.Mesh = Ref.Of(m["objectReference"], file); c.ModelMesh = null; c.Renderer |= kind == "Renderer"; }
                        break;
                    case "m_Controller": b.CompOf(node).Controller = Ref.Of(m["objectReference"], file); b.CompOf(node).Animator = true; break;
                    case "m_Avatar": b.CompOf(node).Avatar = Ref.Of(m["objectReference"], file); break;
                    case "m_Materials.Array.size":
                        {
                            var c = b.CompOf(node);
                            int size = (int)F();
                            while (c.Materials.Count < size) c.Materials.Add(null);
                            if (c.Materials.Count > size) c.Materials.RemoveRange(size, c.Materials.Count - size);
                            if (c.ModelMaterials != null && c.ModelMaterials.Count > size) c.ModelMaterials.RemoveRange(size, c.ModelMaterials.Count - size);
                        }
                        break;
                    default:
                        if (prop.StartsWith("m_Materials.Array.data[", StringComparison.Ordinal) && int.TryParse(prop.Substring(23).TrimEnd(']'), out int mi))
                        {
                            var c = b.CompOf(node);
                            while (c.Materials.Count <= mi) c.Materials.Add(null);
                            c.Materials[mi] = Ref.Of(m["objectReference"], file);
                        }
                        break;
                }
            }
            // objects removed in the instance (Unity 2022+)
            foreach (var r in mod["m_RemovedGameObjects"].Items)
                if ((r.Guid == sguid && inner.Local.TryGetValue(r.FileId, out int node)) || inner.Deep.TryGetValue((r.Guid, r.FileId), out node))
                    b.Nodes[node].Active = false;
            foreach (var r in mod["m_RemovedComponents"].Items)
            {
                if (!((r.Guid == sguid && inner.Local.TryGetValue(r.FileId, out int node)) || inner.Deep.TryGetValue((r.Guid, r.FileId), out node))) continue;
                b.Kinds.TryGetValue((r.Guid, r.FileId), out string kind);
                if (kind == "Renderer" && b.Nodes[node].Comp != null) b.Nodes[node].Comp.Enabled = false;
            }
        }

        void Warn(string w) { lock (Warnings) if (!Warnings.Contains(w)) Warnings.Add(w); }

        // ---------------------------------------------------------------- writing the scene

        Scene Emit(Build b, Built top)
        {
            var scene = new Scene { Name = b.Name };
            var idx = new int[b.Nodes.Count];
            for (int i = 0; i < idx.Length; i++) idx[i] = -1;
            void Walk(int t, int parent)
            {
                if (idx[t] >= 0) return;
                var n = b.Nodes[t];
                int i = scene.AddNode(n.Name, parent);
                idx[t] = i;
                var sn = scene.Nodes[i];
                sn.T = n.T; sn.R = n.R.Normalized; sn.S = n.S;
                sn.Active = n.Active && (parent < 0 || scene.Nodes[parent].Active);
                foreach (int c in n.Children.ToList()) Walk(c, i);
            }
            foreach (int r in top.Roots.Distinct()) if (b.Nodes[r].Parent < 0) Walk(r, -1);

            foreach (var (playable, track, tn) in b.TimelineBindings)
            {
                var tc = b.Nodes[tn].Comp;
                if (tc == null || !tc.Animator) continue;
                foreach (var r in TimelineTrackClips(playable, track))
                    if (!tc.Timeline.Any(x => x.File == r.File && x.FileId == r.FileId)) tc.Timeline.Add(r);
            }

            var meshIndex = new Dictionary<MeshData, int>();
            var matIndex = new Dictionary<MaterialData, int>();
            var owners = new List<(int node, Comp comp)>();
            for (int t = 0; t < b.Nodes.Count; t++)
            {
                var c = b.Nodes[t].Comp;
                if (c == null || idx[t] < 0) continue;
                int node = idx[t];
                if (c.Animator || c.Animation) owners.Add((node, c));
                if (c.Mesh.HasValue && !string.IsNullOrEmpty(c.Mesh.Value.Guid)) b.Sources.Add(c.Mesh.Value.Guid);
                if (!c.Renderer || !c.Enabled) continue;
                var boneNames = c.Bones?.Select(x => x >= 0 ? b.Nodes[x].Name : null).ToArray();
                MeshData mesh = null;
                try { mesh = c.Mesh.HasValue ? MeshFromRef(c.Mesh.Value, b.Name, boneNames) : c.ModelMesh; }
                catch (Exception e) { Warn($"{b.Name}: mesh: {e.Message}"); }
                if (mesh == null) continue;
                if (!meshIndex.TryGetValue(mesh, out int mi)) { scene.Meshes.Add(mesh); mi = meshIndex[mesh] = scene.Meshes.Count - 1; }
                var sn = scene.Nodes[node];
                sn.Mesh = mi;
                int slots = Math.Max(c.Materials.Count, c.ModelMaterials?.Count ?? 0);
                for (int k = 0; k < Math.Max(1, slots); k++)
                {
                    MaterialData md = null;
                    if (k < c.Materials.Count && c.Materials[k].HasValue && c.Materials[k].Value.FileId != 0)
                    {
                        try { md = MaterialFromRef(c.Materials[k].Value); }
                        catch (Exception e) { Warn($"{b.Name}: material: {e.Message}"); }
                    }
                    else if (c.ModelMaterials != null && k < c.ModelMaterials.Count) md = c.ModelMaterials[k];
                    if (md == null) { sn.Materials.Add(-1); continue; }
                    if (!matIndex.TryGetValue(md, out int ma)) { scene.Materials.Add(md); ma = matIndex[md] = scene.Materials.Count - 1; }
                    sn.Materials.Add(ma);
                }
                if (mesh.Skinned && c.Bones != null)
                    sn.Bones = c.Bones.Select(x => x >= 0 ? idx[x] : -1).ToArray();
                else if (mesh.Skinned) sn.Bones = new int[mesh.BindPoses.Length].Select(_ => -1).ToArray();
            }
            foreach (var (node, comp) in owners) scene.AnimatorNodes.Add((node, comp.Avatar?.Guid));
            scene.SourceGuids.UnionWith(b.Sources);
            ReadAnimations(scene, owners);
            return scene;
        }

        // ---------------------------------------------------------------- meshes and materials by reference

        readonly Dictionary<string, MeshData> _meshCache = new Dictionary<string, MeshData>();
        readonly Dictionary<string, MaterialData> _matCache = new Dictionary<string, MaterialData>();

        /// <summary>
        /// The mesh a reference points to: a mesh asset, a mesh inside a model file, or a Unity built-in mesh.
        /// Model meshes used by a prefab's own skinned renderer get their bones reordered to the renderer's bone list.
        /// </summary>
        MeshData MeshFromRef(Ref r, string sceneName, string[] rendererBones)
        {
            if (r.FileId == 0) return null;
            if (r.Guid != null && r.Guid.StartsWith("0000000000000000", StringComparison.Ordinal))
            {
                var p = Primitives.ByFileId(r.FileId);
                if (p == null) Warn($"{sceneName}: Unity built-in resource mesh {r.FileId}: not known");
                return p;
            }
            string key = r.Guid + ":" + r.FileId + (rendererBones != null ? ":" + string.Join("|", rendererBones) : "");
            if (_meshCache.TryGetValue(key, out var cached)) return cached;
            MeshData mesh = null;
            string file = string.IsNullOrEmpty(r.Guid) ? r.File : _index.PathOf(r.Guid);
            if (file == null) Warn($"{sceneName}: mesh not found (guid {r.Guid}, not in this folder)");
            else if (ModelAsset.IsModelFile(file))
            {
                mesh = Model(file).MeshOf(r.FileId);
                if (mesh == null) Warn($"{sceneName}: mesh {r.FileId} not found in {Path.GetFileName(file)}");
                else if (rendererBones != null && mesh.Skinned && mesh.BoneNames != null) mesh = ReorderBones(mesh, rendererBones);
            }
            else
            {
                string ext = Path.GetExtension(file).ToLowerInvariant();
                if (ext == ".asset" || ext == ".prefab" || ext == ".unity" || ext == ".mesh")
                {
                    var docs = Docs(file);
                    var doc = docs.FirstOrDefault(d => d.FileId == r.FileId) ?? (docs.Count == 1 ? docs[0] : null);
                    if (doc != null && doc.Type == "Mesh") mesh = ReadMesh(doc.Body);
                    else Warn($"{sceneName}: {Path.GetFileName(file)} has no Mesh {r.FileId}");
                }
                else Warn($"{sceneName}: mesh in {Path.GetFileName(file)}: this file type is not supported (only FBX models and .asset meshes)");
            }
            _meshCache[key] = mesh;
            return mesh;
        }

        /// <summary>A copy of a model mesh whose bone indices follow <paramref name="order"/> (matched by bone name).</summary>
        static MeshData ReorderBones(MeshData m, string[] order)
        {
            var pos = new Dictionary<string, int>();
            for (int i = 0; i < order.Length; i++) if (order[i] != null && !pos.ContainsKey(order[i])) pos[order[i]] = i;
            var map = m.BoneNames.Select(n => n != null && pos.TryGetValue(n, out int i) ? i : -1).ToArray();
            if (map.Select((v, i) => v == i).All(x => x) && order.Length == m.BoneNames.Length) return m;
            var binds = new M4[order.Length];
            for (int i = 0; i < binds.Length; i++) binds[i] = M4.Identity;
            for (int j = 0; j < map.Length; j++) if (map[j] >= 0) binds[map[j]] = m.BindPoses[j];
            var idx = (int[])m.BoneIndex.Clone();
            var w = (float[])m.BoneWeight.Clone();
            for (int k = 0; k < idx.Length; k++)
            {
                int j = idx[k];
                if (j >= 0 && j < map.Length && map[j] >= 0) idx[k] = map[j];
                else { idx[k] = 0; w[k] = 0; }
            }
            return new MeshData
            {
                Name = m.Name, Positions = m.Positions, Normals = m.Normals, Uv = m.Uv, SubMeshes = m.SubMeshes,
                BoneIndex = idx, BoneWeight = w, BindPoses = binds, BoneNames = order,
            };
        }

        MaterialData MaterialFromRef(Ref r)
        {
            if (r.FileId == 0) return null;
            string key = r.Guid + ":" + r.FileId;
            if (_matCache.TryGetValue(key, out var cached)) return cached;
            MaterialData md = null;
            string file = string.IsNullOrEmpty(r.Guid) ? r.File : _index.PathOf(r.Guid);
            if (file != null && ModelAsset.IsModelFile(file))
            {
                // a model's embedded material
                var model = Model(file);
                string name = model.NameOf(r.FileId);
                int i = model.Scene.Materials.FindIndex(x => x.Name == name);
                if (i < 0 && model.Scene.Materials.Count == 1) i = 0;
                md = i >= 0 ? model.Scene.Materials[i] : null;
            }
            else if (file != null && file.EndsWith(".mat", StringComparison.OrdinalIgnoreCase))
            {
                var doc = Docs(file).FirstOrDefault(d => d.Type == "Material");
                if (doc != null) md = ReadMaterial(doc.Body);
            }
            _matCache[key] = md;
            return md;
        }

        // ---------------------------------------------------------------- clips from model files

        /// <summary>Node name -> node under <paramref name="owner"/> (first one wins), plus paths.</summary>
        static Dictionary<string, int> NodeNames(Scene scene, int owner)
        {
            var d = new Dictionary<string, int>();
            void Walk(int n) { if (!d.ContainsKey(scene.Nodes[n].Name)) d[scene.Nodes[n].Name] = n; foreach (int c in scene.Nodes[n].Children) Walk(c); }
            Walk(owner);
            return d;
        }

        /// <summary>
        /// Moves a clip cut from a model file onto our scene: each track goes to the node of the same name under the
        /// owner (the clip's root track goes to the owner itself). Tracks with no matching node are dropped.
        /// </summary>
        static void Retarget(Clip clip, ModelAsset model, Dictionary<string, int> byName, int owner, Scene scene)
        {
            var src = model.Scene;
            var kept = new List<Track>();
            foreach (var tr in clip.Tracks)
            {
                int node = tr.Node == 0 ? owner : byName.TryGetValue(src.Nodes[tr.Node].Name, out int n) ? n : -1;
                if (node < 0) continue;
                tr.Node = node;
                kept.Add(tr);
            }
            clip.Tracks.Clear();
            clip.Tracks.AddRange(kept);
        }
    }
}

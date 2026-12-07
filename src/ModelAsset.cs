using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;

namespace UnityModelTool
{
    /// <summary>
    /// A model file (FBX) as Unity imports it, so prefabs, controllers and nested prefab instances can point into it:
    /// - the hierarchy: a root named after the file ("//RootNode"), the file's top nodes under it with the axis
    ///   conversion applied to them and the unit / global scale baked into every position (as Unity does);
    /// - the .meta's fileID table (fileIDToRecycleName or internalIDToNameTable): fileID -> object class + name;
    /// - the clips Unity cuts from the takes (clipAnimations: name, take, first/last frame, loop);
    /// - material remaps (externalObjects) and the global scale settings.
    /// </summary>
    public sealed class ModelAsset
    {
        public string Path;
        public Scene Scene;
        /// <summary>fileID -> (Unity class id, object name). Class: 1 GameObject, 4 Transform, 21 Material, 43 Mesh, 74 AnimationClip, 90 Avatar, 95 Animator...</summary>
        public readonly Dictionary<long, (int cls, string name)> Ids = new Dictionary<long, (int, string)>();
        public readonly List<ClipDef> ClipDefs = new List<ClipDef>();
        /// <summary>Material name in the file -> replacement material reference ({fileID, guid}) from externalObjects.</summary>
        public readonly Dictionary<string, (long fileId, string guid)> ExternalMaterials = new Dictionary<string, (long, string)>();
        public float GlobalScale = 1;
        public bool UseFileScale = true;
        public int AnimationType = 2;   // 1 legacy, 2 generic, 3 humanoid

        public sealed class ClipDef { public string Name, Take; public float First = -1, Last = -1; public bool Loop; }

        public static bool IsModelFile(string path) =>
            path != null && path.EndsWith(".fbx", StringComparison.OrdinalIgnoreCase);

        public static ModelAsset Load(string path)
        {
            var m = new ModelAsset { Path = path };
            if (File.Exists(path + ".meta")) m.ReadMeta(File.ReadAllLines(path + ".meta"));
            m.Scene = FbxImporter.Read(path);
            m.ToUnityLayout();
            return m;
        }

        // ------------------------------------------------------------ hierarchy

        /// <summary>Rebuilds the importer's output the way Unity lays out an imported model (see class summary).</summary>
        void ToUnityLayout()
        {
            var s = Scene;
            double u = (UseFileScale ? s.FbxUnit : 1) * GlobalScale;
            if (s.FbxWrapper)
            {
                // node 0 holds axes * unit: move the axis rotation onto its children, then bake the scale
                var root = s.Nodes[0];
                root.T = V3.Zero; root.R = Quat.Identity; root.S = V3.One;
                s.FbxAxes.Decompose(out _, out Quat qa, out _);
                foreach (int c in root.Children)
                {
                    var n = s.Nodes[c];
                    (s.FbxAxes * M4.TRS(n.T, n.R, n.S)).Decompose(out n.T, out n.R, out n.S);
                    foreach (var clip in s.Clips)
                        foreach (var tr in clip.Tracks.Where(t => t.Node == c))
                        {
                            if (tr.T != null) for (int i = 0; i < tr.T.Length; i++) tr.T[i] = s.FbxAxes.MultiplyVector(tr.T[i]);
                            if (tr.R != null) for (int i = 0; i < tr.R.Length; i++) tr.R[i] = (qa * tr.R[i]).Normalized;
                        }
                }
            }
            else u = GlobalScale;
            if (Math.Abs(u - 1) > 1e-9) BakeScale((float)u);
            s.Nodes[0].Name = System.IO.Path.GetFileNameWithoutExtension(Path);
            // bone names, so prefabs that reference these meshes can match their own bone lists
            foreach (var n in s.Nodes)
                if (n.Mesh >= 0 && n.Bones != null && s.Meshes[n.Mesh].BoneNames == null)
                    s.Meshes[n.Mesh].BoneNames = n.Bones.Select(b => b >= 0 ? s.Nodes[b].Name : null).ToArray();
        }

        /// <summary>Scales every position below the root (node offsets, vertices, bind poses, animated positions) by <paramref name="k"/>.</summary>
        void BakeScale(float k)
        {
            var s = Scene;
            for (int i = 1; i < s.Nodes.Count; i++) s.Nodes[i].T = s.Nodes[i].T * k;
            foreach (var m in s.Meshes)
            {
                for (int i = 0; i < m.Positions.Length; i++) m.Positions[i] = m.Positions[i] * k;
                if (m.BindPoses != null)
                    foreach (var b in m.BindPoses) { b.M[0, 3] *= k; b.M[1, 3] *= k; b.M[2, 3] *= k; }
            }
            foreach (var c in s.Clips)
                foreach (var tr in c.Tracks)
                    if (tr.T != null && tr.Node != 0)
                        for (int i = 0; i < tr.T.Length; i++) tr.T[i] = tr.T[i] * k;
        }

        // ------------------------------------------------------------ objects by fileID

        public string NameOf(long fileId) => Ids.TryGetValue(fileId, out var e) ? e.name : null;
        public int ClassOf(long fileId) => Ids.TryGetValue(fileId, out var e) ? e.cls : (int)(fileId / 100000);

        /// <summary>The node a GameObject / Transform / component fileID stands for (-1: unknown).</summary>
        public int NodeOf(long fileId)
        {
            string name = NameOf(fileId);
            if (name == null) return -1;
            if (name == "//RootNode") return 0;
            int i = Scene.Nodes.FindIndex(n => n.Name == name);
            return i;
        }

        /// <summary>The mesh a Mesh fileID stands for (Unity names meshes after their node, sometimes the geometry).</summary>
        public MeshData MeshOf(long fileId)
        {
            string name = NameOf(fileId);
            if (name != null)
            {
                var node = Scene.Nodes.FirstOrDefault(n => n.Name == name && n.Mesh >= 0);
                if (node != null) return Scene.Meshes[node.Mesh];
                var m = Scene.Meshes.FirstOrDefault(x => x.Name == name);
                if (m != null) return m;
            }
            return Scene.Meshes.Count == 1 ? Scene.Meshes[0] : null;
        }

        /// <summary>The clip definitions Unity makes from this file: clipAnimations, or one clip per take.</summary>
        public IEnumerable<ClipDef> Clips()
        {
            if (ClipDefs.Count > 0) return ClipDefs;
            return Scene.Clips.Select(c => new ClipDef { Name = c.Name, Take = c.Name, Loop = false });
        }

        /// <summary>The clip a clip fileID stands for, cut from its take.</summary>
        public Clip ClipOf(long fileId)
        {
            string name = NameOf(fileId);
            var defs = Clips().ToList();
            var def = defs.FirstOrDefault(d => d.Name == name) ?? (defs.Count == 1 || fileId == 7400000 ? defs.FirstOrDefault() : null);
            return def == null ? null : Cut(def);
        }

        /// <summary>Cuts a clip definition out of its take (frames are in the file's frame rate, absolute file time).</summary>
        public Clip Cut(ClipDef def)
        {
            var take = Scene.Clips.FirstOrDefault(c => c.Name == def.Take) ?? (Scene.Clips.Count > 0 ? Scene.Clips[0] : null);
            if (take == null) return null;
            if (def.First < 0 || def.Last < 0) return Copy(take, def.Name, def.Loop, 0, take.Length);
            float from = def.First / take.Fps - take.Start, to = def.Last / take.Fps - take.Start;
            from = Math.Max(0, Math.Min(take.Length, from));
            to = Math.Max(from, Math.Min(take.Length, to));
            return Copy(take, def.Name, def.Loop, from, to);
        }

        static Clip Copy(Clip take, string name, bool loop, float from, float to)
        {
            var c = new Clip { Name = name, Fps = take.Fps, Loop = loop, Length = to - from };
            foreach (var tr in take.Tracks)
            {
                var keep = Enumerable.Range(0, tr.Times.Length).Where(i => tr.Times[i] >= from - 1e-4f && tr.Times[i] <= to + 1e-4f).ToArray();
                if (keep.Length == 0) continue;
                c.Tracks.Add(new Track
                {
                    Node = tr.Node,
                    Times = keep.Select(i => tr.Times[i] - from).ToArray(),
                    T = tr.T == null ? null : keep.Select(i => tr.T[i]).ToArray(),
                    R = tr.R == null ? null : keep.Select(i => tr.R[i]).ToArray(),
                    S = tr.S == null ? null : keep.Select(i => tr.S[i]).ToArray(),
                });
            }
            return c;
        }

        // ------------------------------------------------------------ .meta

        void ReadMeta(string[] metaLines)
        {
            // join references Unity wrapped over two lines ("{fileID: 1, guid: abc,\n      type: 2}")
            var joined = new List<string>();
            for (int k = 0; k < metaLines.Length; k++)
            {
                string l = metaLines[k];
                while (l.Count(ch => ch == '{') > l.Count(ch => ch == '}') && k + 1 < metaLines.Length) l += " " + metaLines[++k].Trim();
                joined.Add(l);
            }
            var lines = joined.ToArray();
            for (int i = 0; i < lines.Length; i++)
            {
                string l = lines[i];
                if (l == "  fileIDToRecycleName:")
                {
                    // legacy: "    100002: Chest" (the class is fileID / 100000)
                    for (i++; i < lines.Length && lines[i].StartsWith("    ", StringComparison.Ordinal); i++)
                    {
                        string e = lines[i].Trim();
                        int c = e.IndexOf(':');
                        if (c > 0 && long.TryParse(e.Substring(0, c), out long id)) Ids[id] = ((int)(id / 100000), Unquote(e.Substring(c + 1).Trim()));
                    }
                    i--;
                }
                else if (l == "  internalIDToNameTable:")
                {
                    // "  - first:\n      74: 7400000\n    second: Crcl_Walk_R"
                    int cls = 0; long id = 0;
                    for (i++; i < lines.Length && (lines[i].StartsWith("  - ", StringComparison.Ordinal) || lines[i].StartsWith("    ", StringComparison.Ordinal)); i++)
                    {
                        string e = lines[i].Trim();
                        if (e.StartsWith("second:", StringComparison.Ordinal)) Ids[id] = (cls, Unquote(e.Substring(7).Trim()));
                        else if (lines[i].StartsWith("      ", StringComparison.Ordinal))
                        {
                            int c = e.IndexOf(':');
                            if (c > 0 && int.TryParse(e.Substring(0, c), out int k) && long.TryParse(e.Substring(c + 1).Trim(), out long v)) { cls = k; id = v; }
                        }
                    }
                    i--;
                }
                else if (l == "  externalObjects:")
                {
                    string type = null, name = null;
                    for (i++; i < lines.Length && (lines[i].StartsWith("  - ", StringComparison.Ordinal) || lines[i].StartsWith("    ", StringComparison.Ordinal)); i++)
                    {
                        string e = lines[i].Trim();
                        if (e.StartsWith("type:", StringComparison.Ordinal)) type = e.Substring(5).Trim();
                        else if (e.StartsWith("name:", StringComparison.Ordinal)) name = Unquote(e.Substring(5).Trim());
                        else if (e.StartsWith("second:", StringComparison.Ordinal) && type != null && type.EndsWith(":Material", StringComparison.Ordinal) && name != null)
                        {
                            var r = ParseRef(e.Substring(7));
                            if (r.guid != null) ExternalMaterials[name] = r;
                        }
                    }
                    i--;
                }
                else if (l == "    clipAnimations:")
                {
                    ClipDef d = null;
                    for (i++; i < lines.Length && lines[i].StartsWith("    ", StringComparison.Ordinal) && !lines[i].StartsWith("    isReadable", StringComparison.Ordinal); i++)
                    {
                        string raw = lines[i];
                        if (raw.StartsWith("    - ", StringComparison.Ordinal)) { d = new ClipDef(); ClipDefs.Add(d); }
                        else if (!raw.StartsWith("      ", StringComparison.Ordinal) || raw.StartsWith("       ", StringComparison.Ordinal)) { if (!raw.StartsWith("      ", StringComparison.Ordinal)) break; continue; }
                        if (d == null) continue;
                        string e = raw.Substring(6).Trim();
                        if (e.StartsWith("name:", StringComparison.Ordinal)) d.Name = Unquote(e.Substring(5).Trim());
                        else if (e.StartsWith("takeName:", StringComparison.Ordinal)) d.Take = Unquote(e.Substring(9).Trim());
                        else if (e.StartsWith("firstFrame:", StringComparison.Ordinal)) d.First = Num(e.Substring(11));
                        else if (e.StartsWith("lastFrame:", StringComparison.Ordinal)) d.Last = Num(e.Substring(10));
                        else if (e.StartsWith("loopTime:", StringComparison.Ordinal)) d.Loop = e.EndsWith("1", StringComparison.Ordinal);
                    }
                    i--;
                }
                else if (l.StartsWith("    globalScale:", StringComparison.Ordinal)) GlobalScale = Num(l.Substring(16));
                else if (l.StartsWith("    useFileScale:", StringComparison.Ordinal)) UseFileScale = !l.EndsWith("0", StringComparison.Ordinal);
                else if (l.StartsWith("  animationType:", StringComparison.Ordinal)) AnimationType = (int)Num(l.Substring(16));
            }
            if (GlobalScale <= 0) GlobalScale = 1;
        }

        static float Num(string s) => float.TryParse(s.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out float f) ? f : 0;
        static string Unquote(string s) => s.Length >= 2 && (s[0] == '\'' || s[0] == '"') && s[s.Length - 1] == s[0] ? s.Substring(1, s.Length - 2) : s;

        /// <summary>Parses "{fileID: 2100000, guid: abc, type: 2}".</summary>
        static (long fileId, string guid) ParseRef(string s)
        {
            long id = 0; string guid = null;
            foreach (string part in s.Trim().Trim('{', '}').Split(','))
            {
                var kv = part.Split(':');
                if (kv.Length != 2) continue;
                string k = kv[0].Trim(), v = kv[1].Trim();
                if (k == "fileID") long.TryParse(v, out id);
                else if (k == "guid") guid = v;
            }
            return (id, guid);
        }
    }

    public partial class UnityReader
    {
        static readonly ConcurrentDictionary<string, ModelAsset> _models = new ConcurrentDictionary<string, ModelAsset>(StringComparer.OrdinalIgnoreCase);

        /// <summary>A model file, read once per run (shared between readers: export reads many prefabs of one FBX).</summary>
        public static ModelAsset Model(string path) => _models.GetOrAdd(path, ModelAsset.Load);

        public static void ClearModels() => _models.Clear();
    }
}

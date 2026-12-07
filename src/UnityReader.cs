using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace UnityModelTool
{
    /// <summary>
    /// Finds files of a Unity project (or any folder copied out of one) by their GUID, using the .meta files.
    /// </summary>
    public class GuidIndex
    {
        readonly Dictionary<string, string> _paths = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        public string Root { get; }

        public GuidIndex(string root)
        {
            Root = Path.GetFullPath(root);
            foreach (string meta in Directory.EnumerateFiles(Root, "*.meta", SearchOption.AllDirectories))
            {
                try
                {
                    using (var r = new StreamReader(meta))
                    {
                        for (int i = 0; i < 4; i++)
                        {
                            string l = r.ReadLine();
                            if (l == null) break;
                            if (l.StartsWith("guid:", StringComparison.Ordinal))
                            {
                                _paths[l.Substring(5).Trim()] = meta.Substring(0, meta.Length - 5);
                                break;
                            }
                        }
                    }
                }
                catch (IOException) { }
            }
        }

        public int Count => _paths.Count;
        public string PathOf(string guid) => guid != null && _paths.TryGetValue(guid, out string p) ? p : null;

        /// <summary>Every indexed file with this extension (".controller").</summary>
        public IEnumerable<string> AllWithExtension(string ext) =>
            _paths.Values.Where(p => p.EndsWith(ext, StringComparison.OrdinalIgnoreCase)).ToList();

        Dictionary<string, string> _byFileName;

        /// <summary>Some indexed file with this file name ("Body.mat"), or null.</summary>
        public string FindByFileName(string fileName)
        {
            lock (_paths)
            {
                if (_byFileName == null)
                {
                    _byFileName = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    foreach (string p in _paths.Values)
                    {
                        string n = Path.GetFileName(p);
                        if (!_byFileName.ContainsKey(n)) _byFileName[n] = p;
                    }
                }
                return _byFileName.TryGetValue(fileName, out string f) ? f : null;
            }
        }
    }

    /// <summary>
    /// Builds a <see cref="Scene"/> from a .prefab: its hierarchy, the meshes and materials its renderers use and every
    /// animation clip its Animator controller / Animation component plays. Reads only Unity's text files.
    /// </summary>
    public partial class UnityReader
    {
        readonly GuidIndex _index;
        readonly ConcurrentDictionary<string, List<UDoc>> _fileCache = new ConcurrentDictionary<string, List<UDoc>>(StringComparer.OrdinalIgnoreCase);
        public List<string> Warnings = new List<string>();

        public UnityReader(GuidIndex index) { _index = index; }

        public void ClearCache() => _fileCache.Clear();

        List<UDoc> Docs(string path) => _fileCache.GetOrAdd(path, UnityYaml.LoadFile);

        /// <summary>The object a reference points to (in this file when it has no GUID), or null.</summary>
        UDoc Resolve(YNode reference, Dictionary<long, UDoc> local, out string file)
        {
            file = null;
            long id = reference.FileId;
            if (id == 0) return null;
            string guid = reference.Guid;
            if (string.IsNullOrEmpty(guid)) return local != null && local.TryGetValue(id, out UDoc d) ? d : null;
            file = _index.PathOf(guid);
            if (file == null || !file.EndsWith(".asset", StringComparison.OrdinalIgnoreCase) && !file.EndsWith(".anim", StringComparison.OrdinalIgnoreCase)
                && !file.EndsWith(".mat", StringComparison.OrdinalIgnoreCase) && !file.EndsWith(".controller", StringComparison.OrdinalIgnoreCase)
                && !file.EndsWith(".overrideController", StringComparison.OrdinalIgnoreCase))
                return null;
            var docs = Docs(file);
            return docs.FirstOrDefault(x => x.FileId == id) ?? (docs.Count == 1 ? docs[0] : null);
        }

        // ---------------------------------------------------------------- animations

        /// <summary>
        /// Every clip the scene's Animators (controller, including blend trees and override controllers) and legacy
        /// Animation components play, read for the transforms under their owner. Clips can be .anim files (generic or
        /// humanoid) or clips inside model files.
        /// </summary>
        void ReadAnimations(Scene scene, List<(int node, Comp comp)> owners)
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            int humanoidClips = 0;
            var bound = new HashSet<int>();   // nodes whose clips' paths start there
            foreach (var (ownerNode, comp) in owners)
            {
                var refs = new List<ClipRef>();
                HashSet<string> humanBones = null;
                HumanAvatar avatar = null;
                if (comp.Avatar.HasValue && IsYamlAsset(_index.PathOf(comp.Avatar.Value.Guid)))
                {
                    humanBones = HumanBones(comp.Avatar.Value.Guid);
                    avatar = Avatar(comp.Avatar.Value.Guid, scene.Name);
                }
                if (comp.Picked != null) refs.AddRange(comp.Picked);
                else
                {
                    if (comp.Animator && comp.Controller.HasValue && comp.Controller.Value.FileId != 0) ControllerClips(comp.Controller.Value.Guid, refs, 0);
                    if (comp.Animation) foreach (var r in comp.Clips) AddClip(r.Guid, r.FileId, refs);
                    // an Animator inside a rig an outer Animator already animates: nothing to guess
                    if (refs.Count == 0 && comp.Timeline.Count == 0 && bound.Contains(ownerNode)) continue;
                    if (refs.Count == 0 && (comp.Animator || comp.Animation))
                        GuessClips(scene, ownerNode, refs, humanBones, avatar != null, comp.Avatar?.Guid);
                    // clips its Timeline plays on it (lobby / showcase animations)
                    foreach (var r in comp.Timeline) if (!refs.Any(x => x.File == r.File && x.FileId == r.FileId)) refs.Add(r);
                }
                int bindNode = BindingRoot(scene, ownerNode, refs);
                if (refs.Count > 0) bound.Add(bindNode);
                var kv = new KeyValuePair<long, int>(0, bindNode);

                // clips inside model files
                Dictionary<string, int> names = null;
                foreach (var r in refs.Where(x => x.Model))
                {
                    if (!seen.Add(r.File + ":" + r.FileId)) continue;
                    try
                    {
                        var model = Model(r.File);
                        var clip = model.ClipOf(r.FileId);
                        if (clip == null) continue;
                        names = names ?? NodeNames(scene, ownerNode);
                        Retarget(clip, model, names, ownerNode, scene);
                        scene.Clips.Add(clip);
                    }
                    catch (Exception e) { Warn($"{scene.Name}: clip in {Path.GetFileName(r.File)}: {e.Message}"); }
                }
                var clipFiles = refs.Where(x => !x.Model).Select(x => x.File).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                Dictionary<string, int> byPath = null;
                // humanoid clips are large: check and scan them in parallel up front (the pose solve below stays sequential)
                var pre = new ConcurrentDictionary<string, (bool humanoid, bool used, HumanClipData data)>(StringComparer.OrdinalIgnoreCase);
                if (avatar != null && clipFiles.Count > 0)
                {
                    byPath = NodePaths(scene, kv.Value);
                    var paths = byPath;
                    System.Threading.Tasks.Parallel.ForEach(clipFiles.Where(x => !seen.Contains(x)), file =>
                    {
                        try
                        {
                            var (h, u) = ClipHeader(file, paths, humanBones);
                            pre[file] = (h, u, h ? ScanHumanClip(file) : null);
                        }
                        catch (Exception) { /* reported again by the sequential pass */ }
                    });
                }
                foreach (string f in clipFiles)
                {
                    if (!seen.Add(f)) continue;
                    try
                    {
                        // Cheap pre-check: skip clips that move none of this model's (non-human) bones without
                        // parsing them. Humanoid clips can be 1 MB+ each and one controller can list 100+ of them.
                        byPath = byPath ?? NodePaths(scene, kv.Value);
                        bool humanoid, used;
                        HumanClipData hdata = null;
                        if (pre.TryGetValue(f, out var p)) { humanoid = p.humanoid; used = p.used; hdata = p.data; }
                        else (humanoid, used) = ClipHeader(f, byPath, humanBones);
                        if (humanoid && avatar == null) humanoidClips++;
                        if (humanoid && avatar != null)
                        {
                            // muscle curves -> human bones; the YAML parse is only needed for extra (non-human) bone curves
                            Clip generic = null;
                            if (used)
                            {
                                var doc = Docs(f).FirstOrDefault(d => d.Type == "AnimationClip");
                                if (doc != null) generic = ReadClip(doc.Body, scene, kv.Value, humanBones);
                                _fileCache.TryRemove(f, out _);
                            }
                            scene.Clips.Add(ReadHumanClip(hdata ?? ScanHumanClip(f), avatar, scene, kv.Value, byPath, generic));
                            continue;
                        }
                        if (!used) continue;
                        var clipDoc = Docs(f).FirstOrDefault(d => d.Type == "AnimationClip");
                        if (clipDoc != null)
                        {
                            var clip = ReadClip(clipDoc.Body, scene, kv.Value, humanoid ? humanBones : null);
                            clip.Humanoid = humanoid;
                            scene.Clips.Add(clip);
                        }
                    }
                    catch (Exception e) { Warnings.Add($"{scene.Name}: clip {Path.GetFileName(f)}: {e.Message}"); }
                }
            }
            scene.Clips.RemoveAll(c => c.Tracks.Count == 0);
            scene.HumanoidClips = humanoidClips;
            if (humanoidClips > 0)
                Warnings.Add($"{scene.Name}: {humanoidClips} humanoid (muscle) clips without a usable humanoid Avatar: only extra bones are animated");
        }

        static uint[] _crcTable;

        /// <summary>CRC-32 (zlib's) of the UTF-8 text: what Unity stores as an animation path's hash.</summary>
        internal static uint Crc32(string s)
        {
            if (_crcTable == null)
            {
                var t = new uint[256];
                for (uint n = 0; n < 256; n++)
                {
                    uint c = n;
                    for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
                    t[n] = c;
                }
                _crcTable = t;
            }
            uint crc = 0xFFFFFFFFu;
            foreach (byte b in System.Text.Encoding.UTF8.GetBytes(s)) crc = _crcTable[(crc ^ b) & 0xFF] ^ (crc >> 8);
            return ~crc;
        }

        static readonly System.Text.RegularExpressions.Regex HashedPath =
            new System.Text.RegularExpressions.Regex(@"^path_0x([0-9A-Fa-f]{1,8})_", System.Text.RegularExpressions.RegexOptions.Compiled);

        /// <summary>
        /// The key a clip's curve path is looked up by. Some ripped clips lost their path strings and keep only Unity's
        /// hash of them, written as "path_0x7235DA0A_PvtnLiL" (Grim Soul: deer, pet cat...): those become "#7235DA0A",
        /// which <see cref="NodePaths"/> also lists for every node (CRC-32 of its path). Other paths stay as they are.
        /// </summary>
        internal static string PathKey(string path)
        {
            var m = HashedPath.Match(path);
            return m.Success ? "#" + Convert.ToUInt32(m.Groups[1].Value, 16).ToString("X8") : path;
        }

        /// <summary>
        /// Path (relative to <paramref name="owner"/>) of every node under it, as animation curves name them, plus the
        /// hashed form of each path (see <see cref="PathKey"/>).
        /// </summary>
        internal static Dictionary<string, int> NodePaths(Scene scene, int owner)
        {
            var byPath = new Dictionary<string, int>();
            void Walk(int node, string path)
            {
                byPath[path] = node;
                string hash = "#" + Crc32(path).ToString("X8");
                if (!byPath.ContainsKey(hash)) byPath[hash] = node;
                foreach (int ch in scene.Nodes[node].Children)
                    Walk(ch, path.Length == 0 ? scene.Nodes[ch].Name : path + "/" + scene.Nodes[ch].Name);
            }
            Walk(owner, "");
            return byPath;
        }

        /// <summary>
        /// Reads only the start of a clip file (the transform curve lists, up to m_FloatCurves) plus the humanoid marker.
        /// Returns whether the clip is humanoid (has RootT/RootQ muscle curves) and whether any transform curve targets
        /// one of our nodes. In a humanoid clip Unity ignores transform curves on the avatar's human bones, so those
        /// do not count.
        /// </summary>
        static (bool humanoid, bool used) ClipHeader(string file, Dictionary<string, int> byPath, HashSet<string> humanBones)
        {
            var paths = new List<string>();
            bool root = false, muscle = false;
            using (var r = new StreamReader(file))
            {
                string line;
                bool inTransforms = true;
                while ((line = r.ReadLine()) != null)
                {
                    if (inTransforms)
                    {
                        if (line.StartsWith("  m_FloatCurves:", StringComparison.Ordinal)) inTransforms = false;
                        else if (line.StartsWith("    path: ", StringComparison.Ordinal)) paths.Add(PathKey(line.Substring(10).Trim()));
                    }
                    else if (line.Contains("attribute: RootT.") || line.Contains("attribute: RootQ.")) root = true;
                    else if (line.StartsWith("    attribute: ", StringComparison.Ordinal) && IsMuscle(line.Substring(15).Trim())) muscle = true;
                    else if (line.StartsWith("  m_PPtrCurves:", StringComparison.Ordinal) || line.StartsWith("  m_EditorCurves:", StringComparison.Ordinal)) break;
                    if (root && muscle) break;
                }
            }
            // RootT/RootQ alone is a generic clip with root motion (Grim Soul's deer): only muscle curves make it humanoid
            bool humanoid = root && muscle;
            var skip = humanoid ? humanBones : null;
            foreach (string p in paths)
                if (byPath.ContainsKey(p) && (skip == null || !skip.Contains(LastSegment(p)))) return (humanoid, true);
            return (humanoid, false);
        }

        /// <summary>A humanoid muscle / goal curve name ("Spine Front-Back", "Left Arm Down-Up", "LeftHandT.x"...).</summary>
        static bool IsMuscle(string attribute) =>
            attribute.Contains(" ") || attribute.Contains("-")
            || attribute.StartsWith("LeftHand", StringComparison.Ordinal) || attribute.StartsWith("RightHand", StringComparison.Ordinal)
            || attribute.StartsWith("LeftFoot", StringComparison.Ordinal) || attribute.StartsWith("RightFoot", StringComparison.Ordinal);

        static string LastSegment(string path) { int i = path.LastIndexOf('/'); return i < 0 ? path : path.Substring(i + 1); }

        readonly ConcurrentDictionary<string, HashSet<string>> _avatars =
            new ConcurrentDictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);

        readonly ConcurrentDictionary<string, HumanAvatar> _humanAvatars = new ConcurrentDictionary<string, HumanAvatar>(StringComparer.OrdinalIgnoreCase);

        /// <summary>The humanoid data of an Animator's Avatar (null if there is none or it is not humanoid).</summary>
        HumanAvatar Avatar(string avatarGuid, string sceneName)
        {
            string f = _index.PathOf(avatarGuid);
            if (f == null) return null;
            return _humanAvatars.GetOrAdd(f, file =>
            {
                try
                {
                    var doc = Docs(file).FirstOrDefault(d => d.Type == "Avatar");
                    // generic (non-humanoid) avatars are normal: nothing to solve
                    var a = doc == null || !doc.Body["m_Avatar"]["m_Human"]["data"]["m_Skeleton"]["data"]["m_Node"].Items.Any() ? null : HumanAvatar.Load(doc.Body);
                    _fileCache.TryRemove(file, out _);
                    return a;
                }
                catch (Exception e) { lock (Warnings) Warnings.Add($"{sceneName}: avatar {Path.GetFileName(file)}: {e.Message}"); return null; }
            });
        }

        /// <summary>Names of the bones an Avatar maps to human bones (m_HumanDescription.m_Human), by a line scan.</summary>
        HashSet<string> HumanBones(string avatarGuid)
        {
            string f = _index.PathOf(avatarGuid);
            if (f == null) return null;
            return _avatars.GetOrAdd(f, file =>
            {
                var set = new HashSet<string>();
                bool inDesc = false;
                foreach (string line in File.ReadLines(file))
                {
                    if (line.StartsWith("  m_HumanDescription:", StringComparison.Ordinal)) inDesc = true;
                    else if (inDesc && line.StartsWith("    - m_BoneName: ", StringComparison.Ordinal)) set.Add(line.Substring(18).Trim());
                    else if (inDesc && line.StartsWith("    m_Skeleton:", StringComparison.Ordinal)) break;
                }
                return set;
            });
        }

        /// <summary>A clip reference: an .anim file, or a clip (by fileID) inside a model file.</summary>
        struct ClipRef { public string File; public long FileId; public bool Model; }

        static bool IsYamlAsset(string f) => f != null && f.EndsWith(".asset", StringComparison.OrdinalIgnoreCase);

        void AddClip(string guid, long fileId, List<ClipRef> list)
        {
            string f = _index.PathOf(guid);
            if (f == null || fileId == 0) return;
            if (f.EndsWith(".anim", StringComparison.OrdinalIgnoreCase)) { if (!list.Any(x => x.File == f)) list.Add(new ClipRef { File = f }); }
            else if (ModelAsset.IsModelFile(f) && !list.Any(x => x.File == f && x.FileId == fileId)) list.Add(new ClipRef { File = f, FileId = fileId, Model = true });
        }

        void AddClip(YNode reference, List<ClipRef> list) => AddClip(reference.Guid, reference.FileId, list);

        /// <summary>
        /// Every clip a controller can play: all motion references, including blend trees and overrides. An override
        /// controller plays its override clips in place of the originals they replace (as Unity does), plus the base
        /// controller's clips that are not overridden.
        /// </summary>
        void ControllerClips(string controllerGuid, List<ClipRef> list, int depth, HashSet<string> overridden = null)
        {
            string f = _index.PathOf(controllerGuid);
            if (f == null || depth > 3 || ModelAsset.IsModelFile(f)) return;
            string Key(YNode r) => r.Guid + ":" + r.FileId;
            void Add(YNode r) { if (overridden == null || !overridden.Contains(Key(r))) AddClip(r, list); }
            foreach (var d in Docs(f))
            {
                if (d.Type == "AnimatorState") Add(d.Body["m_Motion"]);
                else if (d.Type == "BlendTree") foreach (var c in d.Body["m_Childs"].Items) Add(c["m_Motion"]);
                else if (d.Type == "AnimatorOverrideController")
                {
                    var skip = new HashSet<string>(overridden ?? Enumerable.Empty<string>());
                    foreach (var c in d.Body["m_Clips"].Items)
                    {
                        var over = c["m_OverrideClip"];
                        if (over.FileId != 0 && _index.PathOf(over.Guid) != null) { Add(over); skip.Add(Key(c["m_OriginalClip"])); }
                    }
                    ControllerClips(d.Body["m_Controller"].Guid, list, depth + 1, skip);
                }
            }
        }

        // ---------------------------------------------------------------- material

        /// <summary>
        /// Material properties in one shape: older Unity writes each of m_TexEnvs / m_Floats / m_Colors as a list of
        /// one-key maps ("- _MainTex: ..."), newer Unity as one map ("_MainTex: ..."). Returns the list shape.
        /// </summary>
        static YNode SavedProperties(YNode p)
        {
            YNode AsList(YNode n) => n.Map == null ? n
                : new YNode { List = n.Map.Select(kv => new YNode { Map = new Dictionary<string, YNode> { [kv.Key] = kv.Value } }).ToList() };
            return new YNode
            {
                Map = new Dictionary<string, YNode>
                {
                    ["m_TexEnvs"] = AsList(p["m_TexEnvs"]),
                    ["m_Floats"] = AsList(p["m_Floats"]),
                    ["m_Colors"] = AsList(p["m_Colors"]),
                },
            };
        }

        MaterialData ReadMaterial(YNode m)
        {
            var mat = new MaterialData { Name = m["m_Name"].Str };
            var props = SavedProperties(m["m_SavedProperties"]);
            string Tex(string name)
            {
                foreach (var e in props["m_TexEnvs"].Items)
                    if (e.Has(name)) return _index.PathOf(e[name]["m_Texture"].Guid);
                return null;
            }
            float? Float(string name)
            {
                foreach (var e in props["m_Floats"].Items) if (e.Has(name)) return e[name].F;
                return null;
            }
            string main = ShaderMainTexture(m["m_Shader"]);
            mat.Texture = (main != null ? Tex(main) : null) ?? Tex("_MainTex") ?? Tex("_BaseMap") ?? Tex("_BaseColorMap") ?? Tex("_Albedo")
                          ?? GuessMainTexture(props);
            // _AlphaR is transparency only for shaders that declare it and cut/blend with it (DiffuseAlphaSplit);
            // others keep a mask there (DiffuseWrap's "_ase" textures)
            var shader = ShaderInfo(m["m_Shader"]);
            mat.AlphaTexture = Tex("_AlphaR");
            if (shader.known ? !shader.alphaR
                : mat.AlphaTexture != null && Path.GetFileNameWithoutExtension(mat.AlphaTexture).EndsWith("_ase", StringComparison.OrdinalIgnoreCase))
                mat.AlphaTexture = null; // shader not in the folder: Grim Soul names its mask textures "*_ase"
            if (mat.Texture != null && !IsImage(mat.Texture)) mat.Texture = null;
            if (mat.AlphaTexture != null && !IsImage(mat.AlphaTexture)) mat.AlphaTexture = null;
            foreach (string colorName in new[] { "_BaseColor", "_Color" })
                foreach (var e in props["m_Colors"].Items)
                    if (e.Has(colorName))
                    {
                        var c = e[colorName];
                        mat.Color = new[] { c["r"].F, c["g"].F, c["b"].F, c["a"].F };
                    }
            mat.Cutoff = Float("_Cutoff") ?? 0.5f;
            // Standard shader: _Mode 1 cutout, 2 fade, 3 transparent; custom shaders: alpha test or blending in the source
            bool builtin = string.IsNullOrEmpty(m["m_Shader"].Guid) || m["m_Shader"].Guid.StartsWith("0000000000000000", StringComparison.Ordinal);
            int queue = m["m_CustomRenderQueue"].I;
            if (builtin || shader.known && shader.standardModes) mat.AlphaCut = (Float("_Mode") ?? 0) >= 1;
            else if (shader.known && shader.perMaterial)
            {
                // opaque by default; the material switches clipping / blending on (Toony Colors, URP Lit...)
                string kw = " " + m["m_ShaderKeywords"].Str + " " + string.Join(" ", m["m_ValidKeywords"].Items.Select(x => x.Str)) + " ";
                bool on(string name) => (Float(name) ?? 0) > 0.5f;
                mat.AlphaCut = kw.Contains(" _ALPHATEST_ON ") || kw.Contains(" _ALPHABLEND_ON ") || kw.Contains(" _ALPHAPREMULTIPLY_ON ")
                               || kw.Contains(" _SURFACE_TYPE_TRANSPARENT ") || on("_UseAlphaTest") || on("_AlphaClip") || on("_Surface")
                               || (Float("_DstBlend") ?? 0) != 0 || queue >= 2450;
            }
            else mat.AlphaCut = shader.alpha;
            mat.AlphaCut |= mat.AlphaTexture != null;
            // effects (ghosts, glows, auras): transparent shaders drawn after the solid geometry
            mat.Effect = mat.AlphaTexture == null && (shader.known && shader.transparent || queue >= 3000);
            return mat;
        }

        /// <summary>
        /// For custom shaders with their own texture names: the most colour-like texture that is set (not a normal,
        /// mask, emission... map), or else any texture that is set.
        /// </summary>
        string GuessMainTexture(YNode props)
        {
            string[] notColor = { "normal", "bump", "nrm", "mask", "emis", "metal", "rough", "spec", "occlu", "height", "parallax",
                                  "detail", "noise", "ramp", "matcap", "cube", "refl", "light", "dissolve", "flow", "alphar", "dist", "gloss" };
            string[] color = { "albedo", "diffuse", "main", "base", "color", "colour", "tex", "skin" };
            string best = null; int bestScore = int.MinValue;
            foreach (var e in props["m_TexEnvs"].Items)
                foreach (var kv in e.Map ?? new Dictionary<string, YNode>())
                {
                    string file = _index.PathOf(kv.Value["m_Texture"].Guid);
                    if (file == null || !IsImage(file)) continue;
                    string n = kv.Key.ToLowerInvariant();
                    int score = notColor.Any(n.Contains) ? -10 : 0;
                    if (color.Any(n.Contains)) score += 5;
                    if (score > bestScore) { bestScore = score; best = file; }
                }
            return best;
        }

        readonly ConcurrentDictionary<string, string> _mainTex = new ConcurrentDictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        /// <summary>The texture property a shader marks [MainTexture] (null if none, or the shader is not in the folder).</summary>
        string ShaderMainTexture(YNode shaderRef)
        {
            string file = _index.PathOf(shaderRef.Guid);
            if (file == null || !file.EndsWith(".shader", StringComparison.OrdinalIgnoreCase)) return null;
            return _mainTex.GetOrAdd(file, f =>
            {
                try
                {
                    var match = System.Text.RegularExpressions.Regex.Match(File.ReadAllText(f), @"\[MainTexture\][^\n_]*(_\w+)\s*\(");
                    return match.Success ? match.Groups[1].Value : "";
                }
                catch (IOException) { return ""; }
            }) is string r && r.Length > 0 ? r : null;
        }

        readonly ConcurrentDictionary<string, (bool known, bool alphaR, bool alpha, bool standardModes, bool perMaterial, bool transparent)> _shaders =
            new ConcurrentDictionary<string, (bool, bool, bool, bool, bool, bool)>(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// What a material's shader does with alpha, read from its .shader source (unknown for built-in shaders):
        /// alpha: it clips or blends; perMaterial: only when the material turns it on (Blend [_SrcBlend] [_DstBlend],
        /// an _ALPHATEST_ON toggle); transparent: it always blends (Transparent queue, a fixed alpha/additive Blend).
        /// </summary>
        (bool known, bool alphaR, bool alpha, bool standardModes, bool perMaterial, bool transparent) ShaderInfo(YNode shaderRef)
        {
            string guid = shaderRef.Guid;
            if (string.IsNullOrEmpty(guid)) return default;
            return _shaders.GetOrAdd(guid, g =>
            {
                string path = _index.PathOf(g);
                if (path == null || !path.EndsWith(".shader", StringComparison.OrdinalIgnoreCase) || !File.Exists(path)) return default;
                string src = File.ReadAllText(path);
                string low = src.ToLowerInvariant();
                var rx = System.Text.RegularExpressions.Regex.IsMatch(low, @"\bblend\s+(srcalpha|one\s+one)");
                bool transparent = low.Contains("\"queue\"=\"transparent") || low.Contains("alpha:") || rx;
                bool alpha = transparent || low.Contains("alphatest") || low.Contains("clip(") || low.Contains("transparentcutout");
                bool perMaterial = !transparent && (low.Contains("blend [_srcblend]") || src.Contains("_ALPHATEST_ON") || src.Contains("_SURFACE_TYPE_TRANSPARENT"));
                bool declaresAlphaR = System.Text.RegularExpressions.Regex.IsMatch(src, @"(?m)^\s*(\[[^\]]*\]\s*)*_AlphaR\s*\(");
                bool modes = low.Contains("_mode") && low.Contains("_alphatest_on");
                return (true, declaresAlphaR && alpha, alpha, modes, perMaterial, transparent);
            });
        }

        public static bool IsImage(string path)
        {
            string e = Path.GetExtension(path).ToLowerInvariant();
            return e == ".png" || e == ".jpg" || e == ".jpeg" || e == ".bmp" || e == ".tga" || e == ".gif" || e == ".tif" || e == ".tiff";
        }

        // ---------------------------------------------------------------- mesh

        public static MeshData ReadMesh(YNode m)
        {
            var mesh = new MeshData { Name = m["m_Name"].Str };
            int vertexCount;
            uint[] indices;
            var cm = m["m_CompressedMesh"];
            if (cm["m_Vertices"]["m_NumItems"].I > 0)
            {
                ReadCompressed(cm, mesh, out vertexCount, out indices);
            }
            else
            {
                ReadVertexData(m["m_VertexData"], mesh, out vertexCount);
                byte[] ib = m["m_IndexBuffer"].Hex();
                bool i32 = m["m_IndexFormat"].I == 1;
                indices = new uint[ib.Length / (i32 ? 4 : 2)];
                for (int i = 0; i < indices.Length; i++)
                    indices[i] = i32 ? BitConverter.ToUInt32(ib, i * 4) : BitConverter.ToUInt16(ib, i * 2);
            }
            if (mesh.Positions == null || vertexCount == 0) throw new Exception("mesh has no vertices (data may be stored in a .resS stream file)");

            // sub-meshes: firstByte counts bytes of the index buffer (2 per index for 16-bit meshes)
            bool idx32 = m["m_IndexFormat"].I == 1;
            foreach (var sm in m["m_SubMeshes"].Items)
            {
                int first = (int)(sm["firstByte"].L / (idx32 ? 4 : 2));
                int count = sm["indexCount"].I;
                int topology = sm["topology"].I;
                int baseVertex = sm["baseVertex"].I;
                var tri = new List<int>();
                if (topology == 0)
                {
                    for (int i = 0; i + 2 < count && first + i + 2 < indices.Length; i += 3)
                    {
                        tri.Add((int)indices[first + i] + baseVertex);
                        tri.Add((int)indices[first + i + 1] + baseVertex);
                        tri.Add((int)indices[first + i + 2] + baseVertex);
                    }
                }
                else if (topology == 1) // quads
                {
                    for (int i = 0; i + 3 < count && first + i + 3 < indices.Length; i += 4)
                    {
                        int a = (int)indices[first + i] + baseVertex, b = (int)indices[first + i + 1] + baseVertex,
                            c = (int)indices[first + i + 2] + baseVertex, d = (int)indices[first + i + 3] + baseVertex;
                        tri.AddRange(new[] { a, b, c, a, c, d });
                    }
                }
                mesh.SubMeshes.Add(tri.ToArray());
            }

            var bind = m["m_BindPose"].Items.ToList();
            if (bind.Count > 0)
            {
                mesh.BindPoses = new M4[bind.Count];
                for (int b = 0; b < bind.Count; b++)
                {
                    var mm = new M4 { M = new double[4, 4] };
                    for (int r = 0; r < 4; r++)
                        for (int c = 0; c < 4; c++) mm.M[r, c] = bind[b]["e" + r + c].F;
                    mesh.BindPoses[b] = mm;
                }
            }
            if (mesh.BoneIndex == null) ReadOldSkin(m["m_Skin"], mesh, vertexCount);
            if (mesh.BindPoses == null) { mesh.BoneIndex = null; mesh.BoneWeight = null; }
            return mesh;
        }

        /// <summary>Unity 5-2018 kept bone weights in m_Skin (one BoneWeight per vertex).</summary>
        static void ReadOldSkin(YNode skin, MeshData mesh, int n)
        {
            var list = skin.Items.ToList();
            if (list.Count != n || n == 0) return;
            mesh.BoneIndex = new int[n * 4];
            mesh.BoneWeight = new float[n * 4];
            for (int v = 0; v < n; v++)
                for (int k = 0; k < 4; k++)
                {
                    mesh.BoneWeight[v * 4 + k] = list[v]["weight[" + k + "]"].F;
                    mesh.BoneIndex[v * 4 + k] = list[v]["boneIndex[" + k + "]"].I;
                }
        }

        /// <summary>
        /// Plain vertex data: 14 channels (position, normal, tangent, colour, uv0-7, blend weights, blend indices),
        /// each in a stream; a stream is vertexCount * stride bytes and streams start 16-byte aligned.
        /// </summary>
        static void ReadVertexData(YNode vd, MeshData mesh, out int vertexCount)
        {
            int n = vertexCount = vd["m_VertexCount"].I;
            byte[] data = vd["_typelessdata"].Hex();
            var ch = vd["m_Channels"].Items.ToList();
            if (n == 0 || ch.Count == 0) return;
            int streams = ch.Max(c => c["stream"].I) + 1;
            var stride = new int[streams];
            foreach (var c in ch)
            {
                int dim = c["dimension"].I & 0xF;
                if (dim == 0) continue;
                int s = c["stream"].I;
                stride[s] = Math.Max(stride[s], c["offset"].I + dim * FormatSize(c["format"].I, ch.Count));
            }
            var start = new int[streams];
            int pos = 0;
            for (int s = 0; s < streams; s++)
            {
                start[s] = pos;
                pos += n * stride[s];
                pos = (pos + 15) & ~15;
            }
            // channel layout for older Unity (8 channels: pos, normal, color, uv0, uv1, uv2, uv3, tangent)
            bool old = ch.Count == 8;
            int cPos = 0, cNrm = 1, cUv = old ? 3 : 4, cW = 12, cI = 13;

            float[] Read(int ci, out int dim)
            {
                dim = 0;
                if (ci >= ch.Count) return null;
                var c = ch[ci];
                dim = c["dimension"].I & 0xF;
                if (dim == 0) return null;
                int fmt = c["format"].I, s = c["stream"].I, off = c["offset"].I, size = FormatSize(fmt, ch.Count);
                var r = new float[n * dim];
                for (int v = 0; v < n; v++)
                    for (int k = 0; k < dim; k++)
                    {
                        int at = start[s] + v * stride[s] + off + k * size;
                        if (at + size > data.Length) return null;
                        r[v * dim + k] = Decode(data, at, fmt, ch.Count);
                    }
                return r;
            }

            float[] p = Read(cPos, out int pd);
            if (p == null) return;
            mesh.Positions = new V3[n];
            for (int v = 0; v < n; v++) mesh.Positions[v] = new V3(p[v * pd], p[v * pd + 1], pd > 2 ? p[v * pd + 2] : 0);
            float[] nr = Read(cNrm, out int nd);
            if (nr != null && nd >= 3)
            {
                mesh.Normals = new V3[n];
                for (int v = 0; v < n; v++) mesh.Normals[v] = new V3(nr[v * nd], nr[v * nd + 1], nr[v * nd + 2]);
            }
            float[] uv = Read(cUv, out int ud);
            if (uv != null && ud >= 2)
            {
                mesh.Uv = new V2[n];
                for (int v = 0; v < n; v++) mesh.Uv[v] = new V2(uv[v * ud], uv[v * ud + 1]);
            }
            if (!old)
            {
                float[] w = Read(cW, out int wd), bi = Read(cI, out int bd);
                if (bi != null)
                {
                    mesh.BoneIndex = new int[n * 4];
                    mesh.BoneWeight = new float[n * 4];
                    for (int v = 0; v < n; v++)
                        for (int k = 0; k < 4; k++)
                        {
                            mesh.BoneIndex[v * 4 + k] = k < bd ? (int)bi[v * bd + k] : 0;
                            // one-bone meshes store no weight channel: the single bone gets everything
                            mesh.BoneWeight[v * 4 + k] = w != null ? (k < wd ? w[v * wd + k] : 0) : (k == 0 ? 1 : 0);
                        }
                }
            }
        }

        /// <summary>Byte size of a vertex format. 2019+ (14 channels): VertexFormat; older: VertexChannelFormat.</summary>
        static int FormatSize(int fmt, int channels)
        {
            if (channels == 8) return fmt == 0 ? 4 : fmt == 1 ? 2 : fmt == 2 ? 1 : fmt == 3 ? 1 : 4; // float, half, color, byte, int
            switch (fmt)
            {
                case 0: case 10: case 11: return 4;
                case 1: case 4: case 5: case 8: case 9: return 2;
                default: return 1;
            }
        }

        static float Decode(byte[] d, int at, int fmt, int channels)
        {
            if (channels == 8)
            {
                switch (fmt)
                {
                    case 0: return BitConverter.ToSingle(d, at);
                    case 1: return Half(BitConverter.ToUInt16(d, at));
                    case 2: return d[at] / 255f;
                    case 3: return d[at];
                    default: return BitConverter.ToInt32(d, at);
                }
            }
            switch (fmt)
            {
                case 0: return BitConverter.ToSingle(d, at);
                case 1: return Half(BitConverter.ToUInt16(d, at));
                case 2: return d[at] / 255f;
                case 3: return Math.Max((sbyte)d[at] / 127f, -1f);
                case 4: return BitConverter.ToUInt16(d, at) / 65535f;
                case 5: return Math.Max(BitConverter.ToInt16(d, at) / 32767f, -1f);
                case 6: return d[at];
                case 7: return (sbyte)d[at];
                case 8: return BitConverter.ToUInt16(d, at);
                case 9: return BitConverter.ToInt16(d, at);
                case 10: return BitConverter.ToUInt32(d, at);
                default: return BitConverter.ToInt32(d, at);
            }
        }

        static float Half(ushort h)
        {
            int s = (h >> 15) & 1, e = (h >> 10) & 0x1F, m = h & 0x3FF;
            float v = e == 0 ? m / 1024f * (float)Math.Pow(2, -14) : e == 31 ? float.PositiveInfinity : (1 + m / 1024f) * (float)Math.Pow(2, e - 15);
            return s == 1 ? -v : v;
        }

        // ---- compressed meshes (Mesh Compression Low/Medium/High): values bit-packed in PackedBitVectors

        sealed class Packed
        {
            public int NumItems, BitSize;
            public float Range, Start;
            public byte[] Data;

            public Packed(YNode n)
            {
                NumItems = n["m_NumItems"].I;
                Range = n["m_Range"].F;
                Start = n["m_Start"].F;
                Data = n["m_Data"].Hex();
                BitSize = n.Has("m_BitSize") ? n["m_BitSize"].I : 0;
            }

            public uint[] Ints()
            {
                var r = new uint[NumItems];
                int bitPos = 0, index = 0;
                for (int i = 0; i < NumItems; i++)
                {
                    int bits = 0;
                    ulong x = 0;
                    while (bits < BitSize)
                    {
                        x |= (ulong)(Data[index] >> bitPos) << bits;
                        int num = Math.Min(BitSize - bits, 8 - bitPos);
                        bitPos += num;
                        bits += num;
                        if (bitPos == 8) { index++; bitPos = 0; }
                    }
                    r[i] = (uint)(x & ((1UL << BitSize) - 1));
                }
                return r;
            }

            /// <summary>Floats: each value is Start + x * Range / (2^BitSize - 1). Reads <paramref name="count"/> items from <paramref name="first"/>.</summary>
            public float[] Floats(int first = 0, int count = -1)
            {
                if (count < 0) count = NumItems - first;
                var r = new float[count];
                long bitPos = (long)BitSize * first;
                int index = (int)(bitPos / 8);
                int bp = (int)(bitPos % 8);
                double max = (1UL << BitSize) - 1;
                for (int i = 0; i < count; i++)
                {
                    int bits = 0;
                    ulong x = 0;
                    while (bits < BitSize)
                    {
                        x |= (ulong)(Data[index] >> bp) << bits;
                        int num = Math.Min(BitSize - bits, 8 - bp);
                        bp += num;
                        bits += num;
                        if (bp == 8) { index++; bp = 0; }
                    }
                    x &= (1UL << BitSize) - 1;
                    r[i] = max > 0 ? (float)(x * (double)Range / max + Start) : Start;
                }
                return r;
            }
        }

        static void ReadCompressed(YNode cm, MeshData mesh, out int n, out uint[] indices)
        {
            var pv = new Packed(cm["m_Vertices"]);
            n = pv.NumItems / 3;
            float[] p = pv.Floats();
            mesh.Positions = new V3[n];
            for (int v = 0; v < n; v++) mesh.Positions[v] = new V3(p[v * 3], p[v * 3 + 1], p[v * 3 + 2]);

            var puv = new Packed(cm["m_UV"]);
            if (puv.NumItems > 0)
            {
                uint info = (uint)cm["m_UVInfo"].L;
                int dim = 2;
                if (info != 0)
                {
                    uint bits = info & 0xF; // first UV channel: bit 2 = exists, bits 0-1 = dimension - 1
                    if ((bits & 4) != 0) dim = 1 + (int)(bits & 3);
                }
                if (puv.NumItems >= n * dim)
                {
                    float[] uv = puv.Floats(0, n * dim);
                    mesh.Uv = new V2[n];
                    for (int v = 0; v < n; v++) mesh.Uv[v] = new V2(uv[v * dim], dim > 1 ? uv[v * dim + 1] : 0);
                }
            }

            var pn = new Packed(cm["m_Normals"]);
            if (pn.NumItems > 0)
            {
                float[] nd = pn.Floats();
                uint[] signs = new Packed(cm["m_NormalSigns"]).Ints();
                int count = pn.NumItems / 2;
                if (count == n)
                {
                    mesh.Normals = new V3[n];
                    for (int v = 0; v < n; v++)
                    {
                        float x = nd[v * 2], y = nd[v * 2 + 1];
                        float zz = 1 - x * x - y * y, z;
                        if (zz >= 0) z = (float)Math.Sqrt(zz);
                        else
                        {
                            z = 0;
                            float l = (float)Math.Sqrt(x * x + y * y);
                            if (l > 0) { x /= l; y /= l; }
                        }
                        if (v < signs.Length && signs[v] == 0) z = -z;
                        mesh.Normals[v] = new V3(x, y, z);
                    }
                }
            }

            // weights: up to 4 per vertex, each 0..31; a vertex ends when its weights reach 31 or after 3 (the 4th is the rest)
            var pw = new Packed(cm["m_Weights"]);
            if (pw.NumItems > 0)
            {
                uint[] w = pw.Ints();
                uint[] bi = new Packed(cm["m_BoneIndices"]).Ints();
                mesh.BoneIndex = new int[n * 4];
                mesh.BoneWeight = new float[n * 4];
                int vert = 0, j = 0, sum = 0, bpos = 0;
                for (int i = 0; i < w.Length && vert < n; i++)
                {
                    mesh.BoneWeight[vert * 4 + j] = w[i] / 31f;
                    mesh.BoneIndex[vert * 4 + j] = bpos < bi.Length ? (int)bi[bpos++] : 0;
                    j++;
                    sum += (int)w[i];
                    if (sum >= 31)
                    {
                        vert++; j = 0; sum = 0;
                    }
                    else if (j == 3)
                    {
                        mesh.BoneWeight[vert * 4 + 3] = (31 - sum) / 31f;
                        mesh.BoneIndex[vert * 4 + 3] = bpos < bi.Length ? (int)bi[bpos++] : 0;
                        vert++; j = 0; sum = 0;
                    }
                }
            }

            indices = new Packed(cm["m_Triangles"]).Ints();
        }

        // ---------------------------------------------------------------- animation clip

        /// <summary>
        /// Reads an AnimationClip's curves (position, quaternion rotation, euler rotation, scale) for the transforms
        /// under <paramref name="owner"/> (the Animator's node; paths are relative to it) and bakes them at 30 fps.
        /// </summary>
        public static Clip ReadClip(YNode c, Scene scene, int owner, HashSet<string> skipBones = null)
        {
            var clip = new Clip { Name = c["m_Name"].Str, Fps = 30 };
            float sr = c["m_SampleRate"].F;
            var settings = c["m_AnimationClipSettings"];
            clip.Loop = settings["m_LoopTime"].Str == "1";

            // node lookup by path relative to the owner
            var byPath = NodePaths(scene, owner);

            var curves = new Dictionary<int, (Curve t, Curve r, Curve e, Curve s, int order)>();
            void Add(string list, int kind)
            {
                foreach (var item in c[list].Items)
                {
                    if (!byPath.TryGetValue(PathKey(item["path"].Str), out int node)) continue;
                    if (skipBones != null && skipBones.Contains(scene.Nodes[node].Name)) continue;
                    var curve = new Curve(item["curve"], kind == 1 ? 4 : 3);
                    if (curve.Keys.Count == 0) continue;
                    curves.TryGetValue(node, out var e);
                    if (kind == 0) e.t = curve;
                    else if (kind == 1) e.r = curve;
                    else if (kind == 2) { e.e = curve; e.order = item["curve"].Has("m_RotationOrder") ? item["curve"]["m_RotationOrder"].I : 4; }
                    else e.s = curve;
                    curves[node] = e;
                }
            }
            Add("m_PositionCurves", 0);
            Add("m_RotationCurves", 1);
            Add("m_EulerCurves", 2);
            Add("m_ScaleCurves", 3);

            float length = 0;
            foreach (var e in curves.Values)
                foreach (var cv in new[] { e.t, e.r, e.e, e.s })
                    if (cv != null) length = Math.Max(length, cv.Keys[cv.Keys.Count - 1].Time);
            float start = settings.Has("m_StartTime") ? settings["m_StartTime"].F : 0;
            float stop = settings.Has("m_StopTime") ? settings["m_StopTime"].F : length;
            if (stop <= start) stop = length;
            clip.Length = Math.Max(0, stop - start);

            int frames = Math.Max(2, (int)Math.Ceiling(clip.Length * clip.Fps - 1e-4) + 1);
            foreach (var kv in curves)
            {
                var e = kv.Value;
                var tr = new Track { Node = kv.Key, Times = new float[frames] };
                if (e.t != null) tr.T = new V3[frames];
                if (e.r != null || e.e != null) tr.R = new Quat[frames];
                if (e.s != null) tr.S = new V3[frames];
                var buf = new float[4];
                for (int f = 0; f < frames; f++)
                {
                    float time = Math.Min(f / clip.Fps, clip.Length);
                    tr.Times[f] = time;
                    float at = start + time;
                    if (e.t != null) { e.t.Eval(at, buf); tr.T[f] = new V3(buf[0], buf[1], buf[2]); }
                    if (e.s != null) { e.s.Eval(at, buf); tr.S[f] = new V3(buf[0], buf[1], buf[2]); }
                    if (e.r != null) { e.r.Eval(at, buf); tr.R[f] = new Quat(buf[0], buf[1], buf[2], buf[3]).Normalized; }
                    else if (e.e != null) { e.e.Eval(at, buf); tr.R[f] = Quat.Euler(buf[0], buf[1], buf[2], e.order); }
                    if (tr.R != null && f > 0 && Quat.Dot(tr.R[f - 1], tr.R[f]) < 0) tr.R[f] = tr.R[f].Negated;
                }
                clip.Tracks.Add(tr);
            }
            return clip;
        }

        /// <summary>A Unity AnimationCurve of vectors: Hermite between keys using in/out slopes (weights ignored).</summary>
        internal sealed class Curve
        {
            public struct Key { public float Time; public float[] V, In, Out; }
            public readonly List<Key> Keys = new List<Key>();
            readonly int _dim;

            public Curve(List<Key> keys, int dim) { _dim = dim; Keys.AddRange(keys); }

            public Curve(YNode curve, int dim)
            {
                _dim = dim;
                foreach (var k in curve["m_Curve"].Items)
                    Keys.Add(new Key { Time = k["time"].F, V = Vec(k["value"]), In = Vec(k["inSlope"]), Out = Vec(k["outSlope"]) });
            }

            float[] Vec(YNode n)
            {
                var r = new float[_dim];
                if (_dim == 1) { r[0] = n.F; return r; }
                r[0] = n["x"].F; r[1] = n["y"].F; r[2] = n["z"].F;
                if (_dim > 3) r[3] = n["w"].F;
                return r;
            }

            public void Eval(float t, float[] o)
            {
                if (t <= Keys[0].Time || Keys.Count == 1) { Copy(Keys[0].V, o); return; }
                var last = Keys[Keys.Count - 1];
                if (t >= last.Time) { Copy(last.V, o); return; }
                int i = 0;
                while (i < Keys.Count - 2 && Keys[i + 1].Time <= t) i++;
                Key a = Keys[i], b = Keys[i + 1];
                float dt = b.Time - a.Time;
                if (dt <= 0) { Copy(b.V, o); return; }
                float s = (t - a.Time) / dt, s2 = s * s, s3 = s2 * s;
                float h00 = 2 * s3 - 3 * s2 + 1, h10 = s3 - 2 * s2 + s, h01 = -2 * s3 + 3 * s2, h11 = s3 - s2;
                for (int k = 0; k < _dim; k++)
                {
                    float m0 = a.Out[k], m1 = b.In[k];
                    // infinite slopes mark stepped (constant) keys
                    if (float.IsInfinity(m0) || float.IsInfinity(m1) || float.IsNaN(m0) || float.IsNaN(m1)) { o[k] = a.V[k]; continue; }
                    o[k] = h00 * a.V[k] + h10 * dt * m0 + h01 * b.V[k] + h11 * dt * m1;
                }
            }

            void Copy(float[] v, float[] o) { for (int k = 0; k < _dim; k++) o[k] = v[k]; }
        }
    }
}

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace UnityModelTool
{
    /// <summary>
    /// Finding animations for an Animator whose prefab names no controller (projects that assign controllers from
    /// code at runtime). Nothing in the files links the two, so a controller is chosen when
    /// - its clips move this model's bones (most of their curve paths exist under the Animator), and
    /// - its name shares a word with the prefab, its Avatar or its meshes ("hero_vlaston_lp_game" for a prefab whose
    ///   avatar is "vlaston_mpAvatar"), the best such score winning.
    /// When no controller qualifies, loose .anim clips that fit are used if there are only a few; otherwise nothing is
    /// guessed and the log names the candidates (the window's "Add animations…" loads any of them).
    /// </summary>
    public partial class UnityReader
    {
        /// <summary>Per .anim file: the transform paths its curves animate (read once per run).</summary>
        static readonly ConcurrentDictionary<string, string[]> _clipPaths = new ConcurrentDictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);

        static string[] ClipPaths(string file) => _clipPaths.GetOrAdd(file, f =>
        {
            var set = new HashSet<string>();
            try
            {
                using (var r = new StreamReader(f))
                {
                    string line;
                    while ((line = r.ReadLine()) != null)
                    {
                        if (line.StartsWith("  m_FloatCurves:", StringComparison.Ordinal)) break;
                        if (line.StartsWith("    path: ", StringComparison.Ordinal)) set.Add(UnityReader.PathKey(line.Substring(10).Trim()));
                    }
                }
            }
            catch (IOException) { }
            return set.ToArray();
        });

        static readonly HashSet<string> StopWords = new HashSet<string>
        {
            "lp", "hp", "mp", "low", "hi", "high", "game", "battle", "lobby", "looby", "anim", "animctrl", "ctrl", "controller",
            "animator", "animatorcontroller", "animationcontroller", "primary", "skin", "hero", "gold", "silver", "avatar",
            "rig", "mesh", "model", "prefab", "the", "lod", "new", "default", "base", "main", "body",
        };

        /// <summary>Words of a name: split at case changes, digits and separators, lower case, 3+ letters, no filler words.</summary>
        static IEnumerable<string> Words(string s)
        {
            var w = new StringBuilder();
            var list = new List<string>();
            void Flush() { if (w.Length >= 3) list.Add(w.ToString().ToLowerInvariant()); w.Clear(); }
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if (!char.IsLetter(c)) { Flush(); continue; }
                if (char.IsUpper(c) && i > 0 && char.IsLower(s[i - 1])) Flush();
                w.Append(c);
            }
            Flush();
            return list.Where(x => !StopWords.Contains(x));
        }

        /// <summary>
        /// The node the clips' curve paths start from. Normally the Animator's own node, but some prefabs put the
        /// Animator one level above the rig (an outer "HeroArcher_Hi_prod" whose clips animate "root/pelvis/..." of
        /// the inner model): then the node under the owner from which most of the paths resolve is used.
        /// </summary>
        int BindingRoot(Scene scene, int owner, List<ClipRef> refs)
        {
            var sample = refs.Where(r => !r.Model).Take(5).SelectMany(r => ClipPaths(r.File))
                .Where(p => p.Length > 0).Distinct().ToArray();
            if (sample.Length == 0) return owner;
            int Hits(int node) { var bp = NodePaths(scene, node); return sample.Count(bp.ContainsKey); }
            int best = owner, bestHits = Hits(owner);
            if (bestHits >= sample.Length * 0.6) return owner;
            string first = sample[0].Split('/')[0];
            var stack = new Stack<int>(scene.Nodes[owner].Children);
            while (stack.Count > 0)
            {
                int n = stack.Pop();
                foreach (int ch in scene.Nodes[n].Children) stack.Push(ch);
                if (!scene.Nodes[n].Children.Any(ch => scene.Nodes[ch].Name == first)) continue;
                int h = Hits(n);
                if (h > bestHits) { best = n; bestHits = h; }
            }
            return best;
        }

        static readonly object _linkLock = new object();
        static GuidIndex _linkIndex;
        static Dictionary<string, List<(string controller, string prefab)>> _links;
        static Dictionary<string, HashSet<string>> _prefabSources;
        static HashSet<string> _usedControllers = new HashSet<string>();   // controller guids some prefab sets   // prefab guid -> mesh / model / base prefab guids

        /// <summary>
        /// Mesh / model guid -> controllers set (in the file, not from code) on prefabs built from it. A display skin
        /// with no controller usually shares its meshes with the game's unit prefab, which has one.
        /// </summary>
        Dictionary<string, List<(string controller, string prefab)>> ControllerLinks()
        {
            lock (_linkLock)
            {
                if (_links != null && _linkIndex == _index) return _links;
                var sources = new Dictionary<string, HashSet<string>>();     // prefab guid -> mesh/model/base-prefab guids
                var controllers = new Dictionary<string, HashSet<string>>(); // prefab guid -> controller guids
                var files = new Dictionary<string, string>();
                var rx = new System.Text.RegularExpressions.Regex(@"^\s*(m_Mesh|m_SourcePrefab|m_Controller|m_ParentPrefab): \{fileID: (-?\d+), guid: ([0-9a-f]{32})");
                foreach (string file in _index.AllWithExtension(".prefab"))
                {
                    string g = GuidOf(file);
                    if (g == null) continue;
                    files[g] = file;
                    var src = sources[g] = new HashSet<string>();
                    var ctl = controllers[g] = new HashSet<string>();
                    try
                    {
                        foreach (string line in File.ReadLines(file))
                        {
                            if (line.IndexOf("guid: ", StringComparison.Ordinal) < 0) continue;
                            var m = rx.Match(line);
                            if (!m.Success || m.Groups[2].Value == "0" || m.Groups[3].Value.StartsWith("0000000000000000", StringComparison.Ordinal)) continue;
                            if (m.Groups[1].Value == "m_Controller") ctl.Add(m.Groups[3].Value);
                            else src.Add(m.Groups[3].Value);
                        }
                    }
                    catch (IOException) { }
                }
                // a variant / nested prefab is also built from what its base prefab is built from
                for (int pass = 0; pass < 3; pass++)
                    foreach (var kv in sources)
                        foreach (string s in kv.Value.ToList())
                            if (sources.TryGetValue(s, out var inner)) kv.Value.UnionWith(inner);
                var links = new Dictionary<string, List<(string, string)>>();
                foreach (var kv in sources)
                    foreach (string c in controllers[kv.Key])
                        foreach (string s in kv.Value)
                        {
                            if (!links.TryGetValue(s, out var l)) links[s] = l = new List<(string, string)>();
                            l.Add((c, files[kv.Key]));
                        }
                // shared generic pieces (a VFX prefab, a quad mesh used by many units) say nothing about the model
                foreach (string s in links.Where(kv => kv.Value.Select(x => x.Item1).Distinct().Count() > 3).Select(kv => kv.Key).ToList())
                    links.Remove(s);
                _linkIndex = _index;
                _prefabSources = sources;
                _usedControllers = new HashSet<string>(controllers.Values.SelectMany(x => x));
                return _links = links;
            }
        }

        void GuessClips(Scene scene, int owner, List<ClipRef> refs, HashSet<string> humanBones, bool humanoid, string avatarGuid)
        {
            var byPath = NodePaths(scene, owner);
            bool Fits(string anim)
            {
                var paths = ClipPaths(anim);
                if (paths.Length == 0) return humanoid;   // muscle-only (humanoid) clip: fits any humanoid
                int hit = paths.Count(p => p.Length > 0 && byPath.ContainsKey(p));
                return hit >= Math.Min(3, paths.Length) && hit >= paths.Length * 0.6;
            }

            // what this model is called: prefab, owner, avatar file and mesh names
            var mine = new HashSet<string>(Words(scene.Name).Concat(Words(scene.Nodes[owner].Name))
                .Concat(scene.Meshes.SelectMany(m => Words(m.Name ?? ""))));
            string avatarFile = _index.PathOf(avatarGuid);
            if (avatarFile != null) foreach (var w in Words(Path.GetFileNameWithoutExtension(avatarFile))) mine.Add(w);

            var candidates = new List<(string file, int score, List<ClipRef> clips)>();
            foreach (string file in _index.AllWithExtension(".controller").Concat(_index.AllWithExtension(".overrideController")))
            {
                var list = new List<ClipRef>();
                ControllerClips(GuidOf(file), list, 0);
                var anims = list.Where(x => !x.Model).ToList();
                if (anims.Count == 0 || anims.Count(a => Fits(a.File)) < Math.Max(1, anims.Count / 2)) continue;
                // words of this model found anywhere in the controller's name ("demonMage" in "demonmage_lp_...")
                string flat = new string(Path.GetFileNameWithoutExtension(file).ToLowerInvariant().Where(char.IsLetter).ToArray());
                int score = mine.Where(w => w.Length >= 4 && flat.Contains(w)).Sum(w => w.Length)
                          + Words(Path.GetFileNameWithoutExtension(file)).Where(w => w.Length < 4 && mine.Contains(w)).Sum(w => w.Length);
                candidates.Add((file, score, list));
            }
            // controllers some prefab really uses beat leftovers nobody references
            ControllerLinks();   // fills _usedControllers
            bool Used(string file) => _usedControllers.Contains(GuidOf(file) ?? "");
            // strongest hint: another prefab built from the same meshes sets one of the fitting controllers
            var links = ControllerLinks();
            var linked = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);   // controller file -> prefab
            var mySources = new HashSet<string>(scene.SourceGuids);
            foreach (string g in scene.SourceGuids.ToList())
                if (_prefabSources.TryGetValue(g, out var more)) mySources.UnionWith(more);
            foreach (string s in mySources)
                if (links.TryGetValue(s, out var l))
                    foreach (var (ctl, prefab) in l)
                    {
                        string f = _index.PathOf(ctl);
                        if (f != null && !linked.ContainsKey(f)) linked[f] = prefab;
                    }
            var viaMesh = candidates.Where(c => linked.ContainsKey(c.file)).OrderByDescending(c => c.score).ThenByDescending(c => c.clips.Count).ToList();
            if (viaMesh.Count > 0)
            {
                refs.AddRange(viaMesh[0].clips);
                Warn($"{scene.Name}: the Animator has no controller in the prefab; using {Path.GetFileName(viaMesh[0].file)} " +
                     $"(set on {Path.GetFileName(linked[viaMesh[0].file])}, which uses the same meshes)");
                return;
            }

            var best = candidates.Where(c => c.score > 0).OrderByDescending(c => c.score).ThenByDescending(c => Used(c.file))
                .ThenByDescending(c => c.clips.Count).ToList();
            if (best.Count > 0)
            {
                refs.AddRange(best[0].clips);
                bool tie = best.Count > 1 && best[1].score == best[0].score && Used(best[1].file) == Used(best[0].file);
                Warn($"{scene.Name}: the Animator has no controller in the prefab; using {Path.GetFileName(best[0].file)} (its clips fit and its name matches" +
                     (tie ? $"; {Path.GetFileName(best[1].file)} matches as well, pick it with \"Add animations…\"" : "") + ")");
                return;
            }
            if (candidates.Count == 1)
            {
                refs.AddRange(candidates[0].clips);
                Warn($"{scene.Name}: the Animator has no controller in the prefab; using {Path.GetFileName(candidates[0].file)} (the only controller whose clips fit)");
                return;
            }

            // loose clips that fit, when they are few enough to be this model's own
            var fitting = _index.AllWithExtension(".anim").Where(f => ClipPaths(f).Length > 0 && Fits(f)).ToList();
            if (fitting.Count > 0 && fitting.Count <= 30 && candidates.Count == 0)
            {
                foreach (var f in fitting) refs.Add(new ClipRef { File = f });
                Warn($"{scene.Name}: the Animator has no controller in the prefab; showing the {fitting.Count} clips whose bones match this model");
                return;
            }
            if (candidates.Count > 0 || fitting.Count > 0)
                Warn($"{scene.Name}: the Animator has no controller in the prefab and several fit its skeleton (" +
                     string.Join(", ", candidates.OrderByDescending(c => c.score).Take(5).Select(c => Path.GetFileName(c.file))) +
                     (candidates.Count > 5 ? ", …" : "") + $"{(candidates.Count == 0 ? fitting.Count + " clips" : "")}): none guessed; use \"Add animations…\" to pick one");
        }

        // ---------------------------------------------------------------- clips picked by the user

        /// <summary>
        /// Adds the clips of a .controller / .overrideController, an .anim file or a model file to an already read
        /// scene, played from its (first) Animator, or the root. Returns how many clips were added.
        /// </summary>
        public int AddAnimations(Scene scene, string file)
        {
            int owner = scene.AnimatorNodes.Count > 0 ? scene.AnimatorNodes[0].node : 0;
            string avatar = scene.AnimatorNodes.Count > 0 ? scene.AnimatorNodes[0].avatarGuid : null;
            var comp = new Comp { Animation = true };
            if (avatar != null) comp.Avatar = new Ref { Guid = avatar, FileId = 9000000 };
            string guid = GuidOf(file);
            var refs = new List<ClipRef>();
            if (file.EndsWith(".controller", StringComparison.OrdinalIgnoreCase) || file.EndsWith(".overrideController", StringComparison.OrdinalIgnoreCase))
                ControllerClips(guid, refs, 0);
            else if (file.EndsWith(".anim", StringComparison.OrdinalIgnoreCase)) refs.Add(new ClipRef { File = file });
            else if (ModelAsset.IsModelFile(file))
            {
                var model = Model(file);
                int before = scene.Clips.Count;
                var names = NodeNames(scene, owner);
                foreach (var def in model.Clips())
                {
                    var c = model.Cut(def);
                    if (c == null) continue;
                    Retarget(c, model, names, owner, scene);
                    if (c.Tracks.Count > 0) scene.Clips.Add(c);
                }
                return scene.Clips.Count - before;
            }
            else throw new Exception("pick a .controller, .anim or .fbx file");
            int count = scene.Clips.Count;
            comp.Picked = refs;
            ReadAnimations(scene, new List<(int, Comp)> { (owner, comp) });
            return scene.Clips.Count - count;
        }
    }
}

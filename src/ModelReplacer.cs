using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace UnityModelTool
{
    /// <summary>
    /// "Replace model in game": puts the mesh, skeleton and animations of a new FBX into an existing game prefab,
    /// in place, so the game (and every asset that references the prefab) keeps working with no other change.
    ///
    /// What is kept: the prefab file and its GUID, the root object and every non-visual part (AI/NavMeshAgent,
    /// colliders, triggers, minimap icon, sound/effect slots), the Animator and its controller logic. Objects that
    /// hung on old bones (weapon slots, effect points) move to the matching new bone.
    /// What is replaced: the skinned meshes and the skeleton they use. Ragdoll parts on old bones (Rigidbody,
    /// colliders, joints) move to the matching new bone (same name, else same body part and side, see
    /// <see cref="BoneKey"/>) and are refitted (<see cref="FitPhysics"/>); without a match they are dropped.
    /// Animations: an AnimatorOverrideController swaps every clip of the game's controller for the FBX take with the
    /// same name ("Bear_Idle" ← "Idle", "Bear_Idle", "Armature|Idle"); states without a matching take keep theirs.
    ///
    /// The new assets go to a "NAME_Model" folder beside the prefab; the original prefab is saved once to
    /// "ModelToolBackup~/" beside it (Unity ignores folders ending in "~"). Flat prefabs only (no nested prefabs).
    /// </summary>
    public static class ModelReplacer
    {
        sealed class Doc
        {
            public string Cls;
            public long Id;
            public string Text;
            public string Field(string name)
            {
                var m = Regex.Match(Text, @"(?m)^  " + name + @": \{fileID: (-?\d+)");
                return m.Success ? m.Groups[1].Value : null;
            }
            public long Ref(string name) => long.TryParse(Field(name), out long v) ? v : 0;
            public string Guid(string name)
            {
                var m = Regex.Match(Text, @"(?m)^  " + name + @": \{fileID: -?\d+, guid: (\w+)");
                return m.Success ? m.Groups[1].Value : null;
            }
            public string Name => Regex.Match(Text, @"(?m)^  m_Name: ?(.*)$").Groups[1].Value.Trim();
        }

        static (string header, List<Doc> docs) Parse(string text)
        {
            text = text.Replace("\r\n", "\n");
            var parts = Regex.Split(text, @"\n(?=--- !u!)");
            var docs = new List<Doc>();
            foreach (string p in parts.Skip(1))
            {
                var m = Regex.Match(p, @"^--- !u!(\d+) &(-?\d+)");
                docs.Add(new Doc { Cls = m.Groups[1].Value, Id = long.Parse(m.Groups[2].Value), Text = p.TrimEnd('\n') + "\n" });
            }
            return (parts[0].TrimEnd('\n') + "\n", docs);
        }

        static List<long> RefList(Doc d, string field)
        {
            var m = Regex.Match(d.Text, @"(?m)^  " + field + @":\n((?:  - (?:component: )?\{fileID: -?\d+\}\n)*)");
            return m.Success ? Regex.Matches(m.Groups[1].Value, @"fileID: (-?\d+)").Cast<Match>().Select(x => long.Parse(x.Groups[1].Value)).ToList()
                             : new List<long>();
        }

        static void SetRefList(Doc d, string field, IEnumerable<long> ids, bool component)
        {
            var list = ids.ToList();
            string body = list.Count == 0 ? "  " + field + ": []\n"
                : "  " + field + ":\n" + string.Concat(list.Select(i => component ? $"  - component: {{fileID: {i}}}\n" : $"  - {{fileID: {i}}}\n"));
            var rx = new Regex(@"(?m)^  " + field + @":(?: \[\])?\n(?:  - (?:component: )?\{fileID: -?\d+\}\n)*");
            if (rx.IsMatch(d.Text)) d.Text = rx.Replace(d.Text, body.Replace("$", "$$"), 1);
        }

        static void SetField(Doc d, string field, string value) =>
            d.Text = Regex.Replace(d.Text, @"(?m)^  " + field + @": .*$", "  " + field + ": " + value.Replace("$", "$$"));

        /// <summary>The Assets folder a file is in (the project's root for GUID lookups).</summary>
        public static string AssetsRootOf(string path)
        {
            var dir = new DirectoryInfo(Path.GetDirectoryName(Path.GetFullPath(path)));
            while (dir != null && !dir.Name.Equals("Assets", StringComparison.OrdinalIgnoreCase)) dir = dir.Parent;
            return dir?.FullName;
        }

        /// <summary>
        /// A bone's body part and side in one spelling, so rigs with different naming styles can be matched:
        /// "Thigh.L", "L Thigh", "LeftUpLeg", "mixamorig:LeftUpLeg", "thigh_l" all give "thigh|l". Null for names that
        /// say nothing (an empty name).
        /// </summary>
        static string BoneKey(string name)
        {
            string n = name;
            int colon = n.LastIndexOfAny(new[] { ':', '|' });
            if (colon >= 0) n = n.Substring(colon + 1);
            n = Regex.Replace(n, @"(?i)^(bip\d*|def|org|mch|bone)[ _.\-]*", "");
            string side = "";
            var m = Regex.Match(n, @"(?i)^(left|right)|^(l|r)(?=[ _.\-]|(?-i:[A-Z]))|[ _.\-](l|r|left|right)$|(left|right)$");
            if (m.Success)
            {
                string s = (m.Groups[1].Value + m.Groups[2].Value + m.Groups[3].Value + m.Groups[4].Value).ToLowerInvariant();
                side = s.StartsWith("l") ? "l" : "r";
                n = n.Remove(m.Index, m.Length);
            }
            n = Regex.Replace(n.ToLowerInvariant(), @"[^a-z0-9]", "");
            if (n.Length == 0) return null;
            string part =
                n == "thigh" || n == "upleg" || n == "upperleg" || n == "hip" && side != "" ? "thigh" :
                n == "shin" || n == "calf" || n == "leg" || n == "lowerleg" || n == "knee" ? "shin" :
                n == "upperarm" || n == "arm" || n == "uparm" ? "upperarm" :
                n == "forearm" || n == "lowerarm" || n == "elbow" ? "forearm" :
                n == "clavicle" || n == "shoulder" || n == "collar" ? "clavicle" :
                n == "pelvis" || n == "hips" || n == "hip" ? "pelvis" :
                n == "chest" || n == "upperchest" || n == "ribcage" ? "chest" :
                n == "foot" || n == "ankle" ? "foot" :
                n == "hand" || n == "wrist" ? "hand" :
                n;
            return part + "|" + side;
        }

        static bool IsPhysics(string cls) => cls == "54" || cls == "65" || cls == "136" || cls == "135" || cls == "64" || cls == "144" || cls == "153";

        public static string Replace(GuidIndex index, string prefabPath, string fbxPath, Action<string> log)
        {
            prefabPath = Path.GetFullPath(prefabPath);
            string name = Path.GetFileNameWithoutExtension(prefabPath);
            string dir = Path.GetDirectoryName(prefabPath);
            var (header, docs) = Parse(File.ReadAllText(prefabPath));
            if (docs.Any(d => d.Cls == "1001")) throw new Exception("this prefab contains nested prefabs: only flat prefabs can be replaced for now");
            var byId = docs.ToDictionary(d => d.Id);
            var transforms = docs.Where(d => d.Cls == "4" || d.Cls == "224").ToList();
            var trOfGo = transforms.ToDictionary(t => t.Ref("m_GameObject"), t => t.Id);
            var goOfTr = transforms.ToDictionary(t => t.Id, t => t.Ref("m_GameObject"));
            var father = transforms.ToDictionary(t => t.Id, t => t.Ref("m_Father"));
            string GoName(long go) => byId.TryGetValue(go, out var g) ? g.Name : "";

            // ---- the parts to replace: skinned renderers and the skeleton they use
            var skinned = docs.Where(d => d.Cls == "137").ToList();
            if (skinned.Count == 0) throw new Exception("the prefab has no skinned mesh to replace");
            var animator = docs.FirstOrDefault(d => d.Cls == "95");
            long rootTr = transforms.First(t => t.Ref("m_Father") == 0).Id;
            long animTr = animator != null ? trOfGo[animator.Ref("m_GameObject")] : rootTr;
            var bones = new HashSet<long>();
            foreach (var s in skinned)
            {
                foreach (long b in RefList(s, "m_Bones")) if (b != 0) bones.Add(b);
                long rb = s.Ref("m_RootBone"); if (rb != 0) bones.Add(rb);
            }
            var skeleton = new HashSet<long>();           // bones and their ancestors below the Animator, plus the mesh objects
            foreach (long b in bones)
                for (long t = b; t != 0 && t != animTr && father.ContainsKey(t); t = father[t]) if (!skeleton.Add(t)) break;
            var meshGos = new HashSet<long>(skinned.Select(s => s.Ref("m_GameObject")));
            foreach (long go in meshGos) skeleton.Add(trOfGo[go]);
            var removedGo = new HashSet<long>(skeleton.Select(t => goOfTr[t]));
            if (removedGo.Contains(goOfTr[animTr])) throw new Exception("the Animator sits on a bone or mesh object: not supported");

            // the old body's size (for fitting the ragdoll colliders to the new one)
            V3? oldBody = null;
            var oldBoxes = new Dictionary<string, (V3 c, V3 e)>();
            try
            {
                var oldScene = new UnityReader(index).ReadPrefab(prefabPath);
                oldBody = BodySize(oldScene);
                oldBoxes = BoneBoxes(oldScene);
            }
            catch (Exception e) { log?.Invoke("  warning: could not read the old mesh (" + e.Message + "): colliders are sized by bone length"); }

            // ---- the new model as Unity assets (mesh, clips, textures; the game's material as template)
            string modelDir = Path.Combine(dir, name + "_Model");
            if (Directory.Exists(modelDir)) Directory.Delete(modelDir, true);
            string templateMat = null;
            var matRef = Regex.Match(skinned[0].Text, @"m_Materials:\n  - \{fileID: -?\d+, guid: (\w+)");
            if (matRef.Success)
            {
                templateMat = index.PathOf(matRef.Groups[1].Value);
                if (templateMat == null || !templateMat.EndsWith(".mat", StringComparison.OrdinalIgnoreCase)) templateMat = null;
            }
            var scene = FbxImporter.Read(fbxPath);
            BakeRoot(scene, log);
            var writer = new UnityWriter(scene, modelDir, templateMat);
            string genPrefab = writer.Write();
            var (_, ndocs) = Parse(File.ReadAllText(genPrefab));
            string genController = Directory.GetFiles(modelDir, "*.controller").FirstOrDefault();
            foreach (string f in new[] { genPrefab, genController }.Where(f => f != null)) { File.Delete(f); File.Delete(f + ".meta"); }

            var nTransforms = ndocs.Where(d => d.Cls == "4").ToList();
            long nRootTr = nTransforms.First(t => t.Ref("m_Father") == 0).Id;
            long nRootGo = nTransforms.First(t => t.Id == nRootTr).Ref("m_GameObject");
            ndocs = ndocs.Where(d => d.Id != nRootTr && d.Id != nRootGo && d.Ref("m_GameObject") != nRootGo).ToList();
            if (!ndocs.Any(d => d.Cls == "137")) throw new Exception(Path.GetFileName(fbxPath) + " has no skinned mesh (a mesh bound to bones)");
            // new ids that clash with the prefab's get fresh ones
            var used = new HashSet<long>(docs.Select(d => d.Id));
            var rnd = new Random();
            var clash = new Dictionary<long, long>();
            foreach (var d in ndocs)
                if (used.Contains(d.Id))
                {
                    long n; do n = ((long)rnd.Next(1, int.MaxValue) << 31) | (long)rnd.Next(0, int.MaxValue); while (used.Contains(n));
                    used.Add(n); clash[d.Id] = n;
                }
            foreach (var d in ndocs)
            {
                foreach (var kv in clash) d.Text = Regex.Replace(d.Text, @"(fileID: |&)" + kv.Key + @"\b", "${1}" + kv.Value);
                if (clash.TryGetValue(d.Id, out long nid)) d.Id = nid;
                if ((d.Cls == "4") && d.Ref("m_Father") == nRootTr) SetField(d, "m_Father", "{fileID: " + animTr + "}");
            }
            // new top nodes with no mesh or bone in them (an FBX exported from a game prefab carries its empty helper
            // objects: SfxContainer, Minimap...) are left out when the prefab already has one of that name
            {
                var nTr = ndocs.Where(d => d.Cls == "4").ToDictionary(d => d.Id);
                var nGoName = ndocs.Where(d => d.Cls == "1").ToDictionary(d => d.Id, d => d.Name);
                var useful = new HashSet<long>();
                foreach (var s in ndocs.Where(d => d.Cls == "137"))
                {
                    var ids = RefList(s, "m_Bones").Append(s.Ref("m_RootBone"))
                        .Append(nTr.Values.FirstOrDefault(t => t.Ref("m_GameObject") == s.Ref("m_GameObject"))?.Id ?? 0);
                    foreach (long b in ids)
                        for (long t = b; t != 0 && nTr.ContainsKey(t); t = nTr[t].Ref("m_Father")) if (!useful.Add(t)) break;
                }
                var keptTopNames = new HashSet<string>(docs.Where(d => (d.Cls == "4" || d.Cls == "224") && d.Ref("m_Father") == animTr && !skeleton.Contains(d.Id))
                    .Select(d => GoName(d.Ref("m_GameObject"))));
                var drop = new HashSet<long>();
                foreach (var top in nTr.Values.Where(t => t.Ref("m_Father") == animTr && !useful.Contains(t.Id)))
                {
                    if (!keptTopNames.Contains(nGoName.TryGetValue(top.Ref("m_GameObject"), out var nn) ? nn : "")) continue;
                    var stack = new Stack<long>(new[] { top.Id });
                    while (stack.Count > 0)
                    {
                        long t = stack.Pop();
                        drop.Add(t); drop.Add(nTr[t].Ref("m_GameObject"));
                        foreach (var c in nTr.Values.Where(c => c.Ref("m_Father") == t)) stack.Push(c.Id);
                    }
                }
                ndocs = ndocs.Where(d => !drop.Contains(d.Id) && !drop.Contains(d.Ref("m_GameObject"))).ToList();
            }
            var nById = ndocs.ToDictionary(d => d.Id);
            var newBoneByName = new Dictionary<string, (long tr, long go)>(StringComparer.Ordinal);
            foreach (var t in ndocs.Where(d => d.Cls == "4"))
            {
                long go = t.Ref("m_GameObject");
                string n = nById.TryGetValue(go, out var g) ? g.Name : "";
                if (!newBoneByName.ContainsKey(n)) newBoneByName[n] = (t.Id, go);
            }

            // ---- layers and tags: the game puts bones on its ragdoll layer and meshes on a render layer (Grim Soul:
            // 18 and 30); a new object takes those of the old one it replaces, or of the old rig / mesh in general
            {
                string LayerOf(Doc go) => Regex.Match(go.Text, @"(?m)^  m_Layer: (\d+)").Groups[1].Value;
                string TagOf(Doc go) => Regex.Match(go.Text, @"(?m)^  m_TagString: (.*)$").Groups[1].Value;
                var oldGo = removedGo.Where(byId.ContainsKey).Select(g => byId[g]).ToList();
                var oldByName = new Dictionary<string, Doc>();
                foreach (var g in oldGo) if (!oldByName.ContainsKey(g.Name)) oldByName[g.Name] = g;
                var oldMesh = oldGo.Where(g => meshGos.Contains(g.Id)).ToList();
                var oldBones = oldGo.Where(g => !meshGos.Contains(g.Id)).ToList();
                string boneLayer = oldBones.GroupBy(LayerOf).OrderByDescending(x => x.Count()).Select(x => x.Key).FirstOrDefault();
                string meshLayer = oldMesh.Select(LayerOf).FirstOrDefault() ?? boneLayer;
                var newMeshGos = new HashSet<long>(ndocs.Where(d => d.Cls == "137").Select(d => d.Ref("m_GameObject")));
                foreach (var g in ndocs.Where(d => d.Cls == "1"))
                {
                    string layer, tag = null;
                    if (oldByName.TryGetValue(g.Name, out var o)) { layer = LayerOf(o); tag = TagOf(o); }
                    else layer = newMeshGos.Contains(g.Id) ? meshLayer : boneLayer;
                    if (!string.IsNullOrEmpty(layer)) SetField(g, "m_Layer", layer);
                    if (!string.IsNullOrEmpty(tag)) SetField(g, "m_TagString", tag);
                }
            }

            // ---- old ids -> new ones, or 0 (gone): the same-named bone, else the bone for the same body part and side
            // in the new rig's naming ("Thigh.L" = "L Thigh" = "LeftUpLeg"); each new bone is used once
            var map = new Dictionary<long, long>();
            var usedNewBones = new HashSet<long>();
            var newBoneByKey = new Dictionary<string, (long tr, long go)>(StringComparer.Ordinal);
            foreach (var kv in newBoneByName)
            {
                string key = BoneKey(kv.Key);
                if (key != null && !newBoneByKey.ContainsKey(key)) newBoneByKey[key] = kv.Value;
            }
            // a "Chest" with no chest in the new rig: the top spine bone (Spine2 above Spine1 above Spine)
            if (!newBoneByKey.ContainsKey("chest|"))
            {
                var spines = newBoneByName.Where(kv => Regex.IsMatch(kv.Key, @"(?i)^(?:.*[^a-z])?spine\d+$")).OrderByDescending(kv => kv.Key).ToList();
                if (spines.Count > 0) newBoneByKey["chest|"] = spines[0].Value;
            }
            // last resort, numbers left off: "Finger.R" = "R Finger0", "Toe.L" = "L Toe0" (the lowest number wins)
            foreach (var kv in newBoneByName.OrderBy(kv => kv.Key, StringComparer.Ordinal))
            {
                string key = BoneKey(kv.Key);
                if (key == null) continue;
                string bare = Regex.Replace(key, @"\d+(?=\|)", "");
                if (bare != key && !newBoneByKey.ContainsKey(bare)) newBoneByKey[bare] = kv.Value;
            }
            int byKey = 0;
            foreach (long t in skeleton) { long go = goOfTr[t]; map[t] = 0; map[go] = 0; }
            foreach (int pass in new[] { 0, 1 })
                foreach (long t in skeleton)
                {
                    long go = goOfTr[t];
                    if (meshGos.Contains(go) || map[t] != 0) continue;
                    (long tr, long go) nb = default;
                    string ok = pass == 0 ? null : BoneKey(GoName(go));
                    bool found = pass == 0 ? newBoneByName.TryGetValue(GoName(go), out nb)
                                           : ok != null && (newBoneByKey.TryGetValue(ok, out nb)
                                                            || newBoneByKey.TryGetValue(Regex.Replace(ok, @"s?\d*(?=\|)", ""), out nb));
                    if (!found || usedNewBones.Contains(nb.tr)) continue;
                    map[t] = nb.tr; map[go] = nb.go; usedNewBones.Add(nb.tr);
                    if (pass == 1) byKey++;
                }
            if (Environment.GetEnvironmentVariable("UMT_DEBUG") == "1")
                foreach (long t in skeleton.Where(t => !meshGos.Contains(goOfTr[t])))
                    Console.WriteLine($"    bone {GoName(goOfTr[t])} [{BoneKey(GoName(goOfTr[t]))}] -> "
                        + (map[t] != 0 && nById.TryGetValue(map[goOfTr[t]], out var ng) ? ng.Name : "-"));
            int movedParts = 0, droppedParts = 0, sameBones = skeleton.Count(t => map[t] != 0);
            var kept = new List<Doc>();
            var extraComponents = new Dictionary<long, List<long>>();   // new bone GO -> moved components
            var movedPhysics = new List<(Doc doc, long oldGo)>();
            foreach (var d in docs)
            {
                if (skeleton.Contains(d.Id) || removedGo.Contains(d.Id)) continue;
                long go = d.Ref("m_GameObject");
                if (d.Cls != "1" && removedGo.Contains(go))
                {
                    // a component of an old bone / mesh object: ragdoll parts move to the same-named new bone
                    if (IsPhysics(d.Cls) && map.TryGetValue(go, out long ngo) && ngo != 0)
                    {
                        if (!extraComponents.TryGetValue(ngo, out var l)) extraComponents[ngo] = l = new List<long>();
                        l.Add(d.Id); movedParts++;
                        kept.Add(d);
                        movedPhysics.Add((d, go));
                    }
                    else { map[d.Id] = 0; if (IsPhysics(d.Cls)) droppedParts++; }
                    continue;
                }
                kept.Add(d);
            }
            // a joint whose partner body was dropped (its bone has no match) would hang on the world (connected body 0):
            // it joins the nearest body above it in the new skeleton instead, or is left out when there is none
            int rejoined = 0, jointsDropped = 0;
            {
                var nFather = ndocs.Where(d => d.Cls == "4").ToDictionary(d => d.Id, d => d.Ref("m_Father"));
                var nGoOfTr = ndocs.Where(d => d.Cls == "4").ToDictionary(d => d.Id, d => d.Ref("m_GameObject"));
                var nTrOfGo = nGoOfTr.ToDictionary(kv => kv.Value, kv => kv.Key);
                var bodyOnGo = new Dictionary<long, long>();
                foreach (var (d, og) in movedPhysics)
                    if (d.Cls == "54" && map.TryGetValue(og, out long ng) && !bodyOnGo.ContainsKey(ng)) bodyOnGo[ng] = d.Id;
                foreach (var (j, og) in movedPhysics.ToList())
                {
                    if (j.Cls != "144" && j.Cls != "153" && j.Cls != "59") continue;
                    long cb = j.Ref("m_ConnectedBody");
                    if (cb == 0 || !map.TryGetValue(cb, out long to) || to != 0) continue;   // none, or kept
                    long found = 0;
                    if (nTrOfGo.TryGetValue(map[og], out long ntr))
                        for (long t = nFather[ntr]; t != 0 && nFather.ContainsKey(t); t = nFather[t])
                            if (bodyOnGo.TryGetValue(nGoOfTr[t], out long rb)) { found = rb; break; }
                    if (found != 0) { SetField(j, "m_ConnectedBody", "{fileID: " + found + "}"); rejoined++; }
                    else
                    {
                        kept.Remove(j); movedPhysics.Remove((j, og)); map[j.Id] = 0;
                        foreach (var l in extraComponents.Values) l.Remove(j.Id);
                        jointsDropped++; movedParts--; droppedParts++;
                    }
                }
            }

            int movedObjects = 0;
            foreach (var d in kept)
            {
                if ((d.Cls == "4" || d.Cls == "224") && skeleton.Contains(d.Ref("m_Father")))
                {
                    long f = d.Ref("m_Father");
                    long nf = map.TryGetValue(f, out long v) && v != 0 ? v : animTr;
                    SetField(d, "m_Father", "{fileID: " + nf + "}");
                    movedObjects++;
                }
                // every other local reference to a replaced object
                d.Text = Regex.Replace(d.Text, @"\{fileID: (-?\d+)\}", m =>
                {
                    long id = long.Parse(m.Groups[1].Value);
                    return map.TryGetValue(id, out long to) ? "{fileID: " + to + "}" : m.Value;
                });
            }
            foreach (var kv in extraComponents)
                if (nById.TryGetValue(kv.Key, out var g)) SetRefList(g, "m_Component", RefList(g, "m_Component").Concat(kv.Value), true);
            string fitReport = FitPhysics(movedPhysics, byId, nById, skeleton, father, goOfTr, trOfGo, meshGos, map, oldBody, BodySize(scene), oldBoxes, BoneBoxes(scene),
                sameRig: byKey == 0 && sameBones >= 0.8 * (skeleton.Count - meshGos.Count));

            // ---- animations: the game's controller with its clips overridden by the FBX takes
            var report = new List<string>();
            if (animator != null)
            {
                string animDir = Path.Combine(modelDir, "Animations");
                var newClips = Directory.Exists(animDir)
                    ? Directory.GetFiles(animDir, "*.anim").Select(f => (name: ClipName(f), guid: MetaGuid(f + ".meta"))).ToList()
                    : new List<(string name, string guid)>();
                string ctrlGuid = animator.Guid("m_Controller");
                string ctrlPath = index.PathOf(ctrlGuid);
                if (ctrlPath == null)
                {
                    report.Add("  the Animator had no controller: it gets a plain one with the FBX takes");
                    string cguid = PlainController(modelDir, name, newClips);
                    SetField(animator, "m_Controller", "{fileID: 9100000, guid: " + cguid + ", type: 2}");
                }
                else
                {
                    string baseGuid = ctrlGuid;
                    var current = new Dictionary<string, string>();   // base clip -> its override today
                    if (ctrlPath.EndsWith(".overrideController", StringComparison.OrdinalIgnoreCase))
                    {
                        string ov = File.ReadAllText(ctrlPath);
                        baseGuid = Regex.Match(ov, @"m_Controller: \{fileID: -?\d+, guid: (\w+)").Groups[1].Value;
                        foreach (Match m in Regex.Matches(ov, @"m_OriginalClip: (\{[^}]*\})\s*\n\s*m_OverrideClip: (\{[^}]*\})"))
                            current[RefKey(m.Groups[1].Value)] = m.Groups[2].Value;
                    }
                    var slots = BaseClips(index, baseGuid);
                    // the new skeleton's bone paths under the Animator (and their hashed form, see UnityReader.PathKey)
                    var newPaths = new HashSet<string>();
                    {
                        var nTr = ndocs.Where(d => d.Cls == "4").ToDictionary(d => d.Id);
                        foreach (var t in nTr.Values)
                        {
                            var names = new List<string>();
                            long cur = t.Id;
                            while (nTr.TryGetValue(cur, out var ct)) { names.Add(nById.TryGetValue(ct.Ref("m_GameObject"), out var g) ? g.Name : ""); cur = ct.Ref("m_Father"); }
                            if (cur != animTr) continue;
                            names.Reverse();
                            string p = string.Join("/", names);
                            newPaths.Add(p); newPaths.Add("#" + UnityReader.Crc32(p).ToString("X8"));
                        }
                    }
                    // an old clip fits when most bones it moves are in the new skeleton (.anim clips; clips inside model
                    // files: when most old bones kept their name)
                    bool OldClipFits(string reference)
                    {
                        string file = index.PathOf(Regex.Match(reference, @"guid: (\w+)").Groups[1].Value);
                        if (file == null) return false;
                        if (!file.EndsWith(".anim", StringComparison.OrdinalIgnoreCase)) return sameBones >= 0.8 * (skeleton.Count - meshGos.Count);
                        var paths = File.ReadLines(file).Where(l => l.StartsWith("    path: ", StringComparison.Ordinal))
                                        .Select(l => UnityReader.PathKey(l.Substring(10).Trim())).Where(p => p.Length > 0).Distinct().ToList();
                        return paths.Count > 0 && paths.Count(newPaths.Contains) >= 0.6 * paths.Count;
                    }
                    var fallback = newClips.Where(c => Key(c.name).Contains("idle")).Select(c => ((string name, string guid)?)c).FirstOrDefault()
                                   ?? newClips.Select(c => ((string name, string guid)?)c).FirstOrDefault();
                    var pairs = new List<(string orig, string over)>();
                    var usedNew = new HashSet<string>();
                    string fbxName = Path.GetFileNameWithoutExtension(fbxPath);
                    foreach (var s in slots)
                    {
                        string hit = MatchTake(s.name, newClips.Select(c => c.name).ToList(), name, fbxName);
                        if (hit != null)
                        {
                            var c = newClips.First(x => x.name == hit);
                            pairs.Add((s.reference, $"{{fileID: 7400000, guid: {c.guid}, type: 2}}"));
                            usedNew.Add(hit);
                            report.Add($"  {s.name} <- {hit}");
                        }
                        else
                        {
                            string old = current.TryGetValue(RefKey(s.reference), out string cur) ? cur : s.reference;
                            if (OldClipFits(old) || fallback == null)
                            {
                                if (cur != null) pairs.Add((s.reference, cur));
                                report.Add($"  {s.name}: no take with this name in the FBX, keeps its old animation"
                                           + (fallback == null ? " (it may not fit the new skeleton)" : " (it moves the same bones)"));
                            }
                            else
                            {
                                // the old clip moves bones the new skeleton doesn't have: the model would freeze in its
                                // bind pose in this state, so it plays the FBX's idle (or first) take instead
                                pairs.Add((s.reference, $"{{fileID: 7400000, guid: {fallback.Value.guid}, type: 2}}"));
                                report.Add($"  {s.name}: no take with this name in the FBX and the old animation doesn't fit the new skeleton: plays {fallback.Value.name} (add a take named {s.name} to fix)");
                            }
                        }
                    }
                    foreach (var c in newClips.Where(c => !usedNew.Contains(c.name)))
                        report.Add($"  take {c.name}: no state of the game's controller has this name, not used");
                    string overrideGuid = WriteOverride(modelDir, name, baseGuid, pairs);
                    SetField(animator, "m_Controller", "{fileID: 22100000, guid: " + overrideGuid + ", type: 2}");
                }
                SetField(animator, "m_Avatar", "{fileID: 0}");   // the new clips are generic: they bind by path
            }

            // ---- assemble, rebuild every child list, save (after backing the original up once)
            var all = kept.Concat(ndocs).ToList();
            var allTr = all.Where(d => d.Cls == "4" || d.Cls == "224").ToList();
            var oldOrder = transforms.ToDictionary(t => t.Id, t => RefList(t, "m_Children"));
            foreach (var t in allTr)
            {
                var prev = oldOrder.TryGetValue(t.Id, out var l) ? l : RefList(t, "m_Children");
                var ordered = allTr.Where(c => c.Ref("m_Father") == t.Id).Select((c, i) => (c.Id, i))
                    .OrderBy(k => { int p = prev.IndexOf(k.Id); return p >= 0 ? p : 100000 + k.i; }).Select(k => k.Id).ToList();
                SetRefList(t, "m_Children", ordered, false);
            }
            var trById = allTr.ToDictionary(t => t.Id);
            foreach (var t in allTr)
            {
                long f = t.Ref("m_Father");
                if (f != 0 && trById.TryGetValue(f, out var ft)) SetField(t, "m_RootOrder", RefList(ft, "m_Children").IndexOf(t.Id).ToString());
            }
            string backupDir = Path.Combine(dir, "ModelToolBackup~");
            string backup = Path.Combine(backupDir, name + ".prefab");
            if (!File.Exists(backup)) { Directory.CreateDirectory(backupDir); File.Copy(prefabPath, backup); }
            var sb = new StringBuilder(header);
            foreach (var d in all) sb.Append(d.Text);
            File.WriteAllText(prefabPath, sb.ToString(), new UTF8Encoding(false));

            log?.Invoke($"{name}.prefab: model replaced from {Path.GetFileName(fbxPath)} ({scene.Meshes.Count} mesh, {scene.Clips.Count} takes, {sameBones} of {skeleton.Count - meshGos.Count} old bones have a matching new bone)");
            foreach (string r in report) log?.Invoke(r);
            if (byKey > 0) log?.Invoke($"  {byKey} old bones matched by body part and side (another naming style), not by name");
            if (movedParts + droppedParts > 0) log?.Invoke($"  ragdoll/physics parts: {movedParts} moved to the matching new bones, {droppedParts} dropped (no such bone)");
            if (rejoined + jointsDropped > 0)
                log?.Invoke($"  {rejoined} joints whose partner was dropped now join the nearest body above them" + (jointsDropped > 0 ? $", {jointsDropped} joints with none left out" : ""));
            if (fitReport != null) log?.Invoke(fitReport);
            if (movedObjects > 0) log?.Invoke($"  {movedObjects} objects that hung on old bones moved to the new skeleton");
            log?.Invoke($"  new assets: {modelDir}");
            log?.Invoke($"  original saved as {backup} (copy it back over {name}.prefab to undo)");
            return $"Replaced the model of {name}.prefab with {Path.GetFileName(fbxPath)}.";
        }

        // ---------------------------------------------------------------- ragdoll fitting

        static readonly System.Globalization.CultureInfo Inv = System.Globalization.CultureInfo.InvariantCulture;
        const string Num = @"([-+0-9.eE]+|NaN|Infinity|-Infinity)";

        static float F(string s) => float.TryParse(s, System.Globalization.NumberStyles.Float, Inv, out float v) ? v : 0;
        static string S(double v) => Math.Abs(v) < 1e-7 ? "0" : v.ToString("0.#######", Inv);

        static V3? GetV3(Doc d, string field)
        {
            var m = Regex.Match(d.Text, @"(?m)^  " + field + @": \{x: " + Num + ", y: " + Num + ", z: " + Num + @"\}");
            return m.Success ? new V3(F(m.Groups[1].Value), F(m.Groups[2].Value), F(m.Groups[3].Value)) : (V3?)null;
        }

        static void SetV3(Doc d, string field, V3 v) => SetField(d, field, $"{{x: {S(v.X)}, y: {S(v.Y)}, z: {S(v.Z)}}}");

        static float? GetF(Doc d, string field)
        {
            var m = Regex.Match(d.Text, @"(?m)^  " + field + ": " + Num + @"\s*$");
            return m.Success ? F(m.Groups[1].Value) : (float?)null;
        }

        /// <summary>A transform's local matrix from its m_LocalPosition / m_LocalRotation / m_LocalScale.</summary>
        static M4 LocalTRS(Doc t)
        {
            var p = GetV3(t, "m_LocalPosition") ?? V3.Zero;
            var s = GetV3(t, "m_LocalScale") ?? V3.One;
            var m = Regex.Match(t.Text, @"(?m)^  m_LocalRotation: \{x: " + Num + ", y: " + Num + ", z: " + Num + ", w: " + Num + @"\}");
            var q = m.Success ? new Quat(F(m.Groups[1].Value), F(m.Groups[2].Value), F(m.Groups[3].Value), F(m.Groups[4].Value)) : Quat.Identity;
            return M4.TRS(p, q, s);
        }

        static V3 Pos(M4 m) => new V3((float)m.M[0, 3], (float)m.M[1, 3], (float)m.M[2, 3]);
        static float Dot(V3 a, V3 b) => a.X * b.X + a.Y * b.Y + a.Z * b.Z;
        static V3 Cross(V3 a, V3 b) => new V3(a.Y * b.Z - a.Z * b.Y, a.Z * b.X - a.X * b.Z, a.X * b.Y - a.Y * b.X);
        static float Comp(V3 v, int i) => i == 0 ? v.X : i == 1 ? v.Y : v.Z;
        static V3 Unit(int i) => i == 0 ? new V3(1, 0, 0) : i == 1 ? new V3(0, 1, 0) : new V3(0, 0, 1);

        /// <summary>The shortest rotation that turns direction a into direction b (both unit length).</summary>
        static M4 RotFromTo(V3 a, V3 b)
        {
            float d = Dot(a, b);
            if (d < -0.9999f)
            {
                var axis = Cross(a, Math.Abs(a.X) < 0.9f ? new V3(1, 0, 0) : new V3(0, 1, 0)).Normalized;
                return M4.Rotation(new Quat(axis.X, axis.Y, axis.Z, 0));
            }
            var c = Cross(a, b);
            return M4.Rotation(new Quat(c.X, c.Y, c.Z, 1 + d).Normalized);
        }

        /// <summary>
        /// The size of a model's skinned meshes (width, height, length) in its root's axes, as posed by its bones in the
        /// file: 1st to 99th percentile per axis so a few stray vertices don't count. Null when it has no skinned mesh.
        /// </summary>
        static V3? BodySize(Scene s)
        {
            var world = s.WorldMatrices();
            var xs = new List<float>(); var ys = new List<float>(); var zs = new List<float>();
            for (int i = 0; i < s.Nodes.Count; i++)
            {
                var n = s.Nodes[i];
                if (n.Mesh < 0 || n.Bones == null || !s.Meshes[n.Mesh].Skinned) continue;
                var m = s.Meshes[n.Mesh];
                // placed by the bone that moves it most, as skinning does (the mesh object's own transform does not
                // count for a skinned mesh: an FBX in centimetres puts its 0.01 scale there)
                var boneMat = new M4?[m.BindPoses.Length];
                for (int v = 0; v < m.Positions.Length; v++)
                {
                    int best = -1; float bw = 0;
                    for (int k = 0; k < 4; k++)
                        if (m.BoneWeight[v * 4 + k] > bw) { bw = m.BoneWeight[v * 4 + k]; best = m.BoneIndex[v * 4 + k]; }
                    if (best < 0 || best >= n.Bones.Length || best >= m.BindPoses.Length || n.Bones[best] < 0) continue;
                    if (boneMat[best] == null) boneMat[best] = world[n.Bones[best]] * m.BindPoses[best];
                    var w = boneMat[best].Value.MultiplyPoint(m.Positions[v]);
                    xs.Add(w.X); ys.Add(w.Y); zs.Add(w.Z);
                }
            }
            if (xs.Count < 10) return null;
            float Span(List<float> a)
            {
                a.Sort();
                return a[(int)(0.99 * (a.Count - 1))] - a[(int)(0.01 * (a.Count - 1))];
            }
            return new V3(Span(xs), Span(ys), Span(zs));
        }

        /// <summary>
        /// Per bone, the box of the mesh it moves, in the bone's own axes at bind time (2nd to 98th percentile, so a few
        /// stray vertices don't count). Vertices count for a bone when it has at least half their weight; bones with
        /// fewer than 20 such vertices take those with 0.3 or more. Bones still under 20 are left out.
        /// </summary>
        static Dictionary<string, (V3 c, V3 e)> BoneBoxes(Scene s)
        {
            var boxes = new Dictionary<string, (V3, V3)>();
            foreach (float minWeight in new[] { 0.5f, 0.3f })
            {
                var pts = new Dictionary<string, List<V3>>();
                foreach (var n in s.Nodes)
                {
                    if (n.Mesh < 0 || n.Bones == null || !s.Meshes[n.Mesh].Skinned) continue;
                    var m = s.Meshes[n.Mesh];
                    for (int v = 0; v < m.Positions.Length; v++)
                        for (int k = 0; k < 4; k++)
                        {
                            int b = m.BoneIndex[v * 4 + k];
                            if (m.BoneWeight[v * 4 + k] < minWeight || b < 0 || b >= n.Bones.Length || b >= m.BindPoses.Length || n.Bones[b] < 0) continue;
                            string name = s.Nodes[n.Bones[b]].Name;
                            if (boxes.ContainsKey(name)) continue;
                            if (!pts.TryGetValue(name, out var l)) pts[name] = l = new List<V3>();
                            l.Add(m.BindPoses[b].MultiplyPoint(m.Positions[v]));
                        }
                }
                foreach (var kv in pts)
                {
                    if (kv.Value.Count < 20) continue;
                    float Pc(Func<V3, float> f, double q)
                    {
                        var a = kv.Value.Select(f).OrderBy(x => x).ToList();
                        return a[(int)Math.Round(q * (a.Count - 1))];
                    }
                    var lo = new V3(Pc(p => p.X, 0.02), Pc(p => p.Y, 0.02), Pc(p => p.Z, 0.02));
                    var hi = new V3(Pc(p => p.X, 0.98), Pc(p => p.Y, 0.98), Pc(p => p.Z, 0.98));
                    boxes[kv.Key] = ((lo + hi) * 0.5f, hi - lo);
                }
            }
            return boxes;
        }

        /// <summary>A rotation matrix snapped to the nearest axis swap / flip (rigs differ by whole quarter turns, if at all).</summary>
        static M4 SnapAxes(M4 r)
        {
            var o = M4.Identity;
            for (int i = 0; i < 3; i++) o.M[i, i] = 0;
            var rowUsed = new bool[3]; var colUsed = new bool[3];
            for (int n = 0; n < 3; n++)
            {
                int bi = 0, bj = 0; double bv = -1;
                for (int i = 0; i < 3; i++)
                    for (int j = 0; j < 3; j++)
                        if (!rowUsed[i] && !colUsed[j] && Math.Abs(r.M[i, j]) > bv) { bv = Math.Abs(r.M[i, j]); bi = i; bj = j; }
                o.M[bi, bj] = r.M[bi, bj] < 0 ? -1 : 1;
                rowUsed[bi] = colUsed[bj] = true;
            }
            return o;
        }

        /// <summary>Rotation whose columns are the frame built from direction a (first axis) and b (second, made square).</summary>
        static M4 Frame(V3 a, V3 b)
        {
            V3 x = a.Normalized, z = Cross(x, b).Normalized, y = Cross(z, x);
            var m = M4.Identity;
            m.M[0, 0] = x.X; m.M[1, 0] = x.Y; m.M[2, 0] = x.Z;
            m.M[0, 1] = y.X; m.M[1, 1] = y.Y; m.M[2, 1] = y.Z;
            m.M[0, 2] = z.X; m.M[1, 2] = z.Y; m.M[2, 2] = z.Z;
            return m;
        }

        static M4 Transposed(M4 a)
        {
            var r = M4.Identity;
            for (int i = 0; i < 3; i++) for (int j = 0; j < 3; j++) r.M[i, j] = a.M[j, i];
            return r;
        }

        /// <summary>
        /// Fits the moved ragdoll parts (colliders, joints) to the new skeleton, in each bone's own axes:
        /// - axes: the old bone's child bones (their local positions) against the new bone's give how the new bone's
        ///   axes sit relative to the old one's, snapped to whole quarter turns (rigs that follow the same convention
        ///   give "no change"). Bones without child bones take their parent's.
        /// - size, on a bone of the original skeleton (same place, children at the same distance): the designer's
        ///   collider is kept and follows the change of the mesh around the bone (<see cref="BoneBoxes"/>, old vs new,
        ///   per axis). An unchanged mesh keeps the collider exactly; Deer.fbx put back into Deer.prefab was checked.
        /// - size, on a changed bone (another skeleton): a box, sphere or capsule is fitted fresh to the new mesh its
        ///   bone moves, keeping its type and axis; Wolf.fbx put into Bear.prefab came within a few cm of the game's own
        ///   hand-made wolf ragdoll. (Following the mesh change does badly there: the rigs split skin weights
        ///   differently, and the game's colliders are not drawn tight to the mesh, the bear's are fat.)
        /// - bones with too few vertices: the old collider scaled by the whole body's size ratio per direction (new
        ///   mesh / old mesh), each axis by the direction it points in.
        /// - joints: the pivot scales with the bone, the axes turn with it, the connected anchor is recomputed.
        /// Mesh colliders cannot be resized and keep their shape.
        /// </summary>
        static string FitPhysics(List<(Doc doc, long oldGo)> moved, Dictionary<long, Doc> byId, Dictionary<long, Doc> nById,
            HashSet<long> skeleton, Dictionary<long, long> father, Dictionary<long, long> goOfTr, Dictionary<long, long> trOfGo,
            HashSet<long> meshGos, Dictionary<long, long> map, V3? oldBody, V3? newBody,
            Dictionary<string, (V3 c, V3 e)> oldBoxes, Dictionary<string, (V3 c, V3 e)> newBoxes, bool sameRig)
        {
            if (moved.Count == 0) return null;
            var newW = new Dictionary<long, M4>();
            M4 NewW(long tr)
            {
                if (newW.TryGetValue(tr, out var w)) return w;
                var d = nById.TryGetValue(tr, out var nd) ? nd : byId.TryGetValue(tr, out var od) ? od : null;
                if (d == null) return M4.Identity;
                long f = d.Ref("m_Father");
                w = (f != 0 ? NewW(f) : M4.Identity) * LocalTRS(d);
                newW[tr] = w;
                return w;
            }
            string NameOfTr(Dictionary<long, Doc> docs, Doc t) => docs.TryGetValue(t.Ref("m_GameObject"), out var g) ? g.Name : "";
            bool Matched(long t) => skeleton.Contains(t) && !meshGos.Contains(goOfTr[t]) && map.TryGetValue(t, out long n) && n != 0;
            var newKids = nById.Values.Where(d => d.Cls == "4").GroupBy(d => d.Ref("m_Father")).ToDictionary(g => g.Key, g => g.ToList());

            // the body's size ratio per direction; without meshes to measure: the median bone length ratio
            var lengthRatios = new List<double>();
            var ownRatio = new Dictionary<long, double>();   // bone -> its child bones' distance, new / old

            // how the new bone's axes sit against the old one's, from the child bones in each rig
            M4? Own(long t)
            {
                var ok = skeleton.Where(c => father[c] == t && !meshGos.Contains(goOfTr[c]))
                    .Select(c => (name: NameOfTr(byId, byId[c]), p: GetV3(byId[c], "m_LocalPosition") ?? V3.Zero)).Where(k => k.p.Length > 1e-4f).ToList();
                var nk = (newKids.TryGetValue(map[t], out var l) ? l : new List<Doc>())
                    .Select(c => (name: NameOfTr(nById, c), p: GetV3(c, "m_LocalPosition") ?? V3.Zero)).Where(k => k.p.Length > 1e-4f).ToList();
                if (ok.Count == 0 || nk.Count == 0) return null;
                var pairs = ok.Join(nk, a => a.name, b => b.name, (a, b) => (o: a.p, n: b.p)).ToList();
                if (pairs.Count == 0) pairs.Add((ok.OrderByDescending(k => k.p.Length).First().p, nk.OrderByDescending(k => k.p.Length).First().p));
                double ratio = pairs.Average(p => p.n.Length) / pairs.Average(p => p.o.Length);
                lengthRatios.Add(ratio);
                ownRatio[t] = ratio;
                var main = pairs.OrderByDescending(p => p.o.Length).First();
                M4 r = RotFromTo(main.o.Normalized, main.n.Normalized);
                // a second, sideways child (a leg beside the spine) also fixes the turn around the bone
                var side = pairs.Where(p => Cross(p.o.Normalized, main.o.Normalized).Length > 0.3f && Cross(p.n.Normalized, main.n.Normalized).Length > 0.3f)
                                .OrderByDescending(p => p.o.Length).Select(p => ((V3, V3)?)(p.o, p.n)).FirstOrDefault();
                if (side.HasValue) r = Frame(main.n, side.Value.Item2) * Transposed(Frame(main.o, side.Value.Item1));
                return SnapAxes(r);
            }
            var own = new Dictionary<long, M4?>();
            foreach (long t in skeleton.Where(Matched)) own[t] = Own(t);
            M4 Axes(long t)
            {
                for (long a = t; Matched(a); a = father.TryGetValue(a, out long f) ? f : 0)
                    if (own.TryGetValue(a, out var o) && o.HasValue) return o.Value;
                return M4.Identity;
            }
            lengthRatios.Sort();
            double median = lengthRatios.Count > 0 ? lengthRatios[lengthRatios.Count / 2] : 1;
            V3 body;
            string how;
            if (oldBody.HasValue && newBody.HasValue && oldBody.Value.X > 1e-3f && oldBody.Value.Y > 1e-3f && oldBody.Value.Z > 1e-3f)
            {
                var o = oldBody.Value; var n = newBody.Value;
                if (Environment.GetEnvironmentVariable("UMT_DEBUG") == "1")
                    Console.WriteLine($"    body old ({o.X:0.###}, {o.Y:0.###}, {o.Z:0.###}) new ({n.X:0.###}, {n.Y:0.###}, {n.Z:0.###})");
                body = new V3(n.X / o.X, n.Y / o.Y, n.Z / o.Z);
                how = $"body size x{body.X:0.##} wide, x{body.Y:0.##} high, x{body.Z:0.##} long";
            }
            else
            {
                body = new V3((float)median, (float)median, (float)median);
                how = $"bone lengths x{median:0.##}";
            }
            Func<double, float> clamp = v => (float)Math.Max(0.05, Math.Min(20, v));
            body = new V3(clamp(body.X), clamp(body.Y), clamp(body.Z));

            var newTrOfBody = new Dictionary<long, long>();
            foreach (var (d, og) in moved)
                if (d.Cls == "54" && trOfGo.TryGetValue(og, out long ot) && Matched(ot)) newTrOfBody[d.Id] = map[ot];

            // a bone of the original skeleton: same place under its parent, child bones at the same distance (10%)
            bool SameBone(long t)
            {
                var op = GetV3(byId[t], "m_LocalPosition") ?? V3.Zero;
                var np = GetV3(nById[map[t]], "m_LocalPosition") ?? V3.Zero;
                if (!sameRig || (np - op).Length > Math.Max(0.1f * op.Length, 0.01f)) return false;
                return !ownRatio.TryGetValue(t, out double r) || (r > 0.9 && r < 1.1);
            }

            // a bone-shaped box for a new bone without its own mesh box: along the bone to its farthest child, as thick
            // as the nearest bone with a mesh box (its two smaller sides)
            (V3 c, V3 e)? BoneShape(long ntr)
            {
                if (!newKids.TryGetValue(ntr, out var kids)) return null;
                var tip = kids.Select(c => GetV3(c, "m_LocalPosition") ?? V3.Zero).OrderByDescending(p => p.Length).FirstOrDefault();
                if (tip.Length < 0.01f) return null;
                float? thick = null;
                foreach (var c in kids.Concat(nById.TryGetValue(nById[ntr].Ref("m_Father"), out var fd) && fd.Cls == "4" ? new[] { fd } : new Doc[0]))
                    if (newBoxes.TryGetValue(NameOfTr(nById, c), out var nb))
                    {
                        var sides = new[] { nb.e.X, nb.e.Y, nb.e.Z }.OrderBy(x => x).ToArray();
                        thick = (sides[0] + sides[1]) / 2;
                        break;
                    }
                if (!thick.HasValue) return null;
                var dir = tip.Normalized;
                // along the bone: its length; across: the thickness
                var e = new V3(Math.Abs(dir.X) * tip.Length + (1 - Math.Abs(dir.X)) * thick.Value,
                               Math.Abs(dir.Y) * tip.Length + (1 - Math.Abs(dir.Y)) * thick.Value,
                               Math.Abs(dir.Z) * tip.Length + (1 - Math.Abs(dir.Z)) * thick.Value);
                return (tip * 0.5f, e);
            }

            int fitted = 0, byMesh = 0, byShape = 0, followed = 0, meshCols = 0;
            foreach (var (d, og) in moved)
            {
                if (!trOfGo.TryGetValue(og, out long ot) || !Matched(ot)) continue;
                long nt = map[ot];
                M4 R = Axes(ot), wn = NewW(nt);
                // per axis of the new bone: the body ratio of the direction it points in (in the prefab as saved)
                float AxisScale(int j)
                {
                    var dir = new V3((float)wn.M[0, j], (float)wn.M[1, j], (float)wn.M[2, j]).Normalized;
                    return dir.X * dir.X * body.X + dir.Y * dir.Y * body.Y + dir.Z * dir.Z * body.Z;
                }
                var k = new V3(AxisScale(0), AxisScale(1), AxisScale(2));
                V3 Mul(V3 a, V3 b) => new V3(a.X * b.X, a.Y * b.Y, a.Z * b.Z);
                V3 Abs(V3 v) => new V3(Math.Abs(v.X), Math.Abs(v.Y), Math.Abs(v.Z));
                V3 oc = V3.Zero, nc = V3.Zero;
                V3 P(V3 p) => nc + Mul(k, R.MultiplyVector(p) - oc);
                bool did = true;
                bool collider = d.Cls == "65" || d.Cls == "135" || d.Cls == "136";
                bool hasNew = newBoxes.TryGetValue(NameOfTr(nById, nById[nt]), out var box);
                bool hasOld = oldBoxes.TryGetValue(NameOfTr(byId, byId[ot]), out var obox);
                bool hasBox = false;   // true: fitted fresh to the new mesh
                if (collider && SameBone(ot))
                {
                    if (Environment.GetEnvironmentVariable("UMT_DEBUG") == "1") Console.WriteLine($"    same bone: {NameOfTr(byId, byId[ot])}");
                    // the same bone (an edited or new mesh on the original skeleton): the designer's collider is kept and
                    // only follows the change of the mesh around the bone (unchanged mesh: unchanged collider)
                    if (hasOld && hasNew)
                    {
                        oc = R.MultiplyVector(obox.c); nc = box.c;
                        var oe = Abs(R.MultiplyVector(obox.e));
                        float Ax(float n, float o) => o > 0.01f && n > 0.01f ? Math.Max(1 / 3f, Math.Min(3f, n / o)) : 1;
                        k = new V3(Ax(box.e.X, oe.X), Ax(box.e.Y, oe.Y), Ax(box.e.Z, oe.Z));
                    }
                    followed++;
                }
                else if (collider && hasNew) { hasBox = true; byMesh++; }   // another skeleton: fitted fresh to the new mesh
                else if (collider && BoneShape(nt) is var shape && shape.HasValue)
                {
                    // another skeleton, and this bone moves too little of the mesh to measure: a box from the bone to its
                    // child, as thick as the nearest measured bone (child first, then parent)
                    box = shape.Value; hasBox = true; byShape++;
                }
                switch (d.Cls)
                {
                    case "65":   // BoxCollider
                        SetV3(d, "m_Size", hasBox ? box.e : Mul(k, Abs(R.MultiplyVector(GetV3(d, "m_Size") ?? V3.One))));
                        SetV3(d, "m_Center", hasBox ? box.c : P(GetV3(d, "m_Center") ?? V3.Zero));
                        break;
                    case "135":  // SphereCollider
                        SetField(d, "m_Radius", S(hasBox ? (box.e.X + box.e.Y + box.e.Z) / 6 : (GetF(d, "m_Radius") ?? 0.5f) * (k.X + k.Y + k.Z) / 3));
                        SetV3(d, "m_Center", hasBox ? box.c : P(GetV3(d, "m_Center") ?? V3.Zero));
                        break;
                    case "136":  // CapsuleCollider: the axis follows the bone
                        {
                            int dir = (int)(GetF(d, "m_Direction") ?? 1);
                            var ax = R.MultiplyVector(Unit(dir));
                            int nd = Enumerable.Range(0, 3).OrderByDescending(i => Math.Abs(Comp(ax, i))).First();
                            int a1 = (nd + 1) % 3, a2 = (nd + 2) % 3;
                            float radius = hasBox ? (Comp(box.e, a1) + Comp(box.e, a2)) / 4 : (GetF(d, "m_Radius") ?? 0.5f) * (Comp(k, a1) + Comp(k, a2)) / 2;
                            float height = hasBox ? Comp(box.e, nd) : (GetF(d, "m_Height") ?? 1f) * Comp(k, nd);
                            SetField(d, "m_Radius", S(radius));
                            SetField(d, "m_Height", S(Math.Max(height, 2 * radius)));
                            SetField(d, "m_Direction", nd.ToString());
                            SetV3(d, "m_Center", hasBox ? box.c : P(GetV3(d, "m_Center") ?? V3.Zero));
                            break;
                        }
                    case "144": case "153": case "59":   // CharacterJoint, ConfigurableJoint, HingeJoint
                        {
                            V3 anchor = P(GetV3(d, "m_Anchor") ?? V3.Zero);
                            SetV3(d, "m_Anchor", anchor);
                            foreach (string f in new[] { "m_Axis", "m_SwingAxis", "m_SecondaryAxis" })
                            {
                                var a = GetV3(d, f);
                                if (a.HasValue && a.Value.Length > 1e-6f) SetV3(d, f, R.MultiplyVector(a.Value).Normalized);
                            }
                            long body2 = d.Ref("m_ConnectedBody");
                            if (body2 != 0 && newTrOfBody.TryGetValue(body2, out long ct) && GetV3(d, "m_ConnectedAnchor").HasValue)
                                SetV3(d, "m_ConnectedAnchor", NewW(ct).Inverse().MultiplyPoint(wn.MultiplyPoint(anchor)));
                            break;
                        }
                    case "64": meshCols++; did = false; break;   // MeshCollider: its shape is a mesh, left as it was
                    default: did = false; break;
                }
                if (did) fitted++;
            }
            if (fitted == 0) return meshCols > 0 ? $"  {meshCols} mesh colliders kept their old shape (resize them in Unity)" : null;
            var parts = new List<string>();
            if (followed > 0) parts.Add($"{followed} colliders on the original bones kept, following the mesh change around them");
            if (byMesh > 0) parts.Add($"{byMesh} colliders on changed bones sized to the new mesh around them");
            if (byShape > 0) parts.Add($"{byShape} shaped on their bone (too little mesh around it to measure)");
            parts.Add($"the rest scaled by {how}");
            return $"  {fitted} colliders/joints fitted to the new bones ({string.Join("; ", parts)})"
                   + (meshCols > 0 ? $"; {meshCols} mesh colliders kept their old shape" : "");
        }

        /// <summary>A non-identity FBX root is folded into its children: the prefab's Animator object takes its place.</summary>
        static void BakeRoot(Scene s, Action<string> log)
        {
            var r = s.Nodes[0];
            bool identity = r.T.Length < 1e-5f && Math.Abs(Math.Abs(r.R.W) - 1) < 1e-5f
                            && Math.Abs(r.S.X - 1) < 1e-5f && Math.Abs(r.S.Y - 1) < 1e-5f && Math.Abs(r.S.Z - 1) < 1e-5f;
            if (identity) return;
            var m = M4.TRS(r.T, r.R, r.S);
            foreach (int c in r.Children)
            {
                var n = s.Nodes[c];
                (m * M4.TRS(n.T, n.R, n.S)).Decompose(out var t, out var q, out var sc);
                n.T = t; n.R = q; n.S = sc;
            }
            r.T = V3.Zero; r.R = Quat.Identity; r.S = V3.One;
            if (s.Clips.Any(cl => cl.Tracks.Any(t => r.Children.Contains(t.Node))))
                log?.Invoke("  warning: the FBX root has its own transform and its top nodes are animated: check the result's size and facing");
        }

        static string ClipName(string anim)
        {
            foreach (string line in File.ReadLines(anim).Take(20))
                if (line.StartsWith("  m_Name:", StringComparison.Ordinal)) return line.Substring(9).Trim();
            return Path.GetFileNameWithoutExtension(anim);
        }

        static string MetaGuid(string meta) => Regex.Match(File.ReadAllText(meta), @"guid: (\w+)").Groups[1].Value;

        static string RefKey(string reference)
        {
            var m = Regex.Match(reference, @"fileID: (-?\d+)(?:, guid: (\w+))?");
            return m.Groups[2].Value + ":" + m.Groups[1].Value;
        }

        /// <summary>Every clip a controller plays (states and blend trees): its name and its reference text.</summary>
        static List<(string name, string reference)> BaseClips(GuidIndex index, string controllerGuid)
        {
            var list = new List<(string, string)>();
            string path = index.PathOf(controllerGuid);
            if (path == null) return list;
            var seen = new HashSet<string>();
            foreach (Match m in Regex.Matches(File.ReadAllText(path), @"m_Motion: (\{fileID: (-?\d+), guid: (\w+), type: \d\})"))
            {
                if (!seen.Add(m.Groups[3].Value + ":" + m.Groups[2].Value)) continue;
                string file = index.PathOf(m.Groups[3].Value);
                if (file == null) continue;
                long fid = long.Parse(m.Groups[2].Value);
                string clipName = file.EndsWith(".anim", StringComparison.OrdinalIgnoreCase) ? ClipName(file)
                    : ModelAsset.IsModelFile(file) ? UnityReader.Model(file).NameOf(fid) ?? fid.ToString() : null;
                if (clipName != null) list.Add((clipName, m.Groups[1].Value));
            }
            return list;
        }

        static string Key(string s)
        {
            int bar = s.LastIndexOf('|');
            if (bar >= 0) s = s.Substring(bar + 1);
            return new string(s.ToLowerInvariant().Where(char.IsLetterOrDigit).ToArray());
        }

        /// <summary>The FBX take for a game state: same name, or the same once the model's name is taken off the front.</summary>
        static string MatchTake(string slot, List<string> takes, string prefabName, string fbxName)
        {
            string Strip(string k)
            {
                foreach (string p in new[] { Key(prefabName), Key(fbxName) })
                    if (p.Length > 0 && k.StartsWith(p, StringComparison.Ordinal) && k.Length > p.Length) return k.Substring(p.Length);
                return k;
            }
            string ks = Key(slot), ss = Strip(ks);
            foreach (string t in takes) if (Key(t) == ks) return t;
            foreach (string t in takes) if (Strip(Key(t)) == ss) return t;
            foreach (string t in takes)
            {
                string kt = Strip(Key(t));
                if (kt.Length >= 3 && ss.Length >= 3 && (kt.EndsWith(ss, StringComparison.Ordinal) || ss.EndsWith(kt, StringComparison.Ordinal))) return t;
            }
            return null;
        }

        const string AssetHead = "%YAML 1.1\n%TAG !u! tag:unity3d.com,2011:\n";
        const string Common = "  m_CorrespondingSourceObject: {fileID: 0}\n  m_PrefabInstance: {fileID: 0}\n  m_PrefabAsset: {fileID: 0}\n";

        static string SaveAsset(string path, string text, string mainId)
        {
            string guid = System.Guid.NewGuid().ToString("N");
            File.WriteAllText(path, text, new UTF8Encoding(false));
            File.WriteAllText(path + ".meta", $"fileFormatVersion: 2\nguid: {guid}\nNativeFormatImporter:\n  externalObjects: {{}}\n  mainObjectFileID: {mainId}\n  userData: \n  assetBundleName: \n  assetBundleVariant: \n", new UTF8Encoding(false));
            return guid;
        }

        static string WriteOverride(string dir, string name, string baseGuid, List<(string orig, string over)> pairs)
        {
            var sb = new StringBuilder(AssetHead).Append("--- !u!221 &22100000\nAnimatorOverrideController:\n  m_ObjectHideFlags: 0\n").Append(Common);
            sb.Append("  m_Name: ").Append(name).Append("_Replaced\n  m_Controller: {fileID: 9100000, guid: ").Append(baseGuid).Append(", type: 2}\n");
            sb.Append(pairs.Count == 0 ? "  m_Clips: []\n" : "  m_Clips:\n");
            foreach (var (o, n) in pairs) sb.Append("  - m_OriginalClip: ").Append(o).Append("\n    m_OverrideClip: ").Append(n).Append('\n');
            return SaveAsset(Path.Combine(dir, name + "_Replaced.overrideController"), sb.ToString(), "22100000");
        }

        /// <summary>For an Animator that had no controller: one state per take, the first one playing.</summary>
        static string PlainController(string dir, string name, List<(string name, string guid)> clips)
        {
            const long sm = 1107000001, st = 1102000001;
            var sb = new StringBuilder(AssetHead).Append("--- !u!91 &9100000\nAnimatorController:\n  m_ObjectHideFlags: 0\n").Append(Common);
            sb.Append("  m_Name: ").Append(name).Append("_Replaced\n  serializedVersion: 5\n  m_AnimatorParameters: []\n  m_AnimatorLayers:\n");
            sb.Append("  - serializedVersion: 5\n    m_Name: Base Layer\n    m_StateMachine: {fileID: ").Append(sm).Append("}\n    m_Mask: {fileID: 0}\n");
            sb.Append("    m_Motions: []\n    m_Behaviours: []\n    m_BlendingMode: 0\n    m_SyncedLayerIndex: -1\n    m_DefaultWeight: 0\n");
            sb.Append("    m_IKPass: 0\n    m_SyncedLayerAffectsTiming: 0\n    m_Controller: {fileID: 9100000}\n");
            sb.Append("--- !u!1107 &").Append(sm).Append("\nAnimatorStateMachine:\n  serializedVersion: 6\n  m_ObjectHideFlags: 1\n").Append(Common);
            sb.Append("  m_Name: Base Layer\n").Append(clips.Count == 0 ? "  m_ChildStates: []\n" : "  m_ChildStates:\n");
            for (int i = 0; i < clips.Count; i++)
                sb.Append("  - serializedVersion: 1\n    m_State: {fileID: ").Append(st + i).Append("}\n    m_Position: {x: 300, y: ").Append(60 + i * 60).Append(", z: 0}\n");
            sb.Append("  m_ChildStateMachines: []\n  m_AnyStateTransitions: []\n  m_EntryTransitions: []\n  m_StateMachineTransitions: {}\n");
            sb.Append("  m_StateMachineBehaviours: []\n  m_AnyStatePosition: {x: 50, y: 20, z: 0}\n  m_EntryPosition: {x: 50, y: 120, z: 0}\n");
            sb.Append("  m_ExitPosition: {x: 800, y: 120, z: 0}\n  m_ParentStateMachinePosition: {x: 800, y: 20, z: 0}\n");
            sb.Append("  m_DefaultState: {fileID: ").Append(clips.Count > 0 ? st : 0).Append("}\n");
            for (int i = 0; i < clips.Count; i++)
            {
                sb.Append("--- !u!1102 &").Append(st + i).Append("\nAnimatorState:\n  serializedVersion: 6\n  m_ObjectHideFlags: 1\n").Append(Common);
                sb.Append("  m_Name: ").Append(clips[i].name).Append("\n  m_Speed: 1\n  m_CycleOffset: 0\n  m_Transitions: []\n  m_StateMachineBehaviours: []\n");
                sb.Append("  m_Position: {x: 50, y: 50, z: 0}\n  m_IKOnFeet: 0\n  m_WriteDefaultValues: 1\n  m_Mirror: 0\n  m_SpeedParameterActive: 0\n");
                sb.Append("  m_MirrorParameterActive: 0\n  m_CycleOffsetParameterActive: 0\n  m_TimeParameterActive: 0\n");
                sb.Append("  m_Motion: {fileID: 7400000, guid: ").Append(clips[i].guid).Append(", type: 2}\n");
                sb.Append("  m_Tag: \n  m_SpeedParameter: \n  m_MirrorParameter: \n  m_CycleOffsetParameter: \n  m_TimeParameter: \n");
            }
            return SaveAsset(Path.Combine(dir, name + "_Replaced.controller"), sb.ToString(), "9100000");
        }
    }
}

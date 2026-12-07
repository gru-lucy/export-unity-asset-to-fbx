using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace UnityModelTool
{
    /// <summary>
    /// Writes a <see cref="Scene"/> as Unity text assets with .meta files, the same kinds of files the ripped project
    /// holds: mesh .asset files, .anim clips, .png textures, .mat materials, an AnimatorController with one state per
    /// clip and a .prefab that ties them together. Copy the output folder anywhere under a project's Assets/.
    ///
    /// Materials use the Standard shader, or copy a template .mat (any shader, e.g. the game's own) and only swap in
    /// the textures: _MainTex gets the colour texture and _AlphaR (if the template has it) a generated alpha map.
    /// </summary>
    public class UnityWriter
    {
        readonly Scene _s;
        readonly string _dir;
        readonly string _templateMat;
        readonly Random _rand = new Random();
        public List<string> Written = new List<string>();

        public UnityWriter(Scene scene, string outDir, string templateMaterial = null)
        {
            _s = scene;
            _dir = outDir;
            _templateMat = templateMaterial;
        }

        static string NewGuid() => Guid.NewGuid().ToString("N");
        long NewFileId() => ((long)_rand.Next(1, int.MaxValue) << 31) | (long)_rand.Next(0, int.MaxValue);

        static string Safe(string name)
        {
            foreach (char c in Path.GetInvalidFileNameChars()) name = name.Replace(c, '_');
            return string.IsNullOrWhiteSpace(name) ? "unnamed" : name.Trim();
        }

        void Save(string path, string text, string guid, string importer)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            File.WriteAllText(path, text, new UTF8Encoding(false));
            File.WriteAllText(path + ".meta", Meta(guid, importer), new UTF8Encoding(false));
            Written.Add(path);
        }

        static string Meta(string guid, string importer)
        {
            var sb = new StringBuilder();
            sb.Append("fileFormatVersion: 2\nguid: ").Append(guid).Append('\n');
            switch (importer)
            {
                case "prefab":
                    sb.Append("PrefabImporter:\n  externalObjects: {}\n  userData: \n  assetBundleName: \n  assetBundleVariant: \n");
                    break;
                case "texture":
                    sb.Append("TextureImporter:\n  externalObjects: {}\n  serializedVersion: 11\n  mipmaps:\n    enableMipMap: 1\n")
                      .Append("  alphaUsage: 1\n  alphaIsTransparency: 0\n  textureType: 0\n  textureShape: 1\n  userData: \n  assetBundleName: \n  assetBundleVariant: \n");
                    break;
                default:
                    sb.Append("NativeFormatImporter:\n  externalObjects: {}\n  mainObjectFileID: ").Append(importer)
                      .Append("\n  userData: \n  assetBundleName: \n  assetBundleVariant: \n");
                    break;
            }
            return sb.ToString();
        }

        const string Header = "%YAML 1.1\n%TAG !u! tag:unity3d.com,2011:\n";
        const string Common = "  m_ObjectHideFlags: 0\n  m_CorrespondingSourceObject: {fileID: 0}\n  m_PrefabInstance: {fileID: 0}\n  m_PrefabAsset: {fileID: 0}\n";

        // ---------------------------------------------------------------- all

        public string Write()
        {
            string name = Safe(_s.Name);
            Directory.CreateDirectory(_dir);
            var texGuid = WriteTextures(out var alphaGuid);
            var matGuid = new string[_s.Materials.Count];
            for (int i = 0; i < _s.Materials.Count; i++) matGuid[i] = WriteMaterial(i, texGuid[i], alphaGuid[i]);
            string defaultMat = null;
            var meshGuid = new string[_s.Meshes.Count];
            var usedMeshNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < _s.Meshes.Count; i++)
            {
                string mn = Safe(_s.Meshes[i].Name);
                while (!usedMeshNames.Add(mn)) mn += "_";
                meshGuid[i] = WriteMesh(_s.Meshes[i], Path.Combine(_dir, "Meshes", mn + ".asset"));
            }
            string controller = null;
            if (_s.Clips.Count > 0)
            {
                var clipGuid = new List<(string name, string guid)>();
                var usedClip = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var clip in _s.Clips)
                {
                    string cn = Safe(clip.Name);
                    while (!usedClip.Add(cn)) cn += "_";
                    clipGuid.Add((clip.Name, WriteClip(clip, Path.Combine(_dir, "Animations", cn + ".anim"))));
                }
                controller = WriteController(name, clipGuid);
            }
            for (int i = 0; i < _s.Nodes.Count; i++)
                if (_s.Nodes[i].Mesh >= 0 && _s.Nodes[i].Materials.Any(m => m < 0) && defaultMat == null)
                    defaultMat = WriteMaterialFile("Default", null, null, false, 0.5f, new float[] { 0.8f, 0.8f, 0.8f, 1 });
            WritePrefab(name, meshGuid, matGuid, defaultMat, controller);
            return Path.Combine(_dir, name + ".prefab");
        }

        // ---------------------------------------------------------------- textures

        string[] WriteTextures(out string[] alphaGuids)
        {
            var guids = new string[_s.Materials.Count];
            alphaGuids = new string[_s.Materials.Count];
            var done = new Dictionary<string, (string guid, string alpha)>(StringComparer.OrdinalIgnoreCase);
            bool templateWantsAlpha = _templateMat != null && File.ReadAllText(_templateMat).Contains("- _AlphaR:");
            for (int i = 0; i < _s.Materials.Count; i++)
            {
                var m = _s.Materials[i];
                if (m.Texture == null) continue;
                string key = m.TextureBytes != null ? "embedded:" + m.Texture : m.Texture;
                if (!done.TryGetValue(key, out var g))
                {
                    string file = Safe(Path.GetFileName(m.Texture));
                    string target = Path.Combine(_dir, "Textures", file);
                    Directory.CreateDirectory(Path.GetDirectoryName(target));
                    int n = 1;
                    while (File.Exists(target) && Written.Contains(target))
                        target = Path.Combine(_dir, "Textures", Path.GetFileNameWithoutExtension(file) + "_" + n++ + Path.GetExtension(file));
                    if (m.TextureBytes != null) File.WriteAllBytes(target, m.TextureBytes);
                    else File.Copy(m.Texture, target, true);
                    g.guid = NewGuid();
                    File.WriteAllText(target + ".meta", Meta(g.guid, "texture"), new UTF8Encoding(false));
                    Written.Add(target);
                    if (templateWantsAlpha)
                    {
                        string alphaPath = Path.Combine(Path.GetDirectoryName(target), Path.GetFileNameWithoutExtension(target) + "_alpha.png");
                        if (Images.WriteAlphaAsRed(target, alphaPath))
                        {
                            g.alpha = NewGuid();
                            File.WriteAllText(alphaPath + ".meta", Meta(g.alpha, "texture"), new UTF8Encoding(false));
                            Written.Add(alphaPath);
                        }
                    }
                    done[key] = g;
                }
                guids[i] = g.guid;
                alphaGuids[i] = g.alpha;
            }
            return guids;
        }

        // ---------------------------------------------------------------- materials

        string WriteMaterial(int i, string texGuid, string alphaGuid)
        {
            var m = _s.Materials[i];
            return WriteMaterialFile(m.Name, texGuid, alphaGuid, m.AlphaCut || alphaGuid != null && m.AlphaCut, m.Cutoff, m.Color);
        }

        readonly HashSet<string> _matNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        string WriteMaterialFile(string name, string texGuid, string alphaGuid, bool alphaCut, float cutoff, float[] color)
        {
            string file = Safe(name);
            while (!_matNames.Add(file)) file += "_";
            string guid = NewGuid();
            string tex = texGuid != null ? $"{{fileID: 2800000, guid: {texGuid}, type: 3}}" : "{fileID: 0}";
            string text;
            if (_templateMat != null)
            {
                text = File.ReadAllText(_templateMat).Replace("\r", "");
                text = Regex.Replace(text, @"(?m)^  m_Name: .*$", "  m_Name: " + UnityYaml.Name(name));
                text = SetTexture(text, "_MainTex", tex);
                if (alphaGuid != null) text = SetTexture(text, "_AlphaR", $"{{fileID: 2800000, guid: {alphaGuid}, type: 3}}");
            }
            else
            {
                var sb = new StringBuilder(Header);
                sb.Append("--- !u!21 &2100000\nMaterial:\n  serializedVersion: 6\n").Append(Common);
                sb.Append("  m_Name: ").Append(UnityYaml.Name(name)).Append('\n');
                sb.Append("  m_Shader: {fileID: 46, guid: 0000000000000000f000000000000000, type: 0}\n");
                sb.Append("  m_ShaderKeywords: ").Append(alphaCut ? "_ALPHATEST_ON" : "").Append('\n');
                sb.Append("  m_LightmapFlags: 4\n  m_EnableInstancingVariants: 0\n  m_DoubleSidedGI: 0\n");
                sb.Append("  m_CustomRenderQueue: ").Append(alphaCut ? "2450" : "-1").Append('\n');
                sb.Append(alphaCut ? "  stringTagMap:\n    RenderType: TransparentCutout\n" : "  stringTagMap: {}\n");
                sb.Append("  disabledShaderPasses: []\n  m_SavedProperties:\n    serializedVersion: 3\n    m_TexEnvs:\n");
                sb.Append("    - _MainTex:\n        m_Texture: ").Append(tex).Append("\n        m_Scale: {x: 1, y: 1}\n        m_Offset: {x: 0, y: 0}\n");
                sb.Append("    m_Floats:\n");
                sb.Append("    - _Cutoff: ").Append(UnityYaml.F(cutoff)).Append('\n');
                sb.Append("    - _Mode: ").Append(alphaCut ? 1 : 0).Append('\n');
                sb.Append("    - _Glossiness: 0\n    - _Metallic: 0\n    - _SrcBlend: 1\n    - _DstBlend: 0\n    - _ZWrite: 1\n");
                sb.Append("    m_Colors:\n    - _Color: {r: ").Append(UnityYaml.F(color[0])).Append(", g: ").Append(UnityYaml.F(color[1]))
                  .Append(", b: ").Append(UnityYaml.F(color[2])).Append(", a: ").Append(UnityYaml.F(color[3])).Append("}\n");
                text = sb.ToString();
            }
            Save(Path.Combine(_dir, "Materials", file + ".mat"), text, guid, "2100000");
            return guid;
        }

        /// <summary>Points a texture slot of a material's YAML at another texture (adds the slot if missing).</summary>
        static string SetTexture(string text, string slot, string reference)
        {
            var re = new Regex(@"(?m)^(\s*- " + Regex.Escape(slot) + @":\s*\n\s*m_Texture: ).*$");
            if (re.IsMatch(text)) return re.Replace(text, m => m.Groups[1].Value + reference, 1);
            var envs = new Regex(@"(?m)^(\s*)m_TexEnvs:\s*\n");
            var em = envs.Match(text);
            if (!em.Success) return text;
            string ind = em.Groups[1].Value;
            string entry = $"{ind}- {slot}:\n{ind}    m_Texture: {reference}\n{ind}    m_Scale: {{x: 1, y: 1}}\n{ind}    m_Offset: {{x: 0, y: 0}}\n";
            return text.Insert(em.Index + em.Length, entry);
        }

        // ---------------------------------------------------------------- mesh

        string WriteMesh(MeshData m, string path)
        {
            int n = m.Positions.Length;
            bool skinned = m.Skinned;
            bool i32 = n > 65535;
            var indices = new List<int>();
            var subs = new List<(int first, int count, V3 min, V3 max)>();
            foreach (var tri in m.SubMeshes)
            {
                V3 mn = new V3(float.MaxValue, float.MaxValue, float.MaxValue), mx = new V3(float.MinValue, float.MinValue, float.MinValue);
                foreach (int v in tri) { mn = V3.Min(mn, m.Positions[v]); mx = V3.Max(mx, m.Positions[v]); }
                if (tri.Length == 0) { mn = V3.Zero; mx = V3.Zero; }
                subs.Add((indices.Count, tri.Length, mn, mx));
                indices.AddRange(tri);
            }
            V3 bmin = n > 0 ? m.Positions.Aggregate(V3.Min) : V3.Zero, bmax = n > 0 ? m.Positions.Aggregate(V3.Max) : V3.Zero;

            // stream 0: position, normal, uv0; stream 1: blend weights + indices
            bool hasN = m.Normals != null, hasUv = m.Uv != null;
            int stride0 = 12 + (hasN ? 12 : 0) + (hasUv ? 8 : 0);
            int size0 = n * stride0;
            int start1 = (size0 + 15) & ~15;
            int total = skinned ? start1 + n * 32 : size0;
            var data = new byte[total];
            for (int v = 0; v < n; v++)
            {
                int o = v * stride0;
                PutF(data, o, m.Positions[v].X); PutF(data, o + 4, m.Positions[v].Y); PutF(data, o + 8, m.Positions[v].Z);
                o += 12;
                if (hasN) { PutF(data, o, m.Normals[v].X); PutF(data, o + 4, m.Normals[v].Y); PutF(data, o + 8, m.Normals[v].Z); o += 12; }
                if (hasUv) { PutF(data, o, m.Uv[v].X); PutF(data, o + 4, m.Uv[v].Y); }
                if (skinned)
                {
                    int s = start1 + v * 32;
                    for (int k = 0; k < 4; k++)
                    {
                        PutF(data, s + k * 4, m.BoneWeight[v * 4 + k]);
                        Array.Copy(BitConverter.GetBytes((uint)m.BoneIndex[v * 4 + k]), 0, data, s + 16 + k * 4, 4);
                    }
                }
            }
            var ib = new byte[indices.Count * (i32 ? 4 : 2)];
            for (int i = 0; i < indices.Count; i++)
            {
                if (i32) Array.Copy(BitConverter.GetBytes((uint)indices[i]), 0, ib, i * 4, 4);
                else Array.Copy(BitConverter.GetBytes((ushort)indices[i]), 0, ib, i * 2, 2);
            }

            var sb = new StringBuilder(Header);
            sb.Append("--- !u!43 &4300000\nMesh:\n").Append(Common);
            sb.Append("  m_Name: ").Append(UnityYaml.Name(m.Name)).Append("\n  serializedVersion: 10\n  m_SubMeshes:\n");
            foreach (var s in subs)
            {
                sb.Append("  - serializedVersion: 2\n    firstByte: ").Append(s.first * (i32 ? 4 : 2))
                  .Append("\n    indexCount: ").Append(s.count).Append("\n    topology: 0\n    baseVertex: 0\n    firstVertex: 0\n    vertexCount: ").Append(n)
                  .Append("\n    localAABB:\n      m_Center: ").Append(UnityYaml.V((s.min + s.max) * 0.5f))
                  .Append("\n      m_Extent: ").Append(UnityYaml.V((s.max - s.min) * 0.5f)).Append('\n');
            }
            sb.Append("  m_Shapes:\n    vertices: []\n    shapes: []\n    channels: []\n    fullWeights: []\n");
            if (skinned)
            {
                sb.Append("  m_BindPose:\n");
                foreach (var b in m.BindPoses)
                {
                    bool first = true;
                    for (int r = 0; r < 4; r++)
                        for (int c = 0; c < 4; c++)
                        {
                            sb.Append(first ? "  - " : "    ").Append('e').Append(r).Append(c).Append(": ").Append(UnityYaml.F((float)b.M[r, c])).Append('\n');
                            first = false;
                        }
                }
                sb.Append("  m_BoneNameHashes: \n  m_RootBoneNameHash: 0\n  m_BonesAABB:\n");
                // each bone's bounds in its own space, from the vertices it moves (Unity culls skinned meshes with them)
                var bmn = new V3[m.BindPoses.Length];
                var bmx = new V3[m.BindPoses.Length];
                var any = new bool[m.BindPoses.Length];
                for (int v = 0; v < n; v++)
                    for (int k = 0; k < 4; k++)
                    {
                        int b = m.BoneIndex[v * 4 + k];
                        if (m.BoneWeight[v * 4 + k] <= 0 || b < 0 || b >= bmn.Length) continue;
                        V3 p = m.BindPoses[b].MultiplyPoint(m.Positions[v]);
                        if (!any[b]) { bmn[b] = p; bmx[b] = p; any[b] = true; }
                        else { bmn[b] = V3.Min(bmn[b], p); bmx[b] = V3.Max(bmx[b], p); }
                    }
                for (int b = 0; b < bmn.Length; b++)
                {
                    if (any[b]) sb.Append("  - m_Min: ").Append(UnityYaml.V(bmn[b])).Append("\n    m_Max: ").Append(UnityYaml.V(bmx[b])).Append('\n');
                    else sb.Append("  - m_Min: {x: Infinity, y: Infinity, z: Infinity}\n    m_Max: {x: -Infinity, y: -Infinity, z: -Infinity}\n");
                }
            }
            else sb.Append("  m_BindPose: []\n  m_BoneNameHashes: \n  m_RootBoneNameHash: 0\n  m_BonesAABB: []\n");
            sb.Append("  m_VariableBoneCountWeights:\n    m_Data: \n  m_MeshCompression: 0\n  m_IsReadable: 1\n  m_KeepVertices: 1\n  m_KeepIndices: 1\n");
            sb.Append("  m_IndexFormat: ").Append(i32 ? 1 : 0).Append("\n  m_IndexBuffer: ").Append(UnityYaml.Hex(ib)).Append('\n');
            sb.Append("  m_VertexData:\n    serializedVersion: 3\n    m_VertexCount: ").Append(n).Append("\n    m_Channels:\n");
            void Ch(int stream, int offset, int format, int dim) =>
                sb.Append("    - stream: ").Append(stream).Append("\n      offset: ").Append(offset).Append("\n      format: ").Append(format).Append("\n      dimension: ").Append(dim).Append('\n');
            Ch(0, 0, 0, 3);                                   // position
            if (hasN) Ch(0, 12, 0, 3); else Ch(0, 0, 0, 0);   // normal
            Ch(0, 0, 0, 0);                                   // tangent
            Ch(0, 0, 0, 0);                                   // colour
            if (hasUv) Ch(0, hasN ? 24 : 12, 0, 2); else Ch(0, 0, 0, 0); // uv0
            for (int k = 0; k < 7; k++) Ch(0, 0, 0, 0);       // uv1-7
            if (skinned) { Ch(1, 0, 0, 4); Ch(1, 16, 10, 4); } // blend weights (float), blend indices (uint32)
            else { Ch(0, 0, 0, 0); Ch(0, 0, 0, 0); }
            sb.Append("    m_DataSize: ").Append(total).Append("\n    _typelessdata: ").Append(UnityYaml.Hex(data)).Append('\n');
            sb.Append("  m_CompressedMesh:\n");
            foreach (string pv in new[] { "m_Vertices", "m_UV", "m_Normals", "m_Tangents", "m_Weights", "m_NormalSigns", "m_TangentSigns", "m_FloatColors", "m_BoneIndices", "m_Triangles" })
            {
                bool hasRange = pv == "m_Vertices" || pv == "m_UV" || pv == "m_Normals" || pv == "m_Tangents" || pv == "m_FloatColors";
                sb.Append("    ").Append(pv).Append(":\n      m_NumItems: 0\n");
                if (hasRange) sb.Append("      m_Range: 0\n      m_Start: 0\n");
                sb.Append("      m_Data: \n      m_BitSize: 0\n");
            }
            sb.Append("    m_UVInfo: 0\n");
            sb.Append("  m_LocalAABB:\n    m_Center: ").Append(UnityYaml.V((bmin + bmax) * 0.5f)).Append("\n    m_Extent: ").Append(UnityYaml.V((bmax - bmin) * 0.5f)).Append('\n');
            sb.Append("  m_MeshUsageFlags: 0\n  m_BakedConvexCollisionMesh: \n  m_BakedTriangleCollisionMesh: \n");
            sb.Append("  m_MeshMetrics[0]: 1\n  m_MeshMetrics[1]: 1\n  m_MeshOptimizationFlags: 1\n");
            sb.Append("  m_StreamData:\n    offset: 0\n    size: 0\n    path: \n");
            string guid = NewGuid();
            Save(path, sb.ToString(), guid, "4300000");
            return guid;
        }

        static void PutF(byte[] d, int at, float v) => Array.Copy(BitConverter.GetBytes(v), 0, d, at, 4);

        // ---------------------------------------------------------------- animation clip

        string WriteClip(Clip clip, string path)
        {
            _s.SaveRest(out var restT, out var restR, out var restS);
            var pos = new StringBuilder();
            var rot = new StringBuilder();
            var scl = new StringBuilder();
            var editor = new StringBuilder();
            const float Eps = 1e-5f;
            foreach (var tr in clip.Tracks)
            {
                string p = _s.PathOf(tr.Node);
                int node = tr.Node;
                bool Moves(Func<int, float[]> at, float[] rest) =>
                    Enumerable.Range(0, tr.Times.Length).Any(f => at(f).Zip(rest, (a, b) => Math.Abs(a - b)).Max() > Eps);
                if (tr.T != null && Moves(f => new[] { tr.T[f].X, tr.T[f].Y, tr.T[f].Z }, new[] { restT[node].X, restT[node].Y, restT[node].Z }))
                    VectorCurve(pos, editor, p, "m_LocalPosition", tr.Times, f => new[] { tr.T[f].X, tr.T[f].Y, tr.T[f].Z });
                if (tr.R != null)
                {
                    var rr = restR[node];
                    // compare rotations by angle (q and -q are the same rotation)
                    bool moves = tr.R.Any(q => Math.Abs(Quat.Dot(q, rr)) < 1 - 1e-7f);
                    if (moves) VectorCurve(rot, editor, p, "m_LocalRotation", tr.Times, f => new[] { tr.R[f].X, tr.R[f].Y, tr.R[f].Z, tr.R[f].W });
                }
                if (tr.S != null && Moves(f => new[] { tr.S[f].X, tr.S[f].Y, tr.S[f].Z }, new[] { restS[node].X, restS[node].Y, restS[node].Z }))
                    VectorCurve(scl, editor, p, "m_LocalScale", tr.Times, f => new[] { tr.S[f].X, tr.S[f].Y, tr.S[f].Z });
            }
            string List(StringBuilder b) => b.Length == 0 ? " []\n" : "\n" + b;

            var sb = new StringBuilder(Header);
            sb.Append("--- !u!74 &7400000\nAnimationClip:\n").Append(Common);
            sb.Append("  m_Name: ").Append(UnityYaml.Name(clip.Name)).Append("\n  serializedVersion: 6\n  m_Legacy: 0\n  m_Compressed: 0\n  m_UseHighQualityCurve: 1\n");
            sb.Append("  m_RotationCurves:").Append(List(rot));
            sb.Append("  m_CompressedRotationCurves: []\n  m_EulerCurves: []\n");
            sb.Append("  m_PositionCurves:").Append(List(pos));
            sb.Append("  m_ScaleCurves:").Append(List(scl));
            sb.Append("  m_FloatCurves: []\n  m_PPtrCurves: []\n  m_SampleRate: ").Append(UnityYaml.F(clip.Fps)).Append("\n  m_WrapMode: 0\n");
            sb.Append("  m_Bounds:\n    m_Center: {x: 0, y: 0, z: 0}\n    m_Extent: {x: 0, y: 0, z: 0}\n");
            sb.Append("  m_ClipBindingConstant:\n    genericBindings: []\n    pptrCurveMapping: []\n");
            sb.Append("  m_AnimationClipSettings:\n    serializedVersion: 2\n    m_AdditiveReferencePoseClip: {fileID: 0}\n    m_AdditiveReferencePoseTime: 0\n");
            sb.Append("    m_StartTime: 0\n    m_StopTime: ").Append(UnityYaml.F(clip.Length)).Append('\n');
            sb.Append("    m_OrientationOffsetY: 0\n    m_Level: 0\n    m_CycleOffset: 0\n    m_HasAdditiveReferencePose: 0\n");
            sb.Append("    m_LoopTime: ").Append(clip.Loop || LooksLooping(clip.Name) ? 1 : 0).Append('\n');
            sb.Append("    m_LoopBlend: 0\n    m_LoopBlendOrientation: 0\n    m_LoopBlendPositionY: 0\n    m_LoopBlendPositionXZ: 0\n");
            sb.Append("    m_KeepOriginalOrientation: 0\n    m_KeepOriginalPositionY: 1\n    m_KeepOriginalPositionXZ: 0\n    m_HeightFromFeet: 0\n    m_Mirror: 0\n");
            sb.Append("  m_EditorCurves:").Append(List(editor));
            sb.Append("  m_EulerEditorCurves: []\n  m_HasGenericRootTransform: 0\n  m_HasMotionFloatCurves: 0\n  m_Events: []\n");
            string guid = NewGuid();
            Save(path, sb.ToString(), guid, "7400000");
            return guid;
        }

        static bool LooksLooping(string name)
        {
            string n = name.ToLowerInvariant();
            return n.Contains("idle") || n.Contains("run") || n.Contains("walk") || n.Contains("loop");
        }

        /// <summary>One vector curve (runtime list) plus its per-component float curves (editor list).</summary>
        static void VectorCurve(StringBuilder runtime, StringBuilder editor, string path, string attribute, float[] times, Func<int, float[]> at)
        {
            int n = times.Length;
            var vals = Enumerable.Range(0, n).Select(at).ToArray();
            int dim = vals[0].Length;
            string[] comp = { "x", "y", "z", "w" };
            // slopes: central differences through the baked frames
            float[] Slope(int f)
            {
                int a = Math.Max(0, f - 1), b = Math.Min(n - 1, f + 1);
                float dt = times[b] - times[a];
                var s = new float[dim];
                if (dt > 1e-6f) for (int k = 0; k < dim; k++) s[k] = (vals[b][k] - vals[a][k]) / dt;
                return s;
            }
            string Vec(float[] v) => dim == 4
                ? $"{{x: {UnityYaml.F(v[0])}, y: {UnityYaml.F(v[1])}, z: {UnityYaml.F(v[2])}, w: {UnityYaml.F(v[3])}}}"
                : $"{{x: {UnityYaml.F(v[0])}, y: {UnityYaml.F(v[1])}, z: {UnityYaml.F(v[2])}}}";
            string third = dim == 4 ? "{x: 0.33333334, y: 0.33333334, z: 0.33333334, w: 0.33333334}" : "{x: 0.33333334, y: 0.33333334, z: 0.33333334}";

            runtime.Append("  - curve:\n      serializedVersion: 2\n      m_Curve:\n");
            for (int f = 0; f < n; f++)
            {
                string s = Vec(Slope(f));
                runtime.Append("      - serializedVersion: 3\n        time: ").Append(UnityYaml.F(times[f]))
                       .Append("\n        value: ").Append(Vec(vals[f]))
                       .Append("\n        inSlope: ").Append(s).Append("\n        outSlope: ").Append(s)
                       .Append("\n        tangentMode: 0\n        weightedMode: 0\n        inWeight: ").Append(third)
                       .Append("\n        outWeight: ").Append(third).Append('\n');
            }
            runtime.Append("      m_PreInfinity: 2\n      m_PostInfinity: 2\n      m_RotationOrder: 4\n    path: ").Append(UnityYaml.Name(path)).Append('\n');

            for (int k = 0; k < dim; k++)
            {
                editor.Append("  - curve:\n      serializedVersion: 2\n      m_Curve:\n");
                for (int f = 0; f < n; f++)
                {
                    string s = UnityYaml.F(Slope(f)[k]);
                    editor.Append("      - serializedVersion: 3\n        time: ").Append(UnityYaml.F(times[f]))
                          .Append("\n        value: ").Append(UnityYaml.F(vals[f][k]))
                          .Append("\n        inSlope: ").Append(s).Append("\n        outSlope: ").Append(s)
                          .Append("\n        tangentMode: 0\n        weightedMode: 0\n        inWeight: 0.33333334\n        outWeight: 0.33333334\n");
                }
                editor.Append("      m_PreInfinity: 2\n      m_PostInfinity: 2\n      m_RotationOrder: 4\n    attribute: ").Append(attribute).Append('.').Append(comp[k])
                      .Append("\n    path: ").Append(UnityYaml.Name(path)).Append("\n    classID: 4\n    script: {fileID: 0}\n");
            }
        }

        // ---------------------------------------------------------------- controller

        string WriteController(string name, List<(string name, string guid)> clips)
        {
            long sm = NewFileId();
            var states = clips.Select(c => NewFileId()).ToList();
            var sb = new StringBuilder(Header);
            sb.Append("--- !u!91 &9100000\nAnimatorController:\n").Append(Common);
            sb.Append("  m_Name: ").Append(UnityYaml.Name(name)).Append("\n  serializedVersion: 5\n  m_AnimatorParameters: []\n  m_AnimatorLayers:\n");
            sb.Append("  - serializedVersion: 5\n    m_Name: Base Layer\n    m_StateMachine: {fileID: ").Append(sm).Append("}\n    m_Mask: {fileID: 0}\n");
            sb.Append("    m_Motions: []\n    m_Behaviours: []\n    m_BlendingMode: 0\n    m_SyncedLayerIndex: -1\n    m_DefaultWeight: 0\n");
            sb.Append("    m_IKPass: 0\n    m_SyncedLayerAffectsTiming: 0\n    m_Controller: {fileID: 9100000}\n");
            sb.Append("--- !u!1107 &").Append(sm).Append("\nAnimatorStateMachine:\n  serializedVersion: 6\n");
            sb.Append(Common.Replace("m_ObjectHideFlags: 0", "m_ObjectHideFlags: 1"));
            sb.Append("  m_Name: Base Layer\n  m_ChildStates:\n");
            for (int i = 0; i < states.Count; i++)
                sb.Append("  - serializedVersion: 1\n    m_State: {fileID: ").Append(states[i]).Append("}\n    m_Position: {x: ")
                  .Append(300 + (i % 4) * 220).Append(", y: ").Append(60 + (i / 4) * 60).Append(", z: 0}\n");
            sb.Append("  m_ChildStateMachines: []\n  m_AnyStateTransitions: []\n  m_EntryTransitions: []\n  m_StateMachineTransitions: {}\n");
            sb.Append("  m_StateMachineBehaviours: []\n  m_AnyStatePosition: {x: 50, y: 20, z: 0}\n  m_EntryPosition: {x: 50, y: 120, z: 0}\n");
            sb.Append("  m_ExitPosition: {x: 800, y: 120, z: 0}\n  m_ParentStateMachinePosition: {x: 800, y: 20, z: 0}\n");
            sb.Append("  m_DefaultState: {fileID: ").Append(states.Count > 0 ? states[0] : 0).Append("}\n");
            for (int i = 0; i < states.Count; i++)
            {
                sb.Append("--- !u!1102 &").Append(states[i]).Append("\nAnimatorState:\n  serializedVersion: 6\n");
                sb.Append(Common.Replace("m_ObjectHideFlags: 0", "m_ObjectHideFlags: 1"));
                sb.Append("  m_Name: ").Append(UnityYaml.Name(clips[i].name)).Append('\n');
                sb.Append("  m_Speed: 1\n  m_CycleOffset: 0\n  m_Transitions: []\n  m_StateMachineBehaviours: []\n  m_Position: {x: 50, y: 50, z: 0}\n");
                sb.Append("  m_IKOnFeet: 0\n  m_WriteDefaultValues: 1\n  m_Mirror: 0\n  m_SpeedParameterActive: 0\n  m_MirrorParameterActive: 0\n");
                sb.Append("  m_CycleOffsetParameterActive: 0\n  m_TimeParameterActive: 0\n");
                sb.Append("  m_Motion: {fileID: 7400000, guid: ").Append(clips[i].guid).Append(", type: 2}\n");
                sb.Append("  m_Tag: \n  m_SpeedParameter: \n  m_MirrorParameter: \n  m_CycleOffsetParameter: \n  m_TimeParameter: \n");
            }
            string guid = NewGuid();
            Save(Path.Combine(_dir, name + ".controller"), sb.ToString(), guid, "9100000");
            return guid;
        }

        // ---------------------------------------------------------------- prefab

        void WritePrefab(string name, string[] meshGuid, string[] matGuid, string defaultMat, string controller)
        {
            int count = _s.Nodes.Count;
            var go = new long[count];
            var tf = new long[count];
            for (int i = 0; i < count; i++) { go[i] = NewFileId(); tf[i] = NewFileId(); }
            var sb = new StringBuilder(Header);
            for (int i = 0; i < count; i++)
            {
                var n = _s.Nodes[i];
                var comps = new List<(long id, string text)>();
                if (n.Mesh >= 0)
                {
                    var mesh = _s.Meshes[n.Mesh];
                    string meshRef = $"{{fileID: 4300000, guid: {meshGuid[n.Mesh]}, type: 2}}";
                    var mats = new StringBuilder();
                    int slots = Math.Max(1, mesh.SubMeshes.Count);
                    for (int s = 0; s < slots; s++)
                    {
                        int mi = n.Materials.Count == 0 ? -1 : n.Materials[Math.Min(s, n.Materials.Count - 1)];
                        string g = mi >= 0 ? matGuid[mi] : defaultMat;
                        mats.Append("  - ").Append(g != null ? $"{{fileID: 2100000, guid: {g}, type: 2}}" : "{fileID: 0}").Append('\n');
                    }
                    if (mesh.Skinned && n.Bones != null)
                    {
                        long id = NewFileId();
                        var t = new StringBuilder();
                        t.Append("--- !u!137 &").Append(id).Append("\nSkinnedMeshRenderer:\n").Append(Common);
                        t.Append("  m_GameObject: {fileID: ").Append(go[i]).Append("}\n");
                        t.Append(RendererFields(mats.ToString()));
                        t.Append("  serializedVersion: 2\n  m_Quality: 0\n  m_UpdateWhenOffscreen: 0\n  m_SkinnedMotionVectors: 1\n");
                        t.Append("  m_Mesh: ").Append(meshRef).Append("\n  m_Bones:\n");
                        foreach (int b in n.Bones) t.Append("  - {fileID: ").Append(b >= 0 ? tf[b] : 0).Append("}\n");
                        if (n.Bones.Length == 0) t.Replace("  m_Bones:\n", "  m_Bones: []\n");
                        int rootBone = RootBone(n.Bones);
                        t.Append("  m_BlendShapeWeights: []\n  m_RootBone: {fileID: ").Append(rootBone >= 0 ? tf[rootBone] : 0).Append("}\n");
                        // bounds in the root bone's space at bind time
                        int rbIndex = Array.IndexOf(n.Bones, rootBone);
                        M4 toRoot = rbIndex >= 0 && rbIndex < mesh.BindPoses.Length ? mesh.BindPoses[rbIndex] : M4.Identity;
                        V3 mn = new V3(float.MaxValue, float.MaxValue, float.MaxValue), mx = new V3(float.MinValue, float.MinValue, float.MinValue);
                        foreach (var p in mesh.Positions) { var q = toRoot.MultiplyPoint(p); mn = V3.Min(mn, q); mx = V3.Max(mx, q); }
                        if (mesh.Positions.Length == 0) { mn = V3.Zero; mx = V3.Zero; }
                        t.Append("  m_AABB:\n    m_Center: ").Append(UnityYaml.V((mn + mx) * 0.5f)).Append("\n    m_Extent: ").Append(UnityYaml.V((mx - mn) * 0.5f)).Append('\n');
                        t.Append("  m_DirtyAABB: 0\n");
                        comps.Add((id, t.ToString()));
                    }
                    else
                    {
                        long mf = NewFileId(), mr = NewFileId();
                        comps.Add((mf, $"--- !u!33 &{mf}\nMeshFilter:\n{Common}  m_GameObject: {{fileID: {go[i]}}}\n  m_Mesh: {meshRef}\n"));
                        comps.Add((mr, $"--- !u!23 &{mr}\nMeshRenderer:\n{Common}  m_GameObject: {{fileID: {go[i]}}}\n" + RendererFields(mats.ToString())));
                    }
                }
                if (i == 0 && controller != null)
                {
                    long an = NewFileId();
                    comps.Add((an, $"--- !u!95 &{an}\nAnimator:\n  serializedVersion: 3\n{Common}  m_GameObject: {{fileID: {go[i]}}}\n  m_Enabled: 1\n" +
                        "  m_Avatar: {fileID: 0}\n" +
                        $"  m_Controller: {{fileID: 9100000, guid: {controller}, type: 2}}\n" +
                        "  m_CullingMode: 0\n  m_UpdateMode: 0\n  m_ApplyRootMotion: 0\n  m_LinearVelocityBlending: 0\n  m_WarningMessage: \n" +
                        "  m_HasTransformHierarchy: 1\n  m_AllowConstantClipSamplingOptimization: 1\n  m_KeepAnimatorControllerStateOnDisable: 0\n"));
                }

                sb.Append("--- !u!1 &").Append(go[i]).Append("\nGameObject:\n").Append(Common).Append("  serializedVersion: 6\n  m_Component:\n");
                sb.Append("  - component: {fileID: ").Append(tf[i]).Append("}\n");
                foreach (var c in comps) sb.Append("  - component: {fileID: ").Append(c.id).Append("}\n");
                sb.Append("  m_Layer: 0\n  m_Name: ").Append(UnityYaml.Name(n.Name)).Append("\n  m_TagString: Untagged\n  m_Icon: {fileID: 0}\n");
                sb.Append("  m_NavMeshLayer: 0\n  m_StaticEditorFlags: 0\n  m_IsActive: ").Append(n.Active || n.Parent >= 0 && !_s.Nodes[n.Parent].Active ? 1 : 0).Append('\n');

                sb.Append("--- !u!4 &").Append(tf[i]).Append("\nTransform:\n").Append(Common);
                sb.Append("  m_GameObject: {fileID: ").Append(go[i]).Append("}\n");
                sb.Append("  m_LocalRotation: ").Append(UnityYaml.Q(n.R.Normalized)).Append('\n');
                sb.Append("  m_LocalPosition: ").Append(UnityYaml.V(n.T)).Append('\n');
                sb.Append("  m_LocalScale: ").Append(UnityYaml.V(n.S)).Append('\n');
                if (n.Children.Count == 0) sb.Append("  m_Children: []\n");
                else
                {
                    sb.Append("  m_Children:\n");
                    foreach (int c in n.Children) sb.Append("  - {fileID: ").Append(tf[c]).Append("}\n");
                }
                sb.Append("  m_Father: {fileID: ").Append(n.Parent >= 0 ? tf[n.Parent] : 0).Append("}\n");
                sb.Append("  m_RootOrder: ").Append(n.Parent >= 0 ? _s.Nodes[n.Parent].Children.IndexOf(i) : 0).Append('\n');
                sb.Append("  m_LocalEulerAnglesHint: {x: 0, y: 0, z: 0}\n");
                foreach (var c in comps) sb.Append(c.text);
            }
            Save(Path.Combine(_dir, name + ".prefab"), sb.ToString(), NewGuid(), "prefab");
        }

        /// <summary>The bone that is an ancestor of (or equal to) the others: the skin's root bone.</summary>
        int RootBone(int[] bones)
        {
            var set = new HashSet<int>(bones.Where(b => b >= 0));
            foreach (int b in set)
            {
                int p = _s.Nodes[b].Parent;
                bool hasBoneAncestor = false;
                while (p >= 0) { if (set.Contains(p)) { hasBoneAncestor = true; break; } p = _s.Nodes[p].Parent; }
                if (!hasBoneAncestor) return b;
            }
            return -1;
        }

        static string RendererFields(string mats) =>
            "  m_Enabled: 1\n  m_CastShadows: 1\n  m_ReceiveShadows: 1\n  m_DynamicOccludee: 1\n  m_MotionVectors: 1\n" +
            "  m_LightProbeUsage: 1\n  m_ReflectionProbeUsage: 1\n  m_RayTracingMode: 2\n  m_RenderingLayerMask: 1\n  m_RendererPriority: 0\n" +
            "  m_Materials:\n" + mats +
            "  m_StaticBatchInfo:\n    firstSubMesh: 0\n    subMeshCount: 0\n  m_StaticBatchRoot: {fileID: 0}\n  m_ProbeAnchor: {fileID: 0}\n" +
            "  m_LightProbeVolumeOverride: {fileID: 0}\n  m_ScaleInLightmap: 1\n  m_ReceiveGI: 1\n  m_PreserveUVs: 0\n" +
            "  m_IgnoreNormalsForChartDetection: 0\n  m_ImportantGI: 0\n  m_StitchLightmapSeams: 1\n  m_SelectedEditorRenderState: 3\n" +
            "  m_MinimumChartSize: 4\n  m_AutoUVMaxDistance: 0.5\n  m_AutoUVMaxAngle: 89\n  m_LightmapParameters: {fileID: 0}\n" +
            "  m_SortingLayerID: 0\n  m_SortingLayer: 0\n  m_SortingOrder: 0\n";
    }

    /// <summary>Image helpers (System.Drawing: PNG, JPG, BMP, GIF, TIFF; TGA via a small reader).</summary>
    public static class Images
    {
        public static Bitmap Load(string path)
        {
            if (Path.GetExtension(path).Equals(".tga", StringComparison.OrdinalIgnoreCase)) return Tga.Load(File.ReadAllBytes(path));
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read))
            using (var img = Image.FromStream(fs))
                return new Bitmap(img);
        }

        public static Bitmap Load(byte[] bytes)
        {
            try
            {
                using (var ms = new MemoryStream(bytes))
                using (var img = Image.FromStream(ms))
                    return new Bitmap(img);
            }
            catch (ArgumentException) { return Tga.Load(bytes); }
        }

        /// <summary>
        /// Colour texture with alpha taken from a second texture's red channel (Grim Soul's _AlphaR), as a 32-bit bitmap.
        /// Either may be null.
        /// </summary>
        public static Bitmap Merge(string color, string alphaR, bool opaque = false)
        {
            Bitmap c = color != null ? Load(color) : null;
            Bitmap a = alphaR != null ? Load(alphaR) : null;
            try
            {
                int w = c?.Width ?? a.Width, h = c?.Height ?? a.Height;
                var result = new Bitmap(w, h, PixelFormat.Format32bppArgb);
                int[] cp = c != null ? Pixels(c, w, h) : null;
                int[] ap = a != null ? Pixels(a, w, h) : null;
                var o = new int[w * h];
                for (int i = 0; i < o.Length; i++)
                {
                    int px = cp != null ? cp[i] : unchecked((int)0xFFFFFFFF);
                    if (ap != null) px = (px & 0x00FFFFFF) | (((ap[i] >> 16) & 0xFF) << 24);
                    if (opaque) px |= unchecked((int)0xFF000000);
                    o[i] = px;
                }
                var bd = result.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
                System.Runtime.InteropServices.Marshal.Copy(o, 0, bd.Scan0, o.Length);
                result.UnlockBits(bd);
                return result;
            }
            finally
            {
                c?.Dispose();
                a?.Dispose();
            }
        }

        /// <summary>ARGB pixels of a bitmap, scaled to w x h when the sizes differ.</summary>
        public static int[] Pixels(Bitmap b, int w, int h)
        {
            Bitmap src = b;
            if (b.Width != w || b.Height != h)
            {
                src = new Bitmap(w, h, PixelFormat.Format32bppArgb);
                using (var g = Graphics.FromImage(src))
                {
                    g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBilinear;
                    g.DrawImage(b, 0, 0, w, h);
                }
            }
            var bd = src.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            var px = new int[w * h];
            for (int y = 0; y < h; y++)
                System.Runtime.InteropServices.Marshal.Copy(bd.Scan0 + y * bd.Stride, px, y * w, w);
            src.UnlockBits(bd);
            if (!ReferenceEquals(src, b)) src.Dispose();
            return px;
        }

        /// <summary>Writes the alpha of an image as a greyscale PNG (alpha in red, like _AlphaR). False if it has no alpha.</summary>
        public static bool WriteAlphaAsRed(string image, string target)
        {
            try
            {
                using (var b = Load(image))
                {
                    if (!Image.IsAlphaPixelFormat(b.PixelFormat)) return false;
                    int[] px = Pixels(b, b.Width, b.Height);
                    if (px.All(p => (p >> 24 & 0xFF) == 0xFF)) return false;
                    for (int i = 0; i < px.Length; i++)
                    {
                        int a = (px[i] >> 24) & 0xFF;
                        px[i] = unchecked((int)0xFF000000) | (a << 16) | (a << 8) | a;
                    }
                    using (var o = new Bitmap(b.Width, b.Height, PixelFormat.Format32bppArgb))
                    {
                        var bd = o.LockBits(new Rectangle(0, 0, o.Width, o.Height), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
                        System.Runtime.InteropServices.Marshal.Copy(px, 0, bd.Scan0, px.Length);
                        o.UnlockBits(bd);
                        o.Save(target, ImageFormat.Png);
                    }
                    return true;
                }
            }
            catch (Exception) { return false; }
        }
    }

    /// <summary>Minimal TGA reader (uncompressed and RLE, 24/32-bit and 8-bit grey).</summary>
    public static class Tga
    {
        public static Bitmap Load(byte[] d)
        {
            int idLen = d[0], type = d[2], w = d[12] | d[13] << 8, h = d[14] | d[15] << 8, bpp = d[16], desc = d[17];
            int cmapLen = d[5] | d[6] << 8, cmapBits = d[7];
            int pos = 18 + idLen + cmapLen * ((cmapBits + 7) / 8);
            int bytes = bpp / 8;
            var px = new int[w * h];
            bool rle = type >= 9;
            int i = 0;
            int Read()
            {
                int b = d[pos], g = bytes > 1 ? d[pos + 1] : b, r = bytes > 2 ? d[pos + 2] : b, a = bytes > 3 ? d[pos + 3] : 255;
                pos += bytes;
                return a << 24 | r << 16 | g << 8 | b;
            }
            while (i < px.Length && pos < d.Length)
            {
                if (rle)
                {
                    int head = d[pos++];
                    int n = (head & 0x7F) + 1;
                    if ((head & 0x80) != 0) { int v = Read(); for (int k = 0; k < n && i < px.Length; k++) px[i++] = v; }
                    else for (int k = 0; k < n && i < px.Length; k++) px[i++] = Read();
                }
                else px[i++] = Read();
            }
            var bmp = new Bitmap(w, h, PixelFormat.Format32bppArgb);
            var bd = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
            bool topDown = (desc & 0x20) != 0;
            for (int y = 0; y < h; y++)
                System.Runtime.InteropServices.Marshal.Copy(px, (topDown ? y : h - 1 - y) * w, bd.Scan0 + y * bd.Stride, w);
            bmp.UnlockBits(bd);
            return bmp;
        }
    }
}

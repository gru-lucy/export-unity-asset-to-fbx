using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;

namespace UnityModelTool
{
    public partial class UnityReader
    {
        /// <summary>A humanoid clip's float curves and settings, read with a line scanner (much faster than the YAML parser).</summary>
        sealed class HumanClipData
        {
            public string Name = "clip";
            public float Start, Stop = -1, OrientationOffsetY;
            public bool Loop, BakedXZ = true;
            public readonly Dictionary<string, Curve> Curves = new Dictionary<string, Curve>();
        }

        static float Num(string line, int at)
        {
            string s = line.Substring(at).Trim();
            if (s == "Infinity") return float.PositiveInfinity;
            if (s == "-Infinity") return float.NegativeInfinity;
            return float.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out float f) ? f : 0;
        }

        static HumanClipData ScanHumanClip(string file)
        {
            var d = new HumanClipData();
            bool inFloat = false;
            var keys = new List<Curve.Key>();
            Curve.Key key = default;
            bool haveKey = false;
            string attr = null, path = null;
            void EndKey() { if (haveKey) keys.Add(key); haveKey = false; }
            void EndCurve()
            {
                EndKey();
                if (attr != null && string.IsNullOrEmpty(path) && keys.Count > 0) d.Curves[attr] = new Curve(keys, 1);
                keys = new List<Curve.Key>();
                attr = path = null;
            }
            void KeyField(string f)
            {
                if (f.StartsWith("time: ", StringComparison.Ordinal)) key.Time = Num(f, 6);
                else if (f.StartsWith("value: ", StringComparison.Ordinal)) key.V[0] = Num(f, 7);
                else if (f.StartsWith("inSlope: ", StringComparison.Ordinal)) key.In[0] = Num(f, 9);
                else if (f.StartsWith("outSlope: ", StringComparison.Ordinal)) key.Out[0] = Num(f, 10);
            }
            foreach (string line in File.ReadLines(file))
            {
                if (line.StartsWith("  m_", StringComparison.Ordinal))
                {
                    if (inFloat) EndCurve();
                    inFloat = line.StartsWith("  m_FloatCurves:", StringComparison.Ordinal);
                    if (line.StartsWith("  m_Name: ", StringComparison.Ordinal)) d.Name = line.Substring(10).Trim();
                    continue;
                }
                if (inFloat)
                {
                    // a curve starts at "  - " (written as "  - serializedVersion: 2" or "  - curve:"),
                    // a key at "      - " (its first field may be on the same line)
                    if (line.StartsWith("  - ", StringComparison.Ordinal)) EndCurve();
                    else if (line.StartsWith("      - ", StringComparison.Ordinal))
                    {
                        EndKey();
                        key = new Curve.Key { V = new float[1], In = new float[1], Out = new float[1] };
                        haveKey = true;
                        KeyField(line.Substring(8));
                    }
                    else if (haveKey && line.StartsWith("        ", StringComparison.Ordinal) && line.Length > 8 && line[8] != ' ') KeyField(line.Substring(8));
                    else if (line.StartsWith("    attribute: ", StringComparison.Ordinal)) { EndKey(); attr = line.Substring(15).Trim(); }
                    else if (line.StartsWith("    path: ", StringComparison.Ordinal)) path = PathKey(line.Substring(10).Trim());
                    continue;
                }
                if (line.StartsWith("    m_StartTime: ", StringComparison.Ordinal)) d.Start = Num(line, 17);
                else if (line.StartsWith("    m_StopTime: ", StringComparison.Ordinal)) d.Stop = Num(line, 16);
                else if (line.StartsWith("    m_LoopTime: ", StringComparison.Ordinal)) d.Loop = line.EndsWith("1", StringComparison.Ordinal);
                else if (line.StartsWith("    m_LoopBlendPositionXZ: ", StringComparison.Ordinal)) d.BakedXZ = line.EndsWith("1", StringComparison.Ordinal);
                else if (line.StartsWith("    m_OrientationOffsetY: ", StringComparison.Ordinal)) d.OrientationOffsetY = Num(line, 27);
            }
            if (inFloat) EndCurve();
            return d;
        }

        /// <summary>
        /// Reads a humanoid clip for the Animator at <paramref name="owner"/> using its avatar: human bones get rotation
        /// tracks from the muscle curves, the hips get position + rotation from the body curves (RootT / RootQ).
        /// Curves on non-human bones come from <paramref name="generic"/> (already read with ReadClip, or null) and are kept.
        /// </summary>
        static Clip ReadHumanClip(HumanClipData data, HumanAvatar av, Scene scene, int owner, Dictionary<string, int> byPath, Clip generic)
        {
            float length = 0;
            foreach (var cv in data.Curves.Values) length = Math.Max(length, cv.Keys[cv.Keys.Count - 1].Time);
            float start = data.Start, stop = data.Stop >= 0 ? data.Stop : length;
            if (stop <= start) stop = length;
            var clip = generic ?? new Clip { Name = data.Name, Fps = 30, Loop = data.Loop, Length = Math.Max(0, stop - start) };
            clip.Humanoid = true;
            int frames = generic?.Tracks.FirstOrDefault()?.Times.Length ?? Math.Max(2, (int)Math.Ceiling(clip.Length * clip.Fps - 1e-4) + 1);

            // human skeleton node -> scene node
            int nn = av.Parent.Length;
            var sn = new int[nn];
            for (int i = 0; i < nn; i++) sn[i] = av.PathOf[i] != null && byPath.TryGetValue(av.PathOf[i], out int x) ? x : -1;
            int hips = sn[av.Bone[HumanAvatar.Hips]];
            if (hips < 0) return clip;

            var muscles = new List<(int slotAxis, Curve c)>();
            foreach (var kv in data.Curves)
                if (HumanAvatar.Muscles.TryGetValue(kv.Key, out int sa)) muscles.Add((sa, kv.Value));
            var driven = new List<(int slot, int node, int skel)>();
            for (int s = 1; s < HumanAvatar.Slots; s++)
            {
                int k = av.Bone[s];
                if (k >= 0 && sn[k] >= 0 && sn[k] != hips && av.AxesOf[k] >= 0) driven.Add((s, sn[k], k));
            }
            Curve C(string n) => data.Curves.TryGetValue(n, out var c) ? c : null;
            Curve tx = C("RootT.x"), ty = C("RootT.y"), tz = C("RootT.z"), qx = C("RootQ.x"), qy = C("RootQ.y"), qz = C("RootQ.z"), qw = C("RootQ.w");
            var buf = new float[1];
            float Ev(Curve c, float t, float def) { if (c == null) return def; c.Eval(t, buf); return buf[0]; }

            // the humanoid tracks replace any generic ones on the same nodes
            var replaced = new HashSet<int>(driven.Select(d => d.node)) { hips };
            clip.Tracks.RemoveAll(t => replaced.Contains(t.Node));
            var tracks = driven.Select(d => new Track { Node = d.node, Times = new float[frames], R = new Quat[frames] }).ToList();
            var hipsTrack = new Track { Node = hips, Times = new float[frames], T = new V3[frames], R = new Quat[frames] };

            scene.SaveRest(out var rt, out var rr, out var rs);
            var w0 = scene.WorldMatrices();
            M4 ownerInv = w0[owner].Inverse();
            int hp = scene.Nodes[hips].Parent;
            M4 hipsParentInv = (ownerInv * (hp >= 0 ? w0[hp] : M4.Identity)).Inverse();
            var m = new float[HumanAvatar.Slots * 3];
            Quat offY = Quat.Axis(1, data.OrientationOffsetY);

            // body position at the clip's ends, to take travel out of clips whose XZ motion is root motion
            V3 Body(float t) => new V3(Ev(tx, t, 0), Ev(ty, t, 1), Ev(tz, t, 0)) * av.Scale;
            V3 b0 = Body(start), b1 = Body(start + clip.Length);

            try
            {
                for (int f = 0; f < frames; f++)
                {
                    float time = Math.Min(f / clip.Fps, clip.Length), at = start + time;
                    Array.Clear(m, 0, m.Length);
                    foreach (var (sa, c) in muscles) { c.Eval(at, buf); m[sa] = buf[0]; }
                    for (int i = 0; i < driven.Count; i++)
                    {
                        var d = driven[i];
                        var q = av.MuscleRotation(d.skel, m[d.slot * 3], m[d.slot * 3 + 1], m[d.slot * 3 + 2]);
                        if (f > 0 && Quat.Dot(tracks[i].R[f - 1], q) < 0) q = q.Negated;
                        scene.Nodes[d.node].R = q;
                        tracks[i].R[f] = q;
                        tracks[i].Times[f] = time;
                    }
                    scene.Nodes[hips].T = rt[hips]; scene.Nodes[hips].R = rr[hips];
                    var w = scene.WorldMatrices();
                    V3? Pos(int slot)
                    {
                        int k = av.Bone[slot];
                        return k >= 0 && sn[k] >= 0 ? (ownerInv * w[sn[k]]).MultiplyPoint(V3.Zero) : (V3?)null;
                    }
                    V3 com = av.MassCenter(Pos);
                    Quat qb = Pos(HumanAvatar.LeftUpperLeg) is V3 a1 && Pos(HumanAvatar.RightUpperLeg) is V3 a2
                              && Pos(HumanAvatar.LeftUpperArm) is V3 a3 && Pos(HumanAvatar.RightUpperArm) is V3 a4
                        ? HumanAvatar.BodyOrientation(a1, a2, a3, a4) : Quat.Identity;

                    V3 body = Body(at);
                    if (!data.BakedXZ && clip.Length > 0)
                    {
                        // root motion not baked into the pose would move the GameObject, not the body: keep the body in place
                        float u = time / clip.Length;
                        body = new V3(body.X - (b1.X - b0.X) * u, body.Y, body.Z - (b1.Z - b0.Z) * u);
                    }
                    var bq = offY * new Quat(Ev(qx, at, 0), Ev(qy, at, 0), Ev(qz, at, 0), Ev(qw, at, 1)).Normalized;
                    body = HumanAvatar.Rotate(offY, body);

                    // move the hips so the posed body's mass centre and orientation become the clip's body position/rotation
                    M4 fix = M4.Translation(body) * M4.Rotation((bq * HumanAvatar.Conj(qb)).Normalized) * M4.Translation(com * -1);
                    M4 hipsLocal = hipsParentInv * fix * (ownerInv * w[hips]);
                    hipsLocal.Decompose(out V3 ht, out Quat hr, out _);
                    if (f > 0 && Quat.Dot(hipsTrack.R[f - 1], hr) < 0) hr = hr.Negated;
                    hipsTrack.T[f] = ht; hipsTrack.R[f] = hr; hipsTrack.Times[f] = time;
                }
            }
            finally { scene.RestorePose(rt, rr, rs); }
            clip.Tracks.AddRange(tracks);
            clip.Tracks.Add(hipsTrack);
            return clip;
        }
    }
}

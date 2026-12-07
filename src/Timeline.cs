using System.Collections.Generic;
using System.Linq;

namespace UnityModelTool
{
    /// <summary>
    /// Timeline (.playable) support. Display prefabs (lobby heroes, showcases) often have Animators with no
    /// controller and a PlayableDirector whose tracks play clips on them. The director's m_SceneBindings name the
    /// Animator for each track, so these clips belong to that Animator without any guessing.
    /// </summary>
    public partial class UnityReader
    {
        /// <summary>
        /// The animation clips one track of a Timeline asset plays: its timeline clips' AnimationPlayableAssets,
        /// its recorded ("infinite") clip, and those of its sub-tracks. Muted tracks play nothing.
        /// </summary>
        List<ClipRef> TimelineTrackClips(string playableGuid, long trackId)
        {
            var list = new List<ClipRef>();
            string file = _index.PathOf(playableGuid);
            if (file == null) return list;
            Dictionary<long, UDoc> byId;
            try { byId = Docs(file).GroupBy(d => d.FileId).ToDictionary(g => g.Key, g => g.First()); }
            catch (System.Exception e) { Warn($"timeline {System.IO.Path.GetFileName(file)}: {e.Message}"); return list; }

            void Track(long id, int depth)
            {
                if (depth > 8 || !byId.TryGetValue(id, out var t)) return;
                var body = t.Body;
                if (body["m_Muted"].Str == "1") return;
                foreach (var c in body["m_Clips"].Items)
                    if (byId.TryGetValue(c["m_Asset"].FileId, out var asset)) AddClip(asset.Body["m_Clip"], list);
                AddClip(body["m_InfiniteClip"], list);
                foreach (var ch in body["m_Children"].Items) Track(ch.FileId, depth + 1);
            }
            Track(trackId, 0);
            return list;
        }
    }
}

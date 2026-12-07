using System;
using System.Collections.Generic;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Threading;

namespace UnityModelTool
{
    /// <summary>The two batch jobs: Unity folder → FBX files, and FBX files → Unity assets.</summary>
    public static class Jobs
    {
        /// <summary>
        /// Exports every model prefab under <paramref name="from"/> (a folder or one .prefab inside the Unity folder
        /// <paramref name="unityRoot"/>) to <paramref name="outDir"/>, keeping the folder structure relative to
        /// unityRoot. Each prefab becomes one .fbx with its meshes, skeleton, materials and all its animations; textures
        /// go to a "textures" folder beside it (colour + alpha merged into one PNG).
        /// </summary>
        public static string ExportToFbx(GuidIndex index, string from, string outDir, Action<int, int, string> progress, Action<string> log, CancellationToken cancel)
        {
            string root = index.Root;
            var prefabs = File.Exists(from) ? new List<string> { Path.GetFullPath(from) }
                        : Directory.EnumerateFiles(from, "*.prefab", SearchOption.AllDirectories).OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToList();
            int done = 0, skipped = 0, failed = 0, i = 0;
            // folders run in parallel (each with its own reader and caches: prefabs of one folder share meshes,
            // clips and textures); inside a folder the prefabs go one by one
            var groups = prefabs.GroupBy(p => Path.GetDirectoryName(p), StringComparer.OrdinalIgnoreCase).ToList();
            var options = new System.Threading.Tasks.ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount - 1) };
            // big scenes (showcases with several heroes and all their clips) can run out of memory while other folders
            // are loaded too: those are redone one at a time at the end
            var retry = new System.Collections.Concurrent.ConcurrentBag<string>();

            void Export(UnityReader reader, string prefab, Dictionary<string, string> texDone, bool last)
            {
                string dir = Path.Combine(outDir, Relative(root, Path.GetDirectoryName(prefab)));
                try
                {
                    reader.Warnings.Clear();
                    var sw = System.Diagnostics.Stopwatch.StartNew();
                    var scene = reader.ReadPrefab(prefab);
                    long readMs = sw.ElapsedMilliseconds;
                    if (!last && reader.Warnings.Any(w => w.Contains(nameof(OutOfMemoryException)))) { retry.Add(prefab); return; }
                    foreach (string w in reader.Warnings) log?.Invoke("  warning: " + w);
                    if (scene.Meshes.Count == 0) { Interlocked.Increment(ref skipped); return; }
                    Directory.CreateDirectory(dir);
                    string fbx = Path.Combine(dir, scene.Name + ".fbx");
                    FbxExporter.Write(scene, fbx, m => TextureFor(scene.Materials[m], dir, texDone, log));
                    Interlocked.Increment(ref done);
                    log?.Invoke($"{Relative(root, prefab)} -> {Relative(outDir, fbx)}  ({scene.Meshes.Count} mesh, {scene.Clips.Count} animations; read {readMs} ms, write {sw.ElapsedMilliseconds - readMs} ms)");
                }
                catch (OutOfMemoryException) when (!last) { retry.Add(prefab); }
                catch (Exception e)
                {
                    Interlocked.Increment(ref failed);
                    log?.Invoke($"FAILED {Relative(root, prefab)}: {e.Message}");
                }
            }

            System.Threading.Tasks.Parallel.ForEach(groups, options, (group, state) =>
            {
                var reader = new UnityReader(index);
                var texDone = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (string prefab in group)
                {
                    if (cancel.IsCancellationRequested) { state.Stop(); return; }
                    progress?.Invoke(Interlocked.Increment(ref i), prefabs.Count, prefab);
                    Export(reader, prefab, texDone, false);
                }
            });
            foreach (string prefab in retry.OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
            {
                if (cancel.IsCancellationRequested) break;
                GC.Collect();
                log?.Invoke($"retrying {Relative(root, prefab)} alone (it ran out of memory in parallel)");
                Export(new UnityReader(index), prefab, new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase), true);
            }
            return $"{done} models exported, {skipped} prefabs without a mesh skipped, {failed} failed. Output: {outDir}";
        }

        /// <summary>Writes a material's texture (alpha merged in) as textures/NAME.png beside the FBX; returns the relative path.</summary>
        static string TextureFor(MaterialData m, string dir, Dictionary<string, string> done, Action<string> log)
        {
            if (m.Texture == null && m.AlphaTexture == null) return null;
            string key = (m.Texture ?? "") + "|" + (m.AlphaTexture ?? "");
            if (done.TryGetValue(key, out string rel)) return rel;
            try
            {
                string name = Path.GetFileNameWithoutExtension(m.Texture ?? m.AlphaTexture);
                rel = "textures/" + name + ".png";
                string target = Path.Combine(dir, "textures", name + ".png");
                Directory.CreateDirectory(Path.GetDirectoryName(target));
                if (m.AlphaTexture == null && m.Texture != null && Path.GetExtension(m.Texture).Equals(".png", StringComparison.OrdinalIgnoreCase))
                    File.Copy(m.Texture, target, true);
                else
                    using (var b = Images.Merge(m.Texture, m.AlphaTexture)) b.Save(target, ImageFormat.Png);
            }
            catch (Exception e)
            {
                log?.Invoke($"  warning: texture {m.Texture}: {e.Message}");
                rel = null;
            }
            done[key] = rel;
            return rel;
        }

        /// <summary>Converts FBX files into Unity assets: OUT/NAME/NAME.prefab + Meshes, Animations, Materials, Textures.</summary>
        public static string ImportFbx(IList<string> fbxFiles, string outDir, string templateMaterial, Action<int, int, string> progress, Action<string> log, CancellationToken cancel)
        {
            int done = 0, failed = 0, i = 0;
            foreach (string fbx in fbxFiles)
            {
                if (cancel.IsCancellationRequested) break;
                progress?.Invoke(++i, fbxFiles.Count, fbx);
                try
                {
                    var scene = FbxImporter.Read(fbx);
                    string dir = Path.Combine(outDir, SafeName(scene.Name));
                    var w = new UnityWriter(scene, dir, templateMaterial);
                    string prefab = w.Write();
                    done++;
                    log?.Invoke($"{Path.GetFileName(fbx)} -> {prefab}  ({scene.Meshes.Count} mesh, {scene.Clips.Count} animations, {w.Written.Count} files)");
                }
                catch (Exception e)
                {
                    failed++;
                    log?.Invoke($"FAILED {Path.GetFileName(fbx)}: {e.Message}");
                }
            }
            return $"{done} FBX files converted, {failed} failed. Output: {outDir}";
        }

        static string SafeName(string name)
        {
            foreach (char c in Path.GetInvalidFileNameChars()) name = name.Replace(c, '_');
            return name;
        }

        public static string Relative(string root, string path)
        {
            root = Path.GetFullPath(root).TrimEnd('\\', '/') + Path.DirectorySeparatorChar;
            path = Path.GetFullPath(path);
            if (path.Equals(root.TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase)) return "";
            return path.StartsWith(root, StringComparison.OrdinalIgnoreCase) ? path.Substring(root.Length) : Path.GetFileName(path);
        }
    }
}

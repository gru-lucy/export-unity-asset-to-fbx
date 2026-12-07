using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace UnityModelTool
{
    /// <summary>
    /// Entry point. With no arguments (or a folder/FBX path) it opens the window. Command line, for scripts:
    ///   UnityModelTool.exe --export &lt;unity folder&gt; &lt;output folder&gt; [prefab or sub-folder]
    ///   UnityModelTool.exe --import &lt;output folder&gt; &lt;file.fbx&gt;... [--template &lt;material.mat&gt;]
    ///   UnityModelTool.exe --replace &lt;game prefab&gt; &lt;new model.fbx&gt; [--root &lt;unity folder&gt;]
    ///   UnityModelTool.exe --render &lt;model.prefab|model.fbx&gt; &lt;out.png&gt; [--root &lt;unity folder&gt;] [--clip N] [--time S] [--yaw D]
    /// Messages go to the console the tool was started from and to &lt;output&gt;\unity-model-tool.log.
    /// </summary>
    public static class App
    {
        [DllImport("kernel32.dll")] static extern bool AttachConsole(int pid);

        [STAThread]
        public static int Main(string[] args)
        {
            if (args.Length > 0 && args[0].StartsWith("--"))
            {
                AttachConsole(-1);
                try { return RunCommand(args); }
                catch (Exception e) { Console.Error.WriteLine("ERROR: " + e); return 1; }
            }
            var app = new Application { ShutdownMode = ShutdownMode.OnMainWindowClose };
            app.DispatcherUnhandledException += (s, e) =>
            {
                MessageBox.Show(e.Exception.ToString(), "Unity Model Tool - error");
                e.Handled = true;
            };
            var w = new MainWindow(args.Length > 0 ? args[0] : null);
            return app.Run(w);
        }

        static string Opt(string[] args, string name)
        {
            int i = Array.IndexOf(args, name);
            return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
        }

        static int RunCommand(string[] args)
        {
            switch (args[0])
            {
                case "--export":
                    {
                        string root = args[1], outDir = args[2];
                        string from = args.Length > 3 && !args[3].StartsWith("--") ? Path.GetFullPath(args[3]) : root;
                        Directory.CreateDirectory(outDir);
                        using (var log = new StreamWriter(Path.Combine(outDir, "unity-model-tool.log"), false))
                        {
                            Action<string> write = s => { lock (log) { Console.WriteLine(s); log.WriteLine(s); } };
                            var index = new GuidIndex(root);
                            write($"indexed {index.Count} assets in {index.Root}");
                            string summary = Jobs.ExportToFbx(index, from, outDir, null, write, CancellationToken.None);
                            write(summary);
                        }
                        return 0;
                    }
                case "--import":
                    {
                        string outDir = args[1];
                        string template = Opt(args, "--template");
                        var files = new List<string>();
                        for (int i = 2; i < args.Length; i++)
                        {
                            if (args[i] == "--template") { i++; continue; }
                            files.Add(args[i]);
                        }
                        Directory.CreateDirectory(outDir);
                        using (var log = new StreamWriter(Path.Combine(outDir, "unity-model-tool.log"), false))
                        {
                            Action<string> write = s => { lock (log) { Console.WriteLine(s); log.WriteLine(s); } };
                            write(Jobs.ImportFbx(files, outDir, template, null, write, CancellationToken.None));
                        }
                        return 0;
                    }
                case "--replace":
                    {
                        // --replace <game prefab> <new model.fbx> [--root <unity folder>]
                        string prefab = Path.GetFullPath(args[1]), fbx = Path.GetFullPath(args[2]);
                        string root = Opt(args, "--root") ?? ModelReplacer.AssetsRootOf(prefab)
                                      ?? throw new Exception("the prefab is not inside an Assets folder: give --root <unity folder>");
                        var index = new GuidIndex(root);
                        Console.WriteLine(ModelReplacer.Replace(index, prefab, fbx, Console.WriteLine));
                        return 0;
                    }
                case "--render":
                    return Render(args[1], args[2], Opt(args, "--root"), Opt(args, "--clip"), Opt(args, "--time"), Opt(args, "--yaw"), Opt(args, "--only"), Opt(args, "--add"));
                case "--dump":
                    {
                        // prints a prefab / scene / model hierarchy as the tool reads it: --dump <file> [--root <unity folder>]
                        string file = args[1], root = Opt(args, "--root");
                        var reader = new UnityReader(new GuidIndex(root ?? Path.GetDirectoryName(file)));
                        var s = file.EndsWith(".fbx", StringComparison.OrdinalIgnoreCase) ? reader.ReadModelFile(file) : reader.ReadPrefab(file);
                        foreach (var w in reader.Warnings) Console.WriteLine("warning: " + w);
                        var world = s.WorldMatrices();
                        void Print(int i, string indent)
                        {
                            var n = s.Nodes[i];
                            var p = world[i].MultiplyPoint(V3.Zero);
                            string mesh = n.Mesh >= 0 ? $"  mesh {s.Meshes[n.Mesh].Name} ({s.Meshes[n.Mesh].Positions.Length} v{(n.Bones != null ? $", {n.Bones.Count(b => b >= 0)}/{n.Bones.Length} bones" : "")}) mats [{string.Join(", ", n.Materials.Select(m => m >= 0 ? s.Materials[m].Name : "-"))}]" : "";
                            Console.WriteLine($"{indent}{n.Name}{(n.Active ? "" : " (inactive)")} @({p.X:0.##}, {p.Y:0.##}, {p.Z:0.##}){mesh}");
                            foreach (int c in n.Children) Print(c, indent + "  ");
                        }
                        for (int i = 0; i < s.Nodes.Count; i++) if (s.Nodes[i].Parent < 0) Print(i, "");
                        Console.WriteLine($"clips: {string.Join(", ", s.Clips.Select(c => $"{c.Name} {c.Length:0.##}s/{c.Tracks.Count} tracks"))}");
                        return 0;
                    }
                case "--humancheck":
                    // checks the humanoid formulas against an Avatar asset's own T-pose and body data
                    foreach (string f in args.Skip(1))
                    {
                        var doc = UnityYaml.LoadFile(f).First(d => d.Type == "Avatar");
                        Console.WriteLine(HumanAvatar.Load(doc.Body).Check());
                    }
                    return 0;
                default:
                    Console.Error.WriteLine("unknown command " + args[0]);
                    return 2;
            }
        }

        /// <summary>Renders a model with the viewer into a PNG (for checking results without the window).</summary>
        static int Render(string model, string png, string root, string clipArg, string timeArg, string yawArg, string only = null, string add = null)
        {
            Scene scene;
            bool fbx = model.EndsWith(".fbx", StringComparison.OrdinalIgnoreCase);
            if (fbx && root == null) scene = FbxImporter.Read(model);
            else
            {
                var reader = new UnityReader(new GuidIndex(root ?? Path.GetDirectoryName(model)));
                scene = fbx ? reader.ReadModelFile(model) : reader.ReadPrefab(model);
                if (add != null) Console.WriteLine($"added {reader.AddAnimations(scene, add)} clips from {Path.GetFileName(add)}");
                foreach (var w in reader.Warnings) Console.WriteLine("warning: " + w);
            }
            if (only != null)
            {
                // --only NODE: draw just that node's subtree (scenes are big)
                int keep = scene.Nodes.FindIndex(n => n.Name == only);
                if (keep < 0) throw new Exception("no node named " + only);
                for (int i = 0; i < scene.Nodes.Count; i++)
                {
                    int a = i;
                    while (a >= 0 && a != keep) a = scene.Nodes[a].Parent;
                    if (a < 0) scene.Nodes[i].Mesh = -1;
                }
            }
            Console.WriteLine($"{scene.Name}: {scene.Nodes.Count} nodes, {scene.Meshes.Count} meshes, {scene.Materials.Count} materials, clips: {string.Join(", ", scene.Clips.Select(c => c.Name + " " + c.Length.ToString("0.00") + "s"))}");
            var tex = Viewer.LoadTextures(scene, w => Console.WriteLine("warning: " + w));
            var viewer = new Viewer();
            viewer.Load(scene, tex);
            if (yawArg != null) viewer.SetAngles(double.Parse(yawArg, System.Globalization.CultureInfo.InvariantCulture), 15);
            if (clipArg != null)
            {
                var clip = scene.Clips.FirstOrDefault(c => c.Name == clipArg) ?? (int.TryParse(clipArg, out int ci) && ci < scene.Clips.Count ? scene.Clips[ci] : null);
                viewer.SetClip(clip);
                viewer.Seek(timeArg != null ? double.Parse(timeArg, System.Globalization.CultureInfo.InvariantCulture) : 0);
            }
            viewer.ShowSkeleton = false;
            viewer.Measure(new Size(900, 700));
            viewer.Arrange(new Rect(0, 0, 900, 700));
            viewer.UpdateLayout();
            viewer.Frame();
            viewer.UpdateLayout();
            var rtb = new RenderTargetBitmap(900, 700, 96, 96, PixelFormats.Pbgra32);
            rtb.Render(viewer);
            var enc = new PngBitmapEncoder();
            enc.Frames.Add(BitmapFrame.Create(rtb));
            using (var fs = File.Create(png)) enc.Save(fs);
            Console.WriteLine("wrote " + png);
            return 0;
        }
    }
}

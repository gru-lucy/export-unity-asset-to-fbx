using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using WinForms = System.Windows.Forms;

namespace UnityModelTool
{
    /// <summary>
    /// The app window: a folder tree on the left (prefabs and FBX files), the 3D viewer with animation controls in the
    /// middle, the actions on top and a log at the bottom.
    /// </summary>
    public class MainWindow : Window
    {
        readonly TreeView _tree = new TreeView();
        readonly TextBox _filter = new TextBox();
        readonly Viewer _viewer = new Viewer();
        readonly ComboBox _clips = new ComboBox { MinWidth = 180 };
        readonly Button _play = new Button { Content = "▶ Play", MinWidth = 70 };
        readonly Button _addAnims = new Button { Content = "Add animations…", Margin = new Thickness(4, 0, 4, 0), Padding = new Thickness(6, 0, 6, 0),
            ToolTip = "Play a .controller, .anim or FBX's clips on this model (for prefabs whose controller is set from code)" };
        string _modelPath;
        readonly Slider _timeline = new Slider { Minimum = 0, Maximum = 1, MinWidth = 200 };
        readonly TextBlock _timeLabel = new TextBlock { VerticalAlignment = VerticalAlignment.Center, MinWidth = 90, Margin = new Thickness(6, 0, 6, 0) };
        readonly ComboBox _speed = new ComboBox { Width = 64 };
        readonly CheckBox _bones = new CheckBox { Content = "Bones", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0) };
        readonly TextBlock _info = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(4) };
        readonly TextBox _log = new TextBox { IsReadOnly = true, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, FontFamily = new FontFamily("Consolas"), FontSize = 11 };
        readonly ProgressBar _progress = new ProgressBar { Width = 220, Height = 14, Visibility = Visibility.Collapsed };
        readonly TextBlock _status = new TextBlock { Margin = new Thickness(6, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center };
        readonly Button _cancel = new Button { Content = "Cancel", Visibility = Visibility.Collapsed, Margin = new Thickness(4, 0, 0, 0) };
        readonly List<Button> _actions = new List<Button>();

        string _root;
        GuidIndex _index;
        List<string> _files = new List<string>();
        CancellationTokenSource _cts;
        bool _seeking;
        int _loadId;

        public MainWindow(string startFolder)
        {
            Title = "Unity Model Tool";
            Width = 1360; Height = 860;
            WindowStartupLocation = WindowStartupLocation.CenterScreen;

            // ---- toolbar
            var bar = new WrapPanel { Margin = new Thickness(4) };
            Button Act(string text, string tip, RoutedEventHandler click, bool needsFolder = false)
            {
                var b = new Button { Content = text, Padding = new Thickness(10, 4, 10, 4), Margin = new Thickness(2), ToolTip = tip };
                b.Click += click;
                bar.Children.Add(b);
                if (needsFolder) _actions.Add(b);
                return b;
            }
            Act("Open Unity folder…", "A Unity project, its Assets folder, or any folder of .prefab/.asset/.anim/.png files with their .meta files", (s, e) => PickFolder());
            Act("Open FBX…", "View an FBX file", (s, e) => OpenFbx());
            bar.Children.Add(new Separator { Width = 12, Visibility = Visibility.Hidden });
            Act("Export ALL to FBX…", "Every model prefab in the opened folder → .fbx files in the same folder structure", (s, e) => ExportFbx(_root), true);
            Act("Export selected to FBX…", "The selected prefab or folder → .fbx", (s, e) => ExportFbx(SelectedPath()), true);
            bar.Children.Add(new Separator { Width = 12, Visibility = Visibility.Hidden });
            Act("FBX → Unity assets…", "Convert FBX files into Unity .prefab, mesh .asset, .anim, .mat, .png (+ .meta)", (s, e) => ImportFbx());
            Act("Replace model in game…", "Put a new FBX's mesh, skeleton and animations into the selected game prefab, in place: " +
                "its gameplay parts, controller logic and links stay; takes replace the states of the same name", (s, e) => ReplaceModel(), true);
            foreach (var b in _actions) b.IsEnabled = false;

            // ---- left: filter + tree + info
            var left = new DockPanel { Margin = new Thickness(4) };
            var filterRow = new DockPanel();
            filterRow.Children.Add(new TextBlock { Text = "Filter: ", VerticalAlignment = VerticalAlignment.Center });
            filterRow.Children.Add(_filter);
            DockPanel.SetDock(filterRow, Dock.Top);
            left.Children.Add(filterRow);
            var infoBox = new GroupBox { Header = "Model", Content = new ScrollViewer { Content = _info, MaxHeight = 220, VerticalScrollBarVisibility = ScrollBarVisibility.Auto } };
            DockPanel.SetDock(infoBox, Dock.Bottom);
            left.Children.Add(infoBox);
            left.Children.Add(_tree);
            _filter.TextChanged += (s, e) => BuildTree();
            // models open on double-click (or Enter); single clicks only select, so browsing the tree stays fast
            _tree.MouseDoubleClick += (s, e) =>
            {
                if (ItemUnderMouse(e.OriginalSource as DependencyObject) is TreeViewItem t && t.Tag is string p && File.Exists(p))
                {
                    e.Handled = true;
                    LoadModel(p);
                }
            };
            _tree.KeyDown += (s, e) =>
            {
                if (e.Key == System.Windows.Input.Key.Enter && _tree.SelectedItem is TreeViewItem t && t.Tag is string p && File.Exists(p))
                {
                    e.Handled = true;
                    LoadModel(p);
                }
            };

            // ---- center: viewer + controls
            var center = new DockPanel();
            var controls = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(4) };
            controls.Children.Add(new TextBlock { Text = "Animation: ", VerticalAlignment = VerticalAlignment.Center });
            controls.Children.Add(_clips);
            controls.Children.Add(_play);
            controls.Children.Add(_timeline);
            controls.Children.Add(_timeLabel);
            controls.Children.Add(new TextBlock { Text = "Speed ", VerticalAlignment = VerticalAlignment.Center });
            controls.Children.Add(_speed);
            controls.Children.Add(_bones);
            controls.Children.Insert(controls.Children.IndexOf(_play), _addAnims);
            _addAnims.Click += (s, e) => AddAnimations();
            controls.Children.Add(new TextBlock { Text = "   drag: orbit · right-drag: pan · wheel: zoom · double-click: frame", Foreground = Brushes.Gray, VerticalAlignment = VerticalAlignment.Center });
            foreach (var sp in new[] { "0.25", "0.5", "1", "2" }) _speed.Items.Add(sp);
            _speed.SelectedItem = "1";
            _speed.SelectionChanged += (s, e) => _viewer.Speed = double.Parse((string)_speed.SelectedItem, System.Globalization.CultureInfo.InvariantCulture);
            _clips.SelectionChanged += (s, e) => SelectClip();
            _play.Click += (s, e) => { _viewer.Play(!_viewer.Playing); UpdatePlayButton(); };
            _timeline.ValueChanged += (s, e) => { if (!_seeking) _viewer.Seek(_timeline.Value); UpdateTimeLabel(); };
            _bones.Checked += (s, e) => { _viewer.ShowSkeleton = true; _viewer.Pose(); };
            _bones.Unchecked += (s, e) => { _viewer.ShowSkeleton = false; _viewer.Pose(); };
            _viewer.TimeChanged += () => { _seeking = true; _timeline.Value = _viewer.Time; _seeking = false; UpdateTimeLabel(); };
            DockPanel.SetDock(controls, Dock.Bottom);
            center.Children.Add(controls);
            var viewArea = new Grid();
            viewArea.Children.Add(_viewer);
            viewArea.Children.Add(BuildLoadingOverlay());
            center.Children.Add(viewArea);

            // ---- layout
            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(330) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(150) });
            Grid.SetColumn(left, 0);
            var split = new GridSplitter { Width = 5, HorizontalAlignment = HorizontalAlignment.Stretch, Background = Brushes.Gainsboro };
            Grid.SetColumn(split, 1);
            Grid.SetColumn(center, 2);
            var hsplit = new GridSplitter { Height = 5, HorizontalAlignment = HorizontalAlignment.Stretch, Background = Brushes.Gainsboro };
            Grid.SetRow(hsplit, 1); Grid.SetColumnSpan(hsplit, 3);
            Grid.SetRow(_log, 2); Grid.SetColumnSpan(_log, 3);
            grid.Children.Add(left); grid.Children.Add(split); grid.Children.Add(center); grid.Children.Add(hsplit); grid.Children.Add(_log);

            var statusBar = new DockPanel { Margin = new Thickness(4, 2, 4, 2) };
            var right = new StackPanel { Orientation = Orientation.Horizontal };
            right.Children.Add(_progress);
            right.Children.Add(_cancel);
            DockPanel.SetDock(right, Dock.Right);
            statusBar.Children.Add(right);
            statusBar.Children.Add(_status);
            _cancel.Click += (s, e) => _cts?.Cancel();

            var root = new DockPanel();
            DockPanel.SetDock(bar, Dock.Top);
            DockPanel.SetDock(statusBar, Dock.Bottom);
            root.Children.Add(bar);
            root.Children.Add(statusBar);
            root.Children.Add(grid);
            Content = root;

            Status("Open a Unity folder (prefabs + .meta files) or an FBX file.");
            if (startFolder != null)
            {
                if (Directory.Exists(startFolder)) Loaded += (s, e) => OpenFolder(startFolder);
                else if (File.Exists(startFolder)) Loaded += (s, e) => LoadModel(startFolder);
            }
        }

        // ---------------------------------------------------------------- folder + tree

        void PickFolder()
        {
            using (var d = new WinForms.FolderBrowserDialog { Description = "Choose a Unity folder (Assets, or any folder with .prefab and .meta files)", ShowNewFolderButton = false })
            {
                if (_root != null) d.SelectedPath = _root;
                if (d.ShowDialog() == WinForms.DialogResult.OK) OpenFolder(d.SelectedPath);
            }
        }

        async void OpenFolder(string folder)
        {
            _root = Path.GetFullPath(folder);
            Status("Indexing " + _root + " …");
            Busy(true);
            try
            {
                var result = await Task.Run(() =>
                {
                    var index = new GuidIndex(_root);
                    var files = Directory.EnumerateFiles(_root, "*.*", SearchOption.AllDirectories)
                        .Where(f => f.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".fbx", StringComparison.OrdinalIgnoreCase)
                                 || f.EndsWith(".unity", StringComparison.OrdinalIgnoreCase))
                        .OrderBy(f => f, StringComparer.OrdinalIgnoreCase).ToList();
                    return (index, files);
                });
                _index = result.index;
                _files = result.files;
                UnityReader.ClearModels();
                BuildTree();
                foreach (var b in _actions) b.IsEnabled = true;
                Status($"{_root}: {_files.Count} prefabs/models/scenes, {_index.Count} assets indexed.");
                Log($"Opened {_root} ({_files.Count} prefabs, FBX models and scenes, {_index.Count} .meta files)");
            }
            catch (Exception e) { Status("Failed: " + e.Message); Log("FAILED opening folder: " + e); }
            finally { Busy(false); }
        }

        void BuildTree()
        {
            _tree.Items.Clear();
            if (_root == null) return;
            string f = _filter.Text.Trim();
            var files = f.Length == 0 ? _files : _files.Where(x => Path.GetFileName(x).IndexOf(f, StringComparison.OrdinalIgnoreCase) >= 0).ToList();
            var rootItem = new TreeViewItem { Header = Path.GetFileName(_root), Tag = _root, IsExpanded = true };
            var folders = new Dictionary<string, TreeViewItem>(StringComparer.OrdinalIgnoreCase) { [""] = rootItem };
            TreeViewItem FolderItem(string rel)
            {
                if (folders.TryGetValue(rel, out var it)) return it;
                string parent = Path.GetDirectoryName(rel) ?? "";
                var p = FolderItem(parent);
                it = new TreeViewItem { Header = "📁 " + Path.GetFileName(rel), Tag = Path.Combine(_root, rel), IsExpanded = f.Length > 0 };
                p.Items.Add(it);
                folders[rel] = it;
                return it;
            }
            foreach (string file in files)
            {
                string rel = Jobs.Relative(_root, Path.GetDirectoryName(file));
                var parent = FolderItem(rel);
                string icon = file.EndsWith(".fbx", StringComparison.OrdinalIgnoreCase) ? "🧊 "
                            : file.EndsWith(".unity", StringComparison.OrdinalIgnoreCase) ? "🌄 " : "▫ ";
                parent.Items.Add(new TreeViewItem { Header = icon + Path.GetFileName(file), Tag = file });
            }
            _tree.Items.Add(rootItem);
        }

        /// <summary>The tree item a double-click landed on (null when it hit a folder's expander or empty space).</summary>
        static TreeViewItem ItemUnderMouse(DependencyObject d)
        {
            while (d != null && !(d is TreeViewItem))
                d = d is Visual || d is System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d);
            return d as TreeViewItem;
        }

        // ---------------------------------------------------------------- loading overlay

        Border _loading;
        TextBlock _loadingText;

        /// <summary>A dimmed panel with a spinning ring and the file name, shown over the viewer while a model loads.</summary>
        UIElement BuildLoadingOverlay()
        {
            var ring = new System.Windows.Shapes.Path
            {
                Width = 48, Height = 48,
                Stroke = new SolidColorBrush(Color.FromRgb(0x4C, 0xA3, 0xFF)),
                StrokeThickness = 5,
                StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round,
                // three quarters of a circle around (24, 24)
                Data = Geometry.Parse("M 24,4 A 20,20 0 1 1 4,24"),
                RenderTransformOrigin = new Point(0.5, 0.5),
                HorizontalAlignment = HorizontalAlignment.Center,
            };
            var rotate = new RotateTransform();
            ring.RenderTransform = rotate;
            rotate.BeginAnimation(RotateTransform.AngleProperty, new System.Windows.Media.Animation.DoubleAnimation(0, 360, TimeSpan.FromSeconds(0.9))
            { RepeatBehavior = System.Windows.Media.Animation.RepeatBehavior.Forever });
            _loadingText = new TextBlock { Foreground = Brushes.White, FontSize = 14, Margin = new Thickness(0, 12, 0, 0), HorizontalAlignment = HorizontalAlignment.Center, TextAlignment = TextAlignment.Center };
            var stack = new StackPanel { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center };
            stack.Children.Add(ring);
            stack.Children.Add(_loadingText);
            _loading = new Border { Background = new SolidColorBrush(Color.FromArgb(0x99, 0x10, 0x12, 0x18)), Child = stack, Visibility = Visibility.Collapsed };
            return _loading;
        }

        void ShowLoading(string name)
        {
            _loadingText.Text = "Loading " + name + " …";
            _loading.Visibility = Visibility.Visible;
        }

        string SelectedPath() => (_tree.SelectedItem as TreeViewItem)?.Tag as string ?? _root;

        // ---------------------------------------------------------------- viewing

        void OpenFbx()
        {
            var d = new Microsoft.Win32.OpenFileDialog { Filter = "FBX files (*.fbx)|*.fbx|All files|*.*" };
            if (d.ShowDialog(this) == true) LoadModel(d.FileName);
        }

        async void LoadModel(string path)
        {
            int id = ++_loadId;
            Status("Loading " + Path.GetFileName(path) + " …");
            ShowLoading(Path.GetFileName(path));
            var warnings = new List<string>();
            try
            {
                var (scene, textures) = await Task.Run(() =>
                {
                    Scene s;
                    bool inFolder = _index != null && path.StartsWith(_root, StringComparison.OrdinalIgnoreCase);
                    bool fbx = path.EndsWith(".fbx", StringComparison.OrdinalIgnoreCase);
                    // an FBX outside the open Unity folder is shown as the file says; inside it, as Unity imports it
                    if (fbx && !inFolder) s = FbxImporter.Read(path);
                    else
                    {
                        if (!inFolder) throw new Exception("open the Unity folder that contains this file first");
                        var r = new UnityReader(_index);
                        s = fbx ? r.ReadModelFile(path) : r.ReadPrefab(path);
                        warnings.AddRange(r.Warnings);
                    }
                    var tex = Viewer.LoadTextures(s, w => { lock (warnings) warnings.Add(w); });
                    return (s, tex);
                });
                if (id != _loadId) return;
                _viewer.Load(scene, textures);
                _modelPath = path;
                foreach (string w in warnings) Log("  warning: " + w);
                FillClips(scene, scene.Clips.Count > 0 ? 1 : 0);
                if (scene.Clips.Count > 0) { _viewer.Play(true); UpdatePlayButton(); }
                ShowInfo(scene, path);
                Status(Path.GetFileName(path) + (scene.HumanoidClips > 0
                    ? $"  ({scene.HumanoidClips} humanoid clips skipped: no humanoid Avatar" + (scene.Clips.Count == 0 ? ", shown in rest pose)" : ")") : ""));
                _loading.Visibility = Visibility.Collapsed;
            }
            catch (Exception e)
            {
                if (id != _loadId) return;
                _loading.Visibility = Visibility.Collapsed;
                _viewer.Load(null, new List<System.Windows.Media.Imaging.BitmapSource>());
                _info.Text = "";
                Status("Can't show " + Path.GetFileName(path) + ": " + e.Message);
                Log($"FAILED {path}: {e.Message}");
            }
        }

        void FillClips(Scene scene, int select)
        {
            _clips.Items.Clear();
            _clips.Items.Add("(rest pose)");
            foreach (var c in scene.Clips) _clips.Items.Add(c.Name);
            _clips.SelectedIndex = Math.Min(select, scene.Clips.Count);
        }

        /// <summary>Loads the clips of a controller / .anim / FBX the user picks onto the model on screen.</summary>
        async void AddAnimations()
        {
            var scene = _viewer.Scene;
            if (scene == null || _index == null) { Status("Open a Unity folder and a model first."); return; }
            var d = new Microsoft.Win32.OpenFileDialog
            {
                Title = "Animations to play on " + scene.Name,
                Filter = "Animations (*.controller, *.overrideController, *.anim, *.fbx)|*.controller;*.overrideController;*.anim;*.fbx|All files|*.*",
                InitialDirectory = _root,
            };
            if (d.ShowDialog(this) != true) return;
            string file = d.FileName;
            _viewer.SetClip(null);   // back to the rest pose: humanoid clips are solved from it
            UpdatePlayButton();
            ShowLoading(Path.GetFileName(file));
            try
            {
                int before = scene.Clips.Count;
                var r = new UnityReader(_index);
                int added = await Task.Run(() => r.AddAnimations(scene, file));
                foreach (string w in r.Warnings) Log("  warning: " + w);
                FillClips(scene, added > 0 ? before + 1 : 0);
                if (added > 0) { _viewer.Play(true); UpdatePlayButton(); }
                ShowInfo(scene, _modelPath);
                Status(added > 0 ? $"{added} animations added from {Path.GetFileName(file)}"
                                 : $"{Path.GetFileName(file)}: none of its clips move this model's bones");
                Log($"Add animations {file} -> {scene.Name}: {added} clips");
            }
            catch (Exception e) { Status("Can't add animations: " + e.Message); Log($"FAILED adding {file}: {e.Message}"); }
            finally { _loading.Visibility = Visibility.Collapsed; }
        }

        void ShowInfo(Scene s, string path)
        {
            int verts = 0, tris = 0, bones = 0;
            foreach (var m in s.Meshes) { verts += m.Positions.Length; tris += m.SubMeshes.Sum(x => x.Length) / 3; }
            var boneSet = new HashSet<int>();
            foreach (var n in s.Nodes) if (n.Bones != null) foreach (int b in n.Bones) if (b >= 0) boneSet.Add(b);
            bones = boneSet.Count;
            var lines = new List<string>
            {
                Path.GetFileName(path),
                $"{s.Nodes.Count} nodes, {bones} bones",
                $"{s.Meshes.Count} meshes: {verts:N0} vertices, {tris:N0} triangles",
                $"{s.Materials.Count} materials",
            };
            foreach (var m in s.Materials) lines.Add("  • " + m.Name + (m.Texture != null ? "  [" + Path.GetFileName(m.Texture) + (m.AlphaTexture != null ? " + " + Path.GetFileName(m.AlphaTexture) : "") + "]" : ""));
            lines.Add($"{s.Clips.Count} animations");
            if (s.HumanoidClips > 0) lines.Add($"  ({s.HumanoidClips} humanoid clips skipped: no humanoid Avatar)");
            foreach (var c in s.Clips) lines.Add($"  • {c.Name}  {c.Length:0.##} s");
            _info.Text = string.Join("\n", lines);
        }

        void SelectClip()
        {
            var scene = _viewer.Scene;
            if (scene == null) return;
            int i = _clips.SelectedIndex - 1;
            var clip = i >= 0 && i < scene.Clips.Count ? scene.Clips[i] : null;
            bool playing = _viewer.Playing;
            _viewer.SetClip(clip);
            _timeline.Maximum = Math.Max(0.001, clip?.Length ?? 0.001);
            _seeking = true; _timeline.Value = 0; _seeking = false;
            _viewer.Play(playing && clip != null);
            UpdatePlayButton();
            UpdateTimeLabel();
        }

        void UpdatePlayButton() => _play.Content = _viewer.Playing ? "❚❚ Pause" : "▶ Play";

        void UpdateTimeLabel()
        {
            var c = _viewer.CurrentClip;
            _timeLabel.Text = c == null ? "" : $"{_viewer.Time:0.00} / {c.Length:0.00} s  (frame {(int)Math.Round(_viewer.Time * c.Fps)})";
        }

        // ---------------------------------------------------------------- jobs

        async void ExportFbx(string from)
        {
            if (_index == null || from == null) return;
            using (var d = new WinForms.FolderBrowserDialog { Description = "Export FBX files to (the folder structure is kept)", ShowNewFolderButton = true })
            {
                if (d.ShowDialog() != WinForms.DialogResult.OK) return;
                string outDir = d.SelectedPath;
                if (IsInside(outDir, _root))
                {
                    MessageBox.Show(this, "Choose an output folder outside the Unity folder.", Title);
                    return;
                }
                await RunJob("Exporting", (p, l, c) => Jobs.ExportToFbx(_index, from, outDir, p, l, c), outDir);
            }
        }

        async void ImportFbx()
        {
            var files = new List<string>();
            string sel = (_tree.SelectedItem as TreeViewItem)?.Tag as string;
            if (sel != null && Directory.Exists(sel) && Directory.EnumerateFiles(sel, "*.fbx", SearchOption.AllDirectories).Any()
                && MessageBox.Show(this, "Convert every FBX in the selected folder?\n" + sel, Title, MessageBoxButton.YesNo) == MessageBoxResult.Yes)
                files.AddRange(Directory.EnumerateFiles(sel, "*.fbx", SearchOption.AllDirectories));
            else
            {
                var d = new Microsoft.Win32.OpenFileDialog { Filter = "FBX files (*.fbx)|*.fbx", Multiselect = true, Title = "FBX files to convert to Unity assets" };
                if (sel != null && sel.EndsWith(".fbx", StringComparison.OrdinalIgnoreCase)) d.FileName = sel;
                if (d.ShowDialog(this) != true) return;
                files.AddRange(d.FileNames);
            }
            string template = null;
            var answer = MessageBox.Show(this,
                "Materials: use a template .mat?\n\nYes: pick an existing material (e.g. the game's own shader); only its textures are replaced.\nNo: Unity's Standard shader.",
                Title, MessageBoxButton.YesNoCancel);
            if (answer == MessageBoxResult.Cancel) return;
            if (answer == MessageBoxResult.Yes)
            {
                var m = new Microsoft.Win32.OpenFileDialog { Filter = "Unity material (*.mat)|*.mat", Title = "Template material" };
                if (m.ShowDialog(this) != true) return;
                template = m.FileName;
            }
            using (var d = new WinForms.FolderBrowserDialog { Description = "Write the Unity assets to (e.g. a folder under your project's Assets)", ShowNewFolderButton = true })
            {
                if (d.ShowDialog() != WinForms.DialogResult.OK) return;
                string outDir = d.SelectedPath;
                await RunJob("Converting", (p, l, c) => Jobs.ImportFbx(files, outDir, template, p, l, c), outDir);
            }
        }

        /// <summary>The selected game prefab gets the mesh, skeleton and animations of an FBX the user picks (ModelReplacer).</summary>
        async void ReplaceModel()
        {
            string prefab = SelectedPath();
            if (_index == null || prefab == null || !prefab.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase))
            {
                MessageBox.Show(this, "Select the game prefab to replace in the list first (for example Bear.prefab).", Title);
                return;
            }
            var d = new Microsoft.Win32.OpenFileDialog { Filter = "FBX files (*.fbx)|*.fbx", Title = "New model for " + Path.GetFileName(prefab) };
            if (d.ShowDialog(this) != true) return;
            string fbx = d.FileName;
            string name = Path.GetFileNameWithoutExtension(prefab);
            if (MessageBox.Show(this,
                    $"Replace the model of {Path.GetFileName(prefab)} with {Path.GetFileName(fbx)}?\n\n" +
                    "• The prefab is changed in place: its gameplay parts (AI, colliders, triggers, icons), its Animator logic and every link to it stay.\n" +
                    "• The mesh and skeleton come from the FBX; ragdoll parts move to bones with the same names.\n" +
                    "• FBX takes replace the animations of the same names (e.g. \"Idle\" or \"" + name + "_Idle\" for " + name + "_Idle).\n" +
                    $"• New files go to {name}_Model\\ beside it; the original prefab is saved once in ModelToolBackup~\\.",
                    Title, MessageBoxButton.OKCancel) != MessageBoxResult.OK) return;
            _cts = null;
            Busy(true);
            Status("Replacing the model of " + Path.GetFileName(prefab) + "…");
            try
            {
                var lines = new List<string>();
                string summary = await Task.Run(() => ModelReplacer.Replace(_index, prefab, fbx, s => { lock (lines) lines.Add(s); }));
                foreach (string l in lines) Log(l);
                // the new files must be known to the GUID index before the prefab can be shown
                var index = await Task.Run(() => new GuidIndex(_root));
                _index = index;
                UnityReader.ClearModels();
                Status(summary);
                LoadModel(prefab);
                MessageBox.Show(this, summary + "\n\n" + string.Join("\n", lines.Take(14)) + (lines.Count > 14 ? "\n…" : ""), Title);
            }
            catch (Exception e) { Log("FAILED replacing: " + e); Status("Can't replace: " + e.Message); MessageBox.Show(this, e.Message, Title); }
            finally { Busy(false); }
        }

        async Task RunJob(string verb, Func<Action<int, int, string>, Action<string>, CancellationToken, string> job, string outDir)
        {
            _cts = new CancellationTokenSource();
            Busy(true);
            Action<int, int, string> progress = (i, n, f) => Dispatcher.BeginInvoke(new Action(() =>
            {
                _progress.Maximum = n;
                _progress.Value = i;
                Status($"{verb} {i}/{n}: {Path.GetFileName(f)}");
            }));
            Action<string> log = s => Dispatcher.BeginInvoke(new Action(() => Log(s)));
            try
            {
                string summary = await Task.Run(() => job(progress, log, _cts.Token));
                Log(summary);
                Status(summary);
                if (MessageBox.Show(this, summary + "\n\nOpen the output folder?", Title, MessageBoxButton.YesNo) == MessageBoxResult.Yes)
                    System.Diagnostics.Process.Start("explorer.exe", "\"" + outDir + "\"");
            }
            catch (Exception e) { Log("FAILED: " + e); Status("Failed: " + e.Message); }
            finally { Busy(false); }
        }

        static bool IsInside(string path, string folder)
        {
            string a = Path.GetFullPath(path).TrimEnd('\\') + "\\", b = Path.GetFullPath(folder).TrimEnd('\\') + "\\";
            return a.StartsWith(b, StringComparison.OrdinalIgnoreCase);
        }

        void Busy(bool on)
        {
            _progress.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
            _cancel.Visibility = on && _cts != null ? Visibility.Visible : Visibility.Collapsed;
            if (!on) _cts = null;
        }

        void Status(string s) => _status.Text = s;

        void Log(string s)
        {
            _log.AppendText(DateTime.Now.ToString("HH:mm:ss ") + s + Environment.NewLine);
            _log.ScrollToEnd();
        }
    }
}

using System;
using System.Collections.Generic;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Media.Media3D;

namespace UnityModelTool
{
    /// <summary>
    /// 3D view of a <see cref="Scene"/>: textured meshes, skinned on the CPU every frame while a clip plays.
    /// Mouse: left drag orbits, right/middle drag pans, wheel zooms, double-click re-frames.
    /// </summary>
    public class Viewer : Border
    {
        readonly Viewport3D _view = new Viewport3D();
        readonly PerspectiveCamera _cam = new PerspectiveCamera { FieldOfView = 40, NearPlaneDistance = 0.01, FarPlaneDistance = 10000 };
        readonly Model3DGroup _models = new Model3DGroup();
        readonly Model3DGroup _skeleton = new Model3DGroup();
        Scene _scene;
        V3[] _restT; Quat[] _restR; V3[] _restS;
        readonly List<Part> _parts = new List<Part>();
        Clip _clip;
        double _time;
        bool _playing;
        DateTime _last;
        public double Speed = 1;
        public bool ShowSkeleton;
        public event Action TimeChanged;

        // camera orbit
        Point3D _target;
        double _yaw = 30, _pitch = 15, _dist = 5;
        Point _mouse;
        bool _orbit, _pan;

        /// <summary>One drawable sub-mesh: static ones move by transform, skinned ones get new positions each frame.</summary>
        sealed class Part
        {
            public int Node;
            public MeshData Mesh;
            public MeshGeometry3D Geometry;
            public GeometryModel3D Model;
            public bool Skinned;
            public int[] Bones;
            public int[] UsedVertices; // vertices this sub-mesh uses, in drawing order
        }

        public Viewer()
        {
            Background = new LinearGradientBrush(Color.FromRgb(58, 62, 70), Color.FromRgb(24, 26, 30), 90);
            ClipToBounds = true;
            _view.Camera = _cam;
            var lights = new Model3DGroup();
            lights.Children.Add(new AmbientLight(Color.FromRgb(105, 105, 110)));
            lights.Children.Add(new DirectionalLight(Color.FromRgb(200, 196, 188), new Vector3D(-0.4, -0.8, -0.5)));
            lights.Children.Add(new DirectionalLight(Color.FromRgb(70, 75, 90), new Vector3D(0.6, 0.3, 0.7)));
            _view.Children.Add(new ModelVisual3D { Content = lights });
            _view.Children.Add(new ModelVisual3D { Content = _models });
            _view.Children.Add(new ModelVisual3D { Content = _skeleton });
            Child = _view;
            Focusable = true;
            MouseDown += (s, e) =>
            {
                Focus();
                _mouse = e.GetPosition(this);
                if (e.ChangedButton == MouseButton.Left && e.ClickCount == 2) { Frame(); return; }
                _orbit = e.ChangedButton == MouseButton.Left;
                _pan = e.ChangedButton == MouseButton.Right || e.ChangedButton == MouseButton.Middle;
                CaptureMouse();
            };
            MouseUp += (s, e) => { _orbit = _pan = false; ReleaseMouseCapture(); };
            MouseMove += (s, e) =>
            {
                var p = e.GetPosition(this);
                double dx = p.X - _mouse.X, dy = p.Y - _mouse.Y;
                _mouse = p;
                if (_orbit) { _yaw -= dx * 0.4; _pitch = Math.Max(-89, Math.Min(89, _pitch + dy * 0.4)); UpdateCamera(); }
                else if (_pan)
                {
                    double k = _dist * 0.0015;
                    Vector3D right = Vector3D.CrossProduct(_cam.LookDirection, _cam.UpDirection);
                    right.Normalize();
                    Vector3D up = Vector3D.CrossProduct(right, _cam.LookDirection);
                    up.Normalize();
                    _target += -right * dx * k + up * dy * k;
                    UpdateCamera();
                }
            };
            MouseWheel += (s, e) => { _dist *= Math.Pow(0.999, e.Delta); UpdateCamera(); };
            CompositionTarget.Rendering += OnFrame;
            UpdateCamera();
        }

        public Scene Scene => _scene;
        public Clip CurrentClip => _clip;
        public double Time => _time;
        public bool Playing => _playing;

        // ---------------------------------------------------------------- load

        /// <summary>Shows a scene. <paramref name="textures"/>: frozen image per material index (or null).</summary>
        public void Load(Scene scene, IList<BitmapSource> textures)
        {
            _models.Children.Clear();
            _skeleton.Children.Clear();
            _parts.Clear();
            _clip = null;
            _time = 0;
            _playing = false;
            _scene = scene;
            if (scene == null) return;
            scene.SaveRest(out _restT, out _restR, out _restS);
            var mats = new Dictionary<int, Material>();
            Material MatFor(int mi)
            {
                if (mats.TryGetValue(mi, out var m)) return m;
                Brush brush;
                var tex = mi >= 0 && mi < textures.Count ? textures[mi] : null;
                if (tex != null)
                {
                    var ib = new ImageBrush(tex) { ViewportUnits = BrushMappingMode.Absolute, Viewport = new Rect(0, 0, 1, 1), TileMode = TileMode.Tile };
                    ib.Freeze();
                    brush = ib;
                }
                else
                {
                    float[] c = mi >= 0 && mi < scene.Materials.Count ? scene.Materials[mi].Color : new float[] { 0.75f, 0.75f, 0.75f, 1 };
                    brush = new SolidColorBrush(Color.FromScRgb(1, c[0], c[1], c[2]));
                    brush.Freeze();
                }
                bool effect = mi >= 0 && mi < scene.Materials.Count && scene.Materials[mi].Effect;
                if (effect)
                {
                    if (tex == null) { brush = brush.Clone(); brush.Opacity = 0.4; brush.Freeze(); }
                    m = new MaterialGroup { Children = { new DiffuseMaterial(brush), new EmissiveMaterial(brush) } };
                }
                else m = new DiffuseMaterial(brush);
                m.Freeze();
                mats[mi] = m;
                return m;
            }

            // see-through effect parts go last: WPF blends against what is already drawn
            bool IsEffect(SceneNode nd) => nd.Materials.Count > 0 && nd.Materials.All(x => x >= 0 && x < scene.Materials.Count && scene.Materials[x].Effect);
            var order = Enumerable.Range(0, scene.Nodes.Count).OrderBy(i => IsEffect(scene.Nodes[i]) ? 1 : 0).ToList();
            foreach (int i in order)
            {
                var n = scene.Nodes[i];
                if (n.Mesh < 0 || !n.Active) continue;
                var mesh = scene.Meshes[n.Mesh];
                bool skinned = mesh.Skinned && n.Bones != null;
                for (int sm = 0; sm < mesh.SubMeshes.Count; sm++)
                {
                    int[] tri = mesh.SubMeshes[sm];
                    if (tri.Length == 0) continue;
                    // compact the vertices this sub-mesh uses
                    var remap = new Dictionary<int, int>();
                    var used = new List<int>();
                    var idx = new Int32Collection(tri.Length);
                    for (int k = 0; k + 2 < tri.Length; k += 3)
                        foreach (int v in new[] { tri[k], tri[k + 2], tri[k + 1] }) // mirrored: reverse winding
                        {
                            if (!remap.TryGetValue(v, out int r)) { r = used.Count; remap[v] = r; used.Add(v); }
                            idx.Add(r);
                        }
                    var geo = new MeshGeometry3D { TriangleIndices = idx };
                    if (mesh.Uv != null)
                    {
                        var uv = new PointCollection(used.Count);
                        foreach (int v in used) uv.Add(new Point(mesh.Uv[v].X, 1 - mesh.Uv[v].Y));
                        geo.TextureCoordinates = uv;
                    }
                    var part = new Part { Node = i, Mesh = mesh, Geometry = geo, Skinned = skinned, Bones = n.Bones, UsedVertices = used.ToArray() };
                    if (!skinned)
                    {
                        var pos = new Point3DCollection(used.Count);
                        foreach (int v in used) { var p = mesh.Positions[v]; pos.Add(new Point3D(-p.X, p.Y, p.Z)); }
                        geo.Positions = pos;
                        if (mesh.Normals != null)
                        {
                            var nr = new Vector3DCollection(used.Count);
                            foreach (int v in used) { var q = mesh.Normals[v]; nr.Add(new Vector3D(-q.X, q.Y, q.Z)); }
                            geo.Normals = nr;
                        }
                    }
                    int mi = n.Materials.Count == 0 ? -1 : n.Materials[Math.Min(sm, n.Materials.Count - 1)];
                    var mat = MatFor(mi);
                    part.Model = new GeometryModel3D(geo, mat) { BackMaterial = mat };
                    _parts.Add(part);
                    _models.Children.Add(part.Model);
                }
            }
            Pose();
            Frame();
        }

        /// <summary>Loads each material's texture (Grim Soul alpha merged in) as a frozen WPF image. Safe on any thread.</summary>
        public static List<BitmapSource> LoadTextures(Scene scene, Action<string> warn)
        {
            var list = new List<BitmapSource>();
            var cache = new Dictionary<string, BitmapSource>(StringComparer.OrdinalIgnoreCase);
            foreach (var m in scene.Materials)
            {
                BitmapSource bs = null;
                string key = (m.Texture ?? "") + "|" + (m.AlphaTexture ?? "") + "|" + m.AlphaCut + "|" + m.Effect;
                if ((m.Texture != null || m.AlphaTexture != null) && !cache.TryGetValue(key, out bs))
                {
                    try
                    {
                        System.Drawing.Bitmap b;
                        // opaque materials: a texture's alpha is a mask for the shader, not transparency
                        if (m.TextureBytes != null)
                        {
                            using (var raw = Images.Load(m.TextureBytes)) b = OpaqueCopy(raw, !m.AlphaCut);
                        }
                        else b = Images.Merge(m.Texture != null && File.Exists(m.Texture) ? m.Texture : null,
                                              m.AlphaTexture != null && File.Exists(m.AlphaTexture) ? m.AlphaTexture : null, !m.AlphaCut);
                        if (m.Effect) b = EffectAlpha(b);
                        using (b)
                        using (var ms = new MemoryStream())
                        {
                            b.Save(ms, ImageFormat.Png);
                            ms.Position = 0;
                            var bi = new BitmapImage();
                            bi.BeginInit();
                            bi.CacheOption = BitmapCacheOption.OnLoad;
                            bi.StreamSource = ms;
                            // big textures cost a lot in WPF's software path: 1024 is plenty for a preview
                            if (b.Width > 1024) bi.DecodePixelWidth = 1024;
                            bi.EndInit();
                            bi.Freeze();
                            bs = bi;
                        }
                    }
                    catch (Exception e) { warn?.Invoke($"texture {m.Texture}: {e.Message}"); }
                    cache[key] = bs;
                }
                list.Add(bs);
            }
            return list;
        }

        /// <summary>
        /// Effect textures without alpha (noise, gradients drawn additively in the game): brightness becomes opacity,
        /// so dark parts vanish and bright parts glow. Textures that have alpha keep it.
        /// </summary>
        static System.Drawing.Bitmap EffectAlpha(System.Drawing.Bitmap src)
        {
            int[] px = Images.Pixels(src, src.Width, src.Height);
            bool hasAlpha = false;
            for (int i = 0; i < px.Length && !hasAlpha; i++) hasAlpha = ((uint)px[i] >> 24) < 250;
            if (hasAlpha) return src;
            for (int i = 0; i < px.Length; i++)
            {
                int r = (px[i] >> 16) & 255, g = (px[i] >> 8) & 255, bl = px[i] & 255;
                int a = Math.Max(r, Math.Max(g, bl)) / 3;
                px[i] = (a << 24) | (px[i] & 0xFFFFFF);
            }
            var o = new System.Drawing.Bitmap(src.Width, src.Height, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            var bd = o.LockBits(new System.Drawing.Rectangle(0, 0, o.Width, o.Height), ImageLockMode.WriteOnly, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            System.Runtime.InteropServices.Marshal.Copy(px, 0, bd.Scan0, px.Length);
            o.UnlockBits(bd);
            src.Dispose();
            return o;
        }

        static System.Drawing.Bitmap OpaqueCopy(System.Drawing.Bitmap src, bool opaque)
        {
            int[] px = Images.Pixels(src, src.Width, src.Height);
            if (opaque) for (int i = 0; i < px.Length; i++) px[i] |= unchecked((int)0xFF000000);
            var o = new System.Drawing.Bitmap(src.Width, src.Height, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            var bd = o.LockBits(new System.Drawing.Rectangle(0, 0, o.Width, o.Height), ImageLockMode.WriteOnly, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            System.Runtime.InteropServices.Marshal.Copy(px, 0, bd.Scan0, px.Length);
            o.UnlockBits(bd);
            return o;
        }

        // ---------------------------------------------------------------- playback

        public void SetClip(Clip clip)
        {
            _clip = clip;
            _time = 0;
            if (_scene != null) _scene.RestorePose(_restT, _restR, _restS);
            Pose();
        }

        public void Play(bool on) { _playing = on && _clip != null; _last = DateTime.Now; }

        public void Seek(double t)
        {
            _time = Math.Max(0, Math.Min(t, _clip?.Length ?? 0));
            Pose();
        }

        void OnFrame(object sender, EventArgs e)
        {
            if (!_playing || _clip == null) return;
            var now = DateTime.Now;
            double dt = (now - _last).TotalSeconds * Speed;
            _last = now;
            _time += dt;
            if (_clip.Length > 0) _time %= _clip.Length; else _time = 0;
            Pose();
            TimeChanged?.Invoke();
        }

        /// <summary>Applies the current clip/time, then moves static parts and re-skins skinned ones.</summary>
        public void Pose()
        {
            if (_scene == null) return;
            if (_clip != null) _scene.Pose(_clip, (float)_time);
            var world = _scene.WorldMatrices();
            var skinCache = new Dictionary<int, (Point3D[] p, Vector3D[] n)>();
            foreach (var part in _parts)
            {
                if (!part.Skinned)
                {
                    part.Model.Transform = new MatrixTransform3D(ToWpf(world[part.Node]));
                    continue;
                }
                if (!skinCache.TryGetValue(part.Node, out var skinned))
                {
                    skinned = Skin(part, world);
                    skinCache[part.Node] = skinned;
                }
                var pos = new Point3DCollection(part.UsedVertices.Length);
                foreach (int v in part.UsedVertices) pos.Add(skinned.p[v]);
                part.Geometry.Positions = pos;
                if (skinned.n != null)
                {
                    var nr = new Vector3DCollection(part.UsedVertices.Length);
                    foreach (int v in part.UsedVertices) nr.Add(skinned.n[v]);
                    part.Geometry.Normals = nr;
                }
            }
            if (ShowSkeleton) DrawSkeleton(world);
            else if (_skeleton.Children.Count > 0) _skeleton.Children.Clear();
        }

        /// <summary>Linear blend skinning: v = sum(w * boneWorld * bindPose * v), output in WPF space.</summary>
        static (Point3D[] p, Vector3D[] n) Skin(Part part, M4[] world)
        {
            var mesh = part.Mesh;
            int bc = Math.Min(part.Bones.Length, mesh.BindPoses.Length);
            var bm = new double[bc][];
            for (int b = 0; b < bc; b++)
            {
                M4 m = part.Bones[b] >= 0 ? world[part.Bones[b]] * mesh.BindPoses[b] : world[part.Node];
                var a = new double[12];
                for (int r = 0; r < 3; r++) for (int c = 0; c < 4; c++) a[r * 4 + c] = m.M[r, c];
                bm[b] = a;
            }
            int n = mesh.Positions.Length;
            var outP = new Point3D[n];
            var outN = mesh.Normals != null ? new Vector3D[n] : null;
            for (int v = 0; v < n; v++)
            {
                double x = 0, y = 0, z = 0, nx = 0, ny = 0, nz = 0;
                var p = mesh.Positions[v];
                var q = mesh.Normals != null ? mesh.Normals[v] : V3.Zero;
                for (int k = 0; k < 4; k++)
                {
                    float w = mesh.BoneWeight[v * 4 + k];
                    if (w <= 0) continue;
                    int b = mesh.BoneIndex[v * 4 + k];
                    if (b < 0 || b >= bc) continue;
                    var a = bm[b];
                    x += w * (a[0] * p.X + a[1] * p.Y + a[2] * p.Z + a[3]);
                    y += w * (a[4] * p.X + a[5] * p.Y + a[6] * p.Z + a[7]);
                    z += w * (a[8] * p.X + a[9] * p.Y + a[10] * p.Z + a[11]);
                    if (outN != null)
                    {
                        nx += w * (a[0] * q.X + a[1] * q.Y + a[2] * q.Z);
                        ny += w * (a[4] * q.X + a[5] * q.Y + a[6] * q.Z);
                        nz += w * (a[8] * q.X + a[9] * q.Y + a[10] * q.Z);
                    }
                }
                outP[v] = new Point3D(-x, y, z);
                if (outN != null) outN[v] = new Vector3D(-nx, ny, nz);
            }
            return (outP, outN);
        }

        void DrawSkeleton(M4[] world)
        {
            _skeleton.Children.Clear();
            var bones = new HashSet<int>();
            foreach (var n in _scene.Nodes) if (n.Bones != null) foreach (int b in n.Bones) if (b >= 0) bones.Add(b);
            if (bones.Count == 0) return;
            var geo = new MeshGeometry3D();
            var pos = new Point3DCollection();
            var idx = new Int32Collection();
            double thick = Math.Max(0.003, _dist * 0.0025);
            foreach (int b in bones)
            {
                int p = _scene.Nodes[b].Parent;
                if (p < 0 || !bones.Contains(p)) continue;
                var a = world[p].MultiplyPoint(V3.Zero);
                var c = world[b].MultiplyPoint(V3.Zero);
                var pa = new Point3D(-a.X, a.Y, a.Z);
                var pc = new Point3D(-c.X, c.Y, c.Z);
                Vector3D d = pc - pa;
                if (d.Length < 1e-6) continue;
                Vector3D side = Vector3D.CrossProduct(d, Math.Abs(d.Y) < 0.9 * d.Length ? new Vector3D(0, 1, 0) : new Vector3D(1, 0, 0));
                side.Normalize();
                side *= thick;
                Vector3D side2 = Vector3D.CrossProduct(d, side);
                side2.Normalize();
                side2 *= thick;
                int s = pos.Count;
                pos.Add(pa + side); pos.Add(pa - side); pos.Add(pa + side2); pos.Add(pa - side2); pos.Add(pc);
                idx.Add(s); idx.Add(s + 2); idx.Add(s + 4); idx.Add(s + 2); idx.Add(s + 1); idx.Add(s + 4);
                idx.Add(s + 1); idx.Add(s + 3); idx.Add(s + 4); idx.Add(s + 3); idx.Add(s); idx.Add(s + 4);
            }
            geo.Positions = pos;
            geo.TriangleIndices = idx;
            var mat = new EmissiveMaterial(new SolidColorBrush(Color.FromRgb(255, 190, 40)));
            var dm = new DiffuseMaterial(new SolidColorBrush(Color.FromRgb(0, 0, 0)));
            var g = new MaterialGroup();
            g.Children.Add(dm);
            g.Children.Add(mat);
            _skeleton.Children.Add(new GeometryModel3D(geo, g) { BackMaterial = g });
        }

        static Matrix3D ToWpf(M4 m)
        {
            m = m.MirrorX;
            // WPF uses row vectors (p * M): the transpose of our column-vector matrix
            return new Matrix3D(m.M[0, 0], m.M[1, 0], m.M[2, 0], m.M[3, 0],
                                m.M[0, 1], m.M[1, 1], m.M[2, 1], m.M[3, 1],
                                m.M[0, 2], m.M[1, 2], m.M[2, 2], m.M[3, 2],
                                m.M[0, 3], m.M[1, 3], m.M[2, 3], m.M[3, 3]);
        }

        // ---------------------------------------------------------------- camera

        /// <summary>Points the camera at the whole model.</summary>
        public void Frame()
        {
            Rect3D b = _models.Bounds;
            if (b.IsEmpty || double.IsNaN(b.X)) { _target = new Point3D(0, 1, 0); _dist = 5; }
            else
            {
                _target = new Point3D(b.X + b.SizeX / 2, b.Y + b.SizeY / 2, b.Z + b.SizeZ / 2);
                double r = Math.Sqrt(b.SizeX * b.SizeX + b.SizeY * b.SizeY + b.SizeZ * b.SizeZ) / 2;
                _dist = Math.Max(0.05, r / Math.Tan(_cam.FieldOfView * Math.PI / 360) * 1.15);
            }
            _cam.NearPlaneDistance = _dist * 0.005;
            _cam.FarPlaneDistance = _dist * 200;
            UpdateCamera();
        }

        public void SetAngles(double yaw, double pitch) { _yaw = yaw; _pitch = pitch; UpdateCamera(); }

        void UpdateCamera()
        {
            double y = _yaw * Math.PI / 180, p = _pitch * Math.PI / 180;
            // Unity's front is +Z; in WPF (X mirrored) the model faces +Z too, so the default view looks from +Z
            var dir = new Vector3D(Math.Sin(y) * Math.Cos(p), Math.Sin(p), Math.Cos(y) * Math.Cos(p));
            _cam.Position = _target + dir * _dist;
            _cam.LookDirection = -dir;
            _cam.UpDirection = new Vector3D(0, 1, 0);
        }
    }
}

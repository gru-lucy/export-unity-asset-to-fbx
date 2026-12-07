using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;

namespace UnityModelTool
{
    /// <summary>
    /// One FBX node: a name, a list of typed properties and child nodes. Property values are bool, short, int, long,
    /// float, double, string, byte[] (raw) or arrays (int[], long[], float[], double[], bool[]).
    /// </summary>
    public class FbxNode
    {
        public string Name;
        public List<object> Props = new List<object>();
        public List<FbxNode> Children = new List<FbxNode>();

        public FbxNode(string name, params object[] props)
        {
            Name = name;
            Props.AddRange(props);
        }

        public FbxNode Add(string name, params object[] props)
        {
            var n = new FbxNode(name, props);
            Children.Add(n);
            return n;
        }

        public FbxNode Add(FbxNode n) { Children.Add(n); return n; }

        public FbxNode Child(string name) => Children.FirstOrDefault(c => c.Name == name);
        public IEnumerable<FbxNode> All(string name) => Children.Where(c => c.Name == name);

        public object P(int i) => i < Props.Count ? Props[i] : null;
        public string S(int i) => P(i) as string ?? Convert.ToString(P(i), CultureInfo.InvariantCulture) ?? "";
        public long L(int i) => ToLong(P(i));
        public double D(int i) => ToDouble(P(i));

        public static long ToLong(object o)
        {
            switch (o)
            {
                case null: return 0;
                case long l: return l;
                case int i: return i;
                case short s: return s;
                case bool b: return b ? 1 : 0;
                case double d: return (long)d;
                case float f: return (long)f;
                case string str: long.TryParse(str, NumberStyles.Integer, CultureInfo.InvariantCulture, out long v); return v;
                default: return 0;
            }
        }

        public static double ToDouble(object o)
        {
            switch (o)
            {
                case null: return 0;
                case double d: return d;
                case float f: return f;
                case long l: return l;
                case int i: return i;
                case short s: return s;
                case bool b: return b ? 1 : 0;
                case string str: double.TryParse(str, NumberStyles.Float, CultureInfo.InvariantCulture, out double v); return v;
                default: return 0;
            }
        }

        /// <summary>The node's first property as an array of doubles (FBX stores arrays as d/f/i/l arrays).</summary>
        public double[] Doubles()
        {
            object o = P(0);
            switch (o)
            {
                case double[] d: return d;
                case float[] f: return f.Select(x => (double)x).ToArray();
                case int[] i: return i.Select(x => (double)x).ToArray();
                case long[] l: return l.Select(x => (double)x).ToArray();
                default: return Props.Select(ToDouble).ToArray(); // ASCII files without "*N {a: ...}"
            }
        }

        public long[] Longs()
        {
            object o = P(0);
            switch (o)
            {
                case long[] l: return l;
                case int[] i: return i.Select(x => (long)x).ToArray();
                case double[] d: return d.Select(x => (long)x).ToArray();
                case float[] f: return f.Select(x => (long)x).ToArray();
                default: return Props.Select(ToLong).ToArray();
            }
        }

        public int[] Ints() => Longs().Select(x => (int)x).ToArray();
    }

    /// <summary>Reads and writes FBX files (binary 7.x; ASCII is read too).</summary>
    public static class FbxIO
    {
        const string Magic = "Kaydara FBX Binary  ";
        // the values Blender writes too: the FBX SDK accepts this FileId/CreationTime pair
        static readonly byte[] FileId = { 0x28, 0xb3, 0x2a, 0xeb, 0xb6, 0x24, 0xcc, 0xc2, 0xbf, 0xc8, 0xb0, 0x2a, 0xa9, 0x2b, 0xfc, 0xf1 };
        public const string CreationTime = "1970-01-01 10:00:00:000";
        static readonly byte[] FootId = { 0xfa, 0xbc, 0xab, 0x09, 0xd0, 0xc8, 0xd4, 0x66, 0xb1, 0x76, 0xfb, 0x83, 0x1c, 0xf7, 0x26, 0x7e };
        static readonly byte[] FootMagic = { 0xf8, 0x5a, 0x8c, 0x6a, 0xde, 0xf5, 0xd9, 0x7e, 0xec, 0xe9, 0x0c, 0xe3, 0x75, 0x8f, 0x29, 0x0b };
        public const int Version = 7400;

        public static byte[] FileIdBytes => (byte[])FileId.Clone();

        // ---------------------------------------------------------------- write (binary 7400)

        public static void WriteBinary(string path, List<FbxNode> top)
        {
            // built in memory: every node patches its end offset afterwards, which would mean thousands of file seeks
            using (var fs = new MemoryStream())
            using (var w = new BinaryWriter(fs))
            {
                w.Write(Encoding.ASCII.GetBytes(Magic));
                w.Write((byte)0); w.Write((byte)0x1A); w.Write((byte)0);
                w.Write((uint)Version);
                foreach (var n in top) WriteNode(w, n);
                w.Write(new byte[13]); // end of top level
                w.Write(FootId);
                w.Write(new byte[4]);
                long ofs = fs.Position;
                int pad = (int)(((ofs + 15) & ~15) - ofs);
                if (pad == 0) pad = 16;
                w.Write(new byte[pad]);
                w.Write((uint)Version);
                w.Write(new byte[120]);
                w.Write(FootMagic);
                w.Flush();
                File.WriteAllBytes(path, fs.ToArray());
            }
        }

        static void WriteNode(BinaryWriter w, FbxNode n)
        {
            var s = w.BaseStream;
            long start = s.Position;
            w.Write(0u); w.Write((uint)n.Props.Count); w.Write(0u);
            byte[] name = Encoding.UTF8.GetBytes(n.Name);
            w.Write((byte)name.Length);
            w.Write(name);
            long propStart = s.Position;
            foreach (object p in n.Props) WriteProp(w, p);
            long propEnd = s.Position;
            if (n.Children.Count > 0 || n.Props.Count == 0)
            {
                foreach (var c in n.Children) WriteNode(w, c);
                w.Write(new byte[13]);
            }
            long end = s.Position;
            s.Position = start;
            w.Write((uint)end);
            s.Position = start + 8;
            w.Write((uint)(propEnd - propStart));
            s.Position = end;
        }

        static void WriteProp(BinaryWriter w, object p)
        {
            switch (p)
            {
                case bool b: w.Write((byte)'C'); w.Write((byte)(b ? 1 : 0)); break;
                case short v: w.Write((byte)'Y'); w.Write(v); break;
                case int v: w.Write((byte)'I'); w.Write(v); break;
                case long v: w.Write((byte)'L'); w.Write(v); break;
                case float v: w.Write((byte)'F'); w.Write(v); break;
                case double v: w.Write((byte)'D'); w.Write(v); break;
                case string v:
                    {
                        byte[] b = Encoding.UTF8.GetBytes(v);
                        w.Write((byte)'S'); w.Write((uint)b.Length); w.Write(b);
                        break;
                    }
                case byte[] v: w.Write((byte)'R'); w.Write((uint)v.Length); w.Write(v); break;
                case int[] a: WriteArray(w, 'i', a.Length, 4, bw => { foreach (int x in a) bw.Write(x); }); break;
                case long[] a: WriteArray(w, 'l', a.Length, 8, bw => { foreach (long x in a) bw.Write(x); }); break;
                case float[] a: WriteArray(w, 'f', a.Length, 4, bw => { foreach (float x in a) bw.Write(x); }); break;
                case double[] a: WriteArray(w, 'd', a.Length, 8, bw => { foreach (double x in a) bw.Write(x); }); break;
                case bool[] a: WriteArray(w, 'b', a.Length, 1, bw => { foreach (bool x in a) bw.Write((byte)(x ? 1 : 0)); }); break;
                default: throw new ArgumentException("unsupported FBX property " + p?.GetType());
            }
        }

        /// <summary>Arrays over 2 KB are zlib-compressed (encoding 1); small ones stay raw (a zlib stream per tiny array is slow).</summary>
        static void WriteArray(BinaryWriter w, char type, int count, int size, Action<BinaryWriter> body)
        {
            byte[] raw;
            using (var ms = new MemoryStream())
            using (var bw = new BinaryWriter(ms))
            {
                body(bw);
                bw.Flush();
                raw = ms.ToArray();
            }
            w.Write((byte)type);
            w.Write((uint)count);
            if (raw.Length > 2048)
            {
                byte[] z = Zlib(raw);
                w.Write(1u); w.Write((uint)z.Length); w.Write(z);
            }
            else
            {
                w.Write(0u); w.Write((uint)raw.Length); w.Write(raw);
            }
        }

        static byte[] Zlib(byte[] raw)
        {
            using (var ms = new MemoryStream())
            {
                ms.WriteByte(0x78); ms.WriteByte(0x9C);
                using (var d = new DeflateStream(ms, CompressionLevel.Fastest, true)) d.Write(raw, 0, raw.Length);
                uint a = 1, b = 0;
                foreach (byte x in raw) { a = (a + x) % 65521; b = (b + a) % 65521; }
                uint adler = (b << 16) | a;
                ms.WriteByte((byte)(adler >> 24)); ms.WriteByte((byte)(adler >> 16)); ms.WriteByte((byte)(adler >> 8)); ms.WriteByte((byte)adler);
                return ms.ToArray();
            }
        }

        // ---------------------------------------------------------------- read

        public static List<FbxNode> Read(string path)
        {
            byte[] data = File.ReadAllBytes(path);
            if (data.Length > 27 && Encoding.ASCII.GetString(data, 0, 20) == Magic) return ReadBinary(data);
            return ReadAscii(Encoding.UTF8.GetString(data));
        }

        static List<FbxNode> ReadBinary(byte[] data)
        {
            int version = BitConverter.ToInt32(data, 23);
            bool wide = version >= 7500;
            var r = new BinaryReader(new MemoryStream(data));
            r.BaseStream.Position = 27;
            var list = new List<FbxNode>();
            while (r.BaseStream.Position < data.Length)
            {
                var n = ReadNode(r, wide);
                if (n == null) break;
                list.Add(n);
            }
            return list;
        }

        static FbxNode ReadNode(BinaryReader r, bool wide)
        {
            long end = wide ? (long)r.ReadUInt64() : r.ReadUInt32();
            long count = wide ? (long)r.ReadUInt64() : r.ReadUInt32();
            if (wide) r.ReadUInt64(); else r.ReadUInt32();
            int nameLen = r.ReadByte();
            if (end == 0) return null;
            var n = new FbxNode(Encoding.UTF8.GetString(r.ReadBytes(nameLen)));
            for (long i = 0; i < count; i++) n.Props.Add(ReadProp(r));
            while (r.BaseStream.Position < end)
            {
                var c = ReadNode(r, wide);
                if (c == null) break;
                n.Children.Add(c);
            }
            r.BaseStream.Position = end;
            return n;
        }

        static object ReadProp(BinaryReader r)
        {
            char t = (char)r.ReadByte();
            switch (t)
            {
                case 'C': return r.ReadByte() != 0;
                case 'Y': return r.ReadInt16();
                case 'I': return r.ReadInt32();
                case 'L': return r.ReadInt64();
                case 'F': return r.ReadSingle();
                case 'D': return r.ReadDouble();
                case 'S': return Encoding.UTF8.GetString(r.ReadBytes((int)r.ReadUInt32()));
                case 'R': return r.ReadBytes((int)r.ReadUInt32());
                case 'i': case 'l': case 'f': case 'd': case 'b':
                    {
                        int len = (int)r.ReadUInt32(), enc = (int)r.ReadUInt32(), clen = (int)r.ReadUInt32();
                        byte[] raw = r.ReadBytes(clen);
                        if (enc == 1)
                        {
                            using (var ms = new MemoryStream(raw, 2, raw.Length - 2))
                            using (var d = new DeflateStream(ms, CompressionMode.Decompress))
                            using (var o = new MemoryStream())
                            {
                                d.CopyTo(o);
                                raw = o.ToArray();
                            }
                        }
                        switch (t)
                        {
                            case 'i': { var a = new int[len]; Buffer.BlockCopy(raw, 0, a, 0, Math.Min(raw.Length, len * 4)); return a; }
                            case 'l': { var a = new long[len]; Buffer.BlockCopy(raw, 0, a, 0, Math.Min(raw.Length, len * 8)); return a; }
                            case 'f': { var a = new float[len]; Buffer.BlockCopy(raw, 0, a, 0, Math.Min(raw.Length, len * 4)); return a; }
                            case 'd': { var a = new double[len]; Buffer.BlockCopy(raw, 0, a, 0, Math.Min(raw.Length, len * 8)); return a; }
                            default: return raw.Take(len).Select(x => x != 0).ToArray();
                        }
                    }
                default: throw new InvalidDataException("bad FBX property type '" + t + "'");
            }
        }

        // ---- ASCII: "Name: prop, prop {" ... "}" ; arrays "Name: *N { a: 1,2,3 }"

        static List<FbxNode> ReadAscii(string text)
        {
            var tokens = Tokenize(text);
            int i = 0;
            var root = new FbxNode("");
            ParseAsciiChildren(tokens, ref i, root);
            return root.Children;
        }

        struct Tok { public char Kind; public string Text; } // N name, S string, V value, { } ,

        static List<Tok> Tokenize(string s)
        {
            var list = new List<Tok>();
            int i = 0;
            while (i < s.Length)
            {
                char c = s[i];
                if (char.IsWhiteSpace(c)) { i++; continue; }
                if (c == ';') { while (i < s.Length && s[i] != '\n') i++; continue; }
                if (c == '{' || c == '}' || c == ',') { list.Add(new Tok { Kind = c }); i++; continue; }
                if (c == '"')
                {
                    int j = s.IndexOf('"', i + 1);
                    if (j < 0) j = s.Length;
                    list.Add(new Tok { Kind = 'S', Text = s.Substring(i + 1, j - i - 1).Replace("&quot;", "\"") });
                    i = j + 1;
                    continue;
                }
                int st = i;
                while (i < s.Length && !char.IsWhiteSpace(s[i]) && s[i] != ',' && s[i] != '{' && s[i] != '}' && s[i] != '"' && s[i] != ':') i++;
                if (i < s.Length && s[i] == ':' )
                {
                    list.Add(new Tok { Kind = 'N', Text = s.Substring(st, i - st) });
                    i++;
                    continue;
                }
                if (i == st) { i++; continue; }
                list.Add(new Tok { Kind = 'V', Text = s.Substring(st, i - st) });
            }
            return list;
        }

        static void ParseAsciiChildren(List<Tok> t, ref int i, FbxNode parent)
        {
            while (i < t.Count)
            {
                if (t[i].Kind == '}') { i++; return; }
                if (t[i].Kind != 'N') { i++; continue; }
                var n = new FbxNode(t[i].Text);
                i++;
                // properties until a new name, '{' or '}'
                while (i < t.Count && (t[i].Kind == 'S' || t[i].Kind == 'V' || t[i].Kind == ','))
                {
                    if (t[i].Kind == 'S') n.Props.Add(t[i].Text);
                    else if (t[i].Kind == 'V')
                    {
                        string v = t[i].Text;
                        if (v.StartsWith("*")) { i++; continue; } // array length marker
                        n.Props.Add(Value(v));
                    }
                    i++;
                    // a name directly after a value on the next line belongs to the next node
                    if (i < t.Count && t[i].Kind == 'N') break;
                }
                if (i < t.Count && t[i].Kind == '{')
                {
                    i++;
                    // array bodies: "a: 1,2,3"
                    if (i < t.Count && t[i].Kind == 'N' && t[i].Text == "a")
                    {
                        i++;
                        var vals = new List<double>();
                        while (i < t.Count && t[i].Kind != '}')
                        {
                            if (t[i].Kind == 'V') vals.Add(double.Parse(t[i].Text, CultureInfo.InvariantCulture));
                            i++;
                        }
                        i++;
                        n.Props.Add(vals.ToArray());
                    }
                    else ParseAsciiChildren(t, ref i, n);
                }
                parent.Children.Add(n);
            }
        }

        static object Value(string v)
        {
            if (long.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out long l)) return l;
            if (double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out double d)) return d;
            return v; // T, Y, N, W ...
        }
    }
}

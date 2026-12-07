using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace UnityModelTool
{
    /// <summary>A parsed YAML value: a scalar (S), a mapping (Map) or a sequence (List).</summary>
    public class YNode
    {
        public string S;
        public Dictionary<string, YNode> Map;
        public List<YNode> List;

        public static readonly YNode Empty = new YNode { S = "" };

        public YNode this[string key] => Map != null && Map.TryGetValue(key, out var v) ? v : Empty;
        public bool Has(string key) => Map != null && Map.ContainsKey(key);
        public IEnumerable<YNode> Items => List ?? (IEnumerable<YNode>)Array.Empty<YNode>();
        public string Str => S ?? "";

        public float F
        {
            get
            {
                string s = Str.Trim();
                if (s == "Infinity") return float.PositiveInfinity;
                if (s == "-Infinity") return float.NegativeInfinity;
                if (s == "NaN") return float.NaN;
                return float.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out float f) ? f : 0f;
            }
        }

        public long L => long.TryParse(Str.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long v) ? v : 0;
        public int I => (int)L;

        public V3 V3 => new V3(this["x"].F, this["y"].F, this["z"].F);
        public Quat Q => new Quat(this["x"].F, this["y"].F, this["z"].F, this["w"].F);

        /// <summary>A Unity object reference {fileID: N, guid: G, type: T}.</summary>
        public long FileId => this["fileID"].L;
        public string Guid => this["guid"].Str;

        public byte[] Hex()
        {
            string s = Str.Trim();
            var b = new byte[s.Length / 2];
            for (int i = 0; i < b.Length; i++) b[i] = (byte)((HexVal(s[i * 2]) << 4) | HexVal(s[i * 2 + 1]));
            return b;
        }

        static int HexVal(char c) => c <= '9' ? c - '0' : (c | 0x20) - 'a' + 10;
    }

    /// <summary>One "--- !u!CLASS &amp;ID" document of a Unity YAML file.</summary>
    public class UDoc
    {
        public int ClassId;
        public long FileId;
        public string Type;   // "GameObject", "Transform", ...
        public YNode Body;    // the mapping under the type name
    }

    /// <summary>
    /// Reads Unity's text serialization (a restricted YAML: block mappings and sequences, flow {..}/[..] values,
    /// plain or quoted scalars, sequences allowed at the same indentation as their key).
    /// </summary>
    public static class UnityYaml
    {
        public static List<UDoc> LoadFile(string path) => Parse(File.ReadAllText(path, Encoding.UTF8));

        public static List<UDoc> Parse(string text)
        {
            var docs = new List<UDoc>();
            var lines = text.Replace("\r", "").Split('\n');
            int i = 0;
            while (i < lines.Length)
            {
                string l = lines[i];
                if (!l.StartsWith("--- ")) { i++; continue; }
                var doc = new UDoc();
                // --- !u!1 &123456 [stripped]
                foreach (string part in l.Substring(4).Split(' '))
                {
                    if (part.StartsWith("!u!")) int.TryParse(part.Substring(3), out doc.ClassId);
                    else if (part.StartsWith("&")) long.TryParse(part.Substring(1), out doc.FileId);
                }
                int start = ++i;
                while (i < lines.Length && !lines[i].StartsWith("--- ")) i++;
                var p = new Parser(lines, start, i);
                YNode root = p.ParseBlock();
                if (root.Map != null)
                    foreach (var kv in root.Map) { doc.Type = kv.Key; doc.Body = kv.Value; break; }
                if (doc.Body == null) doc.Body = YNode.Empty;
                docs.Add(doc);
            }
            return docs;
        }

        sealed class Parser
        {
            readonly string[] _text;
            readonly int[] _ind;
            readonly bool[] _seq;
            int _pos;
            readonly int _end;

            public Parser(string[] lines, int start, int end)
            {
                // arrays cover just this document (a prefab holds thousands of documents)
                int count = end - start;
                _end = count;
                _pos = 0;
                _text = new string[count];
                _ind = new int[count];
                _seq = new bool[count];
                for (int i = 0; i < count; i++)
                {
                    string l = lines[start + i];
                    int n = 0;
                    while (n < l.Length && l[n] == ' ') n++;
                    _ind[i] = n;
                    _text[i] = n == 0 ? l : l.Substring(n);
                    _seq[i] = _text[i].Length > 0 && _text[i][0] == '-' && (_text[i].Length == 1 || _text[i][1] == ' ');
                }
                // Unity wraps long lines: "{fileID: 123, guid: abc,\n    type: 3}" and long plain values continue on
                // deeper-indented lines. Join them back (the continuation lines become blank).
                for (int i = 0; i < count; i++)
                {
                    string t = _text[i];
                    if (t.Length == 0) continue;
                    int colon = t.IndexOf(": ", StringComparison.Ordinal);
                    bool hasValue = colon > 0 && colon + 2 < t.Length && t[colon + 2] != '|' && t[colon + 2] != '>';
                    int open = Depth(t);
                    int j = i + 1;
                    while (j < count && _text[j].Length > 0 && _ind[j] > _ind[i] && (open > 0 || (hasValue && !_seq[i] && !LooksLikeKey(_text[j]))))
                    {
                        t += " " + _text[j];
                        open += Depth(_text[j]);
                        _text[j] = "";
                        j++;
                        if (open <= 0 && !hasValue) break;
                    }
                    _text[i] = t;
                    i = j - 1;
                }
            }

            /// <summary>Unclosed { and [ on a line (outside quotes).</summary>
            static int Depth(string s)
            {
                int d = 0; char q = '\0';
                foreach (char c in s)
                {
                    if (q != '\0') { if (c == q) q = '\0'; continue; }
                    if (c == '\'' || c == '"') q = c;
                    else if (c == '{' || c == '[') d++;
                    else if (c == '}' || c == ']') d--;
                }
                return d;
            }

            /// <summary>"name: value" / "name:" (a key) rather than the continuation of a wrapped value.</summary>
            static bool LooksLikeKey(string s)
            {
                if (s.StartsWith("- ", StringComparison.Ordinal)) return true;
                int c = s.IndexOf(':');
                if (c <= 0 || (c + 1 < s.Length && s[c + 1] != ' ')) return false;
                for (int k = 0; k < c; k++) if (!(char.IsLetterOrDigit(s[k]) || s[k] == '_' || s[k] == '.' || s[k] == '-')) return false;
                return true;
            }

            void SkipBlank()
            {
                while (_pos < _end && (_text[_pos].Length == 0 || _text[_pos][0] == '#')) _pos++;
            }

            public YNode ParseBlock()
            {
                SkipBlank();
                if (_pos >= _end) return YNode.Empty;
                return _seq[_pos] ? ParseSeq(_ind[_pos]) : ParseMap(_ind[_pos]);
            }

            YNode ParseMap(int indent)
            {
                var node = new YNode { Map = new Dictionary<string, YNode>() };
                while (true)
                {
                    SkipBlank();
                    if (_pos >= _end || _ind[_pos] != indent || _seq[_pos]) break;
                    string line = _text[_pos];
                    int c = FindColon(line);
                    _pos++;
                    if (c < 0) continue; // a continuation line of a wrapped scalar: ignored
                    string key = line.Substring(0, c).Trim();
                    if (key.Length > 1 && (key[0] == '\'' || key[0] == '"')) key = key.Substring(1, key.Length - 2);
                    string rest = line.Substring(c + 1).Trim();
                    YNode value;
                    if (rest.Length > 0)
                    {
                        value = Inline(rest);
                        // plain scalars Unity wrapped over several deeper lines
                        while (_pos < _end && _ind[_pos] > indent && value.S != null && !_seq[_pos] && FindColon(_text[_pos]) < 0)
                            value.S += " " + _text[_pos++];
                    }
                    else
                    {
                        SkipBlank();
                        if (_pos < _end && _ind[_pos] > indent) value = ParseBlock();
                        else if (_pos < _end && _ind[_pos] == indent && _seq[_pos]) value = ParseSeq(indent);
                        else value = new YNode { S = "" };
                    }
                    node.Map[key] = value;
                }
                return node;
            }

            YNode ParseSeq(int indent)
            {
                var node = new YNode { List = new List<YNode>() };
                while (true)
                {
                    SkipBlank();
                    if (_pos >= _end || _ind[_pos] != indent || !_seq[_pos]) break;
                    string after = _text[_pos].Length > 1 ? _text[_pos].Substring(2) : "";
                    string t = after.TrimStart();
                    if (t.Length == 0)
                    {
                        _pos++;
                        node.List.Add(ParseBlock());
                    }
                    else if (t[0] == '{' || t[0] == '[' || t[0] == '\'' || t[0] == '"' || FindColon(t) < 0)
                    {
                        _pos++;
                        node.List.Add(Inline(t));
                    }
                    else
                    {
                        // "- key: value" starts a mapping indented past the dash
                        int ni = indent + 2 + (after.Length - t.Length);
                        _ind[_pos] = ni;
                        _text[_pos] = t;
                        _seq[_pos] = t == "-" || t.StartsWith("- ");
                        node.List.Add(_seq[_pos] ? ParseSeq(ni) : ParseMap(ni));
                    }
                }
                return node;
            }

            /// <summary>The key's colon: the first ':' followed by a space or the line end, outside quotes/braces.</summary>
            static int FindColon(string s)
            {
                if (s.Length == 0 || s[0] == '{' || s[0] == '[') return -1;
                bool q1 = false, q2 = false;
                for (int i = 0; i < s.Length; i++)
                {
                    char c = s[i];
                    if (c == '\'' && !q2) q1 = !q1;
                    else if (c == '"' && !q1) q2 = !q2;
                    else if (c == ':' && !q1 && !q2 && (i + 1 == s.Length || s[i + 1] == ' ')) return i;
                }
                return -1;
            }
        }

        // ---------------------------------------------------------------- flow values

        static YNode Inline(string s)
        {
            int i = 0;
            return Flow(s, ref i, false);
        }

        static YNode Flow(string s, ref int i, bool inFlow)
        {
            while (i < s.Length && s[i] == ' ') i++;
            if (i >= s.Length) return new YNode { S = "" };
            char c = s[i];
            if (c == '{')
            {
                i++;
                var m = new YNode { Map = new Dictionary<string, YNode>() };
                while (true)
                {
                    while (i < s.Length && (s[i] == ' ' || s[i] == ',')) i++;
                    if (i >= s.Length) break;
                    if (s[i] == '}') { i++; break; }
                    int k = i;
                    while (i < s.Length && s[i] != ':' && s[i] != '}') i++;
                    string key = s.Substring(k, i - k).Trim();
                    if (i < s.Length && s[i] == ':') i++;
                    m.Map[key] = Flow(s, ref i, true);
                }
                return m;
            }
            if (c == '[')
            {
                i++;
                var l = new YNode { List = new List<YNode>() };
                while (true)
                {
                    while (i < s.Length && (s[i] == ' ' || s[i] == ',')) i++;
                    if (i >= s.Length) break;
                    if (s[i] == ']') { i++; break; }
                    l.List.Add(Flow(s, ref i, true));
                }
                return l;
            }
            if (c == '\'' || c == '"')
            {
                var sb = new StringBuilder();
                i++;
                while (i < s.Length)
                {
                    if (s[i] == c)
                    {
                        if (c == '\'' && i + 1 < s.Length && s[i + 1] == '\'') { sb.Append('\''); i += 2; continue; }
                        i++;
                        break;
                    }
                    if (c == '"' && s[i] == '\\' && i + 1 < s.Length)
                    {
                        char e = s[i + 1];
                        if (e == 'u' && i + 5 < s.Length)
                        {
                            sb.Append((char)Convert.ToInt32(s.Substring(i + 2, 4), 16));
                            i += 6;
                            continue;
                        }
                        sb.Append(e == 'n' ? '\n' : e == 't' ? '\t' : e);
                        i += 2;
                        continue;
                    }
                    sb.Append(s[i++]);
                }
                return new YNode { S = sb.ToString() };
            }
            int st = i;
            if (inFlow)
            {
                while (i < s.Length && s[i] != ',' && s[i] != '}' && s[i] != ']') i++;
                return new YNode { S = s.Substring(st, i - st).Trim() };
            }
            i = s.Length;
            return new YNode { S = s.Substring(st).Trim() };
        }

        // ---------------------------------------------------------------- writing helpers

        public static string F(float v)
        {
            if (float.IsPositiveInfinity(v)) return "Infinity";
            if (float.IsNegativeInfinity(v)) return "-Infinity";
            if (float.IsNaN(v)) return "NaN";
            return v.ToString("R", CultureInfo.InvariantCulture);
        }

        public static string V(V3 v) => $"{{x: {F(v.X)}, y: {F(v.Y)}, z: {F(v.Z)}}}";
        public static string Q(Quat q) => $"{{x: {F(q.X)}, y: {F(q.Y)}, z: {F(q.Z)}, w: {F(q.W)}}}";

        public static string Hex(byte[] b)
        {
            var sb = new StringBuilder(b.Length * 2);
            const string d = "0123456789abcdef";
            foreach (byte x in b) { sb.Append(d[x >> 4]); sb.Append(d[x & 15]); }
            return sb.ToString();
        }

        /// <summary>A name written as a YAML scalar: quoted when plain text would be misread.</summary>
        public static string Name(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            bool plain = true;
            foreach (char c in s)
                if (c == ':' || c == '#' || c == '\'' || c == '"' || c == '{' || c == '}' || c == '[' || c == ']' || c == ',' || c == '&' || c == '*' || c == '!' || c == '|' || c == '>' || c == '%' || c == '@' || c == '`' || c < 0x20)
                { plain = false; break; }
            if (s[0] == ' ' || s[s.Length - 1] == ' ' || s[0] == '-' || s[0] == '?') plain = false;
            return plain ? s : "'" + s.Replace("'", "''") + "'";
        }
    }
}

using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace Jamroom
{
    /// <summary>A JSON object with forgiving typed getters.</summary>
    public sealed class JObj : Dictionary<string, object>
    {
        public JObj() : base(StringComparer.Ordinal) { }

        public string Str(string key, string fallback = "") => TryGetValue(key, out var v) && v is string s ? s : fallback;
        public bool Bool(string key) => TryGetValue(key, out var v) && v is bool b && b;
        public JObj Obj(string key) => TryGetValue(key, out var v) ? v as JObj : null;
        public List<object> List(string key) => TryGetValue(key, out var v) && v is List<object> l ? l : new List<object>();
        public long Long(string key, long fallback = 0)
        {
            if (!TryGetValue(key, out var v)) return fallback;
            if (v is long l) return l;
            if (v is int i) return i;
            return fallback;
        }
    }

    /// <summary>Small dependency-free JSON reader/writer shared by the editor and the standalone server.</summary>
    public static class Json
    {
        const int MaxDepth = 32;

        public static string Write(object value)
        {
            var sb = new StringBuilder(256);
            Write(sb, value);
            return sb.ToString();
        }

        static void Write(StringBuilder sb, object value)
        {
            switch (value)
            {
                case null: sb.Append("null"); break;
                case string s: WriteString(sb, s); break;
                case bool b: sb.Append(b ? "true" : "false"); break;
                case int i: sb.Append(i.ToString(CultureInfo.InvariantCulture)); break;
                case long l: sb.Append(l.ToString(CultureInfo.InvariantCulture)); break;
                case float f: Write(sb, (double)f); break;
                case double d:
                    if (double.IsNaN(d) || double.IsInfinity(d)) d = 0;
                    var text = d.ToString("R", CultureInfo.InvariantCulture);
                    sb.Append(text);
                    if (text.IndexOfAny(new[] { '.', 'E', 'e' }) < 0) sb.Append(".0");
                    break;
                case IDictionary dict:
                {
                    sb.Append('{');
                    var first = true;
                    foreach (DictionaryEntry e in dict)
                    {
                        if (!first) sb.Append(',');
                        first = false;
                        WriteString(sb, (string)e.Key);
                        sb.Append(':');
                        Write(sb, e.Value);
                    }
                    sb.Append('}');
                    break;
                }
                case IEnumerable list:
                {
                    sb.Append('[');
                    var first = true;
                    foreach (var e in list)
                    {
                        if (!first) sb.Append(',');
                        first = false;
                        Write(sb, e);
                    }
                    sb.Append(']');
                    break;
                }
                default: throw new ArgumentException("Cannot write " + value.GetType() + " as JSON");
            }
        }

        static void WriteString(StringBuilder sb, string s)
        {
            sb.Append('"');
            foreach (var c in s)
            {
                switch (c)
                {
                    case '"': sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    default:
                        // Lone surrogates would not survive UTF-8, so they are escaped too.
                        if (c < ' ' || char.IsSurrogate(c)) sb.Append("\\u").Append(((int)c).ToString("x4"));
                        else sb.Append(c);
                        break;
                }
            }
            sb.Append('"');
        }

        public static JObj ParseObject(string text) => Parse(text) as JObj ?? throw new FormatException("Expected a JSON object");

        public static object Parse(string text)
        {
            var pos = 0;
            var value = ParseValue(text, ref pos, 0);
            SkipSpace(text, ref pos);
            if (pos != text.Length) throw new FormatException("Trailing JSON data");
            return value;
        }

        static void SkipSpace(string t, ref int p)
        {
            while (p < t.Length && (t[p] == ' ' || t[p] == '\n' || t[p] == '\r' || t[p] == '\t')) p++;
        }

        static char Peek(string t, ref int p)
        {
            SkipSpace(t, ref p);
            if (p >= t.Length) throw new FormatException("Unexpected end of JSON");
            return t[p];
        }

        static object ParseValue(string t, ref int p, int depth)
        {
            if (depth > MaxDepth) throw new FormatException("JSON is nested too deeply");
            switch (Peek(t, ref p))
            {
                case '{':
                {
                    p++;
                    var obj = new JObj();
                    if (Peek(t, ref p) == '}') { p++; return obj; }
                    while (true)
                    {
                        if (Peek(t, ref p) != '"') throw new FormatException("Expected a JSON key");
                        var key = ParseString(t, ref p);
                        if (Peek(t, ref p) != ':') throw new FormatException("Expected ':'");
                        p++;
                        obj[key] = ParseValue(t, ref p, depth + 1);
                        var c = Peek(t, ref p);
                        p++;
                        if (c == '}') return obj;
                        if (c != ',') throw new FormatException("Expected ',' or '}'");
                    }
                }
                case '[':
                {
                    p++;
                    var list = new List<object>();
                    if (Peek(t, ref p) == ']') { p++; return list; }
                    while (true)
                    {
                        list.Add(ParseValue(t, ref p, depth + 1));
                        var c = Peek(t, ref p);
                        p++;
                        if (c == ']') return list;
                        if (c != ',') throw new FormatException("Expected ',' or ']'");
                    }
                }
                case '"': return ParseString(t, ref p);
                case 't': Expect(t, ref p, "true"); return true;
                case 'f': Expect(t, ref p, "false"); return false;
                case 'n': Expect(t, ref p, "null"); return null;
                default:
                {
                    var start = p;
                    while (p < t.Length && (char.IsDigit(t[p]) || "+-.eE".IndexOf(t[p]) >= 0)) p++;
                    var number = t.Substring(start, p - start);
                    if (long.TryParse(number, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var l)) return l;
                    if (double.TryParse(number, NumberStyles.Float, CultureInfo.InvariantCulture, out var d)) return d;
                    throw new FormatException("Bad JSON value");
                }
            }
        }

        static void Expect(string t, ref int p, string word)
        {
            if (string.CompareOrdinal(t, p, word, 0, word.Length) != 0) throw new FormatException("Bad JSON value");
            p += word.Length;
        }

        static string ParseString(string t, ref int p)
        {
            var sb = new StringBuilder();
            p++;
            while (true)
            {
                if (p >= t.Length) throw new FormatException("Unterminated JSON string");
                var c = t[p++];
                if (c == '"') return sb.ToString();
                if (c != '\\') { sb.Append(c); continue; }
                if (p >= t.Length) throw new FormatException("Unterminated JSON string");
                c = t[p++];
                switch (c)
                {
                    case 'n': sb.Append('\n'); break;
                    case 'r': sb.Append('\r'); break;
                    case 't': sb.Append('\t'); break;
                    case 'b': sb.Append('\b'); break;
                    case 'f': sb.Append('\f'); break;
                    case 'u':
                        if (p + 4 > t.Length) throw new FormatException("Bad unicode escape");
                        sb.Append((char)int.Parse(t.Substring(p, 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture));
                        p += 4;
                        break;
                    default: sb.Append(c); break;
                }
            }
        }
    }
}

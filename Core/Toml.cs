using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;

namespace ClaudeTransfer.Core
{
    /// <summary>TOML в объёме, нужном для config.toml Codex. Даты читаются как строки.</summary>
    public class Toml
    {
        /// <summary>Кусок файла от заголовка таблицы до следующего. У верхней части заголовка нет.</summary>
        public class Block { public string[] Header; public bool Array; public string Text; }

        public JObject Root = new JObject();
        public List<Block> Blocks = new List<Block>();
        readonly string s; int p;

        public static Toml Parse(string text) { var t = new Toml(text.Replace("\r\n", "\n")); t.Run(); return t; }
        Toml(string text) { s = text; }

        Exception Bad(string m) => new InvalidDataException("config.toml, строка " + (s.Take(Math.Min(p, s.Length)).Count(c => c == '\n') + 1) + ": " + m);
        char C => p < s.Length ? s[p] : '\0';
        void Space() { while (C == ' ' || C == '\t') p++; }
        void Blank() { while (true) { Space(); if (C == '#') while (p < s.Length && C != '\n') p++; if (C == '\n') p++; else return; } }

        void Run()
        {
            if (s.Length > 0 && s[0] == '\uFEFF') p = 1;
            var at = Root; int start = 0; string[] head = null; bool arr = false;
            while (true)
            {
                int before = p;
                Blank();
                if (p >= s.Length) break;
                if (C == '[')
                {
                    // Комментарии над заголовком относятся к нему
                    Blocks.Add(new Block { Header = head, Array = arr, Text = s.Substring(start, before - start) });
                    start = before;
                    p++; arr = C == '['; if (arr) p++;
                    head = Key().ToArray();
                    Space(); if (C != ']') throw Bad("ожидалась ]"); p++;
                    if (arr) { if (C != ']') throw Bad("ожидалась ]]"); p++; }
                    at = Root;
                    for (int i = 0; i < head.Length; i++)
                    {
                        var t = at[head[i]];
                        if (arr && i == head.Length - 1)
                        {
                            if (!(t is JArray a)) at[head[i]] = a = new JArray();
                            var o = new JObject(); a.Add(o); at = o;
                        }
                        else if (t is JArray la && la.Count > 0 && la.Last is JObject lo) at = lo;
                        else if (t is JObject to) at = to;
                        else if (t == null) { var o = new JObject(); at[head[i]] = o; at = o; }
                        else throw Bad("повтор имени " + head[i]);
                    }
                }
                else Pair(at);
                Space(); if (C == '#') while (p < s.Length && C != '\n') p++;
                if (p < s.Length && C != '\n') throw Bad("лишние символы");
            }
            Blocks.Add(new Block { Header = head, Array = arr, Text = s.Substring(start) });
        }

        void Pair(JObject at)
        {
            var k = Key(); Space();
            if (C != '=') throw Bad("ожидался знак =");
            p++; Space();
            for (int i = 0; i < k.Count - 1; i++) { if (!(at[k[i]] is JObject o)) at[k[i]] = o = new JObject(); at = o; }
            at[k[k.Count - 1]] = Value();
        }

        List<string> Key()
        {
            var r = new List<string>();
            while (true)
            {
                Space();
                if (C == '"' || C == '\'') r.Add(Str());
                else { int b = p; while (char.IsLetterOrDigit(C) || C == '_' || C == '-') p++; if (b == p) throw Bad("ожидалось имя"); r.Add(s.Substring(b, p - b)); }
                Space(); if (C != '.') return r; p++;
            }
        }

        JToken Value()
        {
            if (C == '"' || C == '\'') return Str();
            if (C == '[') { p++; var a = new JArray(); while (true) { Blank(); if (C == ']') { p++; return a; } a.Add(Value()); Blank(); if (C == ',') p++; else if (C != ']') throw Bad("ошибка в массиве"); } }
            if (C == '{') { p++; var o = new JObject(); while (true) { Blank(); if (C == '}') { p++; return o; } Pair(o); Blank(); if (C == ',') p++; else if (C != '}') throw Bad("ошибка в таблице"); } }
            int b = p; while (p < s.Length && ",]}#\n".IndexOf(C) < 0) p++;
            var w = s.Substring(b, p - b).Trim(); var n = w.Replace("_", "");
            if (w == "true") return true; if (w == "false") return false;
            if (Regex.IsMatch(n, @"^[+-]?\d+$") && long.TryParse(n, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var l)) return l;
            if (Regex.IsMatch(n, @"^[+-]?\d[\d.eE+-]*$") && double.TryParse(n, NumberStyles.Float, CultureInfo.InvariantCulture, out var d)) return d;
            if (w == "") throw Bad("нет значения");
            if (w.Any(char.IsWhiteSpace) && !char.IsDigit(w[0]) || Regex.IsMatch(w, @"\s") && !Regex.IsMatch(w, @"^\d{4}-\d\d-\d\d \d\d:")) throw Bad("лишние символы");
            return w;
        }

        string Str()
        {
            char q = C;
            if (string.CompareOrdinal(s, p, new string(q, 3), 0, 3) == 0)
            {
                p += 3; if (C == '\n') p++;
                int e = p;
                while (true) { e = s.IndexOf(new string(q, 3), e, StringComparison.Ordinal); if (e < 0) throw Bad("строка не закрыта"); if (q == '"' && Slashes(e) % 2 == 1) { e++; continue; } break; }
                while (e + 3 < s.Length && s[e + 3] == q) e++;
                var t = s.Substring(p, e - p); p = e + 3;
                return q == '"' ? Unescape(Regex.Replace(t, @"(?<!\\)((?:\\\\)*)\\[ \t]*\n\s*", "$1")) : t;
            }
            p++; int b = p;
            while (p < s.Length && C != q && C != '\n') p += q == '"' && C == '\\' ? 2 : 1;
            if (C != q) throw Bad("строка не закрыта");
            var r = s.Substring(b, p - b); p++;
            return q == '"' ? Unescape(r) : r;
        }
        int Slashes(int e) { int n = 0; while (e - 1 - n >= p && s[e - 1 - n] == '\\') n++; return n; }

        static string Unescape(string t) => Regex.Replace(t, @"\\(u[0-9a-fA-F]{4}|U[0-9a-fA-F]{8}|.)", m =>
        {
            var x = m.Groups[1].Value;
            switch (x[0])
            {
                case 'n': return "\n"; case 't': return "\t"; case 'r': return "\r"; case 'b': return "\b"; case 'f': return "\f"; case 'e': return "\u001b";
                case 'u': case 'U': if (x.Length > 1) return char.ConvertFromUtf32(Convert.ToInt32(x.Substring(1), 16)); return x;
                default: return x;
            }
        }, RegexOptions.Singleline);

        // ---------- запись ----------

        public static string KeyText(string k) => Regex.IsMatch(k, "^[A-Za-z0-9_-]+$") ? k : ValueText(k);
        public static string ValueText(JToken v)
        {
            switch (v.Type)
            {
                case JTokenType.Boolean: return (bool)v ? "true" : "false";
                case JTokenType.Integer: return ((long)v).ToString(CultureInfo.InvariantCulture);
                case JTokenType.Float: var d = ((double)v).ToString("R", CultureInfo.InvariantCulture); return d.IndexOfAny(new[] { '.', 'E', 'e' }) < 0 ? d + ".0" : d;
                case JTokenType.Array: return "[" + string.Join(", ", v.Select(ValueText)) + "]";
                case JTokenType.Object: return "{ " + string.Join(", ", ((JObject)v).Properties().Where(x => x.Value.Type != JTokenType.Null).Select(x => KeyText(x.Name) + " = " + ValueText(x.Value))) + " }";
                default:
                    var b = new StringBuilder("\"");
                    foreach (var c in (string)v ?? "")
                        if (c == '"' || c == '\\') b.Append('\\').Append(c);
                        else if (c == '\n') b.Append("\\n"); else if (c == '\t') b.Append("\\t"); else if (c == '\r') b.Append("\\r");
                        else if (c < ' ' || c == 127) b.Append("\\u").Append(((int)c).ToString("X4")); else b.Append(c);
                    return b.Append('"').ToString();
            }
        }
        public static string TableText(string[] head, JObject o) =>
            "[" + string.Join(".", head.Select(KeyText)) + "]\n" + string.Concat(o.Properties().Where(x => x.Value.Type != JTokenType.Null).Select(x => KeyText(x.Name) + " = " + ValueText(x.Value) + "\n"));

        static bool IsMcp(Block b, string name = null) => b.Header != null && b.Header[0] == "mcp_servers" && (name == null || b.Header.Length > 1 && b.Header[1] == name);
        public static string WithoutMcp(string text) => string.Concat(Parse(text).Blocks.Where(b => !IsMcp(b)).Select(b => b.Text));

        /// <summary>Добавляет или заменяет один сервер MCP, остальной текст и комментарии не трогает.</summary>
        public static string SetMcp(string text, string name, JObject cfg)
        {
            var t = Parse(text);
            var keep = string.Concat(t.Blocks.Where(b => !IsMcp(b, name)).Select(b => b.Text)).TrimEnd();
            var res = keep + (keep == "" ? "" : "\n\n") + TableText(new[] { "mcp_servers", name }, cfg);
            Parse(res);
            return res;
        }

        /// <summary>Убирает один сервер MCP вместе с его вложенными таблицами.</summary>
        public static string RemoveMcp(string text, string name)
        {
            var res = string.Concat(Parse(text).Blocks.Where(b => !IsMcp(b, name)).Select(b => b.Text));
            Parse(res);
            return res;
        }

        /// <summary>Дополняет target недостающими ключами и таблицами из source.</summary>
        public static string Merge(string target, string source)
        {
            Toml t = Parse(target), s = Parse(source);
            var top = Parse(s.Blocks[0].Text).Root;
            var add = string.Concat(top.Properties().Where(x => t.Root[x.Name] == null).Select(x => KeyText(x.Name) + " = " + ValueText(x.Value) + "\n"));
            var have = new HashSet<string>(t.Blocks.Where(b => b.Header != null).Select(b => string.Join("\0", b.Header)));
            var tail = new StringBuilder();
            foreach (var b in s.Blocks.Where(b => b.Header != null && b.Header[0] != "mcp_servers"))
            {
                JToken at = t.Root; bool taken = false;
                foreach (var h in b.Header) { at = (at as JObject)?[h]; if (at == null) break; if (!(at is JObject)) taken = true; }
                if (have.Contains(string.Join("\0", b.Header)) || at != null || taken) continue;
                tail.Append(b.Text.Trim('\n')).Append("\n\n");
            }
            if (add == "" && tail.Length == 0) return target;
            var res = add + (add != "" && t.Blocks[0].Text.Trim() == "" ? "\n" : "") + target.TrimEnd() + "\n" + (tail.Length > 0 ? "\n" + tail.ToString().TrimEnd() + "\n" : "");
            Parse(res);
            return res;
        }
    }
}

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading;
using McpLink;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace ClaudeTransfer.Core
{
    /// <summary>Настройки, не связанные с Google Диском: тема и открытые серверы других ПК.</summary>
    public class AppSettings
    {
        public string Theme = "auto";
        public List<Allowed> Links = new List<Allowed>();
        /// <summary>В какие программы добавлять открытые серверы.</summary>
        public bool ToClaude = true, ToCodex = true;
        [JsonIgnore] public string Dir;

        public static AppSettings Load(string dir)
        {
            AppSettings s = null; var f = Path.Combine(dir, "settings.json");
            try { if (Fs.FileExists(f)) s = JsonConvert.DeserializeObject<AppSettings>(Fs.ReadText(f)); } catch (Exception e) when (e is JsonException || Fs.IsIo(e)) { }
            s = s ?? new AppSettings(); s.Links = (s.Links ?? new List<Allowed>()).Where(a => a?.Path != null && a.Peer != null).ToList(); s.Dir = dir; return s;
        }
        public void Save() => Fs.WriteText(Path.Combine(Dir, "settings.json"), JsonConvert.SerializeObject(this, Formatting.Indented));
    }

    /// <summary>
    /// Записи об открытых серверах в настройках Claude Code и Codex. Свои записи узнаются по адресу 127.0.0.1 с портом
    /// из диапазона программы, остальные не трогаются.
    /// </summary>
    public static class Connectors
    {
        public const int FirstPort = 47741, LastPort = 47756;
        static readonly Regex Ours = new Regex(@"^http://127\.0\.0\.1:(\d{5})/");

        /// <summary>Порт, если адрес ведёт к серверу, открытому этой программой, иначе 0.</summary>
        public static int PortOf(string url) { var m = Ours.Match(url ?? ""); int p = m.Success ? int.Parse(m.Groups[1].Value) : 0; return p >= FirstPort && p <= LastPort ? p : 0; }

        public static bool HasClaude(Env e) => Fs.FileExists(e.ClaudeJson) || Fs.DirExists(e.ClaudeDir);

        /// <summary>Приводит настройки обеих программ к списку открытых серверов. Возвращает ошибки, понятные человеку.</summary>
        public static List<string> Apply(Env env, IList<Allowed> links, Func<Allowed, string> url, bool claude, bool codex)
        {
            var bad = new List<string>();
            void Try(string what, Action a) { try { a(); } catch (Exception e) when (e is JsonException || e is InvalidDataException || Fs.IsIo(e)) { bad.Add(what + ": " + e.Message); } }
            if (HasClaude(env)) Try("Claude Code", () => Claude(env, claude ? links : new Allowed[0], url));
            if (env.HasCodex) Try("Codex", () => Codex(env, codex ? links.Where(a => a.MessagePath == null).ToList() : new List<Allowed>(), url)); // SSE Codex не понимает
            return bad;
        }

        /// <summary>Имя коннектора: латиница, цифры, «_» и «-», как требует Claude Code. Занятое имя дополняется.</summary>
        public static string FreeName(string name, Func<string, bool> taken)
        {
            var n = Regex.Replace(name ?? "", "[^A-Za-z0-9_-]+", "-").Trim('-'); if (n == "") n = "remote-mcp"; if (n.Length > 40) n = n.Substring(0, 40).Trim('-');
            if (!taken(n)) return n; var far = n + "-remote"; if (!taken(far)) return far;
            for (int i = 2; ; i++) if (!taken(far + "-" + i)) return far + "-" + i;
        }

        /// <summary>Общая часть: убирает лишние свои записи и добавляет недостающие. true — что-то изменилось.</summary>
        static bool Settle(JObject set, IList<Allowed> links, Func<Allowed, string> url, Func<Allowed, JObject> make, Action<string> remove, Action<string, JObject> add)
        {
            bool changed = false; var want = links.ToDictionary(url); var have = new HashSet<string>();
            foreach (var p in set.Properties().ToList())
            {
                var u = p.Value.Str("url"); if (PortOf(u) == 0) continue;
                if (want.ContainsKey(u) && have.Add(u)) continue; // имя и другие поля могли поправить вручную
                remove(p.Name); set.Remove(p.Name); changed = true;
            }
            foreach (var w in want.Where(w => !have.Contains(w.Key)))
            {
                var name = FreeName(w.Value.Name, n => set.Properties().Any(p => p.Name.Equals(n, StringComparison.OrdinalIgnoreCase))); var c = make(w.Value); set[name] = c; add(name, c); changed = true;
            }
            return changed;
        }

        static void Claude(Env env, IList<Allowed> links, Func<Allowed, string> url)
        {
            var f = env.ClaudeJson; if (!Fs.FileExists(f) && links.Count == 0) return;
            using (Lock(f))
            {
                var j = Fs.FileExists(f) ? Js.Load(f) : new JObject(); if (!(j["mcpServers"] is JObject set)) { if (links.Count == 0) return; j["mcpServers"] = set = new JObject(); }
                if (!Settle(set, links, url, a => new JObject { ["type"] = a.MessagePath == null ? "http" : "sse", ["url"] = url(a) }, _ => { }, (n, c) => { })) return;
                Keep(env, f); Fs.WriteText(f, j.ToString(Formatting.Indented));
            }
        }

        static void Codex(Env env, IList<Allowed> links, Func<Allowed, string> url)
        {
            var f = Path.Combine(env.CodexDir, "config.toml"); if (!Fs.FileExists(f) && links.Count == 0) return;
            var text = Fs.FileExists(f) ? Fs.ReadText(f) : ""; var set = Toml.Parse(text).Root["mcp_servers"] as JObject ?? new JObject();
            if (!Settle(set, links, url, a => new JObject { ["url"] = url(a) }, n => text = Toml.RemoveMcp(text, n), (n, c) => text = Toml.SetMcp(text, n, c))) return;
            Keep(env, f); Fs.WriteText(f, text);
        }

        /// <summary>Прежняя версия файла. Хранятся последние десять.</summary>
        static void Keep(Env env, string file)
        {
            if (!Fs.FileExists(file)) return; var dir = Path.Combine(env.Home, "AITransfer-backup", "connectors"); Fs.MkDir(dir); var name = Path.GetFileName(file);
            File.Copy(Fs.Long(file), Fs.Long(Path.Combine(dir, DateTime.Now.ToString("yyyyMMdd_HHmmss_fff") + "_" + name)), true);
            foreach (var old in Fs.Files(dir, "*_" + name).OrderByDescending(x => x, StringComparer.Ordinal).Skip(10)) File.Delete(Fs.Long(old));
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern bool CreateDirectory(string path, IntPtr security);
        class Held : IDisposable { public string Dir; public void Dispose() { try { Directory.Delete(Dir); } catch (Exception e) when (Fs.IsIo(e)) { } } }
        /// <summary>Claude Code бережёт .claude.json папкой-замком рядом с ним. Работающая сессия иначе затёрла бы нашу запись.</summary>
        static IDisposable Lock(string file)
        {
            var d = Fs.Long(file + ".lock"); Fs.MkDir(Path.GetDirectoryName(file));
            for (int i = 0; i < 60; i++)
            {
                if (CreateDirectory(d, IntPtr.Zero)) return new Held { Dir = d };
                try { if (Directory.Exists(d) && DateTime.UtcNow - Directory.GetLastWriteTimeUtc(d) > TimeSpan.FromSeconds(15)) { Directory.Delete(d); continue; } } catch (Exception e) when (Fs.IsIo(e)) { }
                Thread.Sleep(50);
            }
            throw new IOException("файл настроек занят, повторите через минуту");
        }
    }
}

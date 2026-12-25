using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace ClaudeTransfer.Core
{
    /// <summary>Находит локальные данные ChatGPT: их хранит Codex, общий для приложения, терминала и расширения.</summary>
    public class CodexScanner
    {
        public static readonly Regex Rollout = new Regex(@"^rollout-(\d{4}-\d\d-\d\dT\d\d-\d\d-\d\d)-([0-9a-fA-F-]{36})(?:_[0-9a-fA-F-]{36})?\.jsonl(\.zst)?$");
        // auth.json, базы SQLite, журналы и временные файлы не берутся никогда
        static readonly Dictionary<string, string> Files = new Dictionary<string, string> { ["AGENTS.md"] = "Личные инструкции (AGENTS.md)", ["AGENTS.override.md"] = "Временные инструкции (AGENTS.override.md)",
            ["hooks.json"] = "Хуки", ["history.jsonl"] = "История введённых запросов" };
        static readonly Dictionary<string, string> Dirs = new Dictionary<string, string> { ["rules"] = "Правила команд", ["themes"] = "Темы" };

        readonly Env env; readonly List<Item> items = new List<Item>();
        public CodexScanner(Env env) { this.env = env; }

        public List<Item> Scan(Action<string> status = null)
        {
            status?.Invoke("Сессии ChatGPT и Codex…");
            Sessions();
            status?.Invoke("Скиллы и настройки Codex…");
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var pair in new[] { new[] { "agents", env.AgentsDir }, new[] { "codex", env.CodexDir } })
                foreach (var d in Fs.SubDirs(Path.Combine(pair[1], "skills")))
                {
                    var name = Path.GetFileName(d);
                    if (name.StartsWith(".") || !seen.Add(name)) continue; // .system — встроенные
                    Dir(Add(Kinds.Skill, name, name, Scanner.Description(Path.Combine(d, "SKILL.md")) ?? "Скилл"), pair[0], @"skills\" + name, d);
                }
            foreach (var f in Fs.Walk(Path.Combine(env.CodexDir, "prompts"))) File(Add(Kinds.Command, @"prompts\" + f, Path.ChangeExtension(f, null), "Команда"), @"prompts\" + f);
            foreach (var f in Fs.Walk(Path.Combine(env.CodexDir, "agents"))) File(Add(Kinds.Command, @"agents\" + f, Path.ChangeExtension(f, null), "Агент"), @"agents\" + f);
            Config();
            foreach (var f in Files) if (Fs.FileExists(Path.Combine(env.CodexDir, f.Key))) File(Add(Kinds.Settings, f.Key, f.Value, f.Key), f.Key);
            foreach (var d in Dirs) Folder(Kinds.Settings, d.Key, d.Value);
            foreach (var d in Fs.SubDirs(env.CodexDir).Select(Path.GetFileName).Where(n => n.StartsWith("memories", StringComparison.OrdinalIgnoreCase))) Folder(Kinds.Memory, d, "Память Codex");
            foreach (var d in Fs.SubDirs(Path.Combine(env.CodexDir, "automations")).Select(Path.GetFileName)) Folder(Kinds.Schedule, @"automations\" + d, d);
            foreach (var i in items) { i.App = Apps.Gpt; Scanner.Measure(i); }
            items.AddRange(McpServer.Folders(env, items.Where(i => i.Kind == Kinds.Mcp).ToList()));
            foreach (var c in items.Where(i => i.Kind == Kinds.Codex && i.Cwd != null && i.Cwd.Length > 3 && i.Cwd[1] == ':').Select(i => PathMapper.Norm(i.Cwd)).Distinct(StringComparer.OrdinalIgnoreCase).ToList())
                if (Fs.DirExists(c) && !c.Equals(PathMapper.Norm(env.Home), StringComparison.OrdinalIgnoreCase)) items.Add(Scanner.MakeFolder(c, false));
            return items.OrderBy(i => Array.IndexOf(Kinds.Order, i.Kind)).ThenByDescending(i => i.Time).ToList();
        }

        Item Add(string kind, string id, string title, string detail) { var i = new Item { Kind = kind, Id = id, Title = title, Detail = detail }; items.Add(i); return i; }
        void File(Item i, string rel) => i.Sources.Add(new Source { Base = "codex", Rel = rel, Path = Path.Combine(env.CodexDir, rel) });
        static void Dir(Item i, string bas, string rel, string path) => i.Sources.Add(new Source { Base = bas, Rel = rel, Path = path, IsDir = true });
        void Folder(string kind, string rel, string title) { var p = Path.Combine(env.CodexDir, rel); if (Fs.Walk(p).Any()) Dir(Add(kind, rel, title, rel), "codex", rel, p); }

        /// <summary>Все файлы сессий: id -> файлы (после отката их у одной сессии несколько).</summary>
        public static ILookup<string, string> SessionFiles(string codexDir) =>
            new[] { "sessions", "archived_sessions" }.SelectMany(d => Fs.Walk(Path.Combine(codexDir, d)).Select(f => Path.Combine(d, f)))
                .Select(f => new { f, m = Rollout.Match(Path.GetFileName(f)) }).Where(x => x.m.Success)
                .ToLookup(x => x.m.Groups[2].Value.ToLowerInvariant(), x => x.f);

        public static Dictionary<string, string> Names(string codexDir)
        {
            var r = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var p = Path.Combine(codexDir, "session_index.jsonl");
            if (!Fs.FileExists(p)) return r;
            foreach (var l in Fs.ReadText(p).Split('\n'))
                try { if (l.Trim() != "" && Js.Parse(l) is JObject j && j.Str("id") is string id && j.Str("thread_name") is string n) r[id] = n; } catch (JsonException) { }
            return r;
        }

        void Sessions()
        {
            var names = Names(env.CodexDir);
            var children = new List<KeyValuePair<string, Item>>();
            foreach (var g in SessionFiles(env.CodexDir))
            {
                var files = g.OrderByDescending(f => Fs.MTime(Path.Combine(env.CodexDir, f))).ToList();
                var head = files[0];
                names.TryGetValue(g.Key, out var title);
                var i = Add(Kinds.Codex, g.Key, title, null);
                i.Time = Scanner.Ms(Fs.MTime(Path.Combine(env.CodexDir, head)));
                foreach (var f in files) File(i, f);
                if (title != null) i.Payload = new JObject { ["threadName"] = title };
                var notes = new List<string>();
                if (head.EndsWith(".zst")) { i.Packed = true; notes.Add("сжатая"); }
                else
                {
                    var peek = Peek(Path.Combine(env.CodexDir, head));
                    i.Cwd = peek.Cwd; i.Title = i.Title ?? peek.Title;
                    if (peek.Parent != null) children.Add(new KeyValuePair<string, Item>(peek.Parent, i));
                }
                i.Title = i.Title ?? "Без названия";
                if (i.Cwd != null) notes.Insert(0, i.Cwd);
                if (head.StartsWith("archived")) notes.Add("в архиве");
                i.Detail = string.Join(" · ", notes);
            }
            // Подагенты переносятся вместе с сессией, которая их запустила
            foreach (var c in children)
            {
                var id = c.Key; Item owner = null;
                for (int n = 0; n < 20; n++) { owner = items.FirstOrDefault(x => x.Id.Equals(id, StringComparison.OrdinalIgnoreCase)); var up = children.FirstOrDefault(x => x.Value == owner); if (owner == null || up.Value == null) break; id = up.Key; }
                if (owner == null || owner == c.Value) continue;
                owner.Sources.AddRange(c.Value.Sources);
                items.Remove(c.Value);
            }
        }

        class PeekInfo { public string Cwd, Title, Parent; }
        static PeekInfo Peek(string file)
        {
            var r = new PeekInfo(); string fallback = null; int n = 0;
            try
            {
                using (var rd = new StreamReader(Fs.OpenShared(file)))
                {
                    string l;
                    while ((l = rd.ReadLine()) != null && n++ < 400 && r.Title == null)
                    {
                        JObject j; try { j = Js.Parse(l) as JObject; } catch (JsonException) { continue; }
                        var p = j?["payload"] as JObject;
                        if (p == null) continue;
                        if (j.Str("type") == "session_meta" && r.Cwd == null)
                        {
                            r.Cwd = p.Str("cwd");
                            if (p["source"] is JObject src && src["subagent"] != null) r.Parent = p.Str("parent_thread_id") ?? src["subagent"]?["thread_spawn"].Str("parent_thread_id") ?? p.Str("forked_from_id");
                        }
                        if (p.Str("type") == "user_message") r.Title = Scanner.Short(p.Str("message"));
                        else if (fallback == null && p.Str("type") == "message" && p.Str("role") == "user") fallback = ChatReader.CodexUser(p);
                    }
                }
            }
            catch (Exception e) when (Fs.IsIo(e)) { }
            r.Title = r.Title ?? Scanner.Short(fallback);
            return r;
        }

        void Config()
        {
            var p = Path.Combine(env.CodexDir, "config.toml");
            if (!Fs.FileExists(p)) return;
            Toml t;
            try { t = Toml.Parse(Fs.ReadText(p)); } catch (InvalidDataException) { File(Add(Kinds.Settings, "config.toml", "Настройки Codex", "config.toml · не удалось разобрать, переносится целиком"), "config.toml"); return; }
            if (t.Root["mcp_servers"] is JObject set)
                foreach (var s in set.Properties())
                    if (s.Value is JObject cfg)
                    {
                        var i = Add(Kinds.Mcp, "codex:" + s.Name, s.Name, "Codex");
                        i.Sensitive = new[] { "env", "http_headers", "bearer_token" }.Any(k => cfg[k] != null && cfg[k].ToString().Length > 2);
                        if (i.Sensitive) i.Detail += " · внутри есть ключи доступа";
                        if (Connectors.PortOf(cfg.Str("url")) > 0) { i.Optional = true; i.Detail += " · открыт с другого ПК, работает только здесь"; }
                        i.Payload = new JObject { ["scope"] = "codex", ["name"] = s.Name, ["config"] = cfg.DeepClone() };
                    }
            var rest = string.Concat(t.Blocks.Where(b => b.Header == null || b.Header[0] != "mcp_servers").Select(b => b.Text));
            if (rest.Trim() == "") return;
            var c = Add(Kinds.Settings, "config.toml", "Настройки Codex", "config.toml");
            c.Payload = new JObject { ["toml"] = rest };
            if (Regex.IsMatch(rest, @"(?i)(token|secret|api_?key|authorization)\w*""?\s*=")) { c.Sensitive = true; c.Detail += " · может содержать ключи доступа"; }
        }
    }
}

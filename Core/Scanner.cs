using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace ClaudeTransfer.Core
{
    /// <summary>Находит всё, что можно перенести. Ничего не меняет.</summary>
    public class Scanner
    {
        readonly Env env;
        readonly List<Item> items = new List<Item>();
        JObject claudeJson;
        // id сессии -> файл стенограммы
        readonly Dictionary<string, string> transcripts = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        // Никогда не экспортируется: вход в аккаунт и служебные данные этого ПК.
        static readonly string[] SettingsFiles = { "settings.json", "settings.local.json", "CLAUDE.md", "keybindings.json", "history.jsonl" };
        static readonly string[] SettingsDirs = { "hooks", "rules", "plans", "themes", "agent-memory" };
        static readonly string[] CommandDirs = { "commands", "agents", "output-styles", "workflows" };
        // Из боковой панели берём только группы, закрепления и порядок, без настроек, привязанных к ПК.
        public static readonly string[] SidebarKeys = { "starred-local-code-sessions", "starred-cowork-spaces", "starred-session-groups", "starred-local-routines",
            "dframe-group-scopes", "dframe-local-slice", "dframe-code-sections" };
        static readonly string[] ProjectKeys = { "allowedTools", "enabledMcpjsonServers", "disabledMcpjsonServers", "mcpContextUris", "hasTrustDialogAccepted",
            "hasClaudeMdExternalIncludesApproved", "hasClaudeMdExternalIncludesWarningShown", "ignorePatterns" };

        public Scanner(Env env) { this.env = env; }

        public List<Item> Scan(Action<string> status = null)
        {
            status = status ?? (_ => { });
            claudeJson = Js.TryLoad(env.ClaudeJson) ?? new JObject();
            foreach (var d in Fs.SubDirs(Path.Combine(env.ClaudeDir, "projects")))
                foreach (var f in Fs.Files(d, "*.jsonl"))
                {
                    var id = Path.GetFileNameWithoutExtension(f);
                    if (!Env.IsId(id)) continue;
                    if (!transcripts.TryGetValue(id, out var old) || Fs.MTime(f) > Fs.MTime(old)) transcripts[id] = f;
                }

            status("Сессии приложения…"); Desktop();
            status("Сессии терминала…"); Cli();
            status("Cowork…"); Cowork();
            status("Скиллы и настройки…");
            Memory(); Skills(); Commands(); Plugins(); Mcp(); Extensions(); Settings(); Schedules();
            status("Подсчёт размеров…");
            foreach (var i in items) { i.App = Apps.Claude; Measure(i); }
            status("Серверы коннекторов…");
            items.AddRange(McpServer.Folders(env, items.Where(i => i.Kind == Kinds.Mcp).ToList()));
            ProjectFolders();
            return items.OrderBy(i => Array.IndexOf(Kinds.Order, i.Kind)).ThenByDescending(i => i.Time).ToList();
        }

        public static Item MakeFolder(string path, bool measure = true)
        {
            path = PathMapper.Norm(path);
            if (path.EndsWith(":")) path += "\\";
            var name = Path.GetFileName(path);
            var i = new Item { Kind = Kinds.Folder, Id = path, Title = string.IsNullOrEmpty(name) ? path : name, Detail = path, Cwd = path, Optional = true };
            i.Sources.Add(new Source { Base = "cwd", Rel = "", Path = path, IsDir = true });
            if (measure) Measure(i);
            return i;
        }

        public static IEnumerable<KeyValuePair<Source, string>> Expand(Item i)
        {
            foreach (var s in i.Sources)
            {
                if (!s.IsDir) { if (Fs.FileExists(s.Path)) yield return new KeyValuePair<Source, string>(s, ""); }
                else foreach (var r in Fs.Walk(s.Path, s.Lean ? McpServer.Skip : (Func<string, bool>)null)) yield return new KeyValuePair<Source, string>(s, r);
            }
        }

        public static void Measure(Item i)
        {
            long n = 0; long t = 0;
            foreach (var f in Expand(i))
            {
                try
                {
                    var fi = new FileInfo(Fs.Long(f.Value == "" ? f.Key.Path : Path.Combine(f.Key.Path, f.Value)));
                    n += fi.Length;
                    t = Math.Max(t, Ms(fi.LastWriteTimeUtc));
                }
                catch (Exception e) when (Fs.IsIo(e)) { }
            }
            if (i.Payload != null && n == 0) n = Encoding.UTF8.GetByteCount(i.Payload.ToString(Formatting.None));
            i.Bytes = n;
            if (i.Time == 0) i.Time = t;
        }

        public static long Ms(DateTime utc) => new DateTimeOffset(DateTime.SpecifyKind(utc, DateTimeKind.Utc)).ToUnixTimeMilliseconds();

        Item Add(string kind, string id, string title, string detail = null)
        {
            var i = new Item { Kind = kind, Id = id, Title = title, Detail = detail };
            items.Add(i);
            return i;
        }
        static void AddFile(Item i, string bas, string rel, string path)
        {
            if (Fs.FileExists(path)) i.Sources.Add(new Source { Base = bas, Rel = rel, Path = path });
        }
        static void AddDir(Item i, string bas, string rel, string path)
        {
            if (Fs.DirExists(path)) i.Sources.Add(new Source { Base = bas, Rel = rel, Path = path, IsDir = true });
        }

        // ---------- сессии ----------

        IEnumerable<string> Scopes(string sub) =>
            env.DataRoot == null ? new string[0] :
            Fs.SubDirs(Path.Combine(env.DataRoot, sub)).Where(a => Env.IsId(Path.GetFileName(a)))
              .SelectMany(Fs.SubDirs).Where(o => Env.IsId(Path.GetFileName(o)));

        void Desktop()
        {
            foreach (var dir in Scopes("claude-code-sessions"))
                foreach (var f in Fs.Files(dir, "local_*.json"))
                {
                    var j = Js.TryLoad(f);
                    if (j == null) continue;
                    var cwd = j.Str("cwd");
                    var i = Add(Kinds.Desktop, Path.GetFileNameWithoutExtension(f), j.Str("title") ?? "Без названия");
                    i.Cwd = cwd;
                    i.Time = Math.Max(j.Num("lastActivityAt"), j.Num("createdAt"));
                    i.Detail = Place(cwd) + ((bool?)(j["isArchived"] as JValue) == true ? " · в архиве" : "");
                    AddFile(i, "sess", Path.GetFileName(f), f);
                    AddDir(i, "sess", i.Id, Path.Combine(dir, i.Id));
                    var cli = j.Str("cliSessionId");
                    if (cli != null && transcripts.TryGetValue(cli, out var t)) { Transcript(i, cli, t, cwd); transcripts.Remove(cli); }
                    else i.Detail += " · без стенограммы";
                    if (IsScratch(cwd)) AddDir(i, "cwd", "", cwd);
                }
        }

        bool IsScratch(string cwd) => cwd != null && env.DataRoot != null &&
            PathMapper.Norm(cwd).StartsWith(Path.Combine(env.DataRoot, "scratch-workspaces") + "\\", StringComparison.OrdinalIgnoreCase);

        string Place(string cwd) => cwd == null ? "" : IsScratch(cwd) ? "Без папки проекта" : cwd;

        void Transcript(Item i, string id, string file, string cwd)
        {
            var dir = Path.GetDirectoryName(file);
            SetProject(i, dir, new[] { cwd, HeadCwd(file) });
            AddFile(i, "project", id + ".jsonl", file);
            AddDir(i, "project", id, Path.Combine(dir, id));
            AddDir(i, "claude", @"file-history\" + id, Path.Combine(env.ClaudeDir, "file-history", id));
            AddDir(i, "claude", @"tasks\" + id, Path.Combine(env.ClaudeDir, "tasks", id));
            foreach (var t in Fs.Files(Path.Combine(env.ClaudeDir, "todos"), id + "*.json")) AddFile(i, "claude", @"todos\" + Path.GetFileName(t), t);
            // Разрешения и доверие к папке — чтобы на новом ПК не спрашивали заново
            if (i.ProjectCwd != null && claudeJson["projects"] is JObject ps)
            {
                var p = ps.Properties().FirstOrDefault(x => PathMapper.Norm(x.Name).Equals(PathMapper.Norm(i.ProjectCwd), StringComparison.OrdinalIgnoreCase));
                if (p?.Value is JObject po)
                {
                    var keep = new JObject();
                    foreach (var k in ProjectKeys) if (po[k] != null) keep[k] = po[k].DeepClone();
                    i.Payload = new JObject { ["projectSettings"] = keep };
                }
            }
        }

        /// <summary>Запоминает, из какого пути получилось имя папки проекта: на новом ПК его придётся построить заново.</summary>
        static void SetProject(Item i, string dir, IEnumerable<string> candidates)
        {
            i.ProjectDir = Path.GetFileName(dir);
            i.ProjectCwd = candidates.FirstOrDefault(c =>
            {
                if (string.IsNullOrEmpty(c)) return false;
                var s = Env.Slug(c);
                return s.Length <= Env.MaxSlug ? s.Equals(i.ProjectDir, StringComparison.OrdinalIgnoreCase)
                                               : i.ProjectDir.StartsWith(s.Substring(0, Env.MaxSlug), StringComparison.OrdinalIgnoreCase);
            });
        }

        void Cli()
        {
            foreach (var t in transcripts)
            {
                var info = Peek(t.Value);
                if (!info.HasTalk) continue; // пустая служебная запись
                var i = Add(Kinds.Cli, t.Key, info.Title ?? "Без названия", info.Cwd);
                i.Cwd = info.Cwd;
                i.Time = Ms(Fs.MTime(t.Value));
                Transcript(i, t.Key, t.Value, info.Cwd);
            }
        }

        class PeekInfo { public string Cwd, Title; public bool HasTalk; }

        static string HeadCwd(string file) => Peek(file).Cwd;

        /// <summary>Читает только начало и конец стенограммы: файлы бывают по сотне мегабайт.</summary>
        static PeekInfo Peek(string file)
        {
            const int Part = 512 * 1024;
            var r = new PeekInfo();
            string prompt = null, title = null;
            try
            {
                using (var s = Fs.OpenShared(file))
                {
                    var chunks = new List<string> { ReadAt(s, 0, Part) };
                    if (s.Length > Part) chunks.Add(ReadAt(s, Math.Max(Part, s.Length - Part), Part));
                    foreach (var line in chunks.SelectMany(c => c.Split('\n')))
                    {
                        if (line.Length < 2 || line[0] != '{') continue;
                        JObject j;
                        try { j = Js.Parse(line) as JObject; } catch (JsonException) { continue; }
                        if (j == null) continue;
                        r.Cwd = r.Cwd ?? j.Str("cwd");
                        var type = j.Str("type");
                        if (type == "user" || type == "assistant") r.HasTalk = true;
                        if (type == "custom-title") title = j.Str("customTitle") ?? title;
                        else if (type == "ai-title") title = title ?? j.Str("aiTitle");
                        else if (type == "summary") title = title ?? j.Str("summary");
                        else if (type == "user" && prompt == null && (bool?)(j["isMeta"] as JValue) != true) prompt = UserText(j["message"]);
                    }
                }
            }
            catch (Exception e) when (Fs.IsIo(e)) { }
            r.Title = Short(title ?? prompt);
            return r;
        }
        public static string Short(string t)
        {
            if (string.IsNullOrWhiteSpace(t)) return null;
            t = System.Text.RegularExpressions.Regex.Replace(t, @"\s+", " ").Trim();
            return t.Length > 90 ? t.Substring(0, 90) + "…" : t;
        }
        static string ReadAt(Stream s, long pos, int max)
        {
            s.Position = pos;
            var b = new byte[(int)Math.Min(max, s.Length - pos)];
            int n = 0, k;
            while (n < b.Length && (k = s.Read(b, n, b.Length - n)) > 0) n += k;
            return Encoding.UTF8.GetString(b, 0, n);
        }
        static string UserText(JToken msg)
        {
            var c = (msg as JObject)?["content"];
            var t = c is JArray a ? a.Select(x => x.Str("text")).FirstOrDefault(x => x != null && !x.TrimStart().StartsWith("<")) : c?.Type == JTokenType.String ? (string)c : null;
            return string.IsNullOrWhiteSpace(t) || t.TrimStart().StartsWith("<") ? null : t;
        }

        void Cowork()
        {
            foreach (var dir in Scopes("local-agent-mode-sessions"))
            {
                foreach (var f in Fs.Files(dir, "local_*.json"))
                {
                    var j = Js.TryLoad(f);
                    if (j == null) continue;
                    var i = Add(Kinds.Cowork, Path.GetFileNameWithoutExtension(f), j.Str("title") ?? j.Str("initialMessage") ?? "Без названия", "Cowork");
                    i.Cwd = j.Str("cwd");
                    i.Time = Math.Max(j.Num("lastActivityAt"), j.Num("createdAt"));
                    AddFile(i, "cowork", Path.GetFileName(f), f);
                    AddDir(i, "cowork", i.Id, Path.Combine(dir, i.Id));
                }
                AddDirItem(Kinds.Memory, "cowork-memory", "Память Cowork", "cowork", "memory", Path.Combine(dir, "memory"));
            }
        }

        void AddDirItem(string kind, string id, string title, string bas, string rel, string path)
        {
            if (Fs.DirExists(path) && Fs.Walk(path).Any()) AddDir(Add(kind, id, title, path), bas, rel, path);
        }

        // ---------- остальное ----------

        void Memory()
        {
            foreach (var d in Fs.SubDirs(Path.Combine(env.ClaudeDir, "projects")))
            {
                var mem = Path.Combine(d, "memory");
                if (!Fs.Walk(mem).Any()) continue;
                var name = Path.GetFileName(d);
                var owner = items.FirstOrDefault(x => x.ProjectDir == name && x.ProjectCwd != null);
                var i = Add(Kinds.Memory, name, owner == null ? name : IsScratch(owner.ProjectCwd) ? owner.Title : Path.GetFileName(PathMapper.Norm(owner.ProjectCwd)),
                    string.Join(", ", Fs.Walk(mem).Select(Path.GetFileName).Take(4)));
                i.ProjectDir = name;
                i.ProjectCwd = owner?.ProjectCwd;
                if (i.ProjectCwd == null && claudeJson["projects"] is JObject ps) SetProject(i, d, ps.Properties().Select(p => p.Name.Replace('/', '\\')));
                AddDir(i, "project", "memory", mem);
            }
        }

        void Skills()
        {
            foreach (var d in Fs.SubDirs(Path.Combine(env.ClaudeDir, "skills")))
            {
                var name = Path.GetFileName(d);
                AddDir(Add(Kinds.Skill, name, name, Description(Path.Combine(d, "SKILL.md")) ?? "Скилл"), "claude", @"skills\" + name, d);
            }
        }

        public static string Description(string md)
        {
            if (!Fs.FileExists(md)) return null;
            foreach (var l in Fs.ReadText(md).Split('\n').Take(40))
                if (l.StartsWith("description:"))
                {
                    var t = l.Substring(12).Trim().Trim('"', '\'');
                    return t.Length > 160 ? t.Substring(0, 160) + "…" : t.Length > 1 ? t : null;
                }
            return null;
        }

        void Commands()
        {
            foreach (var k in CommandDirs)
                foreach (var f in Fs.Walk(Path.Combine(env.ClaudeDir, k)))
                {
                    var p = Path.Combine(env.ClaudeDir, k, f);
                    var label = k == "commands" ? "Команда" : k == "agents" ? "Агент" : k == "workflows" ? "Сценарий" : "Стиль ответа";
                    AddFile(Add(Kinds.Command, k + "\\" + f, Path.ChangeExtension(f, null), label), "claude", k + "\\" + f, p);
                }
        }

        void Plugins()
        {
            var root = Path.Combine(env.ClaudeDir, "plugins");
            var installed = Js.TryLoad(Path.Combine(root, "installed_plugins.json"))?["plugins"] as JObject;
            var known = Js.TryLoad(Path.Combine(root, "known_marketplaces.json"));
            if ((installed == null || !installed.HasValues) && (known == null || !known.HasValues)) return;
            var i = Add(Kinds.Plugin, "plugins", "Установленные плагины и маркетплейсы",
                string.Join(", ", (installed ?? new JObject()).Properties().Select(p => p.Name.Split('@')[0]).Concat((known ?? new JObject()).Properties().Select(p => p.Name)).Distinct().Take(8)));
            foreach (var f in new[] { "installed_plugins.json", "known_marketplaces.json", "config.json" }) AddFile(i, "claude", @"plugins\" + f, Path.Combine(root, f));
            foreach (var d in new[] { "cache", "marketplaces", "repos", "data" }) AddDir(i, "claude", @"plugins\" + d, Path.Combine(root, d));
        }

        void Mcp()
        {
            void Servers(JToken set, string scope, string where, string cwd)
            {
                if (!(set is JObject o)) return;
                foreach (var p in o.Properties())
                {
                    if (!(p.Value is JObject cfg)) continue;
                    var i = Add(Kinds.Mcp, scope + ":" + cwd + ":" + p.Name, p.Name, where);
                    i.Sensitive = cfg["env"] is JObject e && e.HasValues || cfg["headers"] is JObject h && h.HasValues;
                    if (i.Sensitive) i.Detail += " · внутри есть ключи доступа";
                    if (Connectors.PortOf(cfg.Str("url")) > 0) { i.Optional = true; i.Detail += " · открыт с другого ПК, работает только здесь"; }
                    i.Cwd = cwd;
                    i.Payload = new JObject { ["scope"] = scope, ["name"] = p.Name, ["cwd"] = cwd, ["config"] = cfg.DeepClone() };
                }
            }
            Servers(claudeJson["mcpServers"], "user", "Claude Code, для всех проектов", null);
            if (claudeJson["projects"] is JObject ps)
                foreach (var p in ps.Properties()) Servers((p.Value as JObject)?["mcpServers"], "project", "Проект " + p.Name, p.Name.Replace('/', '\\'));
            if (env.DataRoot != null) Servers(Js.TryLoad(Path.Combine(env.DataRoot, "claude_desktop_config.json"))?["mcpServers"], "desktop", "Приложение Claude", null);
        }

        void Extensions()
        {
            if (env.DataRoot == null) return;
            var reg = Js.TryLoad(Path.Combine(env.DataRoot, "extensions-installations.json"))?["extensions"] as JObject;
            foreach (var d in Fs.SubDirs(Path.Combine(env.DataRoot, "Claude Extensions")))
            {
                var id = Path.GetFileName(d);
                var m = Js.TryLoad(Path.Combine(d, "manifest.json"));
                var i = Add(Kinds.Extension, id, m.Str("display_name") ?? m.Str("name") ?? id, m.Str("description"));
                AddDir(i, "data", @"Claude Extensions\" + id, d);
                AddFile(i, "data", @"Claude Extensions Settings\" + id + ".json", Path.Combine(env.DataRoot, "Claude Extensions Settings", id + ".json"));
                i.Sensitive = i.Sources.Count > 1;
                if (reg?[id] is JObject r) i.Payload = new JObject { ["extension"] = r.DeepClone() };
            }
        }

        void Settings()
        {
            var titles = new Dictionary<string, string> {
                ["settings.json"] = "Настройки Claude Code", ["settings.local.json"] = "Локальные настройки Claude Code", ["CLAUDE.md"] = "Личные инструкции (CLAUDE.md)",
                ["keybindings.json"] = "Горячие клавиши", ["history.jsonl"] = "История введённых запросов", ["hooks"] = "Хуки", ["rules"] = "Правила", ["plans"] = "Планы",
                ["themes"] = "Темы", ["agent-memory"] = "Память агентов" };
            foreach (var f in SettingsFiles)
            {
                var p = Path.Combine(env.ClaudeDir, f);
                if (!Fs.FileExists(p)) continue;
                var i = Add(Kinds.Settings, f, titles[f], f);
                if (f.StartsWith("settings") && Js.TryLoad(p)?["env"] is JObject e && e.HasValues) { i.Sensitive = true; i.Detail += " · может содержать ключи доступа"; }
                AddFile(i, "claude", f, p);
            }
            foreach (var d in SettingsDirs) AddDirItem(Kinds.Settings, d, titles[d], "claude", d, Path.Combine(env.ClaudeDir, d));
            // Скрипты, лежащие прямо в .claude (например, строка состояния)
            foreach (var f in Fs.Files(env.ClaudeDir).Where(x => new[] { ".sh", ".ps1", ".py", ".js", ".mjs", ".cmd", ".bat" }.Contains(Path.GetExtension(x).ToLowerInvariant())))
                AddFile(Add(Kinds.Settings, Path.GetFileName(f), Path.GetFileName(f), "Скрипт из папки .claude"), "claude", Path.GetFileName(f), f);

            if (env.DataRoot == null) return;
            if (Js.TryLoad(Path.Combine(env.DataRoot, "claude_desktop_config.json"))?["preferences"]?["epitaxyPrefs"] is JObject ep)
            {
                var keep = new JObject();
                foreach (var k in SidebarKeys) if (ep[k] != null) keep[k] = ep[k].DeepClone();
                if (keep.HasValues) Add(Kinds.Settings, "sidebar", "Группы и закреплённые сессии", "Боковая панель приложения").Payload = new JObject { ["sidebar"] = keep };
            }
        }

        void Schedules()
        {
            var dirs = Path.Combine(env.ClaudeDir, "scheduled-tasks");
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var pair in new[] { new[] { "claude-code-sessions", "sess" }, new[] { "local-agent-mode-sessions", "cowork" } })
                foreach (var scope in Scopes(pair[0]))
                    if (Js.TryLoad(Path.Combine(scope, "scheduled-tasks.json"))?["scheduledTasks"] is JArray a)
                        foreach (var t in a.OfType<JObject>())
                        {
                            var id = t.Str("id");
                            if (id == null) continue;
                            var i = Add(Kinds.Schedule, pair[1] + ":" + id, t.Str("title") ?? t.Str("name") ?? id, t.Str("cronExpression") ?? t.Str("description") ?? "Задача по расписанию");
                            i.Payload = new JObject { ["scope"] = pair[1], ["task"] = t.DeepClone() };
                            if (id.IndexOfAny(Path.GetInvalidFileNameChars()) < 0) { AddDir(i, "claude", @"scheduled-tasks\" + id, Path.Combine(dirs, id)); seen.Add(id); }
                        }
            foreach (var d in Fs.SubDirs(dirs).Where(d => !seen.Contains(Path.GetFileName(d))))
                AddDirItem(Kinds.Schedule, Path.GetFileName(d), Path.GetFileName(d), "claude", @"scheduled-tasks\" + Path.GetFileName(d), d);
        }

        /// <summary>Папки проектов предлагаем, но не отмечаем: в них может быть много гигабайт.</summary>
        void ProjectFolders()
        {
            foreach (var c in items.Where(i => Kinds.IsSession(i.Kind) && i.Cwd != null && i.Cwd.Length > 3 && i.Cwd[1] == ':' && !IsScratch(i.Cwd))
                         .Select(i => PathMapper.Norm(i.Cwd)).Distinct(StringComparer.OrdinalIgnoreCase).ToList())
                if (Fs.DirExists(c) && !c.Equals(PathMapper.Norm(env.Home), StringComparison.OrdinalIgnoreCase)) items.Add(MakeFolder(c, false));
        }
    }
}

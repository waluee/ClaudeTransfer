using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace ClaudeTransfer.Core
{
    /// <summary>Файловые операции с поддержкой путей длиннее 260 символов.</summary>
    public static class Fs
    {
        public static string Long(string p)
        {
            if (p.StartsWith(@"\\?\")) return p;
            p = Path.GetFullPath(p);
            return p.StartsWith(@"\\") ? @"\\?\UNC\" + p.Substring(2) : @"\\?\" + p;
        }
        public static bool FileExists(string p) => !string.IsNullOrEmpty(p) && File.Exists(Long(p));
        public static bool DirExists(string p) => !string.IsNullOrEmpty(p) && Directory.Exists(Long(p));
        public static void MkDir(string p) => Directory.CreateDirectory(Long(p));
        public static DateTime MTime(string p) => File.GetLastWriteTimeUtc(Long(p));

        /// <summary>Открывает файл, даже если его сейчас пишет Claude.</summary>
        public static FileStream OpenShared(string p) =>
            new FileStream(Long(p), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16);

        public static string ReadText(string p)
        {
            using (var r = new StreamReader(OpenShared(p), Encoding.UTF8)) return r.ReadToEnd();
        }

        public static IEnumerable<string> SubDirs(string p)
        {
            if (!DirExists(p)) return new string[0];
            try { return Directory.GetDirectories(Long(p)).Select(x => Path.Combine(p, Path.GetFileName(x))).ToArray(); }
            catch (Exception e) when (IsIo(e)) { return new string[0]; }
        }
        public static IEnumerable<string> Files(string p, string mask = "*")
        {
            if (!DirExists(p)) return new string[0];
            try { return Directory.GetFiles(Long(p), mask).Select(x => Path.Combine(p, Path.GetFileName(x))).ToArray(); }
            catch (Exception e) when (IsIo(e)) { return new string[0]; }
        }

        /// <summary>Все файлы папки (относительные пути). Вложенные ссылки не обходятся, чтобы не зациклиться.</summary>
        public static IEnumerable<string> Walk(string root, Func<string, bool> skip = null)
        {
            var stack = new Stack<string>();
            stack.Push("");
            while (stack.Count > 0)
            {
                var rel = stack.Pop();
                var dir = rel == "" ? root : Path.Combine(root, rel);
                foreach (var f in Files(dir)) yield return Path.Combine(rel, Path.GetFileName(f));
                foreach (var d in SubDirs(dir))
                {
                    if (skip != null && skip(d)) continue;
                    bool link;
                    try { link = (File.GetAttributes(Long(d)) & FileAttributes.ReparsePoint) != 0; }
                    catch (Exception e) when (IsIo(e)) { continue; }
                    if (!link) stack.Push(Path.Combine(rel, Path.GetFileName(d)));
                }
            }
        }

        public static bool IsIo(Exception e) => e is IOException || e is UnauthorizedAccessException || e is System.Security.SecurityException;

        /// <summary>Запись через временный файл: при сбое старый файл остаётся целым.</summary>
        public static void WriteAtomic(string path, Action<Stream> write, DateTime? mtimeUtc = null)
        {
            MkDir(Path.GetDirectoryName(path));
            var target = Long(path);
            var tmp = target + ".cttmp";
            try
            {
                using (var s = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16)) write(s);
                if (mtimeUtc != null) File.SetLastWriteTimeUtc(tmp, mtimeUtc.Value);
                if (File.Exists(target))
                {
                    var a = File.GetAttributes(target);
                    if ((a & FileAttributes.ReadOnly) != 0) File.SetAttributes(target, a & ~FileAttributes.ReadOnly);
                    File.Delete(target);
                }
                File.Move(tmp, target);
            }
            finally { if (File.Exists(tmp)) File.Delete(tmp); }
        }
        public static void WriteText(string path, string text, DateTime? mtimeUtc = null)
        {
            var b = new UTF8Encoding(false).GetBytes(text);
            WriteAtomic(path, s => s.Write(b, 0, b.Length), mtimeUtc);
        }

        public static string Size(long b)
        {
            if (b < 1024) return b + " Б";
            string[] u = { "КБ", "МБ", "ГБ", "ТБ" };
            double v = b; int i = -1;
            do { v /= 1024; i++; } while (v >= 1024 && i < u.Length - 1);
            return v.ToString(v < 10 ? "0.0" : "0") + " " + u[i];
        }
    }

    public static class Js
    {
        static readonly JsonSerializerSettings Settings = new JsonSerializerSettings { DateParseHandling = DateParseHandling.None };

        public static JToken Parse(string text) => JsonConvert.DeserializeObject<JToken>(text, Settings);
        public static JObject Load(string path) => Parse(Fs.ReadText(path)) as JObject ?? throw new InvalidDataException("Ожидался объект JSON: " + path);
        public static JObject TryLoad(string path)
        {
            if (!Fs.FileExists(path)) return null;
            try { return Load(path); }
            catch (Exception e) when (e is JsonException || e is InvalidDataException || Fs.IsIo(e)) { return null; }
        }
        public static string Str(this JToken o, string key) => (o as JObject)?[key] is JValue v && v.Type == JTokenType.String ? (string)v : null;
        public static long Num(this JToken o, string key) =>
            (o as JObject)?[key] is JValue v && (v.Type == JTokenType.Integer || v.Type == JTokenType.Float) ? Convert.ToInt64(v.Value) : 0;

        public static JToken MapStrings(JToken t, Func<string, string> f)
        {
            switch (t)
            {
                case JObject o:
                    var r = new JObject();
                    foreach (var p in o.Properties()) r[f(p.Name)] = MapStrings(p.Value, f);
                    return r;
                case JArray a: return new JArray(a.Select(x => MapStrings(x, f)));
                case JValue v when v.Type == JTokenType.String: return new JValue(f((string)v));
                default: return t.DeepClone();
            }
        }

        /// <summary>Добавляет в target недостающее из source; при overwrite значения source важнее. Массивы объединяются.</summary>
        public static bool Merge(JObject target, JObject source, bool overwrite)
        {
            bool changed = false;
            foreach (var p in source.Properties())
            {
                var cur = target[p.Name];
                if (cur == null || cur.Type == JTokenType.Null) { target[p.Name] = p.Value.DeepClone(); changed = true; }
                else if (cur is JObject co && p.Value is JObject so) changed |= Merge(co, so, overwrite);
                else if (cur is JArray ca && p.Value is JArray sa)
                {
                    foreach (var x in sa)
                        if (!ca.Any(y => JToken.DeepEquals(x, y))) { ca.Add(x.DeepClone()); changed = true; }
                }
                else if (overwrite && !JToken.DeepEquals(cur, p.Value)) { target[p.Name] = p.Value.DeepClone(); changed = true; }
            }
            return changed;
        }
    }

    /// <summary>Замена путей старого ПК на пути нового.</summary>
    public class PathMapper
    {
        readonly List<KeyValuePair<string, string>> rules = new List<KeyValuePair<string, string>>();
        Regex embedded;

        public static string Norm(string p) => p.Replace('/', '\\').TrimEnd('\\');

        public void Add(string from, string to)
        {
            if (string.IsNullOrWhiteSpace(from) || string.IsNullOrWhiteSpace(to)) return;
            from = Norm(from); to = Norm(to);
            if (rules.Any(r => r.Key.Equals(from, StringComparison.OrdinalIgnoreCase))) return; // первое правило важнее
            rules.Add(new KeyValuePair<string, string>(from, to));
            rules.Sort((a, b) => b.Key.Length.CompareTo(a.Key.Length));
            embedded = null;
        }

        public void AddFirst(string from, string to)
        {
            from = Norm(from);
            rules.RemoveAll(r => r.Key.Equals(from, StringComparison.OrdinalIgnoreCase));
            Add(from, to);
        }

        /// <summary>Заменяет путь, если строка с него начинается. Стиль слэшей сохраняется.</summary>
        public string Map(string s)
        {
            if (string.IsNullOrEmpty(s) || s.Length < 2) return s;
            var n = s.Replace('/', '\\');
            foreach (var r in rules)
            {
                if (!n.StartsWith(r.Key, StringComparison.OrdinalIgnoreCase)) continue;
                if (n.Length > r.Key.Length && n[r.Key.Length] != '\\') continue;
                bool fwd = s.IndexOf('/') >= 0 && s.IndexOf('\\') < 0;
                var res = (fwd ? r.Value.Replace('\\', '/') : r.Value) + s.Substring(r.Key.Length);
                return res.EndsWith(":") ? res + (fwd ? "/" : "\\") : res;
            }
            return s;
        }

        /// <summary>Заменяет пути в любом месте строки — для команд в настройках и коннекторах.</summary>
        public string MapEmbedded(string s)
        {
            if (string.IsNullOrEmpty(s) || rules.Count == 0) return s;
            if (embedded == null)
                embedded = new Regex("(?<![A-Za-z0-9])(?:" + string.Join("|", rules.Select(r => string.Join(@"(?:\\{1,2}|/)", r.Key.Split('\\').Select(Regex.Escape)))) +
                                     @")(?=[\\/""'\s;,)]|$)", RegexOptions.IgnoreCase);
            return embedded.Replace(s, m => m.Value.Contains(@"\\")
                ? Map(m.Value.Replace(@"\\", @"\")).Replace(@"\", @"\\") : Map(m.Value)); // в JSON и TOML слэши удвоены
        }

        static readonly Regex CwdField = new Regex("\"cwd\":\"((?:[^\"\\\\]|\\\\.)*)\"", RegexOptions.Compiled);

        /// <summary>Меняет рабочую папку в строке стенограммы. Текст переписки не затрагивается.</summary>
        public string MapTranscriptLine(string line)
        {
            if (line.IndexOf("\"cwd\":\"", StringComparison.Ordinal) < 0) return line;
            return CwdField.Replace(line, m =>
            {
                string old;
                try { old = (string)Js.Parse("\"" + m.Groups[1].Value + "\""); } catch (JsonException) { return m.Value; }
                var neu = Map(old);
                return neu == old ? m.Value : "\"cwd\":" + JsonConvert.ToString(neu);
            });
        }
    }

    /// <summary>Где на этом ПК лежат данные Claude.</summary>
    public class Env
    {
        public string CodexDir, AgentsDir;
        public List<string> CodexDirs = new List<string>();
        public bool HasCodex => IsCodexDir(CodexDir);
        public string Home, ClaudeDir, ClaudeJson, DataRoot, RoamingClaude, Account, Org;

        public string SessionsDir => HasAccount ? Path.Combine(DataRoot, "claude-code-sessions", Account, Org) : null;
        public string CoworkDir => HasAccount ? Path.Combine(DataRoot, "local-agent-mode-sessions", Account, Org) : null;
        public bool HasDesktop => DataRoot != null;
        public bool HasAccount => DataRoot != null && Account != null && Org != null;

        // Все найденные варианты — от самого вероятного к менее вероятным
        public List<string> DataRoots = new List<string>(), ClaudeDirs = new List<string>();

        /// <summary>Похоже ли это на папку данных приложения Claude.</summary>
        public static bool IsDataRoot(string p) =>
            Fs.DirExists(Path.Combine(p, "claude-code-sessions")) || Fs.DirExists(Path.Combine(p, "local-agent-mode-sessions")) ||
            Fs.FileExists(Path.Combine(p, "claude_desktop_config.json")) ||
            Fs.FileExists(Path.Combine(p, "config.json")) && Fs.DirExists(Path.Combine(p, "Local Storage"));

        /// <summary>Похоже ли это на папку Claude Code (.claude).</summary>
        public static bool IsClaudeDir(string p) =>
            Fs.DirExists(Path.Combine(p, "projects")) || Fs.FileExists(Path.Combine(p, "settings.json")) || Fs.DirExists(Path.Combine(p, "skills"));

        /// <summary>Похоже ли это на папку Codex (.codex), где лежат и сессии приложения ChatGPT.</summary>
        public static bool IsCodexDir(string p) =>
            Fs.DirExists(Path.Combine(p, "sessions")) || Fs.DirExists(Path.Combine(p, "archived_sessions")) || Fs.FileExists(Path.Combine(p, "config.toml")) || Fs.FileExists(Path.Combine(p, "auth.json"));

        /// <summary>Человек мог указать папку уровнем выше: ищем подходящую внутри, до пяти уровней.</summary>
        public static string FindInside(string picked, Func<string, bool> test)
        {
            var level = new List<string> { PathMapper.Norm(picked) };
            for (int d = 0; d < 6 && level.Count > 0 && level.Count < 5000; d++)
            {
                var hit = level.Where(test).OrderByDescending(Freshness).FirstOrDefault();
                if (hit != null) return hit;
                level = level.SelectMany(Fs.SubDirs).ToList();
            }
            return null;
        }

        static DateTime Freshness(string root) =>
            new[] { "config.json", "claude_desktop_config.json", "claude-code-sessions", "history.jsonl", "projects", "sessions", "config.toml" }.Select(n => Path.Combine(root, n))
                .Where(p => Fs.FileExists(p) || Fs.DirExists(p)).Select(Fs.MTime).DefaultIfEmpty(DateTime.MinValue).Max();

        static IEnumerable<string> Named(string dir, string word = "claude") =>
            Fs.SubDirs(dir).Where(d => Path.GetFileName(d).IndexOf(word, StringComparison.OrdinalIgnoreCase) >= 0);

        /// <summary>Сама находит данные Claude. home/data/claudeDir задаются, если место выбрано вручную.</summary>
        public static Env Detect(string home = null, string data = null, string claudeDir = null, string codexDir = null)
        {
            bool real = home == null;
            var e = new Env { Home = home ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) };
            var local = real ? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData) : Path.Combine(e.Home, @"AppData\Local");
            var roaming = real ? Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData) : Path.Combine(e.Home, @"AppData\Roaming");
            e.RoamingClaude = Path.Combine(roaming, "Claude");

            // --- Claude Code: переменная CLAUDE_CONFIG_DIR, ~/.claude, ~/.claude-*, ~/.config/claude
            var std = Path.Combine(e.Home, ".claude");
            var dirs = new List<string>();
            var cfg = real ? Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR") : null;
            if (!string.IsNullOrWhiteSpace(cfg)) dirs.Add(PathMapper.Norm(cfg));
            dirs.Add(std);
            dirs.AddRange(Named(e.Home).Where(d => Path.GetFileName(d).StartsWith(".")).OrderByDescending(Freshness));
            dirs.AddRange(Named(Path.Combine(e.Home, ".config")));
            e.ClaudeDirs = dirs.Distinct(StringComparer.OrdinalIgnoreCase).Where(IsClaudeDir).ToList();
            e.ClaudeDir = claudeDir ?? (!string.IsNullOrWhiteSpace(cfg) ? PathMapper.Norm(cfg) : e.ClaudeDirs.FirstOrDefault() ?? std);
            if (claudeDir != null && !e.ClaudeDirs.Contains(claudeDir, StringComparer.OrdinalIgnoreCase)) e.ClaudeDirs.Insert(0, claudeDir);
            e.ClaudeJson = e.ClaudeDir.Equals(std, StringComparison.OrdinalIgnoreCase) ? Path.Combine(e.Home, ".claude.json") : Path.Combine(e.ClaudeDir, ".claude.json");

            // --- Codex и ChatGPT: переменная CODEX_HOME, ~/.codex, ~/.codex-*, ~/.config/codex
            var stdX = Path.Combine(e.Home, ".codex");
            var cx = new List<string>();
            var cfgX = real ? Environment.GetEnvironmentVariable("CODEX_HOME") : null;
            if (!string.IsNullOrWhiteSpace(cfgX)) cx.Add(PathMapper.Norm(cfgX));
            cx.Add(stdX);
            cx.AddRange(Named(e.Home, "codex").Where(d => Path.GetFileName(d).StartsWith(".")).OrderByDescending(Freshness));
            cx.AddRange(Named(Path.Combine(e.Home, ".config"), "codex"));
            e.CodexDirs = cx.Distinct(StringComparer.OrdinalIgnoreCase).Where(IsCodexDir).ToList();
            e.CodexDir = codexDir ?? (!string.IsNullOrWhiteSpace(cfgX) ? PathMapper.Norm(cfgX) : e.CodexDirs.FirstOrDefault() ?? stdX);
            if (codexDir != null && !e.CodexDirs.Contains(codexDir, StringComparer.OrdinalIgnoreCase)) e.CodexDirs.Insert(0, codexDir);
            e.AgentsDir = Path.Combine(e.Home, ".agents");

            // --- Приложение: Claude-Data, пакет Microsoft Store, обычный установщик и любые папки с «claude» в имени
            var roots = new List<string>();
            foreach (var top in Named(local).Concat(Named(roaming))) { roots.Add(top); roots.AddRange(Fs.SubDirs(top)); }
            foreach (var pkg in Named(Path.Combine(local, "Packages")))
                foreach (var sub in new[] { @"LocalCache\Roaming", @"LocalCache\Local", @"RoamingState", @"LocalState" })
                    foreach (var d in Named(Path.Combine(pkg, sub))) { roots.Add(d); roots.AddRange(Fs.SubDirs(d)); }
            // Рабочей считаем папку, в которую Claude писал последней
            e.DataRoots = roots.Distinct(StringComparer.OrdinalIgnoreCase).Where(IsDataRoot).OrderByDescending(Freshness).ToList();
            e.DataRoot = data ?? e.DataRoots.FirstOrDefault();
            if (data != null && !e.DataRoots.Contains(data, StringComparer.OrdinalIgnoreCase)) e.DataRoots.Insert(0, data);
            if (e.DataRoot == null) return e;

            var j = Js.TryLoad(Path.Combine(e.DataRoot, "config.json"));
            string a = j.Str("lastKnownAccountUuid"), o = j.Str("lastActiveOrgUuid");
            if (!IsId(a) || !IsId(o))
            {
                a = o = null;
                var best = Fs.SubDirs(Path.Combine(e.DataRoot, "claude-code-sessions")).Where(x => IsId(Path.GetFileName(x)))
                    .SelectMany(Fs.SubDirs).Where(x => IsId(Path.GetFileName(x)))
                    .OrderByDescending(x => Directory.GetLastWriteTimeUtc(Fs.Long(x))).FirstOrDefault();
                if (best != null) { o = Path.GetFileName(best); a = Path.GetFileName(Path.GetDirectoryName(best)); }
            }
            e.Account = a; e.Org = o;
            return e;
        }

        public static bool IsId(string s) => Guid.TryParse(s, out _);

        /// <summary>Имя папки проекта в ~/.claude/projects — так его строит Claude Code.</summary>
        public static string Slug(string cwd) => Regex.Replace(cwd, "[^a-zA-Z0-9]", "-");
        public const int MaxSlug = 200; // длиннее — Claude Code добавляет хеш
    }

    public static class Apps
    {
        public const string Claude = "claude", Gpt = "gpt";
        public static string Title(string a) => a == Gpt ? "ChatGPT" : "Claude";
        public static string Other(string a) => a == Gpt ? Claude : Gpt;
    }

    public static class Kinds
    {
        public const string Codex = "codex", Chat = "chat", Desktop = "desktop", Cli = "cli", Cowork = "cowork", Memory = "memory", Skill = "skill", Command = "command",
            Plugin = "plugin", Mcp = "mcp", Extension = "extension", Settings = "settings", Schedule = "schedule", Folder = "folder";

        public static readonly string[] Order = { Desktop, Cli, Cowork, Codex, Chat, Memory, Skill, Mcp, Extension, Plugin, Command, Settings, Schedule, Folder };
        public static bool IsSession(string k) => k == Desktop || k == Cli || k == Cowork || k == Codex || k == Chat;

        public static string Title(string k)
        {
            switch (k)
            {
                case Codex: return "Сессии ChatGPT";
                case Chat: return "Чаты";
                case Desktop: return "Сессии приложения";
                case Cli: return "Сессии терминала";
                case Cowork: return "Задачи Cowork";
                case Memory: return "Память проектов";
                case Skill: return "Скиллы";
                case Command: return "Команды и агенты";
                case Plugin: return "Плагины";
                case Mcp: return "Коннекторы (MCP)";
                case Extension: return "Расширения";
                case Settings: return "Настройки";
                case Schedule: return "Расписания";
                case Folder: return "Папки с файлами";
                default: return k;
            }
        }
    }

    /// <summary>Один выбираемый объект: сессия, скилл, коннектор…</summary>
    public class Item
    {
        /// <summary>Чьи это данные. null — ничьи: обычная папка или архив прежних версий (Claude).</summary>
        public string App;
        public bool Packed;
        public string Kind, Id, Title, Detail, Cwd, ProjectDir, ProjectCwd;
        public long Time, Bytes;
        public bool Sensitive, Optional;
        public JObject Payload;
        public int Index;
        /// <summary>Только для облака: где сессия лежала сначала и с какого ПК пришла эта версия.</summary>
        public string Origin, Device;
        /// <summary>Версии, которые уже сохранены отдельными копиями: их можно заменить этой.</summary>
        public List<string> Over;
        [JsonIgnore] public List<Source> Sources = new List<Source>();
    }

    /// <summary>Файл или папка на диске, входящие в объект. Base — куда это класть при импорте.</summary>
    public class Source
    {
        public string Base, Rel, Path;
        public bool IsDir;
        /// <summary>Без окружений и загруженных библиотек: на другом ПК они не работают.</summary>
        public bool Lean;
    }

    public class Manifest
    {
        public const string AppName = "ClaudeTransfer";
        public const int Version = 2; // 2 — добавлены данные ChatGPT
        public string App = AppName;
        public int FormatVersion = 1;
        public string CreatedAt, Home, CodexDir, ClaudeDir, DataRoot, RoamingClaude, Account, Org;
        public List<string> Scopes = new List<string>();
        public List<Item> Items = new List<Item>();
    }

    public class Progress
    {
        public double Fraction; public string Text;
    }

    public class Report
    {
        public int Done, Skipped, Files, Converted;
        public long Bytes;
        public string Backup;
        public List<string> Warnings = new List<string>();
        /// <summary>То, чему нет соответствия в другой программе.</summary>
        public List<string> NoAnalog = new List<string>();
        /// <summary>Коннекторы, которые пока не запустятся: нет папки сервера или его окружения.</summary>
        public List<string> NotReady = new List<string>();
        public List<string> SkippedTitles = new List<string>();
    }
}

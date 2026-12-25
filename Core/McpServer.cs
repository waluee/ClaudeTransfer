using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;

namespace ClaudeTransfer.Core
{
    /// <summary>
    /// Локальный сервер коннектора: где лежит его папка и запустится ли он на этом ПК.
    /// В настройках коннектора есть только команда запуска, сама программа лежит отдельно.
    /// </summary>
    public static class McpServer
    {
        const RegexOptions I = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
        static readonly HashSet<string> Scripts = Set(".py", ".pyw", ".pyz", ".js", ".mjs", ".cjs", ".ts", ".mts", ".ps1", ".cmd", ".bat", ".sh", ".jar", ".dll", ".rb", ".php", ".csx", ".csproj");
        /// <summary>Программы, которые запускают сервер, но сами к нему не относятся.</summary>
        static readonly Regex Runtime = new Regex(@"^(pythonw?[\d.]*|py|node|deno|bunx?|uvx?|np[mx]|pnpm|yarn|poetry|pdm|hatch|javaw?|dotnet|ruby|php|perl|pwsh|powershell|cmd|bash|sh|docker|podman)(\.exe|\.cmd|\.bat)?$", I);
        /// <summary>У этих программ папка сервера задаётся ключом. У других такой ключ может означать папку с данными.</summary>
        static readonly Regex Runner = new Regex(@"^(uv|npm|pnpm|yarn|bun|dotnet|poetry|pdm|hatch)(\.exe|\.cmd)?$", I);
        static readonly HashSet<string> DirFlags = Set("--directory", "--project", "--prefix", "--cwd", "--dir", "-C");
        static readonly HashSet<string> Inner = Set("server", "src", "dist", "build", "out", "bin", "lib", "app"); // сам проект лежит уровнем выше
        static readonly string[] Marks = { ".git", "package.json", "pyproject.toml", "requirements.txt", "setup.py", "uv.lock", "Cargo.toml", "go.mod" };
        static HashSet<string> Set(params string[] s) => new HashSet<string>(s, StringComparer.OrdinalIgnoreCase);

        class Ref { public string Path; public bool Dir, Tool; }

        // ---------- что запускает коннектор ----------

        static string Full(string s)
        {
            if (string.IsNullOrWhiteSpace(s)) return null;
            s = Regex.Replace(s.Trim().Trim('"'), @"\$\{(\w+)\}", m => Environment.GetEnvironmentVariable(m.Groups[1].Value) ?? m.Value);
            s = Environment.ExpandEnvironmentVariables(s);
            if (!Regex.IsMatch(s, @"^[A-Za-z]:[\\/]") || s.IndexOfAny(Path.GetInvalidPathChars()) >= 0 || s.IndexOfAny(new[] { '*', '?' }) >= 0 || s.IndexOf(':', 2) >= 0) return null;
            try { return PathMapper.Norm(Path.GetFullPath(s)); } catch (Exception e) when (e is ArgumentException || e is NotSupportedException || Fs.IsIo(e)) { return null; }
        }

        /// <summary>Пути самой программы сервера. Папки с данными, например у filesystem, сюда не попадают.</summary>
        static List<Ref> Refs(JObject cfg)
        {
            var r = new List<Ref>();
            if (cfg == null || !(cfg.Str("command") is string cmd)) return r;
            var args = (cfg["args"] as JArray)?.Where(x => x.Type == JTokenType.String).Select(x => (string)x).ToList() ?? new List<string>();
            var words = new[] { cmd }.Concat(args).ToList();
            // cmd /c uv … — смотрим на настоящую команду
            int first = Regex.IsMatch(Name(cmd), @"^cmd(\.exe)?$", I) ? words.FindIndex(1, x => !x.StartsWith("/")) : 0;
            bool runner = first >= 0 && Runner.IsMatch(Name(words[first]));

            if (Full(cmd) is string c) r.Add(new Ref { Path = c, Tool = Runtime.IsMatch(Name(c)) });
            if (first > 0 && Full(words[first]) is string c2) r.Add(new Ref { Path = c2, Tool = Runtime.IsMatch(Name(c2)) });
            if (Full(cfg.Str("cwd")) is string cwd) r.Add(new Ref { Path = cwd, Dir = true });
            bool script = false;
            for (int n = Math.Max(first, 0) + 1; n < words.Count; n++)
            {
                var w = words[n]; var flag = words[n - 1]; int eq = w.IndexOf('=');
                if (w.StartsWith("-") && eq > 0) { flag = w.Substring(0, eq); w = w.Substring(eq + 1); }
                if (!(Full(w) is string p)) continue;
                var ext = Path.GetExtension(p);
                if (runner && !script && DirFlags.Contains(flag) && !Scripts.Contains(ext)) r.Add(new Ref { Path = p, Dir = true });
                // Сервер — первая программа в списке, остальное его параметры
                else if (!script && (Scripts.Contains(ext) || ext.Equals(".exe", StringComparison.OrdinalIgnoreCase) && !flag.StartsWith("-"))) { r.Add(new Ref { Path = p }); script = true; }
            }
            return r;
        }
        static string Name(string p) => p.Trim().Trim('"').Split('\\', '/').Last();

        // ---------- папка сервера ----------

        static bool IsVenv(string dir) => Fs.FileExists(Path.Combine(dir, "pyvenv.cfg"));
        /// <summary>Окружение и загруженные библиотеки привязаны к этому ПК и создаются заново.</summary>
        public static bool Skip(string dir) => CloudSync.SkipDirs.Contains(Path.GetFileName(dir)) || IsVenv(dir);

        /// <summary>Часть пути до .venv или node_modules. inner — сама эта папка, null — путь обычный.</summary>
        static string Outside(string path, out string inner)
        {
            inner = null;
            var parts = path.Split('\\');
            for (int n = 1; n < parts.Length; n++)
            {
                var dir = string.Join("\\", parts.Take(n + 1));
                if (!Skip(dir)) continue;
                inner = dir; return Root(string.Join("\\", parts.Take(n)));
            }
            return path;
        }
        static string Root(string p) => p.EndsWith(":") ? p + "\\" : p;

        static bool In(string p, string root) => !string.IsNullOrEmpty(root) && (p + "\\").StartsWith(PathMapper.Norm(root) + "\\", StringComparison.OrdinalIgnoreCase);

        /// <summary>Место, где лежат установленные программы: их ставят заново, а не копируют.</summary>
        static bool Installed(Env env, string p)
        {
            foreach (var f in new[] { Environment.SpecialFolder.Windows, Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.ProgramFilesX86, Environment.SpecialFolder.CommonApplicationData })
                if (In(p, Environment.GetFolderPath(f))) return true;
            if (In(p, Environment.GetEnvironmentVariable("ProgramW6432"))) return true;
            return new[] { "AppData", ".cargo", ".local", ".bun", ".deno", ".dotnet", ".pyenv", ".nvm", ".npm", ".cache", "scoop", "miniconda3", "anaconda3" }.Any(x => In(p, Path.Combine(env.Home, x)));
        }

        /// <summary>Папку можно взять целиком: это не диск, не профиль, не «Документы» и не данные самих Claude и Codex.</summary>
        static bool Allowed(Env env, string dir)
        {
            if (Installed(env, dir)) return false;
            foreach (var own in new[] { env.ClaudeDir, env.CodexDir })
                if (In(dir, own))
                    return Regex.IsMatch(dir.Substring(Math.Min(dir.Length, PathMapper.Norm(own).Length)).TrimStart('\\').Split('\\')[0], "mcp|server", I); // скиллы, хуки и плагины переносятся сами
            return CloudSync.CanSync(env, dir);
        }

        static bool Marked(string dir) => Marks.Any(m => Fs.FileExists(Path.Combine(dir, m)) || Fs.DirExists(Path.Combine(dir, m))) || Fs.Files(dir, "*.csproj").Any();

        static bool Fits(string dir)
        {
            int n = 0; long b = 0;
            foreach (var f in Fs.Walk(dir, Skip))
            {
                try { b += new FileInfo(Fs.Long(Path.Combine(dir, f))).Length; } catch (Exception e) when (Fs.IsIo(e)) { }
                if (++n > CloudSync.MaxFiles || b > CloudSync.MaxBytes) return false;
            }
            return true;
        }

        static string Folder(Env env, string start, out bool big)
        {
            big = false;
            if (!Allowed(env, start)) return null;
            string Up(string d) { while (Inner.Contains(Path.GetFileName(d)) && Path.GetDirectoryName(d) is string up && Allowed(env, up)) d = up; return d; }
            string mark = null; var at = start;
            for (int n = 0; n < 6 && at != null && Allowed(env, at); n++, at = Path.GetDirectoryName(at)) if (Marked(at)) { mark = at; break; }
            var best = mark ?? start;
            foreach (var d in new[] { Up(best), best, start }.Distinct(StringComparer.OrdinalIgnoreCase)) if (Fits(d)) return d;
            big = true;
            return best;
        }

        /// <summary>Папки серверов для отмеченных коннекторов. Одна папка на несколько коннекторов берётся один раз.</summary>
        public static List<Item> Folders(Env env, IEnumerable<Item> connectors)
        {
            var found = new Dictionary<string, Item>(StringComparer.OrdinalIgnoreCase); var names = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            void Name(string path, string title) { if (!names.TryGetValue(path, out var l)) names[path] = l = new List<string>(); if (!l.Contains(title)) l.Add(title); }
            foreach (var c in connectors)
                foreach (var x in Refs(c.Payload?["config"] as JObject))
                {
                    var place = Outside(x.Path, out var inner);
                    if (x.Tool && inner == null) continue; // общий python.exe или node.exe
                    if (inner == null && !x.Dir) { if (!Fs.FileExists(x.Path)) continue; place = Root(Path.GetDirectoryName(x.Path)); }
                    if (!Fs.DirExists(place)) continue;
                    var dir = Folder(env, place, out var big);
                    if (dir != null)
                    {
                        Name(dir, c.Title);
                        if (found.ContainsKey(dir)) continue;
                        var i = Scanner.MakeFolder(dir, false);
                        i.Id = "mcp:" + dir; i.Optional = big; i.Sources[0].Lean = true;
                        found[dir] = i;
                    }
                    else if (inner == null && !x.Dir && !Installed(env, x.Path) && !In(x.Path, env.ClaudeDir) && !In(x.Path, env.CodexDir))
                    {
                        // Сценарий лежит прямо в профиле, «Документах» или в корне диска: берём только его
                        Name(x.Path, c.Title);
                        if (found.ContainsKey(x.Path)) continue;
                        var i = new Item { Kind = Kinds.Folder, Id = "mcp:" + x.Path, Title = Path.GetFileName(x.Path), Cwd = place };
                        i.Sources.Add(new Source { Base = "cwd", Rel = Path.GetFileName(x.Path), Path = x.Path });
                        found[x.Path] = i;
                    }
                }
            foreach (var k in found.Keys.ToList())
            {
                var over = found.Where(o => o.Key.Length < k.Length && o.Value.Sources[0].IsDir && In(k, o.Key) && (!o.Value.Optional || found[k].Optional)).Select(o => o.Key).FirstOrDefault();
                if (over == null) continue;
                foreach (var n in names[k]) Name(over, n);
                found.Remove(k);
            }
            foreach (var f in found)
            {
                var i = f.Value;
                if (!i.Optional) Scanner.Measure(i);
                i.Sensitive = Scanner.Expand(i).Any(x => CloudSync.Secret(x.Value == "" ? x.Key.Rel : x.Value));
                i.Detail = "Сервер коннектора " + string.Join(", ", names[f.Key]) + " · " + f.Key + (i.Optional ? " · большая папка, отметьте сами" : "") + (i.Sensitive ? " · внутри могут быть ключи доступа" : "");
            }
            return found.Values.ToList();
        }

        // ---------- проверка на этом ПК ----------

        /// <summary>Чего не хватает серверу для запуска. null — всё на месте или сервер не локальный.</summary>
        public static string Problem(JObject cfg, Func<string, bool> arrives = null)
        {
            string env = null;
            foreach (var x in Refs(cfg).OrderBy(x => x.Tool ? 1 : 0))
            {
                if (x.Dir ? Fs.DirExists(x.Path) : Fs.FileExists(x.Path)) { if (!x.Tool) env = env ?? Modules(x.Dir ? x.Path : Path.GetDirectoryName(x.Path)); continue; }
                if (arrives != null && arrives(x.Path)) continue; // приедет вместе с файлом переноса
                var place = Outside(x.Path, out var inner);
                if (inner != null)
                {
                    if (!Fs.DirExists(place)) return Lost(place);
                    if (arrives == null) env = Rebuild(place, inner);
                    continue;
                }
                if (x.Tool) return "не найдена программа " + x.Path;
                if (x.Dir) return Lost(x.Path);
                var dir = Root(Path.GetDirectoryName(x.Path));
                return Fs.DirExists(dir) ? "нет файла сервера " + x.Path : Lost(dir);
            }
            return arrives == null ? env : null;
        }

        /// <summary>Называем самую верхнюю папку, которой нет: её и нужно скопировать.</summary>
        static string Lost(string dir)
        {
            for (var up = Path.GetDirectoryName(dir); up != null && !Fs.DirExists(up); up = Path.GetDirectoryName(up)) dir = up;
            return "нет папки сервера " + dir;
        }

        static string Rebuild(string dir, string inner)
        {
            bool Has(string f) => Fs.FileExists(Path.Combine(dir, f));
            if (Path.GetFileName(inner).Equals("node_modules", StringComparison.OrdinalIgnoreCase)) return Npm(dir);
            const string need = "папка сервера на месте, осталось создать окружение Python. Выполните в терминале: ";
            if (Has("uv.lock")) return need + "uv sync --directory \"" + dir + "\"";
            var pip = "py -m pip --python \"" + inner + "\\Scripts\\python.exe\" install ";
            return need + "py -m venv \"" + inner + "\"" + (Has("requirements.txt") ? ", затем " + pip + "-r \"" + Path.Combine(dir, "requirements.txt") + "\"" :
                Has("pyproject.toml") || Has("setup.py") ? ", затем " + pip + "-e \"" + dir + "\"" : ", затем установите библиотеки сервера");
        }
        static string Npm(string dir) => "папка сервера на месте, осталось загрузить библиотеки. Выполните в терминале: npm install --prefix \"" + dir + "\"";

        /// <summary>Сервер на Node.js, у которого рядом с package.json нет загруженных библиотек.</summary>
        static string Modules(string dir)
        {
            string pack = null;
            for (int n = 0; n < 6 && dir != null; n++, dir = Path.GetDirectoryName(dir))
            {
                if (Fs.DirExists(Path.Combine(dir, "node_modules"))) return null;
                if (pack == null && Fs.FileExists(Path.Combine(dir, "package.json"))) pack = dir;
            }
            return pack != null && Js.TryLoad(Path.Combine(pack, "package.json"))?["dependencies"] is JObject d && d.HasValues ? Npm(pack) : null;
        }
    }
}

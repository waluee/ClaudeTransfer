using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Threading;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace ClaudeTransfer.Core
{
    public enum Conflict { Newer, Skip, Overwrite }

    /// <summary>Открытый архив переноса.</summary>
    public sealed class Archive : IDisposable
    {
        public readonly Manifest Manifest;
        public readonly string File;
        readonly FileStream stream;
        readonly Stream plain;
        public bool Encrypted => plain != stream;
        readonly ZipArchive zip;
        readonly ILookup<int, ZipArchiveEntry> byItem;

        /// <summary>Зашифрованный файл без ключа или с чужим ключом даёт KeyException.</summary>
        public Archive(string file, string key = null)
        {
            File = file;
            stream = new FileStream(Fs.Long(file), FileMode.Open, FileAccess.Read, FileShare.Read);
            try
            {
                plain = stream;
                if (DecryptStream.IsEncrypted(stream)) plain = new DecryptStream(stream, key ?? throw new KeyException("Файл зашифрован."));
                zip = new ZipArchive(plain, ZipArchiveMode.Read, true, Encoding.UTF8);
                var e = zip.GetEntry("manifest.json") ?? throw new InvalidDataException("Это не архив Claude Transfer: внутри нет описания.");
                using (var r = new StreamReader(e.Open(), Encoding.UTF8))
                    Manifest = JsonConvert.DeserializeObject<Manifest>(r.ReadToEnd(), new JsonSerializerSettings { DateParseHandling = DateParseHandling.None });
                if (Manifest == null || Manifest.App != Manifest.AppName) throw new InvalidDataException("Это не архив Claude Transfer.");
                if (Manifest.FormatVersion > Manifest.Version) throw new InvalidDataException("Архив создан более новой версией программы. Обновите её на этом ПК.");
                byItem = zip.Entries.Where(x => x.FullName.StartsWith("items/") && !x.FullName.EndsWith("/"))
                    .ToLookup(x => int.TryParse(x.FullName.Split('/')[1], out var n) ? n : -1);
            }
            catch { Dispose(); throw; }
        }
        public IEnumerable<ZipArchiveEntry> Entries(Item i) => byItem[i.Index];
        public void Dispose() { zip?.Dispose(); plain?.Dispose(); stream.Dispose(); }
    }

    public class Importer
    {
        readonly Env env;
        readonly Archive archive;
        readonly Manifest m;
        readonly Conflict mode;
        readonly PathMapper map = new PathMapper();
        readonly Report rep = new Report();
        readonly string stamp = DateTime.Now.ToString("yyyy-MM-dd_HH-mm-ss");
        ZipArchive backup; FileStream backupStream;
        readonly HashSet<string> backedUp = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        public Importer(Env env, Archive archive, Conflict mode, IDictionary<string, string> folders = null)
        {
            this.env = env; this.archive = archive; this.mode = mode; m = archive.Manifest;
            if (folders != null) foreach (var f in folders) map.Add(f.Key, f.Value);
            if (m.DataRoot != null && env.HasAccount)
            {
                foreach (var s in m.Scopes)
                    foreach (var root in new[] { m.DataRoot, m.RoamingClaude })
                        if (root != null) map.Add(Path.Combine(root, "scratch-workspaces", s), Path.Combine(env.DataRoot, "scratch-workspaces", env.Account, env.Org));
                map.Add(m.DataRoot, env.DataRoot);
                map.Add(m.RoamingClaude, env.DataRoot);
            }
            map.Add(m.ClaudeDir, env.ClaudeDir);
            map.Add(m.Home, env.Home);
        }

        public static bool NeedsDesktop(Item i) => i.Kind == Kinds.Desktop || i.Kind == Kinds.Cowork || i.Kind == Kinds.Extension ||
            i.Id == "sidebar" || i.Id == "cowork-memory" || i.Kind == Kinds.Mcp && i.Payload.Str("scope") == "desktop" || i.Kind == Kinds.Schedule && i.Payload != null;

        /// <summary>Папки вне профиля пользователя: предлагаем, куда их положить на этом ПК.</summary>
        public static List<KeyValuePair<string, string>> SuggestFolders(Env env, Manifest m, IEnumerable<Item> items)
        {
            bool Under(string p, string root) => root != null && (p + "\\").StartsWith(PathMapper.Norm(root) + "\\", StringComparison.OrdinalIgnoreCase);
            var res = new List<KeyValuePair<string, string>>();
            foreach (var c in items.Where(i => i.Cwd != null && i.Cwd.Length > 2 && i.Cwd[1] == ':').Select(i => PathMapper.Norm(i.Cwd)).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (Under(c, m.Home) || Under(c, m.DataRoot)) continue;
                var to = c;
                if (!Directory.Exists(c.Substring(0, 2) + "\\"))
                    to = Path.Combine(env.Home, "ClaudeImported", c.Length > 3 ? c.Substring(3) : c.Substring(0, 1));
                res.Add(new KeyValuePair<string, string>(c, to));
            }
            return res;
        }

        public Report Run(IList<Item> items, IProgress<Progress> progress = null, CancellationToken ct = default)
        {
            long total = Math.Max(1, items.Sum(i => i.Bytes)), done = 0;
            try
            {
                ShortenLongPaths(items);
                foreach (var i in items)
                {
                    ct.ThrowIfCancellationRequested();
                    progress?.Report(new Progress { Fraction = Math.Min(1, (double)done / total), Text = i.Title });
                    try
                    {
                        if (NeedsDesktop(i) && !env.HasAccount) throw new InvalidOperationException("на этом ПК нет данных приложения Claude — установите его и войдите в аккаунт");
                        if (!ShouldImport(i)) { rep.Skipped++; rep.SkippedTitles.Add(i.Title); }
                        else
                        {
                            One(i, n => { done += n; progress?.Report(new Progress { Fraction = Math.Min(1, (double)done / total), Text = i.Title }); }, ct);
                            rep.Done++;
                            continue;
                        }
                    }
                    catch (Exception e) when (Fs.IsIo(e) || e is InvalidDataException || e is InvalidOperationException || e is JsonException || e is ArgumentException || e is NotSupportedException)
                    { rep.Warnings.Add(i.Title + ": " + e.Message); }
                    done += i.Bytes;
                }
            }
            finally { backup?.Dispose(); backupStream?.Dispose(); }
            return rep;
        }

        /// <summary>Очень длинные пути Claude Code кодирует с хешем. Чтобы сессия нашлась наверняка, такой папке даём короткий путь.</summary>
        void ShortenLongPaths(IEnumerable<Item> items)
        {
            foreach (var c in items.Where(i => i.ProjectCwd != null).Select(i => i.ProjectCwd).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                var to = map.Map(c);
                if (to != c && Env.Slug(to).Length > Env.MaxSlug) map.AddFirst(c, Path.Combine(env.Home, "ClaudeImported", Path.GetFileName(PathMapper.Norm(c))));
            }
        }

        string ProjectDir(Item i)
        {
            var name = i.ProjectDir;
            if (i.ProjectCwd != null) { var to = map.Map(i.ProjectCwd); if (to != i.ProjectCwd) name = Env.Slug(to); }
            return Path.Combine(env.ClaudeDir, "projects", Safe(name));
        }

        static string Safe(string name)
        {
            if (string.IsNullOrEmpty(name) || name == "." || name == ".." || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) throw new InvalidDataException("недопустимое имя в архиве");
            return name;
        }

        string BaseDir(Item i, string b)
        {
            switch (b)
            {
                case "claude": return env.ClaudeDir;
                case "project": return ProjectDir(i);
                case "data": return env.DataRoot;
                case "sess": return env.SessionsDir;
                case "cowork": return env.CoworkDir;
                case "cwd": return map.Map(i.Cwd);
                default: throw new InvalidDataException("неизвестный раздел архива «" + b + "»");
            }
        }

        /// <summary>Куда распаковать файл. Архив не может записать ничего за пределы своей папки.</summary>
        string Target(Item i, ZipArchiveEntry e)
        {
            var p = e.FullName.Split(new[] { '/' }, 4);
            var root = BaseDir(i, p[2]);
            if (p.Length < 4 || root == null) throw new InvalidDataException("повреждённая запись архива");
            var parts = p[3].Split('/', '\\');
            foreach (var x in parts) Safe(x);
            return Path.Combine(root, Path.Combine(parts));
        }

        static bool IsUnit(Item i) => Kinds.IsSession(i.Kind) || i.Kind == Kinds.Skill || i.Kind == Kinds.Extension || i.Kind == Kinds.Plugin;

        bool ShouldImport(Item i)
        {
            if (!IsUnit(i) || mode == Conflict.Overwrite) return true;
            long have = 0;
            bool exists = false;
            foreach (var e in archive.Entries(i))
            {
                var t = Target(i, e);
                if (!Fs.FileExists(t)) continue;
                // Для сессии наличие определяет запись или стенограмма, а не общие файлы рабочей папки
                if (Kinds.IsSession(i.Kind))
                {
                    var name = Path.GetFileName(t);
                    if (name == i.Id + ".json") { var j = Js.TryLoad(t); have = Math.Max(have, Math.Max(j.Num("lastActivityAt"), j.Num("createdAt"))); exists = true; }
                    else if (i.Kind == Kinds.Cli && name == i.Id + ".jsonl") { have = Scanner.Ms(Fs.MTime(t)); exists = true; }
                }
                else { have = Math.Max(have, Scanner.Ms(Fs.MTime(t))); exists = true; }
            }
            return !exists || mode == Conflict.Newer && i.Time > have + 2000; // время в zip хранится с точностью до 2 с
        }

        void One(Item i, Action<long> tick, CancellationToken ct)
        {
            foreach (var e in archive.Entries(i).OrderBy(x => x.FullName.Contains("/sess/") || x.FullName.Contains("/cowork/") ? 1 : 0)) // запись сессии — последней
            {
                ct.ThrowIfCancellationRequested();
                try { WriteEntry(i, e, Target(i, e)); rep.Files++; }
                catch (Exception x) when (Fs.IsIo(x)) { rep.Warnings.Add(i.Title + ": не записан " + e.FullName.Split(new[] { '/' }, 4).Last() + " — " + x.Message); }
                tick(e.Length);
            }
            if (Kinds.IsSession(i.Kind)) EnsureFolder(i);
            if (i.Payload != null) ApplyPayload(i);
        }

        /// <summary>Claude не откроет сессию, если её рабочей папки нет — создаём пустую.</summary>
        void EnsureFolder(Item i)
        {
            foreach (var c in new[] { i.Cwd, i.ProjectCwd }.Where(x => x != null).Distinct())
            {
                var to = map.Map(c);
                if (to.Length < 3 || to[1] != ':' || Fs.DirExists(to)) continue;
                try { Fs.MkDir(to); } catch (Exception x) when (Fs.IsIo(x)) { rep.Warnings.Add(i.Title + ": не удалось создать папку " + to); }
            }
        }

        void WriteEntry(Item i, ZipArchiveEntry e, string target)
        {
            var time = e.LastWriteTime.UtcDateTime;
            bool exists = Fs.FileExists(target);
            var name = Path.GetFileName(target);
            var b = e.FullName.Split('/')[2];

            if (i.Kind == Kinds.Settings && name.StartsWith("settings", StringComparison.OrdinalIgnoreCase) && name.EndsWith(".json") || i.Kind == Kinds.Plugin && b == "claude" && Depth(e) == 2)
            {
                var src = Js.MapStrings(Js.Parse(ReadAll(e)), map.MapEmbedded);
                if (exists && src is JObject so)
                {
                    var cur = Js.Load(target);
                    if (Js.Merge(cur, so, mode == Conflict.Overwrite)) { Backup(target); Fs.WriteText(target, cur.ToString(Formatting.Indented)); }
                }
                else { if (exists) Backup(target); Fs.WriteText(target, src.ToString(Formatting.Indented)); }
                return;
            }
            if (i.Kind == Kinds.Settings && name == "history.jsonl") { MergeHistory(e, target, exists); return; }

            if (exists && !IsUnit(i))
            {
                if (mode == Conflict.Skip) return;
                if (mode == Conflict.Newer && time <= Fs.MTime(target).AddSeconds(2)) return;
            }
            if (exists) Backup(target);

            if ((b == "sess" || b == "cowork") && name == i.Id + ".json")
            {
                var j = (JObject)Js.MapStrings(Js.Parse(ReadAll(e)), map.Map);
                j.Remove("turnOpenAt"); j.Remove("turnOpenFor"); // ход, шедший во время экспорта, на новом ПК не идёт
                Fs.WriteText(target, j.ToString(Formatting.None), time);
            }
            else if (Kinds.IsSession(i.Kind) && b != "cwd" && name.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase))
                Fs.WriteAtomic(target, s =>
                {
                    using (var r = new StreamReader(e.Open(), new UTF8Encoding(false), false, 1 << 16))
                    using (var w = new StreamWriter(s, new UTF8Encoding(false), 1 << 16, true) { NewLine = "\n" })
                    {
                        string line;
                        while ((line = r.ReadLine()) != null) w.WriteLine(map.MapTranscriptLine(line));
                    }
                }, time);
            else Fs.WriteAtomic(target, s => { using (var o = e.Open()) o.CopyTo(s, 1 << 17); }, time);
        }

        static int Depth(ZipArchiveEntry e) => e.FullName.Split('/').Length - 3;
        static string ReadAll(ZipArchiveEntry e) { using (var r = new StreamReader(e.Open(), Encoding.UTF8)) return r.ReadToEnd(); }

        void MergeHistory(ZipArchiveEntry e, string target, bool exists)
        {
            var have = exists ? Fs.ReadText(target).Split('\n').Select(l => l.TrimEnd('\r')).Where(l => l != "").ToList() : new List<string>();
            var set = new HashSet<string>(have);
            int before = have.Count;
            foreach (var raw in ReadAll(e).Split('\n'))
            {
                var l = raw.TrimEnd('\r');
                if (l == "") continue;
                try { if (Js.Parse(l) is JObject j && j.Str("project") is string p) { j["project"] = map.Map(p); l = j.ToString(Formatting.None); } } catch (JsonException) { continue; }
                if (set.Add(l)) have.Add(l);
            }
            if (have.Count == before) return;
            long Ts(string l) { try { return Js.Parse(l).Num("timestamp"); } catch (JsonException) { return 0; } }
            if (exists) Backup(target);
            Fs.WriteText(target, string.Join("\n", have.OrderBy(Ts)) + "\n");
        }

        // ---------- то, что хранится внутри общих файлов настроек ----------

        void ApplyPayload(Item i)
        {
            var p = i.Payload;
            if (p["projectSettings"] is JObject ps && i.ProjectCwd != null)
                Edit(env.ClaudeJson, j => Js.Merge(Obj(Obj(j, "projects"), ProjectKey(j, map.Map(i.ProjectCwd))), ps, false));
            if (p["config"] is JObject cfg)
            {
                var name = p.Str("name");
                var c = Js.MapStrings(cfg, map.MapEmbedded);
                var scope = p.Str("scope");
                Edit(scope == "desktop" ? Path.Combine(env.DataRoot, "claude_desktop_config.json") : env.ClaudeJson, j =>
                {
                    var at = scope == "project" ? Obj(Obj(j, "projects"), ProjectKey(j, map.Map(p.Str("cwd")))) : j;
                    var set = Obj(at, "mcpServers");
                    if (set[name] != null && (mode != Conflict.Overwrite || JToken.DeepEquals(set[name], c)))
                    {
                        if (!JToken.DeepEquals(set[name], c)) rep.Warnings.Add("Коннектор «" + name + "» уже настроен на этом ПК — оставлен как есть");
                        return false;
                    }
                    set[name] = c;
                    return true;
                });
            }
            if (p["extension"] is JObject ext)
                Edit(Path.Combine(env.DataRoot, "extensions-installations.json"), j =>
                {
                    var set = Obj(j, "extensions");
                    set[i.Id] = Js.MapStrings(ext, map.MapEmbedded);
                    return true;
                });
            if (p["sidebar"] is JObject sb)
            {
                string Ids(string s)
                {
                    foreach (var sc in m.Scopes)
                    {
                        var x = sc.Split('\\');
                        s = s.Replace(x[0], env.Account).Replace(x[1], env.Org);
                    }
                    return s;
                }
                var src = (JObject)Js.MapStrings(sb, Ids);
                Edit(Path.Combine(env.DataRoot, "claude_desktop_config.json"), j => MergeSidebar(Obj(Obj(j, "preferences"), "epitaxyPrefs"), src));
            }
            if (p["task"] is JObject task)
                Edit(Path.Combine(p.Str("scope") == "cowork" ? env.CoworkDir : env.SessionsDir, "scheduled-tasks.json"), j =>
                {
                    if (!(j["scheduledTasks"] is JArray a)) j["scheduledTasks"] = a = new JArray();
                    var t = Js.MapStrings(task, map.Map);
                    var old = a.FirstOrDefault(x => x.Str("id") == t.Str("id"));
                    if (old != null) { if (mode != Conflict.Overwrite || JToken.DeepEquals(old, t)) return false; old.Replace(t); }
                    else a.Add(t);
                    return true;
                });
        }

        /// <summary>Разделы панели объединяем по id: простое слияние массивов дало бы дубли.</summary>
        static bool MergeSidebar(JObject target, JObject src)
        {
            var before = target.DeepClone();
            foreach (var p in src.Properties())
            {
                if (p.Name != "dframe-code-sections" || !(target[p.Name] is JObject cur) || !(p.Value is JObject inc))
                {
                    Js.Merge(target, new JObject { [p.Name] = p.Value }, false);
                    continue;
                }
                foreach (var scope in inc.Properties())
                {
                    if (!(cur[scope.Name]?["sections"] is JArray have) || !(scope.Value["sections"] is JArray add)) { if (cur[scope.Name] == null) cur[scope.Name] = scope.Value; continue; }
                    foreach (var s in add) if (!have.Any(h => h.Str("id") == s.Str("id"))) have.Add(s.DeepClone());
                }
            }
            return !JToken.DeepEquals(before, target);
        }

        static JObject Obj(JObject o, string key)
        {
            if (!(o[key] is JObject r)) o[key] = r = new JObject();
            return r;
        }

        /// <summary>В .claude.json папки записаны через «/»; если такая уже есть, берём её.</summary>
        static string ProjectKey(JObject j, string cwd) =>
            (j["projects"] as JObject)?.Properties().Select(x => x.Name).FirstOrDefault(n => PathMapper.Norm(n).Equals(PathMapper.Norm(cwd), StringComparison.OrdinalIgnoreCase)) ?? cwd.Replace('\\', '/');

        void Edit(string file, Func<JObject, bool> change)
        {
            var j = Fs.FileExists(file) ? Js.Load(file) : new JObject(); // повреждённый файл не перезаписываем — будет ошибка
            if (!change(j)) return;
            Backup(file);
            Fs.WriteText(file, j.ToString(Formatting.Indented));
        }

        /// <summary>Прежняя версия каждого изменяемого файла сохраняется в архив.</summary>
        void Backup(string file)
        {
            if (!Fs.FileExists(file) || !backedUp.Add(file)) return;
            if (backup == null)
            {
                rep.Backup = Path.Combine(env.Home, "ClaudeTransfer-backup", "backup_" + stamp + ".zip");
                for (int n = 2; Fs.FileExists(rep.Backup); n++) rep.Backup = Path.Combine(env.Home, "ClaudeTransfer-backup", "backup_" + stamp + "_" + n + ".zip");
                Fs.MkDir(Path.GetDirectoryName(rep.Backup));
                backupStream = new FileStream(Fs.Long(rep.Backup), FileMode.CreateNew);
                backup = new ZipArchive(backupStream, ZipArchiveMode.Create, true, Encoding.UTF8);
            }
            var e = backup.CreateEntry(file.Replace(":", "").Replace('\\', '/').TrimStart('/'), CompressionLevel.Fastest);
            using (var o = e.Open()) using (var s = Fs.OpenShared(file)) s.CopyTo(o);
        }
    }
}

using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace ClaudeTransfer.Core
{
    /// <summary>Один файл папки: содержимое (хеш), размер и время изменения.</summary>
    public class FileMark { public string H; public long S, T; }

    /// <summary>
    /// Файлы папок отдельных сессий. Папка лежит на Диске одним зашифрованным файлом, а сверяется по одному файлу с прошлой общей версией:
    /// видно, кто что изменил или удалил. Если один файл изменили на двух ПК, остаётся новый, а второй сохраняется в архив.
    /// </summary>
    public partial class CloudSync
    {
        public const long MaxBytes = 200L << 20; public const int MaxFiles = 20000;
        /// <summary>Сессии, файлы которых передаются с этого ПК, и те, для которых человек это выключил.</summary>
        public HashSet<string> Files = new HashSet<string>(), FilesOff = new HashSet<string>();

        // То, что восстанавливается само или опасно сливать по файлам
        public static readonly HashSet<string> SkipDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".git", ".svn", ".hg", "node_modules", "bower_components", ".venv", "venv", "__pycache__", ".pytest_cache", ".mypy_cache", ".tox", ".vs", ".gradle", ".next", ".nuxt", ".cache" };
        static readonly HashSet<string> SkipNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Thumbs.db", "desktop.ini", ".DS_Store", ".git" };

        class Pack { public string Rev; public List<string> Past = new List<string>(); public Dictionary<string, FileMark> Files = new Dictionary<string, FileMark>(); }

        static bool Skipped(string rel) { var p = rel.Split('\\', '/'); return p.Take(p.Length - 1).Any(SkipDirs.Contains) || SkipNames.Contains(p.Last()) || rel.EndsWith(".cttmp", StringComparison.OrdinalIgnoreCase); }

        /// <summary>Ключ сессии, одинаковый на всех ПК. null — не сессия или без стенограммы.</summary>
        public static string SessionKey(Item i)
        {
            if (i.Kind != Kinds.Desktop && i.Kind != Kinds.Cli && i.Kind != Kinds.Codex) return null;
            var id = TalkId(i); return id == null ? null : Hash(Importer.AppOf(i) + "|session|" + id);
        }

        /// <summary>Папку сессии можно синхронизировать: это не диск целиком, не профиль и не служебные данные.</summary>
        public static bool CanSync(Env env, string cwd)
        {
            if (string.IsNullOrEmpty(cwd) || cwd.Length < 4 || cwd[1] != ':') return false;
            var c = PathMapper.Norm(cwd) + "\\";
            bool In(string p, string root) => !string.IsNullOrEmpty(root) && p.StartsWith(PathMapper.Norm(root) + "\\", StringComparison.OrdinalIgnoreCase);
            if (In(PathMapper.Norm(env.Home) + "\\", c)) return false; // профиль и всё, что выше
            if (In(c, env.ClaudeDir) || In(c, env.CodexDir) || In(c, env.DataRoot) || In(c, Environment.GetFolderPath(Environment.SpecialFolder.Windows))) return false; // файлы сессий без проекта и так идут с сессией
            return !new[] { "", "Desktop", "Documents", "Downloads", "AppData", @"AppData\Local", @"AppData\Roaming" }.Any(x => c.Equals(PathMapper.Norm(Path.Combine(env.Home, x)) + "\\", StringComparison.OrdinalIgnoreCase));
        }

        static IEnumerable<string> Tree(string root)
        {
            var stack = new Stack<string>(); stack.Push("");
            while (stack.Count > 0)
            {
                var rel = stack.Pop(); var dir = new DirectoryInfo(Fs.Long(rel == "" ? root : Path.Combine(root, rel)));
                // Ошибка чтения прерывает обмен: иначе недоступная папка выглядела бы как удалённая
                foreach (var f in dir.GetFiles()) if ((f.Attributes & FileAttributes.ReparsePoint) == 0 && !Skipped(f.Name)) yield return Path.Combine(rel, f.Name);
                foreach (var d in dir.GetDirectories()) if ((d.Attributes & FileAttributes.ReparsePoint) == 0 && !SkipDirs.Contains(d.Name)) stack.Push(Path.Combine(rel, d.Name));
            }
        }

        /// <summary>Сколько файлов и байт уйдёт на Диск.</summary>
        public static KeyValuePair<int, long> Weigh(string root)
        {
            int n = 0; long b = 0;
            if (Fs.DirExists(root)) foreach (var f in Tree(root)) { n++; b += new FileInfo(Fs.Long(Path.Combine(root, f))).Length; if (n > MaxFiles || b > MaxBytes) break; }
            return new KeyValuePair<int, long>(n, b);
        }

        static string HashFile(string p) { using (var h = SHA256.Create()) using (var s = Fs.OpenShared(p)) return Convert.ToBase64String(h.ComputeHash(s)); }

        /// <summary>Читаются только файлы, у которых с прошлого раза изменились размер или время.</summary>
        Dictionary<string, FileMark> Snap(string root, Dictionary<string, FileMark> old)
        {
            var r = new Dictionary<string, FileMark>(StringComparer.OrdinalIgnoreCase); long sum = 0;
            if (!Fs.DirExists(root)) return r;
            foreach (var rel in Tree(root))
            {
                ct.ThrowIfCancellationRequested();
                var p = Path.Combine(root, rel); var i = new FileInfo(Fs.Long(p)); var m = new FileMark { S = i.Length, T = i.LastWriteTimeUtc.Ticks };
                if ((sum += m.S) > MaxBytes || r.Count >= MaxFiles) throw new InvalidDataException("папка больше " + Fs.Size(MaxBytes) + " или " + MaxFiles + " файлов, файлы не синхронизированы");
                m.H = old != null && old.TryGetValue(rel, out var o) && o.S == m.S && o.T == m.T ? o.H : HashFile(p);
                r[rel] = m;
            }
            return r;
        }

        static bool SameSet(Dictionary<string, FileMark> a, Dictionary<string, FileMark> b) => a.Count == b.Count && a.All(x => b.TryGetValue(x.Key, out var y) && y.H == x.Value.H);
        static Dictionary<string, FileMark> Loose(Dictionary<string, FileMark> d) { var r = new Dictionary<string, FileMark>(StringComparer.OrdinalIgnoreCase); foreach (var x in d) r[x.Key] = x.Value; return r; }

        void Folders()
        {
            var all = cloud.List(ct); var remote = all.Where(f => f.Prop("files") != null && f.Prop("frev") != null).ToList();
            if (all.All(f => f.Prop("files") == null && f.Prop("root") == null) && Files.Count == 0) return;
            // Несколько сессий могут работать в одной папке, обмениваем её один раз
            var groups = units.Values.Where(u => SessionKey(u.Item) != null && CanSync(env, u.Item.Cwd)).GroupBy(u => PathMapper.Norm(u.Item.Cwd), StringComparer.OrdinalIgnoreCase).ToList();
            foreach (var g in groups)
            {
                ct.ThrowIfCancellationRequested();
                var root = g.Key; var keys = new HashSet<string>(g.Select(u => u.Key)); var place = Hash("path|" + Portable(root));
                var there = remote.Where(f => keys.Contains(f.Prop("files")) || f.Prop("path") == place).ToList();
                var roots = all.Where(f => f.Prop("root") != null && (f.Prop("open") == place || there.Any(t => t.Prop("path") == f.Prop("open")))).ToList();
                // Метка на сессии убирает с Диска и файлы, если в этой папке больше нет включённых сессий
                var live = g.FirstOrDefault(u => !off.Contains(u.Key));
                if (live == null)
                {
                    if (keys.Any(k => asked.TryGetValue(k, out var a) && a)) foreach (var f in there.Concat(roots)) cloud.Trash(f.Id, ct);
                    foreach (var k in keys) { Open.Remove(k); OpenAsk.Remove(k); }
                    continue;
                }
                bool on = keys.Overlaps(Files);
                if (!on && (there.Count == 0 || keys.Overlaps(FilesOff))) continue;
                try
                {
                    if (!on)
                    {
                        // Файлы включили на другом ПК. В пустую папку принимаем сами, а поверх своих файлов — только с разрешения
                        if (Fs.DirExists(root) && Tree(root).Any()) { rep.FilesAsk.Add(Path.GetFileName(root)); continue; }
                    }
                    var app = running(Apps.Claude) && g.Any(u => Importer.AppOf(u.Item) == Apps.Claude) ? Apps.Claude : g.Any(u => Importer.AppOf(u.Item) == Apps.Gpt) && running(Apps.Gpt) ? Apps.Gpt : null;
                    progress?.Report(new Progress { Text = "Файлы: " + root });
                    var id = Hash("dir|" + root.ToLowerInvariant());
                    if (!Folder(root, id, live.Key, place, there, app)) continue;
                    if (!on) Files.Add(live.Key);
                    // Метка папки берётся с Диска: у ПК с другими путями она должна быть той же
                    var spot = there.FirstOrDefault()?.Prop("path") ?? place;
                    Show(root, spot, keys, all.Where(f => f.Prop("root") != null && f.Prop("open") == spot).ToList(), state.Dirs[id].Files.Keys);
                }
                catch (Exception e) when (Soft(e)) { rep.Warnings.Add("Файлы " + root + ": " + e.Message); }
            }
        }

        bool Folder(string root, string id, string session, string place, List<CloudFile> there, string busy)
        {
            state.Dirs.TryGetValue(id, out var was);
            var old = was == null ? null : Loose(was.Files);
            var here = Snap(root, old);
            if (here.Count == 0 && old != null && old.Count > 0) throw new IOException("папка пуста или недоступна, на Диске ничего не удалено");
            bool changed = old == null || !SameSet(here, old), theirs = there.Count > 1 || there.Count == 1 && (was == null || there[0].Prop("frev") != was.Rev);
            if (!changed && !theirs) { if (there.Count > 0) return true; }
            var past = was?.Past?.ToList() ?? new List<string>(); string rev = was?.Rev; bool put = there.Count == 0 || changed && !theirs;
            if (theirs)
            {
                if (busy != null) { rep.Wait(busy); return false; }
                foreach (var f in there)
                {
                    var file = Path.Combine(tmp, "files.ctenc"); cloud.Download(f.Id, file, ct);
                    using (var s = File.OpenRead(file)) using (var plain = new DecryptStream(s, key)) using (var zip = new ZipArchive(plain, ZipArchiveMode.Read, true, Encoding.UTF8))
                    {
                        Pack pack; using (var r = new StreamReader((zip.GetEntry("files.json") ?? throw new InvalidDataException("файл на Диске повреждён")).Open(), Encoding.UTF8)) pack = JsonConvert.DeserializeObject<Pack>(r.ReadToEnd());
                        var their = Loose(pack.Files);
                        foreach (var k in their.Keys.Where(k => Skipped(k)).ToList()) their.Remove(k);
                        foreach (var k in their.Keys) Inside(root, k);
                        // Прошлая версия годится для сравнения, только если версия с Диска выросла из неё
                        bool grown = there.Count == 1 && was != null && (pack.Rev == was.Rev || pack.Past.Contains(was.Rev));
                        Merge(root, here, their, grown ? old : null, zip, f.Prop("dev"));
                        here = Snap(root, here);
                        past = past.Union(pack.Past).Union(new[] { pack.Rev }).ToList(); rev = pack.Rev;
                        put |= there.Count > 1 || !SameSet(here, their);
                    }
                }
                state.Dirs[id] = new CloudState.DirEntry { Rev = rev, Past = past, Files = here }; state.Save();
            }
            if (!put) return true;
            rev = Guid.NewGuid().ToString("N"); if (past.Count > 200) past = past.Skip(past.Count - 200).ToList();
            var sent = Send(root, here, new Pack { Rev = rev, Past = past }, there.FirstOrDefault()?.Id, new Dictionary<string, string> { ["files"] = session, ["frev"] = rev, ["path"] = there.FirstOrDefault()?.Prop("path") ?? place, ["dev"] = Short(Device) }, "files-" + place + ".ctenc");
            state.Dirs[id] = new CloudState.DirEntry { Rev = rev, Past = past.Union(new[] { rev }).ToList(), Files = sent }; state.Save(); rep.FoldersSent++;
            foreach (var x in there.Skip(1)) cloud.Trash(x.Id, ct); // два ПК включили одну папку одновременно
            return true;
        }
        static string Short(string s) => s.Length > 24 ? s.Substring(0, 24) : s;

        /// <summary>Путь внутри папки. Чужой файл не может записать ничего за её пределы, в том числе через ссылку.</summary>
        static string Inside(string root, string rel)
        {
            var parts = rel.Split('\\', '/');
            if (parts.Any(p => p == "" || p == "." || p == ".." || p.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || p.EndsWith(" ") || p.EndsWith("."))) throw new InvalidDataException("недопустимое имя файла: " + rel);
            var at = root;
            foreach (var p in parts.Take(parts.Length - 1)) { at = Path.Combine(at, p); if (Fs.DirExists(at) && (File.GetAttributes(Fs.Long(at)) & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException("папка " + at + " — ссылка"); }
            return Path.Combine(root, Path.Combine(parts));
        }

        void Merge(string root, Dictionary<string, FileMark> here, Dictionary<string, FileMark> there, Dictionary<string, FileMark> old, ZipArchive zip, string device)
        {
            using (var backup = new Vault(Path.Combine(env.Home, "AITransfer-backup", "cloud"), "backup_files_")) using (var clash = new Vault(Path.Combine(env.Home, "AITransfer-backup", "cloud"), "conflict_"))
            {
                foreach (var rel in here.Keys.Union(there.Keys, StringComparer.OrdinalIgnoreCase).ToList())
                {
                    ct.ThrowIfCancellationRequested();
                    here.TryGetValue(rel, out var a); there.TryGetValue(rel, out var b); FileMark o = null; old?.TryGetValue(rel, out o);
                    if (a?.H == b?.H) continue;
                    var path = Inside(root, rel);
                    if (b == null)
                    {
                        if (o == null || a.H != o.H) continue; // у нас новый или изменённый файл
                        Still(path, a); backup.Add(rel, path); File.SetAttributes(Fs.Long(path), FileAttributes.Normal); File.Delete(Fs.Long(path)); Empty(root, Path.GetDirectoryName(path)); rep.FilesGot++;
                        continue;
                    }
                    if (a == null) { if (o != null && b.H == o.H) continue; Still(path, null); Write(path, b, zip, rel); continue; } // удалили здесь — или новый файл с другого ПК
                    if (o != null && b.H == o.H) continue;
                    if (o == null || a.H != o.H)
                    {
                        rep.Clashes.Add(Path.Combine(Path.GetFileName(root), rel));
                        if (a.T >= b.T) { using (var s = Entry(zip, rel).Open()) clash.Add(rel, s); rep.Conflicts = clash.File; continue; }
                        Still(path, a); clash.Add(rel, path); rep.Conflicts = clash.File; Write(path, b, zip, rel);
                    }
                    else { Still(path, a); backup.Add(rel, path); Write(path, b, zip, rel); }
                }
                rep.Backup = backup.File ?? rep.Backup;
            }
        }
        static ZipArchiveEntry Entry(ZipArchive zip, string rel) => zip.GetEntry("f/" + rel.Replace('\\', '/')) ?? zip.Entries.FirstOrDefault(e => e.FullName.Equals("f/" + rel.Replace('\\', '/'), StringComparison.OrdinalIgnoreCase)) ?? throw new InvalidDataException("файл на Диске повреждён");
        void Write(string path, FileMark m, ZipArchive zip, string rel)
        {
            Fs.WriteAtomic(path, s => { using (var o = Entry(zip, rel).Open()) o.CopyTo(s, 1 << 17); }, new DateTime(m.T, DateTimeKind.Utc));
            rep.FilesGot++;
        }
        /// <summary>Файл не изменился, пока мы сверялись.</summary>
        static void Still(string path, FileMark m)
        {
            var i = new FileInfo(Fs.Long(path));
            if (i.Exists != (m != null) || m != null && (i.Length != m.S || i.LastWriteTimeUtc.Ticks != m.T)) throw new IOException("файлы меняются прямо сейчас, продолжу в следующий раз");
        }
        static void Empty(string root, string dir)
        {
            while (dir.Length > root.Length && !Directory.EnumerateFileSystemEntries(Fs.Long(dir)).Any()) { Directory.Delete(Fs.Long(dir)); dir = Path.GetDirectoryName(dir); }
        }

        Dictionary<string, FileMark> Send(string root, Dictionary<string, FileMark> here, Pack pack, string id, Dictionary<string, string> props, string name)
        {
            var file = Path.Combine(tmp, "files-out.ctenc"); var sent = new Dictionary<string, FileMark>(StringComparer.OrdinalIgnoreCase);
            using (var fs = File.Create(file)) using (var enc = new EncryptStream(fs, key))
            {
                using (var zip = new ZipArchive(enc, ZipArchiveMode.Create, true, Encoding.UTF8))
                {
                    foreach (var x in here)
                    {
                        ct.ThrowIfCancellationRequested();
                        // Хеш считаем по отправленным байтам: файл могли изменить после сверки
                        using (var h = SHA256.Create()) using (var s = Fs.OpenShared(Path.Combine(root, x.Key))) using (var o = zip.CreateEntry("f/" + x.Key.Replace('\\', '/'), CompressionLevel.Fastest).Open())
                        {
                            var buf = new byte[1 << 17]; int k; long n = 0;
                            while ((k = s.Read(buf, 0, buf.Length)) > 0) { h.TransformBlock(buf, 0, k, null, 0); o.Write(buf, 0, k); n += k; }
                            h.TransformFinalBlock(buf, 0, 0);
                            sent[x.Key] = new FileMark { H = Convert.ToBase64String(h.Hash), S = n, T = x.Value.T };
                        }
                    }
                    pack.Files = sent;
                    using (var w = new StreamWriter(zip.CreateEntry("files.json").Open(), new UTF8Encoding(false))) w.Write(JsonConvert.SerializeObject(pack));
                }
                enc.Complete();
            }
            cloud.Upload(id, name, props, file, ct);
            return sent;
        }

        /// <summary>Архив прежних версий. Создаётся, только если есть что сохранить.</summary>
        sealed class Vault : IDisposable
        {
            readonly string dir, prefix; FileStream fs; ZipArchive zip; public string File { get; private set; }
            public Vault(string dir, string prefix) { this.dir = dir; this.prefix = prefix; }
            public void Add(string rel, string path) { using (var s = Fs.OpenShared(path)) Add(rel, s); }
            public void Add(string rel, Stream s)
            {
                if (zip == null)
                {
                    Fs.MkDir(dir); File = Path.Combine(dir, prefix + DateTime.Now.ToString("yyyy-MM-dd_HH-mm-ss") + "_" + Guid.NewGuid().ToString("N").Substring(0, 4) + ".zip");
                    fs = new FileStream(Fs.Long(File), FileMode.CreateNew); zip = new ZipArchive(fs, ZipArchiveMode.Create, true, Encoding.UTF8);
                }
                using (var o = zip.CreateEntry(rel.Replace('\\', '/'), CompressionLevel.Fastest).Open()) s.CopyTo(o, 1 << 17);
            }
            public void Dispose() { zip?.Dispose(); fs?.Dispose(); }
        }
    }
}

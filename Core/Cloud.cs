using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace ClaudeTransfer.Core
{
    /// <summary>Настройки облака на этом ПК. Вход и ключ зашифрованы Windows для текущего пользователя.</summary>
    public class CloudConfig
    {
        public string Client, Secret, Refresh, Key; // зашифрованы
        public string Email, At = "21:00", Data, Code, Codex;
        public bool OnSchedule, OnReply, Extras = true;
        /// <summary>Минуты между синхронизациями; 0 — раз в день во время At.</summary>
        public int Every = 15;
        /// <summary>Сессии, вместе с которыми идут файлы папки, и те, где это выключили.</summary>
        public HashSet<string> Files = new HashSet<string>(), FilesOff = new HashSet<string>();
        /// <summary>Папки с открытой копией на Диске и ещё не применённые переключения.</summary>
        public Dictionary<string, string> Open = new Dictionary<string, string>();
        public Dictionary<string, bool> OpenAsk = new Dictionary<string, bool>();
        /// <summary>Сессии, выключенные для Диска, и ещё не применённые переключения. OffTold — объяснение уже показано.</summary>
        public HashSet<string> Off = new HashSet<string>(); public Dictionary<string, bool> OffAsk = new Dictionary<string, bool>(); public bool OffTold;
        public DateTime Last; // последняя попытка, UTC
        [JsonIgnore] public string Dir;

        [JsonIgnore] public bool Connected => Refresh != null && Key != null;
        [JsonIgnore] public bool Auto => Connected && (OnSchedule || OnReply);

        public static CloudConfig Load(string home)
        {
            var dir = Path.Combine(home == null ? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData) : Path.Combine(home, @"AppData\Local"), "AITransfer");
            CloudConfig c = null;
            try { var f = Path.Combine(dir, "cloud.json"); if (Fs.FileExists(f)) c = JsonConvert.DeserializeObject<CloudConfig>(Fs.ReadText(f)); } catch (Exception e) when (e is JsonException || Fs.IsIo(e)) { }
            c = c ?? new CloudConfig(); c.Dir = dir;
            return c;
        }
        public void Save() => Fs.WriteText(Path.Combine(Dir, "cloud.json"), JsonConvert.SerializeObject(this, Formatting.Indented));

        public static string Hide(string s) => s == null ? null : Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(s), null, DataProtectionScope.CurrentUser));
        public static string Reveal(string s)
        {
            if (s == null) return null;
            try { return Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(s), null, DataProtectionScope.CurrentUser)); }
            catch (Exception e) when (e is CryptographicException || e is FormatException) { throw new CloudAuthException("Сохранённый вход не читается. Подключите Диск снова."); }
        }

        public static bool TryTime(string s, out TimeSpan t) => TimeSpan.TryParseExact((s ?? "").Trim(), new[] { @"h\:mm", @"hh\:mm" }, null, out t) && t.TotalHours < 24;

        /// <summary>Когда синхронизировать по расписанию после момента last (местное время).</summary>
        public DateTime Next(DateTime last)
        {
            if (Every > 0) return last.AddMinutes(Every);
            if (!TryTime(At, out var t)) t = TimeSpan.FromHours(21);
            var d = last.Date + t;
            return d > last ? d : d.AddDays(1);
        }

        public void Forget()
        {
            Client = Secret = Refresh = Key = Email = null; OnReply = OnSchedule = false; Last = default; Files.Clear(); FilesOff.Clear(); Open.Clear(); OpenAsk.Clear(); Off.Clear(); OffAsk.Clear();
            Save(); ForgetState();
        }
        /// <summary>Нужно и при смене Диска: прежние метки версий к новому не относятся.</summary>
        public void ForgetState()
        {
            var s = Path.Combine(Dir, "cloud-state.json");
            if (Fs.FileExists(s)) File.Delete(s);
        }
    }

    /// <summary>Что было на этом ПК и на Диске после последней синхронизации.</summary>
    public class CloudState
    {
        public class Entry { public string Fp, Rev, Origin; public List<string> Over; }
        public class DirEntry { public string Rev; public List<string> Past; public Dictionary<string, FileMark> Files; }
        public Dictionary<string, DirEntry> Dirs = new Dictionary<string, DirEntry>();
        public Dictionary<string, Entry> Units = new Dictionary<string, Entry>();
        [JsonIgnore] public string File;
        public static CloudState Load(string file)
        {
            CloudState s = null;
            try { if (Fs.FileExists(file)) s = JsonConvert.DeserializeObject<CloudState>(Fs.ReadText(file)); } catch (Exception e) when (e is JsonException || Fs.IsIo(e)) { }
            s = s ?? new CloudState(); s.File = file;
            return s;
        }
        public void Save() => Fs.WriteText(File, JsonConvert.SerializeObject(this));
        public Entry Get(string key) => Units.TryGetValue(key, out var e) ? e : null;
    }

    public class CloudReport
    {
        public int Uploaded, Downloaded, NeedApp, FoldersSent, FilesGot, Shown, Removed;
        /// <summary>Файлы, изменённые на двух ПК, и папки, файлы которых ждут разрешения на этом ПК.</summary>
        public List<string> Clashes = new List<string>(), FilesAsk = new List<string>();
        public string Conflicts;
        /// <summary>Программы, которые нужно закрыть, чтобы принять изменения. Значение — сколько изменений ждёт.</summary>
        public Dictionary<string, int> Waiting = new Dictionary<string, int>();
        public List<string> Forks = new List<string>(), Warnings = new List<string>();
        public string Backup;
        internal bool Again;
        internal HashSet<string> Split = new HashSet<string>(); // сессии, от которых отделили копию
        public void Wait(string app) { Waiting.TryGetValue(app, out var n); Waiting[app] = n + 1; }
    }

    /// <summary>
    /// Обмен через облако. Каждая сессия — отдельный зашифрованный файл, у каждой загрузки своя метка версии.
    /// Ничего не теряется: если сессию продолжили на двух ПК, вторая версия становится отдельной сессией. Удаления не передаются.
    /// </summary>
    public partial class CloudSync
    {
        readonly Env env; readonly ICloud cloud; readonly string key; readonly CloudState state; readonly bool extras;
        readonly Func<string, bool> running; readonly IProgress<Progress> progress; readonly CancellationToken ct;
        CloudReport rep; string tmp;
        public string Device = Environment.MachineName;

        public CloudSync(Env env, ICloud cloud, string key, CloudState state, bool extras, Func<string, bool> running, IProgress<Progress> progress = null, CancellationToken ct = default)
        { this.env = env; this.cloud = cloud; this.key = key; this.state = state; this.extras = extras; this.running = running; this.progress = progress; this.ct = ct; }

        // ---------- ключ хаба ----------

        const string KeyFile = "key-check";
        /// <summary>true — ключ подходит, false — не подходит, null — на Диске ещё ничего нет.</summary>
        public static bool? CheckKey(ICloud cloud, string key, CancellationToken ct)
        {
            var f = cloud.List(ct).FirstOrDefault(x => x.Name == KeyFile);
            if (f == null) return null;
            if (key == null) return false;
            var t = Path.GetTempFileName();
            try { cloud.Download(f.Id, t, ct); using (var s = File.OpenRead(t)) using (new DecryptStream(s, key)) return true; }
            catch (KeyException) { return false; }
            finally { File.Delete(t); }
        }
        public static void PutKey(ICloud cloud, string key, CancellationToken ct)
        {
            var t = Path.GetTempFileName();
            try
            {
                using (var s = File.Create(t)) using (var e = new EncryptStream(s, key)) { e.Write(Encoding.ASCII.GetBytes("ok"), 0, 2); e.Complete(); }
                cloud.Upload(null, KeyFile, new Dictionary<string, string> { ["kind"] = "key" }, t, ct);
            }
            finally { File.Delete(t); }
        }

        // ---------- что синхронизируем ----------

        Dictionary<string, Unit> units;
        class Unit { public string Key, Fp; public Item Item; }

        static string Hash(string s) { using (var h = SHA256.Create()) return string.Concat(h.ComputeHash(Encoding.UTF8.GetBytes(s)).Take(16).Select(b => b.ToString("x2"))); }

        /// <summary>Id стенограммы: один и тот же на всех ПК и для терминала, и для приложения.</summary>
        static string TalkId(Item i) => i.Kind == Kinds.Codex ? i.Packed ? null : i.Id.ToLowerInvariant() :
            i.Sources.Where(s => s.Base == "project" && !s.IsDir).Select(s => Path.GetFileNameWithoutExtension(s.Rel).ToLowerInvariant()).FirstOrDefault();

        /// <summary>Путь без имени пользователя и аккаунта, одинаковый на всех ПК.</summary>
        string Portable(string p)
        {
            p = PathMapper.Norm(p);
            var scratch = env.DataRoot == null ? null : Path.Combine(env.DataRoot, "scratch-workspaces") + "\\";
            if (scratch != null && p.StartsWith(scratch, StringComparison.OrdinalIgnoreCase)) return "scratch:" + string.Join("\\", p.Substring(scratch.Length).Split('\\').Skip(2)).ToLowerInvariant();
            return ((p + "\\").StartsWith(PathMapper.Norm(env.Home) + "\\", StringComparison.OrdinalIgnoreCase) ? "~" + p.Substring(PathMapper.Norm(env.Home).Length) : p).ToLowerInvariant();
        }

        string KeyOf(Item i)
        {
            var app = Importer.AppOf(i); string id = null, kind = i.Kind;
            if (kind == Kinds.Desktop || kind == Kinds.Cli || kind == Kinds.Codex) { id = TalkId(i); kind = "session"; }
            else if (!extras) return null;
            else if (kind == Kinds.Skill || kind == Kinds.Command) id = i.Id.ToLowerInvariant();
            else if (kind == Kinds.Memory) id = app == Apps.Gpt ? i.Id : i.ProjectCwd == null ? null : Portable(i.ProjectCwd);
            else if (kind == Kinds.Settings && (i.Id == "CLAUDE.md" || i.Id == "AGENTS.md")) id = i.Id;
            return id == null ? null : Hash(app + "|" + kind + "|" + id);
        }

        /// <summary>Меняется, когда меняется содержимое. Служебные отметки приложения о сессии не считаются.</summary>
        static string Print(Item i)
        {
            var sb = new StringBuilder();
            foreach (var f in Scanner.Expand(i).Select(x => new { rel = x.Key.Base + "/" + Path.Combine(x.Key.Rel, x.Value), path = x.Value == "" ? x.Key.Path : Path.Combine(x.Key.Path, x.Value) }).OrderBy(x => x.rel, StringComparer.OrdinalIgnoreCase))
            {
                sb.Append(f.rel).Append('|');
                if (f.rel == "sess/" + i.Id + ".json") { var j = Js.TryLoad(f.path); sb.Append(j.Str("title")).Append('|').Append(j?["isArchived"]); }
                else try { var n = new FileInfo(Fs.Long(f.path)); sb.Append(n.Length).Append('|').Append(n.LastWriteTimeUtc.Ticks); } catch (Exception e) when (Fs.IsIo(e)) { }
                sb.Append('\n');
            }
            return Hash(sb.ToString());
        }

        Dictionary<string, Unit> Scan()
        {
            var r = new Dictionary<string, Unit>();
            foreach (var i in new Scanner(env).Scan().Concat(new CodexScanner(env).Scan()).OrderByDescending(x => x.Time))
            {
                if (i.Kind == Kinds.Folder) continue;
                var k = KeyOf(i);
                if (k != null && !r.ContainsKey(k)) r[k] = new Unit { Key = k, Item = i, Fp = Print(i) };
            }
            return r;
        }

        // ---------- сравнение переписок ----------

        static readonly Regex Uuid = new Regex("\"uuid\":\"([0-9a-fA-F-]{36})\"", RegexOptions.Compiled), Stamp = new Regex("\"timestamp\":\"([^\"]+)\"", RegexOptions.Compiled), Type = new Regex("\"type\":\"([^\"]+)\"", RegexOptions.Compiled);

        /// <summary>Отпечатки записей. Служебные строки без id и пути, разные на каждом ПК, не учитываются.</summary>
        static HashSet<string> Records(string app, Stream s)
        {
            var r = new HashSet<string>();
            using (var t = new StreamReader(s, new UTF8Encoding(false), false, 1 << 16))
            {
                string l;
                while ((l = t.ReadLine()) != null)
                {
                    if (app == Apps.Claude) { foreach (Match m in Uuid.Matches(l)) r.Add(m.Groups[1].Value); continue; }
                    var a = Stamp.Match(l); var b = Type.Match(l);
                    if (!a.Success || !b.Success || b.Groups[1].Value == "session_meta" || b.Groups[1].Value == "turn_context") continue;
                    r.Add(a.Groups[1].Value + "|" + b.Groups[1].Value + "|" + b.NextMatch().Groups[1].Value);
                }
            }
            return r;
        }

        HashSet<string> Local(Item i)
        {
            var app = Importer.AppOf(i); var id = TalkId(i); var r = new HashSet<string>();
            foreach (var s in i.Sources.Where(s => !s.IsDir && Importer.IsTranscript(app, s.Path) && !s.Path.EndsWith(".zst") && Importer.SessionId(app, s.Path) == id)) r.UnionWith(Records(app, Fs.OpenShared(s.Path)));
            return r;
        }
        static string RemoteId(Archive a, Item i) => i.Kind == Kinds.Codex ? i.Id.ToLowerInvariant() :
            a.Entries(i).Select(e => e.FullName.Split('/')).Where(p => p.Length == 4 && p[2] == "project" && p[3].EndsWith(".jsonl")).Select(p => Path.GetFileNameWithoutExtension(p[3]).ToLowerInvariant()).FirstOrDefault();
        static HashSet<string> Remote(Archive a, Item i)
        {
            var app = Importer.AppOf(i); var id = RemoteId(a, i); var r = new HashSet<string>();
            foreach (var e in a.Entries(i).Where(e => Importer.IsTranscript(app, e.FullName) && !e.FullName.EndsWith(".zst") && Importer.SessionId(app, e.FullName) == id)) r.UnionWith(Records(app, e.Open()));
            return r;
        }

        // ---------- обмен ----------

        public CloudReport Run()
        {
            rep = new CloudReport();
            tmp = Path.Combine(Path.GetTempPath(), "ai-transfer-cloud-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tmp);
            try
            {
                Exclude();
                // Повтор нужен, только если два ПК одновременно создали файл одной сессии
                for (int n = 0; n < 6; n++) { rep.Again = false; rep.Waiting.Clear(); rep.NeedApp = 0; Pass(); if (!rep.Again) break; }
                Folders(); Excluded();
            }
            finally { try { Directory.Delete(tmp, true); } catch (Exception e) when (Fs.IsIo(e)) { } }
            Prune();
            return rep;
        }

        class Step { public string Key, App, Title; public Unit Mine; public CloudFile File, Main; public bool Extra; }

        void Pass()
        {
            progress?.Report(new Progress { Text = "Смотрю, что изменилось…" });
            var remote = cloud.List(ct).Where(f => f.Prop("rev") != null && !off.Contains(f.Prop("unit") ?? "")).ToLookup(f => f.Prop("unit"));
            var whole = Scan(); var mine = Live(whole);
            var put = new HashSet<string>(); var got = new Dictionary<string, CloudState.Entry>(); var steps = new List<Step>();

            foreach (var k in mine.Keys.Union(remote.Select(g => g.Key)))
            {
                mine.TryGetValue(k, out var u); var files = remote[k].ToList(); var was = state.Get(k);
                if (files.Count == 0) { put.Add(k); continue; }
                if (u == null && !extras && files[0].Prop("kind") == "extra") continue;
                bool changed = u != null && (was == null || was.Fp != u.Fp), theirs = files.Count > 1 || was == null || was.Rev != files[0].Prop("rev");
                if (!theirs) { if (changed) put.Add(k); continue; } // если сессию здесь удалили, обратно её не возвращаем
                var app = files[0].Prop("app") ?? Apps.Claude;
                if (u == null && (files[0].Prop("kind") == Kinds.Desktop && !env.HasAccount || app == Apps.Gpt && !env.HasCodex)) { rep.NeedApp++; continue; }
                if (running(app)) { rep.Wait(app); continue; }
                steps.Add(new Step { Key = k, App = app, Mine = u, File = files.Last(), Main = files[0], Extra = files.Count > 1, Title = u?.Item.Title ?? "Новые данные" });
            }

            for (int n = 0; n < steps.Count; n++)
            {
                ct.ThrowIfCancellationRequested();
                progress?.Report(new Progress { Fraction = (double)n / steps.Count, Text = "Загрузка с Диска: " + steps[n].Title });
                try { Take(steps[n], put, got); }
                catch (Exception e) when (Soft(e)) { rep.Warnings.Add(steps[n].Title + ": " + e.Message); put.Remove(steps[n].Key); }
            }

            if (steps.Count > 0) mine = Live(whole = Scan()); // файлы на диске уже другие
            units = whole;
            foreach (var g in got)
                if (mine.TryGetValue(g.Key, out var u)) { g.Value.Fp = put.Contains(g.Key) ? null : u.Fp; state.Units[g.Key] = g.Value; }
            if (got.Count > 0) state.Save();
            foreach (var k in mine.Keys) if (!remote.Contains(k) && !put.Contains(k)) put.Add(k); // отделённые копии

            var list = put.Where(mine.ContainsKey).Select(k => mine[k]).OrderBy(u => remote.Contains(u.Key) ? 1 : 0).ToList(); // сначала новое: копия окажется на Диске раньше замены
            bool lost = false;
            for (int n = 0; n < list.Count; n++)
            {
                ct.ThrowIfCancellationRequested();
                if (lost && rep.Split.Contains(list[n].Key)) continue; // копия ещё не на Диске, заменять рано
                progress?.Report(new Progress { Fraction = (double)n / list.Count, Text = "Отправка на Диск: " + list[n].Item.Title });
                try { Put(list[n], remote[list[n].Key].FirstOrDefault()); }
                catch (Exception e) when (Soft(e)) { rep.Warnings.Add(list[n].Item.Title + ": " + e.Message); lost |= !remote.Contains(list[n].Key); }
            }
        }

        static bool Soft(Exception e) => Fs.IsIo(e) || e is InvalidDataException || e is InvalidOperationException || e is JsonException || e is ArgumentException;

        void Take(Step s, HashSet<string> put, Dictionary<string, CloudState.Entry> got)
        {
            var file = Path.Combine(tmp, "in.ctenc"); cloud.Download(s.File.Id, file, ct);
            var was = state.Get(s.Key); var next = new CloudState.Entry { Rev = s.File.Prop("rev"), Origin = was?.Origin };
            bool mineToo = s.Mine != null && (s.Extra || was == null || was.Fp != s.Mine.Fp), session = s.File.Prop("kind") != "extra", done = true;
            string fork = null;
            next.Over = was?.Over?.ToList() ?? new List<string>();
            using (var a = new Archive(file, key))
            {
                var i = a.Manifest.Items.Single();
                if (i.Over != null) next.Over = next.Over.Union(i.Over).ToList();
                if (s.Mine == null) done = Import(a, i, null, Conflict.Overwrite, next);
                else if (!session) { done = Import(a, i, s.Mine.Item, mineToo ? Conflict.Newer : Conflict.Overwrite, next); if (mineToo) put.Add(s.Key); }
                else
                {
                    var here = Local(s.Mine.Item); var there = Remote(a, i);
                    bool more = !here.IsSubsetOf(there), less = !there.IsSubsetOf(here);
                    // Нашу версию другой ПК уже отделил в копию, а мы её с тех пор не меняли: берём общую
                    if (more && less && !mineToo && was.Rev != null && i.Over?.Contains(was.Rev) == true) done = Import(a, i, s.Mine.Item, Conflict.Overwrite, next);
                    else if (more && less) fork = Fork(a, i, s.File.Prop("rev"));
                    else if (more) put.Add(s.Key);
                    else if (less || !mineToo) done = Import(a, i, s.Mine.Item, Conflict.Overwrite, next);
                    else if (was != null || s.Extra) put.Add(s.Key); // переписка та же, изменились файлы рядом
                }
            }
            if (fork != null)
            {
                using (var a = new Archive(fork, key))
                {
                    var i = a.Manifest.Items.Single();
                    done = Import(a, i, s.Mine.Item, Conflict.Overwrite, new CloudState.Entry(), "-" + s.File.Prop("rev").Substring(0, 6));
                    if (done) { rep.Forks.Add(i.Title); rep.Split.Add(s.Key); next.Over.Add(next.Rev); put.Add(s.Key); }
                }
            }
            if (!done) return;
            if (!s.Extra) { got[s.Key] = next; return; }
            // Лишний файл разобран. Первый импорт сравнится с ним же на следующем проходе
            rep.Again = true; put.Remove(s.Key);
            if (fork == null) state.Units.Remove(s.Key); else state.Units[s.Key] = new CloudState.Entry { Origin = next.Origin, Over = next.Over };
            state.Save();
            if (s.Mine != null) cloud.Trash(s.File.Id, ct);
        }

        /// <summary>Записывает версию с Диска. fork — добавка к имени временной рабочей папки отделённой копии.</summary>
        bool Import(Archive a, Item i, Item mine, Conflict mode, CloudState.Entry entry, string fork = null)
        {
            if (running(Importer.AppOf(i))) { rep.Wait(Importer.AppOf(i)); return false; } // программу успели открыть
            var map = Importer.SuggestFolders(env, a.Manifest, new[] { i }).Where(f => f.Key != f.Value).ToDictionary(f => f.Key, f => f.Value, StringComparer.OrdinalIgnoreCase);
            entry.Origin = entry.Origin ?? i.Origin ?? (map.Count > 0 ? PathMapper.Norm(i.Cwd) : null);
            if (mine != null)
            {
                if (i.ProjectCwd != null && mine.ProjectCwd != null) map[PathMapper.Norm(i.ProjectCwd)] = mine.ProjectCwd;
                if (i.Cwd != null && mine.Cwd != null) map[PathMapper.Norm(i.Cwd)] = mine.Cwd;
                if (fork != null && a.Entries(i).Any(e => e.FullName.Split('/')[2] == "cwd"))
                { var at = PathMapper.Norm(mine.Cwd) + fork; map[PathMapper.Norm(i.Cwd)] = at; if (i.ProjectCwd != null && PathMapper.Norm(i.ProjectCwd).Equals(PathMapper.Norm(i.Cwd), StringComparison.OrdinalIgnoreCase)) map[PathMapper.Norm(i.ProjectCwd)] = at; }
            }
            else if (i.Origin != null && i.Cwd != null && i.Origin.Length > 2 && Directory.Exists(i.Origin.Substring(0, 2) + "\\")) map[PathMapper.Norm(i.Cwd)] = i.Origin; // на этом ПК исходный диск есть
            var r = new Importer(env, a, mode, map) { BackupDir = Path.Combine(env.Home, "AITransfer-backup", "cloud") }.Run(a.Manifest.Items, null, ct);
            r.Warnings.RemoveAll(w => w.Contains(": не удалось создать папку ")); // сама сессия на месте, а диска с проектом сейчас может не быть
            rep.Backup = r.Backup ?? rep.Backup; rep.Warnings.AddRange(r.Warnings);
            if (r.Done > 0 && fork == null) rep.Downloaded++;
            return r.Warnings.Count == 0;
        }

        /// <summary>Та же сессия с новыми id: ложится рядом с местной и ничего не перезаписывает.</summary>
        string Fork(Archive a, Item i, string rev)
        {
            var file = Path.Combine(tmp, "fork.ctenc");
            string old = RemoteId(a, i), neu = Chat.Derive("fork", old + rev), oldApp = null, neuApp = null;
            if (i.Kind == Kinds.Desktop) { oldApp = i.Id; neuApp = "local_" + Chat.Derive("fork", i.Id + rev); }
            string Swap(string s) { s = Regex.Replace(s, Regex.Escape(old), neu, RegexOptions.IgnoreCase); return oldApp == null ? s : s.Replace(oldApp, neuApp); }
            var title = i.Title + " (" + (i.Device ?? "другой ПК") + ")";
            using (var fs = File.Create(file)) using (var enc = new EncryptStream(fs, key))
            {
                using (var zip = new ZipArchive(enc, ZipArchiveMode.Create, true, Encoding.UTF8))
                {
                    foreach (var e in a.Entries(i))
                    {
                        ct.ThrowIfCancellationRequested();
                        var bas = e.FullName.Split('/')[2];
                        if (i.Kind == Kinds.Codex && e.FullName.IndexOf(old, StringComparison.OrdinalIgnoreCase) < 0) continue; // подагенты остаются у первой версии
                        var n = zip.CreateEntry(bas == "cwd" ? e.FullName : Swap(e.FullName), CompressionLevel.Fastest); n.LastWriteTime = e.LastWriteTime;
                        using (var input = e.Open()) using (var output = n.Open())
                        {
                            if (bas == "cwd" || !e.FullName.EndsWith(".jsonl") && !e.FullName.EndsWith(".json")) { input.CopyTo(output, 1 << 17); continue; }
                            using (var r = new StreamReader(input, new UTF8Encoding(false), false, 1 << 16)) using (var w = new StreamWriter(output, new UTF8Encoding(false), 1 << 16) { NewLine = "\n" })
                            {
                                if (oldApp != null && bas == "sess" && e.FullName.EndsWith("/" + oldApp + ".json")) { var j = (JObject)Js.Parse(Swap(r.ReadToEnd())); j["title"] = title; w.Write(j.ToString(Formatting.None)); continue; }
                                string l; while ((l = r.ReadLine()) != null) w.WriteLine(Swap(l));
                                if (i.Kind != Kinds.Codex && e.FullName.EndsWith("/project/" + old + ".jsonl", StringComparison.OrdinalIgnoreCase)) w.WriteLine(new JObject { ["type"] = "custom-title", ["customTitle"] = title, ["sessionId"] = neu }.ToString(Formatting.None));
                            }
                        }
                    }
                    var m = JsonConvert.DeserializeObject<Manifest>(JsonConvert.SerializeObject(a.Manifest), new JsonSerializerSettings { DateParseHandling = DateParseHandling.None });
                    var x = m.Items.Single(); x.Id = i.Kind == Kinds.Codex ? neu : i.Kind == Kinds.Desktop ? neuApp : Swap(x.Id); x.Title = title;
                    if (i.Kind == Kinds.Codex) x.Payload = new JObject { ["threadName"] = title };
                    using (var w = new StreamWriter(zip.CreateEntry("manifest.json").Open(), new UTF8Encoding(false))) w.Write(JsonConvert.SerializeObject(m, new JsonSerializerSettings { NullValueHandling = NullValueHandling.Ignore }));
                }
                enc.Complete();
            }
            return file;
        }

        void Put(Unit u, CloudFile old)
        {
            var file = Path.Combine(tmp, "out.ctenc");
            var was = state.Get(u.Key);
            u.Item.Origin = was?.Origin; u.Item.Device = Device; u.Item.Over = was?.Over == null || was.Over.Count == 0 ? null : was.Over.Skip(Math.Max(0, was.Over.Count - 100)).ToList();
            var r = Exporter.Export(env, new[] { u.Item }, file, null, ct, key);
            if (r.Warnings.Any(w => w.Contains(".jsonl"))) throw new IOException("файл сессии занят, отправлю в следующий раз");
            var session = u.Item.Kind == Kinds.Desktop || u.Item.Kind == Kinds.Cli || u.Item.Kind == Kinds.Codex; var rev = Guid.NewGuid().ToString("N");
            cloud.Upload(old?.Id, u.Key + ".ctenc", new Dictionary<string, string> { ["unit"] = u.Key, ["rev"] = rev, ["app"] = Importer.AppOf(u.Item), ["kind"] = session ? u.Item.Kind : "extra" }, file, ct);
            state.Units[u.Key] = new CloudState.Entry { Fp = u.Fp, Rev = rev, Origin = u.Item.Origin, Over = u.Item.Over };
            state.Save(); rep.Uploaded++;
        }

        /// <summary>Прежних версий от облака храним тридцать последних.</summary>
        void Prune()
        {
            foreach (var f in Fs.Files(Path.Combine(env.Home, "AITransfer-backup", "cloud"), "backup_*.zip").OrderByDescending(Fs.MTime).Skip(30))
                try { File.Delete(Fs.Long(f)); } catch (Exception e) when (Fs.IsIo(e)) { }
        }

        // ---------- запуск с настройками этого ПК ----------

        public static CloudReport RunAll(string home, CloudConfig cfg, Func<string, bool> running, IProgress<Progress> progress, CancellationToken ct)
        {
            using (var one = new Mutex(false, "AITransfer-cloud-" + Hash(cfg.Dir.ToLowerInvariant())))
            {
                bool mine; try { mine = one.WaitOne(0); } catch (AbandonedMutexException) { mine = true; }
                if (!mine) throw new CloudException("Синхронизация уже идёт в другом окне.");
                try
                {
                    string Dir(string p) => Fs.DirExists(p) ? p : null;
                    var env = Env.Detect(home, Dir(cfg.Data), Dir(cfg.Code), Dir(cfg.Codex));
                    using (var g = new GoogleDrive(CloudConfig.Reveal(cfg.Client), CloudConfig.Reveal(cfg.Secret), CloudConfig.Reveal(cfg.Refresh)))
                    {
                        var key = CloudConfig.Reveal(cfg.Key);
                        var ok = CheckKey(g, key, ct);
                        if (ok == false) throw new CloudAuthException("Ключ на Диске изменился. Подключите Диск снова.");
                        if (ok == null) PutKey(g, key, ct); // папку на Диске удалили — заводим заново
                        return new CloudSync(env, g, key, CloudState.Load(Path.Combine(cfg.Dir, "cloud-state.json")), cfg.Extras, running, progress, ct) { Files = cfg.Files, FilesOff = cfg.FilesOff, Open = cfg.Open, OpenAsk = cfg.OpenAsk, Off = cfg.Off, OffAsk = cfg.OffAsk }.Run();
                    }
                }
                finally { one.ReleaseMutex(); }
            }
        }
    }

    /// <summary>Понимает по концу стенограммы, закончил ли агент отвечать.</summary>
    public static class Turn
    {
        public static bool Finished(string file)
        {
            string text;
            try
            {
                using (var s = Fs.OpenShared(file))
                {
                    s.Position = Math.Max(0, s.Length - (1 << 19));
                    using (var r = new StreamReader(s, new UTF8Encoding(false), false, 1 << 16)) text = r.ReadToEnd();
                }
            }
            catch (Exception e) when (Fs.IsIo(e)) { return false; }
            var lines = text.Split('\n');
            for (int n = lines.Length - 1; n >= 0; n--)
            {
                if (lines[n].Length < 2 || lines[n][0] != '{') continue;
                JObject j; try { j = Js.Parse(lines[n]) as JObject; } catch (JsonException) { continue; }
                var t = j.Str("type"); var p = j?["payload"].Str("type");
                if (t == "event_msg" && (p == "task_complete" || p == "turn_complete" || p == "turn_aborted")) return true;
                if (t == "event_msg" && (p == "task_started" || p == "turn_started" || p == "user_message") || t == "response_item") return false;
                if (t == "system" && j.Str("subtype") == "stop_hook_summary") return true;
                if (t == "assistant") { var stop = j["message"].Str("stop_reason"); return stop == "end_turn" || stop == "stop_sequence" || stop == "max_tokens" || stop == "refusal"; }
                if (t == "user") return false;
            }
            return false;
        }
    }
}

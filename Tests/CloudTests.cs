using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using ClaudeTransfer.Core;
using Newtonsoft.Json.Linq;

static partial class Tests
{
    /// <summary>Облако в памяти.</summary>
    class FakeCloud : ICloud
    {
        public class F { public CloudFile Info; public byte[] Data; public string Parent; }
        public List<F> Files = new List<F>(); public int Downloads, Fail;
        public List<CloudFile> List(CancellationToken ct) => Files.Where(f => f.Parent == null).Select(Copy).ToList();
        static CloudFile Copy(F f) => new CloudFile { Id = f.Info.Id, Name = f.Info.Name, Props = new Dictionary<string, string>(f.Info.Props) };
        public List<CloudFile> Tree(string place, CancellationToken ct) => Files.Where(f => f.Info.Prop("open") == place).Select(Copy).ToList();
        public string MakeFolder(string parent, string name, IDictionary<string, string> props, CancellationToken ct) { var f = new F { Info = new CloudFile { Id = Guid.NewGuid().ToString(), Name = name, Props = new Dictionary<string, string>(props) }, Parent = parent }; Files.Add(f); return f.Info.Id; }
        /// <summary>Открытая копия так, как её видно на Диске.</summary>
        public string View() => string.Join(" ", Files.Where(f => f.Info.Prop("open") != null && f.Data != null).Select(f => Way(f) + "=" + Encoding.UTF8.GetString(f.Data)).OrderBy(x => x, StringComparer.Ordinal));
        string Way(F f) => (f.Parent == null ? "" : Way(Files.First(x => x.Info.Id == f.Parent)) + "/") + f.Info.Name;
        public void Upload(string id, string name, IDictionary<string, string> props, string file, CancellationToken ct, string parent = null, string mime = null)
        {
            if (Fail > 0) { Fail--; throw new CloudException("нет связи"); }
            var f = Files.FirstOrDefault(x => x.Info.Id == id);
            if (f == null) Files.Add(f = new F { Info = new CloudFile { Id = Guid.NewGuid().ToString() }, Parent = parent });
            f.Info.Name = name; f.Info.Props = new Dictionary<string, string>(props); f.Data = File.ReadAllBytes(file);
        }
        public void Download(string id, string file, CancellationToken ct) { Downloads++; File.WriteAllBytes(file, Files.First(x => x.Info.Id == id).Data); }
        public void Trash(string id, CancellationToken ct) { foreach (var c in Files.Where(x => x.Parent == id).ToList()) Trash(c.Info.Id, ct); Files.RemoveAll(x => x.Info.Id == id); }
    }

    class Pc
    {
        public string Home, Name, Key; public FakeCloud Cloud; public bool Busy; public CloudState State; public HashSet<string> Files = new HashSet<string>(), Off = new HashSet<string>(); public int Notes; public Dictionary<string, string> Open = new Dictionary<string, string>(); public Dictionary<string, bool> Ask = new Dictionary<string, bool>(), OffAsk = new Dictionary<string, bool>(); public HashSet<string> NoSync = new HashSet<string>();
        public Env Env => Env.Detect(Home);
        public CloudReport Sync()
        {
            State = CloudState.Load(Path.Combine(Home, "state.json")); // как после перезапуска программы
            var r = new CloudSync(Env, Cloud, Key, State, true, a => Busy) { Device = Name, Files = Files, FilesOff = Off, Open = Open, OpenAsk = Ask, Off = NoSync, OffAsk = OffAsk }.Run();
            Eq(r.Warnings.Count, Notes, Name + ": замечания " + string.Join("; ", r.Warnings));
            return r;
        }
        public string Talk(string id) => new SessionIndex(Env, Apps.Claude).File(id);
        public string Codex(string id) => new SessionIndex(Env, Apps.Gpt).File(id);
        public int Sessions => new Scanner(Env).Scan().Count(i => i.Kind == Kinds.Desktop || i.Kind == Kinds.Cli);
    }

    static string Rec(string cwd, string text, string type = "user") => new JObject { ["type"] = type, ["uuid"] = Guid.NewGuid().ToString(), ["cwd"] = cwd, ["message"] = new JObject { ["role"] = type, ["content"] = text } }.ToString(Newtonsoft.Json.Formatting.None) + "\n";
    static void Say(string file, string line) => File.AppendAllText(Fs.Long(file), line);
    static string CodexRec(string time, string text) => new JObject { ["timestamp"] = time, ["type"] = "event_msg", ["payload"] = new JObject { ["type"] = "user_message", ["message"] = text } }.ToString(Newtonsoft.Json.Formatting.None) + "\n";

    static void Cloud(string tmp)
    {
        var cloud = new FakeCloud(); var key = TransferKey.Generate();
        const string G1 = "0b0b0b0b-0000-4000-8000-000000000009", ext = @"Q:\gone\proj";
        Pc New(string n) { var h = Path.Combine(tmp, n, "Users", "user " + n); FakeTarget(h); Directory.CreateDirectory(Path.Combine(h, ".codex", "sessions")); W(Path.Combine(h, ".codex", "config.toml"), ""); return new Pc { Home = h, Name = n, Key = key, Cloud = cloud }; }
        Pc a = New("A"), b = New("B"), c = New("C");

        // --- ПК A: сессия приложения без проекта, терминал, внешний диск, Codex, скилл, память, инструкции
        var scratch = Path.Combine(a.Env.DataRoot, "scratch-workspaces", AccB, OrgB, "s1"); var proj = Path.Combine(a.Home, "work", "p");
        W(Path.Combine(scratch, "note.txt"), "A"); Directory.CreateDirectory(proj);
        W(Path.Combine(a.Env.SessionsDir, "local_1.json"), new JObject { ["sessionId"] = "local_1", ["cliSessionId"] = S1, ["cwd"] = scratch, ["title"] = "Первая", ["lastActivityAt"] = 1797000001000 }.ToString());
        string P(Pc x, string cwd, string id) => Path.Combine(x.Home, ".claude", "projects", Env.Slug(cwd), id + ".jsonl");
        W(P(a, scratch, S1), Rec(scratch, "раз")); W(P(a, ext, S2), Rec(ext, "внешняя")); W(P(a, proj, S3), Rec(proj, "терминал"));
        W(Path.Combine(a.Home, ".claude", "projects", Env.Slug(proj), "memory", "MEMORY.md"), "память");
        W(Path.Combine(a.Home, ".claude", "skills", "sk", "SKILL.md"), "v1"); W(Path.Combine(a.Home, ".claude", "CLAUDE.md"), "инструкции");
        W(Path.Combine(a.Home, ".claude", "settings.json"), "{\"env\":{\"K\":\"SECRET\"}}");
        var roll = @".codex\sessions\2026\12\01\rollout-2026-12-01T10-00-00-" + G1 + ".jsonl";
        W(Path.Combine(a.Home, roll), new JObject { ["timestamp"] = "2026-12-01T10:00:00.000Z", ["type"] = "session_meta", ["payload"] = new JObject { ["id"] = G1, ["cwd"] = proj } }.ToString(Newtonsoft.Json.Formatting.None) + "\n" + CodexRec("2026-12-01T10:00:01.000Z", "кодекс"));

        var r = a.Sync(); Eq(r.Uploaded, 7, "A отправил всё"); Eq(r.Downloaded, 0, "A ничего не получил");
        Ok(cloud.Files.All(f => !Encoding.UTF8.GetString(f.Data).Contains("терминал") && Encoding.ASCII.GetString(f.Data, 0, 5) == "CTENC"), "на Диске всё зашифровано");
        Ok(cloud.Files.All(f => f.Info.Props.All(p => Encoding.UTF8.GetByteCount(p.Key + p.Value) <= 124)), "свойства в пределах Google");
        r = a.Sync(); Eq(r.Uploaded + r.Downloaded, 0, "повтор ничего не делает"); Eq(cloud.Downloads, 0, "и ничего не скачивает");

        // --- ПК B получает
        b.Busy = true; r = b.Sync(); Eq(r.Downloaded, 0, "пока программа открыта, не принимаем"); Ok(r.Waiting.Values.Sum() == 7, "ждёт: " + r.Waiting.Values.Sum()); b.Busy = false;
        r = b.Sync(); Eq(r.Downloaded, 7, "B получил"); Eq(r.Uploaded, 0, "B ничего не отправил");
        r = b.Sync(); Eq(r.Uploaded + r.Downloaded, 0, "повтор на B пуст"); Eq(b.Sessions, 3, "сессий на B");
        var bp = Path.Combine(b.Home, "work", "p"); Eq(b.Talk(S3), P(b, bp, S3), "путь терминальной сессии"); Ok(Fs.ReadText(b.Talk(S3)).Contains(J(J(bp)).Replace(@"\\\\", @"\\")), "рабочая папка переписана");
        Eq(Fs.ReadText(Path.Combine(b.Home, ".claude", "projects", Env.Slug(bp), "memory", "MEMORY.md")), "память", "память на B");
        Ok(!Fs.FileExists(Path.Combine(b.Home, ".claude", "settings.json")), "настройки с ключами не передаются"); Ok(b.Codex(G1) != null, "Codex на B");

        // --- продолжили на B, вернулось на A в те же места
        Say(b.Talk(S3), Rec(bp, "с B")); Say(b.Talk(S2), Rec(Path.Combine(b.Home, @"ClaudeImported\gone\proj"), "внешняя с B")); Say(b.Codex(G1), CodexRec("2026-12-02T10:00:01.000Z", "кодекс с B"));
        b.Busy = true; r = b.Sync(); Eq(r.Uploaded, 3, "отправлять можно при открытой программе"); b.Busy = false;
        r = a.Sync(); Eq(r.Downloaded, 3, "A получил продолжение"); Eq(r.Forks.Count, 0, "без копий"); Eq(a.Sessions, 3, "дублей нет"); Ok(r.Backup != null && r.Backup.Contains(@"\cloud\"), "прежняя версия сохранена");
        Ok(Fs.ReadText(P(a, proj, S3)).Contains("с B") && !Fs.ReadText(P(a, proj, S3)).Contains("user B"), "пути вернулись"); Ok(Fs.ReadText(P(a, ext, S2)).Contains("внешняя с B") && !Fs.ReadText(P(a, ext, S2)).Contains("ClaudeImported"), "внешняя папка вернулась на своё место");
        Ok(Fs.ReadText(a.Codex(G1)).Contains("кодекс с B"), "Codex на A");
        r = a.Sync(); Eq(r.Uploaded + r.Downloaded, 0, "после обмена на A тихо"); r = b.Sync(); Eq(r.Uploaded + r.Downloaded, 0, "и на B");

        // --- одну сессию продолжили на обоих
        string talkB = b.Talk(S1), bs = new Scanner(b.Env).Scan().Single(i => i.Kind == Kinds.Desktop).Cwd;
        Say(P(a, scratch, S1), Rec(scratch, "ветка A")); W(Path.Combine(scratch, "note.txt"), "файл A"); Say(a.Codex(G1), CodexRec("2026-12-03T10:00:01.000Z", "кодекс ветка A"));
        Say(talkB, Rec(bs, "ветка B")); W(Path.Combine(bs, "note.txt"), "файл B"); Say(b.Codex(G1), CodexRec("2026-12-03T11:00:01.000Z", "кодекс ветка B"));
        r = a.Sync(); Eq(r.Uploaded, 2, "A отправил ветки"); r = b.Sync(); Eq(r.Forks.Count, 2, "B отделил копии: " + string.Join(", ", r.Forks)); Eq(r.Uploaded, 4, "B отправил свои и копии");
        Ok(r.Forks.Contains("Первая (A)"), "копия подписана"); Ok(Fs.ReadText(talkB).Contains("ветка B") && !Fs.ReadText(talkB).Contains("ветка A"), "местная версия цела"); Eq(Fs.ReadText(Path.Combine(bs, "note.txt")), "файл B", "файл B цел");
        var copy = new Scanner(b.Env).Scan().Single(i => i.Title == "Первая (A)"); Eq(copy.Kind, Kinds.Desktop, "вид копии"); Eq(Fs.ReadText(Path.Combine(copy.Cwd, "note.txt")), "файл A", "файл A рядом с копией");
        r = b.Sync(); Eq(r.Uploaded + r.Downloaded + r.Forks.Count, 0, "копии не множатся");
        r = a.Sync(); Eq(r.Forks.Count, 0, "на A новых копий нет");
        foreach (var x in new[] { a, b })
        {
            var all = string.Join("", new Scanner(x.Env).Scan().Where(i => i.Kind == Kinds.Desktop).SelectMany(i => i.Sources).Where(s => s.Path.EndsWith(".jsonl")).Select(s => Fs.ReadText(s.Path)));
            Ok(all.Contains("ветка A") && all.Contains("ветка B"), x.Name + ": обе ветки на месте");
            var cx = string.Join("", new CodexScanner(x.Env).Scan().Where(i => i.Kind == Kinds.Codex).SelectMany(i => i.Sources).Select(s => Fs.ReadText(s.Path))); Ok(cx.Contains("кодекс ветка A") && cx.Contains("кодекс ветка B"), x.Name + ": обе ветки Codex");
        }
        a.Sync(); r = b.Sync(); r = a.Sync(); Eq(r.Uploaded + r.Downloaded, 0, "обмен сошёлся"); Eq(a.Sessions, b.Sessions, "поровну сессий");

        // --- третий ПК, удаление, конфликт скилла, сбой связи
        r = c.Sync(); Eq(c.Sessions, a.Sessions, "C получил всё"); Eq(r.Forks.Count, 0, "C без копий");
        Directory.Delete(Fs.Long(Path.GetDirectoryName(c.Talk(S2))), true); int was = c.Sessions; c.Sync(); Eq(c.Sessions, was, "удалённое не возвращается"); Eq(a.Sync().Downloaded, 0, "и на других не удаляется"); Eq(a.Sessions, was + 1, "на A сессия осталась");
        string sa = Path.Combine(a.Home, @".claude\skills\sk\SKILL.md"), sb = Path.Combine(b.Home, @".claude\skills\sk\SKILL.md");
        W(sb, "v2 B"); File.SetLastWriteTimeUtc(sb, DateTime.UtcNow.AddMinutes(-5)); b.Sync(); W(sa, "v3 A"); a.Sync(); b.Sync(); Eq(Fs.ReadText(sb), "v3 A", "новый скилл победил"); Eq(Fs.ReadText(sa), "v3 A", "и на A он же");
        Say(P(a, proj, S3), Rec(proj, "без связи")); cloud.Fail = 1; bool threw = false; try { a.Sync(); } catch (CloudException) { threw = true; } Ok(threw, "сбой связи виден"); Eq(a.Sync().Uploaded, 1, "после сбоя отправлено");
        Eq(CloudSync.CheckKey(cloud, key, default), null, "ключа ещё нет"); CloudSync.PutKey(cloud, key, default); Eq(CloudSync.CheckKey(cloud, key, default), true, "ключ подходит"); Eq(CloudSync.CheckKey(cloud, TransferKey.Generate(), default), false, "чужой ключ");
        Eq(a.Sync().Uploaded, 0, "файл ключа не мешает");
    }

    static void SessionFiles(string tmp)
    {
        var cloud = new FakeCloud(); var key = TransferKey.Generate(); int made = 0;
        Pc New(string n) { var h = Path.Combine(tmp, "sf", n); FakeTarget(h); return new Pc { Home = h, Name = n, Key = key, Cloud = cloud }; }
        Pc a = New("a"), b = New("b"), c = New("c"); string Dir(Pc x) => Path.Combine(x.Home, "work"); string F(Pc x, string rel) => Path.Combine(Dir(x), rel); string Get(Pc x, string rel) => Fs.FileExists(F(x, rel)) ? Fs.ReadText(F(x, rel)) : null;
        void Set(Pc x, string rel, string text) { W(F(x, rel), text); File.SetLastWriteTimeUtc(Fs.Long(F(x, rel)), DateTime.UtcNow.AddMinutes(-60 + ++made)); }
        List<string> Zips(Pc x, string mask) => Fs.Files(Path.Combine(x.Home, "AITransfer-backup", "cloud"), mask).ToList();
        W(Path.Combine(a.Home, ".claude", "projects", Env.Slug(Dir(a)), S1 + ".jsonl"), Rec(Dir(a), "привет"));
        Set(a, "main.py", "1"); Set(a, @"src\lib.py", "lib"); Set(a, @".git\config", "git"); Set(a, @"web\node_modules\x.js", "x"); Set(a, "old.txt", "old"); Set(a, "same.txt", "s");
        var r = a.Sync(); Eq(r.FoldersSent, 0, "без разрешения файлы не уходят");
        var k = CloudSync.SessionKey(new Scanner(a.Env).Scan().Single(i => i.Kind == Kinds.Cli)); a.Files.Add(k);
        r = a.Sync(); Eq(r.FoldersSent, 1, "папка отправлена"); Eq(a.Sync().FoldersSent, 0, "повтор тихий"); Ok(cloud.Files.Where(f => f.Info.Props.ContainsKey("files")).All(f => !f.Info.Props.ContainsKey("rev") && f.Info.Props.All(p => Encoding.UTF8.GetByteCount(p.Key + p.Value) <= 124)), "версия 2.1 такие файлы пропускает");

        r = b.Sync(); Eq(r.FilesGot, 4, "B получил файлы"); Eq(Get(b, @"src\lib.py"), "lib", "вложенный файл"); Ok(Get(b, @".git\config") == null && Get(b, @"web\node_modules\x.js") == null, "служебные папки не переданы"); Ok(b.Files.Count == 1, "на B включилось само"); r = b.Sync(); Eq(r.FoldersSent + r.FilesGot, 0, "повтор на B тихий");

        // правка, новый файл и удаление на B; своя правка на A
        Set(b, "main.py", "2"); Set(b, "new.txt", "n"); File.Delete(F(b, "old.txt")); Set(a, @"src\lib.py", "lib A"); b.Sync();
        a.Busy = true; r = a.Sync(); Eq(Get(a, "main.py"), "1", "при открытом Claude файлы не трогаем"); Eq(r.Waiting.Values.Sum(), 1, "ждёт закрытия"); a.Busy = false;
        r = a.Sync(); Eq(Get(a, "main.py"), "2", "правка пришла"); Eq(Get(a, "new.txt"), "n", "новый файл пришёл"); Eq(Get(a, "old.txt"), null, "удаление пришло"); Eq(Get(a, @"src\lib.py"), "lib A", "своя правка цела"); Eq(r.Clashes.Count, 0, "без конфликтов"); Eq(r.FoldersSent, 1, "слитое отправлено");
        using (var z = ZipFile.OpenRead(Zips(a, "backup_files_*").Single())) Ok(z.GetEntry("old.txt") != null && z.GetEntry("main.py") != null, "прежние версии в архиве"); Eq(Get(a, @".git\config"), "git", "git не тронут");
        b.Sync(); Eq(Get(b, @"src\lib.py"), "lib A", "правка A на B");

        // один файл на двух ПК; удалили и изменили
        Set(a, "main.py", "A3"); Set(b, "main.py", "B3"); File.Delete(F(a, "same.txt")); Set(b, "same.txt", "s2"); a.Sync(); r = b.Sync(); Eq(r.Clashes.Count, 1, "конфликт виден"); Eq(Get(b, "main.py"), "B3", "остался новый"); Eq(Get(b, "same.txt"), "s2", "изменённый важнее удалённого");
        using (var z = ZipFile.OpenRead(Zips(b, "conflict_*").Single())) using (var s = new StreamReader(z.GetEntry("main.py").Open())) Eq(s.ReadToEnd(), "A3", "второй сохранён"); a.Sync(); Eq(Get(a, "main.py"), "B3", "сошлось"); Eq(Get(a, "same.txt"), "s2", "и второй файл");
        r = b.Sync(); Eq(r.FoldersSent + r.FilesGot, 0, "дальше тихо");

        // гонка: B отправил поверх A, не увидев его версию
        var blob = cloud.Files.Single(f => f.Info.Props.ContainsKey("files")); var before = new FakeCloud.F { Info = new CloudFile { Id = blob.Info.Id, Name = blob.Info.Name, Props = blob.Info.Props }, Data = blob.Data };
        Set(a, "race.txt", "A"); Set(a, "main.py", "A4"); a.Sync(); cloud.Files[cloud.Files.FindIndex(f => f.Info.Id == blob.Info.Id)] = before; Set(b, "b.txt", "B"); b.Sync(); a.Sync(); Eq(Get(a, "main.py"), "A4", "гонка не откатила правку"); Eq(Get(a, "race.txt"), "A", "и новый файл"); Eq(Get(a, "b.txt"), "B", "файл B пришёл"); b.Sync(); Eq(Get(b, "main.py"), "A4", "B догнал");

        // пропала папка — не удаляем на Диске и на других
        Directory.Move(Dir(b), Dir(b) + "-x"); b.Notes = 1; b.Sync(); b.Notes = 0; Eq(a.Sync().FilesGot, 0, "пропавшая папка не стёрла файлы"); Directory.Move(Dir(b) + "-x", Dir(b)); Eq(b.Sync().FilesGot, 0, "папка вернулась");

        // на C в этой папке уже свои файлы
        Set(c, "main.py", "моё"); r = c.Sync(); Eq(r.FilesAsk.Count, 1, "C спрашивает"); Eq(Get(c, "main.py"), "моё", "своё не тронуто"); c.Off.Add(k); Eq(c.Sync().FilesAsk.Count, 0, "выключено — не спрашивает"); c.Off.Clear(); c.Files.Add(k); r = c.Sync(); Eq(r.Clashes.Count, 1, "первое слияние"); Eq(Get(c, "main.py"), "моё", "новее осталось"); Eq(Get(c, "race.txt"), "A", "остальное пришло"); Ok(Zips(c, "conflict_*").Count == 1, "вторая версия в архиве");

        // папки, которые нельзя
        var e = a.Env; foreach (var bad in new[] { a.Home, Path.GetDirectoryName(a.Home), @"C:\", e.ClaudeDir, Path.Combine(a.Home, "Desktop"), Path.Combine(e.DataRoot, "scratch-workspaces", "x"), @"C:\Windows\Temp", null }) Ok(!CloudSync.CanSync(e, bad), "нельзя: " + bad); Ok(CloudSync.CanSync(e, Dir(a)), "проект можно"); Eq(CloudSync.Weigh(Dir(a)).Key, 6, "подсчёт файлов");

        // оба включили одну папку одновременно
        FakeCloud c1 = new FakeCloud(), c2 = new FakeCloud(); Pc p = New("p"), q = New("q"); p.Cloud = c1; q.Cloud = c2;
        foreach (var x in new[] { p, q }) { W(Path.Combine(x.Home, ".claude", "projects", Env.Slug(Dir(x)), S1 + ".jsonl"), "{\"type\":\"user\",\"uuid\":\"" + S2 + "\",\"cwd\":\"" + J(Dir(x)) + "\",\"message\":{\"role\":\"user\",\"content\":\"q\"}}\n"); Set(x, x.Name + ".txt", x.Name); x.Files.Add(k); x.Sync(); }
        c1.Files.AddRange(c2.Files); q.Cloud = c1; p.Sync(); q.Sync(); p.Sync(); q.Sync(); Eq(c1.Files.Count(f => f.Info.Props.ContainsKey("files")), 1, "одна папка на Диске"); foreach (var x in new[] { p, q }) Ok(Get(x, "p.txt") == "p" && Get(x, "q.txt") == "q", x.Name + ": файлы обоих"); r = p.Sync(); Eq(r.FoldersSent + r.FilesGot, 0, "папки сошлись");

        OpenCopy(tmp, k); Excluded(tmp);

        // чужой путь наружу
        var hub = cloud.Files.Single(f => f.Info.Props.ContainsKey("files")); var t = Path.Combine(tmp, "evil.bin");
        using (var fs = File.Create(t)) using (var enc = new EncryptStream(fs, key)) { using (var z = new ZipArchive(enc, ZipArchiveMode.Create, true)) { using (var w = new StreamWriter(z.CreateEntry("files.json").Open())) w.Write("{\"Rev\":\"z\",\"Past\":[],\"Files\":{\"..\\\\evil.txt\":{\"H\":\"h\",\"S\":1,\"T\":1}}}"); using (var w = new StreamWriter(z.CreateEntry("f/../evil.txt").Open())) w.Write("x"); } enc.Complete(); }
        hub.Data = File.ReadAllBytes(t); hub.Info.Props["frev"] = "z"; a.Notes = 1; a.Sync(); Ok(!File.Exists(Path.Combine(a.Home, "evil.txt")) && Get(a, "main.py") != null, "наружу ничего не записано");
    }

    static void Excluded(string tmp)
    {
        var web = new FakeCloud(); var key = TransferKey.Generate();
        Pc New(string n) { var h = Path.Combine(tmp, "off", n); FakeTarget(h); return new Pc { Home = h, Name = n, Key = key, Cloud = web }; }
        Pc a = New("a"), b = New("b"), c = New("c"); string dir = Path.Combine(a.Home, "work"), one = Path.Combine(a.Home, ".claude", "projects", Env.Slug(dir), S1 + ".jsonl"), two = one.Replace(S1, S2);
        W(one, Rec(dir, "первая")); W(two, Rec(dir, "вторая")); W(Path.Combine(dir, "f.txt"), "f");
        string Key(string id) => CloudSync.SessionKey(new Scanner(a.Env).Scan().Single(i => i.Kind == Kinds.Cli && i.Id.Contains(id))); string k1 = Key(S1), k2 = Key(S2);
        int Units(string k) => web.Files.Count(f => f.Info.Prop("rev") != null && f.Info.Prop("unit") == k); int Marks() => web.Files.Count(f => f.Info.Prop("off") != null); int Packs() => web.Files.Count(f => f.Info.Prop("files") != null || f.Info.Prop("open") != null);

        // выключена до первого обмена: на Диск не попадает ни разу
        a.OffAsk[k1] = true; web.Fail = 1; try { a.Sync(); } catch (CloudException) { } Ok(a.OffAsk.Count == 1 && Units(k1) == 0, "после обрыва выключение не забыто");
        a.Sync(); Eq(Units(k1), 0, "выключенная не отправлена"); Eq(Units(k2), 1, "остальные отправлены"); Eq(Marks(), 1, "метка на Диске"); Ok(a.NoSync.Contains(k1) && a.OffAsk.Count == 0, "выключение применено");
        b.Sync(); Eq(b.Talk(S1), null, "на другой ПК не пришла"); Ok(b.Talk(S2) != null, "вторая пришла"); Ok(b.NoSync.Contains(k1), "другой ПК знает");
        File.AppendAllText(one, Rec(dir, "ещё")); Eq(a.Sync().Uploaded, 0, "новые ответы не уходят");
        // новая сессия синхронизируется сама
        var three = one.Replace(S1, "33333333-3333-4333-8333-333333333333"); W(three, Rec(dir, "третья")); Eq(a.Sync().Uploaded, 1, "новая ушла сама");
        // включили обратно
        a.OffAsk[k1] = false; Eq(a.Sync().Uploaded, 1, "снова отправлена"); Eq(Marks(), 0, "метки нет"); b.Sync(); Eq(File.ReadAllLines(b.Talk(S1)).Length, 2, "пришла целиком"); Eq(b.NoSync.Count, 0, "другой ПК включил");

        // выключили на другом ПК: копия с Диска уходит, сессии на местах, обратно никто не грузит
        b.OffAsk[k1] = true; var r = b.Sync(); Eq(r.Removed, 1, "убрана с Диска"); File.AppendAllText(one, Rec(dir, "правка A")); a.Sync(); b.Sync(); c.Sync(); Eq(Units(k1), 0, "никто не вернул"); Ok(File.Exists(one) && b.Talk(S1) != null, "сессии на ПК целы"); Eq(c.Talk(S1), null, "третий ПК не получил");
        // другой ПК успел отправить, не увидев метку
        web.Files.Add(new FakeCloud.F { Info = new CloudFile { Id = "late", Name = "x", Props = new Dictionary<string, string> { ["unit"] = k1, ["rev"] = "r", ["app"] = Apps.Claude, ["kind"] = Kinds.Cli } }, Data = new byte[1] }); a.Sync(); Eq(Units(k1), 0, "опоздавшая копия убрана");
        // продолжили на обоих, пока было выключено
        File.AppendAllText(b.Talk(S1), Rec(Path.Combine(b.Home, "work"), "правка B")); a.OffAsk[k1] = false; a.Sync(); r = b.Sync(); Eq(r.Forks.Count, 1, "после включения сохранены обе версии"); a.Sync(); b.Sync(); r = a.Sync(); Eq(r.Uploaded + r.Downloaded, 0, "сошлось");

        // файлы папки общие для сессий
        a.Files.Add(k1); a.Ask[k1] = true; a.Sync(); Ok(Packs() > 1, "файлы и открытая копия на Диске");
        a.OffAsk[k1] = true; a.Sync(); Ok(Packs() > 1, "в папке есть другие сессии, файлы остались"); W(Path.Combine(dir, "f.txt"), "f2"); Eq(a.Sync().FoldersSent, 1, "и обмениваются");
        foreach (var i in new Scanner(a.Env).Scan().Where(i => i.Kind == Kinds.Cli)) a.OffAsk[CloudSync.SessionKey(i)] = true;
        a.Sync(); Eq(Packs(), 0, "выключены все: файлы убраны"); a.Sync(); b.Sync(); a.Sync(); Eq(Packs(), 0, "и не вернулись"); Eq(Fs.ReadText(Path.Combine(dir, "f.txt")), "f2", "файлы на ПК целы");
        Eq(web.Files.Count(f => f.Info.Prop("rev") != null && f.Info.Prop("kind") != "extra"), 0, "сессий на Диске нет");
    }

    static void OpenCopy(string tmp, string k)
    {
        int made = 0; var web = new FakeCloud(); var key = TransferKey.Generate();
        Pc New(string n) { var h = Path.Combine(tmp, "open", n); FakeTarget(h); return new Pc { Home = h, Name = n, Key = key, Cloud = web }; }
        Pc a = New("a"), b = New("b"); string F(Pc x, string rel) => Path.Combine(x.Home, "work", rel); string Get(Pc x, string rel) => Fs.FileExists(F(x, rel)) ? Fs.ReadText(F(x, rel)) : null;
        void Set(Pc x, string rel, string text) { W(F(x, rel), text); File.SetLastWriteTimeUtc(Fs.Long(F(x, rel)), DateTime.UtcNow.AddMinutes(-60 + ++made)); }
        int Count(string prop) => web.Files.Count(f => f.Info.Prop(prop) != null);
        var dir = Path.Combine(a.Home, "work"); W(Path.Combine(a.Home, ".claude", "projects", Env.Slug(dir), S1 + ".jsonl"), Rec(dir, "привет"));
        Set(a, "a.txt", "1"); Set(a, @"out\r\отчёт.md", "r"); Set(a, ".env", "SECRET"); Set(a, "empty.txt", ""); a.Files.Add(k);
        a.Sync(); Eq(Count("open"), 0, "без галочки открытых файлов нет");
        a.Ask[k] = true; var r = a.Sync(); Eq(web.View(), "work/a.txt=1 work/empty.txt= work/out/r/отчёт.md=r", "копия на Диске, без .env"); Eq(r.Shown, 3, "выложено"); Ok(a.Ask.Count == 0 && a.Open.ContainsKey(k), "включено");
        Ok(web.Files.All(f => f.Info.Props.All(p => Encoding.UTF8.GetByteCount(p.Key + p.Value) <= 124)), "пометки влезают"); Eq(a.Sync().Shown, 0, "повтор тихий");
        r = b.Sync(); Eq(Get(b, ".env"), "SECRET", "на другой ПК .env пришёл"); Ok(b.Open.ContainsKey(k), "другой ПК знает о копии"); Eq(r.Shown, 0, "и не выкладывает заново"); Eq(Count("root"), 1, "копия одна");
        Set(b, "a.txt", "2"); File.Delete(F(b, @"out\r\отчёт.md")); Set(b, "empty.txt", "e"); b.Sync(); Eq(web.View(), "work/a.txt=2 work/empty.txt=e", "другой ПК обновил копию"); Eq(Count("open"), 3, "пустые папки убраны");

        // на Диске файл удалили и поправили
        a.Sync(); web.Files.RemoveAll(f => f.Info.Name == "empty.txt"); web.Files.First(f => f.Info.Name == "a.txt").Data = new byte[] { 57 }; a.Sync(); Eq(web.View(), "work/a.txt=9 work/empty.txt=e", "удалённое вернулось"); Eq(Get(a, "a.txt"), "2", "правка на Диске не попала на ПК"); Set(a, "a.txt", "3"); a.Sync(); Eq(web.View(), "work/a.txt=3 work/empty.txt=e", "следующая правка перекрыла");
        // обрыв посреди выкладки
        Set(a, "c.txt", "c"); Set(a, "d.txt", "d"); a.Sync(); web.Files.RemoveAll(f => f.Info.Name == "c.txt" || f.Info.Name == "d.txt"); web.Fail = 1; bool broke = false; try { a.Sync(); } catch (CloudException) { broke = true; } Ok(broke, "обрыв виден"); a.Sync(); Eq(web.View(), "work/a.txt=3 work/c.txt=c work/d.txt=d work/empty.txt=e", "после обрыва продолжено");
        web.MakeFolder(null, "work", new Dictionary<string, string> { ["open"] = web.Files.First(f => f.Info.Prop("root") != null).Info.Prop("open"), ["root"] = "1" }, default); a.Sync(); Eq(Count("root"), 1, "лишняя копия убрана");

        b.Ask[k] = false; b.Sync(); Eq(Count("open"), 0, "копия убрана"); a.Sync(); Ok(a.Open.Count == 0 && Count("open") == 0, "и не вернулась"); Eq(Get(a, "a.txt"), "3", "файлы на ПК целы"); Eq(Get(b, "a.txt"), "3", "и на другом");
        foreach (var x in new[] { ".env", @"x\.env.local", "prod.env", "k.pem", "id_rsa", @".ssh\config", "client_secret_1.json" }) Ok(CloudSync.Secret(x), "секрет: " + x);
        foreach (var x in new[] { "main.py", "keys.md", "environment.txt" }) Ok(!CloudSync.Secret(x), "не секрет: " + x);
    }

    /// <summary>Два ПК одновременно впервые отправили одну и ту же сессию.</summary>
    static void Twins(string tmp)
    {
        var key = TransferKey.Generate(); FakeCloud one = new FakeCloud(), two = new FakeCloud();
        Pc New(string n, FakeCloud c, string text) { var h = Path.Combine(tmp, "tw", n, "u"); FakeTarget(h); var p = Path.Combine(h, "p"); W(Path.Combine(h, ".claude", "projects", Env.Slug(p), S1 + ".jsonl"), Rec(p, "общее").Replace("\"uuid\":\"", "\"uuid\":\"" + S2 + "\",\"x\":\"") + Rec(p, text)); return new Pc { Home = h, Name = n, Key = key, Cloud = c }; }
        Pc a = New("A", one, "от A"), b = New("B", two, "от B"); a.Sync(); b.Sync();
        one.Files.AddRange(two.Files); b.Cloud = one;
        a.Sync(); b.Sync(); a.Sync(); b.Sync(); var r = a.Sync();
        Eq(r.Uploaded + r.Downloaded, 0, "близнецы сошлись"); Eq(one.Files.GroupBy(f => f.Info.Props["unit"]).Max(g => g.Count()), 1, "лишний файл убран");
        foreach (var x in new[] { a, b }) { var all = string.Join("", new Scanner(x.Env).Scan().Where(i => i.Kind == Kinds.Cli).Select(i => Fs.ReadText(i.Sources[0].Path))); Ok(all.Contains("от A") && all.Contains("от B"), x.Name + ": обе версии у близнецов"); }
        Eq(a.Sessions, b.Sessions, "поровну у близнецов");
    }

    /// <summary>Клиент Google против местного сервера, который отвечает как Google.</summary>
    static void Google(string tmp)
    {
        var free = new TcpListener(IPAddress.Loopback, 0); free.Start(); int port = ((IPEndPoint)free.LocalEndpoint).Port; free.Stop();
        var root = "http://localhost:" + port; var http = new HttpListener(); http.Prefixes.Add(root + "/"); http.Start();
        var files = new Dictionary<string, JObject>(); var data = new Dictionary<string, byte[]>(); int flaky = 1, expired = 1, tokens = 0; string challenge = null; bool revoked = false;
        Task.Run(() =>
        {
            while (http.IsListening)
            {
                HttpListenerContext c; try { c = http.GetContext(); } catch (Exception) { return; }
                var q = c.Request; var path = q.Url.AbsolutePath; byte[] body; using (var m = new MemoryStream()) { q.InputStream.CopyTo(m); body = m.ToArray(); }
                var text = Encoding.UTF8.GetString(body); int code = 200; byte[] raw = null; JObject o = new JObject();
                if (path == "/token")
                {
                    var f = text.Split('&').Select(x => x.Split('=')).ToDictionary(x => x[0], x => Uri.UnescapeDataString(x[1]));
                    if (f["grant_type"] == "authorization_code")
                    {
                        using (var h = System.Security.Cryptography.SHA256.Create()) if (f["code"] != "код+1" || Convert.ToBase64String(h.ComputeHash(Encoding.ASCII.GetBytes(f["code_verifier"]))).TrimEnd('=').Replace('+', '-').Replace('/', '_') != challenge) code = 400;
                        o["refresh_token"] = "R"; o["scope"] = GoogleDrive.Scope;
                    }
                    else if (revoked || f["refresh_token"] != "R") { code = 400; o["error"] = "invalid_grant"; }
                    o["access_token"] = "T" + ++tokens; o["expires_in"] = 3600;
                }
                else if (q.Headers["Authorization"] != "Bearer T" + tokens || expired-- == 1) code = 401;
                else if (flaky-- == 1) code = 503;
                else if (path == "/drive/v3/about") o["user"] = new JObject { ["emailAddress"] = "a@example.com" };
                else if (path.StartsWith("/upload/") && q.HttpMethod != "PUT") { var id = path.EndsWith("/files") ? "f" + files.Count : path.Split('/').Last(); files[id] = JObject.Parse(text); c.Response.Headers["Location"] = root + "/put/" + id; }
                else if (path.StartsWith("/put/")) { var id = path.Split('/').Last(); data[id] = body; o["id"] = id; }
                else if (path == "/drive/v3/files" && q.HttpMethod == "POST") { files["hub"] = JObject.Parse(text); o["id"] = "hub"; }
                else if (path == "/drive/v3/files")
                {
                    bool hub = q.QueryString["q"].Contains("folder'"); var all = files.Where(f => (f.Key == "hub") == hub && f.Value["trashed"] == null).ToList(); int at = q.QueryString["pageToken"] == null ? 0 : 1; // по одному файлу на страницу
                    o["files"] = new JArray(all.Skip(at).Take(1).Select(f => new JObject { ["id"] = f.Key, ["name"] = f.Value["name"], ["appProperties"] = f.Value["appProperties"] })); if (at + 1 < all.Count) o["nextPageToken"] = "n";
                }
                else if (q.HttpMethod == "PATCH") files[path.Split('/').Last()]["trashed"] = true;
                else raw = data[path.Split('/').Last()];
                c.Response.StatusCode = code; raw = raw ?? Encoding.UTF8.GetBytes(o.ToString()); c.Response.OutputStream.Write(raw, 0, raw.Length); c.Response.Close();
            }
        });
        var urls = new GoogleDrive.Urls { Auth = root + "/auth", Token = root + "/token", Revoke = root + "/revoke", Api = root };
        var g = new GoogleDrive("id", "sec", null, urls) { Pause = TimeSpan.FromMilliseconds(5) };
        g.Login(u =>
        {
            var p = new Uri(u).Query.TrimStart('?').Split('&').Select(x => x.Split('=')).ToDictionary(x => x[0], x => Uri.UnescapeDataString(x[1])); challenge = p["code_challenge"]; Eq(p["scope"], GoogleDrive.Scope, "запрошено только drive.file");
            Task.Run(() => { using (var h = new HttpClient()) { var bad = h.GetAsync(p["redirect_uri"] + "/?code=evil&state=no").Result; Eq((int)bad.StatusCode, 404, "чужой ответ отклонён"); h.GetAsync(p["redirect_uri"] + "/?state=" + p["state"] + "&code=" + Uri.EscapeDataString("код+1")).Wait(); } });
        }, default);
        Eq(g.Refresh, "R", "вход"); Eq(g.Email(default), "a@example.com", "почта после 401 и 503");
        string s = Path.Combine(tmp, "g.bin"), d = Path.Combine(tmp, "g2.bin"); var bytes = new byte[300000]; new Random(1).NextBytes(bytes); File.WriteAllBytes(s, bytes);
        Eq(g.List(default).Count, 0, "пусто"); g.Upload(null, "x", new Dictionary<string, string> { ["rev"] = "1" }, s, default); g.Upload(null, "y", new Dictionary<string, string>(), s, default);
        var l = g.List(default); Eq(l.Count, 2, "страницы списка"); Eq(l[0].Prop("rev"), "1", "свойства"); g.Upload(l[0].Id, "x", new Dictionary<string, string> { ["rev"] = "2" }, s, default); Eq(g.List(default)[0].Prop("rev"), "2", "замена файла");
        g.Download(l[0].Id, d, default); Ok(File.ReadAllBytes(d).SequenceEqual(bytes), "скачано без искажений"); g.Trash(l[1].Id, default); Eq(g.List(default).Count, 1, "в корзине");
        revoked = true; bool auth = false; try { new GoogleDrive("id", "sec", "R", urls).List(default); } catch (CloudAuthException) { auth = true; } Ok(auth, "отозванный доступ распознан");
        using (var stop = new CancellationTokenSource(100)) { bool off = false; try { g.Login(_ => { }, stop.Token); } catch (OperationCanceledException) { off = true; } Ok(off, "вход отменяется"); }
        W(s, "{\"web\":{}}"); bool web = false; try { GoogleDrive.ReadClient(s); } catch (CloudException) { web = true; } Ok(web, "клиент для сайта не подходит"); W(s, "{\"installed\":{\"client_id\":\"i\",\"client_secret\":\"s\"}}"); Eq(GoogleDrive.ReadClient(s).Value, "s", "файл клиента");
        http.Stop();
    }

    static void Moments(string tmp)
    {
        var f = Path.Combine(tmp, "t.jsonl"); string A(string stop) => "{\"type\":\"assistant\",\"message\":{\"stop_reason\":" + (stop == null ? "null" : "\"" + stop + "\"") + "}}\n"; const string tail = "{\"type\":\"cost-state\"}\n{\"type\":\"mode\"}\n";
        void T(string text, bool want, string what) { W(f, text); Eq(Turn.Finished(f), want, what); }
        T(A("tool_use") + "{\"type\":\"user\"}\n" + A("end_turn") + tail, true, "ответ закончен"); T(A("end_turn") + "{\"type\":\"user\"}\n" + tail, false, "ждём ответа"); T(A("tool_use") + tail, false, "работает инструмент"); T(A(null), false, "ответ пишется"); T(A("end_turn") + "{\"type\":\"us", true, "недописанная строка");
        T("{\"type\":\"event_msg\",\"payload\":{\"type\":\"task_complete\"}}\n", true, "Codex закончил"); T("{\"type\":\"event_msg\",\"payload\":{\"type\":\"task_complete\"}}\n{\"type\":\"event_msg\",\"payload\":{\"type\":\"task_started\"}}\n", false, "Codex начал");
        var c = new CloudConfig { Every = 0, At = "21:30" }; var d = new DateTime(2026, 12, 22, 10, 0, 0); Eq(c.Next(d), d.Date.AddHours(21.5), "сегодня в 21:30"); Eq(c.Next(d.Date.AddHours(21.5)), d.Date.AddDays(1).AddHours(21.5), "уже было — завтра"); c.Every = 30; Eq(c.Next(d), d.AddMinutes(30), "через полчаса");
        Ok(!CloudConfig.TryTime("25:00", out _) && !CloudConfig.TryTime("9", out _) && CloudConfig.TryTime("9:05", out _), "разбор времени");
        c = CloudConfig.Load(tmp); c.Refresh = CloudConfig.Hide("секрет"); c.Key = CloudConfig.Hide("K"); c.OnReply = true; c.Save(); Ok(!Fs.ReadText(Path.Combine(c.Dir, "cloud.json")).Contains("секрет"), "вход не лежит открыто"); c = CloudConfig.Load(tmp); Eq(CloudConfig.Reveal(c.Refresh), "секрет", "вход читается"); Ok(c.Auto, "автоматика"); c.Forget(); Ok(!CloudConfig.Load(tmp).Connected, "отключение");
    }
}

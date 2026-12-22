using System;
using System.Collections.Generic;
using System.IO;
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
        public class F { public CloudFile Info; public byte[] Data; }
        public List<F> Files = new List<F>(); public int Downloads, Fail;
        public List<CloudFile> List(CancellationToken ct) => Files.Select(f => new CloudFile { Id = f.Info.Id, Name = f.Info.Name, Props = new Dictionary<string, string>(f.Info.Props) }).ToList();
        public void Upload(string id, string name, IDictionary<string, string> props, string file, CancellationToken ct)
        {
            if (Fail > 0) { Fail--; throw new CloudException("нет связи"); }
            var f = Files.FirstOrDefault(x => x.Info.Id == id);
            if (f == null) Files.Add(f = new F { Info = new CloudFile { Id = Guid.NewGuid().ToString() } });
            f.Info.Name = name; f.Info.Props = new Dictionary<string, string>(props); f.Data = File.ReadAllBytes(file);
        }
        public void Download(string id, string file, CancellationToken ct) { Downloads++; File.WriteAllBytes(file, Files.First(x => x.Info.Id == id).Data); }
        public void Trash(string id, CancellationToken ct) => Files.RemoveAll(x => x.Info.Id == id);
    }

    class Pc
    {
        public string Home, Name, Key; public FakeCloud Cloud; public bool Busy; public CloudState State;
        public Env Env => Env.Detect(Home);
        public CloudReport Sync()
        {
            State = CloudState.Load(Path.Combine(Home, "state.json")); // как после перезапуска программы
            var r = new CloudSync(Env, Cloud, Key, State, true, a => Busy) { Device = Name }.Run();
            Eq(r.Warnings.Count, 0, Name + ": замечания " + string.Join("; ", r.Warnings));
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

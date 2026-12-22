using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using ClaudeTransfer.Core;
using Newtonsoft.Json.Linq;

static partial class Tests
{
    static int failed, passed;
    static void Ok(bool c, string what) { if (c) passed++; else { failed++; Console.WriteLine("  FAIL " + what); } }
    static void Eq(object a, object b, string what) => Ok(Equals(a, b), what + ": получено «" + a + "», ожидалось «" + b + "»");

    const string AccA = "aaaaaaaa-0000-4000-8000-000000000001", OrgA = "aaaaaaaa-0000-4000-8000-000000000002";
    const string AccB = "bbbbbbbb-0000-4000-8000-000000000001", OrgB = "bbbbbbbb-0000-4000-8000-000000000002";
    const string S1 = "11111111-0000-4000-8000-000000000001", S2 = "22222222-0000-4000-8000-000000000002", S3 = "33333333-0000-4000-8000-000000000003";

    static int Main(string[] a)
    {
        Console.OutputEncoding = Encoding.UTF8;
        var tmp = Path.GetFullPath(Path.Combine(a[1], a[0]));
        if (Fs.DirExists(tmp)) Directory.Delete(Fs.Long(tmp), true);
        Directory.CreateDirectory(tmp);
        if (a[0] == "synthetic") { Synthetic(tmp); Detection(tmp); Hostile(tmp); Encryption(tmp); } else if (a[0] == "gpt") { Codex(tmp); Chats(tmp); Syncing(tmp); Units(); } else if (a[0] == "cloud") { Cloud(tmp); SessionFiles(tmp); Twins(tmp); Google(tmp); Moments(tmp); } else Real(tmp);
        Console.WriteLine(a[0] + ": passed " + passed + ", failed " + failed);
        return failed;
    }

    static void W(string p, string t) => Fs.WriteText(p, t);
    static string J(string s) => s.Replace("\\", "\\\\");

    static Env FakeTarget(string home, string sub = @"AppData\Local\Claude-Data\claude_x")
    {
        var d = Path.Combine(home, sub);
        W(Path.Combine(d, "config.json"), new JObject { ["lastKnownAccountUuid"] = AccB, ["lastActiveOrgUuid"] = OrgB }.ToString());
        W(Path.Combine(d, "claude_desktop_config.json"), "{\"preferences\":{\"keep\":1}}");
        W(Path.Combine(home, ".claude.json"), "{\"oauthAccount\":{\"x\":\"target\"},\"big\":1797809357707}");
        return Env.Detect(home);
    }

    static void Synthetic(string tmp)
    {
        // Старый ПК: данные в папке пакета Store, на новом — в Claude-Data
        var home = Path.Combine(tmp, "Старый user");
        var data = Path.Combine(home, @"AppData\Local\Packages\Claude_abc\LocalCache\Roaming\Claude");
        var scratch = Path.Combine(data, "scratch-workspaces", AccA, OrgA, "scratch-1");
        var proj = Path.Combine(home, "work", "Мой проект");
        const string ext = @"Q:\gone\proj";
        W(Path.Combine(data, "config.json"), new JObject { ["lastKnownAccountUuid"] = AccA, ["lastActiveOrgUuid"] = OrgA, ["oauth:tokenCache"] = "SECRET-LOGIN" }.ToString());
        W(Path.Combine(data, "claude_desktop_config.json"), new JObject {
            ["mcpServers"] = new JObject { ["fsrv"] = new JObject { ["command"] = "node", ["args"] = new JArray(home + @"\srv\i.js") } },
            ["preferences"] = new JObject { ["epitaxyPrefs"] = new JObject { ["starred-local-code-sessions"] = new JArray("local_1"),
                ["dframe-group-scopes"] = new JObject { [AccA + "/" + OrgA] = "g" }, ["other"] = 5 } } }.ToString());
        var sess = Path.Combine(data, "claude-code-sessions", AccA, OrgA);
        string Meta(string id, string cli, string cwd, string title) => new JObject { ["sessionId"] = id, ["cliSessionId"] = cli, ["cwd"] = cwd, ["originCwd"] = cwd,
            ["folderPlace"] = new JObject { ["realPath"] = cwd }, ["title"] = title, ["createdAt"] = 1797000000000, ["lastActivityAt"] = 1797000001000, ["isArchived"] = false, ["turnOpenAt"] = 5 }.ToString();
        W(Path.Combine(sess, "local_1.json"), Meta("local_1", S1, scratch, "Первая"));
        W(Path.Combine(sess, "local_2.json"), Meta("local_2", S2, ext, "Внешняя"));
        W(Path.Combine(sess, "scheduled-tasks.json"), "{\"scheduledTasks\":[{\"id\":\"daily\",\"cronExpression\":\"0 9 * * *\",\"cwd\":\"" + J(proj) + "\"}]}");
        W(Path.Combine(scratch, "result.txt"), "файл сессии");
        var longRel = string.Join("\\", Enumerable.Repeat("очень-длинная-папка-внутри-сессии", 9)) + "\\f.txt";
        W(Path.Combine(scratch, longRel), "long");

        var cd = Path.Combine(home, ".claude");
        string Line(string cwd, string text) => "{\"type\":\"user\",\"cwd\":\"" + J(cwd) + "\",\"message\":{\"role\":\"user\",\"content\":\"" + text + "\"}}\n";
        var inText = "путь " + J(J("\"cwd\":\"" + scratch + "\"")).Replace("\"", "\\\"");
        W(Path.Combine(cd, "projects", Env.Slug(scratch), S1 + ".jsonl"), Line(scratch, inText) + Line(scratch + @"\sub", "два") + "{\"type\":\"assistant\"");
        W(Path.Combine(cd, "projects", Env.Slug(scratch), S1, "subagents", "agent-1.jsonl"), Line(scratch, "агент"));
        W(Path.Combine(cd, "projects", Env.Slug(scratch), "memory", "MEMORY.md"), "- память");
        W(Path.Combine(cd, "projects", Env.Slug(ext), S2 + ".jsonl"), Line(ext, "внешняя"));
        W(Path.Combine(cd, "projects", Env.Slug(proj), S3 + ".jsonl"), Line(proj, "Вопрос из терминала"));
        W(Path.Combine(cd, "file-history", S1, "h@v1"), "old");
        W(Path.Combine(cd, "skills", "sk", "SKILL.md"), "---\nname: sk\ndescription: Полезный скилл\n---\n");
        W(Path.Combine(cd, "commands", "go.md"), "go");
        W(Path.Combine(cd, "scheduled-tasks", "daily", "SKILL.md"), "daily");
        W(Path.Combine(cd, "settings.json"), new JObject { ["model"] = "opus", ["hooks"] = "python \"" + home + "\\.claude\\hooks\\a.py\"", ["permissions"] = new JObject { ["allow"] = new JArray("Bash(ls)") } }.ToString());
        W(Path.Combine(cd, ".credentials.json"), "SECRET-LOGIN");
        W(Path.Combine(cd, "plugins", "installed_plugins.json"), new JObject { ["plugins"] = new JObject { ["p@m"] = new JArray(new JObject { ["installPath"] = cd + @"\plugins\cache\p" }) } }.ToString());
        W(Path.Combine(cd, "plugins", "cache", "p", "x.md"), "x");
        W(Path.Combine(cd, "history.jsonl"), "{\"display\":\"a\",\"timestamp\":1,\"project\":\"" + J(proj) + "\"}\n");
        W(Path.Combine(home, ".claude.json"), new JObject { ["oauthAccount"] = "SECRET-LOGIN", ["machineID"] = "SECRET-LOGIN", ["mcpServers"] = new JObject { ["api"] = new JObject { ["type"] = "http", ["url"] = "https://x", ["headers"] = new JObject { ["K"] = "v" } } },
            ["projects"] = new JObject { [scratch.Replace('\\', '/')] = new JObject { ["hasTrustDialogAccepted"] = true, ["lastCost"] = 3 } } }.ToString());

        var src = Env.Detect(home);
        Eq(src.DataRoot, data, "поиск данных Store");
        var items = new Scanner(src).Scan();
        foreach (var k in new[] { Kinds.Desktop, Kinds.Cli, Kinds.Memory, Kinds.Skill, Kinds.Mcp, Kinds.Plugin, Kinds.Command, Kinds.Settings, Kinds.Schedule, Kinds.Folder })
            Ok(items.Any(i => i.Kind == k) || k == Kinds.Folder, "найдено: " + k);
        Eq(items.Count(i => i.Kind == Kinds.Desktop), 2, "сессий приложения");
        Eq(items.Single(i => i.Kind == Kinds.Cli).Title, "Вопрос из терминала", "заголовок сессии терминала");
        W(Path.Combine(proj, "code.py"), "print()");
        items.RemoveAll(i => i.Kind == Kinds.Folder);
        items.Add(Scanner.MakeFolder(proj));

        var file = Path.Combine(tmp, "out.zip");
        var er = Exporter.Export(src, items, file);
        Eq(er.Warnings.Count, 0, "предупреждения экспорта " + string.Join(";", er.Warnings));
        using (var z = ZipFile.OpenRead(file))
            foreach (var e in z.Entries) using (var r = new StreamReader(e.Open())) Ok(!r.ReadToEnd().Contains("SECRET-LOGIN"), "данные входа попали в архив: " + e.FullName);

        var h2 = Path.Combine(tmp, "Новый");
        var env = FakeTarget(h2);
        using (var arc = new Archive(file))
        {
            var folders = Importer.SuggestFolders(env, arc.Manifest, arc.Manifest.Items);
            Eq(folders.Count, 1, "внешних папок");
            Eq(folders[0].Value, Path.Combine(h2, "ClaudeImported", "gone", "proj"), "замена для отсутствующего диска");
            var map = folders.ToDictionary(x => x.Key, x => x.Value);
            var r = new Importer(env, arc, Conflict.Newer, map).Run(arc.Manifest.Items);
            Eq(r.Warnings.Count, 0, "предупреждения импорта " + string.Join("; ", r.Warnings));
            Eq(r.Skipped, 0, "пропущено при первом импорте");

            var j = Js.Load(Path.Combine(env.SessionsDir, "local_1.json"));
            var ns = Path.Combine(env.DataRoot, "scratch-workspaces", AccB, OrgB, "scratch-1");
            CheckSession(env, "local_1", S1);
            CheckSession(env, "local_2", S2);
            Eq(j.Str("cwd").Length > 0 && File.Exists(Fs.Long(Path.Combine(j.Str("cwd"), "result.txt"))), true, "файлы сессии на месте");
            Ok(Fs.FileExists(Path.Combine(j.Str("cwd"), longRel)), "длинный путь перенесён");
            Ok(j["turnOpenAt"] == null, "открытый ход снят");
            Eq(Js.Load(Path.Combine(env.SessionsDir, "local_2.json")).Str("cwd"), folders[0].Value, "внешняя папка заменена");
            var pd = Path.Combine(env.ClaudeDir, "projects", Env.Slug(j.Str("cwd")));
            var text = Fs.ReadText(Path.Combine(pd, S1 + ".jsonl"));
            Eq(text.Split('\n').Length, 3, "недописанная строка отброшена");
            Eq((string)Js.Parse(text.Split('\n')[1])["cwd"], j.Str("cwd") + @"\sub", "cwd подпапки");
            Eq((string)Js.Parse(text.Split('\n')[0])["message"]["content"], (string)Js.Parse(Line("x", inText))["message"]["content"], "текст переписки не изменён");
            Ok(Fs.FileExists(Path.Combine(pd, S1, "subagents", "agent-1.jsonl")) && Fs.FileExists(Path.Combine(pd, "memory", "MEMORY.md")), "субагенты и память");
            Ok(Fs.FileExists(Path.Combine(env.ClaudeDir, "projects", Env.Slug(Path.Combine(h2, "work", "Мой проект")), S3 + ".jsonl")), "сессия терминала");
            Ok(Fs.FileExists(Path.Combine(h2, "work", "Мой проект", "code.py")), "папка проекта");
            Ok(Fs.FileExists(Path.Combine(env.ClaudeDir, "file-history", S1, "h@v1")), "история правок");
            Ok(Fs.FileExists(Path.Combine(env.ClaudeDir, "skills", "sk", "SKILL.md")) && Fs.FileExists(Path.Combine(env.ClaudeDir, "commands", "go.md")), "скилл и команда");
            Eq(Js.Load(Path.Combine(env.ClaudeDir, "settings.json")).Str("hooks"), "python \"" + h2 + "\\.claude\\hooks\\a.py\"", "путь внутри команды хука");
            Eq((string)Js.Load(Path.Combine(env.ClaudeDir, "plugins", "installed_plugins.json"))["plugins"]["p@m"][0]["installPath"], h2 + @"\.claude\plugins\cache\p", "путь плагина");
            var cj = Js.Load(env.ClaudeJson);
            Eq((string)cj["oauthAccount"]["x"], "target", "вход нового ПК сохранён");
            Eq((long)cj["big"], 1797809357707L, "числа не искажены");
            Eq((string)cj["mcpServers"]["api"]["headers"]["K"], "v", "коннектор Claude Code");
            Eq((bool?)cj["projects"][j.Str("cwd").Replace('\\', '/')]?["hasTrustDialogAccepted"], true, "доверие к папке");
            var dj = Js.Load(Path.Combine(env.DataRoot, "claude_desktop_config.json"));
            Eq((string)dj["mcpServers"]["fsrv"]["args"][0], h2 + @"\srv\i.js", "коннектор приложения");
            Eq((int)dj["preferences"]["keep"], 1, "настройки нового ПК сохранены");
            Ok(dj["preferences"]["epitaxyPrefs"]["other"] == null, "лишние настройки не перенесены");
            Eq((string)dj["preferences"]["epitaxyPrefs"]["dframe-group-scopes"][AccB + "/" + OrgB], "g", "группы привязаны к новому аккаунту");
            Eq((string)Js.Load(Path.Combine(env.SessionsDir, "scheduled-tasks.json"))["scheduledTasks"][0]["cwd"], Path.Combine(h2, "work", "Мой проект"), "расписание");
            Ok(Fs.FileExists(r.Backup), "резервная копия");

            // Повторный импорт ничего не дублирует и не затирает более новое
            W(Path.Combine(env.SessionsDir, "local_1.json"), new JObject(j) { ["title"] = "Новее", ["lastActivityAt"] = 1797999999999 }.ToString());
            var r2 = new Importer(env, arc, Conflict.Newer, map).Run(arc.Manifest.Items);
            Eq(Js.Load(Path.Combine(env.SessionsDir, "local_1.json")).Str("title"), "Новее", "более новая сессия сохранена");
            Eq(((JArray)Js.Load(Path.Combine(env.SessionsDir, "scheduled-tasks.json"))["scheduledTasks"]).Count, 1, "расписание не задвоилось");
            Eq(File.ReadAllLines(Path.Combine(env.ClaudeDir, "history.jsonl")).Length, 1, "история не задвоилась");
            new Importer(env, arc, Conflict.Overwrite, map).Run(arc.Manifest.Items);
            Eq(Js.Load(Path.Combine(env.SessionsDir, "local_1.json")).Str("title"), "Первая", "режим замены");

            // ПК без приложения: остальное всё равно переносится
            var cliOnly = Env.Detect(Path.Combine(tmp, "Только CLI"));
            var r3 = new Importer(cliOnly, arc, Conflict.Newer).Run(arc.Manifest.Items);
            Ok(r3.Warnings.Count > 0 && Fs.FileExists(Path.Combine(cliOnly.ClaudeDir, "skills", "sk", "SKILL.md")), "импорт без приложения");

            // Очень длинное имя пользователя: имя папки проекта не должно превысить предел
            var eL = FakeTarget(Path.Combine(tmp, new string('u', 90)));
            new Importer(eL, arc, Conflict.Newer).Run(arc.Manifest.Items);
            CheckSession(eL, "local_1", S1);
        }
    }

    static void CheckSession(Env env, string id, string cli)
    {
        var cwd = Js.Load(Path.Combine(env.SessionsDir, id + ".json")).Str("cwd");
        Ok(Fs.DirExists(cwd), id + ": рабочая папка существует " + cwd);
        Ok(Env.Slug(cwd).Length <= 200, id + ": длина имени папки");
        var t = Path.Combine(env.ClaudeDir, "projects", Env.Slug(cwd), cli + ".jsonl");
        Ok(Fs.FileExists(t), id + ": стенограмма там, где её ищет Claude Code");
        if (Fs.FileExists(t))
            using (var r = new StreamReader(Fs.OpenShared(t)))
            {
                string l;
                while ((l = r.ReadLine()) != null)
                    if (l.Contains("\"cwd\":\"")) { var c = Js.Parse(l).Str("cwd"); if (c != null) { Ok(c.StartsWith(cwd, StringComparison.OrdinalIgnoreCase), id + ": cwd в стенограмме " + c); break; } }
            }
    }

    static void Detection(string tmp)
    {
        foreach (var sub in new[] { @"AppData\Roaming\Claude", @"AppData\Local\Claude-Data\claude_zzz", @"AppData\Local\Packages\Claude_q\LocalCache\Roaming\Claude", @"AppData\Local\Claude-3p" })
        {
            var h = Path.Combine(tmp, "d" + Env.Slug(sub));
            var e = FakeTarget(h, sub);
            Eq(e.DataRoot, Path.Combine(h, sub), "автопоиск " + sub);
            Ok(e.HasAccount, "аккаунт " + sub);
            Eq(Env.FindInside(h, Env.IsDataRoot) != null || sub.Contains("Packages"), true, "поиск внутри выбранной папки " + sub);
        }
        var c = Path.Combine(tmp, "cfg");
        W(Path.Combine(c, ".claude-work", "settings.json"), "{}");
        Eq(Env.Detect(c).ClaudeDir, Path.Combine(c, ".claude-work"), "нестандартная папка .claude-work");
        Ok(Env.Detect(Path.Combine(tmp, "empty")).DataRoot == null, "пустой ПК");
    }

    static void Hostile(string tmp)
    {
        var f = Path.Combine(tmp, "evil.zip");
        using (var z = ZipFile.Open(f, ZipArchiveMode.Create))
        {
            void Put(string n, string t) { using (var w = new StreamWriter(z.CreateEntry(n).Open())) w.Write(t); }
            Put("items/0/claude/../../evil.txt", "x");
            Put("manifest.json", "{\"App\":\"ClaudeTransfer\",\"FormatVersion\":1,\"Items\":[{\"Kind\":\"command\",\"Id\":\"e\",\"Title\":\"e\",\"Index\":0}]}");
        }
        var h = Path.Combine(tmp, "victim", "home");
        using (var arc = new Archive(f)) Eq(new Importer(Env.Detect(h), arc, Conflict.Overwrite).Run(arc.Manifest.Items).Warnings.Count, 1, "выход за пределы папки отклонён");
        Ok(!Directory.GetFiles(tmp, "evil.txt", SearchOption.AllDirectories).Any(), "файл вне папки не создан");
        var bad = Path.Combine(tmp, "bad.zip"); File.WriteAllText(bad, "нет");
        try { new Archive(bad); Ok(false, "не архив"); } catch (InvalidDataException) { Ok(true, ""); }
    }

    static void Throws<T>(Action a, string what) where T : Exception
    {
        try { a(); Ok(false, what + ": ошибки не было"); } catch (T) { Ok(true, what); } catch (Exception e) { Ok(false, what + ": " + e.GetType().Name + " " + e.Message); }
    }

    static void Encryption(string tmp)
    {
        var home = Path.Combine(tmp, "enc");
        var skill = Path.Combine(home, ".claude", "skills", "big");
        W(Path.Combine(skill, "SKILL.md"), "МЕТКА-ОТКРЫТОГО-ТЕКСТА");
        var rnd = new Random(7); var big = new byte[300000]; rnd.NextBytes(big);
        File.WriteAllBytes(Path.Combine(skill, "a.png"), big); // без сжатия, больше четырёх блоков
        var src = Env.Detect(home);
        string key = TransferKey.Generate(), f = Path.Combine(tmp, "e.ctenc");
        Eq(key.Length, 39, "длина ключа"); Ok(key != TransferKey.Generate(), "ключи разные");
        Exporter.Export(src, new Scanner(src).Scan(), f, null, default, key);
        var raw = File.ReadAllBytes(f);
        var latin = Encoding.GetEncoding(28591).GetString(raw);
        Ok(!latin.Contains("manifest.json") && !latin.Contains("SKILL.md") && !latin.Contains("PK\u0003\u0004"), "в файле не видно содержимого");
        Throws<KeyException>(() => new Archive(f), "без ключа");
        Throws<KeyException>(() => new Archive(f, TransferKey.Generate()), "чужой ключ");
        Throws<KeyException>(() => new Archive(f, "1234"), "короткий ключ");
        var h2 = Path.Combine(tmp, "enc2");
        using (var a = new Archive(f, " " + key.ToLower().Replace("-", " ") + "\r\n"))
        {
            Ok(a.Encrypted, "признак шифрования");
            Eq(new Importer(Env.Detect(h2), a, Conflict.Newer).Run(a.Manifest.Items).Warnings.Count, 0, "импорт зашифрованного");
        }
        Ok(File.ReadAllBytes(Path.Combine(h2, ".claude", "skills", "big", "a.png")).SequenceEqual(big), "данные совпадают");

        // Порча, обрезка по границе блока и перестановка блоков
        int hd = 72, bl = 65600;
        void Bad(byte[] b, string what)
        {
            var p = Path.Combine(tmp, "bad.ctenc"); File.WriteAllBytes(p, b);
            Throws<InvalidDataException>(() => { using (var a = new Archive(p, key)) foreach (var i in a.Manifest.Items) foreach (var e in a.Entries(i)) using (var s = e.Open()) s.CopyTo(Stream.Null); }, what);
        }
        var x = (byte[])raw.Clone(); x[hd + bl + 1000] ^= 1; Bad(x, "изменён байт");
        Bad(raw.Take(hd + 2 * bl).ToArray(), "обрезан по границе блока");
        Bad(raw.Take(raw.Length - 5).ToArray(), "обрезан хвост");
        x = (byte[])raw.Clone(); Array.Copy(raw, hd + bl, x, hd + 2 * bl, bl); Array.Copy(raw, hd + 2 * bl, x, hd + bl, bl); Bad(x, "блоки переставлены");

        // Размеры около границ блока
        foreach (var n in new[] { 0, 1, 65535, 65536, 65537, 131072 })
        {
            var m = new MemoryStream(); var data = big.Take(n).ToArray();
            using (var e = new EncryptStream(m, key)) { e.Write(data, 0, n); e.Complete(); }
            using (var d = new DecryptStream(m, key)) { var o = new MemoryStream(); d.CopyTo(o); Ok(d.Length == n && o.ToArray().SequenceEqual(data), "размер " + n); }
        }
    }

    static void Real(string tmp)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var src = Env.Detect();
        Console.WriteLine("приложение: " + string.Join(" | ", src.DataRoots) + "\nclaude code: " + string.Join(" | ", src.ClaudeDirs));
        var items = new Scanner(src).Scan();
        foreach (var g in items.GroupBy(i => i.Kind)) Console.WriteLine("  " + g.Key + ": " + g.Count() + ", " + Fs.Size(g.Sum(i => i.Bytes)) + " — " + string.Join("; ", g.Take(3).Select(i => i.Title)));
        Console.WriteLine("scan " + sw.ElapsedMilliseconds + " ms");
        foreach (var i in items.Where(i => i.Kind == Kinds.Desktop)) Ok(i.ProjectCwd != null && Env.Slug(i.ProjectCwd) == i.ProjectDir, "правило имени папки: " + i.Title);
        var file = Path.Combine(tmp, "real.ctenc");
        var key = TransferKey.Generate();
        var r = Exporter.Export(src, items, file, null, default, key);
        Console.WriteLine("export " + sw.ElapsedMilliseconds + " ms, " + r.Files + " файлов, " + Fs.Size(r.Bytes) + "\n" + string.Join("\n", r.Warnings.Take(5)));
        var env = FakeTarget(Path.Combine(tmp, "Другой ПК"));
        using (var arc = new Archive(file, key))
        {
            var ir = new Importer(env, arc, Conflict.Newer).Run(arc.Manifest.Items);
            Console.WriteLine("import " + sw.ElapsedMilliseconds + " ms, " + ir.Files + " файлов\n" + string.Join("\n", ir.Warnings.Take(5)));
            Eq(ir.Warnings.Count, 0, "предупреждения");
            foreach (var i in arc.Manifest.Items.Where(i => i.Kind == Kinds.Desktop)) CheckSession(env, i.Id, Path.GetFileNameWithoutExtension(arc.Entries(i).First(e => e.FullName.Contains("/project/") && e.FullName.EndsWith(".jsonl")).Name));
            Eq(new Scanner(env).Scan().Count(i => i.Kind == Kinds.Desktop), items.Count(i => i.Kind == Kinds.Desktop), "все сессии видны на новом ПК");
        }
        // Настоящие сессии: в ChatGPT и сверка, что переписка совпала до последнего сообщения
        env = Env.Detect(env.Home); var plan = Sync.Compare(env, All(env)); int sessions = plan.Items.Count(i => Kinds.IsSession(i.Kind));
        var sr = Sync.Run(env, plan.Items);
        Console.WriteLine("преобразовано " + sessions + " сессий, всего " + sr.Done + ", " + sw.ElapsedMilliseconds + " ms, замечаний " + sr.Warnings.Count);
        Eq(sr.Warnings.Count, 0, "преобразование: " + string.Join("; ", sr.Warnings.Select(w => w.Split(':').Last())));
        plan = Sync.Compare(env, All(env)); Eq(plan.Items.Count, 0, "после преобразования различий нет: " + string.Join(", ", plan.Items.Select(i => i.App + "/" + i.Kind + "/" + i.Detail))); Eq(plan.Same, sessions, "совпавших сессий");
        Directory.Delete(Fs.Long(tmp), true); // копия личных данных больше не нужна
    }

    // ---------- Codex, преобразование и синхронизация ----------

    const string X1 = "019b0000-0000-7000-8000-000000000001", X2 = "019b0000-0000-7000-8000-000000000002", X3 = "019b0000-0000-7000-8000-000000000003", X4 = "019b0000-0000-7000-8000-000000000004";

    static string R(string type, JObject p, int sec = 0, int ordinal = -1)
    {
        var j = new JObject { ["timestamp"] = "2026-12-01T10:00:" + sec.ToString("00") + ".000Z" };
        if (ordinal >= 0) j["ordinal"] = ordinal;
        j["type"] = type; j["payload"] = p;
        return j.ToString(Newtonsoft.Json.Formatting.None) + "\n";
    }
    static string Msg(string role, string text, int sec, int ord = -1) => R("response_item", new JObject { ["type"] = "message", ["role"] = role, ["content"] = new JArray(new JObject { ["type"] = role == "assistant" ? "output_text" : "input_text", ["text"] = text }) }, sec, ord);
    static string Meta(string id, string cwd, JObject extra = null, int ord = -1)
    {
        var p = new JObject { ["session_id"] = id, ["id"] = id, ["timestamp"] = "2026-12-01T10:00:00.000Z", ["cwd"] = cwd, ["originator"] = "codex_desktop", ["cli_version"] = "0.179.0", ["source"] = "vscode", ["model_provider"] = "openai" };
        if (extra != null) p.Merge(extra);
        return R("session_meta", p, 0, ord);
    }
    static string Roll(string id) => @"sessions\2026\12\01\rollout-2026-12-01T10-00-00-" + id + ".jsonl";

    static string MakeCodex(string home)
    {
        var cx = Path.Combine(home, ".codex"); var proj = Path.Combine(home, "work", "Проект X");
        W(Path.Combine(cx, "auth.json"), "SECRET-LOGIN");
        W(Path.Combine(cx, Roll(X1)), Meta(X1, proj, new JObject { ["account_scoped"] = true, ["creator_account_id"] = "acc", ["base_instructions"] = new JObject { ["text"] = "sys" } })
            + R("turn_context", new JObject { ["cwd"] = proj, ["workspace_roots"] = new JArray(proj), ["model"] = "gpt" })
            + Msg("developer", "служебное", 1) + Msg("user", "<environment_context>\n<cwd>x</cwd></environment_context>", 1)
            + R("event_msg", new JObject { ["type"] = "user_message", ["message"] = "Почини сборку" }, 2) + Msg("user", "Почини сборку", 2)
            + R("response_item", new JObject { ["type"] = "function_call", ["name"] = "shell", ["arguments"] = "{\"command\":[\"dotnet\",\"build\"]}", ["call_id"] = "c" }, 3)
            + R("response_item", new JObject { ["type"] = "function_call_output", ["call_id"] = "c", ["output"] = "ok" }, 4)
            + Msg("assistant", "Готово", 5) + Msg("user", "Лишнее", 6) + Msg("assistant", "Лишний ответ", 7) + R("event_msg", new JObject { ["type"] = "thread_rolled_back", ["num_turns"] = 1 }, 8));
        W(Path.Combine(cx, Roll(X2)), Meta(X2, proj, new JObject { ["source"] = new JObject { ["subagent"] = new JObject { ["thread_spawn"] = new JObject { ["parent_thread_id"] = X1 } } } }) + Msg("user", "подзадача", 1));
        W(Path.Combine(cx, "archived_sessions", Path.GetFileName(Roll(X3))), Meta(X3, proj) + Msg("user", "Старый вопрос", 1) + Msg("assistant", "Старый ответ", 2));
        W(Path.Combine(cx, "session_index.jsonl"), "{\"id\":\"" + X1 + "\",\"thread_name\":\"Сборка\",\"updated_at\":\"2026-12-01T10:00:00Z\"}\n");
        W(Path.Combine(cx, "config.toml"), "# мой комментарий\nmodel = \"gpt-x\"\n\n[projects.'" + proj + "']\ntrust_level = \"trusted\"\n\n[mcp_servers.docs]\ncommand = \"node\"\nargs = [\"" + J(home) + "\\\\srv\\\\a.js\"]\n[mcp_servers.docs.env]\nKEY = \"k\"\n\n[mcp_servers.web]\nurl = \"https://e.test/mcp\"\nbearer_token_env_var = \"TOK\"\n");
        W(Path.Combine(cx, "AGENTS.md"), "Отвечай по-русски");
        W(Path.Combine(cx, "prompts", "rev.md"), "Проверь код");
        W(Path.Combine(cx, "skills", ".system", "s", "SKILL.md"), "встроенный");
        W(Path.Combine(home, ".agents", "skills", "gsk", "SKILL.md"), "---\nname: gsk\ndescription: Скилл GPT\n---\n");
        return cx;
    }

    static void Codex(string tmp)
    {
        var home = Path.Combine(tmp, "gpt A"); MakeCodex(home);
        var src = Env.Detect(home); Ok(src.HasCodex, "папка Codex найдена");
        var items = new CodexScanner(src).Scan();
        Ok(items.All(i => i.App == Apps.Gpt || i.Kind == Kinds.Folder), "принадлежность объектов");
        Eq(items.Count(i => i.Kind == Kinds.Codex), 2, "сессий Codex (подагент внутри основной)");
        var s1 = items.Single(i => i.Id == X1); Eq(s1.Title, "Сборка", "имя сессии"); Eq(s1.Sources.Count, 2, "файлы подагента");
        Eq(items.Single(i => i.Id == X3).Title, "Старый вопрос", "имя из первого вопроса");
        Eq(items.Count(i => i.Kind == Kinds.Skill), 1, "скиллы без встроенных"); Eq(items.Count(i => i.Kind == Kinds.Mcp), 2, "коннекторы Codex");
        items.RemoveAll(i => i.Kind == Kinds.Folder);
        var file = Path.Combine(tmp, "gpt.zip"); Eq(Exporter.Export(src, items, file).Warnings.Count, 0, "экспорт Codex");
        using (var z = ZipFile.OpenRead(file)) foreach (var e in z.Entries) using (var r = new StreamReader(e.Open())) Ok(!r.ReadToEnd().Contains("SECRET-LOGIN"), "вход Codex в архиве: " + e.FullName);

        // В тот же Codex на другом ПК
        var h2 = Path.Combine(tmp, "gpt B"); var env = FakeTarget(h2);
        W(Path.Combine(env.CodexDir, "config.toml"), "# своё\nmodel = \"other\"\n"); env = Env.Detect(h2);
        using (var a = new Archive(file))
        {
            var r = new Importer(env, a, Conflict.Newer).Run(a.Manifest.Items);
            Eq(r.Warnings.Count, 0, "импорт Codex " + string.Join(";", r.Warnings));
            var t = Fs.ReadText(Path.Combine(env.CodexDir, Roll(X1))); var lines = t.Split('\n').Where(l => l != "").Select(l => (JObject)Js.Parse(l)).ToList();
            var np = Path.Combine(h2, "work", "Проект X");
            Eq(lines[0]["payload"].Str("cwd"), np, "cwd сессии Codex"); Ok(lines[0]["payload"]["account_scoped"] == null && lines[0]["payload"]["creator_account_id"] == null, "привязка к аккаунту снята");
            Eq((string)lines[1]["payload"]["workspace_roots"][0], np, "корни в turn_context"); Ok(Fs.DirExists(np), "папка создана");
            Eq(CodexScanner.Names(env.CodexDir)[X1], "Сборка", "имя перенесено");
            var cfg = Fs.ReadText(Path.Combine(env.CodexDir, "config.toml")); var root = Toml.Parse(cfg).Root;
            Eq(root.Str("model"), "other", "свои настройки важнее"); Ok(cfg.Contains("# своё"), "комментарий цел");
            Ok(root["projects"][np] != null, "путь проекта в config.toml"); Eq((string)root["mcp_servers"]["docs"]["args"][0], h2 + @"\srv\a.js", "путь в коннекторе"); Eq((string)root["mcp_servers"]["docs"]["env"]["KEY"], "k", "env коннектора");
            Ok(Fs.FileExists(Path.Combine(env.AgentsDir, "skills", "gsk", "SKILL.md")) && !Fs.FileExists(Path.Combine(env.CodexDir, "auth.json")), "скилл есть, входа нет");
            Eq(new Importer(env, a, Conflict.Newer).Run(a.Manifest.Items.Where(i => Kinds.IsSession(i.Kind)).ToList()).Skipped, 2, "повторный импорт Codex");
        }
        // Из ChatGPT в Claude
        var h3 = Path.Combine(tmp, "gpt C"); env = FakeTarget(h3);
        using (var a = new Archive(file))
        {
            var r = new Importer(env, a, Conflict.Newer, null, i => new[] { Apps.Claude }).Run(a.Manifest.Items);
            Eq(r.Warnings.Count, 0, "ChatGPT → Claude " + string.Join(";", r.Warnings)); Ok(!Fs.DirExists(env.CodexDir), "папка Codex не создана");
            var got = new Scanner(env).Scan(); var d = got.Where(i => i.Kind == Kinds.Desktop).ToList();
            Eq(d.Count, 2, "сессии видны в Claude"); var s = d.Single(i => i.Title == "Сборка"); Eq(s.Cwd, Path.Combine(h3, "work", "Проект X"), "cwd в Claude"); Ok(!s.Detail.Contains("без стенограммы"), "стенограмма связана");
            var c = ChatReader.ReadFile(Apps.Claude, s.Sources.Single(x => x.Path.EndsWith(".jsonl")).Path);
            Eq(c.Messages.Count, 4, "сообщений (откат учтён)"); Eq(c.Messages[0].Text, "Почини сборку", "вопрос"); Ok(c.Messages[1].Text.Contains("dotnet build"), "вызов инструмента"); Eq(c.Messages[3].Text, "Готово", "ответ"); Eq(c.Title, "Сборка", "название");
            var j = Js.Load(env.ClaudeJson)["mcpServers"]; Eq((string)j["web"]["headers"]["Authorization"], "Bearer ${TOK}", "токен коннектора"); Eq((string)j["docs"]["command"], "node", "коннектор stdio");
            Ok(Fs.ReadText(Path.Combine(env.ClaudeDir, "CLAUDE.md")).Contains("по-русски"), "инструкции"); Ok(Fs.FileExists(Path.Combine(env.ClaudeDir, "skills", "gsk", "SKILL.md")) && Fs.FileExists(Path.Combine(env.ClaudeDir, "commands", "rev.md")), "скилл и команда");
            Ok(r.NoAnalog.Count > 0, "без аналога перечислено");
        }
    }

    static void Chats(string tmp)
    {
        JObject N(string role, string text, string parent, string extra = null) => new JObject { ["parent"] = parent, ["message"] = text == null ? null : new JObject { ["author"] = new JObject { ["role"] = role }, ["recipient"] = "all", ["create_time"] = 1790000000.5,
            ["content"] = new JObject { ["content_type"] = "text", ["parts"] = new JArray(text) }, ["metadata"] = extra == null ? new JObject() : new JObject { [extra] = true } } };
        var gpt = new JArray(new JObject { ["id"] = "abc-1", ["title"] = "Рецепт: борщ?", ["create_time"] = 1790000000.1, ["current_node"] = "d", ["mapping"] = new JObject {
            ["r"] = N("system", null, null), ["h"] = N("user", "скрыто", "r", "is_visually_hidden_from_conversation"), ["a"] = N("user", "Как варить?", "h"), ["b"] = N("assistant", "Старая ветка", "a"), ["d"] = N("assistant", "Долго", "a") } });
        var cl = new JArray(new JObject { ["uuid"] = "u-1", ["name"] = "Чат", ["chat_messages"] = new JArray(new JObject { ["sender"] = "human", ["text"] = "Привет", ["created_at"] = "2026-01-01T00:00:00Z" }, new JObject { ["sender"] = "assistant", ["text"] = "Да", ["created_at"] = "2026-01-01T00:00:01Z" }) });
        foreach (var x in new[] { new { n = "g.zip", f = "conversations-000.json", j = gpt, app = Apps.Gpt, last = "Долго" }, new { n = "c.zip", f = "conversations.json", j = cl, app = Apps.Claude, last = "Да" } })
        {
            var file = Path.Combine(tmp, x.n);
            using (var z = ZipFile.Open(file, ZipArchiveMode.Create)) using (var w = new StreamWriter(z.CreateEntry(x.f).Open())) w.Write(x.j.ToString());
            foreach (var to in new[] { Apps.Claude, Apps.Gpt })
                using (var a = new Archive(file))
                {
                    var env = FakeTarget(Path.Combine(tmp, "chat " + x.app + " " + to));
                    Eq(a.Manifest.Items.Single().App, x.app, "чья выгрузка");
                    for (int n = 0; n < 2; n++)
                    {
                        var r = new Importer(env, a, Conflict.Newer, null, i => new[] { to }).Run(a.Manifest.Items);
                        Eq(r.Warnings.Count, 0, "выгрузка чатов " + string.Join(";", r.Warnings)); Eq(r.Done, n == 0 ? 1 : 0, "повтор не создаёт копий");
                    }
                    var got = (to == Apps.Gpt ? new CodexScanner(env).Scan() : new Scanner(env).Scan()).Where(i => Kinds.IsSession(i.Kind)).ToList();
                    Eq(got.Count, 1, "чат стал сессией"); var c = ChatReader.ReadFile(to, got[0].Sources.First(s => s.Path.EndsWith(".jsonl")).Path);
                    Eq(c.Messages.Count, 2, "сообщений чата"); Eq(c.Messages[1].Text, x.last, "нужная ветка"); Ok(Fs.DirExists(got[0].Cwd), "папка чата есть");
                }
        }
    }

    static List<Item> All(Env e) => new Scanner(e).Scan().Concat(new CodexScanner(e).Scan()).ToList();

    static void Syncing(string tmp)
    {
        var home = Path.Combine(tmp, "sync"); FakeTarget(home); MakeCodex(home);
        var proj = Path.Combine(home, "work", "Проект X"); Fs.MkDir(proj);
        var cd = Path.Combine(home, ".claude"); var tr = Path.Combine(cd, "projects", Env.Slug(proj), S3 + ".jsonl");
        string U(string t, int s) => "{\"type\":\"user\",\"uuid\":\"u" + s + "\",\"sessionId\":\"" + S3 + "\",\"cwd\":\"" + J(proj) + "\",\"timestamp\":\"2026-12-02T00:00:0" + s + "Z\",\"message\":{\"role\":\"user\",\"content\":\"" + t + "\"}}\n";
        string A(string t, int s) => "{\"type\":\"assistant\",\"uuid\":\"u" + s + "\",\"cwd\":\"" + J(proj) + "\",\"timestamp\":\"2026-12-02T00:00:0" + s + "Z\",\"message\":{\"role\":\"assistant\",\"content\":[{\"type\":\"text\",\"text\":\"" + t + "\"}]}}\n";
        W(tr, U("Вопрос", 1) + A("Ответ", 2));
        W(Path.Combine(cd, "commands", "go.md"), "---\ndescription: Запуск\n---\nПоехали"); W(Path.Combine(cd, "skills", "sk", "SKILL.md"), "---\nname: sk\n---\n"); W(Path.Combine(cd, "CLAUDE.md"), "Пиши кратко");
        var j = Js.Load(Path.Combine(home, ".claude.json")); j["mcpServers"] = new JObject { ["api"] = new JObject { ["type"] = "http", ["url"] = "https://a.test", ["headers"] = new JObject { ["X"] = "1" } }, ["old"] = new JObject { ["type"] = "sse", ["url"] = "https://s.test" } }; W(Path.Combine(home, ".claude.json"), j.ToString());
        // База списка сессий Codex
        var db = Path.Combine(home, ".codex", "state_5.sqlite"); W(db, "");
        Eq(Sqlite.Exec(db, "CREATE TABLE backfill_state(id INTEGER PRIMARY KEY, status TEXT CHECK(status='complete' OR last_watermark IS NULL), last_watermark TEXT); INSERT INTO backfill_state VALUES(1,'complete','z')"), null, "база создана");

        var env = Env.Detect(home); var plan = Sync.Compare(env, All(env));
        Eq(plan.Items.Count(i => Kinds.IsSession(i.Kind) && i.App == Apps.Claude), 1, "из Claude"); Eq(plan.Items.Count(i => Kinds.IsSession(i.Kind) && i.App == Apps.Gpt), 2, "из Codex");
        Ok(!plan.Items.Any(i => i.Title == "old"), "SSE не предлагается");
        var r = Sync.Run(env, plan.Items); Eq(r.Warnings.Count, 0, "синхронизация " + string.Join(";", r.Warnings)); Eq(r.Done, plan.Items.Count, "всё выполнено");
        Eq(Sqlite.Exec(db, "UPDATE backfill_state SET id=id/(status='pending' AND last_watermark IS NULL)"), null, "список Codex будет обновлён");
        plan = Sync.Compare(env, All(env)); Eq(plan.Items.Count, 0, "повторная синхронизация пуста: " + string.Join(", ", plan.Items.Select(i => i.App + "/" + i.Title + "/" + i.Detail)));
        Eq(plan.Same, 3, "одинаковых сессий");

        // Продолжили копию в Codex — ответ дописывается в оригинал Claude
        var id = Chat.Derive(Apps.Claude, S3); var cx = new SessionIndex(env, Apps.Gpt).File(id); Ok(cx != null, "копия в Codex");
        foreach (var l in Fs.ReadText(cx).Split('\n').Where(l => l != "")) Js.Parse(l);
        File.AppendAllText(Fs.Long(cx), Msg("user", "<environment_context>x</environment_context>", 8) + Msg("user", "Ещё", 9) + Msg("assistant", "Ага", 10));
        plan = Sync.Compare(env, All(env)); Eq(plan.Items.Count, 1, "одно обновление"); Eq(plan.Items[0].App, Apps.Gpt, "направление");
        r = Sync.Run(env, plan.Items); Eq(r.Warnings.Count, 0, "обновление " + string.Join(";", r.Warnings)); Ok(r.Backup != null, "копия прежней версии");
        var back = ChatReader.ReadFile(Apps.Claude, tr); Eq(back.Messages.Count, 4, "дописано в Claude"); Eq((string)Js.Parse(Fs.ReadText(tr).Split('\n')[2])["parentUuid"], "u2", "цепочка сообщений");
        Eq(Sync.Compare(env, All(env)).Items.Count, 0, "после обновления пусто");

        // Продолжили оригинал с нумерацией записей: номера идут дальше
        var pg = Path.Combine(home, ".codex", Roll(X4)); W(pg, Meta(X4, proj, new JObject { ["history_mode"] = "paginated" }, 0) + Msg("user", "П", 1, 1) + Msg("assistant", "О", 2, 2));
        Sync.Run(env, Sync.Compare(env, All(env)).Items);
        var ct = new SessionIndex(env, Apps.Claude).File(Chat.Derive(Apps.Gpt, X4)); File.AppendAllText(Fs.Long(ct), U("Дальше", 5));
        r = Sync.Run(env, Sync.Compare(env, All(env)).Items); Eq(r.Warnings.Count, 0, "нумерация");
        var ords = Fs.ReadText(pg).Split('\n').Where(l => l != "").Select(l => Js.Parse(l).Num("ordinal")).ToList(); Ok(ords.SequenceEqual(Enumerable.Range(0, ords.Count).Select(n => (long)n)) && ords.Count > 5, "номера без пропусков: " + string.Join(",", ords));

        // Разошлись — ничего не трогаем
        File.AppendAllText(Fs.Long(cx), Msg("user", "Ветка 1", 20)); File.AppendAllText(Fs.Long(tr), U("Ветка 2", 6));
        plan = Sync.Compare(env, All(env)); Eq(plan.Items.Count, 0, "расхождение не переносится"); Eq(plan.Notes.Count, 1, "о расхождении сказано");

        // Общий файл обеих программ в обе программы нового ПК — без дублей
        var file = Path.Combine(tmp, "both.zip"); Exporter.Export(env, All(env).Where(i => !i.Optional).ToList(), file);
        var e2 = FakeTarget(Path.Combine(tmp, "sync2"));
        using (var a = new Archive(file))
        {
            var all = a.Manifest.Items; Ok(all.Any(i => i.App == Apps.Gpt) && all.Any(i => i.App == Apps.Claude), "в файле обе программы");
            r = new Importer(e2, a, Conflict.Newer, null, i => new[] { Apps.Claude, Apps.Gpt }).Run(all);
            Ok(r.Warnings.All(w => w.Contains("по-разному")), "импорт в обе: " + string.Join(";", r.Warnings));
            Eq(new Scanner(e2).Scan().Count(i => Kinds.IsSession(i.Kind)), 4, "сессий Claude без дублей"); Eq(new CodexScanner(e2).Scan().Count(i => Kinds.IsSession(i.Kind)), 4, "сессий Codex без дублей");
        }
        Exporter.Export(env, All(env).Where(i => !i.Optional).ToList(), file);
        var e3 = FakeTarget(Path.Combine(tmp, "sync3")); using (var a = new Archive(file)) { r = new Importer(e3, a, Conflict.Newer).Run(a.Manifest.Items); Eq(r.Warnings.Count, 0, "каждое в свою программу " + string.Join(";", r.Warnings)); }
    }

    static void Units()
    {
        var t = Toml.Parse("a = 1 # к\nb.c = 'x\\y'\ns = \"\"\"\nq \\\n  w\"\"\"\narr = [1, # z\n 2,]\nt = { k = true, \"d e\" = 1.5 }\n[[p]]\nn=1\n[[p]]\nn=2\n[x.\"y.z\"]\nd = 2026-01-01T00:00:00Z\n").Root;
        Eq((string)t["b"]["c"], @"x\y", "toml литерал"); Eq((string)t["s"], "q w", "toml многострочная"); Eq(((JArray)t["arr"]).Count, 2, "toml массив"); Eq((int)t["p"][1]["n"], 2, "toml массив таблиц"); Eq((double)t["t"]["d e"], 1.5, "toml таблица"); Ok(t["x"]["y.z"] != null, "toml имя в кавычках");
        foreach (var bad in new[] { "a = ", "a = \"x", "[a", "a 1", "a = 1 2" }) { bool threw = false; try { Toml.Parse(bad); } catch (InvalidDataException) { threw = true; } Ok(threw, "toml ошибка: " + bad); }
        var set = Toml.SetMcp("# к\n[mcp_servers.a]\ncommand = \"1\"\n[mcp_servers.a.env]\nZ = \"1\"\n[other]\nq = 1\n", "a", new JObject { ["command"] = "2" });
        Ok(Toml.Parse(set).Root["mcp_servers"]["a"]["env"] == null && set.Contains("[other]"), "замена коннектора: " + set);
        var one = Converter.Instructions("Моё", "Чужое", Apps.Claude); Ok(one.StartsWith("Моё") && one.Contains("Чужое"), "инструкции дополнены");
        Eq(Converter.Instructions(one, "Чужое", Apps.Claude), one, "повтор ничего не меняет"); Ok(!Converter.Instructions(one, "Новое", Apps.Claude).Contains("Чужое"), "блок обновлён");
        Eq(Converter.Instructions("Чужое", one, Apps.Gpt).Contains("Чужое\n\n<!--"), true, "обратно блок не возвращается"); Ok(Env.IsId(Chat.Derive("a", "b")), "вид id");
        var m = new PathMapper(); m.Add(@"C:\Users\a", @"D:\b"); Eq(m.MapEmbedded("x = \"C:\\\\Users\\\\a\\\\f\""), "x = \"D:\\\\b\\\\f\"", "путь в кавычках TOML");
    }
}

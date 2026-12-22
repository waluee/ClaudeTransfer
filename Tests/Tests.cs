using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using ClaudeTransfer.Core;
using Newtonsoft.Json.Linq;

static class Tests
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
        var tmp = Path.Combine(a[1], a[0]);
        if (Fs.DirExists(tmp)) Directory.Delete(Fs.Long(tmp), true);
        Directory.CreateDirectory(tmp);
        if (a[0] == "synthetic") { Synthetic(tmp); Detection(tmp); Hostile(tmp); Encryption(tmp); } else Real(tmp);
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
        Directory.Delete(Fs.Long(tmp), true); // копия личных данных больше не нужна
    }
}

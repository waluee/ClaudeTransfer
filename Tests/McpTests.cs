using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using ClaudeTransfer.Core;
using Newtonsoft.Json.Linq;

static partial class Tests
{
    static JObject Cmd(string command, params string[] args) => new JObject { ["command"] = command, ["args"] = new JArray(args) };

    static void McpServers(string tmp)
    {
        var home = Path.Combine(tmp, "mcp A"); var far = Path.Combine(tmp, "disk Z", "nx-mcp"); var alt = Path.Combine(home, "altium-mcp");
        // Как у altium-mcp: код в server, окружение внутри, слэши вперемешку
        W(Path.Combine(alt, "README.md"), "r"); W(Path.Combine(alt, "scripts", "a.pas"), "p");
        W(Path.Combine(alt, "server", "main.py"), "main"); W(Path.Combine(alt, "server", "requirements.txt"), "mcp"); W(Path.Combine(alt, "server", ".env"), "KEY=1");
        W(Path.Combine(alt, "server", ".venv", "pyvenv.cfg"), "v"); W(Path.Combine(alt, "server", ".venv", "Scripts", "python.exe"), "exe");
        W(Path.Combine(alt, "server", "myenv", "pyvenv.cfg"), "v"); W(Path.Combine(alt, "server", "__pycache__", "m.pyc"), "c"); W(Path.Combine(alt, ".git", "HEAD"), "h");
        W(Path.Combine(far, "package.json"), "{\"dependencies\":{\"x\":\"1\"}}"); W(Path.Combine(far, "dist", "index.js"), "js"); W(Path.Combine(far, "node_modules", "x", "i.js"), "lib");
        W(Path.Combine(home, "uvs", "pyproject.toml"), "p"); W(Path.Combine(home, "uvs", "uv.lock"), "l"); W(Path.Combine(home, "uvs", "run.py"), "u");
        W(Path.Combine(home, "one.py"), "one"); W(Path.Combine(home, "private.txt"), "PRIVATE"); W(Path.Combine(home, "Documents", "doc.txt"), "PRIVATE");
        W(Path.Combine(home, "data", "db.txt"), "PRIVATE"); W(Path.Combine(home, "AppData", "Roaming", "npm", "node_modules", "g", "i.js"), "PRIVATE");
        W(Path.Combine(home, ".claude", "skills", "s", "SKILL.md"), "s"); W(Path.Combine(home, ".claude", "mcp", "own", "s.js"), "own");
        W(Path.Combine(home, ".claude.json"), new JObject { ["mcpServers"] = new JObject {
            ["altium"] = Cmd(alt + "\\server/.venv/Scripts/python.exe", alt + "\\server/main.py"),
            ["altium2"] = Cmd("python", alt + "\\server\\main.py", home + "\\data\\db.py"),
            ["nx"] = Cmd("node", "--no-warnings", far + "\\dist\\index.js"),
            ["uvs"] = Cmd("cmd", "/c", "uv", "--directory", home + "\\uvs", "run", "run.py"),
            ["one"] = Cmd("python", home + "\\one.py"),
            ["own"] = Cmd("node", home + "\\.claude\\mcp\\own\\s.js"),
            ["files"] = Cmd("npx", "-y", "server-filesystem", home + "\\Documents", home + "\\data"),
            ["glob"] = Cmd("node", home + "\\AppData\\Roaming\\npm\\node_modules\\g\\i.js"),
            ["gone"] = Cmd("python", home + "\\gone\\deep\\main.py"),
            ["web"] = new JObject { ["type"] = "http", ["url"] = "https://x" } } }.ToString());
        W(Path.Combine(home, ".codex", "config.toml"), "[mcp_servers.altium]\ncommand = \"python\"\nargs = [\"" + J(alt) + "\\\\server\\\\main.py\"]\n");

        var src = Env.Detect(home);
        var items = new Scanner(src).Scan().Concat(new CodexScanner(src).Scan()).Where(i => i.Kind == Kinds.Mcp || i.Kind == Kinds.Folder).ToList();
        var dirs = items.Where(i => i.Kind == Kinds.Folder).ToList();
        Eq(string.Join("|", dirs.Select(i => i.Id.Substring(4).Replace(tmp, "")).OrderBy(x => x, StringComparer.Ordinal)),
            string.Join("|", new[] { alt, alt, far, Path.Combine(home, "uvs"), Path.Combine(home, "one.py"), Path.Combine(home, ".claude", "mcp", "own") }.Select(x => x.Replace(tmp, "")).OrderBy(x => x, StringComparer.Ordinal)), "папки серверов");
        Ok(dirs.All(i => !i.Optional), "папки серверов отмечены сразу");
        var a1 = dirs.First(i => i.Id == "mcp:" + alt); Ok(a1.Detail.Contains("altium, altium2") && a1.Sensitive, "подпись и пометка о ключах: " + a1.Detail);

        var file = Path.Combine(tmp, "mcp.zip"); Eq(Exporter.Export(src, items, file).Warnings.Count, 0, "экспорт серверов");
        using (var z = ZipFile.OpenRead(file))
        {
            var n = z.Entries.Select(e => e.FullName).ToList();
            Eq(n.Count(x => x.EndsWith("/server/main.py")), 1, "общая папка один раз");
            Ok(!n.Any(x => x.Contains("venv") || x.Contains("myenv") || x.Contains("node_modules") || x.Contains("__pycache__") || x.Contains(".git/")), "окружения не попали в файл");
            foreach (var e in z.Entries) using (var r = new StreamReader(e.Open())) Ok(!r.ReadToEnd().Contains("PRIVATE"), "лишнее в файле: " + e.FullName);
        }

        var h2 = Path.Combine(tmp, "mcp B"); var env = FakeTarget(h2); var far2 = Path.Combine(h2, "moved", "nx-mcp");
        using (var arc = new Archive(file))
        {
            var map = new Dictionary<string, string> { [far] = far2 };
            var pre = new Importer(env, arc, Conflict.Newer, map);
            string Pre(string name) => pre.Absent(arc.Manifest.Items.First(i => i.Kind == Kinds.Mcp && i.Title == name));
            Eq(Pre("altium"), null, "сервер есть в файле"); Eq(Pre("nx"), null, "сервер есть в файле, папка другая"); Eq(Pre("one"), null, "одиночный файл"); Eq(Pre("web"), null, "сетевой коннектор"); Eq(Pre("files"), null, "npx");
            Eq(Pre("gone"), "нет папки сервера " + Path.Combine(h2, "gone"), "предупреждение до импорта");

            // Без папок: именно так altium и сломался
            var h3 = Path.Combine(tmp, "mcp C"); var bare = FakeTarget(h3);
            var r0 = new Importer(bare, arc, Conflict.Newer).Run(arc.Manifest.Items.Where(i => i.Kind == Kinds.Mcp && i.App == Apps.Claude).ToList());
            Ok(r0.NotReady.Contains("altium: нет папки сервера " + Path.Combine(h3, "altium-mcp")), "предупреждение о папке: " + string.Join("; ", r0.NotReady));
            Ok(!r0.NotReady.Any(x => x.StartsWith("web") || x.StartsWith("files")), "лишних предупреждений нет");
            Ok(new Importer(bare, arc, Conflict.Newer).Run(arc.Manifest.Items.Where(i => i.Title == "altium" && i.App == Apps.Claude).ToList()).NotReady.Count == 1, "предупреждение при повторном импорте");

            var r1 = new Importer(env, arc, Conflict.Newer, map).Run(arc.Manifest.Items);
            Eq(r1.Warnings.Count, 0, "импорт серверов " + string.Join("; ", r1.Warnings));
            foreach (var f in new[] { "altium-mcp\\server\\main.py", "altium-mcp\\scripts\\a.pas", "altium-mcp\\server\\.env", "uvs\\run.py", "one.py", ".claude\\mcp\\own\\s.js", "moved\\nx-mcp\\dist\\index.js" }) Ok(Fs.FileExists(Path.Combine(h2, f)), "перенесено: " + f);
            Eq((string)Js.Load(env.ClaudeJson)["mcpServers"]["nx"]["args"][1], far2 + "\\dist\\index.js", "путь к новой папке");
            string Not(string name) => r1.NotReady.FirstOrDefault(x => x.StartsWith(name + ": ")) ?? "";
            Ok(Not("altium").Contains("py -m venv") && Not("altium").Contains("requirements.txt"), "подсказка про окружение: " + Not("altium"));
            Ok(Not("nx").Contains("npm install"), "подсказка про npm: " + Not("nx")); Ok(Not("gone").Contains("нет папки сервера"), "нет папки: " + Not("gone")); Ok(Not("glob") != "", "глобальный пакет");
            Eq(Not("altium2") + Not("uvs") + Not("one") + Not("own") + Not("altium (Codex)"), "", "остальные готовы");
            W(Path.Combine(h2, "altium-mcp", "server", ".venv", "Scripts", "python.exe"), "exe"); W(Path.Combine(h2, "altium-mcp", "server", "main.py"), "новее");
            var r2 = new Importer(env, arc, Conflict.Newer, map).Run(arc.Manifest.Items);
            Ok(!r2.NotReady.Any(x => x.StartsWith("altium:")), "окружение создано — предупреждения нет"); Eq(Fs.ReadText(Path.Combine(h2, "altium-mcp", "server", "main.py")), "новее", "новый файл не затёрт");
        }

        // Большая папка предлагается, но не отмечается
        var hb = Path.Combine(tmp, "mcp D"); W(Path.Combine(hb, "big", "s.py"), "s"); W(Path.Combine(hb, ".claude.json"), new JObject { ["mcpServers"] = new JObject { ["b"] = Cmd("python", hb + "\\big\\s.py") } }.ToString());
        using (var s = new FileStream(Path.Combine(hb, "big", "model.bin"), FileMode.Create)) s.SetLength(CloudSync.MaxBytes + 1);
        Ok(new Scanner(Env.Detect(hb)).Scan().Single(i => i.Kind == Kinds.Folder).Optional, "большая папка не отмечена");
        File.Delete(Path.Combine(hb, "big", "model.bin"));
    }
}

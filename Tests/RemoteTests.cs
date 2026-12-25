using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using ClaudeTransfer.Core;
using McpLink;
using Newtonsoft.Json.Linq;

static partial class Tests
{
    static Allowed Far(string name, int port, string message = null) => new Allowed { Name = name, Kind = "remote", Port = port, Path = message == null ? "/mcp" : "/sse", MessagePath = message, Peer = "pc", Key = name };

    static void RemoteLinks(string tmp)
    {
        var home = Path.Combine(tmp, "links"); var json = Path.Combine(home, ".claude.json"); var toml = Path.Combine(home, ".codex", "config.toml");
        W(json, "{\"big\":1797809357707,\"date\":\"2026-01-02T03:04:05Z\",\"mcpServers\":{\"altium\":{\"command\":\"python\"},\"nx\":{\"type\":\"http\",\"url\":\"http://127.0.0.1:47701/mcp\"}}}");
        W(Path.Combine(home, ".claude", "settings.json"), "{}"); W(toml, "# мой файл\nmodel = \"x\"\n\n[mcp_servers.keep]\ncommand = \"a\"\n");
        var env = Env.Detect(home); var relay = Relay.Here(Connectors.FirstPort, Connectors.LastPort); var before = Fs.ReadText(toml);
        List<string> Apply(bool c, bool x, params Allowed[] l) => Connectors.Apply(env, l, relay.Url, c, x);
        JObject Claude() => (JObject)Js.Load(json)["mcpServers"]; JObject Codex() => (JObject)Toml.Parse(Fs.ReadText(toml)).Root["mcp_servers"];

        Ok(Apply(true, true).Count == 0 && Fs.ReadText(toml) == before && !Fs.DirExists(Path.Combine(home, "AITransfer-backup")), "без открытых серверов настройки не трогаются");
        var a = Far("altium", 47741); var s = Far("Старый сервер SSE", 47742, "/messages");
        Ok(Apply(true, true, a, s).Count == 0, "запись без ошибок");
        Ok(Claude().Count == 4 && (string)Claude()["altium"]["command"] == "python" && (string)Claude()["altium-remote"]["url"] == "http://127.0.0.1:47741/mcp" && (string)Claude()["altium-remote"]["type"] == "http", "занятое имя не затирается");
        Ok((string)Claude()["SSE"]["type"] == "sse" && (string)Claude()["SSE"]["url"] == "http://127.0.0.1:47742/sse", "SSE записан как sse");
        Ok(Codex().Count == 2 && (string)Codex()["altium"]["url"] == "http://127.0.0.1:47741/mcp", "в Codex только HTTP");
        Ok((long)Js.Load(json)["big"] == 1797809357707 && (string)Js.Load(json)["date"] == "2026-01-02T03:04:05Z" && Fs.ReadText(toml).StartsWith("# мой файл\nmodel"), "остальное не изменилось");
        Ok(!Directory.Exists(json + ".lock") && Fs.Files(Path.Combine(home, "AITransfer-backup", "connectors")).Count() == 2, "копии сохранены, замок снят");

        var t = File.GetLastWriteTimeUtc(json); Apply(true, true, a, s); Ok(File.GetLastWriteTimeUtc(json) == t, "повтор ничего не пишет");
        var j = Js.Load(json); j["mcpServers"]["моё имя"] = j["mcpServers"]["altium-remote"]; ((JObject)j["mcpServers"]).Remove("altium-remote"); W(json, j.ToString());
        Apply(true, true, a, s); Ok(Claude()["моё имя"] != null && Claude().Count == 4, "переименованная запись не дублируется");
        Apply(false, true, a, s); Ok(Claude().Count == 2 && Claude()["nx"] != null && Codex()["altium"] != null, "Claude Code выключен, чужие записи целы");
        Apply(true, true); Ok(Claude().Count == 2 && Codex().Count == 1 && Fs.ReadText(toml).TrimEnd() == before.TrimEnd(), "после закрытия записей нет");

        // Файл занят работающей сессией Claude Code
        Directory.CreateDirectory(json + ".lock"); var wait = Task.Run(() => Apply(true, false, a)); System.Threading.Thread.Sleep(300); Ok(!wait.IsCompleted && Claude().Count == 2, "ждёт освобождения файла"); Directory.Delete(json + ".lock");
        Ok(wait.Result.Count == 0 && Claude().Count == 3, "после освобождения записано");
        Directory.CreateDirectory(json + ".lock"); Directory.SetLastWriteTimeUtc(json + ".lock", DateTime.UtcNow.AddMinutes(-1)); Ok(Apply(true, true, a).Count == 0 && !Directory.Exists(json + ".lock") && Codex().Count == 2, "брошенный замок не мешает");
        W(json, "{broken"); Ok(Apply(true, true).Count == 1 && Fs.ReadText(json) == "{broken" && Codex().Count == 1, "повреждённый файл не перезаписан, Codex обработан");

        // Экспорт и сверка программ
        W(json, "{\"mcpServers\":{\"far\":{\"type\":\"http\",\"url\":\"http://127.0.0.1:47741/mcp\"},\"web\":{\"type\":\"http\",\"url\":\"https://x\"}}}"); env = Env.Detect(home);
        var items = new Scanner(env).Scan(); Ok(items.Single(i => i.Title == "far").Optional && !items.Single(i => i.Title == "web").Optional, "сервер другого ПК не отмечен для экспорта");
        var plan = Sync.Compare(env, items.Concat(new CodexScanner(env).Scan())); Ok(plan.Items.All(i => i.Title != "far") && plan.Items.Any(i => i.Title == "web"), "и не предлагается для синхронизации");

        Ok(Connectors.FreeName("Мой сервер", _ => false) == "remote-mcp" && Connectors.FreeName("a b/c", _ => false) == "a-b-c" && Connectors.FreeName("a", n => n != "a-remote-3") == "a-remote-3", "имена");
        Ok(new[] { "http://127.0.0.1:47740/mcp", "http://127.0.0.1:47757/", "http://x/http://127.0.0.1:47741/", "http://127.0.0.1:47741.evil/", null }.All(u => Connectors.PortOf(u) == 0), "чужие адреса не свои");

        var dir = Path.Combine(home, "cfg"); var set = AppSettings.Load(dir); Ok(set.Theme == "auto" && set.Links.Count == 0 && set.ToClaude, "настройки по умолчанию"); set.Theme = "dark"; set.Links.Add(a); set.Save();
        set = AppSettings.Load(dir); Ok(set.Theme == "dark" && set.Links.Single().Port == 47741 && set.Links[0].Key == "altium", "настройки читаются"); W(Path.Combine(dir, "settings.json"), "{\"Links\":[null,{}]}"); Ok(AppSettings.Load(dir).Links.Count == 0, "битые настройки не мешают");
        relay.Dispose();
    }
}

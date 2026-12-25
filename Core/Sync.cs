using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace ClaudeTransfer.Core
{
    /// <summary>Сравнивает Claude и ChatGPT на этом ПК и переносит недостающее в обе стороны.</summary>
    public static class Sync
    {
        public class Plan { public List<Item> Items = new List<Item>(); public List<string> Notes = new List<string>(); public int Same; }

        /// <summary>Только то, чего нет в другой программе или что там устарело. Item.App — откуда переносить.</summary>
        public static Plan Compare(Env env, IEnumerable<Item> all, Action<string> status = null)
        {
            var plan = new Plan();
            var items = all.Where(i => i.App != null && Importer.CanConvert(i) && i.Kind != Kinds.Cowork).ToList();
            var index = new Dictionary<string, SessionIndex> { [Apps.Claude] = new SessionIndex(env, Apps.Claude), [Apps.Gpt] = new SessionIndex(env, Apps.Gpt) };
            var names = items.GroupBy(i => i.App + "/" + i.Kind + "/" + NameOf(i), StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
            Item Other(Item i, string kind) => names.TryGetValue(Apps.Other(i.App) + "/" + kind + "/" + NameOf(i), out var o) ? o : null;

            foreach (var i in items)
            {
                string note = null;
                if (Kinds.IsSession(i.Kind))
                {
                    var src = i.Sources.Where(s => !s.IsDir && Importer.IsTranscript(i.App, s.Path) && !s.Path.EndsWith(".zst")).OrderByDescending(s => Fs.MTime(s.Path)).FirstOrDefault();
                    if (src == null) continue;
                    var id = Importer.SessionId(i.App, src.Path);
                    // У сессии Codex могут быть вложены файлы подагентов: берём её собственный
                    if (i.App == Apps.Gpt) { src = i.Sources.FirstOrDefault(s => s.Path.IndexOf(i.Id, StringComparison.OrdinalIgnoreCase) >= 0 && !s.Path.EndsWith(".zst")) ?? src; id = i.Id; }
                    var pair = index[Apps.Other(i.App)].Pair(i.App, id);
                    if (pair == null) note = "новая";
                    else
                    {
                        status?.Invoke(i.Title);
                        Chat a, b;
                        try { a = index[i.App].Load(id); b = index[Apps.Other(i.App)].Load(pair); } catch (Exception e) when (Fs.IsIo(e) || e is InvalidDataException) { plan.Notes.Add(i.Title + ": " + e.Message); continue; }
                        int same = Chat.Common(a, b);
                        if (same == a.Messages.Count) { if (same == b.Messages.Count && i.App == Apps.Claude) plan.Same++; continue; }
                        if (same < b.Messages.Count) { if (i.App == Apps.Claude) plan.Notes.Add(i.Title + ": в Claude и ChatGPT её продолжили по-разному, обе версии останутся как есть"); continue; }
                        note = "новых сообщений: " + (a.Messages.Count - same);
                    }
                    var copy = Copy(i, note);
                    copy.Sources.Add(src);
                    copy.Bytes = new FileInfo(Fs.Long(src.Path)).Length;
                    plan.Items.Add(copy);
                    continue;
                }
                if (i.Kind == Kinds.Mcp && Connectors.PortOf(i.Payload["config"].Str("url")) > 0) continue; // этими записями управляет вкладка «MCP»
                if (i.Kind == Kinds.Mcp)
                {
                    var cfg = (JObject)i.Payload["config"];
                    if ((i.App == Apps.Claude ? Converter.McpToCodex(cfg) : Converter.McpToClaude(cfg)) == null) continue;
                    if (Other(i, Kinds.Mcp) != null || plan.Items.Any(x => x.App == i.App && x.Kind == i.Kind && x.Title == i.Title)) continue;
                    note = "новый";
                }
                else if (i.Kind == Kinds.Settings)
                {
                    var to = i.App == Apps.Claude ? Path.Combine(env.CodexDir, "AGENTS.md") : Path.Combine(env.ClaudeDir, "CLAUDE.md");
                    var old = Fs.FileExists(to) ? Fs.ReadText(to) : "";
                    if (Converter.Instructions(old, Fs.ReadText(i.Sources[0].Path), i.App) == old.Replace("\r\n", "\n")) continue;
                    note = "дополнит " + Path.GetFileName(to);
                }
                else if (i.Kind == Kinds.Command) { if (Other(i, Kinds.Command) != null || Other(i, Kinds.Skill) != null) continue; note = i.App == Apps.Claude ? "станет скиллом" : "новая"; }
                else
                {
                    var o = Other(i, Kinds.Skill);
                    if (o == null && Other(i, Kinds.Command) != null) continue; // этот скилл получился из команды
                    if (o != null && i.Time <= o.Time + 2000) continue;
                    note = o == null ? "новый" : "обновление";
                }
                var c = Copy(i, note);
                c.Sources.AddRange(i.Sources); c.Bytes = i.Bytes;
                plan.Items.Add(c);
            }
            return plan;
        }

        static string NameOf(Item i) => i.Kind == Kinds.Command ? Path.ChangeExtension(i.Id.Substring(i.Id.IndexOf('\\') + 1), null).Replace('\\', '-') : i.Kind == Kinds.Mcp ? i.Payload.Str("name") : i.Id;
        static Item Copy(Item i, string note) => new Item { App = i.App, Kind = i.Kind, Id = i.Id, Title = i.Title, Cwd = i.Cwd, Time = i.Time, Sensitive = i.Sensitive, Payload = i.Payload,
            Detail = Apps.Title(i.App) + " → " + Apps.Title(Apps.Other(i.App)) + " · " + note };

        public static Report Run(Env env, IList<Item> items, IProgress<Progress> progress = null, CancellationToken ct = default)
        {
            // Тот же путь, что при переносе между ПК, только через временный файл
            var tmp = Path.Combine(Path.GetTempPath(), "ai-transfer-" + Guid.NewGuid().ToString("N") + ".zip");
            try
            {
                var e = Exporter.Export(env, items, tmp, null, ct);
                using (var a = new Archive(tmp))
                {
                    var r = new Importer(env, a, Conflict.Newer, null, i => new[] { Apps.Other(i.App) }).Run(a.Manifest.Items, progress, ct);
                    r.Warnings.InsertRange(0, e.Warnings);
                    return r;
                }
            }
            finally { if (File.Exists(tmp)) File.Delete(tmp); }
        }
    }
}

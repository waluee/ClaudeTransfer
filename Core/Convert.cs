using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace ClaudeTransfer.Core
{
    /// <summary>Перенос объектов в другую программу: сессии, скиллы, команды, коннекторы и личные инструкции.</summary>
    public partial class Importer
    {
        readonly Dictionary<string, SessionIndex> sessions = new Dictionary<string, SessionIndex>();
        SessionIndex Sessions(string app) => sessions.TryGetValue(app, out var s) ? s : sessions[app] = new SessionIndex(env, app);

        public static string AppOf(Item i) => i.App ?? Apps.Claude;

        /// <summary>Есть ли у объекта аналог в другой программе.</summary>
        public static bool CanConvert(Item i)
        {
            if (Kinds.IsSession(i.Kind) || i.Kind == Kinds.Skill || i.Kind == Kinds.Mcp) return true;
            if (i.Kind == Kinds.Command) return i.Id.StartsWith(@"commands\") || i.Id.StartsWith(@"prompts\");
            return i.Kind == Kinds.Settings && (i.Id == "CLAUDE.md" || i.Id == "AGENTS.md");
        }

        /// <summary>Главная стенограмма сессии: без подагентов, самая свежая.</summary>
        public static bool IsTranscript(string app, string rel)
        {
            var name = rel.Split('/', '\\').Last();
            if (app == Apps.Gpt) return CodexScanner.Rollout.IsMatch(name);
            return name.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase) && Env.IsId(Path.GetFileNameWithoutExtension(name)) && !rel.Replace('\\', '/').Contains("/subagents/");
        }
        public static string SessionId(string app, string rel)
        {
            var name = rel.Split('/', '\\').Last();
            return (app == Apps.Gpt ? CodexScanner.Rollout.Match(name).Groups[2].Value : Path.GetFileNameWithoutExtension(name)).ToLowerInvariant();
        }

        /// <summary>true — перенесено, false — оставлено как есть, null — такого в другой программе нет.</summary>
        bool? Convert(Item i, string to)
        {
            if (Kinds.IsSession(i.Kind)) return ConvertSession(i, to);
            if (i.Kind == Kinds.Mcp) return ConvertMcp(i, to);
            var entry = archive.Entries(i).FirstOrDefault();
            if (i.Kind == Kinds.Settings)
            {
                var file = to == Apps.Gpt ? Path.Combine(env.CodexDir, "AGENTS.md") : Path.Combine(env.ClaudeDir, "CLAUDE.md");
                if (entry == null) return false;
                var old = Fs.FileExists(file) ? Fs.ReadText(file) : null;
                var text = Converter.Instructions(old, ReadAll(entry), AppOf(i));
                if (text == (old ?? "").Replace("\r\n", "\n")) return false;
                Backup(file); Fs.WriteText(file, text); rep.Files++;
                return true;
            }
            if (i.Kind == Kinds.Command)
            {
                if (entry == null) return false;
                var rel = i.Id.Substring(i.Id.IndexOf('\\') + 1);
                foreach (var x in rel.Split('\\')) Safe(x);
                var name = Regex.Replace(Path.ChangeExtension(rel, null), @"[\\/\s]+", "-").ToLowerInvariant();
                var file = to == Apps.Gpt ? Path.Combine(env.AgentsDir, "skills", name, "SKILL.md") : Path.Combine(env.ClaudeDir, "commands", rel);
                var text = to == Apps.Gpt ? Converter.CommandToSkill(name, ReadAll(entry)) : ReadAll(entry);
                if (Fs.FileExists(file) && (mode != Conflict.Overwrite || Fs.ReadText(file) == text)) return false;
                Backup(file); Fs.WriteText(file, text, Archive.Time(entry)); rep.Files++;
                return true;
            }
            // Скиллы в обеих программах устроены одинаково
            var root = SkillRoot(i.Id, to);
            var files = archive.Entries(i).Select(e => new { e, p = e.FullName.Split(new[] { '/' }, 5) }).Where(x => x.p.Length == 5 && x.p[3] == "skills").ToList();
            var list = files.Select(x => { var parts = x.p[4].Split('/'); foreach (var n in parts) Safe(n); return new { x.e, file = Path.Combine(root, Path.Combine(parts.Skip(1).ToArray())) }; }).ToList();
            if (list.Count == 0) return false;
            var have = list.Where(x => Fs.FileExists(x.file)).ToList();
            if (have.Count > 0 && mode != Conflict.Overwrite && (mode == Conflict.Skip || i.Time <= have.Max(x => Scanner.Ms(Fs.MTime(x.file))) + 2000)) return false;
            foreach (var x in list) { Backup(x.file); Fs.WriteAtomic(x.file, s => { using (var o = x.e.Open()) o.CopyTo(s); }, Archive.Time(x.e)); rep.Files++; }
            return true;
        }

        string SkillRoot(string name, string app)
        {
            Safe(name);
            if (app == Apps.Claude) return Path.Combine(env.ClaudeDir, "skills", name);
            var own = Path.Combine(env.CodexDir, "skills", name);
            return Fs.DirExists(own) ? own : Path.Combine(env.AgentsDir, "skills", name);
        }

        bool? ConvertMcp(Item i, string to)
        {
            var p = i.Payload; var cfg = (JObject)Js.MapStrings(p["config"], map.MapEmbedded); var name = p.Str("name");
            var c = to == Apps.Gpt ? Converter.McpToCodex(cfg) : Converter.McpToClaude(cfg);
            if (c == null) { rep.NoAnalog.Add(i.Title); return null; }
            return to == Apps.Gpt ? SetCodexMcp(name, c) : SetClaudeMcp(name, c, "user", null);
        }

        // ---------- сессии ----------

        bool ConvertSession(Item i, string to)
        {
            var from = AppOf(i);
            if (!archive.Chats.TryGetValue(i.Index, out var c))
            {
                var e = archive.Entries(i).Where(x => IsTranscript(from, x.FullName)).OrderByDescending(x => x.LastWriteTime).ThenByDescending(x => x.Length).FirstOrDefault()
                    ?? throw new InvalidDataException("нет стенограммы, преобразовать нечего");
                if (e.FullName.EndsWith(".zst")) throw new InvalidDataException("сессия сжата программой Codex; откройте её там и выгрузите заново");
                using (var r = new StreamReader(e.Open(), new UTF8Encoding(false), false, 1 << 16)) c = ChatReader.Read(from, r);
                c.Id = SessionId(from, e.FullName);
            }
            if (c.Messages.Count == 0) throw new InvalidDataException("в сессии нет сообщений");
            c.Title = i.Title;

            var index = Sessions(to);
            var id = index.Pair(from, c.Id);
            if (id != null) return Update(i, c, index, id);
            id = Chat.Derive(from, c.Id);
            var cwd = Workspace(i, c);
            var end = DateTimeOffset.FromUnixTimeMilliseconds(c.End > 0 ? c.End : i.Time > 0 ? i.Time : Scanner.Ms(DateTime.UtcNow)).UtcDateTime;
            string file;
            if (to == Apps.Gpt)
            {
                var start = DateTimeOffset.FromUnixTimeMilliseconds(c.Start > 0 ? c.Start : Scanner.Ms(end)).LocalDateTime;
                file = Path.Combine(env.CodexDir, "sessions", start.ToString("yyyy"), start.ToString("MM"), start.ToString("dd"), "rollout-" + start.ToString("yyyy-MM-dd'T'HH-mm-ss") + "-" + id + ".jsonl");
                Fs.WriteText(file, ChatWriter.Codex(c, id, cwd), end);
                AddThreadName(id, c.Title, end);
                codexSessions = true;
            }
            else
            {
                file = Path.Combine(env.ClaudeDir, "projects", Env.Slug(cwd), id + ".jsonl");
                Fs.WriteText(file, ChatWriter.Claude(c, id, cwd), end);
                if (env.HasAccount)
                {
                    long last = Scanner.Ms(end), first = c.Start > 0 ? c.Start : last;
                    Fs.WriteText(Path.Combine(env.SessionsDir, "local_" + id + ".json"), new JObject { ["recordKind"] = "ccd", ["sessionId"] = "local_" + id, ["cliSessionId"] = id, ["cwd"] = cwd, ["originCwd"] = cwd,
                        ["title"] = c.Title, ["titleSetAtMs"] = first, ["createdAt"] = first, ["lastActivityAt"] = last, ["isArchived"] = false }.ToString(Formatting.None), end);
                }
            }
            index.Set(id, file);
            rep.Files++;
            return true;
        }

        /// <summary>Пара уже есть: дописываем только новые сообщения. Если переписки разошлись, не трогаем ни одну.</summary>
        bool Update(Item i, Chat c, SessionIndex index, string id)
        {
            if (mode == Conflict.Skip) return false;
            var have = index.Load(id); var file = index.File(id);
            int same = Chat.Common(c, have);
            if (same == c.Messages.Count) return false;
            var fresh = c.Messages.Skip(same).ToList();
            if (same < have.Messages.Count) throw new InvalidOperationException("в Claude и ChatGPT эту сессию продолжили по-разному, обе версии оставлены как есть");
            var time = Math.Max(c.End, Scanner.Ms(Fs.MTime(file)));
            string text;
            if (index.App == Apps.Gpt)
            {
                long ordinal = -1;
                foreach (var l in Lines(file))
                {
                    if (l.StartsWith("{") && l.Contains("\"session_meta\"") && ordinal < 0) { try { if ((Js.Parse(l) as JObject)?["payload"].Str("history_mode") == "paginated") ordinal = 0; } catch (JsonException) { } }
                    if (ordinal >= 0) try { ordinal = Math.Max(ordinal, Js.Parse(l).Num("ordinal") + 1); } catch (JsonException) { }
                }
                text = ChatWriter.CodexTurns(fresh, id, ordinal);
                codexSessions = true;
            }
            else
            {
                string parent = null, cwd = null;
                foreach (var l in Lines(file)) try { if (Js.Parse(l) is JObject j && j.Str("uuid") is string u && (j["isSidechain"] as JValue)?.Value as bool? != true) { parent = u; cwd = j.Str("cwd") ?? cwd; } } catch (JsonException) { }
                text = ChatWriter.ClaudeRecords(fresh, id, cwd ?? have.Cwd, parent);
            }
            Backup(file);
            Fs.WriteAtomic(file, s =>
            {
                long len; using (var o = Fs.OpenShared(file)) { o.CopyTo(s, 1 << 17); len = o.Length; if (len > 0) { o.Position = len - 1; if (o.ReadByte() != '\n') s.WriteByte((byte)'\n'); } }
                var b = new UTF8Encoding(false).GetBytes(text); s.Write(b, 0, b.Length);
            }, DateTimeOffset.FromUnixTimeMilliseconds(time).UtcDateTime);
            if (index.App == Apps.Claude && env.HasAccount)
                foreach (var f in Fs.Files(env.SessionsDir, "local_*.json"))
                    if (Fs.ReadText(f).Contains(id) && Js.TryLoad(f) is JObject j && string.Equals(j.Str("cliSessionId"), id, StringComparison.OrdinalIgnoreCase)) { Backup(f); j["lastActivityAt"] = time; Fs.WriteText(f, j.ToString(Formatting.None)); }
            index.Set(id, file);
            rep.Files++;
            return true;
        }

        static IEnumerable<string> Lines(string file) { using (var r = new StreamReader(Fs.OpenShared(file), Encoding.UTF8)) { string l; while ((l = r.ReadLine()) != null) if (l.Length > 1) yield return l; } }

        /// <summary>Рабочая папка для перенесённой сессии. У обычных чатов и сессий без проекта её нет — даём отдельную.</summary>
        string Workspace(Item i, Chat c)
        {
            var old = i.Cwd ?? c.Cwd;
            if (old != null && old.Length > 2 && old[1] == ':')
            {
                var to = map.Map(old);
                if (Fs.DirExists(to)) return to;
                if (old.IndexOf(@"\scratch-workspaces\", StringComparison.OrdinalIgnoreCase) < 0) { try { Fs.MkDir(to); return to; } catch (Exception e) when (Fs.IsIo(e)) { } }
            }
            var name = Regex.Replace(c.Title ?? "", "[^\\p{L}\\p{Nd} _-]+", " ").Trim(); if (name.Length > 40) name = name.Substring(0, 40).Trim();
            var dir = Path.Combine(env.Home, "ImportedChats", (name == "" ? "chat" : name) + " " + c.Id.Substring(0, Math.Min(6, c.Id.Length)));
            Fs.MkDir(dir);
            foreach (var e in archive.Entries(i).Where(x => x.FullName.Split('/')[2] == "cwd")) // файлы, созданные в сессии
            {
                var parts = e.FullName.Split(new[] { '/' }, 4)[3].Split('/'); foreach (var x in parts) Safe(x);
                var f = Path.Combine(dir, Path.Combine(parts));
                if (!Fs.FileExists(f)) Fs.WriteAtomic(f, s => { using (var o = e.Open()) o.CopyTo(s); }, Archive.Time(e));
            }
            return dir;
        }

        // ---------- то, что Codex хранит в общих файлах ----------

        bool codexSessions;

        void AddThreadName(string id, string name, DateTime utc)
        {
            if (string.IsNullOrWhiteSpace(name)) return;
            var f = Path.Combine(env.CodexDir, "session_index.jsonl");
            if (threadNames == null) threadNames = CodexScanner.Names(env.CodexDir);
            if (threadNames.TryGetValue(id, out var old) && (old == name || mode != Conflict.Overwrite)) return;
            threadNames[id] = name;
            Backup(f);
            var text = Fs.FileExists(f) ? Fs.ReadText(f) : "";
            Fs.WriteText(f, text + (text == "" || text.EndsWith("\n") ? "" : "\n") + new JObject { ["id"] = id, ["thread_name"] = name, ["updated_at"] = utc.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'") }.ToString(Formatting.None) + "\n");
        }
        Dictionary<string, string> threadNames;

        bool SetCodexMcp(string name, JObject c)
        {
            var f = Path.Combine(env.CodexDir, "config.toml");
            var text = Fs.FileExists(f) ? Fs.ReadText(f) : "";
            var old = Toml.Parse(text).Root["mcp_servers"]?[name];
            servers[name + " (Codex)"] = mode != Conflict.Overwrite && old is JObject have ? have : c;
            if (old != null)
            {
                if (JToken.DeepEquals(old, c)) return false;
                if (mode != Conflict.Overwrite) { rep.Warnings.Add("Коннектор «" + name + "» уже настроен в Codex — оставлен как есть"); return false; }
            }
            var res = Toml.SetMcp(text, name, c);
            Backup(f); Fs.WriteText(f, res);
            return true;
        }

        /// <summary>Просит Codex при следующем запуске заново просмотреть файлы сессий: так новые сразу попадут в список.</summary>
        void RefreshCodexList()
        {
            var db = Path.Combine(env.CodexDir, "state_5.sqlite");
            if (!codexSessions || !Fs.FileExists(db)) return;
            var error = Sqlite.Exec(db, "UPDATE backfill_state SET status='pending', last_watermark=NULL WHERE id=1");
            if (error != null) rep.Warnings.Add("Не удалось обновить список сессий Codex (" + error + "). Сессии перенесены; если их не видно, найдите их поиском.");
        }
    }

    /// <summary>SQLite, встроенная в Windows 10 и 11.</summary>
    static class Sqlite
    {
        [DllImport("winsqlite3", CallingConvention = CallingConvention.StdCall)] static extern int sqlite3_open_v2(byte[] file, out IntPtr db, int flags, IntPtr vfs);
        [DllImport("winsqlite3", CallingConvention = CallingConvention.StdCall)] static extern int sqlite3_exec(IntPtr db, byte[] sql, IntPtr cb, IntPtr arg, IntPtr err);
        [DllImport("winsqlite3", CallingConvention = CallingConvention.StdCall)] static extern int sqlite3_busy_timeout(IntPtr db, int ms);
        [DllImport("winsqlite3", CallingConvention = CallingConvention.StdCall)] static extern int sqlite3_close(IntPtr db);
        static byte[] Z(string s) => Encoding.UTF8.GetBytes(s + "\0");

        /// <summary>null — успешно, иначе описание ошибки.</summary>
        public static string Exec(string file, string sql)
        {
            IntPtr db = IntPtr.Zero;
            try
            {
                int r = sqlite3_open_v2(Z(file), out db, 2, IntPtr.Zero);
                if (r == 0) { sqlite3_busy_timeout(db, 3000); r = sqlite3_exec(db, Z(sql), IntPtr.Zero, IntPtr.Zero, IntPtr.Zero); }
                return r == 0 ? null : "код " + r;
            }
            catch (Exception e) when (e is DllNotFoundException || e is EntryPointNotFoundException) { return e.Message; }
            finally { if (db != IntPtr.Zero) sqlite3_close(db); }
        }
    }
}

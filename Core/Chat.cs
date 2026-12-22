using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace ClaudeTransfer.Core
{
    public class ChatMessage
    {
        public bool User; public string Text; public long Time;
        public bool Same(ChatMessage o) => User == o.User && Text == o.Text;
    }

    /// <summary>Переписка в общем виде: через него сессии переходят из Claude в ChatGPT и обратно.</summary>
    public class Chat
    {
        public string App, Id, Title, Cwd;
        public List<ChatMessage> Messages = new List<ChatMessage>();
        public long Start => Messages.Select(m => m.Time).FirstOrDefault(t => t > 0);
        public long End => Messages.Select(m => m.Time).DefaultIfEmpty(0).Max();

        public void Add(bool user, string text, long time)
        {
            text = text?.Replace("\r\n", "\n").Trim();
            // Ответ без вопроса ни одна из программ не показывает
            if (string.IsNullOrEmpty(text) || !user && Messages.Count == 0) return;
            Messages.Add(new ChatMessage { User = user, Text = text, Time = time > 0 ? time : Messages.Count > 0 ? Messages[Messages.Count - 1].Time : 0 });
        }

        /// <summary>Сколько первых сообщений совпадает.</summary>
        public static int Common(Chat a, Chat b)
        {
            int n = 0;
            while (n < a.Messages.Count && n < b.Messages.Count && a.Messages[n].Same(b.Messages[n])) n++;
            return n;
        }

        /// <summary>Постоянный id копии: повторное преобразование находит прежнюю копию, а не создаёт новую.</summary>
        public static string Derive(string app, string id)
        {
            byte[] h;
            using (var s = SHA1.Create()) h = s.ComputeHash(Encoding.UTF8.GetBytes("ai-transfer:" + app + ":" + id.ToLowerInvariant()));
            var x = BitConverter.ToString(h, 0, 16).Replace("-", "").ToLowerInvariant();
            return x.Substring(0, 8) + "-" + x.Substring(8, 4) + "-5" + x.Substring(13, 3) + "-8" + x.Substring(17, 3) + "-" + x.Substring(20, 12);
        }
    }

    public static class ChatReader
    {
        const int NoteMax = 2000, ResultMax = 4000;

        public static Chat Read(string app, TextReader r)
        {
            var c = new Chat { App = app };
            string l;
            while ((l = r.ReadLine()) != null)
            {
                if (l.Length < 2) continue;
                JObject j;
                try { j = Js.Parse(l) as JObject; } catch (JsonException) { continue; }
                if (j == null) continue;
                if (app == Apps.Gpt) Codex(c, j); else Claude(c, j);
            }
            return c;
        }
        public static Chat ReadFile(string app, string file) { using (var r = new StreamReader(Fs.OpenShared(file), new UTF8Encoding(false), false, 1 << 16)) return Read(app, r); }

        public static long Time(string iso) => DateTimeOffset.TryParse(iso, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var t) ? t.ToUnixTimeMilliseconds() : 0;
        static bool Yes(JObject j, string k) => (j[k] as JValue)?.Value as bool? == true;
        static string Cut(string s, int max) => s.Length <= max ? s : s.Substring(0, max) + "…";

        // Вид заметок об инструментах такой же, как у импортёра самого Codex
        static string Call(string name, IEnumerable<string> lines) => "[external_agent_tool_call: " + name + "]\n" + string.Concat(lines.Select(x => x + "\n")) + "[/external_agent_tool_call]";
        static string Output(string text, bool error) => "[external_agent_tool_result" + (error ? ": error" : "") + "]\n" + (string.IsNullOrEmpty(text) ? "" : Cut(text, ResultMax) + "\n") + "[/external_agent_tool_result]";
        static string Texts(JToken t) => t is JArray a ? string.Join("\n", a.Select(x => x.Str("text")).Where(x => !string.IsNullOrEmpty(x))) : t is JValue v && v.Type == JTokenType.String ? (string)v : t is JObject o ? Texts(o["content"] ?? o["text"]) : "";

        static void Claude(Chat c, JObject j)
        {
            var type = j.Str("type");
            if (type == "custom-title") { c.Title = j.Str("customTitle") ?? c.Title; return; }
            if (type != "user" && type != "assistant" || Yes(j, "isMeta") || Yes(j, "isSidechain")) return;
            c.Cwd = c.Cwd ?? j.Str("cwd"); c.Id = c.Id ?? j.Str("sessionId");
            var content = (j["message"] as JObject)?["content"];
            var parts = new List<string>(); bool results = false, other = false;
            if (content is JArray a)
                foreach (var b in a.OfType<JObject>())
                    switch (b.Str("type"))
                    {
                        case "text":
                            var t = b.Str("text");
                            if (string.IsNullOrWhiteSpace(t) || type == "user" && Regex.IsMatch(t, @"^\s*<system-reminder>[\s\S]*</system-reminder>\s*$")) break;
                            parts.Add(t); other = true; break;
                        case "tool_use": parts.Add(Call(b.Str("name") ?? "unknown", ClaudeInput(b["input"]))); other = true; break;
                        case "tool_result": parts.Add(Output(Texts(b["content"]), Yes(b, "is_error"))); results = true; break;
                        case "image": case "document": parts.Add("[" + b.Str("type") + "]"); other = true; break;
                    }
            else if (Texts(content) is string s && s != "") { parts.Add(s); other = true; }
            c.Add(type == "user" && !(results && !other), string.Join("\n\n", parts), Time(j.Str("timestamp")));
        }
        static IEnumerable<string> ClaudeInput(JToken t)
        {
            if (!(t is JObject i)) return t == null ? new string[0] : new[] { "input: " + Cut(t.ToString(Formatting.None), NoteMax) };
            var r = new List<string>();
            if (i.Str("description") is string d) r.Add("description: " + d);
            if (i.Str("command") is string k) r.Add("command: " + k);
            if ((i.Str("file_path") ?? i.Str("file")) is string f) r.Add("file: " + f);
            if (r.Count == 0) r.Add("input: " + Cut(i.ToString(Formatting.None), NoteMax));
            return r;
        }

        // Служебные вставки Codex, записанные от имени пользователя
        static readonly Regex Injected = new Regex(@"^\s*(?:# AGENTS\.md instructions|<(?:environment_context|user_instructions|INSTRUCTIONS|permissions instructions|turn_aborted|skill|skills_instructions|subagent_notification|collaboration_mode|apps_instructions|plugins_instructions|hook_prompt|model_switch|recommended_plugins)\b)");

        /// <summary>Текст пользователя из записи Codex. null — если там только служебные вставки.</summary>
        public static string CodexUser(JObject p)
        {
            var parts = new List<string>();
            foreach (var x in (p["content"] as JArray ?? new JArray()).OfType<JObject>())
                if (x.Str("text") is string t) { if (t.Trim() != "" && !Injected.IsMatch(t)) parts.Add(t); }
                else if (x.Str("type") == "input_image") parts.Add("[image]");
            return parts.Count == 0 ? null : string.Join("\n\n", parts);
        }

        static void Codex(Chat c, JObject j)
        {
            if (!(j["payload"] is JObject p)) return;
            var time = Time(j.Str("timestamp"));
            var type = p.Str("type");
            if (j.Str("type") == "session_meta") { if (c.Id == null) { c.Id = p.Str("id"); c.Cwd = p.Str("cwd"); } return; }
            if (j.Str("type") == "event_msg" && type == "thread_rolled_back")
            {
                // Пользователь откатил последние ходы
                for (var n = p.Num("num_turns"); n > 0 && c.Messages.Count > 0; n--) { int at = c.Messages.FindLastIndex(m => m.User); c.Messages.RemoveRange(at, c.Messages.Count - at); }
                return;
            }
            if (j.Str("type") != "response_item") return;
            switch (type)
            {
                case "message":
                    if (p.Str("role") == "user") c.Add(true, CodexUser(p), time);
                    else if (p.Str("role") == "assistant") c.Add(false, string.Join("\n\n", (p["content"] as JArray ?? new JArray()).Select(x => x.Str("text")).Where(x => !string.IsNullOrWhiteSpace(x))), time);
                    break;
                case "function_call": c.Add(false, Call(p.Str("name") ?? "unknown", CodexInput(p.Str("arguments"))), time); break;
                case "custom_tool_call": c.Add(false, Call(p.Str("name") ?? "unknown", new[] { "input: " + Cut(p.Str("input") ?? "", NoteMax) }), time); break;
                case "local_shell_call": c.Add(false, Call("shell", new[] { "command: " + Command((p["action"] as JObject)?["command"]) }), time); break;
                case "web_search_call": c.Add(false, Call("web_search", new[] { "input: " + ((p["action"] as JObject).Str("query") ?? "") }), time); break;
                case "function_call_output": case "custom_tool_call_output": c.Add(false, Output(Texts(p["output"]), false), time); break;
            }
        }
        static string Command(JToken t) => t is JArray a ? string.Join(" ", a.Select(x => x.ToString())) : t?.ToString() ?? "";
        static IEnumerable<string> CodexInput(string args)
        {
            JToken t = null;
            try { t = Js.Parse(args ?? ""); } catch (JsonException) { }
            if (!(t is JObject o)) return new[] { "input: " + Cut(args ?? "", NoteMax) };
            return (o["command"] ?? o["cmd"]) is JToken k ? new[] { "command: " + Cut(Command(k), NoteMax) } : ClaudeInput(o);
        }

        // ---------- официальные выгрузки чатов: conversations.json ----------

        public static IEnumerable<Chat> Export(Stream s)
        {
            using (var r = new JsonTextReader(new StreamReader(s, Encoding.UTF8)) { DateParseHandling = DateParseHandling.None, MaxDepth = null })
                while (r.Read())
                {
                    if (r.TokenType != JsonToken.StartObject) continue;
                    var j = JObject.Load(r);
                    var c = j["mapping"] is JObject map ? FromChatGpt(j, map) : j["chat_messages"] is JArray msgs ? FromClaudeAi(j, msgs) : null;
                    if (c != null && c.Id != null && c.Messages.Count > 0) yield return c;
                }
        }

        static long Seconds(JToken t) => t is JValue v && (v.Type == JTokenType.Float || v.Type == JTokenType.Integer) ? (long)(Convert.ToDouble(v.Value, CultureInfo.InvariantCulture) * 1000) : 0;

        static Chat FromChatGpt(JObject j, JObject map)
        {
            var c = new Chat { App = Apps.Gpt, Id = j.Str("conversation_id") ?? j.Str("id"), Title = j.Str("title") };
            // Переписка хранится деревом: идём от последнего сообщения к началу
            var chain = new List<JObject>(); var seen = new HashSet<string>();
            var at = j.Str("current_node") ?? map.Properties().LastOrDefault()?.Name;
            while (at != null && seen.Add(at) && map[at] is JObject node) { if (node["message"] is JObject m) chain.Add(m); at = node.Str("parent"); }
            chain.Reverse();
            foreach (var m in chain)
            {
                var role = (m["author"] as JObject).Str("role");
                var to = m.Str("recipient");
                if (role != "user" && role != "assistant" || to != null && to != "all" || m["metadata"] is JObject md && Yes(md, "is_visually_hidden_from_conversation")) continue;
                var body = m["content"] as JObject; var kind = body.Str("content_type");
                if (kind != "text" && kind != "multimodal_text" && kind != "code") continue;
                var parts = (body["parts"] as JArray)?.Select(x => x.Type == JTokenType.String ? (string)x : x.Str("text") ?? (x is JObject ? "[image]" : null)).Where(x => !string.IsNullOrWhiteSpace(x));
                c.Add(role == "user", parts == null ? body.Str("text") : string.Join("\n\n", parts), Seconds(m["create_time"]) is long t && t > 0 ? t : Seconds(j["create_time"]));
            }
            return c;
        }

        static Chat FromClaudeAi(JObject j, JArray msgs)
        {
            var c = new Chat { App = Apps.Claude, Id = j.Str("uuid"), Title = j.Str("name") };
            foreach (var m in msgs.OfType<JObject>())
            {
                var t = Texts(m["content"]);
                c.Add(m.Str("sender") == "human", string.IsNullOrWhiteSpace(t) ? m.Str("text") : t, Time(m.Str("created_at")));
            }
            return c;
        }
    }

    /// <summary>Записывает сообщения в формате нужной программы.</summary>
    public static class ChatWriter
    {
        public const string Origin = "ai_transfer";
        static string Iso(long ms) => DateTimeOffset.FromUnixTimeMilliseconds(ms).UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);
        static string Line(JObject j) => j.ToString(Formatting.None) + "\n";
        static long Now => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        public static string Codex(Chat c, string id, string cwd)
        {
            var t = c.Start > 0 ? c.Start : Now;
            var meta = new JObject { ["session_id"] = id, ["id"] = id, ["timestamp"] = Iso(t), ["cwd"] = cwd, ["originator"] = Origin, ["cli_version"] = "0.179.0", ["source"] = "vscode", ["model_provider"] = "openai", ["base_instructions"] = null };
            return Line(new JObject { ["timestamp"] = Iso(t), ["type"] = "session_meta", ["payload"] = meta }) + CodexTurns(c.Messages, id, -1);
        }

        /// <summary>ordinal — номер следующей записи для сессий Codex с нумерацией, иначе -1.</summary>
        public static string CodexTurns(IEnumerable<ChatMessage> messages, string id, long ordinal)
        {
            var b = new StringBuilder(); string turn = null; long started = 0, last = 0, size = 0;
            bool numbered = ordinal >= 0;
            void Put(string type, JObject p)
            {
                var j = new JObject { ["timestamp"] = Iso(last) };
                if (numbered) j["ordinal"] = ordinal++;
                j["type"] = type; j["payload"] = p;
                b.Append(Line(j));
            }
            void Begin() { turn = Origin + "-" + Guid.NewGuid(); started = last; Put("event_msg", new JObject { ["type"] = "task_started", ["turn_id"] = turn, ["started_at"] = last / 1000, ["model_context_window"] = null }); }
            void End() { if (turn != null) Put("event_msg", new JObject { ["type"] = "task_complete", ["turn_id"] = turn, ["last_agent_message"] = null, ["started_at"] = started / 1000, ["completed_at"] = last / 1000 }); turn = null; }
            foreach (var m in messages)
            {
                if (m.User && last > 0) End();
                last = Math.Max(last, m.Time > 0 ? m.Time : last > 0 ? last : Now);
                if (turn == null) Begin();
                size += Encoding.UTF8.GetByteCount(m.Text);
                if (numbered)
                    Put("event_msg", new JObject { ["type"] = "item_completed", ["thread_id"] = id, ["turn_id"] = turn, ["completed_at_ms"] = last, ["item"] = new JObject { ["type"] = m.User ? "UserMessage" : "AgentMessage", ["id"] = Guid.NewGuid().ToString(),
                        ["content"] = new JArray(m.User ? new JObject { ["type"] = "text", ["text"] = m.Text, ["text_elements"] = new JArray() } : new JObject { ["type"] = "Text", ["text"] = m.Text }) } });
                else Put("event_msg", m.User ? new JObject { ["type"] = "user_message", ["message"] = m.Text, ["images"] = new JArray(), ["local_images"] = new JArray(), ["text_elements"] = new JArray() }
                                             : new JObject { ["type"] = "agent_message", ["message"] = m.Text });
                Put("response_item", new JObject { ["type"] = "message", ["role"] = m.User ? "user" : "assistant", ["content"] = new JArray(new JObject { ["type"] = m.User ? "input_text" : "output_text", ["text"] = m.Text }) });
            }
            if (turn != null)
            {
                // Оценка размера, чтобы Codex вовремя сжал длинную переписку
                JObject Use() => new JObject { ["input_tokens"] = 0, ["cached_input_tokens"] = 0, ["output_tokens"] = 0, ["reasoning_output_tokens"] = 0, ["total_tokens"] = size / 4 };
                Put("event_msg", new JObject { ["type"] = "token_count", ["info"] = new JObject { ["total_token_usage"] = Use(), ["last_token_usage"] = Use(), ["model_context_window"] = null }, ["rate_limits"] = null });
                End();
            }
            return b.ToString();
        }

        public static string Claude(Chat c, string id, string cwd) =>
            ClaudeRecords(c.Messages, id, cwd, null) + (string.IsNullOrWhiteSpace(c.Title) ? "" : Line(new JObject { ["type"] = "custom-title", ["customTitle"] = c.Title, ["sessionId"] = id }));

        public static string ClaudeRecords(IEnumerable<ChatMessage> messages, string id, string cwd, string parent)
        {
            var b = new StringBuilder(); long last = 0;
            foreach (var m in messages)
            {
                last = Math.Max(last, m.Time > 0 ? m.Time : last > 0 ? last : Now);
                var uuid = Guid.NewGuid().ToString();
                var msg = m.User ? new JObject { ["role"] = "user", ["content"] = m.Text }
                    : new JObject { ["id"] = "msg_" + uuid.Replace("-", ""), ["type"] = "message", ["role"] = "assistant", ["model"] = "<synthetic>", ["content"] = new JArray(new JObject { ["type"] = "text", ["text"] = m.Text }),
                        ["stop_reason"] = "end_turn", ["stop_sequence"] = null, ["usage"] = new JObject { ["input_tokens"] = 0, ["output_tokens"] = 0, ["cache_creation_input_tokens"] = 0, ["cache_read_input_tokens"] = 0 } };
                b.Append(Line(new JObject { ["parentUuid"] = parent, ["isSidechain"] = false, ["userType"] = "external", ["cwd"] = cwd, ["sessionId"] = id, ["version"] = "2.1.345", ["gitBranch"] = "",
                    ["type"] = m.User ? "user" : "assistant", ["message"] = msg, ["uuid"] = uuid, ["timestamp"] = Iso(last) }));
                parent = uuid;
            }
            return b.ToString();
        }
    }

    /// <summary>Сессии, уже лежащие в программе, и поиск пары: оригинал и его копия.</summary>
    public class SessionIndex
    {
        public readonly string App;
        readonly Dictionary<string, string> files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase), back = new Dictionary<string, string>();
        readonly Dictionary<string, Chat> cache = new Dictionary<string, Chat>();

        public SessionIndex(Env env, string app)
        {
            App = app;
            if (app == Apps.Gpt) foreach (var g in CodexScanner.SessionFiles(env.CodexDir)) Set(g.Key, g.Select(f => Path.Combine(env.CodexDir, f)).OrderByDescending(Fs.MTime).First());
            else foreach (var f in Fs.SubDirs(Path.Combine(env.ClaudeDir, "projects")).SelectMany(d => Fs.Files(d, "*.jsonl")))
                { var id = Path.GetFileNameWithoutExtension(f); if (Env.IsId(id) && (!files.TryGetValue(id, out var old) || Fs.MTime(f) > Fs.MTime(old))) Set(id, f); }
        }
        public void Set(string id, string file) { id = id.ToLowerInvariant(); files[id] = file; back[Chat.Derive(App, id)] = id; cache.Remove(id); }
        public string File(string id) => files.TryGetValue(id, out var f) ? f : null;
        public Chat Load(string id)
        {
            if (cache.TryGetValue(id, out var c)) return c;
            var f = File(id);
            if (f.EndsWith(".zst")) throw new InvalidDataException("сессия сжата программой Codex; откройте её там и повторите");
            return cache[id] = ChatReader.ReadFile(App, f);
        }
        /// <summary>id сессии этой программы, соответствующей сессии другой программы, или null.</summary>
        public string Pair(string app, string id)
        {
            var d = Chat.Derive(app, id);
            return files.ContainsKey(d) ? d : back.TryGetValue(id.ToLowerInvariant(), out var orig) ? orig : null;
        }
    }

    /// <summary>Преобразование того, что не является перепиской: коннекторы, инструкции, команды.</summary>
    public static class Converter
    {
        static readonly Regex Env1 = new Regex(@"^\$\{?([A-Za-z_][A-Za-z0-9_]*)\}?$"), AnyEnv = new Regex(@"\$\{");

        /// <summary>Настройки MCP из вида Claude в вид Codex. null — такой коннектор Codex не поддерживает.</summary>
        public static JObject McpToCodex(JObject c)
        {
            var r = new JObject(); var type = c.Str("type");
            if (c.Str("command") is string cmd)
            {
                if (type != null && type != "stdio" || AnyEnv.IsMatch(cmd)) return null;
                r["command"] = cmd;
                if (c["args"] is JArray a && a.Count > 0) { if (a.Any(x => AnyEnv.IsMatch(x.ToString()))) return null; r["args"] = new JArray(a.Select(x => x.ToString())); }
                if (c.Str("cwd") is string cwd) r["cwd"] = cwd;
                var env = new JObject(); var pass = new JArray();
                foreach (var e in (c["env"] as JObject ?? new JObject()).Properties())
                {
                    var v = e.Value.ToString(); var m = Env1.Match(v);
                    if (m.Success && m.Groups[1].Value == e.Name) pass.Add(e.Name); else if (AnyEnv.IsMatch(v)) return null; else env[e.Name] = v;
                }
                if (pass.Count > 0) r["env_vars"] = pass;
                if (env.HasValues) r["env"] = env;
                return r;
            }
            if (!(c.Str("url") is string url) || type != null && type != "http" && type != "streamable_http" || AnyEnv.IsMatch(url)) return null;
            r["url"] = url;
            JObject fix = new JObject(), byEnv = new JObject();
            foreach (var h in (c["headers"] as JObject ?? new JObject()).Properties())
            {
                var v = h.Value.ToString(); var m = Env1.Match(v);
                var b = h.Name.Equals("authorization", StringComparison.OrdinalIgnoreCase) && v.StartsWith("Bearer ") ? Env1.Match(v.Substring(7)) : Match.Empty;
                if (b.Success) r["bearer_token_env_var"] = b.Groups[1].Value; else if (m.Success) byEnv[h.Name] = m.Groups[1].Value; else if (AnyEnv.IsMatch(v)) return null; else fix[h.Name] = v;
            }
            if (fix.HasValues) r["http_headers"] = fix;
            if (byEnv.HasValues) r["env_http_headers"] = byEnv;
            return r;
        }

        public static JObject McpToClaude(JObject c)
        {
            var r = new JObject();
            if ((c["enabled"] as JValue)?.Value as bool? == false) return null;
            if (c.Str("command") is string cmd)
            {
                r["type"] = "stdio"; r["command"] = cmd; r["args"] = c["args"]?.DeepClone() ?? new JArray();
                var env = c["env"]?.DeepClone() as JObject ?? new JObject();
                foreach (var v in c["env_vars"] as JArray ?? new JArray()) if ((v.Type == JTokenType.String ? (string)v : v.Str("name")) is string n) env[n] = "${" + n + "}";
                if (env.HasValues) r["env"] = env;
                if (c.Str("cwd") is string cwd) r["cwd"] = cwd;
                return r;
            }
            if (!(c.Str("url") is string url)) return null;
            r["type"] = "http"; r["url"] = url;
            var h = c["http_headers"]?.DeepClone() as JObject ?? new JObject();
            foreach (var e in (c["env_http_headers"] as JObject ?? new JObject()).Properties()) h[e.Name] = "${" + e.Value + "}";
            if (c.Str("bearer_token_env_var") is string t) h["Authorization"] = "Bearer ${" + t + "}";
            if (h.HasValues) r["headers"] = h;
            return r;
        }

        // ---------- CLAUDE.md и AGENTS.md ----------

        static readonly Regex Block = new Regex(@"\n*<!-- ai-transfer:(claude|gpt) -->\n[\s\S]*?\n<!-- /ai-transfer -->\n?");

        /// <summary>Вписывает чужие инструкции отдельным блоком, при повторе обновляет его. Свой текст не меняется.</summary>
        public static string Instructions(string target, string source, string sourceApp)
        {
            target = (target ?? "").Replace("\r\n", "\n");
            var text = Block.Replace(source.Replace("\r\n", "\n"), "\n").Trim();
            var own = Block.Replace(target, m => m.Groups[1].Value == sourceApp ? "\n" : m.Value).TrimEnd();
            if (text == "" || own.Contains(text)) return text == "" ? target : own + "\n";
            return (own == "" ? "" : own + "\n\n") + "<!-- ai-transfer:" + sourceApp + " -->\n" + text + "\n<!-- /ai-transfer -->\n";
        }

        /// <summary>Своих команд в Codex больше нет, их заменили скиллы.</summary>
        public static string CommandToSkill(string name, string text)
        {
            var body = text.Replace("\r\n", "\n"); string about = null;
            var m = Regex.Match(body, @"^---\n([\s\S]*?)\n---\n?");
            if (m.Success) { about = Regex.Match(m.Groups[1].Value, @"(?m)^description:\s*(.+)$").Groups[1].Value.Trim().Trim('"', '\''); body = body.Substring(m.Length); }
            if (string.IsNullOrWhiteSpace(about)) about = "Команда /" + name + ", перенесённая из Claude";
            return "---\nname: " + name + "\ndescription: " + JsonConvert.ToString(about) + "\n---\n\n" + body.TrimStart('\n');
        }
    }
}

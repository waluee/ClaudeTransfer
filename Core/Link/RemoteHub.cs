using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace McpLink
{
    public class FarServer { public string Id, Name, Kind, Path, Message; public bool Edit; }
    public class FarPc { public string Id = Secret.Random(6), Name, Print, Device; public int Vpn; }
    public class RemoteConfig { public List<FarPc> Pcs = new List<FarPc>(); public string VpnLinkP; public CloudLogin Cloud; }

    /// <summary>Основной ПК: держит связь с удалёнными ПК и открывает потоки к их MCP-серверам. Оборванный запрос сам не повторяется.</summary>
    public class RemoteHub : IDisposable
    {
        class Line
        {
            public FarPc Pc; public CancellationTokenSource Stop = new CancellationTokenSource(); public volatile bool Online; public string Way, Error; public List<FarServer> Servers = new List<FarServer>(); public Frames Watch;
            public readonly Queue<(Frames F, Task<JObject> First)> Warm = new Queue<(Frames, Task<JObject>)>(); public int Filling;
        }
        /// <summary>Порты, по которым сервер 3x-ui различает удалённые ПК: первый и следующие по номеру.</summary>
        public const int FirstPort = 47800, Numbers = 16;
        const int Ready = 2; readonly string dir, file, title; readonly object lk = new object(); readonly Dictionary<string, Line> lines = new Dictionary<string, Line>();
        public readonly RemoteConfig Set; public readonly Identity Me; public Action<string> Log = _ => { }; public event Action Changed = () => { };
        Xray xray; readonly Dictionary<int, int> ports = new Dictionary<int, int>(); readonly SemaphoreSlim vpn = new SemaphoreSlim(1, 1); bool gone; public string VpnNote = "";

        /// <param name="dir">Папка настроек программы. У каждой программы своя, поэтому и доступ у них раздельный.</param>
        /// <param name="app">Имя программы: его увидит человек за удалённым ПК.</param>
        public RemoteHub(string dir, string app = null)
        {
            this.dir = dir; title = app == null ? Environment.MachineName : Environment.MachineName + ", " + app; file = Path.Combine(dir, "remote.json"); Directory.CreateDirectory(dir);
            try { if (File.Exists(file)) Set = JsonConvert.DeserializeObject<RemoteConfig>(File.ReadAllText(file)); } catch (JsonException) { File.Copy(file, file + ".bad", true); } Set = Set ?? new RemoteConfig(); Me = Identity.Load(dir);
        }
        void Save() { lock (lk) { var t = file + ".tmp"; File.WriteAllText(t, JsonConvert.SerializeObject(Set, Formatting.Indented), new UTF8Encoding(false)); if (File.Exists(file)) File.Replace(t, file, null); else File.Move(t, file); } }
        public void Start() { foreach (var p in Set.Pcs) Begin(p); }

        public (bool Online, string Way, string Error, List<FarServer> Servers) State(string id) { lock (lk) return lines.TryGetValue(id, out var l) ? (l.Online, l.Way, l.Error, l.Servers) : (false, null, null, new List<FarServer>()); }

        // ---------- Способы связи ----------

        public void SetVpn(string link) { if (!string.IsNullOrWhiteSpace(link)) Xray.Outbound(link); Set.VpnLinkP = string.IsNullOrWhiteSpace(link) ? null : Secret.Hide(link.Trim()); Save(); lock (lk) { xray?.Dispose(); xray = null; ports.Clear(); } Again(); }
        public async Task SetCloud(string key) { Set.Cloud = string.IsNullOrWhiteSpace(key) ? null : await CloudLogin.Enroll(key, title, "main"); Save(); Again(); }
        void Again() { List<FarPc> x; lock (lk) x = Set.Pcs.ToList(); foreach (var p in x) { End(p.Id); Begin(p); } }

        async Task<int> VpnPort(int number, CancellationToken stop)
        {
            await vpn.WaitAsync(stop);
            try
            {
                lock (lk) if (xray != null && ports.TryGetValue(number, out int p)) return p;
                var link = Secret.Show(Set.VpnLinkP) ?? throw new UserError("Не задана ссылка VPN."); VpnNote = "Загружаю Xray"; Changed();
                await Xray.Ensure(new Loader { Log = Log, Progress = (a, b) => { if (b > 0) VpnNote = $"Загружаю Xray, {a * 100 / b}%"; } }, stop); VpnNote = "";
                lock (lk)
                {
                    if (gone) throw new OperationCanceledException(); xray?.Dispose(); ports[number] = 0; var c = Xray.MainConfig(link, 1); var one = (JObject)c["inbounds"][0]; var all = new JArray(); var tags = new JArray();
                    foreach (var n in ports.Keys.ToList()) { var x = (JObject)one.DeepClone(); if (ports[n] == 0) ports[n] = Xray.FreePort(); x["port"] = ports[n]; x["tag"] = "app" + n; x["settings"]["rewritePort"] = FirstPort + n - 1; all.Add(x); tags.Add("app" + n); }
                    c["inbounds"] = all; c["routing"]["rules"][0]["inboundTag"] = tags; xray = new Xray(c, Log);
                }
                int port; lock (lk) port = ports[number]; for (int i = 0; i < 50; i++) { if (Ports.Listeners().Any(l => l.Port == port)) break; await Task.Delay(100, stop); } return port;
            }
            finally { vpn.Release(); }
        }

        async Task<(Frames F, string Way)> Dial(FarPc p, CancellationToken stop)
        {
            var ways = new List<string>(); if (p.Vpn > 0 && Set.VpnLinkP != null) ways.Add("VPN"); if (p.Device != null && Set.Cloud != null) ways.Add("облако");
            if (ways.Count == 0) throw new UserError(p.Vpn > 0 && p.Device != null ? "Настройте связь через VPN или облако." : p.Vpn > 0 ? "Настройте связь через VPN." : "Настройте связь через облако.");
            Exception last = null;
            foreach (var w in ways)
            {
                stop.ThrowIfCancellationRequested(); Stream raw = null;
                try
                {
                    if (w == "VPN") { int port = await VpnPort(p.Vpn, stop).ConfigureAwait(false); var t = new TcpClient(); t.Client.Own(); await t.ConnectAsync(IPAddress.Loopback, port).ConfigureAwait(false); t.NoDelay = true; raw = t.GetStream(); }
                    else raw = await Ws.Open(Set.Cloud, "/v1/connect?to=" + Uri.EscapeDataString(p.Device)).ConfigureAwait(false);
                    return (await Secure.Client(raw, Me, p.Print).ConfigureAwait(false), w);
                }
                catch (Exception e) when (e is IOException || e is SocketException || e is UserError) { raw?.Dispose(); last = e; }
            }
            throw last is UserError ? last : new IOException(last.Message.StartsWith("Это не тот") ? last.Message : "Нет связи с другим ПК.", last);
        }

        // ---------- Привязка ----------

        /// <summary>Показывает проверочные цифры и ждёт, пока на другом ПК подтвердят.</summary>
        public async Task<FarPc> Pair(string text, Action<string> digits, CancellationToken stop)
        {
            var c = PairCode.Parse(text); var p = new FarPc { Name = c.Name, Print = c.Print, Vpn = c.Vpn, Device = c.Device }; if (c.Vpn < 0 || c.Vpn > Numbers) throw new UserError("Код повреждён.");
            digits(Identity.Check(c.Print, Me.Print)); var (f, way) = await Dial(p, stop);
            using (f) using (stop.Register(f.Dispose))
            {
                await f.Line(new JObject { ["op"] = "pair", ["once"] = c.Once, ["name"] = title }); JObject a;
                try { a = await f.Line(180000); } catch (IOException) when (stop.IsCancellationRequested) { throw new OperationCanceledException(); }
                if (a?["ok"] == null) throw new UserError((string)a?["error"] ?? "Другой ПК закрыл соединение."); p.Name = (string)a["name"] ?? p.Name;
            }
            lock (lk) { var old = Set.Pcs.FirstOrDefault(x => x.Print == p.Print); if (old != null) { p.Id = old.Id; Set.Pcs.Remove(old); } Set.Pcs.Add(p); } Save(); End(p.Id); Begin(p); Log($"Подключён удалённый ПК: {p.Name}, {way}"); return p;
        }
        public void Forget(string id) { lock (lk) Set.Pcs.RemoveAll(x => x.Id == id); Save(); End(id); Changed(); }

        // ---------- Связь ----------

        void Begin(FarPc p) { var l = new Line { Pc = p }; lock (lk) { if (gone) return; lines[p.Id] = l; } Task.Run(() => Loop(l)); }
        void End(string id) { Line l; lock (lk) { if (!lines.TryGetValue(id, out l)) return; lines.Remove(id); } l.Stop.Cancel(); l.Watch?.Dispose(); Cool(l); }
        static void Cool(Line l) { lock (l.Warm) while (l.Warm.Count > 0) l.Warm.Dequeue().F.Dispose(); }

        async Task Loop(Line l)
        {
            var stop = l.Stop.Token;
            for (int fail = 0; !stop.IsCancellationRequested;)
            {
                string why;
                try
                {
                    var (f, way) = await Dial(l.Pc, stop); l.Watch = f;
                    using (f)
                    {
                        if (stop.IsCancellationRequested) return; await f.Line(new JObject { ["op"] = "watch" });
                        while (await f.Line() is JObject m)
                        {
                            if (m["error"] != null) throw new UserError("Другой ПК больше не принимает подключение. Свяжите их заново.");
                            var s = (m["servers"] as JArray ?? new JArray()).Select(x => x.ToObject<FarServer>()).Where(x => x.Id != null && x.Path?.StartsWith("/") == true).Take(64).ToList(); foreach (var x in s) x.Name = Clean(x.Name);
                            bool first = !l.Online; l.Servers = s; l.Way = way; l.Error = null; l.Online = true; fail = 0; if (first) { Log($"{l.Pc.Name} на связи, {way}"); Fill(l); } Changed();
                        }
                    }
                    why = "Связь прервалась.";
                }
                catch (OperationCanceledException) { return; }
                catch (Exception e) when (e is IOException || e is UserError || e is SocketException || e is ObjectDisposedException || e is InvalidOperationException || e is JsonException) { why = e is UserError || e.Message == "Нет связи с другим ПК." || e.Message.StartsWith("Это не тот") ? e.Message : "Связь прервалась."; }
                if (stop.IsCancellationRequested) return; if (l.Online || l.Error == null) Log($"{l.Pc.Name}: {why}"); l.Online = false; l.Error = why; Cool(l); Changed();
                try { await Task.Delay(Math.Min(30000, 1000 << Math.Min(fail++, 5)), stop); } catch (OperationCanceledException) { return; }
            }
        }
        static string Clean(string s) { s = new string((s ?? "").Where(c => !char.IsControl(c)).Take(60).ToArray()); return s == "" ? "MCP" : s; }

        /// <summary>Заранее открытые соединения: запросу не нужно ждать нового рукопожатия.</summary>
        async void Fill(Line l)
        {
            if (Interlocked.Exchange(ref l.Filling, 1) == 1) return;
            try
            {
                while (l.Online && !l.Stop.IsCancellationRequested)
                {
                    lock (l.Warm) { if (l.Warm.Count(x => !x.F.Dead) >= Ready) return; } var f = (await Dial(l.Pc, l.Stop.Token).ConfigureAwait(false)).F; var first = f.Line(); var _ = first.ContinueWith(t => t.Exception);
                    lock (l.Warm) l.Warm.Enqueue((f, first)); if (!l.Online || l.Stop.IsCancellationRequested) Cool(l);
                }
            }
            catch (Exception e) when (e is IOException || e is UserError || e is SocketException || e is OperationCanceledException) { }
            finally { Interlocked.Exchange(ref l.Filling, 0); }
        }

        /// <summary>Поток к серверу другого ПК. Готовность подтверждается до отправки запроса, поэтому замена мёртвого соединения безопасна.</summary>
        public async Task<Stream> Open(string pc, string server)
        {
            Line l; lock (lk) if (!lines.TryGetValue(pc, out l)) throw new UserError("Этот ПК больше не подключён."); for (int i = 0; !l.Online && i < 80; i++) { if (l.Stop.IsCancellationRequested) break; await Task.Delay(100); } if (!l.Online) throw new UserError(l.Error ?? "Нет связи."); // короткий обрыв пережидаем
            var ask = new JObject { ["op"] = "open", ["id"] = server };
            while (true)
            {
                (Frames F, Task<JObject> First) w; lock (l.Warm) { if (l.Warm.Count == 0) break; w = l.Warm.Dequeue(); } Fill(l);
                try { if (w.F.Dead || w.First.IsCompleted) { w.F.Dispose(); continue; } await w.F.Line(ask); if (await Task.WhenAny(w.First, Task.Delay(6000)) == w.First) { Check(await w.First); return w.F; } } catch (IOException) { } catch (UserError) { w.F.Dispose(); throw; }
                w.F.Dispose();
            }
            var f = (await Dial(l.Pc, l.Stop.Token)).F; try { await f.Line(ask); Check(await f.Line(15000)); Fill(l); return f; } catch (Exception) { f.Dispose(); throw; }
        }
        static void Check(JObject a) { if (a?["ok"] == null) throw a?["error"] != null ? new UserError((string)a["error"]) : (Exception)new IOException("Связь оборвалась."); }

        public void Dispose() { gone = true; List<string> x; lock (lk) x = lines.Keys.ToList(); foreach (var i in x) End(i); lock (lk) { xray?.Dispose(); xray = null; } }
    }
}

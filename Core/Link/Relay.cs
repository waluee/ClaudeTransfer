using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace McpLink
{
    /// <summary>
    /// Точечный фильтр. Для каждого разрешённого сервера открыт один порт, запросы пропускаются только от одного адреса
    /// и только на путь MCP. Это не прокси: выбрать другой адрес назначения из запроса нельзя.
    /// </summary>
    public class Relay : IDisposable
    {
        /// <summary>Доступ к одному серверу. На основном ПК к нему ведёт порт, на удалённом — защищённое соединение.</summary>
        public class Gate : IDisposable
        {
            public Allowed A; public TcpListener L; public CancellationTokenSource Stop = new CancellationTokenSource(); public string[] Hosts = { FarHost };
            public Func<Head, byte[], Stream, CancellationToken, Task> Local; // сервер, на запросы к которому отвечает сама программа
            public Func<Allowed, Task<Stream>> Remote;
            public virtual void Dispose() { Stop.Cancel(); L?.Stop(); }
        }
        public Func<Allowed, Task<Stream>> Remote; // открывает соединение с сервером на другом ПК
        readonly Dictionary<int, Gate> gates = new Dictionary<int, Gate>();
        readonly IPAddress host, peer; readonly string name; readonly int first, last;
        public Action<string> Log = _ => { };
        /// <summary>Лишняя проверка подключившегося: его адрес и наш. false — соединение закрывается.</summary>
        public Func<IPEndPoint, IPEndPoint, bool> Guard = (a, b) => true;

        /// <param name="host">Адрес, на котором открываются порты.</param>
        /// <param name="peer">Единственный адрес, с которого принимаются подключения.</param>
        /// <param name="name">Адрес, по которому обращаются клиенты. Запрос с другим Host отклоняется.</param>
        public Relay(string host, string peer, string name, int first, int last) { this.host = IPAddress.Parse(host); this.peer = IPAddress.Parse(peer); this.name = name; this.first = first; this.last = last; }

        /// <summary>Порты на 127.0.0.1 для программ этого пользователя Windows.</summary>
        public static Relay Here(int first, int last) => new Relay("127.0.0.1", "127.0.0.1", "127.0.0.1", first, last) { Guard = Ports.SameUser };
        public string Url(Allowed a) => $"http://{name}:{a.Port}{a.Path}";

        public bool IsOpen(Allowed a) { lock (gates) return gates.TryGetValue(a.Port, out var g) && g.A == a; }

        public void Open(Allowed a)
        {
            lock (gates)
            {
                if (gates.ContainsKey(a.Port)) return;
                if (a.Port < first || a.Port > last) throw new UserError("Порт вне отведённого диапазона.");
                var g = new Gate { A = a, Hosts = name == "127.0.0.1" ? new[] { name + ":" + a.Port, "localhost:" + a.Port } : new[] { name + ":" + a.Port }, Remote = Remote };
                g.L = new TcpListener(host, a.Port) { ExclusiveAddressUse = true }; g.L.Server.Own();
                try { g.L.Start(32); } catch (SocketException e) { throw new UserError($"Не удалось открыть {host}:{a.Port}: {e.Message}"); }
                gates[a.Port] = g; Task.Run(() => Accept(g));
            }
            Log($"Открыт доступ: {a.Name}, {Url(a)}");
        }

        public void Close(Allowed a)
        {
            Gate g; lock (gates) { if (!gates.TryGetValue(a.Port, out g)) return; gates.Remove(a.Port); }
            g.Dispose(); Log("Доступ закрыт: " + a.Name);
        }

        public void Dispose() { List<Allowed> all; lock (gates) all = gates.Values.Select(g => g.A).ToList(); foreach (var a in all) Close(a); }

        async Task Accept(Gate g)
        {
            while (!g.Stop.IsCancellationRequested)
            {
                TcpClient c; try { c = await g.L.AcceptTcpClientAsync(); } catch (Exception) { if (g.Stop.IsCancellationRequested) return; await Task.Delay(200); continue; }
                c.Client.Own(); bool own; try { var from = (IPEndPoint)c.Client.RemoteEndPoint; own = from.Address.Equals(peer) && Guard(from, (IPEndPoint)c.Client.LocalEndPoint); } catch (Exception e) when (e is SocketException || e is ObjectDisposedException) { c.Close(); continue; }
                if (!own) { Log("Отклонено постороннее подключение: " + g.A.Name); c.Close(); continue; }
                var _ = Task.Run(async () =>
                {
                    using (c) using (g.Stop.Token.Register(c.Close))
                        try { c.NoDelay = true; await Handle(g, c.GetStream()); } catch (Exception e) when (e is IOException || e is SocketException || e is ObjectDisposedException || e is InvalidOperationException) { }
                });
            }
        }

        public class Head
        {
            public string Method, Target, First; public List<KeyValuePair<string, string>> H = new List<KeyValuePair<string, string>>(); public byte[] Rest = new byte[0];
            public string Path => Target.Split('?')[0];
            public string this[string n] => H.Where(h => h.Key.Equals(n, StringComparison.OrdinalIgnoreCase)).Select(h => h.Value).FirstOrDefault();
            public int CountOf(string n) => H.Count(h => h.Key.Equals(n, StringComparison.OrdinalIgnoreCase));
        }

        static async Task<Head> ReadHead(Stream s, byte[] start = null)
        {
            var all = new MemoryStream(); if (start != null) all.Write(start, 0, start.Length); var buf = new byte[8192]; int from = 0;
            while (true)
            {
                var b = all.ToArray();
                for (int i = Math.Max(0, from - 3); i + 3 < b.Length; i++)
                    if (b[i] == 13 && b[i + 1] == 10 && b[i + 2] == 13 && b[i + 3] == 10)
                    {
                        var lines = Encoding.GetEncoding(28591).GetString(b, 0, i).Split(new[] { "\r\n" }, StringSplitOptions.None);
                        var h = new Head { First = lines[0], Rest = b.Skip(i + 4).ToArray() };
                        foreach (var l in lines.Skip(1))
                        {
                            int c = l.IndexOf(':'); if (c < 1 || l.Take(c).Any(x => x <= ' ') || l.IndexOf('\n') >= 0 || l.IndexOf('\r') >= 0) return null;
                            h.H.Add(new KeyValuePair<string, string>(l.Substring(0, c), l.Substring(c + 1).Trim()));
                        }
                        return h;
                    }
                from = b.Length; if (from > 65536) return null;
                int n = await s.ReadAsync(buf, 0, buf.Length); if (n == 0) return null; all.Write(buf, 0, n);
            }
        }

        public static Task Answer(Stream s, string status, string body = "", string type = "text/plain; charset=utf-8", string extra = "")
        {
            var b = Encoding.UTF8.GetBytes(body);
            var h = Encoding.ASCII.GetBytes($"HTTP/1.1 {status}\r\nContent-Type: {type}\r\nContent-Length: {b.Length}\r\n{extra}Connection: close\r\n\r\n");
            return s.WriteAsync(h.Concat(b).ToArray(), 0, h.Length + b.Length);
        }

        public const string FarHost = "mcp-host"; // имя, под которым удалённый ПК ждёт запросы
        static readonly string[] Hop = { "Host", "Connection", "Keep-Alive", "Proxy-Connection", "Proxy-Authorization", "Upgrade", "Expect", "TE", "X-Forwarded-For", "X-Forwarded-Host", "Forwarded" };

        public static async Task Handle(Gate g, Stream s)
        {
            var a = g.A; Head q;
            using (new Timer(_ => s.Close(), null, 30000, Timeout.Infinite)) q = await ReadHead(s); // заголовок не дольше 30 секунд
            var w = q?.First.Split(' ');
            if (w == null || w.Length != 3 || !w[2].StartsWith("HTTP/1.")) { await Answer(s, "400 Bad Request"); return; }
            q.Method = w[0]; q.Target = w[1];
            // Адрес вида http://сайт/ или CONNECT сюда не проходит: разрешён только точный путь этого MCP-сервера
            if (!q.Target.StartsWith("/") || q.Path != a.Path && (a.MessagePath == null || q.Path != a.MessagePath)) { await Answer(s, "404 Not Found"); return; }
            if (q.Method != "GET" && q.Method != "POST" && q.Method != "DELETE") { await Answer(s, "405 Method Not Allowed"); return; }
            // Origin присылают браузеры: открытый в нём сайт не должен обращаться к MCP. Чужой Host — признак той же атаки
            if (q["Origin"] != null || q.CountOf("Host") != 1 || !g.Hosts.Contains(q["Host"])) { await Answer(s, "403 Forbidden"); return; }
            long len = 0;
            if (q["Transfer-Encoding"] != null || q.CountOf("Content-Length") > 1 || q["Content-Length"] != null && (!long.TryParse(q["Content-Length"], System.Globalization.NumberStyles.None, null, out len) || len > 64L << 20)) { await Answer(s, "411 Length Required"); return; }
            if (q["Expect"] != null) { var go = Encoding.ASCII.GetBytes("HTTP/1.1 100 Continue\r\n\r\n"); await s.WriteAsync(go, 0, go.Length); }

            if (g.Local != null) { await g.Local(q, await ReadBody(s, q.Rest, (int)len), s, g.Stop.Token); return; }

            // Порт мог достаться другой программе: пропускаем только ту, которую разрешили
            if (a.Exe != null && !Ports.Listeners().Any(l => l.Port == a.Target && string.Equals(l.Exe, a.Exe, StringComparison.OrdinalIgnoreCase))) { await Answer(s, "502 Bad Gateway", "MCP server is not running"); return; }
            Stream u; string to = FarHost;
            if (a.Kind == "remote") try { u = await g.Remote(a); } catch (Exception e) when (e is UserError || e is IOException || e is OperationCanceledException) { await Answer(s, "502 Bad Gateway", "Remote PC: " + e.Message); return; }
            else
            {
                var ip = IPAddress.Parse(a.Address); var tcp = new TcpClient(ip.AddressFamily); tcp.Client.Own(); to = $"{(ip.AddressFamily == AddressFamily.InterNetworkV6 ? "[" + a.Address + "]" : a.Address)}:{a.Target}";
                try { await tcp.ConnectAsync(ip, a.Target); } catch (SocketException) { tcp.Close(); await Answer(s, "502 Bad Gateway", "MCP server is not running"); return; }
                tcp.NoDelay = true; u = tcp.GetStream();
            }
            using (u) using (g.Stop.Token.Register(u.Dispose))
            {
                var h = new StringBuilder($"{q.Method} {q.Target} HTTP/1.1\r\nHost: {to}\r\nConnection: close\r\n");
                foreach (var x in q.H) if (!Hop.Contains(x.Key, StringComparer.OrdinalIgnoreCase)) h.Append(x.Key).Append(": ").Append(x.Value).Append("\r\n");
                var hb = Encoding.GetEncoding(28591).GetBytes(h.Append("\r\n").ToString()); await u.WriteAsync(hb, 0, hb.Length);
                long left = len; int first = (int)Math.Min(left, q.Rest.Length); await u.WriteAsync(q.Rest, 0, first); left -= first;
                var buf = new byte[65536];
                while (left > 0) { int n = await s.ReadAsync(buf, 0, (int)Math.Min(buf.Length, left)); if (n == 0) return; await u.WriteAsync(buf, 0, n); left -= n; }
                var gone = Watch(s, u);

                byte[] rest = null; Head r;
                do { r = await ReadHead(u, rest); if (r == null) { await Answer(s, "502 Bad Gateway"); return; } rest = r.Rest; } while (r.First.Contains(" 100 "));
                h.Clear().Append(r.First).Append("\r\n");
                foreach (var x in r.H) if (!x.Key.Equals("Connection", StringComparison.OrdinalIgnoreCase) && !x.Key.Equals("Keep-Alive", StringComparison.OrdinalIgnoreCase)) h.Append(x.Key).Append(": ").Append(x.Value).Append("\r\n");
                hb = Encoding.GetEncoding(28591).GetBytes(h.Append("Connection: close\r\n\r\n").ToString()); await s.WriteAsync(hb, 0, hb.Length);
                bool none = r.First.Contains(" 204") || r.First.Contains(" 304");
                left = none ? 0 : r["Transfer-Encoding"] == null && long.TryParse(r["Content-Length"], out var cl) ? cl : long.MaxValue;
                first = (int)Math.Min(left, r.Rest.Length); await s.WriteAsync(r.Rest, 0, first); left -= first;
                while (left > 0) { int n = await u.ReadAsync(buf, 0, (int)Math.Min(buf.Length, left)); if (n == 0) break; await s.WriteAsync(buf, 0, n); left -= n; }
            }
        }

        /// <summary>Клиент отключился — закрываем и соединение с сервером, иначе открытые потоки копятся.</summary>
        static async Task Watch(Stream s, Stream up)
        {
            var b = new byte[256]; try { while (await s.ReadAsync(b, 0, b.Length) > 0) { } } catch (Exception) { }
            up.Dispose();
        }

        static async Task<byte[]> ReadBody(Stream s, byte[] rest, int len)
        {
            var b = new byte[len]; int at = Math.Min(len, rest.Length); Array.Copy(rest, b, at);
            while (at < len) { int n = await s.ReadAsync(b, at, len - at); if (n == 0) throw new IOException(); at += n; }
            return b;
        }
    }
}

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace McpLink
{
    /// <summary>Регистрация этого ПК на ретрансляторе. Получается по ключу, который выдаёт владелец сервера.</summary>
    public class CloudLogin
    {
        public string Server, Print, Device, TokenP; [JsonIgnore] public string Token => Secret.Show(TokenP);

        public static async Task<CloudLogin> Enroll(string key, string name, string role)
        {
            var j = Secret.Key(key, "mcpr1", "Вставьте ключ сервера, он начинается с mcpr1."); var l = new CloudLogin { Server = (string)j["u"], Print = (string)j["f"] };
            if (string.IsNullOrEmpty(l.Server) || j["k"] == null) throw new UserError("Ключ сервера повреждён.");
            var body = new JObject { ["key"] = j["k"], ["name"] = name, ["role"] = role }.ToString(Formatting.None); string head; byte[] rest;
            using (var s = await Net443.Open(l.Server, l.Print).ConfigureAwait(false))
            {
                var b = Encoding.UTF8.GetBytes(body); var h = Encoding.ASCII.GetBytes($"POST /v1/enroll HTTP/1.1\r\nHost: {l.Server}\r\nContent-Type: application/json\r\nContent-Length: {b.Length}\r\nConnection: close\r\n\r\n");
                await s.WriteAsync(h.Concat(b).ToArray(), 0, h.Length + b.Length).ConfigureAwait(false); (head, rest) = await Net443.Head(s).ConfigureAwait(false);
                var m = new MemoryStream(); m.Write(rest, 0, rest.Length); var buf = new byte[4096]; try { for (int n; m.Length < 65536 && (n = await s.ReadAsync(buf, 0, buf.Length).ConfigureAwait(false)) > 0;) m.Write(buf, 0, n); } catch (IOException) { } rest = m.ToArray();
            }
            JObject a = null; var t = Encoding.UTF8.GetString(rest); int from = t.IndexOf('{'), to = t.LastIndexOf('}'); if (from >= 0 && to > from) try { a = JObject.Parse(t.Substring(from, to - from + 1)); } catch (JsonException) { }
            if (a?["token"] == null) throw new UserError((string)a?["error"] == "devices" ? "По этому ключу уже подключено максимальное число ПК. Попросите владельца сервера убрать старые." : (string)a?["error"] == "slow" ? "Слишком много попыток. Повторите через минуту." : "Сервер не принял ключ.");
            l.Device = (string)a["device"]; l.TokenP = Secret.Hide((string)a["token"]); return l;
        }
    }

    /// <summary>TLS-соединение с ретранслятором: напрямую или через системный прокси, например v2rayN.</summary>
    static class Net443
    {
        static bool viaProxy = true;
        public static async Task<Stream> Open(string server, string print)
        {
            int c = server.LastIndexOf(':'); if (c < 1 || !int.TryParse(server.Substring(c + 1), out int port)) throw new UserError("В ключе неверный адрес сервера."); var host = server.Substring(0, c).Trim('[', ']');
            Uri proxy = null; var u = new Uri($"https://{server}/"); try { var p = WebRequest.GetSystemWebProxy().GetProxy(u); if (p != null && p.Host != u.Host) proxy = p; } catch (Exception) { }
            Exception last = null;
            foreach (var x in proxy == null ? new Uri[] { null } : viaProxy ? new[] { proxy, null } : new[] { null, proxy })
                try { var s = await One(host, port, x, print).ConfigureAwait(false); viaProxy = x != null; return s; } catch (Exception e) when (e is IOException || e is SocketException) { last = e; }
            throw new IOException("Сервер недоступен: " + last.Message);
        }

        static async Task<Stream> One(string host, int port, Uri proxy, string print)
        {
            var t = new TcpClient(AddressFamily.InterNetworkV6); t.Client.DualMode = true; t.Client.Own(); t.NoDelay = true;
            try
            {
                var go = proxy == null ? t.ConnectAsync(host, port) : t.ConnectAsync(proxy.Host, proxy.Port); if (await Task.WhenAny(go, Task.Delay(10000)).ConfigureAwait(false) != go) { var _ = go.ContinueWith(x => x.Exception); throw new IOException("нет ответа"); } await go.ConfigureAwait(false);
                Stream s = t.GetStream();
                if (proxy != null)
                {
                    var q = Encoding.ASCII.GetBytes($"CONNECT {(host.Contains(":") ? "[" + host + "]" : host)}:{port} HTTP/1.1\r\nHost: {host}:{port}\r\n\r\n"); await s.WriteAsync(q, 0, q.Length).ConfigureAwait(false);
                    var h = Head(s); if (await Task.WhenAny(h, Task.Delay(15000)).ConfigureAwait(false) != h) { var _ = h.ContinueWith(x => x.Exception); throw new IOException("прокси не отвечает"); } if (!(await h.ConfigureAwait(false)).Item1.Split('\n')[0].Contains(" 200")) throw new IOException("прокси отказал");
                }
                var ssl = new SslStream(s, false, (o, c, ch, e) => string.IsNullOrEmpty(print) ? e == SslPolicyErrors.None : c != null && Secret.Same(Secret.Sha(c.GetRawCertData()), print));
                var a = ssl.AuthenticateAsClientAsync(host, null, SslProtocols.Tls12, false); if (await Task.WhenAny(a, Task.Delay(15000)).ConfigureAwait(false) != a) { var _ = a.ContinueWith(x => x.Exception); throw new IOException("нет ответа TLS"); }
                try { await a.ConfigureAwait(false); } catch (AuthenticationException) { throw new IOException("ключ сервера не совпал"); } return ssl;
            }
            catch (Exception) { t.Close(); throw; }
        }

        public static async Task<(string, byte[])> Head(Stream s)
        {
            var m = new List<byte>(); var b = new byte[1]; // заголовок короткий, лишнего не забираем
            while (m.Count < 16384) { if (await s.ReadAsync(b, 0, 1).ConfigureAwait(false) == 0) throw new IOException("сервер закрыл соединение"); m.Add(b[0]); int n = m.Count; if (n > 3 && m[n - 1] == 10 && m[n - 2] == 13 && m[n - 3] == 10 && m[n - 4] == 13) return (Encoding.ASCII.GetString(m.ToArray()), new byte[0]); }
            throw new IOException("неверный ответ сервера");
        }
    }

    /// <summary>WebSocket к ретранслятору. Свой, потому что в .NET Framework нельзя проверить отпечаток сервера для отдельного соединения.</summary>
    public class Ws : TaskStream
    {
        readonly Stream s; readonly SemaphoreSlim w = new SemaphoreSlim(1, 1); long left; bool masked, last = true, eof, gone; int op; readonly byte[] mask = new byte[4]; int maskAt; static readonly RandomNumberGenerator Rnd = RandomNumberGenerator.Create();
        public DateTime Heard = DateTime.UtcNow;
        Ws(Stream s) { this.s = s; }

        public static async Task<Ws> Open(CloudLogin l, string path)
        {
            var s = await Net443.Open(l.Server, l.Print).ConfigureAwait(false);
            try
            {
                var k = new byte[16]; Rnd.GetBytes(k); var key = Convert.ToBase64String(k);
                var q = Encoding.ASCII.GetBytes($"GET {path} HTTP/1.1\r\nHost: {l.Server}\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Version: 13\r\nSec-WebSocket-Key: {key}\r\nAuthorization: Bearer {l.Device}.{l.Token}\r\n\r\n"); await s.WriteAsync(q, 0, q.Length).ConfigureAwait(false);
                var h = Net443.Head(s); if (await Task.WhenAny(h, Task.Delay(25000)).ConfigureAwait(false) != h) { var _ = h.ContinueWith(x => x.Exception); throw new IOException("Сервер не отвечает."); }
                var head = (await h.ConfigureAwait(false)).Item1; var code = head.Split(' ')[1];
                if (code != "101") throw new UserError(code == "401" ? "Доступ на сервере отозван." : code == "404" ? "Другой ПК сейчас не на связи." : code == "429" ? "Слишком много соединений." : "Сервер ответил " + code + ".");
                using (var sha = SHA1.Create()) if (!head.Contains(Convert.ToBase64String(sha.ComputeHash(Encoding.ASCII.GetBytes(key + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11"))))) throw new IOException("Это не ретранслятор.");
                return new Ws(s);
            }
            catch (Exception) { s.Dispose(); throw; }
        }

        async Task Send(int code, byte[] b, int o, int n)
        {
            int h = n < 126 ? 2 : n < 65536 ? 4 : 10; var f = new byte[h + 4 + n]; f[0] = (byte)(0x80 | code); f[1] = (byte)(0x80 | (h == 2 ? n : h == 4 ? 126 : 127)); if (h == 4) { f[2] = (byte)(n >> 8); f[3] = (byte)n; } else if (h == 10) for (int i = 0; i < 8; i++) f[2 + i] = (byte)((long)n >> (56 - 8 * i));
            var m = new byte[4]; Rnd.GetBytes(m); Buffer.BlockCopy(m, 0, f, h, 4); for (int i = 0; i < n; i++) f[h + 4 + i] = (byte)(b[o + i] ^ m[i & 3]);
            await w.WaitAsync().ConfigureAwait(false); try { await s.WriteAsync(f, 0, f.Length).ConfigureAwait(false); } finally { w.Release(); }
        }
        public Task Ping() => Send(9, new byte[0], 0, 0);
        public override async Task WriteAsync(byte[] b, int o, int n, CancellationToken c) { while (n > 0) { int k = Math.Min(n, 65535); await Send(2, b, o, k).ConfigureAwait(false); o += k; n -= k; } }

        async Task<bool> Next()
        {
            var h = new byte[8];
            while (true)
            {
                if (!await Fill(s, h, 2).ConfigureAwait(false)) return false; Heard = DateTime.UtcNow; int code = h[0] & 15; last = (h[0] & 0x80) != 0; masked = (h[1] & 0x80) != 0; long n = h[1] & 127;
                if (n == 126) { if (!await Fill(s, h, 2).ConfigureAwait(false)) return false; n = h[0] << 8 | h[1]; } else if (n == 127) { if (!await Fill(s, h, 8).ConfigureAwait(false)) return false; n = 0; for (int i = 0; i < 8; i++) n = n << 8 | h[i]; if (n < 0) return false; }
                if (masked && !await Fill(s, mask, 4).ConfigureAwait(false)) return false; maskAt = 0;
                if (code < 8) { if (code != 0) op = code; left = n; if (n > 0 || last) return true; continue; }
                if (n > 125) return false; var p = new byte[n]; if (!await Fill(s, p, (int)n).ConfigureAwait(false)) return false; if (masked) for (int i = 0; i < n; i++) p[i] ^= mask[i & 3];
                if (code == 8) return false; if (code == 9) await Send(10, p, 0, p.Length).ConfigureAwait(false);
            }
        }

        public override async Task<int> ReadAsync(byte[] b, int o, int n, CancellationToken c)
        {
            if (n == 0) return 0; while (left == 0) if (eof || !await Next().ConfigureAwait(false)) { eof = true; return 0; }
            int k = await s.ReadAsync(b, o, (int)Math.Min(n, left), CancellationToken.None).ConfigureAwait(false); if (k == 0) { eof = true; return 0; } if (masked) for (int i = 0; i < k; i++) b[o + i] ^= mask[maskAt++ & 3]; left -= k; return k;
        }

        /// <summary>Одно текстовое сообщение управляющего канала, null — канал закрыт.</summary>
        public async Task<string> Text()
        {
            var m = new MemoryStream(); do { if (!await Next().ConfigureAwait(false) || left + m.Length > 65536) return null; var b = new byte[left]; if (!await Fill(s, b, b.Length).ConfigureAwait(false)) return null; left = 0; m.Write(b, 0, b.Length); } while (!last); return Encoding.UTF8.GetString(m.ToArray());
        }
        protected override void Dispose(bool d) { if (gone) return; gone = true; s.Dispose(); base.Dispose(d); }
    }
}

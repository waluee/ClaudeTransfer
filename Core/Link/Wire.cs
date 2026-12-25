using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace McpLink
{
    /// <summary>Запущенные программой процессы наследуют её сокеты и держали бы закрытый порт открытым, пока живут сами.</summary>
    static class Sockets
    {
        [System.Runtime.InteropServices.DllImport("kernel32.dll")] static extern bool SetHandleInformation(IntPtr h, uint mask, uint flags);
        public static void Own(this System.Net.Sockets.Socket s) => SetHandleInformation(s.Handle, 1, 0);
    }

    /// <summary>Основа потоков поверх Task. Старые Begin/End в Stream не дают читать и писать одновременно, а SslStream пользуется именно ими.</summary>
    public abstract class TaskStream : Stream
    {
        public override bool CanRead => true; public override bool CanWrite => true; public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException(); public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override long Seek(long o, SeekOrigin s) => throw new NotSupportedException(); public override void SetLength(long v) => throw new NotSupportedException();
        public override void Flush() { } public override Task FlushAsync(CancellationToken c) => Task.CompletedTask;
        public abstract override Task<int> ReadAsync(byte[] b, int o, int n, CancellationToken c); public abstract override Task WriteAsync(byte[] b, int o, int n, CancellationToken c);
        public override int Read(byte[] b, int o, int n) => Task.Run(() => ReadAsync(b, o, n, CancellationToken.None)).GetAwaiter().GetResult();
        public override void Write(byte[] b, int o, int n) => Task.Run(() => WriteAsync(b, o, n, CancellationToken.None)).GetAwaiter().GetResult();
        public override IAsyncResult BeginRead(byte[] b, int o, int n, AsyncCallback cb, object st) => Apm(ReadAsync(b, o, n, CancellationToken.None), cb, st);
        public override int EndRead(IAsyncResult r) => ((Task<int>)r).GetAwaiter().GetResult();
        public override IAsyncResult BeginWrite(byte[] b, int o, int n, AsyncCallback cb, object st) => Apm(Zero(WriteAsync(b, o, n, CancellationToken.None)), cb, st);
        public override void EndWrite(IAsyncResult r) => ((Task<int>)r).GetAwaiter().GetResult();
        static async Task<int> Zero(Task t) { await t.ConfigureAwait(false); return 0; }
        static Task<int> Apm(Task<int> t, AsyncCallback cb, object st)
        {
            var x = new TaskCompletionSource<int>(st, TaskCreationOptions.RunContinuationsAsynchronously);
            t.ContinueWith(d => { if (d.IsFaulted) x.TrySetException(d.Exception.InnerExceptions); else if (d.IsCanceled) x.TrySetCanceled(); else x.TrySetResult(d.Result); }, TaskScheduler.Default);
            if (cb != null) x.Task.ContinueWith(d => cb(d), TaskScheduler.Default); return x.Task;
        }

        public static async Task<bool> Fill(Stream s, byte[] b, int n) { for (int at = 0; at < n;) { int k = await s.ReadAsync(b, at, n - at, CancellationToken.None).ConfigureAwait(false); if (k == 0) return false; at += k; } return true; }
    }

    /// <summary>
    /// Кадры внутри шифрованного соединения. Пустой кадр каждые 25 секунд не даёт серверам закрыть тихое соединение, пока Altium или NX долго считает,
    /// и помогает быстро заметить обрыв. Последний кадр отличает нормальное завершение от обрыва.
    /// </summary>
    public class Frames : TaskStream
    {
        const int End = 0xFFFF, Max = 16384; readonly Stream s; readonly SemaphoreSlim w = new SemaphoreSlim(1, 1); readonly Timer beat; long heard = Environment.TickCount; int left; int reading; volatile bool eof, sentEnd, gone; readonly TaskCompletionSource<bool> over = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly DateTime Born = DateTime.UtcNow;
        public static int BeatMs = 25000; // в проверках короче
        public Frames(Stream s) { this.s = s; beat = new Timer(_ => Beat(), null, BeatMs, BeatMs); }
        public bool Dead => gone || eof;
        async void Beat() { try { if (Volatile.Read(ref reading) == 1 && unchecked(Environment.TickCount - (int)Interlocked.Read(ref heard)) > BeatMs * 3.4) { Dispose(); return; } if (await w.WaitAsync(0).ConfigureAwait(false)) try { if (!sentEnd) await s.WriteAsync(new byte[2], 0, 2).ConfigureAwait(false); } finally { w.Release(); } } catch (Exception) { Dispose(); } }

        public override async Task<int> ReadAsync(byte[] b, int o, int n, CancellationToken c)
        {
            if (n == 0) return 0; var h = new byte[2]; if (Interlocked.CompareExchange(ref reading, 1, 0) != 0) throw new IOException("Соединение уже читают."); Interlocked.Exchange(ref heard, Environment.TickCount); bool more = false; // тишина считается обрывом, только пока мы слушаем
            try { int k = await Take(b, o, n, h).ConfigureAwait(false); more = k > 0; return k; } catch (Exception e) when (e is ObjectDisposedException || e is InvalidOperationException) { throw new IOException("Связь оборвалась.", e); } finally { Volatile.Write(ref reading, 0); if (!more) over.TrySetResult(true); }
        }

        async Task<int> Take(byte[] b, int o, int n, byte[] h)
        {
            while (left == 0)
            {
                if (eof) return 0; if (gone) throw new IOException("Соединение закрыто."); if (!await Fill(s, h, 2).ConfigureAwait(false)) { eof = true; throw new IOException("Связь оборвалась."); }
                Interlocked.Exchange(ref heard, Environment.TickCount); left = h[0] << 8 | h[1]; if (left == End) { left = 0; eof = true; return 0; } if (left > Max) throw new IOException("Неверный кадр.");
            }
            int k = await s.ReadAsync(b, o, Math.Min(n, left), CancellationToken.None).ConfigureAwait(false); if (k == 0) throw new IOException("Связь оборвалась."); Interlocked.Exchange(ref heard, Environment.TickCount); left -= k; return k;
        }

        public override async Task WriteAsync(byte[] b, int o, int n, CancellationToken c)
        {
            while (n > 0)
            {
                int k = Math.Min(n, Max); var f = new byte[k + 2]; f[0] = (byte)(k >> 8); f[1] = (byte)k; Buffer.BlockCopy(b, o, f, 2, k);
                await w.WaitAsync().ConfigureAwait(false); try { if (sentEnd || gone) throw new IOException("Соединение уже закрыто."); await s.WriteAsync(f, 0, f.Length).ConfigureAwait(false); } finally { w.Release(); }
                o += k; n -= k;
            }
        }

        /// <summary>Сообщает о конце и ждёт, пока другая сторона дочитает: иначе последние байты могут пропасть.</summary>
        public async Task Finish()
        {
            try
            {
                await w.WaitAsync().ConfigureAwait(false); try { if (sentEnd) return; sentEnd = true; await s.WriteAsync(new byte[] { 255, 255 }, 0, 2).ConfigureAwait(false); } finally { w.Release(); }
                if (Volatile.Read(ref reading) == 0) { var _ = Drain(); } // иначе конца дождётся тот, кто уже читает
                await Task.WhenAny(over.Task, Task.Delay(8000)).ConfigureAwait(false);
            }
            catch (Exception e) when (e is IOException || e is ObjectDisposedException || e is InvalidOperationException) { }
            finally { Dispose(); }
        }
        async Task Drain() { var b = new byte[4096]; try { while (await ReadAsync(b, 0, b.Length, CancellationToken.None).ConfigureAwait(false) > 0) { } } catch (IOException) { } }
        protected override void Dispose(bool d) { if (gone) return; gone = true; beat.Dispose(); Bye(); base.Dispose(d); }
        /// <summary>Прощальный кадр: посредники замечают закрытие только через несколько секунд, а другая сторона должна прервать работу сразу.</summary>
        async void Bye()
        {
            try { if (!sentEnd && await w.WaitAsync(0).ConfigureAwait(false)) { sentEnd = true; await Task.WhenAny(s.WriteAsync(new byte[] { 255, 255 }, 0, 2), Task.Delay(1000)).ConfigureAwait(false); await Task.Delay(100).ConfigureAwait(false); } } catch (Exception) { }
            s.Dispose();
        }

        public Task Line(JObject j) { var b = Encoding.UTF8.GetBytes(j.ToString(Formatting.None) + "\n"); return WriteAsync(b, 0, b.Length, CancellationToken.None); }
        /// <summary>Одна строка JSON. Читает побайтно, чтобы не забрать начало запроса после неё.</summary>
        public async Task<JObject> Line(int ms)
        {
            var t = Line(); if (await Task.WhenAny(t, Task.Delay(ms)).ConfigureAwait(false) == t) return await t.ConfigureAwait(false);
            var _ = t.ContinueWith(x => x.Exception); Dispose(); throw new IOException("Другой ПК не отвечает.");
        }
        public async Task<JObject> Line()
        {
            const int max = 1 << 20;
            var m = new MemoryStream(); var b = new byte[1];
            while (await ReadAsync(b, 0, 1, CancellationToken.None).ConfigureAwait(false) == 1) { if (b[0] == '\n') try { return JObject.Parse(Encoding.UTF8.GetString(m.ToArray())); } catch (JsonException) { return null; } if (m.Length >= max) return null; m.WriteByte(b[0]); }
            return null;
        }
    }

    /// <summary>Секреты на диске шифрует Windows: прочитать их может только этот пользователь на этом ПК.</summary>
    public static class Secret
    {
        public static string Hide(string s) => string.IsNullOrEmpty(s) ? null : Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(s), null, DataProtectionScope.CurrentUser));
        public static string Show(string s) { if (string.IsNullOrEmpty(s)) return null; try { return Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(s), null, DataProtectionScope.CurrentUser)); } catch (Exception e) when (e is CryptographicException || e is FormatException) { return null; } }
        public static string Random(int n) { var b = new byte[n]; using (var r = RandomNumberGenerator.Create()) r.GetBytes(b); return Url(b); }
        public static string Url(byte[] b) => Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        public static byte[] UnUrl(string s) => Convert.FromBase64String(s.Replace('-', '+').Replace('_', '/') + new string('=', (4 - s.Length % 4) % 4));
        public static string Sha(byte[] b) { using (var h = SHA256.Create()) return BitConverter.ToString(h.ComputeHash(b)).Replace("-", "").ToLowerInvariant(); }
        public static bool Same(string a, string b) { if (a == null || b == null || a.Length != b.Length) return false; int x = 0; for (int i = 0; i < a.Length; i++) x |= a[i] ^ b[i]; return x == 0; }

        /// <summary>Ключ вида «метка.данные» из буфера обмена: переносы и пробелы не мешают.</summary>
        public static JObject Key(string text, string mark, string bad)
        {
            var t = new string((text ?? "").Where(c => !char.IsWhiteSpace(c)).ToArray()); if (!t.StartsWith(mark + ".")) throw new UserError(bad);
            try { return JObject.Parse(Encoding.UTF8.GetString(UnUrl(t.Substring(mark.Length + 1)))); } catch (Exception e) when (e is FormatException || e is JsonException) { throw new UserError(bad + " Возможно, он скопирован не полностью."); }
        }
        public static string Key(JObject j, string mark) => mark + "." + Url(Encoding.UTF8.GetBytes(j.ToString(Formatting.None)));
    }

    /// <summary>Постоянная личность ПК: сертификат с закрытым ключом. Другой ПК запоминает его отпечаток, поэтому посредник не может подменить собеседника.</summary>
    public class Identity
    {
        public X509Certificate2 Cert { get; private set; }
        public string Print => Secret.Sha(Cert.RawData);

        public static Identity Load(string dir)
        {
            var f = Path.Combine(dir, "identity.bin"); byte[] pfx = null;
            try { if (File.Exists(f)) pfx = ProtectedData.Unprotect(File.ReadAllBytes(f), null, DataProtectionScope.CurrentUser); } catch (CryptographicException) { File.Move(f, f + "." + DateTime.Now.ToString("yyMMddHHmmss")); }
            if (pfx == null)
            {
                using (var k = RSA.Create()) { k.KeySize = 2048; using (var c = new CertificateRequest("CN=mcp", k, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1).CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-2), DateTimeOffset.UtcNow.AddYears(30))) pfx = c.Export(X509ContentType.Pfx, ""); }
                Directory.CreateDirectory(dir); File.WriteAllBytes(f, ProtectedData.Protect(pfx, null, DataProtectionScope.CurrentUser));
            }
            return new Identity { Cert = new X509Certificate2(pfx, "", X509KeyStorageFlags.UserKeySet) };
        }

        /// <summary>Четыре цифры, одинаковые на обоих ПК: по ним человек видит, что подключается именно его компьютер.</summary>
        public static string Check(string host, string client) { using (var h = SHA256.Create()) return (BitConverter.ToUInt32(h.ComputeHash(Encoding.ASCII.GetBytes("check" + host + client)), 0) % 10000).ToString("0000"); }
    }

    /// <summary>TLS между двумя ПК поверх любого пути. Проверяются отпечатки обеих сторон, поэтому сервер посередине видит только зашифрованные данные.</summary>
    public static class Secure
    {
        public static async Task<Frames> Client(Stream raw, Identity me, string print)
        {
            var t = new SslStream(raw, false, (o, c, ch, e) => c != null && Secret.Same(Secret.Sha(c.GetRawCertData()), print), (o, h, l, r, i) => me.Cert);
            await Guard(t, raw, t.AuthenticateAsClientAsync("mcp", new X509CertificateCollection { me.Cert }, SslProtocols.Tls12, false)).ConfigureAwait(false); return new Frames(t);
        }

        public static async Task<(Frames S, string Print)> Server(Stream raw, Identity me)
        {
            string print = null; var t = new SslStream(raw, false, (o, c, ch, e) => { if (c == null) return false; print = Secret.Sha(c.GetRawCertData()); return true; });
            await Guard(t, raw, t.AuthenticateAsServerAsync(me.Cert, true, SslProtocols.Tls12, false)).ConfigureAwait(false); return (new Frames(t), print);
        }

        public static async Task Guard(Stream t, Stream raw, Task what, int ms = 15000)
        {
            if (await Task.WhenAny(what, Task.Delay(ms)).ConfigureAwait(false) != what) { raw.Dispose(); var _ = what.ContinueWith(x => x.Exception); throw new IOException("Другой ПК не отвечает."); }
            try { await what.ConfigureAwait(false); }
            catch (Exception e) when (e is AuthenticationException || e is IOException || e is ObjectDisposedException || e is InvalidOperationException) { t.Dispose(); throw new IOException(e is AuthenticationException ? "Это не тот ПК: ключ не совпал." : "Соединение с другим ПК прервано.", e); }
        }
    }

    /// <summary>Код, который показывает MCP-хост. Внутри отпечаток хоста и одноразовый секрет, поэтому пересылать его нужно по доверенному каналу.</summary>
    public class PairCode
    {
        public string Name, Print, Once, Device; public int Vpn; // Vpn — номер ПК на сервере VPN, 0 — этого способа нет
        public override string ToString() => Secret.Key(new JObject { ["n"] = Name, ["f"] = Print, ["s"] = Once, ["r"] = Device, ["v"] = Vpn }, "mcph1");
        public static PairCode Parse(string t)
        {
            var j = Secret.Key(t, "mcph1", "Вставьте код из программы MCP-хост, он начинается с mcph1."); var c = new PairCode { Name = (string)j["n"], Print = (string)j["f"], Once = (string)j["s"], Device = (string)j["r"], Vpn = (int?)j["v"] ?? 0 };
            if (c.Print == null || c.Print.Length != 64 || string.IsNullOrEmpty(c.Once)) throw new UserError("Код повреждён. Создайте на другом ПК новый."); return c;
        }
    }
}

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace McpLink
{
    /// <summary>Ошибка, текст которой можно показать человеку как есть.</summary>
    public class UserError : Exception { public UserError(string m) : base(m) { } }

    /// <summary>Один разрешённый MCP-сервер.</summary>
    public class Allowed
    {
        public string Name, Kind = "http"; // http — уже запущен, stdio — программа запускает сама, remote — на другом ПК
        public int Port;                   // порт, на котором сервер доступен здесь
        public string Address, Path, MessagePath, Exe; public int Target; // для http
        public string Source, Key, Hash;   // для stdio: файл настроек, имя в нём и отпечаток команды
        public string Peer;                // для remote: другой ПК, Key — номер сервера на нём
        public bool Manual;                // адрес введён вручную
    }

    public static class Net
    {
        /// <summary>Адрес в интернете. Всё остальное — этот ПК или локальная сеть.</summary>
        public static bool Public(IPAddress ip)
        {
            if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
            if (IPAddress.IsLoopback(ip)) return false; var b = ip.GetAddressBytes();
            if (b.Length == 16) return !((b[0] & 0xFE) == 0xFC || ip.IsIPv6LinkLocal || ip.IsIPv6Multicast || ip.Equals(IPAddress.IPv6Any));
            return !(b[0] == 0 || b[0] == 10 || b[0] >= 224 || b[0] == 172 && b[1] >= 16 && b[1] < 32 || b[0] == 192 && b[1] == 168 || b[0] == 169 && b[1] == 254 || b[0] == 100 && b[1] >= 64 && b[1] < 128);
        }
    }

    public class Listener { public string Address, Exe; public int Port, Pid; }

    /// <summary>Таблица соединений Windows: кто слушает порт и кто к нам подключился.</summary>
    public static class Ports
    {
        static IEnumerable<(byte[] Ip, int Port, byte[] FarIp, int FarPort, int Pid)> Table(int af, int cls)
        {
            int size = 0; GetExtendedTcpTable(IntPtr.Zero, ref size, false, af, cls, 0); size += 8192; var p = Marshal.AllocHGlobal(size); var r = new List<(byte[], int, byte[], int, int)>();
            try
            {
                if (GetExtendedTcpTable(p, ref size, false, af, cls, 0) != 0) return r; int n = Marshal.ReadInt32(p), row = af == 2 ? 24 : 56, len = af == 2 ? 4 : 16;
                int Swap(int raw) => (raw & 0xFF) << 8 | raw >> 8 & 0xFF; byte[] Ip(IntPtr at) { var b = new byte[len]; Marshal.Copy(at, b, 0, len); return b; }
                for (int i = 0; i < n; i++) { var at = p + 4 + i * row; r.Add(af == 2 ? (Ip(at + 4), Swap(Marshal.ReadInt32(at, 8)), Ip(at + 12), Swap(Marshal.ReadInt32(at, 16)), Marshal.ReadInt32(at, 20)) : (Ip(at), Swap(Marshal.ReadInt32(at, 20)), Ip(at + 24), Swap(Marshal.ReadInt32(at, 44)), Marshal.ReadInt32(at, 52))); }
                return r;
            }
            finally { Marshal.FreeHGlobal(p); }
        }

        public static List<Listener> Listeners()
        {
            var r = new List<Listener>(); var names = new Dictionary<int, string>();
            foreach (int af in new[] { 2, 23 }) foreach (var t in Table(af, 3)) { if (!names.TryGetValue(t.Pid, out var exe)) names[t.Pid] = exe = ExeOf(t.Pid); r.Add(new Listener { Address = new IPAddress(t.Ip).ToString(), Port = t.Port, Pid = t.Pid, Exe = exe }); }
            return r;
        }

        /// <summary>
        /// Подключился ли процесс этого же пользователя Windows. На общем ПК к 127.0.0.1 может обратиться любой вошедший,
        /// а доступ к чужому MCP-серверу выдан только одному человеку.
        /// </summary>
        public static bool SameUser(IPEndPoint client, IPEndPoint server)
        {
            byte[] a = client.Address.GetAddressBytes(), b = server.Address.GetAddressBytes(); int pid = Table(a.Length == 4 ? 2 : 23, 5).Where(t => t.Port == client.Port && t.FarPort == server.Port && t.Ip.SequenceEqual(a) && t.FarIp.SequenceEqual(b)).Select(t => t.Pid).FirstOrDefault(); if (pid <= 4) return false;
            var h = OpenProcess(0x1000, false, pid);
            if (h != IntPtr.Zero) try { if (OpenProcessToken(h, 8, out var tok)) try { using (var me = WindowsIdentity.GetCurrent()) using (var he = new WindowsIdentity(tok)) return he.User == me.User; } finally { CloseHandle(tok); } } finally { CloseHandle(h); }
            // Процесс с правами администратора свой токен не показывает: тогда он должен быть хотя бы в том же сеансе
            return ProcessIdToSessionId(pid, out int his) && ProcessIdToSessionId(System.Diagnostics.Process.GetCurrentProcess().Id, out int mine) && his == mine && his != 0;
        }

        public static string ExeOf(int pid)
        {
            var h = OpenProcess(0x1000, false, pid); if (h == IntPtr.Zero) return null;
            try { var b = new StringBuilder(1024); int n = b.Capacity; return QueryFullProcessImageName(h, 0, b, ref n) ? b.ToString() : null; } finally { CloseHandle(h); }
        }

        [DllImport("iphlpapi.dll")] static extern int GetExtendedTcpTable(IntPtr t, ref int size, bool order, int af, int cls, int res);
        [DllImport("kernel32.dll")] static extern IntPtr OpenProcess(int access, bool inherit, int pid);
        [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);
        [DllImport("kernel32.dll")] static extern bool ProcessIdToSessionId(int pid, out int session);
        [DllImport("advapi32.dll")] static extern bool OpenProcessToken(IntPtr h, int access, out IntPtr token);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern bool QueryFullProcessImageName(IntPtr h, int flags, StringBuilder s, ref int n);
    }

    /// <summary>Загрузка с продолжением после обрыва и проверкой контрольной суммы.</summary>
    public class Loader
    {
        static readonly HttpClient http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = true }) { Timeout = Timeout.InfiniteTimeSpan };
        static Loader() { ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12; ServicePointManager.DefaultConnectionLimit = 16; }
        public Action<long, long> Progress = (a, b) => { }; public Action<string> Log = _ => { }; public int Tries = 10, Pause = 2000;

        public static string Hash(string file, bool big)
        {
            using (var h = big ? (HashAlgorithm)SHA512.Create() : SHA256.Create()) using (var f = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20))
                return BitConverter.ToString(h.ComputeHash(f)).Replace("-", "").ToLowerInvariant();
        }
        static bool Good(string file, string hash) => File.Exists(file) && (hash == null ? new FileInfo(file).Length > 0 : Hash(file, hash.Length > 64) == hash.ToLowerInvariant());

        public static async Task<string> Text(string url, CancellationToken stop) { using (var c = CancellationTokenSource.CreateLinkedTokenSource(stop)) { c.CancelAfter(30000); using (var r = await http.GetAsync(url, c.Token)) { r.EnsureSuccessStatusCode(); return Encoding.UTF8.GetString(await r.Content.ReadAsByteArrayAsync()); } } }

        public async Task Get(string url, string dest, string hash, CancellationToken stop)
        {
            if (hash != null && Good(dest, hash)) return;
            Directory.CreateDirectory(Path.GetDirectoryName(dest)); var part = dest + ".part"; string why = null;
            for (int i = 1; i <= Tries; i++)
            {
                stop.ThrowIfCancellationRequested();
                try
                {
                    long have = File.Exists(part) ? new FileInfo(part).Length : 0;
                    using (var idle = CancellationTokenSource.CreateLinkedTokenSource(stop)) using (var q = new HttpRequestMessage(HttpMethod.Get, url))
                    {
                        if (have > 0) q.Headers.Range = new RangeHeaderValue(have, null);
                        idle.CancelAfter(60000);
                        using (var r = await http.SendAsync(q, HttpCompletionOption.ResponseHeadersRead, idle.Token))
                        {
                            if (r.RequestMessage.RequestUri.Scheme != Uri.UriSchemeHttps && !r.RequestMessage.RequestUri.IsLoopback) throw new UserError("Сервер переадресовал загрузку на незащищённый адрес.");
                            if ((int)r.StatusCode == 416) { File.Delete(part); throw new IOException("начинаю файл заново"); }
                            r.EnsureSuccessStatusCode(); if (r.StatusCode != HttpStatusCode.PartialContent) have = 0;
                            long all = have + (r.Content.Headers.ContentLength ?? 0), total = r.Content.Headers.ContentLength == null ? 0 : all; var buf = new byte[1 << 17];
                            if (total > 0 && Free(part) < total - have + (200L << 20)) throw new UserError("На диске не хватает места для загрузки " + Path.GetFileName(dest) + ".");
                            using (var s = await r.Content.ReadAsStreamAsync()) using (idle.Token.Register(s.Dispose)) using (var f = new FileStream(part, have > 0 ? FileMode.Append : FileMode.Create, FileAccess.Write))
                                for (int n; (n = await s.ReadAsync(buf, 0, buf.Length)) > 0;) { await f.WriteAsync(buf, 0, n); have += n; Progress(have, total); idle.CancelAfter(60000); }
                            if (total > 0 && have < total) throw new IOException("соединение прервалось");
                        }
                    }
                    if (!Good(part, hash)) { File.Delete(part); throw new IOException("не совпала контрольная сумма"); }
                    File.Delete(dest); File.Move(part, dest); return;
                }
                catch (Exception e) when (!(e is UserError) && !stop.IsCancellationRequested) { why = (e.InnerException ?? e).Message; Log($"Загрузка {Path.GetFileName(dest)}: {why}. Попытка {i} из {Tries}"); }
                catch (Exception) when (stop.IsCancellationRequested) { throw new OperationCanceledException(); }
                await Task.Delay(Math.Min(15000, Pause * i), stop);
            }
            throw new UserError($"Не удалось скачать {Path.GetFileName(dest)}: {why}. Проверьте интернет и повторите, загрузка продолжится с того же места.");
        }
        static long Free(string path) { try { return new DriveInfo(Path.GetPathRoot(path)).AvailableFreeSpace; } catch (Exception) { return long.MaxValue; } }
    }
}

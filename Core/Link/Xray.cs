using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace McpLink
{
    /// <summary>Своя копия Xray без прав администратора и без изменения сети ПК. Весь трафик, кроме MCP, идёт как раньше.</summary>
    public class Xray : IDisposable
    {
        public const string Version = "26.12.22"; const string Hash = "911102b2e68f91e38c44a54081657c25c586a1f4119a809b68e24c2e382a369d";
        public static string Dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MCP-Link", "xray-" + Version); // общая для всех программ с этой связью
        public static string Exe => Path.Combine(Dir, "xray.exe"); static readonly SemaphoreSlim One = new SemaphoreSlim(1, 1);

        public static async Task Ensure(Loader l, CancellationToken stop)
        {
            await One.WaitAsync(stop);
            try
            {
                if (File.Exists(Exe)) return; Directory.CreateDirectory(Dir); var z = Path.Combine(Dir, "xray.zip");
                await l.Get($"https://github.com/XTLS/Xray-core/releases/download/v{Version}/Xray-windows-64.zip", z, Hash, stop);
                using (var a = ZipFile.OpenRead(z)) a.GetEntry("xray.exe").ExtractToFile(Exe + ".tmp", true); File.Move(Exe + ".tmp", Exe); File.Delete(z);
            }
            finally { One.Release(); }
        }

        // ---------- Настройки ----------

        /// <summary>Ссылка vless:// из панели 3x-ui в исходящее подключение.</summary>
        public static JObject Outbound(string link, string reverse = null)
        {
            Uri u; try { u = new Uri((link ?? "").Trim()); } catch (UriFormatException) { u = null; }
            if (u == null || u.Scheme != "vless" || u.Port < 1 || u.UserInfo == "" || u.Host == "") throw new UserError("Нужна одна ссылка, которая начинается с vless://. Скопируйте её у клиента в панели 3x-ui.");
            var q = u.Query.TrimStart('?').Split('&').Where(x => x.Contains("=")).GroupBy(x => x.Substring(0, x.IndexOf('='))).ToDictionary(g => g.Key, g => Uri.UnescapeDataString(g.First().Substring(g.Key.Length + 1).Replace("+", "%20")), StringComparer.OrdinalIgnoreCase);
            string Q(string k, string d = "") => q.TryGetValue(k, out var v) && v != "" ? v : d;
            var set = new JObject { ["address"] = u.Host.Trim('[', ']'), ["port"] = u.Port, ["id"] = Uri.UnescapeDataString(u.UserInfo), ["encryption"] = Q("encryption", "none") }; if (Q("flow") != "") set["flow"] = Q("flow"); if (reverse != null) set["reverse"] = new JObject { ["tag"] = reverse };
            string net = Q("type", "tcp"), sec = Q("security", "none"); var st = new JObject { ["security"] = sec };
            JObject Obj(params (string K, string V)[] p) { var j = new JObject(); foreach (var (k, v) in p) if (v != "") j[k] = v; return j; }
            switch (net)
            {
                case "tcp": case "raw": st["network"] = "raw"; if (Q("headerType", "none") != "none") throw new UserError("Маскировка HTTP у TCP не поддерживается."); break;
                case "ws": st["network"] = "ws"; st["wsSettings"] = Obj(("path", Q("path", "/")), ("host", Q("host"))); break;
                case "httpupgrade": st["network"] = "httpupgrade"; st["httpupgradeSettings"] = Obj(("path", Q("path", "/")), ("host", Q("host"))); break;
                case "grpc": st["network"] = "grpc"; var g = Obj(("serviceName", Q("serviceName")), ("authority", Q("authority"))); g["multiMode"] = Q("mode") == "multi"; st["grpcSettings"] = g; break;
                case "xhttp": case "splithttp": st["network"] = "xhttp"; var x = Obj(("path", Q("path", "/")), ("host", Q("host")), ("mode", Q("mode"))); if (Q("extra") != "") try { x["extra"] = JObject.Parse(Q("extra")); } catch (Newtonsoft.Json.JsonException) { throw new UserError("В ссылке неверное поле extra."); } st["xhttpSettings"] = x; break;
                default: throw new UserError($"Способ передачи «{net}» не поддерживается. Подойдут TCP, WebSocket, gRPC и XHTTP.");
            }
            if (sec == "reality") { if (Q("pbk") == "" || Q("sni") == "") throw new UserError("В ссылке нет ключа Reality."); var r = Obj(("serverName", Q("sni")), ("fingerprint", Q("fp", "chrome")), ("password", Q("pbk")), ("spiderX", Q("spx")), ("mldsa65Verify", Q("pqv"))); r["shortId"] = Q("sid"); st["realitySettings"] = r; }
            else if (sec == "tls") { if (Q("allowInsecure") == "1" || Q("insecure") == "1") throw new UserError("Ссылка отключает проверку сертификата. Исправьте настройки TLS на сервере."); var t = Obj(("serverName", Q("sni", Q("host", u.Host.Trim('[', ']')))), ("fingerprint", Q("fp", "chrome"))); if (Q("alpn") != "") t["alpn"] = new JArray(Q("alpn").Split(',')); st["tlsSettings"] = t; }
            else if (sec != "none") throw new UserError($"Защита «{sec}» не поддерживается.");
            else if (Q("encryption", "none") == "none" && !(IPAddress.TryParse(u.Host, out var ip) && !Net.Public(ip))) throw new UserError("Подключение без TLS и Reality не защищено. Выберите в панели другое.");
            return new JObject { ["protocol"] = "vless", ["tag"] = "vpn", ["settings"] = set, ["streamSettings"] = st };
        }

        static JObject Blocked => new JObject { ["protocol"] = "freedom", ["tag"] = "none", ["settings"] = new JObject { ["firewall"] = new JArray(new JObject { ["action"] = "block" }) } };

        /// <summary>Удалённый ПК: всё, что пришло из туннеля, попадает только в один локальный порт MCP-хоста.</summary>
        public static JObject HostConfig(string link, int port) => new JObject
        {
            ["log"] = new JObject { ["loglevel"] = "warning" },
            ["outbounds"] = new JArray(Blocked, new JObject { ["protocol"] = "freedom", ["tag"] = "local", ["settings"] = new JObject { ["redirect"] = "127.0.0.1:" + port, ["firewall"] = new JArray(new JObject { ["action"] = "allow", ["network"] = "tcp", ["ip"] = new JArray("127.0.0.1"), ["port"] = port.ToString() }, new JObject { ["action"] = "block" }) } }, Outbound(link, "mcp-in")),
            ["routing"] = new JObject { ["rules"] = new JArray(new JObject { ["inboundTag"] = new JArray("mcp-in"), ["outboundTag"] = "local" }) }
        };

        /// <summary>Основной ПК: один локальный порт, который сервер направляет на удалённый ПК.</summary>
        public static JObject MainConfig(string link, int port) => new JObject
        {
            ["log"] = new JObject { ["loglevel"] = "warning" },
            ["inbounds"] = new JArray(new JObject { ["listen"] = "127.0.0.1", ["port"] = port, ["protocol"] = "tunnel", ["tag"] = "app", ["settings"] = new JObject { ["rewriteAddress"] = "127.0.0.1", ["rewritePort"] = RemoteHub.FirstPort, ["allowedNetwork"] = "tcp" } }),
            ["outbounds"] = new JArray(Blocked, Outbound(link)),
            ["routing"] = new JObject { ["rules"] = new JArray(new JObject { ["inboundTag"] = new JArray("app"), ["outboundTag"] = "vpn" }) }
        };

        public static int FreePort() { var l = new TcpListener(IPAddress.Loopback, 0); l.Server.Own(); l.Start(); int p = ((IPEndPoint)l.LocalEndpoint).Port; l.Stop(); return p; }

        // ---------- Процесс ----------

        readonly string config; readonly Action<string> log; readonly Job job = new Job(); readonly CancellationTokenSource stop = new CancellationTokenSource(); Process p;
        public string Problem; public bool Running { get { try { return p != null && !p.HasExited; } catch (InvalidOperationException) { return false; } } }
        /// <summary>Настройки передаются через stdin: ссылка VLESS не попадает на диск и в список процессов.</summary>
        public Xray(JObject config, Action<string> log) { this.config = config.ToString(Newtonsoft.Json.Formatting.None); this.log = log; Task.Run(Loop); }

        async Task Loop()
        {
            for (int fails = 0; !stop.IsCancellationRequested;)
            {
                var t = Stopwatch.StartNew();
                try
                {
                    var i = new ProcessStartInfo(Exe, "run -config stdin:") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = Dir, StandardOutputEncoding = Encoding.UTF8 };
                    using (p = Process.Start(i))
                    {
                        job.Add(p); var b = new UTF8Encoding(false).GetBytes(config); await p.StandardInput.BaseStream.WriteAsync(b, 0, b.Length); p.StandardInput.Close(); if (stop.IsCancellationRequested) { p.Kill(); return; }
                        var err = p.StandardError.ReadToEndAsync(); while (await p.StandardOutput.ReadLineAsync() is string l) { if (Regex.IsMatch(l, "Failed|failed to|\\[Error\\]") && !l.Contains("deprecated")) { Problem = Regex.Replace(l, @"^\S+ \S+ ", ""); log("Xray: " + Hide(Problem)); } }
                        await err; p.WaitForExit();
                    }
                }
                catch (Exception e) when (e is System.ComponentModel.Win32Exception || e is IOException || e is InvalidOperationException) { Problem = e.Message; if (!stop.IsCancellationRequested) log("Xray не запустился: " + e.Message); }
                if (stop.IsCancellationRequested) return; fails = t.Elapsed.TotalSeconds > 60 ? 0 : fails + 1; try { await Task.Delay(Math.Min(30000, 1000 << Math.Min(fails, 5)), stop.Token); } catch (OperationCanceledException) { return; }
            }
        }
        static string Hide(string s) => Regex.Replace(s, "[0-9a-f]{8}-[0-9a-f-]{27}", "…");
        public void Dispose() { stop.Cancel(); job.Dispose(); }
    }

    /// <summary>Дочерние процессы завершаются вместе с программой, даже если она упала.</summary>
    public class Job : IDisposable
    {
        IntPtr j;
        public Job()
        {
            j = CreateJobObject(IntPtr.Zero, null); int n = Marshal.SizeOf(typeof(Ext)); var p = Marshal.AllocHGlobal(n);
            try { var x = new Ext(); x.Basic.Flags = 0x2000; Marshal.StructureToPtr(x, p, false); SetInformationJobObject(j, 9, p, n); } finally { Marshal.FreeHGlobal(p); }
        }
        public void Add(Process p) => AssignProcessToJobObject(j, p.Handle);
        public void Dispose() { if (j != IntPtr.Zero) CloseHandle(j); j = IntPtr.Zero; }
        [StructLayout(LayoutKind.Sequential)] struct Basic { public long A, B; public uint Flags; public UIntPtr Min, Max; public uint Active; public UIntPtr Aff; public uint Pri, Sched; }
        [StructLayout(LayoutKind.Sequential)] struct Ext { public Basic Basic; public ulong I1, I2, I3, I4, I5, I6; public UIntPtr M1, M2, M3, M4; }
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern IntPtr CreateJobObject(IntPtr a, string n);
        [DllImport("kernel32.dll")] static extern bool SetInformationJobObject(IntPtr j, int c, IntPtr p, int n);
        [DllImport("kernel32.dll")] static extern bool AssignProcessToJobObject(IntPtr j, IntPtr p);
        [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);
    }
}

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace ClaudeTransfer.Core
{
    /// <summary>Понятная человеку ошибка облака.</summary>
    public class CloudException : Exception { public CloudException(string m, Exception inner = null) : base(m, inner) { } }
    /// <summary>Доступ отозван или истёк: нужно войти снова.</summary>
    public class CloudAuthException : CloudException { public CloudAuthException(string m) : base(m) { } }

    public class CloudFile
    {
        public string Id, Name;
        public Dictionary<string, string> Props = new Dictionary<string, string>();
        public string Prop(string k) => Props.TryGetValue(k, out var v) ? v : null;
    }

    public interface ICloud
    {
        /// <summary>Файлы хаба, сначала созданные раньше.</summary>
        List<CloudFile> List(CancellationToken ct);
        /// <summary>Создаёт файл или заменяет существующий (id задан).</summary>
        void Upload(string id, string name, IDictionary<string, string> props, string file, CancellationToken ct, string parent = null, string mime = "application/octet-stream");
        /// <summary>Все файлы и папки открытой копии, на любой глубине.</summary>
        List<CloudFile> Tree(string place, CancellationToken ct);
        /// <summary>Создаёт папку в хабе или внутри parent.</summary>
        string MakeFolder(string parent, string name, IDictionary<string, string> props, CancellationToken ct);
        void Download(string id, string file, CancellationToken ct);
        void Trash(string id, CancellationToken ct);
    }

    /// <summary>
    /// Google Диск через REST API. Право drive.file: программа видит только файлы, которые создала сама.
    /// Методы блокирующие, вызывать из фонового потока.
    /// </summary>
    public sealed class GoogleDrive : ICloud, IDisposable
    {
        public const string FolderName = "AI Transfer", Scope = "https://www.googleapis.com/auth/drive.file";

        /// <summary>Адреса сервиса. Меняются только в тестах.</summary>
        public class Urls { public string Auth = "https://accounts.google.com/o/oauth2/v2/auth", Token = "https://oauth2.googleapis.com/token", Revoke = "https://oauth2.googleapis.com/revoke", Api = "https://www.googleapis.com"; }

        /// <summary>Другой адрес сервиса задаётся только вместе с проверочным профилем (--home).</summary>
        public static string TestSite;
        static Urls Site() => TestSite == null ? new Urls() : new Urls { Auth = TestSite + "/auth", Token = TestSite + "/token", Revoke = TestSite + "/revoke", Api = TestSite };
        readonly Urls urls; readonly string client, secret;
        readonly HttpClient http = new HttpClient { Timeout = TimeSpan.FromMinutes(15) };
        string access, folder; DateTime until;
        public string Refresh { get; private set; }
        public TimeSpan Pause = TimeSpan.FromSeconds(1);

        public GoogleDrive(string client, string secret, string refresh, Urls urls = null) { this.client = client; this.secret = secret; Refresh = refresh; this.urls = urls ?? Site(); }

        /// <summary>Читает файл, который Google Cloud отдаёт для клиента «Приложение для ПК».</summary>
        public static KeyValuePair<string, string> ReadClient(string file)
        {
            JObject j;
            try { j = Js.Load(file); } catch (Exception e) when (e is JsonException || e is InvalidDataException) { throw new CloudException("Это не файл клиента Google. Нужен JSON, скачанный в Google Cloud."); }
            if (j["web"] != null) throw new CloudException("Это клиент для сайта. Создайте в Google Cloud клиент типа «Приложение для ПК» (Desktop app).");
            string id = j["installed"].Str("client_id"), sec = j["installed"].Str("client_secret");
            if (id == null || sec == null) throw new CloudException("Это не файл клиента Google. Нужен JSON, скачанный в Google Cloud.");
            return new KeyValuePair<string, string>(id, sec);
        }

        // ---------- вход ----------

        static string Url64(byte[] b) => Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        static string Random() { var b = new byte[32]; using (var r = RandomNumberGenerator.Create()) r.GetBytes(b); return Url64(b); }

        /// <summary>Вход в браузере: ответ приходит на 127.0.0.1, код защищён PKCE.</summary>
        public void Login(Action<string> browser, CancellationToken ct)
        {
            string verifier = Random(), state = Random(), challenge, code, back;
            using (var h = SHA256.Create()) challenge = Url64(h.ComputeHash(Encoding.ASCII.GetBytes(verifier)));
            var listener = new TcpListener(IPAddress.Loopback, 0);
            using (var limit = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                limit.CancelAfter(TimeSpan.FromMinutes(5));
                listener.Start();
                try
                {
                    back = "http://127.0.0.1:" + ((IPEndPoint)listener.LocalEndpoint).Port;
                    using (limit.Token.Register(listener.Stop))
                    {
                        browser(urls.Auth + "?" + Form(new Dictionary<string, string> { ["client_id"] = client, ["redirect_uri"] = back, ["response_type"] = "code", ["scope"] = Scope, ["state"] = state,
                            ["code_challenge"] = challenge, ["code_challenge_method"] = "S256", ["access_type"] = "offline", ["prompt"] = "consent" }));
                        try { code = WaitCode(listener, state); }
                        catch (Exception e) when (limit.IsCancellationRequested && (e is SocketException || e is ObjectDisposedException || e is InvalidOperationException))
                        { ct.ThrowIfCancellationRequested(); throw new CloudException("Вход не завершён за 5 минут. Попробуйте ещё раз."); }
                    }
                }
                finally { listener.Stop(); }
            }
            var j = Token(new Dictionary<string, string> { ["grant_type"] = "authorization_code", ["code"] = code, ["redirect_uri"] = back, ["code_verifier"] = verifier }, ct);
            if (j.Str("scope") is string got && !got.Split(' ').Contains(Scope)) throw new CloudException("Доступ к Диску не выдан. Повторите вход и отметьте разрешение.");
            Refresh = j.Str("refresh_token") ?? throw new CloudException("Google не выдал постоянный доступ. Повторите вход.");
        }

        static string WaitCode(TcpListener listener, string state)
        {
            while (true)
                using (var c = listener.AcceptTcpClient())
                {
                    try
                    {
                        c.ReceiveTimeout = c.SendTimeout = 5000;
                        var s = c.GetStream();
                        var line = new StringBuilder(); int b;
                        while (line.Length < 8192 && (b = s.ReadByte()) >= 0 && b != '\n') line.Append((char)b);
                        var target = line.ToString().Split(' ').ElementAtOrDefault(1) ?? "";
                        // Остаток запроса дочитываем, иначе Windows оборвёт соединение раньше ответа
                        for (int run = 1; run < 2 && (b = s.ReadByte()) >= 0;) if (b == '\n') run++; else if (b != '\r') run = 0;
                        var q = target.IndexOf('?') < 0 ? new Dictionary<string, string>() : target.Substring(target.IndexOf('?') + 1).Split('&').Select(x => x.Split(new[] { '=' }, 2)).Where(x => x.Length == 2)
                            .GroupBy(x => x[0]).ToDictionary(g => g.Key, g => Uri.UnescapeDataString(g.First()[1].Replace('+', ' ')));
                        bool ours = q.TryGetValue("state", out var st) && st == state; // чужой запрос не принимаем
                        q.TryGetValue("code", out var code); q.TryGetValue("error", out var error);
                        var text = !ours ? "Страница не найдена." : code != null ? "Готово. Вернитесь в AI Transfer, эту вкладку можно закрыть." : "Доступ не выдан. Вернитесь в AI Transfer.";
                        var body = Encoding.UTF8.GetBytes("<!doctype html><meta charset=utf-8><title>AI Transfer</title><body style=\"font:18px Segoe UI,sans-serif;background:#f3f4f5;color:#22262a;display:grid;place-items:center;height:90vh\"><p>" + text);
                        var head = Encoding.ASCII.GetBytes("HTTP/1.1 " + (ours ? "200 OK" : "404 Not Found") + "\r\nContent-Type: text/html; charset=utf-8\r\nContent-Length: " + body.Length + "\r\nConnection: close\r\n\r\n");
                        s.Write(head, 0, head.Length); s.Write(body, 0, body.Length); s.Flush();
                        if (!ours) continue;
                        if (code != null) return code;
                        throw new CloudException(error == "access_denied" || error == null ? "Доступ к Диску не выдан." : "Google отклонил вход: " + error);
                    }
                    catch (IOException) { } // браузер мог открыть лишнее соединение
                }
        }

        static string Form(Dictionary<string, string> p) => string.Join("&", p.Select(x => x.Key + "=" + Uri.EscapeDataString(x.Value)));

        JObject Token(Dictionary<string, string> p, CancellationToken ct)
        {
            p["client_id"] = client; p["client_secret"] = secret;
            using (var r = Send(() => new HttpRequestMessage(HttpMethod.Post, urls.Token) { Content = new StringContent(Form(p), Encoding.ASCII, "application/x-www-form-urlencoded") }, ct, false))
            {
                var j = Json(r);
                access = j.Str("access_token") ?? throw new CloudException("Google не выдал доступ.");
                until = DateTime.UtcNow.AddSeconds(Math.Max(60, j.Num("expires_in")) - 60);
                return j;
            }
        }

        /// <summary>Отзывает доступ программы. Ошибка не важна: на этом ПК доступ всё равно забывается.</summary>
        public void Revoke()
        {
            try { using (var t = new CancellationTokenSource(10000)) using (http.PostAsync(urls.Revoke, new StringContent(Form(new Dictionary<string, string> { ["token"] = Refresh }), Encoding.ASCII, "application/x-www-form-urlencoded"), t.Token).GetAwaiter().GetResult()) { } }
            catch (Exception e) when (e is HttpRequestException || e is OperationCanceledException) { }
        }

        // ---------- запросы ----------

        static JObject Json(HttpResponseMessage r) => Js.Parse(r.Content.ReadAsStringAsync().GetAwaiter().GetResult()) as JObject ?? new JObject();

        HttpResponseMessage Send(Func<HttpRequestMessage> make, CancellationToken ct, bool auth = true, HttpCompletionOption option = HttpCompletionOption.ResponseContentRead)
        {
            bool renewed = false;
            for (int n = 0; ; n++)
            {
                ct.ThrowIfCancellationRequested();
                if (auth && (access == null || DateTime.UtcNow > until))
                {
                    if (Refresh == null) throw new CloudAuthException("Нужно войти в Google.");
                    Token(new Dictionary<string, string> { ["grant_type"] = "refresh_token", ["refresh_token"] = Refresh }, ct);
                }
                string error; Exception inner = null;
                try
                {
                    using (var q = make())
                    {
                        if (auth) q.Headers.Authorization = new AuthenticationHeaderValue("Bearer", access);
                        var r = http.SendAsync(q, option, ct).GetAwaiter().GetResult();
                        if (r.IsSuccessStatusCode) return r;
                        using (r)
                        {
                            int code = (int)r.StatusCode; var text = r.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                            if (!auth && (text.Contains("invalid_grant") || text.Contains("invalid_client") || text.Contains("unauthorized_client")))
                                throw new CloudAuthException(text.Contains("invalid_grant") ? "Вход в Google истёк или отозван. Подключите Диск снова." : "Google не принял файл клиента. Подключите Диск снова.");
                            if (auth && code == 401 && !renewed) { access = null; renewed = true; continue; }
                            if (text.Contains("storageQuotaExceeded")) throw new CloudException("На Google Диске закончилось место.");
                            if (text.Contains("accessNotConfigured") || text.Contains("SERVICE_DISABLED")) throw new CloudException("В проекте Google Cloud не включён Google Drive API. Включите его и повторите через пару минут.");
                            if (code != 429 && code < 500 && !(code == 403 && text.Contains("ateLimitExceeded"))) throw new CloudException("Google Диск ответил ошибкой " + code + ".");
                            error = "Google Диск временно недоступен (" + code + ").";
                        }
                    }
                }
                catch (HttpRequestException e) { error = "Нет связи с Google Диском."; inner = e; }
                catch (OperationCanceledException e) when (!ct.IsCancellationRequested) { error = "Google Диск не отвечает."; inner = e; }
                if (n >= 3) throw new CloudException(error, inner);
                ct.WaitHandle.WaitOne(TimeSpan.FromTicks(Pause.Ticks << n));
            }
        }

        static HttpContent Body(JObject j) => new StringContent(j.ToString(Formatting.None), Encoding.UTF8, "application/json");

        public string Email(CancellationToken ct)
        {
            using (var r = Send(() => new HttpRequestMessage(HttpMethod.Get, urls.Api + "/drive/v3/about?fields=user(emailAddress)"), ct)) return Json(r)["user"].Str("emailAddress");
        }

        List<JObject> Query(string q, CancellationToken ct)
        {
            var res = new List<JObject>(); string page = null;
            do
            {
                var u = urls.Api + "/drive/v3/files?spaces=drive&pageSize=1000&orderBy=createdTime&fields=" + Uri.EscapeDataString("nextPageToken,files(id,name,appProperties)") + "&q=" + Uri.EscapeDataString(q) + (page == null ? "" : "&pageToken=" + Uri.EscapeDataString(page));
                using (var r = Send(() => new HttpRequestMessage(HttpMethod.Get, u), ct))
                {
                    var j = Json(r);
                    if (j["files"] is JArray a) res.AddRange(a.OfType<JObject>());
                    page = j.Str("nextPageToken");
                }
            } while (page != null);
            return res;
        }

        string Folder(CancellationToken ct)
        {
            if (folder != null) return folder;
            folder = Query("trashed=false and mimeType='application/vnd.google-apps.folder' and appProperties has { key='aitransfer' and value='hub' }", ct).FirstOrDefault().Str("id");
            if (folder != null) return folder;
            using (var r = Send(() => new HttpRequestMessage(HttpMethod.Post, urls.Api + "/drive/v3/files?fields=id") { Content = Body(new JObject { ["name"] = FolderName, ["mimeType"] = "application/vnd.google-apps.folder", ["appProperties"] = new JObject { ["aitransfer"] = "hub" } }) }, ct))
                return folder = Json(r).Str("id");
        }

        public List<CloudFile> List(CancellationToken ct)
        {
            folder = null; // папку могли удалить на другом устройстве
            return Files(Query("trashed=false and '" + Folder(ct) + "' in parents", ct));
        }
        static List<CloudFile> Files(List<JObject> l) => l.Select(j => new CloudFile { Id = j.Str("id"), Name = j.Str("name"),
                Props = (j["appProperties"] as JObject)?.Properties().ToDictionary(p => p.Name, p => (string)p.Value) ?? new Dictionary<string, string>() }).ToList();

        public List<CloudFile> Tree(string place, CancellationToken ct) => Files(Query("trashed=false and appProperties has { key='open' and value='" + place + "' }", ct));

        public string MakeFolder(string parent, string name, IDictionary<string, string> props, CancellationToken ct)
        {
            var meta = new JObject { ["name"] = name, ["mimeType"] = "application/vnd.google-apps.folder", ["parents"] = new JArray(parent ?? Folder(ct)), ["appProperties"] = JObject.FromObject(props) };
            using (var r = Send(() => new HttpRequestMessage(HttpMethod.Post, urls.Api + "/drive/v3/files?fields=id") { Content = Body(meta) }, ct)) return Json(r).Str("id");
        }

        public void Upload(string id, string name, IDictionary<string, string> props, string file, CancellationToken ct, string parent = null, string mime = "application/octet-stream")
        {
            var meta = new JObject { ["name"] = name, ["appProperties"] = JObject.FromObject(props) };
            if (id == null) meta["parents"] = new JArray(parent ?? Folder(ct));
            long size = new FileInfo(file).Length;
            if (id == null && size == 0) // пустому файлу хватает описания
            {
                meta["mimeType"] = mime;
                using (Send(() => new HttpRequestMessage(HttpMethod.Post, urls.Api + "/drive/v3/files?fields=id") { Content = Body(meta) }, ct)) return;
            }
            Uri at;
            using (var r = Send(() =>
            {
                var q = new HttpRequestMessage(id == null ? HttpMethod.Post : new HttpMethod("PATCH"), urls.Api + "/upload/drive/v3/files" + (id == null ? "" : "/" + id) + "?uploadType=resumable&fields=id") { Content = Body(meta) };
                q.Headers.Add("X-Upload-Content-Type", mime); q.Headers.Add("X-Upload-Content-Length", size.ToString());
                return q;
            }, ct)) at = r.Headers.Location ?? throw new CloudException("Google Диск не принял файл.");
            using (Send(() => new HttpRequestMessage(HttpMethod.Put, at) { Content = new StreamContent(File.OpenRead(file), 1 << 17) { Headers = { ContentType = new MediaTypeHeaderValue(mime) } } }, ct)) { }
        }

        public void Download(string id, string file, CancellationToken ct)
        {
            using (var r = Send(() => new HttpRequestMessage(HttpMethod.Get, urls.Api + "/drive/v3/files/" + id + "?alt=media"), ct, true, HttpCompletionOption.ResponseHeadersRead))
            using (var stall = CancellationTokenSource.CreateLinkedTokenSource(ct))
            using (stall.Token.Register(r.Dispose))
                try
                {
                    using (var s = r.Content.ReadAsStreamAsync().GetAwaiter().GetResult())
                    using (var o = File.Create(file))
                    {
                        var buf = new byte[1 << 17]; int k;
                        while (true) { stall.CancelAfter(60000); if ((k = s.Read(buf, 0, buf.Length)) <= 0) break; o.Write(buf, 0, k); }
                    }
                }
                catch (Exception e) when (e is IOException || e is ObjectDisposedException || e is HttpRequestException || e is WebException) { ct.ThrowIfCancellationRequested(); throw new CloudException("Связь с Google Диском прервалась.", e); }
        }

        public void Trash(string id, CancellationToken ct)
        {
            using (Send(() => new HttpRequestMessage(new HttpMethod("PATCH"), urls.Api + "/drive/v3/files/" + id + "?fields=id") { Content = Body(new JObject { ["trashed"] = true }) }, ct)) { }
        }

        public void Dispose() => http.Dispose();
    }
}

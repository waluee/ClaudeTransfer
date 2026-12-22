using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;

namespace ClaudeTransfer.Core
{
    /// <summary>
    /// Открытая копия папки сессии на Диске: обычные файлы без шифрования, чтобы их можно было смотреть в браузере и на телефоне.
    /// Только для просмотра: обмен между ПК идёт через зашифрованный архив, правки на Диске назад не попадают.
    /// Включена, пока на Диске есть корневая папка с пометкой open, поэтому другие ПК узнают о ней сами.
    /// </summary>
    public partial class CloudSync
    {
        /// <summary>Каждый файл — отдельный запрос к Диску, поэтому предел меньше, чем у архива.</summary>
        public const int MaxOpen = 1000;
        /// <summary>Сессия и папка её открытой копии на Диске.</summary>
        public Dictionary<string, string> Open = new Dictionary<string, string>();
        /// <summary>Что человек включил или выключил на этом ПК с прошлого обмена.</summary>
        public Dictionary<string, bool> OpenAsk = new Dictionary<string, bool>();

        static readonly HashSet<string> SecretNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "credentials.json", "credentials", "token.json", "service-account.json", ".npmrc", ".pypirc", ".netrc", "_netrc", ".git-credentials", ".htpasswd" };
        static readonly HashSet<string> SecretExt = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".pem", ".key", ".pfx", ".p12", ".ppk", ".jks", ".keystore", ".kdbx" };
        /// <summary>Похоже на пароли или ключи: без шифрования не выкладываем.</summary>
        public static bool Secret(string rel)
        {
            var parts = rel.Split('\\', '/'); var n = parts.Last(); bool Is(string s) => n.StartsWith(s, StringComparison.OrdinalIgnoreCase);
            return SecretNames.Contains(n) || SecretExt.Contains(Path.GetExtension(n)) || Is(".env") || n.EndsWith(".env", StringComparison.OrdinalIgnoreCase) || Is("id_rsa") || Is("id_ed25519") || Is("id_ecdsa") || Is("client_secret") || Is("secrets.")
                || parts.Take(parts.Length - 1).Any(p => p.Equals(".ssh", StringComparison.OrdinalIgnoreCase) || p.Equals(".aws", StringComparison.OrdinalIgnoreCase));
        }

        void Show(string root, string place, HashSet<string> keys, List<CloudFile> roots, IEnumerable<string> files)
        {
            var asked = OpenAsk.Where(x => keys.Contains(x.Key)).ToList(); bool on = asked.Count > 0 ? asked.Last().Value : roots.Count > 0;
            if (!on) { foreach (var r in roots) cloud.Trash(r.Id, ct); Known(null); return; }
            var want = files.Where(f => !Secret(f)).ToList();
            if (want.Count > MaxOpen) throw new InvalidDataException("для просмотра на Диске файлов слишком много: " + want.Count + ", предел " + MaxOpen);

            var top = roots.FirstOrDefault()?.Id ?? cloud.MakeFolder(null, Path.GetFileName(root), new Dictionary<string, string> { ["open"] = place, ["root"] = "1" }, ct);
            Known(top); // дальше обрыв связи не страшен: в следующий раз продолжим с того же места
            foreach (var r in roots.Skip(1)) cloud.Trash(r.Id, ct);

            var there = new Dictionary<string, CloudFile>(); var dirs = new Dictionary<string, string> { [""] = top }; var extra = new List<string>();
            foreach (var f in cloud.Tree(place, ct).Where(f => f.Prop("root") == null && f.Prop("top") != null))
                if (f.Prop("top") != Mark(top)) continue; // осталось от другой копии, её корень уже в корзине
                else if (there.ContainsKey(f.Prop("p"))) extra.Add(f.Id); else there[f.Prop("p")] = f;
            var used = new HashSet<string>();

            string Dir(string rel)
            {
                if (dirs.TryGetValue(rel, out var id)) return id;
                var up = Dir(Path.GetDirectoryName(rel)); var p = "d" + Mark(rel.ToLowerInvariant()); used.Add(p);
                return dirs[rel] = there.TryGetValue(p, out var d) ? d.Id : cloud.MakeFolder(up, Path.GetFileName(rel), Tag(p, null), ct);
            }
            Dictionary<string, string> Tag(string p, string h) { var t = new Dictionary<string, string> { ["open"] = place, ["top"] = Mark(top), ["p"] = p }; if (h != null) t["h"] = h; return t; }

            int n = 0;
            foreach (var rel in want)
            {
                ct.ThrowIfCancellationRequested();
                progress?.Report(new Progress { Text = "Копия для просмотра: " + rel, Fraction = (double)n++ / want.Count });
                var p = "f" + Mark(rel.ToLowerInvariant()); used.Add(p); var parent = Dir(Path.GetDirectoryName(rel));
                there.TryGetValue(p, out var old);
                var src = Path.Combine(root, rel); if (!Fs.FileExists(src)) continue; // удалили только что, разберёмся в следующий раз
                if (old != null && old.Prop("h") == HashFile(src)) continue;
                // Копия нужна, чтобы пометка точно соответствовала отправленному, даже если файл прямо сейчас пишут
                var copy = Path.Combine(tmp, "open.bin"); using (var s = Fs.OpenShared(src)) using (var o = File.Create(copy)) s.CopyTo(o, 1 << 17);
                if (old != null && new FileInfo(copy).Length == 0) { cloud.Trash(old.Id, ct); old = null; }
                cloud.Upload(old?.Id, Path.GetFileName(rel), Tag(p, HashFile(copy)), copy, ct, parent, Mime(rel, copy)); rep.Shown++;
            }
            foreach (var x in there.Where(x => !used.Contains(x.Key)).Select(x => x.Value).OrderBy(x => x.Prop("p")[0] == 'd' ? 1 : 0)) cloud.Trash(x.Id, ct);
            foreach (var x in extra) cloud.Trash(x, ct);

            void Known(string id) { foreach (var k in keys) { OpenAsk.Remove(k); if (id == null) Open.Remove(k); else Open[k] = id; } }
        }
        /// <summary>Сколько файлов попадёт в открытую копию.</summary>
        public static int Showable(string root) => Fs.DirExists(root) ? Tree(root).Where(f => !Secret(f)).Take(MaxOpen + 1).Count() : 0;
        static string Mark(string s) { using (var h = SHA256.Create()) return BitConverter.ToString(h.ComputeHash(System.Text.Encoding.UTF8.GetBytes(s)), 0, 16).Replace("-", "").ToLowerInvariant(); }

        static readonly Dictionary<string, string> Mimes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [".png"] = "image/png", [".jpg"] = "image/jpeg", [".jpeg"] = "image/jpeg", [".gif"] = "image/gif", [".webp"] = "image/webp", [".bmp"] = "image/bmp", [".svg"] = "image/svg+xml", [".pdf"] = "application/pdf",
            [".html"] = "text/html", [".htm"] = "text/html", [".css"] = "text/css", [".csv"] = "text/csv", [".md"] = "text/markdown", [".json"] = "application/json", [".zip"] = "application/zip",
            [".mp4"] = "video/mp4", [".webm"] = "video/webm", [".mp3"] = "audio/mpeg", [".wav"] = "audio/wav",
            [".docx"] = "application/vnd.openxmlformats-officedocument.wordprocessingml.document", [".xlsx"] = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", [".pptx"] = "application/vnd.openxmlformats-officedocument.presentationml.presentation"
        };
        /// <summary>Тип файла, чтобы Диск показал его, а не предложил скачать. Незнакомое без нулевых байтов считаем текстом.</summary>
        static string Mime(string name, string file)
        {
            if (Mimes.TryGetValue(Path.GetExtension(name), out var m)) return m;
            var b = new byte[8192]; int n; using (var s = File.OpenRead(file)) n = s.Read(b, 0, b.Length);
            return Array.IndexOf(b, (byte)0, 0, n) < 0 ? "text/plain" : "application/octet-stream";
        }
    }
}

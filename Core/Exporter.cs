using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Threading;
using Newtonsoft.Json;

namespace ClaudeTransfer.Core
{
    public static class Exporter
    {
        static readonly HashSet<string> Packed = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { ".zip", ".png", ".jpg", ".jpeg", ".gif", ".webp", ".mp4", ".mp3", ".7z", ".rar", ".gz", ".docx", ".xlsx", ".pptx", ".woff2" };

        public static Report Export(Env env, IList<Item> items, string file, IProgress<Progress> progress = null, CancellationToken ct = default, string key = null)
        {
            // Одним сервером могут пользоваться и Claude, и Codex: его папка нужна в файле один раз
            items = items.Where((x, n) => x.Kind != Kinds.Folder || !items.Take(n).Any(y => y.Kind == Kinds.Folder && y.Id == x.Id)).ToList();
            var rep = new Report();
            var m = new Manifest
            {
                CreatedAt = DateTime.UtcNow.ToString("o"), Home = env.Home, CodexDir = env.CodexDir, FormatVersion = items.Any(i => i.App == Apps.Gpt) ? 2 : 1, ClaudeDir = env.ClaudeDir, DataRoot = env.DataRoot,
                RoamingClaude = env.RoamingClaude, Account = env.Account, Org = env.Org
            };
            if (env.DataRoot != null)
                m.Scopes = new[] { "claude-code-sessions", "local-agent-mode-sessions", "scratch-workspaces" }.SelectMany(s => Fs.SubDirs(Path.Combine(env.DataRoot, s)))
                    .Where(a => Env.IsId(Path.GetFileName(a))).SelectMany(Fs.SubDirs).Where(o => Env.IsId(Path.GetFileName(o)))
                    .Select(o => Path.GetFileName(Path.GetDirectoryName(o)) + "\\" + Path.GetFileName(o)).Distinct().ToList();

            long total = Math.Max(1, items.Sum(i => i.Bytes)), done = 0;
            var part = file + ".part";
            var self = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { Path.GetFullPath(part), Path.GetFullPath(file) };
            try
            {
                using (var fs = new FileStream(Fs.Long(part), FileMode.Create, FileAccess.ReadWrite))
                using (var enc = key == null ? null : new EncryptStream(fs, key))
                {
                using (var zip = new ZipArchive((Stream)enc ?? fs, ZipArchiveMode.Create, true, Encoding.UTF8))
                {
                    for (int n = 0; n < items.Count; n++)
                    {
                        var i = items[n];
                        i.Index = n;
                        m.Items.Add(i);
                        foreach (var f in Scanner.Expand(i))
                        {
                            ct.ThrowIfCancellationRequested();
                            var src = f.Value == "" ? f.Key.Path : Path.Combine(f.Key.Path, f.Value);
                            if (self.Contains(Path.GetFullPath(src))) continue; // архив сохраняют внутрь экспортируемой папки
                            var rel = Path.Combine(f.Key.Rel, f.Value).Replace('\\', '/').Trim('/');
                            FileStream input;
                            try { input = Fs.OpenShared(src); }
                            catch (Exception e) when (Fs.IsIo(e)) { rep.Warnings.Add("Не удалось прочитать: " + src + " — " + e.Message); continue; }
                            using (input)
                            {
                                var entry = zip.CreateEntry("items/" + n + "/" + f.Key.Base + "/" + rel,
                                    Packed.Contains(Path.GetExtension(src)) ? CompressionLevel.NoCompression : CompressionLevel.Fastest);
                                var t = Fs.MTime(src);
                                entry.LastWriteTime = t.Year < 1980 || t.Year > 2107 ? new DateTimeOffset(1980, 1, 1, 0, 0, 0, TimeSpan.Zero) : new DateTimeOffset(t);
                                long left = src.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase) ? CompleteLines(input) : input.Length;
                                using (var o = entry.Open())
                                {
                                    var buf = new byte[1 << 17];
                                    int k;
                                    while (left > 0 && (k = input.Read(buf, 0, (int)Math.Min(buf.Length, left))) > 0)
                                    {
                                        ct.ThrowIfCancellationRequested();
                                        o.Write(buf, 0, k); left -= k; done += k;
                                        progress?.Report(new Progress { Fraction = Math.Min(1, (double)done / total), Text = i.Title });
                                    }
                                }
                                rep.Files++;
                            }
                        }
                        rep.Done++;
                    }
                    using (var w = new StreamWriter(zip.CreateEntry("manifest.json").Open(), new UTF8Encoding(false)))
                        w.Write(JsonConvert.SerializeObject(m, Formatting.Indented, new JsonSerializerSettings { NullValueHandling = NullValueHandling.Ignore }));
                }
                enc?.Complete();
                }
                if (Fs.FileExists(file)) File.Delete(Fs.Long(file));
                File.Move(Fs.Long(part), Fs.Long(file));
            }
            finally { if (Fs.FileExists(part)) File.Delete(Fs.Long(part)); }
            rep.Bytes = new FileInfo(Fs.Long(file)).Length;
            return rep;
        }

        /// <summary>Если сессия сейчас пишется, последнюю недописанную строку не берём.</summary>
        static long CompleteLines(FileStream s)
        {
            long len = s.Length, pos = len;
            var buf = new byte[1 << 16];
            while (pos > 0)
            {
                int want = (int)Math.Min(buf.Length, pos), n = 0, k;
                s.Position = pos - want;
                while (n < want && (k = s.Read(buf, n, want - n)) > 0) n += k;
                for (int x = n - 1; x >= 0; x--) if (buf[x] == '\n') { var r = pos - want + x + 1; s.Position = 0; return r; }
                pos -= want;
            }
            s.Position = 0;
            return len;
        }
    }
}

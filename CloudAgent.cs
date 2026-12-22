using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;
using ClaudeTransfer.Core;

namespace ClaudeTransfer
{
    /// <summary>
    /// Решает, когда синхронизировать: по расписанию, после ответа агента, при запуске и когда закрыли программу, которая мешала принять изменения.
    /// Живёт в потоке окна, сама синхронизация идёт в фоне.
    /// </summary>
    sealed class CloudAgent : IDisposable
    {
        readonly string home; readonly Func<string, bool> running;
        readonly DispatcherTimer timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(3) };
        readonly List<FileSystemWatcher> watchers = new List<FileSystemWatcher>();
        readonly ConcurrentDictionary<string, DateTime> written = new ConcurrentDictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
        readonly HashSet<string> looked = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        CancellationTokenSource cts = new CancellationTokenSource();
        DateTime retry; int fails; bool want, off; DateTime checkedApps; List<string> seen = new List<string>(); // какие программы были открыты

        /// <summary>Перенос и синхронизация не должны менять данные одновременно.</summary>
        public readonly SemaphoreSlim Gate = new SemaphoreSlim(1, 1);
        public CloudConfig Config { get; private set; }
        public bool Active { get; private set; }
        public string Status { get; private set; } = "";
        public Dictionary<string, int> Waiting = new Dictionary<string, int>();
        /// <summary>Вход больше не действует.</summary>
        public bool Lost { get; private set; }
        public event Action Changed;
        public event Action<CloudReport> Done;

        public CloudAgent(string home, Func<string, bool> running) { this.home = home; this.running = running; Config = CloudConfig.Load(home); timer.Tick += (_, e) => Tick(); }

        /// <summary>Включает или выключает автоматику после смены настроек.</summary>
        public void Apply(bool syncNow)
        {
            foreach (var w in watchers) w.Dispose();
            watchers.Clear(); written.Clear(); looked.Clear();
            Lost = false; fails = 0; retry = DateTime.MinValue;
            if (off || !Config.Auto) { timer.Stop(); want = false; Changed?.Invoke(); return; }
            if (Config.OnReply)
            {
                var env = Env.Detect(home, Some(Config.Data), Some(Config.Code), Some(Config.Codex));
                foreach (var d in new[] { Path.Combine(env.ClaudeDir, "projects"), Path.Combine(env.CodexDir, "sessions") }.Where(Directory.Exists))
                    try
                    {
                        var w = new FileSystemWatcher(d, "*.jsonl") { IncludeSubdirectories = true, NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName, InternalBufferSize = 1 << 16 };
                        FileSystemEventHandler on = (_, e) => { if (e.FullPath.IndexOf(@"\subagents\", StringComparison.OrdinalIgnoreCase) < 0) written[e.FullPath] = DateTime.UtcNow; };
                        w.Changed += on; w.Created += on; w.EnableRaisingEvents = true;
                        watchers.Add(w);
                    }
                    catch (Exception e) when (Fs.IsIo(e) || e is ArgumentException) { }
            }
            want |= syncNow;
            timer.Start(); Changed?.Invoke();
        }
        DateTime soon;
        /// <summary>Синхронизирует через несколько секунд: человек может щёлкнуть несколько переключателей подряд.</summary>
        public void Soon() => soon = DateTime.UtcNow.AddSeconds(4);
        static string Some(string p) => Fs.DirExists(p) ? p : null;

        async void Tick()
        {
            if (Active || Lost) return;
            var now = DateTime.UtcNow;
            if (soon != default && now >= soon) { soon = default; want = true; }
            foreach (var f in written)
            {
                var quiet = now - f.Value;
                if (quiet < TimeSpan.FromSeconds(2)) { looked.Remove(f.Key); continue; }
                bool end = quiet > TimeSpan.FromMinutes(2); // конец ответа не распознан, но запись давно стихла
                if (!end && looked.Add(f.Key)) end = Turn.Finished(f.Key);
                if (end && ((ICollection<KeyValuePair<string, DateTime>>)written).Remove(f)) { looked.Remove(f.Key); want = true; }
            }
            if (Config.OnSchedule && DateTime.Now >= Config.Next(Config.Last.ToLocalTime())) want = true;
            if (now - checkedApps > TimeSpan.FromSeconds(5))
            {
                checkedApps = now;
                var open = await Task.Run(() => new[] { Apps.Claude, Apps.Gpt }.Where(running).ToList());
                // Программу закрыли — самое время принять новое с других ПК
                if (seen.Except(open).Any() || Waiting.Keys.Except(open).Any()) want = true;
                seen = open;
            }
            if (!want || Active || now < retry || !Gate.Wait(0)) return;
            try { await Run(null, CancellationToken.None); }
            catch (Exception e) when (!(e is OutOfMemoryException)) { } // причина уже в Status
            finally { Gate.Release(); }
        }

        /// <summary>Синхронизирует сейчас. Вызывающий держит Gate.</summary>
        public async Task<CloudReport> Run(IProgress<Progress> progress, CancellationToken ct)
        {
            Active = true; want = false; Status = "Синхронизация…"; Changed?.Invoke();
            var cfg = Config; cfg.Last = DateTime.UtcNow;
            try
            {
                CloudReport r;
                using (var both = CancellationTokenSource.CreateLinkedTokenSource(ct, cts.Token)) r = await Task.Run(() => CloudSync.RunAll(home, cfg, running, progress, both.Token));
                fails = 0; retry = DateTime.MinValue; Waiting = r.Waiting; checkedApps = DateTime.UtcNow;
                Status = r.Warnings.Count > 0 ? "Синхронизировано с замечаниями в " + DateTime.Now.ToString("HH:mm") + ": " + r.Warnings[0] : "Синхронизировано в " + DateTime.Now.ToString("HH:mm");
                Done?.Invoke(r);
                return r;
            }
            catch (OperationCanceledException) { Status = "Синхронизация остановлена"; throw; }
            catch (Exception e)
            {
                Status = e.Message; Lost = e is CloudAuthException;
                want = !Lost; retry = DateTime.UtcNow.AddMinutes(Math.Min(30, 1 << Math.Min(fails++, 5)));
                throw;
            }
            finally
            {
                Active = false;
                if (cfg.Connected && !off) try { cfg.Save(); } catch (Exception e) when (Fs.IsIo(e)) { }
                Changed?.Invoke();
            }
        }

        public void Dispose() { off = true; timer.Stop(); foreach (var w in watchers) w.Dispose(); watchers.Clear(); cts.Cancel(); }
    }
}

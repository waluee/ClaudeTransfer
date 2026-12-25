using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using ClaudeTransfer.Core;
using Microsoft.Win32;

namespace ClaudeTransfer
{
    /// <summary>Google Диск: подключение, настройки, кнопка и значок возле часов.</summary>
    public partial class MainWindow
    {
        CloudAgent agent;
        System.Windows.Forms.NotifyIcon tray;
        bool quit, stale, told, loading;
        const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run", RunName = "AITransfer", Help = "https://console.cloud.google.com/auth/clients";
        static readonly int[] Steps = { 5, 15, 30, 60, 180, 0 };

        void InitCloud(bool alone)
        {
            agent = new CloudAgent(home, a => home != null ? File.Exists(Path.Combine(home, a + ".running")) : Running(a, out var t).Count > 0 || t > 0); // в проверочном профиле программу изображает файл
            dataPick = Has(agent.Config.Data); codePick = Has(agent.Config.Code); codexPick = Has(agent.Config.Codex);
            agent.Changed += ShowCloud;
            agent.Done += r =>
            {
                if (r.Downloaded + r.Forks.Count > 0) stale = true;
                if (r.Clashes.Count > 0 && !IsVisible) Balloon("Файлы изменили на двух ПК: " + r.Clashes.Count + ". Оставлены новые, вторые версии: " + r.Conflicts);
                else if (r.Downloaded > 0 && r.Forks.Count == 0 && !IsVisible) Balloon("Получено с других ПК: " + r.Downloaded + ". Можно открывать Claude.");
                if (r.Forks.Count > 0 && !IsVisible) Balloon("Сессию продолжили на двух ПК. Сохранены обе версии: " + string.Join(", ", r.Forks));
            };
            Application.Current.SessionEnding += (_, e) => quit = true;
            IsVisibleChanged += async (_, e) => { if (IsVisible && IsLoaded && stale && !busy) { stale = false; await Rescan(); } };
            if (!alone) return; // второе окно не следит за сессиями: этим занято первое
            agent.Apply(true);
        }
        static string Has(string p) => Fs.DirExists(p) ? p : null;
        public bool InBackground => (agent.Config.Auto || Linked) && tray != null;

        // ---------- состояние ----------

        void ShowCloud()
        {
            var c = agent.Config; loading = true;
            CloudOff.Visibility = c.Connected ? Visibility.Collapsed : Visibility.Visible; CloudOn.Visibility = c.Connected ? Visibility.Visible : Visibility.Collapsed;
            CloudMail.Text = c.Email ?? "";
            int wait = agent.Waiting.Values.Sum();
            CloudStatus.Text = agent.Active || agent.Status != "" && wait == 0 ? agent.Status : wait > 0 ? agent.Status + ". Ждут закрытия " + string.Join(" и ", agent.Waiting.Keys.Select(Apps.Title)) + ": " + wait :
                c.Last == default ? "Ещё не синхронизировалось" : "Последняя синхронизация " + c.Last.ToLocalTime().ToString("dd.MM HH:mm");
            CloudTimer.IsChecked = c.OnSchedule; CloudReply.IsChecked = c.OnReply; CloudExtras.IsChecked = c.Extras;
            CloudEvery.SelectedIndex = Math.Max(0, Array.IndexOf(Steps, c.Every)); if (!CloudAt.IsKeyboardFocused) CloudAt.Text = c.At;
            CloudAt.Visibility = c.Every == 0 ? Visibility.Visible : Visibility.Collapsed; CloudEvery.IsEnabled = CloudAt.IsEnabled = c.OnSchedule;
            CloudStart.IsChecked = Autostart(); CloudStart.IsEnabled = c.Auto || Linked; CloudHint.Visibility = c.Auto ? Visibility.Visible : Visibility.Collapsed; CloudAgain.Visibility = agent.Lost ? Visibility.Visible : Visibility.Collapsed;
            CloudSyncBtn.IsEnabled = CloudForget.IsEnabled = !agent.Active;
            CloudBtn.ToolTip = c.Connected ? "Синхронизировать с Google Диском\n" + CloudStatus.Text : "Подключить Google Диск";
            CloudIcon.Opacity = c.Connected ? 1 : 0.5;
            loading = false;
            MarkFiles();
            Spin(agent.Active);
            Tray(c.Auto || Linked);
        }

        bool spinning;
        /// <summary>Значок мягко мерцает, пока идёт обмен: меняется только его прозрачность.</summary>
        void Spin(bool on)
        {
            if (on == spinning) return;
            spinning = on;
            CloudIcon.BeginAnimation(OpacityProperty, on && SystemParameters.ClientAreaAnimation ? new DoubleAnimation(1, 0.35, new Duration(TimeSpan.FromMilliseconds(700))) { AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever } : null);
        }

        void Tray(bool on)
        {
            if (!on) { tray?.Dispose(); tray = null; return; }
            if (tray == null)
            {
                System.Drawing.Icon icon;
                using (var s = Application.GetResourceStream(new Uri("app.ico", UriKind.Relative)).Stream) icon = new System.Drawing.Icon(s, System.Windows.Forms.SystemInformation.SmallIconSize);
                var menu = new System.Windows.Forms.ContextMenuStrip();
                menu.Items.Add("Открыть", null, (_, e) => Open());
                sync = menu.Items.Add("Синхронизировать", null, async (_, e) => { if (!agent.Active && !busy) await Quiet(); });
                menu.Items.Add("Выход", null, (_, e) => { quit = true; Close(); });
                tray = new System.Windows.Forms.NotifyIcon { Icon = icon, Visible = true, ContextMenuStrip = menu };
                tray.MouseClick += (_, e) => { if (e.Button == System.Windows.Forms.MouseButtons.Left) Open(); };
            }
            sync.Visible = agent.Config.Connected; var t = "AI Transfer\n" + (agent.Config.Connected ? CloudStatus.Text : "Открыто серверов MCP: " + set.Links.Count); tray.Text = t.Length > 63 ? t.Substring(0, 62) + "…" : t; // предел Windows
        }
        System.Windows.Forms.ToolStripItem sync;
        void Balloon(string text) => tray?.ShowBalloonTip(6000, "AI Transfer", text, System.Windows.Forms.ToolTipIcon.Info);

        public void Open()
        {
            Show();
            if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
            Activate();
        }

        /// <summary>Крестик прячет окно, пока включена автоматика. Полный выход — в меню значка.</summary>
        bool HideInstead()
        {
            if (quit || !InBackground) return false;
            Hide();
            if (!told) { told = true; Balloon((agent.Config.Auto ? "Синхронизация продолжится в фоне." : "Серверы MCP остаются доступны.") + " Выйти можно через этот значок."); }
            return true;
        }
        void EndCloud() { agent.Dispose(); tray?.Dispose(); tray = null; }

        // ---------- синхронизация ----------

        async Task Quiet()
        {
            if (!agent.Gate.Wait(0)) return;
            try { await agent.Run(null, CancellationToken.None); } catch (Exception e) when (!(e is OutOfMemoryException)) { Balloon(e.Message); } finally { agent.Gate.Release(); }
        }

        async void OnCloud(object s, RoutedEventArgs e)
        {
            if (busy) return;
            if (!agent.Config.Connected) { Expand(DrivePanel, !opened.Contains(DrivePanel)); return; }
            if (agent.Active) return;
            var r = await CloudWork();
            if (r != null && r.Waiting.Count > 0)
            {
                foreach (var a in r.Waiting.Keys.ToList()) if (!await CloseApp(a)) { Told(r); return; }
                int up = r.Uploaded; var again = await CloudWork();
                if (again != null) { again.Uploaded += up; r = again; } else return;
            }
            if (r == null) return;
            if (r.Downloaded + r.Forks.Count > 0) { stale = false; await Rescan(); }
            Told(r);
        }

        void Told(CloudReport r)
        {
            int wait = r.Waiting.Values.Sum();
            Result(r.Warnings.Count > 0 ? "Синхронизация завершена с замечаниями" : wait > 0 ? "Отправлено, приём отложен" : "Синхронизация завершена",
                (r.Uploaded + r.Downloaded + r.Forks.Count + r.FoldersSent + r.FilesGot + r.Shown + r.Removed + wait + r.NeedApp == 0 ? "Всё уже синхронизировано." : "Отправлено на Диск: " + r.Uploaded + "\nПолучено с Диска: " + r.Downloaded + (r.FoldersSent > 0 ? "\nОтправлено папок с файлами: " + r.FoldersSent : "") + (r.FilesGot > 0 ? "\nОбновлено файлов: " + r.FilesGot : "") + (r.Shown > 0 ? "\nВыложено для просмотра на Диске: " + r.Shown : "") + (r.Removed > 0 ? "\nУбрано с Диска: " + r.Removed : "")) +
                (r.FilesAsk.Count > 0 ? "\n\nНа Диске есть файлы для папок: " + string.Join(", ", r.FilesAsk.Distinct()) + ". Здесь в них уже что-то лежит. Чтобы объединить, нажмите значок папки у сессии." : "") +
                (wait > 0 ? "\n\nЖдут, когда закроется " + string.Join(" и ", r.Waiting.Keys.Select(Apps.Title)) + ": " + wait + "." : "") +
                (r.NeedApp > 0 ? "\n\nНе приняты, потому что нужной программы на этом ПК нет или в неё не вошли: " + r.NeedApp + "." : "") +
                (r.Backup != null ? "\n\nПрежние версии изменённых файлов: " + r.Backup : "") + List("Продолжили на двух ПК, сохранены обе версии", r.Forks) + (r.Clashes.Count > 0 ? List("Файлы изменили на двух ПК, оставлены новые", r.Clashes) + "\nВторые версии: " + r.Conflicts : "") + List("Замечания", r.Warnings));
        }

        async Task<CloudReport> CloudWork()
        {
            CloudReport r = null;
            await Work("Синхронизирую с Google Диском…", (p, ct) => { r = Dispatcher.Invoke(() => agent.Run(p, ct)).GetAwaiter().GetResult(); return new Report(); });
            return r;
        }

        // ---------- файлы отдельных сессий ----------

        /// <summary>Сессии, работающие в той же папке: файлы у них общие, поэтому и переключатель общий.</summary>
        List<string> SameFolder(Item i) => claude.Concat(gpt).Where(x => x.Cwd != null && Kinds.IsSession(x.Kind) && PathMapper.Norm(x.Cwd).Equals(PathMapper.Norm(i.Cwd), StringComparison.OrdinalIgnoreCase)).Select(CloudSync.SessionKey).Where(k => k != null).ToList();

        void MarkFiles()
        {
            if (env == null) return;
            var c = agent.Config;
            var on = new HashSet<string>(claude.Concat(gpt).Where(x => x.Cwd != null && Kinds.IsSession(x.Kind)).Where(x => c.Files.Contains(CloudSync.SessionKey(x) ?? "")).Select(x => PathMapper.Norm(x.Cwd)), StringComparer.OrdinalIgnoreCase);
            foreach (var v in exp.Categories.Where(x => Kinds.IsSession(x.Kind)).SelectMany(x => x.Items))
            {
                var key = CloudSync.SessionKey(v.Item); v.CanCloud = c.Connected && key != null; v.CloudOff = v.CanCloud && IsOff(key);
                v.CanFiles = v.CanCloud && !v.CloudOff && CloudSync.CanSync(env, v.Item.Cwd);
                v.FilesOn = v.CanFiles && on.Contains(PathMapper.Norm(v.Item.Cwd));
            }
        }

        bool IsOff(string key) { var c = agent.Config; lock (c.OffAsk) return c.OffAsk.TryGetValue(key, out var ask) ? ask : c.Off.Contains(key); }

        void OnSessionCloud(object s, RoutedEventArgs e)
        {
            if (busy || !(((FrameworkElement)s).DataContext is ItemVM v)) return;
            var c = agent.Config; var key = CloudSync.SessionKey(v.Item); bool now = !IsOff(key);
            void Set()
            {
                lock (c.OffAsk) if (c.Off.Contains(key) == now) c.OffAsk.Remove(key); else c.OffAsk[key] = now;
                if (agent.Active) lock (c.OffAsk) c.OffAsk[key] = now; // список с Диска сейчас меняется
                else c.Save(); // во время обмена настройки сохранит он сам
                MarkFiles(); if (c.Auto) agent.Soon();
            }
            if (!now || c.OffTold) { Set(); return; }
            Show("Не синхронизировать сессию?", v.Item.Title + "\n\nПри следующей синхронизации её копия на Диске уйдёт в корзину, и обмен прекратится на всех ПК. Если в её папке нет других синхронизируемых сессий, с Диска уйдут и файлы папки.\n\nСами сессии и файлы на ПК останутся. Включить обратно можно тем же значком.", false);
            busy = false; OvBar.Visibility = Visibility.Collapsed;
            OvButtons.Children.Add(Btn("Отмена", HideOverlay));
            var ok = Btn("Выключить", () => { HideOverlay(); c.OffTold = true; Set(); });
            ok.Style = (Style)FindResource("Primary"); ok.Padding = new Thickness(22, 8, 22, 8); ok.IsDefault = true;
            OvButtons.Children.Add(ok); ok.Focus();
        }

        async void OnFiles(object s, RoutedEventArgs e)
        {
            if (busy || agent.Active || !(((FrameworkElement)s).DataContext is ItemVM v)) return;
            var c = agent.Config; var keys = SameFolder(v.Item);
            bool was = v.FilesOn; Show("Считаю файлы…", v.Item.Cwd, true);
            KeyValuePair<int, long> size; string bad = null; int plain = 0;
            try { size = await Task.Run(() => { plain = CloudSync.Showable(v.Item.Cwd); return CloudSync.Weigh(v.Item.Cwd); }); } catch (Exception x) when (Fs.IsIo(x)) { size = default; bad = x.Message; }
            HideOverlay();
            if (bad == null && (size.Key > CloudSync.MaxFiles || size.Value > CloudSync.MaxBytes)) bad = "Папка слишком большая. Предел: " + Fs.Size(CloudSync.MaxBytes) + " и " + CloudSync.MaxFiles + " файлов.";
            if (bad != null && !was) { Result("Файлы не включены", bad); return; }

            string at = keys.Select(k => c.Open.TryGetValue(k, out var id) ? id : null).FirstOrDefault(x => x != null);
            bool open = at != null; foreach (var k in keys) if (c.OpenAsk.TryGetValue(k, out var ask)) open = ask;
            Show(was ? "Файлы папки синхронизируются" : "Синхронизировать файлы папки?", v.Item.Cwd + (bad != null ? "\n" + bad : "\nФайлов: " + size.Key + ", размер: " + Fs.Size(size.Value)) + (keys.Count > 1 ? "\nСессий в этой папке: " + keys.Count : "") +
                (was ? "" : "\n\nПравки, новые файлы и удаления будут переходить на другие ПК. Если файл изменили на двух ПК, останется новый, а второй сохранится в архиве.\n\nНе передаются .git, node_modules, venv и подобные папки."), false);
            busy = false; OvBar.Visibility = Visibility.Collapsed; OpenPanel.Visibility = Visibility.Visible;
            OpenCheck.IsChecked = open; OpenCheck.IsEnabled = open || plain <= CloudSync.MaxOpen;
            OpenNote.Text = OpenCheck.IsEnabled ? "На Диске появится обычная папка. Её увидят Google и все, кому вы откроете доступ. Файлы с паролями, например .env, туда не попадут. Правки на Диске назад не передаются." : "Недоступно: файлов больше " + CloudSync.MaxOpen + ".";

            bool Late() { HideOverlay(); if (!agent.Active) return false; Result("Идёт синхронизация", "Дождитесь её окончания и повторите."); return true; }
            void Later(string title, string text) { c.Save(); MarkFiles(); if (c.Auto) agent.Apply(true); else Result(title, text + " при следующей синхронизации. Начать её можно кнопкой с облаком."); }
            if (was && at != null) OvButtons.Children.Add(Btn("Открыть на Диске", () => Process.Start("https://drive.google.com/drive/folders/" + Uri.EscapeDataString(at))));
            if (was) OvButtons.Children.Add(Btn("Не синхронизировать", () =>
            {
                if (Late()) return;
                c.Files.ExceptWith(keys); c.FilesOff.UnionWith(keys); foreach (var k in keys) c.OpenAsk.Remove(k); c.Save(); MarkFiles();
                Result("Файлы больше не синхронизируются", "На этом ПК обмен файлами папки выключен. Сами файлы остались на месте." + (at != null ? "\n\nОткрытая копия на Диске тоже осталась. Чтобы убрать её, удалите папку на Диске." : ""));
            }));
            OvButtons.Children.Add(Btn("Отмена", HideOverlay));
            var ok = Btn(was ? "Сохранить" : "Включить", () =>
            {
                bool now = OpenCheck.IsChecked == true; if (Late()) return;
                if (was && now == open) return;
                var key = CloudSync.SessionKey(v.Item);
                c.FilesOff.ExceptWith(keys); if (!was) c.Files.Add(key);
                foreach (var k in keys) c.OpenAsk.Remove(k);
                if (now != open || was) c.OpenAsk[key] = now;
                if (!was) Later("Файлы включены", "Они уйдут на Диск");
                else if (now) Later("Просмотр включён", "Папка появится на Диске");
                else Later("Просмотр выключен", "Открытая копия переместится в корзину Диска");
            });
            ok.Style = (Style)FindResource("Primary"); ok.Padding = new Thickness(22, 8, 22, 8); ok.IsDefault = true;
            OvButtons.Children.Add(ok); ok.Focus();
        }

        // ---------- подключение ----------

        void OnCloudHelp(object s, RoutedEventArgs e) =>
            Result("Как подключить Google Диск", "Google выдаёт доступ через ваш собственный клиент. Его создают один раз, это бесплатно.\n\n1. Откройте Google Cloud и создайте проект.\n2. Найдите в поиске «Google Drive API» и включите его.\n" +
                "3. Откройте Google Auth Platform, заполните название и почту, тип аудитории «Внешний» (External).\n4. На странице «Аудитория» нажмите «Опубликовать приложение». Иначе вход придётся повторять каждые 7 дней.\n" +
                "5. На странице «Клиенты» создайте клиент типа «Приложение для ПК» (Desktop app) и скачайте JSON.\n6. Нажмите в AI Transfer «Подключить» и выберите этот файл.\n\nНа остальных ПК используйте тот же файл и тот же аккаунт Google.",
                Btn("Открыть Google Cloud", () => Process.Start(Help)));

        async void OnConnect(object s, RoutedEventArgs e)
        {
            if (busy || agent.Active) return;
            var cfg = agent.Config; string id, sec, key = null;
            try { id = CloudConfig.Reveal(cfg.Client); sec = CloudConfig.Reveal(cfg.Secret); key = CloudConfig.Reveal(cfg.Key); } catch (CloudAuthException) { id = sec = null; }
            if (id == null || sec == null)
            {
                var d = new OpenFileDialog { Title = "Файл клиента Google", Filter = "Файл клиента Google (*.json)|*.json|Все файлы|*.*" };
                if (d.ShowDialog(this) != true) return;
                try { var c = GoogleDrive.ReadClient(d.FileName); id = c.Key; sec = c.Value; }
                catch (Exception x) when (x is CloudException || Fs.IsIo(x)) { Result("Файл не подошёл", x.Message); return; }
            }
            var g = new GoogleDrive(id, sec, null); string mail = null; bool? has = null;
            var ok = await Work("Войдите в аккаунт Google", (p, ct) =>
            {
                p.Report(new Progress { Text = "Страница входа открыта в браузере. Разрешите AI Transfer доступ к файлам, которые он сам создаёт." });
                g.Login(u => { if (GoogleDrive.TestSite == null) Process.Start(u); else new System.Net.WebClient().DownloadStringAsync(new Uri(u)); }, ct);
                Thread.Sleep(80); p.Report(new Progress { Text = "Проверяю Диск…" });
                mail = g.Email(ct); has = CloudSync.CheckKey(g, key, ct);
                return new Report();
            });
            if (ok == null) { g.Dispose(); return; }
            Activate();
            if (has == true) { Connected(g, id, sec, mail, key); HideOverlay(); } // тот же Диск, вход обновлён
            else if (has == null) await NewHub(g, id, sec, mail); else AskCloudKey(g, id, sec, mail, null);
        }

        async Task NewHub(GoogleDrive g, string id, string sec, string mail)
        {
            var key = TransferKey.Generate();
            if (await Work("Готовлю Диск…", (p, ct) => { CloudSync.PutKey(g, key, ct); return new Report(); }) == null) { g.Dispose(); return; }
            agent.Config.ForgetState(); Connected(g, id, sec, mail, key);
            Result("Google Диск подключён", "Все данные на Диске зашифрованы. Введите этот ключ на остальных ПК.");
            CloudKey(key);
        }

        void AskCloudKey(GoogleDrive g, string id, string sec, string mail, string error)
        {
            Show("Введите ключ", "На этом Диске уже есть данные AI Transfer. Ключ показан на том ПК, который подключили первым: шестерёнка, «Показать ключ».", false);
            busy = false;
            OvBar.Visibility = Visibility.Collapsed; KeyPanel.Visibility = Visibility.Visible;
            KeyBox.IsReadOnly = false; KeyNote.Text = error ?? "";
            OvButtons.Children.Add(Btn("Отмена", () => { g.Dispose(); HideOverlay(); }));
            var ok = Btn("Подключить", async () =>
            {
                var key = KeyBox.Text; bool? fits = null; string bad = null;
                if (await Work("Проверяю ключ…", (p, ct) => { try { fits = CloudSync.CheckKey(g, key, ct); } catch (KeyException x) { bad = x.Message; } return new Report(); }) == null) { g.Dispose(); return; }
                if (fits != true) { AskCloudKey(g, id, sec, mail, bad ?? "Этот ключ не подходит."); KeyBox.Text = key; return; }
                agent.Config.ForgetState(); Connected(g, id, sec, mail, key);
                Result("Google Диск подключён", "Нажмите «Синхронизировать», чтобы получить сессии с других ПК.");
            });
            ok.Style = (Style)FindResource("Primary"); ok.Padding = new Thickness(22, 8, 22, 8); ok.IsDefault = true;
            OvButtons.Children.Add(ok);
            KeyBox.Focus();
        }

        void Connected(GoogleDrive g, string id, string sec, string mail, string key)
        {
            var c = agent.Config;
            c.Client = CloudConfig.Hide(id); c.Secret = CloudConfig.Hide(sec); c.Refresh = CloudConfig.Hide(g.Refresh); c.Key = CloudConfig.Hide(key); c.Email = mail;
            c.Save(); g.Dispose();
            agent.Apply(false);
            Expand(DrivePanel, true);
        }

        void CloudKey(string key)
        {
            KeyPanel.Visibility = Visibility.Visible; KeyBox.IsReadOnly = true; KeyBox.Text = key;
            KeyNote.Text = "Сохраните ключ в надёжном месте. Без него данные на Диске не прочитать.";
            var copy = Btn("Скопировать ключ", null); copy.Margin = new Thickness(0);
            copy.Click += (_, e) => { try { Clipboard.SetDataObject(key, true); copy.Content = "Скопировано"; } catch (System.Runtime.InteropServices.ExternalException) { KeyBox.Focus(); KeyBox.SelectAll(); } };
            OvButtons.Children.Insert(0, copy);
        }

        void OnShowKey(object s, RoutedEventArgs e)
        {
            string key; try { key = CloudConfig.Reveal(agent.Config.Key); } catch (CloudAuthException x) { Result("Ключ не читается", x.Message); return; }
            Result("Ключ Google Диска", "Введите его при подключении остальных ПК."); CloudKey(key);
        }

        void OnForget(object s, RoutedEventArgs e)
        {
            if (busy || agent.Active) return;
            if (MessageBox.Show(this, "Отключить Google Диск на этом ПК?\n\nДанные на Диске и сессии здесь останутся. Чтобы подключиться снова, понадобится ключ.", Title, MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
            if (!Linked) SetAutostart(false);
            agent.Config.Forget(); agent.Waiting.Clear(); agent.Apply(false);
        }

        // ---------- настройки ----------

        void OnCloudOption(object s, RoutedEventArgs e)
        {
            if (loading || agent == null || CloudAt == null || !agent.Config.Connected) return;
            var c = agent.Config; bool was = c.Auto;
            c.OnSchedule = CloudTimer.IsChecked == true; c.OnReply = CloudReply.IsChecked == true; c.Extras = CloudExtras.IsChecked == true;
            c.Every = Steps[Math.Max(0, CloudEvery.SelectedIndex)];
            if (CloudConfig.TryTime(CloudAt.Text, out var t)) c.At = t.ToString(@"hh\:mm");
            c.Save();
            if (was != c.Auto) { Fade(); if (!Linked) SetAutostart(c.Auto); } // без автоматики запускаться вместе с Windows незачем
            agent.Apply(!was && c.Auto);
            if (!was && c.Auto) Result("Автоматическая синхронизация включена", "Новое с этого ПК отправляется само.\n\nЧтобы принять новое с других ПК, перезапустите Claude: закройте его полностью, подождите, пока AI Transfer сообщит о получении, и откройте снова." +
                "\n\nAI Transfer теперь запускается вместе с Windows и работает в фоне. Автозапуск можно отключить в настройках.");
        }
        void OnCloudAt(object s, RoutedEventArgs e) { OnCloudOption(s, e); CloudAt.Text = agent.Config.At; }

        bool testStart; // проверочный профиль не трогает автозапуск Windows
        bool Autostart() { if (home != null) return testStart; using (var k = Registry.CurrentUser.OpenSubKey(RunKey)) return k?.GetValue(RunName) != null; }
        void SetAutostart(bool on)
        {
            if (home != null) { testStart = on; return; }
            using (var k = Registry.CurrentUser.CreateSubKey(RunKey))
                if (on) k.SetValue(RunName, "\"" + System.Reflection.Assembly.GetExecutingAssembly().Location + "\" --tray"); else k.DeleteValue(RunName, false);
        }
        void OnAutostart(object s, RoutedEventArgs e) { if (!loading) SetAutostart(CloudStart.IsChecked == true); }
    }
}

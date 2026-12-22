using System;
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
                if (r.Downloaded > 0 && r.Forks.Count == 0 && !IsVisible) Balloon("Получено с других ПК: " + r.Downloaded + ". Можно открывать Claude.");
                if (r.Forks.Count > 0 && !IsVisible) Balloon("Сессию продолжили на двух ПК. Сохранены обе версии: " + string.Join(", ", r.Forks));
            };
            Application.Current.SessionEnding += (_, e) => quit = true;
            IsVisibleChanged += async (_, e) => { if (IsVisible && IsLoaded && stale && !busy) { stale = false; await Rescan(); } };
            if (!alone) return; // второе окно не следит за сессиями: этим занято первое
            agent.Apply(true);
        }
        static string Has(string p) => Fs.DirExists(p) ? p : null;
        public bool InBackground => agent.Config.Auto && tray != null;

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
            CloudStart.IsChecked = Autostart(); CloudStart.IsEnabled = c.Auto; CloudHint.Visibility = c.Auto ? Visibility.Visible : Visibility.Collapsed; CloudAgain.Visibility = agent.Lost ? Visibility.Visible : Visibility.Collapsed;
            CloudSyncBtn.IsEnabled = CloudForget.IsEnabled = !agent.Active;
            CloudBtn.ToolTip = c.Connected ? "Синхронизировать с Google Диском\n" + CloudStatus.Text : "Подключить Google Диск";
            CloudIcon.Opacity = c.Connected ? 1 : 0.5;
            loading = false;
            Spin(agent.Active);
            Tray(c.Auto);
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
                menu.Items.Add("Синхронизировать", null, async (_, e) => { if (!agent.Active && !busy) await Quiet(); });
                menu.Items.Add("Выход", null, (_, e) => { quit = true; Close(); });
                tray = new System.Windows.Forms.NotifyIcon { Icon = icon, Visible = true, ContextMenuStrip = menu };
                tray.MouseClick += (_, e) => { if (e.Button == System.Windows.Forms.MouseButtons.Left) Open(); };
            }
            var t = "AI Transfer\n" + CloudStatus.Text; tray.Text = t.Length > 63 ? t.Substring(0, 62) + "…" : t; // предел Windows
        }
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
            if (!told) { told = true; Balloon("Синхронизация продолжится в фоне. Выйти можно через этот значок."); }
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
                (r.Uploaded + r.Downloaded + r.Forks.Count + wait + r.NeedApp == 0 ? "Всё уже синхронизировано." : "Отправлено на Диск: " + r.Uploaded + "\nПолучено с Диска: " + r.Downloaded) +
                (wait > 0 ? "\n\nЖдут, когда закроется " + string.Join(" и ", r.Waiting.Keys.Select(Apps.Title)) + ": " + wait + "." : "") +
                (r.NeedApp > 0 ? "\n\nНе приняты, потому что нужной программы на этом ПК нет или в неё не вошли: " + r.NeedApp + "." : "") +
                (r.Backup != null ? "\n\nПрежние версии изменённых файлов: " + r.Backup : "") + List("Продолжили на двух ПК, сохранены обе версии", r.Forks) + List("Замечания", r.Warnings));
        }

        async Task<CloudReport> CloudWork()
        {
            CloudReport r = null;
            await Work("Синхронизирую с Google Диском…", (p, ct) => { r = Dispatcher.Invoke(() => agent.Run(p, ct)).GetAwaiter().GetResult(); return new Report(); });
            return r;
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
            SetAutostart(false);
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
            if (was != c.Auto) { Fade(); SetAutostart(c.Auto); } // без автоматики запускаться вместе с Windows незачем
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

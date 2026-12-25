using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using ClaudeTransfer.Core;

namespace ClaudeTransfer
{
    public partial class MainWindow : Window
    {
        readonly string home; // задан только при проверке программы на другом профиле
        readonly string savePath;
        string dataPick, codePick, codexPick, scanError;
        string mode = Apps.Claude;
        List<Item> claude = new List<Item>(), gpt = new List<Item>();
        Sync.Plan plan;
        Env env;
        Archive archive;
        bool busy, filling;
        CancellationTokenSource cts;
        readonly PickerVM exp = new PickerVM(), imp = new PickerVM(), syn = new PickerVM();
        readonly ObservableCollection<FolderVM> folders = new ObservableCollection<FolderVM>();

        public MainWindow(string home, string open, string save = null, bool alone = true)
        {
            this.home = home; savePath = home == null ? null : save;
            InitializeComponent();
            // Обводка нужна только тем, кто ходит по окну клавишей Tab. При работе мышью её нет
            PreviewKeyDown += (_, e) => { if (e.Key == System.Windows.Input.Key.Tab) Resources["FocusLine"] = Resources["Accent"]; };
            PreviewMouseDown += (_, e) => Resources["FocusLine"] = Brushes.Transparent;
            fader = new Fader(this); wait.Tick += (_, e) => Reveal();
            ExportPicker.Content = exp; ImportPicker.Content = imp; SyncPicker.Content = syn; FolderList.ItemsSource = folders;
            OnEncrypt(null, null);
            exp.Changed += () => { ExportSum.Text = exp.Summary; ExportBtn.IsEnabled = exp.Selected.Count > 0; };
            imp.Changed += OnImportSelection;
            syn.Changed += () => { SyncSum.Text = syn.Summary; SyncBtn.IsEnabled = syn.Selected.Count > 0; };
            Closing += (_, e) => { if (busy) { e.Cancel = true; cts?.Cancel(); } else if (HideInstead()) e.Cancel = true; else if (!MayLoseKey()) { e.Cancel = true; quit = false; } };
            Closed += (_, e) => { archive?.Dispose(); EndRemote(); EndCloud(); };
            InitCloud(alone); set = AppSettings.Load(agent.Config.Dir); Look.Mode = set.Theme; Look.Follow(this, Fade, Colors); InitRemote(alone); ShowCloud();
            Loaded += async (_, e) =>
            {
                await Rescan();
                if (claude.All(i => i.Optional) && gpt.Count > 0) ModeGpt.IsChecked = true;
                if (open != null) { TabImport.IsChecked = true; await Open(open); }
            };
        }

        // ---------- поиск данных ----------

        async Task Rescan()
        {
            if (busy) return;
            Show("Ищу данные Claude и ChatGPT…", "", true);
            var status = new Progress<string>(s => { if (busy) OvText.Text = s; });
            claude = gpt = new List<Item>(); plan = null;
            try
            {
                var both = await Task.Run(() =>
                {
                    env = Env.Detect(home, dataPick, codePick, codexPick);
                    var other = Task.Run(() => new CodexScanner(env).Scan());
                    return new[] { new Scanner(env).Scan(((IProgress<string>)status).Report), other.Result };
                });
                claude = both[0]; gpt = both[1];
                scanError = null;
            }
            catch (Exception e) { scanError = (e is AggregateException a ? a.InnerException : e).Message; }
            HideOverlay();
            filling = true;
            DataBox.ItemsSource = env.DataRoots; DataBox.SelectedItem = env.DataRoots.FirstOrDefault(x => x.Equals(env.DataRoot, StringComparison.OrdinalIgnoreCase));
            CodeBox.ItemsSource = env.ClaudeDirs; CodeBox.SelectedItem = env.ClaudeDirs.FirstOrDefault(x => x.Equals(env.ClaudeDir, StringComparison.OrdinalIgnoreCase));
            CodexBox.ItemsSource = env.CodexDirs; CodexBox.SelectedItem = env.CodexDirs.FirstOrDefault(x => x.Equals(env.CodexDir, StringComparison.OrdinalIgnoreCase));
            filling = false;
            bool several = env.DataRoots.Count > 1 || env.ClaudeDirs.Count > 1 || env.CodexDirs.Count > 1;
            WhereText.Text = several ? "Найдено несколько мест с данными. Выбрано то, которым пользовались последним." :
                env.DataRoot == null || !env.HasCodex ? "Показаны папки, найденные автоматически. Если данные лежат в необычном месте, укажите папку." : "Папки найдены автоматически. Если нужны другие, укажите их здесь.";
            if (several) Expand(WherePanel, true);
            AllNote.Text = "Claude: " + Count(claude) + ", ChatGPT: " + Count(gpt) + ". На другом ПК программа сама разложит их по местам. Файл содержит вашу переписку.";
            ApplyMode(); RenderMcp();
            if (archive != null) LoadFolders();
            if (TabSync.IsChecked == true) await BuildPlan();
        }

        static string Count(List<Item> l) { int n = l.Count(i => !i.Optional); return n + (n % 10 == 1 && n % 100 != 11 ? " объект" : n % 10 >= 2 && n % 10 <= 4 && (n % 100 < 10 || n % 100 > 20) ? " объекта" : " объектов"); }

        // ---------- режим Claude или ChatGPT ----------

        static readonly Dictionary<string, string[]> Themes = new Dictionary<string, string[]>
        {
            //                        Bg         Veil         Ink        Muted      Line       Hover        Accent     AccentDark Warn
            [Apps.Claude] = new[] { "#F6F5F1", "#99F6F5F1", "#23211E", "#6B675F", "#DEDBD2", "#14A8482A", "#A8482A", "#8C3A20", "#FBF0D9" },
            [Apps.Gpt] = new[] { "#F2F6F5", "#99F2F6F5", "#14201C", "#55645E", "#D2DDD9", "#140B7A5E", "#0B7A5E", "#07604A", "#E3F3E6" },
            ["sync"] = new[] { "#F3F4F5", "#99F3F4F5", "#22262A", "#5F666D", "#D9DCDF", "#144A5058", "#4F565E", "#3B4148", "#E9EBED" },
            ["dark " + Apps.Claude] = new[] { "#1C1A18", "#B31C1A18", "#ECE8E1", "#ABA498", "#3E3A35", "#16FFFFFF", "#B9583A", "#A34A2E", "#3A3021" },
            ["dark " + Apps.Gpt] = new[] { "#151B19", "#B3151B19", "#E4ECE9", "#9DACA6", "#33403B", "#16FFFFFF", "#0F8064", "#0B6B53", "#1D3429" },
            ["dark sync"] = new[] { "#191B1D", "#B3191B1D", "#E7EAEC", "#A2A9B0", "#393E43", "#16FFFFFF", "#65707A", "#56606A", "#2B2F33" }
        };
        /// <summary>Цвета, общие для всех режимов: светлая и тёмная тема.</summary>
        static readonly Dictionary<string, string[]> Common = new Dictionary<string, string[]>
        {
            ["Card"] = new[] { "#FFFFFF", "#282828" }, ["Glass"] = new[] { "#B8FFFFFF", "#B82A2A2A" }, ["OnInk"] = new[] { "#FFFFFF", "#1B1B1B" }, ["ErrInk"] = new[] { "#A93A2B", "#F2958A" },
            ["Hint"] = new[] { "#7A766D", "#918D86" }, ["ThumbInk"] = new[] { "#C9C3B6", "#56534E" }, ["Box"] = new[] { "#A39D90", "#807B73" }
        };
        /// <summary>Текст основным цветом. На тёмном фоне он светлее самого цвета.</summary>
        static readonly Dictionary<string, string> AccentInk = new Dictionary<string, string> { ["dark " + Apps.Claude] = "#E9A58C", ["dark " + Apps.Gpt] = "#5CCBAA", ["dark sync"] = "#B9C2CB" };

        static readonly string[] ThemeKeys = { "Bg", "Veil", "Ink", "Muted", "Line", "Hover", "Accent", "AccentDark", "Warn" };

        /// <summary>Цвета и фон: Claude, ChatGPT или нейтральная тема синхронизации.</summary>
        void Paint()
        {
            Colors(); bool sync = TabSync.IsChecked == true, mcp = TabMcp.IsChecked == true;
            if (sync) BackSync.Source = BackArt("sync" + WayBox.SelectedIndex); else BackLogo.Source = BackArt(mcp ? "mcp" : mode);
            BackSync.Visibility = sync ? Visibility.Visible : Visibility.Collapsed; BackLogo.Visibility = sync ? Visibility.Collapsed : Visibility.Visible;
            ModeBar.IsEnabled = !sync && !mcp; ModeBar.Opacity = sync || mcp ? 0.45 : 1;
        }
        void Colors()
        {
            var t = (Look.Dark ? "dark " : "") + (TabSync.IsChecked == true || TabMcp.IsChecked == true ? "sync" : mode); if (painted == t) return; painted = t;
            // незамороженную кисть можно перекрасить, не обходя всё окно
            void Put(string key, string color) { var c = (Color)ColorConverter.ConvertFromString(color); if (Resources[key] is SolidColorBrush b && !b.IsFrozen) b.Color = c; else Resources[key] = new SolidColorBrush(c); }
            for (int n = 0; n < ThemeKeys.Length; n++) Put(ThemeKeys[n], Themes[t][n]);
            foreach (var c in Common) Put(c.Key, c.Value[Look.Dark ? 1 : 0]);
            Put("AccentInk", AccentInk.TryGetValue(t, out var ink) ? ink : Themes[t][Array.IndexOf(ThemeKeys, "Accent")]);
        }
        string painted;

        readonly Dictionary<string, ImageSource> art = new Dictionary<string, ImageSource>();

        /// <summary>Фон рисуется один раз в картинку: логотип или оба логотипа со стрелкой направления.</summary>
        ImageSource BackArt(string name)
        {
            if (art.TryGetValue(name, out var ready)) return ready;
            bool sync = name.StartsWith("sync");
            double w = sync ? 900 : 760, h = sync ? 560 : 760, k = VisualTreeHelper.GetDpi(this).DpiScaleX * (sync ? 1.25 : 1);
            var v = new DrawingVisual();
            using (var d = v.RenderOpen())
            {
                Brush Fill(string color, double alpha) => new SolidColorBrush((Color)ColorConverter.ConvertFromString(color)) { Opacity = alpha };
                void Logo(string key, Brush fill, double x, double y, double size)
                {
                    var g = (Geometry)FindResource(key); var r = g.Bounds; double z = size / Math.Max(r.Width, r.Height);
                    d.PushTransform(new MatrixTransform(z, 0, 0, z, x + (size - r.Width * z) / 2 - r.X * z, y + (size - r.Height * z) / 2 - r.Y * z)); d.DrawGeometry(fill, null, g); d.Pop();
                }
                if (name == Apps.Claude) Logo("LogoClaude", Fill("#D97757", 0.2), 0, 0, 760);
                else if (name == Apps.Gpt) Logo("LogoGpt", Fill("#10A37F", 0.16), 0, 0, 760);
                else if (name == "mcp") // вилка с проводом
                {
                    d.PushTransform(new RotateTransform(-45, 380, 380));
                    d.DrawGeometry(Fill("#8A9199", 0.2), null, Geometry.Combine(Geometry.Combine(new RectangleGeometry(new Rect(268, 90, 54, 190), 27, 27), new RectangleGeometry(new Rect(438, 90, 54, 190), 27, 27), GeometryCombineMode.Union, null),
                        Geometry.Combine(Geometry.Parse("M190,240 H570 A24,24 0 0 1 594,264 V350 A214,190 0 0 1 166,350 V264 A24,24 0 0 1 190,240 Z"), new RectangleGeometry(new Rect(350, 500, 60, 240), 30, 30), GeometryCombineMode.Union, null), GeometryCombineMode.Union, null));
                    d.Pop();
                }
                else
                {
                    Logo("LogoClaude", Fill("#D97757", 0.42), 35, 145, 270); Logo("LogoGpt", Fill("#10A37F", 0.36), 595, 145, 270);
                    var gray = Fill("#8A9199", 1); d.PushOpacity(0.5);
                    if (name == "sync0")
                    {
                        d.DrawGeometry(null, new Pen(gray, 28) { StartLineCap = PenLineCap.Round }, Geometry.Parse("M270,126.8 A280,200 0 0 1 630,126.8 M630,433.2 A280,200 0 0 1 270,433.2"));
                        d.DrawGeometry(gray, null, Geometry.Parse("M651.6,90.8 L608.4,162.8 L683.2,158.7 Z M248.4,469.2 L291.6,397.2 L216.8,401.3 Z"));
                    }
                    else
                    {
                        if (name == "sync2") d.PushTransform(new ScaleTransform(-1, 1, 450, 280));
                        d.DrawGeometry(gray, null, Geometry.Parse("M345,266 L495,266 L495,232 L570,280 L495,328 L495,294 L345,294 A14,14 0 0 1 345,266 Z"));
                    }
                }
            }
            v.Clip = new RectangleGeometry(new Rect(0, 0, w, h));
            var b = new RenderTargetBitmap((int)Math.Ceiling(w * k), (int)Math.Ceiling(h * k), 96 * k, 96 * k, PixelFormats.Pbgra32);
            b.Render(v); b.Freeze();
            return art[name] = b;
        }
        protected override void OnDpiChanged(DpiScale from, DpiScale to) { base.OnDpiChanged(from, to); art.Clear(); if (env != null) Paint(); }

        void ApplyMode()
        {
            Paint();
            exp.Load(mode == Apps.Gpt ? gpt : claude, true, i => !i.Optional); MarkFiles();
            UpdateBanner();
        }

        void OnMode(object s, RoutedEventArgs e)
        {
            if (env == null) return;
            var to = ModeGpt.IsChecked == true ? Apps.Gpt : Apps.Claude;
            if (to == mode) return;
            Fade();
            mode = to;
            ApplyMode();
            if (single) SelectTarget(mode);
        }

        // ---------- куда импортировать ----------

        bool single; // в файле данные только одной программы: выбор программы и режим окна меняются вместе
        string To_ => (ToBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "own";
        string[] Targets(Item i) => To_ == "own" ? new[] { Importer.AppOf(i) } : To_ == "both" ? new[] { Apps.Claude, Apps.Gpt } : new[] { To_ };
        List<string> TargetApps(IEnumerable<Item> items) => items.Where(i => i.Kind != Kinds.Folder).SelectMany(Targets).Distinct().ToList();
        void SelectTarget(string tag) => ToBox.SelectedItem = ToBox.Items.Cast<ComboBoxItem>().First(x => (string)x.Tag == tag);

        /// <summary>Определяет, из какой программы файл, и предлагает её же.</summary>
        void SuggestTarget()
        {
            var apps = archive.Manifest.Items.Where(i => i.Kind != Kinds.Folder).Select(Importer.AppOf).Distinct().ToList();
            single = false; ToBox.Items.Clear();
            void Add(string text, string tag) => ToBox.Items.Add(new ComboBoxItem { Content = text, Tag = tag });
            if (apps.Count > 1) Add("Claude и ChatGPT", "own");
            Add("Claude", Apps.Claude); Add("ChatGPT", Apps.Gpt);
            Add(apps.Count > 1 ? "Всё в обе программы" : "Claude и ChatGPT", "both");
            SelectTarget(apps.Count > 1 ? "own" : apps.Count == 1 ? apps[0] : mode);
            single = apps.Count == 1;
            OnTarget(null, null);
        }
        void OnTarget(object s, SelectionChangedEventArgs e)
        {
            if (env == null || ToBox.SelectedItem == null) return;
            if (single && To_ == Apps.Gpt) ModeGpt.IsChecked = true; else if (single && To_ == Apps.Claude) ModeClaude.IsChecked = true;
            UpdateBanner();
        }

        // ---------- плавные переходы ----------

        readonly Fader fader;
        /// <summary>Вызывается до изменения окна: прежний вид плавно растает поверх нового.</summary>
        void Fade() => fader.Begin();

        readonly HashSet<FrameworkElement> opened = new HashSet<FrameworkElement>();
        void Expand(FrameworkElement e, bool on)
        {
            if (on ? !opened.Add(e) : !opened.Remove(e)) return;
            Fade();
            e.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        }

        void OnCategory(object s, SelectionChangedEventArgs e) { if (e.OriginalSource == s && e.RemovedItems.Count > 0 && e.AddedItems.Count > 0) Fade(); }

        void UpdateBanner()
        {
            if (TabMcp.IsChecked == true) { Expand(Banner, false); return; }
            string t = null;
            var to = archive == null ? new List<string> { mode } : TargetApps(archive.Manifest.Items);
            if (scanError != null) t = "Не удалось прочитать данные: " + scanError;
            else if (TabImport.IsChecked == true && to.Contains(Apps.Claude) && !env.HasDesktop) t = "Приложение Claude на этом ПК не найдено. Установите его, запустите, войдите в аккаунт и нажмите «Обновить». Без этого можно импортировать только данные Claude Code.";
            else if (TabImport.IsChecked == true && to.Contains(Apps.Claude) && !env.HasAccount) t = "В приложении Claude ещё не выполнен вход. Войдите в аккаунт, откройте вкладку Code и нажмите «Обновить», чтобы импортировать сессии.";
            else if (TabExport.IsChecked != true && (TabSync.IsChecked == true || to.Contains(Apps.Gpt)) && !env.HasCodex) t = "ChatGPT с Codex на этом ПК ещё не запускали. Данные можно перенести уже сейчас: они появятся в Codex после установки и входа.";
            else if (TabExport.IsChecked == true && mode == Apps.Gpt && gpt.All(i => i.Optional)) t = "Локальных данных ChatGPT и Codex на этом ПК нет. Обычные чаты ChatGPT хранятся в облаке: запросите их выгрузку в настройках ChatGPT и откройте полученный архив на вкладке «Импорт».";
            else if (TabExport.IsChecked == true && exp.Categories.Sum(c => c.Items.Count) == 0) t = "На этом ПК нечего экспортировать. Проверьте, где лежат данные Claude.";
            Expand(Banner, t != null);
            if (t != null) BannerText.Text = t;
        }

        // ---------- синхронизация ----------

        async Task BuildPlan()
        {
            if (busy) return;
            if (plan == null)
            {
                Show("Сравниваю Claude и ChatGPT…", "", true);
                var status = new Progress<string>(x => { if (busy) OvText.Text = x; });
                try { plan = await Task.Run(() => Sync.Compare(env, claude.Concat(gpt), ((IProgress<string>)status).Report)); }
                catch (Exception e) { HideOverlay(); Result("Не удалось сравнить", e.Message); return; }
                HideOverlay();
            }
            OnWay(null, null);
        }

        void OnWay(object s, SelectionChangedEventArgs e)
        {
            if (env != null) { Fade(); Paint(); }
            if (plan == null) return;
            var way = WayBox.SelectedIndex;
            syn.Load(plan.Items.Where(i => way == 0 || (i.App == Apps.Claude) == (way == 1)), false, i => true);
            bool empty = syn.Categories.Count == 0;
            (empty ? (UIElement)SyncPicker : SyncEmpty).Visibility = Visibility.Collapsed;
            (empty ? (UIElement)SyncEmpty : SyncPicker).Visibility = Visibility.Visible;
            EmptyTitle.Text = claude.Count + gpt.Count == 0 ? "Данные не найдены" : plan.Items.Count > 0 ? "В эту сторону переносить нечего" : "Claude и ChatGPT уже синхронизированы";
            EmptyText.Text = "Когда в одной из программ появятся новые сессии, скиллы или коннекторы, нажмите «Обновить».";
            SyncNote.Text = plan.Notes.Count > 0 ? "Не удастся синхронизировать: " + plan.Notes.Count + ". Подробности будут в итоге." : plan.Same > 0 ? "Уже одинаковых сессий: " + plan.Same : "Сессии, скиллы, команды, коннекторы и личные инструкции";
        }

        async void OnSync(object s, RoutedEventArgs e)
        {
            var items = syn.Selected; var notes = plan.Notes;
            foreach (var a in items.Select(i => Apps.Other(i.App)).Distinct().ToList()) if (home == null && !await CloseApp(a)) return;
            var r = await Work("Синхронизирую…", (p, ct) => Sync.Run(env, items, p, ct));
            if (r == null) { plan = null; return; }
            await Rescan();
            Result(r.Warnings.Count + r.NotReady.Count == 0 ? "Синхронизация завершена" : "Синхронизация завершена с замечаниями", "Перенесено: " + r.Done + (r.Skipped > 0 ? "\nУже было одинаковым: " + r.Skipped : "") +
                "\n\nПереписка перенесена текстом. Действия с файлами и командами записаны в ней краткими заметками." + (r.Backup != null ? "\n\nПрежние версии изменённых файлов: " + r.Backup : "") + List("Коннекторы, которые пока не запустятся", r.NotReady) + List("Замечания", r.Warnings.Concat(notes).ToList()));
        }

        async void OnExportAll(object s, RoutedEventArgs e) => await ExportTo(claude.Concat(gpt).Where(i => !i.Optional).ToList(), EncryptAllBox.IsChecked == true);

        async void OnRescan(object s, RoutedEventArgs e)
        {
            if (busy) return;
            if (SystemParameters.ClientAreaAnimation) SpinIcon.RenderTransform.BeginAnimation(RotateTransform.AngleProperty, new DoubleAnimation(0, 360, new Duration(TimeSpan.FromMilliseconds(500))) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
            await Rescan();
        }
        void OnWhere(object s, RoutedEventArgs e) { bool on = !opened.Contains(WherePanel) || !opened.Contains(DrivePanel); Expand(DrivePanel, on); Expand(WherePanel, on); }

        async void OnRoot(object s, SelectionChangedEventArgs e)
        {
            if (filling || busy) return;
            dataPick = DataBox.SelectedItem as string; codePick = CodeBox.SelectedItem as string; codexPick = CodexBox.SelectedItem as string;
            await Repick();
        }

        /// <summary>Выбранные папки запоминаются: фоновая синхронизация работает с ними же.</summary>
        async Task Repick()
        {
            var c = agent.Config; c.Data = dataPick; c.Code = codePick; c.Codex = codexPick;
            if (c.Connected) { c.Save(); if (!agent.Active) agent.Apply(false); }
            await Rescan();
        }

        async void OnPickData(object s, RoutedEventArgs e)
        {
            var p = PickFolder("Папка с данными приложения Claude", env.DataRoot ?? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData));
            if (p == null) return;
            var r = await Task.Run(() => Env.FindInside(p, Env.IsDataRoot));
            if (r == null) { MessageBox.Show(this, "В этой папке нет данных приложения Claude.", Title); return; }
            dataPick = r; await Repick();
        }

        async void OnPickCode(object s, RoutedEventArgs e)
        {
            var p = PickFolder("Папка Claude Code (обычно .claude)", env.ClaudeDir);
            if (p == null) return;
            var dot = Path.Combine(p, ".claude");
            var r = Env.IsClaudeDir(dot) ? dot : Env.IsClaudeDir(p) ? p : null;
            if (r == null) { MessageBox.Show(this, "В этой папке нет данных Claude Code.", Title); return; }
            codePick = r; await Repick();
        }

        async void OnPickCodex(object s, RoutedEventArgs e)
        {
            var p = PickFolder("Папка Codex (обычно .codex)", env.CodexDir);
            if (p == null) return;
            var dot = Path.Combine(p, ".codex");
            var r = Env.IsCodexDir(dot) ? dot : Env.IsCodexDir(p) ? p : null;
            if (r == null) { MessageBox.Show(this, "В этой папке нет данных Codex.", Title); return; }
            codexPick = r; await Repick();
        }

        static string PickFolder(string text, string start)
        {
            using (var d = new System.Windows.Forms.FolderBrowserDialog { Description = text, SelectedPath = start ?? "" })
                return d.ShowDialog() == System.Windows.Forms.DialogResult.OK ? d.SelectedPath : null;
        }

        async void OnTab(object s, RoutedEventArgs e)
        {
            if (McpPage == null) return;
            Fade();
            foreach (var x in new[] { new { t = TabExport, p = (FrameworkElement)ExportPage }, new { t = TabImport, p = (FrameworkElement)ImportPage }, new { t = TabSync, p = (FrameworkElement)SyncPage }, new { t = TabMcp, p = (FrameworkElement)McpPage } })
                x.p.Visibility = x.t.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
            if (env == null) return;
            Paint();
            UpdateBanner();
            if (TabSync.IsChecked == true) await BuildPlan();
            if (TabMcp.IsChecked == true) { await StartHub(); RenderMcp(); }
        }

        // ---------- список ----------

        static PickerVM Vm(object s) => (PickerVM)FindPicker((DependencyObject)s).Content;
        static ContentControl FindPicker(DependencyObject d)
        {
            while (!(d is ContentControl c && c.Content is PickerVM)) d = System.Windows.Media.VisualTreeHelper.GetParent(d);
            return (ContentControl)d;
        }
        void OnAll(object s, RoutedEventArgs e) => Vm(s).Current?.SetAll(true, true);
        void OnNone(object s, RoutedEventArgs e) => Vm(s).Current?.SetAll(false, true);

        void OnCategoryCheck(object s, RoutedEventArgs e)
        {
            var c = (CategoryVM)((CheckBox)s).DataContext;
            Vm(s).Current = c;
        }
        void OnListKey(object s, KeyEventArgs e)
        {
            if (e.Key == Key.Space && ((ListBox)s).SelectedItem is ItemVM i && !(e.OriginalSource is CheckBox)) { i.IsChecked = !i.IsChecked; e.Handled = true; }
        }
        // Щелчок по строке отмечает её; сам флажок событие до сюда не пропускает
        void OnListClick(object s, MouseButtonEventArgs e)
        {
            if ((e.OriginalSource as FrameworkElement)?.DataContext is ItemVM i) i.IsChecked = !i.IsChecked;
        }

        async void OnAddFolder(object s, RoutedEventArgs e)
        {
            var c = Vm(s).Current;
            var p = PickFolder("Папка, которую нужно перенести вместе с сессиями", null);
            if (p == null) return;
            var old = c.Items.FirstOrDefault(x => x.Item.Id.Equals(p, StringComparison.OrdinalIgnoreCase));
            if (old != null) { old.IsChecked = true; return; }
            Show("Считаю размер папки…", p, true);
            Item i;
            try { i = await Task.Run(() => Scanner.MakeFolder(p)); } finally { HideOverlay(); }
            c.Add(new ItemVM(i, true), 0);
        }

        // ---------- экспорт ----------

        void OnEncrypt(object s, RoutedEventArgs e) => ExportNote.Text = EncryptBox.IsChecked == true
            ? "Программа создаст ключ. Без него файл не открыть, восстановить ключ нельзя."
            : "Вход в аккаунт не переносится. В файле будет ваша переписка, поэтому не передавайте его посторонним.";

        async void OnExport(object s, RoutedEventArgs e) => await ExportTo(exp.Selected, EncryptBox.IsChecked == true);

        async Task ExportTo(List<Item> items, bool encrypt)
        {
            if (items.Count == 0) { MessageBox.Show(this, "Выгружать нечего.", Title); return; }
            var key = encrypt ? TransferKey.Generate() : null;
            var ext = key == null ? ".zip" : ".ctenc";
            var d = new Microsoft.Win32.SaveFileDialog { Title = "Сохранить файл переноса", FileName = (items.All(i => i.App != Apps.Gpt) ? "claude" : items.All(i => i.App != Apps.Claude) ? "chatgpt" : "ai") + "-transfer_" + DateTime.Now.ToString("yyyy-MM-dd") + ext, DefaultExt = ext, Filter = key == null ? "Файл переноса (*.zip)|*.zip" : "Зашифрованный файл переноса (*.ctenc)|*.ctenc" };
            if (savePath != null) d.FileName = savePath;
            else if (d.ShowDialog(this) != true) return;
            var r = await Work("Экспортирую…", (p, ct) => Exporter.Export(env, items, d.FileName, p, ct, key));
            if (r == null) return;
            var keys = items.Where(i => i.Sensitive).Select(i => i.Title).ToList();
            Result("Экспорт готов", "Файл: " + d.FileName + "\nРазмер: " + Fs.Size(r.Bytes) + ", объектов: " + r.Done +
                "\n\nСкопируйте этот файл и AITransfer.exe на другой ПК и откройте вкладку «Импорт»." +
                (keys.Count > 0 ? "\n\nВ файле могут быть ключи доступа: " + string.Join(", ", keys) + "." : "") + List("Не прочитано", r.Warnings),
                Btn("Показать в папке", () => Process.Start("explorer.exe", "/select,\"" + d.FileName + "\"")));
            if (key != null) ShowKey(key, d.FileName);
        }

        bool keyAtRisk; // ключ показан, но ещё не скопирован и не сохранён
        bool MayLoseKey()
        {
            if (keyAtRisk && MessageBox.Show(this, "Ключ не скопирован и не сохранён. Без него файл не открыть.\n\nВсё равно закрыть?", Title, MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return false;
            keyAtRisk = false;
            return true;
        }

        /// <summary>Ключ показывается один раз: программа нигде его не хранит.</summary>
        void ShowKey(string key, string file)
        {
            OvTitle.Text = "Экспорт готов. Сохраните ключ";
            KeyPanel.Visibility = Visibility.Visible;
            KeyBox.IsReadOnly = true; KeyBox.Text = key;
            KeyNote.Text = "Ключ показывается один раз. Он понадобится при импорте. Храните его отдельно от файла.";
            var copy = Btn("Скопировать ключ", null);
            keyAtRisk = true;
            copy.Click += (_, e) =>
            {
                try { Clipboard.SetDataObject(key, true); copy.Content = "Скопировано"; keyAtRisk = false; }
                catch (System.Runtime.InteropServices.ExternalException) { KeyBox.Focus(); KeyBox.SelectAll(); KeyNote.Text = "Буфер обмена занят другой программой. Ключ выделен, нажмите Ctrl+C."; }
            };
            var save = Btn("Сохранить ключ…", () =>
            {
                var d = new Microsoft.Win32.SaveFileDialog { Title = "Сохранить ключ", FileName = Path.GetFileNameWithoutExtension(file) + "_ключ.txt", Filter = "Текст (*.txt)|*.txt" };
                if (d.ShowDialog(this) != true) return;
                File.WriteAllText(d.FileName, "Ключ AI Transfer для файла " + Path.GetFileName(file) + ":\r\n" + key + "\r\n", System.Text.Encoding.UTF8);
                keyAtRisk = false;
            });
            OvButtons.Children.Insert(0, save); OvButtons.Children.Insert(0, copy);
            copy.Margin = new Thickness(0);
        }

        // ---------- импорт ----------

        void OnDragOver(object s, DragEventArgs e) { e.Effects = !busy && e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None; e.Handled = true; }
        async void OnDrop(object s, DragEventArgs e)
        {
            if (busy || keyAtRisk || !(e.Data.GetData(DataFormats.FileDrop) is string[] f) || f.Length == 0) return;
            TabImport.IsChecked = true;
            await Open(f[0]);
        }
        async void OnOpen(object s, RoutedEventArgs e)
        {
            var d = new Microsoft.Win32.OpenFileDialog { Title = "Файл переноса", Filter = "Файлы переноса и выгрузки чатов (*.zip, *.ctenc)|*.zip;*.ctenc|Все файлы|*.*" };
            if (d.ShowDialog(this) == true) await Open(d.FileName);
        }

        void AskKey(string file, string error)
        {
            Show("Введите ключ", "Файл " + Path.GetFileName(file) + " зашифрован. Нужен ключ, который программа показала при экспорте.", false);
            busy = false;
            OvBar.Visibility = Visibility.Collapsed; KeyPanel.Visibility = Visibility.Visible;
            KeyBox.IsReadOnly = false; KeyBox.Text = lastKey ?? ""; KeyNote.Text = error ?? "";
            OvButtons.Children.Add(Btn("Отмена", () => { lastKey = null; HideOverlay(); }));
            var ok = Btn("Открыть", async () => { lastKey = KeyBox.Text; await Open(file, lastKey); });
            ok.Style = (Style)FindResource("Primary"); ok.Padding = new Thickness(22, 8, 22, 8); ok.IsDefault = true;
            OvButtons.Children.Add(ok);
            KeyBox.Focus(); KeyBox.SelectAll();
        }
        string lastKey;

        async Task Open(string file, string key = null)
        {
            Show("Открываю файл…", file, true);
            Archive a = null; string error = null, keyError = null;
            try { a = await Task.Run(() => new Archive(file, key)); }
            catch (KeyException e) { keyError = e.Message; }
            catch (Exception e) { error = e is InvalidDataException && !System.Text.RegularExpressions.Regex.IsMatch(e.Message, "[А-я]") ? "Файл повреждён или это не файл переноса." : e.Message; }
            HideOverlay();
            if (keyError != null) { AskKey(file, key == null ? null : keyError); return; }
            lastKey = null;
            if (a == null) { MessageBox.Show(this, error, Title, MessageBoxButton.OK, MessageBoxImage.Warning); return; }
            archive?.Dispose();
            archive = a;
            DateTime.TryParse(a.Manifest.CreatedAt, out var t);
            ImportInfo.Text = Path.GetFileName(file) + " · создан " + t.ToLocalTime().ToString("dd.MM.yyyy HH:mm") + (a.Encrypted ? " · зашифрован" : "");
            LoadFolders();
            var own = a.Manifest.Items.Where(i => i.App != null).ToList();
            if (own.Select(i => i.App).Distinct().Count() > 1) foreach (var i in own.Where(i => i.Kind != Kinds.Chat)) i.Detail = Apps.Title(i.App) + (string.IsNullOrEmpty(i.Detail) ? "" : " · " + i.Detail);
            var check = new Importer(env, a, Conflict.Newer, folders.ToDictionary(f => f.From, f => f.To));
            foreach (var i in a.Manifest.Items) if (check.Absent(i) is string lost) i.Detail = "Не запустится: " + lost + (string.IsNullOrEmpty(i.Detail) ? "" : " · " + i.Detail);
            SuggestTarget();
            imp.Load(a.Manifest.Items, false, i => true);
            Fade(); DropZone.Visibility = Visibility.Collapsed; ImportLoaded.Visibility = Visibility.Visible;
            UpdateBanner();
        }

        void LoadFolders()
        {
            folders.Clear();
            foreach (var f in Importer.SuggestFolders(env, archive.Manifest, archive.Manifest.Items)) folders.Add(new FolderVM { From = f.Key, To = f.Value });
            OnImportSelection();
        }

        void OnImportSelection()
        {
            var sel = imp.Selected;
            ImportSum.Text = imp.Summary; ImportBtn.IsEnabled = sel.Count > 0;
            Expand(FoldersPanel, folders.Count > 0);
        }

        void OnPickTarget(object s, RoutedEventArgs e)
        {
            var f = (FolderVM)((Button)s).DataContext;
            var p = PickFolder("Новое место для " + f.From, null);
            if (p != null) f.To = p;
        }

        async void OnImport(object s, RoutedEventArgs e)
        {
            var bad = folders.FirstOrDefault(f => { try { return !Path.IsPathRooted(f.To) || f.To.Length < 3; } catch (ArgumentException) { return true; } });
            if (bad != null) { MessageBox.Show(this, "Укажите полный путь для папки " + bad.From + ".", Title); return; }
            var items = imp.Selected;
            var apps = TargetApps(items);
            foreach (var a in apps) if (home == null && !await CloseApp(a)) return;
            var to = items.ToDictionary(i => i, Targets);
            var map = folders.ToDictionary(f => f.From, f => f.To);
            var conflict = (Conflict)ModeBox.SelectedIndex;
            var r = await Work("Импортирую…", (p, ct) => new Importer(env, archive, conflict, map, i => to[i]).Run(items, p, ct));
            if (r == null) return;
            var after = new List<string>();
            if (items.Any(i => i.Kind == Kinds.Mcp || i.Kind == Kinds.Extension)) after.Add("Коннекторы с входом через браузер попросят войти заново.");
            Result(r.Warnings.Count + r.NotReady.Count == 0 ? "Импорт завершён" : "Импорт завершён с замечаниями",
                "Перенесено: " + r.Done + (r.Skipped > 0 ? "\nУже есть на этом ПК, оставлено без изменений: " + r.Skipped : "") +
                (r.NoAnalog.Count > 0 ? "\nНет аналога в другой программе, не перенесено: " + r.NoAnalog.Count : "") + List("Коннекторы, которые пока не запустятся", r.NotReady) +
                (r.Converted > 0 ? "\n\nПреобразовано: " + r.Converted + ". Переписка перенесена текстом, действия с файлами и командами записаны в ней краткими заметками." : "") + "\n\n" +
                (apps.Contains(Apps.Claude) ? (env.HasAccount ? "Запустите Claude: сессии будут во вкладке Code. " : "Сессии Claude Code откроются в терминале командой claude --resume. ") : "") + (apps.Contains(Apps.Gpt) ? "Запустите ChatGPT: сессии будут в разделе Codex." : "") + (after.Count > 0 ? " " + string.Join(" ", after) : "") +
                (r.Backup != null ? "\n\nПрежние версии изменённых файлов: " + r.Backup : "") + List("Замечания", r.Warnings) + List("Не перенесено", r.NoAnalog),
                home == null && env.HasDesktop && apps.Contains(Apps.Claude) ? Btn("Запустить Claude", () => Process.Start("claude://")) : null);
        }

        static List<Process> Running(string name, out int terminals)
        {
            var app = new List<Process>(); terminals = 0;
            foreach (var p in name == Apps.Gpt ? Process.GetProcessesByName("ChatGPT").Concat(Process.GetProcessesByName("codex")) : Process.GetProcessesByName("claude"))
            {
                string path = "";
                try { path = p.MainModule.FileName; } catch (Exception e) when (e is System.ComponentModel.Win32Exception || e is InvalidOperationException) { }
                bool desktop = p.ProcessName.Equals("ChatGPT", StringComparison.OrdinalIgnoreCase) || path.IndexOf(@"\WindowsApps\OpenAI.", StringComparison.OrdinalIgnoreCase) >= 0 || path.IndexOf(@"\WindowsApps\Claude_", StringComparison.OrdinalIgnoreCase) >= 0 || path.IndexOf(@"\AnthropicClaude\", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    path.IndexOf(@"\Claude-Data\", StringComparison.OrdinalIgnoreCase) >= 0 || path != "" && File.Exists(Path.Combine(Path.GetDirectoryName(path), "resources", "app.asar"));
                if (desktop) app.Add(p); else terminals++;
            }
            return app;
        }

        /// <summary>Работающая программа затёрла бы перенесённое своими данными, поэтому сначала её нужно закрыть.</summary>
        async Task<bool> CloseApp(string name)
        {
            var title = Apps.Title(name);
            var app = Running(name, out int term);
            if (term > 0 && MessageBox.Show(this, (name == Apps.Gpt ? "Codex открыт в терминале или редакторе" : "Claude Code открыт в терминале") + ". Закройте его, затем нажмите «ОК».", Title, MessageBoxButton.OKCancel, MessageBoxImage.Warning) != MessageBoxResult.OK) return false;
            if (app.Count == 0) return true;
            if (MessageBox.Show(this, title + " сейчас запущен. Для переноса его нужно закрыть: выполняющиеся в нём задачи остановятся.\n\nЗакрыть " + title + " и продолжить?", Title, MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return false;
            Show("Закрываю " + title + "…", "", true);
            bool ok = await Task.Run(() =>
            {
                foreach (var p in app) try { p.CloseMainWindow(); } catch (InvalidOperationException) { }
                Thread.Sleep(2500);
                for (int n = 0; n < 5; n++)
                {
                    var left = Running(name, out _);
                    if (left.Count == 0) return true;
                    foreach (var p in left) try { p.Kill(); } catch (Exception e) when (e is System.ComponentModel.Win32Exception || e is InvalidOperationException) { }
                    Thread.Sleep(700);
                }
                return Running(name, out _).Count == 0;
            });
            HideOverlay();
            if (!ok) MessageBox.Show(this, "Не удалось закрыть " + title + ". Закройте его через значок возле часов и повторите.", Title);
            return ok;
        }

        // ---------- окно хода работы ----------

        async Task<Report> Work(string title, Func<IProgress<Progress>, CancellationToken, Report> run)
        {
            cts = new CancellationTokenSource();
            Show(title, "", false);
            OvButtons.Children.Add(Btn("Отменить", () => { cts.Cancel(); OvText.Text = "Останавливаю…"; }));
            var last = Stopwatch.StartNew(); long told = -100;
            var ui = new Progress<Progress>(p => { if (busy && !cts.IsCancellationRequested) { OvBar.Value = p.Fraction; OvText.Text = p.Text; } });
            var thin = new Throttle(p => { if (last.ElapsedMilliseconds - told > 60) { told = last.ElapsedMilliseconds; ((IProgress<Progress>)ui).Report(p); } });
            bool mine = false;
            try
            {
                await agent.Gate.WaitAsync(cts.Token); mine = true; // фоновая синхронизация могла начаться раньше
                return await Task.Run(() => run(thin, cts.Token));
            }
            catch (OperationCanceledException) { Result("Отменено", "Уже перенесённое осталось на месте. Операцию можно запустить снова."); }
            catch (Exception e) { Result("Не получилось", e.Message); }
            finally { busy = false; if (mine) agent.Gate.Release(); }
            return null;
        }
        class Throttle : IProgress<Progress> { readonly Action<Progress> f; public Throttle(Action<Progress> f) { this.f = f; } public void Report(Progress p) => f(p); }

        void Show(string title, string text, bool endless)
        {
            busy = true;
            if (!endless || shown) Fade();
            KeyPanel.Visibility = OpenPanel.Visibility = Visibility.Collapsed; KeyBox.Text = "";
            OvTitle.Text = title; OvText.Text = text; OvButtons.Children.Clear();
            OvBar.Visibility = Visibility.Visible; OvBar.IsIndeterminate = endless; OvBar.Value = 0;
            Overlay.Visibility = Visibility.Visible; Overlay.IsHitTestVisible = true;
            // Короткое ожидание не показываем вовсе, чтобы окно не мигало
            if (endless && !shown) { Overlay.Opacity = 0; wait.Stop(); wait.Start(); } else Reveal();
            shown = true;
        }
        bool shown;
        readonly System.Windows.Threading.DispatcherTimer wait = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        void Reveal() { wait.Stop(); if (Overlay.Opacity == 1 && shown) return; Fade(); Overlay.Opacity = 1; }
        void HideOverlay()
        {
            busy = false; shown = false; wait.Stop();
            if (Overlay.Opacity == 1 && Overlay.IsVisible) Fade();
            Overlay.Visibility = Visibility.Collapsed; OvBar.IsIndeterminate = false;
        }

        void Result(string title, string text, Button extra = null)
        {
            Show(title, text, false);
            busy = false;
            OvBar.Visibility = Visibility.Collapsed;
            if (extra != null) OvButtons.Children.Add(extra);
            var ok = Btn("Готово", () => { if (MayLoseKey()) HideOverlay(); });
            ok.Style = (Style)FindResource("Primary"); ok.Padding = new Thickness(22, 8, 22, 8);
            OvButtons.Children.Add(ok);
            ok.Focus();
        }
        static Button Btn(string text, Action a)
        {
            var b = new Button { Content = text, Margin = new Thickness(8, 0, 0, 0) };
            if (a != null) b.Click += (_, e) => a();
            return b;
        }
        static string List(string title, List<string> l) => l.Count == 0 ? "" : "\n\n" + title + " (" + l.Count + "):\n" + string.Join("\n", l.Take(30).Select(x => "• " + x)) + (l.Count > 30 ? "\n…и ещё " + (l.Count - 30) : "");
    }
}

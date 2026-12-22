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
using ClaudeTransfer.Core;

namespace ClaudeTransfer
{
    public partial class MainWindow : Window
    {
        readonly string home; // задан только при проверке программы на другом профиле
        readonly string savePath;
        string dataPick, codePick, scanError;
        Env env;
        Archive archive;
        bool busy, filling;
        CancellationTokenSource cts;
        readonly PickerVM exp = new PickerVM(), imp = new PickerVM();
        readonly ObservableCollection<FolderVM> folders = new ObservableCollection<FolderVM>();

        public MainWindow(string home, string open, string save = null)
        {
            this.home = home; savePath = home == null ? null : save;
            InitializeComponent();
            ExportPicker.Content = exp; ImportPicker.Content = imp; FolderList.ItemsSource = folders;
            OnEncrypt(null, null);
            exp.Changed += () => { ExportSum.Text = exp.Summary; ExportBtn.IsEnabled = exp.Selected.Count > 0; };
            imp.Changed += OnImportSelection;
            Closing += (_, e) => { if (busy) { e.Cancel = true; cts?.Cancel(); } else if (!MayLoseKey()) e.Cancel = true; };
            Closed += (_, e) => archive?.Dispose();
            Loaded += async (_, e) =>
            {
                await Rescan();
                if (open != null) { TabImport.IsChecked = true; await Open(open); }
            };
        }

        // ---------- поиск данных ----------

        async Task Rescan()
        {
            if (busy) return;
            Show("Ищу данные Claude…", "", true);
            var status = new Progress<string>(s => { if (busy) OvText.Text = s; });
            List<Item> items = null;
            try
            {
                items = await Task.Run(() => { env = Env.Detect(home, dataPick, codePick); return new Scanner(env).Scan(((IProgress<string>)status).Report); });
                scanError = null;
            }
            catch (Exception e) { scanError = e.Message; }
            HideOverlay();
            filling = true;
            DataBox.ItemsSource = env.DataRoots; DataBox.SelectedItem = env.DataRoots.FirstOrDefault(x => x.Equals(env.DataRoot, StringComparison.OrdinalIgnoreCase));
            CodeBox.ItemsSource = env.ClaudeDirs; CodeBox.SelectedItem = env.ClaudeDirs.FirstOrDefault(x => x.Equals(env.ClaudeDir, StringComparison.OrdinalIgnoreCase));
            filling = false;
            bool unsure = env.DataRoots.Count != 1 || env.ClaudeDirs.Count > 1;
            WhereText.Text = env.DataRoots.Count > 1 || env.ClaudeDirs.Count > 1 ? "Найдено несколько мест с данными Claude. Выбрано то, которым пользовались последним." :
                env.DataRoot == null ? "Данные приложения Claude не найдены автоматически. Если они лежат в необычном месте, укажите папку." : "Папки найдены автоматически. Если нужны другие, укажите их здесь.";
            if (unsure) WherePanel.Visibility = Visibility.Visible;
            exp.Load(items ?? new List<Item>(), true, i => !i.Optional);
            UpdateBanner();
            if (archive != null) LoadFolders();
        }

        void UpdateBanner()
        {
            string t = null;
            if (scanError != null) t = "Не удалось прочитать данные: " + scanError;
            else if (TabImport.IsChecked == true && !env.HasDesktop) t = "Приложение Claude на этом ПК не найдено. Установите его, запустите, войдите в аккаунт и нажмите «Обновить». Без этого можно импортировать только данные Claude Code.";
            else if (TabImport.IsChecked == true && !env.HasAccount) t = "В приложении Claude ещё не выполнен вход. Войдите в аккаунт, откройте вкладку Code и нажмите «Обновить», чтобы импортировать сессии.";
            else if (TabExport.IsChecked == true && exp.Categories.Sum(c => c.Items.Count) == 0) t = "На этом ПК нечего экспортировать. Проверьте, где лежат данные Claude.";
            Banner.Visibility = t == null ? Visibility.Collapsed : Visibility.Visible;
            BannerText.Text = t ?? "";
        }

        async void OnRescan(object s, RoutedEventArgs e) => await Rescan();
        void OnWhere(object s, RoutedEventArgs e) => WherePanel.Visibility = WherePanel.IsVisible ? Visibility.Collapsed : Visibility.Visible;

        async void OnRoot(object s, SelectionChangedEventArgs e)
        {
            if (filling || busy) return;
            dataPick = DataBox.SelectedItem as string; codePick = CodeBox.SelectedItem as string;
            await Rescan();
        }

        async void OnPickData(object s, RoutedEventArgs e)
        {
            var p = PickFolder("Папка с данными приложения Claude", env.DataRoot ?? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData));
            if (p == null) return;
            var r = await Task.Run(() => Env.FindInside(p, Env.IsDataRoot));
            if (r == null) { MessageBox.Show(this, "В этой папке нет данных приложения Claude.", Title); return; }
            dataPick = r; await Rescan();
        }

        async void OnPickCode(object s, RoutedEventArgs e)
        {
            var p = PickFolder("Папка Claude Code (обычно .claude)", env.ClaudeDir);
            if (p == null) return;
            var dot = Path.Combine(p, ".claude");
            var r = Env.IsClaudeDir(dot) ? dot : Env.IsClaudeDir(p) ? p : null;
            if (r == null) { MessageBox.Show(this, "В этой папке нет данных Claude Code.", Title); return; }
            codePick = r; await Rescan();
        }

        static string PickFolder(string text, string start)
        {
            using (var d = new System.Windows.Forms.FolderBrowserDialog { Description = text, SelectedPath = start ?? "" })
                return d.ShowDialog() == System.Windows.Forms.DialogResult.OK ? d.SelectedPath : null;
        }

        void OnTab(object s, RoutedEventArgs e)
        {
            if (ImportPage == null) return;
            bool x = TabExport.IsChecked == true;
            ExportPage.Visibility = x ? Visibility.Visible : Visibility.Collapsed;
            ImportPage.Visibility = x ? Visibility.Collapsed : Visibility.Visible;
            if (env != null) UpdateBanner();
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

        async void OnExport(object s, RoutedEventArgs e)
        {
            var items = exp.Selected;
            var key = EncryptBox.IsChecked == true ? TransferKey.Generate() : null;
            var ext = key == null ? ".zip" : ".ctenc";
            var d = new Microsoft.Win32.SaveFileDialog { Title = "Сохранить файл переноса", FileName = "claude-transfer_" + DateTime.Now.ToString("yyyy-MM-dd") + ext, DefaultExt = ext, Filter = key == null ? "Файл переноса (*.zip)|*.zip" : "Зашифрованный файл переноса (*.ctenc)|*.ctenc" };
            if (savePath != null) d.FileName = savePath;
            else if (d.ShowDialog(this) != true) return;
            var r = await Work("Экспортирую…", (p, ct) => Exporter.Export(env, items, d.FileName, p, ct, key));
            if (r == null) return;
            var keys = items.Where(i => i.Sensitive).Select(i => i.Title).ToList();
            Result("Экспорт готов", "Файл: " + d.FileName + "\nРазмер: " + Fs.Size(r.Bytes) + ", объектов: " + r.Done +
                "\n\nСкопируйте этот файл и ClaudeTransfer.exe на другой ПК и откройте вкладку «Импорт»." +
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
                File.WriteAllText(d.FileName, "Ключ Claude Transfer для файла " + Path.GetFileName(file) + ":\r\n" + key + "\r\n", System.Text.Encoding.UTF8);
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
            var d = new Microsoft.Win32.OpenFileDialog { Title = "Файл переноса", Filter = "Файлы переноса (*.zip, *.ctenc)|*.zip;*.ctenc|Все файлы|*.*" };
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
            catch (Exception e) { error = e is InvalidDataException && !e.Message.Contains("Claude Transfer") && !e.Message.Contains("Архив создан") ? "Файл повреждён или это не файл переноса." : e.Message; }
            HideOverlay();
            if (keyError != null) { AskKey(file, key == null ? null : keyError); return; }
            lastKey = null;
            if (a == null) { MessageBox.Show(this, error, Title, MessageBoxButton.OK, MessageBoxImage.Warning); return; }
            archive?.Dispose();
            archive = a;
            DateTime.TryParse(a.Manifest.CreatedAt, out var t);
            ImportInfo.Text = Path.GetFileName(file) + " · создан " + t.ToLocalTime().ToString("dd.MM.yyyy HH:mm") + (a.Encrypted ? " · зашифрован" : "");
            LoadFolders();
            imp.Load(a.Manifest.Items, false, i => true);
            DropZone.Visibility = Visibility.Collapsed; ImportLoaded.Visibility = Visibility.Visible;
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
            FoldersPanel.Visibility = folders.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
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
            if (home == null && !await CloseClaude()) return;
            var items = imp.Selected;
            var map = folders.ToDictionary(f => f.From, f => f.To);
            var mode = (Conflict)ModeBox.SelectedIndex;
            var r = await Work("Импортирую…", (p, ct) => new Importer(env, archive, mode, map).Run(items, p, ct));
            if (r == null) return;
            var after = new List<string>();
            if (items.Any(i => i.Kind == Kinds.Mcp || i.Kind == Kinds.Extension)) after.Add("Коннекторы с входом через браузер попросят войти заново.");
            Result(r.Warnings.Count == 0 ? "Импорт завершён" : "Импорт завершён с замечаниями",
                "Перенесено: " + r.Done + (r.Skipped > 0 ? "\nУже есть на этом ПК, оставлено без изменений: " + r.Skipped : "") +
                "\n\nЗапустите Claude: сессии будут во вкладке Code." + (after.Count > 0 ? " " + string.Join(" ", after) : "") +
                (r.Backup != null ? "\n\nПрежние версии изменённых файлов: " + r.Backup : "") + List("Замечания", r.Warnings),
                home == null && env.HasDesktop ? Btn("Запустить Claude", () => Process.Start("claude://")) : null);
        }

        static List<Process> ClaudeProcesses(out int terminals)
        {
            var app = new List<Process>(); terminals = 0;
            foreach (var p in Process.GetProcessesByName("claude"))
            {
                string path = "";
                try { path = p.MainModule.FileName; } catch (Exception e) when (e is System.ComponentModel.Win32Exception || e is InvalidOperationException) { }
                bool desktop = path.IndexOf(@"\WindowsApps\Claude_", StringComparison.OrdinalIgnoreCase) >= 0 || path.IndexOf(@"\AnthropicClaude\", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    path.IndexOf(@"\Claude-Data\", StringComparison.OrdinalIgnoreCase) >= 0 || path != "" && File.Exists(Path.Combine(Path.GetDirectoryName(path), "resources", "app.asar"));
                if (desktop) app.Add(p); else terminals++;
            }
            return app;
        }

        /// <summary>Работающий Claude затёр бы импортированное своими данными, поэтому сначала его нужно закрыть.</summary>
        async Task<bool> CloseClaude()
        {
            var app = ClaudeProcesses(out int term);
            if (term > 0 && MessageBox.Show(this, "Claude Code открыт в терминале. Закройте его, затем нажмите «ОК».", Title, MessageBoxButton.OKCancel, MessageBoxImage.Warning) != MessageBoxResult.OK) return false;
            if (app.Count == 0) return true;
            if (MessageBox.Show(this, "Claude сейчас запущен. Для импорта его нужно закрыть: выполняющиеся в нём задачи остановятся.\n\nЗакрыть Claude и продолжить?", Title, MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return false;
            Show("Закрываю Claude…", "", true);
            bool ok = await Task.Run(() =>
            {
                foreach (var p in app) try { p.CloseMainWindow(); } catch (InvalidOperationException) { }
                Thread.Sleep(2500);
                for (int n = 0; n < 5; n++)
                {
                    var left = ClaudeProcesses(out _);
                    if (left.Count == 0) return true;
                    foreach (var p in left) try { p.Kill(); } catch (Exception e) when (e is System.ComponentModel.Win32Exception || e is InvalidOperationException) { }
                    Thread.Sleep(700);
                }
                return ClaudeProcesses(out _).Count == 0;
            });
            HideOverlay();
            if (!ok) MessageBox.Show(this, "Не удалось закрыть Claude. Закройте его через значок возле часов и повторите.", Title);
            return ok;
        }

        // ---------- окно хода работы ----------

        async Task<Report> Work(string title, Func<IProgress<Progress>, CancellationToken, Report> run)
        {
            cts = new CancellationTokenSource();
            Show(title, "", false);
            OvButtons.Children.Add(Btn("Отменить", () => { cts.Cancel(); OvText.Text = "Останавливаю…"; }));
            var last = Stopwatch.StartNew(); long shown = -100;
            var ui = new Progress<Progress>(p => { if (busy && !cts.IsCancellationRequested) { OvBar.Value = p.Fraction; OvText.Text = p.Text; } });
            var thin = new Throttle(p => { if (last.ElapsedMilliseconds - shown > 60) { shown = last.ElapsedMilliseconds; ((IProgress<Progress>)ui).Report(p); } });
            try { return await Task.Run(() => run(thin, cts.Token)); }
            catch (OperationCanceledException) { Result("Отменено", "Уже перенесённое осталось на месте. Операцию можно запустить снова."); }
            catch (Exception e) { Result("Не получилось", e.Message); }
            finally { busy = false; }
            return null;
        }
        class Throttle : IProgress<Progress> { readonly Action<Progress> f; public Throttle(Action<Progress> f) { this.f = f; } public void Report(Progress p) => f(p); }

        void Show(string title, string text, bool endless)
        {
            busy = true;
            KeyPanel.Visibility = Visibility.Collapsed; KeyBox.Text = "";
            OvTitle.Text = title; OvText.Text = text; OvButtons.Children.Clear();
            OvBar.Visibility = Visibility.Visible; OvBar.IsIndeterminate = endless; OvBar.Value = 0;
            Overlay.Visibility = Visibility.Visible;
        }
        void HideOverlay() { busy = false; OvBar.IsIndeterminate = false; Overlay.Visibility = Visibility.Collapsed; }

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

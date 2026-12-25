using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using ClaudeTransfer.Core;
using McpLink;

namespace ClaudeTransfer
{
    /// <summary>MCP-серверы других ПК: связь с программой «MCP-хост», порты на этом ПК и записи в Claude Code и Codex.</summary>
    public partial class MainWindow
    {
        public class ServerRow
        {
            public FarPc Pc; public FarServer Far; public Allowed A;
            public string Name { get; set; } public string Here { get; set; } public string There { get; set; } public string Action { get; set; } public bool CanAct { get; set; } public Brush Dot { get; set; }
            public bool HasThere => There != null;
        }
        public class FarRow { public FarPc Pc; public string Name { get; set; } public string Note { get; set; } public Brush Dot { get; set; } }

        static readonly Brush Green = Solid("#3E9B5F"), Amber = Solid("#D9982E"), Grey = Solid("#9AA0A6");
        static Brush Solid(string c) { var b = new SolidColorBrush((Color)ColorConverter.ConvertFromString(c)); b.Freeze(); return b; }

        AppSettings set;
        RemoteHub hub; Relay relay; Task starting;
        readonly Dictionary<Allowed, string> shut = new Dictionary<Allowed, string>(); // порт открыть не удалось
        readonly DispatcherTimer again = new DispatcherTimer { Interval = TimeSpan.FromSeconds(10) };
        CancellationTokenSource pairing;
        bool Linked => set != null && set.Links.Count > 0;

        void InitRemote(bool alone)
        {
            ThemeBox.SelectedIndex = Math.Max(0, Array.IndexOf(Look.Modes, set.Theme));
            again.Tick += (_, e) => OpenLinks();
            Cards.MouseLeftButtonDown += (_, e) => { if (e.OriginalSource == Cards) CloseCards(); };
            PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape && Cards.IsVisible && !Overlay.IsVisible) { CloseCards(); e.Handled = true; } };
            if (!alone) { TabMcp.Visibility = Visibility.Collapsed; return; } // порты и связь держит первое окно
            if (Linked) StartHub();
        }

        /// <summary>Связь запускается, когда она впервые понадобилась: до этого ни ключей, ни соединений нет.</summary>
        Task StartHub() => starting ?? (starting = StartHubNow());
        async Task StartHubNow()
        {
            RemoteHub h;
            try { h = await Task.Run(() => new RemoteHub(agent.Config.Dir, "AI Transfer")); }
            catch (Exception e) when (Fs.IsIo(e) || e is System.Security.Cryptography.CryptographicException) { starting = null; NoServers.Text = "Не удалось прочитать настройки связи: " + e.Message; return; }
            hub = h; relay = Relay.Here(Connectors.FirstPort, Connectors.LastPort); relay.Remote = a => h.Open(a.Peer, a.Key);
            h.Changed += () => Dispatcher.BeginInvoke(new Action(RenderMcp)); h.Start(); OpenLinks();
        }
        void EndRemote() { again.Stop(); pairing?.Cancel(); relay?.Dispose(); hub?.Dispose(); relay = null; hub = null; }

        void OpenLinks()
        {
            if (relay == null) return;
            foreach (var a in set.Links.Where(a => !relay.IsOpen(a)).ToList()) try { relay.Open(a); shut.Remove(a); } catch (UserError e) { shut[a] = e.Message; }
            again.IsEnabled = shut.Count > 0; RenderMcp();
        }

        // ---------- список серверов ----------

        void RenderMcp()
        {
            if (hub == null) return;
            var pcs = hub.Set.Pcs.ToList(); var rows = new List<ServerRow>();
            foreach (var p in pcs)
            {
                var st = hub.State(p.Id); if (!st.Online) continue;
                foreach (var x in st.Servers)
                {
                    var a = set.Links.FirstOrDefault(y => y.Peer == p.Id && y.Key == x.Id); bool moved = a != null && (a.Path != x.Path || a.MessagePath != x.Message);
                    rows.Add(new ServerRow { Pc = p, Far = x, A = a, Name = x.Name, Here = p.Name + ", " + Way(st.Way) + (moved ? " · адрес изменился, закройте и разрешите заново" : a != null && shut.ContainsKey(a) ? " · порт " + a.Port + " занят другой программой" : x.Kind == "dev" ? " · правка кода, запуск подтверждают на том ПК" : ""),
                        There = Where(a), Action = a == null ? "Разрешить" : "Закрыть", CanAct = env != null, Dot = a == null ? Grey : !moved && relay.IsOpen(a) ? Green : Amber });
                }
            }
            foreach (var a in set.Links.Where(a => !rows.Any(r => r.A == a)))
            {
                var p = pcs.FirstOrDefault(x => x.Id == a.Peer);
                rows.Add(new ServerRow { A = a, Name = a.Name, Here = p == null ? "Этот ПК больше не подключён" : p.Name + (hub.State(p.Id).Online ? " · там доступ закрыли" : " · нет связи"), There = Where(a), Action = "Закрыть", CanAct = env != null, Dot = Amber });
            }
            var key = string.Join("|", rows.Select(r => r.Name + r.Here + r.There + r.CanAct + ((SolidColorBrush)r.Dot).Color)); if (key != (string)Servers.Tag) { Servers.Tag = key; Servers.ItemsSource = rows; }
            bool none = pcs.Count == 0 && rows.Count == 0; McpEmpty.Visibility = none ? Visibility.Visible : Visibility.Collapsed; McpHead.Visibility = none ? Visibility.Collapsed : Visibility.Visible;
            var off = pcs.Where(p => !hub.State(p.Id).Online).ToList();
            NoServers.Text = none || rows.Count > 0 ? "" : off.Count == pcs.Count ? off.Count == 1 ? off[0].Name + ": " + (hub.State(off[0].Id).Error ?? "подключаюсь…") : "Нет связи с другими ПК." : "На другом ПК ещё нет открытых серверов. Откройте их там в программе «MCP-хост».";
            loading = true;
            ToClaudeBox.IsEnabled = env != null && Connectors.HasClaude(env); ToCodexBox.IsEnabled = env?.HasCodex == true;
            ToClaudeBox.IsChecked = set.ToClaude && ToClaudeBox.IsEnabled; ToCodexBox.IsChecked = set.ToCodex && ToCodexBox.IsEnabled; loading = false;
            if (FarCard.IsVisible) RenderFar();
        }
        static string Way(string w) => w == "VPN" ? "через VPN" : "через облако";
        string Where(Allowed a)
        {
            if (a == null) return null;
            var to = new List<string>(); if (set.ToClaude && env != null && Connectors.HasClaude(env)) to.Add("Claude Code"); if (set.ToCodex && env?.HasCodex == true && a.MessagePath == null) to.Add("ChatGPT");
            return relay.Url(a) + (to.Count > 0 ? " · добавлен в " + string.Join(" и ", to) : "");
        }

        async void OnAllow(object s, RoutedEventArgs e)
        {
            if (busy || hub == null || env == null) return; var r = (ServerRow)((FrameworkElement)s).DataContext;
            if (r.A != null) { relay.Close(r.A); set.Links.Remove(r.A); shut.Remove(r.A); if (!Linked && !agent.Config.Auto) SetAutostart(false); }
            else
            {
                bool first = !Linked && !agent.Config.Auto; Allowed a = null; string why = "Открыто слишком много серверов. Закройте ненужные.";
                foreach (var port in Enumerable.Range(Connectors.FirstPort, Connectors.LastPort - Connectors.FirstPort + 1).Where(p => set.Links.All(l => l.Port != p)))
                {
                    var x = new Allowed { Name = r.Far.Name, Kind = "remote", Port = port, Path = r.Far.Path, MessagePath = r.Far.Message, Peer = r.Pc.Id, Key = r.Far.Id };
                    try { relay.Open(x); a = x; break; } catch (UserError u) { why = u.Message; }
                }
                if (a == null) { Result("Не удалось открыть сервер", why); return; }
                set.Links.Add(a); if (first) SetAutostart(true); // после перезагрузки ПК сервер должен быть доступен
            }
            await SaveLinks();
        }

        /// <summary>Сохраняет список и приводит к нему настройки Claude Code и Codex.</summary>
        async Task SaveLinks()
        {
            try { set.Save(); } catch (Exception e) when (Fs.IsIo(e)) { Result("Не удалось сохранить настройки", e.Message); }
            var links = set.Links.ToList(); var to = env; var url = new Func<Allowed, string>(relay.Url); bool c = set.ToClaude, x = set.ToCodex; List<string> bad;
            await writing.WaitAsync(); try { bad = await Task.Run(() => Connectors.Apply(to, links, url, c, x)); } finally { writing.Release(); }
            RenderMcp(); ShowCloud();
            if (bad.Count > 0) Result("Настройки не обновлены", "Доступ на этом ПК изменён, но записать его в настройки программы не удалось." + List("Причина", bad) + "\n\nПодключить сервер можно вручную командой из кнопки «Команда».");
        }
        readonly SemaphoreSlim writing = new SemaphoreSlim(1, 1);

        async void OnTo(object s, RoutedEventArgs e)
        {
            if (loading || hub == null || env == null) return;
            if (s == ToClaudeBox) set.ToClaude = ToClaudeBox.IsChecked == true; else set.ToCodex = ToCodexBox.IsChecked == true;
            await SaveLinks();
        }

        async void OnCopyCommand(object s, RoutedEventArgs e)
        {
            var b = (Button)s; var a = ((ServerRow)b.DataContext).A; if (a == null || relay == null) return;
            try { Clipboard.SetDataObject($"claude mcp add --transport {(a.MessagePath == null ? "http" : "sse")} {Connectors.FreeName(a.Name, _ => false)} {relay.Url(a)}", true); } catch (System.Runtime.InteropServices.ExternalException) { return; }
            b.Content = "Скопировано"; await Task.Delay(1500); b.Content = "Команда";
        }

        // ---------- удалённые ПК ----------

        void ShowCard(FrameworkElement card)
        {
            Fade(); Cards.Visibility = Visibility.Visible;
            foreach (var c in new FrameworkElement[] { FarCard, WayCard }) c.Visibility = c == card ? Visibility.Visible : Visibility.Collapsed;
            // клавиатура не должна доставать до кнопок под карточкой
            Dispatcher.BeginInvoke(new Action(() => { if (card == FarCard) FarCode.Focus(); else WCloud.Focus(); }), DispatcherPriority.Input);
        }
        void CloseCards() { pairing?.Cancel(); Fade(); Cards.Visibility = Visibility.Collapsed; WVpn.Clear(); WCloud.Clear(); }
        void OnCloseCards(object s, RoutedEventArgs e) => CloseCards();

        bool HasWay => hub.Set.VpnLinkP != null || hub.Set.Cloud != null;
        async void OnFar(object s, RoutedEventArgs e)
        {
            await StartHub(); if (hub == null) return;
            FarErr.Text = FarCode.Text = ""; if (pairing == null) FarWait.Visibility = Visibility.Collapsed;
            if (!HasWay && s == FirstBtn) { OnWays(null, null); return; } // первое подключение начинается со связи
            ShowCard(FarCard); RenderFar();
        }
        void RenderFar()
        {
            var all = hub.Set.Pcs.ToList(); FarGo.IsEnabled = HasWay && pairing == null;
            FarNote.Text = hub.VpnNote != "" ? hub.VpnNote : !HasWay ? "Сначала выберите способ связи: свой VPN или облако." : all.Count == 0 ? "Поставьте на другой ПК программу «MCP-хост», настройте в ней ту же связь и нажмите «Подключить ПК»." : "Их открытые серверы появляются в общем списке.";
            var rows = all.Select(p => { var t = hub.State(p.Id); return new FarRow { Pc = p, Name = p.Name, Dot = t.Online ? Green : Amber, Note = t.Online ? $"На связи {Way(t.Way)}, открыто серверов: {t.Servers.Count}" : t.Error ?? "Подключаюсь…" }; }).ToList();
            var key = string.Join("|", rows.Select(r => r.Pc.Id + r.Name + r.Note)); if (key != (string)FarList.Tag) { FarList.Tag = key; FarList.ItemsSource = rows; }
        }

        async void OnFarGo(object s, RoutedEventArgs e)
        {
            if (pairing != null) return; FarErr.Text = ""; var text = FarCode.Text; var my = pairing = new CancellationTokenSource(); FarGo.IsEnabled = false; var h = hub;
            try
            {
                await Task.Run(() => h.Pair(text, d => Dispatcher.BeginInvoke(new Action(() => { if (my.IsCancellationRequested) return; Fade(); FarDigits.Text = d; FarWait.Visibility = Visibility.Visible; })), my.Token)); FarCode.Text = "";
            }
            catch (OperationCanceledException) { }
            catch (Exception x) when (x is UserError || x is IOException || x is System.Net.Sockets.SocketException) { if (!my.IsCancellationRequested) FarErr.Text = x.Message; }
            pairing = null; if (hub == null) return; Fade(); FarWait.Visibility = Visibility.Collapsed; RenderFar(); RenderMcp();
        }

        void OnFarDel(object s, RoutedEventArgs e)
        {
            var p = ((FarRow)((FrameworkElement)s).DataContext).Pc;
            Ask($"Убрать «{p.Name}»?", "Его серверы закроются на этом ПК. Чтобы подключить его снова, понадобится новый код.", "Убрать", async () =>
            {
                foreach (var a in set.Links.Where(a => a.Peer == p.Id).ToList()) { relay.Close(a); set.Links.Remove(a); shut.Remove(a); }
                if (!Linked && !agent.Config.Auto) SetAutostart(false);
                hub.Forget(p.Id); if (env != null) await SaveLinks(); else set.Save(); RenderFar();
            });
        }
        void Ask(string title, string text, string yes, Action go)
        {
            if (busy) return; Show(title, text, false); busy = false; OvBar.Visibility = Visibility.Collapsed; OvButtons.Children.Add(Btn("Отмена", HideOverlay));
            var ok = Btn(yes, () => { HideOverlay(); go(); }); ok.Style = (Style)FindResource("Primary"); ok.Padding = new Thickness(22, 8, 22, 8); OvButtons.Children.Add(ok); ok.Focus();
        }

        // ---------- способы связи ----------

        void OnWays(object s, RoutedEventArgs e) { WErr.Text = ""; WVpn.Clear(); WCloud.Clear(); ShowCard(WayCard); RenderWays(); }
        void RenderWays()
        {
            bool v = hub.Set.VpnLinkP != null, c = hub.Set.Cloud != null; WVpnState.Text = v ? "сохранена" : "не задана"; WCloudState.Text = c ? "подключено: " + hub.Set.Cloud.Server : "не задан";
            WVpnNo.Visibility = v ? Visibility.Visible : Visibility.Collapsed; WCloudNo.Visibility = c ? Visibility.Visible : Visibility.Collapsed;
        }
        async void OnWayYes(object s, RoutedEventArgs e)
        {
            WErr.Text = ""; WYes.IsEnabled = false; string v = WVpn.Password.Trim(), k = WCloud.Password.Trim(); var h = hub;
            try
            {
                if (v == "" && k == "") throw new UserError("Вставьте ссылку или ключ.");
                if (v != "") { h.SetVpn(v); WVpn.Clear(); RenderWays(); }
                if (k != "") { await Task.Run(() => h.SetCloud(k)); WCloud.Clear(); }
                if (Cards.IsVisible) OnFar(null, null);
            }
            catch (Exception x) when (x is UserError || x is IOException) { WErr.Text = x.Message; } finally { WYes.IsEnabled = true; }
        }
        async void OnWayNo(object s, RoutedEventArgs e) { if (s == WVpnNo) hub.SetVpn(null); else await hub.SetCloud(null); RenderWays(); }
        void OnGuide(object s, RoutedEventArgs e)
        {
            var f = Path.Combine(agent.Config.Dir, "3x-ui.txt"); using (var r = typeof(MainWindow).Assembly.GetManifestResourceStream("3x-ui.txt")) using (var o = File.Create(f)) r.CopyTo(o);
            Process.Start(new ProcessStartInfo("notepad.exe", "\"" + f + "\"") { UseShellExecute = false });
        }

        // ---------- тема ----------

        void OnTheme(object s, SelectionChangedEventArgs e)
        {
            if (!IsLoaded || ThemeBox.SelectedIndex < 0 || set.Theme == Look.Modes[ThemeBox.SelectedIndex]) return;
            set.Theme = Look.Modes[ThemeBox.SelectedIndex]; try { set.Save(); } catch (Exception x) when (Fs.IsIo(x)) { }
            // список сначала закрывается, чтобы не попасть в снимок перехода
            Dispatcher.BeginInvoke(new Action(() => Look.Mode = set.Theme), DispatcherPriority.Background);
        }
    }
}

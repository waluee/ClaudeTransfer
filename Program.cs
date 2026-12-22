using System;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Windows;
using ClaudeTransfer.Core;

namespace ClaudeTransfer
{
    public static class Program
    {
        [STAThread]
        public static void Main(string[] args)
        {
            // Newtonsoft.Json лежит внутри exe
            AppDomain.CurrentDomain.AssemblyResolve += (_, e) =>
            {
                if (new AssemblyName(e.Name).Name != "Newtonsoft.Json") return null;
                using (var s = Assembly.GetExecutingAssembly().GetManifestResourceStream("Newtonsoft.Json.dll"))
                using (var m = new MemoryStream()) { s.CopyTo(m); return Assembly.Load(m.ToArray()); }
            };
            Run(args);
        }

        // Отдельный метод: типы ядра загружаются уже после подключения обработчика
        static void Run(string[] args)
        {
            string home = null, save = null, open = null, site = null; bool tray = false;
            for (int i = 0; i < args.Length; i++)
                if (args[i] == "--home" && i + 1 < args.Length) home = args[++i]; // другой профиль — для проверки программы
                else if (args[i] == "--save" && i + 1 < args.Length) save = args[++i]; // то же: сохранить без диалога
                else if (args[i] == "--google" && i + 1 < args.Length) site = args[++i];
                else if (args[i] == "--tray") tray = true; // запуск вместе с Windows: только значок возле часов
                else if (File.Exists(args[i])) open = args[i];
            if (home != null) GoogleDrive.TestSite = site;
            // Программа может работать в фоне: повторный запуск открывает её окно, а не вторую копию
            var name = "AITransfer-" + (home == null ? "main" : Math.Abs(Path.GetFullPath(home).ToLowerInvariant().GetHashCode()).ToString());
            using (var one = new Mutex(true, name, out bool first))
            using (var call = new EventWaitHandle(false, EventResetMode.AutoReset, name + "-open"))
            {
                if (!first && open == null && save == null) { if (!tray) call.Set(); return; }
                Start(home, open, save, tray, first, call);
                GC.KeepAlive(one);
            }
        }

        static void Start(string home, string open, string save, bool tray, bool first, EventWaitHandle call)
        {
            var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            app.DispatcherUnhandledException += (_, e) =>
            {
                MessageBox.Show(e.Exception.Message, "AI Transfer", MessageBoxButton.OK, MessageBoxImage.Error);
                e.Handled = true;
            };
            var w = new MainWindow(home, open, save, first);
            w.Closed += (_, e) => app.Shutdown();
            if (first) ThreadPool.RegisterWaitForSingleObject(call, (_, e) => w.Dispatcher.BeginInvoke(new Action(w.Open)), null, -1, false);
            if (tray && !w.InBackground) return; // автоматику выключили, работать в фоне незачем
            if (!tray) w.Show();
            app.Run();
        }
    }
}

using System;
using System.IO;
using System.Reflection;
using System.Windows;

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
            string home = null, save = null, open = null;
            for (int i = 0; i < args.Length; i++)
                if (args[i] == "--home" && i + 1 < args.Length) home = args[++i]; // другой профиль — для проверки программы
                else if (args[i] == "--save" && i + 1 < args.Length) save = args[++i]; // то же: сохранить без диалога
                else if (File.Exists(args[i])) open = args[i];
            var app = new Application();
            app.DispatcherUnhandledException += (_, e) =>
            {
                MessageBox.Show(e.Exception.Message, "Claude Transfer", MessageBoxButton.OK, MessageBoxImage.Error);
                e.Handled = true;
            };
            app.Run(new MainWindow(home, open, save));
        }
    }
}

using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using Microsoft.Win32;

namespace ClaudeTransfer
{
    /// <summary>Светлая или тёмная тема. По умолчанию та же, что у приложений Windows.</summary>
    static class Look
    {
        public static readonly string[] Modes = { "auto", "light", "dark" };
        static string mode = "auto"; static event Action Changed;
        public static string Mode { get => mode; set { value = Array.IndexOf(Modes, value) < 0 ? "auto" : value; if (mode == value) return; mode = value; Dark = Now(); Changed?.Invoke(); } }
        public static bool Dark { get; private set; } = Now();

        static bool Now()
        {
            if (mode != "auto") return mode == "dark";
            try { using (var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize")) return k?.GetValue("AppsUseLightTheme") is int v && v == 0; }
            catch (Exception e) when (Core.Fs.IsIo(e)) { return false; }
        }

        /// <summary>Вызывает paint сейчас и при каждой смене темы. before вызывается до перекраски.</summary>
        public static void Follow(Window w, Action before, Action paint)
        {
            bool shown = Dark = Now();
            void Check() { Dark = Now(); if (Dark == shown) return; before(); shown = Dark; paint(); Caption(w); }
            void User(object s, UserPreferenceChangedEventArgs e) { if (e.Category == UserPreferenceCategory.General) w.Dispatcher.BeginInvoke(new Action(Check)); }
            paint(); w.SourceInitialized += (_, e) => Caption(w); Changed += Check; SystemEvents.UserPreferenceChanged += User;
            w.Closed += (_, e) => { Changed -= Check; SystemEvents.UserPreferenceChanged -= User; };
        }

        static void Caption(Window w)
        {
            var h = new WindowInteropHelper(w).Handle; if (h == IntPtr.Zero) return; int on = Dark ? 1 : 0;
            if (DwmSetWindowAttribute(h, 20, ref on, 4) != 0) DwmSetWindowAttribute(h, 19, ref on, 4); // 19 — старые выпуски Windows 10
        }
        [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr h, int a, ref int v, int n);
    }
}

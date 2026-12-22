using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;

namespace ClaudeTransfer
{
    /// <summary>
    /// Плавный переход силами композитора Windows. Снимок прежнего вида лежит в отдельном прозрачном окне поверх программы
    /// и тает, а сама программа рисует новый вид один раз. На каждом кадре меняется только прозрачность этого окна.
    /// </summary>
    sealed class Fader
    {
        const int Length = 170;
        readonly Window owner;
        IntPtr main, ghost;
        volatile int turn;
        bool waiting;
        int steps; // кадров с начала работы, для замеров

        public Fader(Window w)
        {
            owner = w;
            w.LocationChanged += (_, e) => Stop(); w.SizeChanged += (_, e) => Stop(); w.StateChanged += (_, e) => Stop();
        }

        /// <summary>Вызывать до изменения окна. Все изменения до ближайшей отрисовки входят в один переход.</summary>
        public void Begin()
        {
            if (waiting || !SystemParameters.ClientAreaAnimation || !owner.IsLoaded || !owner.IsVisible || owner.WindowState == WindowState.Minimized) return;
            if (!Snap()) return;
            int my = ++turn; waiting = true;
            owner.Dispatcher.BeginInvoke(new Action(() =>
            {
                waiting = false;
                if (turn == my) new Thread(() => Run(my)) { IsBackground = true }.Start();
            }), DispatcherPriority.Loaded); // после отрисовки нового вида
        }

        void Stop() { if (ghost == IntPtr.Zero) return; turn++; ShowWindow(ghost, 0); }

        void Run(int my)
        {
            DwmFlush();
            var t = Stopwatch.StartNew(); double x;
            while (turn == my && (x = t.ElapsedMilliseconds / (double)Length) < 1)
            {
                var b = new Blend { Alpha = (byte)(255 * (1 - x) * (1 - x)) };
                UpdateLayeredWindow(ghost, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 0, ref b, 2);
                steps++;
                long at = t.ElapsedMilliseconds;
                if (DwmFlush() != 0 || t.ElapsedMilliseconds - at < 2) Thread.Sleep(8); // ждём следующий кадр экрана
            }
            owner.Dispatcher.BeginInvoke(new Action(() => { if (turn == my) ShowWindow(ghost, 0); }), DispatcherPriority.Send);
        }

        bool Snap()
        {
            if (main == IntPtr.Zero) main = new WindowInteropHelper(owner).Handle;
            if (ghost == IntPtr.Zero) // пропускает мышь, не берёт фокус, не видно на панели задач
                ghost = CreateWindowEx(0x80000 | 0x20 | 0x8000000 | 0x80, "Static", null, unchecked((int)0x80000000), 0, 0, 0, 0, main, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
            var at = new Pt();
            if (ghost == IntPtr.Zero || !GetClientRect(main, out var r) || r.R < 1 || r.B < 1 || !ClientToScreen(main, ref at)) return false;
            IntPtr dc = GetDC(main), mem = CreateCompatibleDC(dc), bmp = CreateCompatibleBitmap(dc, r.R, r.B), old = SelectObject(mem, bmp);
            try
            {
                if (!BitBlt(mem, 0, 0, r.R, r.B, dc, 0, 0, 0xCC0020)) return false;
                // Нижние углы окна в Windows 11 скруглены
                SetWindowRgn(ghost, owner.WindowState == WindowState.Normal && Environment.OSVersion.Version.Build >= 22000 ? CreateRoundRectRgn(0, -40, r.R + 1, r.B + 1, 18, 18) : IntPtr.Zero, false);
                var size = new Pt { X = r.R, Y = r.B }; var zero = new Pt(); var b = new Blend { Alpha = 255 };
                if (!UpdateLayeredWindow(ghost, IntPtr.Zero, ref at, ref size, mem, ref zero, 0, ref b, 2)) return false;
                ShowWindow(ghost, 8); // показать, не активируя
                return true;
            }
            finally { SelectObject(mem, old); DeleteObject(bmp); DeleteDC(mem); ReleaseDC(main, dc); }
        }

        struct Pt { public int X, Y; }
        struct Rc { public int L, T, R, B; }
        [StructLayout(LayoutKind.Sequential, Pack = 1)] struct Blend { public byte Op, Flags, Alpha, Format; }
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr CreateWindowEx(int ex, string cls, string name, int style, int x, int y, int w, int h, IntPtr parent, IntPtr menu, IntPtr inst, IntPtr p);
        [DllImport("user32.dll")] static extern bool ShowWindow(IntPtr h, int cmd);
        [DllImport("user32.dll")] static extern bool GetClientRect(IntPtr h, out Rc r);
        [DllImport("user32.dll")] static extern bool ClientToScreen(IntPtr h, ref Pt p);
        [DllImport("user32.dll")] static extern IntPtr GetDC(IntPtr h);
        [DllImport("user32.dll")] static extern int ReleaseDC(IntPtr h, IntPtr dc);
        [DllImport("user32.dll")] static extern int SetWindowRgn(IntPtr h, IntPtr rgn, bool redraw);
        [DllImport("user32.dll")] static extern bool UpdateLayeredWindow(IntPtr h, IntPtr screen, ref Pt at, ref Pt size, IntPtr dc, ref Pt from, int key, ref Blend b, int flags);
        [DllImport("user32.dll")] static extern bool UpdateLayeredWindow(IntPtr h, IntPtr screen, IntPtr at, IntPtr size, IntPtr dc, IntPtr from, int key, ref Blend b, int flags);
        [DllImport("gdi32.dll")] static extern IntPtr CreateCompatibleDC(IntPtr dc);
        [DllImport("gdi32.dll")] static extern IntPtr CreateCompatibleBitmap(IntPtr dc, int w, int h);
        [DllImport("gdi32.dll")] static extern IntPtr SelectObject(IntPtr dc, IntPtr o);
        [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr o);
        [DllImport("gdi32.dll")] static extern bool DeleteDC(IntPtr dc);
        [DllImport("gdi32.dll")] static extern bool BitBlt(IntPtr to, int x, int y, int w, int h, IntPtr from, int fx, int fy, int op);
        [DllImport("gdi32.dll")] static extern IntPtr CreateRoundRectRgn(int l, int t, int r, int b, int w, int h);
        [DllImport("dwmapi.dll")] static extern int DwmFlush();
    }
}

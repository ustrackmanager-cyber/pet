using System;
using System.Diagnostics;
using System.Drawing;

namespace DesktopPet
{
    internal static class Program
    {
        private const string ClassName = "DesktopPetWindowClass";
        private const uint TrayIconId = 1;
        private const IntPtr ExitMenuCommandId = 1001;
        private const int AnimationTimerId = 1;
        private const uint AnimationIntervalMs = 16; // ~60 fps
        private const int ObstacleRescanEveryNTicks = 24; // ~400ms

        // Kept as fields (not locals) so nothing here is GC'd out from under
        // the native window while the message loop is running.
        private static readonly WndProcDelegate WndProcHolder = WndProc;
        private static IntPtr _hwnd;
        private static DibSection? _dib;
        private static PetRenderer? _renderer;
        private static readonly ObstacleScanner Scanner = new();
        private static readonly PetBrain Brain = new();
        private static readonly Stopwatch Clock = new();
        private static double _lastElapsed;
        private static int _tickCounter;
        private static IntPtr _trayIconHandle;

        [STAThread]
        private static void Main()
        {
            if (!Native.SetProcessDpiAwarenessContext(Native.DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2))
            {
                Native.SetProcessDPIAware();
            }

            IntPtr hInstance = Native.GetModuleHandle(null);
            RegisterWindowClass(hInstance);

            int exStyle = Native.WS_EX_LAYERED | Native.WS_EX_TRANSPARENT | Native.WS_EX_TOOLWINDOW
                        | Native.WS_EX_NOACTIVATE | Native.WS_EX_TOPMOST;

            _hwnd = Native.CreateWindowEx(
                exStyle, ClassName, "Desktop Pet", Native.WS_POPUP,
                0, 0, PetRenderer.CanvasWidth, PetRenderer.CanvasHeight,
                IntPtr.Zero, IntPtr.Zero, hInstance, IntPtr.Zero);

            if (_hwnd == IntPtr.Zero)
            {
                return;
            }

            _dib = new DibSection(PetRenderer.CanvasWidth, PetRenderer.CanvasHeight);
            _renderer = new PetRenderer();

            var workArea = GetWorkArea();
            Brain.Initialize(workArea);
            Scanner.Rescan();

            AddTrayIcon(hInstance);
            Native.ShowWindow(_hwnd, Native.SW_SHOWNOACTIVATE);
            Native.SetTimer(_hwnd, (IntPtr)AnimationTimerId, AnimationIntervalMs, IntPtr.Zero);

            Clock.Start();

            while (Native.GetMessage(out MSG msg, IntPtr.Zero, 0, 0))
            {
                Native.TranslateMessage(ref msg);
                Native.DispatchMessage(ref msg);
            }

            _dib?.Dispose();
            _renderer?.Dispose();
        }

        private static void RegisterWindowClass(IntPtr hInstance)
        {
            var wc = new WNDCLASSEX
            {
                cbSize = (uint)System.Runtime.InteropServices.Marshal.SizeOf<WNDCLASSEX>(),
                style = 0,
                lpfnWndProc = WndProcHolder,
                hInstance = hInstance,
                hCursor = IntPtr.Zero,
                hbrBackground = IntPtr.Zero,
                lpszClassName = ClassName,
            };
            Native.RegisterClassEx(ref wc);
        }

        private static WRect GetWorkArea()
        {
            var rect = new RECT();
            Native.SystemParametersInfo(Native.SPI_GETWORKAREA, 0, ref rect, 0);
            return new WRect(rect.Left, rect.Top, rect.Right, rect.Bottom);
        }

        private static void AddTrayIcon(IntPtr hInstance)
        {
            _trayIconHandle = BuildTrayIconHandle();

            var data = new NOTIFYICONDATA
            {
                cbSize = (uint)System.Runtime.InteropServices.Marshal.SizeOf<NOTIFYICONDATA>(),
                hWnd = _hwnd,
                uID = TrayIconId,
                uFlags = Native.NIF_MESSAGE | Native.NIF_ICON | Native.NIF_TIP,
                uCallbackMessage = Native.WM_TRAYCALLBACK,
                hIcon = _trayIconHandle,
                szTip = "Desktop Pet",
            };
            Native.Shell_NotifyIcon(Native.NIM_ADD, ref data);
        }

        private static IntPtr BuildTrayIconHandle()
        {
            try
            {
                using var full = new Bitmap(
                    System.Reflection.Assembly.GetExecutingAssembly()
                        .GetManifestResourceStream(FindSpriteResourceName())!);
                using var small = new Bitmap(full, new Size(32, 32));
                return small.GetHicon();
            }
            catch
            {
                return Native.LoadIcon(IntPtr.Zero, Native.IDI_APPLICATION);
            }
        }

        private static string FindSpriteResourceName()
        {
            var asm = System.Reflection.Assembly.GetExecutingAssembly();
            foreach (var n in asm.GetManifestResourceNames())
            {
                if (n.EndsWith("pet_face.png", StringComparison.OrdinalIgnoreCase)) return n;
            }
            throw new System.IO.FileNotFoundException("pet_face.png resource not found.");
        }

        private static void RemoveTrayIcon()
        {
            var data = new NOTIFYICONDATA
            {
                cbSize = (uint)System.Runtime.InteropServices.Marshal.SizeOf<NOTIFYICONDATA>(),
                hWnd = _hwnd,
                uID = TrayIconId,
            };
            Native.Shell_NotifyIcon(Native.NIM_DELETE, ref data);
            if (_trayIconHandle != IntPtr.Zero)
            {
                Native.DestroyIcon(_trayIconHandle);
            }
        }

        private static void Tick()
        {
            if (_dib is null || _renderer is null) return;

            double elapsed = Clock.Elapsed.TotalSeconds;
            double dt = Math.Min(0.05, Math.Max(0, elapsed - _lastElapsed));
            _lastElapsed = elapsed;

            _tickCounter++;
            if (_tickCounter % ObstacleRescanEveryNTicks == 0)
            {
                Scanner.Rescan();
            }

            var workArea = GetWorkArea();
            if (dt > 0)
            {
                Brain.Update(dt, workArea, Scanner.Obstacles);
            }

            _renderer.RenderFrame(_dib.Bitmap, Brain.GaitPhase, Brain.GaitStrength, Brain.TiltDegrees, Brain.FacingRight,
                Brain.Activity, Brain.ActivityPhase, Brain.Food);
            Present();
        }

        private static void Present()
        {
            if (_dib is null) return;

            int x = (int)Math.Round(Brain.X - PetRenderer.CanvasWidth / 2.0);
            int y = (int)Math.Round(Brain.Y - PetRenderer.GroundY);

            var dst = new POINT { X = x, Y = y };
            var src = new POINT { X = 0, Y = 0 };
            var size = new SIZE { cx = PetRenderer.CanvasWidth, cy = PetRenderer.CanvasHeight };
            var blend = new BLENDFUNCTION
            {
                BlendOp = Native.AC_SRC_OVER,
                BlendFlags = 0,
                SourceConstantAlpha = 255,
                AlphaFormat = Native.AC_SRC_ALPHA,
            };

            IntPtr screenDc = Native.GetDC(IntPtr.Zero);
            Native.UpdateLayeredWindow(_hwnd, screenDc, ref dst, ref size, _dib.MemoryDc, ref src, 0, ref blend, Native.ULW_ALPHA);
            Native.ReleaseDC(IntPtr.Zero, screenDc);
        }

        private static void ShowTrayMenu()
        {
            Native.GetCursorPos(out POINT pt);
            IntPtr menu = Native.CreatePopupMenu();
            Native.AppendMenu(menu, Native.MF_STRING, ExitMenuCommandId, "Exit");
            Native.SetForegroundWindow(_hwnd);
            int cmd = Native.TrackPopupMenu(menu, Native.TPM_RIGHTBUTTON | Native.TPM_RETURNCMD, pt.X, pt.Y, 0, _hwnd, IntPtr.Zero);
            Native.DestroyMenu(menu);

            if (cmd == (int)ExitMenuCommandId)
            {
                Native.DestroyWindow(_hwnd);
            }
        }

        private static IntPtr WndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
        {
            switch (msg)
            {
                case Native.WM_TIMER:
                    if (wParam == (IntPtr)AnimationTimerId) Tick();
                    return IntPtr.Zero;

                case Native.WM_TRAYCALLBACK:
                    uint mouseMsg = (uint)lParam.ToInt64();
                    if (mouseMsg == Native.WM_RBUTTONUP || mouseMsg == Native.WM_LBUTTONUP)
                    {
                        ShowTrayMenu();
                    }
                    return IntPtr.Zero;

                case Native.WM_DESTROY:
                    Native.KillTimer(hWnd, (IntPtr)AnimationTimerId);
                    RemoveTrayIcon();
                    Native.PostQuitMessage(0);
                    return IntPtr.Zero;

                default:
                    return Native.DefWindowProc(hWnd, msg, wParam, lParam);
            }
        }
    }
}

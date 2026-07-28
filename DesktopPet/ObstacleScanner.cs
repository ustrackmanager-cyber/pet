using System;
using System.Collections.Generic;
using System.Diagnostics;

namespace DesktopPet
{
    /// Periodically enumerates top-level windows to build a list of obstacle
    /// rectangles (physical screen pixels -- the process is marked per-monitor
    /// DPI aware, so these line up directly with GetCursorPos/SetWindowPos)
    /// that the pet can stand on, climb along, or bump into. Cheap enough to
    /// run on a slow timer since windows don't move every frame.
    internal sealed class ObstacleScanner
    {
        private readonly uint _ownProcessId;

        public List<WRect> Obstacles { get; private set; } = new();

        public ObstacleScanner()
        {
            _ownProcessId = (uint)Process.GetCurrentProcess().Id;
        }

        public void Rescan()
        {
            var found = new List<WRect>();

            Native.EnumWindows((hWnd, _) =>
            {
                if (!Native.IsWindowVisible(hWnd)) return true;
                if (Native.IsIconic(hWnd)) return true;

                Native.GetWindowThreadProcessId(hWnd, out uint pid);
                if (pid == _ownProcessId) return true;

                int exStyle = Native.GetWindowLong(hWnd, Native.GWL_EXSTYLE);
                bool isToolWindow = (exStyle & Native.WS_EX_TOOLWINDOW) != 0;
                bool isAppWindow = (exStyle & Native.WS_EX_APPWINDOW) != 0;
                if (isToolWindow && !isAppWindow) return true;

                if (Native.GetWindowTextLength(hWnd) == 0) return true;

                if (Native.DwmGetWindowAttribute(hWnd, Native.DWMWA_CLOAKED, out int cloaked, sizeof(int)) == 0
                    && cloaked != 0)
                {
                    return true;
                }

                if (!Native.GetWindowRect(hWnd, out RECT r)) return true;

                double width = r.Right - r.Left;
                double height = r.Bottom - r.Top;
                if (width < 40 || height < 24) return true;

                found.Add(new WRect(r.Left, r.Top, r.Right, r.Bottom));
                return true;
            }, IntPtr.Zero);

            Obstacles = found;
        }
    }
}

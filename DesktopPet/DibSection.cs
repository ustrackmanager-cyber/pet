using System;
using System.Drawing;
using System.Drawing.Imaging;

namespace DesktopPet
{
    /// A GDI memory DC backed by a top-down 32bpp DIB section, wrapped as a
    /// System.Drawing.Bitmap so PetRenderer can draw into it with normal
    /// GDI+ calls. Because the managed Bitmap points at the *same* memory
    /// GDI owns, the resulting HBITMAP can be handed straight to
    /// UpdateLayeredWindow with no copy and no alpha loss -- the standard
    /// technique for a per-pixel-alpha-blended borderless window.
    internal sealed class DibSection : IDisposable
    {
        public IntPtr MemoryDc { get; }
        public Bitmap Bitmap { get; }

        private readonly IntPtr _hBitmap;
        private readonly IntPtr _oldBitmap;
        private readonly IntPtr _screenDc;

        public DibSection(int width, int height)
        {
            _screenDc = Native.GetDC(IntPtr.Zero);
            MemoryDc = Native.CreateCompatibleDC(_screenDc);

            var bmi = new BITMAPINFO
            {
                bmiHeader = new BITMAPINFOHEADER
                {
                    biSize = (uint)System.Runtime.InteropServices.Marshal.SizeOf<BITMAPINFOHEADER>(),
                    biWidth = width,
                    biHeight = -height, // negative => top-down DIB
                    biPlanes = 1,
                    biBitCount = 32,
                    biCompression = 0, // BI_RGB
                },
            };

            _hBitmap = Native.CreateDIBSection(_screenDc, ref bmi, Native.DIB_RGB_COLORS, out IntPtr bits, IntPtr.Zero, 0);
            if (_hBitmap == IntPtr.Zero || bits == IntPtr.Zero)
            {
                throw new InvalidOperationException("CreateDIBSection failed.");
            }

            _oldBitmap = Native.SelectObject(MemoryDc, _hBitmap);
            Bitmap = new Bitmap(width, height, width * 4, PixelFormat.Format32bppArgb, bits);
        }

        public void Dispose()
        {
            Bitmap.Dispose();
            Native.SelectObject(MemoryDc, _oldBitmap);
            Native.DeleteObject(_hBitmap);
            Native.DeleteDC(MemoryDc);
            Native.ReleaseDC(IntPtr.Zero, _screenDc);
        }
    }
}

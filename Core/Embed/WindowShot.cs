using System;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Vigie.Core.Embed
{
    /// <summary>
    /// Aperçu d'une fenêtre ouverte, pour la reconnaître dans le catalogue avant de l'incruster. PrintWindow demande à la
    /// fenêtre de se dessiner dans une image hors écran : rien ne bouge à l'écran, rien n'est envoyé ailleurs. Une fenêtre
    /// réduite ou qui ne répond plus n'a pas d'aperçu (l'icône prend le relais).
    /// </summary>
    public static class WindowShot
    {
        private const uint PW_RENDERFULLCONTENT = 2;
        private const int DWMWA_EXTENDED_FRAME_BOUNDS = 9;

        [DllImport("user32.dll")] private static extern bool PrintWindow(IntPtr h, IntPtr hdc, uint flags);
        [DllImport("user32.dll")] private static extern bool IsHungAppWindow(IntPtr h);
        [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr h);
        [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr h, IntPtr dc);
        [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr dc);
        [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleBitmap(IntPtr dc, int w, int h);
        [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);
        [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr obj);
        [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr dc);
        [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr h, int attr, out WinApi.RECT value, int size);

        /// <summary>Aperçu réduit à <paramref name="width"/> pixels de large, ou null. Ne bloque jamais plus de 1,5 s.</summary>
        public static async Task<ImageSource> CaptureAsync(IntPtr h, int width)
        {
            var job = Task.Run(() => Capture(h, width));
            var done = await Task.WhenAny(job, Task.Delay(1500)).ConfigureAwait(true);
            return done == job && job.Status == TaskStatus.RanToCompletion ? job.Result : null;
        }

        private static ImageSource Capture(IntPtr h, int width)
        {
            if (!WinApi.IsWindow(h) || WinApi.IsIconic(h) || IsHungAppWindow(h))
            {
                return null;
            }
            if (!WinApi.GetWindowRect(h, out var r))
            {
                return null;
            }
            int w = r.Right - r.Left, ht = r.Bottom - r.Top;
            if (w < 40 || ht < 40 || w > 16000 || ht > 16000)
            {
                return null;
            }

            IntPtr screen = GetDC(IntPtr.Zero), mem = IntPtr.Zero, bmp = IntPtr.Zero, old = IntPtr.Zero;
            try
            {
                mem = CreateCompatibleDC(screen);
                bmp = CreateCompatibleBitmap(screen, w, ht);
                if (mem == IntPtr.Zero || bmp == IntPtr.Zero)
                {
                    return null;
                }
                old = SelectObject(mem, bmp);
                var ok = PrintWindow(h, mem, PW_RENDERFULLCONTENT);
                SelectObject(mem, old);
                if (!ok)
                {
                    return null;
                }

                BitmapSource src = Imaging.CreateBitmapSourceFromHBitmap(bmp, IntPtr.Zero, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
                // Sans les bordures invisibles de Windows 10/11 (zone de redimensionnement transparente autour du cadre).
                if (DwmGetWindowAttribute(h, DWMWA_EXTENDED_FRAME_BOUNDS, out var f, Marshal.SizeOf(typeof(WinApi.RECT))) == 0)
                {
                    var crop = new Int32Rect(Math.Max(0, f.Left - r.Left), Math.Max(0, f.Top - r.Top), 0, 0);
                    crop.Width = Math.Min(f.Right - f.Left, w - crop.X);
                    crop.Height = Math.Min(f.Bottom - f.Top, ht - crop.Y);
                    if (crop.Width > 20 && crop.Height > 20 && (crop.Width != w || crop.Height != ht))
                    {
                        src = new CroppedBitmap(src, crop);
                    }
                }
                var scale = Math.Min(1.0, (double)width / src.PixelWidth);
                if (scale < 1)
                {
                    src = new TransformedBitmap(src, new ScaleTransform(scale, scale));
                }
                var copy = new WriteableBitmap(src);
                copy.Freeze();
                return copy;
            }
            catch
            {
                return null;
            }
            finally
            {
                if (bmp != IntPtr.Zero)
                {
                    DeleteObject(bmp);
                }
                if (mem != IntPtr.Zero)
                {
                    DeleteDC(mem);
                }
                ReleaseDC(IntPtr.Zero, screen);
            }
        }
    }
}

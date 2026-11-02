using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Vigie.Views;

namespace Vigie.Core
{
    /// <summary>
    /// Banc d'essai visuel : « Vigie.exe --shots=dossier [--theme=id] » parcourt chaque page,
    /// en écrit une capture PNG puis quitte. Sert à valider l'interface sans intervention humaine.
    /// </summary>
    public static class ShotMode
    {
        public static void RunIfAsked(string[] args, MainWindow win)
        {
            var arg = args.FirstOrDefault(a => a.StartsWith("--shots=", StringComparison.OrdinalIgnoreCase));
            if (arg == null) return;
            _ = Run(arg.Substring(8), args, win);
        }

        private static async Task Run(string dir, string[] args, MainWindow win)
        {
            Directory.CreateDirectory(dir);
            var theme = args.FirstOrDefault(a => a.StartsWith("--theme=", StringComparison.OrdinalIgnoreCase));
            if (theme != null) ThemeManager.Apply(theme.Substring(8));
            var only = args.FirstOrDefault(a => a.StartsWith("--only=", StringComparison.OrdinalIgnoreCase))?.Substring(7).Split(',');
            // --wait=<secondes> : pour une page qui lit des machines lentes à répondre (Docker, SSH).
            var wait = int.TryParse(args.FirstOrDefault(a => a.StartsWith("--wait=", StringComparison.OrdinalIgnoreCase))?.Substring(7), out var w) ? Math.Max(1, Math.Min(60, w)) * 1000 : 3500;

            await Task.Delay(2500);
            foreach (var m in Nav.Modules.Where(m => only == null || only.Contains(m.Id)))
            {
                Nav.Go(m.Id);
                await Task.Delay(wait);
                Save(win, Path.Combine(dir, ThemeManager.Current.Id + "-" + m.Id + ".png"));
            }
            if (args.Any(a => a.Equals("--smoke", StringComparison.OrdinalIgnoreCase)))
                await Smoke(dir, win);
            File.WriteAllText(Path.Combine(dir, "journal.txt"), Journal.ExportText());
            Application.Current.Shutdown();
        }

        /// <summary>Exerce la palette, la Boîte noire et les dialogues avec une action en lecture seule.</summary>
        private static async Task Smoke(string dir, MainWindow win)
        {
            Nav.Go("home");
            win.OpenPalette();
            win.PaletteInput.Text = "ipconfig";
            await Task.Delay(500);
            Save(win, Path.Combine(dir, "smoke-palette.png"));
            win.RunPaletteSelection();
            await Task.Delay(2500);
            Save(win, Path.Combine(dir, "smoke-blackbox.png"));
            var answer = Dlg.Confirm("Essai de dialogue", "Dialogue intégré, thème respecté.", "Compris", Risk.Danger);
            await Task.Delay(400);
            Save(win, Path.Combine(dir, "smoke-dialog.png"));
            win.DlgCancel.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            await answer;
        }

        private static void Save(Window win, string path)
        {
            var root = (FrameworkElement)win.Content;
            var dpi = VisualTreeHelper.GetDpi(win);
            var bmp = new RenderTargetBitmap((int)(root.ActualWidth * dpi.DpiScaleX), (int)(root.ActualHeight * dpi.DpiScaleY),
                dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
            bmp.Render(root);
            var enc = new PngBitmapEncoder();
            enc.Frames.Add(BitmapFrame.Create(bmp));
            using var f = File.Create(path);
            enc.Save(f);
        }
    }
}

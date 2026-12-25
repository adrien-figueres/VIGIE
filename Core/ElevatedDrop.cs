using System;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Interop;

namespace Vigie.Core
{
    /// <summary>
    /// Rend le glisser-déposer de fichiers à Vigie élevé. Windows (UIPI) refuse le dépôt OLE de WPF entre l'Explorateur,
    /// non élevé, et une fenêtre administrateur. Le vieux dépôt WM_DROPFILES passe, à condition de retirer la cible OLE
    /// et d'ouvrir ses trois messages au niveau d'intégrité inférieur.
    ///
    /// Sécurité : un processus non élevé peut donc nous désigner un chemin. Seuls des chemins existants sont transmis,
    /// et ils ne servent qu'à des analyses en lecture : rien de déposé n'est jamais exécuté ni modifié.
    /// </summary>
    public static class ElevatedDrop
    {
        private const int WmDropFiles = 0x0233, WmCopyData = 0x004A, WmCopyGlobalData = 0x0049;
        private const uint MsgFltAllow = 1, QueryCount = 0xFFFFFFFF;
        private const int MaxPath = 32768;

        public static void Attach(Window window, Action<string> dropped)
        {
            if (!Elevation.IsAdmin)
            {
                return;
            }
            var hwnd = new WindowInteropHelper(window).Handle;
            foreach (var m in new[] { WmDropFiles, WmCopyData, WmCopyGlobalData })
            {
                ChangeWindowMessageFilterEx(hwnd, m, MsgFltAllow, IntPtr.Zero);
            }
            RevokeDragDrop(hwnd);
            DragAcceptFiles(hwnd, true);

            HwndSource.FromHwnd(hwnd).AddHook((IntPtr h, int msg, IntPtr wParam, IntPtr lParam, ref bool handled) =>
            {
                if (msg != WmDropFiles)
                {
                    return IntPtr.Zero;
                }
                handled = true;
                var path = First(wParam);
                // Hors du message : l'analyse ouvre des dialogues et ne doit pas tenir l'Explorateur en attente.
                if (path != null)
                {
                    window.Dispatcher.BeginInvoke(new Action(() => dropped(path)));
                }
                return IntPtr.Zero;
            });
        }

        /// <summary>Le premier élément du dépôt, comme le dépôt WPF. Null si le chemin n'existe pas.</summary>
        private static string First(IntPtr drop)
        {
            try
            {
                if (DragQueryFile(drop, QueryCount, null, 0) == 0)
                {
                    return null;
                }
                var b = new StringBuilder(MaxPath);
                if (DragQueryFile(drop, 0, b, (uint)b.Capacity) == 0)
                {
                    return null;
                }
                var p = b.ToString();
                return System.IO.File.Exists(p) || System.IO.Directory.Exists(p) ? p : null;
            }
            finally
            {
                DragFinish(drop);
            }
        }

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool ChangeWindowMessageFilterEx(IntPtr hwnd, int message, uint action, IntPtr changeInfo);

        [DllImport("ole32.dll")]
        private static extern int RevokeDragDrop(IntPtr hwnd);

        [DllImport("shell32.dll")]
        private static extern void DragAcceptFiles(IntPtr hwnd, bool accept);

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        private static extern uint DragQueryFile(IntPtr drop, uint index, StringBuilder file, uint count);

        [DllImport("shell32.dll")]
        private static extern void DragFinish(IntPtr drop);
    }
}

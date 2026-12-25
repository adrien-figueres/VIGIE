using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace Vigie.Core.Embed
{
    /// <summary>Fenêtre de premier niveau d'une autre application, telle que la barre des tâches la montrerait.</summary>
    public sealed class TopWindow
    {
        public IntPtr Handle;
        public int Pid;
        public string Title, ClassName, ExePath;
        public string ExeName => string.IsNullOrEmpty(ExePath) ? "" : System.IO.Path.GetFileName(ExePath);
        /// <summary>Application du Store (UWP) : sa fenêtre visible appartient à ApplicationFrameHost et refuse d'être incrustée.</summary>
        public bool Packaged => ClassName == "ApplicationFrameWindow" || ClassName == "Windows.UI.Core.CoreWindow";
    }

    /// <summary>Appels Win32 de l'incrustation, et énumération des fenêtres qu'un utilisateur reconnaîtrait.</summary>
    internal static class WinApi
    {
        public const int GWL_STYLE = -16, GWL_EXSTYLE = -20;
        public const long WS_CHILD = 0x40000000, WS_POPUP = 0x80000000, WS_CAPTION = 0x00C00000, WS_THICKFRAME = 0x00040000,
            WS_SYSMENU = 0x00080000, WS_MINIMIZEBOX = 0x00020000, WS_MAXIMIZEBOX = 0x00010000, WS_VISIBLE = 0x10000000,
            WS_CLIPCHILDREN = 0x02000000, WS_CLIPSIBLINGS = 0x04000000, WS_MAXIMIZE = 0x01000000, WS_MINIMIZE = 0x20000000;
        public const long WS_EX_APPWINDOW = 0x00040000, WS_EX_TOOLWINDOW = 0x00000080, WS_EX_DLGMODALFRAME = 0x00000001,
            WS_EX_WINDOWEDGE = 0x00000100, WS_EX_CLIENTEDGE = 0x00000200, WS_EX_STATICEDGE = 0x00020000, WS_EX_NOACTIVATE = 0x08000000,
            WS_EX_TOPMOST = 0x00000008;
        public const int SW_HIDE = 0, SW_SHOWNORMAL = 1, SW_SHOW = 5, SW_RESTORE = 9;
        public const uint SWP_NOSIZE = 0x1, SWP_NOMOVE = 0x2, SWP_NOZORDER = 0x4, SWP_NOACTIVATE = 0x10, SWP_FRAMECHANGED = 0x20, SWP_SHOWWINDOW = 0x40;
        public const uint WM_CLOSE = 0x0010;
        public const uint GW_OWNER = 4;
        private const int DWMWA_CLOAKED = 14;

        [StructLayout(LayoutKind.Sequential)]
        public struct RECT
        {
            public int Left, Top, Right, Bottom;
        }

        public delegate bool EnumProc(IntPtr hWnd, IntPtr lParam);

        [DllImport("user32.dll")] public static extern bool EnumWindows(EnumProc cb, IntPtr lParam);
        [DllImport("user32.dll")] public static extern bool IsWindow(IntPtr h);
        [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr h);
        [DllImport("user32.dll")] public static extern bool IsIconic(IntPtr h);
        [DllImport("user32.dll")] public static extern IntPtr GetWindow(IntPtr h, uint cmd);
        [DllImport("user32.dll")] public static extern IntPtr GetParent(IntPtr h);
        [DllImport("user32.dll", SetLastError = true)] public static extern IntPtr SetParent(IntPtr child, IntPtr parent);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetWindowText(IntPtr h, StringBuilder sb, int max);
        [DllImport("user32.dll")] public static extern int GetWindowTextLength(IntPtr h);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetClassName(IntPtr h, StringBuilder sb, int max);
        [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr h, out int pid);
        [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RECT r);
        [DllImport("user32.dll")] public static extern bool GetClientRect(IntPtr h, out RECT r);
        [DllImport("user32.dll")] public static extern bool MoveWindow(IntPtr h, int x, int y, int w, int hgt, bool repaint);
        [DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int w, int hgt, uint flags);
        [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr h, int cmd);
        [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
        [DllImport("user32.dll")] public static extern IntPtr SetFocus(IntPtr h);
        [DllImport("user32.dll")] public static extern bool PostMessage(IntPtr h, uint msg, IntPtr w, IntPtr l);
        [DllImport("user32.dll")] public static extern bool DestroyWindow(IntPtr h);
        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern IntPtr CreateWindowEx(int exStyle, string cls, string name, int style, int x, int y, int w, int h, IntPtr parent, IntPtr menu, IntPtr inst, IntPtr param);
        [DllImport("user32.dll")] public static extern IntPtr SetThreadDpiHostingBehavior(IntPtr value);
        [DllImport("user32.dll", SetLastError = true)] public static extern bool AttachThreadInput(uint attach, uint to, bool on);
        [DllImport("user32.dll")] public static extern IntPtr GetFocus();
        [DllImport("user32.dll")] public static extern bool IsChild(IntPtr parent, IntPtr child);
        [DllImport("kernel32.dll")] public static extern uint GetCurrentThreadId();

        [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] private static extern IntPtr GetWindowLongPtr64(IntPtr h, int i);
        [DllImport("user32.dll", EntryPoint = "GetWindowLongW")] private static extern IntPtr GetWindowLong32(IntPtr h, int i);
        [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")] private static extern IntPtr SetWindowLongPtr64(IntPtr h, int i, IntPtr v);
        [DllImport("user32.dll", EntryPoint = "SetWindowLongW")] private static extern IntPtr SetWindowLong32(IntPtr h, int i, IntPtr v);

        [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr h, int attr, out int value, int size);
        [DllImport("kernel32.dll")] private static extern IntPtr OpenProcess(int access, bool inherit, int pid);
        [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr h);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern bool QueryFullProcessImageName(IntPtr h, int flags, StringBuilder sb, ref int size);

        public static long GetLong(IntPtr h, int i) => (IntPtr.Size == 8 ? GetWindowLongPtr64(h, i) : GetWindowLong32(h, i)).ToInt64();
        public static void SetLong(IntPtr h, int i, long v)
        {
            if (IntPtr.Size == 8)
            {
                SetWindowLongPtr64(h, i, new IntPtr(v));
            }
            else
            {
                SetWindowLong32(h, i, new IntPtr(unchecked((int)v)));
            }
        }

        public static string Text(IntPtr h)
        {
            var n = GetWindowTextLength(h);
            if (n <= 0)
            {
                return "";
            }
            var sb = new StringBuilder(n + 1);
            GetWindowText(h, sb, sb.Capacity);
            return sb.ToString();
        }

        public static string Class(IntPtr h)
        {
            var sb = new StringBuilder(256);
            GetClassName(h, sb, sb.Capacity);
            return sb.ToString();
        }

        /// <summary>Chemin de l'exécutable d'un processus, lisible même d'un processus élevé, sans droits particuliers.</summary>
        public static string ImagePath(int pid)
        {
            var p = OpenProcess(0x1000 /* PROCESS_QUERY_LIMITED_INFORMATION */, false, pid);
            if (p == IntPtr.Zero)
            {
                return null;
            }
            try
            {
                var sb = new StringBuilder(1024);
                var size = sb.Capacity;
                return QueryFullProcessImageName(p, 0, sb, ref size) ? sb.ToString(0, size) : null;
            }
            finally
            {
                CloseHandle(p);
            }
        }

        private static bool Cloaked(IntPtr h) => DwmGetWindowAttribute(h, DWMWA_CLOAKED, out var v, 4) == 0 && v != 0;

        /// <summary>
        /// Fenêtres « Alt+Tab » : visibles, non masquées par le DWM, sans propriétaire, avec un titre, hors fenêtres outils.
        /// Celles de Vigie lui-même sont écartées.
        /// </summary>
        public static List<TopWindow> AppWindows()
        {
            var self = Process.GetCurrentProcess().Id;
            var list = new List<TopWindow>();
            var paths = new Dictionary<int, string>();
            EnumWindows((h, _) =>
            {
                if (!IsWindowVisible(h) || GetWindow(h, GW_OWNER) != IntPtr.Zero || Cloaked(h))
                {
                    return true;
                }
                var ex = GetLong(h, GWL_EXSTYLE);
                if ((ex & WS_EX_TOOLWINDOW) != 0 && (ex & WS_EX_APPWINDOW) == 0)
                {
                    return true;
                }
                var title = Text(h);
                if (title.Length == 0)
                {
                    return true;
                }
                GetWindowThreadProcessId(h, out var pid);
                if (pid == self)
                {
                    return true;
                }
                var cls = Class(h);
                if (cls == "Progman" || cls == "Shell_TrayWnd" || cls == "WorkerW")
                {
                    return true;
                }
                if (!paths.TryGetValue(pid, out var path))
                {
                    paths[pid] = path = ImagePath(pid);
                }
                list.Add(new TopWindow { Handle = h, Pid = pid, Title = title, ClassName = cls, ExePath = path });
                return true;
            }, IntPtr.Zero);
            return list;
        }
    }
}

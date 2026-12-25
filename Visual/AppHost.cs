using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using Vigie.Core.Embed;
using static Vigie.Core.Embed.WinApi;

namespace Vigie.Visual
{
    /// <summary>
    /// Héberge la fenêtre d'une autre application à l'intérieur de Vigie : cadre et barre de titre retirés, fenêtre
    /// rattachée à un conteneur enfant, taille suivie. À la libération, l'application retrouve son cadre et sa place sur le bureau.
    /// Jamais de destruction : fermer Vigie rend chaque fenêtre au bureau, sans perdre le travail en cours.
    /// </summary>
    public sealed class AppHost : HwndHost
    {
        private static readonly HashSet<AppHost> Live = new HashSet<AppHost>();
        private readonly DispatcherTimer _watch = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        private IntPtr _box;
        private long _style, _ex;
        private RECT _rect;
        private bool _attached, _wasMax;
        private uint _uiThread, _appThread;
        private IntPtr _lastFocus;

        public TopWindow Target { get; }

        /// <summary>L'application a fermé sa fenêtre (ou s'est arrêtée) : l'onglet n'a plus rien à montrer.</summary>
        public event Action Lost;

        /// <summary>Windows a refusé le rattachement, avec la raison à montrer.</summary>
        public event Action<string> Failed;

        /// <summary>Le titre de la fenêtre a changé (document ouvert, page visitée).</summary>
        public event Action<string> TitleChanged;

        public bool Attached => _attached;

        public AppHost(TopWindow target)
        {
            Target = target;
            _watch.Tick += (s, e) => Watch();
        }

        protected override HandleRef BuildWindowCore(HandleRef parent)
        {
            // Une application d'une autre sensibilité DPI peut alors être hébergée sans que Windows refuse le rattachement.
            var old = IntPtr.Zero;
            try
            {
                old = SetThreadDpiHostingBehavior(new IntPtr(1));
            }
            catch (EntryPointNotFoundException) { }
            _box = CreateWindowEx(0, "static", "", (int)(WS_CHILD | WS_VISIBLE | WS_CLIPCHILDREN | WS_CLIPSIBLINGS), 0, 0, 100, 100, parent.Handle, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
            try
            {
                SetThreadDpiHostingBehavior(old);
            }
            catch (EntryPointNotFoundException) { }
            Attach();
            return new HandleRef(this, _box);
        }

        protected override void DestroyWindowCore(HandleRef hwnd)
        {
            // Rendre la fenêtre avant de détruire le conteneur : sinon Windows détruirait aussi la fenêtre de l'application.
            Release();
            DestroyWindow(hwnd.Handle);
            _box = IntPtr.Zero;
        }

        private void Attach()
        {
            var h = Target.Handle;
            if (!IsWindow(h))
            {
                Report("La fenêtre s'est fermée avant d'être incrustée.");
                return;
            }
            _style = GetLong(h, GWL_STYLE);
            _ex = GetLong(h, GWL_EXSTYLE);
            _wasMax = (_style & WS_MAXIMIZE) != 0;
            if (IsIconic(h) || _wasMax)
            {
                ShowWindow(h, SW_RESTORE);
            }
            GetWindowRect(h, out _rect);

            var style = (_style & ~(WS_POPUP | WS_CAPTION | WS_THICKFRAME | WS_SYSMENU | WS_MINIMIZEBOX | WS_MAXIMIZEBOX | WS_MAXIMIZE | WS_MINIMIZE)) | WS_CHILD | WS_VISIBLE;
            var ex = _ex & ~(WS_EX_APPWINDOW | WS_EX_DLGMODALFRAME | WS_EX_WINDOWEDGE | WS_EX_CLIENTEDGE | WS_EX_STATICEDGE | WS_EX_TOPMOST | 0x4 /* WS_EX_NOPARENTNOTIFY : on veut savoir quand on clique dedans */);
            SetLong(h, GWL_STYLE, style);
            SetLong(h, GWL_EXSTYLE, ex);
            if (SetParent(h, _box) == IntPtr.Zero)
            {
                var err = Marshal.GetLastWin32Error();
                SetLong(h, GWL_STYLE, _style);
                SetLong(h, GWL_EXSTYLE, _ex);
                SetWindowPos(h, IntPtr.Zero, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOZORDER | SWP_FRAMECHANGED);
                Report(err == 5
                    ? "Windows refuse : l'application tourne avec plus de droits que Vigie. Relancez Vigie en administrateur pour l'incruster."
                    : "Windows refuse le rattachement (erreur " + err + ").");
                return;
            }
            _attached = true;
            lock (Live)
            {
                Live.Add(this);
            }
            // Sans file d'entrée commune, le clavier reste à Vigie : la fenêtre incrustée s'affiche mais refuse toute saisie.
            _uiThread = GetCurrentThreadId();
            _appThread = GetWindowThreadProcessId(h, out _);
            if (_appThread != 0 && _appThread != _uiThread && !AttachThreadInput(_uiThread, _appThread, true))
            {
                Core.Journal.Note("Clavier non relié à " + Target.ExeName, "AttachThreadInput refusé (erreur " + Marshal.GetLastWin32Error() + ")", Core.JournalLevel.Warning);
            }
            SetWindowPos(h, IntPtr.Zero, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOZORDER | SWP_FRAMECHANGED | SWP_SHOWWINDOW);
            Fit();
            _watch.Start();
        }

        private void Report(string why) => Dispatcher.BeginInvoke(new Action(() => Failed?.Invoke(why)));

        /// <summary>Rend la fenêtre au bureau, avec son cadre, sa taille et sa position d'origine.</summary>
        public void Release()
        {
            _watch.Stop();
            lock (Live)
            {
                Live.Remove(this);
            }
            if (!_attached)
            {
                return;
            }
            _attached = false;
            Unlink();
            var h = Target.Handle;
            if (!IsWindow(h))
            {
                return;
            }
            SetParent(h, IntPtr.Zero);
            SetLong(h, GWL_STYLE, _style & ~WS_MINIMIZE);
            SetLong(h, GWL_EXSTYLE, _ex);
            SetWindowPos(h, IntPtr.Zero, _rect.Left, _rect.Top, Math.Max(200, _rect.Right - _rect.Left), Math.Max(120, _rect.Bottom - _rect.Top),
                SWP_NOZORDER | SWP_FRAMECHANGED | SWP_SHOWWINDOW);
            ShowWindow(h, _wasMax ? 3 /* SW_MAXIMIZE */ : SW_SHOW);
            SetForegroundWindow(h);
        }

        private void Unlink()
        {
            if (_appThread != 0 && _appThread != _uiThread)
            {
                AttachThreadInput(_uiThread, _appThread, false);
            }
            _appThread = 0;
        }

        /// <summary>Rend le clavier à l'application, au dernier contrôle qui l'avait (zone de texte, document).</summary>
        public void GiveFocus()
        {
            if (!_attached)
            {
                return;
            }
            var to = _lastFocus != IntPtr.Zero && IsWindow(_lastFocus) && IsChild(Target.Handle, _lastFocus) ? _lastFocus : Target.Handle;
            SetFocus(to);
        }

        /// <summary>Demande poliment à l'application de se fermer : elle peut proposer d'enregistrer.</summary>
        public void AskClose()
        {
            if (IsWindow(Target.Handle))
            {
                PostMessage(Target.Handle, WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
            }
        }

        /// <summary>Appelé à la fermeture de Vigie, même sur erreur : aucune fenêtre ne doit partir avec lui.</summary>
        public static void ReleaseAll()
        {
            List<AppHost> all;
            lock (Live)
            {
                all = Live.ToList();
            }
            foreach (var h in all)
            {
                try
                {
                    h.Release();
                }
                catch { }
            }
        }

        protected override void OnWindowPositionChanged(Rect rcBoundingBox)
        {
            base.OnWindowPositionChanged(rcBoundingBox);
            Fit();
        }

        private void Fit()
        {
            if (!_attached || _box == IntPtr.Zero)
            {
                return;
            }
            GetClientRect(_box, out var r);
            MoveWindow(Target.Handle, 0, 0, Math.Max(1, r.Right), Math.Max(1, r.Bottom), true);
        }

        private string _lastTitle;

        private void Watch()
        {
            var h = Target.Handle;
            if (!IsWindow(h) || GetParent(h) != _box)
            {
                // Fermée, ou reprise par l'application elle-même (certaines se recréent) : on rend la main.
                var gone = !IsWindow(h);
                if (gone)
                {
                    _attached = false;
                    Unlink();
                }
                if (!gone)
                {
                    Release();
                }
                _watch.Stop();
                lock (Live)
                {
                    Live.Remove(this);
                }
                Lost?.Invoke();
                return;
            }
            var f = GetFocus();
            if (f == h || (f != IntPtr.Zero && IsChild(h, f)))
            {
                _lastFocus = f;
            }
            var t = Text(h);
            if (t != _lastTitle)
            {
                _lastTitle = t;
                TitleChanged?.Invoke(t);
            }
        }

        protected override IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            const int WM_SETFOCUS = 0x0007, WM_PARENTNOTIFY = 0x0210, WM_MOUSEACTIVATE = 0x0021;
            // Le conteneur reçoit le focus quand on tabule ou qu'on clique sur l'onglet : il le passe à l'application.
            if (msg == WM_SETFOCUS && _attached)
            {
                GiveFocus();
                handled = true;
                return IntPtr.Zero;
            }
            // Clic dans l'application : WPF vient de reprendre le clavier en activant Vigie, on le lui rend.
            if (msg == WM_PARENTNOTIFY && _attached)
            {
                var ev = wParam.ToInt64() & 0xFFFF;
                if (ev == 0x0201 || ev == 0x0204 || ev == 0x0207)
                {
                    var f = GetFocus();
                    if (f != Target.Handle && !IsChild(Target.Handle, f))
                    {
                        GiveFocus();
                    }
                }
            }
            if (msg == WM_MOUSEACTIVATE && _attached)
            {
                handled = true;
                return new IntPtr(1); /* MA_ACTIVATE */
            }
            return base.WndProc(hwnd, msg, wParam, lParam, ref handled);
        }

        protected override void Dispose(bool disposing)
        {
            Release();
            base.Dispose(disposing);
        }
    }
}

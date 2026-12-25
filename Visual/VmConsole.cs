using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Forms;
using System.Windows.Forms.Integration;
using System.Windows.Threading;
using Vigie.Core.Virt;

namespace Vigie.Visual
{
    /// <summary>Événements du contrôle RDP. Les numéros viennent de la bibliothèque de types de mstscax.dll.</summary>
    [ComVisible(true), Guid("336D5562-EFA8-482E-8CB3-C5C0FC7A7DB6"), InterfaceType(ComInterfaceType.InterfaceIsIDispatch)]
    public interface IRdpEvents
    {
        [DispId(1)] void OnConnecting();
        [DispId(2)] void OnConnected();
        [DispId(4)] void OnDisconnected(int reason);
        [DispId(8)] void OnRequestGoFullScreen();
        [DispId(9)] void OnRequestLeaveFullScreen();
        [DispId(10)] void OnFatalError(int code);
        [DispId(11)] void OnWarning(int code);
        [DispId(12)] void OnRemoteDesktopSizeChange(int width, int height);
    }

    [ComImport, Guid("302D8188-0052-4807-806A-362B628F9AC5"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IRdpExtendedSettings
    {
        void PutProperty([MarshalAs(UnmanagedType.BStr)] string name, [In, MarshalAs(UnmanagedType.Struct)] ref object value);
    }

    public enum ConsoleState { Idle, Connecting, Connected, Closing }

    /// <summary>Où l'écran s'affiche : dans le panneau des VM, dans sa propre fenêtre, ou en plein écran.</summary>
    public enum ConsolePlace { Docked, Window, FullScreen }

    /// <summary>
    /// Écran d'une VM Hyper-V : le contrôle ActiveX de bureau à distance, branché sur le service de console local (port 2179).
    /// Piloté par liaison tardive pour ne dépendre d'aucun assemblage généré. Seul localhost est joignable, aucun mot de passe
    /// n'est stocké et, hors session améliorée demandée, aucune redirection n'est ouverte vers la VM.
    ///
    /// Jamais détruit : Dispose sur mstscax fige par moments le fil UI, même session terminée. Le panneau des VM garde donc ses
    /// instances en réserve, une par onglet ouvert, et les réutilise d'une connexion à l'autre jusqu'à la fin du processus.
    /// </summary>
    public sealed class VmConsole : WindowsFormsHost
    {
        private const int ConsolePort = 2179;
        private const string ConsoleService = "Microsoft Virtual Console Service";

        private sealed class RdpControl : AxHost
        {
            public RdpControl() : base("8b918b82-7985-4c24-89df-c33ad2bbfbcd") { } // MsRdpClient9NotSafeForScripting
            public object Ocx => GetOcx();
        }

        [ComVisible(true), ClassInterface(ClassInterfaceType.None)]
        public sealed class Sink : IRdpEvents
        {
            internal VmConsole Owner;
            public void OnConnecting() { }
            public void OnConnected() => Owner.Raise(ConsoleState.Connected, 0);
            public void OnDisconnected(int reason) => Owner.Raise(ConsoleState.Idle, reason);
            // Ctrl+Alt+Pause dans l'écran : hors du rappel, mstscax ne supporte pas d'être déplacé depuis son propre événement.
            public void OnRequestGoFullScreen() => Owner.Dispatcher.BeginInvoke(new Action(Owner.ToggleFullScreen));
            public void OnRequestLeaveFullScreen() => Owner.Dispatcher.BeginInvoke(new Action(Owner.ToggleFullScreen));
            public void OnFatalError(int code) => Owner.Fatal?.Invoke(code);
            public void OnWarning(int code) { }
            public void OnRemoteDesktopSizeChange(int width, int height)
            {
                if (width <= 0 || height <= 0)
                {
                    return;
                }
                Owner._guest = new System.Drawing.Size(width, height);
                Owner.Fit();
            }
        }

        private static readonly string[] Overlays = { "Palette", "DialogHost", "Drawer" };
        private readonly List<UIElement> _overlays = new List<UIElement>();
        private readonly DispatcherTimer _reveal = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(280) }; // fin d'animation du tiroir
        private readonly RdpControl _rdp = new RdpControl();
        private readonly Panel _frame = new Panel { BackColor = System.Drawing.Color.Black };
        private System.Drawing.Size _guest = new System.Drawing.Size(1024, 768); // résolution de démarrage d'une VM
        private AxHost.ConnectionPointCookie _cookie;
        private Guid? _current, _next;
        private bool _enhanced, _nextEnhanced;

        public ConsoleState State { get; private set; }

        /// <summary>Session améliorée en cours ou demandée : presse-papiers RDP partagé avec la VM.</summary>
        public bool Enhanced => _enhanced;

        /// <summary>Écran choisi parmi plusieurs affichés côte à côte : lui seul reprend le clavier après un dialogue.</summary>
        public bool Active { get; set; } = true;

        /// <summary>Nouvel état et, en fin de connexion, code de raison RDP.</summary>
        public event Action<ConsoleState, int> StateChanged;
        public event Action<int> Fatal;

        /// <summary>Le clavier vient d'entrer dans l'écran, par un clic dedans : utile pour suivre l'écran actif d'une mosaïque.</summary>
        public event Action Activated;

        private VmWindow _window;
        private bool _fullFromDock;
        private string _title = "VM";

        public ConsolePlace Place { get; private set; }
        public event Action PlaceChanged;

        /// <summary>La fenêtre détachée demande à revenir dans Vigie : le panneau décide, selon qu'il est affiché ou non.</summary>
        public event Action DockRequested;
        public event Action CtrlAltDelRequested;

        public VmConsole()
        {
            // Le fond et la police WPF ne s'appliquent pas à un contrôle ActiveX.
            PropertyMap.Remove("Background");
            PropertyMap.Remove("FontFamily");
            _frame.Controls.Add(_rdp);
            _frame.Resize += (s, e) => Fit();
            _frame.Enter += (s, e) => Activated?.Invoke();
            Child = _frame;
            _reveal.Tick += (s, e) =>
            {
                _reveal.Stop();
                Reveal();
            };
            Loaded += (s, e) => WatchOverlays(true);
            Unloaded += (s, e) => WatchOverlays(false);
        }

        // ---------- Superposition ----------

        /// <summary>
        /// Une fenêtre native passe toujours devant le WPF : la palette, les dialogues et le tiroir seraient cachés par l'écran de la VM.
        /// On masque donc l'écran le temps qu'ils sont ouverts, sans couper la session.
        /// </summary>
        private void WatchOverlays(bool on)
        {
            foreach (var o in _overlays)
            {
                o.IsVisibleChanged -= OnOverlay;
            }
            _overlays.Clear();
            if (!on)
            {
                return;
            }
            var win = Window.GetWindow(this);
            if (win == null)
            {
                return;
            }
            foreach (var name in Overlays)
            {
                if (win.FindName(name) is UIElement o)
                {
                    o.IsVisibleChanged += OnOverlay;
                    _overlays.Add(o);
                }
            }
            OnOverlay(null, default);
        }

        private void OnOverlay(object s, DependencyPropertyChangedEventArgs e)
        {
            // Détaché, l'écran est dans une autre fenêtre : rien à masquer ici.
            if (Place != ConsolePlace.Docked)
            {
                _reveal.Stop();
                return;
            }
            if (_overlays.Any(o => o.IsVisible))
            {
                _reveal.Stop();
                Visibility = Visibility.Hidden;
            }
            else if (Visibility != Visibility.Visible)
            {
                _reveal.Start();
            }
        }

        private void Reveal()
        {
            if (Place != ConsolePlace.Docked)
            {
                return;
            }
            Visibility = Visibility.Visible;
            TakeKeyboard();
        }

        /// <summary>Un installateur attend une touche dès le démarrage : l'utilisateur ne doit pas avoir à cliquer d'abord.</summary>
        public void TakeKeyboard()
        {
            if (!_rdp.IsHandleCreated)
            {
                return;
            }
            // Détaché : seulement si sa fenêtre est au premier plan, pour ne jamais la faire passer devant celle où l'on tape.
            if (Place != ConsolePlace.Docked)
            {
                if (Form.ActiveForm == _window)
                {
                    _rdp.Focus();
                }
                return;
            }
            // IsVisible tient compte des parents : un écran d'onglet masqué ne doit pas voler le clavier à l'écran affiché.
            if (Active && IsVisible)
            {
                _rdp.Focus();
            }
        }

        // ---------- Fenêtre détachée et plein écran ----------

        /// <summary>
        /// Sort l'écran dans sa propre fenêtre, sur un autre moniteur s'il y en a. Seul le cadre WinForms change de parent natif :
        /// le contrôle RDP garde sa fenêtre et la session continue. La case du panneau, elle, ne bouge pas.
        /// </summary>
        public void Undock(string title)
        {
            _title = title;
            switch (Place)
            {
                case ConsolePlace.Window:
                    _window.Activate();
                    return;
                case ConsolePlace.FullScreen:
                    _window.SetFull(false, null);
                    break;
                default:
                    _window = OpenWindow(NormalBounds(OtherScreen()));
                    _window.Show();
                    break;
            }
            _fullFromDock = false;
            SetPlace(ConsolePlace.Window);
            _window.Activate();
        }

        /// <summary>Plein écran sur le moniteur de la fenêtre qui l'affiche. On en sort par sa barre, en haut de l'écran, ou Ctrl+Alt+Pause.</summary>
        public void EnterFullScreen(string title)
        {
            if (Place == ConsolePlace.FullScreen)
            {
                return;
            }
            if (Place == ConsolePlace.Docked)
            {
                _title = title;
                var screen = MainScreen();
                _window = OpenWindow(NormalBounds(screen));
                _window.SetFull(true, screen);
                _window.Show();
                _fullFromDock = true;
            }
            else
            {
                _window.SetFull(true, Screen.FromControl(_window));
                _fullFromDock = false;
            }
            SetPlace(ConsolePlace.FullScreen);
            _window.Activate();
        }

        public void LeaveFullScreen()
        {
            if (Place != ConsolePlace.FullScreen)
            {
                return;
            }
            if (_fullFromDock)
            {
                Dock();
                return;
            }
            _window.SetFull(false, null);
            SetPlace(ConsolePlace.Window);
        }

        public void ToggleFullScreen()
        {
            if (Place == ConsolePlace.FullScreen)
            {
                LeaveFullScreen();
            }
            else
            {
                EnterFullScreen(_title);
            }
        }

        /// <summary>Remet l'écran dans sa case du panneau et ferme la fenêtre, sans couper la session.</summary>
        public void Dock()
        {
            if (Place == ConsolePlace.Docked)
            {
                return;
            }
            var w = _window;
            _window = null;
            w.Release(_frame); // avant Close, qui détruirait le cadre et le contrôle RDP
            Child = _frame;
            w.CloseNow();
            _fullFromDock = false;
            Visibility = Visibility.Visible;
            SetPlace(ConsolePlace.Docked);
            InvalidateMeasure();
            OnOverlay(null, default);
            Dispatcher.BeginInvoke(new Action(TakeKeyboard), DispatcherPriority.Input);
        }

        private VmWindow OpenWindow(System.Drawing.Rectangle bounds)
        {
            var w = new VmWindow(_title, bounds);
            w.DockRequested += () => DockRequested?.Invoke();
            w.FullScreenRequested += ToggleFullScreen;
            w.CtrlAltDelRequested += () => CtrlAltDelRequested?.Invoke();
            w.Activated += (s, e) => TakeKeyboard();
            // L'hôte WPF reporte sa Visibility sur son enfant WinForms : le cadre est donc retiré avant de replier l'hôte,
            // et rendu visible une fois dans la fenêtre, sinon elle n'affiche que son fond noir.
            Child = null;
            Visibility = Visibility.Collapsed;
            w.Host(_frame);
            _frame.Visible = true;
            _rdp.Visible = true;
            Fit();
            return w;
        }

        private void SetPlace(ConsolePlace p)
        {
            Place = p;
            PlaceChanged?.Invoke();
        }

        private Screen MainScreen()
        {
            var win = Window.GetWindow(this) ?? System.Windows.Application.Current?.MainWindow;
            var h = win == null ? IntPtr.Zero : new System.Windows.Interop.WindowInteropHelper(win).Handle;
            return h == IntPtr.Zero ? Screen.PrimaryScreen : Screen.FromHandle(h);
        }

        /// <summary>Un moniteur autre que celui de Vigie, s'il y en a : c'est la raison d'être de la fenêtre détachée.</summary>
        private Screen OtherScreen()
        {
            var main = MainScreen();
            return Screen.AllScreens.FirstOrDefault(s => s.DeviceName != main.DeviceName) ?? main;
        }

        /// <summary>Taille de l'écran de la VM, réduite pour tenir dans le moniteur, et centrée.</summary>
        private System.Drawing.Rectangle NormalBounds(Screen screen)
        {
            var area = screen.WorkingArea;
            var scale = Math.Min(1.0, Math.Min(area.Width * 0.85 / _guest.Width, area.Height * 0.85 / _guest.Height));
            var w = (int)(_guest.Width * scale) + 16;
            var h = (int)(_guest.Height * scale) + 80; // bordures, titre et barre d'outils
            return new System.Drawing.Rectangle(area.Left + (area.Width - w) / 2, area.Top + (area.Height - h) / 2, w, h);
        }

        // ---------- Session ----------

        private void Raise(ConsoleState s, int reason)
        {
            State = s;
            if (s == ConsoleState.Idle)
            {
                _current = null;
                if (_next is Guid vm)
                {
                    _next = null;
                    var enhanced = _nextEnhanced;
                    // Hors de l'événement : mstscax n'accepte pas de repartir depuis son propre rappel.
                    Dispatcher.BeginInvoke(new Action(() => Connect(vm, enhanced)));
                    return;
                }
            }
            if (s == ConsoleState.Connected)
            {
                TakeKeyboard();
            }
            StateChanged?.Invoke(s, reason);
        }

        /// <summary>Le contrôle suit le format de l'écran de la VM : sinon il comble le reste de gris, couleur que l'on ne peut pas changer.</summary>
        private void Fit()
        {
            var room = _frame.ClientSize;
            if (room.Width <= 0 || room.Height <= 0)
            {
                return;
            }
            var scale = Math.Min((double)room.Width / _guest.Width, (double)room.Height / _guest.Height);
            var w = (int)(_guest.Width * scale);
            var h = (int)(_guest.Height * scale);
            _rdp.SetBounds((room.Width - w) / 2, (room.Height - h) / 2, w, h);
        }

        /// <summary>
        /// Se connecte à cette VM, en quittant d'abord celle affichée. Sans effet si elle l'est déjà dans ce mode.
        /// En session améliorée, l'invité demande son propre compte et seul le presse-papiers est redirigé : ni disque, ni imprimante.
        /// </summary>
        public void Connect(Guid vm, bool enhanced = false)
        {
            if (_current == vm && _enhanced == enhanced && State != ConsoleState.Closing)
            {
                return;
            }
            if (State != ConsoleState.Idle)
            {
                _next = vm;
                _nextEnhanced = enhanced;
                Close();
                return;
            }

            _next = null;
            if (!_rdp.IsHandleCreated)
            {
                _rdp.CreateControl();
            }
            Fit();
            var ocx = _rdp.Ocx;
            _cookie ??= new AxHost.ConnectionPointCookie(ocx, new Sink { Owner = this }, typeof(IRdpEvents));

            Set(ocx, "Server", "localhost");
            var adv = Get(ocx, "AdvancedSettings9");
            Set(adv, "RDPPort", ConsolePort);
            Set(adv, "PCB", enhanced ? vm + ";EnhancedMode=1" : vm.ToString());
            if (enhanced)
            {
                // L'invité ouvre une vraie session RDP : on lui donne la taille choisie ou celle du panneau.
                _guest = SessionTarget();
                Set(ocx, "DesktopWidth", _guest.Width);
                Set(ocx, "DesktopHeight", _guest.Height);
            }
            else
            {
                _guest = new System.Drawing.Size(1024, 768);
            }
            Fit();
            Set(adv, "AuthenticationServiceClass", ConsoleService);
            Set(adv, "AuthenticationLevel", 0u);
            Set(adv, "EnableCredSspSupport", true);
            Set(adv, "NegotiateSecurityLayer", false);
            Set(adv, "SmartSizing", true);
            Set(adv, "DisplayConnectionBar", false);
            Set(adv, "EnableAutoReconnect", false);
            // Ctrl+Alt+Pause demande le plein écran à Vigie, qui le gère elle-même : le contrôle ne doit ni se redimensionner ni changer d'écran.
            try
            {
                Set(adv, "ContainerHandledFullScreen", 1);
            }
            catch (Exception ex) when (ex is TargetInvocationException || ex is MissingMethodException || ex is COMException) { }
            Set(adv, "RedirectDrives", false);
            Set(adv, "RedirectPrinters", false);
            Set(adv, "RedirectPorts", false);
            Set(adv, "RedirectSmartCards", false);
            Set(adv, "RedirectClipboard", enhanced);
            // Sans cela, CredSSP confierait le compte Windows au service de console.
            object yes = true;
            ((IRdpExtendedSettings)ocx).PutProperty("DisableCredentialsDelegation", ref yes);

            _current = vm;
            _enhanced = enhanced;
            State = ConsoleState.Connecting;
            StateChanged?.Invoke(State, 0);
            ocx.GetType().InvokeMember("Connect", BindingFlags.InvokeMethod, null, ocx, null);
        }

        /// <summary>Taille demandée à la session améliorée ; null : celle du panneau.</summary>
        public ScreenSize SessionSize { get; set; }

        private System.Drawing.Size SessionTarget()
        {
            System.Drawing.Size room = _frame.ClientSize;

            if (SessionSize != null)
            {
                return new System.Drawing.Size(SessionSize.Width, SessionSize.Height);
            }
            return new System.Drawing.Size(Even(Math.Max(1024, room.Width)), Even(Math.Max(768, room.Height)));
        }

        /// <summary>
        /// Donne <see cref="SessionSize"/> à la session améliorée en cours, sans la couper. Faux si ce n'est pas possible : session pas
        /// encore ouverte, console de base, ou contrôle qui refuse.
        /// </summary>
        public bool ResizeSession()
        {
            System.Drawing.Size target = SessionTarget();
            uint width = (uint)target.Width;
            uint height = (uint)target.Height;
            uint landscape = 0;
            uint scalePercent = 100;
            object ocx;

            if (!_enhanced || State != ConsoleState.Connected)
            {
                return false;
            }

            ocx = _rdp.Ocx;
            try
            {
                ocx.GetType().InvokeMember("UpdateSessionDisplaySettings", BindingFlags.InvokeMethod, null, ocx,
                    new object[] { width, height, width, height, landscape, scalePercent, scalePercent });
            }
            catch (Exception exception) when (exception is TargetInvocationException || exception is MissingMethodException || exception is COMException)
            {
                return false;
            }
            // Le cadre suit OnRemoteDesktopSizeChange, donc la taille réellement prise par l'invité.
            return true;
        }

        /// <summary>Rouvre la session de la même VM, pour lui donner des réglages lus seulement à la connexion.</summary>
        public void Reconnect()
        {
            if (_current is Guid vm && State != ConsoleState.Closing)
            {
                _next = vm;
                _nextEnhanced = _enhanced;
                Close();
            }
        }

        /// <summary>Ferme la session. La fin réelle arrive par <see cref="StateChanged"/>.</summary>
        public void Disconnect()
        {
            _next = null;
            Close();
        }

        private void Close()
        {
            if (State != ConsoleState.Connecting && State != ConsoleState.Connected)
            {
                return;
            }
            var ocx = _rdp.Ocx;
            State = ConsoleState.Closing;
            ocx.GetType().InvokeMember("Disconnect", BindingFlags.InvokeMethod, null, ocx, null);
        }

        private static int Even(int n) => Math.Min(n, 8192) & ~1;

        private static object Get(object o, string name) => o.GetType().InvokeMember(name, BindingFlags.GetProperty, null, o, null);
        private static void Set(object o, string name, object value) => o.GetType().InvokeMember(name, BindingFlags.SetProperty, null, o, new[] { value });
    }
}

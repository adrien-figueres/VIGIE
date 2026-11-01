using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Forms;
using System.Windows.Forms.Integration;
using System.Windows.Threading;

namespace Vigie.Visual
{
    /// <summary>Événements du contrôle RDP. Les numéros viennent de la bibliothèque de types de mstscax.dll.</summary>
    [ComVisible(true), Guid("336D5562-EFA8-482E-8CB3-C5C0FC7A7DB6"), InterfaceType(ComInterfaceType.InterfaceIsIDispatch)]
    public interface IRdpEvents
    {
        [DispId(1)] void OnConnecting();
        [DispId(2)] void OnConnected();
        [DispId(4)] void OnDisconnected(int reason);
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

    /// <summary>
    /// Écran d'une VM Hyper-V : le contrôle ActiveX de bureau à distance, branché sur le service de console local (port 2179).
    /// Piloté par liaison tardive pour ne dépendre d'aucun assemblage généré. Seul localhost est joignable, aucun mot de passe
    /// n'est stocké et aucune redirection n'est ouverte vers la VM.
    ///
    /// Une seule instance, jamais détruite : Dispose sur mstscax fige par moments le fil UI, même session terminée. Elle sert donc
    /// à toutes les connexions et meurt avec le processus.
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
            public void OnFatalError(int code) => Owner.Fatal?.Invoke(code);
            public void OnWarning(int code) { }
            public void OnRemoteDesktopSizeChange(int width, int height)
            {
                if (width <= 0 || height <= 0) return;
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

        public ConsoleState State { get; private set; }

        /// <summary>Nouvel état et, en fin de connexion, code de raison RDP.</summary>
        public event Action<ConsoleState, int> StateChanged;
        public event Action<int> Fatal;

        public VmConsole()
        {
            // Le fond et la police WPF ne s'appliquent pas à un contrôle ActiveX.
            PropertyMap.Remove("Background");
            PropertyMap.Remove("FontFamily");
            _frame.Controls.Add(_rdp);
            _frame.Resize += (s, e) => Fit();
            Child = _frame;
            _reveal.Tick += (s, e) => { _reveal.Stop(); Reveal(); };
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
            foreach (var o in _overlays) o.IsVisibleChanged -= OnOverlay;
            _overlays.Clear();
            if (!on) return;
            var win = Window.GetWindow(this);
            if (win == null) return;
            foreach (var name in Overlays)
                if (win.FindName(name) is UIElement o)
                {
                    o.IsVisibleChanged += OnOverlay;
                    _overlays.Add(o);
                }
            OnOverlay(null, default);
        }

        private void OnOverlay(object s, DependencyPropertyChangedEventArgs e)
        {
            if (_overlays.Any(o => o.IsVisible))
            {
                _reveal.Stop();
                Visibility = Visibility.Hidden;
            }
            else if (Visibility != Visibility.Visible) _reveal.Start();
        }

        private void Reveal()
        {
            Visibility = Visibility.Visible;
            TakeKeyboard();
        }

        /// <summary>Un installateur attend une touche dès le démarrage : l'utilisateur ne doit pas avoir à cliquer d'abord.</summary>
        private void TakeKeyboard()
        {
            if (Visibility == Visibility.Visible) _rdp.Focus();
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
                    // Hors de l'événement : mstscax n'accepte pas de repartir depuis son propre rappel.
                    Dispatcher.BeginInvoke(new Action(() => Connect(vm)));
                    return;
                }
            }
            if (s == ConsoleState.Connected) TakeKeyboard();
            StateChanged?.Invoke(s, reason);
        }

        /// <summary>Le contrôle suit le format de l'écran de la VM : sinon il comble le reste de gris, couleur que l'on ne peut pas changer.</summary>
        private void Fit()
        {
            var room = _frame.ClientSize;
            if (room.Width <= 0 || room.Height <= 0) return;
            var scale = Math.Min((double)room.Width / _guest.Width, (double)room.Height / _guest.Height);
            var w = (int)(_guest.Width * scale);
            var h = (int)(_guest.Height * scale);
            _rdp.SetBounds((room.Width - w) / 2, (room.Height - h) / 2, w, h);
        }

        /// <summary>Se connecte à cette VM, en quittant d'abord celle affichée. Sans effet si elle l'est déjà.</summary>
        public void Connect(Guid vm)
        {
            if (_current == vm && State != ConsoleState.Closing) return;
            if (State != ConsoleState.Idle)
            {
                _next = vm;
                Close();
                return;
            }

            _next = null;
            if (!_rdp.IsHandleCreated) _rdp.CreateControl();
            Fit();
            var ocx = _rdp.Ocx;
            _cookie ??= new AxHost.ConnectionPointCookie(ocx, new Sink { Owner = this }, typeof(IRdpEvents));

            Set(ocx, "Server", "localhost");
            var adv = Get(ocx, "AdvancedSettings9");
            Set(adv, "RDPPort", ConsolePort);
            Set(adv, "PCB", vm.ToString());
            Set(adv, "AuthenticationServiceClass", ConsoleService);
            Set(adv, "AuthenticationLevel", 0u);
            Set(adv, "EnableCredSspSupport", true);
            Set(adv, "NegotiateSecurityLayer", false);
            Set(adv, "SmartSizing", true);
            Set(adv, "DisplayConnectionBar", false);
            Set(adv, "EnableAutoReconnect", false);
            Set(adv, "RedirectDrives", false);
            Set(adv, "RedirectPrinters", false);
            Set(adv, "RedirectPorts", false);
            Set(adv, "RedirectSmartCards", false);
            Set(adv, "RedirectClipboard", false);
            // Sans cela, CredSSP confierait le compte Windows au service de console.
            object yes = true;
            ((IRdpExtendedSettings)ocx).PutProperty("DisableCredentialsDelegation", ref yes);

            _current = vm;
            State = ConsoleState.Connecting;
            StateChanged?.Invoke(State, 0);
            ocx.GetType().InvokeMember("Connect", BindingFlags.InvokeMethod, null, ocx, null);
        }

        /// <summary>Ferme la session. La fin réelle arrive par <see cref="StateChanged"/>.</summary>
        public void Disconnect()
        {
            _next = null;
            Close();
        }

        private void Close()
        {
            if (State != ConsoleState.Connecting && State != ConsoleState.Connected) return;
            var ocx = _rdp.Ocx;
            State = ConsoleState.Closing;
            ocx.GetType().InvokeMember("Disconnect", BindingFlags.InvokeMethod, null, ocx, null);
        }

        private static object Get(object o, string name) => o.GetType().InvokeMember(name, BindingFlags.GetProperty, null, o, null);
        private static void Set(object o, string name, object value) => o.GetType().InvokeMember(name, BindingFlags.SetProperty, null, o, new[] { value });
    }
}

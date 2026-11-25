using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Threading;
using Vigie.Core;
using Vigie.Core.Licensing;

namespace Vigie.Views
{
    public sealed class PaletteItem
    {
        public string Glyph { get; set; }
        public string Title { get; set; }
        public string Sub { get; set; }
        public string Kind { get; set; }
        public Feature? Gated { get; set; }
        public string Module { get; set; }
        public bool NeedsAdmin { get; set; }
        public string Script;
        public string Haystack;
        public Action Run;
    }

    public partial class MainWindow : Window
    {
        private readonly Dictionary<string, UserControl> _pages = new Dictionary<string, UserControl>();
        private readonly Dictionary<string, Button> _dockButtons = new Dictionary<string, Button>();
        private readonly Dictionary<string, TextBlock> _dockIcons = new Dictionary<string, TextBlock>();
        private readonly List<PaletteItem> _paletteAll = new List<PaletteItem>();
        private const string LockedKey = "locked";
        private UserControl _current;
        private PlanTier _shownPlan = LicenseManager.Plan;
        private TaskCompletionSource<string> _dlg;
        private readonly Desktop.DesktopShell _desktop;
        internal Desktop.DesktopShell Desk => _desktop;
        internal TrayIcon Tray { get; }

        public MainWindow()
        {
            InitializeComponent();
            _desktop = new Desktop.DesktopShell(ResolvePage) { Visibility = Visibility.Collapsed };
            Grid.SetRow(_desktop, 2);
            Grid.SetRowSpan(_desktop, 2);
            ((Grid)Stage.Parent).Children.Add(_desktop);
            _desktop.Busy += busy => Living.Dimmed = busy;
            Wallpaper.Changed += OnWallpaperChanged;
            Tray = new TrayIcon(this);
            Icon = System.Windows.Media.Imaging.BitmapFrame.Create(new Uri("pack://application:,,,/Assets/vigie.ico"));

            HostText.Text = Environment.MachineName;
            ElevateText.Text = Elevation.IsAdmin ? "Admin" : "Élever";
            ElevateBtn.IsHitTestVisible = !Elevation.IsAdmin;
            ShowAdminBanner();
            if (Elevation.IsAdmin) _ = WarnUnsafeFolder();
            GhostChip.Visibility = Settings.Current.Ghost ? Visibility.Visible : Visibility.Collapsed;

            BuildDock();
            UpdateDock();
            UpdateAccount();
            UpdateModeButton();
            BuildPalette();

            JournalList.ItemsSource = Journal.Entries;
            JournalList.SelectionChanged += (s, e) => { foreach (JournalEntry x in JournalList.Items) x.Expanded = JournalList.SelectedItem == x; };
            Journal.Entries.CollectionChanged += (s, e) => JournalEmpty.Visibility = Journal.Entries.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            Journal.Started += OnEntryStarted;

            Toast.Sink = ShowToast;
            Dlg.ConfirmSink = ConfirmAsync;
            Dlg.PromptSink = PromptAsync;
            Nav.Navigated += ShowPage;
            Nav.ModeChanged += OnModeChanged;
            Core.Ad.AdLink.Changed += () => { if (Nav.Mode == AppMode.Domaine) UpdateRailDomain(); };
            Core.Ad.AdPresence.Updated += () => { if (Nav.Mode == AppMode.Domaine) UpdateRailDomain(); };
            LicenseManager.Changed += OnLicenseChanged;
            AccountClient.ReachableChanged += () => Dispatcher.BeginInvoke(new Action(UpdateAccount));
            // Ne relance que ce qui a déjà échoué : sans appel préalable, Vigie ne contacte aucun serveur.
            var retry = new DispatcherTimer { Interval = TimeSpan.FromMinutes(1) };
            retry.Tick += (s, e) => { if (AccountClient.Reachable == false) _ = AccountClient.Probe(); };
            retry.Start();

            Telemetry.Tick += () =>
            {
                CpuText.Text = Fmt.Pct(Telemetry.Cpu);
                RamText.Text = Fmt.Pct(Telemetry.Ram);
            };
            ThemeManager.Changed += ApplyVignette;
            ApplyVignette();

            StateChanged += (s, e) =>
            {
                // Sans cadre natif, une fenêtre maximisée déborde de l'écran de la largeur de la bordure.
                var b = SystemParameters.WindowResizeBorderThickness;
                Root.Margin = WindowState == WindowState.Maximized ? new Thickness(b.Left + 4, b.Top + 4, b.Right + 4, b.Bottom + 4) : new Thickness(0);
                MaxBtn.Content = WindowState == WindowState.Maximized ? "" : "";
            };

            SourceInitialized += (s, e) =>
            {
                var pref = 2; // DWMWCP_ROUND : coins arrondis sous Windows 11, ignoré ailleurs
                DwmSetWindowAttribute(new WindowInteropHelper(this).Handle, 33, ref pref, sizeof(int));
            };

            Loaded += (s, e) =>
            {
                ElevatedDrop.Attach(this, OnFileDropped);
                var page = Environment.GetCommandLineArgs().FirstOrDefault(a => a.StartsWith("--page="))?.Substring(7);
                // En disposition Bureau, l'accueil est le bureau lui-même : aucune fenêtre ouverte d'office.
                if (page != null || !Nav.Desktop) Nav.Go(page ?? Nav.HomeId);
                _ = Health.Refresh();
                if (WelcomeWizard.Needed) ShowWelcome(false);
                else if (!Nav.ModeChosen) Root.Children.Add(new ModeChooser(true, Nav.SetMode));
            };
            PreviewKeyDown += OnGlobalKey;
            Root.SizeChanged += (s, e) => PlaceShell();
            Closing += (s, e) => Vigie.Visual.AppHost.ReleaseAll();
            Closed += (s, e) => { _cmd?.CloseAll(); _ps?.CloseAll(); };
        }

        /// <summary>Assistant de bienvenue par-dessus tout le reste ; relancé depuis les Réglages, il se ferme à tout moment.</summary>
        internal void ShowWelcome(bool replay)
        {
            foreach (var w in Root.Children.OfType<WelcomeWizard>().ToList()) Root.Children.Remove(w);
            Root.Children.Add(new WelcomeWizard(replay));
        }

        private void ApplyVignette() => VignetteEdge.Color = ThemeManager.Current.Light ? Color.FromArgb(0x18, 0, 0, 0) : Color.FromArgb(0x70, 0, 0, 0);

        // ---------- Dock ----------

        private void BuildDock()
        {
            Dock.Items.Clear();
            RailItems.Children.Clear();
            _dockButtons.Clear();
            _dockIcons.Clear();
            ApplyShell();
            if (Nav.Mode == AppMode.Domaine) { BuildRail(); return; }
            foreach (var m in Nav.Visible)
            {
                var icon = new TextBlock { Text = m.Glyph, Style = (Style)FindResource("T.Icon"), FontSize = 18, HorizontalAlignment = HorizontalAlignment.Center };
                var dot = new Border { Width = 14, Height = 3, CornerRadius = new CornerRadius(2), Background = (Brush)FindResource("B.Accent"), Margin = new Thickness(0, 5, 0, 0), Opacity = 0 };
                dot.SetResourceReference(Border.BackgroundProperty, "B.Accent");
                var mark = new Vigie.Visual.LockMark { Module = m.Id, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, -6, -9, 0) };
                var panel = new StackPanel { Children = { new Grid { Children = { icon, mark } }, dot } };
                var scale = new ScaleTransform(1, 1);
                var b = new Button
                {
                    Style = (Style)FindResource("Btn.Ghost"),
                    Content = panel,
                    Padding = new Thickness(13, 9, 13, 4),
                    ToolTip = m.Title + " : " + m.Tagline,
                    RenderTransformOrigin = new Point(.5, 1),
                    RenderTransform = scale,
                    Tag = dot
                };
                b.MouseEnter += (s, e) => Zoom(scale, 1.22);
                b.MouseLeave += (s, e) => Zoom(scale, 1);
                b.Click += (s, e) => Nav.Go(m.Id, b.PointToScreen(new Point(b.ActualWidth / 2, 0)));
                _dockButtons[m.Id] = b;
                _dockIcons[m.Id] = icon;
                Dock.Items.Add(b);
            }
        }

        // ---------- Mode Serveur AD : barre latérale et fond calme ----------

        // Le mode Serveur AD a sa propre allure : barre latérale rangée par usage, fond « plan » statique, pas de constellation.
        private static readonly string[] RailDirectory = { "adhome", "domain" };
        private static readonly string[] RailBottom = { "account", "settings" };

        private void ApplyShell()
        {
            var ad = Nav.Mode == AppMode.Domaine;
            var desk = Nav.Desktop;
            Rail.Visibility = ad ? Visibility.Visible : Visibility.Collapsed;
            DockBar.Visibility = Credit.Visibility = ad || desk ? Visibility.Collapsed : Visibility.Visible;
            // Disposition Bureau : fenêtres et barre des tâches à la place de la scène et du dock ; l'horloge et la charge passent dans la barre.
            _desktop.Visibility = desk ? Visibility.Visible : Visibility.Collapsed;
            Stage.Visibility = desk ? Visibility.Collapsed : Visibility.Visible;
            CpuPanel.Visibility = desk ? Visibility.Collapsed : Visibility.Visible;
            // Bureau : plus de barre du haut, Vigie occupe l'écran comme un système. La barre des tâches porte tout ce qu'elle contenait.
            TopBar.Visibility = desk ? Visibility.Collapsed : Visibility.Visible;
            TopRow.Height = new GridLength(desk ? 0 : 52);
            System.Windows.Shell.WindowChrome.GetWindowChrome(this).CaptionHeight = desk ? 0 : 52;
            Drawer.Margin = desk ? new Thickness(0, 0, 0, 62) : new Thickness(0, 52, 0, 0);
            ShowAdminBanner();
            if (!desk) _desktop.Reset();
            else
            {
                Scrim.BeginAnimation(OpacityProperty, null);
                Scrim.Opacity = 0;
                Scrim.Visibility = Visibility.Hidden;
                if (WindowState == WindowState.Normal) WindowState = WindowState.Maximized;
                _desktop.UpdateTray();
            }
            var wallpaper = !ad && desk && ApplyWallpaper();
            if (ad || !desk) WallpaperLayer.Visibility = Visibility.Collapsed;
            // Un fond fixe choisi : la scène animée s'arrête, elle ne coûte plus rien.
            Living.Visibility = ad || wallpaper ? Visibility.Collapsed : Visibility.Visible;
            Blueprint.Visibility = ad ? Visibility.Visible : Visibility.Collapsed;
            Stage.Margin = ad ? new Thickness(256, 8, 20, 14) : new Thickness(20, 8, 20, 4);
            if (ad) UpdateRailDomain();
        }

        /// <summary>Pose le fond d'écran du Bureau. False pour le fond animé du thème, ou si l'image n'est plus lisible.</summary>
        private bool ApplyWallpaper()
        {
            var dpi = VisualTreeHelper.GetDpi(this).DpiScaleX;
            var brush = Wallpaper.Animated ? null : Wallpaper.Brush(SystemParameters.VirtualScreenWidth * dpi);
            WallpaperLayer.Background = brush;
            WallpaperVeil.Opacity = Wallpaper.Veil;
            WallpaperLayer.Visibility = brush != null ? Visibility.Visible : Visibility.Collapsed;
            return brush != null;
        }

        private void OnWallpaperChanged()
        {
            if (Nav.Mode == AppMode.Domaine || !Nav.Desktop) return;
            Living.Visibility = ApplyWallpaper() ? Visibility.Collapsed : Visibility.Visible;
        }

        /// <summary>Dock resserré pour une page en plein écran (Application Embarquée) : plus petit, marges réduites, crédit masqué.</summary>
        public void CompactDock(bool on)
        {
            if (Nav.Desktop) return;
            DockBar.LayoutTransform = on ? new ScaleTransform(.82, .82) : Transform.Identity;
            DockBar.Margin = on ? new Thickness(0, 2, 0, 6) : new Thickness(0, 4, 0, 12);
            if (Nav.Mode != AppMode.Domaine) Credit.Visibility = on ? Visibility.Collapsed : Visibility.Visible;
        }

        private void BuildRail()
        {
            var modules = Nav.Visible.ToList();
            void Section(string title, IEnumerable<Module> items, double top)
            {
                RailItems.Children.Add(new TextBlock { Text = title, Style = (Style)FindResource("T.Label"), FontSize = 10, Margin = new Thickness(10, top, 0, 6) });
                foreach (var m in items) RailItems.Children.Add(RailButton(m));
            }
            Section("ACTIVE DIRECTORY", modules.Where(m => RailDirectory.Contains(m.Id)), 2);
            Section("DIAGNOSTIC", modules.Where(m => !RailDirectory.Contains(m.Id) && !RailBottom.Contains(m.Id)), 16);
            Section("VIGIE", modules.Where(m => RailBottom.Contains(m.Id)), 16);
        }

        private Button RailButton(Module m)
        {
            var on = new Border { CornerRadius = new CornerRadius(10), Opacity = 0 };
            on.SetResourceReference(Border.BackgroundProperty, "B.AccentSoft");
            var bar = new Border { Width = 3, Height = 18, CornerRadius = new CornerRadius(2), HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 0, 0, 0) };
            bar.SetResourceReference(Border.BackgroundProperty, "B.Accent");
            on.Child = bar;

            var icon = new TextBlock { Text = m.Glyph, Style = (Style)FindResource("T.Icon"), FontSize = 15, Width = 22, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 10, 0) };
            var title = new TextBlock { Text = m.Title, FontSize = 13, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
            var mark = new Vigie.Visual.LockMark { Module = m.Id, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 8, 0) };
            var row = new DockPanel { Height = 38, LastChildFill = true };
            DockPanel.SetDock(icon, System.Windows.Controls.Dock.Left);
            DockPanel.SetDock(mark, System.Windows.Controls.Dock.Right);
            row.Children.Add(icon);
            row.Children.Add(mark);
            row.Children.Add(title);

            var b = new Button
            {
                Style = (Style)FindResource("Btn.Ghost"),
                Content = new Grid { Children = { on, row } },
                Padding = new Thickness(0),
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Margin = new Thickness(0, 1, 0, 1),
                ToolTip = m.Tagline,
                Tag = on
            };
            b.Click += (s, e) => Nav.Go(m.Id);
            _dockButtons[m.Id] = b;
            _dockIcons[m.Id] = icon;
            return b;
        }

        /// <summary>Carte du bas de la barre : le domaine connecté et ses postes en ligne, mise à jour en direct.</summary>
        private void UpdateRailDomain()
        {
            var s = Core.Ad.AdLink.Session;
            if (s == null)
            {
                RailDomainName.Text = "Aucun domaine";
                RailDomainSub.Text = "Pas encore connecté";
                RailDot.SetResourceReference(Shape.FillProperty, "B.Dim");
                return;
            }
            var hosts = Core.Ad.AdLink.Objects.Where(o => o.Kind == Core.Ad.AdKind.Computer && (o.Uac & 0x2000) == 0).Select(Core.Ad.AdOrg.HostOf).ToList();
            var online = Core.Ad.AdPresence.OnlineCount(hosts);
            RailDomainName.Text = s.Domain.DnsName;
            RailDomainSub.Text = online + "/" + hosts.Count + " postes en ligne · " + s.Domain.Server;
            RailDot.SetResourceReference(Shape.FillProperty, "B.Good");
        }

        private void OnRailDomain(object s, RoutedEventArgs e) => Nav.Go("adhome");

        // ---------- Mode : poste ou serveur Active Directory ----------

        private void OnModeSwitch(object s, RoutedEventArgs e) => Root.Children.Add(new ModeChooser(false, Nav.SetMode));

        /// <summary>Seuls changent le dock, la palette et l'accueil : les pages déjà ouvertes restent en mémoire.</summary>
        private void OnModeChanged()
        {
            BuildDock();
            UpdateDock();
            UpdateModeButton();
            _paletteAll.Clear();
            BuildPalette();
            if (!Nav.Desktop) Nav.Go(Nav.HomeId);
        }

        private void UpdateModeButton()
        {
            var domain = Nav.Mode == AppMode.Domaine;
            ModeIcon.Text = domain ? "" : "";
            ModeText.Text = domain ? "Serveur AD" : "Poste";
            ModeBtn.ToolTip = (domain ? "Mode Serveur Active Directory" : "Mode Poste de travail") + ". Cliquer pour changer de mode.";
        }

        private void UpdateDock()
        {
            foreach (var kv in _dockIcons) kv.Value.Opacity = Entitlements.Allows(kv.Key) ? 1 : .45;
        }

        // Le renouvellement périodique lève aussi cet événement : seul un vrai changement d'offre touche l'interface.
        private void OnLicenseChanged()
        {
            UpdateAccount();
            if (LicenseManager.Plan == _shownPlan) return;
            _shownPlan = LicenseManager.Plan;
            ThemeManager.Apply(Settings.Current.Theme);
            Living.Refresh();
            UpdateDock();
            if (Nav.Desktop) _desktop.Refresh();
            else Nav.Go(Nav.CurrentId);
        }

        private void UpdateAccount()
        {
            var signedIn = LicenseManager.SignedIn;
            AccountBtn.Style = (Style)FindResource(signedIn ? "Btn" : "Btn.Primary");
            AccountText.Text = !signedIn ? "Se connecter" : string.IsNullOrEmpty(LicenseManager.Email) ? "Compte" : LicenseManager.Email;
            PlanBadge.Visibility = signedIn ? Visibility.Visible : Visibility.Collapsed;
            PlanText.Text = Entitlements.PlanName(LicenseManager.Plan).ToUpperInvariant();
            AccountBtn.ToolTip = signedIn ? LicenseManager.Email : "Connexion, offres et appareils";
            var server = LicenseConfig.Current;
            var offline = AccountClient.Reachable == false;
            OfflineMark.Visibility = offline ? Visibility.Visible : Visibility.Collapsed;
            if (offline) AccountBtn.ToolTip = server.Host + " est injoignable. Nouvelle tentative chaque minute.";

            if (!LicenseConfig.Switchable) return;
            ServerBtn.Visibility = Visibility.Visible;
            ServerBtn.ToolTip = "Serveur de test : " + server.ApiUrl + ". Se change dans la page Compte.";
            ServerText.Text = server.Name;
            ServerDot.SetResourceReference(Shape.FillProperty, offline ? "B.Bad" : server.Id.Length == 0 ? "B.Warn" : "B.Good");
        }

        private static void Zoom(ScaleTransform t, double to)
        {
            var a = new DoubleAnimation(to, TimeSpan.FromMilliseconds(130)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } };
            t.BeginAnimation(ScaleTransform.ScaleXProperty, a);
            t.BeginAnimation(ScaleTransform.ScaleYProperty, a);
        }

        // ---------- Navigation ----------

        /// <summary>
        /// Page du module, créée une seule fois puis gardée : la même instance passe de la scène du dock aux fenêtres du bureau.
        /// Null si le module n'a pas pu s'ouvrir.
        /// </summary>
        private UserControl GetPage(Module module, string key)
        {
            if (_pages.TryGetValue(key, out var page)) return page;
            try { page = key.StartsWith(LockedKey) ? new Pages.LockedPage() : module.Create(); }
            catch (Exception ex)
            {
                Journal.Note("Module " + module.Title + " indisponible", ex.ToString(), JournalLevel.Error);
                Toast.Show("Le module " + module.Title + " n'a pas pu s'ouvrir.", ToastKind.Error);
                return null;
            }
            _pages[key] = page;
            // Page outil gardée en texture devant le fond animé. L'accueil s'en passe : sa constellation la repeindrait à chaque image.
            // L'arborescence AD aussi : ses pastilles pulsent.
            if (key != "home" && key != "adhome") page.CacheMode = new BitmapCache { SnapsToDevicePixels = true };
            page.Visibility = Visibility.Collapsed;
            return page;
        }

        /// <summary>Bureau : chaque fenêtre a sa page, verrouillée comprise, puisque plusieurs modules s'affichent à la fois.</summary>
        private UserControl ResolvePage(Module module)
        {
            var page = GetPage(module, Entitlements.Allows(module.Id) ? module.Id : LockedKey + ":" + module.Id);
            (page as Pages.LockedPage)?.Show(module);
            return page;
        }

        /// <summary>Passe de la disposition dock à la disposition Bureau, ou l'inverse, sans relancer Vigie.</summary>
        public void SetLayout(string layout)
        {
            if (layout != "dock" && layout != "bureau") return;
            if (Settings.Current.Layout == layout) return;
            var keep = Nav.CurrentId;
            Settings.Current.Layout = layout;
            Settings.Save();
            if (_current != null)
            {
                (_current as IPage)?.OnLeave();
                _current.Visibility = Visibility.Collapsed;
                _current = null;
            }
            BuildDock();
            UpdateDock();
            if (Nav.Mode == AppMode.Domaine) { Toast.Show("La disposition Bureau s'applique au mode Poste.", ToastKind.Info); return; }
            // Le bureau tient lieu d'accueil : depuis le Pont, on arrive sur un bureau sans fenêtre.
            if (!(Nav.Desktop && keep == Nav.HomeId)) Nav.Go(keep);
        }

        private void ShowPage(string id, Point? origin)
        {
            var module = Nav.Modules.First(m => m.Id == id);
            if (Nav.Desktop) { _desktop.Open(module, origin); return; }
            var key = Entitlements.Allows(id) ? id : LockedKey;
            var page = GetPage(module, key);
            if (page == null) return;
            if (page.Parent != Stage)
            {
                // Revenue du bureau, la page quitte sa fenêtre pour la scène du dock.
                Desktop.DesktopWindow.Detach(page);
                page.Visibility = Visibility.Collapsed;
                Stage.Children.Add(page);
            }

            if (_current != null && _current != page)
            {
                (_current as IPage)?.OnLeave();
                _current.Visibility = Visibility.Collapsed;
            }
            (page as Pages.LockedPage)?.Show(module);
            _current = page;
            page.Visibility = Visibility.Visible;
            (page as IPage)?.OnEnter();

            foreach (var kv in _dockButtons)
                ((Border)kv.Value.Tag).Opacity = kv.Key == id ? 1 : 0;

            // Voile retiré de l'arbre une fois effacé : même transparent, un rectangle plein écran se recompose à chaque image du fond.
            // En mode Serveur AD, le fond est déjà calme : pas de voile.
            var home = id == "home" || Nav.Mode == AppMode.Domaine;
            var fade = new DoubleAnimation(home ? 0 : .62, TimeSpan.FromMilliseconds(320));
            if (home) fade.Completed += (s, e) => { if (_current == page) Scrim.Visibility = Visibility.Hidden; };
            else Scrim.Visibility = Visibility.Visible;
            Scrim.BeginAnimation(OpacityProperty, fade);
            Living.Dimmed = !home;

            FlyIn(origin);
        }

        /// <summary>La page jaillit depuis l'étoile ou l'icône cliquée, comme un zoom de caméra.</summary>
        private void FlyIn(Point? origin)
        {
            if (Settings.Motion == 0) return;
            var p = origin.HasValue ? Stage.PointFromScreen(origin.Value) : new Point(Stage.ActualWidth / 2, Stage.ActualHeight / 2);
            StageScale.CenterX = p.X;
            StageScale.CenterY = p.Y;
            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
            var ms = TimeSpan.FromMilliseconds(260);
            StageScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(.93, 1, ms) { EasingFunction = ease });
            StageScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(.93, 1, ms) { EasingFunction = ease });
            Stage.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, ms));
        }

        // ---------- Barre du haut ----------

        private void OnSearch(object s, RoutedEventArgs e) => OpenPalette();
        private void OnAccount(object s, RoutedEventArgs e) => Nav.Go("account");
        private void OnMinimize(object s, RoutedEventArgs e) => WindowState = WindowState.Minimized;
        private void OnMaximize(object s, RoutedEventArgs e) => WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
        private void OnClose(object s, RoutedEventArgs e) => Close();

        private void OnElevate(object s, RoutedEventArgs e)
        {
            if (!Elevation.Relaunch(Nav.CurrentId)) Toast.Show("Élévation refusée.", ToastKind.Warn);
        }

        private void OnAdminBannerClose(object s, RoutedEventArgs e)
        {
            _bannerClosed = true;
            AdminBanner.Visibility = Visibility.Collapsed;
        }

        private bool _bannerClosed, _unsafeFolder;

        /// <summary>
        /// Le manque de droits se lit déjà sur le bouclier de la barre des tâches : en Bureau, le bandeau ne reste que pour
        /// l'alerte de sécurité sur le dossier de Vigie.
        /// </summary>
        private void ShowAdminBanner()
        {
            // En Bureau, aucune alerte ne barre l'écran : elles passent par la cloche de la barre des tâches.
            var wanted = !Nav.Desktop && (_unsafeFolder || !Elevation.IsAdmin);
            AdminBanner.Visibility = wanted && !_bannerClosed ? Visibility.Visible : Visibility.Collapsed;
        }

        // ---------- Accès depuis la barre des tâches du Bureau ----------

        internal void ToggleCmd(Button anchor) => ToggleShell(ref _cmd, ShellKind.Cmd, anchor);
        internal void TogglePs(Button anchor) => ToggleShell(ref _ps, ShellKind.PowerShell, anchor);
        internal void ToggleBlackbox() => ToggleDrawer();
        internal void OpenBlackbox() => ToggleDrawer(true);
        internal void Elevate() => OnElevate(null, null);
        internal void ChooseMode() => OnModeSwitch(null, null);

        // Élevé, Vigie ne doit vivre que dans un dossier que seuls les administrateurs modifient : sinon un programme lancé
        // avec le compte de l'utilisateur a pu échanger l'exe ou y déposer une DLL juste avant la relance.
        private async Task WarnUnsafeFolder()
        {
            var writers = await Task.Run(Elevation.ExeWriters);
            if (writers.Count == 0) return;
            AdminTitle.Text = "Vigie tourne en administrateur depuis un dossier modifiable sans droits.";
            AdminDetail.Text = "Un programme lancé avec votre compte pourrait remplacer Vigie.exe : rangez-le dans Program Files.";
            AdminAction.Content = "Ouvrir le dossier";
            AdminAction.Click -= OnElevate;
            AdminAction.Click += (s, e) => SysTools.Reveal(System.Reflection.Assembly.GetEntryAssembly().Location);
            AdminBanner.ToolTip = "Peuvent modifier Vigie.exe ou son dossier : " + string.Join(", ", writers);
            _unsafeFolder = true;
            _bannerClosed = false;
            ShowAdminBanner();
            _desktop.Notify("unsafe-folder", AdminTitle.Text, AdminDetail.Text, "Peuvent le modifier : " + string.Join(", ", writers),
                "Ouvrir le dossier", () => SysTools.Reveal(System.Reflection.Assembly.GetEntryAssembly().Location));
            Journal.Note("Dossier de Vigie modifiable sans droits", "Vigie tourne élevé, mais ces comptes peuvent remplacer Vigie.exe ou ajouter un fichier à côté : "
                + string.Join(", ", writers) + ". Un dossier sous Program Files n'est modifiable que par les administrateurs.", JournalLevel.Warning);
        }

        /// <summary>Dépôt reçu en élévation : la page ouverte le prend si elle sait quoi en faire, sinon il part à l'Autopsie.</summary>
        private void OnFileDropped(string path)
        {
            if ((Nav.Desktop ? _desktop.ActiveBody : _current) is IFileDrop target) { target.AcceptFile(path); return; }
            Pages.FilesPage.PendingFile = path;
            Nav.Go("files");
        }

        private void OnGlobalKey(object s, KeyEventArgs e)
        {
            // Dans un terminal, Ctrl+K et Ctrl+J appartiennent au shell (kill-line, saut de ligne).
            var inTerminal = Keyboard.FocusedElement is Vigie.Visual.TerminalView;
            if (Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.K && !inTerminal) { OpenPalette(); e.Handled = true; }
            else if (Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.J && !inTerminal) { ToggleDrawer(); e.Handled = true; }
            else if (e.Key == Key.Escape)
            {
                if (DialogHost.Visibility == Visibility.Visible) CloseDialog(null);
                else if (Palette.Visibility == Visibility.Visible) ClosePalette();
                else if (Drawer.Visibility == Visibility.Visible) ToggleDrawer();
                // Dans le shell, Échap lui appartient (effacer la ligne) : le panneau se masque seulement hors du terminal.
                else if (_shellOpen != null && !inTerminal) HideShell(_shellOpen);
            }
        }

        // ---------- Invites de commande ----------

        private ShellPanel _cmd, _ps, _shellOpen;
        private Button _shellAnchor;

        private void OnCmd(object s, RoutedEventArgs e) => ToggleShell(ref _cmd, ShellKind.Cmd, CmdBtn);

        private void OnPs(object s, RoutedEventArgs e) => ToggleShell(ref _ps, ShellKind.PowerShell, PsBtn);

        private void ToggleShell(ref ShellPanel panel, ShellKind kind, Button anchor)
        {
            if (panel == null)
            {
                var p = panel = new ShellPanel(kind) { HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top, Visibility = Visibility.Collapsed };
                p.Hidden += () => HideShell(p);
                p.Emptied += () => HideShell(p);
                ShellHost.Children.Add(p);
            }
            if (_shellOpen == panel) { HideShell(panel); return; }
            if (_shellOpen != null) HideShell(_shellOpen);
            _shellOpen = panel;
            _shellAnchor = anchor;
            PlaceShell();
            panel.Visibility = Visibility.Visible;
            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
            var shift = new TranslateTransform();
            panel.RenderTransform = shift;
            shift.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(-10, 0, TimeSpan.FromMilliseconds(180)) { EasingFunction = ease });
            panel.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(160)));
            panel.Shown();
        }

        private void HideShell(ShellPanel panel)
        {
            if (panel == null) return;
            panel.Visibility = Visibility.Collapsed;
            if (_shellOpen == panel) { _shellOpen = null; _shellAnchor = null; }
        }

        /// <summary>Le panneau s'aligne sur le bord droit de son bouton, juste dessous, et tient dans la fenêtre.</summary>
        private void PlaceShell()
        {
            if (_shellOpen == null || _shellAnchor == null || Root.ActualWidth < 1) return;
            var corner = _shellAnchor.TranslatePoint(new Point(_shellAnchor.ActualWidth, _shellAnchor.ActualHeight), Root);
            var width = Math.Min(860, Root.ActualWidth - 32);
            var right = Math.Max(16, Root.ActualWidth - corner.X);
            if (Root.ActualWidth - right - width < 16) right = Math.Max(16, Root.ActualWidth - width - 16);
            _shellOpen.Width = width;
            // Bouton de la barre des tâches, en bas : le panneau s'ouvre au-dessus, aligné sur son bord gauche.
            if (corner.Y > Root.ActualHeight / 2)
            {
                var top = corner.Y - _shellAnchor.ActualHeight;
                var x = _shellAnchor.TranslatePoint(new Point(0, 0), Root).X;
                right = Math.Max(16, Root.ActualWidth - Math.Max(16, x) - width);
                _shellOpen.Height = Math.Max(240, Math.Min(560, top - 40));
                _shellOpen.Margin = new Thickness(0, Math.Max(8, top - 8 - _shellOpen.Height), right, 0);
                return;
            }
            _shellOpen.Height = Math.Max(240, Math.Min(500, Root.ActualHeight - corner.Y - 40));
            _shellOpen.Margin = new Thickness(0, corner.Y + 6, right, 0);
        }

        // ---------- Boîte noire ----------

        private void OnBlackbox(object s, RoutedEventArgs e) => ToggleDrawer();

        private void ToggleDrawer(bool? open = null)
        {
            var show = open ?? Drawer.Visibility != Visibility.Visible;
            if (show == (Drawer.Visibility == Visibility.Visible)) return;
            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
            var a = new DoubleAnimation(show ? 460 : 0, show ? 0 : 460, TimeSpan.FromMilliseconds(220)) { EasingFunction = ease };
            if (show) Drawer.Visibility = Visibility.Visible;
            else a.Completed += (x, y) => Drawer.Visibility = Visibility.Collapsed;
            DrawerShift.BeginAnimation(TranslateTransform.XProperty, a);
        }

        private void OnEntryStarted(JournalEntry e)
        {
            // Une action lancée depuis n'importe où s'affiche ouverte : on voit la sortie sans changer de page.
            ToggleDrawer(true);
            JournalList.SelectedItem = e;
            JournalList.ScrollIntoView(e);
        }

        private void OnStopEntry(object s, RoutedEventArgs e)
        {
            if (((FrameworkElement)s).DataContext is JournalEntry x) x.Cancel?.Cancel();
        }

        private void OnCopyJournal(object s, RoutedEventArgs e)
        {
            Clipboard.SetText(Journal.ExportText());
            Toast.Show("Journal copié.", ToastKind.Success);
        }

        // ---------- Palette de commandes ----------

        private void BuildPalette()
        {
            foreach (var m in Nav.Visible)
                _paletteAll.Add(new PaletteItem { Glyph = m.Glyph, Title = m.Title, Sub = m.Tagline, Kind = "MODULE", Module = m.Id, Run = () => Nav.Go(m.Id) });
            if (Nav.Mode == AppMode.Poste)
            {
                _paletteAll.Add(new PaletteItem { Glyph = "\uE7F4", Title = "Disposition Bureau", Sub = "Fenêtres, barre des tâches et menu Démarrer, modules rangés par dossier", Kind = "DISPOSITION", Run = () => SetLayout("bureau") });
                _paletteAll.Add(new PaletteItem { Glyph = "\uE8A1", Title = "Disposition Dock", Sub = "Une page à la fois, modules dans le dock du bas", Kind = "DISPOSITION", Run = () => SetLayout("dock") });
            }
            foreach (var t in ThemeManager.All)
                _paletteAll.Add(new PaletteItem
                {
                    Glyph = "", Title = "Thème " + t.Name, Sub = t.Tagline, Kind = "THÈME",
                    Gated = t.Free ? (Feature?)null : Feature.AllThemes,
                    Run = () => Gate.PickTheme(t.Id)
                });
            foreach (var a in ActionCatalog.All)
                _paletteAll.Add(new PaletteItem { Glyph = "", Title = a.Title, Sub = a.Desc, Kind = a.Category.ToUpperInvariant(), Gated = Feature.Commands, NeedsAdmin = a.Locked, Script = a.Id + " " + a.Script, Run = async () => { if (await Gate.Pass(Feature.Commands)) await ActionRunner.Execute(a); } });
            foreach (var x in _paletteAll) x.Haystack = Normalize(x.Title + " " + x.Sub + " " + x.Kind + " " + x.Script);
        }

        private static string Normalize(string s)
        {
            var d = s.ToLowerInvariant().Normalize(System.Text.NormalizationForm.FormD);
            return new string(d.Where(c => System.Globalization.CharUnicodeInfo.GetUnicodeCategory(c) != System.Globalization.UnicodeCategory.NonSpacingMark).ToArray());
        }

        internal void OpenPalette()
        {
            // La carte s'ouvre sous le bouton, sans déborder d'une fenêtre étroite.
            if (Nav.Desktop)
            {
                // Bureau : la recherche est dans la barre des tâches, la palette s'ouvre juste au-dessus.
                PaletteCard.VerticalAlignment = VerticalAlignment.Bottom;
                PaletteCard.Margin = new Thickness(Math.Min(170, Math.Max(0, ActualWidth - PaletteCard.Width - 16)), 0, 0, 62);
            }
            else
            {
                var x = SearchBtn.TranslatePoint(new Point(0, 0), Palette).X;
                PaletteCard.VerticalAlignment = VerticalAlignment.Top;
                PaletteCard.Margin = new Thickness(Math.Max(0, Math.Min(x, ActualWidth - PaletteCard.Width - 16)), 56, 0, 0);
            }
            Palette.Visibility = Visibility.Visible;
            PaletteInput.Text = "";
            FilterPalette("");
            Dispatcher.BeginInvoke(new Action(() => { PaletteInput.Focus(); Keyboard.Focus(PaletteInput); }), DispatcherPriority.Input);
        }

        internal void ClosePalette() => Palette.Visibility = Visibility.Collapsed;

        private void FilterPalette(string q)
        {
            var words = Normalize(q).Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            var res = _paletteAll.Where(x => words.All(w => x.Haystack.Contains(w)))
                .OrderByDescending(x => words.Length > 0 && Normalize(x.Title).StartsWith(words[0]))
                .Take(40).ToList();
            PaletteList.ItemsSource = res;
            if (res.Count > 0) PaletteList.SelectedIndex = 0;
        }

        private void OnPaletteText(object s, TextChangedEventArgs e) => FilterPalette(PaletteInput.Text);

        private void OnPaletteKey(object s, KeyEventArgs e)
        {
            var i = PaletteList.SelectedIndex;
            if (e.Key == Key.Down) { PaletteList.SelectedIndex = Math.Min(i + 1, PaletteList.Items.Count - 1); PaletteList.ScrollIntoView(PaletteList.SelectedItem); e.Handled = true; }
            else if (e.Key == Key.Up) { PaletteList.SelectedIndex = Math.Max(i - 1, 0); PaletteList.ScrollIntoView(PaletteList.SelectedItem); e.Handled = true; }
            else if (e.Key == Key.Enter) { RunPaletteSelection(); e.Handled = true; }
        }

        internal void RunPaletteSelection()
        {
            if (PaletteList.SelectedItem is PaletteItem p) { ClosePalette(); p.Run(); }
        }

        private void OnPalettePick(object s, MouseButtonEventArgs e) => RunPaletteSelection();
        private void OnPaletteBackdrop(object s, MouseButtonEventArgs e) => ClosePalette();
        private void OnStopBubble(object s, MouseButtonEventArgs e) => e.Handled = true;

        // ---------- Dialogues ----------

        private Task<string> OpenDialog(string title, string text, string ok, Risk risk, string input)
        {
            DlgTitle.Text = title;
            DlgText.Text = text;
            DlgOk.Content = ok;
            DlgOk.Style = (Style)FindResource(risk == Risk.Danger ? "Btn.Danger" : "Btn.Primary");
            DlgInput.Visibility = input != null ? Visibility.Visible : Visibility.Collapsed;
            DlgInput.Text = input ?? "";
            DialogHost.Visibility = Visibility.Visible;
            _dlg = new TaskCompletionSource<string>();
            if (input != null) Dispatcher.BeginInvoke(new Action(() => { DlgInput.Focus(); DlgInput.SelectAll(); }), DispatcherPriority.Input);
            return _dlg.Task;
        }

        private void CloseDialog(string result)
        {
            DialogHost.Visibility = Visibility.Collapsed;
            _dlg?.TrySetResult(result);
        }

        private async Task<bool> ConfirmAsync(string title, string msg, string ok, Risk risk)
            => await OpenDialog(title, msg, ok, risk, null) != null;

        private Task<string> PromptAsync(string title, string label, string def)
            => OpenDialog(title, label, "Valider", Risk.Safe, def ?? "");

        private void OnDlgOk(object s, RoutedEventArgs e) => CloseDialog(DlgInput.Visibility == Visibility.Visible ? DlgInput.Text : "ok");
        private void OnDlgCancel(object s, RoutedEventArgs e) => CloseDialog(null);
        private void OnDlgKey(object s, KeyEventArgs e) { if (e.Key == Key.Enter) { CloseDialog(DlgInput.Text); e.Handled = true; } }

        // ---------- Notifications ----------

        private void ShowToast(string msg, ToastKind kind)
        {
            var key = kind == ToastKind.Success ? "B.Good" : kind == ToastKind.Warn ? "B.Warn" : kind == ToastKind.Error ? "B.Bad" : "B.Accent";
            var bar = new Border { Width = 3, CornerRadius = new CornerRadius(2), Margin = new Thickness(0, 0, 10, 0) };
            bar.SetResourceReference(Border.BackgroundProperty, key);
            var txt = new TextBlock { Text = msg, Style = (Style)FindResource("T.Body") };
            var dock = new DockPanel();
            dock.Children.Add(bar);
            dock.Children.Add(txt);
            var card = new Border { Style = (Style)FindResource("Glass"), Padding = new Thickness(12), Margin = new Thickness(0, 6, 0, 0), Child = dock };
            card.SetResourceReference(Border.BackgroundProperty, "B.Bg");
            Toasts.Children.Add(card);

            card.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(160)));
            var t = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
            t.Tick += (s, e) =>
            {
                t.Stop();
                var fade = new DoubleAnimation(0, TimeSpan.FromMilliseconds(220));
                fade.Completed += (x, y) => Toasts.Children.Remove(card);
                card.BeginAnimation(OpacityProperty, fade);
            };
            t.Start();
        }

        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);
    }
}

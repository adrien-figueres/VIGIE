using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Vigie.Core;

namespace Vigie.Views.Desktop
{
    /// <summary>
    /// Disposition Bureau du mode Poste, qui remplace toute l'interface de Vigie : tous les modules sur le bureau, rangés
    /// par groupe et ouverts d'un clic, chacun dans sa fenêtre ; barre des tâches avec recherche, terminaux, zone de notification
    /// et commandes de la fenêtre ; menu Démarrer. Les pages restent celles de MainWindow : le bureau ne fait que les ranger.
    /// </summary>
    public sealed class DesktopShell : Grid
    {
        private readonly Func<Module, UserControl> _resolve;
        private readonly Canvas _layer = new Canvas { ClipToBounds = true };
        private readonly WrapPanel _icons = new WrapPanel { Orientation = Orientation.Vertical, Margin = new Thickness(14, 14, 0, 8), HorizontalAlignment = HorizontalAlignment.Left };
        private readonly StackPanel _tasks = new StackPanel { Orientation = Orientation.Horizontal };
        private readonly List<DesktopWindow> _windows = new List<DesktopWindow>();
        private readonly Dictionary<DesktopWindow, Button> _taskButtons = new Dictionary<DesktopWindow, Button>();
        private readonly TextBlock _clock = new TextBlock { FontSize = 12, FontWeight = FontWeights.SemiBold, TextAlignment = TextAlignment.Right };
        private readonly TextBlock _date = new TextBlock { FontSize = 10.5, TextAlignment = TextAlignment.Right };
        private readonly TextBlock _cpu = new TextBlock { FontSize = 11.5, Width = 34 }, _ram = new TextBlock { FontSize = 11.5, Width = 34 };
        private readonly Grid _startHost = new Grid { Visibility = Visibility.Collapsed, Background = Brushes.Transparent };
        private readonly Border _start;
        private readonly WallpaperPicker _picker = new WallpaperPicker();

        /// <summary>Ouvre le choix du fond d'écran (clic droit sur le bureau, menu Démarrer).</summary>
        public void OpenWallpaper()
        {
            CloseStart();
            _picker.Open();
            UpdateCover();
        }

        public void CloseWallpaper() => _picker.Close();
        private readonly TextBox _search = new TextBox { FontSize = 14, Padding = new Thickness(12, 8, 12, 8) };
        private readonly StackPanel _startList = new StackPanel();
        private readonly Button _startBtn, _elevate, _maxBtn;
        private readonly Border _ghost;
        private readonly TextBlock _modeText = new TextBlock { FontSize = 11.5, Margin = new Thickness(0, 2, 0, 0) };

        /// <summary>Boutons des invites de commande : chaque panneau s'ouvre au-dessus du sien.</summary>
        internal Button CmdButton { get; }
        internal Button PsButton { get; }
        private int _z, _cascade;
        private List<DesktopWindow> _shownBeforePeek;

        /// <summary>Au moins une fenêtre visible : MainWindow assombrit alors le fond animé.</summary>
        public event Action<bool> Busy;

        public DesktopShell(Func<Module, UserControl> resolve)
        {
            _resolve = resolve;
            RowDefinitions.Add(new RowDefinition());
            RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            // Bureau : icônes, puis calque des fenêtres par-dessus.
            var desk = new Grid { Background = Brushes.Transparent };
            desk.ContextMenu = DeskMenu();
            // Le menu du bureau ne s'ouvre que sur le bureau : un clic droit dans une fenêtre remonterait jusqu'ici.
            desk.ContextMenuOpening += (s, e) =>
            {
                if (!IsDesk(e.OriginalSource as DependencyObject))
                {
                    e.Handled = true;
                }
            };
            _icons.CacheMode = new BitmapCache { SnapsToDevicePixels = true };
            desk.Children.Add(_icons);
            desk.Children.Add(_layer);
            _layer.SizeChanged += (s, e) =>
            {
                foreach (var w in _windows)
                {
                    w.Fit(e.NewSize);
                }
                UpdateCover();
            };
            // Le calque ne prend les clics que sur ses fenêtres : ailleurs, ils traversent jusqu'aux icônes.
            _layer.Background = null;
            Children.Add(desk);

            // Barre des tâches : Démarrer, recherche et terminaux à gauche, fenêtres au milieu, notification et fenêtre de Vigie à droite.
            _startBtn = new Button { Style = Res<Style>("Btn.Ghost"), Padding = new Thickness(10, 5, 12, 5), ToolTip = "Menu Démarrer : tous les modules, rangés par groupe", Focusable = false };
            _startBtn.Content = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Children =
                {
                    new Image { Source = Res<ImageSource>("Img.Mascot"), Width = 24, Height = 24, Margin = new Thickness(0, 0, 8, 0) },
                    Themed(new TextBlock { Text = "VIGIE", FontFamily = Res<FontFamily>("FontNum"), FontSize = 15, FontWeight = FontWeights.Bold, VerticalAlignment = VerticalAlignment.Center }, "B.Gradient")
                }
            };
            _startBtn.Click += (s, e) => ToggleStart();

            var search = new Button { Style = Res<Style>("Btn"), Padding = new Thickness(11, 6, 11, 6), Margin = new Thickness(6, 0, 4, 0), Width = 250, HorizontalContentAlignment = HorizontalAlignment.Stretch, Focusable = false, ToolTip = "Chercher une commande, un module, un réglage (Ctrl K)" };
            var searchGrid = new DockPanel();
            var kbd = new Border { Style = Res<Style>("Chip"), Padding = new Thickness(6, 1, 6, 1), Child = new TextBlock { Text = "Ctrl K", Style = Res<Style>("T.Label"), FontSize = 10 } };
            DockPanel.SetDock(kbd, Dock.Right);
            searchGrid.Children.Add(kbd);
            searchGrid.Children.Add(Themed(new TextBlock { Text = "\uE721", Style = Res<Style>("T.Icon"), FontSize = 12 }, "B.Dim"));
            searchGrid.Children.Add(Themed(new TextBlock { Text = "Rechercher", FontSize = 12.5, Margin = new Thickness(9, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center }, "B.Dim"));
            search.Content = searchGrid;
            search.Click += (s, e) =>
            {
                CloseStart();
                Host?.OpenPalette();
            };

            PsButton = Launcher("PS", "Invite PowerShell intégrée", b => Host?.TogglePs(b));
            CmdButton = Launcher("CMD", "Invite de commande (CMD) intégrée", b => Host?.ToggleCmd(b));

            var left = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Children = { _startBtn, search, PsButton, CmdButton } };

            // Zone de notification
            var tray = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            _ghost = new Border { Style = Res<Style>("Chip"), Margin = new Thickness(0, 0, 8, 0), ToolTip = "Mode Fantôme : Vigie n'écrit rien sur le disque",
                Child = Themed(new TextBlock { Text = "FANTÔME", Style = Res<Style>("T.Label") }, "B.Accent") };
            _ghost.SetResourceReference(Border.BackgroundProperty, "B.AccentSoft");
            tray.Children.Add(_ghost);
            _elevate = TrayIcon("\uE7EF", "", () => Host?.Elevate());
            tray.Children.Add(_elevate);
            tray.Children.Add(BuildBell());
            tray.Children.Add(TrayIcon("\uE9D9", "Boîte noire : tout ce que Vigie a fait (Ctrl J)", () => Host?.ToggleBlackbox()));
            tray.Children.Add(Spaced(Label("CPU"), 10));
            tray.Children.Add(Spaced(Themed(_cpu, "B.Text"), 5));
            tray.Children.Add(Spaced(Label("RAM"), 4));
            tray.Children.Add(Spaced(Themed(_ram, "B.Text"), 5));
            _cpu.FontFamily = _ram.FontFamily = Res<FontFamily>("FontNum");
            var clock = new StackPanel { Margin = new Thickness(8, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center, Children = { Themed(_clock, "B.Text"), Themed(_date, "B.Dim") } };
            tray.Children.Add(clock);
            tray.Children.Add(Separator());
            // Commandes de la fenêtre de Vigie elle-même : la barre du haut n'existe plus en Bureau.
            tray.Children.Add(TrayIcon("\uE921", "Réduire Vigie", () =>
            {
                var w = Window.GetWindow(this);
                if (w != null)
                {
                    w.WindowState = WindowState.Minimized;
                }
            }, 9));
            _maxBtn = TrayIcon("\uE922", "Agrandir ou restaurer Vigie", ToggleHostMaximize, 9);
            tray.Children.Add(_maxBtn);
            tray.Children.Add(TrayIcon("\uE8BB", "Quitter Vigie", () => Window.GetWindow(this)?.Close(), 9));
            var peek = new Button { Style = Res<Style>("Btn.Ghost"), Width = 8, Height = 34, Margin = new Thickness(4, 0, 0, 0), Padding = new Thickness(0), Focusable = false, ToolTip = "Afficher le bureau" };
            peek.Click += (s, e) => PeekDesktop();
            tray.Children.Add(peek);

            var bar = new DockPanel { LastChildFill = true, Background = Brushes.Transparent };
            DockPanel.SetDock(left, Dock.Left);
            DockPanel.SetDock(tray, Dock.Right);
            var sep = Separator();
            DockPanel.SetDock(sep, Dock.Left);
            bar.Children.Add(left);
            bar.Children.Add(tray);
            bar.Children.Add(sep);
            bar.Children.Add(new ScrollViewer { HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled, Content = _tasks });

            var taskbar = new Border { Style = Res<Style>("Glass"), CornerRadius = new CornerRadius(14), Padding = new Thickness(6, 4, 6, 4), Margin = new Thickness(8, 4, 8, 8), Child = bar };
            taskbar.CacheMode = new BitmapCache { SnapsToDevicePixels = true };
            // La barre des tâches tient lieu de barre de titre : on y attrape la fenêtre de Vigie, double-clic pour agrandir.
            bar.MouseLeftButtonDown += (s, e) =>
            {
                if (e.ClickCount == 2)
                {
                    ToggleHostMaximize();
                    return;
                }
                var w = Window.GetWindow(this);
                if (w != null && w.WindowState == WindowState.Normal && e.ButtonState == MouseButtonState.Pressed)
                {
                    w.DragMove();
                }
            };
            SetRow(taskbar, 1);
            Children.Add(taskbar);

            // Menu Démarrer : un calque transparent ferme le menu au clic en dehors.
            _start = BuildStart();
            _startHost.Children.Add(_start);
            _startHost.MouseDown += (s, e) =>
            {
                if (e.OriginalSource == _startHost)
                {
                    CloseStart();
                }
            };
            SetRowSpan(_startHost, 2);
            Children.Add(_startHost);

            // Fond d'écran : panneau au-dessus de la barre des tâches, fermé au clic en dehors.
            _picker.Closed += UpdateCover;
            Wallpaper.Changed += BuildIcons;
            SetRowSpan(_picker, 2);
            Children.Add(_picker);

            BuildIcons();
            RefreshStart();

            var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            timer.Tick += (s, e) => Tick();
            Loaded += (s, e) =>
            {
                Tick();
                timer.Start();
                var w = Window.GetWindow(this);
                if (w != null && !_hooked)
                {
                    _hooked = true;
                    w.StateChanged += (x, y) => UpdateMaxGlyph();
                }
                UpdateMaxGlyph();
                UpdateTray();
            };
            Unloaded += (s, e) => timer.Stop();
            Telemetry.Tick += () =>
            {
                _cpu.Text = Fmt.Pct(Telemetry.Cpu);
                _ram.Text = Fmt.Pct(Telemetry.Ram);
            };
            PreviewKeyDown += OnKey;
        }

        private static T Res<T>(string key) => (T)Application.Current.FindResource(key);

        private bool _hooked;

        private MainWindow Host => Window.GetWindow(this) as MainWindow;

        private static Border Separator()
        {
            var b = new Border { Width = 1, Height = 22, Margin = new Thickness(6, 0, 6, 0) };
            b.SetResourceReference(Border.BackgroundProperty, "B.Stroke");
            return b;
        }

        private Button Launcher(string text, string tip, Action<Button> run)
        {
            var b = new Button { Style = Res<Style>("Btn.Ghost"), Padding = new Thickness(9, 5, 9, 5), Margin = new Thickness(2, 0, 0, 0), ToolTip = tip, Focusable = false };
            var icon = new TextBlock { Text = "\uE756", Style = Res<Style>("T.Icon"), FontSize = 12 };
            icon.SetBinding(TextBlock.ForegroundProperty, new System.Windows.Data.Binding("Foreground") { RelativeSource = new System.Windows.Data.RelativeSource(System.Windows.Data.RelativeSourceMode.FindAncestor, typeof(Button), 1) });
            b.Content = new StackPanel { Orientation = Orientation.Horizontal, Children = { icon, new TextBlock { Text = text, Margin = new Thickness(6, 0, 0, 0), FontSize = 11.5, FontWeight = FontWeights.SemiBold } } };
            b.Click += (s, e) =>
            {
                CloseStart();
                run(b);
            };
            return b;
        }

        private Button TrayIcon(string glyph, string tip, Action run, double size = 14)
        {
            var b = new Button { Style = Res<Style>("Btn.Icon"), Content = glyph, FontSize = size, ToolTip = tip, Focusable = false, Padding = new Thickness(size < 12 ? 11 : 8) };
            b.Click += (s, e) => run();
            return b;
        }

        // ---------- Notifications ----------

        /// <summary>Alerte rangée derrière la cloche de la barre des tâches, plutôt qu'un bandeau en travers de l'écran.</summary>
        private sealed class Notice
        {
            public string Key, Title, Detail, Tip, ActionText;
            public Action Action;
        }

        public const string UpdateNotice = "update";
        private readonly List<Notice> _notices = new List<Notice>();
        private Button _bell;
        private Border _bellDot;
        private System.Windows.Controls.Primitives.Popup _bellPopup;
        private StackPanel _bellList;

        private FrameworkElement BuildBell()
        {
            _bell = TrayIcon("", "Notifications", ToggleNotices);
            _bellDot = new Border { Width = 8, Height = 8, CornerRadius = new CornerRadius(4), HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(0, 5, 5, 0), IsHitTestVisible = false, Visibility = Visibility.Collapsed };
            _bellDot.SetResourceReference(Border.BackgroundProperty, "B.Warn");
            _bellList = new StackPanel();
            var card = new Border { Width = 380, CornerRadius = new CornerRadius(12), BorderThickness = new Thickness(1), Padding = new Thickness(14, 12, 14, 12), Margin = new Thickness(0, 0, 0, 8),
                Child = new StackPanel { Children = { new TextBlock { Text = "NOTIFICATIONS", Style = Res<Style>("T.Label"), Margin = new Thickness(0, 0, 0, 8) }, _bellList } } };
            card.SetResourceReference(Border.BackgroundProperty, "B.Bg");
            card.SetResourceReference(Border.BorderBrushProperty, "B.Stroke");
            // Le popup hérite la police de la cloche, une police d'icônes : sans cela, le texte sort en symboles.
            System.Windows.Documents.TextElement.SetFontFamily(card, Res<FontFamily>("FontUi"));
            TextOptions.SetTextFormattingMode(card, TextFormattingMode.Display);
            _bellPopup = new System.Windows.Controls.Primitives.Popup
            {
                PlacementTarget = _bell, Placement = System.Windows.Controls.Primitives.PlacementMode.Top, StaysOpen = false,
                AllowsTransparency = true, PopupAnimation = System.Windows.Controls.Primitives.PopupAnimation.Fade, Child = card
            };
            var host = new Grid { Children = { _bell, _bellDot } };
            UpdateBell();
            Vigie.Visual.Pulse.Set(_bell, _bellPulsing);
            return host;
        }

        private bool _bellPulsing;

        /// <summary>La cloche clignote légèrement tant qu'une mise à jour attend.</summary>
        public void PulseBell(bool on)
        {
            _bellPulsing = on;
            if (_bell != null)
            {
                Vigie.Visual.Pulse.Set(_bell, on);
            }
        }

        /// <summary>Ajoute ou remplace l'alerte de même clé ; la cloche passe en orange tant qu'il en reste une.</summary>
        public void Notify(string key, string title, string detail, string tip = null, string actionText = null, Action action = null)
        {
            _notices.RemoveAll(n => n.Key == key);
            _notices.Add(new Notice { Key = key, Title = title, Detail = detail, Tip = tip, ActionText = actionText, Action = action });
            UpdateBell();
        }

        private void ToggleNotices()
        {
            CloseStart();
            RenderNotices();
            _bellPopup.IsOpen = !_bellPopup.IsOpen;
        }

        private void RenderNotices()
        {
            _bellList.Children.Clear();
            if (_notices.Count == 0)
            {
                _bellList.Children.Add(Themed(new TextBlock { Text = "Aucune notification.", FontSize = 12.5 }, "B.Dim"));
                return;
            }
            foreach (var n in _notices)
            {
                var icon = Themed(new TextBlock { Text = "", Style = Res<Style>("T.Icon"), FontSize = 15, Margin = new Thickness(0, 1, 10, 0), VerticalAlignment = VerticalAlignment.Top }, "B.Warn");
                var text = new StackPanel { Children =
                {
                    Themed(new TextBlock { Text = n.Title, FontSize = 12.5, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap }, "B.Text"),
                    Themed(new TextBlock { Text = n.Detail, FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 3, 0, 0) }, "B.Dim")
                } };
                if (n.Tip != null)
                {
                    text.Children.Add(Themed(new TextBlock { Text = n.Tip, FontSize = 11, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 0) }, "B.Dim"));
                }
                var buttons = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 8, 0, 0) };
                if (n.Action != null)
                {
                    var go = new Button { Style = Res<Style>("Btn.Primary"), Content = n.ActionText, Padding = new Thickness(10, 4, 10, 4), Margin = new Thickness(0, 0, 6, 0), Focusable = false };
                    var act = n.Action;
                    go.Click += (s, e) =>
                    {
                        _bellPopup.IsOpen = false;
                        act();
                    };
                    buttons.Children.Add(go);
                }
                var drop = new Button { Style = Res<Style>("Btn"), Content = "Masquer", Padding = new Thickness(10, 4, 10, 4), Focusable = false };
                var notice = n;
                drop.Click += (s, e) =>
                {
                    _notices.Remove(notice);
                    if (notice.Key == UpdateNotice)
                    {
                        PulseBell(false);
                    }
                    UpdateBell();
                    RenderNotices();
                };
                buttons.Children.Add(drop);
                text.Children.Add(buttons);
                var row = new DockPanel { Margin = new Thickness(0, 0, 0, 10) };
                DockPanel.SetDock(icon, Dock.Left);
                row.Children.Add(icon);
                row.Children.Add(text);
                _bellList.Children.Add(row);
            }
        }

        private void UpdateBell()
        {
            if (_bell == null)
            {
                return;
            }
            var any = _notices.Count > 0;
            _bellDot.Visibility = any ? Visibility.Visible : Visibility.Collapsed;
            _bell.ToolTip = any ? _notices.Count + " notification" + (_notices.Count > 1 ? "s" : "") + " : " + _notices[0].Title : "Aucune notification";
            if (any)
            {
                _bell.SetResourceReference(Control.ForegroundProperty, "B.Warn");
            }
            else
            {
                _bell.ClearValue(Control.ForegroundProperty);
            }
        }

        private void ToggleHostMaximize()
        {
            var w = Window.GetWindow(this);
            if (w != null)
            {
                w.WindowState = w.WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
            }
        }

        private void UpdateMaxGlyph()
        {
            var w = Window.GetWindow(this);
            _maxBtn.Content = w?.WindowState == WindowState.Maximized ? "\uE923" : "\uE922";
        }

        /// <summary>Droits et mode Fantôme : ce que montrait la barre du haut, en icônes de notification.</summary>
        public void UpdateTray()
        {
            _elevate.ToolTip = Elevation.IsAdmin ? "Vigie tourne en administrateur" : "Vigie tourne sans droits administrateur : cliquer pour relancer en administrateur et débloquer toutes les actions";
            _elevate.SetResourceReference(Control.ForegroundProperty, Elevation.IsAdmin ? "B.Good" : "B.Warn");
            _elevate.IsHitTestVisible = true;
            _ghost.Visibility = Settings.Current.Ghost ? Visibility.Visible : Visibility.Collapsed;
        }

        private static T Themed<T>(T t, string brush) where T : TextBlock
        {
            t.SetResourceReference(TextBlock.ForegroundProperty, brush);
            return t;
        }

        private static TextBlock Label(string text) => new TextBlock { Text = text, Style = Res<Style>("T.Label"), VerticalAlignment = VerticalAlignment.Center };

        private static FrameworkElement Spaced(FrameworkElement e, double left)
        {
            e.Margin = new Thickness(left, 0, 0, 0);
            e.VerticalAlignment = VerticalAlignment.Center;
            return e;
        }

        private void Tick()
        {
            var now = DateTime.Now;
            var fr = CultureInfo.GetCultureInfo("fr-FR");
            _clock.Text = now.ToString("HH:mm", fr);
            _date.Text = now.ToString("ddd d MMM", fr);
            _clock.ToolTip = now.ToString("dddd d MMMM yyyy", fr);
        }

        private static IEnumerable<Module> Modules => Nav.Visible;

        /// <summary>Page de la fenêtre au premier plan, pour un fichier déposé.</summary>
        public UIElement ActiveBody => _windows.FirstOrDefault(x => x.IsActive && !x.Minimized)?.Body;

        private bool IsDesk(DependencyObject o)
        {
            for (; o != null; o = VisualTreeHelper.GetParent(o) ?? LogicalTreeHelper.GetParent(o))
            {
                if (o is DesktopWindow)
                {
                    return false;
                }
                if (o == _icons || o == _layer)
                {
                    return true;
                }
            }
            return true;
        }

        // ---------- Bureau ----------

        private ContextMenu DeskMenu()
        {
            var m = new ContextMenu();
            void Item(string text, Action run)
            {
                var i = new MenuItem { Header = text };
                i.Click += (s, e) => run();
                m.Items.Add(i);
            }
            Item("Changer de fond d'écran…", OpenWallpaper);
            m.Items.Add(new Separator());
            Item("Afficher le bureau", PeekDesktop);
            Item("Réorganiser les fenêtres en cascade", Cascade);
            Item("Fermer toutes les fenêtres", () =>
            {
                foreach (var w in _windows.ToList())
                {
                    Close(w);
                }
            });
            Item("Thèmes et disposition…", () => Nav.Go("settings"));
            Item("Revenir au dock", () => (Window.GetWindow(this) as MainWindow)?.SetLayout("dock"));
            return m;
        }

        /// <summary>
        /// Tous les modules sont sur le bureau, chacun à un clic, rangés en groupes encadrés : on ne traverse plus de dossier.
        /// Les groupes s'empilent en colonnes de deux icônes, de haut en bas puis vers la droite.
        /// </summary>
        private void BuildIcons()
        {
            _icons.Children.Clear();
            foreach (var g in Nav.Groups)
            {
                var items = Modules.Where(m => m.Group == g.Id).ToList();
                if (items.Count == 0)
                {
                    continue;
                }
                var gl = Themed(new TextBlock { Text = g.Glyph, Style = Res<Style>("T.Icon"), FontSize = 11, Margin = new Thickness(0, 0, 7, 0) }, "B.Accent");
                var head = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(6, 0, 0, 4), ToolTip = g.Tagline,
                    Children = { gl, new TextBlock { Text = g.Title.ToUpperInvariant(), Style = Res<Style>("T.Label"), FontSize = 10 } } };
                var wrap = new WrapPanel { Width = 2 * CellWidth };
                foreach (var m in items)
                {
                    wrap.Children.Add(Icon(m));
                }
                var fence = new Border { CornerRadius = new CornerRadius(14), BorderThickness = new Thickness(1), Padding = new Thickness(6, 8, 6, 2), Margin = new Thickness(0, 0, 10, 10),
                    Child = new StackPanel { Children = { head, wrap } } };
                // Sur une image ou un dégradé, le cadre devient un panneau dépoli : noms d'icônes lisibles quel que soit le fond.
                fence.SetResourceReference(Border.BackgroundProperty, Wallpaper.Animated ? "B.PanelHi" : "B.Panel");
                fence.SetResourceReference(Border.BorderBrushProperty, "B.Stroke");
                _icons.Children.Add(fence);
            }
        }

        private const double CellWidth = 86;

        /// <summary>Icône de module : un seul clic l'ouvre, comme dans un menu ; la fenêtre déjà ouverte revient devant.</summary>
        private Border Icon(Module m)
        {
            var tile = IconArt.Tile(m, 48);
            var visual = new Grid { Width = 48, Height = 48, HorizontalAlignment = HorizontalAlignment.Center, Children = { tile } };

            var label = new TextBlock
            {
                Text = m.Title, FontSize = 11.5, FontWeight = FontWeights.SemiBold, TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap,
                LineHeight = 14, LineStackingStrategy = LineStackingStrategy.BlockLineHeight, MaxHeight = 28, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 5, 0, 0)
            };
            label.SetResourceReference(TextBlock.ForegroundProperty, "B.Text");

            var cell = new Border
            {
                Width = CellWidth, Height = 92, Padding = new Thickness(3, 6, 3, 4), Margin = new Thickness(0, 0, 0, 4), CornerRadius = new CornerRadius(10),
                Background = Brushes.Transparent, Child = new StackPanel { Children = { visual, label } },
                ToolTip = m.Title + " : " + m.Tagline, Focusable = true, Cursor = Cursors.Hand
            };
            cell.MouseEnter += (s, e) => cell.SetResourceReference(Border.BackgroundProperty, "B.Hover");
            cell.MouseLeave += (s, e) => cell.Background = Brushes.Transparent;
            cell.MouseLeftButtonUp += (s, e) =>
            {
                Nav.Go(m.Id, cell.PointToScreen(new Point(cell.ActualWidth / 2, 30)));
                e.Handled = true;
            };
            cell.KeyDown += (s, e) =>
            {
                if (e.Key == Key.Enter)
                {
                    Nav.Go(m.Id);
                    e.Handled = true;
                }
            };
            return cell;
        }

        // ---------- Fenêtres ----------

        /// <summary>Ouvre le module dans sa fenêtre, ou ramène celle-ci au premier plan si elle existe déjà.</summary>
        public void Open(Module m, Point? origin)
        {
            CloseStart();
            var w = _windows.FirstOrDefault(x => x.Key == m.Id);
            if (w == null)
            {
                var page = _resolve(m);
                if (page == null)
                {
                    return;
                }
                w = NewWindow(m.Id, m, m.Title, m.Glyph, page);
                w.Pop(Local(origin));
            }
            Show(w);
        }

        /// <summary>Banc d'essai : 1 agrandit la fenêtre active.</summary>
        internal void Arrange(int how)
        {
            var w = _windows.FirstOrDefault(x => x.IsActive);
            if (how == 1 && w != null && !w.Maximized)
            {
                w.ToggleMaximize();
            }
        }

        private Point? Local(Point? screen)
        {
            if (!screen.HasValue || PresentationSource.FromVisual(_layer) == null)
            {
                return null;
            }
            return _layer.PointFromScreen(screen.Value);
        }

        /// <summary>Bord gauche des nouvelles fenêtres : à droite des icônes s'il reste la place d'une page lisible.</summary>
        private double Left(Size area) => Math.Max(10, Math.Min(_icons.ActualWidth + 20, area.Width - 1000));

        private DesktopWindow NewWindow(string key, Module m, string title, string glyph, UIElement body)
        {
            var w = new DesktopWindow(key, m, title, glyph);
            w.ActivateRequested += x => Activate(x);
            w.CloseRequested += Close;
            w.MinimizeRequested += Minimize;
            w.Moved += x => UpdateCover();

            // En cascade depuis le coin haut gauche, à droite des icônes, sans déborder du bureau.
            var area = new Size(Math.Max(700, _layer.ActualWidth), Math.Max(460, _layer.ActualHeight));
            var left = Left(area);
            var step = 30 * (_cascade++ % 6);
            var width = Math.Min(1180, area.Width - left - step - 16);
            var height = Math.Min(820, area.Height - step - 20);
            w.Place(new Rect(left + step, 10 + step, width, height));
            _layer.Children.Add(w);
            w.SetBody(body);
            _windows.Add(w);
            AddTask(w);
            // Fenêtre qui ne tient pas : on l'ouvre agrandie, une page à l'étroit se lit mal.
            if (area.Width - left < 900)
            {
                w.ToggleMaximize();
            }
            return w;
        }

        private void Show(DesktopWindow w)
        {
            var wasHidden = w.Minimized || !w.IsVisible;
            w.SetMinimized(false);
            Activate(w);
            if (wasHidden)
            {
                (w.Body as IPage)?.OnEnter();
            }
            _shownBeforePeek = null;
            UpdateBusy();
        }

        private void Activate(DesktopWindow w)
        {
            if (w.IsActive && Panel.GetZIndex(w) == _z)
            {
                return;
            }
            foreach (var x in _windows)
            {
                if (x != w && x.IsActive)
                {
                    x.SetActive(false);
                }
            }
            Panel.SetZIndex(w, ++_z);
            w.SetActive(true);
            w.ScanNative();
            if (w.Module != null)
            {
                Nav.SetCurrent(w.Module.Id);
            }
            UpdateTasks();
            UpdateCover();
        }

        private void Minimize(DesktopWindow w)
        {
            if (w.Minimized)
            {
                return;
            }
            w.SetMinimized(true);
            (w.Body as IPage)?.OnLeave();
            w.SetActive(false);
            ActivateTop();
        }

        /// <summary>Fermer range la page sans la détruire : terminaux et sessions survivent, comme en dock.</summary>
        public void Close(DesktopWindow w)
        {
            if (!w.Minimized)
            {
                (w.Body as IPage)?.OnLeave();
            }
            var body = w.TakeBody();
            if (body != null && w.Module != null)
            {
                body.Visibility = Visibility.Collapsed;
            }
            _layer.Children.Remove(w);
            _windows.Remove(w);
            if (_taskButtons.TryGetValue(w, out var b))
            {
                _tasks.Children.Remove(b);
                _taskButtons.Remove(w);
            }
            if (_windows.Count == 0)
            {
                _cascade = 0;
            }
            ActivateTop();
        }

        private void ActivateTop()
        {
            var top = _windows.Where(x => !x.Minimized).OrderByDescending(Panel.GetZIndex).FirstOrDefault();
            if (top != null)
            {
                Activate(top);
            }
            else
            {
                foreach (var x in _windows)
                {
                    x.SetActive(false);
                }
                Nav.SetCurrent(Nav.HomeId);
                UpdateTasks();
                UpdateCover();
            }
            UpdateBusy();
        }

        /// <summary>Change de disposition ou de mode : chaque page quitte sa fenêtre et redevient libre.</summary>
        public void Reset()
        {
            CloseStart();
            _picker.Close();
            foreach (var w in _windows.ToList())
            {
                Close(w);
            }
            _z = 0;
        }

        /// <summary>Afficher le bureau : réduit tout, un second clic rend les fenêtres telles qu'elles étaient.</summary>
        private void PeekDesktop()
        {
            if (_shownBeforePeek != null)
            {
                var back = _shownBeforePeek;
                _shownBeforePeek = null;
                foreach (var w in back.OrderBy(Panel.GetZIndex))
                {
                    if (_windows.Contains(w))
                    {
                        Show(w);
                    }
                }
                return;
            }
            var shown = _windows.Where(x => !x.Minimized).ToList();
            foreach (var w in shown)
            {
                Minimize(w);
            }
            _shownBeforePeek = shown.Count > 0 ? shown : null;
        }

        private void Cascade()
        {
            _cascade = 0;
            foreach (var w in _windows.OrderBy(Panel.GetZIndex))
            {
                if (w.Maximized)
                {
                    w.ToggleMaximize();
                }
                var step = 30 * (_cascade++ % 6);
                var b = w.Bounds;
                w.Place(new Rect(Left(new Size(_layer.ActualWidth, _layer.ActualHeight)) + step, 10 + step, b.Width, b.Height));
            }
            UpdateCover();
        }

        private void UpdateBusy() => Busy?.Invoke(_windows.Any(x => !x.Minimized));

        /// <summary>
        /// Une fenêtre native (application embarquée, écran de VM) passe devant tout le WPF : recouverte par une autre fenêtre
        /// ou par le menu Démarrer, on la masque derrière un voile jusqu'à ce qu'elle revienne devant.
        /// </summary>
        private void UpdateCover()
        {
            var startOpen = _startHost.Visibility == Visibility.Visible || _picker.IsOpen;
            var shown = _windows.Where(x => !x.Minimized).ToList();
            foreach (var w in shown)
            {
                if (!w.HasNative)
                {
                    w.SetCovered(false);
                    continue;
                }
                var z = Panel.GetZIndex(w);
                var r = w.Bounds;
                var covered = startOpen || shown.Any(o => o != w && Panel.GetZIndex(o) > z && o.Bounds.IntersectsWith(r));
                w.SetCovered(covered);
            }
        }

        // ---------- Barre des tâches ----------

        private void AddTask(DesktopWindow w)
        {
            var icon = IconArt.Tile(w.Module, 20, w.Glyph);
            icon.VerticalAlignment = VerticalAlignment.Center;
            var text = new TextBlock { Text = w.Title, FontSize = 12, FontWeight = FontWeights.SemiBold, Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center, MaxWidth = 140, TextTrimming = TextTrimming.CharacterEllipsis };
            var line = new Border { Height = 3, Width = 18, CornerRadius = new CornerRadius(2), Margin = new Thickness(0, 3, 0, 0) };
            line.SetResourceReference(Border.BackgroundProperty, "B.Accent");
            var b = new Button
            {
                Style = Res<Style>("Btn.Ghost"), Padding = new Thickness(10, 5, 10, 2), Margin = new Thickness(0, 0, 4, 0), Focusable = false, ToolTip = w.Title,
                Content = new StackPanel { Children = { new StackPanel { Orientation = Orientation.Horizontal, Children = { icon, text } }, line } },
                Tag = line
            };
            b.Click += (s, e) =>
            {
                // Comme sous Windows : la fenêtre active se réduit, une autre revient au premier plan.
                if (w.IsActive && !w.Minimized)
                {
                    Minimize(w);
                }
                else
                {
                    Show(w);
                }
            };
            b.ContextMenu = new ContextMenu();
            var close = new MenuItem { Header = "Fermer la fenêtre" };
            close.Click += (s, e) => Close(w);
            b.ContextMenu.Items.Add(close);
            _taskButtons[w] = b;
            _tasks.Children.Add(b);
        }

        private void UpdateTasks()
        {
            foreach (var kv in _taskButtons)
            {
                var line = (Border)kv.Value.Tag;
                line.Width = kv.Key.IsActive ? 18 : 8;
                line.Opacity = kv.Key.Minimized ? .35 : 1;
                if (kv.Key.IsActive)
                {
                    kv.Value.SetResourceReference(BackgroundProperty, "B.Hover");
                }
                else
                {
                    kv.Value.ClearValue(BackgroundProperty);
                }
            }
        }

        // ---------- Menu Démarrer ----------

        private Border BuildStart()
        {
            _search.TextChanged += (s, e) => RefreshStart();
            _search.PreviewKeyDown += (s, e) =>
            {
                if (e.Key == Key.Enter)
                {
                    var first = Matches().FirstOrDefault();
                    if (first != null)
                    {
                        Nav.Go(first.Id);
                    }
                    e.Handled = true;
                }
            };
            var hint = new TextBlock { Text = "Chercher un module…", IsHitTestVisible = false, Margin = new Thickness(14, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center, FontSize = 14 };
            hint.SetResourceReference(TextBlock.ForegroundProperty, "B.Dim");
            _search.TextChanged += (s, e) => hint.Visibility = _search.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            var searchBox = new Grid { Children = { _search, hint } };

            Button Foot(string glyph, string tip, Action run)
            {
                var b = new Button { Style = Res<Style>("Btn.Icon"), Content = glyph, ToolTip = tip, Focusable = false };
                b.Click += (s, e) => run();
                return b;
            }
            var foot = new DockPanel { Margin = new Thickness(0, 10, 0, 0) };
            var right = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Right,
                Children =
                {
                    Foot("", "Réglages", () => Nav.Go("settings")),
                    Foot("", "Changer de fond d'écran", () =>
                    {
                        CloseStart();
                        OpenWallpaper();
                    }),
                    Foot("", "Revenir à la disposition dock", () =>
                    {
                        CloseStart();
                        (Window.GetWindow(this) as MainWindow)?.SetLayout("dock");
                    }),
                    Foot("", "Quitter Vigie", () => Window.GetWindow(this)?.Close())
                }
            };
            foot.Children.Add(right);
            var footLine = new Border { Height = 1, Margin = new Thickness(0, 10, 0, 0) };
            footLine.SetResourceReference(Border.BackgroundProperty, "B.Stroke");
            var credit = new TextBlock { Text = "Application créée par Adrien FIGUERES", Style = Res<Style>("T.Label"), FontWeight = FontWeights.Normal, FontSize = 10, Margin = new Thickness(10, 6, 0, 0), Opacity = .7 };

            // En-tête : la machine et le mode, que montrait la barre du haut.
            var modeBtn = new Button { Style = Res<Style>("Btn"), Padding = new Thickness(10, 4, 10, 4), Focusable = false, ToolTip = "Passer en mode Poste ou Serveur AD", VerticalAlignment = VerticalAlignment.Center,
                Content = new TextBlock { Text = "Changer de mode", FontSize = 11.5 } };
            modeBtn.Click += (s, e) =>
            {
                CloseStart();
                Host?.ChooseMode();
            };
            var who = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Children = { Themed(new TextBlock { Text = Environment.MachineName, FontSize = 15, FontWeight = FontWeights.SemiBold }, "B.Text"), Themed(_modeText, "B.Dim") } };
            _modeText.Text = "Poste de travail · Windows " + (Environment.Is64BitOperatingSystem ? "64 bits" : "32 bits");
            var header = new DockPanel { Margin = new Thickness(2, 0, 0, 12) };
            DockPanel.SetDock(modeBtn, Dock.Right);
            var owl = new Image { Source = Res<ImageSource>("Img.Mascot"), Width = 34, Height = 34, Margin = new Thickness(0, 0, 10, 0) };
            DockPanel.SetDock(owl, Dock.Left);
            header.Children.Add(modeBtn);
            header.Children.Add(owl);
            header.Children.Add(who);

            var body = new DockPanel();
            var top = new StackPanel { Children = { header, searchBox } };
            DockPanel.SetDock(top, Dock.Top);
            var bottom = new StackPanel { Children = { footLine, foot, credit } };
            DockPanel.SetDock(bottom, Dock.Bottom);
            body.Children.Add(top);
            body.Children.Add(bottom);
            body.Children.Add(new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Margin = new Thickness(0, 10, 0, 0), Content = _startList });

            var card = new Border
            {
                Style = Res<Style>("Glass"), Width = 600, Height = 620, Padding = new Thickness(14), CornerRadius = new CornerRadius(16),
                HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(8, 0, 0, 62),
                Child = body, RenderTransform = new TranslateTransform()
            };
            card.SetResourceReference(Border.BackgroundProperty, "B.Bg");
            return card;
        }

        private IEnumerable<Module> Matches()
        {
            var words = Fold(_search.Text).Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            return Modules.Where(m => words.All(w => Fold(m.Title + " " + m.Tagline + " " + Nav.Groups.FirstOrDefault(g => g.Id == m.Group)?.Title).Contains(w)))
                .OrderByDescending(m => words.Length > 0 && Fold(m.Title).StartsWith(words[0], StringComparison.Ordinal));
        }

        private static string Fold(string s)
        {
            var d = (s ?? "").ToLowerInvariant().Normalize(System.Text.NormalizationForm.FormD);
            return new string(d.Where(c => CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark).ToArray());
        }

        private void RefreshStart()
        {
            _startList.Children.Clear();
            if (_search.Text.Trim().Length > 0)
            {
                var found = Matches().ToList();
                if (found.Count == 0)
                {
                    _startList.Children.Add(new TextBlock { Text = "Aucun module ne correspond. Ctrl K cherche aussi dans les commandes et les réglages.", Style = Res<Style>("T.Sub"), Margin = new Thickness(6) });
                }
                var wrap = new WrapPanel();
                foreach (var m in found)
                {
                    wrap.Children.Add(StartItem(m));
                }
                _startList.Children.Add(wrap);
                return;
            }
            foreach (var g in Nav.Groups)
            {
                var items = Modules.Where(m => m.Group == g.Id).ToList();
                if (items.Count == 0)
                {
                    continue;
                }
                _startList.Children.Add(new TextBlock { Text = g.Title.ToUpperInvariant(), Style = Res<Style>("T.Label"), FontSize = 10, Margin = new Thickness(8, _startList.Children.Count == 0 ? 0 : 12, 0, 4) });
                var wrap = new WrapPanel();
                foreach (var m in items)
                {
                    wrap.Children.Add(StartItem(m));
                }
                _startList.Children.Add(wrap);
            }
        }

        private Button StartItem(Module m)
        {
            var g = IconArt.Tile(m, 24);
            g.Margin = new Thickness(0, 0, 9, 0);
            g.VerticalAlignment = VerticalAlignment.Center;
            var t =Themed(new TextBlock { Text = m.Title, FontSize = 12.5, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 130 }, "B.Text");
            var b = new Button
            {
                Style = Res<Style>("Btn.Ghost"), Width = 186, Padding = new Thickness(8, 7, 8, 7), Margin = new Thickness(0, 0, 0, 2), HorizontalContentAlignment = HorizontalAlignment.Left,
                Content = new StackPanel { Orientation = Orientation.Horizontal, Children = { g, t } }, ToolTip = m.Tagline, Focusable = false
            };
            b.Click += (s, e) => Nav.Go(m.Id, b.PointToScreen(new Point(b.ActualWidth / 2, b.ActualHeight / 2)));
            return b;
        }

        public bool StartOpen => _startHost.Visibility == Visibility.Visible;

        public void ToggleStart()
        {
            if (StartOpen)
            {
                CloseStart();
                return;
            }
            _search.Text = "";
            RefreshStart();
            _startHost.Visibility = Visibility.Visible;
            UpdateCover();
            if (Settings.Motion > 0)
            {
                var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
                ((TranslateTransform)_start.RenderTransform).BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(24, 0, TimeSpan.FromMilliseconds(180)) { EasingFunction = ease });
                _start.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(160)));
            }
            Dispatcher.BeginInvoke(new Action(() =>
            {
                _search.Focus();
                Keyboard.Focus(_search);
            }), DispatcherPriority.Input);
        }

        public void CloseStart()
        {
            if (!StartOpen)
            {
                return;
            }
            _startHost.Visibility = Visibility.Collapsed;
            UpdateCover();
        }

        private void OnKey(object s, KeyEventArgs e)
        {
            if (e.Key == Key.Escape && StartOpen)
            {
                CloseStart();
                e.Handled = true;
            }
        }
    }
}

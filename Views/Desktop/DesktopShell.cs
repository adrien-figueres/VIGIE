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
using Vigie.Core.Licensing;

namespace Vigie.Views.Desktop
{
    /// <summary>
    /// Disposition Bureau du mode Poste : icônes de dossiers sur le bureau, chaque module dans sa fenêtre,
    /// barre des tâches et menu Démarrer. Les pages restent celles de MainWindow : le bureau ne fait que les ranger.
    /// </summary>
    public sealed class DesktopShell : Grid
    {
        private const string FolderPrefix = "dossier:";

        private readonly Func<Module, UserControl> _resolve;
        private readonly Canvas _layer = new Canvas { ClipToBounds = true };
        private readonly WrapPanel _icons = new WrapPanel { Orientation = Orientation.Vertical, Margin = new Thickness(14, 12, 0, 12) };
        private readonly StackPanel _tasks = new StackPanel { Orientation = Orientation.Horizontal };
        private readonly List<DesktopWindow> _windows = new List<DesktopWindow>();
        private readonly Dictionary<DesktopWindow, Button> _taskButtons = new Dictionary<DesktopWindow, Button>();
        private readonly TextBlock _clock = new TextBlock { FontSize = 12, FontWeight = FontWeights.SemiBold, TextAlignment = TextAlignment.Right };
        private readonly TextBlock _date = new TextBlock { FontSize = 10.5, TextAlignment = TextAlignment.Right };
        private readonly TextBlock _cpu = new TextBlock { FontSize = 11.5, Width = 34 }, _ram = new TextBlock { FontSize = 11.5, Width = 34 };
        private readonly Grid _startHost = new Grid { Visibility = Visibility.Collapsed, Background = Brushes.Transparent };
        private readonly Border _start;
        private readonly TextBox _search = new TextBox { FontSize = 14, Padding = new Thickness(12, 8, 12, 8) };
        private readonly StackPanel _startList = new StackPanel();
        private readonly TextBlock _accountText = new TextBlock { FontSize = 12.5, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 230 };
        private readonly Button _startBtn;
        private Border _selectedIcon;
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
            desk.MouseLeftButtonDown += (s, e) => { if (e.OriginalSource == desk || e.OriginalSource == _icons) Select(null); };
            desk.ContextMenu = DeskMenu();
            // Le menu du bureau ne s'ouvre que sur le bureau : un clic droit dans une fenêtre remonterait jusqu'ici.
            desk.ContextMenuOpening += (s, e) => { if (!IsDesk(e.OriginalSource as DependencyObject)) e.Handled = true; };
            _icons.CacheMode = new BitmapCache { SnapsToDevicePixels = true };
            desk.Children.Add(_icons);
            desk.Children.Add(_layer);
            _layer.SizeChanged += (s, e) => { foreach (var w in _windows) w.Fit(e.NewSize); UpdateCover(); };
            // Le calque ne prend les clics que sur ses fenêtres : ailleurs, ils traversent jusqu'aux icônes.
            _layer.Background = null;
            Children.Add(desk);

            // Barre des tâches
            _startBtn = new Button { Style = Res<Style>("Btn.Ghost"), Padding = new Thickness(10, 5, 12, 5), ToolTip = "Menu Démarrer : tous les modules, rangés par dossier", Focusable = false };
            _startBtn.Content = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Children =
                {
                    new Image { Source = Res<ImageSource>("Img.Mascot"), Width = 24, Height = 24, Margin = new Thickness(0, 0, 8, 0) },
                    Themed(new TextBlock { Text = "Démarrer", FontSize = 13, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center }, "B.Text")
                }
            };
            _startBtn.Click += (s, e) => ToggleStart();

            var tray = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            tray.Children.Add(Label("CPU"));
            tray.Children.Add(Spaced(Themed(_cpu, "B.Text"), 5));
            tray.Children.Add(Spaced(Label("RAM"), 4));
            tray.Children.Add(Spaced(Themed(_ram, "B.Text"), 5));
            _cpu.FontFamily = _ram.FontFamily = Res<FontFamily>("FontNum");
            var clock = new StackPanel { Margin = new Thickness(10, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center, Children = { Themed(_clock, "B.Text"), Themed(_date, "B.Dim") } };
            tray.Children.Add(clock);
            var peek = new Button { Style = Res<Style>("Btn.Ghost"), Width = 10, Height = 34, Padding = new Thickness(0), Focusable = false, ToolTip = "Afficher le bureau" };
            peek.Click += (s, e) => PeekDesktop();
            tray.Children.Add(new Border { Width = 1, Height = 22, Margin = new Thickness(2, 0, 2, 0), Child = null });
            ((Border)tray.Children[tray.Children.Count - 1]).SetResourceReference(Border.BackgroundProperty, "B.Stroke");
            tray.Children.Add(peek);

            var bar = new DockPanel { LastChildFill = true };
            DockPanel.SetDock(_startBtn, Dock.Left);
            DockPanel.SetDock(tray, Dock.Right);
            var sep = new Border { Width = 1, Height = 22, Margin = new Thickness(6, 0, 8, 0) };
            sep.SetResourceReference(Border.BackgroundProperty, "B.Stroke");
            DockPanel.SetDock(sep, Dock.Left);
            bar.Children.Add(_startBtn);
            bar.Children.Add(tray);
            bar.Children.Add(sep);
            bar.Children.Add(new ScrollViewer { HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled, Content = _tasks });

            var taskbar = new Border { Style = Res<Style>("Glass"), CornerRadius = new CornerRadius(14), Padding = new Thickness(6, 4, 6, 4), Margin = new Thickness(10, 6, 10, 10), Child = bar };
            taskbar.CacheMode = new BitmapCache { SnapsToDevicePixels = true };
            SetRow(taskbar, 1);
            Children.Add(taskbar);

            // Menu Démarrer : un calque transparent ferme le menu au clic en dehors.
            _start = BuildStart();
            _startHost.Children.Add(_start);
            _startHost.MouseDown += (s, e) => { if (e.OriginalSource == _startHost) CloseStart(); };
            SetRowSpan(_startHost, 2);
            Children.Add(_startHost);

            BuildIcons();
            RefreshStart();

            var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            timer.Tick += (s, e) => Tick();
            Loaded += (s, e) => { Tick(); timer.Start(); };
            Unloaded += (s, e) => timer.Stop();
            Telemetry.Tick += () => { _cpu.Text = Fmt.Pct(Telemetry.Cpu); _ram.Text = Fmt.Pct(Telemetry.Ram); };
            LicenseManager.Changed += () => Dispatcher.BeginInvoke(new Action(UpdateAccount));
            PreviewKeyDown += OnKey;
            UpdateAccount();
        }

        private static T Res<T>(string key) => (T)Application.Current.FindResource(key);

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
                if (o is DesktopWindow) return false;
                if (o == _icons || o == _layer) return true;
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
            Item("Afficher le bureau", PeekDesktop);
            Item("Réorganiser les fenêtres en cascade", Cascade);
            Item("Fermer toutes les fenêtres", () => { foreach (var w in _windows.ToList()) Close(w); });
            Item("Thèmes et disposition…", () => Nav.Go("settings"));
            Item("Revenir au dock", () => (Window.GetWindow(this) as MainWindow)?.SetLayout("dock"));
            return m;
        }

        private void BuildIcons()
        {
            _icons.Children.Clear();
            var home = Modules.FirstOrDefault(m => m.Id == Nav.HomeId);
            if (home != null) _icons.Children.Add(Icon(home.Glyph, home.Title, home.Tagline, false, p => Nav.Go(home.Id, p)));
            foreach (var g in Nav.Groups)
            {
                var items = Modules.Where(m => m.Group == g.Id).ToList();
                if (items.Count == 0) continue;
                var tip = g.Tagline + "\n" + string.Join(" · ", items.Select(m => m.Title));
                _icons.Children.Add(Icon(g.Glyph, g.Title, tip, true, p => OpenFolder(g, p)));
            }
        }

        /// <summary>Icône du bureau : un clic la sélectionne, un double-clic l'ouvre, comme sous Windows.</summary>
        private Border Icon(string glyph, string title, string tip, bool folder, Action<Point?> open)
        {
            var tile = new Border { Width = 54, Height = 54, CornerRadius = new CornerRadius(14), BorderThickness = new Thickness(1), HorizontalAlignment = HorizontalAlignment.Center };
            tile.SetResourceReference(Border.BackgroundProperty, folder ? "B.AccentSoft" : "B.Panel");
            tile.SetResourceReference(Border.BorderBrushProperty, "B.Stroke");
            var g = new TextBlock { Text = glyph, Style = Res<Style>("T.Icon"), FontSize = 24, HorizontalAlignment = HorizontalAlignment.Center };
            g.SetResourceReference(TextBlock.ForegroundProperty, folder ? "B.Accent" : "B.Accent2");
            tile.Child = g;

            var visual = new Grid { Width = 58, Height = 60 };
            if (folder)
            {
                // Onglet de chemise : distingue un dossier d'un raccourci au premier coup d'œil.
                var tab = new Border { Width = 22, Height = 8, CornerRadius = new CornerRadius(4, 4, 0, 0), HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(6, 0, 0, 0) };
                tab.SetResourceReference(Border.BackgroundProperty, "B.Accent");
                tab.Opacity = .8;
                visual.Children.Add(tab);
            }
            tile.VerticalAlignment = VerticalAlignment.Bottom;
            visual.Children.Add(tile);

            var label = new TextBlock
            {
                Text = title, FontSize = 12, FontWeight = FontWeights.SemiBold, TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap,
                MaxHeight = 34, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 6, 0, 0),
                Effect = new System.Windows.Media.Effects.DropShadowEffect { BlurRadius = 6, ShadowDepth = 1, Opacity = ThemeManager.Current.Light ? 0 : .8, Color = Colors.Black }
            };
            label.SetResourceReference(TextBlock.ForegroundProperty, "B.Text");

            var cell = new Border
            {
                Width = 96, Padding = new Thickness(4, 8, 4, 8), Margin = new Thickness(0, 0, 4, 6), CornerRadius = new CornerRadius(10),
                BorderThickness = new Thickness(1), BorderBrush = Brushes.Transparent, Background = Brushes.Transparent,
                Child = new StackPanel { Children = { visual, label } },
                ToolTip = tip + "\nDouble-cliquer pour ouvrir.", Focusable = true, Cursor = Cursors.Hand
            };
            cell.MouseEnter += (s, e) => { if (_selectedIcon != cell) cell.SetResourceReference(Border.BackgroundProperty, "B.Hover"); };
            cell.MouseLeave += (s, e) => { if (_selectedIcon != cell) cell.Background = Brushes.Transparent; };
            cell.MouseLeftButtonDown += (s, e) =>
            {
                Select(cell);
                if (e.ClickCount == 2) open(cell.PointToScreen(new Point(cell.ActualWidth / 2, 30)));
                e.Handled = true;
            };
            cell.KeyDown += (s, e) => { if (e.Key == Key.Enter) { open(null); e.Handled = true; } };
            return cell;
        }

        private void Select(Border cell)
        {
            if (_selectedIcon != null)
            {
                _selectedIcon.Background = Brushes.Transparent;
                _selectedIcon.BorderBrush = Brushes.Transparent;
            }
            _selectedIcon = cell;
            if (cell == null) return;
            cell.SetResourceReference(Border.BackgroundProperty, "B.AccentSoft");
            cell.SetResourceReference(Border.BorderBrushProperty, "B.Accent");
            cell.Focus();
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
                if (page == null) return;
                w = NewWindow(m.Id, m, m.Title, m.Glyph, page);
                w.Pop(Local(origin));
            }
            Show(w);
        }

        public void OpenGroup(string id) => OpenFolder(Nav.Groups.First(g => g.Id == id), null);

        /// <summary>Banc d'essai : 1 agrandit la fenêtre active.</summary>
        internal void Arrange(int how)
        {
            var w = _windows.FirstOrDefault(x => x.IsActive);
            if (how == 1 && w != null && !w.Maximized) w.ToggleMaximize();
        }

        private void OpenFolder(ModuleGroup g, Point? origin)
        {
            var key = FolderPrefix + g.Id;
            var w = _windows.FirstOrDefault(x => x.Key == key);
            if (w == null)
            {
                w = NewWindow(key, null, g.Title, g.Glyph, FolderView(g));
                var items = Modules.Count(m => m.Group == g.Id);
                var b = w.Bounds;
                w.Place(new Rect(b.X, b.Y, 640, Math.Min(_layer.ActualHeight - b.Y - 8, 150 + ((items + 2) / 3) * 118)));
                w.Pop(Local(origin));
            }
            Show(w);
        }

        private Point? Local(Point? screen)
        {
            if (!screen.HasValue || PresentationSource.FromVisual(_layer) == null) return null;
            return _layer.PointFromScreen(screen.Value);
        }

        private DesktopWindow NewWindow(string key, Module m, string title, string glyph, UIElement body)
        {
            var w = new DesktopWindow(key, m, title, glyph);
            w.ActivateRequested += x => Activate(x);
            w.CloseRequested += Close;
            w.MinimizeRequested += Minimize;
            w.Moved += x => UpdateCover();

            // En cascade depuis le coin haut gauche, à droite des icônes, sans déborder du bureau.
            var area = new Size(Math.Max(700, _layer.ActualWidth), Math.Max(460, _layer.ActualHeight));
            var left = 124.0;
            var step = 30 * (_cascade++ % 6);
            var width = Math.Min(1180, area.Width - left - step - 16);
            var height = Math.Min(820, area.Height - step - 20);
            w.Place(new Rect(left + step, 10 + step, width, height));
            _layer.Children.Add(w);
            w.SetBody(body);
            _windows.Add(w);
            AddTask(w);
            // Fenêtre qui ne tient pas : on l'ouvre agrandie, une page à l'étroit se lit mal.
            if (area.Width - left < 900) w.ToggleMaximize();
            return w;
        }

        private void Show(DesktopWindow w)
        {
            var wasHidden = w.Minimized || !w.IsVisible;
            w.SetMinimized(false);
            Activate(w);
            if (wasHidden) (w.Body as IPage)?.OnEnter();
            _shownBeforePeek = null;
            UpdateBusy();
        }

        private void Activate(DesktopWindow w)
        {
            if (w.IsActive && Panel.GetZIndex(w) == _z) return;
            foreach (var x in _windows) if (x != w && x.IsActive) x.SetActive(false);
            Panel.SetZIndex(w, ++_z);
            w.SetActive(true);
            w.ScanNative();
            if (w.Module != null) Nav.SetCurrent(w.Module.Id);
            UpdateTasks();
            UpdateCover();
        }

        private void Minimize(DesktopWindow w)
        {
            if (w.Minimized) return;
            w.SetMinimized(true);
            (w.Body as IPage)?.OnLeave();
            w.SetActive(false);
            ActivateTop();
        }

        /// <summary>Fermer range la page sans la détruire : terminaux et sessions survivent, comme en dock.</summary>
        public void Close(DesktopWindow w)
        {
            if (!w.Minimized) (w.Body as IPage)?.OnLeave();
            var body = w.TakeBody();
            if (body != null && w.Module != null) body.Visibility = Visibility.Collapsed;
            _layer.Children.Remove(w);
            _windows.Remove(w);
            if (_taskButtons.TryGetValue(w, out var b)) { _tasks.Children.Remove(b); _taskButtons.Remove(w); }
            if (_windows.Count == 0) _cascade = 0;
            ActivateTop();
        }

        private void ActivateTop()
        {
            var top = _windows.Where(x => !x.Minimized).OrderByDescending(Panel.GetZIndex).FirstOrDefault();
            if (top != null) Activate(top);
            else
            {
                foreach (var x in _windows) x.SetActive(false);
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
            foreach (var w in _windows.ToList()) Close(w);
            _z = 0;
        }

        /// <summary>L'offre a changé : chaque fenêtre de module reprend la page permise (module ou page verrouillée).</summary>
        public void Refresh()
        {
            foreach (var w in _windows.Where(x => x.Module != null).ToList())
            {
                var page = _resolve(w.Module);
                if (page == null || page == w.Body) continue;
                var old = w.Body;
                (old as IPage)?.OnLeave();
                w.TakeBody();
                if (old != null) old.Visibility = Visibility.Collapsed;
                w.SetBody(page);
                if (!w.Minimized) (page as IPage)?.OnEnter();
            }
            foreach (var w in _windows.Where(x => x.Module == null)) w.SetBody(FolderView(Nav.Groups.First(g => FolderPrefix + g.Id == w.Key)));
            RefreshStart();
        }

        /// <summary>Afficher le bureau : réduit tout, un second clic rend les fenêtres telles qu'elles étaient.</summary>
        private void PeekDesktop()
        {
            if (_shownBeforePeek != null)
            {
                var back = _shownBeforePeek;
                _shownBeforePeek = null;
                foreach (var w in back.OrderBy(Panel.GetZIndex)) if (_windows.Contains(w)) Show(w);
                return;
            }
            var shown = _windows.Where(x => !x.Minimized).ToList();
            foreach (var w in shown) Minimize(w);
            _shownBeforePeek = shown.Count > 0 ? shown : null;
        }

        private void Cascade()
        {
            _cascade = 0;
            foreach (var w in _windows.OrderBy(Panel.GetZIndex))
            {
                if (w.Maximized) w.ToggleMaximize();
                var step = 30 * (_cascade++ % 6);
                var b = w.Bounds;
                w.Place(new Rect(124 + step, 10 + step, b.Width, b.Height));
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
            var startOpen = _startHost.Visibility == Visibility.Visible;
            var shown = _windows.Where(x => !x.Minimized).ToList();
            foreach (var w in shown)
            {
                if (!w.HasNative) { w.SetCovered(false); continue; }
                var z = Panel.GetZIndex(w);
                var r = w.Bounds;
                var covered = startOpen || shown.Any(o => o != w && Panel.GetZIndex(o) > z && o.Bounds.IntersectsWith(r));
                w.SetCovered(covered);
            }
        }

        // ---------- Barre des tâches ----------

        private void AddTask(DesktopWindow w)
        {
            var icon = new TextBlock { Text = w.Glyph, Style = Res<Style>("T.Icon"), FontSize = 14 };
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
                if (w.IsActive && !w.Minimized) Minimize(w);
                else Show(w);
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
                if (kv.Key.IsActive) kv.Value.SetResourceReference(BackgroundProperty, "B.Hover");
                else kv.Value.ClearValue(BackgroundProperty);
            }
        }

        // ---------- Dossiers ----------

        private UIElement FolderView(ModuleGroup g)
        {
            var root = new DockPanel();
            var head = new TextBlock { Text = g.Tagline, Style = Res<Style>("T.Sub"), Margin = new Thickness(4, 0, 0, 12) };
            DockPanel.SetDock(head, Dock.Top);
            root.Children.Add(head);
            var grid = new WrapPanel();
            foreach (var m in Modules.Where(x => x.Group == g.Id)) grid.Children.Add(FolderItem(m));
            root.Children.Add(new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = grid });
            return root;
        }

        private UIElement FolderItem(Module m)
        {
            var g = new TextBlock { Text = m.Glyph, Style = Res<Style>("T.Icon"), FontSize = 22 };
            g.SetResourceReference(TextBlock.ForegroundProperty, "B.Accent");
            var tile = new Border { Width = 46, Height = 46, CornerRadius = new CornerRadius(12), Child = g, HorizontalAlignment = HorizontalAlignment.Left };
            tile.SetResourceReference(Border.BackgroundProperty, "B.AccentSoft");
            var mark = new Vigie.Visual.LockMark { Module = m.Id, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top };
            var title = new TextBlock { Text = m.Title, FontSize = 13, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 8, 0, 2), TextTrimming = TextTrimming.CharacterEllipsis };
            title.SetResourceReference(TextBlock.ForegroundProperty, "B.Text");
            var sub = new TextBlock { Text = m.Tagline, Style = Res<Style>("T.Sub"), FontSize = 11, TextWrapping = TextWrapping.Wrap, MaxHeight = 34, TextTrimming = TextTrimming.CharacterEllipsis };
            var card = new Border
            {
                Width = 188, Height = 116, Padding = new Thickness(12, 10, 12, 10), Margin = new Thickness(0, 0, 8, 8), CornerRadius = new CornerRadius(12),
                BorderThickness = new Thickness(1), Cursor = Cursors.Hand, ToolTip = m.Tagline + "\nDouble-cliquer pour ouvrir.",
                Child = new StackPanel { Children = { new Grid { Children = { tile, mark } }, title, sub } }
            };
            card.SetResourceReference(Border.BackgroundProperty, "B.PanelHi");
            card.SetResourceReference(Border.BorderBrushProperty, "B.Stroke");
            card.MouseEnter += (s, e) => card.SetResourceReference(Border.BorderBrushProperty, "B.Accent");
            card.MouseLeave += (s, e) => card.SetResourceReference(Border.BorderBrushProperty, "B.Stroke");
            card.MouseLeftButtonDown += (s, e) =>
            {
                if (e.ClickCount == 2) { Nav.Go(m.Id, card.PointToScreen(new Point(card.ActualWidth / 2, card.ActualHeight / 2))); e.Handled = true; }
            };
            if (!Entitlements.Allows(m.Id)) tile.Opacity = .5;
            return card;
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
                    if (first != null) Nav.Go(first.Id);
                    e.Handled = true;
                }
            };
            var hint = new TextBlock { Text = "Chercher un module…", IsHitTestVisible = false, Margin = new Thickness(14, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center, FontSize = 14 };
            hint.SetResourceReference(TextBlock.ForegroundProperty, "B.Dim");
            _search.TextChanged += (s, e) => hint.Visibility = _search.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            var searchBox = new Grid { Children = { _search, hint } };

            var account = new Button { Style = Res<Style>("Btn.Ghost"), HorizontalAlignment = HorizontalAlignment.Left, Padding = new Thickness(10, 6, 10, 6), Focusable = false, ToolTip = "Compte, offres et appareils" };
            var accountIcon = new TextBlock { Text = "", Style = Res<Style>("T.Icon"), FontSize = 14, Margin = new Thickness(0, 0, 9, 0) };
            accountIcon.SetResourceReference(TextBlock.ForegroundProperty, "B.Accent");
            account.Content = new StackPanel { Orientation = Orientation.Horizontal, Children = { accountIcon, Themed(_accountText, "B.Text") } };
            account.Click += (s, e) => Nav.Go("account");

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
                Children =
                {
                    Foot("", "Réglages", () => Nav.Go("settings")),
                    Foot("", "Revenir à la disposition dock", () => { CloseStart(); (Window.GetWindow(this) as MainWindow)?.SetLayout("dock"); }),
                    Foot("", "Quitter Vigie", () => Window.GetWindow(this)?.Close())
                }
            };
            DockPanel.SetDock(right, Dock.Right);
            foot.Children.Add(right);
            foot.Children.Add(account);
            var footLine = new Border { Height = 1, Margin = new Thickness(0, 10, 0, 0) };
            footLine.SetResourceReference(Border.BackgroundProperty, "B.Stroke");
            var credit = new TextBlock { Text = "Application créée par Adrien FIGUERES", Style = Res<Style>("T.Label"), FontWeight = FontWeights.Normal, FontSize = 10, Margin = new Thickness(10, 6, 0, 0), Opacity = .7 };

            var body = new DockPanel();
            DockPanel.SetDock(searchBox, Dock.Top);
            var bottom = new StackPanel { Children = { footLine, foot, credit } };
            DockPanel.SetDock(bottom, Dock.Bottom);
            body.Children.Add(searchBox);
            body.Children.Add(bottom);
            body.Children.Add(new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Margin = new Thickness(0, 10, 0, 0), Content = _startList });

            var card = new Border
            {
                Style = Res<Style>("Glass"), Width = 600, Height = 560, Padding = new Thickness(14), CornerRadius = new CornerRadius(16),
                HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(10, 0, 0, 66),
                Child = body, RenderTransform = new TranslateTransform()
            };
            card.SetResourceReference(Border.BackgroundProperty, "B.Bg");
            return card;
        }

        private IEnumerable<Module> Matches()
        {
            var words = Fold(_search.Text).Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            return Modules.Where(m => words.All(w => Fold(m.Title + " " + m.Tagline + " " + Nav.Groups.FirstOrDefault(g => g.Id == m.Group)?.Title).Contains(w)))
                .OrderByDescending(m => words.Length > 0 && Fold(m.Title).StartsWith(words[0]));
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
                if (found.Count == 0) _startList.Children.Add(new TextBlock { Text = "Aucun module ne correspond. Ctrl K cherche aussi dans les commandes et les réglages.", Style = Res<Style>("T.Sub"), Margin = new Thickness(6) });
                var wrap = new WrapPanel();
                foreach (var m in found) wrap.Children.Add(StartItem(m));
                _startList.Children.Add(wrap);
                return;
            }
            foreach (var g in Nav.Groups)
            {
                var items = Modules.Where(m => m.Group == g.Id).ToList();
                if (items.Count == 0) continue;
                _startList.Children.Add(new TextBlock { Text = g.Title.ToUpperInvariant(), Style = Res<Style>("T.Label"), FontSize = 10, Margin = new Thickness(8, _startList.Children.Count == 0 ? 0 : 12, 0, 4) });
                var wrap = new WrapPanel();
                foreach (var m in items) wrap.Children.Add(StartItem(m));
                _startList.Children.Add(wrap);
            }
        }

        private Button StartItem(Module m)
        {
            var g = new TextBlock { Text = m.Glyph, Style = Res<Style>("T.Icon"), FontSize = 15, Width = 22, Margin = new Thickness(0, 0, 9, 0) };
            g.SetResourceReference(TextBlock.ForegroundProperty, Entitlements.Allows(m.Id) ? "B.Accent" : "B.Dim");
            var t = Themed(new TextBlock { Text = m.Title, FontSize = 12.5, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 130 }, "B.Text");
            var mark = new Vigie.Visual.LockMark { Module = m.Id, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 0, 0) };
            var b = new Button
            {
                Style = Res<Style>("Btn.Ghost"), Width = 186, Padding = new Thickness(8, 7, 8, 7), Margin = new Thickness(0, 0, 0, 2), HorizontalContentAlignment = HorizontalAlignment.Left,
                Content = new StackPanel { Orientation = Orientation.Horizontal, Children = { g, t, mark } }, ToolTip = m.Tagline, Focusable = false
            };
            b.Click += (s, e) => Nav.Go(m.Id, b.PointToScreen(new Point(b.ActualWidth / 2, b.ActualHeight / 2)));
            return b;
        }

        private void UpdateAccount()
        {
            _accountText.Text = !LicenseManager.SignedIn ? "Se connecter" : string.IsNullOrEmpty(LicenseManager.Email) ? "Compte" : LicenseManager.Email;
        }

        public bool StartOpen => _startHost.Visibility == Visibility.Visible;

        public void ToggleStart()
        {
            if (StartOpen) { CloseStart(); return; }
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
            Dispatcher.BeginInvoke(new Action(() => { _search.Focus(); Keyboard.Focus(_search); }), DispatcherPriority.Input);
        }

        public void CloseStart()
        {
            if (!StartOpen) return;
            _startHost.Visibility = Visibility.Collapsed;
            UpdateCover();
        }

        private void OnKey(object s, KeyEventArgs e)
        {
            if (e.Key == Key.Escape && StartOpen) { CloseStart(); e.Handled = true; }
        }
    }
}

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using Vigie.Core;
using Vigie.Core.Embed;
using Vigie.Visual;
using static Vigie.Views.Pages.PanelKit;

namespace Vigie.Views.Pages
{
    /// <summary>
    /// Applications du PC incrustées dans Vigie, chacune dans son onglet : catalogue du menu Démarrer, épinglées,
    /// exécutable au choix ou fenêtre déjà ouverte. L'onglet « Détacher » rend l'application au bureau, intacte.
    /// Attention à l'espace aérien : une fenêtre incrustée passe devant tout ce que WPF dessine au même endroit,
    /// d'où l'absence de dialogue Vigie sur cette page tant qu'une application est montrée.
    /// </summary>
    public sealed class EmbedPage : UserControl, IPage
    {
        /// <summary>Un onglet : l'application, son hôte une fois la fenêtre trouvée, et ses contrôles.</summary>
        private sealed class Slot
        {
            public AppEntry App;
            public AppHost Host;
            public Border Tab, Body;
            public TextBlock Title, Detail;
            public Grid HostBox;
            public CancellationTokenSource Cancel;
        }

        private readonly List<Slot> _slots = new List<Slot>();
        private readonly StackPanel _tabs = new StackPanel { Orientation = Orientation.Horizontal };
        private readonly Grid _stage = new Grid();
        private readonly Grid _catalog = new Grid();
        private readonly Border _catalogTab;
        private readonly TextBox _search = new TextBox { Padding = new Thickness(30, 7, 8, 7) };
        private readonly WrapPanel _openPanel = new WrapPanel();
        private readonly StackPanel _pinnedPanel = new StackPanel(), _allPanel = new StackPanel(), _body = new StackPanel();
        private readonly TextBlock _status, _pinnedHead, _allHead, _openHead, _empty, _sideEmpty;
        private ScrollViewer _scroll, _sideScroll;
        // Barre latérale « menu Démarrer » : recherche, épinglées puis toutes les applications, repliable.
        private Border _side;
        private Button _sideBtn;
        private bool _sideOpen = true;
        // Aperçus des fenêtres ouvertes, gardés d'un rafraîchissement à l'autre pour éviter le clignotement.
        private readonly Dictionary<IntPtr, ImageSource> _shots = new Dictionary<IntPtr, ImageSource>();
        private readonly Dictionary<IntPtr, Image> _shotViews = new Dictionary<IntPtr, Image>();
        private int _shotRun;
        private List<AppEntry> _all = new List<AppEntry>();
        private List<AppEntry> _pinned = new List<AppEntry>();
        private List<TopWindow> _open = new List<TopWindow>();
        private Slot _active;
        private bool _scanned, _scanning, _hooked, _full;
        private readonly Grid _head, _stripRow;
        private readonly Button _fullBtn;

        public EmbedPage()
        {
            var root = new Grid();
            root.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            root.ColumnDefinitions.Add(new ColumnDefinition());
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition());

            // En-tête
            var head = new Grid();
            head.ColumnDefinitions.Add(new ColumnDefinition());
            head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var titles = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            titles.Children.Add(new TextBlock { Text = "Application Embarquée", Style = Style("T.Page") });
            _status = new TextBlock { Text = "Lecture du menu Démarrer…", Style = Style("T.Sub"), TextTrimming = TextTrimming.CharacterEllipsis };
            titles.Children.Add(_status);
            head.Children.Add(titles);
            var tools = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            tools.Children.Add(Small("Parcourir…", OnBrowse, "Incruster un exécutable qui n'est pas dans le menu Démarrer"));
            var reload = new Button { Style = Style("Btn.Icon"), Content = "", ToolTip = "Relire le menu Démarrer et les fenêtres ouvertes" };
            reload.Click += (s, e) =>
            {
                _ = Scan();
                RefreshOpen();
            };
            tools.Children.Add(reload);
            Grid.SetColumn(tools, 1);
            head.Children.Add(tools);
            Grid.SetColumnSpan(head, 2);
            root.Children.Add(head);

            // Onglets
            _catalogTab = TabChip("", "Fenêtres ouvertes", null, () => Show(null));
            _tabs.Children.Add(_catalogTab);
            // À droite des onglets, la bascule plein écran : l'en-tête disparaît, les onglets restent.
            _head = head;
            _stripRow = new Grid { Margin = new Thickness(0, 10, 0, 0) };
            _stripRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            _stripRow.ColumnDefinitions.Add(new ColumnDefinition());
            _stripRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            _sideBtn = new Button { Style = Style("Btn.Icon"), Content = "\uE700", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) };
            _sideBtn.Click += (s, e) => SetSide(!_sideOpen);
            _stripRow.Children.Add(_sideBtn);
            var strip = new ScrollViewer { Content = _tabs, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled };
            Grid.SetColumn(strip, 1);
            _stripRow.Children.Add(strip);
            _fullBtn = new Button { Style = Style("Btn.Icon"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0) };
            _fullBtn.Click += (s, e) => SetFull(!_full);
            Grid.SetColumn(_fullBtn, 2);
            _stripRow.Children.Add(_fullBtn);
            Grid.SetRow(_stripRow, 1);
            Grid.SetColumn(_stripRow, 1);
            root.Children.Add(_stripRow);

            // Scène
            _pinnedHead = Section("ÉPINGLÉES");
            _allHead = Section("TOUTES LES APPLICATIONS");
            _openHead = Section("FENÊTRES OUVERTES");
            _empty = new TextBlock { Style = Style("T.Sub"), Margin = new Thickness(2, 24, 0, 0), TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };
            _sideEmpty = new TextBlock { Style = Style("T.Sub"), Margin = new Thickness(4, 16, 4, 0), TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };
            BuildSide();
            Grid.SetRow(_side, 1);
            Grid.SetRowSpan(_side, 2);
            root.Children.Add(_side);
            BuildCatalog();
            _stage.Children.Add(_catalog);
            _stage.Margin = new Thickness(0, 8, 0, 0);
            Grid.SetRow(_stage, 2);
            Grid.SetColumn(_stage, 1);
            root.Children.Add(_stage);

            Content = root;
            SetSide(true);
            SetFull(false);
            Show(null);
            // Vigie réactivé (Alt+Tab, clic sur la barre des tâches) : WPF reprend le clavier, l'application montrée le récupère.
            Loaded += (s, e) =>
            {
                var w = Window.GetWindow(this);
                if (w == null || _hooked)
                {
                    return;
                }
                _hooked = true;
                w.Activated += (s2, e2) =>
                {
                    if (IsVisible && _active?.Host != null && _active.Host.Attached)
                    {
                        Dispatcher.BeginInvoke(new Action(() => _active?.Host?.GiveFocus()), DispatcherPriority.Input);
                    }
                };
            };
        }

        public void OnEnter()
        {
            if (!_scanned)
            {
                _scanned = true;
                _pinned = AppCatalog.LoadPinned();
                _ = Scan();
            }
            RefreshOpen();
            if (_full)
            {
                (Window.GetWindow(this) as MainWindow)?.CompactDock(true);
            }
        }

        // Le dock compact ne vaut que pour ce module : on le rend tel quel en quittant la page.
        public void OnLeave() => (Window.GetWindow(this) as MainWindow)?.CompactDock(false);

        /// <summary>Plein écran du module : l'en-tête disparaît, les onglets restent, le dock du bas se resserre.</summary>
        private void SetFull(bool on)
        {
            _full = on;
            _head.Visibility = on ? Visibility.Collapsed : Visibility.Visible;
            _stripRow.Margin = new Thickness(0, on ? 0 : 10, 0, 0);
            _stage.Margin = new Thickness(0, on ? 4 : 8, 0, 0);
            _side.Margin = new Thickness(0, on ? 0 : 10, 12, 0);
            _fullBtn.Content = on ? "" : "";
            _fullBtn.ToolTip = on ? "Quitter le plein écran : rétablir l'en-tête" : "Plein écran : masquer l'en-tête et resserrer le dock";
            (Window.GetWindow(this) as MainWindow)?.CompactDock(on && IsVisible);
            if (_active?.Host != null)
            {
                Dispatcher.BeginInvoke(new Action(() => _active?.Host?.GiveFocus()), DispatcherPriority.Input);
            }
        }

        // ---------- Catalogue ----------

        /// <summary>Replie ou rouvre la barre latérale ; l'application montrée profite alors de toute la largeur.</summary>
        private void SetSide(bool open)
        {
            _sideOpen = open;
            _side.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
            _sideBtn.ToolTip = open ? "Replier le menu des applications" : "Ouvrir le menu des applications";
            if (_active?.Host != null)
            {
                Dispatcher.BeginInvoke(new Action(() => _active?.Host?.GiveFocus()), DispatcherPriority.Input);
            }
        }

        private void BuildSide()
        {
            var g = new Grid();
            g.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            g.RowDefinitions.Add(new RowDefinition());

            var find = new Grid { Margin = new Thickness(0, 0, 6, 4) };
            find.Children.Add(_search);
            find.Children.Add(new TextBlock { Text = "\uE721", Style = Style("T.Icon"), FontSize = 13, Opacity = .6, Margin = new Thickness(11, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false });
            var hint = new TextBlock { Text = "Rechercher…", Style = Style("T.Sub"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(31, 0, 0, 0), IsHitTestVisible = false };
            find.Children.Add(hint);
            _search.TextChanged += (s, e) =>
            {
                hint.Visibility = _search.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
                Fill();
                _sideScroll?.ScrollToTop();
            };
            _search.ToolTip = "Filtre les applications et les fenêtres ouvertes. Vigie lance l'application choisie et l'accueille dans un onglet, sans son cadre ; « Détacher » la rend au bureau, et fermer Vigie les rend toutes. Les applications du Microsoft Store ne se laissent pas incruster.";
            g.Children.Add(find);

            var list = new StackPanel();
            foreach (var part in new UIElement[] { _pinnedHead, _pinnedPanel, _allHead, _allPanel, _sideEmpty })
            {
                list.Children.Add(part);
            }
            _sideScroll = new ScrollViewer { Content = list, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Padding = new Thickness(0, 0, 6, 0) };
            Grid.SetRow(_sideScroll, 1);
            g.Children.Add(_sideScroll);

            _side = new Border { Style = Style("Glass"), Width = 268, Padding = new Thickness(10, 10, 4, 10), Margin = new Thickness(0, 10, 12, 0), Child = g };
        }

        private void BuildCatalog()
        {
            foreach (var part in new UIElement[] { _openHead, _openPanel, _empty })
            {
                _body.Children.Add(part);
            }
            _scroll = new ScrollViewer { Content = _body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Padding = new Thickness(0, 0, 8, 0) };
            _catalog.Children.Add(new Border { Style = Style("Glass"), Padding = new Thickness(16, 0, 6, 14), Child = _scroll });
        }

        private static TextBlock Section(string text) => new TextBlock { Text = text, Style = Style("T.Label"), Margin = new Thickness(2, 16, 0, 8) };

        /// <summary>Lettre de regroupement : A à Z sans accent, « # » pour le reste.</summary>
        private static string Initial(string name)
        {
            var c = string.IsNullOrEmpty(name) ? '#' : char.ToUpperInvariant(name.Normalize(System.Text.NormalizationForm.FormD)[0]);
            return c >= 'A' && c <= 'Z' ? c.ToString() : "#";
        }

        private async Task Scan()
        {
            if (_scanning)
            {
                return;
            }
            _scanning = true;
            _status.Text = "Lecture du menu Démarrer…";
            try
            {
                _all = await AppCatalog.Scan();
            }
            catch (Exception ex)
            {
                _all = new List<AppEntry>();
                Journal.Note("Catalogue des applications illisible", ex.ToString(), JournalLevel.Error);
            }
            _scanning = false;
            UpdateStatus();
            Fill();
            Bench();
        }

        private void RefreshOpen()
        {
            var mine = _slots.Where(s => s.Host != null).Select(s => s.Host.Target.Handle);
            var mineSet = new HashSet<IntPtr>(mine);
            _open = WinApi.AppWindows().Where(w => !w.Packaged && !mineSet.Contains(w.Handle)).OrderBy(w => w.ExeName).ThenBy(w => w.Title).ToList();
            foreach (var gone in _shots.Keys.Where(h => _open.All(w => w.Handle != h)).ToList())
            {
                _shots.Remove(gone);
            }
            Fill();
            _ = Shoot();
        }

        /// <summary>Capture les aperçus l'un après l'autre ; un nouveau rafraîchissement abandonne la tournée en cours.</summary>
        private async Task Shoot()
        {
            var run = ++_shotRun;
            foreach (var w in _open.ToList())
            {
                if (run != _shotRun || _active != null)
                {
                    return;
                }
                var shot = await WindowShot.CaptureAsync(w.Handle, 480);
                if (run != _shotRun)
                {
                    return;
                }
                if (shot == null)
                {
                    continue;
                }
                _shots[w.Handle] = shot;
                if (_shotViews.TryGetValue(w.Handle, out var img))
                {
                    img.Source = shot;
                    img.Visibility = Visibility.Visible;
                }
            }
        }

        private void UpdateStatus()
        {
            var n = _slots.Count;
            _status.Text = _all.Count + " applications trouvées" + (n > 0 ? " · " + n + (n > 1 ? " incrustées" : " incrustée") : "")
                + (Elevation.IsAdmin ? " · lancées avec les droits de la session, pas en administrateur" : "");
        }

        private void Fill()
        {
            var q = _search.Text.Trim();
            bool Match(string a, string b = null) => q.Length == 0 || (a ?? "").IndexOf(q, StringComparison.CurrentCultureIgnoreCase) >= 0 || (b ?? "").IndexOf(q, StringComparison.CurrentCultureIgnoreCase) >= 0;

            var pinnedKeys = new HashSet<string>(_pinned.Select(p => p.Key));
            var pins = _pinned.Where(e => Match(e.Name, e.Path)).ToList();
            var wins = _open.Where(w => Match(w.Title, w.ExeName)).ToList();
            var apps = _all.Where(e => !pinnedKeys.Contains(e.Key) && Match(e.Name, Path.GetFileName(e.Path))).OrderBy(e => e.Name, StringComparer.CurrentCultureIgnoreCase).ToList();

            // Barre latérale : épinglées en tête, puis le menu Démarrer rangé par initiale, comme celui de Windows.
            _pinnedPanel.Children.Clear();
            foreach (var e in pins)
            {
                _pinnedPanel.Children.Add(AppTile(e));
            }
            _pinnedHead.Visibility = _pinnedPanel.Visibility = pins.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

            _allPanel.Children.Clear();
            foreach (var gr in apps.GroupBy(e => Initial(e.Name)).OrderBy(gr => gr.Key == "#" ? "~" : gr.Key))
            {
                var head = new TextBlock { Text = gr.Key, Style = Style("T.Body"), FontWeight = FontWeights.SemiBold, FontSize = 12.5, Margin = new Thickness(10, 8, 0, 2) };
                head.SetResourceReference(TextBlock.ForegroundProperty, "B.Accent");
                _allPanel.Children.Add(head);
                foreach (var e in gr)
                {
                    _allPanel.Children.Add(AppTile(e));
                }
            }
            _allHead.Text = "TOUTES LES APPLICATIONS · " + apps.Count;
            _allHead.Visibility = _allPanel.Visibility = apps.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            _sideEmpty.Text = _scanning ? "Lecture du menu Démarrer…" : q.Length > 0 ? "Aucune application ne correspond à « " + q + " »." : "Aucune application trouvée dans le menu Démarrer.";
            _sideEmpty.Visibility = pins.Count + apps.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

            // Scène : les fenêtres déjà ouvertes, à incruster d'un clic.
            _openPanel.Children.Clear();
            _shotViews.Clear();
            foreach (var w in wins)
            {
                _openPanel.Children.Add(WindowCard(w));
            }
            _openHead.Visibility = _openPanel.Visibility = wins.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            _openHead.Text = "FENÊTRES OUVERTES · " + wins.Count;
            _empty.Text = q.Length > 0 ? "Aucune fenêtre ouverte ne correspond à « " + q + " »." : "Aucune fenêtre à incruster pour l'instant. Choisissez une application dans le menu à gauche : Vigie la lance et l'accueille dans un onglet.";
            _empty.Visibility = wins.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        private Button Tile(ImageSource icon, string title, string sub, string tip)
        {
            var g = new Grid();
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(28) });
            g.ColumnDefinitions.Add(new ColumnDefinition());
            if (icon != null)
            {
                g.Children.Add(new Image { Source = icon, Width = 20, Height = 20, VerticalAlignment = VerticalAlignment.Center });
            }
            else
            {
                g.Children.Add(new TextBlock { Text = "", Style = Style("T.Icon"), FontSize = 16, VerticalAlignment = VerticalAlignment.Center });
            }
            var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(4, 0, 0, 0) };
            text.Children.Add(new TextBlock { Text = title, Style = Style("T.Body"), FontSize = 12.5, TextTrimming = TextTrimming.CharacterEllipsis });
            if (!string.IsNullOrEmpty(sub))
            {
                text.Children.Add(new TextBlock { Text = sub, Style = Style("T.Label"), TextTrimming = TextTrimming.CharacterEllipsis });
            }
            Grid.SetColumn(text, 1);
            g.Children.Add(text);
            return new Button
            {
                Style = Style("Btn.Ghost"), Content = g, Height = 34, Margin = new Thickness(0, 0, 0, 2),
                HorizontalContentAlignment = HorizontalAlignment.Stretch, Padding = new Thickness(8, 2, 8, 2), ToolTip = tip
            };
        }

        private Button AppTile(AppEntry e)
        {
            var b = Tile(e.Icon, e.Name, null, e.Path + (string.IsNullOrEmpty(e.Args) ? "" : " " + e.Args));
            b.Click += (s, a) => Embed(e);
            var pinned = _pinned.Any(p => p.Key == e.Key);
            var menu = new ContextMenu();
            menu.Items.Add(Item(pinned ? "Retirer des épinglées" : "Épingler", () => TogglePin(e)));
            menu.Items.Add(Item("Lancer hors de Vigie", () => Safe(() => Launcher.Detached(e))));
            menu.Items.Add(Item("Ouvrir l'emplacement", () => Safe(() => Process.Start(Sh.Explorer, "/select,\"" + e.Path + "\""))));
            b.ContextMenu = menu;
            return b;
        }

        /// <summary>Carte d'une fenêtre ouverte : son aperçu en grand, puis l'icône, le titre et l'exécutable.</summary>
        private Button WindowCard(TopWindow w)
        {
            const double W = 232, H = 130;
            var icon = AppCatalog.IconOf(w.ExePath ?? "");
            var stack = new StackPanel();

            var shotBox = new Border { Width = W, Height = H, CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1) };
            shotBox.SetResourceReference(Border.BackgroundProperty, "B.Input");
            shotBox.SetResourceReference(Border.BorderBrushProperty, "B.Stroke");
            var shotGrid = new Grid { ClipToBounds = true };
            // En attendant l'aperçu, ou pour une fenêtre réduite : la grande icône de l'application
            if (icon != null)
            {
                shotGrid.Children.Add(new Image { Source = icon, Width = 40, Height = 40, Opacity = .55, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center });
            }
            _shots.TryGetValue(w.Handle, out var shot);
            var img = new Image { Source = shot, Stretch = Stretch.UniformToFill, VerticalAlignment = VerticalAlignment.Top, Visibility = shot != null ? Visibility.Visible : Visibility.Collapsed };
            RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);
            shotGrid.Children.Add(img);
            _shotViews[w.Handle] = img;
            if (WinApi.IsIconic(w.Handle))
            {
                var tag = new Border { CornerRadius = new CornerRadius(6), Padding = new Thickness(7, 2, 7, 2), Margin = new Thickness(6), HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Bottom, Child = new TextBlock { Text = "Réduite", Style = Style("T.Label") } };
                tag.SetResourceReference(Border.BackgroundProperty, "B.Panel");
                shotGrid.Children.Add(tag);
            }
            // Coins arrondis de l'aperçu : la grille est découpée à la forme du cadre
            shotGrid.Clip = new RectangleGeometry(new Rect(0, 0, W - 2, H - 2), 7, 7);
            shotBox.Child = shotGrid;
            stack.Children.Add(shotBox);

            var line = new Grid { Margin = new Thickness(2, 8, 2, 0) };
            line.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            line.ColumnDefinitions.Add(new ColumnDefinition());
            if (icon != null)
            {
                line.Children.Add(new Image { Source = icon, Width = 18, Height = 18, Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center });
            }
            var text = new StackPanel();
            text.Children.Add(new TextBlock { Text = w.Title, Style = Style("T.Body"), FontSize = 12.5, TextTrimming = TextTrimming.CharacterEllipsis });
            text.Children.Add(new TextBlock { Text = w.ExeName, Style = Style("T.Label"), TextTrimming = TextTrimming.CharacterEllipsis });
            Grid.SetColumn(text, 1);
            line.Children.Add(text);
            stack.Children.Add(line);

            var b = new Button
            {
                Style = Style("Btn.Ghost"), Content = stack, Width = W + 18, Margin = new Thickness(0, 0, 8, 8), Padding = new Thickness(8),
                HorizontalContentAlignment = HorizontalAlignment.Stretch, ToolTip = "Incruster cette fenêtre déjà ouverte\n" + w.Title
            };
            b.Click += (s, a) =>
            {
                var app = new AppEntry { Name = w.ExeName.Length > 0 ? Path.GetFileNameWithoutExtension(w.ExeName) : w.Title, Path = w.ExePath, Icon = icon };
                var slot = NewSlot(app);
                Host(slot, w);
            };
            return b;
        }

        private static MenuItem Item(string text, Action run)
        {
            var m = new MenuItem { Header = text };
            m.Click += (s, e) => run();
            return m;
        }

        private static void Safe(Action a)
        {
            try
            {
                a();
            }
            catch (Exception ex)
            {
                Toast.Show(ex.Message, ToastKind.Error);
            }
        }

        private void TogglePin(AppEntry e)
        {
            var at = _pinned.FindIndex(p => p.Key == e.Key);
            if (at >= 0)
            {
                _pinned.RemoveAt(at);
            }
            else
            {
                _pinned.Add(e);
            }
            AppCatalog.SavePinned(_pinned);
            Fill();
        }

        private void OnBrowse(object sender, RoutedEventArgs e)
        {
            var dlg = new OpenFileDialog
            {
                Title = "Application à incruster dans Vigie",
                Filter = "Applications (*.exe)|*.exe",
                InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles)
            };
            if (dlg.ShowDialog(Window.GetWindow(this)) != true)
            {
                return;
            }
            var app = AppCatalog.FromExe(dlg.FileName);
            if (_pinned.All(p => p.Key != app.Key))
            {
                _pinned.Add(app);
                AppCatalog.SavePinned(_pinned);
                Fill();
            }
            Embed(app);
        }

        // ---------- Onglets ----------

        private Border TabChip(string glyph, string title, ImageSource icon, Action select, Action close = null)
        {
            var sp = new StackPanel { Orientation = Orientation.Horizontal };
            if (icon != null)
            {
                sp.Children.Add(new Image { Source = icon, Width = 16, Height = 16, Margin = new Thickness(0, 0, 7, 0), VerticalAlignment = VerticalAlignment.Center });
            }
            else
            {
                sp.Children.Add(new TextBlock { Text = glyph, Style = Style("T.Icon"), FontSize = 14, Margin = new Thickness(0, 0, 7, 0), VerticalAlignment = VerticalAlignment.Center });
            }
            sp.Children.Add(new TextBlock { Text = title, Style = Style("T.Body"), MaxWidth = 190, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center });
            if (close != null)
            {
                var x = new Button { Style = Style("Btn.Icon"), Content = "", FontSize = 10, Padding = new Thickness(5), Margin = new Thickness(6, 0, -4, 0), ToolTip = "Rendre l'application au bureau et fermer l'onglet" };
                x.Click += (s, e) =>
                {
                    e.Handled = true;
                    close();
                };
                sp.Children.Add(x);
            }
            var b = new Border { Child = sp, CornerRadius = new CornerRadius(9), Padding = new Thickness(12, 6, 12, 6), Margin = new Thickness(0, 0, 6, 0), Cursor = Cursors.Hand, Background = Brushes.Transparent };
            b.MouseLeftButtonUp += (s, e) => select();
            return b;
        }

        private Slot NewSlot(AppEntry app)
        {
            var slot = new Slot { App = app };
            slot.Tab = TabChip("", app.Name, app.Icon, () => Show(slot), () => Detach(slot));
            slot.Title = (TextBlock)((StackPanel)slot.Tab.Child).Children[1];
            _tabs.Children.Add(slot.Tab);

            var body = new Grid();
            body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            body.RowDefinitions.Add(new RowDefinition());
            var bar = new Grid { Margin = new Thickness(0, 0, 0, 6) };
            bar.ColumnDefinitions.Add(new ColumnDefinition());
            bar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            slot.Detail = new TextBlock { Text = app.Path, Style = Style("T.Label"), VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
            bar.Children.Add(slot.Detail);
            var acts = new StackPanel { Orientation = Orientation.Horizontal };
            acts.Children.Add(Small("Détacher", (s, e) => Detach(slot), "Rend l'application au bureau, avec son cadre, et ferme l'onglet"));
            acts.Children.Add(Small("Fermer l'application", (s, e) => slot.Host?.AskClose(), "Demande à l'application de se fermer : elle peut proposer d'enregistrer", "Btn.Danger"));
            Grid.SetColumn(acts, 1);
            bar.Children.Add(acts);
            body.Children.Add(bar);

            slot.HostBox = new Grid();
            var frame = new Border { Style = Style("Glass"), Padding = new Thickness(0), Child = slot.HostBox, ClipToBounds = true };
            Grid.SetRow(frame, 1);
            body.Children.Add(frame);
            slot.Body = new Border { Child = body, Visibility = Visibility.Collapsed };
            _stage.Children.Add(slot.Body);
            _slots.Add(slot);
            Show(slot);
            UpdateStatus();
            return slot;
        }

        private void Show(Slot slot)
        {
            _active = slot;
            _catalog.Visibility = slot == null ? Visibility.Visible : Visibility.Collapsed;
            foreach (var s in _slots)
            {
                s.Body.Visibility = s == slot ? Visibility.Visible : Visibility.Collapsed;
            }
            Mark(_catalogTab, slot == null);
            foreach (var s in _slots)
            {
                Mark(s.Tab, s == slot);
            }
            if (slot == null)
            {
                RefreshOpen();
            }
            else if (slot.Host != null)
            {
                Dispatcher.BeginInvoke(new Action(() => slot.Host.GiveFocus()), DispatcherPriority.Input);
            }
        }

        private void Mark(Border tab, bool on)
        {
            if (on)
            {
                tab.SetResourceReference(Border.BackgroundProperty, "B.AccentSoft");
            }
            else
            {
                tab.Background = Brushes.Transparent;
            }
        }

        private async void Embed(AppEntry app)
        {
            var slot = NewSlot(app);
            var wait = new Spinner { Text = "Lancement de " + app.Name + "… en attente de sa fenêtre", HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            slot.HostBox.Children.Add(wait);
            slot.Cancel = new CancellationTokenSource();
            TopWindow win;
            try
            {
                win = await Launcher.Start(app, slot.Cancel.Token);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                Journal.Note("Lancement impossible : " + app.Name, ex.ToString(), JournalLevel.Error);
                Fail(slot, "Lancement impossible : " + ex.Message);
                return;
            }
            if (!_slots.Contains(slot))
            {
                return;
            }
            if (win == null)
            {
                Fail(slot, app.Name + " n'a ouvert aucune fenêtre reconnaissable en 25 secondes. Si elle est apparue, incrustez-la depuis l'onglet « Fenêtres ouvertes ».");
                return;
            }
            if (win.Packaged)
            {
                Fail(slot, app.Name + " est une application du Microsoft Store : Windows réserve sa fenêtre à son propre hôte et refuse de la céder.");
                return;
            }
            Host(slot, win);
        }

        private void Host(Slot slot, TopWindow win)
        {
            slot.HostBox.Children.Clear();
            var host = new AppHost(win);
            slot.Host = host;
            slot.Detail.Text = (win.ExePath ?? slot.App.Path) + " · PID " + win.Pid;
            host.Failed += why => Fail(slot, why);
            host.Lost += () =>
            {
                if (!_slots.Contains(slot))
                {
                    return;
                }
                Toast.Show(slot.App.Name + " s'est fermée.", ToastKind.Info);
                Remove(slot);
            };
            host.TitleChanged += t =>
            {
                if (!string.IsNullOrEmpty(t))
                {
                    slot.Title.Text = t;
                    slot.Tab.ToolTip = t;
                }
            };
            slot.HostBox.Children.Add(host);
            host.Loaded += (s, e) => Dispatcher.BeginInvoke(new Action(() =>
            {
                if (_active == slot)
                {
                    host.GiveFocus();
                }
            }), DispatcherPriority.Input);
            UpdateStatus();
        }

        private void Fail(Slot slot, string why)
        {
            if (!_slots.Contains(slot))
            {
                return;
            }
            if (slot.Host != null)
            {
                slot.HostBox.Children.Remove(slot.Host);
                slot.Host.Dispose();
                slot.Host = null;
            }
            slot.HostBox.Children.Clear();
            var box = new StackPanel { MaxWidth = 520, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            box.Children.Add(Card("Incrustation impossible", why, "B.WarnSoft"));
            box.Children.Add(Knob("Fermer l'onglet", (s, e) => Remove(slot)));
            slot.HostBox.Children.Add(box);
        }

        /// <summary>Rend l'application au bureau et ferme l'onglet.</summary>
        private void Detach(Slot slot)
        {
            slot.Cancel?.Cancel();
            slot.Host?.Release();
            Remove(slot);
        }

        private void Remove(Slot slot)
        {
            if (!_slots.Remove(slot))
            {
                return;
            }
            slot.Cancel?.Cancel();
            if (slot.Host != null)
            {
                slot.HostBox.Children.Remove(slot.Host);
                slot.Host.Dispose();
            }
            _stage.Children.Remove(slot.Body);
            _tabs.Children.Remove(slot.Tab);
            if (_active == slot)
            {
                Show(_slots.LastOrDefault());
            }
            UpdateStatus();
        }

        private static Button Small(string text, RoutedEventHandler click, string tip, string style = "Btn")
        {
            var b = new Button { Content = text, Style = Style(style), Padding = new Thickness(10, 5, 10, 5), FontSize = 12, Margin = new Thickness(0, 0, 6, 0), ToolTip = tip };
            b.Click += click;
            return b;
        }

        /// <summary>Banc d'essai : « --embed=nom ou chemin » incruste l'application dès le catalogue lu.</summary>
        private void Bench()
        {
            var want = Environment.GetCommandLineArgs().FirstOrDefault(a => a.StartsWith("--embed=", StringComparison.OrdinalIgnoreCase))?.Substring(8).Trim('"');
            if (string.IsNullOrEmpty(want) || _slots.Count > 0)
            {
                return;
            }
            var app = _all.Concat(_pinned).FirstOrDefault(e => string.Equals(e.Name, want, StringComparison.CurrentCultureIgnoreCase) || string.Equals(e.Path, want, StringComparison.OrdinalIgnoreCase))
                ?? (File.Exists(want) && want.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? AppCatalog.FromExe(want) : null);
            if (app != null)
            {
                Embed(app);
            }
        }
    }
}

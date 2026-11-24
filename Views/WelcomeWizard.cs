using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Microsoft.Win32;
using Vigie.Core;
using Vigie.Core.Ad;
using Vigie.Core.Licensing;
using Vigie.Core.Virt;
using Vigie.Views.Pages;
using static Vigie.Views.Pages.PanelKit;

namespace Vigie.Views
{
    /// <summary>
    /// Assistant de bienvenue, posé par-dessus la fenêtre au premier lancement : thème, mode, droits, dossiers, offres.
    /// Chaque choix est appliqué et enregistré dès qu'il est fait : une relance élevée au milieu reprend là où l'on en était
    /// (argument --setup=N), et fermer l'assistant ne perd rien de ce qui a déjà été choisi.
    /// </summary>
    internal sealed class WelcomeWizard : Grid
    {
        public const string ResumeArg = "--setup=";

        private static readonly string[] Titles = { "Bienvenue", "Thème", "Mode", "Droits", "Dossiers", "Licence" };
        private static readonly string[] Glyphs = { "", "", "", "", "", "" };

        private readonly StackPanel _rail = new StackPanel();
        private readonly ContentControl _page = new ContentControl();
        private readonly ScrollViewer _scroll;
        private readonly Button _back, _next, _skip;
        private readonly TextBlock _note = new TextBlock { TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 12, 0) };
        private readonly List<FolderRow> _folders = new List<FolderRow>();
        private readonly bool _replay;
        private int _at;
        private bool _loaded;

        /// <summary>Étape où reprendre après une relance élevée, ou -1.</summary>
        public static int ResumeStep()
        {
            var a = Environment.GetCommandLineArgs().FirstOrDefault(x => x.StartsWith(ResumeArg, StringComparison.Ordinal));
            return a != null && int.TryParse(a.Substring(ResumeArg.Length), out var n) && n >= 0 && n < Titles.Length ? n : -1;
        }

        /// <summary>
        /// À montrer au lancement : jamais mené à terme, sauf pour qui avait déjà choisi son mode avant l'assistant.
        /// Commencé puis fermé, il revient au lancement suivant.
        /// </summary>
        public static bool Needed => !Settings.Current.SetupDone && (!Nav.ModeChosen || Settings.Current.SetupStep > 0 || ResumeStep() >= 0);

        /// <summary>
        /// Verrou : l'assistant ne reprend en cours de route qu'après la relance élevée qu'il a lui-même demandée, et jamais
        /// au-delà de l'étape déjà atteinte. Fermé en chemin, Vigie le rouvre au début : il se parcourt d'un bout à l'autre.
        /// </summary>
        private static int Start()
        {
            var n = ResumeStep();
            return n >= 0 && n < Settings.Current.SetupStep ? n : 0;
        }

        /// <param name="replay">Relancé depuis les Réglages : on peut fermer à tout moment, rien n'est imposé.</param>
        public WelcomeWizard(bool replay = false)
        {
            _replay = replay;
            SetResourceReference(BackgroundProperty, "B.Overlay");

            var root = new Grid();
            root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(230) });
            root.ColumnDefinitions.Add(new ColumnDefinition());

            // Rail : la marque, puis les étapes.
            var side = new Border { Padding = new Thickness(18, 22, 14, 18), CornerRadius = new CornerRadius(14, 0, 0, 14) };
            side.SetResourceReference(Border.BackgroundProperty, "B.PanelHi");
            var sideStack = new DockPanel();
            var brand = new StackPanel { Margin = new Thickness(4, 0, 0, 22) };
            var name = new TextBlock { Text = "VIGIE", FontSize = 26, FontWeight = FontWeights.Bold };
            name.SetResourceReference(TextBlock.ForegroundProperty, "B.Gradient");
            name.SetResourceReference(TextBlock.FontFamilyProperty, "FontUi");
            name.VerticalAlignment = VerticalAlignment.Center;
            var nameRow = new StackPanel { Orientation = Orientation.Horizontal };
            nameRow.Children.Add(Mascot(34, new Thickness(0, 0, 10, 0)));
            nameRow.Children.Add(name);
            brand.Children.Add(nameRow);
            brand.Children.Add(Note("Configuration de bienvenue", "T.Label", 0));
            DockPanel.SetDock(brand, Dock.Top);
            sideStack.Children.Add(brand);
            var foot = Note("Tout se change ensuite dans les Réglages.", "T.Label", 0);
            DockPanel.SetDock(foot, Dock.Bottom);
            sideStack.Children.Add(foot);
            sideStack.Children.Add(_rail);
            side.Child = sideStack;
            root.Children.Add(side);

            // Page et pied.
            var main = new Grid { Margin = new Thickness(28, 24, 28, 20) };
            main.RowDefinitions.Add(new RowDefinition());
            main.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            _scroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = _page, Padding = new Thickness(0, 0, 6, 0) };
            main.Children.Add(_scroll);
            var bar = new Grid { Margin = new Thickness(0, 16, 0, 0) };
            bar.ColumnDefinitions.Add(new ColumnDefinition());
            bar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            _note.Style = PanelKit.Style("T.Label");
            bar.Children.Add(_note);
            var buttons = new StackPanel { Orientation = Orientation.Horizontal };
            // Pas de « Passer » au premier lancement : l'assistant se mène jusqu'au bout. Relancé depuis les Réglages, il se ferme.
            _skip = new Button { Content = "Fermer", Style = PanelKit.Style("Btn.Ghost"), Margin = new Thickness(0, 0, 8, 0), Visibility = replay ? Visibility.Visible : Visibility.Collapsed };
            _skip.Click += (s, e) => Finish(null);
            _back = new Button { Content = "Précédent", Style = PanelKit.Style("Btn"), Margin = new Thickness(0, 0, 8, 0) };
            _back.Click += (s, e) => { if (_at > 0) Show(_at - 1); };
            _next = new Button { Content = "Suivant", Style = PanelKit.Style("Btn.Primary"), MinWidth = 150 };
            _next.Click += (s, e) => Next();
            buttons.Children.Add(_skip);
            buttons.Children.Add(_back);
            buttons.Children.Add(_next);
            var actions = new StackPanel { VerticalAlignment = VerticalAlignment.Bottom, Children = { buttons } };
            Grid.SetColumn(actions, 1);
            bar.Children.Add(actions);
            Grid.SetRow(bar, 1);
            main.Children.Add(bar);
            Grid.SetColumn(main, 1);
            root.Children.Add(main);

            var frame = new Border
            {
                MaxWidth = 1040, MaxHeight = 680, Margin = new Thickness(28), Padding = new Thickness(0), Child = root,
                BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(14),
                Effect = new System.Windows.Media.Effects.DropShadowEffect { BlurRadius = 40, ShadowDepth = 0, Opacity = .45, Color = Colors.Black }
            };
            frame.SetResourceReference(Border.BackgroundProperty, "B.Bg");
            frame.SetResourceReference(Border.BorderBrushProperty, "B.Stroke");
            Children.Add(frame);

            // Ni l'assistant ni la zone qui défile ne prennent le cadre pointillé du focus clavier.
            Focusable = true;
            FocusVisualStyle = null;
            _scroll.Focusable = false;
            _scroll.FocusVisualStyle = null;
            KeyDown += (s, e) =>
            {
                if (e.Key == Key.Escape && _replay) Finish(null);
                else if (e.Key == Key.Enter && !(Keyboard.FocusedElement is TextBox)) Next();
            };
            Loaded += (s, e) => Focus();
            // Le thème change sous nos yeux : les pinceaux lus en dur (dégradés du rail) suivent.
            ThemeManager.Changed += Redraw;
            Unloaded += (s, e) => ThemeManager.Changed -= Redraw;

            Show(replay ? 0 : Start());
        }

        /// <summary>Banc de captures : ouvre une page sans contrôle.</summary>
        internal void Goto(int i) => Show(i, false);

        private void Redraw() => Dispatcher.BeginInvoke(new Action(() => Show(_at, false)), DispatcherPriority.Background);

        private static bool Calm => Settings.Motion == 0;

        private Brush B(string key) => (Brush)FindResource(key);

        // ---------- Navigation ----------

        private void Show(int i, bool animate = true)
        {
            var moved = i != _at;
            _at = i;
            if (!_replay && i + 1 > Settings.Current.SetupStep) { Settings.Current.SetupStep = i + 1; Settings.Save(); }
            DrawRail();
            var content = Build(i);
            _page.Content = content;
            if (moved) _scroll.ScrollToTop();
            _back.Visibility = i <= 1 ? Visibility.Collapsed : Visibility.Visible;
            _next.Content = i == 0 ? "Commencer" : i == Titles.Length - 1 ? "C'est parti !" : "Suivant : " + Titles[i + 1];
            _next.IsEnabled = i != 0 || _loaded || _replay;
            _next.MinWidth = i == 0 ? 220 : 150;
            Hint(null);
            if (animate && moved && !Calm && content is FrameworkElement fe)
            {
                var slide = new TranslateTransform(18, 0);
                fe.RenderTransform = slide;
                fe.Opacity = 0;
                var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
                slide.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(18, 0, TimeSpan.FromMilliseconds(260)) { EasingFunction = ease });
                fe.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(220)));
            }
        }

        private void Hint(string bad)
        {
            _note.Foreground = B(bad != null ? "B.Bad" : "B.Dim");
            _note.Text = bad ?? (_at == 0 ? "" : "Chaque choix est appliqué tout de suite et reste modifiable dans les Réglages.");
        }

        private void Next()
        {
            if (!_next.IsEnabled) return;
            var bad = Validate(_at);
            if (bad != null) { Hint(bad); Toast.Show(bad, ToastKind.Warn); return; }
            if (_at == 4) SaveFolders();
            if (_at < Titles.Length - 1) Show(_at + 1);
            else Finish(null, true);
        }

        private string Validate(int i)
        {
            if (i == 2 && (!Nav.ModeChosen || Nav.Mode == AppMode.Domaine && !AdCompat.Ok)) return "Choisissez un mode pour continuer.";
            if (i == 4)
                foreach (var f in _folders)
                {
                    var bad = f.Check(f.Box.Text.Trim().TrimEnd('\\'));
                    if (bad != null) return f.Title + " : " + bad;
                }
            return null;
        }

        /// <summary>Ferme l'assistant. Sans mode choisi, Vigie part en Poste de travail, le mode le plus courant.</summary>
        private void Finish(string page, bool party = false)
        {
            if (!Nav.ModeChosen || Nav.Mode == AppMode.Domaine && !AdCompat.Ok) Nav.SetMode(AppMode.Poste);
            if (_at == 4 && Validate(4) == null) SaveFolders();
            if (!_replay) { Settings.Current.SetupDone = true; Settings.Current.SetupStep = 0; }
            Settings.Save();
            ThemeManager.Changed -= Redraw;
            if (Calm) Close();
            else
            {
                var fade = new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(200));
                fade.Completed += (s, e) => Close();
                BeginAnimation(OpacityProperty, fade);
            }
            if (party && !Calm && Parent is Panel host) Vigie.Visual.Fireworks.Play(host, ThemeManager.Current.Accent, ThemeManager.Current.Accent2);
            if (page != null) Nav.Go(page);
            if (!_replay) Toast.Show("Vigie est prêt. Bonne visite !", ToastKind.Success);
        }

        private void Close() => (Parent as Panel)?.Children.Remove(this);

        // ---------- Rail ----------

        private void DrawRail()
        {
            _rail.Children.Clear();
            for (var i = 0; i < Titles.Length; i++)
            {
                var done = i < _at;
                var here = i == _at;
                var g = new Grid { Margin = new Thickness(0, 0, 0, 4) };
                g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(34) });
                g.ColumnDefinitions.Add(new ColumnDefinition());
                var dot = new Border
                {
                    Width = 26, Height = 26, CornerRadius = new CornerRadius(13), HorizontalAlignment = HorizontalAlignment.Left,
                    Background = here ? B("B.Gradient") : done ? B("B.GoodSoft") : B("B.Input"),
                    Child = new TextBlock
                    {
                        Text = done ? "" : Glyphs[i], FontFamily = new FontFamily("Segoe MDL2 Assets"), FontSize = 12,
                        Foreground = B(here ? "B.OnAccent" : done ? "B.Good" : "B.Dim"),
                        HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
                    }
                };
                g.Children.Add(dot);
                var label = new TextBlock
                {
                    Text = (i == 0 ? "" : i + ". ") + Titles[i], Style = PanelKit.Style("T.Body"), VerticalAlignment = VerticalAlignment.Center,
                    FontWeight = here ? FontWeights.SemiBold : FontWeights.Normal, Foreground = B(here || done ? "B.Text" : "B.Dim")
                };
                Grid.SetColumn(label, 1);
                g.Children.Add(label);
                var item = new Border { Child = g, Padding = new Thickness(6, 6, 6, 6), CornerRadius = new CornerRadius(9), Background = here ? B("B.AccentSoft") : Brushes.Transparent };
                var target = i;
                // On revient librement en arrière ; en avant, seulement par Suivant, qui contrôle la page.
                if (done && target > 0)
                {
                    item.Cursor = Cursors.Hand;
                    item.MouseLeftButtonUp += (s, e) => Show(target);
                }
                _rail.Children.Add(item);
            }
        }

        // ---------- Pages ----------

        private UIElement Build(int i)
        {
            switch (i)
            {
                case 0: return WelcomePage();
                case 1: return ThemePage();
                case 2: return ModePage();
                case 3: return AdminPage();
                case 4: return FoldersPage();
                default: return OffersPage();
            }
        }

        private static StackPanel Page(string kicker, string title, string text)
        {
            var p = new StackPanel();
            var k = new TextBlock { Text = kicker, Style = PanelKit.Style("T.Label"), FontWeight = FontWeights.SemiBold };
            k.SetResourceReference(TextBlock.ForegroundProperty, "B.Accent");
            p.Children.Add(k);
            var t = Head(title);
            t.FontSize = 24;
            t.TextWrapping = TextWrapping.Wrap;
            t.TextTrimming = TextTrimming.None;
            t.Margin = new Thickness(0, 4, 0, 0);
            p.Children.Add(t);
            if (text != null) p.Children.Add(Note(text, "T.Sub", 6));
            return p;
        }

        private static string Step(int i) => "ÉTAPE " + i + " SUR " + (Titles.Length - 1);

        // La mascotte (Themes/Mascot.xaml, générée par Assets/make-icon.ps1).
        private static Image Mascot(double size, Thickness margin)
        {
            var img = new Image { Width = size, Height = size, Margin = margin, VerticalAlignment = VerticalAlignment.Center };
            img.SetResourceReference(Image.SourceProperty, "Img.Mascot");
            return img;
        }

        // ----- 0. Bienvenue -----

        private UIElement WelcomePage()
        {
            var p = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 40, 0, 0) };
            var owl = Mascot(120, new Thickness(0, 0, 0, 14));
            owl.HorizontalAlignment = HorizontalAlignment.Left;
            owl.ToolTip = "La chouette de Vigie veille sur votre poste.";
            p.Children.Add(owl);
            var hello = new TextBlock { FontSize = 44, FontWeight = FontWeights.Bold, TextWrapping = TextWrapping.Wrap };
            hello.SetResourceReference(TextBlock.FontFamilyProperty, "FontUi");
            hello.Inlines.Add(new System.Windows.Documents.Run("Bienvenue") { Foreground = B("B.Text") });
            p.Children.Add(hello);
            p.Children.Add(Note("Merci d'avoir choisi Vigie, la tour de contrôle de votre poste Windows. En cinq étapes rapides, "
                + "réglez son apparence, son mode, ses droits et l'emplacement de tout ce qu'il crée.", "T.Body", 10));

            var status = Note("Chargement de VIGIE en cours…", "T.Sub", 34);
            status.TextAlignment = TextAlignment.Center;
            p.Children.Add(status);
            var track = new Border { Height = 6, CornerRadius = new CornerRadius(3), Margin = new Thickness(0, 10, 0, 0), HorizontalAlignment = HorizontalAlignment.Stretch };
            track.SetResourceReference(Border.BackgroundProperty, "B.Input");
            var fill = new Border { CornerRadius = new CornerRadius(3), RenderTransformOrigin = new Point(0, .5) };
            fill.SetResourceReference(Border.BackgroundProperty, "B.Gradient");
            var scale = new ScaleTransform(_loaded ? 1 : 0, 1);
            fill.RenderTransform = scale;
            track.Child = fill;
            // Jauge sur toute la largeur de la page, texte centré au-dessus.
            p.Children.Add(track);

            var cards = new UniformGrid { Columns = 3, Margin = new Thickness(0, 34, 0, 0) };
            cards.Children.Add(FeatureTile("", "Santé et diagnostic", "Du symptôme à la cause, sans chercher dans dix outils."));
            cards.Children.Add(FeatureTile("", "Virtualisation", "WSL, VM Hyper-V et Docker réunis dans une seule flotte."));
            cards.Children.Add(FeatureTile("", "Sécurité", "Audit, pare-feu et réputation des fichiers, expliqués."));
            p.Children.Add(cards);

            if (_loaded) { status.Text = "Vigie est prêt."; return p; }

            // Le chargement réel (réglages, licence, thème) est déjà fait : la barre laisse le temps de lire, sans faire attendre.
            string[] lines = { "Lecture des réglages…", "Vérification de la licence…", "Préparation des thèmes…", "Lecture de l'état du poste…", "Vigie est prêt." };
            var k = 0;
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(Calm ? 1 : 380) };
            timer.Tick += (s, e) =>
            {
                if (k < lines.Length) status.Text = lines[k++];
                if (k < lines.Length) return;
                timer.Stop();
                _loaded = true;
                if (_at == 0) { _next.IsEnabled = true; _next.Focus(); }
            };
            if (Calm) scale.ScaleX = 1;
            else scale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(380 * lines.Length)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseInOut } });
            timer.Start();
            return p;
        }

        private Border FeatureTile(string glyph, string title, string text)
        {
            var s = new StackPanel();
            var icon = new TextBlock { Text = glyph, FontSize = 20, Margin = new Thickness(0, 0, 0, 8) };
            icon.SetResourceReference(StyleProperty, "T.Icon");
            icon.SetResourceReference(TextBlock.ForegroundProperty, "B.Accent");
            s.Children.Add(icon);
            s.Children.Add(new TextBlock { Text = title, Style = PanelKit.Style("T.H2"), FontSize = 14 });
            s.Children.Add(Note(text, "T.Sub", 4));
            return new Border { Style = PanelKit.Style("Tile"), Child = s, Margin = new Thickness(0, 0, 10, 0), Padding = new Thickness(14) };
        }

        // ----- 1. Thème -----

        private UIElement ThemePage()
        {
            var all = Entitlements.Allows(Feature.AllThemes);
            var p = Page(Step(1), "Choisissez votre thème",
                "Cinq thèmes fixes sont offerts à tous : ils ne coûtent rien à la machine, même sur un poste déjà à genoux. Cliquez pour l'appliquer, l'effet est immédiat.");
            var free = new UniformGrid { Columns = 3, Margin = new Thickness(0, 16, 0, 0) };
            foreach (var t in ThemeManager.All.Where(t => t.Free)) free.Children.Add(ThemeCard(t, true));
            p.Children.Add(free);

            var head = new DockPanel { Margin = new Thickness(0, 18, 0, 0) };
            head.Children.Add(new TextBlock { Text = "Thèmes animés", Style = PanelKit.Style("T.H2"), FontSize = 14, VerticalAlignment = VerticalAlignment.Center });
            if (!all) head.Children.Add(Badge("Pro", "B.Gradient", "B.OnAccent", new Thickness(8, 0, 0, 0)));
            p.Children.Add(head);
            p.Children.Add(Note(all ? "Votre offre les comprend : survolez une vignette pour l'animer."
                : "Des scènes vivantes qui réagissent à la charge du poste, avec l'offre Pro. Survolez pour les voir bouger.", "T.Sub", 2));
            var live = new UniformGrid { Columns = 5, Margin = new Thickness(0, 10, 0, 0) };
            foreach (var t in ThemeManager.All.Where(t => !t.Free)) live.Children.Add(ThemeCard(t, all));
            p.Children.Add(live);
            return p;
        }

        private UIElement ThemeCard(ThemeDef t, bool usable)
        {
            var current = ThemeManager.Current.Id == t.Id;
            var big = t.Free;
            var preview = new Grid { Height = big ? 92 : 56 };
            preview.Children.Add(new Vigie.Visual.LivingBackground { ThemeOverride = t.Id });
            // Pastilles des deux accents : on voit la couleur des boutons avant même de cliquer.
            var swatch = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(8) };
            foreach (var c in new[] { t.Accent, t.Accent2 })
                swatch.Children.Add(new Border { Width = 12, Height = 12, CornerRadius = new CornerRadius(6), Margin = new Thickness(0, 0, 4, 0), Background = ThemeManager.Brush(c), BorderBrush = ThemeManager.Brush(Colors.White, .5), BorderThickness = new Thickness(1) });
            if (big) preview.Children.Add(swatch);
            if (current) preview.Children.Add(Badge("", "B.Accent", "B.OnAccent", new Thickness(0, 8, 8, 0), true, HorizontalAlignment.Right));
            else if (!usable) preview.Children.Add(new Vigie.Visual.LockMark { Feature = Feature.AllThemes, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 6, 6, 0) });

            var clip = new Border { Child = preview, CornerRadius = new CornerRadius(10, 10, 0, 0), ClipToBounds = true };
            var text = new StackPanel { Margin = new Thickness(10, 7, 10, 9) };
            text.Children.Add(new TextBlock { Text = t.Name, Style = PanelKit.Style("T.H2"), FontSize = big ? 13.5 : 12 });
            if (big) text.Children.Add(new TextBlock { Text = t.Tagline, Style = PanelKit.Style("T.Sub"), FontSize = 11, TextTrimming = TextTrimming.CharacterEllipsis });
            var stack = new StackPanel { Children = { clip, text } };
            var card = new Border
            {
                Child = stack, CornerRadius = new CornerRadius(11), BorderThickness = new Thickness(current ? 2 : 1),
                Background = B("B.Panel"), BorderBrush = B(current ? "B.Accent" : "B.Stroke"), Margin = new Thickness(0, 0, 10, 10)
            };
            card.ToolTip = usable ? t.Tagline : t.Tagline + " · offre Pro";
            if (usable)
            {
                card.Cursor = Cursors.Hand;
                card.MouseLeftButtonUp += (s, e) => Gate.PickTheme(t.Id);
            }
            else card.Opacity = .9;
            return card;
        }

        private Border Badge(string text, string back, string fore, Thickness margin, bool glyph = false, HorizontalAlignment align = HorizontalAlignment.Left)
        {
            var b = new Border
            {
                CornerRadius = new CornerRadius(8), Padding = new Thickness(8, 2, 8, 3), Margin = margin, Background = B(back),
                HorizontalAlignment = align, VerticalAlignment = glyph ? VerticalAlignment.Top : VerticalAlignment.Center,
                Child = new TextBlock
                {
                    Text = text, FontSize = glyph ? 11 : 11.5, FontWeight = FontWeights.SemiBold, Foreground = B(fore),
                    FontFamily = glyph ? new FontFamily("Segoe MDL2 Assets") : (FontFamily)FindResource("FontUi")
                }
            };
            return b;
        }

        // ----- 2. Mode -----

        /// <summary>Type de Windows lu dans le registre : LanmanNt pour un contrôleur de domaine, ServerNT pour un serveur.</summary>
        private static string ProductType()
        {
            try
            {
                using var k = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\ProductOptions");
                return k?.GetValue("ProductType") as string ?? "WinNT";
            }
            catch (Exception ex) when (ex is System.Security.SecurityException || ex is UnauthorizedAccessException || ex is IOException) { return "WinNT"; }
        }

        private UIElement ModePage()
        {
            var type = ProductType();
            var dc = type.Equals("LanmanNt", StringComparison.OrdinalIgnoreCase);
            var server = dc || type.Equals("ServerNT", StringComparison.OrdinalIgnoreCase);
            // Un seul mode possible sur ce poste : il est choisi d'office, la page reste affichée pour expliquer pourquoi.
            if (!AdCompat.Ok && (!Nav.ModeChosen || Nav.Mode == AppMode.Domaine)) Nav.SetMode(AppMode.Poste);
            var p = Page(Step(2), "Comment exécuter Vigie ?",
                "Le même Vigie, la même licence et les mêmes réglages : seul l'ensemble de modules affichés change. Le bouton de mode, en haut à gauche, permet de basculer à tout moment.");
            var cards = new UniformGrid { Columns = 2, Margin = new Thickness(0, 16, 0, 0) };
            cards.Children.Add(ModeCard(AppMode.Poste, "", "Poste de travail",
                "Santé, diagnostic, nettoyage, disques, virtualisation, réseau et sécurité de cette machine.",
                "Offres Gratuite et Pro", !server ? "Recommandé pour ce PC" : null, null));
            cards.Children.Add(ModeCard(AppMode.Domaine, "", "AD Windows Hosting",
                "Pour un Windows Server avec Active Directory : contrôleurs, comptes, groupes, UO, stratégies de groupe et scripts déployés sur les postes. "
                + "Réseau, système, pare-feu, sécurité et journaux restent à portée.",
                "Offre " + Entitlements.PlanName(PlanTier.Ad), dc ? "Contrôleur de domaine détecté" : server ? "Windows Server détecté" : null, AdCompat.Why));
            p.Children.Add(cards);
            if (Nav.ModeChosen && Nav.Mode == AppMode.Domaine && AdCompat.Ok && !Entitlements.Allows(Feature.ActiveDirectory))
                p.Children.Add(Info("", "Les modules du domaine s'ouvrent avec l'offre " + Entitlements.PlanName(PlanTier.Ad)
                    + ". En attendant, vous pouvez parcourir le mode et repasser en Poste de travail quand vous voulez.", "B.AccentSoft"));
            return p;
        }

        /// <param name="blocked">Raison pour laquelle ce mode ne convient pas au poste, ou null. La carte est alors grisée.</param>
        private Border ModeCard(AppMode mode, string glyph, string title, string text, string plan, string tip, string blocked)
        {
            var picked = blocked == null && Nav.ModeChosen && Nav.Mode == mode;
            var s = new StackPanel();
            var top = new DockPanel();
            var icon = new Border
            {
                Width = 46, Height = 46, CornerRadius = new CornerRadius(12), Background = B(picked ? "B.Gradient" : "B.AccentSoft"),
                Child = new TextBlock { Text = glyph, FontFamily = new FontFamily("Segoe MDL2 Assets"), FontSize = 20, Foreground = B(picked ? "B.OnAccent" : "B.Accent"), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center }
            };
            top.Children.Add(icon);
            if (picked) top.Children.Add(Badge("Choisi", "B.Accent", "B.OnAccent", new Thickness(0), false, HorizontalAlignment.Right));
            else if (blocked != null) top.Children.Add(Badge(AdCompat.Label, "B.Input", "B.Dim", new Thickness(0), false, HorizontalAlignment.Right));
            else if (tip != null) top.Children.Add(Badge(tip, "B.GoodSoft", "B.Good", new Thickness(0), false, HorizontalAlignment.Right));
            s.Children.Add(top);
            var h = new TextBlock { Text = title, Style = PanelKit.Style("T.H2"), FontSize = 17, Margin = new Thickness(0, 12, 0, 0) };
            s.Children.Add(h);
            s.Children.Add(Note(text, "T.Body", 6));
            // L'offre dans une pastille aux couleurs du thème ; sur la carte choisie, déjà teintée, elle passe en accent plein.
            var pill = picked ? Badge(plan, "B.Accent", "B.OnAccent", new Thickness(0, 12, 0, 0)) : Badge(plan, "B.AccentSoft", "B.Accent", new Thickness(0, 12, 0, 0));
            pill.HorizontalAlignment = HorizontalAlignment.Left;
            s.Children.Add(pill);
            if (blocked != null) s.Children.Add(Note(blocked, "T.Label", 8));
            var card = new Border
            {
                Child = s, Padding = new Thickness(18), CornerRadius = new CornerRadius(12), Cursor = blocked == null ? Cursors.Hand : Cursors.No,
                Margin = new Thickness(mode == AppMode.Poste ? 0 : 6, 0, mode == AppMode.Poste ? 6 : 0, 0),
                BorderThickness = new Thickness(picked ? 2 : 1), Background = B(picked ? "B.AccentSoft" : "B.Panel"), BorderBrush = B(picked ? "B.Accent" : "B.Stroke")
            };
            if (blocked != null)
            {
                card.Opacity = .55;
                card.ToolTip = AdCompat.Label + " : " + blocked;
                return card;
            }
            card.MouseEnter += (a, e) => { if (!picked) card.Background = B("B.Hover"); };
            card.MouseLeave += (a, e) => { if (!picked) card.Background = B("B.Panel"); };
            card.MouseLeftButtonUp += (a, e) => { Nav.SetMode(mode); Show(_at, false); };
            return card;
        }

        private Border Info(string glyph, string text, string back)
        {
            var d = new DockPanel();
            var i = new TextBlock { Text = glyph, FontFamily = new FontFamily("Segoe MDL2 Assets"), FontSize = 16, Margin = new Thickness(0, 1, 12, 0), VerticalAlignment = VerticalAlignment.Top };
            i.SetResourceReference(TextBlock.ForegroundProperty, "B.Accent");
            d.Children.Add(i);
            d.Children.Add(Note(text, "T.Body", 0));
            return new Border { Child = d, Padding = new Thickness(14, 12, 14, 12), CornerRadius = new CornerRadius(10), Background = B(back), Margin = new Thickness(0, 14, 0, 0) };
        }

        // ----- 3. Droits -----

        private UIElement AdminPage()
        {
            var p = Page(Step(3), "Lancer Vigie en administrateur",
                "Vigie fonctionne sans élévation, mais une partie de ses fonctions touche au système et demande les droits d'administrateur pour donner le meilleur.");
            var ok = Elevation.IsAdmin;
            if (ok)
            {
                // Bandeau de confirmation, aux couleurs « succès » du thème, juste après la relance élevée.
                var done = new DockPanel();
                var tick = new TextBlock { Text = "\uE930", FontFamily = new FontFamily("Segoe MDL2 Assets"), FontSize = 20, Margin = new Thickness(0, 0, 12, 0), VerticalAlignment = VerticalAlignment.Center, Foreground = B("B.Good") };
                done.Children.Add(tick);
                done.Children.Add(new TextBlock { Text = "VIGIE est désormais lancé en tant qu'administrateur", FontSize = 15, FontWeight = FontWeights.SemiBold, Foreground = B("B.Good"), TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center });
                p.Children.Add(new Border { Child = done, Padding = new Thickness(16, 12, 16, 12), CornerRadius = new CornerRadius(10), Background = B("B.GoodSoft"), BorderBrush = B("B.Good"), BorderThickness = new Thickness(1), Margin = new Thickness(0, 16, 0, 0) });
            }
            var state = new DockPanel();
            var mark = new Border
            {
                Width = 52, Height = 52, CornerRadius = new CornerRadius(26), Background = B(ok ? "B.GoodSoft" : "B.WarnSoft"), Margin = new Thickness(0, 0, 16, 0),
                Child = new TextBlock { Text = ok ? "" : "", FontFamily = new FontFamily("Segoe MDL2 Assets"), FontSize = 22, Foreground = B(ok ? "B.Good" : "B.Warn"), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center }
            };
            state.Children.Add(mark);
            var words = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            words.Children.Add(new TextBlock { Text = ok ? "Vigie tourne en administrateur" : "Vigie tourne sans élévation", Style = PanelKit.Style("T.H2"), FontSize = 16 });
            words.Children.Add(Note(ok ? "Toutes les fonctions sont disponibles pour cette session." : "Les fonctions marquées d'un bouclier resteront verrouillées tant que Vigie n'est pas élevé.", "T.Sub", 2));
            state.Children.Add(words);
            p.Children.Add(new Border { Style = PanelKit.Style("Tile"), Child = state, Padding = new Thickness(16), Margin = new Thickness(0, 16, 0, 0) });

            var list = new UniformGrid { Columns = 2, Margin = new Thickness(0, 14, 0, 0) };
            foreach (var (g, t) in new[]
            {
                ("", "Machines virtuelles Hyper-V et réseaux des VM"),
                ("", "Nettoyage des dossiers système et des clichés"),
                ("", "Règles du pare-feu Windows"),
                ("", "Pilotes, services et programmes au démarrage"),
                ("", "Correctifs de l'audit et analyses antivirus"),
                ("", "Partitions et santé SMART des disques")
            })
            {
                var row = new DockPanel { Margin = new Thickness(0, 0, 10, 8) };
                var ic = new TextBlock { Text = g, FontFamily = new FontFamily("Segoe MDL2 Assets"), FontSize = 14, Width = 26, VerticalAlignment = VerticalAlignment.Center };
                ic.SetResourceReference(TextBlock.ForegroundProperty, "B.Accent");
                row.Children.Add(ic);
                row.Children.Add(new TextBlock { Text = t, Style = PanelKit.Style("T.Body"), TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center });
                list.Children.Add(row);
            }
            p.Children.Add(list);

            var always = new CheckBox
            {
                Content = "Toujours demander l'élévation à l'ouverture de Vigie", Style = PanelKit.Style("Toggle"), Margin = new Thickness(0, 12, 0, 0),
                IsChecked = Settings.Current.AlwaysAdmin,
                ToolTip = "Windows affichera son invite de contrôle de compte à chaque lancement. Un refus ouvre Vigie normalement."
            };
            always.Click += (s, e) => { Settings.Current.AlwaysAdmin = always.IsChecked == true; Settings.Save(); };
            p.Children.Add(always);

            if (!ok)
            {
                // Mis en avant : pleine largeur, bouclier de l'UAC et halo aux couleurs du thème.
                var label = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center };
                label.Children.Add(new TextBlock { Text = "\uEA18", FontFamily = new FontFamily("Segoe MDL2 Assets"), FontSize = 16, Margin = new Thickness(0, 0, 10, 0), VerticalAlignment = VerticalAlignment.Center });
                label.Children.Add(new TextBlock { Text = "Relancer en administrateur maintenant", FontSize = 15, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center });
                var relaunch = new Button
                {
                    Content = label, Style = PanelKit.Style("Btn.Primary"), HorizontalAlignment = HorizontalAlignment.Stretch, Margin = new Thickness(0, 18, 0, 4), Padding = new Thickness(20, 12, 20, 12),
                    ToolTip = "Windows demande l'accord, puis Vigie rouvre l'assistant à cette étape avec vos choix précédents."
                };
                if (!Calm) relaunch.Effect = new System.Windows.Media.Effects.DropShadowEffect { BlurRadius = 22, ShadowDepth = 0, Opacity = .5, Color = ThemeManager.Current.Accent };
                relaunch.Click += (s, e) =>
                {
                    Settings.Save();
                    // L'assistant reprend à cette page dans le Vigie élevé, pour constater le résultat.
                    if (!Elevation.Relaunch(Nav.HomeId, ResumeArg + _at)) Hint("Élévation refusée : Vigie reste sans droits d'administrateur, vous pourrez l'élever plus tard.");
                };
                p.Children.Add(relaunch);
            }
            return p;
        }

        // ----- 4. Dossiers -----

        private sealed class FolderRow
        {
            public string Key, Title;
            public TextBox Box;
            public string Default;
            public Func<string, string> Check;
            public Action<string> Save;
        }

        private UIElement FoldersPage()
        {
            var p = Page(Step(4), "Où Vigie range-t-il ce qu'il crée ?",
                "Par défaut, tout se range à côté de Vigie.exe : copier le dossier suffit à tout retrouver sur un autre poste. Les VM et les distributions occupent vite des dizaines de Go, un disque de données leur convient mieux.");
            var keep = _folders.ToDictionary(f => f.Key, f => f.Box.Text);
            _folders.Clear();
            var list = new StackPanel { Margin = new Thickness(0, 12, 0, 0) };
            Folder(list, keep, "vm", "", "Machines virtuelles Hyper-V", "Disques virtuels et configuration de chaque VM.",
                () => { var c = Settings.Current.VmFolder; Settings.Current.VmFolder = null; var d = HyperV.DefaultFolder(); Settings.Current.VmFolder = c; return d; },
                () => HyperV.DefaultFolder(), HyperV.CheckFolder, v => Settings.Current.VmFolder = v);
            Folder(list, keep, "wsl", "", "Distributions WSL", "Un sous-dossier par distribution installée, avec son disque ext4.vhdx.",
                () => { var c = Settings.Current.WslFolder; Settings.Current.WslFolder = null; var d = Hangar.WslRoot; Settings.Current.WslFolder = c; return d; },
                () => Hangar.WslRoot, HyperV.CheckFolder, v => Settings.Current.WslFolder = v);
            Folder(list, keep, "hangar", "", "Hangar : ISO, images et projets", "Images WSL et ISO vérifiées, points de retour, projets Docker Compose. Une clé USB convient.",
                () => { var c = Settings.Current.HangarFolder; Settings.Current.HangarFolder = null; var d = Hangar.Folder; Settings.Current.HangarFolder = c; return d; },
                () => Hangar.Folder, Hangar.CheckFolder, v => Settings.Current.HangarFolder = v);
            Folder(list, keep, "drivers", "", "Pilotes téléchargés", "Paquets Microsoft Update enregistrés et vérifiés, jamais installés sans vous.",
                () => { var c = Settings.Current.DriversFolder; Settings.Current.DriversFolder = null; var d = DriverDownloader.DefaultRoot; Settings.Current.DriversFolder = c; return d; },
                () => DriverDownloader.DefaultRoot, Hangar.CheckFolder, v => Settings.Current.DriversFolder = v);
            p.Children.Add(list);

            var fixedHead = new TextBlock { Text = "Emplacements fixes", Style = PanelKit.Style("T.H2"), FontSize = 14, Margin = new Thickness(0, 16, 0, 0) };
            p.Children.Add(fixedHead);
            p.Children.Add(Row("Réglages", Settings.Current.Ghost ? "Mode Fantôme : rien n'est écrit" : Settings.DataDir + "  (réglages, coffre des connexions, clés)", 110));
            p.Children.Add(Row("Outils d'analyse", ToolFetcher.BaseDir + "  (Autoruns, Sigcheck, ClamAV et Microsoft Safety Scanner, téléchargés à la demande ; imposé : un dossier que nul autre compte ne peut modifier)", 110));
            return p;
        }

        private void Folder(Panel into, Dictionary<string, string> keep, string key, string glyph, string title, string text,
            Func<string> fallback, Func<string> current, Func<string, string> check, Action<string> save)
        {
            var def = fallback();
            var box = new TextBox { Text = keep.TryGetValue(key, out var k) ? k : current(), VerticalContentAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) };
            var row = new FolderRow { Key = key, Title = title, Box = box, Default = def, Check = check, Save = save };
            _folders.Add(row);

            var g = new Grid();
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(40) });
            g.ColumnDefinitions.Add(new ColumnDefinition());
            var ic = new TextBlock { Text = glyph, FontFamily = new FontFamily("Segoe MDL2 Assets"), FontSize = 18, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(2, 2, 0, 0) };
            ic.SetResourceReference(TextBlock.ForegroundProperty, "B.Accent");
            g.Children.Add(ic);
            var body = new StackPanel();
            var head = new DockPanel();
            var space = new TextBlock { Style = PanelKit.Style("T.Label"), VerticalAlignment = VerticalAlignment.Center };
            DockPanel.SetDock(space, Dock.Right);
            head.Children.Add(space);
            head.Children.Add(new TextBlock { Text = title, Style = PanelKit.Style("T.H2"), FontSize = 13.5 });
            body.Children.Add(head);
            body.Children.Add(Note(text, "T.Sub", 1));
            var line = new DockPanel { Margin = new Thickness(0, 8, 0, 0) };
            var browse = new Button { Content = "Parcourir…", Style = PanelKit.Style("Btn") };
            var reset = new Button { Content = "", Style = PanelKit.Style("Btn.Icon"), ToolTip = "Revenir à l'emplacement par défaut : " + def, Margin = new Thickness(6, 0, 0, 0) };
            DockPanel.SetDock(reset, Dock.Right);
            DockPanel.SetDock(browse, Dock.Right);
            line.Children.Add(reset);
            line.Children.Add(browse);
            line.Children.Add(box);
            body.Children.Add(line);
            var warn = new TextBlock { Style = PanelKit.Style("T.Label"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 0) };
            body.Children.Add(warn);
            Grid.SetColumn(body, 1);
            g.Children.Add(body);

            void Refresh()
            {
                var v = box.Text.Trim().TrimEnd('\\');
                var bad = check(v);
                warn.Text = bad ?? "";
                warn.Visibility = bad == null ? Visibility.Collapsed : Visibility.Visible;
                warn.Foreground = B("B.Bad");
                space.Text = FreeSpace(v);
            }
            box.TextChanged += (s, e) => Refresh();
            reset.Click += (s, e) => box.Text = def;
            browse.Click += (s, e) =>
            {
                using var d = new System.Windows.Forms.FolderBrowserDialog { Description = title, ShowNewFolderButton = true };
                var start = box.Text.Trim();
                while (!string.IsNullOrEmpty(start) && !Directory.Exists(start)) start = Path.GetDirectoryName(start);
                if (!string.IsNullOrEmpty(start)) d.SelectedPath = start;
                if (d.ShowDialog() == System.Windows.Forms.DialogResult.OK) box.Text = d.SelectedPath.TrimEnd('\\');
            };
            Refresh();
            into.Children.Add(new Border { Style = PanelKit.Style("Tile"), Child = g, Margin = new Thickness(0, 0, 0, 8), Padding = new Thickness(14, 12, 14, 12) });
        }

        private static string FreeSpace(string path)
        {
            try
            {
                var root = Path.GetPathRoot(path);
                if (string.IsNullOrEmpty(root)) return "";
                var d = new DriveInfo(root);
                return d.IsReady ? Fmt.Size(d.AvailableFreeSpace) + " libres sur " + root.TrimEnd('\\') : "";
            }
            catch (Exception ex) when (ex is ArgumentException || ex is IOException || ex is UnauthorizedAccessException) { return ""; }
        }

        /// <summary>Un dossier laissé à sa valeur par défaut n'est pas enregistré : il suit alors Vigie si on le déplace.</summary>
        private void SaveFolders()
        {
            foreach (var f in _folders)
            {
                var v = f.Box.Text.Trim().TrimEnd('\\');
                f.Save(string.Equals(v, f.Default.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase) ? null : v);
            }
            Settings.Save();
        }

        // ----- 5. Offres -----

        private UIElement OffersPage()
        {
            var p = Page(Step(5), "Choisissez la licence qui vous ressemble",
                "Vigie Gratuite suffit pour comprendre et soigner un poste. Pro et AD Windows Hosting se paient une seule fois, sans abonnement.");
            var plan = LicenseManager.Plan;
            var grid = new Grid { Margin = new Thickness(0, 18, 0, 0) };
            var offers = Entitlements.Offers;
            for (var i = 0; i < offers.Count; i++)
            {
                grid.ColumnDefinitions.Add(new ColumnDefinition());
                var card = OfferCard(offers[i], offers[i].Tier == plan);
                card.Margin = new Thickness(i == 0 ? 0 : 6, offers[i].Recommended ? 0 : 14, i == offers.Count - 1 ? 0 : 6, 0);
                Grid.SetColumn(card, i);
                grid.Children.Add(card);
            }
            p.Children.Add(grid);
            p.Children.Add(Info("", Entitlements.Promise, "B.PanelHi"));
            return p;
        }

        private Border OfferCard(PlanOffer o, bool mine)
        {
            var s = new StackPanel();
            // Pastille au-dessus du nom : côte à côte, elles se marchent dessus dès que le nom est long.
            var badge = mine ? Badge("Votre offre", "B.GoodSoft", "B.Good", new Thickness(0, 0, 0, 8))
                : o.Recommended ? Badge("★ Recommandé", "B.Gradient", "B.OnAccent", new Thickness(0, 0, 0, 8)) : null;
            if (badge != null)
            {
                badge.HorizontalAlignment = HorizontalAlignment.Left;
                s.Children.Add(badge);
            }
            s.Children.Add(new TextBlock { Text = o.Name, Style = PanelKit.Style("T.H2"), FontSize = 16, TextWrapping = TextWrapping.Wrap });

            var price = new TextBlock { Margin = new Thickness(0, 10, 0, 0) };
            var amount = new System.Windows.Documents.Run(o.Price) { FontSize = 30, FontWeight = FontWeights.Bold };
            if (o.Recommended) amount.Foreground = B("B.Gradient");
            else amount.SetResourceReference(System.Windows.Documents.TextElement.ForegroundProperty, "B.Text");
            price.Inlines.Add(amount);
            price.Inlines.Add(new System.Windows.Documents.Run(o.Tier == PlanTier.Free ? "  pour toujours" : "  une seule fois") { FontSize = 12, Foreground = B("B.Dim") });
            price.SetResourceReference(TextBlock.FontFamilyProperty, "FontUi");
            s.Children.Add(price);
            s.Children.Add(Note(o.Tagline, "T.Sub", 4));

            var sep = new Border { Height = 1, Margin = new Thickness(0, 12, 0, 10), Background = B("B.Stroke") };
            s.Children.Add(sep);
            foreach (var point in o.Points)
            {
                var row = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };
                var check = new TextBlock { Text = "", FontFamily = new FontFamily("Segoe MDL2 Assets"), FontSize = 11, Width = 20, Margin = new Thickness(0, 3, 0, 0), VerticalAlignment = VerticalAlignment.Top };
                check.Foreground = B(o.Recommended ? "B.Accent" : "B.Good");
                row.Children.Add(check);
                row.Children.Add(new TextBlock { Text = point, Style = PanelKit.Style("T.Body"), FontSize = 12.5, TextWrapping = TextWrapping.Wrap });
                s.Children.Add(row);
            }

            if (o.Tier != PlanTier.Free && !mine && o.Tier > LicenseManager.Plan)
            {
                var go = new Button { Content = "Découvrir " + o.Name, Style = PanelKit.Style(o.Recommended ? "Btn.Primary" : "Btn"), Margin = new Thickness(0, 12, 0, 0), HorizontalAlignment = HorizontalAlignment.Stretch };
                go.Click += (a, e) => Finish("account");
                s.Children.Add(go);
            }

            var card = new Border { Child = s, Padding = new Thickness(18), CornerRadius = new CornerRadius(14), Background = B(o.Recommended ? "B.AccentSoft" : "B.Panel") };
            if (o.Recommended)
            {
                card.BorderThickness = new Thickness(2);
                card.BorderBrush = B("B.Gradient");
                if (!Calm)
                    card.Effect = new System.Windows.Media.Effects.DropShadowEffect { BlurRadius = 26, ShadowDepth = 0, Opacity = .35, Color = ThemeManager.Current.Accent };
            }
            else
            {
                card.BorderThickness = new Thickness(1);
                card.BorderBrush = B(mine ? "B.Good" : "B.Stroke");
            }
            return card;
        }
    }
}

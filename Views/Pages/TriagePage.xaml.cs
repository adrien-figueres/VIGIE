using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using Vigie.Core;
using Vigie.Visual;

namespace Vigie.Views.Pages
{
    public partial class TriagePage : UserControl, IPage
    {
        private sealed class Card
        {
            public string Id { get; set; }
            public string Glyph { get; set; }
            public string Title { get; set; }
            public string Hint { get; set; }
            public string Last { get; set; }
        }

        public static readonly DependencyProperty ZoomProperty =
            DependencyProperty.Register(nameof(Zoom), typeof(Transform), typeof(TriagePage), new PropertyMetadata(Transform.Identity));

        /// <summary>Échelle du contenu : LayoutTransform, pour que le texte se recoupe à la nouvelle largeur.</summary>
        public Transform Zoom
        {
            get => (Transform)GetValue(ZoomProperty);
            set => SetValue(ZoomProperty, value);
        }

        private const string Pitch = "Partez du symptôme : Vigie enchaîne les contrôles, en lecture seule, et propose un verdict.";

        private readonly List<NodeRow> _rows = new List<NodeRow>();
        private CancellationTokenSource _cts;
        private Runbook _book;
        private double _zoom;

        private static bool Motion => Settings.Current.Motion > 0;

        public TriagePage()
        {
            InitializeComponent();
            FillCards();
            SizeChanged += (s, e) => Rescale();
        }

        // Tailles dessinées pour 1320 × 720, la page dans la fenêtre par défaut : le reste de l'écran profite aux cartes.
        private void Rescale()
        {
            var z = Math.Round(Math.Max(.8, Math.Min(2.2, Math.Min(ActualWidth / 1320, ActualHeight / 720))), 2);
            if (z == _zoom) return;
            _zoom = z;
            Zoom = new ScaleTransform(z, z);
        }

        public void OnEnter() => FillCards();

        // Un diagnostic n'a de sens que regardé, et ses mesures chargent la machine : on le coupe en partant.
        public void OnLeave() => _cts?.Cancel();

        private void FillCards()
        {
            Cards.ItemsSource = Runbooks.All.Select(b =>
            {
                var l = Runbooks.Latest(b.Id);
                return new Card
                {
                    Id = b.Id, Glyph = b.Glyph, Title = b.Title, Hint = b.Hint,
                    Last = l == null ? b.Count + " contrôles" : "Dernier verdict à " + l.Ended.ToString("HH:mm") + " : " + Runbooks.StatusLabel(l.Worst)
                };
            }).ToList();
        }

        private void OnCard(object s, RoutedEventArgs e) => Launch((string)((Button)s).Tag);
        private void OnAgain(object s, RoutedEventArgs e) { if (_book != null) Launch(_book.Id); }
        private void OnStop(object s, RoutedEventArgs e) => _cts?.Cancel();

        private void OnBack(object s, RoutedEventArgs e)
        {
            _cts?.Cancel();
            FillCards();
            RunView.Visibility = Visibility.Collapsed;
            Cards.Visibility = Visibility.Visible;
            BackBtn.Visibility = AgainBtn.Visibility = StopBtn.Visibility = Visibility.Collapsed;
            Head.Text = "Diagnostic";
            Sub.Text = Pitch;
        }

        /// <summary>Lance un parcours par son id, depuis une carte ou depuis un autre module.</summary>
        public async void Launch(string id)
        {
            var book = Runbooks.All.FirstOrDefault(b => b.Id == id);
            if (book == null) return;
            _cts?.Cancel();
            var cts = new CancellationTokenSource();
            _cts = cts;
            _book = book;

            Cards.Visibility = Visibility.Collapsed;
            RunView.Visibility = Visibility.Visible;
            Head.Text = book.Title;
            Sub.Text = book.Count + " contrôles automatiques, en lecture seule.";
            BackBtn.Visibility = StopBtn.Visibility = Visibility.Visible;
            AgainBtn.Visibility = Visibility.Collapsed;

            Nodes.Children.Clear();
            FixList.Children.Clear();
            _rows.Clear();
            for (var i = 0; i < book.Count; i++)
            {
                var row = new NodeRow(book.Checks[i].Title, i == book.Count - 1);
                _rows.Add(row);
                Nodes.Children.Add(row);
            }
            FixSub.Text = "Rien n'est appliqué sans votre accord.";
            FixList.Children.Add(Note("Les correctifs apparaîtront à la fin du parcours."));

            VerdictLabel.Text = "DIAGNOSTIC EN COURS";
            VerdictText.Text = "Premier contrôle…";
            CauseText.Visibility = Visibility.Collapsed;
            VerdictIcon.Text = "";
            ProgressText.Text = "0/" + book.Count;
            Progress.BeginAnimation(Ring.ValueProperty, null);
            Progress.Value = 0;
            Progress.SetResourceReference(Ring.StrokeProperty, "B.Accent");

            var res = await Runbooks.Run(book, (i, st) => Dispatcher.BeginInvoke(new Action(() =>
            {
                if (_cts == cts) Show(i, st, book.Count);
            })), cts.Token, Motion ? 320 : 0);

            if (_cts != cts) return;
            StopBtn.Visibility = Visibility.Collapsed;
            AgainBtn.Visibility = Visibility.Visible;
            // Après les derniers BeginInvoke des nœuds, pour que le verdict arrive une fois la ligne complète.
            await Dispatcher.InvokeAsync(() => Conclude(res), System.Windows.Threading.DispatcherPriority.Background);
        }

        private TextBlock Note(string text) => new TextBlock { Text = text, Style = (Style)FindResource("T.Sub") };

        private void Show(int i, RunStep st, int total)
        {
            _rows[i].Set(st);
            if (st.Status == CheckStatus.Running)
            {
                VerdictText.Text = st.Title + "…";
                ProgressText.Text = (i + 1) + "/" + total;
                _rows[i].BringIntoView();
            }
            else if (Motion)
                Progress.BeginAnimation(Ring.ValueProperty, new DoubleAnimation((i + 1.0) / total, TimeSpan.FromMilliseconds(300)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
            else Progress.Value = (i + 1.0) / total;
        }

        private void Conclude(RunbookResult r)
        {
            Progress.BeginAnimation(Ring.ValueProperty, null);
            Progress.Value = 1;
            ProgressText.Text = "";
            NodeScroll.ScrollToTop();
            var key = r.Interrupted ? "B.Dim" : r.Worst == CheckStatus.Bad ? "B.Bad" : r.Worst == CheckStatus.Warn ? "B.Warn" : r.Worst == CheckStatus.Ok ? "B.Good" : "B.Dim";
            Progress.SetResourceReference(Ring.StrokeProperty, key);
            VerdictIcon.SetResourceReference(TextBlock.ForegroundProperty, key);
            VerdictIcon.Text = r.Interrupted ? "" : NodeRow.GlyphFor(r.Worst);
            VerdictLabel.Text = r.Interrupted ? "INTERROMPU" : "VERDICT";
            VerdictText.Text = r.Verdict;
            if (!string.IsNullOrEmpty(r.Cause))
            {
                CauseText.Text = r.Cause;
                CauseText.Visibility = Visibility.Visible;
            }
            if (Motion) VerdictBox.BeginAnimation(OpacityProperty, new DoubleAnimation(.35, 1, TimeSpan.FromMilliseconds(420)));

            FixList.Children.Clear();
            if (r.Interrupted)
            {
                FixList.Children.Add(Note("Parcours interrompu : aucun correctif à proposer."));
                return;
            }
            FixSub.Text = r.Fixes.Count == 0 ? "Rien à corriger d'après ces mesures." : "Du plus pertinent au moins pertinent. Chaque action garde sa confirmation.";
            if (r.Fixes.Count == 0)
            {
                FixList.Children.Add(Note("Aucun correctif proposé."));
                return;
            }
            var delay = 0;
            for (var i = 0; i < r.Fixes.Count; i++)
            {
                var tile = FixTile(r.Fixes[i], i == 0);
                FixList.Children.Add(tile);
                if (!Motion) continue;
                tile.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(260)) { BeginTime = TimeSpan.FromMilliseconds(delay) });
                delay += 70;
            }
        }

        private Border FixTile(RunFix f, bool first)
        {
            var a = f.Action;
            var g = new Grid();
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var text = new StackPanel();
            text.Children.Add(new TextBlock { Text = f.Title, Style = (Style)FindResource("T.Body"), FontWeight = FontWeights.SemiBold, FontSize = 15 });
            var why = f.Why ?? a?.Desc;
            if (!string.IsNullOrEmpty(why)) text.Children.Add(new TextBlock { Text = why, Style = (Style)FindResource("T.Sub"), FontSize = 13.5, Margin = new Thickness(0, 2, 0, 0) });
            // Why dit pourquoi ce correctif ici ; Desc rappelle ce que fait la commande dans l'absolu.
            if (a != null && f.Why != null && !string.IsNullOrEmpty(a.Desc) && f.Why != a.Desc)
                text.Children.Add(new TextBlock { Text = a.Desc, Style = (Style)FindResource("T.Sub"), FontSize = 13.5, Margin = new Thickness(0, 2, 0, 0) });
            var tag = a == null ? "Ouvre un module de Vigie" : a.RiskLabel + (a.Admin ? " · administrateur" : "");
            text.Children.Add(new TextBlock { Text = tag, Style = (Style)FindResource("T.Label"), FontSize = 12, Margin = new Thickness(0, 4, 0, 0) });
            g.Children.Add(text);

            var danger = a != null && a.Risk == Risk.Danger;
            var b = new Button
            {
                Content = a == null ? "Ouvrir" : "Lancer",
                Style = (Style)FindResource(danger ? "Btn.Danger" : first ? "Btn.Primary" : "Btn"),
                Padding = new Thickness(14, 7, 14, 7),
                Margin = new Thickness(10, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Top
            };
            b.Click += (s, e) => RunFixNow(f);
            Grid.SetColumn(b, 2);
            g.Children.Add(b);

            if (a != null)
            {
                var info = new Border
                {
                    Background = Brushes.Transparent,
                    Padding = new Thickness(5),
                    Margin = new Thickness(8, 1, 0, 0),
                    VerticalAlignment = VerticalAlignment.Top,
                    Cursor = System.Windows.Input.Cursors.Help,
                    ToolTip = ActionTip.Build(a),
                    Child = new TextBlock { Text = "", Style = (Style)FindResource("T.Icon"), FontSize = 18 }
                };
                ((TextBlock)info.Child).SetResourceReference(TextBlock.ForegroundProperty, "B.Dim");
                ToolTipService.SetInitialShowDelay(info, 120);
                ToolTipService.SetShowDuration(info, 30000);
                Grid.SetColumn(info, 1);
                g.Children.Add(info);
            }

            return new Border { Style = (Style)FindResource("Tile"), Padding = new Thickness(12), Margin = new Thickness(0, 0, 0, 8), Child = g };
        }

        private static async void RunFixNow(RunFix f)
        {
            if (f.Page != null)
            {
                EventsPage.NextTab = f.Tab;
                Nav.Go(f.Page);
                return;
            }
            var a = f.Action;
            if (a == null) return;
            // Execute ne confirme que Danger et l'élévation : un correctif proposé par un verdict se confirme toujours.
            if (a.Risk == Risk.Caution && (!a.Admin || Elevation.IsAdmin) &&
                !await Dlg.Confirm(a.Title, a.Desc + "\n\nCette action modifie le système. Continuer ?", "Exécuter", Risk.Caution))
                return;
            await ActionRunner.Execute(a);
        }

        /// <summary>Un nœud de la ligne de vie : il pulse pendant le contrôle puis s'allume à la couleur du résultat.</summary>
        private sealed class NodeRow : Grid
        {
            private readonly Ellipse _dot = new Ellipse { Width = 30, Height = 30, StrokeThickness = 2, VerticalAlignment = VerticalAlignment.Top };
            private readonly Ellipse _halo = new Ellipse { Width = 30, Height = 30, VerticalAlignment = VerticalAlignment.Top, Opacity = 0 };
            private readonly TextBlock _glyph = new TextBlock { FontSize = 14, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 8, 0, 0) };
            private readonly Rectangle _fill = new Rectangle { Width = 2, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 30, 0, 0) };
            private readonly TextBlock _title = new TextBlock { Opacity = .55 };
            private readonly TextBlock _state = new TextBlock { HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top, FontSize = 13.5 };
            private readonly TextBlock _finding = new TextBlock { Visibility = Visibility.Collapsed, Margin = new Thickness(0, 2, 0, 0) };
            private readonly ScaleTransform _haloScale = new ScaleTransform(1, 1, 15, 15);
            private readonly ScaleTransform _dotScale = new ScaleTransform(1, 1, 15, 15);
            private readonly ScaleTransform _fillScale = new ScaleTransform(1, 0);
            private readonly bool _last;

            public NodeRow(string title, bool last)
            {
                _last = last;
                ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(46) });
                ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                MinHeight = 52;

                var rail = new Grid { Width = 30, HorizontalAlignment = HorizontalAlignment.Left };
                if (!last)
                {
                    var track = new Rectangle { Width = 2, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 30, 0, 0) };
                    track.SetResourceReference(Shape.FillProperty, "B.Stroke");
                    rail.Children.Add(track);
                    _fill.RenderTransform = _fillScale;
                    rail.Children.Add(_fill);
                }
                _halo.RenderTransform = _haloScale;
                _dot.RenderTransform = _dotScale;
                _dot.SetResourceReference(Shape.StrokeProperty, "B.Stroke");
                _dot.SetResourceReference(Shape.FillProperty, "B.Bg");
                _halo.SetResourceReference(Shape.FillProperty, "B.Accent");
                _glyph.SetResourceReference(TextBlock.FontFamilyProperty, "FontIcon");
                rail.Children.Add(_halo);
                rail.Children.Add(_dot);
                rail.Children.Add(_glyph);
                Children.Add(rail);

                var text = new StackPanel { Margin = new Thickness(0, 2, 0, 8) };
                var line = new Grid();
                _title.Text = title;
                _title.SetResourceReference(StyleProperty, "T.Body");
                _title.FontWeight = FontWeights.SemiBold;
                _title.FontSize = 16;
                _title.Margin = new Thickness(0, 0, 110, 0);
                _state.SetResourceReference(TextBlock.FontFamilyProperty, "FontUi");
                _state.FontWeight = FontWeights.SemiBold;
                line.Children.Add(_title);
                line.Children.Add(_state);
                text.Children.Add(line);
                _finding.SetResourceReference(StyleProperty, "T.Sub");
                _finding.FontSize = 14;
                text.Children.Add(_finding);
                SetColumn(text, 1);
                Children.Add(text);
            }

            public static string GlyphFor(CheckStatus s) => s switch
            {
                CheckStatus.Ok => "",
                CheckStatus.Warn => "",
                CheckStatus.Bad => "",
                CheckStatus.Unavailable => "",
                CheckStatus.Skipped => "",
                _ => ""
            };

            private static string BrushFor(CheckStatus s) => s switch
            {
                CheckStatus.Ok => "B.Good",
                CheckStatus.Warn => "B.Warn",
                CheckStatus.Bad => "B.Bad",
                _ => "B.Dim"
            };

            public void Set(RunStep st)
            {
                _state.Text = st.Status == CheckStatus.Pending ? "" : Runbooks.StatusLabel(st.Status);
                if (st.Status == CheckStatus.Running)
                {
                    _title.Opacity = 1;
                    _dot.SetResourceReference(Shape.StrokeProperty, "B.Accent");
                    _state.SetResourceReference(TextBlock.ForegroundProperty, "B.Accent");
                    if (!Motion) { _halo.Opacity = .25; return; }
                    _halo.BeginAnimation(OpacityProperty, new DoubleAnimation(.5, 0, TimeSpan.FromMilliseconds(1100)) { RepeatBehavior = RepeatBehavior.Forever });
                    var grow = new DoubleAnimation(1, 2, TimeSpan.FromMilliseconds(1100)) { RepeatBehavior = RepeatBehavior.Forever, EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut } };
                    _haloScale.BeginAnimation(ScaleTransform.ScaleXProperty, grow);
                    _haloScale.BeginAnimation(ScaleTransform.ScaleYProperty, grow);
                    return;
                }

                _halo.BeginAnimation(OpacityProperty, null);
                _haloScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
                _haloScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
                _halo.Opacity = 0;

                var key = BrushFor(st.Status);
                var skipped = st.Status == CheckStatus.Skipped;
                _title.Opacity = skipped ? .55 : 1;
                _dot.SetResourceReference(Shape.StrokeProperty, key);
                _state.SetResourceReference(TextBlock.ForegroundProperty, key);
                _dot.SetResourceReference(Shape.FillProperty, skipped ? "B.Bg" : key);
                _glyph.Text = GlyphFor(st.Status);
                _glyph.SetResourceReference(TextBlock.ForegroundProperty, skipped ? "B.Dim" : "B.OnAccent");
                if (!_last) _fill.SetResourceReference(Shape.FillProperty, key);

                if (!string.IsNullOrEmpty(st.Finding))
                {
                    _finding.Text = st.Finding;
                    _finding.Visibility = Visibility.Visible;
                }

                if (!Motion)
                {
                    _fillScale.ScaleY = 1;
                    return;
                }
                var pop = new DoubleAnimation(.5, 1, TimeSpan.FromMilliseconds(320)) { EasingFunction = new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = .7 } };
                _dotScale.BeginAnimation(ScaleTransform.ScaleXProperty, pop);
                _dotScale.BeginAnimation(ScaleTransform.ScaleYProperty, pop);
                _finding.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(280)));
                _fillScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(300)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseInOut } });
            }
        }
    }
}

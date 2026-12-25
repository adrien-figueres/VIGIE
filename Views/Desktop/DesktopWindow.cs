using System;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using Vigie.Core;

namespace Vigie.Views.Desktop
{
    /// <summary>
    /// Fenêtre de la disposition Bureau : barre de titre déplaçable, réduire, agrandir, fermer, bords redimensionnables.
    /// Elle vit dans un Canvas de Vigie, pas sur le bureau de Windows : la page qu'elle montre reste la même instance qu'en dock.
    /// </summary>
    public sealed class DesktopWindow : Grid
    {
        private const double TitleHeight = 38, MinW = 520, MinH = 320;

        private readonly Border _title, _host;
        private readonly TextBlock _glyph, _text, _sub, _maxGlyph;
        private readonly string _moduleTitle;
        private TextBlock _pageTitle, _pageSub;
        private readonly StackPanel _actions;
        private Panel _pageHead;
        private Grid _liftHead;
        private readonly System.Collections.Generic.List<(UIElement El, int Index, object VAlign)> _moved = new System.Collections.Generic.List<(UIElement, int, object)>();
        private readonly Border _veil, _frame, _shadow;
        private Rect _restore;
        private Point _grab;
        private bool _dragging;

        /// <summary>Identifiant du contenu : celui du module, ou « dossier:… » pour une fenêtre de dossier.</summary>
        public string Key { get; }

        /// <summary>Module montré, ou null pour une fenêtre de dossier.</summary>
        public Module Module { get; }

        public string Title => _moduleTitle;
        public string Glyph => _glyph.Text;
        public UIElement Body => _host.Child;
        public bool Maximized { get; private set; }
        public bool Minimized { get; private set; }
        public bool IsActive { get; private set; }

        /// <summary>Le contenu héberge une fenêtre native (application embarquée, écran de VM), calculé à l'ouverture et à l'activation.</summary>
        public bool HasNative { get; private set; }

        public event Action<DesktopWindow> ActivateRequested, CloseRequested, MinimizeRequested, Moved;

        public DesktopWindow(string key, Module module, string title, string glyph)
        {
            Key = key;
            Module = module;
            _moduleTitle = title;
            SnapsToDevicePixels = true;
            // Ombre portée par un cadre vide placé dessous : posée sur la fenêtre elle-même, l'effet repeindrait toute la page à chaque changement.
            _shadow = new Border
            {
                CornerRadius = new CornerRadius(12), IsHitTestVisible = false,
                Effect = new System.Windows.Media.Effects.DropShadowEffect { BlurRadius = 26, ShadowDepth = 6, Opacity = .4, Color = Colors.Black, RenderingBias = System.Windows.Media.Effects.RenderingBias.Performance }
            };
            _shadow.SetResourceReference(Border.BackgroundProperty, "B.Bg");
            _frame = new Border { CornerRadius = new CornerRadius(12), BorderThickness = new Thickness(1) };
            _frame.SetResourceReference(Border.BackgroundProperty, "B.Bg");
            _frame.SetResourceReference(Border.BorderBrushProperty, "B.Stroke");

            _glyph = new TextBlock { Text = glyph, Style = Res<Style>("T.Icon"), FontSize = 13, Margin = new Thickness(14, 0, 10, 0) };
            _glyph.SetResourceReference(TextBlock.ForegroundProperty, "B.Accent");
            _text = new TextBlock { Text = title, FontSize = 12.5, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };

            var min = Caption("", "Réduire", () => MinimizeRequested?.Invoke(this));
            var max = Caption("", "Agrandir", ToggleMaximize);
            _maxGlyph = (TextBlock)max.Content;
            var close = Caption("", "Fermer", () => CloseRequested?.Invoke(this));
            close.MouseEnter += (s, e) => close.Background = new SolidColorBrush(Color.FromRgb(0xE8, 0x11, 0x23));
            close.MouseLeave += (s, e) => close.Background = Brushes.Transparent;

            var buttons = new StackPanel { Orientation = Orientation.Horizontal, Children = { min, max, close } };
            var bar = new DockPanel { LastChildFill = true };
            DockPanel.SetDock(buttons, Dock.Right);
            DockPanel.SetDock(_glyph, Dock.Left);
            bar.Children.Add(buttons);
            bar.Children.Add(_glyph);
            // Titre et description de la page montent dans la barre : la page n'a plus à répéter son en-tête.
            _sub = new TextBlock { FontSize = 12, Margin = new Thickness(10, 0, 12, 0), VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, Visibility = Visibility.Collapsed };
            _sub.SetResourceReference(TextBlock.ForegroundProperty, "B.Dim");
            DockPanel.SetDock(_text, Dock.Left);
            // Boutons d'en-tête de la page (Nouvelle tâche, Actualiser, recherche…), juste avant réduire, agrandir et fermer.
            _actions = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 10, 0) };
            DockPanel.SetDock(_actions, Dock.Right);
            bar.Children.Add(_actions);
            bar.Children.Add(_text);
            bar.Children.Add(_sub);

            _title = new Border { Height = TitleHeight, Child = bar, Background = Brushes.Transparent };
            _title.MouseLeftButtonDown += OnTitleDown;
            _title.MouseMove += OnTitleMove;
            _title.MouseLeftButtonUp += OnTitleUp;
            _title.LostMouseCapture += (s, e) => _dragging = false;

            _host = new Border { Margin = new Thickness(14, 4, 14, 12), ClipToBounds = true };

            // Une fenêtre native passe toujours devant le WPF : quand une autre fenêtre la recouvre, on la remplace par ce voile.
            _veil = new Border { Visibility = Visibility.Collapsed, Cursor = Cursors.Hand, CornerRadius = new CornerRadius(10) };
            _veil.SetResourceReference(Border.BackgroundProperty, "B.PanelHi");
            _veil.Child = new TextBlock { Text = "Cliquer pour afficher " + title, Style = Res<Style>("T.Sub"), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };

            var grid = new Grid { RowDefinitions = { new RowDefinition { Height = GridLength.Auto }, new RowDefinition() } };
            Grid.SetRow(_host, 1);
            Grid.SetRow(_veil, 1);
            grid.Children.Add(_title);
            grid.Children.Add(_host);
            grid.Children.Add(_veil);
            grid.Children.Add(Grip(Cursors.SizeWE, HorizontalAlignment.Right, VerticalAlignment.Stretch, 6, double.NaN, true, false));
            grid.Children.Add(Grip(Cursors.SizeNS, HorizontalAlignment.Stretch, VerticalAlignment.Bottom, double.NaN, 6, false, true));
            grid.Children.Add(Grip(Cursors.SizeNWSE, HorizontalAlignment.Right, VerticalAlignment.Bottom, 14, 14, true, true));
            Grid.SetRowSpan(grid.Children[grid.Children.Count - 1], 2);
            Grid.SetRowSpan(grid.Children[grid.Children.Count - 2], 2);
            Grid.SetRowSpan(grid.Children[grid.Children.Count - 3], 2);
            _frame.Child = grid;
            Children.Add(_shadow);
            Children.Add(_frame);

            Width = 900;
            Height = 600;
            // Un clic n'importe où dans la fenêtre la passe au premier plan, sans voler le clic au contrôle visé.
            PreviewMouseDown += (s, e) => ActivateRequested?.Invoke(this);
        }

        private static T Res<T>(string key) => (T)Application.Current.FindResource(key);

        private Button Caption(string glyph, string tip, Action run)
        {
            var b = new Button
            {
                Style = Res<Style>("Btn.Ghost"),
                Content = new TextBlock { Text = glyph, Style = Res<Style>("T.Icon"), FontSize = 10 },
                Width = 44, Height = TitleHeight, Padding = new Thickness(0),
                ToolTip = tip, Focusable = false
            };
            b.Click += (s, e) => run();
            return b;
        }

        /// <summary>Poignée invisible mais cliquable : un fond transparent, pas nul, pour attraper la souris.</summary>
        private static readonly ControlTemplate GripTemplate = MakeGripTemplate();

        private static ControlTemplate MakeGripTemplate()
        {
            var f = new FrameworkElementFactory(typeof(Border));
            f.SetValue(Border.BackgroundProperty, Brushes.Transparent);
            var t = new ControlTemplate(typeof(Thumb)) { VisualTree = f };
            t.Seal();
            return t;
        }

        private Thumb Grip(Cursor cursor, HorizontalAlignment h, VerticalAlignment v, double w, double hgt, bool dx, bool dy)
        {
            var t = new Thumb { Cursor = cursor, HorizontalAlignment = h, VerticalAlignment = v, Opacity = 0, Focusable = false };
            if (!double.IsNaN(w))
            {
                t.Width = w;
            }
            if (!double.IsNaN(hgt))
            {
                t.Height = hgt;
            }
            t.Template = GripTemplate;
            t.DragDelta += (s, e) =>
            {
                if (Maximized)
                {
                    return;
                }
                if (dx)
                {
                    Width = Math.Max(MinW, Width + e.HorizontalChange);
                }
                if (dy)
                {
                    Height = Math.Max(MinH, Height + e.VerticalChange);
                }
                Moved?.Invoke(this);
            };
            return t;
        }

        // ---------- Contenu ----------

        /// <summary>Place la page dans la fenêtre, en la retirant de son ancien parent (scène du dock ou autre fenêtre).</summary>
        public void SetBody(UIElement body)
        {
            if (_host.Child == body)
            {
                return;
            }
            Detach(body);
            _host.Child = body;
            body.Visibility = Visibility.Visible;
            Absorb(body);
            ScanNative();
        }

        public UIElement TakeBody()
        {
            Release();
            var b = _host.Child;
            _host.Child = null;
            return b;
        }

        // ---------- En-tête de la page dans la barre de titre ----------

        /// <summary>
        /// Le grand titre de la page répète le nom du module, déjà écrit dans la barre de titre : on le masque, et sa ligne
        /// de description monte à côté du nom. Liaison et non copie : la page continue d'écrire son état comme avant.
        /// </summary>
        private void Absorb(UIElement body)
        {
            Release();
            if (Module == null)
            {
                return;
            }
            var title = FindTitle(body);
            if (title == null)
            {
                return;
            }
            _pageTitle = title;
            _pageSub = FindSub(title);
            title.Visibility = Visibility.Collapsed;
            _text.SetBinding(TextBlock.TextProperty, new System.Windows.Data.Binding(nameof(TextBlock.Text)) { Source = title });
            LiftActions(body, title);
            if (_pageSub == null)
            {
                return;
            }
            _pageSub.Visibility = Visibility.Collapsed;
            _sub.SetBinding(TextBlock.TextProperty, new System.Windows.Data.Binding(nameof(TextBlock.Text)) { Source = _pageSub, Converter = OneLine.Instance });
            _sub.SetBinding(TextBlock.ToolTipProperty, new System.Windows.Data.Binding(nameof(TextBlock.Text)) { Source = _pageSub });
            _sub.SetBinding(TextBlock.ForegroundProperty, new System.Windows.Data.Binding(nameof(TextBlock.Foreground)) { Source = _pageSub });
            _sub.Visibility = Visibility.Visible;
        }

        /// <summary>
        /// Les voisins du bloc titre dans la même rangée de l'en-tête (boutons, recherche, filtres) passent dans la barre de titre.
        /// Ce sont les mêmes contrôles, déplacés : leurs clics, leur état et leur visibilité restent ceux que la page pilote.
        /// L'en-tête vidé disparaît, avec sa marge.
        /// </summary>
        private void LiftActions(UIElement body, TextBlock title)
        {
            // Bloc titre : le panneau qui porte la description, sinon celui du titre (au-dessus de la rangée titre + pastilles).
            FrameworkElement block = _pageSub?.Parent as FrameworkElement ?? title.Parent as FrameworkElement;
            if (block is StackPanel sp && sp.Orientation == Orientation.Horizontal && sp.Parent is StackPanel up)
            {
                block = up;
            }
            if (!(block?.Parent is Grid head))
            {
                return;
            }
            _liftHead = head;
            var row = Grid.GetRow(block);
            var lift = new System.Collections.Generic.List<UIElement>();
            foreach (UIElement c in head.Children)
            {
                if (c != block && Grid.GetRow(c) == row && Grid.GetRowSpan(c) == 1 && !(c is TabControl))
                {
                    lift.Add(c);
                }
            }
            foreach (var c in lift)
            {
                _moved.Add((c, head.Children.IndexOf(c), c.ReadLocalValue(VerticalAlignmentProperty)));
                head.Children.Remove(c);
                if (c is FrameworkElement fe)
                {
                    fe.VerticalAlignment = VerticalAlignment.Center;
                }
                _actions.Children.Add(c);
            }
            if (lift.Count > 0 && body is FrameworkElement page)
            {
                _actions.SetBinding(DataContextProperty, new System.Windows.Data.Binding(nameof(DataContext)) { Source = page });
            }
            // L'en-tête n'a plus rien de visible : il disparaît, sa marge avec.
            var empty = true;
            foreach (UIElement c in head.Children)
            {
                if (c.Visibility == Visibility.Visible && !IsEmptyBlock(c))
                {
                    empty = false;
                    break;
                }
            }
            if (empty && head != body)
            {
                _pageHead = head;
                head.Visibility = Visibility.Collapsed;
            }
        }

        /// <summary>Bloc titre dont tout le contenu est masqué.</summary>
        private static bool IsEmptyBlock(UIElement e)
        {
            if (!(e is Panel p))
            {
                return false;
            }
            foreach (UIElement c in p.Children)
            {
                if (c.Visibility == Visibility.Visible && !IsEmptyBlock(c))
                {
                    return false;
                }
            }
            return true;
        }

        /// <summary>Une seule ligne dans la barre de titre : les retours à la ligne deviennent des espaces.</summary>
        private sealed class OneLine : System.Windows.Data.IValueConverter
        {
            public static readonly OneLine Instance = new OneLine();
            public object Convert(object v, Type t, object p, System.Globalization.CultureInfo c)
                => System.Text.RegularExpressions.Regex.Replace(v as string ?? "", @"\s*[\r\n]+\s*", " ");
            public object ConvertBack(object v, Type t, object p, System.Globalization.CultureInfo c) => throw new NotSupportedException();
        }

        /// <summary>Rend à la page son en-tête : elle peut repartir dans le dock, où il n'y a pas de barre de titre.</summary>
        private void Release()
        {
            if (_pageTitle == null)
            {
                return;
            }
            System.Windows.Data.BindingOperations.ClearAllBindings(_text);
            System.Windows.Data.BindingOperations.ClearAllBindings(_sub);
            _text.Text = _moduleTitle;
            _sub.Text = "";
            _sub.Visibility = Visibility.Collapsed;
            _sub.SetResourceReference(TextBlock.ForegroundProperty, "B.Dim");
            _pageTitle.Visibility = Visibility.Visible;
            if (_pageSub != null)
            {
                _pageSub.Visibility = Visibility.Visible;
            }
            // Les boutons retournent à leur place, dans l'ordre d'origine.
            _actions.Children.Clear();
            System.Windows.Data.BindingOperations.ClearBinding(_actions, DataContextProperty);
            if (_liftHead is Grid g)
            {
                foreach (var m in _moved.OrderBy(x => x.Index))
                {
                    g.Children.Insert(Math.Min(m.Index, g.Children.Count), m.El);
                    if (m.VAlign == DependencyProperty.UnsetValue)
                    {
                        m.El.ClearValue(VerticalAlignmentProperty);
                    }
                    else
                    {
                        m.El.SetValue(VerticalAlignmentProperty, m.VAlign);
                    }
                }
            }
            _moved.Clear();
            _liftHead = null;
            if (_pageHead != null)
            {
                _pageHead.Visibility = Visibility.Visible;
                _pageHead = null;
            }
            _pageTitle = _pageSub = null;
        }

        /// <summary>Premier titre de page (style T.Page) qui porte le nom du module : l'accueil, dont le titre est le nom du poste, garde le sien.</summary>
        private TextBlock FindTitle(DependencyObject o)
        {
            var style = Res<Style>("T.Page");
            var queue = new System.Collections.Generic.Queue<object>();
            queue.Enqueue(o);
            while (queue.Count > 0)
            {
                var n = queue.Dequeue();
                if (n is TextBlock t && t.Style == style)
                {
                    return string.Equals(t.Text, _moduleTitle, StringComparison.OrdinalIgnoreCase) ? t : null;
                }
                if (n is DependencyObject d)
                {
                    foreach (var c in LogicalTreeHelper.GetChildren(d))
                    {
                        queue.Enqueue(c);
                    }
                }
            }
            return null;
        }

        /// <summary>La description suit le titre dans le même panneau, ou suit la rangée horizontale qui porte le titre et ses pastilles.</summary>
        private static TextBlock FindSub(FrameworkElement title)
        {
            FrameworkElement node = title;
            while (node.Parent is Panel p)
            {
                var i = p.Children.IndexOf(node);
                if (i >= 0 && i + 1 < p.Children.Count && p.Children[i + 1] is TextBlock sub)
                {
                    return sub;
                }
                if (p is StackPanel sp && sp.Orientation == Orientation.Horizontal)
                {
                    node = sp;
                    continue;
                }
                return null;
            }
            return null;
        }

        public static void Detach(UIElement e)
        {
            switch (VisualTreeHelper.GetParent(e) ?? LogicalTreeHelper.GetParent(e))
            {
                case Panel p:
                    p.Children.Remove(e);
                    break;
                case Border b when b.Child == e:
                    b.Child = null;
                    break;
                case ContentControl c when c.Content == e:
                    c.Content = null;
                    break;
                case Decorator d when d.Child == e:
                    d.Child = null;
                    break;
            }
        }

        public void ScanNative() => HasNative = _host.Child != null && FindNative(_host.Child);

        private static bool FindNative(DependencyObject o)
        {
            if (o is HwndHost)
            {
                return true;
            }
            var n = VisualTreeHelper.GetChildrenCount(o);
            for (var i = 0; i < n; i++)
            {
                if (FindNative(VisualTreeHelper.GetChild(o, i)))
                {
                    return true;
                }
            }
            return false;
        }

        /// <summary>Masque la fenêtre native recouverte, pour qu'elle ne passe pas devant celles du dessus.</summary>
        public void SetCovered(bool covered)
        {
            if (_veil.Visibility == (covered ? Visibility.Visible : Visibility.Collapsed))
            {
                return;
            }
            _veil.Visibility = covered ? Visibility.Visible : Visibility.Collapsed;
            _host.Visibility = covered ? Visibility.Hidden : Visibility.Visible;
        }

        public void SetActive(bool on)
        {
            IsActive = on;
            _frame.SetResourceReference(Border.BorderBrushProperty, on ? "B.Accent" : "B.Stroke");
            _text.Opacity = on ? 1 : .7;
        }

        public void SetMinimized(bool on)
        {
            Minimized = on;
            Visibility = on ? Visibility.Collapsed : Visibility.Visible;
        }

        // ---------- Position ----------

        public Rect Bounds => new Rect(Canvas.GetLeft(this), Canvas.GetTop(this), Width, Height);

        public void Place(Rect r)
        {
            Canvas.SetLeft(this, r.X);
            Canvas.SetTop(this, r.Y);
            Width = Math.Max(MinW, r.Width);
            Height = Math.Max(MinH, r.Height);
        }

        /// <summary>Agrandie, la fenêtre suit la taille du bureau : appelé par le bureau à chaque redimensionnement.</summary>
        public void Fit(Size area)
        {
            if (!Maximized)
            {
                return;
            }
            Canvas.SetLeft(this, 0);
            Canvas.SetTop(this, 0);
            Width = Math.Max(MinW, area.Width);
            Height = Math.Max(MinH, area.Height);
        }

        public void ToggleMaximize()
        {
            var area = Parent is FrameworkElement p ? new Size(p.ActualWidth, p.ActualHeight) : new Size(Width, Height);
            if (!Maximized)
            {
                _restore = Bounds;
                Maximized = true;
                _frame.CornerRadius = _shadow.CornerRadius = new CornerRadius(0);
                Fit(area);
            }
            else
            {
                Maximized = false;
                _frame.CornerRadius = _shadow.CornerRadius = new CornerRadius(12);
                Place(_restore);
            }
            _maxGlyph.Text = Maximized ? "" : "";
            Moved?.Invoke(this);
        }

        /// <summary>Ouverture : la fenêtre jaillit depuis l'icône cliquée.</summary>
        public void Pop(Point? from)
        {
            if (Settings.Motion == 0)
            {
                return;
            }
            var b = Bounds;
            var o = from ?? new Point(b.X + b.Width / 2, b.Y + b.Height / 2);
            var scale = new ScaleTransform(1, 1, o.X - b.X, o.Y - b.Y);
            RenderTransform = scale;
            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
            var ms = TimeSpan.FromMilliseconds(220);
            scale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(.86, 1, ms) { EasingFunction = ease });
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(.86, 1, ms) { EasingFunction = ease });
            BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, ms));
        }

        // ---------- Déplacement par la barre de titre ----------

        private void OnTitleDown(object s, MouseButtonEventArgs e)
        {
            if (e.ClickCount == 2)
            {
                ToggleMaximize();
                e.Handled = true;
                return;
            }
            _grab = e.GetPosition(Parent as IInputElement);
            _dragging = true;
            _title.CaptureMouse();
            e.Handled = true;
        }

        private void OnTitleMove(object s, MouseEventArgs e)
        {
            if (!_dragging || e.LeftButton != MouseButtonState.Pressed)
            {
                return;
            }
            var area = Parent as FrameworkElement;
            var p = e.GetPosition(area);
            if (Maximized)
            {
                // Tirer une fenêtre agrandie la rend à sa taille, sous le curseur, comme sous Windows.
                if (Math.Abs(p.X - _grab.X) + Math.Abs(p.Y - _grab.Y) < 6)
                {
                    return;
                }
                var ratio = area != null && area.ActualWidth > 0 ? _grab.X / area.ActualWidth : .5;
                ToggleMaximize();
                Canvas.SetLeft(this, p.X - Width * ratio);
                Canvas.SetTop(this, Math.Max(0, p.Y - TitleHeight / 2));
                _grab = p;
                return;
            }
            var x = Canvas.GetLeft(this) + p.X - _grab.X;
            var y = Canvas.GetTop(this) + p.Y - _grab.Y;
            // La barre de titre reste toujours attrapable.
            if (area != null)
            {
                x = Math.Max(-Width + 120, Math.Min(area.ActualWidth - 120, x));
                y = Math.Max(0, Math.Min(area.ActualHeight - TitleHeight, y));
            }
            Canvas.SetLeft(this, x);
            Canvas.SetTop(this, y);
            _grab = p;
            Moved?.Invoke(this);
        }

        private void OnTitleUp(object s, MouseButtonEventArgs e)
        {
            if (!_dragging)
            {
                return;
            }
            _dragging = false;
            _title.ReleaseMouseCapture();
            // Lâchée contre le haut du bureau, la fenêtre s'agrandit.
            if (!Maximized && Parent is FrameworkElement area && e.GetPosition(area).Y <= 2)
            {
                ToggleMaximize();
            }
        }
    }
}

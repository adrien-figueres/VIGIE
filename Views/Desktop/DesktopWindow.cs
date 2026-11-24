using System;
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
        private readonly TextBlock _glyph, _text, _maxGlyph;
        private readonly Border _veil, _frame, _shadow;
        private Rect _restore;
        private Point _grab;
        private bool _dragging;

        /// <summary>Identifiant du contenu : celui du module, ou « dossier:… » pour une fenêtre de dossier.</summary>
        public string Key { get; }

        /// <summary>Module montré, ou null pour une fenêtre de dossier.</summary>
        public Module Module { get; }

        public string Title => _text.Text;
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
            bar.Children.Add(_text);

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
            if (!double.IsNaN(w)) t.Width = w;
            if (!double.IsNaN(hgt)) t.Height = hgt;
            t.Template = GripTemplate;
            t.DragDelta += (s, e) =>
            {
                if (Maximized) return;
                if (dx) Width = Math.Max(MinW, Width + e.HorizontalChange);
                if (dy) Height = Math.Max(MinH, Height + e.VerticalChange);
                Moved?.Invoke(this);
            };
            return t;
        }

        // ---------- Contenu ----------

        /// <summary>Place la page dans la fenêtre, en la retirant de son ancien parent (scène du dock ou autre fenêtre).</summary>
        public void SetBody(UIElement body)
        {
            if (_host.Child == body) return;
            Detach(body);
            _host.Child = body;
            body.Visibility = Visibility.Visible;
            ScanNative();
        }

        public UIElement TakeBody()
        {
            var b = _host.Child;
            _host.Child = null;
            return b;
        }

        public static void Detach(UIElement e)
        {
            switch (VisualTreeHelper.GetParent(e) ?? LogicalTreeHelper.GetParent(e))
            {
                case Panel p: p.Children.Remove(e); break;
                case Border b when b.Child == e: b.Child = null; break;
                case ContentControl c when c.Content == e: c.Content = null; break;
                case Decorator d when d.Child == e: d.Child = null; break;
            }
        }

        public void ScanNative() => HasNative = _host.Child != null && FindNative(_host.Child);

        private static bool FindNative(DependencyObject o)
        {
            if (o is HwndHost) return true;
            var n = VisualTreeHelper.GetChildrenCount(o);
            for (var i = 0; i < n; i++)
                if (FindNative(VisualTreeHelper.GetChild(o, i))) return true;
            return false;
        }

        /// <summary>Masque la fenêtre native recouverte, pour qu'elle ne passe pas devant celles du dessus.</summary>
        public void SetCovered(bool covered)
        {
            if (_veil.Visibility == (covered ? Visibility.Visible : Visibility.Collapsed)) return;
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
            if (!Maximized) return;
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
            if (Settings.Motion == 0) return;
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
            if (e.ClickCount == 2) { ToggleMaximize(); e.Handled = true; return; }
            _grab = e.GetPosition(Parent as IInputElement);
            _dragging = true;
            _title.CaptureMouse();
            e.Handled = true;
        }

        private void OnTitleMove(object s, MouseEventArgs e)
        {
            if (!_dragging || e.LeftButton != MouseButtonState.Pressed) return;
            var area = Parent as FrameworkElement;
            var p = e.GetPosition(area);
            if (Maximized)
            {
                // Tirer une fenêtre agrandie la rend à sa taille, sous le curseur, comme sous Windows.
                if (Math.Abs(p.X - _grab.X) + Math.Abs(p.Y - _grab.Y) < 6) return;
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
            if (!_dragging) return;
            _dragging = false;
            _title.ReleaseMouseCapture();
            // Lâchée contre le haut du bureau, la fenêtre s'agrandit.
            if (!Maximized && Parent is FrameworkElement area && e.GetPosition(area).Y <= 2) ToggleMaximize();
        }
    }
}

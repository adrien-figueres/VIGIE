using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;

namespace Vigie.Visual
{
    /// <summary>
    /// Anneau qui tourne et une phrase : dit qu'une lecture est en cours au lieu de laisser une liste vide.
    /// L'animation ne tourne que visible, et reste immobile quand les animations sont coupées dans les Réglages.
    /// </summary>
    public sealed class Spinner : UserControl
    {
        public static readonly DependencyProperty TextProperty = DependencyProperty.Register(nameof(Text), typeof(string), typeof(Spinner),
            new PropertyMetadata("Chargement…", (d, e) => ((Spinner)d)._label.Text = (string)e.NewValue));

        public string Text
        {
            get => (string)GetValue(TextProperty);
            set => SetValue(TextProperty, value);
        }

        private readonly TextBlock _label = new TextBlock { Text = "Chargement…", TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 10, 0, 0), MaxWidth = 320 };
        private readonly RotateTransform _turn = new RotateTransform();

        public Spinner()
        {
            IsHitTestVisible = false;
            HorizontalAlignment = HorizontalAlignment.Center;
            VerticalAlignment = VerticalAlignment.Center;
            var size = 26.0;
            var track = new Ellipse { Width = size, Height = size, StrokeThickness = 3, Opacity = .25 };
            track.SetResourceReference(Shape.StrokeProperty, "B.Dim");
            // Un quart de cercle : la longueur des tirets se compte en épaisseurs de trait.
            var arc = new Ellipse
            {
                Width = size, Height = size, StrokeThickness = 3, StrokeDashCap = PenLineCap.Round,
                StrokeDashArray = new DoubleCollection { Math.PI * (size - 3) / 3 / 4, 100 },
                RenderTransformOrigin = new Point(.5, .5), RenderTransform = _turn
            };
            arc.SetResourceReference(Shape.StrokeProperty, "B.Accent");
            var ring = new Grid { Width = size, Height = size, HorizontalAlignment = HorizontalAlignment.Center };
            ring.Children.Add(track);
            ring.Children.Add(arc);

            _label.SetResourceReference(StyleProperty, "T.Sub");
            var stack = new StackPanel();
            stack.Children.Add(ring);
            stack.Children.Add(_label);
            Content = stack;
            IsVisibleChanged += (s, e) => Animate(IsVisible);
        }

        private void Animate(bool on)
        {
            if (!on || Core.Settings.Motion == 0)
            {
                _turn.BeginAnimation(RotateTransform.AngleProperty, null);
                return;
            }
            _turn.BeginAnimation(RotateTransform.AngleProperty, new DoubleAnimation(0, 360, TimeSpan.FromMilliseconds(900)) { RepeatBehavior = RepeatBehavior.Forever });
        }

        /// <summary>Montre l'anneau avec sa phrase, ou le cache.</summary>
        public void Show(bool on, string text = null)
        {
            if (text != null)
            {
                Text = text;
            }
            Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        }
    }
}

using System;
using System.Windows;
using System.Windows.Media;
using Vigie.Core;

namespace Vigie.Visual
{
    /// <summary>Courbe d'historique compacte. Assigner Values puis appeler Refresh().</summary>
    public sealed class Sparkline : FrameworkElement
    {
        public double[] Values { get; set; }
        public double Max { get; set; } = 1;
        public bool AutoScale { get; set; }

        public static readonly DependencyProperty StrokeProperty = DependencyProperty.Register(nameof(Stroke), typeof(Brush), typeof(Sparkline),
            new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

        public Brush Stroke
        {
            get => (Brush)GetValue(StrokeProperty);
            set => SetValue(StrokeProperty, value);
        }

        public void Refresh() => InvalidateVisual();

        protected override void OnRender(DrawingContext dc)
        {
            var v = Values;
            if (v == null || v.Length < 2 || ActualWidth < 2)
            {
                return;
            }
            var max = Max;
            if (AutoScale)
            {
                max = 1;
                foreach (var x in v)
                {
                    if (x > max)
                    {
                        max = x;
                    }
                }
            }

            var brush = Stroke ?? Brushes.White;
            var color = (brush as SolidColorBrush)?.Color ?? Colors.White;
            var w = ActualWidth;
            var h = ActualHeight;

            var g = new StreamGeometry();
            using (var c = g.Open())
            {
                c.BeginFigure(new Point(0, h), true, true);
                for (var i = 0; i < v.Length; i++)
                {
                    c.LineTo(new Point(i * w / (v.Length - 1), h - Math.Min(1, v[i] / max) * (h - 2) - 1), true, false);
                }
                c.LineTo(new Point(w, h), false, false);
            }
            g.Freeze();
            dc.DrawGeometry(ThemeManager.Brush(color, .16), new Pen(brush, 1.2), g);
        }
    }

    /// <summary>Anneau de progression 0..1, réutilisable partout (volumes, score, jauges).</summary>
    public sealed class Ring : FrameworkElement
    {
        public static readonly DependencyProperty ValueProperty = DependencyProperty.Register(nameof(Value), typeof(double), typeof(Ring),
            new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));
        public static readonly DependencyProperty StrokeProperty = DependencyProperty.Register(nameof(Stroke), typeof(Brush), typeof(Ring),
            new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));
        public static readonly DependencyProperty TrackProperty = DependencyProperty.Register(nameof(Track), typeof(Brush), typeof(Ring),
            new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));
        public static readonly DependencyProperty ThicknessProperty = DependencyProperty.Register(nameof(Thickness), typeof(double), typeof(Ring),
            new FrameworkPropertyMetadata(6.0, FrameworkPropertyMetadataOptions.AffectsRender));

        public double Value { get => (double)GetValue(ValueProperty); set => SetValue(ValueProperty, value); }
        public Brush Stroke { get => (Brush)GetValue(StrokeProperty); set => SetValue(StrokeProperty, value); }
        public Brush Track { get => (Brush)GetValue(TrackProperty); set => SetValue(TrackProperty, value); }
        public double Thickness { get => (double)GetValue(ThicknessProperty); set => SetValue(ThicknessProperty, value); }

        protected override void OnRender(DrawingContext dc) => Draw(dc, new Point(ActualWidth / 2, ActualHeight / 2),
            Math.Min(ActualWidth, ActualHeight) / 2 - Thickness / 2, Value, Stroke, Track, Thickness);

        public static void Draw(DrawingContext dc, Point c, double r, double value, Brush stroke, Brush track, double thick)
        {
            if (r <= 0)
            {
                return;
            }
            if (track != null)
            {
                dc.DrawEllipse(null, new Pen(track, thick), c, r, r);
            }
            value = Math.Max(0, Math.Min(.9999, value));
            if (value <= 0 || stroke == null)
            {
                return;
            }
            var a = value * Math.PI * 2;
            var g = new StreamGeometry();
            using (var ctx = g.Open())
            {
                ctx.BeginFigure(new Point(c.X, c.Y - r), false, false);
                ctx.ArcTo(new Point(c.X + r * Math.Sin(a), c.Y - r * Math.Cos(a)), new Size(r, r), 0, value > .5, SweepDirection.Clockwise, true, false);
            }
            g.Freeze();
            dc.DrawGeometry(null, new Pen(stroke, thick) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round }, g);
        }
    }
}

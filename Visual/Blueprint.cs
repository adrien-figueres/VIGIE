using System.Windows;
using System.Windows.Media;
using Vigie.Core;

namespace Vigie.Visual
{
    /// <summary>
    /// Fond du mode Serveur AD : une trame de points façon plan d'architecte et deux lueurs aux couleurs du thème.
    /// Entièrement statique : redessiné au changement de taille ou de thème, jamais par image.
    /// </summary>
    public sealed class Blueprint : FrameworkElement
    {
        public Blueprint()
        {
            IsHitTestVisible = false;
            Loaded += (s, e) =>
            {
                ThemeManager.Changed -= InvalidateVisual;
                ThemeManager.Changed += InvalidateVisual;
            };
            Unloaded += (s, e) => ThemeManager.Changed -= InvalidateVisual;
        }

        protected override void OnRender(DrawingContext dc)
        {
            var t = ThemeManager.Current;
            var r = new Rect(RenderSize);
            dc.DrawRectangle(ThemeManager.Brush(t.Bg), null, r);

            dc.DrawRectangle(Glow(t.Accent, t.Light ? .10 : .16, new Point(.08, .0)), null, r);
            dc.DrawRectangle(Glow(t.Accent2, t.Light ? .08 : .12, new Point(.95, 1)), null, r);

            const double step = 26;
            var dot = new GeometryDrawing(ThemeManager.Brush(t.Text, t.Light ? .10 : .07), null, new EllipseGeometry(new Point(step / 2, step / 2), 1, 1));
            var tile = new DrawingBrush(new DrawingGroup { Children = { new GeometryDrawing(Brushes.Transparent, null, new RectangleGeometry(new Rect(0, 0, step, step))), dot } })
            {
                TileMode = TileMode.Tile, Viewport = new Rect(0, 0, step, step), ViewportUnits = BrushMappingMode.Absolute, Stretch = Stretch.None
            };
            tile.Freeze();
            dc.DrawRectangle(tile, null, r);
        }

        private static Brush Glow(Color c, double alpha, Point center)
        {
            var b = new RadialGradientBrush(ThemeManager.Alpha(c, alpha), Colors.Transparent)
            {
                Center = center, GradientOrigin = center, RadiusX = .7, RadiusY = .8
            };
            b.Freeze();
            return b;
        }
    }
}

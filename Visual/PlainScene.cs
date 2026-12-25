using System;
using System.Windows;
using System.Windows.Media;
using Vigie.Core;

namespace Vigie.Visual
{
    /// <summary>
    /// Thèmes fixes : un fond dessiné une seule fois dans la couche fixe, sans aucune boucle de rendu.
    /// Le motif (uni, dégradé, points, grille, halo) les distingue sans rien coûter à la machine.
    /// </summary>
    public sealed class PlainScene : Scene
    {
        private readonly ThemeDef _t;
        private readonly SolidColorBrush _fill;

        public PlainScene(ThemeDef t)
        {
            _t = t;
            _fill = ThemeManager.Brush(t.Bg);
        }

        public override void DrawStill(DrawingContext dc)
        {
            var all = new Rect(0, 0, Math.Max(1, W), Math.Max(1, H));
            dc.DrawRectangle(_fill, null, all);
            var ink = _t.Light ? Colors.Black : Colors.White;
            switch (_t.Pattern)
            {
                case "degrade":
                {
                    var g = new LinearGradientBrush(ThemeManager.Mix(_t.Bg, _t.Accent, .16), _t.Bg, new Point(0, 0), new Point(.6, 1));
                    g.Freeze();
                    dc.DrawRectangle(g, null, all);
                    break;
                }
                case "halo":
                {
                    var g = new RadialGradientBrush(ThemeManager.Alpha(_t.Accent, .20), ThemeManager.Alpha(_t.Accent, 0))
                    {
                        Center = new Point(.82, .12), GradientOrigin = new Point(.82, .12), RadiusX = .7, RadiusY = .9
                    };
                    g.Freeze();
                    dc.DrawRectangle(g, null, all);
                    var g2 = new RadialGradientBrush(ThemeManager.Alpha(_t.Accent2, .10), ThemeManager.Alpha(_t.Accent2, 0))
                    {
                        Center = new Point(.1, .95), GradientOrigin = new Point(.1, .95), RadiusX = .55, RadiusY = .7
                    };
                    g2.Freeze();
                    dc.DrawRectangle(g2, null, all);
                    break;
                }
                case "points":
                {
                    var dot = ThemeManager.Brush(ink, _t.Light ? .10 : .08);
                    for (double y = 12; y < H; y += 24)
                    {
                        for (double x = 12; x < W; x += 24)
                        {
                            dc.DrawEllipse(dot, null, new Point(x, y), 1.2, 1.2);
                        }
                    }
                    break;
                }
                case "grille":
                {
                    var fine = new Pen(ThemeManager.Brush(_t.Accent, .05), 1);
                    var bold = new Pen(ThemeManager.Brush(_t.Accent, .10), 1);
                    fine.Freeze();
                    bold.Freeze();
                    var i = 0;
                    for (double x = .5; x < W; x += 28, i++)
                    {
                        dc.DrawLine(i % 5 == 0 ? bold : fine, new Point(x, 0), new Point(x, H));
                    }
                    i = 0;
                    for (double y = .5; y < H; y += 28, i++)
                    {
                        dc.DrawLine(i % 5 == 0 ? bold : fine, new Point(0, y), new Point(W, y));
                    }
                    break;
                }
            }
        }

        public override void Draw(DrawingContext dc, in SceneInput i) { }
    }
}

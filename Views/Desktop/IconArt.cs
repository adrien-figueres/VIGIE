using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Effects;
using Vigie.Core;
using Vigie.Core.Licensing;

namespace Vigie.Views.Desktop
{
    /// <summary>
    /// Icônes d'application du Bureau : une couleur franche par groupe, nuancée d'un module à l'autre, et un relief
    /// (dégradé, reflet, liseré clair en haut, ombre portée) qui ne dépend pas du thème, comme les icônes d'un vrai système.
    /// </summary>
    public static class IconArt
    {
        // Haut et bas du dégradé de chaque groupe.
        private static readonly Dictionary<string, (string Top, string Bottom)> Palette = new Dictionary<string, (string, string)>
        {
            ["diagnostic"] = ("#FF7A7A", "#D9304A"),
            ["entretien"]  = ("#FFC15A", "#EE6A12"),
            ["reseau"]     = ("#5CB4FF", "#1F5FE0"),
            ["securite"]   = ("#4BE3A4", "#0A8F62"),
            ["virt"]       = ("#B794FF", "#6D2FE6"),
            ["outils"]     = ("#3BE0F0", "#0A86A8"),
            ["vigie"]      = ("#FF8FC8", "#C42A7C"),
        };

        // Teinte voisine pour varier les modules d'un même groupe sans perdre l'air de famille.
        private static readonly string[] Shift = { "#FFFFFF", "#FFE08A", "#8AE0FF", "#FF9AD5" };

        public static (Color Top, Color Bottom) ColorsOf(Module m)
        {
            var p = m != null && Palette.TryGetValue(m.Group ?? "", out var v) ? v : ("#9AA7B8", "#5B6778");
            var top = ThemeDef.C(p.Item1);
            var bottom = ThemeDef.C(p.Item2);
            if (m == null) return (top, bottom);
            var siblings = Nav.Modules.Where(x => x.Group == m.Group).ToList();
            var i = siblings.IndexOf(m);
            if (i > 0)
            {
                var tint = ThemeDef.C(Shift[i % Shift.Length]);
                top = ThemeManager.Mix(top, tint, .16);
                bottom = ThemeManager.Mix(bottom, tint, .12);
            }
            return (top, bottom);
        }

        /// <summary>Couleur pleine du module, pour un pictogramme seul (menu Démarrer).</summary>
        public static Brush Solid(Module m)
        {
            var b = new SolidColorBrush(ThemeManager.Mix(ColorsOf(m).Top, ColorsOf(m).Bottom, .45));
            b.Freeze();
            return b;
        }

        /// <summary>Tuile en relief de la taille demandée ; grisée si l'offre ne comprend pas le module.</summary>
        public static FrameworkElement Tile(Module m, double size, string glyph = null)
        {
            var (top, bottom) = ColorsOf(m);
            var radius = size * .27;
            var allowed = m == null || Entitlements.Allows(m.Id);

            var fill = new LinearGradientBrush(top, bottom, new Point(.2, 0), new Point(.8, 1));
            fill.Freeze();
            // Liseré : clair en haut comme une arête qui prend la lumière, sombre en bas.
            var edge = new LinearGradientBrush(new GradientStopCollection
            {
                new GradientStop(Color.FromArgb(0x90, 255, 255, 255), 0),
                new GradientStop(Color.FromArgb(0x10, 255, 255, 255), .5),
                new GradientStop(Color.FromArgb(0x50, 0, 0, 0), 1)
            }, 90);
            edge.Freeze();
            var body = new Border
            {
                CornerRadius = new CornerRadius(radius), Background = fill, BorderBrush = edge, BorderThickness = new Thickness(size > 30 ? 1.2 : 1),
                Effect = size > 30 ? new DropShadowEffect { BlurRadius = 10, ShadowDepth = 3, Direction = 270, Opacity = .45, Color = ThemeManager.Mix(bottom, Colors.Black, .6), RenderingBias = RenderingBias.Performance } : null
            };

            // Reflet bombé sur la moitié haute.
            var gloss = new LinearGradientBrush(Color.FromArgb(0x66, 255, 255, 255), Color.FromArgb(0x00, 255, 255, 255), 90);
            gloss.Freeze();
            var shine = new Border
            {
                CornerRadius = new CornerRadius(radius, radius, radius * 1.6, radius * 1.6), Background = gloss,
                Height = size * .52, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(size * .05, size * .04, size * .05, 0), IsHitTestVisible = false
            };

            var g = new TextBlock
            {
                Text = glyph ?? m?.Glyph, Style = (Style)Application.Current.FindResource("T.Icon"), FontSize = size * .46, Foreground = Brushes.White,
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
                Effect = size > 30 ? new DropShadowEffect { BlurRadius = 3, ShadowDepth = 1.2, Direction = 270, Opacity = .45, Color = Colors.Black } : null
            };

            var tile = new Grid { Width = size, Height = size, Children = { body, shine, g } };
            if (!allowed) tile.Opacity = .55;
            return tile;
        }
    }
}

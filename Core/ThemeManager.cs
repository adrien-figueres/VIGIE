using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Media;

namespace Vigie.Core
{
    public enum SceneKind { Aurora, Waves, Synthwave, Rain, Warp, Magma, Hive, Blades, Contours, Plain }

    public sealed class ThemeDef
    {
        public string Id, Name, Tagline;
        public SceneKind Scene;
        public bool Light;

        /// <summary>Motif fixe des thèmes sans animation : uni, degrade, points, grille ou halo.</summary>
        public string Pattern = "uni";

        /// <summary>Les thèmes sans animation sont offerts à tous ; les scènes animées viennent avec Pro.</summary>
        public bool Free => Scene == SceneKind.Plain;
        public Color Bg, Accent, Accent2, Text, Dim;
        public Color Good = C("#34D399"), Warn = C("#FBBF24"), Bad = C("#FB5A6A");

        public static Color C(string hex) => (Color)ColorConverter.ConvertFromString(hex);
    }

    /// <summary>
    /// Palette vivante. Toute l'UI lit les pinceaux par DynamicResource (clés B.*) ;
    /// les dessins personnalisés lisent <see cref="Current"/> et s'abonnent à <see cref="Changed"/>.
    /// </summary>
    public static class ThemeManager
    {
        public const string FreeTheme = "sobre";

        public static readonly IReadOnlyList<ThemeDef> All = new[]
        {
            T("aurore",   "Aurore",    "Rideaux boréaux au-dessus du cercle polaire", SceneKind.Aurora,    "#060D14", "#3CF2B0", "#8A7BFF"),
            T("abysse",   "Abysse",    "Houle lente et plancton lumineux",            SceneKind.Waves,     "#03121F", "#2FD6FF", "#3D7BFF"),
            T("neon84",   "Néon 84",   "Soleil rétro et grille sans fin",             SceneKind.Synthwave, "#120624", "#FF3EA5", "#FFB23E"),
            T("phosphore","Phosphore", "Pluie de glyphes sur tube cathodique",        SceneKind.Rain,      "#020A05", "#39FF7A", "#A6FF4D"),
            T("nebuleuse","Nébuleuse", "Saut en hyperespace, vitesse liée au CPU",    SceneKind.Warp,      "#0A0716", "#B18CFF", "#FF7AD9"),
            T("magma",    "Magma",     "Roche en fusion sous la croûte",              SceneKind.Magma,     "#140604", "#FF7A2F", "#FFC83D"),
            T("ruche",    "Ruche",     "Alvéoles qui s'allument à chaque onde",       SceneKind.Hive,      "#0F0C05", "#FFC02E", "#FF8A1E"),
            T("anneau",   "Anneau",    "Lames de console et anneau de lumière",       SceneKind.Blades,    "#07140B", "#84D21F", "#DCEBD2"),
            T(FreeTheme,  "Sobre",     "Fond uni, sans animation",                    SceneKind.Plain,     "#14171C", "#8FA3BF", "#B7C3D4"),
            Fixed("ardoise", "Ardoise", "Dégradé bleu nuit, accent ciel",              "degrade", "#0C1522", "#5AA9FF", "#7DD3FC"),
            Fixed("sylve",   "Sylve",   "Grille de plan sur vert profond",             "grille",  "#0A1510", "#4ADE80", "#A3E635"),
            Fixed("encre",   "Encre",   "Halo violet sur noir d'encre",                "halo",    "#0B0A12", "#A78BFA", "#F472B6"),
            new ThemeDef
            {
                Id = "papier", Name = "Papier", Tagline = "Thème clair : trame de points sur papier crème",
                Scene = SceneKind.Plain, Pattern = "points", Light = true,
                Bg = ThemeDef.C("#F3EFE6"), Accent = ThemeDef.C("#C2410C"), Accent2 = ThemeDef.C("#B45309"),
                Text = ThemeDef.C("#1F1A14"), Dim = ThemeDef.C("#6B6255"),
                Good = ThemeDef.C("#15803D"), Warn = ThemeDef.C("#A16207"), Bad = ThemeDef.C("#C81E3A")
            },
            new ThemeDef
            {
                Id = "aube", Name = "Aube", Tagline = "Thème clair : courbes de niveau, pour les salles lumineuses",
                Scene = SceneKind.Contours, Light = true,
                Bg = ThemeDef.C("#EEF1F5"), Accent = ThemeDef.C("#2558E8"), Accent2 = ThemeDef.C("#0E9F8E"),
                Text = ThemeDef.C("#141A24"), Dim = ThemeDef.C("#5A6578"),
                Good = ThemeDef.C("#0E9F6E"), Warn = ThemeDef.C("#B7791F"), Bad = ThemeDef.C("#D92D4A")
            }
        };

        public static ThemeDef Current { get; private set; } = All[0];
        public static event Action Changed;

        private static ThemeDef T(string id, string name, string tag, SceneKind s, string bg, string a, string a2) => new ThemeDef
        {
            Id = id, Name = name, Tagline = tag, Scene = s,
            Bg = ThemeDef.C(bg), Accent = ThemeDef.C(a), Accent2 = ThemeDef.C(a2),
            Text = ThemeDef.C("#EEF3F8"), Dim = ThemeDef.C("#93A0B2")
        };

        private static ThemeDef Fixed(string id, string name, string tag, string pattern, string bg, string a, string a2)
        {
            var t = T(id, name, tag, SceneKind.Plain, bg, a, a2);
            t.Pattern = pattern;
            return t;
        }

        /// <summary>Thème permis sans offre : un thème inconnu ne l'est pas.</summary>
        public static bool IsFree(string id) => All.FirstOrDefault(x => x.Id == id)?.Free == true;

        public static Color Alpha(Color c, double a) => Color.FromArgb((byte)(Math.Max(0, Math.Min(1, a)) * 255), c.R, c.G, c.B);

        public static Color Mix(Color a, Color b, double t) => Color.FromRgb(
            (byte)(a.R + (b.R - a.R) * t), (byte)(a.G + (b.G - a.G) * t), (byte)(a.B + (b.B - a.B) * t));

        public static SolidColorBrush Brush(Color c, double alpha = 1)
        {
            var b = new SolidColorBrush(Alpha(c, alpha * (c.A / 255.0)));
            b.Freeze();
            return b;
        }

        public static void Apply(string id)
        {
            if (!IsFree(id) && !Licensing.Entitlements.Allows(Licensing.Feature.AllThemes)) id = FreeTheme;
            var t = All.FirstOrDefault(x => x.Id == id) ?? All[0];
            Current = t;
            var r = Application.Current.Resources;
            var contrast = t.Light ? Colors.Black : Colors.White;

            void Set(string key, Color c, double alpha = 1) => r[key] = Brush(c, alpha);

            Set("B.Bg", t.Bg);
            Set("B.Text", t.Text);
            Set("B.Dim", t.Dim);
            Set("B.Accent", t.Accent);
            Set("B.Accent2", t.Accent2);
            Set("B.AccentSoft", t.Accent, .16);
            Set("B.Good", t.Good);
            Set("B.Warn", t.Warn);
            Set("B.Bad", t.Bad);
            Set("B.GoodSoft", t.Good, .16);
            Set("B.WarnSoft", t.Warn, .16);
            Set("B.BadSoft", t.Bad, .16);
            // Verre : opaque à ~80 % pour garder le texte lisible sur un fond qui bouge.
            r["B.Panel"] = Brush(t.Light ? Colors.White : Mix(t.Bg, Colors.White, .045), t.Light ? .82 : .80);
            r["B.PanelHi"] = Brush(contrast, t.Light ? .05 : .07);
            r["B.Hover"] = Brush(contrast, t.Light ? .07 : .10);
            r["B.Stroke"] = Brush(contrast, t.Light ? .12 : .11);
            r["B.Input"] = Brush(contrast, t.Light ? .05 : .06);
            r["B.Overlay"] = Brush(t.Bg, .72);
            r["B.OnAccent"] = Brush(t.Light ? Colors.White : t.Bg);
            r["C.Accent"] = t.Accent;
            r["C.Accent2"] = t.Accent2;

            var grad = new LinearGradientBrush(t.Accent, t.Accent2, 0);
            grad.Freeze();
            r["B.Gradient"] = grad;

            Changed?.Invoke();
        }
    }
}

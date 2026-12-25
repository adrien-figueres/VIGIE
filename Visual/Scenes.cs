using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Vigie.Core;
using static Vigie.Core.ThemeManager;

namespace Vigie.Visual
{
    public static class Scenes
    {
        public static Scene Create(ThemeDef t)
        {
            switch (t.Scene)
            {
                case SceneKind.Aurora: return new PlasmaScene(t, new AuroraField(), new[] { 0, .35, .7, 1.0 }, 128, 72, 20);
                case SceneKind.Magma: return new PlasmaScene(t, new MagmaField(), new[] { 0, .45, .75, 1.0 }, 128, 72, 20);
                case SceneKind.Contours: return new PlasmaScene(t, new ContoursField(), null, 320, 180, 8);
                case SceneKind.Plain: return new PlainScene(t);
                case SceneKind.Waves: return new WavesScene(t);
                case SceneKind.Synthwave: return new SynthwaveScene(t);
                case SceneKind.Rain: return new RainScene(t);
                case SceneKind.Warp: return new WarpScene(t);
                case SceneKind.Blades: return new BladesScene(t);
                default: return new HiveScene(t);
            }
        }

        internal static SolidColorBrush Frozen(Color c, double a) => Brush(c, a);
    }

    /// <summary>
    /// Champ scalaire évalué sur une grille. Tout ce qui ne dépend que de la colonne ou de la ligne
    /// est précalculé une fois par image dans <see cref="Begin"/> : il ne reste presque rien à faire par pixel.
    /// </summary>
    internal abstract class PlasmaField
    {
        public abstract void Begin(int w, int h, double t, double e);
        public abstract double At(int x, int y);

        protected static void Ensure(ref double[] a, int n)
        {
            if (a == null || a.Length != n)
            {
                a = new double[n];
            }
        }
    }

    internal sealed class AuroraField : PlasmaField
    {
        // Trois rideaux : phase, vitesse, hauteur, poids.
        private static readonly double[] Phase = { 0, 2.4, 4.1 }, Speed = { .22, .17, .28 }, Height = { .42, .28, .56 }, Weight = { .95, .6, .35 };
        private readonly double[][] _base = new double[3][], _rays = new double[3][];
        private double _gain, _h;

        public override void Begin(int w, int h, double t, double e)
        {
            _h = h;
            _gain = .46 + e * .28;
            for (var k = 0; k < 3; k++)
            {
                Ensure(ref _base[k], w);
                Ensure(ref _rays[k], w);
                var ph = Phase[k];
                var sp = Speed[k];
                for (var x = 0; x < w; x++)
                {
                    var u = (double)x / w;
                    _base[k][x] = Height[k] + .10 * Math.Sin(u * 2.3 + t * sp + ph) + .06 * Math.Sin(u * 5.1 - t * sp * 1.4 + ph * 2);
                    _rays[k][x] = Weight[k] * (.74 + .26 * Math.Sin(u * 61 + 3.5 * Math.Sin(u * 7 + t * .4 + ph)));
                }
            }
        }

        public override double At(int x, int y)
        {
            var v = y / _h;
            double a = 0;
            for (var k = 0; k < 3; k++)
            {
                var d = v - _base[k][x];
                // Bord net en bas, longue traîne vers le haut : silhouette d'un rideau boréal.
                var q = d * d * (d > 0 ? 260 : 18);
                if (q < 12)
                {
                    a += Math.Exp(-q) * _rays[k][x];
                }
            }
            return Math.Min(1, a * _gain);
        }
    }

    internal sealed class MagmaField : PlasmaField
    {
        private double[] _colSin, _colX, _rowSin, _rowY, _rowGain;

        public override void Begin(int w, int h, double t, double e)
        {
            Ensure(ref _colSin, w);
            Ensure(ref _colX, w);
            Ensure(ref _rowSin, h);
            Ensure(ref _rowY, h);
            Ensure(ref _rowGain, h);
            for (var x = 0; x < w; x++)
            {
                var X = 4.0 * x / w;
                _colSin[x] = Math.Sin(X + t * .20);
                _colX[x] = X * 1.7 - t * .12;
            }
            for (var y = 0; y < h; y++)
            {
                var v = (double)y / h;
                var Y = v * 3;
                _rowSin[y] = Math.Sin(Y * 1.4 - t * .16);
                _rowY[y] = Y * 1.2 + t * .10;
                _rowGain[y] = (.38 + v * .62) * (.85 + e * .4);
            }
        }

        public override double At(int x, int y)
        {
            var w1 = _colSin[x] + _rowSin[y];
            var w2 = Math.Sin(_colX[x] + w1 * 1.3) * Math.Cos(_rowY[y] + w1 * .9);
            var veins = 1 - Math.Abs(w2);
            veins *= veins;
            veins *= veins;
            return Math.Min(1, veins * _rowGain[y]);
        }
    }

    /// <summary>Relief de sinus : sin(a ± b) se développe en produits séparables, aucun calcul trigonométrique par pixel.</summary>
    internal sealed class ContoursField : PlasmaField
    {
        private double[] _c1, _c2s, _c2c, _c3s, _c3c, _r1, _r2s, _r2c, _r3s, _r3c;

        public override void Begin(int w, int h, double t, double e)
        {
            var s = t * .05;
            Ensure(ref _c1, w);
            Ensure(ref _c2s, w);
            Ensure(ref _c2c, w);
            Ensure(ref _c3s, w);
            Ensure(ref _c3c, w);
            Ensure(ref _r1, h);
            Ensure(ref _r2s, h);
            Ensure(ref _r2c, h);
            Ensure(ref _r3s, h);
            Ensure(ref _r3c, h);
            for (var x = 0; x < w; x++)
            {
                var X = 3.4 * x / w;
                _c1[x] = Math.Sin(X + s);
                _c2s[x] = Math.Sin(X * 1.9 + s * 2);
                _c2c[x] = Math.Cos(X * 1.9 + s * 2);
                _c3s[x] = Math.Sin(X * .7 - s);
                _c3c[x] = Math.Cos(X * .7 - s);
            }
            for (var y = 0; y < h; y++)
            {
                var Y = 2.2 * y / h;
                _r1[y] = Math.Cos(Y - s);
                _r2s[y] = Math.Sin(Y * 1.3);
                _r2c[y] = Math.Cos(Y * 1.3);
                _r3s[y] = Math.Sin(Y * 3.1);
                _r3c[y] = Math.Cos(Y * 3.1);
            }
        }

        public override double At(int x, int y)
        {
            // sin(X+s)·cos(Y-s) + ½·sin(1,9X - 1,3Y + 2s) + ¼·sin(3,1Y + 0,7X - s)
            var h = _c1[x] * _r1[y]
                  + .5 * (_c2s[x] * _r2c[y] - _c2c[x] * _r2s[y])
                  + .25 * (_c3s[x] * _r3c[y] + _c3c[x] * _r3s[y]);
            return (h + 1.75) / 3.5;
        }
    }

    /// <summary>Champ scalaire calculé en basse résolution puis agrandi : donne une lumière douce pour très peu de calcul.</summary>
    internal sealed class PlasmaScene : Scene
    {
        private readonly WriteableBitmap _bmp;
        private readonly PlasmaField _field;
        private readonly int[] _lut = new int[256];
        private readonly int _w, _h;
        private readonly double _fps;

        public PlasmaScene(ThemeDef t, PlasmaField f, double[] stops, int w, int h, double fps)
        {
            _field = f;
            _w = w;
            _h = h;
            _fps = fps;
            _bmp = new WriteableBitmap(w, h, 96, 96, PixelFormats.Bgr32, null);

            for (var i = 0; i < 256; i++)
            {
                var v = i / 255.0;
                Color c;
                if (t.Light)
                {
                    // Courbes de niveau : un trait tous les 1/10, en cloche pour que l'agrandissement linéaire l'antialiase.
                    var line = Math.Max(0, 1 - Math.Abs((v * 10) % 1 - .5) / .16);
                    c = Mix(t.Bg, t.Accent, line * ((int)(v * 10) % 2 == 0 ? .30 : .16));
                }
                else if (v < stops[1])
                {
                    c = Mix(t.Bg, Mix(t.Bg, t.Accent2, .55), v / stops[1]);
                }
                else if (v < stops[2])
                {
                    c = Mix(Mix(t.Bg, t.Accent2, .55), t.Accent, (v - stops[1]) / (stops[2] - stops[1]));
                }
                else
                {
                    c = Mix(t.Accent, Colors.White, (v - stops[2]) / (1 - stops[2]) * .5);
                }
                _lut[i] = c.R << 16 | c.G << 8 | c.B;
            }
        }

        // Le champ évolue lentement : l'afficher plus souvent qu'on ne le calcule recomposerait la fenêtre pour une image identique.
        public override double MaxFps => _fps;

        public override void Draw(DrawingContext dc, in SceneInput i)
        {
            Compute(i);
            dc.DrawImage(_bmp, new Rect(0, 0, W, H));
        }

        private unsafe void Compute(in SceneInput i)
        {
            _field.Begin(_w, _h, i.Time, i.Energy);
            _bmp.Lock();
            var p = (int*)_bmp.BackBuffer;
            var stride = _bmp.BackBufferStride / 4;
            for (var y = 0; y < _h; y++)
            {
                var row = p + y * stride;
                for (var x = 0; x < _w; x++)
                {
                    var f = _field.At(x, y);
                    row[x] = _lut[f <= 0 ? 0 : f >= 1 ? 255 : (int)(f * 255)];
                }
            }
            _bmp.AddDirtyRect(new Int32Rect(0, 0, _w, _h));
            _bmp.Unlock();
        }
    }

    /// <summary>Houle en couches + plancton qui remonte, plus dense quand le réseau travaille.</summary>
    internal sealed class WavesScene : Scene
    {
        private readonly Brush[] _fills;
        private readonly Brush _bg, _mote;
        private readonly Mote[] _motes = new Mote[70];
        private readonly Random _r = new Random(7);
        private struct Mote { public double X, Y, S, R; }

        public WavesScene(ThemeDef t)
        {
            var g = new LinearGradientBrush(Mix(t.Bg, t.Accent2, .22), t.Bg, 90);
            g.Freeze();
            _bg = g;
            _mote = Brush(t.Accent, .55);
            _fills = new Brush[5];
            for (var i = 0; i < 5; i++)
            {
                _fills[i] = Brush(Mix(t.Accent2, t.Accent, i / 4.0), .05 + i * .022);
            }
            for (var i = 0; i < _motes.Length; i++)
            {
                _motes[i] = new Mote { X = _r.NextDouble(), Y = _r.NextDouble(), S = .01 + _r.NextDouble() * .03, R = .6 + _r.NextDouble() * 1.6 };
            }
        }

        public override void DrawStill(DrawingContext dc) => dc.DrawRectangle(_bg, null, new Rect(0, 0, W, H));

        public override void Draw(DrawingContext dc, in SceneInput i)
        {
            for (var l = 0; l < 5; l++)
            {
                var baseY = H * (.30 + l * .135);
                var amp = H * (.05 - l * .005);
                var g = new StreamGeometry();
                using (var c = g.Open())
                {
                    c.BeginFigure(new Point(0, H), true, true);
                    for (double x = 0; x <= W + 16; x += 16)
                    {
                        var u = x / W;
                        var y = baseY + amp * Math.Sin(u * (4 + l) + i.Time * (.35 + l * .07) + l * 1.7)
                                      + amp * .5 * Math.Sin(u * (9 + l * 2) - i.Time * .3 + l);
                        c.LineTo(new Point(x, y + (i.Mouse.X - .5) * l * 6), false, false);
                    }
                    c.LineTo(new Point(W, H), false, false);
                }
                g.Freeze();
                dc.DrawGeometry(_fills[l], null, g);
            }

            var boost = 1 + i.Pulse * 6;
            for (var m = 0; m < _motes.Length; m++)
            {
                ref var p = ref _motes[m];
                p.Y -= p.S * i.Dt * boost;
                if (p.Y < 0)
                {
                    p.Y = 1;
                    p.X = _r.NextDouble();
                }
                dc.DrawEllipse(_mote, null, new Point(p.X * W + Math.Sin(i.Time + m) * 10, p.Y * H), p.R, p.R);
            }
        }
    }

    /// <summary>Soleil strié, horizon et grille en perspective.</summary>
    internal sealed class SynthwaveScene : Scene
    {
        private readonly Brush _sky, _sun, _bg;
        private readonly Pen _grid, _gridFar;
        private readonly Brush _star;
        private readonly Point[] _stars = new Point[60];
        private readonly Brush _floor;
        private Geometry _sunShape;

        public SynthwaveScene(ThemeDef t)
        {
            var sky = new LinearGradientBrush(new GradientStopCollection
            {
                new GradientStop(t.Bg, 0), new GradientStop(Mix(t.Bg, t.Accent, .22), .9), new GradientStop(Mix(t.Bg, t.Accent, .38), 1)
            }, 90);
            sky.Freeze();
            _sky = sky;
            var sun = new LinearGradientBrush(t.Accent2, t.Accent, 90);
            sun.Freeze();
            _sun = sun;
            _bg = Brush(t.Bg);
            _floor = Brush(Mix(t.Bg, Colors.Black, .35));
            _grid = new Pen(Brush(t.Accent, .55), 1);
            _grid.Freeze();
            _gridFar = new Pen(Brush(t.Accent, .28), 1);
            _gridFar.Freeze();
            _star = Brush(Colors.White, .6);
            var r = new Random(3);
            for (var i = 0; i < _stars.Length; i++)
            {
                _stars[i] = new Point(r.NextDouble(), r.NextDouble() * .55);
            }
        }

        // L'exclusion booléenne coûte cher : calculée une fois par taille, autour de l'origine, puis seulement déplacée.
        protected override void OnResize()
        {
            var r = H * .23;
            var shape = Geometry.Combine(new EllipseGeometry(new Point(0, -r * .55), r, r), Stripes(0, 0, r), GeometryCombineMode.Exclude, null);
            shape.Freeze();
            _sunShape = shape;
        }

        public override void DrawStill(DrawingContext dc)
        {
            var hz = H * .62;
            dc.DrawRectangle(_sky, null, new Rect(0, 0, W, hz));
            foreach (var s in _stars)
            {
                dc.DrawRectangle(_star, null, new Rect(s.X * W, s.Y * H, 1.5, 1.5));
            }
            dc.DrawRectangle(_floor, null, new Rect(0, hz, W, H - hz));
        }

        public override void Draw(DrawingContext dc, in SceneInput i)
        {
            var hz = H * .62;
            var cx = W * (.5 + (i.Mouse.X - .5) * .02);
            if (_sunShape != null)
            {
                dc.PushTransform(new TranslateTransform(cx, hz));
                dc.DrawGeometry(_sun, null, _sunShape);
                dc.Pop();
            }

            for (var x = -14; x <= 14; x++)
            {
                var pen = Math.Abs(x) > 7 ? _gridFar : _grid;
                dc.DrawLine(pen, new Point(cx + x * W * .012, hz), new Point(cx + x * W * .14, H));
            }
            var scroll = (i.Time * .35) % 1;
            for (var l = 0; l < 12; l++)
            {
                var z = (l + scroll) / 12;
                var y = hz + (H - hz) * z * z;
                dc.DrawLine(z < .35 ? _gridFar : _grid, new Point(0, y), new Point(W, y));
            }
        }

        private static Geometry Stripes(double cx, double hz, double r)
        {
            var g = new GeometryGroup();
            for (var s = 0; s < 6; s++)
            {
                var top = hz - r * .55 + r * (.08 + s * .17);
                g.Children.Add(new RectangleGeometry(new Rect(cx - r - 2, top, r * 2 + 4, 2 + s * 1.6)));
            }
            g.Children.Add(new RectangleGeometry(new Rect(cx - r - 2, hz, r * 2 + 4, r)));
            return g;
        }
    }

    /// <summary>Pluie de glyphes. Une colonne = un GlyphRun coloré par un dégradé mobile, donc très peu de draw calls.</summary>
    internal sealed class RainScene : Scene
    {
        private const double Cell = 18;
        private const double GlyphSize = 15;
        private const string Chars = "0123456789ABCDEF<>/\\|=+*:;.#$%&";

        private readonly ThemeDef _t;
        private readonly Brush _bg;
        private readonly GlyphTypeface _gt;
        private readonly ushort[] _glyphs;
        private readonly double _adv;
        private readonly Random _r = new Random(11);
        private Column[] _cols = new Column[0];

        private sealed class Column
        {
            public double X, Head, Speed, Len;
            public ushort[] Ids;
            public GlyphRun Run;
            public LinearGradientBrush Fade;
            public TranslateTransform Shift;
            public int Ttl;
        }

        public RainScene(ThemeDef t)
        {
            _t = t;
            _bg = Brush(t.Bg);
            new Typeface("Consolas").TryGetGlyphTypeface(out _gt);
            if (_gt == null)
            {
                _glyphs = new ushort[0];
                return;
            }
            _glyphs = new ushort[Chars.Length];
            for (var i = 0; i < Chars.Length; i++)
            {
                _glyphs[i] = _gt.CharacterToGlyphMap[Chars[i]];
            }
            _adv = _gt.AdvanceWidths[_glyphs[0]] * GlyphSize;
        }

        protected override void OnResize()
        {
            if (_gt == null)
            {
                return;
            }
            var n = (int)(W / Cell) + 1;
            var rows = (int)(H / Cell) + 2;
            _cols = new Column[n];
            for (var i = 0; i < n; i++)
            {
                var c = new Column
                {
                    X = i * Cell,
                    Head = _r.NextDouble() * H * 1.6,
                    Speed = 60 + _r.NextDouble() * 130,
                    Len = H * (.25 + _r.NextDouble() * .4),
                    Ids = new ushort[rows]
                };
                for (var j = 0; j < rows; j++)
                {
                    c.Ids[j] = _glyphs[_r.Next(_glyphs.Length)];
                }
                // Traînée figée, de la queue à la tête : seule sa translation bouge, un seul changement par colonne et par image.
                var span = c.Len + H * .001;
                var stops = new GradientStopCollection
                {
                    new GradientStop(Alpha(_t.Accent, 0), 0),
                    new GradientStop(Alpha(_t.Accent, .55), (c.Len - H * .012) / span),
                    new GradientStop(Alpha(Colors.White, .85), c.Len / span),
                    new GradientStop(Alpha(_t.Accent, 0), 1)
                };
                stops.Freeze();
                c.Shift = new TranslateTransform();
                c.Fade = new LinearGradientBrush(stops, new Point(0, 0), new Point(0, span)) { MappingMode = BrushMappingMode.Absolute, Transform = c.Shift };
                Build(c);
                _cols[i] = c;
            }
        }

        private void Build(Column c)
        {
            var pts = new Point[c.Ids.Length];
            var adv = new double[c.Ids.Length];
            for (var i = 0; i < pts.Length; i++)
            {
                adv[i] = _adv;
            }
            // Colonne verticale : chaque glyphe annule son avance. L'axe Y des décalages de GlyphRun pointe vers le haut.
            for (var i = 0; i < pts.Length; i++)
            {
                pts[i] = new Point(-i * _adv, -i * Cell);
            }
            c.Run = new GlyphRun(_gt, 0, false, GlyphSize, 1, c.Ids, new Point(c.X, Cell), adv, pts, null, null, null, null, null);
            c.Ttl = 40 + _r.Next(120);
        }

        public override void DrawStill(DrawingContext dc) => dc.DrawRectangle(_bg, null, new Rect(0, 0, W, H));

        public override void Draw(DrawingContext dc, in SceneInput i)
        {
            var speed = 1 + i.Energy * 2.5;
            foreach (var c in _cols)
            {
                c.Head += c.Speed * speed * i.Dt;
                if (c.Head - c.Len > H)
                {
                    c.Head = -_r.NextDouble() * H * .5;
                    c.Speed = 60 + _r.NextDouble() * 130;
                }

                if (--c.Ttl <= 0)
                {
                    c.Ids[_r.Next(c.Ids.Length)] = _glyphs[_r.Next(_glyphs.Length)];
                    Build(c);
                }

                // Traînée entièrement hors champ : rien à dessiner.
                if (c.Head < 0)
                {
                    continue;
                }
                c.Shift.Y = c.Head - c.Len;
                dc.DrawGlyphRun(c.Fade, c.Run);
            }
        }
    }

    /// <summary>Champ d'étoiles en 3D. La longueur des traînées suit le CPU : plus la machine force, plus on va vite.</summary>
    internal sealed class WarpScene : Scene
    {
        private struct Star { public double X, Y, Z, Pz; }
        private readonly Star[] _s = new Star[420];
        private readonly Random _r = new Random(5);
        private readonly Pen[] _pens = new Pen[3];
        private readonly Brush _bg;
        private readonly Brush _haze1, _haze2;
        private readonly StreamGeometry[] _geos = new StreamGeometry[3];
        private readonly StreamGeometryContext[] _ctx = new StreamGeometryContext[3];

        public WarpScene(ThemeDef t)
        {
            var bg = new RadialGradientBrush(Mix(t.Bg, t.Accent, .12), t.Bg) { RadiusX = .8, RadiusY = .8 };
            bg.Freeze();
            _bg = bg;
            _haze1 = Haze(t.Accent, .20);
            _haze2 = Haze(t.Accent2, .16);
            var a = new[] { .35, .6, .95 };
            for (var i = 0; i < 3; i++)
            {
                // Bouts ronds seulement sur le trait épais : sur les fins ils ne se voient pas et alourdissent la tessellation.
                var cap = i == 2 ? PenLineCap.Round : PenLineCap.Flat;
                _pens[i] = new Pen(Brush(i == 2 ? Colors.White : Mix(Colors.White, t.Accent, .5), a[i]), .7 + i * .35) { StartLineCap = cap, EndLineCap = cap };
                _pens[i].Freeze();
            }
            for (var i = 0; i < _s.Length; i++)
            {
                Spawn(ref _s[i]);
                _s[i].Z = _r.NextDouble();
                _s[i].Pz = _s[i].Z;
            }
        }

        private static Brush Haze(Color c, double a)
        {
            var b = new RadialGradientBrush(Alpha(c, a), Alpha(c, 0));
            b.Freeze();
            return b;
        }

        private void Spawn(ref Star s)
        {
            s.X = (_r.NextDouble() - .5) * 2;
            s.Y = (_r.NextDouble() - .5) * 2;
            s.Z = 1;
            s.Pz = 1;
        }

        // Fond et brumes couvrent tout l'écran : figés dans la couche en cache, ils ne coûtent plus trois passes plein écran par image.
        public override void DrawStill(DrawingContext dc)
        {
            dc.DrawRectangle(_bg, null, new Rect(0, 0, W, H));
            var d1 = H * .95;
            dc.DrawEllipse(_haze1, null, new Point(W * .3, H * .35), d1, d1 * .7);
            dc.DrawEllipse(_haze2, null, new Point(W * .72, H * .68), d1 * .8, d1 * .6);
        }

        public override void Draw(DrawingContext dc, in SceneInput i)
        {
            var cx = W * (.5 + (i.Mouse.X - .5) * .08);
            var cy = H * (.5 + (i.Mouse.Y - .5) * .08);

            var speed = .05 + i.Energy * .55;
            var geos = _geos;
            var ctx = _ctx;
            for (var b = 0; b < 3; b++)
            {
                geos[b] = new StreamGeometry();
                ctx[b] = geos[b].Open();
            }
            var scale = Math.Max(W, H) * .55;

            for (var k = 0; k < _s.Length; k++)
            {
                ref var s = ref _s[k];
                s.Pz = s.Z + speed * .035 + .002;
                s.Z -= speed * i.Dt;
                if (s.Z <= .02)
                {
                    Spawn(ref s);
                    continue;
                }
                var x = cx + s.X / s.Z * scale;
                var y = cy + s.Y / s.Z * scale;
                if (x < -40 || x > W + 40 || y < -40 || y > H + 40)
                {
                    Spawn(ref s);
                    continue;
                }
                var px = cx + s.X / s.Pz * scale;
                var py = cy + s.Y / s.Pz * scale;
                var b = s.Z > .66 ? 0 : s.Z > .33 ? 1 : 2;
                ctx[b].BeginFigure(new Point(px, py), false, false);
                ctx[b].LineTo(new Point(x + .6, y + .6), true, false);
            }

            for (var b = 0; b < 3; b++)
            {
                ctx[b].Close();
                geos[b].Freeze();
                dc.DrawGeometry(null, _pens[b], geos[b]);
            }
        }
    }

    /// <summary>
    /// Tableau de bord de console Xbox 360 : lames en perspective, rubans de lumière et anneau à quatre quadrants.
    /// La rotation de l'anneau suit le CPU, les bulles le réseau.
    /// </summary>
    internal sealed class BladesScene : Scene
    {
        private const int BladeCount = 4, RibbonCount = 3;
        private const double QuadrantGap = .11;

        private readonly ThemeDef _t;
        private readonly Brush _bg, _haze, _orb;
        private readonly Brush[] _blades = new Brush[BladeCount];
        private readonly Pen _edge, _ribbon, _ribbonGlow;
        private readonly Geometry[] _quadrants = new Geometry[4];
        private readonly Orb[] _orbs = new Orb[26];
        private readonly Random _r = new Random(13);
        // Paliers d'opacité de l'anneau : un PushOpacity par quadrant ouvrirait une surface intermédiaire à chaque image.
        private const int RingSteps = 16;
        private readonly Pen[][] _ring = new Pen[RingSteps + 1][];
        private double _ringR;
        private struct Orb { public double X, Y, S, R; }

        public BladesScene(ThemeDef t)
        {
            _t = t;
            var bg = new RadialGradientBrush(Mix(t.Bg, t.Accent, .26), t.Bg)
            {
                Center = new Point(.5, .49), GradientOrigin = new Point(.5, .49), RadiusX = .8, RadiusY = 1
            };
            bg.Freeze();
            _bg = bg;
            var haze = new RadialGradientBrush(Alpha(t.Accent, .34), Alpha(t.Accent, 0));
            haze.Freeze();
            _haze = haze;
            var orb = new RadialGradientBrush(Alpha(Mix(t.Accent, Colors.White, .6), .30), Alpha(t.Accent, 0));
            orb.Freeze();
            _orb = orb;
            for (var b = 0; b < BladeCount; b++)
            {
                var g = new LinearGradientBrush(Alpha(Mix(t.Accent, Colors.White, .25), .26 - b * .04), Alpha(t.Accent, .02), 0);
                g.Freeze();
                _blades[b] = g;
            }
            _edge = new Pen(Brush(Mix(t.Accent, Colors.White, .5), .42), 1);
            _edge.Freeze();
            _ribbon = new Pen(Brush(Mix(t.Accent, Colors.White, .45), .50), 1.2) { LineJoin = PenLineJoin.Round };
            _ribbon.Freeze();
            _ribbonGlow = new Pen(Brush(t.Accent, .08), 8) { LineJoin = PenLineJoin.Round };
            _ribbonGlow.Freeze();
            for (var i = 0; i < _orbs.Length; i++)
            {
                _orbs[i] = new Orb { X = _r.NextDouble(), Y = _r.NextDouble(), S = .008 + _r.NextDouble() * .02, R = .012 + _r.NextDouble() * .05 };
            }
        }

        protected override void OnResize()
        {
            _ringR = H * .20;
            for (var k = 0; k <= RingSteps; k++)
            {
                var o = (double)k / RingSteps;
                _ring[k] = new[]
                {
                    RingPen(_t.Accent, .20 * o, _ringR * .30),
                    RingPen(_t.Accent, o, _ringR * .12),
                    RingPen(Colors.White, .75 * o, Math.Max(.6, _ringR * .025))
                };
            }
            for (var q = 0; q < 4; q++)
            {
                _quadrants[q] = Quadrant(q);
            }
        }

        private static Pen RingPen(Color c, double a, double w)
        {
            var p = new Pen(Brush(c, a), w);
            p.Freeze();
            return p;
        }

        public override void DrawStill(DrawingContext dc) => dc.DrawRectangle(_bg, null, new Rect(0, 0, W, H));

        private Geometry Quadrant(int q)
        {
            Point At(double a) => new Point(_ringR * Math.Cos(a), _ringR * Math.Sin(a));
            var from = Math.PI / 2 * q + QuadrantGap;
            var to = Math.PI / 2 * (q + 1) - QuadrantGap;
            var g = new StreamGeometry();
            using (var c = g.Open())
            {
                c.BeginFigure(At(from), false, false);
                c.ArcTo(At(to), new Size(_ringR, _ringR), 0, false, SweepDirection.Clockwise, true, false);
            }
            g.Freeze();
            return g;
        }

        public override void Draw(DrawingContext dc, in SceneInput i)
        {
            // Centré sur la jauge de santé du Pont : l'anneau passe entre elle et les modules.
            var cx = W * .49 + (i.Mouse.X - .5) * 6;
            var cy = H * .49 + (i.Mouse.Y - .5) * 4;
            var halo = _ringR * (2.1 + i.Pulse * .5 + .08 * Math.Sin(i.Time * .9));
            dc.DrawEllipse(_haze, null, new Point(cx, cy), halo, halo);

            // De l'arrière vers l'avant : la lame de gauche recouvre les suivantes.
            for (var b = BladeCount - 1; b >= 0; b--)
            {
                DrawBlade(dc, b, in i);
            }

            var step = Math.Max(8, W / 90);
            for (var r = 0; r < RibbonCount; r++)
            {
                var baseY = H * (.60 + r * .12);
                var amp = H * (.075 - r * .012);
                var g = new StreamGeometry();
                using (var c = g.Open())
                {
                    for (double x = 0; x <= W + step; x += step)
                    {
                        var u = x / W;
                        var y = baseY + amp * Math.Sin(u * (3 + r) + i.Time * (.30 + r * .06) + r * 2.1)
                                      + amp * .4 * Math.Sin(u * (7 + r * 2) - i.Time * .24 + r);
                        if (x == 0)
                        {
                            c.BeginFigure(new Point(x, y), false, false);
                        }
                        else
                        {
                            c.LineTo(new Point(x, y), true, true);
                        }
                    }
                }
                g.Freeze();
                dc.DrawGeometry(null, _ribbonGlow, g);
                dc.DrawGeometry(null, _ribbon, g);
            }

            dc.PushTransform(new TranslateTransform(cx, cy));
            for (var q = 0; q < 4; q++)
            {
                // Le quadrant allumé fait le tour, les autres restent en veilleuse.
                var wave = .5 + .5 * Math.Cos(i.Time * 1.6 - q * Math.PI / 2);
                var pens = _ring[(int)Math.Round((.24 + .76 * wave * wave * wave) * RingSteps)];
                foreach (var pen in pens)
                {
                    dc.DrawGeometry(null, pen, _quadrants[q]);
                }
            }
            dc.Pop();

            var boost = 1 + i.Pulse * 6;
            for (var o = 0; o < _orbs.Length; o++)
            {
                ref var p = ref _orbs[o];
                p.Y -= p.S * i.Dt * boost;
                if (p.Y < -.1)
                {
                    p.Y = 1.1;
                    p.X = _r.NextDouble();
                }
                var rad = p.R * H;
                dc.DrawEllipse(_orb, null, new Point(p.X * W + Math.Sin(i.Time * .4 + o) * 12, p.Y * H), rad, rad);
            }
        }

        private void DrawBlade(DrawingContext dc, int b, in SceneInput i)
        {
            var left = W * (.62 + b * .115) + W * .012 * Math.Sin(i.Time * .18 + b * 1.1) + (i.Mouse.X - .5) * (b + 1) * 8;
            var right = left + W * .24;
            var inset = H * (.05 + b * .045);
            var fall = H * .10;

            var g = new StreamGeometry();
            using (var c = g.Open())
            {
                c.BeginFigure(new Point(left, inset), true, true);
                c.LineTo(new Point(right, inset + fall), false, false);
                c.LineTo(new Point(right, H - inset - fall), false, false);
                c.LineTo(new Point(left, H - inset), false, false);
            }
            g.Freeze();
            dc.DrawGeometry(_blades[b], null, g);
            dc.DrawLine(_edge, new Point(left, inset), new Point(left, H - inset));
        }
    }

    /// <summary>Alvéoles : des ondes partent de points aléatoires et d'un clic de souris virtuel suivant le curseur.</summary>
    internal sealed class HiveScene : Scene
    {
        private const double R = 30;
        private readonly Brush _bg;
        private readonly Pen _line;
        private readonly Brush[] _fills = new Brush[4];
        private readonly Random _r = new Random(9);
        private Point[] _centers = new Point[0];
        private StreamGeometry _outline;
        private readonly List<Ripple> _ripples = new List<Ripple>();
        private double _next;
        private sealed class Ripple
        {
            public Point C;
            public double Age;
        }
        private readonly StreamGeometry[] _geos = new StreamGeometry[4];
        private readonly StreamGeometryContext[] _ctx = new StreamGeometryContext[4];

        public HiveScene(ThemeDef t)
        {
            _bg = Brush(t.Bg);
            _line = new Pen(Brush(t.Accent, .10), 1);
            _line.Freeze();
            for (var i = 0; i < 4; i++)
            {
                _fills[i] = Brush(Mix(t.Accent2, t.Accent, i / 3.0), .06 + i * .07);
            }
        }

        private static void Hex(StreamGeometryContext c, Point p, bool fill)
        {
            for (var i = 0; i < 6; i++)
            {
                var a = Math.PI / 3 * i + Math.PI / 6;
                var pt = new Point(p.X + (R - 1.5) * Math.Cos(a), p.Y + (R - 1.5) * Math.Sin(a));
                if (i == 0)
                {
                    c.BeginFigure(pt, fill, true);
                }
                else
                {
                    c.LineTo(pt, !fill, false);
                }
            }
        }

        protected override void OnResize()
        {
            var dx = Math.Sqrt(3) * R;
            var dy = 1.5 * R;
            var list = new List<Point>();
            for (var row = 0; row * dy < H + R * 2; row++)
            {
                for (var col = 0; col * dx < W + dx * 2; col++)
                {
                    list.Add(new Point(col * dx + (row % 2 == 0 ? 0 : dx / 2), row * dy));
                }
            }
            _centers = list.ToArray();
            _outline = new StreamGeometry();
            using (var c = _outline.Open())
            {
                foreach (var p in _centers)
                {
                    Hex(c, p, false);
                }
            }
            _outline.Freeze();
        }

        public override void DrawStill(DrawingContext dc)
        {
            dc.DrawRectangle(_bg, null, new Rect(0, 0, W, H));
            if (_outline != null)
            {
                dc.DrawGeometry(null, _line, _outline);
            }
        }

        public override void Draw(DrawingContext dc, in SceneInput i)
        {

            _next -= i.Dt * (1 + i.Energy * 3);
            if (_next <= 0)
            {
                _next = .9 + _r.NextDouble() * 1.4;
                _ripples.Add(new Ripple { C = new Point(_r.NextDouble() * W, _r.NextDouble() * H) });
            }
            for (var k = _ripples.Count - 1; k >= 0; k--)
            {
                _ripples[k].Age += i.Dt;
                if (_ripples[k].Age > 5)
                {
                    _ripples.RemoveAt(k);
                }
            }

            var geos = _geos;
            var ctx = _ctx;
            for (var b = 0; b < 4; b++)
            {
                geos[b] = new StreamGeometry();
                ctx[b] = geos[b].Open();
            }

            foreach (var p in _centers)
            {
                double v = 0;
                foreach (var q in _ripples)
                {
                    var dx = p.X - q.C.X;
                    var dy = p.Y - q.C.Y;
                    var dist = Math.Sqrt(dx * dx + dy * dy);
                    var ring = Math.Abs(dist - q.Age * 190);
                    if (ring < 80)
                    {
                        v = Math.Max(v, (1 - ring / 80) * (1 - q.Age / 5));
                    }
                }
                if (v > .08)
                {
                    Hex(ctx[Math.Min(3, (int)(v * 4))], p, true);
                }
            }
            for (var b = 0; b < 4; b++)
            {
                ctx[b].Close();
                geos[b].Freeze();
                dc.DrawGeometry(_fills[b], null, geos[b]);
            }
        }
    }
}

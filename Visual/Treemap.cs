using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Vigie.Core;

namespace Vigie.Visual
{
    /// <summary>
    /// Carte d'occupation squarifiée (Bruls, Huizing, van Wijk). Deux DrawingVisual se relaient pendant le zoom :
    /// on anime leurs transformations, jamais le contenu, si bien que le coût d'une image ne dépend pas du nombre de tuiles.
    /// </summary>
    public sealed class Treemap : FrameworkElement
    {
        private const int MaxTiles = 7000, MaxLabels = 420;
        private const double MinArea = 10, HeaderH = 16, ZoomMs = 340;

        private sealed class Tile
        {
            public DiskNode Node;
            public Rect R, Header;
            public Tile Parent;
            public bool Expanded;
            public int Depth;
        }

        private sealed class Layer
        {
            public DiskNode Node;
            public List<Tile> Tiles = new List<Tile>();
            public readonly DrawingVisual Visual = new DrawingVisual();
        }

        private readonly VisualCollection _kids;
        private readonly DrawingVisual _over = new DrawingVisual();
        private readonly DispatcherTimer _resize;
        private Layer _layer;
        private Tile _hover;
        private Point _mouse;
        private DiskNode _selected;

        private Layer _outer, _inner;
        private Rect _focus;
        private double _from, _to;
        private readonly Stopwatch _clock = new Stopwatch();
        private bool _animating;

        private FormattedText _tipTitle, _tipLine;
        private Tile _tipFor;

        /// <summary>Nœud affiché, après le zoom.</summary>
        public DiskNode View => _layer?.Node;
        public DiskNode Selected => _selected;

        public event Action<DiskNode> ViewChanged;
        public event Action<DiskNode> SelectionChanged;
        public event Action<DiskNode> ContextRequested;

        public Treemap()
        {
            _kids = new VisualCollection(this) { _over };
            ClipToBounds = true;
            Focusable = true;
            Cursor = Cursors.Arrow;
            _resize = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(140) };
            _resize.Tick += (s, e) =>
            {
                _resize.Stop();
                Rebuild();
            };
            ThemeManager.Changed += () =>
            {
                _palette = null;
                Rebuild();
            };
        }

        protected override int VisualChildrenCount => _kids.Count;
        protected override System.Windows.Media.Visual GetVisualChild(int index) => _kids[index];

        // Sans ce fond transparent, la souris ne toucherait que les DrawingVisual, sans routage cohérent.
        protected override void OnRender(DrawingContext dc) => dc.DrawRectangle(Brushes.Transparent, null, new Rect(RenderSize));

        protected override void OnRenderSizeChanged(SizeChangedInfo info)
        {
            base.OnRenderSizeChanged(info);
            if (_layer == null)
            {
                return;
            }
            _resize.Stop();
            _resize.Start();
        }

        private bool Motion => Vigie.Core.Settings.Motion > 0 && RenderCapability.Tier >> 16 >= 1 && IsVisible;

        // ---------- API ----------

        public void Clear()
        {
            EndAnimation();
            _layer = null;
            _hover = null;
            _selected = null;
            _tipFor = null;
            _kids.Clear();
            _kids.Add(_over);
            using (_over.RenderOpen()) { }
        }

        /// <summary>Affiche un nœud. Calcule tout de suite la direction du zoom d'après sa place par rapport à la vue courante.</summary>
        public void Show(DiskNode node, bool animate = true)
        {
            if (node == null)
            {
                return;
            }
            EndAnimation();
            var old = _layer;
            var fresh = Build(node);
            _hover = null;
            DrawOver();

            if (old == null || !animate || !Motion || old.Node == node)
            {
                Swap(fresh);
                ViewChanged?.Invoke(node);
                return;
            }

            Tile hit;
            if (IsAncestor(old.Node, node))
            {
                hit = FindFor(old, node);
                Start(old, fresh, hit?.R ?? Middle(), 0, 1, fresh);
            }
            else
            {
                hit = FindFor(fresh, old.Node);
                Start(fresh, old, hit?.R ?? Middle(), 1, 0, fresh);
            }
            ViewChanged?.Invoke(node);
        }

        public void Up()
        {
            if (_layer?.Node?.Parent != null)
            {
                Show(_layer.Node.Parent);
            }
        }

        public void Rebuild()
        {
            if (_layer == null || ActualWidth < 4 || ActualHeight < 4)
            {
                return;
            }
            EndAnimation();
            Swap(Build(_layer.Node));
            _hover = null;
            DrawOver();
        }

        public void Select(DiskNode n)
        {
            _selected = n;
            DrawOver();
            SelectionChanged?.Invoke(n);
        }

        // ---------- Couleurs ----------

        private sealed class Palette
        {
            public Color[] Base = new Color[DiskScanner.KindCount];
            public Brush[,] Fill = new Brush[DiskScanner.KindCount, 4];
            public Brush[] Frame = new Brush[6];
            public Brush[] Label = new Brush[DiskScanner.KindCount];
            public Brush[] LabelDim = new Brush[DiskScanner.KindCount];
            public Brush Sheen, HeaderText, HeaderDim, Dust;
            public Pen Hover, Select, ParentLine;
            public Brush TipBack;
            public Pen TipLine;
        }

        private static Palette _palette;

        private static Palette P => _palette ?? (_palette = MakePalette());

        public static Color KindColor(ContentKind k) => P.Base[(int)k];

        private static Palette MakePalette()
        {
            var t = ThemeManager.Current;
            var p = new Palette();
            RgbToHsl(t.Accent, out var h0, out _, out _);
            var sat = t.Light ? .56 : .58;
            var lum = t.Light ? .50 : .60;
            Color Rot(double deg) => HslToRgb((h0 + deg / 360 + 1) % 1, sat, lum);

            // Teintes tournées depuis l'accent : la carte reste dans le thème et les types restent distincts.
            p.Base[(int)ContentKind.Image] = Rot(0);
            p.Base[(int)ContentKind.Video] = Rot(62);
            p.Base[(int)ContentKind.Audio] = Rot(118);
            p.Base[(int)ContentKind.Archive] = Rot(172);
            p.Base[(int)ContentKind.Executable] = Rot(232);
            p.Base[(int)ContentKind.Document] = Rot(296);
            p.Base[(int)ContentKind.Folder] = ThemeManager.Mix(t.Dim, t.Accent, .22);
            p.Base[(int)ContentKind.System] = ThemeManager.Mix(t.Dim, t.Bg, .30);
            p.Base[(int)ContentKind.Other] = ThemeManager.Mix(t.Dim, t.Bg, .12);

            for (var k = 0; k < DiskScanner.KindCount; k++)
            {
                var c = p.Base[k];
                for (var s = 0; s < 4; s++)
                {
                    // Quatre paliers : les gros fichiers ressortent sans étiquette.
                    var depth = (3 - s) * (t.Light ? .07 : .12);
                    var top = ThemeManager.Mix(c, t.Bg, depth);
                    var bottom = ThemeManager.Mix(c, t.Light ? Colors.Black : t.Bg, depth + (t.Light ? .10 : .26));
                    var g = new LinearGradientBrush(top, bottom, new Point(0, 0), new Point(.35, 1));
                    g.Freeze();
                    p.Fill[k, s] = g;
                }
                var light = Luma(c) > .52;
                p.Label[k] = ThemeManager.Brush(light ? ThemeManager.Mix(t.Bg.R < 128 ? t.Bg : Colors.Black, Colors.Black, .4) : Colors.White);
                p.LabelDim[k] = ThemeManager.Brush(light ? ThemeManager.Mix(t.Bg.R < 128 ? t.Bg : Colors.Black, Colors.Black, .4) : Colors.White, .72);
            }
            for (var i = 0; i < p.Frame.Length; i++)
            {
                p.Frame[i] = ThemeManager.Brush(ThemeManager.Mix(t.Bg, p.Base[(int)ContentKind.Folder], (t.Light ? .16 : .13) + i * .055));
            }
            p.Sheen = ThemeManager.Brush(Colors.White, t.Light ? .22 : .10);
            p.HeaderText = ThemeManager.Brush(t.Text);
            p.HeaderDim = ThemeManager.Brush(t.Dim);
            p.Dust = ThemeManager.Brush(p.Base[(int)ContentKind.Other], .55);
            p.Hover = Pen(ThemeManager.Brush(t.Light ? Colors.Black : Colors.White), 1.6);
            p.Select = Pen(ThemeManager.Brush(t.Accent), 2);
            p.ParentLine = Pen(ThemeManager.Brush(t.Text, .42), 1);
            p.TipBack = ThemeManager.Brush(t.Bg, .96);
            p.TipLine = Pen(ThemeManager.Brush(t.Text, .16), 1);
            return p;
        }

        private static Pen Pen(Brush b, double w)
        {
            var p = new Pen(b, w);
            p.Freeze();
            return p;
        }

        private static double Luma(Color c) => (.2126 * c.R + .7152 * c.G + .0722 * c.B) / 255;

        private static void RgbToHsl(Color c, out double h, out double s, out double l)
        {
            double r = c.R / 255.0, g = c.G / 255.0, b = c.B / 255.0;
            double max = Math.Max(r, Math.Max(g, b)), min = Math.Min(r, Math.Min(g, b)), d = max - min;
            l = (max + min) / 2;
            s = d == 0 ? 0 : d / (1 - Math.Abs(2 * l - 1));
            if (d == 0)
            {
                h = 0;
            }
            else if (max == r)
            {
                h = (((g - b) / d) % 6 + 6) % 6 / 6;
            }
            else if (max == g)
            {
                h = ((b - r) / d + 2) / 6;
            }
            else
            {
                h = ((r - g) / d + 4) / 6;
            }
        }

        private static Color HslToRgb(double h, double s, double l)
        {
            var c = (1 - Math.Abs(2 * l - 1)) * s;
            var x = c * (1 - Math.Abs(h * 6 % 2 - 1));
            var m = l - c / 2;
            double r, g, b;
            switch ((int)(h * 6) % 6)
            {
                case 0:
                    r = c;
                    g = x;
                    b = 0;
                    break;
                case 1:
                    r = x;
                    g = c;
                    b = 0;
                    break;
                case 2:
                    r = 0;
                    g = c;
                    b = x;
                    break;
                case 3:
                    r = 0;
                    g = x;
                    b = c;
                    break;
                case 4:
                    r = x;
                    g = 0;
                    b = c;
                    break;
                default:
                    r = c;
                    g = 0;
                    b = x;
                    break;
            }
            return Color.FromRgb((byte)((r + m) * 255), (byte)((g + m) * 255), (byte)((b + m) * 255));
        }

        // ---------- Disposition ----------

        private struct Item
        {
            public DiskNode Node;
            public double Area;
        }

        private double _sx = 1, _sy = 1;

        private double SnapX(double v) => Math.Round(v * _sx) / _sx;
        private double SnapY(double v) => Math.Round(v * _sy) / _sy;

        private Layer Build(DiskNode node)
        {
            var dpi = VisualTreeHelper.GetDpi(this);
            _sx = dpi.DpiScaleX;
            _sy = dpi.DpiScaleY;
            var layer = new Layer { Node = node };
            var bounds = new Rect(0, 0, ActualWidth, ActualHeight);
            var tiles = layer.Tiles;

            // Largeur d'abord : le budget de tuiles va aux grands dossiers, pas à une branche profonde.
            var queue = new Queue<(DiskNode n, Rect r, Tile parent, int depth)>();
            queue.Enqueue((node, bounds, null, 0));
            while (queue.Count > 0)
            {
                var (n, r, parent, depth) = queue.Dequeue();
                if (n.Children == null || n.Children.Count == 0 || n.Size <= 0)
                {
                    continue;
                }
                foreach (var (child, rect) in Place(n, r))
                {
                    var t = new Tile { Node = child, R = rect, Parent = parent, Depth = depth };
                    tiles.Add(t);
                    if (!child.IsDir || child.Children == null || child.Children.Count == 0)
                    {
                        continue;
                    }
                    if (tiles.Count > MaxTiles || depth >= 7 || rect.Width < 42 || rect.Height < 34)
                    {
                        continue;
                    }
                    t.Expanded = true;
                    var head = rect.Width >= 56 ? HeaderH : 2;
                    t.Header = new Rect(rect.X, rect.Y, rect.Width, head);
                    queue.Enqueue((child, new Rect(rect.X + 2, rect.Y + head, Math.Max(0, rect.Width - 4), Math.Max(0, rect.Height - head - 2)), t, depth + 1));
                }
            }
            Paint(layer);
            return layer;
        }

        private List<(DiskNode, Rect)> Place(DiskNode n, Rect r)
        {
            var result = new List<(DiskNode, Rect)>();
            if (r.Width < 2 || r.Height < 2)
            {
                return result;
            }
            var scale = r.Width * r.Height / n.Size;
            var items = new List<Item>(n.Children.Count);
            long dust = 0, dustFiles = 0;
            foreach (var c in n.Children)
            {
                if (c.Size <= 0)
                {
                    continue;
                }
                var a = c.Size * scale;
                if (a < MinArea)
                {
                    dust += c.Size;
                    dustFiles += Math.Max(1, c.FileCount);
                }
                else
                {
                    items.Add(new Item { Node = c, Area = a });
                }
            }
            if (dust > 0)
            {
                items.Add(new Item
                {
                    Node = new DiskNode { Name = dustFiles.ToString("N0") + " éléments trop petits pour être tracés", Parent = n, IsRest = true, Size = dust, FileCount = dustFiles, Kind = ContentKind.Other },
                    Area = dust * scale
                });
            }

            Squarify(items, r, result);
            return result;
        }

        private void Squarify(List<Item> items, Rect r, List<(DiskNode, Rect)> output)
        {
            double x = r.X, y = r.Y, w = r.Width, h = r.Height;
            var i = 0;
            while (i < items.Count && w > .5 && h > .5)
            {
                var side = Math.Min(w, h);
                double sum = 0, min = double.MaxValue, max = 0, best = double.MaxValue;
                var j = i;
                for (; j < items.Count; j++)
                {
                    var a = items[j].Area;
                    var ns = sum + a;
                    var nmin = Math.Min(min, a);
                    var nmax = Math.Max(max, a);
                    var worst = Math.Max(side * side * nmax / (ns * ns), ns * ns / (side * side * nmin));
                    if (worst > best)
                    {
                        break;
                    }
                    best = worst;
                    sum = ns;
                    min = nmin;
                    max = nmax;
                }

                if (w >= h)
                {
                    var cw = Math.Min(sum / h, w);
                    var yy = y;
                    for (var k = i; k < j; k++)
                    {
                        var ch = items[k].Area / cw;
                        Emit(output, items[k].Node, x, yy, x + cw, yy + ch);
                        yy += ch;
                    }
                    x += cw;
                    w -= cw;
                }
                else
                {
                    var ch = Math.Min(sum / w, h);
                    var xx = x;
                    for (var k = i; k < j; k++)
                    {
                        var cw = items[k].Area / ch;
                        Emit(output, items[k].Node, xx, y, xx + cw, y + ch);
                        xx += cw;
                    }
                    y += ch;
                    h -= ch;
                }
                i = j;
            }
        }

        private void Emit(List<(DiskNode, Rect)> output, DiskNode n, double x0, double y0, double x1, double y1)
        {
            // Bords calés sur le pixel physique, avec une ligne de séparation d'un pixel.
            x0 = SnapX(x0);
            y0 = SnapY(y0);
            x1 = SnapX(x1) - 1 / _sx;
            y1 = SnapY(y1) - 1 / _sy;
            if (x1 <= x0 || y1 <= y0)
            {
                return;
            }
            output.Add((n, new Rect(x0, y0, x1 - x0, y1 - y0)));
        }

        // ---------- Dessin ----------

        private void Paint(Layer layer)
        {
            var p = P;
            var labels = 0;
            var total = (double)Math.Max(1, layer.Node.Size);
            var ppd = VisualTreeHelper.GetDpi(this).PixelsPerDip;
            var culture = CultureInfo.CurrentUICulture;
            using var dc = layer.Visual.RenderOpen();
            foreach (var t in layer.Tiles)
            {
                var r = t.R;
                if (t.Expanded)
                {
                    Round(dc, p.Frame[Math.Min(t.Depth, p.Frame.Length - 1)], r, 3);
                    if (t.Header.Height > 4 && labels < MaxLabels)
                    {
                        labels++;
                        var size = Fmt.Size(t.Node.Size);
                        var sz = Text(size, 10, UiFont, p.HeaderDim, ppd, culture, r.Width);
                        var showSize = r.Width > 150;
                        var room = r.Width - 10 - (showSize ? sz.Width + 8 : 0);
                        var name = Text(t.Node.Name, 10.5, UiFontBold, p.HeaderText, ppd, culture, room);
                        dc.DrawText(name, new Point(r.X + 5, r.Y + 1.5));
                        if (showSize)
                        {
                            dc.DrawText(sz, new Point(r.Right - 5 - sz.Width, r.Y + 2));
                        }
                    }
                    continue;
                }

                var kind = t.Node.IsDir ? (int)t.Node.Dominant : (int)t.Node.Kind;
                var isDust = t.Node.IsRest && t.Node.Kind == ContentKind.Other;
                var share = t.Node.Size / total;
                var shade = share > .08 ? 3 : share > .015 ? 2 : share > .002 ? 1 : 0;
                var brush = isDust ? p.Dust : p.Fill[kind, shade];
                if (r.Width >= 12 && r.Height >= 12)
                {
                    Round(dc, brush, r, 2.5);
                }
                else
                {
                    dc.DrawRectangle(brush, null, r);
                }

                if (r.Width >= 26 && r.Height >= 26)
                {
                    dc.DrawRectangle(p.Sheen, null, new Rect(r.X + 1, r.Y + 1, r.Width - 2, 1));
                }

                if (r.Width >= 44 && r.Height >= 15 && labels < MaxLabels)
                {
                    labels++;
                    var name = Text(t.Node.Name, r.Width > 140 && r.Height > 44 ? 12.5 : 11, UiFont, p.Label[kind], ppd, culture, r.Width - 8);
                    dc.DrawText(name, new Point(r.X + 4, r.Y + 2));
                    if (r.Height >= 32)
                    {
                        dc.DrawText(Text(Fmt.Size(t.Node.Size), 10.5, UiFont, p.LabelDim[kind], ppd, culture, r.Width - 8), new Point(r.X + 4, r.Y + 3 + name.Height));
                    }
                }
            }
        }

        private static void Round(DrawingContext dc, Brush b, Rect r, double radius) => dc.DrawRoundedRectangle(b, null, r, radius, radius);

        private static readonly Typeface UiFont = new Typeface(AppFonts.Ui, FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
        private static readonly Typeface UiFontBold = new Typeface(AppFonts.Ui, FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);

        private static FormattedText Text(string s, double size, Typeface face, Brush b, double ppd, CultureInfo c, double width)
        {
#pragma warning disable CS0618
            var f = new FormattedText(s ?? "", c, FlowDirection.LeftToRight, face, size, b, null, TextFormattingMode.Display, ppd)
#pragma warning restore CS0618
            {
                MaxLineCount = 1,
                Trimming = TextTrimming.CharacterEllipsis
            };
            if (width > 1)
            {
                f.MaxTextWidth = width;
            }
            return f;
        }

        // ---------- Survol ----------

        private Tile HitTile(Point pt)
        {
            if (_layer == null || _animating)
            {
                return null;
            }
            var list = _layer.Tiles;
            // Parcours à rebours : les tuiles profondes sont ajoutées après leurs dossiers.
            for (var i = list.Count - 1; i >= 0; i--)
            {
                var t = list[i];
                if (!t.R.Contains(pt))
                {
                    continue;
                }
                
                return t;
            }
            return null;
        }

        

        private void DrawOver()
        {
            using var dc = _over.RenderOpen();
            if (_layer == null)
            {
                return;
            }
            var p = P;
            if (_selected != null)
            {
                var sel = _layer.Tiles.FirstOrDefault(t => t.Node == _selected);
                if (sel != null)
                {
                    dc.DrawRectangle(null, p.Select, sel.R);
                }
            }
            if (_hover == null)
            {
                return;
            }
            for (var a = _hover.Parent; a != null; a = a.Parent)
            {
                dc.DrawRoundedRectangle(null, p.ParentLine, a.R, 3, 3);
            }
            dc.DrawRoundedRectangle(null, p.Hover, _hover.R, 2.5, 2.5);
            DrawTip(dc, p);
        }

        private void DrawTip(DrawingContext dc, Palette p)
        {
            var n = _hover.Node;
            var ppd = VisualTreeHelper.GetDpi(this).PixelsPerDip;
            var culture = CultureInfo.CurrentUICulture;
            if (_tipFor != _hover)
            {
                _tipFor = _hover;
                var view = Math.Max(1, _layer.Node.Size);
                var path = n.IsRest ? n.Name + "\n" + n.FullPath : n.FullPath;
                var line = Fmt.Size(n.Size) + "  ·  " + Pct((double)n.Size / view) + " de cette vue";
                if (n.Parent != null && n.Parent != _layer.Node)
                {
                    line += "  ·  " + Pct((double)n.Size / Math.Max(1, n.Parent.Size)) + " du dossier";
                }
                if (n.IsDir)
                {
                    line += "\n" + n.FileCount.ToString("N0") + " fichiers" + (n.Denied ? ", accès refusé à ce dossier" : "");
                }
                else if (!n.IsRest)
                {
                    line += "\n" + DiskScanner.KindLabel(n.Kind);
                }
#pragma warning disable CS0618
                _tipTitle = new FormattedText(path, culture, FlowDirection.LeftToRight, UiFontBold, 12, p.HeaderText, null, TextFormattingMode.Display, ppd) { MaxTextWidth = 380, MaxLineCount = 3, Trimming = TextTrimming.CharacterEllipsis };
                _tipLine = new FormattedText(line, culture, FlowDirection.LeftToRight, UiFont, 11.5, p.HeaderDim, null, TextFormattingMode.Display, ppd) { MaxTextWidth = 380 };
#pragma warning restore CS0618
            }
            var w = Math.Max(_tipTitle.Width, _tipLine.Width) + 22;
            var h = _tipTitle.Height + _tipLine.Height + 18;
            var x = _mouse.X + 16;
            var y = _mouse.Y + 18;
            if (x + w > ActualWidth - 4)
            {
                x = Math.Max(4, _mouse.X - w - 12);
            }
            if (y + h > ActualHeight - 4)
            {
                y = Math.Max(4, _mouse.Y - h - 12);
            }
            dc.DrawRoundedRectangle(p.TipBack, p.TipLine, new Rect(x, y, w, h), 8, 8);
            dc.DrawText(_tipTitle, new Point(x + 11, y + 7));
            dc.DrawText(_tipLine, new Point(x + 11, y + 10 + _tipTitle.Height));
        }

        private static string Pct(double v) => v >= .1 ? Fmt.Pct(v) : (v * 100).ToString(v >= .01 ? "0.0" : "0.00", CultureInfo.CurrentCulture) + " %";

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            _mouse = e.GetPosition(this);
            var t = HitTile(_mouse);
            if (t == null && _hover == null)
            {
                return;
            }
            _hover = t;
            Cursor = t != null && (t.Node.IsDir || t.Parent != null) ? Cursors.Hand : Cursors.Arrow;
            DrawOver();
        }

        protected override void OnMouseLeave(MouseEventArgs e)
        {
            base.OnMouseLeave(e);
            _hover = null;
            DrawOver();
        }

        protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
        {
            base.OnMouseLeftButtonUp(e);
            Focus();
            var t = HitTile(e.GetPosition(this));
            if (t == null)
            {
                return;
            }
            var n = t.Node;
            Select(n.IsRest ? n.Parent : n);
            if (n.IsDir && n.Children != null && n.Children.Count > 0)
            {
                Show(n);
            }
            else if (n.Parent != null && n.Parent != _layer.Node)
            {
                Show(n.Parent);
            }
        }

        protected override void OnMouseRightButtonUp(MouseButtonEventArgs e)
        {
            base.OnMouseRightButtonUp(e);
            var t = HitTile(e.GetPosition(this));
            if (t == null)
            {
                return;
            }
            var n = t.Node.IsRest ? t.Node.Parent : t.Node;
            Select(n);
            ContextRequested?.Invoke(n);
            e.Handled = true;
        }

        protected override void OnMouseDown(MouseButtonEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.ChangedButton == MouseButton.XButton1)
            {
                Up();
                e.Handled = true;
            }
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            if (e.Key == Key.Back || e.Key == Key.Escape)
            {
                Up();
                e.Handled = true;
            }
        }

        // ---------- Animation ----------

        private static bool IsAncestor(DiskNode a, DiskNode b)
        {
            for (var n = b; n != null; n = n.Parent)
            {
                if (n == a)
                {
                    return true;
                }
            }
            return false;
        }

        // La tuile qui représente le nœud dans ce calque, ou celle de son ancêtre le plus proche.
        private static Tile FindFor(Layer l, DiskNode target)
        {
            for (var n = target; n != null && n != l.Node; n = n.Parent)
            {
                foreach (var t in l.Tiles)
                {
                    if (t.Node == n)
                    {
                        return t;
                    }
                }
            }
            return null;
        }

        private Rect Middle() => new Rect(ActualWidth * .4, ActualHeight * .4, ActualWidth * .2, ActualHeight * .2);

        private void Swap(Layer l)
        {
            _layer = l;
            _kids.Clear();
            _kids.Add(l.Visual);
            _kids.Add(_over);
            l.Visual.Transform = null;
            l.Visual.Opacity = 1;
            l.Visual.CacheMode = null;
        }

        private Layer _pendingEnd;

        private void Start(Layer outer, Layer inner, Rect focus, double from, double to, Layer end)
        {
            _outer = outer;
            _inner = inner;
            _focus = focus;
            _from = from;
            _to = to;
            _pendingEnd = end;
            _kids.Clear();
            _kids.Add(outer.Visual);
            _kids.Add(inner.Visual);
            _kids.Add(_over);
            var scale = VisualTreeHelper.GetDpi(this).DpiScaleX;
            outer.Visual.CacheMode = new BitmapCache(scale);
            inner.Visual.CacheMode = new BitmapCache(scale);
            _layer = end;
            _animating = true;
            ApplyFrame(from);
            _clock.Restart();
            CompositionTarget.Rendering += OnFrame;
        }

        private void OnFrame(object s, EventArgs e)
        {
            var t = Math.Min(1, _clock.Elapsed.TotalMilliseconds / ZoomMs);
            var eased = 1 - Math.Pow(1 - t, 3);
            ApplyFrame(_from + (_to - _from) * eased);
            if (t >= 1)
            {
                EndAnimation();
            }
        }

        private void ApplyFrame(double t)
        {
            double W = ActualWidth, H = ActualHeight;
            // Fenêtre de vue : du calque entier jusqu'à la tuile ciblée.
            var vx = _focus.X * t;
            var vy = _focus.Y * t;
            var vw = W + (_focus.Width - W) * t;
            var vh = H + (_focus.Height - H) * t;
            double sx = W / vw, sy = H / vh;
            _outer.Visual.Transform = new MatrixTransform(sx, 0, 0, sy, -vx * sx, -vy * sy);

            var ix = (_focus.X - vx) * sx;
            var iy = (_focus.Y - vy) * sy;
            var iw = _focus.Width * sx;
            var ih = _focus.Height * sy;
            _inner.Visual.Transform = new MatrixTransform(iw / W, 0, 0, ih / H, ix, iy);

            _inner.Visual.Opacity = Math.Min(1, t * 1.6);
            _outer.Visual.Opacity = 1 - t * t * t;
        }

        private void EndAnimation()
        {
            if (!_animating)
            {
                return;
            }
            _animating = false;
            CompositionTarget.Rendering -= OnFrame;
            _clock.Stop();
            _outer.Visual.CacheMode = null;
            _inner.Visual.CacheMode = null;
            var end = _pendingEnd;
            _outer = _inner = _pendingEnd = null;
            Swap(end);
            DrawOver();
        }
    }
}

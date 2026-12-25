using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using Vigie.Core;

namespace Vigie.Visual
{
    public enum NodeShape { Vm, Net, Host }
    public enum EdgeState { Live, Idle, Adding, Removing, Host }

    public sealed class NetNode
    {
        public string Key, Title, Line, Line2, Glyph;
        public NodeShape Shape;
        public bool Up, Pending, Deleting, HasDocker;
        public string DockerLine;
        public List<string> Boxes = new List<string>();
        public Point At;

        public double Width => Shape == NodeShape.Net ? 216 : 200;
        public double Height => Shape == NodeShape.Net ? 62 : 62 + (HasDocker ? 26 + Boxes.Count * 16 : 0);
        public Rect Bounds => new Rect(At, new Size(Width, Height));
        public Point Port => new Point(At.X + Width / 2, Shape == NodeShape.Vm ? At.Y + Height : At.Y);
    }

    public sealed class NetEdge
    {
        public string Key, From, To, Label;
        public EdgeState State;
        public bool Containers;
    }

    /// <summary>
    /// Schéma du réseau. Les positions sont en coordonnées monde : le déplacement et le zoom ne touchent qu'une transformation,
    /// et la disposition enregistrée ne dépend ni de la taille de la fenêtre ni du zoom.
    /// </summary>
    public sealed class NetCanvas : FrameworkElement
    {
        private const double PortRadius = 8, PortHit = 14, EdgeHit = 8, Corner = 12;
        private const int EdgeSamples = 24;

        private List<NetNode> _nodes = new List<NetNode>();
        private List<NetEdge> _edges = new List<NetEdge>();
        private readonly Dictionary<string, Brush> _brushes = new Dictionary<string, Brush>();
        private double _zoom = 1;
        private Vector _pan = new Vector(20, 20);

        private string _selected, _hover;
        private NetNode _dragNode, _linkFrom;
        private Point _grab, _pointer;
        private bool _panning, _moved;

        public string Selected => _selected;

        public event Action<string> SelectionChanged;
        public event Action<string, Point> NodeMoved;
        public event Action<NetNode, NetNode> LinkDrawn;
        public event Action DeleteRequested;

        public NetCanvas()
        {
            ClipToBounds = true;
            Focusable = true;
            FocusVisualStyle = null;
            Loaded += (s, e) => ThemeManager.Changed += OnTheme;
            Unloaded += (s, e) => ThemeManager.Changed -= OnTheme;
        }

        private void OnTheme()
        {
            _brushes.Clear();
            InvalidateVisual();
        }

        public void Show(List<NetNode> nodes, List<NetEdge> edges)
        {
            // Le nœud tenu à la souris garde sa position : une relecture ne doit pas l'arracher au curseur.
            if (_dragNode != null)
            {
                var held = nodes.FirstOrDefault(n => n.Key == _dragNode.Key);
                if (held != null)
                {
                    held.At = _dragNode.At;
                    _dragNode = held;
                }
            }
            _nodes = nodes;
            _edges = edges;
            InvalidateVisual();
        }

        public void Select(string key)
        {
            if (_selected == key)
            {
                return;
            }
            _selected = key;
            InvalidateVisual();
            SelectionChanged?.Invoke(key);
        }

        /// <summary>Cadre tout le schéma dans la zone visible.</summary>
        public void Fit()
        {
            if (_nodes.Count == 0 || ActualWidth < 1)
            {
                return;
            }
            var box = _nodes.Select(n => n.Bounds).Aggregate(Rect.Union);
            box.Inflate(36, 36);
            _zoom = Math.Max(0.4, Math.Min(1.1, Math.Min(ActualWidth / box.Width, ActualHeight / box.Height)));
            _pan = new Vector((ActualWidth - box.Width * _zoom) / 2 - box.X * _zoom, (ActualHeight - box.Height * _zoom) / 2 - box.Y * _zoom);
            InvalidateVisual();
        }

        // ---------- Dessin ----------

        private Brush Res(string key)
        {
            if (!_brushes.TryGetValue(key, out var b))
            {
                _brushes[key] = b = TryFindResource(key) as Brush ?? Brushes.Gray;
            }
            return b;
        }

        private Brush Solid(string key)
        {
            var id = key + "#";
            if (_brushes.TryGetValue(id, out var b))
            {
                return b;
            }
            var c = (Res(key) as SolidColorBrush)?.Color ?? Colors.Gray;
            b = new SolidColorBrush(Color.FromArgb(255, c.R, c.G, c.B));
            b.Freeze();
            return _brushes[id] = b;
        }

        private double Dip => VisualTreeHelper.GetDpi(this).PixelsPerDip;

        private FormattedText Text(string s, double size, Brush brush, double max, FontWeight? weight = null, string family = null)
        {
            var face = new Typeface(family != null ? new FontFamily(family) : TextElementFont, FontStyles.Normal, weight ?? FontWeights.Normal, FontStretches.Normal);
            var t = new FormattedText(s ?? "", CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, face, size, brush, Dip)
            {
                MaxTextWidth = Math.Max(1, max),
                MaxLineCount = 1,
                Trimming = TextTrimming.CharacterEllipsis
            };
            return t;
        }

        private FontFamily TextElementFont => System.Windows.Documents.TextElement.GetFontFamily(this);

        protected override void OnRender(DrawingContext dc)
        {
            // Fond transparent mais peint : sans lui, le vide du schéma ne reçoit pas la souris.
            dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, ActualWidth, ActualHeight));
            DrawGrid(dc);
            dc.PushTransform(new TranslateTransform(_pan.X, _pan.Y));
            dc.PushTransform(new ScaleTransform(_zoom, _zoom));
            foreach (var e in _edges)
            {
                DrawEdge(dc, e);
            }
            if (_linkFrom != null)
            {
                DrawRubberBand(dc);
            }
            foreach (var n in _nodes)
            {
                DrawNode(dc, n);
            }
            dc.Pop();
            dc.Pop();
        }

        private void DrawGrid(DrawingContext dc)
        {
            var step = 28 * _zoom;
            if (step < 12)
            {
                return;
            }
            var dot = Res("B.Stroke");
            for (var x = _pan.X % step; x < ActualWidth; x += step)
            {
                for (var y = _pan.Y % step; y < ActualHeight; y += step)
                {
                    dc.DrawEllipse(dot, null, new Point(x, y), 1, 1);
                }
            }
        }

        private static Pen Dashed(Brush b, double width)
        {
            var p = new Pen(b, width) { DashStyle = new DashStyle(new double[] { 3, 3 }, 0), DashCap = PenLineCap.Round };
            return p;
        }

        // Chaque lien part du côté qui fait face à l'autre nœud : le schéma reste lisible où que l'utilisateur pose ses cartes.
        private static void Anchors(Rect a, Rect b, out Point from, out Point c1, out Point c2, out Point to)
        {
            var d = new Point(b.X + b.Width / 2, b.Y + b.Height / 2) - new Point(a.X + a.Width / 2, a.Y + a.Height / 2);
            if (Math.Abs(d.Y) >= Math.Abs(d.X) * 0.55)
            {
                var down = d.Y >= 0;
                from = new Point(a.X + a.Width / 2, down ? a.Bottom : a.Top);
                to = new Point(b.X + b.Width / 2, down ? b.Top : b.Bottom);
                var bend = Math.Max(30, Math.Abs(to.Y - from.Y) / 2) * (down ? 1 : -1);
                c1 = new Point(from.X, from.Y + bend);
                c2 = new Point(to.X, to.Y - bend);
            }
            else
            {
                var right = d.X >= 0;
                from = new Point(right ? a.Right : a.Left, a.Y + a.Height / 2);
                to = new Point(right ? b.Left : b.Right, b.Y + b.Height / 2);
                var bend = Math.Max(30, Math.Abs(to.X - from.X) / 2) * (right ? 1 : -1);
                c1 = new Point(from.X + bend, from.Y);
                c2 = new Point(to.X - bend, to.Y);
            }
        }

        private static Point OnCurve(Point p0, Point p1, Point p2, Point p3, double t)
        {
            var u = 1 - t;
            return new Point(
                u * u * u * p0.X + 3 * u * u * t * p1.X + 3 * u * t * t * p2.X + t * t * t * p3.X,
                u * u * u * p0.Y + 3 * u * u * t * p1.Y + 3 * u * t * t * p2.Y + t * t * t * p3.Y);
        }

        private void DrawEdge(DrawingContext dc, NetEdge e)
        {
            var a = _nodes.FirstOrDefault(n => n.Key == e.From);
            var b = _nodes.FirstOrDefault(n => n.Key == e.To);
            if (a == null || b == null)
            {
                return;
            }
            Anchors(a.Bounds, b.Bounds, out var p0, out var p1, out var p2, out var p3);

            var geo = new StreamGeometry();
            using (var g = geo.Open())
            {
                g.BeginFigure(p0, false, false);
                g.BezierTo(p1, p2, p3, true, false);
            }
            geo.Freeze();

            var picked = _selected == e.Key;
            var hot = _hover == e.Key;
            var width = picked ? 3 : hot ? 2.5 : 2;
            Pen pen;
            switch (e.State)
            {
                case EdgeState.Adding:
                    pen = Dashed(Solid("B.Accent"), width);
                    break;
                case EdgeState.Removing:
                    pen = Dashed(Solid("B.Bad"), width);
                    break;
                case EdgeState.Host:
                    pen = Dashed(Solid("B.Dim"), 1);
                    break;
                case EdgeState.Idle:
                    pen = new Pen(Solid("B.Dim"), width);
                    break;
                default:
                    pen = new Pen(Solid(e.Containers ? "B.Accent2" : "B.Accent"), width);
                    break;
            }
            if (picked)
            {
                dc.DrawGeometry(null, new Pen(Res("B.AccentSoft"), 9), geo);
            }
            dc.DrawGeometry(null, pen, geo);

            if (string.IsNullOrEmpty(e.Label))
            {
                return;
            }
            var mid = OnCurve(p0, p1, p2, p3, 0.5);
            var t = Text(e.Label, 10.5, Res("B.Text"), 150);
            var r = new Rect(mid.X - t.Width / 2 - 6, mid.Y - t.Height / 2 - 2, t.Width + 12, t.Height + 4);
            dc.DrawRoundedRectangle(Res("B.Bg"), new Pen(Res("B.Stroke"), 1), r, 8, 8);
            dc.DrawText(t, new Point(r.X + 6, r.Y + 2));
        }

        private void DrawRubberBand(DrawingContext dc)
        {
            var from = _linkFrom.Port;
            var to = World(_pointer);
            var target = NodeAt(to);
            var pen = Dashed(Solid(target != null && target != _linkFrom && (target.Shape != NodeShape.Host || _linkFrom.Shape == NodeShape.Net) ? "B.Accent" : "B.Dim"), 2);
            dc.DrawLine(pen, from, to);
            dc.DrawEllipse(Solid("B.Accent"), null, to, 4, 4);
        }

        private void DrawNode(DrawingContext dc, NetNode n)
        {
            var r = n.Bounds;
            var picked = _selected == n.Key;
            var hot = _hover == n.Key;
            var radius = n.Shape == NodeShape.Net ? r.Height / 2 : Corner;

            Pen stroke;
            if (picked)
            {
                stroke = new Pen(Solid("B.Accent"), 2);
            }
            else if (n.Deleting)
            {
                stroke = Dashed(Solid("B.Bad"), 1.5);
            }
            else if (n.Pending)
            {
                stroke = Dashed(Solid("B.Accent"), 1.5);
            }
            else
            {
                stroke = new Pen(hot ? Solid("B.Dim") : Res("B.Stroke"), 1);
            }

            dc.DrawRoundedRectangle(Res("B.Bg"), null, r, radius, radius);
            dc.DrawRoundedRectangle(hot ? Res("B.Hover") : Res("B.PanelHi"), stroke, r, radius, radius);

            var pad = n.Shape == NodeShape.Net ? 22 : 14;
            var color = n.Deleting ? "B.Bad" : n.Up ? "B.Good" : "B.Dim";
            dc.DrawText(Text(n.Glyph, 18, Solid(n.Shape == NodeShape.Net ? "B.Accent" : color), 24, null, "Segoe MDL2 Assets"), new Point(r.X + pad, r.Y + 21));

            var textX = r.X + pad + 30;
            var textW = r.Right - textX - 12;
            dc.DrawText(Text(n.Title, 13, Res("B.Text"), textW, FontWeights.SemiBold), new Point(textX, r.Y + 9));
            dc.DrawText(Text(n.Line, 11, Solid("B.Dim"), textW), new Point(textX, r.Y + 27));
            if (!string.IsNullOrEmpty(n.Line2))
            {
                dc.DrawText(Text(n.Line2, 10.5, Solid("B.Dim"), textW), new Point(textX, r.Y + 42));
            }

            if (n.HasDocker)
            {
                DrawDocker(dc, n, r);
            }
            if (n.Shape != NodeShape.Host)
            {
                DrawPort(dc, n);
            }
        }

        private void DrawDocker(DrawingContext dc, NetNode n, Rect r)
        {
            var top = r.Y + 62;
            dc.DrawLine(new Pen(Res("B.Stroke"), 1), new Point(r.X + 10, top), new Point(r.Right - 10, top));
            var brush = Solid("B.Accent2");

            // Trois caisses : pas de glyphe Docker dans Segoe MDL2.
            for (var i = 0; i < 3; i++)
            {
                dc.DrawRoundedRectangle(brush, null, new Rect(r.X + 14 + i * 6, top + 9, 5, 5), 1, 1);
            }
            dc.DrawRoundedRectangle(brush, null, new Rect(r.X + 20, top + 15 - 12, 5, 5), 1, 1);

            dc.DrawText(Text(n.DockerLine, 11, brush, r.Width - 48, FontWeights.SemiBold), new Point(r.X + 38, top + 5));
            for (var i = 0; i < n.Boxes.Count; i++)
            {
                dc.DrawText(Text(n.Boxes[i], 10.5, Solid("B.Dim"), r.Width - 28), new Point(r.X + 14, top + 24 + i * 16));
            }
        }

        private void DrawPort(DrawingContext dc, NetNode n)
        {
            var p = n.Port;
            var active = _linkFrom == n || _hover == n.Key;
            dc.DrawEllipse(Res("B.Bg"), new Pen(active ? Solid("B.Accent") : Solid("B.Dim"), 2), p, PortRadius - 2, PortRadius - 2);
            dc.DrawEllipse(active ? Solid("B.Accent") : Solid("B.Dim"), null, p, 2, 2);
        }

        // ---------- Souris ----------

        private Point World(Point screen) => new Point((screen.X - _pan.X) / _zoom, (screen.Y - _pan.Y) / _zoom);

        private NetNode NodeAt(Point world) => Enumerable.Reverse(_nodes).FirstOrDefault(n => n.Bounds.Contains(world));

        private NetNode PortAt(Point world) => Enumerable.Reverse(_nodes)
            .FirstOrDefault(n => n.Shape != NodeShape.Host && (n.Port - world).Length <= PortHit);

        private NetEdge EdgeAt(Point world)
        {
            foreach (var e in _edges.Where(x => x.State != EdgeState.Host))
            {
                var a = _nodes.FirstOrDefault(n => n.Key == e.From);
                var b = _nodes.FirstOrDefault(n => n.Key == e.To);
                if (a == null || b == null)
                {
                    continue;
                }
                Anchors(a.Bounds, b.Bounds, out var p0, out var p1, out var p2, out var p3);
                for (var i = 0; i <= EdgeSamples; i++)
                {
                    if ((OnCurve(p0, p1, p2, p3, i / (double)EdgeSamples) - world).Length <= EdgeHit)
                    {
                        return e;
                    }
                }
            }
            return null;
        }

        protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
        {
            Focus();
            Press(e.GetPosition(this));
            CaptureMouse();
            e.Handled = true;
        }

        protected override void OnMouseMove(MouseEventArgs e) => Drag(e.GetPosition(this));

        protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
        {
            Release(e.GetPosition(this));
            ReleaseMouseCapture();
        }

        // Séparés de la souris : le banc d'essai passe par le même code sur un bureau caché, où le curseur n'existe pas.
        internal void Press(Point at)
        {
            _pointer = at;
            var w = World(at);
            _moved = false;

            var port = PortAt(w);
            if (port != null)
            {
                _linkFrom = port;
            }
            else if (NodeAt(w) is NetNode n)
            {
                _dragNode = n;
                _grab = new Point(w.X - n.At.X, w.Y - n.At.Y);
                Select(n.Key);
            }
            else if (EdgeAt(w) is NetEdge edge)
            {
                Select(edge.Key);
            }
            else
            {
                _panning = true;
                _grab = _pointer;
            }
            InvalidateVisual();
        }

        internal void Drag(Point at)
        {
            var w = World(at);

            if (_dragNode != null)
            {
                _dragNode.At = new Point(w.X - _grab.X, w.Y - _grab.Y);
                _moved = true;
                InvalidateVisual();
            }
            else if (_linkFrom != null)
            {
                _pointer = at;
                InvalidateVisual();
            }
            else if (_panning)
            {
                _pan += at - _grab;
                _grab = at;
                _moved = true;
                InvalidateVisual();
            }
            else
            {
                var port = PortAt(w);
                var key = port?.Key ?? NodeAt(w)?.Key ?? EdgeAt(w)?.Key;
                if (key != _hover)
                {
                    _hover = key;
                    InvalidateVisual();
                }
                Cursor = port != null ? Cursors.Cross : key != null ? Cursors.Hand : Cursors.Arrow;
            }
        }

        internal void Release(Point at)
        {
            var w = World(at);
            if (_linkFrom != null)
            {
                var target = NodeAt(w);
                var from = _linkFrom;
                _linkFrom = null;
                // Par clé : une relecture pendant le tracé remplace les nœuds, le point de départ en serait un ancien exemplaire.
                // L'hôte n'a pas de point : il ne reçoit qu'un lien tiré depuis un réseau, pour l'ouvrir au réseau local.
                if (target != null && target.Key != from.Key && (target.Shape != NodeShape.Host || from.Shape == NodeShape.Net))
                {
                    LinkDrawn?.Invoke(from, target);
                }
            }
            else if (_dragNode != null && _moved)
            {
                NodeMoved?.Invoke(_dragNode.Key, _dragNode.At);
            }
            else if (_panning && !_moved)
            {
                Select(null);
            }

            _dragNode = null;
            _panning = false;
            InvalidateVisual();
        }

        protected override void OnMouseLeave(MouseEventArgs e)
        {
            _hover = null;
            InvalidateVisual();
        }

        protected override void OnMouseWheel(MouseWheelEventArgs e)
        {
            var at = e.GetPosition(this);
            var before = World(at);
            _zoom = Math.Max(0.4, Math.Min(1.6, _zoom * (e.Delta > 0 ? 1.1 : 1 / 1.1)));
            _pan = new Vector(at.X - before.X * _zoom, at.Y - before.Y * _zoom);
            e.Handled = true;
            InvalidateVisual();
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            if (e.Key != Key.Delete || _selected == null)
            {
                return;
            }
            DeleteRequested?.Invoke();
            e.Handled = true;
        }
    }
}

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using Vigie.Core;
using Vigie.Core.Virt;

namespace Vigie.Visual
{
    /// <summary>Réseau partagé entre plusieurs machines : réseau Hyper-V commun ou overlay de Swarm.</summary>
    public sealed class SharedLink
    {
        public string Name, Label;
        public bool Overlay;
        public List<string> Lanes = new List<string>();
    }

    /// <summary>
    /// Carte des conteneurs : une colonne par machine, ses réseaux Docker en bus verticaux, ses conteneurs groupés par projet Compose,
    /// et en bas les réseaux qui relient les machines entre elles. Disposition automatique, déplacement et zoom comme le schéma réseau.
    /// </summary>
    public sealed class DockerCanvas : FrameworkElement
    {
        private const double HeadH = 62, LegendRow = 18, CardW = 252, CardH = 44, CardGap = 8, BusStep = 20, ProjH = 22, LaneGap = 34;

        private sealed class Hit
        {
            public string Key;
            public Rect R;
        }

        private List<DEngine> _engines = new List<DEngine>();
        private List<SharedLink> _shared = new List<SharedLink>();
        private readonly List<Hit> _hits = new List<Hit>();
        private readonly Dictionary<string, Brush> _brushes = new Dictionary<string, Brush>();
        private readonly Dictionary<string, Rect> _lanes = new Dictionary<string, Rect>();
        private Rect _world;
        private double _zoom = 1;
        private Vector _pan = new Vector(16, 16);
        private string _selected, _hover;
        private Point _grab;
        private bool _panning, _moved, _fitPending;

        public string Selected => _selected;
        public event Action<string> SelectionChanged;

        public DockerCanvas()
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

        public void Show(List<DEngine> engines, List<SharedLink> shared)
        {
            _engines = engines;
            _shared = shared;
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

        /// <summary>La taille du dessin n'est connue qu'au rendu : le cadrage se fait à la fin du prochain.</summary>
        public void Fit()
        {
            _fitPending = true;
            InvalidateVisual();
        }

        private void DoFit()
        {
            if (_world.IsEmpty || _world.Width < 1 || ActualWidth < 1)
            {
                return;
            }
            var box = _world;
            box.Inflate(20, 20);
            _zoom = Math.Max(0.35, Math.Min(1.1, Math.Min(ActualWidth / box.Width, ActualHeight / box.Height)));
            _pan = new Vector((ActualWidth - box.Width * _zoom) / 2 - box.X * _zoom, Math.Max(10, (ActualHeight - box.Height * _zoom) / 2) - box.Y * _zoom);
            InvalidateVisual();
        }

        // ---------- Pinceaux et texte ----------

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

        private static readonly string[] BusColors = { "B.Accent", "B.Accent2", "B.Good", "B.Warn", "B.Bad" };

        private Brush Bus(int i) => Solid(BusColors[i % BusColors.Length]);

        private FormattedText Text(string s, double size, Brush brush, double max, FontWeight? weight = null, string family = null)
        {
            var face = new Typeface(family != null ? new FontFamily(family) : System.Windows.Documents.TextElement.GetFontFamily(this), FontStyles.Normal, weight ?? FontWeights.Normal, FontStretches.Normal);
            return new FormattedText(s ?? "", CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, face, size, brush, VisualTreeHelper.GetDpi(this).PixelsPerDip)
            {
                MaxTextWidth = Math.Max(1, max),
                MaxLineCount = 1,
                Trimming = TextTrimming.CharacterEllipsis
            };
        }

        // ---------- Dessin ----------

        /// <summary>Réseaux d'une machine à dessiner : ceux qui servent, plus ceux créés par l'utilisateur.</summary>
        public static List<DNetwork> Buses(DEngine e) => e.Nets.Where(n => !n.Builtin || e.Boxes.Any(b => b.Nets.Contains(n.Name))).ToList();

        private static string Short(string id) => id.Length > 12 ? id.Substring(0, 12) : id;

        protected override void OnRender(DrawingContext dc)
        {
            dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, ActualWidth, ActualHeight));
            _hits.Clear();
            _lanes.Clear();
            dc.PushTransform(new TranslateTransform(_pan.X, _pan.Y));
            dc.PushTransform(new ScaleTransform(_zoom, _zoom));

            double x = 0, bottom = 0;
            foreach (var e in _engines)
            {
                var r = DrawLane(dc, e, x);
                _lanes[e.Ref.Key] = r;
                x = r.Right + LaneGap;
                bottom = Math.Max(bottom, r.Bottom);
            }
            var world = _lanes.Values.Aggregate(Rect.Empty, (a, b) => Rect.Union(a, b));
            var y = bottom + 30;
            foreach (var link in _shared)
            {
                var lanes = link.Lanes.Where(_lanes.ContainsKey).Select(k => _lanes[k]).ToList();
                if (lanes.Count < 2)
                {
                    continue;
                }
                DrawShared(dc, link, lanes, y);
                world.Union(new Rect(lanes.Min(l => l.X), y - 14, 1, 30));
                y += 34;
            }
            _world = world;
            dc.Pop();
            dc.Pop();
            if (_fitPending && ActualWidth > 0 && !_world.IsEmpty)
            {
                _fitPending = false;
                DoFit();
            }
        }

        private Rect DrawLane(DrawingContext dc, DEngine e, double x)
        {
            var buses = Buses(e);
            var busArea = 18 + buses.Count * BusStep;
            var width = busArea + CardW + 22;
            var groups = e.SameAs != null ? new List<IGrouping<string, DContainer>>() : e.Boxes.OrderBy(b => b.Project == null).ThenBy(b => b.Project).ThenBy(b => b.Name).GroupBy(b => b.Project).ToList();
            var top = HeadH + 12 + buses.Count * LegendRow + 10;
            var height = top + groups.Sum(g => (g.Key != null ? ProjH : 0) + g.Count() * (CardH + CardGap)) + 12;
            if (!e.Read || e.SameAs != null || e.Boxes.Count == 0)
            {
                height = Math.Max(height, HeadH + 70);
            }

            var lane = new Rect(x, 0, width, height);
            dc.DrawRoundedRectangle(Res("B.Panel"), new Pen(Res("B.Stroke"), 1), lane, 14, 14);

            // En-tête de la machine.
            var head = new Rect(x, 0, width, HeadH);
            var key = "eng:" + e.Ref.Key;
            var picked = _selected == key;
            dc.DrawRoundedRectangle(_hover == key || picked ? Res("B.Hover") : Res("B.PanelHi"), picked ? new Pen(Solid("B.Accent"), 2) : null, head, 14, 14);
            var glyph = e.Ref.Kind == EngineKind.Host ? "" : e.Ref.Kind == EngineKind.Wsl ? "" : "";
            dc.DrawText(Text(glyph, 18, Solid(e.Read ? "B.Good" : "B.Dim"), 24, null, "Segoe MDL2 Assets"), new Point(x + 14, 20));
            dc.DrawText(Text(e.Ref.Name, 13.5, Res("B.Text"), width - 60, FontWeights.SemiBold), new Point(x + 44, 10));
            var line = e.SameAs != null ? "Même moteur que " + e.SameAs : e.Summary;
            dc.DrawText(Text(line, 11, Solid("B.Dim"), width - 60), new Point(x + 44, 28));
            if (e.Read && e.SameAs == null)
            {
                dc.DrawText(Text(e.Ref.KindText + (e.Cpus > 0 ? " · " + e.Cpus + " CPU" : "") + (e.MemTotal > 0 ? " · " + Fmt.Size(e.MemTotal) : "") + (e.Swarm ? " · Swarm" : ""), 10.5, Solid("B.Dim"), width - 60), new Point(x + 44, 43));
            }
            _hits.Add(new Hit { Key = key, R = head });

            if (!e.Read || e.SameAs != null)
            {
                // La panne est déjà en sous-titre de l'en-tête : le corps dit quoi faire, sans la répéter.
                var why = e.SameAs != null ? "Conteneurs affichés avec " + e.SameAs + "."
                    : e.Problem == null ? "Lecture en cours…"
                    : !e.Present ? "Installez Docker sur cette machine, puis actualisez."
                    : "Démarrez le moteur Docker, puis actualisez.";
                dc.DrawText(Text(why, 11.5, Solid("B.Dim"), width - 28), new Point(x + 14, HeadH + 18));
                return lane;
            }
            if (e.Boxes.Count == 0)
            {
                dc.DrawText(Text("Aucun conteneur.", 11.5, Solid("B.Dim"), width - 28), new Point(x + 14, top));
            }

            // Légende des réseaux : chaque bus part de sa ligne, aucun ne croise le texte d'un autre.
            var busX = new Dictionary<string, double>();
            for (var i = 0; i < buses.Count; i++)
            {
                var n = buses[i];
                var bx = x + 16 + i * BusStep;
                var by = HeadH + 12 + i * LegendRow + 7;
                busX[n.Name] = bx;
                var nk = "net:" + e.Ref.Key + ":" + n.Name;
                var label = n.Name + (n.Subnets.Count > 0 ? "  " + string.Join(", ", n.Subnets) : "") + (n.Internal ? "  · interne" : "") + (n.Driver != "bridge" ? "  · " + n.Driver : "");
                var t = Text(label, 10.5, _selected == nk ? Solid("B.Accent") : Res("B.Text"), width - (bx - x) - 22, _selected == nk ? FontWeights.SemiBold : FontWeights.Normal);
                dc.DrawText(t, new Point(bx + 9, by - 7));
                _hits.Add(new Hit { Key = nk, R = new Rect(bx - 6, by - 8, t.Width + 18, 16) });
                var last = TapBottom(e, groups, n.Name, top);
                if (last > by)
                {
                    dc.DrawLine(new Pen(Bus(i), _selected == nk ? 3 : 2), new Point(bx, by), new Point(bx, last));
                }
                dc.DrawEllipse(Bus(i), null, new Point(bx, by), 4, 4);
            }

            var y = top;
            foreach (var g in groups)
            {
                if (g.Key != null)
                {
                    var pk = "proj:" + e.Ref.Key + ":" + g.Key;
                    var running = g.Count(b => b.Running);
                    var t = Text("Projet " + g.Key + " · " + running + "/" + g.Count() + " en marche", 11, _selected == pk ? Solid("B.Accent") : Solid("B.Dim"), CardW, FontWeights.SemiBold);
                    dc.DrawText(t, new Point(x + busArea + 8, y + 3));
                    _hits.Add(new Hit { Key = pk, R = new Rect(x + busArea + 4, y, CardW, ProjH - 2) });
                    y += ProjH;
                }
                foreach (var b in g)
                {
                    DrawCard(dc, e, b, buses, busX, new Rect(x + busArea + 8, y, CardW, CardH));
                    y += CardH + CardGap;
                }
            }
            return lane;
        }

        private static double TapBottom(DEngine e, List<IGrouping<string, DContainer>> groups, string net, double top)
        {
            double y = top, last = 0;
            foreach (var g in groups)
            {
                if (g.Key != null)
                {
                    y += ProjH;
                }
                foreach (var b in g)
                {
                    if (b.Nets.Contains(net))
                    {
                        last = y + CardH / 2;
                    }
                    y += CardH + CardGap;
                }
            }
            return last;
        }

        private void DrawCard(DrawingContext dc, DEngine e, DContainer b, List<DNetwork> buses, Dictionary<string, double> busX, Rect r)
        {
            var mid = r.Y + r.Height / 2;
            for (var i = 0; i < buses.Count; i++)
            {
                if (!b.Nets.Contains(buses[i].Name))
                {
                    continue;
                }
                var bx = busX[buses[i].Name];
                dc.DrawLine(new Pen(Bus(i), 1.5), new Point(bx, mid), new Point(r.X, mid));
                dc.DrawEllipse(Bus(i), null, new Point(bx, mid), 3.5, 3.5);
            }

            var key = "box:" + e.Ref.Key + ":" + b.Id;
            var picked = _selected == key;
            dc.DrawRoundedRectangle(Res("B.Bg"), null, r, 9, 9);
            dc.DrawRoundedRectangle(_hover == key ? Res("B.Hover") : Res("B.PanelHi"), picked ? new Pen(Solid("B.Accent"), 2) : new Pen(Res("B.Stroke"), 1), r, 9, 9);
            var state = b.Running ? "B.Good" : b.Paused ? "B.Warn" : "B.Dim";
            // Logo de l'image quand on la reconnaît : l'état passe alors en pastille sur son coin.
            var logoKey = Logo.ForImage(b.Image);
            var logo = Logo.Get(logoKey);
            var textX = r.X + 24;
            if (logo != null)
            {
                var tile = new Rect(r.X + 8, r.Y + 7, 28, 28);
                Logo.Draw(dc, logo, tile, Logo.IsDark(logoKey));
                dc.DrawEllipse(Solid(state), new Pen(Res("B.PanelHi"), 2), new Point(tile.Right - 1, tile.Bottom - 1), 4.5, 4.5);
                textX = r.X + 44;
            }
            else
            {
                dc.DrawEllipse(Solid(state), null, new Point(r.X + 13, r.Y + 15), 4, 4);
            }

            var ports = PortChips(b.Ports).Take(2).ToList();
            var portsW = 0.0;
            foreach (var p in Enumerable.Reverse(ports))
            {
                var t = Text(p.Text, 10, Solid(p.Lan ? "B.Warn" : "B.Dim"), 90);
                var pr = new Rect(r.Right - 8 - portsW - t.Width - 10, r.Y + 7, t.Width + 10, 16);
                dc.DrawRoundedRectangle(Res(p.Lan ? "B.WarnSoft" : "B.Hover"), null, pr, 8, 8);
                dc.DrawText(t, new Point(pr.X + 5, pr.Y + 1.5));
                portsW += pr.Width + 4;
            }

            dc.DrawText(Text(b.Service ?? b.Name, 12, Res("B.Text"), r.Right - textX - 10 - portsW, FontWeights.SemiBold), new Point(textX, r.Y + 6));
            var detail = b.Image + (b.Running && b.Cpu >= 0 ? " · " + b.Cpu.ToString("0.#", CultureInfo.InvariantCulture) + " % · " + b.Mem : b.Running ? "" : " · " + (b.Paused ? "en pause" : "arrêté"));
            dc.DrawText(Text(detail, 10.5, Solid("B.Dim"), r.Right - textX - 8), new Point(textX, r.Y + 24));
            _hits.Add(new Hit { Key = key, R = r });
        }

        public sealed class PortChip
        {
            public string Text;
            public bool Lan;
        }

        /// <summary>Ports publiés, IPv4 seulement : « 0.0.0.0:8082->80/tcp » devient 8082→80, signalé ouvert au réseau.</summary>
        public static IEnumerable<PortChip> PortChips(string ports) => (ports ?? "").Split(',')
            .Select(p => p.Trim()).Where(p => p.Contains("->") && !p.StartsWith("[", StringComparison.Ordinal))
            .Select(p =>
            {
                var parts = p.Split(new[] { "->" }, StringSplitOptions.None);
                var host = parts[0];
                var colon = host.LastIndexOf(':');
                return new PortChip { Text = host.Substring(colon + 1) + "→" + parts[1].Replace("/tcp", ""), Lan = !host.StartsWith("127.", StringComparison.Ordinal) };
            })
            .GroupBy(c => c.Text).Select(g => g.First());

        private void DrawShared(DrawingContext dc, SharedLink link, List<Rect> lanes, double y)
        {
            var key = "link:" + link.Name;
            var color = Solid(link.Overlay ? "B.Accent2" : "B.Accent");
            var pen = new Pen(color, _selected == key ? 3 : 2);
            var left = lanes.Min(l => l.X + l.Width / 2);
            var right = lanes.Max(l => l.X + l.Width / 2);
            dc.DrawLine(pen, new Point(left, y), new Point(right, y));
            foreach (var l in lanes)
            {
                var cx = l.X + l.Width / 2;
                dc.DrawLine(new Pen(color, 1.5) { DashStyle = new DashStyle(new double[] { 3, 3 }, 0) }, new Point(cx, l.Bottom), new Point(cx, y));
                dc.DrawEllipse(color, null, new Point(cx, y), 4, 4);
            }
            var t = Text((link.Overlay ? "Overlay " : "") + link.Name + (link.Label != null ? "  " + link.Label : ""), 11, Res("B.Text"), 360, FontWeights.SemiBold);
            var tr = new Rect(left + 10, y - t.Height - 4, t.Width + 12, t.Height + 2);
            dc.DrawRoundedRectangle(Res("B.Bg"), null, tr, 6, 6);
            dc.DrawText(t, new Point(tr.X + 6, tr.Y + 1));
            _hits.Add(new Hit { Key = key, R = new Rect(left, y - 16, Math.Max(right - left, t.Width + 20), 22) });
        }

        // ---------- Souris ----------

        private Point World(Point screen) => new Point((screen.X - _pan.X) / _zoom, (screen.Y - _pan.Y) / _zoom);

        private string HitAt(Point world) => Enumerable.Reverse(_hits).FirstOrDefault(h => h.R.Contains(world))?.Key;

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
            Release();
            ReleaseMouseCapture();
        }

        // Séparés de la souris, comme pour NetCanvas : le banc d'essai les appelle sur un bureau caché.
        internal void Press(Point at)
        {
            _moved = false;
            var key = HitAt(World(at));
            if (key != null)
            {
                Select(key);
            }
            else
            {
                _panning = true;
                _grab = at;
            }
        }

        internal void Drag(Point at)
        {
            if (_panning)
            {
                _pan += at - _grab;
                _grab = at;
                _moved = true;
                InvalidateVisual();
                return;
            }
            var key = HitAt(World(at));
            if (key == _hover)
            {
                return;
            }
            _hover = key;
            Cursor = key != null ? Cursors.Hand : Cursors.Arrow;
            InvalidateVisual();
        }

        internal void Release()
        {
            if (_panning && !_moved)
            {
                Select(null);
            }
            _panning = false;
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
            _zoom = Math.Max(0.35, Math.Min(1.6, _zoom * (e.Delta > 0 ? 1.1 : 1 / 1.1)));
            _pan = new Vector(at.X - before.X * _zoom, at.Y - before.Y * _zoom);
            e.Handled = true;
            InvalidateVisual();
        }
    }
}

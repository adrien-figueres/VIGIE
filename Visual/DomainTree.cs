using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using Vigie.Core;
using Vigie.Core.Ad;

namespace Vigie.Visual
{
    public enum TreeKind { Server, Forest, Group, User, Pc }

    /// <summary>Une carte de l'arborescence : sa place, ce qu'elle montre, et son parent pour tracer le chemin jusqu'au sommet.</summary>
    public sealed class TreeItem
    {
        public TreeKind Kind;
        public Rect Box;
        public TreeItem Parent;
        public string Key;
        public AdObject Obj;
        public AdController Dc;
        public OrgGroup Group;
        public OrgPc Pc;
        public string Host;
        public bool Collapsed;
        public int Count;
        public List<string> Hosts;

        public string Title => Kind == TreeKind.Server ? Dc.Name : Kind == TreeKind.Group ? (Group?.Title ?? "Postes sans utilisateur") : Obj?.Name ?? "";
    }

    /// <summary>
    /// L'accueil du mode Serveur AD : le domaine en arbre, du haut vers le bas. Au sommet les contrôleurs, puis la forêt,
    /// puis une colonne par groupe avec ses utilisateurs et, sous chacun, ses postes avec leur adresse et une pastille
    /// de présence. Dessin à la main avec élagage : seules les cartes visibles sont tracées ; la pulsation des pastilles
    /// est confiée à des horloges d'animation, sans redessiner l'arbre à chaque image.
    /// </summary>
    public sealed class DomainTree : FrameworkElement
    {
        private const double ColW = 276, ColGap = 26, HeadH = 64, UserH = 50, PcH = 34, RowGap = 7;
        private const double ServerW = 256, ServerH = 78, ForestW = 380, ForestH = 90;
        private const string Mdl2 = "Segoe MDL2 Assets";

        private readonly List<TreeItem> _items = new List<TreeItem>();
        private readonly List<(TreeItem child, Point[] path)> _links = new List<(TreeItem, Point[])>();
        private readonly HashSet<string> _open = new HashSet<string>(), _shut = new HashSet<string>();
        private AdDomain _domain;
        private AdOrg _org;
        private Size _world;
        private double _scale = 1, _dpi = 1;
        private Vector _offset = new Vector(0, 16);
        private bool _fitted, _dragging, _moved;
        private Rect _edgeLeft = Rect.Empty, _edgeRight = Rect.Empty;
        private Point _dragFrom;
        private Vector _dragOffset;
        private TreeItem _hot, _picked;
        private string _filter = "";
        private AnimationClock _pulse;
        private SolidColorBrush _halo;

        /// <summary>Une carte cliquée (ou null : clic dans le vide).</summary>
        public event Action<TreeItem> Picked;

        public bool OnlineOnly { get; set; }

        public DomainTree()
        {
            ClipToBounds = true;
            Focusable = true;
            Loaded += (s, e) =>
            {
                _dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
                ThemeManager.Changed -= OnTheme;
                ThemeManager.Changed += OnTheme;
                StartPulse();
            };
            Unloaded += (s, e) =>
            {
                ThemeManager.Changed -= OnTheme;
                StopPulse();
            };
            IsVisibleChanged += (s, e) =>
            {
                if (IsVisible)
                {
                    StartPulse();
                }
                else
                {
                    StopPulse();
                }
            };
        }

        private void OnTheme()
        {
            StopPulse();
            StartPulse();
            InvalidateVisual();
        }

        // Pulsation des postes en ligne : un halo qui s'élargit et s'efface, pris en charge par le moteur de composition.
        private void StartPulse()
        {
            if (_pulse != null || Settings.Motion == 0 || !IsVisible)
            {
                return;
            }
            var t = TimeSpan.FromSeconds(1.8);
            _pulse = new DoubleAnimation(4.5, 12, t) { RepeatBehavior = RepeatBehavior.Forever, EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } }.CreateClock();
            _halo = new SolidColorBrush(ThemeManager.Current.Good);
            _halo.BeginAnimation(Brush.OpacityProperty, new DoubleAnimation(.55, 0, t) { RepeatBehavior = RepeatBehavior.Forever, EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
            InvalidateVisual();
        }

        private void StopPulse()
        {
            if (_pulse == null)
            {
                return;
            }
            _pulse.Controller?.Stop();
            _pulse = null;
            _halo?.BeginAnimation(Brush.OpacityProperty, null);
            _halo = null;
        }

        // ---------- Données et disposition ----------

        public void Show(AdDomain domain, AdOrg org)
        {
            var first = _domain == null || _domain.Dn != domain.Dn;
            _domain = domain;
            _org = org;
            var keep = _picked?.Key;
            Build();
            _picked = keep == null ? null : _items.FirstOrDefault(i => i.Key == keep);
            if (first)
            {
                _fitted = false;
            }
            InvalidateVisual();
        }

        public void SetFilter(string text)
        {
            _filter = (text ?? "").Trim();
            Build();
            // L'arbre filtré change de taille : la vue repart du sommet.
            _fitted = false;
            InvalidateVisual();
        }

        /// <summary>La présence a changé : la disposition aussi, si l'on ne montre que les postes en ligne.</summary>
        public void Refresh()
        {
            if (OnlineOnly)
            {
                Build();
            }
            InvalidateVisual();
        }

        public void ExpandAll(bool open)
        {
            if (_org == null)
            {
                return;
            }
            _open.Clear();
            _shut.Clear();
            foreach (var g in Columns())
            {
                (open ? _open : _shut).Add(g.Key);
            }
            Build();
            InvalidateVisual();
        }

        private bool Matches(params string[] texts) =>
            _filter.Length == 0 || texts.Any(t => t != null && t.IndexOf(_filter, StringComparison.CurrentCultureIgnoreCase) >= 0);

        private bool Matches(AdObject o)
        {
            var p = o.Kind == AdKind.Computer ? AdPresence.Get(AdOrg.HostOf(o)) : null;
            return Matches(o.Name, o.Sam, o.DisplayName, o.Mail, o.DnsHost, p?.Ip, p?.Session);
        }

        private bool PcShown(OrgPc pc) => !OnlineOnly || AdPresence.Get(pc.Host)?.State == Reach.Online;

        private IEnumerable<(string Key, OrgGroup Group)> Columns()
        {
            foreach (var g in _org.Groups)
            {
                yield return (g.Group?.Dn ?? "~domain-users", g);
            }
            if (_org.Orphans.Count > 0)
            {
                yield return ("~orphans", null);
            }
        }

        private void Build()
        {
            _items.Clear();
            _links.Clear();
            if (_domain == null || _org == null)
            {
                return;
            }

            // Colonnes d'abord : leur nombre fixe la largeur de l'arbre, et donc l'axe des cartes du sommet.
            var columns = new List<TreeItem>();
            var x = 0.0;
            var ownGroups = _org.Groups.Any(o => o.Group != null && !o.BuiltIn);
            foreach (var (key, g) in Columns())
            {
                var users = g == null ? new List<AdObject>() : g.Users.Where(u => Matches(u) || _org.Pcs(u).Any(p => Matches(p.Pc))).ToList();
                var orphans = g == null ? _org.Orphans.Where(p => Matches(p.Pc) && PcShown(p)).ToList() : null;
                if (_filter.Length > 0 && !Matches(g?.Title) && users.Count == 0 && (orphans == null || orphans.Count == 0))
                {
                    continue;
                }
                if (g != null && Matches(g.Title) && users.Count == 0 && _filter.Length > 0)
                {
                    users = g.Users.ToList();
                }

                var hosts = g == null ? _org.Orphans.Select(p => p.Host).ToList() : g.Users.SelectMany(u => _org.Pcs(u)).Select(p => p.Host).ToList();
                var head = new TreeItem
                {
                    Kind = TreeKind.Group, Key = key, Group = g, Obj = g?.Group, Count = g == null ? _org.Orphans.Count : g.Users.Count, Hosts = hosts,
                    Box = new Rect(x, 0, ColW, HeadH),
                    // Les groupes par défaut du domaine se replient d'office ; un filtre ouvre tout ce qui répond.
                    // Un domaine qui n'a encore que ses groupes par défaut les montre ouverts : sinon l'accueil paraît vide.
                    Collapsed = _filter.Length == 0 && (_shut.Contains(key) || ((g?.BuiltIn == true && ownGroups) || (g != null && g.Users.Count > 40)) && !_open.Contains(key))
                };
                columns.Add(head);
                _items.Add(head);

                if (!head.Collapsed)
                {
                    var y = HeadH + 14;
                    if (g != null)
                    {
                        foreach (var u in users)
                        {
                            var user = new TreeItem { Kind = TreeKind.User, Key = key + "|" + u.Dn, Obj = u, Parent = head, Box = new Rect(x + 24, y, ColW - 24, UserH) };
                            _items.Add(user);
                            _links.Add((user, new[] { new Point(x + 12, HeadH), new Point(x + 12, y + UserH / 2), new Point(x + 24, y + UserH / 2) }));
                            y += UserH + RowGap;
                            foreach (var pc in _org.Pcs(u).Where(PcShown))
                            {
                                var item = new TreeItem { Kind = TreeKind.Pc, Key = user.Key + "|" + pc.Pc.Dn, Obj = pc.Pc, Pc = pc, Host = pc.Host, Parent = user, Box = new Rect(x + 52, y, ColW - 52, PcH) };
                                _items.Add(item);
                                _links.Add((item, new[] { new Point(x + 40, user.Box.Bottom),new Point(x + 40, y + PcH / 2), new Point(x + 52, y + PcH / 2) }));
                                y += PcH + RowGap;
                            }
                        }
                    }
                    else
                    {
                        foreach (var pc in orphans)
                        {
                            var item = new TreeItem { Kind = TreeKind.Pc, Key = key + "|" + pc.Pc.Dn, Obj = pc.Pc, Pc = pc, Host = pc.Host, Parent = head, Box = new Rect(x + 24, y, ColW - 24, PcH) };
                            _items.Add(item);
                            _links.Add((item, new[] { new Point(x + 12, HeadH), new Point(x + 12, y + PcH / 2), new Point(x + 24, y + PcH / 2) }));
                            y += PcH + RowGap;
                        }
                    }
                }
                x += ColW + ColGap;
            }

            var width = Math.Max(x - ColGap, Math.Max(ForestW, _domain.Controllers.Count * (ServerW + ColGap) - ColGap));
            var mid = width / 2;

            // Sommet : les contrôleurs côte à côte, la forêt dessous, puis un bus horizontal qui distribue les colonnes.
            var servers = new List<TreeItem>();
            var sx = mid - (_domain.Controllers.Count * (ServerW + ColGap) - ColGap) / 2;
            foreach (var dc in _domain.Controllers)
            {
                var host = string.IsNullOrEmpty(dc.DnsName) ? dc.Name : dc.DnsName;
                servers.Add(new TreeItem { Kind = TreeKind.Server, Key = "dc|" + dc.Name, Dc = dc, Host = host, Hosts = new List<string> { host }, Box = new Rect(sx, 0, ServerW, ServerH) });
                sx += ServerW + ColGap;
            }
            var forest = new TreeItem { Kind = TreeKind.Forest, Key = "forest", Box = new Rect(mid - ForestW / 2, ServerH + 50, ForestW, ForestH), Hosts = _org.Computers.Select(AdOrg.HostOf).ToList() };
            var bus = forest.Box.Bottom + 38;
            var top = bus + 30;
            foreach (var s in servers)
            {
                _items.Add(s);
                var cx = s.Box.X + ServerW / 2;
                _links.Add((forest, new[] { new Point(cx, ServerH), new Point(cx, ServerH + 25), new Point(mid, ServerH + 25), new Point(mid, forest.Box.Top) }));
            }
            _items.Add(forest);

            // Les colonnes descendent sous le sommet : on décale tout ce qui a été posé à y = 0.
            foreach (var it in _items.Where(i => i.Kind == TreeKind.Group || i.Kind == TreeKind.User || i.Kind == TreeKind.Pc))
            {
                it.Box = new Rect(it.Box.X, it.Box.Y + top, it.Box.Width, it.Box.Height);
            }
            for (var i = 0; i < _links.Count; i++)
            {
                var (child, path) = _links[i];
                if (child.Kind == TreeKind.Forest)
                {
                    continue;
                }
                _links[i] = (child, path.Select(p => new Point(p.X, p.Y + top)).ToArray());
            }
            foreach (var c in columns)
            {
                c.Parent = forest;
                var cx = c.Box.X + ColW / 2;
                _links.Add((c, new[] { new Point(mid, forest.Box.Bottom), new Point(mid, bus), new Point(cx, bus), new Point(cx, c.Box.Top) }));
            }
            forest.Parent = servers.FirstOrDefault();

            var bottom = _items.Count == 0 ? 0 : _items.Max(i => i.Box.Bottom);
            _world = new Size(width, bottom + 40);
        }

        // ---------- Vue : déplacement et zoom ----------

        public void Fit()
        {
            if (_world.Width <= 0 || ActualWidth <= 0)
            {
                return;
            }
            // Lisible avant tout : sous 72 %, on garde la taille et l'arbre se parcourt en glissant, centré sur la forêt.
            _scale = Math.Max(.72, Math.Min(1, (ActualWidth - 40) / _world.Width));
            _offset = new Vector((ActualWidth - _world.Width * _scale) / 2, 18);
            _fitted = true;
            InvalidateVisual();
        }

        public void Zoom(double factor, Point? at = null)
        {
            var p = at ?? new Point(ActualWidth / 2, ActualHeight / 2);
            var next = Math.Max(.3, Math.Min(1.8, _scale * factor));
            var world = ToWorld(p);
            _scale = next;
            _offset = new Vector(p.X - world.X * _scale, p.Y - world.Y * _scale);
            Clamp();
            InvalidateVisual();
        }

        /// <summary>Amène une carte au centre de la vue et la choisit.</summary>
        public void Reveal(TreeItem item)
        {
            if (item == null)
            {
                return;
            }
            var c = new Point(item.Box.X + item.Box.Width / 2, item.Box.Y + item.Box.Height / 2);
            _offset = new Vector(ActualWidth / 2 - c.X * _scale, ActualHeight / 3 - c.Y * _scale);
            Clamp();
            _picked = item;
            InvalidateVisual();
        }

        /// <summary>Première carte qui répond au filtre, dans l'ordre de lecture : poste, utilisateur, groupe.</summary>
        public TreeItem FirstMatch()
        {
            if (_filter.Length == 0)
            {
                return null;
            }
            return _items.FirstOrDefault(i => i.Kind == TreeKind.Pc && Matches(i.Obj))
                ?? _items.FirstOrDefault(i => i.Kind == TreeKind.User && Matches(i.Obj))
                ?? _items.FirstOrDefault(i => i.Kind == TreeKind.Group && Matches(i.Title));
        }

        public TreeItem Find(string dn) => _items.FirstOrDefault(i => i.Obj != null && string.Equals(i.Obj.Dn, dn, StringComparison.OrdinalIgnoreCase));

        private Point ToWorld(Point screen) => new Point((screen.X - _offset.X) / _scale, (screen.Y - _offset.Y) / _scale);

        private void Clamp()
        {
            // L'arbre ne part jamais entièrement hors de la vue.
            var w = _world.Width * _scale;
            var h = _world.Height * _scale;
            _offset.X = Math.Max(Math.Min(_offset.X, ActualWidth - 80), 80 - w);
            _offset.Y = Math.Max(Math.Min(_offset.Y, ActualHeight - 80), 80 - h);
        }

        protected override void OnRenderSizeChanged(SizeChangedInfo info)
        {
            base.OnRenderSizeChanged(info);
            if (!_fitted)
            {
                Fit();
            }
        }

        // ---------- Dessin ----------

        private struct Ink
        {
            public Color Bg, Card, Stroke, Text, Dim, Accent, Accent2, Good, Bad, Warn, Line;
        }

        private static Ink Inks()
        {
            var t = ThemeManager.Current;
            return new Ink
            {
                Bg = t.Bg, Text = t.Text, Dim = t.Dim, Accent = t.Accent, Accent2 = t.Accent2, Good = t.Good, Bad = t.Bad, Warn = t.Warn,
                Card = t.Light ? Colors.White : ThemeManager.Mix(t.Bg, Colors.White, .06),
                Stroke = ThemeManager.Mix(t.Bg, t.Text, t.Light ? .14 : .13),
                Line = ThemeManager.Mix(t.Bg, t.Accent, t.Light ? .35 : .32)
            };
        }

        protected override void OnRender(DrawingContext dc)
        {
            dc.DrawRectangle(Brushes.Transparent, null, new Rect(RenderSize));
            if (_domain == null || ActualWidth < 50)
            {
                return;
            }
            if (!_fitted)
            {
                Fit();
            }
            var k = Inks();

            dc.PushTransform(new MatrixTransform(_scale, 0, 0, _scale, _offset.X, _offset.Y));
            var view = new Rect(ToWorld(new Point(0, 0)), ToWorld(new Point(ActualWidth, ActualHeight)));
            view.Inflate(40, 40);

            var lineage = new HashSet<TreeItem>();
            for (var i = _picked ?? _hot; i != null; i = i.Parent)
            {
                lineage.Add(i);
            }
            if (_hot != null)
            {
                for (var i = _hot; i != null; i = i.Parent)
                {
                    lineage.Add(i);
                }
            }

            var pen = new Pen(ThemeManager.Brush(k.Line), 1.4) { LineJoin = PenLineJoin.Round };
            var hotPen = new Pen(ThemeManager.Brush(k.Accent), 2.2) { LineJoin = PenLineJoin.Round };
            foreach (var (child, path) in _links.Where(l => !lineage.Contains(l.child)))
            {
                if (Bounds(path).IntersectsWith(view))
                {
                    Path(dc, pen, path);
                }
            }
            foreach (var (child, path) in _links.Where(l => lineage.Contains(l.child)))
            {
                Path(dc, hotPen, path);
            }

            foreach (var it in _items)
            {
                if (!it.Box.IntersectsWith(view))
                {
                    continue;
                }
                var dim = _filter.Length > 0 && !(it.Kind == TreeKind.Group ? Matches(it.Title) : it.Obj != null && Matches(it.Obj)) && it.Kind != TreeKind.Server && it.Kind != TreeKind.Forest;
                if (dim)
                {
                    dc.PushOpacity(.42);
                }
                switch (it.Kind)
                {
                    case TreeKind.Server:
                        DrawServer(dc, it, k);
                        break;
                    case TreeKind.Forest:
                        DrawForest(dc, it, k);
                        break;
                    case TreeKind.Group:
                        DrawGroup(dc, it, k);
                        break;
                    case TreeKind.User:
                        DrawUser(dc, it, k);
                        break;
                    case TreeKind.Pc:
                        DrawPc(dc, it, k);
                        break;
                }
                if (dim)
                {
                    dc.Pop();
                }
            }
            dc.Pop();
            Overflow(dc, k);
        }

        // Quand l'arbre déborde, une étiquette sur chaque bord dit combien de groupes restent cachés de ce côté.
        private void Overflow(DrawingContext dc, Ink k)
        {
            _edgeLeft = _edgeRight = Rect.Empty;
            var left = ToWorld(new Point(0, 0)).X;
            var right = ToWorld(new Point(ActualWidth, 0)).X;
            var heads = _items.Where(i => i.Kind == TreeKind.Group).ToList();
            var before = heads.Count(h => h.Box.Right - 40 < left);
            var after = heads.Count(h => h.Box.Left + 40 > right);
            if (before > 0)
            {
                Edge(dc, k, "‹ " + Groups(before), true);
            }
            if (after > 0)
            {
                Edge(dc, k, Groups(after) + " ›", false);
            }
        }

        private static string Groups(int n) => n + (n > 1 ? " groupes" : " groupe");

        private void Edge(DrawingContext dc, Ink k, string label, bool atLeft)
        {
            var f = MakeText(label, 11.5, k.Text, true, 200);
            var box = new Rect(0, 0, f.Width + 20, 26);
            box.X = atLeft ? 10 : ActualWidth - box.Width - 10;
            box.Y = Math.Max(10, ActualHeight - 84);
            if (atLeft)
            {
                _edgeLeft = box;
            }
            else
            {
                _edgeRight = box;
            }
            dc.DrawRoundedRectangle(ThemeManager.Brush(k.Card, .94), new Pen(ThemeManager.Brush(k.Accent, .55), 1), box, 13, 13);
            dc.DrawText(f, new Point(box.X + 10, box.Y + (26 - f.Height) / 2));
        }

        private void Card(DrawingContext dc, TreeItem it, Ink k, double radius, Color? tint = null)
        {
            var picked = it == _picked;
            var hot = it == _hot;
            if (picked)
            {
                dc.DrawRoundedRectangle(ThemeManager.Brush(k.Accent, .16), null, Inflate(it.Box, 4), radius + 4, radius + 4);
            }
            var fill = tint.HasValue ? ThemeManager.Brush(ThemeManager.Mix(k.Card, tint.Value, .10)) : ThemeManager.Brush(k.Card);
            var stroke = new Pen(ThemeManager.Brush(picked ? k.Accent : hot ? ThemeManager.Mix(k.Stroke, k.Accent, .6) : k.Stroke), picked ? 1.6 : 1);
            dc.DrawRoundedRectangle(fill, stroke, it.Box, radius, radius);
        }

        private void DrawServer(DrawingContext dc, TreeItem it, Ink k)
        {
            Card(dc, it, k, 14, k.Accent2);
            var b = it.Box;
            dc.DrawRoundedRectangle(ThemeManager.Brush(k.Accent2, .18), null, new Rect(b.X + 14, b.Y + 16, 44, 44), 12, 12);
            Glyph(dc, "", new Point(b.X + 36, b.Y + 38), 20, k.Accent2);
            var p = AdPresence.Get(it.Host);
            Text(dc, it.Dc.Name, b.X + 70, b.Y + 13, 14, k.Text, true, b.Width - 104);
            var roles = new List<string>();
            if (string.Equals(it.Dc.Name, _domain.PdcOwner, StringComparison.OrdinalIgnoreCase))
            {
                roles.Add("PDC");
            }
            if (it.Dc.GlobalCatalog)
            {
                roles.Add("GC");
            }
            if (it.Dc.ReadOnly)
            {
                roles.Add("RODC");
            }
            Text(dc, "Contrôleur de domaine" + (roles.Count > 0 ? " · " + string.Join(" ", roles) : ""), b.X + 70, b.Y + 33, 11, k.Dim, false, b.Width - 84);
            Text(dc, p?.Ip ?? FirstAddress(it.Dc.Addresses) ?? "", b.X + 70, b.Y + 51, 11.5, k.Accent2, false, b.Width - 84, mono: true);
            Pill(dc, new Point(b.Right - 20, b.Y + 20), p, k);
        }

        private void DrawForest(DrawingContext dc, TreeItem it, Ink k)
        {
            Card(dc, it, k, 16, k.Accent);
            var b = it.Box;
            var grad = new LinearGradientBrush(ThemeManager.Alpha(k.Accent, .9), ThemeManager.Alpha(k.Accent2, .9), 45);
            dc.DrawRoundedRectangle(grad, null, new Rect(b.X + 16, b.Y + 18, 54, 54), 15, 15);
            Glyph(dc, "", new Point(b.X + 43, b.Y + 45), 24, Colors.White);
            Text(dc, _domain.DnsName, b.X + 84, b.Y + 14, 16, k.Text, true, b.Width - 100);
            var forest = string.IsNullOrEmpty(_domain.Forest) || string.Equals(_domain.Forest, _domain.DnsName, StringComparison.OrdinalIgnoreCase)
                ? "Racine de la forêt" : "Forêt " + _domain.Forest;
            Text(dc, forest + (string.IsNullOrEmpty(_domain.NetBios) ? "" : " · " + _domain.NetBios) + " · niveau " + AdText.Level(_domain.DomainLevel), b.X + 84, b.Y + 37, 11, k.Dim, false, b.Width - 100);
            var online = AdPresence.OnlineCount(it.Hosts);
            Text(dc, _org.Users.Count + " utilisateurs   " + _org.Groups.Count(g => g.Group != null) + " groupes   " + online + "/" + it.Hosts.Count + " postes en ligne",
                b.X + 84, b.Y + 58, 11.5, k.Text, false, b.Width - 100);
        }

        private void DrawGroup(DrawingContext dc, TreeItem it, Ink k)
        {
            var orphans = it.Group == null;
            Card(dc, it, k, 13, orphans ? k.Warn : k.Accent);
            var b = it.Box;
            var tone = orphans ? k.Warn : it.Group.BuiltIn ? k.Dim : k.Accent;
            dc.DrawRoundedRectangle(ThemeManager.Brush(tone, .16), null, new Rect(b.X + 12, b.Y + 12, 40, 40), 11, 11);
            Glyph(dc, orphans ? "" : "", new Point(b.X + 32, b.Y + 32), 17, tone);
            Text(dc, it.Title, b.X + 62, b.Y + 12, 13, k.Text, true, b.Width - 100);
            var online = AdPresence.OnlineCount(it.Hosts);
            var sub = orphans ? it.Count + " poste(s) sans propriétaire" : it.Count + " membre(s)" + (it.Group.BuiltIn ? " · groupe par défaut" : "");
            Text(dc, sub, b.X + 62, b.Y + 31, 11, k.Dim, false, b.Width - 100);

            // Jauge des postes en ligne du groupe.
            var gauge = new Rect(b.X + 62, b.Y + 49, b.Width - 112, 4);
            dc.DrawRoundedRectangle(ThemeManager.Brush(k.Stroke), null, gauge, 2, 2);
            if (it.Hosts.Count > 0 && online > 0)
            {
                dc.DrawRoundedRectangle(ThemeManager.Brush(k.Good), null, new Rect(gauge.X, gauge.Y, gauge.Width * online / it.Hosts.Count, 4), 2, 2);
            }
            Text(dc, online + "/" + it.Hosts.Count, b.Right - 46, b.Y + 43, 10.5, k.Dim, false, 40, mono: true);
            Glyph(dc, it.Collapsed ? "" : "", new Point(b.Right - 22, b.Y + 22), 11, k.Dim);
        }

        private void DrawUser(DrawingContext dc, TreeItem it, Ink k)
        {
            var u = it.Obj;
            Card(dc, it, k, 12);
            var b = it.Box;
            var hue = Hue(u.Sam ?? u.Name, k);
            var c = new Point(b.X + 25, b.Y + b.Height / 2);
            dc.DrawEllipse(ThemeManager.Brush(hue, u.Disabled ? .25 : .9), null, c, 16, 16);
            Text(dc, Initials(u.DisplayName ?? u.Name), c.X - 16, c.Y - 8, 11.5, Colors.White, true, 32, center: true);
            var pcs = _org.Pcs(u);
            if (pcs.Any(p => AdPresence.Get(p.Host)?.State == Reach.Online))
            {
                dc.DrawEllipse(ThemeManager.Brush(k.Card), null, new Point(c.X + 12, c.Y + 12), 5.5, 5.5);
                dc.DrawEllipse(ThemeManager.Brush(k.Good), null, new Point(c.X + 12, c.Y + 12), 3.8, 3.8);
            }
            Text(dc, u.DisplayName ?? u.Name, b.X + 50, b.Y + 8, 12.5, u.Disabled ? k.Dim : k.Text, true, b.Width - 92);
            var state = u.Disabled ? "désactivé" : u.Locked ? "verrouillé" : null;
            Text(dc, (u.Sam ?? "") + (state != null ? " · " + state : "") + (pcs.Count > 0 ? " · " + pcs.Count + " poste(s)" : ""), b.X + 50, b.Y + 27, 11,
                u.Locked ? k.Warn : k.Dim, false, b.Width - 60);
            var others = u.MemberOf.Count - 1;
            if (others > 0)
            {
                Chip(dc, "+" + others, new Point(b.Right - 10, b.Y + 10), k);
            }
        }

        private void DrawPc(DrawingContext dc, TreeItem it, Ink k)
        {
            var p = AdPresence.Get(it.Host);
            var online = p?.State == Reach.Online;
            Card(dc, it, k, 10, online ? k.Good : (Color?)null);
            var b = it.Box;
            Pill(dc, new Point(b.X + 15, b.Y + b.Height / 2), p, k);
            Glyph(dc, "", new Point(b.X + 35, b.Y + b.Height / 2), 12, online ? k.Text : k.Dim);
            var right = p?.Ip ?? (p == null ? "…" : "—");
            var ip = MakeText(right, 11, online ? k.Accent : k.Dim, false, 120, mono: true);
            dc.DrawText(ip, new Point(b.Right - 10 - ip.Width, b.Y + 10));
            var session = it.Pc.Link == PcLink.Session || p?.Session != null;
            if (session)
            {
                Glyph(dc, "", new Point(b.Right - 20 - ip.Width, b.Y + b.Height / 2), 10, k.Good);
            }
            Text(dc, it.Obj.Name, b.X + 48, b.Y + 9, 12, online ? k.Text : k.Dim, true, b.Width - 48 - ip.Width - (session ? 34 : 18));
        }

        /// <summary>Pastille de présence : verte et pulsante en ligne, rouge éteinte hors ligne, grise tant qu'on ne sait pas.</summary>
        private void Pill(DrawingContext dc, Point c, Presence p, Ink k)
        {
            var state = p?.State ?? Reach.Unknown;
            var color = state == Reach.Online ? k.Good : state == Reach.Offline ? k.Bad : k.Dim;
            if (state == Reach.Online && _pulse != null)
            {
                dc.DrawEllipse(_halo, null, c, null, 4.5, _pulse, 4.5, _pulse);
            }
            dc.DrawEllipse(ThemeManager.Brush(color, state == Reach.Offline ? .75 : 1), new Pen(ThemeManager.Brush(k.Card), 1.5), c, 5, 5);
        }

        private void Chip(DrawingContext dc, string text, Point topRight, Ink k)
        {
            var f = MakeText(text, 10, k.Dim, true, 60);
            var r = new Rect(topRight.X - f.Width - 12, topRight.Y, f.Width + 12, 17);
            dc.DrawRoundedRectangle(ThemeManager.Brush(k.Stroke, .7), null, r, 8.5, 8.5);
            dc.DrawText(f, new Point(r.X + 6, r.Y + 1.5));
        }

        private static void Path(DrawingContext dc, Pen pen, Point[] pts)
        {
            // Coins arrondis aux changements de direction.
            const double r = 10;
            var g = new StreamGeometry();
            using (var ctx = g.Open())
            {
                ctx.BeginFigure(pts[0], false, false);
                for (var i = 1; i < pts.Length - 1; i++)
                {
                    var a = pts[i] - pts[i - 1];
                    var b = pts[i + 1] - pts[i];
                    var ra = Math.Min(r, Math.Min(a.Length, b.Length) / 2);
                    if (ra < 1 || a.Length < 1 || b.Length < 1)
                    {
                        ctx.LineTo(pts[i], true, true);
                        continue;
                    }
                    a.Normalize();
                    b.Normalize();
                    ctx.LineTo(pts[i] - a * ra, true, true);
                    ctx.QuadraticBezierTo(pts[i], pts[i] + b * ra, true, true);
                }
                ctx.LineTo(pts[pts.Length - 1], true, true);
            }
            g.Freeze();
            dc.DrawGeometry(null, pen, g);
        }

        private static Rect Bounds(Point[] pts)
        {
            var r = new Rect(pts[0], pts[0]);
            foreach (var p in pts)
            {
                r.Union(p);
            }
            r.Inflate(2, 2);
            return r;
        }

        private static Rect Inflate(Rect r, double by)
        {
            r.Inflate(by, by);
            return r;
        }

        private static Color Hue(string seed, Ink k)
        {
            var h = 0;
            foreach (var ch in seed ?? "")
            {
                h = h * 31 + char.ToLowerInvariant(ch);
            }
            var t = (h & 0xFF) / 255.0;
            return ThemeManager.Mix(ThemeManager.Mix(k.Accent, k.Accent2, t), Colors.Black, .12);
        }

        private static string Initials(string name)
        {
            var parts = (name ?? "?").Split(new[] { ' ', '.', '-', '_' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0)
            {
                return "?";
            }
            var s = parts.Length == 1 ? parts[0].Substring(0, Math.Min(2, parts[0].Length)) : "" + parts[0][0] + parts[parts.Length - 1][0];
            return s.ToUpperInvariant();
        }

        private static string FirstAddress(string addresses) =>
            string.IsNullOrEmpty(addresses) ? null : addresses.Split(new[] { ',', ' ', ';' }, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();

        private void Glyph(DrawingContext dc, string glyph, Point center, double size, Color color)
        {
            var f = new FormattedText(glyph, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, new Typeface(Mdl2), size, ThemeManager.Brush(color), _dpi);
            dc.DrawText(f, new Point(center.X - f.Width / 2, center.Y - f.Height / 2));
        }

        private void Text(DrawingContext dc, string s, double x, double y, double size, Color color, bool semi, double maxWidth, bool mono = false, bool center = false)
        {
            var f = MakeText(s, size, color, semi, maxWidth, mono);
            if (center)
            {
                f.TextAlignment = TextAlignment.Center;
            }
            dc.DrawText(f, new Point(x, y));
        }

        private FormattedText MakeText(string s, double size, Color color, bool semi, double maxWidth, bool mono = false)
        {
            var family = mono ? new FontFamily("Cascadia Mono, Consolas") : AppFonts.Ui;
            var tf = new Typeface(family, FontStyles.Normal, semi ? FontWeights.SemiBold : FontWeights.Normal, FontStretches.Normal);
            return new FormattedText(s ?? "", CultureInfo.CurrentCulture, FlowDirection.LeftToRight, tf, size, ThemeManager.Brush(color), _dpi)
            {
                MaxTextWidth = Math.Max(1, maxWidth), MaxLineCount = 1, Trimming = TextTrimming.CharacterEllipsis
            };
        }

        // ---------- Souris ----------

        private TreeItem HitTest(Point screen)
        {
            var w = ToWorld(screen);
            for (var i = _items.Count - 1; i >= 0; i--)
            {
                if (_items[i].Box.Contains(w))
                {
                    return _items[i];
                }
            }
            return null;
        }

        protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
        {
            base.OnMouseLeftButtonDown(e);
            Focus();
            // Les étiquettes de bord font défiler l'arbre de deux colonnes vers les groupes cachés.
            var at = e.GetPosition(this);
            var step = 2 * (ColW + ColGap) * _scale;
            if (_edgeLeft.Contains(at) || _edgeRight.Contains(at))
            {
                _offset = new Vector(_offset.X + (_edgeLeft.Contains(at) ? step : -step), _offset.Y);
                InvalidateVisual();
                e.Handled = true;
                return;
            }
            _dragging = true;
            _moved = false;
            _dragFrom = e.GetPosition(this);
            _dragOffset = _offset;
            CaptureMouse();
            if (e.ClickCount == 2 && HitTest(_dragFrom) is TreeItem g && g.Kind == TreeKind.Group && !OnChevron(g, _dragFrom))
            {
                Toggle(g);
            }
        }

        private bool OnChevron(TreeItem group, Point screen)
        {
            var w = ToWorld(screen);
            return w.X > group.Box.Right - 40 && w.Y < group.Box.Top + 40;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            var p = e.GetPosition(this);
            if (_dragging)
            {
                var d = p - _dragFrom;
                if (!_moved && d.Length < 4)
                {
                    return;
                }
                _moved = true;
                _offset = _dragOffset + d;
                Clamp();
                Cursor = Cursors.SizeAll;
                InvalidateVisual();
                return;
            }
            var hit = HitTest(p);
            Cursor = hit != null ? Cursors.Hand : null;
            ToolTip = hit == null ? null : Tip(hit);
            if (hit == _hot)
            {
                return;
            }
            _hot = hit;
            InvalidateVisual();
        }

        protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
        {
            base.OnMouseLeftButtonUp(e);
            if (!_dragging)
            {
                return;
            }
            _dragging = false;
            ReleaseMouseCapture();
            Cursor = null;
            if (_moved)
            {
                return;
            }
            var hit = HitTest(e.GetPosition(this));
            // Le chevron d'un groupe le replie ou le déplie.
            if (hit?.Kind == TreeKind.Group && OnChevron(hit, e.GetPosition(this)))
            {
                Toggle(hit);
                return;
            }
            _picked = hit;
            InvalidateVisual();
            Picked?.Invoke(hit);
        }

        protected override void OnMouseLeave(MouseEventArgs e)
        {
            base.OnMouseLeave(e);
            if (_hot == null)
            {
                return;
            }
            _hot = null;
            InvalidateVisual();
        }

        protected override void OnMouseWheel(MouseWheelEventArgs e)
        {
            base.OnMouseWheel(e);
            if (Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
            {
                Zoom(e.Delta > 0 ? 1.12 : 1 / 1.12, e.GetPosition(this));
            }
            else
            {
                if (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift))
                {
                    _offset.X += e.Delta * .8;
                }
                else
                {
                    _offset.Y += e.Delta * .8;
                }
                Clamp();
                InvalidateVisual();
            }
            e.Handled = true;
        }

        public void Toggle(TreeItem group)
        {
            if (group.Collapsed)
            {
                _shut.Remove(group.Key);
                _open.Add(group.Key);
            }
            else
            {
                _open.Remove(group.Key);
                _shut.Add(group.Key);
            }
            Build();
            _picked = _items.FirstOrDefault(i => i.Key == group.Key);
            InvalidateVisual();
            Picked?.Invoke(_picked);
        }

        private static string Tip(TreeItem it)
        {
            switch (it.Kind)
            {
                case TreeKind.Pc:
                    var p = AdPresence.Get(it.Host);
                    return it.Obj.Name + " · " + (p?.StateText ?? "pas encore sondé") + (p?.Ip != null ? "\n" + p.Ip : "") + (p?.Session != null ? "\nSession : " + p.Session : "") + "\nRangé ici : " + it.Pc.LinkText;
                case TreeKind.Group: return it.Title + (it.Collapsed ? "\nDouble-clic ou chevron : déplier" : "\nDouble-clic ou chevron : replier");
                case TreeKind.User: return (it.Obj.DisplayName ?? it.Obj.Name) + "\n" + it.Obj.Upn;
                default: return null;
            }
        }
    }
}

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using Vigie.Core;
using Vigie.Core.Ad;

namespace Vigie.Visual
{
    /// <summary>
    /// Le domaine dessiné comme l'accueil : un noyau (le domaine et ses comptes), un anneau intérieur de contrôleurs,
    /// et un anneau extérieur d'unités d'organisation de premier niveau, chacune à la taille de ce qu'elle contient.
    /// Dessin statique, redessiné seulement au survol, au changement de thème ou de données : aucune boucle de rendu.
    /// </summary>
    public sealed class DomainMap : FrameworkElement
    {
        private sealed class Node
        {
            public string Dn, Title, Sub, Glyph;
            public bool Controller, Warn;
            public double Weight, Angle;
            public Point Pos;
            public double Radius;
        }

        private readonly List<Node> _nodes = new List<Node>();
        private AdDomain _domain;
        private int _users, _computers, _groups;
        private Node _hot;
        private double _dpi = 1;

        /// <summary>Clic sur une unité d'organisation ou un conteneur : son DN.</summary>
        public event Action<string> UnitPicked;

        public DomainMap()
        {
            ClipToBounds = true;
            Loaded += (s, e) =>
            {
                _dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
                ThemeManager.Changed -= InvalidateVisual;
                ThemeManager.Changed += InvalidateVisual;
            };
            Unloaded += (s, e) => ThemeManager.Changed -= InvalidateVisual;
        }

        public void Show(AdDomain domain, IReadOnlyList<AdObject> objects)
        {
            _domain = domain;
            _nodes.Clear();
            _users = objects.Count(o => o.Kind == AdKind.User);
            _computers = objects.Count(o => o.Kind == AdKind.Computer);
            _groups = objects.Count(o => o.Kind == AdKind.Group);

            foreach (var dc in domain.Controllers)
            {
                _nodes.Add(new Node
                {
                    Controller = true, Title = dc.Name, Glyph = "",
                    Sub = (dc.GlobalCatalog ? "GC" : "") + (dc.ReadOnly ? " RODC" : "") + (string.Equals(dc.Name, domain.PdcOwner, StringComparison.OrdinalIgnoreCase) ? " PDC" : ""),
                    Weight = 1
                });
            }

            // Premier niveau sous le domaine : ce que l'administrateur a construit, plus les conteneurs par défaut qui portent des comptes.
            var top = objects.Where(o => (o.Kind == AdKind.Unit || o.Kind == AdKind.Container) && string.Equals(o.Parent, domain.Dn, StringComparison.OrdinalIgnoreCase)).ToList();
            foreach (var u in top)
            {
                var inside = objects.Count(o => o.Kind != AdKind.Unit && o.Kind != AdKind.Container && AdNames.IsUnder(o.Dn, u.Dn));
                if (u.Kind == AdKind.Container && inside == 0)
                {
                    continue;
                }
                var disabled = objects.Count(o => (o.Kind == AdKind.User || o.Kind == AdKind.Computer) && o.Disabled && AdNames.IsUnder(o.Dn, u.Dn));
                _nodes.Add(new Node
                {
                    Dn = u.Dn, Title = u.Name, Glyph = u.Kind == AdKind.Unit ? "" : "",
                    Sub = inside + " objet(s)" + (disabled > 0 ? " · " + disabled + " désactivé(s)" : ""),
                    Weight = Math.Max(1, inside), Warn = disabled > 0
                });
            }
            InvalidateVisual();
        }

        private void Layout()
        {
            var c = new Point(ActualWidth / 2, ActualHeight / 2);
            var span = Math.Min(ActualWidth, ActualHeight);
            var dcs = _nodes.Where(n => n.Controller).ToList();
            var units = _nodes.Where(n => !n.Controller).ToList();
            for (var i = 0; i < dcs.Count; i++)
            {
                var a = -Math.PI / 2 + (i + .5) * Math.PI * 2 / Math.Max(1, dcs.Count);
                dcs[i].Pos = new Point(c.X + Math.Cos(a) * span * .2, c.Y + Math.Sin(a) * span * .2);
                dcs[i].Radius = 15;
            }
            var max = units.Count == 0 ? 1 : units.Max(u => u.Weight);
            for (var i = 0; i < units.Count; i++)
            {
                var a = -Math.PI / 2 + i * Math.PI * 2 / Math.Max(1, units.Count);
                // Un anneau ovale : la carte occupe toute la largeur du bloc, plus large que haut.
                units[i].Pos = new Point(c.X + Math.Cos(a) * (ActualWidth / 2 - 70), c.Y + Math.Sin(a) * (ActualHeight / 2 - 48));
                units[i].Radius = 14 + 16 * Math.Sqrt(units[i].Weight / max);
            }
        }

        protected override void OnRender(DrawingContext dc)
        {
            var t = ThemeManager.Current;
            dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, ActualWidth, ActualHeight));
            if (_domain == null || ActualWidth < 100)
            {
                return;
            }
            Layout();

            var c = new Point(ActualWidth / 2, ActualHeight / 2);
            var line = new Pen(ThemeManager.Brush(t.Accent, .22), 1.2);
            var hotLine = new Pen(ThemeManager.Brush(t.Accent, .7), 1.8);
            foreach (var n in _nodes)
            {
                dc.DrawLine(n == _hot ? hotLine : line, c, n.Pos);
            }

            const double coreR = 58;
            dc.DrawEllipse(ThemeManager.Brush(t.Accent, .12), null, c, coreR * 1.7, coreR * 1.7);
            dc.DrawEllipse(ThemeManager.Brush(t.Bg, .92), new Pen(ThemeManager.Brush(t.Accent, .8), 2), c, coreR, coreR);
            Center(dc, _domain.DnsName, c.Y - 22, 14, t.Text, true, c.X);
            Center(dc, _users + " comptes", c.Y - 2, 11.5, t.Dim, false, c.X);
            Center(dc, _computers + " ordinateurs", c.Y + 13, 11.5, t.Dim, false, c.X);
            Center(dc, _groups + " groupes", c.Y + 28, 11.5, t.Dim, false, c.X);

            foreach (var n in _nodes)
            {
                var hot = n == _hot;
                var r = n.Radius + (hot ? 4 : 0);
                var tone = n.Controller ? t.Accent2 : n.Warn ? t.Warn : t.Accent;
                dc.DrawEllipse(ThemeManager.Brush(tone, hot ? .32 : .16), null, n.Pos, r * 1.8, r * 1.8);
                dc.DrawEllipse(ThemeManager.Brush(t.Bg, .95), new Pen(ThemeManager.Brush(tone, hot ? 1 : .7), hot ? 2 : 1.4), n.Pos, r, r);
                var glyph = new FormattedText(n.Glyph, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, new Typeface("Segoe MDL2 Assets"), Math.Min(18, r * .9), ThemeManager.Brush(hot ? tone : t.Text), _dpi);
                dc.DrawText(glyph, new Point(n.Pos.X - glyph.Width / 2, n.Pos.Y - glyph.Height / 2));

                var title = Text(n.Title, 12, t.Text, true, 150);
                var sub = Text(n.Sub.Trim(), 10.5, t.Dim, false, 150);
                var y = n.Pos.Y + r + 5;
                var w = Math.Max(title.Width, sub.Width) + 12;
                dc.DrawRoundedRectangle(ThemeManager.Brush(t.Bg, .78), null, new Rect(n.Pos.X - w / 2, y - 2, w, sub.Text.Length > 0 ? 33 : 19), 6, 6);
                dc.DrawText(title, new Point(n.Pos.X - title.Width / 2, y));
                dc.DrawText(sub, new Point(n.Pos.X - sub.Width / 2, y + 15));
            }
        }

        private void Center(DrawingContext dc, string s, double y, double size, Color color, bool semi, double x)
        {
            var f = Text(s, size, color, semi, 140);
            dc.DrawText(f, new Point(x - f.Width / 2, y));
        }

        private FormattedText Text(string s, double size, Color c, bool semi, double maxWidth)
        {
            var tf = new Typeface(AppFonts.Ui, FontStyles.Normal, semi ? FontWeights.SemiBold : FontWeights.Normal, FontStretches.Normal);
            var f = new FormattedText(s ?? "", CultureInfo.CurrentCulture, FlowDirection.LeftToRight, tf, size, ThemeManager.Brush(c), _dpi)
            {
                MaxTextWidth = maxWidth, MaxLineCount = 1, Trimming = TextTrimming.CharacterEllipsis
            };
            return f;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            var p = e.GetPosition(this);
            var hit = _nodes.FirstOrDefault(n => (n.Pos - p).Length < n.Radius + 8);
            Cursor = hit?.Dn != null ? Cursors.Hand : null;
            ToolTip = hit == null ? null : hit.Controller ? "Contrôleur de domaine " + hit.Title : AdNames.Readable(hit.Dn) + "\nCliquer pour l'ouvrir dans l'annuaire.";
            if (hit == _hot)
            {
                return;
            }
            _hot = hit;
            InvalidateVisual();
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

        protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
        {
            base.OnMouseLeftButtonUp(e);
            if (_hot?.Dn != null)
            {
                UnitPicked?.Invoke(_hot.Dn);
            }
        }
    }
}

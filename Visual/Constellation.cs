using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using Vigie.Core;
using static Vigie.Core.ThemeManager;

namespace Vigie.Visual
{
    /// <summary>
    /// L'accueil : la machine dessinée comme une constellation. Le noyau porte le score de santé et les anneaux CPU/RAM,
    /// chaque module est une étoile reliée par un filament où circulent des paquets, à une cadence liée à l'activité réelle.
    /// </summary>
    public sealed class Constellation : FrameworkElement
    {
        private sealed class Star
        {
            public Module Mod;
            public double Angle, Ring, Phase;
            public Point Pos;
            public double Hover;
            public Func<string> Metric = () => "";
            public FormattedText Title, Value, Icon, HotIcon;
            public string LastValue;
        }

        private readonly DrawingGroup _store = new DrawingGroup();
        private Window _window;
        private readonly List<Star> _stars = new List<Star>();
        private Star _hot;
        private TimeSpan _last;
        private long _slot;
        private double _t, _shownScore;
        private double _dpi = 1;
        private FormattedText _scoreText, _scoreLabel;
        private int _lastScore = int.MinValue;

        public Constellation()
        {
            Focusable = false;
            ClipToBounds = false;
            var mods = Nav.Modules.Where(m => !m.Hidden && (m.Modes & AppMode.Poste) != 0 && m.Id != "home" && m.Id != "settings").ToList();
            for (var i = 0; i < mods.Count; i++)
            {
                _stars.Add(new Star
                {
                    Mod = mods[i],
                    Angle = -Math.PI / 2 + i * Math.PI * 2 / mods.Count,
                    Ring = i % 2 == 0 ? 1 : .74,
                    Phase = i * 1.7,
                    Metric = MetricFor(mods[i].Id)
                });
            }

            Loaded += (s, e) =>
            {
                _dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
                ThemeManager.Changed -= ResetText;
                ThemeManager.Changed += ResetText;
                Hook(IsVisible);
            };
            Unloaded += (s, e) =>
            {
                ThemeManager.Changed -= ResetText;
                Hook(false);
            };
            // L'accueil reste chargé, replié, derrière les autres pages : abonné, il garderait la boucle de rendu éveillée à chaque vsync.
            IsVisibleChanged += (s, e) => Hook(IsVisible && IsLoaded);
        }

        private bool _hooked;

        private void Hook(bool on)
        {
            if (on == _hooked)
            {
                return;
            }
            _hooked = on;
            _last = TimeSpan.Zero;
            if (on)
            {
                CompositionTarget.Rendering += Tick;
            }
            else
            {
                CompositionTarget.Rendering -= Tick;
            }
        }

        protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
        {
            base.OnDpiChanged(oldDpi, newDpi);
            _dpi = newDpi.PixelsPerDip;
            ResetText();
        }

        private static Func<string> MetricFor(string id)
        {
            switch (id)
            {
                case "triage": return () => "8 scénarios";
                case "arsenal": return () => ActionCatalog.All.Count + " actions";
                case "debloat": return () => "Windows 11";
                case "clean": return () => "Sans résidu";
                case "disks": return () =>
                {
                    var d = SysDrive();
                    return d == null ? "" : d.Name.TrimEnd('\\') + " " + Fmt.Pct(1 - (double)d.TotalFreeSpace / d.TotalSize);
                };
                case "files": return () => "Autopsie";
                case "network": return () => "↓ " + Fmt.Rate(Telemetry.NetDown);
                case "system": return () => Telemetry.Processes + " processus";
                case "security": return () => "Audit";
                case "firewall": return () => "Règles";
                case "planner": return () => "Tâches";
                case "events": return () => Health.Ready ? Health.RecentErrors + " err. 24 h" : "…";
                default: return () => "";
            }
        }

        private static System.IO.DriveInfo SysDrive()
        {
            try
            {
                return new System.IO.DriveInfo(Environment.GetFolderPath(Environment.SpecialFolder.Windows).Substring(0, 2));
            }
            catch
            {
                return null;
            }
        }

        private void ResetText()
        {
            foreach (var s in _stars)
            {
                s.Title = null;
                s.Value = null;
                s.LastValue = null;
            }
            _lastScore = int.MinValue;
        }

        protected override void OnRender(DrawingContext dc)
        {
            dc.DrawRectangle(Brushes.Transparent, null, new Rect(RenderSize)); // rend toute la surface sensible à la souris
            dc.DrawDrawing(_store);
        }

        private void Tick(object sender, EventArgs e)
        {
            var now = ((RenderingEventArgs)e).RenderingTime;
            var w = _window ?? (_window = Window.GetWindow(this));
            if (!IsVisible || w?.WindowState == WindowState.Minimized || _last == TimeSpan.Zero)
            {
                _last = now;
                return;
            }
            // Mêmes cadences que le fond, sur la même horloge : les deux tombent sur les mêmes images.
            var fps = Settings.Motion == 0 ? 2 : w != null && !w.IsActive ? 10 : Settings.Motion == 1 ? 15 : 30;
            if (!FrameClock.Due(now, fps, ref _slot))
            {
                return;
            }
            var dt = Math.Min((now - _last).TotalSeconds, .1);
            _last = now;
            _t += dt;

            Layout(dt);
            using (var dc = _store.Open())
            {
                Paint(dc);
            }
        }

        private void Layout(double dt)
        {
            var c = new Point(ActualWidth / 2, ActualHeight / 2);
            var rx = ActualWidth / 2 - 90;
            var ry = ActualHeight / 2 - 62;
            var drift = Settings.Motion == 0 ? 0 : 1;
            foreach (var s in _stars)
            {
                var a = s.Angle + Math.Sin(_t * .10 + s.Phase) * .035 * drift;
                var r = s.Ring + Math.Sin(_t * .23 + s.Phase) * .012 * drift;
                s.Pos = new Point(c.X + Math.Cos(a) * rx * r, c.Y + Math.Sin(a) * ry * r);
                var target = s == _hot ? 1 : 0;
                s.Hover += (target - s.Hover) * Math.Min(1, dt * 12);
            }
        }

        /// <summary>Pinceaux figés d'un thème : les recréer à chaque image coûterait plus que le dessin lui-même.</summary>
        private sealed class Palette
        {
            public readonly ThemeDef T = ThemeManager.Current;
            public readonly Brush Accent, Accent2, Track, Disc, StarDisc, Label, Good, Warn, Bad, CoreGlow;
            public readonly Pen Link, Filament, HotFilament, Rim, StarRim, HotRim;

            // Halo des étoiles en paliers d'opacité : un PushOpacity par étoile ouvrirait une surface intermédiaire sur le GPU à chaque image.
            private const int GlowSteps = 24;
            private readonly Brush[] _glow = new Brush[GlowSteps + 1];
            public Brush Glow(double opacity) => _glow[(int)Math.Round(Math.Max(0, Math.Min(1, opacity)) * GlowSteps)];

            public Palette()
            {
                Accent = Brush(T.Accent);
                Accent2 = Brush(T.Accent2);
                Track = Brush(T.Text, .08);
                Disc = Brush(T.Bg, .88);
                StarDisc = Brush(T.Bg, .94);
                Label = Brush(T.Bg, .62);
                Good = Brush(T.Good);
                Warn = Brush(T.Warn);
                Bad = Brush(T.Bad);
                for (var i = 0; i <= GlowSteps; i++)
                {
                    _glow[i] = Radial(.42 * i / GlowSteps);
                }
                CoreGlow = Radial(.22);
                Link = P(Brush(T.Text, .05), 1);
                Filament = P(Brush(T.Accent, .20), 1);
                HotFilament = P(Brush(T.Accent, .70), 1.4);
                Rim = P(Brush(T.Text, .08), 1);
                StarRim = P(Brush(T.Text, .28), 1.2);
                HotRim = P(Brush(T.Accent, .95), 1.2);
            }

            private Brush Radial(double a)
            {
                var b = new RadialGradientBrush(Alpha(T.Accent, a), Alpha(T.Accent, 0));
                b.Freeze();
                return b;
            }

            private static Pen P(Brush b, double w)
            {
                var p = new Pen(b, w);
                p.Freeze();
                return p;
            }
        }

        private Palette _p;

        private void Paint(DrawingContext dc)
        {
            if (_p == null || _p.T != ThemeManager.Current)
            {
                _p = new Palette();
            }
            var p = _p;
            var t = p.T;
            var c = new Point(ActualWidth / 2, ActualHeight / 2);
            var coreR = Math.Max(58, Math.Min(96, Math.Min(ActualWidth, ActualHeight) * .135));

            // Liaisons entre étoiles voisines, pour la lecture « carte du ciel ».
            for (var i = 0; i < _stars.Count; i++)
            {
                dc.DrawLine(p.Link, _stars[i].Pos, _stars[(i + 1) % _stars.Count].Pos);
            }

            // Filaments noyau -> étoile et paquets.
            var rate = .12 + Telemetry.Cpu * .5;
            for (var i = 0; i < _stars.Count; i++)
            {
                var s = _stars[i];
                dc.DrawLine(s == _hot ? p.HotFilament : p.Filament, c, s.Pos);
                for (var k = 0; k < 2; k++)
                {
                    var f = (_t * rate + s.Phase * .37 + k * .5) % 1;
                    dc.DrawEllipse(k == 0 ? p.Accent : p.Accent2, null, new Point(c.X + (s.Pos.X - c.X) * f, c.Y + (s.Pos.Y - c.Y) * f), 1.8, 1.8);
                }
            }

            dc.DrawEllipse(p.CoreGlow, null, c, coreR * 2.1, coreR * 2.1);
            dc.DrawEllipse(p.Disc, p.Rim, c, coreR, coreR);

            Ring.Draw(dc, c, coreR + 9, Telemetry.Cpu, p.Accent, p.Track, 4);
            Ring.Draw(dc, c, coreR + 18, Telemetry.Ram, p.Accent2, p.Track, 4);

            var score = Health.Ready ? Health.Score : -1;
            if (score >= 0)
            {
                _shownScore += (score - _shownScore) * .08;
            }
            Ring.Draw(dc, c, coreR - 8, _shownScore / 100, score < 0 ? null : score >= 80 ? p.Good : score >= 50 ? p.Warn : p.Bad, null, 3);

            var shown = score < 0 ? -1 : (int)Math.Round(_shownScore);
            if (shown != _lastScore || _scoreText == null)
            {
                _lastScore = shown;
                _scoreText = Text(shown < 0 ? "…" : shown.ToString(), coreR * .62, t.Text, true);
                _scoreLabel = Text("SANTÉ", 10.5, t.Dim, true);
            }
            dc.DrawText(_scoreText, new Point(c.X - _scoreText.Width / 2, c.Y - _scoreText.Height / 2 - 6));
            dc.DrawText(_scoreLabel, new Point(c.X - _scoreLabel.Width / 2, c.Y + coreR * .42));

            foreach (var s in _stars)
            {
                PaintStar(dc, s, p);
            }
        }

        private void PaintStar(DrawingContext dc, Star s, Palette p)
        {
            var t = p.T;
            var r = 19 + s.Hover * 5;
            var pulse = .5 + .5 * Math.Sin(_t * 1.6 + s.Phase);
            dc.DrawEllipse(p.Glow(.5 + .3 * pulse + .5 * s.Hover), null, s.Pos, r * 2.1, r * 2.1);
            var hot = s.Hover > .05;
            dc.DrawEllipse(p.StarDisc, hot ? p.HotRim : p.StarRim, s.Pos, r, r);

            if (s.Title == null)
            {
                s.Title = Text(s.Mod.Title, 13, t.Text, true);
                s.Icon = Glyph(s.Mod.Glyph, 16, t.Text);
                s.HotIcon = Glyph(s.Mod.Glyph, 19, t.Accent);
            }
            var icon = hot ? s.HotIcon : s.Icon;
            dc.DrawText(icon, new Point(s.Pos.X - icon.Width / 2, s.Pos.Y - icon.Height / 2));

            var v = s.Metric();
            if (v != s.LastValue)
            {
                s.LastValue = v;
                s.Value = Text(v, 11, t.Dim, false);
            }

            var y = s.Pos.Y + r + 6;
            var labelW = Math.Max(s.Title.Width, s.Value.Width) + 14;
            dc.DrawRoundedRectangle(p.Label, null, new Rect(s.Pos.X - labelW / 2, y - 2, labelW, 37), 7, 7);
            dc.DrawText(s.Title, new Point(s.Pos.X - s.Title.Width / 2, y));
            dc.DrawText(s.Value, new Point(s.Pos.X - s.Value.Width / 2, y + 17));
        }

        private FormattedText Text(string s, double size, Color c, bool semi)
        {
            var tf = new Typeface(AppFonts.Ui, FontStyles.Normal, semi ? FontWeights.SemiBold : FontWeights.Normal, FontStretches.Normal);
            return new FormattedText(s, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, tf, size, Brush(c), _dpi);
        }

        private FormattedText Glyph(string s, double size, Color c)
            => new FormattedText(s, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, new Typeface("Segoe MDL2 Assets"), size, Brush(c), _dpi);

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            var p = e.GetPosition(this);
            var hit = _stars.FirstOrDefault(s => (s.Pos - p).Length < 34);
            if (hit == _hot)
            {
                return;
            }
            _hot = hit;
            Cursor = hit != null ? Cursors.Hand : null;
            ToolTip = hit?.Mod.Tagline;
        }

        protected override void OnMouseLeave(MouseEventArgs e)
        {
            base.OnMouseLeave(e);
            _hot = null;
            Cursor = null;
        }

        protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
        {
            base.OnMouseLeftButtonUp(e);
            if (_hot != null)
            {
                Nav.Go(_hot.Mod.Id, PointToScreen(_hot.Pos));
            }
        }
    }
}

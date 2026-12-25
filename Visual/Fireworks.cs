using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace Vigie.Visual
{
    /// <summary>
    /// Feu d'artifice de fin d'assistant : quelques fusées montent, éclatent en gerbes aux couleurs du thème et retombent.
    /// Posé par-dessus la fenêtre sans capter la souris ; il se retire seul au bout de quelques secondes.
    /// </summary>
    internal sealed class Fireworks : FrameworkElement
    {
        private sealed class Spark
        {
            public double X, Y, Vx, Vy, Life, Age, Size;
            public Color Color;
            public bool Rocket;
            public int Burst;
        }

        private const double Gravity = 260;
        private const double RocketGravity = 1100; // les fusées montent vite : la gerbe éclate en une seconde environ
        private const double Duration = 3.6;
        private readonly List<Spark> _sparks = new List<Spark>();
        private readonly Random _rnd = new Random();
        private readonly Color[] _palette;
        private readonly Stopwatch _clock = new Stopwatch();
        private double _last, _nextRocket;
        private int _launched;
        private const int Rockets = 7;

        public Fireworks(Color accent, Color accent2)
        {
            IsHitTestVisible = false;
            _palette = new[] { accent, accent2, Color.FromRgb(0xFF, 0xD1, 0x66), Color.FromRgb(0xFF, 0x6B, 0x9A), Color.FromRgb(0x7D, 0xD3, 0xFC), Colors.White };
            Loaded += (s, e) =>
            {
                _clock.Start();
                CompositionTarget.Rendering += Tick;
            };
            Unloaded += (s, e) => CompositionTarget.Rendering -= Tick;
        }

        /// <summary>Lance le spectacle par-dessus <paramref name="host"/>, puis se retire.</summary>
        public static void Play(Panel host, Color accent, Color accent2)
        {
            if (host == null)
            {
                return;
            }
            var f = new Fireworks(accent, accent2);
            if (host is Grid g)
            {
                Grid.SetRowSpan(f, Math.Max(1, g.RowDefinitions.Count));
                Grid.SetColumnSpan(f, Math.Max(1, g.ColumnDefinitions.Count));
            }
            Panel.SetZIndex(f, 10000);
            host.Children.Add(f);
        }

        private void Tick(object sender, EventArgs e)
        {
            var now = _clock.Elapsed.TotalSeconds;
            var dt = Math.Min(.05, now - _last);
            _last = now;
            var w = ActualWidth;
            var h = ActualHeight;
            if (w <= 0 || h <= 0)
            {
                return;
            }

            // Les fusées partent en cascade sur la première moitié du spectacle.
            if (_launched < Rockets && now >= _nextRocket)
            {
                _launched++;
                _nextRocket = now + .18 + _rnd.NextDouble() * .25;
                var x = w * (.15 + _rnd.NextDouble() * .7);
                var peak = h * (.15 + _rnd.NextDouble() * .3);
                _sparks.Add(new Spark
                {
                    Rocket = true, X = x, Y = h, Vx = (_rnd.NextDouble() - .5) * 60, Vy = -Math.Sqrt(2 * RocketGravity * (h - peak)),
                    Life = 3, Size = 3, Color = _palette[_rnd.Next(_palette.Length)], Burst = 60 + _rnd.Next(40)
                });
            }

            for (var i = _sparks.Count - 1; i >= 0; i--)
            {
                var s = _sparks[i];
                s.Age += dt;
                s.Vy += (s.Rocket ? RocketGravity : Gravity * .45) * dt;
                if (!s.Rocket)
                {
                    s.Vx *= 1 - 1.2 * dt;
                    s.Vy *= 1 - 1.2 * dt;
                }
                s.X += s.Vx * dt;
                s.Y += s.Vy * dt;
                if (s.Rocket && s.Vy >= -20)
                {
                    Explode(s);
                    _sparks.RemoveAt(i);
                }
                else if (s.Age >= s.Life)
                {
                    _sparks.RemoveAt(i);
                }
            }

            InvalidateVisual();
            if (now > Duration && _sparks.Count == 0 || now > Duration + 2)
            {
                CompositionTarget.Rendering -= Tick;
                (Parent as Panel)?.Children.Remove(this);
            }
        }

        private void Explode(Spark r)
        {
            var second = _palette[_rnd.Next(_palette.Length)];
            var speed = 140 + _rnd.NextDouble() * 120;
            for (var k = 0; k < r.Burst; k++)
            {
                var a = Math.PI * 2 * k / r.Burst + _rnd.NextDouble() * .1;
                var v = speed * (.55 + _rnd.NextDouble() * .45);
                _sparks.Add(new Spark
                {
                    X = r.X, Y = r.Y, Vx = Math.Cos(a) * v, Vy = Math.Sin(a) * v,
                    Life = 1.1 + _rnd.NextDouble() * .8, Size = 1.6 + _rnd.NextDouble() * 1.6,
                    Color = k % 3 == 0 ? second : r.Color
                });
            }
        }

        protected override void OnRender(DrawingContext dc)
        {
            foreach (var s in _sparks)
            {
                var fade = s.Rocket ? 1 : Math.Max(0, 1 - s.Age / s.Life);
                var c = s.Color;
                // Halo doux puis cœur vif : l'étincelle brille sans flou coûteux.
                dc.DrawEllipse(new SolidColorBrush(Color.FromArgb((byte)(70 * fade), c.R, c.G, c.B)), null, new Point(s.X, s.Y), s.Size * 2.6, s.Size * 2.6);
                dc.DrawEllipse(new SolidColorBrush(Color.FromArgb((byte)(255 * fade), c.R, c.G, c.B)), null, new Point(s.X, s.Y), s.Size, s.Size);
                if (s.Rocket)
                {
                    dc.DrawLine(new Pen(new SolidColorBrush(Color.FromArgb(120, c.R, c.G, c.B)), 2), new Point(s.X, s.Y), new Point(s.X - s.Vx * .04, s.Y - s.Vy * .04));
                }
            }
        }
    }
}

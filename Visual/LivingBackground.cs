using System;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using Vigie.Core;

namespace Vigie.Visual
{
    /// <summary>État vivant transmis aux scènes à chaque image.</summary>
    public struct SceneInput
    {
        public double Time, Dt;
        public double Energy;   // 0..1 : charge CPU lissée, nulle si le fond n'est pas réactif
        public double Pulse;    // 0..1 : activité réseau
        public Point Mouse;     // 0..1 sur chaque axe
        public ThemeDef Theme;
    }

    public abstract class Scene
    {
        protected double W, H;

        /// <summary>Vrai si la taille a changé, et avec elle la couche fixe.</summary>
        public bool Size(double w, double h)
        {
            if (w == W && h == H)
            {
                return false;
            }
            W = w;
            H = h;
            OnResize();
            return true;
        }
        protected virtual void OnResize() { }

        /// <summary>Cadence utile de la scène : au-delà, on recomposerait la fenêtre pour une image identique.</summary>
        public virtual double MaxFps => 30;

        /// <summary>Couche fixe (fond, trame) : gardée en texture, elle n'est plus redessinée à chaque image.</summary>
        public virtual void DrawStill(DrawingContext dc) { }

        public abstract void Draw(DrawingContext dc, in SceneInput i);
    }

    /// <summary>
    /// Horloge partagée des animations : chaque boucle dessine sur les mêmes créneaux de vsync,
    /// si bien que le fond et la constellation ne coûtent qu'une recomposition de fenêtre au lieu de deux.
    /// </summary>
    internal static class FrameClock
    {
        private static double _lag = 1, _calm, _retry = 20;

        /// <summary>
        /// 1 en temps normal, ½ quand le GPU ne suit plus : les images dessinées arrivent bien après leur créneau.
        /// Toutes les boucles s'y plient, et la pleine cadence est retentée de plus en plus rarement si elle échoue encore.
        /// </summary>
        public static double Scale { get; private set; } = 1;

        public static bool Due(TimeSpan now, double fps, ref long slot)
        {
            var s = (long)(now.TotalSeconds * fps * Scale);
            if (s == slot)
            {
                return false;
            }
            slot = s;
            return true;
        }

        /// <summary>Écart réel entre deux images dessinées, comparé à celui visé.</summary>
        public static void Report(double gap, double fps)
        {
            if (gap <= 0 || gap > .25)
            {
                return; // pause, fenêtre réactivée : rien à en conclure
            }
            var target = 1 / (fps * Scale);
            _lag += (gap / target - _lag) * .05;
            if (Scale == 1)
            {
                if (_lag < 1.5)
                {
                    return;
                }
                Scale = .5;
                _lag = 1;
                _calm = 0;
            }
            else if (_lag < 1.15)
            {
                _calm += gap;
                if (_calm < _retry)
                {
                    return;
                }
                Scale = 1;
                _lag = 1;
                _calm = 0;
                _retry = Math.Min(600, _retry * 2);
            }
            else
            {
                _calm = 0;
            }
        }
    }

    /// <summary>
    /// Fond animé. On écrit dans un DrawingGroup déjà en place dans l'arbre visuel :
    /// aucune passe de layout par image, ce qui garde le coût CPU très bas.
    /// La couche fixe de la scène vit dans un visuel à part mis en cache bitmap sur le GPU.
    /// </summary>
    public sealed class LivingBackground : FrameworkElement
    {
        public static readonly DependencyProperty ThemeOverrideProperty =
            DependencyProperty.Register(nameof(ThemeOverride), typeof(string), typeof(LivingBackground),
                new PropertyMetadata(null, (d, e) => ((LivingBackground)d).Rebuild()));

        /// <summary>Force une scène (vignettes de la galerie). Dans ce cas seul le survol l'anime.</summary>
        public string ThemeOverride
        {
            get => (string)GetValue(ThemeOverrideProperty);
            set => SetValue(ThemeOverrideProperty, value);
        }

        private readonly DrawingGroup _store = new DrawingGroup();
        private readonly DrawingGroup _stillStore = new DrawingGroup();
        private readonly DrawingVisual _still = new DrawingVisual { CacheMode = new BitmapCache { SnapsToDevicePixels = true } };
        private readonly DrawingVisual _live = new DrawingVisual();
        private Scene _scene;
        private ThemeDef _theme;
        private Window _window;
        private bool _hooked, _stillStale, _dimmed;
        private TimeSpan _last;
        private long _slot;
        private double _time, _energy;
        private Point _mouse = new Point(.5, .5);

        public LivingBackground()
        {
            RenderOptions.SetBitmapScalingMode(_store, BitmapScalingMode.Linear);
            using (var dc = _still.RenderOpen())
            {
                dc.DrawDrawing(_stillStore);
            }
            using (var dc = _live.RenderOpen())
            {
                dc.DrawDrawing(_store);
            }
            AddVisualChild(_still);
            AddVisualChild(_live);
            Loaded += (s, e) =>
            {
                _window = Window.GetWindow(this);
                ThemeManager.Changed += OnTheme;
                Rebuild();
                Hook();
            };
            Unloaded += (s, e) =>
            {
                ThemeManager.Changed -= OnTheme;
                Unhook();
            };
            IsVisibleChanged += (s, e) =>
            {
                if (IsVisible)
                {
                    Hook();
                }
                else
                {
                    Unhook();
                }
            };
        }

        protected override int VisualChildrenCount => 2;
        protected override System.Windows.Media.Visual GetVisualChild(int index) => index == 0 ? _still : _live;

        // Surface pleine pour le survol des vignettes, quelle que soit la scène.
        protected override void OnRender(DrawingContext dc) => dc.DrawRectangle(Brushes.Transparent, null, new Rect(RenderSize));

        /// <summary>Fond voilé par une page outil : il continue de vivre, à cadence réduite.</summary>
        public bool Dimmed
        {
            get => _dimmed;
            set
            {
                _dimmed = value;
                _slot = 0;
            }
        }

        protected override void OnRenderSizeChanged(SizeChangedInfo info)
        {
            base.OnRenderSizeChanged(info);
            RenderFrame(0);
        }

        protected override void OnMouseEnter(MouseEventArgs e)
        {
            base.OnMouseEnter(e);
            if (ThemeOverride != null)
            {
                Hook();
            }
        }
        protected override void OnMouseLeave(MouseEventArgs e)
        {
            base.OnMouseLeave(e);
            if (ThemeOverride != null)
            {
                Unhook();
            }
        }

        private void OnTheme()
        {
            if (ThemeOverride != null)
            {
                return;
            }
            // Fondu par le noir du thème : le changement de scène se lit comme une transition, pas un saut.
            var fade = new DoubleAnimation(1, .0, TimeSpan.FromMilliseconds(160));
            fade.Completed += (s, e) =>
            {
                Rebuild();
                BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(420)));
            };
            BeginAnimation(OpacityProperty, fade);
        }

        private void Rebuild()
        {
            _theme = ThemeOverride == null ? ThemeManager.Current : FindTheme(ThemeOverride);
            _scene = Scenes.Create(_theme);
            _stillStale = true;
            if (_theme.Scene == SceneKind.Plain)
            {
                Unhook();
            }
            else
            {
                Hook();
            }
            RenderFrame(0);
        }

        private static ThemeDef FindTheme(string id)
        {
            foreach (var t in ThemeManager.All)
            {
                if (t.Id == id)
                {
                    return t;
                }
            }
            return ThemeManager.Current;
        }

        private void Hook()
        {
            if (_hooked || !IsLoaded || !IsVisible)
            {
                return;
            }
            if (ThemeOverride != null && !IsMouseOver)
            {
                return;
            }
            if (ThemeOverride == null && Settings.Motion == 0 || _theme?.Scene == SceneKind.Plain)
            {
                RenderFrame(0);
                return;
            }
            _hooked = true;
            _last = TimeSpan.Zero;
            _slot = 0;
            CompositionTarget.Rendering += OnRendering;
        }

        private void Unhook()
        {
            if (!_hooked)
            {
                return;
            }
            _hooked = false;
            CompositionTarget.Rendering -= OnRendering;
        }

        /// <summary>À appeler quand le réglage d'animation change.</summary>
        public void Refresh()
        {
            Unhook();
            Hook();
        }

        private void OnRendering(object sender, EventArgs e)
        {
            var now = ((RenderingEventArgs)e).RenderingTime;
            if (_last == TimeSpan.Zero)
            {
                _last = now;
                return;
            }

            var w = _window;
            if (w != null && w.WindowState == WindowState.Minimized)
            {
                _last = now;
                return;
            }

            // Fenêtre inactive : 10 i/s suffisent, et on rend le CPU à la machine qu'on diagnostique.
            double fps = w != null && !w.IsActive && ThemeOverride == null ? 10 : Settings.Motion == 1 ? 15 : 30;
            // Voilé à 62 % derrière une page outil, le fond n'a pas besoin de plus.
            if (_dimmed)
            {
                fps = Math.Min(fps, 15);
            }
            if (_scene != null)
            {
                fps = Math.Min(fps, _scene.MaxFps);
            }
            if (!FrameClock.Due(now, fps, ref _slot))
            {
                return;
            }
            var gap = (now - _last).TotalSeconds;
            // Seul le fond plein écran juge la charge : les vignettes de la galerie ne disent rien du GPU.
            if (ThemeOverride == null && w != null && w.IsActive)
            {
                FrameClock.Report(gap, fps);
            }
            var step = Math.Min(gap, .1);
            _last = now;
            RenderFrame(step);
        }

        private void RenderFrame(double dt)
        {
            if (_scene == null || ActualWidth < 1 || ActualHeight < 1)
            {
                return;
            }
            var reactive = Settings.Current.Reactive && ThemeOverride == null;
            _energy += ((reactive ? Telemetry.Cpu : .15) - _energy) * Math.Min(1, dt * 1.5);
            _time += dt * (1 + _energy * 2.2);

            var w = _window;
            if (w != null && w.IsActive && ThemeOverride == null)
            {
                var m = Mouse.GetPosition(this);
                _mouse = new Point(Math.Max(0, Math.Min(1, m.X / ActualWidth)), Math.Max(0, Math.Min(1, m.Y / ActualHeight)));
            }

            if (_scene.Size(ActualWidth, ActualHeight) || _stillStale)
            {
                _stillStale = false;
                using (var dc = _stillStore.Open())
                {
                    _scene.DrawStill(dc);
                }
            }
            var input = new SceneInput
            {
                Time = _time, Dt = dt, Energy = _energy, Mouse = _mouse, Theme = _theme,
                Pulse = reactive ? Math.Min(1, (Telemetry.NetDown + Telemetry.NetUp) / 5e6) : 0
            };
            using (var dc = _store.Open())
            {
                _scene.Draw(dc, input);
            }
        }
    }
}

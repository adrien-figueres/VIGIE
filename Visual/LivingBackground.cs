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
        public void Size(double w, double h)
        {
            if (w == W && h == H) return;
            W = w; H = h;
            OnResize();
        }
        protected virtual void OnResize() { }
        public abstract void Draw(DrawingContext dc, in SceneInput i);
    }

    /// <summary>
    /// Fond animé. On écrit dans un DrawingGroup déjà en place dans l'arbre visuel :
    /// aucune passe de layout par image, ce qui garde le coût CPU très bas.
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
        private Scene _scene;
        private ThemeDef _theme;
        private bool _hooked;
        private TimeSpan _last;
        private double _time, _sinceFrame, _energy;
        private Point _mouse = new Point(.5, .5);

        public LivingBackground()
        {
            RenderOptions.SetBitmapScalingMode(_store, BitmapScalingMode.Linear);
            Loaded += (s, e) =>
            {
                ThemeManager.Changed += OnTheme;
                Rebuild();
                Hook();
            };
            Unloaded += (s, e) =>
            {
                ThemeManager.Changed -= OnTheme;
                Unhook();
            };
            IsVisibleChanged += (s, e) => { if (IsVisible) Hook(); else Unhook(); };
        }

        protected override void OnRender(DrawingContext dc) => dc.DrawDrawing(_store);

        protected override void OnRenderSizeChanged(SizeChangedInfo info)
        {
            base.OnRenderSizeChanged(info);
            RenderFrame(0);
        }

        protected override void OnMouseEnter(MouseEventArgs e) { base.OnMouseEnter(e); if (ThemeOverride != null) Hook(); }
        protected override void OnMouseLeave(MouseEventArgs e) { base.OnMouseLeave(e); if (ThemeOverride != null) Unhook(); }

        private void OnTheme()
        {
            if (ThemeOverride != null) return;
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
            if (_theme.Scene == SceneKind.Plain) Unhook();
            else Hook();
            RenderFrame(0);
        }

        private static ThemeDef FindTheme(string id)
        {
            foreach (var t in ThemeManager.All) if (t.Id == id) return t;
            return ThemeManager.Current;
        }

        private void Hook()
        {
            if (_hooked || !IsLoaded || !IsVisible) return;
            if (ThemeOverride != null && !IsMouseOver) return;
            if (ThemeOverride == null && Settings.Motion == 0 || _theme?.Scene == SceneKind.Plain) { RenderFrame(0); return; }
            _hooked = true;
            _last = TimeSpan.Zero;
            CompositionTarget.Rendering += OnRendering;
        }

        private void Unhook()
        {
            if (!_hooked) return;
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
            if (_last == TimeSpan.Zero || now == _last) { _last = now; return; }
            var dt = (now - _last).TotalSeconds;
            _last = now;
            _sinceFrame += dt;

            var w = Window.GetWindow(this);
            if (w != null && w.WindowState == WindowState.Minimized) return;

            // Fenêtre inactive : 10 i/s suffisent, et on rend le CPU à la machine qu'on diagnostique.
            var fps = w != null && !w.IsActive && ThemeOverride == null ? 10 : Settings.Motion == 1 ? 15 : 30;
            if (_sinceFrame < 1.0 / fps - .002) return;
            var step = Math.Min(_sinceFrame, .1);
            _sinceFrame = 0;
            RenderFrame(step);
        }

        private void RenderFrame(double dt)
        {
            if (_scene == null || ActualWidth < 1 || ActualHeight < 1) return;
            var reactive = Settings.Current.Reactive && ThemeOverride == null;
            _energy += ((reactive ? Telemetry.Cpu : .15) - _energy) * Math.Min(1, dt * 1.5);
            _time += dt * (1 + _energy * 2.2);

            var w = Window.GetWindow(this);
            if (w != null && w.IsActive && ThemeOverride == null)
            {
                var m = Mouse.GetPosition(this);
                _mouse = new Point(Math.Max(0, Math.Min(1, m.X / ActualWidth)), Math.Max(0, Math.Min(1, m.Y / ActualHeight)));
            }

            _scene.Size(ActualWidth, ActualHeight);
            var input = new SceneInput
            {
                Time = _time, Dt = dt, Energy = _energy, Mouse = _mouse, Theme = _theme,
                Pulse = reactive ? Math.Min(1, (Telemetry.NetDown + Telemetry.NetUp) / 5e6) : 0
            };
            using (var dc = _store.Open())
                _scene.Draw(dc, input);
        }
    }
}

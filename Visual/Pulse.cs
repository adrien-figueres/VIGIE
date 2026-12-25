using System;
using System.Windows;
using System.Windows.Media.Animation;
using Vigie.Core;

namespace Vigie.Visual
{
    /// <summary>Clignotement léger : l'opacité descend et remonte lentement, sans jamais effacer l'élément.</summary>
    public static class Pulse
    {
        private const double LowestOpacity = .4;
        private const int FramesPerSecond = 15;

        /// <summary>Animations figées (réglage, bureau à distance) : l'élément reste simplement affiché.</summary>
        public static void Set(UIElement element, bool on)
        {
            DoubleAnimation animation;

            if (!on || Settings.Motion == 0)
            {
                element.BeginAnimation(UIElement.OpacityProperty, null);
                return;
            }
            animation = new DoubleAnimation(1, LowestOpacity, TimeSpan.FromMilliseconds(1100))
            {
                AutoReverse = true,
                RepeatBehavior = RepeatBehavior.Forever,
                EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
            };
            Timeline.SetDesiredFrameRate(animation, FramesPerSecond);
            element.BeginAnimation(UIElement.OpacityProperty, animation);
        }
    }
}

using System.Windows;
using System.Windows.Controls;
using Vigie.Core;
using Vigie.Core.Licensing;

namespace Vigie.Visual
{
    /// <summary>
    /// Petit cadenas orange posé sur ce que l'offre en cours n'inclut pas. Il suit seul les changements d'offre.
    /// Le disque sombre le garde lisible sur les boutons colorés et le thème clair.
    /// </summary>
    public sealed class LockMark : Border
    {
        public static readonly DependencyProperty FeatureProperty =
            DependencyProperty.Register(nameof(Feature), typeof(Feature?), typeof(LockMark), new PropertyMetadata(null, Changed));

        public static readonly DependencyProperty ModuleProperty =
            DependencyProperty.Register(nameof(Module), typeof(string), typeof(LockMark), new PropertyMetadata(null, Changed));

        public Feature? Feature
        {
            get => (Feature?)GetValue(FeatureProperty);
            set => SetValue(FeatureProperty, value);
        }

        public string Module
        {
            get => (string)GetValue(ModuleProperty);
            set => SetValue(ModuleProperty, value);
        }

        // Une valeur posée dans le constructeur l'emporterait sur celle d'un DataTemplate.
        static LockMark() => VerticalAlignmentProperty.OverrideMetadata(typeof(LockMark), new FrameworkPropertyMetadata(VerticalAlignment.Center));

        public LockMark()
        {
            Width = Height = 16;
            CornerRadius = new CornerRadius(8);
            SetResourceReference(BackgroundProperty, "B.LockBack");

            var glyph = new TextBlock { Text = "", FontSize = 10, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            glyph.SetResourceReference(TextBlock.FontFamilyProperty, "FontIcon");
            glyph.SetResourceReference(TextBlock.ForegroundProperty, "B.Lock");
            Child = glyph;

            Refresh();
            Loaded += (s, e) => { LicenseManager.Changed += Refresh; Refresh(); };
            Unloaded += (s, e) => LicenseManager.Changed -= Refresh;
        }

        /// <summary>Un libellé suivi du cadenas, pour un bouton ou une entrée de menu construits en code.</summary>
        public static StackPanel With(string text, Feature feature) => new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Children =
            {
                new TextBlock { Text = text, VerticalAlignment = VerticalAlignment.Center },
                new LockMark { Feature = feature, Margin = new Thickness(6, 0, 0, 0) }
            }
        };

        private static void Changed(DependencyObject d, DependencyPropertyChangedEventArgs e) => ((LockMark)d).Refresh();

        private void Refresh()
        {
            var required = PlanTier.Free;
            if (Feature.HasValue) required = Entitlements.Required(Feature.Value);
            if (Module != null && Entitlements.Required(Module) > required) required = Entitlements.Required(Module);

            var locked = LicenseManager.Plan < required;
            Visibility = locked ? Visibility.Visible : Visibility.Collapsed;
            ToolTip = locked ? "Offre " + Entitlements.PlanName(required) : null;
        }
    }
}

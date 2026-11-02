using System.Windows;
using System.Windows.Controls;
using Vigie.Core;

namespace Vigie.Visual
{
    /// <summary>
    /// Petit cadenas gris posé sur ce qui exige les droits administrateur. Invisible dès que Vigie est élevé.
    /// Le gris le distingue du cadenas orange de <see cref="LockMark"/>, qui parle de l'offre et non des droits.
    /// </summary>
    public sealed class AdminMark : Border
    {
        public const string Tip = "Droits administrateur requis";

        public static readonly DependencyProperty NeededProperty =
            DependencyProperty.Register(nameof(Needed), typeof(bool), typeof(AdminMark), new PropertyMetadata(true, Changed));

        /// <summary>À lier sur une ligne dont seules certaines entrées exigent l'élévation.</summary>
        public bool Needed
        {
            get => (bool)GetValue(NeededProperty);
            set => SetValue(NeededProperty, value);
        }

        // Une valeur posée dans le constructeur l'emporterait sur celle d'un DataTemplate.
        static AdminMark() => VerticalAlignmentProperty.OverrideMetadata(typeof(AdminMark), new FrameworkPropertyMetadata(VerticalAlignment.Center));

        public AdminMark()
        {
            Width = Height = 16;
            CornerRadius = new CornerRadius(8);
            ToolTip = Tip;
            ToolTipService.SetShowOnDisabled(this, true);
            SetResourceReference(BackgroundProperty, "B.AdminLockBack");

            var glyph = new TextBlock { Text = "", FontSize = 10, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            glyph.SetResourceReference(TextBlock.FontFamilyProperty, "FontIcon");
            glyph.SetResourceReference(TextBlock.ForegroundProperty, "B.AdminLock");
            Child = glyph;

            Refresh();
        }

        /// <summary>Un libellé suivi du cadenas, pour un bouton construit en code.</summary>
        public static StackPanel With(string text) => new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Children =
            {
                new TextBlock { Text = text, VerticalAlignment = VerticalAlignment.Center },
                new AdminMark { Margin = new Thickness(6, 0, 0, 0) }
            }
        };

        private static void Changed(DependencyObject d, DependencyPropertyChangedEventArgs e) => ((AdminMark)d).Refresh();

        private void Refresh() => Visibility = Needed && !Elevation.IsAdmin ? Visibility.Visible : Visibility.Collapsed;
    }
}

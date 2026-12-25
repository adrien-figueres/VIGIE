using System;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;

namespace Vigie.Views.Pages
{
    /// <summary>Briques des panneaux de détail construits en code : titres, notes, lignes libellé-valeur, boutons et champs.</summary>
    internal static class PanelKit
    {
        public static Style Style(string key) => (Style)Application.Current.FindResource(key);

        public static TextBlock Head(string text) => new TextBlock { Text = text, Style = Style("T.H2"), TextTrimming = TextTrimming.CharacterEllipsis };

        public static TextBlock Note(string text, string style = "T.Sub", double top = 4) => new TextBlock
        {
            Text = text,
            Style = Style(style),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, top, 0, 0)
        };

        public static UIElement Row(string label, string value, double labelWidth = 92)
        {
            var g = new Grid { Margin = new Thickness(0, 4, 0, 0) };
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(labelWidth) });
            g.ColumnDefinitions.Add(new ColumnDefinition());
            g.Children.Add(new TextBlock { Text = label, Style = Style("T.Label"), TextTrimming = TextTrimming.CharacterEllipsis });
            var v = new TextBlock { Text = value, Style = Style("T.Body"), TextWrapping = TextWrapping.Wrap };
            Grid.SetColumn(v, 1);
            g.Children.Add(v);
            return g;
        }

        public static Button Knob(string text, RoutedEventHandler click, string style = "Btn", double top = 8)
        {
            var b = new Button { Content = text, Style = Style(style), Margin = new Thickness(0, top, 0, 0) };
            b.Click += click;
            return b;
        }

        /// <summary>Boutons côte à côte, largeurs égales.</summary>
        public static UniformGrid Buttons(params Button[] buttons)
        {
            var g = new UniformGrid { Columns = buttons.Length, Margin = new Thickness(0, 8, 0, 0) };
            for (var i = 0; i < buttons.Length; i++)
            {
                buttons[i].Margin = new Thickness(i == 0 ? 0 : 3, 0, i == buttons.Length - 1 ? 0 : 3, 0);
                g.Children.Add(buttons[i]);
            }
            return g;
        }

        public static TextBox Field(Panel into, string label, string value, string tip = null, double labelWidth = 92)
        {
            var g = new Grid { Margin = new Thickness(0, 6, 0, 0) };
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(labelWidth) });
            g.ColumnDefinitions.Add(new ColumnDefinition());
            g.Children.Add(new TextBlock { Text = label, Style = Style("T.Label"), VerticalAlignment = VerticalAlignment.Center });
            var box = new TextBox { Text = value ?? "", ToolTip = tip };
            Grid.SetColumn(box, 1);
            g.Children.Add(box);
            into.Children.Add(g);
            return box;
        }

        /// <summary>Encadré coloré d'avertissement ou de conseil, sans Glass imbriqué.</summary>
        public static Border Card(string title, string text, string soft = "B.PanelHi")
        {
            var body = new StackPanel();
            body.Children.Add(new TextBlock { Text = title, Style = Style("T.Body"), FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap });
            if (!string.IsNullOrEmpty(text))
            {
                body.Children.Add(Note(text, "T.Label", 2));
            }
            return new Border { Background = (Brush)Application.Current.FindResource(soft), CornerRadius = new CornerRadius(8), Padding = new Thickness(10, 7, 10, 8), Margin = new Thickness(0, 0, 0, 6), Child = body };
        }

        /// <summary>Deux premières lettres d'un nom, pour la pastille en attendant le logo.</summary>
        public static string Initials(string title)
        {
            var letters = (title ?? "").Where(char.IsLetterOrDigit).Take(2).ToArray();
            return letters.Length == 0 ? "?" : char.ToUpperInvariant(letters[0]) + (letters.Length > 1 ? char.ToLowerInvariant(letters[1]).ToString() : "");
        }

        /// <summary>Pastille d'un logiciel : ses initiales, remplacées par son vrai logo dès qu'il est arrivé.</summary>
        public static ContentControl LogoBadge(string key, string title, double size = 32)
        {
            var b = new ContentControl
            {
                Style = Style("OsBadge"),
                Content = Initials(title),
                Width = size,
                Height = size,
                FontSize = size * 0.37,
                Padding = new Thickness(Math.Round(size * 0.16))
            };
            Vigie.Visual.Logo.SetKey(b, key);
            return b;
        }

        /// <summary>Élément de liste déroulante avec pastille ; la sélection affichée reprend le même gabarit.</summary>
        public sealed class LogoItem
        {
            public string Logo { get; set; }
            public string Mark { get; set; }
            public string Text { get; set; }
            public override string ToString() => Text;
        }

        public static DataTemplate LogoItemTemplate()
        {
            var badge = new FrameworkElementFactory(typeof(ContentControl));
            badge.SetValue(FrameworkElement.StyleProperty, Style("OsBadge"));
            badge.SetValue(FrameworkElement.WidthProperty, 22.0);
            badge.SetValue(FrameworkElement.HeightProperty, 22.0);
            badge.SetValue(Control.FontSizeProperty, 9.0);
            badge.SetValue(Control.PaddingProperty, new Thickness(3));
            badge.SetValue(FrameworkElement.MarginProperty, new Thickness(0, 0, 9, 0));
            badge.SetBinding(ContentControl.ContentProperty, new System.Windows.Data.Binding(nameof(LogoItem.Mark)));
            badge.SetBinding(Vigie.Visual.Logo.KeyProperty, new System.Windows.Data.Binding(nameof(LogoItem.Logo)));
            var text = new FrameworkElementFactory(typeof(TextBlock));
            text.SetBinding(TextBlock.TextProperty, new System.Windows.Data.Binding(nameof(LogoItem.Text)));
            text.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
            text.SetValue(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis);
            var row = new FrameworkElementFactory(typeof(StackPanel));
            row.SetValue(StackPanel.OrientationProperty, Orientation.Horizontal);
            row.AppendChild(badge);
            row.AppendChild(text);
            return new DataTemplate { VisualTree = row };
        }
    }
}

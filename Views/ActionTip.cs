using System.Windows;
using System.Windows.Controls;
using Vigie.Core;

namespace Vigie.Views
{
    /// <summary>Info-bulle commune d'une action : ce qu'elle fait, ses conséquences, la commande exécutée.</summary>
    public static class ActionTip
    {
        public static FrameworkElement Build(ToolAction a)
        {
            var p = new StackPanel { MaxWidth = 340 };
            if (!string.IsNullOrEmpty(a.Desc))
            {
                Section(p, "CE QUE ÇA FAIT", a.Desc, "T.Body");
            }
            Section(p, "CONSÉQUENCES", a.Impact, "T.Body");
            if (a.Admin)
            {
                Section(p, "DROITS", "Exige de lancer Vigie en administrateur.", "T.Body");
            }
            Section(p, a.Kind == ActKind.Launch ? "OUVRE" : "COMMANDE", a.Script, "T.Mono");
            return p;
        }

        private static void Section(Panel p, string label, string text, string style)
        {
            p.Children.Add(new TextBlock
            {
                Text = label,
                Style = (Style)Application.Current.FindResource("T.Label"),
                FontSize = 10,
                Margin = new Thickness(0, p.Children.Count == 0 ? 0 : 8, 0, 2)
            });
            p.Children.Add(new TextBlock
            {
                Text = text,
                Style = (Style)Application.Current.FindResource(style),
                FontSize = style == "T.Mono" ? 11 : 12,
                TextWrapping = TextWrapping.Wrap
            });
        }
    }
}

using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using Vigie.Core;

namespace Vigie.Views.Pages
{
    public partial class ArsenalPage : UserControl
    {
        private sealed class Cat
        {
            public string Name { get; set; }
            public int Count { get; set; }
        }

        public ArsenalPage()
        {
            InitializeComponent();
            var all = ActionCatalog.All;
            Sub.Text = all.Count + " commandes éprouvées, expliquées et classées. Chaque exécution est tracée dans la Boîte noire.";
            var cats = new List<Cat> { new Cat { Name = "Toutes", Count = all.Count } };
            cats.AddRange(all.GroupBy(a => a.Category).Select(g => new Cat { Name = g.Key, Count = g.Count() }));
            Categories.ItemsSource = cats;
            Categories.SelectedIndex = 0;
        }

        private void OnFilter(object s, RoutedEventArgs e)
        {
            var cat = (Categories.SelectedItem as Cat)?.Name;
            var q = Search.Text.Trim();
            SearchHint.Visibility = Search.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            IEnumerable<ToolAction> r = ActionCatalog.All;
            if (cat != null && cat != "Toutes") r = r.Where(a => a.Category == cat);
            if (q.Length > 0)
                r = r.Where(a => a.Title.IndexOf(q, StringComparison.CurrentCultureIgnoreCase) >= 0 ||
                                 a.Desc.IndexOf(q, StringComparison.CurrentCultureIgnoreCase) >= 0 ||
                                 a.Script.IndexOf(q, StringComparison.CurrentCultureIgnoreCase) >= 0);
            List.ItemsSource = r.ToList();
        }

        private void OnRun(object s, RoutedEventArgs e) => _ = ActionRunner.Execute((ToolAction)((Button)s).Tag);

        private void OnInfoLoaded(object s, RoutedEventArgs e)
        {
            var el = (FrameworkElement)s;
            if (el.DataContext is ToolAction a) el.ToolTip = ActionTip.Build(a);
        }
    }
}

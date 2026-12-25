using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using Vigie.Core;

namespace Vigie.Views.Pages
{
    public partial class ArsenalPage : UserControl
    {
        private const string Featured = "Essentiels";
        private const string Everything = "Toutes";

        private sealed class Cat
        {
            public string Name { get; set; }
            public string Glyph { get; set; }
            public int Count { get; set; }
        }

        public static readonly DependencyProperty TileColumnsProperty =
            DependencyProperty.Register(nameof(TileColumns), typeof(int), typeof(ArsenalPage), new PropertyMetadata(4));

        public int TileColumns
        {
            get => (int)GetValue(TileColumnsProperty);
            set => SetValue(TileColumnsProperty, value);
        }

        public ArsenalPage()
        {
            InitializeComponent();
            var all = ActionCatalog.All;
            Sub.Text = all.Count + " outils et commandes expliqués. Chaque exécution est tracée dans la Boîte noire. Cliquez sur une ligne pour voir sa commande.";

            var essentials = ActionCatalog.Essentials;
            TopTitle.Text = essentials[0].Name;
            Top.ItemsSource = essentials[0].Items;
            Others.ItemsSource = essentials.Skip(1).ToList();

            var cats = new List<Cat>
            {
                new Cat { Name = Featured, Glyph = "", Count = essentials.Sum(g => g.Items.Count) },
                new Cat { Name = Everything, Glyph = "", Count = all.Count }
            };
            cats.AddRange(ActionCatalog.Categories.Select(c => new Cat { Name = c.Name, Glyph = c.Glyph, Count = all.Count(a => a.Category == c.Name) }));
            Categories.ItemsSource = cats;
            Categories.SelectedIndex = 0;
        }

        private void OnFilter(object s, RoutedEventArgs e)
        {
            var cat = (Categories.SelectedItem as Cat)?.Name;
            var q = Search.Text.Trim();
            SearchHint.Visibility = Search.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;

            // Une recherche part toujours de tout le catalogue depuis les Essentiels : on y cherche ce qui n'y est pas.
            var scoped = cat != null && cat != Featured && cat != Everything;
            IEnumerable<ToolAction> r = ActionCatalog.All;
            if (scoped)
            {
                r = r.Where(a => a.Category == cat);
            }
            var words = q.Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
            if (words.Length > 0)
            {
                r = r.Where(a => words.All(w => Matches(a, w)));
            }
            var found = r.ToList();

            var tiles = cat == Featured && words.Length == 0;
            Essentials.Visibility = tiles ? Visibility.Visible : Visibility.Collapsed;
            List.Visibility = !tiles && found.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            Empty.Visibility = !tiles && found.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            if (tiles)
            {
                return;
            }

            EmptyText.Text = "Rien ne correspond à « " + q + " »" + (scoped ? " dans " + cat + "." : ".");
            var view = new ListCollectionView(found);
            if (!scoped)
            {
                view.GroupDescriptions.Add(new PropertyGroupDescription(nameof(ToolAction.Category)));
            }
            List.ItemsSource = view;
        }

        // Comme la palette : sans tenir compte des accents ni de la casse.
        private static bool Matches(ToolAction a, string word) =>
            Has(a.Title, word) || Has(a.Desc, word) || Has(a.Script, word) || Has(a.Category, word);

        private static bool Has(string text, string word) =>
            CultureInfo.CurrentCulture.CompareInfo.IndexOf(text, word, CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace) >= 0;

        private void OnEssentialsSize(object s, SizeChangedEventArgs e) =>
            TileColumns = Math.Max(2, Math.Min(4, (int)(e.NewSize.Width / 235)));

        private async void OnRun(object s, RoutedEventArgs e)
        {
            await ActionRunner.Execute((ToolAction)((Button)s).Tag);
        }

        private void OnInfoLoaded(object s, RoutedEventArgs e)
        {
            var el = (FrameworkElement)s;
            if (el.DataContext is ToolAction a)
            {
                el.ToolTip = ActionTip.Build(a);
            }
        }
    }
}

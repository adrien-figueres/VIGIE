using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Microsoft.Win32;
using Vigie.Core;

namespace Vigie.Views.Pages
{
    public partial class ReportPage : UserControl, IPage
    {
        private const int PreviewRows = 12;

        private readonly DispatcherTimer _debounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(350) };
        private ReportDoc _doc;
        private int _gen;

        public ReportPage()
        {
            InitializeComponent();
            _debounce.Tick += (s, e) => { _debounce.Stop(); _ = Rebuild(); };
        }

        public void OnEnter()
        {
            var runs = Runbooks.Snapshot().Count;
            CTriage.Content = "Diagnostics effectués (" + runs + ")";
            var audit = SecurityAudit.Last;
            CSecurity.IsEnabled = audit != null;
            CSecurity.Content = audit != null ? "Audit de sécurité (score " + audit.Score + ")" : "Audit de sécurité (pas encore lancé)";
            GhostNote.Text = Settings.Current.Ghost
                ? "Mode Fantôme actif : la fiche est le seul fichier que Vigie écrira, à l'emplacement que vous choisissez."
                : "La fiche est écrite uniquement à l'emplacement que vous choisissez. Y compris en mode Fantôme, c'est la seule écriture autorisée.";
            _ = Rebuild();
        }

        public void OnLeave() => _debounce.Stop();

        private void OnChange(object s, RoutedEventArgs e)
        {
            _debounce.Stop();
            _debounce.Start();
        }

        private ReportOptions Options() => new ReportOptions
        {
            Technician = Tech.Text, Client = Client.Text, Ticket = Ticket.Text, Notes = Notes.Text,
            Machine = CMachine.IsChecked == true, Health = CHealth.IsChecked == true, Triage = CTriage.IsChecked == true,
            Security = CSecurity.IsChecked == true && SecurityAudit.Last != null,
            Actions = CActions.IsChecked == true, Software = CSoftware.IsChecked == true
        };

        private async Task Rebuild()
        {
            var gen = ++_gen;
            PreviewHead.Text = "APERÇU · préparation…";
            ReportDoc d;
            try { d = await ReportBuilder.Build(Options()); }
            catch (Exception ex)
            {
                PreviewHead.Text = "APERÇU · impossible : " + ex.Message;
                return;
            }
            if (gen != _gen) return;
            _doc = d;
            Render(d);
        }

        private TextBlock T(string text, string style, double size = 0, double top = 0)
        {
            var t = new TextBlock { Text = text ?? "", Style = (Style)FindResource(style), Margin = new Thickness(0, top, 0, 0), TextWrapping = TextWrapping.Wrap };
            if (size > 0) t.FontSize = size;
            return t;
        }

        // L'aperçu reprend la structure de la fiche sans WebBrowser : l'IE embarqué rendrait mal le CSS et imposerait un moteur de plus.
        private void Render(ReportDoc d)
        {
            Preview.Children.Clear();
            PreviewHead.Text = "APERÇU · " + d.Sections.Count + " section(s), mise en page finale dans le fichier";
            var o = d.Options;
            Preview.Children.Add(T("Fiche d'intervention", "T.Page", 22));
            Preview.Children.Add(T(d.Host + " · " + d.Time.ToString("dd/MM/yyyy HH:mm"), "T.Sub", 12));
            var meta = new[] { ("Technicien", o.Technician), ("Client ou service", o.Client), ("Ticket", o.Ticket) }.Where(x => !string.IsNullOrWhiteSpace(x.Item2)).ToList();
            if (meta.Count > 0) Preview.Children.Add(T(string.Join("  ·  ", meta.Select(x => x.Item1 + " : " + x.Item2)), "T.Body", 12.5, 6));
            if (!string.IsNullOrWhiteSpace(o.Notes)) Preview.Children.Add(T(o.Notes.Trim(), "T.Body", 12.5, 6));

            foreach (var s in d.Sections)
            {
                Preview.Children.Add(T(s.Title, "T.H2", 0, 16));
                if (!string.IsNullOrEmpty(s.Intro)) Preview.Children.Add(T(s.Intro, "T.Sub", 12, 2));
                if (s.Facts.Count > 0) Preview.Children.Add(Facts(s));
                foreach (var t in s.Tables) AddTable(t);
            }
        }

        private Grid Facts(ReportSection s)
        {
            var g = new Grid { Margin = new Thickness(0, 4, 0, 0) };
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(150) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            for (var i = 0; i < s.Facts.Count; i++)
            {
                g.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                var k = T(s.Facts[i].Key, "T.Sub", 12);
                var v = T(s.Facts[i].Value, "T.Body", 12);
                Grid.SetRow(k, i);
                Grid.SetRow(v, i);
                Grid.SetColumn(v, 1);
                g.Children.Add(k);
                g.Children.Add(v);
            }
            return g;
        }

        private void AddTable(ReportTable t)
        {
            if (!string.IsNullOrEmpty(t.Title)) Preview.Children.Add(T(t.Title, "T.Body", 12, 8));
            var g = new Grid { Margin = new Thickness(0, 4, 0, 0) };
            foreach (var h in t.Head)
                g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(h == "Sortie" || h == "Constat" || h == "Détail" ? 3 : 1, GridUnitType.Star) });
            g.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            for (var c = 0; c < t.Head.Length; c++)
            {
                var h = T(t.Head[c], "T.Label", 10.5);
                h.Margin = new Thickness(0, 0, 8, 3);
                Grid.SetColumn(h, c);
                g.Children.Add(h);
            }
            var rows = t.Rows.Take(PreviewRows).ToList();
            for (var r = 0; r < rows.Count; r++)
            {
                g.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                for (var c = 0; c < rows[r].Length && c < t.Head.Length; c++)
                {
                    var text = rows[r][c] ?? "";
                    if (text.Length > 220) text = text.Substring(0, 220) + "…";
                    var cell = T(text, "T.Body", 11.5);
                    cell.Margin = new Thickness(0, 0, 8, 3);
                    Grid.SetRow(cell, r + 1);
                    Grid.SetColumn(cell, c);
                    g.Children.Add(cell);
                }
            }
            Preview.Children.Add(g);
            if (t.Rows.Count > rows.Count) Preview.Children.Add(T("… " + (t.Rows.Count - rows.Count) + " ligne(s) de plus dans le fichier.", "T.Sub", 11.5));
        }

        private async void OnSave(object s, RoutedEventArgs e)
        {
            await Rebuild();
            if (_doc == null) return;
            var dlg = new SaveFileDialog
            {
                Title = "Enregistrer la fiche d'intervention",
                Filter = "Page HTML (*.html)|*.html",
                DefaultExt = ".html",
                AddExtension = true,
                OverwritePrompt = true,
                FileName = ReportBuilder.SuggestedName(_doc)
            };
            if (dlg.ShowDialog(Window.GetWindow(this)) != true) return;

            try { File.WriteAllText(dlg.FileName, ReportBuilder.ToHtml(_doc), new UTF8Encoding(true)); }
            catch (Exception ex)
            {
                Toast.Show("Écriture impossible : " + ex.Message, ToastKind.Error);
                return;
            }
            Journal.Note("Fiche d'intervention enregistrée", dlg.FileName, JournalLevel.Success);
            if (!await Dlg.Confirm("Fiche enregistrée", dlg.FileName + "\n\nL'ouvrir maintenant ?", "Ouvrir", Risk.Safe)) return;
            try { Process.Start(new ProcessStartInfo(dlg.FileName) { UseShellExecute = true }); }
            catch (Exception ex) { Toast.Show("Impossible d'ouvrir : " + ex.Message, ToastKind.Warn); }
        }
    }
}

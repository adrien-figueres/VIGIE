using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using Vigie.Core;
using Vigie.Core.Sched;
using static Vigie.Views.Pages.PanelKit;

namespace Vigie.Views.Pages
{
    /// <summary>
    /// Planificateur de tâches de Windows : modèles prêts à l'emploi, liste et éditeur, et tâches qui lancent un travail de Vigie
    /// sans fenêtre. L'affichage revient toujours de Windows après un geste, jamais du geste lui-même.
    /// </summary>
    public partial class SchedulePage : UserControl, IPage
    {
        private List<TaskRow> _rows = new List<TaskRow>();
        private bool _loaded, _busy;
        private SchedEditor _editor;

        public SchedulePage()
        {
            InitializeComponent();
            AdminBanner.Visibility = Elevation.IsAdmin ? Visibility.Collapsed : Visibility.Visible;
            BuildTemplates();
            ShowHint();
            Inner.SelectionChanged += (s, e) =>
            {
                if (e.Source == Inner && Inner.SelectedItem == HistoryTab)
                {
                    LoadHistory();
                }
            };
        }

        public void OnEnter()
        {
            if (!_loaded)
            {
                _ = Reload();
                // Banc d'essai : --tab=taches, --tab=historique ou --tab=modele:<id> (éditeur prérempli).
                var sub = Environment.GetCommandLineArgs().FirstOrDefault(a => a.StartsWith("--tab=", StringComparison.Ordinal))?.Substring(6);
                if (sub == "taches")
                {
                    Inner.SelectedItem = TasksTab;
                }
                else if (sub == "historique")
                {
                    Inner.SelectedItem = HistoryTab;
                }
                else if (sub != null && sub.StartsWith("modele:", StringComparison.Ordinal) && SchedTemplates.Find(sub.Substring(7)) is SchedTemplate t)
                {
                    OpenEditor(t.NewSpec(), t, "Nouvelle tâche · " + t.Title);
                }
            }
            LoadHistory();
        }

        public void OnLeave() { }

        // ---------- Modèles ----------

        private void BuildTemplates()
        {
            foreach (var group in SchedTemplates.Groups)
            {
                var head = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 14, 0, 6) };
                head.Children.Add(new TextBlock { Text = group, Style = Style("T.H2") });
                if (group == "Vigie")
                {
                    head.Children.Add(new TextBlock { Text = "Vigie.exe travaille sans fenêtre puis se ferme ; résultat dans l'onglet Historique Vigie.", Style = Style("T.Sub"), FontSize = 11.5, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(10, 0, 0, 2) });
                }
                TemplateGroups.Children.Add(head);
                var wrap = new UniformGrid { Columns = 4 };
                foreach (var t in SchedTemplates.All.Where(x => x.Group == group))
                {
                    wrap.Children.Add(TemplateCard(t));
                }
                TemplateGroups.Children.Add(wrap);
            }
        }

        private UIElement TemplateCard(SchedTemplate t)
        {
            var title = new StackPanel { Orientation = Orientation.Horizontal };
            title.Children.Add(new TextBlock { Text = t.Glyph, Style = Style("T.Icon"), FontSize = 16, Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center, Foreground = (Brush)FindResource("B.Accent") });
            title.Children.Add(new TextBlock { Text = t.Title, Style = Style("T.Body"), FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis });
            if (t.NeedsAdmin)
            {
                title.Children.Add(new Visual.AdminMark { Margin = new Thickness(6, 0, 0, 0) });
            }
            var body = new StackPanel();
            body.Children.Add(title);
            body.Children.Add(new TextBlock { Text = t.Desc, Style = Style("T.Sub"), FontSize = 11.5, TextWrapping = TextWrapping.Wrap, TextTrimming = TextTrimming.CharacterEllipsis, MaxHeight = 48, Margin = new Thickness(0, 4, 0, 0) });
            var b = new Button
            {
                Style = Style("Btn"),
                Content = body,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                VerticalContentAlignment = VerticalAlignment.Top,
                Padding = new Thickness(12, 10, 12, 10),
                Margin = new Thickness(0, 0, 8, 8),
                MinHeight = 86,
                ToolTip = t.Desc + (t.Warning != null ? "\n\n" + t.Warning : "")
            };
            b.Click += (s, e) =>
            {
                OpenEditor(t.NewSpec(), t, "Nouvelle tâche · " + t.Title);
            };
            return b;
        }

        // ---------- Liste ----------

        private async Task Reload(string select = null)
        {
            if (_busy)
            {
                return;
            }
            _busy = true;
            Status.Text = "Lecture du Planificateur de tâches…";
            try
            {
                var (rows, denied) = await Scheduler.List();
                _rows = rows;
                _loaded = true;
                var vigie = rows.Count(r => r.IsVigie);
                var next = rows.Where(r => !r.IsMicrosoft && r.Enabled && r.NextRun.HasValue).OrderBy(r => r.NextRun).FirstOrDefault();
                Status.Text = rows.Count + " tâches, dont " + vigie + " créée(s) par Vigie"
                    + (denied > 0 ? ", " + denied + " illisible(s) sans élévation" : "")
                    + (next != null ? ". Prochaine hors Windows : « " + (next.Name.Length > 40 ? next.Name.Substring(0, 39) + "…" : next.Name) + " », " + next.NextRunText + "." : ".");
            }
            catch (Exception ex)
            {
                Status.Text = "Planificateur indisponible : " + Scheduler.Explain(ex);
                TasksEmpty.Text = "Le service Planificateur de tâches ne répond pas.";
                TasksEmpty.Visibility = Visibility.Visible;
                return;
            }
            finally
            {
                _busy = false;
            }
            var keep = select ?? (TaskGrid.SelectedItem as TaskRow)?.Path;
            ApplyFilter();
            if (keep != null)
            {
                var row = TaskGrid.Items.OfType<TaskRow>().FirstOrDefault(r => r.Path.Equals(keep, StringComparison.OrdinalIgnoreCase));
                if (row == null && select != null)
                {
                    // La tâche enregistrée peut être masquée par le filtre : on l'élargit plutôt que de la perdre de vue.
                    FOrigin.SelectedIndex = 3;
                    row = TaskGrid.Items.OfType<TaskRow>().FirstOrDefault(r => r.Path.Equals(keep, StringComparison.OrdinalIgnoreCase));
                }
                if (row != null)
                {
                    TaskGrid.SelectedItem = row;
                    TaskGrid.ScrollIntoView(row);
                }
            }
        }

        private void OnReload(object s, RoutedEventArgs e)
        {
            _ = Reload();
            LoadHistory();
        }

        private void OnFilter(object s, RoutedEventArgs e)
        {
            if (IsLoaded)
            {
                ApplyFilter();
            }
        }

        private void ApplyFilter()
        {
            var q = Search.Text.Trim();
            IEnumerable<TaskRow> list = _rows;
            switch (FOrigin.SelectedIndex)
            {
                case 0:
                    list = list.Where(r => !r.IsMicrosoft);
                    break;
                case 1:
                    list = list.Where(r => r.IsVigie);
                    break;
                case 2:
                    list = list.Where(r => r.IsMicrosoft);
                    break;
            }
            if (q.Length > 0)
            {
                list = list.Where(r => r.Path.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0 || r.ActionText.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0
                    || (r.Spec?.Description ?? "").IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0);
            }
            var shown = list.OrderBy(r => r.IsMicrosoft).ThenBy(r => r.Folder, StringComparer.OrdinalIgnoreCase).ThenBy(r => r.Name, StringComparer.OrdinalIgnoreCase).ToList();
            TaskGrid.ItemsSource = shown;
            TaskCount.Text = shown.Count + " tâche(s) affichée(s) sur " + _rows.Count;
            TasksEmpty.Visibility = shown.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            TasksEmpty.Text = q.Length > 0 ? "Aucune tâche ne correspond à la recherche."
                : FOrigin.SelectedIndex == 1 ? "Aucune tâche créée par Vigie. Partez d'un modèle, dans l'onglet Modèles."
                : "Aucune tâche dans cette catégorie.";
            UpdateButtons();
        }

        private TaskRow Current => TaskGrid.SelectedItem as TaskRow;

        private void UpdateButtons()
        {
            var r = Current;
            RunBtn.IsEnabled = r != null && r.State != 4;
            StopBtn.IsEnabled = r != null && r.State == 4;
            ToggleBtn.IsEnabled = r != null;
            ToggleBtn.Content = r != null && !r.Enabled ? "Activer" : "Désactiver";
            ExportBtn.IsEnabled = r?.Xml != null;
            DeleteBtn.IsEnabled = r != null;
        }

        private void OnTaskSelected(object s, SelectionChangedEventArgs e)
        {
            UpdateButtons();
            if (_editor != null)
            {
                return;
            }
            if (Current is TaskRow r)
            {
                ShowDetail(r);
            }
            else
            {
                ShowHint();
            }
        }

        private void OnTaskDouble(object s, MouseButtonEventArgs e)
        {
            if (Current is TaskRow r && _editor == null && r.Xml != null && (e.OriginalSource as DependencyObject)?.GetType().Name != "DataGridColumnHeader")
            {
                Edit(r);
            }
        }

        // ---------- Panneau de droite ----------

        private void ShowHint()
        {
            var p = new StackPanel { Margin = new Thickness(0, 0, 10, 0) };
            p.Children.Add(Head("Sélectionnez une tâche"));
            p.Children.Add(Note("Le détail, les avertissements de sécurité et la modification apparaissent ici. Une nouvelle tâche part d'un modèle ou du bouton « Nouvelle tâche »."));
            p.Children.Add(Note("Bon à savoir", "T.Label", 14));
            p.Children.Add(Note("• Une tâche tourne même Vigie fermé : c'est Windows qui la lance.\n• Une action d'alimentation (arrêt, veille) ne rattrape jamais une heure manquée, sinon le PC s'éteindrait aussitôt rallumé.\n• Une tâche élevée ou SYSTEM dont le programme est modifiable sans droits administrateur est signalée : c'est une porte d'élévation classique.", "T.Sub", 4));
            Side.Content = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = p };
        }

        private void ShowDetail(TaskRow r)
        {
            var t = r.Spec;
            var p = new StackPanel { Margin = new Thickness(0, 0, 10, 0) };
            p.Children.Add(Head(r.Name));
            p.Children.Add(Note(r.Folder + " · " + r.Origin));
            if (t.Description.Length > 0)
            {
                p.Children.Add(Note(t.Description, "T.Body", 8));
            }

            p.Children.Add(Row("État", r.StateText + (r.Enabled ? "" : " (désactivée)")));
            p.Children.Add(Row("Prochaine", r.NextRunText));
            p.Children.Add(Row("Dernière", r.LastRunText + (r.LastRun.HasValue ? " · " + r.ResultText : "")));
            p.Children.Add(Row("Compte", t.RunAsText));
            if (t.Author.Length > 0)
            {
                p.Children.Add(Row("Auteur", t.Author));
            }

            p.Children.Add(Note("QUAND", "T.Label", 12));
            if (t.Triggers.Count == 0 && !t.TriggersLocked)
            {
                p.Children.Add(Note("Aucun déclencheur : la tâche ne part qu'à la demande.", "T.Body", 2));
            }
            foreach (var tr in t.Triggers)
            {
                p.Children.Add(Note("• " + tr.Describe(), "T.Body", 2));
            }

            p.Children.Add(Note("ACTION", "T.Label", 12));
            foreach (var a in t.Actions)
            {
                if (VigieJobs.JobOf(a) is string job)
                {
                    p.Children.Add(Note("Vigie : " + VigieJobs.Title(job) + (a.Args.Contains(VigieJobs.NotifyArg) ? ", avec notification" : ""), "T.Body", 2));
                }
                p.Children.Add(Mono(a.Describe()));
                if (SchedTemplates.DecodePs(a) is string script)
                {
                    p.Children.Add(Note("Script PowerShell transmis encodé :", "T.Label", 4));
                    p.Children.Add(Mono(script));
                }
            }
            if (t.LockedNote.Length > 0)
            {
                p.Children.Add(Card("Parties particulières", t.LockedNote));
            }

            var warn = new StackPanel { Margin = new Thickness(0, 8, 0, 0) };
            p.Children.Add(warn);
            _ = Checks(r, warn);

            var edit = Knob("Modifier", (s, e) => Edit(r), "Btn.Primary");
            edit.IsEnabled = r.Xml != null && !t.NeedsPassword;
            if (t.NeedsPassword)
            {
                edit.ToolTip = "Tâche à mot de passe mémorisé : à modifier dans la console Windows.";
            }
            var copy = Knob("Dupliquer", (s, e) => Duplicate(r));
            copy.IsEnabled = r.Xml != null && !t.NeedsPassword;
            p.Children.Add(Buttons(edit, copy));
            Side.Content = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = p };
        }

        private static TextBox Mono(string text) => new TextBox
        {
            Text = text,
            IsReadOnly = true,
            TextWrapping = TextWrapping.Wrap,
            FontFamily = (FontFamily)Application.Current.FindResource("FontMono"),
            FontSize = 11.5,
            Padding = new Thickness(6, 4, 6, 4),
            Margin = new Thickness(0, 3, 0, 0),
            MaxHeight = 160,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto
        };

        /// <summary>Contrôles lus sur le disque : programme absent, Vigie déplacé, et surtout programme d'une tâche élevée modifiable sans droits.</summary>
        private async Task Checks(TaskRow r, StackPanel into)
        {
            var t = r.Spec;
            var elevated = t.RunAs == RunAs.System || t.RunAs == RunAs.UserElevated;
            var found = await Task.Run(() =>
            {
                var l = new List<(string title, string text, string soft)>();
                foreach (var a in t.Actions)
                {
                    if (VigieJobs.JobOf(a) != null && VigieJobs.Elsewhere(a))
                    {
                        l.Add(("Lance un autre Vigie.exe", "Cette tâche vise " + a.Program + ". Modifier puis Enregistrer la repointe vers ce Vigie.", "B.WarnSoft"));
                    }
                    var exe = Resolve(a.Program);
                    if (exe == null)
                    {
                        continue;
                    }
                    if (!File.Exists(exe))
                    {
                        l.Add(("Programme introuvable", exe + " n'existe pas : la tâche échouera.", "B.WarnSoft"));
                        continue;
                    }
                    if (!elevated)
                    {
                        continue;
                    }
                    var writers = Elevation.WritersOf(exe);
                    if (writers.Count > 0)
                    {
                        l.Add(("Porte d'élévation", "La tâche tourne avec les droits " + (t.RunAs == RunAs.System ? "SYSTEM" : "administrateur") + ", mais " + exe + " ou son dossier est modifiable par : " + string.Join(", ", writers) + ". Un programme lancé par ce compte pourrait le remplacer et obtenir ces droits.", "B.BadSoft"));
                    }
                }
                return l;
            });
            if (!ReferenceEquals(r, Current) || _editor != null)
            {
                return;
            }
            foreach (var (title, text, soft) in found)
            {
                into.Children.Add(Card(title, text, soft));
            }
        }

        /// <summary>Chemin réel du programme : variables développées, nom seul cherché dans System32 comme le ferait le Planificateur pour les outils du système.</summary>
        internal static string Resolve(string program)
        {
            var p = Environment.ExpandEnvironmentVariables((program ?? "").Trim().Trim('"'));
            if (p.Length == 0 || p.IndexOfAny(Path.GetInvalidPathChars()) >= 0)
            {
                return null;
            }
            try
            {
                if (Path.IsPathRooted(p))
                {
                    return Path.GetFullPath(p);
                }
                var sys = Path.Combine(Environment.SystemDirectory, p);
                if (File.Exists(sys))
                {
                    return sys;
                }
                if (File.Exists(sys + ".exe"))
                {
                    return sys + ".exe";
                }
                return null;
            }
            catch (Exception ex) when (ex is ArgumentException || ex is NotSupportedException || ex is PathTooLongException)
            {
                return null;
            }
        }

        // ---------- Édition ----------

        private void OnNew(object s, RoutedEventArgs e)
        {
            var t = new TaskSpec { Description = "" };
            t.Triggers.Add(new TrigSpec { Kind = TrigKind.Once });
            t.Actions.Add(new ActSpec());
            OpenEditor(t, null, "Nouvelle tâche");
        }

        private void Edit(TaskRow r)
        {
            if (r.Xml == null || r.Spec.NeedsPassword)
            {
                return;
            }
            OpenEditor(SchedXml.Parse(r.Xml, r.Path), null, "Modifier « " + r.Name + " »");
        }

        private void Duplicate(TaskRow r)
        {
            var t = SchedXml.Parse(r.Xml, r.Path);
            t.Name = r.Name + " (copie)";
            if (r.IsMicrosoft)
            {
                t.Folder = SchedText.VigieFolder;
            }
            t.Duplicate = true;
            OpenEditor(t, null, "Copie de « " + r.Name + " »");
        }

        private void OpenEditor(TaskSpec t, SchedTemplate tpl, string heading)
        {
            if (_editor != null)
            {
                return;
            }
            _editor = new SchedEditor(t, tpl, heading, Save, CloseEditor);
            Side.Content = _editor;
            TaskGrid.IsEnabled = false;
            Inner.SelectedItem = TasksTab;
        }

        private void CloseEditor()
        {
            _editor = null;
            TaskGrid.IsEnabled = true;
            if (Current is TaskRow r)
            {
                ShowDetail(r);
            }
            else
            {
                ShowHint();
            }
        }

        private async Task<bool> Save(TaskSpec t, string payload)
        {
            if (SchedText.Check(t) is string err)
            {
                Toast.Show(err, ToastKind.Warn);
                return false;
            }
            var exists = _rows.FirstOrDefault(r => r.Path.Equals(t.Path, StringComparison.OrdinalIgnoreCase));
            if (exists != null && (t.IsNew || t.Duplicate)
                && !await Dlg.Confirm("Remplacer la tâche ?", "Une tâche « " + t.Name + " » existe déjà dans " + t.Folder + ". L'enregistrer la remplacera.", "Remplacer", Risk.Danger))
            {
                return false;
            }
            if (!t.RunAsLocked && t.NeedsAdmin && !Elevation.IsAdmin)
            {
                if (await Dlg.Confirm("Droits administrateur requis", "Windows refuse sans élévation : " + (t.RunAs != RunAs.User ? "compte « " + SchedXml.RunAsLabel(t.RunAs) + " »" : "déclencheur au démarrage du PC") + ".\n\nRelancer Vigie en administrateur ? La saisie en cours sera perdue.", "Relancer", Risk.Caution))
                {
                    Elevation.Relaunch(Nav.CurrentId);
                }
                return false;
            }
            if (!await SafeToElevate(t, payload))
            {
                return false;
            }
            try
            {
                var path = await Scheduler.Register(t);
                Journal.Note("Tâche planifiée enregistrée : " + path,
                    string.Join("\n", t.Triggers.Select(x => "Quand : " + x.Describe())) + "\n" + string.Join("\n", t.Actions.Select(a => "Action : " + a.Describe())) + "\nCompte : " + (t.RunAsLocked ? t.RunAsText : SchedXml.RunAsLabel(t.RunAs)),
                    JournalLevel.Success);
                Toast.Show("Tâche « " + t.Name + " » enregistrée.", ToastKind.Success);
                CloseEditor();
                await Reload(path);
                return true;
            }
            catch (Exception ex)
            {
                var why = Scheduler.Explain(ex);
                Journal.Note("Échec d'enregistrement de la tâche " + t.Path, why, JournalLevel.Error);
                Toast.Show(why, ToastKind.Error);
                return false;
            }
        }

        /// <summary>
        /// Une tâche élevée qui lance un fichier modifiable sans droits administrateur donne ces droits à quiconque le remplace.
        /// Refusé pour Vigie, qui sait ce qu'il en est ; confirmé en rouge pour le reste.
        /// </summary>
        private static async Task<bool> SafeToElevate(TaskSpec t, string payload)
        {
            if (t.ActionsLocked || t.RunAs != RunAs.System && t.RunAs != RunAs.UserElevated)
            {
                return true;
            }
            if (t.VigieJob != null)
            {
                var w = await Task.Run(() => Elevation.ExeWriters());
                if (w.Count == 0)
                {
                    return true;
                }
                await Dlg.Confirm("Élévation refusée", "Vigie.exe ou son dossier est modifiable par : " + string.Join(", ", w) + ".\n\nUne tâche élevée qui le lance donnerait les droits administrateur à quiconque remplace l'exe. Placez Vigie dans un dossier protégé (Program Files par exemple), ou gardez la tâche sur « Mon compte, session ouverte ».", "Compris", Risk.Danger);
                return false;
            }
            var files = t.Actions.Select(a => Resolve(a.Program)).Concat(new[] { payload }).Where(f => f != null && File.Exists(f)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var risky = await Task.Run(() => files.Select(f => (f, w: Elevation.WritersOf(f))).Where(x => x.w.Count > 0).ToList());
            if (risky.Count == 0)
            {
                return true;
            }
            return await Dlg.Confirm("Porte d'élévation", string.Join("\n", risky.Select(x => x.f + " : modifiable par " + string.Join(", ", x.w)))
                + "\n\nCette tâche tournera avec les droits " + (t.RunAs == RunAs.System ? "SYSTEM" : "administrateur") + ". Un programme lancé par ces comptes pourrait remplacer le fichier et obtenir ces droits. Déplacez-le dans un dossier protégé si possible.",
                "Enregistrer quand même", Risk.Danger);
        }

        // ---------- Gestes sur la tâche choisie ----------

        private async void OnRun(object s, RoutedEventArgs e)
        {
            if (!(Current is TaskRow r))
            {
                return;
            }
            try
            {
                await Scheduler.Run(r.Path);
                Journal.Note("Tâche lancée à la demande : " + r.Path);
                Toast.Show("« " + r.Name + " » lancée.", ToastKind.Success);
            }
            catch (Exception ex)
            {
                Toast.Show(Scheduler.Explain(ex), ToastKind.Error);
                return;
            }
            await Task.Delay(1500);
            await Reload(r.Path);
            if (r.Spec.VigieJob != null)
            {
                await Task.Delay(4000);
                LoadHistory();
            }
        }

        private async void OnStop(object s, RoutedEventArgs e)
        {
            if (!(Current is TaskRow r))
            {
                return;
            }
            try
            {
                await Scheduler.Stop(r.Path);
                Journal.Note("Tâche arrêtée : " + r.Path);
            }
            catch (Exception ex)
            {
                Toast.Show(Scheduler.Explain(ex), ToastKind.Error);
                return;
            }
            await Reload(r.Path);
        }

        private async void OnToggle(object s, RoutedEventArgs e)
        {
            if (!(Current is TaskRow r))
            {
                return;
            }
            var on = !r.Enabled;
            if (!on && r.IsMicrosoft && !await Dlg.Confirm("Désactiver une tâche de Windows ?", "« " + r.Name + " » fait partie de Windows ou d'un de ses composants. La désactiver peut suspendre une maintenance (mises à jour, Defender, sauvegarde…).", "Désactiver", Risk.Caution))
            {
                return;
            }
            try
            {
                await Scheduler.SetEnabled(r.Path, on);
                Journal.Note((on ? "Tâche activée : " : "Tâche désactivée : ") + r.Path, null, JournalLevel.Success);
            }
            catch (Exception ex)
            {
                Toast.Show(Scheduler.Explain(ex), ToastKind.Error);
                return;
            }
            await Reload(r.Path);
        }

        private async void OnDelete(object s, RoutedEventArgs e)
        {
            if (!(Current is TaskRow r))
            {
                return;
            }
            var msg = "La tâche « " + r.Name + " » (" + r.Folder + ") sera supprimée du Planificateur. Exportez-la d'abord pour pouvoir la recréer.";
            if (r.IsMicrosoft)
            {
                msg += "\n\nC'est une tâche de Windows : la supprimer peut casser une fonction du système, et seule une réparation de Windows la recrée.";
            }
            if (!await Dlg.Confirm("Supprimer la tâche ?", msg, "Supprimer", Risk.Danger))
            {
                return;
            }
            try
            {
                await Scheduler.Delete(r.Path);
                Journal.Note("Tâche supprimée : " + r.Path, r.Xml, JournalLevel.Success);
                Toast.Show("Tâche supprimée.", ToastKind.Success);
            }
            catch (Exception ex)
            {
                Toast.Show(Scheduler.Explain(ex), ToastKind.Error);
                return;
            }
            await Reload();
        }

        private void OnExport(object s, RoutedEventArgs e)
        {
            if (!(Current is TaskRow r) || r.Xml == null)
            {
                return;
            }
            var name = new string(r.Name.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c).ToArray());
            var dlg = new Microsoft.Win32.SaveFileDialog { FileName = name + ".xml", Filter = "Tâche planifiée (*.xml)|*.xml", Title = "Exporter la tâche" };
            if (dlg.ShowDialog() != true)
            {
                return;
            }
            try
            {
                // Encodage attendu par la console Windows à l'import : UTF-16, déclaration comprise.
                var xml = r.Xml.TrimStart().StartsWith("<?xml", StringComparison.Ordinal) ? r.Xml : "<?xml version=\"1.0\" encoding=\"UTF-16\"?>\r\n" + r.Xml;
                File.WriteAllText(dlg.FileName, xml, Encoding.Unicode);
                Toast.Show("Tâche exportée.", ToastKind.Success);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                Toast.Show("Export impossible : " + ex.Message, ToastKind.Error);
            }
        }

        // ---------- Historique ----------

        private void LoadHistory()
        {
            var runs = VigieJobs.History();
            RunGrid.ItemsSource = runs;
            RunsEmpty.Visibility = runs.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            RunsEmpty.Text = Settings.Writable
                ? "Aucun passage pour l'instant. Créez une tâche depuis le groupe Vigie des modèles, puis « Exécuter » pour la voir tourner."
                : "Aucun passage lisible. Si le dossier de Vigie est en lecture seule, les tâches Vigie tournent mais ne gardent aucun historique.";
            OnRunSelected(null, null);
        }

        private JobRun CurrentRun => RunGrid.SelectedItem as JobRun;

        private void OnRunSelected(object s, SelectionChangedEventArgs e)
        {
            var r = CurrentRun;
            LogBtn.IsEnabled = VigieJobs.FullPath(r?.Log) != null;
            OutputBtn.IsEnabled = VigieJobs.FullPath(r?.Output) != null;
            RunDetail.Text = r?.Summary ?? "";
        }

        private void OnOpenLog(object s, RoutedEventArgs e)
        {
            if (CurrentRun is JobRun r && r.Log != null)
            {
                VigieJobs.Open(r.Log);
            }
        }
        private void OnOpenOutput(object s, RoutedEventArgs e)
        {
            if (CurrentRun is JobRun r && r.Output != null)
            {
                VigieJobs.Open(r.Output);
            }
        }

        private void OnOpenFolder(object s, RoutedEventArgs e)
        {
            if (!Directory.Exists(VigieJobs.Dir))
            {
                Toast.Show("Aucune trace pour l'instant.", ToastKind.Info);
                return;
            }
            Process.Start(new ProcessStartInfo(Sh.Explorer, SchedText.Quote(VigieJobs.Dir)) { UseShellExecute = false });
        }

        private async void OnClearHistory(object s, RoutedEventArgs e)
        {
            if (!await Dlg.Confirm("Vider l'historique ?", "La liste des passages est effacée. Les traces et les fiches restent dans Vigie.data\\taches.", "Vider", Risk.Caution))
            {
                return;
            }
            VigieJobs.ClearHistory();
            LoadHistory();
        }

        // ---------- Divers ----------

        private void OnElevate(object s, RoutedEventArgs e)
        {
            if (!Elevation.Relaunch(Nav.CurrentId))
            {
                Toast.Show("Élévation refusée.", ToastKind.Warn);
            }
        }

        private void OnConsole(object s, RoutedEventArgs e)
        {
            try
            {
                Process.Start(new ProcessStartInfo(Sh.System32("mmc.exe"), SchedText.Quote(Sh.System32("taskschd.msc"))) { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                Toast.Show("Console indisponible : " + ex.Message, ToastKind.Warn);
            }
        }
    }
}

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using Vigie.Core;
using Vigie.Core.Sched;
using static Vigie.Views.Pages.PanelKit;

namespace Vigie.Views.Pages
{
    /// <summary>
    /// Éditeur d'une tâche planifiée. Travaille sur une copie : rien ne change dans Windows avant Enregistrer.
    /// Ce que l'éditeur ne sait pas représenter reste en lecture seule et part tel quel (voir <see cref="SchedXml"/>).
    /// </summary>
    internal sealed class SchedEditor : Grid
    {
        private static readonly string[] KindLabels = { "Une fois", "Chaque jour", "Chaque semaine", "Chaque mois", "À l'ouverture de ma session", "Au démarrage du PC (administrateur)", "Quand le PC est inactif", "Au verrouillage de ma session", "Au déverrouillage de ma session" };
        private static readonly string[] DayLetters = { "L", "M", "M", "J", "V", "S", "D" };

        private readonly TaskSpec _t;
        private readonly SchedTemplate _tpl;
        private readonly Dictionary<string, string> _vals;
        private readonly Func<TaskSpec, string, Task<bool>> _save;
        private readonly Action _cancel;
        private readonly StackPanel _body = new StackPanel { Margin = new Thickness(0, 0, 10, 0) };
        private readonly StackPanel _trigList = new StackPanel();
        private readonly StackPanel _trigForm = new StackPanel();
        private readonly StackPanel _actBox = new StackPanel();
        private readonly TextBlock _error = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 10, 0), Visibility = Visibility.Collapsed };
        private readonly List<Func<string>> _actReaders = new List<Func<string>>();
        private TextBox _name, _desc, _limit;
        private ComboBox _runAs;
        private CheckBox _enabled, _catchUp, _wake, _ac, _stopBattery, _network, _idle;
        private Button _addTrig, _saveBtn;
        private bool _raw, _saving;
        private string _payload;

        public SchedEditor(TaskSpec t, SchedTemplate tpl, string heading, Func<TaskSpec, string, Task<bool>> save, Action cancel)
        {
            _t = t.Clone();
            _tpl = tpl;
            _vals = tpl?.Defaults() ?? new Dictionary<string, string>();
            _save = save;
            _cancel = cancel;
            // Plusieurs actions : affichées, conservées, mais pas modifiables ici.
            if (!_t.ActionsLocked && _t.Actions.Count > 1)
            {
                _t.ActionsLocked = true;
            }
            if (!_t.ActionsLocked && _t.Actions.Count == 0 && tpl == null)
            {
                _t.Actions.Add(new ActSpec());
            }
            _raw = tpl == null && _t.VigieJob == null;

            RowDefinitions.Add(new RowDefinition());
            RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var scroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = _body };
            Children.Add(scroll);
            _error.SetResourceReference(TextBlock.ForegroundProperty, "B.Bad");
            var bar = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 8, 10, 0) };
            _saveBtn = new Button { Content = "Enregistrer", Style = Style("Btn.Primary"), Padding = new Thickness(14, 6, 14, 6), Margin = new Thickness(0, 0, 6, 0) };
            _saveBtn.Click += async (s, e) => await OnSave();
            var cancelBtn = new Button { Content = "Annuler", Style = Style("Btn"), Padding = new Thickness(14, 6, 14, 6) };
            cancelBtn.Click += (s, e) => _cancel();
            bar.Children.Add(_saveBtn);
            bar.Children.Add(cancelBtn);
            var foot = new StackPanel();
            foot.Children.Add(_error);
            foot.Children.Add(bar);
            SetRow(foot, 1);
            Children.Add(foot);
            Build(heading);
        }

        // ---------- Construction ----------

        private void Build(string heading)
        {
            _body.Children.Add(Head(heading));
            if (_tpl != null)
            {
                _body.Children.Add(Note(_tpl.Desc));
            }
            if (_tpl?.Warning != null)
            {
                _body.Children.Add(Spaced(Card("Attention", _tpl.Warning, "B.WarnSoft")));
            }
            if (_t.LockedNote.Length > 0)
            {
                _body.Children.Add(Spaced(Card("Parties conservées telles quelles", _t.LockedNote)));
            }

            Section("NOM");
            _name = new TextBox { Text = _t.Name, Padding = new Thickness(6, 4, 6, 4), IsReadOnly = !_t.IsNew && !_t.Duplicate, ToolTip = _t.IsNew || _t.Duplicate ? null : "Pour renommer : Dupliquer, puis supprimer l'ancienne." };
            _body.Children.Add(_name);
            _body.Children.Add(Note("Dossier du Planificateur : " + _t.Folder.TrimEnd('\\') + (_t.Folder.TrimEnd('\\').Length == 0 ? "\\" : ""), "T.Label", 2));
            Section("DESCRIPTION");
            _desc = new TextBox { Text = _t.Description, Padding = new Thickness(6, 4, 6, 4), TextWrapping = TextWrapping.Wrap, AcceptsReturn = false, MaxHeight = 64, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
            _body.Children.Add(_desc);

            Section("QUAND");
            _body.Children.Add(_trigList);
            _addTrig = new Button { Content = "+ Ajouter un déclencheur", Style = Style("Btn.Ghost"), HorizontalAlignment = HorizontalAlignment.Left, Padding = new Thickness(8, 4, 8, 4), Margin = new Thickness(0, 4, 0, 0) };
            _addTrig.Click += (s, e) => TrigForm(new TrigSpec(), -1);
            _body.Children.Add(_addTrig);
            _body.Children.Add(_trigForm);
            ShowTriggers();

            Section("ACTION");
            _body.Children.Add(_actBox);
            Actions();

            Section("COMPTE");
            if (_t.RunAsLocked)
            {
                _body.Children.Add(Note(_t.RunAsText + " : conservé tel quel.", "T.Body", 0));
            }
            else
            {
                _runAs = new ComboBox { DisplayMemberPath = "Label", SelectedValuePath = "Key" };
                RunAsChoices();
                _runAs.SelectionChanged += (s, e) => RunAsNote();
                _body.Children.Add(_runAs);
                _body.Children.Add(_runAsNote);
                RunAsNote();
            }

            Section("CONDITIONS ET RÉGLAGES");
            _enabled = Toggle("Tâche active", _t.Enabled);
            _catchUp = Toggle("Rattraper une exécution manquée (PC éteint ou en veille à l'heure prévue)", _t.StartWhenAvailable);
            if (_tpl?.Group == "Alimentation")
            {
                _body.Children.Add(Note("Déconseillé pour une action d'alimentation : le PC s'arrêterait aussitôt rallumé.", "T.Label", 0));
            }
            _wake = Toggle("Sortir le PC de veille pour l'exécuter", _t.WakeToRun);
            _ac = Toggle("Seulement sur secteur", _t.AcOnly);
            _stopBattery = Toggle("Arrêter si le PC passe sur batterie", _t.StopOnBattery);
            _network = Toggle("Seulement si une connexion réseau est disponible", _t.NetworkOnly);
            _idle = Toggle("Seulement si le PC est inactif", _t.IdleOnly);
            var g = new Grid { Margin = new Thickness(0, 8, 0, 0) };
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(90) });
            g.Children.Add(new TextBlock { Text = "Arrêter la tâche au bout de", Style = Style("T.Body"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) });
            _limit = new TextBox { Text = _t.TimeLimit.HasValue ? SchedText.Span(_t.TimeLimit.Value) : "", Padding = new Thickness(6, 3, 6, 3), ToolTip = "30 min, 2 h, 3 j… Vide : jamais." };
            SetColumn(_limit, 1);
            g.Children.Add(_limit);
            _body.Children.Add(g);
        }

        private static FrameworkElement Spaced(FrameworkElement e)
        {
            e.Margin = new Thickness(0, 8, 0, 0);
            return e;
        }

        private void Section(string title) => _body.Children.Add(new TextBlock { Text = title, Style = Style("T.Label"), Margin = new Thickness(0, 12, 0, 4) });

        private CheckBox Toggle(string text, bool on)
        {
            var c = new CheckBox { Content = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap }, IsChecked = on, Style = Style("Toggle"), Margin = new Thickness(0, 4, 0, 0) };
            _body.Children.Add(c);
            return c;
        }

        // ---------- Déclencheurs ----------

        private void ShowTriggers()
        {
            _trigList.Children.Clear();
            _addTrig.Visibility = _t.TriggersLocked ? Visibility.Collapsed : Visibility.Visible;
            if (_t.Triggers.Count == 0)
            {
                _trigList.Children.Add(Note(_t.TriggersLocked ? "Déclencheurs particuliers, conservés." : "Aucun déclencheur : la tâche ne partira qu'à la demande (bouton Exécuter).", "T.Body", 0));
            }
            for (var i = 0; i < _t.Triggers.Count; i++)
            {
                var index = i;
                var row = new Grid { Margin = new Thickness(0, 2, 0, 2) };
                row.ColumnDefinitions.Add(new ColumnDefinition());
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                row.Children.Add(new TextBlock { Text = "• " + _t.Triggers[i].Describe(), Style = Style("T.Body"), TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center });
                if (!_t.TriggersLocked)
                {
                    var edit = new Button { Content = "Modifier", Style = Style("Btn.Ghost"), Padding = new Thickness(8, 2, 8, 2), Margin = new Thickness(6, 0, 0, 0) };
                    edit.Click += (s, e) => TrigForm(_t.Triggers[index].Clone(), index);
                    var del = new Button { Content = "", Style = Style("Btn.Icon"), FontSize = 11, ToolTip = "Retirer ce déclencheur" };
                    del.Click += (s, e) =>
                    {
                        _t.Triggers.RemoveAt(index);
                        _trigForm.Children.Clear();
                        ShowTriggers();
                    };
                    SetColumn(edit, 1);
                    SetColumn(del, 2);
                    row.Children.Add(edit);
                    row.Children.Add(del);
                }
                _trigList.Children.Add(row);
            }
        }

        private void TrigForm(TrigSpec tr, int index)
        {
            _trigForm.Children.Clear();
            var box = new Border { Background = (Brush)Application.Current.FindResource("B.PanelHi"), CornerRadius = new CornerRadius(8), Padding = new Thickness(10, 8, 10, 10), Margin = new Thickness(0, 6, 0, 0) };
            var p = new StackPanel();
            box.Child = p;
            _trigForm.Children.Add(box);

            var kind = new ComboBox { ItemsSource = KindLabels, SelectedIndex = (int)tr.Kind };
            p.Children.Add(kind);
            var fields = new StackPanel();
            p.Children.Add(fields);
            var err = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0) };
            err.SetResourceReference(TextBlock.ForegroundProperty, "B.Bad");

            Func<string> read = null;
            void Fields()
            {
                fields.Children.Clear();
                tr.Kind = (TrigKind)kind.SelectedIndex;
                var readers = new List<Func<string>>();
                if (tr.Timed)
                {
                    var date = Small(fields, tr.Kind == TrigKind.Once ? "Le" : "À partir du", tr.Start.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture), "jj/mm/aaaa", 110);
                    var time = Small(fields, "À", tr.Start.ToString("HH:mm", CultureInfo.InvariantCulture), "hh:mm", 70);
                    readers.Add(() =>
                    {
                        if (!DateTime.TryParseExact(date.Text.Trim(), "d/M/yyyy", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
                        {
                            return "Date attendue au format jj/mm/aaaa.";
                        }
                        if (!DateTime.TryParseExact(time.Text.Trim(), new[] { "H:mm", "H\\hmm", "H\\h" }, CultureInfo.InvariantCulture, DateTimeStyles.None, out var h))
                        {
                            return "Heure attendue au format hh:mm.";
                        }
                        tr.Start = d.Date + h.TimeOfDay;
                        return null;
                    });
                }
                if (tr.Kind == TrigKind.Daily || tr.Kind == TrigKind.Weekly)
                {
                    var every = Small(fields, tr.Kind == TrigKind.Daily ? "Tous les … jours" : "Toutes les … semaines", tr.Every.ToString(), "1 = chaque jour ou chaque semaine", 60);
                    readers.Add(() => int.TryParse(every.Text.Trim(), out var n) && n >= 1 && n <= 365 ? Set(() => tr.Every = n) : "Intervalle : un nombre de 1 à 365.");
                }
                if (tr.Kind == TrigKind.Weekly)
                {
                    var days = new WrapPanel { Margin = new Thickness(0, 6, 0, 0) };
                    var boxes = new CheckBox[7];
                    for (var i = 0; i < 7; i++)
                    {
                        var dow = (i + 1) % 7; // lundi d'abord
                        boxes[i] = new CheckBox { Content = DayLetters[i], IsChecked = (tr.Days & (1 << dow)) != 0, Margin = new Thickness(0, 0, 10, 0), ToolTip = TrigSpec.DayNames[dow], Tag = dow };
                        days.Children.Add(boxes[i]);
                    }
                    fields.Children.Add(days);
                    readers.Add(() =>
                    {
                        tr.Days = boxes.Where(b => b.IsChecked == true).Aggregate(0, (a, b) => a | 1 << (int)b.Tag);
                        return null;
                    });
                }
                if (tr.Kind == TrigKind.Monthly)
                {
                    var grid = new UniformGrid { Columns = 8, Margin = new Thickness(0, 6, 0, 0) };
                    var boxes = new CheckBox[31];
                    for (var i = 0; i < 31; i++)
                    {
                        boxes[i] = new CheckBox { Content = (i + 1).ToString(), IsChecked = (tr.MonthDays & (1 << i)) != 0, Margin = new Thickness(0, 0, 4, 3) };
                        grid.Children.Add(boxes[i]);
                    }
                    fields.Children.Add(grid);
                    var last = new CheckBox { Content = "Dernier jour du mois", IsChecked = tr.LastDay, Margin = new Thickness(0, 4, 0, 0) };
                    fields.Children.Add(last);
                    fields.Children.Add(Note("Un 31 coché ne part pas les mois qui n'en ont pas : préférez « dernier jour ».", "T.Label", 2));
                    readers.Add(() =>
                    {
                        tr.MonthDays = Enumerable.Range(0, 31).Where(i => boxes[i].IsChecked == true).Aggregate(0, (a, i) => a | 1 << i);
                        tr.LastDay = last.IsChecked == true;
                        return null;
                    });
                }
                if (tr.Kind == TrigKind.Logon || tr.Kind == TrigKind.Boot || tr.Kind == TrigKind.Lock || tr.Kind == TrigKind.Unlock)
                {
                    var delay = Small(fields, "Attendre", tr.Delay.HasValue ? SchedText.Span(tr.Delay.Value) : "", "30 s, 2 min… Vide : aussitôt.", 80);
                    readers.Add(() => Span(delay.Text, v => tr.Delay = v));
                }
                if (tr.Kind == TrigKind.Idle)
                {
                    fields.Children.Add(Note("Windows juge le PC inactif après quelques minutes sans clavier ni souris, et arrête la tâche à leur retour.", "T.Label", 4));
                }
                if (tr.Kind != TrigKind.Idle)
                {
                    var rep = Small(fields, "Répéter toutes les", tr.Repeat.HasValue ? SchedText.Span(tr.Repeat.Value) : "", "15 min, 1 h… Vide : pas de répétition.", 80);
                    var dur = Small(fields, "Pendant", tr.RepeatFor.HasValue ? SchedText.Span(tr.RepeatFor.Value) : "", "Vide : sans fin.", 80);
                    readers.Add(() => Span(rep.Text, v => tr.Repeat = v) ?? Span(dur.Text, v => tr.RepeatFor = v));
                }
                if (tr.Timed)
                {
                    var rnd = Small(fields, "Décalage aléatoire jusqu'à", tr.RandomDelay.HasValue ? SchedText.Span(tr.RandomDelay.Value) : "", "Évite que plusieurs postes partent ensemble. Vide : aucun.", 80);
                    var end = Small(fields, "Jusqu'au", tr.End?.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture) ?? "", "jj/mm/aaaa. Vide : sans fin.", 110);
                    readers.Add(() => Span(rnd.Text, v => tr.RandomDelay = v));
                    readers.Add(() =>
                    {
                        if (end.Text.Trim().Length == 0)
                        {
                            tr.End = null;
                            return null;
                        }
                        if (!DateTime.TryParseExact(end.Text.Trim(), "d/M/yyyy", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
                        {
                            return "Fin attendue au format jj/mm/aaaa.";
                        }
                        tr.End = d.Date.AddDays(1).AddSeconds(-1);
                        return null;
                    });
                }
                var on = new CheckBox { Content = "Déclencheur actif", IsChecked = tr.Enabled, Margin = new Thickness(0, 8, 0, 0) };
                fields.Children.Add(on);
                readers.Add(() =>
                {
                    tr.Enabled = on.IsChecked == true;
                    return null;
                });
                if (!tr.Timed)
                {
                    tr.RandomDelay = null;
                    tr.End = null;
                }
                if (tr.Kind == TrigKind.Idle)
                {
                    tr.Repeat = tr.RepeatFor = null;
                }
                read = () => readers.Select(r => r()).FirstOrDefault(x => x != null);
            }
            kind.SelectionChanged += (s, e) => Fields();
            Fields();

            p.Children.Add(err);
            var ok = new Button { Content = index < 0 ? "Ajouter" : "Valider", Style = Style("Btn.Primary"), Padding = new Thickness(12, 4, 12, 4), Margin = new Thickness(0, 0, 6, 0) };
            var cancel = new Button { Content = "Annuler", Style = Style("Btn"), Padding = new Thickness(12, 4, 12, 4) };
            ok.Click += (s, e) =>
            {
                var problem = read();
                if (problem == null)
                {
                    var probe = new TaskSpec { Name = "x", ActionsLocked = true };
                    probe.Triggers.Add(tr);
                    problem = SchedText.Check(probe);
                }
                if (problem != null)
                {
                    err.Text = problem;
                    return;
                }
                if (index < 0)
                {
                    _t.Triggers.Add(tr);
                }
                else
                {
                    _t.Triggers[index] = tr;
                }
                _trigForm.Children.Clear();
                ShowTriggers();
            };
            cancel.Click += (s, e) => _trigForm.Children.Clear();
            p.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 8, 0, 0), Children = { ok, cancel } });
        }

        private static string Set(Action a)
        {
            a();
            return null;
        }

        private static string Span(string text, Action<TimeSpan?> set)
        {
            if (text.Trim().Length == 0)
            {
                set(null);
                return null;
            }
            var v = SchedText.ParseSpan(text);
            if (v == null)
            {
                return "Durée non comprise : « " + text.Trim() + " ». Exemples : 30 s, 15 min, 2 h, 1 j.";
            }
            set(v);
            return null;
        }

        private static TextBox Small(Panel into, string label, string value, string tip, double width)
        {
            var g = new Grid { Margin = new Thickness(0, 6, 0, 0) };
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(150) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            g.ColumnDefinitions.Add(new ColumnDefinition());
            g.Children.Add(new TextBlock { Text = label, Style = Style("T.Label"), VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap });
            var box = new TextBox { Text = value, Width = width, Padding = new Thickness(6, 3, 6, 3), ToolTip = tip };
            SetColumn(box, 1);
            g.Children.Add(box);
            var hint = new TextBlock { Text = tip, Style = Style("T.Sub"), FontSize = 10.5, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0) };
            SetColumn(hint, 2);
            g.Children.Add(hint);
            into.Children.Add(g);
            return box;
        }

        // ---------- Action ----------

        private void Actions()
        {
            _actBox.Children.Clear();
            _actReaders.Clear();
            if (_t.ActionsLocked)
            {
                foreach (var a in _t.Actions)
                {
                    _actBox.Children.Add(Code(a.Describe()));
                }
                _actBox.Children.Add(Note(_t.Actions.Count > 1 ? "Plusieurs actions : conservées telles quelles." : "Action particulière : conservée telle quelle.", "T.Label", 2));
                return;
            }
            if (!_raw && _tpl != null && _tpl.Job == null)
            {
                TemplateFields();
                return;
            }
            if (!_raw && (_tpl?.Job ?? _t.VigieJob) is string job)
            {
                JobFields(job);
                return;
            }
            RawFields();
        }

        private void TemplateFields()
        {
            foreach (var f in _tpl.Fields)
            {
                var key = f.Key;
                _actBox.Children.Add(new TextBlock { Text = f.Label, Style = Style("T.Label"), Margin = new Thickness(0, 6, 0, 3) });
                switch (f.Kind)
                {
                    case TplFieldKind.Choice:
                        var combo = new ComboBox { ItemsSource = f.Choices, SelectedIndex = Math.Max(0, Array.IndexOf(f.Values, _vals[key])) };
                        combo.SelectionChanged += (s, e) =>
                        {
                            _vals[key] = f.Values[combo.SelectedIndex];
                            Preview();
                        };
                        _actBox.Children.Add(combo);
                        break;
                    case TplFieldKind.Folder:
                    case TplFieldKind.File:
                        var g = new Grid();
                        g.ColumnDefinitions.Add(new ColumnDefinition());
                        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                        var path = new TextBox { Text = _vals[key], Padding = new Thickness(6, 4, 6, 4) };
                        path.TextChanged += (s, e) =>
                        {
                            _vals[key] = path.Text;
                            Preview();
                        };
                        var pick = new Button { Content = "Choisir…", Style = Style("Btn"), Padding = new Thickness(10, 4, 10, 4), Margin = new Thickness(6, 0, 0, 0) };
                        pick.Click += (s, e) =>
                        {
                            var chosen = f.Kind == TplFieldKind.Folder ? PickFolder(path.Text) : PickFile(f.Filter);
                            if (chosen != null)
                            {
                                path.Text = chosen;
                            }
                        };
                        SetColumn(pick, 1);
                        g.Children.Add(path);
                        g.Children.Add(pick);
                        _actBox.Children.Add(g);
                        break;
                    default:
                        var box = new TextBox { Text = _vals[key], Padding = new Thickness(6, 4, 6, 4), TextWrapping = TextWrapping.Wrap };
                        box.TextChanged += (s, e) =>
                        {
                            _vals[key] = box.Text;
                            Preview();
                        };
                        _actBox.Children.Add(box);
                        break;
                }
                if (f.Help != null)
                {
                    _actBox.Children.Add(Note(f.Help, "T.Label", 2));
                }
            }
            _actBox.Children.Add(new TextBlock { Text = "Commande lancée", Style = Style("T.Label"), Margin = new Thickness(0, 8, 0, 0) });
            _actBox.Children.Add(_preview);
            var manual = new Button { Content = "Modifier la commande à la main", Style = Style("Btn.Ghost"), HorizontalAlignment = HorizontalAlignment.Left, Padding = new Thickness(8, 3, 8, 3), Margin = new Thickness(0, 4, 0, 0) };
            manual.Click += (s, e) =>
            {
                var r = _tpl.Build(_vals);
                if (r.Error != null)
                {
                    ShowError(r.Error);
                    return;
                }
                _t.Actions = new List<ActSpec> { r.Action };
                _payload = r.Payload;
                _raw = true;
                Actions();
            };
            _actBox.Children.Add(manual);
            Preview();
        }

        private readonly TextBox _preview = Code("");

        private void Preview()
        {
            var r = _tpl.Build(_vals);
            _preview.Text = r.Error != null ? "(" + r.Error + ")" : SchedTemplates.DecodePs(r.Action) is string ps ? "PowerShell :\n" + ps : r.Action.Describe();
        }

        private void JobFields(string job)
        {
            var current = _t.Actions.FirstOrDefault();
            // Les champs de VigieJob ne sont pas des propriétés liables : on passe par des choix.
            var combo = new ComboBox { ItemsSource = VigieJobs.All.Select(j => new Choice(j.Id, j.Title)).ToList(), DisplayMemberPath = "Label", SelectedValuePath = "Key", SelectedValue = job };
            _actBox.Children.Add(combo);
            var desc = Note(VigieJobs.Find(job).Desc, "T.Label", 2);
            _actBox.Children.Add(desc);
            var notify = new CheckBox { Content = "Bulle de notification à la fin", IsChecked = _tpl != null ? _vals.TryGetValue("notify", out var n) && n != "0" : current?.Args.Contains(VigieJobs.NotifyArg) == true, Margin = new Thickness(0, 6, 0, 0) };
            _actBox.Children.Add(notify);
            if (current != null && _tpl == null && VigieJobs.Elsewhere(current))
            {
                _actBox.Children.Add(Spaced(Card("Autre Vigie.exe", "La tâche vise " + current.Program + ". Enregistrer la repointe vers ce Vigie : " + VigieJobs.ExePath, "B.WarnSoft")));
            }
            _actBox.Children.Add(Note("Lancé : " + VigieJobs.ExePath + " " + VigieJobs.Arg + "…", "T.Label", 6));
            combo.SelectionChanged += (s, e) =>
            {
                if (combo.SelectedValue is string id)
                {
                    desc.Text = VigieJobs.Find(id).Desc;
                }
            };
            _actReaders.Add(() =>
            {
                if (!(combo.SelectedValue is string id))
                {
                    return "Choisissez le travail de Vigie.";
                }
                _t.Actions = new List<ActSpec> { VigieJobs.Action(id, notify.IsChecked == true) };
                return null;
            });
        }

        private void RawFields()
        {
            var a = _t.Actions[0];
            _actBox.Children.Add(new TextBlock { Text = "Programme", Style = Style("T.Label"), Margin = new Thickness(0, 0, 0, 3) });
            var g = new Grid();
            g.ColumnDefinitions.Add(new ColumnDefinition());
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var prog = new TextBox { Text = a.Program, Padding = new Thickness(6, 4, 6, 4), ToolTip = "Chemin complet. Les variables comme %SystemRoot% sont développées par Windows." };
            var pick = new Button { Content = "Choisir…", Style = Style("Btn"), Padding = new Thickness(10, 4, 10, 4), Margin = new Thickness(6, 0, 0, 0) };
            pick.Click += (s, e) =>
            {
                if (PickFile("Programmes (*.exe;*.bat;*.cmd)|*.exe;*.bat;*.cmd|Tous les fichiers (*.*)|*.*") is string f)
                {
                    prog.Text = f;
                }
            };
            SetColumn(pick, 1);
            g.Children.Add(prog);
            g.Children.Add(pick);
            _actBox.Children.Add(g);
            _actBox.Children.Add(new TextBlock { Text = "Arguments", Style = Style("T.Label"), Margin = new Thickness(0, 6, 0, 3) });
            var args = new TextBox { Text = a.Args, Padding = new Thickness(6, 4, 6, 4), TextWrapping = TextWrapping.Wrap, MaxHeight = 90, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, FontFamily = (FontFamily)Application.Current.FindResource("FontMono"), FontSize = 12 };
            _actBox.Children.Add(args);
            if (SchedTemplates.DecodePs(a) is string script)
            {
                _actBox.Children.Add(Note("Script PowerShell encodé dans les arguments :", "T.Label", 4));
                _actBox.Children.Add(Code(script));
            }
            _actBox.Children.Add(new TextBlock { Text = "Démarrer dans", Style = Style("T.Label"), Margin = new Thickness(0, 6, 0, 3) });
            var dir = new TextBox { Text = a.WorkDir, Padding = new Thickness(6, 4, 6, 4), ToolTip = "Facultatif : dossier courant du programme." };
            _actBox.Children.Add(dir);
            _actReaders.Add(() =>
            {
                a.Program = prog.Text.Trim();
                a.Args = args.Text.Trim();
                a.WorkDir = dir.Text.Trim().Trim('"');
                // Un chemin avec espaces doit être entre guillemets pour le Planificateur ; on les pose, l'utilisateur n'a pas à y penser.
                var bare = a.Program.Trim('"');
                a.Program = bare.IndexOf(' ') >= 0 && bare.IndexOf('"') < 0 ? SchedText.Quote(bare) : bare;
                _payload = null;
                return null;
            });
        }

        private static TextBox Code(string text) => new TextBox
        {
            Text = text,
            IsReadOnly = true,
            TextWrapping = TextWrapping.Wrap,
            FontFamily = (FontFamily)Application.Current.FindResource("FontMono"),
            FontSize = 11.5,
            Padding = new Thickness(6, 4, 6, 4),
            Margin = new Thickness(0, 3, 0, 0),
            MaxHeight = 140,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto
        };

        private static string PickFolder(string current)
        {
            using var d = new System.Windows.Forms.FolderBrowserDialog { SelectedPath = Directory.Exists(current) ? current : "", ShowNewFolderButton = true };
            return d.ShowDialog() == System.Windows.Forms.DialogResult.OK ? d.SelectedPath : null;
        }

        private static string PickFile(string filter)
        {
            var d = new Microsoft.Win32.OpenFileDialog { Filter = filter ?? "Tous les fichiers (*.*)|*.*", CheckFileExists = true };
            return d.ShowDialog() == true ? d.FileName : null;
        }

        // ---------- Compte ----------

        private readonly TextBlock _runAsNote = new TextBlock { Style = Style("T.Label"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 3, 0, 0) };

        private void RunAsChoices()
        {
            var job = (_tpl?.Job ?? _t.VigieJob) != null;
            // Un travail Vigie lit ses réglages dans le profil de l'utilisateur : ni SYSTEM ni S4U n'y ont accès.
            var all = job ? new[] { RunAs.User, RunAs.UserElevated } : new[] { RunAs.User, RunAs.UserElevated, RunAs.UserNoSession, RunAs.System };
            _runAs.ItemsSource = all.Select(r => new Choice(r, SchedXml.RunAsLabel(r) + (r == RunAs.User || Elevation.IsAdmin ? "" : " · administrateur"))).ToList();
            _runAs.SelectedValue = all.Contains(_t.RunAs) ? _t.RunAs : RunAs.User;
        }

        private void RunAsNote()
        {
            if (!(_runAs.SelectedValue is RunAs r))
            {
                return;
            }
            _runAsNote.Text = r switch
            {
                RunAs.User => "La tâche ne part que si votre session est ouverte, et s'y affiche. Aucun droit particulier requis.",
                RunAs.UserElevated => "Comme une application lancée « en tant qu'administrateur ». Exige que Vigie soit élevé pour l'enregistrer.",
                RunAs.UserNoSession => "Part même session fermée, sans fenêtre visible, sans accès au réseau ni aux fichiers chiffrés (EFS).",
                _ => "Le compte du système : tous les droits sur la machine, aucune fenêtre visible. À réserver aux programmes de Windows ou d'un dossier protégé."
            };
        }

        // ---------- Enregistrement ----------

        private void ShowError(string text)
        {
            _error.Text = text;
            _error.Visibility = string.IsNullOrEmpty(text) ? Visibility.Collapsed : Visibility.Visible;
        }

        private string Collect()
        {
            _t.Name = _name.Text.Trim();
            _t.Description = _desc.Text.Trim();
            if (!_t.ActionsLocked)
            {
                if (!_raw && _tpl != null && _tpl.Job == null)
                {
                    var r = _tpl.Build(_vals);
                    if (r.Error != null)
                    {
                        return r.Error;
                    }
                    _t.Actions = new List<ActSpec> { r.Action };
                    _payload = r.Payload;
                }
                foreach (var read in _actReaders)
                {
                    if (read() is string e)
                    {
                        return e;
                    }
                }
            }
            if (_runAs != null && _runAs.SelectedValue is RunAs ra)
            {
                _t.RunAs = ra;
            }
            _t.Enabled = _enabled.IsChecked == true;
            _t.StartWhenAvailable = _catchUp.IsChecked == true;
            _t.WakeToRun = _wake.IsChecked == true;
            _t.AcOnly = _ac.IsChecked == true;
            _t.StopOnBattery = _stopBattery.IsChecked == true;
            _t.NetworkOnly = _network.IsChecked == true;
            _t.IdleOnly = _idle.IsChecked == true;
            if (_limit.Text.Trim().Length == 0)
            {
                _t.TimeLimit = null;
            }
            else if (SchedText.ParseSpan(_limit.Text) is TimeSpan l)
            {
                _t.TimeLimit = l;
            }
            else
            {
                return "Durée maximale non comprise. Exemples : 30 min, 2 h, 3 j.";
            }
            if (_trigForm.Children.Count > 0)
            {
                return "Validez ou annulez le déclencheur en cours de saisie.";
            }
            return SchedText.Check(_t);
        }

        private async Task OnSave()
        {
            if (_saving)
            {
                return;
            }
            var e = Collect();
            ShowError(e);
            if (e != null)
            {
                return;
            }
            if (!_raw && _tpl?.Confirm?.Invoke(_vals) is string risk && !await Dlg.Confirm("Attention", risk, "Enregistrer quand même", Risk.Danger))
            {
                return;
            }
            _saving = true;
            _saveBtn.IsEnabled = false;
            try
            {
                await _save(_t, _payload);
            }
            finally
            {
                _saving = false;
                _saveBtn.IsEnabled = true;
            }
        }
    }
}

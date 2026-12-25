using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using Vigie.Core;
using Vigie.Core.Virt;
using static Vigie.Views.Pages.PanelKit;

namespace Vigie.Views.Pages
{
    /// <summary>Une page de l'assistant : son contenu est reconstruit à chaque passage, sa validation dit pourquoi on ne peut pas avancer.</summary>
    public sealed class WizardStep
    {
        public string Title, Hint;
        public Func<UIElement> Build;
        public Func<string> Validate;

        /// <summary>Le choix fait sur cette page, en quelques mots : affiché sous l'étape dans le rail une fois la page passée.</summary>
        public Func<string> Summary;
    }

    /// <summary>Contexte d'une tâche de mise en place : journal, avancement de 0 à 1, annulation.</summary>
    public sealed class WizardRun
    {
        public Action<string> Log;
        public IProgress<double> Progress;
        public CancellationToken Ct;
    }

    /// <summary>Une tâche de la mise en place. Elle rend null si tout va bien, sinon la raison de l'échec.</summary>
    public sealed class WizardTask
    {
        public string Title;

        /// <summary>Ce que fait la tâche, affiché tant qu'elle attend : la durée à prévoir, ce qui est téléchargé.</summary>
        public string Hint;

        public Func<WizardRun, Task<string>> Run;
        internal TaskState State;
        internal string Detail;
        internal volatile string Last; // dernière ligne du journal, posée depuis n'importe quel fil
        internal TimeSpan Took;
        internal double Progress = -1;
    }

    internal enum TaskState { Pending, Running, Done, Failed }

    /// <summary>
    /// Assistant pas à pas : pages de réglage numérotées dans un rail qui rappelle chaque choix, puis une mise en place suivie tâche par tâche.
    /// Une tâche réussie n'est pas refaite : après un échec, Reprendre repart de la tâche en échec, chaque tâche doit donc supporter d'être relancée.
    /// </summary>
    public sealed class StepWizard : UserControl
    {
        private readonly List<WizardStep> _steps;
        private readonly Func<List<WizardTask>> _plan;
        private readonly string _finishText;
        private readonly bool _nested;
        private readonly StackPanel _rail = new StackPanel();
        private readonly ContentControl _page = new ContentControl();
        private readonly ScrollViewer _pageScroll;
        private readonly TextBlock _note = new TextBlock { TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 12, 0) };
        private readonly Button _back, _next, _close;
        private readonly TextBlock _title;
        private readonly string _name;
        private List<WizardTask> _tasks;
        private JournalEntry _entry;
        private int _at, _reached;
        private bool _running, _finished;

        public event Action Closed;

        /// <summary>La mise en place a fini sans échec.</summary>
        public event Action Finished;

        /// <summary>Texte du bouton final, une fois tout en place.</summary>
        public string DoneText { get; set; } = "Terminer";

        private static System.Windows.Style S(string key) => PanelKit.Style(key);

        /// <param name="nested">L'hôte est déjà dans un fond <c>Glass</c> : les blocs deviennent des <c>Tile</c>, jamais de Glass dans un Glass.</param>
        public StepWizard(string title, string subtitle, List<WizardStep> steps, Func<List<WizardTask>> plan, string finishText, bool nested = false)
        {
            _steps = steps;
            _plan = plan;
            _finishText = finishText;
            _nested = nested;
            _name = title;

            var root = new Grid { Margin = nested ? new Thickness(8) : new Thickness(0) };
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition());
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            var head = new Grid { Margin = new Thickness(0, 0, 0, 12) };
            var texts = new StackPanel { Margin = new Thickness(0, 0, 40, 0) };
            _title = Head(title);
            texts.Children.Add(_title);
            texts.Children.Add(Note(subtitle, "T.Sub", 2));
            head.Children.Add(texts);
            _close = new Button { Content = "", Style = S("Btn.Icon"), ToolTip = "Fermer l'assistant", HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top };
            _close.Click += (s, e) => _ = Close();
            head.Children.Add(_close);
            root.Children.Add(head);

            var body = new Grid();
            body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(nested ? 230 : 260) });
            body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(12) });
            body.ColumnDefinitions.Add(new ColumnDefinition());
            body.Children.Add(Block(new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = _rail }, 14));
            _pageScroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = _page };
            var right = Block(_pageScroll, 18);
            Grid.SetColumn(right, 2);
            body.Children.Add(right);
            Grid.SetRow(body, 1);
            root.Children.Add(body);

            var foot = new Grid { Margin = new Thickness(0, 12, 0, 0) };
            foot.ColumnDefinitions.Add(new ColumnDefinition());
            foot.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            _note.Style = S("T.Label");
            foot.Children.Add(_note);
            var buttons = new StackPanel { Orientation = Orientation.Horizontal };
            _back = new Button { Content = "Précédent", Style = S("Btn"), Margin = new Thickness(0, 0, 8, 0) };
            _back.Click += (s, e) => OnBack();
            _next = new Button { Content = "Suivant", Style = S("Btn.Primary"), MinWidth = 120 };
            _next.Click += (s, e) => _ = OnNext();
            buttons.Children.Add(_back);
            buttons.Children.Add(_next);
            Grid.SetColumn(buttons, 1);
            foot.Children.Add(buttons);
            Grid.SetRow(foot, 2);
            root.Children.Add(foot);

            Content = root;
            Show(0);
        }

        private Border Block(UIElement child, double pad) => new Border { Style = S(_nested ? "Tile" : "Glass"), Padding = new Thickness(pad), Child = child };

        private bool InRun => _tasks != null;

        /// <summary>La mise en place a fini sans échec.</summary>
        public bool IsFinished => _finished;

        private Brush B(string key) => (Brush)FindResource(key);

        /// <summary>Relit la page en cours : utile quand une donnée lue en arrière-plan arrive.</summary>
        public void Redraw()
        {
            if (InRun)
            {
                return;
            }
            var offset = _pageScroll.VerticalOffset;
            Show(_at);
            _pageScroll.ScrollToVerticalOffset(offset);
        }

        private void Show(int i)
        {
            var moved = i != _at;
            _at = i;
            _reached = Math.Max(_reached, i);
            Hint();
            var step = _steps[i];
            var page = new StackPanel();
            page.Children.Add(Progress(i));
            var t = Head(step.Title);
            t.FontSize = 20;
            t.Margin = new Thickness(0, 12, 0, 0);
            page.Children.Add(t);
            if (step.Hint != null)
            {
                page.Children.Add(Note(step.Hint, "T.Sub", 4));
            }
            var content = step.Build();
            if (content is FrameworkElement fe)
            {
                fe.Margin = new Thickness(0, 16, 0, 0);
            }
            page.Children.Add(content);
            _page.Content = page;
            if (moved)
            {
                _pageScroll.ScrollToTop();
            }
            _back.Visibility = i == 0 ? Visibility.Hidden : Visibility.Visible;
            _next.Content = i == _steps.Count - 1 ? _finishText : "Suivant : " + _steps[i + 1].Title;
            _next.IsEnabled = true;
            DrawRail();
        }

        /// <summary>« Étape 2 sur 5 » et une barre en segments : on sait toujours où l'on est et ce qui reste.</summary>
        private UIElement Progress(int i)
        {
            var p = new StackPanel();
            p.Children.Add(new TextBlock { Text = "ÉTAPE " + (i + 1) + " SUR " + _steps.Count, Style = S("T.Label"), Foreground = B("B.Accent"), FontWeight = FontWeights.SemiBold });
            var bar = new UniformGrid { Columns = _steps.Count, Margin = new Thickness(0, 6, 0, 0) };
            for (var k = 0; k < _steps.Count; k++)
            {
                bar.Children.Add(new Border { Height = 4, CornerRadius = new CornerRadius(2), Margin = new Thickness(k == 0 ? 0 : 3, 0, 0, 0), Background = B(k <= i ? "B.Accent" : "B.Stroke") });
            }
            p.Children.Add(bar);
            return p;
        }

        private void Hint()
        {
            _note.Foreground = B("B.Dim");
            _note.Text = _at < _steps.Count - 1 ? "Rien n'est modifié avant la dernière étape." : "Tout est prêt : rien n'a encore été modifié. " + _finishText + " lance la mise en place.";
        }

        private void OnBack()
        {
            if (_running || InRun || _at == 0)
            {
                return;
            }
            Show(_at - 1);
        }

        private async Task OnNext()
        {
            if (_running)
            {
                return;
            }
            if (_finished)
            {
                Closed?.Invoke();
                return;
            }
            if (InRun)
            {
                await Execute();
                return;
            }
            var bad = _steps[_at].Validate?.Invoke();
            if (bad != null)
            {
                Refuse(bad);
                return;
            }
            if (_at < _steps.Count - 1)
            {
                Show(_at + 1);
                return;
            }
            // Dernière page : toutes les pages sont relues, une saisie a pu changer le sens d'une précédente.
            for (var i = 0; i < _steps.Count; i++)
            {
                bad = _steps[i].Validate?.Invoke();
                if (bad != null)
                {
                    Show(i);
                    Refuse(bad);
                    return;
                }
            }
            if (Settings.Current.Ghost)
            {
                Toast.Show("Mode Fantôme actif : Vigie n'écrit rien, la mise en place est désactivée.", ToastKind.Warn);
                return;
            }
            _tasks = _plan();
            await Execute();
        }

        private void Refuse(string why)
        {
            _note.Text = why;
            _note.Foreground = B("B.Bad");
            Toast.Show(why, ToastKind.Warn);
        }

        private async Task Close()
        {
            if (_running)
            {
                if (!await Dlg.Confirm("Interrompre la mise en place", "La tâche en cours est interrompue. Ce qui est déjà fait reste en place.", "Interrompre", Risk.Caution))
                {
                    return;
                }
                _entry?.Cancel?.Cancel();
                return;
            }
            if (!_finished && (_reached > 0 || InRun) && !await Dlg.Confirm("Quitter l'assistant", InRun ? "Ce qui est déjà en place reste, la suite n'est pas faite." : "Les réglages saisis sont perdus.", "Quitter", Risk.Caution))
            {
                return;
            }
            Closed?.Invoke();
        }

        // ---------- Rail des étapes ----------

        private void DrawRail()
        {
            _rail.Children.Clear();
            _rail.Children.Add(Section("RÉGLAGES", 0));
            for (var i = 0; i < _steps.Count; i++)
            {
                var state = InRun || i < _at ? TaskState.Done : i == _at ? TaskState.Running : TaskState.Pending;
                string sub = null;
                if (state == TaskState.Done)
                {
                    try
                    {
                        sub = _steps[i].Summary?.Invoke();
                    }
                    catch (Exception ex) when (ex is ArgumentException || ex is InvalidOperationException || ex is NullReferenceException) { }
                }
                var item = RailItem((i + 1).ToString(), _steps[i].Title, sub, state, i < _steps.Count - 1 || InRun);
                var target = i;
                if (!InRun && !_running && i <= _reached && i != _at)
                {
                    item.Cursor = System.Windows.Input.Cursors.Hand;
                    item.ToolTip = "Revenir à cette étape";
                    // Avancer par le rail passerait outre les contrôles : seules les étapes déjà vues sont ouvertes, et l'on ne saute pas une page en échec.
                    item.MouseLeftButtonUp += (s, e) =>
                    {
                        for (var k = _at; k < target; k++)
                        {
                            var bad = _steps[k].Validate?.Invoke();
                            if (bad != null)
                            {
                                Show(k);
                                Refuse(bad);
                                return;
                            }
                        }
                        Show(target);
                    };
                }
                _rail.Children.Add(item);
            }
            if (!InRun)
            {
                return;
            }
            _rail.Children.Add(Section("MISE EN PLACE", 14));
            for (var i = 0; i < _tasks.Count; i++)
            {
                _rail.Children.Add(RailItem((i + 1).ToString(), _tasks[i].Title, null, _tasks[i].State, i < _tasks.Count - 1));
            }
        }

        private TextBlock Section(string text, double top) => new TextBlock { Text = text, Style = S("T.Label"), FontWeight = FontWeights.SemiBold, Margin = new Thickness(6, top, 0, 6) };

        /// <summary>Une étape du rail : pastille, trait vers la suivante, titre et, une fois passée, le choix fait.</summary>
        private Border RailItem(string number, string title, string sub, TaskState state, bool link)
        {
            var g = new Grid();
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(30) });
            g.ColumnDefinitions.Add(new ColumnDefinition());
            var mark = new Grid();
            mark.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            mark.RowDefinitions.Add(new RowDefinition());
            mark.Children.Add(Badge(number, state));
            if (link)
            {
                var line = new Border { Width = 2, MinHeight = 8, Margin = new Thickness(11, 2, 0, -6), HorizontalAlignment = HorizontalAlignment.Left, Background = B(state == TaskState.Done ? "B.Good" : "B.Stroke") };
                Grid.SetRow(line, 1);
                mark.Children.Add(line);
            }
            g.Children.Add(mark);
            var text = new StackPanel { VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(6, 3, 0, 6) };
            text.Children.Add(new TextBlock
            {
                Text = title,
                Style = S("T.Body"),
                FontWeight = state == TaskState.Running ? FontWeights.SemiBold : FontWeights.Normal,
                Foreground = B(state == TaskState.Pending ? "B.Dim" : state == TaskState.Failed ? "B.Bad" : "B.Text"),
                TextWrapping = TextWrapping.Wrap
            });
            if (!string.IsNullOrEmpty(sub))
            {
                text.Children.Add(new TextBlock { Text = sub, Style = S("T.Label"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 1, 0, 0) });
            }
            Grid.SetColumn(text, 1);
            g.Children.Add(text);
            return new Border
            {
                Child = g,
                Padding = new Thickness(6, 4, 6, 0),
                CornerRadius = new CornerRadius(8),
                Background = state == TaskState.Running ? B("B.AccentSoft") : Brushes.Transparent
            };
        }

        /// <summary>Pastille : numéro en attente, accent en cours, coche réussie, croix en échec.</summary>
        private FrameworkElement Badge(string number, TaskState state)
        {
            var fill = state == TaskState.Done ? "B.Good" : state == TaskState.Failed ? "B.Bad" : state == TaskState.Running ? "B.Accent" : "B.PanelHi";
            var glyph = state == TaskState.Done ? "" : state == TaskState.Failed ? "" : null;
            var label = new TextBlock
            {
                Text = glyph ?? number,
                FontFamily = glyph != null ? new FontFamily("Segoe MDL2 Assets") : FontFamily,
                FontSize = glyph != null ? 11 : 12,
                FontWeight = FontWeights.SemiBold,
                Foreground = B(state == TaskState.Pending ? "B.Dim" : "B.OnAccent"),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            return new Border
            {
                Width = 24, Height = 24, CornerRadius = new CornerRadius(12),
                Background = B(fill),
                BorderBrush = B("B.Stroke"),
                BorderThickness = new Thickness(state == TaskState.Pending ? 1 : 0),
                Child = label,
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Top
            };
        }

        // ---------- Mise en place ----------

        private async Task Execute()
        {
            _running = true;
            _back.Visibility = Visibility.Hidden;
            _next.IsEnabled = false;
            _next.Content = "En cours…";
            _close.ToolTip = "Interrompre";
            _note.Text = "Le détail défile dans la Boîte noire. La croix interrompt la mise en place.";
            _note.Foreground = B("B.Dim");
            _title.Text = _name + " · mise en place";
            _entry = Journal.Begin(_name, true, false);
            var ct = _entry.Cancel?.Token ?? CancellationToken.None;
            WizardTask failed = null;
            foreach (var t in _tasks.Where(t => t.State != TaskState.Done))
            {
                t.State = TaskState.Running;
                t.Detail = t.Last = null;
                t.Progress = -1;
                ShowTasks();
                var clock = Stopwatch.StartNew();
                string error;
                var run = new WizardRun
                {
                    Log = line =>
                    {
                        _entry.Append(line);
                        // Un message de plusieurs lignes (un script tracé, par exemple) n'en montre que la première, le reste est dans la Boîte noire.
                        var first = (line ?? "").Split('\r', '\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0);
                        if (first != null)
                        {
                            t.Last = first.Length > 200 ? first.Substring(0, 200) + "…" : first;
                        }
                        Dispatcher.BeginInvoke(new Action(() =>
                        {
                            if (t.State != TaskState.Running)
                            {
                                return; // ligne tardive : le verdict de la tâche reste affiché
                            }
                            t.Detail = t.Last;
                            ShowTasks();
                        }));
                    },
                    Progress = new Progress<double>(v =>
                    {
                        if (t.State == TaskState.Running)
                        {
                            t.Progress = v;
                            ShowTasks();
                        }
                    }),
                    Ct = ct
                };
                _entry.Append("— " + t.Title);
                try
                {
                    error = ct.IsCancellationRequested ? "Interrompu." : await t.Run(run);
                }
                catch (OperationCanceledException)
                {
                    error = "Interrompu.";
                }
                catch (Exception ex) when (ex is ArgumentException || ex is System.IO.IOException || ex is UnauthorizedAccessException || ex is InvalidOperationException
                    || ex is System.Net.Http.HttpRequestException || ex is IsoRefused || ex is System.IO.InvalidDataException)
                {
                    error = ex.Message;
                }
                t.Took = clock.Elapsed;
                t.Progress = -1;
                if (error != null)
                {
                    t.State = TaskState.Failed;
                    t.Detail = error;
                    _entry.Append(error);
                    failed = t;
                    break;
                }
                t.State = TaskState.Done;
                t.Detail = t.Last ?? "Fait.";
            }
            _running = false;
            _entry.Level = failed == null ? JournalLevel.Success : failed.Detail == "Interrompu." ? JournalLevel.Warning : JournalLevel.Error;
            _finished = failed == null;
            _next.IsEnabled = true;
            _next.Content = _finished ? DoneText : "Reprendre à « " + failed.Title + " »";
            _close.ToolTip = "Fermer l'assistant";
            _note.Text = _finished ? "Tout est en place." : "Corrigez la cause si besoin, puis reprenez : les tâches réussies ne sont pas refaites.";
            _note.Foreground = B(_finished ? "B.Good" : "B.Bad");
            ShowTasks();
            if (_finished)
            {
                Toast.Show(_name + " : terminé.", ToastKind.Success);
                Finished?.Invoke();
            }
            else
            {
                Toast.Show(failed.Title + " : " + failed.Detail, ToastKind.Error);
            }
        }

        private void ShowTasks()
        {
            var page = new StackPanel();
            var done = _tasks.Count(t => t.State == TaskState.Done);
            var current = _tasks.FirstOrDefault(t => t.State == TaskState.Running);
            page.Children.Add(new TextBlock
            {
                Text = _finished ? "TERMINÉ" : current != null ? "TÂCHE " + (_tasks.IndexOf(current) + 1) + " SUR " + _tasks.Count : "ARRÊTÉ",
                Style = S("T.Label"), FontWeight = FontWeights.SemiBold,
                Foreground = B(_finished ? "B.Good" : current != null ? "B.Accent" : "B.Bad")
            });
            var title = Head(_finished ? "Tout est en place" : current != null ? current.Title : "Mise en place arrêtée");
            title.FontSize = 20;
            title.Margin = new Thickness(0, 4, 0, 0);
            page.Children.Add(title);
            page.Children.Add(Note(done + " tâche" + (done > 1 ? "s" : "") + " sur " + _tasks.Count + " faite" + (done > 1 ? "s" : "") + ". Le détail complet est dans la Boîte noire.", "T.Sub", 4));
            page.Children.Add(new ProgressBar { Maximum = _tasks.Count, Value = done + (current != null && current.Progress > 0 ? current.Progress : 0), Height = 6, Margin = new Thickness(0, 12, 0, 6) });

            for (var i = 0; i < _tasks.Count; i++)
            {
                var t = _tasks[i];
                var g = new Grid();
                g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(34) });
                g.ColumnDefinitions.Add(new ColumnDefinition());
                g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                g.Children.Add(Badge((i + 1).ToString(), t.State));
                var text = new StackPanel { Margin = new Thickness(4, 2, 0, 0) };
                text.Children.Add(new TextBlock { Text = t.Title, Style = S("T.Body"), FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap, Foreground = B(t.State == TaskState.Pending ? "B.Dim" : "B.Text") });
                var detail = t.State == TaskState.Pending ? t.Hint ?? "En attente" : t.Detail ?? (t.State == TaskState.Running ? t.Hint ?? "En cours…" : "");
                text.Children.Add(new TextBlock
                {
                    Text = detail,
                    Style = S("T.Label"),
                    Foreground = B(t.State == TaskState.Failed ? "B.Bad" : "B.Dim"),
                    TextWrapping = t.State == TaskState.Failed || t.State == TaskState.Pending ? TextWrapping.Wrap : TextWrapping.NoWrap,
                    TextTrimming = TextTrimming.CharacterEllipsis
                });
                if (t.State == TaskState.Running)
                {
                    text.Children.Add(new ProgressBar { Height = 4, Maximum = 1, IsIndeterminate = t.Progress < 0, Value = Math.Max(0, t.Progress), Margin = new Thickness(0, 6, 0, 0) });
                }
                Grid.SetColumn(text, 1);
                g.Children.Add(text);
                var side = t.State == TaskState.Done || t.State == TaskState.Failed ? Took(t.Took) : t.State == TaskState.Running && t.Progress >= 0 ? ((int)(t.Progress * 100)) + " %" : null;
                if (side != null)
                {
                    var took = new TextBlock { Text = side, Style = S("T.Label"), VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(8, 4, 0, 0) };
                    Grid.SetColumn(took, 2);
                    g.Children.Add(took);
                }
                page.Children.Add(new Border
                {
                    Style = S("Tile"),
                    Padding = new Thickness(10, 8, 10, 8),
                    Margin = new Thickness(0, 6, 0, 0),
                    Background = B(t.State == TaskState.Failed ? "B.BadSoft" : t.State == TaskState.Running ? "B.AccentSoft" : "B.PanelHi"),
                    Opacity = t.State == TaskState.Pending ? 0.75 : 1,
                    Child = g
                });
            }
            _page.Content = page;
            DrawRail();
        }

#if DEBUG
        /// <summary>
        /// Banc d'essai (Debug seulement) : parcourt les pages avec leurs contrôles et capture chacune ; avec --wizard-run, lance aussi la mise en place
        /// et capture chaque avancée. Une page refusée arrête le parcours sur sa capture.
        /// </summary>
        public async Task Autopilot(string name)
        {
            ShotMode.Holds++;
            try
            {
                await Task.Delay(800);
                for (var i = 0; i < _steps.Count; i++)
                {
                    ShotMode.Capture(name + "-" + (i + 1));
                    if (i == _steps.Count - 1)
                    {
                        break;
                    }
                    await OnNext();
                    await Task.Delay(400);
                    if (_at != i + 1)
                    {
                        ShotMode.Capture(name + "-refus");
                        return;
                    }
                }
                if (!Environment.GetCommandLineArgs().Contains("--wizard-run") || Settings.Current.Ghost)
                {
                    return;
                }
                var run = OnNext();
                var seen = -1;
                while (!run.IsCompleted)
                {
                    await Task.Delay(1000);
                    var done = _tasks?.Count(t => t.State != TaskState.Pending && t.State != TaskState.Running) ?? 0;
                    if (done != seen)
                    {
                        seen = done;
                        ShotMode.Capture(name + "-run" + done);
                    }
                }
                await run;
                await Task.Delay(400);
                ShotMode.Capture(name + "-fin");
            }
            finally
            {
                ShotMode.Holds--;
            }
        }
#endif

        private static string Took(TimeSpan t) => t.TotalSeconds < 1 ? "< 1 s" : t.TotalMinutes < 1 ? (int)t.TotalSeconds + " s" : (int)t.TotalMinutes + " min " + t.Seconds.ToString("00") + " s";
    }
}

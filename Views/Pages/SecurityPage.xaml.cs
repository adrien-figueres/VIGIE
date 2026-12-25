using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Microsoft.Win32;
using Vigie.Core;
using Vigie.Visual;

namespace Vigie.Views.Pages
{
    /// <summary>Carte d'un moteur dans l'onglet Analyses.</summary>
    public sealed class EngineCard : INotifyPropertyChanged
    {
        private bool _selected;
        private EngineState _state = new EngineState { Ready = false, Text = "Lecture de l'état…" };
        public ScanEngine Engine { get; set; }
        public Action<EngineCard> Picked;
        public string Name => Engine.Name;
        public string Vendor => Engine.Vendor;
        public EngineState State
        {
            get => _state;
            set
            {
                _state = value;
                Raise(nameof(StateText));
                Raise(nameof(Tone));
            }
        }
        public string StateText => _state.Text;
        public int Tone => _state.Tone;
        public bool Selected
        {
            get => _selected;
            set
            {
                if (_selected == value)
                {
                    return;
                }
                _selected = value;
                Raise(nameof(Selected));
                if (value)
                {
                    Picked?.Invoke(this);
                }
            }
        }
        public event PropertyChangedEventHandler PropertyChanged;
        private void Raise(string n) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(n));
    }

    public partial class SecurityPage : UserControl, IPage, IFileDrop
    {
        private const int MaxLines = 600;

        private bool _started, _running, _scanOpen, _spinning;
        private AuditReport _report;

        private readonly List<EngineCard> _cards;
        private EngineCard _card;
        private CancellationTokenSource _cts;
        private ScanOutcome _last;
        private readonly Queue<string> _pending = new Queue<string>();
        private readonly LinkedList<string> _lines = new LinkedList<string>();
        private readonly DispatcherTimer _pump = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        private DateTime _began;
        private long _count;
        private string _countLabel = "";

        public SecurityPage()
        {
            InitializeComponent();
            FTodo.Content = "À traiter";
            FAdmin.Content = "Non vérifiables";
            AdminChip.Visibility = Elevation.IsAdmin ? Visibility.Visible : Visibility.Collapsed;
            ShowRights(null);

            _cards = ScanEngines.All.Select(e => new EngineCard { Engine = e, Picked = OnPicked }).ToList();
            Engines.ItemsSource = _cards;
            DriveBox.ItemsSource = DriveInfo.GetDrives().Where(d => d.IsReady && d.DriveType != DriveType.CDRom).Select(d => d.RootDirectory.FullName).ToList();
            DriveBox.SelectedIndex = 0;
            OfflineHint.Text += Elevation.IsAdmin ? "" : " Exige Vigie élevé.";
            OfflineBtn.IsEnabled = Elevation.IsAdmin;

            _pump.Tick += (s, e) => Flush();
            // Fermer Vigie pendant une analyse ne doit pas laisser un processus orphelin.
            Application.Current.Exit += (s, e) =>
            {
                try
                {
                    _cts?.Cancel();
                }
                catch { }
            };
            Loaded += (s, e) =>
            {
                if (_card == null)
                {
                    _cards[0].Selected = true;
                }
            };
        }

        public void OnEnter()
        {
            if (_started)
            {
                return;
            }
            _started = true;
            _ = Audit();
        }

        // Une analyse continue quand on change de page : elle peut durer des heures.
        public void OnLeave() { }

        private void OnTab(object s, SelectionChangedEventArgs e)
        {
            if (!ReferenceEquals(e.OriginalSource, Tabs))
            {
                return;
            }
            AuditBar.Visibility = Tabs.SelectedItem == AuditTab ? Visibility.Visible : Visibility.Collapsed;
            if (Tabs.SelectedItem == ScanTab && !_scanOpen)
            {
                _scanOpen = true;
                _ = Refresh();
            }
        }

        // ---------- Audit ----------

        private async Task Audit()
        {
            if (_running)
            {
                return;
            }
            _running = true;
            RunBtn.IsEnabled = false;
            ScoreText.Text = "…";
            ScoreUnit.Text = "";
            ScoreLabel.Text = "Audit en cours";
            ScoreHint.Text = "";
            ScoreRing.Value = .22;
            ScoreRing.SetResourceReference(Ring.StrokeProperty, "B.Accent");
            if (Settings.Motion > 0)
            {
                ScoreSpin.BeginAnimation(System.Windows.Media.RotateTransform.AngleProperty, new DoubleAnimation(0, 360, TimeSpan.FromSeconds(1.4)) { RepeatBehavior = RepeatBehavior.Forever });
            }
            if (_report == null)
            {
                Loading.Visibility = Visibility.Visible;
                Scroll.Visibility = Visibility.Collapsed;
            }

            try
            {
                _report = await Task.Run(() => SecurityAudit.Run());
            }
            catch (Exception ex)
            {
                LoadingText.Text = "L'audit n'a pas pu aboutir : " + ex.Message;
                ScoreLabel.Text = "Audit impossible";
                ScoreRing.Value = 0;
                return;
            }
            finally
            {
                ScoreSpin.BeginAnimation(System.Windows.Media.RotateTransform.AngleProperty, null);
                _running = false;
                RunBtn.IsEnabled = true;
            }
            Show();
        }

        private void ShowRights(AuditReport r)
        {
            ElevateBtn.Visibility = Elevation.IsAdmin ? Visibility.Collapsed : Visibility.Visible;
            if (Elevation.IsAdmin)
            {
                RightsTitle.Text = "Vigie tourne en administrateur";
                RightsText.Text = "Tous les contrôles sont lus. Les correctifs s'appliquent après confirmation, sans nouvelle invite.";
                return;
            }
            var n = r?.NeedAdmin ?? 0;
            RightsTitle.Text = "Droits standards";
            RightsText.Text = (n > 0 ? n + " contrôle(s) non vérifiable(s) sans élévation, exclus du score : une mesure absente n'est ni bonne ni mauvaise. " : "") + "La plupart des correctifs demandent aussi l'élévation.";
        }

        private void Show()
        {
            var r = _report;
            var score = r.Score;
            ScoreText.Text = score < 0 ? "—" : score.ToString();
            ScoreUnit.Text = score < 0 ? "" : "sur 100";
            var key = score >= 80 ? "B.Good" : score >= 55 ? "B.Warn" : "B.Bad";
            ScoreRing.SetResourceReference(Ring.StrokeProperty, score < 0 ? "B.Dim" : key);
            var to = Math.Max(0, score) / 100.0;
            if (Settings.Motion > 0)
            {
                ScoreRing.BeginAnimation(Ring.ValueProperty, new DoubleAnimation(0, to, TimeSpan.FromMilliseconds(800)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
            }
            else
            {
                ScoreRing.Value = to;
            }

            ScoreLabel.Text = score < 0 ? "Note indisponible" : r.Bad > 0 ? "Défauts à corriger" : score >= 80 ? "Poste bien durci" : score >= 55 ? "Durcissement partiel" : "Poste exposé";
            ScoreHint.Text = r.Bad + " en défaut · " + r.Warn + " à revoir · " + r.Ok + " conformes";
            Sub.Text = r.Items.Count + " contrôles le " + r.Time.ToString("dd/MM à HH:mm") + (r.Elevated ? ", en administrateur." : ", sans élévation.");

            FTodo.Content = "À traiter (" + (r.Bad + r.Warn) + ")";
            FAdmin.Content = "Non vérifiables (" + r.NeedAdmin + ")";
            FAdmin.Visibility = r.NeedAdmin > 0 ? Visibility.Visible : Visibility.Collapsed;
            ShowRights(r);

            var top = r.Priorities(4);
            Priority.ItemsSource = top;
            PriorityBox.Visibility = top.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            var direct = r.Items.Count(i => i.HasFix);
            PriorityHint.Text = "Les " + top.Count + " points qui pèsent le plus sur " + (r.Bad + r.Warn) + " à traiter. " + direct + " ont un correctif direct, les autres indiquent quoi faire.";

            Loading.Visibility = Visibility.Collapsed;
            Scroll.Visibility = Visibility.Visible;
            Apply();
        }

        private void OnFilter(object s, RoutedEventArgs e) => Apply();

        private void Apply()
        {
            if (_report == null || Groups == null)
            {
                return;
            }
            var g = _report.Groups();
            Func<AuditItem, bool> keep = FTodo.IsChecked == true ? i => i.Todo
                : FAdmin.IsChecked == true ? i => i.Status == AuditStatus.NeedsAdmin
                : (Func<AuditItem, bool>)(i => true);
            foreach (var x in g)
            {
                x.All = x.Items;
                x.Items = x.Items.Where(keep).ToList();
            }
            Groups.ItemsSource = g.Where(x => x.Items.Count > 0).ToList();
            PriorityBox.Visibility = FAll.IsChecked == true && _report.Priorities(1).Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        private void OnRun(object s, RoutedEventArgs e) => _ = Audit();

        private void OnElevate(object s, RoutedEventArgs e)
        {
            if (_cts != null)
            {
                Toast.Show("Une analyse est en cours.", ToastKind.Warn);
                return;
            }
            if (!Elevation.Relaunch("security"))
            {
                Toast.Show("Élévation refusée.", ToastKind.Warn);
            }
        }

        private async void OnFix(object s, RoutedEventArgs e)
        {
            var item = (AuditItem)((Button)s).Tag;
            var f = item.Fix;
            if (f == null)
            {
                return;
            }

            if (!f.User && !Elevation.IsAdmin)
            {
                var up = await Dlg.Confirm("Droits administrateur requis", "Ce correctif modifie un réglage du système. Relancer Vigie avec élévation ?", "Relancer", Risk.Caution);
                if (up)
                {
                    OnElevate(s, e);
                }
                return;
            }

            if (!await Dlg.Confirm(f.Title, "Effets de bord : " + f.Effects + "\n\nAppliquer ce correctif ?", "Appliquer", Risk.Caution))
            {
                return;
            }
            await ActionRunner.Stream(f.Title, ActKind.Ps, f.Script);
            await Audit();
        }

        // ---------- Analyses : préparation ----------

        private async Task Refresh()
        {
            foreach (var c in _cards)
            {
                try
                {
                    c.State = await c.Engine.State();
                }
                catch (Exception ex)
                {
                    c.State = new EngineState { Ready = false, Blocked = true, Tone = 3, Text = "État illisible : " + ex.Message };
                }
            }
            Update();
        }

        private void OnPicked(EngineCard c)
        {
            _card = c;
            var e = c.Engine;
            DName.Text = e.Name;
            DDoes.Text = e.Does;
            DDur.Text = e.Duration;
            DDown.Text = e.Downloads;
            var tool = e.Tool != null;
            DWhereL.Visibility = DWhere.Visibility = tool ? Visibility.Visible : Visibility.Collapsed;
            DWhere.Text = tool ? e.Tool.Dir + "\nDossier temporaire, jamais à côté de Vigie, réservé à votre compte. Tout y est revérifié avant chaque lancement." : "";
            Declared.ItemsSource = e.Declared.ToList();

            var isDef = e is DefenderEngine;
            OptUpdate.Visibility = isDef || e is ClamEngine ? Visibility.Visible : Visibility.Collapsed;
            OptDetect.Visibility = isDef ? Visibility.Visible : Visibility.Collapsed;
            DefenderBox.Visibility = isDef ? Visibility.Visible : Visibility.Collapsed;
            EulaBox.Visibility = e.NeedsEula ? Visibility.Visible : Visibility.Collapsed;
            OptionsBox.Visibility = isDef || e.NeedsEula || e is ClamEngine ? Visibility.Visible : Visibility.Collapsed;
            Update();
        }

        private ScanKind Kind => TFull.IsChecked == true ? ScanKind.Full : TFile.IsChecked == true ? ScanKind.File : TFolder.IsChecked == true ? ScanKind.Folder : TDrive.IsChecked == true ? ScanKind.Drive : ScanKind.Quick;

        /// <summary>Cible retenue pour le moteur choisi, ou le motif qui empêche de lancer.</summary>
        private ScanTarget Target(out string why)
        {
            why = null;
            var e = _card?.Engine;
            if (e == null)
            {
                return null;
            }
            if (e is AutorunsEngine)
            {
                why = e.TargetNote;
                return new ScanTarget { Kind = ScanKind.Full };
            }
            var k = Kind;
            if (!e.Supports.Contains(k))
            {
                why = e.TargetNote;
                return null;
            }
            var t = new ScanTarget { Kind = k };
            if (k == ScanKind.File || k == ScanKind.Folder)
            {
                t.Path = PathBox.Text.Trim().Trim('"');
                if (t.Path.Length == 0)
                {
                    why = "Choisissez un chemin.";
                    return null;
                }
                if (k == ScanKind.File ? !File.Exists(t.Path) : !Directory.Exists(t.Path))
                {
                    why = "Ce chemin n'existe pas.";
                    return null;
                }
            }
            else if (k == ScanKind.Drive)
            {
                t.Path = DriveBox.SelectedItem as string;
            }
            else if (e.TargetNote.Length > 0)
            {
                why = e.TargetNote;
            }
            return t;
        }

        private void Update()
        {
            if (_card == null || StartBtn == null)
            {
                return;
            }
            var e = _card.Engine;
            var st = _card.State;
            var t = Target(out var why);
            var eulaOk = !e.NeedsEula || SysinternalsEngine.EulaAccepted;
            StartBtn.IsEnabled = t != null && st.Ready && eulaOk && _cts == null;
            ToolBtn.Visibility = st.Action != null ? Visibility.Visible : Visibility.Collapsed;
            ToolBtn.Content = (st.Action ?? "") + "…";
            ToolBtn.IsEnabled = eulaOk && _cts == null;
            ElevBtn.Visibility = e.NeedsAdmin && !Elevation.IsAdmin ? Visibility.Visible : Visibility.Collapsed;
            OptDetect.IsEnabled = t != null && t.HasPath;
            Blocker.Text = !eulaOk ? "Acceptez la licence pour continuer." : !st.Ready ? st.Text : why ?? "";
            PathBox.ToolTip = PathBox.Text;
        }

        private void OnTarget(object s, RoutedEventArgs e)
        {
            if (PathRow == null)
            {
                return;
            }
            var path = TFile.IsChecked == true || TFolder.IsChecked == true;
            PathRow.Visibility = path ? Visibility.Visible : Visibility.Collapsed;
            DriveBox.Visibility = TDrive.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
            Update();
        }

        private void OnPathText(object s, TextChangedEventArgs e) => Update();
        private void OnDrive(object s, SelectionChangedEventArgs e) => Update();
        private void OnOption(object s, RoutedEventArgs e) => Update();

        private void OnEula(object s, RoutedEventArgs e)
        {
            SysinternalsEngine.EulaAccepted = OptEula.IsChecked == true;
            _ = Refresh();
        }

        private void OnTerms(object s, RoutedEventArgs e)
        {
            try
            {
                Process.Start(new ProcessStartInfo(SysinternalsEngine.Terms) { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                Toast.Show("Ouverture impossible : " + ex.Message, ToastKind.Warn);
            }
        }

        private void OnBrowse(object s, RoutedEventArgs e)
        {
            var h = new WindowInteropHelper(Application.Current.MainWindow).Handle;
            if (TFolder.IsChecked == true)
            {
                string p = null;
                try
                {
                    p = FolderPicker.Pick("Dossier à analyser", h);
                }
                catch (Exception ex)
                {
                    Toast.Show(ex.Message, ToastKind.Warn);
                }
                if (p != null)
                {
                    PathBox.Text = p;
                }
                return;
            }
            var d = new OpenFileDialog { Title = "Fichier à analyser", CheckFileExists = true };
            if (d.ShowDialog(Application.Current.MainWindow) == true)
            {
                PathBox.Text = d.FileName;
            }
        }

        private void OnDragOver(object s, DragEventArgs e)
        {
            e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
            e.Handled = true;
        }

        private void OnDrop(object s, DragEventArgs e)
        {
            if (e.Data.GetData(DataFormats.FileDrop) is string[] f && f.Length > 0)
            {
                AcceptFile(f[0]);
            }
        }

        public void AcceptFile(string path)
        {
            Tabs.SelectedItem = ScanTab;
            if (Directory.Exists(path))
            {
                TFolder.IsChecked = true;
            }
            else
            {
                TFile.IsChecked = true;
            }
            PathBox.Text = path;
        }

        // ---------- Téléchargement ----------

        private async void OnTool(object s, RoutedEventArgs e)
        {
            var card = _card;
            if (card?.Engine.Tool == null)
            {
                return;
            }
            if (card.State.NeedsTool)
            {
                if (!await Download(card.Engine))
                {
                    return;
                }
                await Refresh();
                if (!(card.Engine is ClamEngine) || ClamEngine.HasDb)
                {
                    return;
                }
            }
            if (card.Engine is ClamEngine clam)
            {
                await UpdateBase(clam);
            }
        }

        private async Task<bool> Download(ScanEngine engine)
        {
            var t = engine.Tool;
            ToolProbe p;
            ToolBtn.IsEnabled = false;
            try
            {
                p = await ToolFetcher.Probe(t);
            }
            catch (Exception ex)
            {
                p = new ToolProbe { Error = ex.Message };
            }
            finally
            {
                ToolBtn.IsEnabled = true;
            }
            if (!p.Ok)
            {
                Toast.Show("Source injoignable : " + p.Error, ToastKind.Error);
                return false;
            }

            var check = t.HashAllowed
                ? "Signature attendue : " + string.Join(" ou ", t.Publishers.Take(1)) + ". À défaut, l'empreinte SHA-256 publiée par GitHub fait foi. La signature GPG n'est pas contrôlée."
                : "Signature attendue : " + string.Join(" ou ", t.Publishers) + ". Refus d'exécuter sinon.";
            var msg = "Source : " + p.Url + "\nPassage par : " + string.Join(" > ", p.Hops.Distinct()) + (p.Version.Length > 0 ? "\nVersion : " + p.Version : "") +
                "\nTaille : " + Fmt.Size(p.Size) + "\nDestination : " + t.Dir + "\n\n" + check + "\nPlacé dans un dossier temporaire et non à côté de Vigie. Rien n'est lancé à ce stade.";
            if (!await Dlg.Confirm("Télécharger " + t.Name + " ?", msg, "Télécharger", Risk.Caution))
            {
                return false;
            }

            BeginRun("Téléchargement", t.Name, "Téléchargement en cours");
            var ct = _cts.Token;
            var ok = false;
            try
            {
                await ToolFetcher.Install(t, p, (got, total) => Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (total > 0)
                    {
                        Spin(false);
                        Bar.Value = (double)got / total;
                    }
                    RunStats.Text = Fmt.Size(got) + (total > 0 ? " sur " + Fmt.Size(total) : "");
                }), DispatcherPriority.Background), Log, ct);
                ok = true;
                Journal.Note("Outil téléchargé : " + t.Name, "Depuis " + p.Url + " vers " + t.Dir);
            }
            catch (OperationCanceledException)
            {
                Toast.Show("Téléchargement annulé.", ToastKind.Info);
            }
            catch (ToolRefused ex)
            {
                Refused(t.Name, ex.Message);
            }
            catch (Exception ex)
            {
                Refused(t.Name, ex.Message);
            }
            finally
            {
                EndRun();
            }
            if (ok)
            {
                ClosePanel();
            }
            return ok;
        }

        private void Refused(string name, string why)
        {
            Toast.Show(why, ToastKind.Error);
            Journal.Note("Outil refusé : " + name, why, JournalLevel.Warning);
            Log("Refusé : " + why);
            Flush();
            RunTitle.Text = "Refusé";
            RunSummary.Text = why;
            BackBtn.Visibility = Visibility.Visible;
        }

        private async Task UpdateBase(ClamEngine clam)
        {
            var first = !ClamEngine.HasDb;
            var msg = (first ? "Plus de 200 Mo à télécharger" : "Seules les nouveautés sont téléchargées") + " depuis database.clamav.net, par freshclam, qui contrôle la signature de chaque base.\n\nDestination : " + ClamEngine.DbDir;
            if (!await Dlg.Confirm(first ? "Télécharger la base de signatures ?" : "Mettre à jour la base ?", msg, "Télécharger", Risk.Caution))
            {
                return;
            }

            BeginRun("Base de signatures", "ClamAV", "Téléchargement en cours");
            try
            {
                var r = await clam.UpdateDb(Log, _cts.Token);
                Journal.Note("Base ClamAV", r.Canceled ? "Annulé." : "freshclam terminé, code " + r.Code + ".", r.Code == 0 ? JournalLevel.Info : JournalLevel.Warning);
                if (r.Canceled || r.Code == 0)
                {
                    ClosePanel();
                }
                else
                {
                    Flush();
                    RunTitle.Text = "Mise à jour échouée";
                    RunSummary.Text = "freshclam s'est arrêté avec le code " + r.Code + ". Le détail est dans la sortie.";
                    BackBtn.Visibility = Visibility.Visible;
                }
            }
            catch (ToolRefused ex)
            {
                Refused("ClamAV", ex.Message);
            }
            catch (Exception ex)
            {
                Refused("ClamAV", ex.Message);
            }
            finally
            {
                EndRun();
            }
            await Refresh();
        }

        // ---------- Déroulement ----------

        private void Log(string line)
        {
            lock (_pending)
            {
                _pending.Enqueue(line);
                while (_pending.Count > MaxLines)
                {
                    _pending.Dequeue();
                }
            }
        }

        private void Flush()
        {
            string[] add;
            lock (_pending)
            {
                add = _pending.ToArray();
                _pending.Clear();
            }
            if (_cts != null)
            {
                var span = DateTime.Now - _began;
                RunStats.Text = (_spinning ? (span.TotalSeconds < 60 ? (int)span.TotalSeconds + " s" : Fmt.Span(span)) : RunStats.Text) + (_count > 0 ? " · " + _count.ToString("N0") + " " + _countLabel : "");
            }
            if (add.Length == 0)
            {
                return;
            }
            foreach (var x in add)
            {
                _lines.AddLast(x);
            }
            while (_lines.Count > MaxLines)
            {
                _lines.RemoveFirst();
            }
            var atEnd = Output.VerticalOffset + Output.ViewportHeight >= Output.ExtentHeight - 20;
            Output.Text = string.Join("\n", _lines);
            if (atEnd)
            {
                Output.ScrollToEnd();
            }
        }

        private void BeginRun(string label, string title, string summary)
        {
            _cts = new CancellationTokenSource();
            _began = DateTime.Now;
            _count = 0;
            lock (_pending)
            {
                _pending.Clear();
            }
            _lines.Clear();
            Output.Text = "";
            RunLabel.Text = label.ToUpperInvariant();
            RunTitle.Text = title;
            RunSummary.Text = summary;
            RunStats.Text = "";
            Bar.Visibility = Visibility.Visible;
            Spin(true);
            CancelBtn.Visibility = Visibility.Visible;
            CancelBtn.IsEnabled = true;
            BackBtn.Visibility = Visibility.Collapsed;
            FindingsBox.Visibility = TraceBox.Visibility = Visibility.Collapsed;
            TraceRow.Height = new GridLength(0);
            PickView.Visibility = Visibility.Collapsed;
            RunView.Visibility = Visibility.Visible;
            _pump.Start();
        }

        private void EndRun()
        {
            _pump.Stop();
            Flush();
            _cts?.Dispose();
            _cts = null;
            CancelBtn.Visibility = Visibility.Collapsed;
            Spin(false);
            Bar.Visibility = Visibility.Collapsed;
        }

        /// <summary>La barre n'a pas d'état indéterminé animé dans le thème : un va-et-vient montre que le travail continue, sans promettre un pourcentage.</summary>
        private void Spin(bool on)
        {
            _spinning = on;
            Bar.BeginAnimation(System.Windows.Controls.Primitives.RangeBase.ValueProperty, null);
            Bar.Value = 0;
            if (on && Settings.Motion > 0)
            {
                Bar.BeginAnimation(System.Windows.Controls.Primitives.RangeBase.ValueProperty, new DoubleAnimation(0, 1, TimeSpan.FromSeconds(1.6)) { AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever });
            }
        }

        private void ClosePanel()
        {
            RunView.Visibility = Visibility.Collapsed;
            PickView.Visibility = Visibility.Visible;
        }

        private void OnCancel(object s, RoutedEventArgs e)
        {
            CancelBtn.IsEnabled = false;
            RunSummary.Text = "Arrêt du processus…";
            // Hors du fil UI : taskkill peut prendre quelques secondes.
            var c = _cts;
            Task.Run(() =>
            {
                try
                {
                    c?.Cancel();
                }
                catch { }
            });
        }

        private void OnBack(object s, RoutedEventArgs e)
        {
            ClosePanel();
            _ = Refresh();
        }

        private async void OnStart(object s, RoutedEventArgs e)
        {
            var card = _card;
            var t = Target(out _);
            if (card == null || t == null)
            {
                return;
            }
            var engine = card.Engine;
            if (engine is MsertEngine && !await Dlg.Confirm("Lancer Safety Scanner ?", "L'outil s'ouvre dans sa propre fenêtre et peut retirer ce qu'il trouve, selon ses règles. Vigie ne pilote pas ce choix.", "Lancer", Risk.Caution))
            {
                return;
            }
            await Launch(engine, t, new ScanOptions { UpdateFirst = OptUpdate.IsChecked == true && OptUpdate.Visibility == Visibility.Visible, DetectOnly = OptDetect.IsChecked == true && t.HasPath });
        }

        /// <summary>Déroule une analyse et affiche le bilan, avec les traces réellement constatées.</summary>
        public async Task Launch(ScanEngine engine, ScanTarget t, ScanOptions o)
        {
            var decl = engine.Declared.ToList();
            var snap = await Task.Run(() => TraceSnapshot.Take(decl));
            BeginRun(engine.Name, t.Label, "Analyse en cours. Vous pouvez changer de page, elle continue.");
            _countLabel = engine is ClamEngine ? "fichiers" : "lignes";
            var r = new ScanOutcome { Engine = engine, Target = t };
            var ct = _cts.Token;
            Action<long> tick = n => _count = n;
            try
            {
                await Task.Run(() => engine.Run(t, o, r, Log, tick, ct));
            }
            catch (ToolRefused ex)
            {
                r.Failed = true;
                r.Error = ex.Message;
            }
            catch (OperationCanceledException)
            {
                r.Canceled = true;
            }
            catch (Exception ex)
            {
                r.Failed = true;
                r.Error = ex.Message;
            }
            r.End = DateTime.Now;
            EndRun();
            r.Traces = await Task.Run(() => snap.Diff(decl, r.ExtraTraces));

            Journal.Note("Analyse " + engine.Name + " : " + r.Title, t.Label + "\n" + r.Summary + (r.Extra.Length > 0 ? "\n" + r.Extra : "") + string.Concat(r.Findings.Take(50).Select(f => "\n- " + f.Name + " | " + f.Status + " | " + f.Path)),
                r.Failed || r.Threats ? JournalLevel.Warning : JournalLevel.Info);
            ShowResult(r);
        }

        public void ShowResult(ScanOutcome r)
        {
            _last = r;
            PickView.Visibility = Visibility.Collapsed;
            RunView.Visibility = Visibility.Visible;
            CancelBtn.Visibility = Visibility.Collapsed;
            BackBtn.Visibility = Visibility.Visible;
            Bar.Visibility = Visibility.Collapsed;
            RunLabel.Text = (r.Target == null ? r.Engine.Name : r.Engine.Name + " · " + r.Target.Label).ToUpperInvariant();
            RunTitle.Text = r.Title;
            RunSummary.Text = r.Summary + (r.Extra.Length > 0 ? " " + r.Extra : "");
            var span = r.End - r.Start;
            RunStats.Text = r.HistoryMode ? "" : "Durée " + (span.TotalSeconds < 60 ? "moins d'une minute" : Fmt.Span(span)) + (r.ReportPath != null ? " · rapport : " + r.ReportPath : "");
            FindingsTitle.Text = r.Engine.IsAntivirus ? "Menaces signalées" : "Éléments à examiner";
            Findings.ItemsSource = r.Findings;
            FindingsBox.Visibility = r.Findings.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            Traces.ItemsSource = r.Traces;
            var hasTraces = r.Traces.Count > 0;
            TraceBox.Visibility = hasTraces ? Visibility.Visible : Visibility.Collapsed;
            TraceRow.Height = hasTraces ? new GridLength(1.3, GridUnitType.Star) : new GridLength(0);
            EvidenceBox.Visibility = r.Threats ? Visibility.Visible : Visibility.Collapsed;
        }

        private void OnOpenFinding(object s, RoutedEventArgs e)
        {
            var f = (ScanFinding)((Button)s).Tag;
            try
            {
                if (File.Exists(f.Path))
                {
                    Process.Start(Sh.Explorer, "/select,\"" + f.Path.Replace("\"", "") + "\"");
                }
                else
                {
                    Process.Start(Sh.Explorer, "\"" + Path.GetDirectoryName(f.Path).Replace("\"", "") + "\"");
                }
            }
            catch (Exception ex)
            {
                Toast.Show("Ouverture impossible : " + ex.Message, ToastKind.Warn);
            }
        }

        private void OnAutopsy(object s, RoutedEventArgs e)
        {
            var f = (ScanFinding)((Button)s).Tag;
            FilesPage.PendingFile = f.Path;
            Nav.Go("files");
        }

        private async void OnHistory(object s, RoutedEventArgs e)
        {
            var r = new ScanOutcome { Engine = _cards[0].Engine, HistoryMode = true };
            r.Findings = await DefenderEngine.History();
            Output.Text = "";
            ShowResult(r);
        }

        private async void OnOffline(object s, RoutedEventArgs e)
        {
            if (!await Dlg.Confirm("Analyse hors ligne Defender", "Windows va redémarrer tout de suite, sans autre avertissement, puis analyser le poste pendant 15 minutes environ avant de revenir. Enregistrez votre travail et fermez vos applications.\n\nLes résultats seront dans l'historique Defender.", "Redémarrer et analyser", Risk.Danger))
            {
                return;
            }
            Journal.Note("Analyse hors ligne Defender", "Lancée par l'utilisateur, redémarrage demandé.", JournalLevel.Warning);
            var r = await DefenderEngine.Offline(null);
            if (!r.Ok)
            {
                Toast.Show("Refusé : " + r.Err.Trim(), ToastKind.Error);
            }
        }

        private async void OnApplyTraces(object s, RoutedEventArgs e)
        {
            var r = _last;
            var pick = r?.Traces.Where(t => t.Delete && t.CanDelete).ToList();
            if (pick == null || pick.Count == 0)
            {
                Toast.Show("Rien n'est coché : tout est conservé.", ToastKind.Info);
                return;
            }

            var body = string.Join("\n", pick.Select(t => "- " + t.Label + (t.Size > 0 ? " (" + t.SizeText + ")" : "") + " : " + t.Path));
            var ev = pick.Where(t => t.Evidence).ToList();
            if (ev.Count > 0)
            {
                body += r.Threats
                    ? "\n\nAttention : une menace a été signalée, " + ev.Count + " de ces éléments sont des preuves. Une fois supprimés, on ne pourra plus reconstituer ce qui s'est passé."
                    : "\n\n" + ev.Count + " de ces éléments sont des historiques ou des rapports.";
            }
            if (!await Dlg.Confirm("Supprimer " + pick.Count + " trace(s) ?", body, "Supprimer", ev.Count > 0 && r.Threats ? Risk.Danger : Risk.Caution))
            {
                return;
            }

            var done = new StringBuilder();
            foreach (var t in pick)
            {
                var res = await Task.Run(() => TraceSnapshot.Remove(t));
                t.Result = res;
                t.Delete = false;
                if (res == "Supprimé")
                {
                    t.CanDelete = false;
                }
                done.AppendLine(t.Label + " : " + res + " (" + t.Path + ")");
            }
            RefreshTraceList();
            try
            {
                if (Directory.Exists(ToolFetcher.BaseDir) && !Directory.EnumerateFileSystemEntries(ToolFetcher.BaseDir).Any(x => Directory.Exists(x) ? Directory.EnumerateFileSystemEntries(x).Any() : true))
                {
                    Directory.Delete(ToolFetcher.BaseDir, true);
                }
            }
            catch { }
            Journal.Note("Traces supprimées à la demande", done.ToString().TrimEnd());
            _ = Refresh();
        }

        private void RefreshTraceList()
        {
            Traces.ItemsSource = null;
            Traces.ItemsSource = _last.Traces;
        }
    }
}

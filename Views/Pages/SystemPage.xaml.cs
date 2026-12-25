using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Threading;
using Vigie.Core;

namespace Vigie.Views.Pages
{
    public partial class SystemPage : UserControl, IPage
    {
        private const int TabProc = 0, TabSvc = 1, TabStart = 2, TabDrv = 3;

        private readonly ObservableCollection<ProcRow> _procs = new ObservableCollection<ProcRow>();
        private readonly ObservableCollection<SvcRow> _svcs = new ObservableCollection<SvcRow>();
        private readonly List<StartupItem> _start = new List<StartupItem>();
        private readonly ListCollectionView _procView, _svcView, _startView;

        private readonly DispatcherTimer _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        private readonly Stopwatch _clock = new Stopwatch();
        private readonly Dictionary<(int, long), long> _ticks = new Dictionary<(int, long), long>();
        private readonly Dictionary<(int, long), (string Path, string User, string Company)> _meta = new Dictionary<(int, long), (string, string, string)>();
        private readonly bool[] _started = new bool[4];
        private readonly string[] _status = new string[4];
        private readonly bool[] _busy = new bool[4];

        private bool _visible, _sampling, _signing, _svcUserSorted;

        public SystemPage()
        {
            InitializeComponent();

            _procView = (ListCollectionView)CollectionViewSource.GetDefaultView(_procs);
            _procView.Filter = o => Match((ProcRow)o);
            // Le tri suit les valeurs qui changent, et les lignes gardent leur identité : sélection et défilement survivent.
            _procView.IsLiveSorting = true;
            _procView.SortDescriptions.Add(new SortDescription(nameof(ProcRow.Memory), ListSortDirection.Descending));
            ProcGrid.ItemsSource = _procView;
            ProcMem.SortDirection = ListSortDirection.Descending;

            _svcView = (ListCollectionView)CollectionViewSource.GetDefaultView(_svcs);
            _svcView.Filter = o => Match((SvcRow)o);
            ApplySvcSort();
            SvcGrid.ItemsSource = _svcView;

            _startView = new ListCollectionView(_start) { Filter = o => Match((StartupItem)o) };
            StartGrid.ItemsSource = _startView;

            Drivers.Status = (text, busy) => SetStatus(TabDrv, text, busy);
            Drivers.Summary = text => Sub.Text = text;

            SvcType.ItemsSource = new[] { "Automatique", "Automatique (différé)", "Manuel", "Désactivé" };
            SvcType.SelectedIndex = 2;
            SvcAdmin.Visibility = Elevation.IsAdmin ? Visibility.Collapsed : Visibility.Visible;
            SvcActions.IsEnabled = false;
            _timer.Tick += async (s, e) => await Sample();
        }

        public void OnEnter()
        {
            _visible = true;
            if (Application.Current?.MainWindow is Window w)
            {
                w.PreviewKeyDown += OnWindowKey;
            }
            Ensure();
        }

        public void OnLeave()
        {
            _visible = false;
            if (Application.Current?.MainWindow is Window w)
            {
                w.PreviewKeyDown -= OnWindowKey;
            }
            _timer.Stop();
            _clock.Reset();
        }

        private void OnTab(object s, SelectionChangedEventArgs e)
        {
            if (e.Source == Tabs)
            {
                Ensure();
            }
        }

        private void Ensure()
        {
            if (!_visible)
            {
                return;
            }
            var tab = Tabs.SelectedIndex;
            if (tab == TabProc)
            {
                if (!_timer.IsEnabled)
                {
                    _timer.Start();
                    _ = Sample();
                }
            }
            else
            {
                _timer.Stop();
            }

            if (tab >= 0 && !_started[tab])
            {
                _started[tab] = true;
                switch (tab)
                {
                    case TabSvc:
                        _ = LoadServices();
                        break;
                    case TabStart:
                        _ = LoadStartup();
                        break;
                    case TabDrv:
                        Drivers.Start();
                        break;
                }
            }
            UpdateOverlay();
        }

        /// <summary>Un seul indicateur pour les quatre onglets : il reflète celui qui est affiché.</summary>
        private void UpdateOverlay()
        {
            var t = Tabs.SelectedIndex;
            if (t < 0)
            {
                return;
            }
            var text = _status[t];
            Overlay.Visibility = text == null ? Visibility.Collapsed : Visibility.Visible;
            OverlayText.Text = text ?? "";
            LoadRing.Visibility = _busy[t] ? Visibility.Visible : Visibility.Collapsed;
            PageKit.Spin(LoadRing, _busy[t] && text != null);
        }

        private void SetStatus(int tab, string text, bool busy = false)
        {
            _status[tab] = text;
            _busy[tab] = busy;
            UpdateOverlay();
        }

        // ---------- Recherche ----------

        private bool Match(ProcRow p)
        {
            var q = ProcSearch.Query;
            return q.Length == 0 || PageKit.Has(p.Name, q) || p.Pid.ToString() == q || PageKit.Has(p.User, q) || PageKit.Has(p.Company, q) || PageKit.Has(p.Path, q);
        }

        private bool Match(SvcRow s)
        {
            if (SvcRunning.IsChecked == true && !s.Running)
            {
                return false;
            }
            if (SvcStopped.IsChecked == true && !s.Stopped)
            {
                return false;
            }
            if (SvcAutoStop.IsChecked == true && !s.AutoStopped)
            {
                return false;
            }
            if (SvcThird.IsChecked == true && !s.NonMicrosoft)
            {
                return false;
            }
            var q = SvcSearch.Query;
            return q.Length == 0 || PageKit.Has(s.Display, q) || PageKit.Has(s.Name, q) || PageKit.Has(s.Description, q) ||
                   PageKit.Has(s.Account, q) || PageKit.Has(s.Company, q) || PageKit.Has(s.Path, q);
        }

        private bool Match(StartupItem i)
        {
            var q = StartSearch.Query;
            return q.Length == 0 || PageKit.Has(i.Name, q) || PageKit.Has(i.Command, q) || PageKit.Has(i.Publisher, q) || PageKit.Has(i.Source, q);
        }

        private void OnSearch(object s, TextChangedEventArgs e) => ApplyFilters();

        private void ApplyFilters()
        {
            _procView?.Refresh();
            _svcView?.Refresh();
            _startView?.Refresh();
            Empty(TabSvc, _svcView, _svcs.Count);
            Empty(TabStart, _startView, _start.Count);
            if (_procs.Count > 0)
            {
                Empty(TabProc, _procView, _procs.Count);
            }
            UpdateCounts();
            UpdateOverlay();
        }

        private void UpdateCounts()
        {
            ProcSearch.Count = Counted(_procView, _procs.Count, ProcSearch.Query, "processus");
            SvcSearch.Count = Counted(_svcView, _svcs.Count, SvcSearch.Query, "services");
            StartSearch.Count = Counted(_startView, _start.Count, StartSearch.Query, "entrées");
        }

        private static string Counted(ListCollectionView view, int total, string query, string unit) =>
            total == 0 ? "" : query.Length == 0 ? view.Count + " " + unit : view.Count + " sur " + total;

        /// <summary>Au niveau de la fenêtre : juste après un clic sur le dock, le focus n'est pas dans la page.</summary>
        private void OnWindowKey(object s, KeyEventArgs e)
        {
            if (e.Key != Key.F || Keyboard.Modifiers != ModifierKeys.Control || !IsVisible)
            {
                return;
            }
            if (s is MainWindow w && (w.DialogHost.Visibility == Visibility.Visible || w.Palette.Visibility == Visibility.Visible))
            {
                return;
            }
            switch (Tabs.SelectedIndex)
            {
                case TabProc:
                    ProcSearch.FocusInput();
                    break;
                case TabSvc:
                    SvcSearch.FocusInput();
                    break;
                case TabStart:
                    StartSearch.FocusInput();
                    break;
                case TabDrv:
                    Drivers.FocusSearch();
                    break;
            }
            e.Handled = true;
        }

        private void Empty(int tab, ListCollectionView view, int total)
        {
            if (_busy[tab] || total == 0)
            {
                return;
            }
            _status[tab] = view.Count == 0 ? "Aucun résultat pour ce filtre." : null;
        }

        private void OnElevate(object s, RoutedEventArgs e)
        {
            if (!Elevation.Relaunch(Nav.CurrentId))
            {
                Toast.Show("Élévation refusée.", ToastKind.Warn);
            }
        }

        private void OnRowRightClick(object s, System.Windows.Input.MouseButtonEventArgs e) => PageKit.SelectRowUnderMouse(s, e);

        // ---------- Processus ----------

        private async Task Sample()
        {
            if (_sampling)
            {
                return;
            }
            _sampling = true;
            if (_procs.Count == 0)
            {
                SetStatus(TabProc, "Lecture des processus…", true);
            }
            try
            {
                var elapsed = _clock.Elapsed.TotalSeconds;
                _clock.Restart();
                var fresh = await Task.Run(() => ReadProcesses(elapsed));
                if (!_visible)
                {
                    return;
                }
                PageKit.Sync(_procs, fresh, p => (p.Pid, p.Created), (o, n) =>
                {
                    o.Cpu = n.Cpu;
                    o.Memory = n.Memory;
                    o.User = n.User;
                    o.Path = n.Path;
                    o.Company = n.Company;
                });
                TopCpu.ItemsSource = fresh.Where(p => p.Pid != 0).OrderByDescending(p => p.Cpu).Take(5)
                    .Select(p => new TopItem { Name = p.Name, Value = p.CpuText + " %", Level = p.CpuLevel }).ToList();
                TopRam.ItemsSource = fresh.OrderByDescending(p => p.Memory).Take(5)
                    .Select(p => new TopItem { Name = p.Name, Value = p.MemoryText, Level = p.MemLevel }).ToList();
                ProcFoot.Text = "Clic droit pour agir · rafraîchi toutes les 2 s";
                // Les signatures alimentent les couleurs : chaque nouvel exécutable est vérifié une fois, le cache évite de repasser.
                var unsigned = _procs.Where(p => p.Signature.Length == 0 && p.OnDisk).ToList();
                if (unsigned.Count > 0)
                {
                    _ = Sign(unsigned);
                }
                UpdateCounts();
                SetStatus(TabProc, fresh.Count == 0 ? "Lecture des processus indisponible sur ce système." : null);
            }
            catch (Exception ex)
            {
                SetStatus(TabProc, "Processus indisponibles : " + ex.Message);
            }
            finally
            {
                _sampling = false;
            }
        }

        private List<ProcRow> ReadProcesses(double elapsed)
        {
            var snap = SysTools.Snapshot();
            var cores = Math.Max(1, Environment.ProcessorCount);
            var list = new List<ProcRow>(snap.Count);
            var seen = new HashSet<(int, long)>();
            foreach (var s in snap)
            {
                var key = (s.Pid, s.Created);
                seen.Add(key);
                if (!_meta.TryGetValue(key, out var m))
                {
                    var path = SysTools.ImagePath(s.Pid);
                    _meta[key] = m = (path, SysTools.OwnerOf(s.Pid), SysTools.CompanyOf(path));
                }
                var cpu = 0.0;
                if (_ticks.TryGetValue(key, out var last) && elapsed > .2)
                {
                    cpu = Math.Min(1, (s.Ticks - last) / (elapsed * TimeSpan.TicksPerSecond * cores));
                }
                _ticks[key] = s.Ticks;
                list.Add(new ProcRow
                {
                    Pid = s.Pid, Parent = s.Parent, Session = s.Session, Created = s.Created, Name = s.Name,
                    Cpu = cpu, Memory = s.WsPrivate, Path = m.Path, User = m.User, Company = m.Company
                });
            }
            foreach (var k in _ticks.Keys.Where(k => !seen.Contains(k)).ToList())
            {
                _ticks.Remove(k);
                _meta.Remove(k);
            }
            return list;
        }

        private ProcRow SelectedProc => ProcGrid.SelectedItem as ProcRow;

        /// <summary>CPU et mémoire : le plus gourmand d'abord dès le premier clic, c'est ce qu'on y cherche.</summary>
        private void OnProcSorting(object s, DataGridSortingEventArgs e)
        {
            if (e.Column.SortDirection == null && (e.Column == ProcCpu || e.Column == ProcMem))
            {
                e.Column.SortDirection = ListSortDirection.Ascending;
            }
        }

        private void OnProcMenu(object s, ContextMenuEventArgs e)
        {
            if (SelectedProc == null)
            {
                e.Handled = true;
            }
        }

        private static string Denied(string err) =>
            err != null && err.IndexOf("refus", StringComparison.OrdinalIgnoreCase) >= 0 && !Elevation.IsAdmin
                ? "Accès refusé : ce processus exige Vigie en administrateur." : err;

        private async void OnKill(object s, RoutedEventArgs e)
        {
            var p = SelectedProc;
            if (p == null)
            {
                return;
            }
            if (SysTools.IsCritical(p.Name))
            {
                Toast.Show(p.Name + " est un processus critique de Windows : sa terminaison provoquerait un arrêt du système. Refusé.", ToastKind.Error);
                return;
            }
            if (!await Dlg.Confirm("Terminer " + p.Name, "PID " + p.Pid + "\n" + p.Path + "\n\nLe travail non enregistré de ce processus sera perdu.", "Terminer", Risk.Danger))
            {
                return;
            }
            var err = await Task.Run(() => SysTools.Kill(p));
            Report(p.Name + " (PID " + p.Pid + ")", err);
        }

        private async void OnKillTree(object s, RoutedEventArgs e)
        {
            var p = SelectedProc;
            if (p == null)
            {
                return;
            }
            var tree = SysTools.TreeOf(p, _procs);
            var bad = tree.FirstOrDefault(x => SysTools.IsCritical(x.Name));
            if (bad != null)
            {
                Toast.Show("L'arbre contient " + bad.Name + ", processus critique de Windows. Refusé.", ToastKind.Error);
                return;
            }
            var names = string.Join("\n", tree.Take(14).Select(x => x.Name + " (" + x.Pid + ")")) + (tree.Count > 14 ? "\n… et " + (tree.Count - 14) + " autres" : "");
            if (!await Dlg.Confirm("Terminer l'arbre de " + p.Name, tree.Count + " processus seront terminés :\n\n" + names, "Tout terminer", Risk.Danger))
            {
                return;
            }
            var errors = new List<string>();
            foreach (var x in tree)
            {
                var err = await Task.Run(() => SysTools.Kill(x));
                if (err != null)
                {
                    errors.Add(x.Name + " : " + Denied(err));
                }
            }
            Report("arbre de " + p.Name + " (" + tree.Count + " processus)", errors.Count == 0 ? null : string.Join("\n", errors));
        }

        private void Report(string what, string err)
        {
            if (err == null)
            {
                Journal.Note("Processus terminé : " + what, null, JournalLevel.Success);
                Toast.Show("Terminé : " + what, ToastKind.Success);
            }
            else
            {
                Journal.Note("Échec de terminaison : " + what, err, JournalLevel.Error);
                Toast.Show(Denied(err), ToastKind.Error);
            }
        }

        private void OnProcReveal(object s, RoutedEventArgs e)
        {
            var p = SelectedProc;
            if (p == null)
            {
                return;
            }
            if (p.Path.Length == 0 || !File.Exists(p.Path))
            {
                Toast.Show("Emplacement inconnu pour ce processus.", ToastKind.Warn);
            }
            else
            {
                SysTools.Reveal(p.Path);
            }
        }

        private void OnProcAutopsy(object s, RoutedEventArgs e)
        {
            var p = SelectedProc;
            if (p == null || p.Path.Length == 0)
            {
                Toast.Show("Emplacement inconnu pour ce processus.", ToastKind.Warn);
                return;
            }
            FilesPage.PendingFile = p.Path;
            Nav.Go("files");
        }

        private async void OnProcSign(object s, RoutedEventArgs e)
        {
            var p = SelectedProc;
            if (p != null)
            {
                await Sign(new[] { p });
            }
        }

        private async Task Sign(IList<ProcRow> rows)
        {
            if (_signing)
            {
                return;
            }
            _signing = true;
            foreach (var r in rows.Where(x => x.Signature.Length == 0))
            {
                r.Signature = "…";
            }
            try
            {
                var map = await SysTools.Signatures(rows.Select(r => r.Path));
                foreach (var r in rows)
                {
                    r.Signature = map.TryGetValue(r.Path ?? "", out var i) ? i.Text : r.Path.Length == 0 ? "Chemin inconnu" : "Non vérifiable";
                }
            }
            catch
            {
                // Vérification de fond : pas de toast à chaque nouveau processus, la colonne dit déjà ce qui manque.
                foreach (var r in rows.Where(x => x.Signature == "…"))
                {
                    r.Signature = "Non vérifiable";
                }
            }
            _signing = false;
        }

        private void OnPriority(object s, RoutedEventArgs e)
        {
            var p = SelectedProc;
            if (p == null || !Enum.TryParse<ProcessPriorityClass>((string)((MenuItem)s).Tag, out var level))
            {
                return;
            }
            try
            {
                using var h = Process.GetProcessById(p.Pid);
                h.PriorityClass = level;
                Journal.Note("Priorité de " + p.Name + " (PID " + p.Pid + ")", level.ToString(), JournalLevel.Success);
                Toast.Show("Priorité modifiée.", ToastKind.Success);
            }
            catch (Exception ex)
            {
                Journal.Note("Échec du changement de priorité : " + p.Name, ex.Message, JournalLevel.Error);
                Toast.Show(Denied(ex.Message), ToastKind.Error);
            }
        }

        // ---------- Services ----------

        private async Task LoadServices()
        {
            SetStatus(TabSvc, "Lecture des services…", true);
            try
            {
                var fresh = await Task.Run(() => SysTools.Services());
                PageKit.Sync(_svcs, fresh, x => x.Name, (o, n) =>
                {
                    o.ExitCode = n.ExitCode;
                    o.SpecificExit = n.SpecificExit;
                    o.StartMode = n.StartMode;
                    o.Delayed = n.Delayed;
                    o.State = n.State;
                });
                SvcCounts();
                _svcView.Refresh();
                UpdateCounts();
                SetStatus(TabSvc, fresh.Count == 0 ? "Services indisponibles (WMI ne répond pas)." : null);
                ShowSvc(SvcGrid.SelectedItem as SvcRow);
            }
            catch (Exception ex)
            {
                SetStatus(TabSvc, "Services indisponibles : " + ex.Message);
            }
        }

        private void SvcCounts()
        {
            var stopped = _svcs.Count(x => x.AutoStopped);
            var failed = _svcs.Count(x => x.Failed);
            SvcAll.Content = "Tous (" + _svcs.Count + ")";
            SvcRunning.Content = "En cours (" + _svcs.Count(x => x.Running) + ")";
            SvcStopped.Content = "Arrêtés (" + _svcs.Count(x => x.Stopped) + ")";
            SvcAutoStop.Content = "Automatiques arrêtés (" + stopped + (failed > 0 ? ", dont " + failed + " en échec" : "") + ")";
            SvcThird.Content = "Non-Microsoft (" + _svcs.Count(x => x.NonMicrosoft) + ")";
        }

        private void OnSvcFilter(object s, RoutedEventArgs e)
        {
            ApplySvcSort();
            ApplyFilters();
        }

        private void OnSvcSorting(object s, DataGridSortingEventArgs e) => _svcUserSorted = true;

        /// <summary>« Tous » : ceux qui tournent d'abord. Un tri choisi sur une colonne reste prioritaire.</summary>
        private void ApplySvcSort()
        {
            if (_svcUserSorted)
            {
                return;
            }
            using (_svcView.DeferRefresh())
            {
                _svcView.SortDescriptions.Clear();
                if (SvcAll.IsChecked == true)
                {
                    _svcView.SortDescriptions.Add(new SortDescription(nameof(SvcRow.Running), ListSortDirection.Descending));
                }
                _svcView.SortDescriptions.Add(new SortDescription(nameof(SvcRow.Display), ListSortDirection.Ascending));
            }
        }

        private void OnSvcSelected(object s, SelectionChangedEventArgs e) => ShowSvc(SvcGrid.SelectedItem as SvcRow);

        private void ShowSvc(SvcRow r)
        {
            SvcActions.IsEnabled = r != null && Elevation.IsAdmin;
            if (r == null)
            {
                return;
            }
            SvcName.Text = r.Display + "  (" + r.Name + ")" + (r.Note.Length > 0 ? " · " + r.Note : "");
            SvcDesc.Text = r.Description.Length > 0 ? r.Description : "Pas de description.";
            SvcPath.Text = r.Path;
            SvcPath.ToolTip = r.Path;
            SvcStart.IsEnabled = !r.Running && r.StartMode != "Disabled";
            SvcStop.IsEnabled = r.Running;
            SvcRestart.IsEnabled = r.Running;
            SvcType.SelectedIndex = r.Auto ? (r.Delayed ? 1 : 0) : r.StartMode == "Disabled" ? 3 : 2;
        }

        private async Task SvcAct(string verb, string action, Risk risk)
        {
            if (!(SvcGrid.SelectedItem is SvcRow r) || !Elevation.IsAdmin)
            {
                return;
            }
            var sensitive = SysTools.SensitiveServices.Contains(r.Name);
            if (action != "start" && !await Dlg.Confirm(verb + " : " + r.Display,
                    "Les fonctions qui dépendent de ce service seront interrompues." + (sensitive ? "\n\nService essentiel de Windows : la machine peut devenir instable." : ""),
                    verb, sensitive ? Risk.Danger : risk))
            {
                return;
            }
            await ActionRunner.Stream(verb + " le service " + r.Display, ActKind.Ps, SysTools.ServiceScript(action, r.Name));
            await LoadServices();
        }

        private async void OnSvcStart(object s, RoutedEventArgs e) => await SvcAct("Démarrer", "start", Risk.Safe);
        private async void OnSvcStop(object s, RoutedEventArgs e) => await SvcAct("Arrêter", "stop", Risk.Caution);
        private async void OnSvcRestart(object s, RoutedEventArgs e) => await SvcAct("Redémarrer", "restart", Risk.Caution);

        private async void OnSvcType(object s, RoutedEventArgs e)
        {
            if (!(SvcGrid.SelectedItem is SvcRow r) || !Elevation.IsAdmin)
            {
                return;
            }
            var mode = new[] { "auto", "delayed", "demand", "disabled" }[SvcType.SelectedIndex];
            if (!await Dlg.Confirm("Type de démarrage : " + r.Display, "Actuel : " + r.StartText + "\nNouveau : " + SvcType.SelectedItem,
                    "Appliquer", mode == "disabled" ? Risk.Danger : Risk.Caution))
            {
                return;
            }
            await ActionRunner.Stream("Démarrage de " + r.Display + " : " + SvcType.SelectedItem, ActKind.Ps, SysTools.StartTypeScript(r.Name, mode));
            await LoadServices();
        }

        // ---------- Démarrage ----------

        private async Task LoadStartup()
        {
            SetStatus(TabStart, "Inventaire du démarrage…", true);
            try
            {
                var svc = _svcs.Count > 0 ? _svcs.ToList() : await Task.Run(() => SysTools.Services());
                var list = await SysTools.Startup(svc);
                _start.Clear();
                _start.AddRange(SysTools.OrderStartup(list));
                _startView.Refresh();
                UpdateCounts();
                var missing = list.Count(i => i.Missing);
                StartHint.Text = list.Count + " entrées" + (missing > 0 ? ", dont " + missing + " dont le fichier cible est introuvable" : "") +
                                 ". Désactivation réversible par StartupApproved : l'entrée n'est jamais supprimée.";
                SetStatus(TabStart, list.Count == 0 ? "Aucune entrée de démarrage trouvée." : null);
                await SignStartup();
            }
            catch (Exception ex)
            {
                SetStatus(TabStart, "Inventaire indisponible : " + ex.Message);
            }
        }

        private void OnStartSelected(object s, SelectionChangedEventArgs e)
        {
            var it = StartGrid.SelectedItem as StartupItem;
            StartReveal.IsEnabled = it != null && it.Target.Length > 0;
            var needsAdmin = it != null && it.CanToggle && it.ApprovedHive == Microsoft.Win32.RegistryHive.LocalMachine && !Elevation.IsAdmin;
            StartToggle.IsEnabled = it != null && it.CanToggle && !needsAdmin;
            StartToggle.Content = it != null && !it.Enabled ? "Activer" : "Désactiver";
            StartAdmin.Visibility = needsAdmin ? Visibility.Visible : Visibility.Collapsed;
            StartLock.Needed = needsAdmin;
            if (it != null && !it.CanToggle)
            {
                StartToggle.ToolTip = it.ToggleHint;
            }
            else
            {
                StartToggle.ToolTip = needsAdmin ? "Entrée machine : droits administrateur requis." : null;
            }
        }

        private void OnStartToggle(object s, RoutedEventArgs e)
        {
            if (!(StartGrid.SelectedItem is StartupItem it) || !it.CanToggle)
            {
                return;
            }
            var enable = !it.Enabled;
            var err = SysTools.SetStartup(it, enable);
            if (err != null)
            {
                Journal.Note("Échec au démarrage : " + it.Name, err, JournalLevel.Error);
                Toast.Show(err, ToastKind.Error);
                return;
            }
            Journal.Note((enable ? "Activé" : "Désactivé") + " au démarrage : " + it.Name, it.Source + "\n" + it.Command, JournalLevel.Success);
            Toast.Show(it.Name + (enable ? " activé." : " désactivé."), ToastKind.Success);
            var ordered = SysTools.OrderStartup(_start);
            _start.Clear();
            _start.AddRange(ordered);
            _startView.Refresh();
            StartGrid.SelectedItem = it;
            StartGrid.ScrollIntoView(it);
            OnStartSelected(s, null);
        }

        private void OnStartReveal(object s, RoutedEventArgs e)
        {
            if (StartGrid.SelectedItem is StartupItem it && it.Target.Length > 0)
            {
                SysTools.Reveal(it.Target);
            }
        }

        private async void OnStartSign(object s, RoutedEventArgs e) => await SignStartup();

        private async Task SignStartup()
        {
            StartSign.IsEnabled = false;
            var rows = _startView.Cast<StartupItem>().Where(i => i.Target.Length > 0).ToList();
            foreach (var r in rows)
            {
                r.Signature = "…";
            }
            try
            {
                var map = await SysTools.Signatures(rows.Select(r => r.Target));
                foreach (var r in rows)
                {
                    r.Signature = map.TryGetValue(r.Target, out var i) ? i.Text : "Non vérifiable";
                }
            }
            catch (Exception ex)
            {
                Toast.Show("Signatures : " + ex.Message, ToastKind.Warn);
            }
            StartSign.IsEnabled = true;
        }
    }
}

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.ServiceProcess;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Threading;
using Microsoft.Win32;
using Vigie.Core;

namespace Vigie.Views.Pages
{
    public abstract class DebloatVm : INotifyPropertyChanged
    {
        public event PropertyChangedEventHandler PropertyChanged;
        protected void Raise(params string[] names)
        {
            foreach (var n in names)
            {
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(n));
            }
        }
    }

    public sealed class DebloatApp : DebloatVm
    {
        private bool _selected;
        private string _size = "";

        public string Name { get; set; }
        public string Title { get; set; }
        public string Desc { get; set; }
        public string Location { get; set; }
        public AppClass Class { get; set; }
        public bool Light { get; set; }
        public bool Known { get; set; }
        public List<string> FullNames { get; } = new List<string>();

        public bool CanSelect => Class != AppClass.Protected;
        public string ClassLabel => Class == AppClass.Remove ? "Recommandé à retirer" : Class == AppClass.Optional ? "Optionnel"
            : Class == AppClass.Keep ? "À conserver" : "Protégé";

        public bool Selected
        {
            get => _selected;
            set
            {
                _selected = value && CanSelect;
                Raise(nameof(Selected));
            }
        }

        public string SizeText
        {
            get => _size;
            set
            {
                _size = value;
                Raise(nameof(SizeText));
            }
        }
    }

    public sealed class DebloatTweak : DebloatVm
    {
        private TweakState _state = TweakState.Unknown;
        private bool _selected, _busy;
        public Tweak T { get; }
        public DebloatTweak(Tweak t) { T = t; }

        public string Title => T.Title;
        public string Desc => T.Desc;
        public string Group => T.Group;
        public bool Admin => T.Admin;
        public bool ShowAdmin => T.Admin && !Elevation.IsAdmin;
        public TweakImpact Impact => T.Effect.Impact;
        public string ImpactLabel => T.Effect.ImpactLabel;
        public string EffectOn => T.Effect.On;
        public string EffectLose => T.Effect.Lose;
        public string EffectUndo => T.Undo;
        public string EffectRestart => T.RestartText;
        public bool CanAct => !_busy && (!T.Admin || Elevation.IsAdmin) && !(T.Tasks.Length > 0 && _state == TweakState.Unknown);
        public bool Applied => _state == TweakState.Applied;
        public bool CanUndo => CanAct && (_state == TweakState.Applied || _state == TweakState.Partial);
        public TweakState State
        {
            get => _state;
            set
            {
                _state = value;
                Raise(nameof(State), nameof(StateLabel), nameof(Applied), nameof(CanAct), nameof(CanUndo));
            }
        }

        public string StateLabel => _state == TweakState.Applied ? "Appliqué" : _state == TweakState.Partial ? "Partiel"
            : _state == TweakState.Unknown ? (T.Tasks.Length > 0 ? "Absent" : "Inconnu") : "Windows";

        public bool Busy
        {
            get => _busy;
            set
            {
                _busy = value;
                Raise(nameof(CanAct), nameof(CanUndo));
            }
        }

        public bool Selected
        {
            get => _selected;
            set
            {
                _selected = value;
                Raise(nameof(Selected));
            }
        }

        /// <summary>Force le retour de l'interrupteur sur l'état réel après un échec.</summary>
        public void Resync() => Raise(nameof(Applied));
    }

    public sealed class DebloatSvc : DebloatVm
    {
        private bool _selected, _busy, _exists, _running;
        private int _start;
        private bool _delayed;
        public SvcInfo S { get; }
        public DebloatSvc(SvcInfo s) { S = s; }

        public string Name => S.Name;
        public string Title => S.Title;
        public string Desc => S.Desc;
        public TweakImpact Impact => S.Effect.Impact;
        public string ImpactLabel => S.Effect.ImpactLabel;
        public string EffectOn => S.Effect.On;
        public string EffectLose => S.Effect.Lose;
        public string EffectUndo => S.Undo;
        public string EffectRestart => S.RestartText;
        public bool Running => _running;
        public bool Disabled => _exists && _start == 4;
        public bool ShowAdmin => !Elevation.IsAdmin;
        public bool CanAct => !_busy && _exists && Elevation.IsAdmin;
        public string StatusLabel => !_exists ? "Absent" : _running ? "En cours" : "Arrêté";
        public string StartLabel => !_exists ? "Non installé sur ce poste"
            : _start == 2 ? (_delayed ? "Automatique (différé)" : "Automatique") : _start == 3 ? "Manuel" : _start == 4 ? "Désactivé" : "Démarrage système";
        public string OriginText => "Origine : " + S.OriginLabel;
        public bool AtOrigin => S.Origin == "Delayed" ? _start == 2 && _delayed : S.Origin == "Automatic" ? _start == 2 && !_delayed : S.Origin == "Manual" ? _start == 3 : _start == 4;
        public bool CanRestore => CanAct && !AtOrigin;

        public bool Selected
        {
            get => _selected;
            set
            {
                _selected = value;
                Raise(nameof(Selected));
            }
        }

        public bool Busy
        {
            get => _busy;
            set
            {
                _busy = value;
                Raise(nameof(CanAct), nameof(CanRestore));
            }
        }

        public void Update(bool exists, bool running, int start, bool delayed)
        {
            _exists = exists;
            _running = running;
            _start = start;
            _delayed = delayed;
            Raise(nameof(Running), nameof(Disabled), nameof(CanAct), nameof(StatusLabel), nameof(StartLabel), nameof(CanRestore));
        }

        public void Resync() => Raise(nameof(Disabled));
    }

    public sealed class DebloatGroup
    {
        public string Name { get; set; }
        public int Count { get; set; }
    }

    public partial class DebloatPage : UserControl, IPage
    {
        private const string AllGroups = "Tous les réglages";

        private readonly List<DebloatApp> _apps = new List<DebloatApp>();
        private readonly List<DebloatTweak> _tweaks = DebloatCatalog.Tweaks.Select(t => new DebloatTweak(t)).ToList();
        private readonly List<DebloatSvc> _svcs = DebloatCatalog.Services.Select(s => new DebloatSvc(s)).ToList();
        private bool _started, _appsLoading, _sizesDone, _statesRead;
        private int _preset;
        private List<DebloatTweak> _shownTweaks;
        private CancellationTokenSource _sizeCts;

        public DebloatPage()
        {
            InitializeComponent();

            Provisioned.IsEnabled = Elevation.IsAdmin;

            var groups = new List<DebloatGroup> { new DebloatGroup { Name = AllGroups, Count = _tweaks.Count } };
            groups.AddRange(DebloatCatalog.Groups.Select(g => new DebloatGroup { Name = g, Count = _tweaks.Count(t => t.Group == g) }));
            TweakGroups.ItemsSource = groups;
            TweakGroups.SelectedIndex = 0;
            SvcList.ItemsSource = _svcs;
            SvcNotice.Text = Elevation.IsAdmin
                ? "Le type de démarrage d'origine est connu et rétabli par le bouton Rétablir."
                : "Lecture seule sans droits administrateur : relancez Vigie élevé pour modifier les services.";

            if (SessionInfo.OtherAccount(out var user))
            {
                var msg = "Vigie tourne sous le compte " + Environment.UserName + " alors que la session Windows est celle de " + user +
                          " : les réglages HKCU et les applications listées concernent " + Environment.UserName + ".";
                TweakAccount.Text = msg;
                TweakAccount.Visibility = Visibility.Visible;
                AppNotice.Text = msg + " La réinstallation d'une application passe par le Microsoft Store.";
                AppNotice.SetResourceReference(TextBlock.ForegroundProperty, "B.Warn");
            }
        }

        public void OnEnter()
        {
            _ = RefreshStates();
            if (!_started)
            {
                _started = true;
                _ = LoadApps();
            }
            else if (!_sizesDone && !_appsLoading)
            {
                StartSizes();
            }
        }

        // Un préréglage choisi avant la fin de la lecture ne doit rien oublier : il est réappliqué une fois, états connus.
        private async Task RefreshStates()
        {
            await Task.WhenAll(RefreshTweaks(), RefreshServices());
            if (_statesRead)
            {
                return;
            }
            _statesRead = true;
            ApplyPreset();
        }

        public void OnLeave() => _sizeCts?.Cancel();

        private void OnTabChanged(object s, SelectionChangedEventArgs e) => e.Handled = true;

        private void OnRestorePoint(object s, RoutedEventArgs e) => _ = ActionRunner.Execute(ActionRunner.Find("restore-point"));

        // ===== Préréglages =====

        private void OnPreset(object s, RoutedEventArgs e)
        {
            _preset = int.Parse((string)((RadioButton)s).Tag);
            ApplyPreset();
        }

        private void ApplyPreset()
        {
            if (_preset == 0)
            {
                return;
            }
            foreach (var a in _apps)
            {
                a.Selected = a.Known && (a.Class == AppClass.Remove ? (_preset >= 2 || a.Light) : a.Class == AppClass.Optional && _preset >= 3);
            }
            foreach (var t in _tweaks)
            {
                t.Selected = t.T.Level > 0 && t.T.Level <= _preset && t.State != TweakState.Applied && t.CanAct;
            }
            foreach (var v in _svcs)
            {
                v.Selected = v.S.Level <= _preset && !v.Disabled && v.CanAct;
            }
            UpdateCounts();
        }

        private void UpdateCounts()
        {
            var a = _apps.Count(x => x.Selected);
            var t = _tweaks.Count(x => x.Selected);
            var v = _svcs.Count(x => x.Selected);
            RemoveBtn.Content = a > 0 ? "Retirer la sélection (" + a + ")" : "Retirer la sélection";
            PresetInfo.Text = a + t + v == 0
                ? "Un préréglage coche une sélection et n'applique rien : relisez chaque onglet, puis lancez l'action."
                : a + " application" + (a > 1 ? "s" : "") + ", " + t + " réglage" + (t > 1 ? "s" : "") + ", " + v + " service" + (v > 1 ? "s" : "") + " cochés. Rien n'est appliqué tant que vous ne le demandez pas.";
            UpdateTweakCount();
            AppsTab.Header = Counted("Applications", a);
            TweaksTab.Header = Counted("Confidentialité et confort", t);
            SvcsTab.Header = Counted("Services", v);
        }

        private static string Counted(string tab, int n) => n > 0 ? tab + " (" + n + ")" : tab;

        // ===== Applications =====

        private async Task LoadApps()
        {
            _appsLoading = true;
            _sizeCts?.Cancel();
            AppState.Text = "Inventaire des applications en cours…";
            AppState.Visibility = Visibility.Visible;
            AppList.ItemsSource = null;

            var rows = await Sh.PsRows(
                "Get-AppxPackage | Select-Object Name,PackageFullName,Publisher,NonRemovable,IsFramework,IsResourcePackage,InstallLocation,@{n='Sig';e={\"$($_.SignatureKind)\"}}");

            var previous = _apps.Where(a => a.Selected).Select(a => a.Name).ToList();
            _apps.Clear();
            foreach (var g in rows.GroupBy(r => r.S("Name"), StringComparer.OrdinalIgnoreCase))
            {
                var name = g.Key;
                if (name.Length == 0)
                {
                    continue;
                }
                // Un seul exemplaire protégé suffit : plusieurs architectures partagent le même nom.
                var prot = g.Any(r => DebloatCatalog.IsProtected(name, r.B("NonRemovable"), r.B("IsFramework"), r.B("IsResourcePackage"), r.S("Sig")));
                var info = DebloatCatalog.Find(name);
                var row = new DebloatApp
                {
                    Name = name,
                    Title = info?.Name ?? (prot ? name.Substring(name.IndexOf('.') + 1) : Friendly(name)),
                    Desc = info?.Desc ?? ("Application non répertoriée, éditeur : " + Publisher(g.First().S("Publisher")) + "."),
                    Location = g.First().S("InstallLocation"),
                    Class = prot ? AppClass.Protected : info?.Class ?? AppClass.Optional,
                    Light = info?.Light ?? false,
                    Known = info != null
                };
                if (prot)
                {
                    row.Desc = "Composant système ou framework, jamais retirable. " + (info?.Desc ?? "");
                }
                row.FullNames.AddRange(g.Select(r => r.S("PackageFullName")).Where(n => n.Length > 0).Distinct());
                row.Selected = previous.Contains(name);
                _apps.Add(row);
            }

            _apps.Sort((a, b) => a.Class != b.Class ? a.Class.CompareTo(b.Class) : string.Compare(a.Title, b.Title, StringComparison.CurrentCultureIgnoreCase));
            _appsLoading = false;
            ApplyPreset();
            FilterApps();

            if (_apps.Count == 0)
            {
                AppState.Text = "Inventaire indisponible : Get-AppxPackage n'a rien renvoyé sur ce poste.";
                return;
            }
            StartSizes();
        }

        private void StartSizes()
        {
            _sizesDone = false;
            _sizeCts?.Cancel();
            var cts = _sizeCts = new CancellationTokenSource();
            var todo = _apps.Where(a => a.CanSelect && a.SizeText.Length == 0 && a.Location.Length > 0).ToList();
            Task.Run(() =>
            {
                foreach (var a in todo)
                {
                    long n;
                    try
                    {
                        n = CleanEngine.DirSize(a.Location, cts.Token);
                    }
                    catch (OperationCanceledException)
                    {
                        return;
                    }
                    var text = n > 0 ? Fmt.Size(n) : "";
                    if (text.Length > 0)
                    {
                        Dispatcher.BeginInvoke(new Action(() => a.SizeText = text), DispatcherPriority.Background);
                    }
                }
                Dispatcher.BeginInvoke(new Action(() => _sizesDone = true));
            });
        }

        private static string Publisher(string dn)
        {
            var m = System.Text.RegularExpressions.Regex.Match(dn ?? "", "CN=([^,]+)");
            return m.Success ? m.Groups[1].Value.Trim('"', ' ') : "inconnu";
        }

        // Nom de paquet « 12345Editeur.NomDeLAppli » : la dernière partie reste lisible.
        private static string Friendly(string name)
        {
            var i = name.LastIndexOf('.');
            return i >= 0 && i < name.Length - 1 ? name.Substring(i + 1) : name;
        }

        private void OnAppFilter(object s, RoutedEventArgs e)
        {
            if (AppList == null || ShowProtected == null || AppSearchHint == null)
            {
                return;
            }
            FilterApps();
        }

        private void FilterApps()
        {
            var q = AppSearch.Text.Trim();
            AppSearchHint.Visibility = AppSearch.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            var cls = AppClassFilter.SelectedIndex;
            IEnumerable<DebloatApp> r = _apps;
            if (ShowProtected.IsChecked != true)
            {
                r = r.Where(a => a.Class != AppClass.Protected);
            }
            if (cls > 0)
            {
                r = r.Where(a => (int)a.Class == cls - 1);
            }
            if (q.Length > 0)
            {
                r = r.Where(a => a.Title.IndexOf(q, StringComparison.CurrentCultureIgnoreCase) >= 0 || a.Name.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0);
            }
            var list = r.ToList();
            var view = new ListCollectionView(list);
            view.GroupDescriptions.Add(new PropertyGroupDescription(nameof(DebloatApp.ClassLabel)));
            AppList.ItemsSource = view;
            if (_appsLoading)
            {
                return;
            }
            AppState.Text = _apps.Count == 0 ? AppState.Text : "Aucune application ne correspond au filtre.";
            AppState.Visibility = list.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        private void OnAppCheck(object s, RoutedEventArgs e) => UpdateCounts();
        private void OnReloadApps(object s, RoutedEventArgs e) => _ = LoadApps();

        private async void OnRemoveApps(object s, RoutedEventArgs e)
        {
            // Double contrôle : la protection s'applique au moment du retrait, pas seulement à l'affichage.
            var picks = _apps.Where(a => a.Selected && a.Class != AppClass.Protected).ToList();
            if (picks.Count == 0)
            {
                Toast.Show("Aucune application cochée.", ToastKind.Info);
                return;
            }

            var prov = Provisioned.IsChecked == true && Elevation.IsAdmin;
            var msg = new StringBuilder();
            msg.Append("Retirer " + picks.Count + " application" + (picks.Count > 1 ? "s" : "") + " du compte " + Environment.UserName + " ?\n\n");
            msg.Append(string.Join(", ", picks.Take(12).Select(a => a.Title)) + (picks.Count > 12 ? ", et " + (picks.Count - 12) + " autres" : "") + ".\n\n");
            msg.Append("Pour les récupérer, il faudra les réinstaller depuis le Microsoft Store.");
            if (prov)
            {
                msg.Append("\n\nElles seront aussi retirées de l'image : les nouveaux comptes ne les recevront plus.");
            }
            if (!await Dlg.Confirm("Retirer des applications", msg.ToString(), "Retirer", Risk.Danger))
            {
                return;
            }

            var script = DebloatCatalog.BuildRemoveScript(picks.SelectMany(a => a.FullNames), prov ? picks.Select(a => a.Name) : Enumerable.Empty<string>());
            await ActionRunner.Stream("Retrait de " + picks.Count + " application" + (picks.Count > 1 ? "s" : ""), ActKind.Ps, script);
            await LoadApps();
        }

        // ===== Réglages =====

        private async Task RefreshTweaks()
        {
            var tasks = await TweakEngine.ReadTasks();
            var states = await Task.Run(() => _tweaks.Select(t => TweakEngine.Detect(t.T, tasks)).ToList());
            for (var i = 0; i < _tweaks.Count; i++)
            {
                _tweaks[i].State = states[i];
            }
            UpdateTweakCount();
        }

        private void OnTweakGroup(object s, SelectionChangedEventArgs e)
        {
            var g = (TweakGroups.SelectedItem as DebloatGroup)?.Name;
            var all = g == null || g == AllGroups;
            _shownTweaks = all ? _tweaks : _tweaks.Where(t => t.Group == g).ToList();
            var view = new ListCollectionView(_shownTweaks);
            if (all)
            {
                view.GroupDescriptions.Add(new PropertyGroupDescription(nameof(DebloatTweak.Group)));
            }
            TweakList.ItemsSource = view;
            UpdateTweakCount();
        }

        private void UpdateTweakCount()
        {
            if (TweakCount == null)
            {
                return;
            }
            var visible = _shownTweaks ?? new List<DebloatTweak>();
            TweakCount.Text = visible.Count(t => t.Applied) + " sur " + visible.Count + " appliqués, " + visible.Count(t => t.Selected) + " cochés"
                + (Elevation.IsAdmin ? "" : ". Les réglages à cadenas gris exigent l'élévation.");
        }

        private void OnTweakCheck(object s, RoutedEventArgs e) => UpdateCounts();

        private void OnTweakAll(object s, RoutedEventArgs e)
        {
            var visible = _shownTweaks.Where(t => t.CanAct).ToList();
            var on = visible.Any(t => !t.Selected);
            foreach (var t in visible)
            {
                t.Selected = on;
            }
            UpdateCounts();
        }

        private async Task Change(IReadOnlyList<DebloatTweak> rows, bool apply)
        {
            var failed = 0;
            foreach (var r in rows)
            {
                r.Busy = true;
                if (!await TweakEngine.Set(r.T, apply))
                {
                    failed++;
                }
                r.Busy = false;
            }
            await RefreshTweaks();
            foreach (var r in rows)
            {
                r.Resync();
            }
            NoteRestart(rows);
            Toast.Show(failed == 0
                    ? rows.Count + " réglage" + (rows.Count > 1 ? "s" : "") + (apply ? " appliqué" : " rétabli") + (rows.Count > 1 ? "s" : "") + "."
                    : failed + " réglage(s) en échec : voir la Boîte noire.",
                failed == 0 ? ToastKind.Success : ToastKind.Warn);
        }

        private void NoteRestart(IEnumerable<DebloatTweak> rows)
        {
            var restart = rows.Select(r => r.T.Restart).ToList();
            var boot = restart.Contains(TweakRestart.Reboot);
            var ex = restart.Contains(TweakRestart.Explorer);
            if (!boot && !ex)
            {
                return;
            }
            RestartBtn.Visibility = ex ? Visibility.Visible : Visibility.Collapsed;
            RestartText.Text = boot ? "Certains changements prennent effet au prochain redémarrage de Windows."
                : "Certains changements demandent de redémarrer l'Explorateur.";
            RestartBar.Visibility = Visibility.Visible;
        }

        private async void OnTweakToggle(object s, RoutedEventArgs e)
        {
            var r = (DebloatTweak)((FrameworkElement)s).Tag;
            await Change(new[] { r }, !r.Applied);
        }

        private async void OnTweakUndo(object s, RoutedEventArgs e)
        {
            var r = (DebloatTweak)((FrameworkElement)s).Tag;
            await Change(new[] { r }, false);
        }

        private async void OnTweakApply(object s, RoutedEventArgs e) => await ChangeSelection(true);
        private async void OnTweakRevert(object s, RoutedEventArgs e) => await ChangeSelection(false);

        private async Task ChangeSelection(bool apply)
        {
            var picks = _tweaks.Where(t => t.Selected && t.CanAct && (apply ? !t.Applied : t.CanUndo)).ToList();
            if (picks.Count == 0)
            {
                Toast.Show("Rien à faire : cochez au moins un réglage à changer.", ToastKind.Info);
                return;
            }

            var msg = (apply ? "Appliquer " : "Rétablir la valeur d'origine de ") + picks.Count + " réglage" + (picks.Count > 1 ? "s" : "") + " ?" +
                      " Chaque changement est tracé dans la Boîte noire et reste annulable.";
            if (picks.Any(t => !t.Admin) && SessionInfo.OtherAccount(out var user))
            {
                msg += "\n\nLes réglages HKCU s'appliquent au compte " + Environment.UserName + ", pas à " + user + ".";
            }
            if (!await Dlg.Confirm(apply ? "Appliquer la sélection" : "Annuler la sélection", msg, apply ? "Appliquer" : "Rétablir", Risk.Caution))
            {
                return;
            }

            await Change(picks, apply);
            foreach (var t in picks)
            {
                t.Selected = false;
            }
            UpdateCounts();
        }

        private async void OnRestartExplorer(object s, RoutedEventArgs e)
        {
            if (!await Dlg.Confirm("Redémarrer l'Explorateur", "La barre des tâches disparaît quelques secondes et les fenêtres de l'Explorateur se ferment.", "Redémarrer", Risk.Caution))
            {
                return;
            }
            await ActionRunner.Stream("Redémarrage de l'Explorateur", ActKind.Ps, "Stop-Process -Name explorer -Force");
            RestartBar.Visibility = Visibility.Collapsed;
        }

        // ===== Services =====

        private void OnReloadSvcs(object s, RoutedEventArgs e) => _ = RefreshServices();

        private async Task RefreshServices()
        {
            var info = await Task.Run(() =>
            {
                var map = new Dictionary<string, (bool ok, bool run, int start, bool delayed)>();
                ServiceController[] all;
                try
                {
                    all = ServiceController.GetServices();
                }
                catch
                {
                    all = new ServiceController[0];
                }
                foreach (var v in _svcs)
                {
                    var sc = all.FirstOrDefault(x => string.Equals(x.ServiceName, v.Name, StringComparison.OrdinalIgnoreCase));
                    var running = false;
                    try
                    {
                        running = sc != null && sc.Status != ServiceControllerStatus.Stopped;
                    }
                    catch { }
                    var start = 0;
                    var delayed = false;
                    try
                    {
                        using var b = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
                        using var k = b.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\" + v.Name);
                        if (k != null)
                        {
                            start = k.GetValue("Start") is int i ? i : 0;
                            delayed = k.GetValue("DelayedAutostart") is int d && d == 1;
                        }
                    }
                    catch { }
                    map[v.Name] = (sc != null, running, start, delayed);
                }
                foreach (var c in all)
                {
                    c.Dispose();
                }
                return map;
            });
            foreach (var v in _svcs)
            {
                var i = info[v.Name];
                v.Update(i.ok, i.run, i.start, i.delayed);
            }
        }

        private void OnSvcCheck(object s, RoutedEventArgs e) => UpdateCounts();

        private static string SvcScript(DebloatSvc v, bool disable)
        {
            var q = DebloatCatalog.PsQuote(v.Name);
            if (disable)
            {
                return "Set-Service -Name " + q + " -StartupType Disabled -ErrorAction Stop; Stop-Service -Name " + q + " -Force -ErrorAction SilentlyContinue; 'Désactivé : ' + " + q;
            }
            if (v.S.Origin == "Delayed")
            {
                return "Set-Service -Name " + q + " -StartupType Automatic -ErrorAction Stop; & sc.exe config " + q + " start= delayed-auto | Out-Null; 'Rétabli : ' + " + q;
            }
            return "Set-Service -Name " + q + " -StartupType " + v.S.Origin + " -ErrorAction Stop; 'Rétabli : ' + " + q;
        }

        private async Task ChangeSvcs(IReadOnlyList<DebloatSvc> rows, bool disable, string title)
        {
            foreach (var r in rows)
            {
                r.Busy = true;
            }
            var script = string.Join("\n", rows.Select(r => "try { " + SvcScript(r, disable) + " } catch { $global:f=1; 'Échec : " + r.Name + " : ' + $_.Exception.Message }")) + "\nif($global:f){ exit 1 }";
            await ActionRunner.Stream(title, ActKind.Ps, script);
            foreach (var r in rows)
            {
                r.Busy = false;
            }
            await RefreshServices();
            foreach (var r in rows)
            {
                r.Resync();
            }
        }

        private async void OnSvcToggle(object s, RoutedEventArgs e)
        {
            var r = (DebloatSvc)((FrameworkElement)s).Tag;
            var disable = !r.Disabled;
            if (!disable && r.S.Origin == "Disabled")
            {
                r.Resync();
                Toast.Show(r.Title + " est désactivé d'origine : rien à rétablir.", ToastKind.Info);
                return;
            }
            await ChangeSvcs(new[] { r }, disable, (disable ? "Désactivation : " : "Rétablissement : ") + r.Title);
        }

        private async void OnSvcRestore(object s, RoutedEventArgs e)
        {
            var r = (DebloatSvc)((FrameworkElement)s).Tag;
            await ChangeSvcs(new[] { r }, false, "Rétablissement : " + r.Title);
        }

        private async void OnSvcApply(object s, RoutedEventArgs e)
        {
            var picks = _svcs.Where(v => v.Selected && v.CanAct && !v.Disabled).ToList();
            if (picks.Count == 0)
            {
                Toast.Show(Elevation.IsAdmin ? "Aucun service coché à désactiver." : "La désactivation des services exige les droits administrateur.", ToastKind.Info);
                return;
            }
            if (!await Dlg.Confirm("Désactiver des services", "Désactiver et arrêter " + picks.Count + " service" + (picks.Count > 1 ? "s" : "") + " ?\n\n" +
                    string.Join(", ", picks.Select(p => p.Title)) + ".\n\nLe bouton Rétablir leur rend leur type de démarrage d'origine.", "Désactiver", Risk.Caution))
            {
                return;
            }
            await ChangeSvcs(picks, true, "Désactivation de " + picks.Count + " service" + (picks.Count > 1 ? "s" : ""));
            foreach (var p in picks)
            {
                p.Selected = false;
            }
            UpdateCounts();
        }
    }
}

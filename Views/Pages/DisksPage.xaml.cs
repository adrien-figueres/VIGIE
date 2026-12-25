using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using Vigie.Core;
using Vigie.Visual;

namespace Vigie.Views.Pages
{
    public sealed class VolumeVm : INotifyPropertyChanged
    {
        public string Root { get; set; }
        public string Title { get; set; }
        public string Sub { get; set; }
        public string Free { get; set; }
        public string Pct { get; set; }
        public string Level { get; set; }
        public double Used { get; set; }
        public long UsedBytes { get; set; }
        public int DiskNumber { get; set; } = -1;

        private string _bench;
        public string Bench
        {
            get => _bench;
            set
            {
                _bench = value;
                Raise(nameof(Bench));
            }
        }
        private bool _idle = true;
        public bool BenchIdle
        {
            get => _idle;
            set
            {
                _idle = value;
                Raise(nameof(BenchIdle));
            }
        }

        public override string ToString() => Title;

        public event PropertyChangedEventHandler PropertyChanged;
        private void Raise(string n) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(n));
    }

    public sealed class DiskVm
    {
        public string Name { get; set; }
        public string Facts { get; set; }
        public string Verdict { get; set; }
        public string Why { get; set; }
        public string Level { get; set; }
        public List<KeyValuePair<string, string>> Counters { get; set; } = new List<KeyValuePair<string, string>>();
        public string SmartText { get; set; }
        public Visibility SmartNote => string.IsNullOrEmpty(SmartText) ? Visibility.Collapsed : Visibility.Visible;
        public Visibility ElevateBtn { get; set; } = Visibility.Collapsed;
    }

    public sealed class KindRow
    {
        public string Label { get; set; }
        public string Value { get; set; }
        public Brush Swatch { get; set; }
        public GridLength Bar { get; set; }
        public GridLength Rest { get; set; }
    }

    public sealed class TopRow
    {
        public DiskNode Node;
        public string Name { get; set; }
        public string Size { get; set; }
        public string Path { get; set; }
    }

    /// <summary>Choix de liste : la ComboBox du thème affiche ToString, pas un chemin de liaison.</summary>
    public sealed class DmChoice
    {
        public string Label;
        public long Value;
        public override string ToString() => Label;
    }

    public partial class DisksPage : UserControl, IPage
    {
        private bool _loaded;
        private CancellationTokenSource _scan, _bench;
        private ScanResult _result;
        private long _knownUsed;
        private bool _hdd;
        private DiskNode _sel;
        private int _statsTicket;
        private Dictionary<string, int> _letterToDisk = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        private HashSet<int> _rotational = new HashSet<int>();

        public DisksPage()
        {
            InitializeComponent();
            Map.ViewChanged += OnViewChanged;
            Map.SelectionChanged += n => SetSelection(n);
            Map.ContextRequested += OnMapMenu;
            ThemeManager.Changed += FillLegend;
            DeniedElevate.Visibility = Elevation.IsAdmin ? Visibility.Collapsed : Visibility.Visible;
            DmBanner.Visibility = Elevation.IsAdmin ? Visibility.Collapsed : Visibility.Visible;
            FillLegend();
            SetSelection(null);
        }

        public void OnEnter()
        {
            if (_loaded)
            {
                return;
            }
            _loaded = true;
            _ = LoadHealth();
            _ = LoadManage();
        }

        // Le scan continue hors page : il est borné, annulable, en basse priorité, et c'est son résultat qui est attendu.
        public void OnLeave() { _bench?.Cancel(); }

        private void OnRefresh(object s, RoutedEventArgs e)
        {
            _ = LoadHealth();
            _ = LoadManage();
        }

        private void OnElevate(object s, RoutedEventArgs e)
        {
            if (!Elevation.Relaunch(Nav.CurrentId))
            {
                Toast.Show("Élévation refusée.", ToastKind.Warn);
            }
        }

        // ---------- Santé ----------

        private async Task LoadHealth()
        {
            try
            {
                var volumes = await Task.Run(ReadVolumes);
                VolumesList.ItemsSource = volumes;
                VolumesEmpty.Text = "Aucun volume fixe ou amovible prêt.";
                VolumesEmpty.Visibility = volumes.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
                var cur = (VolumePick.SelectedItem as VolumeVm)?.Root;
                VolumePick.ItemsSource = volumes;
                VolumePick.SelectedItem = volumes.FirstOrDefault(v => v.Root == cur) ?? volumes.FirstOrDefault();

                DisksEmpty.Text = "Interrogation des disques…";
                DisksEmpty.Visibility = Visibility.Visible;
                DisksList.ItemsSource = null;
                var disks = await ReadDisks();
                DisksList.ItemsSource = disks;
                DisksEmpty.Text = "Get-PhysicalDisk n'a rien renvoyé : stockage non interrogeable sur cette machine.";
                DisksEmpty.Visibility = disks.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
                foreach (var v in volumes)
                {
                    if (_letterToDisk.TryGetValue(v.Root.Substring(0, 1), out var n))
                    {
                        v.DiskNumber = n;
                    }
                }
            }
            catch (Exception ex)
            {
                Journal.Note("Disques : lecture impossible", ex.Message, JournalLevel.Warning);
                DisksEmpty.Text = "Lecture des disques indisponible.";
                DisksEmpty.Visibility = Visibility.Visible;
            }
        }

        private static List<VolumeVm> ReadVolumes()
        {
            var l = new List<VolumeVm>();
            foreach (var d in DriveInfo.GetDrives())
            {
                try
                {
                    if ((d.DriveType != DriveType.Fixed && d.DriveType != DriveType.Removable) || !d.IsReady)
                    {
                        continue;
                    }
                    var total = d.TotalSize;
                    var free = d.TotalFreeSpace;
                    var used = total > 0 ? (double)(total - free) / total : 0;
                    var letter = d.Name.TrimEnd('\\');
                    l.Add(new VolumeVm
                    {
                        Root = d.Name,
                        Title = letter + (string.IsNullOrEmpty(d.VolumeLabel) ? "" : "  " + d.VolumeLabel),
                        Sub = d.DriveFormat + (d.DriveType == DriveType.Removable ? " · amovible" : "") + " · " + Fmt.Size(total),
                        Free = Fmt.Size(free) + " libres",
                        Pct = Fmt.Pct(used),
                        Used = used,
                        UsedBytes = total - free,
                        Level = used >= .95 ? "Bad" : used >= .85 ? "Warn" : "Good"
                    });
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { }
            }
            return l;
        }

        private async Task<List<DiskVm>> ReadDisks()
        {
            const string Script =
                "$pm=@{};try{Get-Partition -ErrorAction Stop|Where-Object{$_.DriveLetter}|ForEach-Object{$k=[string]$_.DiskNumber;$pm[$k]=@($pm[$k])+[string]$_.DriveLetter}}catch{};" +
                "Get-PhysicalDisk | ForEach-Object { $d=$_;$r=$null;try{$r=$d|Get-StorageReliabilityCounter -ErrorAction Stop}catch{};" +
                "[pscustomobject]@{Name=$d.FriendlyName;Media=\"$($d.MediaType)\";Bus=\"$($d.BusType)\";Fw=$d.FirmwareVersion;Size=$d.Size;" +
                "Health=\"$($d.HealthStatus)\";Op=(@($d.OperationalStatus)|ForEach-Object{\"$_\"}) -join ', ';Id=\"$($d.DeviceId)\";Letters=(@($pm[[string]$d.DeviceId])|Where-Object{$_}) -join ',';" +
                "Temp=$r.Temperature;TempMax=$r.TemperatureMax;Wear=$r.Wear;Hours=$r.PowerOnHours;RE=$r.ReadErrorsTotal;WE=$r.WriteErrorsTotal;" +
                "RU=$r.ReadErrorsUncorrected;WU=$r.WriteErrorsUncorrected;Cycles=$r.StartStopCycleCount;Lat=$r.ReadLatencyMax} }";
            var rows = await Sh.PsRows(Script);
            var list = new List<DiskVm>();
            _letterToDisk.Clear();
            _rotational.Clear();
            foreach (var r in rows.OrderBy(x => x.L("Id")))
            {
                foreach (var letter in r.S("Letters").Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    _letterToDisk[letter] = (int)r.L("Id");
                }
                if (r.S("Media") == "HDD")
                {
                    _rotational.Add((int)r.L("Id"));
                }
                list.Add(ToVm(r));
            }
            return list;
        }

        private static double? Num(Row r, string k) => r[k] == null ? (double?)null : r.N(k);

        private static DiskVm ToVm(Row r)
        {
            var media = r.S("Media");
            var bus = r.S("Bus");
            var type = bus.Equals("NVMe", StringComparison.OrdinalIgnoreCase) ? "NVMe" : media == "SSD" ? "SSD" : media == "HDD" ? "HDD" : "Type inconnu";
            var letters = r.S("Letters");
            var facts = new List<string> { type };
            if (bus.Length > 0 && !bus.Equals(type, StringComparison.OrdinalIgnoreCase))
            {
                facts.Add(bus);
            }
            facts.Add(Fmt.Size(r.N("Size")));
            if (r.S("Fw").Length > 0)
            {
                facts.Add("firmware " + r.S("Fw"));
            }
            if (letters.Length > 0)
            {
                facts.Add(string.Join(" ", letters.Split(',').Select(x => x + ":")));
            }

            double? temp = Num(r, "Temp"), wear = Num(r, "Wear"), hours = Num(r, "Hours"), re = Num(r, "RE"), we = Num(r, "WE"),
                ru = Num(r, "RU"), wu = Num(r, "WU"), cycles = Num(r, "Cycles");

            var vm = new DiskVm { Name = r.S("Name"), Facts = string.Join(" · ", facts) };
            var has = temp.HasValue || wear.HasValue || hours.HasValue || re.HasValue || we.HasValue;
            if (temp.HasValue && temp > 0)
            {
                vm.Counters.Add(new KeyValuePair<string, string>("TEMPÉRATURE", temp + " °C"));
            }
            if (wear.HasValue)
            {
                vm.Counters.Add(new KeyValuePair<string, string>("USURE", wear + " %"));
            }
            if (hours.HasValue)
            {
                vm.Counters.Add(new KeyValuePair<string, string>("ALLUMÉ", Math.Round(hours.Value).ToString("N0") + " h"));
            }
            if (re.HasValue)
            {
                vm.Counters.Add(new KeyValuePair<string, string>("ERREURS LECTURE", re.Value.ToString("N0")));
            }
            if (we.HasValue)
            {
                vm.Counters.Add(new KeyValuePair<string, string>("ERREURS ÉCRITURE", we.Value.ToString("N0")));
            }
            if (cycles.HasValue)
            {
                vm.Counters.Add(new KeyValuePair<string, string>("CYCLES", cycles.Value.ToString("N0")));
            }

            var verdict = Judge(r.S("Health"), r.S("Op"), type, temp, wear, ru, wu, re, we, has);
            vm.Verdict = verdict.Item1;
            vm.Level = verdict.Item2;
            vm.Why = verdict.Item3;

            if (!has)
            {
                if (Elevation.IsAdmin)
                {
                    vm.SmartText = "Ce disque n'expose pas ses compteurs de fiabilité (fréquent en USB).";
                }
                else
                {
                    vm.SmartText = "Compteurs réservés aux administrateurs.";
                    vm.ElevateBtn = Visibility.Visible;
                }
            }
            return vm;
        }

        // Ordre : le critère le plus grave décide, et c'est lui qu'on montre.
        private static Tuple<string, string, string> Judge(string health, string op, string type, double? temp, double? wear,
            double? ru, double? wu, double? re, double? we, bool has)
        {
            Tuple<string, string, string> V(string v, string l, string w) => Tuple.Create(v, l, w);
            const string Sain = "Sain", Watch = "À surveiller", Replace = "Remplacer";
            if (health == "Unhealthy")
            {
                return V(Replace, "Bad", "Windows déclare ce disque défaillant (état Unhealthy).");
            }
            if ((ru ?? 0) > 0 || (wu ?? 0) > 0)
            {
                return V(Replace, "Bad", ((ru ?? 0) + (wu ?? 0)) + " erreurs non corrigées : des données ont déjà été perdues ou le seront.");
            }
            if ((wear ?? 0) >= 90)
            {
                return V(Replace, "Bad", "Usure à " + wear + " %, la réserve du SSD est presque épuisée.");
            }
            if (health == "Warning")
            {
                return V(Watch, "Warn", "Windows signale un avertissement (état Warning" + (op.Length > 0 ? ", " + op : "") + ").");
            }
            if ((wear ?? 0) >= 70)
            {
                return V(Watch, "Warn", "Usure à " + wear + " %.");
            }
            var hot = type == "HDD" ? 55 : 70;
            if ((temp ?? 0) >= hot)
            {
                return V(Watch, "Warn", "Température élevée : " + temp + " °C (repère " + hot + " °C pour ce type de disque).");
            }
            if ((re ?? 0) + (we ?? 0) > 0)
            {
                return V(Watch, "Warn", ((re ?? 0) + (we ?? 0)) + " erreurs signalées, toutes corrigées par le disque. À suivre.");
            }
            if (health == "Healthy")
            {
                return V(Sain, "Good", has ? "État sain, compteurs de fiabilité sans anomalie."
                    : "État sain selon le contrôleur. Compteurs détaillés non lus, le verdict repose sur ce seul état.");
            }
            return V("Indéterminé", "Unknown", "Le disque ne rapporte aucun état exploitable" + (health.Length > 0 ? " (" + health + ")" : "") + ".");
        }

        private async void OnBench(object s, RoutedEventArgs e)
        {
            if (!(((FrameworkElement)s).Tag is VolumeVm v))
            {
                return;
            }
            _bench?.Cancel();
            _bench = new CancellationTokenSource();
            var ct = _bench.Token;
            v.BenchIdle = false;
            v.Bench = "Recherche d'un fichier de test…";
            try
            {
                string target;
                if (Elevation.IsAdmin)
                {
                    target = @"\\.\" + v.Root.Substring(0, 2);
                }
                else
                {
                    target = await DiskScanner.FindBenchTarget(v.Root, 256L * 1024 * 1024, ct);
                }
                if (target == null)
                {
                    v.Bench = "Pas de fichier de 256 Mo lisible trouvé en 3 s. L'élévation permet de lire le volume brut.";
                    return;
                }
                var tick = Stopwatch.StartNew();
                var ui = Dispatcher;
                var rate = await DiskScanner.ReadBench(target, r =>
                {
                    if (tick.ElapsedMilliseconds < 250)
                    {
                        return;
                    }
                    tick.Restart();
                    ui.BeginInvoke(new Action(() => v.Bench = "Lecture… " + Fmt.Rate(r)));
                }, ct);
                v.Bench = "Lecture séquentielle : " + Fmt.Rate(rate);
                Journal.Note("Débit mesuré sur " + v.Root, Fmt.Rate(rate) + " (" + target + ", sans écriture)");
            }
            catch (OperationCanceledException)
            {
                v.Bench = "Mesure interrompue.";
            }
            catch (Exception ex)
            {
                v.Bench = "Mesure impossible : " + ex.Message;
            }
            finally
            {
                v.BenchIdle = true;
            }
        }

        // ---------- Carte ----------

        private void FillLegend()
        {
            var kinds = new[] { ContentKind.Folder, ContentKind.Video, ContentKind.Image, ContentKind.Audio, ContentKind.Archive, ContentKind.Executable, ContentKind.Document, ContentKind.System, ContentKind.Other };
            Legend.ItemsSource = kinds.Select(k => new KindRow { Label = DiskScanner.KindLabel(k), Swatch = ThemeManager.Brush(Treemap.KindColor(k)) }).ToList();
            if (Map.View != null)
            {
                _ = UpdateStats(Map.View);
            }
        }

        private void OnScan(object s, RoutedEventArgs e)
        {
            if (VolumePick.SelectedItem is VolumeVm v)
            {
                Analyze(v.Root);
            }
        }

        private async void OnScanFolder(object s, RoutedEventArgs e)
        {
            string path = null;
            try
            {
                path = FolderPicker.Pick("Dossier à cartographier", Hwnd());
            }
            catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException || ex is InvalidCastException)
            {
                path = await Dlg.Prompt("Dossier à cartographier", "Chemin complet", @"C:\");
            }
            if (!string.IsNullOrWhiteSpace(path))
            {
                Analyze(path.Trim());
            }
        }

        private void OnAnalyzeVolume(object s, RoutedEventArgs e)
        {
            if (((FrameworkElement)s).Tag is VolumeVm v)
            {
                VolumePick.SelectedItem = v;
                Analyze(v.Root);
            }
        }

        private void OnCancel(object s, RoutedEventArgs e) => _scan?.Cancel();

        /// <summary>Ouvre la carte et lance l'analyse de ce chemin.</summary>
        public async void Analyze(string root)
        {
            if (_scan != null)
            {
                return;
            }
            if (!Directory.Exists(root))
            {
                Toast.Show("Dossier introuvable : " + root, ToastKind.Warn);
                return;
            }

            Tabs.SelectedIndex = 1;
            var vol = (VolumesList.ItemsSource as IEnumerable<VolumeVm>)?.FirstOrDefault(v => v.Root.Equals(root, StringComparison.OrdinalIgnoreCase));
            _knownUsed = vol?.UsedBytes ?? 0;
            var letter = root.Substring(0, 1);
            _hdd = _letterToDisk.TryGetValue(letter, out var disk) && _rotational.Contains(disk);

            _scan = new CancellationTokenSource();
            var ct = _scan.Token;
            Map.Clear();
            _result = null;
            MapEmpty.Visibility = Visibility.Collapsed;
            MapBusy.Visibility = Visibility.Visible;
            CancelBtn.Visibility = Visibility.Visible;
            ScanBtn.IsEnabled = FolderBtn.IsEnabled = false;
            DeniedChip.Visibility = Visibility.Collapsed;
            Crumbs.Children.Clear();
            BusyBar.IsIndeterminate = _knownUsed == 0;
            BusyBar.Value = 0;
            BusySub.Text = "Démarrage…";
            BusyPath.Text = root;
            var ui = Dispatcher;
            var threads = DiskScanner.SuggestThreads(_hdd);

            try
            {
                var r = await DiskScanner.Scan(root, threads, p => ui.BeginInvoke(new Action(() => ShowProgress(p))), ct);
                _result = r;
                MapBusy.Visibility = Visibility.Collapsed;
                Map.Show(r.Root, false);
                ShowDenied(r);
                Journal.Note("Carte d'occupation : " + root,
                    r.Files.ToString("N0") + " fichiers, " + r.Dirs.ToString("N0") + " dossiers, " + Fmt.Size(r.Root.Size) + " en " + Fmt.Span(r.Elapsed) + " (" + r.Elapsed.TotalSeconds.ToString("0.0") + " s), "
                    + threads + " fils" + (r.Canceled ? ", interrompue" : ""), r.Canceled ? JournalLevel.Warning : JournalLevel.Success);
                if (r.Canceled)
                {
                    Toast.Show("Analyse interrompue : carte partielle.", ToastKind.Warn);
                }
            }
            catch (Exception ex)
            {
                MapBusy.Visibility = Visibility.Collapsed;
                MapEmpty.Visibility = Visibility.Visible;
                Journal.Note("Carte d'occupation impossible", ex.ToString(), JournalLevel.Error);
                Toast.Show("Analyse impossible : " + ex.Message, ToastKind.Error);
            }
            finally
            {
                _scan = null;
                CancelBtn.Visibility = Visibility.Collapsed;
                ScanBtn.IsEnabled = FolderBtn.IsEnabled = true;
            }
        }

        private void ShowProgress(ScanProgress p)
        {
            if (_scan == null)
            {
                return;
            }
            BusyTitle.Text = Fmt.Size(p.Bytes);
            BusySub.Text = p.Files.ToString("N0") + " fichiers · " + p.Dirs.ToString("N0") + " dossiers" + (p.Denied > 0 ? " · " + p.Denied.ToString("N0") + " refusés" : "");
            if (_knownUsed > 0)
            {
                BusyBar.Value = Math.Min(1, (double)p.Bytes / _knownUsed);
            }
            if (!string.IsNullOrEmpty(p.Current))
            {
                BusyPath.Text = p.Current;
            }
        }

        private void ShowDenied(ScanResult r)
        {
            if (r.DeniedDirs == 0)
            {
                DeniedChip.Visibility = Visibility.Collapsed;
                return;
            }
            var unseen = _knownUsed > r.Root.Size ? _knownUsed - r.Root.Size : 0;
            DeniedText.Text = r.DeniedDirs.ToString("N0") + " dossiers refusés" + (unseen > 0 ? ", environ " + Fmt.Size(unseen) + " non lus" : "");
            DeniedChip.ToolTip = "Ces dossiers n'ont pas été comptés." + (unseen > 0 ? " L'écart est calculé avec l'espace occupé du volume ; il inclut aussi les métadonnées NTFS et le cliché instantané." : "");
            DeniedChip.Visibility = Visibility.Visible;
        }

        private void OnViewChanged(DiskNode n)
        {
            BuildCrumbs(n);
            ViewTitle.Text = n.Name + " · " + Fmt.Size(n.Size);
            _ = UpdateStats(n);
        }

        private void BuildCrumbs(DiskNode n)
        {
            var chain = new List<DiskNode>();
            for (var x = n; x != null; x = x.Parent)
            {
                chain.Add(x);
            }
            chain.Reverse();
            Crumbs.Children.Clear();
            for (var i = 0; i < chain.Count; i++)
            {
                var c = chain[i];
                if (i > 0)
                {
                    var sep = new TextBlock { Text = "\uE76C", FontSize = 9, Margin = new Thickness(2, 0, 2, 0), VerticalAlignment = VerticalAlignment.Center };
                    sep.SetResourceReference(StyleProperty, "T.Icon");
                    sep.FontSize = 9;
                    sep.SetResourceReference(TextBlock.ForegroundProperty, "B.Dim");
                    Crumbs.Children.Add(sep);
                }
                var b = new Button { Content = c.Name.TrimEnd('\\'), IsHitTestVisible = i < chain.Count - 1 };
                b.SetResourceReference(StyleProperty, "Btn.Ghost");
                b.Padding = new Thickness(7, 3, 7, 3);
                b.FontSize = 12;
                if (i < chain.Count - 1)
                {
                    b.SetResourceReference(ForegroundProperty, "B.Dim");
                }
                b.Click += (s, e) => Map.Show(c);
                Crumbs.Children.Add(b);
            }
        }

        private async Task UpdateStats(DiskNode n)
        {
            var ticket = ++_statsTicket;
            var total = Math.Max(1.0, n.Size);
            var rows = new List<KindRow>();
            if (n.Kinds != null)
            {
                foreach (var k in Enumerable.Range(1, DiskScanner.KindCount - 1).OrderByDescending(k => n.Kinds[k]))
                {
                    if (n.Kinds[k] <= 0)
                    {
                        continue;
                    }
                    var share = n.Kinds[k] / total;
                    rows.Add(new KindRow
                    {
                        Label = DiskScanner.KindLabel((ContentKind)k),
                        Value = Fmt.Size(n.Kinds[k]) + " · " + Fmt.Pct(share),
                        Swatch = ThemeManager.Brush(Treemap.KindColor((ContentKind)k)),
                        Bar = new GridLength(Math.Max(.005, share), GridUnitType.Star),
                        Rest = new GridLength(Math.Max(.001, 1 - share), GridUnitType.Star)
                    });
                }
            }
            TypeRows.ItemsSource = rows;

            var top = await Task.Run(() => DiskScanner.TopFiles(n, 30));
            if (ticket != _statsTicket)
            {
                return;
            }
            TopList.ItemsSource = top.Select(x => new TopRow { Node = x, Name = x.Name, Size = Fmt.Size(x.Size), Path = x.FullPath }).ToList();
        }

        private void OnTopPick(object s, SelectionChangedEventArgs e)
        {
            if (TopList.SelectedItem is TopRow r)
            {
                Map.Select(r.Node);
            }
        }

        private void SetSelection(DiskNode n)
        {
            _sel = n;
            var has = n != null;
            ExploreBtn.IsEnabled = CopyBtn.IsEnabled = has;
            RecycleBtn.IsEnabled = has && n.Parent != null && !n.IsRest;
            SelText.Text = has ? n.FullPath : "Cliquez sur une tuile ou un fichier.";
            SelText.ToolTip = has ? n.FullPath : null;
        }

        private void OnMapMenu(DiskNode n)
        {
            var menu = new ContextMenu { PlacementTarget = Map };
            MenuItem Item(string h, RoutedEventHandler a)
            {
                var m = new MenuItem { Header = h };
                m.Click += a;
                menu.Items.Add(m);
                return m;
            }
            if (n.IsDir && n.Children != null && n.Children.Count > 0)
            {
                Item("Plonger dans ce dossier", (s, e) => Map.Show(n));
            }
            Item("Ouvrir dans l'Explorateur", OnExplore);
            Item("Copier le chemin", OnCopyPath);
            if (!n.IsDir)
            {
                Item("Autopsier ce fichier", OnAutopsy);
            }
            Item("Mettre à la Corbeille", OnRecycle);
            menu.IsOpen = true;
        }

        private DiskNode Target()
        {
            if (TopList.IsKeyboardFocusWithin && TopList.SelectedItem is TopRow r)
            {
                return r.Node;
            }
            return _sel;
        }

        private void OnExplore(object s, RoutedEventArgs e)
        {
            var n = Target() ?? Map.View;
            if (n == null)
            {
                return;
            }
            try
            {
                var p = n.FullPath;
                var args = n.IsDir && !n.IsRest ? "\"" + p + "\"" : "/select,\"" + p + "\"";
                Process.Start(new ProcessStartInfo(Sh.Explorer, args) { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                Toast.Show("Ouverture impossible : " + ex.Message, ToastKind.Warn);
            }
        }

        private void OnCopyPath(object s, RoutedEventArgs e)
        {
            var n = Target() ?? Map.View;
            if (n == null)
            {
                return;
            }
            try
            {
                Clipboard.SetText(n.FullPath);
                Toast.Show("Chemin copié.", ToastKind.Success);
            }
            catch (System.Runtime.InteropServices.COMException)
            {
                Toast.Show("Presse-papiers occupé, réessayez.", ToastKind.Warn);
            }
        }

        private void OnAutopsy(object s, RoutedEventArgs e)
        {
            var n = Target();
            if (n == null || n.IsDir || n.IsRest)
            {
                return;
            }
            FilesPage.PendingFile = n.FullPath;
            Nav.Go("files");
        }

        private async void OnRecycle(object s, RoutedEventArgs e)
        {
            var n = Target();
            if (n == null || n.Parent == null || n.IsRest)
            {
                return;
            }
            var path = n.FullPath;
            var no = DiskScanner.Forbidden(path);
            if (no != null)
            {
                Toast.Show("Refusé : " + no, ToastKind.Warn);
                return;
            }
            if (path.Length >= 260)
            {
                Toast.Show("Chemin trop long pour la Corbeille de Windows.", ToastKind.Warn);
                return;
            }

            var what = n.IsDir ? "ce dossier et ses " + n.FileCount.ToString("N0") + " fichiers" : "ce fichier";
            var ok = await Dlg.Confirm("Mettre à la Corbeille", "Envoyer " + what + " (" + Fmt.Size(n.Size) + ") à la Corbeille ?\n\n" + path +
                "\n\nSi Windows ne peut pas le recycler, il demandera avant de le détruire.", "Mettre à la Corbeille", Risk.Danger);
            if (!ok)
            {
                return;
            }

            try
            {
                var left = await DiskScanner.Recycle(new[] { path }, Hwnd());
                if (left.Count > 0)
                {
                    Journal.Note("Corbeille : non supprimé", path, JournalLevel.Warning);
                    Toast.Show("Élément toujours présent : opération annulée ou refusée.", ToastKind.Warn);
                    return;
                }
                Journal.Note("Mis à la Corbeille", path + " (" + Fmt.Size(n.Size) + ")", JournalLevel.Success);
                Toast.Show("Mis à la Corbeille, " + Fmt.Size(n.Size) + " libérables.", ToastKind.Success);
                var view = Map.View;
                var up = n.Parent;
                var viewInside = false;
                for (var x = view; x != null; x = x.Parent)
                {
                    if (x == n)
                    {
                        viewInside = true;
                    }
                }
                DiskScanner.Detach(n);
                Map.Select(null);
                Map.Show(viewInside ? up : view, false);
            }
            catch (Exception ex)
            {
                Journal.Note("Corbeille : échec", path + "\n" + ex.Message, JournalLevel.Error);
                Toast.Show("Échec : " + ex.Message, ToastKind.Error);
            }
        }

        // ---------- Gestion ----------
        // Chaque opération passe par Exec : relecture, contrôle, confirmation, nouvelle relecture, puis exécution tracée.

        private List<DmDisk> _dm = new List<DmDisk>();
        private DmDisk _dmDisk;
        private DmSlot _dmSlot;
        private bool _dmBusy;
        private readonly bool _admin = Elevation.IsAdmin;
        private Func<string> _submit;

        private const long Mo = 1024 * 1024;

        private async Task LoadManage()
        {
            try
            {
                ShowDisks(await DiskManager.Read());
            }
            catch (Exception ex)
            {
                DmEmpty.Text = "Lecture des disques impossible.";
                DmEmpty.Visibility = Visibility.Visible;
                Journal.Note("Gestion des disques : lecture en échec", ex.Message, JournalLevel.Warning);
            }
        }

        private void ShowDisks(List<DmDisk> disks)
        {
            _dm = disks;
            var slot = _dmSlot;
            _dmDisk = _dmDisk == null ? null : disks.FirstOrDefault(d => d.Number == _dmDisk.Number);
            _dmSlot = slot == null ? null : _dmDisk?.Slots.FirstOrDefault(x => x.Offset == slot.Offset && x.Size == slot.Size);
            DmEmpty.Text = "Aucun disque renvoyé par Windows. Le module Storage est peut-être indisponible.";
            DmEmpty.Visibility = disks.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            RenderDisks();
        }

        private void RenderDisks()
        {
            DmList.Children.Clear();
            foreach (var d in _dm)
            {
                DmList.Children.Add(DiskCard(d));
            }
            UpdateActions();
        }

        private void Select(DmDisk d, DmSlot slot)
        {
            _dmDisk = d;
            _dmSlot = slot;
            RenderDisks();
        }

        private static TextBlock Text(string text, string style, double size = 0)
        {
            var t = new TextBlock { Text = text ?? "", TextTrimming = TextTrimming.CharacterEllipsis };
            t.SetResourceReference(StyleProperty, style);
            t.TextWrapping = TextWrapping.NoWrap;
            if (size > 0)
            {
                t.FontSize = size;
            }
            return t;
        }

        private UIElement DiskCard(DmDisk d)
        {
            var card = new Border { Margin = new Thickness(0, 0, 0, 10) };
            card.SetResourceReference(StyleProperty, "Glass");
            var body = new StackPanel();
            card.Child = body;

            var head = new Grid { Background = Brushes.Transparent, Cursor = Cursors.Hand };
            head.ColumnDefinitions.Add(new ColumnDefinition());
            head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var names = new StackPanel();
            names.Children.Add(Text("Disque " + d.Number + " · " + d.Model, "T.H2"));
            var facts = new List<string> { Fmt.Size(d.Size), d.Raw ? "non initialisé" : d.Style };
            if (d.Bus.Length > 0)
            {
                facts.Add(d.Bus);
            }
            if (d.Health.Length > 0 && !d.Health.Equals("Healthy", StringComparison.OrdinalIgnoreCase))
            {
                facts.Add("santé : " + d.Health);
            }
            if (d.Serial.Trim().Length > 0)
            {
                facts.Add("série " + d.Serial.Trim());
            }
            names.Children.Add(Text(string.Join(" · ", facts), "T.Sub", 12));
            head.Children.Add(names);

            var chips = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Top };
            Grid.SetColumn(chips, 1);
            if (DiskPolicy.DiskProtection(d) != null)
            {
                chips.Children.Add(Chip("Protégé", "B.Warn", DiskPolicy.DiskProtection(d)));
            }
            if (d.Offline)
            {
                chips.Children.Add(Chip("Hors ligne", "B.Warn", null));
            }
            if (d.ReadOnly)
            {
                chips.Children.Add(Chip("Lecture seule", "B.Warn", null));
            }
            if (_dmDisk == d && _dmSlot == null)
            {
                chips.Children.Add(Chip("Sélectionné", "B.Accent", null));
            }
            head.Children.Add(chips);
            head.MouseLeftButtonUp += (s, e) => Select(d, null);
            head.MouseRightButtonUp += (s, e) =>
            {
                Select(d, null);
                Menu(d, null);
                e.Handled = true;
            };
            body.Children.Add(head);

            var bar = new Grid { Height = 56, Margin = new Thickness(0, 10, 0, 8) };
            foreach (var slot in d.Slots)
            {
                // Une partition de 100 Mo sur 2 To resterait sinon invisible, donc impossible à viser.
                var weight = Math.Max(slot.Size / (double)Math.Max(1, d.Size), .06);
                bar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(weight, GridUnitType.Star) });
                var v = SlotView(d, slot);
                Grid.SetColumn(v, bar.ColumnDefinitions.Count - 1);
                bar.Children.Add(v);
            }
            if (d.Slots.Count > 0)
            {
                body.Children.Add(bar);
            }

            var table = new StackPanel();
            table.Children.Add(TableRow(new[] { "VOLUME", "NOM", "TYPE", "TAILLE", "LIBRE", "ÉTAT" }, "T.Label", 0));
            foreach (var slot in d.Slots)
            {
                var cur = slot;
                var row = new Border { Background = Brushes.Transparent, CornerRadius = new CornerRadius(5), Padding = new Thickness(0, 3, 0, 3), Cursor = Cursors.Hand };
                if (_dmSlot == slot)
                {
                    row.SetResourceReference(Border.BackgroundProperty, "B.AccentSoft");
                }
                row.Child = TableRow(Cells(slot), "T.Body", 12.5);
                row.MouseLeftButtonUp += (s, e) => Select(d, cur);
                row.MouseRightButtonUp += (s, e) =>
                {
                    Select(d, cur);
                    Menu(d, cur);
                    e.Handled = true;
                };
                table.Children.Add(row);
            }
            body.Children.Add(table);
            return card;
        }

        private static Border Chip(string text, string brush, string tip)
        {
            var c = new Border { Margin = new Thickness(6, 0, 0, 0), ToolTip = tip };
            c.SetResourceReference(StyleProperty, "Chip");
            var t = new TextBlock { Text = text, FontSize = 11.5, FontWeight = FontWeights.SemiBold };
            t.SetResourceReference(TextBlock.ForegroundProperty, brush);
            c.Child = t;
            return c;
        }

        private static string[] Cells(DmSlot s)
        {
            if (s.IsFree)
            {
                return new[] { "—", "Espace non alloué", "Libre", Fmt.Size(s.Size), "", "" };
            }
            var p = s.Part;
            return new[]
            {
                p.Letter.Length == 1 ? p.Letter + ":" : "Partition " + p.Number, p.Label, DiskManager.TypeLabel(p), Fmt.Size(p.Size),
                p.Fs.Length > 0 && p.Free > 0 ? Fmt.Size(p.Free) : "", PartState(p)
            };
        }

        private static string PartState(DmPart p)
        {
            var l = new List<string>();
            if (p.IsSystem)
            {
                l.Add("Système");
            }
            if (p.IsBoot)
            {
                l.Add("Démarrage");
            }
            if (p.HasPagefile)
            {
                l.Add("Fichier d'échange");
            }
            if (p.HasVigie)
            {
                l.Add("Vigie");
            }
            if (p.Active)
            {
                l.Add("Active");
            }
            if (p.Hidden)
            {
                l.Add("Masquée");
            }
            if (p.Locked)
            {
                l.Add("BitLocker verrouillé");
            }
            else if (p.BitLocker.StartsWith("Unlocked", StringComparison.OrdinalIgnoreCase))
            {
                l.Add("BitLocker");
            }
            if (p.Health.Length > 0 && !p.Health.Equals("Healthy", StringComparison.OrdinalIgnoreCase))
            {
                l.Add(p.Health);
            }
            return string.Join(" · ", l);
        }

        private static Grid TableRow(string[] cells, string style, double size)
        {
            var widths = new[] { 1.1, 1.5, 1, .8, .8, 2.3 };
            var g = new Grid { Margin = new Thickness(4, 0, 4, 0) };
            for (var i = 0; i < cells.Length; i++)
            {
                g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(widths[i], GridUnitType.Star) });
                var t = Text(cells[i], style, size);
                t.Margin = new Thickness(0, 0, 8, 0);
                t.ToolTip = cells[i].Length > 12 ? cells[i] : null;
                Grid.SetColumn(t, i);
                g.Children.Add(t);
            }
            return g;
        }

        private static string SlotBrush(DmPart p)
        {
            if (DiskPolicy.Reserved(p) != null)
            {
                return "B.Dim";
            }
            if (p.Fs.Equals("NTFS", StringComparison.OrdinalIgnoreCase))
            {
                return "B.Accent2";
            }
            if (p.Fs.Equals("ReFS", StringComparison.OrdinalIgnoreCase))
            {
                return "B.Good";
            }
            return p.Fs.Length > 0 ? "B.Accent" : "B.Warn";
        }

        private FrameworkElement SlotView(DmDisk d, DmSlot slot)
        {
            var host = new Grid { Margin = new Thickness(0, 0, 3, 0), Background = Brushes.Transparent, Cursor = Cursors.Hand };
            var selected = _dmSlot == slot;
            var name = slot.IsFree ? "Non alloué" : slot.Part.Letter.Length == 1 ? slot.Part.Letter + ":" : DiskManager.TypeLabel(slot.Part);

            if (slot.IsFree)
            {
                var dash = new System.Windows.Shapes.Rectangle { RadiusX = 6, RadiusY = 6, StrokeThickness = selected ? 2 : 1.2, StrokeDashArray = new DoubleCollection { 4, 3 } };
                dash.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty, selected ? "B.Accent" : "B.Dim");
                host.Children.Add(dash);
            }
            else
            {
                var p = slot.Part;
                var key = SlotBrush(p);
                var frame = new Border { CornerRadius = new CornerRadius(6), BorderThickness = new Thickness(selected ? 2 : 1) };
                frame.SetResourceReference(Border.BackgroundProperty, "B.PanelHi");
                frame.SetResourceReference(Border.BorderBrushProperty, selected ? "B.Accent" : key);
                host.Children.Add(frame);

                // Le remplissage dit l'occupation du volume, sans lire la table.
                var used = p.Fs.Length > 0 && p.Size > 0 ? Math.Min(1, Math.Max(0, (p.Size - p.Free) / (double)p.Size)) : 0;
                if (used > 0)
                {
                    var fill = new Grid { Margin = new Thickness(2), IsHitTestVisible = false };
                    fill.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(used, GridUnitType.Star) });
                    fill.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1 - used, GridUnitType.Star) });
                    var b = new Border { CornerRadius = new CornerRadius(4), Opacity = .28 };
                    b.SetResourceReference(Border.BackgroundProperty, key);
                    fill.Children.Add(b);
                    host.Children.Add(fill);
                }
            }

            var label = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(7, 0, 5, 0), IsHitTestVisible = false };
            var title = Text(name, "T.Body", 12);
            title.FontWeight = FontWeights.SemiBold;
            label.Children.Add(title);
            label.Children.Add(Text(Fmt.Size(slot.Size), "T.Sub", 11));
            host.Children.Add(label);

            host.ToolTip = name + " · " + Fmt.Size(slot.Size) + (slot.IsFree ? "" : " · " + DiskManager.TypeLabel(slot.Part) + (slot.Part.Label.Length > 0 ? " · " + slot.Part.Label : ""));
            host.MouseLeftButtonUp += (s, e) => Select(d, slot);
            host.MouseRightButtonUp += (s, e) =>
            {
                Select(d, slot);
                Menu(d, slot);
                e.Handled = true;
            };
            return host;
        }

        private sealed class DmItem
        {
            public DmOp Op;
            public string Label;
            public bool Danger;
        }

        private static List<DmItem> OpsFor(DmDisk d, DmSlot slot)
        {
            DmItem I(DmOp op, string label, bool danger = false) => new DmItem { Op = op, Label = label, Danger = danger };
            if (slot == null)
            {
                return new List<DmItem>
                {
                    I(DmOp.Initialize, "Initialiser…", true),
                    I(DmOp.ConvertStyle, d.Mbr ? "Convertir en GPT" : "Convertir en MBR", true),
                    d.Offline ? I(DmOp.SetOnline, "Mettre en ligne") : I(DmOp.SetOffline, "Mettre hors ligne"),
                    d.ReadOnly ? I(DmOp.ClearReadOnly, "Retirer la lecture seule") : I(DmOp.SetReadOnly, "Lecture seule"),
                    I(DmOp.ClearDisk, "Effacer le disque", true)
                };
            }
            if (slot.IsFree)
            {
                return new List<DmItem> { I(DmOp.NewPartition, "Nouvelle partition…") };
            }
            var l = new List<DmItem>
            {
                I(DmOp.Open, "Ouvrir"), I(DmOp.Label, "Renommer…"), I(DmOp.ChangeLetter, "Changer la lettre…"), I(DmOp.RemoveLetter, "Retirer la lettre"),
                I(DmOp.Extend, "Étendre…"), I(DmOp.Shrink, "Réduire…")
            };
            if (d.Mbr)
            {
                l.Add(I(DmOp.SetActive, "Marquer active"));
            }
            l.Add(I(DmOp.Check, "Vérifier"));
            l.Add(I(DmOp.Optimize, "Optimiser"));
            l.Add(I(DmOp.Format, "Formater…", true));
            l.Add(I(DmOp.DeletePartition, "Supprimer", true));
            return l;
        }

        private void UpdateActions()
        {
            DmActions.Children.Clear();
            DmSelNote.Visibility = Visibility.Collapsed;
            if (_dmDisk == null)
            {
                DmSelTitle.Text = "Sélectionnez un disque, une partition ou un espace libre.";
                return;
            }
            var d = _dmDisk;
            var p = _dmSlot?.Part;
            DmSelTitle.Text = _dmSlot == null ? DiskManager.Describe(d)
                : _dmSlot.IsFree ? "Espace non alloué · " + Fmt.Size(_dmSlot.Size) + " · disque " + d.Number
                : "Partition " + p.Number + (p.Letter.Length == 1 ? " · " + p.Letter + ":" : "") + " · " + DiskManager.TypeLabel(p) + " · " + Fmt.Size(p.Size) + " · disque " + d.Number;

            var guard = p != null ? DiskPolicy.PartProtection(p) ?? DiskPolicy.DiskProtection(d) : DiskPolicy.DiskProtection(d);
            var note = guard != null ? "Protégé, " + guard + " : les opérations destructrices sont refusées." : p != null && p.Locked ? "Volume BitLocker verrouillé." : null;
            if (note != null)
            {
                DmSelNote.Text = note;
                DmSelNote.Visibility = Visibility.Visible;
            }

            foreach (var item in OpsFor(d, _dmSlot))
            {
                var v = DiskPolicy.Check(item.Op, d, p, _admin);
                var b = new Button { Content = !_admin && !v.Allowed ? (object)Vigie.Visual.AdminMark.With(item.Label) : item.Label, IsEnabled = v.Allowed && !_dmBusy, ToolTip = v.Reason ?? v.Warning };
                b.SetResourceReference(StyleProperty, item.Danger ? "Btn.Danger" : "Btn");
                b.Padding = new Thickness(10, 4, 10, 4);
                b.FontSize = 12;
                b.Margin = new Thickness(0, 0, 6, 4);
                ToolTipService.SetShowOnDisabled(b, true);
                var op = item.Op;
                var slot = _dmSlot;
                b.Click += (s, e) => _ = Act(op, d, slot);
                DmActions.Children.Add(b);
            }
        }

        private void Menu(DmDisk d, DmSlot slot)
        {
            var m = new ContextMenu();
            foreach (var item in OpsFor(d, slot))
            {
                var v = DiskPolicy.Check(item.Op, d, slot?.Part, _admin);
                var mi = new MenuItem { Header = item.Label, IsEnabled = v.Allowed && !_dmBusy, ToolTip = v.Reason ?? v.Warning };
                ToolTipService.SetShowOnDisabled(mi, true);
                var op = item.Op;
                mi.Click += (s, e) => _ = Act(op, d, slot);
                m.Items.Add(mi);
            }
            m.IsOpen = true;
        }

        private async Task Act(DmOp op, DmDisk d, DmSlot slot)
        {
            var p = slot?.Part;
            var v = DiskPolicy.Check(op, d, p, _admin);
            if (!v.Allowed)
            {
                Toast.Show(v.Reason, ToastKind.Warn);
                return;
            }
            CloseForm();
            try
            {
                switch (op)
                {
                    case DmOp.Open:
                        Process.Start(new ProcessStartInfo(Sh.Explorer, DiskScripts.Letter(p.Letter) + ":\\") { UseShellExecute = true });
                        break;
                    case DmOp.Initialize:
                        FormInitialize(d);
                        break;
                    case DmOp.ConvertStyle:
                        var to = d.Mbr ? "GPT" : "MBR";
                        await Exec(op, d, null, "Convertir le disque " + d.Number + " en " + to, "Le disque passe en " + to + ".", (x, _) => DiskScripts.ConvertStyle(x, to));
                        break;
                    case DmOp.ClearDisk:
                        await Exec(op, d, null, "Effacer le disque " + d.Number, "Toutes les partitions et leur contenu seront supprimés, table de partitions comprise.", (x, _) => DiskScripts.Clear(x));
                        break;
                    case DmOp.SetOnline:
                        await Exec(op, d, null, "Mettre en ligne le disque " + d.Number, null, (x, _) => DiskScripts.Online(x, true));
                        break;
                    case DmOp.SetOffline:
                        await Exec(op, d, null, "Mettre hors ligne le disque " + d.Number, "Ses volumes disparaissent jusqu'à sa remise en ligne.", (x, _) => DiskScripts.Online(x, false));
                        break;
                    case DmOp.SetReadOnly:
                        await Exec(op, d, null, "Lecture seule sur le disque " + d.Number, "Plus aucune écriture ne sera possible sur ce disque.", (x, _) => DiskScripts.ReadOnly(x, true));
                        break;
                    case DmOp.ClearReadOnly:
                        await Exec(op, d, null, "Retirer la lecture seule du disque " + d.Number, null, (x, _) => DiskScripts.ReadOnly(x, false));
                        break;
                    case DmOp.NewPartition:
                        FormNew(d, slot);
                        break;
                    case DmOp.Format:
                        FormFormat(d, p);
                        break;
                    case DmOp.Label:
                        FormRename(d, p);
                        break;
                    case DmOp.ChangeLetter:
                        FormLetterChange(d, p);
                        break;
                    case DmOp.RemoveLetter:
                        await Exec(op, d, p, "Retirer la lettre " + p.Letter + ":", "Le contenu reste intact mais le volume n'est plus accessible par une lettre.", (x, y) => DiskScripts.RemoveLetter(x, y));
                        break;
                    case DmOp.Extend:
                    case DmOp.Shrink:
                        await FormResize(op, d, p, v.Warning);
                        break;
                    case DmOp.DeletePartition:
                        await Exec(op, d, p, "Supprimer la partition " + p.Number + " du disque " + d.Number, "La partition et son contenu disparaissent.", (x, y) => DiskScripts.Delete(x, y));
                        break;
                    case DmOp.SetActive:
                        await Exec(op, d, p, "Marquer active la partition " + p.Number, "Le BIOS tentera de démarrer sur cette partition.", (x, y) => DiskScripts.Active(x, y));
                        break;
                    case DmOp.Check:
                        await Exec(op, d, p, "Vérifier " + p.Letter + ":", null, (x, y) => DiskScripts.Check(y));
                        break;
                    case DmOp.Optimize:
                        await Exec(op, d, p, "Optimiser " + p.Letter + ":", null, (x, y) => DiskScripts.Optimize(y));
                        break;
                }
            }
            catch (ArgumentException ex)
            {
                Toast.Show(ex.Message, ToastKind.Error);
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception || ex is InvalidOperationException)
            {
                Toast.Show("Échec : " + ex.Message, ToastKind.Error);
            }
        }

        private static void Refused(string title, string reason)
        {
            Journal.Note("Gestion des disques refusée : " + title, reason, JournalLevel.Warning);
            Toast.Show(reason, ToastKind.Warn);
        }

        /// <summary>
        /// Seul chemin vers une modification. Le script n'est construit qu'après la dernière relecture ;
        /// il recontrôle encore l'identité du disque au moment de s'exécuter.
        /// </summary>
        private async Task Exec(DmOp op, DmDisk d, DmPart p, string title, string effect, Func<DmDisk, DmPart, string> build, Func<DmDisk, string> precheck = null)
        {
            if (_dmBusy)
            {
                return;
            }
            _dmBusy = true;
            UpdateActions();
            DmSelNote.Text = "Contrôle de la cible…";
            DmSelNote.Visibility = Visibility.Visible;
            try
            {
                var v = DiskPolicy.Revalidate(op, d, p, await DiskManager.Read(), _admin, out var disk, out var part);
                var problem = v.Allowed ? precheck?.Invoke(disk) : v.Reason;
                if (problem != null)
                {
                    Refused(title, problem);
                    return;
                }

                if (DiskPolicy.IsDestructive(op))
                {
                    var users = part != null && part.Letter.Length == 1 ? await DiskManager.VolumeUsers(part.Letter) : new List<string>();
                    var msg = DiskManager.Describe(disk) + "\n\n" + effect + "\n\nSera perdu :\n" + DiskManager.LossOf(disk, part) +
                              (users.Count > 0 ? "\n\nVolume en cours d'usage par : " + string.Join(", ", users.Take(6)) + (users.Count > 6 ? "…" : "") : "");
                    if (!await Dlg.Confirm(title, msg, "Continuer", Risk.Danger))
                    {
                        return;
                    }

                    var expected = part != null && part.Letter.Length == 1 ? part.Letter : disk.Number.ToString();
                    var typed = await Dlg.Prompt(title, part != null && part.Letter.Length == 1
                        ? "Pour confirmer, saisissez la lettre du volume (" + expected + ")."
                        : "Pour confirmer, saisissez le numéro du disque (" + expected + ").");
                    if (typed == null)
                    {
                        return;
                    }
                    if (!DiskPolicy.TypedOk(typed, expected))
                    {
                        Refused(title, "Saisie différente de « " + expected + " » : rien n'a été fait.");
                        return;
                    }
                }
                else if (effect != null || v.Warning != null)
                {
                    var msg = DiskManager.Describe(disk) + "\n\n" + (effect ?? "") + (v.Warning != null ? "\n\n" + v.Warning : "");
                    if (!await Dlg.Confirm(title, msg.TrimEnd(), "Exécuter", Risk.Caution))
                    {
                        return;
                    }
                }

                // Le dialogue a pu rester ouvert longtemps : on revérifie juste avant d'agir.
                v = DiskPolicy.Revalidate(op, d, p, await DiskManager.Read(), _admin, out disk, out part);
                problem = v.Allowed ? precheck?.Invoke(disk) : v.Reason;
                if (problem != null)
                {
                    Refused(title, problem);
                    return;
                }

                await ActionRunner.Stream(title, ActKind.Ps, build(disk, part));
            }
            catch (ArgumentException ex)
            {
                Refused(title, ex.Message);
            }
            finally
            {
                _dmBusy = false;
                _ = LoadHealth();
                await LoadManage();
            }
        }

        // ---------- Formulaire ----------

        private void OpenForm(string title, string note, string ok, Func<string> submit, bool style = false, bool size = false, bool letter = false, bool fs = false, bool label = false)
        {
            FormTitle.Text = title;
            FormNote.Text = note ?? "";
            FormNote.Visibility = string.IsNullOrEmpty(note) ? Visibility.Collapsed : Visibility.Visible;
            FormOk.Content = ok;
            FormError.Visibility = Visibility.Collapsed;
            RowStyle.Visibility = style ? Visibility.Visible : Visibility.Collapsed;
            RowSize.Visibility = size ? Visibility.Visible : Visibility.Collapsed;
            RowLetter.Visibility = letter ? Visibility.Visible : Visibility.Collapsed;
            RowFs.Visibility = fs ? Visibility.Visible : Visibility.Collapsed;
            RowUnit.Visibility = fs ? Visibility.Visible : Visibility.Collapsed;
            FormQuick.Visibility = fs ? Visibility.Visible : Visibility.Collapsed;
            RowLabel.Visibility = label ? Visibility.Visible : Visibility.Collapsed;
            _submit = submit;
            DmForm.Visibility = Visibility.Visible;
        }

        private void CloseForm()
        {
            _submit = null;
            DmForm.Visibility = Visibility.Collapsed;
        }

        private void OnFormCancel(object s, RoutedEventArgs e) => CloseForm();

        private void OnFormOk(object s, RoutedEventArgs e)
        {
            string err;
            try
            {
                err = _submit?.Invoke();
            }
            catch (ArgumentException ex)
            {
                err = ex.Message;
            }
            if (err == null)
            {
                CloseForm();
                return;
            }
            FormError.Text = err;
            FormError.Visibility = Visibility.Visible;
        }

        private void FillFs(string current)
        {
            var refs = DiskManager.RefsAllowed();
            var list = DiskScripts.FileSystems.Where(f => f != "ReFS" || refs).ToList();
            FormFs.ItemsSource = list;
            FormFsNote.Text = refs ? "" : "ReFS n'est pas proposé : cette édition de Windows ne le formate pas.";
            FormFsNote.Visibility = refs ? Visibility.Collapsed : Visibility.Visible;
            FormFs.SelectedItem = list.FirstOrDefault(f => f.Equals(current, StringComparison.OrdinalIgnoreCase)) ?? "NTFS";
            FormQuick.IsChecked = true;
            FillUnits();
        }

        private void OnFormFs(object s, SelectionChangedEventArgs e) => FillUnits();

        private void FillUnits()
        {
            var refs = FormFs.SelectedItem as string == "ReFS";
            var list = new List<DmChoice> { new DmChoice { Label = "Par défaut", Value = 0 } };
            foreach (var u in refs ? new long[] { 4096, 65536 } : new long[] { 512, 1024, 2048, 4096, 8192, 16384, 32768, 65536 })
            {
                list.Add(new DmChoice { Label = u < 1024 ? u + " octets" : u / 1024 + " Ko", Value = u });
            }
            FormUnit.ItemsSource = list;
            FormUnit.SelectedIndex = 0;
        }

        private long UnitChoice => (FormUnit.SelectedItem as DmChoice)?.Value ?? 0;

        private void FormInitialize(DmDisk d)
        {
            FormStyle.ItemsSource = DiskScripts.Styles;
            FormStyle.SelectedIndex = 0;
            OpenForm("Initialiser le disque " + d.Number, "GPT convient à tout disque récent. MBR ne sert qu'aux machines anciennes et s'arrête à 2 To.", "Continuer", () =>
            {
                var style = FormStyle.SelectedItem as string;
                _ = Exec(DmOp.Initialize, d, null, "Initialiser le disque " + d.Number, "Une table de partitions " + style + " sera écrite.", (x, _) => DiskScripts.Initialize(x, style));
                return null;
            }, style: true);
        }

        private void FillLetters(bool allowNone)
        {
            var l = DiskManager.FreeLetters(_dm).Select(x => new DmChoice { Label = x + ":", Value = x[0] }).ToList();
            if (allowNone)
            {
                l.Insert(0, new DmChoice { Label = "Aucune", Value = 0 });
            }
            FormLetter.ItemsSource = l;
            FormLetter.SelectedIndex = allowNone && l.Count > 1 ? 1 : 0;
        }

        private string LetterChoice => FormLetter.SelectedItem is DmChoice c && c.Value > 0 ? ((char)c.Value).ToString() : "";

        private void FormNew(DmDisk d, DmSlot slot)
        {
            DiskManager.FreeBounds(slot, out var offset, out var max);
            if (max < 8 * Mo)
            {
                Toast.Show("Espace trop petit pour une partition.", ToastKind.Warn);
                return;
            }
            FormSize.Text = (max / Mo).ToString();
            FormBounds.Text = "De 8 à " + max / Mo + " Mo, soit au plus " + Fmt.Size(max) + ".";
            FormLabel.Text = "";
            FillLetters(true);
            FillFs("NTFS");
            OpenForm("Nouvelle partition sur le disque " + d.Number, null, "Créer", () =>
            {
                if (!long.TryParse(FormSize.Text.Trim(), out var mo) || mo < 8 || mo > max / Mo)
                {
                    return "Taille hors bornes.";
                }
                var fs = FormFs.SelectedItem as string;
                var size = mo * Mo;
                var problem = DiskScripts.FsProblem(fs, size);
                if (problem != null)
                {
                    return problem;
                }
                var label = DiskScripts.LabelOf(FormLabel.Text.Trim(), fs);
                var letter = LetterChoice;
                var unit = UnitChoice;
                var quick = FormQuick.IsChecked == true;
                var free = DiskPolicy.DiskProtection(d) != null ? " Ce disque est protégé : la création ne touche que l'espace libre." : "";
                _ = Exec(DmOp.NewPartition, d, null, "Nouvelle partition sur le disque " + d.Number,
                    "Création de " + Fmt.Size(size) + " en " + fs + (letter.Length > 0 ? " sur " + letter + ":" : "") + "." + free,
                    (x, _) => DiskScripts.NewPartition(x, offset, size, letter, fs, label, unit, quick),
                    x => DiskPolicy.FitsFree(x, offset, size) ? null : "Cet espace n'est plus libre : opération annulée.");
                return null;
            }, size: true, letter: true, fs: true, label: true);
        }

        private void FormFormat(DmDisk d, DmPart p)
        {
            FormLabel.Text = p.Label;
            FillFs(p.Fs);
            OpenForm("Formater " + (p.Letter.Length == 1 ? p.Letter + ":" : "la partition " + p.Number), "Tout le contenu du volume sera perdu.", "Continuer", () =>
            {
                var fs = FormFs.SelectedItem as string;
                var problem = DiskScripts.FsProblem(fs, p.Size);
                if (problem != null)
                {
                    return problem;
                }
                var label = DiskScripts.LabelOf(FormLabel.Text.Trim(), fs);
                var unit = UnitChoice;
                var quick = FormQuick.IsChecked == true;
                _ = Exec(DmOp.Format, d, p, "Formater " + (p.Letter.Length == 1 ? p.Letter + ":" : "la partition " + p.Number), "Formatage en " + fs + (quick ? ", rapide." : ", complet."),
                    (x, y) => DiskScripts.Format(x, y, fs, label, unit, quick));
                return null;
            }, fs: true, label: true);
        }

        private void FormRename(DmDisk d, DmPart p)
        {
            FormLabel.Text = p.Label;
            OpenForm("Renommer " + (p.Letter.Length == 1 ? p.Letter + ":" : "la partition " + p.Number), null, "Renommer", () =>
            {
                var label = DiskScripts.LabelOf(FormLabel.Text.Trim(), p.Fs);
                _ = Exec(DmOp.Label, d, p, "Renommer le volume", null, (x, y) => DiskScripts.Label(x, y, label));
                return null;
            }, label: true);
        }

        private void FormLetterChange(DmDisk d, DmPart p)
        {
            FillLetters(false);
            OpenForm(p.Letter.Length == 1 ? "Changer la lettre " + p.Letter + ":" : "Attribuer une lettre", null, "Appliquer", () =>
            {
                var letter = LetterChoice;
                if (letter.Length == 0)
                {
                    return "Choisissez une lettre.";
                }
                _ = Exec(DmOp.ChangeLetter, d, p, "Lettre " + letter + ": pour la partition " + p.Number, "Le volume devient " + letter + ":.", (x, y) => DiskScripts.ChangeLetter(x, y, letter));
                return null;
            }, letter: true);
        }

        private async Task FormResize(DmOp op, DmDisk d, DmPart p, string warning)
        {
            var extend = op == DmOp.Extend;
            var bounds = await DiskManager.SupportedSize(d, p);
            if (bounds == null)
            {
                Toast.Show("Windows n'a pas donné les bornes de cette partition.", ToastKind.Warn);
                return;
            }
            var low = extend ? p.Size / Mo + 1 : (bounds.Value.min + Mo - 1) / Mo;
            var high = extend ? bounds.Value.max / Mo : (p.Size - 1) / Mo;
            if (low > high)
            {
                Toast.Show(extend ? "Aucun espace libre contigu après cette partition." : "Cette partition ne peut pas être réduite davantage.", ToastKind.Warn);
                return;
            }
            FormSize.Text = (extend ? high : low).ToString();
            FormBounds.Text = "Actuellement " + p.Size / Mo + " Mo. Nouvelle taille : de " + low + " à " + high + " Mo.";
            OpenForm((extend ? "Étendre " : "Réduire ") + (p.Letter.Length == 1 ? p.Letter + ":" : "la partition " + p.Number), warning, extend ? "Étendre" : "Réduire", () =>
            {
                if (!long.TryParse(FormSize.Text.Trim(), out var mo) || mo < low || mo > high)
                {
                    return "Taille hors bornes.";
                }
                var size = mo * Mo;
                _ = Exec(op, d, p, (extend ? "Étendre" : "Réduire") + " la partition " + p.Number, "Nouvelle taille : " + Fmt.Size(size) + ".", (x, y) => DiskScripts.Resize(x, y, size));
                return null;
            }, size: true);
        }

        private static IntPtr Hwnd()
        {
            var w = Application.Current?.MainWindow;
            return w == null ? IntPtr.Zero : new WindowInteropHelper(w).Handle;
        }
    }
}

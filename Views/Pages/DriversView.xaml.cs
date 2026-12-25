using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Threading;
using Vigie.Core;

namespace Vigie.Views.Pages
{
    public sealed class EmptyToCollapsed : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
            string.IsNullOrEmpty(value as string) ? Visibility.Collapsed : Visibility.Visible;

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
    }

    public sealed class DriverFilter
    {
        public DriverFilter(string label, Func<DeviceReport, bool> accepts)
        {
            Label = label;
            Accepts = accepts;
        }
        public string Label { get; }
        public Func<DeviceReport, bool> Accepts { get; }
        public override string ToString() => Label;
    }

    /// <summary>
    /// Onglet Pilotes et matériel. L'inventaire est local et se lit à l'ouverture. Tout ce qui contacte un service en ligne
    /// part d'un clic : Vérifier en ligne, Télécharger, Installer et les liens vers les sites des fabricants.
    /// </summary>
    public partial class DriversView : UserControl
    {
        private const string OptionalUpdates = "ms-settings:windowsupdate-optionalupdates";

        public static string DownloadHint => "Enregistre le paquet Microsoft dans " + DriverDownloader.DefaultRoot + " et vérifie son SHA-256, sans l'installer.";

        public static string InstallHint => "Télécharge le paquet Microsoft, vérifie son SHA-256 et l'installe après votre confirmation" +
                                            (Elevation.IsAdmin ? "." : " et l'autorisation de Windows.");

        private readonly DriverScanService _scan = new DriverScanService();
        private readonly DriverDownloader _downloader = new DriverDownloader();
        private readonly Dictionary<DeviceReport, CancellationTokenSource> _downloads = new Dictionary<DeviceReport, CancellationTokenSource>();
        private readonly ObservableCollection<DeviceReport> _reports = new ObservableCollection<DeviceReport>();
        private readonly ObservableCollection<DeviceReport> _updates = new ObservableCollection<DeviceReport>();
        private readonly ObservableCollection<DeviceReport> _issues = new ObservableCollection<DeviceReport>();
        private readonly ObservableCollection<DeviceReport> _optional = new ObservableCollection<DeviceReport>();
        private readonly ObservableCollection<DriverStorePackage> _store = new ObservableCollection<DriverStorePackage>();
        private readonly ObservableCollection<SourceReport> _sources = new ObservableCollection<SourceReport>();
        private readonly ListCollectionView _allView, _hwView, _storeView;
        private readonly DispatcherTimer _summaryTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
        private Dictionary<string, DeviceReport> _byId = new Dictionary<string, DeviceReport>(StringComparer.OrdinalIgnoreCase);
        private CancellationTokenSource _cancel;
        private string _boardUrl;
        private bool _ready, _scanning, _verified, _loading;

        /// <summary>État commun de la page (texte, travail en cours) : même indicateur que les autres onglets.</summary>
        public Action<string, bool> Status;
        public Action<string> Summary;

        public DriversView()
        {
            InitializeComponent();

            _allView = new ListCollectionView(_reports) { Filter = o => MatchAll((DeviceReport)o) };
            _allView.SortDescriptions.Add(new SortDescription(nameof(DeviceReport.NeedsAttention), ListSortDirection.Descending));
            _allView.SortDescriptions.Add(new SortDescription(nameof(DeviceReport.Category), ListSortDirection.Ascending));
            _allView.SortDescriptions.Add(new SortDescription(nameof(DeviceReport.Name), ListSortDirection.Ascending));
            AllGrid.ItemsSource = _allView;

            _hwView = new ListCollectionView(_reports) { Filter = o => MatchHardware((DeviceReport)o) };
            _hwView.GroupDescriptions.Add(new PropertyGroupDescription(nameof(DeviceReport.Category)));
            _hwView.SortDescriptions.Add(new SortDescription(nameof(DeviceReport.Category), ListSortDirection.Ascending));
            _hwView.SortDescriptions.Add(new SortDescription(nameof(DeviceReport.Name), ListSortDirection.Ascending));
            HwGrid.ItemsSource = _hwView;

            _storeView = new ListCollectionView(_store) { Filter = o => MatchStore((DriverStorePackage)o) };
            StoreGrid.ItemsSource = _storeView;

            UpdatesList.ItemsSource = _updates;
            IssuesList.ItemsSource = _issues;
            OptionalList.ItemsSource = _optional;
            SourcesList.ItemsSource = _sources;

            FilterBox.ItemsSource = new[]
            {
                new DriverFilter("Tous les pilotes", r => true),
                new DriverFilter("Mises à jour", r => r.HasUpdate),
                new DriverFilter("Manquants ou en erreur", r => r.NeedsAttention),
                new DriverFilter("Pilotes tiers", r => r.Device.IsOemDriver),
                new DriverFilter("Non vérifiables", r => r.State == UpdateState.NoData || r.State == UpdateState.CheckFailed),
                new DriverFilter("Présents uniquement", r => r.Device.IsPresent),
                new DriverFilter("Déconnectés", r => !r.Device.IsPresent),
            };
            FilterBox.SelectedIndex = 0;

            _summaryTimer.Tick += (s, e) => RefreshSummary();
            // Une recherche Windows Update vit dans un PowerShell à part : elle ne doit pas survivre à Vigie.
            Dispatcher.ShutdownStarted += (s, e) =>
            {
                _cancel?.Cancel();
                foreach (var c in _downloads.Values)
                {
                    c.Cancel();
                }
            };
            _ready = true;
            ShowView();
            RefreshUpdatesNote();
        }

        // ---------- Inventaire ----------

        /// <summary>Appelé à la première ouverture de l'onglet. Ne fait aucun accès réseau.</summary>
        public void Start() => _ = LoadInventory();

        private async Task LoadInventory()
        {
            if (_loading || _scanning)
            {
                return;
            }
            _loading = true;
            Status?.Invoke("Lecture des pilotes, quelques secondes…", true);
            UpdateButtons();
            try
            {
                var result = await Task.Run(() => _scan.ReadInventoryAsync(CancellationToken.None));
                _verified = false;
                ShowInventory(result);
                Status?.Invoke(_reports.Count == 0 ? "Aucun appareil lu : l'inventaire Windows ne répond pas." : null, false);
            }
            catch (Exception ex)
            {
                Status?.Invoke("Pilotes indisponibles : " + ex.Message, false);
            }
            _loading = false;
            UpdateButtons();
        }

        private void OnReload(object s, RoutedEventArgs e) => _ = LoadInventory();

        /// <summary>L'inventaire local est complet : tout s'affiche sans attendre les sources réseau.</summary>
        private void ShowInventory(DriverScanResult result)
        {
            var ordered = result.Reports.OrderBy(r => r.Name).ToList();
            _byId = new Dictionary<string, DeviceReport>(StringComparer.OrdinalIgnoreCase);
            foreach (var r in ordered)
            {
                _byId[r.Device.InstanceId] = r;
            }
            Replace(_reports, ordered);
            Replace(_store, result.StorePackages.OrderBy(p => p.ClassName).ThenBy(p => p.Provider));
            Replace(_sources, result.Sources);

            var sys = result.System;
            var board = string.Join(" ", new[] { sys.BoardManufacturer, sys.BoardProduct }.Where(x => x.Length > 0));
            SystemLine.Text = (board.Length > 0 ? board + "  ·  " : "") + sys.OsName + " build " + sys.OsBuild + "." + sys.OsRevision;
            _boardUrl = VendorLinks.ForBoard(sys);
            BoardBtn.Visibility = _boardUrl != null ? Visibility.Visible : Visibility.Collapsed;

            Select(null);
            RefreshSummary();
            RefreshViews();
        }

        // ---------- Vérification en ligne ----------

        private void OnScan(object s, RoutedEventArgs e) => _ = Scan(false);
        private void OnFreshScan(object s, RoutedEventArgs e) => _ = Scan(true);
        private void OnCancelScan(object s, RoutedEventArgs e) => _cancel?.Cancel();

        private async Task Scan(bool ignoreCache)
        {
            if (_scanning || _loading || _downloads.Count > 0)
            {
                return;
            }

            _scanning = true;
            _cancel = new CancellationTokenSource();
            ScanBar.Value = 0;
            ScanText.Text = "Démarrage…";
            UpdateButtons();
            RefreshUpdatesNote();

            var progress = new Progress<DriverScanProgress>(p =>
            {
                if (p.Percent >= 0)
                {
                    ScanBar.Value = p.Percent;
                }
                ScanText.Text = p.Message;
            });
            var inventory = new Progress<DriverScanResult>(ShowInventory);
            var verdicts = new Progress<DeviceReport>(ShowVerdict);

            try
            {
                var token = _cancel.Token;
                var result = await Task.Run(() => _scan.RunAsync(progress, token, ignoreCache, inventory, verdicts), token);
                foreach (var r in result.Reports)
                {
                    ShowVerdict(r);
                }
                Replace(_sources, result.Sources);
                _verified = true;
                var when = "Vérifié le " + result.CompletedAt.ToString("dd/MM/yyyy à HH:mm");
                Journal.Note("Pilotes vérifiés en ligne", when + "\n" + string.Join("\n", result.Sources.Select(x => x.Name + " : " + x.StateLabel + ". " + x.Detail)), JournalLevel.Success);
                Toast.Show("Vérification des pilotes terminée.", ToastKind.Success);
            }
            catch (OperationCanceledException)
            {
                foreach (var r in _reports.Where(x => x.State == UpdateState.Pending).ToList())
                {
                    var cancelled = new DeviceReport(r.Device) { State = UpdateState.NotChecked };
                    cancelled.Evidence.Add("Analyse annulée avant la vérification de cet appareil.");
                    r.CopyFrom(cancelled);
                }
                Replace(_sources, _sources.Where(x => x.State != SourceState.Running).ToList());
                Toast.Show("Vérification annulée : les appareils restants n'ont pas été vérifiés.", ToastKind.Warn);
            }
            catch (Exception ex)
            {
                foreach (var r in _reports.Where(x => x.State == UpdateState.Pending).ToList())
                {
                    var failed = new DeviceReport(r.Device) { State = UpdateState.CheckFailed };
                    failed.Evidence.Add("Vérification impossible : " + ex.Message);
                    r.CopyFrom(failed);
                }
                Journal.Note("Échec de la vérification des pilotes", ex.Message, JournalLevel.Error);
                Toast.Show("La vérification a échoué : " + ex.Message, ToastKind.Error);
            }
            finally
            {
                _scanning = false;
                _cancel.Dispose();
                _cancel = null;
                UpdateButtons();
                RefreshSummary();
                RefreshViews();
            }
        }

        private void ShowVerdict(DeviceReport verdict)
        {
            if (_byId.TryGetValue(verdict.Device.InstanceId, out var shown))
            {
                if (!ReferenceEquals(shown, verdict))
                {
                    shown.CopyFrom(verdict);
                }
            }
            else
            {
                _byId[verdict.Device.InstanceId] = verdict;
                _reports.Add(verdict);
            }
            _summaryTimer.Stop();
            _summaryTimer.Start();
        }

        private void UpdateButtons()
        {
            ScanPanel.Visibility = _scanning ? Visibility.Visible : Visibility.Collapsed;
            CancelBtn.Visibility = _scanning ? Visibility.Visible : Visibility.Collapsed;
            // Une nouvelle analyse remplace les lignes affichées : elle attend la fin des téléchargements.
            var free = !_scanning && !_loading && _downloads.Count == 0;
            ScanBtn.IsEnabled = free;
            FreshBtn.IsEnabled = free;
            RescanBtn.IsEnabled = free;
        }

        private void RefreshSummary()
        {
            _summaryTimer.Stop();

            SyncList(_updates, _reports.Where(r => r.HasUpdate && !r.IsMissing).OrderByDescending(r => r.State).ThenBy(r => r.Name));
            SyncList(_issues, _reports.Where(r => r.NeedsAttention).OrderBy(r => r.Name));
            SyncList(_optional, _reports.Where(r => r.State == UpdateState.VendorDriverAvailable).OrderBy(r => r.Name));

            var present = _reports.Where(r => r.Device.IsPresent).ToList();
            var bad = _reports.Count(r => r.IsMissing) + _reports.Count(r => r.HasFault);
            NumUpdates.Text = _verified || _scanning ? _updates.Count.ToString() : "—";
            NumMissing.Text = _reports.Count(r => r.IsMissing).ToString();
            NumFaults.Text = _reports.Count(r => r.HasFault).ToString();
            NumOk.Text = present.Count(r => r.State == UpdateState.UpToDate || r.State == UpdateState.WindowsManaged).ToString();
            NumUnknown.Text = _verified || _scanning
                ? present.Count(r => r.State == UpdateState.NoData || r.State == UpdateState.CheckFailed || r.State == UpdateState.Deferred).ToString() : "—";

            ViewUpdates.Content = _verified || _scanning ? "Mises à jour (" + _updates.Count + ")" : "Mises à jour";
            IssuesBlock.Visibility = _issues.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            NoIssues.Visibility = _issues.Count == 0 && _reports.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            OptionalBlock.Visibility = _optional.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            RefreshDownloadable();
            RefreshUpdatesNote();

            Summary?.Invoke(_reports.Count(r => r.Device.HasDriver) + " pilotes, " + bad + " périphérique(s) en erreur.");
        }

        private void RefreshDownloadable()
        {
            var n = _updates.Count(r => r.CanDownload);
            DownloadAllBtn.Content = "Tout télécharger (" + n + ")";
            DownloadAllBtn.Visibility = n > 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        private void RefreshUpdatesNote()
        {
            var empty = _updates.Count == 0;
            UpdatesNote.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
            UpdatesNoteText.Text = _scanning ? "Recherche en cours : les mises à jour apparaîtront ici dès qu'elles sont confirmées."
                : _verified ? "Aucune mise à jour trouvée par Windows Update, au Catalogue Microsoft ni sur le site d'AMD."
                : "La recherche de mises à jour contacte Windows Update, le Catalogue Microsoft et le site d'AMD : elle ne part qu'avec le bouton « Vérifier en ligne ».";
        }

        private void RefreshViews()
        {
            _allView.Refresh();
            _hwView.Refresh();
            _storeView.Refresh();
            UpdateCount();
        }

        // ---------- Sous-vues, recherche et filtres ----------

        private void OnView(object s, RoutedEventArgs e)
        {
            if (!_ready)
            {
                return;
            }
            Select(null);
            ShowView();
        }

        private void ShowView()
        {
            PaneSummary.Visibility = ViewSummary.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
            PaneUpdates.Visibility = ViewUpdates.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
            HwGrid.Visibility = ViewHardware.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
            AllGrid.Visibility = ViewAll.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
            PaneStore.Visibility = ViewStore.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;

            var searchable = ViewHardware.IsChecked == true || ViewAll.IsChecked == true || ViewStore.IsChecked == true;
            SearchRow.Visibility = searchable ? Visibility.Visible : Visibility.Collapsed;
            AllTools.Visibility = ViewAll.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
            ShowAllHw.Visibility = ViewHardware.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
            UpdateCount();
        }

        /// <summary>Ctrl+F : hors des listes, c'est « Tous les pilotes » qui se cherche.</summary>
        public void FocusSearch()
        {
            if (SearchRow.Visibility != Visibility.Visible)
            {
                ViewAll.IsChecked = true;
            }
            Dispatcher.BeginInvoke(new Action(Bar.FocusInput), DispatcherPriority.Input);
        }

        private bool MatchesQuery(DeviceReport r)
        {
            var q = Bar.Query;
            return q.Length == 0 || PageKit.Has(r.Name, q) || PageKit.Has(r.ProviderDisplay, q) || PageKit.Has(r.ManufacturerDisplay, q) || PageKit.Has(r.VersionDisplay, q)
                   || PageKit.Has(r.Category, q) || PageKit.Has(r.InfDisplay, q) || PageKit.Has(r.HardwareIdsText, q) || PageKit.Has(r.HealthDetail, q);
        }

        private bool MatchAll(DeviceReport r)
        {
            if (FilterBox.SelectedItem is DriverFilter f && !f.Accepts(r))
            {
                return false;
            }
            if (HideInbox.IsChecked == true && r.IsMicrosoftDriver && !r.NeedsAttention)
            {
                return false;
            }
            return MatchesQuery(r);
        }

        private bool MatchHardware(DeviceReport r) =>
            r.Device.IsPresent && (r.Device.IsPhysical || r.NeedsAttention)
            && (ShowAllHw.IsChecked == true || IsNotable(r)) && MatchesQuery(r);

        private static bool IsNotable(DeviceReport r) =>
            r.NeedsAttention || r.Device.IsOemDriver || r.HasUpdate || r.Device.Health == DeviceHealth.Disabled
            || r.Device.Bus == "PCI" || r.Device.Bus == "HDAUDIO";

        private bool MatchStore(DriverStorePackage p)
        {
            var q = Bar.Query;
            return q.Length == 0 || PageKit.Has(p.PublishedName, q) || PageKit.Has(p.OriginalName, q) || PageKit.Has(p.Provider, q)
                   || PageKit.Has(p.ClassName, q) || PageKit.Has(p.VersionDisplay, q) || PageKit.Has(p.Signer, q);
        }

        private void OnSearch(object s, TextChangedEventArgs e) => ApplyFilters();
        private void OnFilter(object s, RoutedEventArgs e) => ApplyFilters();

        private void OnFilterChanged(object s, SelectionChangedEventArgs e)
        {
            if (_ready)
            {
                ApplyFilters();
            }
        }

        private void ApplyFilters()
        {
            _allView.Refresh();
            _hwView.Refresh();
            _storeView.Refresh();
            UpdateCount();
        }

        private void UpdateCount()
        {
            var filtered = Bar.Query.Length > 0;
            if (ViewStore.IsChecked == true)
            {
                Bar.Count = Counted(_storeView.Count, _store.Count, filtered, "paquets");
            }
            else if (ViewHardware.IsChecked == true)
            {
                Bar.Count = _hwView.Count + " appareils";
            }
            else
            {
                Bar.Count = Counted(_allView.Count, _reports.Count, filtered || !(FilterBox.SelectedIndex == 0 && HideInbox.IsChecked != true), "pilotes");
            }
        }

        private static string Counted(int shown, int total, bool filtered, string unit) =>
            total == 0 ? "" : filtered ? shown + " sur " + total : shown + " " + unit;

        // ---------- Détail ----------

        private void OnRowSelected(object s, SelectionChangedEventArgs e)
        {
            if (s is DataGrid g && g.SelectedItem is DeviceReport r)
            {
                Select(r);
            }
        }

        private void OnDetails(object s, RoutedEventArgs e) => Select(Item(s));

        private void OnCloseDetail(object s, RoutedEventArgs e) => Select(null);

        private void Select(DeviceReport r)
        {
            Detail.DataContext = r;
            Detail.Visibility = r != null ? Visibility.Visible : Visibility.Collapsed;
            if (r != null)
            {
                return;
            }
            AllGrid.SelectedItem = null;
            HwGrid.SelectedItem = null;
        }

        private static DeviceReport Item(object sender) => (sender as FrameworkElement)?.DataContext as DeviceReport;

        // ---------- Téléchargement et installation ----------

        private void OnDownload(object s, RoutedEventArgs e)
        {
            var r = Item(s);
            if (r != null && r.CanDownload)
            {
                _ = Download(r, false);
            }
        }

        private void OnDownloadAll(object s, RoutedEventArgs e)
        {
            foreach (var r in _updates.Where(x => x.CanDownload).ToList())
            {
                _ = Download(r, false);
            }
        }

        private async void OnInstall(object s, RoutedEventArgs e)
        {
            var r = Item(s);
            if (r == null || !r.CanInstall)
            {
                return;
            }
            var text = "Installer " + r.AvailableVersionDisplay + " pour\u00A0: " + r.Name + "\u00A0?\n\n" +
                       (Elevation.IsAdmin ? "" : "Windows va demander votre autorisation. ") + "L'appareil peut se couper quelques secondes, et le paquet peut s'appliquer à d'autres appareils compatibles.\n\n" +
                       "En cas de problème : Gestionnaire de périphériques, Propriétés de l'appareil, onglet Pilote, Restaurer le pilote.";
            if (await Dlg.Confirm("Installer le pilote", text, "Installer", Risk.Danger))
            {
                await Download(r, true);
            }
        }

        private void OnCancelDownload(object s, RoutedEventArgs e)
        {
            var r = Item(s);
            if (r != null && _downloads.TryGetValue(r, out var c))
            {
                c.Cancel();
            }
        }

        private void OnOpenFolder(object s, RoutedEventArgs e)
        {
            var r = Item(s);
            if (r != null && r.HasDownloadFolder)
            {
                Open(r.DownloadFolder);
            }
        }

        /// <summary>Installer repasse toujours par ici : le SHA-256 du paquet est revérifié juste avant.</summary>
        private async Task Download(DeviceReport report, bool install)
        {
            if (_downloads.ContainsKey(report))
            {
                return;
            }

            var cancellation = new CancellationTokenSource();
            _downloads[report] = cancellation;
            report.ShowDownload(0, "En attente…");
            RefreshDownloadable();
            UpdateButtons();

            try
            {
                var progress = new Progress<DriverDownloadProgress>(p => report.ShowDownload(p.Percent, p.Message));
                var token = cancellation.Token;
                var result = await Task.Run(() => _downloader.DownloadAsync(report.CatalogUpdateId, report.DownloadFolderName, progress, token), token);

                if (!result.Extracted)
                {
                    report.EndDownload("Téléchargé, SHA-256 vérifié, mais l'extraction a échoué : installation impossible.", result.Folder);
                    Journal.Note("Paquet de pilote téléchargé sans extraction : " + report.Name, result.Folder, JournalLevel.Warning);
                }
                else if (!install)
                {
                    report.EndDownload("Téléchargé, SHA-256 vérifié. Prêt à installer.", result.Folder);
                    Journal.Note("Paquet de pilote téléchargé : " + report.Name, report.AvailableTitle + "\n" + result.Folder, JournalLevel.Success);
                }
                else
                {
                    await Install(report, result.Folder);
                }
            }
            catch (OperationCanceledException)
            {
                report.EndDownload("Téléchargement annulé.");
            }
            catch (Exception ex)
            {
                report.EndDownload(ex.Message);
                Journal.Note("Échec du téléchargement du pilote : " + report.Name, ex.Message, JournalLevel.Error);
            }
            finally
            {
                _downloads.Remove(report);
                cancellation.Dispose();
                RefreshDownloadable();
                UpdateButtons();
            }
        }

        private async Task Install(DeviceReport report, string folder)
        {
            report.ShowDownload(-1, Elevation.IsAdmin ? "Installation en cours…" : "Installation : acceptez la demande d'autorisation de Windows…", false);
            var j = Journal.Begin("Installation du pilote : " + report.Name);
            j.Append("Paquet : " + report.AvailableTitle);
            j.Append("Version installée : " + report.VersionDisplay + ", cible : " + report.AvailableVersionDisplay);
            j.Append("Dossier : " + folder);
            try
            {
                var installer = new DriverInstaller(pattern => DriverInstaller.RunPnpUtilAsync(pattern, j.Append));
                var outcome = await Task.Run(() => installer.InstallAsync(folder, report.Device.InstanceId, report.AvailableVersion));
                j.Append(outcome.Message);
                j.Level = outcome.IsDone ? JournalLevel.Success : outcome.Outcome == InstallOutcome.Failed ? JournalLevel.Error : JournalLevel.Warning;
                report.EndDownload(outcome.IsDone ? outcome.Message + " Relisez l'inventaire pour actualiser." : outcome.Message, folder, outcome.IsDone);
                Toast.Show(outcome.Message, outcome.IsDone ? ToastKind.Success : ToastKind.Warn);
            }
            catch (Exception ex)
            {
                j.Append(ex.Message);
                j.Level = JournalLevel.Error;
                report.EndDownload(ex.Message, folder);
                Toast.Show(ex.Message, ToastKind.Error);
            }
        }

        // ---------- Liens ----------

        private void OnOpenAvailable(object s, RoutedEventArgs e)
        {
            var r = Item(s);
            if (r == null)
            {
                return;
            }
            if (r.OpensWindowsUpdate)
            {
                Open(OptionalUpdates);
            }
            else if (r.LinkUrl.Length > 0)
            {
                Open(r.LinkUrl);
            }
        }

        private void OnOpenVendor(object s, RoutedEventArgs e)
        {
            var r = Item(s);
            if (r != null && r.HasVendorLink)
            {
                Open(r.VendorLinkUrl);
            }
        }

        private void OnSearchCode(object s, RoutedEventArgs e)
        {
            var r = Item(s);
            if (r != null && r.HasProblemCode)
            {
                Open("https://www.bing.com/search?q=" + Uri.EscapeDataString("code " + r.Device.ProblemCode + " gestionnaire de périphériques " + r.Name));
            }
        }

        private void OnWindowsUpdate(object s, RoutedEventArgs e) => Open(OptionalUpdates);
        private void OnDevMgr(object s, RoutedEventArgs e) => Open(Sh.System32("mmc.exe"), "\"" + Sh.System32("devmgmt.msc") + "\"");

        private void OnBoardSupport(object s, RoutedEventArgs e)
        {
            if (_boardUrl != null)
            {
                Open(_boardUrl);
            }
        }

        private static void Open(string file, string args = null)
        {
            try
            {
                Process.Start(new ProcessStartInfo(file, args ?? "") { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                Toast.Show("Impossible d'ouvrir : " + ex.Message, ToastKind.Error);
            }
        }

        /// <summary>Ne touche la liste que si elle change, pour ne pas la faire remonter pendant la lecture.</summary>
        private static void SyncList<T>(ObservableCollection<T> target, IEnumerable<T> items)
        {
            var wanted = items.ToList();
            if (!target.SequenceEqual(wanted))
            {
                Replace(target, wanted);
            }
        }

        private static void Replace<T>(ObservableCollection<T> target, IEnumerable<T> items)
        {
            var list = items.ToList();
            target.Clear();
            foreach (var x in list)
            {
                target.Add(x);
            }
        }
    }
}

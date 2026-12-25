using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using Vigie.Core;
using Vigie.Core.Virt;

namespace Vigie.Views.Pages
{
    public partial class HangarPanel : UserControl
    {
        private readonly Stopwatch _clock = new Stopwatch();
        private List<WslImage> _images;
        private List<HangarItem> _items = new List<HangarItem>();
        private bool _online, _loading, _busy;
        private JournalEntry _entry;

        public event Action<string> Summary;
        public event Action<string> OpenWsl;
        public event Action<Guid> OpenVm;
        public event Action<OsEntry> CreateVm;

        private string _part = "";
        private string _query = "";

        /// <summary>
        /// Partie affichée : « Flotte » (systèmes installés seuls, avec les compteurs), « Catalogue » (systèmes à installer seuls,
        /// fusionnés au catalogue des applications) ; vide, les deux côte à côte.
        /// </summary>
        public string Part
        {
            get => _part;
            set
            {
                _part = value ?? "";
                var fleet = _part != "Catalogue";
                var catalog = _part != "Flotte";
                FleetPart.Visibility = fleet ? Visibility.Visible : Visibility.Collapsed;
                CatalogPart.Visibility = catalog ? Visibility.Visible : Visibility.Collapsed;
                Tiles.Visibility = fleet ? Visibility.Visible : Visibility.Collapsed;
                FleetCol.Width = fleet ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
                GapCol.Width = fleet && catalog ? new GridLength(12) : new GridLength(0);
                CatalogCol.Width = catalog ? new GridLength(1.25, GridUnitType.Star) : new GridLength(0);
            }
        }

        /// <summary>Recherche commune avec le catalogue des applications : filtre les systèmes par nom et description.</summary>
        public void Filter(string query)
        {
            _query = (query ?? "").Trim().ToLowerInvariant();
            OnFilter(null, null);
        }

        public HangarPanel()
        {
            InitializeComponent();
        }

        private FleetItem PickedFleet => Fleet.SelectedItem as FleetItem;
        private HangarItem PickedItem => Items.SelectedItem as HangarItem;
        private RestorePoint PickedPoint => PointList.SelectedItem as RestorePoint;

        public async Task Refresh()
        {
            if (_loading || _busy)
            {
                return;
            }
            _loading = true;
            try
            {
                // La flotte seule n'a pas besoin du catalogue : seul le compte du Hangar l'intéresse.
                var catalog = _part == "Flotte" ? ShowStock() : _images == null ? ReadCatalog() : Task.CompletedTask;
                var keep = PickedFleet?.Key;
                // L'anneau ne sert qu'à la première lecture : ensuite la liste reste affichée pendant qu'elle se met à jour.
                FleetLoad.Show(Fleet.ItemsSource == null);
                var fleet = await Hangar.Fleet();
                FleetLoad.Show(false);
                Fleet.ItemsSource = fleet;
                Fleet.SelectedItem = fleet.FirstOrDefault(f => f.Key == keep) ?? fleet.FirstOrDefault();

                var wsl = fleet.Count(f => f.Wsl != null);
                var vm = fleet.Count - wsl;
                CountText.Text = wsl + " WSL · " + vm + " VM";
                RunningText.Text = fleet.Count(f => f.Running).ToString();
                DiskText.Text = Fmt.Size(fleet.Sum(f => f.DiskBytes));
                FleetHint.Text = "Tous vos systèmes, WSL et VM, sur une seule liste.";
                Summary?.Invoke(fleet.Count + (fleet.Count > 1 ? " systèmes, " : " système, ") + fleet.Count(f => f.Running) + " en marche");

                // Catalogue déjà lu : seul l'état « gardé » de ses entrées a pu changer.
                if (catalog.IsCompleted && _part != "Flotte")
                {
                    ShowCatalog();
                }
                await catalog;
            }
            finally
            {
                _loading = false;
            }
        }

        /// <summary>Affiche la dernière copie gardée, sans aucun accès au réseau.</summary>
        private async Task ReadCatalog()
        {
            _images = await Hangar.CachedImages();
            ShowCatalog();
        }

        /// <summary>Seul endroit qui lit le catalogue sur Internet, sur un clic.</summary>
        private async void OnRefreshCatalog(object sender, RoutedEventArgs e)
        {
            RefreshCatalogBtn.IsEnabled = false;
            CatalogLoad.Show(_images == null || _images.Count == 0);
            CatalogHint.Text = "Lecture des catalogues officiels…";
            try
            {
                (_images, _online) = await Hangar.Images();
                if (!_online)
                {
                    Toast.Show("Catalogue injoignable. Vérifiez la connexion Internet.", ToastKind.Warn);
                }
            }
            finally
            {
                CatalogLoad.Show(false);
                RefreshCatalogBtn.IsEnabled = true;
            }
            ShowCatalog();
        }

        private void ShowCatalog()
        {
            if (_images == null)
            {
                return;
            }
            var keep = PickedItem?.Title;
            _items = Hangar.Items(_images ?? new List<WslImage>());
            OnFilter(null, null);
            Items.SelectedItem = (Items.ItemsSource as List<HangarItem>)?.FirstOrDefault(i => i.Title == keep) ?? Items.Items.Cast<object>().FirstOrDefault();

            var wsl = _items.Count(i => i.Wsl != null);
            CatalogHint.Text = _images.Count == 0 ? "« Actualiser » lit sur Internet la liste des distributions WSL. Vigie ne le fait jamais de lui-même."
                : (_online ? "" : "Dernière copie du catalogue. ") + _items.Count + " systèmes, " + wsl + " en WSL, tous contrôlés par empreinte SHA-256.";
            _ = ShowStock();
        }

        /// <summary>Le contenu du Hangar se compte hors de l'interface : un dossier d'ISO sur un disque lent ne doit pas la figer.</summary>
        private async Task ShowStock()
        {
            (int Files, long Bytes) stock;
            try
            {
                stock = await Task.Run(Hangar.Stock);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                stock = (0, 0);
            }
            StockText.Text = stock.Files == 0 ? "Vide" : Fmt.Size(stock.Bytes);
            PlaceText.Text = "Hangar : " + Hangar.Folder + (stock.Files > 0 ? " · " + stock.Files + (stock.Files > 1 ? " fichiers" : " fichier") : "");
        }

        private void OnFilter(object s, RoutedEventArgs e)
        {
            if (Items == null)
            {
                return; // les boutons se cochent pendant InitializeComponent
            }
            Items.ItemsSource = _items.Where(i => (ShowWsl.IsChecked == true ? i.Wsl != null : ShowVm.IsChecked == true ? i.Vm != null : ShowKept.IsChecked != true || i.Stored)
                && (_query.Length == 0 || (i.Title + " " + i.Hint + " " + i.Forms).ToLowerInvariant().Contains(_query))).ToList();
        }

        private void OnItemPicked(object s, SelectionChangedEventArgs e)
        {
            var item = PickedItem;
            ItemActions.IsEnabled = item != null && !_busy;
            if (item == null)
            {
                return;
            }
            InstallBtn.Visibility = KeepWslBtn.Visibility = item.Wsl != null ? Visibility.Visible : Visibility.Collapsed;
            VmBtn.Visibility = item.Vm != null ? Visibility.Visible : Visibility.Collapsed;
            KeepIsoBtn.Visibility = item.Vm != null && !item.Vm.LocalIso ? Visibility.Visible : Visibility.Collapsed;
            KeepWslBtn.IsEnabled = !item.WslStored;
            KeepIsoBtn.IsEnabled = item.IsoPath == null;
            KeepIsoText.Text = item.Vm?.Cloud == true ? "Garder l'image" : "Garder l'ISO";
            ForgetBtn.Visibility = item.Stored ? Visibility.Visible : Visibility.Collapsed;
        }

        private void OnFleetPicked(object s, SelectionChangedEventArgs e)
        {
            var f = PickedFleet;
            FleetActions.IsEnabled = f != null && !_busy;
            if (f == null)
            {
                PointPane.Visibility = Visibility.Collapsed;
                return;
            }
            var editable = f.Wsl != null && !f.Wsl.Managed;
            CloneBtn.IsEnabled = PointBtn.IsEnabled = MoveBtn.IsEnabled = editable;
            OpenBtn.IsEnabled = f.Wsl != null ? Wsl.TerminalAvailable : !f.Vm.Off && !f.Vm.Saved;
            PowerBtn.Content = f.Vm != null && !f.Running ? "Démarrer" : "Arrêter";
            PowerBtn.IsEnabled = f.Vm != null ? f.Vm.Stable : f.Running;
            ShowPoints();
        }

        private void ShowPoints()
        {
            var f = PickedFleet;
            var points = f?.Wsl != null && !f.Wsl.Managed ? Hangar.Points(f.Wsl.Name) : new List<RestorePoint>();
            PointList.ItemsSource = points;
            PointPane.Visibility = points.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            OnPointPicked(null, null);
        }

        private void OnPointPicked(object s, SelectionChangedEventArgs e) => RestoreBtn.IsEnabled = DropPointBtn.IsEnabled = PickedPoint != null;

        // ---------- Flotte ----------

        private void OnFleetOpen(object s, RoutedEventArgs e)
        {
            var f = PickedFleet;
            if (f?.Wsl != null && Wsl.TerminalAvailable)
            {
                OpenWsl?.Invoke(f.Wsl.Name);
            }
            else if (f?.Vm != null && !f.Vm.Off && !f.Vm.Saved)
            {
                OpenVm?.Invoke(f.Vm.Id);
            }
        }

        private async void OnPower(object s, RoutedEventArgs e)
        {
            var f = PickedFleet;
            if (f == null)
            {
                return;
            }
            if (f.Wsl != null)
            {
                await Wsl.Stop(f.Wsl.Name);
            }
            else if (f.Running)
            {
                await HyperV.Shutdown(f.Vm);
            }
            else
            {
                await HyperV.Start(f.Vm);
            }
            await Refresh();
        }

        private async void OnClone(object s, RoutedEventArgs e)
        {
            var d = PickedFleet?.Wsl;
            if (d == null || !AllowWrites())
            {
                return;
            }
            var target = await AskTarget("Cloner " + d.Name, UniqueName(d.Name + "-copie"));
            if (target == null)
            {
                return;
            }
            await Long("Clone de " + d.Name + "…", async () =>
            {
                if (!await Hangar.Clone(d.Name, target.Value.Name, target.Value.Folder))
                {
                    return;
                }
                Toast.Show(target.Value.Name + " est prête, indépendante de " + d.Name + ".", ToastKind.Success);
            });
        }

        private async void OnPoint(object s, RoutedEventArgs e)
        {
            var d = PickedFleet?.Wsl;
            if (d == null || !AllowWrites())
            {
                return;
            }
            await Long("Point de restauration de " + d.Name + "…", async () =>
            {
                if (await Hangar.CreatePoint(d.Name) != null)
                {
                    Toast.Show("Point de restauration créé.", ToastKind.Success);
                }
            });
        }

        private async void OnRestore(object s, RoutedEventArgs e)
        {
            var d = PickedFleet?.Wsl;
            var p = PickedPoint;
            if (d == null || p == null || !AllowWrites())
            {
                return;
            }
            if (!await Dlg.Confirm("Revenir à ce point", d.Name + " reviendra à son état du " + p.When.ToString("dd/MM/yyyy à HH:mm") + ". Ses terminaux seront fermés.\n\nVigie prend d'abord un point de sécurité de l'état actuel : si le retour échoue ou déçoit, vous pourrez y revenir.", "Revenir à ce point", Risk.Danger))
            {
                return;
            }
            await Long("Retour de " + d.Name + " à ce point…", async () =>
            {
                if (await Hangar.Restore(d, p))
                {
                    Toast.Show(d.Name + " est revenue à ce point.", ToastKind.Success);
                }
            });
        }

        private async void OnDropPoint(object s, RoutedEventArgs e)
        {
            var p = PickedPoint;
            if (p == null || !await Dlg.Confirm("Supprimer ce point", "Il ne sera plus possible de revenir à l'état du " + p.When.ToString("dd/MM/yyyy à HH:mm") + ".", "Supprimer", Risk.Danger))
            {
                return;
            }
            await Files(() => File.Delete(p.Path));
            ShowPoints();
            ShowCatalog();
        }

        private async void OnMove(object s, RoutedEventArgs e)
        {
            var d = PickedFleet?.Wsl;
            if (d == null || !AllowWrites())
            {
                return;
            }
            var folder = await Dlg.Prompt("Déplacer " + d.Name, "Nouvel emplacement, chemin complet", Hangar.DefaultWslFolder(d.Name));
            if (string.IsNullOrWhiteSpace(folder))
            {
                return;
            }
            if (Directory.Exists(folder.Trim()) && Directory.EnumerateFileSystemEntries(folder.Trim()).Any())
            {
                Toast.Show("Ce dossier n'est pas vide : choisissez-en un autre.", ToastKind.Error);
                return;
            }
            await Long("Déplacement de " + d.Name + "…", async () =>
            {
                if (await Hangar.Move(d, folder.Trim()))
                {
                    Toast.Show(d.Name + " a été déplacée.", ToastKind.Success);
                }
            });
        }

        // ---------- Catalogue ----------

        private async void OnInstall(object s, RoutedEventArgs e)
        {
            var image = PickedItem?.Wsl;
            if (image == null || !AllowWrites())
            {
                return;
            }
            var target = await AskTarget("Installer " + image.Title, UniqueName(image.Name));
            if (target == null)
            {
                return;
            }
            await Download("Installation de " + target.Value.Name, async (entry, progress) =>
            {
                var file = await Hangar.GetImage(image, entry.Append, entry.Cancel.Token, progress);
                entry.Cancel.Token.ThrowIfCancellationRequested();
                Phase("Installation de " + target.Value.Name + "…");
                var ok = image.Tar ? await Wsl.Import(target.Value.Name, target.Value.Folder, file) : await Wsl.InstallFile(target.Value.Name, target.Value.Folder, file);
                if (!ok)
                {
                    throw new IsoRefused("L'installation a échoué, voir la Boîte noire.");
                }
                Toast.Show(target.Value.Name + " est installée.", ToastKind.Success);
                // Le premier lancement peut demander de créer le compte Linux : il doit se faire dans un vrai terminal.
                OpenWsl?.Invoke(target.Value.Name);
            });
        }

        private async void OnKeepWsl(object s, RoutedEventArgs e)
        {
            var image = PickedItem?.Wsl;
            if (image == null || !AllowWrites())
            {
                return;
            }
            await Download("Image de " + image.Title, async (entry, progress) =>
            {
                await Hangar.GetImage(image, entry.Append, entry.Cancel.Token, progress);
                Toast.Show(image.Title + " est gardée dans le Hangar.", ToastKind.Success);
            });
        }

        private async void OnKeepIso(object s, RoutedEventArgs e)
        {
            var os = PickedItem?.Vm;
            if (os == null || !AllowWrites())
            {
                return;
            }
            await Download((os.Cloud ? "Image de " : "ISO de ") + os.Title, async (entry, progress) =>
            {
                await Hangar.GetIso(os, null, entry.Append, entry.Cancel.Token, progress);
                Toast.Show(os.Title + " est gardé dans le Hangar.", ToastKind.Success);
            });
        }

        private void OnCreateVm(object s, RoutedEventArgs e)
        {
            var os = PickedItem?.Vm;
            if (os != null)
            {
                CreateVm?.Invoke(os);
            }
        }

        private async void OnForget(object s, RoutedEventArgs e)
        {
            var item = PickedItem;
            if (item == null || !await Dlg.Confirm("Retirer du Hangar", "L'image de " + item.Title + " sera supprimée de ce dossier. Les systèmes déjà installés ne sont pas touchés.", "Retirer", Risk.Caution))
            {
                return;
            }
            await Files(() => Hangar.Forget(item));
            ShowCatalog();
        }

        private async void OnFolder(object s, RoutedEventArgs e)
        {
            using var d = new System.Windows.Forms.FolderBrowserDialog { SelectedPath = Hangar.Folder, Description = "Dossier du Hangar. Une clé USB convient : Vigie y retrouvera vos images sur un autre poste." };
            if (d.ShowDialog() != System.Windows.Forms.DialogResult.OK)
            {
                return;
            }
            var bad = Hangar.CheckFolder(d.SelectedPath.TrimEnd('\\'));
            if (bad != null)
            {
                Toast.Show(bad, ToastKind.Error);
                return;
            }
            Settings.Current.HangarFolder = d.SelectedPath.TrimEnd('\\');
            Settings.Save();
            await Refresh();
        }

        // ---------- Outils ----------

        private static bool AllowWrites()
        {
            if (Wsl.WritesAllowed)
            {
                return true;
            }
            Toast.Show("Mode Fantôme actif : Vigie n'écrit rien sur le disque, cette action est désactivée.", ToastKind.Warn);
            return false;
        }

        private string UniqueName(string name)
        {
            var taken = ((Fleet.ItemsSource as List<FleetItem>) ?? new List<FleetItem>()).Select(f => f.Name).ToList();
            var candidate = name;
            for (var i = 2; taken.Contains(candidate, StringComparer.OrdinalIgnoreCase); i++)
            {
                candidate = name + "-" + i;
            }
            return candidate;
        }

        private async Task<(string Name, string Folder)?> AskTarget(string title, string proposed)
        {
            var name = await Dlg.Prompt(title, "Nom de la nouvelle distribution", proposed);
            if (name == null)
            {
                return null;
            }
            name = name.Trim();
            if (!Wsl.IsValidName(name))
            {
                Toast.Show("Nom refusé : lettres, chiffres, point, tiret et souligné uniquement.", ToastKind.Error);
                return null;
            }
            if (((Fleet.ItemsSource as List<FleetItem>) ?? new List<FleetItem>()).Any(f => string.Equals(f.Name, name, StringComparison.OrdinalIgnoreCase)))
            {
                Toast.Show("Ce nom est déjà pris.", ToastKind.Error);
                return null;
            }
            var folder = await Dlg.Prompt(title, "Dossier d'installation, chemin complet", Hangar.DefaultWslFolder(name));
            if (string.IsNullOrWhiteSpace(folder))
            {
                return null;
            }
            folder = folder.Trim();
            if (Directory.Exists(folder) && Directory.EnumerateFileSystemEntries(folder).Any())
            {
                Toast.Show("Ce dossier n'est pas vide : choisissez-en un autre.", ToastKind.Error);
                return null;
            }
            return (name, folder);
        }

        private void SetBusy(bool on, string text = null)
        {
            _busy = on;
            Work.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
            Place.Visibility = on ? Visibility.Collapsed : Visibility.Visible;
            FleetActions.IsEnabled = !on && PickedFleet != null;
            ItemActions.IsEnabled = !on && PickedItem != null;
            WorkText.Text = text ?? "";
            WorkBar.Value = 0;
            WorkBar.IsIndeterminate = false;
            CancelBtn.IsEnabled = true;
        }

        private void Phase(string text)
        {
            _clock.Stop();
            WorkText.Text = text;
            WorkBar.Value = 1;
            CancelBtn.IsEnabled = false;
        }

        /// <summary>Opération WSL : sa sortie et son bouton d'arrêt sont dans la Boîte noire, ouverte par Wsl.</summary>
        private async Task Long(string text, Func<Task> action)
        {
            SetBusy(true, text);
            CancelBtn.Visibility = Visibility.Collapsed;
            WorkBar.IsIndeterminate = true;
            try
            {
                await action();
            }
            catch (Exception ex) when (ex is ArgumentException || ex is IOException || ex is UnauthorizedAccessException)
            {
                Toast.Show(ex.Message, ToastKind.Error);
            }
            finally
            {
                CancelBtn.Visibility = Visibility.Visible;
                SetBusy(false);
            }
            await Refresh();
        }

        private async Task Download(string title, Func<JournalEntry, IProgress<(long Got, long Total)>, Task> action)
        {
            // La progression s'affiche ici : le tiroir de la Boîte noire masquerait le catalogue.
            var entry = _entry = Journal.Begin(title, true, false);
            SetBusy(true, title + "…");
            _clock.Restart();
            try
            {
                await action(entry, new Progress<(long Got, long Total)>(ShowDownload));
                entry.Level = JournalLevel.Success;
            }
            catch (OperationCanceledException)
            {
                entry.Append("Interrompu.");
                entry.Level = JournalLevel.Warning;
            }
            catch (Exception ex) when (ex is IsoRefused || ex is ArgumentException || ex is IOException || ex is UnauthorizedAccessException)
            {
                entry.Append(ex.Message);
                entry.Level = JournalLevel.Error;
                Toast.Show(ex.Message, ToastKind.Error);
            }
            finally
            {
                _clock.Stop();
                SetBusy(false);
            }
            await Refresh();
        }

        private void ShowDownload((long Got, long Total) p)
        {
            if (!_clock.IsRunning)
            {
                return; // un rapport peut arriver après la fin du téléchargement
            }
            var rate = p.Got / Math.Max(_clock.Elapsed.TotalSeconds, 0.1);
            if (p.Total <= 0)
            {
                WorkText.Text = "Téléchargement : " + Fmt.Size(p.Got) + ", " + Fmt.Rate(rate);
                return;
            }
            var rest = (p.Total - p.Got) / Math.Max(rate, 1);
            WorkBar.Value = (double)p.Got / p.Total;
            WorkText.Text = "Téléchargement : " + Fmt.Size(p.Got) + " sur " + Fmt.Size(p.Total) + ", " + Fmt.Rate(rate) + ", reste "
                + (rest < 60 ? "moins d'une minute" : Fmt.Span(TimeSpan.FromSeconds(rest)));
        }

        private void OnCancel(object s, RoutedEventArgs e)
        {
            CancelBtn.IsEnabled = false;
            WorkText.Text = "Annulation…";
            _entry?.Cancel.Cancel();
        }

        private static async Task Files(Action action)
        {
            try
            {
                await Task.Run(action);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                Toast.Show(ex.Message, ToastKind.Error);
            }
        }
    }
}

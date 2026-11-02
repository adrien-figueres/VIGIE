using System;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Microsoft.Win32;
using Vigie.Core;
using Vigie.Core.Licensing;
using Vigie.Core.Term;
using Vigie.Core.Virt;
using Vigie.Visual;

namespace Vigie.Views.Pages
{
    /// <summary>Un onglet de terminal. Survit au changement de page : un shell ouvert ne doit pas mourir parce qu'on consulte un autre module.</summary>
    public sealed class TermTab : INotifyPropertyChanged
    {
        public TermSession Session;
        public TerminalView View;
        public string Name;
        private bool _ended;

        public string Caption => _ended ? Name + " (terminé)" : Name;
        public bool Alive => !_ended;

        public void MarkEnded()
        {
            _ended = true;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Caption)));
        }

        public event PropertyChangedEventHandler PropertyChanged;
    }

    public partial class VirtPage : UserControl, IPage
    {
        private readonly ObservableCollection<TermTab> _tabs = new ObservableCollection<TermTab>();
        private bool _loading;
        private string _hubSummary, _wslSummary, _vmSummary, _netSummary, _boxSummary, _projSummary, _resSummary;

        public VirtPage()
        {
            InitializeComponent();
            Tabs.ItemsSource = _tabs;
            Hub.Summary += text =>
            {
                _hubSummary = text;
                if (HubTab) Sub.Text = text;
            };
            Hub.OpenWsl += name =>
            {
                Sections.SelectedIndex = WslIndex;
                _ = Refresh();
                OpenTerminal(name);
            };
            Hub.OpenVm += id =>
            {
                Vms.ShowNext(id);
                Sections.SelectedIndex = VmIndex;
            };
            Hub.CreateVm += os =>
            {
                Sections.SelectedIndex = VmIndex;
                _ = Vms.ShowWizard(os);
            };
            Vms.Summary += text =>
            {
                _vmSummary = text;
                if (VmTab) Sub.Text = text;
            };
            Nets.Summary += text =>
            {
                _netSummary = text;
                if (NetTab) Sub.Text = text;
            };
            Boxes.Summary += text =>
            {
                _boxSummary = text;
                if (BoxTab) Sub.Text = text;
            };
            Projects.Summary += text =>
            {
                _projSummary = text;
                if (ProjTab) Sub.Text = text;
            };
            Res.Summary += text =>
            {
                _resSummary = text;
                if (ResTab) Sub.Text = text;
            };
            InstallBtn.IsEnabled = ImportBtn.IsEnabled = Wsl.Available;
            UpdateTermPane();
        }

        private bool _opened;

        public void OnEnter()
        {
            // Banc d'essai : --tab= ouvre directement un onglet, comme pour le Pare-feu.
            if (!_opened)
            {
                _opened = true;
                var tab = Environment.GetCommandLineArgs().FirstOrDefault(x => x.StartsWith("--tab="))?.Substring(6);
                var index = Array.IndexOf(new[] { "hangar", "wsl", "vm", "reseau", "conteneurs", "projets", "ressources" }, tab);
                if (index > 0 && index < Sections.Items.Count) Sections.SelectedIndex = index;
            }
            _ = Refresh();
            if (HubTab) _ = Hub.Refresh();
            if (VmTab) Vms.Resume();
            else _ = Vms.Refresh();
            if (NetTab) Nets.Resume();
            if (BoxTab) Boxes.Resume();
            if (ProjTab) Projects.Resume();
            if (ResTab) Res.Resume();
        }

        public void OnLeave()
        {
            Vms.Suspend();
            Nets.Suspend();
            Boxes.Suspend();
            Res.Suspend();
        }

        private const int WslIndex = 1, VmIndex = 2, NetIndex = 3, BoxIndex = 4, ProjIndex = 5, ResIndex = 6;

        private bool HubTab => Sections.SelectedIndex == 0;
        private bool WslTab => Sections.SelectedIndex == WslIndex;
        private bool VmTab => Sections.SelectedIndex == VmIndex;
        private bool NetTab => Sections.SelectedIndex == NetIndex;
        private bool BoxTab => Sections.SelectedIndex == BoxIndex;
        private bool ProjTab => Sections.SelectedIndex == ProjIndex;
        private bool ResTab => Sections.SelectedIndex == ResIndex;

        private void OnSection(object s, SelectionChangedEventArgs e)
        {
            // Les listes internes font remonter leur propre SelectionChanged jusqu'ici.
            if (e.OriginalSource != Sections) return;
            if ((VmTab || NetTab) && !Entitlements.Allows(Feature.HyperV))
            {
                Sections.SelectedIndex = 0;
                _ = Gate.Pass(Feature.HyperV);
                return;
            }
            WslTools.Visibility = WslTab ? Visibility.Visible : Visibility.Collapsed;
            Sub.Text = HubTab ? _hubSummary : VmTab ? _vmSummary : NetTab ? _netSummary : BoxTab ? _boxSummary : ProjTab ? _projSummary : ResTab ? _resSummary : _wslSummary;
            if (HubTab) _ = Hub.Refresh();
            if (VmTab) Vms.Resume();
            else Vms.Suspend();
            if (NetTab) Nets.Resume();
            else Nets.Suspend();
            if (BoxTab) Boxes.Resume();
            else Boxes.Suspend();
            if (ProjTab) Projects.Resume();
            if (ResTab) Res.Resume();
            else Res.Suspend();
        }

        private WslDistro Picked => Distros.SelectedItem as WslDistro;

        // ---------- Distributions ----------

        private async Task Refresh()
        {
            if (_loading) return;
            _loading = true;
            var keep = Picked?.Name;
            if (!Wsl.Available)
            {
                if (WslTab) Sub.Text = "WSL n'est pas présent sur ce poste.";
                ListEmpty.Text = "Le Sous-système Windows pour Linux n'est pas installé.";
                _loading = false;
                return;
            }

            var list = await Wsl.List();
            Distros.ItemsSource = list;
            Distros.SelectedItem = list.FirstOrDefault(d => d.Name == keep) ?? list.FirstOrDefault();
            _wslSummary = list.Count + (list.Count > 1 ? " distributions" : " distribution") + ", " + list.Count(d => d.Running) + " en marche";
            if (WslTab) Sub.Text = _wslSummary;
            ListEmpty.Text = list.Count == 0 ? "Aucune distribution installée.\nInstallez-en une pour commencer." : "";
            ListEmpty.Visibility = list.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            _loading = false;
        }

        private void OnRefresh(object s, RoutedEventArgs e) => _ = Refresh();

        private void OnDistroPicked(object s, SelectionChangedEventArgs e)
        {
            var d = Picked;
            Actions.IsEnabled = d != null;
            if (d == null) return;
            OpenBtn.IsEnabled = Wsl.TerminalAvailable;
            OpenBtn.ToolTip = Wsl.TerminalAvailable ? null : "Terminal intégré indisponible : Windows 10 1809 ou plus récent requis.";
            StopBtn.IsEnabled = d.Running;
            DefaultBtn.IsEnabled = !d.IsDefault && !d.Managed;
            PkgBtn.IsEnabled = !d.Managed;
            ExportBtn.IsEnabled = !d.Managed;
            RemoveBtn.IsEnabled = !d.Managed;
        }

        private async void OnStop(object s, RoutedEventArgs e)
        {
            var d = Picked;
            if (d == null) return;
            if (_tabs.Any(t => t.Alive && t.Name == d.Name)
                && !await Dlg.Confirm("Arrêter " + d.Name, "Des terminaux sont ouverts sur cette distribution. Ils seront fermés et ce qu'ils exécutent sera interrompu.", "Arrêter", Risk.Caution))
                return;
            await Wsl.Stop(d.Name);
            await Refresh();
        }

        private async void OnStopAll(object s, RoutedEventArgs e)
        {
            if (!await Dlg.Confirm("Tout arrêter", "Arrêter WSL et toutes ses distributions, y compris celles utilisées par d'autres applications comme Docker Desktop ?", "Tout arrêter", Risk.Caution))
                return;
            await Wsl.StopAll();
            await Refresh();
        }

        private async void OnDefault(object s, RoutedEventArgs e)
        {
            if (Picked == null) return;
            await Wsl.SetDefault(Picked.Name);
            await Refresh();
        }

        private async void OnExport(object s, RoutedEventArgs e)
        {
            var d = Picked;
            if (d == null || !AllowWrites()) return;
            var dlg = new SaveFileDialog { Title = "Exporter " + d.Name, FileName = d.Name + ".tar", Filter = "Archive tar|*.tar" };
            if (dlg.ShowDialog() != true) return;
            await Guarded(async () =>
            {
                if (await Wsl.Export(d.Name, dlg.FileName)) Toast.Show("Export terminé.", ToastKind.Success);
            });
        }

        private async void OnImport(object s, RoutedEventArgs e)
        {
            if (!AllowWrites()) return;
            var dlg = new OpenFileDialog { Title = "Importer une distribution", Filter = "Archive de distribution|*.tar;*.tar.gz;*.tgz|Tous les fichiers|*.*" };
            if (dlg.ShowDialog() != true) return;
            var name = await Dlg.Prompt("Importer", "Nom de la nouvelle distribution");
            if (name == null) return;
            if (!Wsl.IsValidName(name.Trim())) { Toast.Show("Nom refusé : lettres, chiffres, point, tiret et souligné uniquement.", ToastKind.Error); return; }
            var folder = await Dlg.Prompt("Importer", "Dossier d'installation, chemin complet", @"D:\WSL\" + name.Trim());
            if (folder == null) return;
            await Guarded(async () =>
            {
                if (await Wsl.Import(name.Trim(), folder.Trim(), dlg.FileName)) Toast.Show(name.Trim() + " importée.", ToastKind.Success);
                await Refresh();
            });
        }

        private async void OnRemove(object s, RoutedEventArgs e)
        {
            var d = Picked;
            if (d == null || d.Managed) return;
            var typed = await Dlg.Prompt("Supprimer " + d.Name,
                "Tous les fichiers de cette distribution seront détruits définitivement, sans corbeille. Saisissez son nom pour confirmer.");
            if (typed == null) return;
            if (typed.Trim() != d.Name) { Toast.Show("Nom différent : rien n'a été supprimé.", ToastKind.Warn); return; }
            await Guarded(async () =>
            {
                if (await Wsl.Remove(d.Name)) Toast.Show(d.Name + " supprimée.", ToastKind.Success);
                await Refresh();
            });
        }

        private static bool AllowWrites()
        {
            if (Wsl.WritesAllowed) return true;
            Toast.Show("Mode Fantôme actif : Vigie n'écrit rien sur le disque, cette action est désactivée.", ToastKind.Warn);
            return false;
        }

        /// <summary>Un nom ou un chemin refusé doit se lire comme un message, pas comme une erreur interne.</summary>
        private static async Task Guarded(Func<Task> action)
        {
            try { await action(); }
            catch (ArgumentException ex) { Toast.Show(ex.Message, ToastKind.Error); }
        }

        // ---------- Catalogue ----------

        private async void OnShowCatalog(object s, RoutedEventArgs e)
        {
            if (!AllowWrites()) return;
            Packages.Visibility = Visibility.Collapsed;
            Catalog.Visibility = Visibility.Visible;
            TermPane.Visibility = TermEmpty.Visibility = Visibility.Collapsed;
            CatalogSub.Text = "Lecture du catalogue Microsoft…";
            OnlineList.ItemsSource = null;
            var installed = (Distros.ItemsSource as System.Collections.Generic.IEnumerable<WslDistro>)?.Select(d => d.Name).ToList() ?? new System.Collections.Generic.List<string>();
            var online = (await Wsl.Online()).Where(o => !installed.Contains(o.Name)).ToList();
            OnlineList.ItemsSource = online;
            CatalogSub.Text = online.Count == 0
                ? "Catalogue injoignable. Vérifiez la connexion Internet."
                : online.Count + " distributions proposées par Microsoft. L'image est téléchargée puis installée par WSL.";
        }

        private void OnHideCatalog(object s, RoutedEventArgs e)
        {
            Catalog.Visibility = Visibility.Collapsed;
            UpdateTermPane();
        }

        private void OnOnlinePicked(object s, SelectionChangedEventArgs e) => ConfirmInstall.IsEnabled = OnlineList.SelectedItem != null;

        private async void OnInstall(object s, RoutedEventArgs e)
        {
            if (!(OnlineList.SelectedItem is WslOnline o)) return;
            var folder = InstallFolder.Text.Trim();
            await Guarded(async () =>
            {
                ConfirmInstall.IsEnabled = false;
                var ok = await Wsl.Install(o.Name, folder);
                ConfirmInstall.IsEnabled = OnlineList.SelectedItem != null;
                await Refresh();
                if (!ok) return;
                OnHideCatalog(null, null);
                // Le premier lancement demande de créer le compte Linux : il doit se faire dans un vrai terminal.
                Toast.Show(o.Title + " installée. Créez votre compte dans le terminal.", ToastKind.Success);
                OpenTerminal(o.Name);
            });
        }

        // ---------- Paquets ----------

        private async void OnPackages(object s, RoutedEventArgs e)
        {
            var d = Picked;
            if (d == null || d.Managed) return;
            Catalog.Visibility = TermPane.Visibility = TermEmpty.Visibility = Visibility.Collapsed;
            Packages.Visibility = Visibility.Visible;
            await Packages.Open(new WslTarget(d.Name));
            _ = Refresh(); // la lecture a pu démarrer la distribution
        }

        private void OnPackagesClosed()
        {
            Packages.Visibility = Visibility.Collapsed;
            UpdateTermPane();
        }

        // ---------- Terminaux ----------

        private void OnOpen(object s, RoutedEventArgs e)
        {
            if (Picked != null) OpenTerminal(Picked.Name);
        }

        private void OnDistroOpen(object s, MouseButtonEventArgs e)
        {
            if (Picked != null && Wsl.TerminalAvailable) OpenTerminal(Picked.Name);
        }

        internal void OpenTerminal(string name)
        {
            if (!Wsl.TerminalAvailable) { Toast.Show("Terminal intégré indisponible sur ce système.", ToastKind.Warn); return; }
            TermSession session;
            try { session = Wsl.OpenTerminal(name, 100, 30); }
            catch (Exception ex) when (ex is Win32Exception || ex is ArgumentException)
            {
                Journal.Note("Terminal " + name + " impossible", ex.ToString(), JournalLevel.Error);
                Toast.Show("Le terminal n'a pas pu démarrer.", ToastKind.Error);
                return;
            }

            var tab = new TermTab { Session = session, Name = name, View = new TerminalView(session) { Visibility = Visibility.Collapsed } };
            session.Ended += () => Dispatcher.BeginInvoke(new Action(() =>
            {
                tab.MarkEnded();
                _ = Refresh();
            }));
            TermHost.Children.Add(tab.View);
            _tabs.Add(tab);
            Tabs.SelectedItem = tab;
            Catalog.Visibility = Packages.Visibility = Visibility.Collapsed;
            UpdateTermPane();
            _ = RefreshSoon();
        }

        private async Task RefreshSoon()
        {
            await Task.Delay(3000);
            await Refresh();
        }

        private void OnTabPicked(object s, SelectionChangedEventArgs e)
        {
            foreach (var t in _tabs) t.View.Visibility = t == Tabs.SelectedItem ? Visibility.Visible : Visibility.Collapsed;
            if (Tabs.SelectedItem is TermTab tab) Dispatcher.BeginInvoke(new Action(() => tab.View.Focus()), System.Windows.Threading.DispatcherPriority.Input);
        }

        private async void OnCloseTab(object s, RoutedEventArgs e)
        {
            if (!(((FrameworkElement)s).DataContext is TermTab tab)) return;
            if (tab.Alive && !await Dlg.Confirm("Fermer le terminal", "Ce qui s'exécute dans ce terminal sera interrompu.", "Fermer", Risk.Caution))
                return;
            var index = _tabs.IndexOf(tab);
            tab.View.Detach();
            tab.Session.Dispose();
            TermHost.Children.Remove(tab.View);
            _tabs.Remove(tab);
            if (_tabs.Count > 0) Tabs.SelectedIndex = Math.Min(index, _tabs.Count - 1);
            UpdateTermPane();
        }

        private void UpdateTermPane()
        {
            var has = _tabs.Count > 0;
            TermPane.Visibility = has ? Visibility.Visible : Visibility.Collapsed;
            TermEmpty.Visibility = has ? Visibility.Collapsed : Visibility.Visible;
            if (!Wsl.TerminalAvailable) TermHint.Text = "Le terminal intégré demande WSL et Windows 10 1809 ou plus récent.";
        }
    }
}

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
        private string _appsSummary, _hubSummary, _sdnSummary, _wslSummary, _vmSummary, _netSummary, _boxSummary, _projSummary, _resSummary;

        public VirtPage()
        {
            InitializeComponent();
            Tabs.ItemsSource = _tabs;
            Apps.Summary += text =>
            {
                _appsSummary = text;
                if (HubTab && _deployView == 0)
                {
                    Sub.Text = text;
                }
            };
            Apps.OpenVm += id =>
            {
                Vms.ShowNext(id);
                Sections.SelectedIndex = VmIndex;
            };
            // Le catalogue des systèmes vit dans celui des applications ; la flotte, dans son propre onglet.
            WireHangar(Apps.Systems);
            WireHangar(Hub);
            DeploySdn.Summary += text =>
            {
                _sdnSummary = text;
                if (HubTab && _deployView == 3)
                {
                    Sub.Text = text;
                }
            };
            Apps.OpenProject += folder =>
            {
                ShowProjects.IsChecked = true;
                _ = Projects.OpenFolder(folder);
            };
            Hub.Summary += text =>
            {
                _hubSummary = text;
                if (HubTab && _deployView == 1)
                {
                    Sub.Text = text;
                }
            };
            Vms.Summary += text =>
            {
                _vmSummary = text;
                if (VmTab)
                {
                    Sub.Text = text;
                }
            };
            Nets.Summary += text =>
            {
                _netSummary = text;
                if (NetTab)
                {
                    Sub.Text = text;
                }
            };
            Boxes.Summary += text =>
            {
                _boxSummary = text;
                if (BoxTab)
                {
                    Sub.Text = text;
                }
            };
            Projects.Summary += text =>
            {
                _projSummary = text;
                if (HubTab && _deployView == 2)
                {
                    Sub.Text = text;
                }
            };
            Res.Summary += text =>
            {
                _resSummary = text;
                if (ResTab)
                {
                    Sub.Text = text;
                }
            };
            InstallBtn.IsEnabled = ImportBtn.IsEnabled = false;
            UpdateTermPane();
        }

        private bool _opened;

        public void OnEnter()
        {
            // Banc d'essai : --tab= ouvre directement un onglet, comme pour le Pare-feu.
            if (!_opened)
            {
                _opened = true;
                var tab = Environment.GetCommandLineArgs().FirstOrDefault(x => x.StartsWith("--tab=", StringComparison.Ordinal))?.Substring(6);
                var index = Array.IndexOf(new[] { "deployer", "wsl", "vm", "reseau", "docker", "ressources" }, tab);
                if (tab == "conteneurs")
                {
                    index = BoxIndex;
                }
                if (index > 0 && index < Sections.Items.Count)
                {
                    Sections.SelectedIndex = index;
                }
                if (tab == "hangar" || tab == "flotte")
                {
                    ShowFleet.IsChecked = true;
                }
                if (tab == "systemes")
                {
                    Apps.ShowSystems();
                }
                if (tab == "projets")
                {
                    ShowProjects.IsChecked = true;
                }
                // Les réseaux SDN vivent dans Déployer, où ils s'ouvrent sur leur assistant.
                if (tab == "sdn")
                {
                    ShowSdn.IsChecked = true;
                }
                // --app= ouvre l'assistant d'une application du catalogue.
                var app = AppCatalog.Find(Environment.GetCommandLineArgs().FirstOrDefault(x => x.StartsWith("--app=", StringComparison.Ordinal))?.Substring(6));
                if (app != null)
                {
                    Apps.Show(app);
                }
#if DEBUG
                if (Environment.GetCommandLineArgs().Contains("--wizard=wsl"))
                {
                    _ = AutoWsl();
                }
#endif
            }
            // L'état d'Hyper-V sert à presque tous les onglets : on le lit dès l'entrée, une fois pour la session.
            _ = HyperV.Ready();
            _ = Refresh();
            if (HubTab)
            {
                ResumeDeploy();
            }
            if (VmTab)
            {
                Vms.Resume();
            }
            else
            {
                _ = Vms.Refresh();
            }
            if (NetTab)
            {
                Nets.Resume();
            }
            if (BoxTab)
            {
                Boxes.Resume();
            }
            if (ResTab)
            {
                Res.Resume();
            }
        }

        /// <summary>Les deux vues du Hangar (catalogue des systèmes, flotte) ouvrent les mêmes onglets.</summary>
        private void WireHangar(HangarPanel hangar)
        {
            hangar.OpenWsl += name =>
            {
                Sections.SelectedIndex = WslIndex;
                _ = Refresh();
                OpenTerminal(name);
            };
            hangar.OpenVm += id =>
            {
                Vms.ShowNext(id);
                Sections.SelectedIndex = VmIndex;
            };
            hangar.CreateVm += os =>
            {
                Sections.SelectedIndex = VmIndex;
                _ = Vms.ShowWizard(os);
            };
        }

        public void OnLeave()
        {
            Vms.Suspend();
            Nets.Suspend();
            Boxes.Suspend();
            Res.Suspend();
        }

        private const int WslIndex = 1, VmIndex = 2, NetIndex = 3, BoxIndex = 4, ResIndex = 5;

        /// <summary>Vue ouverte dans Déployer : 0 applications et systèmes, 1 flotte, 2 projets Compose, 3 réseaux SDN.</summary>
        private int _deployView;

        private string DeploySummary => _deployView == 0 ? _appsSummary : _deployView == 1 ? _hubSummary : _deployView == 2 ? _projSummary : _sdnSummary;

        private void ResumeDeploy()
        {
            if (_deployView == 0)
            {
                Apps.Resume();
            }
            else if (_deployView == 1)
            {
                _ = Hub.Refresh();
            }
            else if (_deployView == 2)
            {
                Projects.Resume();
            }
            else
            {
                DeploySdn.Resume();
            }
        }

        private void OnDeployView(object s, RoutedEventArgs e)
        {
            if (Apps == null || Hub == null || Projects == null || DeploySdn == null)
            {
                return;
            }
            var was = _deployView;
            _deployView = ShowFleet.IsChecked == true ? 1 : ShowProjects.IsChecked == true ? 2 : ShowSdn.IsChecked == true ? 3 : 0;
            // Comme les autres assistants de Déployer : choisir « Réseaux SDN » ouvre l'assistant pas à pas ; le fermer mène aux zones.
            if (_deployView == 3 && was != 3)
            {
                DeploySdn.ShowWizard();
            }
            Apps.Visibility = _deployView == 0 ? Visibility.Visible : Visibility.Collapsed;
            Hub.Visibility = _deployView == 1 ? Visibility.Visible : Visibility.Collapsed;
            Projects.Visibility = _deployView == 2 ? Visibility.Visible : Visibility.Collapsed;
            DeploySdn.Visibility = _deployView == 3 ? Visibility.Visible : Visibility.Collapsed;
            if (!HubTab)
            {
                return;
            }
            Sub.Text = DeploySummary;
            ResumeDeploy();
        }

        private bool HubTab => Sections.SelectedIndex == 0;
        private bool WslTab => Sections.SelectedIndex == WslIndex;
        private bool VmTab => Sections.SelectedIndex == VmIndex;
        private bool NetTab => Sections.SelectedIndex == NetIndex;
        private bool BoxTab => Sections.SelectedIndex == BoxIndex;
        private bool ResTab => Sections.SelectedIndex == ResIndex;

        private void OnSection(object s, SelectionChangedEventArgs e)
        {
            // Les listes internes font remonter leur propre SelectionChanged jusqu'ici.
            if (e.OriginalSource != Sections)
            {
                return;
            }
            WslTools.Visibility = WslTab ? Visibility.Visible : Visibility.Collapsed;
            Sub.Text = HubTab ? DeploySummary : VmTab ? _vmSummary : NetTab ? _netSummary : BoxTab ? _boxSummary : ResTab ? _resSummary : _wslSummary;
            if (HubTab)
            {
                ResumeDeploy();
            }
            if (VmTab)
            {
                Vms.Resume();
            }
            else
            {
                Vms.Suspend();
            }
            if (NetTab)
            {
                Nets.Resume();
            }
            else
            {
                Nets.Suspend();
            }
            if (BoxTab)
            {
                Boxes.Resume();
            }
            else
            {
                Boxes.Suspend();
            }
            if (ResTab)
            {
                Res.Resume();
            }
            else
            {
                Res.Suspend();
            }
        }

        private WslDistro Picked => Distros.SelectedItem as WslDistro;

        // ---------- Distributions ----------

        private async Task Refresh()
        {
            if (_loading)
            {
                return;
            }
            _loading = true;
            var keep = Picked?.Name;
            // Première lecture : l'anneau dit que la liste arrive, au lieu d'un cadre vide.
            WslLoad.Show(Distros.ItemsSource == null);
            try
            {
                await ReadDistros(keep);
            }
            finally
            {
                WslLoad.Show(false);
                _loading = false;
            }
        }

        private async Task ReadDistros(string keep)
        {
            // Une fois prêt, WSL le reste pour la session : inutile de relire l'état à chaque action.
            if (_wslState != WslState.Ready)
            {
                _wslState = Wsl.Available ? await Wsl.Diagnose() : WslState.NotOffered;
            }
            ShowWslState();
            if (_wslState != WslState.Ready)
            {
                return;
            }

            var list = await Wsl.List();
            Distros.ItemsSource = list;
            Distros.SelectedItem = list.FirstOrDefault(d => d.Name == keep) ?? list.FirstOrDefault();
            _wslSummary = list.Count + (list.Count > 1 ? " distributions" : " distribution") + ", " + list.Count(d => d.Running) + " en marche";
            if (WslTab)
            {
                Sub.Text = _wslSummary;
            }
            ListEmpty.Text = list.Count == 0 ? "Aucune distribution installée.\nInstallez-en une pour commencer." : "";
            ListEmpty.Visibility = list.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        private void OnRefresh(object s, RoutedEventArgs e) => _ = Refresh();

        // ---------- État de WSL ----------

        private WslState? _wslState;
        private bool _enabling;

#if DEBUG
        /// <summary>Banc d'essai : « --wizard=wsl » ouvre l'assistant d'installation une fois WSL lu, laisse venir le catalogue, puis le parcourt.</summary>
        private async Task AutoWsl()
        {
            ShotMode.Holds++;
            try
            {
                for (var i = 0; i < 40 && !InstallBtn.IsEnabled; i++)
                {
                    await Task.Delay(500);
                }
                OpenWslWizard();
                await Task.Delay(4000);
                if (WslWizardHost.Content is StepWizard w)
                {
                    await w.Autopilot("wsl");
                }
            }
            finally
            {
                ShotMode.Holds--;
            }
        }
#endif

        private void ShowWslState()
        {
            var ready = _wslState == WslState.Ready;
            // L'assistant d'installation ouvert garde la place : l'onglet reparaît à sa fermeture.
            var wizard = WslWizardHost.Visibility == Visibility.Visible;
            WslMain.Visibility = ready && !wizard ? Visibility.Visible : Visibility.Collapsed;
            WslCard.Visibility = ready ? Visibility.Collapsed : Visibility.Visible;
            InstallBtn.IsEnabled = ImportBtn.IsEnabled = ready && !wizard;
            WslActBtn.Visibility = _wslState == WslState.Disabled ? Visibility.Visible : Visibility.Collapsed;
            switch (_wslState)
            {
                case WslState.NotOffered:
                    WslCardTitle.Text = "WSL n'existe pas sur ce Windows";
                    WslCardText.Text = "Le Sous-système Windows pour Linux demande Windows 10 version 2004 ou plus récent, ou Windows 11.";
                    break;
                case WslState.Disabled:
                    WslCardTitle.Text = "WSL n'est pas activé";
                    WslCardText.Text = "Vigie peut activer le Sous-système Windows pour Linux et la Plateforme de machine virtuelle. Windows demandera une validation, puis un redémarrage.";
                    break;
                case WslState.RebootRequired:
                    WslCardTitle.Text = "Redémarrage nécessaire";
                    WslCardText.Text = "WSL sera prêt au prochain démarrage de Windows.";
                    break;
            }
            if (ready)
            {
                return;
            }
            _wslSummary = "WSL non disponible";
            if (WslTab)
            {
                Sub.Text = _wslSummary;
            }
        }

        private async void OnEnableWsl(object s, RoutedEventArgs e)
        {
            if (_enabling)
            {
                return;
            }
            var script = VirtElevation.WslScript;
            if (!await Dlg.Confirm("Activer WSL",
                    "Windows va activer le Sous-système Windows pour Linux et la Plateforme de machine virtuelle, ce qui peut prendre quelques minutes. " +
                    "La virtualisation doit être autorisée dans le BIOS/UEFI pour les distributions WSL 2.\n\nScript exécuté :\n" + script,
                    "Continuer", Risk.Caution))
            {
                return;
            }

            _enabling = true;
            WslActBtn.IsEnabled = false;
            var entry = Journal.Begin("Activation de WSL");
            entry.Append(script);
            var result = await VirtElevation.Run(script);
            entry.Level = result == ElevatedResult.Done || result == ElevatedResult.RebootRequired ? JournalLevel.Success
                : result == ElevatedResult.Refused ? JournalLevel.Warning : JournalLevel.Error;
            _enabling = false;
            WslActBtn.IsEnabled = true;

            if (result == ElevatedResult.RebootRequired)
            {
                Wsl.ActivatedThisRun = true;
            }
            Toast.Show(result switch
            {
                ElevatedResult.Refused => "Validation refusée : rien n'a été modifié.",
                ElevatedResult.Failed => "Windows a refusé l'opération. Le détail est dans le journal DISM (C:\\Windows\\Logs\\DISM\\dism.log).",
                ElevatedResult.RebootRequired => "WSL activé. Redémarrez Windows pour terminer.",
                _ => "WSL activé."
            }, result == ElevatedResult.Failed ? ToastKind.Error : result == ElevatedResult.Refused ? ToastKind.Warn : ToastKind.Success);
            await Refresh();
        }

        private void OnDistroPicked(object s, SelectionChangedEventArgs e)
        {
            var d = Picked;
            Actions.IsEnabled = d != null;
            if (d == null)
            {
                return;
            }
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
            if (d == null)
            {
                return;
            }
            if (_tabs.Any(t => t.Alive && t.Name == d.Name)
                && !await Dlg.Confirm("Arrêter " + d.Name, "Des terminaux sont ouverts sur cette distribution. Ils seront fermés et ce qu'ils exécutent sera interrompu.", "Arrêter", Risk.Caution))
            {
                return;
            }
            await Wsl.Stop(d.Name);
            await Refresh();
        }

        private async void OnStopAll(object s, RoutedEventArgs e)
        {
            if (!await Dlg.Confirm("Tout arrêter", "Arrêter WSL et toutes ses distributions, y compris celles utilisées par d'autres applications comme Docker Desktop ?", "Tout arrêter", Risk.Caution))
            {
                return;
            }
            await Wsl.StopAll();
            await Refresh();
        }

        private async void OnDefault(object s, RoutedEventArgs e)
        {
            if (Picked == null)
            {
                return;
            }
            await Wsl.SetDefault(Picked.Name);
            await Refresh();
        }

        private async void OnExport(object s, RoutedEventArgs e)
        {
            var d = Picked;
            if (d == null || !AllowWrites())
            {
                return;
            }
            var dlg = new SaveFileDialog { Title = "Exporter " + d.Name, FileName = d.Name + ".tar", Filter = "Archive tar|*.tar" };
            if (dlg.ShowDialog() != true)
            {
                return;
            }
            await Guarded(async () =>
            {
                if (await Wsl.Export(d.Name, dlg.FileName))
                {
                    Toast.Show("Export terminé.", ToastKind.Success);
                }
            });
        }

        private async void OnImport(object s, RoutedEventArgs e)
        {
            if (!AllowWrites())
            {
                return;
            }
            var dlg = new OpenFileDialog { Title = "Importer une distribution", Filter = "Archive de distribution|*.tar;*.tar.gz;*.tgz|Tous les fichiers|*.*" };
            if (dlg.ShowDialog() != true)
            {
                return;
            }
            var name = await Dlg.Prompt("Importer", "Nom de la nouvelle distribution");
            if (name == null)
            {
                return;
            }
            if (!Wsl.IsValidName(name.Trim()))
            {
                Toast.Show("Nom refusé : lettres, chiffres, point, tiret et souligné uniquement.", ToastKind.Error);
                return;
            }
            var folder = await Dlg.Prompt("Importer", "Dossier d'installation, chemin complet", @"D:\WSL\" + name.Trim());
            if (folder == null)
            {
                return;
            }
            await Guarded(async () =>
            {
                if (await Wsl.Import(name.Trim(), folder.Trim(), dlg.FileName))
                {
                    Toast.Show(name.Trim() + " importée.", ToastKind.Success);
                }
                await Refresh();
            });
        }

        private async void OnRemove(object s, RoutedEventArgs e)
        {
            var d = Picked;
            if (d == null || d.Managed)
            {
                return;
            }
            var typed = await Dlg.Prompt("Supprimer " + d.Name,
                "Tous les fichiers de cette distribution seront détruits définitivement, sans corbeille. Saisissez son nom pour confirmer.");
            if (typed == null)
            {
                return;
            }
            if (typed.Trim() != d.Name)
            {
                Toast.Show("Nom différent : rien n'a été supprimé.", ToastKind.Warn);
                return;
            }
            await Guarded(async () =>
            {
                if (await Wsl.Remove(d.Name))
                {
                    Toast.Show(d.Name + " supprimée.", ToastKind.Success);
                }
                await Refresh();
            });
        }

        private static bool AllowWrites()
        {
            if (Wsl.WritesAllowed)
            {
                return true;
            }
            Toast.Show("Mode Fantôme actif : Vigie n'écrit rien sur le disque, cette action est désactivée.", ToastKind.Warn);
            return false;
        }

        /// <summary>Un nom ou un chemin refusé doit se lire comme un message, pas comme une erreur interne.</summary>
        private static async Task Guarded(Func<Task> action)
        {
            try
            {
                await action();
            }
            catch (ArgumentException ex)
            {
                Toast.Show(ex.Message, ToastKind.Error);
            }
        }

        // ---------- Catalogue ----------

        private void OnShowCatalog(object s, RoutedEventArgs e)
        {
            if (AllowWrites())
            {
                OpenWslWizard();
            }
        }

        private void OpenWslWizard()
        {
            var installed = (Distros.ItemsSource as System.Collections.Generic.IEnumerable<WslDistro>)?.Select(d => d.Name).ToList() ?? new System.Collections.Generic.List<string>();
            var w = new WslWizard(installed);
            w.View.Closed += () =>
            {
                WslWizardHost.Content = null;
                WslWizardHost.Visibility = Visibility.Collapsed;
                WslMain.Visibility = Visibility.Visible;
                InstallBtn.IsEnabled = ImportBtn.IsEnabled = true;
                _ = Refresh();
                // Le premier lancement demande de créer le compte Linux : il doit se faire dans un vrai terminal.
                if (w.Installed != null && w.OpenTerminal && Wsl.TerminalAvailable)
                {
                    OpenTerminal(w.Installed);
                }
            };
            WslWizardHost.Content = w.View;
            WslWizardHost.Visibility = Visibility.Visible;
            WslMain.Visibility = Visibility.Collapsed;
            InstallBtn.IsEnabled = ImportBtn.IsEnabled = false;
        }

        // ---------- Paquets ----------

        private async void OnPackages(object s, RoutedEventArgs e)
        {
            var d = Picked;
            if (d == null || d.Managed)
            {
                return;
            }
            TermPane.Visibility = TermEmpty.Visibility = Visibility.Collapsed;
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
            if (Picked != null)
            {
                OpenTerminal(Picked.Name);
            }
        }

        private void OnDistroOpen(object s, MouseButtonEventArgs e)
        {
            if (Picked != null && Wsl.TerminalAvailable)
            {
                OpenTerminal(Picked.Name);
            }
        }

        internal void OpenTerminal(string name)
        {
            if (!Wsl.TerminalAvailable)
            {
                Toast.Show("Terminal intégré indisponible sur ce système.", ToastKind.Warn);
                return;
            }
            TermSession session;
            try
            {
                session = Wsl.OpenTerminal(name, 100, 30);
            }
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
            Packages.Visibility = Visibility.Collapsed;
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
            foreach (var t in _tabs)
            {
                t.View.Visibility = t == Tabs.SelectedItem ? Visibility.Visible : Visibility.Collapsed;
            }
            if (Tabs.SelectedItem is TermTab tab)
            {
                Dispatcher.BeginInvoke(new Action(() => tab.View.Focus()), System.Windows.Threading.DispatcherPriority.Input);
            }
        }

        private async void OnCloseTab(object s, RoutedEventArgs e)
        {
            if (!(((FrameworkElement)s).DataContext is TermTab tab))
            {
                return;
            }
            if (tab.Alive && !await Dlg.Confirm("Fermer le terminal", "Ce qui s'exécute dans ce terminal sera interrompu.", "Fermer", Risk.Caution))
            {
                return;
            }
            var index = _tabs.IndexOf(tab);
            tab.View.Detach();
            tab.Session.Dispose();
            TermHost.Children.Remove(tab.View);
            _tabs.Remove(tab);
            if (_tabs.Count > 0)
            {
                Tabs.SelectedIndex = Math.Min(index, _tabs.Count - 1);
            }
            UpdateTermPane();
        }

        private void UpdateTermPane()
        {
            var has = _tabs.Count > 0;
            TermPane.Visibility = has ? Visibility.Visible : Visibility.Collapsed;
            TermEmpty.Visibility = has ? Visibility.Collapsed : Visibility.Visible;
            if (!Wsl.TerminalAvailable)
            {
                TermHint.Text = "Le terminal intégré demande WSL et Windows 10 1809 ou plus récent.";
            }
        }
    }
}

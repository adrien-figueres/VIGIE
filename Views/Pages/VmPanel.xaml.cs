using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Vigie.Core;
using Vigie.Core.Licensing;
using Vigie.Core.Virt;
using Vigie.Visual;

namespace Vigie.Views.Pages
{
    public partial class VmPanel : UserControl
    {
        private readonly DispatcherTimer _poll = new DispatcherTimer { Interval = TimeSpan.FromSeconds(8) };
        private HvState _state;
        private bool _busy, _reading;
        private VmConsole _screen;
        private VmInfo _screenVm;
        private Guid? _resume;

        /// <summary>Résumé pour le sous-titre de la page.</summary>
        public event Action<string> Summary;

        public VmPanel()
        {
            InitializeComponent();
            _poll.Tick += (s, e) => _ = Refresh();
        }

        private VmInfo Picked => Vms.SelectedItem as VmInfo;
        private VmSnapshot PickedSnap => SnapList.SelectedItem as VmSnapshot;

        /// <summary>Le panneau devient visible. Un écran fermé par <see cref="Suspend"/> est rouvert, jamais un autre.</summary>
        public void Resume()
        {
            _poll.Start();
            _ = ResumeAsync();
        }

        private async Task ResumeAsync()
        {
            await Refresh();
            var id = _resume;
            _resume = null;
            var vm = (Vms.ItemsSource as List<VmInfo>)?.FirstOrDefault(v => v.Id == id);
            if (vm != null && !vm.Off && !vm.Saved) Open(vm);
            // Vigie a pu être fermée pendant un premier démarrage : le disque qui porte la clé d'hôte ne doit pas rester branché.
            foreach (var v in (Vms.ItemsSource as List<VmInfo>)?.Where(x => x.Running && VmNet.FirstBoot(x.Id)).ToList() ?? new List<VmInfo>()) _ = WatchFirstBoot(v);
        }

        /// <summary>
        /// Une fenêtre native ne supporte pas d'être sortie de l'arbre visuel, ce que font le changement d'onglet et de page.
        /// La VM continue de tourner : seul l'écran se ferme, et il revient au retour.
        /// </summary>
        public void Suspend()
        {
            _poll.Stop();
            if (_screenVm != null) _resume = _screenVm.Id;
            CloseScreen();
        }

        public async Task Refresh()
        {
            if (_busy || _reading) return;
            _reading = true;
            _state = await HyperV.Diagnose();
            ShowState();
            if (_state == HvState.Ready) await RefreshList();
            _reading = false;
        }

        // ---------- État de Hyper-V ----------

        private void ShowState()
        {
            switch (_state)
            {
                case HvState.NotOffered:
                    Show("Hyper-V n'existe pas sur cette édition de Windows",
                        "Les machines virtuelles demandent Windows Pro, Entreprise ou Éducation. Les sous-systèmes WSL restent utilisables.");
                    break;
                case HvState.NoFirmware:
                    Show("Virtualisation coupée dans le BIOS",
                        "Activez Intel VT-x ou AMD-V dans le BIOS/UEFI de la machine, puis revenez ici.");
                    break;
                case HvState.Disabled:
                    Show("Hyper-V n'est pas activé",
                        "Vigie peut l'activer et autoriser votre compte à piloter les VM. Windows demandera une validation, puis un redémarrage.", "Activer Hyper-V");
                    break;
                case HvState.RebootRequired:
                    Show("Redémarrage nécessaire", "Hyper-V sera prêt au prochain démarrage de Windows.");
                    break;
                case HvState.AccessDenied:
                    Show("Votre compte ne peut pas piloter Hyper-V",
                        "Il doit appartenir au groupe Administrateurs Hyper-V. L'autorisation prend effet après une déconnexion de Windows.", "Autoriser ce compte");
                    break;
            }
            var ready = _state == HvState.Ready;
            Manager.Visibility = ready ? Visibility.Visible : Visibility.Collapsed;
            StateCard.Visibility = ready ? Visibility.Collapsed : Visibility.Visible;
            if (!ready) Summary?.Invoke("Hyper-V non disponible");
        }

        private void Show(string title, string text, string action = null)
        {
            StateTitle.Text = title;
            StateText.Text = text;
            ActBtn.Content = action;
            ActBtn.Visibility = action == null ? Visibility.Collapsed : Visibility.Visible;
        }

        private void OnCheck(object s, RoutedEventArgs e) => _ = Refresh();

        private async void OnAct(object s, RoutedEventArgs e)
        {
            if (_busy) return;
            var enable = _state == HvState.Disabled;
            var script = enable ? VirtElevation.EnableScript : VirtElevation.GrantScript;
            var intro = enable
                ? "Windows va activer Hyper-V, ce qui peut prendre plusieurs minutes, puis ajouter votre compte au groupe Administrateurs Hyper-V.\n\n"
                : "Windows va ajouter votre compte au groupe Administrateurs Hyper-V.\n\n";
            if (!await Dlg.Confirm(enable ? "Activer Hyper-V" : "Autoriser ce compte",
                    intro + "Ce groupe donne un contrôle total sur les VM et leurs disques, ce qui équivaut en pratique à des droits d'administrateur sur ce poste.\n\nScript exécuté :\n" + script,
                    "Continuer", Risk.Caution))
                return;

            _busy = true;
            ActBtn.IsEnabled = false;
            var title = enable ? "Activation de Hyper-V" : "Autorisation du compte pour Hyper-V";
            var entry = Journal.Begin(title);
            entry.Append(script);
            var result = await VirtElevation.Run(script);
            entry.Level = result == ElevatedResult.Done || result == ElevatedResult.RebootRequired ? JournalLevel.Success
                : result == ElevatedResult.Refused ? JournalLevel.Warning : JournalLevel.Error;
            _busy = false;
            ActBtn.IsEnabled = true;

            if (enable && result == ElevatedResult.RebootRequired) HyperV.ActivatedThisRun = true;
            Toast.Show(Outcome(result), result == ElevatedResult.Failed ? ToastKind.Error : result == ElevatedResult.Refused ? ToastKind.Warn : ToastKind.Success);
            await Refresh();
        }

        private string Outcome(ElevatedResult r) => r switch
        {
            ElevatedResult.Refused => "Validation refusée : rien n'a été modifié.",
            ElevatedResult.Failed when _state == HvState.AccessDenied => "Windows n'a pas ajouté votre compte au groupe Administrateurs Hyper-V.",
            ElevatedResult.Failed => "Windows a refusé l'opération. Le détail est dans le journal DISM (C:\\Windows\\Logs\\DISM\\dism.log).",
            ElevatedResult.RebootRequired => "Hyper-V activé. Redémarrez Windows pour terminer.",
            _ => _state == HvState.AccessDenied ? "Compte autorisé. Déconnectez-vous de Windows pour que cela prenne effet." : "Hyper-V activé."
        };

        // ---------- Liste ----------

        private async Task RefreshList()
        {
            var keep = Picked?.Id;
            var list = await HyperV.List();
            Vms.ItemsSource = list;
            Vms.SelectedItem = list.FirstOrDefault(v => v.Id == keep) ?? list.FirstOrDefault();
            ListEmpty.Visibility = list.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            Summary?.Invoke(list.Count + (list.Count > 1 ? " machines virtuelles" : " machine virtuelle") + ", " + list.Count(v => v.Running) + " en marche");
            UpdateActions();
        }

        private void UpdateActions()
        {
            var v = Picked;
            Actions.IsEnabled = v != null && !_busy;
            Snaps.IsEnabled = v != null && !_busy;
            if (v == null) return;
            OpenBtn.IsEnabled = v.Stable;
            PkgBtn.IsEnabled = v.Running;
            ShutdownBtn.IsEnabled = v.Running;
            SaveBtn.IsEnabled = v.Running;
            TurnOffBtn.IsEnabled = v.Running || v.Paused;
            RemoveBtn.IsEnabled = v.Off || v.Saved;
        }

        private void OnVmPicked(object s, SelectionChangedEventArgs e)
        {
            UpdateActions();
            _ = RefreshSnaps();
        }

        private async Task RefreshSnaps()
        {
            var v = Picked;
            if (v == null) { SnapList.ItemsSource = null; return; }
            var keep = PickedSnap?.Id;
            var list = await HyperV.Snapshots(v.Id);
            if (Picked?.Id != v.Id) return;
            SnapList.ItemsSource = list;
            SnapList.SelectedItem = list.FirstOrDefault(x => x.Id == keep);
        }

        private void OnSnapPicked(object s, SelectionChangedEventArgs e) => SnapRestoreBtn.IsEnabled = SnapRemoveBtn.IsEnabled = PickedSnap != null;

        /// <summary>Une seule action à la fois : Hyper-V refuse deux opérations simultanées sur une même VM.</summary>
        private async Task Do(Func<Task<bool>> action)
        {
            if (_busy) return;
            _busy = true;
            UpdateActions();
            try { await action(); }
            catch (ArgumentException ex) { Toast.Show(ex.Message, ToastKind.Error); }
            _busy = false;
            await RefreshList();
            await RefreshSnaps();
        }

        // ---------- Actions ----------

        private async void OnOpen(object s, RoutedEventArgs e)
        {
            var v = Picked;
            if (v == null) return;
            if (v.Off || v.Saved)
            {
                await Do(() => HyperV.Start(v));
                v = (Vms.ItemsSource as List<VmInfo>)?.FirstOrDefault(x => x.Id == v.Id);
                if (v == null || v.Off || v.Saved) return;
            }
            Open(v);
        }

        private void OnVmOpen(object s, MouseButtonEventArgs e)
        {
            if (Picked?.Stable == true) OnOpen(s, e);
        }

        private async void OnShutdown(object s, RoutedEventArgs e)
        {
            var v = Picked;
            if (v != null) await Do(() => HyperV.Shutdown(v));
        }

        private async void OnSave(object s, RoutedEventArgs e)
        {
            var v = Picked;
            if (v == null) return;
            CloseScreen(v);
            await Do(() => HyperV.Save(v));
        }

        private async void OnTurnOff(object s, RoutedEventArgs e)
        {
            var v = Picked;
            if (v == null || !await Dlg.Confirm("Couper " + v.Name, "L'alimentation est coupée sans prévenir le système invité : ce qui n'est pas enregistré dans la VM est perdu.", "Couper", Risk.Caution))
                return;
            CloseScreen(v);
            await Do(() => HyperV.TurnOff(v));
        }

        private async void OnRemove(object s, RoutedEventArgs e)
        {
            var v = Picked;
            if (v == null) return;
            var typed = await Dlg.Prompt("Supprimer " + v.Name,
                "La VM et ses instantanés seront retirés de Hyper-V. Ses disques virtuels restent sur le disque. Saisissez son nom pour confirmer.");
            if (typed == null) return;
            if (typed.Trim() != v.Name) { Toast.Show("Nom différent : rien n'a été supprimé.", ToastKind.Warn); return; }
            CloseScreen(v);
            if (VmNet.FirstBoot(v.Id)) await CloudVm.Forget(v.Id);
            await Do(() => HyperV.Remove(v));
            if ((Vms.ItemsSource as List<VmInfo>)?.All(x => x.Id != v.Id) == true) VmKeys.Forget(v.Id);
        }

        private async void OnSnapCreate(object s, RoutedEventArgs e)
        {
            var v = Picked;
            if (v == null) return;
            var label = await Dlg.Prompt("Créer un instantané", "Nom de l'instantané", "Avant modification");
            if (label != null) await Do(() => HyperV.CreateSnapshot(v, label.Trim()));
        }

        private async void OnSnapRestore(object s, RoutedEventArgs e)
        {
            var v = Picked;
            var x = PickedSnap;
            if (v == null || x == null || !await Dlg.Confirm("Restaurer " + x.Name, "La VM revient à cet instantané. Tout ce qui a été fait depuis, sans autre instantané, est perdu.", "Restaurer", Risk.Danger))
                return;
            var reopen = _screenVm?.Id == v.Id;
            CloseScreen(v); // la restauration coupe la session de toute façon
            await Do(() => HyperV.RestoreSnapshot(v, x));
            var now = (Vms.ItemsSource as List<VmInfo>)?.FirstOrDefault(i => i.Id == v.Id);
            if (reopen && now?.Running == true) Open(now);
        }

        private async void OnSnapRemove(object s, RoutedEventArgs e)
        {
            var v = Picked;
            var x = PickedSnap;
            if (v == null || x == null || !await Dlg.Confirm("Supprimer " + x.Name, "L'état enregistré dans cet instantané ne pourra plus être restauré. L'état actuel de la VM ne change pas.", "Supprimer", Risk.Caution))
                return;
            await Do(() => HyperV.RemoveSnapshot(v, x));
        }

        // ---------- Création ----------

        private void OnNew(object s, RoutedEventArgs e) => _ = ShowWizard(null);

        /// <summary>Ouvre l'assistant, avec le système choisi dans le Hangar s'il y en a un.</summary>
        public async Task ShowWizard(OsEntry os)
        {
            CloseScreen();
            Packages.Visibility = Visibility.Collapsed;
            ScreenEmpty.Visibility = Visibility.Collapsed;
            Wizard.Visibility = Visibility.Visible;
            await Wizard.Prepare(((Vms.ItemsSource as List<VmInfo>) ?? new List<VmInfo>()).Select(v => v.Name));
            if (os != null) Wizard.Pick(os);
        }

        /// <summary>L'écran de cette VM s'ouvrira au prochain <see cref="Resume"/>.</summary>
        public void ShowNext(Guid id) => _resume = id;

        private void HideWizard()
        {
            Wizard.Visibility = Visibility.Collapsed;
            ScreenEmpty.Visibility = _screenVm == null ? Visibility.Visible : Visibility.Collapsed;
        }

        private void OnWizardClosed() => HideWizard();

        private async void OnWizardCreated(Guid id)
        {
            HideWizard();
            await RefreshList();
            var vm = (Vms.ItemsSource as List<VmInfo>)?.FirstOrDefault(v => v.Id == id);
            if (vm == null) return;
            Vms.SelectedItem = vm;
            await Do(() => HyperV.Start(vm));
            vm = (Vms.ItemsSource as List<VmInfo>)?.FirstOrDefault(v => v.Id == id);
            if (vm != null && !vm.Off && !vm.Saved)
            {
                Open(vm);
                if (VmNet.FirstBoot(id)) _ = WatchFirstBoot(vm);
            }
            else Toast.Show("La VM est créée mais n'a pas démarré, voir la Boîte noire.", ToastKind.Error);
        }

        private async Task WatchFirstBoot(VmInfo v)
        {
            var ready = await CloudVm.Finish(v.Id, CloudVm.WaitSeconds);
            if (ready) Toast.Show(v.Name + " est prête : Paquets s'y connecte sans mot de passe.", ToastKind.Success);
            else if (VmNet.FirstBoot(v.Id) && !CloudVm.Watching(v.Id)) Toast.Show(v.Name + " n'a pas répondu en SSH. Sur un commutateur externe, Vigie peut ne pas trouver son adresse. Réessayez avec Paquets.", ToastKind.Warn);
        }

        // ---------- Paquets ----------

        private async void OnPackages(object s, RoutedEventArgs e)
        {
            var v = Picked;
            if (v == null || !await Gate.Pass(Feature.HyperV)) return;
            var user = VmNet.SshUser(v.Id);
            if (string.IsNullOrEmpty(user) && (user = await AskAccount(v)) == null) return;
            await ShowPackages(v, user);
        }

        private async Task<string> AskAccount(VmInfo v)
        {
            var typed = await Dlg.Prompt("Paquets de " + v.Name, "Compte SSH de la VM, connexion par clé uniquement", VmNet.SshUser(v.Id) ?? "");
            if (typed == null) return null;
            if (!DockerProbe.IsValidUser(typed.Trim())) { Toast.Show("Compte refusé : lettres, chiffres, point, tiret et souligné.", ToastKind.Error); return null; }
            VmNet.VmEntry(v.Id).SshUser = typed.Trim();
            VmNet.Save();
            return typed.Trim();
        }

        private async Task ShowPackages(VmInfo v, string user)
        {
            var net = await VmNet.Read();
            var ip = net.Nics.FirstOrDefault(n => n.Vm == v.Id && n.Ip != null)?.Ip;
            if (ip == null) { Toast.Show("Aucune adresse connue pour cette VM : vérifiez qu'elle est reliée à un réseau.", ToastKind.Warn); return; }
            if (VmNet.FirstBoot(v.Id) && !await CloudVm.Finish(v.Id, 0)) { Toast.Show(v.Name + " termine son premier démarrage.", ToastKind.Info); return; }
            CloseScreen();
            HideWizard();
            ScreenEmpty.Visibility = Visibility.Collapsed;
            Packages.BeforeChange = () => Snapshot(v);
            Packages.Visibility = Visibility.Visible;
            await Packages.Open(new VmTarget(v.Id, v.Name, ip, user));
        }

        private async Task<bool> Snapshot(VmInfo v)
        {
            var ok = await HyperV.CreateSnapshot(v, "Avant paquets " + DateTime.Now.ToString("yyyy-MM-dd HH-mm"));
            await RefreshSnaps();
            return ok;
        }

        private async void OnPackagesAccount()
        {
            var v = (Vms.ItemsSource as List<VmInfo>)?.FirstOrDefault(x => x.Name == Packages.Target?.Name);
            if (v == null) return;
            var user = await AskAccount(v);
            if (user != null) await ShowPackages(v, user);
        }

        private void OnPackagesClosed()
        {
            Packages.Visibility = Visibility.Collapsed;
            ScreenEmpty.Visibility = _screenVm == null ? Visibility.Visible : Visibility.Collapsed;
        }

        // ---------- Écran ----------

        private void Open(VmInfo vm)
        {
            if (_screen == null)
            {
                _screen = new VmConsole();
                _screen.StateChanged += OnScreenState;
                _screen.Fatal += code => Journal.Note("Écran de VM : erreur " + code, null, JournalLevel.Error);
                _screen.Loaded += (s, e) => { if (_screenVm != null) ConnectScreen(); };
                ScreenHost.Children.Add(_screen);
            }
            HideWizard();
            Packages.Visibility = Visibility.Collapsed;
            _screenVm = vm;
            ScreenTitle.Text = vm.Name;
            ScreenPane.Visibility = Visibility.Visible;
            ScreenEmpty.Visibility = Visibility.Collapsed;
            if (_screen.IsLoaded) ConnectScreen();
        }

        private void ConnectScreen()
        {
            var vm = _screenVm;
            try { _screen.Connect(vm.Id); }
            catch (Exception ex) when (ex is COMException || ex is TargetInvocationException || ex is InvalidCastException || ex is System.Windows.Forms.AxHost.InvalidActiveXStateException)
            {
                Journal.Note("Écran intégré indisponible", ex.ToString(), JournalLevel.Error);
                Toast.Show("Écran intégré indisponible : ouverture de VMConnect.", ToastKind.Warn);
                CloseScreen();
                HyperV.OpenExternal(vm);
            }
        }

        private void OnScreenState(ConsoleState st, int reason)
        {
            // _screenVm encore posé : personne n'a demandé la fermeture, elle vient de la VM ou du service.
            if (st != ConsoleState.Idle || _screenVm == null) return;
            Journal.Note("Écran de " + _screenVm.Name + " fermé", "Raison RDP : " + reason, JournalLevel.Warning);
            Toast.Show("La connexion à l'écran de la VM s'est fermée.", ToastKind.Warn);
            CloseScreen();
            _ = Refresh();
        }

        private void CloseScreen(VmInfo only = null)
        {
            if (_screenVm == null || (only != null && _screenVm.Id != only.Id)) return;
            _screenVm = null;
            ScreenPane.Visibility = Visibility.Collapsed;
            ScreenEmpty.Visibility = Visibility.Visible;
            _screen.Disconnect();
        }

        private void OnCloseScreen(object s, RoutedEventArgs e) => CloseScreen();

        private async void OnCtrlAltDel(object s, RoutedEventArgs e)
        {
            if (_screenVm != null) await HyperV.CtrlAltDel(_screenVm);
        }
    }
}

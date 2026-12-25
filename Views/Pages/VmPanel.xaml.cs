using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Vigie.Core;
using Vigie.Core.Virt;
using Vigie.Visual;

namespace Vigie.Views.Pages
{
    /// <summary>Un écran de VM ouvert dans un onglet. Sa case et son contrôle survivent à la fermeture et servent au suivant.</summary>
    public sealed class VmScreen : INotifyPropertyChanged
    {
        internal VmConsole Console;
        internal Border Slot, Header;
        internal TextBlock HeaderText;
        private VmInfo _vm;
        private string _state = "";

        public VmInfo Vm
        {
            get => _vm;
            internal set
            {
                _vm = value;
                _state = "";
                Notify();
            }
        }

        public string Caption => (_vm?.Name ?? "") + Where + _state;

        private string Where => Console?.Place == ConsolePlace.Window ? " (fenêtre)" : Console?.Place == ConsolePlace.FullScreen ? " (plein écran)" : "";

        /// <summary>Encart affiché dans la case quand l'écran est dans sa propre fenêtre.</summary>
        internal FrameworkElement Away;
        internal TextBlock AwayText;

        internal void Touch() => Notify();
        /// <summary>La session a affiché l'écran au moins une fois depuis la dernière connexion.</summary>
        internal bool Up;

        internal void SetState(string state)
        {
            _state = state;
            Notify();
        }

        private void Notify()
        {
            if (HeaderText != null)
            {
                HeaderText.Text = Caption;
            }
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Caption)));
        }

        public event PropertyChangedEventHandler PropertyChanged;
    }

    public partial class VmPanel : UserControl
    {
        private readonly DispatcherTimer _poll = new DispatcherTimer { Interval = TimeSpan.FromSeconds(8) };
        private HvState _state;
        private bool _busy, _reading;
        private const int MaxScreens = 9;
        private readonly ObservableCollection<VmScreen> _screens = new ObservableCollection<VmScreen>();
        private readonly List<VmScreen> _spare = new List<VmScreen>();
        private readonly List<Guid> _resume = new List<Guid>();
        private Guid? _resumePick;
        private bool _side;

        /// <summary>Résumé pour le sous-titre de la page.</summary>
        public event Action<string> Summary;

        public VmPanel()
        {
            InitializeComponent();
            _poll.Tick += (s, e) => _ = Refresh();
            ScreenTabs.ItemsSource = _screens;
        }

        private VmInfo Picked => Vms.SelectedItem as VmInfo;
        private VmSnapshot PickedSnap => SnapList.SelectedItem as VmSnapshot;

        /// <summary>Le panneau devient visible. Les écrans fermés par <see cref="Suspend"/> sont rouverts, jamais d'autres.</summary>
        public void Resume()
        {
            _poll.Start();
            _ = ResumeAsync();
        }

        private async Task ResumeAsync()
        {
            await Refresh();
            var ids = _resume.ToList();
            var pick = _resumePick;
            _resume.Clear();
            _resumePick = null;
            var list = Vms.ItemsSource as List<VmInfo>;
            foreach (var id in ids)
            {
                var vm = list?.FirstOrDefault(v => v.Id == id);
                if (vm != null && !vm.Off && !vm.Saved)
                {
                    Open(vm);
                }
            }
            var back = _screens.FirstOrDefault(t => t.Vm.Id == pick);
            if (back != null)
            {
                ScreenTabs.SelectedItem = back;
            }
            // Vigie a pu être fermée pendant un premier démarrage : le disque qui porte la clé d'hôte ne doit pas rester branché.
            foreach (var v in (Vms.ItemsSource as List<VmInfo>)?.Where(x => x.Running && VmNet.FirstBoot(x.Id)).ToList() ?? new List<VmInfo>())
            {
                _ = WatchFirstBoot(v);
            }
#if DEBUG
            if (!_auto && Environment.GetCommandLineArgs().Contains("--wizard=vm"))
            {
                _auto = true;
                await AutoWizard();
            }
            if (!_auto && Environment.GetCommandLineArgs().FirstOrDefault(a => a.StartsWith("--screen=", StringComparison.Ordinal)) is string sa)
            {
                _auto = true;
                await AutoScreen(sa.Substring(9));
            }
            if (!_auto && Environment.GetCommandLineArgs().FirstOrDefault(a => a.StartsWith("--tune=", StringComparison.Ordinal)) is string tuned)
            {
                _auto = true;
                await AutoTune(tuned.Substring(7));
            }
#endif
        }

#if DEBUG
        private bool _auto;

        /// <summary>Banc d'essai : « --wizard=vm [--wizard-os=id] » ouvre l'assistant, avec ce système, et le parcourt.</summary>
        private async Task AutoWizard()
        {
            ShotMode.Holds++;
            try
            {
                var os = OsCatalog.All.FirstOrDefault(o => o.Id == Environment.GetCommandLineArgs().FirstOrDefault(a => a.StartsWith("--wizard-os=", StringComparison.Ordinal))?.Substring(12));
                await ShowWizard(os);
                if (Wizard.Host.Content is StepWizard w)
                {
                    await w.Autopilot("vm");
                }
            }
            finally
            {
                ShotMode.Holds--;
            }
        }

        /// <summary>
        /// Banc d'essai : « --screen=nom » ouvre l'écran de cette VM puis le fait passer par fenêtre, plein écran, fenêtre et panneau,
        /// en notant chaque étape dans %TEMP%\vigie-screen.log : la session doit rester connectée tout du long.
        /// </summary>
        private async Task AutoScreen(string name)
        {
            var log = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "vigie-screen.log");
            void Note(string m) => System.IO.File.AppendAllText(log, DateTime.Now.ToString("HH:mm:ss ") + m + Environment.NewLine);
            System.IO.File.WriteAllText(log, "");
            VmInfo vm = null;
            for (var i = 0; i < 60 && (vm = (Vms.ItemsSource as List<VmInfo>)?.FirstOrDefault(v => v.Name == name)) == null; i++)
            {
                await Task.Delay(500);
            }
            if (vm == null)
            {
                Note("VM introuvable : " + name);
                return;
            }
            Open(vm);
            var tab = _screens.First(t => t.Vm.Id == vm.Id);
            var n = 0;
            async Task Step(string what, Action act)
            {
                act?.Invoke();
                await Task.Delay(2500);
                var b = System.Windows.Forms.SystemInformation.VirtualScreen;
                using (var bmp = new System.Drawing.Bitmap(b.Width, b.Height))
                {
                    using (var g = System.Drawing.Graphics.FromImage(bmp))
                    {
                        g.CopyFromScreen(b.Left, b.Top, 0, 0, bmp.Size);
                    }
                    bmp.Save(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "vigie-screen-" + ++n + ".png"));
                }
                await Task.Delay(2500);
                Note(what + " -> place=" + tab.Console.Place + " state=" + tab.Console.State + " vm=" + (tab.Vm?.Name ?? "fermé"));
            }
            await Step("ouverture", null);
            await Step("détacher", () => tab.Console.Undock(WindowTitle(tab)));
            await Step("plein écran", () => tab.Console.EnterFullScreen(WindowTitle(tab)));
            await Step("sortie plein écran", () => tab.Console.LeaveFullScreen());
            await Step("rattacher", () => tab.Console.Dock());
            await Step("plein écran depuis le panneau", () => tab.Console.EnterFullScreen(WindowTitle(tab)));
            await Step("sortie vers le panneau", () => tab.Console.LeaveFullScreen());
            await Step("détacher puis croix", () => { tab.Console.Undock(WindowTitle(tab)); });
            await Step("croix de la fenêtre", () => System.Windows.Forms.Form.ActiveForm?.Close());
            Note("fin");
        }
#endif

        /// <summary>
        /// Une fenêtre native ne supporte pas d'être sortie de l'arbre visuel, ce que font le changement d'onglet et de page.
        /// Les VM continuent de tourner : seuls les écrans se ferment, et ils reviennent au retour, dans le même ordre.
        /// </summary>
        public void Suspend()
        {
            _poll.Stop();
            var pick = Shown?.Vm.Id;
            // Les écrans détachés vivent dans leur propre fenêtre : ils restent ouverts, seuls ceux du panneau se ferment.
            var docked = _screens.Where(t => t.Console.Place == ConsolePlace.Docked).ToList();
            var ids = docked.Select(t => t.Vm.Id).ToList();
            foreach (var tab in docked)
            {
                CloseTab(tab);
            }
            foreach (var id in ids)
            {
                if (!_resume.Contains(id))
                {
                    _resume.Add(id);
                }
            }
            if (pick != null)
            {
                _resumePick = pick;
            }
        }

        public async Task Refresh()
        {
            if (_busy || _reading)
            {
                return;
            }
            _reading = true;
            // État gardé une fois prêt : le diagnostic complet énumère toutes les fonctionnalités de Windows, trop cher toutes les 8 secondes.
            _state = await HyperV.Ready();
            ShowState();
            if (_state == HvState.Ready)
            {
                VmLoad.Show(Vms.ItemsSource == null);
                try
                {
                    await RefreshList();
                }
                finally
                {
                    VmLoad.Show(false);
                }
            }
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
            if (!ready)
            {
                Summary?.Invoke("Hyper-V non disponible");
            }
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
            if (_busy)
            {
                return;
            }
            var enable = _state == HvState.Disabled;
            var script = enable ? VirtElevation.EnableScript : VirtElevation.GrantScript;
            var intro = enable
                ? "Windows va activer Hyper-V, ce qui peut prendre plusieurs minutes, puis ajouter votre compte au groupe Administrateurs Hyper-V.\n\n"
                : "Windows va ajouter votre compte au groupe Administrateurs Hyper-V.\n\n";
            if (!await Dlg.Confirm(enable ? "Activer Hyper-V" : "Autoriser ce compte",
                    intro + "Ce groupe donne un contrôle total sur les VM et leurs disques, ce qui équivaut en pratique à des droits d'administrateur sur ce poste.\n\nScript exécuté :\n" + script,
                    "Continuer", Risk.Caution))
            {
                return;
            }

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

            if (enable && result == ElevatedResult.RebootRequired)
            {
                HyperV.ActivatedThisRun = true;
            }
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
            VigieOffer(v);
            if (v == null)
            {
                return;
            }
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
            if (v == null)
            {
                SnapList.ItemsSource = null;
                return;
            }
            var keep = PickedSnap?.Id;
            var list = await HyperV.Snapshots(v.Id);
            if (Picked?.Id != v.Id)
            {
                return;
            }
            SnapList.ItemsSource = list;
            SnapList.SelectedItem = list.FirstOrDefault(x => x.Id == keep);
        }

        private void OnSnapPicked(object s, SelectionChangedEventArgs e) => SnapRestoreBtn.IsEnabled = SnapRemoveBtn.IsEnabled = PickedSnap != null;

        /// <summary>Une seule action à la fois : Hyper-V refuse deux opérations simultanées sur une même VM.</summary>
        private async Task Do(Func<Task<bool>> action)
        {
            if (_busy)
            {
                return;
            }
            _busy = true;
            UpdateActions();
            try
            {
                await action();
            }
            catch (ArgumentException ex)
            {
                Toast.Show(ex.Message, ToastKind.Error);
            }
            _busy = false;
            await RefreshList();
            await RefreshSnaps();
        }

        // ---------- Actions ----------

        private async void OnOpen(object s, RoutedEventArgs e)
        {
            var v = Picked;
            if (v == null)
            {
                return;
            }
            if (v.Off || v.Saved)
            {
                await Do(() => HyperV.Start(v));
                v = (Vms.ItemsSource as List<VmInfo>)?.FirstOrDefault(x => x.Id == v.Id);
                if (v == null || v.Off || v.Saved)
                {
                    return;
                }
            }
            Open(v);
        }

        private void OnVmOpen(object s, MouseButtonEventArgs e)
        {
            if (Picked?.Stable == true)
            {
                OnOpen(s, e);
            }
        }

        private async void OnShutdown(object s, RoutedEventArgs e)
        {
            var v = Picked;
            if (v != null)
            {
                await Do(() => HyperV.Shutdown(v));
            }
        }

        private async void OnSave(object s, RoutedEventArgs e)
        {
            var v = Picked;
            if (v == null)
            {
                return;
            }
            CloseScreen(v);
            await Do(() => HyperV.Save(v));
        }

        private async void OnTurnOff(object s, RoutedEventArgs e)
        {
            var v = Picked;
            if (v == null || !await Dlg.Confirm("Couper " + v.Name, "L'alimentation est coupée sans prévenir le système invité : ce qui n'est pas enregistré dans la VM est perdu.", "Couper", Risk.Caution))
            {
                return;
            }
            CloseScreen(v);
            await Do(() => HyperV.TurnOff(v));
        }

        private async void OnRemove(object s, RoutedEventArgs e)
        {
            var v = Picked;
            if (v == null)
            {
                return;
            }
            var typed = await Dlg.Prompt("Supprimer " + v.Name,
                "La VM et ses instantanés seront retirés de Hyper-V. Ses disques virtuels restent sur le disque. Saisissez son nom pour confirmer.");
            if (typed == null)
            {
                return;
            }
            if (typed.Trim() != v.Name)
            {
                Toast.Show("Nom différent : rien n'a été supprimé.", ToastKind.Warn);
                return;
            }
            CloseScreen(v);
            if (VmNet.FirstBoot(v.Id))
            {
                await CloudVm.Forget(v.Id);
            }
            await Do(() => HyperV.Remove(v));
            if ((Vms.ItemsSource as List<VmInfo>)?.All(x => x.Id != v.Id) == true)
            {
                VmKeys.Forget(v.Id);
            }
        }

        private async void OnSnapCreate(object s, RoutedEventArgs e)
        {
            var v = Picked;
            if (v == null)
            {
                return;
            }
            var label = await Dlg.Prompt("Créer un instantané", "Nom de l'instantané", "Avant modification");
            if (label != null)
            {
                await Do(() => HyperV.CreateSnapshot(v, label.Trim()));
            }
        }

        private async void OnSnapRestore(object s, RoutedEventArgs e)
        {
            var v = Picked;
            var x = PickedSnap;
            if (v == null || x == null || !await Dlg.Confirm("Restaurer " + x.Name, "La VM revient à cet instantané. Tout ce qui a été fait depuis, sans autre instantané, est perdu.", "Restaurer", Risk.Danger))
            {
                return;
            }
            var reopen = _screens.Any(t => t.Vm.Id == v.Id);
            CloseScreen(v); // la restauration coupe la session de toute façon
            await Do(() => HyperV.RestoreSnapshot(v, x));
            var now = (Vms.ItemsSource as List<VmInfo>)?.FirstOrDefault(i => i.Id == v.Id);
            if (reopen && now?.Running == true)
            {
                Open(now);
            }
        }

        private async void OnSnapRemove(object s, RoutedEventArgs e)
        {
            var v = Picked;
            var x = PickedSnap;
            if (v == null || x == null || !await Dlg.Confirm("Supprimer " + x.Name, "L'état enregistré dans cet instantané ne pourra plus être restauré. L'état actuel de la VM ne change pas.", "Supprimer", Risk.Caution))
            {
                return;
            }
            await Do(() => HyperV.RemoveSnapshot(v, x));
        }

        // ---------- Création ----------

        private void OnNew(object s, RoutedEventArgs e) => _ = ShowWizard(null);

        /// <summary>Ouvre l'assistant, avec le système choisi dans le Hangar s'il y en a un.</summary>
        public async Task ShowWizard(OsEntry os)
        {
            // Les écrans restent connectés derrière l'assistant : ils réapparaissent à sa fermeture.
            Packages.Visibility = Visibility.Collapsed;
            Tuning.Visibility = Visibility.Collapsed;
            Wizard.Visibility = Visibility.Visible;
            ShowScreens();
            await Wizard.Prepare(((Vms.ItemsSource as List<VmInfo>) ?? new List<VmInfo>()).Select(v => v.Name));
            if (os != null)
            {
                Wizard.Pick(os);
            }
        }

        /// <summary>L'écran de cette VM s'ouvrira au prochain <see cref="Resume"/>, en plus de ceux déjà ouverts, et sera affiché.</summary>
        public void ShowNext(Guid id)
        {
            if (!_resume.Contains(id))
            {
                _resume.Add(id);
            }
            _resumePick = id;
        }

        private void HideWizard()
        {
            Wizard.Visibility = Visibility.Collapsed;
            ShowScreens();
        }

        private void OnWizardClosed() => HideWizard();

        private async void OnWizardCreated(Guid id)
        {
            HideWizard();
            await RefreshList();
            var vm = (Vms.ItemsSource as List<VmInfo>)?.FirstOrDefault(v => v.Id == id);
            if (vm == null)
            {
                return;
            }
            Vms.SelectedItem = vm;
            // L'assistant l'a déjà démarrée : elle n'est relancée que si elle s'est arrêtée depuis.
            if (vm.Off)
            {
                await Do(() => HyperV.Start(vm));
            }
            vm = (Vms.ItemsSource as List<VmInfo>)?.FirstOrDefault(v => v.Id == id);
            if (vm != null && !vm.Off && !vm.Saved)
            {
                Open(vm);
                if (VmNet.FirstBoot(id))
                {
                    _ = WatchFirstBoot(vm);
                }
            }
            else
            {
                Toast.Show("La VM est créée mais n'a pas démarré, voir la Boîte noire.", ToastKind.Error);
            }
        }

        private async Task WatchFirstBoot(VmInfo v)
        {
            var ready = await CloudVm.Finish(v.Id, CloudVm.WaitSeconds);
            if (ready)
            {
                Toast.Show(v.Name + " est prête : Paquets s'y connecte sans mot de passe.", ToastKind.Success);
            }
            else if (VmNet.FirstBoot(v.Id) && !CloudVm.Watching(v.Id))
            {
                Toast.Show(v.Name + " n'a pas répondu en SSH. Sur un commutateur externe, Vigie peut ne pas trouver son adresse. Réessayez avec Paquets.", ToastKind.Warn);
            }
        }

        // ---------- Paquets ----------

        private async void OnPackages(object s, RoutedEventArgs e)
        {
            var v = Picked;
            if (v == null)
            {
                return;
            }
            var user = VmNet.SshUser(v.Id);
            if (string.IsNullOrEmpty(user) && (user = await AskAccount(v)) == null)
            {
                return;
            }
            await ShowPackages(v, user);
        }

        private async Task<string> AskAccount(VmInfo v)
        {
            var typed = await Dlg.Prompt("Paquets de " + v.Name, "Compte SSH de la VM, connexion par clé uniquement", VmNet.SshUser(v.Id) ?? "");
            if (typed == null)
            {
                return null;
            }
            if (!DockerProbe.IsValidUser(typed.Trim()))
            {
                Toast.Show("Compte refusé : lettres, chiffres, point, tiret et souligné.", ToastKind.Error);
                return null;
            }
            VmNet.VmEntry(v.Id).SshUser = typed.Trim();
            VmNet.Save();
            return typed.Trim();
        }

        private async Task ShowPackages(VmInfo v, string user)
        {
            var net = await VmNet.Read();
            var ip = net.Nics.FirstOrDefault(n => n.Vm == v.Id && n.Ip != null)?.Ip;
            if (ip == null)
            {
                Toast.Show("Aucune adresse connue pour cette VM : vérifiez qu'elle est reliée à un réseau.", ToastKind.Warn);
                return;
            }
            if (VmNet.FirstBoot(v.Id) && !await CloudVm.Finish(v.Id, 0))
            {
                Toast.Show(v.Name + " termine son premier démarrage.", ToastKind.Info);
                return;
            }
            Wizard.Visibility = Visibility.Collapsed;
            Tuning.Visibility = Visibility.Collapsed;
            Packages.BeforeChange = () => Snapshot(v);
            Packages.Visibility = Visibility.Visible;
            ShowScreens();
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
            if (v == null)
            {
                return;
            }
            var user = await AskAccount(v);
            if (user != null)
            {
                await ShowPackages(v, user);
            }
        }

        private void OnPackagesClosed()
        {
            Packages.Visibility = Visibility.Collapsed;
            ShowScreens();
        }

        // ---------- Écrans ----------

        private VmScreen Shown => ScreenTabs.SelectedItem as VmScreen;

        /// <summary>Ouvre l'écran de cette VM dans un nouvel onglet, ou affiche celui déjà ouvert : une console Hyper-V par VM.</summary>
        private void Open(VmInfo vm)
        {
            Wizard.Visibility = Packages.Visibility = Tuning.Visibility = Visibility.Collapsed;
            var tab = _screens.FirstOrDefault(t => t.Vm.Id == vm.Id);
            if (tab == null)
            {
                if (_screens.Count >= MaxScreens)
                {
                    Toast.Show("Déjà " + MaxScreens + " écrans ouverts : fermez-en un pour afficher " + vm.Name + ".", ToastKind.Warn);
                    ShowScreens();
                    return;
                }
                tab = Lease();
                tab.Vm = vm;
                _screens.Add(tab);
            }
            ScreenTabs.SelectedItem = tab;
            Arrange();
            ShowScreens();
            // Pas encore chargé : Loaded fera la connexion.
            if (tab.Console.IsLoaded)
            {
                ConnectScreen(tab);
            }
        }

        /// <summary>Une case libre de la réserve, ou une nouvelle. Elle entre une fois pour toutes dans la grille des écrans.</summary>
        private VmScreen Lease()
        {
            if (_spare.Count > 0)
            {
                var reused = _spare[_spare.Count - 1];
                _spare.RemoveAt(_spare.Count - 1);
                return reused;
            }

            var tab = new VmScreen { Console = new VmConsole() };
            tab.Console.StateChanged += (st, reason) => OnScreenState(tab, st, reason);
            tab.Console.Fatal += code => Journal.Note("Écran de " + (tab.Vm?.Name ?? "VM") + " : erreur " + code, null, JournalLevel.Error);
            // Un écran détaché garde sa session pendant que le panneau est caché : le retour du panneau ne la relance pas.
            tab.Console.Loaded += (s, e) =>
            {
                if (tab.Vm != null && tab.Console.Place == ConsolePlace.Docked)
                {
                    ConnectScreen(tab);
                }
            };
            tab.Console.PlaceChanged += () => OnPlace(tab);
            tab.Console.DockRequested += () => OnDockRequested(tab);
            tab.Console.CtrlAltDelRequested += async () =>
            {
                if (tab.Vm is VmInfo v)
                {
                    await HyperV.CtrlAltDel(v);
                }
            };
            tab.Console.Activated += () => Dispatcher.BeginInvoke(new Action(() =>
            {
                if (_side && tab.Vm != null && Shown != tab)
                {
                    ScreenTabs.SelectedItem = tab;
                }
            }));

            tab.HeaderText = new TextBlock { Style = (Style)FindResource("T.Body"), FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
            tab.Header = new Border { Padding = new Thickness(8, 3, 8, 4), Background = Brushes.Transparent, Cursor = Cursors.Hand, Child = tab.HeaderText, ToolTip = "Choisir cet écran" };
            tab.Header.MouseLeftButtonDown += (s, e) =>
            {
                if (tab.Vm != null)
                {
                    ScreenTabs.SelectedItem = tab;
                }
            };

            var body = new Grid();
            body.Children.Add(new TextBlock { Text = "L'écran de la VM revient à la fermeture de ce panneau.", Style = (Style)FindResource("T.Sub"), Margin = new Thickness(4, 8, 0, 0), TextWrapping = TextWrapping.Wrap });
            body.Children.Add(tab.Console);
            body.Children.Add(tab.Away = AwayCard(tab));
            var dock = new DockPanel();
            DockPanel.SetDock(tab.Header, Dock.Top);
            dock.Children.Add(tab.Header);
            dock.Children.Add(body);

            tab.Slot = new Border { Child = dock, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(4), Visibility = Visibility.Collapsed };
            ScreenHost.Children.Add(tab.Slot);
            return tab;
        }

        private void ConnectScreen(VmScreen tab)
        {
            var vm = tab.Vm;
            tab.Up = false;
            RestoreSessionSize(tab);
            try
            {
                tab.Console.Connect(vm.Id, _enhancedVms.Contains(vm.Id));
            }
            catch (Exception ex) when (ex is COMException || ex is TargetInvocationException || ex is InvalidCastException || ex is System.Windows.Forms.AxHost.InvalidActiveXStateException)
            {
                Journal.Note("Écran intégré indisponible", ex.ToString(), JournalLevel.Error);
                Toast.Show("Écran intégré indisponible : ouverture de VMConnect.", ToastKind.Warn);
                CloseTab(tab);
                HyperV.OpenExternal(vm);
            }
        }

        private void OnScreenState(VmScreen tab, ConsoleState st, int reason)
        {
            if (tab.Vm == null)
            {
                return;
            }
            if (st == ConsoleState.Connecting)
            {
                tab.SetState(" (connexion…)");
                return;
            }
            if (st == ConsoleState.Connected)
            {
                tab.Up = true;
                tab.SetState(tab.Console.Enhanced ? " (presse-papiers partagé)" : "");
                return;
            }
            // Vm encore posée : personne n'a demandé la fermeture, elle vient de la VM ou du service.
            if (st != ConsoleState.Idle)
            {
                return;
            }
            if (tab.Console.Enhanced && !tab.Up)
            {
                // L'invité a refusé la session améliorée avant de s'afficher : retour à la console de base.
                Journal.Note("Session améliorée refusée par " + tab.Vm.Name, "Raison RDP : " + reason, JournalLevel.Warning);
                Toast.Show("Session améliorée refusée par " + tab.Vm.Name + " : retour à la console de base. « Coller dans la VM » reste disponible.", ToastKind.Warn);
                _enhancedVms.Remove(tab.Vm.Id);
                ConnectScreen(tab);
                return;
            }
            Journal.Note("Écran de " + tab.Vm.Name + " fermé", "Raison RDP : " + reason, JournalLevel.Warning);
            Toast.Show("La connexion à l'écran de " + tab.Vm.Name + " s'est fermée.", ToastKind.Warn);
            CloseTab(tab);
            _ = Refresh();
        }

        /// <summary>Ferme l'écran : la session RDP est coupée, la case et son contrôle retournent en réserve.</summary>
        private void CloseTab(VmScreen tab)
        {
            if (tab.Vm == null)
            {
                return;
            }
            var index = _screens.IndexOf(tab);
            tab.Console.Dock(); // la fenêtre se ferme, le cadre revient dans sa case pour le prochain écran
            tab.Vm = null;
            tab.Slot.Visibility = Visibility.Collapsed;
            _screens.Remove(tab);
            tab.Console.Disconnect();
            _spare.Add(tab);
            if (_screens.Count > 0 && Shown == null)
            {
                ScreenTabs.SelectedIndex = Math.Min(index, _screens.Count - 1);
            }
            Arrange();
            ShowScreens();
        }

        /// <summary>Ferme l'écran de cette VM s'il est ouvert, ou tous les écrans sans argument.</summary>
        private void CloseScreen(VmInfo only = null)
        {
            if (only == null)
            {
                CloseAll();
                return;
            }
            var tab = _screens.FirstOrDefault(t => t.Vm.Id == only.Id);
            if (tab != null)
            {
                CloseTab(tab);
            }
        }

        private void CloseAll()
        {
            foreach (var tab in _screens.ToList())
            {
                CloseTab(tab);
            }
        }

        /// <summary>
        /// Un seul écran à la fois, ou tous en mosaïque. Les cases ne changent jamais de parent : seules leur place dans la grille
        /// et leur visibilité bougent, ce que la fenêtre native de chaque écran supporte.
        /// </summary>
        private void Arrange()
        {
            var shown = Shown;
            // La mosaïque ne range que les écrans restés dans le panneau ; un écran détaché n'y montre son encart que seul.
            var docked = _screens.Where(t => t.Console.Place == ConsolePlace.Docked).ToList();
            var n = docked.Count;
            var side = _side && n > 1;
            var cols = side ? (int)Math.Ceiling(Math.Sqrt(n)) : 1;
            var rows = side ? (n + cols - 1) / cols : 1;
            ScreenHost.ColumnDefinitions.Clear();
            ScreenHost.RowDefinitions.Clear();
            for (var c = 0; c < cols; c++)
            {
                ScreenHost.ColumnDefinitions.Add(new ColumnDefinition());
            }
            for (var r = 0; r < rows; r++)
            {
                ScreenHost.RowDefinitions.Add(new RowDefinition());
            }

            var accent = (Brush)FindResource("B.Accent");
            foreach (var tab in _screens)
            {
                var i = docked.IndexOf(tab);
                var away = i < 0;
                var tiled = side && !away;
                Grid.SetColumn(tab.Slot, tiled ? i % cols : 0);
                Grid.SetRow(tab.Slot, tiled ? i / cols : 0);
                tab.Slot.Visibility = tiled || (!side && tab == shown) ? Visibility.Visible : Visibility.Collapsed;
                tab.Slot.Margin = tiled ? new Thickness(3) : new Thickness(0);
                tab.Slot.BorderBrush = tiled && tab == shown ? accent : Brushes.Transparent;
                tab.Header.Visibility = tiled ? Visibility.Visible : Visibility.Collapsed;
                tab.Away.Visibility = away ? Visibility.Visible : Visibility.Collapsed;
                tab.Console.Active = tab == shown;
            }
            SideBtn.Content = _side ? "Un seul écran" : "Côte à côte";
            SideBtn.IsEnabled = n > 1 || _side;
            DetachBtn.Content = shown != null && shown.Console.Place != ConsolePlace.Docked ? "Rattacher" : "Détacher";
        }

        /// <summary>Le volet des écrans, ou l'invite vide, sauf quand l'assistant, les paquets ou les réglages occupent la place.</summary>
        private void ShowScreens()
        {
            var busy = Wizard.Visibility == Visibility.Visible || Packages.Visibility == Visibility.Visible || Tuning.Visibility == Visibility.Visible;
            ScreenPane.Visibility = !busy && _screens.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            ScreenEmpty.Visibility = !busy && _screens.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        private void OnScreenPicked(object s, SelectionChangedEventArgs e)
        {
            Arrange();
            ShowClipboardMode();
            if (Shown is VmScreen tab)
            {
                Dispatcher.BeginInvoke(new Action(() => tab.Console.TakeKeyboard()), DispatcherPriority.Input);
            }
        }

        private void OnSideBySide(object s, RoutedEventArgs e)
        {
            _side = !_side;
            Arrange();
        }

        private void OnCloseScreenTab(object s, RoutedEventArgs e)
        {
            if (((FrameworkElement)s).DataContext is VmScreen tab)
            {
                CloseTab(tab);
            }
        }

        private void OnCloseScreen(object s, RoutedEventArgs e)
        {
            if (Shown is VmScreen tab)
            {
                CloseTab(tab);
            }
        }

        private async void OnCtrlAltDel(object s, RoutedEventArgs e)
        {
            if (Shown?.Vm is VmInfo vm)
            {
                await HyperV.CtrlAltDel(vm);
            }
        }

        // ---------- Fenêtre détachée et plein écran ----------

        private static string WindowTitle(VmScreen tab) => (tab.Vm?.Name ?? "VM") + " — Vigie";

        private FrameworkElement AwayCard(VmScreen tab)
        {
            tab.AwayText = new TextBlock { Style = (Style)FindResource("T.Sub"), TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center, Margin = new Thickness(0, 10, 0, 12) };
            var show = new Button { Content = "Montrer la fenêtre", Style = (Style)FindResource("Btn"), Margin = new Thickness(0, 0, 8, 0) };
            show.Click += (s, e) =>
            {
                if (tab.Vm != null)
                {
                    tab.Console.Undock(WindowTitle(tab));
                }
            };
            var back = new Button { Content = "Rattacher ici", Style = (Style)FindResource("Btn") };
            back.Click += (s, e) => tab.Console.Dock();
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center };
            buttons.Children.Add(show);
            buttons.Children.Add(back);
            var card = new StackPanel { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center, MaxWidth = 420 };
            card.Children.Add(new TextBlock { Text = "", Style = (Style)FindResource("T.Icon"), FontSize = 30, HorizontalAlignment = HorizontalAlignment.Center, Foreground = (Brush)FindResource("B.Dim") });
            card.Children.Add(tab.AwayText);
            card.Children.Add(buttons);
            // Le fond plein masque le texte posé sous l'écran.
            return new Border { Background = (Brush)FindResource("B.Bg"), Child = card, Visibility = Visibility.Collapsed };
        }

        private void OnPlace(VmScreen tab)
        {
            tab.Touch();
            if (tab.AwayText != null)
            {
                tab.AwayText.Text = "L'écran de " + tab.Vm?.Name + (tab.Console.Place == ConsolePlace.FullScreen ? " est en plein écran." : " est dans sa propre fenêtre.")
                                    + " La session continue, même en changeant de page.";
            }
            Arrange();
        }

        /// <summary>
        /// La croix ou « Rattacher à Vigie » de la fenêtre. Si le panneau est caché, sa case ne peut pas accueillir l'écran :
        /// on le ferme et il rouvrira au retour sur la page, comme les autres.
        /// </summary>
        private void OnDockRequested(VmScreen tab)
        {
            if (tab.Vm == null)
            {
                tab.Console.Dock();
                return;
            }
            if (IsLoaded && IsVisible)
            {
                tab.Console.Dock();
                ScreenTabs.SelectedItem = tab;
                return;
            }
            var vm = tab.Vm;
            CloseTab(tab);
            ShowNext(vm.Id);
            Toast.Show("L'écran de " + vm.Name + " revient dans Vigie au retour sur la page des machines virtuelles.", ToastKind.Info);
        }

        private void OnDetach(object s, RoutedEventArgs e)
        {
            if (!(Shown is VmScreen tab) || tab.Vm == null)
            {
                return;
            }
            if (tab.Console.Place == ConsolePlace.Docked)
            {
                tab.Console.Undock(WindowTitle(tab));
            }
            else
            {
                tab.Console.Dock();
            }
        }

        private void OnFullScreen(object s, RoutedEventArgs e)
        {
            if (Shown is VmScreen tab && tab.Vm != null)
            {
                tab.Console.EnterFullScreen(WindowTitle(tab));
            }
        }

        // ---------- Presse-papiers ----------

        /// <summary>Choix gardé jusqu'à la fermeture de Vigie : la session améliorée n'est jamais ouverte sans qu'on l'ait demandée.</summary>
        private readonly HashSet<Guid> _enhancedVms = new HashSet<Guid>();

        private void ShowClipboardMode()
        {
            var vm = Shown?.Vm;
            EnhancedBtn.Content = vm != null && _enhancedVms.Contains(vm.Id) ? "Console de base" : "Presse-papiers partagé";
            var kb = vm == null ? null : KeyboardOf(vm.Id);
            PasteBtn.Content = kb == null ? "Coller dans la VM" : "Coller · " + KeyboardName(kb.Value);
        }

        /// <summary>Clavier de l'invité retenu pour cette VM, à la création ou au premier collage ; null tant qu'il n'est pas connu.</summary>
        private static GuestKeyboard? KeyboardOf(Guid vm) =>
            VmNet.Store.Vms.TryGetValue(vm.ToString(), out var v) && Enum.TryParse<GuestKeyboard>(v.Keyboard, out var k) ? k : (GuestKeyboard?)null;

        private static string KeyboardName(GuestKeyboard k) => k == GuestKeyboard.UsQwerty ? "QWERTY US" : VmClipboard.HostName();

        /// <summary>Les codes envoyés sont des positions de touches : sans le clavier de l'invité, le texte arriverait déformé.</summary>
        private void AskKeyboard(VmInfo vm, bool thenPaste)
        {
            var menu = new ContextMenu { PlacementTarget = PasteBtn, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
            menu.Items.Add(new MenuItem { Header = "Clavier de " + vm.Name + " :", IsEnabled = false });
            var current = KeyboardOf(vm.Id);
            foreach (var k in new[] { GuestKeyboard.Host, GuestKeyboard.UsQwerty })
            {
                var item = new MenuItem
                {
                    Header = k == GuestKeyboard.UsQwerty ? "QWERTY US (images cloud non réglées)" : VmClipboard.HostName() + " (comme cet ordinateur)",
                    IsCheckable = true,
                    IsChecked = current == k,
                };
                item.Click += (s, e) =>
                {
                    VmNet.VmEntry(vm.Id).Keyboard = k.ToString();
                    VmNet.Save();
                    ShowClipboardMode();
                    if (thenPaste)
                    {
                        PasteTo(vm);
                    }
                };
                menu.Items.Add(item);
            }
            menu.IsOpen = true;
        }

        private void OnPasteKeyboard(object s, MouseButtonEventArgs e)
        {
            e.Handled = true;
            if (Shown?.Vm is VmInfo vm)
            {
                AskKeyboard(vm, false);
            }
        }

        private async void OnEnhanced(object s, RoutedEventArgs e)
        {
            var tab = Shown;
            var vm = tab?.Vm;
            if (vm == null)
            {
                return;
            }
            if (_enhancedVms.Remove(vm.Id))
            {
                ShowClipboardMode();
                ConnectScreen(tab);
                return;
            }

            EnhancedBtn.IsEnabled = false;
            try
            {
                var st = await VmClipboard.Enhanced(vm.Id);
                if (st == EnhancedState.HostOff)
                {
                    if (!await Dlg.Confirm("Session améliorée", "Elle est désactivée sur cet ordinateur. L'activer pour toutes les VM ?\n\n" +
                                           "Chaque VM la propose ensuite seulement si son système la gère.", "Activer"))
                    {
                        return;
                    }
                    if (!await VmClipboard.EnableOnHost())
                    {
                        Toast.Show("Activation impossible, voir la Boîte noire.", ToastKind.Error);
                        return;
                    }
                    st = await VmClipboard.Enhanced(vm.Id);
                }
                if (tab.Vm?.Id != vm.Id)
                {
                    return; // onglet fermé ou réutilisé pendant l'attente
                }
                switch (st)
                {
                    case EnhancedState.Available:
                    case EnhancedState.Unknown: // lecture WMI ratée : on tente, un refus ramène à la console de base
                        _enhancedVms.Add(vm.Id);
                        ShowClipboardMode();
                        ConnectScreen(tab);
                        break;
                    case EnhancedState.NotReady:
                        Toast.Show(vm.Name + " gère la session améliorée mais ne l'offre pas encore : attendez la fin du démarrage. Sous Linux, vérifiez le service xrdp.", ToastKind.Warn);
                        break;
                    default:
                        Toast.Show(vm.Name + " ne gère pas la session améliorée (Windows avec services d'intégration, ou Linux avec xrdp sur hv_sock). « Coller dans la VM » marche quand même.", ToastKind.Warn);
                        break;
                }
            }
            finally
            {
                EnhancedBtn.IsEnabled = true;
            }
        }

        private void OnPasteToVm(object s, RoutedEventArgs e)
        {
            var vm = Shown?.Vm;
            if (vm == null)
            {
                return;
            }
            if (KeyboardOf(vm.Id) == null)
            {
                AskKeyboard(vm, true);
            }
            else
            {
                PasteTo(vm);
            }
        }

        private async void PasteTo(VmInfo vm)
        {
            var guest = KeyboardOf(vm.Id) ?? GuestKeyboard.Host;
            string text;
            try
            {
                text = Clipboard.ContainsText() ? Clipboard.GetText() : null;
            }
            catch (COMException)
            {
                text = null;
            }
            if (string.IsNullOrEmpty(text))
            {
                Toast.Show("Le presse-papiers de cet ordinateur ne contient pas de texte.", ToastKind.Info);
                return;
            }
            if (text.Length > VmClipboard.MaxChars)
            {
                Toast.Show("Texte trop long pour être tapé (" + text.Length + " caractères, " + VmClipboard.MaxChars + " au plus). Passez par la session améliorée ou le réseau.", ToastKind.Warn);
                return;
            }

            var keys = VmClipboard.Translate(text, guest);
            var lines = text.Replace("\r\n", "\n").Replace('\r', '\n').TrimEnd('\n').Count(c => c == '\n') + 1;
            // Dans un terminal, chaque retour à la ligne lance une commande : on montre ce qui va partir.
            if (lines > 1 || keys.Skipped > 0)
            {
                var preview = text.Length > 300 ? text.Substring(0, 300) + "…" : text;
                var msg = (lines > 1 ? lines + " lignes seront tapées dans " + vm.Name + " : dans un terminal, chaque retour à la ligne valide une commande.\n" : "")
                        + (keys.Skipped > 0 ? keys.Skipped + " caractère(s) absent(s) du clavier " + KeyboardName(guest) + " seront ignorés.\n"
                        + "Texte déformé dans la VM ? Clic droit sur le bouton pour changer de clavier.\n" : "")
                        + "\n" + preview;
                if (!await Dlg.Confirm("Coller dans la VM", msg, "Taper"))
                {
                    return;
                }
            }
            if (keys.Strokes.Count == 0)
            {
                return;
            }

            PasteBtn.IsEnabled = false;
            try
            {
                var sent = await VmClipboard.Type(vm.Id, keys);
                Journal.Note("Texte tapé dans " + vm.Name, sent + " caractères", JournalLevel.Success);
                if (sent > 200)
                {
                    Toast.Show(sent + " caractères tapés dans " + vm.Name + ".", ToastKind.Success);
                }
            }
            catch (Exception ex) when (ex is InvalidOperationException || ex is System.Management.ManagementException || ex is COMException || ex is UnauthorizedAccessException)
            {
                Journal.Note("Frappe dans " + vm.Name + " impossible", ex.ToString(), JournalLevel.Error);
                Toast.Show("Frappe impossible : " + ex.Message, ToastKind.Error);
            }
            finally
            {
                PasteBtn.IsEnabled = true;
            }
        }
    }
}

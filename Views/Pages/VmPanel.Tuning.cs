using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using Vigie.Core;
using Vigie.Core.Virt;
using Vigie.Visual;

namespace Vigie.Views.Pages
{
    /// <summary>Réglages d'une VM (processeur, mémoire, écran) et résolution de l'écran ouvert.</summary>
    public partial class VmPanel
    {
        /// <summary>Taille choisie pour la session améliorée de chaque VM ; absente, la session suit la taille du panneau.</summary>
        private readonly Dictionary<Guid, ScreenSize> _sessionSizes = new Dictionary<Guid, ScreenSize>();

#if DEBUG
        /// <summary>Banc d'essai : « --tune=nom » capture l'écran de cette VM en marche, puis son panneau Réglages, sans rien appliquer.</summary>
        private async Task AutoTune(string name)
        {
            List<VmInfo> machines;
            VmInfo machine = null;

            ShotMode.Holds++;
            try
            {
                // La première lecture peut être encore en cours.
                for (int attempt = 0; attempt < 60 && machine == null; attempt++)
                {
                    await Task.Delay(500);
                    machines = Vms.ItemsSource as List<VmInfo>;
                    if (machines != null)
                    {
                        machine = machines.FirstOrDefault(candidate => candidate.Name == name);
                    }
                }
                if (machine == null)
                {
                    return;
                }
                Vms.SelectedItem = machine;
                if (machine.Running)
                {
                    Open(machine);
                    await Task.Delay(6000);
                    ShotMode.Capture("vm-ecran");
                }
                await ShowSettings(machine);
                await Task.Delay(500);
                ShotMode.Capture("vm-reglages");
                Tuning.PreviewChange();
                await Task.Delay(500);
                ShotMode.Capture("vm-reglages-modifies");
            }
            finally
            {
                ShotMode.Holds--;
            }
        }
#endif

        // ---------- Panneau Réglages ----------

        private void OnTune(object sender, RoutedEventArgs arguments)
        {
            if (Picked != null)
            {
                _ = ShowSettings(Picked);
            }
        }

        private async Task ShowSettings(VmInfo machine)
        {
            Wizard.Visibility = Visibility.Collapsed;
            Packages.Visibility = Visibility.Collapsed;
            Tuning.ApplyChange = ApplySettings;
            Tuning.Visibility = Visibility.Visible;
            ShowScreens();
            await Tuning.Open(machine);
        }

        private void OnTuningClosed()
        {
            Tuning.Visibility = Visibility.Collapsed;
            ShowScreens();
        }

        /// <summary>
        /// Applique à chaud, ou après accord en redémarrant la VM. Son écran se ferme avant l'arrêt et revient une fois la VM repartie.
        /// </summary>
        private async Task<bool> ApplySettings(VmRes current, VmRes wanted)
        {
            TuningOutcome outcome = TuningOutcome.Refused;
            List<string> reasons = VmTuning.NeedsStop(current, wanted);
            bool restart = current.Running && reasons.Count > 0;
            bool reopenScreen;
            bool wasRun = false;
            VmInfo machine;

            if (!Wsl.WritesAllowed)
            {
                Toast.Show("Mode Fantôme actif : Vigie ne modifie rien, cette action est désactivée.", ToastKind.Warn);
                return false;
            }
            if (restart && !await Dlg.Confirm("Redémarrer " + current.Name,
                    "Hyper-V demande une VM arrêtée pour : " + string.Join(", ", reasons) + ".\n\n"
                    + "Vigie va demander au système invité de s'éteindre, appliquer les réglages puis redémarrer la VM. Enregistrez d'abord votre travail dans la VM.",
                    "Redémarrer et appliquer", Risk.Caution))
            {
                return false;
            }
            if (_busy)
            {
                Toast.Show("Une autre action est en cours sur les VM : réessayez dans un instant.", ToastKind.Warn);
                return false;
            }

            reopenScreen = restart && _screens.Any(tab => tab.Vm.Id == current.Id);
            if (reopenScreen)
            {
                CloseScreen(new VmInfo { Id = current.Id, Name = current.Name });
            }
            await Do(async () =>
            {
                wasRun = true;
                outcome = await VmTuning.Apply(current, wanted, restart);
                return outcome == TuningOutcome.Applied;
            });
            if (!wasRun)
            {
                return false;
            }

            ShowOutcome(outcome, current.Name);
            machine = FindMachine(current.Id);
            if (reopenScreen && machine != null && machine.Running)
            {
                Open(machine);
            }
            return outcome == TuningOutcome.Applied;
        }

        private static void ShowOutcome(TuningOutcome outcome, string name)
        {
            switch (outcome)
            {
                case TuningOutcome.Applied:
                    Toast.Show("Réglages de " + name + " appliqués.", ToastKind.Success);
                    break;
                case TuningOutcome.NotStopped:
                    Toast.Show(name + " ne s'est pas éteinte à temps : rien n'a été modifié. Regardez son écran, elle attend peut-être une réponse.", ToastKind.Error);
                    break;
                case TuningOutcome.RolledBack:
                    Toast.Show(name + " ne démarrait pas avec ces réglages : les anciens ont été remis.", ToastKind.Error);
                    break;
                case TuningOutcome.LeftStopped:
                    Toast.Show(name + " est restée arrêtée : Hyper-V refuse de la démarrer, voir la Boîte noire.", ToastKind.Error);
                    break;
                default:
                    Toast.Show("Hyper-V a refusé le changement, voir la Boîte noire.", ToastKind.Error);
                    break;
            }
        }

        private VmInfo FindMachine(Guid machineId)
        {
            List<VmInfo> machines = Vms.ItemsSource as List<VmInfo>;

            if (machines == null)
            {
                return null;
            }
            return machines.FirstOrDefault(machine => machine.Id == machineId);
        }

        // ---------- Résolution de l'écran choisi ----------

        private void OnResolution(object sender, RoutedEventArgs arguments)
        {
            VmScreen screen = Shown;
            VmInfo machine;
            ContextMenu menu;
            MenuItem allSettings;
            bool isLive;
            string heading;

            if (screen == null || screen.Vm == null)
            {
                return;
            }

            machine = screen.Vm;
            isLive = screen.Console.Enhanced;
            heading = "Redémarre la VM pour changer de résolution :";
            if (isLive)
            {
                heading = "Change tout de suite :";
            }

            menu = new ContextMenu { PlacementTarget = ResolutionBtn, Placement = PlacementMode.Bottom };
            menu.Items.Add(new MenuItem { Header = heading, IsEnabled = false });
            if (isLive)
            {
                AddSizeItem(menu, "Taille du panneau", screen, machine, null);
            }
            foreach (ScreenSize size in VmTuning.CommonSizes)
            {
                AddSizeItem(menu, size.ToString(), screen, machine, size);
            }
            menu.Items.Add(new Separator());
            allSettings = new MenuItem { Header = "Tous les réglages de la VM…" };
            allSettings.Click += (source, click) => _ = ShowSettings(machine);
            menu.Items.Add(allSettings);
            menu.IsOpen = true;
        }

        private void AddSizeItem(ContextMenu menu, string text, VmScreen screen, VmInfo machine, ScreenSize size)
        {
            MenuItem item = new MenuItem { Header = text };

            item.Click += (source, click) => _ = ChangeResolution(screen, machine, size);
            menu.Items.Add(item);
        }

        private async Task ChangeResolution(VmScreen screen, VmInfo machine, ScreenSize size)
        {
            VmRes current;
            VmRes wanted;

            if (screen.Vm == null || screen.Vm.Id != machine.Id)
            {
                return; // onglet fermé ou réutilisé pendant que le menu était ouvert
            }
            if (screen.Console.Enhanced)
            {
                ResizeSession(screen, size);
                return;
            }

            current = (await HostResources.Read(machine.Id)).FirstOrDefault();
            if (current == null)
            {
                Toast.Show("Réglages de " + machine.Name + " illisibles, voir la Boîte noire.", ToastKind.Error);
                return;
            }
            wanted = current.Copy();
            wanted.DisplayMode = VmTuning.DisplaySingle;
            wanted.DisplayWidth = size.Width;
            wanted.DisplayHeight = size.Height;
            if (HostResources.ApplyScript(current, wanted) == HostResources.ApplyScript(current, current))
            {
                Toast.Show(machine.Name + " est déjà réglée sur " + size + ".", ToastKind.Info);
                return;
            }
            await ApplySettings(current, wanted);
        }

        private void ResizeSession(VmScreen screen, ScreenSize size)
        {
            if (size == null)
            {
                _sessionSizes.Remove(screen.Vm.Id);
            }
            else
            {
                _sessionSizes[screen.Vm.Id] = size;
            }
            screen.Console.SessionSize = size;
            // Un invité trop ancien ne sait pas changer de taille en cours de session : il faut alors la rouvrir.
            if (!screen.Console.ResizeSession())
            {
                screen.Console.Reconnect();
            }
        }

        /// <summary>À appeler avant chaque connexion : un écran sorti de la réserve porte encore la taille de la VM précédente.</summary>
        private void RestoreSessionSize(VmScreen screen)
        {
            ScreenSize size;

            _sessionSizes.TryGetValue(screen.Vm.Id, out size);
            screen.Console.SessionSize = size;
        }
    }
}

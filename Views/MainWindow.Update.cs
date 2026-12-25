using System;
using System.ComponentModel;
using System.Windows;
using Vigie.Core;
using Vigie.Core.Updates;
using Vigie.Views.Desktop;
using Vigie.Visual;

namespace Vigie.Views
{
    /// <summary>Notification « Mise à jour disponible » et installation à la demande.</summary>
    public partial class MainWindow
    {
        private Version _notifiedVersion;
        private bool _updateBannerClosed;

        private void OnUpdateChanged()
        {
            UpdateRelease release = UpdateService.Available;
            string detail;

            if (release == null)
            {
                ShowUpdateBanner();
                return;
            }
            // Une même version n'est annoncée qu'une fois : la recherche suivante ne rouvre pas ce que l'utilisateur a masqué.
            if (release.Version.Equals(_notifiedVersion))
            {
                return;
            }
            _notifiedVersion = release.Version;
            _updateBannerClosed = false;
            detail = "Vigie " + release.DisplayVersion + " remplace la version " + VersionVigie.Texte + ".";
            UpdateDetail.Text = detail;
            ShowUpdateBanner();
            _desktop.Notify(DesktopShell.UpdateNotice, "Mise à jour disponible", detail, null, "Mettre à jour", BeginUpdate);
            _desktop.PulseBell(true);
            if (Nav.Desktop)
            {
                Toast.Show("Mise à jour disponible : Vigie " + release.DisplayVersion, ToastKind.Info);
            }
        }

        private void ShowUpdateBanner()
        {
            bool wanted = UpdateService.Available != null && !_updateBannerClosed && !Nav.Desktop;

            if (wanted)
            {
                UpdateBanner.Visibility = Visibility.Visible;
            }
            else
            {
                UpdateBanner.Visibility = Visibility.Collapsed;
            }
            Pulse.Set(UpdateSignal, wanted && !UpdateService.Installing);
        }

        private void OnUpdateBannerClose(object sender, RoutedEventArgs arguments)
        {
            _updateBannerClosed = true;
            ShowUpdateBanner();
        }

        private void OnUpdate(object sender, RoutedEventArgs arguments)
        {
            BeginUpdate();
        }

        /// <summary>Confirme, installe puis redémarre Vigie sur la même page.</summary>
        internal async void BeginUpdate()
        {
            UpdateRelease release = UpdateService.Available;
            string question = "Vigie télécharge la nouvelle version, contrôle son empreinte et sa signature, puis redémarre."
                + "\n\nLes sessions et les actions en cours dans Vigie seront interrompues.";

            if (release == null || UpdateService.Installing)
            {
                return;
            }
            if (!UpdateInstaller.CanReplaceExecutable)
            {
                await OfferElevation();
                return;
            }
            if (!await Dlg.Confirm("Installer Vigie " + release.DisplayVersion, question, "Mettre à jour", Risk.Caution) || HasOpenTerminal() || UpdateService.Installing)
            {
                return;
            }
            await InstallUpdate(release);
        }

        private async System.Threading.Tasks.Task InstallUpdate(UpdateRelease release)
        {
            UpdateAction.IsEnabled = false;
            Toast.Show("Téléchargement de Vigie " + release.DisplayVersion + "…", ToastKind.Info);
            try
            {
                await UpdateService.Install(ReportDownload);
                UpdateInstaller.StartNewVersion(Nav.CurrentId);
                Application.Current.Shutdown();
            }
            catch (UpdateException exception)
            {
                ShowUpdateFailure(exception.Message);
            }
            catch (Win32Exception exception)
            {
                ShowUpdateFailure("La nouvelle version est en place, mais n'a pas pu démarrer : " + exception.Message + " Fermez puis rouvrez Vigie.");
            }
        }

        /// <summary>Sans droit d'écriture à côté de Vigie.exe (Program Files), seule une instance élevée peut le remplacer.</summary>
        private async System.Threading.Tasks.Task OfferElevation()
        {
            if (Elevation.IsAdmin)
            {
                Toast.Show("Le dossier de Vigie refuse l'écriture : mise à jour impossible.", ToastKind.Error);
                return;
            }
            if (await Dlg.Confirm("Droits administrateur nécessaires", "Le dossier de Vigie n'est modifiable que par un administrateur."
                + "\n\nVigie redémarre avec ces droits, puis propose de nouveau la mise à jour.", "Redémarrer en administrateur", Risk.Caution))
            {
                Elevate();
            }
        }

        private static bool HasOpenTerminal()
        {
            if (Core.Term.ConPty.Active == 0)
            {
                return false;
            }
            Toast.Show("Fermez d'abord les terminaux ouverts : la mise à jour les interromprait.", ToastKind.Warn);
            return true;
        }

        // Appelé depuis le fil du téléchargement.
        private void ReportDownload(int percent)
        {
            Dispatcher.BeginInvoke(new Action(() => UpdateAction.Content = "Téléchargement " + percent + " %"));
        }

        private void ShowUpdateFailure(string message)
        {
            UpdateAction.Content = "Mettre à jour";
            UpdateAction.IsEnabled = true;
            Journal.Note("Mise à jour de Vigie", message, JournalLevel.Error);
            Toast.Show(message, ToastKind.Error);
        }
    }
}

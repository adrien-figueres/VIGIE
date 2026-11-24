using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using Vigie.Core;
using Vigie.Core.Licensing;
using Vigie.Core.Virt;

namespace Vigie.Views.Pages
{
    /// <summary>Proposition d'installer Vigie, avec le compte de ce poste, dans une VM Windows en marche.</summary>
    public partial class VmPanel
    {
        private readonly Dictionary<Guid, (string Os, DateTime Read)> _guestOs = new Dictionary<Guid, (string, DateTime)>();
        private readonly HashSet<Guid> _vigieDone = new HashSet<Guid>();
        private StackPanel _vigieOffer;
        private Button _vigieBtn;
        private CheckBox _vigieAccount;
        private bool _vigieBusy;

        /// <summary>Appelé à chaque mise à jour des actions : n'interroge l'invité qu'une fois tant qu'il a répondu, toutes les 30 s sinon.</summary>
        private void VigieOffer(VmInfo v)
        {
            if (_vigieOffer == null) BuildVigieOffer();
            if (v == null || !v.Running) { _vigieOffer.Visibility = Visibility.Collapsed; return; }
            if (_guestOs.TryGetValue(v.Id, out var known) && (known.Os != null || DateTime.UtcNow - known.Read < TimeSpan.FromSeconds(30)))
            {
                ShowVigieOffer(v, known.Os);
                return;
            }
            _guestOs[v.Id] = (null, DateTime.UtcNow);
            _ = ReadGuestOs(v);
        }

        private async Task ReadGuestOs(VmInfo v)
        {
            var os = await GuestInstall.GuestOs(v.Id);
            _guestOs[v.Id] = (os, DateTime.UtcNow);
            if (Picked?.Id == v.Id && Picked.Running) ShowVigieOffer(v, os);
        }

        private void ShowVigieOffer(VmInfo v, string os)
        {
            var windows = GuestInstall.IsWindows(os);
            _vigieOffer.Visibility = windows ? Visibility.Visible : Visibility.Collapsed;
            if (!windows) return;
            var done = _vigieDone.Contains(v.Id);
            // Tant que Vigie n'y a pas été installé depuis ce poste, la proposition passe au premier plan.
            _vigieBtn.Style = PanelKit.Style(done ? "Btn" : "Btn.Primary");
            _vigieBtn.Content = done ? "Réinstaller Vigie" : "Installer Vigie dans la VM";
            _vigieBtn.IsEnabled = !_vigieBusy;
            _vigieAccount.Visibility = LicenseManager.SignedIn ? Visibility.Visible : Visibility.Collapsed;
            _vigieAccount.Content = "Ouvrir mon compte " + LicenseManager.Email;
            _vigieBtn.ToolTip = os + " : Vigie est copié dans " + GuestInstall.Folder + " par le service d'invité de Hyper-V, sans mot de passe de la VM, avec un raccourci sur le bureau.";
        }

        private void BuildVigieOffer()
        {
            _vigieBtn = new Button { Style = PanelKit.Style("Btn.Primary"), Margin = new Thickness(0, 0, 0, 4) };
            _vigieBtn.Click += OnInstallVigie;
            _vigieAccount = new CheckBox { IsChecked = true, Margin = new Thickness(2, 0, 0, 0), ToolTip = "La VM devient un appareil de votre compte et en reçoit la licence au premier lancement de Vigie." };
            _vigieOffer = new StackPanel { Visibility = Visibility.Collapsed, Margin = new Thickness(0, 6, 0, 0) };
            _vigieOffer.Children.Add(_vigieBtn);
            _vigieOffer.Children.Add(_vigieAccount);
            var at = Actions.Children.IndexOf(PkgBtn);
            Actions.Children.Insert(at < 0 ? 0 : at + 1, _vigieOffer);
        }

        private async void OnInstallVigie(object s, RoutedEventArgs e)
        {
            var v = Picked;
            if (v == null || _vigieBusy || !await Gate.Pass(Feature.HyperV)) return;
            var account = LicenseManager.SignedIn && _vigieAccount.IsChecked == true;
            var text = "Vigie sera copié dans " + GuestInstall.Folder + " de « " + v.Name + " », avec un raccourci sur le bureau de tous ses utilisateurs. "
                + "La copie passe par le service d'invité de Hyper-V, que Vigie active sur la VM au besoin : aucun mot de passe de la VM n'est demandé.\n\n"
                + (account
                    ? "Votre compte " + LicenseManager.Email + " s'y ouvrira tout seul au premier lancement, s'il a lieu dans les 24 heures. "
                      + "Le service crée pour cela une session propre à la VM : celle de ce poste n'est pas copiée. "
                      + "La VM occupe une place parmi les appareils de votre compte ; libérez-la depuis la page Compte quand elle ne sert plus."
                    : "Aucun compte n'est transmis : Vigie démarrera en offre Gratuite dans la VM.");
            if (!await Dlg.Confirm("Installer Vigie dans " + v.Name, text, "Installer", Risk.Safe)) return;

            _vigieBusy = true;
            _vigieBtn.IsEnabled = false;
            var entry = Journal.Begin("Installation de Vigie dans " + v.Name, false, false);
            string error;
            try { error = await GuestInstall.Install(v, account, entry.Append); }
            finally { _vigieBusy = false; }
            entry.Level = error == null ? JournalLevel.Success : JournalLevel.Error;
            if (error == null)
            {
                _vigieDone.Add(v.Id);
                Toast.Show("Vigie est sur le bureau de " + v.Name + (account ? " : lancez-le pour retrouver votre compte." : "."), ToastKind.Success);
            }
            else
            {
                entry.Append(error);
                Toast.Show(error, ToastKind.Error);
            }
            UpdateActions();
        }
    }
}

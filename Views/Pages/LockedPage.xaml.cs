using System.Windows;
using System.Windows.Controls;
using Vigie.Core;
using Vigie.Core.Licensing;

namespace Vigie.Views.Pages
{
    /// <summary>Remplace un module hors de l'offre : le module lui-même n'est pas instancié.</summary>
    public partial class LockedPage : UserControl
    {
        public LockedPage() => InitializeComponent();

        public void Show(Module module)
        {
            ModuleTitle.Text = module.Title;
            Message.Text = Entitlements.ModulePitch(module.Id) + "\n\nCe module fait partie de l'offre " + Entitlements.PlanName(Entitlements.Required(module.Id)) + ".";
        }

        private void OnOffers(object s, RoutedEventArgs e) => Nav.Go("account");
    }
}

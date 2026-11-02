using System.Threading.Tasks;

namespace Vigie.Core.Licensing
{
    /// <summary>Contrôle d'offre côté interface : à poser en tête du gestionnaire de la fonction réservée.</summary>
    public static class Gate
    {
        public static async Task<bool> Pass(Feature f)
        {
            LicenseManager.Recheck();
            if (Entitlements.Allows(f)) return true;
            var plan = Entitlements.PlanName(Entitlements.Required(f));
            if (await Dlg.Confirm("Offre " + plan, Entitlements.FeatureValue(f) + "\n\nCette fonction (" + Entitlements.FeatureName(f) + ") fait partie de l'offre " + plan + ".", "Voir les offres", Risk.Safe))
                Nav.Go("account");
            return false;
        }

        public static async void PickTheme(string id)
        {
            if (id != ThemeManager.FreeTheme && !await Pass(Feature.AllThemes)) return;
            ThemeManager.Apply(id);
            Settings.Current.Theme = id;
            Settings.Save();
        }
    }
}

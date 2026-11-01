using System.Collections.Generic;

namespace Vigie.Core.Licensing
{
    public enum PlanTier { Free, Premium, Pro }

    /// <summary>Fonctions réservées à l'intérieur d'un module. Ajouter une entrée ici, puis un Gate.Pass et un LockMark à l'endroit voulu.</summary>
    public enum Feature { AllThemes, Commands, FileReputation, SecurityFixes, HyperV, DiskManagement }

    public sealed class PlanOffer
    {
        public PlanTier Tier;
        public string Name, Price;
        public string[] Points;
    }

    /// <summary>La grille des offres. Tout changement de périmètre commercial se fait dans ce seul fichier.</summary>
    public static class Entitlements
    {
        public static readonly IReadOnlyList<PlanOffer> Offers = new[]
        {
            new PlanOffer
            {
                Tier = PlanTier.Free, Name = "Gratuite", Price = "0 €",
                Points = new[] { "Sans compte", "Pont, Triage, Nettoyage, Disques, Chronique", "Disques en lecture seule", "Thème Sobre, sans animation" }
            },
            new PlanOffer
            {
                Tier = PlanTier.Premium, Name = "Premium", Price = "9,99 € / mois",
                Points = new[] { "Tous les modules", "Tous les thèmes animés", "Sous-systèmes WSL", "2 appareils" }
            },
            new PlanOffer
            {
                Tier = PlanTier.Pro, Name = "Pro", Price = "19,99 € / mois",
                Points = new[] { "Tout Premium", "VM Hyper-V", "Gestion des partitions", "Réputation des fichiers et correctifs d'audit", "5 appareils" }
            }
        };

        // Un module absent de cette table est ouvert à tous.
        private static readonly Dictionary<string, PlanTier> Modules = new Dictionary<string, PlanTier>
        {
            ["arsenal"] = PlanTier.Premium,
            ["debloat"] = PlanTier.Premium,
            ["files"] = PlanTier.Premium,
            ["network"] = PlanTier.Premium,
            ["system"] = PlanTier.Premium,
            ["virt"] = PlanTier.Premium,
            ["security"] = PlanTier.Premium,
            ["report"] = PlanTier.Premium,
        };

        private static readonly Dictionary<Feature, PlanTier> Features = new Dictionary<Feature, PlanTier>
        {
            [Feature.AllThemes] = PlanTier.Premium,
            [Feature.Commands] = PlanTier.Premium,
            [Feature.FileReputation] = PlanTier.Pro,
            [Feature.SecurityFixes] = PlanTier.Pro,
            [Feature.HyperV] = PlanTier.Pro,
            [Feature.DiskManagement] = PlanTier.Pro,
        };

        public static string FeatureName(Feature f)
        {
            switch (f)
            {
                case Feature.AllThemes: return "thèmes animés";
                case Feature.Commands: return "commandes de l'Arsenal";
                case Feature.FileReputation: return "réputation des fichiers";
                case Feature.SecurityFixes: return "correctifs d'audit";
                case Feature.HyperV: return "VM Hyper-V";
                default: return "gestion des partitions";
            }
        }

        public static string PlanName(PlanTier t) => t == PlanTier.Pro ? "Pro" : t == PlanTier.Premium ? "Premium" : "Gratuite";

        public static PlanTier Required(string moduleId) => Modules.TryGetValue(moduleId, out var t) ? t : PlanTier.Free;
        public static PlanTier Required(Feature f) => Features[f];

        public static bool Allows(string moduleId) => LicenseManager.Plan >= Required(moduleId);
        public static bool Allows(Feature f) => LicenseManager.Plan >= Required(f);
    }
}

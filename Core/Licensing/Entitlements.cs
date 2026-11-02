using System.Collections.Generic;

namespace Vigie.Core.Licensing
{
    public enum PlanTier { Free, Pro }

    /// <summary>Fonctions réservées à l'intérieur d'un module. Ajouter une entrée ici, puis un Gate.Pass et un LockMark à l'endroit voulu.</summary>
    public enum Feature { AllThemes, Commands, FileReputation, SecurityFixes, HyperV, DiskManagement, Hangar }

    public sealed class PlanOffer
    {
        public PlanTier Tier;
        public string Name, Price, Tagline;
        public bool Recommended;
        public string[] Points;
    }

    /// <summary>Ligne du comparatif : Oui, Non ou une courte précision, pour Windows seul puis pour chaque offre.</summary>
    public sealed class CompareRow
    {
        public string Group, Title, Why, Windows, Free, Pro;
    }

    /// <summary>
    /// La grille des offres. Tout changement de périmètre commercial se fait dans ce seul fichier, puis se recopie dans src/Vigie/Offers.php du site.
    /// Règle : on ne fait jamais payer ce que Windows donne déjà, on vend ce qui manque autour. Aucune promesse ici sans fonction livrée.
    /// Deux offres : Gratuite sans compte, Pro payée une fois, sans abonnement. Le prix réel est fixé par le serveur.
    /// </summary>
    public static class Entitlements
    {
        public const string Yes = "+";
        public const string No = "-";

        public const string Promise = "Windows fournit WSL et Hyper-V gratuitement, et Vigie vous les laisse gratuitement. Pro se paie une fois, sans abonnement, pour ce que Windows ne fait pas : réunir vos systèmes, les garder, les copier et revenir en arrière.";

        public static readonly IReadOnlyList<PlanOffer> Offers = new[]
        {
            new PlanOffer
            {
                Tier = PlanTier.Free, Name = "Gratuite", Price = "0 €", Tagline = "Comprendre et soigner un poste, sans compte.",
                Points = new[]
                {
                    "Score de santé et signaux détectés",
                    "Diagnostic guidé à partir du symptôme",
                    "Nettoyage mesuré avant toute suppression",
                    "Disques et journaux Windows expliqués",
                    "Pare-feu Windows : profils, règles et sauvegarde",
                    "Distributions WSL et terminal intégré"
                }
            },
            new PlanOffer
            {
                Tier = PlanTier.Pro, Name = "Pro", Price = "19,99 €", Tagline = "Paiement unique, sans abonnement. Tout Vigie, pour ceux qui administrent.", Recommended = true,
                Points = new[]
                {
                    "Hangar : une vingtaine de systèmes téléchargés, vérifiés et gardés",
                    "Plusieurs copies du même OS, clones et points de retour WSL",
                    "Une seule flotte : WSL et VM Hyper-V guidées, schéma réseau à la souris",
                    "Tous les modules : Arsenal, Épuration, Autopsie, Réseau, Système, Sécurité, Rapport",
                    "Correctifs d'audit, réputation des fichiers, partitions",
                    "Tous les thèmes animés · 5 appareils"
                }
            }
        };

        public static readonly IReadOnlyList<CompareRow> Comparison = new[]
        {
            Row("Vos systèmes", "Voir et piloter ses distributions WSL", "Démarrer, arrêter, ouvrir un terminal.", "En commande", Yes, Yes),
            Row("Vos systèmes", "Un seul catalogue WSL et VM", "Un OS, une ligne : vous choisissez sa forme ensuite.", No, "À consulter", "WSL et VM"),
            Row("Vos systèmes", "Images gardées et revérifiées", "Installez sans réseau, depuis un disque ou une clé USB.", No, No, "WSL et ISO"),
            Row("Vos systèmes", "Plusieurs copies du même OS", "Un environnement propre par projet ou par client.", "En commande", No, Yes),
            Row("Vos systèmes", "Clone en un clic", "Copie complète et indépendante, utilisateur conservé.", "À la main", No, Yes),
            Row("Vos systèmes", "Points de retour WSL", "Testez sans risque, revenez en arrière en un clic.", No, No, Yes),
            Row("Vos systèmes", "Déplacer vers un autre disque", "Libérez C: sans réinstaller.", "En commande", No, Yes),
            Row("Vos systèmes", "Une seule flotte WSL et VM", "État et disque de chaque système sur une seule liste.", No, "WSL", "WSL et VM"),
            Row("Vos systèmes", "VM Hyper-V guidées, écran intégré", "De l'ISO vérifié à la VM démarrée, dans la même fenêtre.", "Plusieurs outils", No, Yes),
            Row("Vos systèmes", "Schéma réseau des VM", "Reliez les machines à la souris, Vigie montre le plan avant d'agir.", No, No, Yes),

            Row("Votre poste", "Santé, Diagnostic, Nettoyage, Journal d'événement", "Du symptôme à la cause, sans chercher dans dix outils.", "Dispersé", Yes, Yes),
            Row("Votre poste", "Disques", "Santé et occupation, puis partitions avec garde-fous.", "Dispersé", "Lecture seule", "Complet"),
            Row("Votre poste", "Arsenal, Épuration, Réseau, Système", "Les commandes expliquées, les réglages réversibles.", "Dispersé", No, Yes),
            Row("Votre poste", "Autopsie de fichiers", "Inspecter sans exécuter, puis confronter à trois services de réputation.", No, No, Yes),
            Row("Votre poste", "Audit de sécurité", "52 contrôles avec score, puis correctifs confirmés un par un.", No, No, Yes),
            Row("Votre poste", "Pare-feu Windows", "Profils, règles, journal et sauvegarde, avec garde-fous.", "Console à part", Yes, Yes),
            Row("Votre poste", "Fiche d'intervention", "Un rapport HTML à remettre, secrets filtrés.", No, No, Yes),

            Row("Confort", "Thèmes animés", "L'animation réagit à la charge du poste.", No, "Sobre", "Tous"),
            Row("Confort", "Appareils", "Une place libérée redevient disponible.", "—", "Sans compte", "5"),
            Row("Confort", "Paiement", "Une seule fois, aucun prélèvement ensuite.", "—", "Aucun", "19,99 €")
        };

        // Un module absent de cette liste est ouvert à tous.
        private static readonly HashSet<string> ProModules = new HashSet<string> { "arsenal", "debloat", "files", "network", "system", "security", "report" };

        private static readonly Dictionary<string, string> ModuleValue = new Dictionary<string, string>
        {
            ["arsenal"] = "Plus de chercher la bonne commande : chacune est expliquée, classée et notée par niveau de risque.",
            ["debloat"] = "Retirez le superflu de Windows avec des réglages réversibles, sans toucher à Defender ni aux mises à jour.",
            ["files"] = "Inspectez un fichier suspect sans jamais l'exécuter, et retrouvez vos doublons.",
            ["network"] = "Testez, comparez et voyez qui est sur le réseau, depuis une seule page.",
            ["system"] = "Processus, services, démarrage et pilotes réunis, avec recherche de mises à jour.",
            ["security"] = "Un score et une liste claire de ce qui expose ce poste.",
            ["report"] = "Une fiche d'intervention prête à remettre, secrets filtrés.",
        };

        private static CompareRow Row(string group, string title, string why, string windows, string free, string pro) =>
            new CompareRow { Group = group, Title = title, Why = why, Windows = windows, Free = free, Pro = pro };

        public static string FeatureName(Feature f)
        {
            switch (f)
            {
                case Feature.AllThemes: return "thèmes animés";
                case Feature.Commands: return "commandes de l'Arsenal";
                case Feature.FileReputation: return "réputation des fichiers";
                case Feature.SecurityFixes: return "correctifs d'audit";
                case Feature.HyperV: return "VM Hyper-V";
                case Feature.Hangar: return "Hangar";
                default: return "gestion des partitions";
            }
        }

        /// <summary>Ce que la fonction change pour l'utilisateur : c'est ce texte qui vend, pas le nom de la fonction.</summary>
        public static string FeatureValue(Feature f)
        {
            switch (f)
            {
                case Feature.AllThemes: return "Un fond vivant qui réagit à la charge du poste.";
                case Feature.Commands: return "Chaque commande est expliquée et notée par niveau de risque.";
                case Feature.FileReputation: return "Confrontez un fichier à VirusTotal, MetaDefender et MalwareBazaar.";
                case Feature.SecurityFixes: return "Passez du constat à la correction, chaque action confirmée.";
                case Feature.HyperV: return "Créez une VM depuis un ISO vérifié, pilotez-la dans Vigie et reliez vos machines à la souris.";
                case Feature.Hangar: return "Gardez vos OS au même endroit, installez-les sans réseau, clonez-les et revenez en arrière en un clic.";
                default: return "Partitionnez et formatez avec des garde-fous sur le disque système.";
            }
        }

        public static string PlanName(PlanTier t) => t == PlanTier.Pro ? "Pro" : "Gratuite";

        public static string ModulePitch(string moduleId) => ModuleValue.TryGetValue(moduleId, out var text) ? text : "";

        public static PlanTier Required(string moduleId) => ProModules.Contains(moduleId) ? PlanTier.Pro : PlanTier.Free;
        // Toute fonction réservée l'est à Pro : la seule offre payante.
        public static PlanTier Required(Feature f) => PlanTier.Pro;

        public static bool Allows(string moduleId) => LicenseManager.Plan >= Required(moduleId);
        public static bool Allows(Feature f) => LicenseManager.Plan >= Required(f);
    }
}

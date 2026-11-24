using System.Collections.Generic;

namespace Vigie.Core.Licensing
{
    /// <summary>Ordre croissant : une offre contient tout ce que donnent celles qui la précèdent. Ad est AD Windows Hosting.</summary>
    public enum PlanTier { Free, Pro, Ad }

    /// <summary>Fonctions réservées à l'intérieur d'un module. Ajouter une entrée ici, puis un Gate.Pass et un LockMark à l'endroit voulu.</summary>
    public enum Feature { AllThemes, Commands, FileReputation, SecurityFixes, HyperV, DiskManagement, Hangar, Connections, ActiveDirectory }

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
        public string Group, Title, Why, Windows, Free, Pro, Ad;
    }

    /// <summary>
    /// La grille des offres. Tout changement de périmètre commercial se fait dans ce seul fichier, puis se recopie dans src/Vigie/Offers.php du site.
    /// Règle : on ne fait jamais payer ce que Windows donne déjà, on vend ce qui manque autour. Aucune promesse ici sans fonction livrée.
    /// Trois offres : Gratuite sans compte ; Pro et AD Windows Hosting payées une fois, sans abonnement, AD contenant Pro.
    /// Le prix réel est fixé par le serveur (PaypalClient::PRODUCTS), qui facture la différence à qui passe de Pro à AD.
    /// </summary>
    public static class Entitlements
    {
        public const string Yes = "+";
        public const string No = "-";

        public const string Promise = "Windows fournit WSL et Hyper-V gratuitement, et Vigie vous les laisse gratuitement. Pro se paie une fois, sans abonnement, pour ce que Windows ne fait pas : réunir vos systèmes, les garder, les copier et revenir en arrière. AD Windows Hosting y ajoute un Vigie dédié à votre domaine Active Directory.";

        /// <summary>Passage de Pro à AD : la différence facturée et la remise accordée aux comptes Pro (29,99 € − 10 €).</summary>
        public const string UpgradePrice = "10 €";
        public const string ProDiscount = "19,99 €";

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
                    "Distributions WSL et terminal intégré",
                    "Sessions SSH en coffre chiffré, avec arborescence des fichiers",
                    "Cinq thèmes fixes, clairs ou sombres"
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
                    "Tous les modules : Arsenal, Épuration, Autopsie, Réseau, Système, Sécurité",
                    "Correctifs d'audit, réputation des fichiers, partitions",
                    "Connexions RDP, VNC, SFTP, FTP, S3, Telnet, série et tunnels SSH",
                    "Application Embarquée : vos logiciels dans des onglets de Vigie",
                    "Atelier : éditeur de code et assistants IA par abonnement, sans clé d'API",
                    "Tous les thèmes animés · 5 appareils",
                    "Remise de " + ProDiscount + " pour une souscription ultérieure à l'offre AD Windows Hosting"
                }
            },
            new PlanOffer
            {
                Tier = PlanTier.Ad, Name = "AD Windows Hosting", Price = "29,99 €", Tagline = "Paiement unique. Tout Pro, plus un Vigie dédié à votre domaine Active Directory.",
                Points = new[]
                {
                    "Tout ce que contient Pro",
                    "Mode Serveur AD, choisi au lancement et réversible à tout moment",
                    "Domaine, contrôleurs, rôles FSMO, sites et sous-réseaux",
                    "Utilisateurs, groupes, ordinateurs et UO : lecture et gestion",
                    "Stratégies de groupe : liens, héritage et réglages lus dans SYSVOL",
                    "Scripts relus puis déployés sur les postes, par WinRM ou WMI",
                    "Carte du domaine · déjà Pro : 10 € de différence"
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

            Row("Connexions", "Sessions SSH mémorisées", "Dossiers, icônes, mots de passe et clés dans un coffre chiffré.", "En commande", Yes, Yes),
            Row("Connexions", "Fichiers distants d'une session SSH", "Arborescence à côté du terminal, glisser-déposer.", "En commande", Yes, Yes),
            Row("Connexions", "RDP, VNC, SFTP, FTP, S3, Telnet, série, Mosh", "Tous vos accès distants au même endroit, risques signalés.", "Plusieurs outils", No, Yes),
            Row("Connexions", "Tunnels SSH pour RDP, VNC et le Web", "Chiffrez un protocole qui ne l'est pas, sans configuration.", No, No, Yes),

            Row("Votre poste", "Santé, Diagnostic, Nettoyage, Journal d'événement", "Du symptôme à la cause, sans chercher dans dix outils.", "Dispersé", Yes, Yes),
            Row("Votre poste", "Disques", "Santé et occupation, puis partitions avec garde-fous.", "Dispersé", "Lecture seule", "Complet"),
            Row("Votre poste", "Arsenal, Épuration, Réseau, Système", "Les commandes expliquées, les réglages réversibles.", "Dispersé", No, Yes),
            Row("Votre poste", "Autopsie de fichiers", "Inspecter sans exécuter, puis confronter à trois services de réputation.", No, No, Yes),
            Row("Votre poste", "Audit de sécurité", "52 contrôles avec score, puis correctifs confirmés un par un.", No, No, Yes),
            Row("Votre poste", "Pare-feu Windows", "Profils, règles, journal et sauvegarde, avec garde-fous.", "Console à part", Yes, Yes),
            Row("Votre poste", "Tâches planifiées", "Arrêt, sauvegarde, rappels à l'heure dite, et travaux de Vigie sans l'ouvrir.", "Console à part", "Sauf sécurité", Yes),
            Row("Votre poste", "Atelier de code et assistants IA", "Claude Code, Codex, Gemini CLI… par votre abonnement, et l'analyseur réseau qui montre où partent vos données.", No, No, Yes),
            Row("Votre poste", "Application Embarquée", "Vos logiciels dans des onglets de Vigie, rendus au bureau d'un clic.", No, No, Yes),

            Row("Active Directory", "Domaine et contrôleurs en un coup d'œil", "Niveaux fonctionnels, rôles FSMO, sites, sous-réseaux et adresses.", "Plusieurs consoles", No, No, Yes),
            Row("Active Directory", "Utilisateurs, groupes, ordinateurs, UO", "Créer, désactiver, déverrouiller, déplacer, réinitialiser.", "Console à part", No, No, Yes),
            Row("Active Directory", "Stratégies de groupe", "Liens, héritage bloqué et réglages lus dans SYSVOL.", "Console à part", No, No, Yes),
            Row("Active Directory", "Scripts déployés sur les postes", "Un script relu avant envoi, par WinRM ou WMI.", "À écrire", No, No, Yes),
            Row("Active Directory", "Carte du domaine", "Unités d'organisation et contrôleurs dessinés, chaque nœud cliquable.", No, No, No, Yes),

            Row("Confort", "Thèmes", "Cinq thèmes fixes pour tous ; les scènes animées réagissent à la charge du poste.", No, "5 fixes", "Tous, animés compris"),
            Row("Confort", "Appareils", "Une place libérée redevient disponible.", "—", "Sans compte", "5"),
            Row("Confort", "Paiement", "Une seule fois, aucun prélèvement ensuite.", "—", "Aucun", "19,99 €", "29,99 €")
        };

        // Un module absent de cette liste est ouvert à tous.
        private static readonly Dictionary<string, PlanTier> ModuleTier = new Dictionary<string, PlanTier>
        {
            ["arsenal"] = PlanTier.Pro, ["debloat"] = PlanTier.Pro, ["files"] = PlanTier.Pro, ["network"] = PlanTier.Pro,
            ["system"] = PlanTier.Pro, ["security"] = PlanTier.Pro, ["applis"] = PlanTier.Pro, ["code"] = PlanTier.Pro, ["domain"] = PlanTier.Ad, ["adhome"] = PlanTier.Ad
        };

        private static readonly Dictionary<string, string> ModuleValue = new Dictionary<string, string>
        {
            ["arsenal"] = "Plus de chercher la bonne commande : chacune est expliquée, classée et notée par niveau de risque.",
            ["debloat"] = "Retirez le superflu de Windows avec des réglages réversibles, sans toucher à Defender ni aux mises à jour.",
            ["files"] = "Inspectez un fichier suspect sans jamais l'exécuter, et retrouvez vos doublons.",
            ["network"] = "Testez, comparez et voyez qui est sur le réseau, depuis une seule page.",
            ["system"] = "Processus, services, démarrage et pilotes réunis, avec recherche de mises à jour.",
            ["security"] = "Un score et une liste claire de ce qui expose ce poste.",
            ["applis"] = "Vos logiciels habituels ouverts dans Vigie, chacun dans son onglet : une seule fenêtre pour dépanner, et chaque application rendue au bureau intacte d'un clic.",
            ["code"] = "Un éditeur de code pour tous les langages, avec Claude Code, Codex, Gemini CLI et d'autres assistants connectés par votre abonnement, sans clé d'API, et un analyseur réseau qui montre où partent vos données.",
            ["adhome"] = "Votre domaine en un arbre vivant : contrôleurs, forêt, groupes, utilisateurs et leurs postes, avec leur adresse IP et une pastille de présence en temps réel.",
            ["domain"] = "Tout votre domaine Active Directory dans Vigie : contrôleurs, comptes, groupes, UO, stratégies de groupe et scripts déployés sur les postes.",
        };

        // Sans valeur propre, AD Windows Hosting reprend celle de Pro, qu'il contient.
        private static CompareRow Row(string group, string title, string why, string windows, string free, string pro, string ad = null) =>
            new CompareRow { Group = group, Title = title, Why = why, Windows = windows, Free = free, Pro = pro, Ad = ad ?? pro };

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
                case Feature.Connections: return "protocoles autres que SSH";
                case Feature.ActiveDirectory: return "Active Directory";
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
                case Feature.Connections: return "RDP, VNC, SFTP, FTP, S3, Telnet, port série, Mosh et shells locaux dans le même coffre chiffré que vos sessions SSH, avec tunnels SSH et import de vos VM.";
                case Feature.ActiveDirectory: return "Gérez votre domaine Active Directory de bout en bout sans quitter Vigie.";
                default: return "Partitionnez et formatez avec des garde-fous sur le disque système.";
            }
        }

        public static string PlanName(PlanTier t) => t == PlanTier.Ad ? "AD Windows Hosting" : t == PlanTier.Pro ? "Pro" : "Gratuite";

        public static string ModulePitch(string moduleId) => ModuleValue.TryGetValue(moduleId, out var text) ? text : "";

        public static PlanTier Required(string moduleId) => ModuleTier.TryGetValue(moduleId, out var tier) ? tier : PlanTier.Free;
        public static PlanTier Required(Feature f) => f == Feature.ActiveDirectory ? PlanTier.Ad : PlanTier.Pro;

        public static bool Allows(string moduleId) => LicenseManager.Plan >= Required(moduleId);
        public static bool Allows(Feature f) => LicenseManager.Plan >= Required(f);
    }
}

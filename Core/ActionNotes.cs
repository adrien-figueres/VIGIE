using System.Collections.Generic;

namespace Vigie.Core
{
    /// <summary>
    /// Ce que chaque action change concrètement. Séparé du catalogue pour garder celui-ci en une ligne par action.
    /// Sans note dédiée, le texte par défaut dépend du type d'action et du niveau de risque.
    /// </summary>
    public static class ActionNotes
    {
        public static string Impact(ToolAction a)
        {
            if (Notes.TryGetValue(a.Id, out var n))
            {
                return n;
            }
            if (a.Kind == ActKind.Launch)
            {
                return "Ouvre l'outil Windows. Vigie ne change rien par lui-même ; ce que vous y faites n'est pas tracé dans la Boîte noire.";
            }
            if (a.Risk == Risk.Safe)
            {
                return "Lecture seule : affiche des informations, rien n'est modifié sur la machine.";
            }
            return a.Risk == Risk.Danger
                ? "Action sensible : elle modifie la machine et peut interrompre le travail en cours. Vérifiez le moment choisi."
                : "Modifie la configuration de la machine. La commande exécutée reste visible dans la Boîte noire.";
        }

        private static readonly Dictionary<string, string> Notes = new Dictionary<string, string>
        {
            ["sfc"] = "Remplace les fichiers système corrompus par la copie de référence. Pas de perte de données. Détail dans CBS.log ; un redémarrage peut être demandé.",
            ["dism-restore"] = "Télécharge des composants depuis Windows Update, donc Internet est requis. Aucune donnée touchée. Les mises à jour peuvent être bloquées pendant l'opération.",
            ["dism-cleanup"] = "Libère de l'espace dans WinSxS. Les mises à jour récentes restent désinstallables. Peut durer plusieurs minutes et occuper le disque.",
            ["chkdsk-sched"] = "Le prochain redémarrage sera plus long, de quelques minutes à plusieurs heures sur un gros disque. Ne pas couper l'alimentation pendant la réparation.",
            ["wmi-salvage"] = "Peut réenregistrer des classes WMI. Sans effet sur les données, mais des outils de supervision peuvent devoir être redémarrés.",
            ["store-reset"] = "Vide le cache du Store. Les applications installées et les achats sont conservés.",
            ["shellexp"] = "Le bureau et la barre des tâches disparaissent quelques secondes. Les fenêtres de l'Explorateur ouvertes sont fermées ; les autres applications continuent.",
            ["iconcache"] = "L'Explorateur redémarre et les icônes se reconstruisent, le bureau peut clignoter un moment. Fenêtres de l'Explorateur fermées.",
            ["fontcache"] = "Le service redémarre ; le cache se reconstruit tout seul, avec un premier affichage parfois plus lent. Un redémarrage peut être nécessaire pour tout voir.",
            ["restore-point"] = "Active la protection du système sur le disque système si besoin, puis crée le point. Occupe de l'espace disque. Windows limite à un point par 24 h par défaut.",
            ["safe-boot"] = "TOUS les prochains démarrages se feront en mode sans échec, sans réseau ni la plupart des pilotes, jusqu'à annulation. Notez l'action « Annuler le mode sans échec » avant de redémarrer.",
            ["safe-boot-off"] = "Rétablit le démarrage normal à partir du prochain redémarrage. Sans effet si le mode sans échec n'était pas programmé.",
            ["wu-reset"] = "Efface l'historique affiché de Windows Update et le cache de téléchargement ; les mises à jour installées restent en place. Les services s'arrêtent quelques instants et la recherche suivante sera longue.",
            ["wu-log"] = "Écrit WindowsUpdate.log sur le Bureau. Le fichier reste jusqu'à suppression manuelle.",
            ["wu-scan"] = "Lance une recherche. Windows peut ensuite télécharger des mises à jour selon sa stratégie.",
            ["winget-all"] = "Met à jour tout ce que winget connaît, sans confirmation par logiciel. Les applications ouvertes peuvent être fermées et une version peut casser un usage métier. À éviter sur un poste de production non testé.",
            ["memdiag"] = "Propose un redémarrage immédiat ou au prochain démarrage, puis teste la RAM pendant 10 à 30 minutes. Fermez et enregistrez votre travail d'abord.",
            ["winsat"] = "Sollicite fortement le processeur, la mémoire et le disque pendant 1 à 2 minutes. Le PC sera lent. Met à jour les notes WinSAT, rien d'autre.",
            ["winsat-disk"] = "Écrit et lit un fichier temporaire sur le disque, supprimé à la fin. Évitez pendant une sauvegarde.",
            ["battery"] = "Écrit batterie.html sur le Bureau. Le fichier reste jusqu'à suppression manuelle.",
            ["energy"] = "Observe la machine 60 s puis écrit energie.html sur le Bureau. Le fichier reste jusqu'à suppression manuelle.",
            ["sleepstudy"] = "Écrit veille.html sur le Bureau. Le fichier reste jusqu'à suppression manuelle.",
            ["ultimate"] = "Ajoute un mode d'alimentation sans l'activer. S'il est choisi ensuite : plus de consommation, plus de chaleur et batterie réduite sur portable.",
            ["hiber-off"] = "Supprime hiberfil.sys et récupère plusieurs Go. Conséquences : plus de mise en veille prolongée, plus de démarrage rapide, le démarrage à froid peut être un peu plus long. Réversible avec « Activer l'hibernation ».",
            ["hiber-on"] = "Recrée hiberfil.sys, qui occupe plusieurs Go. Réactive le démarrage rapide.",
            ["drivers-export"] = "Copie tous les pilotes tiers dans le dossier choisi, parfois plusieurs Go. Ne modifie pas les pilotes installés.",
            ["flushdns"] = "Les prochains sites seront résolus de nouveau, une fraction de seconde de plus au premier accès. Sans risque.",
            ["renew"] = "Coupe brièvement le réseau sur toutes les cartes DHCP. Une session distante (RDP, VPN) tombera et l'adresse IP peut changer : à éviter à distance.",
            ["net-reset"] = "Efface les IP statiques, les DNS manuels et certains VPN ou proxies. Redémarrage obligatoire. Notez la configuration avant, et ne le faites pas à distance sans accès de secours.",
            ["wifi-report"] = "Écrit un rapport HTML dans ProgramData\\Microsoft\\Windows\\WlanReport.",
            ["fw-reset"] = "Supprime toutes les règles créées par les applications ou les administrateurs. Des logiciels peuvent perdre leur accès réseau et une connexion distante peut tomber.",
            ["proxy-reset"] = "Retire le proxy WinHTTP. Sur un réseau d'entreprise qui impose ce proxy, des services système peuvent perdre Internet.",
            ["optimize"] = "TRIM sur SSD, défragmentation sur disque dur. Sur HDD, peut occuper le disque pendant des heures. Pas de perte de données.",
            ["cipher-free"] = "Écrit des données sur tout l'espace libre du volume : très long, disque saturé temporairement, le système peut ralentir. Les fichiers existants ne sont pas touchés, mais les fichiers déjà supprimés deviennent irrécupérables.",
            ["defender-scan"] = "Quelques minutes. Consomme du CPU et du disque. Toute menace trouvée suit les règles de Defender, souvent quarantaine.",
            ["defender-full"] = "Plusieurs heures, machine plus lente. Toute menace trouvée suit les règles de Defender, souvent quarantaine.",
            ["defender-update"] = "Télécharge les nouvelles définitions. Internet est requis.",
            ["bitlocker-key"] = "Affiche la clé de récupération en clair dans la Boîte noire. Quiconque la voit peut déchiffrer le disque. Vigie la retire des fiches d'intervention, mais pas de l'écran : effacez-la d'un presse-papiers si vous la copiez.",
            ["gpresult-html"] = "Écrit gpo.html sur le Bureau. Le fichier révèle des détails de configuration du domaine.",
            ["gpupdate"] = "Réapplique les stratégies. Certaines peuvent demander de fermer la session ou de redémarrer.",
            ["time-resync"] = "Corrige l'heure immédiatement. Un grand saut peut perturber des applications en cours et des sessions Kerberos.",
            ["klist-purge"] = "L'accès aux ressources du domaine se réauthentifie de lui-même. Courte latence possible, et certaines sessions peuvent devoir être rouvertes.",
            ["perfreport"] = "Collecte des compteurs pendant 60 s puis ouvre un rapport. Léger, sans changement de configuration.",
            ["reboot-now"] = "Redémarre le PC dans 60 s pour TOUS les utilisateurs connectés. Tout travail non enregistré est perdu ; l'action « Annuler le redémarrage » arrête le compte à rebours.",
            ["reboot-cancel"] = "Annule un arrêt programmé. Sans effet s'il n'y en a pas.",
            ["reboot-uefi"] = "Redémarre dans 10 s vers le BIOS/UEFI. Tout travail non enregistré est perdu ; n'a d'intérêt que sur place, pas à distance.",
            ["reboot-advanced"] = "Redémarre dans 10 s vers WinRE. Tout travail non enregistré est perdu ; à distance, la machine devient injoignable jusqu'au retour physique.",
            ["spool-restart"] = "Les impressions en cours sont interrompues quelques secondes puis reprennent. La file est conservée.",
            ["spool-purge"] = "Supprime définitivement TOUS les travaux en attente, pour tous les utilisateurs de ce poste. Il faudra relancer ces impressions.",
        };
    }
}

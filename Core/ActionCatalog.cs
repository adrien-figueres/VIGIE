using System;
using System.Collections.Generic;
using Microsoft.Win32;
using static Vigie.Core.ActKind;
using static Vigie.Core.Risk;

namespace Vigie.Core
{
    /// <summary>
    /// Le catalogue de l'Arsenal. Une entrée = une ligne. Script : ligne cmd, script PowerShell ou cible à ouvrir selon Kind.
    /// Risk.Safe ne change rien à la machine ; Caution la modifie de façon réversible ; Danger demande confirmation.
    /// </summary>
    public static class ActionCatalog
    {
        public static readonly List<ToolAction> All = new List<ToolAction>();
        public static readonly List<ActionCategory> Categories = new List<ActionCategory>();

        /// <summary>Les outils mis en avant à l'ouverture de l'Arsenal. Le premier groupe passe en grand.</summary>
        public static readonly List<EssentialGroup> Essentials = new List<EssentialGroup>();

        // Consoles absentes des éditions Famille : Comptes d'utilisateurs reste leur porte d'entrée.
        private static readonly HashSet<string> NotOnHome = new HashSet<string> { "lusrmgr", "gpedit", "secpol" };

        private static string _cat;
        private static void Cat(string c, string glyph)
        {
            _cat = c;
            Categories.Add(new ActionCategory { Name = c, Glyph = glyph });
        }

        private static void A(string id, string title, string desc, string script, ActKind kind = Cmd, Risk risk = Safe, bool admin = false, params ActParam[] ps)
            => All.Add(new ToolAction { Id = id, Category = _cat, Title = title, Desc = desc, Script = script, Kind = kind, Risk = risk, Admin = admin, Params = ps });

        private static void E(string group, params (string Id, string Glyph)[] tools)
        {
            var home = IsHomeEdition();
            var items = new List<ToolAction>();
            foreach (var (id, glyph) in tools)
            {
                if (home && NotOnHome.Contains(id))
                {
                    continue;
                }
                var a = All.Find(x => x.Id == id);
                a.Glyph = glyph;
                items.Add(a);
            }
            Essentials.Add(new EssentialGroup { Name = group, Items = items });
        }

        private static bool IsHomeEdition()
        {
            try
            {
                using var k = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion");
                return (k?.GetValue("EditionID") as string ?? "").StartsWith("Core", StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return false;
            }
        }

        private static ActParam Host(string def = "1.1.1.1") => new ActParam("host", "Hôte ou adresse IP", def);

        static ActionCatalog()
        {
            Cat("Outils Windows", "\uE71D");
            A("taskmgr", "Gestionnaire des tâches", "Processus, performances et démarrage, en temps réel.", "taskmgr.exe", Launch);
            A("devmgmt", "Gestionnaire de périphériques", "Matériel détecté, pilotes, périphériques en erreur.", "devmgmt.msc", Launch);
            A("control", "Panneau de configuration", "Les réglages classiques : matériel, comptes, programmes, réseau.", "control.exe", Launch);
            A("settings", "Paramètres Windows", "L'application Paramètres, sur sa page d'accueil.", "ms-settings:", Launch);
            A("netplwiz", "Comptes d'utilisateurs", "Créer un compte et choisir son groupe, sur toutes les éditions.", "netplwiz.exe", Launch);
            A("otherusers", "Ajouter un utilisateur", "Page Paramètres des comptes : ajouter une personne, changer son type de compte.", "ms-settings:otherusers", Launch);
            A("winupdate", "Windows Update", "Page Paramètres des mises à jour : rechercher, reprendre, consulter l'historique.", "ms-settings:windowsupdate", Launch);
            A("printers-ui", "Imprimantes et scanners", "Page Paramètres des périphériques d'impression : ajouter, retirer, choisir celle par défaut.", "ms-settings:printers", Launch);
            A("eventvwr", "Observateur d'événements", "Journaux bruts de Windows, au-delà du Journal d'événement.", "eventvwr.msc", Launch);
            A("services", "Services", "Console des services Windows : état, type de démarrage, comptes.", "services.msc", Launch);
            A("compmgmt", "Gestion de l'ordinateur", "Console réunissant tâches, journaux, partages, disques et services.", "compmgmt.msc", Launch);
            A("taskschd", "Planificateur de tâches", "Tâches automatiques de Windows et des applications.", "taskschd.msc", Launch);
            A("gpedit", "Stratégie de groupe locale", "Absente des éditions Famille.", "gpedit.msc", Launch);
            A("lusrmgr", "Utilisateurs et groupes locaux", "Créer des comptes et des groupes. Absente des éditions Famille.", "lusrmgr.msc", Launch);
            A("secpol", "Stratégie de sécurité locale", "Mots de passe, audit, droits : règles de sécurité de ce poste. Absente des éditions Famille.", "secpol.msc", Launch);
            A("wf", "Pare-feu avancé", "Règles entrantes et sortantes détaillées, par profil réseau.", "wf.msc", Launch);
            A("regedit", "Éditeur du registre", "Accès direct à la configuration de Windows. Aucune annulation : exportez la clé avant de modifier.", "regedit.exe", Launch);
            A("msconfig", "Configuration du système", "Options de démarrage, services et mode de diagnostic.", "msconfig.exe", Launch);
            A("certlm", "Certificats machine", "Magasin des certificats de l'ordinateur. Nécessite des droits administrateur pour modifier.", "certlm.msc", Launch);
            A("certmgr", "Certificats utilisateur", "Magasin des certificats du compte courant.", "certmgr.msc", Launch);
            A("appwiz", "Programmes et fonctionnalités", "Désinstaller un logiciel classique, activer une fonctionnalité Windows.", "appwiz.cpl", Launch);
            A("sysdm", "Propriétés système", "Nom, performances, variables d'environnement.", "sysdm.cpl", Launch);
            A("rstrui", "Restauration du système", "Revenir à un point de restauration. Les documents ne sont pas touchés, les logiciels récents peuvent l'être.", "rstrui.exe", Launch);
            A("mstsc", "Bureau à distance", "Se connecter à un autre poste en RDP.", "mstsc.exe", Launch);
            A("quickassist", "Assistance rapide", "Aider un utilisateur à distance, ou recevoir de l'aide, avec un code à usage unique.", "quickassist.exe", Launch);
            A("psr", "Enregistreur d'actions", "Capture les manipulations d'un utilisateur.", "psr.exe", Launch);
            A("cmd", "Invite de commandes", "Console cmd classique, avec les droits actuels de Vigie.", "cmd.exe", Launch);
            A("ps", "PowerShell", "Console PowerShell, avec les droits actuels de Vigie.", "powershell.exe", Launch);

            Cat("Réparation Windows", "\uE90F");
            A("sfc", "Vérifier les fichiers système", "SFC analyse et restaure les fichiers Windows protégés. Comptez 5 à 15 minutes.", "sfc /scannow", Cmd, Caution, true);
            A("dism-check", "Santé de l'image : contrôle rapide", "Indique si l'image Windows est marquée corrompue.", "DISM /Online /Cleanup-Image /CheckHealth", Cmd, Safe, true);
            A("dism-scan", "Santé de l'image : analyse complète", "Recherche les corruptions dans le magasin de composants.", "DISM /Online /Cleanup-Image /ScanHealth", Cmd, Safe, true);
            A("dism-restore", "Réparer l'image Windows", "Télécharge et remplace les composants corrompus via Windows Update. À lancer avant SFC.", "DISM /Online /Cleanup-Image /RestoreHealth", Cmd, Caution, true);
            A("dism-cleanup", "Compacter le magasin WinSxS", "Supprime les versions remplacées des composants. Sans /ResetBase : les mises à jour restent désinstallables.", "DISM /Online /Cleanup-Image /StartComponentCleanup", Cmd, Caution, true);
            A("dism-analyze", "Mesurer le magasin WinSxS", "Taille réelle du magasin et intérêt d'un nettoyage.", "DISM /Online /Cleanup-Image /AnalyzeComponentStore", Cmd, Safe, true);
            A("chkdsk-scan", "Contrôler le volume C: en ligne", "Analyse NTFS sans démontage ni redémarrage.", "chkdsk C: /scan", Cmd, Safe, true);
            A("chkdsk-sched", "Planifier chkdsk au redémarrage", "Marque C: pour réparation : autochk s'exécutera au prochain démarrage, avant l'ouverture de session.", "fsutil dirty set C:", Cmd, Danger, true);
            A("wmi-verify", "Vérifier le dépôt WMI", "Contrôle la cohérence du dépôt, utile quand les inventaires échouent.", "winmgmt /verifyrepository", Cmd, Safe, true);
            A("wmi-salvage", "Réparer le dépôt WMI", "Tente une récupération du dépôt WMI sans le reconstruire.", "winmgmt /salvagerepository", Cmd, Caution, true);
            A("store-reset", "Réinitialiser le Microsoft Store", "Vide le cache du Store. Corrige les téléchargements bloqués.", "start /wait wsreset.exe -i", Cmd, Caution);
            A("shellexp", "Redémarrer l'Explorateur", "Recharge le bureau et la barre des tâches sans fermer la session.", "taskkill /f /im explorer.exe & start explorer.exe", Cmd, Caution);
            A("iconcache", "Reconstruire le cache d'icônes", "Corrige les icônes blanches ou fausses. L'Explorateur redémarre.", "ie4uinit.exe -show & taskkill /f /im explorer.exe & del /a /q \"%LOCALAPPDATA%\\Microsoft\\Windows\\Explorer\\iconcache*\" & start explorer.exe", Cmd, Caution);
            A("fontcache", "Réinitialiser le cache de polices", "Corrige les textes illisibles ou les polices manquantes.", "net stop FontCache /y & del /q \"%WINDIR%\\ServiceProfiles\\LocalService\\AppData\\Local\\FontCache\\*\" & net start FontCache", Cmd, Caution, true);
            A("restore-point", "Créer un point de restauration", "Filet de sécurité avant une intervention lourde.", "Enable-ComputerRestore -Drive $env:SystemDrive -ErrorAction SilentlyContinue; Checkpoint-Computer -Description 'Vigie' -RestorePointType MODIFY_SETTINGS; 'Point de restauration créé.'", Ps, Caution, true);
            A("restore-list", "Lister les points de restauration", "Points existants avec leur date.", "Get-ComputerRestorePoint | Select-Object SequenceNumber,Description,@{n='Date';e={$_.ConvertToDateTime($_.CreationTime)}} | Format-Table -AutoSize | Out-String -Width 200", Ps, Safe, true);
            A("safe-boot", "Prochain démarrage en mode sans échec", "Active le mode sans échec jusqu'à annulation par l'action suivante.", "bcdedit /set {current} safeboot minimal", Cmd, Danger, true);
            A("safe-boot-off", "Annuler le mode sans échec", "Revient au démarrage normal.", "bcdedit /deletevalue {current} safeboot", Cmd, Caution, true);
            A("winre", "État de l'environnement de récupération", "Indique si WinRE est activé et où il se trouve.", "reagentc /info", Cmd, Safe, true);
            A("bcd", "Afficher la configuration de démarrage", "Contenu du magasin BCD.", "bcdedit /enum", Cmd, Safe, true);

            Cat("Mises à jour", "\uE895");
            A("wu-history", "Derniers correctifs installés", "Les 20 derniers KB et leur date.", "Get-HotFix | Sort-Object InstalledOn -Descending | Select-Object -First 20 HotFixID,Description,InstalledOn | Format-Table -AutoSize | Out-String -Width 200", Ps);
            A("wu-reset", "Réinitialiser Windows Update", "Arrête les services, renomme SoftwareDistribution et catroot2, relance. Le remède classique aux mises à jour bloquées.", "net stop wuauserv /y & net stop bits /y & net stop cryptsvc /y & rd /s /q \"%WINDIR%\\SoftwareDistribution.old\" 2>nul & rd /s /q \"%WINDIR%\\System32\\catroot2.old\" 2>nul & ren \"%WINDIR%\\SoftwareDistribution\" SoftwareDistribution.old & ren \"%WINDIR%\\System32\\catroot2\" catroot2.old & net start cryptsvc & net start bits & net start wuauserv", Cmd, Danger, true);
            A("wu-log", "Générer WindowsUpdate.log", "Fusionne les traces ETW en journal lisible sur le Bureau.", "Get-WindowsUpdateLog -LogPath \"$env:USERPROFILE\\Desktop\\WindowsUpdate.log\"", Ps, Caution);
            A("wu-scan", "Lancer une recherche de mises à jour", "Demande à l'agent une recherche immédiate.", "UsoClient StartInteractiveScan", Cmd, Caution, true);
            A("winget-upgrade", "Lister les logiciels à mettre à jour", "Vue winget des applications ayant une version plus récente.", "winget upgrade --accept-source-agreements", Cmd);
            A("winget-all", "Mettre à jour tous les logiciels", "Met à jour via winget tout ce qui peut l'être, sans interaction.", "winget upgrade --all --silent --accept-package-agreements --accept-source-agreements", Cmd, Danger);
            A("winget-list", "Inventaire winget", "Toutes les applications connues de winget.", "winget list --accept-source-agreements", Cmd);

            Cat("Matériel", "\uE950");
            A("msinfo", "Informations système", "Inventaire matériel et logiciel complet.", "msinfo32.exe", Launch);
            A("dxdiag", "Diagnostic DirectX", "Pilotes graphiques et audio, fonctionnalités DirectX.", "dxdiag.exe", Launch);
            A("memdiag", "Test mémoire au redémarrage", "Planifie le diagnostic RAM de Windows.", "mdsched.exe", Launch, Danger, true);
            A("winsat", "Noter les performances", "Mesure CPU, mémoire et disque.", "winsat formal", Cmd, Caution, true);
            A("winsat-disk", "Tester le disque système", "Débit et latence du lecteur C:.", "winsat disk -drive c", Cmd, Caution, true);
            A("battery", "Rapport de batterie", "Capacité d'origine, usure et historique, sur le Bureau.", "powercfg /batteryreport /output \"%USERPROFILE%\\Desktop\\batterie.html\"", Cmd, Caution);
            A("energy", "Rapport d'énergie", "Observe la machine 60 s et liste ce qui empêche les économies d'énergie.", "powercfg /energy /output \"%USERPROFILE%\\Desktop\\energie.html\"", Cmd, Caution, true);
            A("sleepstudy", "Rapport de veille", "Décharge en veille moderne, sur 7 jours.", "powercfg /sleepstudy /output \"%USERPROFILE%\\Desktop\\veille.html\"", Cmd, Caution, true);
            A("wakeup", "Dernière cause de réveil", "Ce qui a sorti la machine de veille.", "powercfg /lastwake", Cmd);
            A("waketimers", "Minuteurs de réveil", "Tâches autorisées à réveiller le PC.", "powercfg /waketimers", Cmd, Safe, true);
            A("powerreq", "Ce qui empêche la veille", "Pilotes et processus qui maintiennent l'écran ou le système actif.", "powercfg /requests", Cmd, Safe, true);
            A("powerplans", "Modes d'alimentation", "Plans disponibles et plan actif.", "powercfg /list", Cmd);
            A("ultimate", "Activer le plan Performances optimales", "Ajoute le plan caché Ultimate Performance.", "powercfg -duplicatescheme e9a42b02-d5df-448d-aa00-03f14749eb61", Cmd, Caution, true);
            A("hiber-off", "Désactiver l'hibernation", "Supprime hiberfil.sys, libère plusieurs Go. Désactive aussi le démarrage rapide.", "powercfg /hibernate off", Cmd, Caution, true);
            A("hiber-on", "Activer l'hibernation", "Rétablit hiberfil.sys et le démarrage rapide.", "powercfg /hibernate on", Cmd, Caution, true);
            A("drivers-list", "Lister les pilotes tiers", "Paquets oem*.inf présents dans le magasin de pilotes.", "pnputil /enum-drivers", Cmd);
            A("drivers-export", "Sauvegarder tous les pilotes", "Copie les pilotes tiers vers un dossier, utile avant réinstallation.", "mkdir \"{path}\" 2>nul & pnputil /export-driver * \"{path}\"", Cmd, Caution, true, new ActParam("path", "Dossier de destination", "C:\\PilotesExport"));
            A("devices-bad", "Périphériques en erreur", "Tout ce que le Gestionnaire de périphériques marque d'un point d'exclamation.", "Get-CimInstance Win32_PnPEntity | Where-Object ConfigManagerErrorCode -ne 0 | Select-Object Name,ConfigManagerErrorCode,DeviceID | Format-List | Out-String -Width 200", Ps);
            A("usb-history", "Historique des clés USB", "Périphériques de stockage USB déjà branchés sur ce poste.", "Get-ItemProperty 'HKLM:\\SYSTEM\\CurrentControlSet\\Enum\\USBSTOR\\*\\*' -ErrorAction SilentlyContinue | Select-Object FriendlyName,PSChildName | Format-Table -AutoSize | Out-String -Width 200", Ps);
            A("ram-slots", "Barrettes mémoire", "Fabricant, capacité, fréquence et emplacement de chaque barrette.", "Get-CimInstance Win32_PhysicalMemory | Select-Object BankLabel,DeviceLocator,Manufacturer,PartNumber,@{n='Go';e={$_.Capacity/1GB}},ConfiguredClockSpeed | Format-Table -AutoSize | Out-String -Width 200", Ps);
            A("bios", "BIOS et carte mère", "Version et date du BIOS, modèle de carte mère, numéro de série.", "Get-CimInstance Win32_BIOS | Format-List Manufacturer,SMBIOSBIOSVersion,ReleaseDate,SerialNumber | Out-String; Get-CimInstance Win32_BaseBoard | Format-List Manufacturer,Product,Version,SerialNumber | Out-String", Ps);
            A("oem-key", "Clé de licence OEM (BIOS)", "Clé Windows inscrite dans le firmware, si elle existe.", "(Get-CimInstance SoftwareLicensingService).OA3xOriginalProductKey", Ps, Safe, true);
            A("thermal", "Température ACPI", "Sonde thermique exposée par le firmware (pas toujours disponible).", "Get-CimInstance -Namespace root/wmi MSAcpi_ThermalZoneTemperature | ForEach-Object { '{0} : {1:N1} °C' -f $_.InstanceName, (($_.CurrentTemperature / 10) - 273.15) }", Ps, Safe, true);
            A("sound", "Panneau Son", "Sorties et entrées audio, périphérique par défaut, sorties désactivées.", "mmsys.cpl", Launch);
            A("sound-settings", "Paramètres de son", "Sortie et entrée par défaut, volume général, sourdine et volume par application.", "ms-settings:sound", Launch);
            A("audio-restart", "Redémarrer les services audio", "Relance le service Audio Windows et son générateur de points de terminaison : rétablit souvent un son disparu.", "net stop audiosrv /y & net stop AudioEndpointBuilder /y & net start AudioEndpointBuilder & net start audiosrv", Cmd, Caution, true);
            A("usb-suspend-off", "Désactiver la veille sélective USB", "Sur le plan d'alimentation actif, secteur et batterie : les périphériques USB ne sont plus mis en veille.", "powercfg /setacvalueindex SCHEME_CURRENT 2a737441-1930-4402-8d77-b2bebba308a3 48e6b7a6-50f5-4782-a5d4-53bb8f07e226 0 & powercfg /setdcvalueindex SCHEME_CURRENT 2a737441-1930-4402-8d77-b2bebba308a3 48e6b7a6-50f5-4782-a5d4-53bb8f07e226 0 & powercfg /setactive SCHEME_CURRENT", Cmd, Caution);
            A("vcredist", "Installer Visual C++ 2015-2022", "Bibliothèques Microsoft x64 et x86 dont dépendent beaucoup d'applications, via winget.", "winget install --id Microsoft.VCRedist.2015+.x64 -e --silent --accept-package-agreements --accept-source-agreements & winget install --id Microsoft.VCRedist.2015+.x86 -e --silent --accept-package-agreements --accept-source-agreements", Cmd, Caution);

            Cat("Réseau", "\uE839");
            A("ipconfig", "Configuration IP complète", "Adresses, passerelles, DNS, baux DHCP de toutes les cartes.", "ipconfig /all");
            A("flushdns", "Vider le cache DNS", "Oublie les résolutions en cache.", "ipconfig /flushdns", Cmd, Caution);
            A("displaydns", "Afficher le cache DNS", "Ce que la machine a résolu récemment.", "ipconfig /displaydns");
            A("renew", "Renouveler le bail DHCP", "Relâche puis redemande une adresse.", "ipconfig /release & ipconfig /renew", Cmd, Danger, true);
            A("ping", "Ping", "Quatre échos vers une cible.", "ping {host}", Cmd, Safe, false, Host());
            A("tracert", "Traceroute", "Chaque routeur jusqu'à la cible, sans résolution de noms.", "tracert -d {host}", Cmd, Safe, false, Host());
            A("pathping", "Pathping", "Perte de paquets par saut, sur 5 minutes environ.", "pathping -n {host}", Cmd, Safe, false, Host());
            A("nslookup", "Résolution DNS", "Interroge le DNS configuré.", "nslookup {host}", Cmd, Safe, false, Host("microsoft.com"));
            A("portcheck", "Tester un port TCP", "Vérifie qu'un service répond sur un port.", "Test-NetConnection -ComputerName '{host}' -Port {port} | Format-List ComputerName,RemoteAddress,RemotePort,TcpTestSucceeded,PingSucceeded | Out-String", Ps, Safe, false, Host("microsoft.com"), new ActParam("port", "Port", "443"));
            A("netstat", "Connexions et ports", "Connexions TCP et écoutes, avec le PID propriétaire.", "netstat -ano");
            A("netstat-b", "Ports par programme", "Comme netstat, avec le nom de l'exécutable.", "netstat -anob", Cmd, Safe, true);
            A("listeners", "Ports en écoute", "Ports ouverts et processus associés.", "Get-NetTCPConnection -State Listen | Sort-Object LocalPort | Select-Object LocalAddress,LocalPort,OwningProcess,@{n='Process';e={(Get-Process -Id $_.OwningProcess -ErrorAction SilentlyContinue).ProcessName}} | Format-Table -AutoSize | Out-String -Width 200", Ps);
            A("arp", "Table ARP", "Voisins connus sur le réseau local.", "arp -a");
            A("route", "Table de routage", "Routes IPv4 et IPv6.", "route print");
            A("net-reset", "Réinitialiser la pile réseau", "Winsock, TCP/IP, cache DNS. Redémarrage nécessaire. Efface les configurations IP statiques.", "netsh winsock reset & netsh int ip reset & netsh int ipv6 reset & ipconfig /flushdns", Cmd, Danger, true);
            A("wifi-report", "Rapport Wi-Fi", "Historique des connexions et échecs sur 3 jours, en HTML.", "netsh wlan show wlanreport", Cmd, Caution, true);
            A("wifi-profiles", "Profils Wi-Fi enregistrés", "Réseaux mémorisés par le poste.", "netsh wlan show profiles");
            A("wifi-iface", "État de la carte Wi-Fi", "Signal, canal, débit, BSSID.", "netsh wlan show interfaces");
            A("wifi-networks", "Réseaux Wi-Fi visibles", "Réseaux à portée avec canal et signal.", "netsh wlan show networks mode=bssid");
            A("fw-status", "État du pare-feu", "Profils actifs et paramètres.", "netsh advfirewall show allprofiles");
            A("fw-reset", "Réinitialiser le pare-feu", "Rétablit les règles d'origine, supprime toutes les règles personnalisées.", "netsh advfirewall reset", Cmd, Danger, true);
            A("proxy", "Proxy système", "Proxy WinHTTP et proxy utilisateur.", "netsh winhttp show proxy & reg query \"HKCU\\Software\\Microsoft\\Windows\\CurrentVersion\\Internet Settings\" /v ProxyServer & reg query \"HKCU\\Software\\Microsoft\\Windows\\CurrentVersion\\Internet Settings\" /v ProxyEnable");
            A("proxy-reset", "Supprimer le proxy WinHTTP", "Corrige une sortie Internet bloquée par un proxy résiduel.", "netsh winhttp reset proxy", Cmd, Caution, true);
            A("hosts", "Afficher le fichier hosts", "Redirections DNS locales, cible classique des maliciels.", "type %WINDIR%\\System32\\drivers\\etc\\hosts");
            A("shares", "Partages SMB de ce poste", "Dossiers partagés et chemins.", "net share");
            A("smb-sessions", "Sessions SMB ouvertes", "Qui est connecté à ce poste.", "Get-SmbSession | Format-Table ClientComputerName,ClientUserName,NumOpens -AutoSize | Out-String -Width 200", Ps, Safe, true);
            A("smb-mapped", "Lecteurs réseau", "Lecteurs mappés de la session.", "net use");
            A("ncpa", "Connexions réseau", "Le panneau classique des cartes.", "ncpa.cpl", Launch);

            Cat("Disques", "\uEDA2");
            A("volumes", "Volumes et espace", "Système de fichiers, taille, espace libre.", "Get-Volume | Sort-Object DriveLetter | Format-Table DriveLetter,FileSystemLabel,FileSystem,HealthStatus,@{n='Go';e={[math]::Round($_.Size/1GB,1)}},@{n='Libre Go';e={[math]::Round($_.SizeRemaining/1GB,1)}} -AutoSize | Out-String -Width 200", Ps);
            A("physdisks", "Disques physiques", "Type, bus, santé, firmware.", "Get-PhysicalDisk | Format-Table FriendlyName,MediaType,BusType,HealthStatus,OperationalStatus,FirmwareVersion,@{n='Go';e={[math]::Round($_.Size/1GB)}} -AutoSize | Out-String -Width 200", Ps);
            A("partitions", "Partitions", "Style GPT/MBR et partitions de chaque disque.", "Get-Disk | Format-Table Number,FriendlyName,PartitionStyle,ProvisioningType -AutoSize | Out-String -Width 200; Get-Partition | Format-Table DiskNumber,PartitionNumber,DriveLetter,Type,@{n='Go';e={[math]::Round($_.Size/1GB,2)}} -AutoSize | Out-String -Width 200", Ps);
            A("trim", "Vérifier le TRIM", "0 signifie que TRIM est actif sur NTFS.", "fsutil behavior query DisableDeleteNotify");
            A("optimize", "Optimiser les volumes", "TRIM sur SSD, défragmentation sur HDD.", "defrag /C /O /H /U", Cmd, Caution, true);
            A("dirty", "Volume marqué sale ?", "Si oui, chkdsk s'exécutera au démarrage.", "fsutil dirty query C:", Cmd, Safe, true);
            A("cipher-free", "Effacer l'espace libre d'un volume", "Écrase l'espace libre pour rendre irrécupérables les fichiers déjà supprimés. Long sur un grand disque.", "cipher /w:{drive}", Cmd, Danger, false, new ActParam("drive", "Lecteur (ex. C:\\)", "C:\\"));
            A("cleanmgr", "Nettoyage de disque Windows", "L'outil natif avec son interface.", "cleanmgr.exe", Launch);
            A("storage", "Assistant de stockage", "Page Paramètres dédiée.", "ms-settings:storagesense", Launch);
            A("diskmgmt", "Gestion des disques", "Console de partitionnement.", "diskmgmt.msc", Launch);

            Cat("Sécurité", "\uEA18");
            A("defender-scan", "Analyse rapide Defender", "Analyse rapide des zones critiques.", "& \"$env:ProgramFiles\\Windows Defender\\MpCmdRun.exe\" -Scan -ScanType 1", Ps, Caution);
            A("defender-full", "Analyse complète Defender", "Analyse tout le disque, plusieurs heures possibles.", "& \"$env:ProgramFiles\\Windows Defender\\MpCmdRun.exe\" -Scan -ScanType 2", Ps, Caution);
            A("defender-update", "Mettre à jour les signatures", "Force la récupération des définitions.", "& \"$env:ProgramFiles\\Windows Defender\\MpCmdRun.exe\" -SignatureUpdate", Ps, Caution);
            A("defender-status", "État de Defender", "Protections actives et âge des signatures.", "Get-MpComputerStatus | Format-List AMRunningMode,RealTimeProtectionEnabled,AntivirusSignatureAge,AntivirusSignatureLastUpdated,QuickScanAge,FullScanAge,IsTamperProtected | Out-String", Ps);
            A("defender-threats", "Menaces détectées", "Historique des détections.", "Get-MpThreatDetection | Select-Object InitialDetectionTime,ProcessName,ThreatID,@{n='Ressources';e={$_.Resources -join '; '}} | Format-List | Out-String -Width 200", Ps, Safe, true);
            A("mrt", "Outil de suppression de logiciels malveillants", "L'outil MSRT livré avec Windows.", "mrt.exe", Launch);
            A("browser-policies", "Stratégies imposées aux navigateurs", "Extensions, page d'accueil et moteur de recherche imposés à Chrome, Edge, Brave et Firefox par le registre.", "foreach ($h in 'HKLM','HKCU') { foreach ($p in 'Google\\Chrome','Microsoft\\Edge','BraveSoftware\\Brave','Mozilla\\Firefox') { $k = \"${h}:\\SOFTWARE\\Policies\\$p\"; if (Test-Path $k) { '== ' + $k; Get-ChildItem $k -Recurse -ErrorAction SilentlyContinue | ForEach-Object { '  ' + $_.Name; $_ | Get-ItemProperty | Out-String -Width 200 }; Get-ItemProperty $k | Out-String -Width 200 } } }", Ps);
            A("bitlocker", "État BitLocker", "Protection et méthode de chiffrement des volumes.", "manage-bde -status", Cmd, Safe, true);
            A("bitlocker-key", "Afficher la clé de récupération", "Protecteurs du volume C:, avec le mot de passe de récupération.", "manage-bde -protectors -get C:", Cmd, Danger, true);
            A("tpm", "État du TPM", "Présence, version et activation.", "Get-Tpm | Format-List | Out-String", Ps, Safe, true);
            A("secureboot", "État de Secure Boot", "Vérifie l'activation en UEFI.", "Confirm-SecureBootUEFI", Ps, Safe, true);
            A("local-admins", "Administrateurs locaux", "Membres du groupe Administrateurs.", "Get-LocalGroupMember -SID 'S-1-5-32-544' | Format-Table Name,ObjectClass,PrincipalSource -AutoSize | Out-String -Width 200", Ps);
            A("local-users", "Comptes locaux", "Comptes, état et dernière connexion.", "Get-LocalUser | Format-Table Name,Enabled,LastLogon,PasswordLastSet,PasswordRequired -AutoSize | Out-String -Width 200", Ps);
            A("logons", "Sessions ouvertes", "Utilisateurs actuellement connectés.", "query user");
            A("audit-policy", "Stratégie d'audit", "Ce qui est journalisé par Windows.", "auditpol /get /category:*", Cmd, Safe, true);
            A("password-policy", "Stratégie de mots de passe", "Longueur, âge, verrouillage.", "net accounts");
            A("cert-expiring", "Certificats machine expirant bientôt", "Certificats du magasin local arrivant à échéance sous 60 jours.", "Get-ChildItem Cert:\\LocalMachine\\My | Where-Object { $_.NotAfter -lt (Get-Date).AddDays(60) } | Format-Table Subject,NotAfter,Thumbprint -AutoSize | Out-String -Width 220", Ps);
            A("sigcheck-sys", "Pilotes non signés", "Vérifie la signature des fichiers système (interface native).", "sigverif.exe", Launch);
            A("verifier", "Pilotes chargés", "Pilotes en mémoire avec leur date.", "driverquery /v /fo table");

            Cat("Domaine et stratégies", "\uE716");
            A("gpresult", "Stratégies appliquées", "Résumé des GPO pour l'ordinateur et l'utilisateur.", "gpresult /r", Cmd, Safe, true);
            A("gpresult-html", "Rapport GPO détaillé", "Rapport HTML complet sur le Bureau.", "gpresult /h \"%USERPROFILE%\\Desktop\\gpo.html\" /f", Cmd, Caution, true);
            A("gpupdate", "Forcer les stratégies", "Réapplique toutes les GPO.", "gpupdate /force", Cmd, Caution);
            A("dc-find", "Contrôleur de domaine", "Quel DC ce poste utilise.", "nltest /dsgetdc:%USERDNSDOMAIN%");
            A("secure-channel", "Canal sécurisé", "Vérifie la relation d'approbation avec le domaine.", "Test-ComputerSecureChannel -Verbose", Ps, Safe, true);
            A("whoami", "Identité et groupes", "Compte courant, groupes, privilèges.", "whoami /all");
            A("dsreg", "État Entra ID", "Jonction Azure AD, Entra ou hybride.", "dsregcmd /status");
            A("time-status", "Synchronisation de l'heure", "Source NTP et dernier écart. Un décalage casse Kerberos.", "w32tm /query /status", Cmd, Safe, true);
            A("time-resync", "Resynchroniser l'heure", "Force une synchronisation immédiate.", "w32tm /resync", Cmd, Caution, true);
            A("klist", "Tickets Kerberos", "Tickets de la session.", "klist");
            A("klist-purge", "Purger les tickets Kerberos", "Force un nouvel échange avec le DC.", "klist purge", Cmd, Caution);
            A("credman", "Identifiants enregistrés", "Noms des cibles du Gestionnaire d'identifiants.", "cmdkey /list");

            Cat("Processus et système", "\uE9D9");
            A("tasklist", "Processus en cours", "Liste complète avec mémoire.", "tasklist /v");
            A("task-svc", "Services par processus", "Les services hébergés par chaque svchost.", "tasklist /svc");
            A("tasks-sched", "Tâches planifiées actives", "Tâches hors Microsoft avec leur programme.", "Get-ScheduledTask | Where-Object { $_.State -ne 'Disabled' -and $_.TaskPath -notlike '\\Microsoft\\*' } | Select-Object TaskPath,TaskName,State,@{n='Action';e={$_.Actions.Execute}} | Format-Table -AutoSize | Out-String -Width 220", Ps);
            A("installed", "Logiciels installés", "Depuis le registre, machine et utilisateur.", "Get-ItemProperty 'HKLM:\\Software\\Microsoft\\Windows\\CurrentVersion\\Uninstall\\*','HKLM:\\Software\\Wow6432Node\\Microsoft\\Windows\\CurrentVersion\\Uninstall\\*','HKCU:\\Software\\Microsoft\\Windows\\CurrentVersion\\Uninstall\\*' -ErrorAction SilentlyContinue | Where-Object DisplayName | Sort-Object DisplayName | Select-Object DisplayName,DisplayVersion,Publisher,InstallDate | Format-Table -AutoSize | Out-String -Width 220", Ps);
            A("features", "Fonctionnalités Windows actives", "Composants optionnels installés.", "dism /online /get-features /format:table | findstr /i \"Activ Enabled\"", Cmd, Safe, true);
            A("activation", "État de l'activation", "Type de licence et expiration.", "cscript //nologo %WINDIR%\\System32\\slmgr.vbs /dli");
            A("env", "Variables d'environnement", "Variables de la session.", "set");
            A("boot-time", "Durée du dernier démarrage", "Temps de boot mesuré par Windows.", "Get-WinEvent -FilterHashtable @{LogName='Microsoft-Windows-Diagnostics-Performance/Operational';Id=100} -MaxEvents 5 | ForEach-Object { '{0}  démarrage en {1:N1} s' -f $_.TimeCreated, (([xml]$_.ToXml()).Event.EventData.Data | Where-Object Name -eq 'BootTime').'#text' / 1000 }", Ps, Safe, true);
            A("reboot-history", "Historique des redémarrages", "Arrêts, redémarrages et leur cause.", "Get-WinEvent -FilterHashtable @{LogName='System';Id=1074,6005,6006,6008} -MaxEvents 30 | Select-Object TimeCreated,Id,@{n='Message';e={($_.Message -split \"`n\")[0]}} | Format-Table -AutoSize | Out-String -Width 220", Ps);
            A("perfreport", "Rapport de performance", "Collecte 60 s puis ouvre le rapport système complet.", "perfmon /report", Cmd, Caution, true);
            A("reliability", "Moniteur de fiabilité", "La frise de stabilité de Windows.", "perfmon.exe /rel", Launch);
            A("resmon", "Moniteur de ressources", "CPU, disque, réseau et mémoire par processus.", "resmon.exe", Launch);
            A("reboot-now", "Redémarrer dans 60 secondes", "Redémarrage avec délai de grâce annulable par l'action suivante.", "shutdown /r /t 60 /c \"Redémarrage demandé depuis Vigie\"", Cmd, Danger);
            A("reboot-cancel", "Annuler le redémarrage", "Abandonne un arrêt programmé.", "shutdown /a", Cmd, Caution);
            A("reboot-uefi", "Redémarrer vers le BIOS/UEFI", "Ouvre le firmware au prochain démarrage.", "shutdown /r /fw /t 10", Cmd, Danger, true);
            A("reboot-advanced", "Redémarrer vers les options avancées", "Ouvre WinRE : réparation, invite de commandes, restauration.", "shutdown /r /o /t 10", Cmd, Danger, true);

            Cat("Impression", "\uE749");
            A("spool-restart", "Redémarrer le spouleur", "Débloque l'impression sans toucher à la file.", "net stop spooler /y & net start spooler", Cmd, Caution, true);
            A("spool-purge", "Vider la file d'impression", "Supprime tous les travaux en attente.", "net stop spooler /y & del /q /f \"%WINDIR%\\System32\\spool\\PRINTERS\\*\" & net start spooler", Cmd, Danger, true);
            A("printers", "Imprimantes installées", "Pilote, port et état.", "Get-Printer | Format-Table Name,DriverName,PortName,PrinterStatus,Shared -AutoSize | Out-String -Width 200", Ps);
            A("printui", "Pilotes d'impression", "Serveur d'impression local.", "printui.exe /s /t2", Launch);

            E("Les plus utilisés", ("taskmgr", "\uE9D9"), ("devmgmt", "\uE950"), ("control", "\uE8A9"), ("settings", "\uE713"),
                ("lusrmgr", "\uE716"), ("netplwiz", "\uE77B"), ("services", "\uE9F5"), ("eventvwr", "\uE7C3"));
            E("Système", ("compmgmt", "\uE770"), ("sysdm", "\uE772"), ("msconfig", "\uE9E9"), ("regedit", "\uE943"));
            E("Matériel et disques", ("diskmgmt", "\uEDA2"), ("cleanmgr", "\uE74D"), ("msinfo", "\uE946"), ("printers-ui", "\uE749"));
            E("Comptes et sécurité", ("otherusers", "\uE8FA"), ("gpedit", "\uE8D7"), ("secpol", "\uE72E"), ("wf", "\uEA18"));
            E("Dépannage", ("winupdate", "\uE895"), ("appwiz", "\uE7B8"), ("rstrui", "\uE777"), ("quickassist", "\uE897"));
            E("Réseau et consoles", ("ncpa", "\uE839"), ("mstsc", "\uE7F4"), ("cmd", "\uE756"), ("ps", "\uE756"));
        }
    }
}

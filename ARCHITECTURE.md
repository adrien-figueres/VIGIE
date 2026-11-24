# Vigie : architecture et conventions

Application WPF **.NET Framework 4.7.2**, C# 12, **aucun paquet NuGet**, un seul `.exe`. Interface intégralement en français.

## Principes non négociables

1. **Portable** : rien n'est écrit dans le profil, le registre ou `%TEMP%` pour le fonctionnement de Vigie. Seule exception : `Settings` (à côté de l'exe), et ce que l'utilisateur demande explicitement. Deux écritures au registre, toutes deux sous HKCU et retirées par le mode Fantôme : l'option `LogonRestore`, et le repère d'horloge de la licence (voir Comptes et offres).
2. **La machine diagnostiquée d'abord** : pas de polling lourd. Tout travail long part en tâche de fond, et s'arrête quand la page est quittée s'il n'a pas d'intérêt hors page (`IPage.OnLeave`).
3. **Vigie tourne sans droits admin** (`asInvoker`). Une fonction qui exige l'élévation reste visible, et explique ou propose `Elevation.Relaunch(Nav.CurrentId)`. Tester `Elevation.IsAdmin`. La marque commune est le cadenas gris `Visual/AdminMark`, sous le bandeau de relance de `MainWindow`.
4. **Aucune action destructive sans confirmation** (`Dlg.Confirm(..., Risk.Danger)`), et toute modification de la machine est tracée dans la Boîte noire (`Journal`).
5. **Tolérance aux pannes** : une API absente (WMI cassé, Server, édition Famille, cmdlet manquante) doit donner un état « indisponible », jamais une exception.

## Arborescence

| Dossier | Rôle |
| --- | --- |
| `Core/` | Services sans UI : `Sh`, `Json`, `Row`, `Settings`, `Elevation`, `ElevatedDrop` (dépôt de fichier sur une fenêtre élevée), `MacVendors` (fabricants d'après l'OUI, table locale), `Telemetry`, `Journal`, `Health`, `ThemeManager`, `Nav`, `Toast`, `Dlg`, `ActionRunner`, `ActionCatalog` (commandes, et `Essentials` : les tuiles d'accueil de l'Arsenal), `ActionNotes` (conséquences par action), `Fmt` |
| `Core/` (métier) | `DebloatCatalog`, `DiskManager` (partitions et volumes), `ThreatIntel` et `ApiVault` (réputation, clés chiffrées), `SecurityAudit`, `ScanEngine`, `FirewallPlan` (validation et scripts du pare-feu : logique pure), `Firewall` (lecture et netsh), `ToolFetcher` (outils téléchargés et signatures), `NetTools`, `SysTools`, `Drivers*` (repris de DriversVerifier) |
| `Core/Term/` | Terminal sans WPF : `ConPty` (processus et pseudo-console), `VtParser` (flux), `VtGrid` (écran et historique), `TermSession` (assemblage, filtre de collage) |
| `Core/Virt/` | Virtualisation : `Wsl` (pilotage de wsl.exe), `HyperV` (état du moteur, cycle de vie, instantanés, création), `VirtElevation` (scripts élevés sans relancer Vigie), `OsCatalog` (systèmes et sources), `IsoFetcher` (téléchargement vérifié), `VmNetPlan` (schéma réseau : logique pure), `VmNet` (lecture et application), `Hcn` (réseaux NAT de Windows), `LogonRestore` (option de recréation à l'ouverture de session), `DockerProbe` (Docker de l'hôte et des VM), `Pkg` (packs, scripts et lecture des gestionnaires de paquets : logique pure), `PkgTarget` (exécution dans une distribution WSL ou une VM), `VmKeys` (clé SSH propre à chaque VM), `Sdn` (zones SDN façon Proxmox : logique pure), `SdnRun` (mise en place des zones), `DockerNets` (création de réseaux Docker : contrôle et arguments) |
| `Core/Connect/` | Connexions : `ConnModel` (sessions, dossiers, catalogue des protocoles et de leurs réglages, contrats `IRemoteFs` et `ITermTransport`), `ConnVault` (coffre chiffré), `AskPass` (relais SSH_ASKPASS), `SshLaunch` (configuration ssh, tunnels, shells locaux, Mosh), `ConnSecurity` (risques d'une session, import des machines du poste), `Sftp` `FtpFs` `S3Fs` `LocalFs` (fichiers), `Telnet` `Rlogin` `Serial` (terminaux), `Launchers` (RDP, VNC, XDMCP, navigateur) |
| `Core/Sched/` | Planificateur : `SchedModel` (définitions, textes et contrôles de saisie : logique pure), `SchedXml` (lecture et écriture du XML des tâches), `Scheduler` (interface COM Schedule.Service), `SchedTemplates` (modèles préconfigurés), `VigieJobs` (travaux de Vigie sans fenêtre et leur historique) |
| `Core/Ad/` | Active Directory (mode Serveur AD) : `AdModel` (objets, textes, et `AdNames` : échappement LDAP et contrôles de noms), `AdSession` (connexion signée et chiffrée, lectures), `AdEdits` (écritures, partie de `AdSession`), `GpoFiles` (réglages lus dans SYSVOL, `SmbShare`), `DeployScripts` (scripts déployés sur les postes) |
| `Core/Licensing/` | Comptes et offres : `Entitlements` (la grille des offres), `Gate` (contrôle à l'usage), `LicenseManager` (état), `LicenseToken` (vérification), `AccountClient` (appels à l'API du site), `LicenseStore` (session DPAPI, empreinte d'appareil), `LicenseConfig` (valeurs publiques) |
| `docs/MISE-EN-SERVICE-COMPTES.md` | Serveur : l'API de licence et de paiement vit dans le dépôt du site, guide de mise en service |
| `Visual/` | Contrôles dessinés : `LivingBackground`, `Scenes`, `Constellation`, `Sparkline`, `Ring`, `TerminalView`, `VmConsole` |
| `Views/` | `MainWindow` (shell), `ActionTip` (info-bulle commune), `Views/Pages/*Page` (une page par module), `DriversView` (onglet de `SystemPage`) |
| `Themes/Styles.xaml` | Design system |

## Écrire une page

- `UserControl` dans le namespace `Vigie.Views.Pages`, fichiers `Views/Pages/XxxPage.xaml(.cs)`, constructeur sans argument.
- Exemple de référence le plus simple : `ArsenalPage`. Avec télémétrie et `IPage` : `HomePage`.
- Implémenter `IPage` si la page démarre quelque chose à l'ouverture. **`OnEnter` est rappelé à chaque retour sur la page** : ne relancer un scan que s'il n'a jamais tourné.
- La page occupe une zone d'environ 1320×690 DIP minimum 1000×510 : prévoir défilement et colonnes `*`. Ne pas gérer de marge extérieure.
- En-tête standard : `TextBlock Style="{StaticResource T.Page}"` + sous-titre `T.Sub`, boutons alignés à droite sur la même ligne.
- Un fond (`Glass`) par bloc. Ne pas imbriquer de `Glass` ; à l'intérieur, utiliser `Tile`.
- Toujours un état vide et un état de chargement parlants, jamais une zone blanche.
- Assistant pas à pas : `StepWizard` (pages de réglage numérotées puis mise en place suivie tâche par tâche, journalisée dans la Boîte noire). Une page fournit `Build` et `Validate` ; une tâche rend null ou la raison de son échec. Après un échec, Reprendre ne refait pas les tâches réussies : chaque tâche doit donc supporter d'être relancée. L'hôte remplace son contenu par l'assistant et le remet à `Closed`. Lisibilité : « Étape x sur y » et barre en segments en tête de page, bouton « Suivant : <étape> », choix de chaque page résumé sous elle dans le rail (`Summary`), description de chaque tâche tant qu'elle attend (`Hint`). `nested: true` quand l'hôte est déjà dans un `Glass` (les blocs deviennent des `Tile`). Assistants : `SdnWizard`, `DockerNetWizard`, `VmWizard` (onglet Machines virtuelles : système, ressources, stockage et réseau ; téléchargement vérifié, disque, démarrage, préparation cloud), `WslWizard` (bouton Installer une distribution : catalogue Microsoft, emplacement, options ; `Wsl.InstallLogged` suit la sortie de wsl.exe).

## Design system (Styles.xaml)

Couleurs **toujours** par `{DynamicResource ...}` pour suivre le thème, jamais de couleur en dur :
`B.Text B.Dim B.Accent B.Accent2 B.AccentSoft B.Good B.Warn B.Bad B.GoodSoft B.WarnSoft B.BadSoft B.Panel B.PanelHi B.Hover B.Stroke B.Input B.Bg B.Overlay B.OnAccent B.Gradient`.
En C# : `el.SetResourceReference(Prop, "B.Accent")`. Dans un dessin : `ThemeManager.Current` (+ `ThemeManager.Brush(c, alpha)`, `Alpha`, `Mix`) et s'abonner à `ThemeManager.Changed`.

- Texte : `T.Page` `T.Sub` `T.H2` `T.Body` `T.Label` `T.Num` `T.Mono` `T.Icon`
- Conteneurs : `Glass` `Tile` `Chip`
- Boutons : `Btn` `Btn.Primary` `Btn.Danger` `Btn.Ghost` `Btn.Icon`
- Stylés sans clé : `TextBox`, `CheckBox`, `RadioButton` (pastilles), `ComboBox`, `ProgressBar`, `TabControl`, `ListBox`, `DataGrid` (lecture seule, colonnes déclarées), `ContextMenu`, `ToolTip`, `ScrollBar`. `CheckBox Style="{StaticResource Toggle}"` donne un interrupteur.
- Polices : `FontUi` `FontNum` `FontMono` `FontIcon`. Icônes : glyphes **Segoe MDL2 Assets** (`&#xE721;`), à vérifier sur capture car certains codes sont vides.
- Contrôles : `v:Sparkline` (Values, Refresh()), `v:Ring` (Value 0..1, Stroke, Track, Thickness), avec `xmlns:v="clr-namespace:Vigie.Visual"`.

## Services

```csharp
// Exécution. Toujours asynchrone, jamais de .Wait() sur le fil UI.
ShResult r = await Sh.Cmd("ipconfig /all", onLine, ct);
ShResult r = await Sh.Ps("Get-Volume | ...", onLine, ct);       // PowerShell 5.1, sortie UTF-8
List<Row> rows = await Sh.PsRows("Get-Volume | Select-Object DriveLetter,Size");   // JSON normalisé en liste
rows[0].S("DriveLetter"); rows[0].N("Size"); rows[0].B("x"); rows[0].L("x"); rows[0].Rows("sub");
// Attention : les types énumérés sortent en nombre dans le JSON. Projeter avec [string]$_.Prop ou @{n='X';e={"$($_.X)"}}.

// Action visible et tracée, avec streaming dans la Boîte noire (ouvre le tiroir) :
await ActionRunner.Stream("Titre", ActKind.Ps, script);
await ActionRunner.Execute(ActionRunner.Find("sfc"));           // action du catalogue

Journal.Note("Titre", "détail", JournalLevel.Success);          // trace sans ouvrir le tiroir
var e = Journal.Begin("Titre"); e.Append("ligne"); e.Level = JournalLevel.Success;   // Begin ouvre le tiroir

Toast.Show("Message", ToastKind.Success);
bool ok = await Dlg.Confirm("Titre", "Message", "Supprimer", Risk.Danger);
string v = await Dlg.Prompt("Titre", "Libellé", "défaut");      // null si annulé

Nav.Go("network");     // ids : home domain triage arsenal debloat clean disks files network system planner virt connect security firewall events account settings
Fmt.Size(octets); Fmt.Rate(o); Fmt.Pct(ratio); Fmt.Span(timespan);
Health.Machine; Health.Signals; Health.Score; Health.Query(wql, scope);   // WMI simple
Telemetry.Cpu / Ram / RamUsed / RamTotal / NetDown / NetUp / Processes / Uptime; Telemetry.Tick (fil UI, 1 Hz)
```

Échappement : toute valeur issue de l'utilisateur ou de la machine (nom d'application, chemin, nom de carte) insérée dans un script doit être échappée. En PowerShell, la mettre entre apostrophes en doublant celles qu'elle contient (`'` devient `''`). En cmd, ne pas interpoler de valeur non contrôlée : préférer `Sh.Run(exe, args)` ou PowerShell.

DLL natives : `[assembly: DefaultDllImportSearchPaths(DllImportSearchPath.System32)]` (App.xaml.cs) limite tout `DllImport` à System32. Sans lui, une DLL déposée à côté de Vigie.exe serait chargée à la place de celle de Windows, avec les droits d'un Vigie élevé. Un `DllImport` vers une DLL hors System32 devra porter son propre attribut.

Dossier de l'exe : élevé, Vigie appelle `Elevation.ExeWriters` et affiche un avertissement si un compte autre que SYSTEM, les administrateurs ou TrustedInstaller peut modifier Vigie.exe ou son dossier (utilisateur compris, propriétaire compris, support FAT ou partage réseau). Un programme lancé avec le compte de l'utilisateur pourrait sinon échanger l'exe juste avant une relance élevée.

Lancement : jamais un outil Windows par son seul nom, Windows chercherait d'abord à côté de Vigie. Passer par `Sh.System32("outil.exe")`, `Sh.Explorer` ou `Sh.Locate`. `Sh.Run` démarre dans System32, car cmd cherche aussi ses commandes dans le dossier courant : les scripts n'utilisent donc que des chemins absolus.

Le code garde le style existant : français pour l'UI et les commentaires, commentaires rares qui expliquent le pourquoi, noms de symboles en anglais, C# concis.

## Terminal et virtualisation

Le flux d'un terminal vient de l'invité : il n'est pas digne de confiance. Règles à conserver :

- `VtGrid` ne répond qu'à DA et DSR. Une réponse est une frappe injectée dans le shell : n'en ajouter aucune sans raison forte. Le titre n'est jamais renvoyé, OSC 52 (presse-papiers) n'est pas réalisé.
- `PasteFilter` retire ESC et C1 : un texte collé ne doit pas pouvoir refermer le collage encadré.
- `VtParser` plafonne paramètres et chaînes.
- `ConPty.Dispose` suit un ordre imposé : ClosePseudoConsole sur son fil pendant que la lecture continue, tube de sortie fermé après, sinon blocage. Lecture et écriture ont chacune leur fil. Un Job « tué à la fermeture » évite tout orphelin.
- `wsl.exe` se lance par chemin absolu, jamais par nom : Windows chercherait d'abord à côté de Vigie. Noms et chemins passent par `Wsl.CheckName` et `Wsl.CheckPath`.
- Sa sortie est en UTF-16 : toujours passer par `Wsl.Run`.
- `TerminalView` redessine au plus 30 fois par seconde et seulement les lignes changées. Le texte arrive par `OnTextInput`, seul à gérer AZERTY et les touches mortes.
- `Elevation.Relaunch` refuse tant qu'un terminal est ouvert (`ConPty.Active`).
- UIPI bloque le dépôt OLE vers un processus élevé. `ElevatedDrop` passe par `WM_DROPFILES`, n'accepte que le premier chemin existant et ne le donne qu'à l'autopsie et à l'analyse hors ligne, en lecture seule.

- VmConsole héberge mstscax en liaison tardive, sur localhost:2179, délégation d'identifiants coupée et aucune redirection. L'instance est unique et jamais détruite : Dispose fige le fil UI par intermittence, même session fermée.
- L'écran se ferme quand on quitte l'onglet ou la page, car une fenêtre native supporte mal de sortir de l'arbre visuel, et revient au retour. La VM continue de tourner.
- Détacher et plein écran (`VmWindow`, fenêtre WinForms) : seul le cadre WinForms de VmConsole change de parent natif, le contrôle RDP garde sa fenêtre et la session continue ; la case du panneau ne bouge pas. Un écran détaché survit au changement de page ; la croix le rattache. Ctrl+Alt+Pause (ContainerHandledFullScreen) bascule le plein écran. Banc DEBUG : `--page=virt --tab=vm --screen=<VM>`.
- Une fenêtre native passe devant le WPF : VmConsole se masque seule quand Palette, DialogHost ou Drawer s'ouvre. Les actions Hyper-V utilisent Journal.Note, car Journal.Begin ouvrirait le tiroir.
- Les VM sont désignées par GUID, jamais par leur nom. Les noms de VM et d'instantanés et les chemins passent par une liste blanche avant d'entrer dans un script.
- Ajouter un système : une ligne dans OsCatalog.All. Le fichier d'empreintes doit venir de l'hôte officiel, sans redirection. IsoHosts ne protège pas l'intégrité, assurée par l'empreinte, SHA-256 ou SHA-512 selon ce que publie l'éditeur : il limite seulement les serveurs contactés, miroirs compris.
- IsoFetcher écrit dans un .part, le supprime en cas d'échec ou d'annulation et ne renomme qu'après contrôle de l'empreinte. Un serveur muet pendant 20 s est relancé en HTTP Range, cinq fois au plus : le CDN de Rocky cale souvent en plein fichier. ISO et disques vont dans un dossier choisi, jamais dans Vigie.data, effacé par le mode Fantôme.

### VM prêtes à l'emploi

Les entrées `Cloud` d'OsCatalog partent d'une image cloud officielle, sans installateur (`CloudVm`). Testé sur Hyper-V génération 2 avec Secure Boot : Ubuntu 24.04, Debian 13, AlmaLinux 9, Rocky Linux 9.

- `Qcow2` convertit l'image en VHD dynamique, puis `Convert-VHD` et `Resize-VHD` produisent le disque : le qcow2 est le seul format publié par les quatre éditeurs, et Vigie n'embarque pas qemu-img. Les offsets du fichier restent bornés, et les variantes inconnues (fichier de base, chiffrement, zstd, tout bit d'incompatibilité) sont refusées. La taille ne fait que grandir, cloud-init étend ensuite la partition.
- `CloudSeed` écrit un ISO `cidata` (source NoCloud de cloud-init) par IMAPI2FS, le moteur de gravure de Windows. Il crée le compte `vigie`, verrouillé : aucun mot de passe n'existe, ni par défaut ni à retenir. Accès SSH par clé seulement, `sudo` sans mot de passe.
- La clé d'hôte est générée par Vigie avant le premier démarrage. Sa partie publique entre dans `vm_known_hosts` sous l'alias `vm-<guid>` : `HostKeyAlias` identifie la VM quelle que soit l'adresse donnée par le DHCP, et aucune empreinte n'est acceptée à l'aveugle. `VmKeys.Options` donne les options ssh d'une VM.
- L'ISO contient cette clé privée. Dossier de travail et ISO ne sont lisibles que par le compte courant et le système (Hyper-V ajoute la VM), et `CloudVm.Finish` retire l'ISO dès que la VM répond avec la bonne clé d'hôte. `StoredVm.FirstBoot` reprend ce retrait si Vigie a été fermée entre-temps. Le chemin est relu sur Hyper-V, jamais gardé.
- En fin de premier démarrage, cloud-init se désactive (`/etc/cloud/cloud-init.disabled`), ce qui sert aussi de signal à `Finish`, et force l'écriture sur disque. Sinon, sans son ISO, cloud-init se croirait sur une nouvelle machine et remplacerait la clé d'hôte. Rocky (XFS) a montré l'autre piège : un reset juste après le provisionnement perd les écritures en attente.
- Limite assumée : la clé du compte vaut root dans la VM, puisque `sudo` n'a pas de mot de passe. Elle reste sur le poste, où un administrateur Hyper-V contrôle déjà la VM. Sur la console, le compte n'a pas de mot de passe : le bouton **Terminal** du panneau Paquets ouvre une session, d'où `sudo passwd vigie` en crée un si besoin.
- L'adresse vient de la table ARP de l'hôte, ces images n'ayant pas le service KVP de Hyper-V. Sur le Default Switch, l'hôte fait DHCP et la connaît. Sur un commutateur externe, elle peut rester inconnue tant que la VM n'a pas parlé à l'hôte : `Finish` échoue alors sans dommage et Paquets réessaie.

### Paquets des machines

`PkgPanel` sert aux deux onglets, WSL et VM : packs, recherche, paquets installés, mises à jour. apt, dnf, zypper, pacman et apk ; les VM Windows ne sont pas prises en charge.

- `PkgScripts` ne lit rien du système : il se teste sans machine. Ajouter un pack : une ligne dans `PkgCatalog.All`, avec les noms de chaque famille.
- Le script voyage en base64 (`echo … | base64 -d | sh`) : ni guillemet ni caractère spécial ne traverse la ligne de commande Windows ou le shell de l'invité. La sortie d'un invité est en UTF-8, pas en UTF-16 comme les messages de wsl.exe.
- WSL : `-u root --exec`, sans sudo. Sans `--exec`, wsl.exe passe par le shell de l'utilisateur, qui développerait les variables du script.
- `VmKeys` : une clé ed25519 par VM dans `Vigie.data\cles-vm`, accès limité au compte courant, refusée hors NTFS et ReFS locaux, retirée avec la VM. Le bouton **Autoriser Vigie** l'installe dans `authorized_keys` par une session `ssh -tt` sans `BatchMode` : ssh montre l'empreinte d'une machine inconnue (`StrictHostKeyChecking=ask`) et lit lui-même le mot de passe dans le terminal. Le reste du panneau tourne en `StrictHostKeyChecking=yes` : avec `accept-new`, la tentative automatique retiendrait l'empreinte avant que l'utilisateur ne la voie. Seule la lecture de Docker garde `accept-new`. La clé porte `no-port-forwarding`, `no-agent-forwarding` et `no-X11-forwarding`. Vigie ne touche pas à sudo.
- VM : SSH par clé (`DockerProbe.Stream`), à l'adresse lue par `VmNet.Read`. Si sudo exige un mot de passe, l'action tourne dans un `TerminalView` (`ssh -tt`) : l'utilisateur répond à sudo, Vigie ne demande ni ne garde aucun mot de passe. Le code de sortie ne remonte pas d'un terminal : on relit la liste des paquets.
- Noms de paquets par `PkgScripts.IsValidName`, jamais de tiret initial, même quand ils viennent de la machine, et sorties d'invité passées par `PkgScripts.Trim`.
- Pacman : installation par `-Syu`, car Arch ne prend pas en charge les mises à niveau partielles.
- Une image neuve n'a pas d'index de dépôts : la détection le signale (`INDEX=none`) et le panneau le lit tout de suite, sinon la recherche serait vide sans explication.

### Schéma réseau des VM

Le schéma relit toujours l'état réel (`NetSnapshot`). Les gestes s'accumulent dans un `NetDraft`, dessiné en pointillés, et `NetPlanner.Build` en tire le plan montré avant d'agir. `NetPlanner` ne lit rien du système : il se teste sans Hyper-V ni Docker.

- Un commutateur Hyper-V créé à la main n'a pas de DHCP : relier des VM ne leur donnerait aucune adresse. Le réseau NAT est donc un réseau ICS de HCN, comme le Default Switch, qui fournit DHCP, DNS et NAT sans service Vigie ni UAC.
- `Hcn.OwnSwitchFlag` vaut 0x20 et ne se change pas sans essai sur de vraies VM. Sans lui, le réseau se greffe sur le commutateur du Default Switch. 0x100 donne aussi un commutateur dédié, mais avec le filtre VFP : DHCP écoute, aucune trame des VM ne passe.
- Windows force ces réseaux en non persistants. `VmNet.Restore` les recrée sous le même GUID au démarrage de Vigie et à l'ouverture de l'onglet : les cartes des VM s'y rattachent seules. L'option `LogonRestore`, désactivée par défaut, ajoute une valeur HKCU `Run` qui lance `Vigie.exe --restore-vmnet` à l'ouverture de session : `App` passe alors directement à la recréation, sans fenêtre, sans télémétrie ni accès au serveur de licence, et s'arrête. Le résultat reste dans `Vigie.data\reseaux-vm-ouverture.txt`, relu par l'onglet, car le Journal meurt avec ce processus. Cette valeur est l'une des deux écritures de Vigie dans le registre, avec le repère d'horloge de la licence : le mode Fantôme la retire, et un Vigie élevé refuse de la poser, son HKCU pouvant être celui d'un autre compte. Une VM lancée par l'hôte avant l'ouverture de session reste hors de portée. Supprimer le réseau sous une VM en marche laisse son port incohérent jusqu'au prochain démarrage de la VM : le plan débranche toujours avant de supprimer.
- L'adresse d'un invité vient de la table ARP de l'hôte quand Hyper-V l'ignore, cas d'un Linux sans composants d'intégration.
- Docker : les plages proposées évitent ce qui est lu sur l'hôte et dans les VM, et toujours les pools par défaut (`DockerDefaults`). Une VM au Docker non lu compte pour ces pools. macvlan demande l'usurpation MAC, posée carte par carte, et une tranche `/29` par VM pour que deux moteurs ne distribuent pas les mêmes adresses.
- L'usurpation MAC fait oublier à Hyper-V le port de la VM jusqu'à sa prochaine trame sortante : le réseau Docker part par SSH avant elle, jamais après.
- SSH : clé uniquement (`BatchMode`), aucun agent ni tunnel prêté, empreintes dans `Vigie.data\vm_known_hosts` et non dans celui de l'utilisateur, car les adresses DHCP se réemploient. Une clé à phrase secrète demande ssh-agent.
- Ce qui revient d'un invité n'entre jamais dans un script : plages par `Cidr`, interfaces par liste blanche, le reste est seulement affiché. Le nom du réseau macvlan dérive du GUID. `reseaux-vm.json` sert à recréer des réseaux sans confirmation : il se revalide au chargement.
- `docker.exe` se lance par chemin connu, jamais par le PATH. Un Vigie élevé refuse celui du profil, écrivable sans droits.
- `NetCanvas.Press`, `Drag` et `Release` sont séparés de la souris : le banc passe par eux sur un bureau caché, où WPF ne peut pas lire de position de curseur.
- Pont : tirer un réseau vers l'hôte, ou le bouton **Pont**, crée un commutateur externe sur la carte physique choisie (`New-VMSwitch -NetAdapterName … -AllowManagementOS $true`). La carte est désignée par son index, relu et contrôlé (`-Physical`) dans le script élevé, jamais par un nom tapé. La création coupe le réseau de l'hôte quelques secondes : les étapes élevées consécutives sont regroupées sous une seule UAC.
- Cartes des VM : ajout forcé (`NewCards`), nom, VLAN, bande passante maximale et protections DHCP et routeur (`NicEdits`), appliqués par `Set-VMNetworkAdapter` sur la VM désignée par son GUID.
- Adresse fixe dans l'invité (`GuestNet`) : la sonde SSH reconnaît NetworkManager, Netplan, systemd-networkd ou ifupdown. Le changement part détaché (systemd-run, sinon nohup) avec une garde : sans le fichier `/var/lib/vigie/net/ok-<jeton>` que Vigie pose par SSH à la nouvelle adresse, l'ancienne configuration revient au bout de 120 s. Un invité non lu reçoit une étape manuelle avec la commande à taper. Les redirections suivent la nouvelle adresse.
- Redirections de ports (`PortForward`) : portproxy de Windows (service iphlpsvc) et règle de pare-feu `Vigie-VM-TCP-<port>` limitée au sous-réseau local et aux profils Privé et Domaine. L'état se relit dans `HKLM\SYSTEM\CurrentControlSet\Services\PortProxy`, sans élévation ; l'association port → VM est gardée dans `reseaux-vm.json`.

### Conteneurs et projets Compose

- Carte des conteneurs (`DockerMap`, `DockerCanvas`) : une colonne par moteur (hôte, distributions WSL 2 en marche, VM joignables par SSH), réseaux Docker en bus, projets Compose regroupés, ports publiés sur le réseau en orange. Docker Desktop partage un seul moteur avec ses distributions : l'identifiant du moteur évite de le montrer deux fois. Les modèles Go passent entre accents graves, sans guillemets, car la commande SSH est déjà entre guillemets. Ce que renvoie un moteur n'est qu'affiché ; un geste ne reprend que l'identifiant hexadécimal d'un conteneur ou un nom de projet validé.
- Projets (`ComposeKit`, `ComposeFiles`) : catalogue de douze services aux images épinglées. Sûr par défaut : bases et caches sur un réseau `back` interne sans port publié, ports publiés sur 127.0.0.1, `no-new-privileges`, limites de CPU et de mémoire, rotation des journaux, healthchecks, `${VAR:?}` pour refuser un démarrage sans secret.
- Secrets : 32 signes alphanumériques tirés sans biais. Le `.env` et `secrets/` naissent avec un ACL réservé au compte et au système (`VmKeys.SealedFile`) : jamais un instant lisibles par d'autres. En mode fichiers, les images qui l'acceptent lisent `*_FILE` dans `/run/secrets`. Une valeur saisie qui contient `$`, `#` ou une espace s'écrit entre apostrophes, pour que Compose ne l'interprète pas. `vigie-projet.json` ne garde aucun secret ; `.gitignore` reçoit `.env`, `secrets/` et `sauvegardes/`. Un fichier Compose écrit à la main s'ouvre aussi : Vigie le lance, contrôle ses secrets en clair, l'ACL et le `.gitignore` du `.env`, sans le réécrire.
- Lancement : `docker compose -p` depuis le dossier sur l'hôte ; `wslpath` dans une distribution ; sur une VM, le dossier part par `tar.exe | ssh` dans `~/vigie-projets/<nom>`, sans fichier temporaire, puis `.env` et `secrets/` y sont refermés. Le Makefile généré refait la même chose sans Vigie.
- La liste des projets connus est dans `Vigie.data\projets-compose.json`, le dossier par défaut sous le Hangar.
- Nouveau réseau (`DockerNetWizard`, bouton en haut de la carte ou sur une machine) : machine, type (pont, pont interne, macvlan hors Docker Desktop, overlay si Swarm), adressage, conteneurs à brancher, résumé avec les commandes exactes. `DockerNets` contrôle tout avant de construire la commande : nom en liste blanche, plages relues par `Cidr` et privées, interface parente en liste blanche, conteneurs par identifiant hexadécimal. Plage proposée en 10.80.x.0/24, hors des réserves de Docker. Le réseau porte l'étiquette `vigie.assistant=1`. Validé le 2026-11-04 sur Docker Desktop : création par l'assistant, pont interne avec plage des conteneurs et branchement par la même commande.

### Ressources

`HostResources` lit processeurs et mémoire des VM (`Get-VMMemory`) et contrôle un changement avant de l'appliquer : processeurs et mémoire au démarrage VM arrêtée, minimum à la baisse et maximum à la hausse en marche, multiples de 2 Mo, bornes de l'hôte. Le budget additionne le plus fort possible des VM en marche et le plafond de WSL, et prévient au-delà des trois quarts de la mémoire. Le plafond de WSL (`.wslconfig`) se règle dans `WslConfigPanel`, à droite du même onglet.

### Réseaux SDN

Vue **Réseaux SDN (Proxmox)** de Déployer (`SdnPanel`, ouverte sur son assistant `SdnWizard` ; le fermer mène aux zones), sur le modèle de Proxmox : une zone regroupe des réseaux (VNet) et leurs sous-réseaux, servis par une VM DNS. `Sdn` est la logique pure (contrôle, configuration du routeur, scripts Hyper-V, export Proxmox) et se teste sans Hyper-V ; `SdnRun` met en place. Zones dans `Vigie.data\reseaux-sdn.json`, revalidées au chargement comme une saisie, car elles repartent dans des scripts.

- Une zone = un commutateur privé `SDN <zone>`. Chaque réseau y est un VLAN (numéro interne en zone Simple, choisi en zone VLAN). Les VM rattachées ont une carte en VLAN d'accès, avec protections DHCP et routeur et sans usurpation MAC ; la carte du routeur est en trunk (`2-4094`, VLAN natif 1, que jamais un réseau ne porte).
- VM DNS : Debian 13 cloud (`CloudVm`), 1 vCPU, 1 Go, sortie sur le réseau choisi (Default Switch en général), par lequel Vigie la pilote en SSH. Sa carte de zone, à MAC fixe tirée dans 00:15:5D, n'est ajoutée qu'après le premier démarrage : avec deux cartes, cloud-init pourrait chercher son DHCP sur la mauvaise.
- Le routeur reçoit par SSH un script root qui retrouve ses cartes par MAC (cartes matérielles seulement : une interface VLAN porte la MAC de sa carte) et ne touche jamais à la sortie. systemd-networkd porte les VLAN (`*-vigie-zone-*`, `Type=ether` sur la carte), rechargé par `networkctl reload` et jamais redémarré ; nftables (`vigie-sdn.service`, table `inet vigie_sdn`) fait le SNAT par sous-réseau, l'isolation entre réseaux sur demande, et ferme DNS et DHCP côté sortie ; dnsmasq (`/etc/dnsmasq.d/vigie-sdn.conf`, contrôlé par `--test`) sert DHCP et DNS du domaine.
- DNS propagé : chaque carte rattachée entre dans dnsmasq par sa MAC (`dhcp-host`), avec le nom de la VM ou celui choisi, et une adresse réservée si demandée : le nom résout même si l'invité ne l'annonce pas. `RouterConfigKey` signale une configuration à renvoyer.
- Rattacher ajoute une carte (MAC fixe) ou déplace une carte existante, puis renvoie la configuration au routeur. Une VM créée par Vigie et joignable reçoit aussi le DHCP sur sa carte (NetworkManager, sinon networkd ciblé). Détacher retire une carte ajoutée par Vigie, débranche les autres.
- Export Proxmox : commandes `pvesh` de la zone (zone simple avec DHCP dnsmasq et SNAT, ou zone vlan sur `vmbr0`), à relire et lancer sur un nœud, avec la VM DNS à y recréer. Rien n'est envoyé.
- Assistant (`SdnWizard`, bouton Nouvelle zone) : zone, réseaux, VM DNS, machines à rattacher, résumé, puis tâches suivies une à une : enregistrement, création de la VM DNS (`SdnRun.CreateRouterVm`), premier démarrage (`BootRouter`), configuration (`Apply`), un rattachement par VM, vérification des baux. Une reprise garde la VM DNS déjà créée et ne double pas une carte déjà posée.
- Limites : l'hôte ne voit pas les sous-réseaux (pas de route ni de règle NRPT vers le routeur) ; une VM dont la seule carte est déplacée n'est plus joignable par Vigie. Validé le 2026-11-04 sur Hyper-V avec deux Debian 13 cloud (banc console qui pilote `SdnRun`) : routeur prêt en deux minutes, VLAN entre trunk et accès sur commutateur privé, DHCP, noms et enregistrements fixes résolus, Internet par le SNAT du routeur, réservation, retrait d'un réseau, détachement, redémarrage du routeur. Jamais essayé : export sur un vrai Proxmox, VM Alma ou Rocky (NetworkManager) rattachée, carte déplacée plutôt qu'ajoutée.

## Connexions

`ConnectPage` réunit des sessions mémorisées (SSH, SFTP, Telnet, Rsh/Rlogin, XDMCP, RDP, VNC, FTP/FTPS, série, dossier, shell local, navigateur, Mosh, S3), rangées en dossiers, chacune avec son icône et sa couleur. Ajouter un protocole : une entrée `ConnKindInfo` dans `ConnCatalog.All` (l'éditeur se construit d'après ses champs), puis son ouverture dans `ConnectPage.Open`.

- Coffre (`Vigie.data\connexions.coffre`) : tout est chiffré d'un bloc, adresses et noms compris, par une clé aléatoire de 512 bits (AES-256-CBC, puis HMAC-SHA256 sur en-tête et chiffré, vérifié avant de déchiffrer). La clé est enveloppée par DPAPI (ouverture sans question pour ce compte sur ce PC) et/ou par un mot de passe maître (PBKDF2-SHA256, 600 000 tours). Sans DPAPI, voler le dossier ou le compte ne suffit plus, et le coffre suit Vigie sur un autre poste. Écriture atomique (`File.Replace`, copie `.precedent`), ACL réservée au compte. Mode Fantôme : coffre en mémoire seulement.
- Les secrets d'une session sont à part (`ConnEntry.Secrets`) : jamais réaffichés par l'éditeur, jamais dans la Boîte noire, qui ne reçoit que le nom de la session et le protocole.
- SSH : toujours `ssh.exe` de System32 avec un fichier de configuration écrit pour la connexion (`-F`, dossier `Vigie.data\connexions\ssh` scellé), effacé à la fermeture et au démarrage suivant. Les rebonds (`ProxyJump`) en héritent, la configuration du profil n'entre pas en jeu. Empreintes dans `Vigie.data\connexions\known_hosts` ; celles de `~/.ssh/known_hosts` sont lues, jamais écrites. `StrictHostKeyChecking ask` : une machine inconnue montre son empreinte, une empreinte changée est refusée et déclenche l'alerte (`SshLaunch.Explain`).
- Algorithmes modernes par défaut, filtrés par `ssh -Q` : l'OpenSSH 9.5 de Windows ne connaît pas `sntrup761` ni `mlkem768`, un nom inconnu ferait échouer ssh.
- Mots de passe et questions de ssh passent par `AskPass` : `SSH_ASKPASS` désigne Vigie.exe lui-même (`SSH_ASKPASS_REQUIRE=force`), qui relaie la question par un tube nommé réservé au compte, refusé au réseau, avec un jeton par connexion. Rien sur la ligne de commande ni dans un fichier. Un secret du coffre ne répond qu'à une question ancrée sur « compte@hôte » ou « Enter passphrase for key 'chemin' », et une seule fois : un rebond hostile ne reçoit pas le mot de passe de la cible, un mot de passe refusé n'est pas resoumis jusqu'au blocage. `App` passe en mode relais avant toute initialisation si `VIGIE_ASKPASS` est présent.
- Clé importée ou créée dans le coffre : écrite le temps de la session, ACL posée à la création, écrasée puis supprimée. Redirections forcées sur 127.0.0.1. Agent et X11 coupés par défaut, X11 en mode non fiable.
- Arborescence SFTP : protocole SFTP v3 sur `ssh -s … sftp`, connectée une fois la session terminal ouverte pour que l'empreinte ne se confirme qu'une fois. Les noms distants ne deviennent des fichiers locaux qu'après `RemoteNames.LocalName`.
- RDP, VNC, navigateur : option « Tunnel SSH » vers une session mémorisée, port local aléatoire sur 127.0.0.1, l'onglet garde le tunnel. Mot de passe RDP en blob DPAPI dans un `.rdp` scellé effacé après 15 s ; mot de passe VNC jamais en ligne de commande (fichier TigerVNC seulement).
- Telnet, Rlogin, XDMCP, VNC sans tunnel, FTP sans TLS, http:// : signalés par `ConnSecurity` dans l'éditeur, dans l'arbre et avant l'ouverture.
- Offres : SSH est gratuit, arborescence des fichiers, rebonds et redirections compris. Tout autre protocole, les tunnels et l'import des machines passent par `Feature.Connections` (Pro) : `ConnectPage.Allowed` à la création, au changement de protocole dans l'éditeur et à l'ouverture ; une session de VM exige aussi `Feature.HyperV`. Une session existante reste visible et modifiable après un retour en Gratuite, elle ne s'ouvre plus.
- « Depuis ce poste » : une session par VM Hyper-V et par distribution WSL. Une VM reste désignée par son GUID ; adresse, compte, clé et `HostKeyAlias` se relisent à chaque connexion.

## Hangar

`Core/Virt/Hangar.cs` et `Views/Pages/HangarPanel` réunissent WSL et VM : un catalogue, une flotte, un dossier.
- Dans Déployer, `HangarPanel.Part` sépare les deux : `Catalogue` vit dans `AppsPanel` (catégorie « Systèmes WSL et VM » du catalogue commun, même recherche), `Flotte` a sa propre vue.

- Le catalogue fusionne le manifeste de Microsoft (`DistributionInfo.json`), l'image Alpine et `OsCatalog`. `Twins` associe les deux formes d'un même système.
- Un manifeste ne désigne que les hôtes de `PublisherHosts`. Les redirections sont libres, Fedora passant par des miroirs variables : c'est l'empreinte qui prouve le contenu. Pas d'empreinte, pas de téléchargement.
- Téléchargements à côté de Vigie (`Settings.Beside`) : `Hangar`, `VM` (si disque fixe NTFS/ReFS), `WSL` (disque fixe), `Pilotes`, `Vigie-outils` (si aucun autre compte ne peut écrire dans le dossier de Vigie). Si le dossier de Vigie refuse l'écriture, chacun garde son ancien repli (disque de données, Téléchargements, %TEMP%).
- `Hangar.Folder` : réglage, sinon dossier `Hangar` à côté de Vigie, sinon disque de données. `Images`, `ISO` et `Points` y vivent. Une image gardée est recontrôlée à chaque usage.
- Le nom local d'une image est construit par `WslImage.File`, jamais repris d'Internet.
- `DefaultUid` s'écrit par `wsl --manage --set-default-user` : une écriture directe au registre est ignorée par le service WSL.
- `Hangar.Move` passe par export et import : `wsl --manage --move` échoue en `ERROR_SHARING_VIOLATION` tant qu'une autre distribution garde WSL actif.
- Un point de restauration se prend avant toute destruction. Sans lui, `Restore` ne touche à rien.

## Planificateur

`SchedulePage` montre les tâches du Planificateur de Windows, les modifie et en crée depuis des modèles (`SchedTemplates`) : alimentation (arrêt, redémarrage, veilles, réveil, session), entretien, sauvegarde (robocopy, archive zip datée), lancement (programme, script, page web, rappel) et travaux de Vigie. Les tâches de Vigie vont dans le dossier `\Vigie`. Module gratuit : c'est le Planificateur de Windows.

- Tout passe par l'interface COM `Schedule.Service` en liaison tardive : aucun nom de tâche ni chemin ne traverse schtasks ou PowerShell. Le XML se construit par `XElement`. Mesuré sans élévation : création du dossier `\Vigie` et tâches « session ouverte » acceptées ; privilèges élevés, S4U, SYSTEM et déclencheur au démarrage refusés en E_ACCESSDENIED.
- Une tâche existante est modifiée en place dans son XML. Ce que l'éditeur ne représente pas (déclencheur sur événement, action COM, plusieurs actions, compte d'un groupe ou d'un autre utilisateur) reste en lecture seule et part tel quel. Une tâche à mot de passe mémorisé ne se réenregistre pas : Vigie ne demande aucun mot de passe, l'activer, la lancer ou la supprimer reste possible.
- Champs des modèles : chemins contrôlés (`SchedText.CheckFolder`) puis mis entre guillemets (`SchedText.Quote` double la barre finale), textes passés à PowerShell par `PsQuote` (apostrophes typographiques comprises) dans un script transmis en `-EncodedCommand`, adresse web normalisée par `Uri`. Un script `.bat` refuse `%`, `^` et `!`, que cmd interprète même entre guillemets. Une racine de lecteur garde sa barre (`D:` seul désigne le dossier courant de D).
- Une action d'alimentation ne rattrape jamais une heure manquée (`StartWhenAvailable` coupé) : le PC s'éteindrait aussitôt rallumé. Un miroir robocopy vers un dossier non vide qui n'a jamais reçu de sauvegarde Vigie se confirme en rouge. Robocopy rend 1 à 7 en cas de succès : la liste l'affiche comme réussi.
- Porte d'élévation : une tâche élevée ou SYSTEM dont le programme (ou le script lancé) est modifiable sans droits administrateur est signalée dans le détail et confirmée en rouge à l'enregistrement (`Elevation.WritersOf`). Pour un travail de Vigie, l'élévation est refusée tant que `Elevation.ExeWriters` n'est pas vide.
- Travaux de Vigie (`VigieJobs`) : `Vigie.exe --tache=<id> [--notifier]`, lu dans `App` après `LicenseManager.LoadCached`, sans fenêtre ni accès au serveur, comme `--restore-vmnet`. L'identifiant vient d'une liste blanche. Nettoyage (cibles sans risque cochées par défaut, cible dont le programme est ouvert sautée, jamais la Corbeille), analyse Defender rapide, audit, bilan de santé. Chaque travail dépend de l'offre de son module (`Entitlements.Allows(module)`), contrôlée à la création et à chaque passage : un jeton de plus de 7 jours arrête les travaux Pro jusqu'à la prochaine ouverture connectée. Seuls « session ouverte » et « privilèges élevés » sont proposés : SYSTEM et S4U ne lisent pas la session DPAPI de l'utilisateur.
- Résultat dans `Vigie.data\taches` : `historique.json` (300 passages), `journaux\` (120 traces). La page n'ouvre qu'un nom simple en `.txt` de `journaux\` : l'historique est un fichier modifiable. Rien n'est gardé en lecture seule ou en mode Fantôme.
- Banc : `--only=planner --tab=taches`, `--tab=historique` ou `--tab=modele:<id>` (éditeur prérempli).

## Pare-feu

Module à part (`FirewallPage`) et non onglet de Sécurité : il est gratuit, consultation et modification comprises, alors que Sécurité est en Pro. Après chaque geste, l'affichage revient de Windows et non du geste. `FwPlan` ne lit rien du système : il se teste sans droits.

- Une règle ne se désigne jamais par `-Name`, qui accepte les jokers alors que les identifiants réels contiennent des chemins : `*`, `?` et `[` y toucheraient d'autres règles. `Pick` compare les `InstanceID` à l'égalité et échoue si le compte n'y est pas. Le `Set-` passe par le pipeline, qui garde le magasin d'origine.
- La lecture vient du magasin actif, stratégies et règles dynamiques comprises. L'écriture va au magasin persistant : ce qui ne vient pas de `Source == "Local"` n'est pas modifiable d'ici.
- Les filtres se lisent en une fois et se recollent par identifiant. Sans élévation, Windows interrompt l'énumération de certains filtres (112 règles sur 715 mesurées) : la règle reste affichée, `Known` à faux, et n'est pas modifiable. Le magasin RSOP n'étant pas lisible sans élévation, les réglages imposés se lisent dans `HKLM\SOFTWARE\Policies\Microsoft\WindowsFirewall`.
- `Update` n'écrit que ce qui a changé et `Check(d, before)` ne valide que cela : une règle de Windows porte des formes que le formulaire ne produit pas. Les ports d'une règle ICMP n'ont pas de sens, Windows y laisse parfois `RPC`.
- Le lien d'une règle à son application du Store n'est visible que par `Owner`, `Package` restant vide en lecture. Il ne se recrée pas : la copie d'une telle règle vaudrait pour tous les programmes, Dupliquer est donc grisé.
- Restaurer et Réinitialiser imposent une sauvegarde `.wfw` avant d'agir, et l'abandonnent si elle échoue. `netsh advfirewall export` exige lui aussi l'élévation.
- Les cartes `Not Present` sont refusées comme cartes exclues : elles ne sont pas proposées. `DeferToUser` n'est accepté par Windows que sur une règle de programme TCP ou UDP, sans autre condition : le message de Windows remonte tel quel.
- Une ligne du journal ne devient jamais une règle sans passer par le formulaire, puis par `Check`.
- Non couvert, renvoyé vers la console Windows : création de règles IPsec (identifiants), restrictions par utilisateur ou par machine (SDDL), emplacement du journal (le service exige des droits sur le dossier), pare-feu Hyper-V de WSL.

## Modes Poste et Serveur AD

Un seul `Vigie.exe`, deux façons de l'utiliser. Au premier lancement, `ModeChooser` demande le mode ; le choix est gardé dans `Settings.Mode` (`poste` ou `domaine`) et se change à tout moment par le bouton de mode de la barre du haut.

- Chaque module déclare ses modes dans `Nav.Modules` (`AppMode.Poste`, `AppMode.Domaine` ou `AppMode.Both`). `Nav.Visible` donne le dock et la palette du mode en cours, `Nav.HomeId` sa page d'accueil (`home` ou `domain`). `Nav.Go` accepte tout module : un lien vers un module de l'autre mode reste valable.
- Changer de mode ne relance rien : `Nav.ModeChanged` reconstruit le dock et la palette, les pages déjà ouvertes restent en mémoire.
- Le mode ne donne aucun droit : le module Domaine reste réservé à l'offre AD Windows Hosting (`LockedPage` sinon).
- Ajouter un module au mode serveur : `AppMode.Both` ou `AppMode.Domaine` sur sa ligne, rien d'autre.

## Active Directory

`DomainPage` (module `domain`) n'affiche que ce que lit `AdSession`. Règles :

- Connexion LDAP toujours `Secure | Signing | Sealing` : jamais de liaison simple en clair, un mot de passe réinitialisé part chiffré. Sans serveur ni compte, Vigie parle au domaine du poste avec la session Windows. Avec un compte saisi, le mot de passe ne vit qu'en mémoire, dans `AdSession`, jamais sur disque ni dans le Journal.
- Le contrôleur qui a répondu (`dnsHostName` de RootDSE) sert à tout le reste : lectures et écritures voient le même état, sans attendre la réplication.
- Toute valeur insérée dans un filtre passe par `AdNames.Filter` (RFC 4515), tout nom saisi par `AdNames.IsObjectName` / `IsSam` puis `AdNames.Rdn` (RFC 4514). Un DN modifié vient toujours d'une lecture de l'annuaire, jamais d'une saisie : ajouter un membre cherche l'identifiant dans ce qui a été lu.
- Seuls les attributs de `Editable` (texte libre sans effet sur la sécurité) se modifient à la main. Une UO neuve est protégée contre la suppression (refus Delete et DeleteTree pour Tout le monde), et la suppression ne vide jamais une UO en cascade.
- Chaque écriture passe par `Gate.Pass(Feature.ActiveDirectory)`, est tracée par `Journal.Note` et suivie d'une relecture complète.
- Stratégies de groupe : les objets et leurs liens viennent de l'annuaire, les réglages de SYSVOL (`Registry.pol`, `GptTmpl.inf`, `scripts.ini`) sans RSAT. Le chemin SYSVOL est construit à partir du serveur et d'un GUID contrôlés, jamais repris de `gPCFileSysPath`. Fichiers bornés à 8 Mo, lus sans rien exécuter. Avec un compte saisi, `SmbShare` ouvre une connexion SMB non mémorisée et la referme après lecture.
- Scripts de déploiement : la charge est placée dans un ici-document entre apostrophes (rien n'y est développé), une ligne qui commencerait par `'@` est refusée, un paramètre saisi entre entre apostrophes doublées, les postes passent par `AdNames.IsDnsName`. En WMI, la charge part en `-EncodedCommand`. Le script est toujours montré avant d'être copié, enregistré ou exécuté ; il tourne avec la session Windows, pas avec le compte saisi pour l'annuaire, et la confirmation le dit.
- Limite assumée : l'annuaire est lu en entier en mémoire, plafonné à 50 000 objets (`AdSession.Truncated`). Au-delà, il faudra une recherche côté serveur.

## Atelier

`CodePage` (module `code`, offre Pro) : un dossier de projet, un éditeur à onglets (`CodeEditor` + `Syntax`, encodage, BOM et fins de ligne conservés), et les assistants de code en ligne de commande dans de vrais terminaux (`TermSession` sur ConPTY), lancés dans le dossier du projet. Ajouter un assistant : une entrée dans `AiAgents.Builtin` ; l'utilisateur peut aussi en ajouter un par sa ligne de commande (`Settings.CodeAgents`).

- Sans API : Vigie ne parle jamais aux services. Il lance l'outil officiel (Claude Code, Codex, Gemini CLI, Copilot CLI, Qwen Code) qui se connecte par le compte de l'utilisateur. « Connexion par abonnement uniquement » retire du seul environnement de l'outil les variables qui le feraient facturer à la clé (`AiAgent.ApiVariables`) ; les marqueurs d'une session Claude Code parente (`CLAUDECODE`…) sont toujours retirés. « Couper la télémétrie » pose `AiAgent.Quiet` (Claude Code : `CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC`).
- Recherche des outils : PATH de Vigie complété par ceux de la machine et de l'utilisateur relus dans le registre (outil installé sans relancer Vigie), dossiers relatifs écartés, jamais le dossier du projet. Un `.cmd` de npm passe par `cmd.exe /d`.
- Installation : script montré avant lancement, dans un onglet visible ; installateur officiel de claude.ai (sans Node.js), sinon `npm install -g` du paquet officiel, précédé de Node.js LTS par winget s'il manque.
- Fichiers : `FileSystemWatcher` sur le projet ; un onglet sans changement se recharge quand l'assistant écrit le fichier, sinon un bandeau propose « Recharger » ou « Garder ma version ». `.git`, `node_modules`, `bin`, `obj` ne relisent pas l'arbre. Suppression par la corbeille. « Joindre le fichier » écrit `@chemin` dans la session, « Joindre la sélection » colle le passage avec ses lignes.
- Analyseur réseau (`NetWatch`) : toutes les 0,4 s, connexions TCP (IPv4 et IPv6) de l'arbre de processus de chaque session (Toolhelp, à partir du PID de la pseudo-console). Nom : cache DNS de Windows (`DnsGetCacheDataTable`, sans requête réseau), sinon rapprochement avec les services connus résolus par Vigie (A et AAAA par `DnsQuery_W`, marqué « probable », adresse partagée signalée comme incertaine), sinon nom inverse, jamais pris pour une preuve de rôle. Volumes envoyés et reçus par les statistiques TCP étendues, en administrateur seulement. Rien n'est intercepté ni déchiffré : le panneau dit à qui et combien, pas le contenu. Une connexion plus brève qu'un relevé et l'UDP (QUIC) échappent. Export CSV protégé contre les formules.

## Comptes et offres

Trois offres : Gratuite sans compte ; Pro à 19,99 € et AD Windows Hosting à 29,99 €, chacune payée une fois, sans abonnement. AD contient Pro, et un détenteur de Pro ne paie que la différence (10 €). Sans session, Vigie ne contacte aucun serveur.

- `PlanTier` est ordonné (`Free < Pro < Ad`) : `Entitlements.Allows` compare simplement. Le jeton porte `pro` ou `ad`, toute autre valeur le fait refuser. Vigie n'envoie que l'offre souhaitée (`LicenseManager.Buy`) : le serveur choisit le produit et le prix (`PaypalClient::PRODUCTS` du site).

Règle commerciale : ce que Windows donne reste gratuit, et chaque fonction se vend par ce qu'elle change (`FeatureValue`, `ModulePitch`, `Comparison`). Une ligne du comparatif correspond toujours à une fonction livrée.

- Réserver un module : une ligne dans `Entitlements.ModuleTier`, avec l'offre requise. `MainWindow` affiche alors `LockedPage` sans instancier le module, et le cadenas orange du dock, de la constellation et de la palette suit seul.
- Réserver une fonction : une valeur de `Feature` (réservée à Pro, sauf `ActiveDirectory` réservé à AD Windows Hosting), puis `if (!await Gate.Pass(Feature.X)) return;` en tête du gestionnaire. Tout chemin qui mène à la fonction doit passer par ce contrôle, palette `Ctrl+K` comprise. Ajouter un `<v:LockMark Feature="X" />` à côté du libellé, ou `LockMark.With(texte, Feature.X)` en code : le cadenas apparaît et disparaît selon l'offre en cours.
- Une version Debug est en AD Windows Hosting, et `--plan=free` ou `--plan=pro` y simule une autre offre. Ce code n'existe pas en Release, qui applique toujours le jeton : un banc lancé sur une version Release sans compte voit l'offre Gratuite.
- Le jeton est un ES256 signé par le serveur, lié au compte et à l'appareil, valable 7 jours. Vigie ne contient que la clé publique. Ne jamais y mettre la clé privée.
- Ce contrôle empêche le partage et la falsification d'une licence, pas le patch de l'exécutable. Une protection forte d'une fonction exige qu'une partie de son travail reste sur le serveur.
- En mode Fantôme, la session reste en mémoire : il faut se reconnecter à chaque lancement.
- Garde-fous locaux (`Integrity.cs`) : l'offre se lit dans `Seal`, copie masquée avec contrôle ; `Gate.Pass` et la minuterie horaire revérifient le jeton signé ; un jeton de plus de 8 jours est refusé ; un débogueur ou un profileur CLR fait passer en Gratuite en Release. `SignerThumbprint` active le contrôle Authenticode une fois l'exe signé.
- Repère d'horloge : la dernière heure vue est gardée dans la session et, chiffrée par DPAPI, sous `HKCU\Software\Vigie` (valeurs `vu`, `vu-<serveur>`). Exception assumée au principe portable : sans ce second endroit, restaurer une ancienne copie de `Vigie.data` suffirait à prolonger un jeton en reculant l'horloge. Il ne fait que monter et n'est jamais lu en mode Fantôme, qui le retire (`LicenseStore.ClearSeen`).
- Vigie dans une VM Windows (`GuestInstall`, bouton du panneau des VM) : l'exe et un raccourci passent par `Copy-VMFile` (service d'invité activé au besoin, sans compte de l'invité) vers `C:\Vigie`. Le compte suit par `POST /auth/handoff` : le serveur ouvre une session neuve dont seul le jeton de renouvellement sort, valable 24 h tant qu'il n'a pas servi, limité à 10 par heure et par compte. Jamais la session de l'hôte : le serveur fait tourner les jetons de renouvellement et ferme la session au rejeu. Au lancement, `LicenseManager.TakeHandoff` lit `Vigie.data\compte-transmis.json`, l'efface, l'ignore si une session existe, puis `Renew` l'échange et demande la licence de la VM, qui devient un appareil du compte. Jusque-là, le fichier est lisible par les comptes de la VM.

## Banc d'essai

```
Vigie.exe --ghost --shots=<dossier> --only=<id,id> [--theme=<id>]
```

Ouvre chaque page, attend 3,5 s, écrit `<theme>-<id>.png` et `journal.txt`, puis quitte. Thèmes : `aurore abysse neon84 phosphore nebuleuse magma ruche anneau sobre aube`.
`--tab=rules`, `log` ou `ipsec` ouvre directement ce sous-onglet de la page Pare-feu.
`--tab=docker`, `vm`… ouvre un onglet de la Virtualisation ; `systemes`, `flotte`, `projets` et `sdn` une vue de Déployer. En Debug, `--wizard=sdn`, `docker`, `vm` (avec `--wizard-os=<id>`, par exemple `debian-cloud`, déjà dans le Hangar) ou `wsl` (avec `--wizard-distro=<nom>`, par exemple `Debian`, la plus légère) ouvre l'assistant, capture chaque page (`<theme>-sdn-1.png`…) et s'arrête à la première page refusée ; avec `--wizard-run` (sans `--ghost`), il lance aussi la mise en place pour de bon et capture chaque tâche finie. La copie de test a besoin de `Vigie.data\settings.json` avec `{"Mode":"poste"}`, sinon le choix du mode masque les captures.
`--atelier=<dossier>` (build de test seulement, jamais dans la version publique) ouvre le projet dans l'Atelier, simule un assistant qui écrit un fichier, lance une session qui contacte quelques serveurs puis capture assistants, session et réseau.
`--smoke` exerce en plus la palette, la Boîte noire et les dialogues avec une action en lecture seule.

Pour lire le niveau d'animation, passer par `Settings.Motion` (tient compte du bureau à distance), jamais `Settings.Current.Motion`.

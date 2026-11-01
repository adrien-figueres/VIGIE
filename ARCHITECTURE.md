# Vigie : architecture et conventions

Application WPF **.NET Framework 4.7.2**, C# 12, **aucun paquet NuGet**, un seul `.exe`. Interface intégralement en français.

## Principes non négociables

1. **Portable** : rien n'est écrit dans le profil, le registre ou `%TEMP%` pour le fonctionnement de Vigie. Seule exception : `Settings` (à côté de l'exe), et ce que l'utilisateur demande explicitement.
2. **La machine diagnostiquée d'abord** : pas de polling lourd. Tout travail long part en tâche de fond, et s'arrête quand la page est quittée s'il n'a pas d'intérêt hors page (`IPage.OnLeave`).
3. **Vigie tourne sans droits admin** (`asInvoker`). Une fonction qui exige l'élévation reste visible, et explique ou propose `Elevation.Relaunch(Nav.CurrentId)`. Tester `Elevation.IsAdmin`.
4. **Aucune action destructive sans confirmation** (`Dlg.Confirm(..., Risk.Danger)`), et toute modification de la machine est tracée dans la Boîte noire (`Journal`).
5. **Tolérance aux pannes** : une API absente (WMI cassé, Server, édition Famille, cmdlet manquante) doit donner un état « indisponible », jamais une exception.

## Arborescence

| Dossier | Rôle |
| --- | --- |
| `Core/` | Services sans UI : `Sh`, `Json`, `Row`, `Settings`, `Elevation`, `Telemetry`, `Journal`, `Health`, `ThemeManager`, `Nav`, `Toast`, `Dlg`, `ActionRunner`, `ActionCatalog`, `ActionNotes` (conséquences par action), `Fmt` |
| `Core/` (métier) | `DebloatCatalog`, `DiskManager` (partitions et volumes), `ThreatIntel` et `ApiVault` (réputation, clés chiffrées), `SecurityAudit`, `ScanEngine`, `ToolFetcher` (outils téléchargés et signatures), `NetTools`, `SysTools`, `Drivers*` (repris de DriversVerifier) |
| `Core/Term/` | Terminal sans WPF : `ConPty` (processus et pseudo-console), `VtParser` (flux), `VtGrid` (écran et historique), `TermSession` (assemblage, filtre de collage) |
| `Core/Virt/` | Virtualisation : `Wsl` (pilotage de wsl.exe), `HyperV` (état du moteur, cycle de vie, instantanés, création), `VirtElevation` (scripts élevés sans relancer Vigie), `OsCatalog` (systèmes et sources), `IsoFetcher` (téléchargement vérifié) |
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

Nav.Go("network");     // ids : home triage arsenal debloat clean disks files network system virt security events report account settings
Fmt.Size(octets); Fmt.Rate(o); Fmt.Pct(ratio); Fmt.Span(timespan);
Health.Machine; Health.Signals; Health.Score; Health.Query(wql, scope);   // WMI simple
Telemetry.Cpu / Ram / RamUsed / RamTotal / NetDown / NetUp / Processes / Uptime; Telemetry.Tick (fil UI, 1 Hz)
```

Échappement : toute valeur issue de l'utilisateur ou de la machine (nom d'application, chemin, nom de carte) insérée dans un script doit être échappée. En PowerShell, la mettre entre apostrophes en doublant celles qu'elle contient (`'` devient `''`). En cmd, ne pas interpoler de valeur non contrôlée : préférer `Sh.Run(exe, args)` ou PowerShell.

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

- VmConsole héberge mstscax en liaison tardive, sur localhost:2179, délégation d'identifiants coupée et aucune redirection. L'instance est unique et jamais détruite : Dispose fige le fil UI par intermittence, même session fermée.
- L'écran se ferme quand on quitte l'onglet ou la page, car une fenêtre native supporte mal de sortir de l'arbre visuel, et revient au retour. La VM continue de tourner.
- Une fenêtre native passe devant le WPF : VmConsole se masque seule quand Palette, DialogHost ou Drawer s'ouvre. Les actions Hyper-V utilisent Journal.Note, car Journal.Begin ouvrirait le tiroir.
- Les VM sont désignées par GUID, jamais par leur nom. Les noms de VM et d'instantanés et les chemins passent par une liste blanche avant d'entrer dans un script.
- Ajouter un système : une ligne dans OsCatalog.All. Le fichier d'empreintes doit venir de l'hôte officiel, sans redirection. IsoHosts ne protège pas l'intégrité, assurée par le SHA-256 : il limite seulement les serveurs contactés, miroirs compris.
- IsoFetcher écrit dans un .part, le supprime en cas d'échec ou d'annulation et ne renomme qu'après contrôle de l'empreinte. ISO et disques vont dans un dossier choisi, jamais dans Vigie.data, effacé par le mode Fantôme.

## Comptes et offres

Trois offres : Gratuite sans compte, Premium, Pro. Sans session, Vigie ne contacte aucun serveur.

- Réserver un module : une ligne dans `Entitlements.Modules`. `MainWindow` affiche alors `LockedPage` sans instancier le module, et le cadenas orange du dock, de la constellation et de la palette suit seul.
- Réserver une fonction : une valeur de `Feature`, sa ligne dans `Entitlements.Features`, puis `if (!await Gate.Pass(Feature.X)) return;` en tête du gestionnaire. Tout chemin qui mène à la fonction doit passer par ce contrôle, palette `Ctrl+K` comprise. Ajouter un `<v:LockMark Feature="X" />` à côté du libellé, ou `LockMark.With(texte, Feature.X)` en code : le cadenas apparaît et disparaît selon l'offre en cours.
- Une version Debug est en Pro, et `--plan=free` ou `--plan=premium` y simule une autre offre. Ce code n'existe pas en Release, qui applique toujours le jeton : un banc lancé sur une version Release sans compte voit l'offre Gratuite.
- Le jeton est un ES256 signé par le serveur, lié au compte et à l'appareil, valable 7 jours. Vigie ne contient que la clé publique. Ne jamais y mettre la clé privée.
- Ce contrôle empêche le partage et la falsification d'une licence, pas le patch de l'exécutable. Une protection forte d'une fonction exige qu'une partie de son travail reste sur le serveur.
- En mode Fantôme, la session reste en mémoire : il faut se reconnecter à chaque lancement.

## Banc d'essai

```
Vigie.exe --ghost --shots=<dossier> --only=<id,id> [--theme=<id>]
```

Ouvre chaque page, attend 3,5 s, écrit `<theme>-<id>.png` et `journal.txt`, puis quitte. Thèmes : `aurore abysse neon84 phosphore nebuleuse magma ruche sobre aube`.
`--smoke` exerce en plus la palette, la Boîte noire et les dialogues avec une action en lecture seule.

Pour lire le niveau d'animation, passer par `Settings.Motion` (tient compte du bureau à distance), jamais `Settings.Current.Motion`.

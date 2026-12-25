# Mode Serveur AD

Ce document décrit le mode Serveur AD de Vigie et son module Active Directory : ce qu'ils montrent, comment s'en servir, ce qui protège l'utilisateur et ce qui reste à vérifier.

Il y a un seul `Vigie.exe`. Au premier lancement, il demande comment il sera utilisé : poste de travail ou serveur Active Directory. Le choix se change à tout moment.

---

## 1. Les deux modes

### 1.1 Le choix

Au premier lancement, une fenêtre posée sur Vigie propose deux cartes : **Poste de travail** et **Serveur Active Directory**. Il n'y a pas de bouton « Annuler » à ce moment-là : un mode doit être choisi. Ensuite, le bouton de mode de la barre du haut rouvre la même fenêtre, cette fois avec « Fermer » et la touche Échap.

Le choix est enregistré dans les réglages (`Settings.Mode` vaut `poste` ou `domaine`).

### 1.2 Ce que chaque mode montre

Chaque module déclare dans `Core/Nav.cs` les modes où il a sa place :

| Seulement en mode Poste | Dans les deux modes | Seulement en mode Serveur AD |
|---|---|---|
| Pont (accueil), Diagnostic, Épuration, Nettoyage, Autopsie, Virtualisation | Arsenal, Disques, Réseau, Système, Planificateur, Connexions, Sécurité, Pare-feu, Journal d'événement, Réglages | Domaine |

Un serveur n'a pas besoin du nettoyage du poste ni de l'épuration de Windows ; il garde tout ce qui sert à l'administrer. La page d'accueil suit le mode (Pont ou Domaine). Le dock et la palette de commandes se reconstruisent dès que le mode change.

Le mode ne donne aucun droit : il ne fait que ranger l'interface. L'annuaire applique les droits du compte utilisé.

---

## 2. Le module Domaine

### 2.1 Se connecter

- Sur une machine du domaine, la page se connecte toute seule à l'ouverture, avec la session Windows.
- Sinon, on indique un contrôleur (nom ou adresse IP), un compte (`CORP\admin` ou `admin@corp.local`) et son mot de passe.

La connexion passe par l'API Windows de l'annuaire (ADSI, `System.DirectoryServices`). Elle est toujours **authentifiée, signée et chiffrée** (Kerberos ou NTLM négocié). Vigie ne fait jamais de connexion LDAP « simple », où le mot de passe passerait en clair. Le mot de passe saisi ne reste qu'en mémoire, le temps de la session : il n'est jamais écrit sur le disque ni dans la Boîte noire.

### 2.2 Vue d'ensemble

Une carte dessine le domaine comme l'accueil dessine le poste : le domaine au centre avec ses chiffres, les contrôleurs autour, puis les unités d'organisation de premier niveau, à la taille de ce qu'elles contiennent. Un clic sur une UO l'ouvre dans l'annuaire.

À côté, la fiche du domaine :

- noms DNS et NetBIOS, niveaux fonctionnels du domaine et de la forêt ;
- porteurs des cinq rôles FSMO ;
- stratégie de mots de passe et de verrouillage ;
- contrôleurs, avec leur adresse IP, s'ils sont catalogue global ou en lecture seule ;
- sites, sous-réseaux et liens de sites ;
- approbations avec d'autres domaines.

Des encadrés signalent ce qui mérite attention : mots de passe trop courts ou sans complexité, pas de verrouillage, quota de jonction de machines non nul (n'importe quel utilisateur peut joindre des PC au domaine), site sans sous-réseau, comptes à surveiller.

### 2.3 Annuaire

- À gauche, l'arbre du domaine, de ses UO et de ses conteneurs.
- Au centre, la liste des objets, filtrable par type (utilisateurs, groupes, ordinateurs, UO, contacts), par texte et par conteneur, avec ou sans sous-conteneurs.
- Un filtre « comptes à surveiller » réunit les comptes verrouillés, désactivés, inactifs depuis 90 jours ou dont le mot de passe n'expire jamais.
- À droite, le détail de l'objet choisi et ses actions.

Actions possibles :

| Objet | Actions |
|---|---|
| Utilisateur | créer, réinitialiser le mot de passe (avec changement forcé à la prochaine connexion), activer ou désactiver, déverrouiller |
| Groupe | créer (sécurité ou distribution, portée locale, globale ou universelle), ajouter ou retirer des membres |
| Unité d'organisation | créer (protégée contre la suppression accidentelle, comme dans la console) |
| Tous | modifier la description et les champs de texte libre, renommer, déplacer, supprimer |

Chaque action sensible demande confirmation, est tracée dans la Boîte noire (avec le contrôleur et le compte utilisés), puis l'annuaire est relu.

### 2.4 Stratégies de groupe

La liste des GPO montre leur état, leur version, leur filtre WMI et **où elles sont liées** (domaine, UO, sites), avec les liens désactivés ou appliqués de force.

Pour une GPO choisie, Vigie lit directement ses fichiers dans SYSVOL et liste ses réglages, côté Ordinateur et côté Utilisateur :

- les modèles d'administration (`Registry.pol`) : clé, valeur, donnée ;
- les réglages de sécurité (`GptTmpl.inf`) : mots de passe, verrouillage, droits utilisateur (les SID sont traduits en noms de comptes), groupes restreints, audit ;
- les scripts de démarrage, d'arrêt, d'ouverture et de fermeture de session (`scripts.ini`, `psscripts.ini`).

Il n'y a besoin ni du module PowerShell GroupPolicy ni des outils RSAT. Si le compte saisi n'est pas celui de la session, Vigie ouvre une connexion temporaire au partage SYSVOL avec ce compte, puis la referme.

### 2.5 Déploiement de scripts

1. Choisir un modèle :
   - appliquer les stratégies tout de suite (`gpupdate`) ;
   - inventaire des postes (système, mémoire, démarrage, espace libre) ;
   - installer un paquet MSI depuis un partage ;
   - redémarrer après un délai ;
   - envoyer un message aux utilisateurs ;
   - réinitialiser le DNS du poste ;
   - script PowerShell libre.
2. Remplir son paramètre, s'il en a un.
3. Choisir la méthode :
   - **WinRM** (`Invoke-Command`) : la sortie de chaque poste revient ;
   - **WMI** (`Win32_Process.Create`) : marche sans WinRM, mais renvoie seulement « lancé » ou « échec ».
4. Cocher les postes, filtrés par conteneur.

Vigie produit **le script PowerShell complet**, affiché en entier avant toute action. On peut le copier, l'enregistrer en `.ps1`, ou l'exécuter depuis Vigie après confirmation ; la sortie arrive dans la Boîte noire.

Le script s'exécute avec **le compte de la session Windows**, pas avec celui saisi pour l'annuaire. La confirmation le rappelle.

---

## 3. Sécurité

C'était la priorité. Voici ce qui protège, point par point.

**Annuaire.**
- Connexion toujours signée et chiffrée ; jamais de liaison simple.
- Toute valeur placée dans un filtre de recherche est échappée selon la RFC 4515 : pas d'injection LDAP.
- Tout nom saisi (compte, groupe, UO) est contrôlé puis échappé selon la RFC 4514, pour qu'une virgule ne crée pas l'objet ailleurs que prévu.
- Les emplacements (DN) modifiés viennent toujours d'une lecture de l'annuaire, jamais d'une saisie libre. Seuls quelques champs de texte (description, téléphone, bureau…) se modifient à la main, par liste blanche.
- La suppression ne vide jamais une UO en cascade.
- Un compte créé l'est d'abord désactivé ; si la stratégie refuse le mot de passe, il est retiré au lieu de rester à moitié créé.

**SYSVOL.**
- Le chemin est construit à partir d'un nom de contrôleur et d'un GUID tous deux contrôlés, jamais repris tel quel de l'annuaire. Un `..` ou un chemin vers un autre serveur ne peut pas s'y glisser.
- Les fichiers sont seulement lus, et bornés à 8 Mo.

**Scripts de déploiement.**
- La charge est placée dans un bloc entre apostrophes (`@' … '@`) où PowerShell ne développe rien. Une ligne qui commencerait par `'@` (ce qui fermerait le bloc) est refusée.
- Un paramètre saisi entre dans le script entre apostrophes doublées, jamais brut.
- Le chemin d'un MSI doit être un chemin réseau `\\serveur\partage\…\fichier.msi`, sans guillemet ni `..`.
- Les noms de postes viennent de l'annuaire et passent par une liste blanche de noms DNS.
- En WMI, la charge part encodée en base64 (`-EncodedCommand`) : aucun guillemet ne traverse la ligne de commande distante.
- Le script est toujours montré avant d'être lancé.

---

## 4. Les fichiers ajoutés dans Vigie

| Fichier | Rôle |
|---|---|
| `Core/Ad/AdModel.cs` | Les objets lus (domaine, contrôleur, site, objet, GPO, réglage), leurs textes, et `AdNames` : échappements et contrôles de noms. |
| `Core/Ad/AdSession.cs` | La connexion et toutes les lectures. |
| `Core/Ad/AdEdits.cs` | Toutes les écritures, et la traduction des erreurs Windows en phrases. |
| `Core/Ad/GpoFiles.cs` | Lecture des fichiers de GPO dans SYSVOL, connexion SMB temporaire. |
| `Core/Ad/DeployScripts.cs` | Les modèles et la génération des scripts. |
| `Visual/DomainMap.cs` | La carte du domaine. |
| `Views/Pages/DomainPage.xaml(.cs)` | La page Domaine. |
| `Views/ModeChooser.cs` | Le choix du mode. |

Fichiers existants modifiés : `Core/Nav.cs` (modes), `Core/Settings.cs` (mode gardé), `Views/MainWindow.xaml(.cs)` (bouton de mode, dock et palette selon le mode), `Visual/Constellation.cs` (l'accueil ne montre que les modules du poste), `Vigie.csproj` (référence `System.DirectoryServices`, fournie avec Windows).

---

## 5. Ce qui a été vérifié

- Vigie compile en Debug et en Release, sans erreur.
- Captures d'écran : le choix du mode au premier lancement, le dock allégé du mode Serveur AD, la page Domaine et son formulaire de connexion.
- 26 contrôles de la logique pure passent :
  - échappement des filtres et des noms ;
  - lecture de vrais `Registry.pol` et `GptTmpl.inf` ;
  - guillemets PowerShell ;
  - refus des chemins MSI douteux et des noms de postes invalides ;
  - fermeture du bloc de script ;
  - encodage WMI ;
  - syntaxe PowerShell des scripts générés.

---

## 6. Ce qui reste à vérifier

### Tests sur un vrai domaine, le 4 novembre 2026

Deux contrôleurs Windows Server 2025 d'évaluation ont été créés sur ce PC par le déploiement de Vigie lui-même (application « Windows Server · Active Directory ») :

| VM | Domaine | Adresse | Rôle dans les tests |
|---|---|---|---|
| Vigie DC01 | `lab.local` (LAB) | 172.25.143.166 | tous les essais du module Domaine |
| Vigie DC02 | `lab2.local` (LAB2) | 172.25.139.174 | contre-essai du déploiement corrigé |

L'ISO vient de Microsoft (`D:\VM\ISO\…SERVER_EVAL_x64FRE_en-us.iso`). Son empreinte SHA-256 est celle publiée par Microsoft. Les mots de passe des deux domaines sont dans le dossier de travail de la session (`lab\creds.txt`, `lab\creds2.txt`), jamais dans le dépôt.

**Depuis ce PC, hors domaine, contrôleur joint par son adresse IP : 41 contrôles sur 41.**

- Connexion : un mauvais mot de passe et un nom de serveur invalide sont refusés. Sont lus correctement :
  - le domaine, le NetBIOS, les niveaux fonctionnels (Windows Server 2025) et les cinq rôles FSMO ;
  - la stratégie de mots de passe ;
  - le contrôleur et son adresse, le site.
- Annuaire : 61 objets lus, avec leurs types, les membres de Domain Admins et l'ordinateur DC01.
- Écritures, dans une UO de banc retirée à la fin :
  - création d'UO, dont une avec une virgule dans le nom ;
  - création d'un compte « Dupont, Jean » ; un mot de passe refusé par la stratégie retire bien le compte à moitié créé ;
  - un nom piégé `x,OU=Domain Controllers` reste dans l'UO prévue, échappé ;
  - ajout et retrait de membre, désactivation puis réactivation, réinitialisation du mot de passe, déverrouillage ;
  - écriture d'une description avec apostrophes et `(*)` ; un attribut hors liste blanche est refusé ;
  - renommage, déplacement ;
  - une UO non vide est refusée à la suppression, puis supprimée une fois vidée ; une UO protégée refuse aussi la suppression.
- Stratégies de groupe : GPO et liens lus (domaine, UO, lien appliqué de force). Un GUID piégé (`…\..\..`) est refusé.

**Dans le contrôleur, comme en mode Serveur AD, avec la session Windows : 8 contrôles sur 8.**

Vigie a lu dans SYSVOL :
- la Default Domain Policy ;
- une GPO de banc : modèles d'administration côtés Ordinateur et Utilisateur, chaîne avec apostrophes, droits utilisateur avec SID traduits, script d'ouverture de session avec ses paramètres.

**Déploiement de scripts : 6 sur 6.**

Les scripts générés par Vigie ont été lancés dans le domaine sur DC01 :
- par WinRM : inventaire, gpupdate, DNS, message ;
- par WMI : un script libre. Le fichier qu'il écrit contient exactement `via WMI, 'apostrophe' et $dollar`, donc rien n'est réinterprété en route.

**Interface** : Vigie lancé dans DC01 en mode Serveur AD ouvre la page Domaine connectée d'elle-même. La capture montre la carte, la fiche du domaine, les rôles FSMO et l'alerte sur les mots de passe trop courts.

### Défauts trouvés par ces tests, et corrigés

1. **Connexion par adresse IP cassée.** Après le premier échange, Vigie passait au nom DNS du contrôleur, introuvable depuis un poste hors du DNS du domaine (« Le serveur n'est pas opérationnel »). Le serveur saisi sert désormais à toutes les liaisons. Seules les IPv4 écrites en entier sont acceptées, car `10.1` ou de l'IPv6 ne passeraient pas dans un chemin réseau.
2. **Protection des UO invisible pour Windows.** Vigie posait le refus sur l'UO, mais pas celui que Windows pose aussi sur l'objet parent. Conséquence : la case « Protéger contre la suppression accidentelle » de la console ne la voyait pas et ne savait pas la retirer. Les deux refus sont maintenant posés, et seule la DACL est écrite.
3. **Erreurs non traduites.** Deux erreurs remontaient brutes, en anglais technique ou avec leur code : « UO non vide » (code réel `0x80072015`, Vigie attendait un code erroné) et « mot de passe hors stratégie » (`0x800708C5`). Le refus d'accès sous forme d'`UnauthorizedAccessException` est aussi traduit, et le message mentionne la protection contre la suppression.
4. **Adresse du contrôleur « non résolu »** depuis un poste hors domaine : Vigie montre maintenant l'adresse IP par laquelle il est connecté.
5. **Paramètres des scripts de GPO ignorés** : `lecteurs.cmd /silencieux` s'affichait sans son paramètre.
6. **Dates en anglais** sur un Windows installé en anglais, ce qui est fréquent sur un serveur : les dates du module sont maintenant toujours en français.
7. **SYSVOL depuis un poste hors domaine.** Windows y exige Kerberos, ce qui est impossible par adresse IP : c'est sa protection contre un faux contrôleur (chemins UNC durcis). Vigie ne la contourne pas, par exemple par `C$`. Il explique quoi faire : lancer Vigie sur un serveur du domaine, ou joindre le contrôleur par son nom DNS.

Deux défauts du déploiement de Windows Server (fichiers `Core/Virt/WinSetup.cs` et `AppDeploy.cs`, venus d'une autre session) :

8. **L'installation s'arrêtait sur « Are you sure you want to quit? ».** Vigie appuyait sur Entrée pendant 25 secondes pour l'invite « Press any key to boot from CD ». Une frappe tombait sur le bouton Cancel de l'installation déjà lancée. La durée passe à 10 secondes.
9. **Vigie ne voyait jamais la fin.** Le script de la VM écrivait ses étapes dans la clé `Auto`, que Hyper-V range parmi les valeurs « intrinsèques », alors que Vigie ne lisait que les valeurs « invité ». Le script écrit désormais dans la clé `Guest`, Vigie lit les deux, et la clé n'est plus recréée à chaque étape.

Le contre-essai DC02, fait avec la version corrigée, est allé au bout sans intervention, en 26 minutes, avec chaque étape suivie. Vigie s'y est connecté avec les accès rendus par le déploiement.

### Ce qui reste

Non essayé :
- une forêt à plusieurs domaines ou plusieurs contrôleurs ;
- un poste joint au domaine qui administre un contrôleur distant par son nom ;
- les autres onglets de l'interface. Ils ont été testés par leur code, pas cliqués à l'écran.

### Limites du module Domaine

- L'annuaire est chargé en mémoire, jusqu'à 50 000 objets ; au-delà, la liste le signale.
- Les membres d'un groupe par « groupe principal » (Utilisateurs du domaine) n'apparaissent pas dans la liste des membres.
- Les réglages de GPO sont montrés sous forme de clé et de valeur de registre, pas avec les libellés de la console ; les Préférences de stratégie de groupe ne sont pas lues.
- Pas de création ni d'édition de GPO, pas de DNS ni de DHCP, pas de corbeille AD : ces opérations restent dans les consoles Windows.
- Un script lancé depuis Vigie doit tenir dans la ligne de commande de Windows (environ 11 500 caractères). Au-delà (beaucoup de postes), il faut l'enregistrer et le lancer dans PowerShell. Vigie le dit.

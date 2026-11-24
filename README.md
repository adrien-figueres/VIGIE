# Vigie

La tour de contrôle du poste Windows, pour administrateurs système, DSI et techniciens.
Un seul fichier, sans installation, à glisser sur une clé USB.

Application créée par Adrien FIGUERES.

## Démarrer

```powershell
./publish.ps1        # produit dist\Vigie.exe
```

Copiez `Vigie.exe` où vous voulez et lancez-le. Il fonctionne sur Windows 10 1803+, Windows 11 et Server 2019+ (.NET Framework 4.7.2, livré avec ces systèmes). Vigie s'ouvre sans UAC ; le bouton **Élever** de la barre du haut le relance en administrateur quand une action l'exige.

| Option | Effet |
| --- | --- |
| `--ghost` | Mode Fantôme : Vigie n'écrit rien sur le disque |
| `--page=<id>` | Ouvre directement un module |
| `--shots=<dossier> [--only=a,b] [--theme=id] [--smoke]` | Banc d'essai : capture les pages et quitte |

`Ctrl+K` palette de commandes · `Ctrl+J` Boîte noire · `Échap` fermer

Sans signature de code, SmartScreen peut avertir au premier lancement sur un poste qui n'a jamais vu l'exécutable.

## Ce qu'il y a dedans

- **Pont** : la machine dessinée en constellation vivante, avec score de santé et signaux détectés.
- **Diagnostic** : partir du symptôme, décrit en mots simples. 14 parcours de contrôles automatiques (dont un bilan express, le son, les applications qui plantent, les périphériques, un comportement suspect et l'ouverture de session), un verdict, une cause probable, des correctifs, et la comparaison avec le passage précédent.
- **Arsenal** : les outils Windows du quotidien en un clic, et plus de 160 commandes classées, expliquées, avec niveau de risque.
- **Épuration** : 123 applications connues, 66 réglages de confidentialité et de confort, 18 services. Tout est réversible sauf le retrait d'application, qui se répare par le Store.
- **Nettoyage** : 43 cibles, mesure préalable, suppression qui ne suit jamais les liens ni les jonctions.
- **Disques** : santé, SMART (en admin), test de débit, carte d'occupation interactive, gestion complète : initialiser, partitionner, formater, étendre, réduire, changer de lettre, avec garde-fous sur le disque système.
- **Autopsie** : examen de fichier sans exécution, par glisser-déposer, y compris en administrateur (empreintes, vrai type, signature, structure PE, entropie, flux NTFS, verrous, chaînes), doublons, réputation via VirusTotal, MetaDefender et MalwareBazaar avec vos clés gratuites.
- **Réseau** : cartes, IP, DNS, ping multi-cibles, traceroute, DNS comparé, débit descendant et montant avec serveur affiché, voisinage LAN avec menu contextuel, connexions.
- **Système** : processus triés par mémoire, services, démarrage réversible, pilotes et matériel repris de DriversVerifier : inventaire, recherche de mises à jour, catalogue, téléchargement.
- **Virtualisation** : **Hangar**, un seul catalogue pour installer le même système en WSL ou en VM, avec images et ISO vérifiés par SHA-256, gardés dans un dossier portable et réutilisables hors ligne ; flotte WSL et VM sur une seule liste ; clones et points de retour pour WSL, déplacement vers un autre disque. Distributions WSL (installation depuis le catalogue Microsoft, export, import, suppression) et terminaux intégrés à onglets, avec défilement, sélection, copier-coller protégé, vim et top. VM Hyper-V avec écran intégré : création guidée, téléchargement vérifié d'Ubuntu, Debian, Alpine, Rocky, AlmaLinux et Kali, ou ISO Windows fourni, et VM prêtes à l'emploi depuis les images cloud d'Ubuntu, Debian, AlmaLinux et Rocky : aucune installation, aucun mot de passe, SSH par clé dès le premier démarrage ; démarrer, arrêter, enregistrer, couper, instantanés, Ctrl+Alt+Suppr, activation de Hyper-V depuis Vigie. Schéma réseau des VM : reliez les machines à la souris, Vigie crée le réseau et ses adresses, tient compte de Docker sur l'hôte et dans les VM, et montre le plan avant d'agir. En option, ces réseaux sont recréés à l'ouverture de session, sans ouvrir Vigie. Paquets des distributions WSL et des VM Linux (apt, dnf, zypper, pacman, apk) : packs prêts à l'emploi, recherche dans les dépôts, installation, désinstallation et mises à jour, avec instantané automatique des VM. Pont vers la carte réseau de l'hôte, cartes des VM (VLAN, débit, protections), adresse fixe réglée dans l'invité avec retour automatique en cas de coupure, et redirections de ports vers les VM. Carte des conteneurs Docker de l'hôte, de WSL et des VM côte à côte, avec leurs réseaux et leurs ports exposés. Projets Docker Compose générés depuis un catalogue, sûrs par défaut : secrets aléatoires dans un .env lisible par vous seul, bases sur un réseau interne, ports limités à la machine, Makefile, lancement sur l'hôte, dans WSL ou sur une VM. Onglet Ressources : mémoire de l'hôte partagée entre VM, WSL et Windows, réglage des processeurs et de la mémoire dynamique des VM, plafond de WSL.
- **Sécurité** : audit de 52 contrôles avec score et correctifs confirmés ; analyses Defender, ClamAV, MSERT et Sysinternals, avec choix de conserver ou supprimer les traces de scan.
- **Pare-feu** : le pare-feu Windows au complet, dans toutes les offres : profils, type de réseau, cartes exclues, règles (création, modification, activation, suppression), journal des blocages, IPsec, sauvegarde et réinitialisation.
- **Journal d'événement** : journaux regroupés et expliqués (78 événements commentés), écrans bleus, historique des démarrages.
- **9 thèmes** à scène animée : Aurore, Abysse, Néon 84, Phosphore, Nébuleuse, Magma, Ruche, Anneau, Aube (clair). L'animation réagit à la charge CPU et au réseau. Le thème **Sobre**, à fond uni, accompagne l'offre Gratuite.
- **Compte** : connexion, offres et appareils.

## Offres

| Offre | Prix | Contenu |
| --- | --- | --- |
| Gratuite | 0 € | Sans compte. Pont, Diagnostic, Nettoyage, Disques en lecture seule, Pare-feu, Journal d'événement, distributions WSL et terminal, thème Sobre |
| Pro | 19,99 €, payé une fois, sans abonnement | Hangar (images gardées, copies multiples, clones, points de retour, déplacement), flotte WSL et VM, VM Hyper-V, ISO gardés, schéma réseau, tous les modules, gestion des partitions, réputation des fichiers, correctifs d'audit, thèmes animés, 5 appareils |
| AD Windows Hosting | 29,99 €, payé une fois (10 € depuis Pro) | Tout Pro, plus le mode Serveur AD et son module Domaine : vue d'ensemble dessinée, contrôleurs, rôles FSMO, sites, comptes, groupes, ordinateurs et UO (lecture et gestion), stratégies de groupe lues dans SYSVOL, scripts déployés sur les postes par WinRM ou WMI |

Règle commerciale : on ne fait pas payer ce que Windows fournit déjà. Le comparatif de la page Compte l'affiche avec une colonne « Windows seul ».

Au premier lancement, Vigie demande s'il sert un poste de travail ou un serveur Active Directory ; le choix se change à tout moment par le bouton de mode, en haut à gauche. Voir [docs/OFFRE-AD-ET-MODE-SERVEUR.md](docs/OFFRE-AD-ET-MODE-SERVEUR.md).

La grille se règle dans `Core/Licensing/Entitlements.cs`. La mise en service des comptes et des paiements est décrite dans [docs/MISE-EN-SERVICE-COMPTES.md](docs/MISE-EN-SERVICE-COMPTES.md).

## Choix de conception

- **Rien n'est fait dans le dos de l'utilisateur.** Toute action passe par la Boîte noire, avec sa sortie complète. Elle reste en mémoire, sauf export.
- **Le fond ne doit pas gêner le diagnostic.** Il se coupe seul en bureau à distance, ralentit sans accélération graphique et quand la fenêtre est inactive, et se règle sur Éco ou Figé.
- **Volontairement absent.** Pas de nettoyeur de registre (inutile et risqué), pas d'effacement des journaux d'événements (ils servent au diagnostic), et l'Épuration ne touche ni à Defender, ni au pare-feu, ni à l'UAC, ni à Windows Update, qui ne sont pas du superflu.
- **« Sans traces » a une limite.** Vigie n'écrit rien en mode Fantôme, mais Windows note lui-même l'exécution d'un programme (Prefetch, journal d'élévation).

## Développement

Voir [ARCHITECTURE.md](ARCHITECTURE.md). Une version Debug s'ouvre en Pro, et `--plan=free` simule l'offre Gratuite. .NET Framework 4.7.2, C# 12, aucun paquet NuGet, compilé avec le SDK .NET courant.

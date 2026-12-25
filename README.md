<p align="center">
  <img src="Assets/vigie-mascotte-512.png" alt="Vigie" width="128">
</p>

<h1 align="center">Vigie</h1>

<p align="center">
  Diagnostiquer, entretenir et administrer Windows depuis une seule application.<br>
  Un seul exécutable, sans installation, pour administrateurs système, DSI et techniciens.
</p>

<p align="center">
  <img src="https://img.shields.io/badge/version-1.001.00-blue" alt="Version 1.001.00">
</p>

## Fonctionnalités

| Domaine | Ce que fait Vigie |
| --- | --- |
| **Diagnostic** | Score de santé, parcours guidés à partir du symptôme, journaux Windows expliqués, état des disques, examen de fichiers sans exécution |
| **Entretien** | Nettoyage mesuré avant suppression, retrait du superflu de Windows, processus, services, pilotes, tâches planifiées |
| **Réseau et accès** | Cartes, DNS, débit et voisinage LAN ; sessions SSH, SFTP, RDP, VNC, S3 et série dans un coffre chiffré |
| **Sécurité** | Audit de durcissement avec correctifs, analyses antivirus, gestion complète du pare-feu Windows |
| **Virtualisation** | Distributions WSL, VM Hyper-V, images vérifiées, réseaux de VM, conteneurs et projets Docker Compose |
| **Active Directory** | Contrôleurs, comptes, groupes, UO, stratégies de groupe et déploiement de scripts sur les postes |

S'y ajoutent l'**Arsenal**, un catalogue de commandes expliquées et classées par niveau de risque, et l'**Application Embarquée**, qui ouvre vos logiciels dans des onglets de Vigie.

## Prérequis

- Windows 10 (1803 ou ultérieur), Windows 11 ou Windows Server 2019 et ultérieur
- .NET Framework 4.7.2, déjà présent sur ces systèmes
- Droits administrateur uniquement pour les actions qui l'exigent

## Utilisation

Copiez `Vigie.exe` à l'emplacement de votre choix, clé USB comprise, puis lancez-le. Au premier démarrage, Vigie demande s'il sert un poste de travail ou un serveur Active Directory ; ce choix reste modifiable.

| Commande | Effet |
| --- | --- |
| `Ctrl+K` | Palette de commandes |
| `Ctrl+J` | Boîte noire : historique et sortie complète des actions |
| `--ghost` | Mode Fantôme : Vigie n'écrit rien sur le disque |
| `--page=<id>` | Ouvre directement un module, par exemple `--page=network` |

Même en mode Fantôme, Windows garde ses propres traces d'exécution (Prefetch, journaux).

## Mises à jour

Quand une nouvelle version est publiée, Vigie affiche une notification « Mise à jour disponible » qui clignote légèrement. Rien ne s'installe sans votre accord. Un clic télécharge la version, contrôle son empreinte SHA-256 et sa signature, puis redémarre Vigie. Dans un dossier protégé comme Program Files, Vigie demande d'abord les droits administrateur.

Vigie est signé par un certificat auto-signé : au premier lancement, Windows peut signaler un éditeur inconnu. L'empreinte SHA-256 de chaque version figure dans sa [release](https://github.com/adrien-figueres/VIGIE/releases).

## Confidentialité

Vigie fonctionne hors ligne et sans télémétrie.

Une seule requête part d'elle-même : la recherche d'une nouvelle version sur GitHub, au démarrage puis toutes les quatre heures. Elle ne transmet rien sur le poste et se coupe dans les Réglages. Pour le reste, Vigie n'accède à Internet que si vous lancez une action qui en a besoin : test de débit ou de connexion, session distante, téléchargement d'un système ou d'un outil, recherche de pilotes, réputation d'un fichier. Le reste du trafic se limite au réseau local, par exemple la présence des postes en mode Serveur AD.

## Principes

- **Transparence** : chaque action est consignée dans la Boîte noire, avec sa sortie complète.
- **Prudence** : les opérations sensibles sont confirmées et le disque système est protégé.
- **Retenue** : pas de nettoyeur de registre, pas d'effacement des journaux d'événements. L'Épuration ne touche ni à Defender, ni au pare-feu, ni à l'UAC, ni à Windows Update.

## Développement

Application WPF en C# 12, sans paquet NuGet, compilée avec le SDK .NET.

```powershell
./build.cmd -Essai      # compile, teste et produit dist\Vigie.exe, sans rien publier
./build.cmd correctif   # publie une version (ou mineure, majeure, 1.2.1)
```

La publication exige un certificat de signature de code et un accès au dépôt par GitHub CLI. Un certificat auto-signé n'est accepté qu'avec `-AutoSigne`. La version se définit dans `Directory.Build.props` et ne se change que par `build.cmd`.

| Document | Sujet |
| --- | --- |
| [ARCHITECTURE.md](ARCHITECTURE.md) | Structure du code, conventions et banc d'essai |
| [Mode Serveur AD](docs/MODE-SERVEUR-AD.md) | Conception du mode Active Directory |
| [Plan de test administrateur](docs/PLAN-TEST-ADMIN.md) | Vérifications avec droits élevés |

---

© Adrien Figueres. Tous droits réservés.

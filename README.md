<p align="center">
  <img src="Assets/vigie-mascotte-512.png" alt="Vigie" width="128">
</p>

<h1 align="center">Vigie</h1>

<p align="center">
  Diagnostiquer, entretenir et administrer Windows depuis une seule application.<br>
  Un seul exécutable, sans installation, pour administrateurs système, DSI et techniciens.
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

## Offres

| Offre | Prix | Contenu |
| --- | --- | --- |
| **Gratuite** | 0 €, sans compte | Diagnostic, nettoyage, disques en lecture seule, pare-feu, journaux, WSL, sessions SSH |
| **Pro** | 19,99 €, paiement unique | Tous les modules hors Active Directory, VM Hyper-V, partitions, correctifs d'audit, 5 appareils |
| **AD Windows Hosting** | 29,99 €, paiement unique (10 € depuis Pro) | Tout Pro, plus le mode Serveur AD |

## Principes

- **Transparence** : chaque action est consignée dans la Boîte noire, avec sa sortie complète.
- **Prudence** : les opérations sensibles sont confirmées et le disque système est protégé.
- **Retenue** : pas de nettoyeur de registre, pas d'effacement des journaux d'événements. L'Épuration ne touche ni à Defender, ni au pare-feu, ni à l'UAC, ni à Windows Update.

## Développement

Application WPF en C# 12, sans paquet NuGet, compilée avec le SDK .NET.

```powershell
dotnet build            # version Debug, ouverte en Pro
./publish.ps1           # dist\Vigie.exe, pour les essais internes
./publish.ps1 -Public   # version à distribuer, certificat de signature requis
```

En Debug, `--plan=free` simule l'offre Gratuite.

| Document | Sujet |
| --- | --- |
| [ARCHITECTURE.md](ARCHITECTURE.md) | Structure du code, conventions et banc d'essai |
| [Offre AD et mode Serveur](docs/OFFRE-AD-ET-MODE-SERVEUR.md) | Conception du mode Active Directory |
| [Mise en service des comptes](docs/MISE-EN-SERVICE-COMPTES.md) | Comptes, licences et paiements |
| [Plan de test administrateur](docs/PLAN-TEST-ADMIN.md) | Vérifications avec droits élevés |

---

© Adrien Figueres. Tous droits réservés.

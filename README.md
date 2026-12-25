<p align="center">
  <img src="Assets/vigie-mascotte-512.png" alt="Vigie, la chouette" width="150">
</p>

<h1 align="center">Vigie</h1>

<p align="center">
  Un outil pour dépanner, nettoyer, sécuriser et administrer Windows, dans un seul fichier à lancer.
</p>

<p align="center">
  <img src="https://img.shields.io/badge/version-1.001.01-blue" alt="Version 1.001.01">
  <img src="https://img.shields.io/badge/Windows-10%20%7C%2011%20%7C%20Server-8b7bff" alt="Windows 10, 11 et Server">
  <img src="https://img.shields.io/badge/installation-aucune-3df5b0" alt="Aucune installation">
</p>

<p align="center">
  <a href="https://github.com/adrien-figueres/VIGIE/releases/latest"><b>Télécharger Vigie</b></a>
</p>

<p align="center">
  <img src="docs/images/bureau.png" alt="Vigie en disposition Bureau, avec ses modules et plusieurs fenêtres ouvertes" width="900">
</p>

## Diagnostiquer un problème

Les diagnostics partent du symptôme : pas de son, un PC lent, un disque plein, etc. Vigie fait les contrôles à votre place, sans rien modifier, puis vous dit ce qu'elle a trouvé.

<p align="center">
  <img src="docs/images/diagnostic.png" alt="Les parcours de diagnostic, classés par symptôme" width="800">
</p>

## Héberger une application

Vigie contient un catalogue d'applications à héberger soi-même, comme Nextcloud, Grafana, WordPress ou GitLab. On en choisit une, on règle ses options, et elle est déployée dans Docker ou dans une machine virtuelle dédiée.

<p align="center">
  <img src="docs/images/virtualisation.png" alt="Le catalogue d'applications prêtes à déployer" width="800">
</p>

## Les autres modules

<img src="docs/images/sante.png" alt="Le score de santé entouré des modules de Vigie" width="380" align="right">

- **Entretien** : nettoyage, applis superflues, services, pilotes
- **Réseau** : cartes, DNS, débit, appareils du réseau local
- **Connexions** : SSH, RDP, VNC, S3… dans un coffre chiffré
- **Sécurité** : audit, antivirus, pare-feu
- **Virtualisation** : WSL, Hyper-V, Docker
- **Active Directory** : comptes, groupes, stratégies
- **Planificateur** : arrêts, sauvegardes, rappels
- **Arsenal** : des commandes utiles, avec leur explication

<br clear="both">

## Thèmes

Il y a quatorze thèmes, certains animés et d'autres plus sobres. L'interface peut s'afficher en disposition Dock ou Bureau.

<p align="center">
  <img src="docs/images/themes.png" alt="Aperçu des thèmes de Vigie" width="800">
</p>

## Démarrer

Téléchargez `Vigie.exe`, mettez-le où vous voulez (une clé USB convient aussi) et lancez-le. Il n'y a rien à installer. Une fois dans l'application, `Ctrl+K` ouvre la palette de commandes, qui permet de tout retrouver.

> [!NOTE]
> Windows peut signaler un éditeur inconnu, car le certificat de Vigie est auto-signé. L'empreinte SHA-256 de chaque version figure dans sa [release](https://github.com/adrien-figueres/VIGIE/releases).

Vigie fonctionne sous Windows 10 (à partir de la version 1803), Windows 11 et Windows Server 2019 ou plus récent.

## Données et vie privée

Vigie ne demande pas de compte et n'envoie pas de télémétrie. La seule connexion qu'elle fait d'elle-même est la recherche de mises à jour sur GitHub, qu'on peut couper dans les Réglages.

Elle demande confirmation avant les opérations sensibles, et chaque action est notée dans la Boîte noire (`Ctrl+J`).

Si vous la lancez avec `--ghost`, le mode Fantôme, elle n'écrit rien sur le disque. Windows garde quand même ses propres traces d'exécution.

<details>
<summary><b>Pour les développeurs</b></summary>

<br>

Vigie est une application WPF écrite en C# 12, sans paquet NuGet. Elle se compile avec le SDK .NET.

```powershell
./build.cmd -Essai      # compile, teste et produit dist\Vigie.exe, sans rien publier
./build.cmd correctif   # publie une version (ou mineure, majeure, 1.2.1)
```

Pour publier, il faut un certificat de signature de code et un accès au dépôt par GitHub CLI. Si le certificat est auto-signé, ajoutez `-AutoSigne`.

- [Architecture](ARCHITECTURE.md) : structure du code, conventions et banc d'essai
- [Mode Serveur AD](docs/MODE-SERVEUR-AD.md) : conception du mode Active Directory
- [Plan de test administrateur](docs/PLAN-TEST-ADMIN.md) : vérifications avec droits élevés

</details>

---

<p align="center">© Adrien Figueres. Tous droits réservés.</p>

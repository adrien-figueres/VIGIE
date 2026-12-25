# Plan de test administrateur en VM

Objectif : exécuter pour la première fois tout ce qui modifie une machine. Rien de ce qui suit n'a tourné pendant le développement, sauf mention contraire. **Ne pas lancer ces tests sur un poste de production.**

Durée estimée : une demi-journée pour tout dérouler, 1 h pour les blocs 1 à 4.

## Préparer la VM

1. VM **Windows 11 Pro récente**, 4 vCPU, 8 Go de RAM, disque système de 80 Go, réseau en NAT.
2. Trois petits disques virtuels **en plus** du disque système, non initialisés : 5 Go, 5 Go, 10 Go. Ce sont les seuls disques sur lesquels écrire.
3. Installer quelques applis pour nourrir les tests : Chrome ou Firefox, avec un peu de navigation. Ajouter un compte local standard.
4. Créer un **instantané « propre »**. Revenez-y après chaque bloc qui casse quelque chose.
5. Copier `dist\Vigie.exe` dans `C:\Tests\`. Pour les blocs avec réseau, garder un accès à la console de la VM : une erreur peut couper le réseau.

Pour chaque ligne, noter OK ou KO. En cas de KO : capture, puis copie de la Boîte noire (`Ctrl+J`, icône copier).

## Bloc 1 : démarrage et élévation (10 min)

| Test | Résultat attendu |
| --- | --- |
| Lancer Vigie depuis le compte standard | S'ouvre sans UAC. Les fonctions admin sont visibles et expliquées |
| Bouton **Élever** | UAC, relance sur la même page, badge **Admin** |
| Refuser l'UAC | Message « Élévation refusée », Vigie reste ouvert |
| `Vigie.exe --ghost` | Aucun dossier `Vigie.data` créé, puce FANTÔME visible |
| Changer de thème sans Fantôme, rouvrir | Thème conservé via `Vigie.data` à côté de l'exe |
| Passer en Fantôme | `Vigie.data` supprimé |
| Ouvrir une session RDP vers la VM | Fond figé automatiquement |

## Bloc 2 : Arsenal, lecture seule (15 min)

| Test | Résultat attendu |
| --- | --- |
| Ouvrir l'Arsenal | Les Essentiels s'affichent en tuiles, un clic ouvre l'outil. Sur Famille, pas de tuile pour les consoles absentes |
| Filtrer les actions, parcourir chaque catégorie | Titres et descriptions visibles, classés par catégorie. Cliquer une ligne affiche sa commande |
| Survoler l'icône info | Ce que ça fait, conséquences, droits, commande |
| Lancer une dizaine d'actions « Lecture seule » : `gpresult`, `tpm`, `secureboot`, `bitlocker`, `local-admins` | Sortie correcte dans la Boîte noire |
| Lancer `sfc /scannow`, puis cliquer **Interrompre** | Le processus s'arrête, état Interrompu |
| `Ctrl+K`, taper `sfc` puis Entrée | L'action démarre depuis la palette |
| Saisir `;calc` comme hôte dans Ping | Valeur refusée, calc ne s'ouvre pas |

## Bloc 3 : Sécurité (45 min)

| Test | Résultat attendu |
| --- | --- |
| Audit en admin | Plus aucun contrôle « non vérifiable », score recalculé |
| Contrôles `auditpol`, UAC, RDP, BitLocker | Le résultat correspond à la machine (comparer à la main) |
| Appliquer un correctif sûr, relancer l'audit | Le contrôle passe en conforme |
| Analyse Defender : petit dossier, puis rapide | Sortie en direct, résumé correct |
| Déposer le **fichier de test EICAR** dans un dossier, analyser | Menace détectée, chemin affiché, boutons Ouvrir et Autopsier |
| Cocher « Détecter sans agir » sur EICAR | Fichier non mis en quarantaine |
| Annuler une analyse complète | Plus de processus, ou le message explique que le service continue |
| Panneau **Traces** après EICAR | Mise en garde « preuves », historique Defender décoché par défaut |
| Conserver tout, puis refaire et supprimer une trace | Seule la trace cochée disparaît, tracée au Journal |

Pare-feu. Les scripts d'écriture ont tourné sur un vrai poste, sur des règles jetables et le profil Domaine ; l'interface élevée et ce qui suit, jamais. Garder la console de la VM ouverte.

| Test | Résultat attendu |
| --- | --- |
| Page Pare-feu sans élévation, **Relancer en administrateur** | UAC, retour sur la page Pare-feu, plus aucune règle sans détail |
| Nouvelle règle depuis chaque modèle, puis modifier, désactiver, dupliquer, supprimer | La règle reste sélectionnée, l'affichage suit, chaque geste au Journal |
| Nom vide, port `70000`, adresse `10.1`, `calc.exe` comme programme | Refusé avant tout script |
| Sélectionner une règle d'application du Store | Dupliquer grisé, note « Limitée à une application du Store » |
| Couper le pare-feu sur le profil en service, refuser la confirmation | L'interrupteur revient, rien n'est changé |
| Bloquer le sortant sans règle sur le profil en service, confirmer, puis revenir | Confirmation Danger, navigateur coupé, rétabli au retour |
| Passer le réseau en privé puis en public | Le profil « En service » suit |
| Exclure une carte du profil en service | Carte visible dans la carte du profil, retirée par une liste vide |
| Consigner les blocages, provoquer un blocage depuis une autre machine | Ligne au Journal, **Créer une autorisation** remplit le formulaire sans rien appliquer |
| **Sauvegarder**, ajouter une règle, **Restaurer** | Sauvegarde imposée avant, la règle ajoutée a disparu |
| **Réinitialiser**, annuler le choix du fichier | Rien n'est modifié |
| **Réinitialiser** jusqu'au bout | Règles d'origine, sauvegarde `.wfw` présente |
| Règle IPsec créée dans la console, puis Connexions sécurisées | Listée, activable, supprimable |
| VM en domaine avec une stratégie qui impose le pare-feu | Interrupteurs grisés, bandeau, règle de stratégie non modifiable |
| Un profil coupé, audit de la page Sécurité | « Activer le pare-feu » et les autres correctifs s'appliquent |
| Couper un profil, puis cliquer le signal de santé du Pont | Le signal mène à la page Pare-feu |

Outils téléchargés, pour la première fois :

| Test | Résultat attendu |
| --- | --- |
| Sysinternals : télécharger, accepter le CLUF | Confirmation source, taille, destination ; signature vérifiée |
| `autorunsc`, `sigcheck` sur un dossier | Résultat lisible : l'analyse de sortie n'a jamais vu de vraie sortie |
| ClamAV : télécharger | **Point à surveiller** : si le signataire n'est pas `Cisco Systems, Inc.`, Vigie refuse. Relever le nom exact et corriger `CiscoNames` dans `Core\ToolFetcher.cs` |
| ClamAV : `freshclam` puis analyse d'un dossier EICAR | Base de plus de 200 Mo, détection, encodage de la sortie correct |
| MSERT | S'ouvre dans sa propre fenêtre, journal suivi, signature contrôlée |
| Couper le réseau pendant un téléchargement | Erreur claire, pas de fichier partiel exécuté |
| Après tout ça : panneau Traces | Dossier `Vigie-outils` à côté de Vigie.exe (sinon `%TEMP%\Vigie-outils-*`) listé et supprimable |

## Bloc 4 : Disques (45 min), le bloc le plus sensible

**Uniquement sur les disques virtuels ajoutés.** Vérifier le numéro du disque avant chaque validation.

| Test | Résultat attendu |
| --- | --- |
| SMART en admin | Compteurs affichés (une VM peut n'en exposer aucun) |
| Initialiser le disque 5 Go n°1 en GPT, le n°2 en MBR | Barre mise à jour |
| Nouvelle partition : 2 Go, lettre, NTFS, nom, rapide | Volume visible dans l'Explorateur |
| Autres formats : exFAT, FAT32 | Créés correctement |
| Renommer le volume, changer la lettre, retirer la lettre | Effet visible |
| Étendre, puis réduire | Bornes cohérentes, données conservées (déposer un fichier avant) |
| Formater le volume | Confirmation Danger, **saisie exacte** de la lettre exigée |
| Se tromper dans la saisie | Opération annulée, rien n'est modifié |
| Supprimer la partition, effacer le disque | Disque redevenu vide |
| Hors ligne, puis en ligne ; lecture seule on/off | État correct, écriture bloquée en lecture seule |
| Convertir un disque vide GPT vers MBR | OK |
| **Formater ou supprimer C:, EFI ou Recovery** | **Refusé avec explication** |
| **Effacer le disque système** | **Refusé avec explication** |
| Étendre C: | Autorisé avec avertissement |
| Échanger deux disques virtuels entre la confirmation et l'exécution, si l'hyperviseur le permet à chaud | L'opération est bloquée : disque changé |

Carte d'occupation : supprimer un fichier de test vers la Corbeille, le restaurer.

## Bloc 5 : Épuration (30 min)

Revenir à l'instantané ensuite.

| Test | Résultat attendu |
| --- | --- |
| Couleurs : Recommandé vert, Optionnel orange, À conserver rouge | Conforme |
| Réduire la fenêtre à environ 1000 px de large | Les trois onglets restent lisibles, aucun bouton coupé |
| Info-bulle d'un réglage et d'un service | Si activé, perte, réversible, redémarrage |
| Préréglage Sobre, Équilibré, Radical | Coche seulement, n'applique rien |
| Retirer 3 applis | Disparues du menu Démarrer, Store et winget intacts |
| Option « nouveaux comptes », créer un compte | L'appli n'apparaît pas sur le nouveau compte |
| Appliquer 10 réglages HKLM et HKCU, vérifier dans `regedit` | Valeur attendue écrite |
| **Annuler** chacun | Valeur d'origine de Windows revenue |
| Menu contextuel classique, Recall, Copilot, Widgets | Effet réel après redémarrage de l'Explorateur |
| Désactiver 3 services, redémarrer, **Rétablir** | État et type de démarrage corrects |
| Appliquer **Radical** complet, redémarrer | Windows démarre, Store, Update, Defender et impression fonctionnent |

## Bloc 6 : Nettoyage (20 min)

| Test | Résultat attendu |
| --- | --- |
| Créer `C:\Tests\Cible` avec une **jonction** vers un dossier contenant un fichier témoin | Le témoin survit à tout nettoyage visant ce parcours |
| Analyse puis nettoyage par défaut | Espace récupéré conforme, Journal avec octets, fichiers, ignorés |
| Fichiers ouverts dans `%TEMP%` | Ignorés sans erreur |
| Fichier temp de moins de 24 h | Conservé |
| Navigateur ouvert | Prévenu, fermeture proposée, jamais tué d'office |
| Cache Windows Update | Service arrêté, nettoyé, **relancé** même en cas d'erreur |
| Tous les profils | Le compte standard est nettoyé aussi |
| Windows.old (si présent) | Avertissement, suppression correcte |
| Vérifier ensuite | Windows Update, navigateur et Explorateur fonctionnent |

## Bloc 7 : Réseau (30 min)

**Garder la console de la VM à portée.**

| Test | Résultat attendu |
| --- | --- |
| IP statique, puis retour DHCP | Résumé de l'ancienne config avant application |
| DNS : chaque préréglage, puis Automatique | Vérifié par `ipconfig /all` |
| Désactiver et réactiver une carte | Avertissement si c'est la carte de la session |
| MTU, renouveler le bail, IPv6 off/on | Effet réel |
| Depuis RDP, désactiver la carte | Avertissement explicite de coupure |
| Balayage Voisinage sur le réseau de test | Appareils trouvés, refus d'une plage publique ou trop large |
| Menu contextuel : RDP, partages, http, SSH, Wake-on-LAN, copies | Chaque entrée fonctionne, grisée quand c'est sans objet |
| Test de débit | Serveur affiché, annulation possible, valeurs proches d'un autre outil |

## Bloc 8 : Système et pilotes (30 min)

| Test | Résultat attendu |
| --- | --- |
| Processus triés par mémoire, `Ctrl+F` | Tri conservé au rafraîchissement, focus sur la recherche |
| Terminer `notepad`, puis un arbre | Confirmation, processus fermé |
| Tenter de terminer `lsass` ou `csrss` | **Refusé** |
| Services : arrêter, démarrer, changer le type | État réel à jour, Journal renseigné |
| Démarrage : désactiver une entrée, redémarrer, réactiver | Entrée inactive, clé conservée, réactivation correcte |
| Pilotes : parcourir, signaux d'erreur | Codes expliqués |
| Fonctions issues de DriversVerifier | Comparer avec l'outil d'origine sur la même VM |
| Vérification complète, Catalogue Windows Update | Résultats cohérents, cache dans `Vigie.data\catalogue-pilotes` absent en Fantôme |
| Télécharger un pilote | Fichier dans `Pilotes` à côté de Vigie.exe (sinon `Téléchargements\Vigie`), signature contrôlée |
| Installer un pilote réel, puis redémarrer | Version mise à jour, périphérique sans erreur |

## Bloc 9 : Fichiers et réputation (20 min)

Créer des clés gratuites personnelles avant ce bloc. Les fichiers envoyés deviennent accessibles à des tiers : n'envoyer qu'un fichier sans valeur.

| Test | Résultat attendu |
| --- | --- |
| Glisser-déposer sans élévation | Fonctionne |
| Glisser-déposer en admin | Message expliquant le blocage de Windows |
| Clé VirusTotal : Tester, puis recherche d'un `notepad.exe` | Score et moteurs affichés |
| Recherche EICAR | Détections, lien de rapport |
| Fichier inconnu | « Inconnu de ce service », jamais présenté comme sain |
| Envoi d'un fichier sans valeur | Avertissement bloquant, analyse suivie jusqu'au bout |
| MetaDefender et MalwareBazaar | Résultats corrects ; relever tout écart avec la doc |
| Mauvaise clé | Erreur claire, clé absente du Journal |
| Mémoriser la clé, rouvrir Vigie | Clé retrouvée |
| Copier `Vigie.data` sur une autre VM | Clé illisible, redemandée |

## Bloc 10 : le reste (15 min)

| Test | Résultat attendu |
| --- | --- |
| Diagnostic : les 8 parcours en admin, un correctif appliqué | Verdict plausible, info-bulle complète |
| Couper le réseau de la VM, parcours réseau | S'arrête à la couche fautive |
| Journal d'événement avec un vrai écran bleu (`NotMyFault` dans la VM) | Dump et code détectés, en-tête lu en admin |

## Bloc 11 : Virtualisation (15 min)

Déjà validé sur Windows 11 Pro avec Ubuntu 24.04 et un cycle complet sur une Debian jetable. Reste ce qui dépend d'une vraie frappe et d'un autre poste.

| Test | Résultat attendu |
| --- | --- |
| Clavier physique dans un terminal : é, è, ç, €, ^ puis e, AltGr | Caractères corrects |
| Ctrl+K et Ctrl+J dans le terminal, puis hors du terminal | Vont au shell, puis ouvrent palette et Boîte noire |
| Copier avec Ctrl+Maj+C et le menu du clic droit, coller dans le Bloc-notes | Texte exact |
| Déplacer Vigie sur un écran d'une autre échelle (100 % vers 150 %) | Texte net, colonnes alignées |
| Bouton **Élever** avec un terminal ouvert | Refus expliqué, terminal intact |
| Tuer Vigie dans le Gestionnaire des tâches, terminal ouvert | Aucun `wsl.exe` orphelin |
| Mode Fantôme : Installer, Importer, Exporter | Refus expliqué |
| Poste sans WSL | Page lisible, boutons désactivés |
| Windows dans une autre langue | Catalogue et liste des distributions corrects |
| VM : écran à 100 % et à 150 %, fenêtre redimensionnée | Image centrée sur fond noir, sans bande grise |
| VM : clic dans l'écran, frappe réelle, Alt+Tab, Ctrl+K | Le clavier va à la VM, Alt+Tab reste à Windows, clic hors écran rend le clavier à Vigie |
| VM : Entrée sur l'écran qui vient de s'ouvrir, sans cliquer dedans | L'installateur réagit |
| VM Windows ou Linux graphique : souris | Curseur suivi, sortie de l'écran possible |
| Poste où Hyper-V est désactivé : bouton **Activer Hyper-V** | Script affiché, UAC, compte ajouté au groupe, demande de redémarrage |
| Windows Famille | Message « indisponible », WSL utilisable |
| Création et installation complète d'Ubuntu, Debian, Rocky, AlmaLinux et Kali | Téléchargement vérifié, démarrage, installation jusqu'au système installé, redémarrage sur le disque sans repasser par l'installateur |
| Création d'une VM Windows 11 depuis un ISO Microsoft, touche au démarrage | Installation sans erreur de TPM ni de Secure Boot |
| Hangar sur une clé USB, sur un autre poste et sans réseau : installer une image gardée | Distribution créée, empreinte recontrôlée, catalogue affiché « Hors ligne » |
| Hangar sur une clé USB : créer une VM depuis un ISO gardé | ISO copié sur le disque de la VM, démarrage normal |
| Hangar : créer une VM depuis un système du catalogue | Assistant ouvert sur ce système, ISO réutilisé pour la VM suivante |
| Réseau des VM : souris réelle, tirer le point d'une VM vers un réseau, puis vers une autre VM, déplacer une carte, molette, Suppr | Lien en pointillés, réseau créé entre deux VM, disposition gardée à la réouverture, rien d'appliqué avant Appliquer |
| Réseau des VM : deux VM Ubuntu installées, **Relier toutes les VM**, Appliquer | Adresses visibles sur le schéma, ping entre VM, Internet |
| Réseau des VM : redémarrer Windows avec une VM sur un réseau NAT, ouvrir Vigie, démarrer la VM | Réseau recréé, VM connectée sans intervention |
| Réseau des VM : cocher **Recréer à l'ouverture de session**, redémarrer Windows, se connecter sans ouvrir Vigie, démarrer la VM depuis le Gestionnaire Hyper-V | Réseau présent, VM connectée, dernier passage affiché dans l'onglet, aucune fenêtre apparue à l'ouverture de session |
| Réseau des VM : décocher l'option, ou activer le mode Fantôme | Entrée disparue des applications de démarrage de Windows |
| Réseau des VM : VM avec Docker, clé SSH sans phrase secrète, **Lire Docker dans la VM** | Conteneurs affichés sur la carte, collision signalée si une plage recouvre le réseau |
| Réseau des VM : clé SSH à phrase secrète, avec et sans ssh-agent | Message explicite sans agent, lecture normale avec |
| Paquets : VM Linux réelle, clé SSH sans phrase secrète, sudo sans mot de passe | Installation suivie dans le panneau, instantané « Avant paquets » créé |
| Paquets : VM Linux réelle, sudo avec mot de passe, frappe réelle dans le terminal | Le clavier va au terminal, mot de passe masqué, liste relue à la fin |
| Paquets : VM Linux réelle sans clé, **Autoriser Vigie**, frappe réelle de yes et du mot de passe | Empreinte montrée, panneau ouvert, plus aucun mot de passe de connexion ensuite |
| Paquets : réinstaller une VM à la même adresse | Connexion refusée, message d'empreinte changée |
| VM prête à l'emploi : créer Ubuntu, Debian, AlmaLinux et Rocky depuis l'assistant, Default Switch | Aucune installation, annonce « prête » en moins de 3 min, Paquets s'ouvre sans demander de compte ni de mot de passe |
| VM prête à l'emploi : dossier de la VM après l'annonce | `premier-demarrage.iso` absent, lecteur DVD vide, disque au moins à la taille demandée |
| VM prête à l'emploi : fermer Vigie pendant le premier démarrage, rouvrir sur l'onglet VM | Annonce « prête », ISO retiré |
| VM prête à l'emploi : **Terminal**, frappe réelle, `sudo passwd vigie`, puis connexion sur la console | Session ouverte, mot de passe accepté sur la console |
| VM prête à l'emploi : redémarrer la VM puis Windows | Paquets se reconnecte, même si l'adresse a changé |
| VM prête à l'emploi : commutateur externe | Soit prête, soit message de non-réponse sans dommage |
| VM prête à l'emploi : sans réseau, ou disque de 8 Go | Refus expliqué dans l'assistant |
| Hangar : **Garder l'image** puis créer deux VM | Image réutilisée, nouvelle publication téléchargée à sa place |
| Paquets : VM Windows, ou serveur SSH absent | Message explicite, bouton pour changer de compte |
| Paquets : mode Fantôme | Lecture possible, installation refusée avec explication |
| Volume FAT32 ou clé USB comme dossier de VM | Refus expliqué |
| Réseau des VM : **Pont** sur la carte Ethernet ou Wi-Fi, Appliquer, une VM reliée | Une seule UAC, coupure de quelques secondes, VM avec une adresse du réseau de la box |
| Réseau des VM : supprimer le pont | Réseau de l'hôte rétabli sur la carte physique |
| Réseau des VM : adresse fixe dans une Ubuntu (Netplan), une Debian ifupdown, une Rocky (NetworkManager) | Nouvelle adresse confirmée, schéma à jour, SSH toujours possible |
| Réseau des VM : adresse fixe hors du réseau (passerelle fausse) | Retour à l'ancienne configuration au bout de 2 min, message dans le plan |
| Réseau des VM : redirection 8080 → VM:80 limitée à la machine, puis ouverte au réseau | `curl 127.0.0.1:8080` répond ; depuis un autre appareil seulement dans le second cas, règle « Vigie VM » visible dans le Pare-feu |
| Réseau des VM : carte ajoutée, VLAN 10, débit 100 Mbit/s | Réglages relus identiques dans le Gestionnaire Hyper-V |
| Conteneurs : hôte, WSL et une VM avec Docker cochés | Trois colonnes, moteur partagé de Docker Desktop signalé une fois |
| Projets : Nouveau, PostgreSQL + Adminer, Démarrer sur l'hôte | Adminer sur 127.0.0.1, connexion à `db` avec le secret du .env, base absente des ports publiés |
| Projets : même projet sur une VM | Dossier copié dans `~/vigie-projets`, `.env` en 600 sur la VM, conteneurs visibles dans l'onglet Conteneurs |
| Projets : Propriétés du `.env` dans l'Explorateur | Seuls votre compte et SYSTEM |
| Projets : ouvrir un dossier Compose écrit à la main avec un mot de passe en clair | Signalé dans Contrôle, fichier non réécrit |
| Ressources : VM arrêtée, **Proposer des réglages**, Appliquer | Mémoire dynamique active, valeurs relues dans le Gestionnaire Hyper-V |
| Ressources : VM en marche, baisser le minimum et monter le maximum | Appliqué sans arrêt ; changer les processeurs est refusé avec explication |
| Réglages d'une VM Windows en marche : limite du processeur, puis mémoire fixe à la hausse | Bouton « Appliquer à chaud », valeurs visibles aussitôt dans le Gestionnaire des tâches de l'invité |
| Réglages d'une VM Windows en marche, écran ouvert : changer les processeurs et la résolution | Confirmation, arrêt propre, redémarrage, écran rouvert à la nouvelle taille |
| Écran en presse-papiers partagé, **Résolution**, 1920 × 1080 puis Taille du panneau | Taille changée sans coupure de session ni nouvelle demande de compte |
| Réglages : VM dont l'invité demande une confirmation avant de s'éteindre | Vigie rend la main au bout de 5 min, rien n'est modifié |

## Ensuite, sur d'autres systèmes

Bloc 1 et bloc 2 seulement, pour valider la portabilité : Windows 10 22H2, Windows 11 Famille, Server 2019, Server 2022.

Refaire aussi un test de Windows hors français : chaque sortie analysée en texte (`netsh`, `auditpol`) peut changer selon la langue.

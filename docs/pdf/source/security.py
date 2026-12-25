# Dossier de sécurité de Vigie.
import os, sys
from vdoc import *

OUT = sys.argv[1]
FOOT = "Vigie 1.1.0  ·  Dossier de sécurité  ·  novembre 2026  ·  document interne"

story = []
add = story.append


def para(x): add(P(x)); add(Spacer(1, 2.4 * mm))
def html(x): add(Paragraph(x, S["body"])); add(Spacer(1, 2.4 * mm))
def sub(x): add(Spacer(1, 2 * mm)); add(P(x, "h3")); add(Spacer(1, 1.6 * mm))


# ---------------------------------------------------------------- sommaire
add(P("EN BREF", "kicker")); add(Spacer(1, 2 * mm))
add(P("Vigie pilote le système, Hyper-V et WSL, sans service distant propre ; seule la recherche de mise à jour part d'elle-même. Ce dossier décrit "
      "ce qui la protège aujourd'hui, ce que l'audit du 2 novembre 2026 a corrigé, ce qu'il reste à construire, et la "
      "discipline à suivre pour publier une version sans casse ni fuite.", "lead"))
add(Spacer(1, 5 * mm))
add(callout("Un exécutable .NET se décompile et se modifie par celui qui le détient. Ce qui protège "
            "l'utilisateur, c'est de pouvoir vérifier d'où vient son fichier : une source officielle, une signature et une "
            "empreinte publiée.",
            WARNSOFT, WARN, "Le principe à garder en tête"))
add(Spacer(1, 5 * mm))
add(grid(["", "SOMMAIRE"], [("01", "Modèle de menaces"), ("02", "Ce qui protège Vigie aujourd'hui"),
                            ("03", "Vigie peut-il servir de porte dérobée ?"),
                            ("04", "Audit du 2 novembre 2026 : corrections"), ("05", "Feuille de route sécurité"),
                            ("06", "Publier une release sécurisée"),
                            ("07", "Habitudes au quotidien"), ("08", "Réagir à un incident"), ("09", "Annexe : commandes utiles")],
         [0.1, 0.9]))

# ---------------------------------------------------------------- 1 menaces
add(PageBreak())
add(CondPageBreak(62 * mm)); add(section(1, "Modèle de menaces", "Qui attaque, quoi, avec quel effet"))
para("Le tableau classe les attaques plausibles contre Vigie et ses utilisateurs. Le niveau résiduel est celui qui reste "
     "après les défenses actuelles : c'est lui qui fixe les priorités de la feuille de route.")
rows = [
    ("Binaire modifié puis redistribué", "Signature Authenticode et SHA-256 publié : à vérifier par l'utilisateur", "Moyen"),
    ("Interception réseau (MITM)", "Aucune requête sans geste de l'utilisateur, hors recherche de mise à jour ; TLS 1.2 ou 1.3, empreinte vérifiée sur ce qui est téléchargé", "Moyen"),
    ("Détournement d'exécutable", "Outils Windows par chemin absolu (Sh.System32), processus démarrés dans System32", "Faible"),
    ("DLL déposée à côté de l'exe", "Tout DllImport limité à System32 (DefaultDllImportSearchPaths), éprouvé avec une fausse DLL", "Faible"),
    ("Exe remplacé avant une relance élevée", "Bandeau d'avertissement quand Vigie tourne élevé depuis un dossier modifiable ; signature de l'exe à venir", "Moyen"),
    ("Injection dans un script", "Échappement PowerShell, listes blanches, VM désignées par GUID, scripts invités en base64", "Faible"),
    ("Outil téléchargé piégé", "Hôtes en liste blanche à chaque redirection, Authenticode et éditeur attendu, SHA-256 figé, fichiers verrouillés", "Faible"),
    ("Invité hostile (terminal, SSH)", "VtGrid ne répond qu'à DA et DSR, filtre de collage, plafonds du parseur, empreintes SSH vérifiées", "Faible"),
    ("Secret dans un rapport ou le journal", "Filtrage par action et par motif (Scrub)", "Faible"),
    ("Version de test distribuée", "publish.ps1 -Public retire les bancs de test ; aucun contrôle automatique du binaire produit", "Moyen"),
]
LV = {"Très faible": "#16A34A", "Faible": "#16A34A", "Moyen": "#D97706", "Élevé": "#DC2626"}
rows = [(a, b, Paragraph(f'<font color="{LV[c]}"><b>{c}</b></font>', S["cell"])) for a, b, c in rows]
add(grid(["MENACE", "DÉFENSE ACTUELLE", "RÉSIDUEL"], rows, [0.27, 0.58, 0.15]))

# ---------------------------------------------------------------- 2 en place
add(CondPageBreak(62 * mm)); add(section(2, "Ce qui protège Vigie aujourd'hui", "Les défenses, couche par couche"))
layers = [
    ("Réseau", "Une seule requête part d'elle-même : la recherche de mise à jour sur GitHub, au démarrage puis toutes les 4 heures, "
     "désactivable. La version reçue n'est installée qu'après accord, contrôle de l'empreinte et de la signature. "
     "Toute autre requête ne part que sur un geste de l'utilisateur, en TLS 1.2 minimum. Le 25 décembre 2026, un passage sur tous les "
     "modules en mode Poste n'avait ouvert aucune connexion TCP distante, avant l'ajout de cette recherche."),
    ("Données locales", "Clés d'API chiffrées par DPAPI pour le compte Windows courant, avec une entropie propre à "
     "Vigie. Le mode Fantôme n'écrit rien ; un support en lecture seule non plus. Les tampons en clair sont effacés après usage."),
    ("Exécution système", "Vigie tourne sans droits (asInvoker) et demande l'élévation fonction par fonction. Toute action "
     "destructive passe par une confirmation de niveau Danger et laisse une trace dans la Boîte noire. Les outils Windows se "
     "lancent par chemin absolu, car cmd et Windows chercheraient d'abord à côté de Vigie."),
    ("Outils et images téléchargés", "Liste blanche d'hôtes vérifiée à chaque redirection, HTTPS et port standard. Signature "
     "Authenticode et éditeur attendu pour les outils, SHA-256 figé pour ClamAV, empreinte de l'éditeur pour chaque ISO ou image. "
     "Écriture dans un .part, renommé seulement après contrôle. Dossier de travail créé sans hériter de l'ACL de %TEMP%."),
    ("Machines invitées", "Le flux d'un terminal n'est pas digne de confiance : aucune réponse au-delà de DA et DSR, pas de "
     "presse-papiers OSC 52, collage filtré. SSH par clé seulement, empreintes dans un known_hosts propre à Vigie, clé d'hôte "
     "générée par Vigie avant le premier démarrage d'une VM cloud. Ce qui revient d'un invité n'entre jamais dans un script."),
    ("Rapport et journal", "Les actions qui révèlent un secret (clé BitLocker, clé OEM) sont exclues, puis un dernier filtre retire "
     "toute ligne qui ressemble à un mot de passe, un jeton ou une clé."),
]
for title, text in layers:
    add(card(title, text))


# ---------------------------------------------------------------- 3 porte dérobée
add(CondPageBreak(62 * mm)); add(section(3, "Vigie peut-il servir de porte dérobée ?", "Vérifié dans le code le 2 novembre 2026"))
add(callout("<b>Non : personne ne peut piloter Vigie à distance.</b> Il n'écoute aucun port, ne reçoit aucune commande et ne "
            "s'installe pas en cachette. Le vrai risque est local : un programme malveillant déjà présent sur le poste pourrait "
            "détourner Vigie pour obtenir les droits administrateur. Les deux voies identifiées sont corrigées ou signalées.",
            GOODSOFT, GOOD, "Verdict"))
add(Spacer(1, 4 * mm))
sub("Ce qui a été vérifié")
add(grid(["POINT", "CONSTAT"], [
    ("Écoute réseau", "Aucun serveur HTTP, port TCP ouvert, canal nommé ni WebSocket. Le seul UdpClient sert à une sonde sortante (NetTools). Aucune commande ne peut arriver de l'extérieur."),
    ("Persistance", "Ni service, ni tâche planifiée, ni abonnement WMI. La seule entrée de démarrage est l'option LogonRestore : cochée par l'utilisateur, visible, retirée par le mode Fantôme."),
    ("Ligne de commande", "--restore-vmnet recrée des réseaux depuis un fichier revalidé au chargement ; --shots et --smoke parcourent les pages. Aucun argument n'exécute de code arbitraire."),
    ("Secrets gardés", "Clés d'API chiffrées par DPAPI. Les clés SSH des VM, qui valent root dans les VM, ne sont lisibles que par le compte courant et refusées hors NTFS et ReFS locaux."),
    ("Communication sortante", "Sur demande de l'utilisateur seulement : les éditeurs d'outils et d'images en liste blanche, et les services de réputation choisis par l'utilisateur. Le démarrage ne contacte personne."),
], [0.24, 0.76]))
add(Spacer(1, 4 * mm))
sub("Les deux voies d'élévation locales")
add(grid(["VOIE", "SCÉNARIO", "TRAITEMENT"], [
    ("DLL voisine", "Un fichier rstrtmgr.dll ou wintrust.dll déposé à côté de Vigie.exe (Téléchargements, clé USB) était chargé à la place de celui de Windows, avec les droits d'un Vigie élevé.",
     "Corrigé : tout DllImport est limité à System32. Éprouvé avec une fausse DLL : l'ancienne version la chargeait, la nouvelle l'ignore."),
    ("Exe échangé", "Vigie se relance en administrateur depuis son propre fichier. Si le dossier est modifiable par l'utilisateur, un programme lancé avec son compte peut remplacer l'exe juste avant.",
     "Signalé : élevé, Vigie affiche un bandeau et une note dans la Boîte noire, avec les comptes qui peuvent modifier l'exe. Parade complète : ranger Vigie dans Program Files et signer l'exe, pour qu'un exe modifié affiche « Éditeur inconnu » dans l'UAC."),
], [0.15, 0.42, 0.43]))

# ---------------------------------------------------------------- 3 audit
add(CondPageBreak(62 * mm)); add(section(4, "Audit du 2 novembre 2026 : corrections", "Ce qui a changé dans le code"))
add(grid(["CORRECTION", "EFFET", "FICHIER"], [
    ("DLL limitées à System32", "Une DLL déposée à côté de Vigie.exe n'est plus chargée à la place de celle de Windows. Vérifié : l'ancienne version chargeait une fausse rstrtmgr.dll, la nouvelle l'ignore.", "App.xaml.cs"),
    ("Dossier de l'exe contrôlé", "Élevé, Vigie avertit si un compte autre que SYSTEM, les administrateurs ou TrustedInstaller peut modifier Vigie.exe ou son dossier.", "Settings.cs, MainWindow"),
], [0.25, 0.53, 0.22]))
# ---------------------------------------------------------------- 4 feuille de route
add(PageBreak())
add(CondPageBreak(62 * mm)); add(section(5, "Feuille de route sécurité", "Ce qu'il faut envisager, par priorité"))
roadmap = [
    ("P1", "Signer Vigie.exe (Authenticode)", "Sans signature, un exe modifié passe inaperçu, et SmartScreen alerte les utilisateurs. Certificat de signature de code (ou Azure Trusted Signing), horodatage RFC 3161.", "Faible"),
    ("P1", "Contrôle automatique dans publish.ps1 -Public", "Refuser la publication si l'arbre git n'est pas propre, si le binaire contient les bancs de test (VIGIE_TEST), ou s'il n'est pas en Release. Écrire le SHA-256 à côté de l'exe.", "Faible"),
    ("P3", "Tests automatiques des logiques pures", "FwPlan, NetPlanner et PkgScripts ne lisent rien du système : ils se testent en CI. Ajouter un fuzzing du VtParser et du lecteur qcow2.", "Moyen"),
    ("P3", "Politique de signalement", "Un SECURITY.md et une adresse dédiée, avec un délai de réponse annoncé.", "Faible"),
]
add(grid(["PRIO", "CHANTIER", "POURQUOI ET COMMENT", "EFFORT"], roadmap, [0.07, 0.24, 0.57, 0.12]))

# ---------------------------------------------------------------- 6 release
add(PageBreak())
add(CondPageBreak(62 * mm)); add(section(6, "Publier une release sécurisée", "La procédure, de la branche à la distribution"))
para("Chaque étape a un seul but : que le fichier téléchargé par l'utilisateur soit exactement celui qui a été relu, "
     "construit et testé, sans élément de test et sans secret.")
phases = [
    ("Avant la compilation", [
        "Partir d'un arbre git propre, commité, sur la branche de release. Aucune session parallèle ne doit écrire dans le dossier pendant la construction.",
        "Relire le diff depuis la dernière version sous l'angle sécurité : injection, requêtes HTTP, écritures disque et registre.",
        "Chercher les secrets : clés privées, mots de passe, jetons (git grep sur BEGIN, PRIVATE, password, token, sk_).",
        "Monter le numéro de version dans Vigie.csproj et rédiger les notes de version.",
    ]),
    ("Compilation", [
        "Toujours publish.ps1 -Public, jamais un exe de bin\\Debug ni une version avec bancs de test.",
        "Configuration Release seule.",
        "Aucun .pdb distribué (DebugType none, déjà en place).",
        "Construire sur un poste à jour, antivirus actif, sans outil inconnu dans le PATH.",
        "Ne jamais ajouter de DllImport vers une DLL hors System32 sans lui donner son propre attribut DefaultDllImportSearchPaths.",
    ]),
    ("Contrôle du binaire", [
        "Lancer le banc : Vigie.exe --ghost --smoke --shots=<dossier>, sur chaque thème utile.",
        "Parcourir tous les modules en surveillant les connexions : aucune ne doit partir sans clic.",
        "Tester sur une VM Windows neuve, sans droits administrateur, puis avec.",
    ]),
    ("Signature et empreinte", [
        "Signer avec signtool (SHA-256) et un horodatage RFC 3161 : la signature reste valide après expiration du certificat.",
        "Vérifier avec signtool verify /pa avant toute mise en ligne.",
        "Calculer le SHA-256 de l'exe signé et le publier sur la page de téléchargement.",
    ]),
    ("Distribution", [
        "Une seule source officielle, en HTTPS : la section Releases du dépôt GitHub.",
        "Garder la version précédente téléchargeable pour un retour arrière immédiat.",
        "Diffusion progressive quand c'est possible : quelques testeurs, puis tout le monde.",
        "Archiver l'exe signé, son SHA-256 et le commit exact qui l'a produit.",
    ]),
]
for title, items in phases:
    add(KeepTogether([P(title, "h3"), Spacer(1, 1.8 * mm), checklist(items), Spacer(1, 4 * mm)]))

# ---------------------------------------------------------------- 7 habitudes
add(CondPageBreak(62 * mm)); add(section(7, "Habitudes au quotidien", "Limiter la casse et les fuites"))
habits = [
    ("Secrets", "La clé privée du certificat de signature n'entre jamais dans Vigie ni dans un dépôt. Une clé par environnement. Tout "
     "secret vu dans un log, une capture ou un ticket se considère comme exposé et se remplace."),
    ("Code", "Toute valeur venant de l'utilisateur, de la machine ou d'un invité est échappée ou passée par une liste blanche avant "
     "d'entrer dans un script. Les outils se lancent par chemin absolu. Les types et membres restent privés ou internal par défaut, "
     "public seulement quand WPF ou une autre page en a besoin."),
    ("Actions sur la machine", "Confirmation Danger pour tout ce qui supprime ou modifie, trace dans la Boîte noire, sauvegarde avant "
     "d'agir (point de restauration WSL, export .wfw du pare-feu). Une nouvelle fonction risquée démarre désactivée par défaut."),
    ("Réseau", "Aucune requête sans geste de l\'utilisateur. HTTPS seulement, aucune redirection suivie pour ce qui porte un secret, aucune donnée personnelle dans une URL, "
     "aucun jeton dans un journal. Ce qui est téléchargé se vérifie par une empreinte venue de l'éditeur."),
    ("Sessions parallèles", "Plusieurs sessions modifient le dossier : faire un diff avant d'intégrer, ne jamais recopier un fichier "
     "partagé, et ne construire une release qu'une fois tout commité."),
]
for title, text in habits:
    add(card(title, text))

# ---------------------------------------------------------------- 8 incident
add(CondPageBreak(62 * mm)); add(section(8, "Réagir à un incident", "Fuite de clé, version piégée, faille signalée"))
add(grid(["SITUATION", "RÉPONSE"], [
    ("Certificat de signature compromis", "Révocation auprès de l'autorité, nouveau certificat, nouvelle signature."),
    ("Version piégée ou non publique mise en ligne", "Retirer le fichier, remettre la version précédente, publier le SHA-256 correct et prévenir les utilisateurs."),
    ("Faille signalée", "Accuser réception, reproduire sur une copie, corriger, publier, puis remercier et documenter dans les notes de version."),
], [0.3, 0.7]))

# ---------------------------------------------------------------- 9 annexe
add(CondPageBreak(62 * mm)); add(section(9, "Annexe : commandes utiles", "À adapter au certificat réel"))
cmds = [
    ("publish.ps1 -Public", "Construit dist\\Vigie.exe sans bancs de test."),
    ("git status --porcelain", "Doit être vide avant une release."),
    ("signtool sign /fd SHA256 /tr <horodateur> /td SHA256 /sha1 <empreinte> dist\\Vigie.exe", "Signe l'exe et l'horodate."),
    ("signtool verify /pa /v dist\\Vigie.exe", "Vérifie la signature et la chaîne."),
    ("Get-FileHash dist\\Vigie.exe -Algorithm SHA256", "Empreinte à publier."),
    ("Vigie.exe --ghost --smoke --shots=<dossier>", "Banc d'essai : chaque page, palette, Boîte noire, dialogues."),
]
add(grid(["COMMANDE", "RÔLE"], cmds, [0.55, 0.45], mono_col=0))

os.makedirs(OUT, exist_ok=True)
doc = Doc(os.path.join(OUT, "Vigie-Securite.pdf"), "Sécurité de Vigie", "Dossier de sécurité",
          "État des défenses, feuille de route et discipline de release.",
          [("DOCUMENT INTERNE", NAVY2), ("Audit du 2 novembre 2026", ACCENT2), ("Version 1.001.01", colors.HexColor("#334155"))], FOOT)
doc.build(story)
print("écrit : Vigie-Securite.pdf")

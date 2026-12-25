using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace Vigie.Core.Virt
{
    /// <summary>Compose : projet Docker sur une machine existante ou une VM dédiée. VmScript : installateur de l'éditeur dans une VM dédiée. WindowsAd : Windows Server installé sans surveillance.</summary>
    public enum AppKind { Compose, VmScript, WindowsAd }

    public enum AppOptKind { Text, Choice, Bool, Number }

    /// <summary>Réglage propre à une application. Compose : variable du conteneur principal. Script : variable shell du script d'installation.</summary>
    public sealed class AppOption
    {
        public string Key, Label, Tip, Default;
        public AppOptKind Kind;
        public string[] Choices = new string[0];
        public int Min, Max;
    }

    /// <summary>Une application du catalogue, prête à déployer en quelques clics.</summary>
    public sealed class AppEntry
    {
        public string Id, Title, Category, Tagline, Desc;

        /// <summary>Pastille : initiales et couleurs propres à Vigie, jamais le logo de l'éditeur.</summary>
        public string Mark, Back, Fore = "#FFFFFF";

        public AppKind Kind;

        /// <summary>Compose : modèle principal, celui qu'on ouvre dans le navigateur, et tous les modèles du projet.</summary>
        public string Main;
        public string[] Services = new string[0];

        /// <summary>Image cloud des VM dédiées, et ressources minimales conseillées.</summary>
        public string Os = "ubuntu-cloud";
        public int Cores = 2, MemoryGb = 2, DiskGb = 25;

        /// <summary>Port d'accès (script et Windows) ; pour Compose, celui du modèle principal. Scheme : http, https, tcp ou udp.</summary>
        public int Port;
        public string Scheme = "http";

        public bool AskUser, AskPass, AskEmail;
        public bool VmOnly, VmAdvised;

        /// <summary>Texte de la case à cocher obligatoire, quand l'éditeur impose d'accepter ses conditions.</summary>
        public string Eula;
        public string Login, Caveat, Duration;
        public int WaitMinutes = 5;
        public AppOption[] Options = new AppOption[0];

        /// <summary>Étapes annoncées par le script : chaque « ::vigie-step N » passe à la N-ième.</summary>
        public string[] Steps = new string[0];
        public Func<Dictionary<string, string>, string> Script;

        public SvcTemplate MainTemplate => ComposeKit.Template(Main);
        public int AccessPort => Kind == AppKind.Compose ? MainTemplate?.Port ?? 0 : Port;
        public string KindText => Kind == AppKind.Compose ? (VmAdvised ? "Docker · VM conseillée" : "Docker") : Kind == AppKind.WindowsAd ? "VM Windows" : "VM dédiée";
        public string NeedText => Kind == AppKind.Compose
            ? Fmt.Size((long)Services.Select(ComposeKit.Template).Where(t => t != null).Sum(t => t.MemMb) << 20) + " de mémoire"
            : Cores + " vCPU · " + MemoryGb + " Go · " + DiskGb + " Go";
    }

    public static class AppCatalog
    {
        public const string WindowsServerPage = "https://www.microsoft.com/evalcenter/download-windows-server-2025";

        // Une valeur passée au script : ni apostrophe, ni $, ni accent grave, ni retour à la ligne. Elle voyage entre apostrophes.
        private static readonly Regex ShellValue = new Regex(@"^[A-Za-z0-9 @._+\-!#%=:/,]{0,200}\z", RegexOptions.Compiled);
        public static readonly Regex PasswordRx = new Regex(@"^[A-Za-z0-9!#%+\-=_.@]{12,64}\z", RegexOptions.Compiled);
        public static readonly Regex EmailRx = new Regex(@"^[A-Za-z0-9._+\-]{1,64}@[A-Za-z0-9\-]{1,63}(\.[A-Za-z0-9\-]{1,63})+\z", RegexOptions.Compiled);
        public static readonly Regex UserRx = new Regex(@"^[a-z][a-z0-9._\-]{1,31}\z", RegexOptions.Compiled);
        public static readonly Regex DomainRx = new Regex(@"^(?=.{4,63}\z)[a-z0-9]([a-z0-9\-]{0,61}[a-z0-9])?(\.[a-z0-9]([a-z0-9\-]{0,61}[a-z0-9])?)+\z", RegexOptions.Compiled);

        public static bool IsShellValue(string s) => s != null && ShellValue.IsMatch(s);

        /// <summary>Mot de passe fort accepté partout : Windows exige trois familles de caractères, on garantit les trois.</summary>
        public static string NewPassword()
        {
            while (true)
            {
                var p = ComposeKit.NewSecret(20);
                if (p.Any(char.IsUpper) && p.Any(char.IsLower) && p.Any(char.IsDigit))
                {
                    return p;
                }
            }
        }

        private static AppOption Opt(string key, string label, string def, string tip, AppOptKind kind = AppOptKind.Text, params string[] choices) =>
            new AppOption { Key = key, Label = label, Default = def, Tip = tip, Kind = kind, Choices = choices };

        public static readonly IReadOnlyList<AppEntry> All = new[]
        {
            // ---------- Automatisation ----------
            new AppEntry
            {
                Id = "n8n", Title = "n8n", Category = "Automatisation", Mark = "n8", Back = "#B5375A", Kind = AppKind.Compose,
                Main = "n8n", Services = new[] { "postgres", "n8n" },
                Tagline = "Automatisez vos flux entre applications.",
                Desc = "Plus de 400 connecteurs, déclencheurs web et planifiés, éditeur visuel. Données dans PostgreSQL, clé de chiffrement générée par Vigie.",
                Login = "Créez le compte propriétaire à la première visite.", Duration = "2 à 5 min"
            },

            // ---------- Supervision ----------
            new AppEntry
            {
                Id = "grafana", Title = "Grafana", Category = "Supervision", Mark = "Gf", Back = "#C2571A", Kind = AppKind.Compose,
                Main = "grafana", Services = new[] { "grafana" }, AskUser = true, AskPass = true,
                Tagline = "Tableaux de bord et alertes.",
                Desc = "Visualisez métriques et journaux. Cochez Prometheus pour avoir une source de données prête : http://prometheus:9090.",
                Login = "Connectez-vous avec le compte ci-dessous.", Duration = "1 à 2 min",
                Options = new[] { Opt("+prometheus", "Ajouter Prometheus", "true", "Ajoute un collecteur de métriques au projet. Dans Grafana, déclarez la source http://prometheus:9090.", AppOptKind.Bool) }
            },
            new AppEntry
            {
                Id = "uptime", Title = "Uptime Kuma", Category = "Supervision", Mark = "Uk", Back = "#2F8F5B", Kind = AppKind.Compose,
                Main = "uptime", Services = new[] { "uptime" },
                Tagline = "Surveillez la disponibilité de vos services.",
                Desc = "Sondes HTTP, TCP, ping et DNS, pages de statut, alertes par e-mail, Discord ou Telegram.",
                Login = "Créez le compte administrateur à la première visite.", Duration = "1 min"
            },

            // ---------- Cloud et fichiers ----------
            new AppEntry
            {
                Id = "nextcloud", Title = "Nextcloud", Category = "Cloud et fichiers", Mark = "Nc", Back = "#1C5FA8", Kind = AppKind.Compose,
                Main = "nextcloud", Services = new[] { "mariadb", "redis", "nextcloud" }, AskUser = true, AskPass = true,
                Tagline = "Votre cloud de fichiers, agenda et contacts.",
                Desc = "Synchronisation des fichiers, partage, calendrier, contacts, applications à ajouter. MariaDB et Redis inclus.",
                Login = "Connectez-vous avec le compte ci-dessous. La première ouverture prend une minute : Nextcloud s'installe.", Duration = "3 à 6 min", WaitMinutes = 8
            },
            new AppEntry
            {
                Id = "vaultwarden", Title = "Vaultwarden", Category = "Cloud et fichiers", Mark = "Vw", Back = "#175DDC", Kind = AppKind.Compose,
                Main = "vaultwarden", Services = new[] { "vaultwarden" },
                Tagline = "Coffre de mots de passe compatible Bitwarden.",
                Desc = "Les applications et extensions Bitwarden s'y connectent. Le jeton d'administration ouvre la page /admin.",
                Login = "Créez votre compte à la première visite. Le coffre web exige localhost ou HTTPS : depuis une VM, passez par un proxy HTTPS.", Duration = "1 min"
            },

            // ---------- Développement ----------
            new AppEntry
            {
                Id = "gitlab", Title = "GitLab CE", Category = "Développement", Mark = "GL", Back = "#C8462A", Kind = AppKind.Compose,
                Main = "gitlab", Services = new[] { "gitlab" }, AskPass = true, VmAdvised = true, Cores = 4, MemoryGb = 8, DiskGb = 50,
                Tagline = "Forge complète : Git, CI/CD, registre.",
                Desc = "Dépôts, tickets, revues de code, intégration continue, registre d'images, wiki. Gourmand : 4 Go de mémoire au moins pour lui seul.",
                Login = "Compte root, mot de passe ci-dessous.", Duration = "5 à 10 min", WaitMinutes = 15
            },
            new AppEntry
            {
                Id = "gitea", Title = "Gitea", Category = "Développement", Mark = "Gt", Back = "#4E8A2E", Kind = AppKind.Compose,
                Main = "gitea", Services = new[] { "postgres", "gitea" },
                Tagline = "Forge Git légère et rapide.",
                Desc = "Dépôts, tickets, revues, paquets et actions compatibles GitHub. Tient dans 512 Mo. SSH sur le port 2222.",
                Login = "Validez la page d'installation : la base est déjà réglée. Le premier compte créé devient administrateur.", Duration = "1 à 2 min"
            },

            // ---------- Hébergement web ----------
            new AppEntry
            {
                Id = "wordpress", Title = "WordPress", Category = "Hébergement web", Mark = "Wp", Back = "#21759B", Kind = AppKind.Compose,
                Main = "wordpress", Services = new[] { "mariadb", "wordpress" },
                Tagline = "Site et blog en quelques minutes.",
                Desc = "Le moteur de sites le plus répandu, avec sa base MariaDB. Thèmes et extensions à installer depuis l'administration.",
                Login = "Choisissez la langue, le titre et le compte administrateur à la première visite.", Duration = "1 à 2 min"
            },
            new AppEntry
            {
                Id = "plesk", Title = "Plesk", Category = "Hébergement web", Mark = "Pk", Back = "#3A4BC9", Kind = AppKind.VmScript,
                Os = "ubuntu-cloud", Cores = 2, MemoryGb = 4, DiskGb = 40, Port = 8443, Scheme = "https", AskPass = true, AskEmail = true, VmOnly = true,
                Tagline = "Panneau d'hébergement de sites, e-mails et bases.",
                Desc = "Installé par l'installateur officiel de Plesk sur Ubuntu Server 24.04, licence d'essai demandée à Plesk avec votre e-mail.",
                Login = "Compte admin, mot de passe ci-dessous. Certificat auto-signé : acceptez l'avertissement du navigateur.",
                Caveat = "Licence Plesk : essai gratuit, puis licence payante chez Plesk. L'e-mail est transmis à Plesk pour l'essai.",
                Duration = "20 à 40 min", WaitMinutes = 10,
                Steps = new[] { "Préparation du système", "Installation de Plesk", "Configuration initiale" },
                Script = v => Header(v) +
                    "step 1\napt-get update -q\napt-get install -y -q curl\n" +
                    "step 2\ncurl -fsSL https://autoinstall.plesk.com/one-click-installer -o /root/plesk-installer.sh\nsh /root/plesk-installer.sh\n" +
                    "step 3\nplesk bin init_conf --init -name \"Administrateur\" -email \"$EMAIL\" -passwd \"$PASS\" -license_agreed true -trial_license true\n" +
                    "rm -f /root/plesk-installer.sh\n"
            },
            new AppEntry
            {
                Id = "cpanel", Title = "cPanel & WHM", Category = "Hébergement web", Mark = "cP", Back = "#D4561E", Kind = AppKind.VmScript,
                Os = "alma-cloud", Cores = 2, MemoryGb = 4, DiskGb = 40, Port = 2087, Scheme = "https", AskPass = true, VmOnly = true,
                Tagline = "Le panneau d'hébergement des hébergeurs.",
                Desc = "Installé par l'installateur officiel de cPanel sur AlmaLinux 9. WHM sert à l'administration, cPanel aux comptes d'hébergement.",
                Login = "WHM : compte root, mot de passe ci-dessous. Certificat auto-signé : acceptez l'avertissement du navigateur.",
                Caveat = "Licence cPanel : essai de 15 jours, lié à l'adresse publique. Le nom de machine doit être un nom complet (FQDN).",
                Duration = "30 à 90 min", WaitMinutes = 10,
                Options = new[] { Opt("FQDN", "Nom complet", "serveur.exemple.local", "Nom complet de la machine, exigé par cPanel : un sous-domaine, pas le domaine nu. Exemple : serveur.mondomaine.fr") },
                Steps = new[] { "Nom de machine et mot de passe", "Installation de cPanel", "Finalisation" },
                Script = v => Header(v) +
                    "step 1\nhostnamectl set-hostname \"$FQDN\"\necho \"root:$PASS\" | chpasswd\n" +
                    "step 2\ncd /home\ncurl -fsSL -o latest https://securedownloads.cpanel.net/latest\nsh latest\n" +
                    "step 3\nrm -f /home/latest\n"
            },

            // ---------- Réseau et sécurité ----------
            new AppEntry
            {
                Id = "wireguard", Title = "WireGuard", Category = "Réseau et sécurité", Mark = "Wg", Back = "#7A1F2B", Kind = AppKind.Compose,
                Main = "wireguard", Services = new[] { "wireguard" }, VmAdvised = true, Scheme = "udp",
                Tagline = "VPN rapide pour rejoindre votre réseau.",
                Desc = "Serveur VPN moderne. Une configuration par appareil est générée, avec son code QR, dans le volume config.",
                Login = "Configurations des appareils : docker compose exec wireguard ls /config. Ouvrez le port UDP 51820 sur votre box vers cette machine.",
                Duration = "1 min",
                Options = new[]
                {
                    Opt("PEERS", "Appareils", "3", "Nombre de configurations clientes générées : une par téléphone ou ordinateur.", AppOptKind.Number),
                    Opt("SERVERURL", "Adresse publique", "auto", "Adresse ou nom de domaine par lequel vos appareils joindront ce serveur depuis Internet. « auto » : adresse publique détectée.")
                }
            },

            // ---------- Jeux ----------
            new AppEntry
            {
                Id = "minecraft", Title = "Serveur Minecraft", Category = "Jeux", Mark = "Mc", Back = "#3F7A2A", Kind = AppKind.Compose,
                Main = "minecraft", Services = new[] { "minecraft" }, Scheme = "tcp",
                Tagline = "Serveur Java prêt à rejoindre.",
                Desc = "Vanilla, Paper ou Fabric, dernière version ou celle de votre choix. Monde et réglages dans le volume data.",
                Login = "Dans le jeu : Multijoueur, Ajouter un serveur, adresse ci-dessous.",
                Eula = "J'accepte le contrat de licence utilisateur final de Minecraft (aka.ms/MinecraftEULA).", Duration = "2 à 4 min", WaitMinutes = 8,
                Options = new[]
                {
                    Opt("TYPE", "Type", "PAPER", "Vanilla : le serveur officiel. Paper : plus rapide, accepte les plugins. Fabric : pour les mods.", AppOptKind.Choice, "VANILLA", "PAPER", "FABRIC"),
                    Opt("VERSION", "Version", "LATEST", "LATEST pour la dernière, ou un numéro comme 1.21.1."),
                    Opt("MEMORY", "Mémoire Java", "2G", "Mémoire donnée au jeu, sous la limite du conteneur. Exemple : 2G, 4G."),
                    Opt("MAX_PLAYERS", "Joueurs max.", "10", "Nombre de joueurs connectés en même temps.", AppOptKind.Number),
                    Opt("DIFFICULTY", "Difficulté", "normal", "Difficulté du monde.", AppOptKind.Choice, "peaceful", "easy", "normal", "hard"),
                    Opt("ONLINE_MODE", "Comptes vérifiés", "TRUE", "Vrai : seuls les comptes Minecraft authentiques entrent. Faux : utile hors ligne, mais n'importe qui peut prendre n'importe quel pseudo.", AppOptKind.Choice, "TRUE", "FALSE")
                }
            },
            new AppEntry
            {
                Id = "pterodactyl", Title = "Pterodactyl", Category = "Jeux", Mark = "Pt", Back = "#0E7490", Kind = AppKind.VmScript,
                Os = "ubuntu-cloud", Cores = 2, MemoryGb = 4, DiskGb = 40, Port = 80, AskUser = true, AskPass = true, AskEmail = true, VmOnly = true,
                Tagline = "Panneau de serveurs de jeux.",
                Desc = "Panneau officiel en conteneurs (MariaDB, Redis) et démon Wings installé dans la même VM : il ne reste qu'à déclarer le nœud.",
                Login = "Connectez-vous avec le compte ci-dessous. Puis Admin, Nodes, Create New, et collez la configuration de Wings dans /etc/pterodactyl/config.yml avant systemctl enable --now wings.",
                Duration = "5 à 10 min", WaitMinutes = 8,
                Steps = new[] { "Docker", "Panneau et base de données", "Compte administrateur", "Démon Wings" },
                Script = v => Header(v) + PterodactylScript
            },
            new AppEntry
            {
                Id = "amp", Title = "AMP", Category = "Jeux", Mark = "AM", Back = "#2B6CB0", Kind = AppKind.VmScript,
                Os = "ubuntu-cloud", Cores = 2, MemoryGb = 4, DiskGb = 40, Port = 8080, AskUser = true, AskPass = true, VmOnly = true,
                Tagline = "Gestionnaire de serveurs de jeux de CubeCoders.",
                Desc = "Installé par GetAMP en mode sans surveillance : Minecraft, Valheim, ARK, Rust et des dizaines d'autres jeux depuis une seule interface.",
                Login = "Connectez-vous avec le compte ci-dessous, puis saisissez votre clé de licence AMP.",
                Caveat = "AMP est payant : une clé de licence CubeCoders est demandée à la première connexion.",
                Duration = "5 à 15 min", WaitMinutes = 8,
                Options = new[]
                {
                    Opt("JAVA", "Java (Minecraft)", "true", "Installe Java, nécessaire aux serveurs Minecraft.", AppOptKind.Bool),
                    Opt("SRCDS", "Bibliothèques Steam", "true", "Bibliothèques 32 bits pour les jeux Source et SteamCMD (CS2, Garry's Mod, ARK…).", AppOptKind.Bool),
                    Opt("DOCKER", "Instances en conteneurs", "false", "Chaque serveur de jeu tourne dans son conteneur Docker, isolé des autres.", AppOptKind.Bool)
                },
                Steps = new[] { "Préparation du système", "Installation d'AMP", "Finalisation" },
                Script = v => Header(v) +
                    "step 1\napt-get update -q\napt-get install -y -q wget curl\n" +
                    "step 2\nwget -qO /root/getamp.sh https://getamp.sh\n" +
                    "SYSPASS=$(head -c 32 /dev/urandom | base64 | tr -dc A-Za-z0-9 | head -c 24)\n" +
                    "USE_ANSWERS=y ANSWER_AMPUSER=\"$USER_NAME\" ANSWER_AMPPASS=\"$PASS\" ANSWER_SYSPASSWORD=\"$SYSPASS\" ANSWER_INSTALLJAVA=$JAVA ANSWER_INSTALLSRCDSLIBS=$SRCDS ANSWER_INSTALLDOCKER=$DOCKER ANSWER_HTTPS=n bash /root/getamp.sh\n" +
                    "step 3\nrm -f /root/getamp.sh\n"
            },

            // ---------- Annuaire ----------
            new AppEntry
            {
                Id = "windows-ad", Title = "Windows Server · Active Directory", Category = "Annuaire", Mark = "AD", Back = "#0067B8", Kind = AppKind.WindowsAd,
                Cores = 2, MemoryGb = 4, DiskGb = 64, Port = 3389, Scheme = "rdp", AskPass = true, VmOnly = true,
                Tagline = "Contrôleur de domaine prêt à joindre.",
                Desc = "Windows Server installé sans surveillance depuis l'ISO d'évaluation de Microsoft, rôles AD DS et DNS, nouvelle forêt créée.",
                Login = "Compte Administrateur du domaine, mot de passe ci-dessous. L'écran de la VM s'ouvre dans l'onglet Machines virtuelles.",
                Caveat = "ISO d'évaluation à télécharger chez Microsoft : 180 jours d'essai, puis licence Windows Server.",
                Duration = "25 à 45 min", WaitMinutes = 90,
                Options = new[]
                {
                    Opt("DOMAIN", "Domaine", "lab.local", "Nom DNS de la nouvelle forêt. Évitez un domaine public que vous ne possédez pas ; .local ou un sous-domaine de votre domaine conviennent."),
                    Opt("NETBIOS", "Nom NetBIOS", "LAB", "Nom court du domaine, 15 caractères au plus, affiché à l'ouverture de session : LAB\\Administrateur."),
                    Opt("COMPUTER", "Nom du serveur", "DC01", "Nom de la machine, 15 caractères au plus."),
                    Opt("EDITION", "Édition", "Standard (Expérience de bureau)", "Expérience de bureau : avec l'interface graphique. Core : sans interface, plus léger, administré à distance.", AppOptKind.Choice,
                        "Standard (Expérience de bureau)", "Datacenter (Expérience de bureau)", "Standard (Core)", "Datacenter (Core)")
                }
            }
        };

        public static AppEntry Find(string id) => All.FirstOrDefault(a => a.Id == id);

        public static IEnumerable<string> Categories => All.Select(a => a.Category).Distinct();

        /// <summary>Index de l'image dans install.wim, dans l'ordre des ISO d'évaluation de Windows Server : Core puis Expérience de bureau.</summary>
        public static int EditionIndex(string edition) => edition switch
        {
            "Standard (Core)" => 1,
            "Datacenter (Core)" => 3,
            "Datacenter (Expérience de bureau)" => 4,
            _ => 2
        };

        /// <summary>
        /// En-tête commun : valeurs contrôlées, posées entre apostrophes, et repère d'étape lu par Vigie. Une valeur hors format arrête tout :
        /// le script vient du code de Vigie, seules ces valeurs viennent de la saisie.
        /// </summary>
        public static string Header(Dictionary<string, string> v)
        {
            var b = new StringBuilder("set -eu\nexport DEBIAN_FRONTEND=noninteractive\nstep() { echo \"::vigie-step $1\"; }\n");
            foreach (var pair in v)
            {
                if (!Regex.IsMatch(pair.Key, @"^[A-Z][A-Z0-9_]{0,31}\z") || !IsShellValue(pair.Value))
                {
                    throw new ArgumentException("Valeur refusée pour " + pair.Key + ".");
                }
                b.Append(pair.Key).Append("='").Append(pair.Value).Append("'\n");
            }
            return b.ToString();
        }

        // Panneau en conteneurs selon l'exemple officiel, Wings depuis les publications officielles sur GitHub.
        private const string PterodactylScript =
            "step 1\napt-get update -q\napt-get install -y -q docker.io docker-compose-v2 curl\nsystemctl enable --now docker\n" +
            "step 2\nmkdir -p /srv/pterodactyl\ncd /srv/pterodactyl\numask 077\n" +
            "IP=$(hostname -I | awk '{print $1}')\n" +
            "DBPASS=$(head -c 32 /dev/urandom | base64 | tr -dc A-Za-z0-9 | head -c 32)\n" +
            "DBROOT=$(head -c 32 /dev/urandom | base64 | tr -dc A-Za-z0-9 | head -c 32)\n" +
            "printf 'DB_PASS=%s\\nDB_ROOT=%s\\nAPP_URL=http://%s\\n' \"$DBPASS\" \"$DBROOT\" \"$IP\" > .env\n" +
            "cat > docker-compose.yml <<'YML'\n" +
            "services:\n" +
            "  database:\n    image: mariadb:10.11\n    restart: always\n    volumes:\n      - ./database:/var/lib/mysql\n" +
            "    environment:\n      MYSQL_DATABASE: panel\n      MYSQL_USER: pterodactyl\n      MYSQL_PASSWORD: ${DB_PASS}\n      MYSQL_ROOT_PASSWORD: ${DB_ROOT}\n" +
            "  cache:\n    image: redis:7-alpine\n    restart: always\n" +
            "  panel:\n    image: ghcr.io/pterodactyl/panel:latest\n    restart: always\n    ports:\n      - \"80:80\"\n    depends_on:\n      - database\n      - cache\n" +
            "    volumes:\n      - ./var/:/app/var/\n      - ./nginx/:/etc/nginx/http.d/\n      - ./certs/:/etc/letsencrypt/\n      - ./logs/:/app/storage/logs\n" +
            "    environment:\n      APP_URL: ${APP_URL}\n      APP_TIMEZONE: Europe/Paris\n      APP_SERVICE_AUTHOR: noreply@vigie.local\n      APP_ENV: production\n      APP_ENVIRONMENT_ONLY: \"false\"\n" +
            "      TRUSTED_PROXIES: \"*\"\n      DB_HOST: database\n      DB_PORT: \"3306\"\n      DB_DATABASE: panel\n      DB_USERNAME: pterodactyl\n      DB_PASSWORD: ${DB_PASS}\n" +
            "      CACHE_DRIVER: redis\n      SESSION_DRIVER: redis\n      QUEUE_DRIVER: redis\n      REDIS_HOST: cache\n" +
            "YML\n" +
            "docker compose up -d\n" +
            "step 3\n" +
            // Le panneau migre sa base au premier démarrage : on attend qu'artisan réponde avant de créer le compte.
            "for i in $(seq 1 60); do docker compose exec -T panel php artisan p:user:make --email=\"$EMAIL\" --username=\"$USER_NAME\" --name-first=Admin --name-last=Vigie --password=\"$PASS\" --admin=1 && break; sleep 10; done\n" +
            "step 4\n" +
            "curl -fsSL -o /usr/local/bin/wings https://github.com/pterodactyl/wings/releases/latest/download/wings_linux_amd64\nchmod 750 /usr/local/bin/wings\nmkdir -p /etc/pterodactyl\n" +
            "cat > /etc/systemd/system/wings.service <<'UNIT'\n[Unit]\nDescription=Pterodactyl Wings Daemon\nAfter=docker.service\nRequires=docker.service\n\n" +
            "[Service]\nUser=root\nWorkingDirectory=/etc/pterodactyl\nLimitNOFILE=4096\nPIDFile=/var/run/wings/daemon.pid\nExecStart=/usr/local/bin/wings\nRestart=on-failure\nStartLimitInterval=180\nStartLimitBurst=30\nRestartSec=5s\n\n" +
            "[Install]\nWantedBy=multi-user.target\nUNIT\nsystemctl daemon-reload\n";
    }
}

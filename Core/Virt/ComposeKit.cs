using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Vigie.Core.Virt
{
    /// <summary>Data : base ou file d'attente, réseau interne seulement. Web : site servi. Tool : outil d'administration. App : code de l'utilisateur.</summary>
    public enum SvcRole { Data, Web, Tool, App }

    /// <summary>Admin : compte d'administration d'une application, « admin » sauf saisie.</summary>
    public enum VarKind { Secret, User, Db, Admin }

    /// <summary>Variable d'un service : nom dans le conteneur, suffixe dans le .env. File : l'image accepte aussi NOM_FILE, pour un secret Docker.</summary>
    public sealed class SvcVar
    {
        public string Env, Suffix;
        public VarKind Kind;
        public bool File;
    }

    public sealed class SvcTemplate
    {
        public string Id, Title, Image, Desc, Health, Command, WorkDir;
        public SvcRole Role;
        public int Port, MemMb;
        public double Cpus;
        public SvcVar[] Vars = new SvcVar[0];
        public string[] Volumes = new string[0], Fixed = new string[0];

        /// <summary>Famille de base de données, pour donner aux applications les variables de connexion.</summary>
        public string Engine;

        /// <summary>
        /// Variables tirées du projet, « NOM=valeur » avec des jetons : {db.host}, {db.port}, {db.SUFFIXE} (première base), {cache.host}, {cache.SUFFIXE}
        /// (premier Redis), {self.SUFFIXE}, {url}, {host}, {tz}. Une ligne dont un jeton manque au projet n'est pas écrite.
        /// </summary>
        public string[] Link = new string[0];

        /// <summary>Ports publiés en plus du port principal, « hôte:conteneur/protocole », limités à la machine sauf ouverture au réseau.</summary>
        public string[] Extra = new string[0];
        public string[] Caps = new string[0], Sysctls = new string[0];
        public string Shm;

        /// <summary>L'image change elle-même d'utilisateur par un programme setuid : no-new-privileges l'empêcherait de démarrer.</summary>
        public bool Setuid;

        /// <summary>Application complète, montrée dans le catalogue des applications plutôt que parmi les briques d'un projet.</summary>
        public bool App;
    }

    /// <summary>Service d'un projet : un modèle du catalogue et les réglages de l'utilisateur.</summary>
    public sealed class ComposeService
    {
        public string Name { get; set; }
        public string Template { get; set; }
        public int HostPort { get; set; }
        public bool Lan { get; set; }
        public double Cpus { get; set; }
        public int MemMb { get; set; }

        /// <summary>Image choisie à la place de celle du modèle (autre version), ou null.</summary>
        public string Image { get; set; }

        /// <summary>Réglages non secrets de l'application, écrits tels quels dans environment.</summary>
        public Dictionary<string, string> Env { get; set; } = new Dictionary<string, string>();
    }

    /// <summary>Ce que Vigie garde d'un projet, sans aucun secret : il se range à côté des fichiers générés.</summary>
    public sealed class ComposeProject
    {
        public string Name { get; set; }
        public bool FileSecrets { get; set; }
        public List<ComposeService> Services { get; set; } = new List<ComposeService>();

        /// <summary>Adresse sous laquelle la machine est jointe ({host}, {url}) : localhost, ou l'adresse de la VM.</summary>
        public string Host { get; set; }
        public string TimeZone { get; set; }
    }

    /// <summary>
    /// Génération d'un projet Docker Compose sûr par défaut : images épinglées, secrets aléatoires hors du fichier Compose, bases sur un réseau
    /// interne, ports limités à la machine, privilèges bloqués, journaux et ressources bornés. Logique pure, testable sans Docker.
    /// </summary>
    public static class ComposeKit
    {
        private static readonly Regex NameRx = new Regex(@"^[a-z0-9][a-z0-9_\-]{0,40}\z", RegexOptions.Compiled);
        private static readonly Regex KeyRx = new Regex(@"^[A-Za-z_][A-Za-z0-9_]{0,63}\z", RegexOptions.Compiled);
        private static readonly Regex ImageRx = new Regex(@"^[a-z0-9]([a-z0-9._\-/]{0,200}[a-z0-9])?(:[A-Za-z0-9_][A-Za-z0-9_.\-]{0,127})?(@sha256:[a-f0-9]{64})?\z", RegexOptions.Compiled);
        private static readonly Regex HostRx = new Regex(@"^[A-Za-z0-9]([A-Za-z0-9\-.]{0,251}[A-Za-z0-9])?\z", RegexOptions.Compiled);
        private static readonly Regex ZoneRx = new Regex(@"^[A-Za-z_]+(/[A-Za-z0-9_+\-]+){0,2}\z", RegexOptions.Compiled);
        private static readonly Regex TokenRx = new Regex(@"\{(url|host|tz|(db|cache|self)\.[A-Za-z_]+)\}", RegexOptions.Compiled);

        public static bool IsValidName(string s) => s != null && NameRx.IsMatch(s);
        public static bool IsValidKey(string s) => s != null && KeyRx.IsMatch(s);

        /// <summary>Référence d'image Docker : registre, chemin, étiquette, empreinte. Rien qui sorte de sa ligne YAML.</summary>
        public static bool IsValidImage(string s) => s != null && ImageRx.IsMatch(s) && !s.Contains("..") && !s.Contains("//");
        public static bool IsValidHost(string s) => s != null && HostRx.IsMatch(s) && !s.Contains("..");
        public static bool IsValidZone(string s) => s != null && ZoneRx.IsMatch(s);

        private static SvcVar V(string env, string suffix, VarKind kind, bool file = false) => new SvcVar { Env = env, Suffix = suffix, Kind = kind, File = file };

        public static readonly SvcTemplate[] Catalog =
        {
            new SvcTemplate
            {
                Id = "postgres", Title = "PostgreSQL 17", Image = "postgres:17-alpine", Role = SvcRole.Data, Port = 5432, MemMb = 512, Cpus = 1, Engine = "postgres",
                Desc = "Base de données relationnelle.",
                Vars = new[] { V("POSTGRES_USER", "USER", VarKind.User), V("POSTGRES_PASSWORD", "PASSWORD", VarKind.Secret, true), V("POSTGRES_DB", "NAME", VarKind.Db) },
                Volumes = new[] { "data:/var/lib/postgresql/data" },
                Health = "pg_isready -U \"$${POSTGRES_USER}\" -d \"$${POSTGRES_DB}\""
            },
            new SvcTemplate
            {
                Id = "mariadb", Title = "MariaDB 11", Image = "mariadb:11", Role = SvcRole.Data, Port = 3306, MemMb = 512, Cpus = 1, Engine = "mysql",
                Desc = "Base de données compatible MySQL.",
                Vars = new[] { V("MARIADB_ROOT_PASSWORD", "ROOT_PASSWORD", VarKind.Secret, true), V("MARIADB_DATABASE", "NAME", VarKind.Db), V("MARIADB_USER", "USER", VarKind.User), V("MARIADB_PASSWORD", "PASSWORD", VarKind.Secret, true) },
                Volumes = new[] { "data:/var/lib/mysql" },
                Health = "healthcheck.sh --connect --innodb_initialized"
            },
            new SvcTemplate
            {
                Id = "mysql", Title = "MySQL 8.4", Image = "mysql:8.4", Role = SvcRole.Data, Port = 3306, MemMb = 768, Cpus = 1, Engine = "mysql",
                Desc = "Base de données MySQL, version LTS.",
                Vars = new[] { V("MYSQL_ROOT_PASSWORD", "ROOT_PASSWORD", VarKind.Secret, true), V("MYSQL_DATABASE", "NAME", VarKind.Db), V("MYSQL_USER", "USER", VarKind.User), V("MYSQL_PASSWORD", "PASSWORD", VarKind.Secret, true) },
                Volumes = new[] { "data:/var/lib/mysql" },
                Health = "mysqladmin ping -h 127.0.0.1 --silent"
            },
            new SvcTemplate
            {
                Id = "mongo", Title = "MongoDB 8", Image = "mongo:8", Role = SvcRole.Data, Port = 27017, MemMb = 768, Cpus = 1, Engine = "mongo",
                Desc = "Base de documents.",
                Vars = new[] { V("MONGO_INITDB_ROOT_USERNAME", "USER", VarKind.User, true), V("MONGO_INITDB_ROOT_PASSWORD", "PASSWORD", VarKind.Secret, true) },
                Volumes = new[] { "data:/data/db" },
                Health = "mongosh --quiet --eval 'db.adminCommand({ping: 1}).ok' | grep -q 1"
            },
            new SvcTemplate
            {
                Id = "redis", Title = "Redis 7", Image = "redis:7-alpine", Role = SvcRole.Data, Port = 6379, MemMb = 256, Cpus = 0.5, Engine = "redis",
                Desc = "Cache et files d'attente, protégé par mot de passe.",
                Vars = new[] { V("REDIS_PASSWORD", "PASSWORD", VarKind.Secret) },
                Volumes = new[] { "data:/data" },
                Command = "sh -c 'exec redis-server --appendonly yes --requirepass \"$$REDIS_PASSWORD\"'",
                Health = "redis-cli -a \"$$REDIS_PASSWORD\" --no-auth-warning ping | grep -q PONG"
            },
            new SvcTemplate
            {
                Id = "rabbitmq", Title = "RabbitMQ 4", Image = "rabbitmq:4-management-alpine", Role = SvcRole.Tool, Port = 15672, MemMb = 512, Cpus = 1,
                Desc = "File de messages, avec sa console web.",
                Vars = new[] { V("RABBITMQ_DEFAULT_USER", "USER", VarKind.User), V("RABBITMQ_DEFAULT_PASS", "PASSWORD", VarKind.Secret) },
                Volumes = new[] { "data:/var/lib/rabbitmq" },
                Health = "rabbitmq-diagnostics -q ping"
            },
            new SvcTemplate
            {
                Id = "nginx", Title = "Nginx (site statique)", Image = "nginx:stable-alpine", Role = SvcRole.Web, Port = 80, MemMb = 128, Cpus = 0.5,
                Desc = "Sert le dossier site/ du projet.",
                Volumes = new[] { "./site:/usr/share/nginx/html:ro" }
            },
            new SvcTemplate
            {
                Id = "php", Title = "PHP 8.3 + Apache", Image = "php:8.3-apache", Role = SvcRole.App, Port = 80, MemMb = 256, Cpus = 1,
                Desc = "Exécute le code du dossier src/.",
                Volumes = new[] { "./src:/var/www/html" }
            },
            new SvcTemplate
            {
                Id = "node", Title = "Node.js 22", Image = "node:22-alpine", Role = SvcRole.App, Port = 3000, MemMb = 512, Cpus = 1,
                Desc = "Lance npm start dans le dossier app/.",
                Volumes = new[] { "./app:/app" }, WorkDir = "/app",
                Command = "sh -c 'npm install && npm start'"
            },
            new SvcTemplate
            {
                Id = "adminer", Title = "Adminer", Image = "adminer:4", Role = SvcRole.Tool, Port = 8080, MemMb = 128, Cpus = 0.5,
                Desc = "Interface web pour les bases du projet."
            },
            new SvcTemplate
            {
                Id = "mailpit", Title = "Mailpit", Image = "axllent/mailpit:v1.27", Role = SvcRole.Tool, Port = 8025, MemMb = 128, Cpus = 0.5,
                Desc = "Attrape les e-mails envoyés par l'application (SMTP sur mailpit:1025)."
            },
            new SvcTemplate
            {
                Id = "uptime", Title = "Uptime Kuma", Image = "louislam/uptime-kuma:1", Role = SvcRole.Web, Port = 3001, MemMb = 256, Cpus = 0.5, App = true,
                Desc = "Surveille la disponibilité de vos services.",
                Volumes = new[] { "data:/app/data" }
            },

            // ---------- Applications complètes : celles du catalogue des applications, utilisables aussi comme briques d'un projet ----------
            // Étiquettes mouvantes (latest, stable) quand l'éditeur n'en publie pas d'autre : l'assistant permet d'épingler une version.
            new SvcTemplate
            {
                Id = "n8n", Title = "n8n", Image = "n8nio/n8n:latest", Role = SvcRole.Web, Port = 5678, MemMb = 1024, Cpus = 1, App = true,
                Desc = "Automatisation de flux, données dans PostgreSQL.",
                Vars = new[] { V("N8N_ENCRYPTION_KEY", "ENCRYPTION_KEY", VarKind.Secret) },
                Volumes = new[] { "data:/home/node/.n8n" },
                // Joint en http par l'adresse d'une VM, n8n refuserait la connexion avec un cookie sécurisé.
                Fixed = new[] { "N8N_SECURE_COOKIE: \"false\"", "N8N_DIAGNOSTICS_ENABLED: \"false\"", "N8N_PERSONALIZATION_ENABLED: \"false\"" },
                Link = new[] { "?db DB_TYPE=postgresdb", "DB_POSTGRESDB_HOST={db.host}", "DB_POSTGRESDB_PORT={db.port}", "DB_POSTGRESDB_DATABASE={db.NAME}", "DB_POSTGRESDB_USER={db.USER}",
                    "DB_POSTGRESDB_PASSWORD={db.PASSWORD}", "WEBHOOK_URL={url}/", "GENERIC_TIMEZONE={tz}", "TZ={tz}" }
            },
            new SvcTemplate
            {
                Id = "grafana", Title = "Grafana", Image = "grafana/grafana-oss:latest", Role = SvcRole.Web, Port = 3000, MemMb = 512, Cpus = 1, App = true,
                Desc = "Tableaux de bord et alertes.",
                Vars = new[] { V("GF_SECURITY_ADMIN_USER", "ADMIN_USER", VarKind.Admin), V("GF_SECURITY_ADMIN_PASSWORD", "ADMIN_PASSWORD", VarKind.Secret) },
                Volumes = new[] { "data:/var/lib/grafana" },
                Fixed = new[] { "GF_USERS_ALLOW_SIGN_UP: \"false\"", "GF_ANALYTICS_REPORTING_ENABLED: \"false\"" },
                Link = new[] { "GF_SERVER_ROOT_URL={url}" }
            },
            new SvcTemplate
            {
                Id = "prometheus", Title = "Prometheus", Image = "prom/prometheus:latest", Role = SvcRole.Tool, Port = 9090, MemMb = 512, Cpus = 0.5,
                Desc = "Collecte de métriques, source de données de Grafana (http://prometheus:9090).",
                Volumes = new[] { "data:/prometheus" }
            },
            new SvcTemplate
            {
                Id = "nextcloud", Title = "Nextcloud", Image = "nextcloud:stable-apache", Role = SvcRole.Web, Port = 80, MemMb = 1024, Cpus = 2, App = true,
                Desc = "Fichiers, agenda et contacts, avec MariaDB et Redis.",
                Vars = new[] { V("NEXTCLOUD_ADMIN_USER", "ADMIN_USER", VarKind.Admin), V("NEXTCLOUD_ADMIN_PASSWORD", "ADMIN_PASSWORD", VarKind.Secret) },
                Volumes = new[] { "data:/var/www/html" },
                Fixed = new[] { "PHP_MEMORY_LIMIT: 512M", "PHP_UPLOAD_LIMIT: 2G" },
                Link = new[] { "MYSQL_HOST={db.host}", "MYSQL_DATABASE={db.NAME}", "MYSQL_USER={db.USER}", "MYSQL_PASSWORD={db.PASSWORD}",
                    "REDIS_HOST={cache.host}", "REDIS_HOST_PASSWORD={cache.PASSWORD}", "NEXTCLOUD_TRUSTED_DOMAINS={host} localhost" }
            },
            new SvcTemplate
            {
                Id = "gitea", Title = "Gitea", Image = "gitea/gitea:1", Role = SvcRole.Web, Port = 3000, MemMb = 512, Cpus = 1, App = true,
                Desc = "Forge Git légère : dépôts, tickets, revues. SSH sur le port 2222.",
                Volumes = new[] { "data:/data" }, Extra = new[] { "2222:22/tcp" },
                Fixed = new[] { "USER_UID: \"1000\"", "USER_GID: \"1000\"" },
                Link = new[] { "?db GITEA__database__DB_TYPE=postgres", "GITEA__database__HOST={db.host}:{db.port}", "GITEA__database__NAME={db.NAME}", "GITEA__database__USER={db.USER}",
                    "GITEA__database__PASSWD={db.PASSWORD}", "GITEA__server__ROOT_URL={url}/", "GITEA__server__SSH_PORT=2222", "GITEA__server__SSH_DOMAIN={host}" }
            },
            new SvcTemplate
            {
                Id = "gitlab", Title = "GitLab CE", Image = "gitlab/gitlab-ce:latest", Role = SvcRole.Web, Port = 80, MemMb = 4096, Cpus = 2, App = true, Setuid = true, Shm = "256m",
                Desc = "Forge complète : Git, CI/CD, registre, wiki. SSH sur le port 2224.",
                Vars = new[] { V("GITLAB_ROOT_PASSWORD", "ROOT_PASSWORD", VarKind.Secret) },
                Volumes = new[] { "config:/etc/gitlab", "logs:/var/log/gitlab", "data:/var/opt/gitlab" }, Extra = new[] { "2224:22/tcp" },
                // listen_port garde nginx sur le port 80 du conteneur, quel que soit le port de l'adresse publique.
                Link = new[] { "GITLAB_OMNIBUS_CONFIG=external_url '{url}'; nginx['listen_port'] = 80; gitlab_rails['gitlab_shell_ssh_port'] = 2224; prometheus_monitoring['enable'] = false" }
            },
            new SvcTemplate
            {
                Id = "vaultwarden", Title = "Vaultwarden", Image = "vaultwarden/server:latest", Role = SvcRole.Web, Port = 80, MemMb = 256, Cpus = 0.5, App = true,
                Desc = "Coffre de mots de passe compatible avec les applications Bitwarden.",
                Vars = new[] { V("ADMIN_TOKEN", "ADMIN_TOKEN", VarKind.Secret) },
                Volumes = new[] { "data:/data" },
                Link = new[] { "DOMAIN={url}" }
            },
            new SvcTemplate
            {
                Id = "wordpress", Title = "WordPress", Image = "wordpress:apache", Role = SvcRole.Web, Port = 80, MemMb = 512, Cpus = 1, App = true,
                Desc = "Site et blog, avec sa base MariaDB.",
                Volumes = new[] { "data:/var/www/html" },
                Link = new[] { "WORDPRESS_DB_HOST={db.host}", "WORDPRESS_DB_USER={db.USER}", "WORDPRESS_DB_PASSWORD={db.PASSWORD}", "WORDPRESS_DB_NAME={db.NAME}" }
            },
            new SvcTemplate
            {
                Id = "wireguard", Title = "WireGuard", Image = "lscr.io/linuxserver/wireguard:latest", Role = SvcRole.Web, Port = 0, MemMb = 128, Cpus = 0.5, App = true, Setuid = true,
                Desc = "VPN : rejoignez ce réseau depuis l'extérieur. Configurations des appareils dans le volume config.",
                Volumes = new[] { "config:/config" }, Extra = new[] { "51820:51820/udp" },
                Caps = new[] { "NET_ADMIN" }, Sysctls = new[] { "net.ipv4.conf.all.src_valid_mark=1" },
                Fixed = new[] { "PUID: \"1000\"", "PGID: \"1000\"", "SERVERPORT: \"51820\"", "PEERDNS: auto", "INTERNAL_SUBNET: 10.13.13.0" },
                Link = new[] { "SERVERURL={host}", "TZ={tz}" }
            },
            new SvcTemplate
            {
                Id = "minecraft", Title = "Serveur Minecraft", Image = "itzg/minecraft-server:latest", Role = SvcRole.Web, Port = 25565, MemMb = 3072, Cpus = 2, App = true,
                Desc = "Serveur Java : Vanilla, Paper ou Fabric, version au choix.",
                Volumes = new[] { "data:/data" },
                Link = new[] { "TZ={tz}" }
            }
        };

        public static SvcTemplate Template(string id) => Catalog.FirstOrDefault(t => t.Id == id);

        public static string Prefix(ComposeService s) => s.Name.ToUpperInvariant().Replace('-', '_');
        public static string VarName(ComposeService s, SvcVar v) => Prefix(s) + "_" + v.Suffix;
        private static string SecretName(ComposeService s, SvcVar v) => (Prefix(s) + "_" + v.Suffix).ToLowerInvariant();

        /// <summary>Nouveau service tiré du modèle, avec un nom libre dans le projet.</summary>
        public static ComposeService NewService(ComposeProject p, SvcTemplate t, ICollection<int> busy = null)
        {
            var stem = t.Role == SvcRole.Data ? (t.Engine == "redis" ? "cache" : "db") : t.Id;
            var name = stem;
            for (var i = 2; p.Services.Any(s => s.Name == name); i++)
            {
                name = stem + i;
            }
            var published = t.Role != SvcRole.Data && t.Port > 0;
            return new ComposeService { Name = name, Template = t.Id, HostPort = published ? FreePort(p, t.Port < 1024 ? 8080 : t.Port, busy) : 0, Cpus = t.Cpus, MemMb = t.MemMb };
        }

        /// <summary>Premier port libre à partir de from : ni pris par un autre service du projet, ni déjà en écoute sur la machine (busy).</summary>
        public static int FreePort(ComposeProject p, int from, ICollection<int> busy = null)
        {
            var port = from;
            while (port < 65535 && (p.Services.Any(s => s.HostPort == port) || busy?.Contains(port) == true))
            {
                port++;
            }
            return port;
        }

        /// <summary>Variables du .env attendues par le projet, avec leur nature.</summary>
        public static List<KeyValuePair<string, VarKind>> Variables(ComposeProject p) => p.Services
            .Select(s => new { s, t = Template(s.Template) }).Where(x => x.t != null)
            .SelectMany(x => x.t.Vars.Select(v => new KeyValuePair<string, VarKind>(VarName(x.s, v), v.Kind))).ToList();

        // ---------- Secrets ----------

        private const string Alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz23456789";

        /// <summary>Lettres et chiffres seulement : aucun caractère à échapper dans un .env, un shell ou une URL de connexion. 32 signes, près de 190 bits.</summary>
        public static string NewSecret(int length = 32)
        {
            var b = new StringBuilder(length);
            var buf = new byte[1];
            using var rng = RandomNumberGenerator.Create();
            while (b.Length < length)
            {
                rng.GetBytes(buf);
                if (buf[0] < 256 - 256 % Alphabet.Length)
                {
                    b.Append(Alphabet[buf[0] % Alphabet.Length]); // sans biais
                }
            }
            return b.ToString();
        }

        /// <summary>Valeurs manquantes complétées : secrets aléatoires, compte et base au nom du projet. Rien d'existant n'est remplacé.</summary>
        public static Dictionary<string, string> Complete(ComposeProject p, Dictionary<string, string> env)
        {
            var result = new Dictionary<string, string>(env ?? new Dictionary<string, string>());
            var user = p.Name.Replace('-', '_');
            foreach (var v in Variables(p).Where(v => !result.ContainsKey(v.Key) || string.IsNullOrEmpty(result[v.Key])))
            {
                result[v.Key] = v.Value == VarKind.Secret ? NewSecret() : v.Value == VarKind.Admin ? "admin" : user;
            }
            return result;
        }

        private static readonly string[] Weak = { "password", "passwd", "changeme", "admin", "root", "secret", "123456", "azerty", "qwerty", "motdepasse", "example", "test" };

        public static bool IsSecretKey(string key) => Regex.IsMatch(key ?? "", "PASS|SECRET|TOKEN|KEY|PRIVATE|CREDENTIAL", RegexOptions.IgnoreCase);

        /// <summary>Raison pour laquelle une valeur de secret est faible, ou null.</summary>
        public static string WeakReason(string value)
        {
            if (string.IsNullOrEmpty(value))
            {
                return "vide";
            }
            if (value.Length < 16)
            {
                return "trop court (" + value.Length + " signes, 16 au moins)";
            }
            var low = value.ToLowerInvariant();
            if (Weak.Any(w => low.Contains(w)))
            {
                return "contient un mot courant";
            }
            if (value.Distinct().Count() < 6)
            {
                return "trop répétitif";
            }
            return null;
        }

        // ---------- Fichiers générés ----------

        private static string Q(string s) => "\"" + (s ?? "").Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";
        private static string Num(double d) => d.ToString("0.0#", CultureInfo.InvariantCulture);

        private static string Volume(ComposeService s, string spec) => spec.StartsWith("./", StringComparison.Ordinal) ? spec : s.Name + "-" + spec;

        public static string Compose(ComposeProject p)
        {
            if (!IsValidName(p.Name))
            {
                throw new ArgumentException("Nom de projet refusé.");
            }
            var b = new StringBuilder();
            b.AppendLine("# Généré par Vigie. Aucun secret ici : ils sont dans " + (p.FileSecrets ? "secrets/ et .env" : ".env") + ", hors de tout dépôt.");
            b.AppendLine("name: " + p.Name);
            b.AppendLine();
            b.AppendLine("services:");
            var data = p.Services.Where(s => Template(s.Template)?.Role == SvcRole.Data).ToList();
            var firstDb = data.FirstOrDefault(s => Template(s.Template).Engine != "redis");
            var cache = data.FirstOrDefault(s => Template(s.Template).Engine == "redis");
            var host = IsValidHost(p.Host) ? p.Host : "localhost";
            var zone = IsValidZone(p.TimeZone) ? p.TimeZone : "Europe/Paris";
            var volumes = new List<string>();
            var secrets = new List<string>();

            foreach (var s in p.Services)
            {
                var t = Template(s.Template);
                if (t == null || !IsValidName(s.Name))
                {
                    continue;
                }
                b.AppendLine("  " + s.Name + ":");
                b.AppendLine("    image: " + (IsValidImage(s.Image) ? s.Image : t.Image));
                b.AppendLine("    restart: unless-stopped");
                if (t.WorkDir != null)
                {
                    b.AppendLine("    working_dir: " + t.WorkDir);
                }
                if (t.Command != null)
                {
                    b.AppendLine("    command: " + Q(t.Command));
                }

                var env = new List<string>();
                var mine = new List<string>();
                foreach (var v in t.Vars)
                {
                    if (p.FileSecrets && v.File && v.Kind == VarKind.Secret)
                    {
                        var name = SecretName(s, v);
                        env.Add(v.Env + "_FILE: /run/secrets/" + name);
                        mine.Add(name);
                    }
                    else
                    {
                        env.Add(v.Env + ": " + Q("${" + VarName(s, v) + ":?Variable manquante dans .env}"));
                    }
                }
                foreach (var f in t.Fixed)
                {
                    env.Add(f);
                }
                var own = s.Env ?? new Dictionary<string, string>();
                foreach (var raw in t.Link)
                {
                    // « ?db » ou « ?cache » en tête : la ligne n'a de sens qu'avec une base, ou un Redis, dans le projet.
                    var l = raw;
                    if (l.StartsWith("?db ", StringComparison.Ordinal))
                    {
                        if (firstDb == null)
                        {
                            continue;
                        }
                        l = l.Substring(4);
                    }
                    else if (l.StartsWith("?cache ", StringComparison.Ordinal))
                    {
                        if (cache == null)
                        {
                            continue;
                        }
                        l = l.Substring(7);
                    }
                    var eq = l.IndexOf('=');
                    var key = l.Substring(0, eq);
                    if (own.ContainsKey(key))
                    {
                        continue; // le réglage saisi l'emporte, une clé en double casserait le YAML
                    }
                    var value = Resolve(l.Substring(eq + 1), s, firstDb, cache, host, zone);
                    if (value != null)
                    {
                        env.Add(key + ": " + Q(value));
                    }
                }
                foreach (var e in s.Env ?? new Dictionary<string, string>())
                {
                    if (IsValidKey(e.Key) && t.Vars.All(v => v.Env != e.Key))
                    {
                        env.Add(e.Key + ": " + Q(Clean(e.Value)));
                    }
                }
                if (t.Id == "adminer" && firstDb != null)
                {
                    env.Add("ADMINER_DEFAULT_SERVER: " + firstDb.Name);
                }
                // L'application reçoit de quoi joindre la première base du projet, par les mêmes variables.
                if (t.Role == SvcRole.App && firstDb != null && Template(firstDb.Template) is SvcTemplate dt)
                {
                    env.Add("DB_HOST: " + firstDb.Name);
                    env.Add("DB_PORT: " + Q(dt.Port.ToString(CultureInfo.InvariantCulture)));
                    foreach (var v in dt.Vars.Where(v => v.Suffix == "USER" || v.Suffix == "NAME" || v.Suffix == "PASSWORD"))
                    {
                        if (p.FileSecrets && v.File && v.Kind == VarKind.Secret)
                        {
                            env.Add("DB_" + v.Suffix + "_FILE: /run/secrets/" + SecretName(firstDb, v));
                            mine.Add(SecretName(firstDb, v));
                        }
                        else
                        {
                            env.Add("DB_" + v.Suffix + ": " + Q("${" + VarName(firstDb, v) + ":?Variable manquante dans .env}"));
                        }
                    }
                }
                if (env.Count > 0)
                {
                    b.AppendLine("    environment:");
                    foreach (var e in env)
                    {
                        b.AppendLine("      " + e);
                    }
                }
                if (mine.Count > 0)
                {
                    b.AppendLine("    secrets:");
                    foreach (var m in mine.Distinct())
                    {
                        b.AppendLine("      - " + m);
                    }
                    secrets.AddRange(mine);
                }

                if (t.Volumes.Length > 0)
                {
                    b.AppendLine("    volumes:");
                    foreach (var v in t.Volumes)
                    {
                        var spec = Volume(s, v);
                        b.AppendLine("      - " + spec);
                        if (!spec.StartsWith("./", StringComparison.Ordinal))
                        {
                            volumes.Add(spec.Split(':')[0]);
                        }
                    }
                }

                // Une base n'a pas d'accès sortant : le réseau back est interne. Publier son port exige aussi front.
                var nets = new List<string>();
                var joins = data.Count > 0 && (t.Role == SvcRole.App || t.Role == SvcRole.Tool || UsesData(t));
                if (t.Role != SvcRole.Data || s.HostPort > 0)
                {
                    nets.Add("front");
                }
                if (t.Role == SvcRole.Data || joins)
                {
                    nets.Add("back");
                }
                b.AppendLine("    networks:");
                foreach (var n in nets)
                {
                    b.AppendLine("      - " + n);
                }

                if (s.HostPort > 0 || t.Extra.Length > 0)
                {
                    b.AppendLine("    ports:");
                    if (s.HostPort > 0)
                    {
                        b.AppendLine("      - " + Q((s.Lan ? "" : "127.0.0.1:") + s.HostPort + ":" + t.Port));
                    }
                    foreach (var x in t.Extra)
                    {
                        b.AppendLine("      - " + Q((s.Lan ? "" : "127.0.0.1:") + x));
                    }
                }
                if (t.Caps.Length > 0)
                {
                    b.AppendLine("    cap_add:");
                    foreach (var c in t.Caps)
                    {
                        b.AppendLine("      - " + c);
                    }
                }
                if (t.Sysctls.Length > 0)
                {
                    b.AppendLine("    sysctls:");
                    foreach (var c in t.Sysctls)
                    {
                        b.AppendLine("      - " + c);
                    }
                }
                if (t.Shm != null)
                {
                    b.AppendLine("    shm_size: " + Q(t.Shm));
                }

                if (joins && t.Id != "rabbitmq")
                {
                    b.AppendLine("    depends_on:");
                    foreach (var d in data)
                    {
                        b.AppendLine("      " + d.Name + ":");
                        b.AppendLine("        condition: " + (Template(d.Template).Health != null ? "service_healthy" : "service_started"));
                    }
                }

                if (t.Health != null)
                {
                    b.AppendLine("    healthcheck:");
                    b.AppendLine("      test: [\"CMD-SHELL\", " + Q(t.Health) + "]");
                    b.AppendLine("      interval: 10s");
                    b.AppendLine("      timeout: 5s");
                    b.AppendLine("      retries: 6");
                    b.AppendLine("      start_period: 30s");
                }

                if (!t.Setuid)
                {
                    b.AppendLine("    security_opt:");
                    b.AppendLine("      - no-new-privileges:true");
                }
                b.AppendLine("    deploy:");
                b.AppendLine("      resources:");
                b.AppendLine("        limits:");
                b.AppendLine("          cpus: " + Q(Num(s.Cpus > 0 ? s.Cpus : t.Cpus)));
                b.AppendLine("          memory: " + (s.MemMb > 0 ? s.MemMb : t.MemMb) + "M");
                b.AppendLine("    logging:");
                b.AppendLine("      driver: json-file");
                b.AppendLine("      options:");
                b.AppendLine("        max-size: \"10m\"");
                b.AppendLine("        max-file: \"3\"");
                b.AppendLine();
            }

            b.AppendLine("networks:");
            b.AppendLine("  front: {}");
            b.AppendLine("  back:");
            b.AppendLine("    internal: true");
            if (volumes.Count > 0)
            {
                b.AppendLine();
                b.AppendLine("volumes:");
                foreach (var v in volumes.Distinct())
                {
                    b.AppendLine("  " + v + ": {}");
                }
            }
            if (secrets.Count > 0)
            {
                b.AppendLine();
                b.AppendLine("secrets:");
                foreach (var name in secrets.Distinct())
                {
                    b.AppendLine("  " + name + ":");
                    b.AppendLine("    file: ./secrets/" + name + ".txt");
                }
            }
            return b.ToString();
        }

        private static bool UsesData(SvcTemplate t) => t.Link.Any(l => l.Contains("{db.") || l.Contains("{cache."));

        /// <summary>Remplace les jetons d'une ligne de <see cref="SvcTemplate.Link"/>. Null si le projet n'a pas ce qu'elle demande.</summary>
        private static string Resolve(string text, ComposeService s, ComposeService db, ComposeService cache, string host, string zone)
        {
            var missing = false;
            var result = TokenRx.Replace(text, m =>
            {
                var token = m.Groups[1].Value;
                if (token == "host")
                {
                    return host;
                }
                if (token == "tz")
                {
                    return zone;
                }
                if (token == "url")
                {
                    return "http://" + host + (s.HostPort > 0 && s.HostPort != 80 ? ":" + s.HostPort.ToString(CultureInfo.InvariantCulture) : "");
                }
                var dot = token.IndexOf('.');
                var scope = token.Substring(0, dot);
                var what = token.Substring(dot + 1);
                var target = scope == "db" ? db : scope == "cache" ? cache : s;
                var tt = target == null ? null : Template(target.Template);
                if (tt == null)
                {
                    missing = true;
                    return "";
                }
                if (what == "host")
                {
                    return target.Name;
                }
                if (what == "port")
                {
                    return tt.Port.ToString(CultureInfo.InvariantCulture);
                }
                var v = tt.Vars.FirstOrDefault(x => x.Suffix == what);
                if (v == null)
                {
                    missing = true;
                    return "";
                }
                return "${" + VarName(target, v) + ":?Variable manquante dans .env}";
            });
            return missing ? null : result;
        }

        /// <summary>Secrets Docker d'un projet : nom du fichier sous secrets/ et variable du .env qui en donne la valeur.</summary>
        public static List<KeyValuePair<string, string>> SecretFiles(ComposeProject p)
        {
            var list = new List<KeyValuePair<string, string>>();
            if (!p.FileSecrets)
            {
                return list;
            }
            foreach (var s in p.Services)
            {
                var t = Template(s.Template);
                if (t == null)
                {
                    continue;
                }
                foreach (var v in t.Vars.Where(v => v.File && v.Kind == VarKind.Secret))
                {
                    list.Add(new KeyValuePair<string, string>(SecretName(s, v), VarName(s, v)));
                }
            }
            return list;
        }

        public static string EnvFile(ComposeProject p, Dictionary<string, string> env, bool example)
        {
            var b = new StringBuilder();
            b.AppendLine(example
                ? "# Modèle du .env du projet " + p.Name + " : copiez-le en .env et remplissez chaque valeur. Ce fichier-ci peut être versionné."
                : "# Secrets du projet " + p.Name + ", générés par Vigie. Ne jamais versionner ni partager ce fichier.");
            var keys = Variables(p).Select(v => v.Key).Concat(env.Keys).Where(IsValidKey).Distinct().ToList();
            foreach (var k in keys)
            {
                b.AppendLine(k + "=" + (example ? "" : Quote(Clean(env.TryGetValue(k, out var v) ? v : ""))));
            }
            return b.ToString();
        }

        private static readonly Regex PlainRx = new Regex(@"^[A-Za-z0-9_./:@+=,%-]*\z", RegexOptions.Compiled);

        /// <summary>Compose interpole $ et coupe à « # » dans une valeur nue : entre apostrophes, elle est prise telle quelle.</summary>
        public static string Quote(string value)
        {
            if (PlainRx.IsMatch(value))
            {
                return value;
            }
            if (value.IndexOf('\'') < 0)
            {
                return "'" + value + "'";
            }
            return "\"" + value.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("$", "$$") + "\"";
        }

        /// <summary>Une valeur de .env tient sur une ligne : retour à la ligne et caractères de contrôle retirés.</summary>
        public static string Clean(string value) => new string((value ?? "").Where(c => c >= ' ' && c != '\u007f').ToArray());

        public static Dictionary<string, string> ParseEnv(string text)
        {
            var env = new Dictionary<string, string>();
            foreach (var raw in (text ?? "").Split('\n').Take(2000))
            {
                var line = raw.TrimEnd('\r').Trim();
                if (line.Length == 0 || line.StartsWith("#", StringComparison.Ordinal))
                {
                    continue;
                }
                if (line.StartsWith("export ", StringComparison.Ordinal))
                {
                    line = line.Substring(7).TrimStart();
                }
                var eq = line.IndexOf('=');
                if (eq <= 0)
                {
                    continue;
                }
                var key = line.Substring(0, eq).Trim();
                var value = line.Substring(eq + 1).Trim();
                if (value.Length >= 2 && value[0] == '\'' && value[value.Length - 1] == '\'')
                {
                    value = value.Substring(1, value.Length - 2);
                }
                else if (value.Length >= 2 && value[0] == '"' && value[value.Length - 1] == '"')
                {
                    value = value.Substring(1, value.Length - 2).Replace("$$", "$").Replace("\\\"", "\"").Replace("\\\\", "\\");
                }
                if (IsValidKey(key))
                {
                    env[key] = value;
                }
            }
            return env;
        }

        public const string GitIgnore = "# Secrets : jamais dans un dépôt.\n.env\nsecrets/\nsauvegardes/\n";

        public static string Makefile(ComposeProject p)
        {
            const string t = "\t";
            var b = new StringBuilder();
            b.AppendLine("# Généré par Vigie pour le projet " + p.Name + ". Sous Linux, WSL ou macOS : make help");
            b.AppendLine("COMPOSE ?= docker compose");
            b.AppendLine("PROJECT := " + p.Name);
            b.AppendLine("s ?=");
            b.AppendLine();
            b.AppendLine(".PHONY: help up down restart logs ps pull update build config shell backup clean");
            b.AppendLine();
            b.AppendLine("help: ## Liste les commandes");
            b.AppendLine(t + "@grep -E '^[a-z]+:.*## ' $(MAKEFILE_LIST) | awk 'BEGIN {FS = \":.*## \"} {printf \"  %-9s %s\\n\", $$1, $$2}'");
            b.AppendLine();
            b.AppendLine("up: ## Démarre le projet en arrière-plan");
            b.AppendLine(t + "$(COMPOSE) up -d");
            b.AppendLine();
            b.AppendLine("down: ## Arrête et retire les conteneurs (les volumes restent)");
            b.AppendLine(t + "$(COMPOSE) down");
            b.AppendLine();
            b.AppendLine("restart: ## Redémarre un service (s=nom) ou tout le projet");
            b.AppendLine(t + "$(COMPOSE) restart $(s)");
            b.AppendLine();
            b.AppendLine("logs: ## Suit les journaux (s=nom pour un seul service)");
            b.AppendLine(t + "$(COMPOSE) logs -f --tail=200 $(s)");
            b.AppendLine();
            b.AppendLine("ps: ## État des services");
            b.AppendLine(t + "$(COMPOSE) ps");
            b.AppendLine();
            b.AppendLine("pull: ## Télécharge les images");
            b.AppendLine(t + "$(COMPOSE) pull");
            b.AppendLine();
            b.AppendLine("update: pull ## Met à jour les images puis relance");
            b.AppendLine(t + "$(COMPOSE) up -d --remove-orphans");
            b.AppendLine();
            b.AppendLine("build: ## Reconstruit les images locales");
            b.AppendLine(t + "$(COMPOSE) build --pull");
            b.AppendLine();
            b.AppendLine("config: ## Vérifie la configuration et le .env");
            b.AppendLine(t + "$(COMPOSE) config --quiet && echo \"Configuration valide\"");
            b.AppendLine();
            b.AppendLine("shell: ## Ouvre un shell dans un service : make shell s=db");
            b.AppendLine(t + "@test -n \"$(s)\" || { echo \"Précisez le service : make shell s=nom\"; exit 1; }");
            b.AppendLine(t + "$(COMPOSE) exec $(s) sh");
            b.AppendLine();
            b.AppendLine("backup: ## Archive chaque volume dans sauvegardes/");
            b.AppendLine(t + "@mkdir -p sauvegardes");
            b.AppendLine(t + "@for v in $$($(COMPOSE) config --volumes); do \\");
            b.AppendLine(t + "  docker run --rm -v $(PROJECT)_$$v:/v:ro -v \"$$(pwd)/sauvegardes:/b\" alpine:3.20 \\");
            b.AppendLine(t + "    tar czf /b/$$v-$$(date +%Y%m%d-%H%M%S).tar.gz -C /v . && echo \"$$v sauvegardé\"; \\");
            b.AppendLine(t + "done");
            b.AppendLine();
            b.AppendLine("clean: ## Retire aussi les volumes : DONNÉES PERDUES, confirmation demandée");
            b.AppendLine(t + "@printf 'Supprimer les volumes et leurs données ? [o/N] '; read r; [ \"$$r\" = o ] && $(COMPOSE) down -v || echo Annulé");
            return b.ToString();
        }

        // ---------- Analyse ----------

        /// <summary>Contrôles de sécurité et de ressources, sans rien lire du système : l'hôte fournit sa mémoire et ses ports occupés.</summary>
        public static List<Finding> Analyze(ComposeProject p, Dictionary<string, string> env, long hostMemBytes = 0, ICollection<int> busyPorts = null)
        {
            var found = new List<Finding>();
            if (!IsValidName(p.Name))
            {
                found.Add(new Finding { Level = FindingLevel.Block, Title = "Nom de projet refusé", Text = "Minuscules, chiffres, tiret et souligné, 41 signes au plus." });
            }
            if (p.Services.Count == 0)
            {
                found.Add(new Finding { Level = FindingLevel.Info, Title = "Projet vide", Text = "Ajoutez des services depuis le catalogue." });
            }

            foreach (var g in p.Services.GroupBy(s => s.Name).Where(g => g.Count() > 1))
            {
                found.Add(new Finding { Level = FindingLevel.Block, Title = "Service « " + g.Key + " » en double", Subject = g.Key });
            }
            foreach (var s in p.Services.Where(s => !IsValidName(s.Name)))
            {
                found.Add(new Finding { Level = FindingLevel.Block, Title = "Nom de service refusé : " + s.Name, Subject = s.Name });
            }
            foreach (var g in p.Services.Where(s => s.HostPort > 0).GroupBy(s => s.HostPort).Where(g => g.Count() > 1))
            {
                found.Add(new Finding { Level = FindingLevel.Block, Title = "Port " + g.Key + " publié deux fois", Text = string.Join(", ", g.Select(s => s.Name)) });
            }

            foreach (var s in p.Services)
            {
                var t = Template(s.Template);
                if (t == null)
                {
                    found.Add(new Finding { Level = FindingLevel.Block, Title = s.Name + " : modèle inconnu", Subject = s.Name });
                    continue;
                }
                if (s.HostPort < 0 || s.HostPort > 65535)
                {
                    found.Add(new Finding { Level = FindingLevel.Block, Title = s.Name + " : port refusé", Subject = s.Name });
                }
                if (s.HostPort > 0 && busyPorts?.Contains(s.HostPort) == true)
                {
                    found.Add(new Finding { Level = FindingLevel.Warn, Title = s.Name + " : port " + s.HostPort + " déjà pris", Text = "Un programme écoute déjà sur ce port de la machine : le service ne démarrera pas.", Subject = s.Name });
                }
                if (t.Role == SvcRole.Data && s.HostPort > 0)
                {
                    found.Add(new Finding
                    {
                        Level = s.Lan ? FindingLevel.Block : FindingLevel.Info,
                        Title = s.Name + " : base publiée" + (s.Lan ? " sur le réseau" : " sur la machine"),
                        Text = s.Lan ? "Une base ouverte au réseau local est une cible : publiez-la sur 127.0.0.1, ou passez par Adminer." : "Pratique pour un client de base de données local. Retirez le port si personne n'en a besoin.",
                        Subject = s.Name
                    });
                }
                else if (s.Lan && s.HostPort > 0)
                {
                    found.Add(new Finding { Level = FindingLevel.Warn, Title = s.Name + " : ouvert au réseau local", Text = "Port " + s.HostPort + " joignable par les autres appareils si le pare-feu le laisse passer.", Subject = s.Name });
                }
                if (t.Role == SvcRole.Tool && s.Lan)
                {
                    found.Add(new Finding { Level = FindingLevel.Warn, Title = s.Name + " : outil d'administration exposé", Text = "Gardez-le sur 127.0.0.1 : il donne accès aux données.", Subject = s.Name });
                }
                if (s.MemMb > 0 && s.MemMb < 64)
                {
                    found.Add(new Finding { Level = FindingLevel.Warn, Title = s.Name + " : mémoire très basse", Text = s.MemMb + " Mo : le service risque d'être tué au démarrage.", Subject = s.Name });
                }
            }

            foreach (var v in Variables(p))
            {
                env.TryGetValue(v.Key, out var value);
                if (string.IsNullOrEmpty(value))
                {
                    found.Add(new Finding { Level = FindingLevel.Block, Title = v.Key + " vide", Text = "Compose refusera de démarrer : régénérez les secrets manquants." });
                }
                else if (v.Value == VarKind.Secret && WeakReason(value) is string why)
                {
                    found.Add(new Finding { Level = FindingLevel.Warn, Title = v.Key + " faible", Text = "Secret " + why + ". Régénérez-le avant le premier lancement : une base déjà créée garde l'ancien." });
                }
            }

            var mem = p.Services.Sum(s => (long)(s.MemMb > 0 ? s.MemMb : Template(s.Template)?.MemMb ?? 0)) << 20;
            if (hostMemBytes > 0 && mem > hostMemBytes / 2)
            {
                found.Add(new Finding { Level = FindingLevel.Warn, Title = "Mémoire réservée élevée", Text = "Les limites additionnées (" + Fmt.Size(mem) + ") dépassent la moitié de la mémoire de la machine (" + Fmt.Size(hostMemBytes) + ")." });
            }
            return found;
        }
    }
}

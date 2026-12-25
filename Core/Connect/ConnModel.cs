using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Vigie.Core.Connect
{
    public enum ConnKind { Ssh, Sftp, Telnet, Rlogin, Xdmcp, Rdp, Vnc, Ftp, Serial, File, Shell, Browser, Mosh, S3 }

    /// <summary>Où s'affiche une session : terminal, explorateur de fichiers, les deux, ou programme externe.</summary>
    public enum ConnSurface { Terminal, Files, TerminalAndFiles, External }

    public sealed class ConnFolder
    {
        public Guid Id { get; set; } = Guid.NewGuid();
        public string Name { get; set; }
        public Guid? Parent { get; set; }
        public string Icon { get; set; }
        public string Color { get; set; }
        public bool Expanded { get; set; } = true;
    }

    /// <summary>
    /// Une session mémorisée. Tout ce qu'elle contient est chiffré avec le coffre, réglages compris : un nom d'hôte ou de compte
    /// en dit déjà long. <see cref="Secrets"/> est à part pour qu'aucune vue, aucun journal ni aucun export ne le touche par mégarde.
    /// </summary>
    public sealed class ConnEntry
    {
        public Guid Id { get; set; } = Guid.NewGuid();
        public string Name { get; set; }
        public ConnKind Kind { get; set; }
        public Guid? Folder { get; set; }
        public string Icon { get; set; }
        public string Color { get; set; }
        public string Notes { get; set; }
        public Dictionary<string, string> Opts { get; set; } = new Dictionary<string, string>();
        public Dictionary<string, string> Secrets { get; set; } = new Dictionary<string, string>();

        /// <summary>VM Hyper-V suivie : son adresse se relit à chaque connexion, le DHCP la change.</summary>
        public Guid? Vm { get; set; }
        public DateTime Created { get; set; } = DateTime.UtcNow;
        public DateTime? LastUsed { get; set; }

        public string Opt(string key, string def = "") => Opts.TryGetValue(key, out var v) && v != null ? v : def;
        public bool Flag(string key) => Opt(key) == "1";
        public int Int(string key, int def) => int.TryParse(Opt(key), NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : def;
        public string Secret(string key) => Secrets.TryGetValue(key, out var v) && !string.IsNullOrEmpty(v) ? v : null;

        public string Host => Opt(ConnKeys.Host);
        public string User => Opt(ConnKeys.User);
        public int Port => Int(ConnKeys.Port, ConnCatalog.Info(Kind).DefaultPort);

        public ConnEntry Clone()
        {
            var c = (ConnEntry)MemberwiseClone();
            c.Opts = new Dictionary<string, string>(Opts);
            c.Secrets = new Dictionary<string, string>(Secrets);
            return c;
        }
    }

    /// <summary>Contenu du coffre, sérialisé puis chiffré d'un bloc.</summary>
    public sealed class VaultData
    {
        public int Version { get; set; } = 1;
        /// <summary>Minutes d'inactivité avant verrouillage, avec mot de passe maître. 0 : jamais.</summary>
        public int AutoLock { get; set; } = 15;
        public List<ConnFolder> Folders { get; set; } = new List<ConnFolder>();
        public List<ConnEntry> Entries { get; set; } = new List<ConnEntry>();
    }

    /// <summary>Clés de <see cref="ConnEntry.Opts"/> et <see cref="ConnEntry.Secrets"/> partagées par plusieurs protocoles.</summary>
    public static class ConnKeys
    {
        public const string Host = "host", Port = "port", User = "user", Auth = "auth", KeyFile = "keyfile", Tunnel = "tunnel", Path = "path";
        // Secrets
        public const string Password = "password", Passphrase = "passphrase", KeyData = "keydata", SecretKey = "secretkey", Token = "token";
    }

    public enum FieldType { Text, Int, Bool, Choice, Secret, File, Folder, Multiline, Session }

    public sealed class ConnField
    {
        public string Key, Label, Help, Default, Group;
        public FieldType Type;
        public string[] Choices, ChoiceLabels;
        public int Min, Max;
        public bool IsSecret => Type == FieldType.Secret || (Type == FieldType.Multiline && Key == ConnKeys.KeyData);
    }

    public sealed class ConnKindInfo
    {
        public ConnKind Kind;
        public string Title, Glyph, Tagline;
        /// <summary>Chiffré de bout en bout par le protocole lui-même, sans tunnel.</summary>
        public bool Encrypted;
        public int DefaultPort;
        public ConnSurface Surface;
        public IReadOnlyList<ConnField> Fields;
        public override string ToString() => Title;
    }

    /// <summary>
    /// Les protocoles et leurs réglages. L'éditeur se construit d'après cette table : ajouter un réglage, c'est ajouter une ligne,
    /// puis le lire là où la session s'ouvre.
    /// </summary>
    public static class ConnCatalog
    {
        private static ConnField F(string key, string label, FieldType type = FieldType.Text, string def = null, string help = null, string group = "Connexion") =>
            new ConnField { Key = key, Label = label, Type = type, Default = def, Help = help, Group = group };

        private static ConnField C(string key, string label, string def, string[] values, string[] labels, string help = null, string group = "Connexion") =>
            new ConnField { Key = key, Label = label, Type = FieldType.Choice, Default = def, Choices = values, ChoiceLabels = labels, Help = help, Group = group };

        private static ConnField N(string key, string label, int def, int min, int max, string help = null, string group = "Connexion") =>
            new ConnField { Key = key, Label = label, Type = FieldType.Int, Default = def.ToString(CultureInfo.InvariantCulture), Min = min, Max = max, Help = help, Group = group };

        private static ConnField Host => F(ConnKeys.Host, "Hôte", help: "Nom ou adresse IP. Jamais de tiret initial.");
        private static ConnField Port(int def) => N(ConnKeys.Port, "Port", def, 1, 65535);
        private static ConnField User => F(ConnKeys.User, "Compte");
        private static ConnField Password(string group = "Authentification") => F(ConnKeys.Password, "Mot de passe", FieldType.Secret, help: "Chiffré dans le coffre de Vigie. Laisser vide pour le demander à chaque connexion.", group: group);
        private static ConnField Tunnel => F(ConnKeys.Tunnel, "Tunnel SSH", FieldType.Session, help: "Passer par une session SSH mémorisée : le trafic est chiffré jusqu'à cette machine.", group: "Sécurité");

        private static IEnumerable<ConnField> SshAuth() => new[]
        {
            C(ConnKeys.Auth, "Méthode", "key", new[] { "key", "password", "agent", "interactive" }, new[] { "Clé privée", "Mot de passe", "Agent ssh-agent", "Question du serveur" }, group: "Authentification"),
            Password(),
            F(ConnKeys.KeyFile, "Fichier de clé", FieldType.File, help: "Clé laissée à sa place sur le disque.", group: "Authentification"),
            new ConnField { Key = ConnKeys.KeyData, Label = "Clé importée", Type = FieldType.Multiline, Help = "Clé privée gardée dans le coffre, et non sur le disque. Écrite le temps de la connexion dans un fichier réservé au compte, puis effacée.", Group = "Authentification" },
            F(ConnKeys.Passphrase, "Phrase secrète de la clé", FieldType.Secret, group: "Authentification"),
        };

        private static ConnField Highlight => F("highlight", "Surbrillance des mots-clés", FieldType.Bool, "1", "Erreurs en rouge, succès en vert, adresses IP, liens et dates, sur le texte que le serveur ne colore pas. Aussi dans le menu du terminal.", "Affichage");

        private static readonly string[] Terms = { "xterm-256color", "xterm", "vt100", "linux" };

        public static readonly IReadOnlyList<ConnKindInfo> All = new[]
        {
            K(ConnKind.Ssh, "SSH", "", "Terminal sécurisé et arborescence des fichiers", true, 22, ConnSurface.TerminalAndFiles,
                new[] { Host, Port(22), User }.Concat(SshAuth()).Concat(new[]
                {
                    F("jump", "Rebond (ProxyJump)", FieldType.Session, help: "Passer par une autre session SSH, sans y ouvrir de shell.", group: "Réseau"),
                    F("forwards", "Redirections", FieldType.Multiline, help: "Une par ligne : L 8080:localhost:80, R 9000:localhost:9000 ou D 1080. Écoute sur 127.0.0.1.", group: "Réseau"),
                    N("keepalive", "Maintien (s)", 30, 0, 3600, "0 pour couper. Évite qu'un pare-feu ne ferme une session inactive.", "Réseau"),
                    F("compression", "Compression", FieldType.Bool, "0", group: "Réseau"),
                    F("files", "Arborescence des fichiers", FieldType.Bool, "1", "Panneau SFTP à côté du terminal.", "Affichage"),
                    C("term", "Type de terminal", "xterm-256color", Terms, Terms, group: "Affichage"),
                    Highlight,
                    F("command", "Commande à l'ouverture", help: "Laisser vide pour le shell du compte.", group: "Affichage"),
                    F("x11", "Affichage X11", FieldType.Bool, "0", "Les programmes graphiques s'ouvrent ici. Demande un serveur X sur ce poste.", "Sécurité"),
                    F("agentfwd", "Prêter l'agent SSH", FieldType.Bool, "0", "Déconseillé : un administrateur de la machine distante pourrait utiliser vos clés pendant la session.", "Sécurité"),
                    F("modern", "Algorithmes modernes seulement", FieldType.Bool, "1", "Refuse les échanges de clés, chiffrements et signatures dépassés.", "Sécurité"),
                })),
            K(ConnKind.Sftp, "SFTP", "", "Fichiers distants par SSH", true, 22, ConnSurface.Files,
                new[] { Host, Port(22), User }.Concat(SshAuth()).Concat(new[]
                {
                    F("jump", "Rebond (ProxyJump)", FieldType.Session, group: "Réseau"),
                    F(ConnKeys.Path, "Dossier de départ", group: "Affichage"),
                    F("modern", "Algorithmes modernes seulement", FieldType.Bool, "1", group: "Sécurité"),
                })),
            K(ConnKind.Telnet, "Telnet", "", "Terminal non chiffré, matériel réseau ancien", false, 23, ConnSurface.Terminal, new[]
            {
                Host, Port(23),
                C("term", "Type de terminal", "xterm-256color", Terms, Terms, group: "Affichage"),
                Highlight,
                C("newline", "Touche Entrée", "crlf", new[] { "crlf", "cr", "lf" }, new[] { "CR LF", "CR", "LF" }, group: "Affichage"),
            }),
            K(ConnKind.Rlogin, "Rsh / Rlogin", "", "Terminal Unix historique, non chiffré", false, 513, ConnSurface.Terminal, new[]
            {
                Host, Port(513), User,
                F("localuser", "Compte local annoncé", help: "Par défaut, le compte Windows.", group: "Connexion"),
                C("term", "Type de terminal", "xterm", Terms, Terms, group: "Affichage"),
            }),
            K(ConnKind.Xdmcp, "XDMCP", "", "Bureau X11 distant, par un serveur X local", false, 177, ConnSurface.External, new[]
            {
                Host, Port(177),
                C("mode", "Mode", "query", new[] { "query", "indirect", "broadcast" }, new[] { "Direct", "Indirect", "Diffusion" }),
                F("xserver", "Serveur X", FieldType.File, help: "VcXsrv ou Xming. Vigie cherche aussi dans Program Files.", group: "Programme"),
                N("display", "Écran X", 1, 0, 63, group: "Programme"),
            }),
            K(ConnKind.Rdp, "RDP", "", "Bureau à distance Windows", true, 3389, ConnSurface.External, new[]
            {
                Host, Port(3389), User,
                F("domain", "Domaine"),
                Password(),
                C("screen", "Affichage", "window", new[] { "window", "full", "multi" }, new[] { "Fenêtre", "Plein écran", "Tous les écrans" }, group: "Affichage"),
                N("width", "Largeur", 1600, 640, 7680, group: "Affichage"),
                N("height", "Hauteur", 900, 480, 4320, group: "Affichage"),
                F("admin", "Session d'administration", FieldType.Bool, "0", group: "Affichage"),
                F("gateway", "Passerelle RD", group: "Réseau"),
                F("clipboard", "Presse-papiers partagé", FieldType.Bool, "1", group: "Partages"),
                F("drives", "Disques de ce poste", FieldType.Bool, "0", "La machine distante pourrait lire et écrire vos fichiers.", "Partages"),
                F("printers", "Imprimantes", FieldType.Bool, "0", group: "Partages"),
                C("audio", "Son", "local", new[] { "local", "remote", "none" }, new[] { "Ici", "Sur la machine distante", "Aucun" }, group: "Partages"),
                F("nla", "Authentification réseau (NLA)", FieldType.Bool, "1", "Identifie l'utilisateur avant d'ouvrir la session. À garder.", "Sécurité"),
                Tunnel,
            }),
            K(ConnKind.Vnc, "VNC", "", "Bureau distant multiplateforme", false, 5900, ConnSurface.External, new[]
            {
                Host, Port(5900),
                Password(),
                F("viewer", "Visionneuse", FieldType.File, help: "TigerVNC, TightVNC, RealVNC ou UltraVNC. Vigie cherche aussi dans Program Files.", group: "Programme"),
                F("viewonly", "Lecture seule", FieldType.Bool, "0", group: "Affichage"),
                Tunnel,
            }),
            K(ConnKind.Ftp, "FTP / FTPS", "", "Fichiers distants, chiffrés en FTPS", false, 21, ConnSurface.Files, new[]
            {
                Host, Port(21), User, Password(),
                C("security", "Chiffrement", "explicit", new[] { "explicit", "none" }, new[] { "FTPS explicite (TLS)", "Aucun : FTP en clair" }, group: "Sécurité"),
                F("passive", "Mode passif", FieldType.Bool, "1", group: "Réseau"),
                F(ConnKeys.Path, "Dossier de départ", group: "Affichage"),
            }),
            K(ConnKind.Serial, "Série", "", "Port COM : routeur, automate, carte embarquée", true, 0, ConnSurface.Terminal, new[]
            {
                F("com", "Port", help: "COM1, COM3…"),
                C("baud", "Débit", "115200", new[] { "1200", "2400", "4800", "9600", "19200", "38400", "57600", "115200", "230400", "460800", "921600" }, null),
                C("databits", "Bits de données", "8", new[] { "7", "8" }, null),
                C("parity", "Parité", "none", new[] { "none", "even", "odd", "mark", "space" }, new[] { "Aucune", "Paire", "Impaire", "Marque", "Espace" }),
                C("stopbits", "Bits d'arrêt", "1", new[] { "1", "1.5", "2" }, null),
                C("flow", "Contrôle de flux", "none", new[] { "none", "xonxoff", "rtscts" }, new[] { "Aucun", "XON/XOFF", "RTS/CTS" }),
                F("localecho", "Écho local", FieldType.Bool, "0", group: "Affichage"),
                C("newline", "Touche Entrée", "cr", new[] { "cr", "crlf", "lf" }, new[] { "CR", "CR LF", "LF" }, group: "Affichage"),
            }),
            K(ConnKind.File, "Dossier", "", "Dossier de ce poste ou d'un partage", true, 0, ConnSurface.Files, new[]
            {
                F(ConnKeys.Path, "Dossier", FieldType.Folder),
            }),
            K(ConnKind.Shell, "Shell local", "", "PowerShell, cmd ou distribution WSL", true, 0, ConnSurface.Terminal, new[]
            {
                C("shell", "Shell", "powershell", new[] { "powershell", "pwsh", "cmd", "wsl" }, new[] { "Windows PowerShell", "PowerShell 7", "Invite de commandes", "WSL" }),
                F("distro", "Distribution WSL", help: "Vide pour la distribution par défaut."),
                F(ConnKeys.Path, "Dossier de départ", FieldType.Folder),
            }),
            K(ConnKind.Browser, "Navigateur", "", "Interface web d'un équipement ou d'un service", false, 443, ConnSurface.External, new[]
            {
                F("url", "Adresse", help: "http:// ou https:// seulement."),
                Tunnel,
            }),
            K(ConnKind.Mosh, "Mosh", "", "Terminal mobile qui survit aux coupures, par WSL", true, 22, ConnSurface.Terminal, new[]
            {
                Host, Port(22), User,
                F("distro", "Distribution WSL", help: "Le client mosh y est installé. Vide pour la distribution par défaut."),
                F("udp", "Ports UDP", def: "60000:61000", group: "Réseau"),
                F(ConnKeys.KeyFile, "Fichier de clé (dans WSL)", help: "Chemin Linux, par exemple ~/.ssh/id_ed25519.", group: "Authentification"),
            }),
            K(ConnKind.S3, "Amazon S3", "", "Seaux S3 et compatibles (MinIO, Wasabi, OVH…)", true, 443, ConnSurface.Files, new[]
            {
                F("endpoint", "Point d'accès", def: "s3.amazonaws.com", help: "Nom d'hôte seul, sans https://."),
                F("region", "Région", def: "eu-west-3"),
                F("bucket", "Seau", help: "Vide pour lister tous les seaux du compte."),
                F("accesskey", "Clé d'accès", group: "Authentification"),
                F(ConnKeys.SecretKey, "Clé secrète", FieldType.Secret, group: "Authentification"),
                F(ConnKeys.Token, "Jeton de session", FieldType.Secret, help: "Seulement pour des identifiants temporaires (STS).", group: "Authentification"),
                F("pathstyle", "Adressage par chemin", FieldType.Bool, "0", "Nécessaire pour MinIO et la plupart des services compatibles.", "Réseau"),
                F("http", "Autoriser HTTP sans TLS", FieldType.Bool, "0", "Uniquement pour un service local de test.", "Sécurité"),
            }),
        };

        private static ConnKindInfo K(ConnKind kind, string title, string glyph, string tag, bool encrypted, int port, ConnSurface surface, IEnumerable<ConnField> fields) =>
            new ConnKindInfo { Kind = kind, Title = title, Glyph = glyph, Tagline = tag, Encrypted = encrypted, DefaultPort = port, Surface = surface, Fields = fields.ToList() };

        public static ConnKindInfo Info(ConnKind kind) => All.First(k => k.Kind == kind);

        /// <summary>Glyphes proposés pour une session ou un dossier (Segoe MDL2 Assets).</summary>
        public static readonly string[] Icons =
        {
            "", "", "", "", "", "", "", "", "", "",
            "", "", "", "", "", "", "", "", "", "",
        };

        /// <summary>Couleurs d'étiquette : des clés du thème, jamais des couleurs en dur.</summary>
        public static readonly string[] Colors = { "B.Accent", "B.Accent2", "B.Good", "B.Warn", "B.Bad", "B.Dim" };
    }

    /// <summary>Contrôles des valeurs qui partent vers un programme ou sur le réseau. Une valeur refusée ne sort jamais.</summary>
    public static class ConnCheck
    {
        private static readonly Regex HostRx = new Regex(@"^[A-Za-z0-9_](?:[A-Za-z0-9_\-\.]{0,251}[A-Za-z0-9_])?\z", RegexOptions.Compiled);
        private static readonly Regex UserRx = new Regex(@"^[A-Za-z0-9_][A-Za-z0-9_.\-@]{0,63}\z", RegexOptions.Compiled);
        private static readonly Regex DomainRx = new Regex(@"^[A-Za-z0-9][A-Za-z0-9_.\-]{0,63}\z", RegexOptions.Compiled);

        /// <summary>Nom DNS ou adresse IP. Le tiret initial est refusé : ssh et d'autres le prendraient pour une option.</summary>
        public static bool IsHost(string s)
        {
            if (string.IsNullOrEmpty(s) || s.Length > 253)
            {
                return false;
            }
            if (IPAddress.TryParse(s, out var ip))
            {
                return s.IndexOf('%') < 0 || ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6;
            }
            return HostRx.IsMatch(s);
        }

        public static bool IsUser(string s) => s != null && UserRx.IsMatch(s);
        public static bool IsDomain(string s) => s != null && DomainRx.IsMatch(s);
        public static bool IsPort(int p) => p > 0 && p < 65536;

        /// <summary>Message d'erreur, ou null si la session peut partir.</summary>
        public static string Validate(ConnEntry e)
        {
            var info = ConnCatalog.Info(e.Kind);
            if (string.IsNullOrWhiteSpace(e.Name))
            {
                return "Donnez un nom à la session.";
            }
            if (info.Fields.Any(f => f.Key == ConnKeys.Host) && e.Vm == null && !IsHost(e.Host))
            {
                return "Hôte refusé : nom DNS ou adresse IP, sans espace ni tiret initial.";
            }
            if (info.Fields.Any(f => f.Key == ConnKeys.Port) && !IsPort(e.Port))
            {
                return "Port entre 1 et 65535.";
            }
            if (!string.IsNullOrEmpty(e.User) && !IsUser(e.User))
            {
                return "Compte refusé : lettres, chiffres, point, tiret, souligné et @.";
            }
            foreach (var f in info.Fields.Where(f => f.Type == FieldType.Int))
            {
                var v = e.Int(f.Key, int.Parse(f.Default ?? "0", CultureInfo.InvariantCulture));
                if (v < f.Min || v > f.Max)
                {
                    return f.Label + " : entre " + f.Min + " et " + f.Max + ".";
                }
            }
            return null;
        }
    }

    // ---------- Contrats communs aux moteurs ----------

    public sealed class RemoteItem
    {
        public string Name { get; set; }
        public string Path { get; set; }
        public bool Dir { get; set; }
        public bool Link { get; set; }
        public long Size { get; set; }
        public DateTime? Modified { get; set; }
        public string Perms { get; set; }
        public string SizeText => Dir ? "" : Fmt.Size(Size);
        public string ModifiedText => Modified?.ToLocalTime().ToString("dd/MM/yyyy HH:mm") ?? "";
        public string Glyph => Dir ? "" : Link ? "" : "";
    }

    /// <summary>
    /// Système de fichiers distant : SFTP, FTP, S3 ou dossier local. Les noms viennent du serveur et ne sont pas dignes de confiance :
    /// <see cref="LocalName"/> les rend sûrs avant d'écrire quoi que ce soit sur ce poste.
    /// </summary>
    public interface IRemoteFs : IDisposable
    {
        string Title { get; }
        Task<string> Home(CancellationToken ct = default);
        Task<List<RemoteItem>> List(string path, CancellationToken ct = default);
        Task Download(RemoteItem item, string localFile, IProgress<long> progress, CancellationToken ct);
        /// <summary>Retourne le chemin distant créé.</summary>
        Task<string> Upload(string localFile, string remoteDir, IProgress<long> progress, CancellationToken ct);
        Task MakeDir(string parent, string name, CancellationToken ct = default);
        Task Delete(RemoteItem item, CancellationToken ct = default);
        Task Rename(RemoteItem item, string newName, CancellationToken ct = default);
        string Parent(string path);
    }

    /// <summary>Flux d'un terminal : pseudo-console d'un processus, socket Telnet ou Rlogin, port série.</summary>
    public interface ITermTransport : IDisposable
    {
        /// <summary>Appelé sur un fil d'arrière-plan. Le tampon est réutilisé : le consommer avant de rendre la main.</summary>
        event Action<byte[], int> Output;
        event Action Exited;
        void Write(byte[] data);
        void Resize(int cols, int rows);
    }

    public static class RemoteNames
    {
        private static readonly HashSet<string> Reserved = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "CON", "PRN", "AUX", "NUL", "CONIN$", "CONOUT$",
            "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
            "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
        };

        /// <summary>
        /// Nom de fichier local tiré d'un nom distant : un serveur hostile pourrait envoyer « ..\..\Démarrage\x.bat »,
        /// un nom réservé ou des caractères de contrôle. Ne retourne jamais de séparateur ni de « .. ».
        /// </summary>
        public static string LocalName(string remote)
        {
            var name = remote ?? "";
            var cut = Math.Max(name.LastIndexOf('/'), name.LastIndexOf('\\'));
            if (cut >= 0)
            {
                name = name.Substring(cut + 1);
            }
            var invalid = System.IO.Path.GetInvalidFileNameChars();
            var chars = name.Select(c => c < 0x20 || invalid.Contains(c) || c == ':' ? '_' : c).ToArray();
            name = new string(chars).Trim().TrimEnd('.', ' ');
            if (name.Length == 0 || name == "." || name == "..")
            {
                name = "fichier";
            }
            var stem = name.Split('.')[0];
            if (Reserved.Contains(stem))
            {
                name = "_" + name;
            }
            return name.Length > 200 ? name.Substring(0, 200) : name;
        }
    }
}

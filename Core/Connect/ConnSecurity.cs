using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Vigie.Core.Virt;

namespace Vigie.Core.Connect
{
    public enum RiskLevel { Info, Warn, Danger }

    public sealed class ConnFinding
    {
        public RiskLevel Level { get; set; }
        public string Title { get; set; }
        public string Advice { get; set; }
        public string Soft => Level == RiskLevel.Danger ? "B.BadSoft" : Level == RiskLevel.Warn ? "B.WarnSoft" : "B.PanelHi";
    }

    /// <summary>
    /// Ce qu'une session expose, montré dans l'éditeur et avant chaque ouverture. Ne lit que la session et le disque local :
    /// aucune connexion n'est tentée pour juger.
    /// </summary>
    public static class ConnSecurity
    {
        /// <summary>Le trafic de cette session est-il chiffré jusqu'à sa destination, ou au moins jusqu'au tunnel ?</summary>
        public static bool IsEncrypted(ConnEntry e)
        {
            if (Guid.TryParse(e.Opt(ConnKeys.Tunnel), out _))
            {
                return true;
            }
            switch (e.Kind)
            {
                case ConnKind.Ftp: return e.Opt("security", "explicit") != "none";
                case ConnKind.Browser: return !(Uri.TryCreate(e.Opt("url"), UriKind.Absolute, out var u) && u.Scheme == "http" && !IsLocal(u.Host));
                case ConnKind.S3: return !e.Flag("http");
                default: return ConnCatalog.Info(e.Kind).Encrypted;
            }
        }

        public static List<ConnFinding> Analyze(ConnEntry e, Func<Guid, ConnEntry> lookup)
        {
            var list = new List<ConnFinding>();
            var info = ConnCatalog.Info(e.Kind);
            var tunneled = Guid.TryParse(e.Opt(ConnKeys.Tunnel), out var tid) && lookup(tid) != null;

            void Add(RiskLevel l, string t, string a) => list.Add(new ConnFinding { Level = l, Title = t, Advice = a });

            switch (e.Kind)
            {
                case ConnKind.Telnet:
                    Add(RiskLevel.Danger, "Telnet transmet tout en clair, mot de passe compris.", "Toute machine du chemin peut lire et modifier la session. Préférez SSH, ou limitez Telnet à un réseau d'administration isolé.");
                    break;
                case ConnKind.Rlogin:
                    Add(RiskLevel.Danger, "Rlogin et rsh ne chiffrent rien et font confiance à l'adresse source.", "Protocoles abandonnés depuis les années 2000 : à réserver à un équipement ancien, sur un réseau isolé.");
                    break;
                case ConnKind.Ftp when e.Opt("security", "explicit") == "none":
                    Add(RiskLevel.Danger, "FTP sans TLS : identifiants et fichiers circulent en clair.", "Choisissez FTPS explicite, ou SFTP si le serveur a SSH.");
                    break;
                case ConnKind.Vnc when !tunneled:
                    Add(RiskLevel.Danger, "VNC ne chiffre pas l'écran ni le clavier, et son mot de passe est faible (8 signes, DES).", "Choisissez un tunnel SSH dans « Sécurité » : seul le poste distant verra le trafic VNC.");
                    break;
                case ConnKind.Xdmcp:
                    Add(RiskLevel.Danger, "XDMCP et X11 transmettent tout en clair, frappes comprises.", "Préférez une session SSH avec « Affichage X11 », chiffrée de bout en bout.");
                    break;
                case ConnKind.Rdp:
                    if (e.Opt("nla", "1") != "1")
                    {
                        Add(RiskLevel.Warn, "Authentification réseau (NLA) coupée.", "L'écran de connexion du serveur est exposé avant toute identification : réactivez NLA si le serveur l'accepte.");
                    }
                    if (e.Flag("drives"))
                    {
                        Add(RiskLevel.Warn, "Les disques de ce poste sont partagés avec la machine distante.", "Un logiciel malveillant de l'autre côté pourrait lire ou chiffrer vos fichiers.");
                    }
                    if (!tunneled)
                    {
                        Add(RiskLevel.Info, "RDP est chiffré par TLS.", "Vérifiez le certificat présenté par le Bureau à distance à la première connexion. Un tunnel SSH évite d'exposer le port 3389.");
                    }
                    break;
                case ConnKind.Browser:
                    if (Uri.TryCreate(e.Opt("url"), UriKind.Absolute, out var u) && u.Scheme == "http" && !tunneled && !IsLocal(u.Host))
                    {
                        Add(RiskLevel.Danger, "Adresse en http:// : la page et vos identifiants circulent en clair.", "Passez en https://, ou choisissez un tunnel SSH.");
                    }
                    break;
                case ConnKind.S3:
                    if (e.Flag("http"))
                    {
                        Add(RiskLevel.Danger, "S3 sans TLS : les fichiers circulent en clair.", "Réservez HTTP à un service local de test.");
                    }
                    if (e.Secret(ConnKeys.Token) == null && e.Secret(ConnKeys.SecretKey) != null)
                    {
                        Add(RiskLevel.Info, "Clé d'accès permanente.", "Donnez à cette clé les seuls droits nécessaires (une politique IAM limitée au seau) : elle est chiffrée dans le coffre, mais ouvre tout ce qu'elle autorise.");
                    }
                    break;
                case ConnKind.Mosh:
                    Add(RiskLevel.Info, "Mosh chiffre la session (AES-OCB) après une ouverture par SSH.", "Les ports UDP choisis doivent être ouverts côté serveur. L'empreinte SSH est retenue dans la distribution WSL, pas dans Vigie.");
                    break;
                case ConnKind.Serial:
                    break;
            }

            if (e.Kind == ConnKind.Ssh || e.Kind == ConnKind.Sftp)
            {
                Ssh(e, lookup, Add);
            }

            if (info.Fields.Any(f => f.Key == ConnKeys.Password) && e.Kind != ConnKind.Ssh && e.Kind != ConnKind.Sftp && e.Secret(ConnKeys.Password) != null && !info.Encrypted && !tunneled)
            {
                Add(RiskLevel.Danger, "Mot de passe mémorisé pour un protocole non chiffré.", "Il sera lisible sur le réseau à chaque connexion. Changez-le sur le serveur s'il a déjà servi ailleurs.");
            }

            if (tunneled && lookup(tid) is ConnEntry gw && gw.Kind != ConnKind.Ssh)
            {
                Add(RiskLevel.Warn, "Le tunnel choisi n'est pas une session SSH.", "Choisissez une session SSH comme tunnel.");
            }

            if (list.Count == 0)
            {
                Add(RiskLevel.Info, "Rien à signaler.", info.Encrypted || tunneled ? "Connexion chiffrée de bout en bout." : "Session locale.");
            }
            return list.OrderByDescending(f => f.Level).ToList();
        }

        private static void Ssh(ConnEntry e, Func<Guid, ConnEntry> lookup, Action<RiskLevel, string, string> add)
        {
            var auth = e.Opt(ConnKeys.Auth, "key");
            if (auth == "password" || auth == "interactive")
            {
                add(RiskLevel.Warn, "Connexion par mot de passe.", "Une clé ed25519 résiste au vol de mot de passe et aux essais en masse. Créez-en une, installez-la sur le serveur, puis interdisez les mots de passe (PasswordAuthentication no).");
            }
            if (e.Opt("modern", "1") != "1")
            {
                add(RiskLevel.Warn, "Algorithmes dépassés autorisés.", "Ne laissez cette option que pour un serveur impossible à mettre à jour.");
            }
            if (e.Flag("agentfwd"))
            {
                add(RiskLevel.Danger, "L'agent SSH est prêté au serveur.", "Un administrateur de cette machine pourrait se connecter ailleurs avec vos clés pendant la session. Préférez un rebond (ProxyJump).");
            }
            if (e.Flag("x11"))
            {
                add(RiskLevel.Warn, "Affichage X11 transmis.", "Le serveur peut ouvrir des fenêtres ici. Vigie le demande en mode non fiable, qui l'empêche de lire votre écran et votre clavier.");
            }
            try
            {
                foreach (var f in SshLaunch.Forwards(e.Opt("forwards")).Where(f => f.Key == "RemoteForward"))
                {
                    add(RiskLevel.Info, "Redirection distante : " + f.Value, "Un service de ce poste devient joignable depuis le serveur.");
                }
            }
            catch (ArgumentException ex)
            {
                add(RiskLevel.Warn, "Redirection mal écrite.", ex.Message);
            }

            if (auth == "key" && e.Vm == null)
            {
                var key = e.Secret(ConnKeys.KeyData);
                if (key == null && File.Exists(e.Opt(ConnKeys.KeyFile)))
                {
                    try
                    {
                        key = new FileInfo(e.Opt(ConnKeys.KeyFile)).Length < 32_000 ? File.ReadAllText(e.Opt(ConnKeys.KeyFile)) : null;
                    }
                    catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { }
                }
                if (key != null)
                {
                    var kind = KeyKind(key);
                    if (kind == "dsa")
                    {
                        add(RiskLevel.Danger, "Clé DSA.", "Refusée par OpenSSH récent et cassable : remplacez-la par une clé ed25519.");
                    }
                    else if (kind == "rsa" && key.Length < 2400)
                    {
                        add(RiskLevel.Warn, "Clé RSA courte.", "Moins de 3072 bits : remplacez-la par une clé ed25519.");
                    }
                    if (!Encrypted(key) && e.Secret(ConnKeys.KeyData) == null)
                    {
                        add(RiskLevel.Warn, "Fichier de clé sans phrase secrète.", "Quiconque copie ce fichier peut se connecter. Importez la clé dans le coffre de Vigie, ou protégez-la (ssh-keygen -p).");
                    }
                }
                else if (string.IsNullOrEmpty(e.Opt(ConnKeys.KeyFile)))
                {
                    add(RiskLevel.Warn, "Aucune clé désignée.", "Choisissez un fichier de clé, importez une clé, ou changez de méthode.");
                }
            }
            if (Guid.TryParse(e.Opt("jump"), out var j) && lookup(j) == null)
            {
                add(RiskLevel.Warn, "Le rebond choisi n'existe plus.", "Choisissez une autre session de rebond.");
            }
        }

        private static string KeyKind(string key)
        {
            if (key.Contains("BEGIN DSA"))
            {
                return "dsa";
            }
            if (key.Contains("BEGIN RSA"))
            {
                return "rsa";
            }
            if (!key.Contains("BEGIN OPENSSH PRIVATE KEY"))
            {
                return "autre";
            }
            // Le type d'une clé OpenSSH est écrit en clair dans son en-tête, avant la partie chiffrée.
            try
            {
                var body = string.Concat(key.Split('\n').Where(l => !l.StartsWith("-----", StringComparison.Ordinal)).Select(l => l.Trim()));
                var raw = Convert.FromBase64String(body);
                var text = System.Text.Encoding.ASCII.GetString(raw, 0, Math.Min(raw.Length, 200));
                return text.Contains("ssh-dss") ? "dsa" : text.Contains("ssh-rsa") ? (raw.Length < 1500 ? "rsa" : "rsa-long") : "autre";
            }
            catch (FormatException)
            {
                return "autre";
            }
        }

        private static bool Encrypted(string key)
        {
            if (key.Contains("ENCRYPTED"))
            {
                return true;
            }
            if (!key.Contains("BEGIN OPENSSH PRIVATE KEY"))
            {
                return false;
            }
            try
            {
                var body = string.Concat(key.Split('\n').Where(l => !l.StartsWith("-----", StringComparison.Ordinal)).Select(l => l.Trim()));
                var raw = Convert.FromBase64String(body);
                return !System.Text.Encoding.ASCII.GetString(raw, 0, Math.Min(raw.Length, 80)).Contains("none");
            }
            catch (FormatException)
            {
                return false;
            }
        }

        private static bool IsLocal(string host) => host == "localhost" || host == "127.0.0.1" || host == "[::1]";
    }

    /// <summary>Sessions créées d'après ce que Vigie sait déjà du poste : VM Hyper-V et distributions WSL.</summary>
    public static class ConnImport
    {
        public const string FolderName = "Machines de ce poste";

        /// <summary>
        /// Ajoute une session par VM et par distribution absentes du coffre. Une VM reste désignée par son GUID :
        /// son adresse, son compte et sa clé se relisent à chaque connexion. Retourne le nombre de sessions ajoutées.
        /// </summary>
        public static async Task<int> FromMachines(bool vms)
        {
            var data = ConnVault.Data ?? throw new InvalidOperationException("Coffre verrouillé.");
            var folder = data.Folders.FirstOrDefault(f => f.Name == FolderName && f.Parent == null);
            if (folder == null)
            {
                folder = new ConnFolder { Name = FolderName, Icon = "" };
                data.Folders.Add(folder);
            }
            var added = 0;
            if (vms && await HyperV.Ready() == HvState.Ready)
            {
                foreach (var v in await HyperV.List())
                {
                    if (data.Entries.Any(x => x.Vm == v.Id))
                    {
                        continue;
                    }
                    var e = new ConnEntry { Name = v.Name, Kind = ConnKind.Ssh, Folder = folder.Id, Vm = v.Id, Icon = "" };
                    var user = VmNet.SshUser(v.Id);
                    if (!string.IsNullOrEmpty(user))
                    {
                        e.Opts[ConnKeys.User] = user;
                    }
                    // Une VM préparée par Vigie a sa clé : sinon ssh demande le mot de passe dans le terminal.
                    e.Opts[ConnKeys.Auth] = VmKeys.Find(v.Id) != null ? "key" : "password";
                    e.Opts["files"] = "1";
                    e.Notes = "Adresse, compte et clé relus sur Hyper-V à chaque connexion.";
                    data.Entries.Add(e);
                    added++;
                }
            }
            if (Wsl.Available)
            {
                foreach (var d in await Wsl.List())
                {
                    if (!Wsl.IsValidName(d.Name) || d.Managed)
                    {
                        continue;
                    }
                    if (data.Entries.Any(x => x.Kind == ConnKind.Shell && x.Opt("shell") == "wsl" && x.Opt("distro") == d.Name))
                    {
                        continue;
                    }
                    var e = new ConnEntry { Name = d.Name, Kind = ConnKind.Shell, Folder = folder.Id, Icon = "" };
                    e.Opts["shell"] = "wsl";
                    e.Opts["distro"] = d.Name;
                    data.Entries.Add(e);
                    added++;
                }
            }
            return added;
        }
    }
}

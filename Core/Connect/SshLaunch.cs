using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Vigie.Core.Virt;

namespace Vigie.Core.Connect
{
    public enum SshMode { Terminal, Files, Tunnel }

    /// <summary>
    /// Une connexion ssh.exe prête à partir : arguments, environnement du relais askpass, et fichiers à effacer à la fin
    /// (configuration et clé importée). À libérer quand la session se ferme.
    /// </summary>
    public sealed class SshPlan : IDisposable
    {
        public string Args;
        public Dictionary<string, string> Env;
        public AskContext Ask;
        public string Target;
        internal readonly List<string> Files = new List<string>();

        public void Dispose()
        {
            AskPass.Revoke(Ask);
            Ask?.Forget();
            foreach (var f in Files)
            {
                SshLaunch.Shred(f);
            }
            Files.Clear();
        }
    }

    /// <summary>
    /// Construit les connexions ssh.exe d'après le coffre. Tous les réglages passent par un fichier de configuration écrit pour
    /// la connexion (-F) : les rebonds en héritent, ce que ne font pas les options de la ligne de commande, et la configuration
    /// du profil n'entre pas en jeu. Mode Fantôme : pas de fichier, options en ligne de commande, ni rebond ni clé importée.
    /// </summary>
    public static class SshLaunch
    {
        public static string Exe => Sh.System32(@"OpenSSH\ssh.exe");
        public static bool Available => File.Exists(Exe);

        private static string Folder => Path.Combine(Settings.DataDir, "connexions", "ssh");

        /// <summary>Empreintes acceptées dans Vigie. Celles du profil (~/.ssh/known_hosts) sont lues, jamais écrites.</summary>
        public static string KnownHosts => Path.Combine(Settings.DataDir, "connexions", "known_hosts");

        // Ordre de préférence, filtré par ce que ce ssh.exe connaît (ssh -Q) : un nom inconnu ferait échouer ssh avant toute connexion,
        // et la version livrée avec Windows n'a pas les échanges post-quantiques (sntrup761, mlkem768).
        private static readonly string[] Kex = { "mlkem768x25519-sha256", "sntrup761x25519-sha512", "sntrup761x25519-sha512@openssh.com", "curve25519-sha256", "curve25519-sha256@libssh.org", "ecdh-sha2-nistp521", "ecdh-sha2-nistp384", "ecdh-sha2-nistp256", "diffie-hellman-group18-sha512", "diffie-hellman-group16-sha512" };
        private static readonly string[] Ciphers = { "aes256-gcm@openssh.com", "aes128-gcm@openssh.com", "chacha20-poly1305@openssh.com", "aes256-ctr", "aes192-ctr", "aes128-ctr" };
        private static readonly string[] Macs = { "hmac-sha2-512-etm@openssh.com", "hmac-sha2-256-etm@openssh.com", "umac-128-etm@openssh.com", "hmac-sha2-512", "hmac-sha2-256" };
        private static readonly string[] HostKeys = { "ssh-ed25519", "ecdsa-sha2-nistp521", "ecdsa-sha2-nistp384", "ecdsa-sha2-nistp256", "rsa-sha2-512", "rsa-sha2-256" };
        private static readonly string[] UserKeys = { "ssh-ed25519", "sk-ssh-ed25519@openssh.com", "ecdsa-sha2-nistp521", "ecdsa-sha2-nistp384", "ecdsa-sha2-nistp256", "sk-ecdsa-sha2-nistp256@openssh.com", "rsa-sha2-512", "rsa-sha2-256" };
        private static readonly Dictionary<string, Task<HashSet<string>>> Known = new Dictionary<string, Task<HashSet<string>>>();

        private static Task<HashSet<string>> Supported(string query)
        {
            lock (Known)
            {
                if (!Known.TryGetValue(query, out var t) || (t.IsCompleted && t.Result.Count == 0))
                {
                    Known[query] = t = Task.Run(async () =>
                    {
                        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(8));
                        var r = await Sh.Run(Exe, "-Q " + query, null, cts.Token, Encoding.ASCII).ConfigureAwait(false);
                        return new HashSet<string>(r.Out.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0), StringComparer.Ordinal);
                    });
                }
                return t;
            }
        }

        /// <summary>Liste moderne ramenée à ce que ce client sait faire. Null si ssh n'a rien répondu : on garde alors ses choix par défaut.</summary>
        private static async Task<string> Modern(string query, string[] wanted)
        {
            var known = await Supported(query);
            var kept = wanted.Where(known.Contains).ToList();
            return kept.Count == 0 ? null : string.Join(",", kept);
        }

        private static readonly Regex LocalRx = new Regex(@"^L\s+(\d{1,5}):(\[[0-9A-Fa-f:]+\]|[^:\s\[\]]+):(\d{1,5})\z", RegexOptions.Compiled);
        private static readonly Regex RemoteRx = new Regex(@"^R\s+(\d{1,5}):(\[[0-9A-Fa-f:]+\]|[^:\s\[\]]+):(\d{1,5})\z", RegexOptions.Compiled);
        private static readonly Regex DynamicRx = new Regex(@"^D\s+(\d{1,5})\z", RegexOptions.Compiled);

        /// <summary>Efface ce qu'une fermeture brutale de Vigie aurait laissé : configurations et clés déchiffrées.</summary>
        public static void CleanLeftovers()
        {
            try
            {
                if (!Directory.Exists(Folder))
                {
                    return;
                }
                foreach (var f in Directory.GetFiles(Folder))
                {
                    Shred(f);
                }
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { }
        }

        /// <summary>Écrase puis supprime : une clé privée effacée ne doit pas rester lisible dans les secteurs libérés.</summary>
        internal static void Shred(string file)
        {
            try
            {
                if (!File.Exists(file))
                {
                    return;
                }
                var len = new FileInfo(file).Length;
                using (var f = new FileStream(file, FileMode.Open, FileAccess.Write, FileShare.None))
                {
                    f.Write(new byte[len], 0, (int)Math.Min(len, int.MaxValue));
                    f.Flush(true);
                }
                File.Delete(file);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { }
        }

        // ---------- Préparation ----------

        private sealed class Block
        {
            public string Alias;
            public readonly List<KeyValuePair<string, string>> Opts = new List<KeyValuePair<string, string>>();
            public void Add(string k, string v) => Opts.Add(new KeyValuePair<string, string>(k, v));
        }

        /// <summary>
        /// Prépare la connexion. <paramref name="lookup"/> retrouve une session du coffre (rebond). Lève ArgumentException
        /// avec un message pour l'utilisateur si un réglage est refusé ou si la VM n'a pas d'adresse.
        /// </summary>
        public static async Task<SshPlan> Prepare(ConnEntry e, Func<Guid, ConnEntry> lookup, SshMode mode, string tunnelTo = null, int tunnelPort = 0, int localPort = 0)
        {
            if (!Available)
            {
                throw new ArgumentException("Client OpenSSH absent de Windows : Paramètres > Applications > Fonctionnalités facultatives > Client OpenSSH.");
            }
            var plan = new SshPlan { Ask = new AskContext { Title = e.Name, Entry = e } };
            try
            {
                var blocks = new List<Block>();
                var seen = new HashSet<Guid>();
                var alias = await Describe(e, lookup, plan, blocks, seen, mode, 0);
                var main = blocks.Last(b => b.Alias == alias);
                if (mode == SshMode.Tunnel)
                {
                    if (!ConnCheck.IsHost(tunnelTo) || !ConnCheck.IsPort(tunnelPort) || !ConnCheck.IsPort(localPort))
                    {
                        throw new ArgumentException("Destination du tunnel refusée.");
                    }
                    main.Add("LocalForward", "127.0.0.1:" + localPort + " " + Bracket(tunnelTo) + ":" + tunnelPort);
                    main.Add("ExitOnForwardFailure", "yes");
                    main.Add("SessionType", "none");
                }
                plan.Target = e.Name;
                plan.Env = AskPass.Environment(plan.Ask);
                plan.Env["TERM"] = Term(e);
                if (mode == SshMode.Terminal && e.Flag("x11") && System.Environment.GetEnvironmentVariable("DISPLAY") == null)
                {
                    plan.Env["DISPLAY"] = "localhost:0.0";
                }

                var tail = mode == SshMode.Files ? " -s " + alias + " sftp" : mode == SshMode.Tunnel ? " -N -T " + alias : " " + alias;
                if (Persistent)
                {
                    var config = WriteSealed(".conf", Encoding.UTF8.GetBytes(Render(blocks)));
                    plan.Files.Add(config);
                    plan.Args = "-F \"" + config + "\"" + tail;
                }
                else
                {
                    if (blocks.Count > 1)
                    {
                        throw new ArgumentException("Rebond indisponible en mode Fantôme : Vigie ne peut pas écrire sa configuration.");
                    }
                    plan.Args = "-F NUL" + string.Concat(main.Opts.Select(o => " -o \"" + o.Key + "=" + o.Value.Replace("\"", "\\\"") + "\"")) + tail.Replace(" " + alias, " " + main.Opts.First(o => o.Key == "HostName").Value);
                }
                return plan;
            }
            catch
            {
                plan.Dispose();
                throw;
            }
        }

        private static bool Persistent => Settings.Writable && !Settings.Current.Ghost;

        private static string Term(ConnEntry e)
        {
            var t = e.Opt("term", "xterm-256color");
            return Regex.IsMatch(t, @"^[a-z0-9\-]{1,32}\z") ? t : "xterm-256color";
        }

        private static async Task<string> Describe(ConnEntry e, Func<Guid, ConnEntry> lookup, SshPlan plan, List<Block> blocks, HashSet<Guid> seen, SshMode mode, int depth)
        {
            if (!seen.Add(e.Id) || depth > 3)
            {
                throw new ArgumentException("Chaîne de rebonds trop longue ou circulaire.");
            }
            if (e.Kind != ConnKind.Ssh && e.Kind != ConnKind.Sftp)
            {
                throw new ArgumentException("« " + e.Name + " » n'est pas une session SSH.");
            }
            var b = new Block { Alias = "vigie-" + depth + "-" + e.Id.ToString("N").Substring(0, 8) };

            string jumpAlias = null;
            if (Guid.TryParse(e.Opt("jump"), out var jumpId))
            {
                var jump = lookup(jumpId) ?? throw new ArgumentException("Le rebond de « " + e.Name + " » n'existe plus dans le coffre.");
                jumpAlias = await Describe(jump, lookup, plan, blocks, seen, SshMode.Tunnel, depth + 1);
                var jb = blocks.Last(x => x.Alias == jumpAlias);
                jb.Opts.RemoveAll(o => o.Key == "RemoteCommand" || o.Key == "RequestTTY" || o.Key.EndsWith("Forward", StringComparison.Ordinal));
            }

            string host, user = e.User, hostKeyAlias = null, keyFile = null;
            var known = KnownHostsFiles();
            if (e.Vm is Guid vm)
            {
                var snap = await VmNet.Read();
                var info = snap.Vms.FirstOrDefault(v => v.Id == vm) ?? throw new ArgumentException("La VM de « " + e.Name + " » n'existe plus sur ce poste.");
                if (!info.Running)
                {
                    throw new ArgumentException(info.Name + " n'est pas en marche : démarrez-la depuis Virtualisation.");
                }
                host = snap.Nics.FirstOrDefault(n => n.Vm == vm && n.Ip != null)?.Ip ?? throw new ArgumentException("Aucune adresse connue pour " + info.Name + " : vérifiez qu'elle est reliée à un réseau.");
                user = string.IsNullOrEmpty(user) ? VmNet.SshUser(vm) : user;
                keyFile = VmKeys.Find(vm);
                if (VmKeys.Options(vm)?.Contains("HostKeyAlias=") == true)
                {
                    hostKeyAlias = "vm-" + vm.ToString("N");
                }
                known = Quote(DockerProbe.KnownHosts()) + " " + known;
            }
            else
            {
                host = e.Host;
            }

            if (!ConnCheck.IsHost(host))
            {
                throw new ArgumentException("Hôte refusé pour « " + e.Name + " ».");
            }
            if (string.IsNullOrEmpty(user) || !ConnCheck.IsUser(user))
            {
                throw new ArgumentException("Compte manquant ou refusé pour « " + e.Name + " ».");
            }

            b.Add("HostName", host);
            b.Add("Port", e.Port.ToString());
            b.Add("User", user);
            if (hostKeyAlias != null)
            {
                b.Add("HostKeyAlias", hostKeyAlias);
            }
            b.Add("UserKnownHostsFile", known);
            b.Add("GlobalKnownHostsFile", "NUL");
            // ask : une machine inconnue montre son empreinte (relais askpass), une empreinte changée est refusée net.
            b.Add("StrictHostKeyChecking", "ask");
            b.Add("HashKnownHosts", "no");
            b.Add("UpdateHostKeys", "no");
            b.Add("CheckHostIP", "no");
            b.Add("ConnectTimeout", "15");
            b.Add("NumberOfPasswordPrompts", "2");
            if (jumpAlias != null)
            {
                b.Add("ProxyJump", jumpAlias);
            }

            if (e.Flag("modern") || !e.Opts.ContainsKey("modern"))
            {
                void Restrict(string option, string value)
                {
                    if (value != null)
                    {
                        b.Add(option, value);
                    }
                }
                Restrict("KexAlgorithms", await Modern("kex", Kex));
                Restrict("Ciphers", await Modern("cipher", Ciphers));
                Restrict("MACs", await Modern("mac", Macs));
                if (hostKeyAlias == null)
                {
                    Restrict("HostKeyAlgorithms", await Modern("key-sig", HostKeys));
                }
                Restrict("PubkeyAcceptedAlgorithms", await Modern("key-sig", UserKeys));
            }

            Auth(e, b, plan, host, hostKeyAlias, user, keyFile);

            var interactive = mode == SshMode.Terminal;
            b.Add("ForwardAgent", interactive && e.Flag("agentfwd") ? "yes" : "no");
            b.Add("ForwardX11", interactive && e.Flag("x11") ? "yes" : "no");
            if (interactive && e.Flag("x11"))
            {
                b.Add("ForwardX11Trusted", "no");
            }
            var alive = e.Int("keepalive", 30);
            if (alive > 0)
            {
                b.Add("ServerAliveInterval", alive.ToString());
                b.Add("ServerAliveCountMax", "3");
            }
            b.Add("Compression", e.Flag("compression") ? "yes" : "no");
            b.Add("RequestTTY", interactive ? "yes" : "no");
            if (interactive)
            {
                foreach (var f in Forwards(e.Opt("forwards")))
                {
                    b.Add(f.Key, f.Value);
                }
                var cmd = e.Opt("command").Trim();
                if (cmd.Length > 0)
                {
                    if (cmd.IndexOfAny(new[] { '\r', '\n', '\0' }) >= 0)
                    {
                        throw new ArgumentException("Commande d'ouverture sur une seule ligne.");
                    }
                    b.Add("RemoteCommand", cmd.Replace("%", "%%"));
                }
            }
            else
            {
                b.Add("ClearAllForwardings", "yes");
            }

            blocks.Add(b);
            return b.Alias;
        }

        private static void Auth(ConnEntry e, Block b, SshPlan plan, string host, string hostKeyAlias, string user, string vmKey)
        {
            var auth = e.Opt(ConnKeys.Auth, "key");
            var password = e.Secret(ConnKeys.Password);
            if (password != null)
            {
                plan.Ask.Passwords[user + "@" + host] = password;
                if (hostKeyAlias != null)
                {
                    plan.Ask.Passwords[user + "@" + hostKeyAlias] = password;
                }
            }

            switch (auth)
            {
                case "password":
                    b.Add("PreferredAuthentications", "password,keyboard-interactive");
                    b.Add("PubkeyAuthentication", "no");
                    break;
                case "interactive":
                    b.Add("PreferredAuthentications", "keyboard-interactive,password");
                    b.Add("PubkeyAuthentication", "no");
                    break;
                case "agent":
                    b.Add("PreferredAuthentications", "publickey");
                    break;
                default:
                    var key = vmKey ?? KeyFor(e, plan);
                    if (key == null && vmKey == null)
                    {
                        throw new ArgumentException("« " + e.Name + " » : choisissez un fichier de clé ou importez une clé.");
                    }
                    var path = key.Replace('\\', '/');
                    b.Add("IdentitiesOnly", "yes");
                    b.Add("IdentityFile", Quote(path));
                    b.Add("IdentityAgent", "none");
                    b.Add("PreferredAuthentications", "publickey,keyboard-interactive,password");
                    plan.Ask.KeyIds[path] = plan.Ask.KeyIds[key] = e.Id.ToString("N");
                    var phrase = e.Secret(ConnKeys.Passphrase);
                    if (phrase != null)
                    {
                        plan.Ask.Passphrases[path] = phrase;
                        plan.Ask.Passphrases[key] = phrase;
                    }
                    break;
            }
        }

        /// <summary>Clé importée : écrite dans un fichier réservé au compte le temps de la session, puis écrasée et supprimée.</summary>
        private static string KeyFor(ConnEntry e, SshPlan plan)
        {
            var data = e.Secret(ConnKeys.KeyData);
            if (data != null)
            {
                if (!Persistent)
                {
                    throw new ArgumentException("Clé importée inutilisable en mode Fantôme : désignez un fichier de clé.");
                }
                if (!data.Contains("PRIVATE KEY"))
                {
                    throw new ArgumentException("La clé importée n'est pas une clé privée OpenSSH ou PEM.");
                }
                var text = data.Replace("\r\n", "\n").Trim() + "\n";
                var file = WriteSealed(".key", Encoding.ASCII.GetBytes(text));
                plan.Files.Add(file);
                return file;
            }
            var path = e.Opt(ConnKeys.KeyFile).Trim();
            if (path.Length == 0)
            {
                return null;
            }
            if (!Path.IsPathRooted(path) || path.IndexOf('"') >= 0 || !File.Exists(path))
            {
                throw new ArgumentException("Fichier de clé introuvable : " + path);
            }
            return path;
        }

        private static string KnownHostsFiles()
        {
            var files = new List<string>();
            if (Persistent)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(KnownHosts));
                files.Add(KnownHosts.Replace('\\', '/'));
            }
            else
            {
                files.Add("NUL");
            }
            var profile = Path.Combine(System.Environment.GetFolderPath(System.Environment.SpecialFolder.UserProfile), ".ssh", "known_hosts");
            if (File.Exists(profile))
            {
                files.Add(profile.Replace('\\', '/'));
            }
            return string.Join(" ", files.Select(Quote));
        }

        // ssh développe %h, %u… dans ces chemins : un % littéral s'écrit %%.
        private static string Quote(string path) => path == "NUL" ? path : "\"" + path.Replace("%", "%%") + "\"";

        private static string Bracket(string host) => host.Contains(":") ? "[" + host + "]" : host;

        /// <summary>Redirections, toujours sur 127.0.0.1 côté poste : un port ouvert ici ne doit pas servir au reste du réseau.</summary>
        internal static List<KeyValuePair<string, string>> Forwards(string text)
        {
            var list = new List<KeyValuePair<string, string>>();
            foreach (var raw in (text ?? "").Split('\n'))
            {
                var line = raw.Trim();
                if (line.Length == 0 || line.StartsWith("#", StringComparison.Ordinal))
                {
                    continue;
                }
                Match m;
                if ((m = LocalRx.Match(line)).Success && Ports(m.Groups[1].Value, m.Groups[3].Value) && ConnCheck.IsHost(m.Groups[2].Value.Trim('[', ']')))
                {
                    list.Add(new KeyValuePair<string, string>("LocalForward", "127.0.0.1:" + m.Groups[1].Value + " " + m.Groups[2].Value + ":" + m.Groups[3].Value));
                }
                else if ((m = RemoteRx.Match(line)).Success && Ports(m.Groups[1].Value, m.Groups[3].Value) && ConnCheck.IsHost(m.Groups[2].Value.Trim('[', ']')))
                {
                    list.Add(new KeyValuePair<string, string>("RemoteForward", m.Groups[1].Value + " " + m.Groups[2].Value + ":" + m.Groups[3].Value));
                }
                else if ((m = DynamicRx.Match(line)).Success && Ports(m.Groups[1].Value, "1"))
                {
                    list.Add(new KeyValuePair<string, string>("DynamicForward", "127.0.0.1:" + m.Groups[1].Value));
                }
                else
                {
                    throw new ArgumentException("Redirection refusée : « " + line + " ». Formes : L 8080:hôte:80, R 9000:hôte:9000, D 1080.");
                }
            }
            return list;
        }

        private static bool Ports(params string[] values) => values.All(v => int.TryParse(v, out var p) && ConnCheck.IsPort(p));

        private static string Render(List<Block> blocks)
        {
            var sb = new StringBuilder("# Écrit par Vigie pour une seule connexion, effacé à sa fermeture.\n");
            foreach (var b in blocks)
            {
                sb.Append("Host ").Append(b.Alias).Append('\n');
                foreach (var o in b.Opts)
                {
                    sb.Append("  ").Append(o.Key).Append(' ').Append(o.Value).Append('\n');
                }
            }
            return sb.ToString();
        }

        private static string WriteSealed(string extension, byte[] content)
        {
            Directory.CreateDirectory(Folder);
            Directory.SetAccessControl(Folder, VmKeys.SealedFolder());
            var file = Path.Combine(Folder, Guid.NewGuid().ToString("N") + extension);
            try
            {
                // Droit posé à la création : jamais lisible par un autre compte, même un instant. OpenSSH refuse sinon la clé.
                using var fs = new FileStream(file, FileMode.CreateNew, FileSystemRights.Write, FileShare.None, 4096, FileOptions.WriteThrough, VmKeys.SealedFile());
                fs.Write(content, 0, content.Length);
            }
            finally
            {
                Array.Clear(content, 0, content.Length);
            }
            return file;
        }

        // ---------- Processus ----------

        /// <summary>Processus ssh caché (fichiers, tunnel) : sorties redirigées, tué avec Vigie.</summary>
        public static Process StartHidden(SshPlan plan, bool redirectInput)
        {
            var psi = HiddenInfo(plan, redirectInput);
            var p = Process.Start(psi);
            Job.Adopt(p);
            return p;
        }

        internal static void Adopt(Process p) => Job.Adopt(p);

        public static ProcessStartInfo HiddenInfo(SshPlan plan, bool redirectInput)
        {
            var psi = new ProcessStartInfo(Exe, plan.Args)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = System.Environment.SystemDirectory,
                RedirectStandardInput = redirectInput,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            foreach (var kv in plan.Env)
            {
                psi.EnvironmentVariables[kv.Key] = kv.Value;
            }
            return psi;
        }

        /// <summary>Port local libre sur 127.0.0.1, pour un tunnel.</summary>
        public static int FreePort()
        {
            var l = new TcpListener(IPAddress.Loopback, 0);
            l.Start();
            var port = ((IPEndPoint)l.LocalEndpoint).Port;
            l.Stop();
            return port;
        }

        /// <summary>Attend que le tunnel écoute, ou que ssh abandonne. Retourne null si prêt, sinon l'erreur de ssh.</summary>
        public static async Task<string> WaitTunnel(Process p, int port, Func<string> stderr, CancellationToken ct)
        {
            // L'utilisateur peut avoir une empreinte à confirmer ou un mot de passe à taper : jusqu'à deux minutes.
            var until = DateTime.UtcNow.AddMinutes(2);
            while (DateTime.UtcNow < until && !ct.IsCancellationRequested)
            {
                if (p.HasExited)
                {
                    return Explain(stderr()) ?? "ssh s'est arrêté sans ouvrir le tunnel.";
                }
                try
                {
                    using var c = new TcpClient();
                    var connect = c.ConnectAsync(IPAddress.Loopback, port);
                    if (await Task.WhenAny(connect, Task.Delay(400, ct)) == connect && c.Connected)
                    {
                        return null;
                    }
                }
                catch (SocketException) { }
                catch (TaskCanceledException)
                {
                    break;
                }
                await Task.Delay(300).ConfigureAwait(false);
            }
            return "Le tunnel ne s'est pas ouvert.";
        }

        /// <summary>Traduit les erreurs de ssh qui comptent pour la sécurité. Null si rien de reconnu.</summary>
        public static string Explain(string sshOutput)
        {
            var t = sshOutput ?? "";
            if (t.Contains("REMOTE HOST IDENTIFICATION HAS CHANGED") || t.Contains("Host key verification failed"))
            {
                return t.Contains("HAS CHANGED")
                    ? "ALERTE : l'empreinte de ce serveur a changé. Il a pu être réinstallé, ou quelqu'un intercepte la connexion. Vigie a refusé de continuer."
                    : "Empreinte du serveur non confirmée : connexion refusée.";
            }
            if (t.Contains("no matching") && (t.Contains("key exchange") || t.Contains("cipher") || t.Contains("MAC") || t.Contains("host key type")))
            {
                return "Le serveur ne propose que des algorithmes dépassés. Mettez-le à jour, ou décochez « Algorithmes modernes seulement » en connaissance de cause.";
            }
            if (t.Contains("Permission denied"))
            {
                return "Authentification refusée par le serveur.";
            }
            if (t.Contains("Connection refused"))
            {
                return "Connexion refusée : aucun service SSH sur ce port.";
            }
            if (t.Contains("timed out"))
            {
                return "Le serveur ne répond pas.";
            }
            if (t.Contains("Could not resolve hostname"))
            {
                return "Nom d'hôte inconnu.";
            }
            if (t.Contains("UNPROTECTED PRIVATE KEY FILE") || t.Contains("bad permissions"))
            {
                return "Fichier de clé lisible par d'autres comptes : ssh le refuse. Restreignez ses droits.";
            }
            return null;
        }

        // ---------- Terminaux locaux ----------

        /// <summary>Shell local : exécutable par chemin absolu, jamais par le PATH.</summary>
        public static (string Exe, string Args, string Cwd) Shell(ConnEntry e)
        {
            var cwd = e.Opt(ConnKeys.Path).Trim();
            if (cwd.Length > 0 && !Directory.Exists(cwd))
            {
                throw new ArgumentException("Dossier de départ introuvable : " + cwd);
            }
            if (cwd.Length == 0)
            {
                cwd = System.Environment.GetFolderPath(System.Environment.SpecialFolder.UserProfile);
            }
            switch (e.Opt("shell", "powershell"))
            {
                case "cmd": return (Sh.System32("cmd.exe"), "", cwd);
                case "pwsh":
                    var pwsh = Path.Combine(System.Environment.GetFolderPath(System.Environment.SpecialFolder.ProgramFiles), @"PowerShell\7\pwsh.exe");
                    if (!File.Exists(pwsh))
                    {
                        throw new ArgumentException("PowerShell 7 n'est pas installé dans Program Files.");
                    }
                    return (pwsh, "-NoLogo", cwd);
                case "wsl":
                    if (!Wsl.Available)
                    {
                        throw new ArgumentException("WSL n'est pas installé.");
                    }
                    var d = e.Opt("distro").Trim();
                    return (Wsl.Exe, (d.Length > 0 ? "-d " + Wsl.CheckName(d) + " " : "") + "--cd ~", null);
                default: return (Sh.System32(@"WindowsPowerShell\v1.0\powershell.exe"), "-NoLogo", cwd);
            }
        }

        private static readonly Regex UdpRx = new Regex(@"^\d{1,5}(:\d{1,5})?\z", RegexOptions.Compiled);
        private static readonly Regex LinuxPathRx = new Regex(@"^[A-Za-z0-9_./~\-]{1,200}\z", RegexOptions.Compiled);

        /// <summary>Mosh par le client d'une distribution WSL. Chaque valeur est contrôlée : elle traverse wsl.exe puis le shell de mosh.</summary>
        public static (string Exe, string Args) Mosh(ConnEntry e)
        {
            if (!Wsl.Available)
            {
                throw new ArgumentException("Mosh passe par WSL, absent de ce poste.");
            }
            if (!ConnCheck.IsHost(e.Host) || !ConnCheck.IsUser(e.User))
            {
                throw new ArgumentException("Hôte ou compte refusé.");
            }
            var udp = e.Opt("udp", "60000:61000");
            if (!UdpRx.IsMatch(udp))
            {
                throw new ArgumentException("Ports UDP : un port ou une plage début:fin.");
            }
            var key = e.Opt(ConnKeys.KeyFile).Trim();
            if (key.Length > 0 && !LinuxPathRx.IsMatch(key))
            {
                throw new ArgumentException("Chemin de clé Linux refusé.");
            }
            var ssh = "ssh -p " + e.Port + (key.Length > 0 ? " -i " + key : "");
            var d = e.Opt("distro").Trim();
            return (Wsl.Exe, (d.Length > 0 ? "-d " + Wsl.CheckName(d) + " " : "") + "--exec mosh \"--ssh=" + ssh + "\" --port=" + udp + " -- " + e.User + "@" + e.Host);
        }

        // ---------- Job : les ssh cachés meurent avec Vigie ----------

        private static class Job
        {
            private static readonly Lazy<IntPtr> Handle = new Lazy<IntPtr>(Create);

            public static void Adopt(Process p)
            {
                try
                {
                    if (Handle.Value != IntPtr.Zero)
                    {
                        AssignProcessToJobObject(Handle.Value, p.Handle);
                    }
                }
                catch (Exception ex) when (ex is InvalidOperationException || ex is Win32Exception) { }
            }

            private static IntPtr Create()
            {
                var job = CreateJobObject(IntPtr.Zero, null);
                if (job == IntPtr.Zero)
                {
                    return IntPtr.Zero;
                }
                var info = new ExtendedLimit { Basic = new BasicLimit { LimitFlags = 0x2000 } }; // tuer à la fermeture
                var size = Marshal.SizeOf<ExtendedLimit>();
                var ptr = Marshal.AllocHGlobal(size);
                try
                {
                    Marshal.StructureToPtr(info, ptr, false);
                    SetInformationJobObject(job, 9, ptr, (uint)size);
                }
                finally
                {
                    Marshal.FreeHGlobal(ptr);
                }
                return job;
            }

            [StructLayout(LayoutKind.Sequential)]
            private struct BasicLimit
            {
                public long PerProcessUserTimeLimit, PerJobUserTimeLimit;
                public uint LimitFlags;
                public UIntPtr MinimumWorkingSetSize, MaximumWorkingSetSize;
                public uint ActiveProcessLimit;
                public UIntPtr Affinity;
                public uint PriorityClass, SchedulingClass;
            }

            [StructLayout(LayoutKind.Sequential)]
            private struct IoCounters
            {
                public ulong R, W, O, RB, WB, OB;
            }

            [StructLayout(LayoutKind.Sequential)]
            private struct ExtendedLimit
            {
                public BasicLimit Basic;
                public IoCounters Io;
                public UIntPtr ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemoryUsed, PeakJobMemoryUsed;
            }

            [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
            private static extern IntPtr CreateJobObject(IntPtr attributes, string name);

            [DllImport("kernel32.dll", SetLastError = true)]
            private static extern bool SetInformationJobObject(IntPtr job, int infoClass, IntPtr info, uint length);

            [DllImport("kernel32.dll", SetLastError = true)]
            private static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);
        }
    }
}

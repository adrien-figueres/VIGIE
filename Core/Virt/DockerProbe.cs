using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Vigie.Core.Virt
{
    public sealed class DockerNet
    {
        public string Name, Driver;
        public List<Cidr> Subnets = new List<Cidr>();
    }

    public sealed class DockerBox
    {
        public string Name, Image, Ports;
    }

    public sealed class DockerState
    {
        public bool Present, Read;
        public string Version, Os, Problem;
        public bool Swarm;
        public List<DockerNet> Nets = new List<DockerNet>();
        public List<DockerBox> Boxes = new List<DockerBox>();

        /// <summary>Nom de l'interface de l'invité par adresse MAC, pour désigner la carte d'un conteneur macvlan.</summary>
        public Dictionary<string, string> Links = new Dictionary<string, string>();

        public bool IsDesktop => Os != null && Os.IndexOf("Docker Desktop", StringComparison.OrdinalIgnoreCase) >= 0;

        public string Summary => !Present ? Problem ?? "Pas de Docker"
            : !Read ? Problem ?? "Docker présent, non lu"
            : "Docker " + Version + " · " + Boxes.Count + (Boxes.Count > 1 ? " conteneurs" : " conteneur");
    }

    /// <summary>
    /// Lecture de Docker sur l'hôte et dans les VM. Tout ce qui revient d'un invité vient d'une machine qui peut être hostile :
    /// ces textes sont affichés, jamais recopiés dans un script. Les plages passent par <see cref="Cidr"/>, les interfaces par une liste blanche.
    /// </summary>
    public static class DockerProbe
    {
        private const string InfoFormat = "{{.ServerVersion}}|{{.OperatingSystem}}|{{.Swarm.LocalNodeState}}";
        private const string NetFormat = "{{.Name}}|{{.Driver}}|{{range .IPAM.Config}}{{.Subnet}} {{end}}";
        private const string BoxFormat = "{{.Names}}|{{.Image}}|{{.Ports}}";
        private const string Separator = "@@vigie@@";
        private const int MaxItems = 200, MaxLine = 512;

        private static readonly Regex UserRx = new Regex(@"^[a-z_][a-z0-9_.\-]{0,31}\z", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex IfaceRx = new Regex(@"^[A-Za-z0-9][A-Za-z0-9_.\-]{0,14}\z", RegexOptions.Compiled);
        private static readonly Regex LinkRx = new Regex(@"^\d+:\s+([^:@\s]+)[:@].*link/ether\s+([0-9a-f:]{17})", RegexOptions.Compiled | RegexOptions.IgnoreCase);

        public static bool IsValidUser(string s) => s != null && UserRx.IsMatch(s);
        public static bool IsValidIface(string s) => s != null && IfaceRx.IsMatch(s);

        internal static string SshExe => Sh.System32(@"OpenSSH\ssh.exe");
        public static bool SshAvailable => File.Exists(SshExe);

        /// <summary>
        /// Jamais par le PATH, voir <see cref="Sh.Locate"/>. Le dossier du profil est écrivable sans droits :
        /// un Vigie élevé ne l'exécute pas, sinon n'importe quel programme du compte y gagnerait l'élévation.
        /// </summary>
        internal static string HostExe()
        {
            var system = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), @"Docker\Docker\resources\bin\docker.exe");
            if (File.Exists(system))
            {
                return system;
            }
            if (Elevation.IsAdmin)
            {
                return null;
            }
            var user = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Programs\DockerDesktop\resources\bin\docker.exe");
            return File.Exists(user) ? user : null;
        }

        private static async Task<ShResult> Timed(string exe, string args, int seconds)
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(seconds));
            return await Sh.Run(exe, args, null, cts.Token, new UTF8Encoding(false)).ConfigureAwait(false);
        }

        public static async Task<DockerState> Host()
        {
            var exe = HostExe();
            if (exe == null)
            {
                return new DockerState();
            }
            var state = new DockerState { Present = true };
            var info = await Timed(exe, "info --format \"" + InfoFormat + "\"", 8).ConfigureAwait(false);
            if (!info.Ok || !ParseInfo(state, info.Out))
            {
                state.Problem = "Docker installé, moteur arrêté";
                return state;
            }

            var ids = await Timed(exe, "network ls -q", 8).ConfigureAwait(false);
            // Identifiants hexadécimaux seulement : ils repartent en arguments vers docker.
            var list = string.Join(" ", ids.Out.Split('\n').Select(l => l.Trim()).Where(l => Regex.IsMatch(l, @"^[0-9a-f]{6,64}\z")).Take(MaxItems));
            if (list.Length > 0)
            {
                var nets = await Timed(exe, "network inspect --format \"" + NetFormat + "\" " + list, 8).ConfigureAwait(false);
                ParseNets(state, nets.Out);
            }
            var boxes = await Timed(exe, "ps --format \"" + BoxFormat + "\"", 8).ConfigureAwait(false);
            ParseBoxes(state, boxes.Out);
            state.Read = true;
            return state;
        }

        // Les adresses DHCP se réemploient : les empreintes des VM restent à part, loin du known_hosts de l'utilisateur, qu'une VM recréée rendrait faux.
        internal static string KnownHosts()
        {
            if (!Settings.Writable)
            {
                return "NUL";
            }
            Directory.CreateDirectory(Settings.DataDir);
            return Path.Combine(Settings.DataDir, "vm_known_hosts").Replace('\\', '/');
        }

        /// <summary>Recopie l'empreinte d'une VM de son ancienne adresse vers la nouvelle, après un changement confirmé avec cette même empreinte.</summary>
        internal static void AliasHost(string from, string to)
        {
            if (!IPAddress.TryParse(from, out _) || !IPAddress.TryParse(to, out _) || !Settings.Writable)
            {
                return;
            }
            try
            {
                var file = KnownHosts().Replace('/', '\\');
                if (!File.Exists(file))
                {
                    return;
                }
                var lines = File.ReadAllLines(file).ToList();
                var known = lines.Where(l => l.StartsWith(from + " ", StringComparison.Ordinal)).Select(l => to + l.Substring(from.Length)).ToList();
                lines.RemoveAll(l => l.StartsWith(to + " ", StringComparison.Ordinal));
                lines.AddRange(known);
                File.WriteAllLines(file, lines);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { }
        }

        // Arguments ssh, sans shell Windows : BatchMode interdit toute demande de mot de passe, aucun agent ni tunnel n'est prêté à l'invité.
        // Known : une machine inconnue est refusée, pour que son empreinte ne soit pas retenue avant d'avoir été montrée. Sans fichier d'empreintes (mode Fantôme), rien ne peut être connu.
        private enum HostCheck { AcceptNew, Known, Ask }
        private static HostCheck Pinned => Settings.Writable ? HostCheck.Known : HostCheck.AcceptNew;

        private static string SshArgs(string ip, string user, string remote, bool tty = false, string auth = null, HostCheck check = HostCheck.AcceptNew) =>
            (tty ? "-tt" : "-T") + " -x -a " + (check == HostCheck.Ask ? "" : "-o BatchMode=yes ") + "-o StrictHostKeyChecking=" + (check == HostCheck.Ask ? "ask" : check == HostCheck.Known ? "yes" : "accept-new")
            + " -o ConnectTimeout=4 -o ClearAllForwardings=yes -o \"UserKnownHostsFile=\\\"" + KnownHosts() + "\\\"\""
            + (auth == null ? "" : " " + auth)
            + " -l " + user + " -- " + ip + " \"" + remote + "\"";

        private static string Remote =>
            "command -v docker >/dev/null 2>&1 || { echo NO_DOCKER; exit 0; }; " +
            "docker info --format '" + InfoFormat + "'; echo " + Separator + "; " +
            "docker network inspect --format '" + NetFormat + "' $(docker network ls -q); echo " + Separator + "; " +
            "docker ps --format '" + BoxFormat + "'; echo " + Separator + "; " +
            "ip -o link";

        public static async Task<DockerState> Guest(string ip, string user, string auth = null)
        {
            if (!IPAddress.TryParse(ip, out _) || !IsValidUser(user))
            {
                return new DockerState { Problem = "Adresse ou compte refusé" };
            }
            if (!SshAvailable)
            {
                return new DockerState { Problem = "Client OpenSSH absent de Windows" };
            }

            // Empreinte exigée, comme pour tout le reste : une lecture de fond ne doit pas retenir en silence la clé d'une machine qui aurait pris l'adresse.
            if (IPAddress.IsLoopback(IPAddress.Parse(ip)))
            {
                return new DockerState { Problem = "Adresse refusée" };
            }
            var r = await Timed(SshExe, SshArgs(ip, user, Remote, false, auth, Pinned), 12).ConfigureAwait(false);
            if (r.Code == 255 || r.Canceled)
            {
                return new DockerState { Problem = "SSH refusé pour " + user + " : empreinte inconnue (autorisez Vigie depuis Paquets), clé non autorisée, ou protégée par une phrase secrète sans ssh-agent" };
            }
            return ParseGuest(r.Out, r.Err);
        }

        /// <summary>Commande fixe construite par <see cref="NetPlanner"/> à partir de valeurs contrôlées.</summary>
        public static Task<ShResult> Exec(string ip, string user, string command, string auth = null)
        {
            return Timed(SshExe, Checked(ip, user, command, false, auth, Pinned), 20);
        }

        /// <summary>Commande courte, empreinte exigée : une machine inconnue ou changée est refusée.</summary>
        public static async Task<ShResult> RunPinned(string ip, string user, string command, string auth, int seconds)
        {
            if (!SshAvailable)
            {
                throw new ArgumentException("Client OpenSSH absent de Windows.");
            }
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(seconds));
            return await Sh.Run(SshExe, Checked(ip, user, command, false, auth, Pinned), null, cts.Token, new UTF8Encoding(false)).ConfigureAwait(false);
        }

        /// <summary>Sans limite de durée, avec sortie en flux : une installation dure ce qu'elle dure, l'arrêt passe par <paramref name="ct"/>.</summary>
        public static Task<ShResult> Stream(string ip, string user, string command, string auth, Action<string> onLine, CancellationToken ct)
        {
            if (!SshAvailable)
            {
                throw new ArgumentException("Client OpenSSH absent de Windows.");
            }
            return Sh.Run(SshExe, Checked(ip, user, command, false, auth, Pinned), onLine, ct, new UTF8Encoding(false));
        }

        /// <summary>Arguments d'une commande sans terminal, empreinte exigée, pour un appel dont Vigie gère lui-même les flux.</summary>
        public static string PinnedArgs(string ip, string user, string command, string auth) => Checked(ip, user, command, false, auth, Pinned);

        /// <summary>Arguments d'une session avec terminal, pour que sudo puisse demander le mot de passe directement à l'utilisateur.</summary>
        public static string TtyArgs(string ip, string user, string command, string auth) => Checked(ip, user, command, true, auth, Pinned);

        /// <summary>Première connexion : ssh demande lui-même l'empreinte et le mot de passe dans le terminal, qui ne passent jamais par Vigie.</summary>
        public static string FirstLoginArgs(string ip, string user, string command) => Checked(ip, user, command, true, null, HostCheck.Ask);

        private static string Checked(string ip, string user, string command, bool tty, string auth, HostCheck check)
        {
            if (!IPAddress.TryParse(ip, out var address) || IPAddress.IsLoopback(address) || !IsValidUser(user))
            {
                throw new ArgumentException("Adresse ou compte SSH refusé.");
            }
            return SshArgs(ip, user, command, tty, auth, check);
        }

        internal static DockerState ParseGuest(string output, string errors)
        {
            var state = new DockerState();
            var parts = (output ?? "").Split(new[] { Separator }, StringSplitOptions.None);
            if (parts[0].Contains("NO_DOCKER"))
            {
                return state;
            }
            state.Present = true;
            if (parts.Length < 4 || !ParseInfo(state, parts[0]))
            {
                state.Problem = (errors ?? "").IndexOf("permission denied", StringComparison.OrdinalIgnoreCase) >= 0
                    ? "Ce compte n'a pas accès à Docker (groupe docker)"
                    : "Moteur Docker arrêté dans la VM";
                return state;
            }
            ParseNets(state, parts[1]);
            ParseBoxes(state, parts[2]);
            foreach (var line in parts[3].Split('\n'))
            {
                var m = LinkRx.Match(line);
                if (m.Success && IsValidIface(m.Groups[1].Value))
                {
                    state.Links[VmNet.NormalizeMac(m.Groups[2].Value)] = m.Groups[1].Value;
                }
            }
            state.Read = true;
            return state;
        }

        private static IEnumerable<string[]> Fields(string text) => (text ?? "").Split('\n')
            .Select(l => l.Trim()).Where(l => l.Length > 0).Take(MaxItems)
            .Select(l => (l.Length > MaxLine ? l.Substring(0, MaxLine) : l).Split('|'));

        private static bool ParseInfo(DockerState s, string text)
        {
            var f = Fields(text).FirstOrDefault(x => x.Length >= 3);
            if (f == null || f[0].Length == 0 || f[0].Length > 32)
            {
                return false;
            }
            s.Version = f[0];
            s.Os = f[1];
            s.Swarm = f[2] == "active";
            return true;
        }

        private static void ParseNets(DockerState s, string text)
        {
            foreach (var f in Fields(text).Where(x => x.Length >= 3))
            {
                var n = new DockerNet { Name = f[0], Driver = f[1] };
                foreach (var part in f[2].Split(' '))
                {
                    if (Cidr.TryParse(part, out var c))
                    {
                        n.Subnets.Add(c); // IPv6 écarté ici
                    }
                }
                s.Nets.Add(n);
            }
        }

        private static void ParseBoxes(DockerState s, string text)
        {
            foreach (var f in Fields(text).Where(x => x.Length >= 2))
            {
                s.Boxes.Add(new DockerBox { Name = f[0], Image = f[1], Ports = f.Length > 2 ? f[2] : "" });
            }
        }

        /// <summary>Ports publiés sur toutes les interfaces. Ceux liés à 127.0.0.1 ne sortent pas de l'hôte, les VM ne les voient pas.</summary>
        public static IEnumerable<string> OpenPorts(DockerBox box) => (box.Ports ?? "").Split(',')
            .Select(p => p.Trim()).Where(p => p.StartsWith("0.0.0.0:", StringComparison.Ordinal))
            .Select(p => p.Substring(8).Split('-')[0]).Distinct();
    }
}

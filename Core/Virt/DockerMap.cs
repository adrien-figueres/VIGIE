using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Vigie.Core.Virt
{
    public enum EngineKind { Host, Wsl, Vm }

    /// <summary>Machine qui peut porter un moteur Docker : l'hôte, une distribution WSL en marche ou une VM joignable par SSH.</summary>
    public sealed class EngineRef
    {
        public EngineKind Kind;
        public string Name, Ip, User;
        public Guid Vm;

        public string Key => Kind == EngineKind.Host ? "host" : Kind == EngineKind.Wsl ? "wsl:" + Name : "vm:" + Vm;
        public string KindText => Kind == EngineKind.Host ? "Hôte Windows" : Kind == EngineKind.Wsl ? "WSL" : "VM";
    }

    public sealed class DContainer
    {
        public string Id, Name, Image, State, Status, Ports, Project, Service;
        public List<string> Nets = new List<string>();
        public Dictionary<string, string> Ips = new Dictionary<string, string>();
        public double Cpu = -1;
        public string Mem;

        public bool Running => State == "running";
        public bool Paused => State == "paused";
    }

    public sealed class DNetwork
    {
        public string Id, Name, Driver, Scope;
        public bool Internal;
        public List<Cidr> Subnets = new List<Cidr>();
        public Dictionary<string, string> Members = new Dictionary<string, string>(); // conteneur, adresse

        /// <summary>Réseaux par défaut de Docker : affichés seulement s'ils servent.</summary>
        public bool Builtin => Name == "bridge" || Name == "host" || Name == "none";
    }

    public sealed class DEngine
    {
        public EngineRef Ref;
        public bool Present, Read;
        public string Problem, Version, Os, EngineId;
        public bool Swarm;
        public int Cpus;
        public long MemTotal;
        public List<DNetwork> Nets = new List<DNetwork>();
        public List<DContainer> Boxes = new List<DContainer>();

        /// <summary>Même moteur qu'une autre machine : Docker Desktop partagé avec une distribution WSL.</summary>
        public string SameAs;

        public string Summary => !Present ? Problem ?? "Pas de Docker" : !Read ? Problem ?? "Docker présent, non lu"
            : "Docker " + Version + " · " + Boxes.Count(b => b.Running) + "/" + Boxes.Count + " en marche";
    }

    /// <summary>
    /// Lecture détaillée des moteurs Docker pour la carte des conteneurs, et gestes sur les conteneurs. Ce qui revient d'une machine
    /// est affiché, jamais recopié dans une commande : un conteneur ou un projet n'est désigné que par un identifiant ou un nom contrôlés.
    /// </summary>
    public static class DockerMap
    {
        private const string Sep = "@@vigie@@";
        private const int MaxItems = 300, MaxLine = 1024;
        private const string InfoFormat = "{{.ID}}|{{.ServerVersion}}|{{.OperatingSystem}}|{{.Swarm.LocalNodeState}}|{{.NCPU}}|{{.MemTotal}}";
        private const string NetFormat = "{{.Id}}|{{.Name}}|{{.Driver}}|{{.Scope}}|{{.Internal}}|{{range .IPAM.Config}}{{.Subnet}} {{end}}|{{range .Containers}}{{.Name}}={{.IPv4Address}} {{end}}";
        // Accent grave : le gabarit ne contient aucun guillemet, ni pour Windows ni pour sh.
        private const string BoxFormat = "{{.ID}}|{{.Names}}|{{.Image}}|{{.State}}|{{.Status}}|{{.Label `com.docker.compose.project`}}|{{.Label `com.docker.compose.service`}}|{{.Networks}}|{{.Ports}}";
        private const string StatFormat = "{{.ID}}|{{.CPUPerc}}|{{.MemUsage}}";

        private static readonly Regex IdRx = new Regex(@"^[0-9a-f]{12,64}\z", RegexOptions.Compiled);
        private static readonly Regex ProjectRx = new Regex(@"^[a-z0-9][a-z0-9_\-]{0,62}\z", RegexOptions.Compiled);

        public static bool IsValidId(string id) => id != null && IdRx.IsMatch(id);
        public static bool IsValidProject(string p) => p != null && ProjectRx.IsMatch(p);

        // Le compte de la VM peut ne pas être dans le groupe docker : sudo sans mot de passe prend le relais s'il existe.
        internal const string Prelude = "command -v docker >/dev/null 2>&1 || { echo NO_DOCKER; exit 0; }\nD=docker\n$D info >/dev/null 2>&1 || { sudo -n docker info >/dev/null 2>&1 && D='sudo -n docker'; }\n";

        internal static string ReadScript =>
            Prelude +
            "$D info --format '" + InfoFormat + "' || exit 0\necho " + Sep + "\n" +
            "$D network inspect --format '" + NetFormat + "' $($D network ls -q)\necho " + Sep + "\n" +
            "$D ps -a --format '" + BoxFormat + "'\necho " + Sep + "\n" +
            "$D stats --no-stream --format '" + StatFormat + "'\n";

        public static async Task<DEngine> Read(EngineRef r, CancellationToken ct = default)
        {
            var e = new DEngine { Ref = r };
            try
            {
                if (r.Kind == EngineKind.Host)
                {
                    await ReadHost(e, ct).ConfigureAwait(false);
                }
                else
                {
                    Parse(e, (await Shell(r, ReadScript, 30, ct).ConfigureAwait(false)).Out);
                }
            }
            catch (ArgumentException ex)
            {
                e.Problem = ex.Message;
            }
            return e;
        }

        private static async Task ReadHost(DEngine e, CancellationToken ct)
        {
            var exe = DockerProbe.HostExe();
            if (exe == null)
            {
                e.Problem = "Docker n'est pas installé sur l'hôte";
                return;
            }
            e.Present = true;
            var info = await Timed(exe, "info --format \"" + InfoFormat + "\"", 10, ct).ConfigureAwait(false);
            if (!info.Ok || !ParseInfo(e, info.Out))
            {
                e.Problem = "Docker installé, moteur arrêté";
                return;
            }
            var ids = await Timed(exe, "network ls -q", 10, ct).ConfigureAwait(false);
            var list = string.Join(" ", ids.Out.Split('\n').Select(l => l.Trim()).Where(IsValidId).Take(MaxItems));
            var nets = list.Length == 0 ? new ShResult() : await Timed(exe, "network inspect --format \"" + NetFormat + "\" " + list, 10, ct).ConfigureAwait(false);
            var boxes = await Timed(exe, "ps -a --format \"" + BoxFormat + "\"", 10, ct).ConfigureAwait(false);
            var stats = await Timed(exe, "stats --no-stream --format \"" + StatFormat + "\"", 15, ct).ConfigureAwait(false);
            ParseNets(e, nets.Out);
            ParseBoxes(e, boxes.Out);
            ParseStats(e, stats.Out);
            e.Read = true;
        }

        private static async Task<ShResult> Timed(string exe, string args, int seconds, CancellationToken ct)
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(seconds));
            return await Sh.Run(exe, args, null, cts.Token, new UTF8Encoding(false)).ConfigureAwait(false);
        }

        /// <summary>Script sh dans une distribution WSL (root, sans mot de passe) ou une VM (compte SSH, par clé).</summary>
        internal static async Task<ShResult> Shell(EngineRef r, string script, int seconds, CancellationToken ct, Action<string> onLine = null)
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            if (seconds > 0)
            {
                cts.CancelAfter(TimeSpan.FromSeconds(seconds));
            }
            if (r.Kind == EngineKind.Wsl)
            {
                return await new WslTarget(r.Name).Write(script, onLine, cts.Token).ConfigureAwait(false);
            }
            if (!DockerProbe.IsValidUser(r.User) || r.Ip == null)
            {
                throw new ArgumentException("Compte SSH ou adresse de la VM inconnus.");
            }
            return await DockerProbe.Stream(r.Ip, r.User, GuestNet.Remote(script, false), VmKeys.Options(r.Vm), onLine, cts.Token).ConfigureAwait(false);
        }

        internal static void Parse(DEngine e, string output)
        {
            var parts = (output ?? "").Split(new[] { Sep }, StringSplitOptions.None);
            if (parts[0].Contains("NO_DOCKER"))
            {
                e.Problem = "Pas de Docker";
                return;
            }
            e.Present = true;
            if (parts.Length < 4 || !ParseInfo(e, parts[0]))
            {
                e.Problem = "Moteur arrêté, ou compte sans accès à Docker";
                return;
            }
            ParseNets(e, parts[1]);
            ParseBoxes(e, parts[2]);
            ParseStats(e, parts[3]);
            e.Read = true;
        }

        private static IEnumerable<string[]> Fields(string text, int min) => (text ?? "").Split('\n')
            .Select(l => l.Trim()).Where(l => l.Length > 0).Take(MaxItems)
            .Select(l => (l.Length > MaxLine ? l.Substring(0, MaxLine) : l).Split('|')).Where(f => f.Length >= min);

        private static bool ParseInfo(DEngine e, string text)
        {
            var f = Fields(text, 6).FirstOrDefault();
            if (f == null || f[1].Length == 0 || f[1].Length > 32)
            {
                return false;
            }
            e.EngineId = f[0];
            e.Version = f[1];
            e.Os = f[2];
            e.Swarm = f[3] == "active";
            int.TryParse(f[4], out e.Cpus);
            long.TryParse(f[5], out e.MemTotal);
            return true;
        }

        private static void ParseNets(DEngine e, string text)
        {
            foreach (var f in Fields(text, 7))
            {
                var n = new DNetwork { Id = f[0], Name = f[1], Driver = f[2], Scope = f[3], Internal = f[4] == "true" };
                foreach (var part in f[5].Split(' '))
                {
                    if (Cidr.TryParse(part, out var c))
                    {
                        n.Subnets.Add(c);
                    }
                }
                foreach (var m in f[6].Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries).Take(MaxItems))
                {
                    var kv = m.Split('=');
                    n.Members[kv[0]] = kv.Length == 2 ? kv[1].Split('/')[0] : "";
                }
                e.Nets.Add(n);
            }
        }

        private static void ParseBoxes(DEngine e, string text)
        {
            foreach (var f in Fields(text, 9))
            {
                if (!IsValidId(f[0]))
                {
                    continue;
                }
                var box = new DContainer
                {
                    Id = f[0], Name = f[1], Image = f[2], State = f[3], Status = f[4],
                    Project = f[5].Length > 0 ? f[5] : null,
                    Service = f[6].Length > 0 ? f[6] : null,
                    Nets = f[7].Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries).Select(x => x.Trim()).ToList(),
                    Ports = string.Join("|", f.Skip(8)) // les ports ne contiennent pas de barre, mais rien n'est perdu si c'était le cas
                };
                e.Boxes.Add(box);
            }
            // Les réseaux sont lus avant les conteneurs : les adresses se rattachent maintenant.
            foreach (var n in e.Nets)
            {
                foreach (var b in e.Boxes)
                {
                    if (n.Members.TryGetValue(b.Name, out var ip))
                    {
                        b.Ips[n.Name] = ip;
                    }
                }
            }
        }

        private static void ParseStats(DEngine e, string text)
        {
            foreach (var f in Fields(text, 3))
            {
                var box = e.Boxes.FirstOrDefault(b => f[0].Length >= 12 && b.Id.StartsWith(f[0], StringComparison.Ordinal));
                if (box == null)
                {
                    continue;
                }
                if (double.TryParse(f[1].TrimEnd('%'), NumberStyles.Float, CultureInfo.InvariantCulture, out var cpu))
                {
                    box.Cpu = cpu;
                }
                box.Mem = f[2].Split('/')[0].Trim();
            }
        }

        // ---------- Gestes ----------

        public static readonly string[] Verbs = { "start", "stop", "restart", "pause", "unpause", "rm" };

        public static async Task<ShResult> Act(EngineRef r, string verb, DContainer c)
        {
            if (!Verbs.Contains(verb) || !IsValidId(c?.Id))
            {
                throw new ArgumentException("Action refusée.");
            }
            var args = verb + (verb == "rm" ? " -f " : " ") + c.Id;
            return await Docker(r, args, 60).ConfigureAwait(false);
        }

        /// <summary>Gestes sur un projet Compose entier, désigné par son nom : Compose retrouve ses conteneurs par leurs étiquettes.</summary>
        public static Task<ShResult> Project(EngineRef r, string verb, string project)
        {
            if (!(verb == "start" || verb == "stop" || verb == "restart" || verb == "down") || !IsValidProject(project))
            {
                throw new ArgumentException("Action refusée.");
            }
            return Docker(r, "compose -p " + project + " " + verb, 180);
        }

        public static Task<ShResult> Logs(EngineRef r, DContainer c, int lines = 300)
        {
            if (!IsValidId(c?.Id))
            {
                throw new ArgumentException("Conteneur refusé.");
            }
            return Docker(r, "logs --tail " + Math.Max(10, Math.Min(5000, lines)) + " --timestamps " + c.Id, 20);
        }

        internal static async Task<ShResult> Docker(EngineRef r, string args, int seconds)
        {
            if (r.Kind == EngineKind.Host)
            {
                var exe = DockerProbe.HostExe() ?? throw new ArgumentException("Docker introuvable sur l'hôte.");
                return await Timed(exe, args, seconds, default).ConfigureAwait(false);
            }
            return await Shell(r, Prelude + "$D " + args + " 2>&1\n", seconds, default).ConfigureAwait(false);
        }

        /// <summary>Repère les moteurs vus deux fois (Docker Desktop partagé avec une distribution WSL), pour ne pas dessiner deux fois les mêmes conteneurs.</summary>
        public static void MarkShared(List<DEngine> engines)
        {
            foreach (var g in engines.Where(e => e.Read && !string.IsNullOrEmpty(e.EngineId)).GroupBy(e => e.EngineId))
            {
                var first = g.OrderBy(e => e.Ref.Kind).First();
                foreach (var other in g.Where(e => e != first))
                {
                    other.SameAs = first.Ref.Name;
                }
            }
        }
    }
}

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace Vigie.Core.Virt
{
    public enum DockerNetKind { Bridge, Internal, Macvlan, Overlay }

    /// <summary>Réseau Docker à créer. Chaque champ est contrôlé par <see cref="DockerNets.Check"/> avant de partir en arguments.</summary>
    public sealed class DockerNetSpec
    {
        public string Name;
        public DockerNetKind Kind;
        /// <summary>Vide : Docker choisit la plage dans ses réserves.</summary>
        public string Subnet, Gateway, IpRange;
        /// <summary>Interface de la machine qui porte un réseau macvlan, par exemple eth0.</summary>
        public string Parent;
        public bool Attachable = true;
        public List<string> Connect = new List<string>(); // identifiants de conteneurs

        public string Driver => Kind == DockerNetKind.Macvlan ? "macvlan" : Kind == DockerNetKind.Overlay ? "overlay" : "bridge";
    }

    /// <summary>
    /// Création de réseaux Docker et branchement de conteneurs, sur l'hôte, une distribution WSL ou une VM.
    /// La commande n'est faite que de valeurs contrôlées : nom en liste blanche, plages relues par <see cref="Cidr"/>, conteneurs par identifiant hexadécimal.
    /// </summary>
    public static class DockerNets
    {
        private static readonly Regex NameRx = new Regex(@"^[a-zA-Z0-9][a-zA-Z0-9_.\-]{0,62}\z", RegexOptions.Compiled);
        private static readonly string[] Reserved = { "bridge", "host", "none", "ingress", "docker_gwbridge" };

        public static bool IsValidName(string s) => s != null && NameRx.IsMatch(s) && !Reserved.Contains(s.ToLowerInvariant());

        /// <summary>Premier 10.80.x.0/24 libre : à l'écart des réserves de Docker (172.17/16 à 172.31, 192.168.0/20), des zones SDN (10.60) et des NAT de Vigie (10.42).</summary>
        public static Cidr Free(IEnumerable<Cidr> taken)
        {
            var list = taken.Concat(NetPlanner.DockerDefaults).ToList();
            for (uint i = 1; i < 255; i++)
            {
                var c = new Cidr(0x0A500000 | (i << 8), 24);
                if (!list.Any(t => t.Overlaps(c)))
                {
                    return c;
                }
            }
            return new Cidr(0x0A510000, 24);
        }

        private static bool Ip(string s, out uint v) => Cidr.TryParseIp((s ?? "").Trim(), out v);

        /// <summary>Raison de refuser, ou null. <paramref name="engine"/> sert à refuser un nom pris ou une plage qui en recouvre une autre.</summary>
        public static string Check(DockerNetSpec s, DEngine engine)
        {
            if (!IsValidName(s.Name))
            {
                return "Nom refusé : lettres, chiffres, point, tiret et souligné, 63 signes au plus, sans reprendre bridge, host ou none.";
            }
            if (engine != null && engine.Nets.Any(n => string.Equals(n.Name, s.Name, StringComparison.OrdinalIgnoreCase)))
            {
                return "Un réseau " + s.Name + " existe déjà sur " + engine.Ref.Name + ".";
            }
            if (!Enum.IsDefined(typeof(DockerNetKind), s.Kind))
            {
                return "Type de réseau inconnu.";
            }
            s.Connect = (s.Connect ?? new List<string>()).Where(DockerMap.IsValidId).Distinct().ToList();
            if (s.Kind == DockerNetKind.Overlay && engine != null && !engine.Swarm)
            {
                return "Un réseau overlay demande Docker Swarm actif sur cette machine.";
            }
            if (s.Kind == DockerNetKind.Macvlan)
            {
                if (engine != null && engine.Ref.Kind == EngineKind.Host)
                {
                    return "macvlan ne sort pas de la VM de Docker Desktop : choisissez une VM ou une distribution WSL.";
                }
                if (!DockerProbe.IsValidIface(s.Parent))
                {
                    return "Interface parente refusée : son nom, par exemple eth0.";
                }
                if (string.IsNullOrWhiteSpace(s.Subnet))
                {
                    return "macvlan : indiquez la plage du réseau de la machine, par exemple 192.168.1.0/24.";
                }
            }

            if (string.IsNullOrWhiteSpace(s.Subnet))
            {
                if (!string.IsNullOrWhiteSpace(s.Gateway) || !string.IsNullOrWhiteSpace(s.IpRange))
                {
                    return "Passerelle et plage des conteneurs demandent une plage d'adresses.";
                }
                s.Subnet = s.Gateway = s.IpRange = null;
                return null;
            }
            if (!Cidr.TryParse(s.Subnet, out var c))
            {
                return "Plage illisible, par exemple 10.80.1.0/24.";
            }
            if (Cidr.Format(c.Addr) != s.Subnet.Trim().Split('/')[0])
            {
                return s.Subnet + " : indiquez l'adresse du réseau, " + c + ".";
            }
            if (!c.IsPrivateRange)
            {
                return c + " : seules les plages privées (10/8, 172.16/12, 192.168/16) sont acceptées, une plage publique masquerait de vrais sites.";
            }
            if (c.Bits < 8 || c.Bits > 29)
            {
                return c + " : un préfixe entre /8 et /29.";
            }
            s.Subnet = c.ToString();
            var last = c.Addr + (uint)((1UL << (32 - c.Bits)) - 1);
            if (string.IsNullOrWhiteSpace(s.Gateway))
            {
                s.Gateway = null;
            }
            else
            {
                if (!Ip(s.Gateway, out var g) || g <= c.Addr || g >= last)
                {
                    return "La passerelle doit être une adresse de " + c + ".";
                }
                s.Gateway = Cidr.Format(g);
            }
            if (string.IsNullOrWhiteSpace(s.IpRange))
            {
                s.IpRange = null;
            }
            else
            {
                if (!Cidr.TryParse(s.IpRange, out var r) || r.Bits < c.Bits || !c.Contains(r.Addr))
                {
                    return "La plage des conteneurs doit être une partie de " + c + ", par exemple " + new Cidr(c.Addr + (uint)((1UL << (32 - c.Bits)) / 2), Math.Min(c.Bits + 1, 30)) + ".";
                }
                s.IpRange = r.ToString();
            }
            // macvlan reprend le réseau réel de la machine : il recouvre forcément l'adresse de la VM, c'est voulu.
            if (engine != null && s.Kind != DockerNetKind.Macvlan)
            {
                var clash = engine.Nets.FirstOrDefault(n => n.Subnets.Any(x => x.Overlaps(c)));
                if (clash != null)
                {
                    return c + " recouvre le réseau Docker " + clash.Name + " de " + engine.Ref.Name + ".";
                }
            }
            return null;
        }

        /// <summary>Arguments de « docker network create », sans guillemets ni caractère de shell : tout a été contrôlé.</summary>
        public static string CreateArgs(DockerNetSpec s)
        {
            var a = "network create --driver " + s.Driver;
            if (s.Subnet != null)
            {
                a += " --subnet " + s.Subnet;
            }
            if (s.Gateway != null)
            {
                a += " --gateway " + s.Gateway;
            }
            if (s.IpRange != null)
            {
                a += " --ip-range " + s.IpRange;
            }
            if (s.Kind == DockerNetKind.Internal)
            {
                a += " --internal";
            }
            if (s.Kind == DockerNetKind.Overlay && s.Attachable)
            {
                a += " --attachable";
            }
            if (s.Kind == DockerNetKind.Macvlan)
            {
                a += " --opt parent=" + s.Parent;
            }
            return a + " --label vigie.assistant=1 " + s.Name;
        }

        public static string ConnectArgs(string network, string container)
        {
            if (!IsValidName(network) || !DockerMap.IsValidId(container))
            {
                throw new ArgumentException("Réseau ou conteneur refusé.");
            }
            return "network connect " + network + " " + container;
        }

        public static Task<ShResult> Create(EngineRef r, DockerNetSpec s)
        {
            var bad = Check(s, null);
            if (bad != null)
            {
                throw new ArgumentException(bad);
            }
            return DockerMap.Docker(r, CreateArgs(s), 60);
        }

        public static Task<ShResult> Connect(EngineRef r, string network, string container) => DockerMap.Docker(r, ConnectArgs(network, container), 60);
    }
}

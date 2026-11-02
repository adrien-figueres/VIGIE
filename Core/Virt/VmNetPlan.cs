using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace Vigie.Core.Virt
{
    /// <summary>Plage IPv4 normalisée sur son adresse de réseau.</summary>
    public readonly struct Cidr
    {
        public readonly uint Addr;
        public readonly int Bits;

        public Cidr(uint addr, int bits)
        {
            Bits = bits;
            Addr = addr & Mask(bits);
        }

        private static uint Mask(int bits) => bits == 0 ? 0 : uint.MaxValue << (32 - bits);

        public static bool TryParseIp(string s, out uint ip)
        {
            ip = 0;
            var p = (s ?? "").Split('.');
            if (p.Length != 4) return false;
            foreach (var o in p)
            {
                if (!byte.TryParse(o, NumberStyles.None, CultureInfo.InvariantCulture, out var b)) return false;
                ip = (ip << 8) | b;
            }
            return true;
        }

        public static bool TryParse(string s, out Cidr c)
        {
            c = default;
            var p = (s ?? "").Trim().Split('/');
            if (p.Length != 2 || !TryParseIp(p[0], out var ip)) return false;
            if (!int.TryParse(p[1], NumberStyles.None, CultureInfo.InvariantCulture, out var bits) || bits > 32) return false;
            c = new Cidr(ip, bits);
            return true;
        }

        public bool Overlaps(Cidr o)
        {
            var m = Mask(Math.Min(Bits, o.Bits));
            return (Addr & m) == (o.Addr & m);
        }

        public bool Contains(uint ip) => (ip & Mask(Bits)) == Addr;

        /// <summary>Un réseau de VM en adresses publiques masquerait de vrais sites pour tout le poste.</summary>
        public bool IsPrivateRange => new Cidr(0x0A000000, 8).Contains(Addr) || new Cidr(0xAC100000, 12).Contains(Addr) || new Cidr(0xC0A80000, 16).Contains(Addr);

        public string Host(uint index) => Ip(Addr + index);
        public string Gateway => Host(1);

        private static string Ip(uint v) => (v >> 24) + "." + ((v >> 16) & 255) + "." + ((v >> 8) & 255) + "." + (v & 255);

        public override string ToString() => Ip(Addr) + "/" + Bits;
    }

    public enum NetKind { Nat, Private, Internal, External }
    public enum DockerChoice { Auto, Yes, No }

    public sealed class NetInfo
    {
        public Guid Id;
        public string Name;
        public NetKind Kind;
        public Cidr? Subnet;
        public bool Dhcp, Managed;

        public string KindText => Kind switch
        {
            NetKind.Nat => "NAT · Internet via l'hôte",
            NetKind.Private => "Isolé · VM entre elles",
            NetKind.Internal => "Interne · VM et hôte",
            _ => "Pont · réseau physique"
        };

        public bool HostOnIt => Kind == NetKind.Nat || Kind == NetKind.Internal;
    }

    public sealed class VmNic
    {
        public Guid Vm;
        public string Id, Name, Mac, Ip;
        public Guid? Switch;
        public bool Spoofing;
    }

    /// <summary>Ce qui existe vraiment sur le poste à l'instant de la lecture.</summary>
    public sealed class NetSnapshot
    {
        public List<VmInfo> Vms = new List<VmInfo>();
        public List<VmNic> Nics = new List<VmNic>();
        public List<NetInfo> Nets = new List<NetInfo>();
        public List<Cidr> HostSubnets = new List<Cidr>();
        public HashSet<Guid> Nested = new HashSet<Guid>();
        public DockerState HostDocker = new DockerState();
        public Dictionary<Guid, DockerState> Guests = new Dictionary<Guid, DockerState>();
        public Dictionary<Guid, DockerChoice> Choices = new Dictionary<Guid, DockerChoice>();

        public DockerChoice Choice(Guid vm) => Choices.TryGetValue(vm, out var c) ? c : DockerChoice.Auto;
        public DockerState Guest(Guid vm) => Guests.TryGetValue(vm, out var d) ? d : null;

        /// <summary>Le choix de l'utilisateur prime : une VM sans accès SSH peut tout de même héberger Docker.</summary>
        public bool HasDocker(Guid vm) => Choice(vm) == DockerChoice.Yes || (Choice(vm) == DockerChoice.Auto && Guest(vm)?.Present == true);
    }

    /// <summary>Ce que l'utilisateur a dessiné et pas encore appliqué. Vidé après application.</summary>
    public sealed class NetDraft
    {
        public List<NetInfo> NewNets = new List<NetInfo>();
        public List<KeyValuePair<Guid, Guid>> AddLinks = new List<KeyValuePair<Guid, Guid>>(); // VM, réseau
        public HashSet<string> RemoveNics = new HashSet<string>();
        public HashSet<Guid> DeleteNets = new HashSet<Guid>();
        public Dictionary<string, bool> Containers = new Dictionary<string, bool>(); // carte réseau, conteneurs posés dessus

        public bool Empty => NewNets.Count == 0 && AddLinks.Count == 0 && RemoveNics.Count == 0 && DeleteNets.Count == 0 && Containers.Count == 0;
    }

    public sealed class NetLink
    {
        public Guid Vm, Net;
        public VmNic Nic;
        public bool Adding, Removing;

        public string Key => Nic != null ? "nic:" + Nic.Id : "add:" + Vm + "|" + Net;
    }

    public enum FindingLevel { Info, Warn, Block }

    public sealed class Finding
    {
        public FindingLevel Level;
        public string Title, Text;

        /// <summary>Clé du nœud concerné sur le schéma, pour y aller d'un clic.</summary>
        public string Subject;
    }

    public enum StepKind { Hcn, HcnDelete, Script, Ssh, Manual }

    public sealed class NetStep
    {
        public StepKind Kind;
        public string Title, Script, Blocked;
        public Guid Net, Vm;
        public string Subnet;
        public bool StoresSwitch;
    }

    /// <summary>Logique pure du schéma : aucune lecture du système ici, ce qui la rend testable sans Hyper-V ni Docker.</summary>
    public static class NetPlanner
    {
        private const string ByVm = "(Get-VM -Id '{0}')";
        private const string ContainerNet = "vigie-";

        // Pools par défaut de Docker. Un moteur non lu les utilise presque sûrement : ils restent interdits aux réseaux proposés.
        public static readonly Cidr[] DockerDefaults =
        {
            new Cidr(0xAC110000, 16), new Cidr(0xAC120000, 15), new Cidr(0xAC140000, 14), new Cidr(0xAC180000, 13),
            new Cidr(0xC0A80000, 20)
        };

        public static IEnumerable<NetInfo> AllNets(NetSnapshot s, NetDraft d) => s.Nets.Concat(d.NewNets);

        public static List<NetLink> Links(NetSnapshot s, NetDraft d)
        {
            var links = s.Nics.Where(n => n.Switch != null && s.Nets.Any(x => x.Id == n.Switch)).Select(n => new NetLink
            {
                Vm = n.Vm,
                Net = n.Switch.Value,
                Nic = n,
                Removing = d.RemoveNics.Contains(n.Id) || d.DeleteNets.Contains(n.Switch.Value)
            }).ToList();
            links.AddRange(d.AddLinks.Select(a => new NetLink { Vm = a.Key, Net = a.Value, Adding = true }));
            return links;
        }

        /// <summary>État final voulu : ce que le schéma promet une fois appliqué.</summary>
        public static bool ContainersOn(VmNic nic, NetDraft d) => nic != null && (d.Containers.TryGetValue(nic.Id, out var v) ? v : nic.Spoofing);

        // Plages occupées, Docker compris, pour ne jamais proposer une plage que le routage d'une VM enverrait vers son pont.
        private static IEnumerable<Cidr> Taken(NetSnapshot s, NetDraft d)
        {
            foreach (var c in s.HostSubnets) yield return c;
            foreach (var n in AllNets(s, d)) if (n.Subnet is Cidr c) yield return c;
            foreach (var c in s.HostDocker.Nets.SelectMany(n => n.Subnets)) yield return c;
            foreach (var c in s.Guests.Values.SelectMany(g => g.Nets).SelectMany(n => n.Subnets)) yield return c;
            foreach (var c in DockerDefaults) yield return c;
        }

        public static Cidr FreeSubnet(NetSnapshot s, NetDraft d)
        {
            var taken = Taken(s, d).ToList();
            for (uint i = 1; i < 255; i++)
            {
                var c = new Cidr(0x0A2A0000 | (i << 8), 24); // 10.42.x.0/24 : hors des pools Docker comme des box domestiques
                if (!taken.Any(t => t.Overlaps(c))) return c;
            }
            return new Cidr(0x0A2B0000, 24);
        }

        // Plages Docker d'une VM : celles lues, sinon les pools par défaut.
        private static IEnumerable<KeyValuePair<string, Cidr>> DockerRanges(NetSnapshot s, Guid vm)
        {
            var read = s.Guest(vm);
            if (read?.Read == true) return read.Nets.SelectMany(n => n.Subnets.Select(c => new KeyValuePair<string, Cidr>(n.Name, c)));
            return DockerDefaults.Select(c => new KeyValuePair<string, Cidr>("plage par défaut", c));
        }

        public static List<Finding> Analyze(NetSnapshot s, NetDraft d)
        {
            var found = new List<Finding>();
            var links = Links(s, d).Where(l => !l.Removing).ToList();
            var nets = AllNets(s, d).Where(n => !d.DeleteNets.Contains(n.Id)).ToList();

            foreach (var n in nets) CheckSubnet(s, d, n, nets, links, found);

            foreach (var group in links.GroupBy(l => l.Net))
            {
                var net = nets.FirstOrDefault(n => n.Id == group.Key);
                if (net == null) continue;
                if (net.Kind == NetKind.Private && group.Count() > 0)
                    found.Add(new Finding
                    {
                        Level = FindingLevel.Warn,
                        Title = net.Name + " : pas d'adresse automatique",
                        Text = "Un réseau isolé n'a pas de DHCP. Sélectionnez-le pour copier la fiche d'adresses à saisir dans chaque VM.",
                        Subject = "net:" + net.Id
                    });
            }

            foreach (var l in links.Where(l => l.Nic != null && l.Nic.Ip == null))
            {
                var vm = s.Vms.FirstOrDefault(v => v.Id == l.Vm);
                var net = nets.FirstOrDefault(n => n.Id == l.Net);
                if (vm?.Running != true || net?.Dhcp != true) continue;
                found.Add(new Finding
                {
                    Level = FindingLevel.Info,
                    Title = vm.Name + " : aucune adresse vue sur " + net.Name,
                    Text = "Sous Linux, une seconde carte n'obtient pas d'adresse d'elle-même : activez le DHCP sur cette interface dans la VM.",
                    Subject = "vm:" + vm.Id
                });
            }

            foreach (var vm in s.Vms)
            {
                var guest = s.Guest(vm.Id);
                if (s.Choice(vm.Id) == DockerChoice.Yes && guest?.Read != true)
                    found.Add(new Finding
                    {
                        Level = FindingLevel.Info,
                        Title = vm.Name + " : Docker non lu",
                        Text = "Sans accès SSH, Vigie écarte les plages par défaut de Docker. Des réseaux personnalisés dans la VM restent invisibles.",
                        Subject = "vm:" + vm.Id
                    });
                if (guest?.IsDesktop == true && !s.Nested.Contains(vm.Id))
                    found.Add(new Finding
                    {
                        Level = FindingLevel.Warn,
                        Title = vm.Name + " : Docker Desktop sans virtualisation imbriquée",
                        Text = "Docker Desktop lance sa propre VM. Arrêtez celle-ci, puis exécutez Set-VMProcessor -ExposeVirtualizationExtensions $true.",
                        Subject = "vm:" + vm.Id
                    });
            }

            CheckSwarm(s, links, found);
            return found;
        }

        private static void CheckSubnet(NetSnapshot s, NetDraft d, NetInfo n, List<NetInfo> nets, List<NetLink> links, List<Finding> found)
        {
            if (!(n.Subnet is Cidr c)) return;
            var fresh = d.NewNets.Contains(n);
            var subject = "net:" + n.Id;

            // Le réseau fait face à ses propres adresses sur l'hôte une fois créé : seul un réseau à créer se compare aux interfaces.
            if (fresh && s.HostSubnets.Any(h => h.Overlaps(c)))
                found.Add(new Finding { Level = FindingLevel.Block, Title = n.Name + " : plage déjà utilisée par l'hôte", Text = c + " recouvre un réseau de ce poste : Internet ou le réseau local serait coupé.", Subject = subject });

            foreach (var other in nets.Where(o => o != n && o.Subnet is Cidr x && x.Overlaps(c) && (fresh || d.NewNets.Contains(o) || o.Id.CompareTo(n.Id) > 0)))
                found.Add(new Finding { Level = fresh ? FindingLevel.Block : FindingLevel.Warn, Title = n.Name + " recouvre " + other.Name, Text = "Deux réseaux dans la même plage : une VM reliée aux deux ne saurait pas par lequel répondre.", Subject = subject });

            foreach (var net in s.HostDocker.Nets.Where(x => x.Subnets.Any(y => y.Overlaps(c)) && n.HostOnIt))
                found.Add(new Finding { Level = fresh ? FindingLevel.Block : FindingLevel.Warn, Title = n.Name + " recouvre Docker sur l'hôte", Text = "Le réseau Docker « " + net.Name + " » de l'hôte utilise la même plage.", Subject = subject });

            foreach (var l in links.Where(x => x.Net == n.Id && s.HasDocker(x.Vm)))
                foreach (var r in DockerRanges(s, l.Vm).Where(r => r.Value.Overlaps(c)))
                {
                    var vm = s.Vms.FirstOrDefault(v => v.Id == l.Vm)?.Name;
                    found.Add(new Finding
                    {
                        Level = fresh ? FindingLevel.Block : FindingLevel.Warn,
                        Title = vm + " : collision avec Docker",
                        Text = c + " recouvre " + r.Value + " (" + r.Key + ") : la VM enverrait ce réseau vers ses conteneurs et ne verrait plus les autres machines.",
                        Subject = subject
                    });
                }
        }

        private static void CheckSwarm(NetSnapshot s, List<NetLink> links, List<Finding> found)
        {
            var nodes = s.Vms.Where(v => s.Guest(v.Id)?.Swarm == true).ToList();
            if (nodes.Count < 2) return;
            var shared = nodes.Select(v => links.Where(l => l.Vm == v.Id).Select(l => l.Net)).Aggregate((a, b) => a.Intersect(b)).Any();
            found.Add(shared
                ? new Finding { Level = FindingLevel.Info, Title = "Swarm : nœuds sur un même réseau", Text = "Les VM doivent s'ouvrir 2377/tcp, 7946/tcp+udp et 4789/udp entre elles. Vérifiez le pare-feu de chaque invité." }
                : new Finding { Level = FindingLevel.Warn, Title = "Swarm : nœuds séparés", Text = nodes.Count + " VM du Swarm n'ont aucun réseau commun : le réseau overlay ne passera pas." });
        }

        private static string Vm(Guid id) => string.Format(ByVm, id);

        // Nouveau commutateur privé : son identifiant n'est connu qu'après création, le nom est passé par la liste blanche.
        private static string SwitchRef(NetInfo n, NetDraft d) => d.NewNets.Contains(n) && n.Kind == NetKind.Private
            ? "(Get-VMSwitch -Name '" + n.Name + "')"
            : "(Get-VMSwitch -Id '" + n.Id + "')";

        private static string NicRef(VmNic n) => "(Get-VMNetworkAdapter -VM " + Vm(n.Vm) + " | Where-Object { $_.Id -eq '" + n.Id + "' })";

        /// <summary>Texte d'une machine qui empêche de changer ses cartes, ou null.</summary>
        private static string Frozen(VmInfo vm)
        {
            if (vm.Off) return null;
            if (vm.Saved || vm.Paused) return "Reprenez ou arrêtez " + vm.Name + " : ses cartes réseau sont figées.";
            return vm.Generation == 1 ? "Arrêtez " + vm.Name + " : une VM de génération 1 ne change pas de cartes à chaud." : null;
        }

        public static List<NetStep> Build(NetSnapshot s, NetDraft d)
        {
            var steps = new List<NetStep>();

            foreach (var n in d.NewNets)
            {
                if (n.Kind == NetKind.Nat)
                    steps.Add(new NetStep { Kind = StepKind.Hcn, Title = "Créer le réseau NAT " + n.Name + " (" + n.Subnet + ")", Net = n.Id, Subnet = n.Subnet?.ToString() });
                else
                    steps.Add(new NetStep
                    {
                        Kind = StepKind.Script,
                        Title = "Créer le réseau isolé " + n.Name,
                        Net = n.Id,
                        StoresSwitch = true,
                        Script = "$s = New-VMSwitch -Name '" + n.Name + "' -SwitchType Private;Write-Output ('ID=' + $s.Id)"
                    });
            }

            foreach (var vm in s.Vms)
            {
                var mine = s.Nics.Where(n => n.Vm == vm.Id).ToList();
                var leaving = mine.Where(n => d.RemoveNics.Contains(n.Id) || (n.Switch is Guid sw && d.DeleteNets.Contains(sw))).ToList();
                var free = mine.Where(n => n.Switch == null && !leaving.Contains(n)).ToList();

                foreach (var add in d.AddLinks.Where(a => a.Key == vm.Id))
                {
                    var net = AllNets(s, d).First(n => n.Id == add.Value);
                    // Réutiliser une carte plutôt qu'en ajouter : l'invité garde son interface et le déplacement marche à chaud.
                    var reuse = free.FirstOrDefault() ?? leaving.FirstOrDefault();
                    if (reuse != null)
                    {
                        free.Remove(reuse);
                        leaving.Remove(reuse);
                        steps.Add(new NetStep
                        {
                            Kind = StepKind.Script,
                            Vm = vm.Id,
                            Title = "Brancher " + vm.Name + " sur " + net.Name,
                            Script = "Connect-VMNetworkAdapter -VMNetworkAdapter " + NicRef(reuse) + " -VMSwitch " + SwitchRef(net, d)
                        });
                    }
                    else
                        steps.Add(new NetStep
                        {
                            Kind = StepKind.Script,
                            Vm = vm.Id,
                            Title = "Ajouter à " + vm.Name + " une carte sur " + net.Name,
                            Blocked = Frozen(vm),
                            Script = "$n = Add-VMNetworkAdapter -VM " + Vm(vm.Id) + " -Name 'Vigie' -Passthru;Connect-VMNetworkAdapter -VMNetworkAdapter $n -VMSwitch " + SwitchRef(net, d)
                        });
                }

                foreach (var nic in leaving)
                {
                    var name = s.Nets.FirstOrDefault(x => x.Id == nic.Switch)?.Name ?? "son réseau";
                    // La dernière carte reste, débranchée : une VM sans carte perdrait sa configuration réseau d'invité.
                    var keep = mine.Count - 1 == 0 || Frozen(vm) != null;
                    steps.Add(new NetStep
                    {
                        Kind = StepKind.Script,
                        Vm = vm.Id,
                        Title = (keep ? "Débrancher " : "Retirer la carte de ") + vm.Name + " de " + name,
                        Script = keep
                            ? "Disconnect-VMNetworkAdapter -VMNetworkAdapter " + NicRef(nic)
                            : "Remove-VMNetworkAdapter -VMNetworkAdapter " + NicRef(nic)
                    });
                    mine.Remove(nic);
                }
            }

            foreach (var pair in d.Containers)
            {
                var nic = s.Nics.FirstOrDefault(n => n.Id == pair.Key);
                if (nic != null && nic.Spoofing != pair.Value && !d.RemoveNics.Contains(nic.Id)) AddContainerSteps(s, nic, pair.Value, steps);
            }

            foreach (var id in d.DeleteNets)
            {
                var n = s.Nets.FirstOrDefault(x => x.Id == id);
                if (n == null) continue;
                if (n.Kind == NetKind.Nat)
                    steps.Add(new NetStep { Kind = StepKind.HcnDelete, Title = "Supprimer le réseau " + n.Name, Net = id });
                else
                    steps.Add(new NetStep { Kind = StepKind.Script, Title = "Supprimer le réseau " + n.Name, Net = id, Script = "Remove-VMSwitch -VMSwitch (Get-VMSwitch -Id '" + id + "') -Force" });
            }
            return steps;
        }

        /// <summary>Nom du réseau macvlan : dérivé de l'identifiant, jamais du nom libre, pour rester sûr dans une commande distante.</summary>
        private static string ContainerNetName(Guid net) => ContainerNet + net.ToString("N").Substring(0, 8);

        // Chaque VM reçoit sa tranche : deux moteurs Docker sur une même plage distribueraient les mêmes adresses à leurs conteneurs.
        internal static string ContainerRange(Cidr c, int slot) => new Cidr(c.Addr + 192 + (uint)slot % 8 * 8, 29).ToString();

        public static string MacvlanCommand(NetSnapshot s, VmNic nic, string iface)
        {
            var net = s.Nets.First(n => n.Id == nic.Switch);
            var c = net.Subnet.Value;
            var slot = s.Nics.Where(n => n.Switch == nic.Switch).OrderBy(n => n.Mac).ToList().IndexOf(nic);
            return "docker network create -d macvlan --subnet=" + c + " --gateway=" + c.Gateway + " --ip-range=" + ContainerRange(c, slot) + " -o parent=" + iface + " " + ContainerNetName(net.Id);
        }

        private static void AddContainerSteps(NetSnapshot s, VmNic nic, bool on, List<NetStep> steps)
        {
            var vm = s.Vms.First(v => v.Id == nic.Vm);
            var net = s.Nets.FirstOrDefault(n => n.Id == nic.Switch);
            if (net?.Subnet != null)
            {
                var guest = s.Guest(vm.Id);
                string iface = null;
                var readable = guest?.Read == true && guest.Links.TryGetValue(VmNet.NormalizeMac(nic.Mac), out iface) && nic.Ip != null;
                var command = on ? MacvlanCommand(s, nic, readable ? iface : "eth1") : "docker network rm " + ContainerNetName(net.Id);
                steps.Add(new NetStep
                {
                    Kind = readable ? StepKind.Ssh : StepKind.Manual,
                    Vm = vm.Id,
                    Title = (on ? "Créer dans " : "Retirer de ") + vm.Name + " le réseau Docker " + ContainerNetName(net.Id),
                    Script = command
                });
            }

            // En dernier : à l'activation, Hyper-V oublie sur quel port se trouve la VM jusqu'à sa prochaine trame sortante, SSH décrocherait.
            steps.Add(new NetStep
            {
                Kind = StepKind.Script,
                Vm = vm.Id,
                Title = (on ? "Autoriser les adresses MAC des conteneurs sur " : "Interdire les adresses MAC étrangères sur ") + vm.Name,
                Script = "Set-VMNetworkAdapter -VMNetworkAdapter " + NicRef(nic) + " -MacAddressSpoofing " + (on ? "On" : "Off")
            });
        }

        /// <summary>Fiche à saisir dans chaque VM d'un réseau sans DHCP. L'adresse dépend de l'ordre alphabétique, stable tant que la liste ne change pas.</summary>
        public static string AddressSheet(NetSnapshot s, NetDraft d, NetInfo net)
        {
            if (!(net.Subnet is Cidr c)) return "";
            var vms = Links(s, d).Where(l => l.Net == net.Id && !l.Removing).Select(l => s.Vms.FirstOrDefault(v => v.Id == l.Vm)?.Name)
                .Where(n => n != null).Distinct().OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList();
            var b = new StringBuilder();
            b.AppendLine("Réseau " + net.Name + " : " + c);
            for (var i = 0; i < vms.Count; i++)
            {
                var ip = c.Host((uint)i + 10);
                b.AppendLine();
                b.AppendLine(vms[i] + " : " + ip);
                b.AppendLine("  Linux   : sudo ip addr add " + ip + "/" + c.Bits + " dev eth0 && sudo ip link set eth0 up");
                b.AppendLine("  Windows : New-NetIPAddress -InterfaceAlias Ethernet -IPAddress " + ip + " -PrefixLength " + c.Bits);
            }
            return b.ToString();
        }
    }
}

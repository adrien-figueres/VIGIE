using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

namespace Vigie.Core.Virt
{
    /// <summary>
    /// Simple : chaque réseau est isolé des autres, comme une zone Simple de Proxmox. Vlan : chaque réseau porte un numéro de VLAN choisi,
    /// celui qu'il aura sur un vrai commutateur ou sur le pont vmbr0 d'un nœud Proxmox. Sur Hyper-V, les deux reposent sur un commutateur
    /// privé dont les réseaux sont séparés par VLAN.
    /// </summary>
    public enum SdnZoneType { Simple, Vlan }

    public sealed class SdnSubnet
    {
        public string Cidr { get; set; }
        public string Gateway { get; set; }
        public bool Snat { get; set; } = true;
        public bool Dhcp { get; set; } = true;
        public string DhcpStart { get; set; }
        public string DhcpEnd { get; set; }
    }

    public sealed class SdnVnet
    {
        /// <summary>Identifiant au format de Proxmox : une lettre puis lettres et chiffres, huit signes au plus.</summary>
        public string Id { get; set; }
        public string Alias { get; set; }
        public int Tag { get; set; }
        public List<SdnSubnet> Subnets { get; set; } = new List<SdnSubnet>();

        /// <summary>Interface du routeur : dérivée du numéro, jamais du nom libre.</summary>
        [ScriptIgnore] public string Iface => "sdn" + Tag.ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>Enregistrement DNS fixe : un nom de la zone vers une adresse.</summary>
    public sealed class SdnRecord
    {
        public string Name { get; set; }
        public string Ip { get; set; }
    }

    /// <summary>Carte d'une VM connue du DHCP : son nom dans le DNS, et son adresse si elle est réservée.</summary>
    public sealed class SdnHost
    {
        public string Mac { get; set; }
        public string Name { get; set; }
        public string Ip { get; set; }
    }

    public sealed class SdnZone
    {
        public string Id { get; set; }
        public string Type { get; set; } = nameof(SdnZoneType.Simple);
        public string Domain { get; set; } = "lab.local";

        /// <summary>Serveurs DNS de l'extérieur, séparés par des virgules. Vide : la passerelle du réseau de sortie.</summary>
        public string Upstream { get; set; } = "";

        /// <summary>Les réseaux ne se parlent pas entre eux : seule la sortie vers Internet reste ouverte.</summary>
        public bool Isolate { get; set; }

        /// <summary>Commutateur privé de la zone, créé par Vigie.</summary>
        public string Switch { get; set; }

        /// <summary>Réseau de sortie du routeur : Default Switch, réseau NAT de Vigie ou pont.</summary>
        public string Uplink { get; set; }

        /// <summary>VM routeur, DNS et DHCP de la zone.</summary>
        public string Router { get; set; }

        /// <summary>Adresse MAC fixe de la carte du routeur sur la zone, posée par Vigie.</summary>
        public string RouterMac { get; set; }

        /// <summary>Configuration envoyée au routeur, pour signaler qu'un changement attend d'être appliqué.</summary>
        public string Applied { get; set; }

        public List<SdnVnet> Vnets { get; set; } = new List<SdnVnet>();
        public List<SdnRecord> Records { get; set; } = new List<SdnRecord>();
        public List<SdnHost> Hosts { get; set; } = new List<SdnHost>();

        [ScriptIgnore] public SdnZoneType Kind => Type == nameof(SdnZoneType.Vlan) ? SdnZoneType.Vlan : SdnZoneType.Simple;
        [ScriptIgnore] public Guid? SwitchId => Guid.TryParse(Switch, out var g) ? g : (Guid?)null;
        [ScriptIgnore] public Guid? UplinkId => Guid.TryParse(Uplink, out var g) ? g : (Guid?)null;
        [ScriptIgnore] public Guid? RouterId => Guid.TryParse(Router, out var g) ? g : (Guid?)null;
        [ScriptIgnore] public string SwitchName => "SDN " + Id;
    }

    public sealed class SdnStore
    {
        public List<SdnZone> Zones { get; set; } = new List<SdnZone>();
    }

    /// <summary>Bail DHCP lu sur le routeur : seulement affiché, jamais repris dans un script.</summary>
    public sealed class SdnLease
    {
        public string Mac, Ip, Name;
        public DateTime? Until;
    }

    /// <summary>Carte d'une VM posée sur le commutateur d'une zone, et le réseau que désigne son VLAN.</summary>
    public sealed class SdnMember
    {
        public VmInfo Vm;
        public VmNic Nic;
        public SdnVnet Vnet;
        public bool Router;
    }

    /// <summary>
    /// Réseaux définis par logiciel, à la manière de Proxmox : zones, réseaux (VNet) et sous-réseaux, servis par une VM routeur qui fait
    /// passerelle, DHCP et DNS (dnsmasq) pour les VM rattachées. Logique pure : contrôle, configuration du routeur, scripts Hyper-V et export
    /// vers un vrai Proxmox. Rien n'est lu sur le système ici.
    /// </summary>
    public static class Sdn
    {
        public const string LeaseFile = "/var/lib/misc/dnsmasq.leases";
        public const string DoneMark = "VIGIE_SDN_OK";
        public const int FirstTag = 101;

        private static readonly Regex IdRx = new Regex(@"^[a-z][a-z0-9]{1,7}\z", RegexOptions.Compiled);
        private static readonly Regex LabelRx = new Regex(@"^[a-z0-9]([a-z0-9-]{0,61}[a-z0-9])?\z", RegexOptions.Compiled);
        private static readonly Regex AliasRx = new Regex(@"^[A-Za-z0-9 ._()\-]{0,40}\z", RegexOptions.Compiled);
        private static readonly Regex MacRx = new Regex(@"^[0-9A-F]{12}\z", RegexOptions.Compiled);
        private static readonly string[] Reserved = { "local", "localhost", "wpad", "isatap" };

        // ---------- Enregistrement ----------

        private static string FilePath => Path.Combine(Settings.DataDir, "reseaux-sdn.json");

        private static SdnStore _store;

        /// <summary>Lu au premier besoin seulement : les fonctions de contrôle et de configuration restent pures, testables hors de l'application.</summary>
        public static SdnStore Store => _store ??= Load();

        private static SdnStore Load()
        {
            try
            {
                if (!File.Exists(FilePath))
                {
                    return new SdnStore();
                }
                var s = Json.Read<SdnStore>(File.ReadAllText(FilePath)) ?? new SdnStore();
                // Le fichier est relu comme une saisie : ce qu'il décrit part ensuite dans des scripts.
                s.Zones = (s.Zones ?? new List<SdnZone>()).Where(z => z != null && Check(z, new List<SdnZone>()) == null).ToList();
                return s;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is ArgumentException || ex is InvalidOperationException)
            {
                return new SdnStore();
            }
        }

        public static void Save()
        {
            if (!Settings.Writable)
            {
                return;
            }
            try
            {
                Directory.CreateDirectory(Settings.DataDir);
                File.WriteAllText(FilePath, Json.Write(Store));
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                Journal.Note("Réseaux SDN non enregistrés", ex.Message, JournalLevel.Warning);
            }
        }

        /// <summary>Copie indépendante, pour éditer une zone sans toucher à celle enregistrée avant validation.</summary>
        public static SdnZone Clone(SdnZone z) => Json.Read<SdnZone>(Json.Write(z));

        // ---------- Contrôle ----------

        public static bool IsValidId(string s) => s != null && IdRx.IsMatch(s);
        public static bool IsValidLabel(string s) => s != null && LabelRx.IsMatch(s) && !Reserved.Contains(s);
        public static bool IsValidAlias(string s) => s == null || AliasRx.IsMatch(s);
        // Même règle que VmNet.NormalizeMac, sans charger VmNet, dont l'initialisation lit le disque.
        public static string NormalizeMac(string mac) => Regex.Replace(mac ?? "", "[^0-9A-Fa-f]", "").ToUpperInvariant();
        public static bool IsValidMac(string mac) => MacRx.IsMatch(NormalizeMac(mac)) && NormalizeMac(mac).Length == 12 && NormalizeMac(mac) != "000000000000";

        /// <summary>Nom de domaine : deux étiquettes au moins, minuscules. Un vrai domaine public masquerait ses sites pour les VM.</summary>
        public static bool IsValidDomain(string s)
        {
            if (string.IsNullOrEmpty(s) || s.Length > 120)
            {
                return false;
            }
            var parts = s.Split('.');
            return parts.Length >= 2 && parts.All(p => LabelRx.IsMatch(p)) && !parts.Last().All(char.IsDigit);
        }

        public static List<uint> UpstreamIps(SdnZone z)
        {
            var list = new List<uint>();
            foreach (var p in (z.Upstream ?? "").Split(new[] { ',', ' ', ';' }, StringSplitOptions.RemoveEmptyEntries))
            {
                if (Cidr.TryParseIp(p.Trim(), out var ip))
                {
                    list.Add(ip);
                }
            }
            return list;
        }

        private static bool Ip(string s, out uint v) => Cidr.TryParseIp(s, out v);

        /// <summary>Passerelle effective : celle saisie, sinon la première adresse.</summary>
        public static uint GatewayOf(SdnSubnet s, Cidr c) => Ip(s.Gateway, out var g) ? g : c.Addr + 1;

        /// <summary>Plage DHCP effective : celle saisie, sinon de .100 à .199 (ou la moitié haute d'une petite plage).</summary>
        public static (uint Start, uint End) RangeOf(SdnSubnet s, Cidr c)
        {
            if (Ip(s.DhcpStart, out var a) && Ip(s.DhcpEnd, out var b))
            {
                return (a, b);
            }
            var size = 1u << (32 - c.Bits);
            return size >= 256 ? (c.Addr + 100, c.Addr + 199) : (c.Addr + size / 2, c.Addr + size - 2);
        }

        /// <summary>Raison de refuser une zone, ou null. Tout ce qui entrera dans un script ou un fichier passe par ici.</summary>
        public static string Check(SdnZone z, IEnumerable<SdnZone> others)
        {
            if (!IsValidId(z.Id))
            {
                return "Identifiant de zone refusé : une lettre minuscule puis lettres et chiffres, 2 à 8 signes (règle de Proxmox).";
            }
            if (others.Any(o => o != z && o.Id == z.Id))
            {
                return "Une zone porte déjà l'identifiant " + z.Id + ".";
            }
            if (z.Type != nameof(SdnZoneType.Simple) && z.Type != nameof(SdnZoneType.Vlan))
            {
                return "Type de zone inconnu.";
            }
            if (!IsValidDomain(z.Domain))
            {
                return "Domaine refusé : minuscules, chiffres et tirets, au moins deux parties, par exemple lab.local.";
            }
            var up = (z.Upstream ?? "").Split(new[] { ',', ' ', ';' }, StringSplitOptions.RemoveEmptyEntries);
            if (up.Length > 3 || up.Any(p => !Ip(p.Trim(), out _)))
            {
                return "DNS extérieurs : trois adresses IPv4 au plus, séparées par des virgules.";
            }
            if (z.Switch != null && !Guid.TryParse(z.Switch, out _) || z.Uplink != null && !Guid.TryParse(z.Uplink, out _) || z.Router != null && !Guid.TryParse(z.Router, out _))
            {
                return "Identifiant Hyper-V illisible.";
            }
            if (z.RouterMac != null && !IsValidMac(z.RouterMac))
            {
                return "Adresse MAC du routeur illisible.";
            }
            z.Vnets ??= new List<SdnVnet>();
            z.Records ??= new List<SdnRecord>();
            z.Hosts ??= new List<SdnHost>();
            if (z.Vnets.Count > 64)
            {
                return "64 réseaux au plus par zone.";
            }

            var all = others.Where(o => o != z).SelectMany(o => o.Vnets ?? new List<SdnVnet>()).ToList();
            var ranges = new List<Cidr>();
            foreach (var v in z.Vnets)
            {
                if (v == null)
                {
                    return "Réseau vide.";
                }
                if (!IsValidId(v.Id))
                {
                    return "Identifiant de réseau refusé : " + v.Id + " (une lettre minuscule puis lettres et chiffres, 2 à 8 signes).";
                }
                if (v.Id == z.Id)
                {
                    return "Un réseau ne peut pas porter l'identifiant de sa zone.";
                }
                if (z.Vnets.Count(x => x.Id == v.Id) > 1 || all.Any(x => x.Id == v.Id))
                {
                    return "Identifiant de réseau déjà pris : " + v.Id + ". Proxmox les veut uniques dans tout le cluster.";
                }
                if (!IsValidAlias(v.Alias))
                {
                    return "Description de " + v.Id + " refusée : lettres sans accent, chiffres, espace, point, tiret et parenthèses, 40 signes.";
                }
                // 1 sert de VLAN natif à la carte du routeur : un réseau n'y est jamais posé.
                if (v.Tag < 2 || v.Tag > 4094)
                {
                    return "VLAN de " + v.Id + " : entre 2 et 4094.";
                }
                if (z.Vnets.Count(x => x.Tag == v.Tag) > 1)
                {
                    return "Deux réseaux de la zone portent le VLAN " + v.Tag + ".";
                }
                v.Subnets ??= new List<SdnSubnet>();
                if (v.Subnets.Count > 8)
                {
                    return v.Id + " : huit sous-réseaux au plus.";
                }
                foreach (var s in v.Subnets)
                {
                    var bad = CheckSubnet(v, s);
                    if (bad != null)
                    {
                        return bad;
                    }
                    var c = Parse(s);
                    if (ranges.Any(r => r.Overlaps(c)))
                    {
                        return c + " recouvre un autre sous-réseau de la zone.";
                    }
                    ranges.Add(c);
                }
            }
            foreach (var o in others.Where(o => o != z))
            {
                foreach (var c in Ranges(o))
                {
                    if (ranges.Any(r => r.Overlaps(c)))
                    {
                        return "Un sous-réseau recouvre " + c + ", de la zone " + o.Id + ".";
                    }
                }
            }

            if (z.Records.Count > 500 || z.Hosts.Count > 500)
            {
                return "500 noms au plus par zone.";
            }
            foreach (var r in z.Records)
            {
                if (r == null || !IsValidLabel(r.Name))
                {
                    return "Nom DNS refusé : " + r?.Name + " (minuscules, chiffres et tirets).";
                }
                if (!Ip(r.Ip, out _))
                {
                    return "Adresse de " + r.Name + " illisible.";
                }
                if (z.Records.Count(x => x.Name == r.Name) > 1)
                {
                    return "Le nom " + r.Name + " est enregistré deux fois.";
                }
            }
            foreach (var h in z.Hosts)
            {
                if (h == null || !IsValidMac(h.Mac))
                {
                    return "Adresse MAC refusée.";
                }
                h.Mac = NormalizeMac(h.Mac);
                if (!IsValidLabel(h.Name))
                {
                    return "Nom DNS refusé : " + h.Name + " (minuscules, chiffres et tirets).";
                }
                if (h.Ip != null && (!Ip(h.Ip, out var hip) || !ranges.Any(r => r.Contains(hip))))
                {
                    return h.Name + " : l'adresse réservée doit appartenir à un sous-réseau de la zone.";
                }
                if (z.Hosts.Count(x => x.Mac == h.Mac) > 1)
                {
                    return "Carte " + h.Mac + " décrite deux fois.";
                }
                if (z.Hosts.Count(x => x.Name == h.Name) > 1 || z.Records.Any(x => x.Name == h.Name))
                {
                    return "Le nom " + h.Name + " est déjà pris dans la zone.";
                }
                if (h.Ip != null && z.Hosts.Count(x => x.Ip == h.Ip) > 1)
                {
                    return h.Ip + " est réservée deux fois.";
                }
            }
            return null;
        }

        public static Cidr Parse(SdnSubnet s) => Cidr.TryParse(s.Cidr, out var c) ? c : default;

        public static IEnumerable<Cidr> Ranges(SdnZone z) => (z.Vnets ?? new List<SdnVnet>()).SelectMany(v => v.Subnets ?? new List<SdnSubnet>())
            .Select(s => Cidr.TryParse(s.Cidr, out var c) ? (Cidr?)c : null).Where(c => c != null).Select(c => c.Value);

        private static string CheckSubnet(SdnVnet v, SdnSubnet s)
        {
            if (s == null || !Cidr.TryParse(s.Cidr, out var c))
            {
                return v.Id + " : plage illisible, par exemple 10.60.1.0/24.";
            }
            if (Cidr.Format(c.Addr) != s.Cidr.Split('/')[0].Trim())
            {
                return s.Cidr + " : indiquez l'adresse du réseau, " + c + ".";
            }
            s.Cidr = c.ToString();
            if (!c.IsPrivateRange)
            {
                return c + " : seules les plages privées (10/8, 172.16/12, 192.168/16) sont acceptées, une plage publique masquerait de vrais sites.";
            }
            if (c.Bits < 16 || c.Bits > 29)
            {
                return c + " : un préfixe entre /16 et /29.";
            }
            var last = c.Addr + (1u << (32 - c.Bits)) - 1;
            if (s.Gateway != null && (!Ip(s.Gateway, out var g) || g <= c.Addr || g >= last))
            {
                return c + " : la passerelle doit être une adresse du sous-réseau.";
            }
            var gw = GatewayOf(s, c);
            if ((s.DhcpStart == null) != (s.DhcpEnd == null))
            {
                return c + " : indiquez le début et la fin de la plage DHCP.";
            }
            var (a, b) = RangeOf(s, c);
            if (a <= c.Addr || b >= last || a > b)
            {
                return c + " : plage DHCP hors du sous-réseau ou à l'envers.";
            }
            if (gw >= a && gw <= b)
            {
                return c + " : la passerelle " + Cidr.Format(gw) + " est dans la plage DHCP.";
            }
            return null;
        }

        /// <summary>Premier VLAN libre de la zone, et premier sous-réseau 10.60.x.0/24 libre partout.</summary>
        public static int FreeTag(SdnZone z)
        {
            for (var t = FirstTag; t < 4095; t++)
            {
                if (z.Vnets.All(v => v.Tag != t))
                {
                    return t;
                }
            }
            return 2;
        }

        public static Cidr FreeSubnet(IEnumerable<Cidr> taken)
        {
            var list = taken.Concat(Store.Zones.SelectMany(Ranges)).Concat(NetPlanner.DockerDefaults).ToList();
            for (uint i = 1; i < 255; i++)
            {
                var c = new Cidr(0x0A3C0000 | (i << 8), 24); // 10.60.x.0/24 : à l'écart des réseaux NAT de Vigie (10.42) et de Docker
                if (!list.Any(t => t.Overlaps(c)))
                {
                    return c;
                }
            }
            return new Cidr(0x0A3D0000, 24);
        }

        public static string FreeVnetId(SdnZone z)
        {
            var taken = new HashSet<string>(Store.Zones.Where(o => o.Id != z.Id).SelectMany(o => o.Vnets).Concat(z.Vnets).Select(v => v.Id));
            for (var i = 1; i < 1000; i++)
            {
                var id = (z.Id.Length > 4 ? z.Id.Substring(0, 4) : z.Id) + "n" + i.ToString(CultureInfo.InvariantCulture);
                if (id.Length <= 8 && !taken.Contains(id))
                {
                    return id;
                }
            }
            return "vnet" + new Random().Next(1000, 9999).ToString(CultureInfo.InvariantCulture);
        }

        /// <summary>Adresse MAC tirée au hasard dans le préfixe de Hyper-V (00:15:5D) : connue avant le démarrage, elle sert de clé au DHCP.</summary>
        public static string NewMac()
        {
            var b = new byte[3];
            using (var rng = RandomNumberGenerator.Create())
            {
                rng.GetBytes(b);
            }
            return "00155D" + BitConverter.ToString(b).Replace("-", "");
        }

        public static string ColonMac(string mac)
        {
            var m = NormalizeMac(mac).ToLowerInvariant();
            return string.Join(":", Enumerable.Range(0, 6).Select(i => m.Substring(i * 2, 2)));
        }

        // ---------- État lu ----------

        /// <summary>Cartes posées sur le commutateur de la zone. Le VLAN d'accès désigne le réseau ; celle du routeur est en mode trunk.</summary>
        public static List<SdnMember> Members(SdnZone z, NetSnapshot s)
        {
            var list = new List<SdnMember>();
            if (z.SwitchId is not Guid sw)
            {
                return list;
            }
            foreach (var nic in s.Nics.Where(n => n.Switch == sw))
            {
                var vm = s.Vms.FirstOrDefault(v => v.Id == nic.Vm);
                if (vm == null)
                {
                    continue;
                }
                var router = z.RouterId == vm.Id;
                list.Add(new SdnMember { Vm = vm, Nic = nic, Router = router, Vnet = router ? null : z.Vnets.FirstOrDefault(v => v.Tag == nic.Vlan) });
            }
            return list;
        }

        /// <summary>Nom DNS d'une carte : celui choisi, sinon le nom de la VM, suffixé si elle a plusieurs cartes dans la zone.</summary>
        public static string HostName(SdnZone z, SdnMember m, List<SdnMember> all)
        {
            var known = z.Hosts.FirstOrDefault(h => h.Mac == NormalizeMac(m.Nic.Mac));
            if (known != null)
            {
                return known.Name;
            }
            var name = CloudSeed.HostName(m.Vm.Name);
            var mine = all.Where(x => x.Vm.Id == m.Vm.Id && !x.Router).OrderBy(x => x.Nic.Mac).ToList();
            if (mine.Count > 1)
            {
                name = name + "-" + (mine.IndexOf(m) + 1).ToString(CultureInfo.InvariantCulture);
            }
            return IsValidLabel(name) ? name : "vm-" + NormalizeMac(m.Nic.Mac).Substring(6).ToLowerInvariant();
        }

        // ---------- Analyse ----------

        public static List<Finding> Analyze(SdnZone z, NetSnapshot s)
        {
            var found = new List<Finding>();
            var subject = "zone:" + z.Id;
            var ranges = Ranges(z).ToList();
            var router = z.RouterId is Guid r ? s.Vms.FirstOrDefault(v => v.Id == r) : null;
            var members = Members(z, s);

            if (z.Vnets.Count == 0)
            {
                found.Add(new Finding { Level = FindingLevel.Info, Title = "Aucun réseau", Text = "Ajoutez un réseau (VNet) et son sous-réseau : le routeur y sera la passerelle, le DHCP et le DNS.", Subject = subject });
            }
            foreach (var v in z.Vnets.Where(v => v.Subnets.Count == 0))
            {
                found.Add(new Finding { Level = FindingLevel.Warn, Title = v.Id + " : aucun sous-réseau", Text = "Sans plage, le routeur ne donne ni adresse ni nom aux VM de ce réseau.", Subject = "vnet:" + v.Id });
            }

            foreach (var c in ranges)
            {
                if (s.HostSubnets.Any(h => h.Overlaps(c)))
                {
                    found.Add(new Finding { Level = FindingLevel.Block, Title = c + " : plage de l'hôte", Text = "Ce poste utilise déjà cette plage : la sortie du routeur ne saurait plus où envoyer les réponses.", Subject = subject });
                }
                foreach (var n in s.Nets.Where(n => n.Subnet is Cidr x && x.Overlaps(c)))
                {
                    found.Add(new Finding { Level = FindingLevel.Block, Title = c + " recouvre " + n.Name, Text = "Le routeur sort par un réseau de la même plage : choisissez-en une autre.", Subject = subject });
                }
                if (NetPlanner.DockerDefaults.Any(d => d.Overlaps(c)))
                {
                    found.Add(new Finding { Level = FindingLevel.Warn, Title = c + " : plage de Docker", Text = "Une VM qui fait tourner Docker enverrait ce réseau vers ses conteneurs.", Subject = subject });
                }
            }

            if (z.UplinkId is Guid up && s.Nets.All(n => n.Id != up))
            {
                found.Add(new Finding { Level = FindingLevel.Warn, Title = "Réseau de sortie introuvable", Text = "Le réseau par lequel le routeur rejoint Internet n'existe plus. Un réseau NAT de Vigie se recrée à l'ouverture de l'onglet Réseau des VM.", Subject = subject });
            }
            if (z.Uplink == null)
            {
                found.Add(new Finding { Level = FindingLevel.Info, Title = "Choisissez la sortie", Text = "Le routeur rejoint Internet par un réseau de l'hôte, le Default Switch en général. Vigie le pilote aussi par là.", Subject = subject });
            }

            if (z.Router == null)
            {
                found.Add(new Finding { Level = FindingLevel.Info, Title = "Pas encore de VM DNS", Text = "Créez la VM routeur : une Debian 13 minimale (1 vCPU, 1 Go) avec dnsmasq et nftables, réglée par Vigie.", Subject = subject });
            }
            else if (router == null)
            {
                found.Add(new Finding { Level = FindingLevel.Block, Title = "VM routeur introuvable", Text = "La VM DNS de la zone a été supprimée. Recréez-la : la configuration de la zone est gardée.", Subject = subject });
            }
            else
            {
                if (!router.Running)
                {
                    found.Add(new Finding { Level = FindingLevel.Warn, Title = router.Name + " arrêtée", Text = "Sans elle, les VM de la zone n'ont ni adresse, ni nom, ni Internet.", Subject = "vm:" + router.Id });
                }
                if (members.All(m => !m.Router))
                {
                    found.Add(new Finding { Level = FindingLevel.Warn, Title = router.Name + " : pas de carte sur la zone", Text = "Appliquer lui ajoute sa carte en mode trunk.", Subject = "vm:" + router.Id });
                }
                if (members.Any(m => m.Router && m.Nic.Vlan != 0))
                {
                    found.Add(new Finding { Level = FindingLevel.Warn, Title = router.Name + " : carte en VLAN d'accès", Text = "La carte du routeur doit être en mode trunk pour servir tous les réseaux. Appliquer la remet en place.", Subject = "vm:" + router.Id });
                }
                if (z.Applied != RouterConfigKey(z, members))
                {
                    found.Add(new Finding { Level = FindingLevel.Info, Title = "Changements à envoyer au routeur", Text = "La configuration de dnsmasq et du pare-feu du routeur ne suit pas encore la zone : Appliquer la renvoie par SSH.", Subject = subject });
                }
            }

            foreach (var m in members.Where(m => !m.Router))
            {
                if (m.Vnet == null)
                {
                    found.Add(new Finding
                    {
                        Level = FindingLevel.Warn,
                        Title = m.Vm.Name + " : hors réseau",
                        Text = m.Nic.Vlan == 0 ? "Sa carte est sur le commutateur de la zone sans VLAN : aucun réseau ne la sert. Rattachez-la à un réseau." : "Aucun réseau de la zone ne porte le VLAN " + m.Nic.Vlan + ".",
                        Subject = "vm:" + m.Vm.Id
                    });
                }
                if (m.Nic.Spoofing)
                {
                    found.Add(new Finding { Level = FindingLevel.Info, Title = m.Vm.Name + " : usurpation MAC autorisée", Text = "Cette carte peut se faire passer pour une autre machine de la zone.", Subject = "vm:" + m.Vm.Id });
                }
            }

            foreach (var h in z.Hosts.Where(h => h.Ip != null))
            {
                if (Ip(h.Ip, out var hip))
                {
                    foreach (var v in z.Vnets)
                    {
                        foreach (var sub in v.Subnets.Where(x => Parse(x).Contains(hip)))
                        {
                            var (a, b) = RangeOf(sub, Parse(sub));
                            if (hip == GatewayOf(sub, Parse(sub)))
                            {
                                found.Add(new Finding { Level = FindingLevel.Block, Title = h.Name + " : adresse du routeur", Text = h.Ip + " est la passerelle de " + v.Id + ".", Subject = subject });
                            }
                            else if (hip >= a && hip <= b)
                            {
                                found.Add(new Finding { Level = FindingLevel.Info, Title = h.Name + " : réservée dans la plage DHCP", Text = "dnsmasq ne la donnera qu'à cette carte, mais une réservation hors plage reste plus lisible.", Subject = subject });
                            }
                        }
                    }
                }
            }

            foreach (var rec in z.Records)
            {
                if (Ip(rec.Ip, out var rip) && !ranges.Any(c => c.Contains(rip)))
                {
                    found.Add(new Finding { Level = FindingLevel.Info, Title = rec.Name + "." + z.Domain + " hors de la zone", Text = rec.Ip + " n'appartient à aucun sous-réseau : le nom sera résolu, l'adresse joignable seulement si le routeur sait y aller.", Subject = subject });
                }
            }

            return found;
        }

        // ---------- Routeur ----------

        /// <summary>Empreinte de ce qui part vers le routeur : différente, la configuration doit être renvoyée.</summary>
        public static string RouterConfigKey(SdnZone z, List<SdnMember> members)
        {
            var text = DnsmasqConf(z, members) + "\n" + NftConf(z) + "\n" + string.Join(",", z.Vnets.Select(v => v.Iface + ":" + string.Join(";", v.Subnets.Select(x => x.Cidr + "@" + Cidr.Format(GatewayOf(x, Parse(x)))))));
            using var sha = SHA256.Create();
            return Convert.ToBase64String(sha.ComputeHash(Encoding.UTF8.GetBytes(text))).Substring(0, 22);
        }

        /// <summary>Configuration de dnsmasq : DNS de la zone, DHCP de chaque sous-réseau, réservations et noms fixes. Valeurs déjà contrôlées.</summary>
        public static string DnsmasqConf(SdnZone z, List<SdnMember> members)
        {
            var b = new StringBuilder();
            b.Append("# Écrit par Vigie pour la zone ").Append(z.Id).Append(" : toute modification sera remplacée.\n");
            b.Append("domain-needed\nbogus-priv\nno-resolv\nno-poll\nbind-dynamic\nexpand-hosts\ndhcp-authoritative\n");
            b.Append("local=/").Append(z.Domain).Append("/\n");
            b.Append("domain=").Append(z.Domain).Append('\n');
            var up = UpstreamIps(z);
            if (up.Count > 0)
            {
                foreach (var ip in up)
                {
                    b.Append("server=").Append(Cidr.Format(ip)).Append('\n');
                }
            }
            else
            {
                b.Append("conf-file=/etc/vigie-sdn/upstream.conf\n");
            }
            b.Append("dhcp-option=option:domain-search,").Append(z.Domain).Append('\n');
            foreach (var v in z.Vnets.OrderBy(v => v.Tag))
            {
                if (v.Subnets.Count == 0)
                {
                    continue;
                }
                b.Append("interface=").Append(v.Iface).Append('\n');
                foreach (var s in v.Subnets)
                {
                    var c = Parse(s);
                    var gw = Cidr.Format(GatewayOf(s, c));
                    var mask = Cidr.Format(c.Bits == 0 ? 0 : uint.MaxValue << (32 - c.Bits));
                    var tag = v.Iface + "-" + v.Subnets.IndexOf(s).ToString(CultureInfo.InvariantCulture);
                    var (a, e) = RangeOf(s, c);
                    // Sans DHCP, la plage reste déclarée en statique : les réservations y sont servies, rien d'autre.
                    b.Append("dhcp-range=set:").Append(tag).Append(',').Append(s.Dhcp ? Cidr.Format(a) + "," + Cidr.Format(e) : Cidr.Format(c.Addr) + ",static")
                        .Append(',').Append(mask).Append(",12h\n");
                    b.Append("dhcp-option=tag:").Append(tag).Append(",option:router,").Append(gw).Append('\n');
                    b.Append("dhcp-option=tag:").Append(tag).Append(",option:dns-server,").Append(gw).Append('\n');
                }
            }
            b.Append("host-record=dns.").Append(z.Domain).Append(",dns");
            var first = z.Vnets.OrderBy(v => v.Tag).SelectMany(v => v.Subnets).FirstOrDefault();
            b.Append(first != null ? "," + Cidr.Format(GatewayOf(first, Parse(first))) + "\n" : ",127.0.0.1\n");

            // Chaque carte rattachée est connue par son adresse MAC : son nom entre dans le DNS même si l'invité ne l'annonce pas.
            var named = new HashSet<string>();
            foreach (var m in members.Where(m => !m.Router && m.Vnet != null).OrderBy(m => m.Nic.Mac))
            {
                var mac = NormalizeMac(m.Nic.Mac);
                if (!IsValidMac(mac))
                {
                    continue;
                }
                var name = HostName(z, m, members);
                if (!named.Add(name))
                {
                    continue;
                }
                var ip = z.Hosts.FirstOrDefault(h => h.Mac == mac)?.Ip;
                b.Append("dhcp-host=").Append(ColonMac(mac)).Append(',').Append(name).Append(ip != null ? "," + ip : "").Append('\n');
            }
            foreach (var h in z.Hosts.Where(h => !named.Contains(h.Name)).OrderBy(h => h.Mac))
            {
                b.Append("dhcp-host=").Append(ColonMac(h.Mac)).Append(',').Append(h.Name).Append(h.Ip != null ? "," + h.Ip : "").Append('\n');
            }
            foreach (var r in z.Records.OrderBy(r => r.Name))
            {
                b.Append("host-record=").Append(r.Name).Append('.').Append(z.Domain).Append(',').Append(r.Name).Append(',').Append(r.Ip).Append('\n');
            }
            return b.ToString();
        }

        /// <summary>Pare-feu du routeur : sortie masquée pour les sous-réseaux SNAT, réseaux isolés entre eux si demandé, rien d'entrant par la sortie.</summary>
        public static string NftConf(SdnZone z)
        {
            var snat = z.Vnets.SelectMany(v => v.Subnets).Where(s => s.Snat).Select(s => Parse(s).ToString()).ToList();
            var ifaces = z.Vnets.Where(v => v.Subnets.Count > 0).Select(v => "\"" + v.Iface + "\"").ToList();
            var b = new StringBuilder();
            b.Append("# Écrit par Vigie pour la zone ").Append(z.Id).Append('\n');
            b.Append("table inet vigie_sdn\ndelete table inet vigie_sdn\n");
            b.Append("table inet vigie_sdn {\n");
            b.Append("  chain input {\n    type filter hook input priority 0; policy accept;\n");
            // Le routeur ne sert DHCP et DNS que sur la zone : jamais au réseau de l'hôte.
            b.Append("    iifname \"@UP@\" udp dport { 53, 67 } drop\n    iifname \"@UP@\" tcp dport 53 drop\n  }\n");
            b.Append("  chain forward {\n    type filter hook forward priority 0; policy drop;\n");
            b.Append("    ct state established,related accept\n    ct state invalid drop\n");
            if (snat.Count > 0 && ifaces.Count > 0)
            {
                b.Append("    iifname { ").Append(string.Join(", ", ifaces)).Append(" } oifname \"@UP@\" ip saddr { ").Append(string.Join(", ", snat)).Append(" } accept\n");
            }
            if (!z.Isolate && ifaces.Count > 1)
            {
                b.Append("    iifname { ").Append(string.Join(", ", ifaces)).Append(" } oifname { ").Append(string.Join(", ", ifaces)).Append(" } accept\n");
            }
            b.Append("  }\n");
            b.Append("  chain postrouting {\n    type nat hook postrouting priority 100; policy accept;\n");
            if (snat.Count > 0)
            {
                b.Append("    oifname \"@UP@\" ip saddr { ").Append(string.Join(", ", snat)).Append(" } masquerade\n");
            }
            b.Append("  }\n}\n");
            return b.ToString();
        }

        /// <summary>
        /// Script root du routeur. Les cartes sont retrouvées par leur adresse MAC, connue de Hyper-V : le nom que leur donne l'invité
        /// n'est jamais deviné. La sortie, qui porte SSH, n'est jamais reconfigurée : une erreur ne coupe pas Vigie du routeur.
        /// </summary>
        public static string RouterScript(SdnZone z, List<SdnMember> members, string uplinkMac, string lanMac)
        {
            if (!IsValidMac(uplinkMac) || !IsValidMac(lanMac))
            {
                throw new ArgumentException("Adresse MAC refusée.");
            }
            var vnets = z.Vnets.Where(v => v.Subnets.Count > 0).OrderBy(v => v.Tag).ToList();
            var b = new StringBuilder();
            b.Append("set -e\nexport DEBIAN_FRONTEND=noninteractive\numask 022\n");
            // Seules les cartes matérielles comptent : une interface VLAN porte la même adresse MAC que sa carte.
            b.Append("find_mac() { for i in /sys/class/net/*; do [ -e $i/device ] || continue; [ \"$(cat $i/address 2>/dev/null)\" = \"$1\" ] && basename $i && return 0; done; return 1; }\n");
            b.Append("UP=$(find_mac ").Append(ColonMac(uplinkMac)).Append(") || { echo 'Carte de sortie introuvable.'; exit 3; }\n");
            b.Append("LAN=$(find_mac ").Append(ColonMac(lanMac)).Append(") || { echo 'Carte de la zone introuvable : redémarrez le routeur.'; exit 4; }\n");
            b.Append("case \"$UP$LAN\" in *[!A-Za-z0-9_.-]*) echo 'Nom de carte inattendu.'; exit 5;; esac\n");
            b.Append("echo \"::vigie-step 1\"\n");
            b.Append("if ! command -v dnsmasq >/dev/null 2>&1 || ! command -v nft >/dev/null 2>&1; then\n");
            b.Append("  apt-get update -q\n  apt-get install -y -q --no-install-recommends dnsmasq nftables\nfi\n");
            b.Append("echo \"::vigie-step 2\"\n");
            b.Append("mkdir -p /etc/systemd/network /etc/vigie-sdn /etc/dnsmasq.d\n");
            b.Append("rm -f /etc/systemd/network/*-vigie-zone-*\n");
            Heredoc(b, "/etc/systemd/network/50-vigie-zone-lan.network",
                // Type=ether : les interfaces VLAN héritent de l'adresse MAC de leur carte et seraient prises par cette règle.
                "[Match]\nMACAddress=" + ColonMac(lanMac) + "\nType=ether\n\n[Link]\nRequiredForOnline=no\n\n[Network]\nLinkLocalAddressing=no\nIPv6AcceptRA=no\nConfigureWithoutCarrier=yes\n"
                + string.Concat(vnets.Select(v => "VLAN=" + v.Iface + "\n")));
            foreach (var v in vnets)
            {
                Heredoc(b, "/etc/systemd/network/40-vigie-zone-" + v.Iface + ".netdev", "[NetDev]\nName=" + v.Iface + "\nKind=vlan\n\n[VLAN]\nId=" + v.Tag + "\n");
                Heredoc(b, "/etc/systemd/network/40-vigie-zone-" + v.Iface + ".network", "[Match]\nName=" + v.Iface + "\n\n[Link]\nRequiredForOnline=no\n\n[Network]\nLinkLocalAddressing=no\nIPv6AcceptRA=no\nConfigureWithoutCarrier=yes\n"
                    + string.Concat(v.Subnets.Select(s => "Address=" + Cidr.Format(GatewayOf(s, Parse(s))) + "/" + Parse(s).Bits + "\n")));
            }
            Heredoc(b, "/etc/sysctl.d/90-vigie-sdn.conf", "net.ipv4.ip_forward=1\n");
            Heredoc(b, "/etc/vigie-sdn/nft.conf", NftConf(z));
            b.Append("sed -i \"s/@UP@/$UP/g\" /etc/vigie-sdn/nft.conf\n");
            Heredoc(b, "/etc/systemd/system/vigie-sdn.service",
                "[Unit]\nDescription=Pare-feu et NAT de la zone SDN (Vigie)\nAfter=network-pre.target\nBefore=network.target\n\n[Service]\nType=oneshot\nRemainAfterExit=yes\nExecStart=/usr/sbin/nft -f /etc/vigie-sdn/nft.conf\n\n[Install]\nWantedBy=multi-user.target\n");
            Heredoc(b, "/etc/dnsmasq.d/vigie-sdn.conf", DnsmasqConf(z, members));
            // DNS extérieur par défaut : la passerelle de la sortie, relue à chaque envoi car le DHCP de l'hôte peut la changer.
            b.Append("GW=$(ip -4 route show default dev \"$UP\" | awk '{print $3; exit}')\n");
            b.Append("case \"$GW\" in ''|*[!0-9.]*) GW=1.1.1.1;; esac\n");
            b.Append("echo \"server=$GW\" > /etc/vigie-sdn/upstream.conf\n");
            b.Append("echo \"::vigie-step 3\"\n");
            b.Append("sysctl -q -p /etc/sysctl.d/90-vigie-sdn.conf\n");
            b.Append("systemctl daemon-reload\nsystemctl enable -q systemd-networkd vigie-sdn dnsmasq\n");
            // Rechargement ciblé : un redémarrage de systemd-networkd pourrait reprendre la carte de sortie, qui porte la session SSH.
            b.Append("systemctl start systemd-networkd\nnetworkctl reload\n");
            // reload crée les VLAN nouveaux sans retirer les anciens : ceux qu'aucun fichier ne décrit plus disparaissent ici.
            b.Append("for d in /sys/class/net/sdn*; do [ -e \"$d\" ] || continue; n=$(basename \"$d\"); [ -f /etc/systemd/network/40-vigie-zone-$n.netdev ] || ip link delete \"$n\"; done\n");
            b.Append("networkctl reconfigure \"$LAN\"\n");
            b.Append("for i in $(seq 1 20); do ok=1; for v in ").Append(vnets.Count == 0 ? "" : string.Join(" ", vnets.Select(v => v.Iface)))
                .Append("; do ip link show \"$v\" >/dev/null 2>&1 || ok=0; done; [ $ok = 1 ] && break; sleep 1; done\n");
            b.Append("systemctl restart vigie-sdn\n");
            // Debian et Ubuntu chargent /etc/dnsmasq.d d'office (/etc/default/dnsmasq) : le fichier de Vigie se contrôle seul.
            b.Append("dnsmasq --test -C /etc/dnsmasq.d/vigie-sdn.conf\n");
            b.Append("systemctl restart dnsmasq\n");
            b.Append("echo \"::vigie-step 4\"\n");
            b.Append("echo ").Append(DoneMark).Append('\n');
            return b.ToString();
        }

        // Contenu écrit tel quel : le délimiteur entre apostrophes empêche le shell d'y développer quoi que ce soit.
        private static void Heredoc(StringBuilder b, string path, string content)
        {
            if (content.Contains("\nVIGIE_EOF"))
            {
                throw new ArgumentException("Contenu refusé.");
            }
            b.Append("cat > ").Append(path).Append(" <<'VIGIE_EOF'\n").Append(content);
            if (!content.EndsWith("\n", StringComparison.Ordinal))
            {
                b.Append('\n');
            }
            b.Append("VIGIE_EOF\n");
        }

        /// <summary>Active le DHCP sur la carte d'une VM rattachée, retrouvée par son adresse MAC : NetworkManager, sinon systemd-networkd.</summary>
        public static string GuestDhcpScript(string mac)
        {
            if (!IsValidMac(mac))
            {
                throw new ArgumentException("Adresse MAC refusée.");
            }
            var m = ColonMac(mac);
            var b = new StringBuilder();
            b.Append("set -e\n");
            b.Append("IF=''; for i in /sys/class/net/*; do [ -e $i/device ] || continue; [ \"$(cat $i/address 2>/dev/null)\" = \"").Append(m).Append("\" ] && IF=$(basename $i); done; true\n");
            b.Append("[ -n \"$IF\" ] || { echo 'Carte introuvable dans la VM : redémarrez-la.'; exit 3; }\n");
            b.Append("case \"$IF\" in *[!A-Za-z0-9_.-]*) exit 5;; esac\n");
            b.Append("if command -v nmcli >/dev/null 2>&1 && systemctl is-active -q NetworkManager; then\n");
            b.Append("  nmcli -t -f NAME con show | grep -qx vigie-sdn-").Append(NormalizeMac(mac).ToLowerInvariant()).Append(" || nmcli con add type ethernet con-name vigie-sdn-").Append(NormalizeMac(mac).ToLowerInvariant())
                .Append(" ifname \"$IF\" ipv4.method auto ipv6.method ignore >/dev/null\n");
            b.Append("  nmcli con up vigie-sdn-").Append(NormalizeMac(mac).ToLowerInvariant()).Append(" >/dev/null\n");
            b.Append("else\n  mkdir -p /etc/systemd/network\n");
            b.Append("  printf '[Match]\\nMACAddress=").Append(m).Append("\\nType=ether\\n\\n[Network]\\nDHCP=ipv4\\n\\n[DHCPv4]\\nUseDomains=yes\\nRouteMetric=200\\n' > /etc/systemd/network/40-vigie-sdn-")
                .Append(NormalizeMac(mac).ToLowerInvariant()).Append(".network\n");
            b.Append("  systemctl enable -q --now systemd-networkd\n  networkctl reload\n  networkctl reconfigure \"$IF\"\nfi\n");
            b.Append("echo ").Append(DoneMark).Append('\n');
            return b.ToString();
        }

        /// <summary>Baux dnsmasq : « expiration mac ip nom id ». Chaque champ est contrôlé, une ligne douteuse est ignorée.</summary>
        public static List<SdnLease> ParseLeases(string text)
        {
            var list = new List<SdnLease>();
            foreach (var line in (text ?? "").Replace("\r", "").Split('\n').Take(1000))
            {
                var p = line.Split(' ');
                if (p.Length < 4 || !long.TryParse(p[0], NumberStyles.None, CultureInfo.InvariantCulture, out var exp) || !IsValidMac(p[1]) || !Ip(p[2], out _))
                {
                    continue;
                }
                list.Add(new SdnLease
                {
                    Mac = NormalizeMac(p[1]),
                    Ip = p[2],
                    Name = IsValidLabel(p[3]) ? p[3] : null,
                    Until = exp == 0 ? (DateTime?)null : DateTimeOffset.FromUnixTimeSeconds(Math.Min(exp, 253402300799L)).LocalDateTime
                });
            }
            return list;
        }

        // ---------- Hyper-V ----------

        private static string Vm(Guid id) => "(Get-VM -Id '" + id + "')";

        public static string SwitchScript(SdnZone z) => "$s = New-VMSwitch -Name '" + z.SwitchName + "' -SwitchType Private -Notes 'Zone SDN Vigie " + z.Id + "';Write-Output ('ID=' + $s.Id)";

        /// <summary>Carte trunk du routeur : tous les VLAN des réseaux, le natif (1) n'en porte aucun.</summary>
        public static string RouterNicScript(SdnZone z, Guid router, VmNic existing)
        {
            if (!IsValidMac(z.RouterMac))
            {
                throw new ArgumentException("Adresse MAC refusée.");
            }
            var head = existing != null
                ? "$n = Get-VMNetworkAdapter -VM " + Vm(router) + " | Where-Object { $_.Id -eq '" + existing.Id + "' };"
                : "$n = Add-VMNetworkAdapter -VM " + Vm(router) + " -Name '" + z.SwitchName + "' -StaticMacAddress '" + NormalizeMac(z.RouterMac) + "' -Passthru;";
            return head + "Connect-VMNetworkAdapter -VMNetworkAdapter $n -VMSwitch (Get-VMSwitch -Id '" + z.SwitchId + "');"
                + "Set-VMNetworkAdapterVlan -VMNetworkAdapter $n -Trunk -AllowedVlanIdList '2-4094' -NativeVlanId 1";
        }

        /// <summary>Rattache une VM à un réseau : une carte de plus, ou une carte existante déplacée. Le VLAN d'accès désigne le réseau.</summary>
        public static string AttachScript(SdnZone z, Guid vm, SdnVnet v, VmNic move, string newMac)
        {
            string head;
            if (move != null)
            {
                head = "$n = Get-VMNetworkAdapter -VM " + Vm(vm) + " | Where-Object { $_.Id -eq '" + move.Id + "' };if (-not $n) { throw 'Carte introuvable.' };";
            }
            else
            {
                if (!IsValidMac(newMac))
                {
                    throw new ArgumentException("Adresse MAC refusée.");
                }
                head = "$n = Add-VMNetworkAdapter -VM " + Vm(vm) + " -Name '" + z.SwitchName + " " + v.Id + "' -StaticMacAddress '" + NormalizeMac(newMac) + "' -Passthru;";
            }
            return head + "Connect-VMNetworkAdapter -VMNetworkAdapter $n -VMSwitch (Get-VMSwitch -Id '" + z.SwitchId + "');"
                + "Set-VMNetworkAdapterVlan -VMNetworkAdapter $n -Access -VlanId " + v.Tag.ToString(CultureInfo.InvariantCulture) + ";"
                + "Set-VMNetworkAdapter -VMNetworkAdapter $n -MacAddressSpoofing Off -DhcpGuard On -RouterGuard On";
        }

        /// <summary>Une carte ajoutée par Vigie est retirée ; une autre est seulement débranchée, pour ne pas changer l'invité.</summary>
        public static string DetachScript(Guid vm, VmNic nic, bool remove) =>
            "$n = Get-VMNetworkAdapter -VM " + Vm(vm) + " | Where-Object { $_.Id -eq '" + nic.Id + "' };if ($n) { "
            + (remove ? "Remove-VMNetworkAdapter -VMNetworkAdapter $n" : "Disconnect-VMNetworkAdapter -VMNetworkAdapter $n;Set-VMNetworkAdapterVlan -VMNetworkAdapter $n -Untagged") + " }";

        public static string DeleteSwitchScript(SdnZone z) =>
            "$s = Get-VMSwitch -Id '" + z.SwitchId + "' -ErrorAction SilentlyContinue;if ($s) { Get-VMNetworkAdapter -All | Where-Object { $_.SwitchId -eq $s.Id } | Disconnect-VMNetworkAdapter;Remove-VMSwitch -VMSwitch $s -Force }";

        // ---------- Proxmox ----------

        /// <summary>
        /// La même zone pour un vrai cluster Proxmox VE 8.1 ou plus récent, en commandes pvesh, avec la VM DNS à y recréer.
        /// Rien n'est envoyé : le texte est à relire et à lancer sur un nœud.
        /// </summary>
        public static string ProxmoxExport(SdnZone z, string bridge = "vmbr0")
        {
            var simple = z.Kind == SdnZoneType.Simple;
            var b = new StringBuilder();
            b.Append("#!/bin/sh\n");
            b.Append("# Zone SDN « ").Append(z.Id).Append(" » exportée par Vigie le ").Append(DateTime.Now.ToString("dd/MM/yyyy HH:mm", CultureInfo.InvariantCulture)).Append(".\n");
            b.Append("# À lancer en root sur un nœud Proxmox VE 8.1+ après relecture. Domaine : ").Append(z.Domain).Append(".\n");
            if (simple)
            {
                b.Append("# Zone Simple : Proxmox sert lui-même DHCP et SNAT sur chaque nœud (paquet dnsmasq, service par défaut coupé).\n");
                b.Append("apt-get install -y dnsmasq && systemctl disable --now dnsmasq\n");
            }
            else
            {
                b.Append("# Zone VLAN : les réseaux passent par le pont ").Append(bridge).Append(", qui doit être « VLAN aware ». La VM DNS ci-dessous les sert.\n");
            }
            b.Append("set -e\n\n");
            b.Append("pvesh create /cluster/sdn/zones --zone ").Append(z.Id).Append(" --type ").Append(simple ? "simple --dhcp dnsmasq" : "vlan --bridge " + bridge).Append(" --ipam pve\n");
            foreach (var v in z.Vnets.OrderBy(v => v.Tag))
            {
                b.Append("pvesh create /cluster/sdn/vnets --vnet ").Append(v.Id).Append(" --zone ").Append(z.Id);
                if (!simple)
                {
                    b.Append(" --tag ").Append(v.Tag);
                }
                if (!string.IsNullOrWhiteSpace(v.Alias))
                {
                    b.Append(" --alias '").Append(v.Alias.Trim()).Append('\'');
                }
                b.Append('\n');
                foreach (var s in v.Subnets)
                {
                    var c = Parse(s);
                    var (a, e) = RangeOf(s, c);
                    b.Append("pvesh create /cluster/sdn/vnets/").Append(v.Id).Append("/subnets --type subnet --subnet ").Append(c)
                        .Append(" --gateway ").Append(Cidr.Format(GatewayOf(s, c)));
                    if (simple && s.Snat)
                    {
                        b.Append(" --snat 1");
                    }
                    if (simple && s.Dhcp)
                    {
                        b.Append(" --dhcp-range start-address=").Append(Cidr.Format(a)).Append(",end-address=").Append(Cidr.Format(e));
                    }
                    b.Append('\n');
                }
            }
            b.Append("pvesh set /cluster/sdn\n\n");

            b.Append("# ---------- VM DNS de la zone ----------\n");
            b.Append("# Proxmox ne sert pas de DNS lui-même sans greffon PowerDNS : comme sous Vigie, une petite VM Debian s'en charge.\n");
            b.Append("# Créez-la (1 vCPU, 1 Go), sortie sur net0, puis une seconde carte sur la zone :\n");
            if (simple)
            {
                b.Append("# une carte par réseau, et adaptez le script : Proxmox est alors passerelle, la VM sert seulement le DNS.\n");
                foreach (var v in z.Vnets.OrderBy(v => v.Tag).Select((v, i) => (v, i)))
                {
                    b.Append("#   qm set <vmid> --net").Append(v.i + 1).Append(" virtio,bridge=").Append(v.v.Id).Append('\n');
                }
            }
            else
            {
                b.Append("#   qm set <vmid> --net1 'virtio,bridge=").Append(bridge).Append(",trunks=").Append(string.Join(";", z.Vnets.OrderBy(v => v.Tag).Select(v => v.Tag))).Append("'\n")
                 .Append("# Puis, dans la VM, le script que Vigie envoie à son routeur, avec les adresses MAC de net0 et net1 :\n")
                 .Append("#   sh routeur-").Append(z.Id).Append(".sh  (bouton « Script du routeur » dans Vigie)\n");
            }
            if (z.Hosts.Count > 0 || z.Records.Count > 0)
            {
                b.Append("\n# Noms de la zone, servis par la VM DNS :\n");
                foreach (var h in z.Hosts.OrderBy(h => h.Name))
                {
                    b.Append("#   ").Append(h.Name).Append('.').Append(z.Domain).Append("  ").Append(h.Ip ?? "(DHCP)").Append("  ").Append(ColonMac(h.Mac)).Append('\n');
                }
                foreach (var r in z.Records.OrderBy(r => r.Name))
                {
                    b.Append("#   ").Append(r.Name).Append('.').Append(z.Domain).Append("  ").Append(r.Ip).Append('\n');
                }
            }
            return b.ToString();
        }

        /// <summary>Zone de départ, prête à créer : un réseau et son sous-réseau libre.</summary>
        public static SdnZone Template(string id, IEnumerable<Cidr> taken)
        {
            var z = new SdnZone { Id = id, Domain = id + ".lab" };
            if (!IsValidDomain(z.Domain))
            {
                z.Domain = "lab.local";
            }
            var v = new SdnVnet { Id = FreeVnetId(z), Tag = FirstTag, Alias = "Serveurs" };
            v.Subnets.Add(new SdnSubnet { Cidr = FreeSubnet(taken).ToString() });
            z.Vnets.Add(v);
            return z;
        }
    }
}

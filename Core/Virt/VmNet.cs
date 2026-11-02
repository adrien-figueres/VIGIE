using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Vigie.Core.Licensing;

namespace Vigie.Core.Virt
{
    public sealed class StoredNet
    {
        public string Id { get; set; }
        public string Name { get; set; }
        public string Kind { get; set; }
        public string Subnet { get; set; }
    }

    public sealed class StoredVm
    {
        public string SshUser { get; set; }
        public string Docker { get; set; }

        /// <summary>VM cloud dont le disque de premier démarrage est encore branché.</summary>
        public bool FirstBoot { get; set; }
    }

    /// <summary>Disposition du schéma et réseaux créés par Vigie. Rien d'autre : l'état réel se relit toujours sur Hyper-V.</summary>
    public sealed class NetStore
    {
        public List<StoredNet> Nets { get; set; } = new List<StoredNet>();
        public Dictionary<string, double[]> Layout { get; set; } = new Dictionary<string, double[]>();
        public Dictionary<string, StoredVm> Vms { get; set; } = new Dictionary<string, StoredVm>();
    }

    /// <summary>Lecture de l'état réseau des VM, application d'un plan et recréation des réseaux NAT au démarrage.</summary>
    public static class VmNet
    {
        private static readonly Regex NicIdRx = new Regex(@"^Microsoft:[0-9A-Fa-f\-]{36}(\\[0-9A-Fa-f\-]{36}){1,2}\z", RegexOptions.Compiled);

        private static string FilePath => Path.Combine(Settings.DataDir, "reseaux-vm.json");

        public static NetStore Store { get; private set; } = Load();

        private static NetStore Load()
        {
            try
            {
                if (!File.Exists(FilePath)) return new NetStore();
                var s = Json.Read<NetStore>(File.ReadAllText(FilePath)) ?? new NetStore();
                // Ce fichier sert à recréer des réseaux sans confirmation : ce qu'il contient se revalide comme une saisie.
                s.Nets = s.Nets?.Where(Valid).ToList() ?? new List<StoredNet>();
                s.Layout ??= new Dictionary<string, double[]>();
                s.Vms ??= new Dictionary<string, StoredVm>();
                return s;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is ArgumentException || ex is InvalidOperationException)
            {
                return new NetStore();
            }
        }

        private static bool Valid(StoredNet n) => n != null && Guid.TryParse(n.Id, out _) && HyperV.IsValidLabel(n.Name)
            && (n.Kind == nameof(NetKind.Nat) || n.Kind == nameof(NetKind.Private))
            && Cidr.TryParse(n.Subnet, out var c) && c.IsPrivateRange;

        public static void Save()
        {
            if (!Settings.Writable) return;
            try
            {
                Directory.CreateDirectory(Settings.DataDir);
                File.WriteAllText(FilePath, Json.Write(Store));
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                Journal.Note("Schéma réseau non enregistré", ex.Message, JournalLevel.Warning);
            }
        }

        public static DockerChoice Choice(Guid vm) =>
            Store.Vms.TryGetValue(vm.ToString(), out var v) && Enum.TryParse<DockerChoice>(v.Docker, out var c) ? c : DockerChoice.Auto;

        public static string SshUser(Guid vm) => Store.Vms.TryGetValue(vm.ToString(), out var v) ? v.SshUser : null;

        public static bool FirstBoot(Guid vm) => Store.Vms.TryGetValue(vm.ToString(), out var v) && v.FirstBoot;

        public static StoredVm VmEntry(Guid vm)
        {
            if (!Store.Vms.TryGetValue(vm.ToString(), out var v)) Store.Vms[vm.ToString()] = v = new StoredVm();
            return v;
        }

        public static string NormalizeMac(string mac) => Regex.Replace(mac ?? "", "[^0-9A-Fa-f]", "").ToUpperInvariant();

        // ---------- Lecture ----------

        private const string ReadScript =
            "Get-VM | ForEach-Object { $m = $_; @{ T = 'V'; Vm = $m.Id.ToString(); Nested = [bool](Get-VMProcessor -VM $m).ExposeVirtualizationExtensions };" +
            " Get-VMNetworkAdapter -VM $m | ForEach-Object { @{ T = 'N'; Vm = $m.Id.ToString(); Id = $_.Id; Name = $_.Name; Sw = $(if ($_.SwitchId) { $_.SwitchId.ToString() } else { '' });" +
            " Mac = $_.MacAddress; Spoof = $_.MacAddressSpoofing.ToString(); Ips = (@($_.IPAddresses) -join ',') } } };" +
            "Get-NetIPAddress -AddressFamily IPv4 -ErrorAction SilentlyContinue | ForEach-Object { @{ T = 'H'; Ip = $_.IPAddress; Len = [int]$_.PrefixLength } };" +
            // Sans composants d'intégration, Hyper-V ignore l'adresse d'un invité Linux : la table ARP de l'hôte la connaît quand même.
            "Get-NetNeighbor -AddressFamily IPv4 -ErrorAction SilentlyContinue | Where-Object { $_.InterfaceAlias -like 'vEthernet*' -and $_.State -ne 'Unreachable' -and $_.LinkLayerAddress } | ForEach-Object { @{ T = 'A'; Ip = $_.IPAddress; Mac = $_.LinkLayerAddress } }";

        public static async Task<NetSnapshot> Read()
        {
            var vms = HyperV.List();
            var switches = HyperV.Switches();
            var rows = HyperV.Rows(ReadScript);
            var hcn = Task.Run(Hcn.List);
            await Task.WhenAll(vms, switches, rows, hcn).ConfigureAwait(false);

            var s = new NetSnapshot { Vms = vms.Result };
            foreach (var vm in s.Vms) s.Choices[vm.Id] = Choice(vm.Id);
            var arp = rows.Result.Where(r => r.S("T") == "A").GroupBy(r => NormalizeMac(r.S("Mac"))).ToDictionary(g => g.Key, g => g.Select(r => r.S("Ip")).ToList());

            foreach (var r in rows.Result)
                switch (r.S("T"))
                {
                    case "V":
                        if (r.S("Nested") == "True" && Guid.TryParse(r.S("Vm"), out var nested)) s.Nested.Add(nested);
                        break;
                    case "H":
                        if (Cidr.TryParseIp(r.S("Ip"), out var ip) && !new Cidr(0x7F000000, 8).Contains(ip) && !new Cidr(0xA9FE0000, 16).Contains(ip))
                            s.HostSubnets.Add(new Cidr(ip, (int)r.N("Len")));
                        break;
                    case "N":
                        var nic = ToNic(r, arp);
                        if (nic != null) s.Nics.Add(nic);
                        break;
                }

            s.Nets = ToNets(switches.Result, hcn.Result);
            DropStaleAddresses(s);
            ForgetVanished(s);
            return s;
        }

        // La table ARP garde un temps l'adresse d'une VM qui vient de changer de réseau : le schéma n'afficherait pas la bonne.
        private static void DropStaleAddresses(NetSnapshot s)
        {
            foreach (var nic in s.Nics)
                if (s.Nets.FirstOrDefault(n => n.Id == nic.Switch)?.Subnet is Cidr c && Cidr.TryParseIp(nic.Ip, out var ip) && !c.Contains(ip))
                    nic.Ip = null;
        }

        private static VmNic ToNic(Row r, Dictionary<string, List<string>> arp)
        {
            // L'identifiant repart dans des scripts : hors format attendu, la carte est ignorée.
            if (!Guid.TryParse(r.S("Vm"), out var vm) || !NicIdRx.IsMatch(r.S("Id") ?? "")) return null;
            var mac = NormalizeMac(r.S("Mac"));
            var ips = (r.S("Ips") ?? "").Split(',').Where(Usable).ToList();
            if (ips.Count == 0 && arp.TryGetValue(mac, out var seen)) ips = seen.Where(Usable).ToList();
            return new VmNic
            {
                Vm = vm,
                Id = r.S("Id"),
                Name = r.S("Name"),
                Mac = mac,
                Ip = ips.FirstOrDefault(),
                Switch = Guid.TryParse(r.S("Sw"), out var sw) ? sw : (Guid?)null,
                Spoofing = r.S("Spoof") == "On"
            };
        }

        private static bool Usable(string ip) => Cidr.TryParseIp(ip, out var v) && !new Cidr(0xA9FE0000, 16).Contains(v) && !new Cidr(0xE0000000, 3).Contains(v);

        private static List<NetInfo> ToNets(List<VmSwitch> switches, List<HcnNetwork> hcn)
        {
            var list = new List<NetInfo>();
            foreach (var sw in switches.Where(x => x.Id != null))
            {
                var id = sw.Id.Value;
                var stored = Store.Nets.FirstOrDefault(x => Guid.Parse(x.Id) == id);
                var h = hcn.FirstOrDefault(x => x.Id == id);
                // Le commutateur de WSL appartient à WSL : une VM ne s'y branche pas.
                if (stored == null && sw.Name.StartsWith("WSL", StringComparison.OrdinalIgnoreCase)) continue;
                var internalNat = h != null && (h.Type == "ICS" || h.Type == "NAT");
                list.Add(new NetInfo
                {
                    Id = id,
                    Name = sw.Name,
                    Kind = sw.Type == "External" ? NetKind.External : sw.Type == "Private" ? NetKind.Private : internalNat ? NetKind.Nat : NetKind.Internal,
                    Subnet = h?.Subnet ?? (Cidr.TryParse(stored?.Subnet, out var c) ? c : (Cidr?)null),
                    Dhcp = h?.Dhcp == true,
                    Managed = stored != null
                });
            }
            return list;
        }

        // Un réseau isolé retiré à la main n'a plus lieu d'être suivi. Un réseau NAT absent est seulement en attente de recréation.
        private static void ForgetVanished(NetSnapshot s)
        {
            if (Store.Nets.RemoveAll(n => n.Kind == nameof(NetKind.Private) && s.Nets.All(x => x.Id != Guid.Parse(n.Id))) > 0) Save();
        }

        // ---------- Application ----------

        /// <summary>S'arrête au premier échec : la suite du plan suppose les étapes précédentes faites.</summary>
        public static async Task<bool> Apply(NetSnapshot s, NetDraft d, List<NetStep> steps)
        {
            foreach (var step in steps)
            {
                if (step.Kind == StepKind.Manual) continue;
                var error = await Run(s, d, step);
                Journal.Note(step.Title, (step.Script ?? step.Subnet) + (error == null ? "" : "\n" + error), error == null ? JournalLevel.Success : JournalLevel.Error);
                if (error == null) continue;
                Toast.Show(step.Title + " : échec, voir la Boîte noire.", ToastKind.Error);
                return false;
            }
            return true;
        }

        private static async Task<string> Run(NetSnapshot s, NetDraft d, NetStep step)
        {
            var net = d.NewNets.FirstOrDefault(n => n.Id == step.Net);
            switch (step.Kind)
            {
                case StepKind.Hcn:
                    var created = await Task.Run(() => Hcn.Create(net.Id, net.Name, net.Subnet.Value));
                    if (created == null) Remember(net, net.Id);
                    return created;

                case StepKind.HcnDelete:
                    var deleted = await Task.Run(() => Hcn.Delete(step.Net));
                    if (deleted == null) Forget(step.Net);
                    return deleted;

                case StepKind.Ssh:
                    var nic = s.Nics.FirstOrDefault(n => n.Vm == step.Vm && n.Ip != null);
                    var r = await DockerProbe.Exec(nic?.Ip, SshUser(step.Vm), step.Script, VmKeys.Options(step.Vm));
                    return r.Ok ? null : r.Err + r.Out;

                default:
                    var ps = await HyperV.Ps(step.Script);
                    if (!ps.Ok) return ps.Err;
                    if (step.StoresSwitch)
                    {
                        var line = ps.Out.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.StartsWith("ID="));
                        if (line != null && Guid.TryParse(line.Substring(3), out var id)) Remember(net, id);
                    }
                    else if (step.Net != Guid.Empty) Forget(step.Net);
                    return null;
            }
        }

        private static void Remember(NetInfo n, Guid id)
        {
            Store.Nets.Add(new StoredNet { Id = id.ToString(), Name = n.Name, Kind = n.Kind.ToString(), Subnet = n.Subnet?.ToString() });
            if (Store.Layout.TryGetValue("net:" + n.Id, out var at))
            {
                Store.Layout.Remove("net:" + n.Id);
                Store.Layout["net:" + id] = at;
            }
            Save();
        }

        private static void Forget(Guid id)
        {
            Store.Nets.RemoveAll(n => Guid.Parse(n.Id) == id);
            Store.Layout.Remove("net:" + id);
            Save();
        }

        /// <summary>Réseaux NAT disparus au redémarrage de Windows. Sans effet si le service HCN ne répond pas ou si l'offre n'inclut pas Hyper-V.</summary>
        public static Task<(int Done, List<string> Errors)> Restore() => Task.Run(() =>
        {
            var done = 0;
            var errors = new List<string>();
            var nat = Store.Nets.Where(n => n.Kind == nameof(NetKind.Nat)).ToList();
            if (nat.Count == 0 || !Entitlements.Allows(Feature.HyperV)) return (done, errors);
            var live = Hcn.List();
            foreach (var n in nat.Where(x => live.All(l => l.Id != Guid.Parse(x.Id))))
            {
                Cidr.TryParse(n.Subnet, out var c);
                var error = Hcn.Create(Guid.Parse(n.Id), n.Name, c);
                Journal.Note("Réseau " + n.Name + " recréé", error, error == null ? JournalLevel.Success : JournalLevel.Error);
                if (error == null) done++;
                else errors.Add(n.Name + " : " + error);
            }
            return (done, errors);
        });
    }
}

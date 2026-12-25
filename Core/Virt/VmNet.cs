using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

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

        /// <summary>Disposition du clavier de l'invité pour « Coller dans la VM » (<see cref="GuestKeyboard"/>), null tant qu'elle n'a pas été choisie.</summary>
        public string Keyboard { get; set; }
    }

    /// <summary>Disposition du schéma et réseaux créés par Vigie. Rien d'autre : l'état réel se relit toujours sur Hyper-V.</summary>
    public sealed class NetStore
    {
        public List<StoredNet> Nets { get; set; } = new List<StoredNet>();
        public Dictionary<string, double[]> Layout { get; set; } = new Dictionary<string, double[]>();
        public Dictionary<string, StoredVm> Vms { get; set; } = new Dictionary<string, StoredVm>();

        /// <summary>VM visée par chaque redirection de port créée par Vigie, pour la reconnaître quand son adresse change.</summary>
        public Dictionary<string, string> Forwards { get; set; } = new Dictionary<string, string>();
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
                if (!File.Exists(FilePath))
                {
                    return new NetStore();
                }
                var s = Json.Read<NetStore>(File.ReadAllText(FilePath)) ?? new NetStore();
                // Ce fichier sert à recréer des réseaux sans confirmation : ce qu'il contient se revalide comme une saisie.
                s.Nets = s.Nets?.Where(Valid).ToList() ?? new List<StoredNet>();
                s.Layout ??= new Dictionary<string, double[]>();
                s.Vms ??= new Dictionary<string, StoredVm>();
                s.Forwards = (s.Forwards ?? new Dictionary<string, string>()).Where(f => ForwardKeyRx.IsMatch(f.Key ?? "") && Guid.TryParse(f.Value, out _))
                    .ToDictionary(f => f.Key, f => f.Value);
                return s;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is ArgumentException || ex is InvalidOperationException)
            {
                return new NetStore();
            }
        }

        private static readonly Regex ForwardKeyRx = new Regex(@"^\d{1,3}(\.\d{1,3}){3}/\d{1,5}\z", RegexOptions.Compiled);

        private static bool Valid(StoredNet n) => n != null && Guid.TryParse(n.Id, out _) && HyperV.IsValidLabel(n.Name)
            && (n.Kind == nameof(NetKind.External) && n.Subnet == null
                || (n.Kind == nameof(NetKind.Nat) || n.Kind == nameof(NetKind.Private)) && Cidr.TryParse(n.Subnet, out var c) && c.IsPrivateRange);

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
                Journal.Note("Schéma réseau non enregistré", ex.Message, JournalLevel.Warning);
            }
        }

        public static DockerChoice Choice(Guid vm) =>
            Store.Vms.TryGetValue(vm.ToString(), out var v) && Enum.TryParse<DockerChoice>(v.Docker, out var c) ? c : DockerChoice.Auto;

        public static string SshUser(Guid vm) => Store.Vms.TryGetValue(vm.ToString(), out var v) ? v.SshUser : null;

        public static bool FirstBoot(Guid vm) => Store.Vms.TryGetValue(vm.ToString(), out var v) && v.FirstBoot;

        public static StoredVm VmEntry(Guid vm)
        {
            if (!Store.Vms.TryGetValue(vm.ToString(), out var v))
            {
                Store.Vms[vm.ToString()] = v = new StoredVm();
            }
            return v;
        }

        public static string NormalizeMac(string mac) => Regex.Replace(mac ?? "", "[^0-9A-Fa-f]", "").ToUpperInvariant();

        // ---------- Lecture ----------

        private const string ReadScript =
            "Get-VM | ForEach-Object { $m = $_; @{ T = 'V'; Vm = $m.Id.ToString(); Nested = [bool](Get-VMProcessor -VM $m).ExposeVirtualizationExtensions };" +
            " Get-VMNetworkAdapter -VM $m | ForEach-Object { @{ T = 'N'; Vm = $m.Id.ToString(); Id = $_.Id; Name = $_.Name; Sw = $(if ($_.SwitchId) { $_.SwitchId.ToString() } else { '' });" +
            " Mac = $_.MacAddress; Spoof = $_.MacAddressSpoofing.ToString(); Ips = (@($_.IPAddresses) -join ',');" +
            " Vlan = [int](Get-VMNetworkAdapterVlan -VMNetworkAdapter $_).AccessVlanId; Max = $(if ($_.BandwidthSetting) { [long]$_.BandwidthSetting.MaximumBandwidth } else { 0 }); Guard = $_.DhcpGuard.ToString() } } };" +
            "Get-NetAdapter -Physical -ErrorAction SilentlyContinue | ForEach-Object { @{ T = 'P'; Ix = [int]$_.ifIndex; Name = $_.Name; Desc = $_.InterfaceDescription; Up = [bool]($_.Status -eq 'Up'); Wifi = [bool]($_.NdisPhysicalMedium -eq 9) } };" +
            "Get-VMSwitch -SwitchType External -ErrorAction SilentlyContinue | ForEach-Object { @{ T = 'X'; Desc = $_.NetAdapterInterfaceDescription } };" +
            "Get-NetTCPConnection -State Listen -ErrorAction SilentlyContinue | Select-Object -ExpandProperty LocalPort -Unique | ForEach-Object { @{ T = 'L'; Port = [int]$_ } };" +
            "Get-NetConnectionProfile -ErrorAction SilentlyContinue | Where-Object { $_.InterfaceAlias -notlike 'vEthernet*' } | ForEach-Object { @{ T = 'C'; Cat = [string]$_.NetworkCategory } };" +
            "Get-NetIPAddress -AddressFamily IPv4 -ErrorAction SilentlyContinue | ForEach-Object { @{ T = 'H'; Ip = $_.IPAddress; Len = [int]$_.PrefixLength } };" +
            // Sans composants d'intégration, Hyper-V ignore l'adresse d'un invité Linux : la table ARP de l'hôte la connaît quand même.
            "Get-NetNeighbor -AddressFamily IPv4 -ErrorAction SilentlyContinue | Where-Object { $_.InterfaceAlias -like 'vEthernet*' -and $_.State -ne 'Unreachable' -and $_.LinkLayerAddress } | ForEach-Object { @{ T = 'A'; Ip = $_.IPAddress; Mac = $_.LinkLayerAddress } }";

        private static readonly object ReadGate = new object();
        private static Task<NetSnapshot> _inFlight;

        /// <summary>
        /// État réel du réseau. Deux lectures demandées en même temps (schéma, carte Docker, flotte) partagent le même PowerShell ;
        /// une lecture terminée n'est jamais resservie, et <see cref="Apply"/> écarte celle qui aurait commencé avant ses changements.
        /// </summary>
        public static Task<NetSnapshot> Read()
        {
            lock (ReadGate)
            {
                if (_inFlight != null && !_inFlight.IsCompleted)
                {
                    return _inFlight;
                }
                return _inFlight = ReadNow();
            }
        }

        private static void Invalidate()
        {
            lock (ReadGate)
            {
                _inFlight = null;
            }
        }

        private static async Task<NetSnapshot> ReadNow()
        {
            // Un seul PowerShell : chacun coûte le chargement du module Hyper-V, plus d'une seconde, et trois en parallèle se disputaient le processeur.
            var rows = HyperV.Rows(HyperV.ListScript + ";" + HyperV.SwitchScript + ";" + ReadScript);
            var hcn = Task.Run(Hcn.List);
            var forwards = Task.Run(PortProxy.Read);
            await Task.WhenAll(rows, hcn, forwards).ConfigureAwait(false);

            var s = new NetSnapshot { Vms = HyperV.ToVms(rows.Result), Forwards = forwards.Result };
            var bridged = new HashSet<string>(rows.Result.Where(r => r.S("T") == "X").Select(r => r.S("Desc") ?? ""));
            var categories = rows.Result.Where(r => r.S("T") == "C").Select(r => r.S("Cat")).ToList();
            s.LanPublic = categories.Count > 0 && categories.All(c => c == "Public" || c == "0");
            foreach (var vm in s.Vms)
            {
                s.Choices[vm.Id] = Choice(vm.Id);
            }
            var arp = rows.Result.Where(r => r.S("T") == "A").GroupBy(r => NormalizeMac(r.S("Mac"))).ToDictionary(g => g.Key, g => g.Select(r => r.S("Ip")).ToList());

            foreach (var r in rows.Result)
            {
                switch (r.S("T"))
                {
                    case "V":
                        if (r.S("Nested") == "True" && Guid.TryParse(r.S("Vm"), out var nested))
                        {
                            s.Nested.Add(nested);
                        }
                        break;
                    case "H":
                        if (Cidr.TryParseIp(r.S("Ip"), out var ip) && !new Cidr(0x7F000000, 8).Contains(ip) && !new Cidr(0xA9FE0000, 16).Contains(ip))
                        {
                            s.HostSubnets.Add(new Cidr(ip, (int)r.N("Len")));
                        }
                        break;
                    case "N":
                        var nic = ToNic(r, arp);
                        if (nic != null)
                        {
                            s.Nics.Add(nic);
                        }
                        break;
                    case "P":
                        if (r.N("Ix") > 0)
                        {
                            s.Adapters.Add(new HostAdapter { Index = (int)r.N("Ix"), Name = r.S("Name"), Description = r.S("Desc"), Up = r.B("Up"), Wifi = r.B("Wifi"), Bridged = bridged.Contains(r.S("Desc") ?? "") });
                        }
                        break;
                    case "L":
                        s.Listening.Add((int)r.N("Port"));
                        break;
                }
            }

            s.Nets = ToNets(HyperV.ToSwitches(rows.Result), hcn.Result);
            DropStaleAddresses(s);
            ForgetVanished(s);
            foreach (var f in s.Forwards)
            {
                f.Vm = s.Nics.FirstOrDefault(n => n.Ip == f.To)?.Vm ?? (Store.Forwards.TryGetValue(f.Key, out var vm) && Guid.TryParse(vm, out var g) && s.Vms.Any(v => v.Id == g) ? g : (Guid?)null);
            }
            return s;
        }

        // La table ARP garde un temps l'adresse d'une VM qui vient de changer de réseau : le schéma n'afficherait pas la bonne.
        private static void DropStaleAddresses(NetSnapshot s)
        {
            foreach (var nic in s.Nics)
            {
                if (s.Nets.FirstOrDefault(n => n.Id == nic.Switch)?.Subnet is Cidr c && Cidr.TryParseIp(nic.Ip, out var ip) && !c.Contains(ip))
                {
                    nic.Ip = null;
                }
            }
        }

        private static VmNic ToNic(Row r, Dictionary<string, List<string>> arp)
        {
            // L'identifiant repart dans des scripts : hors format attendu, la carte est ignorée.
            if (!Guid.TryParse(r.S("Vm"), out var vm) || !NicIdRx.IsMatch(r.S("Id") ?? ""))
            {
                return null;
            }
            var mac = NormalizeMac(r.S("Mac"));
            var ips = (r.S("Ips") ?? "").Split(',').Where(Usable).ToList();
            if (ips.Count == 0 && arp.TryGetValue(mac, out var seen))
            {
                ips = seen.Where(Usable).ToList();
            }
            return new VmNic
            {
                Vm = vm,
                Id = r.S("Id"),
                Name = r.S("Name"),
                Mac = mac,
                Ip = ips.FirstOrDefault(),
                Switch = Guid.TryParse(r.S("Sw"), out var sw) ? sw : (Guid?)null,
                Spoofing = r.S("Spoof") == "On",
                Vlan = (int)r.N("Vlan"),
                MaxMbps = r.L("Max") / 1000000,
                Guards = r.S("Guard") == "On"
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
                if (stored == null && sw.Name.StartsWith("WSL", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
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
            if (Store.Nets.RemoveAll(n => n.Kind != nameof(NetKind.Nat) && s.Nets.All(x => x.Id != Guid.Parse(n.Id))) > 0)
            {
                Save();
            }
        }

        // ---------- Application ----------

        /// <summary>S'arrête au premier échec : la suite du plan suppose les étapes précédentes faites.</summary>
        public static async Task<bool> Apply(NetSnapshot s, NetDraft d, List<NetStep> steps, Action<string> progress = null)
        {
            // Une lecture lancée pendant les changements décrirait l'état d'avant : la suivante repart de zéro.
            try
            {
                return await ApplySteps(s, d, steps, progress);
            }
            finally
            {
                Invalidate();
            }
        }

        private static async Task<bool> ApplySteps(NetSnapshot s, NetDraft d, List<NetStep> steps, Action<string> progress)
        {
            for (var i = 0; i < steps.Count; i++)
            {
                var step = steps[i];
                if (step.Kind == StepKind.Manual)
                {
                    continue;
                }
                // Étapes élevées voisines : une seule demande d'élévation pour toutes.
                var batch = new List<NetStep> { step };
                while (step.Kind == StepKind.Elevated && i + 1 < steps.Count && steps[i + 1].Kind == StepKind.Elevated)
                {
                    batch.Add(steps[++i]);
                }
                progress?.Invoke(step.Title);
                var error = step.Kind == StepKind.Elevated ? await RunElevated(d, batch) : await Run(s, d, step);
                foreach (var x in batch)
                {
                    Journal.Note(x.Title, (x.Kind == StepKind.Guest ? x.Ip?.Text : x.Script ?? x.Subnet) + (error == null ? "" : "\n" + error), error == null ? JournalLevel.Success : JournalLevel.Error);
                }
                if (error == null)
                {
                    continue;
                }
                Toast.Show(step.Title + " : échec, voir la Boîte noire.", ToastKind.Error);
                return false;
            }
            return true;
        }

        /// <summary>La sortie d'un script élevé ne revient pas : les commutateurs créés se retrouvent ensuite par leur nom.</summary>
        private static async Task<string> RunElevated(NetDraft d, List<NetStep> batch)
        {
            var script = "$ErrorActionPreference = 'Stop'\n" + string.Concat(batch.Select(x => x.Script));
            var r = await VirtElevation.Run(script);
            if (r == ElevatedResult.Refused)
            {
                return "Élévation refusée.";
            }
            if (r != ElevatedResult.Done)
            {
                return "Le script élevé a échoué : rien de ce qui suit n'a été fait.";
            }

            var switches = batch.Any(x => x.SwitchName != null) ? await HyperV.Switches() : new List<VmSwitch>();
            foreach (var x in batch)
            {
                if (x.SwitchName != null && switches.FirstOrDefault(w => w.Name == x.SwitchName)?.Id is Guid id)
                {
                    Remember(d.NewNets.First(n => n.Id == x.Net), id);
                }
                else if (x.SwitchName == null && x.Net != Guid.Empty)
                {
                    Forget(x.Net);
                }
                if (x.Forward == null)
                {
                    continue;
                }
                if (x.Removes)
                {
                    Store.Forwards.Remove(x.Forward.Key);
                }
                else if (x.Forward.Vm is Guid vm)
                {
                    Store.Forwards[x.Forward.Key] = vm.ToString();
                }
                Save();
            }
            return null;
        }

        /// <summary>
        /// Lance le réglage dans l'invité puis vient le confirmer, à la nouvelle adresse si la carte porte SSH. Sans confirmation,
        /// la garde de l'invité rétablit l'ancienne configuration : une erreur de saisie ne laisse jamais une VM injoignable.
        /// </summary>
        private static async Task<string> RunGuest(NetSnapshot s, NetStep step)
        {
            var nic = s.Nics.FirstOrDefault(n => n.Id == step.Nic);
            var card = nic == null ? null : NetPlanner.GuestCard(s, nic);
            if (card == null || !s.GuestNets.TryGetValue(step.Vm, out var g))
            {
                return "Carte introuvable dans la VM.";
            }
            // En mode Fantôme, aucune empreinte n'est gardée : un script root ne part pas vers une machine qui n'a pas pu être reconnue.
            if (!Settings.Writable)
            {
                return "Mode Fantôme : l'empreinte de la VM ne peut pas être vérifiée.";
            }
            var user = SshUser(step.Vm);
            var auth = VmKeys.Options(step.Vm);
            // Adresse d'accès : de préférence celle d'une autre carte, qui ne bougera pas.
            var via = s.Nics.Where(n => n.Vm == step.Vm && n.Ip != null).OrderBy(n => n.Id == nic.Id).Select(n => n.Ip).FirstOrDefault();
            if (via == null)
            {
                return "Aucune adresse connue pour joindre la VM.";
            }

            var token = GuestNet.NewToken();
            var r = await DockerProbe.RunPinned(via, user, GuestNet.Remote(GuestNet.ApplyScript(g.Manager, card.Name, step.Ip, token), true), auth, 25);
            if (!r.Out.Contains("VIGIE_STARTED"))
            {
                return (r.Err + r.Out).Trim();
            }

            var moves = via == nic.Ip;
            // Sans alias de clé d'hôte, l'empreinte est rangée sous l'adresse : on la reconnaît à l'ancienne.
            var pinned = auth != null && auth.Contains("HostKeyAlias") ? auth : (auth + " -o HostKeyAlias=" + via).Trim();
            var until = DateTime.UtcNow.AddSeconds(GuestNet.GuardSeconds - 30);
            await Task.Delay(5000);
            while (DateTime.UtcNow < until)
            {
                var target = !moves ? via : !step.Ip.Dhcp ? Cidr.Format(step.Ip.Ip) : await NewAddress(step.Vm, nic.Id, via);
                if (target != null)
                {
                    var ok = await DockerProbe.RunPinned(target, user, GuestNet.Remote(GuestNet.ConfirmScript(token), true), pinned, 8);
                    if (ok.Out.Contains("VIGIE_KEPT"))
                    {
                        if (target != via && !pinned.Equals(auth))
                        {
                            DockerProbe.AliasHost(via, target);
                        }
                        return null;
                    }
                }
                await Task.Delay(4000);
            }
            return "Vigie n'a pas pu joindre la VM après le changement : elle reprend d'elle-même sa configuration précédente d'ici deux minutes.";
        }

        // DHCP sur la carte qui porte SSH : la nouvelle adresse se lit dans la table ARP de l'hôte.
        private static async Task<string> NewAddress(Guid vm, string nic, string old)
        {
            var snap = await Read();
            var ip = snap.Nics.FirstOrDefault(n => n.Id == nic)?.Ip;
            return ip == old ? null : ip;
        }

        private static async Task<string> Run(NetSnapshot s, NetDraft d, NetStep step)
        {
            var net = d.NewNets.FirstOrDefault(n => n.Id == step.Net);
            switch (step.Kind)
            {
                case StepKind.Hcn:
                    var created = await Task.Run(() => Hcn.Create(net.Id, net.Name, net.Subnet.Value));
                    if (created == null)
                    {
                        Remember(net, net.Id);
                    }
                    return created;

                case StepKind.HcnDelete:
                    var deleted = await Task.Run(() => Hcn.Delete(step.Net));
                    if (deleted == null)
                    {
                        Forget(step.Net);
                    }
                    return deleted;

                case StepKind.Guest:
                    try
                    {
                        return await RunGuest(s, step);
                    }
                    catch (ArgumentException ex)
                    {
                        return ex.Message;
                    }

                case StepKind.Ssh:
                    var nic = s.Nics.FirstOrDefault(n => n.Vm == step.Vm && n.Ip != null);
                    var r = await DockerProbe.Exec(nic?.Ip, SshUser(step.Vm), step.Script, VmKeys.Options(step.Vm));
                    return r.Ok ? null : r.Err + r.Out;

                default:
                    var ps = await HyperV.Ps(step.Script);
                    if (!ps.Ok)
                    {
                        return ps.Err;
                    }
                    if (step.StoresSwitch)
                    {
                        var line = ps.Out.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.StartsWith("ID=", StringComparison.Ordinal));
                        if (line != null && Guid.TryParse(line.Substring(3), out var id))
                        {
                            Remember(net, id);
                        }
                    }
                    else if (step.Net != Guid.Empty)
                    {
                        Forget(step.Net);
                    }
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

        /// <summary>Réseaux NAT disparus au redémarrage de Windows. Sans effet si le service HCN ne répond pas.</summary>
        public static Task<(int Done, List<string> Errors)> Restore() => Task.Run(() =>
        {
            var done = 0;
            var errors = new List<string>();
            var nat = Store.Nets.Where(n => n.Kind == nameof(NetKind.Nat)).ToList();
            if (nat.Count == 0)
            {
                return (done, errors);
            }
            var live = Hcn.List();
            foreach (var n in nat.Where(x => live.All(l => l.Id != Guid.Parse(x.Id))))
            {
                Cidr.TryParse(n.Subnet, out var c);
                var error = Hcn.Create(Guid.Parse(n.Id), n.Name, c);
                Journal.Note("Réseau " + n.Name + " recréé", error, error == null ? JournalLevel.Success : JournalLevel.Error);
                if (error == null)
                {
                    done++;
                }
                else
                {
                    errors.Add(n.Name + " : " + error);
                }
            }
            return (done, errors);
        });
    }
}

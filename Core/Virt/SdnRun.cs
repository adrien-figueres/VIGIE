using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Vigie.Core.Virt
{
    /// <summary>
    /// Mise en place d'une zone SDN sur Hyper-V : commutateur privé, VM routeur DNS et DHCP créée depuis l'image cloud Debian,
    /// configuration envoyée par SSH, VM rattachées par VLAN d'accès. Chaque geste est tracé dans la Boîte noire.
    /// </summary>
    public static class SdnRun
    {
        public const string RouterOs = "debian-cloud";
        private const int FirstBootSeconds = 600;

        public static string RouterName(SdnZone z) => "DNS " + z.Id;

        private static string Ghost => Settings.Writable ? null : "Mode Fantôme : Vigie ne garde ni la clé ni l'empreinte du routeur, la zone ne peut pas être pilotée.";

        // ---------- Commutateur ----------

        private static async Task<string> EnsureSwitch(SdnZone z, NetSnapshot s, Action<string> log)
        {
            if (z.SwitchId is Guid sw && s.Nets.Any(n => n.Id == sw))
            {
                return null;
            }
            if (s.Nets.Any(n => string.Equals(n.Name, z.SwitchName, StringComparison.OrdinalIgnoreCase)))
            {
                return "Un commutateur s'appelle déjà « " + z.SwitchName + " » : renommez-le ou supprimez-le dans Hyper-V.";
            }
            log("Création du commutateur privé " + z.SwitchName);
            var script = Sdn.SwitchScript(z);
            var r = await HyperV.Ps(script);
            Journal.Note("Commutateur de la zone " + z.Id, script + (r.Ok ? "" : "\n" + r.Err), r.Ok ? JournalLevel.Success : JournalLevel.Error);
            if (!r.Ok)
            {
                return r.Err.Trim();
            }
            var line = r.Out.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.StartsWith("ID=", StringComparison.Ordinal));
            if (line == null || !Guid.TryParse(line.Substring(3), out var id))
            {
                return "Commutateur créé mais introuvable.";
            }
            z.Switch = id.ToString();
            Sdn.Save();
            return null;
        }

        private static async Task<string> Ps(string title, string script)
        {
            var r = await HyperV.Ps(script);
            Journal.Note(title, script + (r.Ok ? "" : "\n" + r.Err), r.Ok ? JournalLevel.Success : JournalLevel.Error);
            return r.Ok ? null : r.Err.Trim();
        }

        // ---------- VM DNS ----------

        /// <summary>
        /// Crée la VM routeur : Debian 13 minimale, sortie sur le réseau choisi, qui porte aussi SSH. Sa carte sur la zone n'est ajoutée
        /// qu'après le premier démarrage : avec deux cartes, cloud-init pourrait chercher son adresse sur celle qui n'a pas de DHCP.
        /// </summary>
        public static async Task<string> CreateRouter(SdnZone z, string folder, Action<string> log, IProgress<double> progress, CancellationToken ct)
        {
            var error = await CreateRouterVm(z, folder, log, progress, ct);
            if (error != null)
            {
                return error;
            }
            error = await BootRouter(z, log, ct);
            if (error != null)
            {
                return error;
            }
            ct.ThrowIfCancellationRequested();
            return await Apply(z, log, ct);
        }

        /// <summary>Commutateur, image vérifiée puis disque et VM : la VM existe, éteinte. Pour l'assistant, qui suit chaque morceau à part.</summary>
        public static async Task<string> CreateRouterVm(SdnZone z, string folder, Action<string> log, IProgress<double> progress, CancellationToken ct)
        {
            if (Ghost != null)
            {
                return Ghost;
            }
            progress ??= new Progress<double>(_ => { }); // HyperV.BuildDisk la rapporte sans contrôle
            var s = await VmNet.Read();
            if (!(z.UplinkId is Guid up) || s.Nets.All(n => n.Id != up))
            {
                return "Choisissez le réseau de sortie du routeur (le Default Switch en général).";
            }
            var name = RouterName(z);
            if (s.Vms.Any(v => string.Equals(v.Name, name, StringComparison.OrdinalIgnoreCase)))
            {
                return "Une VM s'appelle déjà « " + name + " ».";
            }
            var bad = HyperV.CheckFolder(folder);
            if (bad != null)
            {
                return bad;
            }
            if (HyperV.DiskExists(folder, name))
            {
                return "Ce dossier contient déjà le disque d'une VM « " + name + " ».";
            }

            var error = await EnsureSwitch(z, s, log);
            if (error != null)
            {
                return error;
            }

            var os = OsCatalog.All.First(o => o.Id == RouterOs);
            log("Image " + os.Title + ", empreinte contrôlée sur le site officiel");
            var image = await Hangar.GetIso(os, null, log, ct, new Progress<(long Got, long Total)>(x =>
            {
                if (x.Total > 0)
                {
                    progress?.Report((double)x.Got / x.Total);
                }
            }));
            ct.ThrowIfCancellationRequested();

            log("Création de " + name + " : 1 vCPU, 1 Go, disque de 8 Go");
            var spec = new VmSpec { Name = name, Folder = folder, Cores = 1, MemoryGb = 1, DiskGb = 8, Switch = up, Boot = os.Boot };
            var id = await CloudVm.Create(spec, image, log, progress, ct);
            if (id == null)
            {
                return "La VM n'a pas pu être créée, voir la Boîte noire.";
            }
            z.Router = id.ToString();
            z.RouterMac = Sdn.NewMac();
            z.Applied = null;
            Sdn.Save();
            return null;
        }

        /// <summary>Premier démarrage de la VM DNS, jusqu'à ce qu'elle réponde en SSH. Sans effet si elle tourne déjà et répond.</summary>
        public static async Task<string> BootRouter(SdnZone z, Action<string> log, CancellationToken ct)
        {
            if (Ghost != null)
            {
                return Ghost;
            }
            if (!(z.RouterId is Guid id))
            {
                return "La zone n'a pas de VM DNS.";
            }
            log("Premier démarrage : compte vigie sans mot de passe, clé SSH propre à cette VM");
            var vm = (await HyperV.List()).FirstOrDefault(v => v.Id == id);
            if (vm == null)
            {
                return "La VM créée est introuvable dans Hyper-V.";
            }
            if (!vm.Running && !await HyperV.Start(vm))
            {
                return "La VM n'a pas démarré, voir la Boîte noire.";
            }
            ct.ThrowIfCancellationRequested();
            if (!await CloudVm.Finish(id, FirstBootSeconds))
            {
                return "Le routeur n'a pas répondu en SSH dans les " + FirstBootSeconds / 60 + " minutes. Ouvrez son écran dans l'onglet Machines virtuelles, puis Appliquer reprendra.";
            }
            return null;
        }

        // ---------- Application ----------

        /// <summary>Commutateur, carte trunk du routeur, puis configuration de dnsmasq, du routage et du pare-feu envoyée par SSH.</summary>
        public static async Task<string> Apply(SdnZone z, Action<string> log, CancellationToken ct)
        {
            if (Ghost != null)
            {
                return Ghost;
            }
            var bad = Sdn.Check(z, Sdn.Store.Zones);
            if (bad != null)
            {
                return bad;
            }
            var s = await VmNet.Read();
            var block = Sdn.Analyze(z, s).FirstOrDefault(f => f.Level == FindingLevel.Block);
            if (block != null)
            {
                return block.Title + " : " + block.Text;
            }

            var error = await EnsureSwitch(z, s, log);
            if (error != null)
            {
                return error;
            }
            if (!(z.RouterId is Guid router))
            {
                return null;
            }
            s = await VmNet.Read();
            var vm = s.Vms.FirstOrDefault(v => v.Id == router);
            if (vm == null)
            {
                return "La VM routeur de la zone est introuvable.";
            }
            if (!vm.Running)
            {
                return "Démarrez " + vm.Name + " : sa configuration s'envoie par SSH.";
            }

            var mine = s.Nics.Where(n => n.Vm == router).ToList();
            var lan = mine.FirstOrDefault(n => n.Switch == z.SwitchId) ?? mine.FirstOrDefault(n => z.RouterMac != null && n.Mac == Sdn.NormalizeMac(z.RouterMac));
            if (lan == null || lan.Switch != z.SwitchId || lan.Vlan != 0)
            {
                if (lan == null && vm.Generation == 1)
                {
                    return "Arrêtez " + vm.Name + " : une VM de génération 1 ne prend pas de carte à chaud.";
                }
                if (lan != null)
                {
                    z.RouterMac = lan.Mac;
                }
                z.RouterMac ??= Sdn.NewMac();
                log("Carte du routeur sur la zone, en mode trunk");
                error = await Ps("Carte trunk de " + vm.Name, Sdn.RouterNicScript(z, router, lan));
                if (error != null)
                {
                    return error;
                }
                Sdn.Save();
                s = await VmNet.Read();
            }
            else if (lan.Mac != Sdn.NormalizeMac(z.RouterMac))
            {
                z.RouterMac = lan.Mac;
                Sdn.Save();
            }

            var uplink = s.Nics.FirstOrDefault(n => n.Vm == router && n.Switch != z.SwitchId && n.Ip != null);
            if (uplink == null)
            {
                return vm.Name + " n'a pas d'adresse connue sur son réseau de sortie : attendez la fin de son démarrage.";
            }
            var members = Sdn.Members(z, s);
            var script = Sdn.RouterScript(z, members, uplink.Mac, z.RouterMac);
            log("Envoi de la configuration à " + vm.Name + " (" + uplink.Ip + ") : dnsmasq, routage et pare-feu");
            var user = VmNet.SshUser(router) ?? CloudSeed.Account;
            var r = await DockerProbe.RunPinned(uplink.Ip, user, GuestNet.Remote(script, true), VmKeys.Options(router), 600);
            ct.ThrowIfCancellationRequested();
            var ok = r.Out.Contains(Sdn.DoneMark);
            var tail = string.Join("\n", (r.Err + "\n" + r.Out).Replace("\r", "").Split('\n').Where(l => l.Length > 0 && !l.StartsWith("::vigie-step", StringComparison.Ordinal)).Reverse().Take(12).Reverse());
            Journal.Note("Configuration de la zone " + z.Id + " envoyée à " + vm.Name, tail, ok ? JournalLevel.Success : JournalLevel.Error);
            if (!ok)
            {
                return "Le routeur a refusé la configuration : " + (tail.Length > 0 ? tail : "pas de réponse SSH.");
            }
            z.Applied = Sdn.RouterConfigKey(z, members);
            Sdn.Save();
            return null;
        }

        // ---------- VM rattachées ----------

        /// <summary>
        /// Rattache une VM à un réseau de la zone, par une carte de plus ou en déplaçant l'une des siennes, puis renvoie la configuration
        /// au routeur pour que son nom entre dans le DNS. Une VM créée par Vigie reçoit aussi le DHCP sur cette carte, par SSH.
        /// </summary>
        public static async Task<string> Attach(SdnZone z, VmInfo vm, SdnVnet v, VmNic move, Action<string> log, CancellationToken ct)
        {
            if (z.SwitchId == null)
            {
                return "Appliquez d'abord la zone : son commutateur n'existe pas encore.";
            }
            if (move == null && !vm.Off && (vm.Generation == 1 || vm.Saved || vm.Paused))
            {
                return vm.Generation == 1 ? "Arrêtez " + vm.Name + " : une VM de génération 1 ne prend pas de carte à chaud." : "Reprenez ou arrêtez " + vm.Name + " : ses cartes sont figées.";
            }
            var before = await VmNet.Read();
            var reach = before.Nics.FirstOrDefault(n => n.Vm == vm.Id && n.Ip != null && (move == null || n.Id != move.Id))?.Ip;
            var mac = move != null && Sdn.IsValidMac(move.Mac) ? move.Mac : Sdn.NewMac();

            log((move != null ? "Déplacement de la carte " + move.Name : "Nouvelle carte") + " de " + vm.Name + " sur " + v.Id + " (VLAN " + v.Tag + ")");
            var error = await Ps("Rattachement de " + vm.Name + " à " + v.Id, Sdn.AttachScript(z, vm.Id, v, move, mac));
            if (error != null)
            {
                return error;
            }

            error = await Apply(z, log, ct);
            if (error != null)
            {
                return "Carte posée, mais le routeur n'a pas suivi : " + error;
            }

            var user = VmNet.SshUser(vm.Id);
            if (move == null && vm.Running && reach != null && user != null && VmKeys.Options(vm.Id) != null)
            {
                log("DHCP sur la nouvelle carte de " + vm.Name);
                var r = await DockerProbe.RunPinned(reach, user, GuestNet.Remote(Sdn.GuestDhcpScript(mac), true), VmKeys.Options(vm.Id), 60);
                var ok = r.Out.Contains(Sdn.DoneMark);
                Journal.Note("DHCP sur la carte SDN de " + vm.Name, (r.Err + r.Out).Trim(), ok ? JournalLevel.Success : JournalLevel.Warning);
                if (!ok)
                {
                    return "Carte rattachée. Dans la VM, activez le DHCP sur la nouvelle interface (" + Sdn.ColonMac(mac) + ").";
                }
            }
            return null;
        }

        public static async Task<string> Detach(SdnZone z, SdnMember m, Action<string> log, CancellationToken ct)
        {
            // Une carte ajoutée par Vigie disparaît ; une carte d'origine reste, débranchée, pour que l'invité garde son interface.
            var added = (m.Nic.Name ?? "").StartsWith(z.SwitchName, StringComparison.Ordinal);
            var canRemove = added && (m.Vm.Off || m.Vm.Running && m.Vm.Generation == 2);
            log((canRemove ? "Retrait de la carte " : "Débranchement de la carte ") + m.Nic.Name + " de " + m.Vm.Name);
            var error = await Ps("Détachement de " + m.Vm.Name + " de la zone " + z.Id, Sdn.DetachScript(m.Vm.Id, m.Nic, canRemove));
            if (error != null)
            {
                return error;
            }
            z.Hosts.RemoveAll(h => h.Mac == Sdn.NormalizeMac(m.Nic.Mac));
            Sdn.Save();
            return z.RouterId != null ? await Apply(z, log, ct) : null;
        }

        public static async Task<(List<SdnLease> Leases, string Error)> Leases(SdnZone z)
        {
            if (Ghost != null || !(z.RouterId is Guid router))
            {
                return (new List<SdnLease>(), Ghost);
            }
            var s = await VmNet.Read();
            var ip = s.Nics.FirstOrDefault(n => n.Vm == router && n.Switch != z.SwitchId && n.Ip != null)?.Ip;
            if (ip == null)
            {
                return (new List<SdnLease>(), "Routeur injoignable : adresse inconnue.");
            }
            try
            {
                var r = await DockerProbe.RunPinned(ip, VmNet.SshUser(router) ?? CloudSeed.Account, "cat " + Sdn.LeaseFile + " 2>/dev/null; true", VmKeys.Options(router), 15);
                return r.Ok ? (Sdn.ParseLeases(r.Out), null) : (new List<SdnLease>(), "Lecture des baux impossible : " + r.Err.Trim());
            }
            catch (ArgumentException ex)
            {
                return (new List<SdnLease>(), ex.Message);
            }
        }

        /// <summary>Débranche les cartes de la zone et supprime son commutateur. La VM routeur reste : on la supprime dans l'onglet Machines virtuelles.</summary>
        public static async Task<string> Delete(SdnZone z)
        {
            if (z.SwitchId != null)
            {
                var error = await Ps("Suppression de la zone " + z.Id, Sdn.DeleteSwitchScript(z));
                if (error != null)
                {
                    return error;
                }
            }
            Sdn.Store.Zones.Remove(z);
            Sdn.Save();
            return null;
        }
    }
}

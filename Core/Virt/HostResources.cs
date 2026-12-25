using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace Vigie.Core.Virt
{
    /// <summary>Processeurs, mémoire et écran d'une VM. Les tailles sont en Mo, comme dans le Gestionnaire Hyper-V.</summary>
    public sealed class VmRes
    {
        public Guid Id;
        public string Name, State;
        public int Cores, StartupMb, MinMb, MaxMb;
        public bool Dynamic;
        public long AssignedMb, DemandMb;

        /// <summary>0 : comme l'hôte.</summary>
        public int ThreadsPerCore;

        // Valeurs par défaut de Hyper-V. Limite et réserve en pour cent des processeurs de la VM.
        public int CpuLimit = 100, CpuReserve, CpuWeight = 100, MemoryBuffer = 20, MemoryPriority = 50;

        public string DisplayMode = VmTuning.DisplayDefault;
        public int DisplayWidth, DisplayHeight;

        public bool Off => State == "Off";
        public bool Running => State == "Running";

        /// <summary>Ce que la VM peut prendre à l'hôte au plus fort.</summary>
        public int PeakMb => Dynamic ? Math.Max(MaxMb, StartupMb) : StartupMb;

        public VmRes Copy() => (VmRes)MemberwiseClone();
    }

    /// <summary>
    /// Budget des ressources de l'hôte partagé entre VM Hyper-V et WSL : lecture, contrôle avant changement et application. Les scripts
    /// ne reçoivent que des nombres et le GUID de la VM, jamais un nom.
    /// </summary>
    public static class HostResources
    {
        public static int HostCpus => Environment.ProcessorCount;
        public static long HostMb => Telemetry.RamTotal > 0 ? Telemetry.RamTotal >> 20 : (long)WslConfig.HostGb << 10;

        /// <summary>Part de la mémoire que Vigie conseille de laisser à Windows et aux applications.</summary>
        public const double KeepForHost = 0.25;

        /// <summary>Réglages de toutes les VM, ou d'une seule.</summary>
        public static async Task<List<VmRes>> Read(Guid? only = null)
        {
            var source = "Get-VM";
            if (only is Guid id)
            {
                source += " -Id '" + id + "'";
            }
            var rows = await HyperV.Rows(source + " | ForEach-Object { $m = Get-VMMemory -VM $_; $c = Get-VMProcessor -VM $_; $d = Get-VMVideo -VM $_; @{ Id = $_.Id.ToString(); Name = $_.Name; State = $_.State.ToString(); Cores = $_.ProcessorCount; "
                + "Startup = [long]($m.Startup / 1MB); Dyn = $m.DynamicMemoryEnabled; Min = [long]($m.Minimum / 1MB); Max = [long]($m.Maximum / 1MB); "
                + "Threads = $c.HwThreadCountPerCore; Limit = $c.Maximum; Reserve = $c.Reserve; Weight = $c.RelativeWeight; Buffer = $m.Buffer; Priority = $m.Priority; "
                + "Display = $d.ResolutionType.ToString(); Width = [int]$d.HorizontalResolution; Height = [int]$d.VerticalResolution; "
                + "Assigned = [long]($_.MemoryAssigned / 1MB); Demand = [long]($_.MemoryDemand / 1MB) } }").ConfigureAwait(false);
            return rows.Where(r => Guid.TryParse(r.S("Id"), out _)).Select(r => new VmRes
            {
                Id = Guid.Parse(r.S("Id")),
                Name = r.S("Name"),
                State = r.S("State"),
                Cores = (int)r.N("Cores"),
                StartupMb = (int)r.N("Startup"),
                Dynamic = r.B("Dyn"),
                MinMb = (int)r.N("Min"),
                MaxMb = (int)Math.Min(int.MaxValue, r.N("Max")),
                AssignedMb = r.L("Assigned"),
                DemandMb = r.L("Demand"),
                ThreadsPerCore = (int)r.N("Threads"),
                CpuLimit = (int)r.N("Limit"),
                CpuReserve = (int)r.N("Reserve"),
                CpuWeight = (int)r.N("Weight"),
                MemoryBuffer = (int)r.N("Buffer"),
                MemoryPriority = (int)r.N("Priority"),
                DisplayMode = r.S("Display"),
                DisplayWidth = (int)r.N("Width"),
                DisplayHeight = (int)r.N("Height")
            }).OrderBy(v => v.Name).ToList();
        }

        /// <summary>Hyper-V veut des multiples de 2 Mo.</summary>
        public static int Even(int mb) => mb + (mb & 1);

        /// <summary>Réglages proposés pour une VM : mémoire dynamique bornée, plafond à un quart de l'hôte, cœurs à la moitié de l'hôte.</summary>
        public static VmRes Suggest(VmRes vm)
        {
            var s = vm.Copy();
            var quarter = (int)Math.Max(1024, HostMb / 4);
            s.Dynamic = true;
            s.StartupMb = Even(Math.Min(Math.Max(vm.StartupMb, 1024), quarter));
            s.MinMb = Even(Math.Min(512, s.StartupMb));
            s.MaxMb = Even(Math.Max(s.StartupMb, Math.Min(quarter, Math.Max(vm.MaxMb > 0 && vm.Dynamic ? vm.MaxMb : 0, s.StartupMb * 2))));
            s.Cores = Math.Max(1, Math.Min(vm.Cores, Math.Max(2, HostCpus / 2)));
            return s;
        }

        /// <summary>Ce que Hyper-V refusera, ou ce qui gênera le poste, avant tout changement.</summary>
        public static List<Finding> Check(VmRes was, VmRes now)
        {
            var found = new List<Finding>();
            if (now.Cores < 1 || now.Cores > HostCpus)
            {
                found.Add(new Finding { Level = FindingLevel.Block, Title = "Processeurs : entre 1 et " + HostCpus, Text = "Une VM ne peut pas avoir plus de processeurs virtuels que l'hôte n'a de processeurs logiques." });
            }
            if (now.StartupMb < 32 || now.StartupMb > HostMb)
            {
                found.Add(new Finding { Level = FindingLevel.Block, Title = "Mémoire au démarrage hors bornes", Text = "Entre 32 Mo et " + HostMb + " Mo." });
            }
            if (now.Dynamic)
            {
                if (now.MinMb < 32 || now.MinMb > now.StartupMb)
                {
                    found.Add(new Finding { Level = FindingLevel.Block, Title = "Minimum incohérent", Text = "Le minimum va de 32 Mo à la mémoire au démarrage." });
                }
                if (now.MaxMb < now.StartupMb || now.MaxMb > HostMb)
                {
                    found.Add(new Finding { Level = FindingLevel.Block, Title = "Maximum incohérent", Text = "Le maximum va de la mémoire au démarrage à la mémoire de l'hôte (" + HostMb + " Mo)." });
                }
            }
            found.AddRange(VmTuning.Check(was, now));
            var needsStop = VmTuning.NeedsStop(was, now);
            if (needsStop.Count > 0)
            {
                found.Add(new Finding { Level = FindingLevel.Block, Title = "VM à arrêter : " + string.Join(", ", needsStop), Text = "Hyper-V ne change ces réglages que VM arrêtée." });
            }
            else if (was.Running && !was.Dynamic && now.StartupMb != was.StartupMb)
            {
                found.Add(new Finding { Level = FindingLevel.Info, Title = "Mémoire changée à chaud", Text = "L'invité doit le gérer : Windows 10, Windows Server 2016 ou un Linux récent. Hyper-V refuse sinon, sans dommage." });
            }
            if (now.PeakMb > HostMb * (1 - KeepForHost))
            {
                found.Add(new Finding { Level = FindingLevel.Warn, Title = "Plus des trois quarts de la mémoire de l'hôte", Text = "Windows manquera de mémoire quand la VM sera au plus haut." });
            }
            if (!now.Dynamic && now.StartupMb >= 4096)
            {
                found.Add(new Finding { Level = FindingLevel.Info, Title = "Mémoire fixe", Text = "La mémoire dynamique rend à l'hôte ce que la VM n'utilise pas. Elle ne convient pas à certains logiciels, comme les bases tenues entièrement en mémoire." });
            }
            return found;
        }

        /// <summary>Script de changement : uniquement les réglages modifiés, sur la VM désignée par son GUID.</summary>
        public static string ApplyScript(VmRes was, VmRes now)
        {
            var vm = "(Get-VM -Id '" + now.Id + "')";
            var b = new StringBuilder("$v = " + vm + ";");
            string Mb(int mb) => ((long)Even(mb) << 20).ToString(CultureInfo.InvariantCulture);
            b.Append(VmTuning.ProcessorScript(was, now));

            var memory = new StringBuilder();
            if (now.Dynamic != was.Dynamic)
            {
                memory.Append(" -DynamicMemoryEnabled $" + (now.Dynamic ? "true" : "false"));
            }
            if (now.StartupMb != was.StartupMb)
            {
                memory.Append(" -StartupBytes " + Mb(now.StartupMb));
            }
            if (now.Dynamic && (!was.Dynamic || now.MinMb != was.MinMb))
            {
                memory.Append(" -MinimumBytes " + Mb(now.MinMb));
            }
            if (now.Dynamic && (!was.Dynamic || now.MaxMb != was.MaxMb))
            {
                memory.Append(" -MaximumBytes " + Mb(now.MaxMb));
            }
            if (now.Dynamic && now.MemoryBuffer != was.MemoryBuffer)
            {
                memory.Append(" -Buffer " + now.MemoryBuffer.ToString(CultureInfo.InvariantCulture));
            }
            if (now.MemoryPriority != was.MemoryPriority)
            {
                memory.Append(" -Priority " + now.MemoryPriority.ToString(CultureInfo.InvariantCulture));
            }
            if (memory.Length > 0)
            {
                b.Append("Set-VMMemory -VM $v" + memory + ";");
            }

            b.Append(VmTuning.DisplayScript(was, now));
            return b.ToString();
        }

        public static async Task<bool> Apply(VmRes was, VmRes now)
        {
            if (Check(was, now).Any(f => f.Level == FindingLevel.Block))
            {
                return false;
            }
            var script = ApplyScript(was, now);
            var r = await HyperV.Ps(script);
            Journal.Note("Ressources de " + now.Name, script + "\n" + r.Out + r.Err, r.Ok ? JournalLevel.Success : JournalLevel.Error);
            return r.Ok;
        }

        /// <summary>Vue d'ensemble : ce que VM et WSL peuvent prendre ensemble au plus fort, face à ce qu'il faut laisser à Windows.</summary>
        public static List<Finding> Budget(List<VmRes> vms, WslLimits wsl)
        {
            var found = new List<Finding>();
            var host = HostMb;
            var wslCap = (long)(wsl?.MemoryGb ?? Math.Max(1, WslConfig.HostGb / 2)) << 10;
            var running = vms.Where(v => !v.Off).ToList();
            var peak = running.Sum(v => (long)v.PeakMb) + wslCap;
            if (peak > host * (1 - KeepForHost))
            {
                found.Add(new Finding
                {
                    Level = peak > host ? FindingLevel.Block : FindingLevel.Warn,
                    Title = "Mémoire promise : " + Fmt.Size(peak << 20) + " sur " + Fmt.Size(host << 20),
                    Text = "VM en marche au plus haut et plafond de WSL" + (wsl?.MemoryGb == null ? " (la moitié de l'hôte par défaut)" : "") + ". Baissez des maximums ou le plafond de WSL pour garder un quart de la mémoire à Windows."
                });
            }
            if (wsl?.MemoryGb == null && WslConfig.HostGb >= 16)
            {
                found.Add(new Finding { Level = FindingLevel.Info, Title = "WSL sans plafond réglé", Text = "Par défaut, WSL peut prendre la moitié de la mémoire, et Docker Desktop tourne dedans. Un plafond se règle à droite." });
            }
            var cores = running.Sum(v => v.Cores);
            if (cores > HostCpus * 2)
            {
                found.Add(new Finding { Level = FindingLevel.Warn, Title = cores + " processeurs virtuels pour " + HostCpus + " logiques", Text = "Les VM se disputeront le processeur sous charge." });
            }
            foreach (var v in running.Where(v => !v.Dynamic && v.StartupMb >= 4096 && v.DemandMb > 0 && v.DemandMb < v.StartupMb / 2))
            {
                found.Add(new Finding { Level = FindingLevel.Info, Title = v.Name + " : mémoire peu utilisée", Text = "Elle en demande " + Fmt.Size(v.DemandMb << 20) + " sur " + Fmt.Size((long)v.StartupMb << 20) + " fixes. La mémoire dynamique rendrait le reste à l'hôte." });
            }
            return found;
        }
    }
}

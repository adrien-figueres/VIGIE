using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Management;
using System.Text;
using System.Threading.Tasks;

namespace Vigie.Core.Virt
{
    /// <summary>Taille d'écran en pixels.</summary>
    public sealed class ScreenSize
    {
        public ScreenSize(int width, int height)
        {
            Width = width;
            Height = height;
        }

        public int Width { get; }
        public int Height { get; }

        // Le gabarit de ComboBox du thème affiche la sélection par ToString.
        public override string ToString()
        {
            return Width + " × " + Height;
        }
    }

    /// <summary>Fin d'un changement de réglages, pour dire à l'utilisateur dans quel état est sa VM.</summary>
    public enum TuningOutcome
    {
        Applied,
        Refused,          // rien de plus n'a changé, la VM est dans son état d'origine
        NotStopped,       // l'invité ne s'est pas éteint : rien n'a été tenté
        RolledBack,       // la VM ne démarrait plus : anciens réglages remis, VM repartie
        LeftStopped       // la VM n'a pas pu repartir, même avec ses anciens réglages
    }

    /// <summary>
    /// Processeur et écran d'une VM, en complément de la mémoire traitée par <see cref="HostResources"/> : contrôle, script et
    /// application, à chaud ou avec un arrêt propre. Règles vérifiées sur Hyper-V : limite, réserve et priorités se changent en marche ;
    /// cœurs, threads par cœur et résolution demandent une VM arrêtée.
    /// </summary>
    public static class VmTuning
    {
        /// <summary>Au-delà, l'invité attend sans doute une réponse sur son écran : on rend la main.</summary>
        public const int ShutdownSeconds = 300;

        public const int MinWidth = 640;
        public const int MinHeight = 480;
        public const int MaxWidth = 7680;
        public const int MaxHeight = 4320;

        /// <summary>Noms de l'énumération ResolutionType de Hyper-V : les seuls qui entrent dans un script.</summary>
        public const string DisplayDefault = "Default";
        public const string DisplaySingle = "Single";
        public const string DisplayMaximum = "Maximum";

        public static readonly ScreenSize[] CommonSizes =
        {
            new ScreenSize(1024, 768),
            new ScreenSize(1280, 720),
            new ScreenSize(1366, 768),
            new ScreenSize(1600, 900),
            new ScreenSize(1920, 1080),
            new ScreenSize(1920, 1200),
            new ScreenSize(2560, 1440),
            new ScreenSize(3440, 1440),
            new ScreenSize(3840, 2160)
        };

        private static readonly Lazy<int> HostThreadsPerCoreReader = new Lazy<int>(ReadHostThreadsPerCore);

        /// <summary>2 si l'hôte a au moins un cœur à deux threads, 1 sinon : Hyper-V refuse d'en donner plus à une VM.</summary>
        public static int HostThreadsPerCore
        {
            get { return HostThreadsPerCoreReader.Value; }
        }

        private static int ReadHostThreadsPerCore()
        {
            long coreCount = 0;
            long threadCount = 0;

            try
            {
                using (ManagementObjectSearcher searcher = new ManagementObjectSearcher("SELECT NumberOfCores, NumberOfLogicalProcessors FROM Win32_Processor"))
                {
                    foreach (ManagementBaseObject processor in searcher.Get())
                    {
                        using (processor)
                        {
                            coreCount += Convert.ToInt64(processor["NumberOfCores"], CultureInfo.InvariantCulture);
                            threadCount += Convert.ToInt64(processor["NumberOfLogicalProcessors"], CultureInfo.InvariantCulture);
                        }
                    }
                }
            }
            catch (ManagementException)
            {
                return 2; // sonde muette : Hyper-V dira non plutôt que Vigie à tort
            }

            if (threadCount > coreCount)
            {
                return 2;
            }
            return 1;
        }

        // ---------- Contrôle ----------

        public static bool IsValidSize(int width, int height)
        {
            bool widthFits = width >= MinWidth && width <= MaxWidth && width % 2 == 0;
            bool heightFits = height >= MinHeight && height <= MaxHeight && height % 2 == 0;

            return widthFits && heightFits;
        }

        private static bool DisplayChanged(VmRes current, VmRes wanted)
        {
            if (current.DisplayMode != wanted.DisplayMode)
            {
                return true;
            }
            if (wanted.DisplayMode == DisplayDefault)
            {
                return false;
            }
            return current.DisplayWidth != wanted.DisplayWidth || current.DisplayHeight != wanted.DisplayHeight;
        }

        /// <summary>Réglages de ce changement que Hyper-V refuse tant que la VM n'est pas arrêtée. Vide : tout s'applique à chaud.</summary>
        public static List<string> NeedsStop(VmRes current, VmRes wanted)
        {
            List<string> reasons = new List<string>();

            if (current.Off)
            {
                return reasons;
            }
            if (wanted.Cores != current.Cores)
            {
                reasons.Add("nombre de cœurs");
            }
            if (wanted.ThreadsPerCore != current.ThreadsPerCore)
            {
                reasons.Add("threads par cœur");
            }
            if (DisplayChanged(current, wanted))
            {
                reasons.Add("résolution de l'écran");
            }
            if (wanted.Dynamic != current.Dynamic)
            {
                reasons.Add("passage entre mémoire fixe et dynamique");
            }
            else if (wanted.StartupMb != current.StartupMb && (current.Dynamic || !current.Running))
            {
                reasons.Add("mémoire au démarrage");
            }
            if (current.Dynamic && wanted.Dynamic && wanted.MinMb > current.MinMb)
            {
                reasons.Add("minimum de mémoire à la hausse");
            }
            if (current.Dynamic && wanted.Dynamic && wanted.MaxMb < current.MaxMb)
            {
                reasons.Add("maximum de mémoire à la baisse");
            }
            return reasons;
        }

        /// <summary>Valeurs hors bornes, quel que soit l'état de la VM.</summary>
        public static List<Finding> Check(VmRes current, VmRes wanted)
        {
            List<Finding> findings = new List<Finding>();

            if (wanted.ThreadsPerCore < 0 || wanted.ThreadsPerCore > HostThreadsPerCore && wanted.ThreadsPerCore != current.ThreadsPerCore)
            {
                AddBlock(findings, "Threads par cœur : " + HostThreadsPerCore + " au plus", "Une VM ne peut pas avoir plus de threads par cœur que le processeur de l'hôte.");
            }
            if (wanted.ThreadsPerCore > 1 && wanted.Cores % wanted.ThreadsPerCore != 0)
            {
                findings.Add(new Finding
                {
                    Level = FindingLevel.Warn,
                    Title = "Processeurs virtuels impairs",
                    Text = "Avec 2 threads par cœur, un nombre pair de processeurs virtuels remplit des cœurs entiers."
                });
            }
            if (wanted.CpuLimit < 1 || wanted.CpuLimit > 100)
            {
                AddBlock(findings, "Limite processeur : de 1 à 100 %", null);
            }
            if (wanted.CpuReserve < 0 || wanted.CpuReserve > 100 || wanted.CpuReserve > wanted.CpuLimit)
            {
                AddBlock(findings, "Réserve processeur : de 0 % à la limite", null);
            }
            if (wanted.CpuWeight < 1 || wanted.CpuWeight > 10000)
            {
                AddBlock(findings, "Priorité processeur : de 1 à 10000", "100 est la valeur normale. Une VM à 200 obtient deux fois plus de temps quand le processeur est saturé.");
            }
            if (wanted.MemoryPriority < 0 || wanted.MemoryPriority > 100)
            {
                AddBlock(findings, "Priorité mémoire : de 0 à 100", null);
            }
            if (wanted.Dynamic && (wanted.MemoryBuffer < 5 || wanted.MemoryBuffer > 2000))
            {
                AddBlock(findings, "Tampon mémoire : de 5 à 2000 %", null);
            }
            if (!IsKnownDisplayMode(wanted.DisplayMode))
            {
                AddBlock(findings, "Mode d'écran inconnu", null);
            }
            else if (wanted.DisplayMode != DisplayDefault && !IsValidSize(wanted.DisplayWidth, wanted.DisplayHeight))
            {
                AddBlock(findings, "Résolution refusée", "De " + MinWidth + " × " + MinHeight + " à " + MaxWidth + " × " + MaxHeight + ", en nombres pairs.");
            }
            return findings;
        }

        private static void AddBlock(List<Finding> findings, string title, string text)
        {
            findings.Add(new Finding { Level = FindingLevel.Block, Title = title, Text = text });
        }

        private static bool IsKnownDisplayMode(string mode)
        {
            return mode == DisplayDefault || mode == DisplaySingle || mode == DisplayMaximum;
        }

        // ---------- Script ----------

        private static string Number(int value)
        {
            return value.ToString(CultureInfo.InvariantCulture);
        }

        /// <summary>Un seul appel pour tout le processeur : limite et réserve dépendent l'une de l'autre.</summary>
        internal static string ProcessorScript(VmRes current, VmRes wanted)
        {
            StringBuilder options = new StringBuilder();

            if (wanted.Cores != current.Cores)
            {
                options.Append(" -Count " + Number(wanted.Cores));
            }
            if (wanted.ThreadsPerCore != current.ThreadsPerCore)
            {
                options.Append(" -HwThreadCountPerCore " + Number(wanted.ThreadsPerCore));
            }
            if (wanted.CpuLimit != current.CpuLimit)
            {
                options.Append(" -Maximum " + Number(wanted.CpuLimit));
            }
            if (wanted.CpuReserve != current.CpuReserve)
            {
                options.Append(" -Reserve " + Number(wanted.CpuReserve));
            }
            if (wanted.CpuWeight != current.CpuWeight)
            {
                options.Append(" -RelativeWeight " + Number(wanted.CpuWeight));
            }

            if (options.Length == 0)
            {
                return "";
            }
            return "Set-VMProcessor -VM $v" + options + ";";
        }

        internal static string DisplayScript(VmRes current, VmRes wanted)
        {
            if (!DisplayChanged(current, wanted))
            {
                return "";
            }
            if (!IsKnownDisplayMode(wanted.DisplayMode))
            {
                throw new ArgumentException("Mode d'écran inconnu.");
            }
            if (wanted.DisplayMode == DisplayDefault)
            {
                return "Set-VMVideo -VM $v -ResolutionType " + DisplayDefault + ";";
            }
            return "Set-VMVideo -VM $v -ResolutionType " + wanted.DisplayMode
                + " -HorizontalResolution " + Number(wanted.DisplayWidth)
                + " -VerticalResolution " + Number(wanted.DisplayHeight) + ";";
        }

        // ---------- Application ----------

        private static VmRes AsStopped(VmRes settings)
        {
            VmRes stopped = settings.Copy();

            stopped.State = "Off";
            return stopped;
        }

        /// <summary>Contrôle complet : l'état de la VM ne compte pas si l'arrêt est accepté.</summary>
        public static List<Finding> CheckAll(VmRes current, VmRes wanted, bool stopAccepted)
        {
            if (stopAccepted)
            {
                return HostResources.Check(AsStopped(current), wanted);
            }
            return HostResources.Check(current, wanted);
        }

        /// <summary>
        /// Applique à chaud, ou arrête proprement la VM, applique et la redémarre. Une VM qui tournait ne reste pas arrêtée à cause d'un
        /// réglage : si elle ne repart pas, les anciens réglages sont remis.
        /// </summary>
        public static async Task<TuningOutcome> Apply(VmRes current, VmRes wanted, bool restart, int shutdownSeconds = ShutdownSeconds)
        {
            VmInfo machine = new VmInfo { Id = current.Id, Name = current.Name };
            VmRes stopped;
            bool applied;

            if (!restart)
            {
                applied = await HostResources.Apply(current, wanted);
                if (applied)
                {
                    return TuningOutcome.Applied;
                }
                return TuningOutcome.Refused;
            }

            if (HasBlock(CheckAll(current, wanted, true)))
            {
                return TuningOutcome.Refused;
            }
            if (!await HyperV.ShutdownWithin(machine, shutdownSeconds))
            {
                return TuningOutcome.NotStopped;
            }
            stopped = (await HostResources.Read(current.Id)).FirstOrDefault();
            if (stopped == null || !stopped.Off)
            {
                return TuningOutcome.NotStopped;
            }

            applied = await HostResources.Apply(stopped, wanted);
            if (applied && await HyperV.Start(machine))
            {
                return TuningOutcome.Applied;
            }
            return await RestoreAndStart(machine, stopped, applied);
        }

        private static async Task<TuningOutcome> RestoreAndStart(VmInfo machine, VmRes original, bool wasApplied)
        {
            VmRes actual = (await HostResources.Read(machine.Id)).FirstOrDefault();

            // Un script refusé au milieu a pu changer une partie des réglages : l'état réel est relu avant de revenir en arrière.
            if (actual != null && actual.Off)
            {
                await HostResources.Apply(actual, original);
            }
            if (!await HyperV.Start(machine))
            {
                return TuningOutcome.LeftStopped;
            }
            if (wasApplied)
            {
                return TuningOutcome.RolledBack;
            }
            return TuningOutcome.Refused;
        }

        public static bool HasBlock(List<Finding> findings)
        {
            foreach (Finding finding in findings)
            {
                if (finding.Level == FindingLevel.Block)
                {
                    return true;
                }
            }
            return false;
        }
    }
}

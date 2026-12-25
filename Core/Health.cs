using System;
using System.Collections.Generic;
using System.Diagnostics.Eventing.Reader;
using System.IO;
using System.Linq;
using System.Management;
using System.Threading.Tasks;
using Microsoft.Win32;

namespace Vigie.Core
{
    public enum SignalLevel { Good, Warn, Bad }

    public sealed class Signal
    {
        public SignalLevel Level { get; set; }
        public string Title { get; set; }
        public string Detail { get; set; }
        public string Page { get; set; }
        public string Glyph => Level == SignalLevel.Good ? "" : Level == SignalLevel.Warn ? "" : "";
    }

    public sealed class MachineInfo
    {
        public string Host = Environment.MachineName, User = Environment.UserDomainName + "\\" + Environment.UserName;
        public string Os = "Windows", Build = "", Model = "", Cpu = "", Bios = "", Serial = "", Domain = "", Gpu = "";
        public int Cores;
        public DateTime? Installed;
    }

    /// <summary>Tour de garde rapide de la machine : produit le score du Pont et la liste des signaux.</summary>
    public static class Health
    {
        public static List<Signal> Signals { get; private set; } = new List<Signal>();
        public static int Score { get; private set; } = -1;
        public static MachineInfo Machine { get; private set; } = new MachineInfo();
        public static int RecentErrors { get; private set; }
        public static bool Ready => Score >= 0;
        public static event Action Updated;

        public static async Task Refresh()
        {
            await Task.Run(() =>
            {
                Machine = ReadMachine();
                var list = new List<Signal>();
                Try(() => Disks(list));
                Try(() => PendingReboot(list));
                Try(() => Uptime(list));
                Try(() => EventErrors(list));
                Try(() => Dumps(list));
                Try(() => Devices(list));
                DefenderAndUpdates(list).Wait();

                var penalty = list.Sum(s => s.Level == SignalLevel.Bad ? 18 : s.Level == SignalLevel.Warn ? 6 : 0);
                Score = Math.Max(0, 100 - penalty);
                Signals = list.OrderByDescending(s => s.Level).ToList();
            });
            Updated?.Invoke();
        }

        private static void Try(Action a)
        {
            try
            {
                a();
            }
            catch { }
        }

        private static void Add(List<Signal> l, SignalLevel lvl, string title, string detail, string page)
            => l.Add(new Signal { Level = lvl, Title = title, Detail = detail, Page = page });

        private static MachineInfo ReadMachine()
        {
            var m = new MachineInfo();
            Try(() =>
            {
                using var k = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion");
                var build = k.GetValue("CurrentBuildNumber")?.ToString() ?? "";
                var product = k.GetValue("ProductName")?.ToString() ?? "Windows";
                // ProductName reste figé sur « Windows 10 » sous Windows 11 : le numéro de build fait foi.
                if (int.TryParse(build, out var b) && b >= 22000)
                {
                    product = product.Replace("Windows 10", "Windows 11");
                }
                m.Os = product + " " + k.GetValue("DisplayVersion");
                m.Build = build + "." + k.GetValue("UBR");
                if (k.GetValue("InstallDate") is int d)
                {
                    m.Installed = DateTimeOffset.FromUnixTimeSeconds(d).LocalDateTime;
                }
            });
            Try(() =>
            {
                foreach (var o in Query("SELECT Manufacturer,Model,Domain,PartOfDomain FROM Win32_ComputerSystem"))
                {
                    m.Model = (o["Manufacturer"] + " " + o["Model"]).Trim();
                    m.Domain = (bool)o["PartOfDomain"] ? o["Domain"]?.ToString() : "Groupe de travail";
                }
                foreach (var o in Query("SELECT Name,NumberOfLogicalProcessors FROM Win32_Processor"))
                {
                    m.Cpu = o["Name"]?.ToString().Trim();
                    m.Cores = Convert.ToInt32(o["NumberOfLogicalProcessors"]);
                }
                foreach (var o in Query("SELECT SMBIOSBIOSVersion,SerialNumber FROM Win32_BIOS"))
                {
                    m.Bios = o["SMBIOSBIOSVersion"]?.ToString();
                    m.Serial = o["SerialNumber"]?.ToString();
                }
                m.Gpu = string.Join(" + ", Query("SELECT Name FROM Win32_VideoController").Select(o => o["Name"]?.ToString()));
            });
            return m;
        }

        public static List<ManagementBaseObject> Query(string wql, string scope = @"root\cimv2")
        {
            using var s = new ManagementObjectSearcher(scope, wql);
            return s.Get().Cast<ManagementBaseObject>().ToList();
        }

        private static void Disks(List<Signal> l)
        {
            foreach (var d in DriveInfo.GetDrives().Where(d => d.DriveType == DriveType.Fixed && d.IsReady))
            {
                var free = (double)d.AvailableFreeSpace / d.TotalSize;
                if (free < .10)
                {
                    Add(l, SignalLevel.Bad, "Disque " + d.Name.TrimEnd('\\') + " presque plein", Fmt.Size(d.AvailableFreeSpace) + " libres (" + Fmt.Pct(free) + ")", "clean");
                }
                else if (free < .20)
                {
                    Add(l, SignalLevel.Warn, "Disque " + d.Name.TrimEnd('\\') + " se remplit", Fmt.Size(d.AvailableFreeSpace) + " libres (" + Fmt.Pct(free) + ")", "disks");
                }
            }
        }

        private static void PendingReboot(List<Signal> l)
        {
            var pending =
                Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Component Based Servicing\RebootPending") != null ||
                Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\WindowsUpdate\Auto Update\RebootRequired") != null;
            if (pending)
            {
                Add(l, SignalLevel.Warn, "Redémarrage en attente", "Des mises à jour attendent un redémarrage.", "triage");
            }
        }

        private static void Uptime(List<Signal> l)
        {
            var up = Telemetry.Uptime;
            if (up.TotalDays > 30)
            {
                Add(l, SignalLevel.Warn, "Pas de redémarrage depuis " + (int)up.TotalDays + " jours", "Une longue session favorise fuites mémoire et correctifs non appliqués.", "system");
            }
        }

        private static void EventErrors(List<Signal> l)
        {
            var since = DateTime.UtcNow.AddHours(-24).ToString("o");
            var q = new EventLogQuery("System", PathType.LogName, $"*[System[(Level=1 or Level=2) and TimeCreated[@SystemTime>='{since}']]]");
            var n = 0;
            using (var r = new EventLogReader(q))
            {
                while (n < 500 && r.ReadEvent() is EventRecord e)
                {
                    e.Dispose();
                    n++;
                }
            }
            RecentErrors = n;
            if (n >= 50)
            {
                Add(l, SignalLevel.Warn, n + " erreurs système en 24 h", "Le journal Système est anormalement bavard.", "events");
            }
        }

        private static void Dumps(List<Signal> l)
        {
            var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Minidump");
            if (!Directory.Exists(dir))
            {
                return;
            }
            var recent = new DirectoryInfo(dir).GetFiles("*.dmp").Count(f => f.LastWriteTime > DateTime.Now.AddDays(-30));
            if (recent > 0)
            {
                Add(l, SignalLevel.Bad, recent + " écran(s) bleu(s) ce mois-ci", "Des minidumps récents sont présents.", "events");
            }
        }

        private static void Devices(List<Signal> l)
        {
            // Code 22 = désactivé volontairement : ce n'est pas une panne.
            var bad = Query("SELECT Name FROM Win32_PnPEntity WHERE ConfigManagerErrorCode <> 0 AND ConfigManagerErrorCode <> 22").Count;
            if (bad > 0)
            {
                Add(l, SignalLevel.Warn, bad + " périphérique(s) en erreur", "Au moins un pilote ne démarre pas correctement.", "system");
            }
        }

        private static async Task DefenderAndUpdates(List<Signal> l)
        {
            var rows = await Sh.PsRows(
                "$h=Get-HotFix -ErrorAction SilentlyContinue|Sort-Object InstalledOn -Descending|Select-Object -First 1;" +
                "$d=Get-MpComputerStatus -ErrorAction SilentlyContinue;" +
                "$f=@(Get-NetFirewallProfile -ErrorAction SilentlyContinue|Where-Object {-not $_.Enabled}).Count;" +
                "[pscustomobject]@{Rt=$d.RealTimeProtectionEnabled;HasDef=($null -ne $d);Age=$d.AntivirusSignatureAge;FwOff=$f;" +
                "Patch=if($h.InstalledOn){[int]((Get-Date)-$h.InstalledOn).TotalDays}else{-1}}").ConfigureAwait(false);
            if (rows.Count == 0)
            {
                return;
            }
            var r = rows[0];
            if (r.B("HasDef") && !r.B("Rt"))
            {
                Add(l, SignalLevel.Warn, "Protection temps réel de Defender inactive", "Normal si un autre antivirus est en place, à vérifier sinon.", "security");
            }
            if (r.B("HasDef") && r.N("Age") > 7)
            {
                Add(l, SignalLevel.Warn, "Signatures antivirus âgées de " + r.L("Age") + " jours", "Les définitions Defender ne se mettent plus à jour.", "security");
            }
            if (r.N("FwOff") > 0)
            {
                Add(l, SignalLevel.Bad, r.L("FwOff") + " profil(s) de pare-feu désactivé(s)", "La machine est moins protégée sur ces réseaux.", "firewall");
            }
            if (r.N("Patch") > 60)
            {
                Add(l, SignalLevel.Warn, "Dernier correctif il y a " + r.L("Patch") + " jours", "Windows Update semble ne plus s'appliquer.", "triage");
            }
        }
    }
}

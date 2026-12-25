using System;
using System.Collections.Generic;
using System.Diagnostics.Eventing.Reader;
using System.IO;
using System.Linq;
using System.Management;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.ServiceProcess;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Microsoft.Win32;

namespace Vigie.Core
{
    /// <summary>
    /// Parcours ajoutés au Diagnostic : applications, son, périphériques, comportement suspect, ouverture de session,
    /// plus la mémoire des passages précédents. Mêmes règles que le reste : des mesures en lecture seule, des correctifs proposés.
    /// </summary>
    public static partial class Runbooks
    {
        // ---------- Passages conservés d'une session à l'autre ----------

        /// <summary>Forme enregistrée d'un passage : de quoi comparer et afficher, sans les correctifs, recalculés à chaque passage.</summary>
        public sealed class StoredStep
        {
            public string Title { get; set; }
            public string Finding { get; set; }
            public int Status { get; set; }
        }

        public sealed class StoredRun
        {
            public string Id { get; set; }
            public string Title { get; set; }
            public string Verdict { get; set; }
            public string Cause { get; set; }
            public string Started { get; set; }
            public string Ended { get; set; }
            public int Worst { get; set; }
            public List<StoredStep> Steps { get; set; }
        }

        private const int ArchiveMax = 60;
        private static readonly object ArchiveLock = new object();
        private static List<RunbookResult> _archive;

        private static string ArchivePath => Path.Combine(Settings.DataDir, "diagnostics.json");

        /// <summary>Passages des sessions précédentes et de celle-ci, du plus ancien au plus récent.</summary>
        public static List<RunbookResult> Archive()
        {
            lock (ArchiveLock)
            {
                if (_archive != null)
                {
                    return _archive.ToList();
                }
                _archive = new List<RunbookResult>();
                try
                {
                    // Soixante passages tiennent en quelques centaines de Ko : au-delà, le fichier n'est pas le nôtre.
                    if (!Settings.Current.Ghost && File.Exists(ArchivePath) && new FileInfo(ArchivePath).Length < 4 << 20)
                    {
                        foreach (var s in Json.Read<List<StoredRun>>(File.ReadAllText(ArchivePath)) ?? new List<StoredRun>())
                        {
                            // Un fichier retouché à la main ne doit ni planter Vigie ni injecter des parcours inconnus.
                            if (s?.Id == null || All.All(b => b.Id != s.Id) || s.Steps == null)
                            {
                                continue;
                            }
                            _archive.Add(new RunbookResult
                            {
                                RunbookId = s.Id, Title = s.Title ?? "", Verdict = s.Verdict ?? "", Cause = s.Cause,
                                Started = ParseDate(s.Started), Ended = ParseDate(s.Ended), Worst = ToStatus(s.Worst),
                                Steps = s.Steps.Where(x => x != null).Select(x => new RunStep { Title = x.Title ?? "", Finding = x.Finding ?? "", Status = ToStatus(x.Status) }).ToList()
                            });
                        }
                    }
                }
                catch
                {
                    _archive.Clear();
                }
                return _archive.ToList();
            }
        }

        private static DateTime ParseDate(string s)
            => DateTime.TryParseExact(s ?? "", "o", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.RoundtripKind, out var d) ? d.ToLocalTime() : DateTime.MinValue;

        private static CheckStatus ToStatus(int v) => Enum.IsDefined(typeof(CheckStatus), v) ? (CheckStatus)v : CheckStatus.Unavailable;

        /// <summary>Ajoute un passage à la mémoire, sur disque seulement si Vigie a le droit d'écrire (pas en mode Fantôme).</summary>
        private static void Remember(RunbookResult r)
        {
            Archive();
            lock (ArchiveLock)
            {
                _archive.Add(r);
                if (_archive.Count > ArchiveMax)
                {
                    _archive.RemoveRange(0, _archive.Count - ArchiveMax);
                }
                if (Settings.Current.Ghost || !Settings.Writable)
                {
                    return;
                }
                try
                {
                    var data = _archive.Select(x => new StoredRun
                    {
                        Id = x.RunbookId, Title = x.Title, Verdict = x.Verdict, Cause = x.Cause, Worst = (int)x.Worst,
                        Started = x.Started.ToUniversalTime().ToString("o"), Ended = x.Ended.ToUniversalTime().ToString("o"),
                        Steps = x.Steps.Select(s => new StoredStep { Title = s.Title, Finding = s.Finding, Status = (int)s.Status }).ToList()
                    }).ToList();
                    Directory.CreateDirectory(Settings.DataDir);
                    var tmp = ArchivePath + ".tmp";
                    File.WriteAllText(tmp, Json.Write(data));
                    if (File.Exists(ArchivePath))
                    {
                        File.Replace(tmp, ArchivePath, null);
                    }
                    else
                    {
                        File.Move(tmp, ArchivePath);
                    }
                }
                catch { }
            }
        }

        /// <summary>Oublie les passages conservés, en mémoire et sur disque.</summary>
        public static void ForgetArchive()
        {
            lock (ArchiveLock)
            {
                _archive = new List<RunbookResult>();
                try
                {
                    if (File.Exists(ArchivePath))
                    {
                        File.Delete(ArchivePath);
                    }
                }
                catch { }
            }
            HistoryChanged?.Invoke();
        }

        // ---------- Aides partagées ----------

        private static readonly Dictionary<int, string> DeviceCodes = new Dictionary<int, string>
        {
            [1] = "mal configuré", [3] = "pilote corrompu ou mémoire insuffisante", [10] = "ne peut pas démarrer",
            [12] = "pas assez de ressources libres, conflit matériel", [14] = "redémarrage nécessaire", [18] = "pilotes à réinstaller",
            [19] = "configuration abîmée dans le registre (filtres UpperFilters/LowerFilters souvent)", [21] = "en cours de suppression",
            [22] = "désactivé", [24] = "absent ou mal installé", [28] = "aucun pilote installé", [29] = "désactivé par le firmware",
            [31] = "ne fonctionne pas, pilote non chargé", [32] = "pilote désactivé", [37] = "le pilote a renvoyé un échec",
            [38] = "une instance précédente du pilote est encore en mémoire", [39] = "pilote corrompu ou manquant",
            [41] = "pilote chargé mais matériel introuvable", [43] = "arrêté par Windows car il a signalé des problèmes",
            [44] = "arrêté par une application ou un service", [47] = "en attente de retrait sécurisé", [48] = "pilote bloqué, incompatible",
            [52] = "signature du pilote non vérifiable"
        };

        private static string CodeText(int c) => "code " + c + (DeviceCodes.TryGetValue(c, out var t) ? " : " + t : "");

        private sealed class Device
        {
            public string Name, Id;
            public int Code;
        }

        private static List<Device> FaultyDevices()
            => Wmi("SELECT Name,DeviceID,ConfigManagerErrorCode FROM Win32_PnPEntity WHERE ConfigManagerErrorCode <> 0")
                .Select(o => new Device { Name = o["Name"]?.ToString() ?? "", Id = o["DeviceID"]?.ToString() ?? "", Code = Convert.ToInt32(o["ConfigManagerErrorCode"] ?? 0) })
                // 45 : appareil débranché dont Windows garde la trace, pas une panne.
                .Where(d => d.Code != 45).ToList();

        private static string DeviceLabel(Device d) => d.Name.Length > 0 ? d.Name : d.Id.Split('\\').FirstOrDefault() ?? "Périphérique inconnu";

        private static List<EvLite> Events(string log, int days, string[] providers, int[] ids = null, int[] levels = null, bool message = false, bool data = false, int max = 500)
        {
            try
            {
                return EventRead.Query(log, EventRead.XPath(DateTime.Now.AddDays(-days), levels, providers, ids), max, message, data);
            }
            catch (EventLogNotFoundException)
            {
                return new List<EvLite>();
            }
        }

        private static string Plural(int n, string one, string many) => n + " " + (n > 1 ? many : one);

        private static bool PartOfDomain(out string domain)
        {
            domain = "";
            var o = Wmi("SELECT PartOfDomain,Domain FROM Win32_ComputerSystem").FirstOrDefault();
            if (o == null || !(o["PartOfDomain"] is bool b) || !b)
            {
                return false;
            }
            domain = o["Domain"]?.ToString() ?? "";
            return true;
        }

        private static async Task<bool> TcpOpen(string host, int port, int ms)
        {
            try
            {
                using var c = new TcpClient();
                var connect = c.ConnectAsync(host, port);
                if (await Task.WhenAny(connect, Task.Delay(ms)).ConfigureAwait(false) != connect)
                {
                    _ = connect.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
                    return false;
                }
                await connect.ConfigureAwait(false);
                return c.Connected;
            }
            catch
            {
                return false;
            }
        }

        // ---------- Applications ----------

        private static readonly Dictionary<string, string> ExceptionCodes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["c0000005"] = "accès mémoire invalide",
            ["c0000409"] = "dépassement de tampon détecté",
            ["c0000374"] = "tas mémoire corrompu",
            ["c00000fd"] = "dépassement de pile",
            ["c0000135"] = "DLL introuvable",
            ["c0000142"] = "échec d'initialisation d'une DLL",
            ["c000001d"] = "instruction non prise en charge par ce processeur",
            ["e0434352"] = "exception .NET non gérée",
            ["e06d7363"] = "exception C++ non gérée",
            ["80000003"] = "point d'arrêt atteint",
            ["c0000602"] = "arrêt d'urgence demandé par l'application",
            ["c0000417"] = "paramètre invalide passé à la bibliothèque C"
        };

        private static string NormCode(string c) => c.Trim().ToLowerInvariant().Replace("0x", "");

        private sealed class AppCrash
        {
            public string App, Module, ModulePath, Code;
            public DateTime Time;
        }

        private static List<AppCrash> ReadAppCrashes(int days)
            => Events("Application", days, new[] { "Application Error" }, new[] { 1000 }, data: true)
                .Select(e => new AppCrash
                {
                    App = (e.D("AppName").Length > 0 ? e.D("AppName") : e.Subject).Trim(),
                    Module = e.D("ModuleName").Trim(),
                    ModulePath = e.D("ModulePath").Trim(),
                    Code = NormCode(e.D("ExceptionCode")),
                    Time = e.Time
                })
                .Where(c => c.App.Length > 0).ToList();

        private static CheckResult AppCrashes()
        {
            var l = ReadAppCrashes(14);
            if (l.Count == 0)
            {
                return Ok("Aucun plantage d'application en 14 jours.");
            }
            var groups = l.GroupBy(c => c.App, StringComparer.OrdinalIgnoreCase).OrderByDescending(g => g.Count()).ToList();
            var top = groups[0];
            var last = top.First();
            var code = last.Code.Length > 0 ? " Code 0x" + last.Code + (ExceptionCodes.TryGetValue(last.Code, out var t) ? " (" + t + ")" : "") + "." : "";
            var msg = Plural(l.Count, "plantage", "plantages") + " en 14 jours sur " + Plural(groups.Count, "application", "applications") + ". Le plus fréquent : "
                      + top.Key + ", " + top.Count() + " fois, dernier le " + last.Time.ToString("dd/MM HH:mm") + "." + code
                      + (groups.Count > 1 ? " Puis : " + string.Join(", ", groups.Skip(1).Take(3).Select(g => g.Key + " (" + g.Count() + ")")) + "." : "");
            var fixes = new[] { RunFix.Act("reliability"), RunFix.Act("winget-upgrade", "Une version plus récente corrige souvent le plantage"), RunFix.Go("events", "Ouvrir le Journal d'événement") };
            if (top.Count() >= 5)
            {
                return Bad(msg).Because(top.Key + " plante de façon répétée" + (code.Length > 0 ? " (" + (ExceptionCodes.TryGetValue(last.Code, out var t2) ? t2 : "0x" + last.Code) + ")" : ""), 5).With(fixes);
            }
            if (l.Count >= 3)
            {
                return Warn(msg).Because("plusieurs plantages d'applications récents", 2).With(fixes);
            }
            return Ok(msg + " Trop peu pour dégager une tendance.");
        }

        private static CheckResult AppHangs()
        {
            var l = Events("Application", 14, new[] { "Application Hang" }, new[] { 1002 });
            if (l.Count == 0)
            {
                return Ok("Aucune application figée en 14 jours.");
            }
            var groups = l.Where(e => e.Subject.Length > 0).GroupBy(e => e.Subject, StringComparer.OrdinalIgnoreCase).OrderByDescending(g => g.Count()).ToList();
            var msg = Plural(l.Count, "blocage", "blocages") + " (« ne répond pas ») en 14 jours" + (groups.Count > 0 ? " : " + string.Join(", ", groups.Take(4).Select(g => g.Key + " (" + g.Count() + ")")) : "") + ".";
            // Des blocages répartis sur beaucoup d'applications désignent la machine (disque, mémoire), pas une application.
            if (groups.Count >= 4 && l.Count >= 8)
            {
                return Warn(msg + " Beaucoup d'applications différentes se figent : la cause est plutôt la machine, disque ou mémoire.")
                    .Because("des blocages touchent de nombreuses applications, signe d'un disque ou d'une mémoire saturés", 3).With(RunFix.Act("resmon"), RunFix.Go("disks", "Voir la santé des disques"));
            }
            if (groups.Count > 0 && groups[0].Count() >= 5)
            {
                return Warn(msg).Because(groups[0].Key + " se fige régulièrement", 2).With(RunFix.Act("reliability"));
            }
            return Ok(msg);
        }

        // Modules de Windows : leur présence dans un plantage dit « corruption mémoire » plus qu'elle ne désigne un coupable.
        private static readonly HashSet<string> SystemModules = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "ntdll.dll", "kernelbase.dll", "kernel32.dll", "ucrtbase.dll", "msvcrt.dll", "combase.dll", "user32.dll", "win32u.dll",
            "clr.dll", "coreclr.dll", "unknown", "vcruntime140.dll", "msvcp140.dll", "vcruntime140_1.dll", "ole32.dll", "rpcrt4.dll"
        };

        private static CheckResult CrashModules()
        {
            var l = ReadAppCrashes(30).Where(c => c.Module.Length > 0 && !c.Module.StartsWith("StackHash", StringComparison.OrdinalIgnoreCase)).ToList();
            if (l.Count == 0)
            {
                return Ok("Aucun module fautif relevé en 30 jours.");
            }
            // Un module est suspect quand il fait tomber plusieurs applications différentes, et qu'il n'est pas l'application elle-même.
            var shared = l.Where(c => !string.Equals(c.Module, c.App, StringComparison.OrdinalIgnoreCase))
                .GroupBy(c => c.Module, StringComparer.OrdinalIgnoreCase)
                .Select(g => new { Module = g.Key, Apps = g.Select(c => c.App).Distinct(StringComparer.OrdinalIgnoreCase).ToList(), Path = g.Select(c => c.ModulePath).FirstOrDefault(p => p.Length > 0) ?? "", Count = g.Count() })
                .Where(x => x.Apps.Count >= 2).OrderByDescending(x => x.Apps.Count).ThenByDescending(x => x.Count).ToList();
            var third = shared.FirstOrDefault(x => !SystemModules.Contains(x.Module));
            if (third != null)
            {
                return Bad(third.Module + " est en cause dans les plantages de " + Plural(third.Apps.Count, "application", "applications") + " (" + string.Join(", ", third.Apps.Take(4)) + ")"
                           + (third.Path.Length > 0 ? ". Emplacement : " + third.Path : "") + ". Un module tiers commun est typiquement une extension de l'Explorateur, un antivirus, une surcouche de jeu ou de capture.")
                    .Because("le module tiers " + third.Module + " fait planter plusieurs applications", 7).With(RunFix.Act("shellexp", "Désactiver les extensions de l'Explorateur une à une"), RunFix.Act("reliability"));
            }
            var sys = shared.FirstOrDefault();
            if (sys != null && sys.Apps.Count >= 3)
            {
                return Warn(sys.Module + " (module de Windows) apparaît dans les plantages de " + Plural(sys.Apps.Count, "application", "applications") + " : corruption mémoire, barrette défaillante ou fichiers système abîmés.")
                    .Because("des plantages variés passent par " + sys.Module + ", signe de corruption mémoire ou de fichiers système", 4).With(RunFix.Act("sfc"), RunFix.Act("dism-restore"), RunFix.Act("memdiag"));
            }
            var top = l.GroupBy(c => c.Module, StringComparer.OrdinalIgnoreCase).OrderByDescending(g => g.Count()).First();
            return Ok("Pas de module commun à plusieurs applications. Module le plus cité : " + top.Key + " (" + top.Count() + ").");
        }

        private static CheckResult DotNetErrors()
        {
            var l = Events("Application", 14, new[] { ".NET Runtime" }, new[] { 1026 }, message: true, max: 200);
            if (l.Count == 0)
            {
                return Ok("Aucune exception .NET non gérée en 14 jours.");
            }
            var apps = l.Select(e => Regex.Match(e.Message, @"(?:Application|Application ?:)\s*:?\s*(\S+\.exe)", RegexOptions.IgnoreCase).Groups[1].Value)
                .Where(a => a.Length > 0).GroupBy(a => a, StringComparer.OrdinalIgnoreCase).OrderByDescending(g => g.Count()).ToList();
            var msg = Plural(l.Count, "exception .NET non gérée", "exceptions .NET non gérées") + " en 14 jours" + (apps.Count > 0 ? " : " + string.Join(", ", apps.Take(4).Select(g => g.Key + " (" + g.Count() + ")")) : "") + ".";
            if (l.Count >= 3)
            {
                return Warn(msg).Because("des applications .NET plantent sur des exceptions non gérées", 2).With(RunFix.Act("features", "Vérifier que .NET Framework 3.5 et 4.x sont activés"), RunFix.Go("events", "Ouvrir le Journal d'événement"));
            }
            return Ok(msg);
        }

        private static CheckResult VcRedist()
        {
            var found = new List<(int Year, string Arch)>();
            foreach (var root in new[] { @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall", @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall" })
            {
                using var k = Registry.LocalMachine.OpenSubKey(root);
                if (k == null)
                {
                    continue;
                }
                foreach (var n in k.GetSubKeyNames())
                {
                    using var s = k.OpenSubKey(n);
                    var name = s?.GetValue("DisplayName")?.ToString() ?? "";
                    // Depuis 2024, le paquet 2015-2022 s'appelle « Visual C++ v14 Redistributable » : v14 vaut 2015 et au-delà.
                    var m = Regex.Match(name, @"Visual C\+\+ (?:(\d{4})(?:-(\d{4}))?|v(\d{2}))\b.*?(x64|x86|arm64)", RegexOptions.IgnoreCase);
                    if (!m.Success)
                    {
                        continue;
                    }
                    var year = m.Groups[3].Success ? (int.Parse(m.Groups[3].Value) >= 14 ? 2015 : 2010) : int.Parse(m.Groups[2].Success ? m.Groups[2].Value : m.Groups[1].Value);
                    found.Add((year, m.Groups[4].Value.ToLowerInvariant()));
                }
            }
            found = found.Distinct().ToList();
            var modern = found.Where(f => f.Year >= 2015).Select(f => f.Arch).Distinct().ToList();
            var older = found.Where(f => f.Year < 2015).Select(f => f.Year).Distinct().OrderBy(y => y).ToList();
            var msg = (modern.Count > 0 ? "Visual C++ 2015-2022 : " + string.Join(", ", modern) + "." : "Visual C++ 2015-2022 absent.")
                      + (older.Count > 0 ? " Versions anciennes : " + string.Join(", ", older) + "." : "");
            var want = Environment.Is64BitOperatingSystem ? new[] { "x64", "x86" } : new[] { "x86" };
            var missing = want.Where(a => !modern.Contains(a)).ToList();
            // Le runtime peut aussi venir d'une application qui l'a déposé dans System32 sans l'inscrire.
            var dll = File.Exists(Path.Combine(Environment.SystemDirectory, "vcruntime140.dll"));
            if (missing.Count == 0)
            {
                return Ok(msg);
            }
            if (missing.Contains("x64") || !dll)
            {
                return Warn(msg + " Manque : " + string.Join(", ", missing) + ". Beaucoup d'applications refusent de démarrer sans (erreur MSVCP140.dll ou VCRUNTIME140.dll).")
                    .Because("les bibliothèques Visual C++ 2015-2022 manquent", 3).With(RunFix.Act("vcredist"));
            }
            return Ok(msg + " La version " + string.Join(", ", missing) + " n'est pas inscrite, mais le runtime est présent dans System32.");
        }

        private static CheckResult Stability()
        {
            var since = ManagementDateTimeConverter.ToDmtfDateTime(DateTime.Now.AddDays(-8));
            var l = Wmi("SELECT SystemStabilityIndex,TimeGenerated FROM Win32_ReliabilityStabilityMetrics WHERE TimeGenerated > '" + since + "'")
                .Select(o => new { At = WmiDate(o["TimeGenerated"]), Index = Convert.ToDouble(o["SystemStabilityIndex"] ?? 0) })
                .Where(x => x.At.HasValue && x.Index > 0).OrderBy(x => x.At).ToList();
            if (l.Count == 0)
            {
                return Na("Pas d'indice de stabilité récent : la tâche planifiée RacTask du moniteur de fiabilité est peut-être désactivée.");
            }
            var now = l.Last().Index;
            var week = l.First().Index;
            var msg = "Indice de stabilité de Windows : " + now.ToString("0.0") + " sur 10" + (Math.Abs(now - week) >= .5 ? " (" + week.ToString("0.0") + " il y a une semaine)" : "") + ".";
            if (now < 3)
            {
                return Bad(msg).Because("beaucoup de défaillances enregistrées par Windows ces derniers jours", 3).With(RunFix.Act("reliability"));
            }
            if (now < 6)
            {
                return Warn(msg).Because("des défaillances récentes font baisser l'indice de stabilité", 1).With(RunFix.Act("reliability"));
            }
            return Ok(msg).With(RunFix.Act("reliability"));
        }

        // ---------- Son ----------

        private static CheckResult AudioServices()
        {
            var state = new List<string>();
            foreach (var n in new[] { "AudioEndpointBuilder", "Audiosrv" })
            {
                using (var s = new ServiceController(n))
                {
                    try
                    {
                        if (s.StartType == ServiceStartMode.Disabled)
                        {
                            return Bad("Le service " + s.DisplayName + " (" + n + ") est désactivé.").With(RunFix.Act("services"))
                                .Because("Le service audio de Windows est désactivé : aucun son ne peut sortir tant qu'il n'est pas réactivé.").Halt();
                        }
                        if (s.Status != ServiceControllerStatus.Running)
                        {
                            return Bad("Le service " + s.DisplayName + " (" + n + ") est arrêté.").Because("le service audio de Windows est arrêté", 9).With(RunFix.Act("audio-restart"));
                        }
                        state.Add(n);
                    }
                    catch (InvalidOperationException)
                    {
                        return Bad("Service " + n + " absent de ce système.").Because("le service audio n'existe pas sur ce poste (Windows Server sans expérience audio ?)").Halt();
                    }
                }
            }
            return Ok("Services audio démarrés : " + string.Join(", ", state) + ".");
        }

        private static CheckResult AudioHardware()
        {
            var l = Wmi("SELECT Name,Status,ConfigManagerErrorCode FROM Win32_SoundDevice");
            if (l.Count == 0)
            {
                return Bad("Aucune carte son détectée par Windows.").Because("aucune carte son n'est détectée : pilote absent ou carte désactivée dans le BIOS", 8).With(RunFix.Act("devmgmt"), RunFix.Act("devices-bad"));
            }
            var broken = l.Where(o => Convert.ToInt32(o["ConfigManagerErrorCode"] ?? 0) != 0).ToList();
            var names = string.Join(", ", l.Select(o => o["Name"]?.ToString()).Where(n => !string.IsNullOrEmpty(n)).Distinct().Take(4));
            if (broken.Count > 0)
            {
                var b = broken[0];
                var code = Convert.ToInt32(b["ConfigManagerErrorCode"]);
                var msg = b["Name"] + " en erreur (" + CodeText(code) + ")." + (l.Count > broken.Count ? " Autres : " + names + "." : "");
                if (code == 22)
                {
                    return Warn(msg).Because(b["Name"] + " est désactivé dans le Gestionnaire de périphériques", 6).With(RunFix.Act("devmgmt"));
                }
                return Bad(msg).Because("la carte son est en erreur (" + CodeText(code) + ")", 8).With(RunFix.Act("devmgmt"), RunFix.Act("devices-bad"));
            }
            return Ok(Plural(l.Count, "carte son", "cartes son") + " en état de marche : " + names + ".");
        }

        private const string RenderKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\MMDevices\Audio\Render";

        private sealed class Endpoint
        {
            public string Guid, Name;
            public int State;
        }

        /// <summary>Sorties audio connues de Windows, lues dans le registre de MMDevices (1 active, 2 désactivée, 4 absente, 8 débranchée).</summary>
        private static List<Endpoint> RenderEndpoints()
        {
            var l = new List<Endpoint>();
            using var k = Registry.LocalMachine.OpenSubKey(RenderKey);
            if (k == null)
            {
                return l;
            }
            foreach (var g in k.GetSubKeyNames())
            {
                using var d = k.OpenSubKey(g);
                if (d == null)
                {
                    continue;
                }
                l.Add(new Endpoint { Guid = g, State = d.GetValue("DeviceState") is int st ? st & 0xF : 0, Name = EndpointName(g) });
            }
            return l;
        }

        private static string EndpointName(string guid)
        {
            try
            {
                using var p = Registry.LocalMachine.OpenSubKey(RenderKey + "\\" + guid + "\\Properties");
                var role = p?.GetValue("{a45c254e-df1c-4efd-8020-67d146a850e0},2")?.ToString();
                var card = p?.GetValue("{b3f8fa53-0004-438e-9003-51a46e139bfc},6")?.ToString();
                if (string.IsNullOrEmpty(role))
                {
                    return card ?? "Sortie audio";
                }
                return string.IsNullOrEmpty(card) ? role : role + " (" + card + ")";
            }
            catch
            {
                return "Sortie audio";
            }
        }

        private static CheckResult AudioEndpoints()
        {
            var l = RenderEndpoints();
            if (l.Count == 0)
            {
                return Na("Aucune sortie audio inscrite dans le registre de Windows.");
            }
            var active = l.Where(e => e.State == 1).ToList();
            var off = l.Where(e => e.State == 2).ToList();
            var unplugged = l.Where(e => e.State == 8).ToList();
            var msg = Plural(active.Count, "sortie active", "sorties actives") + (active.Count > 0 ? " : " + string.Join(", ", active.Take(4).Select(e => e.Name)) + (active.Count > 4 ? "…" : "") : "")
                      + (off.Count > 0 ? ". " + Plural(off.Count, "désactivée", "désactivées") + " : " + string.Join(", ", off.Take(3).Select(e => e.Name)) : "")
                      + (unplugged.Count > 0 ? ". " + Plural(unplugged.Count, "débranchée", "débranchées") + " : " + string.Join(", ", unplugged.Take(3).Select(e => e.Name)) : "") + ".";
            if (active.Count > 0)
            {
                return Ok(msg);
            }
            if (unplugged.Count > 0)
            {
                return Bad(msg).With(RunFix.Act("sound"))
                    .Because("Aucune sortie n'est branchée : Windows voit la prise jack ou l'appareil Bluetooth comme débranché. Vérifier le câble, la prise utilisée (avant/arrière) ou l'appairage.").Halt();
            }
            if (off.Count > 0)
            {
                return Bad(msg).With(RunFix.Act("sound", "Clic droit dans la liste > Afficher les périphériques désactivés > Activer"))
                    .Because("Toutes les sorties audio sont désactivées dans les paramètres de son : il suffit d'en réactiver une.").Halt();
            }
            return Bad(msg).With(RunFix.Act("devmgmt")).Because("Windows ne voit aucune sortie audio utilisable : le pilote de la carte son ne crée aucune sortie.").Halt();
        }

        // Interface minimale de l'API audio de Windows (Core Audio), en lecture seule : sortie par défaut, volume, sourdine.
        [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")] private class MMDeviceEnumeratorCom { }

        [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IMMDeviceEnumerator
        {
            [PreserveSig] int EnumAudioEndpoints(int dataFlow, int stateMask, out IntPtr devices);
            [PreserveSig] int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice endpoint);
        }

        [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IMMDevice
        {
            [PreserveSig] int Activate(ref Guid iid, int clsCtx, IntPtr activationParams, [MarshalAs(UnmanagedType.IUnknown)] out object iface);
            [PreserveSig] int OpenPropertyStore(int access, out IntPtr properties);
            [PreserveSig] int GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);
            [PreserveSig] int GetState(out int state);
        }

        [ComImport, Guid("5CDF2C82-841E-4546-9722-0CF74078229A"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IAudioEndpointVolume
        {
            [PreserveSig] int RegisterControlChangeNotify(IntPtr notify);
            [PreserveSig] int UnregisterControlChangeNotify(IntPtr notify);
            [PreserveSig] int GetChannelCount(out uint count);
            [PreserveSig] int SetMasterVolumeLevel(float level, ref Guid ctx);
            [PreserveSig] int SetMasterVolumeLevelScalar(float level, ref Guid ctx);
            [PreserveSig] int GetMasterVolumeLevel(out float level);
            [PreserveSig] int GetMasterVolumeLevelScalar(out float level);
            [PreserveSig] int SetChannelVolumeLevel(uint channel, float level, ref Guid ctx);
            [PreserveSig] int SetChannelVolumeLevelScalar(uint channel, float level, ref Guid ctx);
            [PreserveSig] int GetChannelVolumeLevel(uint channel, out float level);
            [PreserveSig] int GetChannelVolumeLevelScalar(uint channel, out float level);
            [PreserveSig] int SetMute([MarshalAs(UnmanagedType.Bool)] bool mute, ref Guid ctx);
            [PreserveSig] int GetMute([MarshalAs(UnmanagedType.Bool)] out bool mute);
        }

        private sealed class DefaultOut
        {
            public string Guid, Name;
            public float Volume = -1;
            public bool? Muted;
        }

        /// <summary>Sortie multimédia par défaut. Null si Windows n'en a aucune.</summary>
        private static DefaultOut ReadDefaultOutput()
        {
            object en = null;
            IMMDevice dev = null;
            object vol = null;
            try
            {
                en = new MMDeviceEnumeratorCom();
                // eRender = 0, eMultimedia = 1. E_NOTFOUND quand aucune sortie n'est active.
                if (((IMMDeviceEnumerator)en).GetDefaultAudioEndpoint(0, 1, out dev) != 0 || dev == null)
                {
                    return null;
                }
                dev.GetId(out var id);
                var guid = Regex.Match(id ?? "", @"\{[0-9a-fA-F-]{36}\}$").Value;
                var r = new DefaultOut { Guid = guid, Name = guid.Length > 0 ? EndpointName(guid) : "Sortie par défaut" };
                var iid = typeof(IAudioEndpointVolume).GUID;
                if (dev.Activate(ref iid, 23 /* CLSCTX_ALL */, IntPtr.Zero, out vol) == 0 && vol is IAudioEndpointVolume v)
                {
                    if (v.GetMasterVolumeLevelScalar(out var level) == 0)
                    {
                        r.Volume = level;
                    }
                    if (v.GetMute(out var mute) == 0)
                    {
                        r.Muted = mute;
                    }
                }
                return r;
            }
            finally
            {
                if (vol != null)
                {
                    Marshal.ReleaseComObject(vol);
                }
                if (dev != null)
                {
                    Marshal.ReleaseComObject(dev);
                }
                if (en != null)
                {
                    Marshal.ReleaseComObject(en);
                }
            }
        }

        private static readonly Regex DisplayAudio = new Regex(@"HDMI|DisplayPort|NVIDIA High Definition|AMD High Definition|Intel\(R\) Display|Moniteur|Monitor|\bTV\b", RegexOptions.IgnoreCase);

        private static CheckResult DefaultOutput()
        {
            var d = ReadDefaultOutput();
            if (d == null)
            {
                return Bad("Windows n'a aucune sortie audio par défaut.").Because("aucune sortie audio par défaut n'est choisie", 8).With(RunFix.Act("sound"));
            }
            var others = RenderEndpoints().Where(e => e.State == 1 && !string.Equals(e.Guid, d.Guid, StringComparison.OrdinalIgnoreCase)).ToList();
            var msg = "Sortie par défaut : " + d.Name + "." + (others.Count > 0 ? " Autres sorties actives : " + string.Join(", ", others.Take(3).Select(e => e.Name)) + "." : "");
            if (DisplayAudio.IsMatch(d.Name) && others.Any(e => !DisplayAudio.IsMatch(e.Name)))
            {
                return Warn(msg + " Le son part vers l'écran ou la télévision, pas vers les haut-parleurs ou le casque.")
                    .Because("la sortie par défaut est l'écran (HDMI ou DisplayPort), pas les haut-parleurs", 7).With(RunFix.Act("sound-settings"), RunFix.Act("sound"));
            }
            if (Regex.IsMatch(d.Name, "Hands-Free|Mains libres|Headset|Casque.*AG", RegexOptions.IgnoreCase))
            {
                return Warn(msg + " Le profil mains libres d'un appareil Bluetooth donne un son de téléphone, en mono.")
                    .Because("la sortie Bluetooth est en profil mains libres, de qualité téléphone", 4).With(RunFix.Act("sound"));
            }
            return Ok(msg);
        }

        private static CheckResult OutputVolume()
        {
            var d = ReadDefaultOutput();
            if (d == null)
            {
                return Na("Pas de sortie par défaut dont lire le volume.");
            }
            if (d.Volume < 0 && d.Muted == null)
            {
                return Na("Volume de " + d.Name + " non lisible.");
            }
            var pct = d.Volume >= 0 ? (int)Math.Round(d.Volume * 100) : -1;
            var msg = d.Name + " : volume " + (pct >= 0 ? pct + " %" : "inconnu") + (d.Muted == true ? ", sourdine activée." : ".");
            if (d.Muted == true)
            {
                return Bad(msg).Because("le son est coupé : la sourdine est activée sur " + d.Name, 9).With(RunFix.Act("sound-settings", "Désactiver la sourdine dans Paramètres > Son"));
            }
            if (pct >= 0 && pct < 5)
            {
                return Bad(msg).Because("le volume général est à " + pct + " %", 8).With(RunFix.Act("sound-settings"));
            }
            if (pct >= 0 && pct < 20)
            {
                return Warn(msg).Because("volume général bas", 2).With(RunFix.Act("sound-settings"));
            }
            return Ok(msg + " Le mélangeur de volume peut encore couper une application en particulier.");
        }

        private static CheckResult AudioDriver()
        {
            var l = Wmi("SELECT DeviceName,DriverProviderName,DriverVersion,DriverDate FROM Win32_PnPSignedDriver WHERE DeviceClass='MEDIA'")
                .Select(o => new { Name = o["DeviceName"]?.ToString() ?? "", By = o["DriverProviderName"]?.ToString() ?? "", Ver = o["DriverVersion"]?.ToString() ?? "", Date = WmiDate(o["DriverDate"]) })
                .Where(x => x.Name.Length > 0).ToList();
            if (l.Count == 0)
            {
                return Na("Aucun pilote de la classe audio inventorié.");
            }
            var main = l.FirstOrDefault(x => !DisplayAudio.IsMatch(x.Name)) ?? l[0];
            var msg = main.Name + " : pilote " + main.By + " " + main.Ver + (main.Date.HasValue ? " du " + main.Date.Value.ToString("dd/MM/yyyy") : "") + "." + (l.Count > 1 ? " " + (l.Count - 1) + " autre(s) pilote(s) audio." : "");
            var generic = main.By.IndexOf("Microsoft", StringComparison.OrdinalIgnoreCase) >= 0 && Regex.IsMatch(main.Name, "High Definition Audio|Haute définition", RegexOptions.IgnoreCase);
            if (generic)
            {
                return Warn(msg + " C'est le pilote générique de Windows : celui du fabricant (Realtek, Conexant…) gère mieux la détection des prises et les micros.")
                    .Because("la carte son utilise le pilote générique de Windows", 2).With(RunFix.Act("winupdate", "Les pilotes du fabricant arrivent souvent par les mises à jour facultatives"));
            }
            return Ok(msg);
        }

        private static CheckResult AudioErrors()
        {
            var l = Events("System", 7, new[] { "Microsoft-Windows-Audio", "AudioSrv", "Microsoft-Windows-AudioSrv" }, levels: new[] { 1, 2, 3 }, max: 100);
            var scm = Events("System", 7, new[] { "Service Control Manager" }, new[] { 7031, 7034, 7023, 7000 }, max: 200)
                .Where(e => e.Subject.IndexOf("audio", StringComparison.OrdinalIgnoreCase) >= 0).ToList();
            if (l.Count == 0 && scm.Count == 0)
            {
                return Ok("Aucune erreur du système audio en 7 jours.");
            }
            var msg = (l.Count > 0 ? Plural(l.Count, "avertissement ou erreur audio", "avertissements ou erreurs audio") + ". " : "")
                      + (scm.Count > 0 ? "Le service audio s'est arrêté anormalement " + scm.Count + " fois, dernière le " + scm[0].Time.ToString("dd/MM HH:mm") + "." : "");
            if (scm.Count > 0)
            {
                return Warn(msg.Trim()).Because("le service audio plante ou redémarre", 4).With(RunFix.Act("audio-restart"), RunFix.Go("events", "Ouvrir le Journal d'événement"));
            }
            return Warn(msg.Trim()).Because("le système audio journalise des erreurs", 1).With(RunFix.Go("events", "Ouvrir le Journal d'événement"));
        }

        // ---------- Périphériques ----------

        private static CheckResult DevicesInError()
        {
            var l = FaultyDevices();
            if (l.Count == 0)
            {
                return Ok("Aucun périphérique en erreur dans le Gestionnaire de périphériques.");
            }
            var off = l.Where(d => d.Code == 22).ToList();
            var bad = l.Where(d => d.Code != 22).ToList();
            var msg = (bad.Count > 0 ? Plural(bad.Count, "périphérique en erreur", "périphériques en erreur") + " : " + string.Join(" · ", bad.Take(4).Select(d => DeviceLabel(d) + " (" + CodeText(d.Code) + ")")) + (bad.Count > 4 ? "…" : "") + "." : "")
                      + (off.Count > 0 ? (bad.Count > 0 ? " " : "") + Plural(off.Count, "désactivé", "désactivés") + " volontairement : " + string.Join(", ", off.Take(3).Select(DeviceLabel)) + (off.Count > 3 ? "…" : ".") : "");
            if (bad.Count == 0)
            {
                return Ok(msg);
            }
            var fixes = new List<RunFix> { RunFix.Act("devmgmt"), RunFix.Act("devices-bad") };
            if (bad.Any(d => d.Code == 52))
            {
                fixes.Add(RunFix.Act("secureboot", "Le code 52 vient d'une signature refusée, souvent avec le démarrage sécurisé"));
            }
            if (bad.Any(d => d.Code == 14 || d.Code == 38))
            {
                fixes.Add(RunFix.Act("reboot-now"));
            }
            var first = bad[0];
            return (bad.Any(d => d.Code != 28) ? Bad(msg) : Warn(msg)).Because(DeviceLabel(first) + " est en erreur (" + CodeText(first.Code) + ")", 6).With(fixes.ToArray());
        }

        private static CheckResult MissingDrivers()
        {
            var l = FaultyDevices().Where(d => d.Code == 28 || d.Code == 1 || d.Code == 18).ToList();
            if (l.Count == 0)
            {
                return Ok("Tous les périphériques présents ont un pilote.");
            }
            // L'identifiant matériel (VEN/DEV, VID/PID) est ce qu'il faut chercher chez le fabricant.
            string Hw(Device d) => Regex.Match(d.Id, @"(VEN_[0-9A-F]{4}&DEV_[0-9A-F]{4}|VID_[0-9A-F]{4}&PID_[0-9A-F]{4}|ACPI\\[A-Z0-9]+)", RegexOptions.IgnoreCase).Value;
            var msg = Plural(l.Count, "périphérique sans pilote", "périphériques sans pilote") + " : " + string.Join(" · ", l.Take(4).Select(d => DeviceLabel(d) + (Hw(d).Length > 0 ? " [" + Hw(d) + "]" : ""))) + ".";
            return Bad(msg + " L'identifiant entre crochets permet de trouver le bon pilote.")
                .Because(Plural(l.Count, "périphérique n'a", "périphériques n'ont") + " pas de pilote", 7)
                .With(RunFix.Go("system", "Ouvrir Système > Pilotes"), RunFix.Act("winupdate", "Les pilotes manquants arrivent souvent par les mises à jour facultatives"), RunFix.Act("devmgmt"));
        }

        private static CheckResult DriverLoadErrors()
        {
            // 219 : pilote non chargé. WUDFRd au démarrage est un délai bénin, sans conséquence la plupart du temps.
            var l = Events("System", 7, new[] { "Microsoft-Windows-Kernel-PnP" }, new[] { 219 }, data: true, max: 200)
                .Where(e => e.D("DriverName").IndexOf("WUDFRd", StringComparison.OrdinalIgnoreCase) < 0).ToList();
            var scm = Events("System", 7, new[] { "Service Control Manager" }, new[] { 7026 }, message: true, max: 50);
            if (l.Count == 0 && scm.Count == 0)
            {
                return Ok("Aucun échec de chargement de pilote en 7 jours.");
            }
            var names = l.Select(e => e.D("DriverName")).Where(n => n.Length > 0).Select(n => n.Split('\\').Last()).Distinct(StringComparer.OrdinalIgnoreCase).Take(4).ToList();
            // 7026 liste les pilotes en fin de message, un par ligne, après les deux-points.
            var boot = scm.SelectMany(e => e.Message.Contains(":") ? e.Message.Substring(e.Message.LastIndexOf(':') + 1).Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries) : new string[0])
                .Select(x => x.Trim()).Where(x => x.Length > 0 && x.Length < 60).GroupBy(x => x, StringComparer.OrdinalIgnoreCase).OrderByDescending(g => g.Count()).Select(g => g.Key).Take(4).ToList();
            var msg = (l.Count > 0 ? Plural(l.Count, "pilote non chargé", "pilotes non chargés") + " (événement 219)" + (names.Count > 0 ? " : " + string.Join(", ", names) : "") + ". " : "")
                      + (scm.Count > 0 ? Plural(scm.Count, "démarrage", "démarrages") + " avec des pilotes de démarrage en échec (7026)" + (boot.Count > 0 ? " : " + string.Join(", ", boot) : "") + "." : "");
            return Warn(msg.Trim()).Because("des pilotes échouent à se charger", 3).With(RunFix.Act("devices-bad"), RunFix.Go("events", "Ouvrir le Journal d'événement"));
        }

        private static readonly string[] UsbProviders = { "USBHUB3", "Microsoft-Windows-USB-USBHUB3", "usbhub", "Microsoft-Windows-USB-USBXHCI", "USBXHCI", "Microsoft-Windows-USB-USBPORT" };

        private static int UsbErrorCount() => Events("System", 7, UsbProviders, levels: new[] { 1, 2, 3 }, max: 300).Count;

        private static CheckResult UsbErrors()
        {
            var l = Events("System", 7, UsbProviders, levels: new[] { 1, 2, 3 }, max: 300);
            if (l.Count == 0)
            {
                return Ok("Aucune erreur USB en 7 jours.");
            }
            var msg = Plural(l.Count, "erreur USB", "erreurs USB") + " en 7 jours, la dernière le " + l[0].Time.ToString("dd/MM HH:mm") + ". Ids : " + string.Join(", ", l.GroupBy(e => e.Id).Select(g => g.Key + " (" + g.Count() + ")")) + ".";
            // Réinitialisations de port à répétition : câble, rallonge, concentrateur non alimenté ou port abîmé.
            if (l.Count >= 10)
            {
                return Bad(msg).Because("le bus USB enchaîne les erreurs : câble, concentrateur non alimenté ou port en cause", 5).With(RunFix.Act("usb-suspend-off"), RunFix.Act("devices-bad"));
            }
            return Warn(msg).Because("erreurs USB récentes", 2).With(RunFix.Act("devices-bad"));
        }

        private static async Task<CheckResult> UsbSuspend(RunContext ctx)
        {
            // Sous-groupe Paramètres USB, réglage Mise en veille sélective : deux index, sur secteur puis sur batterie (1 = activée).
            var r = await Sh.Run(Sh.System32("powercfg.exe"), "/query SCHEME_CURRENT 2a737441-1930-4402-8d77-b2bebba308a3 48e6b7a6-50f5-4782-a5d4-53bb8f07e226", null, ctx.Ct).ConfigureAwait(false);
            var idx = Regex.Matches(r.Out, @"0x([0-9a-fA-F]{8})").Cast<Match>().Select(m => Convert.ToInt32(m.Groups[1].Value, 16)).ToList();
            if (!r.Ok || idx.Count < 2)
            {
                return Na("Réglage de mise en veille USB non exposé par ce plan d'alimentation.");
            }
            bool ac = idx[idx.Count - 2] == 1, dc = idx[idx.Count - 1] == 1;
            var msg = "Mise en veille sélective USB " + (ac || dc ? "active" + (ac && dc ? "" : ac ? " sur secteur" : " sur batterie") : "désactivée") + ".";
            if (!ac && !dc)
            {
                return Ok(msg);
            }
            var errors = await Task.Run(() => UsbErrorCount()).ConfigureAwait(false);
            if (errors > 0)
            {
                return Warn(msg + " Avec des erreurs USB récentes, elle peut couper un périphérique qui se réveille mal.")
                    .Because("la mise en veille sélective USB peut déconnecter des périphériques", 3).With(RunFix.Act("usb-suspend-off"));
            }
            return Ok(msg + " Normal tant qu'aucun périphérique ne se déconnecte.");
        }

        // ---------- Comportement suspect ----------

        /// <summary>Propriété WMI qui peut manquer selon la version de Windows.</summary>
        private static object Prop(ManagementBaseObject o, string name)
        {
            try
            {
                return o[name];
            }
            catch (ManagementException)
            {
                return null;
            }
        }

        private sealed class AvProduct
        {
            public string Name;
            public bool On, UpToDate;
        }

        private static List<AvProduct> SecurityCenter()
            => Wmi("SELECT displayName,productState FROM AntiVirusProduct", @"root\SecurityCenter2")
                .Select(o =>
                {
                    var st = Convert.ToInt32(o["productState"] ?? 0);
                    // Octet du milieu : 0x10 activé ; octet bas : 0x00 signatures à jour.
                    return new AvProduct { Name = o["displayName"]?.ToString() ?? "", On = ((st >> 12) & 0xF) == 1, UpToDate = ((st >> 4) & 0xF) == 0 };
                })
                .Where(p => p.Name.Length > 0).ToList();

        private static CheckResult DefenderState()
        {
            List<AvProduct> sc;
            try
            {
                sc = SecurityCenter();
            }
            catch
            {
                sc = new List<AvProduct>();
            }
            ManagementBaseObject mp;
            // Espace de noms absent sur Windows Server sans Defender ou quand un antivirus tiers l'a retiré.
            try
            {
                mp = Wmi("SELECT * FROM MSFT_MpComputerStatus", @"root\Microsoft\Windows\Defender").FirstOrDefault();
            }
            catch (ManagementException ex) when (ex.ErrorCode != ManagementStatus.AccessDenied)
            {
                mp = null;
            }
            var fixes = new[] { RunFix.Act("defender-update"), RunFix.Act("defender-status"), RunFix.Go("security", "Ouvrir Sécurité") };

            var thirdOn = sc.Where(p => p.On && p.Name.IndexOf("Defender", StringComparison.OrdinalIgnoreCase) < 0).ToList();
            if (thirdOn.Count > 0)
            {
                var stale = thirdOn.Where(p => !p.UpToDate).ToList();
                var m = "Antivirus actif : " + string.Join(", ", thirdOn.Select(p => p.Name)) + (stale.Count > 0 ? ", signatures déclarées non à jour." : ", signatures à jour.");
                return stale.Count > 0 ? Warn(m).Because("les signatures de l'antivirus ne sont pas à jour", 4) : Ok(m);
            }
            if (mp == null)
            {
                if (sc.Count > 0)
                {
                    return Bad("Aucun antivirus actif d'après le Centre de sécurité (" + string.Join(", ", sc.Select(p => p.Name)) + " inactif).").Because("aucun antivirus n'est actif", 9).With(fixes);
                }
                return Na("État de Microsoft Defender illisible et Centre de sécurité muet (Windows Server ou antivirus tiers non déclaré).");
            }
            var rt = Prop(mp, "RealTimeProtectionEnabled") is bool b1 && b1;
            var av = Prop(mp, "AntivirusEnabled") is bool b2 && b2;
            var mode = Prop(mp, "AMRunningMode")?.ToString() ?? "";
            var sig = Convert.ToInt32(Prop(mp, "AntivirusSignatureAge") ?? 0);
            var scan = Convert.ToInt32(Prop(mp, "QuickScanAge") ?? 0);
            var tamper = Prop(mp, "IsTamperProtected") is bool b3 && b3;
            var msg = "Microsoft Defender : " + (av ? "actif" : "inactif") + (mode.Length > 0 ? " (" + mode + ")" : "") + ", protection en temps réel " + (rt ? "active" : "désactivée")
                      + ", signatures de " + Plural(sig, "jour", "jours") + ", dernière analyse rapide il y a " + Plural(scan, "jour", "jours") + (tamper ? ", protection contre les falsifications active." : ".");
            if (!av || !rt)
            {
                return Bad(msg).Because("la protection antivirus en temps réel est désactivée, ce que font aussi certains maliciels", 9).With(fixes);
            }
            if (sig > 7)
            {
                return Warn(msg).Because("signatures antivirus de plus d'une semaine", 4).With(fixes);
            }
            if (scan > 30)
            {
                return Warn(msg).Because("aucune analyse antivirus depuis plus d'un mois", 1).With(RunFix.Act("defender-scan"));
            }
            return Ok(msg);
        }

        private static CheckResult RecentThreats()
        {
            List<EvLite> l;
            try
            {
                l = EventRead.Query("Microsoft-Windows-Windows Defender/Operational", EventRead.XPath(DateTime.Now.AddDays(-30), null, null, new[] { 1116, 1117, 1118, 1119 }), 300, false, true);
            }
            catch (EventLogNotFoundException)
            {
                return Na("Journal de Microsoft Defender absent : un autre antivirus le remplace peut-être.");
            }
            if (l.Count == 0)
            {
                return Ok("Aucune menace détectée par Microsoft Defender en 30 jours.");
            }
            var failed = l.Where(e => e.Id == 1118 || e.Id == 1119).ToList();
            var names = l.Select(e => e.D("Threat Name")).Where(n => n.Length > 0).Distinct().Take(3).ToList();
            var detected = l.Count(e => e.Id == 1116);
            var msg = Plural(detected, "détection", "détections") + " en 30 jours" + (names.Count > 0 ? " : " + string.Join(", ", names) : "") + ", la dernière le " + l[0].Time.ToString("dd/MM HH:mm") + ".";
            if (failed.Count > 0)
            {
                return Bad(msg + " " + Plural(failed.Count, "action de nettoyage a échoué", "actions de nettoyage ont échoué") + ".")
                    .Because("une menace détectée n'a pas pu être neutralisée", 10).With(RunFix.Act("defender-threats"), RunFix.Act("defender-full"), RunFix.Act("mrt"));
            }
            return Warn(msg + " Les menaces ont été traitées.").Because("des menaces ont été détectées récemment, même si elles ont été traitées", 4).With(RunFix.Act("defender-threats"), RunFix.Act("defender-full"));
        }

        // Domaines dont la redirection vers une autre adresse est un détournement, et dont le blocage vise la protection du poste.
        private static readonly Regex SensitiveHost = new Regex(@"(^|\.)(microsoft|windowsupdate|windows|live|office|google|gmail|bing|facebook|apple|icloud|amazon|paypal|banque|bank|credit|caisse|labanquepostale|impots|ameli)\.", RegexOptions.IgnoreCase);
        private static readonly Regex SecurityHost = new Regex(@"(windowsupdate|update\.microsoft|defender|smartscreen|avast|avg\.com|kaspersky|eset|malwarebytes|bitdefender|norton|mcafee|sophos|virustotal|trendmicro|f-secure)", RegexOptions.IgnoreCase);

        private static CheckResult HostsFile()
        {
            var path = Path.Combine(Environment.SystemDirectory, @"drivers\etc\hosts");
            if (!File.Exists(path))
            {
                return Ok("Pas de fichier hosts : aucune redirection locale.");
            }
            var entries = new List<(string Ip, string Host)>();
            foreach (var raw in File.ReadLines(path).Take(20000))
            {
                var line = raw.Split('#')[0].Trim();
                if (line.Length == 0)
                {
                    continue;
                }
                var parts = Regex.Split(line, @"\s+");
                if (parts.Length < 2 || !IPAddress.TryParse(parts[0], out _))
                {
                    continue;
                }
                foreach (var h in parts.Skip(1))
                {
                    entries.Add((parts[0], h.ToLowerInvariant()));
                }
            }
            if (entries.Count == 0)
            {
                return Ok("Fichier hosts sans aucune entrée active.");
            }
            bool Sink(string ip) => ip == "0.0.0.0" || ip.StartsWith("127.", StringComparison.Ordinal) || ip == "::1" || ip == "::";
            var redirected = entries.Where(e => !Sink(e.Ip) && SensitiveHost.IsMatch(e.Host + ".")).ToList();
            var blockedSec = entries.Where(e => Sink(e.Ip) && SecurityHost.IsMatch(e.Host)).ToList();
            var msg = Plural(entries.Count, "entrée active", "entrées actives") + " dans le fichier hosts.";
            if (redirected.Count > 0)
            {
                return Bad(msg + " Redirections de sites sensibles : " + string.Join(", ", redirected.Take(3).Select(e => e.Host + " → " + e.Ip)) + ".")
                    .Because("le fichier hosts redirige des sites sensibles vers d'autres adresses, technique classique d'hameçonnage", 9).With(RunFix.Act("hosts"), RunFix.Act("defender-full"));
            }
            if (blockedSec.Count > 0)
            {
                return Warn(msg + " Sites de sécurité ou de mise à jour bloqués : " + string.Join(", ", blockedSec.Take(3).Select(e => e.Host)) + ". Un outil « anti-télémétrie » peut l'avoir fait ; un maliciel aussi.")
                    .Because("le fichier hosts bloque des sites de sécurité ou de mise à jour", 5).With(RunFix.Act("hosts"));
            }
            return Ok(msg + (entries.All(e => Sink(e.Ip)) ? " Toutes bloquent (liste anti-publicité ou anti-télémétrie)." : " Aucune ne vise un site sensible."));
        }

        private static readonly HashSet<string> KnownResolvers = new HashSet<string>
        {
            "1.1.1.1", "1.0.0.1", "1.1.1.2", "1.0.0.2", "1.1.1.3", "1.0.0.3", "8.8.8.8", "8.8.4.4", "9.9.9.9", "149.112.112.112", "9.9.9.11",
            "208.67.222.222", "208.67.220.220", "208.67.222.123", "208.67.220.123", "94.140.14.14", "94.140.15.15", "94.140.14.15", "94.140.15.16",
            "76.76.2.0", "76.76.10.0", "80.67.169.12", "80.67.169.40", "185.228.168.9", "185.228.169.9", "84.200.69.80", "84.200.70.40"
        };

        private static bool IsPrivate(IPAddress a)
        {
            var b = a.GetAddressBytes();
            return b[0] == 10 || b[0] == 127 || (b[0] == 172 && b[1] >= 16 && b[1] <= 31) || (b[0] == 192 && b[1] == 168) || (b[0] == 169 && b[1] == 254) || (b[0] == 100 && b[1] >= 64 && b[1] <= 127);
        }

        private static CheckResult DnsServers()
        {
            var seen = new List<string>();
            var odd = new List<string>();
            foreach (var n in LiveAdapters())
            {
                var props = n.GetIPProperties();
                string manual;
                using (var k = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\Tcpip\Parameters\Interfaces\" + n.Id))
                {
                    manual = k?.GetValue("NameServer")?.ToString() ?? "";
                }
                foreach (var d in props.DnsAddresses.Where(x => x.AddressFamily == AddressFamily.InterNetwork))
                {
                    var s = d.ToString();
                    if (seen.Contains(s))
                    {
                        continue;
                    }
                    seen.Add(s);
                    // Un résolveur public inconnu saisi à la main est la signature des maliciels « DNS changer ».
                    if (!IsPrivate(d) && !KnownResolvers.Contains(s) && Regex.Split(manual, @"[,\s]+").Contains(s))
                    {
                        odd.Add(s + " (" + n.Name + ")");
                    }
                }
            }
            if (seen.Count == 0)
            {
                return Na("Aucun serveur DNS configuré sur les cartes actives.");
            }
            var msg = "Serveurs DNS : " + string.Join(", ", seen) + ".";
            if (odd.Count > 0)
            {
                return Warn(msg + " Saisi à la main et inconnu : " + string.Join(", ", odd) + ". À garder seulement s'il a été choisi (fournisseur, entreprise, VPN).")
                    .Because("un serveur DNS public inconnu est configuré manuellement", 6).With(RunFix.Act("ncpa"), RunFix.Go("network", "Ouvrir Réseau"));
            }
            return Ok(msg + " Tous sont locaux, fournis par le DHCP ou des résolveurs publics reconnus.");
        }

        private static CheckResult BrowserPolicies()
        {
            var found = new List<string>();
            var forced = 0;
            var vendors = new[] { (@"Google\Chrome", "Chrome"), (@"Microsoft\Edge", "Edge"), (@"BraveSoftware\Brave", "Brave") };
            foreach (var hive in new[] { Registry.LocalMachine, Registry.CurrentUser })
            {
                foreach (var (path, name) in vendors)
                {
                    using var k = hive.OpenSubKey(@"SOFTWARE\Policies\" + path);
                    if (k == null)
                    {
                        continue;
                    }
                    using (var f = k.OpenSubKey("ExtensionInstallForcelist"))
                    {
                        if (f != null && f.ValueCount > 0)
                        {
                            forced += f.ValueCount;
                            found.Add(name + " : " + Plural(f.ValueCount, "extension imposée", "extensions imposées"));
                        }
                    }
                    if (k.GetValue("DefaultSearchProviderSearchURL") is string search)
                    {
                        found.Add(name + " : moteur de recherche imposé (" + Host(search) + ")");
                    }
                    if (k.GetValue("HomepageLocation") is string home)
                    {
                        found.Add(name + " : page d'accueil imposée (" + Host(home) + ")");
                    }
                }
                using var ff = hive.OpenSubKey(@"SOFTWARE\Policies\Mozilla\Firefox");
                if (ff != null)
                {
                    using var ext = ff.OpenSubKey(@"Extensions\Install");
                    using var set = ff.OpenSubKey("ExtensionSettings");
                    var n = (ext?.ValueCount ?? 0) + (set?.SubKeyCount ?? 0) + (set?.ValueCount ?? 0);
                    if (n > 0)
                    {
                        forced += n;
                        found.Add("Firefox : extensions gérées par stratégie");
                    }
                }
            }
            if (found.Count == 0)
            {
                return Ok("Aucune stratégie n'impose d'extension, de page d'accueil ou de moteur de recherche aux navigateurs.");
            }
            var msg = string.Join(" · ", found.Distinct()) + ". Le navigateur affiche alors « Géré par votre organisation ».";
            if (PartOfDomain(out var dom))
            {
                return Ok(msg + " Le poste est dans le domaine " + dom + " : ces réglages viennent probablement de l'entreprise.").With(RunFix.Act("browser-policies"), RunFix.Act("gpresult"));
            }
            return (forced > 0 ? Bad(msg) : Warn(msg)).Because(forced > 0
                    ? "des extensions sont imposées au navigateur hors de tout domaine, signe classique d'un logiciel publicitaire"
                    : "une stratégie impose la page d'accueil ou le moteur de recherche, souvent posée par un logiciel publicitaire", forced > 0 ? 8 : 5)
                .With(RunFix.Act("browser-policies"), RunFix.Act("defender-full"));
        }

        private static string Host(string url)
        {
            var m = Regex.Match(url ?? "", @"^[a-z]+://([^/:?#]+)", RegexOptions.IgnoreCase);
            return m.Success ? m.Groups[1].Value : url?.Length > 40 ? url.Substring(0, 40) + "…" : url;
        }

        /// <summary>
        /// Degré de soupçon d'une ligne de commande lancée automatiquement : 2 pour une technique d'attaquant (dossier temporaire,
        /// PowerShell encodé ou caché, hôte de script), 1 pour un exécutable posé dans le profil itinérant, 0 sinon.
        /// </summary>
        private static int Suspicion(string cmd)
        {
            var c = Environment.ExpandEnvironmentVariables(cmd ?? "").ToLowerInvariant();
            if (c.Length == 0)
            {
                return 0;
            }
            var temp = Path.GetTempPath().ToLowerInvariant().TrimEnd('\\');
            if (c.Contains(temp) || c.Contains(@"\windows\temp\") || c.Contains(@"\appdata\local\temp\") || c.Contains(@"\users\public\"))
            {
                return 2;
            }
            if (Regex.IsMatch(c, @"powershell(\.exe)?""?\s.*(-e(nc|ncodedcommand)?\s|-w(indowstyle)?\s+h(idden)?|frombase64string|downloadstring|iex\b|invoke-expression)"))
            {
                return 2;
            }
            if (Regex.IsMatch(c, @"\b(mshta|wscript|cscript)(\.exe)?\b") || Regex.IsMatch(c, @"regsvr32.*/i:\s*https?:") || Regex.IsMatch(c, @"rundll32(\.exe)?""?\s+[^,]*\\appdata\\"))
            {
                return 2;
            }
            if (Regex.IsMatch(c, @"\.(vbs|vbe|js|jse|wsf|hta)\b"))
            {
                return 2;
            }
            if (Regex.IsMatch(c, @"\\appdata\\roaming\\[^\\]+\.exe") || Regex.IsMatch(c, @"\\programdata\\[^\\]+\.exe"))
            {
                return 1;
            }
            return 0;
        }

        private static CheckResult SuspiciousRun()
        {
            var items = new List<(string Name, string Cmd)>();
            void Read(RegistryKey hive, string key)
            {
                using var k = hive.OpenSubKey(key);
                if (k == null)
                {
                    return;
                }
                foreach (var n in k.GetValueNames())
                {
                    items.Add((n, k.GetValue(n)?.ToString() ?? ""));
                }
            }
            foreach (var hive in new[] { Registry.CurrentUser, Registry.LocalMachine })
            {
                foreach (var key in new[] { @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run", @"SOFTWARE\Microsoft\Windows\CurrentVersion\RunOnce", @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Run" })
                {
                    Read(hive, key);
                }
            }
            foreach (var dir in new[] { Environment.GetFolderPath(Environment.SpecialFolder.Startup), Environment.GetFolderPath(Environment.SpecialFolder.CommonStartup) })
            {
                if (Directory.Exists(dir))
                {
                    foreach (var f in Directory.GetFiles(dir).Where(f => !f.EndsWith("desktop.ini", StringComparison.OrdinalIgnoreCase)))
                    {
                        items.Add((Path.GetFileName(f), f));
                    }
                }
            }
            // Winlogon : Shell et Userinit détournés lancent un programme à chaque ouverture de session, avant tout le reste.
            using (var w = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Winlogon"))
            {
                var shell = w?.GetValue("Shell")?.ToString() ?? "explorer.exe";
                var init = w?.GetValue("Userinit")?.ToString() ?? "";
                if (!Regex.IsMatch(shell.Trim(), @"^explorer\.exe$", RegexOptions.IgnoreCase))
                {
                    items.Add(("Winlogon Shell", shell));
                }
                if (init.Length > 0 && !Regex.IsMatch(init.Trim(), @"^[a-z]:\\windows\\system32\\userinit\.exe,?$", RegexOptions.IgnoreCase))
                {
                    items.Add(("Winlogon Userinit", init));
                }
            }

            var strong = items.Where(i => Suspicion(i.Cmd) == 2 || i.Name.StartsWith("Winlogon", StringComparison.Ordinal)).ToList();
            var weak = items.Where(i => Suspicion(i.Cmd) == 1).ToList();
            string Show((string Name, string Cmd) i) => i.Name + " → " + (i.Cmd.Length > 90 ? i.Cmd.Substring(0, 90) + "…" : i.Cmd);
            var fixes = new[] { RunFix.Go("system", "Gérer le démarrage"), RunFix.Act("defender-full") };
            if (strong.Count > 0)
            {
                return Bad(Plural(strong.Count, "lancement automatique suspect", "lancements automatiques suspects") + " : " + string.Join(" · ", strong.Take(3).Select(Show)) + ".")
                    .Because("un programme se relance à chaque session depuis un emplacement ou par une technique typiques des maliciels", 8).With(fixes);
            }
            if (weak.Count > 0)
            {
                return Warn(Plural(items.Count, "lancement automatique", "lancements automatiques") + ", dont " + weak.Count + " depuis un dossier de données : " + string.Join(" · ", weak.Take(3).Select(Show)) + ". Souvent légitime, à vérifier si le nom est inconnu.")
                    .Because("des programmes démarrent depuis des dossiers de données", 2).With(fixes);
            }
            return Ok(Plural(items.Count, "lancement automatique", "lancements automatiques") + ", aucun depuis un dossier temporaire ni par un script caché.");
        }

        private static async Task<CheckResult> SuspiciousTasks(RunContext ctx)
        {
            var rows = await Sh.PsRows(
                "@(Get-ScheduledTask -ErrorAction SilentlyContinue|Where-Object{$_.State -ne 'Disabled' -and $_.TaskPath -notlike '\\Microsoft\\*'}|ForEach-Object{$t=$_;$t.Actions|Where-Object{$_.Execute}|ForEach-Object{[pscustomobject]@{N=$t.TaskPath+$t.TaskName;E=[string]$_.Execute;A=[string]$_.Arguments}}})",
                2, ctx.Ct).ConfigureAwait(false);
            var list = rows.Select(r => new { Name = r.S("N"), Cmd = (r.S("E") + " " + r.S("A")).Trim() }).ToList();
            var strong = list.Where(t => Suspicion(t.Cmd) == 2).ToList();
            var weak = list.Where(t => Suspicion(t.Cmd) == 1).ToList();
            string Show(string n, string c) => n + " → " + (c.Length > 90 ? c.Substring(0, 90) + "…" : c);
            if (strong.Count > 0)
            {
                return Bad(Plural(strong.Count, "tâche planifiée suspecte", "tâches planifiées suspectes") + " : " + string.Join(" · ", strong.Take(3).Select(t => Show(t.Name, t.Cmd))) + ".")
                    .Because("une tâche planifiée lance un script caché ou un programme depuis un dossier temporaire", 8).With(RunFix.Act("tasks-sched"), RunFix.Go("planner", "Ouvrir le Planificateur"), RunFix.Act("defender-full"));
            }
            if (weak.Count > 0)
            {
                return Warn(Plural(list.Count, "tâche tierce", "tâches tierces") + ", dont " + weak.Count + " depuis un dossier de données : " + string.Join(" · ", weak.Take(3).Select(t => Show(t.Name, t.Cmd))) + ".")
                    .Because("des tâches planifiées lancent des programmes depuis des dossiers de données", 2).With(RunFix.Act("tasks-sched"));
            }
            return Ok(Plural(list.Count, "tâche planifiée tierce active", "tâches planifiées tierces actives") + ", aucune ne lance de script caché ni de programme temporaire.");
        }

        // ---------- Ouverture de session ----------

        private static CheckResult TempProfile()
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            var sid = WindowsIdentity.GetCurrent().User?.Value ?? "";
            const string list = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList";
            using var k = Registry.LocalMachine.OpenSubKey(list);
            var bak = k?.GetSubKeyNames().Where(n => n.EndsWith(".bak", StringComparison.OrdinalIgnoreCase)).ToList() ?? new List<string>();
            var mineBak = bak.Any(n => n.StartsWith(sid, StringComparison.OrdinalIgnoreCase));
            var fixes = new[] { RunFix.Act("sysdm", "Paramètres système avancés > Profils des utilisateurs"), RunFix.Act("regedit", "Clé ProfileList : renommer l'entrée .bak, à faire avec un technicien") };
            if (Regex.IsMatch(home, @"\\TEMP(\.[^\\]+)?$", RegexOptions.IgnoreCase))
            {
                return Bad("Session ouverte sur un profil temporaire (" + home + "). Rien de ce qui est fait ici ne sera gardé." + (mineBak ? " Une entrée .bak existe pour ce compte." : ""))
                    .Because("Windows n'a pas pu charger le profil et a ouvert un profil temporaire : les fichiers ne sont pas perdus, ils sont dans l'ancien dossier du profil.").With(fixes).Halt();
            }
            if (mineBak)
            {
                return Bad("Le compte a une entrée en double (.bak) dans la liste des profils : prochain profil temporaire probable.").Because("une entrée .bak du profil annonce un profil temporaire", 8).With(fixes);
            }
            if (bak.Count > 0)
            {
                return Warn("Profil " + home + " chargé normalement. " + Plural(bak.Count, "autre compte a", "autres comptes ont") + " une entrée .bak.").Because("des profils d'autres comptes sont dédoublés", 1).With(fixes);
            }
            long size = 0;
            try
            {
                size = DirSize(home, TimeSpan.FromSeconds(3), out _);
            }
            catch { }
            return Ok("Profil " + home + " chargé normalement" + (size > 0 ? ", au moins " + Fmt.Size(size) : "") + ".");
        }

        private static readonly Dictionary<int, string> ProfileIds = new Dictionary<int, string>
        {
            [1500] = "connexion refusée, profil introuvable", [1502] = "profil impossible à charger", [1508] = "registre du profil illisible",
            [1511] = "profil temporaire ouvert", [1515] = "copie de sauvegarde du profil utilisée", [1521] = "profil local introuvable",
            [1530] = "registre du profil retenu par une application à la fermeture", [1533] = "dossier du profil non supprimé"
        };

        private static CheckResult ProfileErrors()
        {
            var l = Events("Application", 30, new[] { "Microsoft-Windows-User Profiles Service" }, ProfileIds.Keys.ToArray(), max: 300);
            if (l.Count == 0)
            {
                return Ok("Aucune erreur du service de profils en 30 jours.");
            }
            var serious = l.Where(e => e.Id != 1530 && e.Id != 1533).ToList();
            var msg = string.Join(" · ", l.GroupBy(e => e.Id).OrderByDescending(g => g.Count()).Select(g => g.Key + " " + ProfileIds[g.Key] + " (" + g.Count() + ")")) + ".";
            if (serious.Count > 0)
            {
                return Bad(msg).Because("Windows a eu du mal à charger un profil (" + ProfileIds[serious[0].Id] + ")", 7).With(RunFix.Go("events", "Ouvrir le Journal d'événement"), RunFix.Act("sysdm"));
            }
            return Ok(msg + " Bénin la plupart du temps : une application garde le registre ouvert à la déconnexion.");
        }

        private static CheckResult GpoTime()
        {
            if (!PartOfDomain(out var dom))
            {
                return Ok("Poste hors domaine : seules les stratégies locales s'appliquent, en quelques instants.");
            }
            List<EvLite> l;
            try
            {
                l = EventRead.Query("Microsoft-Windows-GroupPolicy/Operational", EventRead.XPath(DateTime.Now.AddDays(-14), null, null, new[] { 8001 }), 10, false, true);
            }
            catch (EventLogNotFoundException)
            {
                return Na("Journal des stratégies de groupe absent.");
            }
            if (l.Count == 0)
            {
                return Na("Aucune application de stratégie utilisateur enregistrée en 14 jours.");
            }
            double Secs(EvLite e) => double.TryParse(e.D("PolicyElaspedTimeInSeconds"), out var s) ? s : 0;
            var last = Secs(l[0]);
            var avg = l.Select(Secs).Average();
            var cut = l.Count(e => e.D("IsConnectivityFailure").Equals("true", StringComparison.OrdinalIgnoreCase));
            var msg = "Stratégies du domaine " + dom + " appliquées en " + Math.Round(last) + " s à la dernière ouverture de session (moyenne " + Math.Round(avg) + " s sur " + l.Count + ")."
                      + (cut > 0 ? " " + Plural(cut, "fois", "fois") + " sans joindre le contrôleur de domaine." : "");
            var fixes = new[] { RunFix.Act("gpresult-html"), RunFix.Act("dc-find") };
            if (last >= 60)
            {
                return Bad(msg).Because("les stratégies de groupe allongent l'ouverture de session de plus d'une minute", 6).With(fixes);
            }
            if (last >= 20 || cut > 0)
            {
                return Warn(msg).Because(cut > 0 ? "le contrôleur de domaine n'est pas toujours joignable à l'ouverture de session" : "les stratégies de groupe ralentissent l'ouverture de session", 3).With(fixes);
            }
            return Ok(msg);
        }

        private static async Task<CheckResult> DomainReach(RunContext ctx)
        {
            var joined = await Task.Run(() => PartOfDomain(out var d) ? d : null).ConfigureAwait(false);
            if (joined == null)
            {
                return Ok("Poste hors domaine : pas de contrôleur à joindre.");
            }
            // Le nom vient de WMI, mais il part en argument d'un processus : on n'accepte qu'un nom DNS strict.
            if (!Regex.IsMatch(joined, @"^[A-Za-z0-9]([A-Za-z0-9-]{0,62}\.)+[A-Za-z0-9-]{1,63}$"))
            {
                return Na("Nom de domaine inattendu : « " + joined + " ».");
            }
            var r = await Sh.Run(Sh.System32("nslookup.exe"), "-type=SRV -timeout=3 _ldap._tcp.dc._msdcs." + joined, null, ctx.Ct).ConfigureAwait(false);
            var dcs = Regex.Matches(r.Out, @"svr hostname\s*=\s*(\S+)", RegexOptions.IgnoreCase).Cast<Match>().Select(m => m.Groups[1].Value.TrimEnd('.')).Distinct().ToList();
            if (dcs.Count == 0)
            {
                return Bad("Le DNS du poste ne connaît aucun contrôleur pour " + joined + ".").Because("le DNS du poste ne trouve pas les contrôleurs du domaine : il n'utilise pas le DNS de l'entreprise, ou le VPN est coupé", 7)
                    .With(RunFix.Act("ipconfig"), RunFix.Act("flushdns"), RunFix.Act("dc-find"));
            }
            foreach (var dc in dcs.Take(3))
            {
                if (await TcpOpen(dc, 389, 2500).ConfigureAwait(false))
                {
                    return Ok("Contrôleur " + dc + " joignable (LDAP). " + Plural(dcs.Count, "contrôleur déclaré", "contrôleurs déclarés") + " pour " + joined + ".").With(RunFix.Act("secure-channel"));
                }
            }
            return Bad(Plural(dcs.Count, "contrôleur trouvé", "contrôleurs trouvés") + " (" + string.Join(", ", dcs.Take(3)) + ") mais aucun ne répond sur le port LDAP.")
                .Because("les contrôleurs du domaine sont injoignables : réseau de l'entreprise ou VPN absent", 7).With(RunFix.Act("dc-find"), RunFix.Act("secure-channel"));
        }

        private static async Task<CheckResult> MappedDrives(RunContext ctx)
        {
            var drives = new List<(string Letter, string Path)>();
            using (var k = Registry.CurrentUser.OpenSubKey("Network"))
            {
                if (k != null)
                {
                    foreach (var n in k.GetSubKeyNames())
                    {
                        using (var d = k.OpenSubKey(n))
                        {
                            var p = d?.GetValue("RemotePath")?.ToString() ?? "";
                            if (p.StartsWith(@"\\", StringComparison.Ordinal))
                            {
                                drives.Add((n.ToUpperInvariant() + ":", p));
                            }
                        }
                    }
                }
            }
            if (drives.Count == 0)
            {
                return Ok("Aucun lecteur réseau persistant.");
            }
            var down = new List<string>();
            foreach (var g in drives.GroupBy(d => d.Path.Substring(2).Split('\\')[0], StringComparer.OrdinalIgnoreCase))
            {
                ctx.Ct.ThrowIfCancellationRequested();
                // Connexion TCP directe sur le port SMB : aucun nom ne passe par un interpréteur de commandes.
                if (!await TcpOpen(g.Key, 445, 2000).ConfigureAwait(false))
                {
                    down.AddRange(g.Select(d => d.Letter + " " + d.Path));
                }
            }
            var msg = Plural(drives.Count, "lecteur réseau", "lecteurs réseau") + " : " + string.Join(", ", drives.Take(4).Select(d => d.Letter + " " + d.Path)) + ".";
            if (down.Count > 0)
            {
                return Bad(msg + " Injoignable : " + string.Join(", ", down.Take(3)) + ".")
                    .Because("un lecteur réseau pointe vers un serveur injoignable, et Windows attend son délai à chaque ouverture de session et dans l'Explorateur", 6).With(RunFix.Act("smb-mapped"));
            }
            return Ok(msg + " Tous les serveurs répondent.");
        }
    }
}

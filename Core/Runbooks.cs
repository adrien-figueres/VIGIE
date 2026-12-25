using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.Eventing.Reader;
using System.IO;
using System.Linq;
using System.Management;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.ServiceProcess;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;

namespace Vigie.Core
{
    public enum CheckStatus { Pending, Running, Ok, Warn, Bad, Unavailable, Skipped }

    /// <summary>Correctif proposé : soit une action du catalogue, soit un module de Vigie.</summary>
    public sealed class RunFix
    {
        public string ActionId, Page, Tab, Label, Why;
        public static RunFix Act(string id, string why = null) => new RunFix { ActionId = id, Why = why };
        public static RunFix Go(string page, string label, string why = null) => new RunFix { Page = page, Label = label, Why = why };
        public static RunFix Crashes() => new RunFix { Page = "events", Tab = "crash", Label = "Ouvrir les Plantages" };
        public ToolAction Action => ActionId == null ? null : ActionRunner.Find(ActionId);
        public string Title => Label ?? Action?.Title ?? ActionId;
        public string Key => ActionId ?? "page:" + Page;
    }

    public sealed class CheckResult
    {
        public CheckStatus Status;
        public string Finding = "";
        public string Cause;               // Formulation pour le verdict quand ce contrôle est le meilleur suspect
        public bool Stop;                  // Couche fautive : inutile d'aller plus loin
        public int Rank;                   // Priorité parmi les suspects de même statut
        public List<RunFix> Fixes = new List<RunFix>();

        public CheckResult With(params RunFix[] f)
        {
            Fixes.AddRange(f);
            return this;
        }
        public CheckResult Because(string cause, int rank = 0)
        {
            Cause = cause;
            Rank = rank;
            return this;
        }
        public CheckResult Halt()
        {
            Stop = true;
            return this;
        }
    }

    public sealed class RunStep
    {
        public string Title;
        public CheckStatus Status = CheckStatus.Pending;
        public string Finding = "";
        public TimeSpan Took;
        public List<RunFix> Fixes = new List<RunFix>();
        public CheckStatus? Before;        // Statut au passage précédent, seulement s'il a changé
        public bool NeedsAdmin;            // Indisponible faute d'élévation
    }

    /// <summary>Le compte rendu d'un runbook, conservé en mémoire pour le module Rapport.</summary>
    public sealed class RunbookResult
    {
        public string RunbookId, Title, Verdict, Cause;
        public DateTime Started, Ended;
        public CheckStatus Worst;
        public bool Interrupted;
        public string Trend;               // Comparaison avec le passage précédent du même parcours
        public bool NeedsAdmin => Steps.Any(s => s.NeedsAdmin);
        public List<RunStep> Steps = new List<RunStep>();
        public List<RunFix> Fixes = new List<RunFix>();
    }

    public sealed class RunContext
    {
        public readonly Dictionary<string, object> Bag = new Dictionary<string, object>();
        public CancellationToken Ct;
    }

    public sealed class RunCheck
    {
        public string Title;
        public Func<RunContext, Task<CheckResult>> Probe;
        public TimeSpan? Timeout;          // Au-delà, le contrôle est abandonné : un WMI figé ne bloque plus tout le parcours
    }

    public sealed class Runbook
    {
        public string Id { get; set; }
        public string Title { get; set; }
        public string Hint { get; set; }
        public string Glyph { get; set; }
        public string Keywords = "";       // Mots du quotidien pour la recherche par symptôme
        public bool NoHalt;                // Bilan : on mesure tout, même après une couche fautive
        public string StopNote = "Non testé : la couche précédente est déjà en cause.";
        public List<RunCheck> Checks = new List<RunCheck>();
        public int Count => Checks.Count;
    }

    /// <summary>
    /// Les parcours de diagnostic : chaque contrôle est une mesure réelle en lecture seule.
    /// Aucun contrôle ne modifie la machine ; les correctifs ne sont que proposés.
    /// Le verdict reste une « cause probable » : Vigie mesure des symptômes, pas des certitudes.
    /// </summary>
    public static partial class Runbooks
    {
        private const string NeedAdmin = "Nécessite les droits administrateur : relancer Vigie avec élévation.";

        public static readonly List<RunbookResult> History = new List<RunbookResult>();
        public static event Action HistoryChanged;
        public static readonly IReadOnlyList<Runbook> All = Build();

        // ---------- Moteur ----------

        /// <summary>Déroule un runbook. <paramref name="onStep"/> est appelé avant et après chaque contrôle.</summary>
        public static async Task<RunbookResult> Run(Runbook book, Action<int, RunStep> onStep, CancellationToken ct, int paceMs = 0)
        {
            var res = new RunbookResult { RunbookId = book.Id, Title = book.Title, Started = DateTime.Now };
            res.Steps.AddRange(book.Checks.Select(c => new RunStep { Title = c.Title }));
            var ctx = new RunContext { Ct = ct };
            var outcomes = new List<CheckResult>();
            var stopped = false;

            for (var i = 0; i < book.Checks.Count; i++)
            {
                var step = res.Steps[i];
                if (stopped)
                {
                    step.Status = CheckStatus.Skipped;
                    step.Finding = book.StopNote;
                    onStep?.Invoke(i, step);
                    continue;
                }
                if (ct.IsCancellationRequested)
                {
                    res.Interrupted = true;
                    break;
                }

                step.Status = CheckStatus.Running;
                onStep?.Invoke(i, step);
                var sw = Stopwatch.StartNew();
                var r = await Bounded(book.Checks[i], ctx, ct).ConfigureAwait(false);
                sw.Stop();
                // Le bilan mesure tout : une couche fautive y est un constat parmi d'autres, pas une raison de s'arrêter.
                if (book.NoHalt)
                {
                    r.Stop = false;
                }
                // Un registre se lit en une milliseconde : le rythme laisse à l'œil le temps de suivre le déroulé.
                if (sw.ElapsedMilliseconds < paceMs)
                {
                    try
                    {
                        await Task.Delay(paceMs - (int)sw.ElapsedMilliseconds, ct).ConfigureAwait(false);
                    }
                    catch (TaskCanceledException) { }
                }
                if (ct.IsCancellationRequested)
                {
                    step.Status = CheckStatus.Pending;
                    res.Interrupted = true;
                    onStep?.Invoke(i, step);
                    break;
                }

                step.Took = sw.Elapsed;
                step.Status = r.Status;
                step.Finding = r.Finding;
                step.Fixes = r.Fixes;
                step.NeedsAdmin = r.Status == CheckStatus.Unavailable && !Elevation.IsAdmin && r.Finding.Contains(NeedAdmin);
                outcomes.Add(r);
                onStep?.Invoke(i, step);
                if (r.Stop)
                {
                    stopped = true;
                }
            }

            res.Ended = DateTime.Now;
            if (res.Interrupted)
            {
                res.Verdict = "Diagnostic interrompu avant la fin.";
                return res;
            }

            Conclude(res, outcomes);
            Compare(res, Latest(id: book.Id));
            lock (History)
            {
                History.Add(res);
            }
            Remember(res);
            HistoryChanged?.Invoke();
            Journal.Note("Diagnostic : " + book.Title, Summary(res),
                res.Worst == CheckStatus.Bad ? JournalLevel.Error : res.Worst == CheckStatus.Warn ? JournalLevel.Warning : JournalLevel.Success);
            return res;
        }

        private static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(45);

        /// <summary>
        /// Exécute une sonde avec un délai maximal. Une requête WMI figée ou un journal corrompu ne bloquent plus le parcours :
        /// la sonde est abandonnée (annulée si elle sait l'être) et le contrôle passe en Indisponible.
        /// </summary>
        private static async Task<CheckResult> Bounded(RunCheck check, RunContext ctx, CancellationToken ct)
        {
            var limit = check.Timeout ?? DefaultTimeout;
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(limit);
            ctx.Ct = cts.Token;
            var probe = Safe(check.Probe, ctx);
            var watchdog = Task.Delay(limit + TimeSpan.FromSeconds(1), ct);
            var done = await Task.WhenAny(probe, watchdog).ConfigureAwait(false);
            ctx.Ct = ct;
            if (ct.IsCancellationRequested)
            {
                return Na("Interrompu.");
            }
            if (done == probe && !(cts.IsCancellationRequested && probe.Result.Status == CheckStatus.Unavailable))
            {
                return probe.Result;
            }
            // La sonde continue peut-être en arrière-plan : on observe son exception pour qu'elle ne remonte pas plus tard.
            _ = probe.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
            return Na("Pas de réponse en " + (int)limit.TotalSeconds + " s : contrôle abandonné. Le service interrogé (WMI, journaux, PowerShell) est peut-être figé ; relancer le parcours, ou redémarrer le poste si cela se répète.");
        }

        /// <summary>Le dernier passage d'un parcours : cette session d'abord, sinon les passages conservés sur disque.</summary>
        public static RunbookResult Latest(string id)
        {
            lock (History)
            {
                var r = History.LastOrDefault(h => h.RunbookId == id);
                if (r != null)
                {
                    return r;
                }
            }
            return Archive().LastOrDefault(h => h.RunbookId == id);
        }

        private static int Severity(CheckStatus s) => s == CheckStatus.Ok ? 0 : s == CheckStatus.Warn ? 1 : s == CheckStatus.Bad ? 2 : -1;

        /// <summary>
        /// Rapproche chaque contrôle de son résultat au passage précédent. C'est ce qui dit si un correctif a servi,
        /// ou si un symptôme intermittent est revenu.
        /// </summary>
        private static void Compare(RunbookResult now, RunbookResult before)
        {
            if (before == null)
            {
                return;
            }
            int better = 0, worse = 0;
            foreach (var s in now.Steps)
            {
                var p = before.Steps.FirstOrDefault(x => x.Title == s.Title);
                if (p == null)
                {
                    continue;
                }
                int a = Severity(p.Status), b = Severity(s.Status);
                if (a < 0 || b < 0 || a == b)
                {
                    continue;
                }
                s.Before = p.Status;
                if (b < a)
                {
                    better++;
                }
                else
                {
                    worse++;
                }
            }
            var when = before.Ended.Date == DateTime.Today ? "à " + before.Ended.ToString("HH:mm") : "le " + before.Ended.ToString("dd/MM à HH:mm");
            now.Trend = better == 0 && worse == 0
                ? "Comme au passage " + when + " : aucun contrôle n'a changé de statut."
                : "Depuis le passage " + when + " : " + (better > 0 ? better + " contrôle(s) amélioré(s)" : "") + (better > 0 && worse > 0 ? ", " : "") + (worse > 0 ? worse + " dégradé(s)" : "") + ".";
        }

        private static async Task<CheckResult> Safe(Func<RunContext, Task<CheckResult>> probe, RunContext ctx)
        {
            try
            {
                return await probe(ctx).ConfigureAwait(false);
            }
            catch (UnauthorizedAccessException)
            {
                return Na(NeedAdmin);
            }
            catch (ManagementException ex) when (ex.ErrorCode == ManagementStatus.AccessDenied)
            {
                return Na(NeedAdmin);
            }
            catch (Exception ex)
            {
                return Na("Contrôle impossible sur ce poste : " + ex.Message);
            }
        }

        private static void Conclude(RunbookResult r, List<CheckResult> outs)
        {
            var bad = outs.Where(o => o.Status == CheckStatus.Bad).ToList();
            var warn = outs.Where(o => o.Status == CheckStatus.Warn).ToList();
            var na = outs.Count(o => o.Status == CheckStatus.Unavailable);
            var ok = outs.Count(o => o.Status == CheckStatus.Ok);
            r.Worst = bad.Count > 0 ? CheckStatus.Bad : warn.Count > 0 ? CheckStatus.Warn : ok > 0 ? CheckStatus.Ok : CheckStatus.Unavailable;

            var top = bad.Concat(warn).OrderBy(o => o.Status == CheckStatus.Bad ? 0 : 1).ThenByDescending(o => o.Rank).FirstOrDefault();
            var halted = outs.FirstOrDefault(o => o.Stop);
            if (halted != null)
            {
                r.Verdict = halted.Cause ?? halted.Finding;
                r.Cause = "Cause probable : " + Lower(halted.Finding);
            }
            else if (bad.Count > 0)
            {
                r.Verdict = bad.Count + " contrôle(s) sur " + outs.Count + " en défaut" + (warn.Count > 0 ? " et " + warn.Count + " point(s) d'attention." : ".");
                r.Cause = "Cause probable : " + Lower(top.Cause ?? top.Finding);
            }
            else if (warn.Count > 0)
            {
                r.Verdict = "Rien de bloquant, mais " + warn.Count + " point(s) d'attention sur " + outs.Count + " contrôles.";
                r.Cause = "Piste la plus probable : " + Lower(top.Cause ?? top.Finding);
            }
            else if (ok > 0)
            {
                r.Verdict = "Aucune anomalie mesurée sur " + ok + " contrôle(s).";
                r.Cause = "Le symptôme n'est pas expliqué par ces mesures : il peut être intermittent, le refaire apparaître puis relancer le parcours.";
            }
            else
            {
                r.Verdict = "Diagnostic incomplet : aucun contrôle n'a pu aboutir.";
                r.Cause = "Sans élévation, ces mesures ne sont pas accessibles.";
            }
            if (na > 0)
            {
                r.Verdict += " " + na + " contrôle(s) indisponible(s).";
            }

            // Le contrôle le plus suspect d'abord : ses correctifs sont les plus pertinents.
            var seen = new HashSet<string>();
            foreach (var f in outs.OrderBy(o => o.Status == CheckStatus.Bad ? 0 : o.Status == CheckStatus.Warn ? 1 : 2).ThenByDescending(o => o.Rank).SelectMany(o => o.Fixes))
            {
                if ((f.Page != null || f.Action != null) && seen.Add(f.Key))
                {
                    r.Fixes.Add(f);
                }
            }
        }

        private static string Lower(string s) => string.IsNullOrEmpty(s) ? "" : char.IsUpper(s[0]) && (s.Length < 2 || !char.IsUpper(s[1])) ? char.ToLower(s[0]) + s.Substring(1) : s;

        private static string Summary(RunbookResult r)
        {
            var l = new List<string> { r.Verdict };
            if (r.Cause != null)
            {
                l.Add(r.Cause);
            }
            if (r.Trend != null)
            {
                l.Add(r.Trend);
            }
            l.AddRange(r.Steps.Select(s => "- [" + StatusLabel(s.Status) + "] " + s.Title + " : " + s.Finding + (s.Before.HasValue ? " (avant : " + StatusLabel(s.Before.Value) + ")" : "")));
            return string.Join(Environment.NewLine, l);
        }

        /// <summary>Compte rendu en texte brut, prêt à coller dans un ticket ou un courriel.</summary>
        public static string Text(RunbookResult r)
        {
            var nl = Environment.NewLine;
            var head = "Diagnostic Vigie : " + r.Title + nl + Environment.MachineName + ", " + r.Started.ToString("dd/MM/yyyy HH:mm") + " (" + Math.Max(1, (int)(r.Ended - r.Started).TotalSeconds) + " s)" + nl + nl;
            var fixes = r.Fixes.Count == 0 ? "" : nl + nl + "Correctifs proposés :" + nl + string.Join(nl, r.Fixes.Select(f => "- " + f.Title + (f.Why != null ? " : " + f.Why : "")));
            return head + Summary(r) + fixes + nl + nl + "Les causes sont des hypothèses déduites des mesures, pas des certitudes.";
        }

        public static string StatusLabel(CheckStatus s) => s switch
        {
            CheckStatus.Ok => "OK",
            CheckStatus.Warn => "Attention",
            CheckStatus.Bad => "Problème",
            CheckStatus.Unavailable => "Indisponible",
            CheckStatus.Skipped => "Non testé",
            CheckStatus.Running => "En cours",
            _ => "En attente"
        };

        // ---------- Fabriques de résultats ----------

        private static CheckResult Ok(string f) => new CheckResult { Status = CheckStatus.Ok, Finding = f };
        private static CheckResult Warn(string f) => new CheckResult { Status = CheckStatus.Warn, Finding = f };
        private static CheckResult Bad(string f) => new CheckResult { Status = CheckStatus.Bad, Finding = f };
        private static CheckResult Na(string f) => new CheckResult { Status = CheckStatus.Unavailable, Finding = f };

        private static RunCheck C(string title, Func<RunContext, Task<CheckResult>> p, int seconds = 0)
            => new RunCheck { Title = title, Probe = p, Timeout = seconds > 0 ? TimeSpan.FromSeconds(seconds) : (TimeSpan?)null };

        /// <summary>Contrôle synchrone (WMI, registre, fichiers) déporté hors du fil appelant.</summary>
        private static RunCheck S(string title, Func<CheckResult> p) => new RunCheck { Title = title, Probe = _ => Task.Run(p) };

        private static RunCheck Admin(string title, string what) => new RunCheck
        {
            Title = title,
            Probe = _ => Task.FromResult(Na(what + " " + NeedAdmin))
        };

        private static List<Runbook> Build() => new List<Runbook>
        {
            new Runbook
            {
                Id = "quick", Title = "Bilan express", Hint = "Tout l'essentiel d'un coup, sans symptôme précis", Glyph = "", NoHalt = true,
                Keywords = "bilan général complet tout check-up santé vérifier contrôle global état machine",
                Checks = { S("Pression mémoire", MemoryPressure), S("Espace sur les volumes", Volumes), S("Arrêts inattendus (Kernel-Power 41)", Kernel41), S("Erreurs matérielles WHEA", Whea),
                    S("Erreurs de disque", DiskErrors), S("Périphériques en erreur", DevicesInError), S("Protection antivirus", DefenderState), C("Dernier correctif", WuLastPatch, 60),
                    S("Redémarrage en attente", WuReboot), S("Indice de stabilité", Stability), C("Sortie HTTPS", NetHttps), S("Durée de fonctionnement", UptimeCheck) }
            },
            new Runbook
            {
                Id = "slow", Title = "Le PC est lent", Hint = "Processeur, mémoire, disque, antivirus, démarrage", Glyph = "",
                Keywords = "lent lenteur rame ralenti freeze saccade performances ventilateur 100% gourmand",
                Checks = { C("Charge du processeur sur 5 secondes", CpuLoad), S("Pression mémoire", MemoryPressure), S("Fichier d'échange", PageFile),
                    C("Activité du disque système", DiskBusy), S("Antivirus installés", Antivirus), S("Temps de démarrage", BootTime),
                    S("Programmes au démarrage", StartupApps), C("Plan d'alimentation et fréquence", PowerAndFreq), S("Durée de fonctionnement", UptimeCheck) }
            },
            new Runbook
            {
                Id = "net", Title = "Pas de réseau ou d'Internet", Hint = "Carte, IP, passerelle, DNS, HTTPS, proxy", Glyph = "",
                Keywords = "internet réseau wifi wi-fi connexion câble dns site web navigateur box ethernet déconnecté hors ligne",
                StopNote = "Non testé : inutile tant que la couche précédente ne répond pas.",
                Checks = { S("Carte réseau active", NetAdapter), C("Liaison câble ou Wi-Fi", NetLink), S("Adresse IP", NetIp), C("Passerelle joignable", NetGateway),
                    C("Sortie Internet par IP", NetPing), C("Résolution DNS", NetDns), C("Proxy", NetProxy), C("Sortie HTTPS", NetHttps), C("Heure système", NetClock) }
            },
            new Runbook
            {
                Id = "disk", Title = "Disque plein", Hint = "Volumes, corbeille, temporaires, hibernation, vidages", Glyph = "",
                Keywords = "disque plein espace stockage saturé place c: go manque",
                Checks = { S("Espace sur les volumes", Volumes), S("Corbeille", RecycleBin), S("Fichiers temporaires", TempFolders), S("Hibernation et fichier d'échange", HiberPage),
                    S("Cache de Windows Update", WuCache), S("Vidages mémoire", DumpFiles), S("Dossiers du profil", ProfileFolders), C("Clichés instantanés", ShadowCopies) }
            },
            new Runbook
            {
                Id = "bsod", Title = "Écrans bleus et plantages", Hint = "Codes d'arrêt, arrêts brutaux, pilotes, matériel", Glyph = "",
                Keywords = "écran bleu bsod plantage crash redémarre tout seul reboot bugcheck minidump",
                Checks = { S("Minidumps récents", CrashDumps), S("Codes d'arrêt (événement 1001)", CrashCodes), S("Arrêts inattendus (Kernel-Power 41)", Kernel41), S("Erreurs matérielles WHEA", Whea),
                    S("Pilotes tiers récents", RecentDrivers), C("Dernière mise à jour de pilote", DriverUpdates, 90), S("Température", Thermal), S("Mémoire vive", RamCheck), S("Erreurs de disque", DiskErrors) }
            },
            new Runbook
            {
                Id = "apps", Title = "Une application plante", Hint = "Plantages, blocages, module fautif, dépendances", Glyph = "",
                Keywords = "application logiciel programme plante ferme quitte ne répond pas se fige bloque erreur dll runtime .net visual c++",
                Checks = { S("Plantages d'applications", AppCrashes), S("Applications qui ne répondent plus", AppHangs), S("Module fautif commun", CrashModules), S("Erreurs .NET", DotNetErrors),
                    S("Bibliothèques Visual C++", VcRedist), S("Pression mémoire", MemoryPressure), S("Antivirus installés", Antivirus), S("Indice de stabilité", Stability) }
            },
            new Runbook
            {
                Id = "wu", Title = "Windows Update bloqué", Hint = "Services, espace, erreurs, redémarrage, stratégies", Glyph = "",
                Keywords = "mise à jour update windows update bloqué échec erreur 0x8 correctif patch",
                Checks = { S("Services de mise à jour", WuServices), S("Espace disque", WuSpace), S("Erreurs dans les journaux", WuErrors), S("Redémarrage en attente", WuReboot),
                    C("Dernier correctif", WuLastPatch, 60), S("Stratégies de mise à jour", WuPolicy), C("Serveurs Microsoft joignables", WuReach), C("Santé de l'image (DISM)", DismCheck, 240) }
            },
            new Runbook
            {
                Id = "print", Title = "Impression en panne", Hint = "Spouleur, file, imprimante par défaut, pilotes", Glyph = "",
                Keywords = "imprimante impression imprimer file d'attente spouleur papier",
                Checks = { S("Service spouleur", Spooler), S("Imprimantes installées", Printers), S("Imprimante par défaut", DefaultPrinter), S("Travaux bloqués", PrintJobs),
                    S("Fichiers en file", SpoolFolder), S("Pilotes d'impression", PrintDrivers), C("Joignabilité de l'imprimante", PrinterReach), S("Erreurs d'impression récentes", PrintErrors) }
            },
            new Runbook
            {
                Id = "audio", Title = "Pas de son", Hint = "Services audio, sortie par défaut, volume, pilote", Glyph = "",
                Keywords = "son audio haut-parleur casque enceinte muet silence volume bluetooth hdmi",
                Checks = { S("Services audio", AudioServices), S("Cartes son", AudioHardware), S("Sorties audio", AudioEndpoints), S("Sortie par défaut", DefaultOutput),
                    S("Volume et sourdine", OutputVolume), S("Pilote audio", AudioDriver), S("Erreurs audio récentes", AudioErrors) }
            },
            new Runbook
            {
                Id = "devices", Title = "Périphérique non reconnu", Hint = "USB, pilotes manquants, codes d'erreur, veille USB", Glyph = "",
                Keywords = "usb périphérique clé souris clavier non reconnu pilote driver gestionnaire point d'exclamation webcam manette",
                Checks = { S("Périphériques en erreur", DevicesInError), S("Pilotes manquants", MissingDrivers), S("Échecs de chargement de pilote", DriverLoadErrors), S("Erreurs USB récentes", UsbErrors),
                    C("Mise en veille sélective USB", UsbSuspend), S("Pilotes tiers récents", RecentDrivers), S("Redémarrage en attente", WuReboot) }
            },
            new Runbook
            {
                Id = "malware", Title = "Comportement suspect", Hint = "Antivirus, menaces, hosts, DNS, navigateur, persistance", Glyph = "",
                Keywords = "virus malware maliciel pub publicité popup redirection navigateur piraté infecté suspect rançongiciel extension moteur de recherche",
                Checks = { S("Protection antivirus", DefenderState), S("Menaces détectées", RecentThreats), S("Fichier hosts", HostsFile), C("Proxy", NetProxy),
                    S("Serveurs DNS", DnsServers), S("Stratégies imposées au navigateur", BrowserPolicies), S("Lancements depuis des dossiers utilisateur", SuspiciousRun), C("Tâches planifiées suspectes", SuspiciousTasks, 60) }
            },
            new Runbook
            {
                Id = "boot", Title = "Démarrage lent", Hint = "Durée mesurée, programmes, services, disque", Glyph = "",
                Keywords = "démarrage allumage boot lent long attendre",
                Checks = { S("Durée du démarrage", BootTime), S("Programmes au démarrage", StartupApps), S("Services tiers automatiques", ThirdPartyServices), C("Tâches planifiées à l'ouverture", BootTasks, 60),
                    S("Démarrage rapide", FastStartup), S("Disque système", SystemDiskKind), S("Espace sur C:", WuSpace), S("Durée de fonctionnement", UptimeCheck) }
            },
            new Runbook
            {
                Id = "logon", Title = "Session lente ou profil temporaire", Hint = "Profil, stratégies, domaine, lecteurs réseau", Glyph = "",
                Keywords = "session ouverture connexion profil temporaire bureau vide fichiers disparus domaine gpo stratégie lecteur réseau",
                Checks = { S("Profil utilisateur", TempProfile), S("Erreurs du service de profils", ProfileErrors), S("Durée des stratégies de groupe", GpoTime), C("Contrôleur de domaine", DomainReach),
                    C("Lecteurs réseau", MappedDrives), S("Programmes au démarrage", StartupApps), C("Tâches planifiées à l'ouverture", BootTasks, 60) }
            },
            new Runbook
            {
                Id = "heat", Title = "Surchauffe, batterie, arrêts brutaux", Hint = "Température, bridage, batterie, coupures", Glyph = "",
                Keywords = "chaud chauffe surchauffe ventilateur bruit batterie autonomie s'éteint coupure arrêt brutal",
                Checks = { S("Température", Thermal), C("Charge du processeur sur 5 secondes", CpuLoad), S("Bridage du processeur", Throttling), S("Arrêts inattendus (Kernel-Power 41)", Kernel41),
                    S("Erreurs matérielles WHEA", Whea), S("Batterie", Battery), S("Usure de la batterie", BatteryWear), C("Plan d'alimentation et fréquence", PowerAndFreq) }
            }
        };

        // ---------- Aides communes ----------

        private static List<ManagementBaseObject> Wmi(string wql, string scope = @"root\cimv2") => Health.Query(wql, scope);

        private static string SysDrive => Path.GetPathRoot(Environment.SystemDirectory);

        private static long DirSize(string path, TimeSpan budget, out bool partial)
        {
            long total = 0;
            partial = false;
            var sw = Stopwatch.StartNew();
            var stack = new Stack<string>();
            stack.Push(path);
            while (stack.Count > 0)
            {
                if (sw.Elapsed > budget)
                {
                    partial = true;
                    break;
                }
                var d = stack.Pop();
                try
                {
                    var info = new DirectoryInfo(d);
                    if (!info.Exists)
                    {
                        continue;
                    }
                    foreach (var e in info.EnumerateFileSystemInfos())
                    {
                        if ((e.Attributes & FileAttributes.ReparsePoint) != 0)
                        {
                            continue;
                        }
                        if (e is FileInfo f)
                        {
                            total += f.Length;
                        }
                        else
                        {
                            stack.Push(e.FullName);
                        }
                    }
                }
                catch (UnauthorizedAccessException)
                {
                    partial = true;
                }
                catch (IOException)
                {
                    partial = true;
                }
            }
            return total;
        }

        private static object Reg(string key, string name)
        {
            using var k = Registry.LocalMachine.OpenSubKey(key);
            return k?.GetValue(name);
        }

        private static bool PendingReboot()
        {
            using var a = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Component Based Servicing\RebootPending");
            using var b = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\WindowsUpdate\Auto Update\RebootRequired");
            return a != null || b != null;
        }

        private static async Task<bool> PingOk(string host, int timeout = 1500, int tries = 2)
        {
            for (var i = 0; i < tries; i++)
            {
                try
                {
                    using var p = new Ping();
                    var r = await p.SendPingAsync(host, timeout).ConfigureAwait(false);
                    if (r.Status == IPStatus.Success)
                    {
                        return true;
                    }
                }
                catch { }
            }
            return false;
        }

        private static List<NetworkInterface> LiveAdapters() => NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.NetworkInterfaceType != NetworkInterfaceType.Loopback && n.NetworkInterfaceType != NetworkInterfaceType.Tunnel)
            .Where(n => n.OperationalStatus == OperationalStatus.Up)
            .ToList();

        /// <summary>La carte qui porte la route par défaut, sinon la première carte active.</summary>
        private static NetworkInterface MainAdapter()
        {
            var live = LiveAdapters();
            return live.FirstOrDefault(n => n.GetIPProperties().GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any)))
                   ?? live.FirstOrDefault();
        }

        // ---------- Performance ----------

        private static async Task<CheckResult> CpuLoad(RunContext ctx)
        {
            var before = ProcessTimes();
            var samples = new List<double>();
            var total0 = SystemBusy();
            var sw = Stopwatch.StartNew();
            for (var i = 0; i < 5; i++)
            {
                await Task.Delay(1000, ctx.Ct).ConfigureAwait(false);
            }
            sw.Stop();
            var load = Math.Max(0, Math.Min(1, (SystemBusy() - total0) / (sw.Elapsed.TotalMilliseconds * Environment.ProcessorCount)));
            ctx.Bag["cpu"] = load;

            var after = ProcessTimes();
            var top = after.Select(kv => new { kv.Value.Name, Delta = before.TryGetValue(kv.Key, out var b) ? kv.Value.Ms - b.Ms : 0 })
                .GroupBy(x => x.Name).Select(g => new { Name = g.Key, Ms = g.Sum(x => x.Delta) })
                .OrderByDescending(x => x.Ms).FirstOrDefault();
            var share = top == null ? 0 : top.Ms / (sw.Elapsed.TotalMilliseconds * Environment.ProcessorCount);
            var who = top != null && share >= .05 ? " Le plus gourmand : " + top.Name + " (" + Fmt.Pct(share) + " de la capacité totale)." : "";

            if (load >= .85)
            {
                return Bad("Processeur à " + Fmt.Pct(load) + " en moyenne sur 5 s." + who)
                    .Because("le processeur est saturé" + (top != null ? " par " + top.Name : ""), 3).With(RunFix.Go("system", "Voir les processus"), RunFix.Act("resmon"));
            }
            if (load >= .55)
            {
                return Warn("Processeur à " + Fmt.Pct(load) + " en moyenne sur 5 s." + who)
                    .Because("charge processeur soutenue" + (top != null ? ", surtout " + top.Name : ""), 1).With(RunFix.Go("system", "Voir les processus"));
            }
            return Ok("Processeur à " + Fmt.Pct(load) + " en moyenne sur 5 s, pas de saturation." + who);
        }

        private static double SystemBusy()
        {
            GetSystemTimes(out var idle, out var kernel, out var user);
            return (kernel + user - idle) / 10000.0;
        }

        private sealed class ProcTime
        {
            public string Name;
            public double Ms;
        }

        private static Dictionary<int, ProcTime> ProcessTimes()
        {
            var d = new Dictionary<int, ProcTime>();
            foreach (var p in Process.GetProcesses())
            {
                using (p)
                {
                    try
                    {
                        if (p.Id != 0)
                        {
                            d[p.Id] = new ProcTime { Name = p.ProcessName, Ms = p.TotalProcessorTime.TotalMilliseconds };
                        }
                    }
                    catch { } // Processus protégés : leurs temps ne sont pas lisibles sans élévation.
                }
            }
            return d;
        }

        private static CheckResult MemoryPressure()
        {
            var o = Wmi("SELECT TotalVisibleMemorySize,FreePhysicalMemory FROM Win32_OperatingSystem").First();
            var total = Convert.ToInt64(o["TotalVisibleMemorySize"]) * 1024;
            var free = Convert.ToInt64(o["FreePhysicalMemory"]) * 1024;
            var used = 1 - (double)free / total;
            var top = Process.GetProcesses().Select(p =>
            {
                using (p)
                {
                    try
                    {
                        return new { p.ProcessName, p.WorkingSet64 };
                    }
                    catch
                    {
                        return new { ProcessName = "", WorkingSet64 = 0L };
                    }
                }
            })
                .GroupBy(p => p.ProcessName).Select(g => new { Name = g.Key, Size = g.Sum(x => x.WorkingSet64) }).OrderByDescending(p => p.Size).First();
            var msg = "RAM utilisée à " + Fmt.Pct(used) + " (" + Fmt.Size(total - free) + " sur " + Fmt.Size(total) + "). Le plus gros : " + top.Name + ", " + Fmt.Size(top.Size) + ".";
            if (used >= .92)
            {
                return Bad(msg).Because("la mémoire vive est saturée, Windows pagine sur le disque", 3).With(RunFix.Go("system", "Voir les processus"));
            }
            if (used >= .80)
            {
                return Warn(msg).Because("mémoire vive proche de la saturation", 1).With(RunFix.Go("system", "Voir les processus"));
            }
            if (total < 6L * 1024 * 1024 * 1024)
            {
                return Warn(msg + " Seulement " + Fmt.Size(total) + " installés : c'est peu pour Windows 10/11.").Because("mémoire vive installée faible");
            }
            return Ok(msg);
        }

        private static CheckResult PageFile()
        {
            var l = Wmi("SELECT Name,CurrentUsage,PeakUsage,AllocatedBaseSize FROM Win32_PageFileUsage");
            if (l.Count == 0)
            {
                return Warn("Aucun fichier d'échange actif : une application gourmande peut planter faute de mémoire.").With(RunFix.Act("sysdm", "Performances > Mémoire virtuelle"));
            }
            long used = 0, alloc = 0, peak = 0;
            foreach (var p in l)
            {
                used += Convert.ToInt64(p["CurrentUsage"]);
                alloc += Convert.ToInt64(p["AllocatedBaseSize"]);
                peak += Convert.ToInt64(p["PeakUsage"]);
            }
            var r = alloc > 0 ? (double)used / alloc : 0;
            var msg = "Fichier d'échange utilisé à " + Fmt.Pct(r) + " (" + used + " Mo sur " + alloc + " Mo, pic à " + peak + " Mo).";
            if (r >= .80)
            {
                return Warn(msg).Because("le fichier d'échange est très sollicité, signe d'un manque de RAM", 1);
            }
            return Ok(msg);
        }

        private static async Task<CheckResult> DiskBusy(RunContext ctx)
        {
            var name = SysDrive.Substring(0, 2);
            // Compteurs bruts : deux relevés suffisent, la classe formatée renvoie 0 sur une requête isolée.
            const string q = "SELECT PercentIdleTime,Timestamp_Sys100NS FROM Win32_PerfRawData_PerfDisk_LogicalDisk WHERE Name='";
            var a = await Task.Run(() => Wmi(q + name + "'").FirstOrDefault()).ConfigureAwait(false);
            await Task.Delay(3000, ctx.Ct).ConfigureAwait(false);
            var z = await Task.Run(() => Wmi(q + name + "'").FirstOrDefault()).ConfigureAwait(false);
            if (a == null || z == null)
            {
                return Na("Compteurs de disque indisponibles sur ce poste.");
            }
            var span = Convert.ToDouble(z["Timestamp_Sys100NS"]) - Convert.ToDouble(a["Timestamp_Sys100NS"]);
            var idle = Convert.ToDouble(z["PercentIdleTime"]) - Convert.ToDouble(a["PercentIdleTime"]);
            var b = span > 0 ? Math.Max(0, Math.Min(100, 100 - idle / span * 100)) : 0;
            var d = new DriveInfo(name);
            var free = (double)d.AvailableFreeSpace / d.TotalSize;
            var msg = name + " occupé à " + Math.Round(b) + " %, " + Fmt.Size(d.AvailableFreeSpace) + " libres (" + Fmt.Pct(free) + ").";
            if (free < .05)
            {
                return Bad(msg + " Moins de 5 % libres.").Because("le disque système est presque plein", 4).With(RunFix.Go("clean", "Ouvrir Nettoyage"));
            }
            if (b >= 85)
            {
                return Bad(msg).Because("le disque système est saturé d'accès", 3).With(RunFix.Act("resmon", "Onglet Disque"), RunFix.Go("disks", "Voir la santé des disques"));
            }
            if (free < .10)
            {
                return Warn(msg + " Moins de 10 % libres.").Because("espace libre faible sur le disque système", 1).With(RunFix.Go("clean", "Ouvrir Nettoyage"));
            }
            if (b >= 50)
            {
                return Warn(msg).Because("disque système très sollicité", 1).With(RunFix.Act("resmon", "Onglet Disque"));
            }
            return Ok(msg);
        }

        private static CheckResult Antivirus()
        {
            var names = Wmi("SELECT displayName FROM AntiVirusProduct", @"root\SecurityCenter2").Select(o => o["displayName"]?.ToString()).Where(n => !string.IsNullOrEmpty(n)).Distinct().ToList();
            if (names.Count == 0)
            {
                return Na("Le Centre de sécurité ne renvoie aucun antivirus (Windows Server ou service absent).");
            }
            var third = names.Where(n => n.IndexOf("Windows Defender", StringComparison.OrdinalIgnoreCase) < 0 && n.IndexOf("Microsoft Defender", StringComparison.OrdinalIgnoreCase) < 0).ToList();
            if (third.Count >= 2)
            {
                return Bad("Plusieurs antivirus tiers actifs : " + string.Join(", ", third) + ". Leurs analyses se cumulent et se gênent.")
                    .Because("plusieurs antivirus se concurrencent", 2).With(RunFix.Act("appwiz", "En désinstaller un"));
            }
            return Ok(names.Count == 1 ? "Un seul antivirus : " + names[0] + "." : "Antivirus déclarés : " + string.Join(", ", names) + ".");
        }

        private static CheckResult BootTime()
        {
            List<EvLite> l;
            try
            {
                l = EventRead.Query("Microsoft-Windows-Diagnostics-Performance/Operational", EventRead.XPath(null, null, null, new[] { 100 }), 5, false, true);
            }
            catch (EventLogNotFoundException)
            {
                return Na("Le journal de performance du démarrage est absent sur ce poste.");
            }
            catch (UnauthorizedAccessException)
            {
                return Na("Le journal de performance du démarrage n'est pas lisible. " + NeedAdmin);
            }
            if (l.Count == 0)
            {
                return Na(Elevation.IsAdmin ? "Aucune durée de démarrage enregistrée par Windows." : "Aucune durée lisible : ce journal est réservé aux administrateurs. " + NeedAdmin);
            }
            var last = long.TryParse(l[0].D("BootTime"), out var ms) ? ms / 1000.0 : 0;
            var avg = l.Select(e => long.TryParse(e.D("BootTime"), out var v) ? v / 1000.0 : 0).Where(v => v > 0).DefaultIfEmpty(0).Average();
            var msg = "Dernier démarrage : " + Math.Round(last) + " s, moyenne sur " + l.Count + " : " + Math.Round(avg) + " s.";
            if (last >= 120)
            {
                return Bad(msg).Because("démarrage très long, mesuré par Windows", 2).With(RunFix.Act("boot-time"), RunFix.Go("system", "Voir le démarrage"));
            }
            if (last >= 60)
            {
                return Warn(msg).Because("démarrage long, mesuré par Windows", 1).With(RunFix.Go("system", "Voir le démarrage"));
            }
            return Ok(msg);
        }

        private static CheckResult StartupApps()
        {
            var names = new List<string>();
            void Read(RegistryKey hive, string run, string approved)
            {
                using var k = hive.OpenSubKey(run);
                if (k == null)
                {
                    return;
                }
                using var a = hive.OpenSubKey(approved);
                foreach (var n in k.GetValueNames())
                {
                    // Le gestionnaire des tâches note la désactivation dans le premier octet (bit 0).
                    var off = a?.GetValue(n) is byte[] b && b.Length > 0 && (b[0] & 1) == 1;
                    if (!off && n.Length > 0)
                    {
                        names.Add(n);
                    }
                }
            }
            const string run = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run";
            const string ap = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";
            Read(Registry.LocalMachine, run, ap);
            Read(Registry.CurrentUser, run, ap);
            Read(Registry.LocalMachine, @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Run", @"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run32");
            foreach (var dir in new[] { Environment.GetFolderPath(Environment.SpecialFolder.Startup), Environment.GetFolderPath(Environment.SpecialFolder.CommonStartup) })
            {
                if (Directory.Exists(dir))
                {
                    names.AddRange(Directory.GetFiles(dir).Where(f => !f.EndsWith("desktop.ini", StringComparison.OrdinalIgnoreCase)).Select(Path.GetFileNameWithoutExtension));
                }
            }

            names = names.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var msg = names.Count + " programme(s) lancés à l'ouverture de session" + (names.Count > 0 ? " : " + string.Join(", ", names.Take(6)) + (names.Count > 6 ? "…" : "") : "") + ".";
            if (names.Count >= 15)
            {
                return Warn(msg).Because("trop de programmes au démarrage", 1).With(RunFix.Go("system", "Gérer le démarrage"));
            }
            return Ok(msg);
        }

        private static async Task<CheckResult> PowerAndFreq(RunContext ctx)
        {
            var r = await Sh.Run(Sh.System32("powercfg.exe"), "/getactivescheme", null, ctx.Ct).ConfigureAwait(false);
            var m = Regex.Match(r.Out, @"([0-9a-f]{8}-[0-9a-f-]{27})\s*\((.+)\)", RegexOptions.IgnoreCase);
            if (!m.Success)
            {
                return Na("Plan d'alimentation non lisible.");
            }
            var guid = m.Groups[1].Value.ToLowerInvariant();
            var name = m.Groups[2].Value.Trim();
            var t = FreqSample();
            var msg = "Plan « " + name + " »." + (t.perf > 0 ? " Fréquence à " + Math.Round(t.perf) + " % de la nominale." : "");
            if (guid == "a1841308-3541-4fab-bc81-f71556f20b4a")
            {
                return Warn(msg + " Le mode économie bride le processeur.").Because("plan d'alimentation Économies d'énergie", 1).With(RunFix.Act("powerplans"));
            }
            var load = ctx.Bag.TryGetValue("cpu", out var c) ? (double)c : 0;
            if (load > .5 && t.perf > 0 && t.perf < 70)
            {
                return Warn(msg + " Fréquence basse malgré la charge : bridage thermique ou énergétique probable.").Because("processeur bridé sous charge", 2).With(RunFix.Act("energy"));
            }
            return Ok(msg);
        }

        private static (double perf, double limit) FreqSample()
        {
            try
            {
                var o = Wmi("SELECT PercentProcessorPerformance,PercentPerformanceLimit FROM Win32_PerfFormattedData_Counters_ProcessorInformation WHERE Name='_Total'").FirstOrDefault();
                return o == null ? (0, 0) : (Convert.ToDouble(o["PercentProcessorPerformance"]), Convert.ToDouble(o["PercentPerformanceLimit"]));
            }
            catch
            {
                return (0, 0);
            }
        }

        private static CheckResult Throttling()
        {
            var t = FreqSample();
            var msg = t.limit > 0 ? "Limite de performance à " + Math.Round(t.limit) + " %, fréquence à " + Math.Round(t.perf) + " % de la nominale." : "Compteurs de bridage indisponibles.";
            int events = 0;
            try
            {
                events = EventRead.Count("System", EventRead.XPath(DateTime.Now.AddDays(-30), null, new[] { "Microsoft-Windows-Kernel-Processor-Power" }, new[] { 37 }));
            }
            catch { }
            if (events > 0)
            {
                msg += " " + events + " bridage(s) firmware en 30 jours (événement 37).";
            }
            if (t.limit == 0 && events == 0)
            {
                return Na(msg);
            }
            if (t.limit > 0 && t.limit < 100)
            {
                return Bad(msg).Because("le processeur est bridé en ce moment, chaleur ou alimentation", 3).With(RunFix.Act("energy"));
            }
            if (events >= 5)
            {
                return Warn(msg).Because("bridages répétés du processeur par le firmware", 2).With(RunFix.Go("events", "Ouvrir le Journal d'événement"));
            }
            return Ok(msg);
        }

        private static CheckResult UptimeCheck()
        {
            var u = Telemetry.Uptime;
            var msg = "Allumé depuis " + Fmt.Span(u) + (PendingReboot() ? ", redémarrage en attente." : ".");
            if (u.TotalDays >= 14)
            {
                return Warn(msg).Because("session très longue : un redémarrage peut suffire", 1).With(RunFix.Act("reboot-now"));
            }
            return Ok(msg);
        }

        // ---------- Réseau, couche par couche ----------

        private static CheckResult NetAdapter()
        {
            var live = LiveAdapters();
            var hard = NetworkInterface.GetAllNetworkInterfaces().Where(n => n.NetworkInterfaceType == NetworkInterfaceType.Ethernet || n.NetworkInterfaceType == NetworkInterfaceType.Wireless80211).ToList();
            if (live.Count == 0)
            {
                var b = Bad(hard.Count == 0 ? "Aucune carte réseau détectée par Windows." : hard.Count + " carte(s) présente(s), aucune connectée.").With(RunFix.Act("ncpa"), RunFix.Act("devices-bad"));
                return b.Because("Aucune carte n'est active : le problème est au niveau de la carte ou du câble, pas d'Internet.").Halt();
            }
            var main = MainAdapter();
            return Ok(live.Count + " carte(s) active(s). Principale : " + main.Name + " (" + main.Description + ").");
        }

        private static async Task<CheckResult> NetLink(RunContext ctx)
        {
            var main = MainAdapter();
            if (main == null)
            {
                return Na("Aucune carte active.");
            }
            var speed = main.Speed > 0 ? main.Speed >= 1000000000 ? (main.Speed / 1000000000.0).ToString("0.#") + " Gb/s" : (main.Speed / 1000000) + " Mb/s" : "débit inconnu";
            if (main.NetworkInterfaceType == NetworkInterfaceType.Wireless80211)
            {
                var o = (await Sh.Run(Sh.System32("netsh.exe"), "wlan show interfaces", null, ctx.Ct).ConfigureAwait(false)).Out;
                var m = Regex.Match(o, @"(\d{1,3})\s*%");
                var sig = m.Success ? int.Parse(m.Groups[1].Value) : -1;
                if (sig >= 0 && sig < 35)
                {
                    return Warn("Wi-Fi faible : signal à " + sig + " %, liaison " + speed + ".").Because("signal Wi-Fi faible", 2).With(RunFix.Act("wifi-iface"), RunFix.Act("wifi-networks"));
                }
                return Ok("Wi-Fi connecté" + (sig >= 0 ? ", signal à " + sig + " %" : "") + ", liaison " + speed + ".");
            }
            if (main.Speed > 0 && main.Speed < 100000000)
            {
                return Warn("Liaison filaire à seulement " + speed + " : câble ou port abîmé probable.").Because("liaison réseau négociée trop bas, câble suspect", 2);
            }
            return Ok("Liaison " + (main.NetworkInterfaceType == NetworkInterfaceType.Ethernet ? "filaire" : main.NetworkInterfaceType.ToString()) + " à " + speed + ".");
        }

        private static CheckResult NetIp()
        {
            var main = MainAdapter();
            if (main == null)
            {
                return Na("Aucune carte active.");
            }
            var props = main.GetIPProperties();
            var ip = props.UnicastAddresses.FirstOrDefault(a => a.Address.AddressFamily == AddressFamily.InterNetwork)?.Address;
            if (ip == null)
            {
                return Bad("La carte n'a aucune adresse IPv4.").With(RunFix.Act("renew"), RunFix.Act("ipconfig"))
                    .Because("La carte est connectée mais n'a pas d'adresse : le problème est le DHCP.").Halt();
            }
            if (ip.ToString().StartsWith("169.254.", StringComparison.Ordinal))
            {
                return Bad("Adresse APIPA " + ip + " : le serveur DHCP n'a pas répondu.").With(RunFix.Act("renew"), RunFix.Act("ipconfig"))
                    .Because("La carte est connectée mais le DHCP ne répond pas : le problème est l'attribution d'adresse.").Halt();
            }
            var gw = props.GatewayAddresses.FirstOrDefault(g => g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any))?.Address;
            if (gw == null)
            {
                return Bad("Adresse " + ip + " mais aucune passerelle configurée.").With(RunFix.Act("renew"), RunFix.Act("route"))
                    .Because("La carte a une adresse mais pas de passerelle : le poste ne peut pas sortir du réseau local.").Halt();
            }
            return Ok("Adresse " + ip + (props.GetIPv4Properties()?.IsDhcpEnabled == true ? " (DHCP)" : " (statique)") + ", passerelle " + gw + ".");
        }

        private static IPAddress Gateway() => MainAdapter()?.GetIPProperties().GatewayAddresses.FirstOrDefault(g => g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any))?.Address;

        private static async Task<CheckResult> NetGateway(RunContext ctx)
        {
            var gw = Gateway();
            if (gw == null)
            {
                return Na("Aucune passerelle à tester.");
            }
            if (await PingOk(gw.ToString()).ConfigureAwait(false))
            {
                return Ok("La passerelle " + gw + " répond au ping.");
            }
            // Certains routeurs ignorent le ping : on ne conclut à une panne que si l'extérieur échoue aussi.
            if (await PingOk("1.1.1.1").ConfigureAwait(false))
            {
                return Ok("La passerelle " + gw + " ignore le ping, mais Internet répond : elle filtre simplement l'ICMP.");
            }
            return Bad("La passerelle " + gw + " ne répond pas.").With(RunFix.Act("arp"), RunFix.Act("renew"))
                .Because("La carte a une adresse mais la passerelle ne répond pas : le problème est sur le réseau local, box ou commutateur.").Halt();
        }

        private static async Task<CheckResult> NetPing(RunContext ctx)
        {
            var a = await PingOk("1.1.1.1").ConfigureAwait(false);
            var b = a || await PingOk("8.8.8.8").ConfigureAwait(false);
            ctx.Bag["ping"] = a || b;
            if (a || b)
            {
                return Ok("Internet répond au ping par adresse IP (" + (a ? "1.1.1.1" : "8.8.8.8") + ").");
            }
            return Warn("Pas de réponse au ping vers 1.1.1.1 et 8.8.8.8. Certains réseaux bloquent le ping : le test HTTPS tranchera.")
                .Because("la sortie Internet ne répond pas au ping", 1).With(RunFix.Act("tracert"));
        }

        private static async Task<CheckResult> NetDns(RunContext ctx)
        {
            var servers = MainAdapter()?.GetIPProperties().DnsAddresses.Where(d => d.AddressFamily == AddressFamily.InterNetwork).Select(d => d.ToString()).ToList() ?? new List<string>();
            var list = servers.Count > 0 ? string.Join(", ", servers) : "aucun serveur";
            // Deux noms d'hébergeurs différents : un seul nom en panne chez son hébergeur ne fait pas conclure à un DNS cassé.
            foreach (var name in new[] { "www.microsoft.com", "www.cloudflare.com" })
            {
                var sw = Stopwatch.StartNew();
                var look = Dns.GetHostAddressesAsync(name);
                var done = await Task.WhenAny(look, Task.Delay(5000, ctx.Ct)).ConfigureAwait(false);
                sw.Stop();
                if (done == look && look.Status == TaskStatus.RanToCompletion && look.Result.Length > 0)
                {
                    var msg = name + " résolu en " + sw.ElapsedMilliseconds + " ms via " + list + ".";
                    if (sw.ElapsedMilliseconds > 1500)
                    {
                        return Warn(msg + " C'est lent : chaque nouvelle page attend le DNS.").Because("résolution DNS lente", 2).With(RunFix.Act("flushdns"), RunFix.Go("network", "Ouvrir Réseau"));
                    }
                    return Ok(msg);
                }
            }

            // Contre-épreuve : le même nom demandé directement à un résolveur public, sans passer par ceux de la carte.
            var direct = await Sh.Run(Sh.System32("nslookup.exe"), "-type=A -timeout=3 -retry=1 www.microsoft.com 1.1.1.1", null, ctx.Ct).ConfigureAwait(false);
            var publicOk = Regex.Matches(direct.Out, @"\b\d{1,3}\.\d{1,3}\.\d{1,3}\.\d{1,3}\b").Cast<Match>().Any(m => m.Value != "1.1.1.1");
            var ping = ctx.Bag.TryGetValue("ping", out var p) && (bool)p;
            var r = Bad("Le DNS du poste ne répond pas (serveurs : " + list + ")." + (publicOk ? " Le résolveur public 1.1.1.1, lui, répond." : ""))
                .With(RunFix.Act("flushdns"), RunFix.Act("nslookup"), RunFix.Act("hosts"), RunFix.Go("network", "Ouvrir Réseau"));
            if (publicOk)
            {
                return r.Because("Internet répond mais les serveurs DNS configurés (" + list + ") non : changer de serveur DNS ou redémarrer la box suffit en général.").Halt();
            }
            return r.Because(ping
                ? "La carte, la passerelle et Internet répondent, le DNS non, même vers un résolveur public : un filtrage du port 53 est probable."
                : "La carte et la passerelle répondent, le DNS non : le problème est le DNS, ou la sortie Internet.").Halt();
        }

        private static async Task<CheckResult> NetProxy(RunContext ctx)
        {
            using var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Internet Settings");
            var on = k?.GetValue("ProxyEnable") is int i && i != 0;
            var srv = k?.GetValue("ProxyServer")?.ToString();
            var pac = k?.GetValue("AutoConfigURL")?.ToString();
            var win = (await Sh.Run(Sh.System32("netsh.exe"), "winhttp show proxy", null, ctx.Ct).ConfigureAwait(false)).Out;
            var winProxy = Regex.IsMatch(win, @":\s*\S+:\d+");
            if (on || !string.IsNullOrEmpty(pac) || winProxy)
            {
                return Warn("Proxy configuré : " + (on ? srv : !string.IsNullOrEmpty(pac) ? pac : "WinHTTP") + ". À vérifier si le poste n'est pas sur un réseau d'entreprise.")
                    .Because("un proxy résiduel peut bloquer la sortie", 2).With(RunFix.Act("proxy"), RunFix.Act("proxy-reset"));
            }
            return Ok("Aucun proxy configuré.");
        }

        private static async Task<CheckResult> NetHttps(RunContext ctx)
        {
            var (ok, code, date, err) = await Head("https://www.microsoft.com/", ctx.Ct).ConfigureAwait(false);
            if (date.HasValue)
            {
                ctx.Bag["skew"] = (DateTime.UtcNow - date.Value).TotalSeconds;
            }
            if (ok)
            {
                return Ok("HTTPS fonctionne : www.microsoft.com répond (" + code + ").");
            }

            // Un second site, hébergé ailleurs, sépare la panne d'un serveur d'un blocage de toute la sortie HTTPS.
            var (ok2, code2, date2, _) = await Head("https://www.cloudflare.com/", ctx.Ct).ConfigureAwait(false);
            if (date2.HasValue)
            {
                ctx.Bag["skew"] = (DateTime.UtcNow - date2.Value).TotalSeconds;
            }
            if (ok2)
            {
                return Warn("www.microsoft.com échoue (" + err + ") mais www.cloudflare.com répond (" + code2 + ") : la sortie HTTPS fonctionne, un filtrage vise certains sites.")
                    .Because("un filtrage bloque certains sites, pas toute la sortie", 3).With(RunFix.Act("proxy"), RunFix.Act("hosts"));
            }

            var r = Bad("HTTPS échoue : " + err).With(RunFix.Act("proxy"), RunFix.Act("portcheck"));
            if (err.IndexOf("certificat", StringComparison.OrdinalIgnoreCase) >= 0 || err.IndexOf("trust", StringComparison.OrdinalIgnoreCase) >= 0 || err.IndexOf("SSL", StringComparison.OrdinalIgnoreCase) >= 0 || err.IndexOf("TLS", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return r.Because("La connexion s'établit mais TLS échoue : vérifier l'heure du poste, l'antivirus et l'inspection HTTPS.").With(RunFix.Act("time-status")).Halt();
            }
            return r.Because("Le DNS répond mais HTTPS non, sur deux hébergeurs différents : le trafic est bloqué, par un pare-feu, un proxy ou le fournisseur.").Halt();
        }

        private static async Task<(bool ok, int code, DateTime? date, string err)> Head(string url, CancellationToken ct)
        {
            return await Task.Run(() =>
            {
                try
                {
                    // TLS 1.3 demandé en dur lèverait une exception sur .NET 4.7.2, et le contrôle conclurait à tort à un HTTPS bloqué.
                    ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
                    var q = (HttpWebRequest)WebRequest.Create(url);
                    q.Method = "HEAD";
                    q.Timeout = 8000;
                    q.AllowAutoRedirect = true;
                    q.UserAgent = "Vigie";
                    using var a = (HttpWebResponse)q.GetResponse();
                    return (true, (int)a.StatusCode, HttpDate(a), "");
                }
                catch (WebException ex) when (ex.Response is HttpWebResponse a)
                {
                    return (true, (int)a.StatusCode, HttpDate(a), "");
                }
                catch (Exception ex)
                {
                    return (false, 0, (DateTime?)null, ex.InnerException?.Message ?? ex.Message);
                }
            }, ct).ConfigureAwait(false);
        }

        /// <summary>Date du serveur en UTC : l'en-tête est en GMT, le comparer à l'heure locale ferait compter le fuseau.</summary>
        private static DateTime? HttpDate(HttpWebResponse a)
            => DateTime.TryParse(a.Headers["Date"], System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal, out var d) ? d : (DateTime?)null;

        private static async Task<CheckResult> NetClock(RunContext ctx)
        {
            // L'en-tête Date du contrôle HTTPS évite de dépendre de w32tm, réservé aux administrateurs. L'écart est mesuré
            // à la réception de la réponse, pas au moment de ce contrôle, sinon le rythme d'affichage compterait.
            double skew;
            if (ctx.Bag.TryGetValue("skew", out var v))
            {
                skew = (double)v;
            }
            else
            {
                var (ok, _, date, _) = await Head("https://www.microsoft.com/", ctx.Ct).ConfigureAwait(false);
                if (!ok || date == null)
                {
                    return Na("Pas de référence de temps disponible sans sortie HTTPS.");
                }
                skew = (DateTime.UtcNow - date.Value).TotalSeconds;
            }
            // L'en-tête est à la seconde près : en dessous de 3 s, l'écart n'est pas mesurable.
            var msg = "Horloge " + (Math.Abs(skew) < 3 ? "à l'heure" : (skew > 0 ? "en avance" : "en retard") + " de " + Fmt.Span(TimeSpan.FromSeconds(Math.Abs(skew)))) + " par rapport aux serveurs web.";
            if (Math.Abs(skew) > 300)
            {
                return Bad(msg).Because("l'horloge du poste est décalée, ce qui casse TLS et Kerberos", 3).With(RunFix.Act("time-resync"), RunFix.Act("time-status"));
            }
            if (Math.Abs(skew) > 60)
            {
                return Warn(msg).With(RunFix.Act("time-resync"));
            }
            return Ok(msg);
        }

        // ---------- Espace disque ----------

        private static CheckResult Volumes()
        {
            var drives = DriveInfo.GetDrives().Where(d => d.DriveType == DriveType.Fixed && d.IsReady).ToList();
            if (drives.Count == 0)
            {
                return Na("Aucun volume fixe lisible.");
            }
            drives = drives.Where(d => d.TotalSize > 0).ToList();
            if (drives.Count == 0)
            {
                return Na("Aucun volume fixe de taille lisible.");
            }
            var worst = drives.OrderBy(d => (double)d.AvailableFreeSpace / d.TotalSize).First();
            var msg = string.Join(" · ", drives.Select(d => d.Name.TrimEnd('\\') + " " + Fmt.Size(d.AvailableFreeSpace) + " libres sur " + Fmt.Size(d.TotalSize)));
            var free = (double)worst.AvailableFreeSpace / worst.TotalSize;
            var n = worst.Name.TrimEnd('\\');
            if (free < .05)
            {
                return Bad(msg).Because(n + " est presque plein (" + Fmt.Pct(free) + " libres)", 3).With(RunFix.Go("clean", "Ouvrir Nettoyage"), RunFix.Act("storage"));
            }
            if (free < .15)
            {
                return Warn(msg).Because(n + " se remplit (" + Fmt.Pct(free) + " libres)", 1).With(RunFix.Go("clean", "Ouvrir Nettoyage"));
            }
            return Ok(msg);
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ShQueryRbInfo
        {
            public int cbSize;
            public long i64Size, i64NumItems;
        }
        [DllImport("shell32.dll", CharSet = CharSet.Unicode)] private static extern int SHQueryRecycleBin(string root, ref ShQueryRbInfo info);
        [DllImport("kernel32.dll")] private static extern bool GetSystemTimes(out long idle, out long kernel, out long user);

        private static CheckResult RecycleBin()
        {
            var i = new ShQueryRbInfo { cbSize = Marshal.SizeOf(typeof(ShQueryRbInfo)) };
            var hr = SHQueryRecycleBin(null, ref i);
            if (hr != 0)
            {
                return Na("Corbeille non lisible.");
            }
            var msg = i.i64NumItems + " élément(s), " + Fmt.Size(i.i64Size) + ".";
            if (i.i64Size > 10L << 30)
            {
                return Warn(msg).Because("la corbeille occupe " + Fmt.Size(i.i64Size), 2).With(RunFix.Go("clean", "Ouvrir Nettoyage"));
            }
            return Ok(msg);
        }

        private static CheckResult TempFolders()
        {
            var user = DirSize(Path.GetTempPath(), TimeSpan.FromSeconds(6), out var p1);
            var win = DirSize(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Temp"), TimeSpan.FromSeconds(4), out var p2);
            var total = user + win;
            var msg = "Temporaires : " + Fmt.Size(user) + " (utilisateur), " + Fmt.Size(win) + " (Windows)" + (p1 || p2 ? ", mesure partielle sans élévation." : ".");
            if (total > 10L << 30)
            {
                return Warn(msg).Because("les fichiers temporaires occupent " + Fmt.Size(total), 2).With(RunFix.Go("clean", "Ouvrir Nettoyage"));
            }
            return Ok(msg);
        }

        private static long HiddenSize(string path)
        {
            try
            {
                var dir = new DirectoryInfo(Path.GetDirectoryName(path));
                return dir.EnumerateFiles(Path.GetFileName(path)).FirstOrDefault()?.Length ?? 0;
            }
            catch
            {
                return 0;
            }
        }

        private static CheckResult HiberPage()
        {
            var hib = HiddenSize(Path.Combine(SysDrive, "hiberfil.sys"));
            var page = HiddenSize(Path.Combine(SysDrive, "pagefile.sys"));
            var msg = "hiberfil.sys : " + Fmt.Size(hib) + ", pagefile.sys : " + Fmt.Size(page) + ".";
            if (hib > 8L << 30)
            {
                return Warn(msg + " L'hibernation peut être désactivée si le démarrage rapide n'est pas utile.")
                    .Because("hiberfil.sys occupe " + Fmt.Size(hib), 1).With(RunFix.Act("hiber-off"));
            }
            return Ok(msg);
        }

        private static CheckResult WuCache()
        {
            var size = DirSize(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), @"SoftwareDistribution\Download"), TimeSpan.FromSeconds(5), out var partial);
            var msg = "Téléchargements de Windows Update : " + Fmt.Size(size) + (partial ? ", mesure partielle." : ".");
            if (size > 5L << 30)
            {
                return Warn(msg).Because("le cache Windows Update occupe " + Fmt.Size(size), 1).With(RunFix.Act("cleanmgr"));
            }
            return Ok(msg);
        }

        private static CheckResult DumpFiles()
        {
            var win = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            var full = HiddenSize(Path.Combine(win, "MEMORY.DMP"));
            long mini = 0;
            try
            {
                if (Directory.Exists(CrashLog.DumpDir))
                {
                    mini = new DirectoryInfo(CrashLog.DumpDir).GetFiles("*.dmp").Sum(f => f.Length);
                }
            }
            catch { }
            var msg = "MEMORY.DMP : " + Fmt.Size(full) + ", minidumps : " + Fmt.Size(mini) + ".";
            if (full > 2L << 30)
            {
                return Warn(msg).Because("un vidage mémoire complet occupe " + Fmt.Size(full), 2).With(RunFix.Act("cleanmgr"));
            }
            return Ok(msg);
        }

        private static CheckResult ProfileFolders()
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            var folders = new[] { "Downloads", "Desktop", "Documents", "Videos", "Pictures" };
            var sizes = folders.Select(f => new { Name = f, Size = DirSize(Path.Combine(home, f), TimeSpan.FromSeconds(2), out _) }).OrderByDescending(x => x.Size).ToList();
            var top = sizes.First();
            var msg = string.Join(", ", sizes.Take(3).Select(s => s.Name + " " + Fmt.Size(s.Size))) + ".";
            if (top.Size > 50L << 30)
            {
                return Warn(msg).Because("le dossier " + top.Name + " occupe " + Fmt.Size(top.Size), 2).With(RunFix.Go("disks", "Voir la carte de l'occupation"));
            }
            return Ok(msg);
        }

        private static async Task<CheckResult> ShadowCopies(RunContext ctx)
        {
            if (!Elevation.IsAdmin)
            {
                return Na("Taille des clichés et points de restauration non lisible. " + NeedAdmin);
            }
            var r = await Sh.Run(Sh.System32("vssadmin.exe"), "list shadowstorage", null, ctx.Ct).ConfigureAwait(false);
            var pct = Regex.Matches(r.Out, @"\((\d+)\s*%\)").Cast<Match>().Select(m => int.Parse(m.Groups[1].Value)).ToList();
            if (pct.Count == 0)
            {
                return Ok("Aucun stockage de clichés instantanés déclaré.");
            }
            var top = pct.Max();
            if (top >= 20)
            {
                return Warn("Les clichés instantanés peuvent occuper jusqu'à " + top + " % d'un volume.").Because("les points de restauration occupent une part importante du disque", 1).With(RunFix.Act("sysdm"));
            }
            return Ok("Clichés instantanés plafonnés à " + top + " % au plus.");
        }

        // ---------- Écrans bleus ----------

        private static CheckResult CrashDumps()
        {
            var dir = CrashLog.DumpDir;
            if (!Directory.Exists(dir))
            {
                return Ok("Aucun dossier Minidump : pas d'écran bleu enregistré.");
            }
            var files = new DirectoryInfo(dir).GetFiles("*.dmp");
            var recent = files.Where(f => f.LastWriteTime > DateTime.Now.AddDays(-30)).OrderByDescending(f => f.LastWriteTime).ToList();
            if (recent.Count == 0)
            {
                return Ok(files.Length + " minidump(s) anciens, aucun depuis 30 jours.");
            }
            var msg = recent.Count + " minidump(s) en 30 jours, le dernier le " + recent[0].LastWriteTime.ToString("dd/MM/yyyy HH:mm") + ".";
            return (recent.Count >= 2 ? Bad(msg) : Warn(msg)).Because(recent.Count + " écran(s) bleu(s) en 30 jours", 1).With(RunFix.Crashes());
        }

        private static CheckResult CrashCodes()
        {
            var crashes = CrashLog.Read(60);
            var known = crashes.Where(c => c.Code != 0).ToList();
            if (crashes.Count == 0)
            {
                return Ok("Aucun événement 1001 en 60 jours.");
            }
            if (known.Count == 0)
            {
                return Warn(crashes.Count + " plantage(s) sans code lisible.");
            }

            var top = known.GroupBy(c => c.Code).OrderByDescending(g => g.Count()).First();
            var info = EventKnowledge.BugCheck(top.Key);
            var codes = string.Join(", ", known.GroupBy(c => c.Code).OrderByDescending(g => g.Count()).Select(g => g.Count() + " × 0x" + g.Key.ToString("X")));
            var notes = CrashLog.Analyze(known);
            var same = notes.FirstOrDefault(n => n.Contains("même fin d'adresse"));
            var msg = "Codes : " + codes + ". Le plus fréquent : " + (info?.Name ?? "inconnu") + "." + (same != null ? " " + same : "");
            var hint = info != null ? "écrans bleus répétés " + info.Name + ", piste : " + Lower(info.Lead) : "écrans bleus répétés de code 0x" + top.Key.ToString("X");
            return Bad(msg).Because(hint, 5).With(RunFix.Crashes(), RunFix.Act("memdiag", "Écarte ou confirme la mémoire"), RunFix.Act("verifier"));
        }

        private static CheckResult Kernel41()
        {
            var l = EventRead.Query("System", EventRead.XPath(DateTime.Now.AddDays(-30), null, new[] { "Microsoft-Windows-Kernel-Power" }, new[] { 41 }), 200, false, true);
            if (l.Count == 0)
            {
                return Ok("Aucun arrêt inattendu en 30 jours.");
            }
            var withBug = l.Count(e => e.D("BugcheckCode") != "0" && e.D("BugcheckCode").Length > 0);
            var silent = l.Count - withBug;
            var fast = l.Where(e => e.D("BootAppStatus").Length > 0 && e.D("BootAppStatus") != "0").ToList();
            var msg = l.Count + " arrêt(s) inattendu(s) en 30 jours : " + withBug + " avec écran bleu, " + silent + " sans code, le dernier le " + l[0].Time.ToString("dd/MM/yyyy HH:mm") + ".";
            if (fast.Count >= 3)
            {
                var status = long.TryParse(fast[0].D("BootAppStatus"), out var v) ? " (0x" + v.ToString("X8") + ")" : "";
                msg += " " + fast.Count + " accompagnent un échec de la reprise du démarrage rapide" + status + " : ce ne sont pas des plantages en cours d'usage.";
                return Warn(msg).Because("le démarrage rapide échoue au rallumage, ce qui crée de faux arrêts inattendus", 2)
                    .With(RunFix.Go("events", "Ouvrir le Journal d'événement"), RunFix.Act("hiber-off", "Désactive aussi le démarrage rapide : à essayer pour confirmer la piste"));
            }
            if (silent >= 3)
            {
                return Bad(msg).Because("coupures sans écran bleu : alimentation, chaleur ou arrêt forcé", 3).With(RunFix.Go("events", "Ouvrir le Journal d'événement"));
            }
            return Warn(msg).With(RunFix.Go("events", "Ouvrir le Journal d'événement"));
        }

        private static CheckResult Whea()
        {
            var x = EventRead.XPath(DateTime.Now.AddDays(-30), null, new[] { "Microsoft-Windows-WHEA-Logger" });
            var l = EventRead.Query("System", x, 500);
            if (l.Count == 0)
            {
                return Ok("Aucune erreur matérielle signalée en 30 jours.");
            }
            var fatal = l.Count(e => e.Id == 1 || e.Id == 18 || e.Id == 20 || e.Id == 46);
            var msg = l.Count + " événement(s) WHEA en 30 jours, dont " + fatal + " fatal(s). Ids : " + string.Join(", ", l.GroupBy(e => e.Id).Select(g => g.Key + " (" + g.Count() + ")")) + ".";
            if (fatal > 0)
            {
                return Bad(msg).Because("le matériel signale des erreurs fatales", 6).With(RunFix.Go("events", "Ouvrir le Journal d'événement"), RunFix.Act("memdiag"));
            }
            if (l.Count >= 5)
            {
                return Warn(msg).Because("erreurs matérielles corrigées répétées", 2).With(RunFix.Go("events", "Ouvrir le Journal d'événement"));
            }
            return Ok(msg + " Trop peu pour être significatif.");
        }

        private static DateTime? WmiDate(object o)
        {
            try
            {
                return o == null ? (DateTime?)null : ManagementDateTimeConverter.ToDateTime(o.ToString());
            }
            catch
            {
                return null;
            }
        }

        private static CheckResult RecentDrivers()
        {
            var l = Wmi("SELECT DeviceName,DriverProviderName,DriverDate,DriverVersion FROM Win32_PnPSignedDriver WHERE DriverProviderName <> 'Microsoft' AND DriverProviderName IS NOT NULL")
                .Select(o => new { Name = o["DeviceName"]?.ToString() ?? "", By = o["DriverProviderName"]?.ToString() ?? "", Date = WmiDate(o["DriverDate"]) })
                .Where(d => d.Date.HasValue && d.Name.Length > 0).OrderByDescending(d => d.Date).ToList();
            if (l.Count == 0)
            {
                return Na("Inventaire des pilotes vide.");
            }
            var t = l.Take(3).Select(d => d.Name + " (" + d.By + ", " + d.Date.Value.ToString("dd/MM/yyyy") + ")");
            var msg = l.Count + " pilotes tiers. Les plus récents : " + string.Join(" · ", t) + ". La date est celle du pilote, pas de son installation.";
            return Ok(msg).With(RunFix.Act("verifier"), RunFix.Act("devices-bad"));
        }

        private static async Task<CheckResult> DriverUpdates(RunContext ctx)
        {
            // L'historique ne renseigne pas les catégories : on reconnaît les pilotes à leur titre (« Realtek - Net - 11.19 »).
            var rows = await Sh.PsRows(
                "$h=(New-Object -Com Microsoft.Update.Session).CreateUpdateSearcher();$n=$h.GetTotalHistoryCount();" +
                "$h.QueryHistory(0,[Math]::Min($n,400))|Where-Object{$_.ResultCode -eq 2 -and $_.Title -match 'Driver|Pilote|^[^-]+ - [A-Za-z]+ - [\\d.]+'}|Select-Object -First 30 @{n='D';e={$_.Date.ToString('yyyy-MM-dd HH:mm')}},Title",
                3, ctx.Ct).ConfigureAwait(false);
            if (rows.Count == 0)
            {
                return Ok("Aucune mise à jour de pilote dans l'historique récent de Windows Update.");
            }
            var list = rows.Select(r => new { Date = DateTime.TryParse(r.S("D"), out var d) ? d : DateTime.MinValue, Title = r.S("Title") }).Where(r => r.Date != DateTime.MinValue).ToList();
            var msg = "Dernier pilote reçu par Windows Update le " + list[0].Date.ToString("dd/MM/yyyy") + " : " + list[0].Title + ".";

            var first = CrashLog.Read(60).Where(c => c.Code != 0).Select(c => c.Time).DefaultIfEmpty(DateTime.MaxValue).Min();
            var near = list.Where(d => d.Date <= first && (first - d.Date).TotalDays <= 3).ToList();
            if (first != DateTime.MaxValue && near.Count > 0)
            {
                return Warn(msg + " Le premier plantage (" + first.ToString("dd/MM HH:mm") + ") suit de près : " + string.Join(", ", near.Take(3).Select(d => d.Title + " le " + d.Date.ToString("dd/MM HH:mm"))) + ". Coïncidence possible, à vérifier.")
                    .Because("un pilote installé juste avant le premier plantage", 4).With(RunFix.Act("devices-bad"), RunFix.Act("drivers-list"));
            }
            return Ok(msg);
        }

        private static CheckResult Thermal()
        {
            var l = Wmi("SELECT Name,HighPrecisionTemperature,PercentPassiveLimit FROM Win32_PerfFormattedData_Counters_ThermalZoneInformation");
            if (l.Count == 0)
            {
                return Na("Le firmware n'expose aucune sonde thermique. Utiliser l'outil du constructeur.");
            }
            var temps = l.Select(o => Convert.ToDouble(o["HighPrecisionTemperature"]) / 10 - 273.15).Where(t => t > 0 && t < 130).ToList();
            if (temps.Count == 0)
            {
                return Na("La sonde ACPI renvoie une valeur incohérente.");
            }
            var max = temps.Max();
            var passive = l.Min(o => Convert.ToDouble(o["PercentPassiveLimit"]));
            var msg = "Zone ACPI à " + Math.Round(max) + " °C. Cette sonde de carte mère sous-estime souvent le processeur." + (passive < 100 ? " Bridage passif à " + passive + " %." : "");
            if (max >= 90 || passive < 100)
            {
                return Bad(msg).Because("température critique mesurée", 5).With(RunFix.Act("energy"));
            }
            if (max >= 75)
            {
                return Warn(msg).Because("température élevée mesurée", 3);
            }
            return Ok(msg);
        }

        private static CheckResult RamCheck()
        {
            var sticks = Wmi("SELECT Capacity,ConfiguredClockSpeed,Speed,Manufacturer,PartNumber FROM Win32_PhysicalMemory");
            if (sticks.Count == 0)
            {
                return Na("Barrettes non décrites par le firmware.");
            }
            var total = sticks.Sum(s => Convert.ToInt64(s["Capacity"]));
            var parts = sticks.Select(s => (s["PartNumber"]?.ToString() ?? "").Trim()).Distinct().Count();
            var msg = sticks.Count + " barrette(s), " + Fmt.Size(total) + ".";
            var diag = 0;
            var fail = 0;
            try
            {
                var e = EventRead.Query("System", EventRead.XPath(DateTime.Now.AddDays(-365), null, new[] { "Microsoft-Windows-MemoryDiagnostics-Results" }), 5);
                diag = e.Count;
                fail = e.Count(x => x.Id == 1202);
            }
            catch { }
            msg += diag > 0 ? (fail > 0 ? " Le diagnostic mémoire a trouvé des erreurs." : " Dernier diagnostic mémoire sans erreur.") : " Aucun test mémoire récent enregistré.";
            if (fail > 0)
            {
                return Bad(msg).Because("le diagnostic mémoire de Windows a trouvé des erreurs", 7).With(RunFix.Act("ram-slots"), RunFix.Act("memdiag"));
            }
            if (parts > 1)
            {
                return Warn(msg + " Références différentes : barrettes dépareillées.").Because("barrettes mémoire dépareillées", 1).With(RunFix.Act("ram-slots"), RunFix.Act("memdiag"));
            }
            return Ok(msg).With(RunFix.Act("memdiag", "Test à planifier si les écrans bleus continuent"));
        }

        private static CheckResult DiskErrors()
        {
            var x = EventRead.XPath(DateTime.Now.AddDays(-30), new[] { 1, 2, 3 }, new[] { "disk", "Ntfs", "Microsoft-Windows-Ntfs", "stornvme", "storahci", "volmgr" });
            var l = EventRead.Query("System", x, 300);
            var serious = l.Where(e => new[] { 7, 11, 51, 52, 55, 129, 153 }.Contains(e.Id)).ToList();
            if (serious.Count == 0)
            {
                return Ok("Pas d'erreur de disque ni de contrôleur en 30 jours.");
            }
            var msg = serious.Count + " erreur(s) de stockage en 30 jours : " + string.Join(", ", serious.GroupBy(e => e.Provider + " " + e.Id).Select(g => g.Key + " (" + g.Count() + ")")) + ".";
            return (serious.Count >= 5 ? Bad(msg) : Warn(msg)).Because("erreurs du stockage dans les journaux", 3).With(RunFix.Go("disks", "Voir la santé des disques"), RunFix.Go("events", "Ouvrir le Journal d'événement"));
        }

        // ---------- Windows Update ----------

        private static CheckResult WuServices()
        {
            var want = new[] { "wuauserv", "bits", "cryptsvc", "TrustedInstaller" };
            var bad = new List<string>();
            var state = new List<string>();
            foreach (var n in want)
            {
                using (var s = new ServiceController(n))
                {
                    try
                    {
                        state.Add(n + " " + (s.Status == ServiceControllerStatus.Running ? "actif" : "arrêté"));
                        if (s.StartType == ServiceStartMode.Disabled)
                        {
                            bad.Add(n);
                        }
                    }
                    catch (InvalidOperationException)
                    {
                        bad.Add(n + " (absent)");
                    }
                }
            }
            var msg = string.Join(", ", state) + ".";
            if (bad.Count > 0)
            {
                return Bad("Service(s) désactivé(s) : " + string.Join(", ", bad) + ". " + msg).Because("un service indispensable à Windows Update est désactivé", 5).With(RunFix.Act("services"), RunFix.Act("wu-reset"));
            }
            return Ok(msg + " Ils démarrent à la demande, l'état arrêté est normal hors activité.");
        }

        private static CheckResult WuSpace()
        {
            var d = new DriveInfo(SysDrive);
            var msg = Fmt.Size(d.AvailableFreeSpace) + " libres sur " + d.Name.TrimEnd('\\') + ", " + Fmt.Pct((double)d.AvailableFreeSpace / d.TotalSize) + " du volume.";
            if (d.AvailableFreeSpace < 10L << 30)
            {
                return Bad(msg).Because("trop peu d'espace sur le disque système", 4).With(RunFix.Go("clean", "Ouvrir Nettoyage"));
            }
            if (d.AvailableFreeSpace < 25L << 30)
            {
                return Warn(msg).Because("espace limite sur le disque système", 1).With(RunFix.Go("clean", "Ouvrir Nettoyage"));
            }
            return Ok(msg);
        }

        private static CheckResult WuErrors()
        {
            var x = EventRead.XPath(DateTime.Now.AddDays(-30), null, new[] { "Microsoft-Windows-WindowsUpdateClient" }, new[] { 20 });
            var l = EventRead.Query("System", x, 200, true);
            if (l.Count == 0)
            {
                return Ok("Aucun échec d'installation en 30 jours.");
            }
            // 0x80073Cxx et 0x80073Dxx viennent du déploiement des applications Store, pas de Windows.
            string Code(EvLite e) => Regex.Match(e.Message, @"0x[0-9a-fA-F]{8}").Value;
            var store = l.Where(e => Code(e).StartsWith("0x80073", StringComparison.OrdinalIgnoreCase)).ToList();
            var sys = l.Except(store).ToList();
            if (sys.Count == 0)
            {
                return Warn(store.Count + " échec(s) en 30 jours, tous sur des applications du Store (" + Code(store[0]) + "), aucun sur Windows lui-même.")
                    .Because("seules des applications du Store échouent, souvent parce qu'elles étaient ouvertes").With(RunFix.Act("store-reset"));
            }
            var codes = sys.Select(Code).Where(c => c.Length > 0).GroupBy(c => c).OrderByDescending(g => g.Count()).ToList();
            var msg = sys.Count + " échec(s) d'installation en 30 jours" + (codes.Count > 0 ? ", code le plus fréquent " + codes[0].Key : "") + ", dernier le " + sys[0].Time.ToString("dd/MM/yyyy") + (store.Count > 0 ? ". " + store.Count + " autre(s) sur le Store." : ".");
            var f = (sys.Count >= 3 ? Bad(msg) : Warn(msg)).Because("des mises à jour échouent" + (codes.Count > 0 ? " avec le code " + codes[0].Key : ""), 3);
            return f.With(RunFix.Act("wu-reset"), RunFix.Act("wu-history"), RunFix.Go("events", "Ouvrir le Journal d'événement"));
        }

        private static CheckResult WuReboot()
        {
            if (PendingReboot())
            {
                return Warn("Un redémarrage est en attente : aucune nouvelle mise à jour ne s'installera avant.").Because("un redémarrage en attente bloque la suite", 4).With(RunFix.Act("reboot-now"));
            }
            return Ok("Pas de redémarrage en attente.");
        }

        private static async Task<CheckResult> WuLastPatch(RunContext ctx)
        {
            var rows = await Sh.PsRows("Get-HotFix -ErrorAction SilentlyContinue|Where-Object InstalledOn|Sort-Object InstalledOn -Descending|Select-Object -First 1 HotFixID,@{n='D';e={$_.InstalledOn.ToString('yyyy-MM-dd')}}", 2, ctx.Ct).ConfigureAwait(false);
            if (rows.Count == 0)
            {
                return Na("Historique des correctifs non lisible.");
            }
            var r = rows[0];
            if (!DateTime.TryParse(r.S("D"), out var d))
            {
                return Na("Date du dernier correctif non lisible.");
            }
            var days = (int)(DateTime.Now - d).TotalDays;
            var msg = "Dernier correctif " + r.S("HotFixID") + " le " + d.ToString("dd/MM/yyyy") + ", il y a " + days + " jours.";
            if (days > 90)
            {
                return Bad(msg).Because("aucun correctif depuis plus de 3 mois", 3).With(RunFix.Act("wu-history"), RunFix.Act("wu-scan"));
            }
            if (days > 45)
            {
                return Warn(msg).Because("pas de correctif depuis plus d'un mois et demi", 2).With(RunFix.Act("wu-scan"));
            }
            return Ok(msg);
        }

        private static CheckResult WuPolicy()
        {
            const string p = @"SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate";
            var server = Reg(p, "WUServer")?.ToString();
            var useServer = Reg(p + @"\AU", "UseWUServer") is int u && u == 1;
            var off = Reg(p + @"\AU", "NoAutoUpdate") is int n && n == 1;
            if (off)
            {
                return Warn("Les mises à jour automatiques sont désactivées par stratégie.").Because("une stratégie désactive Windows Update", 3).With(RunFix.Act("gpresult"));
            }
            if (useServer && !string.IsNullOrEmpty(server))
            {
                return Warn("Mises à jour pilotées par un serveur interne : " + server + ". Vérifier qu'il existe encore.").Because("le poste dépend du serveur de mises à jour " + server, 2).With(RunFix.Act("gpresult"));
            }
            return Ok("Aucune stratégie ne restreint Windows Update.");
        }

        private static async Task<CheckResult> WuReach(RunContext ctx)
        {
            var (ok, code, _, err) = await Head("https://update.microsoft.com/", ctx.Ct).ConfigureAwait(false);
            return ok ? Ok("update.microsoft.com répond (" + code + ").")
                : Bad("update.microsoft.com injoignable : " + err).Because("les serveurs Microsoft ne sont pas joignables", 4).With(RunFix.Go("network", "Ouvrir Réseau"), RunFix.Act("proxy"));
        }

        private static async Task<CheckResult> DismCheck(RunContext ctx)
        {
            if (!Elevation.IsAdmin)
            {
                return Na("DISM /CheckHealth ne s'exécute qu'en administrateur. " + NeedAdmin);
            }
            var r = await Sh.Cmd("DISM /Online /Cleanup-Image /CheckHealth", null, ctx.Ct).ConfigureAwait(false);
            if (!r.Ok)
            {
                return Bad("L'image Windows est signalée à réparer (code " + r.Code + ").").Because("le magasin de composants de Windows est abîmé", 5).With(RunFix.Act("dism-restore"), RunFix.Act("sfc"));
            }
            return Ok("DISM ne signale pas de corruption de l'image.");
        }

        // ---------- Impression ----------

        private static CheckResult Spooler()
        {
            using var s = new ServiceController("Spooler");
            ServiceStartMode mode;
            ServiceControllerStatus st;
            try
            {
                st = s.Status;
                mode = s.StartType;
            }
            catch (InvalidOperationException)
            {
                return Bad("Service spouleur absent de ce système.").Because("le service d'impression n'existe pas sur ce poste").Halt();
            }
            if (mode == ServiceStartMode.Disabled)
            {
                return Bad("Le spouleur est désactivé.").With(RunFix.Act("services")).Because("Le service d'impression est désactivé : rien ne peut s'imprimer tant qu'il n'est pas réactivé.").Halt();
            }
            if (st != ServiceControllerStatus.Running)
            {
                return Bad("Le spouleur est arrêté.").With(RunFix.Act("spool-restart")).Because("Le service d'impression est arrêté : le relancer devrait suffire à vérifier.", 8);
            }
            return Ok("Le spouleur fonctionne.");
        }

        private static string PrinterStateText(ManagementBaseObject p)
        {
            var offline = p["WorkOffline"] is bool b && b;
            if (offline)
            {
                return "hors ligne";
            }
            return Convert.ToInt32(p["PrinterStatus"] ?? 0) switch
            {
                1 or 2 => "état inconnu",
                3 => "prête",
                4 => "en impression",
                5 => "en préchauffage",
                6 => "arrêtée",
                7 => "hors ligne",
                _ => "état inconnu"
            };
        }

        private static CheckResult Printers()
        {
            var l = Wmi("SELECT Name,Default,WorkOffline,PrinterStatus,PortName FROM Win32_Printer");
            if (l.Count == 0)
            {
                return Bad("Aucune imprimante installée.").With(RunFix.Act("printers")).Because("aucune imprimante n'est installée", 6);
            }
            var virt = new[] { "PDF", "XPS", "OneNote", "Fax" };
            var real = l.Where(p => !virt.Any(v => (p["Name"]?.ToString() ?? "").IndexOf(v, StringComparison.OrdinalIgnoreCase) >= 0)).ToList();
            if (real.Count == 0)
            {
                return Warn(l.Count + " imprimante(s), toutes virtuelles (PDF, XPS…) : aucune imprimante physique installée.").Because("aucune imprimante physique n'est installée", 4).With(RunFix.Act("printers"));
            }
            return Ok(l.Count + " imprimante(s), dont " + real.Count + " physique(s) : " + string.Join(", ", real.Take(3).Select(p => p["Name"])) + ".");
        }

        private static CheckResult DefaultPrinter()
        {
            var p = Wmi("SELECT Name,WorkOffline,PrinterStatus,PortName FROM Win32_Printer WHERE Default=TRUE").FirstOrDefault();
            if (p == null)
            {
                return Warn("Aucune imprimante par défaut.").Because("aucune imprimante par défaut n'est définie", 3).With(RunFix.Act("printers"));
            }
            var state = PrinterStateText(p);
            var msg = "Par défaut : " + p["Name"] + ", " + state + ".";
            if (state == "hors ligne" || state == "arrêtée")
            {
                return Bad(msg).Because("l'imprimante par défaut est " + state, 6).With(RunFix.Act("spool-restart"), RunFix.Act("printers"));
            }
            return Ok(msg);
        }

        private static CheckResult PrintJobs()
        {
            var l = Wmi("SELECT Document,JobStatus,Status,StatusMask,PagesPrinted,TotalPages,TimeSubmitted FROM Win32_PrintJob");
            if (l.Count == 0)
            {
                return Ok("Aucun travail en file.");
            }
            // StatusMask : 2 erreur, 128 hors ligne, 1024 bloqué, 4096 intervention requise.
            var stuck = l.Where(j => (Convert.ToInt64(j["StatusMask"] ?? 0) & (2 | 128 | 1024 | 4096)) != 0).ToList();
            var msg = l.Count + " travail(aux) en file, " + stuck.Count + " en erreur.";
            if (stuck.Count > 0)
            {
                return Bad(msg).Because("un travail bloqué retient toute la file", 7).With(RunFix.Act("spool-purge"), RunFix.Act("spool-restart"));
            }
            return Warn(msg).Because("des travaux attendent dans la file", 2).With(RunFix.Act("spool-restart"));
        }

        private static CheckResult SpoolFolder()
        {
            var dir = Path.Combine(Environment.SystemDirectory, @"spool\PRINTERS");
            var f = new DirectoryInfo(dir).GetFiles();
            if (f.Length == 0)
            {
                return Ok("Dossier de file vide.");
            }
            var old = f.Where(x => x.LastWriteTime < DateTime.Now.AddHours(-1)).ToList();
            var msg = f.Length + " fichier(s) de file, " + old.Count + " de plus d'une heure.";
            if (old.Count > 0)
            {
                return Warn(msg).Because("des fichiers anciens restent coincés dans la file", 3).With(RunFix.Act("spool-purge"));
            }
            return Ok(msg);
        }

        private static CheckResult PrintDrivers()
        {
            var l = Wmi("SELECT Name,DriverPath FROM Win32_PrinterDriver");
            if (l.Count == 0)
            {
                return Warn("Aucun pilote d'impression installé.").Because("aucun pilote d'impression n'est présent", 3).With(RunFix.Act("printui"));
            }
            var names = l.Select(d => (d["Name"]?.ToString() ?? "").Split(',')[0]).Where(n => n.IndexOf("Microsoft", StringComparison.OrdinalIgnoreCase) < 0).Distinct().ToList();
            var msg = l.Count + " pilote(s)" + (names.Count > 0 ? ", tiers : " + string.Join(", ", names.Take(3)) : ", tous Microsoft") + ".";
            var pnp = Wmi("SELECT Name FROM Win32_PnPEntity WHERE PNPClass='PrintQueue' AND ConfigManagerErrorCode <> 0");
            if (pnp.Count > 0)
            {
                return Warn(msg + " " + pnp.Count + " file(s) en erreur.").Because("une file d'impression est en erreur dans le Gestionnaire de périphériques", 2).With(RunFix.Act("printui"), RunFix.Act("devices-bad"));
            }
            return Ok(msg).With(RunFix.Act("printui"));
        }

        private static async Task<CheckResult> PrinterReach(RunContext ctx)
        {
            var p = Wmi("SELECT Name,PortName FROM Win32_Printer WHERE Default=TRUE").FirstOrDefault();
            if (p == null)
            {
                return Na("Pas d'imprimante par défaut à joindre.");
            }
            var port = p["PortName"]?.ToString() ?? "";
            var host = Wmi("SELECT Name,HostAddress FROM Win32_TCPIPPrinterPort").FirstOrDefault(x => string.Equals(x["Name"]?.ToString(), port, StringComparison.OrdinalIgnoreCase))?["HostAddress"]?.ToString();
            if (string.IsNullOrEmpty(host))
            {
                var share = Regex.Match(p["Name"]?.ToString() ?? "", @"^\\\\([^\\]+)\\");
                if (share.Success)
                {
                    host = share.Groups[1].Value;
                }
            }
            if (string.IsNullOrEmpty(host))
            {
                return Ok("Port local " + port + " : pas de test réseau à faire.");
            }
            if (await PingOk(host).ConfigureAwait(false))
            {
                return Ok("L'imprimante " + host + " répond sur le réseau.");
            }
            return Bad("L'imprimante " + host + " ne répond pas sur le réseau.").Because("l'imprimante n'est pas joignable, éteinte ou sur une autre adresse", 7).With(RunFix.Act("printers"));
        }

        private static CheckResult PrintErrors()
        {
            List<EvLite> l;
            try
            {
                l = EventRead.Query("Microsoft-Windows-PrintService/Admin", EventRead.XPath(DateTime.Now.AddDays(-7), new[] { 1, 2 }), 100);
            }
            catch (EventLogNotFoundException)
            {
                return Na("Journal PrintService absent.");
            }
            if (l.Count == 0)
            {
                return Ok("Aucune erreur du service d'impression en 7 jours.");
            }
            return Warn(l.Count + " erreur(s) du service d'impression en 7 jours, la dernière le " + l[0].Time.ToString("dd/MM HH:mm") + ".").Because("le service d'impression journalise des erreurs", 1).With(RunFix.Act("eventvwr"));
        }

        // ---------- Démarrage ----------

        private static CheckResult ThirdPartyServices()
        {
            var l = Wmi("SELECT Name,PathName,StartMode FROM Win32_Service WHERE StartMode='Auto'");
            var third = l.Where(s => (s["PathName"]?.ToString() ?? "").IndexOf(@"\Windows\", StringComparison.OrdinalIgnoreCase) < 0).ToList();
            var msg = l.Count + " services automatiques, dont " + third.Count + " hors dossier Windows.";
            if (third.Count >= 30)
            {
                return Warn(msg).Because("beaucoup de services tiers démarrent avec Windows", 1).With(RunFix.Go("system", "Voir les services"));
            }
            return Ok(msg);
        }

        private static async Task<CheckResult> BootTasks(RunContext ctx)
        {
            var rows = await Sh.PsRows(
                "@(Get-ScheduledTask -ErrorAction SilentlyContinue|Where-Object{$_.State -ne 'Disabled' -and $_.TaskPath -notlike '\\Microsoft\\*' -and ($_.Triggers|Where-Object{$_.CimClass.CimClassName -match 'Boot|Logon'})}|Select-Object TaskName)",
                2, ctx.Ct).ConfigureAwait(false);
            var msg = rows.Count + " tâche(s) tierce(s) lancée(s) au démarrage ou à l'ouverture de session" + (rows.Count > 0 ? " : " + string.Join(", ", rows.Take(4).Select(r => r.S("TaskName"))) + (rows.Count > 4 ? "…" : "") : "") + ".";
            if (rows.Count >= 10)
            {
                return Warn(msg).Because("nombreuses tâches lancées au démarrage", 1).With(RunFix.Act("tasks-sched"));
            }
            return Ok(msg).With(RunFix.Act("tasks-sched"));
        }

        private static CheckResult FastStartup()
        {
            var on = Reg(@"SYSTEM\CurrentControlSet\Control\Session Manager\Power", "HiberbootEnabled") is int v && v == 1;
            return Ok(on ? "Démarrage rapide actif : l'arrêt enregistre le noyau pour repartir plus vite." : "Démarrage rapide inactif : chaque démarrage recharge tout.");
        }

        private static CheckResult SystemDiskKind()
        {
            var letter = SysDrive.Substring(0, 1);
            var part = Wmi("SELECT DiskNumber FROM MSFT_Partition WHERE DriveLetter='" + letter + "'", @"root\Microsoft\Windows\Storage").FirstOrDefault();
            if (part == null)
            {
                return Na("Partition système non identifiée.");
            }
            var num = part["DiskNumber"];
            var disk = Wmi("SELECT FriendlyName,MediaType,DeviceId FROM MSFT_PhysicalDisk WHERE DeviceId='" + num + "'", @"root\Microsoft\Windows\Storage").FirstOrDefault();
            if (disk == null)
            {
                return Na("Disque système non identifié.");
            }
            var type = Convert.ToInt32(disk["MediaType"] ?? 0);
            var msg = disk["FriendlyName"] + (type == 4 ? " (SSD)" : type == 3 ? " (disque dur)" : " (type non indiqué)") + ".";
            if (type == 3)
            {
                return Warn(msg + " Windows sur disque dur mécanique : c'est la première cause de démarrage lent.").Because("Windows est installé sur un disque dur mécanique", 4);
            }
            return Ok(msg);
        }

        // ---------- Alimentation ----------

        private static CheckResult Battery()
        {
            var l = Wmi("SELECT EstimatedChargeRemaining,BatteryStatus FROM Win32_Battery");
            if (l.Count == 0)
            {
                return Ok("Pas de batterie : poste fixe ou batterie non détectée.");
            }
            var b = l[0];
            var charge = Convert.ToInt32(b["EstimatedChargeRemaining"] ?? 0);
            var sector = Convert.ToInt32(b["BatteryStatus"] ?? 0) != 1;
            var msg = "Charge à " + charge + " %, " + (sector ? "sur secteur." : "sur batterie.");
            if (!sector && charge < 15)
            {
                return Warn(msg).Because("batterie presque vide", 3);
            }
            return Ok(msg);
        }

        private static CheckResult BatteryWear()
        {
            if (Wmi("SELECT Name FROM Win32_Battery").Count == 0)
            {
                return Ok("Sans objet : pas de batterie.");
            }
            var d = Wmi("SELECT DesignedCapacity FROM BatteryStaticData", @"root\wmi").FirstOrDefault();
            var f = Wmi("SELECT FullChargedCapacity FROM BatteryFullChargedCapacity", @"root\wmi").FirstOrDefault();
            if (d == null || f == null)
            {
                return Na("Capacités non exposées par le firmware.");
            }
            var design = Convert.ToDouble(d["DesignedCapacity"]);
            var full = Convert.ToDouble(f["FullChargedCapacity"]);
            if (design <= 0)
            {
                return Na("Capacité d'origine inconnue.");
            }
            var health = full / design;
            var msg = "Capacité à " + Fmt.Pct(health) + " de l'origine (" + full + " sur " + design + " mWh).";
            if (health < .5)
            {
                return Bad(msg).Because("batterie très usée, elle peut couper sans prévenir", 5).With(RunFix.Act("battery"));
            }
            if (health < .75)
            {
                return Warn(msg).Because("batterie usée", 2).With(RunFix.Act("battery"));
            }
            return Ok(msg);
        }
    }
}

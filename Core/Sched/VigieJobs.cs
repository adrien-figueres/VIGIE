using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace Vigie.Core.Sched
{
    public sealed class VigieJob
    {
        public string Id, Title, Desc, Module, Glyph;
        /// <summary>Plus complet élevé : le résultat sans élévation reste utile, mais partiel.</summary>
        public string AdminNote;
    }

    /// <summary>Un passage d'une tâche Vigie, gardé dans Vigie.data\taches\historique.json.</summary>
    public sealed class JobRun
    {
        public DateTime When { get; set; }
        public string Job { get; set; }
        public int Level { get; set; }          // 0 réussi, 1 à examiner, 2 échec
        public string Summary { get; set; }
        public string Log { get; set; }         // nom du fichier de trace, relatif au dossier des tâches
        public string Output { get; set; }      // fichier produit (rapport), relatif au dossier des tâches

        // JavaScriptSerializer relit les dates en UTC.
        [ScriptIgnore] public string WhenText => (When.Kind == DateTimeKind.Utc ? When.ToLocalTime() : When).ToString("dd/MM/yyyy HH:mm");
        [ScriptIgnore] public string Title => VigieJobs.Title(Job);
        [ScriptIgnore] public string LevelText => Level == 0 ? "Réussi" : Level == 1 ? "À examiner" : "Échec";
    }

    /// <summary>
    /// Travaux de Vigie lancés par le Planificateur : <c>Vigie.exe --tache=&lt;id&gt;</c>, sans fenêtre, comme <see cref="Virt.LogonRestore"/>.
    /// L'identifiant vient d'une liste blanche ; aucun autre argument n'est lu, rien de la ligne de commande n'entre dans un script.
    /// Le Journal meurt avec ce processus : chaque passage laisse une trace et une ligne d'historique, relues par la page.
    /// </summary>
    public static class VigieJobs
    {
        public const string Arg = "--tache=";
        public const string NotifyArg = "--notifier";
        private const int KeepRuns = 300, KeepLogs = 120;

        public static readonly IReadOnlyList<VigieJob> All = new[]
        {
            new VigieJob { Id = "nettoyage", Module = "clean", Glyph = "", Title = "Nettoyage sans risque",
                Desc = "Caches et fichiers temporaires cochés par défaut et classés sans risque. Une cible dont le programme est ouvert est sautée, la Corbeille n'est jamais vidée.",
                AdminNote = "Sans élévation, les caches du système (Windows Update, journaux) sont laissés." },
            new VigieJob { Id = "antivirus", Module = "security", Glyph = "", Title = "Analyse antivirus rapide",
                Desc = "Met à jour les signatures de Microsoft Defender puis lance une analyse rapide. Defender applique ses propres règles aux menaces trouvées." },
            new VigieJob { Id = "audit", Module = "security", Glyph = "", Title = "Audit de sécurité",
                Desc = "Les contrôles de durcissement de Vigie, en lecture seule. Le score et les priorités vont dans l'historique.",
                AdminNote = "Sans élévation, certains contrôles restent « non vérifiables »." },
            new VigieJob { Id = "sante", Module = "home", Glyph = "", Title = "Bilan de santé",
                Desc = "Le score du Pont : disques, redémarrage en attente, erreurs récentes, écrans bleus, pilotes, Defender et mises à jour." },
        };

        public static VigieJob Find(string id) => All.FirstOrDefault(j => j.Id == id);
        public static string Title(string id) => Find(id)?.Title ?? id;

        public static string ExePath => Assembly.GetEntryAssembly().Location;
        public static string Dir => Path.Combine(Settings.DataDir, "taches");
        private static string HistoryPath => Path.Combine(Dir, "historique.json");

        public static ActSpec Action(string id, bool notify) => new ActSpec
        {
            Program = ExePath,
            Args = Arg + id + (notify ? " " + NotifyArg : ""),
            WorkDir = Settings.ExeDir
        };

        /// <summary>Identifiant du travail si l'action lance Vigie.exe avec --tache=, sinon null.</summary>
        public static string JobOf(ActSpec a)
        {
            if (!Path.GetFileName(a.Program.Trim().Trim('"')).Equals("Vigie.exe", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }
            var arg = a.Args.Split(' ').FirstOrDefault(x => x.StartsWith(Arg, StringComparison.Ordinal));
            var id = arg?.Substring(Arg.Length);
            return Find(id) != null ? id : null;
        }

        /// <summary>La tâche vise un autre Vigie.exe que celui-ci : copie portable déplacée ou ancienne version.</summary>
        public static bool Elsewhere(ActSpec a)
        {
            try
            {
                return !string.Equals(Path.GetFullPath(Environment.ExpandEnvironmentVariables(a.Program.Trim().Trim('"'))), ExePath, StringComparison.OrdinalIgnoreCase);
            }
            catch (Exception ex) when (ex is ArgumentException || ex is NotSupportedException || ex is PathTooLongException)
            {
                return true;
            }
        }

        public static string Requested(string[] args)
        {
            var a = args.FirstOrDefault(x => x.StartsWith(Arg, StringComparison.Ordinal));
            return a?.Substring(Arg.Length);
        }

        // ---------- Historique ----------

        public static List<JobRun> History()
        {
            try
            {
                return File.Exists(HistoryPath) ? Json.Read<List<JobRun>>(File.ReadAllText(HistoryPath, Encoding.UTF8)) ?? new List<JobRun>() : new List<JobRun>();
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is ArgumentException || ex is InvalidOperationException)
            {
                return new List<JobRun>();
            }
        }

        public static string FullPath(string relative)
        {
            // L'historique est un fichier modifiable : seul un nom simple de journaux\ est suivi.
            var parts = (relative ?? "").Split('\\');
            if (parts.Length != 2 || parts[0] != "journaux")
            {
                return null;
            }
            if (parts[1].Length == 0 || parts[1].StartsWith(".", StringComparison.Ordinal) || parts[1].IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            {
                return null;
            }
            if (!parts[1].EndsWith(".txt", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }
            var full = Path.Combine(Dir, parts[0], parts[1]);
            return File.Exists(full) ? full : null;
        }

        private static void Record(JobRun run)
        {
            if (!Settings.Writable)
            {
                return;
            }
            // Deux tâches peuvent finir ensemble : on retente tant que l'autre écrit.
            for (var i = 0; i < 20; i++)
            {
                try
                {
                    Directory.CreateDirectory(Dir);
                    using var f = new FileStream(HistoryPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                    List<JobRun> list;
                    using (var r = new StreamReader(f, Encoding.UTF8, true, 4096, true))
                    {
                        var text = r.ReadToEnd();
                        try
                        {
                            list = text.Length > 0 ? Json.Read<List<JobRun>>(text) ?? new List<JobRun>() : new List<JobRun>();
                        }
                        catch (Exception ex) when (ex is ArgumentException || ex is InvalidOperationException)
                        {
                            list = new List<JobRun>();
                        }
                    }
                    list.Insert(0, run);
                    if (list.Count > KeepRuns)
                    {
                        list.RemoveRange(KeepRuns, list.Count - KeepRuns);
                    }
                    var bytes = new UTF8Encoding(false).GetBytes(Json.Write(list));
                    f.SetLength(0);
                    f.Write(bytes, 0, bytes.Length);
                    return;
                }
                catch (IOException)
                {
                    Thread.Sleep(250);
                }
                catch (UnauthorizedAccessException)
                {
                    return;
                }
            }
        }

        public static void ClearHistory()
        {
            try
            {
                if (File.Exists(HistoryPath))
                {
                    File.Delete(HistoryPath);
                }
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { }
        }

        // ---------- Exécution ----------

        /// <summary>Passage sans fenêtre, lancé par une tâche planifiée.</summary>
        public static async Task RunHeadless(string id, bool notify)
        {
            var job = Find(id);
            var run = new JobRun { When = DateTime.Now, Job = id ?? "?" };
            var log = new StringBuilder();
            void Log(string line)
            {
                lock (log)
                {
                    log.AppendLine(DateTime.Now.ToString("HH:mm:ss") + "  " + line);
                }
            }
            try
            {
                if (job == null)
                {
                    run.Level = 2;
                    run.Summary = "Travail inconnu : " + id;
                }
                else
                {
                    Log("Vigie " + VersionVigie.Texte + ", " + job.Title + (Elevation.IsAdmin ? ", élevé" : ", sans élévation") + ", compte " + Environment.UserName);
                    using var cts = new CancellationTokenSource(TimeSpan.FromHours(4));
                    await Execute(job, run, Log, cts.Token);
                }
            }
            catch (Exception ex)
            {
                run.Level = 2;
                run.Summary = "Échec : " + ex.Message;
                Log(ex.ToString());
            }
            Log("Fin : " + run.Summary);
            run.Log = SaveLog(run, log.ToString());
            Record(run);
            if (notify)
            {
                await Notify(run);
            }
        }

        private static async Task Execute(VigieJob job, JobRun run, Action<string> log, CancellationToken ct)
        {
            switch (job.Id)
            {
                case "nettoyage":
                {
                    var ctx = CleanContext.Create(false);
                    var total = new CleanStats();
                    var skipped = new List<string>();
                    foreach (var t in CleanCatalog.All.Where(t => t.Default && t.Risk == Risk.Safe && t.Warning == null))
                    {
                        if (t.Admin && !Elevation.IsAdmin)
                        {
                            log("Sauté (élévation requise) : " + t.Title);
                            continue;
                        }
                        if (t.Running)
                        {
                            log("Sauté (programme ouvert) : " + t.Title);
                            skipped.Add(t.Title);
                            continue;
                        }
                        log("Nettoyage : " + t.Title);
                        var s = await Task.Run(() => CleanEngine.Clean(t, ctx, log, ct));
                        total.Add(s);
                    }
                    run.Level = skipped.Count > 0 ? 1 : 0;
                    run.Summary = Fmt.Size(total.Bytes) + " libérés (" + total.Files + " fichier(s))" + (skipped.Count > 0 ? ", " + skipped.Count + " cible(s) sautée(s) : programme ouvert" : "") + ".";
                    break;
                }
                case "antivirus":
                {
                    var engine = new DefenderEngine();
                    var state = await engine.State();
                    if (!state.Ready)
                    {
                        run.Level = 2;
                        run.Summary = "Defender indisponible : " + state.Text;
                        return;
                    }
                    var target = new ScanTarget { Kind = ScanKind.Quick };
                    var r = new ScanOutcome { Engine = engine, Target = target };
                    await engine.Run(target, new ScanOptions { UpdateFirst = true }, r, log, _ => { }, ct);
                    r.End = DateTime.Now;
                    foreach (var f in r.Findings)
                    {
                        log("Signalé : " + f.Name + " · " + f.Path + " · " + f.Line);
                    }
                    run.Level = r.Failed || r.Canceled ? 2 : r.Findings.Count > 0 ? 1 : 0;
                    run.Summary = r.Title + (r.Findings.Count > 0 ? " : " + string.Join(", ", r.Findings.Select(f => f.Name).Distinct().Take(3)) : "") + (r.Extra.Length > 0 ? " " + r.Extra : "") + (r.Error.Length > 0 ? " " + r.Error : "");
                    break;
                }
                case "audit":
                {
                    var rep = await SecurityAudit.Run(ct);
                    foreach (var i in rep.Priorities(10))
                    {
                        log(SecurityAudit.Label(i.Status) + " : " + i.Title + " · " + i.Finding);
                    }
                    run.Level = rep.Score < 0 ? 2 : rep.Bad > 0 ? 1 : 0;
                    run.Summary = rep.Score < 0 ? "Audit impossible : aucun contrôle noté." : "Score " + rep.Score + "/100 : " + rep.Bad + " en défaut, " + rep.Warn + " à revoir, " + rep.NeedAdmin + " non vérifiables sans élévation.";
                    break;
                }
                case "sante":
                {
                    await Health.Refresh();
                    foreach (var s in Health.Signals)
                    {
                        log(s.Level + " : " + s.Title + (string.IsNullOrEmpty(s.Detail) ? "" : " · " + s.Detail));
                    }
                    var bad = Health.Signals.Count(s => s.Level == SignalLevel.Bad);
                    var warn = Health.Signals.Count(s => s.Level == SignalLevel.Warn);
                    run.Level = bad > 0 ? 1 : 0;
                    run.Summary = "Score " + Health.Score + "/100 : " + bad + " problème(s), " + warn + " point(s) d'attention" + (Health.Signals.FirstOrDefault(s => s.Level == SignalLevel.Bad) is Signal first ? ", dont « " + first.Title + " »." : ".");
                    break;
                }
            }
        }

        private static string SaveLog(JobRun run, string text)
        {
            if (!Settings.Writable)
            {
                return null;
            }
            try
            {
                var dir = Path.Combine(Dir, "journaux");
                Directory.CreateDirectory(dir);
                var name = run.When.ToString("yyyyMMdd-HHmmss") + "-" + run.Job + ".txt";
                File.WriteAllText(Path.Combine(dir, name), text, new UTF8Encoding(true));
                foreach (var old in new DirectoryInfo(dir).GetFiles("*.txt").OrderByDescending(f => f.Name).Skip(KeepLogs))
                {
                    old.Delete();
                }
                return "journaux\\" + name;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                return null;
            }
        }

        // Une bulle de la zone de notification, sans fenêtre : sous SYSTEM ou sans session, elle ne s'affiche simplement pas.
        private static async Task Notify(JobRun run)
        {
            try
            {
                using var icon = new System.Windows.Forms.NotifyIcon
                {
                    Icon = System.Drawing.Icon.ExtractAssociatedIcon(ExePath),
                    Text = "Vigie",
                    Visible = true
                };
                var text = run.Summary ?? "";
                icon.ShowBalloonTip(10000, "Vigie : " + run.Title + " · " + run.LevelText, text.Length > 250 ? text.Substring(0, 250) + "…" : text,
                    run.Level == 0 ? System.Windows.Forms.ToolTipIcon.Info : run.Level == 1 ? System.Windows.Forms.ToolTipIcon.Warning : System.Windows.Forms.ToolTipIcon.Error);
                await Task.Delay(11000);
                icon.Visible = false;
            }
            catch (Exception ex) when (ex is InvalidOperationException || ex is System.ComponentModel.Win32Exception || ex is ArgumentException) { }
        }

        /// <summary>Ouvre un fichier de l'historique (trace ou fiche) : seulement s'il est bien dans le dossier des tâches.</summary>
        public static void Open(string relative)
        {
            var full = FullPath(relative);
            if (full == null)
            {
                Toast.Show("Fichier introuvable : il a peut-être été supprimé.", ToastKind.Warn);
                return;
            }
            Process.Start(new ProcessStartInfo(Sh.Explorer, SchedText.Quote(full)) { UseShellExecute = false });
        }
    }
}

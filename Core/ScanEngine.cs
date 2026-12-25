using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;

namespace Vigie.Core
{
    public enum ScanKind { Quick, Full, File, Folder, Drive }

    public sealed class ScanTarget
    {
        public ScanKind Kind;
        public string Path;
        public string Label => Kind switch
        {
            ScanKind.Quick => "Analyse rapide",
            ScanKind.Full => "Analyse complète",
            ScanKind.File => "Fichier " + Path,
            ScanKind.Folder => "Dossier " + Path,
            _ => "Disque " + Path
        };
        public bool HasPath => Kind != ScanKind.Quick && Kind != ScanKind.Full;
    }

    public sealed class ScanOptions
    {
        public bool UpdateFirst = true, DetectOnly;
    }

    public enum TraceKind { File, Folder, RegistryTree, Note }

    /// <summary>Ce qu'un moteur déclare laisser derrière lui, avant même de tourner.</summary>
    public sealed class TraceDecl
    {
        public string Label { get; set; }
        public string Path { get; set; }
        public string Why { get; set; }
        public TraceKind Kind { get; set; }
        public bool Evidence { get; set; }      // Preuve : décochée par défaut, et mise en garde renforcée
        public bool Always { get; set; }        // Listé après l'analyse même si cette analyse ne l'a pas changé (outil, base)
        public string DeleteTarget;             // Sous-dossier réellement vidé, si différent de Path
        public string Shown => Kind == TraceKind.Note ? Why : Path;
    }

    /// <summary>Trace réellement constatée après une analyse. Le choix reste à l'utilisateur, rien n'est supprimé d'office.</summary>
    public sealed class TraceItem : INotifyPropertyChanged
    {
        private bool _delete;
        private string _result = "";

        public string Label { get; set; }
        public string Path { get; set; }
        public string Why { get; set; }
        public string State { get; set; }       // Créé, Modifié, Présent, Illisible, Note
        public long Size { get; set; } = -1;
        public TraceKind Kind { get; set; }
        public bool Evidence { get; set; }
        public bool CanDelete { get; set; } = true;
        public string DeleteTarget;

        public bool HasPath => !string.IsNullOrEmpty(Path);
        public string SizeText => Size >= 0 ? Fmt.Size(Size) : "";
        public string Meta => string.Join(" · ", new[] { State, SizeText }.Where(x => !string.IsNullOrEmpty(x)));
        public bool Delete
        {
            get => _delete;
            set
            {
                _delete = value;
                Raise(nameof(Delete));
            }
        }
        public string Result
        {
            get => _result;
            set
            {
                _result = value;
                Raise(nameof(Result));
                Raise(nameof(HasResult));
            }
        }
        public bool HasResult => _result.Length > 0;

        public event PropertyChangedEventHandler PropertyChanged;
        private void Raise(string n) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(n));
    }

    public sealed class ScanFinding
    {
        public string Name { get; set; }
        public string Path { get; set; }
        public string Status { get; set; }
        public string Detail { get; set; }
        public DateTime? When { get; set; }
        public bool OnDisk => !string.IsNullOrEmpty(Path) && (File.Exists(Path) || Directory.Exists(System.IO.Path.GetDirectoryName(Path) ?? ""));
        public bool IsFile => !string.IsNullOrEmpty(Path) && File.Exists(Path);
        public bool HasPath => !string.IsNullOrEmpty(Path);
        public string Line => string.IsNullOrEmpty(Detail) ? Status : Status + " · " + Detail;
    }

    public sealed class ScanOutcome
    {
        public ScanEngine Engine;
        public ScanTarget Target;
        public DateTime Start = DateTime.Now, End;
        public bool Canceled, StillAlive, Failed, HistoryMode;
        public long Files = -1;
        public string Error = "", ReportPath, Extra = "";
        public List<ScanFinding> Findings = new List<ScanFinding>();
        public List<TraceItem> Traces = new List<TraceItem>();
        public List<TraceDecl> ExtraTraces = new List<TraceDecl>();

        /// <summary>Vrai si un moteur antivirus a signalé quelque chose. Un fichier non signé n'est pas une menace.</summary>
        public bool Threats => Engine.IsAntivirus && Findings.Count > 0;

        public string Title
        {
            get
            {
                if (HistoryMode)
                {
                    return "Historique des détections";
                }
                if (Failed)
                {
                    return "Analyse impossible";
                }
                if (Canceled)
                {
                    return StillAlive ? "Annulation incomplète" : "Analyse annulée";
                }
                if (Engine.IsAntivirus)
                {
                    return Findings.Count == 0 ? "Rien trouvé par ce moteur" : Findings.Count + " menace(s) signalée(s)";
                }
                return Findings.Count == 0 ? "Rien à examiner" : Findings.Count + " élément(s) à examiner";
            }
        }

        public string Summary
        {
            get
            {
                if (HistoryMode)
                {
                    return Findings.Count == 0 ? "Aucune détection enregistrée par Defender et lisible avec ces droits." : Findings.Count + " ligne(s) enregistrée(s) par Defender, la plus récente en tête.";
                }
                if (Failed)
                {
                    return Error;
                }
                if (Canceled)
                {
                    return StillAlive
                        ? "Le processus n'a pas pu être arrêté : à vérifier dans le Gestionnaire des tâches. " + Error
                        : "Processus arrêté. Le résultat est partiel, ne pas s'y fier. " + Error;
                }
                var scope = Files >= 0 ? " " + Files.ToString("N0", CultureInfo.CurrentCulture) + " fichier(s) analysé(s)." : "";
                if (Engine.IsAntivirus && Findings.Count == 0)
                {
                    return "Ce moteur n'a rien signalé sur la cible analysée." + scope + " Cela ne prouve pas que la machine est saine : un moteur ne voit que ce qu'il connaît." + (Error.Length > 0 ? " " + Error : "");
                }
                if (Engine.IsAntivirus)
                {
                    return Engine.Name + " a signalé ces éléments." + scope + " Vigie n'a rien supprimé ni mis en quarantaine ; le moteur a agi selon ses propres règles, voir le statut de chaque élément." + (Error.Length > 0 ? " " + Error : "");
                }
                return (Findings.Count == 0 ? "Aucune entrée non signée." : "Non signé ne veut pas dire malveillant : ce sont des pistes à vérifier, pas des menaces.") + scope + (Error.Length > 0 ? " " + Error : "");
            }
        }
    }

    public sealed class EngineState
    {
        public bool Ready = true, Blocked, NeedsTool;
        public string Text = "", Action;
        public int Tone;                    // 0 neutre, 1 bon, 2 attention, 3 problème
    }

    /// <summary>Un moteur : ce qu'il fait, ce qu'il coûte, ce qu'il laisse. La carte de l'interface ne dit rien d'autre que ceci.</summary>
    public abstract class ScanEngine
    {
        public abstract string Id { get; }
        public abstract string Name { get; }
        public abstract string Vendor { get; }
        public abstract string Does { get; }
        public abstract string Duration { get; }
        public abstract string Downloads { get; }
        public virtual ToolSource Tool => null;
        public virtual bool IsAntivirus => true;
        public virtual bool NeedsEula => false;
        public virtual bool NeedsAdmin => false;
        public abstract ScanKind[] Supports { get; }
        public virtual string TargetNote => "";
        public abstract IEnumerable<TraceDecl> Declared { get; }
        public abstract Task<EngineState> State();
        public abstract Task Run(ScanTarget t, ScanOptions o, ScanOutcome r, Action<string> log, Action<long> tick, CancellationToken ct);

        protected static TraceDecl ToolTrace(ToolSource s, string what) => new TraceDecl { Label = what, Path = s.Dir, Kind = TraceKind.Folder, Always = true, Why = "Téléchargé par Vigie à votre demande, inutile une fois l'analyse terminée." };

        protected static TraceDecl OsNote => new TraceDecl
        {
            Label = "Traces d'exécution de Windows",
            Kind = TraceKind.Note,
            Why = "Comme pour tout programme lancé, Windows peut noter l'exécution (Prefetch, Amcache). Vigie ne touche pas à ces journaux du système."
        };
    }

    // ---------- Microsoft Defender ----------

    public sealed class DefenderStatus
    {
        public bool Read, Scannable;
        public string Mode = "", Text = "", Sig = "";
        public int SigAge = -1;
        public long QuickAge = -1, FullAge = -1;
        public string[] OtherAv = new string[0];
    }

    public sealed class DefenderEngine : ScanEngine
    {
        public override string Id => "defender";
        public override string Name => "Microsoft Defender";
        public override string Vendor => "Intégré à Windows";
        public override string Does => "L'antivirus du système, piloté par MpCmdRun. Il applique ses propres règles : une menace peut être mise en quarantaine par Defender lui-même.";
        public override string Duration => "Rapide : 2 à 10 min. Complète : 1 h ou plus. Dossier : selon le volume.";
        public override string Downloads => "Rien, sauf les signatures si vous cochez la mise à jour.";
        public override ScanKind[] Supports => new[] { ScanKind.Quick, ScanKind.Full, ScanKind.File, ScanKind.Folder, ScanKind.Drive };

        private static string Data => Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        private static string Win => Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        public static string HistoryDir => Path.Combine(Data, @"Microsoft\Windows Defender\Scans\History");

        public override IEnumerable<TraceDecl> Declared => new[]
        {
            new TraceDecl { Label = "Journal de MpCmdRun", Path = Path.Combine(Path.GetTempPath(), "MpCmdRun.log"), Kind = TraceKind.File, Why = "Chaque commande y ajoute ses lignes : chemin analysé, heure, résultat." },
            new TraceDecl { Label = "Journal de MpCmdRun (système)", Path = Path.Combine(Win, @"Temp\MpCmdRun.log"), Kind = TraceKind.File, Why = "Variante écrite selon le compte qui lance la commande." },
            new TraceDecl { Label = "Historique des analyses Defender", Path = HistoryDir, DeleteTarget = Path.Combine(HistoryDir, @"Service\DetectionHistory"), Kind = TraceKind.Folder, Evidence = true, Why = "Historique de protection de Defender, une preuve en cas d'incident. Sa suppression reste décochée par défaut : ne la cochez qu'en connaissance de cause." },
            new TraceDecl { Label = "Journal d'événements Defender", Kind = TraceKind.Note, Why = "Le journal Microsoft-Windows-Windows Defender/Operational note le début et la fin de l'analyse. Vigie ne le vide pas." }
        };

        /// <summary>Dernière plateforme installée, le dossier « CurrentVersion » n'étant pas une version.</summary>
        public static string MpCmdRun()
        {
            try
            {
                var root = Path.Combine(Data, @"Microsoft\Windows Defender\Platform");
                var best = new DirectoryInfo(root).GetDirectories()
                    .Select(d => new { d, m = Regex.Match(d.Name, @"^(\d+\.\d+\.\d+\.\d+)") })
                    .Where(x => x.m.Success && Version.TryParse(x.m.Groups[1].Value, out _))
                    .OrderByDescending(x => Version.Parse(x.m.Groups[1].Value))
                    .Select(x => Path.Combine(x.d.FullName, "MpCmdRun.exe"))
                    .FirstOrDefault(File.Exists);
                if (best != null)
                {
                    return best;
                }
            }
            catch { }
            var pf = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), @"Windows Defender\MpCmdRun.exe");
            return File.Exists(pf) ? pf : null;
        }

        private static readonly string[] Publishers = { "Microsoft Corporation", "Microsoft Windows" };

        public static async Task<DefenderStatus> Status()
        {
            var s = new DefenderStatus();
            var rows = await Sh.PsRows("""
                $ErrorActionPreference='SilentlyContinue'
                $o=@{}
                $m=Get-MpComputerStatus
                if($m){ $o.Ok=$true;$o.Mode="$($m.AMRunningMode)";$o.Sig="$($m.AntivirusSignatureVersion)";$o.Age=[int]$m.AntivirusSignatureAge;$o.Svc=[bool]$m.AMServiceEnabled;$o.Av=[bool]$m.AntivirusEnabled;$o.Q=[long]$m.QuickScanAge;$o.F=[long]$m.FullScanAge }
                $o.Run="$((Get-Service WinDefend).Status)"
                $o.Other=@(Get-CimInstance -Namespace root\SecurityCenter2 AntiVirusProduct | Where-Object { $_.displayName -notmatch 'Defender' -and ($_.productState -band 0x1000) } | ForEach-Object { "$($_.displayName)" })
                [pscustomobject]$o
                """).ConfigureAwait(false);
            var r = rows.FirstOrDefault();
            if (r == null)
            {
                s.Text = "État de Defender non lisible.";
                return s;
            }
            s.OtherAv = Json.Strings(r["Other"]);
            var other = s.OtherAv.Length > 0 ? string.Join(", ", s.OtherAv) : null;
            if (!r.B("Ok") || r.S("Run") != "Running")
            {
                s.Text = other != null ? "Defender est désactivé : " + other + " a pris la main. Lancez l'analyse depuis cet antivirus, ou utilisez un autre moteur." : "Le service Defender n'est pas démarré, aucun autre antivirus déclaré. À vérifier dans l'Audit.";
                return s;
            }
            s.Read = true;
            s.Mode = r.S("Mode");
            s.Sig = r.S("Sig");
            s.SigAge = (int)r.L("Age");
            s.QuickAge = r.L("Q");
            s.FullAge = r.L("F");
            if (Regex.IsMatch(s.Mode, "not running", RegexOptions.IgnoreCase))
            {
                s.Text = other != null ? "Defender est à l'arrêt : " + other + " est l'antivirus actif. Utilisez un autre moteur." : "Defender est à l'arrêt.";
            }
            else
            {
                s.Scannable = true;
                s.Text = Regex.IsMatch(s.Mode, "passive", RegexOptions.IgnoreCase)
                    ? "Mode passif" + (other != null ? " à côté de " + other : "") + " : l'analyse à la demande reste possible."
                    : "Prêt, signatures " + s.Sig + (s.SigAge > 0 ? " (" + s.SigAge + " j)" : " (à jour)") + ".";
            }
            return s;
        }

        public override async Task<EngineState> State()
        {
            var s = await Status().ConfigureAwait(false);
            if (MpCmdRun() == null)
            {
                return new EngineState { Ready = false, Blocked = true, Tone = 3, Text = "MpCmdRun.exe introuvable sur ce poste." };
            }
            return new EngineState { Ready = s.Scannable, Blocked = !s.Scannable, Tone = s.Scannable ? (s.SigAge > 7 ? 2 : 1) : 3, Text = s.Text };
        }

        private static async Task<ToolExit> Mp(string args, Action<string> line, CancellationToken ct)
        {
            var exe = MpCmdRun();
            if (exe == null)
            {
                throw new ToolRefused("MpCmdRun.exe introuvable.");
            }
            using var f = new FileStream(exe, FileMode.Open, FileAccess.Read, FileShare.Read);
            var t = Authenticode.Check(f, Publishers);
            if (!t.Ok)
            {
                throw new ToolRefused("MpCmdRun.exe refusé : " + t.Reason);
            }
            return await ToolFetcher.Run(exe, args, Path.GetDirectoryName(exe), line, ct).ConfigureAwait(false);
        }

        public static string Arguments(ScanTarget t, ScanOptions o) => t.Kind switch
        {
            ScanKind.Quick => "-Scan -ScanType 1",
            ScanKind.Full => "-Scan -ScanType 2",
            _ => "-Scan -ScanType 3 -File " + ToolFetcher.Q(t.Path) + (o.DetectOnly ? " -DisableRemediation" : "")
        };

        /// <summary>Lit le bloc « LIST OF DETECTED THREATS » de MpCmdRun.</summary>
        public static List<ScanFinding> ParseOutput(IEnumerable<string> lines)
        {
            var l = new List<ScanFinding>();
            string threat = null;
            foreach (var raw in lines)
            {
                var m = Regex.Match(raw, @"^\s*Threat\s*:\s*(.+?)\s*$");
                if (m.Success)
                {
                    threat = m.Groups[1].Value;
                    continue;
                }
                if (threat == null)
                {
                    continue;
                }
                m = Regex.Match(raw, @"^\s*(file|folder|process|regkey|regkeyvalue|service|webfile|behavior|amsi)\s*:\s*(.+?)\s*$", RegexOptions.IgnoreCase);
                if (!m.Success)
                {
                    continue;
                }
                var isFile = m.Groups[1].Value.Equals("file", StringComparison.OrdinalIgnoreCase);
                l.Add(new ScanFinding { Name = threat, Path = isFile ? m.Groups[2].Value : null, Status = "Détectée", Detail = isFile ? "" : m.Groups[1].Value + " : " + m.Groups[2].Value });
            }
            return l;
        }

        private static readonly Dictionary<int, string> Statuses = new Dictionary<int, string>
        {
            { 0, "Statut inconnu" }, { 1, "Détectée" }, { 2, "Nettoyée" }, { 3, "En quarantaine" }, { 4, "Supprimée" }, { 5, "Autorisée" }, { 6, "Bloquée" },
            { 102, "Échec de la quarantaine" }, { 103, "Échec de la suppression" }, { 104, "Échec de l'autorisation" }, { 105, "Abandonnée" }, { 107, "Échec du blocage" }
        };

        /// <summary>Détections enregistrées par Defender, avec leur statut. Vide si l'historique est illisible ou vierge.</summary>
        public static async Task<List<ScanFinding>> History(DateTime? since = null)
        {
            var filter = since == null ? "" : " | Where-Object { $_.InitialDetectionTime -ge [datetime]::ParseExact('" + since.Value.AddMinutes(-1).ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture) + "','yyyyMMddHHmmss',$null) }";
            var rows = await Sh.PsRows("""
                $ErrorActionPreference='SilentlyContinue'
                $names=@{}; Get-MpThreat | ForEach-Object { $names["$($_.ThreatID)"]="$($_.ThreatName)" }
                Get-MpThreatDetection
                """ + filter + """
                 | Sort-Object InitialDetectionTime -Descending | Select-Object -First 200 | ForEach-Object {
                  [pscustomobject]@{ N=$names["$($_.ThreatID)"]; I="$($_.ThreatID)"; S=[int]$_.ThreatStatusID; R=@($_.Resources); W=$_.InitialDetectionTime.ToString('yyyyMMddHHmmss'); P="$($_.ProcessName)" } }
                """).ConfigureAwait(false);
            var l = new List<ScanFinding>();
            foreach (var r in rows)
            {
                var res = Json.Strings(r["R"]);
                var st = Statuses.TryGetValue((int)r.L("S"), out var v) ? v : "Statut " + r.S("S");
                var when = DateTime.TryParseExact(r.S("W"), "yyyyMMddHHmmss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d : (DateTime?)null;
                var name = r.S("N").Length > 0 ? r.S("N") : "Menace " + r.S("I");
                var paths = res.Length == 0 ? new[] { "" } : res;
                foreach (var p in paths)
                {
                    var m = Regex.Match(p, @"^(\w+):_(.*)$");
                    var isFile = m.Success && m.Groups[1].Value.Equals("file", StringComparison.OrdinalIgnoreCase);
                    l.Add(new ScanFinding { Name = name, Path = isFile ? m.Groups[2].Value : null, Status = st, When = when, Detail = (when?.ToString("dd/MM/yyyy HH:mm") ?? "") + (isFile || p.Length == 0 ? "" : " · " + p) });
                }
            }
            return l;
        }

        public override async Task Run(ScanTarget t, ScanOptions o, ScanOutcome r, Action<string> log, Action<long> tick, CancellationToken ct)
        {
            if (o.UpdateFirst)
            {
                log("Mise à jour des signatures…");
                var u = await Mp("-SignatureUpdate", log, ct).ConfigureAwait(false);
                if (ct.IsCancellationRequested)
                {
                    r.Canceled = true;
                    r.StillAlive = u.StillAlive;
                    return;
                }
                if (u.Code != 0)
                {
                    log("La mise à jour des signatures a échoué (code " + u.Code + ") : analyse avec les signatures en place.");
                    r.Extra = "Signatures non mises à jour.";
                }
            }

            var args = Arguments(t, o);
            log("MpCmdRun " + args);
            var lines = new List<string>();
            var start = DateTime.Now;
            var e = await Mp(args, x =>
            {
                lock (lines)
                {
                    lines.Add(x);
                }
                log(x);
            }, ct).ConfigureAwait(false);
            r.StillAlive = e.StillAlive;
            if (e.Error != null)
            {
                r.Failed = true;
                r.Error = e.Error;
                return;
            }
            if (ct.IsCancellationRequested)
            {
                r.Canceled = true;
                // Tuer MpCmdRun ne suffit pas toujours : l'analyse vit dans le service. Demande d'arrêt explicite, au mieux.
                var c = await Mp("-Scan -Cancel", log, CancellationToken.None).ConfigureAwait(false);
                r.Error = c.Code == 0 ? "Arrêt demandé au service Defender." : "Le service Defender peut poursuivre l'analyse en arrière-plan (arrêt demandé, code " + c.Code + ").";
                return;
            }

            List<string> copy;
            lock (lines)
            {
                copy = lines.ToList();
            }
            r.Findings = ParseOutput(copy);
            if (!o.DetectOnly || !t.HasPath)
            {
                var hist = await History(start).ConfigureAwait(false);
                foreach (var h in hist)
                {
                    var m = r.Findings.FirstOrDefault(x => string.Equals(x.Path, h.Path, StringComparison.OrdinalIgnoreCase) && x.Name == h.Name);
                    if (m != null)
                    {
                        m.Status = h.Status;
                        m.When = h.When;
                    }
                    else if (r.Findings.Count == 0 || !r.Findings.Any(x => x.Name == h.Name && x.Path == null))
                    {
                        r.Findings.Add(h);
                    }
                }
            }
            if (e.Code == 2 && r.Findings.Count == 0)
            {
                r.Error = "MpCmdRun signale une erreur d'analyse (code 2) sans menace listée : tout n'a peut-être pas été lu.";
            }
            else if (e.Code != 0 && e.Code != 2)
            {
                r.Failed = true;
                r.Error = "MpCmdRun a échoué (code " + e.Code + ").";
            }
        }

        /// <summary>Analyse hors ligne : redémarre le poste aussitôt. Exige l'élévation et une confirmation côté interface.</summary>
        public static Task<ShResult> Offline(Action<string> log) => Sh.Ps("Start-MpWDOScan -ErrorAction Stop", log);
    }

    // ---------- Microsoft Safety Scanner ----------

    public sealed class MsertEngine : ScanEngine
    {
        public static readonly TimeSpan Validity = TimeSpan.FromDays(10);
        public override string Id => "msert";
        public override string Name => "Microsoft Safety Scanner";
        public override string Vendor => "Microsoft, à la demande";
        public override string Does => "Second avis de Microsoft, autonome. Il s'ouvre dans sa propre fenêtre : vous y choisissez le type d'analyse, et il peut retirer ce qu'il trouve selon ses règles. Vigie suit son journal et ne lui passe aucun paramètre.";
        public override string Duration => "Rapide : 5 à 15 min. Complète : plusieurs heures.";
        public override string Downloads => "msert.exe, environ 230 Mo. Expire 10 jours après le téléchargement.";
        public override ToolSource Tool => ToolFetcher.Msert;
        public override bool NeedsAdmin => true;
        public override ScanKind[] Supports => new[] { ScanKind.Quick, ScanKind.Full };
        public override string TargetNote => "Le type d'analyse se choisit dans la fenêtre de l'outil.";
        public static string Log => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), @"debug\msert.log");

        public override IEnumerable<TraceDecl> Declared => new[]
        {
            ToolTrace(Tool, "Outil msert.exe"),
            new TraceDecl { Label = "Journal de Safety Scanner", Path = Log, Kind = TraceKind.File, Evidence = true, Why = "Détail des détections, conservé après la fermeture de l'outil. Sa suppression exige l'élévation." },
            OsNote
        };

        public static DateTime? Expires
        {
            get
            {
                var f = Path.Combine(ToolFetcher.Msert.Dir, "msert.exe");
                return File.Exists(f) ? File.GetLastWriteTime(f) + Validity : (DateTime?)null;
            }
        }

        public override Task<EngineState> State()
        {
            var s = new EngineState();
            var exp = Expires;
            if (exp == null)
            {
                s.Ready = false;
                s.NeedsTool = true;
                s.Action = "Télécharger";
                s.Text = "À télécharger (environ 230 Mo).";
            }
            else if (exp < DateTime.Now)
            {
                s.Ready = false;
                s.NeedsTool = true;
                s.Action = "Retélécharger";
                s.Tone = 2;
                s.Text = "Copie expirée le " + exp.Value.ToString("dd/MM") + ", à retélécharger.";
            }
            else
            {
                s.Tone = 1;
                s.Text = "Prêt, valable jusqu'au " + exp.Value.ToString("dd/MM") + ".";
            }
            if (!Elevation.IsAdmin)
            {
                s.Ready = false;
                s.Tone = 2;
                s.Text += " Exige Vigie élevé.";
            }
            return Task.FromResult(s);
        }

        /// <summary>
        /// Journal texte, ajouté à chaque exécution. Forme observée : « Threat Detected: nom » suivi de lignes « file://chemin ».
        /// Toute ligne non reconnue reste visible dans la sortie, le journal complet n'est jamais remplacé par ce résumé.
        /// </summary>
        public static List<ScanFinding> ParseLog(IEnumerable<string> lines)
        {
            var l = new List<ScanFinding>();
            string threat = null;
            foreach (var x in lines)
            {
                var m = Regex.Match(x, @"Threat Detected:\s*(.+?)\s*$", RegexOptions.IgnoreCase);
                if (m.Success)
                {
                    threat = m.Groups[1].Value;
                    l.Add(new ScanFinding { Name = threat, Status = "Signalée, action selon l'outil", Detail = "" });
                    continue;
                }
                m = Regex.Match(x, @"file://(.+?)\s*$", RegexOptions.IgnoreCase);
                if (m.Success && threat != null)
                {
                    var last = l[l.Count - 1];
                    if (last.Path == null)
                    {
                        last.Path = m.Groups[1].Value;
                    }
                    else
                    {
                        l.Add(new ScanFinding { Name = threat, Path = m.Groups[1].Value, Status = last.Status, Detail = "" });
                    }
                }
            }
            return l;
        }

        private static string ReadFrom(string path, long offset)
        {
            try
            {
                using var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                if (offset > f.Length)
                {
                    offset = 0;
                }
                f.Position = offset;
                var b = new byte[f.Length - offset];
                var n = f.Read(b, 0, b.Length);
                var wide = n >= 4 && (b[1] == 0 || b[3] == 0);
                return (wide ? Encoding.Unicode : Encoding.UTF8).GetString(b, 0, n);
            }
            catch
            {
                return "";
            }
        }

        public override async Task Run(ScanTarget t, ScanOptions o, ScanOutcome r, Action<string> log, Action<long> tick, CancellationToken ct)
        {
            if (!Elevation.IsAdmin)
            {
                r.Failed = true;
                r.Error = "Safety Scanner exige Vigie élevé.";
                return;
            }
            if (Expires < DateTime.Now)
            {
                r.Failed = true;
                r.Error = "Cette copie a expiré : Microsoft demande de retélécharger l'outil.";
                return;
            }

            using var lease = await Task.Run(() => ToolFetcher.Lease(Tool)).ConfigureAwait(false);
            log("Signature vérifiée : " + lease.Publisher + ". " + lease.Note);
            log("La fenêtre de Safety Scanner s'ouvre. Choisissez-y le type d'analyse.");
            var offset = File.Exists(Log) ? new FileInfo(Log).Length : 0;
            var run = ToolFetcher.Run(Locate(), "", null, null, ct, true);
            var seen = new StringBuilder();
            long pos = offset;
            while (!run.IsCompleted)
            {
                await Task.WhenAny(run, Task.Delay(2000)).ConfigureAwait(false);
                if (File.Exists(Log) && new FileInfo(Log).Length > pos)
                {
                    var text = ReadFrom(Log, pos);
                    pos = new FileInfo(Log).Length;
                    seen.Append(text);
                    foreach (var line in text.Split('\r', '\n').Where(x => x.Trim().Length > 0))
                    {
                        log(line);
                    }
                }
            }
            var e = await run.ConfigureAwait(false);
            r.StillAlive = e.StillAlive;
            r.Canceled = ct.IsCancellationRequested;
            if (e.Error != null)
            {
                r.Failed = true;
                r.Error = e.Error;
                return;
            }
            var tail = ReadFrom(Log, pos);
            seen.Append(tail);
            r.Findings = ParseLog(seen.ToString().Split('\r', '\n'));
            r.ReportPath = File.Exists(Log) ? Log : null;
            if (seen.Length == 0 && !r.Canceled)
            {
                r.Error = "Aucune ligne ajoutée au journal : l'outil a peut-être été fermé avant d'analyser.";
            }
        }

        private string Locate() => ToolFetcher.Locate(Tool, "msert.exe");
    }

    // ---------- ClamAV ----------

    public sealed class ClamEngine : ScanEngine
    {
        public override string Id => "clamav";
        public override string Name => "ClamAV";
        public override string Vendor => "Open source, Cisco Talos";
        public override string Does => "Antivirus libre, moteur indépendant de Microsoft : utile comme avis distinct. Il détecte et n'agit pas : Vigie ne lui demande ni suppression ni déplacement.";
        public override string Duration => "Lent : chargement de la base en 1 min environ, puis 2 à 10 Go analysés par heure selon le poste.";
        public override string Downloads => "Paquet portable de 226 Mo, puis base de signatures de plus de 200 Mo (mise à jour par freshclam).";
        public override ToolSource Tool => ToolFetcher.ClamAv;
        public override ScanKind[] Supports => new[] { ScanKind.Quick, ScanKind.Full, ScanKind.File, ScanKind.Folder, ScanKind.Drive };
        public override string TargetNote => "Rapide : Téléchargements, Bureau, Temp et AppData. Complète : tous les disques fixes.";

        public static string DbDir => Path.Combine(ToolFetcher.BaseDir, "clamav-base");
        public static string Reports => Path.Combine(ToolFetcher.BaseDir, "rapports");
        private static string Conf => Path.Combine(ToolFetcher.BaseDir, "freshclam.conf");

        public override IEnumerable<TraceDecl> Declared => new[]
        {
            ToolTrace(Tool, "Programme ClamAV"),
            new TraceDecl { Label = "Base de signatures", Path = DbDir, Kind = TraceKind.Folder, Always = true, Why = "Plus de 200 Mo. À garder si vous comptez relancer ClamAV bientôt." },
            new TraceDecl { Label = "Configuration freshclam", Path = Conf, Kind = TraceKind.File, Why = "Générée par Vigie : miroir officiel, rien d'autre." },
            OsNote
        };

        public static bool HasDb => Directory.Exists(DbDir) && Directory.GetFiles(DbDir, "main.c?d").Length > 0 && Directory.GetFiles(DbDir, "daily.c?d").Length > 0;

        public override Task<EngineState> State()
        {
            var s = new EngineState();
            if (!ToolFetcher.Installed(Tool))
            {
                s.Ready = false;
                s.NeedsTool = true;
                s.Action = "Télécharger";
                s.Text = "À télécharger : 226 Mo, puis plus de 200 Mo de base.";
                return Task.FromResult(s);
            }
            if (!HasDb)
            {
                s.Ready = false;
                s.Action = "Télécharger la base";
                s.Tone = 2;
                s.Text = "Programme prêt, base de signatures absente (plus de 200 Mo).";
                return Task.FromResult(s);
            }
            var day = Directory.GetFiles(DbDir, "daily.c?d").Select(File.GetLastWriteTime).Max();
            s.Action = "Mettre à jour la base";
            s.Tone = (DateTime.Now - day).TotalDays > 3 ? 2 : 1;
            s.Text = "Prêt, base du " + day.ToString("dd/MM/yyyy") + ".";
            return Task.FromResult(s);
        }

        /// <summary>Le miroir est celui de la documentation ClamAV, freshclam contrôle lui-même la signature de chaque base.</summary>
        public static string ConfText() => "# Généré par Vigie\r\nDatabaseMirror database.clamav.net\r\nChecks 1\r\n";

        public async Task<ToolExit> UpdateDb(Action<string> log, CancellationToken ct)
        {
            ToolFetcher.EnsureBase();
            Directory.CreateDirectory(DbDir);
            File.WriteAllText(Conf, ConfText(), new UTF8Encoding(false));
            using var lease = await Task.Run(() => ToolFetcher.Lease(Tool)).ConfigureAwait(false);
            var exe = ToolFetcher.Locate(Tool, "freshclam.exe");
            log(lease.Publisher.Length > 0 ? "Signature vérifiée : " + lease.Publisher + "." : "Empreintes vérifiées, pas de signature Authenticode.");
            return await ToolFetcher.Run(exe, "--config-file=" + ToolFetcher.Q(Conf) + " --datadir=" + ToolFetcher.Q(DbDir) + " --stdout", null, log, ct).ConfigureAwait(false);
        }

        public static List<string> Paths(ScanTarget t)
        {
            string P(Environment.SpecialFolder f) => Environment.GetFolderPath(f);
            if (t.HasPath)
            {
                return new List<string> { t.Path };
            }
            if (t.Kind == ScanKind.Full)
            {
                return DriveInfo.GetDrives().Where(d => d.DriveType == DriveType.Fixed && d.IsReady).Select(d => d.RootDirectory.FullName).ToList();
            }
            return new[] { Path.Combine(P(Environment.SpecialFolder.UserProfile), "Downloads"), P(Environment.SpecialFolder.DesktopDirectory), Path.GetTempPath().TrimEnd('\\'), P(Environment.SpecialFolder.ApplicationData), P(Environment.SpecialFolder.LocalApplicationData) }
                .Where(Directory.Exists).Distinct().ToList();
        }

        public static string Arguments(ScanTarget t, string report) =>
            "--database=" + ToolFetcher.Q(DbDir) + " --recursive --log=" + ToolFetcher.Q(report) + " --exclude-dir=Vigie-outils " + string.Join(" ", Paths(t).Select(ToolFetcher.Q));

        public static ScanFinding ParseLine(string x)
        {
            var m = Regex.Match(x, @"^(.+): (\S.*) FOUND\s*$");
            return m.Success ? new ScanFinding { Name = m.Groups[2].Value, Path = m.Groups[1].Value, Status = "Détectée, laissée en place", Detail = "" } : null;
        }

        public override async Task Run(ScanTarget t, ScanOptions o, ScanOutcome r, Action<string> log, Action<long> tick, CancellationToken ct)
        {
            if (o.UpdateFirst)
            {
                log("Mise à jour de la base…");
                var u = await UpdateDb(log, ct).ConfigureAwait(false);
                if (ct.IsCancellationRequested)
                {
                    r.Canceled = true;
                    r.StillAlive = u.StillAlive;
                    return;
                }
                if (u.Code != 0)
                {
                    log("freshclam a échoué (code " + u.Code + ").");
                    r.Extra = "Base non mise à jour.";
                }
            }
            if (!HasDb)
            {
                r.Failed = true;
                r.Error = "Base de signatures absente.";
                return;
            }

            Directory.CreateDirectory(Reports);
            var report = Path.Combine(Reports, "clamav-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".log");
            using var lease = await Task.Run(() => ToolFetcher.Lease(Tool)).ConfigureAwait(false);
            log(lease.Publisher.Length > 0 ? "Signature vérifiée : " + lease.Publisher + "." : "Empreintes vérifiées, pas de signature Authenticode.");
            long files = 0, shown = 0;
            var found = new List<ScanFinding>();
            var e = await ToolFetcher.Run(ToolFetcher.Locate(Tool, "clamscan.exe"), Arguments(t, report), null, x =>
            {
                var f = ParseLine(x);
                if (f != null)
                {
                    lock (found)
                    {
                        found.Add(f);
                    }
                    log(x);
                    return;
                }
                if (x.EndsWith(": OK", StringComparison.Ordinal))
                {
                    tick(++files);
                    if (++shown % 200 == 1)
                    {
                        log(x);
                    }
                    return;
                }
                log(x);
                var m = Regex.Match(x, @"^Scanned files:\s*(\d+)");
                if (m.Success)
                {
                    r.Files = long.Parse(m.Groups[1].Value);
                }
            }, ct).ConfigureAwait(false);

            r.StillAlive = e.StillAlive;
            r.Canceled = e.Canceled;
            lock (found)
            {
                r.Findings = found.ToList();
            }
            r.ReportPath = File.Exists(report) ? report : null;
            if (r.ReportPath != null)
            {
                r.ExtraTraces.Add(new TraceDecl { Label = "Rapport ClamAV", Path = report, Kind = TraceKind.File, Evidence = true, Why = "Liste de ce qui a été analysé et signalé." });
            }
            if (e.Error != null)
            {
                r.Failed = true;
                r.Error = e.Error;
                return;
            }
            // 0 : rien, 1 : détections, 2 : erreurs (fichiers illisibles par exemple).
            if (e.Code == 2 && !r.Canceled)
            {
                r.Error = "ClamAV signale des erreurs : certains fichiers n'ont pas été lus.";
            }
            else if (e.Code != 0 && e.Code != 1 && !r.Canceled)
            {
                r.Failed = true;
                r.Error = "clamscan a échoué (code " + e.Code + ").";
            }
        }
    }

    // ---------- Sysinternals ----------

    public abstract class SysinternalsEngine : ScanEngine
    {
        public const string Terms = "https://learn.microsoft.com/en-us/sysinternals/license-terms";
        public const string KeyRoot = @"Software\Sysinternals";
        public override bool IsAntivirus => false;
        public override bool NeedsEula => true;
        protected abstract string Exe { get; }

        /// <summary>Acceptation donnée dans l'interface pour cette session. Tant qu'elle est fausse, -accepteula n'est jamais passé.</summary>
        public static bool EulaAccepted;

        public override IEnumerable<TraceDecl> Declared => new[]
        {
            ToolTrace(Tool, "Outil " + Exe),
            new TraceDecl { Label = "Acceptation de la licence", Path = @"HKCU\" + KeyRoot, Kind = TraceKind.RegistryTree, Why = "Valeur EulaAccepted écrite par l'outil, dans sa sous-clé Sysinternals." },
            new TraceDecl { Label = "Rapport CSV", Path = ClamEngine.Reports, Kind = TraceKind.Note, Why = "Sortie de l'outil, enregistrée par Vigie dans le dossier de travail." },
            OsNote
        };

        public override Task<EngineState> State()
        {
            var s = new EngineState();
            if (!ToolFetcher.Installed(Tool))
            {
                s.Ready = false;
                s.NeedsTool = true;
                s.Action = "Télécharger";
                s.Text = "À télécharger (" + Fmt.Size(Tool.ApproxBytes) + ").";
            }
            else
            {
                s.Tone = 1;
                s.Text = "Prêt.";
            }
            if (!EulaAccepted)
            {
                s.Ready = false;
                s.Text += " Licence à accepter.";
            }
            return Task.FromResult(s);
        }

        /// <summary>Découpe une sortie séparée par tabulations, en se fiant aux noms de colonnes et non à leur ordre.</summary>
        public static List<Dictionary<string, string>> ParseTable(IEnumerable<string> lines)
        {
            var rows = new List<Dictionary<string, string>>();
            string[] head = null;
            foreach (var x in lines)
            {
                if (!x.Contains("\t"))
                {
                    continue;
                }
                var c = x.Split('\t').Select(v => v.Trim().Trim('"')).ToArray();
                if (head == null)
                {
                    head = c;
                    continue;
                }
                var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                for (var i = 0; i < head.Length && i < c.Length; i++)
                {
                    d[head[i]] = c[i];
                }
                rows.Add(d);
            }
            return rows;
        }

        protected static string Cell(Dictionary<string, string> d, string k) => d.TryGetValue(k, out var v) ? v : "";

        protected async Task<List<string>> Exec(string name, string args, ScanOutcome r, Action<string> log, Action<long> tick, CancellationToken ct)
        {
            if (!EulaAccepted)
            {
                throw new ToolRefused("Licence Sysinternals non acceptée : outil non lancé.");
            }
            Directory.CreateDirectory(ClamEngine.Reports);
            var report = Path.Combine(ClamEngine.Reports, name + "-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".csv");
            using var lease = await Task.Run(() => ToolFetcher.Lease(Tool)).ConfigureAwait(false);
            log("Signature vérifiée : " + lease.Publisher + ". " + lease.Note);
            log(Exe + " " + args);
            var lines = new List<string>();
            long n = 0;
            var e = await ToolFetcher.Run(ToolFetcher.Locate(Tool, Exe), "-accepteula " + args, null, x =>
            {
                lock (lines)
                {
                    lines.Add(x);
                }
                tick(++n);
                if (n <= 40 || n % 50 == 0)
                {
                    log(x);
                }
            }, ct).ConfigureAwait(false);
            r.StillAlive = e.StillAlive;
            r.Canceled = e.Canceled;
            if (e.Error != null)
            {
                r.Failed = true;
                r.Error = e.Error;
            }
            else if (e.Code != 0 && !e.Canceled && lines.Count == 0)
            {
                r.Failed = true;
                r.Error = Exe + " a échoué (code " + e.Code + ").";
            }
            lock (lines)
            {
                File.WriteAllLines(report, lines, Encoding.UTF8);
                r.ReportPath = report;
                r.ExtraTraces.Add(new TraceDecl { Label = "Rapport CSV", Path = report, Kind = TraceKind.File, Evidence = true, Why = "Liste complète produite par l'outil." });
                return lines.ToList();
            }
        }
    }

    public sealed class AutorunsEngine : SysinternalsEngine
    {
        public override string Id => "autoruns";
        public override string Name => "Autoruns";
        public override string Vendor => "Sysinternals, Microsoft";
        public override string Does => "Liste tout ce qui démarre seul : services, tâches, clés Run, pilotes. Ne recherche pas de virus : Vigie relève les entrées sans signature vérifiée. L'option VirusTotal n'est jamais utilisée.";
        public override string Duration => "1 à 3 min.";
        public override string Downloads => "Autoruns.zip, 3 Mo : seul autorunsc64.exe est gardé.";
        public override ToolSource Tool => ToolFetcher.Autoruns;
        protected override string Exe => "autorunsc64.exe";
        public override ScanKind[] Supports => new[] { ScanKind.Full };
        public override string TargetNote => "Autoruns regarde le poste entier : la cible choisie ne s'applique pas.";

        public const string Args = "-nobanner -a * -ct -s -m";

        public static List<ScanFinding> Parse(IEnumerable<string> lines, out long total)
        {
            var rows = ParseTable(lines);
            total = rows.Count;
            return rows.Where(d => !Cell(d, "Signer").StartsWith("(Verified)", StringComparison.OrdinalIgnoreCase) && Cell(d, "Image Path").Length > 0)
                .Select(d => new ScanFinding
                {
                    Name = Cell(d, "Entry").Length > 0 ? Cell(d, "Entry") : Path.GetFileName(Cell(d, "Image Path")),
                    Path = Cell(d, "Image Path"),
                    Status = Cell(d, "Signer").Length > 0 ? Cell(d, "Signer") : "Sans signature",
                    Detail = Cell(d, "Entry Location")
                }).ToList();
        }

        public override async Task Run(ScanTarget t, ScanOptions o, ScanOutcome r, Action<string> log, Action<long> tick, CancellationToken ct)
        {
            var l = await Exec("autoruns", Args, r, log, tick, ct).ConfigureAwait(false);
            r.Findings = Parse(l, out var total);
            r.Files = total;
        }
    }

    public sealed class SigcheckEngine : SysinternalsEngine
    {
        public override string Id => "sigcheck";
        public override string Name => "Sigcheck";
        public override string Vendor => "Sysinternals, Microsoft";
        public override string Does => "Cherche les exécutables non signés d'un dossier. Ne détecte aucun virus : c'est un tri pour repérer l'inhabituel. Les options d'envoi vers VirusTotal ne sont jamais utilisées.";
        public override string Duration => "De quelques secondes à quelques minutes selon le dossier.";
        public override string Downloads => "Sigcheck.zip, 700 Ko : seul sigcheck64.exe est gardé.";
        public override ToolSource Tool => ToolFetcher.Sigcheck;
        protected override string Exe => "sigcheck64.exe";
        public override ScanKind[] Supports => new[] { ScanKind.Folder, ScanKind.Drive };
        public override string TargetNote => "Sigcheck travaille sur un dossier ou un disque.";

        public static string Arguments(ScanTarget t) => "-nobanner -u -e -s -ct " + ToolFetcher.Q(t.Path);

        public static List<ScanFinding> Parse(IEnumerable<string> lines) => ParseTable(lines)
            .Where(d => Cell(d, "Path").Length > 0)
            .Select(d => new ScanFinding
            {
                Name = Path.GetFileName(Cell(d, "Path")),
                Path = Cell(d, "Path"),
                Status = Cell(d, "Verified").Length > 0 ? Cell(d, "Verified") : "Non signé",
                Detail = Cell(d, "Company")
            }).ToList();

        public override async Task Run(ScanTarget t, ScanOptions o, ScanOutcome r, Action<string> log, Action<long> tick, CancellationToken ct)
        {
            if (!t.HasPath)
            {
                r.Failed = true;
                r.Error = "Choisissez un dossier ou un disque.";
                return;
            }
            var l = await Exec("sigcheck", Arguments(t), r, log, tick, ct).ConfigureAwait(false);
            r.Findings = Parse(l);
        }
    }

    // ---------- Traces ----------

    /// <summary>Mesure avant et après : seul ce qui a réellement changé est présenté, avec sa taille et son chemin.</summary>
    public sealed class TraceSnapshot
    {
        private sealed class Stamp
        {
            public bool Exists, Readable = true;
            public long Size;
            public DateTime Time;
            public HashSet<string> Keys;
        }
        private readonly Dictionary<TraceDecl, Stamp> _d = new Dictionary<TraceDecl, Stamp>();

        private static Stamp Measure(TraceDecl t)
        {
            var s = new Stamp();
            try
            {
                switch (t.Kind)
                {
                    case TraceKind.File:
                        var f = new FileInfo(t.Path);
                        if (f.Exists)
                        {
                            s.Exists = true;
                            s.Size = f.Length;
                            s.Time = f.LastWriteTimeUtc;
                        }
                        break;
                    case TraceKind.Folder:
                        var d = new DirectoryInfo(t.Path);
                        // Exists est faux sur un dossier refusé : l'accès direct distingue « absent » de « interdit ».
                        s.Exists = d.Exists;
                        if (!s.Exists)
                        {
                            try
                            {
                                Directory.GetFiles(t.Path);
                            }
                            catch (UnauthorizedAccessException)
                            {
                                s.Exists = true;
                                s.Readable = false;
                            }
                            catch { }
                        }
                        if (s.Exists && s.Readable)
                        {
                            foreach (var x in d.EnumerateFiles("*", SearchOption.AllDirectories))
                            {
                                s.Size += x.Length;
                                if (x.LastWriteTimeUtc > s.Time)
                                {
                                    s.Time = x.LastWriteTimeUtc;
                                }
                            }
                        }
                        break;
                    case TraceKind.RegistryTree:
                        s.Keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        using (var k = Registry.CurrentUser.OpenSubKey(SysinternalsEngine.KeyRoot))
                        {
                            if (k != null)
                            {
                                s.Exists = true;
                                s.Keys.UnionWith(k.GetSubKeyNames());
                            }
                        }
                        break;
                }
            }
            catch (UnauthorizedAccessException)
            {
                s.Exists = true;
                s.Readable = false;
            }
            catch
            {
                s.Exists = false;
            }
            return s;
        }

        public static TraceSnapshot Take(IEnumerable<TraceDecl> decl)
        {
            var o = new TraceSnapshot();
            foreach (var t in decl)
            {
                if (t.Kind != TraceKind.Note)
                {
                    o._d[t] = Measure(t);
                }
            }
            return o;
        }

        private static TraceItem Item(TraceDecl t, string state, long size) => new TraceItem
        {
            Label = t.Label, Path = t.Path, Why = t.Why, State = state, Size = size, Kind = t.Kind, Evidence = t.Evidence, DeleteTarget = t.DeleteTarget,
            CanDelete = t.Kind != TraceKind.Note
        };

        public List<TraceItem> Diff(IEnumerable<TraceDecl> declared, IEnumerable<TraceDecl> extra)
        {
            var l = new List<TraceItem>();
            foreach (var t in declared)
            {
                if (t.Kind == TraceKind.Note)
                {
                    if (t.Path == null)
                    {
                        l.Add(Item(t, "Non mesuré", -1));
                    }
                    continue;
                }
                var a = _d[t];
                var b = Measure(t);
                if (t.Kind == TraceKind.RegistryTree)
                {
                    foreach (var n in (b.Keys ?? new HashSet<string>()).Except(a.Keys ?? new HashSet<string>(), StringComparer.OrdinalIgnoreCase))
                    {
                        var i = Item(t, "Créé", -1);
                        i.Path = @"HKCU\" + SysinternalsEngine.KeyRoot + @"\" + n;
                        l.Add(i);
                    }
                    continue;
                }
                if (!b.Exists)
                {
                    continue;
                }
                if (!b.Readable)
                {
                    var i = Item(t, "Illisible sans élévation", -1);
                    i.CanDelete = Elevation.IsAdmin;
                    l.Add(i);
                    continue;
                }
                if (!a.Exists)
                {
                    l.Add(Item(t, "Créé", b.Size));
                }
                else if (b.Size != a.Size || b.Time != a.Time)
                {
                    l.Add(Item(t, "Modifié", b.Size));
                }
                else if (t.Always)
                {
                    l.Add(Item(t, "Présent", b.Size));
                }
            }
            foreach (var t in extra)
            {
                var m = Measure(t);
                if (m.Exists)
                {
                    l.Add(Item(t, "Créé", m.Size));
                }
            }
            return l;
        }

        /// <summary>Supprime une trace sur demande explicite. Renvoie le constat, sans rien masquer d'un échec.</summary>
        public static string Remove(TraceItem t)
        {
            try
            {
                switch (t.Kind)
                {
                    case TraceKind.File:
                        File.Delete(t.Path);
                        break;
                    case TraceKind.Folder:
                        var dir = t.DeleteTarget ?? t.Path;
                        if (t.DeleteTarget != null)
                        {
                            foreach (var f in Directory.GetFiles(dir, "*", SearchOption.AllDirectories))
                            {
                                File.Delete(f);
                            }
                        }
                        else
                        {
                            Directory.Delete(dir, true);
                        }
                        break;
                    case TraceKind.RegistryTree:
                        var name = t.Path.Substring(t.Path.LastIndexOf('\\') + 1);
                        using (var k = Registry.CurrentUser.OpenSubKey(SysinternalsEngine.KeyRoot, true))
                        {
                            k?.DeleteSubKeyTree(name, false);
                            if (k != null && k.SubKeyCount == 0 && k.ValueCount == 0)
                            {
                                k.Close();
                                Registry.CurrentUser.DeleteSubKey(SysinternalsEngine.KeyRoot, false);
                            }
                        }
                        break;
                    default:
                        return "Non supprimable par Vigie.";
                }
            }
            catch (UnauthorizedAccessException)
            {
                return Elevation.IsAdmin ? "Refusé par Windows : la protection contre les falsifications peut l'interdire." : "Accès refusé : relancer Vigie élevé.";
            }
            catch (IOException ex)
            {
                return "Échec : " + ex.Message;
            }
            catch (Exception ex)
            {
                return "Échec : " + ex.Message;
            }
            return "Supprimé";
        }
    }

    public static class ScanEngines
    {
        public static readonly List<ScanEngine> All = new List<ScanEngine>
        {
            new DefenderEngine(), new MsertEngine(), new ClamEngine(), new AutorunsEngine(), new SigcheckEngine()
        };
    }
}

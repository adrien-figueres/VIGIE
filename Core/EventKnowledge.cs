using System;
using System.Collections.Generic;
using System.Diagnostics.Eventing.Reader;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;

namespace Vigie.Core
{
    /// <summary>Gravité réelle, indépendante du niveau affiché par Windows : un « Erreur » peut n'être que du bruit.</summary>
    public enum EvGravity { Noise, Low, Medium, High, Critical }

    public sealed class EvInfo
    {
        public string Provider { get; set; }
        public int Id { get; set; }
        public string Title { get; set; }
        public string Meaning { get; set; }
        public string Todo { get; set; }
        public EvGravity Gravity { get; set; }
        public string GravityLabel => EventKnowledge.Label(Gravity);
    }

    public sealed class BugInfo
    {
        public uint Code;
        public string Name, Meaning, Lead;
        public string CodeText => "0x" + Code.ToString("X");
    }

    /// <summary>Événement allégé : les EventRecord natifs doivent être libérés aussitôt lus.</summary>
    public sealed class EvLite
    {
        public DateTime Time;
        public int Id;
        public byte Level;
        public string Provider = "", Log = "", Subject = "", Message = "";
        public long RecordId;
        public Dictionary<string, string> Data;
        public string D(string k) => Data != null && Data.TryGetValue(k, out var v) ? v ?? "" : "";
    }

    /// <summary>Lecture des journaux Windows. À appeler hors du fil UI : tout est synchrone.</summary>
    public static class EventRead
    {
        private static readonly Regex DataRx = new Regex("<Data Name=['\"]([^'\"]+)['\"]>([^<]*)</Data>", RegexOptions.Compiled);

        public static string Since(DateTime utc) => "TimeCreated[@SystemTime>='" + utc.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture) + "']";

        /// <summary>Filtre par niveaux, fournisseurs et ids ; chaque critère est optionnel.</summary>
        public static string XPath(DateTime? since, int[] levels = null, string[] providers = null, int[] ids = null)
        {
            var p = new List<string>();
            if (providers != null && providers.Length > 0)
            {
                p.Add("Provider[" + string.Join(" or ", providers.Select(x => "@Name='" + x + "'")) + "]");
            }
            if (levels != null && levels.Length > 0)
            {
                p.Add("(" + string.Join(" or ", levels.Select(x => "Level=" + x)) + ")");
            }
            if (ids != null && ids.Length > 0)
            {
                p.Add("(" + string.Join(" or ", ids.Select(x => "EventID=" + x)) + ")");
            }
            if (since.HasValue)
            {
                p.Add(Since(since.Value));
            }
            return p.Count == 0 ? "*" : "*[System[" + string.Join(" and ", p) + "]]";
        }

        /// <summary>Du plus récent au plus ancien. Lève UnauthorizedAccessException si le journal est protégé.</summary>
        public static List<EvLite> Query(string log, string xpath, int max = 5000, bool message = false, bool data = false, CancellationToken ct = default)
        {
            var list = new List<EvLite>();
            var q = new EventLogQuery(log, PathType.LogName, xpath) { ReverseDirection = true };
            using var r = new EventLogReader(q);
            while (list.Count < max && !ct.IsCancellationRequested && r.ReadEvent() is EventRecord e)
            {
                using (e)
                {
                    var x = new EvLite
                    {
                        Time = e.TimeCreated ?? DateTime.MinValue,
                        Id = e.Id,
                        Level = e.Level ?? 0,
                        Provider = e.ProviderName ?? "",
                        Log = log,
                        RecordId = e.RecordId ?? 0,
                        Subject = Subject(e)
                    };
                    if (message)
                    {
                        x.Message = Describe(e);
                    }
                    if (data)
                    {
                        x.Data = new Dictionary<string, string>();
                        foreach (Match m in DataRx.Matches(e.ToXml()))
                        {
                            x.Data[m.Groups[1].Value] = m.Groups[2].Value;
                        }
                    }
                    list.Add(x);
                }
            }
            return list;
        }

        /// <summary>Compte sans rien lire d'autre, plafonné pour rester rapide.</summary>
        public static int Count(string log, string xpath, int max = 1000)
        {
            var n = 0;
            using var r = new EventLogReader(new EventLogQuery(log, PathType.LogName, xpath));
            while (n < max && r.ReadEvent() is EventRecord e)
            {
                e.Dispose();
                n++;
            }
            return n;
        }

        public static string Message(string log, long recordId)
        {
            try
            {
                using var r = new EventLogReader(new EventLogQuery(log, PathType.LogName, "*[System[EventRecordID=" + recordId + "]]"));
                using var e = r.ReadEvent();
                return e == null ? "" : Describe(e);
            }
            catch
            {
                return "";
            }
        }

        private static string Describe(EventRecord e)
        {
            try
            {
                return e.FormatDescription() ?? "";
            }
            catch
            {
                return "";
            }
        }

        // Le sujet (application ou service visé) distingue 300 plantages d'une appli de 300 plantages variés.
        private static string Subject(EventRecord e)
        {
            try
            {
                var p = e.ProviderName ?? "";
                if ((p == "Application Error" || p == "Application Hang" || p == "Service Control Manager") && e.Properties.Count > 0)
                {
                    return e.Properties[0].Value?.ToString() ?? "";
                }
            }
            catch { }
            return "";
        }
    }

    public sealed class CrashRecord
    {
        public DateTime Time { get; set; }
        public uint Code { get; set; }
        public string Params { get; set; } = "";
        public string DumpPath { get; set; } = "";
        public long DumpSize { get; set; }
        public bool DumpExists { get; set; }
        public string CodeSource { get; set; } = "";
        public ulong[] P = new ulong[4];
        public BugInfo Info => EventKnowledge.BugCheck(Code);

        public string TimeText => Time.ToString("dd/MM/yyyy HH:mm");
        public string FileName => DumpPath.Length == 0 ? "Pas de fichier" : Path.GetFileName(DumpPath);
        public string SizeText => DumpExists ? Fmt.Size(DumpSize) : "absent";
        public string CodeText => Code == 0 ? "Code inconnu" : "0x" + Code.ToString("X");
        public string NameText => Code == 0 ? "Code d'arrêt non retrouvé" : Info?.Name ?? "Code non répertorié";
        public string MeaningText => Code == 0 ? "Ni l'événement 1001 ni le fichier ne donnent le code. L'analyser avec WinDbg en administrateur." : Info?.Meaning ?? "Ce code n'est pas dans la table de Vigie, le chercher dans la documentation Microsoft « Bug Check Code Reference ».";
        public string LeadText => Info?.Lead ?? "";

        /// <summary>Adresse de l'instruction fautive quand le code la fournit, sinon 0.</summary>
        public ulong FaultAddress => Code switch
        {
            0x1E or 0x3B or 0x7E => P[1],
            0xD1 or 0x0A => P[3],
            0x50 => P[2],
            _ => 0
        };
    }

    /// <summary>Écrans bleus et arrêts inattendus, reconstitués depuis les fichiers et les journaux.</summary>
    public static class CrashLog
    {
        public static string DumpDir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Minidump");
        private static readonly Regex Bug = new Regex(@"0x([0-9a-fA-F]{8,16})\s*\(\s*0x([0-9a-fA-F]+)\s*,\s*0x([0-9a-fA-F]+)\s*,\s*0x([0-9a-fA-F]+)\s*,\s*0x([0-9a-fA-F]+)\s*\)", RegexOptions.Compiled);

        /// <summary>Croise les événements 1001 et les fichiers .dmp. Le code vient de l'événement, sinon de l'en-tête du fichier.</summary>
        public static List<CrashRecord> Read(int days = 90)
        {
            var since = DateTime.Now.AddDays(-days);
            var list = new List<CrashRecord>();
            try
            {
                var x = EventRead.XPath(since, null, new[] { "Microsoft-Windows-WER-SystemErrorReporting", "BugCheck" }, new[] { 1001 });
                foreach (var e in EventRead.Query("System", x, 200, true, true))
                {
                    var c = new CrashRecord { Time = e.Time, DumpPath = e.D("param2") };
                    var text = e.D("param1").Length > 0 ? e.D("param1") : e.Message;
                    var m = Bug.Match(text);
                    if (m.Success)
                    {
                        c.Code = (uint)Convert.ToUInt64(m.Groups[1].Value, 16);
                        for (var i = 0; i < 4; i++)
                        {
                            c.P[i] = Convert.ToUInt64(m.Groups[i + 2].Value, 16);
                        }
                        c.Params = string.Join(", ", c.P.Select(v => "0x" + v.ToString("x")));
                        c.CodeSource = "événement 1001";
                    }
                    list.Add(c);
                }
            }
            catch { }

            try
            {
                if (Directory.Exists(DumpDir))
                {
                    foreach (var f in new DirectoryInfo(DumpDir).GetFiles("*.dmp").Where(f => f.LastWriteTime >= since))
                    {
                        // Le fichier est écrit au redémarrage suivant, quelques secondes avant l'événement.
                        var c = list.FirstOrDefault(r => string.Equals(Path.GetFileName(r.DumpPath), f.Name, StringComparison.OrdinalIgnoreCase))
                                ?? list.FirstOrDefault(r => r.DumpPath.Length == 0 && Math.Abs((r.Time - f.LastWriteTime).TotalMinutes) < 5);
                        if (c == null)
                        {
                            list.Add(c = new CrashRecord { Time = f.LastWriteTime, DumpPath = f.FullName });
                        }
                        c.DumpPath = f.FullName;
                        c.DumpExists = true;
                        c.DumpSize = f.Length;
                        if (c.Code == 0)
                        {
                            TryHeader(c, f.FullName);
                        }
                    }
                }
            }
            catch { }
            return list.OrderByDescending(c => c.Time).ToList();
        }

        // En-tête DUMP_HEADER64 : signature « PAGEDU64 », code à 0x38, paramètres à 0x40. Lecture souvent refusée sans élévation.
        private static void TryHeader(CrashRecord c, string path)
        {
            try
            {
                using var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                var h = new byte[0x60];
                if (f.Read(h, 0, h.Length) < h.Length)
                {
                    return;
                }
                if (System.Text.Encoding.ASCII.GetString(h, 0, 8) != "PAGEDU64")
                {
                    return;
                }
                c.Code = BitConverter.ToUInt32(h, 0x38);
                for (var i = 0; i < 4; i++)
                {
                    c.P[i] = BitConverter.ToUInt64(h, 0x40 + i * 8);
                }
                c.Params = string.Join(", ", c.P.Select(v => "0x" + v.ToString("x")));
                c.CodeSource = "en-tête du fichier";
            }
            catch { }
        }

        /// <summary>Arrêts non propres : Kernel-Power 41 et EventLog 6008, du plus récent au plus ancien.</summary>
        public static List<EvLite> Unexpected(int days = 90)
        {
            var since = DateTime.Now.AddDays(-days);
            var l = new List<EvLite>();
            try
            {
                l.AddRange(EventRead.Query("System", EventRead.XPath(since, null, new[] { "Microsoft-Windows-Kernel-Power" }, new[] { 41 }), 300, false, true));
            }
            catch { }
            try
            {
                l.AddRange(EventRead.Query("System", EventRead.XPath(since, null, new[] { "EventLog" }, new[] { 6008 }), 300, true));
            }
            catch { }
            return l.OrderByDescending(x => x.Time).ToList();
        }

        /// <summary>Lecture humaine d'un Kernel-Power 41. Ne conclut jamais à une cause : le journal ne la connaît pas.</summary>
        public static string Explain41(EvLite e)
        {
            if (!uint.TryParse(e.D("BugcheckCode"), out var code))
            {
                code = 0;
            }
            if (code != 0)
            {
                var b = EventKnowledge.BugCheck(code);
                return "Écran bleu " + "0x" + code.ToString("X") + (b != null ? " (" + b.Name + ")" : "");
            }
            if (long.TryParse(e.D("BootAppStatus"), out var boot) && boot != 0)
            {
                return "Reprise du démarrage rapide en échec (état 0x" + boot.ToString("X8") + ") : Windows repart de zéro, ce n'est pas un plantage en cours d'usage.";
            }
            var sleep = e.D("SleepInProgress");
            if (sleep == "6")
            {
                return "Survenu autour d'un arrêt (SleepInProgress=6) : probablement un arrêt ou un démarrage rapide qui n'a pas abouti proprement.";
            }
            if (sleep.Length > 0 && sleep != "0")
            {
                return "Survenu pendant une entrée ou sortie de veille (SleepInProgress=" + sleep + ").";
            }
            if (e.D("PowerButtonTimestamp").Length > 0 && e.D("PowerButtonTimestamp") != "0")
            {
                return "Bouton d'alimentation maintenu ou arrêt forcé.";
            }
            return "Coupure sans écran bleu : alimentation, gel complet ou arrêt forcé.";
        }

        /// <summary>Lecture d'ensemble des plantages. Formulée en piste, jamais en certitude.</summary>
        public static List<string> Analyze(List<CrashRecord> crashes)
        {
            var notes = new List<string>();
            var known = crashes.Where(c => c.Code != 0).ToList();
            if (known.Count == 0)
            {
                return notes;
            }

            var byCode = known.GroupBy(c => c.Code).OrderByDescending(g => g.Count()).ToList();
            notes.Add(known.Count + " plantage(s) analysé(s) : " + string.Join(", ", byCode.Select(g => g.Count() + " × 0x" + g.Key.ToString("X") + " " + (EventKnowledge.BugCheck(g.Key)?.Name ?? "code inconnu"))) + ".");

            // Windows déplace les modules à chaque démarrage, par pas alignés : les bits de poids faible
            // de l'adresse fautive restent ceux de l'instruction. Trois fois la même fin = sans doute le même code.
            var same = known.Where(c => c.FaultAddress != 0).GroupBy(c => c.FaultAddress & 0xFFFF).Where(g => g.Count() >= 2)
                .OrderByDescending(g => g.Count()).FirstOrDefault();
            if (same != null)
            {
                notes.Add(same.Count() + " plantages partagent la même fin d'adresse fautive (…" + same.Key.ToString("x4") + ") malgré des adresses de chargement différentes : piste forte d'une même instruction dans un même pilote. Seule une analyse du dump en administrateur (WinDbg, !analyze -v) peut le nommer.");
            }

            if (known.Any(c => c.Code == 0xD1 && c.P[0] == c.P[3] && c.P[2] == 8))
            {
                notes.Add("Un arrêt 0xD1 montre une tentative d'exécution à une adresse qui n'est pas du code : pointeur corrompu, par un pilote ou par une barrette défaillante.");
            }
            if (known.Select(c => c.Code).Distinct().Count() >= 3)
            {
                notes.Add("Plusieurs codes différents : quand les symptômes varient, regarder aussi le matériel (mémoire, alimentation, surcadençage) et pas seulement un pilote.");
            }
            if (known.Select(c => c.Code).Distinct().Count() >= 2 && Regex.IsMatch(Health.Machine.Cpu ?? "", @"i[579]-1[34]\d{3}"))
            {
                notes.Add("Ce processeur Intel de 13e ou 14e génération fait partie de ceux touchés par l'instabilité Vmin Shift reconnue par Intel, qui donne des codes variés : vérifier que le BIOS embarque le microcode correctif (0x12F ou plus récent).");
            }
            if (known.Any(c => c.Code == 0x124 || c.Code == 0x9C || c.Code == 0x101))
            {
                notes.Add("Un code matériel figure dans la liste : examiner processeur, température, alimentation et réglages BIOS avant les pilotes.");
            }
            return notes;
        }
    }

    /// <summary>
    /// Base de connaissances : ce que veulent dire les événements les plus fréquents, et s'ils méritent qu'on s'y arrête.
    /// Seules les entrées dont le sens est établi y figurent ; un événement absent reste affiché sans commentaire.
    /// </summary>
    public static class EventKnowledge
    {
        private static readonly Dictionary<string, EvInfo> Map = new Dictionary<string, EvInfo>(StringComparer.OrdinalIgnoreCase);
        private static readonly Dictionary<uint, BugInfo> Bugs = new Dictionary<uint, BugInfo>();

        public static int Count => Map.Count;
        public static int BugCount => Bugs.Count;
        public static IEnumerable<EvInfo> All => Map.Values;

        public static string Label(EvGravity g) => g switch
        {
            EvGravity.Noise => "Bruit sans conséquence",
            EvGravity.Low => "Mineur",
            EvGravity.Medium => "À surveiller",
            EvGravity.High => "Sérieux",
            _ => "Critique"
        };

        public static string Normalize(string provider)
        {
            var p = (provider ?? "").Trim();
            if (p.StartsWith("Microsoft-Windows-", StringComparison.OrdinalIgnoreCase))
            {
                p = p.Substring(18);
            }
            return p.ToLowerInvariant();
        }

        public static EvInfo Find(string provider, int id)
        {
            var p = Normalize(provider);
            p = p switch
            {
                "bugcheck" => "wer-systemerrorreporting",
                "dcom" => "distributedcom",
                "w32time" => "time-service",
                "stornvme" or "storahci" or "iastora" or "iastorac" or "storachi" => "storport-driver",
                "nvstor" or "nvstor64" or "amdsata" => "storport-driver",
                "e1rexpress" or "e1dexpress" or "e1iexpress" or "e2fexpress" => "intel-lan",
                _ => p
            };
            return Map.TryGetValue(p + "|" + id, out var i) ? i : null;
        }

        public static BugInfo BugCheck(uint code) => Bugs.TryGetValue(code, out var b) ? b : null;

        private static void E(string provider, int id, EvGravity g, string title, string meaning, string todo)
            => Map[Normalize(provider) + "|" + id] = new EvInfo { Provider = provider, Id = id, Gravity = g, Title = title, Meaning = meaning, Todo = todo };

        private static void B(uint code, string name, string meaning, string lead)
            => Bugs[code] = new BugInfo { Code = code, Name = name, Meaning = meaning, Lead = lead };

        static EventKnowledge()
        {
            const EvGravity N = EvGravity.Noise, L = EvGravity.Low, M = EvGravity.Medium, H = EvGravity.High, C = EvGravity.Critical;

            // --- Arrêts et plantages
            E("Kernel-Power", 41, H, "Redémarrage sans arrêt propre", "Windows a redémarré sans s'être arrêté correctement. Cet événement constate le fait, il n'en donne pas la cause : écran bleu, gel, coupure de courant ou bouton maintenu.", "Regarder BugcheckCode dans le détail : différent de 0, c'est un écran bleu (voir l'onglet Plantages). À 0, soupçonner alimentation, surchauffe ou arrêt forcé.");
            E("WER-SystemErrorReporting", 1001, C, "Écran bleu enregistré", "L'ordinateur a redémarré après une vérification d'erreur. Le message donne le code d'arrêt et le chemin du vidage mémoire.", "Consulter l'onglet Plantages : la répétition d'un même code oriente vers un pilote, des codes variés vers le matériel.");
            E("EventLog", 6008, H, "Arrêt précédent inattendu", "Le service de journal a constaté au démarrage que le système ne s'était pas arrêté proprement. Toujours un effet, jamais une cause.", "Chercher à la même heure un Kernel-Power 41 et un éventuel écran bleu.");
            E("EventLog", 6005, N, "Journal des événements démarré", "Repère normal d'un démarrage de Windows.", "Rien à faire.");
            E("EventLog", 6006, N, "Journal des événements arrêté", "Repère normal d'un arrêt propre de Windows.", "Rien à faire.");
            E("EventLog", 6009, N, "Version du système au démarrage", "Information écrite à chaque démarrage.", "Rien à faire.");
            E("EventLog", 6013, N, "Durée de fonctionnement", "Temps de fonctionnement noté une fois par jour.", "Rien à faire.");
            E("User32", 1074, L, "Arrêt ou redémarrage demandé", "Un programme ou un utilisateur a demandé l'arrêt ou le redémarrage. Le message dit qui et pourquoi.", "Utile pour expliquer un redémarrage surprise, souvent Windows Update.");
            E("Kernel-Boot", 29, M, "Échec du démarrage rapide", "Windows n'a pas pu reprendre depuis l'image du démarrage rapide et repart d'un démarrage complet. Il note alors l'arrêt précédent comme inattendu, d'où des Kernel-Power 41 et EventLog 6008 sans vrai plantage.", "S'il revient à chaque allumage, désactiver le démarrage rapide pour vérifier que les arrêts inattendus disparaissent.");
            E("Kernel-Power", 109, N, "Transition d'arrêt lancée par le noyau", "Le gestionnaire d'alimentation a engagé un arrêt ou un redémarrage demandé.", "Rien à faire, sauf si l'arrêt n'était pas voulu : regarder alors l'événement 1074 voisin.");
            E("Kernel-Power", 42, N, "Entrée en veille", "Le système passe en veille.", "Rien à faire.");
            E("Kernel-Power", 107, N, "Reprise après veille", "Le système sort de la veille.", "Rien à faire.");

            // --- Services
            E("Service Control Manager", 7000, M, "Un service n'a pas démarré", "Le service n'a pas pu démarrer. Le message précise l'erreur renvoyée.", "Vérifier le nom du service : un service d'un logiciel désinstallé est sans gravité, un service Windows mérite une réparation.");
            E("Service Control Manager", 7001, M, "Service bloqué par une dépendance", "Le service dépend d'un autre qui n'a pas démarré.", "Traiter d'abord le service dont il dépend, cité dans le message.");
            E("Service Control Manager", 7009, M, "Délai dépassé au démarrage d'un service", "Le service n'a pas répondu dans le temps imparti, 30 secondes par défaut.", "Isolé sur un démarrage chargé, c'est bénin. Répété, chercher un disque lent ou un service défectueux.");
            E("Service Control Manager", 7011, M, "Service sans réponse", "Le service n'a pas répondu à une commande dans le délai.", "Souvent un signe de machine saturée ou de disque lent. Isolé, sans conséquence.");
            E("Service Control Manager", 7022, M, "Service bloqué en démarrage", "Le service reste en cours de démarrage sans jamais aboutir.", "Identifier le service et vérifier son éditeur, puis le réinstaller si besoin.");
            E("Service Control Manager", 7023, M, "Service arrêté sur erreur", "Le service s'est terminé avec une erreur au démarrage ou en fonctionnement.", "Le code d'erreur est dans le message. Vérifier si la fonction rendue manque vraiment.");
            E("Service Control Manager", 7024, M, "Service arrêté sur erreur propre", "Le service s'est terminé en renvoyant une erreur qui lui est spécifique.", "Consulter le journal de l'application concernée.");
            E("Service Control Manager", 7026, L, "Pilote de démarrage non chargé", "Un pilote de démarrage ou système n'a pas pu être chargé. C'est souvent un reste d'un logiciel désinstallé.", "Les noms de pilotes cités indiquent le logiciel. Sans symptôme, c'est généralement anodin.");
            E("Service Control Manager", 7031, M, "Service arrêté brutalement, relance prévue", "Le service a planté et Windows applique l'action de récupération configurée.", "Un cas isolé est sans gravité. Répété, chercher le plantage associé dans le journal Application.");
            E("Service Control Manager", 7034, M, "Service arrêté brutalement", "Le service a planté et aucune relance n'est prévue, ou le nombre de relances est atteint.", "Regarder Application Error à la même heure pour trouver le module fautif.");
            E("Service Control Manager", 7043, M, "Service non arrêté proprement", "Le service n'a pas terminé après le signal de préarrêt. L'extinction de Windows s'en trouve ralentie.", "Si l'arrêt de la machine est lent, c'est un bon suspect.");

            // --- Stockage
            E("disk", 7, C, "Secteur défectueux sur un disque", "Le pilote a détecté une erreur de périphérique sur le disque cité : un bloc n'a pas pu être lu.", "Sauvegarder sans attendre, puis contrôler le SMART dans le module Disques.");
            E("disk", 11, H, "Erreur de contrôleur sur un disque", "Le contrôleur a signalé une erreur sur le disque. Câble, port, disque ou boîtier USB peuvent être en cause.", "Vérifier câble et port. Répété sur un disque interne, sauvegarder et contrôler le SMART.");
            E("disk", 51, H, "Erreur lors d'une pagination", "Une erreur a été détectée pendant une opération de pagination sur le disque.", "Isolé, à surveiller. Répété, contrôler le SMART et les câbles ou le disque externe concerné.");
            E("disk", 52, H, "Le disque annonce une panne imminente", "Le système de prédiction SMART du disque a signalé un risque de défaillance.", "Sauvegarder tout de suite et prévoir le remplacement du disque.");
            E("disk", 153, H, "Opération d'E/S relancée", "Une lecture ou écriture a échoué puis a été relancée par Windows. Le disque a répondu trop lentement ou a décroché.", "Répété, regarder l'état du SSD, son micrologiciel, et le contrôleur de stockage.");
            E("storport-driver", 129, H, "Réinitialisation du contrôleur de stockage", "Une commande n'a pas abouti dans les temps, le pilote a réinitialisé le périphérique. Le PC se fige quelques secondes.", "Mettre à jour le micrologiciel du SSD et le pilote du contrôleur. Vérifier la mise en veille PCIe (ASPM) et la température du SSD.");
            E("Ntfs", 55, C, "Système de fichiers corrompu", "NTFS a détecté une structure de fichiers corrompue sur le volume.", "Sauvegarder, puis lancer un contrôle du volume. Rechercher une cause matérielle si cela revient.");
            E("Ntfs", 98, M, "État de santé du volume NTFS", "Selon le message : soit le volume est sain, soit il doit être contrôlé par chkdsk hors ligne.", "Lire le message. S'il demande un contrôle hors ligne, planifier chkdsk.");
            E("volmgr", 161, M, "Le vidage mémoire n'a pas pu être écrit", "Le gestionnaire de volumes n'a pas réussi à créer le fichier de vidage lors d'un plantage.", "Vérifier le fichier d'échange sur C: et l'espace libre, sans quoi les prochains écrans bleus ne seront pas analysables.");

            // --- Matériel
            E("WHEA-Logger", 1, C, "Erreur matérielle fatale", "Une erreur matérielle fatale a été signalée. Le message indique le composant.", "Vérifier températures, alimentation, tout surcadençage, puis tester la mémoire et le processeur.");
            E("WHEA-Logger", 17, M, "Erreur PCIe corrigée", "Une erreur matérielle corrigée a été signalée, typiquement sur un lien PCI Express.", "Isolée, sans conséquence. En rafale, elle ralentit la machine : réinstaller la carte concernée, mettre à jour le BIOS, essayer de désactiver l'ASPM.");
            E("WHEA-Logger", 18, C, "Erreur processeur fatale", "Le processeur a signalé une erreur machine irrécupérable.", "Revenir aux fréquences et tensions d'origine, vérifier le refroidissement, mettre à jour le BIOS. Si cela persiste, processeur ou carte mère.");
            E("WHEA-Logger", 19, M, "Erreur processeur corrigée", "Le processeur a corrigé une erreur machine. Pas de plantage, mais un signal d'instabilité s'il se répète.", "Revenir aux réglages d'origine si la machine est surcadencée, vérifier la température.");
            E("WHEA-Logger", 47, H, "Erreur mémoire corrigée", "Une erreur matérielle corrigée a touché la mémoire.", "Lancer un test mémoire, reseater les barrettes. Répétée, remplacer la barrette en cause.");
            E("Kernel-Processor-Power", 37, M, "Fréquence du processeur bridée par le firmware", "Le firmware a limité la vitesse du processeur. C'est habituellement lié à la température ou à l'alimentation.", "Vérifier le refroidissement, le plan d'alimentation et, sur portable, le chargeur.");
            E("ACPI", 13, M, "Contrôleur embarqué sans réponse", "Le contrôleur embarqué (EC), qui gère ventilateurs, batterie et clavier sur portable, n'a pas répondu à temps.", "Mettre à jour le BIOS. Sans autre symptôme, c'est peu grave.");
            E("ACPI", 15, M, "Dialogue anormal avec le contrôleur embarqué", "Le dialogue entre Windows et le contrôleur embarqué (EC) est signalé comme anormal, souvent à cause du BIOS.", "Mettre à jour le BIOS. Sans autre symptôme, c'est peu grave.");
            E("Kernel-PnP", 219, L, "Pilote non chargé pour un périphérique", "Le pilote d'un périphérique n'a pas pu être chargé. C'est fréquent au démarrage pour des périphériques USB ou virtuels.", "Si tout fonctionne, ignorer. Sinon, identifier le périphérique cité et réinstaller son pilote.");
            E("Display", 4101, H, "Pilote graphique relancé (TDR)", "Le pilote graphique a cessé de répondre et Windows l'a relancé. L'écran clignote ou noircit un instant.", "Mettre à jour ou réinstaller le pilote graphique. Répété, vérifier température et alimentation de la carte.");
            E("nvlddmkm", 153, H, "Pilote NVIDIA réinitialisé", "Le pilote NVIDIA a réinitialisé le processeur graphique après un dépassement de délai.", "Mettre à jour le pilote, revenir aux fréquences d'origine, vérifier alimentation et température.");
            E("nvlddmkm", 13, H, "Exception graphique NVIDIA", "Le pilote NVIDIA a enregistré une erreur du processeur graphique.", "Isolée dans un jeu, peu grave. Répétée, vérifier le pilote, la température et les fréquences.");

            // --- Applications
            E("Application Error", 1000, M, "Une application a planté", "Un programme s'est arrêté brutalement. Le message donne l'exécutable et le module fautif.", "La fréquence compte : mettre à jour l'application citée. Un module commun à plusieurs applications oriente vers lui.");
            E("Application Hang", 1002, L, "Une application a cessé de répondre", "L'utilisateur ou Windows a fermé une application figée.", "Isolé, sans importance. Répété, mettre à jour l'application ou regarder la charge du disque.");
            E(".NET Runtime", 1026, M, "Application .NET arrêtée sur exception", "Une application .NET a planté sur une exception non gérée. Le message contient la pile d'appels.", "À transmettre à l'éditeur. Sinon réinstaller l'application ou le .NET concerné.");
            E("SideBySide", 33, L, "Dépendance d'application introuvable", "Une application n'a pas démarré : un composant, typiquement un redistribuable Visual C++, n'a pas été trouvé.", "Réinstaller le redistribuable cité dans le message ou l'application.");
            E("MsiInstaller", 11708, L, "Installation échouée", "Une installation MSI a échoué.", "Relancer l'installation. Si cela persiste, activer le journal d'installation.");

            // --- Bruit connu
            E("DistributedCOM", 10016, N, "Autorisation DCOM manquante", "Un composant Windows a demandé une activation sans en avoir l'autorisation. Microsoft documente cet événement comme attendu et sans impact.", "Ne rien faire. Ne pas modifier les autorisations DCOM : c'est inutile et peut créer un risque.");
            E("DistributedCOM", 10010, L, "Serveur DCOM non enregistré à temps", "Un serveur COM n'a pas répondu dans le délai à son lancement. Souvent une tâche de fond, sans effet visible.", "Sans symptôme, ignorer. Si une fonction précise échoue, chercher le composant cité dans le message.");
            E("DistributedCOM", 10029, L, "Activation DCOM expirée à l'arrêt d'un service", "L'activation d'un composant a dépassé le délai en attendant l'arrêt d'un service, qui est cité dans le message.", "Sans symptôme, ignorer.");
            E("Kernel-EventTracing", 2, N, "Session de traçage non démarrée", "Une session de traçage interne n'a pas pu démarrer. Aucune incidence sur l'usage.", "Rien à faire.");
            E("Kernel-EventTracing", 3, N, "Session de traçage arrêtée", "Une session de traçage interne s'est arrêtée. Aucune incidence sur l'usage.", "Rien à faire.");
            E("RestartManager", 10010, N, "Application non redémarrée", "Le gestionnaire de redémarrage n'a pas pu relancer une application après une mise à jour.", "Rien à faire.");
            E("Perflib", 1008, N, "Compteur de performance non chargé", "Une bibliothèque de compteurs de performance n'a pas répondu. Sans effet pour l'utilisateur.", "Rien à faire, sauf si un outil de supervision dépend de ce compteur.");
            E("WMI", 10, N, "Filtre d'événement WMI non activé", "Un filtre d'événements WMI enregistré n'a pas pu être activé, classiquement au démarrage.", "Sans symptôme, ignorer.");
            E("User Profiles Service", 1530, N, "Registre du profil encore utilisé à la fermeture", "Une application garde le registre du profil ouvert à la fermeture de session. Windows le libère seul.", "Sans conséquence.");

            // --- Réseau et domaine
            E("DNS-Client", 1014, L, "Résolution DNS sans réponse", "Le délai a expiré pour un nom : aucun serveur DNS n'a répondu à temps.", "Quelques cas au réveil sont normaux. En nombre, tester le DNS avec le Diagnostic réseau.");
            E("Tcpip", 4199, H, "Conflit d'adresse IP", "Une autre machine du réseau utilise la même adresse IP.", "Identifier l'adresse MAC citée, corriger l'adresse statique ou réserver le bail DHCP.");
            E("intel-lan", 27, L, "Liaison réseau Intel perdue", "La carte réseau Intel signale la perte de la liaison.", "Normal à l'arrêt ou au retrait du câble. Répété en usage, vérifier câble, prise et pilote de la carte.");
            E("Schannel", 36871, M, "Erreur fatale TLS", "Une erreur fatale est survenue lors de la création d'informations d'identification TLS, souvent à cause d'une clé de certificat inaccessible ou d'un protocole désactivé.", "Si tout fonctionne, ne pas s'inquiéter. Sinon vérifier le certificat machine et les protocoles TLS activés.");
            E("Schannel", 36874, L, "Suite de chiffrement refusée", "Un client a tenté une connexion TLS avec des suites de chiffrement que ce poste refuse.", "Normal si un vieux client se connecte. À regarder seulement si ce client doit fonctionner.");
            E("Time-Service", 36, M, "Heure non synchronisée", "Le service de temps n'a pas synchronisé l'horloge depuis longtemps.", "Vérifier l'accès au serveur NTP et resynchroniser. Une horloge fausse casse Kerberos et TLS.");
            E("Time-Service", 129, L, "Serveur de temps de domaine introuvable", "Le client NTP n'a pas réussi à s'associer à un serveur de temps du domaine, souvent à cause d'un réseau pas encore prêt.", "Isolé au démarrage, c'est bénin. Répété, vérifier la liaison au contrôleur de domaine.");
            E("Time-Service", 134, L, "Serveur de temps non résolu", "Le nom du serveur NTP configuré n'a pas pu être résolu en DNS.", "Isolé au réveil, c'est bénin. Répété, vérifier le DNS et le nom du serveur de temps.");
            E("GroupPolicy", 1129, M, "Stratégies non appliquées, contrôleur injoignable", "Le traitement des stratégies de groupe a échoué faute de connectivité vers un contrôleur de domaine.", "Fréquent sur portable ou Wi-Fi au démarrage. Répété sur un poste fixe, vérifier réseau et DNS.");
            E("NETLOGON", 5719, M, "Pas de contrôleur de domaine disponible", "Le poste n'a pas pu établir de connexion sécurisée avec le domaine au démarrage.", "Courant si la carte réseau démarre après Netlogon. S'il persiste en cours de session, vérifier DNS et réseau.");
            E("Security-Kerberos", 4, M, "Ticket Kerberos refusé", "Un ticket a été reçu, déchiffré sous un autre compte que prévu : erreur KRB_AP_ERR_MODIFIED. Typique d'un doublon DNS ou d'un SPN mal placé.", "Vérifier les enregistrements DNS du poste cité, puis les SPN.");

            // --- Mises à jour, licences, secure boot
            E("WindowsUpdateClient", 20, M, "Échec d'installation d'une mise à jour", "Windows Update n'a pas réussi à installer un correctif. Le message contient le code d'erreur.", "Si la mise à jour passe ensuite, ignorer. Sinon lancer le Diagnostic Windows Update et noter le code.");
            E("TPM-WMI", 1796, M, "Échec de mise à jour Secure Boot", "La mise à jour d'une variable Secure Boot a échoué.", "Mettre à jour le BIOS. Le message donne le code d'erreur.");
            E("TPM-WMI", 1801, L, "Certificats Secure Boot à mettre à jour", "Des certificats Secure Boot mis à jour sont disponibles pour ce poste mais pas encore appliqués.", "Windows les applique avec ses mises à jour. Si cela persiste, mettre à jour le BIOS.");
            E("Security-SPP", 8198, L, "Échec d'activation de licence", "Le service de protection logicielle n'a pas pu lancer le processus d'activation, souvent faute de réseau.", "Vérifier l'état de l'activation.");

            // --- Ressources et sauvegarde
            E("Resource-Exhaustion-Detector", 2004, H, "Mémoire virtuelle insuffisante", "Windows a diagnostiqué un manque de mémoire virtuelle. Le message liste les plus gros consommateurs.", "Fermer l'application citée en tête, vérifier la taille du fichier d'échange, chercher une fuite mémoire.");
            E("VSS", 8193, L, "Erreur du service de cliché instantané", "Le service VSS a rencontré une erreur inattendue. Il peut gêner sauvegardes et points de restauration.", "Si les sauvegardes fonctionnent, ignorer. Sinon identifier le writer en cause.");
            E("CAPI2", 513, N, "Erreur des services de chiffrement sur le System Writer", "Erreur liée aux droits d'un fichier lors d'une énumération VSS, documentée par Microsoft et sans effet sur le fonctionnement.", "Rien à faire si les sauvegardes aboutissent.");
            E("CAPI2", 4107, L, "Liste de certificats racines non récupérée", "Windows n'a pas pu récupérer la liste à jour des certificats racines, souvent faute d'accès Internet ou à cause d'un proxy.", "Sans conséquence si ponctuel. Répété, vérifier l'accès à Windows Update.");
            E("ESENT", 455, L, "Fichier journal de base locale inaccessible", "Un composant utilisant une base ESE locale n'a pas pu ouvrir un de ses fichiers journaux.", "Le plus souvent sans conséquence. Si le composant cité dysfonctionne, purger son cache.");

            // --- Codes d'arrêt
            B(0x0A, "IRQL_NOT_LESS_OR_EQUAL", "Le noyau ou un pilote a accédé à une adresse mémoire à un niveau d'interruption interdit.", "Pilote défectueux le plus souvent, mémoire ensuite.");
            B(0x19, "BAD_POOL_HEADER", "Un bloc de mémoire du noyau a été abîmé.", "Pilote qui écrit hors de ses limites, ou mémoire.");
            B(0x1A, "MEMORY_MANAGEMENT", "Erreur grave de gestion de la mémoire.", "Tester la RAM, puis vérifier les pilotes.");
            B(0x1E, "KMODE_EXCEPTION_NOT_HANDLED", "Un programme en mode noyau a provoqué une exception non gérée.", "Pilote récent ou défectueux, mémoire si cela varie.");
            B(0x24, "NTFS_FILE_SYSTEM", "Le pilote NTFS a rencontré un problème.", "Contrôler le volume et la santé du disque.");
            B(0x3B, "SYSTEM_SERVICE_EXCEPTION", "Une exception s'est produite pendant le passage d'un programme vers le noyau.", "Pilote graphique, antivirus ou pilote tiers. Le paramètre 0xc0000005 indique un accès mémoire invalide.");
            B(0x4E, "PFN_LIST_CORRUPT", "La table des pages mémoire du noyau est corrompue.", "Pilote défectueux ou RAM.");
            B(0x50, "PAGE_FAULT_IN_NONPAGED_AREA", "Le système a référencé une mémoire invalide.", "RAM, pilote, antivirus. Vérifier les changements récents.");
            B(0x7A, "KERNEL_DATA_INPAGE_ERROR", "Une page du noyau n'a pas pu être relue depuis le disque.", "Disque, câble, contrôleur ou fichier d'échange.");
            B(0x7B, "INACCESSIBLE_BOOT_DEVICE", "Windows a perdu l'accès au disque système au démarrage.", "Mode SATA modifié dans le BIOS, pilote de stockage, disque.");
            B(0x7E, "SYSTEM_THREAD_EXCEPTION_NOT_HANDLED", "Un thread système a provoqué une exception non gérée.", "Pilote le plus souvent, parfois un pilote graphique.");
            B(0x7F, "UNEXPECTED_KERNEL_MODE_TRAP", "Le processeur a généré une interruption que le noyau n'a pas pu gérer.", "Matériel instable, surcadençage, RAM.");
            B(0x80, "NMI_HARDWARE_FAILURE", "Le matériel a signalé une défaillance par interruption non masquable.", "Matériel : RAM, carte mère.");
            B(0x9C, "MACHINE_CHECK_EXCEPTION", "Erreur matérielle fatale signalée par le processeur.", "Processeur, refroidissement, alimentation, BIOS.");
            B(0x9F, "DRIVER_POWER_STATE_FAILURE", "Un pilote n'a pas répondu à un changement d'état d'alimentation.", "Pilote lié à la veille : Wi-Fi, USB, graphique. Mettre à jour les pilotes, désactiver le démarrage rapide pour tester.");
            B(0xA0, "INTERNAL_POWER_ERROR", "Erreur fatale du gestionnaire d'alimentation.", "Hibernation, fichier hiberfil, pilotes et BIOS.");
            B(0xBE, "ATTEMPTED_WRITE_TO_READONLY_MEMORY", "Un pilote a tenté d'écrire dans une mémoire en lecture seule.", "Pilote défectueux.");
            B(0xC1, "SPECIAL_POOL_DETECTED_MEMORY_CORRUPTION", "Le contrôle de pool spécial a détecté une corruption.", "Pilote en faute, signalé par Driver Verifier.");
            B(0xC2, "BAD_POOL_CALLER", "Un thread a fait une demande de mémoire noyau incorrecte.", "Pilote défectueux.");
            B(0xC4, "DRIVER_VERIFIER_DETECTED_VIOLATION", "Driver Verifier a surpris un pilote en faute.", "Le dump désigne le pilote. Pensez à désactiver Verifier.");
            B(0xC5, "DRIVER_CORRUPTED_EXPOOL", "Un pilote a corrompu la mémoire du noyau.", "Pilote défectueux, le plus souvent réseau, antivirus ou stockage.");
            B(0xCE, "DRIVER_UNLOADED_WITHOUT_CANCELLING_PENDING_OPERATIONS", "Un pilote s'est déchargé sans annuler ses opérations en cours.", "Le pilote nommé dans le dump, à mettre à jour.");
            B(0xD1, "DRIVER_IRQL_NOT_LESS_OR_EQUAL", "Un pilote a accédé à une adresse invalide à un niveau d'interruption trop élevé.", "Pilote réseau, Wi-Fi, stockage ou antivirus. Mémoire si les codes varient.");
            B(0xEA, "THREAD_STUCK_IN_DEVICE_DRIVER", "Un thread est resté bloqué dans un pilote, en attente du matériel.", "Pilote graphique ou carte graphique.");
            B(0xEF, "CRITICAL_PROCESS_DIED", "Un processus indispensable à Windows s'est arrêté.", "Fichiers système, disque, maliciel. Lancer SFC et DISM.");
            B(0xF4, "CRITICAL_OBJECT_TERMINATION", "Un processus ou thread critique s'est terminé.", "Disque ou stockage qui décroche le plus souvent.");
            B(0xF7, "DRIVER_OVERRAN_STACK_BUFFER", "Un pilote a dépassé un tampon de la pile.", "Pilote défectueux.");
            B(0xFC, "ATTEMPTED_EXECUTE_OF_NOEXECUTE_MEMORY", "Le système a tenté d'exécuter de la mémoire non exécutable.", "Pilote ou mémoire.");
            B(0xFE, "BUGCODE_USB_DRIVER", "Erreur dans un pilote USB.", "Pilotes du chipset et périphériques USB.");
            B(0x101, "CLOCK_WATCHDOG_TIMEOUT", "Un cœur du processeur n'a pas répondu à une interruption d'horloge.", "Processeur, surcadençage, BIOS, chauffe.");
            B(0x109, "CRITICAL_STRUCTURE_CORRUPTION", "Une structure critique du noyau a été altérée.", "Pilote, RAM, ou programme qui modifie le noyau.");
            B(0x10E, "VIDEO_MEMORY_MANAGEMENT_INTERNAL", "Erreur interne du gestionnaire de mémoire vidéo.", "Pilote graphique.");
            B(0x113, "VIDEO_DXGKRNL_FATAL_ERROR", "Le sous-système graphique DirectX a rencontré une erreur fatale.", "Pilote graphique.");
            B(0x116, "VIDEO_TDR_FAILURE", "Le pilote graphique n'a pas pu être relancé après un dépassement de délai.", "Pilote graphique, température ou alimentation de la carte.");
            B(0x117, "VIDEO_TDR_TIMEOUT_DETECTED", "Le pilote graphique n'a pas répondu à temps.", "Pilote graphique ou carte graphique.");
            B(0x119, "VIDEO_SCHEDULER_INTERNAL_ERROR", "Le planificateur vidéo a détecté une violation fatale.", "Pilote graphique.");
            B(0x124, "WHEA_UNCORRECTABLE_ERROR", "Le matériel a signalé une erreur irrécupérable.", "Matériel : processeur, RAM, chauffe, surcadençage, alimentation.");
            B(0x133, "DPC_WATCHDOG_VIOLATION", "Une routine du noyau a monopolisé le processeur trop longtemps.", "Pilote de stockage ou micrologiciel de SSD, parfois réseau ou graphique.");
            B(0x139, "KERNEL_SECURITY_CHECK_FAILURE", "Le noyau a détecté la corruption d'une structure critique.", "Pilote défectueux ou mémoire.");
            B(0x13A, "KERNEL_MODE_HEAP_CORRUPTION", "Le tas du noyau a été corrompu.", "Pilote défectueux.");
            B(0x144, "BUGCODE_USB3_DRIVER", "Erreur dans un pilote USB 3.", "Pilote du contrôleur USB, périphérique USB.");
            B(0x154, "UNEXPECTED_STORE_EXCEPTION", "Le composant de stockage du noyau a capté une exception inattendue.", "SSD, micrologiciel, pilote de stockage, antivirus.");
            B(0x18B, "SECURE_KERNEL_ERROR", "Le noyau sécurisé a rencontré une erreur fatale.", "Pilotes incompatibles avec la sécurité basée sur la virtualisation, BIOS.");
            B(0x1C8, "MANUALLY_INITIATED_POWER_BUTTON_HOLD", "Le bouton d'alimentation a été maintenu pour forcer un arrêt.", "Pas une panne en soi : le système était sans doute figé.");
            B(0xE2, "MANUALLY_INITIATED_CRASH", "Le plantage a été déclenché volontairement.", "Pas une panne : test ou diagnostic.");
        }
    }
}

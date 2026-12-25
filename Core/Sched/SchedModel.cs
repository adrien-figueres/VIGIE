using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;

namespace Vigie.Core.Sched
{
    public enum TrigKind { Once, Daily, Weekly, Monthly, Logon, Boot, Idle, Lock, Unlock }

    /// <summary>Compte qui exécute la tâche. Seul <see cref="User"/> s'enregistre sans élévation (mesuré : les autres sont refusés en E_ACCESSDENIED).</summary>
    public enum RunAs { User, UserElevated, UserNoSession, System }

    /// <summary>Déclencheur pris en charge par l'éditeur. Tout autre déclencheur (événement, création, connexion distante…) reste intact dans le XML.</summary>
    public sealed class TrigSpec
    {
        public TrigKind Kind = TrigKind.Daily;
        public DateTime Start = DateTime.Today.AddHours(DateTime.Now.Hour + 1);
        public DateTime? End;
        public int Every = 1;                       // jours ou semaines
        public int Days = 1 << (int)DayOfWeek.Monday;   // masque, bit = DayOfWeek
        public int MonthDays = 1;                   // masque, bit 0 = le 1er
        public bool LastDay;
        public TimeSpan? Repeat, RepeatFor, RandomDelay, Delay;
        public bool Enabled = true;

        public bool Timed => Kind == TrigKind.Once || Kind == TrigKind.Daily || Kind == TrigKind.Weekly || Kind == TrigKind.Monthly;

        public TrigSpec Clone() => (TrigSpec)MemberwiseClone();

        public static readonly string[] DayNames = { "dimanche", "lundi", "mardi", "mercredi", "jeudi", "vendredi", "samedi" };

        public string Describe()
        {
            var at = Start.ToString("HH:mm", CultureInfo.InvariantCulture);
            string s;
            switch (Kind)
            {
                case TrigKind.Once:
                    s = "Le " + Start.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture) + " à " + at;
                    break;
                case TrigKind.Daily:
                    s = (Every <= 1 ? "Chaque jour" : "Tous les " + Every + " jours") + " à " + at;
                    break;
                case TrigKind.Weekly:
                    var days = Enumerable.Range(1, 7).Select(i => i % 7).Where(i => (Days & (1 << i)) != 0).Select(i => DayNames[i]).ToList();
                    s = (days.Count == 7 ? "Chaque jour" : days.Count == 5 && (Days & 0x3E) == 0x3E ? "Du lundi au vendredi" : days.Count == 0 ? "Aucun jour" : "Le " + string.Join(", ", days))
                        + (Every > 1 ? ", toutes les " + Every + " semaines" : "") + " à " + at;
                    break;
                case TrigKind.Monthly:
                    var md = Enumerable.Range(0, 31).Where(i => (MonthDays & (1 << i)) != 0).Select(i => (i + 1).ToString()).ToList();
                    if (LastDay)
                    {
                        md.Add("dernier jour");
                    }
                    s = "Chaque mois, le " + (md.Count == 0 ? "?" : string.Join(", ", md)) + " à " + at;
                    break;
                case TrigKind.Logon:
                    s = "À l'ouverture de ma session";
                    break;
                case TrigKind.Boot:
                    s = "Au démarrage du PC";
                    break;
                case TrigKind.Idle:
                    s = "Quand le PC est inactif";
                    break;
                case TrigKind.Lock:
                    s = "Au verrouillage de ma session";
                    break;
                default:
                    s = "Au déverrouillage de ma session";
                    break;
            }
            if (Repeat.HasValue)
            {
                s += ", puis toutes les " + SchedText.Span(Repeat.Value) + (RepeatFor.HasValue ? " pendant " + SchedText.Span(RepeatFor.Value) : "");
            }
            if (Delay.HasValue)
            {
                s += ", après " + SchedText.Span(Delay.Value);
            }
            if (RandomDelay.HasValue)
            {
                s += ", décalage aléatoire jusqu'à " + SchedText.Span(RandomDelay.Value);
            }
            if (End.HasValue)
            {
                s += ", jusqu'au " + End.Value.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture);
            }
            if (!Enabled)
            {
                s += " (désactivé)";
            }
            return s;
        }
    }

    public sealed class ActSpec
    {
        public string Program = "", Args = "", WorkDir = "";
        public ActSpec Clone() => (ActSpec)MemberwiseClone();
        public string Describe() => (Program + " " + Args).Trim();
    }

    /// <summary>
    /// Définition éditable d'une tâche. Pour une tâche existante, <see cref="SourceXml"/> garde l'original : l'enregistrement
    /// le modifie en place, et ce que l'éditeur ne connaît pas (déclencheurs sur événement, actions COM, réglages rares) n'est pas perdu.
    /// </summary>
    public sealed class TaskSpec
    {
        public string Folder = SchedText.VigieFolder, Name = "", Description = "", Author = "";
        public bool Enabled = true;
        public List<TrigSpec> Triggers = new List<TrigSpec>();
        public List<ActSpec> Actions = new List<ActSpec>();
        public RunAs RunAs = RunAs.User;
        public bool WakeToRun, StartWhenAvailable = true, AcOnly, StopOnBattery, NetworkOnly, IdleOnly, Hidden;
        public TimeSpan? TimeLimit = TimeSpan.FromHours(72);

        // Ce que l'éditeur ne sait pas représenter : la partie concernée est montrée en lecture seule et conservée telle quelle.
        public bool TriggersLocked, ActionsLocked, RunAsLocked;
        public string LockedNote = "";
        public string RunAsText = "";
        /// <summary>Mot de passe mémorisé par Windows : réenregistrer la tâche l'exigerait, Vigie ne le demande pas.</summary>
        public bool NeedsPassword;
        /// <summary>Copie d'une tâche existante : enregistrée sous un nouveau nom, le XML d'origine sert de base.</summary>
        public bool Duplicate;
        public string SourceXml;

        public string Path => (Folder.EndsWith("\\", StringComparison.Ordinal) ? Folder : Folder + "\\") + Name;
        public bool IsNew => SourceXml == null;
        public bool NeedsAdmin => RunAs != RunAs.User || Triggers.Any(t => t.Kind == TrigKind.Boot);

        public TaskSpec Clone()
        {
            var c = (TaskSpec)MemberwiseClone();
            c.Triggers = Triggers.Select(t => t.Clone()).ToList();
            c.Actions = Actions.Select(a => a.Clone()).ToList();
            return c;
        }

        /// <summary>Tâche de Vigie : son action lance Vigie.exe avec <c>--tache=</c>. Renvoie l'identifiant du travail, sinon null.</summary>
        public string VigieJob => Actions.Count == 1 ? VigieJobs.JobOf(Actions[0]) : null;
    }

    /// <summary>Une ligne de la liste : l'état vient de Windows, la définition du XML relu.</summary>
    public sealed class TaskRow
    {
        public string Path { get; set; }
        public string Name { get; set; }
        public string Folder { get; set; }
        public int State { get; set; }
        public bool Enabled { get; set; }
        public DateTime? LastRun { get; set; }
        public int LastResult { get; set; }
        public DateTime? NextRun { get; set; }
        public string Xml;
        public TaskSpec Spec;

        public bool IsVigie => Folder.Equals(SchedText.VigieFolder.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase) || Spec?.VigieJob != null;
        public bool IsMicrosoft => Folder.StartsWith(@"\Microsoft", StringComparison.OrdinalIgnoreCase);
        public string StateText => State switch { 1 => "Désactivée", 2 => "En file", 3 => "Prête", 4 => "En cours", _ => "Inconnu" };
        public string LastRunText => LastRun.HasValue ? LastRun.Value.ToString("dd/MM/yy HH:mm") : "Jamais";
        public string NextRunText => !Enabled ? "—" : NextRun.HasValue ? NextRun.Value.ToString("dd/MM/yy HH:mm") : Spec != null && Spec.Triggers.Count == 0 && !Spec.TriggersLocked ? "À la demande" : "Sur événement";
        // Robocopy rend 1 à 7 pour une copie réussie (fichiers copiés, extras…), 8 et plus pour un échec.
        private bool Robocopy => Spec?.Actions.Count == 1 && System.IO.Path.GetFileName(Spec.Actions[0].Program.Trim('"')).Equals("Robocopy.exe", StringComparison.OrdinalIgnoreCase);
        private bool Ok => SchedText.ResultOk(LastResult) || Robocopy && LastResult > 0 && LastResult < 8;
        public string ResultText => !LastRun.HasValue ? "" : Robocopy && LastResult > 0 && LastResult < 8 ? "Réussie (robocopy " + LastResult + ")" : SchedText.Result(LastResult);
        public bool Failed => LastRun.HasValue && !Ok;
        public string TriggerText => Spec == null ? "" : Spec.Triggers.Count == 0 ? (Spec.TriggersLocked ? "Déclencheur particulier" : "Manuelle") : Spec.Triggers[0].Describe() + (Spec.Triggers.Count > 1 ? " (+" + (Spec.Triggers.Count - 1) + ")" : "");
        public string ActionText => Spec == null ? "" : Spec.VigieJob is string j ? "Vigie : " + VigieJobs.Title(j) : Spec.Actions.Count > 0 ? System.IO.Path.GetFileName(Environment.ExpandEnvironmentVariables(Spec.Actions[0].Program.Trim('"'))) + " " + Spec.Actions[0].Args : Spec.ActionsLocked ? "Action particulière" : "";
        public string Origin => IsVigie ? "Vigie" : IsMicrosoft ? "Windows" : "Autre";
    }

    /// <summary>Textes et contrôles de saisie, sans accès au système : se teste seul.</summary>
    public static class SchedText
    {
        public const string VigieFolder = @"\Vigie\";

        public static string Span(TimeSpan t)
        {
            if (t.TotalDays >= 1 && t.TotalDays % 1 == 0)
            {
                return (int)t.TotalDays + " j";
            }
            if (t.TotalHours >= 1 && t.TotalHours % 1 == 0)
            {
                return (int)t.TotalHours + " h";
            }
            if (t.TotalMinutes >= 1 && t.TotalMinutes % 1 == 0)
            {
                return (int)t.TotalMinutes + " min";
            }
            return (int)t.TotalSeconds + " s";
        }

        public static bool ResultOk(int code) => code == 0 || code == 0x41301 || code == 0x41303 || code == 0x41306 || code == 0x41325;

        public static string Result(int code)
        {
            switch ((uint)code)
            {
                case 0: return "Réussie";
                case 0x41301: return "En cours";
                case 0x41303: return "Jamais lancée";
                case 0x41306: return "Arrêtée par l'utilisateur";
                case 0x41325: return "Mise en file";
                case 0x8004131F: return "Déjà en cours, nouvelle instance ignorée";
                case 0x80070002: return "Fichier introuvable";
                case 0x80070005: return "Accès refusé";
                case 0x800710E0: return "Refusée par l'opérateur ou l'administrateur";
                case 0xC000013A: return "Interrompue (Ctrl+C ou fermeture)";
                case 1: return "Code 1 : échec signalé par le programme";
                case 2: return "Code 2 : fichier introuvable";
                default: return code > 0 && code < 0x10000 ? "Code " + code : "Erreur 0x" + ((uint)code).ToString("X8");
            }
        }

        private static readonly char[] BadName = { '\\', '/', ':', '*', '?', '"', '<', '>', '|' };

        /// <summary>Null si le nom convient. Un nom vient de l'utilisateur : rien qui puisse sortir du dossier ni troubler le Planificateur.</summary>
        public static string CheckName(string name)
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                return "Donnez un nom à la tâche.";
            }
            if (name.Length > 200)
            {
                return "Nom trop long (200 caractères au plus).";
            }
            if (name.IndexOfAny(BadName) >= 0 || name.Any(char.IsControl))
            {
                return "Le nom ne peut contenir aucun de ces caractères : \\ / : * ? \" < > |";
            }
            if (name.Trim() != name || name.EndsWith(".", StringComparison.Ordinal))
            {
                return "Le nom ne doit ni commencer ni finir par une espace, ni finir par un point.";
            }
            return null;
        }

        public static string Check(TaskSpec t)
        {
            if (CheckName(t.Name) is string e)
            {
                return e;
            }
            if (!t.ActionsLocked)
            {
                if (t.Actions.Count == 0)
                {
                    return "Indiquez le programme à lancer.";
                }
                foreach (var a in t.Actions)
                {
                    if (string.IsNullOrWhiteSpace(a.Program))
                    {
                        return "Indiquez le programme à lancer.";
                    }
                    if ((a.Program + a.Args + a.WorkDir).Any(c => char.IsControl(c)))
                    {
                        return "Programme, arguments et dossier tiennent sur une ligne.";
                    }
                    if (a.Program.Trim('"').IndexOf('"') >= 0)
                    {
                        return "Le chemin du programme ne peut pas contenir de guillemet.";
                    }
                    if (a.Args.Length > 8000)
                    {
                        return "Arguments trop longs.";
                    }
                }
            }
            if (!t.TriggersLocked)
            {
                foreach (var tr in t.Triggers)
                {
                    if (tr.Kind == TrigKind.Weekly && (tr.Days & 0x7F) == 0)
                    {
                        return "Cochez au moins un jour de la semaine.";
                    }
                    if (tr.Kind == TrigKind.Monthly && tr.MonthDays == 0 && !tr.LastDay)
                    {
                        return "Cochez au moins un jour du mois.";
                    }
                    if ((tr.Kind == TrigKind.Daily || tr.Kind == TrigKind.Weekly) && (tr.Every < 1 || tr.Every > 365))
                    {
                        return "L'intervalle doit être compris entre 1 et 365.";
                    }
                    if (tr.End.HasValue && tr.Timed && tr.End <= tr.Start)
                    {
                        return "La fin d'un déclencheur doit suivre son début.";
                    }
                    if (tr.Repeat.HasValue && (tr.Repeat < TimeSpan.FromMinutes(1) || tr.Repeat > TimeSpan.FromDays(31)))
                    {
                        return "La répétition va d'une minute à 31 jours.";
                    }
                    if (tr.Repeat.HasValue && tr.RepeatFor.HasValue && tr.RepeatFor < tr.Repeat)
                    {
                        return "La durée de répétition doit dépasser l'intervalle.";
                    }
                }
            }
            return null;
        }

        /// <summary>Chemin local ou réseau désignant un dossier, sans guillemet ni retour : il finira entre guillemets sur une ligne de commande.</summary>
        public static string CheckFolder(string p, string what)
        {
            if (string.IsNullOrWhiteSpace(p))
            {
                return "Choisissez " + what + ".";
            }
            if (p.IndexOf('"') >= 0 || p.Any(char.IsControl))
            {
                return what + " : guillemets et retours à la ligne sont refusés.";
            }
            try
            {
                if (!System.IO.Path.IsPathRooted(p) || System.IO.Path.GetFullPath(p).TrimEnd('\\') != p.TrimEnd('\\'))
                {
                    return what + " : indiquez un chemin complet, sans « .. ».";
                }
            }
            catch (Exception ex) when (ex is ArgumentException || ex is NotSupportedException || ex is PathTooLongException)
            {
                return what + " : chemin invalide.";
            }
            return null;
        }

        /// <summary>Entre guillemets pour CreateProcess. Une barre oblique inverse finale doublée, sinon elle échapperait le guillemet fermant.</summary>
        public static string Quote(string p) => "\"" + (p.EndsWith("\\", StringComparison.Ordinal) ? p + "\\" : p) + "\"";

        public static TimeSpan? ParseSpan(string s)
        {
            s = (s ?? "").Trim().ToLowerInvariant().Replace(" ", "");
            if (s.Length == 0)
            {
                return null;
            }
            var unit = s.TrimStart("0123456789".ToCharArray());
            if (!int.TryParse(s.Substring(0, s.Length - unit.Length), out var n) || n <= 0)
            {
                return null;
            }
            switch (unit)
            {
                case "s": return TimeSpan.FromSeconds(n);
                case "": case "m": case "min": return TimeSpan.FromMinutes(n);
                case "h": return TimeSpan.FromHours(n);
                case "j": case "d": return TimeSpan.FromDays(n);
                default: return null;
            }
        }
    }
}

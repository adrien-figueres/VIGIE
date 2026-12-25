using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Principal;
using System.Xml;
using System.Xml.Linq;

namespace Vigie.Core.Sched
{
    /// <summary>
    /// Lecture et écriture du XML d'une tâche (schéma du Planificateur, version 1.2). Aucune chaîne n'est concaténée dans le XML :
    /// tout passe par XElement, qui échappe. Une tâche existante est modifiée en place, élément par élément.
    /// </summary>
    public static class SchedXml
    {
        private static readonly XNamespace Ns = "http://schemas.microsoft.com/windows/2004/02/mit/task";
        private static readonly string[] DayEls = { "Sunday", "Monday", "Tuesday", "Wednesday", "Thursday", "Friday", "Saturday" };
        private static readonly string[] MonthEls = { "January", "February", "March", "April", "May", "June", "July", "August", "September", "October", "November", "December" };

        public const string SystemSid = "S-1-5-18";

        private static SecurityIdentifier _me;
        private static string _meName;
        public static SecurityIdentifier Me { get
        {
            Load();
            return _me;
        } }
        public static string MeName { get
        {
            Load();
            return _meName;
        } }

        private static void Load()
        {
            if (_me != null)
            {
                return;
            }
            using var id = WindowsIdentity.GetCurrent();
            _meName = id.Name;
            _me = id.User;
        }

        private static SecurityIdentifier Sid(string account)
        {
            if (string.IsNullOrWhiteSpace(account))
            {
                return null;
            }
            try
            {
                if (account.StartsWith("S-1-", StringComparison.OrdinalIgnoreCase))
                {
                    return new SecurityIdentifier(account);
                }
                return (SecurityIdentifier)new NTAccount(account).Translate(typeof(SecurityIdentifier));
            }
            catch (Exception ex) when (ex is IdentityNotMappedException || ex is SystemException)
            {
                return null;
            }
        }

        private static bool IsMe(string account) => string.IsNullOrEmpty(account) || Sid(account) == Me;

        private static string AccountName(string account)
        {
            var sid = Sid(account);
            if (sid == null)
            {
                return account;
            }
            if (sid.IsWellKnown(WellKnownSidType.LocalSystemSid))
            {
                return "SYSTEM";
            }
            if (sid.IsWellKnown(WellKnownSidType.LocalServiceSid))
            {
                return "Service local";
            }
            if (sid.IsWellKnown(WellKnownSidType.NetworkServiceSid))
            {
                return "Service réseau";
            }
            try
            {
                return sid.Translate(typeof(NTAccount)).Value;
            }
            catch (SystemException)
            {
                return account;
            }
        }

        // ---------- Lecture ----------

        public static TaskSpec Parse(string xml, string path)
        {
            var t = new TaskSpec { SourceXml = xml };
            var i = path.LastIndexOf('\\');
            t.Folder = i <= 0 ? "\\" : path.Substring(0, i + 1);
            t.Name = path.Substring(i + 1);
            XDocument doc;
            try
            {
                doc = XDocument.Parse(xml);
            }
            catch (XmlException)
            {
                t.TriggersLocked = t.ActionsLocked = t.RunAsLocked = true;
                t.LockedNote = "Définition illisible.";
                return t;
            }
            var root = doc.Root;
            var reg = root.Element(Ns + "RegistrationInfo");
            t.Description = Text(reg, "Description");
            t.Author = Text(reg, "Author");

            var set = root.Element(Ns + "Settings");
            t.Enabled = Bool(set, "Enabled", true);
            t.WakeToRun = Bool(set, "WakeToRun", false);
            t.StartWhenAvailable = Bool(set, "StartWhenAvailable", false);
            t.AcOnly = Bool(set, "DisallowStartIfOnBatteries", true);
            t.StopOnBattery = Bool(set, "StopIfGoingOnBatteries", true);
            t.NetworkOnly = Bool(set, "RunOnlyIfNetworkAvailable", false);
            t.IdleOnly = Bool(set, "RunOnlyIfIdle", false);
            t.Hidden = Bool(set, "Hidden", false);
            var limit = Text(set, "ExecutionTimeLimit");
            t.TimeLimit = limit.Length == 0 ? TimeSpan.FromHours(72) : Dur(limit) is TimeSpan l && l > TimeSpan.Zero ? l : (TimeSpan?)null;

            var notes = new List<string>();
            foreach (var e in root.Element(Ns + "Triggers")?.Elements() ?? Enumerable.Empty<XElement>())
            {
                var tr = ParseTrigger(e);
                if (tr != null)
                {
                    t.Triggers.Add(tr);
                }
                else
                {
                    t.TriggersLocked = true;
                    notes.Add("déclencheur « " + TriggerLabel(e) + " »");
                }
            }

            foreach (var e in root.Element(Ns + "Actions")?.Elements() ?? Enumerable.Empty<XElement>())
            {
                if (e.Name == Ns + "Exec")
                {
                    t.Actions.Add(new ActSpec { Program = Text(e, "Command"), Args = Text(e, "Arguments"), WorkDir = Text(e, "WorkingDirectory") });
                }
                else
                {
                    t.ActionsLocked = true;
                    notes.Add("action « " + e.Name.LocalName + " »");
                }
            }

            ParsePrincipal(root, t);
            if (t.RunAsLocked)
            {
                notes.Add("compte « " + t.RunAsText + " »");
            }
            if (notes.Count > 0)
            {
                t.LockedNote = "Conservé tel quel, modifiable dans la console Windows : " + string.Join(", ", notes) + ".";
            }
            return t;
        }

        private static string TriggerLabel(XElement e)
        {
            switch (e.Name.LocalName)
            {
                case "EventTrigger": return "sur événement";
                case "RegistrationTrigger": return "à la création";
                case "LogonTrigger": return "ouverture de session d'un autre compte";
                case "SessionStateChangeTrigger": return "changement de session";
                case "WnfStateChangeTrigger": return "notification système";
                case "CalendarTrigger": return "calendrier particulier";
                default: return e.Name.LocalName;
            }
        }

        private static TrigSpec ParseTrigger(XElement e)
        {
            var t = new TrigSpec { Enabled = Bool(e, "Enabled", true) };
            if (Date(Text(e, "StartBoundary")) is DateTime start)
            {
                t.Start = start;
            }
            t.End = Date(Text(e, "EndBoundary"));
            t.RandomDelay = Dur(Text(e, "RandomDelay"));
            t.Delay = Dur(Text(e, "Delay"));
            var rep = e.Element(Ns + "Repetition");
            if (rep != null)
            {
                t.Repeat = Dur(Text(rep, "Interval"));
                t.RepeatFor = Dur(Text(rep, "Duration"));
                if (t.RepeatFor == TimeSpan.Zero)
                {
                    t.RepeatFor = null;
                }
            }
            switch (e.Name.LocalName)
            {
                case "TimeTrigger":
                    t.Kind = TrigKind.Once;
                    return t;
                case "BootTrigger":
                    t.Kind = TrigKind.Boot;
                    return t;
                case "IdleTrigger":
                    t.Kind = TrigKind.Idle;
                    return t;
                case "LogonTrigger":
                    var who = Text(e, "UserId");
                    if (who.Length == 0 || !IsMe(who))
                    {
                        return null;
                    }
                    t.Kind = TrigKind.Logon;
                    return t;
                case "SessionStateChangeTrigger":
                    var state = Text(e, "StateChange");
                    if (!IsMe(Text(e, "UserId")) || Text(e, "UserId").Length == 0)
                    {
                        return null;
                    }
                    if (state == "SessionLock")
                    {
                        t.Kind = TrigKind.Lock;
                    }
                    else if (state == "SessionUnlock")
                    {
                        t.Kind = TrigKind.Unlock;
                    }
                    else
                    {
                        return null;
                    }
                    return t;
                case "CalendarTrigger":
                    if (e.Element(Ns + "ScheduleByDay") is XElement d)
                    {
                        t.Kind = TrigKind.Daily;
                        t.Every = Int(d, "DaysInterval", 1);
                        return t;
                    }
                    if (e.Element(Ns + "ScheduleByWeek") is XElement w)
                    {
                        t.Kind = TrigKind.Weekly;
                        t.Every = Int(w, "WeeksInterval", 1);
                        t.Days = 0;
                        var dow = w.Element(Ns + "DaysOfWeek");
                        for (var i = 0; i < 7; i++)
                        {
                            if (dow?.Element(Ns + DayEls[i]) != null)
                            {
                                t.Days |= 1 << i;
                            }
                        }
                        return t;
                    }
                    if (e.Element(Ns + "ScheduleByMonth") is XElement m)
                    {
                        var months = m.Element(Ns + "Months");
                        if (months != null && MonthEls.Any(x => months.Element(Ns + x) == null))
                        {
                            return null;
                        }
                        t.Kind = TrigKind.Monthly;
                        t.MonthDays = 0;
                        foreach (var day in m.Element(Ns + "DaysOfMonth")?.Elements(Ns + "Day") ?? Enumerable.Empty<XElement>())
                        {
                            if (day.Value.Trim() == "Last")
                            {
                                t.LastDay = true;
                            }
                            else if (int.TryParse(day.Value, out var n) && n >= 1 && n <= 31)
                            {
                                t.MonthDays |= 1 << (n - 1);
                            }
                        }
                        return t;
                    }
                    return null;
                default: return null;
            }
        }

        private static void ParsePrincipal(XElement root, TaskSpec t)
        {
            var p = root.Element(Ns + "Principals")?.Element(Ns + "Principal");
            var user = Text(p, "UserId");
            var group = Text(p, "GroupId");
            var logon = Text(p, "LogonType");
            var high = Text(p, "RunLevel") == "HighestAvailable";
            if (group.Length > 0)
            {
                t.RunAsLocked = true;
                t.RunAsText = "groupe " + AccountName(group);
                return;
            }
            var sid = Sid(user);
            if (sid != null && sid.IsWellKnown(WellKnownSidType.LocalSystemSid))
            {
                t.RunAs = RunAs.System;
                t.RunAsText = "SYSTEM";
                return;
            }
            if (logon == "Password" || logon == "InteractiveTokenOrPassword")
            {
                t.NeedsPassword = t.RunAsLocked = true;
                t.RunAsText = AccountName(user) + ", mot de passe mémorisé";
                return;
            }
            if (sid != null && (sid.IsWellKnown(WellKnownSidType.LocalServiceSid) || sid.IsWellKnown(WellKnownSidType.NetworkServiceSid)) || !IsMe(user))
            {
                t.RunAsLocked = true;
                t.RunAsText = AccountName(user);
                return;
            }
            t.RunAs = logon == "S4U" ? RunAs.UserNoSession : high ? RunAs.UserElevated : RunAs.User;
            t.RunAsText = RunAsLabel(t.RunAs);
        }

        public static string RunAsLabel(RunAs r) => r switch
        {
            RunAs.User => "Mon compte, session ouverte",
            RunAs.UserElevated => "Mon compte, privilèges élevés",
            RunAs.UserNoSession => "Mon compte, même sans session (sans réseau)",
            _ => "SYSTEM"
        };

        // ---------- Écriture ----------

        public static string Build(TaskSpec t)
        {
            var doc = new XDocument(new XElement(Ns + "Task", new XAttribute("version", "1.2"),
                new XElement(Ns + "RegistrationInfo"), new XElement(Ns + "Triggers"), new XElement(Ns + "Principals"),
                new XElement(Ns + "Settings",
                    new XElement(Ns + "MultipleInstancesPolicy", "IgnoreNew"),
                    new XElement(Ns + "AllowStartOnDemand", "true"),
                    new XElement(Ns + "AllowHardTerminate", "true")),
                new XElement(Ns + "Actions")));
            return Apply(doc, t);
        }

        /// <summary>Le XML à enregistrer : l'original modifié pour une tâche existante, un document neuf sinon.</summary>
        public static string Render(TaskSpec t) => t.SourceXml == null ? Build(t) : Apply(XDocument.Parse(t.SourceXml), t);

        private static string Apply(XDocument doc, TaskSpec t)
        {
            var root = doc.Root;
            if (!decimal.TryParse((string)root.Attribute("version") ?? "", NumberStyles.Number, CultureInfo.InvariantCulture, out var v) || v < 1.2m)
            {
                root.SetAttributeValue("version", "1.2");
            }

            var reg = Child(root, "RegistrationInfo", true);
            Put(reg, "Description", t.Description.Trim().Length > 0 ? t.Description.Trim() : null);
            if (t.IsNew)
            {
                Put(reg, "Author", MeName);
                Put(reg, "Date", DateTime.Now.ToString("s", CultureInfo.InvariantCulture));
            }

            if (!t.TriggersLocked)
            {
                var trs = Child(root, "Triggers", false);
                trs.RemoveNodes();
                foreach (var tr in t.Triggers)
                {
                    trs.Add(Trigger(tr));
                }
            }

            var principal = Child(Child(root, "Principals", false), "Principal", false);
            var id = (string)principal.Attribute("id") ?? "Author";
            principal.SetAttributeValue("id", id);
            if (!t.RunAsLocked)
            {
                principal.RemoveNodes();
                if (t.RunAs == RunAs.System)
                {
                    principal.Add(new XElement(Ns + "UserId", SystemSid), new XElement(Ns + "RunLevel", "HighestAvailable"));
                }
                else
                {
                    principal.Add(new XElement(Ns + "UserId", MeName),
                        new XElement(Ns + "LogonType", t.RunAs == RunAs.UserNoSession ? "S4U" : "InteractiveToken"),
                        new XElement(Ns + "RunLevel", t.RunAs == RunAs.UserElevated ? "HighestAvailable" : "LeastPrivilege"));
                }
            }

            var set = Child(root, "Settings", false);
            Put(set, "Enabled", B(t.Enabled));
            Put(set, "WakeToRun", B(t.WakeToRun));
            Put(set, "StartWhenAvailable", B(t.StartWhenAvailable));
            Put(set, "DisallowStartIfOnBatteries", B(t.AcOnly));
            Put(set, "StopIfGoingOnBatteries", B(t.StopOnBattery));
            Put(set, "RunOnlyIfNetworkAvailable", B(t.NetworkOnly));
            Put(set, "RunOnlyIfIdle", B(t.IdleOnly));
            Put(set, "Hidden", B(t.Hidden));
            Put(set, "ExecutionTimeLimit", t.TimeLimit.HasValue ? XmlConvert.ToString(t.TimeLimit.Value) : "PT0S");

            var acts = Child(root, "Actions", false);
            acts.SetAttributeValue("Context", id);
            if (!t.ActionsLocked)
            {
                acts.RemoveNodes();
                foreach (var a in t.Actions)
                {
                    var x = new XElement(Ns + "Exec", new XElement(Ns + "Command", a.Program.Trim()));
                    if (a.Args.Trim().Length > 0)
                    {
                        x.Add(new XElement(Ns + "Arguments", a.Args.Trim()));
                    }
                    if (a.WorkDir.Trim().Length > 0)
                    {
                        x.Add(new XElement(Ns + "WorkingDirectory", a.WorkDir.Trim()));
                    }
                    acts.Add(x);
                }
            }
            return doc.ToString();
        }

        private static XElement Trigger(TrigSpec t)
        {
            XElement x;
            switch (t.Kind)
            {
                case TrigKind.Once:
                    x = new XElement(Ns + "TimeTrigger");
                    break;
                case TrigKind.Boot:
                    x = new XElement(Ns + "BootTrigger");
                    break;
                case TrigKind.Idle:
                    x = new XElement(Ns + "IdleTrigger");
                    break;
                case TrigKind.Logon:
                    x = new XElement(Ns + "LogonTrigger");
                    break;
                case TrigKind.Lock:
                case TrigKind.Unlock:
                    x = new XElement(Ns + "SessionStateChangeTrigger");
                    break;
                default:
                    x = new XElement(Ns + "CalendarTrigger");
                    break;
            }
            if (t.Repeat.HasValue)
            {
                x.Add(new XElement(Ns + "Repetition",
                    new XElement(Ns + "Interval", XmlConvert.ToString(t.Repeat.Value)),
                    t.RepeatFor.HasValue ? new XElement(Ns + "Duration", XmlConvert.ToString(t.RepeatFor.Value)) : null,
                    new XElement(Ns + "StopAtDurationEnd", "false")));
            }
            if (t.Timed)
            {
                x.Add(new XElement(Ns + "StartBoundary", t.Start.ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture)));
                if (t.End.HasValue)
                {
                    x.Add(new XElement(Ns + "EndBoundary", t.End.Value.ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture)));
                }
            }
            x.Add(new XElement(Ns + "Enabled", B(t.Enabled)));
            if (t.Timed && t.RandomDelay.HasValue)
            {
                x.Add(new XElement(Ns + "RandomDelay", XmlConvert.ToString(t.RandomDelay.Value)));
            }
            switch (t.Kind)
            {
                case TrigKind.Daily:
                    x.Add(new XElement(Ns + "ScheduleByDay", new XElement(Ns + "DaysInterval", Math.Max(1, t.Every))));
                    break;
                case TrigKind.Weekly:
                    x.Add(new XElement(Ns + "ScheduleByWeek",
                        new XElement(Ns + "DaysOfWeek", Enumerable.Range(0, 7).Where(i => (t.Days & (1 << i)) != 0).Select(i => new XElement(Ns + DayEls[i]))),
                        new XElement(Ns + "WeeksInterval", Math.Max(1, t.Every))));
                    break;
                case TrigKind.Monthly:
                    var days = Enumerable.Range(0, 31).Where(i => (t.MonthDays & (1 << i)) != 0).Select(i => new XElement(Ns + "Day", i + 1)).ToList();
                    if (t.LastDay)
                    {
                        days.Add(new XElement(Ns + "Day", "Last"));
                    }
                    x.Add(new XElement(Ns + "ScheduleByMonth", new XElement(Ns + "DaysOfMonth", days), new XElement(Ns + "Months", MonthEls.Select(m => new XElement(Ns + m)))));
                    break;
                case TrigKind.Logon:
                    x.Add(new XElement(Ns + "UserId", MeName));
                    break;
                case TrigKind.Lock:
                case TrigKind.Unlock:
                    x.Add(new XElement(Ns + "UserId", MeName), new XElement(Ns + "StateChange", t.Kind == TrigKind.Lock ? "SessionLock" : "SessionUnlock"));
                    break;
            }
            if ((t.Kind == TrigKind.Logon || t.Kind == TrigKind.Boot || t.Kind == TrigKind.Lock || t.Kind == TrigKind.Unlock) && t.Delay.HasValue)
            {
                x.Add(new XElement(Ns + "Delay", XmlConvert.ToString(t.Delay.Value)));
            }
            return x;
        }

        /// <summary>Compte et type d'ouverture à passer à RegisterTask, relus dans le XML final.</summary>
        public static (string user, int logon) Logon(string xml)
        {
            var p = XDocument.Parse(xml).Root.Element(Ns + "Principals")?.Element(Ns + "Principal");
            var user = Text(p, "UserId");
            var group = Text(p, "GroupId");
            if (group.Length > 0)
            {
                return (group, 4);
            }
            var sid = Sid(user);
            if (sid != null && (sid.IsWellKnown(WellKnownSidType.LocalSystemSid) || sid.IsWellKnown(WellKnownSidType.LocalServiceSid) || sid.IsWellKnown(WellKnownSidType.NetworkServiceSid)))
            {
                return (user, 5);
            }
            switch (Text(p, "LogonType"))
            {
                case "S4U": return (user.Length > 0 ? user : null, 2);
                case "Password": return (user, 1);
                default: return (user.Length > 0 ? user : null, 3);
            }
        }

        // ---------- Outils ----------

        private static XElement Child(XElement parent, string name, bool first)
        {
            var e = parent.Element(Ns + name);
            if (e != null)
            {
                return e;
            }
            e = new XElement(Ns + name);
            if (first)
            {
                parent.AddFirst(e);
            }
            else
            {
                parent.Add(e);
            }
            return e;
        }

        private static void Put(XElement parent, string name, string value)
        {
            var e = parent.Element(Ns + name);
            if (value == null)
            {
                e?.Remove();
                return;
            }
            if (e == null)
            {
                parent.Add(new XElement(Ns + name, value));
            }
            else
            {
                e.Value = value;
            }
        }

        private static string B(bool b) => b ? "true" : "false";
        private static string Text(XElement e, string name) => e?.Element(Ns + name)?.Value.Trim() ?? "";
        private static bool Bool(XElement e, string name, bool def)
        {
            var s = Text(e, name);
            return s.Length == 0 ? def : s == "true" || s == "1";
        }
        private static int Int(XElement e, string name, int def) => int.TryParse(Text(e, name), out var n) && n > 0 ? n : def;

        private static TimeSpan? Dur(string s)
        {
            if (string.IsNullOrEmpty(s))
            {
                return null;
            }
            try
            {
                return XmlConvert.ToTimeSpan(s);
            }
            catch (FormatException)
            {
                return null;
            }
        }

        private static DateTime? Date(string s)
        {
            if (string.IsNullOrEmpty(s))
            {
                return null;
            }
            if (!DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var d))
            {
                return null;
            }
            return d.Kind == DateTimeKind.Utc ? d.ToLocalTime() : d;
        }
    }
}

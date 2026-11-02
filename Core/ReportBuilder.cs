using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Microsoft.Win32;

namespace Vigie.Core
{
    public sealed class ReportOptions
    {
        public string Technician = "", Client = "", Ticket = "", Notes = "";
        public bool Machine = true, Health = true, Triage = true, Security = true, Actions = true, Software;
    }

    /// <summary>Tableau d'une section. Lignes en texte brut : l'échappement se fait à la sortie HTML, une seule fois.</summary>
    public sealed class ReportTable
    {
        public string Title;
        public string[] Head;
        public List<string[]> Rows = new List<string[]>();
    }

    public sealed class ReportSection
    {
        public string Title;
        public string Intro;
        public List<KeyValuePair<string, string>> Facts = new List<KeyValuePair<string, string>>();
        public List<ReportTable> Tables = new List<ReportTable>();
        public void Fact(string k, string v) { if (!string.IsNullOrWhiteSpace(v)) Facts.Add(new KeyValuePair<string, string>(k, v)); }
    }

    public sealed class ReportDoc
    {
        public ReportOptions Options;
        public DateTime Time = DateTime.Now;
        public string Host = Environment.MachineName;
        public List<ReportSection> Sections = new List<ReportSection>();
    }

    /// <summary>
    /// Fiche d'intervention : un seul contenu structuré, rendu en aperçu WPF et en HTML autonome.
    /// Ce fichier ne doit jamais contenir de secret : voir <see cref="Scrub"/>.
    /// </summary>
    public static class ReportBuilder
    {
        private const int OutputLimit = 1200;
        private const string Hidden = "[masqué par Vigie]";

        // Sorties jamais reprises, quel qu'en soit le contenu.
        private static readonly string[] SecretActions = { "bitlocker-key", "oem-key" };

        private static readonly Regex[] SecretPatterns =
        {
            new Regex(@"\b\d{6}(?:-\d{6}){7}\b", RegexOptions.Compiled),                         // Clé de récupération BitLocker
            new Regex(@"\b[A-Z0-9]{5}(?:-[A-Z0-9]{5}){4}\b", RegexOptions.Compiled),             // Clé de produit
            new Regex(@"(?im)^(.*(?:mot de passe|password|contenu de la clé|key content|token|secret)\s*:\s*).+$", RegexOptions.Compiled)
        };

        public static async Task<ReportDoc> Build(ReportOptions o)
        {
            return await Task.Run(() =>
            {
                var d = new ReportDoc { Options = o };
                if (o.Machine) d.Sections.Add(MachineSection());
                if (o.Health) d.Sections.Add(HealthSection());
                if (o.Triage) d.Sections.Add(TriageSection());
                if (o.Security) d.Sections.Add(SecuritySection());
                if (o.Actions) d.Sections.Add(ActionsSection(o));
                if (o.Software) d.Sections.Add(SoftwareSection());
                return d;
            }).ConfigureAwait(false);
        }

        // ---------- Masquage ----------

        /// <summary>Retire tout ce qui ressemble à un secret. Dernier rempart, en plus du filtrage par action.</summary>
        public static string Scrub(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            s = SecretPatterns[0].Replace(s, Hidden);
            s = SecretPatterns[1].Replace(s, Hidden);
            return SecretPatterns[2].Replace(s, m => m.Groups[1].Value + Hidden);
        }

        public static bool IsSecretAction(string title) => SecretActions.Any(id => string.Equals(ActionRunner.Find(id)?.Title, title, StringComparison.OrdinalIgnoreCase));

        private static string Trunc(string s)
        {
            s = (s ?? "").Trim();
            return s.Length <= OutputLimit ? s : s.Substring(0, OutputLimit) + "\n… sortie tronquée (" + s.Length + " caractères au total)";
        }

        // ---------- Sections ----------

        private static ReportSection MachineSection()
        {
            var s = new ReportSection { Title = "Machine" };
            var m = Health.Machine;
            s.Fact("Nom", m.Host);
            s.Fact("Système", m.Os + (m.Build.Length > 0 ? " (build " + m.Build + ")" : ""));
            s.Fact("Modèle", m.Model);
            s.Fact("Numéro de série", m.Serial);
            s.Fact("BIOS", m.Bios);
            s.Fact("Processeur", m.Cpu + (m.Cores > 0 ? " (" + m.Cores + " threads)" : ""));
            s.Fact("Graphique", m.Gpu);
            s.Fact("Domaine", m.Domain);
            s.Fact("Session", m.User);
            s.Fact("Allumé depuis", Fmt.Span(Telemetry.Uptime));
            if (m.Installed.HasValue) s.Fact("Installé le", m.Installed.Value.ToString("dd/MM/yyyy"));

            try
            {
                var ram = new ReportTable { Title = "Mémoire vive", Head = new[] { "Emplacement", "Capacité", "Fréquence", "Fabricant", "Référence" } };
                long total = 0;
                foreach (var o in Vigie.Core.Health.Query("SELECT DeviceLocator,Capacity,ConfiguredClockSpeed,Manufacturer,PartNumber FROM Win32_PhysicalMemory"))
                {
                    var cap = Convert.ToInt64(o["Capacity"] ?? 0);
                    total += cap;
                    ram.Rows.Add(new[] { o["DeviceLocator"]?.ToString() ?? "", Fmt.Size(cap), o["ConfiguredClockSpeed"] + " MHz", (o["Manufacturer"]?.ToString() ?? "").Trim(), (o["PartNumber"]?.ToString() ?? "").Trim() });
                }
                if (total > 0) s.Fact("Mémoire", Fmt.Size(total));
                if (ram.Rows.Count > 0) s.Tables.Add(ram);
            }
            catch { }

            try
            {
                var dt = new ReportTable { Title = "Volumes", Head = new[] { "Lecteur", "Nom", "Format", "Taille", "Libre", "% libre" } };
                foreach (var d in DriveInfo.GetDrives().Where(x => x.IsReady && x.DriveType == DriveType.Fixed))
                    dt.Rows.Add(new[] { d.Name.TrimEnd('\\'), d.VolumeLabel, d.DriveFormat, Fmt.Size(d.TotalSize), Fmt.Size(d.AvailableFreeSpace), Fmt.Pct((double)d.AvailableFreeSpace / d.TotalSize) });
                if (dt.Rows.Count > 0) s.Tables.Add(dt);

                var pd = new ReportTable { Title = "Disques physiques", Head = new[] { "Modèle", "Type", "Taille", "État" } };
                foreach (var o in Vigie.Core.Health.Query("SELECT FriendlyName,MediaType,Size,HealthStatus FROM MSFT_PhysicalDisk", @"root\Microsoft\Windows\Storage"))
                {
                    var t = Convert.ToInt32(o["MediaType"] ?? 0);
                    var h = Convert.ToInt32(o["HealthStatus"] ?? 5);
                    pd.Rows.Add(new[] { o["FriendlyName"]?.ToString() ?? "", t == 4 ? "SSD" : t == 3 ? "Disque dur" : "Non indiqué", Fmt.Size(Convert.ToDouble(o["Size"] ?? 0)), h == 0 ? "Sain" : h == 1 ? "Avertissement" : h == 2 ? "Défaillant" : "Inconnu" });
                }
                if (pd.Rows.Count > 0) s.Tables.Add(pd);
            }
            catch { }

            try
            {
                var net = new ReportTable { Title = "Réseau", Head = new[] { "Carte", "Type", "Adresse IPv4", "Passerelle", "DNS" } };
                foreach (var n in NetworkInterface.GetAllNetworkInterfaces().Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback && n.NetworkInterfaceType != NetworkInterfaceType.Tunnel))
                {
                    var p = n.GetIPProperties();
                    net.Rows.Add(new[]
                    {
                        n.Name, n.NetworkInterfaceType.ToString(),
                        string.Join(", ", p.UnicastAddresses.Where(a => a.Address.AddressFamily == AddressFamily.InterNetwork).Select(a => a.Address.ToString())),
                        string.Join(", ", p.GatewayAddresses.Where(a => a.Address.AddressFamily == AddressFamily.InterNetwork).Select(a => a.Address.ToString())),
                        string.Join(", ", p.DnsAddresses.Where(a => a.AddressFamily == AddressFamily.InterNetwork).Select(a => a.ToString()))
                    });
                }
                if (net.Rows.Count > 0) s.Tables.Add(net);
            }
            catch { }
            return s;
        }

        private static ReportSection HealthSection()
        {
            var s = new ReportSection { Title = "Santé et signaux" };
            if (!Health.Ready) { s.Intro = "Le tour de garde n'était pas terminé au moment de la génération."; return s; }
            s.Fact("Score de santé", Health.Score + " / 100");
            s.Fact("Erreurs système sur 24 h", Health.RecentErrors.ToString());
            if (Health.Signals.Count == 0) { s.Intro = "Aucun signal : disques, pilotes, journaux et protection étaient corrects."; return s; }
            var t = new ReportTable { Head = new[] { "Niveau", "Signal", "Détail" } };
            foreach (var x in Health.Signals)
                t.Rows.Add(new[] { x.Level == SignalLevel.Bad ? "Problème" : x.Level == SignalLevel.Warn ? "Attention" : "OK", x.Title, x.Detail });
            s.Tables.Add(t);
            return s;
        }

        private static ReportSection TriageSection()
        {
            var s = new ReportSection { Title = "Diagnostics effectués" };
            var h = Runbooks.Snapshot();
            if (h.Count == 0) { s.Intro = "Aucun diagnostic lancé pendant cette session."; return s; }
            foreach (var r in h)
            {
                var t = new ReportTable
                {
                    Title = r.Title + " · " + r.Started.ToString("dd/MM/yyyy HH:mm") + " · " + r.Verdict + (r.Cause != null ? " " + r.Cause : ""),
                    Head = new[] { "Contrôle", "Statut", "Constat" }
                };
                foreach (var c in r.Steps) t.Rows.Add(new[] { c.Title, Runbooks.StatusLabel(c.Status), Scrub(c.Finding) });
                s.Tables.Add(t);
            }
            s.Intro = "Les causes sont des hypothèses déduites des mesures, pas des certitudes.";
            return s;
        }

        private static ReportSection SecuritySection()
        {
            var s = new ReportSection { Title = "Audit de sécurité" };
            var a = SecurityAudit.Last;
            if (a == null) { s.Intro = "L'audit n'a pas été lancé pendant cette session."; return s; }
            s.Fact("Score", a.Score < 0 ? "Non calculé" : a.Score + " / 100");
            s.Fact("Date", a.Time.ToString("dd/MM/yyyy HH:mm"));
            s.Fact("Mode", a.Elevated ? "Administrateur" : "Sans élévation, " + a.NeedAdmin + " contrôle(s) non vérifiables exclus du score");
            s.Fact("Répartition", a.Ok + " conformes, " + a.Warn + " à revoir, " + a.Bad + " en défaut");
            var t = new ReportTable { Title = "Points à traiter", Head = new[] { "Domaine", "Contrôle", "Statut", "Constat" } };
            foreach (var i in a.Items.Where(x => x.Status == AuditStatus.Bad || x.Status == AuditStatus.Warn || x.Status == AuditStatus.NeedsAdmin).OrderBy(x => x.Status == AuditStatus.Bad ? 0 : x.Status == AuditStatus.Warn ? 1 : 2))
                t.Rows.Add(new[] { i.Group, i.Title, i.StatusLabel, Scrub(i.Finding) });
            if (t.Rows.Count > 0) s.Tables.Add(t);
            return s;
        }

        private static ReportSection ActionsSection(ReportOptions o)
        {
            var s = new ReportSection { Title = "Actions réalisées", Intro = "Issues de la Boîte noire. Sorties tronquées ; clés et secrets masqués." };
            var list = new List<JournalEntry>();
            RunOnUi(() => list.AddRange(Journal.Entries.Reverse()));
            // Les diagnostics ont leur propre section : inutile de les répéter ici.
            if (o.Triage) list = list.Where(e => !e.Title.StartsWith("Diagnostic : ", StringComparison.Ordinal)).ToList();
            if (list.Count == 0) { s.Intro = "Aucune action enregistrée pendant cette session."; return s; }

            var t = new ReportTable { Head = new[] { "Heure", "Action", "Résultat", "Sortie" } };
            foreach (var e in list)
            {
                var secret = IsSecretAction(e.Title);
                var output = secret ? "Sortie non reprise : elle contient une clé." : Trunc(Scrub(e.Output));
                t.Rows.Add(new[] { e.Time.ToString("HH:mm:ss"), Scrub(e.Title), LevelText(e.Level), output });
            }
            s.Tables.Add(t);
            return s;
        }

        private static void RunOnUi(Action a)
        {
            var d = System.Windows.Application.Current?.Dispatcher;
            if (d == null || d.CheckAccess()) a();
            else d.Invoke(a);
        }

        private static string LevelText(JournalLevel l) => l switch
        {
            JournalLevel.Success => "Réussi",
            JournalLevel.Error => "Échec",
            JournalLevel.Warning => "Attention",
            JournalLevel.Running => "En cours",
            _ => "Info"
        };

        private static ReportSection SoftwareSection()
        {
            var s = new ReportSection { Title = "Logiciels installés" };
            var seen = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);
            void Read(RegistryKey hive, string path)
            {
                using var k = hive.OpenSubKey(path);
                if (k == null) return;
                foreach (var n in k.GetSubKeyNames())
                    using (var a = k.OpenSubKey(n))
                    {
                        var name = a?.GetValue("DisplayName")?.ToString();
                        if (string.IsNullOrWhiteSpace(name) || a.GetValue("SystemComponent") is int c && c == 1) continue;
                        seen[name] = new[] { name, a.GetValue("DisplayVersion")?.ToString() ?? "", a.GetValue("Publisher")?.ToString() ?? "" };
                    }
            }
            try
            {
                Read(Registry.LocalMachine, @"Software\Microsoft\Windows\CurrentVersion\Uninstall");
                Read(Registry.LocalMachine, @"Software\Wow6432Node\Microsoft\Windows\CurrentVersion\Uninstall");
                Read(Registry.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Uninstall");
            }
            catch { }
            var t = new ReportTable { Head = new[] { "Nom", "Version", "Éditeur" } };
            t.Rows.AddRange(seen.Values.OrderBy(v => v[0], StringComparer.CurrentCultureIgnoreCase));
            s.Intro = t.Rows.Count + " logiciel(s) recensé(s).";
            s.Tables.Add(t);
            return s;
        }

        // ---------- HTML ----------

        private static string E(string s) => WebUtility.HtmlEncode(s ?? "");

        private const string Css = """
            :root{--ink:#172130;--dim:#5c6778;--line:#dfe4ea;--soft:#f3f5f8;--accent:#2558e8}
            *{box-sizing:border-box}
            body{margin:0;background:#eef1f5;color:var(--ink);font:14px/1.5 "Segoe UI",system-ui,Arial,sans-serif}
            .page{max-width:900px;margin:24px auto;background:#fff;padding:44px 52px;border-radius:10px;box-shadow:0 2px 16px rgba(20,30,50,.08)}
            header{display:flex;justify-content:space-between;align-items:flex-end;gap:24px;border-bottom:3px solid var(--accent);padding-bottom:16px;margin-bottom:22px}
            h1{margin:0;font-size:26px;letter-spacing:-.01em}
            .sub{color:var(--dim)}
            .stamp{text-align:right;color:var(--dim);font-size:12.5px;white-space:nowrap}
            .meta{display:grid;grid-template-columns:repeat(3,1fr);gap:10px;margin-bottom:22px}
            .meta div{background:var(--soft);border-radius:8px;padding:9px 12px}
            .k{display:block;font-size:10.5px;font-weight:600;letter-spacing:.05em;text-transform:uppercase;color:var(--dim)}
            .notes{border-left:3px solid var(--accent);background:var(--soft);padding:10px 14px;margin-bottom:22px;white-space:pre-wrap}
            h2{font-size:17px;margin:28px 0 8px;padding-bottom:4px;border-bottom:1px solid var(--line)}
            h3{font-size:13.5px;margin:16px 0 6px}
            p{margin:6px 0 10px}
            dl{display:grid;grid-template-columns:190px 1fr;gap:3px 14px;margin:8px 0 12px}
            dt{color:var(--dim)}
            dd{margin:0}
            table{width:100%;border-collapse:collapse;margin:6px 0 14px;font-size:12.5px;table-layout:auto}
            th{text-align:left;background:var(--soft);font-weight:600;padding:6px 8px;border-bottom:1px solid var(--line)}
            td{padding:6px 8px;border-bottom:1px solid var(--line);vertical-align:top;word-break:break-word}
            td.out{font-family:Consolas,monospace;font-size:11px;white-space:pre-wrap;color:#3a4556}
            .b{display:inline-block;padding:0 7px;border-radius:9px;font-size:11.5px;font-weight:600;white-space:nowrap}
            .bad{background:#fde7ea;color:#b4213b}.warn{background:#fdf2dc;color:#8a5a10}.good{background:#dff5ec;color:#0a7a54}.na{background:#eceff3;color:#55617a}
            footer{margin-top:30px;padding-top:10px;border-top:1px solid var(--line);color:var(--dim);font-size:11.5px}
            @media print{body{background:#fff}.page{box-shadow:none;margin:0;max-width:none;padding:0;border-radius:0}h2{break-after:avoid}tr{break-inside:avoid}@page{margin:16mm}}
            @media (max-width:640px){.page{padding:22px 16px;margin:0}.meta{grid-template-columns:1fr}dl{grid-template-columns:1fr}header{display:block}.stamp{text-align:left;margin-top:8px}}
            """;

        public static string BadgeClass(string v) => v switch
        {
            "Problème" or "En défaut" or "Échec" => "bad",
            "Attention" or "À revoir" => "warn",
            "OK" or "Conforme" or "Réussi" => "good",
            "Indisponible" or "Non testé" or "Non vérifiable sans élévation" or "Info" or "En cours" => "na",
            _ => null
        };

        public static string ToHtml(ReportDoc d)
        {
            var o = d.Options;
            var b = new StringBuilder();
            b.Append("<!doctype html><html lang=\"fr\"><head><meta charset=\"utf-8\"><meta name=\"viewport\" content=\"width=device-width,initial-scale=1\">");
            b.Append("<meta http-equiv=\"Content-Security-Policy\" content=\"default-src 'none'; style-src 'unsafe-inline'\">");
            b.Append("<title>").Append(E("Fiche d'intervention " + d.Host)).Append("</title><style>").Append(Css).Append("</style></head><body><div class=\"page\">");
            b.Append("<header><div><h1>Fiche d'intervention</h1><div class=\"sub\">").Append(E(d.Host)).Append("</div></div>");
            b.Append("<div class=\"stamp\">").Append(E(d.Time.ToString("dd/MM/yyyy HH:mm"))).Append("<br>Généré par Vigie, application créée par Adrien FIGUERES</div></header>");

            var meta = new[] { ("Technicien", o.Technician), ("Client ou service", o.Client), ("N° de ticket", o.Ticket) }.Where(x => !string.IsNullOrWhiteSpace(x.Item2)).ToList();
            if (meta.Count > 0)
            {
                b.Append("<div class=\"meta\">");
                foreach (var (k, v) in meta) b.Append("<div><span class=\"k\">").Append(E(k)).Append("</span>").Append(E(v)).Append("</div>");
                b.Append("</div>");
            }
            if (!string.IsNullOrWhiteSpace(o.Notes)) b.Append("<div class=\"notes\"><span class=\"k\">Observations</span>").Append(E(o.Notes.Trim())).Append("</div>");

            foreach (var s in d.Sections)
            {
                b.Append("<h2>").Append(E(s.Title)).Append("</h2>");
                if (!string.IsNullOrEmpty(s.Intro)) b.Append("<p class=\"sub\">").Append(E(s.Intro)).Append("</p>");
                if (s.Facts.Count > 0)
                {
                    b.Append("<dl>");
                    foreach (var f in s.Facts) b.Append("<dt>").Append(E(f.Key)).Append("</dt><dd>").Append(E(f.Value)).Append("</dd>");
                    b.Append("</dl>");
                }
                foreach (var t in s.Tables) Table(b, t);
            }
            b.Append("<footer>Fiche générée sur le poste diagnostiqué. Les causes indiquées sont probables, non certaines. Les clés et secrets sont exclus de ce document.</footer>");
            b.Append("</div></body></html>");
            return b.ToString();
        }

        private static void Table(StringBuilder b, ReportTable t)
        {
            if (!string.IsNullOrEmpty(t.Title)) b.Append("<h3>").Append(E(t.Title)).Append("</h3>");
            b.Append("<table><thead><tr>");
            foreach (var h in t.Head) b.Append("<th>").Append(E(h)).Append("</th>");
            b.Append("</tr></thead><tbody>");
            var outCol = Array.IndexOf(t.Head, "Sortie");
            foreach (var r in t.Rows)
            {
                b.Append("<tr>");
                for (var i = 0; i < r.Length; i++)
                {
                    var badge = BadgeClass(r[i]);
                    if (badge != null) b.Append("<td><span class=\"b ").Append(badge).Append("\">").Append(E(r[i])).Append("</span></td>");
                    else b.Append(i == outCol ? "<td class=\"out\">" : "<td>").Append(E(r[i])).Append("</td>");
                }
                b.Append("</tr>");
            }
            b.Append("</tbody></table>");
        }

        public static string SuggestedName(ReportDoc d)
        {
            var host = new string(d.Host.Where(c => char.IsLetterOrDigit(c) || c == '-').ToArray());
            return "Intervention-" + host + "-" + d.Time.ToString("yyyyMMdd-HHmm") + ".html";
        }
    }
}

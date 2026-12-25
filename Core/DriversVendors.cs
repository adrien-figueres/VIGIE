using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;

namespace Vigie.Core
{
    public sealed class ManufacturerException : Exception
    {
        public ManufacturerException(string message, Exception inner = null) : base(message, inner) { }
    }

    public sealed class AmdRelease
    {
        public AmdRelease(DriverVersion version, bool isRecommended, DateTime? date, string size)
        {
            Version = version;
            IsRecommended = isRecommended;
            Date = date;
            Size = size;
        }

        public DriverVersion Version { get; }
        public bool IsRecommended { get; }
        public DateTime? Date { get; }
        public string Size { get; }
    }

    /// <summary>
    /// Lecture de la page officielle d'un produit AMD. Comme pour le Catalogue, une page
    /// sans les marqueurs attendus lève une exception : elle ne doit jamais se lire « à jour ».
    /// </summary>
    public static class AmdPageParser
    {
        private const string ArticleMarker = "driver-download-details";

        private static readonly Regex RevisionPattern = new Regex(@"Adrenalin\s+(?<version>\d+\.\d+\.\d+)[^<(]*\((?<kind>Optional|Recommended)\)", RegexOptions.IgnoreCase);
        private static readonly Regex SizePattern = new Regex(@"File Size</strong>\s*<p>\s*(?<size>[^<]+?)\s*</p>", RegexOptions.IgnoreCase);
        private static readonly Regex DatePattern = new Regex(@"Release Date</strong>\s*<p>\s*(?<date>\d{4}-\d{2}-\d{2})\s*</p>", RegexOptions.IgnoreCase);

        public static List<AmdRelease> ParseReleases(string html)
        {
            var releases = new Dictionary<string, AmdRelease>();

            // La page répète ses blocs par version de Windows : un même paquet n'est retenu qu'une fois.
            foreach (var article in html.Split(new[] { ArticleMarker }, StringSplitOptions.None).Skip(1))
            {
                var revision = RevisionPattern.Match(article);
                var version = revision.Success ? DriverVersion.TryParse(revision.Groups["version"].Value) : null;
                if (version == null || releases.ContainsKey(version.Text))
                {
                    continue;
                }

                releases[version.Text] = new AmdRelease(
                    version,
                    revision.Groups["kind"].Value.Equals("Recommended", StringComparison.OrdinalIgnoreCase),
                    ParseDate(DatePattern.Match(article).Groups["date"].Value),
                    SizePattern.Match(article).Groups["size"].Value);
            }

            if (releases.Count == 0)
            {
                throw new ManufacturerException("Page AMD non reconnue : aucune version d'Adrenalin trouvée.");
            }
            return releases.Values.OrderByDescending(r => r.Version).ToList();
        }

        private static DateTime? ParseDate(string value) =>
            DateTime.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) ? date : (DateTime?)null;
    }

    /// <summary>
    /// Compare les cartes Radeon à la page officielle d'AMD. La comparaison porte sur la version d'Adrenalin
    /// inscrite par l'installeur dans le registre : c'est celle que publie AMD, pas la version du fichier INF.
    /// </summary>
    public static class AmdDriverCheck
    {
        public const string SourceName = "Site AMD";

        private const string ClassRoot = @"SYSTEM\CurrentControlSet\Control\Class\";
        private const string SoftwareVersionValue = "RadeonSoftwareVersion";
        private const string PageRoot = "https://www.amd.com/en/support/downloads/drivers.html/graphics/radeon-rx";

        private static readonly Regex RadeonPattern = new Regex(@"Radeon(?:\(TM\))?\s+RX\s+(?<series>\d)(?<model>\d{3})(?:\s+(?<suffix>[A-Za-z]+))?", RegexOptions.IgnoreCase);

        public static bool AppliesTo(DeviceInfo d) =>
            d.IsPresent && d.ClassName.Equals("Display", StringComparison.OrdinalIgnoreCase) && HardwareIds.PciVendorName(d) == "AMD";

        /// <summary>Page du produit, ou null pour un modèle dont l'adresse ne se déduit pas de son nom.</summary>
        public static string ProductPage(DeviceInfo d)
        {
            var m = RadeonPattern.Match(d.Name);
            if (!m.Success)
            {
                return null;
            }
            var series = m.Groups["series"].Value;
            var model = series + m.Groups["model"].Value;
            var suffix = m.Groups["suffix"].Success ? "-" + m.Groups["suffix"].Value.ToLowerInvariant() : "";
            return PageRoot + "/radeon-rx-" + series + "000-series/amd-radeon-rx-" + model + suffix + ".html";
        }

        public static DriverVersion InstalledVersion(DeviceInfo d)
        {
            if (d.DriverKey.Length == 0)
            {
                return null;
            }
            using var key = Registry.LocalMachine.OpenSubKey(ClassRoot + d.DriverKey);
            return DriverVersion.TryParse(key?.GetValue(SoftwareVersionValue) as string);
        }

        /// <summary>
        /// Un seul verdict par appareil : une offre de Windows Update reste prioritaire, et une version
        /// d'AMD ne peut conclure « à jour » que si elle égale ou précède celle installée.
        /// </summary>
        public static DeviceReport Apply(DeviceReport current, IReadOnlyList<AmdRelease> releases, DriverVersion installed, string pageUrl)
        {
            var report = new DeviceReport(current.Device);
            report.CopyFrom(current);

            var newest = releases.OrderByDescending(r => r.Version).First();
            report.Evidence.Add("Page AMD : dernière version " + Describe(newest) + ".");

            if (installed == null)
            {
                report.Evidence.Add("Version d'Adrenalin installée introuvable dans le registre : comparaison avec AMD impossible.");
                return report;
            }

            report.Evidence.Add("Adrenalin installé : " + installed + ".");
            if (report.State == UpdateState.UpdateConfirmed)
            {
                return report;
            }

            var target = releases.Where(r => r.IsRecommended && r.Version > installed).OrderByDescending(r => r.Version).FirstOrDefault()
                         ?? (newest.Version > installed ? newest : null);

            if (target == null)
            {
                if (report.HasUpdate)
                {
                    return report;
                }
                report.State = UpdateState.UpToDate;
                report.Source = SourceName;
                report.LatestKnownVersion = newest.Version;
                return report;
            }

            report.State = UpdateState.ManufacturerUpdate;
            report.Source = SourceName;
            report.InstalledPackageVersion = installed.Text;
            report.AvailableVersion = target.Version;
            report.AvailableDate = target.Date;
            report.AvailableTitle = "AMD Software: Adrenalin Edition " + target.Version;
            report.AvailableProvider = "AMD";
            report.AvailableSize = target.Size;
            report.LinkUrl = pageUrl;
            report.CatalogUpdateId = "";
            report.ManufacturerNote = target.IsRecommended
                ? "Version recommandée par AMD, publiée sur son site officiel."
                : "Version optionnelle d'AMD : votre version installée reste la recommandée. Utile surtout pour un nouveau jeu ou un correctif précis.";
            return report;
        }

        private static string Describe(AmdRelease r) =>
            r.Version + " (" + (r.IsRecommended ? "recommandée" : "optionnelle") + ", " + DriverDates.Format(r.Date) + ")";
    }

    public sealed class AmdDriverClient
    {
        private readonly IDriverHttp _http;

        public AmdDriverClient(IDriverHttp http = null) { _http = http ?? new DriverHttp(); }

        public async Task<List<AmdRelease>> GetReleasesAsync(string pageUrl, CancellationToken ct)
        {
            try
            {
                return AmdPageParser.ParseReleases(await _http.Get(pageUrl, ct).ConfigureAwait(false));
            }
            catch (DriverHttpException ex)
            {
                throw new ManufacturerException("Site AMD injoignable : " + ex.Message, ex);
            }
        }
    }

    /// <summary>
    /// Interroge l'agent Windows Update. Il applique les règles de ciblage de Microsoft, y compris celles propres
    /// au modèle de PC : ce qu'il renvoie s'applique à cette machine. Son API est synchrone et non annulable :
    /// dans un PowerShell à part, l'annulation et le délai coupent vraiment la recherche.
    /// </summary>
    public static class WindowsUpdateClient
    {
        private static readonly Regex VersionPattern = new Regex(@"\d+\.\d+\.\d+\.\d+");

        public const string VisibleDrivers = "IsInstalled=0 and Type='Driver' and IsHidden=0";
        public const string HiddenDrivers = "IsInstalled=0 and Type='Driver' and IsHidden=1";

        public static async Task<List<WindowsUpdateDriver>> SearchAsync(TimeSpan timeout, CancellationToken ct) =>
            await SearchAsync(new[] { (VisibleDrivers, false), (HiddenDrivers, true) }, timeout, ct).ConfigureAwait(false);

        public static async Task<List<WindowsUpdateDriver>> SearchAsync((string Criteria, bool IsHidden)[] queries, TimeSpan timeout, CancellationToken ct)
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(timeout);
            var r = await Sh.Ps(Script(queries), null, limit.Token).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (r.Canceled)
            {
                throw new TimeoutException();
            }
            if (!r.Ok)
            {
                throw new InvalidOperationException(FirstLine(r.Err) ?? "L'agent Windows Update ne répond pas (code " + r.Code + ").");
            }
            return Json.ToRows(r.Out).Select(Read).ToList();
        }

        public static string Script((string Criteria, bool IsHidden)[] queries)
        {
            // « += , » : une virgule unaire en tête d'une liste n'imbriquerait que le premier couple.
            var list = string.Concat(queries.Select(q => "$qs+=,@(" + NetCmd.Q(q.Criteria) + ",$" + (q.IsHidden ? "true" : "false") + ");"));
            return "$ErrorActionPreference='Stop';" +
                   "$session=New-Object -ComObject Microsoft.Update.Session;$session.ClientApplicationID='Vigie';" +
                   // Serveur Microsoft explicite : WSUS, s'il est configuré, ne renvoie que ce que l'entreprise a approuvé.
                   "$searcher=$session.CreateUpdateSearcher();$searcher.Online=$true;$searcher.ServerSelection=2;" +
                   "$qs=@();" + list +
                   "@(foreach($q in $qs){" +
                   "$res=$searcher.Search($q[0]);" +
                   "if($res.ResultCode -ne 2 -and $res.ResultCode -ne 3){throw \"La recherche Windows Update a échoué (code $($res.ResultCode)).\"}" +
                   "foreach($u in $res.Updates){[pscustomobject]@{Title=[string]$u.Title;Id=[string]$u.Identity.UpdateID;Hw=[string]$u.DriverHardwareID;" +
                   "Provider=[string]$u.DriverProvider;Maker=[string]$u.DriverManufacturer;Class=[string]$u.DriverClass;Model=[string]$u.DriverModel;" +
                   "Date=$(if($u.DriverVerDate){$u.DriverVerDate.ToString('yyyy-MM-dd')}else{''});Size=[double]$u.MaxDownloadSize;Hidden=[bool]$q[1]}}" +
                   "})|ConvertTo-Json -Compress -Depth 2";
        }

        /// <summary>Un champ absent ne doit pas priver l'utilisateur de toute la source Windows Update.</summary>
        public static WindowsUpdateDriver Read(Row r)
        {
            var title = r.S("Title");
            var versions = VersionPattern.Matches(title);
            return new WindowsUpdateDriver
            {
                Title = title,
                UpdateId = r.S("Id"),
                HardwareId = r.S("Hw"),
                Provider = r.S("Provider"),
                Manufacturer = r.S("Maker"),
                DriverClass = r.S("Class"),
                Model = r.S("Model"),
                DriverDate = DateTime.TryParseExact(r.S("Date"), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d : (DateTime?)null,
                Version = versions.Count > 0 ? DriverVersion.TryParse(versions[versions.Count - 1].Value) : null,
                SizeBytes = r.L("Size"),
                IsHidden = r.B("Hidden"),
            };
        }

        private static string FirstLine(string text) =>
            (text ?? "").Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0);
    }
}

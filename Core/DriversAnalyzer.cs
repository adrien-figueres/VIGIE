using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Vigie.Core
{
    /// <summary>
    /// Décide du verdict de chaque appareil. Un paquet du Catalogue n'est retenu qu'après lecture de sa fiche :
    /// le moteur de recherche fait du texte, seule la fiche prouve que le paquet vise ce matériel.
    /// </summary>
    public sealed class DriverAnalyzer
    {
        public const string CatalogSource = "Microsoft Update Catalog";
        public const string WindowsUpdateSource = "Windows Update";

        private const int MaxVersionsToVerify = 5, MaxPackagesPerVersion = 3;

        private static readonly string[] RejectedDriverClasses = { "extension", "firmware", "softwarecomponent", "software component" };
        private static readonly HashSet<string> GenericDriverClasses = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Display", "Net", "Bluetooth", "MEDIA" };

        private readonly ICatalogClient _catalog;
        private readonly WindowsTarget _target;

        public DriverAnalyzer(ICatalogClient catalog, WindowsTarget target)
        {
            _catalog = catalog;
            _target = target;
        }

        public async Task<DeviceReport> AnalyzeAsync(DeviceInfo device, IReadOnlyList<WindowsUpdateDriver> windowsUpdates, CancellationToken ct)
        {
            var report = new DeviceReport(device);

            var update = FindWindowsUpdate(device, windowsUpdates);
            if (update != null)
            {
                ApplyWindowsUpdate(report, update);
                return report;
            }

            var reason = SkipReason(device);
            if (reason != null)
            {
                report.State = device.IsInboxDriver ? UpdateState.WindowsManaged : UpdateState.NotChecked;
                report.Evidence.Add(reason);
                return report;
            }

            try
            {
                await CheckCatalogAsync(report, ct).ConfigureAwait(false);
            }
            catch (CatalogThrottledException)
            {
                report = new DeviceReport(device) { State = UpdateState.Deferred, Source = CatalogSource };
                report.Evidence.Add("Microsoft limite temporairement les recherches : cet appareil sera revérifié.");
            }
            catch (CatalogException ex)
            {
                report.State = UpdateState.CheckFailed;
                report.Source = CatalogSource;
                report.AvailableVersion = null;
                report.Evidence.Add("Vérification impossible : " + ex.Message);
            }
            return report;
        }

        /// <summary>Vrai si l'appareil demande une interrogation réseau du Catalogue.</summary>
        public bool NeedsCatalog(DeviceInfo device) => SkipReason(device) == null;

        public static WindowsUpdateDriver FindWindowsUpdate(DeviceInfo device, IReadOnlyList<WindowsUpdateDriver> updates)
        {
            var ids = new HashSet<string>(device.HardwareIds.Concat(device.CompatibleIds), StringComparer.OrdinalIgnoreCase);
            return updates.Where(u => u.HardwareId.Length > 0 && ids.Contains(u.HardwareId)).OrderByDescending(u => u.DriverDate).FirstOrDefault();
        }

        public static void ApplyWindowsUpdate(DeviceReport report, WindowsUpdateDriver update)
        {
            report.State = UpdateState.UpdateConfirmed;
            report.Source = WindowsUpdateSource;
            report.AvailableVersion = update.Version;
            report.AvailableDate = update.DriverDate;
            report.AvailableTitle = update.Title;
            report.AvailableProvider = update.Provider;
            report.AvailableSize = update.SizeBytes > 0 ? (update.SizeBytes / 1_048_576.0).ToString("0.#") + " Mo" : "";
            report.OpensWindowsUpdate = true;
            report.Evidence.Add("Windows Update propose « " + update.Title + " » pour l'identifiant " + update.HardwareId + ".");
            if (update.IsHidden)
            {
                report.Evidence.Add("Cette mise à jour a été masquée sur ce PC.");
            }
        }

        private static string SkipReason(DeviceInfo device)
        {
            if (!device.IsPresent)
            {
                return "Appareil déconnecté : son pilote reste installé mais n'est pas vérifié.";
            }

            if (HardwareIds.CatalogQueries(device).Count == 0)
            {
                return device.IsInboxDriver ? "Pilote intégré à Windows, mis à jour par Windows." : "Aucun identifiant matériel exploitable : composant logiciel ou virtuel.";
            }

            // Un pilote Microsoft est le fonctionnement normal (ponts PCI, HID, hubs) sauf là où il peut
            // cacher un pilote générique : carte graphique, réseau, audio. Le reste ne vaut pas une recherche.
            if (device.IsInboxDriver && device.Health == DeviceHealth.Ok
                && !((device.Bus == "PCI" || device.Bus == "HDAUDIO") && GenericDriverClasses.Contains(device.ClassName)))
            {
                return "Pilote intégré à Windows, mis à jour par Windows.";
            }

            return null;
        }

        private async Task CheckCatalogAsync(DeviceReport report, CancellationToken ct)
        {
            var device = report.Device;
            report.Source = CatalogSource;

            var rows = await SearchAllAsync(device, ct).ConfigureAwait(false);
            if (rows.Count == 0)
            {
                report.State = device.IsInboxDriver ? UpdateState.WindowsManaged : UpdateState.NoData;
                report.Evidence.Add("Le Catalogue ne contient aucune entrée pour les identifiants de ce matériel.");
                return;
            }

            var usable = rows
                .Where(r => r.Version != null)
                .Where(r => r.Classification.StartsWith("Drivers", StringComparison.OrdinalIgnoreCase))
                .Where(r => _target.SupportsProducts(r.Products))
                .ToList();

            report.Evidence.Add(rows.Count + " entrée(s) au Catalogue, " + usable.Count + " pour cette version de Windows.");
            if (usable.Count == 0)
            {
                report.State = device.IsInboxDriver ? UpdateState.WindowsManaged : UpdateState.NoData;
                report.Evidence.Add("Aucune entrée ne vise cette version de Windows.");
                return;
            }

            if (!device.HasDriver || device.IsInboxDriver)
            {
                await FindReplacementAsync(report, usable, ct).ConfigureAwait(false);
                return;
            }

            var installed = device.DriverVersion;
            if (installed == null)
            {
                report.State = UpdateState.NoData;
                report.Evidence.Add("La version installée est inconnue : comparaison impossible.");
                return;
            }

            foreach (var package in PackagesByVersion(usable.Where(r => r.Version > installed)))
            {
                var detail = await _catalog.GetDetailAsync(package.UpdateId, ct).ConfigureAwait(false);
                var reason = RejectionReason(device, detail, true);
                if (reason != null)
                {
                    report.Evidence.Add("Version " + package.Version + " écartée : " + reason + ".");
                    continue;
                }

                var precise = MatchRank(device, detail) <= CurrentRank(device);
                Accept(report, package, detail, precise ? UpdateState.UpdateLikely : UpdateState.UpdatePossible);
                return;
            }

            await ConfirmNoNewerAsync(report, usable, ct).ConfigureAwait(false);
        }

        private async Task<List<CatalogEntry>> SearchAllAsync(DeviceInfo device, CancellationToken ct)
        {
            // Une seule recherche par appareil dans la plupart des cas : l'identifiant du modèle répond aussi
            // pour ses variantes, et chaque fiche vérifie ensuite l'identifiant exact. Les plus précis servent de repli.
            var installed = device.IsOemDriver ? device.DriverVersion : null;
            foreach (var query in HardwareIds.CatalogQueries(device))
            {
                var rows = await _catalog.SearchAsync(query, installed, ct).ConfigureAwait(false);
                if (rows.Count > 0)
                {
                    return rows.ToList();
                }
            }
            return new List<CatalogEntry>();
        }

        /// <summary>Appareil sans pilote, ou sur pilote générique : on cherche un pilote du constructeur.</summary>
        private async Task FindReplacementAsync(DeviceReport report, List<CatalogEntry> usable, CancellationToken ct)
        {
            var device = report.Device;
            foreach (var package in PackagesByVersion(usable))
            {
                var detail = await _catalog.GetDetailAsync(package.UpdateId, ct).ConfigureAwait(false);
                var reason = RejectionReason(device, detail, false);
                if (reason == null && device.HasDriver && IsMicrosoft(detail.Provider))
                {
                    reason = "paquet Microsoft, pas un pilote constructeur";
                }

                if (reason != null)
                {
                    report.Evidence.Add("Version " + package.Version + " écartée : " + reason + ".");
                    continue;
                }

                Accept(report, package, detail, device.HasDriver ? UpdateState.VendorDriverAvailable : UpdateState.UpdateLikely);
                return;
            }

            report.State = device.HasDriver ? UpdateState.WindowsManaged : UpdateState.NoData;
            report.Evidence.Add(device.HasDriver
                ? "Pilote intégré à Windows : aucun pilote constructeur ne vise ce matériel."
                : "Aucun paquet du Catalogue ne déclare ce matériel.");
        }

        /// <summary>
        /// Aucune version supérieure n'a été retenue. « À jour » exige en plus qu'au moins
        /// un paquet vise bien ce matériel, sinon le Catalogue ne le connaît tout simplement pas.
        /// </summary>
        private async Task ConfirmNoNewerAsync(DeviceReport report, List<CatalogEntry> usable, CancellationToken ct)
        {
            var device = report.Device;
            foreach (var package in PackagesByVersion(usable.Where(r => r.Version <= device.DriverVersion)))
            {
                var detail = await _catalog.GetDetailAsync(package.UpdateId, ct).ConfigureAwait(false);
                if (RejectionReason(device, detail, true, false) != null)
                {
                    continue;
                }

                report.State = UpdateState.UpToDate;
                report.LatestKnownVersion = package.Version;
                report.Evidence.Add("Version installée " + device.DriverVersion + ", dernière version connue pour ce matériel : " + package.Version + ".");
                if (device.ClassName.Equals("Display", StringComparison.OrdinalIgnoreCase))
                {
                    report.Evidence.Add("Pour une carte graphique, le site du fabricant publie souvent plus récent que Microsoft.");
                }
                return;
            }

            report.State = UpdateState.NoData;
            report.Evidence.Add("Aucun paquet du Catalogue ne vise ce matériel avec ce fournisseur : impossible de conclure.");
        }

        private static IEnumerable<CatalogEntry> PackagesByVersion(IEnumerable<CatalogEntry> rows) =>
            rows.GroupBy(r => r.Version).OrderByDescending(g => g.Key).Take(MaxVersionsToVerify).SelectMany(g => g.Take(MaxPackagesPerVersion));

        private string RejectionReason(DeviceInfo device, CatalogDetail detail, bool requireSameProvider, bool mustBeNewer = true)
        {
            if (!_target.SupportsArchitecture(detail.Architecture))
            {
                return "architecture " + NotEmpty(detail.Architecture);
            }

            if (MatchRank(device, detail) == int.MaxValue)
            {
                return "ne déclare pas l'identifiant exact de ce matériel";
            }

            if (RejectedDriverClasses.Any(c => detail.DriverClass.IndexOf(c, StringComparison.OrdinalIgnoreCase) >= 0))
            {
                return "paquet de type " + detail.DriverClass;
            }

            if (requireSameProvider && !SameProvider(device.DriverProvider, detail.Provider))
            {
                return "fournisseur différent (" + NotEmpty(detail.Provider) + ")";
            }

            // Windows classe d'abord par date : une version plus haute mais plus ancienne ne le remplacerait pas.
            if (mustBeNewer && device.HasDriver && !device.IsInboxDriver
                && DriverDates.IsMeaningful(device.DriverDate) && DriverDates.IsMeaningful(detail.VersionDate)
                && detail.VersionDate.Value.Date < device.DriverDate.Value.Date)
            {
                return "date " + DriverDates.Format(detail.VersionDate) + " antérieure au pilote installé";
            }

            return null;
        }

        private static void Accept(DeviceReport report, CatalogEntry package, CatalogDetail detail, UpdateState state)
        {
            report.State = state;
            report.AvailableVersion = package.Version;
            report.AvailableDate = detail.VersionDate ?? package.LastUpdated;
            report.AvailableTitle = package.Title;
            report.AvailableProvider = detail.Provider;
            report.AvailableSize = package.Size;
            report.LinkUrl = "https://www.catalog.update.microsoft.com/ScopedViewInline.aspx?updateid=" + package.UpdateId;
            report.CatalogUpdateId = package.UpdateId;
            report.Evidence.Add("Fiche " + package.UpdateId + " : architecture " + detail.Architecture + ", fournisseur " + detail.Provider + ".");
            report.Evidence.Add("Identifiant commun avec ce matériel : " + BestMatch(report.Device, detail) + ".");
        }

        private static int MatchRank(DeviceInfo device, CatalogDetail detail)
        {
            var ids = HardwareIds.DeviceSpecificIds(device);
            for (var i = 0; i < ids.Count; i++)
            {
                if (detail.HardwareIds.Contains(ids[i]))
                {
                    return i;
                }
            }
            return int.MaxValue;
        }

        private static int CurrentRank(DeviceInfo device)
        {
            var ids = HardwareIds.DeviceSpecificIds(device);
            for (var i = 0; i < ids.Count; i++)
            {
                if (ids[i].Equals(device.MatchingDeviceId, StringComparison.OrdinalIgnoreCase))
                {
                    return i;
                }
            }
            return int.MaxValue;
        }

        private static string BestMatch(DeviceInfo device, CatalogDetail detail) =>
            HardwareIds.DeviceSpecificIds(device).FirstOrDefault(detail.HardwareIds.Contains) ?? "?";

        private static string NotEmpty(string value) => value.Length > 0 ? value : "inconnu";

        private static bool IsMicrosoft(string provider) => ProviderKey(provider) == "microsoft";

        private static bool SameProvider(string left, string right) => ProviderKey(left) == ProviderKey(right);

        private static string ProviderKey(string provider)
        {
            var first = provider.Trim().ToLowerInvariant().Split(new[] { ' ', ',', '(', '-' }, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";
            return first == "advanced" || first == "amd" || first == "ati" ? "amd" : first;
        }
    }
}

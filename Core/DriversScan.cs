using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Vigie.Core
{
    /// <summary>
    /// Enchaîne l'inventaire et les vérifications. L'inventaire est local et s'ouvre avec l'onglet ; les sources réseau
    /// ne partent que sur demande explicite et complètent ensuite les appareils un par un, sans jamais retenir l'affichage.
    /// </summary>
    public sealed class DriverScanService
    {
        private const string WindowsUpdateName = DriverAnalyzer.WindowsUpdateSource;
        private const string CatalogName = DriverAnalyzer.CatalogSource;
        private const int MaxThrottleRetries = 2;

        private static readonly TimeSpan WindowsUpdateTimeout = TimeSpan.FromMinutes(4);
        private static readonly TimeSpan ThrottleRetryDelay = TimeSpan.FromSeconds(60);

        /// <summary>Inventaire local, sans aucun accès réseau.</summary>
        public async Task<DriverScanResult> ReadInventoryAsync(CancellationToken ct)
        {
            var inv = await LoadAsync(ct).ConfigureAwait(false);
            var analyzer = new DriverAnalyzer(new NoCatalog(), WindowsTarget.Current(inv.System));
            var reports = new List<DeviceReport>();
            foreach (var d in inv.Devices)
            {
                if (!analyzer.NeedsCatalog(d))
                {
                    reports.Add(await analyzer.AnalyzeAsync(d, NoOffers, ct).ConfigureAwait(false));
                    continue;
                }
                var r = new DeviceReport(d) { State = UpdateState.NotChecked };
                r.Evidence.Add("Vérification en ligne pas encore lancée.");
                reports.Add(r);
            }

            var sources = inv.Sources.ToList();
            sources.Add(new SourceReport(WindowsUpdateName, SourceState.Waiting, "Interrogé par « Vérifier en ligne »."));
            sources.Add(new SourceReport(CatalogName, SourceState.Waiting, "Interrogé par « Vérifier en ligne »."));
            if (inv.Devices.Any(AmdDriverCheck.AppliesTo))
            {
                sources.Add(new SourceReport(AmdDriverCheck.SourceName, SourceState.Waiting, "Interrogé par « Vérifier en ligne »."));
            }
            return Snapshot(inv.System, reports, inv.Store, sources);
        }

        /// <summary>Vérification complète : l'inventaire est relu, puis Windows Update, le Catalogue et AMD sont interrogés.</summary>
        public async Task<DriverScanResult> RunAsync(IProgress<DriverScanProgress> progress, CancellationToken ct, bool ignoreCache = false,
            IProgress<DriverScanResult> inventoryReady = null, IProgress<DeviceReport> verdictReady = null)
        {
            progress.Report(new DriverScanProgress(0, "Inventaire du matériel…"));
            var inv = await LoadAsync(ct).ConfigureAwait(false);
            var sources = inv.Sources;
            var system = inv.System;
            var devices = inv.Devices;

            using var catalog = new CatalogClient(ignoreCache);
            var analyzer = new DriverAnalyzer(catalog, WindowsTarget.Current(system));
            var reports = new ConcurrentDictionary<string, DeviceReport>(StringComparer.OrdinalIgnoreCase);

            foreach (var d in devices)
            {
                reports[d.InstanceId] = analyzer.NeedsCatalog(d)
                    ? new DeviceReport(d) { State = UpdateState.Pending }
                    : await analyzer.AnalyzeAsync(d, NoOffers, ct).ConfigureAwait(false);
            }

            var radeons = devices.Where(AmdDriverCheck.AppliesTo).ToList();

            var running = new List<SourceReport>(sources)
            {
                new SourceReport(WindowsUpdateName, SourceState.Running, "Recherche en cours."),
                new SourceReport(CatalogName, SourceState.Running, "Vérification en cours."),
            };
            if (radeons.Count > 0)
            {
                running.Add(new SourceReport(AmdDriverCheck.SourceName, SourceState.Running, "En attente du Catalogue."));
            }
            inventoryReady?.Report(Snapshot(system, reports.Values, inv.Store, running));

            IReadOnlyList<WindowsUpdateDriver> offers = NoOffers;

            void Publish(DeviceReport report)
            {
                reports[report.Device.InstanceId] = report;
                verdictReady?.Report(report);
            }

            async Task SearchWindowsUpdate()
            {
                var found = await SearchWindowsUpdateAsync(sources, ct).ConfigureAwait(false);
                Volatile.Write(ref offers, found);
                foreach (var d in devices.Where(d => DriverAnalyzer.FindWindowsUpdate(d, found) != null))
                {
                    Publish(await analyzer.AnalyzeAsync(d, found, ct).ConfigureAwait(false));
                }
            }

            var windowsUpdateTask = SearchWindowsUpdate();

            await CheckCatalogAsync(analyzer, catalog, devices, () => Volatile.Read(ref offers), Publish, progress, ct).ConfigureAwait(false);

            if (!windowsUpdateTask.IsCompleted)
            {
                progress.Report(new DriverScanProgress(100, "Catalogue terminé, attente de la réponse de Windows Update…"));
            }
            await windowsUpdateTask.ConfigureAwait(false);

            foreach (var report in UnlinkedUpdates(devices, offers))
            {
                Publish(report);
            }

            sources.Add(DescribeCatalog(reports.Values, catalog));

            if (radeons.Count > 0)
            {
                progress.Report(new DriverScanProgress(100, "Comparaison avec le site AMD…"));
                sources.Add(await CheckAmdAsync(radeons, reports, Publish, ct).ConfigureAwait(false));
            }

            var blocked = BlockedManufacturers(system, devices);
            if (blocked.Count > 0)
            {
                sources.Add(new SourceReport("Sites " + string.Join(" et ", blocked), SourceState.Partial,
                    "Ces sites refusent les accès automatisés : leurs versions ne sont pas comparées. Boutons vers leurs pages officielles."));
            }

            progress.Report(new DriverScanProgress(100, "Analyse terminée."));
            return Snapshot(system, reports.Values, inv.Store, sources);
        }

        private static readonly IReadOnlyList<WindowsUpdateDriver> NoOffers = new WindowsUpdateDriver[0];

        private sealed class Inventory
        {
            public SystemSummary System;
            public List<DeviceInfo> Devices;
            public List<DriverStorePackage> Store;
            public List<SourceReport> Sources;
        }

        private static DriverScanResult Snapshot(SystemSummary system, IEnumerable<DeviceReport> reports, List<DriverStorePackage> store, IEnumerable<SourceReport> sources) =>
            new DriverScanResult { CompletedAt = DateTime.Now, System = system, Reports = reports.ToList(), StorePackages = store, Sources = sources.ToList() };

        private static async Task<Inventory> LoadAsync(CancellationToken ct)
        {
            var sources = new List<SourceReport>();
            var system = SystemInfoReader.Read();
            var devices = await Task.Run(() => DeviceEnumerator.EnumerateAll(), ct).ConfigureAwait(false);
            sources.Add(new SourceReport("Inventaire Windows", SourceState.Ok, devices.Count + " appareils, dont " + devices.Count(d => d.IsPresent) + " présents."));
            var store = await ReadStoreAsync(devices, sources, ct).ConfigureAwait(false);
            return new Inventory { System = system, Devices = devices, Store = store, Sources = sources };
        }

        /// <summary>Passe après le Catalogue : le verdict d'AMD complète celui de Microsoft, auquel il a accès.</summary>
        private static async Task<SourceReport> CheckAmdAsync(List<DeviceInfo> radeons, ConcurrentDictionary<string, DeviceReport> reports, Action<DeviceReport> publish, CancellationToken ct)
        {
            var client = new AmdDriverClient();
            var compared = 0;
            var failures = new List<string>();

            foreach (var d in radeons)
            {
                var page = AmdDriverCheck.ProductPage(d);
                if (page == null)
                {
                    failures.Add(d.Name + " : modèle non pris en charge");
                    continue;
                }

                try
                {
                    var releases = await client.GetReleasesAsync(page, ct).ConfigureAwait(false);
                    publish(AmdDriverCheck.Apply(reports[d.InstanceId], releases, AmdDriverCheck.InstalledVersion(d), page));
                    compared++;
                }
                catch (ManufacturerException ex)
                {
                    failures.Add(ex.Message);
                }
            }

            if (failures.Count == 0)
            {
                return new SourceReport(AmdDriverCheck.SourceName, SourceState.Ok, compared + " carte(s) graphique(s) comparée(s).");
            }
            return new SourceReport(AmdDriverCheck.SourceName, compared == 0 ? SourceState.Failed : SourceState.Partial, string.Join(" ", failures));
        }

        private static List<string> BlockedManufacturers(SystemSummary system, List<DeviceInfo> devices)
        {
            var names = new List<string>();
            if (system.BoardManufacturer.IndexOf("Micro-Star", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                names.Add("MSI");
            }
            if (devices.Any(d => d.IsPresent && HardwareIds.PciVendorName(d) == "Intel"))
            {
                names.Add("Intel");
            }
            return names;
        }

        /// <summary>
        /// Quand Microsoft limite les recherches, les appareils restants sont reportés aussitôt
        /// et retentés plus tard : la limitation ne bloque que ces appareils, jamais l'application.
        /// </summary>
        private static async Task CheckCatalogAsync(DriverAnalyzer analyzer, CatalogClient catalog, List<DeviceInfo> devices, Func<IReadOnlyList<WindowsUpdateDriver>> offers,
            Action<DeviceReport> publish, IProgress<DriverScanProgress> progress, CancellationToken ct)
        {
            // Les recherches partent une par une : ce qui compte le plus est vérifié d'abord.
            var pending = devices.Where(analyzer.NeedsCatalog)
                .OrderByDescending(d => d.Health == DeviceHealth.DriverMissing || d.Health == DeviceHealth.DriverError)
                .ThenByDescending(d => d.IsOemDriver)
                .ToList();
            var total = pending.Count;
            var finished = 0;

            for (var retry = 0; pending.Count > 0; retry++)
            {
                var results = await Task.WhenAll(pending.Select(async d =>
                {
                    var report = await analyzer.AnalyzeAsync(d, offers(), ct).ConfigureAwait(false);
                    publish(report);
                    if (report.State != UpdateState.Deferred)
                    {
                        var count = Interlocked.Increment(ref finished);
                        progress.Report(new DriverScanProgress(100.0 * count / total, "Vérification au Catalogue : " + count + " sur " + total + " appareils…"));
                    }
                    return report;
                })).ConfigureAwait(false);

                pending = results.Where(r => r.State == UpdateState.Deferred).Select(r => r.Device).ToList();
                if (pending.Count == 0 || retry >= MaxThrottleRetries)
                {
                    return;
                }

                progress.Report(new DriverScanProgress(-1, "Microsoft limite les recherches : " + pending.Count + " appareil(s) reporté(s), nouvel essai dans une minute."));
                await Task.Delay(ThrottleRetryDelay, ct).ConfigureAwait(false);
                catalog.ResetAfterThrottle();
            }
        }

        private static async Task<List<DriverStorePackage>> ReadStoreAsync(List<DeviceInfo> devices, List<SourceReport> sources, CancellationToken ct)
        {
            try
            {
                var packages = await DriverStoreReader.ReadAsync(ct).ConfigureAwait(false);
                var byInf = new Dictionary<string, DriverStorePackage>(StringComparer.OrdinalIgnoreCase);
                foreach (var p in packages)
                {
                    byInf[p.PublishedName] = p;
                }

                foreach (var d in devices)
                {
                    if (byInf.TryGetValue(d.DriverInf, out var package))
                    {
                        package.DeviceCount++;
                        d.Signer = package.Signer;
                    }
                    else if (d.IsInboxDriver)
                    {
                        d.Signer = "Microsoft Windows";
                    }
                }

                sources.Add(new SourceReport("Magasin de pilotes", SourceState.Ok, packages.Count + " paquets tiers."));
                return packages;
            }
            catch (Exception ex) when (!(ex is OperationCanceledException))
            {
                sources.Add(new SourceReport("Magasin de pilotes", SourceState.Failed, ex.Message));
                return new List<DriverStorePackage>();
            }
        }

        private static async Task<IReadOnlyList<WindowsUpdateDriver>> SearchWindowsUpdateAsync(List<SourceReport> sources, CancellationToken ct)
        {
            try
            {
                var updates = await WindowsUpdateClient.SearchAsync(WindowsUpdateTimeout, ct).ConfigureAwait(false);
                sources.Add(new SourceReport(WindowsUpdateName, SourceState.Ok, updates.Count == 0 ? "Aucun pilote proposé pour ce PC." : updates.Count + " pilote(s) proposé(s)."));
                return updates;
            }
            catch (TimeoutException)
            {
                sources.Add(new SourceReport(WindowsUpdateName, SourceState.Failed, "Pas de réponse dans le délai."));
                return NoOffers;
            }
            catch (Exception ex) when (!(ex is OperationCanceledException))
            {
                sources.Add(new SourceReport(WindowsUpdateName, SourceState.Failed, ex.Message));
                return NoOffers;
            }
        }

        /// <summary>Une mise à jour proposée sans appareil correspondant reste affichée plutôt que perdue.</summary>
        private static IEnumerable<DeviceReport> UnlinkedUpdates(List<DeviceInfo> devices, IReadOnlyList<WindowsUpdateDriver> updates)
        {
            var known = new HashSet<string>(devices.SelectMany(d => d.HardwareIds.Concat(d.CompatibleIds)), StringComparer.OrdinalIgnoreCase);

            foreach (var u in updates.Where(u => !known.Contains(u.HardwareId)))
            {
                var report = new DeviceReport(new DeviceInfo
                {
                    InstanceId = u.UpdateId,
                    Name = u.Model.Length > 0 ? u.Model : u.Title,
                    ClassName = u.DriverClass,
                    IsPresent = true,
                });
                DriverAnalyzer.ApplyWindowsUpdate(report, u);
                report.Evidence.Add("Windows Update n'a pas indiqué d'appareil correspondant dans l'inventaire.");
                yield return report;
            }
        }

        private static SourceReport DescribeCatalog(ICollection<DeviceReport> reports, CatalogClient catalog)
        {
            var unresolved = reports.Count(r => r.State == UpdateState.CheckFailed || r.State == UpdateState.Deferred);
            var answered = reports.Count(r => r.Source == CatalogName) - unresolved;
            var stale = catalog.StaleHits > 0 ? ", " + catalog.StaleHits + " réponses anciennes réutilisées" : "";
            var requests = catalog.RequestCount + " requêtes, " + catalog.CacheHits + " réponses du cache" + stale;

            if (unresolved == 0)
            {
                return new SourceReport(CatalogName, SourceState.Ok, answered + " appareils vérifiés, " + requests + ".");
            }

            var state = answered == 0 ? SourceState.Failed : SourceState.Partial;
            return new SourceReport(CatalogName, state, unresolved + " appareil(s) non vérifié(s) sur " + (answered + unresolved) + ", " + requests + ". Relancez dans quelques minutes.");
        }

        /// <summary>Tant que l'utilisateur n'a rien demandé, un appel réseau serait une erreur de logique : autant qu'elle se voie.</summary>
        private sealed class NoCatalog : ICatalogClient
        {
            public Task<List<CatalogEntry>> SearchAsync(string query, DriverVersion installed, CancellationToken ct) => throw new InvalidOperationException();
            public Task<CatalogDetail> GetDetailAsync(string updateId, CancellationToken ct) => throw new InvalidOperationException();
        }
    }
}

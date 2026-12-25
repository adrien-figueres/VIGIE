using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Vigie.Core
{
    public class CatalogException : Exception
    {
        public CatalogException(string message, Exception inner = null) : base(message, inner) { }
    }

    /// <summary>Le Catalogue refuse temporairement les recherches : « Too many search requests ».</summary>
    public sealed class CatalogThrottledException : CatalogException
    {
        public CatalogThrottledException() : base("Le Catalogue limite temporairement les recherches.") { }
    }

    public sealed class DriverHttpException : Exception
    {
        public DriverHttpException(string message, Exception inner = null) : base(message, inner) { }
    }

    /// <summary>Corps d'une réponse en flux. Interrompre libère une lecture bloquée.</summary>
    public sealed class DriverHttpBody : IDisposable
    {
        private readonly Action _abort, _dispose;

        public DriverHttpBody(Stream stream, long? length, Action abort = null, Action dispose = null)
        {
            Stream = stream;
            Length = length;
            _abort = abort;
            _dispose = dispose;
        }

        public Stream Stream { get; }
        public long? Length { get; }
        public void Abort() => _abort?.Invoke();
        public void Dispose()
        {
            Stream.Dispose();
            _dispose?.Invoke();
        }
    }

    public interface IDriverHttp
    {
        Task<string> Get(string url, CancellationToken ct);
        Task<string> Post(string url, string form, CancellationToken ct);
        Task<DriverHttpBody> Open(Uri url, Action<Uri> vet, CancellationToken ct);
    }

    public sealed class DriverHttp : IDriverHttp
    {
        private const int RequestSeconds = 30, MaxRedirects = 6;
        private const string UserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) Vigie/1.1";

        private static HttpWebRequest Req(string url, string method)
        {
            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            var q = (HttpWebRequest)WebRequest.Create(url);
            q.Method = method;
            q.UserAgent = UserAgent;
            q.AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate;
            return q;
        }

        public Task<string> Get(string url, CancellationToken ct) => Text(Req(url, "GET"), null, ct);

        public Task<string> Post(string url, string form, CancellationToken ct)
        {
            var q = Req(url, "POST");
            q.ContentType = "application/x-www-form-urlencoded";
            return Text(q, form, ct);
        }

        // Le Timeout de HttpWebRequest ne vaut que pour les appels synchrones.
        private static async Task<string> Text(HttpWebRequest q, string body, CancellationToken ct)
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(TimeSpan.FromSeconds(RequestSeconds));
            using (limit.Token.Register(q.Abort))
            {
                try
                {
                    if (body != null)
                    {
                        var bytes = Encoding.ASCII.GetBytes(body);
                        using var up = await q.GetRequestStreamAsync().ConfigureAwait(false);
                        await up.WriteAsync(bytes, 0, bytes.Length).ConfigureAwait(false);
                    }
                    using var a = await q.GetResponseAsync().ConfigureAwait(false);
                    using var r = new StreamReader(a.GetResponseStream(), Encoding.UTF8);
                    return await r.ReadToEndAsync().ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is WebException || ex is IOException || ex is ObjectDisposedException)
                {
                    ct.ThrowIfCancellationRequested();
                    throw new DriverHttpException(limit.IsCancellationRequested ? "Pas de réponse dans le délai." : ex.Message, ex);
                }
            }
        }

        /// <summary>Suit les redirections une à une : chaque étape repasse par le contrôle de l'adresse.</summary>
        public async Task<DriverHttpBody> Open(Uri url, Action<Uri> vet, CancellationToken ct)
        {
            var u = url;
            for (var hop = 0; hop <= MaxRedirects; hop++)
            {
                ct.ThrowIfCancellationRequested();
                vet(u);
                var q = Req(u.AbsoluteUri, "GET");
                q.AllowAutoRedirect = false;
                q.AutomaticDecompression = DecompressionMethods.None;

                var reg = ct.Register(q.Abort);
                HttpWebResponse a;
                try
                {
                    a = (HttpWebResponse)await q.GetResponseAsync().ConfigureAwait(false);
                }
                catch (WebException ex) when (ex.Response is HttpWebResponse e && (int)e.StatusCode >= 300 && (int)e.StatusCode < 400)
                {
                    a = e;
                }
                catch (WebException ex)
                {
                    ex.Response?.Dispose();
                    reg.Dispose();
                    ct.ThrowIfCancellationRequested();
                    throw new DriverHttpException(ex.Message, ex);
                }

                var code = (int)a.StatusCode;
                if (code >= 300 && code < 400)
                {
                    var location = a.Headers["Location"];
                    a.Dispose();
                    reg.Dispose();
                    if (string.IsNullOrEmpty(location))
                    {
                        throw new DriverHttpException("Redirection sans destination.");
                    }
                    u = new Uri(u, location);
                    continue;
                }

                var length = a.ContentLength > 0 ? a.ContentLength : (long?)null;
                return new DriverHttpBody(a.GetResponseStream(), length, q.Abort, () =>
                {
                    a.Dispose();
                    reg.Dispose();
                });
            }
            throw new DriverHttpException("Trop de redirections.");
        }
    }

    public sealed class CatalogSearchPage
    {
        public List<CatalogEntry> Entries { get; set; } = new List<CatalogEntry>();
        public bool HasNextPage { get; set; }
    }

    /// <summary>
    /// Lecture des pages HTML du Catalogue. Une page sans les marqueurs attendus lève une exception au lieu de renvoyer
    /// une liste vide : un changement de site ou une page d'erreur doit produire « échec de vérification », jamais « aucun résultat ».
    /// </summary>
    public static class CatalogParser
    {
        private const string ResultsMarker = "ctl00_catalogBody_updateMatches";
        private const string NoResultsMarker = "ctl00_catalogBody_noResults";
        private const string ThrottledMarker = "ctl00_catalogBody_searchThrottled";
        private const string NextPageMarker = "id=\"ctl00_catalogBody_nextPageLink\"";

        private static readonly Regex RowPattern = new Regex(@"<tr id=""(?<id>[0-9a-f\-]{36})_R\d+"".*?</tr>", RegexOptions.Singleline | RegexOptions.IgnoreCase);
        private static readonly Regex CellPattern = new Regex(@"<td[^>]*id=""[0-9a-f\-]{36}_C(?<col>\d+)_R\d+""[^>]*>(?<value>.*?)</td>", RegexOptions.Singleline | RegexOptions.IgnoreCase);
        private static readonly Regex TagPattern = new Regex(@"<[^>]+>");
        private static readonly Regex SpacePattern = new Regex(@"\s+");
        private static readonly Regex VersionPattern = new Regex(@"\d+\.\d+\.\d+\.\d+");
        private static readonly Regex HardwareListPattern = new Regex(@"id=""driverhwIDs""[^>]*>(?<list>.*?)</div>\s*</div>", RegexOptions.Singleline | RegexOptions.IgnoreCase);
        private static readonly Regex HardwareItemPattern = new Regex(@"<div[^>]*>(?<id>[^<]+)</div>", RegexOptions.IgnoreCase);
        private static readonly Regex DownloadIdPattern = new Regex(@"downloadInformation\[\d+\]\.updateID\s*=\s*'(?<id>[^']*)'");
        private static readonly Regex DownloadFilePattern = new Regex(@"downloadInformation\[\d+\]\.files\[(?<file>\d+)\]\.(?<key>url|sha256)\s*=\s*'(?<value>[^']*)'");

        /// <summary>La fenêtre de téléchargement du Catalogue décrit ses fichiers dans un script.</summary>
        public static List<CatalogDownloadFile> ParseDownloadFiles(string html, string updateId)
        {
            var shownId = DownloadIdPattern.Match(html);
            if (!shownId.Success || !shownId.Groups["id"].Value.Equals(updateId, StringComparison.OrdinalIgnoreCase))
            {
                throw new CatalogException("Fenêtre de téléchargement non reconnue pour " + updateId + ".");
            }

            var files = DownloadFilePattern.Matches(html).Cast<Match>()
                .GroupBy(m => m.Groups["file"].Value)
                .Select(g => new CatalogDownloadFile
                {
                    Url = g.FirstOrDefault(m => m.Groups["key"].Value == "url")?.Groups["value"].Value ?? "",
                    Sha256 = g.FirstOrDefault(m => m.Groups["key"].Value == "sha256")?.Groups["value"].Value ?? "",
                })
                .Where(f => f.Url.Length > 0)
                .ToList();

            if (files.Count == 0)
            {
                throw new CatalogException("Aucun fichier publié pour " + updateId + ".");
            }
            return files;
        }

        public static CatalogSearchPage ParseSearch(string html)
        {
            if (html.Contains(NoResultsMarker))
            {
                return new CatalogSearchPage();
            }
            if (html.Contains(ThrottledMarker))
            {
                throw new CatalogThrottledException();
            }
            if (!html.Contains(ResultsMarker))
            {
                throw new CatalogException("Page de recherche du Catalogue non reconnue.");
            }

            var entries = new List<CatalogEntry>();
            foreach (Match row in RowPattern.Matches(html))
            {
                var cells = new Dictionary<int, string>();
                foreach (Match c in CellPattern.Matches(row.Value))
                {
                    cells[int.Parse(c.Groups["col"].Value, CultureInfo.InvariantCulture)] = Clean(c.Groups["value"].Value);
                }

                string Cell(int col) => cells.TryGetValue(col, out var v) ? v : "";
                var title = Cell(1);
                entries.Add(new CatalogEntry
                {
                    UpdateId = row.Groups["id"].Value,
                    Title = title,
                    Products = Cell(2),
                    Classification = Cell(3),
                    LastUpdated = ParseDate(Cell(4)),
                    // La colonne vaut parfois « n/a » alors que le titre porte la version.
                    Version = DriverVersion.TryParse(Cell(5)) ?? VersionFromTitle(title),
                    Size = FirstToken(Cell(6)),
                });
            }

            if (entries.Count == 0)
            {
                throw new CatalogException("Tableau de résultats du Catalogue illisible.");
            }
            return new CatalogSearchPage { Entries = entries, HasNextPage = html.Contains(NextPageMarker) };
        }

        public static CatalogDetail ParseDetail(string html, string updateId)
        {
            var shownId = ElementText(html, "ScopedViewHandler_UpdateID");
            if (shownId == null || !shownId.Equals(updateId, StringComparison.OrdinalIgnoreCase))
            {
                throw new CatalogException("Fiche du Catalogue non reconnue pour " + updateId + ".");
            }

            var list = HardwareListPattern.Match(html);
            if (!list.Success)
            {
                throw new CatalogException("Liste de Hardware ID absente de la fiche " + updateId + ".");
            }

            var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (Match item in HardwareItemPattern.Matches(list.Groups["list"].Value))
            {
                var id = Clean(item.Groups["id"].Value);
                if (id.Length > 0)
                {
                    ids.Add(id);
                }
            }

            return new CatalogDetail
            {
                UpdateId = updateId,
                Architecture = DivValue(html, "archDiv"),
                Provider = ElementText(html, "ScopedViewHandler_driverProvider") ?? "",
                Manufacturer = ElementText(html, "ScopedViewHandler_manufacturer") ?? "",
                DriverClass = ElementText(html, "ScopedViewHandler_driverClass") ?? "",
                Model = ElementText(html, "ScopedViewHandler_driverModel") ?? "",
                Version = DriverVersion.TryParse(ElementText(html, "ScopedViewHandler_version")),
                VersionDate = ParseDate(ElementText(html, "ScopedViewHandler_versionDate") ?? ""),
                HardwareIds = ids,
            };
        }

        private static DriverVersion VersionFromTitle(string title)
        {
            var all = VersionPattern.Matches(title);
            return all.Count > 0 ? DriverVersion.TryParse(all[all.Count - 1].Value) : null;
        }

        private static string ElementText(string html, string id)
        {
            var m = Regex.Match(html, "id=\"" + Regex.Escape(id) + "\"[^>]*>(?<value>.*?)</", RegexOptions.Singleline);
            return m.Success ? Clean(m.Groups["value"].Value) : null;
        }

        private static string DivValue(string html, string divId)
        {
            var m = Regex.Match(html, "id=\"" + Regex.Escape(divId) + "\"[^>]*>\\s*<span[^>]*>.*?</span>(?<value>.*?)</div>", RegexOptions.Singleline);
            return m.Success ? Clean(m.Groups["value"].Value) : "";
        }

        private static string Clean(string value)
        {
            var text = TagPattern.Replace(value, " ");
            return SpacePattern.Replace(WebUtility.HtmlDecode(text), " ").Trim();
        }

        private static string FirstToken(string value)
        {
            var parts = value.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            return parts.Length >= 2 ? parts[0] + " " + parts[1] : value;
        }

        private static DateTime? ParseDate(string value) =>
            DateTime.TryParse(value, CultureInfo.GetCultureInfo("en-US"), DateTimeStyles.None, out var date) ? date : (DateTime?)null;
    }

    public interface ICatalogClient
    {
        /// <param name="query">Identifiant matériel recherché.</param>
        /// <param name="installed">Version installée, ou null si seules les dernières publications comptent.</param>
        /// <param name="ct">Annulation de l'analyse.</param>
        Task<List<CatalogEntry>> SearchAsync(string query, DriverVersion installed, CancellationToken ct);
        Task<CatalogDetail> GetDetailAsync(string updateId, CancellationToken ct);
    }

    /// <summary>
    /// Client du Microsoft Update Catalog. Le site limite les recherches : elles partent une par une, espacées, et leurs
    /// réponses sont gardées pour ne pas être redemandées à la vérification suivante. Seules les réponses valides sont gardées,
    /// jamais un échec. Le cache vit à côté de l'exécutable, ou en mémoire si Vigie ne doit rien écrire (mode Fantôme, support en lecture seule).
    /// </summary>
    public sealed class CatalogClient : ICatalogClient, IDisposable
    {
        private const string BaseUrl = "https://www.catalog.update.microsoft.com/";
        private const int MaxPages = 3, MaxAttempts = 3;

        private static readonly TimeSpan SearchSpacing = TimeSpan.FromSeconds(1.5);
        private static readonly TimeSpan CacheLifetime = TimeSpan.FromDays(3);
        private static readonly TimeSpan StaleLifetime = TimeSpan.FromDays(30);
        private static readonly ConcurrentDictionary<string, KeyValuePair<DateTime, string>> Memory = new ConcurrentDictionary<string, KeyValuePair<DateTime, string>>();

        private readonly IDriverHttp _http;
        private readonly SemaphoreSlim _searchGate = new SemaphoreSlim(1);
        private readonly SemaphoreSlim _detailGate = new SemaphoreSlim(4);
        private readonly ConcurrentDictionary<string, Lazy<Task<List<CatalogEntry>>>> _searches = new ConcurrentDictionary<string, Lazy<Task<List<CatalogEntry>>>>(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, Lazy<Task<CatalogDetail>>> _details = new ConcurrentDictionary<string, Lazy<Task<CatalogDetail>>>(StringComparer.OrdinalIgnoreCase);
        private readonly string _cacheDirectory;
        private readonly bool _ignoreCache;
        private readonly TimeSpan _spacing;
        private DateTime _nextSearchAt = DateTime.MinValue;
        private volatile bool _throttled;
        private int _requestCount, _cacheHits, _staleHits;

        public CatalogClient(bool ignoreCache = false, IDriverHttp http = null, string cacheDirectory = null, TimeSpan? spacing = null)
        {
            _ignoreCache = ignoreCache;
            _http = http ?? new DriverHttp();
            _spacing = spacing ?? SearchSpacing;
            _cacheDirectory = cacheDirectory ?? (Settings.Writable ? Path.Combine(Settings.DataDir, "catalogue-pilotes") : null);
        }

        public int RequestCount => _requestCount;
        public int CacheHits => _cacheHits;
        public int StaleHits => _staleHits;

        public Task<List<CatalogEntry>> SearchAsync(string query, DriverVersion installed, CancellationToken ct) =>
            _searches.GetOrAdd(query, q => new Lazy<Task<List<CatalogEntry>>>(() => LoadSearchAsync(q, installed, ct))).Value;

        public Task<CatalogDetail> GetDetailAsync(string updateId, CancellationToken ct) =>
            _details.GetOrAdd(updateId, id => new Lazy<Task<CatalogDetail>>(() => LoadDetailAsync(id, ct))).Value;

        /// <summary>Oublie les recherches refusées pour que le prochain passage les retente.</summary>
        public void ResetAfterThrottle()
        {
            foreach (var s in _searches)
            {
                if (s.Value.IsValueCreated && s.Value.Value.IsFaulted)
                {
                    _searches.TryRemove(s.Key, out _);
                }
            }
            foreach (var d in _details)
            {
                if (d.Value.IsValueCreated && d.Value.Value.IsFaulted)
                {
                    _details.TryRemove(d.Key, out _);
                }
            }
            _throttled = false;
        }

        public void Dispose()
        {
            _searchGate.Dispose();
            _detailGate.Dispose();
        }

        private async Task<List<CatalogEntry>> LoadSearchAsync(string query, DriverVersion installed, CancellationToken ct)
        {
            var cached = _ignoreCache ? null : ReadCache<List<CachedEntry>>("search", query, CacheLifetime);
            if (cached != null)
            {
                Interlocked.Increment(ref _cacheHits);
                return cached.Select(c => c.ToEntry()).ToList();
            }

            try
            {
                var result = await FetchSearchAsync(query, installed, ct).ConfigureAwait(false);
                WriteCache("search", query, result.Select(CachedEntry.From).ToList());
                return result;
            }
            catch (CatalogThrottledException)
            {
                // Une réponse de quelques jours vaut mieux qu'un appareil non vérifié : les pilotes changent peu.
                var stale = ReadCache<List<CachedEntry>>("search", query, StaleLifetime);
                if (stale == null)
                {
                    throw;
                }
                Interlocked.Increment(ref _staleHits);
                return stale.Select(c => c.ToEntry()).ToList();
            }
        }

        private async Task<List<CatalogEntry>> FetchSearchAsync(string query, DriverVersion installed, CancellationToken ct)
        {
            var url = BaseUrl + "Search.aspx?q=" + Uri.EscapeDataString(query);
            var entries = new Dictionary<string, CatalogEntry>(StringComparer.OrdinalIgnoreCase);

            // Le Catalogue trie du plus récent au plus ancien : une page sans version
            // supérieure à celle installée dispense de demander les suivantes.
            for (var index = 0; index < MaxPages; index++)
            {
                var page = await FetchSearchPageAsync(index == 0 ? url : url + "&p=" + index, ct).ConfigureAwait(false);
                foreach (var e in page.Entries)
                {
                    if (!entries.ContainsKey(e.UpdateId))
                    {
                        entries[e.UpdateId] = e;
                    }
                }

                var hasNewer = installed != null && page.Entries.Any(e => e.Version != null && e.Version > installed);
                if (!page.HasNextPage || !hasNewer)
                {
                    break;
                }
            }
            return entries.Values.ToList();
        }

        private async Task<CatalogSearchPage> FetchSearchPageAsync(string url, CancellationToken ct)
        {
            await _searchGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (_throttled)
                {
                    throw new CatalogThrottledException();
                }

                var delay = _nextSearchAt - DateTime.UtcNow;
                if (delay > TimeSpan.Zero)
                {
                    await Task.Delay(delay, ct).ConfigureAwait(false);
                }

                var page = await WithRetriesAsync(async () =>
                    CatalogParser.ParseSearch(await GetAsync(url, ct).ConfigureAwait(false)), ct).ConfigureAwait(false);
                _nextSearchAt = DateTime.UtcNow + _spacing;
                return page;
            }
            catch (CatalogThrottledException)
            {
                _throttled = true;
                throw;
            }
            finally
            {
                _searchGate.Release();
            }
        }

        private async Task<CatalogDetail> LoadDetailAsync(string updateId, CancellationToken ct)
        {
            var cached = _ignoreCache ? null : ReadCache<CachedDetail>("detail", updateId, CacheLifetime);
            if (cached != null)
            {
                Interlocked.Increment(ref _cacheHits);
                return cached.ToDetail();
            }

            await _detailGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var detail = await WithRetriesAsync(async () =>
                {
                    var html = await GetAsync(BaseUrl + "ScopedViewInline.aspx?updateid=" + updateId, ct).ConfigureAwait(false);
                    return CatalogParser.ParseDetail(html, updateId);
                }, ct).ConfigureAwait(false);

                WriteCache("detail", updateId, CachedDetail.From(detail));
                return detail;
            }
            finally
            {
                _detailGate.Release();
            }
        }

        private Task<string> GetAsync(string url, CancellationToken ct)
        {
            Interlocked.Increment(ref _requestCount);
            return _http.Get(url, ct);
        }

        private static async Task<T> WithRetriesAsync<T>(Func<Task<T>> action, CancellationToken ct)
        {
            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    return await action().ConfigureAwait(false);
                }
                catch (CatalogThrottledException)
                {
                    throw;
                }
                catch (Exception ex) when ((ex is DriverHttpException || ex is CatalogException) && !ct.IsCancellationRequested)
                {
                    if (attempt >= MaxAttempts)
                    {
                        throw ex as CatalogException ?? new CatalogException("Catalogue injoignable : " + ex.Message, ex);
                    }
                    await Task.Delay(TimeSpan.FromMilliseconds(500 * attempt), ct).ConfigureAwait(false);
                }
            }
        }

        private T ReadCache<T>(string kind, string key, TimeSpan maxAge) where T : class
        {
            try
            {
                var name = CacheName(kind, key);
                if (_cacheDirectory != null)
                {
                    var info = new FileInfo(Path.Combine(_cacheDirectory, name));
                    if (info.Exists && DateTime.UtcNow - info.LastWriteTimeUtc <= maxAge)
                    {
                        return Json.Read<T>(File.ReadAllText(info.FullName));
                    }
                }
                else if (Memory.TryGetValue(name, out var e) && DateTime.UtcNow - e.Key <= maxAge)
                {
                    return Json.Read<T>(e.Value);
                }
            }
            catch { }
            return null;
        }

        private void WriteCache<T>(string kind, string key, T value)
        {
            try
            {
                var name = CacheName(kind, key);
                var json = Json.Write(value);
                if (_cacheDirectory == null)
                {
                    Memory[name] = new KeyValuePair<DateTime, string>(DateTime.UtcNow, json);
                    return;
                }
                Directory.CreateDirectory(_cacheDirectory);
                File.WriteAllText(Path.Combine(_cacheDirectory, name), json);
            }
            // Le cache n'est qu'une économie de requêtes : son échec n'affecte pas le résultat.
            catch { }
        }

        private static string CacheName(string kind, string key)
        {
            using var sha = SHA256.Create();
            var hash = sha.ComputeHash(Encoding.UTF8.GetBytes(key.ToUpperInvariant()));
            // Nom court : Vigie est portable et peut vivre dans un dossier déjà profond.
            return kind + "-" + BitConverter.ToString(hash, 0, 16).Replace("-", "") + ".json";
        }

        private static string Iso(DateTime? d) => d?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "";

        private static DateTime? FromIso(string s) =>
            DateTime.TryParseExact(s, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d : (DateTime?)null;

        // Des dates en texte : JavaScriptSerializer les décalerait d'un fuseau.
        public sealed class CachedEntry
        {
            public string UpdateId { get; set; }
            public string Title { get; set; }
            public string Products { get; set; }
            public string Classification { get; set; }
            public string LastUpdated { get; set; }
            public string Version { get; set; }
            public string Size { get; set; }

            public static CachedEntry From(CatalogEntry e) => new CachedEntry
            {
                UpdateId = e.UpdateId, Title = e.Title, Products = e.Products, Classification = e.Classification,
                LastUpdated = Iso(e.LastUpdated), Version = e.Version?.Text, Size = e.Size,
            };

            public CatalogEntry ToEntry() => new CatalogEntry
            {
                UpdateId = UpdateId, Title = Title, Products = Products, Classification = Classification,
                LastUpdated = FromIso(LastUpdated), Version = DriverVersion.TryParse(Version), Size = Size,
            };
        }

        public sealed class CachedDetail
        {
            public string UpdateId { get; set; }
            public string Architecture { get; set; }
            public string Provider { get; set; }
            public string Manufacturer { get; set; }
            public string DriverClass { get; set; }
            public string Model { get; set; }
            public string Version { get; set; }
            public string VersionDate { get; set; }
            public List<string> HardwareIds { get; set; }

            public static CachedDetail From(CatalogDetail d) => new CachedDetail
            {
                UpdateId = d.UpdateId, Architecture = d.Architecture, Provider = d.Provider, Manufacturer = d.Manufacturer, DriverClass = d.DriverClass,
                Model = d.Model, Version = d.Version?.Text, VersionDate = Iso(d.VersionDate), HardwareIds = d.HardwareIds.ToList(),
            };

            public CatalogDetail ToDetail() => new CatalogDetail
            {
                UpdateId = UpdateId, Architecture = Architecture, Provider = Provider, Manufacturer = Manufacturer, DriverClass = DriverClass,
                Model = Model, Version = DriverVersion.TryParse(Version), VersionDate = FromIso(VersionDate),
                HardwareIds = new HashSet<string>(HardwareIds, StringComparer.OrdinalIgnoreCase),
            };
        }
    }
}

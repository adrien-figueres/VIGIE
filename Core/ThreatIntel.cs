using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Vigie.Core
{
    public enum IntelState { Detected, NoDetection, Unknown, NoKey, BadKey, Quota, Offline, Error, Pending }

    public sealed class IntelSource
    {
        public string Id { get; set; }
        public string Name { get; set; }
        public string KeyPage { get; set; }
        public string Notes { get; set; }
    }

    public sealed class IntelResult
    {
        public IntelSource Source;
        public IntelState State;
        public int? Detected, Total;
        public string Detail, Date, ReportUrl;
        public List<string> Names = new List<string>();
        public List<string> Hits = new List<string>();

        public string Score => Total.HasValue ? (Detected ?? 0) + " / " + Total : "—";
    }

    /// <summary>
    /// Réputation par empreinte. Sources retenues après lecture de leur documentation officielle.
    /// Hybrid Analysis a été écartée : sa documentation n'a pas pu être consultée et l'appel de recherche
    /// a changé en 2025, on ne devine pas. Le dépôt MetaDefender est absent pour la même raison.
    /// </summary>
    public static class ThreatIntel
    {
        public const long MaxUpload = 200L * 1024 * 1024;
        private const long DirectUpload = 32L * 1000 * 1000;
        private const string VtBase = "https://www.virustotal.com/api/v3/";
        private const string MdBase = "https://api.metadefender.com/v4/";
        private const string MbUrl = "https://mb-api.abuse.ch/api/v1/";
        private const string Eicar = "275a021bbfb6489e54d471899f7db9d1663fc695ec2fe2a2c4538aabf651fd0f";

        public static readonly IntelSource VirusTotal = new IntelSource
        {
            Id = "virustotal", Name = "VirusTotal", KeyPage = "https://www.virustotal.com/gui/my-apikey",
            Notes = "Clé gratuite limitée à 4 requêtes par minute et 500 par jour. Selon VirusTotal, elle n'est pas destinée à un usage commercial ni à des flux professionnels qui n'apportent pas de nouveaux fichiers."
        };

        public static readonly IntelSource MetaDefender = new IntelSource
        {
            Id = "metadefender", Name = "MetaDefender Cloud", KeyPage = "https://metadefender.opswat.com/account",
            Notes = "Recherche par empreinte seulement dans Vigie. Quota journalier selon le compte ; une empreinte inconnue compte aussi, à moindre coût."
        };

        public static readonly IntelSource MalwareBazaar = new IntelSource
        {
            Id = "malwarebazaar", Name = "MalwareBazaar", KeyPage = "https://auth.abuse.ch/",
            Notes = "Base abuse.ch d'échantillons malveillants, gratuite en usage raisonnable. Absent de la base ne dit rien du fichier."
        };

        public static readonly IReadOnlyList<IntelSource> Sources = new[] { VirusTotal, MetaDefender, MalwareBazaar };

        /// <summary>Point d'injection des tests : aucun réseau si renseigné.</summary>
        internal static HttpMessageHandler TestHandler;

        private static readonly Lazy<HttpClient> Http = new Lazy<HttpClient>(() =>
        {
            ForceTls();
            // Pas de redirection automatique : une clé ne doit jamais suivre vers un autre hôte.
            var h = new HttpClientHandler { AllowAutoRedirect = false };
            return new HttpClient(h) { Timeout = Timeout.InfiniteTimeSpan };
        });

        private static HttpClient Client => TestHandler != null ? new HttpClient(TestHandler, false) { Timeout = Timeout.InfiniteTimeSpan } : Http.Value;

        private static void ForceTls()
        {
            const SecurityProtocolType Tls13 = (SecurityProtocolType)12288;
            try
            {
                ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12 | Tls13;
            }
            catch (NotSupportedException)
            {
                ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12;
            }
        }

        private static bool ValidHash(string h) => h != null && Regex.IsMatch(h, @"^[0-9a-fA-F]{64}\z");

        private static void Trace(IntelSource s, string what, IntelState st, string note = null)
            => Journal.Note("Réputation " + s.Name + " : " + what, ApiVault.Scrub(Label(st) + (string.IsNullOrEmpty(note) ? "" : " · " + note)),
                st == IntelState.Error || st == IntelState.Offline || st == IntelState.BadKey || st == IntelState.Quota ? JournalLevel.Warning : JournalLevel.Info);

        public static string Label(IntelState s)
        {
            switch (s)
            {
                case IntelState.Detected: return "Détecté";
                case IntelState.NoDetection: return "Aucune détection";
                case IntelState.Unknown: return "Inconnu de ce service";
                case IntelState.NoKey: return "Clé manquante";
                case IntelState.BadKey: return "Clé refusée";
                case IntelState.Quota: return "Quota atteint";
                case IntelState.Offline: return "Service injoignable";
                case IntelState.Pending: return "Analyse en cours";
                default: return "Erreur";
            }
        }

        private sealed class Reply
        {
            public HttpStatusCode Code;
            public string Body = "";
            public bool Network;
            public string Error;
        }

        private static async Task<Reply> Send(HttpRequestMessage req, int seconds, CancellationToken ct)
        {
            // Dernier contrôle unique : aucune requête ne part en clair, quelle qu'en soit l'origine.
            if (req.RequestUri.Scheme != Uri.UriSchemeHttps)
            {
                return new Reply { Network = true, Error = "Adresse non HTTPS refusée." };
            }
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(seconds));
            try
            {
                using var r = await Client.SendAsync(req, cts.Token).ConfigureAwait(false);
                return new Reply { Code = r.StatusCode, Body = await r.Content.ReadAsStringAsync().ConfigureAwait(false) };
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                return new Reply { Network = true, Error = "Délai dépassé." };
            }
            catch (HttpRequestException ex)
            {
                return new Reply { Network = true, Error = ex.InnerException?.Message ?? ex.Message };
            }
        }

        private static HttpRequestMessage Req(HttpMethod m, string url, string header, string key)
        {
            var r = new HttpRequestMessage(m, url);
            r.Headers.TryAddWithoutValidation(header, key);
            r.Headers.UserAgent.ParseAdd("Vigie/1.0");
            return r;
        }

        private static IntelResult Fail(IntelSource s, IntelState st, string detail) => new IntelResult { Source = s, State = st, Detail = detail };

        private static IntelResult Common(IntelSource s, Reply r)
        {
            if (r.Network)
            {
                return Fail(s, IntelState.Offline, ApiVault.Scrub(r.Error) ?? "Pas de réponse.");
            }
            switch ((int)r.Code)
            {
                case 401:
                case 403: return Fail(s, IntelState.BadKey, "Le service a refusé cette clé.");
                case 429: return Fail(s, IntelState.Quota, "Quota dépassé, réessayez plus tard. Aucun résultat n'en découle.");
            }
            if ((int)r.Code >= 500)
            {
                return Fail(s, IntelState.Error, "Le service répond en erreur (" + (int)r.Code + ").");
            }
            return null;
        }

        public static async Task<IntelResult> Lookup(IntelSource s, string sha256, CancellationToken ct)
        {
            if (!ValidHash(sha256))
            {
                return Fail(s, IntelState.Error, "Empreinte invalide.");
            }
            var key = ApiVault.Get(s.Id);
            if (key == null)
            {
                return Fail(s, IntelState.NoKey, ApiVault.IsUnreadable(s.Id) ? "Clé mémorisée illisible depuis ce compte : ressaisissez-la." : "Renseignez une clé dans l'onglet Clés API.");
            }
            IntelResult res;
            try
            {
                res = await LookupCore(s, sha256.ToLowerInvariant(), key, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (!(ex is OperationCanceledException))
            {
                res = Fail(s, IntelState.Error, ApiVault.Scrub(ex.Message));
            }
            Trace(s, "recherche par empreinte", res.State, sha256);
            return res;
        }

        private static async Task<IntelResult> LookupCore(IntelSource s, string hash, string key, CancellationToken ct)
        {
            if (s == VirusTotal)
            {
                await VtTurn(ct).ConfigureAwait(false);
                using var q = Req(HttpMethod.Get, VtBase + "files/" + hash, "x-apikey", key);
                var r = await Send(q, 30, ct).ConfigureAwait(false);
                return Common(s, r) ?? (r.Code == HttpStatusCode.NotFound ? Unknown(s) : ParseVt(r.Body, hash));
            }
            if (s == MetaDefender)
            {
                using var q = Req(HttpMethod.Get, MdBase + "hash/" + hash, "apikey", key);
                var r = await Send(q, 30, ct).ConfigureAwait(false);
                return Common(s, r) ?? (r.Code == HttpStatusCode.NotFound ? Unknown(s) : ParseMd(r.Body, hash));
            }
            using (var q = Req(HttpMethod.Post, MbUrl, "Auth-Key", key))
            {
                q.Content = new FormUrlEncodedContent(new[] { new KeyValuePair<string, string>("query", "get_info"), new KeyValuePair<string, string>("hash", hash) });
                var r = await Send(q, 30, ct).ConfigureAwait(false);
                return Common(s, r) ?? ParseBazaar(r.Body, hash);
            }
        }

        private static IntelResult Unknown(IntelSource s) => new IntelResult { Source = s, State = IntelState.Unknown, Detail = "Empreinte absente de cette base. Ce n'est pas un verdict : le fichier peut être rare, récent ou ciblé." };

        // ---------- Lecture des réponses ----------

        private static Row Root(string json) => Json.ToRows(json).FirstOrDefault();

        private static string Unix(Row r, string k)
        {
            var v = r.L(k);
            return v <= 0 ? null : DateTimeOffset.FromUnixTimeSeconds(v).LocalDateTime.ToString("d MMM yyyy HH:mm");
        }

        internal static IntelResult ParseVt(string json, string hash)
        {
            var res = new IntelResult { Source = VirusTotal, ReportUrl = "https://www.virustotal.com/gui/file/" + hash };
            var a = Root(json)?.Rows("data").FirstOrDefault()?.Rows("attributes").FirstOrDefault();
            var stats = a?.Rows("last_analysis_stats").FirstOrDefault();
            if (stats == null)
            {
                res.State = IntelState.Error;
                res.Detail = "Réponse illisible.";
                return res;
            }
            int mal = (int)stats.L("malicious"), sus = (int)stats.L("suspicious"), und = (int)stats.L("undetected"), harm = (int)stats.L("harmless");
            res.Detected = mal + sus;
            res.Total = mal + sus + und + harm;
            res.State = res.Total == 0 ? IntelState.Pending : res.Detected > 0 ? IntelState.Detected : IntelState.NoDetection;
            res.Date = Unix(a, "last_analysis_date");
            res.Detail = mal + " malveillant(s), " + sus + " suspect(s)" + (a.L("reputation") != 0 ? " · réputation " + a.L("reputation") : "") +
                (a.S("first_submission_date").Length > 0 ? " · vu pour la première fois " + Unix(a, "first_submission_date") : "");
            res.Names = (Json.Strings(a["names"]) ?? new string[0]).Take(12).ToList();
            if (a.S("meaningful_name").Length > 0 && !res.Names.Contains(a.S("meaningful_name")))
            {
                res.Names.Insert(0, a.S("meaningful_name"));
            }
            if (a["last_analysis_results"] is Dictionary<string, object> engines)
            {
                res.Hits = engines.Where(e => e.Value is Dictionary<string, object> d && (Str(d, "category") == "malicious" || Str(d, "category") == "suspicious"))
                    .Select(e => e.Key + " : " + (Str((Dictionary<string, object>)e.Value, "result") ?? Str((Dictionary<string, object>)e.Value, "category")))
                    .OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList();
            }
            return res;
        }

        private static string Str(Dictionary<string, object> d, string k) => d.TryGetValue(k, out var v) ? v?.ToString() : null;

        internal static IntelResult ParseMd(string json, string hash)
        {
            var res = new IntelResult { Source = MetaDefender, ReportUrl = null };
            var root = Root(json);
            var sr = root?.Rows("scan_results").FirstOrDefault();
            if (sr == null || sr["total_avs"] == null)
            {
                res.State = IntelState.Error;
                res.Detail = "Réponse illisible.";
                return res;
            }
            res.Detected = (int)sr.L("total_detected_avs");
            res.Total = (int)sr.L("total_avs");
            var code = sr["scan_all_result_i"] == null ? -1 : (int)sr.L("scan_all_result_i");
            res.State = code == 254 || code == 255 ? IntelState.Pending : res.Detected > 0 || code == 1 ? IntelState.Detected : IntelState.NoDetection;
            res.Date = sr.S("start_time").Length > 0 && DateTime.TryParse(sr.S("start_time"), out var t) ? t.ToLocalTime().ToString("d MMM yyyy HH:mm") : null;
            var name = root.Rows("file_info").FirstOrDefault()?.S("display_name");
            if (!string.IsNullOrEmpty(name))
            {
                res.Names.Add(name);
            }
            res.Detail = res.State == IntelState.Pending ? "Analyse encore en cours chez OPSWAT." : "Résultat global : " + (sr.S("scan_all_result_a").Length > 0 ? sr.S("scan_all_result_a") : "code " + code);
            if (sr["scan_details"] is Dictionary<string, object> engines)
            {
                res.Hits = engines.Where(e => e.Value is Dictionary<string, object> d && !string.IsNullOrEmpty(Str(d, "threat_found")))
                    .Select(e => e.Key + " : " + Str((Dictionary<string, object>)e.Value, "threat_found"))
                    .OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList();
            }
            return res;
        }

        internal static IntelResult ParseBazaar(string json, string hash)
        {
            var res = new IntelResult { Source = MalwareBazaar };
            var root = Root(json);
            var st = root?.S("query_status") ?? "";
            if (root == null)
            {
                res.State = IntelState.Error;
                res.Detail = "Réponse illisible.";
                return res;
            }
            if (st == "hash_not_found")
            {
                return Unknown(MalwareBazaar);
            }
            if (st.IndexOf("auth", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return Fail(MalwareBazaar, IntelState.BadKey, "Le service a refusé cette clé.");
            }
            if (st != "ok")
            {
                res.State = IntelState.Error;
                res.Detail = "Réponse du service : " + Regex.Replace(st, @"[^\w\- ]", "");
                return res;
            }
            var d = root.Rows("data").FirstOrDefault();
            if (d == null)
            {
                res.State = IntelState.Error;
                res.Detail = "Réponse illisible.";
                return res;
            }
            res.State = IntelState.Detected;
            res.ReportUrl = "https://bazaar.abuse.ch/sample/" + hash + "/";
            res.Date = d.S("last_seen").Length > 0 ? d.S("last_seen") + " UTC" : d.S("first_seen") + " UTC";
            res.Detail = "Présent dans une base d'échantillons malveillants" + (d.S("signature").Length > 0 ? " · famille " + d.S("signature") : "");
            if (d.S("file_name").Length > 0)
            {
                res.Names.Add(d.S("file_name"));
            }
            res.Hits = Json.Strings(d["tags"]).Select(t => "Étiquette : " + t).ToList();
            return res;
        }

        // ---------- Test de clé ----------

        public static async Task<IntelResult> TestKey(IntelSource s, CancellationToken ct)
        {
            var key = ApiVault.Get(s.Id);
            if (key == null)
            {
                return Fail(s, IntelState.NoKey, "Aucune clé à tester.");
            }
            IntelResult res;
            if (s == MetaDefender)
            {
                using var q = Req(HttpMethod.Get, MdBase + "apikey/", "apikey", key);
                var r = await Send(q, 20, ct).ConfigureAwait(false);
                res = Common(s, r) ?? new IntelResult { Source = s, State = r.Code == HttpStatusCode.OK ? IntelState.NoDetection : IntelState.Error, Detail = r.Code == HttpStatusCode.OK ? "Clé acceptée." : "Réponse inattendue (" + (int)r.Code + ")." };
            }
            else
            {
                // Empreinte de la mire EICAR : publique, elle ne révèle rien du poste.
                res = await LookupCore(s, Eicar, key, ct).ConfigureAwait(false);
                if (res.State != IntelState.BadKey && res.State != IntelState.Quota && res.State != IntelState.Offline && res.State != IntelState.Error)
                {
                    res.State = IntelState.NoDetection;
                    res.Detail = "Clé acceptée.";
                }
            }
            Trace(s, "test de clé", res.State);
            return res;
        }

        // ---------- Envoi VirusTotal ----------

        // Fenêtre glissante : 4 requêtes par minute, plafond de la clé gratuite.
        private static readonly Queue<DateTime> VtCalls = new Queue<DateTime>();
        private static readonly SemaphoreSlim VtLock = new SemaphoreSlim(1, 1);
        internal static TimeSpan VtWindow = TimeSpan.FromSeconds(61);
        internal static TimeSpan PollEvery = TimeSpan.FromSeconds(30);

        private static async Task VtTurn(CancellationToken ct)
        {
            await VtLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                while (VtCalls.Count > 0 && DateTime.UtcNow - VtCalls.Peek() > VtWindow)
                {
                    VtCalls.Dequeue();
                }
                if (VtCalls.Count >= 4)
                {
                    var wait = VtWindow - (DateTime.UtcNow - VtCalls.Peek());
                    if (wait > TimeSpan.Zero)
                    {
                        await Task.Delay(wait, ct).ConfigureAwait(false);
                    }
                    VtCalls.Dequeue();
                }
                VtCalls.Enqueue(DateTime.UtcNow);
            }
            finally
            {
                VtLock.Release();
            }
        }

        /// <summary>
        /// Envoie le fichier à VirusTotal et suit l'analyse. Le nom d'origine ne part pas : il peut être aussi
        /// révélateur que le contenu. L'appelant a recueilli le consentement explicite avant d'appeler ceci.
        /// </summary>
        public static async Task<IntelResult> UploadToVirusTotal(string path, string sha256, Action<string> status, CancellationToken ct)
        {
            try
            {
                return await Upload(path, sha256, status, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (!(ex is OperationCanceledException))
            {
                var r = Fail(VirusTotal, IntelState.Error, ApiVault.Scrub(ex.Message));
                Trace(VirusTotal, "envoi de fichier", r.State, r.Detail);
                return r;
            }
        }

        private static async Task<IntelResult> Upload(string path, string sha256, Action<string> status, CancellationToken ct)
        {
            var s = VirusTotal;
            var key = ApiVault.Get(s.Id);
            if (key == null)
            {
                return Fail(s, IntelState.NoKey, "Renseignez une clé dans l'onglet Clés API.");
            }
            if (!ValidHash(sha256))
            {
                return Fail(s, IntelState.Error, "Empreinte invalide.");
            }
            var size = new FileInfo(path).Length;
            if (size > MaxUpload)
            {
                return Fail(s, IntelState.Error, "Fichier trop gros : limite de " + Fmt.Size(MaxUpload) + ".");
            }

            var url = VtBase + "files";
            if (size > DirectUpload)
            {
                status?.Invoke("Demande d'une adresse d'envoi…");
                await VtTurn(ct).ConfigureAwait(false);
                using var q = Req(HttpMethod.Get, VtBase + "files/upload_url", "x-apikey", key);
                var r = await Send(q, 30, ct).ConfigureAwait(false);
                var bad = Common(s, r);
                if (bad != null)
                {
                    return bad;
                }
                url = UploadTarget(Root(r.Body)?.S("data"));
                if (url == null)
                {
                    return Fail(s, IntelState.Error, "Adresse d'envoi refusée.");
                }
            }

            status?.Invoke("Envoi de " + Fmt.Size(size) + "…");
            await VtTurn(ct).ConfigureAwait(false);
            string id;
            using (var fs = FileForensics.OpenShared(path, 64 * 1024, FileOptions.SequentialScan))
            using (var req = Req(HttpMethod.Post, url, "x-apikey", key))
            using (var form = new MultipartFormDataContent())
            {
                var c = new StreamContent(fs, 64 * 1024);
                c.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
                form.Add(c, "file", "sample" + SafeExt(path));
                req.Content = form;
                var r = await Send(req, 900, ct).ConfigureAwait(false);
                var bad = Common(s, r);
                if (bad != null)
                {
                    return bad;
                }
                id = Root(r.Body)?.Rows("data").FirstOrDefault()?.S("id");
                if (string.IsNullOrEmpty(id) || !Regex.IsMatch(id, @"^[A-Za-z0-9=_\-]+\z"))
                {
                    return Fail(s, IntelState.Error, "Réponse d'envoi illisible.");
                }
            }
            Trace(s, "fichier envoyé, " + Fmt.Size(size), IntelState.Pending, sha256);

            for (var i = 0; i < 40; i++)
            {
                status?.Invoke("Analyse en cours chez VirusTotal, nouvelle lecture dans " + (int)PollEvery.TotalSeconds + " s…");
                await Task.Delay(PollEvery, ct).ConfigureAwait(false);
                await VtTurn(ct).ConfigureAwait(false);
                using var q = Req(HttpMethod.Get, VtBase + "analyses/" + id, "x-apikey", key);
                var r = await Send(q, 30, ct).ConfigureAwait(false);
                if (r.Code == (HttpStatusCode)429)
                {
                    await Task.Delay(TimeSpan.FromSeconds(60), ct).ConfigureAwait(false);
                    continue;
                }
                var bad = Common(s, r);
                if (bad != null)
                {
                    return bad;
                }
                var st = Root(r.Body)?.Rows("data").FirstOrDefault()?.Rows("attributes").FirstOrDefault()?.S("status");
                if (st == "completed")
                {
                    return await Lookup(s, sha256, ct).ConfigureAwait(false);
                }
            }
            return new IntelResult { Source = s, State = IntelState.Pending, ReportUrl = "https://www.virustotal.com/gui/file/" + sha256, Detail = "Analyse toujours en cours : consultez le rapport plus tard." };
        }

        /// <summary>La doc montre une adresse en http : on la remonte en https, et seul virustotal.com est accepté pour recevoir la clé.</summary>
        internal static string UploadTarget(string url)
        {
            if (string.IsNullOrEmpty(url) || !Uri.TryCreate(url, UriKind.Absolute, out var u))
            {
                return null;
            }
            if (!u.Host.Equals("www.virustotal.com", StringComparison.OrdinalIgnoreCase) && !u.Host.EndsWith(".virustotal.com", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }
            return new UriBuilder(u) { Scheme = Uri.UriSchemeHttps, Port = -1 }.Uri.AbsoluteUri;
        }

        private static string SafeExt(string path)
        {
            var e = Path.GetExtension(path);
            return Regex.IsMatch(e ?? "", @"^\.[A-Za-z0-9]{1,8}\z") ? e : ".bin";
        }

        /// <summary>Synthèse volontairement prudente : elle ne dit jamais qu'un fichier est sain.</summary>
        public static string Summary(IReadOnlyCollection<IntelResult> r)
        {
            if (r.Count == 0)
            {
                return "Aucune recherche lancée. Rien ne quitte le poste sans votre clic.";
            }
            var det = r.Where(x => x.State == IntelState.Detected).ToList();
            var clean = r.Count(x => x.State == IntelState.NoDetection);
            var failed = r.Count(x => x.State == IntelState.NoKey || x.State == IntelState.BadKey || x.State == IntelState.Quota || x.State == IntelState.Offline || x.State == IntelState.Error);
            string t;
            if (det.Count > 0)
            {
                t = "Détection signalée par " + string.Join(", ", det.Select(x => x.Source.Name)) + ". Ne pas exécuter ce fichier avant d'avoir examiné le rapport.";
            }
            else if (clean > 0)
            {
                t = "Aucune détection à ce jour. Cela ne prouve pas que le fichier est sain : un logiciel malveillant récent ou ciblé peut passer inaperçu.";
            }
            else if (r.All(x => x.State == IntelState.Unknown))
            {
                t = "Empreinte inconnue partout. Ce n'est ni bon ni mauvais signe : personne n'a encore soumis ce fichier.";
            }
            else
            {
                t = "Pas de résultat exploitable.";
            }
            if (failed > 0)
            {
                t += " " + failed + " source(s) n'ont pas répondu : le tableau est incomplet.";
            }
            return t;
        }
    }
}

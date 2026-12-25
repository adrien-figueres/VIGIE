using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Vigie.Core.Virt
{
    /// <summary>Message destiné à l'utilisateur : le téléchargement a été refusé pour une raison de sécurité ou d'espace.</summary>
    public sealed class IsoRefused : Exception
    {
        public IsoRefused(string message) : base(message) { }
    }

    /// <summary>
    /// Téléchargement vérifié. Pas d'empreinte, pas de téléchargement, et tout fichier non conforme est supprimé.
    /// Limite assumée : sans contrôle GPG, l'empreinte prouve que le fichier est celui publié par le domaine officiel, pas davantage.
    /// </summary>
    public static class IsoFetcher
    {
        private const string UserAgent = "Vigie";
        private const int MaxRedirects = 6;
        private const int MaxSumsBytes = 256 * 1024;
        private const long MaxIsoBytes = 20L * 1024 * 1024 * 1024;
        // Timeout et ReadWriteTimeout n'agissent pas sur les appels asynchrones : un serveur muet bloquerait sans fin.
        private const int AnswerMs = 30000;
        private const int StallMs = 20000;
        private const int MaxResumes = 5;
        private const int ReportMs = 250;

        /// <summary>HTTPS, port standard, sans identifiants, et hôte exact ou sous-domaine d'une entrée à point initial. « * » admet tout hôte, réservé à un fichier dont l'empreinte est déjà connue.</summary>
        public static bool IsAllowed(Uri u, string[] hosts) =>
            u != null && u.IsAbsoluteUri && u.Scheme == Uri.UriSchemeHttps && u.IsDefaultPort && string.IsNullOrEmpty(u.UserInfo)
            && hosts.Any(h => h == "*" || (h.StartsWith(".", StringComparison.Ordinal)
                ? u.IdnHost.EndsWith(h, StringComparison.OrdinalIgnoreCase) && u.IdnHost.Length > h.Length
                : string.Equals(u.IdnHost, h, StringComparison.OrdinalIgnoreCase)));

        private static async Task<HttpWebResponse> Follow(string url, string[] hosts, CancellationToken ct, long from = 0)
        {
            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            var u = new Uri(url);
            for (var i = 0; i <= MaxRedirects; i++)
            {
                ct.ThrowIfCancellationRequested();
                if (!IsAllowed(u, hosts))
                {
                    throw new IsoRefused("Adresse hors de la liste autorisée : " + u.Host + ". Téléchargement refusé.");
                }
                var q = (HttpWebRequest)WebRequest.Create(u);
                q.AllowAutoRedirect = false;
                q.UserAgent = UserAgent;
                if (from > 0)
                {
                    q.AddRange(from);
                }
                HttpWebResponse a;
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
                limit.CancelAfter(AnswerMs);
                using (limit.Token.Register(q.Abort))
                {
                    try
                    {
                        a = (HttpWebResponse)await q.GetResponseAsync().ConfigureAwait(false);
                    }
                    catch (WebException ex) when (ex.Response is HttpWebResponse e && (int)e.StatusCode >= 300 && (int)e.StatusCode < 400)
                    {
                        a = e;
                    }
                    catch (WebException) when (ct.IsCancellationRequested)
                    {
                        throw new OperationCanceledException(ct);
                    }
                    catch (WebException) when (limit.IsCancellationRequested)
                    {
                        throw new IsoRefused("Le serveur " + u.Host + " ne répond pas.");
                    }
                    catch (WebException ex)
                    {
                        throw new IsoRefused("Serveur injoignable ou réponse refusée : " + ex.Message);
                    }
                }
                var code = (int)a.StatusCode;
                if (code < 300 || code >= 400)
                {
                    return a;
                }
                var loc = a.Headers["Location"];
                a.Dispose();
                if (string.IsNullOrEmpty(loc))
                {
                    throw new IsoRefused("Redirection sans destination.");
                }
                u = new Uri(u, loc);
            }
            throw new IsoRefused("Trop de redirections.");
        }

        /// <summary>Lit le fichier d'empreintes, uniquement depuis son hôte officiel, et en déduit la dernière version.</summary>
        public static async Task<OsRelease> Resolve(OsEntry os, CancellationToken ct) =>
            OsCatalog.Pick(os, await ReadText(os.Sums, ct).ConfigureAwait(false))
                ?? throw new IsoRefused("Aucune empreinte publiée pour " + os.Title + " : téléchargement refusé.");

        /// <summary>Petit fichier de référence, lu sur son hôte exact, sans redirection vers un tiers.</summary>
        internal static async Task<string> ReadText(string url, CancellationToken ct)
        {
            using var a = await Follow(url, new[] { new Uri(url).Host }, ct).ConfigureAwait(false);
            using var s = a.GetResponseStream();
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(AnswerMs);
            using var abort = limit.Token.Register(a.Close);
            var buf = new byte[MaxSumsBytes];
            var got = 0;
            try
            {
                int n;
                while (got < buf.Length && (n = await s.ReadAsync(buf, got, buf.Length - got, ct).ConfigureAwait(false)) > 0)
                {
                    got += n;
                }
            }
            catch (Exception ex) when (ex is IOException || ex is WebException || ex is ObjectDisposedException)
            {
                if (ct.IsCancellationRequested)
                {
                    throw new OperationCanceledException(ct);
                }
                throw new IsoRefused("Lecture des empreintes interrompue : " + ex.Message);
            }
            return Encoding.UTF8.GetString(buf, 0, got);
        }

        /// <summary>Retourne le chemin de l'ISO vérifié. Un fichier déjà présent et conforme est réutilisé.</summary>
        public static async Task<string> Get(OsEntry os, OsRelease r, string folder, Action<string> log, CancellationToken ct, IProgress<(long Got, long Total)> progress = null)
        {
            if (!OsCatalog.IsSafeFile(r.File))
            {
                throw new IsoRefused("Nom de fichier refusé : " + r.File);
            }
            Directory.CreateDirectory(folder);
            var path = Path.Combine(folder, r.File);
            if (File.Exists(path))
            {
                log("Fichier déjà présent, contrôle de l'empreinte.");
                if (await HashOf(path, r.Hash, ct).ConfigureAwait(false) == r.Hash)
                {
                    return path;
                }
                throw new IsoRefused("Le fichier " + path + " existe mais ne correspond pas à l'empreinte officielle. Supprimez-le puis recommencez.");
            }

            var part = path + ".part";
            var stalled = false;
            try
            {
                string hash;
                using (var output = new FileStream(part, FileMode.Create, FileAccess.Write, FileShare.None))
                using (var sha = Hasher(r.Hash))
                {
                    var buf = new byte[1 << 20];
                    var clock = Stopwatch.StartNew();
                    long size = 0, total = 0, nextLog = 0, nextReport = 0;
                    // Un serveur peut se taire en plein fichier, comme le CDN de Rocky : la suite est redemandée, et l'empreinte finale couvre le tout.
                    for (var resumes = 0; ; resumes++)
                    {
                        stalled = false;
                        using var a = await Follow(r.Url, os.IsoHosts, ct, total).ConfigureAwait(false);
                        if ((int)a.StatusCode >= 400)
                        {
                            throw new IsoRefused("Le serveur répond " + (int)a.StatusCode + ".");
                        }
                        if (resumes == 0)
                        {
                            size = a.ContentLength;
                            if (size > MaxIsoBytes)
                            {
                                throw new IsoRefused("Fichier anormalement volumineux : téléchargement refusé.");
                            }
                            if (size > 0 && new DriveInfo(Path.GetPathRoot(folder)).AvailableFreeSpace < size + (1L << 30))
                            {
                                throw new IsoRefused("Espace disque insuffisant pour " + r.File + ".");
                            }
                            log("Source : " + a.ResponseUri.Host);
                        }
                        else if (total > 0 && a.StatusCode != HttpStatusCode.PartialContent)
                        {
                            throw new IsoRefused("Le serveur ne répond plus et ne sait pas reprendre : téléchargement abandonné.");
                        }

                        using var stall = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        try
                        {
                            using var input = a.GetResponseStream();
                            using (stall.Token.Register(() =>
                            {
                                stalled = !ct.IsCancellationRequested;
                                a.Close();
                            }))
                            {
                                int n;
                                stall.CancelAfter(StallMs);
                                while ((n = await input.ReadAsync(buf, 0, buf.Length, ct).ConfigureAwait(false)) > 0)
                                {
                                    stall.CancelAfter(StallMs);
                                    await output.WriteAsync(buf, 0, n, ct).ConfigureAwait(false);
                                    sha.TransformBlock(buf, 0, n, null, 0);
                                    total += n;
                                    if (total > MaxIsoBytes)
                                    {
                                        throw new IsoRefused("Fichier anormalement volumineux : téléchargement refusé.");
                                    }
                                    if (size > 0 && total >= nextLog)
                                    {
                                        log((total * 100 / size) + " % de " + (size >> 20) + " Mo");
                                        nextLog = total + size / 10;
                                    }
                                    if (clock.ElapsedMilliseconds >= nextReport)
                                    {
                                        progress?.Report((total, size));
                                        nextReport = clock.ElapsedMilliseconds + ReportMs;
                                    }
                                }
                            }
                            break;
                        }
                        catch (Exception ex) when ((ex is IOException || ex is WebException || ex is ObjectDisposedException) && stalled && resumes < MaxResumes)
                        {
                            log("Le serveur ne répond plus à " + (total >> 20) + " Mo : reprise.");
                        }
                    }
                    if (size > 0 && total != size)
                    {
                        throw new IsoRefused("Téléchargement incomplet.");
                    }
                    sha.TransformFinalBlock(new byte[0], 0, 0);
                    hash = Hex(sha.Hash);
                }

                if (hash != r.Hash)
                {
                    throw new IsoRefused("L'empreinte du fichier ne correspond pas à celle publiée : fichier supprimé.");
                }
                log("Empreinte conforme : " + hash);
                File.Move(part, path);
                return path;
            }
            catch (Exception ex) when (ex is IOException || ex is WebException || ex is ObjectDisposedException)
            {
                if (ct.IsCancellationRequested)
                {
                    throw new OperationCanceledException(ct);
                }
                throw new IsoRefused(stalled ? "Le serveur ne répond plus : téléchargement abandonné." : "Téléchargement interrompu : " + ex.Message);
            }
            finally
            {
                try
                {
                    if (File.Exists(part))
                    {
                        File.Delete(part);
                    }
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { }
            }
        }

        private static HashAlgorithm Hasher(string expected) => expected.Length == 128 ? SHA512.Create() : (HashAlgorithm)SHA256.Create();

        private static Task<string> HashOf(string path, string expected, CancellationToken ct) => Task.Run(() =>
        {
            using var f = File.OpenRead(path);
            using var sha = Hasher(expected);
            return Hex(sha.ComputeHash(f));
        }, ct);

        private static string Hex(byte[] b) => string.Concat(b.Select(x => x.ToString("x2")));
    }
}

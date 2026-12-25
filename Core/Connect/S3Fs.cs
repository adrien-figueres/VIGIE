using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;

namespace Vigie.Core.Connect
{
    /// <summary>
    /// Amazon S3 et services compatibles, signés en AWS Signature V4. Les chemins vus par l'explorateur sont « /seau/préfixe/ » ;
    /// « / » liste les seaux du compte. HTTPS imposé sauf demande explicite, certificat validé par Windows.
    /// La clé secrète ne sert qu'à dériver la clé de signature : elle ne part jamais sur le réseau ni dans un message.
    /// </summary>
    public sealed class S3Fs : IRemoteFs
    {
        private const int MaxEntries = 10000;
        private const long MaxPut = 5L * 1024 * 1024 * 1024;
        private const string EmptyHash = "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855";
        private static readonly HttpClient Http = new HttpClient(new HttpClientHandler { UseProxy = true, AllowAutoRedirect = false }) { Timeout = Timeout.InfiniteTimeSpan };

        private readonly string _endpoint, _region, _bucket, _access, _secret, _token, _scheme;
        private readonly bool _pathStyle;

        public string Title { get; }

        public S3Fs(ConnEntry e)
        {
            _endpoint = e.Opt("endpoint", "s3.amazonaws.com").Trim();
            if (!ConnCheck.IsHost(_endpoint))
            {
                throw new ArgumentException("Point d'accès S3 refusé : nom d'hôte seul, sans https:// ni port.");
            }
            _region = e.Opt("region", "us-east-1").Trim();
            if (!System.Text.RegularExpressions.Regex.IsMatch(_region, @"^[a-z0-9\-]{2,32}\z"))
            {
                throw new ArgumentException("Région S3 refusée.");
            }
            _bucket = e.Opt("bucket").Trim();
            if (_bucket.Length > 0 && !IsBucket(_bucket))
            {
                throw new ArgumentException("Nom de seau refusé.");
            }
            _access = e.Opt("accesskey").Trim();
            _secret = e.Secret(ConnKeys.SecretKey);
            _token = e.Secret(ConnKeys.Token);
            if (_access.Length == 0 || string.IsNullOrEmpty(_secret))
            {
                throw new ArgumentException("Clé d'accès et clé secrète S3 requises.");
            }
            _pathStyle = e.Flag("pathstyle");
            _scheme = e.Flag("http") ? "http" : "https";
            Title = e.Name;
        }

        private static bool IsBucket(string b) => System.Text.RegularExpressions.Regex.IsMatch(b, @"^[a-z0-9][a-z0-9.\-]{1,61}[a-z0-9]\z");

        public Task<string> Home(CancellationToken ct = default) => Task.FromResult(_bucket.Length > 0 ? "/" + _bucket + "/" : "/");

        public async Task<List<RemoteItem>> List(string path, CancellationToken ct = default)
        {
            var (bucket, prefix) = Split(path);
            if (bucket == null)
            {
                return await Buckets(ct).ConfigureAwait(false);
            }

            var items = new List<RemoteItem>();
            string token = null;
            do
            {
                var q = new SortedDictionary<string, string>(StringComparer.Ordinal) { ["list-type"] = "2", ["delimiter"] = "/", ["prefix"] = prefix };
                if (token != null)
                {
                    q["continuation-token"] = token;
                }
                token = null;
                var doc = await Xml(HttpMethod.Get, bucket, "", q, ct).ConfigureAwait(false);
                foreach (XmlNode n in Nodes(doc, "Contents"))
                {
                    var key = Child(n, "Key");
                    if (key == null || key == prefix || !key.StartsWith(prefix, StringComparison.Ordinal))
                    {
                        continue;
                    }
                    var name = key.Substring(prefix.Length);
                    if (name.Length == 0 || name.IndexOf('/') >= 0)
                    {
                        continue;
                    }
                    long.TryParse(Child(n, "Size"), NumberStyles.None, CultureInfo.InvariantCulture, out var size);
                    items.Add(new RemoteItem { Name = name, Path = "/" + bucket + "/" + key, Size = size, Modified = Date(Child(n, "LastModified")) });
                }
                foreach (XmlNode n in Nodes(doc, "CommonPrefixes"))
                {
                    var p = Child(n, "Prefix");
                    if (p == null || !p.StartsWith(prefix, StringComparison.Ordinal))
                    {
                        continue;
                    }
                    var name = p.Substring(prefix.Length).TrimEnd('/');
                    if (name.Length == 0 || name.IndexOf('/') >= 0)
                    {
                        continue;
                    }
                    items.Add(new RemoteItem { Name = name, Path = "/" + bucket + "/" + p, Dir = true });
                }
                if (Child(doc.DocumentElement, "IsTruncated") == "true")
                {
                    token = Child(doc.DocumentElement, "NextContinuationToken");
                }
            }
            while (token != null && items.Count < MaxEntries);
            return items.OrderByDescending(i => i.Dir).ThenBy(i => i.Name, StringComparer.OrdinalIgnoreCase).ToList();
        }

        private async Task<List<RemoteItem>> Buckets(CancellationToken ct)
        {
            var doc = await Xml(HttpMethod.Get, null, "", new SortedDictionary<string, string>(StringComparer.Ordinal), ct).ConfigureAwait(false);
            return Nodes(doc, "Bucket").Select(n => Child(n, "Name")).Where(b => b != null && IsBucket(b))
                .Select(b => new RemoteItem { Name = b, Path = "/" + b + "/", Dir = true })
                .OrderBy(i => i.Name, StringComparer.Ordinal).Take(MaxEntries).ToList();
        }

        public async Task Download(RemoteItem item, string localFile, IProgress<long> progress, CancellationToken ct)
        {
            if (item.Dir)
            {
                throw new IOException("Seuls les fichiers se téléchargent.");
            }
            var (bucket, key) = Split(item.Path);
            if (bucket == null || key.Length == 0)
            {
                throw new IOException("Chemin S3 invalide.");
            }
            var part = localFile + ".part";
            var ok = false;
            try
            {
                using (var resp = await Send(HttpMethod.Get, bucket, key, null, null, EmptyHash, null, ct, HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false))
                using (var src = await resp.Content.ReadAsStreamAsync().ConfigureAwait(false))
                using (var dst = new FileStream(part, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    var buf = new byte[64 * 1024];
                    long done = 0;
                    int n;
                    while ((n = await src.ReadAsync(buf, 0, buf.Length, ct).ConfigureAwait(false)) > 0)
                    {
                        await dst.WriteAsync(buf, 0, n, ct).ConfigureAwait(false);
                        done += n;
                        progress?.Report(done);
                    }
                }
                ok = true;
            }
            finally
            {
                if (!ok)
                {
                    TryDelete(part);
                }
            }
            if (File.Exists(localFile))
            {
                File.Delete(localFile);
            }
            File.Move(part, localFile);
        }

        public async Task<string> Upload(string localFile, string remoteDir, IProgress<long> progress, CancellationToken ct)
        {
            var (bucket, prefix) = Split(remoteDir);
            if (bucket == null)
            {
                throw new IOException("Ouvrez d'abord un seau : un fichier ne peut pas être déposé à la racine du compte.");
            }
            var key = prefix + CheckName(Path.GetFileName(localFile));
            var length = new FileInfo(localFile).Length;
            if (length > MaxPut)
            {
                throw new IOException("Fichier de plus de 5 Go : S3 exige alors un envoi en plusieurs parties, que Vigie ne fait pas encore.");
            }

            string hash;
            using (var f = new FileStream(localFile, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (var sha = SHA256.Create())
            {
                hash = Hex(sha.ComputeHash(f));
            }

            using var file = new FileStream(localFile, FileMode.Open, FileAccess.Read, FileShare.Read);
            var content = new ProgressContent(file, progress, length);
            using var resp = await Send(HttpMethod.Put, bucket, key, null, null, hash, content, ct).ConfigureAwait(false);
            return "/" + bucket + "/" + key;
        }

        public async Task MakeDir(string parent, string name, CancellationToken ct = default)
        {
            var (bucket, prefix) = Split(parent);
            if (bucket == null)
            {
                throw new IOException("Les seaux se créent depuis la console du fournisseur.");
            }
            var content = new ByteArrayContent(new byte[0]);
            using var resp = await Send(HttpMethod.Put, bucket, prefix + CheckName(name) + "/", null, null, EmptyHash, content, ct).ConfigureAwait(false);
        }

        public async Task Delete(RemoteItem item, CancellationToken ct = default)
        {
            var (bucket, key) = Split(item.Path);
            if (bucket == null || key.Length == 0)
            {
                throw new IOException("Un seau se supprime depuis la console du fournisseur.");
            }
            if (item.Dir)
            {
                var q = new SortedDictionary<string, string>(StringComparer.Ordinal) { ["list-type"] = "2", ["prefix"] = key, ["max-keys"] = "2" };
                var doc = await Xml(HttpMethod.Get, bucket, "", q, ct).ConfigureAwait(false);
                if (Nodes(doc, "Contents").Select(n => Child(n, "Key")).Any(k => k != key))
                {
                    throw new IOException("Le dossier « " + item.Name + " » n'a pas pu être supprimé : il doit être vide.");
                }
            }
            using var resp = await Send(HttpMethod.Delete, bucket, key, null, null, EmptyHash, null, ct).ConfigureAwait(false);
        }

        public async Task Rename(RemoteItem item, string newName, CancellationToken ct = default)
        {
            if (item.Dir)
            {
                throw new IOException("S3 ne sait pas renommer un dossier : seuls les fichiers se renomment.");
            }
            var (bucket, key) = Split(item.Path);
            if (bucket == null || key.Length == 0)
            {
                throw new IOException("Chemin S3 invalide.");
            }
            var cut = key.LastIndexOf('/');
            var target = (cut >= 0 ? key.Substring(0, cut + 1) : "") + CheckName(newName);
            if (target == key)
            {
                return;
            }
            var headers = new SortedDictionary<string, string>(StringComparer.Ordinal) { ["x-amz-copy-source"] = "/" + bucket + "/" + EncodePath(key) };
            using (var copy = await Send(HttpMethod.Put, bucket, target, null, headers, EmptyHash, new ByteArrayContent(new byte[0]), ct).ConfigureAwait(false))
            {
                // Une copie peut échouer avec un code 200 : l'erreur est alors dans le corps.
                var body = await copy.Content.ReadAsStringAsync().ConfigureAwait(false);
                if (body.IndexOf("<Error>", StringComparison.Ordinal) >= 0)
                {
                    throw new IOException(ErrorText(body, copy.StatusCode));
                }
            }
            using var del = await Send(HttpMethod.Delete, bucket, key, null, null, EmptyHash, null, ct).ConfigureAwait(false);
        }

        public string Parent(string path)
        {
            var p = (path ?? "").TrimEnd('/');
            if (p.Length == 0)
            {
                return null;
            }
            var cut = p.LastIndexOf('/');
            return cut <= 0 ? "/" : p.Substring(0, cut + 1);
        }

        public void Dispose() { }

        // ---------- Chemins ----------

        /// <summary>« /seau/a/b/ » donne (seau, « a/b/ »). La racine donne (null, "").</summary>
        private static (string Bucket, string Key) Split(string path)
        {
            var p = (path ?? "/").TrimStart('/');
            if (p.Length == 0)
            {
                return (null, "");
            }
            var cut = p.IndexOf('/');
            var bucket = cut < 0 ? p : p.Substring(0, cut);
            if (!IsBucket(bucket))
            {
                throw new IOException("Nom de seau refusé.");
            }
            return (bucket, cut < 0 ? "" : p.Substring(cut + 1));
        }

        private static string CheckName(string name)
        {
            if (string.IsNullOrEmpty(name) || name == "." || name == ".." || name.IndexOf('/') >= 0 || name.Any(c => c < 0x20))
            {
                throw new IOException("Nom refusé : ni « / », ni « . » ou « .. », ni caractère de contrôle.");
            }
            return name;
        }

        // ---------- Signature V4 ----------

        private async Task<XmlDocument> Xml(HttpMethod method, string bucket, string key, SortedDictionary<string, string> query, CancellationToken ct)
        {
            using var resp = await Send(method, bucket, key, query, null, EmptyHash, null, ct).ConfigureAwait(false);
            var body = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
            return Load(body);
        }

        private async Task<HttpResponseMessage> Send(HttpMethod method, string bucket, string key, SortedDictionary<string, string> query,
            SortedDictionary<string, string> extra, string payloadHash, HttpContent content, CancellationToken ct,
            HttpCompletionOption completion = HttpCompletionOption.ResponseContentRead)
        {
            var virtualHost = bucket != null && !_pathStyle && bucket.IndexOf('.') < 0;
            var host = virtualHost ? bucket + "." + _endpoint : _endpoint;
            var path = "/" + (bucket != null && !virtualHost ? bucket + "/" : "") + EncodePath(key);
            var canonicalQuery = query == null ? "" : string.Join("&", query.Select(kv => Encode(kv.Key) + "=" + Encode(kv.Value)));

            var now = DateTime.UtcNow;
            var amzDate = now.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);
            var day = now.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
            var headers = new SortedDictionary<string, string>(StringComparer.Ordinal)
            {
                ["host"] = host,
                ["x-amz-content-sha256"] = payloadHash,
                ["x-amz-date"] = amzDate,
            };
            if (!string.IsNullOrEmpty(_token))
            {
                headers["x-amz-security-token"] = _token;
            }
            if (extra != null)
            {
                foreach (var kv in extra)
                {
                    headers[kv.Key] = kv.Value;
                }
            }

            var signed = string.Join(";", headers.Keys);
            var canonical = method.Method + "\n" + path + "\n" + canonicalQuery + "\n" +
                string.Concat(headers.Select(kv => kv.Key + ":" + kv.Value.Trim() + "\n")) + "\n" + signed + "\n" + payloadHash;
            var scope = day + "/" + _region + "/s3/aws4_request";
            var toSign = "AWS4-HMAC-SHA256\n" + amzDate + "\n" + scope + "\n" + Hex(Sha(canonical));
            var signature = Hex(Hmac(SigningKey(day), toSign));

            var req = new HttpRequestMessage(method, _scheme + "://" + host + path + (canonicalQuery.Length > 0 ? "?" + canonicalQuery : "")) { Content = content };
            foreach (var kv in headers.Where(kv => kv.Key != "host"))
            {
                req.Headers.TryAddWithoutValidation(kv.Key, kv.Value);
            }
            req.Headers.TryAddWithoutValidation("Authorization",
                "AWS4-HMAC-SHA256 Credential=" + _access + "/" + scope + ", SignedHeaders=" + signed + ", Signature=" + signature);

            HttpResponseMessage resp;
            try
            {
                resp = await Http.SendAsync(req, completion, ct).ConfigureAwait(false);
            }
            catch (HttpRequestException ex)
            {
                for (Exception e = ex; e != null; e = e.InnerException)
                {
                    if (e is System.Security.Authentication.AuthenticationException || e is WebException w && (w.Status == WebExceptionStatus.TrustFailure || w.Status == WebExceptionStatus.SecureChannelFailure))
                    {
                        throw new IOException("S3 : le certificat du point d'accès n'est pas reconnu par Windows. La connexion a été arrêtée.", ex);
                    }
                }
                throw new IOException("S3 : " + (ex.InnerException?.Message ?? ex.Message), ex);
            }
            if (resp.IsSuccessStatusCode)
            {
                return resp;
            }
            using (resp)
            {
                var body = resp.Content == null ? "" : await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
                throw new IOException(ErrorText(body, resp.StatusCode));
            }
        }

        private byte[] SigningKey(string day)
        {
            var k = Hmac(Encoding.UTF8.GetBytes("AWS4" + _secret), day);
            k = Hmac(k, _region);
            k = Hmac(k, "s3");
            return Hmac(k, "aws4_request");
        }

        private static byte[] Hmac(byte[] key, string data)
        {
            using var h = new HMACSHA256(key);
            return h.ComputeHash(Encoding.UTF8.GetBytes(data));
        }

        private static byte[] Sha(string s)
        {
            using var sha = SHA256.Create();
            return sha.ComputeHash(Encoding.UTF8.GetBytes(s));
        }

        private static string Hex(byte[] b) => string.Concat(b.Select(x => x.ToString("x2", CultureInfo.InvariantCulture)));

        /// <summary>Encodage RFC 3986 exigé par la signature : seuls lettres, chiffres et « -_.~ » restent tels quels.</summary>
        private static string Encode(string s)
        {
            var sb = new StringBuilder();
            foreach (var b in Encoding.UTF8.GetBytes(s ?? ""))
            {
                var c = (char)b;
                if (c >= 'A' && c <= 'Z' || c >= 'a' && c <= 'z' || c >= '0' && c <= '9' || c == '-' || c == '_' || c == '.' || c == '~')
                {
                    sb.Append(c);
                }
                else
                {
                    sb.Append('%').Append(b.ToString("X2", CultureInfo.InvariantCulture));
                }
            }
            return sb.ToString();
        }

        private static string EncodePath(string key) => string.Join("/", (key ?? "").Split('/').Select(Encode));

        // ---------- XML ----------

        private static XmlDocument Load(string xml)
        {
            var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 64L * 1024 * 1024 };
            var doc = new XmlDocument { XmlResolver = null };
            try
            {
                using var r = XmlReader.Create(new StringReader(xml ?? ""), settings);
                doc.Load(r);
            }
            catch (XmlException ex)
            {
                throw new IOException("S3 : réponse illisible du serveur.", ex);
            }
            if (doc.DocumentElement == null)
            {
                throw new IOException("S3 : réponse vide du serveur.");
            }
            return doc;
        }

        private static IEnumerable<XmlNode> Nodes(XmlDocument doc, string local)
        {
            var list = doc.GetElementsByTagName(local, doc.DocumentElement.NamespaceURI);
            if (list.Count == 0)
            {
                list = doc.GetElementsByTagName(local);
            }
            return list.Cast<XmlNode>();
        }

        private static string Child(XmlNode n, string local) =>
            n?.ChildNodes.Cast<XmlNode>().FirstOrDefault(c => c.LocalName == local)?.InnerText;

        private static DateTime? Date(string s) =>
            DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var d) ? d : (DateTime?)null;

        private static string ErrorText(string body, HttpStatusCode status)
        {
            string code = null, message = null;
            try
            {
                var doc = Load(body);
                code = Child(doc.DocumentElement, "Code");
                message = Child(doc.DocumentElement, "Message");
            }
            catch (IOException) { }
            if (message != null && message.Length > 300)
            {
                message = message.Substring(0, 300);
            }
            switch (code)
            {
                case "SignatureDoesNotMatch": return "S3 : signature refusée. Vérifiez la clé secrète et la région.";
                case "InvalidAccessKeyId": return "S3 : clé d'accès inconnue du service.";
                case "AccessDenied": return "S3 : accès refusé pour ce compte.";
                case "NoSuchBucket": return "S3 : seau introuvable.";
                case "NoSuchKey": return "S3 : fichier introuvable.";
                case "PermanentRedirect":
                case "AuthorizationHeaderMalformed": return "S3 : ce seau dépend d'une autre région. " + message;
            }
            return "S3 : " + (code ?? ((int)status).ToString(CultureInfo.InvariantCulture)) + (message != null ? " — " + message : "");
        }

        private static void TryDelete(string file)
        {
            try
            {
                File.Delete(file);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { }
        }

        /// <summary>Corps d'envoi qui rend compte de sa progression.</summary>
        private sealed class ProgressContent : HttpContent
        {
            private readonly Stream _src;
            private readonly IProgress<long> _progress;
            private readonly long _length;

            public ProgressContent(Stream src, IProgress<long> progress, long length)
            {
                _src = src;
                _progress = progress;
                _length = length;
                Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/octet-stream");
            }

            protected override async Task SerializeToStreamAsync(Stream stream, TransportContext context)
            {
                var buf = new byte[64 * 1024];
                long done = 0;
                int n;
                while ((n = await _src.ReadAsync(buf, 0, buf.Length).ConfigureAwait(false)) > 0)
                {
                    await stream.WriteAsync(buf, 0, n).ConfigureAwait(false);
                    done += n;
                    _progress?.Report(done);
                }
            }

            protected override bool TryComputeLength(out long length)
            {
                length = _length;
                return true;
            }
        }
    }
}

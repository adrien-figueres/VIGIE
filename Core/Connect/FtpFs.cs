using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Security.Authentication;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Vigie.Core.Connect
{
    /// <summary>
    /// FTP et FTPS explicite par FtpWebRequest. Le certificat du serveur est validé par Windows, sans exception possible :
    /// un FTPS dont le certificat ne passe pas échoue, il ne se dégrade jamais en connexion acceptée à l'aveugle.
    /// Les chemins sont ceux du serveur vus depuis le dossier de connexion ; chaque segment est échappé.
    /// </summary>
    public sealed class FtpFs : IRemoteFs
    {
        private const int MaxEntries = 50000, TimeoutMs = 30000;
        private static readonly Regex UnixRx = new Regex(
            @"^([\-dlbcps])([rwxsStTl\-]{9})[+@.]?\s+\d+\s+\S+\s+\S+\s+(\d+)\s+(\w{3})\s+(\d{1,2})\s+(\d{1,2}:\d{2}|\d{4})\s(.+)$", RegexOptions.Compiled);
        private static readonly Regex DosRx = new Regex(
            @"^(\d{2}-\d{2}-\d{2,4})\s+(\d{1,2}:\d{2}\s*[AaPp][Mm]?)\s+(<DIR>|\d+)\s+(.+)$", RegexOptions.Compiled);

        private readonly string _host, _user, _password, _home;
        private readonly int _port;
        private readonly bool _tls, _passive;

        public string Title { get; }

        public FtpFs(ConnEntry e)
        {
            if (!ConnCheck.IsHost(e.Host))
            {
                throw new ArgumentException("Hôte FTP refusé.");
            }
            if (!ConnCheck.IsPort(e.Port))
            {
                throw new ArgumentException("Port FTP refusé.");
            }
            _host = e.Host.IndexOf(':') >= 0 ? "[" + e.Host + "]" : e.Host;
            _port = e.Port;
            _user = string.IsNullOrEmpty(e.User) ? "anonymous" : e.User;
            _password = e.Secret(ConnKeys.Password) ?? "";
            _tls = e.Opt("security", "explicit") == "explicit";
            _passive = e.Opt("passive", "1") == "1";
            var home = e.Opt(ConnKeys.Path).Replace('\\', '/').Trim();
            _home = home.Length == 0 ? "/" : "/" + home.Trim('/');
            Title = e.Name;
        }

        public Task<string> Home(CancellationToken ct = default) => Task.FromResult(_home);

        public Task<List<RemoteItem>> List(string path, CancellationToken ct = default) => Run(ct, () =>
        {
            var req = Request(DirUri(path), WebRequestMethods.Ftp.ListDirectoryDetails);
            var items = new List<RemoteItem>();
            using (var resp = (FtpWebResponse)req.GetResponse())
            using (var r = new StreamReader(resp.GetResponseStream(), new UTF8Encoding(false)))
            {
                string line;
                while ((line = r.ReadLine()) != null && items.Count < MaxEntries)
                {
                    ct.ThrowIfCancellationRequested();
                    if (line.Length > 2000)
                    {
                        continue;
                    }
                    var item = Parse(line);
                    if (item == null || item.Name == "." || item.Name == ".." || item.Name.IndexOf('/') >= 0)
                    {
                        continue;
                    }
                    item.Path = Join(path, item.Name);
                    items.Add(item);
                }
            }
            return items.OrderByDescending(i => i.Dir).ThenBy(i => i.Name, StringComparer.OrdinalIgnoreCase).ToList();
        });

        public Task Download(RemoteItem item, string localFile, IProgress<long> progress, CancellationToken ct) => Run(ct, () =>
        {
            if (item.Dir)
            {
                throw new IOException("Seuls les fichiers se téléchargent.");
            }
            var part = localFile + ".part";
            var ok = false;
            try
            {
                var req = Request(FileUri(item.Path), WebRequestMethods.Ftp.DownloadFile);
                using (ct.Register(req.Abort))
                using (var resp = (FtpWebResponse)req.GetResponse())
                using (var src = resp.GetResponseStream())
                using (var dst = new FileStream(part, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    Copy(src, dst, progress, ct);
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
            return true;
        });

        public Task<string> Upload(string localFile, string remoteDir, IProgress<long> progress, CancellationToken ct) => Run(ct, () =>
        {
            var target = Join(remoteDir, CheckName(Path.GetFileName(localFile)));
            var req = Request(FileUri(target), WebRequestMethods.Ftp.UploadFile);
            using (ct.Register(req.Abort))
            {
                using (var src = new FileStream(localFile, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    req.ContentLength = src.Length;
                    using var dst = req.GetRequestStream();
                    Copy(src, dst, progress, ct);
                }
                using var resp = (FtpWebResponse)req.GetResponse();
            }
            return target;
        });

        public Task MakeDir(string parent, string name, CancellationToken ct = default) => Run(ct, () =>
        {
            Simple(DirUri(Join(parent, CheckName(name))), WebRequestMethods.Ftp.MakeDirectory);
            return true;
        });

        public Task Delete(RemoteItem item, CancellationToken ct = default) => Run(ct, () =>
        {
            if (item.Dir)
            {
                try
                {
                    Simple(DirUri(item.Path), WebRequestMethods.Ftp.RemoveDirectory);
                }
                catch (IOException)
                {
                    throw new IOException("Le dossier « " + item.Name + " » n'a pas pu être supprimé : il doit être vide.");
                }
            }
            else
            {
                Simple(FileUri(item.Path), WebRequestMethods.Ftp.DeleteFile);
            }
            return true;
        });

        public Task Rename(RemoteItem item, string newName, CancellationToken ct = default) => Run(ct, () =>
        {
            var req = Request(FileUri(item.Path), WebRequestMethods.Ftp.Rename);
            // RNTO relatif au dossier courant, qui est celui de l'élément : seul un nom simple passe.
            req.RenameTo = CheckName(newName);
            using var resp = (FtpWebResponse)req.GetResponse();
            return true;
        });

        public string Parent(string path)
        {
            var p = (path ?? "").TrimEnd('/');
            if (p.Length == 0)
            {
                return null;
            }
            var cut = p.LastIndexOf('/');
            return cut <= 0 ? "/" : p.Substring(0, cut);
        }

        public void Dispose() { }

        // ---------- Outils ----------

        private Uri DirUri(string path) => Build(path, true);
        private Uri FileUri(string path) => Build(path, false);

        private Uri Build(string path, bool dir)
        {
            var segments = (path ?? "").Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries).Select(s => Uri.EscapeDataString(CheckName(s)));
            var rest = string.Join("/", segments);
            return new Uri("ftp://" + _host + ":" + _port.ToString(CultureInfo.InvariantCulture) + "/" + rest + (dir && rest.Length > 0 ? "/" : ""));
        }

        private FtpWebRequest Request(Uri uri, string method)
        {
            var req = (FtpWebRequest)WebRequest.Create(uri);
            req.Method = method;
            req.Credentials = new NetworkCredential(_user, _password);
            req.EnableSsl = _tls;
            req.UsePassive = _passive;
            req.UseBinary = true;
            req.KeepAlive = true;
            req.Timeout = TimeoutMs;
            req.ReadWriteTimeout = TimeoutMs;
            req.Proxy = null;
            return req;
        }

        private void Simple(Uri uri, string method)
        {
            using var resp = (FtpWebResponse)Request(uri, method).GetResponse();
        }

        private static string Join(string dir, string name) => (string.IsNullOrEmpty(dir) ? "" : dir.TrimEnd('/')) + "/" + name;

        private static string CheckName(string name)
        {
            if (string.IsNullOrEmpty(name) || name == "." || name == ".." || name.IndexOfAny(new[] { '/', '\\', '\r', '\n', '\0' }) >= 0)
            {
                throw new IOException("Nom refusé : ni « / », ni « . » ou « .. », ni saut de ligne.");
            }
            return name;
        }

        private static Task<T> Run<T>(CancellationToken ct, Func<T> body) => Task.Run(() =>
        {
            try
            {
                return body();
            }
            catch (WebException ex) when (ct.IsCancellationRequested)
            {
                throw new OperationCanceledException(ct.IsCancellationRequested ? "Annulé." : ex.Message, ex, ct);
            }
            catch (WebException ex)
            {
                throw new IOException(Explain(ex), ex);
            }
            catch (AuthenticationException ex)
            {
                throw new IOException(Tls, ex);
            }
        }, ct);

        private const string Tls = "FTPS : le certificat du serveur n'est pas reconnu par Windows, ou le serveur refuse TLS. La connexion a été arrêtée.";

        private static string Explain(WebException ex)
        {
            for (Exception e = ex; e != null; e = e.InnerException)
            {
                if (e is AuthenticationException)
                {
                    return Tls;
                }
            }
            if (ex.Response is FtpWebResponse r)
            {
                var text = (r.StatusDescription ?? "").Trim();
                if (text.Length > 300)
                {
                    text = text.Substring(0, 300);
                }
                switch (r.StatusCode)
                {
                    case FtpStatusCode.NotLoggedIn: return "FTP : compte ou mot de passe refusé.";
                    case FtpStatusCode.ActionNotTakenFileUnavailable: return "FTP : fichier ou dossier introuvable, ou accès refusé. " + text;
                    default: return "FTP : " + text;
                }
            }
            switch (ex.Status)
            {
                case WebExceptionStatus.Timeout: return "FTP : le serveur ne répond pas.";
                case WebExceptionStatus.NameResolutionFailure: return "FTP : nom d'hôte introuvable.";
                case WebExceptionStatus.ConnectFailure: return "FTP : connexion refusée.";
                case WebExceptionStatus.TrustFailure:
                case WebExceptionStatus.SecureChannelFailure: return Tls;
                default: return "FTP : " + ex.Message;
            }
        }

        private static void Copy(Stream src, Stream dst, IProgress<long> progress, CancellationToken ct)
        {
            var buf = new byte[64 * 1024];
            long done = 0;
            int n;
            while ((n = src.Read(buf, 0, buf.Length)) > 0)
            {
                ct.ThrowIfCancellationRequested();
                dst.Write(buf, 0, n);
                done += n;
                progress?.Report(done);
            }
        }

        private static void TryDelete(string file)
        {
            try
            {
                File.Delete(file);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { }
        }

        private static readonly string[] Months = { "jan", "feb", "mar", "apr", "may", "jun", "jul", "aug", "sep", "oct", "nov", "dec" };

        /// <summary>Ligne de LIST au format Unix ou IIS. Une ligne inconnue est ignorée plutôt que mal lue.</summary>
        internal static RemoteItem Parse(string line)
        {
            var m = UnixRx.Match(line);
            if (m.Success)
            {
                var type = m.Groups[1].Value[0];
                var name = m.Groups[7].Value;
                if (type == 'l')
                {
                    var arrow = name.IndexOf(" -> ", StringComparison.Ordinal);
                    if (arrow > 0)
                    {
                        name = name.Substring(0, arrow);
                    }
                }
                long.TryParse(m.Groups[3].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var size);
                return new RemoteItem
                {
                    Name = name,
                    Dir = type == 'd',
                    Link = type == 'l',
                    Size = size,
                    Perms = m.Groups[1].Value + m.Groups[2].Value,
                    Modified = UnixDate(m.Groups[4].Value, m.Groups[5].Value, m.Groups[6].Value),
                };
            }
            m = DosRx.Match(line);
            if (m.Success)
            {
                var dir = m.Groups[3].Value == "<DIR>";
                long size = 0;
                if (!dir)
                {
                    long.TryParse(m.Groups[3].Value, NumberStyles.None, CultureInfo.InvariantCulture, out size);
                }
                DateTime? when = null;
                if (DateTime.TryParseExact(m.Groups[1].Value + " " + m.Groups[2].Value.Replace(" ", ""),
                        new[] { "MM-dd-yy hh:mmtt", "MM-dd-yyyy hh:mmtt", "MM-dd-yy h:mmtt", "MM-dd-yyyy h:mmtt" },
                        CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var d))
                {
                    when = d.ToUniversalTime();
                }
                return new RemoteItem { Name = m.Groups[4].Value, Dir = dir, Size = size, Modified = when };
            }
            return null;
        }

        private static DateTime? UnixDate(string mon, string day, string timeOrYear)
        {
            var month = Array.IndexOf(Months, mon.ToLowerInvariant()) + 1;
            if (month == 0 || !int.TryParse(day, out var d) || d < 1 || d > 31)
            {
                return null;
            }
            try
            {
                if (timeOrYear.Contains(":"))
                {
                    var parts = timeOrYear.Split(':');
                    var now = DateTime.UtcNow;
                    var t = new DateTime(now.Year, month, Math.Min(d, DateTime.DaysInMonth(now.Year, month)), int.Parse(parts[0]), int.Parse(parts[1]), 0, DateTimeKind.Utc);
                    // Sans année, la date est des douze derniers mois.
                    return t > now.AddDays(2) ? t.AddYears(-1) : t;
                }
                var y = int.Parse(timeOrYear);
                return new DateTime(y, month, Math.Min(d, DateTime.DaysInMonth(y, month)), 0, 0, 0, DateTimeKind.Utc);
            }
            catch (ArgumentOutOfRangeException)
            {
                return null;
            }
        }
    }
}

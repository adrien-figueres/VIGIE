using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

namespace Vigie.Core
{
    /// <summary>Résultat d'une vérification. Ok n'est vrai que si la signature est valide ET l'éditeur attendu.</summary>
    public sealed class TrustCheck
    {
        public bool Ok, Signed;
        public string Publisher = "", Reason = "", Note = "";
    }

    /// <summary>Vérification Authenticode d'un fichier ouvert : on vérifie le contenu du handle, pas un chemin qui pourrait changer.</summary>
    public static class Authenticode
    {
        private static readonly Guid GenericVerifyV2 = new Guid("00AAC56B-CD44-11d0-8CC2-00C04FC295EE");
        private const uint UiNone = 2, ChoiceFile = 1, ActionVerify = 1, ActionClose = 2, RevokeNone = 0, RevokeChain = 1, ChainExcludeRoot = 0x80;
        private const int NoSignature = unchecked((int)0x800B0100), BadDigest = unchecked((int)0x80096010), Revoked = unchecked((int)0x800B010C),
            Untrusted = unchecked((int)0x800B0109), Expired = unchecked((int)0x800B0101), RevocationOffline = unchecked((int)0x80092013), NoRevocation = unchecked((int)0x80092012);

        [StructLayout(LayoutKind.Sequential)]
        private struct FileInfo
        {
            public uint Size;
            public IntPtr Path;
            public IntPtr Handle;
            public IntPtr Known;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct Data
        {
            public uint Size;
            public IntPtr Policy, Sip;
            public uint Ui, Revocation, Choice;
            public IntPtr File;
            public uint State;
            public IntPtr StateData, Url;
            public uint Flags, Context;
            public IntPtr Settings;
        }

        [DllImport("wintrust.dll", CharSet = CharSet.Unicode)]
        private static extern int WinVerifyTrust(IntPtr hwnd, [MarshalAs(UnmanagedType.LPStruct)] Guid action, ref Data data);

        private static int Call(string path, SafeFileHandle h, uint revoke, uint flags)
        {
            var pathPtr = Marshal.StringToCoTaskMemUni(path);
            var info = new FileInfo { Size = (uint)Marshal.SizeOf<FileInfo>(), Path = pathPtr, Handle = h.DangerousGetHandle() };
            var mem = Marshal.AllocCoTaskMem(Marshal.SizeOf<FileInfo>());
            try
            {
                Marshal.StructureToPtr(info, mem, false);
                var d = new Data { Size = (uint)Marshal.SizeOf<Data>(), Ui = UiNone, Revocation = revoke, Choice = ChoiceFile, File = mem, State = ActionVerify, Flags = flags };
                var r = WinVerifyTrust(new IntPtr(-1), GenericVerifyV2, ref d);
                d.State = ActionClose;
                WinVerifyTrust(new IntPtr(-1), GenericVerifyV2, ref d);
                return r;
            }
            finally
            {
                Marshal.FreeCoTaskMem(mem);
                Marshal.FreeCoTaskMem(pathPtr);
            }
        }

        private static string Field(string dn, string key)
        {
            var m = Regex.Match(dn ?? "", @"(?:^|,\s*)" + key + @"=(""[^""]*""|[^,]*)");
            return m.Success ? m.Groups[1].Value.Trim('"', ' ') : "";
        }

        /// <param name="expected">CN ou O acceptés, comparés à l'identique.</param>
        public static TrustCheck Check(FileStream f, params string[] expected)
        {
            var c = new TrustCheck();
            var path = f.Name;
            var r = Call(path, f.SafeFileHandle, RevokeChain, ChainExcludeRoot);
            if (r == RevocationOffline || r == NoRevocation)
            {
                c.Note = "Révocation non vérifiable, service injoignable.";
                r = Call(path, f.SafeFileHandle, RevokeNone, 0);
            }

            if (r == NoSignature)
            {
                c.Reason = "Fichier non signé.";
                return c;
            }
            c.Signed = r == 0 || r == Expired || r == Untrusted;
            if (r != 0)
            {
                c.Reason = r == BadDigest ? "Signature invalide : le fichier a été modifié après signature."
                    : r == Revoked ? "Certificat de signature révoqué."
                    : r == Untrusted ? "Certificat non reconnu par cette machine."
                    : r == Expired ? "Certificat expiré, sans horodatage valide."
                    : "Signature refusée par Windows (0x" + r.ToString("X8") + ").";
                return c;
            }

            try
            {
                using var cert = new X509Certificate2(X509Certificate.CreateFromSignedFile(path));
                var cn = cert.GetNameInfo(X509NameType.SimpleName, false) ?? "";
                var org = Field(cert.Subject, "O");
                c.Publisher = org.Length > 0 && org != cn ? cn + " (" + org + ")" : cn;
                if (!expected.Any(e => string.Equals(e, cn, StringComparison.Ordinal) || string.Equals(e, org, StringComparison.Ordinal)))
                {
                    c.Reason = "Éditeur inattendu : " + c.Publisher + ". Attendu : " + string.Join(" ou ", expected) + ".";
                    return c;
                }
                // Le nom seul se recopie : pour un outil Microsoft, la chaîne doit aussi remonter à une racine Microsoft.
                if (expected.Any(e => e.StartsWith("Microsoft", StringComparison.Ordinal)) && !RootIsMicrosoft(cert))
                {
                    c.Reason = "La chaîne de ce certificat ne remonte pas à une racine Microsoft.";
                    return c;
                }
            }
            catch (Exception ex)
            {
                c.Reason = "Certificat illisible : " + ex.Message;
                return c;
            }
            c.Ok = true;
            return c;
        }

        /// <summary>
        /// Vérifie que ce fichier porte la même signature que l'exécutable de référence. Rend null si c'est le cas, sinon le motif du refus.
        /// Avec un certificat reconnu par Windows, l'éditeur doit être le même : son certificat se renouvelle.
        /// Avec un certificat auto-signé, ce doit être exactement le même, car n'importe qui peut en créer un au même nom.
        /// </summary>
        public static string CompareSigner(FileStream candidate, string referencePath)
        {
            int result;
            TrustCheck trust;

            try
            {
                using (X509Certificate2 referenceCertificate = new X509Certificate2(X509Certificate.CreateFromSignedFile(referencePath)))
                {
                    trust = Check(candidate, referenceCertificate.GetNameInfo(X509NameType.SimpleName, false));
                    if (trust.Ok)
                    {
                        return null;
                    }
                    // Windows contrôle le contenu avant le certificat : Untrusted garantit que le fichier n'a pas changé depuis sa signature.
                    result = Call(candidate.Name, candidate.SafeFileHandle, RevokeNone, 0);
                    if (result != Untrusted)
                    {
                        return trust.Reason;
                    }
                    using (X509Certificate2 candidateCertificate = new X509Certificate2(X509Certificate.CreateFromSignedFile(candidate.Name)))
                    {
                        if (candidateCertificate.RawData.SequenceEqual(referenceCertificate.RawData))
                        {
                            return null;
                        }
                    }
                    return "Le fichier reçu n'est pas signé par l'éditeur de ce Vigie.";
                }
            }
            catch (CryptographicException)
            {
                return "Ce Vigie ou le fichier reçu n'est pas signé.";
            }
        }

        private static bool RootIsMicrosoft(X509Certificate2 cert)
        {
            using var chain = new X509Chain();
            chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
            chain.ChainPolicy.VerificationFlags = X509VerificationFlags.IgnoreNotTimeValid;
            chain.Build(cert);
            var n = chain.ChainElements.Count;
            return n > 0 && chain.ChainElements[n - 1].Certificate.Subject.IndexOf("Microsoft", StringComparison.Ordinal) >= 0;
        }

        public static TrustCheck CheckPath(string path, params string[] expected)
        {
            try
            {
                using var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                return Check(f, expected);
            }
            catch (Exception ex)
            {
                return new TrustCheck { Reason = "Fichier inaccessible : " + ex.Message };
            }
        }
    }

    /// <summary>Un outil externe : d'où il vient, qui doit l'avoir signé, ce qu'on en garde.</summary>
    public sealed class ToolSource
    {
        public string Id, Name, Url, FileName;
        public string[] Publishers;
        public string[] Keep;                   // Fichiers à garder dans le zip ; null : tout
        public string[] Mains;                  // Exécutables lancés par Vigie
        public long ApproxBytes;
        public bool Zip, HashAllowed;           // HashAllowed : empreinte publiée acceptée à défaut de signature
        public string LatestApi, AssetPattern, PinnedTag, PinnedSha256;
        public string Dir => Path.Combine(ToolFetcher.BaseDir, Id);
    }

    public sealed class ToolProbe
    {
        public string Url, Host, Version = "", Sha256 = "", Error;
        public long Size = -1;
        public bool Ok => Error == null;
        public List<string> Hops = new List<string>();
    }

    public sealed class ToolRefused : Exception
    {
        public ToolRefused(string m) : base(m) { }
    }

    public sealed class ToolExit
    {
        public int Code;
        public bool Canceled, StillAlive;
        public string Error;
    }

    /// <summary>
    /// Fichiers verrouillés en écriture et en suppression, vérifiés, le temps de l'exécution.
    /// Entre la vérification et la fin du processus, personne ne peut échanger l'exécutable ni une de ses DLL.
    /// </summary>
    public sealed class ToolLease : IDisposable
    {
        internal readonly List<FileStream> Locks = new List<FileStream>();
        public string Publisher = "";
        public string Note = "";
        public void Dispose()
        {
            foreach (var f in Locks)
            {
                try
                {
                    f.Dispose();
                }
                catch { }
            }
            Locks.Clear();
        }
    }

    /// <summary>
    /// Téléchargement à la demande depuis une liste blanche de domaines, et lancement après vérification.
    /// Le dossier de travail est dans %TEMP% : il n'est jamais considéré comme sûr, tout est revérifié avant chaque lancement.
    /// </summary>
    public static class ToolFetcher
    {
        private const string UserAgent = "Vigie";
        private const long MaxExtract = 2L * 1024 * 1024 * 1024;

        /// <summary>Hôtes acceptés, y compris à chaque étape d'une redirection. Rien d'autre n'est contacté.</summary>
        public static readonly string[] AllowedHosts =
        {
            "go.microsoft.com", "definitionupdates.microsoft.com", "download.sysinternals.com",
            "github.com", "api.github.com", "release-assets.githubusercontent.com", "objects.githubusercontent.com"
        };

        public static readonly string[] MicrosoftNames = { "Microsoft Corporation" };
        public static readonly string[] CiscoNames = { "Cisco Systems, Inc.", "Cisco Systems Inc." };

        public static readonly ToolSource Msert = new ToolSource
        {
            Id = "msert", Name = "Microsoft Safety Scanner", Url = "https://go.microsoft.com/fwlink/?LinkId=212732", FileName = "msert.exe",
            Publishers = MicrosoftNames, Mains = new[] { "msert.exe" }, ApproxBytes = 230L * 1024 * 1024
        };

        public static readonly ToolSource Autoruns = new ToolSource
        {
            Id = "autoruns", Name = "Autoruns (Sysinternals)", Url = "https://download.sysinternals.com/files/Autoruns.zip", FileName = "Autoruns.zip", Zip = true,
            Publishers = MicrosoftNames, Keep = new[] { "autorunsc64.exe", "Eula.txt" }, Mains = new[] { "autorunsc64.exe" }, ApproxBytes = 3200 * 1024
        };

        public static readonly ToolSource Sigcheck = new ToolSource
        {
            Id = "sigcheck", Name = "Sigcheck (Sysinternals)", Url = "https://download.sysinternals.com/files/Sigcheck.zip", FileName = "Sigcheck.zip", Zip = true,
            Publishers = MicrosoftNames, Keep = new[] { "sigcheck64.exe", "Eula.txt" }, Mains = new[] { "sigcheck64.exe" }, ApproxBytes = 700 * 1024
        };

        // Le zip n'a pas de signature exploitable sans GnuPG : l'empreinte publiée par GitHub le contrôle à l'arrivée.
        public static readonly ToolSource ClamAv = new ToolSource
        {
            Id = "clamav", Name = "ClamAV", FileName = "clamav.zip", Zip = true, HashAllowed = true,
            Url = "https://github.com/Cisco-Talos/clamav/releases/download/clamav-1.5.4/clamav-1.5.4.win.x64.zip",
            LatestApi = "https://api.github.com/repos/Cisco-Talos/clamav/releases/latest", AssetPattern = @"^clamav-\d+\.\d+\.\d+\.win\.x64\.zip$",
            PinnedTag = "clamav-1.5.4", PinnedSha256 = "0d9e0228b2674137ea1a2853566c98a0278ad52ab2582c3d6dbd75373848c395",
            Publishers = CiscoNames, Mains = new[] { "clamscan.exe", "freshclam.exe" }, ApproxBytes = 226L * 1000 * 1000
        };

        // ---------- Dossier de travail ----------

        private static string _base;
        private static readonly object Gate = new object();

        /// <summary>Empreintes SHA-256 prises à l'extraction. Gardées en mémoire seulement : un fichier voisin serait aussi falsifiable que l'outil.</summary>
        private static readonly Dictionary<string, Dictionary<string, string>> Hashes = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);

        public static string BaseDir
        {
            get
            {
                lock (Gate)
                {
                    if (_base != null)
                    {
                        return _base;
                    }
                    // À côté de Vigie d'abord, sur NTFS ou ReFS et dans un dossier que nul autre compte ne peut modifier :
                    // sinon un tiers pourrait renommer le dossier et en glisser un autre, lancé ensuite par un Vigie élevé.
                    var beside = Settings.Beside("Vigie-outils");
                    if (beside != null && Ntfs(beside) && ParentIsMine() && (!Directory.Exists(beside) || IsMine(beside)))
                    {
                        return _base = beside;
                    }
                    var tmp = Path.GetTempPath();
                    try
                    {
                        _base = new DirectoryInfo(tmp).GetDirectories("Vigie-outils-*").OrderByDescending(d => d.LastWriteTimeUtc).Select(d => d.FullName).FirstOrDefault(IsMine);
                    }
                    catch { }
                    if (_base == null)
                    {
                        var id = new byte[4];
                        using (var rng = RandomNumberGenerator.Create())
                        {
                            rng.GetBytes(id);
                        }
                        _base = Path.Combine(tmp, "Vigie-outils-" + BitConverter.ToString(id).Replace("-", "").ToLowerInvariant());
                    }
                    return _base;
                }
            }
        }

        public static string BaseLabel => BaseDir + (BaseDir.StartsWith(Path.GetTempPath(), StringComparison.OrdinalIgnoreCase)
            ? " (temporaire, à vous de le garder ou de le supprimer)" : " (à côté de Vigie, à vous de le garder ou de le supprimer)");

        private static bool ParentIsMine()
        {
            try
            {
                return OtherWriters(Settings.ExeDir).Count == 0;
            }
            catch (SystemException)
            {
                return false;
            }
        }

        private static bool Ntfs(string path)
        {
            try
            {
                var f = new DriveInfo(Path.GetPathRoot(path)).DriveFormat;
                return f == "NTFS" || f == "ReFS";
            }
            catch (Exception ex) when (ex is ArgumentException || ex is IOException || ex is UnauthorizedAccessException)
            {
                return false;
            }
        }

        private static SecurityIdentifier Me()
        {
            using var id = WindowsIdentity.GetCurrent();
            return id.User;
        }

        private static readonly WellKnownSidType[] Trusted = { WellKnownSidType.LocalSystemSid, WellKnownSidType.BuiltinAdministratorsSid };

        private static bool IsMine(string dir)
        {
            try
            {
                var owner = (SecurityIdentifier)new DirectorySecurity(dir, AccessControlSections.Owner).GetOwner(typeof(SecurityIdentifier));
                return owner == Me() || owner.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid);
            }
            catch
            {
                return false;
            }
        }

        /// <summary>Crée le dossier sans hériter de l'ACL de %TEMP% : seuls l'utilisateur, SYSTEM et les administrateurs y ont accès.</summary>
        public static void EnsureBase()
        {
            if (Directory.Exists(BaseDir))
            {
                return;
            }
            var s = new DirectorySecurity();
            s.SetAccessRuleProtection(true, false);
            const InheritanceFlags inherit = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
            s.AddAccessRule(new FileSystemAccessRule(Me(), FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
            foreach (var t in Trusted)
            {
                s.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(t, null), FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
            }
            Directory.CreateDirectory(BaseDir, s);
        }

        /// <summary>Comptes autres que l'utilisateur, SYSTEM et les administrateurs pouvant écrire dans ce dossier. Vide : dossier sain.</summary>
        public static List<string> OtherWriters(string dir)
        {
            var bad = new List<string>();
            const FileSystemRights write = FileSystemRights.WriteData | FileSystemRights.AppendData | FileSystemRights.WriteAttributes | FileSystemRights.Delete
                | FileSystemRights.DeleteSubdirectoriesAndFiles | FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership;
            var me = Me();
            var ti = new SecurityIdentifier("S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464");
            foreach (FileSystemAccessRule r in new DirectorySecurity(dir, AccessControlSections.Access).GetAccessRules(true, true, typeof(SecurityIdentifier)))
            {
                if (r.AccessControlType != AccessControlType.Allow || (r.FileSystemRights & write) == 0)
                {
                    continue;
                }
                var sid = (SecurityIdentifier)r.IdentityReference;
                if (sid == me || sid == ti || Trusted.Any(t => sid.IsWellKnown(t)) || sid.IsWellKnown(WellKnownSidType.CreatorOwnerSid))
                {
                    continue;
                }
                string name;
                try
                {
                    name = sid.Translate(typeof(NTAccount)).Value;
                }
                catch
                {
                    name = sid.Value;
                }
                bad.Add(name);
            }
            return bad.Distinct().ToList();
        }

        public static bool Installed(ToolSource s) => s.Mains.All(m => File.Exists(Locate(s, m) ?? ""));

        /// <summary>Le zip de ClamAV range tout dans un sous-dossier dont le nom change à chaque version.</summary>
        public static string Locate(ToolSource s, string main)
        {
            if (!Directory.Exists(s.Dir))
            {
                return null;
            }
            var direct = Path.Combine(s.Dir, main);
            if (File.Exists(direct))
            {
                return direct;
            }
            try
            {
                return Directory.GetFiles(s.Dir, main, SearchOption.AllDirectories).FirstOrDefault();
            }
            catch
            {
                return null;
            }
        }

        // ---------- Réseau ----------

        /// <summary>HTTPS, port standard, hôte exact de la liste blanche. Un sous-domaine ne suffit pas.</summary>
        public static bool IsAllowed(Uri u) =>
            u != null && u.IsAbsoluteUri && u.Scheme == Uri.UriSchemeHttps && u.IsDefaultPort && string.IsNullOrEmpty(u.UserInfo)
            && AllowedHosts.Contains(u.IdnHost, StringComparer.OrdinalIgnoreCase);

        private static HttpWebRequest Req(Uri u, string method)
        {
            if (!IsAllowed(u))
            {
                throw new ToolRefused("Adresse hors de la liste blanche : " + u.Host + ". Téléchargement refusé.");
            }
            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            var q = (HttpWebRequest)WebRequest.Create(u);
            q.Method = method;
            q.AllowAutoRedirect = false;
            q.UserAgent = UserAgent;
            q.Timeout = 30000;
            q.ReadWriteTimeout = 60000;
            return q;
        }

        /// <summary>Suit les redirections une à une pour contrôler chaque étape, jamais plus de six.</summary>
        internal static async Task<HttpWebResponse> Follow(string url, string method, List<string> hops, CancellationToken ct)
        {
            var u = new Uri(url);
            for (var i = 0; i < 7; i++)
            {
                ct.ThrowIfCancellationRequested();
                hops?.Add(u.Host);
                var q = Req(u, method);
                HttpWebResponse a;
                using (ct.Register(q.Abort))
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
                }
                var code = (int)a.StatusCode;
                if (code >= 300 && code < 400)
                {
                    var loc = a.Headers["Location"];
                    a.Dispose();
                    if (string.IsNullOrEmpty(loc))
                    {
                        throw new ToolRefused("Redirection sans destination.");
                    }
                    u = new Uri(u, loc);
                    continue;
                }
                return a;
            }
            throw new ToolRefused("Trop de redirections.");
        }

        /// <summary>Requête HEAD : taille réelle et hôte final, sans rien télécharger.</summary>
        public static async Task<ToolProbe> Probe(ToolSource s, CancellationToken ct = default)
        {
            var p = new ToolProbe { Url = s.Url, Size = s.ApproxBytes };
            try
            {
                if (s.LatestApi != null)
                {
                    await Latest(s, p, ct).ConfigureAwait(false);
                }
                using var a = await Follow(p.Url, "HEAD", p.Hops, ct).ConfigureAwait(false);
                if ((int)a.StatusCode >= 400)
                {
                    p.Error = "Le serveur répond " + (int)a.StatusCode + ".";
                    return p;
                }
                if (a.ContentLength > 0)
                {
                    p.Size = a.ContentLength;
                }
                p.Host = a.ResponseUri.Host;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                p.Error = ex.Message;
            }
            return p;
        }

        /// <summary>Dernière version publiée et son empreinte. Si l'API ne répond pas, la version et l'empreinte figées dans Vigie servent.</summary>
        private static async Task Latest(ToolSource s, ToolProbe p, CancellationToken ct)
        {
            p.Version = s.PinnedTag;
            p.Sha256 = s.PinnedSha256;
            try
            {
                using var a = await Follow(s.LatestApi, "GET", null, ct).ConfigureAwait(false);
                using var r = new StreamReader(a.GetResponseStream(), Encoding.UTF8);
                var json = await r.ReadToEndAsync().ConfigureAwait(false);
                var row = Json.ToRows(json).FirstOrDefault();
                var tag = row?.S("tag_name") ?? "";
                var asset = row?.Rows("assets").FirstOrDefault(x => Regex.IsMatch(x.S("name"), s.AssetPattern));
                var m = Regex.Match(asset?.S("digest") ?? "", @"^sha256:([0-9a-fA-F]{64})$");
                if (asset == null || !m.Success || !Regex.IsMatch(tag, @"^clamav-\d+\.\d+\.\d+$"))
                {
                    return;
                }
                if (!IsAllowed(new Uri(asset.S("browser_download_url"))))
                {
                    return;
                }
                var hash = m.Groups[1].Value.ToLowerInvariant();
                if (tag == s.PinnedTag && hash != s.PinnedSha256)
                {
                    throw new ToolRefused("L'empreinte publiée pour " + tag + " ne correspond pas à celle connue de Vigie.");
                }
                p.Version = tag;
                p.Sha256 = hash;
                p.Url = asset.S("browser_download_url");
            }
            catch (ToolRefused)
            {
                throw;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch { }
        }

        /// <summary>
        /// Télécharge, contrôle, extrait, puis revérifie. Tout échec efface ce qui a été récupéré : rien de douteux ne reste prêt à lancer.
        /// </summary>
        public static async Task Install(ToolSource s, ToolProbe p, Action<long, long> progress, Action<string> log, CancellationToken ct)
        {
            EnsureBase();
            var others = OtherWriters(BaseDir);
            if (others.Count > 0)
            {
                throw new ToolRefused("Le dossier de travail est modifiable par d'autres comptes (" + string.Join(", ", others) + ").");
            }

            var dir = s.Dir;
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, true);
            }
            Directory.CreateDirectory(dir);
            var part = Path.Combine(dir, s.FileName + ".part");
            var final = Path.Combine(dir, s.FileName);
            try
            {
                var hops = new List<string>();
                using (var a = await Follow(p.Url, "GET", hops, ct).ConfigureAwait(false))
                {
                    if ((int)a.StatusCode >= 400)
                    {
                        throw new ToolRefused("Le serveur répond " + (int)a.StatusCode + ".");
                    }
                    log?.Invoke("Source : " + string.Join(" > ", hops));
                    var total = a.ContentLength > 0 ? a.ContentLength : p.Size;
                    if (total > 0)
                    {
                        var free = new DriveInfo(Path.GetPathRoot(dir)).AvailableFreeSpace;
                        if (free < total * 2)
                        {
                            throw new ToolRefused("Espace libre insuffisant : " + Fmt.Size(free) + " pour " + Fmt.Size(total * 2) + " nécessaires.");
                        }
                    }
                    using var net = a.GetResponseStream();
                    using var file = new FileStream(part, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16, true);
                    var buf = new byte[1 << 16];
                    long got = 0;
                    var limit = total > 0 ? total + 1024 : s.ApproxBytes * 4;
                    int n;
                    using (ct.Register(() =>
                    {
                        try
                        {
                            net.Close();
                        }
                        catch { }
                    }))
                    {
                        while ((n = await net.ReadAsync(buf, 0, buf.Length, ct).ConfigureAwait(false)) > 0)
                        {
                            await file.WriteAsync(buf, 0, n, ct).ConfigureAwait(false);
                            got += n;
                            if (got > limit)
                            {
                                throw new ToolRefused("Le fichier reçu dépasse la taille annoncée.");
                            }
                            progress?.Invoke(got, total);
                        }
                    }
                    ct.ThrowIfCancellationRequested();
                    if (total > 0 && got != total)
                    {
                        throw new ToolRefused("Téléchargement incomplet.");
                    }
                }
                File.Move(part, final);

                var zipHash = false;
                if (p.Sha256.Length > 0)
                {
                    var h = Sha256(final);
                    if (!h.Equals(p.Sha256, StringComparison.OrdinalIgnoreCase))
                    {
                        throw new ToolRefused("Empreinte SHA-256 différente de celle publiée : fichier refusé.");
                    }
                    log?.Invoke("Empreinte SHA-256 conforme à celle publiée (" + h.Substring(0, 16) + "…).");
                    zipHash = true;
                }

                if (s.Zip)
                {
                    Extract(final, dir, s, ct);
                    File.Delete(final);
                }

                var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                if (zipHash && s.HashAllowed)
                {
                    foreach (var f in PeFiles(dir))
                    {
                        map[Rel(dir, f)] = Sha256(f);
                    }
                }
                lock (Gate)
                {
                    Hashes[s.Id] = map;
                }

                using var check = Lease(s);
                log?.Invoke(check.Publisher.Length > 0 ? "Signature vérifiée : " + check.Publisher + "." : "Aucune signature exploitable : contrôle par empreinte.");
            }
            catch
            {
                try
                {
                    if (Directory.Exists(dir))
                    {
                        Directory.Delete(dir, true);
                    }
                }
                catch { }
                lock (Gate)
                {
                    Hashes.Remove(s.Id);
                }
                throw;
            }
        }

        /// <summary>
        /// Lecture directe du répertoire central : DeflateStream est dans System.dll, ZipArchive exigerait une référence de plus au projet.
        /// Pas de ZIP64 : aucun des paquets visés n'en a besoin, et une telle archive est refusée.
        /// </summary>
        public static void Extract(string zip, string dir, ToolSource s, CancellationToken ct)
        {
            var root = Path.GetFullPath(dir).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            long total = 0;
            using var f = new FileStream(zip, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var r = new BinaryReader(f, Encoding.UTF8, true);

            var tail = (int)Math.Min(f.Length, 66000);
            f.Position = f.Length - tail;
            var end = r.ReadBytes(tail);
            var eocd = -1;
            for (var i = end.Length - 22; i >= 0; i--)
            {
                if (end[i] == 0x50 && end[i + 1] == 0x4B && end[i + 2] == 5 && end[i + 3] == 6)
                {
                    eocd = i;
                    break;
                }
            }
            if (eocd < 0)
            {
                throw new ToolRefused("Archive illisible.");
            }
            int count = BitConverter.ToUInt16(end, eocd + 10);
            long dirPos = BitConverter.ToUInt32(end, eocd + 16);
            if (count == 0xFFFF || dirPos == 0xFFFFFFFF)
            {
                throw new ToolRefused("Archive ZIP64 non prise en charge.");
            }

            f.Position = dirPos;
            for (var i = 0; i < count; i++)
            {
                ct.ThrowIfCancellationRequested();
                if (r.ReadUInt32() != 0x02014B50)
                {
                    throw new ToolRefused("Archive corrompue.");
                }
                f.Position += 4;
                var flags = r.ReadUInt16();
                var method = r.ReadUInt16();
                f.Position += 8;
                long packed = r.ReadUInt32(), size = r.ReadUInt32();
                int nameLen = r.ReadUInt16(), extra = r.ReadUInt16(), note = r.ReadUInt16();
                f.Position += 8;
                long local = r.ReadUInt32();
                var name = ((flags & 0x800) != 0 ? Encoding.UTF8 : Oem()).GetString(r.ReadBytes(nameLen));
                var next = f.Position + extra + note;
                if (packed == 0xFFFFFFFF || size == 0xFFFFFFFF)
                {
                    throw new ToolRefused("Archive ZIP64 non prise en charge.");
                }

                var leaf = name.Substring(name.LastIndexOfAny(new[] { '/', '\\' }) + 1);
                if (leaf.Length > 0 && (s.Keep == null || s.Keep.Contains(leaf, StringComparer.OrdinalIgnoreCase)))
                {
                    var to = Path.GetFullPath(Path.Combine(root, s.Keep != null ? leaf : name));
                    if (!to.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                    {
                        throw new ToolRefused("Archive refusée : chemin sortant du dossier (" + name + ").");
                    }
                    total += size;
                    if (total > MaxExtract)
                    {
                        throw new ToolRefused("Archive refusée : contenu démesuré.");
                    }
                    if ((flags & 1) != 0 || (method != 0 && method != 8))
                    {
                        throw new ToolRefused("Archive refusée : entrée chiffrée ou méthode inconnue (" + name + ").");
                    }

                    f.Position = local + 26;
                    int ln = r.ReadUInt16(), lx = r.ReadUInt16();
                    f.Position += ln + lx;
                    Directory.CreateDirectory(Path.GetDirectoryName(to));
                    using var o = new FileStream(to, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                    using var part = new Slice(f, packed);
                    using Stream body = method == 8 ? new DeflateStream(part, CompressionMode.Decompress, true) : part;
                    var buf = new byte[1 << 16];
                    long left = size + 1;
                    int n;
                    while (left > 0 && (n = body.Read(buf, 0, (int)Math.Min(buf.Length, left))) > 0)
                    {
                        o.Write(buf, 0, n);
                        left -= n;
                    }
                    if (o.Length != size)
                    {
                        throw new ToolRefused("Archive corrompue : taille inattendue (" + name + ").");
                    }
                }
                f.Position = next;
            }
        }

        /// <summary>Vue en lecture bornée d'un flux : l'inflation ne lit jamais au-delà de l'entrée.</summary>
        private sealed class Slice : Stream
        {
            private readonly Stream _s;
            private long _left;
            public Slice(Stream s, long length)
            {
                _s = s;
                _left = length;
            }
            public override int Read(byte[] b, int o, int c)
            {
                if (_left <= 0)
                {
                    return 0;
                }
                var n = _s.Read(b, o, (int)Math.Min(c, _left));
                _left -= n;
                return n;
            }
            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
            public override void Flush() { }
            public override long Seek(long o, SeekOrigin w) => throw new NotSupportedException();
            public override void SetLength(long v) => throw new NotSupportedException();
            public override void Write(byte[] b, int o, int c) => throw new NotSupportedException();
            protected override void Dispose(bool d) { }
        }

        // ---------- Vérification avant lancement ----------

        private static IEnumerable<string> PeFiles(string dir) => Directory.GetFiles(dir, "*", SearchOption.AllDirectories)
            .Where(f => Regex.IsMatch(Path.GetExtension(f), @"^\.(exe|dll|sys|ocx|com|scr|cpl)$", RegexOptions.IgnoreCase));

        private static string Rel(string dir, string f) => f.Substring(Path.GetFullPath(dir).TrimEnd('\\').Length + 1);

        public static string Sha256(string path)
        {
            using var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16);
            return Sha256(f);
        }

        internal static string Sha256(FileStream f)
        {
            f.Position = 0;
            using var h = SHA256.Create();
            return BitConverter.ToString(h.ComputeHash(f)).Replace("-", "").ToLowerInvariant();
        }

        /// <summary>
        /// Verrouille tous les exécutables du dossier et les vérifie. À appeler juste avant chaque lancement et à garder jusqu'à la fin du processus.
        /// Lève ToolRefused avec le motif si quoi que ce soit ne va pas.
        /// </summary>
        public static ToolLease Lease(ToolSource s)
        {
            var dir = s.Dir;
            if (!Directory.Exists(dir))
            {
                throw new ToolRefused(s.Name + " n'est pas téléchargé.");
            }
            var others = OtherWriters(dir);
            if (others.Count > 0)
            {
                throw new ToolRefused("Le dossier " + dir + " est modifiable par d'autres comptes (" + string.Join(", ", others) + ") : lancement refusé.");
            }

            Dictionary<string, string> map;
            lock (Gate)
            {
                Hashes.TryGetValue(s.Id, out map);
            }
            var lease = new ToolLease();
            try
            {
                foreach (var f in PeFiles(dir))
                {
                    var name = Path.GetFileName(f);
                    FileStream fs;
                    try
                    {
                        fs = new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16);
                    }
                    catch (Exception ex)
                    {
                        throw new ToolRefused(name + " ne peut pas être verrouillé pour vérification : " + ex.Message);
                    }
                    lease.Locks.Add(fs);

                    var main = s.Mains.Contains(name, StringComparer.OrdinalIgnoreCase);
                    var t = Authenticode.Check(fs, s.Publishers);
                    if (t.Note.Length > 0)
                    {
                        lease.Note = t.Note;
                    }
                    if (t.Ok)
                    {
                        if (main)
                        {
                            lease.Publisher = t.Publisher;
                        }
                        continue;
                    }
                    // Signé par quelqu'un d'autre ou signature abîmée : jamais de rattrapage par l'empreinte.
                    if (t.Signed || !s.HashAllowed)
                    {
                        throw new ToolRefused(name + " refusé : " + t.Reason);
                    }
                    if (t.Reason.StartsWith("Signature invalide", StringComparison.Ordinal))
                    {
                        throw new ToolRefused(name + " refusé : " + t.Reason);
                    }

                    if (map == null || !map.TryGetValue(Rel(dir, f), out var known))
                    {
                        throw new ToolRefused(name + " n'est pas signé et son empreinte n'est plus connue de Vigie : retélécharger l'outil pour le recontrôler.");
                    }
                    if (Sha256(fs) != known)
                    {
                        throw new ToolRefused(name + " a changé depuis son extraction : lancement refusé.");
                    }
                }
                foreach (var m in s.Mains)
                {
                    if (!lease.Locks.Any(f => Path.GetFileName(f.Name).Equals(m, StringComparison.OrdinalIgnoreCase)))
                    {
                        throw new ToolRefused(m + " est introuvable dans " + dir + ".");
                    }
                }
                return lease;
            }
            catch
            {
                lease.Dispose();
                throw;
            }
        }

        // ---------- Exécution ----------

        public static string Q(string path)
        {
            // Un antislash final échapperait le guillemet fermant (« C:\ »).
            var p = path.Replace("\"", "");
            return "\"" + (p.EndsWith("\\", StringComparison.Ordinal) ? p + "\\" : p) + "\"";
        }

        private static Encoding Oem()
        {
            try
            {
                return Encoding.GetEncoding(CultureInfo.CurrentCulture.TextInfo.OEMCodePage);
            }
            catch
            {
                return Encoding.UTF8;
            }
        }

        private static readonly Encoding StrictUtf8 = new UTF8Encoding(false, true);

        /// <summary>
        /// Lecture brute. Sysinternals écrit en UTF-16 quand la sortie est redirigée, MpCmdRun en UTF-8 et les autres en OEM :
        /// UTF-16 se repère au premier bloc, le reste se décide ligne par ligne.
        /// </summary>
        private static void Pump(Stream s, Action<string> onLine)
        {
            var buf = new byte[8192];
            bool? wide = null;
            var chars = new char[8200];
            var text = new StringBuilder();
            var raw = new MemoryStream();
            Decoder dec = null;
            int n;

            void Emit(string x)
            {
                if (x.Length > 0)
                {
                    onLine?.Invoke(x);
                }
            }
            void EmitRaw()
            {
                if (raw.Length == 0)
                {
                    return;
                }
                var b = raw.ToArray();
                raw.SetLength(0);
                string line;
                try
                {
                    line = StrictUtf8.GetString(b);
                }
                catch (ArgumentException)
                {
                    line = Oem().GetString(b);
                }
                Emit(line);
            }

            try
            {
                while ((n = s.Read(buf, 0, buf.Length)) > 0)
                {
                    var start = 0;
                    if (wide == null)
                    {
                        var bom = n >= 2 && buf[0] == 0xFF && buf[1] == 0xFE;
                        wide = bom || (n >= 4 && buf[1] == 0 && buf[3] == 0);
                        if (bom)
                        {
                            start = 2;
                        }
                        if (wide == true)
                        {
                            dec = Encoding.Unicode.GetDecoder();
                        }
                    }
                    if (wide == true)
                    {
                        var c = dec.GetChars(buf, start, n - start, chars, 0);
                        for (var i = 0; i < c; i++)
                        {
                            if (chars[i] == '\n' || chars[i] == '\r')
                            {
                                Emit(text.ToString());
                                text.Clear();
                            }
                            else
                            {
                                text.Append(chars[i]);
                            }
                        }
                    }
                    else
                    {
                        for (var i = start; i < n; i++)
                        {
                            if (buf[i] == 10 || buf[i] == 13)
                            {
                                EmitRaw();
                            }
                            else
                            {
                                raw.WriteByte(buf[i]);
                            }
                        }
                    }
                }
                Emit(text.ToString());
                EmitRaw();
            }
            catch { }
        }

        private static void KillTree(Process p)
        {
            try
            {
                using var k = Process.Start(new ProcessStartInfo(Sh.System32("taskkill.exe"), "/T /F /PID " + p.Id) { CreateNoWindow = true, UseShellExecute = false });
                k?.WaitForExit(4000);
            }
            catch { }
            try
            {
                if (!p.HasExited)
                {
                    p.Kill();
                }
            }
            catch { }
        }

        /// <summary>Lance un processus, sortie en flux. L'annulation tue tout l'arbre et confirme que le processus est bien mort.</summary>
        public static Task<ToolExit> Run(string exe, string args, string workDir, Action<string> onLine, CancellationToken ct, bool window = false)
        {
            return Task.Run(() =>
            {
                var r = new ToolExit();
                var psi = new ProcessStartInfo(exe, args)
                {
                    UseShellExecute = false,
                    CreateNoWindow = !window,
                    RedirectStandardOutput = !window,
                    RedirectStandardError = !window,
                    WorkingDirectory = workDir ?? Path.GetDirectoryName(exe)
                };
                try
                {
                    using var p = new Process { StartInfo = psi };
                    p.Start();
                    Task a = Task.CompletedTask, b = Task.CompletedTask;
                    if (!window)
                    {
                        a = Task.Run(() => Pump(p.StandardOutput.BaseStream, onLine));
                        b = Task.Run(() => Pump(p.StandardError.BaseStream, onLine));
                    }
                    using (ct.Register(() => KillTree(p)))
                    {
                        p.WaitForExit();
                    }
                    Task.WaitAll(new[] { a, b }, 3000);
                    r.Canceled = ct.IsCancellationRequested;
                    r.StillAlive = !p.HasExited;
                    r.Code = r.StillAlive ? -1 : p.ExitCode;
                }
                catch (Exception ex)
                {
                    r.Code = -1;
                    r.Error = ex.Message;
                }
                return r;
            });
        }
    }
}

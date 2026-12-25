using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace Vigie.Core
{
    public sealed class DownloadException : Exception
    {
        public DownloadException(string message, Exception inner = null) : base(message, inner) { }
    }

    public sealed class DriverDownloadProgress
    {
        public DriverDownloadProgress(double percent, string message)
        {
            Percent = percent;
            Message = message;
        }
        public double Percent { get; }
        public string Message { get; }
    }

    public sealed class DriverDownloadResult
    {
        public DriverDownloadResult(string folder, bool extracted)
        {
            Folder = folder;
            Extracted = extracted;
        }
        public string Folder { get; }
        public bool Extracted { get; }
    }

    /// <summary>
    /// Télécharge les paquets du Catalogue à côté de Vigie (sinon dans Téléchargements), sans rien installer.
    /// Un fichier n'y prend son nom définitif qu'une fois son SHA-256 égal à celui publié par Microsoft.
    /// </summary>
    public sealed class DriverDownloader
    {
        public const string ExtractedFolder = "Extrait";

        private const string DialogUrl = "https://www.catalog.update.microsoft.com/DownloadDialog.aspx";
        private const int BufferSize = 81920;

        private static readonly Guid DownloadsFolderId = new Guid("374DE290-123F-4565-9164-39C4925E467B");
        private static readonly TimeSpan StallTimeout = TimeSpan.FromSeconds(60);
        private static readonly string[] TrustedHostSuffixes = { ".windowsupdate.com", ".microsoft.com" };

        private readonly IDriverHttp _http;
        private readonly SemaphoreSlim _gate = new SemaphoreSlim(2);
        private readonly string _root;

        public DriverDownloader(IDriverHttp http = null, string rootFolder = null)
        {
            _http = http ?? new DriverHttp();
            _root = rootFolder ?? DefaultRoot;
        }

        public static string DefaultRoot => !string.IsNullOrEmpty(Settings.Current.DriversFolder) && Virt.HyperV.IsSafePath(Settings.Current.DriversFolder)
            ? Settings.Current.DriversFolder
            : Settings.Beside("Pilotes") ?? Path.Combine(DownloadsFolder(), "Vigie");

        public async Task<DriverDownloadResult> DownloadAsync(string updateId, string folderName, IProgress<DriverDownloadProgress> progress, CancellationToken ct)
        {
            progress.Report(new DriverDownloadProgress(0, "En attente…"));
            await _gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                progress.Report(new DriverDownloadProgress(0, "Recherche du fichier chez Microsoft…"));
                var files = await GetFilesAsync(updateId, ct).ConfigureAwait(false);

                var folder = Path.Combine(_root, SafeName(folderName));
                Directory.CreateDirectory(folder);

                var paths = new List<string>();
                for (var i = 0; i < files.Count; i++)
                {
                    paths.Add(await DownloadFileAsync(files[i], folder, i, files.Count, progress, ct).ConfigureAwait(false));
                }

                progress.Report(new DriverDownloadProgress(100, "Extraction…"));
                var extracted = await ExtractAsync(paths, folder, ct).ConfigureAwait(false);
                return new DriverDownloadResult(folder, extracted);
            }
            catch (DriverHttpException ex)
            {
                throw new DownloadException("Téléchargement impossible : " + ex.Message, ex);
            }
            catch (IOException ex)
            {
                throw new DownloadException("Écriture impossible : " + ex.Message, ex);
            }
            catch (UnauthorizedAccessException ex)
            {
                throw new DownloadException("Écriture impossible : " + ex.Message, ex);
            }
            finally
            {
                _gate.Release();
            }
        }

        public async Task<List<CatalogDownloadFile>> GetFilesAsync(string updateId, CancellationToken ct)
        {
            var payload = "[{\"size\":0,\"languages\":\"\",\"uidInfo\":\"" + updateId + "\",\"updateID\":\"" + updateId + "\"}]";
            var form = "updateIDs=" + Uri.EscapeDataString(payload) +
                       "&updateIDsBlockedForImport=&wsusApiPresent=&contentImport=&sku=&serverName=&ssl=&portNumber=&version=";
            try
            {
                return CatalogParser.ParseDownloadFiles(await _http.Post(DialogUrl, form, ct).ConfigureAwait(false), updateId);
            }
            catch (CatalogException ex)
            {
                throw new DownloadException(ex.Message, ex);
            }
        }

        private async Task<string> DownloadFileAsync(CatalogDownloadFile file, string folder, int index, int count, IProgress<DriverDownloadProgress> progress, CancellationToken ct)
        {
            var uri = TrustedUri(file.Url);
            var expected = ExpectedHash(file);
            var path = Path.Combine(folder, SafeName(Path.GetFileName(uri.LocalPath)));

            if (File.Exists(path) && (await HashOfAsync(path, ct).ConfigureAwait(false)).SequenceEqual(expected))
            {
                return path;
            }

            var partial = path + ".part";
            try
            {
                byte[] hash;
                using (var sha = SHA256.Create())
                using (var body = await _http.Open(uri, Vet, ct).ConfigureAwait(false))
                using (var target = new FileStream(partial, FileMode.Create, FileAccess.Write, FileShare.None, BufferSize, true))
                {
                    var buffer = new byte[BufferSize];
                    long received = 0;
                    int read;
                    while ((read = await ReadAsync(body, buffer, ct).ConfigureAwait(false)) > 0)
                    {
                        sha.TransformBlock(buffer, 0, read, null, 0);
                        await target.WriteAsync(buffer, 0, read, ct).ConfigureAwait(false);
                        received += read;
                        progress.Report(Describe(received, body.Length, index, count));
                    }
                    sha.TransformFinalBlock(new byte[0], 0, 0);
                    hash = sha.Hash;
                }

                if (!hash.SequenceEqual(expected))
                {
                    throw new DownloadException("Fichier rejeté : son SHA-256 ne correspond pas à celui publié par Microsoft.");
                }

                if (File.Exists(path))
                {
                    File.Delete(path);
                }
                File.Move(partial, path);
                return path;
            }
            finally
            {
                if (File.Exists(partial))
                {
                    File.Delete(partial);
                }
            }
        }

        private static async Task<int> ReadAsync(DriverHttpBody body, byte[] buffer, CancellationToken ct)
        {
            // Sans ce délai, une connexion figée laisserait le téléchargement « en cours » pour toujours.
            using var stall = CancellationTokenSource.CreateLinkedTokenSource(ct);
            stall.CancelAfter(StallTimeout);
            using (stall.Token.Register(body.Abort))
            {
                try
                {
                    return await body.Stream.ReadAsync(buffer, 0, buffer.Length, ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (stall.IsCancellationRequested && !ct.IsCancellationRequested)
                {
                    throw new DownloadException("Téléchargement interrompu : le serveur ne répond plus.", ex);
                }
            }
        }

        private static DriverDownloadProgress Describe(long received, long? total, int index, int count)
        {
            var size = (received / 1_048_576.0).ToString("0.0") + " Mo";
            if (!(total > 0))
            {
                return new DriverDownloadProgress(-1, size);
            }
            var percent = 100.0 * (index + (double)received / total.Value) / count;
            return new DriverDownloadProgress(percent, size + " sur " + (total.Value / 1_048_576.0).ToString("0.0") + " Mo");
        }

        private static void Vet(Uri u) => TrustedUri(u.AbsoluteUri);

        private static Uri TrustedUri(string url)
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps
                || !TrustedHostSuffixes.Any(s => uri.Host.EndsWith(s, StringComparison.OrdinalIgnoreCase)))
            {
                throw new DownloadException("Adresse de téléchargement refusée : " + url);
            }
            return uri;
        }

        private static byte[] ExpectedHash(CatalogDownloadFile file)
        {
            try
            {
                var hash = Convert.FromBase64String(file.Sha256);
                if (hash.Length == 32)
                {
                    return hash;
                }
            }
            // Traité comme une empreinte absente juste en dessous.
            catch (FormatException) { }
            throw new DownloadException("Microsoft ne publie pas de SHA-256 pour ce fichier : téléchargement refusé.");
        }

        private static Task<byte[]> HashOfAsync(string path, CancellationToken ct) => Task.Run(() =>
        {
            using var stream = File.OpenRead(path);
            using var sha = SHA256.Create();
            return sha.ComputeHash(stream);
        }, ct);

        /// <summary>Un .cab n'est pas directement utilisable par Windows : son INF est extrait à côté.</summary>
        private static async Task<bool> ExtractAsync(List<string> paths, string folder, CancellationToken ct)
        {
            var cabinets = paths.Where(p => p.EndsWith(".cab", StringComparison.OrdinalIgnoreCase)).ToList();
            if (cabinets.Count == 0)
            {
                return false;
            }

            var destination = Path.Combine(folder, ExtractedFolder);
            Directory.CreateDirectory(destination);

            foreach (var cabinet in cabinets)
            {
                var r = await Sh.Run(Path.Combine(Environment.SystemDirectory, "expand.exe"), "-F:* \"" + cabinet + "\" \"" + destination + "\"", null, ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                if (!r.Ok)
                {
                    return false;
                }
            }
            return Directory.EnumerateFiles(destination, "*.inf", SearchOption.AllDirectories).Any();
        }

        private static string SafeName(string name)
        {
            var bad = Path.GetInvalidFileNameChars();
            var safe = new string(name.Select(c => bad.Contains(c) ? '_' : c).ToArray()).Trim(' ', '.');
            return safe.Length > 0 ? safe : "paquet";
        }

        private static string DownloadsFolder() =>
            SHGetKnownFolderPath(DownloadsFolderId, 0, IntPtr.Zero, out var path) == 0
                ? path
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        private static extern int SHGetKnownFolderPath([MarshalAs(UnmanagedType.LPStruct)] Guid id, uint flags, IntPtr token, [MarshalAs(UnmanagedType.LPWStr)] out string path);
    }

    public enum InstallOutcome { Installed, RebootRequired, NotApplied, Cancelled, Failed }

    public sealed class InstallResult
    {
        public InstallResult(InstallOutcome outcome, string message)
        {
            Outcome = outcome;
            Message = message;
        }
        public InstallOutcome Outcome { get; }
        public string Message { get; }
        public bool IsDone => Outcome == InstallOutcome.Installed || Outcome == InstallOutcome.RebootRequired;
    }

    /// <summary>
    /// Installe un paquet extrait avec pnputil. Le code de retour ne suffit pas : pnputil réussit aussi
    /// quand il ajoute le paquet sans l'appliquer. Seule la version relue sur l'appareil fait foi.
    /// </summary>
    public sealed class DriverInstaller
    {
        public const int UserDeclined = 1223;

        private const int RebootRequiredCode = 3010, NoDeviceUpdatedCode = 259, VersionChecks = 5;

        private readonly Func<string, Task<int>> _run;
        private readonly Func<string, DriverVersion> _readVersion;
        private readonly TimeSpan _recheckDelay;

        public DriverInstaller(Func<string, Task<int>> run, Func<string, DriverVersion> readVersion = null, TimeSpan? recheckDelay = null)
        {
            _run = run;
            _readVersion = readVersion ?? ReadInstalledVersion;
            _recheckDelay = recheckDelay ?? TimeSpan.FromSeconds(1);
        }

        public async Task<InstallResult> InstallAsync(string folder, string instanceId, DriverVersion target)
        {
            var pattern = Path.Combine(folder, DriverDownloader.ExtractedFolder, "*.inf");
            var exitCode = await _run(pattern).ConfigureAwait(false);

            if (exitCode == UserDeclined)
            {
                return new InstallResult(InstallOutcome.Cancelled, "Installation annulée : autorisation refusée.");
            }

            if (exitCode != 0 && exitCode != RebootRequiredCode && exitCode != NoDeviceUpdatedCode)
            {
                return new InstallResult(InstallOutcome.Failed, "Windows a refusé l'installation (code " + exitCode + "). Le pilote actuel n'a pas changé.");
            }

            // L'appareil redémarre après pnputil : sa nouvelle version peut mettre un instant à apparaître.
            var installed = _readVersion(instanceId);
            for (var check = 1; check < VersionChecks && !Reached(installed, target); check++)
            {
                await Task.Delay(_recheckDelay).ConfigureAwait(false);
                installed = _readVersion(instanceId);
            }

            if (Reached(installed, target))
            {
                return exitCode == RebootRequiredCode
                    ? new InstallResult(InstallOutcome.RebootRequired, "Version " + installed + " installée. Redémarrez le PC pour terminer.")
                    : new InstallResult(InstallOutcome.Installed, "Installé : l'appareil utilise maintenant la version " + installed + ".");
            }

            if (exitCode == RebootRequiredCode)
            {
                return new InstallResult(InstallOutcome.RebootRequired, "Paquet installé. Redémarrez le PC pour que la nouvelle version s'applique.");
            }

            return new InstallResult(InstallOutcome.NotApplied,
                "Paquet ajouté à Windows, mais l'appareil garde la version " + (installed?.Text ?? "actuelle") + " : Windows a préféré ce pilote.");
        }

        private static bool Reached(DriverVersion installed, DriverVersion target) => installed != null && target != null && installed >= target;

        private static DriverVersion ReadInstalledVersion(string instanceId) =>
            DeviceEnumerator.EnumerateAll().FirstOrDefault(d => d.InstanceId.Equals(instanceId, StringComparison.OrdinalIgnoreCase))?.DriverVersion;

        public static string PnpUtilArguments(string pattern) => "/add-driver \"" + pattern + "\" /subdirs /install";

        /// <summary>En administrateur, pnputil tourne directement et sa sortie suit dans la Boîte noire. Sinon Windows demande l'autorisation.</summary>
        public static Task<int> RunPnpUtilAsync(string pattern, Action<string> onLine)
        {
            var exe = Path.Combine(Environment.SystemDirectory, "pnputil.exe");
            return Elevation.IsAdmin
                ? Sh.Run(exe, PnpUtilArguments(pattern), onLine).ContinueWith(t => t.Result.Code, TaskScheduler.Default)
                : Task.Run(() => RunElevated(exe, PnpUtilArguments(pattern)));
        }

        private static int RunElevated(string exe, string args)
        {
            try
            {
                using var p = Process.Start(new ProcessStartInfo(exe, args) { UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden });
                if (p == null)
                {
                    throw new InvalidOperationException("pnputil n'a pas démarré.");
                }
                p.WaitForExit();
                return p.ExitCode;
            }
            catch (Win32Exception ex) when (ex.NativeErrorCode == UserDeclined)
            {
                return UserDeclined;
            }
        }
    }
}

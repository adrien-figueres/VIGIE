using System;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;

namespace Vigie.Core.Updates
{
    /// <summary>
    /// Télécharge la nouvelle version à côté de Vigie.exe, la contrôle, puis l'échange avec l'exécutable en cours.
    /// Windows interdit d'effacer un exécutable qui tourne, mais permet de le renommer : l'ancien part au lancement suivant.
    /// </summary>
    public static class UpdateInstaller
    {
        private const string DownloadSuffix = ".maj";
        private const string PreviousSuffix = ".ancien";
        private static readonly TimeSpan DownloadTimeout = TimeSpan.FromMinutes(15);

        public static string ExecutablePath => Assembly.GetExecutingAssembly().Location;

        /// <summary>Faux dans Program Files sans élévation, ou sur un support verrouillé.</summary>
        public static bool CanReplaceExecutable => Settings.Beside("") != null;

        /// <summary>Télécharge, contrôle et met en place la version. Vigie doit ensuite redémarrer.</summary>
        public static async Task Install(UpdateRelease release, Action<int> reportPercent)
        {
            string executablePath = ExecutablePath;
            string downloadPath = executablePath + DownloadSuffix;

            try
            {
                await Download(release, downloadPath, reportPercent).ConfigureAwait(false);
                await Task.Run(() => VerifyAndReplace(release, downloadPath, executablePath)).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is IOException || exception is UnauthorizedAccessException
                || exception is WebException || exception is ObjectDisposedException || exception is OperationCanceledException || exception is ToolRefused)
            {
                throw new UpdateException(Describe(exception), exception);
            }
            finally
            {
                TryDelete(downloadPath);
            }
        }

        /// <summary>Lance la version en place. Un Vigie élevé transmet son élévation, sans nouvelle demande de Windows.</summary>
        public static void StartNewVersion(string page)
        {
            string arguments = "--page=" + page;

            if (Settings.Current.Ghost)
            {
                arguments += " --ghost";
            }
            using (Process.Start(new ProcessStartInfo(ExecutablePath, arguments) { UseShellExecute = false }))
            {
            }
        }

        /// <summary>Efface l'ancienne version. Elle peut rester verrouillée quelques instants, le temps que son processus s'arrête.</summary>
        public static async Task DeletePreviousVersion()
        {
            string previousPath = ExecutablePath + PreviousSuffix;

            for (int attempt = 0; attempt < 10; attempt++)
            {
                if (!File.Exists(previousPath) || TryDelete(previousPath))
                {
                    return;
                }
                await Task.Delay(1000).ConfigureAwait(false);
            }
        }

        private static async Task Download(UpdateRelease release, string downloadPath, Action<int> reportPercent)
        {
            byte[] buffer = new byte[1 << 16];
            long receivedBytes = 0;
            int lastPercent = -1;

            using (CancellationTokenSource timeout = new CancellationTokenSource(DownloadTimeout))
            using (HttpWebResponse response = await ToolFetcher.Follow(release.DownloadUrl, "GET", null, timeout.Token).ConfigureAwait(false))
            using (Stream network = response.GetResponseStream())
            using (timeout.Token.Register(response.Close))
            using (FileStream file = new FileStream(downloadPath, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                while (true)
                {
                    int readBytes = await network.ReadAsync(buffer, 0, buffer.Length, timeout.Token).ConfigureAwait(false);
                    int percent;

                    if (readBytes == 0)
                    {
                        break;
                    }
                    receivedBytes += readBytes;
                    if (receivedBytes > release.Size)
                    {
                        throw new UpdateException("Le fichier reçu dépasse la taille annoncée.");
                    }
                    await file.WriteAsync(buffer, 0, readBytes, timeout.Token).ConfigureAwait(false);
                    percent = (int)(receivedBytes * 100 / release.Size);
                    if (percent != lastPercent)
                    {
                        lastPercent = percent;
                        reportPercent(percent);
                    }
                }
            }
            if (receivedBytes != release.Size)
            {
                throw new UpdateException("Téléchargement incomplet.");
            }
        }

        private static void VerifyAndReplace(UpdateRelease release, string downloadPath, string executablePath)
        {
            // Ouvert sans partage d'écriture jusqu'à l'échange : le contenu contrôlé est celui mis en place.
            using (FileStream lockedFile = new FileStream(downloadPath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
            {
                Verify(lockedFile, release, executablePath);
                Replace(downloadPath, executablePath);
            }
        }

        /// <summary>Trois contrôles : l'empreinte publiée, la signature du Vigie en cours, et le numéro inscrit dans l'exécutable.</summary>
        internal static void Verify(FileStream candidate, UpdateRelease release, string executablePath)
        {
            string signatureProblem;
            Version embeddedVersion;

            if (!string.Equals(ToolFetcher.Sha256(candidate), release.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                throw new UpdateException("L'empreinte du fichier reçu diffère de celle publiée : mise à jour refusée.");
            }
            signatureProblem = Authenticode.CompareSigner(candidate, executablePath);
            if (signatureProblem != null)
            {
                throw new UpdateException("Mise à jour refusée. " + signatureProblem);
            }
            // Sans ce contrôle, un ancien Vigie, bien signé, pourrait être republié sous un numéro plus récent.
            embeddedVersion = ReadVersion(candidate.Name);
            if (!string.Equals(VersionVigie.Formater(embeddedVersion), release.DisplayVersion, StringComparison.Ordinal))
            {
                throw new UpdateException("Le fichier reçu est la version " + VersionVigie.Formater(embeddedVersion) + ", pas la " + release.DisplayVersion + " : mise à jour refusée.");
            }
        }

        private static Version ReadVersion(string path)
        {
            try
            {
                return AssemblyName.GetAssemblyName(path).Version;
            }
            catch (BadImageFormatException exception)
            {
                throw new UpdateException("Le fichier reçu n'est pas un Vigie valide.", exception);
            }
        }

        /// <summary>Échange les deux fichiers. Si le nouveau ne se met pas en place, l'ancien reprend son nom.</summary>
        internal static void Replace(string newPath, string executablePath)
        {
            string previousPath = executablePath + PreviousSuffix;

            File.Delete(previousPath);
            File.Move(executablePath, previousPath);
            try
            {
                File.Move(newPath, executablePath);
            }
            catch
            {
                File.Move(previousPath, executablePath);
                throw;
            }
        }

        private static bool TryDelete(string path)
        {
            try
            {
                File.Delete(path);
                return true;
            }
            catch (Exception exception) when (exception is IOException || exception is UnauthorizedAccessException)
            {
                return false;
            }
        }

        private static string Describe(Exception exception)
        {
            if (exception is OperationCanceledException)
            {
                return "Le téléchargement a pris trop de temps.";
            }
            if (exception is WebException)
            {
                return "Le téléchargement a échoué : " + exception.Message;
            }
            return exception.Message;
        }
    }
}

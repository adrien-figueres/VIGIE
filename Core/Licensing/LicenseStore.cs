using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Threading;
using Microsoft.Win32;

namespace Vigie.Core.Licensing
{
    internal sealed class StoredSession
    {
        public string UserId { get; set; }
        public string Email { get; set; }
        public string RefreshToken { get; set; }
        public string License { get; set; }
        public long LastSeenTicks { get; set; }
        // Gardé pour que les autres instances (fenêtre, tâche planifiée) s'en servent au lieu de renouveler : chaque
        // renouvellement fait tourner le jeton de renouvellement, et l'ancien, rejoué, ferme la session sur le serveur.
        public string AccessToken { get; set; }
        public long AccessUntilTicks { get; set; }
    }

    /// <summary>
    /// Session chiffrée par DPAPI pour le compte Windows courant, comme ApiVault : copiée ailleurs, elle est illisible.
    /// En mode Fantôme ou sur support en lecture seule, rien n'est écrit et il faut se reconnecter à chaque lancement.
    /// </summary>
    internal static class LicenseStore
    {
        private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("Vigie.License.v1");
        private static readonly byte[] SeenEntropy = Encoding.UTF8.GetBytes("Vigie.Seen.v1");
        private const string SeenKey = @"Software\Vigie";
        private static string SeenName => LicenseConfig.Current.Id.Length == 0 ? "vu" : "vu-" + LicenseConfig.Current.Id;
        // Un fichier par serveur : les jetons de l'un ne valent rien sur l'autre, et en changer ne déconnecte pas.
        private static string FilePath => Path.Combine(Settings.DataDir, LicenseConfig.Current.Id.Length == 0 ? "compte.dpapi" : "compte-" + LicenseConfig.Current.Id + ".dpapi");

        public static StoredSession Load()
        {
            if (Settings.Current.Ghost) return null;
            try
            {
                if (!File.Exists(FilePath)) return null;
                var plain = ProtectedData.Unprotect(File.ReadAllBytes(FilePath), Entropy, DataProtectionScope.CurrentUser);
                try { return Json.Read<StoredSession>(Encoding.UTF8.GetString(plain)); }
                finally { Array.Clear(plain, 0, plain.Length); }
            }
            catch (Exception ex) when (ex is CryptographicException || ex is IOException || ex is UnauthorizedAccessException
                || ex is ArgumentException || ex is InvalidOperationException)
            {
                return null;
            }
        }

        public static void Save(StoredSession s)
        {
            if (Settings.Current.Ghost || !Settings.Writable) return;
            byte[] plain = null;
            try
            {
                plain = Encoding.UTF8.GetBytes(Json.Write(s));
                var cipher = ProtectedData.Protect(plain, Entropy, DataProtectionScope.CurrentUser);
                Directory.CreateDirectory(Settings.DataDir);
                var temp = FilePath + ".tmp";
                File.WriteAllBytes(temp, cipher);
                // Pas de File.Replace : il échoue sur certains supports amovibles.
                File.Delete(FilePath);
                File.Move(temp, FilePath);
                SaveSeen(s.LastSeenTicks);
            }
            catch (Exception ex) when (ex is CryptographicException || ex is IOException || ex is UnauthorizedAccessException) { }
            finally { if (plain != null) Array.Clear(plain, 0, plain.Length); }
        }

        /// <summary>
        /// Dernière heure vue, gardée aussi hors du fichier de session : remettre une ancienne copie de ce fichier
        /// ne suffit plus à faire passer un recul d'horloge. Le repère n'est jamais effacé, il ne fait que monter.
        /// </summary>
        public static long LoadSeen()
        {
            if (Settings.Current.Ghost) return 0;
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(SeenKey);
                if (!(key?.GetValue(SeenName) is byte[] cipher)) return 0;
                var plain = ProtectedData.Unprotect(cipher, SeenEntropy, DataProtectionScope.CurrentUser);
                return plain.Length == 8 ? BitConverter.ToInt64(plain, 0) : 0;
            }
            catch (Exception ex) when (ex is CryptographicException || ex is IOException || ex is UnauthorizedAccessException
                || ex is System.Security.SecurityException) { return 0; }
        }

        private static void SaveSeen(long ticks)
        {
            if (ticks <= LoadSeen()) return;
            try
            {
                using var key = Registry.CurrentUser.CreateSubKey(SeenKey);
                key?.SetValue(SeenName, ProtectedData.Protect(BitConverter.GetBytes(ticks), SeenEntropy, DataProtectionScope.CurrentUser), RegistryValueKind.Binary);
            }
            catch (Exception ex) when (ex is CryptographicException || ex is IOException || ex is UnauthorizedAccessException
                || ex is System.Security.SecurityException) { }
        }

        /// <summary>
        /// Verrou commun à toutes les instances de Vigie de cette session Windows, pris pendant qu'on lit, renouvelle ou écrit la
        /// session : deux instances qui renouvellent avec le même jeton font fermer la session par le serveur. Un sémaphore
        /// plutôt qu'un mutex, car il se libère depuis n'importe quel fil après un await. Si une instance meurt en le tenant,
        /// l'attente bornée laisse passer les autres. Bloquant : à appeler hors du fil UI quand l'attente peut durer.
        /// </summary>
        public static IDisposable Acquire()
        {
            var name = @"Local\Vigie.Compte." + (LicenseConfig.Current.Id.Length == 0 ? "principal" : LicenseConfig.Current.Id);
            Semaphore sem;
            try { sem = new Semaphore(1, 1, name); }
            catch (Exception ex) when (ex is UnauthorizedAccessException || ex is IOException || ex is WaitHandleCannotBeOpenedException)
            {
                return new Held(null, false);   // ouvert par une instance élevée : on continue sans verrou plutôt que de bloquer
            }
            bool got;
            try { got = sem.WaitOne(TimeSpan.FromSeconds(30)); }
            catch (AbandonedMutexException) { got = true; }
            return new Held(sem, got);
        }

        private sealed class Held : IDisposable
        {
            private Semaphore _sem;
            private readonly bool _got;
            public Held(Semaphore sem, bool got) { _sem = sem; _got = got; }
            public void Dispose()
            {
                var sem = Interlocked.Exchange(ref _sem, null);
                if (sem == null) return;
                try { if (_got) sem.Release(); }
                catch (SemaphoreFullException) { }
                sem.Dispose();
            }
        }

        public static void Clear()
        {
            try { File.Delete(FilePath); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        /// <summary>Mode Fantôme : retire les repères de tous les serveurs. Sans session gardée, ils ne protègent plus rien.</summary>
        public static void ClearSeen()
        {
            try
            {
                using (var key = Registry.CurrentUser.OpenSubKey(SeenKey, true))
                {
                    if (key == null) return;
                    foreach (var name in key.GetValueNames().Where(n => n == "vu" || n.StartsWith("vu-", StringComparison.Ordinal)))
                        key.DeleteValue(name, false);
                    if (key.ValueCount > 0 || key.SubKeyCount > 0) return;
                }
                Registry.CurrentUser.DeleteSubKey(SeenKey, false);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is System.Security.SecurityException) { }
        }
    }

    internal static class DeviceIdentity
    {
        /// <summary>
        /// Empreinte de la machine, propre à chaque compte : le serveur ne peut pas relier deux comptes par leur poste,
        /// et l'identifiant Windows ne quitte jamais la machine. Null si Windows ne le fournit pas.
        /// </summary>
        public static string For(string userId)
        {
            string guid;
            try
            {
                using var hive = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
                using var key = hive.OpenSubKey(@"SOFTWARE\Microsoft\Cryptography");
                guid = key?.GetValue("MachineGuid") as string;
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException || ex is System.Security.SecurityException || ex is IOException) { return null; }
            if (string.IsNullOrEmpty(guid)) return null;

            using var sha = SHA256.Create();
            var hash = sha.ComputeHash(Encoding.UTF8.GetBytes("Vigie.Device.v1|" + guid + "|" + userId));
            return string.Concat(hash.Select(b => b.ToString("x2")));
        }
    }
}

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Vigie.Core
{
    /// <summary>
    /// Clés API personnelles. En mémoire par défaut ; sur demande, chiffrées par DPAPI pour le compte courant.
    /// Une clé mémorisée n'est donc lisible que par ce compte sur ce PC : elle ne suit pas la clé USB.
    /// Aucune méthode d'ici ne journalise ; <see cref="Scrub"/> sert à ceux qui tracent.
    /// </summary>
    public static class ApiVault
    {
        private static readonly object Gate = new object();
        private static readonly Dictionary<string, string> Keys = new Dictionary<string, string>();
        private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("Vigie.ApiVault.v1");
        private static readonly Regex KeyRx = new Regex(@"^[A-Za-z0-9_\-\.]{8,256}\z", RegexOptions.Compiled);
        private static readonly Regex IdRx = new Regex(@"^[a-z0-9]{1,32}\z", RegexOptions.Compiled);

        private static string FileOf(string id)
        {
            if (!IdRx.IsMatch(id ?? ""))
            {
                throw new ArgumentException("Identifiant de service invalide.");
            }
            return Path.Combine(Settings.DataDir, "cle-" + id + ".dpapi");
        }

        public static bool IsValidKey(string key) => key != null && KeyRx.IsMatch(key);

        /// <summary>Mémorisation possible : ni mode Fantôme, ni support en lecture seule.</summary>
        public static bool CanRemember => !Settings.Current.Ghost && Settings.Writable;

        public static bool IsRemembered(string id)
        {
            if (Settings.Current.Ghost)
            {
                return false;
            }
            try
            {
                return File.Exists(FileOf(id));
            }
            catch (IOException)
            {
                return false;
            }
        }

        /// <summary>La clé en mémoire, sinon la clé mémorisée. Null si aucune, ou illisible depuis ce compte.</summary>
        public static string Get(string id)
        {
            lock (Gate)
            {
                if (Keys.TryGetValue(id, out var k))
                {
                    return k;
                }
                if (Settings.Current.Ghost)
                {
                    return null;
                }
                try
                {
                    var f = FileOf(id);
                    if (!File.Exists(f))
                    {
                        return null;
                    }
                    var plain = ProtectedData.Unprotect(File.ReadAllBytes(f), Entropy, DataProtectionScope.CurrentUser);
                    k = Encoding.UTF8.GetString(plain);
                    Array.Clear(plain, 0, plain.Length);
                    if (!IsValidKey(k))
                    {
                        return null;
                    }
                    Keys[id] = k;
                    return k;
                }
                catch (CryptographicException)
                {
                    return null;
                }
                catch (IOException)
                {
                    return null;
                }
                catch (UnauthorizedAccessException)
                {
                    return null;
                }
            }
        }

        public static bool Has(string id) => Get(id) != null;

        /// <summary>Présente sur disque mais indéchiffrable : autre compte ou autre PC.</summary>
        public static bool IsUnreadable(string id) => IsRemembered(id) && Get(id) == null;

        /// <summary>Renvoie un message d'erreur, ou null si tout va bien.</summary>
        public static string Set(string id, string key, bool remember)
        {
            key = key?.Trim();
            if (!IsValidKey(key))
            {
                return "Format de clé inattendu.";
            }
            lock (Gate)
            {
                Keys[id] = key;
                if (!remember)
                {
                    DeleteFile(id);
                    return null;
                }
                if (!CanRemember)
                {
                    return "Clé gardée pour cette session : mode Fantôme ou support en lecture seule.";
                }
                byte[] plain = null;
                try
                {
                    plain = Encoding.UTF8.GetBytes(key);
                    var cipher = ProtectedData.Protect(plain, Entropy, DataProtectionScope.CurrentUser);
                    Directory.CreateDirectory(Settings.DataDir);
                    File.WriteAllBytes(FileOf(id), cipher);
                    return null;
                }
                catch (Exception ex) when (ex is CryptographicException || ex is IOException || ex is UnauthorizedAccessException)
                {
                    return "Clé gardée pour cette session : le chiffrement ou l'écriture a échoué.";
                }
                finally
                {
                    if (plain != null)
                    {
                        Array.Clear(plain, 0, plain.Length);
                    }
                }
            }
        }

        public static void Forget(string id)
        {
            lock (Gate)
            {
                Keys.Remove(id);
                DeleteFile(id);
            }
        }

        private static void DeleteFile(string id)
        {
            try
            {
                File.Delete(FileOf(id));
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        /// <summary>Retire toute clé connue d'un texte destiné au Journal ou à un rapport.</summary>
        public static string Scrub(string text)
        {
            if (string.IsNullOrEmpty(text))
            {
                return text;
            }
            lock (Gate)
            {
                foreach (var k in Keys.Values.Where(v => v.Length > 0))
                {
                    text = text.Replace(k, "[clé masquée]");
                }
            }
            return text;
        }
    }
}

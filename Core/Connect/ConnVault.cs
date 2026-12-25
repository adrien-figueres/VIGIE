using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace Vigie.Core.Connect
{
    public enum VaultState { Locked, Open }

    /// <summary>
    /// Coffre des connexions : tout le contenu, et pas seulement les mots de passe, est chiffré d'un bloc.
    /// Une clé de données aléatoire (AES-256-CBC puis HMAC-SHA256 sur l'en-tête et le chiffré) est enveloppée deux fois au plus :
    /// par DPAPI, qui ouvre le coffre sans question pour ce compte sur ce PC, et par un mot de passe maître (PBKDF2-SHA256),
    /// seul moyen de rouvrir le coffre sur un autre poste, la clé USB de Vigie par exemple.
    /// Avec un mot de passe maître et sans DPAPI, voler le dossier de Vigie, ou le compte Windows, ne suffit plus.
    /// </summary>
    public static class ConnVault
    {
        private const int Iterations = 600_000;
        private static readonly byte[] Magic = Encoding.ASCII.GetBytes("VGCX");
        private const byte Version = 1;
        private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("Vigie.ConnVault.v1");
        private static readonly object Gate = new object();

        private static byte[] _key;          // 32 octets de chiffrement puis 32 d'authentification
        private static byte[] _wrapDpapi;    // vide : pas d'ouverture automatique
        private static byte[] _masterSalt, _wrapMaster;
        private static int _masterIterations;

        public static VaultData Data { get; private set; }
        public static VaultState State => Data == null ? VaultState.Locked : VaultState.Open;
        public static bool HasMaster => _wrapMaster != null;
        public static bool AutoUnlock => _wrapDpapi != null && _wrapDpapi.Length > 0;
        public static DateTime LastActivity { get; private set; } = DateTime.UtcNow;

        public static event Action Changed;

        public static string FilePath => Path.Combine(Settings.DataDir, "connexions.coffre");
        public static bool Exists => !Settings.Current.Ghost && File.Exists(FilePath);

        /// <summary>Mode Fantôme ou dossier en lecture seule : le coffre ne vit qu'en mémoire.</summary>
        public static bool Persistent => !Settings.Current.Ghost && Settings.Writable;

        public static void Touch() => LastActivity = DateTime.UtcNow;

        /// <summary>
        /// Ouvre le coffre sans question si DPAPI le peut, ou en crée un neuf. Retourne null si ouvert,
        /// sinon la raison pour laquelle il faut le mot de passe maître.
        /// </summary>
        public static string OpenAuto()
        {
            lock (Gate)
            {
                if (Data != null)
                {
                    return null;
                }
                if (!Exists)
                {
                    _key = Random(64);
                    _wrapDpapi = Protect(_key);
                    _wrapMaster = _masterSalt = null;
                    Data = new VaultData();
                    Touch();
                    return Save();
                }
                try
                {
                    var file = Read();
                    if (file.Dpapi.Length == 0)
                    {
                        return "Coffre protégé par un mot de passe maître.";
                    }
                    var key = ProtectedData.Unprotect(file.Dpapi, Entropy, DataProtectionScope.CurrentUser);
                    return Finish(file, key);
                }
                catch (CryptographicException)
                {
                    return "Coffre créé sur un autre compte ou un autre PC : entrez le mot de passe maître.";
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is InvalidDataException)
                {
                    return "Coffre illisible : " + ex.Message;
                }
            }
        }

        public static string Unlock(string master)
        {
            if (string.IsNullOrEmpty(master))
            {
                return "Mot de passe maître vide.";
            }
            lock (Gate)
            {
                if (Data != null)
                {
                    return null;
                }
                try
                {
                    var file = Read();
                    if (file.Master == null)
                    {
                        return "Ce coffre n'a pas de mot de passe maître.";
                    }
                    var key = UnwrapMaster(master, file.Salt, file.Iterations, file.Master);
                    if (key == null)
                    {
                        return "Mot de passe maître incorrect.";
                    }
                    var error = Finish(file, key);
                    // Le coffre suit Vigie sur un autre poste : DPAPI d'ici ne peut pas lire l'ancienne enveloppe, on la refait.
                    if (error == null && file.Dpapi.Length > 0 && !CanUnprotect(file.Dpapi))
                    {
                        _wrapDpapi = Protect(_key);
                        Save();
                    }
                    return error;
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is InvalidDataException)
                {
                    return "Coffre illisible : " + ex.Message;
                }
            }
        }

        private static string Finish(VaultFile file, byte[] key)
        {
            var plain = Decrypt(key, file.Header, file.Body);
            if (plain == null)
            {
                Array.Clear(key, 0, key.Length);
                return "Coffre altéré : son contenu ne correspond plus à sa signature. Rien n'a été chargé.";
            }
            try
            {
                Data = Json.Read<VaultData>(Encoding.UTF8.GetString(plain)) ?? new VaultData();
                Normalize(Data);
            }
            catch (Exception ex) when (ex is ArgumentException || ex is InvalidOperationException)
            {
                Array.Clear(key, 0, key.Length);
                return "Coffre illisible : contenu inattendu.";
            }
            finally
            {
                Array.Clear(plain, 0, plain.Length);
            }
            _key = key;
            _wrapDpapi = file.Dpapi;
            _wrapMaster = file.Master;
            _masterSalt = file.Salt;
            _masterIterations = file.Iterations;
            Touch();
            Changed?.Invoke();
            return null;
        }

        private static void Normalize(VaultData d)
        {
            d.Folders = d.Folders ?? new System.Collections.Generic.List<ConnFolder>();
            d.Entries = d.Entries ?? new System.Collections.Generic.List<ConnEntry>();
            foreach (var e in d.Entries)
            {
                e.Opts = e.Opts ?? new System.Collections.Generic.Dictionary<string, string>();
                e.Secrets = e.Secrets ?? new System.Collections.Generic.Dictionary<string, string>();
            }
            // Un dossier dont le parent a disparu remonte à la racine plutôt que de disparaître avec ses sessions.
            var ids = d.Folders.Select(f => f.Id).ToList();
            foreach (var f in d.Folders)
            {
                if (f.Parent is Guid p && (!ids.Contains(p) || p == f.Id))
                {
                    f.Parent = null;
                }
            }
            foreach (var e in d.Entries)
            {
                if (e.Folder is Guid p && !ids.Contains(p))
                {
                    e.Folder = null;
                }
            }
        }

        /// <summary>Oublie le contenu et la clé. Les sessions déjà ouvertes continuent.</summary>
        public static void Lock()
        {
            lock (Gate)
            {
                if (!HasMaster && AutoUnlock)
                {
                    return; // sans mot de passe maître, verrouiller ne protégerait rien
                }
                if (_key != null)
                {
                    Array.Clear(_key, 0, _key.Length);
                }
                _key = null;
                Data = null;
            }
            Changed?.Invoke();
        }

        /// <summary>Verrouille si l'inactivité dépasse le délai. Appelé par une minuterie de l'interface.</summary>
        public static void LockIfIdle()
        {
            var minutes = Data?.AutoLock ?? 0;
            if (HasMaster && !AutoUnlock && minutes > 0 && DateTime.UtcNow - LastActivity > TimeSpan.FromMinutes(minutes))
            {
                Lock();
            }
        }

        /// <summary>
        /// Pose, change ou retire le mot de passe maître. <paramref name="autoUnlock"/> garde l'ouverture par le compte Windows :
        /// pratique, mais un programme lancé sous ce compte pourrait alors ouvrir le coffre.
        /// </summary>
        public static string SetMaster(string master, bool autoUnlock)
        {
            lock (Gate)
            {
                if (Data == null)
                {
                    return "Coffre verrouillé.";
                }
                if (master == null)
                {
                    _wrapMaster = _masterSalt = null;
                    _wrapDpapi = Protect(_key);
                }
                else
                {
                    var weak = Weakness(master);
                    if (weak != null)
                    {
                        return weak;
                    }
                    _masterSalt = Random(16);
                    _masterIterations = Iterations;
                    _wrapMaster = WrapMaster(master, _masterSalt, _masterIterations, _key);
                    _wrapDpapi = autoUnlock ? Protect(_key) : new byte[0];
                }
                return Save();
            }
        }

        public static string Weakness(string master)
        {
            if (master.Length < 12)
            {
                return "Au moins 12 signes : ce mot de passe protège toutes vos connexions.";
            }
            var kinds = new[] { master.Any(char.IsLower), master.Any(char.IsUpper), master.Any(char.IsDigit), master.Any(c => !char.IsLetterOrDigit(c)) }.Count(b => b);
            if (kinds < 3 && master.Length < 20)
            {
                return "Mélangez au moins trois sortes de signes (minuscules, majuscules, chiffres, symboles), ou passez à 20 signes.";
            }
            if (master.Distinct().Count() < 6)
            {
                return "Trop de signes répétés.";
            }
            return null;
        }

        /// <summary>Écrit le coffre. Retourne null, ou un message si rien n'a pu être écrit (le contenu reste en mémoire).</summary>
        public static string Save()
        {
            lock (Gate)
            {
                Touch();
                if (Data == null || _key == null)
                {
                    return "Coffre verrouillé.";
                }
                Changed?.Invoke();
                if (!Persistent)
                {
                    return null;
                }
                byte[] plain = null;
                try
                {
                    plain = Encoding.UTF8.GetBytes(Json.Write(Data));
                    var header = Header();
                    var body = Encrypt(_key, header, plain);
                    Directory.CreateDirectory(Settings.DataDir);
                    var tmp = FilePath + ".neuf";
                    using (var f = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
                    {
                        f.Write(header, 0, header.Length);
                        f.Write(body, 0, body.Length);
                        f.Flush(true);
                    }
                    try
                    {
                        File.SetAccessControl(tmp, Virt.VmKeys.SealedFile());
                    }
                    catch (Exception ex) when (ex is UnauthorizedAccessException || ex is InvalidOperationException || ex is PlatformNotSupportedException) { } // FAT : pas d'ACL, le chiffrement suffit
                    if (File.Exists(FilePath))
                    {
                        File.Replace(tmp, FilePath, FilePath + ".precedent", true);
                    }
                    else
                    {
                        File.Move(tmp, FilePath);
                    }
                    return null;
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is CryptographicException)
                {
                    Journal.Note("Coffre des connexions non enregistré", ex.Message, JournalLevel.Error);
                    return "Coffre non enregistré : " + ex.Message;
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

        // ---------- Format ----------
        // "VGCX" | version | len + DPAPI | 0/1 [ sel 16 | itérations | len + enveloppe maître ] | IV 16 | chiffré | HMAC 32

        private sealed class VaultFile
        {
            public byte[] Header, Body, Dpapi, Salt, Master;
            public int Iterations;
        }

        private static byte[] Header()
        {
            using var ms = new MemoryStream();
            using var w = new BinaryWriter(ms);
            w.Write(Magic);
            w.Write(Version);
            var dpapi = _wrapDpapi ?? new byte[0];
            w.Write(dpapi.Length);
            w.Write(dpapi);
            w.Write((byte)(_wrapMaster == null ? 0 : 1));
            if (_wrapMaster != null)
            {
                w.Write(_masterSalt);
                w.Write(_masterIterations);
                w.Write(_wrapMaster.Length);
                w.Write(_wrapMaster);
            }
            w.Flush();
            return ms.ToArray();
        }

        private static VaultFile Read()
        {
            var all = File.ReadAllBytes(FilePath);
            using var ms = new MemoryStream(all);
            using var r = new BinaryReader(ms);
            if (!r.ReadBytes(4).SequenceEqual(Magic) || r.ReadByte() != Version)
            {
                throw new InvalidDataException("format inconnu");
            }
            var file = new VaultFile { Dpapi = Bounded(r, 4096) };
            if (r.ReadByte() == 1)
            {
                file.Salt = r.ReadBytes(16);
                file.Iterations = r.ReadInt32();
                if (file.Iterations < 100_000 || file.Iterations > 10_000_000)
                {
                    throw new InvalidDataException("paramètres de dérivation refusés");
                }
                file.Master = Bounded(r, 256);
            }
            var at = (int)ms.Position;
            file.Header = all.Take(at).ToArray();
            file.Body = all.Skip(at).ToArray();
            return file;
        }

        private static byte[] Bounded(BinaryReader r, int max)
        {
            var n = r.ReadInt32();
            if (n < 0 || n > max)
            {
                throw new InvalidDataException("en-tête altéré");
            }
            var b = r.ReadBytes(n);
            if (b.Length != n)
            {
                throw new InvalidDataException("fichier tronqué");
            }
            return b;
        }

        // ---------- Primitives ----------

        private static byte[] Random(int n)
        {
            var b = new byte[n];
            using var rng = RandomNumberGenerator.Create();
            rng.GetBytes(b);
            return b;
        }

        private static byte[] Protect(byte[] key) => ProtectedData.Protect(key, Entropy, DataProtectionScope.CurrentUser);

        private static bool CanUnprotect(byte[] wrap)
        {
            try
            {
                var k = ProtectedData.Unprotect(wrap, Entropy, DataProtectionScope.CurrentUser);
                Array.Clear(k, 0, k.Length);
                return true;
            }
            catch (CryptographicException)
            {
                return false;
            }
        }

        /// <summary>IV aléatoire, AES-256-CBC, puis HMAC-SHA256 sur en-tête, IV et chiffré : rien n'est déchiffré avant contrôle.</summary>
        private static byte[] Encrypt(byte[] key, byte[] header, byte[] plain)
        {
            using var aes = Aes.Create();
            aes.Key = key.Take(32).ToArray();
            aes.IV = Random(16);
            aes.Mode = CipherMode.CBC;
            aes.Padding = PaddingMode.PKCS7;
            byte[] cipher;
            using (var enc = aes.CreateEncryptor())
            {
                cipher = enc.TransformFinalBlock(plain, 0, plain.Length);
            }
            var body = aes.IV.Concat(cipher).ToArray();
            using var mac = new HMACSHA256(key.Skip(32).Take(32).ToArray());
            var tag = mac.ComputeHash(header.Concat(body).ToArray());
            return body.Concat(tag).ToArray();
        }

        private static byte[] Decrypt(byte[] key, byte[] header, byte[] body)
        {
            if (body.Length < 16 + 16 + 32)
            {
                return null;
            }
            var tag = body.Skip(body.Length - 32).ToArray();
            var data = body.Take(body.Length - 32).ToArray();
            using (var mac = new HMACSHA256(key.Skip(32).Take(32).ToArray()))
            {
                var expected = mac.ComputeHash(header.Concat(data).ToArray());
                if (!SameBytes(expected, tag))
                {
                    return null;
                }
            }
            using var aes = Aes.Create();
            aes.Key = key.Take(32).ToArray();
            aes.IV = data.Take(16).ToArray();
            aes.Mode = CipherMode.CBC;
            aes.Padding = PaddingMode.PKCS7;
            using var dec = aes.CreateDecryptor();
            try
            {
                return dec.TransformFinalBlock(data, 16, data.Length - 16);
            }
            catch (CryptographicException)
            {
                return null;
            }
        }

        private static byte[] Derive(string master, byte[] salt, int iterations)
        {
            using var kdf = new Rfc2898DeriveBytes(Encoding.UTF8.GetBytes(master.Normalize(NormalizationForm.FormC)), salt, iterations, HashAlgorithmName.SHA256);
            return kdf.GetBytes(64);
        }

        private static byte[] WrapMaster(string master, byte[] salt, int iterations, byte[] key)
        {
            var kek = Derive(master, salt, iterations);
            try
            {
                return Encrypt(kek, salt, key);
            }
            finally
            {
                Array.Clear(kek, 0, kek.Length);
            }
        }

        private static byte[] UnwrapMaster(string master, byte[] salt, int iterations, byte[] wrap)
        {
            var kek = Derive(master, salt, iterations);
            try
            {
                var key = Decrypt(kek, salt, wrap);
                return key != null && key.Length == 64 ? key : null;
            }
            finally
            {
                Array.Clear(kek, 0, kek.Length);
            }
        }

        /// <summary>Comparaison en temps constant : la durée ne doit rien révéler de l'étiquette attendue.</summary>
        private static bool SameBytes(byte[] a, byte[] b)
        {
            if (a.Length != b.Length)
            {
                return false;
            }
            var diff = 0;
            for (var i = 0; i < a.Length; i++)
            {
                diff |= a[i] ^ b[i];
            }
            return diff == 0;
        }
    }
}

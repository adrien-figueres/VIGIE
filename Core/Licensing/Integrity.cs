using System;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Vigie.Core.Licensing
{
    /// <summary>
    /// Garde-fous locaux autour de la licence. Ils ne rendent pas Vigie incrackable : un .exe .NET reste lisible et
    /// modifiable par son détenteur. Ils obligent à défaire plusieurs contrôles au lieu d'un seul, et ne retirent
    /// jamais que les fonctions Pro : l'offre Gratuite reste entière.
    /// </summary>
    internal static class Integrity
    {
        /// <summary>
        /// Empreinte SHA-1 du certificat qui signe Vigie.exe (Authenticode). Vide tant que l'exécutable n'est pas signé :
        /// le contrôle de signature est alors ignoré. Une fois renseignée, un exe modifié ou re-signé perd Pro.
        /// </summary>
        private const string SignerThumbprint = "";

        private static volatile bool _flagged;
        private static readonly Lazy<bool> Signed = new Lazy<bool>(CheckSignature);

        /// <summary>Faux dès qu'une incohérence a été vue dans ce processus, ou tant qu'un débogueur est attaché.</summary>
        public static bool Clean => !_flagged && !Observed() && Signed.Value;

        /// <summary>Définitif pour la durée du processus.</summary>
        public static void Flag() => _flagged = true;

        private static bool Observed()
        {
            if (Debugger.IsAttached || IsDebuggerPresent()) return true;
            if (CheckRemoteDebuggerPresent(Process.GetCurrentProcess().Handle, out var remote) && remote) return true;
            // Un profileur CLR peut réécrire le code des méthodes au chargement.
            return Environment.GetEnvironmentVariable("COR_ENABLE_PROFILING") == "1";
        }

        private static bool CheckSignature()
        {
            if (SignerThumbprint.Length == 0) return true;
            var path = Assembly.GetExecutingAssembly().Location;
            if (!VerifyTrust(path)) return false;
            try
            {
                using var cert = new X509Certificate2(X509Certificate.CreateFromSignedFile(path));
                return string.Equals(cert.Thumbprint, SignerThumbprint, StringComparison.OrdinalIgnoreCase);
            }
            catch (CryptographicException) { return false; }
        }

        private static bool VerifyTrust(string path)
        {
            var file = new WinTrustFileInfo { cbStruct = (uint)Marshal.SizeOf(typeof(WinTrustFileInfo)), pcwszFilePath = path };
            var filePtr = Marshal.AllocHGlobal(Marshal.SizeOf(typeof(WinTrustFileInfo)));
            try
            {
                Marshal.StructureToPtr(file, filePtr, false);
                var data = new WinTrustData
                {
                    cbStruct = (uint)Marshal.SizeOf(typeof(WinTrustData)),
                    dwUIChoice = 2,          // WTD_UI_NONE
                    dwUnionChoice = 1,       // WTD_CHOICE_FILE
                    pFile = filePtr,
                    dwProvFlags = 0x1000     // WTD_CACHE_ONLY_URL_RETRIEVAL : aucun accès réseau au démarrage
                };
                var action = new Guid("00AAC56B-CD44-11d0-8CC2-00C04FC295EE"); // WINTRUST_ACTION_GENERIC_VERIFY_V2
                return WinVerifyTrust(new IntPtr(-1), ref action, ref data) == 0;
            }
            finally
            {
                Marshal.DestroyStructure(filePtr, typeof(WinTrustFileInfo));
                Marshal.FreeHGlobal(filePtr);
            }
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct WinTrustFileInfo
        {
            public uint cbStruct;
            [MarshalAs(UnmanagedType.LPWStr)] public string pcwszFilePath;
            public IntPtr hFile, pgKnownSubject;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct WinTrustData
        {
            public uint cbStruct;
            public IntPtr pPolicyCallbackData, pSIPClientData;
            public uint dwUIChoice, fdwRevocationChecks, dwUnionChoice;
            public IntPtr pFile;
            public uint dwStateAction;
            public IntPtr hWVTStateData, pwszURLReference;
            public uint dwProvFlags, dwUIContext;
            public IntPtr pSignatureSettings;
        }

        [DllImport("wintrust.dll", CharSet = CharSet.Unicode)]
        private static extern int WinVerifyTrust(IntPtr hwnd, ref Guid action, ref WinTrustData data);

        [DllImport("kernel32.dll")]
        private static extern bool IsDebuggerPresent();

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CheckRemoteDebuggerPresent(IntPtr process, out bool present);
    }

    /// <summary>
    /// Offre en cours, masquée en mémoire par une clé tirée au lancement et accompagnée d'un contrôle.
    /// Une valeur retouchée en mémoire ne se lit plus comme une offre payée : elle fait retomber en Gratuite pour la session.
    /// </summary>
    internal static class Seal
    {
        private sealed class Box
        {
            public readonly long Plan, Until, Check;
            public Box(long plan, long until, long check) { Plan = plan; Until = until; Check = check; }
        }

        private static readonly long Mask = Random64(), Key = Random64();
        // Un seul objet remplacé d'un bloc : un lecteur sur un autre fil ne voit jamais un état à moitié écrit.
        private static volatile Box _box = Make(PlanTier.Free, 0);

        public static void Set(LicenseToken t) => _box = t == null ? Make(PlanTier.Free, 0) : Make(t.Plan, t.ExpiresUtc.Ticks);

        public static PlanTier Plan
        {
            get
            {
                var b = _box;
                long plan = b.Plan ^ Mask, until = b.Until ^ Mask;
                if (Sum(plan, until) != b.Check) { Integrity.Flag(); return PlanTier.Free; }
                if (DateTime.UtcNow.Ticks >= until) return PlanTier.Free;
                return plan == (long)PlanTier.Ad ? PlanTier.Ad : plan == (long)PlanTier.Pro ? PlanTier.Pro : PlanTier.Free;
            }
        }

        private static Box Make(PlanTier plan, long until) => new Box((long)plan ^ Mask, until ^ Mask, Sum((long)plan, until));

        private static long Sum(long plan, long until)
        {
            unchecked
            {
                var h = Key;
                h = (h ^ plan) * 0x100000001B3L;
                h = (h ^ until) * 0x100000001B3L;
                return h ^ (h >> 29);
            }
        }

        private static long Random64()
        {
            var b = new byte[8];
            using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(b);
            return BitConverter.ToInt64(b, 0);
        }
    }
}

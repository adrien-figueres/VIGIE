using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Principal;

namespace Vigie.Core.Ad
{
    /// <summary>
    /// Le mode AD Windows Hosting a-t-il un sens sur ce poste ? Il faut un domaine, une session ouverte avec un compte
    /// de ce domaine et des droits d'administrateur. Lu une fois : rien de tout cela ne change sans fermer la session.
    /// </summary>
    public static class AdCompat
    {
        public const string Label = "Incompatible avec le poste actuel";

        private static readonly Lazy<string> _why = new Lazy<string>(Check);

        /// <summary>Null si le mode AD convient, sinon la raison, en une phrase.</summary>
        public static string Why => _why.Value;

        public static bool Ok => Why == null;

        private static string Check()
        {
            try
            {
                var domain = JoinedDomain();
                if (domain == null)
                {
                    return "Aucun domaine Active Directory : ce poste est en groupe de travail.";
                }
                using (var id = WindowsIdentity.GetCurrent())
                {
                    // Un compte local (PC\compte) n'est présent dans aucun domaine, même sur un poste joint.
                    var userDomain = Environment.UserDomainName;
                    if (string.IsNullOrEmpty(userDomain) || userDomain.Equals(Environment.MachineName, StringComparison.OrdinalIgnoreCase))
                    {
                        return "La session ouverte (" + userDomain + "\\" + Environment.UserName + ") est un compte local, absent du domaine " + domain + ".";
                    }
                    if (!CanAdmin(id))
                    {
                        return "Le compte " + userDomain + "\\" + Environment.UserName + " n'a pas les droits d'administrateur sur ce poste.";
                    }
                }
                return null;
            }
            catch (Exception ex) when (ex is Win32Exception || ex is UnauthorizedAccessException || ex is System.Security.SecurityException)
            {
                return "Impossible de vérifier l'appartenance au domaine.";
            }
        }

        /// <summary>Administrateur élevé, ou administrateur dont le jeton est filtré par l'UAC (élévation possible).</summary>
        private static bool CanAdmin(WindowsIdentity id)
        {
            if (new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator))
            {
                return true;
            }
            if (!GetTokenInformation(id.Token, 18 /* TokenElevationType */, out var type, sizeof(int), out _))
            {
                return false;
            }
            return type == 3; // TokenElevationTypeLimited : membre des administrateurs, jeton filtré
        }

        /// <summary>Nom NetBIOS du domaine joint, ou null pour un groupe de travail.</summary>
        private static string JoinedDomain()
        {
            if (NetGetJoinInformation(null, out var buf, out var status) != 0)
            {
                return null;
            }
            try
            {
                return status == 3 /* NetSetupDomainName */ ? Marshal.PtrToStringUni(buf) : null;
            }
            finally
            {
                NetApiBufferFree(buf);
            }
        }

        [DllImport("netapi32.dll", CharSet = CharSet.Unicode)]
        private static extern int NetGetJoinInformation(string server, out IntPtr name, out int status);

        [DllImport("netapi32.dll")]
        private static extern int NetApiBufferFree(IntPtr buffer);

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool GetTokenInformation(IntPtr token, int cls, out int info, int len, out int returned);
    }
}

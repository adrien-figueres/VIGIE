using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Security.Principal;
using System.Text;
using System.Threading.Tasks;

namespace Vigie.Core.Virt
{
    public enum ElevatedResult { Done, RebootRequired, Refused, Failed }

    /// <summary>
    /// Scripts élevés sans relancer Vigie, pour ne pas tuer les terminaux ouverts. Le texte est fixe : seul le SID du compte
    /// courant y entre, et il vient de Windows. Il est montré tel quel avant l'UAC.
    /// </summary>
    public static class VirtElevation
    {
        private const string AddMember = "Add-LocalGroupMember -SID 'S-1-5-32-578' -Member '{0}' -ErrorAction SilentlyContinue\n";
        private const string CheckMember = "if ((Get-LocalGroupMember -SID 'S-1-5-32-578' -ErrorAction SilentlyContinue).SID.Value -notcontains '{0}') {{ exit 1 }}\n";

        /// <summary>Le compte qui clique, pas forcément celui qui valide l'UAC : sur un compte standard, un administrateur tiers élève le script.</summary>
        private static string UserSid()
        {
            using var id = WindowsIdentity.GetCurrent();
            return id.User.Value;
        }

        public static string EnableScript =>
            "$ErrorActionPreference = 'Stop'\n" +
            "$r = Enable-WindowsOptionalFeature -Online -FeatureName Microsoft-Hyper-V-All -All -NoRestart\n" +
            "$ErrorActionPreference = 'Continue'\n" +
            string.Format(AddMember, UserSid()) + // un échec ici n'annule pas l'activation : l'état AccessDenied le rattrape
            "if ($r.RestartNeeded) { exit 3010 }\n";

        /// <summary>Le sous-système et la plateforme de machine virtuelle qu'exige WSL 2. Ce qui manque encore, Windows le télécharge à la première installation.</summary>
        public const string WslScript =
            "$ErrorActionPreference = 'Stop'\n" +
            "$a = Enable-WindowsOptionalFeature -Online -FeatureName Microsoft-Windows-Subsystem-Linux -All -NoRestart\n" +
            "$b = Enable-WindowsOptionalFeature -Online -FeatureName VirtualMachinePlatform -All -NoRestart\n" +
            "if ($a.RestartNeeded -or $b.RestartNeeded) { exit 3010 }\n";

        public static string GrantScript => string.Format(AddMember + CheckMember, UserSid());

        /// <summary>Sortie masquée et non capturable (limite de runas) : seul le code de retour renseigne, le détail reste dans DISM.</summary>
        public static Task<ElevatedResult> Run(string script) => Task.Run(() =>
        {
            var b64 = Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
            var psi = new ProcessStartInfo(
                Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"),
                "-NoLogo -NoProfile -NonInteractive -ExecutionPolicy Bypass -EncodedCommand " + b64)
            {
                UseShellExecute = true,
                Verb = "runas",
                WindowStyle = ProcessWindowStyle.Hidden
            };
            try
            {
                using var p = Process.Start(psi);
                p.WaitForExit();
                return p.ExitCode == 0 ? ElevatedResult.Done : p.ExitCode == 3010 ? ElevatedResult.RebootRequired : ElevatedResult.Failed;
            }
            catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
            {
                return ElevatedResult.Refused;
            }
            catch (Win32Exception)
            {
                return ElevatedResult.Failed;
            }
        });
    }
}

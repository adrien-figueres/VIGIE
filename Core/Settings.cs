using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Windows;

namespace Vigie.Core
{
    public sealed class SettingsData
    {
        public string Theme { get; set; } = "aurore";
        public int Motion { get; set; } = 2;      // 0 figé, 1 éco (15 i/s), 2 fluide (30 i/s)
        public bool Ghost { get; set; }           // aucune écriture sur disque
        public bool Reactive { get; set; } = true; // le fond réagit à la charge CPU et au réseau
        public string HangarFolder { get; set; }  // vide : dossier Hangar à côté de Vigie, sinon sur le disque de données
        public string Mode { get; set; }          // "poste" ou "domaine" (Serveur AD) ; vide tant que l'utilisateur n'a pas choisi
    }

    /// <summary>
    /// Réglages portables : uniquement à côté de l'exécutable, jamais dans le profil ni le registre.
    /// Si l'emplacement n'est pas accessible (clé en lecture seule, Program Files...), tout reste en mémoire.
    /// </summary>
    public static class Settings
    {
        public static SettingsData Current { get; private set; } = new SettingsData();
        public static string ExeDir { get; } = Path.GetDirectoryName(Assembly.GetEntryAssembly().Location);
        public static string DataDir => Path.Combine(ExeDir, "Vigie.data");
        private static string FilePath => Path.Combine(DataDir, "settings.json");
        public static bool Writable { get; private set; }

        /// <summary>
        /// Niveau d'animation réellement appliqué : en bureau à distance ou sans accélération graphique,
        /// animer coûterait cher à la machine et saccaderait pour rien.
        /// </summary>
        public static int Motion
        {
            get
            {
                if (SystemParameters.IsRemoteSession) return 0;
                var tier = System.Windows.Media.RenderCapability.Tier >> 16;
                return tier < 2 ? Math.Min(Current.Motion, 1) : Current.Motion;
            }
        }

        public static void Load(string[] args)
        {
            try
            {
                if (File.Exists(FilePath))
                    Current = Json.Read<SettingsData>(File.ReadAllText(FilePath)) ?? new SettingsData();
            }
            catch { Current = new SettingsData(); }

            if (args.Any(a => a.Equals("--ghost", StringComparison.OrdinalIgnoreCase)))
                Current.Ghost = true;

            Writable = !Current.Ghost && CanWrite();
        }

        public static void Save()
        {
            Writable = !Current.Ghost && CanWrite();
            if (!Writable) return;
            try
            {
                Directory.CreateDirectory(DataDir);
                File.WriteAllText(FilePath, Json.Write(Current));
            }
            catch { }
        }

        /// <summary>Le passage en Fantôme efface aussi ce qui avait déjà été écrit par Vigie.</summary>
        public static void SetGhost(bool on)
        {
            Current.Ghost = on;
            if (on)
            {
                try { if (Directory.Exists(DataDir)) Directory.Delete(DataDir, true); } catch { }
                Virt.LogonRestore.Disable();
                Licensing.LicenseStore.ClearSeen();
                Writable = false;
            }
            else Save();
        }

        private static bool CanWrite()
        {
            try
            {
                var probe = Path.Combine(ExeDir, ".vigie-" + Guid.NewGuid().ToString("N"));
                File.WriteAllText(probe, "");
                File.Delete(probe);
                return true;
            }
            catch { return false; }
        }
    }

    public static class Elevation
    {
        public static bool IsAdmin { get; } = Check();

        private static bool Check()
        {
            using var id = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
        }

        private static readonly SecurityIdentifier TrustedInstaller = new SecurityIdentifier("S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464");

        /// <summary>
        /// Qui, hors SYSTEM, administrateurs et TrustedInstaller, peut remplacer Vigie.exe ou ce qui l'entoure. L'utilisateur
        /// lui-même compte : un programme lancé avec son compte, sans élévation, pourrait échanger l'exe avant une relance élevée.
        /// Vide : dossier sûr, comme Program Files.
        /// </summary>
        public static List<string> ExeWriters() => WritersOf(Assembly.GetEntryAssembly().Location);

        public static List<string> WritersOf(string exe)
        {
            var found = new List<string>();
            try
            {
                var format = new DriveInfo(Path.GetPathRoot(exe)).DriveFormat;
                if (format != "NTFS" && format != "ReFS") return new List<string> { "tout le monde (support " + format + " sans droits d'accès)" };
                const AccessControlSections parts = AccessControlSections.Access | AccessControlSections.Owner;
                Collect(new FileSecurity(exe, parts), found);
                Collect(new DirectorySecurity(Path.GetDirectoryName(exe), parts), found);
            }
            catch (ArgumentException) { found.Add("inconnu (partage réseau)"); }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is InvalidOperationException || ex is PrivilegeNotHeldException)
            {
                found.Add("inconnu (droits illisibles)");
            }
            return found.Distinct().ToList();
        }

        private static void Collect(FileSystemSecurity s, List<string> found)
        {
            const FileSystemRights write = FileSystemRights.WriteData | FileSystemRights.AppendData | FileSystemRights.Delete
                | FileSystemRights.DeleteSubdirectoriesAndFiles | FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership;
            const int genericWriteOrAll = 0x40000000 | 0x10000000;
            // Le propriétaire peut toujours se redonner l'écriture.
            if (s.GetOwner(typeof(SecurityIdentifier)) is SecurityIdentifier owner && !Trusted(owner)) found.Add(Name(owner) + " (propriétaire)");
            foreach (FileSystemAccessRule r in s.GetAccessRules(true, true, typeof(SecurityIdentifier)))
            {
                if (r.AccessControlType != AccessControlType.Allow || (r.PropagationFlags & PropagationFlags.InheritOnly) != 0) continue;
                if ((r.FileSystemRights & write) == 0 && ((int)r.FileSystemRights & genericWriteOrAll) == 0) continue;
                if (r.IdentityReference is SecurityIdentifier sid && !Trusted(sid)) found.Add(Name(sid));
            }
        }

        private static bool Trusted(SecurityIdentifier sid) =>
            sid.IsWellKnown(WellKnownSidType.LocalSystemSid) || sid.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid) || sid == TrustedInstaller;

        private static string Name(SecurityIdentifier sid)
        {
            try { return sid.Translate(typeof(NTAccount)).Value; }
            catch (IdentityNotMappedException) { return sid.Value; }
            catch (SystemException) { return sid.Value; }
        }

        /// <summary>Relance Vigie élevé en conservant la page courante. False si l'utilisateur refuse l'UAC.</summary>
        public static bool Relaunch(string page)
        {
            // La relance ferme Vigie : les shells ouverts mourraient avec lui, travail en cours compris.
            if (Term.ConPty.Active > 0)
            {
                Toast.Show("Fermez d'abord les terminaux ouverts : relancer Vigie les interromprait.", ToastKind.Warn);
                return false;
            }
            try
            {
                var args = "--page=" + page + (Settings.Current.Ghost ? " --ghost" : "");
                Process.Start(new ProcessStartInfo(Assembly.GetEntryAssembly().Location, args)
                {
                    UseShellExecute = true,
                    Verb = "runas"
                });
                Application.Current.Shutdown();
                return true;
            }
            catch { return false; }
        }
    }
}

using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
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

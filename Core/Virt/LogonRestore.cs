using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Security;
using System.Threading.Tasks;
using Microsoft.Win32;

namespace Vigie.Core.Virt
{
    /// <summary>
    /// Option : recréer les réseaux NAT à l'ouverture de session, sans fenêtre. C'est la seule écriture de Vigie pour lui-même dans le registre :
    /// une entrée de démarrage du compte, posée à la demande, retirée en décochant ou par le mode Fantôme. Portable déplacé : l'entrée pointe dans le vide, sans effet.
    /// </summary>
    public static class LogonRestore
    {
        public const string Argument = "--restore-vmnet";

        private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        private const string ApprovedKey = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";
        private const string ValueName = "VigieReseauxVM";

        // Le service réseau de Hyper-V peut ne pas répondre encore à l'ouverture de session : deux minutes de marge.
        private const int Attempts = 12;
        private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);

        private static string LastRunPath => Path.Combine(Settings.DataDir, "reseaux-vm-ouverture.txt");

        private static string Command => "\"" + Assembly.GetEntryAssembly().Location + "\" " + Argument;

        public static string Registered
        {
            get
            {
                using var k = Registry.CurrentUser.OpenSubKey(RunKey);
                return k?.GetValue(ValueName) as string;
            }
        }

        public static bool IsOn => Registered == Command;

        /// <summary>Entrée coupée depuis les applications de démarrage de Windows : elle existe mais ne se lance plus. Le choix reste à l'utilisateur.</summary>
        public static bool MutedByWindows
        {
            get
            {
                using var k = Registry.CurrentUser.OpenSubKey(ApprovedKey);
                return k?.GetValue(ValueName) is byte[] b && b.Length > 0 && (b[0] & 1) != 0;
            }
        }

        /// <summary>
        /// Raison d'un refus d'activer. Élevé, HKCU peut être celui d'un autre compte administrateur, qui lancerait alors à sa session un exécutable d'un dossier quelconque.
        /// </summary>
        public static string Blocked => Settings.Current.Ghost ? "Indisponible en mode Fantôme : Vigie n'écrit rien sur ce poste."
            : !Settings.Writable ? "Indisponible : le dossier de Vigie est en lecture seule, les réseaux n'y sont pas enregistrés."
            : Elevation.IsAdmin ? "Relancez Vigie sans élévation pour régler cette option : elle s'attache au compte qui ouvre la session."
            : null;

        /// <summary>Null si tout s'est bien passé, le motif sinon.</summary>
        public static string Enable()
        {
            if (Blocked is string reason)
            {
                return reason;
            }
            return Guarded(() =>
            {
                using var k = Registry.CurrentUser.CreateSubKey(RunKey);
                k.SetValue(ValueName, Command, RegistryValueKind.String);
            });
        }

        public static string Disable() => Guarded(() =>
        {
            using var k = Registry.CurrentUser.OpenSubKey(RunKey, true);
            k?.DeleteValue(ValueName, false);
        });

        private static string Guarded(Action write)
        {
            try
            {
                write();
                return null;
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException || ex is SecurityException || ex is IOException)
            {
                return ex.Message;
            }
        }

        /// <summary>Trace du dernier passage : à l'ouverture de session, le Journal disparaît avec le processus.</summary>
        public static string LastRun
        {
            get
            {
                try
                {
                    return File.Exists(LastRunPath) ? File.ReadAllText(LastRunPath) : null;
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                {
                    return null;
                }
            }
        }

        private static void Record(string text)
        {
            if (!Settings.Writable)
            {
                return;
            }
            try
            {
                Directory.CreateDirectory(Settings.DataDir);
                File.WriteAllText(LastRunPath, DateTime.Now.ToString("dd/MM/yyyy HH:mm") + " : " + text);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { }
        }

        /// <summary>Passage sans fenêtre : uniquement des réseaux déjà appliqués par l'utilisateur, sans aucun accès à Internet.</summary>
        public static async Task Run()
        {
            try
            {
                var done = 0;
                var errors = new List<string>();
                for (var i = 1; ; i++)
                {
                    var r = await VmNet.Restore();
                    done += r.Done;
                    errors = r.Errors;
                    if (errors.Count == 0 || i == Attempts)
                    {
                        break;
                    }
                    await Task.Delay(Wait);
                }
                Record(errors.Count > 0 ? errors.Count + " réseau(x) non recréé(s), " + done + " recréé(s) : " + errors[0]
                    : done > 0 ? done + " réseau(x) recréé(s)"
                    : "rien à recréer");
            }
            // Sans fenêtre, personne ne verrait l'erreur : elle reste lisible depuis l'onglet.
            catch (Exception ex)
            {
                Record("échec : " + ex.Message);
            }
        }
    }
}

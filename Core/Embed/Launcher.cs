using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Vigie.Core.Embed
{
    /// <summary>
    /// Lance une application puis retrouve sa fenêtre principale. Le PID ne suffit pas : beaucoup d'applications passent la main
    /// à un autre processus (navigateurs déjà ouverts, Bloc-notes de Windows 11), d'où la reconnaissance par chemin d'exécutable
    /// parmi les fenêtres apparues après le lancement.
    /// </summary>
    public static class Launcher
    {
        public static async Task<TopWindow> Start(AppEntry app, CancellationToken ct)
        {
            var before = new HashSet<IntPtr>(WinApi.AppWindows().Select(w => w.Handle));
            var pid = Run(app);
            var exe = Norm(app.Path);
            var started = DateTime.UtcNow;
            var deadline = started.AddSeconds(25);
            while (DateTime.UtcNow < deadline)
            {
                await Task.Delay(250, ct);
                var fresh = WinApi.AppWindows().Where(w => !before.Contains(w.Handle)).ToList();
                var hit = fresh.FirstOrDefault(w => w.Pid == pid || Norm(w.ExePath) == exe)
                    // Lanceur qui passe la main à une autre copie (Bloc-notes de Windows 11, relancé depuis WindowsApps) : même nom de fichier.
                    ?? ((DateTime.UtcNow - started).TotalSeconds > 2 && (pid == 0 || Exited(pid)) ? fresh.FirstOrDefault(w => Name(w.ExePath) == Name(app.Path)) : null);
                if (hit != null)
                {
                    // Laisser l'application finir sa fenêtre : un écran de démarrage précède parfois la vraie.
                    await Task.Delay(400, ct);
                    var again = WinApi.AppWindows().Where(w => !before.Contains(w.Handle) && (w.Pid == pid || Norm(w.ExePath) == exe || Name(w.ExePath) == Name(app.Path))).ToList();
                    return again.FirstOrDefault(w => w.Handle == hit.Handle) ?? again.FirstOrDefault() ?? hit;
                }
                // Application à instance unique déjà ouverte : elle a seulement ramené sa fenêtre existante.
                if ((DateTime.UtcNow - started).TotalSeconds > (pid == 0 ? 8 : 4) && (pid == 0 || Exited(pid)))
                {
                    var existing = WinApi.AppWindows().FirstOrDefault(w => Norm(w.ExePath) == exe);
                    if (existing != null)
                    {
                        return existing;
                    }
                }
            }
            return null;
        }

        /// <summary>
        /// Démarre l'application et rend son PID (0 si inconnu). Vigie élevé ne lance jamais directement : l'application
        /// passerait administrateur avec lui. L'Explorateur ouvre alors le raccourci (ou l'exécutable) avec les droits de la session.
        /// </summary>
        private static int Run(AppEntry app)
        {
            if (Elevation.IsAdmin)
            {
                var what = app.Lnk != null && File.Exists(app.Lnk) ? app.Lnk : app.Path;
                Process.Start(new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"), "\"" + what + "\"") { UseShellExecute = false });
                return 0;
            }
            var psi = new ProcessStartInfo(app.Path, app.Args ?? "")
            {
                UseShellExecute = true,
                WorkingDirectory = !string.IsNullOrEmpty(app.WorkDir) && Directory.Exists(app.WorkDir) ? app.WorkDir : Path.GetDirectoryName(app.Path)
            };
            using (var p = Process.Start(psi))
            {
                return p?.Id ?? 0;
            }
        }

        /// <summary>Lancement simple, hors de Vigie, avec les mêmes précautions de droits.</summary>
        public static void Detached(AppEntry app) => Run(app);

        private static bool Exited(int pid)
        {
            try
            {
                using (var p = Process.GetProcessById(pid))
                {
                    return p.HasExited;
                }
            }
            catch
            {
                return true;
            }
        }

        private static string Name(string path) => string.IsNullOrEmpty(path) ? "" : Path.GetFileName(path).ToLowerInvariant();

        private static string Norm(string path) => string.IsNullOrEmpty(path) ? "" : path.Trim().ToLowerInvariant();
    }
}

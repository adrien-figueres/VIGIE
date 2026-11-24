using System;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using Vigie.Core;
using Vigie.Core.Licensing;
using Vigie.Views;

// Les DLL appelées par leur seul nom ne se cherchent que dans System32 : Windows regarderait sinon d'abord à côté de
// Vigie.exe, et une DLL déposée là (Téléchargements, clé USB) tournerait dans Vigie, avec ses droits s'il est élevé.
[assembly: DefaultDllImportSearchPaths(DllImportSearchPath.System32)]

namespace Vigie
{
    public partial class App : Application
    {
        protected override void OnStartup(StartupEventArgs e)
        {
            base.OnStartup(e);
            // Lancé par ssh.exe comme SSH_ASKPASS : relayer la question au Vigie principal, sans rien initialiser d'autre.
            if (Core.Connect.AskPass.IsClientCall)
            {
                Shutdown(Core.Connect.AskPass.RunClient(e.Args));
                return;
            }
            DispatcherUnhandledException += OnUiCrash;
            // Une application incrustée partirait avec Vigie : on la rend au bureau quoi qu'il arrive.
            AppDomain.CurrentDomain.UnhandledException += (s, a) => Vigie.Visual.AppHost.ReleaseAll();
            Exit += (s, a) => Vigie.Visual.AppHost.ReleaseAll();
            TaskScheduler.UnobservedTaskException += (s, a) => a.SetObserved();

            Settings.Load(e.Args);
            // Les animations WPF suivent sinon la fréquence de l'écran : 144 ou 165 i/s pour un anneau qui tourne ou un fondu,
            // chaque image recomposant la fenêtre entière au-dessus du fond animé.
            System.Windows.Media.Animation.Timeline.DesiredFrameRateProperty.OverrideMetadata(
                typeof(System.Windows.Media.Animation.Timeline), new FrameworkPropertyMetadata { DefaultValue = Settings.Motion == 1 ? 30 : 60 });
            LicenseManager.LoadCached(e.Args);
            if (Array.IndexOf(e.Args, Core.Virt.LogonRestore.Argument) >= 0)
            {
                RestoreAndExit();
                return;
            }
            // Lancé par une tâche planifiée : un travail sans fenêtre, puis on quitte.
            if (Core.Sched.VigieJobs.Requested(e.Args) is string job)
            {
                JobAndExit(job, Array.IndexOf(e.Args, Core.Sched.VigieJobs.NotifyArg) >= 0);
                return;
            }
            if (Elevation.ElevateAtStartup(e.Args))
            {
                Shutdown();
                return;
            }
            ThemeManager.Apply(Settings.Current.Theme);
            Telemetry.Start();

            var win = new MainWindow();
            MainWindow = win;
            win.Show();
            LicenseManager.Start();
            _ = Core.Virt.VmNet.Restore(); // Windows efface les réseaux NAT au redémarrage, les VM doivent les retrouver
            ShotMode.RunIfAsked(e.Args, win);
        }

        private async void RestoreAndExit()
        {
            await Core.Virt.LogonRestore.Run();
            Shutdown();
        }

        private async void JobAndExit(string job, bool notify)
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            await Core.Sched.VigieJobs.RunHeadless(job, notify);
            Shutdown();
        }

        // Un outil de dépannage ne doit jamais tomber pour une exception d'un module : on la trace et on continue.
        private void OnUiCrash(object sender, DispatcherUnhandledExceptionEventArgs e)
        {
            e.Handled = true;
            Journal.Note("Erreur interne", e.Exception.ToString(), JournalLevel.Error);
            Toast.Show("Erreur interne : " + e.Exception.Message, ToastKind.Error);
        }
    }
}

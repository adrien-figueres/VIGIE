using System;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using Vigie.Core;
using Vigie.Core.Licensing;
using Vigie.Views;

namespace Vigie
{
    public partial class App : Application
    {
        protected override void OnStartup(StartupEventArgs e)
        {
            base.OnStartup(e);
            DispatcherUnhandledException += OnUiCrash;
            TaskScheduler.UnobservedTaskException += (s, a) => a.SetObserved();

            Settings.Load(e.Args);
            LicenseManager.LoadCached(e.Args);
            ThemeManager.Apply(Settings.Current.Theme);
            Telemetry.Start();

            var win = new MainWindow();
            MainWindow = win;
            win.Show();
            LicenseManager.Start();
            ShotMode.RunIfAsked(e.Args, win);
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

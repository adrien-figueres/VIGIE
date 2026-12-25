using System;
using System.IO;
using System.Net;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;

namespace Vigie.Core.Updates
{
    /// <summary>
    /// Cherche une nouvelle version au démarrage, puis toutes les quatre heures tant que Vigie reste ouvert.
    /// La recherche lit la dernière release publique de GitHub, sans identifiant ni information sur le poste.
    /// Toutes les méthodes s'appellent depuis le fil de l'interface.
    /// </summary>
    public static class UpdateService
    {
        private const string LatestReleaseUrl = "https://api.github.com/repos/" + UpdateRelease.Repository + "/releases/latest";
        private static readonly TimeSpan CheckInterval = TimeSpan.FromHours(4);
        private static readonly TimeSpan CheckTimeout = TimeSpan.FromSeconds(20);

        private static DispatcherTimer _timer;
        private static bool _checking;

        /// <summary>La version à installer, ou null si Vigie est à jour ou n'a pas pu vérifier.</summary>
        public static UpdateRelease Available { get; private set; }

        /// <summary>Résultat de la dernière recherche, affiché dans les Réglages.</summary>
        public static string Status { get; private set; } = "Pas encore vérifié depuis l'ouverture de Vigie.";

        public static bool Installing { get; private set; }

        public static event Action Changed;

        private static Version CurrentVersion => Assembly.GetExecutingAssembly().GetName().Version;

        public static void Start()
        {
            _ = UpdateInstaller.DeletePreviousVersion();
            _timer = new DispatcherTimer { Interval = CheckInterval };
            _timer.Tick += OnTimerTick;
            _timer.Start();
            _ = CheckIfEnabled();
        }

        private static void OnTimerTick(object sender, EventArgs arguments)
        {
            _ = CheckIfEnabled();
        }

        private static async Task CheckIfEnabled()
        {
            if (Settings.Current.CheckUpdates)
            {
                await Check();
            }
        }

        /// <summary>Un échec ne dérange pas l'utilisateur : un poste hors ligne est un cas normal. Il se lit dans les Réglages.</summary>
        public static async Task Check()
        {
            if (_checking || Installing)
            {
                return;
            }
            _checking = true;
            try
            {
                UpdateRelease release = await Task.Run(ReadLatestRelease);

                if (UpdateRelease.IsNewer(release.Version, CurrentVersion))
                {
                    Available = release;
                    Status = "Vigie " + release.DisplayVersion + " est disponible.";
                }
                else
                {
                    Available = null;
                    Status = "Vigie est à jour, vérifié à " + DateTime.Now.ToString("HH:mm") + ".";
                }
            }
            catch (Exception exception)
            {
                Status = "Vérification impossible : " + exception.Message;
            }
            finally
            {
                _checking = false;
            }
            Changed?.Invoke();
        }

        /// <summary>Installe la version disponible. Lève UpdateException en cas d'échec ; l'exécutable en place reste alors intact.</summary>
        public static async Task Install(Action<int> reportPercent)
        {
            Installing = true;
            try
            {
                await UpdateInstaller.Install(Available, reportPercent);
            }
            finally
            {
                Installing = false;
            }
        }

        private static async Task<UpdateRelease> ReadLatestRelease()
        {
            using (CancellationTokenSource timeout = new CancellationTokenSource(CheckTimeout))
            {
                try
                {
                    using (HttpWebResponse response = await ToolFetcher.Follow(LatestReleaseUrl, "GET", null, timeout.Token).ConfigureAwait(false))
                    using (timeout.Token.Register(response.Close))
                    using (StreamReader reader = new StreamReader(response.GetResponseStream(), Encoding.UTF8))
                    {
                        return UpdateRelease.Parse(await reader.ReadToEndAsync().ConfigureAwait(false));
                    }
                }
                catch (WebException exception) when (IsNotFound(exception))
                {
                    throw new UpdateException("aucune version publique sur GitHub.", exception);
                }
                catch (OperationCanceledException exception)
                {
                    throw new UpdateException("GitHub ne répond pas.", exception);
                }
            }
        }

        private static bool IsNotFound(WebException exception)
        {
            HttpWebResponse response = exception.Response as HttpWebResponse;

            return response != null && response.StatusCode == HttpStatusCode.NotFound;
        }

#if VIGIE_TEST
        /// <summary>Banc d'essai : affiche la notification sans interroger GitHub.</summary>
        internal static void ShowForBench(UpdateRelease release)
        {
            Available = release;
            Status = "Vigie " + release.DisplayVersion + " est disponible.";
            Changed?.Invoke();
        }
#endif
    }
}

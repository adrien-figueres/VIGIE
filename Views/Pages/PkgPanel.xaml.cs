using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Vigie.Core;
using Vigie.Core.Term;
using Vigie.Core.Virt;
using Vigie.Visual;

namespace Vigie.Views.Pages
{
    /// <summary>Ligne de liste. Sépare l'affichage de <see cref="PkgItem"/>, qui reste une donnée brute.</summary>
    public sealed class PkgRow
    {
        public PkgItem Item;
        public string Name => Item.Name;
        public string Line { get; set; }
    }

    /// <summary>Packs, recherche, paquets installés et mises à jour d'une distribution WSL ou d'une VM Linux.</summary>
    public partial class PkgPanel : UserControl
    {
        private const int LogCap = 200_000;

        private PkgTarget _target;
        private HashSet<string> _present = new HashSet<string>();
        private List<PkgItem> _installed = new List<PkgItem>();
        private CancellationTokenSource _stop;
        private TermSession _session;
        private TerminalView _view;
        private Action _finish;
        private bool _busy;

        public event Action Closed;

        /// <summary>Le compte SSH de la VM est refusé : le parent en demande un autre.</summary>
        public event Action AccountWanted;

        /// <summary>Appelé avant toute modification si l'option d'instantané est cochée. Faux annule l'opération.</summary>
        public Func<Task<bool>> BeforeChange { get; set; }

        public PkgPanel() => InitializeComponent();

        public bool Busy => _busy;
        public PkgTarget Target => _target;

        private PkgFamily Family => _target.Probe.Family;

        /// <summary>Une opération en cours se poursuit panneau fermé : y revenir la montre, sans en lancer une autre ailleurs.</summary>
        public async Task Open(PkgTarget target)
        {
            if (_busy)
            {
                if (target.Name != _target.Name)
                {
                    Toast.Show("Une opération sur " + _target.Name + " est en cours.", ToastKind.Warn);
                }
                return;
            }
            _target = target;
            _present.Clear();
            _installed.Clear();
            Found.ItemsSource = null;
            FoundEmpty.Visibility = Visibility.Visible;
            Term.Text = "";
            Filter.Text = "";
            HideRun();
            Title.Text = "Paquets de " + target.Name;
            await Connect();
        }

        private async Task Connect()
        {
            var t = _target;
            Sub.Text = "";
            Body.Visibility = Visibility.Collapsed;
            StatePane.Visibility = Visibility.Visible;
            StateActions.Visibility = Visibility.Collapsed;
            SnapFirst.Visibility = Visibility.Collapsed;
            ShellBtn.Visibility = Visibility.Collapsed;
            StateTitle.Text = "Connexion à la machine…";
            StateText.Text = "";

            ShResult r;
            using (var cts = new CancellationTokenSource(TimeSpan.FromSeconds(25)))
            {
                try
                {
                    r = await t.Read(PkgScripts.Detect, cts.Token);
                }
                catch (ArgumentException ex)
                {
                    Fail("Connexion impossible", ex.Message);
                    return;
                }
            }
            if (_target != t)
            {
                return;
            }

            var probe = PkgScripts.ParseProbe(r.Out);
            if (probe.Family == PkgFamily.Unknown)
            {
                if (t.IsVm && r.Err.IndexOf("REMOTE HOST IDENTIFICATION HAS CHANGED", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    Fail("L'empreinte de cette machine a changé", "L'adresse répond avec une autre identité qu'à la dernière connexion : VM réinstallée, ou autre machine à cette adresse. Vigie ne s'y connecte pas. Si la VM a été réinstallée, retirez son adresse de vm_known_hosts, dans Vigie.data.");
                }
                else if (t.IsVm && r.Code == 255 && r.Err.IndexOf("Connection refused", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    Fail("Aucun serveur SSH dans cette VM", "La VM répond mais refuse le port 22. Ubuntu Desktop n'a pas de serveur SSH par défaut. Dans l'écran de la VM, lancez sudo apt install openssh-server, ou sudo systemctl enable --now sshd sur AlmaLinux et Rocky, puis Réessayer.");
                }
                else if (t.IsVm && (r.Code == 255 || r.Canceled))
                {
                    Fail("Connexion SSH impossible", "Si le serveur SSH tourne dans la VM, Vigie peut y installer sa propre clé : vous taperez le mot de passe de " + ((VmTarget)t).User + " une seule fois, dans un terminal.", true);
                }
                else if (r.Canceled || r.Code != 0)
                {
                    Fail("La machine ne répond pas", "Le détail est dans la Boîte noire.");
                }
                else
                {
                    Fail("Aucun gestionnaire de paquets reconnu", "Vigie gère apt, dnf, zypper, pacman et apk. Les VM Windows ne sont pas prises en charge.");
                }
                Journal.Note("Paquets de " + t.Name + " : détection impossible", PkgScripts.Trim(r.Err) + PkgScripts.Trim(r.Out), JournalLevel.Warning);
                return;
            }

            t.Probe = probe;
            if (!_busy)
            {
                HideRun();
            }
            Sub.Text = (string.IsNullOrEmpty(probe.Os) ? "Linux" : probe.Os) + " · " + PkgScripts.ToolName(probe.Family)
                + (t.NeedsTerminal ? " · sudo demandera votre mot de passe dans un terminal" : "");
            StatePane.Visibility = Visibility.Collapsed;
            Body.Visibility = Visibility.Visible;
            SnapFirst.Visibility = t.IsVm ? Visibility.Visible : Visibility.Collapsed;
            ShellBtn.Visibility = t.IsVm ? Visibility.Visible : Visibility.Collapsed;
            await Reload();
            if (probe.NoIndex && !t.NeedsTerminal)
            {
                await Change("Première lecture des dépôts de " + t.Name, PkgScripts.Refresh(Family), null, Risk.Safe);
            }
        }

        private void Fail(string title, string text, bool canAuthorize = false)
        {
            AuthorizeBtn.Visibility = canAuthorize ? Visibility.Visible : Visibility.Collapsed;
            StateTitle.Text = title;
            StateText.Text = text;
            StateActions.Visibility = Visibility.Visible;
            AccountBtn.Visibility = _target.IsVm ? Visibility.Visible : Visibility.Collapsed;
        }

        private async Task Reload()
        {
            var t = _target;
            var installed = t.Read(PkgScripts.Installed(Family));
            var updates = t.Read(PkgScripts.Updates(Family));
            await Task.WhenAll(installed, updates);
            if (_target != t)
            {
                return;
            }

            _installed = PkgScripts.ParseInstalled(Family, installed.Result.Out);
            _present = new HashSet<string>(_installed.Select(i => i.Name));
            ShowBundles();
            ShowInstalled();
            ShowUpdates(PkgScripts.ParseUpdates(Family, updates.Result.Out));
            if (Found.ItemsSource is List<PkgRow> rows)
            {
                Found.ItemsSource = rows.Select(r => ToRow(r.Item, true)).ToList();
            }
        }

        private void ShowBundles() => Bundles.ItemsSource = PkgCatalog.All
            .Where(b => _target.IsVm || !b.VmOnly)
            .Select(b => b.For(Family, _target.Probe.OsId))
            .Zip(PkgCatalog.All.Where(b => _target.IsVm || !b.VmOnly), (names, b) => new PkgBundleRow { Bundle = b, Names = names, Installed = names.All(_present.Contains) })
            .ToList();

        private PkgRow ToRow(PkgItem i, bool search = false) => new PkgRow
        {
            Item = i,
            Line = (search && _present.Contains(i.Name) ? "Installé · " : "") + string.Join(" · ", new[] { i.Version, i.Summary }.Where(x => !string.IsNullOrEmpty(x)))
        };

        private void ShowInstalled()
        {
            var q = Filter.Text.Trim();
            var list = q.Length == 0 ? _installed : _installed.Where(i =>
                i.Name.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0 || i.Summary.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0).ToList();
            Present.ItemsSource = list.Select(i => ToRow(i)).ToList();
            PresentCount.Text = list.Count + " sur " + _installed.Count + " paquets";
        }

        private void ShowUpdates(List<PkgItem> list)
        {
            Updates.ItemsSource = list.Select(i => ToRow(i)).ToList();
            UpdatesEmpty.Visibility = list.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            UpgradeBtn.IsEnabled = list.Count > 0 && !_busy;
            UpdatesTab.Header = list.Count == 0 ? "Mises à jour" : "Mises à jour (" + list.Count + ")";
        }

        // ---------- Gestes ----------

        private void OnClose(object s, RoutedEventArgs e) => Closed?.Invoke();
        private void OnAccount(object s, RoutedEventArgs e) => AccountWanted?.Invoke();
        private async void OnRetry(object s, RoutedEventArgs e) => await Connect();

        private async void OnAuthorize(object s, RoutedEventArgs e)
        {
            if (_busy || !(_target is VmTarget t))
            {
                return;
            }
            string script;
            try
            {
                script = await t.PrepareKey();
            }
            catch (ArgumentException ex)
            {
                Toast.Show(ex.Message, ToastKind.Error);
                return;
            }

            if (!await Dlg.Confirm("Autoriser Vigie sur " + t.Name,
                    "Vigie va ajouter une clé propre à cette VM dans le compte " + t.User + ". Si la machine est nouvelle, le terminal montre son empreinte : répondez yes pour la retenir. Il demande ensuite votre mot de passe, que Vigie ne garde pas.\n\nCommande exécutée :\n" + script,
                    "Continuer", Risk.Caution))
            {
                return;
            }
            SetBusy(true);
            RunInTerminal("Autorisation de Vigie", script, (cols, rows) => t.OpenFirstLogin(script, cols, rows), async () =>
            {
                await Connect();
                if (Body.Visibility == Visibility.Visible)
                {
                    Toast.Show("Vigie est autorisée sur " + t.Name + ".", ToastKind.Success);
                }
            });
        }

        private void OnShell(object s, RoutedEventArgs e)
        {
            if (_busy || !(_target is VmTarget t))
            {
                return;
            }
            SetBusy(true);
            RunInTerminal("Terminal de " + t.Name, "Session interactive, compte " + t.User, t.OpenShell, Reload);
        }

        private void OnFilter(object s, TextChangedEventArgs e) => ShowInstalled();
        private void OnFoundPicked(object s, SelectionChangedEventArgs e) => InstallBtn.IsEnabled = Found.SelectedItems.Count > 0 && !_busy;
        private void OnPresentPicked(object s, SelectionChangedEventArgs e) => RemoveBtn.IsEnabled = Present.SelectedItems.Count > 0 && !_busy;

        private void OnTermKey(object s, KeyEventArgs e)
        {
            if (e.Key == Key.Enter)
            {
                OnSearch(s, e);
            }
        }

        private async void OnSearch(object s, RoutedEventArgs e)
        {
            var term = Term.Text.Trim();
            if (term.Length == 0)
            {
                return;
            }
            if (!PkgScripts.IsValidTerm(term))
            {
                Toast.Show("Recherche refusée : un seul mot, lettres, chiffres, point, tiret et plus.", ToastKind.Error);
                return;
            }
            var t = _target;
            SearchBtn.IsEnabled = false;
            FoundEmpty.Text = "Recherche…";
            FoundEmpty.Visibility = Visibility.Visible;
            Found.ItemsSource = null;
            var r = await t.Read(PkgScripts.Search(Family, term));
            SearchBtn.IsEnabled = true;
            if (_target != t)
            {
                return;
            }
            var list = PkgScripts.ParseSearch(Family, r.Out).Select(i => ToRow(i, true)).ToList();
            Found.ItemsSource = list;
            FoundEmpty.Text = "Rien trouvé. Si la machine est récente, actualisez ses dépôts dans l'onglet Mises à jour.";
            FoundEmpty.Visibility = list.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        private async void OnBundle(object s, RoutedEventArgs e)
        {
            if (((FrameworkElement)s).DataContext is PkgBundleRow row)
            {
                await Change("Installation : " + row.Title, Safely(() => PkgScripts.Install(Family, row.Names)), "installer", Risk.Caution);
            }
        }

        private async void OnInstallFound(object s, RoutedEventArgs e)
        {
            var names = Found.SelectedItems.OfType<PkgRow>().Select(r => r.Name).ToList();
            if (names.Count > 0)
            {
                await Change("Installation de " + Count(names), Safely(() => PkgScripts.Install(Family, names)), "installer", Risk.Caution);
            }
        }

        private async void OnRemove(object s, RoutedEventArgs e)
        {
            var names = Present.SelectedItems.OfType<PkgRow>().Select(r => r.Name).ToList();
            if (names.Count > 0)
            {
                await Change("Désinstallation de " + Count(names), Safely(() => PkgScripts.Remove(Family, names)), "désinstaller", Risk.Danger);
            }
        }

        private async void OnUpgrade(object s, RoutedEventArgs e) => await Change("Mise à jour de " + _target.Name, Safely(() => PkgScripts.UpgradeAll(Family)), "mettre à jour", Risk.Caution);

        private async void OnRefreshRepos(object s, RoutedEventArgs e) => await Change("Actualisation des dépôts de " + _target.Name, Safely(() => PkgScripts.Refresh(Family)), null, Risk.Safe);

        private static string Count(List<string> names) => names.Count == 1 ? names[0] : names.Count + " paquets";

        private static string Safely(Func<string> build)
        {
            try
            {
                return build();
            }
            catch (ArgumentException ex)
            {
                Toast.Show(ex.Message, ToastKind.Error);
                return null;
            }
        }

        /// <summary>Tout ce qui écrit dans la machine passe ici : commande montrée avant d'agir, instantané, puis exécution.</summary>
        private async Task Change(string title, string script, string verb, Risk risk)
        {
            if (script == null || _busy)
            {
                return;
            }
            if (!Wsl.WritesAllowed)
            {
                Toast.Show("Mode Fantôme actif : Vigie n'écrit rien sur le disque, cette action est désactivée.", ToastKind.Warn);
                return;
            }
            var t = _target;
            if (verb != null && !await Dlg.Confirm(title, "Commande exécutée en root dans " + t.Name + " :\n\n" + script, char.ToUpper(verb[0]) + verb.Substring(1), risk))
            {
                return;
            }

            SetBusy(true);
            if (t.IsVm && SnapFirst.IsChecked == true && verb != null && BeforeChange != null && !await BeforeChange())
            {
                SetBusy(false);
                return;
            }
            if (t.NeedsTerminal)
            {
                RunInTerminal(title, script, (cols, rows) => t.OpenWrite(script, cols, rows), Reload);
            }
            else
            {
                await RunInLog(title, script);
            }
        }

        private async Task RunInLog(string title, string script)
        {
            var t = _target;
            ShowRun(title, false);
            var entry = Journal.Begin(title, true, false);
            entry.Append(script);
            _stop = entry.Cancel;
            Log.Clear();

            ShResult r;
            try
            {
                r = await t.Write(script, line =>
                {
                    var text = PkgScripts.Trim(line);
                    entry.Append(text);
                    Dispatcher.BeginInvoke(new Action(() => AppendLog(text)), DispatcherPriority.Background);
                }, _stop.Token);
            }
            catch (ArgumentException ex)
            {
                r = new ShResult { Code = -1, Err = ex.Message };
                entry.Append(ex.Message);
            }

            entry.Level = r.Ok ? JournalLevel.Success : r.Canceled ? JournalLevel.Warning : JournalLevel.Error;
            StopBtn.IsEnabled = false;
            RunTitle.Text = title + (r.Ok ? " : terminé." : r.Canceled ? " : interrompu." : " : échec.");
            Toast.Show(RunTitle.Text, r.Ok ? ToastKind.Success : r.Canceled ? ToastKind.Warn : ToastKind.Error);
            SetBusy(false);
            await Reload();
        }

        private void AppendLog(string text)
        {
            if (Log.Text.Length > LogCap)
            {
                Log.Text = Log.Text.Substring(LogCap / 2);
            }
            Log.AppendText(text + "\n");
            Log.ScrollToEnd();
        }

        /// <summary>Le mot de passe est saisi dans le terminal et lu par sudo dans l'invité : Vigie ne le voit pas passer dans une boîte de dialogue et n'en garde rien.</summary>
        private void RunInTerminal(string title, string script, Func<int, int, TermSession> open, Func<Task> then)
        {
            var t = _target;
            ShowRun(title, true);
            var entry = Journal.Begin(title, false, false);
            entry.Append(script);
            try
            {
                _session = open(100, 14);
            }
            catch (Exception ex) when (ex is Win32Exception || ex is ArgumentException)
            {
                entry.Append(ex.Message);
                entry.Level = JournalLevel.Error;
                Toast.Show("Le terminal n'a pas pu démarrer.", ToastKind.Error);
                HideRun();
                SetBusy(false);
                return;
            }
            var session = _session;
            _view = new TerminalView(session);
            TermHost.Children.Add(_view);
            Dispatcher.BeginInvoke(new Action(() => _view?.Focus()), DispatcherPriority.Input);

            // Interrompre et la fin du processus peuvent arriver tous deux : le premier conclut, et le panneau ne reste jamais occupé.
            _finish = async () =>
            {
                _finish = null;
                // Le code de sortie ne remonte pas d'un terminal : la liste relue dit ce qui a réellement changé.
                entry.Append("Déroulé dans le terminal : le résultat se lit dans sa sortie.");
                entry.Level = JournalLevel.Info;
                StopBtn.IsEnabled = false;
                RunTitle.Text = title + " : session terminée.";
                SetBusy(false);
                if (_target == t)
                {
                    await then();
                }
            };
            session.Ended += () => Dispatcher.BeginInvoke(new Action(() => _finish?.Invoke()));
        }

        private void ShowRun(string title, bool terminal)
        {
            CloseTerminal();
            RunTitle.Text = title + "…";
            StopBtn.IsEnabled = true;
            Log.Visibility = terminal ? Visibility.Collapsed : Visibility.Visible;
            TermHost.Visibility = terminal ? Visibility.Visible : Visibility.Collapsed;
            RunPane.Visibility = Visibility.Visible;
        }

        private void HideRun()
        {
            CloseTerminal();
            RunPane.Visibility = Visibility.Collapsed;
        }

        private void CloseTerminal()
        {
            if (_view == null)
            {
                return;
            }
            _view.Detach();
            TermHost.Children.Remove(_view);
            _view = null;
            _session.Dispose();
            _session = null;
        }

        private void OnStop(object s, RoutedEventArgs e)
        {
            StopBtn.IsEnabled = false;
            if (_session == null)
            {
                _stop?.Cancel();
                return;
            }
            _session.Dispose();
            _finish?.Invoke();
        }

        private void OnHideRun(object s, RoutedEventArgs e)
        {
            if (!_busy)
            {
                HideRun();
            }
            else
            {
                Toast.Show("Opération en cours : interrompez-la ou attendez la fin.", ToastKind.Warn);
            }
        }

        private void SetBusy(bool on)
        {
            _busy = on;
            RefreshBtn.IsEnabled = !on;
            Bundles.IsEnabled = !on;
            UpgradeBtn.IsEnabled = !on && Updates.Items.Count > 0;
            InstallBtn.IsEnabled = !on && Found.SelectedItems.Count > 0;
            RemoveBtn.IsEnabled = !on && Present.SelectedItems.Count > 0;
        }
    }
}

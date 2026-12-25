using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using Vigie.Core;

namespace Vigie.Views.Pages
{
    public sealed class CleanRow : DebloatVm
    {
        private bool _checked;
        private string _size = "…";
        public CleanTarget T { get; }
        public CleanStats Stats { get; private set; }
        public Action Changed;

        public CleanRow(CleanTarget t)
        {
            T = t;
            _checked = t.Default && Available;
        }

        public string Title => T.Title;
        public string Desc => T.Desc;
        public string Tip => T.Desc + (Available ? "" : "\nNécessite les droits administrateur : relancez Vigie élevé.");
        public Risk Risk => T.Risk;
        public string RiskLabel => T.RiskLabel;
        public bool ShowAdmin => T.Admin;
        public bool Available => !T.Admin || Elevation.IsAdmin;
        public long Bytes => Stats?.Bytes ?? 0;
        public bool HasContent => Stats != null && (Stats.Bytes > 0 || Stats.Files > 0 || Stats.Items > 0);

        public bool Checked
        {
            get => _checked;
            set
            {
                _checked = value && Available;
                Raise(nameof(Checked));
                Changed?.Invoke();
            }
        }

        public string SizeText
        {
            get => _size;
            private set
            {
                _size = value;
                Raise(nameof(SizeText));
            }
        }

        public void Pending()
        {
            Stats = null;
            SizeText = "…";
        }

        public void SetStats(CleanStats s)
        {
            Stats = s;
            if (s.Bytes > 0)
            {
                SizeText = Fmt.Size(s.Bytes);
            }
            else if (s.Items > 0 && T.CustomScan != null)
            {
                SizeText = T.Id == "run-mru" || T.Id == "typed-paths" ? s.Items + " entrée" + (s.Items > 1 ? "s" : "") : "—";
            }
            else if (s.Denied)
            {
                SizeText = "accès refusé";
            }
            else
            {
                SizeText = "vide";
            }
        }
    }

    public partial class CleanPage : UserControl, IPage
    {
        private readonly List<CleanRow> _rows;
        private CancellationTokenSource _scan;
        private bool _scanned, _busy;

        public CleanPage()
        {
            InitializeComponent();
            _rows = CleanCatalog.All.Select(t => new CleanRow(t) { Changed = UpdateTotal }).ToList();
            SystemList.ItemsSource = _rows.Where(r => r.T.Group == CleanGroup.System).ToList();
            AppsList.ItemsSource = _rows.Where(r => r.T.Group == CleanGroup.Apps).ToList();
            TracesList.ItemsSource = _rows.Where(r => r.T.Group == CleanGroup.Traces).ToList();

            AllProfiles.IsEnabled = Elevation.IsAdmin;
            ElevateBtn.Visibility = Elevation.IsAdmin ? Visibility.Collapsed : Visibility.Visible;
            StatusText.Text = "Analyse au premier affichage.";
        }

        public void OnEnter()
        {
            if (!_scanned && !_busy)
            {
                _ = Scan();
            }
        }

        // Un scan interrompu ne vaut pas un scan fait : il repartira au prochain retour sur la page.
        public void OnLeave() => _scan?.Cancel();

        private void OnElevate(object s, RoutedEventArgs e)
        {
            if (!Elevation.Relaunch(Nav.CurrentId))
            {
                Toast.Show("Élévation refusée.", ToastKind.Warn);
            }
        }

        private void OnProfiles(object s, RoutedEventArgs e)
        {
            if (!_busy)
            {
                _ = Scan();
            }
        }

        private void OnScan(object s, RoutedEventArgs e)
        {
            if (_scan != null)
            {
                _scan.Cancel();
            }
            else if (!_busy)
            {
                _ = Scan();
            }
        }

        private void SetBusy(bool busy)
        {
            _busy = busy;
            CleanSysBtn.IsEnabled = !busy;
            CleanAppsBtn.IsEnabled = !busy;
            AllProfiles.IsEnabled = !busy && Elevation.IsAdmin;
        }

        private void UpdateTotal()
        {
            Show(false, SysTotal, SysCount);
            Show(true, AppsTotal, AppsCount);
        }

        // Système d'un côté ; applications et traces d'usage de l'autre. Jamais les deux à la fois.
        private static bool InBlock(CleanRow r, bool apps) => apps ? r.T.Group != CleanGroup.System : r.T.Group == CleanGroup.System;

        private void Show(bool apps, TextBlock total, TextBlock count)
        {
            var on = _rows.Where(r => InBlock(r, apps) && r.Checked).ToList();
            total.Text = FormatTotal(on.Sum(r => r.Bytes));
            count.Text = on.Count == 0 ? "rien de coché" : "récupérables · " + on.Count + " coché" + (on.Count > 1 ? "s" : "");
        }

        private static string FormatTotal(long b) => b <= 0 ? "0 Go" : Fmt.Size(b);

        private async Task Scan()
        {
            SetBusy(true);
            var cts = _scan = new CancellationTokenSource();
            ScanBtn.Content = "Annuler";
            Progress.Value = 0;
            foreach (var r in _rows)
            {
                r.Pending();
            }
            UpdateTotal();

            var ctx = CleanContext.Create(AllProfiles.IsChecked == true);
            var done = 0;
            var ok = true;
            try
            {
                foreach (var r in _rows)
                {
                    cts.Token.ThrowIfCancellationRequested();
                    StatusText.Text = "Analyse : " + r.Title;
                    var stats = await Task.Run(() =>
                    {
                        // La machine diagnostiquée d'abord : ce parcours de disque cède le pas au reste.
                        var t = Thread.CurrentThread;
                        var previous = t.Priority;
                        t.Priority = ThreadPriority.BelowNormal;
                        try
                        {
                            return CleanEngine.Scan(r.T, ctx, cts.Token);
                        }
                        finally
                        {
                            t.Priority = previous;
                        }
                    });
                    r.SetStats(stats);
                    Progress.Value = ++done / (double)_rows.Count;
                    UpdateTotal();
                }
            }
            catch (OperationCanceledException)
            {
                ok = false;
            }

            _scan = null;
            ScanBtn.Content = "Analyser";
            SetBusy(false);
            _scanned = ok;
            StatusText.Text = ok
                ? "Analyse terminée" + (ctx.AllProfiles ? " sur " + ctx.Profiles.Length + " profils." : ".") + (Elevation.IsAdmin ? "" : " Lignes grisées : droits administrateur requis.")
                : "Analyse interrompue. Le résultat est partiel.";
        }

        private async void OnClean(object s, RoutedEventArgs e)
        {
            if (_busy)
            {
                return;
            }
            var apps = (s as FrameworkElement)?.Tag as string == "apps";
            var block = apps ? "les applications" : "le système";
            var picks = _rows.Where(r => InBlock(r, apps) && r.Checked && r.Available && r.HasContent).ToList();
            if (picks.Count == 0)
            {
                Toast.Show( _scanned ? "Rien à nettoyer parmi les éléments cochés de ce bloc." : "Lancez d'abord une analyse.", ToastKind.Info);
                return;
            }

            var msg = new StringBuilder();
            msg.Append("Nettoyer " + block + " : " + picks.Count + " élément" + (picks.Count > 1 ? "s" : "") + ", soit environ " + Fmt.Size(picks.Sum(r => r.Bytes)) + " ?");
            msg.Append("\nLes fichiers verrouillés seront ignorés.");
            foreach (var w in picks.Where(r => r.T.Warning != null).Select(r => r.T.Warning))
            {
                msg.Append("\n\n" + w);
            }
            if (!await Dlg.Confirm(apps ? "Nettoyer les applications" : "Nettoyer le système", msg.ToString(), "Nettoyer", Risk.Danger))
            {
                return;
            }

            // Navigateurs et applications ouverts : on demande, on ne tue jamais.
            var open = picks.Where(r => r.T.Running).ToList();
            if (open.Count > 0)
            {
                var labels = open.Select(r => r.T.ProcsLabel ?? r.Title).Distinct().ToList();
                var close = await Dlg.Confirm("Applications ouvertes",
                    string.Join(", ", labels) + " : ces données sont en cours d'utilisation.\n\nFermer demande à leurs fenêtres de se fermer, comme la croix, sans rien tuer : pensez à enregistrer votre travail. Sinon, ces éléments seront laissés de côté.",
                    "Fermer", Risk.Caution);
                if (close)
                {
                    await CleanEngine.CloseGracefully(open.SelectMany(r => r.T.Procs.Where(CleanEngine.IsRunning)));
                }
            }
            var skipped = picks.Where(r => r.T.Running).ToList();
            picks = picks.Except(skipped).ToList();

            SetBusy(true);
            Progress.Value = 0;
            ScanBtn.IsEnabled = false;
            var ctx = CleanContext.Create(AllProfiles.IsChecked == true);
            var entry = Journal.Begin("Nettoyage de" + (apps ? "s applications" : " système") + " : " + picks.Count + " élément" + (picks.Count > 1 ? "s" : ""), true);
            foreach (var r in skipped)
            {
                entry.Append("Laissé de côté, application ouverte : " + r.Title);
            }

            var total = new CleanStats();
            var errors = 0;
            var canceled = false;
            for (var i = 0; i < picks.Count; i++)
            {
                var r = picks[i];
                StatusText.Text = "Nettoyage : " + r.Title;
                try
                {
                    var st = await Task.Run(() => CleanEngine.Clean(r.T, ctx, entry.Append, entry.Cancel.Token));
                    total.Add(st);
                    entry.Append(r.Title + " : " + Fmt.Size(st.Bytes) + " récupérés, " + st.Files + " fichiers supprimés, " + st.Skipped + " ignorés");
                }
                catch (OperationCanceledException)
                {
                    canceled = true;
                    break;
                }
                catch (Exception ex)
                {
                    // Une cible qui échoue ne doit pas priver les suivantes.
                    errors++;
                    entry.Append(r.Title + " : échec, " + ex.Message);
                }
                Progress.Value = (i + 1) / (double)picks.Count;
            }

            var summary = "Récupéré " + Fmt.Size(total.Bytes) + ", " + total.Files + " fichiers supprimés, " + total.Skipped + " ignorés";
            entry.Append(summary + (total.Items > 0 ? ", " + total.Items + " entrées effacées" : "") + (skipped.Count > 0 ? ", " + skipped.Count + " éléments laissés de côté" : ""));
            entry.Level = canceled ? JournalLevel.Warning : errors > 0 ? JournalLevel.Error : JournalLevel.Success;
            Toast.Show(summary + ".", errors > 0 ? ToastKind.Warn : ToastKind.Success);

            ScanBtn.IsEnabled = true;
            await Scan();
            StatusText.Text = "Dernier nettoyage (" + block + ") : " + summary + ".";
        }
    }
}

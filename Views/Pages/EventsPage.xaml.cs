using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Vigie.Core;

namespace Vigie.Views.Pages
{
    public partial class EventsPage : UserControl, IPage
    {
        private const int Cap = 5000;

        public sealed class EvGroup
        {
            public string Provider, Key;
            public int Id;
            public List<EvLite> Items = new List<EvLite>();
            public EvInfo Info;

            public string Title => Info?.Title ?? "Événement sans fiche";
            public string Source => Short + " · ID " + Id + (Info != null ? " · " + Info.GravityLabel : "");
            private string Short => Provider.StartsWith("Microsoft-Windows-", StringComparison.Ordinal) ? Provider.Substring(18) : Provider;
            public int Count => Items.Count;
            public string CountText => Count.ToString();
            public DateTime Last => Items.Max(i => i.Time);
            public DateTime First => Items.Min(i => i.Time);
            public string LastText => Last.ToString("dd/MM HH:mm");
            public string Mark
            {
                get
                {
                    if (Info != null)
                    {
                        return Info.Gravity >= EvGravity.High ? "Bad" : Info.Gravity == EvGravity.Medium ? "Warn" : Info.Gravity == EvGravity.Noise ? "Good" : "None";
                    }
                    return Items.Any(i => i.Level == 1) ? "Bad" : Items.Any(i => i.Level == 2) ? "Warn" : "None";
                }
            }
        }

        public sealed class Line
        {
            public string When { get; set; }
            public string Label { get; set; }
            public string What { get; set; }
            public string Mark { get; set; }
        }

        private bool _started;
        private int _gen;
        private List<EvLite> _all = new List<EvLite>();
        private EvGroup _sel;
        private string _selMessage = "";
        private bool _capped;

        public EventsPage()
        {
            InitializeComponent();
            Timeline.Picked += OnPicked;
            GroupList.Visibility = Visibility.Collapsed;
            CrashList.Visibility = BootList.Visibility = Visibility.Collapsed;
        }

        /// <summary>Onglet à ouvrir à la prochaine entrée, pour qu'un autre module puisse y conduire directement.</summary>
        public static string NextTab;

        public void OnEnter()
        {
            if (NextTab == "crash")
            {
                Tabs.SelectedItem = CrashTab;
            }
            NextTab = null;
            if (_started)
            {
                return;
            }
            _started = true;
            _ = Load();
            _ = LoadCrashes();
            _ = LoadBoots();
        }

        public void OnLeave() { }

        private int Days => P1.IsChecked == true ? 1 : P30.IsChecked == true ? 30 : 7;

        private void OnPeriod(object s, RoutedEventArgs e)
        {
            if (_started)
            {
                _ = Load();
            }
        }
        private void OnRefresh(object s, RoutedEventArgs e)
        {
            _ = Load();
            _ = LoadCrashes();
            _ = LoadBoots();
        }
        private void OnNoise(object s, RoutedEventArgs e) => Regroup();
        private void OnClearBucket(object s, RoutedEventArgs e) => Timeline.Selected = -1;
        private void OnPicked() => Regroup();

        private void OnElevate(object s, RoutedEventArgs e)
        {
            if (!Elevation.Relaunch("events"))
            {
                Toast.Show("Élévation refusée.", ToastKind.Warn);
            }
        }

        // ---------- Effacement ----------

        private async void OnClearAll(object s, RoutedEventArgs e)
        {
            if (!Elevation.IsAdmin)
            {
                if (await Dlg.Confirm("Vider les journaux", "Effacer les journaux d'événements exige les droits administrateur. Relancer Vigie avec élévation ?", "Relancer", Risk.Caution)
                    && !Elevation.Relaunch("events"))
                {
                    Toast.Show("Élévation refusée.", ToastKind.Warn);
                }
                return;
            }
            if (!await Dlg.Confirm("Vider tous les journaux ?",
                    "Tous les journaux d'événements Windows seront effacés : Système, Application, Sécurité, Installation et chaque journal d'application ou de service.\n\n"
                    + "L'historique des erreurs, des plantages et des démarrages sera perdu, et l'analyse de Vigie repartira de zéro. Windows note l'effacement du journal Sécurité (événement 1102).\n\nCette action est irréversible.",
                    "Tout effacer", Risk.Danger))
            {
                return;
            }

            ClearAllBtn.IsEnabled = false;
            Sub.Text = "Effacement des journaux…";
            var (ok, failed) = await Task.Run(() =>
            {
                int n = 0;
                var ko = new List<string>();
                using (var session = new System.Diagnostics.Eventing.Reader.EventLogSession())
                {
                    foreach (var name in session.GetLogNames())
                    {
                        try
                        {
                            session.ClearLog(name);
                            n++;
                        }
                        catch (Exception ex)
                        {
                            ko.Add(name + " : " + ex.Message);
                        }
                    }
                }
                return (n, ko);
            });
            ClearAllBtn.IsEnabled = true;

            // Les journaux analytiques ou de débogage actifs refusent l'effacement : c'est normal, on les signale sans alarmer.
            Journal.Note("Journaux d'événements effacés", ok + " journal(aux) vidé(s)" + (failed.Count > 0 ? ", " + failed.Count + " refusé(s) :\n" + string.Join("\n", failed) : "."),
                failed.Count == 0 ? JournalLevel.Success : JournalLevel.Warning);
            Toast.Show(ok + " journal(aux) vidé(s)" + (failed.Count > 0 ? ", " + failed.Count + " refusé(s) (détail dans la Boîte noire)." : "."), failed.Count == 0 ? ToastKind.Success : ToastKind.Warn);

            Timeline.Selected = -1;
            _ = Load();
            _ = LoadCrashes();
            _ = LoadBoots();
        }

        // ---------- Lecture ----------

        private async Task Load()
        {
            var gen = ++_gen;
            var days = Days;
            var warn = WarnBox.IsChecked == true;
            TimelineText.Text = "Lecture des journaux…";
            ListEmpty.Text = "Lecture des journaux…";
            ListEmpty.Visibility = Visibility.Visible;
            GroupList.Visibility = Visibility.Collapsed;

            var since = DateTime.Now.AddDays(-days);
            var levels = warn ? new[] { 1, 2, 3 } : new[] { 1, 2 };
            string err = null;
            var list = await Task.Run(() =>
            {
                var l = new List<EvLite>();
                foreach (var log in new[] { "System", "Application" })
                {
                    try
                    {
                        l.AddRange(EventRead.Query(log, EventRead.XPath(since, levels), Cap));
                    }
                    catch (Exception ex)
                    {
                        err = log + " : " + ex.Message;
                    }
                }
                return l.OrderByDescending(x => x.Time).ToList();
            });
            if (gen != _gen)
            {
                return;
            }

            _capped = list.Count > Cap;
            _all = _capped ? list.Take(Cap).ToList() : list;
            BuildTimeline(days, since);
            Sub.Text = _all.Count + " événement(s) sur " + (days == 1 ? "24 heures" : days + " jours") + (_capped ? ", plafonnés aux 5000 plus récents" : "") + (err != null ? ". Journal illisible : " + err : ".");
            Regroup();
        }

        private void BuildTimeline(int days, DateTime since)
        {
            var hourly = days == 1;
            var start = hourly ? new DateTime(since.Year, since.Month, since.Day, since.Hour, 0, 0) : since.Date;
            var step = hourly ? TimeSpan.FromHours(1) : TimeSpan.FromDays(1);
            var n = (int)Math.Ceiling((DateTime.Now - start).TotalMilliseconds / step.TotalMilliseconds);
            var b = new List<EventTimeline.Bucket>();
            for (var i = 0; i < n; i++)
            {
                b.Add(new EventTimeline.Bucket { Start = start + TimeSpan.FromTicks(step.Ticks * i), End = start + TimeSpan.FromTicks(step.Ticks * (i + 1)), Hourly = hourly });
            }
            foreach (var e in _all)
            {
                var i = (int)((e.Time - start).Ticks / step.Ticks);
                if (i < 0 || i >= n)
                {
                    continue;
                }
                if (e.Level == 1)
                {
                    b[i].Critical++;
                }
                else if (e.Level == 2)
                {
                    b[i].Error++;
                }
                else
                {
                    b[i].Warning++;
                }
            }
            Timeline.SetBuckets(b);
        }

        private void Regroup()
        {
            IEnumerable<EvLite> src = _all;
            var bucket = Timeline.Current;
            if (bucket != null)
            {
                src = src.Where(e => e.Time >= bucket.Start && e.Time < bucket.End);
            }

            var groups = src.GroupBy(e => e.Provider + "|" + e.Id).Select(g =>
            {
                var x = new EvGroup { Key = g.Key, Provider = g.First().Provider, Id = g.First().Id, Items = g.ToList() };
                x.Info = EventKnowledge.Find(x.Provider, x.Id);
                return x;
            }).ToList();

            var hidden = 0;
            if (NoiseBox.IsChecked == true)
            {
                hidden = groups.Where(g => g.Info?.Gravity == EvGravity.Noise).Sum(g => g.Count);
                groups = groups.Where(g => g.Info?.Gravity != EvGravity.Noise).ToList();
            }

            GroupList.ItemsSource = groups.OrderByDescending(g => g.Count).ThenByDescending(g => g.Last).ToList();
            var total = groups.Sum(g => g.Count);
            ClearBucket.Visibility = bucket != null ? Visibility.Visible : Visibility.Collapsed;
            TimelineText.Text = (bucket != null ? bucket.Label + " : " : "") + total + " événement(s) en " + groups.Count + " groupe(s)" + (hidden > 0 ? ", " + hidden + " de bruit masqués" : "") + ". Cliquer une barre pour filtrer.";

            if (groups.Count == 0)
            {
                ListEmpty.Text = _all.Count == 0 ? "Aucune erreur sur cette période : les journaux sont calmes." : "Rien à afficher avec ce filtre.";
                ListEmpty.Visibility = Visibility.Visible;
                GroupList.Visibility = Visibility.Collapsed;
            }
            else
            {
                ListEmpty.Visibility = Visibility.Collapsed;
                GroupList.Visibility = Visibility.Visible;
            }
        }

        // ---------- Détail ----------

        private async void OnGroup(object s, SelectionChangedEventArgs e)
        {
            if (!(GroupList.SelectedItem is EvGroup g))
            {
                DetailScroll.Visibility = Visibility.Collapsed;
                DetailEmpty.Visibility = Visibility.Visible;
                return;
            }
            _sel = g;
            DetailEmpty.Visibility = Visibility.Collapsed;
            DetailScroll.Visibility = Visibility.Visible;
            DetailScroll.ScrollToTop();

            DTitle.Text = g.Title;
            DSource.Text = g.Provider + " · ID " + g.Id + " · journal " + (g.Items[0].Log == "System" ? "Système" : "Application");
            var i = g.Info;
            DGravity.Text = i != null ? i.GravityLabel : "Sans fiche dans la base de Vigie";
            DPill.SetResourceReference(Border.BackgroundProperty, i == null ? "B.PanelHi" : i.Gravity >= EvGravity.High ? "B.BadSoft" : i.Gravity == EvGravity.Medium ? "B.WarnSoft" : i.Gravity == EvGravity.Noise ? "B.GoodSoft" : "B.PanelHi");
            DGravity.SetResourceReference(TextBlock.ForegroundProperty, i == null ? "B.Dim" : i.Gravity >= EvGravity.High ? "B.Bad" : i.Gravity == EvGravity.Medium ? "B.Warn" : i.Gravity == EvGravity.Noise ? "B.Good" : "B.Dim");
            DMeaning.Text = i?.Meaning ?? "Vigie ne connaît pas cet événement avec certitude : voir le message complet ci-dessous.";
            DTodo.Text = i?.Todo ?? "";
            DTodoLabel.Visibility = DTodo.Visibility = i != null ? Visibility.Visible : Visibility.Collapsed;
            DSpan.Text = g.Count + " fois, du " + g.First.ToString("dd/MM/yyyy HH:mm") + " au " + g.Last.ToString("dd/MM/yyyy HH:mm") + ".";

            var subj = g.Items.Where(x => x.Subject.Length > 0).GroupBy(x => x.Subject).OrderByDescending(x => x.Count()).Take(6).Select(x => x.Key + " (" + x.Count() + ")").ToList();
            DSubjects.Text = subj.Count > 0 ? "Concerne : " + string.Join(", ", subj) : "";
            DSubjects.Visibility = subj.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            DRecent.Text = string.Join("\n", g.Items.OrderByDescending(x => x.Time).Take(12).Select(x => x.Time.ToString("dd/MM/yyyy HH:mm:ss") + (x.Subject.Length > 0 ? "  " + x.Subject : "")));

            DMessage.Text = "Lecture du message…";
            var last = g.Items.OrderByDescending(x => x.Time).First();
            var msg = await Task.Run(() => EventRead.Message(last.Log, last.RecordId));
            if (_sel != g)
            {
                return;
            }
            _selMessage = msg.Length > 0 ? msg : "Windows ne fournit pas de texte pour cet événement : le fournisseur n'est plus installé, ou l'entrée a été recyclée.";
            DMessage.Text = _selMessage;
        }

        private void OnCopy(object s, RoutedEventArgs e)
        {
            if (_sel == null)
            {
                return;
            }
            var g = _sel;
            var b = new StringBuilder();
            b.AppendLine(g.Title);
            b.AppendLine(g.Provider + " · ID " + g.Id + " · " + g.Count + " fois, du " + g.First.ToString("dd/MM/yyyy HH:mm") + " au " + g.Last.ToString("dd/MM/yyyy HH:mm"));
            if (g.Info != null)
            {
                b.AppendLine("Gravité : " + g.Info.GravityLabel);
                b.AppendLine(g.Info.Meaning);
                b.AppendLine("Que faire : " + g.Info.Todo);
            }
            b.AppendLine();
            b.AppendLine(_selMessage);
            try
            {
                Clipboard.SetText(b.ToString());
                Toast.Show("Copié dans le presse-papiers.", ToastKind.Success);
            }
            catch
            {
                Toast.Show("Presse-papiers indisponible.", ToastKind.Warn);
            }
        }

        // ---------- Plantages ----------

        private async Task LoadCrashes()
        {
            var (crashes, unexp) = await Task.Run(() => (CrashLog.Read(90), CrashLog.Unexpected(90)));
            CrashTab.Header = "Plantages (" + crashes.Count + ")";
            if (crashes.Count == 0)
            {
                CrashEmpty.Text = "Aucun écran bleu enregistré depuis 90 jours.";
                CrashEmpty.Visibility = Visibility.Visible;
                CrashList.Visibility = Visibility.Collapsed;
                CrashNotes.ItemsSource = new[] { "Rien à analyser : ni minidump, ni événement 1001 sur 90 jours." };
            }
            else
            {
                CrashEmpty.Visibility = Visibility.Collapsed;
                CrashList.Visibility = Visibility.Visible;
                CrashList.ItemsSource = crashes;
                CrashList.SelectedIndex = 0;
                var notes = CrashLog.Analyze(crashes);
                var hidden = crashes.Count(c => c.DumpExists && c.CodeSource.Length == 0);
                if (hidden > 0)
                {
                    notes.Add(hidden + " fichier(s) sans code lisible : leur contenu exige les droits administrateur et l'événement 1001 est absent.");
                }
                CrashNotes.ItemsSource = notes;
            }

            var bug = unexp.Count(e => e.Id == 41 && e.D("BugcheckCode") != "0" && e.D("BugcheckCode").Length > 0);
            var k41 = unexp.Count(e => e.Id == 41);
            UnexpTitle.Text = "Arrêts inattendus : " + k41 + " en 90 jours, dont " + bug + " écran(s) bleu(s)";
            UnexpList.ItemsSource = unexp.Select(e => new Line
            {
                When = e.Time.ToString("dd/MM/yyyy HH:mm") + (e.Id == 41 ? " · Kernel-Power 41" : " · EventLog 6008"),
                What = e.Id == 41 ? CrashLog.Explain41(e) : "Windows note que l'arrêt précédent était inattendu."
            }).ToList();
        }

        private void OnCrash(object s, SelectionChangedEventArgs e)
        {
            if (!(CrashList.SelectedItem is CrashRecord c))
            {
                return;
            }
            CName.Text = (c.Code != 0 ? c.CodeText + " · " : "") + c.NameText;
            CMeaning.Text = c.MeaningText;
            CLead.Text = c.LeadText.Length > 0 ? "Piste : " + c.LeadText : "";
            CParams.Text = (c.Params.Length > 0 ? "Paramètres : " + c.Params + "\n" : "") + (c.CodeSource.Length > 0 ? "Code lu dans : " + c.CodeSource : "");
        }

        // ---------- Démarrages ----------

        private async Task LoadBoots()
        {
            var (rows, times, hint, needAdmin) = await Task.Run(() =>
            {
                var l = new List<EvLite>();
                try
                {
                    l.AddRange(EventRead.Query("System", EventRead.XPath(DateTime.Now.AddDays(-90), null, new[] { "EventLog", "User32", "Microsoft-Windows-Kernel-Power" }, new[] { 1074, 6005, 6006, 6008, 41 }), 400, true, true));
                }
                catch { }
                var r = l.OrderByDescending(e => e.Time).Select(ToLine).ToList();

                var t = new List<Line>();
                string h;
                var admin = false;
                try
                {
                    var perf = EventRead.Query("Microsoft-Windows-Diagnostics-Performance/Operational", EventRead.XPath(null, null, null, new[] { 100 }), 15, false, true);
                    foreach (var e in perf)
                    {
                        if (long.TryParse(e.D("BootTime"), out var ms) && ms > 0)
                        {
                            t.Add(new Line { When = e.Time.ToString("dd/MM/yyyy HH:mm"), What = Math.Round(ms / 1000.0) + " s" });
                        }
                    }
                    admin = t.Count == 0 && !Elevation.IsAdmin;
                    h = t.Count > 0 ? "Mesurées par Windows, de l'allumage au bureau utilisable." : admin ? "Aucune durée lisible : ce journal est réservé aux administrateurs." : "Windows n'a enregistré aucune durée.";
                }
                catch (System.Diagnostics.Eventing.Reader.EventLogNotFoundException)
                {
                    h = "Le journal de performance du démarrage est absent de ce poste.";
                }
                catch (UnauthorizedAccessException)
                {
                    h = "Ce journal est réservé aux administrateurs.";
                    admin = true;
                }
                catch
                {
                    h = "Durées indisponibles.";
                }
                return (r, t, h, admin);
            });

            BootTab.Header = "Démarrages (" + rows.Count + ")";
            BootEmpty.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            BootEmpty.Text = "Aucun démarrage ou arrêt trouvé sur 90 jours.";
            BootList.Visibility = rows.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
            BootList.ItemsSource = rows;
            BootTimes.ItemsSource = times;
            BootHint.Text = hint;
            BootElevate.Visibility = needAdmin ? Visibility.Visible : Visibility.Collapsed;
        }

        private static Line ToLine(EvLite e)
        {
            var l = new Line { When = e.Time.ToString("dd/MM/yyyy HH:mm"), Mark = "None" };
            switch (e.Id)
            {
                case 6005:
                    l.Label = "Démarrage de Windows";
                    l.What = "Le journal des événements a démarré.";
                    l.Mark = "Good";
                    break;
                case 6006:
                    l.Label = "Arrêt propre";
                    l.What = "Le journal des événements s'est arrêté normalement.";
                    break;
                case 6008:
                    l.Label = "Arrêt inattendu";
                    l.What = "L'arrêt précédent n'a pas été propre.";
                    l.Mark = "Bad";
                    break;
                case 41:
                    l.Label = "Redémarrage sans arrêt propre";
                    l.What = CrashLog.Explain41(e);
                    l.Mark = "Bad";
                    break;
                default:
                    l.Label = "Arrêt ou redémarrage demandé";
                    var first = (e.Message ?? "").Split('\n')[0].Trim();
                    l.What = first.Length > 160 ? first.Substring(0, 160) + "…" : first;
                    break;
            }
            return l;
        }
    }

    /// <summary>Histogramme dessiné : cliquer une barre filtre la liste, cliquer à nouveau rend toute la période.</summary>
    public sealed class EventTimeline : FrameworkElement
    {
        public sealed class Bucket
        {
            public DateTime Start, End;
            public bool Hourly;
            public int Critical, Error, Warning;
            public int Total => Critical + Error + Warning;
            public string Label => Hourly ? Start.ToString("dd/MM HH") + " h" : Start.ToString("dd/MM");
        }

        private List<Bucket> _b = new List<Bucket>();
        private int _selected = -1, _hover = -1;

        public event Action Picked;
        public int BucketCount => _b.Count;
        public Bucket Current => _selected >= 0 && _selected < _b.Count ? _b[_selected] : null;

        public int Selected
        {
            get => _selected;
            set
            {
                if (_selected == value)
                {
                    return;
                }
                _selected = value;
                InvalidateVisual();
                Picked?.Invoke();
            }
        }

        public EventTimeline()
        {
            ThemeManager.Changed += InvalidateVisual;
            Cursor = Cursors.Hand;
        }

        public void SetBuckets(List<Bucket> b)
        {
            _b = b;
            _selected = -1;
            InvalidateVisual();
        }

        protected override void OnRender(DrawingContext dc)
        {
            var w = ActualWidth;
            var h = ActualHeight;
            dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, w, h));
            if (_b.Count == 0 || w <= 0 || h <= 16)
            {
                return;
            }

            var t = ThemeManager.Current;
            const double labels = 13;
            var plot = h - labels;
            var max = Math.Max(1, _b.Max(x => x.Total));
            var slot = w / _b.Count;
            var bar = Math.Max(2, Math.Min(slot - 3, 42));

            dc.DrawRectangle(ThemeManager.Brush(t.Text, .1), null, new Rect(0, plot, w, 1));
            var typeface = new Typeface((FontFamily)FindResource("FontUi"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
            var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
            var every = Math.Max(1, (int)Math.Ceiling(46 / slot));

            for (var i = 0; i < _b.Count; i++)
            {
                var b = _b[i];
                var x = i * slot + (slot - bar) / 2;
                var active = _selected < 0 || _selected == i;
                var op = active ? 1 : .35;
                if (i == _hover || i == _selected)
                {
                    dc.DrawRoundedRectangle(ThemeManager.Brush(t.Text, .07), null, new Rect(i * slot, 0, slot, plot), 3, 3);
                }

                var y = plot;
                void Seg(int n, Color c)
                {
                    if (n == 0)
                    {
                        return;
                    }
                    var hh = Math.Max(2, n / (double)max * (plot - 4));
                    y -= hh;
                    dc.DrawRectangle(ThemeManager.Brush(c, op), null, new Rect(x, y, bar, hh));
                }
                Seg(b.Warning, t.Warn);
                Seg(b.Error, ThemeManager.Mix(t.Warn, t.Bad, .55));
                Seg(b.Critical, t.Bad);

                if (i % every == 0)
                {
                    var ft = new FormattedText(b.Hourly ? b.Start.ToString("HH") + " h" : b.Start.ToString("dd/MM"), CultureInfo.CurrentCulture, FlowDirection.LeftToRight, typeface, 10, ThemeManager.Brush(t.Dim), dpi);
                    dc.DrawText(ft, new Point(i * slot + slot / 2 - ft.Width / 2, plot + 1));
                }
            }

            if (_hover >= 0 && _hover < _b.Count)
            {
                var b = _b[_hover];
                var ft = new FormattedText(b.Label + " : " + b.Critical + " critique(s), " + b.Error + " erreur(s)" + (b.Warning > 0 ? ", " + b.Warning + " avertissement(s)" : ""), CultureInfo.CurrentCulture, FlowDirection.LeftToRight, typeface, 11, ThemeManager.Brush(t.Text), dpi);
                var px = Math.Max(0, Math.Min(w - ft.Width - 12, _hover * slot));
                dc.DrawRoundedRectangle(ThemeManager.Brush(t.Bg, .92), null, new Rect(px, 0, ft.Width + 12, 18), 5, 5);
                dc.DrawText(ft, new Point(px + 6, 2));
            }
        }

        private int At(Point p) => _b.Count == 0 ? -1 : Math.Max(0, Math.Min(_b.Count - 1, (int)(p.X / (ActualWidth / _b.Count))));

        protected override void OnMouseMove(MouseEventArgs e)
        {
            var i = At(e.GetPosition(this));
            if (i != _hover)
            {
                _hover = i;
                InvalidateVisual();
            }
        }

        protected override void OnMouseLeave(MouseEventArgs e)
        {
            _hover = -1;
            InvalidateVisual();
        }

        protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
        {
            var i = At(e.GetPosition(this));
            if (i < 0)
            {
                return;
            }
            Selected = _selected == i ? -1 : i;
        }
    }
}

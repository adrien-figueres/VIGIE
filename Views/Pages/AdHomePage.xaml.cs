using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using Vigie.Core;
using Vigie.Core.Ad;
using Vigie.Visual;
using static Vigie.Views.Pages.PanelKit;

namespace Vigie.Views.Pages
{
    /// <summary>
    /// Accueil du mode Serveur AD : l'arborescence vivante du domaine et la fiche de ce qu'on y choisit.
    /// La session vient d'<see cref="AdLink"/>, partagée avec la page Domaine ; la présence des postes d'<see cref="AdPresence"/>,
    /// sondée toutes les quinze secondes tant que la page est à l'écran.
    /// </summary>
    public partial class AdHomePage : UserControl, IPage
    {
        private static readonly TimeSpan Every = TimeSpan.FromSeconds(15);

        private AdOrg _org;
        private TreeItem _pick;
        private CancellationTokenSource _sweep;
        private DateTime? _swept;
        private bool _tried, _busy;
        private readonly DispatcherTimer _clock = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };

        public AdHomePage()
        {
            InitializeComponent();
            Tree.Picked += it =>
            {
                _pick = it;
                ShowDetail();
            };
            _clock.Tick += (s, e) => SweepText.Text = _swept == null ? "Sondage des postes…" : "Présence lue il y a " + Math.Max(0, (int)(DateTime.Now - _swept.Value).TotalSeconds) + " s";
        }

        public void OnEnter()
        {
            AdLink.Changed -= OnDirectory;
            AdLink.Changed += OnDirectory;
            AdPresence.Updated -= OnPresence;
            AdPresence.Updated += OnPresence;
            _clock.Start();
            Render();
            // Sur un contrôleur ou un poste du domaine, la connexion se fait seule avec la session Windows, une fois.
            if (AdLink.Session == null && !_tried && AdLink.OnDomain)
            {
                _tried = true;
                _ = Connect();
            }
            StartSweep();
        }

        public void OnLeave()
        {
            SetFull(false);
            AdLink.Changed -= OnDirectory;
            AdPresence.Updated -= OnPresence;
            _clock.Stop();
            _sweep?.Cancel();
            _sweep = null;
        }

        // ---------- Connexion ----------

        private void OnConnectLocal(object s, RoutedEventArgs e) => _ = Connect();
        private void OnConnectOther(object s, RoutedEventArgs e) => Nav.Go("domain");

        private async Task Connect()
        {
            if (_busy)
            {
                return;
            }
            _busy = true;
            LocalBtn.IsEnabled = false;
            Say("Connexion au domaine…", false);
            try
            {
                await AdLink.Connect(null, null, null);
            }
            catch (Exception ex)
            {
                Say(ex is InvalidOperationException && ex.InnerException != null ? ex.Message : AdSession.Explain(ex), true);
            }
            finally
            {
                _busy = false;
                LocalBtn.IsEnabled = true;
            }
        }

        private void Say(string text, bool problem)
        {
            ConnectStatus.Text = text;
            ConnectStatus.SetResourceReference(TextBlock.ForegroundProperty, problem ? "B.Warn" : "B.Dim");
            ConnectStatus.Visibility = Visibility.Visible;
        }

        private async void OnRefresh(object s, RoutedEventArgs e)
        {
            if (AdLink.Session == null || _busy)
            {
                return;
            }
            _busy = true;
            RefreshBtn.IsEnabled = false;
            try
            {
                await AdLink.Reload();
                StartSweep();
            }
            catch (Exception ex)
            {
                Toast.Show(AdSession.Explain(ex), ToastKind.Error);
            }
            finally
            {
                _busy = false;
                RefreshBtn.IsEnabled = true;
            }
        }

        // ---------- Présence en direct ----------

        private void StartSweep()
        {
            _sweep?.Cancel();
            if (AdLink.Session == null || !_clock.IsEnabled)
            {
                return;
            }
            _sweep = new CancellationTokenSource();
            _ = SweepLoop(_sweep.Token);
        }

        private async Task SweepLoop(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested && AdLink.Session != null)
            {
                var hosts = Hosts();
                try
                {
                    await AdPresence.Sweep(hosts, ct);
                    if (ct.IsCancellationRequested)
                    {
                        return;
                    }
                    _swept = DateTime.Now;
                    await Task.Delay(Every, ct);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }
        }

        private List<string> Hosts()
        {
            var d = AdLink.Session?.Domain;
            if (d == null)
            {
                return new List<string>();
            }
            return AdLink.Objects.Where(o => o.Kind == AdKind.Computer && !o.Disabled).Select(AdOrg.HostOf)
                .Concat(d.Controllers.Select(c => string.IsNullOrEmpty(c.DnsName) ? c.Name : c.DnsName)).ToList();
        }

        private void OnDirectory()
        {
            Render();
            StartSweep();
        }

        private void OnPresence()
        {
            // Une session ouverte peut déplacer un poste sous son utilisateur : l'organisation se recalcule, c'est peu coûteux.
            Rebuild();
            // Pas sous la main de l'utilisateur : une liste déroulante ouverte se refermerait.
            if (Detail.IsKeyboardFocusWithin || Detail.IsMouseOver)
            {
                return;
            }
            ShowDetail();
        }

        // ---------- Affichage ----------

        private void Render()
        {
            var s = AdLink.Session;
            var on = s != null;
            ConnectCard.Visibility = on ? Visibility.Collapsed : Visibility.Visible;
            Body.Visibility = Toolbar.Visibility = Kpis.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
            if (!on)
            {
                SetFull(false);
                DomainTitle.Text = "Votre domaine";
                DomainSub.Text = "Contrôleurs, forêt, groupes, utilisateurs et leurs postes, avec leur présence en direct.";
                ConnectText.Visibility = Visibility.Visible;
                return;
            }
            var d = s.Domain;
            DomainTitle.Text = d.DnsName;
            DomainSub.Text = (d.NetBios != null ? d.NetBios + " · " : "") + d.Controllers.Count + " contrôleur(s) · connecté à " + d.Server + " avec " + s.Account
                + (s.Truncated ? " · annuaire tronqué à 50 000 objets" : "");
            Rebuild();
            ShowDetail();
        }

        private void Rebuild()
        {
            var s = AdLink.Session;
            if (s == null)
            {
                return;
            }
            _org = AdOrg.Build(s.Domain, AdLink.Objects, DisabledBox.IsChecked == true, pc => AdPresence.Get(AdOrg.HostOf(pc))?.Session);
            Tree.OnlineOnly = OnlineBox.IsChecked == true;
            Tree.Show(s.Domain, _org);
            if (_pick != null)
            {
                _pick = Tree.Find(_pick.Obj?.Dn) ?? (_pick.Obj == null ? _pick : null);
            }

            var hosts = _org.Computers.Select(AdOrg.HostOf).ToList();
            KpiOnline.Text = AdPresence.OnlineCount(hosts).ToString();
            KpiPcs.Text = " / " + hosts.Count;
            KpiUsers.Text = _org.Users.Count.ToString();
            KpiGroups.Text = _org.Groups.Count(g => g.Group != null).ToString();
            KpiWatch.Text = (_org.Users.Count(u => u.Locked) + _org.Orphans.Count).ToString();
        }

        private void OnOptions(object s, RoutedEventArgs e) => Rebuild();

        private void OnSearch(object s, TextChangedEventArgs e)
        {
            SearchHint.Visibility = SearchBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            Tree.SetFilter(SearchBox.Text);
        }

        private void OnSearchKey(object s, KeyEventArgs e)
        {
            if (e.Key == Key.Escape)
            {
                SearchBox.Clear();
                e.Handled = true;
                return;
            }
            if (e.Key != Key.Enter)
            {
                return;
            }
            var hit = Tree.FirstMatch();
            if (hit == null)
            {
                Toast.Show("Rien ne correspond à « " + SearchBox.Text.Trim() + " ».", ToastKind.Info);
                return;
            }
            Tree.Reveal(hit);
            _pick = hit;
            ShowDetail();
            e.Handled = true;
        }

        private void OnCollapseAll(object s, RoutedEventArgs e) => Tree.ExpandAll(false);
        private void OnExpandAll(object s, RoutedEventArgs e) => Tree.ExpandAll(true);
        private void OnZoomIn(object s, RoutedEventArgs e) => Tree.Zoom(1.2);
        private void OnZoomOut(object s, RoutedEventArgs e) => Tree.Zoom(1 / 1.2);
        private void OnFit(object s, RoutedEventArgs e) => Tree.Fit();

        // ---------- Plein écran ----------

        private Window _full;
        private bool _ficheInFull;

        private void OnFullScreen(object s, RoutedEventArgs e) => SetFull(_full == null);

        private void OnPageKey(object s, KeyEventArgs e)
        {
            if (e.Key != Key.F11 || Body.Visibility != Visibility.Visible)
            {
                return;
            }
            SetFull(true);
            e.Handled = true;
        }

        private void OnFiche(object s, RoutedEventArgs e)
        {
            _ficheInFull = !_ficheInFull;
            ShowFiche(_ficheInFull);
        }

        private void ShowFiche(bool on)
        {
            DetailCard.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
            GapCol.Width = new GridLength(on ? 12 : 0);
            DetailCol.Width = new GridLength(on ? 340 : 0);
            FicheBtn.ToolTip = on ? "Masquer la fiche" : "Afficher la fiche";
        }

        /// <summary>
        /// Plein écran du schéma : la barre d'outils et l'arbre passent dans une fenêtre sans bordure qui couvre le moniteur de Vigie,
        /// fiche repliée par défaut. Ils reviennent à leur place à la sortie : bouton, Échap, F11, Alt+F4, ou en quittant la page.
        /// </summary>
        private void SetFull(bool on)
        {
            if (on == (_full != null))
            {
                return;
            }
            if (on)
            {
                var owner = Window.GetWindow(this);
                if (owner == null || AdLink.Session == null)
                {
                    return;
                }
                Root.Children.Remove(Toolbar);
                Root.Children.Remove(Body);
                var host = new Grid { Margin = new Thickness(22, 14, 22, 22) };
                host.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                host.RowDefinitions.Add(new RowDefinition());
                Grid.SetRow(Toolbar, 0);
                Grid.SetRow(Body, 1);
                Toolbar.Margin = new Thickness(0, 0, 0, 10);
                host.Children.Add(Toolbar);
                host.Children.Add(Body);

                var w = new Window
                {
                    Title = "Vigie · " + (AdLink.Session.Domain?.DnsName ?? "Domaine"),
                    WindowStyle = WindowStyle.None,
                    ResizeMode = ResizeMode.NoResize,
                    ShowInTaskbar = false,
                    Owner = owner,
                    WindowStartupLocation = WindowStartupLocation.Manual,
                    Content = host,
                    Icon = owner.Icon,
                };
                w.SetResourceReference(BackgroundProperty, "B.Bg");
                w.SetResourceReference(ForegroundProperty, "B.Text");
                var area = MonitorOf(owner);
                w.Left = area.Left;
                w.Top = area.Top;
                w.Width = area.Width;
                w.Height = area.Height;
                w.KeyDown += (s, e) =>
                {
                    // Échap dans une recherche remplie est d'abord pris par la zone de recherche, qui se vide.
                    if (e.Key != Key.Escape && e.Key != Key.F11)
                    {
                        return;
                    }
                    SetFull(false);
                    e.Handled = true;
                };
                w.Closing += (s, e) =>
                {
                    if (_full != w)
                    {
                        return;
                    }
                    e.Cancel = true; // Alt+F4 : l'arbre revient d'abord dans la page
                    Dispatcher.BeginInvoke(new Action(() => SetFull(false)));
                };
                _full = w;
                FullBtn.Content = "";
                FullBtn.ToolTip = "Quitter le plein écran (Échap)";
                FicheBtn.Visibility = Visibility.Visible;
                ShowFiche(_ficheInFull);
                w.Show();
                w.Activate();
                w.Dispatcher.BeginInvoke(new Action(Tree.Fit), DispatcherPriority.Loaded);
            }
            else
            {
                var w = _full;
                _full = null;
                ((Grid)w.Content).Children.Clear();
                w.Content = null;
                Toolbar.Margin = new Thickness(0, 14, 0, 10);
                Grid.SetRow(Toolbar, 1);
                Grid.SetRow(Body, 2);
                Root.Children.Insert(1, Toolbar); // devant la carte de connexion, comme dans le XAML
                Root.Children.Insert(2, Body);
                FullBtn.Content = "";
                FullBtn.ToolTip = "Plein écran (F11)";
                FicheBtn.Visibility = Visibility.Collapsed;
                ShowFiche(true);
                w.Owner?.Activate();
                w.Close();
                Dispatcher.BeginInvoke(new Action(Tree.Fit), DispatcherPriority.Loaded);
            }
        }

        /// <summary>Le moniteur qui porte la fenêtre de Vigie, en unités WPF.</summary>
        private static Rect MonitorOf(Window owner)
        {
            var hwnd = new System.Windows.Interop.WindowInteropHelper(owner).Handle;
            var b = System.Windows.Forms.Screen.FromHandle(hwnd).Bounds;
            var m = PresentationSource.FromVisual(owner)?.CompositionTarget?.TransformFromDevice ?? Matrix.Identity;
            return new Rect(m.Transform(new Point(b.Left, b.Top)), m.Transform(new Point(b.Right, b.Bottom)));
        }

        // ---------- Fiche ----------

        private void ShowDetail()
        {
            Detail.Children.Clear();
            if (AdLink.Session == null || _org == null)
            {
                return;
            }
            var it = _pick;
            if (it == null)
            {
                ShowOverview();
                return;
            }
            switch (it.Kind)
            {
                case TreeKind.Server:
                    ShowServer(it);
                    break;
                case TreeKind.Forest:
                    ShowOverview();
                    break;
                case TreeKind.Group:
                    ShowGroup(it);
                    break;
                case TreeKind.User:
                    ShowUser(it.Obj);
                    break;
                case TreeKind.Pc:
                    ShowPc(it.Pc);
                    break;
            }
        }

        private void ShowOverview()
        {
            var d = AdLink.Session.Domain;
            Detail.Children.Add(Badge("", "B.Accent"));
            Detail.Children.Add(Head(d.DnsName));
            Detail.Children.Add(Note("Choisissez une carte de l'arbre : un contrôleur, un groupe, une personne ou un poste."));
            Section("DOMAINE");
            Detail.Children.Add(Row("NetBIOS", d.NetBios ?? "—"));
            Detail.Children.Add(Row("Forêt", d.Forest ?? d.DnsName));
            Detail.Children.Add(Row("Niveau", "Domaine " + AdText.Level(d.DomainLevel) + " · forêt " + AdText.Level(d.ForestLevel)));
            if (d.Created.HasValue)
            {
                Detail.Children.Add(Row("Créé le", AdText.Date(d.Created.Value, "d MMMM yyyy")));
            }
            Section("RÔLES FSMO");
            Detail.Children.Add(Row("PDC", d.PdcOwner ?? "—"));
            Detail.Children.Add(Row("RID", d.RidOwner ?? "—"));
            Detail.Children.Add(Row("Schéma", d.SchemaOwner ?? "—"));
            Section("MOTS DE PASSE");
            Detail.Children.Add(Row("Longueur min.", d.MinPasswordLength + " caractères" + (d.Complexity ? ", complexes" : "")));
            Detail.Children.Add(Row("Verrouillage", d.LockoutThreshold == 0 ? "jamais" : "après " + d.LockoutThreshold + " essais"));

            var hosts = _org.Computers.Select(AdOrg.HostOf).ToList();
            Section("EN CE MOMENT");
            Detail.Children.Add(Row("Postes", AdPresence.OnlineCount(hosts) + " en ligne sur " + hosts.Count));
            var locked = _org.Users.Where(u => u.Locked).ToList();
            Detail.Children.Add(Row("Verrouillés", locked.Count == 0 ? "aucun compte" : string.Join(", ", locked.Take(6).Select(u => u.Sam)) + (locked.Count > 6 ? "…" : "")));
            Detail.Children.Add(Row("Sans utilisateur", _org.Orphans.Count + " poste(s)"));
            if (_org.Orphans.Count > 0)
            {
                Detail.Children.Add(Note("Un poste se range sous une personne par son attribut « géré par », sa session ouverte ou son nom. Choisissez-en un pour l'attribuer.", top: 8));
            }
            Detail.Children.Add(Knob("Gérer le domaine (comptes, GPO, scripts)", (s, e) => Nav.Go("domain"), "Btn", 14));
        }

        private void ShowServer(TreeItem it)
        {
            var dc = it.Dc;
            var d = AdLink.Session.Domain;
            var p = AdPresence.Get(it.Host);
            Detail.Children.Add(Badge("", "B.Accent2"));
            Detail.Children.Add(Head(dc.Name));
            Detail.Children.Add(StateLine(p));
            Section("CONTRÔLEUR");
            Detail.Children.Add(Row("Nom DNS", dc.DnsName ?? "—"));
            Detail.Children.Add(Row("Adresses", p?.Ip ?? dc.Addresses ?? "—"));
            Detail.Children.Add(Row("Site", string.IsNullOrEmpty(dc.Site) ? "—" : dc.Site));
            Detail.Children.Add(Row("Système", dc.Os ?? "—"));
            Detail.Children.Add(Row("Catalogue", dc.GlobalCatalog ? "catalogue global" : "non"));
            if (dc.ReadOnly)
            {
                Detail.Children.Add(Row("Type", "lecture seule (RODC)"));
            }
            var roles = new List<string>();
            if (Same(d.PdcOwner, dc.Name))
            {
                roles.Add("PDC");
            }
            if (Same(d.RidOwner, dc.Name))
            {
                roles.Add("RID");
            }
            if (Same(d.InfraOwner, dc.Name))
            {
                roles.Add("Infrastructure");
            }
            if (Same(d.SchemaOwner, dc.Name))
            {
                roles.Add("Schéma");
            }
            if (Same(d.NamingOwner, dc.Name))
            {
                roles.Add("Attribution des noms");
            }
            Detail.Children.Add(Row("Rôles FSMO", roles.Count == 0 ? "aucun" : string.Join(", ", roles)));
            Detail.Children.Add(Buttons(Knob("Bureau à distance", (s, e) => Rdp(it.Host)), Knob("Sonder", async (s, e) => await Probe(it.Host))));
        }

        private void ShowGroup(TreeItem it)
        {
            if (it.Group == null)
            {
                Detail.Children.Add(Badge("", "B.Warn"));
                Detail.Children.Add(Head("Postes sans utilisateur"));
                Detail.Children.Add(Note(_org.Orphans.Count + " poste(s) que rien ne relie à une personne : ni « géré par », ni session ouverte, ni identifiant dans le nom."));
                Section("POSTES");
                foreach (var pc in _org.Orphans)
                {
                    Detail.Children.Add(PcLine(pc));
                }
                return;
            }
            var g = it.Group;
            Detail.Children.Add(Badge("", g.BuiltIn ? "B.Dim" : "B.Accent"));
            Detail.Children.Add(Head(g.Title));
            Detail.Children.Add(Note(g.Group != null ? g.Group.KindText + " · " + g.Group.Location : "Comptes qui n'appartiennent qu'au groupe principal du domaine."));
            if (!string.IsNullOrEmpty(g.Group?.Description))
            {
                Detail.Children.Add(Note(g.Group.Description, "T.Body", 8));
            }
            var pcs = g.Users.SelectMany(u => _org.Pcs(u)).ToList();
            Section("EN CHIFFRES");
            Detail.Children.Add(Row("Membres", g.Users.Count + " utilisateur(s) montré(s)" + (g.Group != null && g.Group.Members > g.Users.Count ? " sur " + g.Group.Members + " membres" : "")));
            Detail.Children.Add(Row("Postes", AdPresence.OnlineCount(pcs.Select(p => p.Host)) + " en ligne sur " + pcs.Count));
            Section("MEMBRES");
            foreach (var u in g.Users.Take(60))
            {
                Detail.Children.Add(UserLine(u));
            }
            if (g.Users.Count > 60)
            {
                Detail.Children.Add(Note("… et " + (g.Users.Count - 60) + " autres."));
            }
            Detail.Children.Add(Buttons(Knob(it.Collapsed ? "Déplier" : "Replier", (s, e) => Tree.Toggle(it)),
                Knob("Ouvrir dans Domaine", (s, e) => Open(g.Group?.Dn))));
        }

        private void ShowUser(AdObject u)
        {
            var pcs = _org.Pcs(u);
            Detail.Children.Add(Avatar(u));
            Detail.Children.Add(Head(u.DisplayName ?? u.Name));
            Detail.Children.Add(Note((u.Upn ?? u.Sam) + (u.Disabled ? " · désactivé" : u.Locked ? " · verrouillé" : " · actif")));
            Section("COMPTE");
            Detail.Children.Add(Row("Identifiant", u.Sam ?? "—"));
            if (!string.IsNullOrEmpty(u.Mail))
            {
                Detail.Children.Add(Row("Courriel", u.Mail));
            }
            Detail.Children.Add(Row("Connexion", u.LastLogon.HasValue ? AdText.Date(u.LastLogon.Value, "d MMM yyyy à HH:mm") : "jamais"));
            Detail.Children.Add(Row("Mot de passe", u.PasswordNeverExpires ? "n'expire jamais" : u.PasswordSet.HasValue ? "changé le " + AdText.Date(u.PasswordSet.Value, "d MMM yyyy") : "à définir"));
            Detail.Children.Add(Row("Emplacement", u.Location));
            Section("GROUPES");
            Detail.Children.Add(Chips(u.MemberOf.Select(AdNames.Leaf).OrderBy(x => x)));
            Section("POSTES");
            if (pcs.Count == 0)
            {
                Detail.Children.Add(Note("Aucun poste relié pour l'instant. Choisissez un poste dans l'arbre pour le lui attribuer."));
            }
            foreach (var pc in pcs)
            {
                Detail.Children.Add(PcLine(pc));
            }
            var actions = new List<Button> { Knob("Ouvrir dans Domaine", (s, e) => Open(u.Dn)) };
            if (u.Locked)
            {
                actions.Insert(0, Knob("Déverrouiller", async (s, e) => await Write(() => AdLink.Session.Unlock(u)), "Btn.Primary"));
            }
            Detail.Children.Add(Buttons(actions.ToArray()));
        }

        private void ShowPc(OrgPc pc)
        {
            var o = pc.Pc;
            var p = AdPresence.Get(pc.Host);
            _org.OwnerOf.TryGetValue(o.Dn, out var owner);
            Detail.Children.Add(Badge("", p?.State == Reach.Online ? "B.Good" : "B.Dim"));
            Detail.Children.Add(Head(o.Name));
            Detail.Children.Add(StateLine(p));
            Section("POSTE");
            Detail.Children.Add(Row("Adresse IP", p?.Ip ?? "inconnue"));
            Detail.Children.Add(Row("Nom DNS", o.DnsHost ?? "—"));
            Detail.Children.Add(Row("Système", o.Os ?? "—"));
            if (p?.Session != null)
            {
                Detail.Children.Add(Row("Session", p.Session));
            }
            if (p?.LastSeen != null && p.State != Reach.Online)
            {
                Detail.Children.Add(Row("Vu en ligne", AdText.Date(p.LastSeen.Value, "HH:mm:ss")));
            }
            if (p?.Via != null)
            {
                Detail.Children.Add(Row("Sondé par", p.Via));
            }
            Detail.Children.Add(Row("Emplacement", o.Location));

            Section("UTILISATEUR");
            Detail.Children.Add(owner != null ? (UIElement)UserLine(owner) : Note("Personne pour l'instant."));
            if (owner != null)
            {
                Detail.Children.Add(Note("Rangé ici : " + pc.LinkText + ".", top: 2));
            }

            // Attribution : écrit l'attribut « géré par » du poste, avec un utilisateur choisi dans l'annuaire lu.
            var pick = new ComboBox { DisplayMemberPath = "Name", Margin = new Thickness(0, 8, 0, 0), ToolTip = "Utilisateur à qui attribuer ce poste (attribut « géré par »)" };
            pick.ItemsSource = _org.Users;
            pick.SelectedItem = owner;
            Detail.Children.Add(pick);
            var assign = Knob("Attribuer", async (s, e) =>
            {
                if (!(pick.SelectedItem is AdObject user))
                {
                    Toast.Show("Choisissez un utilisateur.", ToastKind.Warn);
                    return;
                }
                await Write(() => AdLink.Session.SetOwner(o, user));
            }, "Btn.Primary");
            var buttons = new List<Button> { assign };
            if (!string.IsNullOrEmpty(o.ManagedBy))
            {
                buttons.Add(Knob("Retirer", async (s, e) => await Write(() => AdLink.Session.SetOwner(o, null))));
            }
            Detail.Children.Add(Buttons(buttons.ToArray()));

            Section("ACTIONS");
            Detail.Children.Add(Buttons(Knob("Bureau à distance", (s, e) => Rdp(pc.Host)), Knob("Sonder", async (s, e) => await Probe(pc.Host))));
            Detail.Children.Add(Buttons(Knob("Copier l'IP", (s, e) => Copy(p?.Ip)), Knob("Ouvrir dans Domaine", (s, e) => Open(o.Dn))));
        }

        // ---------- Actions ----------

        private async Task Write(Func<Task> change)
        {
            if (AdLink.Session == null)
            {
                return;
            }
            try
            {
                await change();
                await AdLink.Reload();
                Toast.Show("Enregistré dans l'annuaire.", ToastKind.Success);
            }
            catch (Exception ex)
            {
                Toast.Show(ex is InvalidOperationException ? ex.Message : AdSession.Explain(ex), ToastKind.Error);
            }
        }

        private async Task Probe(string host)
        {
            await AdPresence.Sweep(new[] { host }, CancellationToken.None);
            ShowDetail();
        }

        /// <summary>Bureau à distance par mstsc. Le nom vient de l'annuaire : il ne passe que s'il est un nom DNS ou une IPv4.</summary>
        private static void Rdp(string host)
        {
            if (!(AdNames.IsDnsName(host) || IPAddress.TryParse(host, out var ip) && ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork))
            {
                Toast.Show("Nom de poste inutilisable pour le Bureau à distance.", ToastKind.Warn);
                return;
            }
            var mstsc = Sh.System32("mstsc.exe");
            if (!File.Exists(mstsc))
            {
                Toast.Show("Client Bureau à distance absent de Windows.", ToastKind.Warn);
                return;
            }
            try
            {
                Process.Start(new ProcessStartInfo(mstsc, "/v:" + host) { UseShellExecute = false });
                Journal.Note("Bureau à distance vers " + host, "mstsc /v:" + host);
            }
            catch (System.ComponentModel.Win32Exception ex)
            {
                Toast.Show(ex.Message, ToastKind.Error);
            }
        }

        private static void Copy(string text)
        {
            if (string.IsNullOrEmpty(text))
            {
                Toast.Show("Adresse encore inconnue.", ToastKind.Info);
                return;
            }
            Clipboard.SetText(text);
            Toast.Show(text + " copiée.", ToastKind.Success);
        }

        private static void Open(string dn)
        {
            if (dn == null)
            {
                Nav.Go("domain");
                return;
            }
            DomainPage.PendingDn = dn;
            Nav.Go("domain");
        }

        private static bool Same(string owner, string name) => !string.IsNullOrEmpty(owner) && owner.IndexOf(name, StringComparison.OrdinalIgnoreCase) >= 0;

        // ---------- Briques de la fiche ----------

        private void Section(string title) => Detail.Children.Add(new TextBlock { Text = title, Style = PanelKit.Style("T.Label"), Margin = new Thickness(0, 16, 0, 2) });

        private static Border Badge(string glyph, string brush)
        {
            var b = new Border { Width = 46, Height = 46, CornerRadius = new CornerRadius(13), HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 0, 0, 10) };
            b.SetResourceReference(Border.BackgroundProperty, "B.PanelHi");
            var t = new TextBlock { Text = glyph, Style = PanelKit.Style("T.Icon"), FontSize = 20, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            t.SetResourceReference(TextBlock.ForegroundProperty, brush);
            b.Child = t;
            return b;
        }

        private static Border Avatar(AdObject u)
        {
            var b = new Border { Width = 50, Height = 50, CornerRadius = new CornerRadius(25), HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 0, 0, 10) };
            b.SetResourceReference(Border.BackgroundProperty, "B.Gradient");
            b.Child = new TextBlock { Text = Initials(u.DisplayName ?? u.Name), FontSize = 17, FontWeight = FontWeights.SemiBold, Foreground = Brushes.White, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            return b;
        }

        private static UIElement StateLine(Presence p)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 4, 0, 0) };
            var dot = new Ellipse { Width = 9, Height = 9, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) };
            dot.SetResourceReference(Shape.FillProperty, p?.State == Reach.Online ? "B.Good" : p?.State == Reach.Offline ? "B.Bad" : "B.Dim");
            row.Children.Add(dot);
            var since = p?.Since != null && p.State != Reach.Unknown ? " depuis " + AdText.Date(p.Since.Value, "HH:mm") : "";
            row.Children.Add(new TextBlock { Text = (p?.StateText ?? "Pas encore sondé") + since, Style = PanelKit.Style("T.Body"), VerticalAlignment = VerticalAlignment.Center });
            return row;
        }

        private UIElement PcLine(OrgPc pc)
        {
            var p = AdPresence.Get(pc.Host);
            var b = new Button { Style = PanelKit.Style("Btn.Ghost"), Padding = new Thickness(6, 5, 6, 5), HorizontalContentAlignment = HorizontalAlignment.Stretch, Margin = new Thickness(-6, 2, 0, 0) };
            var g = new DockPanel();
            var dot = new Ellipse { Width = 8, Height = 8, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 9, 0) };
            dot.SetResourceReference(Shape.FillProperty, p?.State == Reach.Online ? "B.Good" : p?.State == Reach.Offline ? "B.Bad" : "B.Dim");
            DockPanel.SetDock(dot, Dock.Left);
            var ip = new TextBlock { Text = p?.Ip ?? "…", Style = PanelKit.Style("T.Mono"), FontSize = 11.5, VerticalAlignment = VerticalAlignment.Center };
            ip.SetResourceReference(TextBlock.ForegroundProperty, "B.Accent");
            DockPanel.SetDock(ip, Dock.Right);
            g.Children.Add(dot);
            g.Children.Add(ip);
            g.Children.Add(new TextBlock { Text = pc.Pc.Name, Style = PanelKit.Style("T.Body"), FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center });
            b.Content = g;
            b.ToolTip = (p?.StateText ?? "Pas encore sondé") + "\n" + pc.LinkText;
            b.Click += (s, e) =>
            {
                var it = Tree.Find(pc.Pc.Dn);
                if (it != null)
                {
                    Tree.Reveal(it);
                    _pick = it;
                }
                else
                {
                    _pick = new TreeItem { Kind = TreeKind.Pc, Pc = pc, Obj = pc.Pc, Host = pc.Host };
                }
                ShowDetail();
            };
            return b;
        }

        private UIElement UserLine(AdObject u)
        {
            var b = new Button { Style = PanelKit.Style("Btn.Ghost"), Padding = new Thickness(6, 5, 6, 5), HorizontalContentAlignment = HorizontalAlignment.Stretch, Margin = new Thickness(-6, 2, 0, 0) };
            var g = new DockPanel();
            var initials = new Border { Width = 26, Height = 26, CornerRadius = new CornerRadius(13), Margin = new Thickness(0, 0, 9, 0) };
            initials.SetResourceReference(Border.BackgroundProperty, "B.AccentSoft");
            var t = new TextBlock { Text = Initials(u.DisplayName ?? u.Name), FontSize = 10.5, FontWeight = FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            t.SetResourceReference(TextBlock.ForegroundProperty, "B.Accent");
            initials.Child = t;
            DockPanel.SetDock(initials, Dock.Left);
            g.Children.Add(initials);
            var online = _org.Pcs(u).Count(p => AdPresence.Get(p.Host)?.State == Reach.Online);
            var right = new TextBlock { Text = online > 0 ? online + " en ligne" : "", Style = PanelKit.Style("T.Sub"), FontSize = 11, VerticalAlignment = VerticalAlignment.Center };
            right.SetResourceReference(TextBlock.ForegroundProperty, "B.Good");
            DockPanel.SetDock(right, Dock.Right);
            g.Children.Add(right);
            var texts = new StackPanel();
            texts.Children.Add(new TextBlock { Text = u.DisplayName ?? u.Name, Style = PanelKit.Style("T.Body"), FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });
            texts.Children.Add(new TextBlock { Text = u.Sam, Style = PanelKit.Style("T.Sub"), FontSize = 11 });
            g.Children.Add(texts);
            b.Content = g;
            b.Click += (s, e) =>
            {
                var it = Tree.Find(u.Dn);
                if (it != null)
                {
                    Tree.Reveal(it);
                    _pick = it;
                }
                else
                {
                    _pick = new TreeItem { Kind = TreeKind.User, Obj = u };
                }
                ShowDetail();
            };
            return b;
        }

        private static WrapPanel Chips(IEnumerable<string> names)
        {
            var w = new WrapPanel { Margin = new Thickness(0, 4, 0, 0) };
            var any = false;
            foreach (var n in names)
            {
                any = true;
                var chip = new Border { Style = PanelKit.Style("Chip"), Margin = new Thickness(0, 0, 6, 6), Child = new TextBlock { Text = n, FontSize = 11.5 } };
                w.Children.Add(chip);
            }
            if (!any)
            {
                w.Children.Add(new TextBlock { Text = "Groupe principal seulement (Utilisateurs du domaine).", Style = PanelKit.Style("T.Sub") });
            }
            return w;
        }

        private static string Initials(string name)
        {
            var parts = (name ?? "?").Split(new[] { ' ', '.', '-', '_' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0)
            {
                return "?";
            }
            return (parts.Length == 1 ? parts[0].Substring(0, Math.Min(2, parts[0].Length)) : "" + parts[0][0] + parts[parts.Length - 1][0]).ToUpperInvariant();
        }
    }
}

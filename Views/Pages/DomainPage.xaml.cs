using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.NetworkInformation;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using Vigie.Core;
using Vigie.Core.Ad;
using static Vigie.Views.Pages.PanelKit;

namespace Vigie.Views.Pages
{
    /// <summary>
    /// Module Domaine (mode Serveur AD) : vue d'ensemble dessinée, annuaire complet, stratégies de groupe et scripts déployés.
    /// Toute la logique Active Directory vit dans Core/Ad ; la page ne fait qu'afficher, demander confirmation et relire.
    /// </summary>
    public partial class DomainPage : UserControl, IPage
    {
        // Au-delà, un compte qui ne s'est pas connecté est signalé comme inactif.
        private static readonly TimeSpan Inactive = TimeSpan.FromDays(90);
        // Une fois encodé en UTF-16 puis en base64, le script grossit d'environ 2,7 fois.
        private const int MaxRunnable = 11500;

        private AdSession _session;
        private List<AdObject> _objects = new List<AdObject>();
        private string _container;
        private AdObject _selected;
        private bool _triedLocal, _busy;
        private int _seen = -1;

        /// <summary>Objet à montrer dans l'annuaire à la prochaine ouverture (venu de l'arborescence de l'accueil).</summary>
        public static string PendingDn;

        public DomainPage()
        {
            InitializeComponent();
            TemplateBox.ItemsSource = DeployScripts.All;
            TemplateBox.SelectedIndex = 0;
            Map.UnitPicked += OpenUnit;
        }

        public void OnEnter()
        {
            // La session est partagée avec l'accueil : on reprend la sienne, ou ce qu'il a relu depuis.
            if (AdLink.Session != null && (AdLink.Session != _session || AdLink.Version != _seen))
            {
                _ = Adopt();
                return;
            }
            if (_session != null)
            {
                RevealPending();
                return;
            }
            // Sur un poste ou un serveur du domaine, la connexion se fait seule avec la session Windows, une fois.
            if (_triedLocal)
            {
                return;
            }
            _triedLocal = true;
            if (!string.IsNullOrEmpty(IPGlobalProperties.GetIPGlobalProperties().DomainName))
            {
                _ = Connect(null, null, null);
            }
        }

        public void OnLeave() { }

        // ---------- Connexion ----------

        private void OnConnectLocal(object s, RoutedEventArgs e) => _ = Connect(null, null, null);

        private void OnConnect(object s, RoutedEventArgs e)
        {
            var password = PasswordInput.Password;
            PasswordInput.Clear();
            _ = Connect(ServerBox.Text, UserBox.Text, password);
        }

        private void OnOther(object s, RoutedEventArgs e)
        {
            AdLink.Clear();
            _session = null;
            Tabs.Visibility = OtherBtn.Visibility = RefreshBtn.Visibility = Visibility.Collapsed;
            ConnectPanel.Visibility = Visibility.Visible;
            ConnectStatus.Visibility = Visibility.Collapsed;
        }

        private async Task Connect(string server, string user, string password)
        {
            if (_busy)
            {
                return;
            }
            _busy = true;
            ConnectBtn.IsEnabled = LocalBtn.IsEnabled = false;
            Say("Connexion au domaine…", false);
            try
            {
                await AdLink.Connect(server, user, password);
                await Adopt();
            }
            catch (Exception ex)
            {
                Say(Explain(ex), true);
            }
            finally
            {
                _busy = false;
                ConnectBtn.IsEnabled = LocalBtn.IsEnabled = true;
            }
        }

        private static string Explain(Exception ex) => ex is InvalidOperationException && ex.InnerException != null ? ex.Message : AdSession.Explain(ex);

        private void Say(string text, bool problem)
        {
            ConnectStatus.Text = text;
            ConnectStatus.SetResourceReference(TextBlock.ForegroundProperty, problem ? "B.Warn" : "B.Dim");
            ConnectStatus.Visibility = Visibility.Visible;
        }

        private async void OnRefresh(object s, RoutedEventArgs e)
        {
            if (_session == null || _busy)
            {
                return;
            }
            _busy = true;
            RefreshBtn.IsEnabled = false;
            try
            {
                await Reload();
            }
            catch (Exception ex)
            {
                Toast.Show(Explain(ex), ToastKind.Error);
            }
            finally
            {
                _busy = false;
                RefreshBtn.IsEnabled = true;
            }
        }

        /// <summary>Relit tout l'annuaire puis remet la sélection : après chaque écriture, l'écran montre l'état réel.</summary>
        private async Task Reload()
        {
            _objects = await _session.Objects();
            AdLink.Publish(_session, _objects);
            _seen = AdLink.Version;
            await Render();
        }

        /// <summary>Reprend la session et l'annuaire partagés, déjà lus par l'accueil ou par une connexion.</summary>
        private async Task Adopt()
        {
            _session = AdLink.Session;
            _objects = AdLink.Objects.ToList();
            _seen = AdLink.Version;
            ConnectPanel.Visibility = Visibility.Collapsed;
            Tabs.Visibility = OtherBtn.Visibility = RefreshBtn.Visibility = Visibility.Visible;
            await Render();
            RevealPending();
        }

        /// <summary>Ouvre dans l'annuaire l'objet choisi depuis l'arborescence de l'accueil.</summary>
        private void RevealPending()
        {
            var dn = PendingDn;
            PendingDn = null;
            var o = dn == null ? null : _objects.FirstOrDefault(x => string.Equals(x.Dn, dn, StringComparison.OrdinalIgnoreCase));
            if (o == null)
            {
                return;
            }
            if (o.Kind == AdKind.Unit || o.Kind == AdKind.Container)
            {
                OpenUnit(o.Dn);
                return;
            }
            SearchBox.Text = "";
            OpenUnit(o.Parent);
            _selected = o;
            ObjectGrid.SelectedItem = o;
            if (ObjectGrid.SelectedItem != null)
            {
                ObjectGrid.ScrollIntoView(o);
            }
            ShowDetail();
        }

        private async Task Render()
        {
            var keep = _selected?.Dn;
            var d = _session.Domain;
            Sub.Text = d.DnsName + (d.NetBios != null ? " (" + d.NetBios + ")" : "") + " · contrôleur " + d.Server + " · " + _session.Account
                + (_session.Truncated ? " · annuaire tronqué à 50 000 objets" : "");
            if (_container == null || !_objects.Any(o => o.Dn == _container))
            {
                _container = d.Dn;
            }

            Map.Show(d, _objects);
            FillFacts();
            BuildTree();
            ApplyFilter();
            FillTargets();
            _selected = keep == null ? null : _objects.FirstOrDefault(o => o.Dn == keep);
            ShowDetail();

            try
            {
                GpoGrid.ItemsSource = await _session.Policies(_objects.Where(o => o.Kind == AdKind.Unit || o.Kind == AdKind.Container));
            }
            catch (Exception ex)
            {
                Toast.Show("Stratégies de groupe illisibles : " + Explain(ex), ToastKind.Warn);
            }
        }

        // ---------- Vue d'ensemble ----------

        private void FillFacts()
        {
            var d = _session.Domain;
            Facts.Children.Clear();

            var dom = Block("Domaine");
            dom.Children.Add(Row("DNS", d.DnsName, 130));
            dom.Children.Add(Row("NetBIOS", d.NetBios ?? "—", 130));
            dom.Children.Add(Row("Forêt", d.Forest, 130));
            dom.Children.Add(Row("Niveau domaine", AdText.Level(d.DomainLevel), 130));
            dom.Children.Add(Row("Niveau forêt", AdText.Level(d.ForestLevel), 130));
            if (d.Created.HasValue)
            {
                dom.Children.Add(Row("Créé le", AdText.Date(d.Created.Value, "d MMMM yyyy"), 130));
            }

            var roles = Block("Rôles FSMO");
            roles.Children.Add(Row("Émulateur PDC", d.PdcOwner ?? "?", 130));
            roles.Children.Add(Row("Maître RID", d.RidOwner ?? "?", 130));
            roles.Children.Add(Row("Infrastructure", d.InfraOwner ?? "?", 130));
            roles.Children.Add(Row("Schéma", d.SchemaOwner ?? "?", 130));
            roles.Children.Add(Row("Noms de domaine", d.NamingOwner ?? "?", 130));

            var pwd = Block("Mots de passe et verrouillage");
            pwd.Children.Add(Row("Longueur min.", d.MinPasswordLength + " caractères", 130));
            pwd.Children.Add(Row("Complexité", d.Complexity ? "exigée" : "non exigée", 130));
            pwd.Children.Add(Row("Historique", d.PasswordHistory + " mot(s) de passe", 130));
            pwd.Children.Add(Row("Durée max.", d.MaxPasswordAge == TimeSpan.Zero ? "illimitée" : (int)d.MaxPasswordAge.TotalDays + " jours", 130));
            pwd.Children.Add(Row("Verrouillage", d.LockoutThreshold == 0 ? "jamais" : "après " + d.LockoutThreshold + " échecs, " + (d.LockoutDuration == TimeSpan.Zero ? "jusqu'à déblocage" : (int)d.LockoutDuration.TotalMinutes + " min"), 130));
            if (d.MinPasswordLength < 12 || !d.Complexity)
            {
                pwd.Children.Add(Card("Mots de passe faibles possibles", "L'ANSSI recommande au moins 12 caractères avec complexité, ou une phrase de passe plus longue.", "B.WarnSoft"));
            }
            if (d.LockoutThreshold == 0)
            {
                pwd.Children.Add(Card("Aucun verrouillage", "Un mot de passe peut être essayé sans limite depuis le réseau.", "B.WarnSoft"));
            }
            if (d.MachineQuota > 0)
            {
                pwd.Children.Add(Card("Tout utilisateur peut joindre " + d.MachineQuota + " poste(s) au domaine", "ms-DS-MachineAccountQuota vaut " + d.MachineQuota + ". À 0, seuls les comptes délégués peuvent le faire.", "B.WarnSoft"));
            }

            var dcs = Block("Contrôleurs de domaine");
            foreach (var c in d.Controllers.OrderBy(c => c.Name))
            {
                dcs.Children.Add(Row(c.Name, string.Join(" · ", new[] { c.Os, "site " + c.Site, c.Addresses, c.GlobalCatalog ? "catalogue global" : null, c.ReadOnly ? "lecture seule" : null }.Where(x => !string.IsNullOrWhiteSpace(x))), 130));
            }
            dcs.Children.Add(Buttons(Knob("Réseau", (s, e) => Nav.Go("network"), "Btn", 0), Knob("Pare-feu", (s, e) => Nav.Go("firewall"), "Btn", 0), Knob("Journaux", (s, e) => Nav.Go("events"), "Btn", 0)));
            dcs.Children.Add(Note("Ces modules lisent la machine où tourne Vigie : sur un contrôleur, c'est sa configuration réseau, son pare-feu et ses journaux.", "T.Label"));

            var sites = Block("Sites et sous-réseaux");
            foreach (var site in d.Sites)
            {
                sites.Children.Add(Row(site.Name, (site.Subnets.Count == 0 ? "aucun sous-réseau" : string.Join(", ", site.Subnets)) + (site.Links.Count > 0 ? "\n" + string.Join("\n", site.Links) : ""), 130));
            }
            if (d.Sites.Any(x => x.Subnets.Count == 0))
            {
                sites.Children.Add(Card("Site sans sous-réseau", "Les postes de ce site ne savent pas à quel contrôleur s'adresser en priorité.", "B.WarnSoft"));
            }

            var trusts = Block("Approbations");
            if (d.Trusts.Count == 0)
            {
                trusts.Children.Add(Note("Aucune approbation avec un autre domaine."));
            }
            foreach (var t in d.Trusts)
            {
                trusts.Children.Add(Row(t.Partner, t.Type + " · " + t.Direction, 130));
            }

            var users = _objects.Where(o => o.Kind == AdKind.User).ToList();
            var watch = Block("Comptes à surveiller");
            watch.Children.Add(Row("Désactivés", users.Count(u => u.Disabled).ToString(), 180));
            watch.Children.Add(Row("Verrouillés", users.Count(u => u.Locked).ToString(), 180));
            watch.Children.Add(Row("Mot de passe sans fin", users.Count(u => u.PasswordNeverExpires && !u.Disabled).ToString(), 180));
            watch.Children.Add(Row("Inactifs depuis 90 jours", users.Count(IsStale).ToString(), 180));
            watch.Children.Add(Knob("Les voir dans l'annuaire", (s, e) =>
            {
                KindBox.SelectedIndex = 5;
                _container = d.Dn;
                DeepBox.IsChecked = true;
                ApplyFilter();
                Tabs.SelectedIndex = 1;
            }));
        }

        private StackPanel Block(string title)
        {
            var body = new StackPanel();
            body.Children.Add(Head(title));
            var frame = new Border { Child = body, Margin = new Thickness(0, 0, 0, 10) };
            frame.SetResourceReference(StyleProperty, "Glass");
            Facts.Children.Add(frame);
            return body;
        }

        private static bool IsStale(AdObject o) => !o.Disabled && (o.LastLogon ?? o.Created ?? DateTime.Now) < DateTime.Now - Inactive;

        private void OpenUnit(string dn)
        {
            _container = dn;
            Tabs.SelectedIndex = 1;
            SelectInTree(Tree.Items, dn);
            ApplyFilter();
        }

        // ---------- Annuaire ----------

        private void BuildTree()
        {
            Tree.Items.Clear();
            var d = _session.Domain;
            var children = _objects.Where(o => o.Kind == AdKind.Unit || o.Kind == AdKind.Container)
                .GroupBy(o => o.Parent, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.OrderBy(o => o.Kind).ThenBy(o => o.Name).ToList(), StringComparer.OrdinalIgnoreCase);
            var root = Node(d.DnsName, d.Dn, "", children);
            root.IsExpanded = true;
            Tree.Items.Add(root);
            SelectInTree(Tree.Items, _container);
        }

        private TreeViewItem Node(string name, string dn, string glyph, Dictionary<string, List<AdObject>> children)
        {
            var header = new StackPanel { Orientation = Orientation.Horizontal };
            var icon = new TextBlock { Text = glyph, Margin = new Thickness(0, 0, 7, 0), VerticalAlignment = VerticalAlignment.Center };
            icon.SetResourceReference(StyleProperty, "T.Icon");
            header.Children.Add(icon);
            header.Children.Add(new TextBlock { Text = name, VerticalAlignment = VerticalAlignment.Center });
            var item = new TreeViewItem { Header = header, Tag = dn };
            if (children.TryGetValue(dn, out var list))
            {
                foreach (var c in list)
                {
                    item.Items.Add(Node(c.Name, c.Dn, c.Kind == AdKind.Unit ? "" : "", children));
                }
            }
            return item;
        }

        private static bool SelectInTree(ItemCollection items, string dn)
        {
            foreach (TreeViewItem i in items)
            {
                if (string.Equals((string)i.Tag, dn, StringComparison.OrdinalIgnoreCase))
                {
                    i.IsSelected = true;
                    i.BringIntoView();
                    return true;
                }
                if (SelectInTree(i.Items, dn))
                {
                    i.IsExpanded = true;
                    return true;
                }
            }
            return false;
        }

        private void OnTreePick(object s, RoutedPropertyChangedEventArgs<object> e)
        {
            if (!(Tree.SelectedItem is TreeViewItem i))
            {
                return;
            }
            _container = (string)i.Tag;
            ApplyFilter();
        }

        private void OnFilter(object s, RoutedEventArgs e) => ApplyFilter();

        private void ApplyFilter()
        {
            if (_session == null || ObjectGrid == null)
            {
                return;
            }
            var q = (SearchBox.Text ?? "").Trim();
            var kind = KindBox.SelectedIndex;
            var deep = DeepBox.IsChecked == true;
            var c = _container ?? _session.Domain.Dn;
            ObjectGrid.ItemsSource = _objects.Where(o =>
                (deep ? AdNames.IsUnder(o.Dn, c) : string.Equals(o.Parent, c, StringComparison.OrdinalIgnoreCase))
                && (kind == 0
                    || kind == 1 && o.Kind == AdKind.User
                    || kind == 2 && o.Kind == AdKind.Group
                    || kind == 3 && o.Kind == AdKind.Computer
                    || kind == 4 && o.Kind == AdKind.Unit
                    || kind == 5 && o.Kind == AdKind.User && (o.Locked || o.Disabled || IsStale(o) || o.PasswordNeverExpires))
                && (q.Length == 0 || Contains(o.Name, q) || Contains(o.Sam, q) || Contains(o.Mail, q) || Contains(o.Description, q) || Contains(o.Upn, q)))
                .OrderBy(o => o.Kind).ThenBy(o => o.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
        }

        private static bool Contains(string s, string q) => s != null && s.IndexOf(q, StringComparison.CurrentCultureIgnoreCase) >= 0;

        private void OnObjectPick(object s, SelectionChangedEventArgs e)
        {
            if (!(ObjectGrid.SelectedItem is AdObject o))
            {
                return;
            }
            _selected = o;
            ShowDetail();
        }

        private void ShowDetail()
        {
            Detail.Children.Clear();
            var o = _selected;
            if (o == null)
            {
                Detail.Children.Add(Head("Aucun objet choisi"));
                Detail.Children.Add(Note("Choisissez un compte, un groupe, un ordinateur ou une unité d'organisation pour le voir et agir dessus. Les boutons au-dessus de la liste créent un objet dans le conteneur choisi à gauche."));
                return;
            }

            Detail.Children.Add(Head(o.Name));
            Detail.Children.Add(Note(o.KindText + " · " + o.Location));
            if (!string.IsNullOrEmpty(o.Sam))
            {
                Detail.Children.Add(Row("Identifiant", o.Sam));
            }
            if (!string.IsNullOrEmpty(o.Upn))
            {
                Detail.Children.Add(Row("UPN", o.Upn));
            }
            if (!string.IsNullOrEmpty(o.DisplayName) && o.DisplayName != o.Name)
            {
                Detail.Children.Add(Row("Nom affiché", o.DisplayName));
            }
            if (!string.IsNullOrEmpty(o.Description))
            {
                Detail.Children.Add(Row("Description", o.Description));
            }
            if (!string.IsNullOrEmpty(o.Mail))
            {
                Detail.Children.Add(Row("Adresse", o.Mail));
            }
            if (!string.IsNullOrEmpty(o.Os))
            {
                Detail.Children.Add(Row("Système", o.Os));
            }
            if (!string.IsNullOrEmpty(o.DnsHost))
            {
                Detail.Children.Add(Row("DNS", o.DnsHost));
            }
            if (o.StateText.Length > 0)
            {
                Detail.Children.Add(Row("État", o.StateText + (o.Locked ? " depuis " + AdText.Date(o.LockedSince.Value, "g") : "")));
            }
            if (o.LastLogon.HasValue)
            {
                Detail.Children.Add(Row("Connexion", AdText.Date(o.LastLogon.Value, "g") + " (à 14 jours près)"));
            }
            if (o.Kind == AdKind.User && o.PasswordSet.HasValue)
            {
                Detail.Children.Add(Row("Mot de passe", "changé le " + AdText.Date(o.PasswordSet.Value, "d") + (o.PasswordNeverExpires ? ", n'expire jamais" : "")));
            }
            if (o.Created.HasValue)
            {
                Detail.Children.Add(Row("Créé le", AdText.Date(o.Created.Value, "d")));
            }
            if (o.Kind == AdKind.Unit || o.Kind == AdKind.Container)
            {
                UnitDetail(o);
            }

            Detail.Children.Add(Head("Actions"));
            switch (o.Kind)
            {
                case AdKind.User:
                    Detail.Children.Add(Buttons(Knob("Mot de passe…", (s, e) => PasswordForm(o)), Knob(o.Disabled ? "Activer" : "Désactiver", (s, e) => _ = Act(() => _session.SetEnabled(o, o.Disabled)))));
                    if (o.Locked)
                    {
                        Detail.Children.Add(Knob("Déverrouiller", (s, e) => _ = Act(() => _session.Unlock(o)), "Btn.Primary"));
                    }
                    break;
                case AdKind.Computer:
                    Detail.Children.Add(Buttons(Knob(o.Disabled ? "Activer" : "Désactiver", (s, e) => _ = Act(() => _session.SetEnabled(o, o.Disabled))), Knob("Déployer un script", (s, e) => DeployTo(o))));
                    break;
            }
            Detail.Children.Add(Buttons(Knob("Description…", (s, e) => _ = EditDescription(o)), Knob("Renommer…", (s, e) => _ = RenameObject(o))));
            if (o.Kind != AdKind.Container)
            {
                Detail.Children.Add(MoveForm(o));
            }
            if (o.Kind != AdKind.Container)
            {
                Detail.Children.Add(Knob("Supprimer", (s, e) => _ = DeleteObject(o), "Btn.Danger", 10));
            }

            if (o.Kind == AdKind.Group)
            {
                _ = GroupMembers(o);
            }
            if (o.MemberOf.Count > 0)
            {
                Detail.Children.Add(Head("Membre de"));
                foreach (var g in o.MemberOf.OrderBy(AdNames.Leaf))
                {
                    Detail.Children.Add(Note(AdNames.Leaf(g), "T.Body", 2));
                }
            }
        }

        private void UnitDetail(AdObject o)
        {
            var inside = _objects.Count(x => AdNames.IsUnder(x.Dn, o.Dn));
            Detail.Children.Add(Row("Contenu", inside + " objet(s)"));
            if (o.BlockInheritance)
            {
                Detail.Children.Add(Card("Héritage bloqué", "Les stratégies liées plus haut ne s'appliquent pas ici, sauf celles appliquées de force.", "B.WarnSoft"));
            }
            var gpos = (GpoGrid.ItemsSource as IEnumerable<AdGpo>)?.Where(g => g.Links.Any(l => string.Equals(l.TargetDn, o.Dn, StringComparison.OrdinalIgnoreCase))).ToList();
            if (gpos != null && gpos.Count > 0)
            {
                Detail.Children.Add(Row("Stratégies", string.Join("\n", gpos.Select(g => g.Name))));
            }
        }

        private async Task GroupMembers(AdObject group)
        {
            var head = Head("Membres");
            Detail.Children.Add(head);
            var list = new StackPanel();
            Detail.Children.Add(list);
            List<string> members;
            try
            {
                members = await _session.MembersOf(group.Dn);
            }
            catch (Exception ex)
            {
                list.Children.Add(Note("Membres illisibles : " + Explain(ex)));
                return;
            }
            if (_selected != group)
            {
                return;
            }
            if (members.Count == 0)
            {
                list.Children.Add(Note("Aucun membre direct."));
            }
            foreach (var dn in members.OrderBy(AdNames.Leaf))
            {
                var line = new DockPanel { Margin = new Thickness(0, 3, 0, 0) };
                var remove = new Button { Content = "Retirer", Padding = new Thickness(8, 1, 8, 1) };
                remove.SetResourceReference(StyleProperty, "Btn.Ghost");
                var member = dn;
                remove.Click += async (s, e) =>
                {
                    if (await Dlg.Confirm("Retirer du groupe", AdNames.Leaf(member) + " ne sera plus membre de " + group.Name + ".", "Retirer", Risk.Caution))
                    {
                        await Act(() => _session.RemoveMember(group, member));
                    }
                };
                DockPanel.SetDock(remove, Dock.Right);
                line.Children.Add(remove);
                line.Children.Add(new TextBlock { Text = AdNames.Leaf(dn), Style = PanelKit.Style("T.Body"), VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, ToolTip = AdNames.Readable(dn) });
                list.Children.Add(line);
            }
            list.Children.Add(Knob("Ajouter un membre…", async (s, e) =>
            {
                var who = await Dlg.Prompt("Ajouter à " + group.Name, "Identifiant (sAMAccountName) du compte, du groupe ou de l'ordinateur", "");
                if (string.IsNullOrWhiteSpace(who))
                {
                    return;
                }
                // Recherche dans ce qui a été lu : seul un DN venu de l'annuaire entre dans la modification.
                var found = _objects.FirstOrDefault(x => string.Equals(x.Sam, who.Trim(), StringComparison.OrdinalIgnoreCase) || string.Equals(x.Sam, who.Trim() + "$", StringComparison.OrdinalIgnoreCase));
                if (found == null)
                {
                    Toast.Show("Aucun objet avec l'identifiant " + who.Trim() + ".", ToastKind.Warn);
                    return;
                }
                await Act(() => _session.AddMember(group, found.Dn));
            }));
        }

        private UIElement MoveForm(AdObject o)
        {
            var panel = new StackPanel { Margin = new Thickness(0, 8, 0, 0) };
            panel.Children.Add(Note("DÉPLACER VERS", "T.Label", 0));
            var box = new ComboBox
            {
                DisplayMemberPath = "Value",
                SelectedValuePath = "Key",
                ItemsSource = Containers().Where(c => !string.Equals(c.Key, o.Parent, StringComparison.OrdinalIgnoreCase) && !string.Equals(c.Key, o.Dn, StringComparison.OrdinalIgnoreCase) && !AdNames.IsUnder(c.Key, o.Dn)).ToList(),
                Margin = new Thickness(0, 4, 0, 0)
            };
            panel.Children.Add(box);
            panel.Children.Add(Knob("Déplacer", async (s, e) =>
            {
                if (!(box.SelectedValue is string target))
                {
                    return;
                }
                if (await Dlg.Confirm("Déplacer " + o.Name, "Vers " + AdNames.Readable(target) + ".\n\nLes stratégies de groupe qui s'appliquent peuvent changer.", "Déplacer", Risk.Caution))
                {
                    await Act(() => _session.Move(o, target));
                }
            }, "Btn", 6));
            return panel;
        }

        private List<KeyValuePair<string, string>> Containers()
        {
            var d = _session.Domain;
            var list = new List<KeyValuePair<string, string>> { new KeyValuePair<string, string>(d.Dn, d.DnsName) };
            list.AddRange(_objects.Where(x => x.Kind == AdKind.Unit || x.Kind == AdKind.Container)
                .Select(x => new KeyValuePair<string, string>(x.Dn, AdNames.Readable(x.Dn))).OrderBy(x => x.Value, StringComparer.CurrentCultureIgnoreCase));
            return list;
        }

        private void PasswordForm(AdObject user)
        {
            Detail.Children.Clear();
            Detail.Children.Add(Head("Mot de passe de " + user.Name));
            Detail.Children.Add(Note("Le mot de passe part chiffré vers le contrôleur et n'est gardé nulle part."));
            var first = Secret("NOUVEAU MOT DE PASSE");
            var second = Secret("CONFIRMATION");
            var change = new CheckBox { Content = "À changer à la prochaine connexion", IsChecked = true, Margin = new Thickness(0, 10, 0, 0) };
            Detail.Children.Add(change);
            Detail.Children.Add(Buttons(Knob("Annuler", (s, e) => ShowDetail()), Knob("Réinitialiser", async (s, e) =>
            {
                if (first.Password != second.Password)
                {
                    Toast.Show("Les deux saisies diffèrent.", ToastKind.Warn);
                    return;
                }
                var pwd = first.Password;
                first.Clear();
                second.Clear();
                await Act(() => _session.ResetPassword(user, pwd, change.IsChecked == true));
            }, "Btn.Primary")));
        }

        private PasswordBox Secret(string label)
        {
            Detail.Children.Add(Note(label, "T.Label", 10));
            var box = new PasswordBox { Margin = new Thickness(0, 4, 0, 0) };
            Detail.Children.Add(box);
            return box;
        }

        private async Task EditDescription(AdObject o)
        {
            var v = await Dlg.Prompt("Description de " + o.Name, "Texte libre, vide pour effacer", o.Description ?? "");
            if (v != null)
            {
                await Act(() => _session.SetAttribute(o, "description", v));
            }
        }

        private async Task RenameObject(AdObject o)
        {
            var v = await Dlg.Prompt("Renommer " + o.Name, "Nouveau nom", o.Name);
            if (string.IsNullOrWhiteSpace(v) || v == o.Name)
            {
                return;
            }
            await Act(() => _session.Rename(o, v.Trim()));
        }

        private async Task DeleteObject(AdObject o)
        {
            var what = o.Kind == AdKind.Unit ? "Une unité d'organisation doit être vide, et non protégée contre la suppression." : "La suppression est définitive, sauf si la corbeille Active Directory est activée.";
            if (await Dlg.Confirm("Supprimer " + o.Name, o.KindText + " · " + o.Location + "\n\n" + what, "Supprimer", Risk.Danger))
            {
                await Act(() => _session.Delete(o));
            }
        }

        private void OnNewUser(object s, RoutedEventArgs e)
        {
            if (_session == null)
            {
                return;
            }
            _selected = null;
            Detail.Children.Clear();
            Detail.Children.Add(Head("Nouvel utilisateur"));
            Detail.Children.Add(Note("Dans " + AdNames.Readable(_container)));
            var name = Field(Detail, "Nom complet", "", null, 100);
            var given = Field(Detail, "Prénom", "", null, 100);
            var surname = Field(Detail, "Nom", "", null, 100);
            var sam = Field(Detail, "Identifiant", "", "20 caractères au plus : il sert à ouvrir la session", 100);
            var first = Secret("MOT DE PASSE INITIAL");
            var second = Secret("CONFIRMATION");
            var change = new CheckBox { Content = "À changer à la première connexion", IsChecked = true, Margin = new Thickness(0, 10, 0, 0) };
            Detail.Children.Add(change);
            var parent = _container;
            Detail.Children.Add(Buttons(Knob("Annuler", (x, y) => ShowDetail()), Knob("Créer", async (x, y) =>
            {
                if (first.Password != second.Password)
                {
                    Toast.Show("Les deux saisies diffèrent.", ToastKind.Warn);
                    return;
                }
                var pwd = first.Password;
                first.Clear();
                second.Clear();
                await Act(() => _session.CreateUser(parent, name.Text.Trim(), sam.Text.Trim(), given.Text, surname.Text, pwd, change.IsChecked == true));
            }, "Btn.Primary")));
        }

        private void OnNewGroup(object s, RoutedEventArgs e)
        {
            if (_session == null)
            {
                return;
            }
            _selected = null;
            Detail.Children.Clear();
            Detail.Children.Add(Head("Nouveau groupe"));
            Detail.Children.Add(Note("Dans " + AdNames.Readable(_container)));
            var name = Field(Detail, "Nom", "", "20 caractères au plus", 100);
            var scope = new ComboBox { ItemsSource = new[] { "Global", "Domaine local", "Universel" }, SelectedIndex = 0, Margin = new Thickness(0, 8, 0, 0) };
            Detail.Children.Add(scope);
            var security = new CheckBox { Content = "Groupe de sécurité (sinon liste de distribution)", IsChecked = true, Margin = new Thickness(0, 10, 0, 0) };
            Detail.Children.Add(security);
            var parent = _container;
            Detail.Children.Add(Buttons(Knob("Annuler", (x, y) => ShowDetail()), Knob("Créer", async (x, y) =>
                await Act(() => _session.CreateGroup(parent, name.Text.Trim(), (GroupScope)scope.SelectedIndex, security.IsChecked == true)), "Btn.Primary")));
        }

        private async void OnNewUnit(object s, RoutedEventArgs e)
        {
            if (_session == null)
            {
                return;
            }
            var name = await Dlg.Prompt("Nouvelle unité d'organisation", "Nom, dans " + AdNames.Readable(_container) + ". Elle sera protégée contre la suppression accidentelle.", "");
            if (string.IsNullOrWhiteSpace(name))
            {
                return;
            }
            var parent = _container;
            await Act(() => _session.CreateUnit(parent, name.Trim(), true));
        }

        /// <summary>Toute écriture : exécution, message lisible, puis relecture de l'annuaire.</summary>
        private async Task Act(Func<Task> change)
        {
            if (_session == null)
            {
                return;
            }
            try
            {
                await change();
                Toast.Show("Modification enregistrée dans l'annuaire.", ToastKind.Success);
                await Reload();
            }
            catch (Exception ex)
            {
                Toast.Show(Explain(ex), ToastKind.Error);
            }
        }

        // ---------- Stratégies de groupe ----------

        private async void OnGpoPick(object s, SelectionChangedEventArgs e)
        {
            if (!(GpoGrid.SelectedItem is AdGpo g))
            {
                return;
            }
            GpoHead.Children.Clear();
            GpoHead.Children.Add(Head(g.Name));
            GpoHead.Children.Add(Note(g.StateText + " · version " + (g.Version >> 16) + " utilisateur, " + (g.Version & 0xFFFF) + " ordinateur · " + g.Guid));
            if (g.WmiFilter != null)
            {
                GpoHead.Children.Add(Row("Filtre WMI", g.WmiFilter, 110));
            }
            if (g.Links.Count == 0)
            {
                GpoHead.Children.Add(Card("Stratégie non liée", "Elle ne s'applique nulle part.", "B.WarnSoft"));
            }
            foreach (var l in g.Links)
            {
                GpoHead.Children.Add(Row(l.Disabled ? "Lien désactivé" : l.Enforced ? "Appliquée de force" : "Liée", l.Target, 110));
            }

            SettingGrid.ItemsSource = null;
            try
            {
                var settings = await _session.PolicySettings(g.Guid);
                if (GpoGrid.SelectedItem != g)
                {
                    return;
                }
                SettingGrid.ItemsSource = settings;
                if (settings.Count == 0)
                {
                    GpoHead.Children.Add(Note("Aucun réglage lu dans SYSVOL (modèles d'administration, sécurité, scripts). Les préférences ne sont pas encore lues."));
                }
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is ArgumentException || ex is InvalidDataException)
            {
                GpoHead.Children.Add(Card("SYSVOL illisible", ex.Message, "B.WarnSoft"));
            }
        }

        // ---------- Déploiement ----------

        private void FillTargets()
        {
            var units = new List<KeyValuePair<string, string>>(Containers());
            TargetUnitBox.ItemsSource = units;
            TargetUnitBox.DisplayMemberPath = "Value";
            if (TargetUnitBox.SelectedIndex < 0)
            {
                TargetUnitBox.SelectedIndex = 0;
            }
            else
            {
                OnTargetUnit(null, null);
            }
        }

        private void OnTargetUnit(object s, SelectionChangedEventArgs e)
        {
            if (!(TargetUnitBox.SelectedItem is KeyValuePair<string, string> unit))
            {
                return;
            }
            TargetList.ItemsSource = _objects.Where(o => o.Kind == AdKind.Computer && !o.Disabled && AdNames.IsDnsName(o.DnsHost) && AdNames.IsUnder(o.Dn, unit.Key))
                .OrderBy(o => o.Name).ToList();
            OnTargetsChanged(null, null);
        }

        private void OnTargetsAll(object s, RoutedEventArgs e) => TargetList.SelectAll();
        private void OnTargetsNone(object s, RoutedEventArgs e) => TargetList.UnselectAll();

        private void OnTargetsChanged(object s, SelectionChangedEventArgs e) =>
            TargetCount.Text = TargetList.SelectedItems.Count + " / " + TargetList.Items.Count + " poste(s) actif(s)";

        private void DeployTo(AdObject computer)
        {
            Tabs.SelectedIndex = 3;
            TargetUnitBox.SelectedIndex = 0;
            TargetList.UnselectAll();
            var item = TargetList.Items.Cast<AdObject>().FirstOrDefault(x => x.Dn == computer.Dn);
            if (item != null)
            {
                TargetList.SelectedItems.Add(item);
            }
            else
            {
                Toast.Show("Ce poste n'a pas de nom DNS ou est désactivé : il ne peut pas recevoir de script.", ToastKind.Warn);
            }
        }

        private void OnTemplate(object s, SelectionChangedEventArgs e)
        {
            if (!(TemplateBox.SelectedItem is DeployTemplate t))
            {
                return;
            }
            TemplateDetail.Text = t.Detail;
            var has = t.ParamLabel != null;
            ParamLabel.Visibility = ParamBox.Visibility = has ? Visibility.Visible : Visibility.Collapsed;
            ParamLabel.Text = t.ParamLabel;
            ParamBox.Text = t.ParamDefault ?? "";
            if (t.NeedsOutput)
            {
                WinRmRadio.IsChecked = true;
            }
            ScriptBox.Text = "";
            CopyBtn.IsEnabled = SaveBtn.IsEnabled = RunBtn.IsEnabled = false;
        }

        private void OnBuild(object s, RoutedEventArgs e)
        {
            if (!(TemplateBox.SelectedItem is DeployTemplate t))
            {
                return;
            }
            try
            {
                if (t.NeedsOutput && WmiRadio.IsChecked == true)
                {
                    throw new ArgumentException("Ce script rend un résultat : il demande WinRM.");
                }
                var hosts = TargetList.SelectedItems.Cast<AdObject>().Select(o => o.DnsHost);
                ScriptBox.Text = DeployScripts.Build(t, ParamBox.Text, hosts, WmiRadio.IsChecked == true ? DeployMethod.Wmi : DeployMethod.WinRm);
                CopyBtn.IsEnabled = SaveBtn.IsEnabled = RunBtn.IsEnabled = true;
            }
            catch (ArgumentException ex)
            {
                Toast.Show(ex.Message, ToastKind.Warn);
            }
        }

        private void OnCopyScript(object s, RoutedEventArgs e)
        {
            Clipboard.SetText(ScriptBox.Text);
            Toast.Show("Script copié.", ToastKind.Success);
        }

        private void OnSaveScript(object s, RoutedEventArgs e)
        {
            var dlg = new Microsoft.Win32.SaveFileDialog { Filter = "Script PowerShell (*.ps1)|*.ps1", FileName = "deploiement-vigie.ps1" };
            if (dlg.ShowDialog() != true)
            {
                return;
            }
            // UTF-8 avec BOM : sans lui, PowerShell 5.1 lirait les accents en ANSI.
            File.WriteAllText(dlg.FileName, ScriptBox.Text.Replace("\n", "\r\n"), new UTF8Encoding(true));
            Journal.Note("Script de déploiement enregistré", dlg.FileName, JournalLevel.Success);
        }

        private async void OnRunScript(object s, RoutedEventArgs e)
        {
            if (!(TemplateBox.SelectedItem is DeployTemplate t) || string.IsNullOrEmpty(ScriptBox.Text))
            {
                return;
            }
            // Sh.Ps passe le script en base64 sur la ligne de commande, limitée par Windows à 32 767 caractères.
            if (ScriptBox.Text.Length > MaxRunnable)
            {
                Toast.Show("Script trop long pour être lancé depuis Vigie (trop de postes ou de texte) : enregistrez-le et lancez-le dans PowerShell.", ToastKind.Warn);
                return;
            }
            var who = Environment.UserDomainName + "\\" + Environment.UserName;
            var note = _session != null && _session.Explicit
                ? "\n\nAttention : le script tourne avec votre session Windows (" + who + "), pas avec le compte saisi pour l'annuaire. Pour un autre compte, enregistrez-le et lancez-le sous ce compte."
                : "";
            if (!await Dlg.Confirm("Exécuter « " + t.Title + " »", TargetList.SelectedItems.Count + " poste(s), avec le compte " + who + "." + note, "Exécuter", Risk.Danger))
            {
                return;
            }
            await ActionRunner.Stream("Déploiement · " + t.Title, ActKind.Ps, ScriptBox.Text);
        }
    }
}

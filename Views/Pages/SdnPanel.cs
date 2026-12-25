using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Vigie.Core;
using Vigie.Core.Virt;
using static Vigie.Views.Pages.PanelKit;

namespace Vigie.Views.Pages
{
    /// <summary>
    /// Réseaux SDN façon Proxmox : zones, réseaux (VNet) et sous-réseaux, servis par une VM DNS qui fait passerelle, DHCP et DNS.
    /// La zone se modifie sur une copie : rien ne change sur Hyper-V ni dans le routeur avant Appliquer.
    /// </summary>
    public sealed class SdnPanel : UserControl
    {
        private readonly ListBox _zones = new ListBox { Margin = new Thickness(0, 10, 0, 0) };
        private readonly StackPanel _body = new StackPanel { Margin = new Thickness(0, 0, 8, 0) };
        private readonly TextBlock _empty;
        private NetSnapshot _snap = new NetSnapshot();
        private List<SdnLease> _leases = new List<SdnLease>();
        private string _leaseError;
        private SdnZone _edit;
        private string _editOf;
        private bool _dirty, _busy, _reading;
        private CancellationTokenSource _cts;
        private Button _saveBtn;
        private UIElement _main;

        public event Action<string> Summary;

        private static System.Windows.Style S(string key) => PanelKit.Style(key);

        public SdnPanel()
        {
            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(300) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(12) });
            grid.ColumnDefinitions.Add(new ColumnDefinition());

            var left = new Grid();
            left.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            left.RowDefinitions.Add(new RowDefinition());
            left.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var head = new StackPanel();
            head.Children.Add(Head("Zones SDN"));
            head.Children.Add(Note("Comme sous Proxmox : une zone regroupe des réseaux (VNet) et leurs sous-réseaux. Une VM DNS y fait passerelle, DHCP et DNS, et chaque VM rattachée y est connue par son nom."));
            head.Children.Add(Knob("Nouvelle zone (assistant)", (s, e) => _ = OpenWizard(), "Btn.Primary", 10));
            head.Children.Add(Knob("Zone vide, réglages à la main", (s, e) => _ = NewZone(), "Btn.Ghost", 4));
            left.Children.Add(head);
            _zones.SelectionChanged += OnPickedHandler;
            Grid.SetRow(_zones, 1);
            left.Children.Add(_zones);
            var reload = Knob("Relire Hyper-V", (s, e) => _ = Refresh(), "Btn.Ghost");
            Grid.SetRow(reload, 2);
            left.Children.Add(reload);
            grid.Children.Add(new Border { Style = S("Glass"), Padding = new Thickness(16), Child = left });

            _empty = Note("Choisissez une zone, ou créez-en une avec l'assistant : il guide pas à pas jusqu'à la VM DNS et aux machines rattachées.", "T.Sub", 0);
            var scroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = _body };
            var right = new Border { Style = S("Glass"), Padding = new Thickness(16), Child = scroll };
            Grid.SetColumn(right, 2);
            grid.Children.Add(right);
            Content = _main = grid;
        }

        public void Resume()
        {
            _ = Refresh();
#if DEBUG
            if (!_auto && Environment.GetCommandLineArgs().Contains("--wizard=sdn"))
            {
                _auto = true;
                _ = AutoWizard();
            }
#endif
        }

#if DEBUG
        private bool _auto;

        /// <summary>Banc d'essai : « --wizard=sdn » ouvre l'assistant et le parcourt, voir <see cref="StepWizard.Autopilot"/>.</summary>
        private async Task AutoWizard()
        {
            ShotMode.Holds++;
            try
            {
                await OpenWizard();
                if (Content is StepWizard w)
                {
                    await w.Autopilot("sdn");
                }
            }
            finally
            {
                ShotMode.Holds--;
            }
        }
#endif

        public void Suspend() { }

        private SdnZone Stored => Sdn.Store.Zones.FirstOrDefault(z => z.Id == _editOf);

        private async Task Refresh()
        {
            if (_reading)
            {
                return;
            }
            _reading = true;
            try
            {
                _snap = await VmNet.Read();
                // Première ouverture : la première zone s'affiche, plutôt qu'un panneau vide.
                if (_editOf == null && Sdn.Store.Zones.Count > 0)
                {
                    _editOf = Sdn.Store.Zones.OrderBy(z => z.Id).First().Id;
                    _edit = Sdn.Clone(Stored);
                }
                else if (_editOf != null && Stored == null)
                {
                    _editOf = null;
                    _edit = null;
                    _dirty = false;
                }
                FillZones();
                Render();
            }
            finally
            {
                _reading = false;
            }
        }

        private void FillZones()
        {
            var keep = _editOf;
            _zones.SelectionChanged -= OnPickedHandler;
            _zones.Items.Clear();
            foreach (var z in Sdn.Store.Zones.OrderBy(z => z.Id))
            {
                var router = z.RouterId is Guid r ? _snap.Vms.FirstOrDefault(v => v.Id == r) : null;
                var state = z.Router == null ? "sans VM DNS" : router == null ? "VM DNS introuvable" : router.Running ? "en service" : "VM DNS arrêtée";
                var item = new ListBoxItem { Tag = z.Id };
                var stack = new StackPanel { Margin = new Thickness(2, 3, 2, 3) };
                stack.Children.Add(new TextBlock { Text = z.Id + " · " + z.Domain, Style = S("T.Body"), FontWeight = FontWeights.SemiBold });
                stack.Children.Add(new TextBlock { Text = (z.Kind == SdnZoneType.Vlan ? "VLAN" : "Simple") + " · " + z.Vnets.Count + " réseau" + (z.Vnets.Count > 1 ? "x" : "") + " · " + state, Style = S("T.Label") });
                item.Content = stack;
                _zones.Items.Add(item);
                if (z.Id == keep)
                {
                    _zones.SelectedItem = item;
                }
            }
            _zones.SelectionChanged += OnPickedHandler;
            var running = Sdn.Store.Zones.Count(z => z.RouterId is Guid r && _snap.Vms.Any(v => v.Id == r && v.Running));
            Summary?.Invoke(Sdn.Store.Zones.Count == 0 ? "Réseaux SDN : aucune zone" : Sdn.Store.Zones.Count + " zone" + (Sdn.Store.Zones.Count > 1 ? "s" : "") + " SDN, " + running + " en service");
        }

        private void OnPickedHandler(object s, SelectionChangedEventArgs e) => _ = OnPicked();

        private async Task OnPicked()
        {
            var id = (_zones.SelectedItem as ListBoxItem)?.Tag as string;
            if (id == _editOf)
            {
                return;
            }
            if (_dirty && !await Dlg.Confirm("Modifications non enregistrées", "Les changements de la zone " + _editOf + " seront perdus.", "Abandonner", Risk.Caution))
            {
                FillZones();
                return;
            }
            Open(id);
        }

        private void Open(string id)
        {
            _editOf = id;
            var z = Stored;
            _edit = z == null ? null : Sdn.Clone(z);
            _dirty = false;
            _leases = new List<SdnLease>();
            _leaseError = null;
            Render();
            if (_edit?.RouterId != null)
            {
                _ = ReadLeases();
            }
        }

        private async Task NewZone()
        {
            var id = await Dlg.Prompt("Nouvelle zone SDN", "Identifiant (une lettre puis lettres et chiffres, 8 signes au plus, comme sous Proxmox)", "lab");
            if (id == null)
            {
                return;
            }
            id = id.Trim().ToLowerInvariant();
            var taken = _snap.HostSubnets.Concat(_snap.Nets.Where(n => n.Subnet != null).Select(n => n.Subnet.Value));
            var z = Sdn.Template(id, taken);
            z.Uplink = DefaultUplink()?.ToString();
            var bad = Sdn.Check(z, Sdn.Store.Zones);
            if (bad != null)
            {
                Toast.Show(bad, ToastKind.Warn);
                return;
            }
            Sdn.Store.Zones.Add(z);
            Sdn.Save();
            Journal.Note("Zone SDN " + z.Id + " créée", "Domaine " + z.Domain + ", réseau " + z.Vnets[0].Id + " " + z.Vnets[0].Subnets[0].Cidr);
            _editOf = null;
            _dirty = false;
            Open(z.Id);
            FillZones();
        }

        /// <summary>Ouvre l'assistant, sauf s'il est déjà affiché : Déployer y entre directement, comme pour ses autres assistants.</summary>
        public void ShowWizard()
        {
            if (Content is StepWizard)
            {
                return;
            }
            _ = OpenWizard();
        }

        /// <summary>Assistant pas à pas à la place du panneau ; la zone créée s'ouvre à sa fermeture.</summary>
        private async Task OpenWizard()
        {
            if (_dirty && !await Dlg.Confirm("Modifications non enregistrées", "Les changements de la zone " + _editOf + " seront perdus.", "Abandonner", Risk.Caution))
            {
                return;
            }
            _snap = await VmNet.Read();
            var w = new SdnWizard(_snap);
            w.View.Closed += () =>
            {
                Content = _main;
                if (w.ZoneId != null && Sdn.Store.Zones.Any(z => z.Id == w.ZoneId))
                {
                    _editOf = null;
                    _dirty = false;
                    Open(w.ZoneId);
                }
                _ = Refresh();
            };
            Content = w.View;
        }

        /// <summary>Le Default Switch quand il existe : il fournit Internet et la vue de l'hôte sans réglage.</summary>
        private Guid? DefaultUplink() =>
            _snap.Nets.FirstOrDefault(n => n.Kind == NetKind.Nat && n.Name == "Default Switch")?.Id ?? _snap.Nets.FirstOrDefault(n => n.Kind == NetKind.Nat)?.Id ?? _snap.Nets.FirstOrDefault(n => n.Kind == NetKind.External)?.Id;

        private void Changed()
        {
            _dirty = true;
            if (_saveBtn != null)
            {
                _saveBtn.IsEnabled = !_busy;
            }
        }

        // ---------- Rendu ----------

        private void Render()
        {
            _body.Children.Clear();
            var z = _edit;
            if (z == null)
            {
                _body.Children.Add(_empty);
                return;
            }
            var members = Sdn.Members(z, _snap);

            var top = new Grid();
            top.ColumnDefinitions.Add(new ColumnDefinition());
            top.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var title = new StackPanel();
            title.Children.Add(Head("Zone " + z.Id));
            title.Children.Add(Note(z.Domain + " · " + (z.Kind == SdnZoneType.Vlan ? "zone VLAN" : "zone Simple") + " · commutateur privé « " + z.SwitchName + " »", "T.Sub", 2));
            top.Children.Add(title);
            var actions = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Top };
            _saveBtn = Btn("Enregistrer", (s, e) => SaveEdit(), "Btn");
            _saveBtn.IsEnabled = _dirty && !_busy;
            actions.Children.Add(_saveBtn);
            actions.Children.Add(Btn("Appliquer", (s, e) => _ = ApplyZone(), "Btn.Primary"));
            actions.Children.Add(Btn("Exporter pour Proxmox", (s, e) => ExportProxmox(), "Btn"));
            actions.Children.Add(Btn("Supprimer", (s, e) => _ = DeleteZone(), "Btn.Danger"));
            Grid.SetColumn(actions, 1);
            top.Children.Add(actions);
            _body.Children.Add(top);

            var findings = Sdn.Analyze(z, _snap);
            var editError = Sdn.Check(Sdn.Clone(z), Sdn.Store.Zones.Where(x => x.Id != _editOf));
            if (editError != null)
            {
                findings.Insert(0, new Finding { Level = FindingLevel.Block, Title = "Saisie refusée", Text = editError });
            }
            if (findings.Count > 0)
            {
                var box = new StackPanel { Margin = new Thickness(0, 12, 0, 0) };
                foreach (var f in findings.OrderByDescending(f => f.Level).Take(8))
                {
                    box.Children.Add(Card(f.Title, f.Text, f.Level == FindingLevel.Block ? "B.BadSoft" : f.Level == FindingLevel.Warn ? "B.WarnSoft" : "B.PanelHi"));
                }
                _body.Children.Add(box);
            }

            Section("Réglages de la zone");
            ZoneSettings(z);
            Section("VM DNS, passerelle et DHCP");
            Router(z, members);
            Section("Réseaux et sous-réseaux");
            foreach (var v in z.Vnets.OrderBy(v => v.Tag).ToList())
            {
                Vnet(z, v);
            }
            _body.Children.Add(Knob("Ajouter un réseau", (s, e) => AddVnet(z), "Btn", 6));
            Section("Machines rattachées");
            Members(z, members);
            Section("Noms DNS fixes");
            Records(z);
        }

        private static Button Btn(string text, RoutedEventHandler click, string style)
        {
            var b = new Button { Content = text, Style = Style(style), Margin = new Thickness(6, 0, 0, 0) };
            b.Click += click;
            return b;
        }

        private void Section(string text)
        {
            var t = Head(text);
            t.Margin = new Thickness(0, 18, 0, 2);
            _body.Children.Add(t);
        }

        private static Border Tile(UIElement child) => new Border { Style = S("Tile"), Padding = new Thickness(12, 8, 12, 10), Margin = new Thickness(0, 6, 0, 0), Child = child };

        private static Grid Cols(params double[] widths)
        {
            var g = new Grid { Margin = new Thickness(0, 4, 0, 0) };
            foreach (var w in widths)
            {
                g.ColumnDefinitions.Add(new ColumnDefinition { Width = w <= 0 ? new GridLength(1, GridUnitType.Star) : new GridLength(w) });
            }
            return g;
        }

        private static T Put<T>(Grid g, T el, int col) where T : UIElement
        {
            Grid.SetColumn(el, col);
            g.Children.Add(el);
            return el;
        }

        private TextBox Box(string value, Action<string> set, string tip = null, double width = double.NaN)
        {
            var b = new TextBox { Text = value ?? "", ToolTip = tip, Width = width, Margin = new Thickness(0, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center };
            b.TextChanged += (s, e) =>
            {
                set(b.Text.Trim());
                Changed();
            };
            return b;
        }

        private CheckBox Check(string text, bool value, Action<bool> set, string tip = null)
        {
            var c = new CheckBox { Content = text, IsChecked = value, ToolTip = tip, Margin = new Thickness(0, 0, 12, 0), VerticalAlignment = VerticalAlignment.Center };
            c.Checked += (s, e) =>
            {
                set(true);
                Changed();
            };
            c.Unchecked += (s, e) =>
            {
                set(false);
                Changed();
            };
            return c;
        }

        private static TextBlock Label(string text) => new TextBlock { Text = text, Style = S("T.Label"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0) };

        private void ZoneSettings(SdnZone z)
        {
            var p = new StackPanel();
            var g = Cols(130, 0);
            Put(g, Label("Type"), 0);
            var type = Put(g, new ComboBox { ItemsSource = new[] { "Simple : réseaux isolés les uns des autres", "VLAN : numéros de VLAN choisis, comme sur un vrai commutateur" }, SelectedIndex = z.Kind == SdnZoneType.Vlan ? 1 : 0 }, 1);
            type.SelectionChanged += (s, e) =>
            {
                z.Type = type.SelectedIndex == 1 ? nameof(SdnZoneType.Vlan) : nameof(SdnZoneType.Simple);
                Changed();
                Render();
            };
            p.Children.Add(g);

            g = Cols(130, 0);
            Put(g, Label("Domaine"), 0);
            Put(g, Box(z.Domain, v => z.Domain = v.ToLowerInvariant(), "Les VM sont jointes sous nom.domaine, par exemple web1." + z.Domain), 1);
            p.Children.Add(g);

            g = Cols(130, 0);
            Put(g, Label("DNS extérieurs"), 0);
            Put(g, Box(z.Upstream, v => z.Upstream = v, "Vide : la passerelle du réseau de sortie. Sinon jusqu'à trois adresses, par exemple 9.9.9.9, 1.1.1.1."), 1);
            p.Children.Add(g);

            g = Cols(130, 0);
            Put(g, Label("Sortie du routeur"), 0);
            var outs = _snap.Nets.Where(n => n.Kind != NetKind.Private && n.Id != z.SwitchId).ToList();
            var up = Put(g, new ComboBox { ItemsSource = outs.Select(n => n.Name + " · " + n.KindText).ToList(), SelectedIndex = outs.FindIndex(n => n.Id == z.UplinkId), IsEnabled = z.Router == null }, 1);
            up.ToolTip = z.Router == null ? "Réseau par lequel le routeur rejoint Internet et par lequel Vigie le pilote." : "Fixée à la création de la VM DNS : changez sa carte dans l'onglet Réseau des VM.";
            up.SelectionChanged += (s, e) =>
            {
                if (up.SelectedIndex >= 0)
                {
                    z.Uplink = outs[up.SelectedIndex].Id.ToString();
                    Changed();
                }
            };
            p.Children.Add(g);

            var row = new WrapPanel { Margin = new Thickness(130, 8, 0, 0) };
            row.Children.Add(Check("Isoler les réseaux entre eux", z.Isolate, v => z.Isolate = v, "Les VM de réseaux différents ne se joignent plus ; Internet et le DNS restent ouverts."));
            p.Children.Add(row);
            _body.Children.Add(Tile(p));
        }

        private void Router(SdnZone z, List<SdnMember> members)
        {
            var p = new StackPanel();
            var router = z.RouterId is Guid r ? _snap.Vms.FirstOrDefault(v => v.Id == r) : null;
            if (router == null)
            {
                p.Children.Add(Note(z.Router == null
                    ? "Une Debian 13 officielle, 1 vCPU et 1 Go, sans mot de passe : Vigie la pilote par clé SSH. Elle reçoit dnsmasq (DHCP et DNS de " + z.Domain + "), le routage entre réseaux et le NAT vers Internet par nftables."
                    : "La VM DNS de cette zone a disparu. Recréez-la : réseaux, noms et réservations sont gardés.", "T.Body", 0));
                var g = Cols(130, 0, 150);
                Put(g, Label("Dossier des VM"), 0);
                var folder = Put(g, new TextBox { Text = HyperV.DefaultFolder(), Margin = new Thickness(0, 0, 6, 0) }, 1);
                var create = Put(g, new Button { Content = z.Router == null ? "Créer la VM DNS" : "Recréer la VM DNS", Style = S("Btn.Primary"), IsEnabled = !_busy }, 2);
                create.Click += (s, e) => _ = CreateRouter(z, folder.Text.Trim());
                g.Margin = new Thickness(0, 10, 0, 0);
                p.Children.Add(g);
                _body.Children.Add(Tile(p));
                return;
            }

            var up = _snap.Nics.FirstOrDefault(n => n.Vm == router.Id && n.Switch != z.SwitchId && n.Ip != null);
            p.Children.Add(Row("VM", router.Name + " · " + router.StateText, 130));
            p.Children.Add(Row("Pilotage", up != null ? CloudSeed.Account + "@" + up.Ip + " (clé de Vigie)" : "adresse pas encore connue", 130));
            var gws = z.Vnets.OrderBy(v => v.Tag).SelectMany(v => v.Subnets.Select(s => v.Id + " " + Cidr.Format(Sdn.GatewayOf(s, Sdn.Parse(s))))).ToList();
            p.Children.Add(Row("Passerelles", gws.Count == 0 ? "aucune" : string.Join(" · ", gws), 130));
            p.Children.Add(Row("DNS", "dns." + z.Domain + " · " + (Sdn.UpstreamIps(z).Count > 0 ? "relaie vers " + string.Join(", ", Sdn.UpstreamIps(z).Select(Cidr.Format)) : "relaie vers la passerelle de sortie"), 130));
            p.Children.Add(Row("État", z.Applied == Sdn.RouterConfigKey(z, members) ? "à jour" : "changements à envoyer (Appliquer)", 130));
            var buttons = new WrapPanel { Margin = new Thickness(0, 8, 0, 0) };
            buttons.Children.Add(Btn("Relire les baux DHCP", (s, e) => _ = ReadLeases(), "Btn"));
            buttons.Children.Add(Btn("Copier le script du routeur", (s, e) => CopyRouterScript(z, members, up), "Btn"));
            ((Button)buttons.Children[0]).Margin = new Thickness(0);
            p.Children.Add(buttons);
            if (_leaseError != null)
            {
                p.Children.Add(Note(_leaseError, "T.Label"));
            }
            _body.Children.Add(Tile(p));
        }

        private void Vnet(SdnZone z, SdnVnet v)
        {
            var p = new StackPanel();
            var g = Cols(70, 110, 60, 70, 0, 110);
            Put(g, Label("Réseau"), 0);
            Put(g, Box(v.Id, x => v.Id = x.ToLowerInvariant(), "Identifiant Proxmox du VNet : une lettre puis lettres et chiffres, 8 signes au plus."), 1);
            Put(g, Label("VLAN"), 2);
            var tag = Put(g, Box(v.Tag.ToString(CultureInfo.InvariantCulture), x => v.Tag = int.TryParse(x, NumberStyles.None, CultureInfo.InvariantCulture, out var t) ? t : -1,
                z.Kind == SdnZoneType.Vlan ? "Numéro de VLAN de ce réseau, de 2 à 4094." : "Zone Simple : numéro interne qui sépare les réseaux sur le commutateur."), 3);
            tag.IsEnabled = z.Kind == SdnZoneType.Vlan;
            Put(g, Box(v.Alias, x => v.Alias = x.Length == 0 ? null : x, "Description libre, reprise par Proxmox (alias)."), 4);
            Put(g, new Button { Content = "Supprimer", Style = S("Btn.Ghost") }, 5).Click += (s, e) => _ = RemoveVnet(z, v);
            p.Children.Add(g);

            if (v.Subnets.Count > 0)
            {
                var heads = Cols(70, 130, 0, 0, 0, 36);
                heads.Margin = new Thickness(0, 8, 0, -2);
                Put(heads, Label("Sous-réseau"), 1);
                Put(heads, Label("Passerelle (vide : .1)"), 2);
                Put(heads, Label("Début DHCP"), 3);
                Put(heads, Label("Fin DHCP"), 4);
                p.Children.Add(heads);
            }
            foreach (var sub in v.Subnets.ToList())
            {
                var c = Sdn.Parse(sub);
                var (a, b) = Cidr.TryParse(sub.Cidr, out _) ? Sdn.RangeOf(sub, c) : (0u, 0u);
                var row = Cols(70, 130, 0, 0, 0, 36);
                row.Margin = new Thickness(0, 6, 0, 0);
                Put(row, Label("Plage"), 0);
                Put(row, Box(sub.Cidr, x => sub.Cidr = x, "Adresse du réseau et préfixe, par exemple 10.60.1.0/24."), 1);
                Put(row, Box(sub.Gateway, x => sub.Gateway = x.Length == 0 ? null : x, "Passerelle, l'adresse du routeur sur ce sous-réseau. Vide : " + (a != 0 ? Cidr.Format(c.Addr + 1) : "la première adresse") + "."), 2);
                Put(row, Box(sub.DhcpStart, x => sub.DhcpStart = x.Length == 0 ? null : x, "Début de la plage DHCP. Vide : " + (a != 0 ? Cidr.Format(a) : "automatique") + "."), 3);
                Put(row, Box(sub.DhcpEnd, x => sub.DhcpEnd = x.Length == 0 ? null : x, "Fin de la plage DHCP. Vide : " + (b != 0 ? Cidr.Format(b) : "automatique") + "."), 4);
                Put(row, new Button { Content = "", Style = S("Btn.Icon"), ToolTip = "Retirer ce sous-réseau" }, 5).Click += (s, e) =>
                {
                    v.Subnets.Remove(sub);
                    Changed();
                    Render();
                };
                p.Children.Add(row);
                var opts = new WrapPanel { Margin = new Thickness(70, 4, 0, 0) };
                opts.Children.Add(Check("DHCP", sub.Dhcp, x => sub.Dhcp = x, "Sans DHCP, seules les adresses réservées sont distribuées."));
                opts.Children.Add(Check("SNAT vers Internet", sub.Snat, x => sub.Snat = x, "Le routeur masque ce sous-réseau derrière son adresse de sortie, comme l'option SNAT de Proxmox."));
                if (a != 0)
                {
                    opts.Children.Add(Label("passerelle " + Cidr.Format(Sdn.GatewayOf(sub, c)) + " · DHCP " + Cidr.Format(a) + " à " + Cidr.Format(b)));
                }
                p.Children.Add(opts);
            }
            p.Children.Add(Knob("Ajouter un sous-réseau", (s, e) =>
            {
                v.Subnets.Add(new SdnSubnet { Cidr = Sdn.FreeSubnet(Sdn.Ranges(z).Concat(_snap.HostSubnets)).ToString() });
                Changed();
                Render();
            }, "Btn.Ghost", 6));
            _body.Children.Add(Tile(p));
        }

        private void AddVnet(SdnZone z)
        {
            var v = new SdnVnet { Id = Sdn.FreeVnetId(z), Tag = Sdn.FreeTag(z) };
            v.Subnets.Add(new SdnSubnet { Cidr = Sdn.FreeSubnet(Sdn.Ranges(z).Concat(_snap.HostSubnets)).ToString() });
            z.Vnets.Add(v);
            Changed();
            Render();
        }

        private async Task RemoveVnet(SdnZone z, SdnVnet v)
        {
            var on = Sdn.Members(z, _snap).Where(m => m.Vnet == v).Select(m => m.Vm.Name).Distinct().ToList();
            if (on.Count > 0 && !await Dlg.Confirm("Supprimer le réseau " + v.Id, string.Join(", ", on) + " y " + (on.Count > 1 ? "sont rattachées" : "est rattachée") + " : " + (on.Count > 1 ? "elles perdront" : "elle perdra") + " adresse et nom après Appliquer.", "Supprimer", Risk.Danger))
            {
                return;
            }
            z.Vnets.Remove(v);
            Changed();
            Render();
        }

        private void Members(SdnZone z, List<SdnMember> members)
        {
            var p = new StackPanel();
            var shown = members.Where(m => !m.Router).OrderBy(m => m.Vm.Name).ToList();
            if (shown.Count == 0)
            {
                p.Children.Add(Note("Aucune VM sur la zone. Rattachez-en une : elle reçoit une carte sur le réseau choisi, une adresse du DHCP et son nom dans " + z.Domain + ".", "T.Body", 0));
            }
            foreach (var m in shown)
            {
                var mac = Sdn.NormalizeMac(m.Nic.Mac);
                var lease = _leases.FirstOrDefault(l => l.Mac == mac);
                var host = z.Hosts.FirstOrDefault(h => h.Mac == mac);
                var g = Cols(0, 130, 120, 36);
                var info = new StackPanel();
                info.Children.Add(new TextBlock { Text = m.Vm.Name + " · " + (m.Vnet?.Id ?? "hors réseau (VLAN " + m.Nic.Vlan + ")"), Style = S("T.Body"), FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });
                info.Children.Add(new TextBlock { Text = Sdn.HostName(z, m, members) + "." + z.Domain + " · " + (lease?.Ip ?? m.Nic.Ip ?? "adresse inconnue") + " · " + Sdn.ColonMac(mac), Style = S("T.Label"), TextTrimming = TextTrimming.CharacterEllipsis });
                Put(g, info, 0);
                Put(g, Box(host?.Name, x => SetHost(z, mac, x, null, true), "Nom DNS de cette carte. Vide : le nom de la VM."), 1);
                Put(g, Box(host?.Ip, x => SetHost(z, mac, null, x, false), "Adresse réservée par le DHCP. Vide : une adresse de la plage."), 2);
                Put(g, new Button { Content = "", Style = S("Btn.Icon"), ToolTip = "Détacher de la zone", IsEnabled = !_busy }, 3).Click += (s, e) => _ = Detach(z, m);
                g.Margin = new Thickness(0, 6, 0, 0);
                p.Children.Add(g);
            }

            var vms = _snap.Vms.Where(v => v.Id != z.RouterId).OrderBy(v => v.Name).ToList();
            var vnets = z.Vnets.Where(v => v.Subnets.Count > 0).OrderBy(v => v.Tag).ToList();
            if (vms.Count > 0 && vnets.Count > 0)
            {
                var add = Cols(0, 110, 0, 110);
                add.Margin = new Thickness(0, 12, 0, 0);
                var vmBox = Put(add, new ComboBox { ItemsSource = vms.Select(v => v.Name + " · " + v.StateText).ToList(), SelectedIndex = 0, Margin = new Thickness(0, 0, 6, 0) }, 0);
                var netBox = Put(add, new ComboBox { ItemsSource = vnets.Select(v => v.Id).ToList(), SelectedIndex = 0, Margin = new Thickness(0, 0, 6, 0) }, 1);
                var modeBox = Put(add, new ComboBox { Margin = new Thickness(0, 0, 6, 0) }, 2);
                var go = Put(add, new Button { Content = "Rattacher", Style = S("Btn.Primary"), IsEnabled = !_busy }, 3);
                void Modes()
                {
                    var vm = vmBox.SelectedIndex >= 0 ? vms[vmBox.SelectedIndex] : null;
                    var nics = vm == null ? new List<VmNic>() : _snap.Nics.Where(n => n.Vm == vm.Id && n.Switch != z.SwitchId).ToList();
                    modeBox.ItemsSource = new[] { "Ajouter une carte" }.Concat(nics.Select(n => "Déplacer « " + n.Name + " »" + (n.Ip != null ? " (" + n.Ip + ")" : ""))).ToList();
                    modeBox.Tag = nics;
                    modeBox.SelectedIndex = 0;
                }
                vmBox.SelectionChanged += (s, e) => Modes();
                Modes();
                go.Click += async (s, e) =>
                {
                    if (_dirty && !SaveEdit())
                    {
                        return;
                    }
                    var vm = vms[vmBox.SelectedIndex];
                    var v = vnets[netBox.SelectedIndex];
                    var move = modeBox.SelectedIndex > 0 ? ((List<VmNic>)modeBox.Tag)[modeBox.SelectedIndex - 1] : null;
                    if (move != null && !await Dlg.Confirm("Déplacer la carte de " + vm.Name,
                        "La carte « " + move.Name + " » quitte son réseau actuel pour " + v.Id + (move.Ip != null ? " : " + move.Ip + " ne répondra plus, et Vigie ne joindra cette VM que si une autre carte la relie à l'hôte." : "."),
                        "Déplacer", Risk.Caution))
                    {
                        return;
                    }
                    await Run("Rattachement de " + vm.Name + " à " + v.Id, (log, ct) => SdnRun.Attach(Stored, vm, Stored.Vnets.First(x => x.Id == v.Id), move, log, ct));
                };
                p.Children.Add(add);
                p.Children.Add(Note("Une VM créée par Vigie reçoit aussi le DHCP sur sa nouvelle carte ; ailleurs, activez-le dans l'invité. Une carte déplacée garde son interface : redémarrez la VM si elle garde son ancienne adresse.", "T.Label"));
            }
            else if (vnets.Count == 0)
            {
                p.Children.Add(Note("Ajoutez un réseau avec un sous-réseau pour y rattacher des VM.", "T.Label"));
            }
            _body.Children.Add(Tile(p));
        }

        private void SetHost(SdnZone z, string mac, string name, string ip, bool isName)
        {
            var h = z.Hosts.FirstOrDefault(x => x.Mac == mac);
            if (h == null)
            {
                z.Hosts.Add(h = new SdnHost { Mac = mac });
            }
            if (isName)
            {
                h.Name = string.IsNullOrEmpty(name) ? null : name.ToLowerInvariant();
            }
            else
            {
                h.Ip = string.IsNullOrEmpty(ip) ? null : ip;
            }
            // Sans nom choisi, la réservation garde le nom de la VM.
            if (h.Name == null && h.Ip != null)
            {
                var m = Sdn.Members(z, _snap).FirstOrDefault(x => Sdn.NormalizeMac(x.Nic.Mac) == mac);
                if (m != null)
                {
                    z.Hosts.Remove(h);
                    h.Name = Sdn.HostName(z, m, Sdn.Members(z, _snap));
                    z.Hosts.Add(h);
                }
            }
            if (h.Name == null && h.Ip == null)
            {
                z.Hosts.Remove(h);
            }
        }

        private void Records(SdnZone z)
        {
            var p = new StackPanel();
            p.Children.Add(Note("Noms ajoutés à " + z.Domain + " sans VM derrière : un NAS, une imprimante, un service hébergé ailleurs.", "T.Body", 0));
            foreach (var r in z.Records.ToList())
            {
                var g = Cols(0, 160, 36);
                g.Margin = new Thickness(0, 6, 0, 0);
                Put(g, Box(r.Name, x => r.Name = x.ToLowerInvariant(), "Nom, sans le domaine."), 0);
                Put(g, Box(r.Ip, x => r.Ip = x, "Adresse IPv4."), 1);
                Put(g, new Button { Content = "", Style = S("Btn.Icon"), ToolTip = "Retirer" }, 2).Click += (s, e) =>
                {
                    z.Records.Remove(r);
                    Changed();
                    Render();
                };
                p.Children.Add(g);
            }
            p.Children.Add(Knob("Ajouter un nom", (s, e) =>
            {
                var first = Sdn.Ranges(z).FirstOrDefault();
                z.Records.Add(new SdnRecord { Name = "nom" + (z.Records.Count + 1), Ip = first.Bits > 0 ? first.Host(20 + (uint)z.Records.Count) : "10.60.1.20" });
                Changed();
                Render();
            }, "Btn.Ghost", 6));
            _body.Children.Add(Tile(p));
        }

        // ---------- Gestes ----------

        private bool SaveEdit()
        {
            if (_edit == null)
            {
                return false;
            }
            var copy = Sdn.Clone(_edit);
            var bad = Sdn.Check(copy, Sdn.Store.Zones.Where(x => x.Id != _editOf));
            if (bad != null)
            {
                Toast.Show(bad, ToastKind.Warn);
                Render();
                return false;
            }
            var i = Sdn.Store.Zones.FindIndex(x => x.Id == _editOf);
            if (i < 0)
            {
                return false;
            }
            Sdn.Store.Zones[i] = copy;
            Sdn.Save();
            Journal.Note("Zone SDN " + copy.Id + " enregistrée", Json.Write(copy));
            _editOf = copy.Id;
            _edit = Sdn.Clone(copy);
            _dirty = false;
            FillZones();
            Render();
            return true;
        }

        private async Task ApplyZone()
        {
            if (_dirty && !SaveEdit())
            {
                return;
            }
            await Run("Application de la zone " + _editOf, (log, ct) => SdnRun.Apply(Stored, log, ct));
        }

        private async Task CreateRouter(SdnZone z, string folder)
        {
            if (_dirty && !SaveEdit())
            {
                return;
            }
            if (!await Dlg.Confirm("Créer la VM DNS de " + z.Id,
                "Vigie télécharge l'image Debian 13 officielle (environ 350 Mo, empreinte contrôlée), crée « " + SdnRun.RouterName(z) + " » dans " + folder + ", la démarre puis y installe dnsmasq et nftables. Compter quelques minutes.",
                "Créer", Risk.Caution))
            {
                return;
            }
            await Run("VM DNS de la zone " + z.Id, (log, ct) => SdnRun.CreateRouter(Stored, folder, log, null, ct));
        }

        private async Task Detach(SdnZone z, SdnMember m)
        {
            if (_dirty && !SaveEdit())
            {
                return;
            }
            if (!await Dlg.Confirm("Détacher " + m.Vm.Name, "Sa carte « " + m.Nic.Name + " » quitte la zone " + z.Id + " : la VM y perd son adresse et son nom.", "Détacher", Risk.Caution))
            {
                return;
            }
            await Run("Détachement de " + m.Vm.Name, (log, ct) => SdnRun.Detach(Stored, m, log, ct));
        }

        private async Task DeleteZone()
        {
            var z = Stored;
            if (z == null)
            {
                return;
            }
            var members = Sdn.Members(z, _snap).Where(m => !m.Router).Select(m => m.Vm.Name).Distinct().ToList();
            if (!await Dlg.Confirm("Supprimer la zone " + z.Id,
                "Le commutateur « " + z.SwitchName + " » est supprimé" + (members.Count > 0 ? " et " + string.Join(", ", members) + " en " + (members.Count > 1 ? "sont débranchées" : "est débranchée") : "") + ". La VM DNS reste : supprimez-la dans l'onglet Machines virtuelles si elle ne sert plus.",
                "Supprimer", Risk.Danger))
            {
                return;
            }
            _busy = true;
            try
            {
                var error = await SdnRun.Delete(z);
                if (error != null)
                {
                    Toast.Show("Suppression impossible : " + error, ToastKind.Error);
                    return;
                }
                Toast.Show("Zone " + z.Id + " supprimée.", ToastKind.Success);
                _editOf = null;
                _edit = null;
                _dirty = false;
            }
            finally
            {
                _busy = false;
            }
            await Refresh();
        }

        /// <summary>Geste long, tracé dans la Boîte noire et annulable depuis elle. L'écran est relu à la fin, réussite ou non.</summary>
        private async Task Run(string title, Func<Action<string>, CancellationToken, Task<string>> work)
        {
            if (_busy || Stored == null)
            {
                return;
            }
            _busy = true;
            Render();
            var entry = Journal.Begin(title, true, false);
            _cts = entry.Cancel ?? new CancellationTokenSource();
            Toast.Show(title + "…", ToastKind.Info);
            string error;
            try
            {
                error = await work(line => entry.Append(line), _cts.Token);
            }
            catch (OperationCanceledException)
            {
                error = "Interrompu.";
            }
            catch (Exception ex) when (ex is ArgumentException || ex is System.IO.IOException || ex is UnauthorizedAccessException || ex is InvalidOperationException
                || ex is System.Net.Http.HttpRequestException || ex is IsoRefused || ex is System.IO.InvalidDataException)
            {
                error = ex.Message;
            }
            if (error != null)
            {
                entry.Append(error);
            }
            entry.Level = error == null ? JournalLevel.Success : error == "Interrompu." ? JournalLevel.Warning : JournalLevel.Error;
            Toast.Show(error == null ? title + " : fait." : title + " : " + error, error == null ? ToastKind.Success : ToastKind.Error);
            _busy = false;
            _edit = Stored == null ? null : Sdn.Clone(Stored);
            _dirty = false;
            await Refresh();
            if (error == null && Stored?.RouterId != null)
            {
                await ReadLeases();
            }
        }

        private async Task ReadLeases()
        {
            var z = Stored;
            if (z == null)
            {
                return;
            }
            var (leases, error) = await SdnRun.Leases(z);
            if (Stored != z)
            {
                return;
            }
            _leases = leases;
            _leaseError = error;
            Render();
        }

        private void CopyRouterScript(SdnZone z, List<SdnMember> members, VmNic up)
        {
            try
            {
                if (up == null || z.RouterMac == null)
                {
                    Toast.Show("Adresses MAC du routeur pas encore connues : appliquez la zone d'abord.", ToastKind.Warn);
                    return;
                }
                Clipboard.SetText("#!/bin/sh\n# Configuration du routeur de la zone " + z.Id + " écrite par Vigie. À lancer en root dans une Debian ou Ubuntu.\n" + Sdn.RouterScript(z, members, up.Mac, z.RouterMac));
                Toast.Show("Script du routeur copié.", ToastKind.Success);
            }
            catch (Exception ex) when (ex is ArgumentException || ex is System.Runtime.InteropServices.COMException)
            {
                Toast.Show(ex.Message, ToastKind.Warn);
            }
        }

        private void ExportProxmox()
        {
            if (_edit == null)
            {
                return;
            }
            var bad = Sdn.Check(Sdn.Clone(_edit), Sdn.Store.Zones.Where(x => x.Id != _editOf));
            if (bad != null)
            {
                Toast.Show(bad, ToastKind.Warn);
                return;
            }
            try
            {
                Clipboard.SetText(Sdn.ProxmoxExport(_edit));
                Toast.Show("Commandes pvesh de la zone copiées : à relire puis lancer sur un nœud Proxmox VE.", ToastKind.Success);
            }
            catch (System.Runtime.InteropServices.COMException)
            {
                Toast.Show("Presse-papiers occupé, réessayez.", ToastKind.Warn);
            }
        }
    }
}

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using Vigie.Core;
using Vigie.Core.Virt;

namespace Vigie.Views.Pages
{
    /// <summary>Réglages fins du schéma : pont sur une carte physique, cartes des VM, adresse dans l'invité et ports ouverts au réseau local.</summary>
    public partial class NetPanel
    {
        private static readonly TimeSpan GuestNetEvery = TimeSpan.FromMinutes(1);
        private readonly Dictionary<Guid, GuestNetState> _guestNets = new Dictionary<Guid, GuestNetState>();
        private readonly Dictionary<Guid, DateTime> _guestNetRead = new Dictionary<Guid, DateTime>();

        // ---------- Pont ----------

        private void OnAddBridge(object s, RoutedEventArgs e) => OnAdd(NetKind.External, "Pont");

        private void AddBridgeChoice(NetInfo net)
        {
            Detail.Children.Add(Note("Carte physique", "T.Label", 10));
            var pick = new ComboBox { Margin = new Thickness(0, 4, 0, 0) };
            var free = _snap.Adapters.Where(a => !a.Bridged).OrderByDescending(a => a.Up).ThenBy(a => a.Wifi).ToList();
            foreach (var a in free)
            {
                pick.Items.Add(a.Text);
            }
            pick.SelectedIndex = free.FindIndex(a => a.Index == net.Adapter);
            pick.SelectionChanged += (s, e) =>
            {
                if (pick.SelectedIndex < 0)
                {
                    return;
                }
                net.Adapter = free[pick.SelectedIndex].Index;
                Rebuild();
            };
            Detail.Children.Add(pick);
            Detail.Children.Add(Note(free.Count == 0
                ? "Aucune carte disponible : chacune porte déjà un pont."
                : "Les VM branchées ici reçoivent une adresse de votre box, comme un appareil de plus sur le réseau local. Windows passe par la même carte, via une carte virtuelle."));
        }

        // ---------- Cartes d'une VM ----------

        private void AddCards(VmInfo vm)
        {
            var nets = NetPlanner.AllNets(_snap, _draft).Where(n => !_draft.DeleteNets.Contains(n.Id)).ToList();
            if (nets.Count == 0)
            {
                return;
            }
            Detail.Children.Add(Note("Ajouter une carte réseau", "T.Label", 12));
            var row = new Grid { Margin = new Thickness(0, 4, 0, 0) };
            row.ColumnDefinitions.Add(new ColumnDefinition());
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var pick = new ComboBox();
            foreach (var n in nets)
            {
                pick.Items.Add(n.Name);
            }
            pick.SelectedIndex = 0;
            var add = new Button { Content = "Ajouter", Style = (Style)Application.Current.FindResource("Btn"), Margin = new Thickness(8, 0, 0, 0) };
            add.Click += (s, e) =>
            {
                var net = nets[pick.SelectedIndex];
                _draft.AddLinks.Add(new KeyValuePair<Guid, Guid>(vm.Id, net.Id));
                _draft.NewCards.Add(NetDraft.CardKey(vm.Id, net.Id));
                Changed();
            };
            Grid.SetColumn(add, 1);
            row.Children.Add(pick);
            row.Children.Add(add);
            Detail.Children.Add(row);
            Detail.Children.Add(Note(vm.Generation == 1 && !vm.Off
                ? "Génération 1 : la carte s'ajoute VM arrêtée."
                : "Une VM de génération 2 reçoit sa carte à chaud. L'invité la voit comme une nouvelle interface, à régler depuis son lien.", "T.Label"));
        }

        // ---------- Réglages Hyper-V d'une carte ----------

        private void AddNicSettings(NetLink link)
        {
            var nic = link.Nic;
            _draft.NicEdits.TryGetValue(nic.Id, out var pending);
            Detail.Children.Add(Note("Carte (Hyper-V, à chaud)", "T.Label", 12));

            var name = Field("Nom", pending?.Rename ?? nic.Name, "Nom de la carte dans Hyper-V.");
            var vlan = Field("VLAN", ((pending?.Vlan ?? nic.Vlan) is int v && v > 0 ? v.ToString() : ""), "Laisser vide : aucun VLAN. De 1 à 4094.");
            var max = Field("Débit max", ((pending?.MaxMbps ?? nic.MaxMbps) is long m && m > 0 ? m.ToString() : ""), "En Mbit/s. Vide : sans limite. Évite qu'une VM sature le réseau de l'hôte.");
            var guards = new CheckBox
            {
                Content = "Bloquer DHCP et annonces de routeur venant de la VM",
                IsChecked = pending?.Guards ?? nic.Guards,
                Margin = new Thickness(0, 8, 0, 0),
                ToolTip = "Une VM compromise ou mal réglée ne peut plus se faire passer pour le serveur DHCP ou la passerelle des autres machines."
            };
            Detail.Children.Add(guards);

            Detail.Children.Add(Knob("Retenir ces réglages", (s, e) =>
            {
                var edit = new NicEdit();
                var newName = name.Text.Trim();
                if (newName != nic.Name)
                {
                    if (!HyperV.IsValidLabel(newName))
                    {
                        Toast.Show("Nom refusé : lettres, chiffres, espace, point, tiret et souligné.", ToastKind.Error);
                        return;
                    }
                    edit.Rename = newName;
                }
                if (!ReadInt(vlan.Text, 0, 4094, out var vl))
                {
                    Toast.Show("VLAN refusé : de 1 à 4094, ou vide.", ToastKind.Error);
                    return;
                }
                if (vl != nic.Vlan)
                {
                    edit.Vlan = vl;
                }
                if (!ReadInt(max.Text, 0, 100000, out var mb))
                {
                    Toast.Show("Débit refusé : de 1 à 100000 Mbit/s, ou vide.", ToastKind.Error);
                    return;
                }
                if (mb != nic.MaxMbps)
                {
                    edit.MaxMbps = mb;
                }
                if (guards.IsChecked != nic.Guards)
                {
                    edit.Guards = guards.IsChecked == true;
                }
                if (edit.Empty)
                {
                    _draft.NicEdits.Remove(nic.Id);
                }
                else
                {
                    _draft.NicEdits[nic.Id] = edit;
                }
                System.Windows.Input.Keyboard.ClearFocus();
                Changed();
            }));
        }

        private TextBox Field(string label, string value, string tip, Panel into = null)
        {
            var g = new Grid { Margin = new Thickness(0, 6, 0, 0) };
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(92) });
            g.ColumnDefinitions.Add(new ColumnDefinition());
            g.Children.Add(new TextBlock { Text = label, Style = (Style)Application.Current.FindResource("T.Label"), VerticalAlignment = VerticalAlignment.Center });
            var box = new TextBox { Text = value ?? "", ToolTip = tip };
            Grid.SetColumn(box, 1);
            g.Children.Add(box);
            (into ?? Detail).Children.Add(g);
            return box;
        }

        private static bool ReadInt(string text, long min, long max, out int value)
        {
            value = 0;
            text = (text ?? "").Trim();
            if (text.Length == 0)
            {
                return true;
            }
            return int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out value) && value >= min && value <= max;
        }

        // ---------- Adresse dans l'invité ----------

        /// <summary>Lecture par SSH, à son rythme : la configuration d'un invité change rarement.</summary>
        private async Task ReadGuestNet(Guid vm, bool force = false)
        {
            if (!force && _guestNetRead.TryGetValue(vm, out var at) && DateTime.UtcNow - at < GuestNetEvery)
            {
                return;
            }
            _guestNetRead[vm] = DateTime.UtcNow;
            var ip = _snap.Nics.Where(n => n.Vm == vm).Select(n => n.Ip).FirstOrDefault(x => x != null);
            var user = VmNet.SshUser(vm);
            if (ip == null || string.IsNullOrEmpty(user) || !DockerProbe.SshAvailable)
            {
                return;
            }
            try
            {
                var r = await DockerProbe.RunPinned(ip, user, GuestNet.Remote(GuestNet.ProbeScript, false), VmKeys.Options(vm), 12);
                _guestNets[vm] = r.Code == 255 || r.Canceled
                    ? new GuestNetState { Problem = "SSH refusé : autorisez Vigie dans le panneau Paquets de la VM." }
                    : GuestNet.Parse(r.Out);
            }
            catch (ArgumentException ex)
            {
                _guestNets[vm] = new GuestNetState { Problem = ex.Message };
            }
            _snap.GuestNets[vm] = _guestNets[vm];
        }

        private void AddGuestIp(NetLink link)
        {
            var nic = link.Nic;
            var vm = Vm(link.Vm);
            var net = Net(link.Net);
            Detail.Children.Add(Note("Adresse dans la VM", "T.Label", 12));

            if (string.IsNullOrEmpty(VmNet.SshUser(vm.Id)))
            {
                Detail.Children.Add(Note("Renseignez le compte SSH de la VM (sélectionnez-la) : Vigie règle l'adresse de l'intérieur, par clé."));
                return;
            }
            _snap.GuestNets.TryGetValue(vm.Id, out var g);
            var card = NetPlanner.GuestCard(_snap, nic);
            if (vm.Running && (g == null || !g.Read))
            {
                Detail.Children.Add(Note(g?.Problem ?? "Lecture de la configuration de la VM…"));
                if (g == null)
                {
                    _ = ReadGuestNet(vm.Id).ContinueWith(_ => ShowDetail(), TaskScheduler.FromCurrentSynchronizationContext());
                }
            }
            else if (card != null)
            {
                Detail.Children.Add(Row("Interface", card.Name + (card.Addrs.Count > 0 ? " · " + string.Join(", ", card.Addrs) : "")));
                Detail.Children.Add(Row("Gérée par", g.ManagerText));
            }

            _draft.GuestIps.TryGetValue(nic.Id, out var wanted);
            var mode = new ComboBox { Margin = new Thickness(0, 6, 0, 0) };
            mode.Items.Add("Inchangée");
            mode.Items.Add("Automatique (DHCP)");
            mode.Items.Add("Fixe");
            mode.SelectedIndex = wanted == null ? 0 : wanted.Dhcp ? 1 : 2;
            Detail.Children.Add(mode);

            var fixedPanel = new StackPanel { Visibility = mode.SelectedIndex == 2 ? Visibility.Visible : Visibility.Collapsed };
            Detail.Children.Add(fixedPanel);

            // Valeurs proposées : une adresse haute libre, la passerelle de Windows seulement sur la carte qui porte la route par défaut.
            var defaultRoute = card != null && g?.DefaultDev == card.Name || _snap.Nics.Count(n => n.Vm == vm.Id && n.Switch != null) == 1;
            string ipText = wanted != null && !wanted.Dhcp ? Cidr.Format(wanted.Ip) + "/" + wanted.Bits
                : NetPlanner.SuggestIp(_snap, _draft, net) is uint free && net.Subnet is Cidr c ? Cidr.Format(free) + "/" + c.Bits : "";
            string gwText = wanted != null && !wanted.Dhcp ? (wanted.Gateway != 0 ? Cidr.Format(wanted.Gateway) : "")
                : net.HostOnIt && defaultRoute && net.Subnet is Cidr c2 ? c2.Gateway : "";
            string dnsText = wanted != null && !wanted.Dhcp ? string.Join(", ", wanted.Dns.Select(Cidr.Format))
                : net.Kind == NetKind.Nat && defaultRoute ? gwText : "";

            var ipBox = Field("Adresse", ipText, "Adresse/préfixe, par exemple 10.42.1.200/24.", fixedPanel);
            var gwBox = Field("Passerelle", gwText, "Vide sur une seconde carte : elle garderait sinon la route par défaut.", fixedPanel);
            var dnsBox = Field("DNS", dnsText, "Une ou deux adresses, séparées par une virgule.", fixedPanel);

            mode.SelectionChanged += (s, e) => fixedPanel.Visibility = mode.SelectedIndex == 2 ? Visibility.Visible : Visibility.Collapsed;

            Detail.Children.Add(Knob("Retenir l'adresse", (s, e) =>
            {
                if (mode.SelectedIndex == 0)
                {
                    _draft.GuestIps.Remove(nic.Id);
                    Changed();
                    return;
                }
                var ip = new GuestIp { Dhcp = mode.SelectedIndex == 1 };
                if (!ip.Dhcp)
                {
                    var parts = ipBox.Text.Trim().Split('/');
                    if (parts.Length != 2 || !Cidr.TryParseIp(parts[0], out ip.Ip) || !int.TryParse(parts[1], out ip.Bits))
                    {
                        Toast.Show("Adresse refusée : écrivez-la avec son préfixe, par exemple 10.42.1.200/24.", ToastKind.Error);
                        return;
                    }
                    if (gwBox.Text.Trim().Length > 0 && !Cidr.TryParseIp(gwBox.Text.Trim(), out ip.Gateway))
                    {
                        Toast.Show("Passerelle refusée.", ToastKind.Error);
                        return;
                    }
                    foreach (var d in dnsBox.Text.Split(new[] { ',', ' ', ';' }, StringSplitOptions.RemoveEmptyEntries).Take(3))
                    {
                        if (!Cidr.TryParseIp(d, out var dns))
                        {
                            Toast.Show("DNS refusé : " + d, ToastKind.Error);
                            return;
                        }
                        ip.Dns.Add(dns);
                    }
                    var error = ip.Check(net.Subnet);
                    if (error != null)
                    {
                        Toast.Show(error, ToastKind.Error);
                        return;
                    }
                    Repoint(vm.Id, nic, Cidr.Format(ip.Ip));
                }
                _draft.GuestIps[nic.Id] = ip;
                System.Windows.Input.Keyboard.ClearFocus();
                Changed();
            }));
            Detail.Children.Add(Note("Vigie applique le réglage puis revient le confirmer. Sans confirmation sous deux minutes, la VM reprend seule son ancienne configuration.", "T.Label"));
        }

        /// <summary>Les ports ouverts vers l'ancienne adresse suivent la VM.</summary>
        private void Repoint(Guid vm, VmNic nic, string ip)
        {
            foreach (var f in _snap.Forwards.Where(f => f.Vm == vm && f.To == nic.Ip && f.To != ip))
            {
                _draft.AddForwards.RemoveAll(a => a.Key == f.Key);
                _draft.AddForwards.Add(new PortForward { Listen = f.Listen, Port = f.Port, To = ip, ToPort = f.ToPort, Vm = vm });
            }
            foreach (var f in _draft.AddForwards.Where(f => f.Vm == vm && f.To == nic.Ip))
            {
                f.To = ip;
            }
        }

        // ---------- Ports ouverts sur l'hôte ----------

        private IEnumerable<PortForward> ForwardsOf(Func<PortForward, bool> where) =>
            _snap.Forwards.Where(f => _draft.AddForwards.All(a => a.Key != f.Key)).Concat(_draft.AddForwards).Where(where);

        private void AddForwards(Func<PortForward, bool> where, List<VmNic> targets)
        {
            Detail.Children.Add(Note("Ouvert au réseau de l'hôte", "T.Label", 12));
            var list = ForwardsOf(where).OrderBy(f => f.Port).ToList();
            if (list.Count == 0)
            {
                Detail.Children.Add(Note("Aucun port. Une VM de réseau NAT n'est joignable que depuis l'hôte : ouvrez-lui un port pour les autres appareils."));
            }
            foreach (var f in list)
            {
                var removing = _draft.RemoveForwards.Contains(f.Key);
                var adding = _draft.AddForwards.Contains(f);
                var g = new Grid { Margin = new Thickness(0, 4, 0, 0) };
                g.ColumnDefinitions.Add(new ColumnDefinition());
                g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                g.Children.Add(new TextBlock
                {
                    Text = f.Text + (adding ? "  (à créer)" : removing ? "  (à fermer)" : ""),
                    Style = (Style)Application.Current.FindResource("T.Body"),
                    TextWrapping = TextWrapping.Wrap,
                    VerticalAlignment = VerticalAlignment.Center
                });
                var x = new Button { Content = removing ? "" : "", Style = (Style)Application.Current.FindResource("Btn.Icon"), ToolTip = removing ? "Garder" : "Fermer ce port" };
                x.Click += (s, e) =>
                {
                    if (adding)
                    {
                        _draft.AddForwards.Remove(f);
                    }
                    else if (!_draft.RemoveForwards.Remove(f.Key))
                    {
                        _draft.RemoveForwards.Add(f.Key);
                    }
                    Changed();
                };
                Grid.SetColumn(x, 1);
                g.Children.Add(x);
                Detail.Children.Add(g);
            }

            targets = targets.Where(n => n.Ip != null || _draft.GuestIps.ContainsKey(n.Id)).ToList();
            if (targets.Count == 0)
            {
                return;
            }

            var pick = new ComboBox { Margin = new Thickness(0, 8, 0, 0) };
            foreach (var n in targets)
            {
                pick.Items.Add(Vm(n.Vm)?.Name + " · " + TargetIp(n));
            }
            pick.SelectedIndex = 0;
            Detail.Children.Add(pick);
            var vmPort = Field("Port de la VM", "80", "Port du service dans la VM, en TCP.");
            var hostPort = Field("Port de l'hôte", "8080", "Port ouvert sur Windows, que les autres appareils appelleront.");
            var scope = new ComboBox { Margin = new Thickness(0, 6, 0, 0) };
            scope.Items.Add("Réseau local (pare-feu : sous-réseau local, profils Privé et Domaine)");
            scope.Items.Add("Cet ordinateur seulement (127.0.0.1)");
            scope.SelectedIndex = 0;
            Detail.Children.Add(scope);
            Detail.Children.Add(Knob("Ajouter la redirection", (s, e) =>
            {
                if (!ReadInt(vmPort.Text, 1, 65535, out var to) || to == 0 || !ReadInt(hostPort.Text, 1, 65535, out var port) || port == 0)
                {
                    Toast.Show("Ports refusés : de 1 à 65535.", ToastKind.Error);
                    return;
                }
                var nic = targets[pick.SelectedIndex];
                _draft.AddForwards.Add(new PortForward { Listen = scope.SelectedIndex == 0 ? 0u : 0x7F000001u, Port = port, To = TargetIp(nic), ToPort = to, Vm = nic.Vm });
                System.Windows.Input.Keyboard.ClearFocus();
                Changed();
            }));
            Detail.Children.Add(Note("TCP seulement. Relais par le service Assistance IP de Windows ; ouverture et fermeture demandent l'élévation.", "T.Label"));
        }

        private string TargetIp(VmNic n) => _draft.GuestIps.TryGetValue(n.Id, out var g) && !g.Dhcp ? Cidr.Format(g.Ip) : n.Ip;
    }
}

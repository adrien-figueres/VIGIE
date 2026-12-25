using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Threading;
using Vigie.Core;
using Vigie.Visual;

namespace Vigie.Views.Pages
{
    public partial class NetworkPage : UserControl, IPage
    {
        private const int Span = 60;
        private const string Internet = "1.1.1.1";

        private readonly double[] _rx = new double[Span], _tx = new double[Span];
        private readonly Stopwatch _rate = new Stopwatch();
        private readonly ObservableCollection<LanHost> _lan = new ObservableCollection<LanHost>();
        private readonly ObservableCollection<ConnRow> _conn = new ObservableCollection<ConnRow>();
        private readonly List<TraceHop> _hops = new List<TraceHop>();
        private readonly DispatcherTimer _connTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        private readonly ListCollectionView _connView, _lanView;

        private List<NicInfo> _nics = new List<NicInfo>();
        private List<NetSubnet> _subnets = new List<NetSubnet>();
        private NicInfo _sel;
        private string _connProcess;
        private bool _nicsLoaded, _subnetsLoaded, _connLoaded, _connBusy, _visible, _syncing;
        private long _lastRx = -1, _lastTx;
        private CancellationTokenSource _pingCts, _traceCts, _scanCts, _portCts, _speedCts;
        private readonly SpeedPlan _speedPlan = new SpeedPlan();
        private double[] _spdDown, _spdUp;
        private int _spdFill;
        private bool _traceAgain;
        private string _sshUser;

        public NetworkPage()
        {
            InitializeComponent();

            AdminBanner.Visibility = Elevation.IsAdmin ? Visibility.Collapsed : Visibility.Visible;
            ConfigBody.IsEnabled = Elevation.IsAdmin;
            RxSpark.Values = _rx;
            TxSpark.Values = _tx;

            AddDnsButton("Automatique (DHCP)", null);
            foreach (var p in NetTools.DnsPresets)
            {
                AddDnsButton(p.Label, p.Servers);
            }

            _lanView = (ListCollectionView)CollectionViewSource.GetDefaultView(_lan);
            _lanView.SortDescriptions.Add(new SortDescription(nameof(LanHost.Key), ListSortDirection.Ascending));
            LanGrid.ItemsSource = _lanView;

            _connView = (ListCollectionView)CollectionViewSource.GetDefaultView(_conn);
            _connView.SortDescriptions.Add(new SortDescription(nameof(ConnRow.Process), ListSortDirection.Ascending));
            _connView.Filter = ConnMatches;
            ConnGrid.ItemsSource = _connView;
            _connTimer.Tick += async (s, e) => await RefreshConnections();

            TraceList.Visibility = Visibility.Collapsed;
            PingIdle();
            ShowSpeedPlan();
        }

        public void OnEnter()
        {
            _visible = true;
            Telemetry.Tick -= Pulse;
            Telemetry.Tick += Pulse;
            if (!_nicsLoaded)
            {
                _nicsLoaded = true;
                _ = LoadNics();
            }
            Ensure();
        }

        public void OnLeave()
        {
            _visible = false;
            Telemetry.Tick -= Pulse;
            _connTimer.Stop();
            StopPing();
            _traceAgain = false;
            _traceCts?.Cancel();
            _scanCts?.Cancel();
            _portCts?.Cancel();
            _speedCts?.Cancel();
        }

        private void OnTab(object s, SelectionChangedEventArgs e)
        {
            if (e.Source == Tabs)
            {
                Ensure();
            }
        }

        /// <summary>Chargement à la première ouverture de chaque onglet ; le rafraîchissement auto ne vit que sur le sien.</summary>
        private void Ensure()
        {
            if (!_visible)
            {
                return;
            }
            if (Tabs.SelectedIndex == 2 && !_subnetsLoaded)
            {
                _subnetsLoaded = true;
                _ = LoadSubnets();
            }
            if (Tabs.SelectedIndex == 3)
            {
                if (!_connLoaded)
                {
                    _connLoaded = true;
                    _ = RefreshConnections();
                }
                if (ConnAuto.IsChecked == true)
                {
                    _connTimer.Start();
                }
            }
            else
            {
                _connTimer.Stop();
            }
        }

        // ---------- Cartes ----------

        private async Task LoadNics()
        {
            NicCount.Text = "Lecture des cartes…";
            var keep = _sel?.Id;
            _nics = await Task.Run(() => NetTools.ListAdapters());
            var active = ActiveNic();
            Sub.Text = active == null ? "Aucune carte connectée."
                : active.Name + " · " + (active.V4.FirstOrDefault() ?? "sans IPv4") + (active.Gateway4.Length > 0 ? " · passerelle " + active.Gateway4 : "");
            ApplyNicFilter(keep ?? active?.Id);

            if (PingTarget.Text.Length == 0)
            {
                PingTarget.Text = active?.Gateway4 ?? "";
            }
            if (PortHost.Text.Length == 0)
            {
                PortHost.Text = active?.Gateway4 ?? "";
            }
            ShowSpeedPlan();
        }

        private NicInfo ActiveNic()
        {
            var best = NetTools.BestInterface();
            return _nics.FirstOrDefault(n => n.IfIndex == best && n.Up) ?? _nics.FirstOrDefault(n => n.Up);
        }

        private void ApplyNicFilter(string selectId)
        {
            var physical = _nics.Count(n => !n.IsVirtual);
            var virt = _nics.Count - physical;
            NicCount.Text = _nics.Count == 0 ? "Aucune carte trouvée" : "Cartes (" + physical + ")";
            ShowVirtual.Content = "Cartes virtuelles (" + virt + ")";
            var show = ShowVirtual.IsChecked == true ? _nics : _nics.Where(n => !n.IsVirtual).ToList();
            NicList.ItemsSource = show;
            NicList.SelectedItem = show.FirstOrDefault(n => n.Id == selectId) ?? show.FirstOrDefault();
        }

        private void OnToggleVirtual(object s, RoutedEventArgs e) => ApplyNicFilter(_sel?.Id);

        private async void OnReloadNics(object s, RoutedEventArgs e) => await LoadNics();

        private void OnNicSelected(object s, SelectionChangedEventArgs e)
        {
            _sel = NicList.SelectedItem as NicInfo;
            Array.Clear(_rx, 0, Span);
            Array.Clear(_tx, 0, Span);
            _lastRx = -1;
            RxRate.Text = TxRate.Text = "—";
            RxSpark.Refresh();
            TxSpark.Refresh();
            ShowNic(_sel);
        }

        private static KeyValuePair<string, string> Kv(string k, string v) => new KeyValuePair<string, string>(k, v);

        private void ShowNic(NicInfo n)
        {
            WifiNote.Visibility = Visibility.Collapsed;
            if (n == null)
            {
                DName.Text = "Sélectionnez une carte";
                DDesc.Text = "";
                Facts.ItemsSource = null;
                Traffic.Visibility = Visibility.Collapsed;
                return;
            }

            DName.Text = n.Name;
            DDesc.Text = n.Description;
            Facts.ItemsSource = NicFacts(n);
            Traffic.Visibility = n.Native != null && n.Up ? Visibility.Visible : Visibility.Collapsed;

            _syncing = true;
            ModeDhcp.IsChecked = n.Dhcp;
            ModeStatic.IsChecked = !n.Dhcp;
            StaticForm.IsEnabled = !n.Dhcp;
            IpBox.Text = n.V4.FirstOrDefault(a => !a.StartsWith("169.254.", StringComparison.Ordinal)) ?? "";
            MaskBox.Text = n.V4Masks.FirstOrDefault() ?? "";
            GwBox.Text = n.Gateway4;
            var dns4 = n.Dns.Where(NetTools.IsIPv4).ToList();
            Dns1.Text = dns4.ElementAtOrDefault(0) ?? "";
            Dns2.Text = dns4.ElementAtOrDefault(1) ?? "";
            MtuBox.Text = n.Mtu > 0 ? n.Mtu.ToString() : "";
            BtnEnable.IsEnabled = n.Disabled;
            BtnDisable.IsEnabled = !n.Disabled;
            BtnRenew.IsEnabled = n.Up;
            BindV6.IsEnabled = BindBridge.IsEnabled = false;
            BindBridge.ToolTip = null;
            _syncing = false;

            _ = LoadBindings(n);
            if (n.IsWifi)
            {
                _ = LoadWifi(n);
            }
        }

        private static List<KeyValuePair<string, string>> NicFacts(NicInfo n)
        {
            var f = new List<KeyValuePair<string, string>> { Kv("ÉTAT", n.State + (n.SpeedText.Length > 0 ? " · " + n.SpeedText : "")), Kv("TYPE", n.Kind + (n.IsVirtual ? " virtuelle" : "")) };
            if (n.Mac.Length > 0)
            {
                f.Add(Kv("MAC", n.Mac));
            }
            f.Add(Kv("IPV4", n.V4.Count == 0 ? "aucune" : string.Join("\n", n.V4.Select((a, i) => a + "/" + n.V4Prefix[i]))));
            if (n.V4Masks.Count > 0)
            {
                f.Add(Kv("MASQUE", n.V4Masks[0]));
            }
            f.Add(Kv("PASSERELLE", n.Gateways.Count == 0 ? "aucune" : string.Join("\n", n.Gateways)));
            f.Add(Kv("DNS", n.Dns.Count == 0 ? "aucun" : string.Join("\n", n.Dns)));
            f.Add(Kv("DHCP", n.Dhcp ? "Activé" + (n.DhcpServer.Length > 0 ? ", serveur " + n.DhcpServer : "") : "Désactivé (adresse fixe)"));
            if (n.LeaseObtained.HasValue)
            {
                f.Add(Kv("BAIL OBTENU", n.LeaseObtained.Value.ToString("g")));
            }
            if (n.LeaseExpires.HasValue)
            {
                f.Add(Kv("BAIL EXPIRE", n.LeaseExpires.Value.ToString("g")));
            }
            if (n.V6.Count > 0)
            {
                f.Add(Kv("IPV6", string.Join("\n", n.V6)));
            }
            if (n.Mtu > 0)
            {
                f.Add(Kv("MTU", n.Mtu.ToString()));
            }
            return f;
        }

        private async Task LoadBindings(NicInfo n)
        {
            var b = await NetTools.Bindings(n.Name);
            if (_sel != n)
            {
                return;
            }
            _syncing = true;
            var v6 = b.TryGetValue("ms_tcpip6", out var on6);
            var br = b.TryGetValue("ms_bridge", out var onBr);
            BindV6.IsChecked = on6;
            BindBridge.IsChecked = onBr;
            BindV6.IsEnabled = v6;
            BindBridge.IsEnabled = br;
            if (!br)
            {
                BindBridge.ToolTip = "Le composant de pont réseau n'est pas lié à cette carte.";
            }
            _syncing = false;
        }

        private async Task LoadWifi(NicInfo n)
        {
            var list = await NetTools.Wifi();
            if (_sel != n)
            {
                return;
            }
            var w = list.FirstOrDefault(x => string.Equals(x.Name, n.Name, StringComparison.OrdinalIgnoreCase));
            if (w == null || w.Ssid.Length == 0)
            {
                WifiNote.Text = n.Up ? "Détails Wi-Fi indisponibles : netsh ne les fournit pas (localisation Windows désactivée ?)." : "Wi-Fi non associé à un réseau.";
                WifiNote.Visibility = Visibility.Visible;
                return;
            }
            var facts = NicFacts(n);
            facts.Insert(2, Kv("SSID", w.Ssid + (w.Auth.Length > 0 ? " · " + w.Auth : "")));
            facts.Insert(3, Kv("SIGNAL", w.Signal + (w.Channel.Length > 0 ? " · canal " + w.Channel : "") + (w.Radio.Length > 0 ? " · " + w.Radio : "")));
            if (w.RxRate.Length > 0)
            {
                facts.Insert(4, Kv("DÉBIT", "↓ " + w.RxRate + " Mb/s · ↑ " + w.TxRate + " Mb/s"));
            }
            Facts.ItemsSource = facts;
        }

        private void Pulse()
        {
            if (Tabs.SelectedIndex != 0 || _sel == null || !NetTools.Counters(_sel, out var rx, out var tx))
            {
                return;
            }
            var elapsed = _rate.Elapsed.TotalSeconds;
            _rate.Restart();
            if (_lastRx >= 0 && elapsed > .1)
            {
                var dRx = Math.Max(0, rx - _lastRx) / elapsed;
                var dTx = Math.Max(0, tx - _lastTx) / elapsed;
                Array.Copy(_rx, 1, _rx, 0, Span - 1);
                Array.Copy(_tx, 1, _tx, 0, Span - 1);
                _rx[Span - 1] = dRx;
                _tx[Span - 1] = dTx;
                RxRate.Text = Fmt.Rate(dRx);
                TxRate.Text = Fmt.Rate(dTx);
                RxSpark.Refresh();
                TxSpark.Refresh();
            }
            _lastRx = rx;
            _lastTx = tx;
            RxTotal.Text = Fmt.Size(rx) + " au total";
            TxTotal.Text = Fmt.Size(tx) + " au total";
        }

        // ---------- Configuration ----------

        private void OnElevate(object s, RoutedEventArgs e)
        {
            if (!Elevation.Relaunch(Nav.CurrentId))
            {
                Toast.Show("Élévation refusée.", ToastKind.Warn);
            }
        }

        private bool CanConfigure()
        {
            if (_sel == null)
            {
                Toast.Show("Sélectionnez d'abord une carte.", ToastKind.Warn);
                return false;
            }
            if (!Elevation.IsAdmin)
            {
                Toast.Show("Droits administrateur requis.", ToastKind.Warn);
                return false;
            }
            return true;
        }

        private async Task Apply(string title, string script)
        {
            var n = _sel;
            Journal.Note("Réseau, état avant : " + n.Name, CurrentConfig(n));
            await ActionRunner.Stream(title, ActKind.Ps, script);
            await LoadNics();
        }

        private static string CurrentConfig(NicInfo n) =>
            (n.Dhcp ? "IPv4 : automatique (DHCP)" : "IPv4 : statique") + "\n" +
            "Adresse : " + (n.V4.FirstOrDefault() ?? "aucune") + "\n" +
            "Masque : " + (n.V4Masks.FirstOrDefault() ?? "aucun") + "\n" +
            "Passerelle : " + (n.Gateway4.Length > 0 ? n.Gateway4 : "aucune") + "\n" +
            "DNS : " + (n.Dns.Count > 0 ? string.Join(", ", n.Dns.Where(NetTools.IsIPv4)) : "aucun");

        private static async Task<string> CutWarning(NicInfo n)
        {
            var remote = await Task.Run(() => NetTools.CarriesRemoteSession(n));
            if (remote)
            {
                return "\n\nATTENTION : cette carte porte votre session Bureau à distance. Une erreur vous coupera de cette machine, sans retour possible à distance.";
            }
            if (NetTools.IsRemoteSession())
            {
                return "\n\nATTENTION : vous êtes en session à distance, une erreur peut vous couper de cette machine.";
            }
            return n.IfIndex == NetTools.BestInterface() ? "\n\nC'est la carte utilisée pour l'accès réseau actuel : la connexion peut être coupée." : "";
        }

        private void OnIpMode(object s, RoutedEventArgs e) => StaticForm.IsEnabled = ModeStatic.IsChecked == true;

        private async void OnApplyIp(object s, RoutedEventArgs e)
        {
            if (!CanConfigure())
            {
                return;
            }
            var n = _sel;
            var warn = await CutWarning(n);

            if (ModeDhcp.IsChecked == true)
            {
                if (!await Dlg.Confirm("Passer en DHCP : " + n.Name, "Configuration actuelle, à noter pour revenir en arrière :\n\n" + CurrentConfig(n) + warn, "Passer en DHCP", Risk.Caution))
                {
                    return;
                }
                await Apply("DHCP sur " + n.Name, NetCmd.SetDhcp(n.Name));
                return;
            }

            var ip = IpBox.Text.Trim();
            var mask = MaskBox.Text.Trim();
            var gw = GwBox.Text.Trim();
            var err = NetTools.CheckStatic(ip, mask, gw);
            if (err != null)
            {
                Toast.Show(err, ToastKind.Error);
                return;
            }

            if (!await Dlg.Confirm("Appliquer une IP statique : " + n.Name,
                "Configuration actuelle, à noter pour revenir en arrière :\n\n" + CurrentConfig(n) +
                "\n\nNouvelle configuration :\nAdresse : " + ip + "\nMasque : " + mask + "\nPasserelle : " + (gw.Length > 0 ? gw : "aucune") + warn,
                "Appliquer", Risk.Danger))
            {
                return;
            }

            await Apply("IP statique sur " + n.Name, NetCmd.SetStatic(n.Name, ip, mask, gw));
        }

        private void AddDnsButton(string label, string[] servers)
        {
            var b = new Button
            {
                Content = label,
                Style = (Style)FindResource("SmallBtn"),
                ToolTip = servers == null ? "Revient aux serveurs fournis par le DHCP" : string.Join(" et ", servers)
            };
            b.Click += async (s, e) => await SetDns(label, servers);
            DnsPresets.Children.Add(b);
        }

        private async Task SetDns(string label, string[] servers)
        {
            if (!CanConfigure())
            {
                return;
            }
            var n = _sel;
            var text = servers == null ? "serveurs fournis par le DHCP" : string.Join(", ", servers);
            if (!await Dlg.Confirm("DNS de " + n.Name, "DNS actuels : " + (n.Dns.Count > 0 ? string.Join(", ", n.Dns) : "aucun") + "\n\nNouveaux DNS : " + text, "Appliquer", Risk.Caution))
            {
                return;
            }
            await Apply("DNS " + label + " sur " + n.Name, servers == null ? NetCmd.ResetDns(n.Name) : NetCmd.SetDns(n.Name, servers));
        }

        private async void OnDnsManual(object s, RoutedEventArgs e)
        {
            var list = new[] { Dns1.Text.Trim(), Dns2.Text.Trim() }.Where(x => x.Length > 0).ToArray();
            if (list.Length == 0 || !list.All(NetTools.IsIp))
            {
                Toast.Show("Saisissez une ou deux adresses IP valides.", ToastKind.Error);
                return;
            }
            await SetDns("manuel", list);
        }

        private async void OnRenew(object s, RoutedEventArgs e)
        {
            if (!CanConfigure())
            {
                return;
            }
            var n = _sel;
            if (!n.Dhcp)
            {
                Toast.Show("Cette carte n'est pas en DHCP.", ToastKind.Warn);
                return;
            }
            var warn = await CutWarning(n);
            if (warn.Length > 0 && !await Dlg.Confirm("Renouveler le bail", "La carte peut changer d'adresse." + warn, "Renouveler", Risk.Caution))
            {
                return;
            }
            await Apply("Renouvellement du bail sur " + n.Name, NetCmd.Renew(n.Name));
        }

        private async void OnEnableNic(object s, RoutedEventArgs e)
        {
            if (!CanConfigure())
            {
                return;
            }
            await Apply("Activation de " + _sel.Name, NetCmd.SetAdapter(_sel.Name, true));
        }

        private async void OnDisableNic(object s, RoutedEventArgs e)
        {
            if (!CanConfigure())
            {
                return;
            }
            var n = _sel;
            var warn = await CutWarning(n);
            if (!await Dlg.Confirm("Désactiver " + n.Name, "La carte cessera de fonctionner jusqu'à sa réactivation." + warn, "Désactiver", Risk.Danger))
            {
                return;
            }
            await Apply("Désactivation de " + n.Name, NetCmd.SetAdapter(n.Name, false));
        }

        private async void OnMtu(object s, RoutedEventArgs e)
        {
            if (!CanConfigure())
            {
                return;
            }
            var n = _sel;
            if (!int.TryParse(MtuBox.Text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var mtu) || mtu < 576 || mtu > 9216)
            {
                Toast.Show("MTU attendue entre 576 et 9216.", ToastKind.Error);
                return;
            }
            if (!await Dlg.Confirm("MTU de " + n.Name, "MTU actuelle : " + n.Mtu + "\nNouvelle MTU : " + mtu + "\n\nUne valeur inadaptée provoque des pages qui ne se chargent plus.", "Appliquer", Risk.Caution))
            {
                return;
            }
            await Apply("MTU " + mtu + " sur " + n.Name, NetCmd.SetMtu(n.Name, mtu));
        }

        private async void OnBindV6(object s, RoutedEventArgs e) => await SetBinding(BindV6, "ms_tcpip6", "IPv6");

        private async void OnBindBridge(object s, RoutedEventArgs e) => await SetBinding(BindBridge, "ms_bridge", "le pont réseau");

        private async Task SetBinding(CheckBox box, string component, string label)
        {
            if (_syncing)
            {
                return;
            }
            var want = box.IsChecked == true;
            box.IsChecked = !want;   // le bouton ne reflète l'état qu'une fois l'action confirmée et relue
            if (!CanConfigure())
            {
                return;
            }
            var n = _sel;
            var warn = want ? "" : await CutWarning(n);
            if (!await Dlg.Confirm((want ? "Activer " : "Désactiver ") + label, "Carte : " + n.Name + warn, want ? "Activer" : "Désactiver", Risk.Caution))
            {
                return;
            }
            await Apply((want ? "Activation de " : "Désactivation de ") + label + " sur " + n.Name, NetCmd.SetBinding(n.Name, component, want));
        }

        // ---------- Ping continu ----------

        private sealed class Lane
        {
            public string Label, Target;
            public PingSeries Series = new PingSeries();
            public TextBlock Last, Stats, Loss;
            public Sparkline Spark;
        }

        private void PingIdle()
        {
            Lanes.Children.Clear();
            Lanes.Columns = 1;
            Lanes.Children.Add(new TextBlock
            {
                Text = "Un clic sur Démarrer lance un ping par seconde, comparé à la passerelle, au DNS et à Internet.\nS'arrête tout seul quand on quitte la page.",
                Style = (Style)FindResource("T.Sub"), TextAlignment = TextAlignment.Center, VerticalAlignment = VerticalAlignment.Center
            });
        }

        private void OnPingKey(object s, KeyEventArgs e)
        {
            if (e.Key == Key.Enter && _pingCts == null)
            {
                OnPing(s, e);
            }
        }

        private void OnPing(object s, RoutedEventArgs e)
        {
            if (_pingCts != null)
            {
                StopPing();
                return;
            }
            var target = NetTools.CleanHost(PingTarget.Text);
            if (target == null)
            {
                Toast.Show("Saisissez une adresse ou un nom valide.", ToastKind.Error);
                return;
            }

            var active = ActiveNic();
            var lanes = new List<(string Label, string Host)> { ("Cible", target) };
            if (PingCompare.IsChecked == true)
            {
                if (!string.IsNullOrEmpty(active?.Gateway4))
                {
                    lanes.Add(("Passerelle", active.Gateway4));
                }
                var dns = active?.Dns.FirstOrDefault(NetTools.IsIPv4);
                if (dns != null)
                {
                    lanes.Add(("DNS", dns));
                }
                lanes.Add(("Internet", Internet));
                // Souvent la box est à la fois cible, passerelle et DNS : une seule colonne par hôte.
                lanes = lanes.GroupBy(l => l.Host).Select(g => (string.Join(" · ", g.Select(x => x.Label)), g.Key)).ToList();
            }

            _pingCts = new CancellationTokenSource();
            PingBtn.Content = "Arrêter";
            Lanes.Children.Clear();
            Lanes.Columns = lanes.Count;
            foreach (var l in lanes)
            {
                var lane = BuildLane(l.Label, l.Host, Lanes.Children.Count > 0);
                _ = LaneLoop(lane, _pingCts.Token);
            }
        }

        private void StopPing()
        {
            _pingCts?.Cancel();
            _pingCts = null;
            PingBtn.Content = "Démarrer";
        }

        private Lane BuildLane(string label, string host, bool gap)
        {
            var lane = new Lane { Label = label, Target = host };
            var t = (Style)FindResource("T.Label");
            lane.Last = new TextBlock { Text = "…", Style = (Style)FindResource("T.Num"), FontSize = 22 };
            lane.Spark = new Sparkline { Height = 44, Margin = new Thickness(0, 4, 0, 6), AutoScale = true, Values = lane.Series.Values };
            lane.Spark.SetResourceReference(Sparkline.StrokeProperty, "B.Accent");
            lane.Stats = new TextBlock { Style = (Style)FindResource("Hint"), Text = lane.Series.StatsText };
            lane.Loss = new TextBlock { Style = (Style)FindResource("Hint"), Text = " " };

            var host2 = new TextBlock { Text = host, Style = (Style)FindResource("Hint"), TextTrimming = TextTrimming.CharacterEllipsis, TextWrapping = TextWrapping.NoWrap, ToolTip = host };
            // La courbe prend toute la hauteur libre de la tuile.
            lane.Spark.Height = double.NaN;
            lane.Spark.MinHeight = 34;
            var body = new DockPanel { LastChildFill = true };
            var head = new StackPanel { Children = { new TextBlock { Text = label.ToUpper(), Style = t, TextTrimming = TextTrimming.CharacterEllipsis }, host2, lane.Last } };
            var foot = new StackPanel { Children = { lane.Stats, lane.Loss } };
            DockPanel.SetDock(head, Dock.Top);
            DockPanel.SetDock(foot, Dock.Bottom);
            body.Children.Add(head);
            body.Children.Add(foot);
            body.Children.Add(lane.Spark);
            Lanes.Children.Add(new Border { Style = (Style)FindResource("Tile"), Padding = new Thickness(10), Margin = new Thickness(gap ? 8 : 0, 0, 0, 0), Child = body });
            return lane;
        }

        private static async Task LaneLoop(Lane l, CancellationToken ct)
        {
            var sw = new Stopwatch();
            while (!ct.IsCancellationRequested)
            {
                sw.Restart();
                var ms = await NetTools.PingOnce(l.Target, 900);
                if (ct.IsCancellationRequested)
                {
                    return;
                }
                l.Series.Add(ms);
                l.Last.Text = ms.HasValue ? ms + " ms" : "perdu";
                if (ms.HasValue)
                {
                    l.Last.SetResourceReference(TextBlock.ForegroundProperty, "B.Text");
                }
                else
                {
                    l.Last.SetResourceReference(TextBlock.ForegroundProperty, "B.Bad");
                }
                l.Stats.Text = l.Series.StatsText;
                l.Loss.Text = l.Series.LossText;
                l.Spark.Refresh();
                try
                {
                    await Task.Delay(Math.Max(50, 1000 - (int)sw.ElapsedMilliseconds), ct);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }
        }

        // ---------- Traceroute ----------

        private async void OnTrace(object s, RoutedEventArgs e)
        {
            if (_traceCts != null)
            {
                _traceCts.Cancel();
                return;
            }
            var host = NetTools.CleanHost(TraceTarget.Text);
            if (host == null)
            {
                Toast.Show("Saisissez une adresse ou un nom valide.", ToastKind.Error);
                return;
            }

            var cts = _traceCts = new CancellationTokenSource();
            TraceBtn.Content = "Arrêter";
            _hops.Clear();
            TraceList.ItemsSource = null;
            TraceList.Visibility = Visibility.Visible;
            TraceEmpty.Visibility = Visibility.Collapsed;
            try
            {
                await NetTools.Trace(host, h => Dispatcher.BeginInvoke(new Action(() => ShowHop(h))), cts.Token);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                Toast.Show("Traceroute : " + ex.Message, ToastKind.Warn);
            }
            _traceCts = null;
            TraceBtn.Content = "Tracer";
            if (_traceAgain)
            {
                _traceAgain = false;
                OnTrace(null, null);
            }
        }

        private void ShowHop(TraceHop h)
        {
            if (!_hops.Contains(h))
            {
                _hops.Add(h);
            }
            var max = Math.Max(1, _hops.Max(x => x.Rtt ?? 0));
            foreach (var x in _hops)
            {
                x.Ratio = (x.Rtt ?? 0) / (double)max;
            }
            TraceList.ItemsSource = null;
            TraceList.ItemsSource = _hops;
        }

        // ---------- Test de débit ----------

        private (long Down, long Up, string Basis) SpeedEstimate()
        {
            // Borne haute volontaire : la vitesse de la carte, jamais un test passé qui a pu tourner sur un autre chemin.
            var p = _speedPlan;
            var nic = ActiveNic();
            var link = (nic?.Speed ?? 0) / 8.0;
            return (SpeedTest.Planned(link, p.MaxDown, p.SecondsPerWay), SpeedTest.Planned(link, p.MaxUp, p.SecondsPerWay), link > 0 ? "carte à " + nic.SpeedText : "plafond du test");
        }

        private void ShowSpeedPlan()
        {
            var e = SpeedEstimate();
            SpeedPlanText.Text = "Contacte " + _speedPlan.Host + " (Cloudflare), uniquement sur clic. Volume estimé : jusqu'à " + Fmt.Size(e.Down) + " reçus et " +
                                 Fmt.Size(e.Up) + " envoyés (" + e.Basis + "), " + _speedPlan.SecondsPerWay + " s par sens au plus.";
        }

        private async void OnSpeed(object s, RoutedEventArgs e)
        {
            if (_speedCts != null)
            {
                _speedCts.Cancel();
                return;
            }
            var est = SpeedEstimate();
            var plan = _speedPlan;
            plan.ForceIPv4 = SpeedV4.IsChecked == true;
            if (!await Dlg.Confirm("Test de débit",
                "Serveur contacté : " + plan.Host + " (Cloudflare)" + (plan.ForceIPv4 ? ", en IPv4" : "") + "\nDurée : " + plan.SecondsPerWay + " s par sens au plus\n" +
                "Volume estimé : jusqu'à " + Fmt.Size(est.Down) + " reçus et " + Fmt.Size(est.Up) + " envoyés (" + est.Basis + ")\n\n" +
                "Ces données sont réellement consommées : à éviter sur une connexion mobile ou facturée au volume.", "Lancer le test", Risk.Caution))
            {
                return;
            }
            if (!_visible || _speedCts != null)
            {
                return;
            }

            var cts = _speedCts = new CancellationTokenSource();
            var points = plan.SecondsPerWay * 10 + 1;
            SpeedDownSpark.Values = _spdDown = new double[points];
            SpeedUpSpark.Values = _spdUp = new double[points];
            _spdFill = 0;
            SpeedDownSpark.Refresh();
            SpeedUpSpark.Refresh();
            SpeedBtn.Content = "Annuler";
            SpeedV4.IsEnabled = false;
            SpeedDownNote.ToolTip = SpeedUpNote.ToolTip = null;
            SpeedDown.Text = SpeedUp.Text = SpeedIdle.Text = "—";
            SpeedDownNote.Text = SpeedUpNote.Text = " ";
            SpeedDownNote.SetResourceReference(TextBlock.ForegroundProperty, "B.Dim");
            SpeedUpNote.SetResourceReference(TextBlock.ForegroundProperty, "B.Dim");
            SpeedIdleNote.Text = "à vide";
            SpeedLoadDown.Text = "↓ —";
            SpeedLoadUp.Text = "↑ —";
            SpeedPhase.Text = "Préparation…";
            SpeedDetail.Text = " ";
            SpeedRate.Text = "—";
            SpeedGauge.Value = 0;
            SpeedBar.Value = 0;
            SpeedLive.Visibility = SpeedTiles.Visibility = Visibility.Visible;
            SpeedServer.Visibility = SpeedVerdict.Visibility = Visibility.Collapsed;

            var r = await SpeedTest.Run(plan, new Progress<SpeedTick>(ShowSpeedTick), cts.Token);
            _speedCts = null;
            cts.Dispose();
            SpeedBtn.Content = "Lancer le test";
            SpeedV4.IsEnabled = true;
            SpeedLive.Visibility = Visibility.Collapsed;
            ShowSpeedResult(r);
        }

        private void ShowSpeedTick(SpeedTick t)
        {
            if (_speedCts == null)
            {
                return;   // les derniers relevés arrivent parfois après le résultat
            }
            SpeedPhase.Text = t.Phase;
            if (t.Down == null)
            {
                return;
            }

            var down = t.Down.Value;
            var values = down ? _spdDown : _spdUp;
            // Courbe glissante comme les autres Sparkline : le présent à droite, sans chute à zéro devant lui.
            var at = (int)(t.Elapsed * 10);
            if (at < _spdFill)
            {
                _spdFill = 0;
            }
            for (var i = _spdFill; i < at; i++)
            {
                Array.Copy(values, 1, values, 0, values.Length - 1);
                values[values.Length - 1] = t.Rate;
            }
            _spdFill = at;
            (down ? SpeedDownSpark : SpeedUpSpark).Refresh();

            var text = SpeedTest.Mbps(t.Rate);
            (down ? SpeedDown : SpeedUp).Text = text;
            var cut = text.IndexOf(' ');
            SpeedRate.Text = text.Substring(0, cut);
            SpeedUnit.Text = text.Substring(cut + 1);
            // Échelle logarithmique : 1 Mb/s comme 10 Gb/s doivent rester lisibles sur le même cadran.
            SpeedGauge.Value = Math.Log10(1 + t.Rate * 8 / 1e6) / 4;
            SpeedBar.Value = t.Progress;
            SpeedDetail.Text = t.Connections + " connexions · " + Fmt.Size(t.Bytes) + (t.LatencyMs.HasValue ? " · latence " + Ms(t.LatencyMs) : "");
            if (t.LatencyMs.HasValue)
            {
                (down ? SpeedLoadDown : SpeedLoadUp).Text = (down ? "↓ " : "↑ ") + Ms(t.LatencyMs);
            }
        }

        private static string Ms(double? ms) => ms.HasValue ? ms.Value.ToString(ms < 10 ? "0.0" : "0", CultureInfo.CurrentCulture) + " ms" : "—";

        private void ShowSide(SpeedSide side, TextBlock value, TextBlock note)
        {
            value.Text = side.Valid ? SpeedTest.Mbps(side.Rate) : "—";
            note.Text = side.Valid ? Fmt.Rate(side.Rate) + (side.Capped ? " · plafond de volume atteint" : "") + (side.Limited != null ? " · " + side.Limited : "") : side.Problem ?? " ";
            note.ToolTip = side.Detail;
            note.SetResourceReference(TextBlock.ForegroundProperty, side.Valid && side.Limited == null ? "B.Dim" : "B.Warn");
        }

        private static string Sentence(string s) => s.Length > 0 && char.IsPunctuation(s[s.Length - 1]) ? s : s + ".";

        private void ShowSpeedResult(SpeedResult r)
        {
            ShowSide(r.Down, SpeedDown, SpeedDownNote);
            ShowSide(r.Up, SpeedUp, SpeedUpNote);
            SpeedIdle.Text = Ms(r.IdleMs);
            SpeedIdleNote.Text = r.IdleMs.HasValue ? "à vide · gigue " + Ms(r.JitterMs) : r.IdleNote ?? "à vide";
            SpeedLoadDown.Text = "↓ " + Ms(r.Down.LoadMs);
            SpeedLoadUp.Text = "↑ " + Ms(r.Up.LoadMs);
            SpeedLoadDown.ToolTip = r.Down.LoadNote;
            SpeedLoadUp.ToolTip = r.Up.LoadNote;

            if (r.Colo.Length > 0)
            {
                ShowResult(SpeedServer, "Serveur : Cloudflare " + r.Server + " · IP vue : " + r.SeenIp + (r.Country.Length > 0 ? " · pays vu : " + r.Country : "") +
                                        (r.Tls.Length > 0 ? " · " + r.Tls : "") + " · " + Math.Max(r.Down.Connections, r.Up.Connections) + " connexions au plus");
            }
            var used = r.Down.Bytes + r.Up.Bytes;
            var worst = Math.Max(r.Down.LoadMs ?? 0, r.Up.LoadMs ?? 0);
            var bloat = r.IdleMs.HasValue && worst - r.IdleMs.Value > 100
                ? " La latence monte de " + Ms(worst - r.IdleMs) + " sous charge : le routeur laisse la file d'attente gonfler (bufferbloat)." : "";
            var both = r.Down.Valid && r.Up.Valid;
            var slowV6 = r.Up.Valid && r.Up.Rate * 8 < 5e6 && r.SeenIp.IndexOf(':') >= 0
                ? " Montant très faible en IPv6 : relancez avec IPv4 pour savoir si la ligne ou le chemin IPv6 est en cause." : "";
            var limited = r.Down.Limited != null || r.Up.Limited != null
                ? " Le serveur a coupé le test en cours de route : le chiffre concerné vient des données d'avant ce refus et peut être sous-estimé." : "";
            var text = r.Problem != null ? Sentence("Test impossible : " + r.Problem)
                : r.Cancelled ? "Test annulé : aucun chiffre pour un sens non terminé."
                : both ? "Mesure terminée." + limited + bloat + slowV6
                : r.Down.Valid || r.Up.Valid ? "Un sens n'a pas pu être mesuré : aucun chiffre n'est affiché pour lui." + limited
                : "Aucun sens n'a pu être mesuré.";
            ShowResult(SpeedVerdict, used > 0 ? text + " Volume consommé : " + Fmt.Size(used) + "." : text);
            SpeedVerdict.SetResourceReference(TextBlock.ForegroundProperty, r.Problem != null || (!both && !r.Cancelled) || limited.Length > 0 ? "B.Warn" : "B.Text");
            ShowSpeedPlan();

            Journal.Note("Test de débit",
                (r.Colo.Length > 0 ? "Serveur Cloudflare " + r.Server + ", IP vue " + r.SeenIp + "\n" : "") +
                "Descendant : " + (r.Down.Valid ? SpeedTest.Mbps(r.Down.Rate) : r.Down.Problem ?? "non mesuré") + "\n" +
                "Ascendant : " + (r.Up.Valid ? SpeedTest.Mbps(r.Up.Rate) : r.Up.Problem ?? "non mesuré") + "\n" +
                "Latence à vide : " + Ms(r.IdleMs) + ", sous charge " + Ms(r.Down.LoadMs) + " / " + Ms(r.Up.LoadMs) + "\n" +
                "Volume consommé : " + Fmt.Size(used) + string.Concat(new[] { r.Problem, r.Down.Detail, r.Up.Detail, r.Down.Limited, r.Up.Limited }.Where(x => x != null).Select(x => "\n" + x)),
                both && limited.Length == 0 ? JournalLevel.Success : JournalLevel.Warning);
        }

        // ---------- Outils ponctuels ----------

        private async void OnDnsCompare(object s, RoutedEventArgs e)
        {
            var host = NetTools.CleanHost(DnsHost.Text);
            if (host == null || NetTools.IsIp(host))
            {
                Toast.Show("Saisissez un nom d'hôte valide.", ToastKind.Error);
                return;
            }
            DnsBtn.IsEnabled = false;
            DnsVerdict.Text = "Interrogation en cours…";
            DnsResults.ItemsSource = null;
            try
            {
                var r = await NetTools.CompareDns(host, CancellationToken.None);
                DnsResults.ItemsSource = r;
                DnsVerdict.Text = NetTools.DnsVerdict(r);
            }
            catch (Exception ex)
            {
                DnsVerdict.Text = "Test impossible : " + ex.Message;
            }
            DnsBtn.IsEnabled = true;
        }

        private async void OnHttps(object s, RoutedEventArgs e)
        {
            var url = NetTools.HttpsUrl(HttpsUrl.Text);
            if (url == null)
            {
                Toast.Show("Saisissez un site HTTPS valide.", ToastKind.Error);
                return;
            }
            HttpsBtn.IsEnabled = false;
            ShowResult(HttpsResult, "Connexion…");
            var r = await NetTools.TestHttps(url);
            var head = r.Error.Length > 0 ? "Échec : " + r.Error : "Réponse " + r.Status + " en " + r.Ms + " ms";
            var cert = r.Subject.Length > 0 ? "\n" + r.Chain + "\n" + r.Subject + ", émis par " + r.Issuer + ", valable " + r.Validity : "";
            ShowResult(HttpsResult, head + cert);
            HttpsBtn.IsEnabled = true;
        }

        private async void OnPort(object s, RoutedEventArgs e)
        {
            var host = NetTools.CleanHost(PortHost.Text);
            if (host == null || !int.TryParse(PortNum.Text.Trim(), out var port) || port < 1 || port > 65535)
            {
                Toast.Show("Hôte ou port invalide.", ToastKind.Error);
                return;
            }
            PortBtn.IsEnabled = false;
            ShowResult(PortResult, "Connexion…");
            var r = await NetTools.TestPort(host, port, 3000);
            ShowResult(PortResult, host + ":" + port + " : " + r.Detail + " (" + r.Ms + " ms)");
            PortBtn.IsEnabled = true;
        }

        private async void OnCaptive(object s, RoutedEventArgs e)
        {
            CaptiveBtn.IsEnabled = false;
            ShowResult(OutResult, "Test en cours…");
            ShowResult(OutResult, await NetTools.CaptivePortal());
            CaptiveBtn.IsEnabled = true;
        }

        private async void OnPublicIp(object s, RoutedEventArgs e)
        {
            PublicBtn.IsEnabled = false;
            ShowResult(OutResult, "Test en cours…");
            ShowResult(OutResult, await NetTools.PublicIp());
            PublicBtn.IsEnabled = true;
        }

        private static void ShowResult(TextBlock t, string text)
        {
            t.Text = text;
            t.Visibility = Visibility.Visible;
        }

        // ---------- Voisinage ----------

        private async Task LoadSubnets()
        {
            _subnets = await Task.Run(() => NetTools.OwnSubnets());
            SubnetBox.ItemsSource = _subnets;
            SubnetBox.SelectedIndex = _subnets.Count > 0 ? 0 : -1;
            ScanBtn.IsEnabled = _subnets.Count > 0;
            if (_subnets.Count == 0)
            {
                ScanState.Text = "Aucun sous-réseau privé sur les cartes actives : balayage indisponible.";
            }
        }

        private async void OnScan(object s, RoutedEventArgs e)
        {
            var net = SubnetBox.SelectedItem as NetSubnet;
            var err = NetTools.CheckScan(net, _subnets);
            if (err != null)
            {
                Toast.Show(err, ToastKind.Error);
                return;
            }

            _lan.Clear();
            LanEmpty.Visibility = Visibility.Collapsed;
            PortList.ItemsSource = null;
            PortGuess.Text = "";
            var cts = _scanCts = new CancellationTokenSource();
            ScanBtn.IsEnabled = false;
            ScanCancel.IsEnabled = true;
            var total = net.HostCount;
            ScanBar.Visibility = Visibility.Visible;
            ScanBar.Value = 0;
            LanStats.Visibility = Visibility.Collapsed;
            var progress = new Progress<int>(n =>
            {
                ScanBar.Value = (double)n / total;
                ScanState.Text = "Balayage de " + net.Cidr + " : " + n + " / " + total;
            });
            var phase = new Progress<string>(t => ScanState.Text = t);
            Journal.Note("Balayage du voisinage", net.Cidr + " (" + total + " adresses)");
            try
            {
                await NetTools.Sweep(net, progress, h => Dispatcher.BeginInvoke(new Action(() => _lan.Add(h))), cts.Token, ScanServices.IsChecked == true, phase);
                await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Background);
                ScanState.Text = _lan.Count + " hôte(s) trouvé(s) sur " + net.Cidr + ". « muet » : présent en ARP mais ne répond pas au ping.";
            }
            catch (OperationCanceledException)
            {
                ScanState.Text = "Balayage annulé, " + _lan.Count + " hôte(s) vus.";
            }
            catch (Exception ex)
            {
                ScanState.Text = "Balayage impossible : " + ex.Message;
            }
            _scanCts = null;
            ScanBtn.IsEnabled = true;
            ScanCancel.IsEnabled = false;
            ScanBar.Visibility = Visibility.Collapsed;
            if (_lan.Count == 0)
            {
                LanEmpty.Visibility = Visibility.Visible;
            }
            ShowLanStats();
            OnLanSelected(null, null);
        }

        private void ShowLanStats()
        {
            LanStats.Children.Clear();
            void Chip(string text, string brush)
            {
                var label = new TextBlock { Text = text, Style = (Style)FindResource("T.Label") };
                label.SetResourceReference(TextBlock.ForegroundProperty, brush);
                var chip = new Border { Style = (Style)FindResource("Chip"), Margin = new Thickness(0, 0, 6, 0), Child = label };
                LanStats.Children.Add(chip);
            }
            var mute = _lan.Count(h => h.Rtt == null);
            Chip(_lan.Count + " hôte" + (_lan.Count > 1 ? "s" : ""), "B.Text");
            Chip((_lan.Count - mute) + " répond" + (_lan.Count - mute > 1 ? "ent" : "") + " au ping", "B.Good");
            if (mute > 0)
            {
                Chip(mute + " muet" + (mute > 1 ? "s" : ""), "B.Dim");
            }
            var gw = _lan.FirstOrDefault(h => h.Gateway);
            if (gw != null)
            {
                Chip("Passerelle " + gw.Ip, "B.Accent");
            }
            var open = _lan.Count(h => h.Services.Length > 0);
            if (open > 0)
            {
                Chip(open + " avec services ouverts", "B.Warn");
            }
            LanStats.Visibility = _lan.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        private void OnScanCancel(object s, RoutedEventArgs e) => _scanCts?.Cancel();

        private void OnLanSelected(object s, SelectionChangedEventArgs e)
        {
            var h = LanGrid.SelectedItem as LanHost;
            PortScanBtn.IsEnabled = h != null && _portCts == null;
            PortScanHost.Text = h == null ? "" : h.Ip + (h.Name.Length > 0 ? " · " + h.Name : "");
            LanNone.Visibility = h == null ? Visibility.Visible : Visibility.Collapsed;
            if (h != null && h.Role.Length > 0)
            {
                PortGuess.Text = h.RoleNote;
            }
            LanFacts.ItemsSource = h == null ? null : HostFacts(h);
        }

        private static List<KeyValuePair<string, string>> HostFacts(LanHost h)
        {
            var f = new List<KeyValuePair<string, string>> { Kv("NOM", h.Title), Kv("TYPE", h.Kind), Kv("IP", h.Ip) };
            if (h.Mac.Length > 0)
            {
                f.Add(Kv("MAC", h.Mac));
            }
            if (h.Vendor.Length > 0)
            {
                f.Add(Kv("FABRICANT", h.Vendor));
            }
            if (h.Os.Length > 0)
            {
                f.Add(Kv("SYSTÈME", h.Os));
            }
            f.Add(Kv("LATENCE", h.Latency));
            if (h.Services.Length > 0)
            {
                f.Add(Kv("SERVICES", h.Services));
            }
            return f;
        }

        private async void OnPortScan(object s, RoutedEventArgs e)
        {
            if (!(LanGrid.SelectedItem is LanHost h))
            {
                return;
            }
            var cts = _portCts = new CancellationTokenSource();
            PortScanBtn.IsEnabled = false;
            PortGuess.Text = "Scan de " + NetTools.AdminPorts.Length + " ports en cours…";
            PortList.ItemsSource = null;
            try
            {
                var r = await NetTools.ScanHost(h.Ip, _subnets, cts.Token);
                PortList.ItemsSource = r.OrderByDescending(p => p.Open).ThenBy(p => p.Port).ToList();
                if (cts.IsCancellationRequested)
                {
                    PortGuess.Text = "Scan interrompu.";   // un port annulé n'est pas un port fermé
                }
                else
                {
                    h.SetPorts(r);
                    PortGuess.Text = h.RoleNote;
                    LanFacts.ItemsSource = HostFacts(h);
                    Journal.Note("Scan de ports : " + h.Ip, h.Ports.Length > 0 ? "Ouverts : " + h.Ports : "Aucun port ouvert");
                }
            }
            catch (Exception ex)
            {
                PortGuess.Text = ex.Message;
            }
            _portCts = null;
            PortScanBtn.IsEnabled = LanGrid.SelectedItem != null;
        }

        // ---------- Menu d'un voisin ----------

        private void OnLanRightDown(object s, MouseButtonEventArgs e) => PageKit.SelectRowUnderMouse(s, e);

        private static bool InRow(object source)
        {
            var d = source as DependencyObject;
            while (d != null && !(d is DataGridRow))
            {
                d = d is System.Windows.Media.Visual ? System.Windows.Media.VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d);
            }
            return d != null;
        }

        /// <summary>Le menu ne s'ouvre que sur une ligne, ou au clavier (CursorLeft négatif) sur la ligne sélectionnée.</summary>
        private void OnLanMenu(object s, ContextMenuEventArgs e)
        {
            if (!(LanGrid.SelectedItem is LanHost h) || (e.CursorLeft >= 0 && !InRow(e.OriginalSource)))
            {
                e.Handled = true;
                return;
            }
            FillLanMenu(h);
        }

        private static string ClosedHint(LanHost h, int port) =>
            h.OpenPorts != null && !h.OpenPorts.Contains(port) ? " (fermé au dernier scan)" : "";

        private void FillLanMenu(LanHost h)
        {
            var ip = NetLaunch.SafeIp(h.Ip);
            var valid = ip != null;
            var name = h.Mine ? Environment.MachineName : h.Name;
            var mac = NetLaunch.ParseMac(h.Mac);
            var ssh = NetLaunch.FindSsh();
            var scanning = _portCts != null;

            LanCtx.Items.Clear();
            void Item(string header, bool on, Action act)
            {
                var m = new MenuItem { Header = header, IsEnabled = on, Style = (Style)FindResource("LanItem") };
                m.Click += (s, e) => act();
                LanCtx.Items.Add(m);
            }
            void Sep() => LanCtx.Items.Add(new Separator { Style = (Style)FindResource("LanSep") });

            Item("Ping continu", valid, () => SendToPing(ip));
            Item("Traceroute", valid, () => SendToTrace(ip));
            Item("Scanner les ports d'administration" + (scanning ? " (scan en cours)" : ""), valid && !scanning, () =>
            {
                LanGrid.SelectedItem = h;
                OnPortScan(null, null);
            });
            Sep();
            Item("Ouvrir http://" + h.Ip + ClosedHint(h, 80), valid, () => Launch("Ouverture http", ip, NetLaunch.Browser(ip, false)));
            Item("Ouvrir https://" + h.Ip + ClosedHint(h, 443), valid, () => Launch("Ouverture https", ip, NetLaunch.Browser(ip, true)));
            Item("Bureau à distance" + (h.Mine ? " (ce poste)" : !NetLaunch.HasRdp ? " (mstsc absent)" : ClosedHint(h, 3389)), valid && !h.Mine && NetLaunch.HasRdp,
                () => Launch("Bureau à distance", ip, NetLaunch.Rdp(ip)));
            Item("Ouvrir les partages" + ClosedHint(h, 445), valid, () => Launch("Ouverture des partages", ip, NetLaunch.Shares(ip)));
            Item("SSH…" + (ssh == null ? " (client ssh absent)" : ClosedHint(h, 22)), valid && ssh != null, () => OpenSsh(ssh, ip));
            Sep();
            Item("Wake-on-LAN" + (h.Mine ? " (ce poste)" : mac == null ? " (MAC inconnue)" : ""), valid && mac != null && !h.Mine, () => Wake(h, ip, mac));
            Sep();
            Item("Copier l'IP", true, () => Copy(h.Ip, "IP copiée."));
            Item("Copier la MAC", h.Mac.Length > 0, () => Copy(h.Mac, "MAC copiée."));
            Item("Copier le nom", name.Length > 0, () => Copy(name, "Nom copié."));
            Item("Copier la ligne", true, () => Copy(string.Join("\t", h.Ip, name, h.Mac, h.Latency, h.Ports), "Ligne copiée."));
        }

        private void SendToPing(string ip)
        {
            Journal.Note("Ping continu : " + ip, "Depuis le voisinage");
            StopPing();
            Tabs.SelectedIndex = 1;
            PingTarget.Text = ip;
            OnPing(null, null);
        }

        private void SendToTrace(string ip)
        {
            Journal.Note("Traceroute : " + ip, "Depuis le voisinage");
            Tabs.SelectedIndex = 1;
            TraceTarget.Text = ip;
            if (_traceCts != null)
            {
                _traceAgain = true;
                _traceCts.Cancel();
            }
            else
            {
                OnTrace(null, null);
            }
        }

        private static void Launch(string what, string ip, ProcessStartInfo psi)
        {
            var line = psi.FileName + (psi.Arguments.Length > 0 ? " " + psi.Arguments : "");
            try
            {
                using (Process.Start(psi)) { }
                Journal.Note(what + " : " + ip, line);
            }
            catch (Exception ex)
            {
                Journal.Note(what + " : " + ip, line + "\n" + ex.Message, JournalLevel.Warning);
                Toast.Show("Ouverture impossible : " + ex.Message, ToastKind.Warn);
            }
        }

        private async void OpenSsh(string ssh, string ip)
        {
            var user = await Dlg.Prompt("SSH vers " + ip, "Utilisateur", _sshUser ?? Environment.UserName);
            if (user == null)
            {
                return;
            }
            user = user.Trim();
            if (!NetLaunch.ValidUser(user))
            {
                Toast.Show("Nom d'utilisateur refusé : lettres, chiffres, point, tiret et soulignement uniquement.", ToastKind.Error);
                return;
            }
            _sshUser = user;
            Launch("SSH", ip, NetLaunch.Ssh(ssh, user, ip));
        }

        private async void Wake(LanHost h, string ip, byte[] mac)
        {
            var route = NetLaunch.WakeRoute(ip, _subnets);
            var err = await NetLaunch.Wake(NetLaunch.MagicPacket(mac), route.Bind, route.Targets);
            Journal.Note("Wake-on-LAN : " + h.Mac, "Hôte " + ip + ", diffusion vers " + string.Join(", ", route.Targets) + " (UDP 9)" + (err != null ? "\n" + err : ""),
                err == null ? JournalLevel.Info : JournalLevel.Warning);
            if (err == null)
            {
                Toast.Show("Paquet magique envoyé à " + h.Mac + ". Aucun accusé de réception : vérifiez par un ping.", ToastKind.Success);
            }
            else
            {
                Toast.Show("Wake-on-LAN impossible : " + err, ToastKind.Warn);
            }
        }

        private static void Copy(string text, string done)
        {
            try
            {
                Clipboard.SetText(text);
                Toast.Show(done, ToastKind.Success);
            }
            catch (Exception ex)
            {
                Toast.Show("Copie impossible : " + ex.Message, ToastKind.Warn);
            }
        }

        // ---------- Connexions ----------

        private async Task RefreshConnections()
        {
            if (_connBusy)
            {
                return;
            }
            _connBusy = true;
            var first = _conn.Count == 0;
            if (first)
            {
                ConnLoad.Visibility = Visibility.Visible;
                PageKit.Spin(ConnRing, true);
            }
            try
            {
                var fresh = await Task.Run(() => NetTools.Connections(SysTools.ProcessNames()));
                // Le premier remplissage peut compter des milliers de lignes (TIME-WAIT) : le tri n'est calculé qu'une fois.
                using (first ? _connView.DeferRefresh() : null)
                {
                    PageKit.Sync(_conn, fresh, c => c.Key, (o, n) =>
                    {
                        o.State = n.State;
                        o.Process = n.Process;
                    });
                }
                ConnCounts();
                if (ConnGroup.IsChecked == true)
                {
                    FillConnProcs();
                }
            }
            catch (Exception ex)
            {
                ConnCount.Text = "Table indisponible : " + ex.Message;
            }
            if (first)
            {
                ConnLoad.Visibility = Visibility.Collapsed;
                PageKit.Spin(ConnRing, false);
            }
            _connBusy = false;
        }

        private void ConnCounts()
        {
            var listen = _conn.Count(c => c.Listening);
            var est = _conn.Count(c => c.Established);
            ConnCount.Text = est + " établie(s) · " + listen + " en écoute · " + _connView.Count + " affichée(s)";
        }

        private bool ConnMatches(object o)
        {
            var c = (ConnRow)o;
            if (ConnEst.IsChecked == true && !c.Established)
            {
                return false;
            }
            if (ConnListen.IsChecked == true && !c.Listening)
            {
                return false;
            }
            if (_connProcess != null && c.Process != _connProcess)
            {
                return false;
            }
            var q = ConnSearch.Text.Trim();
            return q.Length == 0 || PageKit.Has(c.Process, q) || PageKit.Has(c.Local, q) || PageKit.Has(c.Remote, q) ||
                   PageKit.Has(c.State, q) || c.Pid.ToString() == q || PageKit.Has(c.Proto, q);
        }

        private void OnConnFilter(object s, RoutedEventArgs e)
        {
            _connView?.Refresh();
            if (_connView != null && _conn.Count > 0)
            {
                ConnCounts();
            }
        }

        /// <summary>
        /// Regroupement en panneau latéral : le groupement natif du DataGrid fige l'interface
        /// dès quelques milliers de lignes, ce qu'atteignent facilement les TIME-WAIT.
        /// </summary>
        private void OnConnGroup(object s, RoutedEventArgs e)
        {
            var on = ConnGroup.IsChecked == true;
            ConnProcs.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
            ConnGrid.Margin = new Thickness(on ? 250 : 0, 0, 0, 0);
            if (on)
            {
                FillConnProcs();
            }
            else
            {
                ConnProcs.SelectedItem = null;
            }
        }

        private void FillConnProcs()
        {
            var keep = _connProcess;
            var list = new[] { new TopItem { Name = "Tous les processus", Value = _conn.Count.ToString() } }
                .Concat(_conn.GroupBy(c => c.Process).OrderByDescending(g => g.Count())
                    .Select(g => new TopItem { Name = g.Key, Value = g.Count().ToString() })).ToList();
            _syncing = true;
            ConnProcs.ItemsSource = list;
            ConnProcs.SelectedItem = list.FirstOrDefault(i => i.Name == keep) ?? list[0];
            _syncing = false;
        }

        private void OnConnProc(object s, SelectionChangedEventArgs e)
        {
            if (_syncing)
            {
                return;
            }
            _connProcess = ConnProcs.SelectedIndex > 0 ? ((TopItem)ConnProcs.SelectedItem).Name : null;
            OnConnFilter(s, e);
        }

        private void OnConnAuto(object s, RoutedEventArgs e)
        {
            if (ConnAuto.IsChecked == true)
            {
                _connTimer.Start();
            }
            else
            {
                _connTimer.Stop();
            }
        }

        private async void OnConnRefresh(object s, RoutedEventArgs e) => await RefreshConnections();
    }
}

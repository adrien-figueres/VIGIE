using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using Vigie.Core;
using Vigie.Core.Virt;
using static Vigie.Views.Pages.PanelKit;

namespace Vigie.Views.Pages
{
    /// <summary>
    /// Assistant de création d'une zone SDN : zone, réseaux, VM DNS, machines à rattacher, résumé, puis mise en place suivie tâche par tâche.
    /// Tout passe par <see cref="Sdn.Check"/> avant d'être enregistré, comme dans le panneau.
    /// </summary>
    public sealed class SdnWizard
    {
        private readonly NetSnapshot _snap;
        private readonly SdnZone _z;
        private readonly Dictionary<Guid, string> _attach = new Dictionary<Guid, string>(); // VM, identifiant du réseau
        private bool _domainTouched, _vnetsSeen, _router = true;
        private string _folder = HyperV.DefaultFolder();

        public StepWizard View { get; }

        /// <summary>Identifiant de la zone, une fois enregistrée.</summary>
        public string ZoneId { get; private set; }

        private static System.Windows.Style S(string key) => PanelKit.Style(key);

        public SdnWizard(NetSnapshot snap)
        {
            _snap = snap;
            var id = "lab";
            for (var i = 2; Sdn.Store.Zones.Any(z => z.Id == id); i++)
            {
                id = "lab" + i.ToString(CultureInfo.InvariantCulture);
            }
            _z = Sdn.Template(id, Taken());
            _z.Uplink = (snap.Nets.FirstOrDefault(n => n.Kind == NetKind.Nat && n.Name == "Default Switch") ?? snap.Nets.FirstOrDefault(n => n.Kind == NetKind.Nat)
                ?? snap.Nets.FirstOrDefault(n => n.Kind == NetKind.External))?.Id.ToString();

            var steps = new List<WizardStep>
            {
                new WizardStep { Title = "Zone", Hint = "La zone regroupe les réseaux. Ses VM y sont connues sous nom.domaine.", Build = ZonePage, Validate = CheckZone, Summary = () => _z.Id + " · " + _z.Domain + " · " + (_z.Kind == SdnZoneType.Vlan ? "VLAN" : "Simple") },
                new WizardStep { Title = "Réseaux", Hint = "Chaque réseau (VNet) a sa plage d'adresses. Vigie propose des plages libres, à l'écart de celles de l'hôte, de Docker et des autres zones.", Build = NetsPage, Validate = CheckNets, Summary = () => string.Join(", ", _z.Vnets.Select(v => v.Id + " " + (v.Subnets.FirstOrDefault()?.Cidr ?? ""))) },
                new WizardStep { Title = "VM DNS", Hint = "Une petite Debian fait passerelle, DHCP et DNS pour toute la zone.", Build = RouterPage, Validate = CheckRouter, Summary = () => _router ? "« " + SdnRun.RouterName(_z) + " » sur " + (_snap.Nets.FirstOrDefault(n => n.Id == _z.UplinkId)?.Name ?? "?") : "pas de VM DNS pour l'instant" },
                new WizardStep { Title = "Machines", Hint = "Facultatif : les VM cochées reçoivent une carte sur le réseau choisi, une adresse et leur nom dans le DNS.", Build = MachinesPage, Validate = CheckMachines, Summary = () => _attach.Count == 0 ? "aucune" : _attach.Count + (_attach.Count > 1 ? " VM à rattacher" : " VM à rattacher") },
                new WizardStep { Title = "Résumé", Hint = "Relisez avant de lancer. Chaque tâche est suivie à droite et tracée dans la Boîte noire.", Build = SummaryPage }
            };
            View = new StepWizard("Nouvelle zone SDN", "Assistant pas à pas : réseaux, sous-réseaux, VM DNS et machines rattachées.", steps, Plan, "Créer la zone");
        }

        private IEnumerable<Cidr> Taken() => _snap.HostSubnets.Concat(_snap.Nets.Where(n => n.Subnet != null).Select(n => n.Subnet.Value));

        // ---------- Briques ----------

        private static Grid Line(string label, UIElement field, double width = 150)
        {
            var g = new Grid { Margin = new Thickness(0, 8, 0, 0) };
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(width) });
            g.ColumnDefinitions.Add(new ColumnDefinition());
            g.Children.Add(new TextBlock { Text = label, Style = S("T.Label"), VerticalAlignment = VerticalAlignment.Center });
            Grid.SetColumn(field, 1);
            g.Children.Add(field);
            return g;
        }

        private static TextBox Text(string value, Action<string> set, string tip = null)
        {
            var b = new TextBox { Text = value ?? "", ToolTip = tip, VerticalAlignment = VerticalAlignment.Center };
            b.TextChanged += (s, e) => set(b.Text.Trim());
            return b;
        }

        private static Border Tile(UIElement child) => new Border { Style = S("Tile"), Padding = new Thickness(12, 8, 12, 10), Margin = new Thickness(0, 8, 0, 0), Child = child };

        // ---------- 1. Zone ----------

        private UIElement ZonePage()
        {
            var p = new StackPanel();
            TextBox domain = null;
            p.Children.Add(Line("Identifiant", Text(_z.Id, v =>
            {
                _z.Id = v.ToLowerInvariant();
                if (!_domainTouched && domain != null && Sdn.IsValidId(_z.Id))
                {
                    domain.Text = _z.Id + ".lab";
                    _domainTouched = false;
                }
            }, "Une lettre minuscule puis lettres et chiffres, 2 à 8 signes : la règle de Proxmox.")));
            domain = Text(_z.Domain, v =>
            {
                _z.Domain = v.ToLowerInvariant();
                _domainTouched = true;
            }, "Les VM sont jointes sous nom.domaine. Évitez un vrai domaine public, il masquerait ses sites.");
            p.Children.Add(Line("Domaine", domain));
            var type = new ComboBox
            {
                ItemsSource = new[] { "Simple : réseaux séparés, numéros attribués par Vigie", "VLAN : numéros de VLAN choisis, comme sur un vrai commutateur" },
                SelectedIndex = _z.Kind == SdnZoneType.Vlan ? 1 : 0
            };
            type.SelectionChanged += (s, e) => _z.Type = type.SelectedIndex == 1 ? nameof(SdnZoneType.Vlan) : nameof(SdnZoneType.Simple);
            p.Children.Add(Line("Type", type));
            p.Children.Add(Note("Sur Hyper-V, la zone devient un commutateur privé « SDN " + "<identifiant> » ; chaque réseau y est un VLAN. Le même modèle s'exporte ensuite vers Proxmox VE.", "T.Label", 14));
            return p;
        }

        private string CheckZone()
        {
            if (!Sdn.IsValidId(_z.Id))
            {
                return "Identifiant refusé : une lettre minuscule puis lettres et chiffres, 2 à 8 signes.";
            }
            if (Sdn.Store.Zones.Any(z => z.Id == _z.Id))
            {
                return "Une zone porte déjà l'identifiant " + _z.Id + ".";
            }
            if (!Sdn.IsValidDomain(_z.Domain))
            {
                return "Domaine refusé : minuscules, chiffres et tirets, au moins deux parties, par exemple lab.local.";
            }
            if (_snap.Nets.Any(n => string.Equals(n.Name, _z.SwitchName, StringComparison.OrdinalIgnoreCase)))
            {
                return "Un commutateur Hyper-V s'appelle déjà « " + _z.SwitchName + " » : choisissez un autre identifiant.";
            }
            // Les réseaux proposés portent le préfixe de la zone : tant qu'ils n'ont pas été vus, ils suivent l'identifiant.
            if (!_vnetsSeen)
            {
                var keep = _z.Vnets.ToList();
                _z.Vnets.Clear();
                foreach (var v in keep)
                {
                    v.Id = Sdn.FreeVnetId(_z);
                    _z.Vnets.Add(v);
                }
            }
            return null;
        }

        // ---------- 2. Réseaux ----------

        private UIElement NetsPage()
        {
            _vnetsSeen = true;
            var p = new StackPanel();
            var vlan = _z.Kind == SdnZoneType.Vlan;
            var heads = Cols();
            Put(heads, Small("Réseau"), 0);
            Put(heads, Small(vlan ? "VLAN" : "N°"), 1);
            Put(heads, Small("Description"), 2);
            Put(heads, Small("Plage"), 3);
            Put(heads, Small("Internet"), 4);
            p.Children.Add(heads);
            foreach (var v in _z.Vnets.ToList())
            {
                var sub = v.Subnets.FirstOrDefault() ?? new SdnSubnet { Cidr = Sdn.FreeSubnet(Sdn.Ranges(_z).Concat(Taken())).ToString() };
                if (v.Subnets.Count == 0)
                {
                    v.Subnets.Add(sub);
                }
                var g = Cols();
                g.Margin = new Thickness(0, 6, 0, 0);
                Put(g, Text(v.Id, x => v.Id = x.ToLowerInvariant(), "Identifiant Proxmox du VNet : une lettre puis lettres et chiffres, 8 signes au plus."), 0);
                var tag = Put(g, Text(v.Tag.ToString(CultureInfo.InvariantCulture), x => v.Tag = int.TryParse(x, NumberStyles.None, CultureInfo.InvariantCulture, out var t) ? t : -1,
                    vlan ? "Numéro de VLAN, de 2 à 4094." : "Numéro interne qui sépare les réseaux sur le commutateur."), 1);
                tag.IsEnabled = vlan;
                Put(g, Text(v.Alias, x => v.Alias = x.Length == 0 ? null : x, "Description libre, reprise par Proxmox (alias)."), 2);
                Put(g, Text(sub.Cidr, x => sub.Cidr = x, "Adresse du réseau et préfixe, par exemple 10.60.1.0/24. La passerelle sera la première adresse, le DHCP de .100 à .199."), 3);
                var snat = new CheckBox { IsChecked = sub.Snat, ToolTip = "Sortie vers Internet par le NAT de la VM DNS (SNAT).", VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center };
                snat.Checked += (s, e) => sub.Snat = true;
                snat.Unchecked += (s, e) => sub.Snat = false;
                Put(g, snat, 4);
                var del = Put(g, new Button { Content = "", Style = S("Btn.Icon"), ToolTip = "Retirer ce réseau", IsEnabled = _z.Vnets.Count > 1 }, 5);
                del.Click += (s, e) =>
                {
                    _z.Vnets.Remove(v);
                    foreach (var k in _attach.Where(a => a.Value == v.Id).Select(a => a.Key).ToList())
                    {
                        _attach.Remove(k);
                    }
                    View.Redraw();
                };
                p.Children.Add(g);
            }
            var add = Knob("Ajouter un réseau", (s, e) =>
            {
                var v = new SdnVnet { Id = Sdn.FreeVnetId(_z), Tag = Sdn.FreeTag(_z) };
                v.Subnets.Add(new SdnSubnet { Cidr = Sdn.FreeSubnet(Sdn.Ranges(_z).Concat(Taken())).ToString() });
                _z.Vnets.Add(v);
                View.Redraw();
            }, "Btn", 10);
            add.HorizontalAlignment = HorizontalAlignment.Left;
            add.IsEnabled = _z.Vnets.Count < 16;
            p.Children.Add(add);
            var iso = new CheckBox { Content = "Isoler les réseaux entre eux", IsChecked = _z.Isolate, Margin = new Thickness(0, 14, 0, 0), ToolTip = "Les VM de réseaux différents ne se joignent plus ; Internet et le DNS restent ouverts." };
            iso.Checked += (s, e) => _z.Isolate = true;
            iso.Unchecked += (s, e) => _z.Isolate = false;
            p.Children.Add(iso);
            p.Children.Add(Note("Plus de réglages (plusieurs sous-réseaux par réseau, plages DHCP, noms fixes) restent possibles ensuite dans le détail de la zone.", "T.Label", 10));
            return p;
        }

        private static Grid Cols()
        {
            var g = new Grid();
            foreach (var w in new double[] { 100, 64, 0, 140, 64, 36 })
            {
                g.ColumnDefinitions.Add(new ColumnDefinition { Width = w <= 0 ? new GridLength(1, GridUnitType.Star) : new GridLength(w) });
            }
            return g;
        }

        private static T Put<T>(Grid g, T el, int col) where T : FrameworkElement
        {
            if (col < 4)
            {
                el.Margin = new Thickness(0, 0, 6, 0);
            }
            Grid.SetColumn(el, col);
            g.Children.Add(el);
            return el;
        }

        private static TextBlock Small(string text) => new TextBlock { Text = text, Style = S("T.Label") };

        private string CheckNets()
        {
            if (_z.Vnets.Count == 0)
            {
                return "Gardez au moins un réseau.";
            }
            var copy = Sdn.Clone(_z);
            copy.Switch = copy.Router = null;
            return Sdn.Check(copy, Sdn.Store.Zones);
        }

        // ---------- 3. VM DNS ----------

        private UIElement RouterPage()
        {
            var p = new StackPanel();
            var make = new CheckBox { Content = "Créer la VM DNS maintenant (recommandé)", IsChecked = _router, FontWeight = FontWeights.SemiBold };
            make.Checked += (s, e) =>
            {
                _router = true;
                View.Redraw();
            };
            make.Unchecked += (s, e) =>
            {
                _router = false;
                View.Redraw();
            };
            p.Children.Add(make);
            p.Children.Add(Note(_router
                ? "Debian 13 officielle, 1 vCPU, 1 Go de mémoire, 8 Go de disque, sans mot de passe : Vigie la pilote par une clé SSH propre. Téléchargement d'environ 350 Mo la première fois, empreinte contrôlée."
                : "Sans VM DNS, seul le commutateur est créé : pas de DHCP, ni de DNS, ni d'Internet pour les VM. Vous pourrez la créer plus tard depuis la zone.", "T.Label", 4));

            var outs = _snap.Nets.Where(n => n.Kind != NetKind.Private).ToList();
            var up = new ComboBox { ItemsSource = outs.Select(n => n.Name + " · " + n.KindText).ToList(), SelectedIndex = outs.FindIndex(n => n.Id == _z.UplinkId), IsEnabled = _router };
            up.SelectionChanged += (s, e) =>
            {
                if (up.SelectedIndex >= 0)
                {
                    _z.Uplink = outs[up.SelectedIndex].Id.ToString();
                }
            };
            up.ToolTip = "Réseau par lequel la VM DNS rejoint Internet et par lequel Vigie la pilote. Le Default Switch convient presque toujours.";
            p.Children.Add(Line("Sortie vers Internet", up));

            var folder = new Grid();
            folder.ColumnDefinitions.Add(new ColumnDefinition());
            folder.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var box = Text(_folder, v => _folder = v);
            box.IsEnabled = _router;
            folder.Children.Add(box);
            var browse = new Button { Content = "Parcourir", Style = S("Btn"), Margin = new Thickness(6, 0, 0, 0), IsEnabled = _router };
            browse.Click += (s, e) =>
            {
                using var d = new System.Windows.Forms.FolderBrowserDialog { SelectedPath = _folder };
                if (d.ShowDialog() == System.Windows.Forms.DialogResult.OK)
                {
                    box.Text = d.SelectedPath;
                }
            };
            Grid.SetColumn(browse, 1);
            folder.Children.Add(browse);
            p.Children.Add(Line("Dossier de la VM", folder));
            var dns = Text(_z.Upstream, v => _z.Upstream = v.Length == 0 ? null : v, "Vide : la passerelle du réseau de sortie. Sinon jusqu'à trois adresses, par exemple 9.9.9.9, 1.1.1.1.");
            p.Children.Add(Line("DNS extérieurs", dns));
            p.Children.Add(Note("Vide : la VM DNS relaie vers la passerelle de son réseau de sortie.", "T.Label", 2));
            return p;
        }

        private string CheckRouter()
        {
            var check = Sdn.Check(Sdn.Clone(_z), Sdn.Store.Zones);
            if (check != null)
            {
                return check;
            }
            if (!_router)
            {
                return null;
            }
            if (!(_z.UplinkId is Guid up) || _snap.Nets.All(n => n.Id != up))
            {
                return "Choisissez la sortie vers Internet de la VM DNS (le Default Switch en général).";
            }
            _folder = (_folder ?? "").Trim().TrimEnd('\\');
            var bad = HyperV.CheckFolder(_folder);
            if (bad != null)
            {
                return bad;
            }
            var name = SdnRun.RouterName(_z);
            if (_snap.Vms.Any(v => string.Equals(v.Name, name, StringComparison.OrdinalIgnoreCase)))
            {
                return "Une VM s'appelle déjà « " + name + " ».";
            }
            if (HyperV.DiskExists(_folder, name))
            {
                return "Ce dossier contient déjà le disque d'une VM « " + name + " ».";
            }
            return null;
        }

        // ---------- 4. Machines ----------

        /// <summary>Une carte ne s'ajoute à chaud qu'à une VM de génération 2 en marche, ou à une VM éteinte.</summary>
        private static string Blocked(VmInfo vm) => vm.Off ? null : vm.Generation == 1 ? "génération 1 : à arrêter d'abord" : vm.Saved || vm.Paused ? "enregistrée ou en pause : à reprendre ou arrêter" : null;

        private UIElement MachinesPage()
        {
            var p = new StackPanel();
            var vms = _snap.Vms.OrderBy(v => v.Name).ToList();
            var nets = _z.Vnets.Select(v => v.Id).ToList();
            foreach (var k in _attach.Where(a => !nets.Contains(a.Value)).Select(a => a.Key).ToList())
            {
                _attach.Remove(k);
            }
            if (vms.Count == 0)
            {
                p.Children.Add(Note("Aucune VM sur ce poste pour l'instant. Rattachez-les plus tard depuis la zone.", "T.Body", 0));
                return p;
            }
            foreach (var vm in vms)
            {
                var why = Blocked(vm);
                var g = new Grid { Margin = new Thickness(0, 4, 0, 0) };
                g.ColumnDefinitions.Add(new ColumnDefinition());
                g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(150) });
                var check = new CheckBox { IsChecked = _attach.ContainsKey(vm.Id), IsEnabled = why == null, VerticalAlignment = VerticalAlignment.Center };
                var label = new StackPanel();
                label.Children.Add(new TextBlock { Text = vm.Name, Style = S("T.Body"), FontWeight = FontWeights.SemiBold });
                label.Children.Add(new TextBlock { Text = vm.StateText + (why != null ? " · " + why : ""), Style = S("T.Label") });
                check.Content = label;
                g.Children.Add(check);
                var net = new ComboBox { ItemsSource = nets, SelectedItem = _attach.TryGetValue(vm.Id, out var cur) ? cur : nets.FirstOrDefault(), IsEnabled = _attach.ContainsKey(vm.Id), VerticalAlignment = VerticalAlignment.Center };
                net.SelectionChanged += (s, e) =>
                {
                    if (_attach.ContainsKey(vm.Id) && net.SelectedItem is string id)
                    {
                        _attach[vm.Id] = id;
                    }
                };
                check.Checked += (s, e) =>
                {
                    _attach[vm.Id] = net.SelectedItem as string ?? nets[0];
                    net.IsEnabled = true;
                };
                check.Unchecked += (s, e) =>
                {
                    _attach.Remove(vm.Id);
                    net.IsEnabled = false;
                };
                Grid.SetColumn(net, 1);
                g.Children.Add(net);
                p.Children.Add(Tile(g));
            }
            p.Children.Add(Note("Chaque VM reçoit une carte de plus : ses autres cartes ne bougent pas. Une VM créée par Vigie active seule le DHCP sur cette carte ; ailleurs, activez-le dans l'invité.", "T.Label", 10));
            return p;
        }

        private string CheckMachines()
        {
            foreach (var a in _attach)
            {
                var vm = _snap.Vms.FirstOrDefault(v => v.Id == a.Key);
                if (vm == null)
                {
                    return "Une VM cochée n'existe plus : relisez Hyper-V.";
                }
                if (Blocked(vm) is string why)
                {
                    return vm.Name + " : " + why + ".";
                }
                if (_z.Vnets.All(v => v.Id != a.Value))
                {
                    return vm.Name + " : choisissez son réseau.";
                }
            }
            return null;
        }

        // ---------- 5. Résumé ----------

        private UIElement SummaryPage()
        {
            var p = new StackPanel();
            var zone = new StackPanel();
            zone.Children.Add(Row("Zone", _z.Id + " · " + (_z.Kind == SdnZoneType.Vlan ? "VLAN" : "Simple") + " · domaine " + _z.Domain, 130));
            zone.Children.Add(Row("Commutateur", "« " + _z.SwitchName + " », privé", 130));
            foreach (var v in _z.Vnets)
            {
                var s = v.Subnets[0];
                var c = Sdn.Parse(s);
                var (a, b) = Sdn.RangeOf(s, c);
                zone.Children.Add(Row("Réseau " + v.Id, c + " · passerelle " + Cidr.Format(Sdn.GatewayOf(s, c)) + " · DHCP " + Cidr.Format(a) + "–" + Cidr.Format(b) + (s.Snat ? " · Internet" : " · sans Internet")
                    + (_z.Kind == SdnZoneType.Vlan ? " · VLAN " + v.Tag : ""), 130));
            }
            if (_z.Isolate)
            {
                zone.Children.Add(Row("Isolement", "les réseaux ne se joignent pas entre eux", 130));
            }
            p.Children.Add(Tile(zone));

            var router = new StackPanel();
            if (_router)
            {
                var up = _snap.Nets.FirstOrDefault(n => n.Id == _z.UplinkId);
                router.Children.Add(Row("VM DNS", "« " + SdnRun.RouterName(_z) + " » dans " + _folder, 130));
                router.Children.Add(Row("Sortie", up?.Name ?? "?", 130));
                router.Children.Add(Row("DNS", "dns." + _z.Domain + (Sdn.UpstreamIps(_z).Count > 0 ? ", relaie vers " + string.Join(", ", Sdn.UpstreamIps(_z).Select(Cidr.Format)) : ", relaie vers la passerelle de sortie"), 130));
            }
            else
            {
                router.Children.Add(Row("VM DNS", "pas maintenant", 130));
            }
            p.Children.Add(Tile(router));

            var vms = new StackPanel();
            if (_attach.Count == 0)
            {
                vms.Children.Add(Row("Machines", "aucune pour l'instant", 130));
            }
            foreach (var a in _attach)
            {
                var vm = _snap.Vms.FirstOrDefault(v => v.Id == a.Key);
                if (vm == null)
                {
                    continue;
                }
                var host = CloudSeed.HostName(vm.Name);
                vms.Children.Add(Row(vm.Name, "sur " + a.Value + (Sdn.IsValidLabel(host) ? ", jointe sous " + host + "." + _z.Domain : ""), 130));
            }
            p.Children.Add(Tile(vms));
            p.Children.Add(Note(_router ? "Durée habituelle : 2 à 4 minutes, plus le téléchargement de l'image la première fois." : "Quelques secondes.", "T.Label", 10));
            return p;
        }

        // ---------- Mise en place ----------

        private SdnZone Stored => Sdn.Store.Zones.FirstOrDefault(z => z.Id == ZoneId);

        private List<WizardTask> Plan()
        {
            var tasks = new List<WizardTask>
            {
                new WizardTask
                {
                    Title = "Enregistrer la zone " + _z.Id,
                    Hint = "Zone et réseaux écrits dans les réglages de Vigie, rien encore sur Hyper-V.",
                    Run = r =>
                    {
                        var copy = Sdn.Clone(_z);
                        var bad = Sdn.Check(copy, Sdn.Store.Zones);
                        if (bad != null)
                        {
                            return System.Threading.Tasks.Task.FromResult(bad);
                        }
                        Sdn.Store.Zones.Add(copy);
                        Sdn.Save();
                        ZoneId = copy.Id;
                        Journal.Note("Zone SDN " + copy.Id + " créée par l'assistant", Json.Write(copy));
                        r.Log(copy.Vnets.Count + (copy.Vnets.Count > 1 ? " réseaux enregistrés" : " réseau enregistré") + ", domaine " + copy.Domain);
                        return System.Threading.Tasks.Task.FromResult<string>(null);
                    }
                }
            };
            if (_router)
            {
                tasks.Add(new WizardTask
                {
                    Title = "Télécharger l'image et créer la VM DNS",
                    Hint = "Debian 13 officielle, environ 350 Mo la première fois, empreinte contrôlée ; puis disque de 8 Go et commutateur privé.",
                    Run = async r =>
                    {
                        // Reprise : une VM DNS déjà créée par une tentative précédente est gardée.
                        if (Stored.RouterId is Guid g && (await HyperV.List()).Any(v => v.Id == g))
                        {
                            r.Log("VM DNS déjà créée.");
                            return null;
                        }
                        return await SdnRun.CreateRouterVm(Stored, _folder, r.Log, r.Progress, r.Ct);
                    }
                });
                tasks.Add(new WizardTask { Title = "Premier démarrage de la VM DNS", Hint = "La VM se configure seule et ouvre SSH à la clé de Vigie : une à deux minutes.", Run = r => SdnRun.BootRouter(Stored, r.Log, r.Ct) });
                tasks.Add(new WizardTask { Title = "Configurer DHCP, DNS, routage et pare-feu", Hint = "Carte sur la zone, puis dnsmasq et nftables envoyés par SSH : environ une minute.", Run = r => SdnRun.Apply(Stored, r.Log, r.Ct) });
            }
            else
            {
                tasks.Add(new WizardTask { Title = "Créer le commutateur privé", Hint = "Commutateur Hyper-V « " + _z.SwitchName + " », quelques secondes.", Run = r => SdnRun.Apply(Stored, r.Log, r.Ct) });
            }

            foreach (var a in _attach.ToList())
            {
                var name = _snap.Vms.FirstOrDefault(v => v.Id == a.Key)?.Name ?? a.Key.ToString();
                tasks.Add(new WizardTask
                {
                    Title = "Rattacher " + name + " à " + a.Value,
                    Hint = "Nouvelle carte sur le réseau, nom ajouté au DNS, DHCP activé dans la VM si Vigie la pilote.",
                    Run = async r =>
                    {
                        var s = await VmNet.Read();
                        var vm = s.Vms.FirstOrDefault(v => v.Id == a.Key);
                        if (vm == null)
                        {
                            return name + " n'existe plus.";
                        }
                        var z = Stored;
                        var vnet = z.Vnets.FirstOrDefault(v => v.Id == a.Value);
                        if (vnet == null)
                        {
                            return "Le réseau " + a.Value + " n'existe plus.";
                        }
                        // Reprise après un échec : une carte déjà posée sur la zone n'est pas doublée.
                        if (Sdn.Members(z, s).Any(m => m.Vm.Id == vm.Id && !m.Router))
                        {
                            r.Log(name + " est déjà sur la zone.");
                            return null;
                        }
                        return await SdnRun.Attach(z, vm, vnet, null, r.Log, r.Ct);
                    }
                });
            }

            if (_router)
            {
                tasks.Add(new WizardTask
                {
                    Title = "Vérifier le DHCP et le DNS",
                    Hint = "Lecture des baux distribués par la VM DNS.",
                    Run = async r =>
                    {
                        var (leases, error) = await SdnRun.Leases(Stored);
                        if (error != null)
                        {
                            return "VM DNS injoignable pour la vérification : " + error;
                        }
                        r.Log(leases.Count == 0
                            ? "Le DHCP répond. Aucun bail pour l'instant : les VM en recevront un à leur prochaine demande."
                            : leases.Count + (leases.Count > 1 ? " baux : " : " bail : ") + string.Join(", ", leases.Take(6).Select(l => (l.Name ?? "?") + " " + l.Ip)));
                        return null;
                    }
                });
            }
            return tasks;
        }
    }
}

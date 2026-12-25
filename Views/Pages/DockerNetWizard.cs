using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using Vigie.Core;
using Vigie.Core.Virt;
using static Vigie.Views.Pages.PanelKit;

namespace Vigie.Views.Pages
{
    /// <summary>
    /// Assistant de création d'un réseau Docker : machine, type, adressage, conteneurs à brancher, résumé avec les commandes exactes,
    /// puis mise en place suivie tâche par tâche. Les moteurs viennent de la carte Docker, déjà lus.
    /// </summary>
    public sealed class DockerNetWizard
    {
        private readonly List<DEngine> _engines;
        private readonly IEnumerable<Cidr> _hostNets;
        private readonly DockerNetSpec _spec = new DockerNetSpec { Parent = "eth0" };
        private DEngine _engine;
        private string _autoSubnet;

        public StepWizard View { get; }

        /// <summary>Nom du réseau, une fois créé.</summary>
        public string Created { get; private set; }

        private static System.Windows.Style S(string key) => PanelKit.Style(key);

        public DockerNetWizard(List<DEngine> engines, string engineKey, NetSnapshot net)
        {
            _engines = engines.Where(e => e.SameAs == null).ToList();
            _hostNets = net == null ? new List<Cidr>() : net.HostSubnets.Concat(net.Nets.Where(n => n.Subnet != null).Select(n => n.Subnet.Value)).ToList();
            _engine = _engines.FirstOrDefault(e => e.Read && e.Ref.Key == engineKey) ?? _engines.FirstOrDefault(e => e.Read);
            Fill();

            var steps = new List<WizardStep>
            {
                new WizardStep { Title = "Machine", Hint = "Le moteur Docker qui portera le réseau. Un réseau Docker reste propre à sa machine, sauf overlay sous Swarm.", Build = MachinePage, Validate = () => _engine?.Read == true ? null : "Choisissez une machine dont le moteur Docker a été lu.", Summary = () => _engine?.Ref.Name },
                new WizardStep { Title = "Type", Hint = "Le pilote décide de ce que voient les conteneurs : leurs voisins, Internet, ou le réseau de la machine.", Build = KindPage, Validate = CheckKind, Summary = () => KindText(_spec.Kind) },
                new WizardStep { Title = "Adressage", Hint = "Nom et plage d'adresses. Vigie propose une plage libre, à l'écart des réserves de Docker et des réseaux de l'hôte.", Build = AddressPage, Validate = () => DockerNets.Check(_spec, _engine), Summary = () => _spec.Name + " · " + (_spec.Subnet ?? "plage de Docker") },
                new WizardStep { Title = "Conteneurs", Hint = "Facultatif : les conteneurs cochés sont branchés sur le nouveau réseau, en plus de leurs réseaux actuels.", Build = BoxesPage, Summary = () => _spec.Connect.Count == 0 ? "aucun" : _spec.Connect.Count + (_spec.Connect.Count > 1 ? " conteneurs à brancher" : " conteneur à brancher") },
                new WizardStep { Title = "Résumé", Hint = "Relisez les commandes avant de lancer. Chaque tâche est suivie à droite et tracée dans la Boîte noire.", Build = SummaryPage }
            };
            View = new StepWizard("Nouveau réseau Docker", "Assistant pas à pas : machine, type, adressage et conteneurs à brancher.", steps, Plan, "Créer le réseau");
        }

        private static string KindText(DockerNetKind k) => k == DockerNetKind.Bridge ? "pont" : k == DockerNetKind.Internal ? "pont interne, sans Internet" : k == DockerNetKind.Macvlan ? "macvlan" : "overlay Swarm";

        /// <summary>Nom et plage proposés pour la machine choisie ; une saisie de l'utilisateur n'est pas écrasée.</summary>
        private void Fill()
        {
            if (_engine == null)
            {
                return;
            }
            if (_spec.Name == null || _engine.Nets.Any(n => n.Name == _spec.Name))
            {
                var name = "app-net";
                for (var i = 2; _engine.Nets.Any(n => n.Name == name); i++)
                {
                    name = "app-net" + i;
                }
                _spec.Name = name;
            }
            var free = DockerNets.Free(_engine.Nets.SelectMany(n => n.Subnets).Concat(_hostNets)).ToString();
            if (_spec.Subnet == null || _spec.Subnet == _autoSubnet)
            {
                _spec.Subnet = _spec.Kind == DockerNetKind.Macvlan ? null : free;
            }
            _autoSubnet = _spec.Subnet;
        }

        private static Border Tile(UIElement child, bool on = false) => new Border
        {
            Style = S("Tile"),
            Padding = new Thickness(12, 8, 12, 10),
            Margin = new Thickness(0, 8, 0, 0),
            Background = (System.Windows.Media.Brush)Application.Current.FindResource(on ? "B.AccentSoft" : "B.PanelHi"),
            Child = child
        };

        private static StackPanel Choice(string title, string text)
        {
            var p = new StackPanel();
            p.Children.Add(new TextBlock { Text = title, Style = S("T.Body"), FontWeight = FontWeights.SemiBold });
            p.Children.Add(new TextBlock { Text = text, Style = S("T.Label"), TextWrapping = TextWrapping.Wrap });
            return p;
        }

        private static Grid Line(string label, UIElement field)
        {
            var g = new Grid { Margin = new Thickness(0, 8, 0, 0) };
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(170) });
            g.ColumnDefinitions.Add(new ColumnDefinition());
            g.Children.Add(new TextBlock { Text = label, Style = S("T.Label"), VerticalAlignment = VerticalAlignment.Center });
            Grid.SetColumn(field, 1);
            g.Children.Add(field);
            return g;
        }

        private static TextBox Text(string value, Action<string> set, string tip)
        {
            var b = new TextBox { Text = value ?? "", ToolTip = tip, VerticalAlignment = VerticalAlignment.Center };
            b.TextChanged += (s, e) => set(b.Text.Trim());
            return b;
        }

        /// <summary>La carte choisie se met en valeur : la page est redessinée après l'événement du bouton, pas pendant.</summary>
        private void Later() => View.Dispatcher.BeginInvoke(new Action(View.Redraw));

        // ---------- 1. Machine ----------

        private UIElement MachinePage()
        {
            var p = new StackPanel();
            foreach (var e in _engines)
            {
                var r = new RadioButton
                {
                    GroupName = "engine",
                    IsChecked = e == _engine,
                    IsEnabled = e.Read,
                    Content = Choice(e.Ref.Name + (e.Ref.Kind == EngineKind.Host ? "" : " · " + e.Ref.KindText + (e.Ref.Ip != null ? " " + e.Ref.Ip : "")),
                        e.Read ? e.Summary + " · " + e.Nets.Count(n => !n.Builtin) + " réseau(x) créés" + (e.Swarm ? " · Swarm actif" : "") : e.Problem ?? "moteur non lu")
                };
                var engine = e;
                r.Checked += (s, a) =>
                {
                    _engine = engine;
                    Fill();
                    Later();
                };
                p.Children.Add(Tile(r, e == _engine));
            }
            if (_engines.Count == 0)
            {
                p.Children.Add(Note("Aucun moteur Docker lu. Démarrez Docker Desktop ou le service Docker, puis actualisez la carte.", "T.Body", 0));
            }
            p.Children.Add(Note("Une machine grisée n'a pas pu être lue : Docker arrêté, ou VM sans accès SSH. Son état s'affiche sur la carte.", "T.Label", 10));
            return p;
        }

        // ---------- 2. Type ----------

        private string Unavailable(DockerNetKind k) =>
            k == DockerNetKind.Overlay && _engine?.Swarm != true ? "Swarm inactif sur cette machine"
            : k == DockerNetKind.Macvlan && _engine?.Ref.Kind == EngineKind.Host ? "pas avec Docker Desktop, dont le moteur vit dans sa propre VM"
            : null;

        private UIElement KindPage()
        {
            var p = new StackPanel();
            var kinds = new[]
            {
                (DockerNetKind.Bridge, "Pont (bridge), recommandé", "Les conteneurs se trouvent par leur nom et sortent sur Internet par le NAT de la machine. Seuls les ports publiés sont joignables de l'extérieur."),
                (DockerNetKind.Internal, "Pont interne, sans Internet", "Comme un pont, sans aucune sortie : une base de données que seuls ses voisins doivent joindre."),
                (DockerNetKind.Macvlan, "macvlan, adresse sur le réseau de la machine", "Chaque conteneur a sa propre adresse sur le réseau de la VM, comme une machine de plus. La machine elle-même ne joint pas ses conteneurs macvlan."),
                (DockerNetKind.Overlay, "Overlay, entre plusieurs machines (Swarm)", "Un seul réseau pour les conteneurs de tous les nœuds Swarm. Demande 2377/tcp, 7946/tcp+udp et 4789/udp ouverts entre eux.")
            };
            foreach (var (kind, title, text) in kinds)
            {
                var why = Unavailable(kind);
                var r = new RadioButton { GroupName = "kind", IsChecked = _spec.Kind == kind, IsEnabled = why == null, Content = Choice(title, why == null ? text : text + " Indisponible : " + why + ".") };
                var k = kind;
                r.Checked += (s, a) =>
                {
                    var was = _spec.Kind;
                    _spec.Kind = k;
                    // Passer à macvlan ou en revenir change le sens de la plage : la proposition suit, une saisie reste.
                    if ((was == DockerNetKind.Macvlan) != (k == DockerNetKind.Macvlan))
                    {
                        if (k == DockerNetKind.Macvlan && _spec.Subnet == _autoSubnet)
                        {
                            _spec.Subnet = null;
                            _autoSubnet = null;
                        }
                        else if (was == DockerNetKind.Macvlan && _spec.Subnet == null)
                        {
                            Fill();
                        }
                    }
                    Later();
                };
                p.Children.Add(Tile(r, _spec.Kind == kind));
            }
            return p;
        }

        private string CheckKind() => Unavailable(_spec.Kind) is string why ? "Ce type n'est pas possible ici : " + why + "." : null;

        // ---------- 3. Adressage ----------

        private UIElement AddressPage()
        {
            var p = new StackPanel();
            p.Children.Add(Line("Nom du réseau", Text(_spec.Name, v => _spec.Name = v, "Lettres, chiffres, point, tiret et souligné. Les conteneurs le citent dans leur docker-compose.yml.")));
            var mac = _spec.Kind == DockerNetKind.Macvlan;
            if (mac)
            {
                p.Children.Add(Line("Interface de la machine", Text(_spec.Parent, v => _spec.Parent = v, "Carte de la VM qui porte le réseau, par exemple eth0. La commande « ip -o link » la donne.")));
            }
            p.Children.Add(Line(mac ? "Plage du réseau de la machine" : "Plage d'adresses", Text(_spec.Subnet, v => _spec.Subnet = v.Length == 0 ? null : v,
                mac ? "Le réseau sur lequel est branchée la carte, par exemple 192.168.1.0/24." : "Vide : Docker prend une plage dans ses réserves.")));
            p.Children.Add(Line("Passerelle", Text(_spec.Gateway, v => _spec.Gateway = v.Length == 0 ? null : v,
                mac ? "La box ou le routeur du réseau, par exemple 192.168.1.1." : "Vide : la première adresse de la plage.")));
            p.Children.Add(Line("Adresses des conteneurs", Text(_spec.IpRange, v => _spec.IpRange = v.Length == 0 ? null : v,
                "Facultatif : une partie de la plage réservée aux conteneurs, par exemple 10.80.1.128/25.")));
            if (_spec.Kind == DockerNetKind.Overlay)
            {
                var att = new CheckBox { Content = "Ouvert aux conteneurs lancés hors Swarm (attachable)", IsChecked = _spec.Attachable, Margin = new Thickness(170, 10, 0, 0) };
                att.Checked += (s, a) => _spec.Attachable = true;
                att.Unchecked += (s, a) => _spec.Attachable = false;
                p.Children.Add(att);
            }
            p.Children.Add(Note(mac
                ? "Choisissez pour les conteneurs une partie du réseau que le DHCP de la box ne distribue pas, sinon deux machines pourraient prendre la même adresse."
                : "Videz la plage pour laisser Docker choisir. Une plage fixe évite qu'un réseau recréé change d'adresses.", "T.Label", 12));
            return p;
        }

        // ---------- 4. Conteneurs ----------

        private UIElement BoxesPage()
        {
            var p = new StackPanel();
            var boxes = _engine?.Boxes.OrderByDescending(b => b.Running).ThenBy(b => b.Service ?? b.Name).ToList() ?? new List<DContainer>();
            _spec.Connect.RemoveAll(id => boxes.All(b => b.Id != id));
            if (boxes.Count == 0)
            {
                p.Children.Add(Note("Aucun conteneur sur " + _engine?.Ref.Name + ". Les prochains s'y brancheront par leur docker-compose.yml.", "T.Body", 0));
                return p;
            }
            foreach (var b in boxes)
            {
                var c = new CheckBox
                {
                    IsChecked = _spec.Connect.Contains(b.Id),
                    IsEnabled = DockerMap.IsValidId(b.Id),
                    Content = Choice((b.Service ?? b.Name) + (b.Project != null ? " · " + b.Project : ""), b.Image + " · " + b.Status + (b.Nets.Count > 0 ? " · déjà sur " + string.Join(", ", b.Nets) : ""))
                };
                var id = b.Id;
                c.Checked += (s, a) =>
                {
                    if (!_spec.Connect.Contains(id))
                    {
                        _spec.Connect.Add(id);
                    }
                };
                c.Unchecked += (s, a) => _spec.Connect.Remove(id);
                p.Children.Add(Tile(c));
            }
            p.Children.Add(Note("Un conteneur branché garde ses autres réseaux. Pour qu'il y revienne après un « docker compose up », ajoutez le réseau à son docker-compose.yml en external.", "T.Label", 10));
            return p;
        }

        // ---------- 5. Résumé ----------

        private UIElement SummaryPage()
        {
            var p = new StackPanel();
            var info = new StackPanel();
            info.Children.Add(Row("Machine", _engine.Ref.Name + (_engine.Ref.Kind == EngineKind.Host ? "" : " · " + _engine.Ref.KindText), 140));
            info.Children.Add(Row("Réseau", _spec.Name + " · pilote " + _spec.Driver + (_spec.Kind == DockerNetKind.Internal ? ", interne" : ""), 140));
            var gateway = _spec.Gateway ?? (Cidr.TryParse(_spec.Subnet, out var c) ? c.Gateway : "?");
            info.Children.Add(Row("Plage", _spec.Subnet == null ? "choisie par Docker" : _spec.Subnet + " · passerelle " + gateway + (_spec.IpRange != null ? " · conteneurs " + _spec.IpRange : ""), 140));
            if (_spec.Kind == DockerNetKind.Macvlan)
            {
                info.Children.Add(Row("Interface", _spec.Parent, 140));
            }
            var names = _spec.Connect.Select(id => _engine.Boxes.FirstOrDefault(b => b.Id == id)).Where(b => b != null).Select(b => b.Service ?? b.Name).ToList();
            info.Children.Add(Row("Conteneurs", names.Count == 0 ? "aucun pour l'instant" : string.Join(", ", names), 140));
            p.Children.Add(Tile(info));

            p.Children.Add(Note("Commandes envoyées à Docker", "T.Label", 14));
            var lines = new List<string> { "docker " + DockerNets.CreateArgs(_spec) };
            lines.AddRange(_spec.Connect.Select(id => "docker " + DockerNets.ConnectArgs(_spec.Name, id)));
            p.Children.Add(new TextBox
            {
                Text = string.Join(Environment.NewLine, lines),
                IsReadOnly = true,
                FontFamily = (System.Windows.Media.FontFamily)Application.Current.FindResource("FontMono"),
                FontSize = 11.5,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 4, 0, 0)
            });
            p.Children.Add(Note("Pour s'en servir dans un projet Compose : « networks: { " + _spec.Name + ": { external: true } } ».", "T.Label", 10));
            return p;
        }

        // ---------- Mise en place ----------

        private List<WizardTask> Plan()
        {
            var r = _engine.Ref;
            var spec = _spec;
            var tasks = new List<WizardTask>
            {
                new WizardTask
                {
                    Title = "Vérifier le moteur Docker de " + r.Name,
                    Hint = "Docker répond, le nom et la plage sont encore libres.",
                    Run = async run =>
                    {
                        var fresh = await DockerMap.Read(r, run.Ct);
                        if (!fresh.Read)
                        {
                            return fresh.Problem ?? "Moteur Docker injoignable.";
                        }
                        var bad = DockerNets.Check(spec, fresh);
                        if (bad != null)
                        {
                            return bad;
                        }
                        _engine = fresh;
                        run.Log("Docker " + fresh.Version + " répond, " + fresh.Nets.Count + " réseaux déjà présents.");
                        return null;
                    }
                },
                new WizardTask
                {
                    Title = "Créer le réseau " + spec.Name,
                    Hint = "docker network create, quelques secondes.",
                    Run = async run =>
                    {
                        run.Log("docker " + DockerNets.CreateArgs(spec));
                        var res = await DockerNets.Create(r, spec);
                        var output = DockerPanel.Trim(res.Out + res.Err).Trim();
                        Journal.Note("Réseau Docker " + spec.Name + " sur " + r.Name, "docker " + DockerNets.CreateArgs(spec) + "\n" + output, res.Ok ? JournalLevel.Success : JournalLevel.Error);
                        if (!res.Ok || output.Contains("NO_DOCKER"))
                        {
                            return output.Length > 0 ? output : "Docker a refusé la création.";
                        }
                        Created = spec.Name;
                        run.Log("Réseau créé : " + (output.Length > 12 ? output.Substring(0, 12) : output));
                        return null;
                    }
                }
            };
            foreach (var id in spec.Connect.ToList())
            {
                var box = _engine.Boxes.FirstOrDefault(b => b.Id == id);
                var name = box?.Service ?? box?.Name ?? id.Substring(0, 12);
                tasks.Add(new WizardTask
                {
                    Title = "Brancher " + name,
                    Hint = "docker network connect : le conteneur garde ses autres réseaux.",
                    Run = async run =>
                    {
                        var res = await DockerNets.Connect(r, spec.Name, id);
                        var output = DockerPanel.Trim(res.Out + res.Err).Trim();
                        if (!res.Ok)
                        {
                            return output.Length > 0 ? output : "Docker a refusé le branchement.";
                        }
                        run.Log(name + " est sur " + spec.Name + ".");
                        return null;
                    }
                });
            }
            tasks.Add(new WizardTask
            {
                Title = "Relire le réseau",
                    Hint = "Plage attribuée et conteneurs présents.",
                Run = async run =>
                {
                    var fresh = await DockerMap.Read(r, run.Ct);
                    var n = fresh.Nets.FirstOrDefault(x => x.Name == spec.Name);
                    if (n == null)
                    {
                        return "Le réseau " + spec.Name + " n'apparaît pas sur " + r.Name + ".";
                    }
                    run.Log((n.Subnets.Count > 0 ? string.Join(", ", n.Subnets) : "plage inconnue") + " · "
                        + (n.Members.Count == 0 ? "aucun conteneur en marche dessus" : string.Join(", ", n.Members.Select(m => m.Key + (m.Value.Length > 0 ? " " + m.Value : "")))));
                    return null;
                }
            });
            return tasks;
        }
    }
}

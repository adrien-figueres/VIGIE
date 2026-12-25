using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Vigie.Core;
using Vigie.Core.Virt;
using Vigie.Visual;

namespace Vigie.Views.Pages
{
    /// <summary>
    /// Schéma du réseau des VM. Il montre toujours l'état réel relu sur Hyper-V, et par-dessus les gestes pas encore appliqués
    /// (<see cref="NetDraft"/>) en pointillés : rien ne touche au système avant Appliquer.
    /// </summary>
    public partial class NetPanel : UserControl
    {
        private static readonly TimeSpan DockerEvery = TimeSpan.FromMinutes(1);
        private const int MaxBoxesShown = 3;

        private readonly DispatcherTimer _poll = new DispatcherTimer { Interval = TimeSpan.FromSeconds(10) };
        private readonly Dictionary<Guid, DockerState> _guests = new Dictionary<Guid, DockerState>();
        private readonly Dictionary<Guid, DateTime> _guestRead = new Dictionary<Guid, DateTime>();
        private DockerState _hostDocker = new DockerState();
        private DateTime _hostRead;
        private NetSnapshot _snap = new NetSnapshot();
        private NetDraft _draft = new NetDraft();
        private bool _reading, _applying, _fitted, _dockerReading, _loaded;

        /// <summary>Résumé pour le sous-titre de la page.</summary>
        public event Action<string> Summary;

        public NetPanel()
        {
            InitializeComponent();
            _poll.Tick += (s, e) => _ = Refresh();
            Canvas.SelectionChanged += key => ShowDetail();
            Canvas.NodeMoved += OnNodeMoved;
            Canvas.LinkDrawn += OnLinkDrawn;
            Canvas.DeleteRequested += DeleteSelected;
        }

        public void Resume()
        {
            _poll.Start();
            _ = ResumeAsync();
        }

        // Une seule tentative à chaque retour sur l'onglet : un réseau impossible à recréer ne doit pas remplir le Journal.
        private async Task ResumeAsync()
        {
            ShowLogon();
            await VmNet.Restore();
            await Refresh();
        }

        public void Suspend() => _poll.Stop();

        private void ShowLogon()
        {
            var on = LogonRestore.IsOn;
            var registered = LogonRestore.Registered;
            var blocked = LogonRestore.Blocked;
            LogonToggle.IsChecked = on;
            LogonToggle.IsEnabled = on || blocked == null;

            var lines = new List<string>();
            if (blocked != null)
            {
                lines.Add(blocked);
            }
            else if (registered != null && !on)
            {
                lines.Add("Réglée pour une autre copie de Vigie : " + registered + ". La cocher ici la reprend.");
            }
            else if (on && LogonRestore.MutedByWindows)
            {
                lines.Add("Coupée dans les applications de démarrage de Windows : à réactiver là-bas.");
            }
            else
            {
                lines.Add("Windows efface les réseaux NAT à chaque redémarrage. Cette option les recrée sans ouvrir Vigie, par une entrée de démarrage de votre compte, retirée en décochant. Une VM lancée par l'hôte avant votre ouverture de session ne trouvera pas son réseau.");
            }
            if (LogonRestore.LastRun is string last)
            {
                lines.Add("Dernier passage, le " + last);
            }
            LogonNote.Text = string.Join("\n", lines);
        }

        private void OnLogonToggle(object sender, RoutedEventArgs e)
        {
            var on = LogonToggle.IsChecked == true;
            var error = on ? LogonRestore.Enable() : LogonRestore.Disable();
            if (error != null)
            {
                Toast.Show(error, ToastKind.Warn);
            }
            else
            {
                Journal.Note(on ? "Recréation des réseaux à l'ouverture de session activée" : "Recréation des réseaux à l'ouverture de session retirée");
            }
            ShowLogon();
        }

        public async Task Refresh()
        {
            if (_reading || _applying)
            {
                return;
            }
            _reading = true;
            try
            {
                var ready = await HyperV.Ready() == HvState.Ready;
                StateCard.Visibility = ready ? Visibility.Collapsed : Visibility.Visible;
                Designer.Visibility = ready ? Visibility.Visible : Visibility.Collapsed;
                if (!ready)
                {
                    Summary?.Invoke("Hyper-V non disponible");
                    return;
                }

                if (!_loaded)
                {
                    ShowLoading();
                }
                var snap = await VmNet.Read();
                // Les dernières lectures Docker et SSH servent tout de suite : le schéma ne les attend pas.
                Merge(snap);
                _snap = snap;
                _loaded = true;
                PruneDraft();
                Rebuild();
            }
            finally
            {
                _reading = false;
            }
            _ = ReadDockerLater();
        }

        private void ShowLoading()
        {
            Hint.Visibility = Visibility.Visible;
            HintTitle.Text = "Lecture du réseau…";
            HintText.Text = "Commutateurs, cartes et adresses des VM.";
        }

        private void Merge(NetSnapshot snap)
        {
            snap.HostDocker = _hostDocker;
            foreach (var pair in _guests)
            {
                snap.Guests[pair.Key] = pair.Value;
            }
            foreach (var pair in _guestNets)
            {
                snap.GuestNets[pair.Key] = pair.Value;
            }
        }

        /// <summary>docker.exe et SSH peuvent prendre plusieurs secondes par machine : lus après l'affichage, ils complètent le schéma à leur arrivée.</summary>
        private async Task ReadDockerLater()
        {
            if (_dockerReading)
            {
                return;
            }
            _dockerReading = true;
            bool read;
            try
            {
                read = await ReadDocker(_snap);
            }
            finally
            {
                _dockerReading = false;
            }
            if (!read || _applying)
            {
                return;
            }
            Merge(_snap);
            Rebuild();
        }

        /// <summary>SSH et docker.exe sont lents : on les relit à leur rythme, entre-temps la dernière lecture reste valable. Vrai si quelque chose a été relu.</summary>
        private async Task<bool> ReadDocker(NetSnapshot snap)
        {
            var read = false;
            var guests = Task.CompletedTask;
            var due = snap.Vms.Where(v => v.Running && snap.Choice(v.Id) != DockerChoice.No && !string.IsNullOrEmpty(VmNet.SshUser(v.Id))
                && (!_guestRead.TryGetValue(v.Id, out var at) || DateTime.UtcNow - at > DockerEvery)).ToList();
            if (due.Count > 0)
            {
                guests = Task.WhenAll(due.Select(v => ReadGuest(snap, v.Id)));
                read = true;
            }
            if (DateTime.UtcNow - _hostRead > DockerEvery)
            {
                _hostRead = DateTime.UtcNow;
                _hostDocker = await DockerProbe.Host();
                read = true;
            }
            await guests;
            return read;
        }

        private async Task ReadGuest(NetSnapshot snap, Guid vm)
        {
            var ip = snap.Nics.Where(n => n.Vm == vm).Select(n => n.Ip).FirstOrDefault(i => i != null);
            _guestRead[vm] = DateTime.UtcNow;
            if (ip == null)
            {
                return;
            }
            _guests[vm] = await DockerProbe.Guest(ip, VmNet.SshUser(vm), VmKeys.Options(vm));
        }

        // Une VM ou une carte disparue pendant l'édition ne doit pas laisser une étape impossible dans le plan.
        private void PruneDraft()
        {
            _draft.AddLinks.RemoveAll(a => _snap.Vms.All(v => v.Id != a.Key));
            _draft.RemoveNics.RemoveWhere(id => _snap.Nics.All(n => n.Id != id));
            _draft.DeleteNets.RemoveWhere(id => _snap.Nets.All(n => n.Id != id));
            foreach (var key in _draft.Containers.Keys.Where(k => _snap.Nics.All(n => n.Id != k)).ToList())
            {
                _draft.Containers.Remove(key);
            }
            foreach (var key in _draft.NicEdits.Keys.Where(k => _snap.Nics.All(n => n.Id != k)).ToList())
            {
                _draft.NicEdits.Remove(key);
            }
            foreach (var key in _draft.GuestIps.Keys.Where(k => _snap.Nics.All(n => n.Id != k)).ToList())
            {
                _draft.GuestIps.Remove(key);
            }
            _draft.RemoveForwards.RemoveWhere(k => _snap.Forwards.All(f => f.Key != k));
            _draft.AddForwards.RemoveAll(f => f.Vm != null && _snap.Vms.All(v => v.Id != f.Vm));
        }

        // ---------- Schéma ----------

        private NetInfo Net(Guid id) => NetPlanner.AllNets(_snap, _draft).FirstOrDefault(n => n.Id == id);
        private VmInfo Vm(Guid id) => _snap.Vms.FirstOrDefault(v => v.Id == id);

        private static Point Place(string key, Point fallback) =>
            VmNet.Store.Layout.TryGetValue(key, out var p) && p?.Length == 2 ? new Point(p[0], p[1]) : fallback;

        private void Rebuild()
        {
            var links = NetPlanner.Links(_snap, _draft);
            var nodes = new List<NetNode>();
            var edges = new List<NetEdge>();

            var i = 0;
            foreach (var vm in _snap.Vms)
            {
                nodes.Add(VmNode(vm, links, new Point(i++ * 228, 0)));
            }

            // Le Default Switch et les autres commutateurs restent discrets tant qu'aucune VM ne s'en sert et qu'il y a mieux à montrer.
            var shown = NetPlanner.AllNets(_snap, _draft).Where(n => n.Managed || _draft.NewNets.Contains(n) || links.Any(l => l.Net == n.Id) || n.Kind == NetKind.External || n.Name == "Default Switch").ToList();
            i = 0;
            var depth = nodes.Count == 0 ? 0 : nodes.Max(n => n.Height) + 90;
            foreach (var net in shown)
            {
                nodes.Add(NetNodeFor(net, new Point(i++ * 240, depth)));
            }

            var host = HostNode(new Point(0, depth + 150));
            nodes.Add(host);

            foreach (var l in links)
            {
                if (nodes.All(n => n.Key != "net:" + l.Net))
                {
                    continue;
                }
                var running = Vm(l.Vm)?.Running == true;
                edges.Add(new NetEdge
                {
                    Key = l.Key,
                    From = "vm:" + l.Vm,
                    To = "net:" + l.Net,
                    Label = l.Nic?.Ip,
                    State = l.Removing ? EdgeState.Removing : l.Adding ? EdgeState.Adding : running ? EdgeState.Live : EdgeState.Idle,
                    Containers = NetPlanner.ContainersOn(l.Nic, _draft)
                });
            }
            foreach (var net in shown.Where(n => n.HostOnIt || n.Kind == NetKind.External))
            {
                var open = net.Subnet is Cidr c ? ForwardsOf(f => c.Contains(Cidr.TryParseIp(f.To, out var ip) ? ip : 0)).Count() : 0;
                var label = net.Kind == NetKind.External ? "réseau local" : net.Subnet?.Gateway;
                edges.Add(new NetEdge { Key = "host:" + net.Id, From = "net:" + net.Id, To = "host", State = EdgeState.Host, Label = open > 0 ? label + " · " + open + (open > 1 ? " ports ouverts" : " port ouvert") : label });
            }

            Canvas.Show(nodes, edges);
            Hint.Visibility = _snap.Vms.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            HintTitle.Text = "Aucune machine virtuelle";
            HintText.Text = "Créez une VM dans l'onglet Machines virtuelles, ou déployez une application : elle apparaîtra ici.";
            if (!_fitted && Canvas.IsLoaded && Canvas.ActualWidth > 0)
            {
                _fitted = true;
                Canvas.Fit();
            }

            ShowDetail();
            ShowFindings();
            UpdateApply();
            Summary?.Invoke(shown.Count + (shown.Count > 1 ? " réseaux, " : " réseau, ") + _snap.Vms.Count + " VM"
                + (_snap.HostDocker.Present ? ", Docker sur l'hôte" : ""));
        }

        private NetNode VmNode(VmInfo vm, List<NetLink> links, Point at)
        {
            var key = "vm:" + vm.Id;
            var ip = links.Where(l => l.Vm == vm.Id && !l.Removing).Select(l => l.Nic?.Ip).FirstOrDefault(x => x != null);
            var n = new NetNode
            {
                Key = key,
                Shape = NodeShape.Vm,
                Title = vm.Name,
                Line = vm.StateText + " · " + vm.Cores + " vCPU",
                Line2 = ip,
                Glyph = "",
                Up = vm.Running,
                At = Place(key, at)
            };
            if (_snap.HasDocker(vm.Id))
            {
                var d = _snap.Guest(vm.Id);
                n.HasDocker = true;
                n.DockerLine = d?.Present == true ? d.Summary : "Docker déclaré, non lu";
                if (d?.Read == true)
                {
                    n.Boxes = d.Boxes.Take(MaxBoxesShown).Select(b => b.Name).ToList();
                    if (d.Boxes.Count > MaxBoxesShown)
                    {
                        n.Boxes[MaxBoxesShown - 1] = "+ " + (d.Boxes.Count - MaxBoxesShown + 1) + " autres";
                    }
                }
            }
            return n;
        }

        private NetNode NetNodeFor(NetInfo net, Point at)
        {
            var key = "net:" + net.Id;
            return new NetNode
            {
                Key = key,
                Shape = NodeShape.Net,
                Title = net.Name,
                Line = net.Subnet?.ToString() ?? net.KindText,
                Glyph = net.Kind == NetKind.Nat ? "" : net.Kind == NetKind.Private ? "" : net.Kind == NetKind.External ? "" : "",
                Up = true,
                Pending = _draft.NewNets.Contains(net),
                Deleting = _draft.DeleteNets.Contains(net.Id),
                At = Place(key, at)
            };
        }

        private NetNode HostNode(Point at)
        {
            var d = _snap.HostDocker;
            var n = new NetNode { Key = "host", Shape = NodeShape.Host, Title = "Hôte Windows", Line = Environment.MachineName, Glyph = "", Up = true, At = Place("host", at) };
            if (d.Present)
            {
                n.HasDocker = true;
                n.DockerLine = d.Summary;
                n.Boxes = d.Boxes.Take(MaxBoxesShown).Select(b => b.Name).ToList();
                if (d.Boxes.Count > MaxBoxesShown)
                {
                    n.Boxes[MaxBoxesShown - 1] = "+ " + (d.Boxes.Count - MaxBoxesShown + 1) + " autres";
                }
            }
            return n;
        }

        private void Changed() => Rebuild();

        private void OnNodeMoved(string key, Point at)
        {
            VmNet.Store.Layout[key] = new[] { at.X, at.Y };
            VmNet.Save();
            Rebuild();
        }

        // ---------- Gestes ----------

        private NetInfo NewNet(NetKind kind, string name)
        {
            var net = new NetInfo { Id = Guid.NewGuid(), Name = name, Kind = kind, Subnet = NetPlanner.FreeSubnet(_snap, _draft), Dhcp = kind == NetKind.Nat };
            _draft.NewNets.Add(net);
            return net;
        }

        private string FreeName(string stem)
        {
            var used = NetPlanner.AllNets(_snap, _draft).Select(n => n.Name).ToList();
            if (!used.Contains(stem))
            {
                return stem;
            }
            for (var i = 2; ; i++)
            {
                if (!used.Contains(stem + " " + i))
                {
                    return stem + " " + i;
                }
            }
        }

        private async void OnAdd(NetKind kind, string stem)
        {
            var name = await Dlg.Prompt("Nouveau réseau", "Nom du réseau", FreeName(stem));
            if (name == null)
            {
                return;
            }
            name = name.Trim();
            var error = CheckName(name);
            if (error != null)
            {
                Toast.Show(error, ToastKind.Error);
                return;
            }
            var net = NewNet(kind, name);
            Changed();
            Canvas.Select("net:" + net.Id);
        }

        private string CheckName(string name)
        {
            if (!HyperV.IsValidLabel(name) || name.EndsWith(".", StringComparison.Ordinal) || name.EndsWith(" ", StringComparison.Ordinal))
            {
                return "Nom refusé : lettres, chiffres, espace, point, tiret et souligné uniquement.";
            }
            return NetPlanner.AllNets(_snap, _draft).Any(n => string.Equals(n.Name, name, StringComparison.OrdinalIgnoreCase)) ? "Ce nom est déjà pris." : null;
        }

        private void OnAddNat(object s, RoutedEventArgs e) => OnAdd(NetKind.Nat, "Réseau NAT");
        private void OnAddPrivate(object s, RoutedEventArgs e) => OnAdd(NetKind.Private, "Réseau isolé");

        private void OnLinkAll(object s, RoutedEventArgs e)
        {
            if (_snap.Vms.Count < 2)
            {
                Toast.Show("Il faut au moins deux VM.", ToastKind.Warn);
                return;
            }
            var net = NewNet(NetKind.Nat, FreeName("Réseau des VM"));
            foreach (var vm in _snap.Vms)
            {
                Link(vm.Id, net.Id);
            }
            Changed();
            Canvas.Select("net:" + net.Id);
        }

        private void Link(Guid vm, Guid net)
        {
            var links = NetPlanner.Links(_snap, _draft).Where(l => l.Vm == vm && l.Net == net).ToList();
            var removed = links.FirstOrDefault(l => l.Removing && l.Nic != null && _draft.RemoveNics.Contains(l.Nic.Id));
            if (removed != null)
            {
                _draft.RemoveNics.Remove(removed.Nic.Id);
            }
            else if (links.Count == 0)
            {
                _draft.AddLinks.Add(new KeyValuePair<Guid, Guid>(vm, net));
            }
        }

        private void OnLinkDrawn(NetNode a, NetNode b)
        {
            if (a.Shape == NodeShape.Host || b.Shape == NodeShape.Host)
            {
                var other = a.Shape == NodeShape.Host ? b : a;
                if (other.Shape != NodeShape.Net || !(Net(IdOf(other.Key)) is NetInfo n))
                {
                    return;
                }
                if (n.Kind == NetKind.Nat && !_draft.NewNets.Contains(n))
                {
                    Canvas.Select(other.Key);
                    Toast.Show("Choisissez une VM et ses ports dans le panneau de droite pour l'ouvrir au réseau local.", ToastKind.Info);
                }
                else
                {
                    Toast.Show(n.Kind == NetKind.External ? "Ce pont est déjà sur le réseau local." : "Seul un réseau NAT appliqué s'ouvre au réseau local, port par port.", ToastKind.Info);
                }
                return;
            }
            if (a.Shape == NodeShape.Net && b.Shape == NodeShape.Net)
            {
                Toast.Show("Deux réseaux ne se relient pas directement : une VM routeur peut le faire.", ToastKind.Warn);
                return;
            }

            if (a.Shape == NodeShape.Vm && b.Shape == NodeShape.Vm)
            {
                JoinVms(IdOf(a.Key), IdOf(b.Key));
                return;
            }
            var vm = a.Shape == NodeShape.Vm ? a : b;
            var net = vm == a ? b : a;
            Link(IdOf(vm.Key), IdOf(net.Key));
            Changed();
        }

        private static Guid IdOf(string key) => Guid.Parse(key.Substring(key.IndexOf(':') + 1));

        /// <summary>Relier deux VM, c'est les poser sur un même réseau : celui de l'une si elle en a un à elle, sinon un nouveau.</summary>
        private void JoinVms(Guid a, Guid b)
        {
            var links = NetPlanner.Links(_snap, _draft).Where(l => !l.Removing).ToList();
            var ofA = links.Where(l => l.Vm == a).Select(l => l.Net).ToList();
            var ofB = links.Where(l => l.Vm == b).Select(l => l.Net).ToList();
            if (ofA.Intersect(ofB).Any())
            {
                Toast.Show("Ces VM partagent déjà un réseau.", ToastKind.Info);
                return;
            }

            bool Own(Guid id) => Net(id) is NetInfo n && (n.Managed || _draft.NewNets.Contains(n));
            var shared = ofA.Where(Own).Select(x => (Guid?)x).FirstOrDefault();
            if (shared != null)
            {
                Link(b, shared.Value);
            }
            else if ((shared = ofB.Where(Own).Select(x => (Guid?)x).FirstOrDefault()) != null)
            {
                Link(a, shared.Value);
            }
            else
            {
                var net = NewNet(NetKind.Nat, FreeName("Réseau des VM"));
                Link(a, net.Id);
                Link(b, net.Id);
            }
            Changed();
        }

        private void DeleteSelected()
        {
            var key = Canvas.Selected;
            if (key == null)
            {
                return;
            }

            if (key.StartsWith("net:", StringComparison.Ordinal))
            {
                var id = IdOf(key);
                var net = Net(id);
                if (_draft.NewNets.Contains(net))
                {
                    _draft.NewNets.Remove(net);
                    _draft.AddLinks.RemoveAll(a => a.Value == id);
                }
                else if (net?.Managed == true)
                {
                    _draft.DeleteNets.Add(id);
                }
                else
                {
                    Toast.Show("Ce réseau n'a pas été créé par Vigie : il reste en place.", ToastKind.Warn);
                    return;
                }
            }
            else if (key.StartsWith("add:", StringComparison.Ordinal))
            {
                var parts = key.Substring(4).Split('|');
                _draft.AddLinks.RemoveAll(a => a.Key == Guid.Parse(parts[0]) && a.Value == Guid.Parse(parts[1]));
            }
            else if (key.StartsWith("nic:", StringComparison.Ordinal))
            {
                var id = key.Substring(4);
                if (!_draft.RemoveNics.Add(id))
                {
                    _draft.RemoveNics.Remove(id);
                }
            }
            else
            {
                return;
            }

            Canvas.Select(null);
            Changed();
        }

        private void OnUndo(object s, RoutedEventArgs e)
        {
            _draft = new NetDraft();
            Canvas.Select(null);
            Changed();
        }

        private void OnFit(object s, RoutedEventArgs e) => Canvas.Fit();
        private void OnRefresh(object s, RoutedEventArgs e)
        {
            _hostRead = default;
            _guestRead.Clear();
            _ = Refresh();
        }

        // ---------- Application ----------

        private void UpdateApply()
        {
            var steps = NetPlanner.Build(_snap, _draft);
            var blocked = steps.Any(x => x.Blocked != null) || NetPlanner.Analyze(_snap, _draft).Any(f => f.Level == FindingLevel.Block);
            UndoBtn.IsEnabled = !_draft.Empty && !_applying;
            ApplyBtn.IsEnabled = steps.Count > 0 && !blocked && !_applying;
            ApplyBtn.Content = steps.Count == 0 ? "Appliquer" : "Appliquer (" + steps.Count + ")";
        }

        private static string Describe(List<NetStep> steps)
        {
            var b = new StringBuilder();
            foreach (var x in steps)
            {
                b.AppendLine((x.Kind == StepKind.Manual ? "À faire dans la VM : " : x.Kind == StepKind.Elevated ? "• [UAC] " : "• ") + x.Title);
                if (x.Kind == StepKind.Hcn)
                {
                    b.AppendLine("    Réseau ICS de Windows, plage " + x.Subnet);
                }
                else if (x.Kind == StepKind.Guest)
                {
                    b.AppendLine("    Par SSH, détaché, retour automatique à l'ancienne configuration sans confirmation sous " + GuestNet.GuardSeconds / 60 + " min");
                }
                else if (x.Kind == StepKind.Elevated)
                {
                    b.AppendLine("    " + x.Script.TrimEnd().Replace("\n", "\n    "));
                }
                else if (x.Script != null)
                {
                    b.AppendLine("    " + x.Script);
                }
            }
            return b.ToString();
        }

        private async void OnApply(object s, RoutedEventArgs e)
        {
            var steps = NetPlanner.Build(_snap, _draft);
            if (steps.Count == 0)
            {
                return;
            }
            if (!Settings.Writable && _draft.NewNets.Any(n => n.Kind == NetKind.Nat))
            {
                Toast.Show("Mode Fantôme : Vigie ne pourra pas recréer ce réseau après un redémarrage de Windows.", ToastKind.Warn);
            }
            var uac = steps.Any(x => x.Kind == StepKind.Elevated) ? " Les étapes [UAC] passent par une demande d'élévation, regroupée quand elles se suivent." : "";
            if (!await Dlg.Confirm("Appliquer le schéma", "Vigie va exécuter ces opérations, dans cet ordre. Une VM changée de réseau perd ses connexions en cours." + uac + "\n\n" + Describe(steps), "Appliquer", Risk.Caution))
            {
                return;
            }

            _applying = true;
            UpdateApply();
            var manual = steps.Where(x => x.Kind == StepKind.Manual).Select(x => x.Script).ToList();
            bool ok;
            try
            {
                ok = await VmNet.Apply(_snap, _draft, steps, title => Summary?.Invoke("En cours : " + title));
            }
            catch (ArgumentException ex)
            {
                Toast.Show(ex.Message, ToastKind.Error);
                ok = false;
            }
            _applying = false;

            // Un échec laisse des étapes faites : le schéma relu dit lesquelles, et le brouillon restant ne serait plus exact.
            _draft = new NetDraft();
            _guestRead.Clear();
            _guestNetRead.Clear();
            _guestNets.Clear();
            await Refresh();
            if (!ok)
            {
                return;
            }
            if (manual.Count > 0)
            {
                Copy(string.Join(Environment.NewLine, manual));
                Toast.Show("Schéma appliqué. Commandes à lancer dans la VM copiées.", ToastKind.Warn);
            }
            else
            {
                Toast.Show("Schéma appliqué.", ToastKind.Success);
            }
        }

        private static void Copy(string text)
        {
            try
            {
                Clipboard.SetText(text);
            }
            catch (COMException)
            {
                Toast.Show("Presse-papiers occupé : réessayez.", ToastKind.Warn);
            }
        }

        // ---------- Détail ----------

        private const double LabelWidth = 108;

        private static object Res(string key) => Application.Current.FindResource(key);

        /// <summary>En-tête du nœud sélectionné : pastille d'icône, nom en grand, nature et état éventuel.</summary>
        private static UIElement Head(string text, string glyph = "E946", string kind = null, string badge = null, string badgeTone = null)
        {
            var g = new Grid { Margin = new Thickness(0, 0, 0, 6) };
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            g.ColumnDefinitions.Add(new ColumnDefinition());

            var tile = new Border
            {
                Width = 44,
                Height = 44,
                CornerRadius = new CornerRadius(10),
                Background = (Brush)Res("B.AccentSoft"),
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(0, 2, 12, 0),
                Child = new TextBlock { Text = ((char)Convert.ToInt32(glyph, 16)).ToString(), Style = (Style)Res("T.Icon"), FontSize = 20, Foreground = (Brush)Res("B.Accent"), HorizontalAlignment = HorizontalAlignment.Center }
            };
            g.Children.Add(tile);

            var words = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            words.Children.Add(new TextBlock
            {
                Text = text,
                Style = (Style)Res("T.H2"),
                FontSize = 21,
                TextWrapping = TextWrapping.Wrap,
                ToolTip = text
            });
            var line = new WrapPanel { Margin = new Thickness(0, 3, 0, 0) };
            if (kind != null)
            {
                line.Children.Add(new TextBlock { Text = kind, Style = (Style)Res("T.Sub"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) });
            }
            if (badge != null)
            {
                var tone = badgeTone ?? "Dim";
                line.Children.Add(new Border
                {
                    Background = (Brush)Res(tone == "Dim" ? "B.PanelHi" : "B." + tone + "Soft"),
                    CornerRadius = new CornerRadius(9),
                    Padding = new Thickness(8, 1, 8, 2),
                    VerticalAlignment = VerticalAlignment.Center,
                    Child = new TextBlock { Text = badge, Style = (Style)Res("T.Label"), Foreground = (Brush)Res("B." + tone) }
                });
            }
            if (line.Children.Count > 0)
            {
                words.Children.Add(line);
            }
            Grid.SetColumn(words, 1);
            g.Children.Add(words);
            return g;
        }

        /// <summary>Titre de rubrique : filet de séparation puis libellé en capitales.</summary>
        private static UIElement Section(string text)
        {
            var p = new StackPanel { Margin = new Thickness(0, 16, 0, 2) };
            p.Children.Add(new Border { Height = 1, Background = (Brush)Res("B.Stroke"), Margin = new Thickness(0, 0, 0, 10) });
            p.Children.Add(new TextBlock { Text = text.ToUpperInvariant(), Style = (Style)Res("T.Label"), Foreground = (Brush)Res("B.Accent"), TextWrapping = TextWrapping.Wrap });
            return p;
        }

        private static TextBlock Note(string text, string style = "T.Sub", double top = 4) => new TextBlock
        {
            Text = text,
            Style = (Style)Res(style),
            TextWrapping = TextWrapping.Wrap,
            LineHeight = style == "T.Sub" ? 18 : double.NaN,
            Margin = new Thickness(0, top, 0, 0)
        };

        private static UIElement Row(string label, string value)
        {
            var g = new Grid();
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(LabelWidth) });
            g.ColumnDefinitions.Add(new ColumnDefinition());
            g.Children.Add(new TextBlock { Text = label, Style = (Style)Res("T.Sub"), FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 1, 8, 0) });
            var v = new TextBlock { Text = value, Style = (Style)Res("T.Body"), FontSize = 13.5, TextWrapping = TextWrapping.Wrap };
            Grid.SetColumn(v, 1);
            g.Children.Add(v);
            return new Border { BorderBrush = (Brush)Res("B.Stroke"), BorderThickness = new Thickness(0, 0, 0, 1), Padding = new Thickness(0, 7, 0, 7), Child = g };
        }

        private static Button Knob(string text, RoutedEventHandler click, string style = "Btn")
        {
            var b = new Button { Content = text, Style = (Style)Application.Current.FindResource(style), Margin = new Thickness(0, 8, 0, 0) };
            b.Click += click;
            return b;
        }

        private void ShowDetail()
        {
            // Une saisie en cours ne doit pas disparaître à la relecture périodique.
            if (Detail.IsKeyboardFocusWithin)
            {
                return;
            }
            Detail.Children.Clear();
            var key = Canvas.Selected;
            if (key == "host")
            {
                ShowHost();
            }
            else if (key != null && key.StartsWith("vm:", StringComparison.Ordinal) && Vm(IdOf(key)) is VmInfo vm)
            {
                ShowVm(vm);
            }
            else if (key != null && key.StartsWith("net:", StringComparison.Ordinal) && Net(IdOf(key)) is NetInfo net)
            {
                ShowNet(net);
            }
            else if (key != null && NetPlanner.Links(_snap, _draft).FirstOrDefault(l => l.Key == key) is NetLink link)
            {
                ShowLink(link);
            }
            else
            {
                Detail.Children.Add(Head("Réseau des VM", "E968", "Aucun élément sélectionné"));
                Detail.Children.Add(Note("Sélectionnez une VM, un réseau ou un lien pour le régler. Les pointillés montrent ce qui reste à appliquer."));
            }
        }

        private void ShowVm(VmInfo vm)
        {
            Detail.Children.Add(Head(vm.Name, "E7F4", "Machine virtuelle", vm.StateText, vm.Running ? "Good" : null));
            foreach (var nic in _snap.Nics.Where(n => n.Vm == vm.Id))
            {
                Detail.Children.Add(Row(nic.Name, (Net(nic.Switch ?? Guid.Empty)?.Name ?? "Débranchée") + (nic.Ip != null ? " · " + nic.Ip : "")
                    + (nic.Vlan > 0 ? " · VLAN " + nic.Vlan : "") + (nic.MaxMbps > 0 ? " · " + nic.MaxMbps + " Mbit/s max" : "")));
            }
            AddCards(vm);
            AddForwards(f => f.Vm == vm.Id, _snap.Nics.Where(n => n.Vm == vm.Id && Net(n.Switch ?? Guid.Empty)?.Kind == NetKind.Nat).ToList());

            Detail.Children.Add(Section("Docker"));
            var pick = new ComboBox { Margin = new Thickness(0, 4, 0, 0) };
            pick.Items.Add("Détection automatique");
            pick.Items.Add("Présent dans cette VM");
            pick.Items.Add("Absent de cette VM");
            pick.SelectedIndex = (int)_snap.Choice(vm.Id);
            pick.SelectionChanged += (s, e) =>
            {
                VmNet.VmEntry(vm.Id).Docker = ((DockerChoice)pick.SelectedIndex).ToString();
                VmNet.Save();
                _snap.Choices[vm.Id] = (DockerChoice)pick.SelectedIndex;
                Rebuild();
            };
            Detail.Children.Add(pick);

            var guest = _snap.Guest(vm.Id);
            if (guest != null)
            {
                Detail.Children.Add(Note(guest.Summary));
                foreach (var b in guest.Boxes.Take(8))
                {
                    Detail.Children.Add(Row(b.Name, b.Image));
                }
                foreach (var n in guest.Nets.Where(n => n.Subnets.Count > 0))
                {
                    Detail.Children.Add(Row(n.Name, n.Driver + " · " + string.Join(", ", n.Subnets)));
                }
            }

            Detail.Children.Add(Section("Compte SSH de la VM"));
            var user = new TextBox { Text = VmNet.SshUser(vm.Id) ?? "", Margin = new Thickness(0, 4, 0, 0), ToolTip = "Connexion par clé uniquement : Vigie ne demande ni ne stocke aucun mot de passe." };
            Detail.Children.Add(user);
            Detail.Children.Add(Knob("Lire Docker dans la VM", async (s, e) =>
            {
                var name = user.Text.Trim();
                if (!DockerProbe.IsValidUser(name))
                {
                    Toast.Show("Compte refusé : lettres, chiffres, point, tiret et souligné.", ToastKind.Error);
                    return;
                }
                VmNet.VmEntry(vm.Id).SshUser = name;
                VmNet.Save();
                ((Button)s).IsEnabled = false;
                if (_snap.Nics.All(n => n.Vm != vm.Id || n.Ip == null))
                {
                    Toast.Show("Aucune adresse connue pour cette VM.", ToastKind.Warn);
                }
                await ReadGuest(_snap, vm.Id);
                foreach (var pair in _guests)
                {
                    _snap.Guests[pair.Key] = pair.Value;
                }
                Keyboard.ClearFocus();
                Rebuild();
            }));
        }

        private void ShowNet(NetInfo net)
        {
            var fresh = _draft.NewNets.Contains(net);
            Detail.Children.Add(Head(net.Name, "E968", net.KindText, fresh ? "À créer" : _draft.DeleteNets.Contains(net.Id) ? "Suppression prévue" : null, fresh ? "Accent" : "Bad"));
            Detail.Children.Add(Row("Adresses", net.Dhcp ? "Automatiques (DHCP de Windows)" : net.Kind == NetKind.External ? "Celles du réseau physique" : "À saisir dans les VM"));

            if (fresh && net.Kind == NetKind.External)
            {
                AddBridgeChoice(net);
            }
            else if (fresh)
            {
                Detail.Children.Add(Section("Plage"));
                var box = new TextBox { Text = net.Subnet?.ToString(), Margin = new Thickness(0, 4, 0, 0) };
                box.LostKeyboardFocus += (s, e) =>
                {
                    if (Cidr.TryParse(box.Text, out var c) && c.Bits >= 16 && c.Bits <= 29 && c.IsPrivateRange)
                    {
                        net.Subnet = c;
                    }
                    else
                    {
                        Toast.Show("Plage refusée : adresses privées, de /16 à /29.", ToastKind.Error);
                    }
                    Rebuild();
                };
                Detail.Children.Add(box);
            }
            else if (net.Subnet != null)
            {
                Detail.Children.Add(Row("Plage", net.Subnet.ToString()));
            }

            var members = NetPlanner.Links(_snap, _draft).Where(l => l.Net == net.Id).ToList();
            if (members.Count > 0)
            {
                Detail.Children.Add(Section("Machines"));
                foreach (var l in members)
                {
                    Detail.Children.Add(Row(Vm(l.Vm)?.Name, l.Removing ? "Retrait prévu" : l.Adding ? "À brancher" : l.Nic?.Ip ?? "Pas d'adresse vue"));
                }
            }

            if (net.Kind == NetKind.Nat && !fresh && net.Subnet is Cidr range)
            {
                AddForwards(f => Cidr.TryParseIp(f.To, out var ip) && range.Contains(ip), members.Where(l => l.Nic != null && !l.Removing).Select(l => l.Nic).ToList());
            }

            if (net.Kind == NetKind.Private && members.Count > 0)
            {
                Detail.Children.Add(Knob("Copier la fiche d'adresses", (s, e) =>
                {
                    Copy(NetPlanner.AddressSheet(_snap, _draft, net));
                    Toast.Show("Fiche copiée.", ToastKind.Success);
                }));
            }
            if (fresh || net.Managed)
            {
                Detail.Children.Add(Knob(_draft.DeleteNets.Contains(net.Id) ? "Conserver ce réseau" : "Supprimer ce réseau", (s, e) =>
                {
                    if (!_draft.DeleteNets.Remove(net.Id))
                    {
                        DeleteSelected();
                        return;
                    }
                    Changed();
                }, "Btn.Danger"));
            }
        }

        private void ShowLink(NetLink link)
        {
            var vm = Vm(link.Vm);
            var net = Net(link.Net);
            Detail.Children.Add(Head(vm?.Name + " ↔ " + net?.Name, "E71B", "Lien réseau", link.Removing ? "Retrait prévu" : link.Adding ? "À brancher" : null, link.Removing ? "Bad" : "Accent"));
            if (link.Nic != null)
            {
                Detail.Children.Add(Row("Carte", link.Nic.Name));
                Detail.Children.Add(Row("MAC", link.Nic.Mac));
                Detail.Children.Add(Row("Adresse", link.Nic.Ip ?? "Pas encore vue"));
            }
            else
            {
                Detail.Children.Add(Note("Ce lien sera créé à l'application."));
            }

            if (link.Nic != null && !link.Removing)
            {
                AddNicSettings(link);
                if (net != null && net.Kind != NetKind.External || link.Nic.Ip != null)
                {
                    AddGuestIp(link);
                }
            }
            if (_snap.HasDocker(link.Vm))
            {
                AddContainerChoice(link);
            }

            Detail.Children.Add(Knob(link.Removing ? "Conserver ce lien" : "Retirer ce lien", (s, e) => DeleteSelected(), "Btn.Danger"));
        }

        private void AddContainerChoice(NetLink link)
        {
            Detail.Children.Add(Section("Conteneurs de cette VM"));
            if (link.Nic == null || link.Removing)
            {
                Detail.Children.Add(Note("Par défaut, ils sont joignables par les ports publiés de la VM. Une adresse propre pour chaque conteneur se règle une fois le lien appliqué."));
                return;
            }
            var box = new CheckBox
            {
                Content = "Une adresse par conteneur (macvlan)",
                IsChecked = NetPlanner.ContainersOn(link.Nic, _draft),
                Margin = new Thickness(0, 4, 0, 0)
            };
            box.Click += (s, e) =>
            {
                if (box.IsChecked == link.Nic.Spoofing)
                {
                    _draft.Containers.Remove(link.Nic.Id);
                }
                else
                {
                    _draft.Containers[link.Nic.Id] = box.IsChecked == true;
                }
                Changed();
            };
            Detail.Children.Add(box);
            Detail.Children.Add(Note("Hyper-V bloque par défaut les adresses MAC des conteneurs : Vigie autorise l'usurpation MAC sur cette seule carte. La VM ne joint pas ses propres conteneurs macvlan, limite de Linux, et peut rester injoignable juste après, jusqu'à sa prochaine émission réseau."));
        }

        private void ShowHost()
        {
            var d = _snap.HostDocker;
            Detail.Children.Add(Head("Hôte Windows", "E977", "Cet ordinateur"));
            Detail.Children.Add(Row("Docker", d.Summary));
            foreach (var a in _snap.Adapters)
            {
                Detail.Children.Add(Row(a.Bridged ? "Pont" : "Carte", a.Text));
            }
            AddForwards(f => true, _snap.Nics.Where(n => Net(n.Switch ?? Guid.Empty)?.Kind == NetKind.Nat).ToList());
            if (!d.Read)
            {
                return;
            }

            var gateways = _snap.Nets.Where(n => n.HostOnIt && n.Subnet != null).Select(n => n.Subnet.Value.Gateway).ToList();
            var open = d.Boxes.SelectMany(b => DockerProbe.OpenPorts(b).Select(p => new { b.Name, Port = p })).ToList();
            if (open.Count > 0 && gateways.Count > 0)
            {
                Detail.Children.Add(Section("Conteneurs joignables depuis les VM"));
                foreach (var o in open)
                {
                    Detail.Children.Add(Row(o.Name, gateways[0] + ":" + o.Port));
                }
                Detail.Children.Add(Note("Adresse de l'hôte vue depuis le réseau, le pare-feu de Windows peut filtrer. Les ports liés à 127.0.0.1 restent invisibles des VM."));
            }
            var ranges = d.Nets.Where(n => n.Subnets.Count > 0).ToList();
            if (ranges.Count > 0)
            {
                Detail.Children.Add(Section("Réseaux Docker, écartés des plages proposées"));
                foreach (var n in ranges)
                {
                    Detail.Children.Add(Row(n.Name, string.Join(", ", n.Subnets)));
                }
            }
        }

        // ---------- Analyse ----------

        private void ShowFindings()
        {
            Findings.Children.Clear();
            var list = NetPlanner.Analyze(_snap, _draft).OrderByDescending(f => f.Level).ToList();
            foreach (var step in NetPlanner.Build(_snap, _draft).Where(x => x.Blocked != null))
            {
                list.Insert(0, new Finding { Level = FindingLevel.Block, Title = step.Title, Text = step.Blocked });
            }
            foreach (var step in NetPlanner.Build(_snap, _draft).Where(x => x.Kind == StepKind.Manual))
            {
                list.Add(new Finding { Level = FindingLevel.Info, Title = step.Title, Text = "SSH indisponible : commande à lancer dans la VM, copiée après application.\n" + step.Script });
            }

            if (list.Count == 0)
            {
                Findings.Children.Add(Note("Rien à signaler."));
                return;
            }
            foreach (var f in list)
            {
                Findings.Children.Add(Card(f));
            }
        }

        private UIElement Card(Finding f)
        {
            var soft = f.Level == FindingLevel.Block ? "B.BadSoft" : f.Level == FindingLevel.Warn ? "B.WarnSoft" : "B.PanelHi";
            var body = new StackPanel();
            body.Children.Add(new TextBlock { Text = f.Title, Style = (Style)Application.Current.FindResource("T.Body"), FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap });
            body.Children.Add(Note(f.Text, "T.Label", 2));
            var card = new Border { Background = (Brush)Application.Current.FindResource(soft), CornerRadius = new CornerRadius(8), Padding = new Thickness(10, 7, 10, 8), Margin = new Thickness(0, 0, 0, 6), Child = body };
            if (f.Subject != null)
            {
                card.Cursor = Cursors.Hand;
                card.MouseLeftButtonUp += (s, e) => Canvas.Select(f.Subject);
            }
            return card;
        }
    }
}

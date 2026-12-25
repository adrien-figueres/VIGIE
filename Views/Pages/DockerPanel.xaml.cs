using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Vigie.Core;
using Vigie.Core.Virt;
using Vigie.Visual;
using static Vigie.Views.Pages.PanelKit;

namespace Vigie.Views.Pages
{
    /// <summary>
    /// Carte des conteneurs de plusieurs machines à la fois : l'hôte, les distributions WSL en marche et les VM joignables par SSH.
    /// Lecture seule à intervalles, gestes à la demande sur un conteneur ou un projet Compose.
    /// </summary>
    public partial class DockerPanel : UserControl
    {
        private readonly DispatcherTimer _poll = new DispatcherTimer { Interval = TimeSpan.FromSeconds(20) };
        private readonly HashSet<string> _hidden = new HashSet<string>();
        private List<EngineRef> _machines = new List<EngineRef>();
        private Dictionary<string, DEngine> _engines = new Dictionary<string, DEngine>();
        private NetSnapshot _net;
        private bool _reading, _fitted;
        private string _logsFor, _logs;

        public event Action<string> Summary;

        /// <summary>Machines disponibles, pour que les projets et les applications proposent les mêmes cibles.</summary>
        public IReadOnlyList<EngineRef> Machines => _machines;

        public DockerPanel()
        {
            InitializeComponent();
            _poll.Tick += (s, e) => _ = Refresh(false);
            Map.SelectionChanged += key => ShowDetail();
            ShowDetail();
        }

        public void Resume()
        {
            _poll.Start();
            _ = Refresh(true);
#if DEBUG
            if (!_auto && Environment.GetCommandLineArgs().Contains("--wizard=docker"))
            {
                _auto = true;
                _ = AutoWizard();
            }
#endif
        }

#if DEBUG
        private bool _auto;

        /// <summary>Banc d'essai : « --wizard=docker » attend la lecture des moteurs, ouvre l'assistant et le parcourt.</summary>
        private async Task AutoWizard()
        {
            ShotMode.Holds++;
            try
            {
                for (var i = 0; i < 60 && (_reading || _engines.Count == 0); i++)
                {
                    await Task.Delay(500);
                }
                OpenNetWizard(null);
                if (Content is StepWizard w)
                {
                    await w.Autopilot("docker");
                }
            }
            finally
            {
                ShotMode.Holds--;
            }
        }
#endif

        public void Suspend() => _poll.Stop();

        private void OnRefresh(object s, RoutedEventArgs e) => _ = Refresh(true);
        private void OnFit(object s, RoutedEventArgs e) => Map.Fit();
        private void OnNewNet(object s, RoutedEventArgs e) => OpenNetWizard(null);

        /// <summary>Assistant de création d'un réseau, à la place de la carte, sur les moteurs déjà lus. La lecture de fond s'arrête le temps de l'assistant.</summary>
        public void OpenNetWizard(string engineKey)
        {
            var engines = _machines.Where(m => _engines.ContainsKey(m.Key)).Select(m => _engines[m.Key]).ToList();
            if (!engines.Any(e => e.Read && e.SameAs == null))
            {
                Toast.Show("Aucun moteur Docker lu : démarrez Docker, puis actualisez la carte.", ToastKind.Warn);
                return;
            }
            var w = new DockerNetWizard(engines, engineKey, _net);
            var main = Content;
            _poll.Stop();
            w.View.Closed += () =>
            {
                Content = main;
                _poll.Start();
                _ = Refresh(false);
            };
            Content = w.View;
        }

        /// <summary>Machines candidates. Une distribution WSL arrêtée n'est pas démarrée pour être lue : elle n'apparaît qu'en marche.</summary>
        public static async Task<(List<EngineRef> Machines, NetSnapshot Net)> Discover()
        {
            var list = new List<EngineRef> { new EngineRef { Kind = EngineKind.Host, Name = "Hôte Windows" } };
            if (Wsl.Available)
            {
                foreach (var d in (await Wsl.List()).Where(d => d.Running && !d.Managed && d.Version == 2))
                {
                    list.Add(new EngineRef { Kind = EngineKind.Wsl, Name = d.Name });
                }
            }

            NetSnapshot net = null;
            if (await HyperV.Ready() == HvState.Ready)
            {
                net = await VmNet.Read();
                foreach (var vm in net.Vms.Where(v => v.Running && net.Choice(v.Id) != DockerChoice.No))
                {
                    var ip = net.Nics.Where(n => n.Vm == vm.Id).Select(n => n.Ip).FirstOrDefault(x => x != null);
                    var user = VmNet.SshUser(vm.Id);
                    if (ip != null && DockerProbe.IsValidUser(user))
                    {
                        list.Add(new EngineRef { Kind = EngineKind.Vm, Name = vm.Name, Vm = vm.Id, Ip = ip, User = user });
                    }
                }
            }
            return (list, net);
        }

        public async Task Refresh(bool discover)
        {
            if (_reading)
            {
                return;
            }
            _reading = true;
            try
            {
                if (discover || _machines.Count == 0)
                {
                    var found = await Discover();
                    _machines = found.Machines;
                    _net = found.Net;
                    ShowMachines();
                }
                var shown = _machines.Where(m => !_hidden.Contains(m.Key)).ToList();
                var read = await Task.WhenAll(shown.Select(m => DockerMap.Read(m)));
                var list = read.ToList();
                DockerMap.MarkShared(list);
                _engines = list.ToDictionary(e => e.Ref.Key);
                Rebuild();
            }
            finally
            {
                _reading = false;
            }
        }

        private void ShowMachines()
        {
            MachineList.Children.Clear();
            foreach (var m in _machines)
            {
                var box = new CheckBox { Content = m.Name + (m.Kind == EngineKind.Host ? "" : " · " + m.KindText), IsChecked = !_hidden.Contains(m.Key), Margin = new Thickness(0, 2, 14, 2) };
                var key = m.Key;
                box.Click += (s, e) =>
                {
                    if (box.IsChecked == true)
                    {
                        _hidden.Remove(key);
                    }
                    else
                    {
                        _hidden.Add(key);
                    }
                    _fitted = false;
                    _ = Refresh(false);
                };
                MachineList.Children.Add(box);
            }
        }

        private void Rebuild()
        {
            var engines = _machines.Where(m => _engines.ContainsKey(m.Key)).Select(m => _engines[m.Key]).ToList();
            var live = engines.Where(e => e.Read && e.SameAs == null).ToList();
            // Sans aucun moteur lu, les colonnes ne diraient que leur panne, au milieu du message qui l'explique : seul le message reste.
            var waiting = engines.Any(e => !e.Read && e.Problem == null);
            if (live.Count == 0 && !waiting)
            {
                Map.Show(new List<DEngine>(), new List<SharedLink>());
            }
            else
            {
                Map.Show(engines, SharedLinks(engines));
            }
            Empty.Visibility = live.Any(e => e.Boxes.Count > 0) || (live.Count == 0 && waiting) ? Visibility.Collapsed : Visibility.Visible;
            EmptyTitle.Text = live.Count == 0 ? "Aucun moteur Docker lu" : "Aucun conteneur";
            var down = engines.Where(e => !e.Read && e.Problem != null).ToList();
            var why = string.Join("\n", down.Select(e => e.Ref.Name + " : " + e.Problem));
            // Docker présent mais arrêté partout : le conseil d'installation serait à côté de la plaque.
            var stopped = down.Count > 0 && down.All(e => e.Present);
            EmptyText.Text = live.Count == 0 && stopped
                ? why + "\n\nDémarrez Docker Desktop ou le service Docker, puis actualisez."
                : live.Count == 0
                ? (why.Length > 0 ? why + "\n\n" : "") + "Installez Docker Desktop sur l'hôte, ou Docker dans une distribution WSL ou une VM. Une VM se lit par SSH : renseignez son compte dans l'onglet Réseau des VM et autorisez la clé de Vigie depuis Paquets."
                : "Déployez une application ou créez un projet Compose dans l'onglet Déployer : Vigie écrit le docker-compose.yml, le .env et le Makefile, puis le lance sur la machine choisie.";
            if (!_fitted && engines.Count > 0)
            {
                _fitted = true;
                Map.Fit();
            }
            ShowDetail();

            var boxes = live.Sum(e => e.Boxes.Count);
            Summary?.Invoke(live.Count + (live.Count > 1 ? " moteurs Docker, " : " moteur Docker, ") + boxes + (boxes > 1 ? " conteneurs" : " conteneur")
                + ", " + live.Sum(e => e.Boxes.Count(b => b.Running)) + " en marche");
        }

        /// <summary>Réseaux qui relient les colonnes : réseaux Hyper-V communs à plusieurs VM, et overlays de Swarm vus sur plusieurs moteurs.</summary>
        private List<SharedLink> SharedLinks(List<DEngine> engines)
        {
            var links = new List<SharedLink>();
            var vms = engines.Where(e => e.Ref.Kind == EngineKind.Vm).ToList();
            if (_net != null)
            {
                foreach (var net in _net.Nets)
                {
                    var lanes = vms.Where(e => _net.Nics.Any(n => n.Vm == e.Ref.Vm && n.Switch == net.Id)).Select(e => e.Ref.Key).ToList();
                    if (net.HostOnIt && engines.Any(e => e.Ref.Kind == EngineKind.Host))
                    {
                        lanes.Insert(0, "host");
                    }
                    if (lanes.Count >= 2)
                    {
                        links.Add(new SharedLink { Name = net.Name, Label = net.Subnet?.ToString(), Lanes = lanes });
                    }
                }
            }
            foreach (var g in engines.Where(e => e.Read).SelectMany(e => e.Nets.Where(n => n.Driver == "overlay").Select(n => new { e, n })).GroupBy(x => x.n.Name))
            {
                if (g.Count() >= 2)
                {
                    links.Add(new SharedLink { Name = g.Key, Overlay = true, Label = string.Join(", ", g.First().n.Subnets), Lanes = g.Select(x => x.e.Ref.Key).ToList() });
                }
            }
            return links;
        }

        // ---------- Détail ----------

        private DEngine Engine(string key) => _engines.TryGetValue(key, out var e) ? e : null;

        private void ShowDetail()
        {
            if (Detail.IsKeyboardFocusWithin)
            {
                return;
            }
            Detail.Children.Clear();
            var key = Map.Selected;
            var parts = key?.Split(new[] { ':' }, 2) ?? new string[0];
            if (parts.Length == 2)
            {
                var rest = parts[1];
                // Clé de machine, puis éventuellement un nom ou un identifiant : « vm:<guid>:<id> », « wsl:<nom>:<id> », « host:<id> ».
                var engine = _engines.Values.OrderByDescending(e => e.Ref.Key.Length).FirstOrDefault(e => rest == e.Ref.Key || rest.StartsWith(e.Ref.Key + ":", StringComparison.Ordinal));
                var tail = engine == null || rest == engine.Ref.Key ? null : rest.Substring(engine.Ref.Key.Length + 1);
                if (engine != null)
                {
                    switch (parts[0])
                    {
                        case "eng":
                            ShowEngine(engine);
                            return;
                        case "box" when engine.Boxes.FirstOrDefault(b => b.Id == tail) is DContainer box:
                            ShowBox(engine, box);
                            return;
                        case "net" when engine.Nets.FirstOrDefault(n => n.Name == tail) is DNetwork net:
                            ShowNet(engine, net);
                            return;
                        case "proj" when tail != null:
                            ShowProject(engine, tail);
                            return;
                    }
                }
                if (parts[0] == "link" && SharedLinks(_engines.Values.ToList()).FirstOrDefault(l => l.Name == rest) is SharedLink link)
                {
                    Detail.Children.Add(Head(link.Name));
                    Detail.Children.Add(Row("Type", link.Overlay ? "Overlay Docker Swarm" : "Réseau Hyper-V"));
                    if (link.Label != null)
                    {
                        Detail.Children.Add(Row("Plage", link.Label));
                    }
                    Detail.Children.Add(Row("Machines", string.Join(", ", link.Lanes.Select(k => _machines.FirstOrDefault(m => m.Key == k)?.Name ?? k))));
                    Detail.Children.Add(Note(link.Overlay
                        ? "Les conteneurs de ce réseau se parlent d'une machine à l'autre. Swarm demande 2377/tcp, 7946/tcp+udp et 4789/udp ouverts entre les nœuds."
                        : "Les conteneurs d'une machine joignent ceux d'une autre par les ports publiés, à l'adresse de la VM sur ce réseau. Réglage dans l'onglet Réseau des VM."));
                    return;
                }
            }
            Detail.Children.Add(Head("Docker"));
            Detail.Children.Add(Note("Cochez en haut les machines à montrer côte à côte. Sélectionnez une machine, un réseau, un projet ou un conteneur pour le détail et les gestes."));
            AddWarnings();
        }

        /// <summary>Points de vigilance visibles sur toute la carte : ports ouverts au réseau et conteneurs sans limite de mémoire sur un poste chargé.</summary>
        private void AddWarnings()
        {
            var open = _engines.Values.Where(e => e.Read && e.SameAs == null)
                .SelectMany(e => e.Boxes.Where(b => b.Running && DockerCanvas.PortChips(b.Ports).Any(p => p.Lan)).Select(b => new { e, b })).ToList();
            if (open.Count == 0)
            {
                return;
            }
            Detail.Children.Add(Note("Vigilance", "T.Label", 14));
            Detail.Children.Add(Card(open.Count + (open.Count > 1 ? " conteneurs ouverts au réseau" : " conteneur ouvert au réseau"),
                string.Join(", ", open.Take(6).Select(x => (x.b.Service ?? x.b.Name) + " (" + string.Join(" ", DockerCanvas.PortChips(x.b.Ports).Where(p => p.Lan).Select(p => p.Text)) + ")"))
                + ". Publiés sur 0.0.0.0, ils sont joignables depuis le réseau local si le pare-feu le permet. Pour un usage local, publiez sur 127.0.0.1.", "B.WarnSoft"));
        }

        private void ShowEngine(DEngine e)
        {
            Detail.Children.Add(Head(e.Ref.Name));
            Detail.Children.Add(Row("Machine", e.Ref.KindText + (e.Ref.Ip != null ? " · " + e.Ref.Ip : "")));
            Detail.Children.Add(Row("Docker", e.Summary));
            if (e.SameAs != null)
            {
                Detail.Children.Add(Note("Ce moteur est celui de " + e.SameAs + " : Docker Desktop partage le même avec ses distributions WSL."));
            }
            if (!e.Read)
            {
                return;
            }
            Detail.Children.Add(Row("Système", e.Os));
            if (e.Cpus > 0)
            {
                Detail.Children.Add(Row("Ressources", e.Cpus + " CPU · " + Fmt.Size(e.MemTotal)));
            }
            Detail.Children.Add(Row("Réseaux", e.Nets.Count(n => !n.Builtin) + " créés, " + e.Nets.Count(n => n.Builtin) + " par défaut"));
            Detail.Children.Add(Row("Swarm", e.Swarm ? "Actif" : "Inactif"));
            if (e.SameAs == null)
            {
                Detail.Children.Add(Knob("Créer un réseau sur cette machine", (s, a) => OpenNetWizard(e.Ref.Key)));
            }
            var noLimit = e.Boxes.Where(b => b.Running).ToList();
            if (noLimit.Count > 0)
            {
                Detail.Children.Add(Note("Les limites de CPU et de mémoire par conteneur se règlent dans les projets : l'onglet Ressources montre ce que consomment les moteurs sur l'hôte.", "T.Label", 10));
            }
        }

        private void ShowNet(DEngine e, DNetwork n)
        {
            Detail.Children.Add(Head(n.Name));
            Detail.Children.Add(Row("Machine", e.Ref.Name));
            Detail.Children.Add(Row("Pilote", n.Driver + (n.Internal ? " · interne, sans sortie" : "")));
            if (n.Subnets.Count > 0)
            {
                Detail.Children.Add(Row("Plage", string.Join(", ", n.Subnets)));
            }
            Detail.Children.Add(Note("Membres", "T.Label", 10));
            if (n.Members.Count == 0)
            {
                Detail.Children.Add(Note("Aucun conteneur en marche."));
            }
            foreach (var m in n.Members.OrderBy(x => x.Key))
            {
                Detail.Children.Add(Row(m.Key, m.Value.Length > 0 ? m.Value : "sans adresse", 150));
            }
            if (n.Name == "bridge")
            {
                Detail.Children.Add(Note("Réseau par défaut : ses conteneurs ne se trouvent pas par leur nom. Un réseau créé par Compose le permet, et isole chaque projet.", "T.Label", 10));
            }
        }

        private void ShowProject(DEngine e, string project)
        {
            var boxes = e.Boxes.Where(b => b.Project == project).ToList();
            Detail.Children.Add(Head("Projet " + project));
            Detail.Children.Add(Row("Machine", e.Ref.Name));
            Detail.Children.Add(Row("Services", boxes.Count(b => b.Running) + "/" + boxes.Count + " en marche"));
            foreach (var b in boxes)
            {
                Detail.Children.Add(Row(b.Service ?? b.Name, b.Status, 120));
            }
            if (!DockerMap.IsValidProject(project))
            {
                Detail.Children.Add(Note("Nom de projet inhabituel : gestes désactivés."));
                return;
            }
            Detail.Children.Add(Buttons(
                Knob("Démarrer", (s, a) => _ = ProjectAct(e, "start", project), "Btn", 0),
                Knob("Arrêter", (s, a) => _ = ProjectAct(e, "stop", project), "Btn", 0),
                Knob("Redémarrer", (s, a) => _ = ProjectAct(e, "restart", project), "Btn", 0)));
            Detail.Children.Add(Knob("Arrêter et retirer les conteneurs (down)", (s, a) => _ = ProjectAct(e, "down", project), "Btn.Danger"));
            Detail.Children.Add(Note("« down » retire conteneurs et réseaux du projet. Les volumes, donc les données, restent.", "T.Label"));
        }

        private void ShowBox(DEngine e, DContainer b)
        {
            Detail.Children.Add(Head(b.Service ?? b.Name));
            Detail.Children.Add(Row("Conteneur", b.Name));
            Detail.Children.Add(Row("Image", b.Image));
            Detail.Children.Add(Row("État", b.Status));
            if (b.Project != null)
            {
                Detail.Children.Add(Row("Projet", b.Project));
            }
            if (b.Running && b.Cpu >= 0)
            {
                Detail.Children.Add(Row("Charge", b.Cpu.ToString("0.#") + " % CPU · " + b.Mem));
            }
            foreach (var ip in b.Ips)
            {
                Detail.Children.Add(Row(ip.Key, ip.Value.Length > 0 ? ip.Value : "—"));
            }
            var chips = DockerCanvas.PortChips(b.Ports).ToList();
            if (chips.Count > 0)
            {
                Detail.Children.Add(Row("Ports", string.Join(", ", chips.Select(p => p.Text + (p.Lan ? " (réseau)" : " (local)")))));
            }

            Detail.Children.Add(b.Running
                ? Buttons(Knob("Arrêter", (s, a) => _ = Act(e, "stop", b), "Btn", 0), Knob("Redémarrer", (s, a) => _ = Act(e, "restart", b), "Btn", 0), Knob("Pause", (s, a) => _ = Act(e, "pause", b), "Btn", 0))
                : b.Paused
                    ? Buttons(Knob("Reprendre", (s, a) => _ = Act(e, "unpause", b), "Btn", 0), Knob("Arrêter", (s, a) => _ = Act(e, "stop", b), "Btn", 0))
                    : Buttons(Knob("Démarrer", (s, a) => _ = Act(e, "start", b), "Btn.Primary", 0), Knob("Supprimer", (s, a) => _ = Act(e, "rm", b), "Btn.Danger", 0)));

            Detail.Children.Add(Knob("Journaux (300 dernières lignes)", async (s, a) =>
            {
                ((Button)s).IsEnabled = false;
                try
                {
                    var r = await DockerMap.Logs(e.Ref, b);
                    _logsFor = b.Id;
                    _logs = Trim(r.Out + r.Err);
                }
                catch (ArgumentException ex)
                {
                    Toast.Show(ex.Message, ToastKind.Error);
                }
                ShowDetail();
            }));
            if (_logsFor == b.Id && _logs != null)
            {
                Detail.Children.Add(new TextBox
                {
                    Text = _logs,
                    IsReadOnly = true,
                    FontFamily = (System.Windows.Media.FontFamily)Application.Current.FindResource("FontMono"),
                    FontSize = 11,
                    TextWrapping = TextWrapping.NoWrap,
                    HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                    VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                    MaxHeight = 360,
                    Margin = new Thickness(0, 8, 0, 0)
                });
            }
        }

        /// <summary>Sortie d'un conteneur : on retire les séquences de contrôle, qu'une zone de texte afficherait en vrac.</summary>
        internal static string Trim(string text)
        {
            var clean = new System.Text.StringBuilder(Math.Min(text?.Length ?? 0, 200000));
            foreach (var c in (text ?? "").Take(200000))
            {
                if (c == '\n' || c == '\t' || c >= ' ' && c != '\u007f' && (c < '\u0080' || c > '\u009f'))
                {
                    clean.Append(c);
                }
            }
            return clean.ToString();
        }

        private async Task Act(DEngine e, string verb, DContainer b)
        {
            if (verb == "rm" && !await Dlg.Confirm("Supprimer le conteneur", "Le conteneur " + b.Name + " sera supprimé. Ses volumes nommés restent, ce qui n'était que dans le conteneur est perdu.", "Supprimer", Risk.Danger))
            {
                return;
            }
            ShResult r;
            try
            {
                r = await DockerMap.Act(e.Ref, verb, b);
            }
            catch (ArgumentException ex)
            {
                Toast.Show(ex.Message, ToastKind.Error);
                return;
            }
            Journal.Note("Docker " + verb + " " + b.Name + " sur " + e.Ref.Name, Trim(r.Out + r.Err), r.Ok ? JournalLevel.Success : JournalLevel.Error);
            if (!r.Ok)
            {
                Toast.Show("Échec, voir la Boîte noire.", ToastKind.Error);
            }
            await Refresh(false);
        }

        private async Task ProjectAct(DEngine e, string verb, string project)
        {
            if (verb == "down" && !await Dlg.Confirm("Retirer le projet", "Les conteneurs et réseaux du projet " + project + " seront retirés de " + e.Ref.Name + ". Les volumes restent.", "Retirer", Risk.Danger))
            {
                return;
            }
            Toast.Show("Projet " + project + " : " + verb + " en cours…", ToastKind.Info);
            ShResult r;
            try
            {
                r = await DockerMap.Project(e.Ref, verb, project);
            }
            catch (ArgumentException ex)
            {
                Toast.Show(ex.Message, ToastKind.Error);
                return;
            }
            Journal.Note("Docker compose " + verb + " " + project + " sur " + e.Ref.Name, Trim(r.Out + r.Err), r.Ok ? JournalLevel.Success : JournalLevel.Error);
            if (!r.Ok)
            {
                Toast.Show("Échec, voir la Boîte noire.", ToastKind.Error);
            }
            await Refresh(false);
        }
    }
}

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Shapes;
using Vigie.Core;
using Vigie.Core.Virt;
using static Vigie.Views.Pages.PanelKit;

namespace Vigie.Views.Pages
{
    /// <summary>
    /// Ressources de l'hôte partagées entre VM Hyper-V et WSL : barre de mémoire, contrôle du budget et réglage des processeurs et de la
    /// mémoire de chaque VM. Le plafond de WSL se règle dans le panneau de droite (.wslconfig).
    /// </summary>
    public partial class ResourcePanel : UserControl
    {
        private List<VmRes> _vms = new List<VmRes>();
        private readonly Dictionary<Guid, VmRes> _edits = new Dictionary<Guid, VmRes>();
        private bool _hyperV, _reading, _applying;
        private string _hvProblem, _wslSummary;

        public event Action<string> Summary;

        public ResourcePanel()
        {
            InitializeComponent();
            WslRes.Summary += text =>
            {
                _wslSummary = text;
                Summarize();
            };
        }

        public void Resume()
        {
            WslRes.Resume();
            _ = Refresh();
        }

        public void Suspend() => WslRes.Suspend();

        private void OnReload(object s, RoutedEventArgs e) => _ = Refresh();

        private async Task Refresh()
        {
            if (_reading)
            {
                return;
            }
            _reading = true;
            try
            {
                _hyperV = false;
                _hvProblem = null;
                var state = await HyperV.Ready();
                if (state == HvState.Ready)
                {
                    _hyperV = true;
                }
                else
                {
                    _hvProblem = "Hyper-V n'est pas prêt sur ce poste : voir l'onglet Machines virtuelles.";
                }
                _vms = _hyperV ? await HostResources.Read() : new List<VmRes>();
                foreach (var id in _edits.Keys.Where(id => _vms.All(v => v.Id != id)).ToList())
                {
                    _edits.Remove(id);
                }
                Show();
            }
            finally
            {
                _reading = false;
            }
        }

        private void Show()
        {
            Body.Children.Clear();
            var wsl = WslConfig.Read();
            var wslNow = WslConfig.VmMemory();
            var hostMb = HostResources.HostMb;
            var usedMb = Telemetry.RamUsed >> 20;
            var vmMb = _vms.Sum(v => v.AssignedMb);
            var wslMb = (wslNow ?? 0) >> 20;
            var otherMb = Math.Max(0, usedMb - vmMb - wslMb);

            Body.Children.Add(Row("Processeurs", HostResources.HostCpus + " logiques", 120));
            Body.Children.Add(Row("Mémoire", Fmt.Size(hostMb << 20) + " · " + Fmt.Size(usedMb << 20) + " utilisés", 120));
            Body.Children.Add(Bar(hostMb, (vmMb, "B.Accent", "VM Hyper-V"), (wslMb, "B.Accent2", "WSL et Docker Desktop"), (otherMb, "B.Dim", "Windows et applications")));

            var budget = HostResources.Budget(_vms, wsl);
            if (budget.Count > 0)
            {
                Body.Children.Add(Note("Contrôle", "T.Label", 12));
            }
            foreach (var f in budget)
            {
                Body.Children.Add(Card(f.Title, f.Text, Soft(f.Level)));
            }

            Body.Children.Add(Note("Machines virtuelles", "T.H2", 16));
            if (_hvProblem != null)
            {
                Body.Children.Add(Note(_hvProblem));
                Summarize();
                return;
            }
            if (_vms.Count == 0)
            {
                Body.Children.Add(Note("Aucune VM sur ce poste."));
            }
            foreach (var vm in _vms)
            {
                Body.Children.Add(VmCard(vm));
            }
            Body.Children.Add(Note("En marche, une mémoire fixe change à chaud si l'invité le gère, et une mémoire dynamique accepte un minimum plus bas et un maximum plus haut. Le reste se change VM arrêtée. Threads, limite du processeur et résolution : bouton Réglages de l'onglet Machines virtuelles.", "T.Label", 8));
            Summarize();
        }

        private void Summarize()
        {
            var running = _vms.Where(v => v.Running).ToList();
            Summary?.Invoke(Fmt.Size(Telemetry.RamUsed) + " utilisés sur " + Fmt.Size(Telemetry.RamTotal)
                + (running.Count > 0 ? " · " + running.Count + " VM en marche, " + Fmt.Size(running.Sum(v => v.AssignedMb) << 20) : "")
                + (_wslSummary != null ? " · " + _wslSummary : ""));
        }

        private static string Soft(FindingLevel level) => level == FindingLevel.Block ? "B.BadSoft" : level == FindingLevel.Warn ? "B.WarnSoft" : "B.PanelHi";

        /// <summary>Barre empilée : une part par consommateur, le reste libre, avec sa légende.</summary>
        private UIElement Bar(long totalMb, params (long Mb, string Brush, string Label)[] parts)
        {
            var panel = new StackPanel { Margin = new Thickness(0, 10, 0, 0) };
            var grid = new Grid { Height = 14, ClipToBounds = true };
            var used = 0L;
            foreach (var p in parts.Where(p => p.Mb > 0))
            {
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(p.Mb, GridUnitType.Star) });
                var r = new Rectangle { Fill = (Brush)FindResource(p.Brush), ToolTip = p.Label + " : " + Fmt.Size(p.Mb << 20) };
                Grid.SetColumn(r, grid.ColumnDefinitions.Count - 1);
                grid.Children.Add(r);
                used += p.Mb;
            }
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(Math.Max(0, totalMb - used), GridUnitType.Star) });
            var free = new Rectangle { Fill = (Brush)FindResource("B.Hover"), ToolTip = "Libre : " + Fmt.Size(Math.Max(0, totalMb - used) << 20) };
            Grid.SetColumn(free, grid.ColumnDefinitions.Count - 1);
            grid.Children.Add(free);
            panel.Children.Add(new Border { CornerRadius = new CornerRadius(7), ClipToBounds = true, Child = grid, Background = (Brush)FindResource("B.Hover") });

            var legend = new WrapPanel { Margin = new Thickness(0, 6, 0, 0) };
            foreach (var p in parts.Concat(new[] { (Math.Max(0, totalMb - used), "B.Hover", "Libre") }))
            {
                var item = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 14, 2) };
                item.Children.Add(new Ellipse { Width = 9, Height = 9, Fill = (Brush)FindResource(p.Item2), VerticalAlignment = VerticalAlignment.Center });
                item.Children.Add(new TextBlock { Text = p.Item3 + " · " + Fmt.Size(p.Item1 << 20), Style = Style("T.Label"), Margin = new Thickness(5, 0, 0, 0) });
                legend.Children.Add(item);
            }
            panel.Children.Add(legend);
            return panel;
        }

        private UIElement VmCard(VmRes vm)
        {
            var edit = _edits.TryGetValue(vm.Id, out var e) ? e : vm.Copy();
            // Une VM à mémoire fixe garde des bornes dynamiques sans objet (jusqu'à 1 To) : on part de bornes proposées si on l'active.
            if (!edit.Dynamic && (edit.MaxMb > HostResources.HostMb || edit.MaxMb < edit.StartupMb))
            {
                var hint = HostResources.Suggest(vm);
                edit.MinMb = hint.MinMb;
                edit.MaxMb = hint.MaxMb;
            }
            var body = new StackPanel();
            body.Children.Add(new TextBlock { Text = vm.Name, Style = Style("T.Body"), FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });
            body.Children.Add(Note((vm.Running ? "En marche · " + Fmt.Size(vm.AssignedMb << 20) + " attribués" + (vm.DemandMb > 0 ? ", " + Fmt.Size(vm.DemandMb << 20) + " demandés" : "") : vm.Off ? "Arrêtée" : vm.State)
                + " · " + vm.Cores + " vCPU · " + (vm.Dynamic ? "mémoire dynamique " + Fmt.Size((long)vm.MinMb << 20) + " à " + Fmt.Size((long)vm.MaxMb << 20) : "mémoire fixe " + Fmt.Size((long)vm.StartupMb << 20)), "T.Label", 2));

            var grid = new UniformGrid { Columns = 2 };
            var left = new StackPanel { Margin = new Thickness(0, 0, 8, 0) };
            var right = new StackPanel { Margin = new Thickness(8, 0, 0, 0) };
            grid.Children.Add(left);
            grid.Children.Add(right);
            var findings = new StackPanel { Margin = new Thickness(0, 6, 0, 0) };
            var apply = Knob("Appliquer", (s, a) => _ = Apply(vm), "Btn.Primary", 0);

            void Update()
            {
                _edits[vm.Id] = edit;
                findings.Children.Clear();
                var changed = HostResources.ApplyScript(vm, edit) != HostResources.ApplyScript(vm, vm);
                var check = changed ? HostResources.Check(vm, edit) : new List<Finding>();
                foreach (var f in check)
                {
                    findings.Children.Add(Card(f.Title, f.Text, Soft(f.Level)));
                }
                apply.IsEnabled = changed && !_applying && check.All(f => f.Level != FindingLevel.Block);
            }

            TextBox Number(Panel into, string label, int value, string tip, Action<int> set)
            {
                var box = Field(into, label, value.ToString(CultureInfo.InvariantCulture), tip, 110);
                box.TextChanged += (s, a) =>
                {
                    set(int.TryParse(box.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : -1);
                    Update();
                };
                return box;
            }

            Number(left, "Processeurs", edit.Cores, "Processeurs virtuels, " + HostResources.HostCpus + " au plus.", v => edit.Cores = v);
            Number(left, "Démarrage (Mo)", edit.StartupMb, "Mémoire donnée à la VM à son démarrage.", v => edit.StartupMb = v);
            var min = Number(right, "Minimum (Mo)", edit.MinMb, "Mémoire dynamique : la VM ne descend pas plus bas.", v => edit.MinMb = v);
            var max = Number(right, "Maximum (Mo)", edit.MaxMb, "Mémoire dynamique : plafond que la VM ne dépasse jamais.", v => edit.MaxMb = v);
            min.IsEnabled = max.IsEnabled = edit.Dynamic;
            body.Children.Add(grid);

            var dynamic = new CheckBox { Content = "Mémoire dynamique : Hyper-V rend à l'hôte ce que la VM n'utilise pas", IsChecked = edit.Dynamic, Margin = new Thickness(0, 8, 0, 0) };
            dynamic.Click += (s, a) =>
            {
                edit.Dynamic = dynamic.IsChecked == true;
                min.IsEnabled = max.IsEnabled = edit.Dynamic;
                Update();
            };
            body.Children.Add(dynamic);
            body.Children.Add(findings);
            body.Children.Add(Buttons(
                Knob("Proposer des réglages", (s, a) =>
                {
                    _edits[vm.Id] = HostResources.Suggest(vm);
                    Show();
                }, "Btn", 0),
                Knob("Annuler", (s, a) =>
                {
                    _edits.Remove(vm.Id);
                    Show();
                }, "Btn", 0),
                apply));
            Update();
            return new Border { Background = (Brush)FindResource("B.PanelHi"), CornerRadius = new CornerRadius(8), Padding = new Thickness(10, 8, 10, 10), Margin = new Thickness(0, 8, 0, 0), Child = body };
        }

        private async Task Apply(VmRes vm)
        {
            if (_applying || !_edits.TryGetValue(vm.Id, out var edit))
            {
                return;
            }
            if (!Wsl.WritesAllowed)
            {
                Toast.Show("Mode Fantôme actif : Vigie ne modifie rien, cette action est désactivée.", ToastKind.Warn);
                return;
            }
            _applying = true;
            try
            {
                if (await HostResources.Apply(vm, edit))
                {
                    _edits.Remove(vm.Id);
                    Toast.Show("Ressources de " + vm.Name + " modifiées.", ToastKind.Success);
                }
                else
                {
                    Toast.Show("Hyper-V a refusé le changement : voir la Boîte noire.", ToastKind.Error);
                }
            }
            finally
            {
                _applying = false;
            }
            await Refresh();
        }
    }
}

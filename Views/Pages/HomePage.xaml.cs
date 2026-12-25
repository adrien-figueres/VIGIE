using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using Vigie.Core;

namespace Vigie.Views.Pages
{
    public partial class HomePage : UserControl, IPage
    {
        public HomePage()
        {
            InitializeComponent();
            CpuSpark.Values = Telemetry.CpuHistory;
            RamSpark.Values = Telemetry.RamHistory;
            NetSpark.Values = Telemetry.NetHistory;
            Host.Text = Health.Machine.Host;
            Health.Updated += Fill;
            if (Health.Ready)
            {
                Fill();
            }
        }

        public void OnEnter()
        {
            Telemetry.Tick -= Pulse;
            Telemetry.Tick += Pulse;
        }

        public void OnLeave() => Telemetry.Tick -= Pulse;

        private void Pulse()
        {
            CpuVal.Text = Fmt.Pct(Telemetry.Cpu);
            RamVal.Text = Fmt.Size(Telemetry.RamUsed) + " / " + Fmt.Size(Telemetry.RamTotal);
            NetVal.Text = "↓ " + Fmt.Rate(Telemetry.NetDown) + "  ↑ " + Fmt.Rate(Telemetry.NetUp);
            CpuSpark.Refresh();
            RamSpark.Refresh();
            NetSpark.Refresh();
        }

        private void Fill()
        {
            Dispatcher.Invoke(() =>
            {
                var m = Health.Machine;
                Host.Text = m.Host;
                OsText.Text = m.Os + " · build " + m.Build;
                var facts = new List<KeyValuePair<string, string>>
                {
                    Kv("MODÈLE", m.Model), Kv("PROCESSEUR", m.Cpu + (m.Cores > 0 ? " (" + m.Cores + " threads)" : "")),
                    Kv("GRAPHIQUE", m.Gpu), Kv("DOMAINE", m.Domain), Kv("SESSION", m.User),
                    Kv("ALLUMÉ DEPUIS", Fmt.Span(Telemetry.Uptime))
                };
                if (m.Installed.HasValue)
                {
                    facts.Add(Kv("INSTALLÉ LE", m.Installed.Value.ToString("d MMM yyyy")));
                }
                Facts.ItemsSource = facts.Where(f => !string.IsNullOrWhiteSpace(f.Value)).ToList();

                var s = Health.Signals;
                SignalSub.Text = s.Count == 0 ? "Rien à signaler sur cette machine." : s.Count + " point(s) à regarder";
                SignalList.ItemsSource = s.Count > 0 ? s : new List<Signal>
                {
                    new Signal { Level = SignalLevel.Good, Title = "Tout est au vert", Detail = "Disques, pilotes, journaux et protection sont corrects." }
                };
            });
        }

        private static KeyValuePair<string, string> Kv(string k, string v) => new KeyValuePair<string, string>(k, v);

        private void OnSignal(object s, SelectionChangedEventArgs e)
        {
            if (SignalList.SelectedItem is Signal x)
            {
                SignalList.SelectedItem = null;
                if (x.Page != null)
                {
                    Nav.Go(x.Page);
                }
            }
        }

        private async void OnRefresh(object s, RoutedEventArgs e)
        {
            SignalSub.Text = "Tour de garde en cours…";
            await Health.Refresh();
        }
    }
}

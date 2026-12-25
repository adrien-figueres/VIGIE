using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Vigie.Core;
using Vigie.Core.Virt;
using static Vigie.Views.Pages.PanelKit;

namespace Vigie.Views.Pages
{
    /// <summary>Réglage de .wslconfig : plafond de mémoire, processeurs, swap, récupération de la mémoire et arrêt après inactivité.</summary>
    public partial class WslConfigPanel : UserControl
    {
        /// <summary>Un choix de liste : null garde le défaut de WSL.</summary>
        private sealed class Choice
        {
            public object Value;
            public string Text;
            public override string ToString() => Text;
        }

        private ComboBox _mem, _cpu, _swap, _reclaim, _idle;
        private readonly DispatcherTimer _tick = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        private WslLimits _saved;

        /// <summary>Mémoire de la VM et plafond, pour le sous-titre de la page.</summary>
        public event Action<string> Summary;

        public WslConfigPanel()
        {
            InitializeComponent();
            _tick.Tick += (s, e) => ShowUsage(_saved);
        }

        /// <summary>Entrée sur l'onglet : relit le fichier, puis suit la mémoire de la VM tant que l'onglet est affiché.</summary>
        public void Resume()
        {
            Reload();
            _tick.Start();
        }

        public void Suspend() => _tick.Stop();

        private void Reload()
        {
            var l = _saved = WslConfig.Read();
            var gb = WslConfig.HostGb;
            Fields.Children.Clear();

            _mem = Pick("Mémoire maximale", "Au-delà, Linux libère son cache ou utilise le swap. Docker et les compilations gourmandes en souffrent si c'est trop bas.",
                Default("moitié de la RAM, " + gb / 2 + " Go"),
                new[] { 2, 4, 6, 8, 12, 16, 24, 32, 48, 64, 96, 128 }.Where(n => n < gb).Concat(new[] { l.MemoryGb ?? 0 }).Where(n => n > 0).Distinct().OrderBy(n => n)
                    .Select(n => new Choice { Value = n, Text = n + " Go" }), l.MemoryGb);

            _cpu = Pick("Processeurs", "Cœurs logiques que la VM peut occuper.",
                Default("tous, " + WslConfig.HostCpus),
                Enumerable.Range(1, WslConfig.HostCpus).Select(n => new Choice { Value = n, Text = n.ToString() }), l.Processors);

            _swap = Pick("Swap", "Fichier d'échange de la VM, sur le disque de Windows.",
                Default("un quart de la RAM"),
                new[] { 0, 1, 2, 4, 8, 16, 32 }.Concat(l.SwapGb is int s ? new[] { s } : new int[0]).Distinct().OrderBy(n => n)
                    .Select(n => new Choice { Value = n, Text = n == 0 ? "Aucun" : n + " Go" }), l.SwapGb);

            _reclaim = Pick("Rendre la mémoire", "Linux garde en cache ce qu'il a lu : sans récupération, VmmemWSL ne redescend presque jamais. Progressive est le plus sûr.",
                Default("jamais"),
                new[]
                {
                    new Choice { Value = "gradual", Text = "Progressive, quand la VM est calme" },
                    new Choice { Value = "dropcache", Text = "Immédiate, dès que la VM est calme" },
                    new Choice { Value = "disabled", Text = "Jamais" }
                }, l.Reclaim);

            _idle = Pick("Arrêt de la VM", "Délai avant que la VM s'éteigne quand plus aucune distribution ne tourne. Elle rend alors toute sa mémoire.",
                Default("après 1 min"),
                new[] { 15, 60, 300, 900, 3600 }.Concat(l.IdleSeconds is int i ? new[] { i } : new int[0]).Distinct().OrderBy(n => n)
                    .Select(n => new Choice { Value = n, Text = "Après " + Duration(n) }), l.IdleSeconds);

            var exists = File.Exists(WslConfig.FilePath);
            FileHint.Text = WslConfig.FilePath + (exists ? "" : " (n'existe pas encore)") + ". Les autres réglages du fichier sont conservés ; l'original est gardé en .wslconfig.bak avant la première modification.";
            SaveBtn.IsEnabled = ApplyBtn.IsEnabled = Wsl.Available && Wsl.WritesAllowed;
            if (!Wsl.WritesAllowed)
            {
                FileHint.Text += "\nMode Fantôme actif : rien ne sera écrit.";
            }
            ShowUsage(l);
        }

        private void ShowUsage(WslLimits l)
        {
            var used = WslConfig.VmMemory();
            var cap = l.MemoryGb is int m ? m + " Go" : WslConfig.HostGb / 2 + " Go par défaut";
            NowText.Text = used is long b ? "VmmemWSL occupe " + Fmt.Size(b) : "La machine virtuelle de WSL est arrêtée";
            NowHint.Text = used == null
                ? "Elle ne consomme rien tant qu'aucune distribution ni Docker Desktop ne tourne."
                : "Plafond : " + cap + ". Cette mémoire comprend le cache de Linux, normal tant qu'il n'est pas rendu.";
            Summary?.Invoke("WSL : " + (used is long u ? Fmt.Size(u) + " en mémoire" : "VM arrêtée") + ", plafond " + cap);
        }

        private static string Duration(int seconds) =>
            seconds < 60 ? seconds + " s" : seconds < 3600 ? seconds / 60 + " min" : seconds / 3600 + " h";

        private static Choice Default(string what) => new Choice { Value = null, Text = "Défaut de WSL (" + what + ")" };

        private ComboBox Pick(string label, string hint, Choice def, IEnumerable<Choice> options, object current)
        {
            var items = new[] { def }.Concat(options).ToList();
            var box = new ComboBox { ItemsSource = items, SelectedItem = items.FirstOrDefault(c => Equals(c.Value, current)) ?? def, Margin = new Thickness(0, 4, 0, 0) };
            var block = new StackPanel { Margin = new Thickness(0, 12, 0, 0) };
            block.Children.Add(new TextBlock { Text = label, Style = Style("T.Body"), FontWeight = FontWeights.SemiBold });
            block.Children.Add(box);
            block.Children.Add(Note(hint, "T.Label"));
            Fields.Children.Add(block);
            return box;
        }

        private static T? Val<T>(ComboBox box) where T : struct => (box.SelectedItem as Choice)?.Value is T v ? v : (T?)null;

        private WslLimits Collected() => new WslLimits
        {
            MemoryGb = Val<int>(_mem),
            Processors = Val<int>(_cpu),
            SwapGb = Val<int>(_swap),
            Reclaim = (_reclaim.SelectedItem as Choice)?.Value as string,
            IdleSeconds = Val<int>(_idle)
        };

        private bool Save()
        {
            try
            {
                WslConfig.Write(Collected());
                return true;
            }
            catch (Exception ex) when (ex is ArgumentException || ex is InvalidOperationException || ex is IOException || ex is UnauthorizedAccessException)
            {
                Journal.Note("Réglages WSL non enregistrés", ex.ToString(), JournalLevel.Error);
                Toast.Show(ex is ArgumentException || ex is InvalidOperationException ? ex.Message : "Écriture de .wslconfig impossible, voir la Boîte noire.", ToastKind.Error);
                return false;
            }
        }

        private void OnReload(object s, RoutedEventArgs e) => Reload();

        private void OnSave(object s, RoutedEventArgs e)
        {
            if (!Save())
            {
                return;
            }
            Toast.Show("Réglages enregistrés. Ils prendront effet au prochain démarrage de WSL.", ToastKind.Success);
            Reload();
        }

        private async void OnSaveRestart(object s, RoutedEventArgs e)
        {
            if (!await Dlg.Confirm("Redémarrer WSL",
                    "Toutes les distributions seront arrêtées, y compris celle de Docker Desktop : terminaux et conteneurs en cours seront interrompus.",
                    "Enregistrer et redémarrer", Risk.Caution))
            {
                return;
            }
            if (!Save())
            {
                return;
            }
            if (await Wsl.StopAll())
            {
                Toast.Show("Réglages appliqués : WSL redémarrera avec eux à la prochaine distribution lancée.", ToastKind.Success);
            }
            await Task.Delay(1500); // vmmemWSL met un instant à disparaître
            Reload();
        }
    }
}

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using Vigie.Core;
using Vigie.Core.Virt;

namespace Vigie.Views.Pages
{
    public partial class VmWizard : UserControl
    {
        private const string VerifyNote = "L'empreinte prouve que le fichier est celui publié par le site officiel. Vigie ne contrôle pas sa signature GPG.";
        private const string CloudNote = "Image contrôlée par son empreinte officielle. La VM se configure seule : compte vigie sans mot de passe, accès par la clé propre à cette VM.";
        private const int MinCloudDiskGb = 12;
        private readonly Stopwatch _clock = new Stopwatch();
        private List<string> _names = new List<string>();
        private JournalEntry _entry;
        private bool _running;

        /// <summary>La VM existe : le parent la démarre et affiche son écran.</summary>
        public event Action<Guid> Created;
        public event Action Closed;

        public VmWizard()
        {
            InitializeComponent();
            Systems.ItemsSource = OsCatalog.All;
            FolderBox.Text = HyperV.DefaultFolder();
        }

        private OsEntry Picked => Systems.SelectedItem as OsEntry;

        /// <summary>Prépare l'assistant. Les noms existants servent à refuser un doublon, que Hyper-V accepterait.</summary>
        public async Task Prepare(IEnumerable<string> existing)
        {
            _names = existing.ToList();
            var switches = await HyperV.Switches();
            switches.Add(new VmSwitch { Name = "Aucun réseau" });
            Network.ItemsSource = switches;
            Network.SelectedItem = switches.FirstOrDefault(x => x.Name == "Default Switch") ?? switches.Last();
            Systems.SelectedItem ??= OsCatalog.All.FirstOrDefault(o => o.Id == "ubuntu");
        }

        /// <summary>Présélection venue du catalogue du Hangar.</summary>
        public void Pick(OsEntry os) => Systems.SelectedItem = os;

        private void OnSystemPicked(object s, SelectionChangedEventArgs e)
        {
            var os = Picked;
            CreateBtn.IsEnabled = os != null && !_running;
            if (os == null) return;
            NameBox.Text = UniqueName(os.Title.Split('(')[0].Trim().Replace(" LTS", ""));
            CoresBox.Text = Math.Min(os.Cores, Environment.ProcessorCount).ToString();
            MemoryBox.Text = os.MemoryGb.ToString();
            DiskBox.Text = os.DiskGb.ToString();
            IsoPane.Visibility = os.LocalIso ? Visibility.Visible : Visibility.Collapsed;
            MicrosoftBtn.Visibility = os.Id == "windows" ? Visibility.Visible : Visibility.Collapsed;
            Note.Text = os.LocalIso ? "Vous êtes responsable de l'origine de cet ISO." : os.Cloud ? CloudNote : VerifyNote;
        }

        private string UniqueName(string name)
        {
            var candidate = name;
            for (var i = 2; _names.Contains(candidate, StringComparer.OrdinalIgnoreCase) || HyperV.DiskExists(FolderBox.Text.Trim(), candidate); i++) candidate = name + " " + i;
            return candidate;
        }

        private void OnClose(object s, RoutedEventArgs e) => Closed?.Invoke();

        private void OnBrowseFolder(object s, RoutedEventArgs e)
        {
            using var d = new System.Windows.Forms.FolderBrowserDialog { SelectedPath = FolderBox.Text };
            if (d.ShowDialog() == System.Windows.Forms.DialogResult.OK) FolderBox.Text = d.SelectedPath;
        }

        private void OnBrowseIso(object s, RoutedEventArgs e)
        {
            var d = new OpenFileDialog { Title = "Choisir un ISO", Filter = "Image ISO|*.iso" };
            if (d.ShowDialog() == true) IsoBox.Text = d.FileName;
        }

        private void OnMicrosoft(object s, RoutedEventArgs e)
        {
            try { Process.Start(new ProcessStartInfo(OsCatalog.WindowsDownloadPage) { UseShellExecute = true }); }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception || ex is InvalidOperationException) { Toast.Show("Navigateur introuvable.", ToastKind.Warn); }
        }

        private string Read(out VmSpec spec)
        {
            spec = null;
            var os = Picked;
            var name = NameBox.Text.Trim();
            var folder = FolderBox.Text.Trim().TrimEnd('\\');
            if (!HyperV.IsValidLabel(name) || name.EndsWith(".")) return "Nom refusé : lettres, chiffres, espace, point, tiret et souligné uniquement.";
            if (_names.Contains(name, StringComparer.OrdinalIgnoreCase)) return "Une VM porte déjà ce nom.";
            if (!int.TryParse(CoresBox.Text, out var cores) || cores < 1 || cores > Environment.ProcessorCount) return "Processeurs : entre 1 et " + Environment.ProcessorCount + ".";
            if (!int.TryParse(MemoryBox.Text, out var memory) || memory < 1 || memory > 256) return "Mémoire : entre 1 et 256 Go.";
            if (!int.TryParse(DiskBox.Text, out var disk) || disk < 4 || disk > 2000) return "Disque : entre 4 et 2000 Go.";
            var bad = HyperV.CheckFolder(folder);
            if (bad != null) return bad;
            if (HyperV.DiskExists(folder, name)) return "Ce dossier contient déjà le disque d'une VM de ce nom : choisissez un autre nom.";
            if (os.Cloud && disk < MinCloudDiskGb) return "Disque : au moins " + MinCloudDiskGb + " Go pour cette image.";
            if (os.Cloud && (Network.SelectedItem as VmSwitch)?.Id == null) return "Cette image a besoin d'un réseau : Vigie s'y connecte pour finir sa préparation.";
            var iso = IsoBox.Text.Trim();
            if (os.LocalIso)
            {
                if (!iso.EndsWith(".iso", StringComparison.OrdinalIgnoreCase) || !File.Exists(iso)) return "Choisissez un fichier ISO existant.";
                if (!HyperV.IsSafePath(iso)) return "Chemin de l'ISO refusé : il contient un caractère spécial.";
            }
            spec = new VmSpec
            {
                Name = name, Folder = folder, Iso = os.LocalIso ? iso : null, Cores = cores, MemoryGb = memory, DiskGb = disk,
                Switch = (Network.SelectedItem as VmSwitch)?.Id, Boot = os.Boot
            };
            return null;
        }

        private async void OnCreate(object s, RoutedEventArgs e)
        {
            if (_running || Picked == null) return;
            if (Settings.Current.Ghost) { Toast.Show("Mode Fantôme actif : Vigie n'écrit rien sur le disque, cette action est désactivée.", ToastKind.Warn); return; }
            var problem = Read(out var spec);
            if (problem != null) { Toast.Show(problem, ToastKind.Error); return; }

            var os = Picked;
            string image = null;
            // La progression s'affiche ici : le tiroir de la Boîte noire masquerait l'écran de la VM qui va s'ouvrir.
            var entry = _entry = Journal.Begin("Création de la VM " + spec.Name, true, false);
            SetBusy(true);
            try
            {
                if (!os.LocalIso)
                {
                    WorkText.Text = os.Cloud ? "Préparation de l'image officielle…" : "Préparation de l'ISO officiel…";
                    _clock.Restart();
                    // Une image cloud n'est que lue pour produire le disque : elle reste dans le Hangar, même sur un disque amovible.
                    var file = await Hangar.GetIso(os, os.Cloud ? null : spec.Folder, entry.Append, entry.Cancel.Token, new Progress<(long Got, long Total)>(ShowDownload));
                    if (!os.Cloud) spec.Iso = file;
                    else image = file;
                    _clock.Stop();
                }
                entry.Cancel.Token.ThrowIfCancellationRequested();
                Guid? id;
                if (os.Cloud)
                {
                    WorkText.Text = "Conversion de l'image en disque de VM…";
                    WorkBar.Value = 0;
                    id = await CloudVm.Create(spec, image, entry.Append, new Progress<double>(v => WorkBar.Value = v), entry.Cancel.Token);
                }
                else
                {
                    WorkText.Text = "Création de la VM…";
                    WorkBar.Value = 1;
                    CancelBtn.IsEnabled = false;
                    id = await HyperV.Create(spec, entry.Append);
                }
                entry.Level = id != null ? JournalLevel.Success : JournalLevel.Error;
                if (id == null) { Toast.Show("La VM n'a pas pu être créée, voir la Boîte noire.", ToastKind.Error); return; }
                Created?.Invoke(id.Value);
            }
            catch (OperationCanceledException)
            {
                entry.Append("Interrompu.");
                entry.Level = JournalLevel.Warning;
            }
            catch (Exception ex) when (ex is IsoRefused || ex is ArgumentException || ex is IOException || ex is UnauthorizedAccessException || ex is InvalidDataException)
            {
                entry.Append(ex.Message);
                entry.Level = JournalLevel.Error;
                Toast.Show(ex.Message, ToastKind.Error);
            }
            finally
            {
                _clock.Stop();
                SetBusy(false);
            }
        }

        private void SetBusy(bool on)
        {
            _running = on;
            Form.IsEnabled = Systems.IsEnabled = CloseBtn.IsEnabled = !on;
            CreateBtn.IsEnabled = !on && Picked != null;
            CreateBtn.Visibility = Note.Visibility = on ? Visibility.Collapsed : Visibility.Visible;
            Work.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
            CancelBtn.IsEnabled = true;
            WorkBar.Value = 0;
        }

        private void ShowDownload((long Got, long Total) p)
        {
            if (!_clock.IsRunning) return; // un rapport peut arriver après la fin du téléchargement
            var rate = p.Got / Math.Max(_clock.Elapsed.TotalSeconds, 0.1);
            if (p.Total <= 0) { WorkText.Text = "Téléchargement : " + Fmt.Size(p.Got) + ", " + Fmt.Rate(rate); return; }
            var rest = (p.Total - p.Got) / Math.Max(rate, 1);
            WorkBar.Value = (double)p.Got / p.Total;
            WorkText.Text = "Téléchargement : " + Fmt.Size(p.Got) + " sur " + Fmt.Size(p.Total) + ", " + Fmt.Rate(rate) + ", reste "
                + (rest < 60 ? "moins d'une minute" : Fmt.Span(TimeSpan.FromSeconds(rest)));
        }

        private void OnCancel(object s, RoutedEventArgs e)
        {
            _clock.Stop();
            CancelBtn.IsEnabled = false;
            WorkText.Text = "Annulation…";
            _entry?.Cancel.Cancel();
        }
    }
}

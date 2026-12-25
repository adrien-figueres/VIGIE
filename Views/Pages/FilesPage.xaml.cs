using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using Vigie.Core;
using Vigie.Visual;

namespace Vigie.Views.Pages
{
    public sealed class SectionRow
    {
        public string Name { get; set; }
        public string Size { get; set; }
        public string Flags { get; set; }
        public string Entropy { get; set; }
        public GridLength Bar { get; set; }
        public GridLength Rest { get; set; }
        public Brush Color { get; set; }
    }

    public sealed class DupRow : INotifyPropertyChanged
    {
        public bool IsHeader { get; set; }
        public string Text { get; set; }
        public string Right { get; set; }
        public FileForensics.DupGroup Group;
        public FileForensics.DupFile File;
        public Action Changed;

        private bool _sel;
        public bool Selected
        {
            get => _sel;
            set
            {
                if (_sel == value)
                {
                    return;
                }
                _sel = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Selected)));
                Changed?.Invoke();
            }
        }

        public event PropertyChangedEventHandler PropertyChanged;
    }

    public partial class FilesPage : UserControl, IPage, IFileDrop
    {
        /// <summary>Fichier à ouvrir au prochain affichage de la page (depuis la carte des disques).</summary>
        public static string PendingFile;

        private CancellationTokenSource _run, _dup;
        private BytePass _pass;
        private readonly DispatcherTimer _tick;
        private string _path, _sha256;
        private int _runId;
        private readonly Stopwatch _clock = new Stopwatch();
        private List<DupRow> _rows = new List<DupRow>();

        public FilesPage()
        {
            InitializeComponent();
            _tick = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(160) };
            _tick.Tick += (s, e) => PushPass(false);
            BuildIntelSources();
            BuildKeyCards();
        }

        public void OnEnter()
        {
            if (PendingFile == null)
            {
                return;
            }
            var p = PendingFile;
            PendingFile = null;
            Tabs.SelectedIndex = 0;
            Open(p);
        }

        // L'autopsie continue hors page : elle a été demandée, et la page garde le résultat.
        public void OnLeave() { }

        // ---------- Dépôt ----------

        private static string Dropped(DragEventArgs e)
            => e.Data.GetDataPresent(DataFormats.FileDrop) && e.Data.GetData(DataFormats.FileDrop) is string[] f && f.Length > 0 ? f[0] : null;

        private void OnDragOver(object s, DragEventArgs e)
        {
            var p = Dropped(e);
            e.Effects = p != null ? DragDropEffects.Copy : DragDropEffects.None;
            e.Handled = true;
            if (p != null && Tabs.SelectedIndex == 0)
            {
                DropOverlay.Visibility = Visibility.Visible;
            }
        }

        // Aussi levé en passant d'un enfant à l'autre : ne masquer qu'en sortant vraiment de la page.
        private void OnDragLeave(object s, DragEventArgs e)
        {
            var p = e.GetPosition(this);
            if (p.X <= 0 || p.Y <= 0 || p.X >= ActualWidth || p.Y >= ActualHeight)
            {
                DropOverlay.Visibility = Visibility.Collapsed;
            }
        }

        private void OnDrop(object s, DragEventArgs e)
        {
            DropOverlay.Visibility = Visibility.Collapsed;
            e.Handled = true;
            var p = Dropped(e);
            if (p != null)
            {
                AcceptFile(p);
            }
        }

        /// <summary>Un dossier part à la chasse aux doublons, un fichier à l'autopsie.</summary>
        public void AcceptFile(string p)
        {
            if (Directory.Exists(p))
            {
                DupRoot.Text = p;
                Tabs.SelectedIndex = 1;
                return;
            }
            if (Tabs.SelectedIndex != 0)
            {
                Tabs.SelectedIndex = 0;
            }
            Open(p);
        }

        private void OnBrowse(object s, RoutedEventArgs e)
        {
            var d = new OpenFileDialog { Title = "Fichier à autopsier", CheckFileExists = true, DereferenceLinks = false, ValidateNames = false, Filter = "Tous les fichiers|*.*" };
            if (d.ShowDialog(Window.GetWindow(this)) == true)
            {
                Open(d.FileName);
            }
        }

        private void OnStop(object s, RoutedEventArgs e) => _run?.Cancel();

        // ---------- Autopsie ----------

        /// <summary>Lance l'analyse. Chaque volet arrive quand il est prêt ; l'interface ne l'attend jamais.</summary>
        public async void Open(string path)
        {
            if (!File.Exists(path))
            {
                Toast.Show("Fichier introuvable.", ToastKind.Warn);
                return;
            }

            _run?.Cancel();
            _run = new CancellationTokenSource();
            var ct = _run.Token;
            var id = ++_runId;
            _path = path;
            _sha256 = null;
            ResetReport(path);
            Journal.Note("Autopsie de fichier", path);

            PeReport pe = null;
            TypeReport type = null;
            var pass = new BytePass();
            _pass = pass;
            _clock.Restart();
            _tick.Start();

            var byteTask = FileForensics.RunPass(path, pass, ct);

            try
            {
                var identity = await Task.Run(() => FileForensics.ReadIdentity(path), ct);
                if (id != _runId)
                {
                    return;
                }
                FillIdentity(identity);

                _ = FillSide(path, id, ct);

                pe = await Task.Run(() => FileForensics.ParsePe(path, ct), ct);
                if (id != _runId)
                {
                    return;
                }
                type = await Task.Run(() => FileForensics.Identify(path, pe), ct);
                if (id != _runId)
                {
                    return;
                }
                FillType(type);
                if (pe != null)
                {
                    FillPe(pe);
                }

                var sig = await FileForensics.ReadSignature(path, pe, type.Family, ct);
                if (id != _runId)
                {
                    return;
                }
                FillSignature(sig);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                if (id == _runId)
                {
                    TypeMsg.Text = "Lecture impossible : " + ex.Message;
                    Add(SigRows, "État", "Indisponible");
                }
            }
            catch (Exception ex)
            {
                Journal.Note("Autopsie : volet en échec", ex.ToString(), JournalLevel.Warning);
            }

            try
            {
                await byteTask;
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                if (id == _runId)
                {
                    PassText.Text = "Lecture interrompue : " + ex.Message;
                }
            }

            if (id != _runId)
            {
                return;
            }
            _tick.Stop();
            PushPass(true);
            StopBtn.Visibility = Visibility.Collapsed;
            if (TypeName.Text.EndsWith("…", StringComparison.Ordinal))
            {
                TypeName.Text = "Non identifié";
            }
            foreach (var host in new Panel[] { SigRows, ZoneRows, LockRows })
            {
                if (host.Children.Count == 1 && host.Children[0] is TextBlock pending && pending.Text.EndsWith("…", StringComparison.Ordinal))
                {
                    pending.Text = "Non lu.";
                }
            }

            if (pass.Sha256 == null)
            {
                if (ct.IsCancellationRequested)
                {
                    PassText.Text = "Interrompu à " + Fmt.Size(pass.BytesDone);
                }
                Hash(null, null, null);
            }
            else
            {
                PassRow.Visibility = Visibility.Collapsed;
                Hash(pass.Md5, pass.Sha1, pass.Sha256);
                _sha256 = pass.Sha256;
                VtBtn.IsEnabled = _sha256 != null;
                IntelBtn.IsEnabled = _sha256 != null;
                FillStrings();
            }
        }

        private async Task FillSide(string path, int id, CancellationToken ct)
        {
            try
            {
                var (streams, zone) = await Task.Run(() => (FileForensics.ListStreams(path), FileForensics.ReadZone(path)), ct);
                if (id != _runId)
                {
                    return;
                }
                FillZone(streams, zone);
                await FillLocks(path, id, ct);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                Journal.Note("Autopsie : flux ou verrous indisponibles", ex.Message, JournalLevel.Warning);
            }
        }

        private async Task FillLocks(string path, int id, CancellationToken ct)
        {
            var locks = await Task.Run(() => FileForensics.WhoLocks(path), ct);
            if (id != _runId)
            {
                return;
            }
            LockRows.Children.Clear();
            LockBtn.Visibility = locks.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            if (locks.Count == 0)
            {
                Note(LockRows, "Aucun processus ne le retient.");
            }
            foreach (var l in locks)
            {
                Note(LockRows, l.Label, "T.Body");
            }
        }

        private void ResetReport(string path)
        {
            DropZone.Visibility = Visibility.Collapsed;
            Report.Visibility = Visibility.Visible;
            Report.ScrollToTop();
            FileName.Text = Path.GetFileName(path);
            FilePath.Text = path;
            FilePath.ToolTip = path;
            TypeName.Text = "Identification…";
            TypeMsg.Text = "";
            TypeChip.SetResourceReference(Border.BackgroundProperty, "B.PanelHi");
            TypeName.SetResourceReference(TextBlock.ForegroundProperty, "B.Text");
            StopBtn.Visibility = Visibility.Visible;
            PassRow.Visibility = Visibility.Visible;
            PassBar.Value = 0;
            PassText.Text = "";
            Bytes.Reset();
            IdentityRows.Children.Clear();
            HashRows.Children.Clear();
            SigRows.Children.Clear();
            ZoneRows.Children.Clear();
            LockRows.Children.Clear();
            LockBtn.Visibility = Visibility.Collapsed;
            PeCard.Visibility = Visibility.Collapsed;
            VtBtn.IsEnabled = false;
            ResetIntel();
            Note(HashRows, "MD5, SHA-1 et SHA-256 en cours de calcul…");
            Note(SigRows, "Vérification en cours…");
            Note(ZoneRows, "Lecture en cours…");
            Note(LockRows, "Recherche en cours…");
            StrInfo.Text = "Extraction pendant la lecture du fichier…";
            StrList.ItemsSource = null;
        }

        private void PushPass(bool final)
        {
            var p = _pass;
            if (p == null)
            {
                return;
            }
            Bytes.SetData(p.Entropy, p.BlocksDone, p.BlockSize, p.Total, p.Histogram);
            if (p.Total <= 0)
            {
                return;
            }
            PassBar.Value = (double)p.BytesDone / p.Total;
            if (final)
            {
                return;
            }
            var rate = p.BytesDone / Math.Max(.05, _clock.Elapsed.TotalSeconds);
            PassText.Text = Fmt.Size(p.BytesDone) + " / " + Fmt.Size(p.Total) + " · " + Fmt.Rate(rate);
        }

        private void FillIdentity(Identity id)
        {
            IdentityRows.Children.Clear();
            Add(IdentityRows, "Taille", Fmt.Size(id.Size) + "  (" + id.Size.ToString("N0") + " octets)");
            Add(IdentityRows, "Créé le", id.Created.ToString("d MMM yyyy HH:mm:ss"));
            Add(IdentityRows, "Modifié le", id.Modified.ToString("d MMM yyyy HH:mm:ss"));
            Add(IdentityRows, "Dernier accès", id.Accessed.ToString("d MMM yyyy HH:mm:ss"));
            Add(IdentityRows, "Attributs", id.Attributes);
            Add(IdentityRows, "Propriétaire", id.Owner);
            Add(IdentityRows, "Société", id.Company);
            Add(IdentityRows, "Produit", id.Product);
            Add(IdentityRows, "Description", id.Description);
            Add(IdentityRows, "Version", id.Version);
            Add(IdentityRows, "Nom d'origine", id.OriginalName);
            Add(IdentityRows, "Copyright", id.Copyright);
            if (id.Created > id.Modified.AddSeconds(2))
            {
                Note(IdentityRows, "Créé après sa dernière modification : fichier copié ou dates retouchées.");
            }
        }

        private void FillType(TypeReport t)
        {
            TypeName.Text = t.Name;
            TypeMsg.Text = t.Message;
            var key = t.Level == HintLevel.Bad ? "B.Bad" : t.Level == HintLevel.Warn ? "B.Warn" : "B.Accent";
            var soft = t.Level == HintLevel.Bad ? "B.BadSoft" : t.Level == HintLevel.Warn ? "B.WarnSoft" : "B.AccentSoft";
            TypeChip.SetResourceReference(Border.BackgroundProperty, soft);
            TypeName.SetResourceReference(TextBlock.ForegroundProperty, key);
            if (t.Level == HintLevel.Info)
            {
                TypeMsg.SetResourceReference(TextBlock.ForegroundProperty, "B.Dim");
            }
            else
            {
                TypeMsg.SetResourceReference(TextBlock.ForegroundProperty, key);
            }
        }

        private void FillPe(PeReport pe)
        {
            PeRows.Children.Clear();
            Add(PeRows, "Architecture", pe.Machine + (pe.IsDotNet ? ", .NET" : ""));
            Add(PeRows, "Type", pe.Kind);
            Add(PeRows, "Sous-système", pe.Subsystem);
            Add(PeRows, "Compilé le", pe.Timestamp);
            Add(PeRows, "Éditeur de liens", pe.Linker);
            Add(PeRows, "Protections", pe.Protections);

            var ramp = new Func<double, Brush>(e => ThemeManager.Brush(ByteMap.Ramp(e)));
            SectionList.ItemsSource = pe.Sections.Select(s => new SectionRow
            {
                Name = s.Name.Length == 0 ? "(sans nom)" : s.Name,
                Size = Fmt.Size(s.RawSize),
                Flags = s.Flags,
                Entropy = s.Entropy.ToString("0.00"),
                Bar = new GridLength(Math.Max(.01, s.Entropy), GridUnitType.Star),
                Rest = new GridLength(Math.Max(.01, 8 - s.Entropy), GridUnitType.Star),
                Color = ramp(s.Entropy)
            }).ToList();

            HintList.ItemsSource = pe.Hints.OrderByDescending(h => h.Level).ToList();
            HintsNone.Visibility = pe.Hints.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

            var funcs = pe.Imports.Sum(i => i.Functions.Count);
            ImportTitle.Text = "IMPORTS · " + pe.Imports.Count + " DLL · " + funcs + " FONCTIONS";
            DllList.ItemsSource = pe.Imports.OrderByDescending(i => i.Suspicious).ThenBy(i => i.Dll, StringComparer.OrdinalIgnoreCase).ToList();
            if (DllList.Items.Count > 0)
            {
                DllList.SelectedIndex = 0;
            }
            else
            {
                FnList.ItemsSource = new[] { "Aucun import déclaré" };
            }

            Bytes.SetMarks(pe.Sections.Where(s => s.RawSize > 0).Select(s => new ByteMap.Mark { Label = s.Name, Offset = s.RawOffset, Size = s.RawSize }).ToList());
            PeCard.Visibility = Visibility.Visible;
        }

        private void OnDllPick(object s, SelectionChangedEventArgs e)
        {
            if (DllList.SelectedItem is PeImport i)
            {
                FnList.ItemsSource = i.Functions.OrderByDescending(FileForensics.IsSuspect).ThenBy(f => f, StringComparer.OrdinalIgnoreCase)
                    .Select(f => FileForensics.IsSuspect(f) ? "! " + f : f).ToList();
            }
        }

        private void FillSignature(SignatureReport r)
        {
            SigRows.Children.Clear();
            var row = Add(SigRows, "État", r.Status);
            if (row != null)
            {
                row.SetResourceReference(TextBlock.ForegroundProperty, !r.Applicable ? "B.Dim" : r.Level == HintLevel.Bad ? "B.Bad" : r.Level == HintLevel.Warn ? "B.Warn" : "B.Good");
                row.FontWeight = FontWeights.SemiBold;
            }
            Add(SigRows, "Signataire", r.Subject);
            Add(SigRows, "Émetteur", r.Issuer);
            Add(SigRows, "Validité", r.Validity);
            Add(SigRows, "Type", r.Kind);
            Add(SigRows, "Signé le", r.SignedAt);
            Add(SigRows, "Horodaté par", r.TimeStamper);
            if (r.Thumbprint?.Length > 0)
            {
                Add(SigRows, "Empreinte", r.Thumbprint, true);
            }
            if (!string.IsNullOrEmpty(r.Detail) && r.Status != "Signature valide")
            {
                Note(SigRows, r.Detail);
            }
            else if (r.Status == "Signature valide" && r.TimeStamper == null)
            {
                Note(SigRows, "Pas de contre-signature d'horodatage : la signature expirera avec le certificat.");
            }
        }

        private void FillZone(List<StreamEntry> streams, ZoneReport z)
        {
            ZoneRows.Children.Clear();
            if (z != null)
            {
                var r = Add(ZoneRows, "Zone", z.ZoneName + (z.ZoneId >= 0 ? " (ZoneId " + z.ZoneId + ")" : ""));
                if (r != null && z.ZoneId >= 3)
                {
                    r.SetResourceReference(TextBlock.ForegroundProperty, "B.Warn");
                }
                Add(ZoneRows, "Téléchargé depuis", z.HostUrl, true);
                Add(ZoneRows, "Page d'origine", z.ReferrerUrl, true);
                if (z.HostUrl == null && z.ReferrerUrl == null)
                {
                    Note(ZoneRows, "Le marquage ne précise pas d'adresse.");
                }
            }
            else
            {
                Note(ZoneRows, "Pas de marque de provenance (Zone.Identifier).");
            }

            var others = streams.Where(s => !s.Name.Equals("Zone.Identifier", StringComparison.OrdinalIgnoreCase)).ToList();
            foreach (var s in others)
            {
                Add(ZoneRows, "Flux caché", s.Name + " · " + s.SizeText, true);
            }
            if (others.Count > 0)
            {
                Note(ZoneRows, "Un flux alternatif n'apparaît ni dans l'Explorateur ni dans la taille du fichier.");
            }
            else
            {
                Note(ZoneRows, "Aucun autre flux NTFS.");
            }
        }

        private void Hash(string md5, string sha1, string sha256)
        {
            HashRows.Children.Clear();
            if (md5 == null)
            {
                Note(HashRows, "Calcul interrompu.");
                return;
            }
            HashRow("MD5", md5);
            HashRow("SHA-1", sha1);
            HashRow("SHA-256", sha256);
        }

        private void HashRow(string label, string value)
        {
            var g = new Grid { Margin = new Thickness(0, 0, 0, 6) };
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(58) });
            g.ColumnDefinitions.Add(new ColumnDefinition());
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var l = new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center };
            l.SetResourceReference(StyleProperty, "T.Label");
            var v = new TextBlock { Text = value, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
            v.SetResourceReference(StyleProperty, "T.Mono");
            v.TextWrapping = TextWrapping.Wrap;
            v.FontSize = 11.5;
            Grid.SetColumn(v, 1);
            var b = new Button { Content = "", Padding = new Thickness(6), ToolTip = "Copier " + label };
            b.SetResourceReference(StyleProperty, "Btn.Icon");
            b.Padding = new Thickness(6);
            b.Click += (s, e) => Copy(value, label + " copié.");
            Grid.SetColumn(b, 2);
            g.Children.Add(l);
            g.Children.Add(v);
            g.Children.Add(b);
            HashRows.Children.Add(g);
        }

        private static void Copy(string text, string msg)
        {
            try
            {
                Clipboard.SetText(text);
                Toast.Show(msg, ToastKind.Success);
            }
            catch (System.Runtime.InteropServices.COMException)
            {
                Toast.Show("Presse-papiers occupé, réessayez.", ToastKind.Warn);
            }
        }

        private void OnVirusTotal(object s, RoutedEventArgs e)
        {
            if (_sha256 == null)
            {
                return;
            }
            try
            {
                // Seule l'empreinte part dans l'URL, et seulement sur ce clic.
                Process.Start(new ProcessStartInfo("https://www.virustotal.com/gui/file/" + _sha256) { UseShellExecute = true });
                Journal.Note("VirusTotal ouvert", "Empreinte seule : " + _sha256);
            }
            catch (Exception ex)
            {
                Toast.Show("Navigateur introuvable : " + ex.Message, ToastKind.Warn);
            }
        }

        // ---------- Réputation en ligne ----------

        private CancellationTokenSource _intel;
        private readonly List<IntelResult> _results = new List<IntelResult>();
        private readonly Dictionary<string, CheckBox> _sourceChecks = new Dictionary<string, CheckBox>();

        private void BuildIntelSources()
        {
            foreach (var src in ThreatIntel.Sources)
            {
                var c = new CheckBox { Content = src.Name, IsChecked = ApiVault.Has(src.Id), Margin = new Thickness(0, 0, 16, 4), FontSize = 12.5 };
                _sourceChecks[src.Id] = c;
                IntelSources.Children.Add(c);
            }
        }

        private void ResetIntel()
        {
            _intel?.Cancel();
            _results.Clear();
            IntelBtn.IsEnabled = false;
            UploadBtn.IsEnabled = true;
            IntelRows.Children.Clear();
            IntelSummary.Visibility = Visibility.Collapsed;
            IntelStatus.Visibility = Visibility.Collapsed;
            UploadRow.Visibility = Visibility.Collapsed;
            IntelStop.Visibility = Visibility.Collapsed;
        }

        private void OnGoKeys(object s, RoutedEventArgs e) => Tabs.SelectedIndex = 2;

        private void OnIntelStop(object s, RoutedEventArgs e) => _intel?.Cancel();

        private void SetIntelBusy(bool busy, string status = null)
        {
            IntelBtn.IsEnabled = !busy && _sha256 != null;
            UploadBtn.IsEnabled = !busy;
            IntelStop.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
            IntelStatus.Text = status ?? "";
            IntelStatus.Visibility = string.IsNullOrEmpty(status) ? Visibility.Collapsed : Visibility.Visible;
        }

        private async void OnIntel(object s, RoutedEventArgs e)
        {
            var hash = _sha256;
            if (hash == null)
            {
                return;
            }
            var chosen = ThreatIntel.Sources.Where(x => _sourceChecks[x.Id].IsChecked == true).ToList();
            if (chosen.Count == 0)
            {
                Toast.Show("Cochez au moins une source, ou ajoutez une clé.", ToastKind.Warn);
                return;
            }

            var id = _runId;
            var cts = _intel = new CancellationTokenSource();
            _results.Clear();
            ShowIntel();
            SetIntelBusy(true, "Interrogation de " + chosen.Count + " source(s)…");
            try
            {
                await Task.WhenAll(chosen.Select(async src =>
                {
                    var r = await ThreatIntel.Lookup(src, hash, cts.Token);
                    if (id != _runId)
                    {
                        return;
                    }
                    _results.Add(r);
                    ShowIntel();
                }));
                if (id == _runId)
                {
                    SetIntelBusy(false);
                }
            }
            catch (OperationCanceledException)
            {
                if (id == _runId)
                {
                    SetIntelBusy(false, "Recherche interrompue.");
                }
            }
        }

        private void ShowIntel()
        {
            IntelRows.Children.Clear();
            foreach (var r in ThreatIntel.Sources.Select(x => _results.FirstOrDefault(y => y.Source == x)).Where(x => x != null))
            {
                IntelRows.Children.Add(IntelRow(r));
            }
            IntelSummary.Text = ThreatIntel.Summary(_results);
            IntelSummary.Visibility = _results.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

            var vt = _results.FirstOrDefault(x => x.Source == ThreatIntel.VirusTotal);
            var offer = vt != null && vt.State == IntelState.Unknown && _path != null && File.Exists(_path);
            UploadRow.Visibility = offer ? Visibility.Visible : Visibility.Collapsed;
            if (!offer)
            {
                return;
            }
            var fits = new FileInfo(_path).Length <= ThreatIntel.MaxUpload;
            UploadBtn.Visibility = fits ? Visibility.Visible : Visibility.Collapsed;
            UploadNote.Text = fits
                ? "VirusTotal ne connaît pas ce fichier. L'envoyer le rendrait accessible à des tiers : jamais de document interne, confidentiel ou personnel."
                : "VirusTotal ne connaît pas ce fichier, et il dépasse la limite d'envoi de " + Fmt.Size(ThreatIntel.MaxUpload) + ".";
        }

        private static string StateBrush(IntelState st)
        {
            switch (st)
            {
                case IntelState.Detected: return "B.Bad";
                case IntelState.NoDetection:
                case IntelState.Unknown:
                case IntelState.Pending: return "B.Dim";
                default: return "B.Warn";
            }
        }

        private UIElement IntelRow(IntelResult r)
        {
            var box = new StackPanel { Margin = new Thickness(0, 4, 0, 6) };
            var g = new Grid();
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(150) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(70) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(170) });
            g.ColumnDefinitions.Add(new ColumnDefinition());
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var name = new TextBlock { Text = r.Source.Name, VerticalAlignment = VerticalAlignment.Center };
            name.SetResourceReference(StyleProperty, "T.Body");
            name.FontSize = 12.5;
            name.FontWeight = FontWeights.SemiBold;
            g.Children.Add(name);

            var score = new TextBlock { Text = r.Score, VerticalAlignment = VerticalAlignment.Center };
            score.SetResourceReference(StyleProperty, "T.Mono");
            score.FontSize = 12;
            Grid.SetColumn(score, 1);
            g.Children.Add(score);

            var chip = new Border { HorizontalAlignment = HorizontalAlignment.Left };
            chip.SetResourceReference(StyleProperty, "Chip");
            var verdict = new TextBlock { Text = ThreatIntel.Label(r.State), FontSize = 12, FontWeight = FontWeights.SemiBold };
            verdict.SetResourceReference(TextBlock.ForegroundProperty, StateBrush(r.State));
            chip.Child = verdict;
            Grid.SetColumn(chip, 2);
            g.Children.Add(chip);

            var date = new TextBlock { Text = r.Date ?? "", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 8, 0) };
            date.SetResourceReference(StyleProperty, "T.Sub");
            date.FontSize = 11.5;
            Grid.SetColumn(date, 3);
            g.Children.Add(date);

            if (r.ReportUrl != null)
            {
                var link = new Button { Content = "Rapport", ToolTip = r.ReportUrl };
                link.SetResourceReference(StyleProperty, "Btn.Ghost");
                link.Padding = new Thickness(8, 2, 8, 2);
                link.FontSize = 12;
                link.Click += (s, e) => OpenUrl(r.ReportUrl);
                Grid.SetColumn(link, 4);
                g.Children.Add(link);
            }
            box.Children.Add(g);

            if (!string.IsNullOrEmpty(r.Detail))
            {
                Note(box, r.Detail);
            }
            if (r.Names.Count > 0)
            {
                Note(box, "Noms connus : " + string.Join(", ", r.Names.Take(6)) + (r.Names.Count > 6 ? "…" : ""));
            }
            if (r.Hits.Count > 0)
            {
                var hits = new TextBlock { Text = string.Join("\n", r.Hits), Visibility = Visibility.Collapsed };
                hits.SetResourceReference(StyleProperty, "T.Mono");
                hits.FontSize = 11.5;
                hits.TextWrapping = TextWrapping.Wrap;
                var more = new Button { Content = "Voir " + r.Hits.Count + " détail(s)", HorizontalAlignment = HorizontalAlignment.Left };
                more.SetResourceReference(StyleProperty, "Btn.Ghost");
                more.Padding = new Thickness(8, 2, 8, 2);
                more.FontSize = 12;
                more.Click += (s, e) => hits.Visibility = hits.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
                box.Children.Add(more);
                box.Children.Add(hits);
            }
            return box;
        }

        private static void OpenUrl(string url)
        {
            try
            {
                Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                Toast.Show("Navigateur introuvable : " + ex.Message, ToastKind.Warn);
            }
        }

        private async void OnUpload(object s, RoutedEventArgs e)
        {
            var path = _path;
            var hash = _sha256;
            if (path == null || hash == null || !File.Exists(path))
            {
                return;
            }
            var size = new FileInfo(path).Length;
            if (size > ThreatIntel.MaxUpload)
            {
                return;
            }
            var go = await Dlg.Confirm("Envoyer ce fichier à VirusTotal",
                "« " + Path.GetFileName(path) + " » (" + Fmt.Size(size) + ") va quitter ce poste.\n\n" +
                "Il deviendra accessible à des tiers : les abonnés de VirusTotal peuvent le télécharger, et l'envoi ne se retire pas.\n\n" +
                "N'envoyez jamais un document interne, confidentiel ou personnel. Le nom du fichier n'est pas transmis, son contenu si.",
                "Envoyer quand même", Risk.Danger);
            if (!go || path != _path)
            {
                return;
            }

            var id = _runId;
            var cts = _intel = new CancellationTokenSource();
            Journal.Note("Envoi de fichier confirmé : VirusTotal", path + "\nSHA-256 : " + hash, JournalLevel.Warning);
            SetIntelBusy(true, "Préparation de l'envoi…");
            try
            {
                var r = await ThreatIntel.UploadToVirusTotal(path, hash, t => Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (id == _runId)
                    {
                        SetIntelBusy(true, t);
                    }
                })), cts.Token);
                if (id != _runId)
                {
                    return;
                }
                _results.RemoveAll(x => x.Source == ThreatIntel.VirusTotal);
                _results.Add(r);
                ShowIntel();
                SetIntelBusy(false);
            }
            catch (OperationCanceledException)
            {
                // L'envoi peut déjà être parti : le dire plutôt que laisser croire qu'il est annulé.
                if (id == _runId)
                {
                    SetIntelBusy(false, "Suivi interrompu. Si l'envoi était terminé, le fichier reste chez VirusTotal.");
                }
            }
        }

        // ---------- Clés API ----------

        private void BuildKeyCards()
        {
            foreach (var src in ThreatIntel.Sources)
            {
                var card = new Border { Margin = new Thickness(0, 10, 0, 0) };
                card.SetResourceReference(StyleProperty, "Glass");
                var body = new StackPanel();
                card.Child = body;

                var head = new Grid { Margin = new Thickness(0, 0, 0, 4) };
                var title = new TextBlock { Text = src.Name };
                title.SetResourceReference(StyleProperty, "T.H2");
                head.Children.Add(title);
                var page = KeyButton("Btn.Ghost", "Obtenir une clé");
                page.HorizontalAlignment = HorizontalAlignment.Right;
                page.Margin = new Thickness(0);
                page.ToolTip = src.KeyPage;
                page.Click += (s, e) => OpenUrl(src.KeyPage);
                head.Children.Add(page);
                body.Children.Add(head);

                var notes = new TextBlock { Text = src.Notes };
                notes.SetResourceReference(StyleProperty, "T.Sub");
                notes.FontSize = 12;
                notes.TextWrapping = TextWrapping.Wrap;
                body.Children.Add(notes);

                var input = new PasswordBox { Padding = new Thickness(8, 5, 8, 5), Margin = new Thickness(0, 8, 0, 8), BorderThickness = new Thickness(1) };
                input.SetResourceReference(Control.BackgroundProperty, "B.Input");
                input.SetResourceReference(Control.ForegroundProperty, "B.Text");
                input.SetResourceReference(Control.BorderBrushProperty, "B.Stroke");
                input.SetResourceReference(PasswordBox.CaretBrushProperty, "B.Text");
                body.Children.Add(input);

                var remember = new CheckBox
                {
                    Content = "Mémoriser sur ce compte",
                    FontSize = 12.5,
                    IsChecked = ApiVault.IsRemembered(src.Id),
                    IsEnabled = ApiVault.CanRemember,
                    ToolTip = ApiVault.CanRemember ? "Chiffrée par DPAPI pour ce compte, sur ce PC." : "Indisponible en mode Fantôme ou sur un support en lecture seule."
                };
                ToolTipService.SetShowOnDisabled(remember, true);
                body.Children.Add(remember);

                var state = new TextBlock { Margin = new Thickness(0, 8, 0, 8) };
                state.SetResourceReference(StyleProperty, "T.Sub");
                state.FontSize = 12;
                body.Children.Add(state);
                void Refresh() => state.Text =
                    ApiVault.IsUnreadable(src.Id) ? "Clé mémorisée illisible ici : elle a été chiffrée par un autre compte ou un autre PC."
                    : ApiVault.IsRemembered(src.Id) ? "Clé mémorisée sur ce compte."
                    : ApiVault.Has(src.Id) ? "Clé en mémoire pour cette session."
                    : "Aucune clé.";
                Refresh();

                var row = new StackPanel { Orientation = Orientation.Horizontal };
                var save = KeyButton("Btn.Primary", "Enregistrer");
                var test = KeyButton("Btn", "Tester");
                var forget = KeyButton("Btn.Ghost", "Oublier");
                row.Children.Add(save);
                row.Children.Add(test);
                row.Children.Add(forget);
                body.Children.Add(row);

                save.Click += (s, e) =>
                {
                    var key = input.Password.Length > 0 ? input.Password : ApiVault.Get(src.Id);
                    if (key == null)
                    {
                        Toast.Show("Collez d'abord une clé.", ToastKind.Warn);
                        return;
                    }
                    var wanted = remember.IsChecked == true;
                    var err = ApiVault.Set(src.Id, key, wanted);
                    input.Clear();
                    if (err != null)
                    {
                        Toast.Show(err, ToastKind.Warn);
                    }
                    else
                    {
                        Toast.Show("Clé enregistrée.", ToastKind.Success);
                        Journal.Note("Clé API enregistrée : " + src.Name, wanted ? "Chiffrée pour ce compte." : "En mémoire pour la session.");
                        _sourceChecks[src.Id].IsChecked = true;
                    }
                    Refresh();
                };
                test.Click += async (s, e) =>
                {
                    test.IsEnabled = false;
                    state.Text = "Test en cours…";
                    try
                    {
                        var r = await ThreatIntel.TestKey(src, CancellationToken.None);
                        state.Text = r.State == IntelState.NoDetection ? r.Detail : ThreatIntel.Label(r.State) + " : " + r.Detail;
                    }
                    finally
                    {
                        test.IsEnabled = true;
                    }
                };
                forget.Click += async (s, e) =>
                {
                    if (!await Dlg.Confirm("Oublier cette clé", "La clé " + src.Name + " sera retirée de la mémoire et de ce compte.", "Oublier", Risk.Caution))
                    {
                        return;
                    }
                    ApiVault.Forget(src.Id);
                    input.Clear();
                    remember.IsChecked = false;
                    _sourceChecks[src.Id].IsChecked = false;
                    Journal.Note("Clé API oubliée : " + src.Name);
                    Refresh();
                };
                KeyCards.Children.Add(card);
            }
        }

        private static Button KeyButton(string style, string text)
        {
            var b = new Button { Content = text };
            b.SetResourceReference(StyleProperty, style);
            b.Padding = new Thickness(10, 4, 10, 4);
            b.FontSize = 12;
            b.Margin = new Thickness(0, 0, 6, 0);
            return b;
        }

        private void FillStrings()
        {
            var p = _pass;
            var info = p.StringCount.ToString("N0") + " chaînes de 6 caractères ou plus";
            info += " · " + p.Urls.Count + " URL · " + p.Ips.Count + " IP · " + p.Paths.Count + " chemins";
            if (p.StringsCapped)
            {
                info += " · limité aux premiers " + Fmt.Size(p.StringsLimit);
            }
            if (p.Strings.Count < p.StringCount)
            {
                info += " · liste plafonnée à " + p.Strings.Count + " uniques";
            }
            StrInfo.Text = info;
            ShowStrings();
        }

        private void OnStringsMode(object s, RoutedEventArgs e)
        {
            if (IsLoaded)
            {
                ShowStrings();
            }
        }

        private void ShowStrings()
        {
            var p = _pass;
            if (p == null || p.Sha256 == null)
            {
                return;
            }
            if (StrAll.IsChecked == true)
            {
                StrList.ItemsSource = p.Strings;
                return;
            }
            var l = p.Urls.Concat(p.Ips).Concat(p.Paths).ToList();
            StrList.ItemsSource = l.Count > 0 ? l : new List<string> { "Aucune URL, IP ou chemin dans ce fichier." };
        }

        private void OnCopyStrings(object s, RoutedEventArgs e)
        {
            var t = string.Join(Environment.NewLine, StrList.SelectedItems.Cast<object>().Select(x => x.ToString()));
            if (t.Length > 0)
            {
                Copy(t, "Chaînes copiées.");
            }
        }

        private void OnGoSystem(object s, RoutedEventArgs e) => Nav.Go("system");

        private void OnRecheckLocks(object s, RoutedEventArgs e)
        {
            if (_path != null)
            {
                _ = FillLocks(_path, _runId, CancellationToken.None);
            }
        }

        private TextBlock Add(Panel host, string key, string value, bool mono = false)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return null;
            }
            var g = new Grid { Margin = new Thickness(0, 0, 0, 5) };
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(116) });
            g.ColumnDefinitions.Add(new ColumnDefinition());
            var k = new TextBlock { Text = key };
            k.SetResourceReference(StyleProperty, "T.Sub");
            k.FontSize = 12;
            var v = new TextBlock { Text = value };
            v.SetResourceReference(StyleProperty, mono ? "T.Mono" : "T.Body");
            v.TextWrapping = TextWrapping.Wrap;
            v.FontSize = mono ? 11.5 : 12.5;
            Grid.SetColumn(v, 1);
            g.Children.Add(k);
            g.Children.Add(v);
            host.Children.Add(g);
            return v;
        }

        private void Note(Panel host, string text, string style = "T.Sub")
        {
            var t = new TextBlock { Text = text };
            t.SetResourceReference(StyleProperty, style);
            t.FontSize = 12;
            t.Margin = new Thickness(0, 0, 0, 4);
            host.Children.Add(t);
        }

        // ---------- Doublons ----------

        private void OnPickRoot(object s, RoutedEventArgs e) => _ = PickRoot();

        private async Task PickRoot()
        {
            string p = null;
            try
            {
                p = FolderPicker.Pick("Dossier où chercher les doublons", Hwnd(), DupRoot.Text.Trim());
            }
            catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException || ex is InvalidCastException)
            {
                p = await Dlg.Prompt("Dossier à examiner", "Chemin complet", DupRoot.Text);
            }
            if (!string.IsNullOrWhiteSpace(p))
            {
                DupRoot.Text = p.Trim();
            }
        }

        private async void OnDupStart(object s, RoutedEventArgs e)
        {
            var root = DupRoot.Text.Trim();
            if (root.Length == 0)
            {
                await PickRoot();
                root = DupRoot.Text.Trim();
            }
            if (root.Length == 0)
            {
                return;
            }
            if (!Directory.Exists(root))
            {
                Toast.Show("Dossier introuvable.", ToastKind.Warn);
                return;
            }

            _dup = new CancellationTokenSource();
            var ct = _dup.Token;
            DupStart.IsEnabled = false;
            DupCancel.Visibility = Visibility.Visible;
            DupProgressRow.Visibility = Visibility.Visible;
            DupBar.IsIndeterminate = true;
            DupBar.Value = 0;
            DupText.Text = "Passe 1 sur 3 : les tailles";
            DupEmpty.Visibility = Visibility.Collapsed;
            DupList.ItemsSource = null;
            DupSummary.Text = "";
            _rows = new List<DupRow>();
            UpdateDupButtons();
            var min = long.Parse((string)((ComboBoxItem)DupMin.SelectedItem).Tag);
            var ui = Dispatcher;
            var sw = Stopwatch.StartNew();
            var last = 0L;

            try
            {
                var r = await FileForensics.FindDuplicates(root, DupSystem.IsChecked == true, min, p =>
                {
                    lock (ui)
                    {
                        if (sw.ElapsedMilliseconds - last < 120)
                        {
                            return;
                        }
                        last = sw.ElapsedMilliseconds;
                    }
                    ui.BeginInvoke(new Action(() =>
                    {
                        DupBar.IsIndeterminate = p.Ratio < 0;
                        if (p.Ratio >= 0)
                        {
                            DupBar.Value = p.Ratio;
                        }
                        DupText.Text = "Passe " + p.Pass + " sur 3 : " + p.Text;
                    }));
                }, ct);
                ShowDuplicates(r);
                Journal.Note("Doublons : " + root, r.Scanned.ToString("N0") + " fichiers, " + r.Groups.Count + " groupes, "
                    + Fmt.Size(r.Groups.Sum(g => g.Recoverable)) + " récupérables" + (r.Canceled ? " (interrompu)" : ""), r.Canceled ? JournalLevel.Warning : JournalLevel.Success);
            }
            catch (Exception ex)
            {
                Journal.Note("Doublons : échec", ex.ToString(), JournalLevel.Error);
                Toast.Show("Recherche impossible : " + ex.Message, ToastKind.Error);
                DupEmpty.Visibility = Visibility.Visible;
            }
            finally
            {
                _dup = null;
                DupStart.IsEnabled = true;
                DupCancel.Visibility = Visibility.Collapsed;
                DupProgressRow.Visibility = Visibility.Collapsed;
                DupBar.IsIndeterminate = false;
            }
        }

        private void OnDupCancel(object s, RoutedEventArgs e) => _dup?.Cancel();

        private void ShowDuplicates(FileForensics.DupResult r)
        {
            _rows = new List<DupRow>();
            foreach (var g in r.Groups)
            {
                _rows.Add(new DupRow { IsHeader = true, Group = g, Text = g.Files.Count + " copies de " + Fmt.Size(g.Size) + " · " + g.Hash.Substring(0, 16) + "…", Right = Fmt.Size(g.Recoverable) + " récupérables" });
                foreach (var f in g.Files.OrderByDescending(x => x.Modified))
                {
                    _rows.Add(new DupRow { Group = g, File = f, Text = f.Path, Right = f.Modified.ToString("d MMM yyyy HH:mm"), Changed = UpdateDupButtons });
                }
            }
            DupList.ItemsSource = _rows;

            var notes = new List<string>();
            if (r.Denied > 0)
            {
                notes.Add(r.Denied + " dossiers refusés");
            }
            if (r.Unreadable > 0)
            {
                notes.Add(r.Unreadable + " fichiers illisibles");
            }
            if (r.HardLinks > 0)
            {
                notes.Add(r.HardLinks + " liens durs écartés");
            }
            if (r.Canceled)
            {
                notes.Insert(0, "interrompu");
            }
            if (r.Groups.Count == 0)
            {
                DupEmptyTitle.Text = r.Canceled ? "Recherche interrompue" : "Aucun doublon";
                DupEmptySub.Text = r.Scanned.ToString("N0") + " fichiers examinés" + (notes.Count > 0 ? " · " + string.Join(" · ", notes) : "") + ".";
                DupEmpty.Visibility = Visibility.Visible;
            }
            _dupNotes = notes.Count > 0 ? "  ·  " + string.Join(" · ", notes) : "";
            _dupBase = r.Scanned.ToString("N0") + " fichiers · " + r.Groups.Count + " groupes · " + Fmt.Size(r.Groups.Sum(g => g.Recoverable)) + " récupérables";
            UpdateDupButtons();
        }

        private string _dupNotes = "", _dupBase = "";

        private void UpdateDupButtons()
        {
            var sel = _rows.Where(x => x.Selected).ToList();
            var bytes = sel.Sum(x => x.File.Size);
            DupKeep.IsEnabled = _rows.Count > 0;
            DupClear.IsEnabled = sel.Count > 0;
            DupRecycle.IsEnabled = sel.Count > 0;
            DupSummary.Text = _rows.Count == 0 ? "" : sel.Count > 0 ? sel.Count + " sélectionnés · " + Fmt.Size(bytes) + " à libérer" : _dupBase + _dupNotes;
        }

        private void OnKeepNewest(object s, RoutedEventArgs e)
        {
            foreach (var g in _rows.Where(x => !x.IsHeader).GroupBy(x => x.Group))
            {
                var keep = g.OrderByDescending(x => x.File.Modified).ThenBy(x => x.File.Path.Length).First();
                foreach (var r in g)
                {
                    r.Selected = r != keep;
                }
            }
        }

        private void OnClearSel(object s, RoutedEventArgs e)
        {
            foreach (var r in _rows)
            {
                if (!r.IsHeader)
                {
                    r.Selected = false;
                }
            }
        }

        private async void OnDupRecycle(object s, RoutedEventArgs e)
        {
            var selected = _rows.Where(x => x.Selected).ToList();
            // Dernier filet : un groupe doit garder au moins une copie, quoi qu'ait coché l'utilisateur.
            var whole = selected.GroupBy(x => x.Group).Where(g => g.Count() >= g.Key.Files.Count).ToList();
            if (whole.Count > 0)
            {
                Toast.Show(whole.Count + " groupe(s) entièrement cochés : gardez au moins une copie.", ToastKind.Warn);
                return;
            }

            var usable = new List<DupRow>();
            var changed = 0;
            foreach (var r in selected)
            {
                var ok = false;
                try
                {
                    var fi = new FileInfo(r.File.Path);
                    ok = fi.Exists && fi.Length == r.File.Size && Math.Abs((fi.LastWriteTime - r.File.Modified).TotalSeconds) < 2
                        && DiskScanner.Forbidden(r.File.Path) == null && r.File.Path.Length < 260;
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is PathTooLongException) { }
                if (ok)
                {
                    usable.Add(r);
                }
                else
                {
                    changed++;
                }
            }
            if (usable.Count == 0)
            {
                Toast.Show("Fichiers modifiés, protégés ou chemins trop longs depuis la recherche.", ToastKind.Warn);
                return;
            }

            var bytes = usable.Sum(x => x.File.Size);
            var msg = usable.Count + " fichiers (" + Fmt.Size(bytes) + ") iront à la Corbeille.\n\n" +
                string.Join("\n", usable.Take(6).Select(x => x.File.Path)) + (usable.Count > 6 ? "\n… et " + (usable.Count - 6) + " autres" : "") +
                (changed > 0 ? "\n\n" + changed + " écartés : modifiés, protégés ou chemin trop long." : "") +
                "\n\nSi Windows ne peut pas les recycler, il demandera avant de les détruire.";
            if (!await Dlg.Confirm("Supprimer les doublons", msg, "Mettre à la Corbeille", Risk.Danger))
            {
                return;
            }

            try
            {
                var paths = usable.Select(x => x.File.Path).ToList();
                var left = await DiskScanner.Recycle(paths, Hwnd());
                var gone = new HashSet<string>(paths.Except(left, StringComparer.OrdinalIgnoreCase), StringComparer.OrdinalIgnoreCase);
                var freed = usable.Where(x => gone.Contains(x.File.Path)).Sum(x => x.File.Size);
                Journal.Note("Doublons mis à la Corbeille", gone.Count + " fichiers, " + Fmt.Size(freed) + "\n" + string.Join("\n", gone), left.Count > 0 ? JournalLevel.Warning : JournalLevel.Success);
                Toast.Show(gone.Count + " fichiers à la Corbeille" + (left.Count > 0 ? ", " + left.Count + " restés en place." : "."), left.Count > 0 ? ToastKind.Warn : ToastKind.Success);

                foreach (var g in _rows.Where(x => x.IsHeader).Select(x => x.Group))
                {
                    g.Files.RemoveAll(f => gone.Contains(f.Path));
                }
                var result = new FileForensics.DupResult { Groups = _rows.Where(x => x.IsHeader).Select(x => x.Group).Where(g => g.Files.Count > 1).ToList() };
                ShowDuplicates(result);
            }
            catch (Exception ex)
            {
                Journal.Note("Corbeille : échec", ex.Message, JournalLevel.Error);
                Toast.Show("Échec : " + ex.Message, ToastKind.Error);
            }
        }

        private static IntPtr Hwnd()
        {
            var w = Application.Current?.MainWindow;
            return w == null ? IntPtr.Zero : new WindowInteropHelper(w).Handle;
        }
    }
}

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using Microsoft.Win32;
using Vigie.Core;
using Vigie.Core.Virt;
using Vigie.Visual;
using static Vigie.Views.Pages.PanelKit;

namespace Vigie.Views.Pages
{
    /// <summary>
    /// Catalogue d'applications prêtes à l'emploi : cartes, assistant de réglages expliqués, puis suivi des étapes comme chez un hébergeur.
    /// Toute la logique vit dans <see cref="AppDeploy"/> ; ce panneau ne fait que montrer et transmettre.
    /// </summary>
    public partial class AppsPanel : UserControl
    {
        private const string NewVmKey = "new";
        private const string All = "Toutes";
        /// <summary>Catégorie des systèmes WSL et VM du Hangar, fusionnés à ce catalogue.</summary>
        public const string SystemsCategory = "Systèmes WSL et VM";

        /// <summary>Contrôles de l'assistant ouvert, relus au moment de déployer.</summary>
        private sealed class Form
        {
            public AppEntry App;
            public ComboBox Target, Network;
            public TextBox Name, Port, User, Pass, Email, Cores, Mem, Disk, Cpus, MemMb, Image, Zone, Folder, Iso;
            public CheckBox Lan, Eula;
            public readonly Dictionary<string, FrameworkElement> Options = new Dictionary<string, FrameworkElement>();
            public StackPanel VmBox, DockerBox, Steps;
            public TextBlock TargetNote;
        }

        private readonly DispatcherTimer _clock = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        private readonly StringBuilder _log = new StringBuilder();
        private string _category = All;
        private AppEntry _picked;
        private Form _form;
        private DeployRun _run;
        private List<EngineRef> _machines = new List<EngineRef> { new EngineRef { Kind = EngineKind.Host, Name = "Hôte Windows" } };
        private List<VmSwitch> _switches = new List<VmSwitch>();
        private List<string> _vmNames = new List<string>();
        private bool _discovering;
        private TextBox _logBox;
        private StackPanel _stepsBox;
        private TextBlock _elapsed;

        public event Action<string> Summary;
        public event Action<string> OpenProject;
        public event Action<Guid> OpenVm;

        public AppsPanel()
        {
            InitializeComponent();
            _clock.Tick += (s, e) => ShowSteps();
            ShowCategories();
            ShowCards();
            ShowIntro();
        }

        /// <summary>Ouvre la catégorie des systèmes (WSL et VM) du catalogue commun.</summary>
        public void ShowSystems()
        {
            _category = SystemsCategory;
            ShowCategories();
            ShowCards();
        }

        public void Resume()
        {
            Summary?.Invoke(SummaryText());
            if (_category == SystemsCategory)
            {
                _ = Systems.Refresh();
            }
            _ = Discover();
        }

        private string SummaryText()
        {
            var text = AppCatalog.All.Count + " applications prêtes à déployer";
            if (_run == null)
            {
                return text;
            }
            if (!_run.Finished)
            {
                var i = _run.Steps.FindIndex(s => s.State == StepState.Running);
                return text + " · " + _run.Plan.App.Title + " en cours, étape " + (i + 1) + " sur " + _run.Steps.Count;
            }
            return text + " · " + _run.Plan.App.Title + (_run.Ok ? " déployée" : " : échec");
        }

        /// <summary>Machines Docker, réseaux et VM existantes : de quoi proposer une cible et refuser un nom déjà pris.</summary>
        private async Task Discover()
        {
            if (_discovering)
            {
                return;
            }
            _discovering = true;
            try
            {
                var found = await DockerPanel.Discover();
                _machines = found.Machines;
                if (await HyperV.Ready() == HvState.Ready)
                {
                    var net = found.Net ?? await VmNet.Read();
                    _vmNames = net.Vms.Select(v => v.Name).ToList();
                    _switches = net.Nets.Where(n => n.Kind != NetKind.Private).Select(n => new VmSwitch { Id = n.Id, Name = n.Name }).ToList();
                }
                if (_form != null && (_run == null || _run.Finished))
                {
                    FillTargets(_form);
                }
            }
            finally
            {
                _discovering = false;
            }
        }

        // ---------- Catalogue ----------

        private void ShowCategories()
        {
            Categories.Children.Clear();
            foreach (var c in new[] { All }.Concat(AppCatalog.Categories))
            {
                var count = c == All ? AppCatalog.All.Count : AppCatalog.All.Count(a => a.Category == c);
                var r = new RadioButton { Content = c + "  " + count, GroupName = "AppCategory", IsChecked = c == _category, Margin = new Thickness(0, 0, 6, 6) };
                var name = c;
                r.Checked += (s, e) =>
                {
                    _category = name;
                    ShowCards();
                };
                Categories.Children.Add(r);
            }
            var sys = new RadioButton
            {
                Content = SystemsCategory,
                GroupName = "AppCategory",
                IsChecked = _category == SystemsCategory,
                Margin = new Thickness(0, 0, 6, 6),
                ToolTip = "Distributions Linux pour WSL et systèmes pour VM Hyper-V (Linux, Windows, BSD), depuis leur image officielle contrôlée par empreinte. Vos systèmes installés sont dans l'onglet Flotte."
            };
            sys.Checked += (s, e) =>
            {
                _category = SystemsCategory;
                ShowCards();
                _ = Systems.Refresh();
            };
            Categories.Children.Add(sys);
        }

        private void OnSearch(object s, TextChangedEventArgs e) => ShowCards();

        private IEnumerable<AppEntry> Visible()
        {
            var q = (Search.Text ?? "").Trim().ToLowerInvariant();
            return AppCatalog.All.Where(a => (_category == All || a.Category == _category)
                && (q.Length == 0 || (a.Title + " " + a.Category + " " + a.Tagline + " " + a.Desc).ToLowerInvariant().Contains(q)));
        }

        private void ShowCards()
        {
            var systems = _category == SystemsCategory;
            AppsBody.Visibility = systems ? Visibility.Collapsed : Visibility.Visible;
            Systems.Visibility = systems ? Visibility.Visible : Visibility.Collapsed;
            Systems.Filter(Search.Text);
            if (systems)
            {
                return;
            }
            Cards.Children.Clear();
            foreach (var a in Visible())
            {
                Cards.Children.Add(CardFor(a));
            }
            if (Cards.Children.Count == 0)
            {
                Cards.Children.Add(Note("Aucune application ne correspond à cette recherche.", "T.Sub", 12));
            }
        }

        private static Brush Hex(string hex)
        {
            var b = (SolidColorBrush)new BrushConverter().ConvertFromString(hex);
            b.Freeze();
            return b;
        }

        private static ContentControl Badge(AppEntry a, double size = 38)
        {
            var badge = new ContentControl
            {
                Style = Style("OsBadge"),
                Content = a.Mark,
                Tag = a.Kind == AppKind.WindowsAd ? "windows" : null,
                Background = Hex(a.Back),
                Foreground = Hex(a.Fore),
                Width = size,
                Height = size,
                FontSize = size * 0.37,
                Padding = new Thickness(Math.Round(size * 0.16))
            };
            // Le vrai logo de l'éditeur remplace les initiales dès qu'il est arrivé.
            Logo.SetKey(badge, a.Id);
            return badge;
        }

        private Border CardFor(AppEntry a)
        {
            var picked = _picked == a;
            var card = new Border
            {
                Width = 248,
                Height = 138,
                Margin = new Thickness(0, 0, 10, 10),
                Padding = new Thickness(12),
                CornerRadius = new CornerRadius(12),
                Cursor = Cursors.Hand,
                BorderThickness = new Thickness(picked ? 2 : 1),
                Background = (Brush)FindResource("B.PanelHi"),
                BorderBrush = (Brush)FindResource(picked ? "B.Accent" : "B.Stroke"),
                ToolTip = a.Desc
            };
            var g = new Grid();
            g.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            g.RowDefinitions.Add(new RowDefinition());
            g.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            var head = new DockPanel();
            var badge = Badge(a);
            badge.Margin = new Thickness(0, 0, 10, 0);
            head.Children.Add(badge);
            var titles = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            titles.Children.Add(new TextBlock { Text = a.Title, Style = Style("T.Body"), FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });
            titles.Children.Add(new TextBlock { Text = a.Category, Style = Style("T.Label"), TextTrimming = TextTrimming.CharacterEllipsis });
            head.Children.Add(titles);
            g.Children.Add(head);

            var tag = new TextBlock { Text = a.Tagline, Style = Style("T.Sub"), TextWrapping = TextWrapping.Wrap, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 8, 0, 6) };
            Grid.SetRow(tag, 1);
            g.Children.Add(tag);

            var foot = new DockPanel();
            var kind = new Border { Style = Style("Chip"), Background = (Brush)FindResource(a.Kind == AppKind.Compose ? "B.AccentSoft" : "B.TrustSoft"), Child = new TextBlock { Text = a.KindText, Style = Style("T.Label"), Foreground = (Brush)FindResource(a.Kind == AppKind.Compose ? "B.Accent" : "B.Trust") } };
            foot.Children.Add(kind);
            foot.Children.Add(new TextBlock { Text = a.NeedText, Style = Style("T.Label"), HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(8, 0, 0, 0) });
            Grid.SetRow(foot, 2);
            g.Children.Add(foot);
            card.Child = g;

            card.MouseEnter += (s, e) =>
            {
                if (_picked != a)
                {
                    card.Background = (Brush)FindResource("B.Hover");
                }
            };
            card.MouseLeave += (s, e) => card.Background = (Brush)FindResource("B.PanelHi");
            card.MouseLeftButtonUp += (s, e) => Pick(a);
            return card;
        }

        public void Show(AppEntry a) => Pick(a);

        private void Pick(AppEntry a)
        {
            if (_run != null && !_run.Finished)
            {
                Toast.Show("Un déploiement est en cours : attendez sa fin ou interrompez-le.", ToastKind.Info);
                return;
            }
            _picked = a;
            _run = null;
            ShowCards();
            ShowForm(a);
        }

        // ---------- Accueil du panneau ----------

        private void ShowIntro()
        {
            Side.Children.Clear();
            Side.Children.Add(Head("Déployer en trois temps"));
            Side.Children.Add(Note("Comme chez un hébergeur, mais sur votre poste : rien ne part ailleurs que chez les éditeurs des logiciels."));
            Side.Children.Add(Step("1", "Choisissez", "Une application du catalogue, à gauche."));
            Side.Children.Add(Step("2", "Réglez", "Emplacement, compte administrateur, ports et ressources. Chaque réglage est expliqué au survol de ⓘ."));
            Side.Children.Add(Step("3", "Suivez", "Chaque étape s'affiche avec sa durée et son journal, jusqu'à l'adresse et aux accès de l'application."));
            Side.Children.Add(Note("Où tourne une application", "T.Label", 16));
            Side.Children.Add(Card("Docker", "Sur l'hôte avec Docker Desktop, dans une distribution WSL ou une VM où Docker est installé. Vigie écrit un projet Compose sûr par défaut : images nommées, secrets aléatoires hors du fichier, bases sur un réseau interne, ports limités à la machine."));
            Side.Children.Add(Card("VM dédiée", "Vigie crée une VM depuis l'image cloud officielle, contrôlée par son empreinte, s'y connecte par une clé propre à cette VM et lance l'installateur de l'éditeur. Rien ne s'installe sur Windows lui-même.", "B.TrustSoft"));
        }

        private static UIElement Step(string n, string title, string text)
        {
            var g = new Grid { Margin = new Thickness(0, 10, 0, 0) };
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(34) });
            g.ColumnDefinitions.Add(new ColumnDefinition());
            var dot = new Border { Width = 24, Height = 24, CornerRadius = new CornerRadius(12), Background = (Brush)Application.Current.FindResource("B.AccentSoft"), VerticalAlignment = VerticalAlignment.Top };
            dot.Child = new TextBlock { Text = n, Style = Style("T.Body"), FontWeight = FontWeights.SemiBold, Foreground = (Brush)Application.Current.FindResource("B.Accent"), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            g.Children.Add(dot);
            var body = new StackPanel();
            body.Children.Add(new TextBlock { Text = title, Style = Style("T.Body"), FontWeight = FontWeights.SemiBold });
            body.Children.Add(Note(text, "T.Label", 2));
            Grid.SetColumn(body, 1);
            g.Children.Add(body);
            return g;
        }

        // ---------- Assistant ----------

        private static TextBlock Section(string text) => new TextBlock { Text = text.ToUpperInvariant(), Style = Style("T.Label"), Margin = new Thickness(0, 16, 0, 2), FontWeight = FontWeights.SemiBold };

        /// <summary>Libellé, pastille ⓘ qui explique le réglage au survol, et le contrôle.</summary>
        private static Grid Labeled(string label, string tip, UIElement control, double width = 128)
        {
            var g = new Grid { Margin = new Thickness(0, 6, 0, 0) };
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(width) });
            g.ColumnDefinitions.Add(new ColumnDefinition());
            var head = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            head.Children.Add(new TextBlock { Text = label, Style = Style("T.Label"), VerticalAlignment = VerticalAlignment.Center });
            if (tip != null)
            {
                head.Children.Add(Info(tip));
            }
            g.Children.Add(head);
            Grid.SetColumn(control, 1);
            g.Children.Add(control);
            return g;
        }

        private static TextBlock Info(string tip)
        {
            var t = new TextBlock { Text = "", Style = Style("T.Icon"), FontSize = 11, Margin = new Thickness(5, 1, 0, 0), Foreground = (Brush)Application.Current.FindResource("B.Dim"), ToolTip = tip, Cursor = Cursors.Help };
            ToolTipService.SetInitialShowDelay(t, 150);
            ToolTipService.SetShowDuration(t, 30000);
            return t;
        }

        private static TextBox Box(string value, string tip = null, bool mono = false)
        {
            var b = new TextBox { Text = value ?? "", ToolTip = tip };
            if (mono)
            {
                b.FontFamily = (FontFamily)Application.Current.FindResource("FontMono");
            }
            return b;
        }

        private string UniqueName(AppEntry a)
        {
            var stem = a.Id;
            var known = ComposeFiles.Known().Select(f => System.IO.Path.GetFileName(f.TrimEnd('\\'))).ToList();
            var name = stem;
            for (var i = 2; _vmNames.Contains(name, StringComparer.OrdinalIgnoreCase) || known.Contains(name, StringComparer.OrdinalIgnoreCase)
                || System.IO.Directory.Exists(ComposeFiles.DefaultFolder(name)) || HyperV.DiskExists(HyperV.DefaultFolder(), name); i++)
            {
                name = stem + "-" + i;
            }
            return name;
        }

        private void ShowForm(AppEntry a)
        {
            Side.Children.Clear();
            var f = _form = new Form { App = a };

            var head = new DockPanel { Margin = new Thickness(0, 0, 0, 4) };
            var badge = Badge(a, 46);
            badge.Margin = new Thickness(0, 0, 12, 0);
            head.Children.Add(badge);
            var titles = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            titles.Children.Add(Head(a.Title));
            titles.Children.Add(new TextBlock { Text = a.Tagline, Style = Style("T.Sub"), TextWrapping = TextWrapping.Wrap });
            head.Children.Add(titles);
            Side.Children.Add(head);
            Side.Children.Add(Note(a.Desc, "T.Label", 6));
            if (a.Caveat != null)
            {
                Side.Children.Add(Spaced(Card("À savoir", a.Caveat, "B.WarnSoft")));
            }

            // Emplacement
            Side.Children.Add(Section("Emplacement"));
            f.Target = new ComboBox();
            f.Target.SelectionChanged += (s, e) => OnTargetChanged(f);
            Side.Children.Add(Labeled("Installer sur", "Machine qui fera tourner l'application. Une VM dédiée isole complètement l'application de Windows et se supprime d'un geste ; Docker sur l'hôte est le plus léger.", f.Target));
            f.TargetNote = Note("", "T.Label", 4);
            Side.Children.Add(f.TargetNote);
            f.Name = Box(UniqueName(a), null, true);
            Side.Children.Add(Labeled("Nom", "Nom du projet ou de la VM : minuscules, chiffres et tirets. Il nomme aussi le dossier du projet et les volumes de données.", f.Name));

            // Docker : accès et limites du conteneur principal
            f.DockerBox = new StackPanel();
            if (a.Kind == AppKind.Compose)
            {
                var t = a.MainTemplate;
                if (t.Port > 0)
                {
                    var busy = ComposeFiles.ListeningPorts();
                    f.Port = Box(ComposeKit.FreePort(new ComposeProject(), t.Port < 1024 ? 8080 : t.Port, busy).ToString(), null, true);
                    f.DockerBox.Children.Add(Labeled("Port", "Port de la machine où l'application répondra. Vigie propose le premier port libre ; changez-le si un autre service l'utilise déjà.", f.Port));
                }
                f.Lan = new CheckBox { Style = Style("Toggle"), Content = "Ouvrir au réseau local", IsChecked = a.Id == "wireguard", Margin = new Thickness(0, 8, 0, 0),
                    ToolTip = "Décoché : seul ce PC joint l'application (127.0.0.1), le plus sûr. Coché : les autres appareils du réseau aussi, si le pare-feu le laisse passer. Sans effet dans une VM dédiée, joignable depuis ce PC par son adresse." };
                f.DockerBox.Children.Add(f.Lan);
                var res = new UniformGrid { Columns = 2 };
                f.Cpus = Box(t.Cpus.ToString("0.0#", System.Globalization.CultureInfo.InvariantCulture), null, true);
                f.MemMb = Box(t.MemMb.ToString(), null, true);
                f.DockerBox.Children.Add(Labeled("Processeurs max.", "Limite du conteneur principal, en cœurs (0.5 = un demi-cœur). Empêche une application emballée de ralentir tout le poste.", f.Cpus));
                f.DockerBox.Children.Add(Labeled("Mémoire max. (Mo)", "Au-delà, le conteneur est arrêté puis relancé, plutôt que de faire ramer Windows. Les bases et services annexes ont leurs propres limites.", f.MemMb));
            }
            Side.Children.Add(f.DockerBox);

            // VM : ressources, réseau, dossier
            f.VmBox = new StackPanel();
            var mem = a.Kind == AppKind.Compose ? Math.Max(2, (int)Math.Ceiling(a.Services.Select(ComposeKit.Template).Sum(x => x.MemMb) / 1024.0) + 1) : a.MemoryGb;
            if (a.Kind == AppKind.Compose && a.MemoryGb > mem)
            {
                mem = a.MemoryGb;
            }
            f.VmBox.Children.Add(Section("Machine virtuelle"));
            f.Cores = Box(Math.Min(a.Cores, Environment.ProcessorCount).ToString(), null, true);
            f.Mem = Box(mem.ToString(), null, true);
            f.Disk = Box(Math.Max(a.DiskGb, 25).ToString(), null, true);
            f.VmBox.Children.Add(Labeled("vCPU", "Cœurs virtuels donnés à la VM. Ils ne sont pas réservés : Windows les partage tant que la VM ne s'en sert pas.", f.Cores));
            f.VmBox.Children.Add(Labeled("Mémoire (Go)", "Mémoire fixe réservée tant que la VM tourne. Le minimum conseillé par l'éditeur est proposé.", f.Mem));
            f.VmBox.Children.Add(Labeled("Disque (Go)", "Taille maximale du disque virtuel. Il est dynamique : il n'occupe que ce qui est réellement écrit.", f.Disk));
            f.Network = new ComboBox { DisplayMemberPath = "Name" };
            f.VmBox.Children.Add(Labeled("Réseau", "Commutateur Hyper-V. Le Default Switch donne Internet par l'hôte et suffit à Vigie pour installer l'application. Les réseaux de l'onglet Réseau des VM sont aussi proposés.", f.Network));
            if (a.Kind == AppKind.WindowsAd)
            {
                f.Iso = Box("", "ISO de Windows Server téléchargé chez Microsoft. Sa langue est lue dans son nom (…_fr-fr.iso).", true);
                var browse = new Button { Content = "Parcourir…", Style = Style("Btn"), Margin = new Thickness(6, 0, 0, 0) };
                browse.Click += (s, e) =>
                {
                    var d = new OpenFileDialog { Title = "ISO de Windows Server", Filter = "Image ISO|*.iso" };
                    if (d.ShowDialog() == true)
                    {
                        f.Iso.Text = d.FileName;
                    }
                };
                var row = new DockPanel();
                DockPanel.SetDock(browse, Dock.Right);
                row.Children.Add(browse);
                row.Children.Add(f.Iso);
                f.VmBox.Children.Add(Labeled("ISO", "Vigie ne télécharge pas Windows : Microsoft le distribue après un formulaire. Prenez l'édition d'évaluation, en ISO, 64 bits.", row));
                var ms = new Button { Content = new TextBlock { Text = "Obtenir l'ISO d'évaluation chez Microsoft", TextWrapping = TextWrapping.Wrap }, ToolTip = AppCatalog.WindowsServerPage, Style = Style("Btn.Ghost"), HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Left, Margin = new Thickness(128, 4, 0, 0) };
                ms.Click += (s, e) => OpenUrl(AppCatalog.WindowsServerPage);
                f.VmBox.Children.Add(ms);
            }
            Side.Children.Add(f.VmBox);

            // Compte
            if (a.AskUser || a.AskPass || a.AskEmail)
            {
                Side.Children.Add(Section("Compte administrateur"));
                if (a.AskUser)
                {
                    f.User = Box("admin", null, true);
                    Side.Children.Add(Labeled("Identifiant", "Compte créé dans l'application, avec tous les droits. Minuscules, chiffres, point et tiret.", f.User));
                }
                if (a.AskPass)
                {
                    f.Pass = Box(AppCatalog.NewPassword(), null, true);
                    var regen = new Button { Content = "", Style = Style("Btn.Icon"), ToolTip = "Tirer un nouveau mot de passe au hasard", Margin = new Thickness(4, 0, 0, 0) };
                    regen.Click += (s, e) => f.Pass.Text = AppCatalog.NewPassword();
                    var copy = new Button { Content = "", Style = Style("Btn.Icon"), ToolTip = "Copier", Margin = new Thickness(2, 0, 0, 0) };
                    copy.Click += (s, e) => Copy(f.Pass.Text);
                    var row = new DockPanel();
                    DockPanel.SetDock(copy, Dock.Right);
                    DockPanel.SetDock(regen, Dock.Right);
                    row.Children.Add(copy);
                    row.Children.Add(regen);
                    row.Children.Add(f.Pass);
                    Side.Children.Add(Labeled("Mot de passe", "Tiré au hasard par Vigie (20 signes). Notez-le ou gardez-le dans votre gestionnaire : il s'affiche aussi à la fin du déploiement. 12 signes au moins si vous le remplacez.", row));
                }
                if (a.AskEmail)
                {
                    f.Email = Box("", null, true);
                    Side.Children.Add(Labeled("E-mail", "Adresse de l'administrateur, demandée par l'éditeur (alertes, licence d'essai). Elle n'est envoyée qu'à lui.", f.Email));
                }
            }

            // Options propres à l'application
            if (a.Options.Length > 0)
            {
                Side.Children.Add(Section("Options de " + a.Title));
                foreach (var o in a.Options)
                {
                    FrameworkElement c;
                    switch (o.Kind)
                    {
                        case AppOptKind.Bool:
                            c = new CheckBox { Style = Style("Toggle"), IsChecked = o.Default == "true", VerticalAlignment = VerticalAlignment.Center };
                            break;
                        case AppOptKind.Choice:
                            var combo = new ComboBox { ItemsSource = o.Choices };
                            combo.SelectedItem = o.Default;
                            c = combo;
                            break;
                        default:
                            c = Box(o.Default, null, true);
                            break;
                    }
                    f.Options[o.Key] = c;
                    Side.Children.Add(Labeled(o.Label, o.Tip, c));
                }
            }

            // Avancé
            var advanced = new StackPanel { Visibility = Visibility.Collapsed };
            var toggle = new Button { Content = Fold("Options avancées"), Style = Style("Btn.Ghost"), HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 12, 0, 0), Padding = new Thickness(6, 4, 6, 4) };
            toggle.Click += (s, e) => advanced.Visibility = advanced.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
            Side.Children.Add(toggle);
            if (a.Kind == AppKind.Compose)
            {
                f.Image = Box(a.MainTemplate.Image, null, true);
                advanced.Children.Add(Labeled("Image Docker", "Image et version du conteneur principal. Remplacez l'étiquette (latest, stable) par un numéro pour épingler une version : les mises à jour deviennent un choix, pas une surprise.", f.Image));
            }
            f.Zone = Box("Europe/Paris", null, true);
            advanced.Children.Add(Labeled("Fuseau horaire", "Fuseau de l'application, au format IANA : Europe/Paris, America/Montreal…", f.Zone));
            f.Folder = Box(HyperV.DefaultFolder(), null, true);
            var folderRow = Labeled("Dossier des VM", "Où ranger le disque de la VM. Un SSD est conseillé. Le dossier doit être sur un disque fixe.", f.Folder);
            advanced.Children.Add(folderRow);
            Side.Children.Add(advanced);

            if (a.Eula != null)
            {
                f.Eula = new CheckBox { Content = new TextBlock { Text = a.Eula, TextWrapping = TextWrapping.Wrap }, Margin = new Thickness(0, 12, 0, 0) };
                Side.Children.Add(f.Eula);
            }

            // Ce qui va se passer
            Side.Children.Add(Section("Étapes prévues"));
            f.Steps = new StackPanel();
            Side.Children.Add(f.Steps);
            if (a.Duration != null)
            {
                Side.Children.Add(Note("Durée estimée : " + a.Duration + ", hors téléchargement.", "T.Label", 6));
            }

            var go = new Button { Style = Style("Btn.Primary"), Margin = new Thickness(0, 14, 0, 0), Padding = new Thickness(14, 10, 14, 10), Content = "Déployer " + a.Title };
            go.Click += (s, e) => _ = Deploy();
            Side.Children.Add(go);
            var back = new Button { Content = "Retour au catalogue", Style = Style("Btn.Ghost"), Margin = new Thickness(0, 6, 0, 0) };
            back.Click += (s, e) =>
            {
                _picked = null;
                _form = null;
                ShowCards();
                ShowIntro();
            };
            Side.Children.Add(back);

            FillTargets(f);
            SideScroll.ScrollToTop();
        }

        /// <summary>Libellé d'un bouton qui déplie une zone, suivi d'un chevron.</summary>
        private static StackPanel Fold(string text)
        {
            var p = new StackPanel { Orientation = Orientation.Horizontal };
            p.Children.Add(new TextBlock { Text = text, VerticalAlignment = VerticalAlignment.Center });
            p.Children.Add(new TextBlock { Text = "", Style = Style("T.Icon"), FontSize = 10, Margin = new Thickness(8, 1, 0, 0), VerticalAlignment = VerticalAlignment.Center });
            return p;
        }

        private static UIElement Spaced(UIElement e)
        {
            if (e is FrameworkElement fe)
            {
                fe.Margin = new Thickness(0, 8, 0, 0);
            }
            return e;
        }

        private void FillTargets(Form f)
        {
            var a = f.App;
            var keep = (f.Target.SelectedItem as ComboBoxItem)?.Tag;
            f.Target.Items.Clear();
            var os = OsCatalog.All.FirstOrDefault(o => o.Id == (a.Kind == AppKind.Compose ? "ubuntu-cloud" : a.Os));
            var vmLabel = a.Kind == AppKind.WindowsAd ? "Nouvelle VM Windows Server" : "Nouvelle VM dédiée · " + (os?.Title.Split('(')[0].Trim() ?? "Linux");
            f.Target.Items.Add(new ComboBoxItem { Content = vmLabel, Tag = NewVmKey });
            if (a.Kind == AppKind.Compose)
            {
                foreach (var m in _machines)
                {
                    f.Target.Items.Add(new ComboBoxItem { Content = m.Name + (m.Kind == EngineKind.Host ? " · Docker Desktop" : " · " + m.KindText), Tag = m });
                }
            }
            var items = f.Target.Items.Cast<ComboBoxItem>().ToList();
            f.Target.SelectedItem = items.FirstOrDefault(i => keep != null && (Equals(i.Tag, keep) || (i.Tag as EngineRef)?.Key == (keep as EngineRef)?.Key && keep is EngineRef))
                ?? (a.Kind == AppKind.Compose && !a.VmAdvised ? items.FirstOrDefault(i => (i.Tag as EngineRef)?.Kind == EngineKind.Host) : null)
                ?? items[0];
            f.Target.IsEnabled = items.Count > 1;

            var keepNet = (f.Network.SelectedItem as VmSwitch)?.Id;
            f.Network.ItemsSource = _switches;
            f.Network.SelectedItem = _switches.FirstOrDefault(x => x.Id == keepNet) ?? _switches.FirstOrDefault(x => x.Name == "Default Switch") ?? _switches.FirstOrDefault();
            OnTargetChanged(f);
        }

        private bool NewVm(Form f) => (f.Target.SelectedItem as ComboBoxItem)?.Tag as string == NewVmKey;

        private void OnTargetChanged(Form f)
        {
            if (f.Target.SelectedItem == null)
            {
                return;
            }
            var vm = NewVm(f);
            var engine = (f.Target.SelectedItem as ComboBoxItem)?.Tag as EngineRef;
            f.VmBox.Visibility = vm ? Visibility.Visible : Visibility.Collapsed;
            if (f.Lan != null)
            {
                f.Lan.IsEnabled = !vm;
            }
            f.TargetNote.Text = vm
                ? (f.App.Kind == AppKind.WindowsAd ? "Windows s'installe seul depuis votre ISO, puis devient contrôleur de domaine. L'écran de la VM reste consultable à tout moment."
                    : "Image cloud officielle vérifiée par son empreinte, compte vigie sans mot de passe, accès par une clé propre à la VM. " + (f.App.Kind == AppKind.Compose ? "Docker y est installé depuis les paquets d'Ubuntu." : "Puis l'installateur officiel de l'éditeur."))
                : engine?.Kind == EngineKind.Host ? (DockerProbe.HostExe() == null ? "Docker Desktop n'est pas installé sur cet hôte : choisissez une VM dédiée, ou installez Docker Desktop." : "Projet Compose dans le dossier Projets du Hangar, lancé par Docker Desktop.")
                : engine?.Kind == EngineKind.Wsl ? "Projet Compose lancé par le Docker de la distribution " + engine.Name + "."
                : "Projet copié par SSH dans la VM " + engine?.Name + ", .env et secrets refermés à l'arrivée.";
            if (f.App.Kind == AppKind.Compose && vm && f.App.MainTemplate.Port > 0 && f.Port != null && f.Port.Text == ComposeKit.FreePort(new ComposeProject(), f.App.MainTemplate.Port < 1024 ? 8080 : f.App.MainTemplate.Port, ComposeFiles.ListeningPorts()).ToString())
            {
                f.Port.Text = (f.App.MainTemplate.Port < 1024 ? 8080 : f.App.MainTemplate.Port).ToString();
            }

            f.Steps.Children.Clear();
            var preview = AppDeploy.Prepare(new AppPlan { App = f.App, Engine = vm ? null : engine ?? new EngineRef { Kind = EngineKind.Host, Name = "Hôte Windows" } });
            var i = 1;
            foreach (var s in preview.Steps)
            {
                f.Steps.Children.Add(new TextBlock { Text = i++ + ".  " + s.Title, Style = Style("T.Label"), Margin = new Thickness(0, 2, 0, 0) });
            }
        }

        private static int Int(TextBox b) => b != null && int.TryParse(b.Text.Trim(), out var n) ? n : -1;

        private AppPlan ReadPlan(Form f)
        {
            var vm = NewVm(f);
            var p = new AppPlan
            {
                App = f.App,
                Name = f.Name.Text.Trim(),
                Engine = vm ? null : (f.Target.SelectedItem as ComboBoxItem)?.Tag as EngineRef,
                Port = Int(f.Port),
                Lan = f.Lan?.IsChecked == true,
                Cores = Int(f.Cores),
                MemoryGb = Int(f.Mem),
                DiskGb = Int(f.Disk),
                MemMb = f.MemMb != null ? Int(f.MemMb) : 0,
                Cpus = f.Cpus != null && double.TryParse(f.Cpus.Text.Trim().Replace(',', '.'), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var c) ? Math.Max(0.1, Math.Min(c, Environment.ProcessorCount)) : 0,
                Switch = (f.Network.SelectedItem as VmSwitch)?.Id,
                VmFolder = f.Folder.Text.Trim().TrimEnd('\\'),
                User = f.User?.Text.Trim(),
                Password = f.Pass?.Text.Trim(),
                Email = f.Email?.Text.Trim(),
                Zone = f.Zone.Text.Trim(),
                Image = f.Image?.Text.Trim() == f.App.MainTemplate?.Image ? null : f.Image?.Text.Trim(),
                Iso = f.Iso?.Text.Trim(),
                Eula = f.Eula?.IsChecked == true
            };
            if (f.App.Kind == AppKind.Compose && f.App.MainTemplate.Port == 0)
            {
                p.Port = 0;
            }
            foreach (var o in f.Options)
            {
                p.Options[o.Key] = o.Value is CheckBox cb ? (cb.IsChecked == true ? "true" : "false") : o.Value is ComboBox cx ? cx.SelectedItem as string : ((TextBox)o.Value).Text.Trim();
            }
            return p;
        }

        // ---------- Déploiement ----------

        private async Task Deploy()
        {
            var f = _form;
            if (f == null || (_run != null && !_run.Finished))
            {
                return;
            }
            var vm = NewVm(f);
            if (!Wsl.WritesAllowed)
            {
                Toast.Show("Mode Fantôme actif : Vigie n'écrit rien sur le disque, le déploiement est désactivé.", ToastKind.Warn);
                return;
            }
            var plan = ReadPlan(f);
            if (vm && await HyperV.Ready() != HvState.Ready)
            {
                Toast.Show("Hyper-V n'est pas prêt : terminez sa mise en route dans l'onglet Machines virtuelles.", ToastKind.Warn);
                return;
            }
            if (!vm && plan.Engine?.Kind == EngineKind.Host && DockerProbe.HostExe() == null)
            {
                Toast.Show("Docker Desktop n'est pas installé sur l'hôte : choisissez une VM dédiée.", ToastKind.Warn);
                return;
            }
            if (!vm && plan.Engine?.Kind == EngineKind.Vm && !Settings.Writable)
            {
                Toast.Show("Mode Fantôme : l'empreinte de la VM ne peut pas être vérifiée.", ToastKind.Warn);
                return;
            }
            var problem = AppDeploy.Check(plan, _vmNames, ComposeFiles.ListeningPorts());
            if (problem != null)
            {
                Toast.Show(problem, ToastKind.Error);
                return;
            }

            _log.Clear();
            _logBox = null;
            _run = AppDeploy.Prepare(plan);
            _run.Changed += () =>
            {
                ShowSteps();
                Summary?.Invoke(SummaryText());
            };
            _run.Line += line => Dispatcher.BeginInvoke(new Action(() => AppendLog(line)));
            ShowTracker();
            _clock.Start();
            Summary?.Invoke(SummaryText());
            try
            {
                await AppDeploy.Run(_run);
            }
            finally
            {
                _clock.Stop();
            }
            // Les dernières notifications de l'exécution arrivent par le fil de l'interface : on les laisse passer avant de conclure.
            await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Background);
            ShowTracker();
            Summary?.Invoke(SummaryText());
            if (_run.Ok)
            {
                Toast.Show(plan.App.Title + " est prête : " + _run.Address, ToastKind.Success);
            }
            else
            {
                Toast.Show(plan.App.Title + " : " + _run.Error, ToastKind.Error);
            }
            if (vm)
            {
                _ = Discover();
            }
        }

        private void AppendLog(string line)
        {
            line = DockerPanel.Trim(line);
            if (_log.Length > 300000)
            {
                _log.Remove(0, 100000);
            }
            _log.AppendLine(line);
            if (_logBox == null)
            {
                return;
            }
            _logBox.AppendText(line + Environment.NewLine);
            _logBox.ScrollToEnd();
        }

        private void ShowTracker()
        {
            var run = _run;
            var a = run.Plan.App;
            Side.Children.Clear();

            var head = new DockPanel();
            var badge = Badge(a, 46);
            badge.Margin = new Thickness(0, 0, 12, 0);
            head.Children.Add(badge);
            var titles = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            titles.Children.Add(Head(run.Finished ? (run.Ok ? a.Title + " est prête" : "Déploiement interrompu") : "Déploiement de " + a.Title));
            _elapsed = new TextBlock { Style = Style("T.Sub") };
            titles.Children.Add(_elapsed);
            head.Children.Add(titles);
            Side.Children.Add(head);

            _stepsBox = new StackPanel { Margin = new Thickness(0, 14, 0, 0) };
            Side.Children.Add(_stepsBox);
            ShowSteps();

            if (!run.Finished)
            {
                var stop = Knob("Interrompre", (s, e) =>
                {
                    run.Entry?.Cancel.Cancel();
                    ((Button)s).IsEnabled = false;
                }, "Btn.Danger", 12);
                Side.Children.Add(stop);
                Side.Children.Add(Note("Vous pouvez changer d'onglet : le déploiement continue, son état reste ici et dans la Boîte noire.", "T.Label", 6));
            }
            else if (run.Ok)
            {
                ShowResult(run);
            }
            else
            {
                Side.Children.Add(Spaced(Card("Échec", run.Error, "B.BadSoft")));
                var buttons = new List<Button> { Knob("Modifier et réessayer", (s, e) => ShowForm(a), "Btn.Primary", 0) };
                if (run.Vm is Guid id)
                {
                    buttons.Add(Knob("Écran de la VM", (s, e) => OpenVm?.Invoke(id), "Btn", 0));
                }
                Side.Children.Add(Buttons(buttons.ToArray()));
            }

            // Journal détaillé
            var logToggle = new Button { Content = Fold("Journal détaillé"), Style = Style("Btn.Ghost"), HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 12, 0, 0), Padding = new Thickness(6, 4, 6, 4) };
            _logBox = new TextBox
            {
                Text = _log.ToString(),
                IsReadOnly = true,
                FontFamily = (FontFamily)FindResource("FontMono"),
                FontSize = 11,
                TextWrapping = TextWrapping.NoWrap,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                Height = 220,
                Margin = new Thickness(0, 6, 0, 0),
                VerticalContentAlignment = VerticalAlignment.Top,
                Visibility = run.Finished && !run.Ok ? Visibility.Visible : Visibility.Collapsed
            };
            logToggle.Click += (s, e) => _logBox.Visibility = _logBox.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
            Side.Children.Add(logToggle);
            Side.Children.Add(_logBox);
            _logBox.ScrollToEnd();
        }

        private static string Span(TimeSpan t) => t.TotalHours >= 1 ? ((int)t.TotalHours) + " h " + t.Minutes.ToString("00") + " min"
            : t.TotalMinutes >= 1 ? ((int)t.TotalMinutes) + " min " + t.Seconds.ToString("00") + " s" : t.Seconds + " s";

        /// <summary>Frise verticale des étapes : rond d'état, titre, détail, durée et barre de progression.</summary>
        private void ShowSteps()
        {
            var run = _run;
            if (run == null || _stepsBox == null)
            {
                return;
            }
            var total = (run.Finished ? run.Steps.Where(s => s.Ended != null).Select(s => s.Ended.Value).DefaultIfEmpty(DateTime.Now).Max() : DateTime.Now) - run.Started;
            var done = run.Steps.Count(s => s.State == StepState.Done);
            if (_elapsed != null)
            {
                _elapsed.Text = run.Plan.Name + " · " + done + " étape" + (done > 1 ? "s" : "") + " sur " + run.Steps.Count + " · " + Span(total);
            }

            _stepsBox.Children.Clear();
            for (var i = 0; i < run.Steps.Count; i++)
            {
                var s = run.Steps[i];
                var last = i == run.Steps.Count - 1;
                var g = new Grid();
                g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(34) });
                g.ColumnDefinitions.Add(new ColumnDefinition());
                g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                var rail = new Grid();
                if (!last)
                {
                    rail.Children.Add(new Rectangle { Width = 2, Fill = (Brush)FindResource(s.State == StepState.Done ? "B.Good" : "B.Stroke"), Margin = new Thickness(0, 24, 0, 0), HorizontalAlignment = HorizontalAlignment.Center });
                }
                var color = s.State switch { StepState.Done => "B.Good", StepState.Running => "B.Accent", StepState.Failed => "B.Bad", _ => "B.Dim" };
                var dot = new Border
                {
                    Width = 22, Height = 22, CornerRadius = new CornerRadius(11), VerticalAlignment = VerticalAlignment.Top,
                    BorderThickness = new Thickness(s.State == StepState.Pending ? 1.5 : 0),
                    BorderBrush = (Brush)FindResource("B.Stroke"),
                    Background = s.State == StepState.Pending ? Brushes.Transparent : (Brush)FindResource(s.State == StepState.Done ? "B.GoodSoft" : s.State == StepState.Failed ? "B.BadSoft" : "B.AccentSoft")
                };
                var glyph = s.State switch { StepState.Done => "", StepState.Failed => "", StepState.Running => "", _ => "" };
                dot.Child = glyph.Length > 0
                    ? new TextBlock { Text = glyph, Style = Style("T.Icon"), FontSize = 11, Foreground = (Brush)FindResource(color), HorizontalAlignment = HorizontalAlignment.Center }
                    : (UIElement)new TextBlock { Text = (i + 1).ToString(), Style = Style("T.Label"), FontSize = 10, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
                rail.Children.Add(dot);
                g.Children.Add(rail);

                var body = new StackPanel { Margin = new Thickness(0, 1, 0, last ? 0 : 14) };
                body.Children.Add(new TextBlock { Text = s.Title, Style = Style("T.Body"), FontWeight = s.State == StepState.Running ? FontWeights.SemiBold : FontWeights.Normal, Foreground = (Brush)FindResource(s.State == StepState.Pending ? "B.Dim" : "B.Text") });
                if (!string.IsNullOrEmpty(s.Detail) && s.State != StepState.Pending)
                {
                    body.Children.Add(new TextBlock { Text = s.Detail, Style = Style("T.Label"), TextWrapping = TextWrapping.Wrap, Foreground = (Brush)FindResource(s.State == StepState.Failed ? "B.Bad" : "B.Dim") });
                }
                if (s.State == StepState.Running)
                {
                    body.Children.Add(new ProgressBar { Maximum = 1, Value = s.Progress < 0 ? 0 : s.Progress, IsIndeterminate = s.Progress < 0, Height = 4, Margin = new Thickness(0, 6, 0, 0) });
                }
                Grid.SetColumn(body, 1);
                g.Children.Add(body);

                if (s.Elapsed is TimeSpan t && s.State != StepState.Pending)
                {
                    var time = new TextBlock { Text = Span(t), Style = Style("T.Label"), Margin = new Thickness(8, 2, 0, 0) };
                    Grid.SetColumn(time, 2);
                    g.Children.Add(time);
                }
                _stepsBox.Children.Add(g);
            }
        }

        private void ShowResult(DeployRun run)
        {
            var a = run.Plan.App;
            var box = new StackPanel();
            box.Children.Add(new TextBlock { Text = "Adresse", Style = Style("T.Label") });
            var address = new TextBlock { Text = run.Address, Style = Style("T.Body"), FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap, FontFamily = (FontFamily)FindResource("FontMono") };
            box.Children.Add(address);
            foreach (var c in run.Credentials)
            {
                box.Children.Add(Credential(c));
            }
            if (a.Login != null)
            {
                box.Children.Add(Note(a.Login, "T.Label", 8));
            }
            Side.Children.Add(new Border { Background = (Brush)FindResource("B.GoodSoft"), CornerRadius = new CornerRadius(10), Padding = new Thickness(12, 10, 12, 12), Margin = new Thickness(0, 12, 0, 0), Child = box });

            var buttons = new List<Button>();
            if (run.Address.StartsWith("http://", StringComparison.Ordinal) || run.Address.StartsWith("https://", StringComparison.Ordinal))
            {
                buttons.Add(Knob("Ouvrir", (s, e) => OpenUrl(run.Address), "Btn.Primary", 0));
            }
            if (run.Folder != null)
            {
                buttons.Add(Knob("Voir le projet", (s, e) => OpenProject?.Invoke(run.Folder), "Btn", 0));
            }
            if (run.Vm is Guid id)
            {
                buttons.Add(Knob("Écran de la VM", (s, e) => OpenVm?.Invoke(id), "Btn", 0));
            }
            if (buttons.Count > 0)
            {
                Side.Children.Add(Buttons(buttons.ToArray()));
            }
            Side.Children.Add(Knob("Déployer une autre application", (s, e) =>
            {
                _run = null;
                _picked = null;
                _form = null;
                ShowCards();
                ShowIntro();
                Summary?.Invoke(SummaryText());
            }, "Btn.Ghost", 8));
            if (run.Folder != null)
            {
                Side.Children.Add(Note("Les secrets restent dans le .env du projet, lisible par vous seul. Démarrer, arrêter, mettre à jour : onglet Assistant de création de projet Docker Compose.", "T.Label", 6));
            }
        }

        /// <summary>Un accès : masqué s'il est secret, avec boutons pour l'afficher et le copier.</summary>
        private UIElement Credential(DeployCredential c)
        {
            var g = new Grid { Margin = new Thickness(0, 8, 0, 0) };
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(120) });
            g.ColumnDefinitions.Add(new ColumnDefinition());
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            g.Children.Add(new TextBlock { Text = c.Label, Style = Style("T.Label"), VerticalAlignment = VerticalAlignment.Center });
            var value = new TextBlock { Text = c.Secret ? new string('•', 12) : c.Value, Style = Style("T.Body"), FontFamily = (FontFamily)FindResource("FontMono"), TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
            Grid.SetColumn(value, 1);
            g.Children.Add(value);
            var tools = new StackPanel { Orientation = Orientation.Horizontal };
            if (c.Secret)
            {
                var show = new Button { Content = "", Style = Style("Btn.Icon"), ToolTip = "Afficher ou masquer" };
                show.Click += (s, e) => value.Text = value.Text == c.Value ? new string('•', 12) : c.Value;
                tools.Children.Add(show);
            }
            var copy = new Button { Content = "", Style = Style("Btn.Icon"), ToolTip = "Copier" };
            copy.Click += (s, e) => Copy(c.Value);
            tools.Children.Add(copy);
            Grid.SetColumn(tools, 2);
            g.Children.Add(tools);
            return g;
        }

        private static void Copy(string text)
        {
            try
            {
                Clipboard.SetText(text ?? "");
                Toast.Show("Copié dans le presse-papiers.", ToastKind.Success);
            }
            catch (System.Runtime.InteropServices.ExternalException)
            {
                Toast.Show("Presse-papiers occupé, réessayez.", ToastKind.Warn);
            }
        }

        /// <summary>Seules des adresses http(s) construites par Vigie ou fixées dans le code sont ouvertes.</summary>
        private static void OpenUrl(string url)
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var u) || (u.Scheme != Uri.UriSchemeHttp && u.Scheme != Uri.UriSchemeHttps))
            {
                return;
            }
            try
            {
                Process.Start(new ProcessStartInfo(u.AbsoluteUri) { UseShellExecute = true });
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception || ex is InvalidOperationException)
            {
                Toast.Show("Navigateur introuvable.", ToastKind.Warn);
            }
        }
    }
}

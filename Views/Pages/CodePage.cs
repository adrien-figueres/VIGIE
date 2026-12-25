using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Vigie.Core;
using Vigie.Core.Code;
using Vigie.Core.Term;
using Vigie.Visual;
using static Vigie.Views.Pages.PanelKit;

namespace Vigie.Views.Pages
{
    /// <summary>
    /// Atelier : éditeur de code et assistants IA. Une seule barre d'outils en haut ; à gauche, une colonne d'outils empilés
    /// (l'explorateur par défaut, puis la recherche, les assistants, le réseau…), que l'on partage, réordonne et replie ;
    /// au centre l'éditeur, à droite la console (terminaux et sessions d'assistants).
    /// Les assistants (Claude Code, Codex, Gemini CLI…) tournent dans de vrais terminaux, connectés par le compte de l'utilisateur,
    /// jamais par une clé d'API ; l'analyseur réseau montre vers quels serveurs part le trafic de chaque session, et combien.
    /// Les fichiers que l'assistant modifie sont rechargés, ou signalés s'ils ont des changements non enregistrés.
    /// </summary>
    public sealed class CodePage : UserControl, IPage
    {
        public const long MaxSize = 8 * 1024 * 1024;
        private const long SearchMax = 2 * 1024 * 1024;
        private static readonly HashSet<string> Hidden = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".git", ".vs", ".svn", ".hg" };
        private static readonly HashSet<string> Heavy = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".git", ".vs", ".svn", ".hg", "node_modules", "bin", "obj", "__pycache__", ".venv", "venv", "dist", "build", ".idea", "target", "vendor" };
        private static readonly string[] Noisy = { "\\.git\\", "\\node_modules\\", "\\.vs\\", "\\obj\\", "\\bin\\", "\\__pycache__\\" };

        private sealed class Doc
        {
            public string Path;
            public CodeEditor Ed;
            public Border Tab;
            public TextBlock Caption, Dot;
            public Button Close;
            public Encoding Enc;
            public bool Bom, Crlf, Dirty, Stale, Hover;
            public string Saved = "";
            public DateTime Stamp, QuietUntil;
        }

        private sealed class Session
        {
            public AiAgent Agent;
            public string Label;
            public TermSession Term;
            public TerminalView View;
            public Border Tab;
            public TextBlock Caption;
            public bool Ended, Install, Shell;
            public int Pid;
            public string Group;
            public bool Unread;
            public Deck Deck;
        }

        /// <summary>Un outil de la colonne de gauche : en-tête (replier, monter, descendre, fermer) et contenu.</summary>
        private sealed class Pane
        {
            public string Key, Title, Glyph;
            public FrameworkElement Content;
            public Border Chrome;
            public TextBlock Chevron;
            public bool Collapsed;
            public double Weight = 1;
            public RowDefinition Row;
        }

        // Projet
        private string _root;
        private List<string> _files = new List<string>();
        private int _indexRun;
        private readonly TreeView _tree = new TreeView();
        private FrameworkElement _treeEmptyBox;
        private TextBlock _treeEmpty;
        private readonly TextBlock _projectName;
        private FileSystemWatcher _watch;
        private readonly HashSet<string> _changed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private bool _treeDirty;
        private readonly DispatcherTimer _settle;

        // Barre d'outils
        private readonly Dictionary<string, Border> _toggles = new Dictionary<string, Border>();
        private readonly List<TextBlock> _toolLabels = new List<TextBlock>();
        private readonly TextBlock _chipBranch, _chipDirty, _chipSessions, _chipNet;

        // Colonne d'outils
        private readonly Dictionary<string, Pane> _panes = new Dictionary<string, Pane>();
        private readonly List<Pane> _stack = new List<Pane>();
        private readonly Grid _stackGrid = new Grid();
        private readonly Border _left;
        private readonly ColumnDefinition _leftCol, _leftSplitCol, _aiCol, _aiSplitCol;
        private bool _leftHidden;
        private double _leftWidth = 300, _aiWidth = 460;

        // Éditeur
        private readonly List<Doc> _docs = new List<Doc>();
        private Doc _doc;
        private readonly StackPanel _docTabs = new StackPanel { Orientation = Orientation.Horizontal };
        private readonly Border _tabsBar;
        private MarkdownSplitView _md;
        private Button _fmtBtn, _eyeBtn;
        private readonly Grid _docStage = new Grid();
        private readonly StackPanel _crumbs = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        private readonly Border _banner, _welcome, _crumbBar;
        private readonly TextBlock _bannerText;
        private readonly StackPanel _welcomeRecent = new StackPanel();
        private readonly Border _findBar;
        private readonly TextBox _find = new TextBox { Width = 220, ToolTip = "Entrée : suivant · Maj+Entrée : précédent · Échap : fermer" };
        private readonly TextBlock _findCount = new TextBlock();

        // Pastille d'état, en bas à droite de l'éditeur
        private readonly Border _capsule;
        private readonly StackPanel _capInfo = new StackPanel { Orientation = Orientation.Horizontal };
        private readonly TextBlock _capSay = new TextBlock { FontSize = 12, VerticalAlignment = VerticalAlignment.Center, MaxWidth = 420, TextTrimming = TextTrimming.CharacterEllipsis };
        private readonly TextBlock _capPos, _capIndent, _capEnc, _capEol, _capLang;
        private readonly DispatcherTimer _sayTimer;

        // Recherche dans le projet
        private readonly TextBox _search = new TextBox { ToolTip = "Rechercher dans les fichiers du projet (Entrée)" };
        private readonly CheckBox _searchCase = new CheckBox { Content = "Respecter la casse", Margin = new Thickness(0, 6, 0, 0) };
        private readonly StackPanel _searchResults = new StackPanel();
        private readonly TextBlock _searchInfo = new TextBlock { TextWrapping = TextWrapping.Wrap };
        private CancellationTokenSource _searchCts;
        private readonly DispatcherTimer _searchDelay;

        // Ouverture rapide
        private readonly Border _quick;
        private readonly TextBox _quickBox = new TextBox();
        private readonly ListBox _quickList = new ListBox { MaxHeight = 360 };

        // Assistants à droite, terminaux à gauche : deux piles d'onglets
        private sealed class Deck
        {
            public readonly List<Session> Items = new List<Session>();
            public readonly StackPanel Tabs = new StackPanel { Orientation = Orientation.Horizontal };
            public readonly Grid Stage = new Grid();
            public FrameworkElement Empty;
            public Session Current;
        }
        private readonly Deck _ai = new Deck(), _term = new Deck();
        private readonly Border _aiPanel;
        private FrameworkElement _catalog;
        private bool _catalogShown;
        private readonly StackPanel _convList = new StackPanel();
        private readonly List<string> _groups = (Settings.Current.CodeGroups ?? new List<string>()).Where(g => !string.IsNullOrWhiteSpace(g)).Distinct().ToList();
        private readonly HashSet<string> _closedGroups = new HashSet<string>();
        private string _pendingGroup;
        private readonly TextBlock _askTarget = new TextBlock();
        private readonly TextBox _ask = new TextBox { ToolTip = "Envoyé à la session en cours, suivi d'Entrée" };

        // Assistants
        private readonly StackPanel _agentList = new StackPanel();
        private readonly Dictionary<string, string> _found = new Dictionary<string, string>();
        private bool _detected;
        private Task _detection;

        // Réseau
        private readonly NetWatch _net = new NetWatch();
        private readonly StackPanel _netList = new StackPanel();
        private readonly TextBlock _netSum = new TextBlock { TextWrapping = TextWrapping.Wrap };
        private readonly ComboBox _netFilter = new ComboBox { MinWidth = 150 };
        private readonly DispatcherTimer _tick;
        private bool _netDirty;

        public CodePage()
        {
            var root = new Grid();
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition());
            root.SetResourceReference(Panel.BackgroundProperty, "B.Bg");

            // ---- Barre d'outils : projet, outils, assistants, recherche rapide, état ----
            var bar = new DockPanel { Height = 46, LastChildFill = true, Margin = new Thickness(8, 0, 8, 0) };
            var barBorder = Flat(bar, "B.Panel", new Thickness(0, 0, 0, 1));

            var left = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            _projectName = new TextBlock { Text = "Aucun projet", FontWeight = FontWeights.SemiBold, FontSize = 13, VerticalAlignment = VerticalAlignment.Center, MaxWidth = 220, TextTrimming = TextTrimming.CharacterEllipsis };
            _projectName.SetResourceReference(TextBlock.ForegroundProperty, "B.Text");
            var projRow = new StackPanel { Orientation = Orientation.Horizontal };
            var logo = new TextBlock { Text = "", Style = Style("T.Icon"), FontSize = 14, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) };
            logo.SetResourceReference(TextBlock.ForegroundProperty, "B.Accent");
            projRow.Children.Add(logo);
            projRow.Children.Add(_projectName);
            projRow.Children.Add(new TextBlock { Text = "  ", Style = Style("T.Icon"), FontSize = 9, VerticalAlignment = VerticalAlignment.Center });
            var projBtn = new Button { Content = projRow, Style = Style("Btn.Ghost"), Padding = new Thickness(8, 5, 8, 5), ToolTip = "Projet : ouvrir un dossier, un projet récent (Ctrl+O)" };
            projBtn.Click += (s, e) => ProjectMenu(projBtn);
            left.Children.Add(projBtn);
            left.Children.Add(Tool("", "Nouveau fichier (Ctrl+N)", () => _ = NewItem(SelectedFolder(), false)));
            left.Children.Add(Tool("", "Enregistrer (Ctrl+S) · Ctrl+Maj+S : tout", () => Save(_doc)));
            left.Children.Add(Sep());
            left.Children.Add(Toggle("explorer", "", "Fichiers", "Explorateur du projet (Ctrl+Maj+E)", () => TogglePane("explorer")));
            left.Children.Add(Toggle("search", "", "Rechercher", "Rechercher dans le projet (Ctrl+Maj+F)", () => TogglePane("search")));
            left.Children.Add(Toggle("terminal", "", "Terminal", "Terminal du projet, empilé à gauche (Ctrl+ù)", ToggleTerminal));
            left.Children.Add(Toggle("net", "", "Réseau", "Où partent les données des sessions", () => TogglePane("net")));
            left.Children.Add(Sep());
            left.Children.Add(Toggle("ai", "", "Assistants", "Conversations avec les assistants, à droite", () => ShowAi(_aiPanel.Visibility != Visibility.Visible)));
            var launch = Toggle("launch", "", "Lancer un assistant", "Démarrer Claude Code, Codex, Gemini… dans le projet", null);
            launch.MouseLeftButtonUp += (s, e) => LaunchMenu(launch, null);
            launch.SetResourceReference(Border.BackgroundProperty, "B.AccentSoft");
            left.Children.Add(launch);
            DockPanel.SetDock(left, Dock.Left);
            bar.Children.Add(left);

            var chips = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            _chipBranch = Chip(chips, "Branche Git du projet", null);
            _chipDirty = Chip(chips, "Fichiers non enregistrés : cliquer les enregistre tous", SaveAll);
            _chipSessions = Chip(chips, "Assistants en cours : ouvrir leur panneau", () => ShowAi(true));
            _chipNet = Chip(chips, "Destinations réseau des sessions : ouvrir l'outil Réseau", () => OpenPane("net"));
            DockPanel.SetDock(chips, Dock.Right);
            bar.Children.Add(chips);

            var quickHint = new Border { Height = 28, MaxWidth = 380, MinWidth = 160, CornerRadius = new CornerRadius(14), BorderThickness = new Thickness(1), Cursor = Cursors.Hand, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(14, 0, 14, 0), ToolTip = "Aller à un fichier du projet (Ctrl+P)" };
            quickHint.SetResourceReference(Border.BackgroundProperty, "B.Input");
            quickHint.SetResourceReference(Border.BorderBrushProperty, "B.Stroke");
            var qh = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            qh.Children.Add(new TextBlock { Text = "", Style = Style("T.Icon"), FontSize = 11, Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center });
            qh.Children.Add(new TextBlock { Text = "Aller à un fichier   Ctrl+P", Style = Style("T.Label"), VerticalAlignment = VerticalAlignment.Center });
            quickHint.Child = qh;
            quickHint.MouseLeftButtonUp += (s, e) => ShowQuick();
            bar.Children.Add(quickHint);
            root.Children.Add(barBorder);

            // ---- Corps : outils | éditeur | console ----
            var body = new Grid();
            _leftCol = new ColumnDefinition { Width = new GridLength(_leftWidth), MinWidth = 200 };
            _leftSplitCol = new ColumnDefinition { Width = new GridLength(5) };
            _aiSplitCol = new ColumnDefinition { Width = new GridLength(0) };
            _aiCol = new ColumnDefinition { Width = new GridLength(0) };
            body.ColumnDefinitions.Add(_leftCol);
            body.ColumnDefinitions.Add(_leftSplitCol);
            body.ColumnDefinitions.Add(new ColumnDefinition { MinWidth = 300 });
            body.ColumnDefinitions.Add(_aiSplitCol);
            body.ColumnDefinitions.Add(_aiCol);
            Grid.SetRow(body, 1);
            root.Children.Add(body);

            _left = Flat(_stackGrid, "B.Panel", new Thickness(0, 0, 1, 0));
            body.Children.Add(_left);
            body.Children.Add(VSplit(1));

            // Éditeur : onglets, fil d'Ariane, bandeau, texte, pastille d'état
            var center = new Grid();
            center.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            center.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            center.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            center.RowDefinitions.Add(new RowDefinition());
            Grid.SetColumn(center, 2);
            body.Children.Add(center);

            var tabsScroll = new ScrollViewer { Content = _docTabs, HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled };
            tabsScroll.PreviewMouseWheel += (s, e) =>
            {
                tabsScroll.ScrollToHorizontalOffset(tabsScroll.HorizontalOffset - e.Delta / 3.0);
                e.Handled = true;
            };
            _tabsBar = new Border { Child = tabsScroll, Padding = new Thickness(10, 8, 10, 2) };
            center.Children.Add(_tabsBar);

            var crumbRow = new DockPanel { LastChildFill = true };
            _findBar = BuildFindBar();
            DockPanel.SetDock(_findBar, Dock.Right);
            crumbRow.Children.Add(_findBar);
            var docTools = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            _fmtBtn = Tool("", "Formater le document (Maj+Alt+F)", FormatDoc, 12);
            _eyeBtn = Tool("", "Aperçu Markdown (Ctrl+Maj+V)", () => _md.Cycle(), 13);
            docTools.Children.Add(_fmtBtn);
            docTools.Children.Add(_eyeBtn);
            DockPanel.SetDock(docTools, Dock.Right);
            crumbRow.Children.Add(docTools);
            crumbRow.Children.Add(_crumbs);
            _crumbBar = new Border { Child = crumbRow, Padding = new Thickness(16, 4, 10, 4), MinHeight = 28 };
            Grid.SetRow(_crumbBar, 1);
            center.Children.Add(_crumbBar);

            _bannerText = new TextBlock { Style = Style("T.Body"), TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
            var bannerRow = new DockPanel();
            var keep = Btn("Garder ma version", (s, e) => KeepMine(), "Ignorer la version du disque : elle sera remplacée à l'enregistrement");
            var reload = Btn("Recharger", (s, e) => Reload(_doc, true), "Prendre la version du disque (vos changements non enregistrés sont perdus)", "Btn.Primary");
            DockPanel.SetDock(keep, Dock.Right);
            DockPanel.SetDock(reload, Dock.Right);
            bannerRow.Children.Add(keep);
            bannerRow.Children.Add(reload);
            bannerRow.Children.Add(_bannerText);
            _banner = new Border { Child = bannerRow, Padding = new Thickness(12, 6, 8, 6), Margin = new Thickness(10, 0, 10, 4), CornerRadius = new CornerRadius(6), Visibility = Visibility.Collapsed };
            _banner.SetResourceReference(Border.BackgroundProperty, "B.WarnSoft");
            Grid.SetRow(_banner, 2);
            center.Children.Add(_banner);

            var stage = new Grid();
            _md = new MarkdownSplitView(_docStage);
            _md.Preview.LocalLinkRequested += p => OpenFile(p);
            _md.ModeChanged += UpdateDocTools;
            stage.Children.Add(_md);
            _welcome = Welcome();
            stage.Children.Add(_welcome);
            _capPos = CapItem("Aller à la ligne (Ctrl+G)", () => _ = GoToLinePrompt());
            _capIndent = CapItem("Indentation", null);
            _capEnc = CapItem("Encodage, conservé à l'enregistrement", null);
            _capEol = CapItem("Fins de ligne, conservées à l'enregistrement", null);
            _capLang = CapItem("Langage de coloration : cliquer pour le changer", LangMenu);
            var capRow = new StackPanel { Orientation = Orientation.Horizontal };
            _capSay.SetResourceReference(TextBlock.ForegroundProperty, "B.Dim");
            _capSay.Margin = new Thickness(4, 0, 10, 0);
            capRow.Children.Add(_capSay);
            capRow.Children.Add(_capInfo);
            _capsule = new Border { Child = capRow, CornerRadius = new CornerRadius(13), BorderThickness = new Thickness(1), Padding = new Thickness(8, 4, 8, 4), HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(0, 0, 22, 14) };
            _capsule.SetResourceReference(Border.BackgroundProperty, "B.Panel");
            _capsule.SetResourceReference(Border.BorderBrushProperty, "B.Stroke");
            stage.Children.Add(_capsule);
            Grid.SetRow(stage, 3);
            center.Children.Add(stage);

            // Assistants
            body.Children.Add(VSplit(3));
            _aiPanel = BuildAiPanel();
            Grid.SetColumn(_aiPanel, 4);
            body.Children.Add(_aiPanel);

            // Ouverture rapide, au-dessus de tout
            _quick = BuildQuick();
            Grid.SetRow(_quick, 1);
            root.Children.Add(_quick);

            Content = root;

            // ---- Outils de la colonne de gauche ----
            var treeActions = new[]
            {
                Tool("", "Nouveau fichier", () => _ = NewItem(SelectedFolder(), false), 11),
                Tool("", "Nouveau dossier", () => _ = NewItem(SelectedFolder(), true), 11),
                Tool("", "Relire le dossier", RebuildTree, 11),
                Tool("", "Tout replier", () =>
                {
                    foreach (var n in _tree.Items.OfType<TreeViewItem>())
                    {
                        Collapse(n);
                    }
                }, 11)
            };
            AddPane("explorer", "", "Fichiers", BuildExplorer(), treeActions);
            AddPane("search", "", "Rechercher", BuildSearch());
            AddPane("terminal", "", "Terminal", BuildTerminalPane(), ShellButton());
            AddPane("net", "", "Réseau", BuildNetView());

            // ---- Comportements ----
            _settle = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(450) };
            _settle.Tick += (s, e) =>
            {
                _settle.Stop();
                Settle();
            };
            _searchDelay = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(450) };
            _searchDelay.Tick += (s, e) =>
            {
                _searchDelay.Stop();
                _ = RunSearch();
            };
            _sayTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(7) };
            _sayTimer.Tick += (s, e) =>
            {
                _sayTimer.Stop();
                _capSay.Text = "";
                UpdateCapsule();
            };
            _tick = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            _tick.Tick += (s, e) =>
            {
                if (!IsVisible || !_netDirty)
                {
                    return;
                }
                _netDirty = false;
                UpdateStatus();
                if (_stack.Any(p => p.Key == "net" && !p.Collapsed))
                {
                    RenderNet();
                }
            };
            _net.Updated += () => _netDirty = true;
            PreviewKeyDown += OnKeys;
            SizeChanged += (s, e) =>
            {
                // Fenêtre étroite : les outils ne gardent que leur icône.
                var compact = e.NewSize.Width < 1320;
                foreach (var t in _toolLabels)
                {
                    t.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
                }
            };

            var keys = (Settings.Current.CodePanes ?? new List<string>()).Where(_panes.ContainsKey).Distinct().ToList();
            if (keys.Count == 0)
            {
                keys.Add("explorer");
            }
            foreach (var k in keys)
            {
                _stack.Add(_panes[k]);
            }
            Layout(false);
            ShowAi(true);
            ShowCatalog(false);
            ShowDoc(null);
            UpdateStatus();
        }

        // ---------- Cycle de vie ----------

        public void OnEnter()
        {
            _tick.Start();
            if (_root == null && !string.IsNullOrEmpty(Settings.Current.CodeFolder) && Directory.Exists(Settings.Current.CodeFolder))
            {
                OpenFolder(Settings.Current.CodeFolder);
            }
            FillWelcome();
            if (!_detected)
            {
                _ = Detect();
            }
        }

        public void OnLeave() => _tick.Stop();

        // ---------- Colonne d'outils empilés ----------

        private void AddPane(string key, string glyph, string title, FrameworkElement content, params Button[] actions)
        {
            var p = new Pane { Key = key, Title = title, Glyph = glyph, Content = content };
            var head = new DockPanel { Height = 32, Background = Brushes.Transparent, Cursor = Cursors.Hand, ToolTip = "Cliquer pour replier ou déplier" };
            var tools = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 4, 0) };
            foreach (var a in actions)
            {
                tools.Children.Add(a);
            }
            var move = new StackPanel { Orientation = Orientation.Horizontal, Visibility = Visibility.Collapsed };
            move.Children.Add(Tool("", "Monter cet outil", () => Move(p, -1), 10));
            move.Children.Add(Tool("", "Descendre cet outil", () => Move(p, 1), 10));
            move.Children.Add(Tool("", "Fermer cet outil", () => ClosePane(p), 10));
            tools.Children.Add(move);
            DockPanel.SetDock(tools, Dock.Right);
            head.Children.Add(tools);
            p.Chevron = new TextBlock { Text = "", Style = Style("T.Icon"), FontSize = 9, Width = 22, TextAlignment = TextAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(4, 0, 0, 0) };
            head.Children.Add(p.Chevron);
            var icon = new TextBlock { Text = glyph, Style = Style("T.Icon"), FontSize = 13, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) };
            icon.SetResourceReference(TextBlock.ForegroundProperty, "B.Accent");
            head.Children.Add(icon);
            var t = new TextBlock { Text = title, FontSize = 12.5, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
            t.SetResourceReference(TextBlock.ForegroundProperty, "B.Text");
            head.Children.Add(t);
            head.MouseEnter += (s, e) => move.Visibility = Visibility.Visible;
            head.MouseLeave += (s, e) => move.Visibility = Visibility.Collapsed;
            head.MouseLeftButtonUp += (s, e) =>
            {
                if (e.OriginalSource is DependencyObject d && FindButton(d) != null)
                {
                    return;
                }
                p.Collapsed = !p.Collapsed;
                Layout(true);
            };
            var g = new Grid();
            g.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            g.RowDefinitions.Add(new RowDefinition());
            g.Children.Add(head);
            var holder = new Border { Child = content };
            Grid.SetRow(holder, 1);
            g.Children.Add(holder);
            p.Chrome = new Border { Child = g, BorderThickness = new Thickness(0, 1, 0, 0) };
            p.Chrome.SetResourceReference(Border.BorderBrushProperty, "B.Stroke");
            _panes[key] = p;
        }

        private static Button FindButton(DependencyObject d)
        {
            for (; d != null; d = d is System.Windows.Media.Visual || d is System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d))
            {
                if (d is Button b)
                {
                    return b;
                }
            }
            return null;
        }

        /// <summary>Recompose la colonne : chaque outil déplié partage la hauteur, une poignée entre deux outils dépliés.</summary>
        private void Layout(bool save, bool equal = false)
        {
            // Ajouter ou retirer un outil partage la colonne à parts égales ; sinon chacun garde la hauteur réglée à la main.
            foreach (var p in _stack)
            {
                if (equal)
                {
                    p.Weight = 1;
                }
                else if (p.Row != null && !p.Collapsed && p.Row.ActualHeight > 0)
                {
                    p.Weight = p.Row.ActualHeight;
                }
            }
            _stackGrid.Children.Clear();
            _stackGrid.RowDefinitions.Clear();
            for (var i = 0; i < _stack.Count; i++)
            {
                var p = _stack[i];
                if (i > 0)
                {
                    var prev = _stack[i - 1];
                    var both = !prev.Collapsed && !p.Collapsed;
                    _stackGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(both ? 5 : 0) });
                    if (both)
                    {
                        var sp = new GridSplitter { HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Stretch, ResizeDirection = GridResizeDirection.Rows, ResizeBehavior = GridResizeBehavior.PreviousAndNext, Background = Brushes.Transparent, Cursor = Cursors.SizeNS };
                        Grid.SetRow(sp, _stackGrid.RowDefinitions.Count - 1);
                        Panel.SetZIndex(sp, 5);
                        _stackGrid.Children.Add(sp);
                    }
                }
                p.Row = new RowDefinition { Height = p.Collapsed ? GridLength.Auto : new GridLength(p.Weight, GridUnitType.Star), MinHeight = p.Collapsed ? 0 : 110 };
                _stackGrid.RowDefinitions.Add(p.Row);
                ((Grid)p.Chrome.Child).Children[1].Visibility = p.Collapsed ? Visibility.Collapsed : Visibility.Visible;
                p.Chevron.Text = p.Collapsed ? "" : "";
                p.Chrome.BorderThickness = new Thickness(0, i == 0 ? 0 : 1, 0, 0);
                Grid.SetRow(p.Chrome, _stackGrid.RowDefinitions.Count - 1);
                _stackGrid.Children.Add(p.Chrome);
            }
            // Tout replié : une ligne vide absorbe la hauteur restante.
            if (_stack.Count > 0 && _stack.All(p => p.Collapsed))
            {
                _stackGrid.RowDefinitions.Add(new RowDefinition());
            }
            ShowLeft(_stack.Count > 0 && !_leftHidden);
            if (save)
            {
                Settings.Current.CodePanes = _stack.Select(p => p.Key).ToList();
                Settings.Save();
            }
            MarkToggles();
        }

        private void ShowLeft(bool show)
        {
            if (!show && _left.Visibility == Visibility.Visible && _leftCol.ActualWidth > 0)
            {
                _leftWidth = _leftCol.ActualWidth;
            }
            _left.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            _leftCol.MinWidth = show ? 200 : 0;
            _leftCol.Width = new GridLength(show ? _leftWidth : 0);
            _leftSplitCol.Width = new GridLength(show ? 5 : 0);
        }

        private void TogglePane(string key)
        {
            var p = _panes[key];
            if (_stack.Contains(p) && !_leftHidden)
            {
                ClosePane(p);
                return;
            }
            OpenPane(key);
        }

        private void OpenPane(string key)
        {
            var p = _panes[key];
            _leftHidden = false;
            if (!_stack.Contains(p))
            {
                _stack.Add(p);
            }
            p.Collapsed = false;
            Layout(true, true);
            if (key == "search")
            {
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    _search.Focus();
                    _search.SelectAll();
                }), DispatcherPriority.Input);
            }
            if (key == "net")
            {
                RenderNet();
            }
        }

        private void ClosePane(Pane p)
        {
            _stack.Remove(p);
            p.Row = null;
            Layout(true, true);
        }

        private void Move(Pane p, int delta)
        {
            var i = _stack.IndexOf(p);
            var j = i + delta;
            if (i < 0 || j < 0 || j >= _stack.Count)
            {
                return;
            }
            _stack[i] = _stack[j];
            _stack[j] = p;
            Layout(true);
        }

        private void MarkToggles()
        {
            foreach (var kv in _toggles)
            {
                if (kv.Key == "launch")
                {
                    continue;
                }
                var on = kv.Key == "ai" ? _aiPanel.Visibility == Visibility.Visible : !_leftHidden && _stack.Any(p => p.Key == kv.Key);
                var row = (StackPanel)kv.Value.Child;
                foreach (var t in row.Children.OfType<TextBlock>())
                {
                    t.SetResourceReference(TextBlock.ForegroundProperty, on ? "B.Text" : "B.Dim");
                }
                if (on)
                {
                    kv.Value.SetResourceReference(Border.BackgroundProperty, "B.PanelHi");
                }
                else
                {
                    kv.Value.Background = Brushes.Transparent;
                }
            }
        }

        // ---------- Projet ----------

        private void ProjectMenu(FrameworkElement anchor)
        {
            var menu = new ContextMenu { PlacementTarget = anchor, Placement = PlacementMode.Bottom };
            var open = new MenuItem { Header = "Ouvrir un dossier…", InputGestureText = "Ctrl+O" };
            open.Click += (s, e) => PickFolder();
            menu.Items.Add(open);
            var list = (Settings.Current.CodeRecent ?? new List<string>()).Where(Directory.Exists).ToList();
            if (list.Count > 0)
            {
                menu.Items.Add(new Separator());
            }
            foreach (var p in list)
            {
                var item = new MenuItem { Header = Path.GetFileName(p.TrimEnd('\\')) + "   " + p };
                item.Click += (s, e) => OpenFolder(p);
                menu.Items.Add(item);
            }
            if (_root != null)
            {
                menu.Items.Add(new Separator());
                var all = new MenuItem { Header = "Tout enregistrer", InputGestureText = "Ctrl+Maj+S" };
                all.Click += (s, e) => SaveAll();
                menu.Items.Add(all);
                var reveal = new MenuItem { Header = "Afficher le dossier dans l'Explorateur" };
                reveal.Click += (s, e) => Reveal(_root);
                menu.Items.Add(reveal);
            }
            menu.IsOpen = true;
        }

        private void PickFolder()
        {
            using var d = new System.Windows.Forms.FolderBrowserDialog { Description = "Dossier du projet : l'explorateur l'affiche et les assistants y travaillent.", SelectedPath = _root ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) };
            if (d.ShowDialog() != System.Windows.Forms.DialogResult.OK)
            {
                return;
            }
            OpenFolder(d.SelectedPath);
        }

        private void OpenFolder(string folder)
        {
            try
            {
                folder = Path.GetFullPath(folder).TrimEnd('\\');
            }
            catch (Exception ex) when (ex is ArgumentException || ex is NotSupportedException || ex is PathTooLongException)
            {
                Toast.Show("Dossier refusé : " + ex.Message, ToastKind.Error);
                return;
            }
            if (folder.Length == 2 && folder[1] == ':')
            {
                folder += "\\";
            }
            if (!Directory.Exists(folder))
            {
                Toast.Show("Dossier introuvable : " + folder, ToastKind.Error);
                return;
            }
            _root = folder;
            Settings.Current.CodeFolder = folder;
            var recent = Settings.Current.CodeRecent ?? new List<string>();
            recent.RemoveAll(p => string.Equals(p, folder, StringComparison.OrdinalIgnoreCase));
            recent.Insert(0, folder);
            if (recent.Count > 12)
            {
                recent.RemoveRange(12, recent.Count - 12);
            }
            Settings.Current.CodeRecent = recent;
            Settings.Save();
            _projectName.Text = Path.GetFileName(folder.TrimEnd('\\')) is string n && n.Length > 0 ? n : folder;
            _projectName.ToolTip = folder;
            RebuildTree();
            Watch(folder);
            Index();
            UpdateStatus();
            FillWelcome();
            Journal.Note("Atelier : projet ouvert", folder);
        }

        /// <summary>Liste des fichiers du projet pour l'ouverture rapide et la recherche, hors dossiers lourds.</summary>
        private void Index()
        {
            var root = _root;
            var run = ++_indexRun;
            if (root == null)
            {
                return;
            }
            Task.Run(() =>
            {
                var list = new List<string>();
                var stack = new Stack<string>();
                stack.Push(root);
                while (stack.Count > 0 && list.Count < 50000)
                {
                    var dir = stack.Pop();
                    try
                    {
                        foreach (var d in Directory.EnumerateDirectories(dir))
                        {
                            if (!Heavy.Contains(Path.GetFileName(d)) && (File.GetAttributes(d) & FileAttributes.ReparsePoint) == 0)
                            {
                                stack.Push(d);
                            }
                        }
                        list.AddRange(Directory.EnumerateFiles(dir));
                    }
                    catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is System.Security.SecurityException) { }
                }
                list.Sort(StringComparer.OrdinalIgnoreCase);
                return list;
            }).ContinueWith(t =>
            {
                if (run == _indexRun && t.Status == TaskStatus.RanToCompletion)
                {
                    _files = t.Result;
                }
            }, TaskScheduler.FromCurrentSynchronizationContext());
        }

        private string Rel(string path)
        {
            if (_root == null)
            {
                return path;
            }
            var r = _root.TrimEnd('\\') + "\\";
            return path.StartsWith(r, StringComparison.OrdinalIgnoreCase) ? path.Substring(r.Length) : path;
        }

        private static string Branch(string dir)
        {
            try
            {
                for (var d = new DirectoryInfo(dir); d != null; d = d.Parent)
                {
                    var head = Path.Combine(d.FullName, ".git", "HEAD");
                    if (!File.Exists(head))
                    {
                        continue;
                    }
                    var text = File.ReadAllText(head).Trim();
                    if (text.StartsWith("ref: refs/heads/", StringComparison.Ordinal))
                    {
                        return text.Substring(16);
                    }
                    return text.Length >= 7 ? text.Substring(0, 7) : text;
                }
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { }
            return null;
        }

        // ---------- Explorateur ----------

        private FrameworkElement BuildExplorer()
        {
            var g = new Grid();
            _tree.BorderThickness = new Thickness(0);
            _tree.Background = Brushes.Transparent;
            _tree.Padding = new Thickness(4, 0, 4, 8);
            g.Children.Add(_tree);
            _treeEmpty = Note("Aucun dossier ouvert. Ouvrez celui d'un projet : ses fichiers s'affichent ici, et les assistants y travaillent.", "T.Sub", 0);
            _treeEmpty.Margin = new Thickness(14, 6, 14, 0);
            var openBtn = Btn("Ouvrir un dossier…", (s, e) => PickFolder(), "Ctrl+O", "Btn.Primary");
            openBtn.HorizontalAlignment = HorizontalAlignment.Left;
            openBtn.Margin = new Thickness(14, 12, 0, 0);
            var emptyBox = new StackPanel();
            emptyBox.Children.Add(_treeEmpty);
            emptyBox.Children.Add(openBtn);
            g.Children.Add(emptyBox);
            _treeEmptyBox = emptyBox;
            return g;
        }

        private static void Collapse(TreeViewItem n)
        {
            foreach (var c in n.Items.OfType<TreeViewItem>())
            {
                Collapse(c);
            }
            n.IsExpanded = false;
        }

        private string SelectedFolder()
        {
            if (_tree.SelectedItem is TreeViewItem n && n.Tag is string p)
            {
                return Directory.Exists(p) ? p : Path.GetDirectoryName(p);
            }
            return _root;
        }

        private void RebuildTree()
        {
            if (_root == null)
            {
                _treeEmptyBox.Visibility = Visibility.Visible;
                return;
            }
            var open = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (TreeViewItem n in _tree.Items)
            {
                CollectExpanded(n, open);
            }
            _tree.Items.Clear();
            foreach (var n in Children(_root))
            {
                _tree.Items.Add(n);
            }
            foreach (TreeViewItem n in _tree.Items)
            {
                Restore(n, open);
            }
            _treeEmptyBox.Visibility = _tree.Items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            if (_tree.Items.Count == 0)
            {
                _treeEmpty.Text = "Dossier vide. « Nouveau fichier » en crée un.";
            }
        }

        private static void CollectExpanded(TreeViewItem n, HashSet<string> into)
        {
            if (!n.IsExpanded || !(n.Tag is string p))
            {
                return;
            }
            into.Add(p);
            foreach (var c in n.Items.OfType<TreeViewItem>())
            {
                CollectExpanded(c, into);
            }
        }

        private void Restore(TreeViewItem n, HashSet<string> open)
        {
            if (!(n.Tag is string p) || !open.Contains(p))
            {
                return;
            }
            n.IsExpanded = true;
            foreach (var c in n.Items.OfType<TreeViewItem>().ToList())
            {
                Restore(c, open);
            }
        }

        private List<TreeViewItem> Children(string dir)
        {
            var nodes = new List<TreeViewItem>();
            try
            {
                var info = new DirectoryInfo(dir);
                foreach (var d in info.EnumerateDirectories().Where(d => !Hidden.Contains(d.Name)).OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase))
                {
                    nodes.Add(Node(d.FullName, true));
                }
                foreach (var f in info.EnumerateFiles().OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase))
                {
                    nodes.Add(Node(f.FullName, false));
                }
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is System.Security.SecurityException) { }
            return nodes;
        }

        private TreeViewItem Node(string path, bool dir)
        {
            var head = new StackPanel { Orientation = Orientation.Horizontal };
            head.Children.Add(FileIcon(path, dir));
            var name = new TextBlock { Text = Path.GetFileName(path), FontSize = 12.5, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 0, 0) };
            name.SetResourceReference(TextBlock.ForegroundProperty, Heavy.Contains(Path.GetFileName(path)) ? "B.Dim" : "B.Text");
            head.Children.Add(name);
            var node = new TreeViewItem { Header = head, Tag = path, ToolTip = Rel(path), Padding = new Thickness(2, 1, 2, 1) };
            if (dir)
            {
                node.Items.Add("…");
                node.Expanded += (s, e) =>
                {
                    if (e.OriginalSource != node)
                    {
                        return;
                    }
                    if (node.Items.Count == 1 && node.Items[0] is string)
                    {
                        node.Items.Clear();
                        foreach (var c in Children(path))
                        {
                            node.Items.Add(c);
                        }
                    }
                };
            }
            else
            {
                // Un clic ouvre le fichier.
                node.MouseLeftButtonUp += (s, e) =>
                {
                    if (node.IsSelected && !e.Handled)
                    {
                        e.Handled = true;
                        OpenFile(path);
                    }
                };
                node.KeyDown += (s, e) =>
                {
                    if (e.Key == Key.Enter)
                    {
                        e.Handled = true;
                        OpenFile(path);
                    }
                };
            }
            node.ContextMenu = NodeMenu(path, dir);
            return node;
        }

        // ---------- Icônes de fichiers ----------

        private static readonly Dictionary<string, (string label, string color)> Badges = new Dictionary<string, (string, string)>(StringComparer.OrdinalIgnoreCase)
        {
            [".cs"] = ("C#", "#A179DC"), [".csproj"] = ("C#", "#A179DC"), [".sln"] = ("VS", "#A179DC"), [".xaml"] = ("<>", "#E37933"),
            [".py"] = ("PY", "#4B8BBE"), [".pyw"] = ("PY", "#4B8BBE"), [".ipynb"] = ("NB", "#F37626"),
            [".js"] = ("JS", "#E8C32A"), [".mjs"] = ("JS", "#E8C32A"), [".cjs"] = ("JS", "#E8C32A"), [".jsx"] = ("JSX", "#61DAFB"),
            [".ts"] = ("TS", "#3178C6"), [".tsx"] = ("TSX", "#3178C6"), [".vue"] = ("V", "#41B883"), [".svelte"] = ("S", "#FF3E00"),
            [".json"] = ("{}", "#CBCB41"), [".jsonc"] = ("{}", "#CBCB41"), [".yml"] = ("YML", "#CB4B4B"), [".yaml"] = ("YML", "#CB4B4B"), [".toml"] = ("TML", "#9C4221"),
            [".xml"] = ("<>", "#E37933"), [".html"] = ("<>", "#E44D26"), [".htm"] = ("<>", "#E44D26"), [".css"] = ("#", "#42A5F5"), [".scss"] = ("#", "#CD6799"), [".less"] = ("#", "#1D365D"),
            [".md"] = ("M↓", "#519ABA"), [".txt"] = ("TXT", "#8A8A8A"), [".log"] = ("LOG", "#8A8A8A"), [".csv"] = ("CSV", "#89D185"),
            [".ps1"] = (">_", "#5391FE"), [".psm1"] = (">_", "#5391FE"), [".sh"] = ("$", "#89E051"), [".bash"] = ("$", "#89E051"), [".bat"] = (">_", "#C1F12E"), [".cmd"] = (">_", "#C1F12E"),
            [".sql"] = ("SQL", "#E38C00"), [".go"] = ("GO", "#00ADD8"), [".rs"] = ("RS", "#DEA584"), [".java"] = ("J", "#E76F00"), [".kt"] = ("KT", "#A97BFF"),
            [".php"] = ("PHP", "#8892BF"), [".rb"] = ("RB", "#CC342D"), [".swift"] = ("SW", "#F05138"), [".dart"] = ("DT", "#0175C2"), [".lua"] = ("LUA", "#51A0CF"),
            [".c"] = ("C", "#7F9CBF"), [".h"] = ("H", "#7F9CBF"), [".cpp"] = ("C++", "#F34B7D"), [".hpp"] = ("H++", "#F34B7D"),
            [".ini"] = ("INI", "#8A8A8A"), [".env"] = ("ENV", "#ECD53F"), [".conf"] = ("CFG", "#8A8A8A"), [".config"] = ("CFG", "#8A8A8A"),
            [".dockerfile"] = ("DK", "#2496ED"), [".gitignore"] = ("GIT", "#F14E32"), [".lock"] = ("LCK", "#8A8A8A"),
            [".png"] = ("IMG", "#A074C4"), [".jpg"] = ("IMG", "#A074C4"), [".jpeg"] = ("IMG", "#A074C4"), [".gif"] = ("IMG", "#A074C4"), [".svg"] = ("SVG", "#FFB13B"), [".ico"] = ("ICO", "#A074C4"),
        };

        private static readonly Dictionary<string, Brush> BrushCache = new Dictionary<string, Brush>();

        private static Brush Hex(string hex)
        {
            if (BrushCache.TryGetValue(hex, out var b))
            {
                return b;
            }
            var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
            brush.Freeze();
            return BrushCache[hex] = brush;
        }

        /// <summary>Pastille du type de fichier, couleur propre au langage.</summary>
        private static FrameworkElement FileIcon(string path, bool dir)
        {
            if (dir)
            {
                return new TextBlock { Text = "", FontFamily = new FontFamily("Segoe MDL2 Assets"), FontSize = 13, Foreground = Hex("#DCB67A"), Width = 22, TextAlignment = TextAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            }
            var name = Path.GetFileName(path);
            var ext = Path.GetExtension(name);
            if (name.Equals("Dockerfile", StringComparison.OrdinalIgnoreCase))
            {
                ext = ".dockerfile";
            }
            if (name.StartsWith(".env", StringComparison.OrdinalIgnoreCase))
            {
                ext = ".env";
            }
            if (string.IsNullOrEmpty(ext) || !Badges.TryGetValue(ext, out var badge))
            {
                var t = new TextBlock { Text = "", FontFamily = new FontFamily("Segoe MDL2 Assets"), FontSize = 12, Width = 22, TextAlignment = TextAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
                t.SetResourceReference(TextBlock.ForegroundProperty, "B.Dim");
                return t;
            }
            return new TextBlock
            {
                Text = badge.label,
                FontFamily = new FontFamily("Consolas"),
                FontWeight = FontWeights.Bold,
                FontSize = badge.label.Length > 2 ? 8.5 : 10,
                Foreground = Hex(badge.color),
                Width = 22,
                TextAlignment = TextAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
        }

        private ContextMenu NodeMenu(string path, bool dir)
        {
            var m = new ContextMenu();
            void Item(string header, Action act)
            {
                var i = new MenuItem { Header = header };
                i.Click += (s, e) => act();
                m.Items.Add(i);
            }
            if (!dir)
            {
                Item("Ouvrir", () => OpenFile(path));
            }
            Item("Joindre à la session de l'assistant", () => Attach(path));
            if (dir)
            {
                Item("Ouvrir un terminal ici", () => NewShell(false, path));
            }
            m.Items.Add(new Separator());
            var folder = dir ? path : Path.GetDirectoryName(path);
            Item("Nouveau fichier ici…", () => _ = NewItem(folder, false));
            Item("Nouveau dossier ici…", () => _ = NewItem(folder, true));
            Item("Renommer…", () => _ = Rename(path, dir));
            Item("Supprimer (corbeille)…", () => _ = Delete(path, dir));
            m.Items.Add(new Separator());
            Item("Copier le chemin", () =>
            {
                try
                {
                    Clipboard.SetText(path);
                }
                catch { }
            });
            Item("Copier le chemin relatif", () =>
            {
                try
                {
                    Clipboard.SetText(Rel(path));
                }
                catch { }
            });
            Item("Afficher dans l'Explorateur", () => Reveal(path));
            return m;
        }

        private static void Reveal(string path)
        {
            try
            {
                Process.Start(new ProcessStartInfo(Sh.Explorer, "/select,\"" + path + "\"") { UseShellExecute = false });
            }
            catch (Exception ex)
            {
                Toast.Show(ex.Message, ToastKind.Error);
            }
        }

        /// <summary>Nom simple, sans dossier ni caractère interdit : rien ne sort du dossier visé.</summary>
        private static string CleanName(string name)
        {
            name = (name ?? "").Trim();
            if (name.Length == 0 || name == "." || name == ".." || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            {
                return null;
            }
            return name;
        }

        private async Task NewItem(string folder, bool dir)
        {
            if (folder == null)
            {
                Toast.Show("Ouvrez d'abord un dossier de projet.", ToastKind.Warn);
                return;
            }
            var name = CleanName(await Dlg.Prompt(dir ? "Nouveau dossier" : "Nouveau fichier", "Nom dans " + folder, dir ? "nouveau-dossier" : "nouveau.txt"));
            if (name == null)
            {
                return;
            }
            var full = Path.Combine(folder, name);
            try
            {
                if (File.Exists(full) || Directory.Exists(full))
                {
                    Toast.Show("« " + name + " » existe déjà.", ToastKind.Warn);
                    return;
                }
                if (dir)
                {
                    Directory.CreateDirectory(full);
                }
                else
                {
                    File.WriteAllBytes(full, new byte[0]);
                }
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                Toast.Show(ex.Message, ToastKind.Error);
                return;
            }
            RebuildTree();
            Index();
            if (!dir)
            {
                OpenFile(full);
            }
        }

        private async Task Rename(string path, bool dir)
        {
            var name = CleanName(await Dlg.Prompt("Renommer", "Nouveau nom", Path.GetFileName(path)));
            if (name == null || name == Path.GetFileName(path))
            {
                return;
            }
            var target = Path.Combine(Path.GetDirectoryName(path), name);
            try
            {
                if (dir)
                {
                    Directory.Move(path, target);
                }
                else
                {
                    File.Move(path, target);
                }
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                Toast.Show(ex.Message, ToastKind.Error);
                return;
            }
            foreach (var d in _docs.Where(d => d.Path.Equals(path, StringComparison.OrdinalIgnoreCase) || d.Path.StartsWith(path + "\\", StringComparison.OrdinalIgnoreCase)))
            {
                d.Path = target + d.Path.Substring(path.Length);
                Mark(d);
                d.Tab.ToolTip = d.Path;
            }
            RebuildTree();
            Index();
            if (_doc != null)
            {
                ShowDoc(_doc);
            }
        }

        private async Task Delete(string path, bool dir)
        {
            if (!await Dlg.Confirm("Supprimer", (dir ? "Le dossier « " : "Le fichier « ") + Path.GetFileName(path) + " » part dans la corbeille de Windows.", "Mettre à la corbeille", Risk.Caution))
            {
                return;
            }
            try
            {
                if (dir)
                {
                    Microsoft.VisualBasic.FileIO.FileSystem.DeleteDirectory(path, Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs, Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);
                }
                else
                {
                    Microsoft.VisualBasic.FileIO.FileSystem.DeleteFile(path, Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs, Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);
                }
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is OperationCanceledException)
            {
                Toast.Show(ex.Message, ToastKind.Error);
                return;
            }
            RebuildTree();
            Index();
        }

        // ---------- Surveillance du disque ----------

        private void Watch(string folder)
        {
            _watch?.Dispose();
            try
            {
                _watch = new FileSystemWatcher(folder)
                {
                    IncludeSubdirectories = true,
                    InternalBufferSize = 64 * 1024,
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size
                };
                FileSystemEventHandler on = (s, e) => Queue(e.FullPath, e.ChangeType != WatcherChangeTypes.Changed);
                _watch.Changed += on;
                _watch.Created += on;
                _watch.Deleted += on;
                _watch.Renamed += (s, e) =>
                {
                    Queue(e.OldFullPath, true);
                    Queue(e.FullPath, true);
                };
                _watch.Error += (s, e) => Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (_root != null)
                    {
                        Watch(_root);
                    }
                }));
                _watch.EnableRaisingEvents = true;
            }
            catch (Exception ex) when (ex is IOException || ex is ArgumentException || ex is UnauthorizedAccessException)
            {
                _watch = null;
            }
        }

        private void Queue(string path, bool structure)
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                _changed.Add(path);
                if (structure && !Noisy.Any(n => path.IndexOf(n, StringComparison.OrdinalIgnoreCase) >= 0))
                {
                    _treeDirty = true;
                }
                _settle.Stop();
                _settle.Start();
            }));
        }

        /// <summary>Après une rafale d'écritures : arbre et index relus, onglets rechargés ou signalés.</summary>
        private void Settle()
        {
            var paths = _changed.ToList();
            _changed.Clear();
            if (_treeDirty)
            {
                _treeDirty = false;
                RebuildTree();
                Index();
            }
            foreach (var d in _docs.Where(d => paths.Any(p => p.Equals(d.Path, StringComparison.OrdinalIgnoreCase))).ToList())
            {
                if (DateTime.Now < d.QuietUntil)
                {
                    continue;
                }
                if (!File.Exists(d.Path))
                {
                    d.Stale = true;
                    Mark(d);
                    if (d == _doc)
                    {
                        ShowBanner("Ce fichier a été supprimé ou renommé sur le disque. Enregistrer le recrée.");
                    }
                    continue;
                }
                DateTime stamp;
                try
                {
                    stamp = File.GetLastWriteTimeUtc(d.Path);
                }
                catch
                {
                    continue;
                }
                if (stamp == d.Stamp)
                {
                    continue;
                }
                if (!d.Dirty)
                {
                    Reload(d, false);
                    if (d == _doc)
                    {
                        Say("Rechargé : modifié sur le disque");
                    }
                }
                else
                {
                    d.Stale = true;
                    Mark(d);
                    if (d == _doc)
                    {
                        ShowBanner("Ce fichier a aussi été modifié sur le disque (par un assistant ?) alors que vous avez des changements non enregistrés.");
                    }
                }
            }
            UpdateStatus();
        }

        // ---------- Documents ----------

        private Doc OpenFile(string path)
        {
            var open = _docs.FirstOrDefault(d => d.Path.Equals(path, StringComparison.OrdinalIgnoreCase));
            if (open != null)
            {
                ShowDoc(open);
                return open;
            }
            byte[] bytes;
            try
            {
                var fi = new FileInfo(path);
                if (fi.Length > MaxSize)
                {
                    Toast.Show("Fichier trop lourd pour l'éditeur (" + Fmt.Size(fi.Length) + ", " + Fmt.Size(MaxSize) + " au plus).", ToastKind.Warn);
                    return null;
                }
                bytes = File.ReadAllBytes(path);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                Toast.Show(ex.Message, ToastKind.Error);
                return null;
            }
            if (RemoteEditor.IsBinary(bytes))
            {
                Toast.Show("Fichier binaire : il ne s'ouvre pas dans l'éditeur de texte.", ToastKind.Warn);
                return null;
            }

            var doc = new Doc { Path = path, Ed = new CodeEditor { Visibility = Visibility.Collapsed } };
            Load(doc, bytes);
            doc.Ed.Box.TextChanged += (s, e) =>
            {
                var dirty = doc.Ed.Text != doc.Saved;
                if (dirty != doc.Dirty)
                {
                    doc.Dirty = dirty;
                    Mark(doc);
                    UpdateStatus();
                }
            };
            doc.Ed.CaretMoved += () =>
            {
                if (doc == _doc)
                {
                    UpdateCapsule();
                }
            };
            _docStage.Children.Add(doc.Ed);
            doc.Tab = DocTab(doc);
            _docTabs.Children.Add(doc.Tab);
            _docs.Add(doc);
            ShowDoc(doc);
            return doc;
        }

        private static void Load(Doc doc, byte[] bytes)
        {
            var (text, enc, bom) = RemoteEditor.Decode(bytes);
            doc.Crlf = RemoteEditor.CountCrlf(text);
            text = text.Replace("\r\n", "\n").Replace('\r', '\n');
            doc.Enc = enc;
            doc.Bom = bom;
            var lang = Syntax.Detect(Path.GetFileName(doc.Path), text.Split('\n').FirstOrDefault());
            doc.Ed.Lang = lang;
            doc.Ed.IndentUnit = RemoteEditor.IndentOf(text, lang);
            doc.Saved = text;
            doc.Ed.Text = text;
            doc.Dirty = false;
            doc.Stale = false;
            try
            {
                doc.Stamp = File.GetLastWriteTimeUtc(doc.Path);
            }
            catch { }
        }

        private void Reload(Doc doc, bool asked)
        {
            if (doc == null)
            {
                return;
            }
            try
            {
                var bytes = File.ReadAllBytes(doc.Path);
                if (RemoteEditor.IsBinary(bytes))
                {
                    Say("Le fichier est devenu binaire : non rechargé.", true);
                    return;
                }
                var caret = doc.Ed.Box.CaretIndex;
                var line = doc.Ed.CaretLine;
                Load(doc, bytes);
                doc.Ed.Box.CaretIndex = Math.Min(caret, doc.Ed.Text.Length);
                if (line > 0)
                {
                    doc.Ed.GoToLine(line + 1);
                }
                Mark(doc);
                if (doc == _doc)
                {
                    HideBanner();
                    UpdateCapsule();
                    if (asked)
                    {
                        Say("Version du disque rechargée");
                    }
                }
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                Say(ex.Message, true);
            }
        }

        private void KeepMine()
        {
            if (_doc == null)
            {
                return;
            }
            _doc.Stale = false;
            try
            {
                _doc.Stamp = File.GetLastWriteTimeUtc(_doc.Path);
            }
            catch { }
            Mark(_doc);
            HideBanner();
            Say("Votre version est gardée : Ctrl+S remplace celle du disque");
        }

        private bool Save(Doc doc)
        {
            if (doc == null)
            {
                return false;
            }
            var text = doc.Ed.Text;
            var body = doc.Crlf ? text.Replace("\n", "\r\n") : text;
            var bytes = doc.Enc.GetBytes(body);
            if (doc.Bom)
            {
                bytes = doc.Enc.GetPreamble().Concat(bytes).ToArray();
            }
            try
            {
                doc.QuietUntil = DateTime.Now.AddSeconds(1.5);
                File.WriteAllBytes(doc.Path, bytes);
                doc.Stamp = File.GetLastWriteTimeUtc(doc.Path);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                Say("Enregistrement impossible : " + ex.Message, true);
                return false;
            }
            doc.Saved = text;
            doc.Dirty = false;
            doc.Stale = false;
            Mark(doc);
            if (doc == _doc)
            {
                HideBanner();
                Say("Enregistré (" + Fmt.Size(bytes.Length) + ")");
            }
            UpdateStatus();
            return true;
        }

        private void SaveAll()
        {
            var n = _docs.Where(d => d.Dirty).Count(Save);
            if (n > 0)
            {
                Say(n + " fichier(s) enregistré(s)");
            }
        }

        private async Task Close(Doc doc)
        {
            if (doc.Dirty && !await Dlg.Confirm("Changements non enregistrés", "« " + Path.GetFileName(doc.Path) + " » a des changements non enregistrés. Fermer sans enregistrer ?", "Fermer sans enregistrer", Risk.Caution))
            {
                return;
            }
            var i = _docs.IndexOf(doc);
            _docs.Remove(doc);
            _docStage.Children.Remove(doc.Ed);
            _docTabs.Children.Remove(doc.Tab);
            if (_doc == doc)
            {
                ShowDoc(_docs.Count == 0 ? null : _docs[Math.Min(i, _docs.Count - 1)]);
            }
            UpdateStatus();
        }

        private async Task CloseMany(IEnumerable<Doc> docs)
        {
            foreach (var d in docs.ToList())
            {
                await Close(d);
            }
        }

        /// <summary>Onglet en pastille : icône du langage, nom, point si modifié, croix au survol.</summary>
        private Border DocTab(Doc doc)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal };
            row.Children.Add(FileIcon(doc.Path, false));
            doc.Caption = new TextBlock { FontSize = 12.5, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(2, 0, 0, 0) };
            row.Children.Add(doc.Caption);
            var end = new Grid { Width = 20, Height = 20, Margin = new Thickness(4, 0, 0, 0) };
            doc.Dot = new TextBlock { Text = "●", FontSize = 10, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            doc.Dot.SetResourceReference(TextBlock.ForegroundProperty, "B.Accent");
            doc.Close = new Button { Content = "", Style = Style("Btn.Icon"), FontSize = 8, Padding = new Thickness(5), ToolTip = "Fermer (Ctrl+W)" };
            doc.Close.Click += (s, e) => _ = Close(doc);
            end.Children.Add(doc.Dot);
            end.Children.Add(doc.Close);
            row.Children.Add(end);
            var tab = new Border { Child = row, Padding = new Thickness(8, 4, 4, 4), Margin = new Thickness(0, 0, 6, 0), CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1), Cursor = Cursors.Hand, ToolTip = doc.Path };
            tab.MouseLeftButtonUp += (s, e) =>
            {
                if (!e.Handled)
                {
                    ShowDoc(doc);
                }
            };
            tab.MouseDown += (s, e) =>
            {
                if (e.ChangedButton == MouseButton.Middle)
                {
                    e.Handled = true;
                    _ = Close(doc);
                }
            };
            tab.MouseEnter += (s, e) =>
            {
                doc.Hover = true;
                Mark(doc);
            };
            tab.MouseLeave += (s, e) =>
            {
                doc.Hover = false;
                Mark(doc);
            };
            var m = new ContextMenu();
            void Item(string h, Action a)
            {
                var i = new MenuItem { Header = h };
                i.Click += (s, e) => a();
                m.Items.Add(i);
            }
            Item("Fermer", () => _ = Close(doc));
            Item("Fermer les autres", () => _ = CloseMany(_docs.Where(d => d != doc)));
            Item("Fermer à droite", () => _ = CloseMany(_docs.Skip(_docs.IndexOf(doc) + 1)));
            Item("Tout fermer", () => _ = CloseMany(_docs));
            m.Items.Add(new Separator());
            Item("Copier le chemin", () =>
            {
                try
                {
                    Clipboard.SetText(doc.Path);
                }
                catch { }
            });
            Item("Joindre à la session de l'assistant", () => Attach(doc.Path));
            Item("Afficher dans l'Explorateur", () => Reveal(doc.Path));
            tab.ContextMenu = m;
            doc.Tab = tab;
            Mark(doc);
            return tab;
        }

        private void Mark(Doc d)
        {
            if (d.Caption == null)
            {
                return;
            }
            d.Caption.Text = Path.GetFileName(d.Path) + (d.Stale ? "  ⚠" : "");
            var active = d == _doc;
            d.Caption.SetResourceReference(TextBlock.ForegroundProperty, active ? "B.Text" : "B.Dim");
            d.Caption.FontStyle = File.Exists(d.Path) ? FontStyles.Normal : FontStyles.Italic;
            var showClose = d.Hover || (active && !d.Dirty);
            d.Close.Visibility = showClose ? Visibility.Visible : Visibility.Hidden;
            d.Dot.Visibility = !showClose && d.Dirty ? Visibility.Visible : Visibility.Collapsed;
            if (d.Tab == null)
            {
                return;
            }
            if (active)
            {
                d.Tab.SetResourceReference(Border.BackgroundProperty, "B.Panel");
                d.Tab.SetResourceReference(Border.BorderBrushProperty, "B.Stroke");
            }
            else
            {
                d.Tab.Background = d.Hover ? (Brush)FindResource("B.Panel") : Brushes.Transparent;
                d.Tab.BorderBrush = Brushes.Transparent;
            }
        }

        private void ShowDoc(Doc doc)
        {
            _doc = doc;
            foreach (var d in _docs)
            {
                d.Ed.Visibility = d == doc ? Visibility.Visible : Visibility.Collapsed;
                Mark(d);
            }
            _welcome.Visibility = doc == null ? Visibility.Visible : Visibility.Collapsed;
            _crumbBar.Visibility = doc == null ? Visibility.Collapsed : Visibility.Visible;
            _tabsBar.Visibility = _docs.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
            _md.Attach(doc?.Ed, doc?.Path, _root);
            UpdateDocTools();
            if (doc == null)
            {
                HideBanner();
                HideFind();
                UpdateStatus();
                return;
            }
            doc.Tab.BringIntoView();
            BuildCrumbs(doc);
            if (doc.Stale)
            {
                ShowBanner(File.Exists(doc.Path) ? "Ce fichier a aussi été modifié sur le disque alors que vous avez des changements non enregistrés." : "Ce fichier a été supprimé ou renommé sur le disque. Enregistrer le recrée.");
            }
            else
            {
                HideBanner();
            }
            UpdateStatus();
            RevealInTree(doc.Path);
            Dispatcher.BeginInvoke(new Action(() => doc.Ed.Box.Focus()), DispatcherPriority.Input);
        }

        /// <summary>Fil d'Ariane : chaque dossier du chemin, le fichier en dernier.</summary>
        private void BuildCrumbs(Doc doc)
        {
            _crumbs.Children.Clear();
            var parts = Rel(doc.Path).Split('\\');
            for (var i = 0; i < parts.Length; i++)
            {
                if (i > 0)
                {
                    _crumbs.Children.Add(new TextBlock { Text = "  /  ", FontSize = 12, VerticalAlignment = VerticalAlignment.Center, Opacity = .5, Foreground = (Brush)FindResource("B.Dim") });
                }
                var last = i == parts.Length - 1;
                var t = new TextBlock { Text = parts[i], FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
                t.SetResourceReference(TextBlock.ForegroundProperty, last ? "B.Text" : "B.Dim");
                _crumbs.Children.Add(t);
            }
        }

        /// <summary>Déplie l'arbre jusqu'au fichier ouvert et le sélectionne, sans l'ouvrir de nouveau.</summary>
        private void RevealInTree(string path)
        {
            if (_root == null || !path.StartsWith(_root, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }
            ItemsControl level = _tree;
            var acc = _root.TrimEnd('\\');
            foreach (var part in Rel(path).Split('\\'))
            {
                acc = acc + "\\" + part;
                var node = level.Items.OfType<TreeViewItem>().FirstOrDefault(n => string.Equals(n.Tag as string, acc, StringComparison.OrdinalIgnoreCase));
                if (node == null)
                {
                    return;
                }
                if (!string.Equals(acc, path, StringComparison.OrdinalIgnoreCase))
                {
                    node.IsExpanded = true;
                    level = node;
                    continue;
                }
                node.IsSelected = true;
                node.BringIntoView();
            }
        }

        /// <summary>Formate le document ouvert (JSON, Markdown, INI, XML, YAML, CSS) ; un seul Ctrl+Z revient en arrière.</summary>
        private void FormatDoc()
        {
            var doc = _doc;
            if (doc == null)
            {
                return;
            }
            if (!Formatters.CanFormat(doc.Path))
            {
                Toast.Show("Pas de formatage pour ce type de fichier.", ToastKind.Info);
                return;
            }
            var text = doc.Ed.Text;
            if (!Formatters.TryFormat(doc.Path, text, out var result, out var error))
            {
                Toast.Show("Formatage refusé : " + error, ToastKind.Warn);
                return;
            }
            if (result == text)
            {
                Say("Déjà formaté");
                return;
            }
            var line = doc.Ed.CaretLine;
            var box = doc.Ed.Box;
            box.BeginChange();
            try
            {
                box.SelectAll();
                box.SelectedText = result;
            } // par la sélection : annulable en un Ctrl+Z, contrairement à Ed.Text
            finally
            {
                box.EndChange();
            }
            doc.Ed.GoToLine(line + 1);
            Say(Formatters.LabelOf(doc.Path) + " formaté (Ctrl+Z pour annuler)");
        }

        private void UpdateDocTools()
        {
            if (_fmtBtn == null || _md == null)
            {
                return;
            }
            var label = _doc == null ? null : Formatters.LabelOf(_doc.Path);
            _fmtBtn.Visibility = label == null ? Visibility.Collapsed : Visibility.Visible;
            if (label != null)
            {
                _fmtBtn.ToolTip = "Formater (" + label + ") — Maj+Alt+F";
            }
            _eyeBtn.Visibility = _md.Available ? Visibility.Visible : Visibility.Collapsed;
            switch (_md.Mode)
            {
                case PreviewMode.Off:
                    _eyeBtn.Content = "";
                    _eyeBtn.ToolTip = "Afficher l'aperçu Markdown à côté (Ctrl+Maj+V)";
                    break;
                case PreviewMode.Split:
                    _eyeBtn.Content = "";
                    _eyeBtn.ToolTip = "Aperçu seul (Ctrl+Maj+V)";
                    break;
                default:
                    _eyeBtn.Content = "";
                    _eyeBtn.ToolTip = "Revenir à l'éditeur seul (Ctrl+Maj+V)";
                    break;
            }
            if (_md.Showing)
            {
                _eyeBtn.SetResourceReference(Control.ForegroundProperty, "B.Accent");
            }
            else
            {
                _eyeBtn.ClearValue(Control.ForegroundProperty);
            }
        }

        private void ShowBanner(string text)
        {
            _bannerText.Text = text;
            _banner.Visibility = Visibility.Visible;
        }
        private void HideBanner() => _banner.Visibility = Visibility.Collapsed;

        /// <summary>Pastille d'état : position, indentation, encodage, fins de ligne, langage, et le dernier message.</summary>
        private void UpdateCapsule()
        {
            var d = _doc;
            _capInfo.Visibility = d == null ? Visibility.Collapsed : Visibility.Visible;
            _capsule.Visibility = d == null && _capSay.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            _capSay.Visibility = _capSay.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            if (d == null)
            {
                return;
            }
            _capPos.Text = "Ln " + (d.Ed.CaretLine + 1) + ", Col " + (d.Ed.CaretColumn + 1);
            _capIndent.Text = d.Ed.IndentUnit == "\t" ? "Tabulations" : d.Ed.IndentUnit.Length + " espaces";
            _capEnc.Text = (d.Enc is UTF8Encoding ? "UTF-8" : d.Enc is UnicodeEncoding ? "UTF-16" : "Latin-1") + (d.Bom ? " BOM" : "");
            _capEol.Text = d.Crlf ? "CRLF" : "LF";
            _capLang.Text = d.Ed.Lang.Name;
        }

        private void LangMenu()
        {
            if (_doc == null)
            {
                return;
            }
            var m = new ContextMenu { Placement = PlacementMode.MousePoint };
            foreach (var l in Syntax.All)
            {
                var lang = l;
                var i = new MenuItem { Header = l.Name, IsChecked = l == _doc.Ed.Lang };
                i.Click += (s, e) =>
                {
                    _doc.Ed.Lang = lang;
                    _doc.Ed.IndentUnit = RemoteEditor.IndentOf(_doc.Ed.Text, lang);
                    UpdateCapsule();
                };
                m.Items.Add(i);
            }
            m.IsOpen = true;
        }

        private async Task GoToLinePrompt()
        {
            if (_doc == null)
            {
                return;
            }
            var doc = _doc;
            var answer = await Dlg.Prompt("Aller à la ligne", "Numéro de ligne", (doc.Ed.CaretLine + 1).ToString());
            if (int.TryParse(answer, out var n))
            {
                doc.Ed.GoToLine(n);
            }
        }

        private bool Say(string text, bool bad = false)
        {
            _capSay.Text = text;
            _capSay.SetResourceReference(TextBlock.ForegroundProperty, bad ? "B.Bad" : "B.Dim");
            _sayTimer.Stop();
            _sayTimer.Start();
            UpdateCapsule();
            return !bad;
        }

        // ---------- Recherche dans le fichier ----------

        private Border BuildFindBar()
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal };
            _find.Padding = new Thickness(6, 2, 6, 2);
            row.Children.Add(_find);
            _findCount.Style = Style("T.Label");
            _findCount.VerticalAlignment = VerticalAlignment.Center;
            _findCount.Margin = new Thickness(8, 0, 4, 0);
            _findCount.MinWidth = 70;
            row.Children.Add(_findCount);
            row.Children.Add(Tool("", "Précédent (Maj+Entrée)", () => FindNext(true), 11));
            row.Children.Add(Tool("", "Suivant (Entrée)", () => FindNext(false), 11));
            row.Children.Add(Tool("", "Fermer (Échap)", HideFind, 10));
            _find.KeyDown += (s, e) =>
            {
                if (e.Key == Key.Enter)
                {
                    FindNext(Keyboard.Modifiers.HasFlag(ModifierKeys.Shift));
                    e.Handled = true;
                }
                else if (e.Key == Key.Escape)
                {
                    HideFind();
                    e.Handled = true;
                }
            };
            _find.TextChanged += (s, e) =>
            {
                if (_doc == null)
                {
                    return;
                }
                if (_find.Text.Length == 0)
                {
                    _findCount.Text = "";
                    return;
                }
                var n = _doc.Ed.Count(_find.Text);
                _findCount.Text = n == 0 ? "Aucun résultat" : n + " résultat(s)";
                if (n > 0)
                {
                    _doc.Ed.Find(_find.Text);
                    _find.Focus();
                }
            };
            return new Border { Child = row, Visibility = Visibility.Collapsed };
        }

        private void FindNext(bool back)
        {
            if (_doc == null || _find.Text.Length == 0)
            {
                return;
            }
            if (!_doc.Ed.Find(_find.Text, back))
            {
                _findCount.Text = "Aucun résultat";
            }
            _find.Focus();
        }

        private void ShowFind()
        {
            if (_doc == null)
            {
                return;
            }
            _findBar.Visibility = Visibility.Visible;
            if (_doc.Ed.Box.SelectionLength > 0 && _doc.Ed.Box.SelectedText.IndexOf('\n') < 0)
            {
                _find.Text = _doc.Ed.Box.SelectedText;
            }
            _find.Focus();
            _find.SelectAll();
        }

        private void HideFind()
        {
            _findBar.Visibility = Visibility.Collapsed;
            _doc?.Ed.Box.Focus();
        }

        // ---------- Recherche dans le projet ----------

        private FrameworkElement BuildSearch()
        {
            var g = new Grid();
            g.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            g.RowDefinitions.Add(new RowDefinition());
            var top = new StackPanel { Margin = new Thickness(12, 0, 10, 6) };
            top.Children.Add(_search);
            top.Children.Add(_searchCase);
            _searchInfo.Style = Style("T.Label");
            _searchInfo.Margin = new Thickness(0, 6, 0, 0);
            top.Children.Add(_searchInfo);
            g.Children.Add(top);
            var scroll = new ScrollViewer { Content = _searchResults, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
            Grid.SetRow(scroll, 1);
            g.Children.Add(scroll);
            _search.KeyDown += (s, e) =>
            {
                if (e.Key == Key.Enter)
                {
                    e.Handled = true;
                    _searchDelay.Stop();
                    _ = RunSearch();
                }
            };
            _search.TextChanged += (s, e) =>
            {
                _searchDelay.Stop();
                _searchDelay.Start();
            };
            _searchCase.Checked += (s, e) => _ = RunSearch();
            _searchCase.Unchecked += (s, e) => _ = RunSearch();
            return g;
        }

        private sealed class Hit
        {
            public int Line, Col;
            public string Text;
        }

        private async Task RunSearch()
        {
            _searchCts?.Cancel();
            var what = _search.Text;
            _searchResults.Children.Clear();
            if (_root == null)
            {
                _searchInfo.Text = "Ouvrez d'abord un dossier de projet.";
                return;
            }
            if (what.Length < 2)
            {
                _searchInfo.Text = what.Length == 0 ? "" : "Deux caractères au moins.";
                return;
            }
            var cts = _searchCts = new CancellationTokenSource();
            var cmp = _searchCase.IsChecked == true ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
            var files = _files.ToList();
            _searchInfo.Text = "Recherche…";
            var found = await Task.Run(() =>
            {
                var res = new List<(string file, List<Hit> hits)>();
                var total = 0;
                foreach (var f in files)
                {
                    if (cts.IsCancellationRequested || total >= 2000)
                    {
                        break;
                    }
                    try
                    {
                        var fi = new FileInfo(f);
                        if (fi.Length == 0 || fi.Length > SearchMax)
                        {
                            continue;
                        }
                        var bytes = File.ReadAllBytes(f);
                        if (RemoteEditor.IsBinary(bytes))
                        {
                            continue;
                        }
                        var text = RemoteEditor.Decode(bytes).Item1;
                        List<Hit> hits = null;
                        var lines = text.Split('\n');
                        for (var i = 0; i < lines.Length && total < 2000; i++)
                        {
                            var at = lines[i].IndexOf(what, cmp);
                            if (at < 0)
                            {
                                continue;
                            }
                            (hits = hits ?? new List<Hit>()).Add(new Hit { Line = i + 1, Col = at, Text = lines[i].TrimEnd('\r') });
                            total++;
                            if (hits.Count >= 100)
                            {
                                break;
                            }
                        }
                        if (hits != null)
                        {
                            res.Add((f, hits));
                        }
                    }
                    catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { }
                }
                return res;
            });
            if (cts.IsCancellationRequested)
            {
                return;
            }
            var count = found.Sum(x => x.hits.Count);
            _searchInfo.Text = count == 0 ? "Aucun résultat." : count + " résultat(s) dans " + found.Count + " fichier(s)" + (count >= 2000 ? " (limite atteinte)" : "");
            foreach (var (file, hits) in found)
            {
                _searchResults.Children.Add(SearchGroup(file, hits, what));
            }
        }

        private FrameworkElement SearchGroup(string file, List<Hit> hits, string what)
        {
            var box = new StackPanel { Margin = new Thickness(0, 0, 0, 4) };
            var head = new DockPanel { Margin = new Thickness(8, 4, 10, 2) };
            var count = new TextBlock { Text = hits.Count.ToString(), Style = Style("T.Label"), VerticalAlignment = VerticalAlignment.Center };
            DockPanel.SetDock(count, Dock.Right);
            head.Children.Add(count);
            head.Children.Add(FileIcon(file, false));
            var name = new TextBlock { FontSize = 12.5, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(4, 0, 6, 0) };
            name.Inlines.Add(new Run(Path.GetFileName(file)) { FontWeight = FontWeights.SemiBold });
            var dir = Path.GetDirectoryName(Rel(file));
            if (!string.IsNullOrEmpty(dir))
            {
                name.Inlines.Add(new Run("  " + dir) { FontSize = 11, Foreground = (Brush)FindResource("B.Dim") });
            }
            name.SetResourceReference(TextBlock.ForegroundProperty, "B.Text");
            head.Children.Add(name);
            box.Children.Add(head);
            foreach (var h in hits)
            {
                var hit = h;
                var line = new TextBlock { FontFamily = new FontFamily("Consolas"), FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis, Padding = new Thickness(34, 2, 10, 2), Cursor = Cursors.Hand, Background = Brushes.Transparent };
                line.SetResourceReference(TextBlock.ForegroundProperty, "B.Dim");
                var start = Math.Max(0, hit.Col - 24);
                var lead = hit.Text.Substring(start, hit.Col - start).TrimStart();
                line.Inlines.Add(new Run((start > 0 ? "…" : "") + lead));
                var match = new Run(hit.Text.Substring(hit.Col, Math.Min(what.Length, hit.Text.Length - hit.Col))) { FontWeight = FontWeights.Bold };
                match.SetResourceReference(TextElement.ForegroundProperty, "B.Accent");
                line.Inlines.Add(match);
                var tailAt = hit.Col + what.Length;
                if (tailAt < hit.Text.Length)
                {
                    line.Inlines.Add(new Run(hit.Text.Substring(tailAt, Math.Min(120, hit.Text.Length - tailAt))) { Foreground = (Brush)FindResource("B.Text") });
                }
                line.ToolTip = "Ligne " + hit.Line;
                line.MouseEnter += (s, e) => line.SetResourceReference(TextBlock.BackgroundProperty, "B.PanelHi");
                line.MouseLeave += (s, e) => line.Background = Brushes.Transparent;
                line.MouseLeftButtonUp += (s, e) => GoTo(file, hit.Line, hit.Col, what.Length);
                box.Children.Add(line);
            }
            return box;
        }

        private void GoTo(string file, int line, int col, int length)
        {
            var doc = OpenFile(file);
            if (doc == null)
            {
                return;
            }
            Dispatcher.BeginInvoke(new Action(() =>
            {
                doc.Ed.GoToLine(line);
                var box = doc.Ed.Box;
                var start = box.GetCharacterIndexFromLineIndex(Math.Max(0, line - 1));
                if (start >= 0 && start + col + length <= box.Text.Length)
                {
                    box.Select(start + col, length);
                }
                box.Focus();
            }), DispatcherPriority.Input);
        }

        // ---------- Ouverture rapide ----------

        private Border BuildQuick()
        {
            var s = new StackPanel();
            _quickBox.Padding = new Thickness(8, 5, 8, 5);
            s.Children.Add(_quickBox);
            _quickList.Margin = new Thickness(0, 6, 0, 0);
            _quickList.BorderThickness = new Thickness(0);
            _quickList.Background = Brushes.Transparent;
            s.Children.Add(_quickList);
            var b = new Border
            {
                Child = s,
                Width = 560,
                Padding = new Thickness(8),
                CornerRadius = new CornerRadius(10),
                BorderThickness = new Thickness(1),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(0, 6, 0, 0),
                Visibility = Visibility.Collapsed,
                Effect = new System.Windows.Media.Effects.DropShadowEffect { BlurRadius = 24, ShadowDepth = 4, Opacity = .45, Color = Colors.Black }
            };
            b.SetResourceReference(Border.BackgroundProperty, "B.Panel");
            b.SetResourceReference(Border.BorderBrushProperty, "B.Stroke");
            Panel.SetZIndex(b, 50);
            _quickBox.TextChanged += (o, e) => FillQuick();
            _quickBox.PreviewKeyDown += (o, e) =>
            {
                if (e.Key == Key.Escape)
                {
                    HideQuick();
                    e.Handled = true;
                }
                else if (e.Key == Key.Down)
                {
                    _quickList.SelectedIndex = Math.Min(_quickList.Items.Count - 1, _quickList.SelectedIndex + 1);
                    _quickList.ScrollIntoView(_quickList.SelectedItem);
                    e.Handled = true;
                }
                else if (e.Key == Key.Up)
                {
                    _quickList.SelectedIndex = Math.Max(0, _quickList.SelectedIndex - 1);
                    _quickList.ScrollIntoView(_quickList.SelectedItem);
                    e.Handled = true;
                }
                else if (e.Key == Key.Enter)
                {
                    OpenQuick();
                    e.Handled = true;
                }
            };
            _quickList.MouseLeftButtonUp += (o, e) => OpenQuick();
            b.IsKeyboardFocusWithinChanged += (o, e) =>
            {
                if (!b.IsKeyboardFocusWithin)
                {
                    HideQuick();
                }
            };
            return b;
        }

        private void ShowQuick()
        {
            if (_root == null)
            {
                PickFolder();
                return;
            }
            _quick.Visibility = Visibility.Visible;
            _quickBox.Text = "";
            FillQuick();
            Dispatcher.BeginInvoke(new Action(() => _quickBox.Focus()), DispatcherPriority.Input);
        }

        private void HideQuick() => _quick.Visibility = Visibility.Collapsed;

        private static bool Subsequence(string text, string q)
        {
            var j = 0;
            for (var i = 0; i < text.Length && j < q.Length; i++)
            {
                if (char.ToLowerInvariant(text[i]) == q[j])
                {
                    j++;
                }
            }
            return j == q.Length;
        }

        private void FillQuick()
        {
            var q = _quickBox.Text.Trim().ToLowerInvariant().Replace('/', '\\');
            IEnumerable<string> pick;
            if (q.Length == 0)
            {
                pick = _docs.Select(d => d.Path).Concat(_files).Distinct(StringComparer.OrdinalIgnoreCase).Take(40);
            }
            else
            {
                pick = _files.Select(f =>
                {
                    var name = Path.GetFileName(f).ToLowerInvariant();
                    var rel = Rel(f).ToLowerInvariant();
                    var score = name.StartsWith(q, StringComparison.Ordinal) ? 0 : name.Contains(q) ? 1 : rel.Contains(q) ? 2 : Subsequence(name, q) ? 3 : Subsequence(rel, q) ? 4 : -1;
                    return (f, score, rel.Length);
                }).Where(x => x.score >= 0).OrderBy(x => x.score).ThenBy(x => x.Length).Take(60).Select(x => x.f);
            }
            _quickList.Items.Clear();
            foreach (var f in pick)
            {
                var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 2, 0, 2) };
                row.Children.Add(FileIcon(f, false));
                var name = new TextBlock { Text = Path.GetFileName(f), FontSize = 13, Margin = new Thickness(4, 0, 10, 0), VerticalAlignment = VerticalAlignment.Center };
                name.SetResourceReference(TextBlock.ForegroundProperty, "B.Text");
                row.Children.Add(name);
                row.Children.Add(new TextBlock { Text = Path.GetDirectoryName(Rel(f)), Style = Style("T.Label"), VerticalAlignment = VerticalAlignment.Center });
                _quickList.Items.Add(new ListBoxItem { Content = row, Tag = f });
            }
            if (_quickList.Items.Count > 0)
            {
                _quickList.SelectedIndex = 0;
            }
        }

        private void OpenQuick()
        {
            if (!(_quickList.SelectedItem is ListBoxItem item) || !(item.Tag is string f))
            {
                return;
            }
            HideQuick();
            OpenFile(f);
        }

        // ---------- État ----------

        private void UpdateStatus()
        {
            var branch = _root == null ? null : Branch(_root);
            SetChip(_chipBranch, branch == null ? null : "⎇  " + branch);
            var dirty = _docs.Count(d => d.Dirty);
            SetChip(_chipDirty, dirty == 0 ? null : "● " + dirty + " non enregistré" + (dirty > 1 ? "s" : ""));
            var live = _ai.Items.Count(s => !s.Ended && !s.Install);
            SetChip(_chipSessions, live == 0 ? null : "● " + live + " assistant" + (live > 1 ? "s" : ""));
            var flows = _net.Snapshot();
            SetChip(_chipNet, flows.Count == 0 ? null : "⇅ " + flows.Count + " destination" + (flows.Count > 1 ? "s" : "") + (flows.Any(f => f.Kind == NetRole.Telemetry) ? " · télémétrie" : ""));
            UpdateCapsule();
        }

        private static void SetChip(TextBlock t, string text)
        {
            t.Text = text ?? "";
            ((FrameworkElement)t.Parent).Visibility = text == null ? Visibility.Collapsed : Visibility.Visible;
        }

        private void OnKeys(object sender, KeyEventArgs e)
        {
            var mods = Keyboard.Modifiers;
            var ctrl = mods.HasFlag(ModifierKeys.Control);
            var shift = mods.HasFlag(ModifierKeys.Shift);
            // Maj+Alt+F : formater le document (hors terminaux et conversations).
            if (mods == (ModifierKeys.Shift | ModifierKeys.Alt) && (e.Key == Key.System ? e.SystemKey : e.Key) == Key.F
                && !_ai.Stage.IsKeyboardFocusWithin && !_term.Stage.IsKeyboardFocusWithin)
            {
                FormatDoc();
                e.Handled = true;
                return;
            }
            if (!ctrl)
            {
                return;
            }
            var key = e.Key == Key.System ? e.SystemKey : e.Key;
            // Ctrl+ù (Ctrl+` en QWERTY) bascule la console, même depuis un terminal.
            if (key == Key.Oem3 || key == Key.Oem7)
            {
                ToggleTerminal();
                e.Handled = true;
                return;
            }
            if (_ai.Stage.IsKeyboardFocusWithin || _term.Stage.IsKeyboardFocusWithin)
            {
                return;
            }
            switch (key)
            {
                case Key.S:
                    if (shift)
                    {
                        SaveAll();
                    }
                    else
                    {
                        Save(_doc);
                    }
                    break;
                case Key.W:
                    if (_doc != null)
                    {
                        _ = Close(_doc);
                    }
                    break;
                case Key.F:
                    if (shift)
                    {
                        OpenPane("search");
                    }
                    else
                    {
                        ShowFind();
                    }
                    break;
                case Key.E:
                    if (shift)
                    {
                        TogglePane("explorer");
                    }
                    else
                    {
                        return;
                    }
                    break;
                case Key.P:
                    ShowQuick();
                    break;
                case Key.O:
                    PickFolder();
                    break;
                case Key.N:
                    _ = NewItem(SelectedFolder(), false);
                    break;
                case Key.G:
                    _ = GoToLinePrompt();
                    break;
                case Key.V:
                    if (shift && _md.Available)
                    {
                        _md.Cycle();
                    }
                    else
                    {
                        return;
                    }
                    break;
                case Key.B:
                    _leftHidden = !_leftHidden;
                    Layout(false);
                    break;
                case Key.Tab:
                    if (_docs.Count > 1 && _doc != null)
                    {
                        ShowDoc(_docs[(_docs.IndexOf(_doc) + (shift ? _docs.Count - 1 : 1)) % _docs.Count]);
                    }
                    break;
                default: return;
            }
            e.Handled = true;
        }

        // ---------- Accueil ----------

        private Border Welcome()
        {
            var s = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, MaxWidth = 720, Margin = new Thickness(40) };
            var title = new TextBlock { Text = "Atelier", FontSize = 32, FontWeight = FontWeights.Light };
            title.SetResourceReference(TextBlock.ForegroundProperty, "B.Text");
            s.Children.Add(title);
            s.Children.Add(new TextBlock { Text = "Votre code, et les assistants IA de votre abonnement à côté, sans clé d'API.", Style = Style("T.Sub"), Margin = new Thickness(0, 2, 0, 24) });
            var actions = new WrapPanel();
            actions.Children.Add(Card("", "Ouvrir un dossier", "Ctrl+O", PickFolder));
            actions.Children.Add(Card("", "Nouveau fichier", "Ctrl+N", () => _ = NewItem(SelectedFolder(), false)));
            actions.Children.Add(Card("", "Lancer un assistant", "Claude, Codex, Gemini…", () => LaunchMenu(_welcome, null)));
            actions.Children.Add(Card("", "Terminal", "Ctrl+ù", ToggleTerminal));
            s.Children.Add(actions);
            var rec = WelcomeHead("Récents");
            s.Children.Add(rec);
            s.Children.Add(_welcomeRecent);
            var b = new Border { Child = new ScrollViewer { Content = s, VerticalScrollBarVisibility = ScrollBarVisibility.Auto } };
            b.SetResourceReference(Border.BackgroundProperty, "B.Bg");
            return b;
        }

        private static Border Card(string glyph, string title, string hint, Action act)
        {
            var s = new StackPanel();
            var g = new TextBlock { Text = glyph, FontFamily = new FontFamily("Segoe MDL2 Assets"), FontSize = 20, Margin = new Thickness(0, 0, 0, 10) };
            g.SetResourceReference(TextBlock.ForegroundProperty, "B.Accent");
            s.Children.Add(g);
            var t = new TextBlock { Text = title, FontSize = 13, FontWeight = FontWeights.SemiBold };
            t.SetResourceReference(TextBlock.ForegroundProperty, "B.Text");
            s.Children.Add(t);
            s.Children.Add(new TextBlock { Text = hint, Style = Style("T.Label"), Margin = new Thickness(0, 2, 0, 0) });
            var b = new Border { Child = s, Width = 158, Padding = new Thickness(14, 12, 14, 12), Margin = new Thickness(0, 0, 10, 10), CornerRadius = new CornerRadius(10), BorderThickness = new Thickness(1), Cursor = Cursors.Hand };
            b.SetResourceReference(Border.BackgroundProperty, "B.Panel");
            b.SetResourceReference(Border.BorderBrushProperty, "B.Stroke");
            b.MouseEnter += (o, e) => b.SetResourceReference(Border.BorderBrushProperty, "B.Accent");
            b.MouseLeave += (o, e) => b.SetResourceReference(Border.BorderBrushProperty, "B.Stroke");
            b.MouseLeftButtonUp += (o, e) => act();
            return b;
        }

        private void FillWelcome()
        {
            _welcomeRecent.Children.Clear();
            var list = (Settings.Current.CodeRecent ?? new List<string>()).Where(Directory.Exists).Take(6).ToList();
            if (list.Count == 0)
            {
                _welcomeRecent.Children.Add(new TextBlock { Text = "Aucun projet récent.", Style = Style("T.Label") });
            }
            foreach (var p in list)
            {
                var path = p;
                var row = new StackPanel { Orientation = Orientation.Horizontal, Cursor = Cursors.Hand, Margin = new Thickness(0, 3, 0, 3), Background = Brushes.Transparent };
                var n = new TextBlock { Text = Path.GetFileName(p.TrimEnd('\\')), FontSize = 13 };
                n.SetResourceReference(TextBlock.ForegroundProperty, "B.Accent");
                row.Children.Add(n);
                row.Children.Add(new TextBlock { Text = "   " + Path.GetDirectoryName(p.TrimEnd('\\')), Style = Style("T.Label"), VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 480 });
                row.MouseLeftButtonUp += (s, e) => OpenFolder(path);
                _welcomeRecent.Children.Add(row);
            }
        }

        private static TextBlock WelcomeHead(string text)
        {
            var t = new TextBlock { Text = text, FontSize = 14, Margin = new Thickness(0, 16, 0, 8) };
            t.SetResourceReference(TextBlock.ForegroundProperty, "B.Text");
            return t;
        }

        // ---------- Assistants à droite, terminaux à gauche ----------

        /// <summary>
        /// Panneau de droite : la liste des conversations (rangées en groupes repliables), la conversation ouverte en dessous,
        /// la zone de saisie en bas. « + » démarre une conversation avec l'agent choisi.
        /// </summary>
        private Border BuildAiPanel()
        {
            var g = new Grid();
            g.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            g.RowDefinitions.Add(new RowDefinition { Height = new GridLength(230), MinHeight = 70 });
            g.RowDefinitions.Add(new RowDefinition { Height = new GridLength(5) });
            g.RowDefinitions.Add(new RowDefinition { MinHeight = 120 });
            g.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            var head = new DockPanel { Margin = new Thickness(14, 8, 6, 4) };
            var tools = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            var add = Tool("", "Nouvelle conversation : choisir l'agent", null, 12);
            add.Click += (s, e) => LaunchMenu(add, null);
            tools.Children.Add(add);
            tools.Children.Add(Tool("", "Nouveau groupe de conversations", () => _ = NewGroup(null), 12));
            tools.Children.Add(Tool("", "Agents : installer, connecter, réglages", () => ShowCatalog(!_catalogShown), 12));
            tools.Children.Add(Tool("", "Masquer le panneau", () => ShowAi(false), 11));
            DockPanel.SetDock(tools, Dock.Right);
            head.Children.Add(tools);
            var t = new TextBlock { Text = "Conversations", FontSize = 13, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
            t.SetResourceReference(TextBlock.ForegroundProperty, "B.Text");
            head.Children.Add(t);
            g.Children.Add(head);

            var list = new ScrollViewer { Content = _convList, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Padding = new Thickness(6, 0, 6, 6) };
            Grid.SetRow(list, 1);
            g.Children.Add(list);
            var split = new GridSplitter { HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Stretch, ResizeDirection = GridResizeDirection.Rows, ResizeBehavior = GridResizeBehavior.PreviousAndNext, Cursor = Cursors.SizeNS };
            split.SetResourceReference(Control.BackgroundProperty, "B.Stroke");
            split.Height = 1;
            Grid.SetRow(split, 2);
            g.Children.Add(split);

            var body = new Grid();
            _ai.Stage.Margin = new Thickness(10, 6, 6, 0);
            body.Children.Add(_ai.Stage);
            _catalog = BuildAgentsView();
            body.Children.Add(_catalog);
            Grid.SetRow(body, 3);
            g.Children.Add(body);

            // Zone de saisie : toujours là, comme dans une conversation.
            var box = new Grid { Margin = new Thickness(10, 6, 10, 10) };
            box.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            box.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            _ask.AcceptsReturn = true;
            _ask.TextWrapping = TextWrapping.Wrap;
            _ask.MinHeight = 64;
            _ask.MaxHeight = 200;
            _ask.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
            _ask.Padding = new Thickness(10, 8, 10, 8);
            _ask.BorderThickness = new Thickness(0);
            _ask.Background = Brushes.Transparent;
            _ask.ToolTip = "Entrée : envoyer à l'agent · Maj+Entrée : nouvelle ligne";
            _ask.KeyDown += (s, e) =>
            {
                if (e.Key == Key.Enter && !Keyboard.Modifiers.HasFlag(ModifierKeys.Shift))
                {
                    e.Handled = true;
                    SendAsk();
                }
            };
            var hint = new TextBlock { Text = "Écrire à l'agent…", Margin = new Thickness(12, 9, 0, 0), IsHitTestVisible = false };
            hint.SetResourceReference(TextBlock.ForegroundProperty, "B.Dim");
            _ask.TextChanged += (s, e) => hint.Visibility = _ask.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            var input = new Grid();
            input.Children.Add(_ask);
            input.Children.Add(hint);
            box.Children.Add(input);
            var actions = new DockPanel { Margin = new Thickness(6, 0, 6, 6) };
            var send = Btn("Envoyer", (s, e) => SendAsk(), "Envoie le texte à la conversation ouverte (Entrée)", "Btn.Primary");
            send.Padding = new Thickness(12, 3, 12, 3);
            DockPanel.SetDock(send, Dock.Right);
            actions.Children.Add(send);
            var attach = new StackPanel { Orientation = Orientation.Horizontal };
            attach.Children.Add(Tool("", "Joindre le fichier ouvert : l'agent le lira", () =>
            {
                if (_doc != null)
                {
                    Attach(_doc.Path);
                }
                else
                {
                    Toast.Show("Aucun fichier ouvert.", ToastKind.Info);
                }
            }, 12));
            attach.Children.Add(Tool("", "Joindre la sélection de l'éditeur, avec son fichier et ses lignes", AttachSelection, 12));
            _askTarget.Style = Style("T.Label");
            _askTarget.VerticalAlignment = VerticalAlignment.Center;
            _askTarget.Margin = new Thickness(8, 0, 0, 0);
            _askTarget.TextTrimming = TextTrimming.CharacterEllipsis;
            attach.Children.Add(_askTarget);
            actions.Children.Add(attach);
            Grid.SetRow(actions, 1);
            box.Children.Add(actions);
            var frame = new Border { Child = box, CornerRadius = new CornerRadius(12), BorderThickness = new Thickness(1) };
            frame.SetResourceReference(Border.BackgroundProperty, "B.Input");
            frame.SetResourceReference(Border.BorderBrushProperty, "B.Stroke");
            var holder = new Border { Child = frame, Padding = new Thickness(10, 4, 10, 10) };
            Grid.SetRow(holder, 4);
            g.Children.Add(holder);
            RenderConversations();
            return Flat(g, "B.Panel", new Thickness(1, 0, 0, 0));
        }

        // ---------- Liste des conversations ----------

        private void RenderConversations()
        {
            _convList.Children.Clear();
            if (_ai.Items.Count == 0 && _groups.Count == 0)
            {
                var n = Note("Aucune conversation. « + » en démarre une avec l'agent de votre choix ; les groupes rangent les conversations par sujet.", "T.Label", 0);
                n.Margin = new Thickness(8, 6, 8, 0);
                _convList.Children.Add(n);
                return;
            }
            foreach (var s in _ai.Items.Where(x => x.Group == null))
            {
                _convList.Children.Add(ConvRow(s, 0));
            }
            foreach (var name in _groups)
            {
                if (_convList.Children.Count > 0)
                {
                    _convList.Children.Add(new Border { Height = 6 });
                }
                var group = name;
                var open = !_closedGroups.Contains(group);
                _convList.Children.Add(GroupRow(group, open));
                if (!open)
                {
                    continue;
                }
                var members = _ai.Items.Where(x => x.Group == group).ToList();
                foreach (var s in members)
                {
                    _convList.Children.Add(ConvRow(s, 1));
                }
                if (members.Count == 0)
                {
                    var empty = new TextBlock { Text = "Vide : « + » sur le groupe y démarre une conversation.", FontSize = 11.5, Margin = new Thickness(26, 2, 8, 4), TextWrapping = TextWrapping.Wrap };
                    empty.SetResourceReference(TextBlock.ForegroundProperty, "B.Dim");
                    _convList.Children.Add(empty);
                }
            }
        }

        private FrameworkElement GroupRow(string group, bool open)
        {
            var row = new DockPanel { Background = Brushes.Transparent, Cursor = Cursors.Hand, Margin = new Thickness(2, 2, 0, 2), Height = 26 };
            var tools = new StackPanel { Orientation = Orientation.Horizontal, Visibility = Visibility.Hidden };
            var add = Tool("", "Nouvelle conversation dans ce groupe", null, 10);
            add.Click += (s, e) => LaunchMenu(add, group);
            tools.Children.Add(add);
            var more = Tool("", "Groupe : renommer, supprimer", null, 10);
            more.Click += (s, e) =>
            {
                var m = new ContextMenu { PlacementTarget = more, Placement = PlacementMode.Bottom };
                void Item(string h, Action a)
                {
                    var i = new MenuItem { Header = h };
                    i.Click += (o, x) => a();
                    m.Items.Add(i);
                }
                Item("Renommer le groupe…", () => _ = RenameGroup(group));
                Item("Supprimer le groupe (les conversations restent)", () => DeleteGroup(group));
                m.IsOpen = true;
            };
            tools.Children.Add(more);
            DockPanel.SetDock(tools, Dock.Right);
            row.Children.Add(tools);
            var label = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0) };
            var t = new TextBlock { Text = group, FontSize = 12, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
            t.SetResourceReference(TextBlock.ForegroundProperty, "B.Dim");
            label.Children.Add(t);
            var chevron = new TextBlock { Text = open ? "" : "", Style = Style("T.Icon"), FontSize = 8, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(7, 1, 0, 0) };
            label.Children.Add(chevron);
            var count = _ai.Items.Count(x => x.Group == group);
            if (!open && count > 0)
            {
                label.Children.Add(new TextBlock { Text = "  " + count, Style = Style("T.Label"), VerticalAlignment = VerticalAlignment.Center });
            }
            row.Children.Add(label);
            row.MouseEnter += (s, e) => tools.Visibility = Visibility.Visible;
            row.MouseLeave += (s, e) => tools.Visibility = Visibility.Hidden;
            row.MouseLeftButtonUp += (s, e) =>
            {
                if (e.OriginalSource is DependencyObject d && FindButton(d) != null)
                {
                    return;
                }
                if (!_closedGroups.Remove(group))
                {
                    _closedGroups.Add(group);
                }
                RenderConversations();
            };
            return row;
        }

        private FrameworkElement ConvRow(Session s, int indent)
        {
            var selected = s == _ai.Current && !_catalogShown;
            var row = new DockPanel { Height = 30 };
            var right = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            var more = Tool("", "Conversation : renommer, déplacer, fermer", null, 10);
            more.Visibility = selected ? Visibility.Visible : Visibility.Hidden;
            more.Click += (o, e) => ConvMenu(s, more);
            var dot = new TextBlock { Text = "●", FontSize = 9, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 6, 0), Visibility = Visibility.Collapsed };
            if (s.Unread && !selected)
            {
                dot.Visibility = Visibility.Visible;
                dot.SetResourceReference(TextBlock.ForegroundProperty, "B.Accent");
                dot.ToolTip = "Nouvelle réponse";
            }
            else if (s.Ended)
            {
                dot.Visibility = Visibility.Visible;
                dot.SetResourceReference(TextBlock.ForegroundProperty, "B.Dim");
                dot.ToolTip = "Terminée";
            }
            right.Children.Add(dot);
            right.Children.Add(more);
            DockPanel.SetDock(right, Dock.Right);
            row.Children.Add(right);
            var glyph = new TextBlock { Text = s.Install ? "" : s.Agent.Glyph, Style = Style("T.Icon"), FontSize = 11, Width = 18, VerticalAlignment = VerticalAlignment.Center };
            glyph.SetResourceReference(TextBlock.ForegroundProperty, s.Ended ? "B.Dim" : "B.Accent");
            glyph.ToolTip = s.Agent.Name;
            row.Children.Add(glyph);
            var name = new TextBlock { Text = s.Label, FontSize = 12.5, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(6, 0, 0, 0) };
            name.SetResourceReference(TextBlock.ForegroundProperty, s.Ended ? "B.Dim" : "B.Text");
            row.Children.Add(name);
            var b = new Border { Child = row, CornerRadius = new CornerRadius(7), Padding = new Thickness(8 + indent * 16, 0, 2, 0), Margin = new Thickness(0, 1, 0, 1), Cursor = Cursors.Hand, ToolTip = s.Agent.Name + (s.Ended ? " · terminée" : "") };
            if (selected)
            {
                b.SetResourceReference(Border.BackgroundProperty, "B.PanelHi");
            }
            else
            {
                b.Background = Brushes.Transparent;
            }
            b.MouseEnter += (o, e) =>
            {
                more.Visibility = Visibility.Visible;
                if (!selected)
                {
                    b.SetResourceReference(Border.BackgroundProperty, "B.Bg");
                }
            };
            b.MouseLeave += (o, e) =>
            {
                if (!selected)
                {
                    more.Visibility = Visibility.Hidden;
                    b.Background = Brushes.Transparent;
                }
            };
            b.MouseLeftButtonUp += (o, e) =>
            {
                if (e.OriginalSource is DependencyObject d && FindButton(d) != null)
                {
                    return;
                }
                Open(s);
            };
            b.MouseRightButtonUp += (o, e) =>
            {
                ConvMenu(s, b);
                e.Handled = true;
            };
            return b;
        }

        private void Open(Session s)
        {
            s.Unread = false;
            _catalogShown = false;
            Select(_ai, s);
            ShowCatalog(false);
        }

        private void ConvMenu(Session s, FrameworkElement anchor)
        {
            var m = new ContextMenu { PlacementTarget = anchor, Placement = PlacementMode.Bottom };
            void Item(ItemsControl into, string h, Action a)
            {
                var i = new MenuItem { Header = h };
                i.Click += (o, x) => a();
                into.Items.Add(i);
            }
            Item(m, "Renommer…", () => _ = RenameConv(s));
            var move = new MenuItem { Header = "Déplacer vers" };
            if (s.Group != null)
            {
                Item(move, "Hors groupe", () =>
                {
                    s.Group = null;
                    RenderConversations();
                });
            }
            foreach (var g in _groups.Where(x => x != s.Group))
            {
                var target = g;
                Item(move, target, () =>
                {
                    s.Group = target;
                    _closedGroups.Remove(target);
                    RenderConversations();
                });
            }
            if (move.Items.Count > 0)
            {
                move.Items.Add(new Separator());
            }
            Item(move, "Nouveau groupe…", () => _ = NewGroup(s));
            m.Items.Add(move);
            if (_doc != null)
            {
                Item(m, "Joindre le fichier ouvert", () =>
                {
                    Open(s);
                    Attach(_doc.Path);
                });
            }
            m.Items.Add(new Separator());
            Item(m, s.Ended ? "Retirer de la liste" : "Fermer la conversation (arrête l'agent)", () => _ = CloseSession(s, false));
            m.IsOpen = true;
        }

        private async Task RenameConv(Session s)
        {
            var name = (await Dlg.Prompt("Renommer la conversation", "Nom", s.Label))?.Trim();
            if (string.IsNullOrEmpty(name))
            {
                return;
            }
            s.Label = name.Length > 80 ? name.Substring(0, 80) : name;
            if (s.Caption != null)
            {
                s.Caption.Text = s.Label;
            }
            RenderConversations();
            Select(_ai, _ai.Current);
        }

        private static string CleanGroup(string name)
        {
            name = (name ?? "").Replace('\r', ' ').Replace('\n', ' ').Trim();
            return name.Length == 0 ? null : name.Length > 60 ? name.Substring(0, 60) : name;
        }

        private async Task NewGroup(Session move)
        {
            var name = CleanGroup(await Dlg.Prompt("Nouveau groupe", "Nom du groupe (un sujet, un projet…)", "Nouveau groupe"));
            if (name == null)
            {
                return;
            }
            if (!_groups.Contains(name))
            {
                _groups.Add(name);
            }
            if (move != null)
            {
                move.Group = name;
            }
            SaveGroups();
            RenderConversations();
        }

        private async Task RenameGroup(string group)
        {
            var name = CleanGroup(await Dlg.Prompt("Renommer le groupe", "Nom", group));
            if (name == null || name == group || _groups.Contains(name))
            {
                return;
            }
            _groups[_groups.IndexOf(group)] = name;
            foreach (var s in _ai.Items.Where(x => x.Group == group))
            {
                s.Group = name;
            }
            if (_closedGroups.Remove(group))
            {
                _closedGroups.Add(name);
            }
            SaveGroups();
            RenderConversations();
        }

        private void DeleteGroup(string group)
        {
            _groups.Remove(group);
            _closedGroups.Remove(group);
            foreach (var s in _ai.Items.Where(x => x.Group == group))
            {
                s.Group = null;
            }
            SaveGroups();
            RenderConversations();
        }

        private void SaveGroups()
        {
            Settings.Current.CodeGroups = _groups.ToList();
            Settings.Save();
        }

        /// <summary>Outil Terminal de la colonne de gauche : onglets de terminaux dans le dossier du projet.</summary>
        private FrameworkElement BuildTerminalPane()
        {
            var g = new Grid();
            g.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            g.RowDefinitions.Add(new RowDefinition());
            g.Children.Add(new ScrollViewer { Content = _term.Tabs, HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled, Margin = new Thickness(8, 0, 8, 4) });
            var empty = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            var ps = Btn("Ouvrir PowerShell", (s, e) => NewShell(false, null), "Terminal dans le dossier du projet");
            empty.Children.Add(ps);
            _term.Empty = empty;
            _term.Stage.Children.Add(empty);
            _term.Stage.Margin = new Thickness(8, 0, 4, 4);
            Grid.SetRow(_term.Stage, 1);
            g.Children.Add(_term.Stage);
            return g;
        }

        private void ShellMenu(FrameworkElement anchor)
        {
            var m = new ContextMenu { PlacementTarget = anchor, Placement = PlacementMode.Bottom };
            var ps = new MenuItem { Header = "PowerShell" };
            ps.Click += (o, a) => NewShell(false, null);
            var cmd = new MenuItem { Header = "Invite de commandes" };
            cmd.Click += (o, a) => NewShell(true, null);
            m.Items.Add(ps);
            m.Items.Add(cmd);
            m.IsOpen = true;
        }

        private void ShowAi(bool show)
        {
            if (!show && _aiPanel.Visibility == Visibility.Visible && _aiCol.ActualWidth > 0)
            {
                _aiWidth = _aiCol.ActualWidth;
            }
            _aiPanel.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            _aiCol.MinWidth = show ? 300 : 0;
            _aiCol.Width = new GridLength(show ? _aiWidth : 0);
            _aiSplitCol.Width = new GridLength(show ? 5 : 0);
            MarkToggles();
        }

        private void ShowCatalog(bool show)
        {
            _catalogShown = show;
            if (show)
            {
                _ = Detect();
            }
            var catalog = show || _ai.Items.Count == 0;
            _catalog.Visibility = catalog ? Visibility.Visible : Visibility.Collapsed;
            RenderConversations();
            _ai.Stage.Visibility = catalog ? Visibility.Collapsed : Visibility.Visible;
        }

        private void ToggleTerminal()
        {
            var p = _panes["terminal"];
            if (_stack.Contains(p) && !_leftHidden)
            {
                ClosePane(p);
                return;
            }
            OpenPane("terminal");
            if (_term.Items.Count == 0)
            {
                NewShell(false, null);
            }
            else if (_term.Current != null)
            {
                Dispatcher.BeginInvoke(new Action(() => _term.Current.View.Focus()), DispatcherPriority.Input);
            }
        }

        /// <summary>Menu « Lancer » : assistants installés d'abord, puis ceux à installer.</summary>
        private async void LaunchMenu(FrameworkElement anchor, string group)
        {
            await Detect();
            var m = new ContextMenu { PlacementTarget = anchor, Placement = PlacementMode.Bottom };
            var agents = AiAgents.All();
            foreach (var a in agents.Where(a => a.IsCustom || _found.ContainsKey(a.Id)))
            {
                var agent = a;
                var i = new MenuItem { Header = a.Name + "   " + a.Vendor, Icon = new TextBlock { Text = a.Glyph, Style = Style("T.Icon") } };
                i.Click += (s, e) => Launch(agent, null, group);
                m.Items.Add(i);
            }
            var missing = agents.Where(a => !a.IsCustom && !_found.ContainsKey(a.Id)).ToList();
            if (missing.Count > 0)
            {
                var more = new MenuItem { Header = "Installer…" };
                foreach (var a in missing)
                {
                    var agent = a;
                    var i = new MenuItem { Header = a.Name + "   " + a.Vendor };
                    i.Click += (s, e) => _ = Install(agent);
                    more.Items.Add(i);
                }
                m.Items.Add(more);
            }
            m.Items.Add(new Separator());
            var manage = new MenuItem { Header = "Catalogue et réglages…" };
            manage.Click += (o, a) =>
            {
                ShowAi(true);
                ShowCatalog(true);
            };
            m.Items.Add(manage);
            m.IsOpen = true;
        }

        private void NewShell(bool cmd, string dir)
        {
            var shell = new AiAgent { Id = "shell", Name = cmd ? "Invite de commandes" : "PowerShell", Glyph = "" };
            var env = AiAgents.ChildEnv(shell, false, false);
            var n = _term.Items.Count(s => s.Agent.Name == shell.Name) + 1;
            var exe = cmd ? Sh.System32("cmd.exe") : Sh.System32(@"WindowsPowerShell\v1.0\powershell.exe");
            if (!_stack.Contains(_panes["terminal"]) || _leftHidden)
            {
                OpenPane("terminal");
            }
            Start(_term, shell, (cmd ? "cmd" : "PowerShell") + (n > 1 ? " " + n : ""), exe, cmd ? "/d" : "-NoLogo", dir ?? _root ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), env, false, true);
        }

        private IEnumerable<Session> AllSessions => _ai.Items.Concat(_term.Items);

        private void Start(Deck deck, AiAgent a, string label, string exe, string args, string cwd, Dictionary<string, string> env, bool install, bool shell)
        {
            if (!ConPty.Supported)
            {
                Toast.Show("Terminal intégré indisponible : Windows 10 1809 ou plus récent requis.", ToastKind.Error);
                return;
            }
            var s = new Session { Agent = a, Label = label, Install = install, Shell = shell, Deck = deck, Term = new TermSession(label, 100, 30) };
            try
            {
                s.Term.Start(exe, args, cwd, env);
            }
            catch (Exception ex)
            {
                s.Term.Dispose();
                Toast.Show(a.Name + " n'a pas pu démarrer : " + ex.Message, ToastKind.Error);
                return;
            }
            s.Pid = s.Term.ProcessId;
            _net.Track(s.Pid, label);
            s.View = new TerminalView(s.Term) { Visibility = Visibility.Collapsed };
            deck.Stage.Children.Add(s.View);
            s.Tab = SessionTab(s);
            if (deck == _ai)
            {
                s.Group = _pendingGroup;
                // Réponse dans une conversation qui n'est pas affichée : point bleu dans la liste.
                s.Term.Text += _ => Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (s.Unread || (s == _ai.Current && !_catalogShown) || s.Ended)
                    {
                        return;
                    }
                    s.Unread = true;
                    RenderConversations();
                }));
            }
            else
            {
                deck.Tabs.Children.Add(s.Tab);
            }
            _pendingGroup = null;
            deck.Items.Add(s);
            s.Term.Ended += () => Dispatcher.BeginInvoke(new Action(() => Ended(s)));
            RefreshFilter();
            if (!shell)
            {
                Journal.Note("Atelier : " + label, "Dans " + cwd + (Settings.Current.CodeAccountOnly && a.ApiVariables.Length > 0 ? ". Clés d'API retirées : " + string.Join(", ", a.ApiVariables) + "." : "."));
                ShowAi(true);
                ShowCatalog(false);
            }
            Select(deck, s);
            UpdateStatus();
        }

        private void Ended(Session s)
        {
            if (s.Ended)
            {
                return;
            }
            s.Ended = true;
            _net.Untrack(s.Pid);
            // Un terminal fermé par « exit » disparaît ; une session d'assistant reste lisible.
            if (s.Shell)
            {
                _ = CloseSession(s, true);
                return;
            }
            s.Caption.Text = s.Label + " · terminée";
            RenderConversations();
            if (s.Install)
            {
                _ = Detect();
            }
            if (s == s.Deck.Current)
            {
                Select(s.Deck, s);
            }
            UpdateStatus();
        }

        private Border SessionTab(Session s)
        {
            s.Caption = new TextBlock { Text = s.Label, FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
            s.Caption.SetResourceReference(TextBlock.ForegroundProperty, "B.Text");
            var glyph = new TextBlock { Text = s.Install ? "" : s.Agent.Glyph, Style = Style("T.Icon"), FontSize = 11, Margin = new Thickness(0, 0, 7, 0), VerticalAlignment = VerticalAlignment.Center };
            glyph.SetResourceReference(TextBlock.ForegroundProperty, s.Shell ? "B.Dim" : "B.Accent");
            var close = new Button { Content = "", Style = Style("Btn.Icon"), FontSize = 8, Padding = new Thickness(5), Margin = new Thickness(4, 0, 0, 0), ToolTip = s.Shell ? "Fermer le terminal" : "Fermer (arrête l'assistant)" };
            close.Click += (o, e) => _ = CloseSession(s, false);
            var row = new StackPanel { Orientation = Orientation.Horizontal };
            row.Children.Add(glyph);
            row.Children.Add(s.Caption);
            row.Children.Add(close);
            var tab = new Border { Child = row, CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1), Padding = new Thickness(8, 2, 2, 2), Margin = new Thickness(0, 0, 4, 0), Cursor = Cursors.Hand, Background = Brushes.Transparent, BorderBrush = Brushes.Transparent };
            tab.MouseLeftButtonUp += (o, e) =>
            {
                if (e.Handled)
                {
                    return;
                }
                Select(s.Deck, s);
                if (!s.Shell)
                {
                    ShowCatalog(false);
                }
            };
            return tab;
        }

        private async Task CloseSession(Session s, bool quiet)
        {
            if (!quiet && !s.Ended && !s.Shell && !await Dlg.Confirm("Fermer la session", "« " + s.Label + " » est encore en cours. La fermer arrête l'assistant et ses commandes.", "Fermer", Risk.Caution))
            {
                return;
            }
            var deck = s.Deck;
            var i = deck.Items.IndexOf(s);
            if (i < 0)
            {
                return;
            }
            deck.Items.Remove(s);
            _net.Untrack(s.Pid);
            s.View.Detach();
            s.Term.Dispose();
            deck.Stage.Children.Remove(s.View);
            deck.Tabs.Children.Remove(s.Tab);
            if (deck.Current == s)
            {
                Select(deck, deck.Items.Count == 0 ? null : deck.Items[Math.Min(i, deck.Items.Count - 1)]);
            }
            if (deck == _ai)
            {
                ShowCatalog(_catalogShown);
                RenderConversations();
            }
            RefreshFilter();
            UpdateStatus();
        }

        private void Select(Deck deck, Session s)
        {
            deck.Current = s;
            foreach (var x in deck.Items)
            {
                var on = x == s;
                x.View.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
                if (on)
                {
                    x.Tab.SetResourceReference(Border.BackgroundProperty, "B.Bg");
                    x.Tab.SetResourceReference(Border.BorderBrushProperty, "B.Stroke");
                }
                else
                {
                    x.Tab.Background = Brushes.Transparent;
                    x.Tab.BorderBrush = Brushes.Transparent;
                }
            }
            if (deck.Empty != null)
            {
                deck.Empty.Visibility = s == null ? Visibility.Visible : Visibility.Collapsed;
            }
            if (deck == _ai)
            {
                var live = s != null && !s.Install && !s.Ended;
                if (s != null)
                {
                    s.Unread = false;
                }
                _askTarget.Text = live ? "→ " + s.Label : s == null ? "aucune conversation ouverte" : s.Label + " : terminée";
            }
            if (s != null)
            {
                Dispatcher.BeginInvoke(new Action(() => s.View.Focus()), DispatcherPriority.Input);
            }
        }

        private Session Live()
        {
            var cur = _ai.Current;
            var s = cur != null && !cur.Ended && !cur.Install ? cur : _ai.Items.LastOrDefault(x => !x.Ended && !x.Install);
            if (s != null)
            {
                if (s != cur)
                {
                    Select(_ai, s);
                }
                ShowCatalog(false);
                return s;
            }
            Toast.Show("Aucun assistant en cours : lancez-en un avec « Lancer un assistant ».", ToastKind.Info);
            return null;
        }

        private void Attach(string path)
        {
            var s = Live();
            if (s == null)
            {
                return;
            }
            s.Term.Paste(AiAgents.Mention(_root, path) + " ");
            ShowAi(true);
            s.View.Focus();
        }

        private void AttachSelection()
        {
            var s = Live();
            if (s == null)
            {
                return;
            }
            if (_doc == null || _doc.Ed.Box.SelectionLength == 0)
            {
                Toast.Show("Sélectionnez d'abord un passage dans l'éditeur.", ToastKind.Info);
                return;
            }
            var box = _doc.Ed.Box;
            var from = box.GetLineIndexFromCharacterIndex(box.SelectionStart) + 1;
            var to = box.GetLineIndexFromCharacterIndex(box.SelectionStart + box.SelectionLength - 1) + 1;
            var fence = _doc.Ed.Lang.Name.Split(' ')[0].ToLowerInvariant();
            s.Term.Paste("Dans " + AiAgents.Mention(_root, _doc.Path) + " (lignes " + from + "-" + to + ") :\n```" + fence + "\n" + box.SelectedText.TrimEnd('\n') + "\n```\n");
            s.View.Focus();
        }

        private void SendAsk()
        {
            var text = _ask.Text.Trim();
            if (text.Length == 0)
            {
                return;
            }
            var s = Live();
            if (s == null)
            {
                return;
            }
            s.Term.Paste(text);
            s.Term.Send("\r");
            _ask.Clear();
        }

        // ---------- Outil Assistants ----------

        private FrameworkElement BuildAgentsView()
        {
            var stack = new StackPanel { Margin = new Thickness(12, 0, 10, 12) };
            stack.Children.Add(Note("Chaque assistant tourne avec votre compte (abonnement Claude, ChatGPT, Google, GitHub…), sans clé d'API.", "T.Label", 0));
            var account = new CheckBox { Content = new TextBlock { Text = "Abonnement uniquement : retirer les clés d'API de l'environnement", TextWrapping = TextWrapping.Wrap }, IsChecked = Settings.Current.CodeAccountOnly, Margin = new Thickness(0, 8, 0, 0), ToolTip = "Sans cette précaution, une variable ANTHROPIC_API_KEY ou OPENAI_API_KEY ferait facturer l'usage à la clé au lieu de votre forfait." };
            account.Checked += (s, e) =>
            {
                Settings.Current.CodeAccountOnly = true;
                Settings.Save();
            };
            account.Unchecked += (s, e) =>
            {
                Settings.Current.CodeAccountOnly = false;
                Settings.Save();
            };
            stack.Children.Add(account);
            var quiet = new CheckBox { Content = new TextBlock { Text = "Couper la télémétrie non essentielle quand l'outil le permet", TextWrapping = TextWrapping.Wrap }, IsChecked = Settings.Current.CodeQuiet, Margin = new Thickness(0, 6, 0, 10), ToolTip = "Claude Code : télémétrie, rapports d'erreurs et vérifications non essentielles désactivés (CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC). L'outil Réseau montre la différence." };
            quiet.Checked += (s, e) =>
            {
                Settings.Current.CodeQuiet = true;
                Settings.Save();
            };
            quiet.Unchecked += (s, e) =>
            {
                Settings.Current.CodeQuiet = false;
                Settings.Save();
            };
            stack.Children.Add(quiet);
            var again = Btn("Chercher de nouveau les agents installés", (s, e) => _ = Detect(), "Après une installation faite hors de Vigie");
            again.HorizontalAlignment = HorizontalAlignment.Left;
            again.Margin = new Thickness(0, 0, 0, 8);
            stack.Children.Add(again);
            stack.Children.Add(_agentList);
            var add = Btn("Ajouter un assistant…", (s, e) => _ = AddCustom(), "Une autre CLI (aider, opencode, cursor-agent…) : son nom et sa commande");
            add.HorizontalAlignment = HorizontalAlignment.Left;
            add.Margin = new Thickness(0, 6, 0, 0);
            stack.Children.Add(add);
            RenderAgents();
            return new ScrollViewer { Content = stack, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
        }

        /// <summary>
        /// Cherche les agents installés. Relancée à chaque ouverture du menu « + » et du catalogue : un outil installé
        /// pendant que Vigie tourne, dans un terminal à part, est vu tout de suite.
        /// </summary>
        private Task Detect() => _detection ?? (_detection = DetectNow());

        private async Task DetectNow()
        {
            try
            {
                var agents = AiAgents.All().Where(a => !a.IsCustom).ToList();
                var found = await Task.Run(() =>
                {
                    var d = new Dictionary<string, string>();
                    foreach (var a in agents)
                    {
                        // Une erreur sur un agent ne doit pas faire croire que tous manquent.
                        try
                        {
                            d[a.Id] = AiAgents.Locate(a);
                        }
                        catch (Exception ex)
                        {
                            Journal.Note("Atelier : recherche de " + a.Name + " impossible", ex.Message);
                        }
                    }
                    return d;
                });
                _found.Clear();
                foreach (var kv in found)
                {
                    if (kv.Value != null)
                    {
                        _found[kv.Key] = kv.Value;
                    }
                }
            }
            finally
            {
                _detected = true;
                _detection = null;
                RenderAgents();
            }
        }

        private void RenderAgents()
        {
            _agentList.Children.Clear();
            foreach (var a in AiAgents.All())
            {
                _agentList.Children.Add(AgentCard(a));
            }
        }

        /// <summary>Une ligne par assistant : icône, nom, état ; un bouton principal et un menu pour le reste.</summary>
        private Border AgentCard(AiAgent a)
        {
            var installed = a.IsCustom || _found.ContainsKey(a.Id);
            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(28) });
            grid.ColumnDefinitions.Add(new ColumnDefinition());
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var glyph = new TextBlock { Text = a.Glyph, Style = Style("T.Icon"), FontSize = 15, VerticalAlignment = VerticalAlignment.Center };
            glyph.SetResourceReference(TextBlock.ForegroundProperty, installed ? "B.Accent" : "B.Dim");
            grid.Children.Add(glyph);

            var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            var name = new TextBlock { Text = a.Name, FontSize = 12.5, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis };
            name.SetResourceReference(TextBlock.ForegroundProperty, "B.Text");
            text.Children.Add(name);
            var state = new TextBlock { FontSize = 11, TextTrimming = TextTrimming.CharacterEllipsis };
            state.Text = a.IsCustom ? a.CustomCommand : (installed ? "● " : "") + a.Vendor + (installed ? "" : _detected ? " · non installé" : " · recherche…");
            state.SetResourceReference(TextBlock.ForegroundProperty, installed && !a.IsCustom ? "B.Good" : "B.Dim");
            text.Children.Add(state);
            var tip = a.Account + (string.IsNullOrEmpty(a.LoginHint) ? "" : "\n\n" + a.LoginHint) + (string.IsNullOrEmpty(a.PrivacyHint) ? "" : "\n\nConfidentialité : " + a.PrivacyHint);
            text.ToolTip = new TextBlock { Text = a.IsCustom ? a.CustomCommand : tip, TextWrapping = TextWrapping.Wrap, MaxWidth = 380 };
            Grid.SetColumn(text, 1);
            grid.Children.Add(text);

            var buttons = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            Button main = installed ? Btn("Lancer", (s, e) => Launch(a, null), "Nouvelle session dans le dossier du projet", "Btn.Primary")
                : Btn("Installer", (s, e) => _ = Install(a), "Montre la commande officielle avant de la lancer");
            main.Padding = new Thickness(10, 3, 10, 3);
            main.Margin = new Thickness(6, 0, 0, 0);
            buttons.Children.Add(main);
            var more = Tool("", "Plus : connexion, mise à jour, confidentialité", null, 11);
            more.Click += (s, e) =>
            {
                var m = new ContextMenu { PlacementTarget = more, Placement = PlacementMode.Bottom };
                void Item(string h, Action act)
                {
                    var i = new MenuItem { Header = h };
                    i.Click += (o, x) => act();
                    m.Items.Add(i);
                }
                if (installed && a.LoginArgs != null)
                {
                    Item("Se connecter au compte", () => Launch(a, a.LoginArgs));
                }
                if (installed && !a.IsCustom)
                {
                    Item("Mettre à jour", () => _ = Install(a));
                }
                if (installed && !a.IsCustom)
                {
                    Item("Désinstaller…", () => _ = Uninstall(a));
                }
                if (a.IsCustom)
                {
                    Item("Retirer de la liste", () => RemoveCustom(a));
                }
                if (!string.IsNullOrEmpty(a.PrivacyHint) || !string.IsNullOrEmpty(a.LoginHint))
                {
                    Item("Connexion et confidentialité…", () => _ = Dlg.Confirm(a.Name, tip, "OK", Risk.Safe));
                }
                if (m.Items.Count > 0)
                {
                    m.IsOpen = true;
                }
            };
            buttons.Children.Add(more);
            Grid.SetColumn(buttons, 2);
            grid.Children.Add(buttons);

            var card = new Border { Child = grid, CornerRadius = new CornerRadius(8), Padding = new Thickness(8, 6, 4, 6), Margin = new Thickness(0, 0, 0, 4) };
            card.SetResourceReference(Border.BackgroundProperty, "B.Bg");
            return card;
        }

        private async Task AddCustom()
        {
            var name = (await Dlg.Prompt("Ajouter un assistant", "Nom affiché", "Aider"))?.Trim();
            if (string.IsNullOrEmpty(name))
            {
                return;
            }
            var cmd = (await Dlg.Prompt("Ajouter un assistant", "Commande lancée dans le dossier du projet (comme dans une invite de commande)", "aider"))?.Trim();
            if (string.IsNullOrEmpty(cmd))
            {
                return;
            }
            if (cmd.IndexOfAny(new[] { '\r', '\n', '\0' }) >= 0)
            {
                Toast.Show("Une seule ligne de commande.", ToastKind.Warn);
                return;
            }
            Settings.Current.CodeAgents = Settings.Current.CodeAgents ?? new List<CustomAgentData>();
            Settings.Current.CodeAgents.Add(new CustomAgentData { Name = name, Command = cmd });
            Settings.Save();
            RenderAgents();
        }

        private void RemoveCustom(AiAgent a)
        {
            Settings.Current.CodeAgents?.RemoveAll(c => c.Name?.Trim() == a.Name && c.Command?.Trim() == a.CustomCommand);
            Settings.Save();
            RenderAgents();
        }

        private async Task Install(AiAgent a)
        {
            var script = AiAgents.InstallScript(a, out var summary);
            if (!await Dlg.Confirm("Installer " + a.Name, "Vigie va lancer, dans un terminal visible :\n\n" + summary + "\n\nL'outil est téléchargé depuis la source officielle de " + a.Vendor + ". La connexion à votre compte se fait ensuite au premier lancement.", "Installer", Risk.Caution))
            {
                return;
            }
            var b64 = Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
            var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["PATH"] = AiAgents.FreshPath() };
            Start(_ai, a, "Installation · " + a.Name, Sh.System32(@"WindowsPowerShell\v1.0\powershell.exe"), "-NoLogo -NoProfile -ExecutionPolicy Bypass -EncodedCommand " + b64,
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), env, true, false);
            Journal.Note("Atelier : installation de " + a.Name, summary);
        }

        private async Task Uninstall(AiAgent a)
        {
            if (_ai.Items.Any(s => s.Agent.Id == a.Id && !s.Ended))
            {
                Toast.Show("Fermez d'abord les conversations en cours avec " + a.Name + " : l'outil est utilisé.", ToastKind.Warn);
                return;
            }
            var located = AiAgents.Locate(a);
            if (located == null)
            {
                Toast.Show(a.Name + " n'est plus installé.", ToastKind.Info);
                _ = Detect();
                return;
            }
            var script = AiAgents.UninstallScript(a, located, out var summary, out var appsSettings);
            if (script == null)
            {
                if (appsSettings && await Dlg.Confirm("Désinstaller " + a.Name, summary, "Ouvrir Paramètres › Applications", Risk.Safe))
                {
                    try
                    {
                        Process.Start(new ProcessStartInfo("ms-settings:appsfeatures") { UseShellExecute = true });
                    }
                    catch (Exception ex)
                    {
                        Toast.Show(ex.Message, ToastKind.Error);
                    }
                }
                else if (!appsSettings)
                {
                    Toast.Show(summary, ToastKind.Info);
                }
                return;
            }
            if (!await Dlg.Confirm("Désinstaller " + a.Name, "Vigie va lancer, dans un terminal visible :\n\n" + summary + "\n\nVous pourrez le réinstaller depuis le catalogue.", "Désinstaller", Risk.Danger))
            {
                return;
            }
            var b64 = Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
            var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["PATH"] = AiAgents.FreshPath() };
            Start(_ai, a, "Désinstallation · " + a.Name, Sh.System32(@"WindowsPowerShell\v1.0\powershell.exe"), "-NoLogo -NoProfile -ExecutionPolicy Bypass -EncodedCommand " + b64,
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), env, true, false);
            Journal.Note("Atelier : désinstallation de " + a.Name, summary);
        }

        private void Launch(AiAgent a, string args, string group = null)
        {
            if (_root == null)
            {
                PickFolder();
                if (_root == null)
                {
                    return;
                }
            }
            string exe, line;
            if (a.IsCustom)
            {
                (exe, line) = AiAgents.LaunchCustom(a.CustomCommand);
            }
            else
            {
                var target = AiAgents.Locate(a);
                if (target == null)
                {
                    Toast.Show(a.Name + " est introuvable : installez-le d'abord.", ToastKind.Warn);
                    _ = Detect();
                    return;
                }
                (exe, line) = AiAgents.Launch(target, args);
            }
            var env = AiAgents.ChildEnv(a, Settings.Current.CodeAccountOnly, Settings.Current.CodeQuiet);
            var n = _ai.Items.Count(s => s.Agent.Id == a.Id) + 1;
            _pendingGroup = group;
            Start(_ai, a, (args != null ? "Connexion · " : "") + a.Name + (n > 1 ? " " + n : ""), exe, line, _root, env, false, false);
        }

        // ---------- Outil Réseau ----------

        private FrameworkElement BuildNetView()
        {
            var g = new Grid { Margin = new Thickness(12, 0, 10, 0) };
            g.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            g.RowDefinitions.Add(new RowDefinition());
            var top = new StackPanel();
            var about = Note("Serveurs contactés par la console et ses sous-processus. Le contenu reste chiffré : Vigie montre à qui partent vos données, leur rôle probable et leur volume.", "T.Label", 0);
            about.ToolTip = "Relevé toutes les 0,4 s. Ce qui part : vos messages, les fichiers que l'assistant lit et la sortie des commandes qu'il lance.";
            top.Children.Add(about);
            if (!NetWatch.CanMeasure)
            {
                var w = Note("Volumes : relancez Vigie en administrateur pour les mesurer.", "T.Label", 4);
                w.SetResourceReference(TextBlock.ForegroundProperty, "B.Warn");
                top.Children.Add(w);
            }
            var row = new DockPanel { Margin = new Thickness(0, 8, 0, 6) };
            var tools = new StackPanel { Orientation = Orientation.Horizontal };
            tools.Children.Add(Tool("", "Exporter le relevé en CSV", ExportNet, 12));
            tools.Children.Add(Tool("", "Effacer le relevé", () =>
            {
                _net.Clear();
                RenderNet();
            }, 12));
            DockPanel.SetDock(tools, Dock.Right);
            row.Children.Add(tools);
            _netFilter.SelectionChanged += (s, e) => RenderNet();
            row.Children.Add(_netFilter);
            top.Children.Add(row);
            _netSum.Style = Style("T.Label");
            _netSum.Margin = new Thickness(0, 0, 0, 6);
            top.Children.Add(_netSum);
            g.Children.Add(top);
            var scroll = new ScrollViewer { Content = _netList, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
            Grid.SetRow(scroll, 1);
            g.Children.Add(scroll);
            RefreshFilter();
            return g;
        }

        private void RefreshFilter()
        {
            var current = _netFilter.SelectedItem as string;
            var items = new List<string> { "Toutes les sessions" };
            items.AddRange(AllSessions.Select(s => s.Label).Distinct());
            _netFilter.ItemsSource = items;
            _netFilter.SelectedItem = current != null && items.Contains(current) ? current : items[0];
        }

        private string NetSession => _netFilter.SelectedIndex > 0 ? _netFilter.SelectedItem as string : null;

        private static string RoleName(NetRole r)
        {
            switch (r)
            {
                case NetRole.Inference: return "Inférence";
                case NetRole.Account: return "Compte";
                case NetRole.Telemetry: return "Télémétrie";
                case NetRole.Errors: return "Erreurs";
                case NetRole.Update: return "Téléchargement";
                case NetRole.Packages: return "Paquets";
                case NetRole.Code: return "Code";
                case NetRole.Local: return "Local";
                default: return "À identifier";
            }
        }

        private static string RoleBrush(NetRole r) =>
            r == NetRole.Inference ? "B.Accent" : r == NetRole.Telemetry || r == NetRole.Errors ? "B.Warn" : r == NetRole.Unknown ? "B.Bad" : r == NetRole.Local ? "B.Dim" : "B.Good";

        private void RenderNet()
        {
            var flows = _net.Snapshot(NetSession);
            _netList.Children.Clear();
            if (flows.Count == 0)
            {
                _netSum.Text = !AllSessions.Any() ? "Aucune session lancée : rien à observer pour l'instant." : "Aucune connexion relevée pour l'instant.";
                return;
            }
            var measured = flows.Any(f => f.Measured);
            var groups = flows.GroupBy(f => f.Kind).OrderBy(x => x.Key).Select(x => RoleName(x.Key) + " " + x.Count());
            _netSum.Text = flows.Count + " destination(s) · " + flows.Sum(f => f.Connections) + " connexion(s)"
                + (measured ? " · envoyé " + Fmt.Size(flows.Sum(f => f.BytesOut)) + ", reçu " + Fmt.Size(flows.Sum(f => f.BytesIn)) : "")
                + "\n" + string.Join(" · ", groups);
            foreach (var f in flows)
            {
                _netList.Children.Add(FlowRow(f));
            }
        }

        private Border FlowRow(NetFlow f)
        {
            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(3) });
            grid.ColumnDefinitions.Add(new ColumnDefinition());
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var bar = new Border { CornerRadius = new CornerRadius(2) };
            bar.SetResourceReference(Border.BackgroundProperty, RoleBrush(f.Kind));
            grid.Children.Add(bar);

            var text = new StackPanel { Margin = new Thickness(10, 0, 8, 0) };
            var host = new TextBlock { Text = f.Host, FontSize = 12.5, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis };
            host.SetResourceReference(TextBlock.ForegroundProperty, "B.Text");
            text.Children.Add(host);
            var role = new TextBlock { Text = RoleName(f.Kind) + " · " + f.Owner + " — " + f.Role, Style = Style("T.Label"), TextWrapping = TextWrapping.Wrap };
            role.SetResourceReference(TextBlock.ForegroundProperty, RoleBrush(f.Kind));
            text.Children.Add(role);
            text.Children.Add(new TextBlock
            {
                Text = f.Connections + " connexion(s)" + (f.Open > 0 ? ", " + f.Open + " ouverte(s)" : "") + " · port " + string.Join(", ", f.Ports.OrderBy(p => p))
                    + " · " + string.Join(", ", f.Processes) + " · " + f.First.ToString("HH:mm:ss") + (f.Last > f.First.AddSeconds(1) ? " → " + f.Last.ToString("HH:mm:ss") : ""),
                Style = Style("T.Label"),
                TextWrapping = TextWrapping.Wrap
            });
            Grid.SetColumn(text, 1);
            grid.Children.Add(text);

            var vol = new StackPanel { VerticalAlignment = VerticalAlignment.Center, MinWidth = 56 };
            vol.Children.Add(new TextBlock { Text = f.Measured ? "↑ " + Fmt.Size(f.BytesOut) : "↑ —", Style = Style("T.Body"), HorizontalAlignment = HorizontalAlignment.Right, ToolTip = "Envoyé vers ce serveur" });
            vol.Children.Add(new TextBlock { Text = f.Measured ? "↓ " + Fmt.Size(f.BytesIn) : "↓ —", Style = Style("T.Label"), HorizontalAlignment = HorizontalAlignment.Right, ToolTip = "Reçu de ce serveur" });
            Grid.SetColumn(vol, 2);
            grid.Children.Add(vol);

            var card = new Border
            {
                Child = grid,
                Padding = new Thickness(0, 6, 8, 6),
                Margin = new Thickness(0, 0, 0, 4),
                CornerRadius = new CornerRadius(6),
                ToolTip = "Adresses : " + string.Join(", ", f.Ips) + "\nSessions : " + string.Join(", ", f.Sessions)
            };
            card.SetResourceReference(Border.BackgroundProperty, "B.Bg");
            return card;
        }

        private void ExportNet()
        {
            var flows = _net.Snapshot(NetSession);
            if (flows.Count == 0)
            {
                Toast.Show("Rien à exporter.", ToastKind.Info);
                return;
            }
            var d = new Microsoft.Win32.SaveFileDialog { Filter = "CSV (*.csv)|*.csv", FileName = "atelier-reseau-" + DateTime.Now.ToString("yyyyMMdd-HHmm") + ".csv" };
            if (d.ShowDialog() != true)
            {
                return;
            }
            var sb = new StringBuilder();
            sb.AppendLine("Destination;Propriétaire;Rôle;Catégorie;Adresses;Ports;Sessions;Processus;Connexions;Octets envoyés;Octets reçus;Première;Dernière");
            foreach (var f in flows)
            {
                sb.AppendLine(string.Join(";", new[]
                {
                    f.Host, f.Owner, f.Role, RoleName(f.Kind), string.Join(" ", f.Ips), string.Join(" ", f.Ports), string.Join(" | ", f.Sessions), string.Join(" ", f.Processes),
                    f.Connections.ToString(), f.Measured ? f.BytesOut.ToString() : "", f.Measured ? f.BytesIn.ToString() : "", f.First.ToString("s"), f.Last.ToString("s")
                }.Select(Csv)));
            }
            try
            {
                File.WriteAllText(d.FileName, sb.ToString(), new UTF8Encoding(true));
                Toast.Show("Relevé exporté.", ToastKind.Success);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                Toast.Show(ex.Message, ToastKind.Error);
            }
        }

        /// <summary>Champ CSV : un nom d'hôte vient du réseau, il ne doit pas devenir une formule dans un tableur.</summary>
        private static string Csv(string v)
        {
            v = (v ?? "").Replace("\"", "\"\"").Replace("\r", " ").Replace("\n", " ");
            if (v.Length > 0 && "=+-@\t".IndexOf(v[0]) >= 0)
            {
                v = "'" + v;
            }
            return "\"" + v + "\"";
        }

        // ---------- Petits éléments ----------

        private static Border Flat(UIElement child, string background, Thickness stroke)
        {
            var b = new Border { Child = child, BorderThickness = stroke };
            b.SetResourceReference(Border.BackgroundProperty, background);
            b.SetResourceReference(Border.BorderBrushProperty, "B.Stroke");
            return b;
        }

        private static GridSplitter VSplit(int column)
        {
            var s = new GridSplitter { Width = 5, HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Stretch, Background = Brushes.Transparent, ResizeBehavior = GridResizeBehavior.PreviousAndNext, Cursor = Cursors.SizeWE };
            Grid.SetColumn(s, column);
            return s;
        }

        private static FrameworkElement Sep()
        {
            var b = new Border { Width = 1, Height = 20, Margin = new Thickness(8, 0, 8, 0) };
            b.SetResourceReference(Border.BackgroundProperty, "B.Stroke");
            return b;
        }

        /// <summary>Outil de la barre du haut : icône et libellé, surligné quand il est affiché.</summary>
        private Border Toggle(string key, string glyph, string label, string tip, Action act)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal };
            var icon = new TextBlock { Text = glyph, FontFamily = new FontFamily("Segoe MDL2 Assets"), FontSize = 14, VerticalAlignment = VerticalAlignment.Center };
            icon.SetResourceReference(TextBlock.ForegroundProperty, key == "launch" ? "B.Accent" : "B.Dim");
            row.Children.Add(icon);
            var text = new TextBlock { Text = label, FontSize = 12.5, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(7, 0, 0, 0) };
            text.SetResourceReference(TextBlock.ForegroundProperty, key == "launch" ? "B.Text" : "B.Dim");
            row.Children.Add(text);
            _toolLabels.Add(text);
            var b = new Border { Child = row, Padding = new Thickness(10, 6, 11, 6), Margin = new Thickness(1, 0, 1, 0), CornerRadius = new CornerRadius(8), Cursor = Cursors.Hand, ToolTip = tip, Background = Brushes.Transparent, VerticalAlignment = VerticalAlignment.Center };
            if (act != null)
            {
                b.MouseLeftButtonUp += (s, e) => act();
            }
            b.MouseEnter += (s, e) => b.Opacity = .82;
            b.MouseLeave += (s, e) => b.Opacity = 1;
            _toggles[key] = b;
            return b;
        }

        private static TextBlock Chip(Panel host, string tip, Action click)
        {
            var t = new TextBlock { FontSize = 11.5, VerticalAlignment = VerticalAlignment.Center };
            t.SetResourceReference(TextBlock.ForegroundProperty, "B.Dim");
            var b = new Border { Child = t, Padding = new Thickness(9, 3, 9, 3), Margin = new Thickness(4, 0, 0, 0), CornerRadius = new CornerRadius(10), ToolTip = tip, Cursor = click != null ? Cursors.Hand : Cursors.Arrow, VerticalAlignment = VerticalAlignment.Center, Visibility = Visibility.Collapsed };
            b.SetResourceReference(Border.BackgroundProperty, "B.Input");
            if (click != null)
            {
                b.MouseLeftButtonUp += (s, e) => click();
            }
            host.Children.Add(b);
            return t;
        }

        private TextBlock CapItem(string tip, Action click)
        {
            var t = new TextBlock { FontSize = 12, VerticalAlignment = VerticalAlignment.Center, Padding = new Thickness(7, 1, 7, 1), ToolTip = tip, Background = Brushes.Transparent };
            t.SetResourceReference(TextBlock.ForegroundProperty, click != null ? "B.Text" : "B.Dim");
            if (click != null)
            {
                t.Cursor = Cursors.Hand;
                t.MouseLeftButtonUp += (s, e) => click();
            }
            if (_capInfo.Children.Count > 0)
            {
                _capInfo.Children.Add(new TextBlock { Text = "·", Opacity = .5, VerticalAlignment = VerticalAlignment.Center, Foreground = (Brush)FindResource("B.Dim") });
            }
            _capInfo.Children.Add(t);
            return t;
        }

        private static Button Btn(string text, RoutedEventHandler click, string tip, string style = "Btn")
        {
            var b = new Button { Content = text, Style = Style(style), ToolTip = tip, Margin = new Thickness(6, 0, 0, 0) };
            if (click != null)
            {
                b.Click += click;
            }
            return b;
        }

        private Button ShellButton()
        {
            var b = Tool("", "Nouveau terminal : PowerShell ou invite de commandes", null, 11);
            b.Click += (s, e) => ShellMenu(b);
            return b;
        }

        private static Button Tool(string glyph, string tip, Action click, double size = 14)
        {
            var b = new Button { Content = glyph, Style = Style("Btn.Icon"), ToolTip = tip, FontSize = size, Padding = new Thickness(6), Margin = new Thickness(1, 0, 1, 0), VerticalAlignment = VerticalAlignment.Center };
            if (click != null)
            {
                b.Click += (s, e) => click();
            }
            return b;
        }

        // ---------- Banc d'essai (ShotMode --atelier=) ----------

        internal void BenchOpen(string folder) => OpenFolder(folder);
        internal void BenchFile(string path) => OpenFile(path);
        internal void BenchView(int n)
        {
            if (n == 2)
            {
                if (_stack.Contains(_panes["terminal"]))
                {
                    ClosePane(_panes["terminal"]);
                }
                OpenPane("net");
            }
            else
            {
                ShowAi(true);
            }
        }
        internal void BenchGroup(string name)
        {
            if (!_groups.Contains(name))
            {
                _groups.Add(name);
            }
            RenderConversations();
        }
        internal void BenchRun(string name, string command, string group = null) => Launch(new AiAgent { Id = "banc", Name = name, Vendor = "Banc", Glyph = "", CustomCommand = command }, null, group);
        internal void BenchAgents()
        {
            ShowAi(true);
            ShowCatalog(true);
        }
        internal void BenchSearch(string text)
        {
            OpenPane("search");
            _search.Text = text;
            _ = RunSearch();
        }
        internal void BenchExplorer()
        {
            if (_stack.Contains(_panes["search"]))
            {
                ClosePane(_panes["search"]);
            }
        }
        internal void BenchQuick(string text)
        {
            ShowQuick();
            _quickBox.Text = text;
        }
        internal void BenchQuickHide() => HideQuick();
        internal void BenchTerminal() => ToggleTerminal();
        internal void BenchReset()
        {
            _stack.Clear();
            _stack.Add(_panes["explorer"]);
            Layout(true);
        }
        internal void BenchPreview(string path)
        {
            OpenFile(path);
            if (_md.Mode == PreviewMode.Off)
            {
                _md.Cycle();
            }
        }
        internal void BenchFormat(string path)
        {
            OpenFile(path);
            FormatDoc();
        }
    }
}

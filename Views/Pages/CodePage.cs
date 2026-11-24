using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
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
    /// Atelier : un dossier de projet, un éditeur coloré à onglets et les assistants de code (Claude Code, Codex, Gemini CLI…)
    /// lancés dans de vrais terminaux, connectés par le compte de l'utilisateur et jamais par une clé d'API.
    /// À côté, l'analyseur réseau montre vers quels serveurs part le trafic de chaque session, et combien.
    /// Les fichiers que l'assistant modifie sont rechargés dans l'éditeur, ou signalés s'ils ont des changements non enregistrés.
    /// </summary>
    public sealed class CodePage : UserControl, IPage
    {
        public const long MaxSize = 8 * 1024 * 1024;
        private static readonly HashSet<string> Hidden = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".git", ".vs", ".svn", ".hg" };
        private static readonly string[] Noisy = { "\\.git\\", "\\node_modules\\", "\\.vs\\", "\\obj\\", "\\bin\\", "\\__pycache__\\" };

        private sealed class Doc
        {
            public string Path;
            public CodeEditor Ed;
            public Border Tab;
            public TextBlock Caption;
            public Encoding Enc;
            public bool Bom, Crlf, Dirty, Stale;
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
            public bool Ended, Install;
            public int Pid;
        }

        // Projet
        private string _root;
        private readonly TreeView _tree = new TreeView();
        private readonly TextBlock _status, _treeTitle, _treeEmpty;
        private FileSystemWatcher _watch;
        private readonly HashSet<string> _changed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private bool _treeDirty;
        private readonly DispatcherTimer _settle;

        // Éditeur
        private readonly List<Doc> _docs = new List<Doc>();
        private Doc _doc;
        private readonly StackPanel _docTabs = new StackPanel { Orientation = Orientation.Horizontal };
        private readonly Grid _docStage = new Grid();
        private readonly ComboBox _lang = new ComboBox { ItemsSource = Syntax.All, MinWidth = 170, Margin = new Thickness(8, 0, 0, 0), ToolTip = "Coloration" };
        private readonly TextBox _find = new TextBox { Width = 180, ToolTip = "Rechercher : Entrée pour le suivant, Maj+Entrée pour le précédent" };
        private readonly TextBlock _path = new TextBlock(), _where = new TextBlock(), _info = new TextBlock(), _say = new TextBlock { TextTrimming = TextTrimming.CharacterEllipsis };
        private readonly Border _banner, _welcome, _editorCard, _treeCard, _aiCard;
        private readonly TextBlock _bannerText;
        private bool _langSync;

        // Assistants
        private readonly List<Session> _sessions = new List<Session>();
        private Session _session;
        private readonly StackPanel _agentList = new StackPanel();
        private readonly StackPanel _sessTabs = new StackPanel { Orientation = Orientation.Horizontal };
        private readonly Grid _sessStage = new Grid();
        private readonly TextBlock _sessEmpty;
        private readonly TextBox _ask = new TextBox { ToolTip = "Envoyé à la session en cours, suivi d'Entrée" };
        private readonly Dictionary<string, string> _found = new Dictionary<string, string>();
        private bool _detected, _detecting;
        private readonly Button[] _viewBtns = new Button[3];
        private readonly FrameworkElement[] _views = new FrameworkElement[3];
        private int _view;

        // Réseau
        private readonly NetWatch _net = new NetWatch();
        private readonly StackPanel _netList = new StackPanel();
        private readonly TextBlock _netSum;
        private readonly ComboBox _netFilter = new ComboBox { MinWidth = 170 };
        private readonly DispatcherTimer _netTimer;
        private bool _netDirty;

        private readonly ColumnDefinition _treeCol, _aiCol, _treeSplitCol, _aiSplitCol;

        public CodePage()
        {
            var root = new Grid();
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition());

            // ---- En-tête ----
            var head = new Grid { Margin = new Thickness(0, 0, 0, 10) };
            head.ColumnDefinitions.Add(new ColumnDefinition());
            head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var titles = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            titles.Children.Add(new TextBlock { Text = "Atelier", Style = Style("T.Page") });
            _status = new TextBlock { Text = "Éditeur de code et assistants IA connectés par votre abonnement, sans clé d'API.", Style = Style("T.Sub"), TextTrimming = TextTrimming.CharacterEllipsis };
            titles.Children.Add(_status);
            head.Children.Add(titles);
            var tools = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            tools.Children.Add(Btn("Ouvrir un dossier…", (s, e) => PickFolder(), "Ctrl+O : choisir le dossier du projet", "Btn.Primary"));
            var recent = Btn("Récents", null, "Projets ouverts dernièrement");
            recent.Click += (s, e) => ShowRecent(recent);
            tools.Children.Add(recent);
            tools.Children.Add(Icon("", "Nouveau fichier dans le projet", (s, e) => _ = NewItem(_root, false)));
            tools.Children.Add(Icon("", "Enregistrer (Ctrl+S)", (s, e) => Save(_doc)));
            tools.Children.Add(Icon("", "Afficher ou masquer l'explorateur", (s, e) => ToggleTree()));
            tools.Children.Add(Icon("", "Afficher ou masquer le panneau des assistants", (s, e) => ToggleAi()));
            Grid.SetColumn(tools, 1);
            head.Children.Add(tools);
            root.Children.Add(head);

            // ---- Corps : explorateur | éditeur | assistants ----
            var body = new Grid();
            _treeCol = new ColumnDefinition { Width = new GridLength(250), MinWidth = 150 };
            _treeSplitCol = new ColumnDefinition { Width = new GridLength(8) };
            _aiSplitCol = new ColumnDefinition { Width = new GridLength(8) };
            _aiCol = new ColumnDefinition { Width = new GridLength(470), MinWidth = 320 };
            body.ColumnDefinitions.Add(_treeCol);
            body.ColumnDefinitions.Add(_treeSplitCol);
            body.ColumnDefinitions.Add(new ColumnDefinition { MinWidth = 260 });
            body.ColumnDefinitions.Add(_aiSplitCol);
            body.ColumnDefinitions.Add(_aiCol);
            Grid.SetRow(body, 1);
            root.Children.Add(body);

            // Explorateur
            var treeBox = new Grid();
            treeBox.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            treeBox.RowDefinitions.Add(new RowDefinition());
            var treeHead = new DockPanel { Margin = new Thickness(4, 0, 0, 6) };
            var refresh = Icon("", "Relire le dossier", (s, e) => RebuildTree());
            DockPanel.SetDock(refresh, Dock.Right);
            treeHead.Children.Add(refresh);
            _treeTitle = new TextBlock { Text = "EXPLORATEUR", Style = Style("T.Label"), VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
            treeHead.Children.Add(_treeTitle);
            treeBox.Children.Add(treeHead);
            _tree.BorderThickness = new Thickness(0);
            _tree.Background = Brushes.Transparent;
            Grid.SetRow(_tree, 1);
            treeBox.Children.Add(_tree);
            _treeEmpty = Note("Ouvrez un dossier : ses fichiers s'affichent ici, et les assistants y travaillent.", "T.Sub", 8);
            _treeEmpty.Margin = new Thickness(6);
            Grid.SetRow(_treeEmpty, 1);
            treeBox.Children.Add(_treeEmpty);
            _treeCard = Panel(treeBox);
            body.Children.Add(_treeCard);
            body.Children.Add(Splitter(1));

            // Éditeur
            var edBox = new Grid();
            edBox.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            edBox.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            edBox.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            edBox.RowDefinitions.Add(new RowDefinition());
            edBox.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            edBox.Children.Add(new ScrollViewer { Content = _docTabs, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled, Margin = new Thickness(0, 0, 0, 6) });

            var bar = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };
            DockPanel.SetDock(_find, Dock.Right);
            bar.Children.Add(_find);
            var glass = new TextBlock { Text = "", Style = Style("T.Icon"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 6, 0) };
            DockPanel.SetDock(glass, Dock.Right);
            bar.Children.Add(glass);
            DockPanel.SetDock(_lang, Dock.Right);
            bar.Children.Add(_lang);
            _path.Style = Style("T.Label");
            _path.VerticalAlignment = VerticalAlignment.Center;
            _path.TextTrimming = TextTrimming.CharacterEllipsis;
            bar.Children.Add(_path);
            Grid.SetRow(bar, 1);
            edBox.Children.Add(bar);

            _bannerText = new TextBlock { Style = Style("T.Body"), TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
            var bannerRow = new DockPanel();
            var keep = Btn("Garder ma version", (s, e) => KeepMine(), "Ignorer la version du disque : elle sera remplacée à l'enregistrement");
            var reload = Btn("Recharger", (s, e) => Reload(_doc, true), "Prendre la version du disque (vos changements non enregistrés sont perdus)", "Btn.Primary");
            DockPanel.SetDock(keep, Dock.Right);
            DockPanel.SetDock(reload, Dock.Right);
            bannerRow.Children.Add(keep);
            bannerRow.Children.Add(reload);
            bannerRow.Children.Add(_bannerText);
            _banner = new Border { Child = bannerRow, CornerRadius = new CornerRadius(8), Padding = new Thickness(10, 6, 6, 6), Margin = new Thickness(0, 0, 0, 6), Visibility = Visibility.Collapsed };
            _banner.SetResourceReference(Border.BackgroundProperty, "B.WarnSoft");
            Grid.SetRow(_banner, 2);
            edBox.Children.Add(_banner);

            var frame = new Border { CornerRadius = new CornerRadius(6), BorderThickness = new Thickness(1), Child = _docStage, ClipToBounds = true };
            frame.SetResourceReference(Border.BorderBrushProperty, "B.Stroke");
            frame.SetResourceReference(Border.BackgroundProperty, "B.Input");
            Grid.SetRow(frame, 3);
            edBox.Children.Add(frame);
            _welcome = Welcome();
            Grid.SetRow(_welcome, 3);
            edBox.Children.Add(_welcome);

            var foot = new DockPanel { Margin = new Thickness(2, 6, 2, 0) };
            foreach (var t in new[] { _where, _info, _say }) { t.Style = Style("T.Label"); t.VerticalAlignment = VerticalAlignment.Center; }
            _info.Margin = new Thickness(16, 0, 16, 0);
            DockPanel.SetDock(_where, Dock.Left);
            DockPanel.SetDock(_info, Dock.Left);
            foot.Children.Add(_where);
            foot.Children.Add(_info);
            foot.Children.Add(_say);
            Grid.SetRow(foot, 4);
            edBox.Children.Add(foot);
            _editorCard = Panel(edBox);
            Grid.SetColumn(_editorCard, 2);
            body.Children.Add(_editorCard);
            body.Children.Add(Splitter(3));

            // Assistants
            var aiBox = new Grid();
            aiBox.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            aiBox.RowDefinitions.Add(new RowDefinition());
            var seg = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 8) };
            var names = new[] { "Assistants", "Sessions", "Réseau" };
            var tips = new[] { "Installer, connecter et lancer les assistants", "Terminaux des assistants lancés dans le projet", "Où partent les données des sessions : destinations, rôle probable et volumes" };
            for (var i = 0; i < 3; i++)
            {
                var n = i;
                _viewBtns[i] = Btn(names[i], (s, e) => ShowView(n), tips[i]);
                _viewBtns[i].Margin = new Thickness(0, 0, 6, 0);
                seg.Children.Add(_viewBtns[i]);
            }
            aiBox.Children.Add(seg);

            _views[0] = BuildAgentsView();
            _sessEmpty = Note("Aucune session. Lancez un assistant depuis l'onglet Assistants : il s'ouvre ici, dans le dossier du projet.", "T.Sub", 0);
            _views[1] = BuildSessionsView();
            _netSum = new TextBlock { Style = Style("T.Body"), TextWrapping = TextWrapping.Wrap };
            _views[2] = BuildNetView();
            foreach (var v in _views) { Grid.SetRow(v, 1); aiBox.Children.Add(v); }
            _aiCard = Panel(aiBox);
            Grid.SetColumn(_aiCard, 4);
            body.Children.Add(_aiCard);

            Content = root;

            // ---- Comportements ----
            _settle = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(450) };
            _settle.Tick += (s, e) => { _settle.Stop(); Settle(); };
            _netTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            _netTimer.Tick += (s, e) => { if (_netDirty && _view == 2 && IsVisible) { _netDirty = false; RenderNet(); } };
            _net.Updated += () => _netDirty = true;

            _lang.SelectionChanged += (s, e) =>
            {
                if (_langSync || _doc == null || !(_lang.SelectedItem is SyntaxLang l)) return;
                _doc.Ed.Lang = l;
                _doc.Ed.IndentUnit = RemoteEditor.IndentOf(_doc.Ed.Text, l);
                ShowInfo();
            };
            _find.KeyDown += (s, e) =>
            {
                if (_doc == null) return;
                if (e.Key == Key.Enter) { if (!_doc.Ed.Find(_find.Text, Keyboard.Modifiers.HasFlag(ModifierKeys.Shift))) Say("Introuvable", true); e.Handled = true; }
                else if (e.Key == Key.Escape) { _doc.Ed.Box.Focus(); e.Handled = true; }
            };
            _find.TextChanged += (s, e) => { if (_doc != null && _find.Text.Length > 0) _ = _doc.Ed.Find(_find.Text) ? Say(_doc.Ed.Count(_find.Text) + " occurrence(s)") : Say("Introuvable", true); };
            PreviewKeyDown += OnKeys;

            ShowView(0);
            ShowDoc(null);
        }

        // ---------- Cycle de vie ----------

        public void OnEnter()
        {
            _netTimer.Start();
            if (_root == null && !string.IsNullOrEmpty(Settings.Current.CodeFolder) && Directory.Exists(Settings.Current.CodeFolder))
                OpenFolder(Settings.Current.CodeFolder);
            if (!_detected) _ = Detect();
        }

        public void OnLeave() => _netTimer.Stop();

        // ---------- Dossier du projet ----------

        private void PickFolder()
        {
            using var d = new System.Windows.Forms.FolderBrowserDialog { Description = "Dossier du projet : l'explorateur l'affiche et les assistants y travaillent.", SelectedPath = _root ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) };
            if (d.ShowDialog() != System.Windows.Forms.DialogResult.OK) return;
            OpenFolder(d.SelectedPath);
        }

        private void ShowRecent(Button anchor)
        {
            var menu = new ContextMenu { PlacementTarget = anchor, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
            var list = (Settings.Current.CodeRecent ?? new List<string>()).Where(Directory.Exists).ToList();
            if (list.Count == 0) menu.Items.Add(new MenuItem { Header = "Aucun projet récent", IsEnabled = false });
            foreach (var p in list)
            {
                var item = new MenuItem { Header = Path.GetFileName(p.TrimEnd('\\')) + "  —  " + p };
                item.Click += (s, e) => OpenFolder(p);
                menu.Items.Add(item);
            }
            menu.IsOpen = true;
        }

        private void OpenFolder(string folder)
        {
            try { folder = Path.GetFullPath(folder).TrimEnd('\\'); }
            catch (Exception ex) when (ex is ArgumentException || ex is NotSupportedException || ex is PathTooLongException) { Toast.Show("Dossier refusé : " + ex.Message, ToastKind.Error); return; }
            if (folder.Length == 2 && folder[1] == ':') folder += "\\";
            if (!Directory.Exists(folder)) { Toast.Show("Dossier introuvable : " + folder, ToastKind.Error); return; }
            if (_root != null && !string.Equals(_root, folder, StringComparison.OrdinalIgnoreCase) && _docs.Any(d => d.Dirty))
                Toast.Show("Les fichiers déjà ouverts restent dans leurs onglets.", ToastKind.Info);
            _root = folder;
            Settings.Current.CodeFolder = folder;
            var recent = Settings.Current.CodeRecent ?? new List<string>();
            recent.RemoveAll(p => string.Equals(p, folder, StringComparison.OrdinalIgnoreCase));
            recent.Insert(0, folder);
            if (recent.Count > 12) recent.RemoveRange(12, recent.Count - 12);
            Settings.Current.CodeRecent = recent;
            Settings.Save();
            _status.Text = folder;
            _status.ToolTip = folder;
            _treeTitle.Text = (Path.GetFileName(folder.TrimEnd('\\')) is string n && n.Length > 0 ? n : folder).ToUpperInvariant();
            _treeTitle.ToolTip = folder;
            RebuildTree();
            Watch(folder);
            Journal.Note("Atelier : projet ouvert", folder);
        }

        // ---------- Explorateur ----------

        private void RebuildTree()
        {
            if (_root == null) { _treeEmpty.Visibility = Visibility.Visible; return; }
            var open = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (TreeViewItem n in _tree.Items) CollectExpanded(n, open);
            _tree.Items.Clear();
            foreach (var n in Children(_root)) _tree.Items.Add(n);
            foreach (TreeViewItem n in _tree.Items) Restore(n, open);
            _treeEmpty.Visibility = _tree.Items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            if (_tree.Items.Count == 0) _treeEmpty.Text = "Dossier vide. « Nouveau fichier » en crée un.";
        }

        private static void CollectExpanded(TreeViewItem n, HashSet<string> into)
        {
            if (!n.IsExpanded || !(n.Tag is string p)) return;
            into.Add(p);
            foreach (var c in n.Items.OfType<TreeViewItem>()) CollectExpanded(c, into);
        }

        private void Restore(TreeViewItem n, HashSet<string> open)
        {
            if (!(n.Tag is string p) || !open.Contains(p)) return;
            n.IsExpanded = true;
            foreach (var c in n.Items.OfType<TreeViewItem>().ToList()) Restore(c, open);
        }

        private List<TreeViewItem> Children(string dir)
        {
            var nodes = new List<TreeViewItem>();
            try
            {
                var info = new DirectoryInfo(dir);
                foreach (var d in info.EnumerateDirectories().Where(d => !Hidden.Contains(d.Name)).OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase))
                    nodes.Add(Node(d.FullName, true));
                foreach (var f in info.EnumerateFiles().OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase))
                    nodes.Add(Node(f.FullName, false));
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is System.Security.SecurityException) { }
            return nodes;
        }

        private TreeViewItem Node(string path, bool dir)
        {
            var head = new StackPanel { Orientation = Orientation.Horizontal };
            var glyph = new TextBlock { Text = dir ? "" : FileGlyph(path), Style = Style("T.Icon"), FontSize = 12, Margin = new Thickness(0, 0, 7, 0), VerticalAlignment = VerticalAlignment.Center };
            glyph.SetResourceReference(TextBlock.ForegroundProperty, dir ? "B.Accent" : "B.Dim");
            head.Children.Add(glyph);
            head.Children.Add(new TextBlock { Text = Path.GetFileName(path), Style = Style("T.Body"), VerticalAlignment = VerticalAlignment.Center });
            var node = new TreeViewItem { Header = head, Tag = path, ToolTip = path };
            if (dir)
            {
                node.Items.Add("…");
                node.Expanded += (s, e) =>
                {
                    if (e.OriginalSource != node) return;
                    if (node.Items.Count == 1 && node.Items[0] is string)
                    {
                        node.Items.Clear();
                        foreach (var c in Children(path)) node.Items.Add(c);
                    }
                };
            }
            else
            {
                node.MouseDoubleClick += (s, e) => { if (node.IsSelected) { e.Handled = true; OpenFile(path); } };
                node.KeyDown += (s, e) => { if (e.Key == Key.Enter) { e.Handled = true; OpenFile(path); } };
            }
            node.ContextMenu = NodeMenu(path, dir);
            return node;
        }

        private static string FileGlyph(string path)
        {
            switch (Path.GetExtension(path).ToLowerInvariant())
            {
                case ".md": case ".txt": case ".rst": return "";
                case ".json": case ".yml": case ".yaml": case ".toml": case ".ini": case ".xml": case ".config": return "";
                case ".png": case ".jpg": case ".jpeg": case ".gif": case ".svg": case ".ico": case ".webp": return "";
                case ".ps1": case ".sh": case ".bat": case ".cmd": return "";
                default: return "";
            }
        }

        private ContextMenu NodeMenu(string path, bool dir)
        {
            var m = new ContextMenu();
            MenuItem Item(string header, Action act)
            {
                var i = new MenuItem { Header = header };
                i.Click += (s, e) => act();
                m.Items.Add(i);
                return i;
            }
            if (!dir) Item("Ouvrir", () => OpenFile(path));
            Item("Joindre à la session de l'assistant", () => Attach(path));
            m.Items.Add(new Separator());
            var folder = dir ? path : Path.GetDirectoryName(path);
            Item("Nouveau fichier ici…", () => _ = NewItem(folder, false));
            Item("Nouveau dossier ici…", () => _ = NewItem(folder, true));
            Item("Renommer…", () => _ = Rename(path, dir));
            Item("Supprimer (corbeille)…", () => _ = Delete(path, dir));
            m.Items.Add(new Separator());
            Item("Copier le chemin", () => { try { Clipboard.SetText(path); } catch { } });
            Item("Afficher dans l'Explorateur", () =>
            {
                try { Process.Start(new ProcessStartInfo(Sh.Explorer, "/select,\"" + path + "\"") { UseShellExecute = false }); }
                catch (Exception ex) { Toast.Show(ex.Message, ToastKind.Error); }
            });
            return m;
        }

        /// <summary>Nom simple, sans dossier ni caractère interdit : rien ne sort du dossier visé.</summary>
        private static string CleanName(string name)
        {
            name = (name ?? "").Trim();
            if (name.Length == 0 || name == "." || name == ".." || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return null;
            return name;
        }

        private async Task NewItem(string folder, bool dir)
        {
            if (folder == null) { Toast.Show("Ouvrez d'abord un dossier de projet.", ToastKind.Warn); return; }
            var name = CleanName(await Dlg.Prompt(dir ? "Nouveau dossier" : "Nouveau fichier", "Nom dans " + folder, dir ? "nouveau-dossier" : "nouveau.txt"));
            if (name == null) return;
            var full = Path.Combine(folder, name);
            try
            {
                if (File.Exists(full) || Directory.Exists(full)) { Toast.Show("« " + name + " » existe déjà.", ToastKind.Warn); return; }
                if (dir) Directory.CreateDirectory(full);
                else File.WriteAllBytes(full, new byte[0]);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { Toast.Show(ex.Message, ToastKind.Error); return; }
            RebuildTree();
            if (!dir) OpenFile(full);
        }

        private async Task Rename(string path, bool dir)
        {
            var name = CleanName(await Dlg.Prompt("Renommer", "Nouveau nom", Path.GetFileName(path)));
            if (name == null || name == Path.GetFileName(path)) return;
            var target = Path.Combine(Path.GetDirectoryName(path), name);
            try
            {
                if (dir) Directory.Move(path, target);
                else File.Move(path, target);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { Toast.Show(ex.Message, ToastKind.Error); return; }
            foreach (var d in _docs.Where(d => d.Path.Equals(path, StringComparison.OrdinalIgnoreCase) || d.Path.StartsWith(path + "\\", StringComparison.OrdinalIgnoreCase)))
            {
                d.Path = target + d.Path.Substring(path.Length);
                d.Caption.Text = Path.GetFileName(d.Path);
                d.Tab.ToolTip = d.Path;
            }
            RebuildTree();
            if (_doc != null) ShowDoc(_doc);
        }

        private async Task Delete(string path, bool dir)
        {
            if (!await Dlg.Confirm("Supprimer", (dir ? "Le dossier « " : "Le fichier « ") + Path.GetFileName(path) + " » part dans la corbeille de Windows.", "Mettre à la corbeille", Risk.Caution)) return;
            try
            {
                if (dir) Microsoft.VisualBasic.FileIO.FileSystem.DeleteDirectory(path, Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs, Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);
                else Microsoft.VisualBasic.FileIO.FileSystem.DeleteFile(path, Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs, Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is OperationCanceledException) { Toast.Show(ex.Message, ToastKind.Error); return; }
            RebuildTree();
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
                _watch.Renamed += (s, e) => { Queue(e.OldFullPath, true); Queue(e.FullPath, true); };
                _watch.Error += (s, e) => Dispatcher.BeginInvoke(new Action(() => { if (_root != null) Watch(_root); }));
                _watch.EnableRaisingEvents = true;
            }
            catch (Exception ex) when (ex is IOException || ex is ArgumentException || ex is UnauthorizedAccessException) { _watch = null; }
        }

        private void Queue(string path, bool structure)
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                _changed.Add(path);
                if (structure && !Noisy.Any(n => path.IndexOf(n, StringComparison.OrdinalIgnoreCase) >= 0)) _treeDirty = true;
                _settle.Stop();
                _settle.Start();
            }));
        }

        /// <summary>Après une rafale d'écritures : arbre relu, onglets rechargés ou signalés.</summary>
        private void Settle()
        {
            var paths = _changed.ToList();
            _changed.Clear();
            if (_treeDirty) { _treeDirty = false; RebuildTree(); }
            foreach (var d in _docs.Where(d => paths.Any(p => p.Equals(d.Path, StringComparison.OrdinalIgnoreCase))).ToList())
            {
                if (DateTime.Now < d.QuietUntil) continue;
                if (!File.Exists(d.Path))
                {
                    d.Stale = true;
                    Mark(d);
                    if (d == _doc) ShowBanner("Ce fichier a été supprimé ou renommé sur le disque. Enregistrer le recrée.");
                    continue;
                }
                DateTime stamp;
                try { stamp = File.GetLastWriteTimeUtc(d.Path); } catch { continue; }
                if (stamp == d.Stamp) continue;
                if (!d.Dirty) { Reload(d, false); if (d == _doc) Say("Rechargé : " + Path.GetFileName(d.Path) + " a été modifié sur le disque."); }
                else
                {
                    d.Stale = true;
                    Mark(d);
                    if (d == _doc) ShowBanner("Ce fichier a aussi été modifié sur le disque (par un assistant ?) alors que vous avez des changements non enregistrés.");
                }
            }
        }

        // ---------- Documents ----------

        private void OpenFile(string path)
        {
            var open = _docs.FirstOrDefault(d => d.Path.Equals(path, StringComparison.OrdinalIgnoreCase));
            if (open != null) { ShowDoc(open); return; }
            byte[] bytes;
            try
            {
                var fi = new FileInfo(path);
                if (fi.Length > MaxSize) { Toast.Show("Fichier trop lourd pour l'éditeur (" + Fmt.Size(fi.Length) + ", " + Fmt.Size(MaxSize) + " au plus).", ToastKind.Warn); return; }
                bytes = File.ReadAllBytes(path);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { Toast.Show(ex.Message, ToastKind.Error); return; }
            if (RemoteEditor.IsBinary(bytes)) { Toast.Show("Fichier binaire : il ne s'ouvre pas dans l'éditeur de texte.", ToastKind.Warn); return; }

            var doc = new Doc { Path = path, Ed = new CodeEditor { Visibility = Visibility.Collapsed } };
            Load(doc, bytes);
            doc.Ed.Box.TextChanged += (s, e) => { var dirty = doc.Ed.Text != doc.Saved; if (dirty != doc.Dirty) { doc.Dirty = dirty; Mark(doc); } };
            doc.Ed.CaretMoved += () => { if (doc == _doc) ShowCaret(); };
            _docStage.Children.Add(doc.Ed);
            doc.Tab = DocTab(doc);
            _docTabs.Children.Add(doc.Tab);
            _docs.Add(doc);
            ShowDoc(doc);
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
            try { doc.Stamp = File.GetLastWriteTimeUtc(doc.Path); } catch { }
        }

        private void Reload(Doc doc, bool asked)
        {
            if (doc == null) return;
            try
            {
                var bytes = File.ReadAllBytes(doc.Path);
                if (RemoteEditor.IsBinary(bytes)) { Say("Le fichier est devenu binaire : non rechargé.", true); return; }
                var caret = doc.Ed.Box.CaretIndex;
                var line = doc.Ed.CaretLine;
                Load(doc, bytes);
                doc.Ed.Box.CaretIndex = Math.Min(caret, doc.Ed.Text.Length);
                if (line > 0) doc.Ed.GoToLine(line + 1);
                Mark(doc);
                if (doc == _doc) { HideBanner(); ShowInfo(); if (asked) Say("Version du disque rechargée."); }
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { Say(ex.Message, true); }
        }

        private void KeepMine()
        {
            if (_doc == null) return;
            _doc.Stale = false;
            try { _doc.Stamp = File.GetLastWriteTimeUtc(_doc.Path); } catch { }
            Mark(_doc);
            HideBanner();
            Say("Votre version est gardée : Ctrl+S remplace celle du disque.");
        }

        private bool Save(Doc doc)
        {
            if (doc == null) return false;
            var text = doc.Ed.Text;
            var body = doc.Crlf ? text.Replace("\n", "\r\n") : text;
            var bytes = doc.Enc.GetBytes(body);
            if (doc.Bom) bytes = doc.Enc.GetPreamble().Concat(bytes).ToArray();
            try
            {
                doc.QuietUntil = DateTime.Now.AddSeconds(1.5);
                File.WriteAllBytes(doc.Path, bytes);
                doc.Stamp = File.GetLastWriteTimeUtc(doc.Path);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { Say("Enregistrement impossible : " + ex.Message, true); return false; }
            doc.Saved = text;
            doc.Dirty = false;
            doc.Stale = false;
            Mark(doc);
            if (doc == _doc) { HideBanner(); Say("Enregistré : " + Path.GetFileName(doc.Path) + " (" + Fmt.Size(bytes.Length) + ")"); }
            return true;
        }

        private async Task Close(Doc doc)
        {
            if (doc.Dirty && !await Dlg.Confirm("Changements non enregistrés", "« " + Path.GetFileName(doc.Path) + " » a des changements non enregistrés. Fermer sans enregistrer ?", "Fermer sans enregistrer", Risk.Caution)) return;
            var i = _docs.IndexOf(doc);
            _docs.Remove(doc);
            _docStage.Children.Remove(doc.Ed);
            _docTabs.Children.Remove(doc.Tab);
            if (_doc == doc) ShowDoc(_docs.Count == 0 ? null : _docs[Math.Min(i, _docs.Count - 1)]);
        }

        private Border DocTab(Doc doc)
        {
            doc.Caption = new TextBlock { Text = Path.GetFileName(doc.Path), FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
            doc.Caption.SetResourceReference(TextBlock.ForegroundProperty, "B.Text");
            var close = new Button { Content = "", Style = Style("Btn.Icon"), FontSize = 8, Padding = new Thickness(5), Margin = new Thickness(6, 0, 0, 0), ToolTip = "Fermer (Ctrl+W)" };
            close.Click += (s, e) => _ = Close(doc);
            var row = new StackPanel { Orientation = Orientation.Horizontal };
            row.Children.Add(doc.Caption);
            row.Children.Add(close);
            var tab = new Border { Child = row, CornerRadius = new CornerRadius(8), Padding = new Thickness(10, 3, 4, 3), Margin = new Thickness(0, 0, 4, 0), Cursor = Cursors.Hand, Background = Brushes.Transparent, ToolTip = doc.Path };
            tab.MouseLeftButtonUp += (s, e) => { if (!e.Handled) ShowDoc(doc); };
            tab.MouseDown += (s, e) => { if (e.ChangedButton == MouseButton.Middle) { e.Handled = true; _ = Close(doc); } };
            return tab;
        }

        private static void Mark(Doc d)
        {
            d.Caption.Text = (d.Dirty ? "● " : "") + Path.GetFileName(d.Path) + (d.Stale ? " ⚠" : "");
        }

        private void ShowDoc(Doc doc)
        {
            _doc = doc;
            foreach (var d in _docs)
            {
                var on = d == doc;
                d.Ed.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
                if (on) d.Tab.SetResourceReference(Border.BackgroundProperty, "B.AccentSoft");
                else d.Tab.Background = Brushes.Transparent;
            }
            _welcome.Visibility = doc == null ? Visibility.Visible : Visibility.Collapsed;
            _lang.IsEnabled = _find.IsEnabled = doc != null;
            if (doc == null)
            {
                _path.Text = "";
                _where.Text = _info.Text = "";
                HideBanner();
                return;
            }
            _path.Text = _root != null && doc.Path.StartsWith(_root, StringComparison.OrdinalIgnoreCase) ? doc.Path.Substring(_root.TrimEnd('\\').Length).TrimStart('\\') : doc.Path;
            _path.ToolTip = doc.Path;
            _langSync = true;
            _lang.SelectedItem = doc.Ed.Lang;
            _langSync = false;
            if (doc.Stale) ShowBanner(File.Exists(doc.Path) ? "Ce fichier a aussi été modifié sur le disque alors que vous avez des changements non enregistrés." : "Ce fichier a été supprimé ou renommé sur le disque. Enregistrer le recrée.");
            else HideBanner();
            ShowCaret();
            ShowInfo();
            Dispatcher.BeginInvoke(new Action(() => doc.Ed.Box.Focus()), DispatcherPriority.Input);
        }

        private void ShowBanner(string text) { _bannerText.Text = text; _banner.Visibility = Visibility.Visible; }
        private void HideBanner() => _banner.Visibility = Visibility.Collapsed;

        private void ShowCaret() { if (_doc != null) _where.Text = "Ligne " + (_doc.Ed.CaretLine + 1) + ", colonne " + (_doc.Ed.CaretColumn + 1); }

        private void ShowInfo()
        {
            if (_doc == null) return;
            var enc = _doc.Enc is UTF8Encoding ? "UTF-8" : _doc.Enc is UnicodeEncoding ? "UTF-16" : "Latin-1";
            var indent = _doc.Ed.IndentUnit == "\t" ? "Tabulations" : _doc.Ed.IndentUnit.Length + " espaces";
            _info.Text = enc + (_doc.Bom ? " avec BOM" : "") + " · " + (_doc.Crlf ? "CRLF" : "LF") + " · " + indent;
        }

        private bool Say(string text, bool bad = false)
        {
            _say.Text = text;
            _say.SetResourceReference(TextBlock.ForegroundProperty, bad ? "B.Bad" : "B.Dim");
            return !bad;
        }

        private void OnKeys(object sender, KeyEventArgs e)
        {
            // Dans un terminal, les raccourcis appartiennent à l'assistant.
            if (_sessStage.IsKeyboardFocusWithin) return;
            var ctrl = Keyboard.Modifiers.HasFlag(ModifierKeys.Control);
            if (!ctrl) return;
            switch (e.Key)
            {
                case Key.S:
                    if (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)) { foreach (var d in _docs.Where(d => d.Dirty)) Save(d); }
                    else Save(_doc);
                    e.Handled = true;
                    break;
                case Key.W: if (_doc != null) _ = Close(_doc); e.Handled = true; break;
                case Key.F: if (_doc != null) { _find.Focus(); _find.SelectAll(); } e.Handled = true; break;
                case Key.O: PickFolder(); e.Handled = true; break;
            }
        }

        // ---------- Assistants : catalogue ----------

        private FrameworkElement BuildAgentsView()
        {
            var stack = new StackPanel();
            stack.Children.Add(Note("Chaque assistant tourne avec votre compte : abonnement Claude, ChatGPT, Google, GitHub… Aucune clé d'API. Vigie lance l'outil officiel dans le dossier du projet ; vous gardez la main sur chaque action qu'il propose.", "T.Sub", 0));

            var account = new CheckBox { Content = new TextBlock { Text = "Connexion par abonnement uniquement : retirer les clés d'API de l'environnement", TextWrapping = TextWrapping.Wrap }, IsChecked = Settings.Current.CodeAccountOnly, Margin = new Thickness(0, 10, 0, 0), ToolTip = "Sans cette précaution, une variable ANTHROPIC_API_KEY ou OPENAI_API_KEY ferait facturer l'usage à la clé au lieu de votre forfait." };
            account.Checked += (s, e) => { Settings.Current.CodeAccountOnly = true; Settings.Save(); };
            account.Unchecked += (s, e) => { Settings.Current.CodeAccountOnly = false; Settings.Save(); };
            stack.Children.Add(account);
            var quiet = new CheckBox { Content = new TextBlock { Text = "Couper la télémétrie non essentielle quand l'outil le permet", TextWrapping = TextWrapping.Wrap }, IsChecked = Settings.Current.CodeQuiet, Margin = new Thickness(0, 6, 0, 0), ToolTip = "Claude Code : télémétrie, rapports d'erreurs et vérifications non essentielles désactivés (CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC). Le panneau Réseau montre la différence." };
            quiet.Checked += (s, e) => { Settings.Current.CodeQuiet = true; Settings.Save(); };
            quiet.Unchecked += (s, e) => { Settings.Current.CodeQuiet = false; Settings.Save(); };
            stack.Children.Add(quiet);

            var head = new DockPanel { Margin = new Thickness(0, 14, 0, 6) };
            var re = Icon("", "Chercher de nouveau les outils installés", (s, e) => _ = Detect());
            DockPanel.SetDock(re, Dock.Right);
            head.Children.Add(re);
            head.Children.Add(new TextBlock { Text = "ASSISTANTS", Style = Style("T.Label"), VerticalAlignment = VerticalAlignment.Center });
            stack.Children.Add(head);
            stack.Children.Add(_agentList);
            var add = Btn("Ajouter un assistant…", (s, e) => _ = AddCustom(), "Une autre CLI (aider, opencode, cursor-agent…) : son nom et sa commande");
            add.HorizontalAlignment = HorizontalAlignment.Left;
            add.Margin = new Thickness(0, 6, 0, 0);
            stack.Children.Add(add);
            RenderAgents();
            return new ScrollViewer { Content = stack, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Padding = new Thickness(0, 0, 6, 0) };
        }

        private async Task Detect()
        {
            if (_detecting) return;
            _detecting = true;
            try
            {
                var agents = AiAgents.All();
                var found = await Task.Run(() => agents.Where(a => !a.IsCustom).ToDictionary(a => a.Id, a => AiAgents.Locate(a)));
                _found.Clear();
                foreach (var kv in found) if (kv.Value != null) _found[kv.Key] = kv.Value;
                _detected = true;
                RenderAgents();
            }
            finally { _detecting = false; }
        }

        private void RenderAgents()
        {
            _agentList.Children.Clear();
            foreach (var a in AiAgents.All()) _agentList.Children.Add(AgentCard(a));
        }

        private Border AgentCard(AiAgent a)
        {
            var installed = a.IsCustom || _found.ContainsKey(a.Id);
            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(34) });
            grid.ColumnDefinitions.Add(new ColumnDefinition());
            var glyph = new TextBlock { Text = a.Glyph, Style = Style("T.Icon"), FontSize = 18, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 2, 0, 0) };
            glyph.SetResourceReference(TextBlock.ForegroundProperty, installed ? "B.Accent" : "B.Dim");
            grid.Children.Add(glyph);

            var text = new StackPanel();
            var title = new StackPanel { Orientation = Orientation.Horizontal };
            title.Children.Add(new TextBlock { Text = a.Name, Style = Style("T.Body"), FontWeight = FontWeights.SemiBold });
            title.Children.Add(new TextBlock { Text = "  " + a.Vendor, Style = Style("T.Label"), VerticalAlignment = VerticalAlignment.Center });
            text.Children.Add(title);
            text.Children.Add(new TextBlock { Text = a.Account, Style = Style("T.Label"), TextWrapping = TextWrapping.Wrap });
            var state = new TextBlock { Style = Style("T.Label"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 0) };
            if (a.IsCustom) state.Text = a.CustomCommand;
            else if (installed) { state.Text = "Installé · " + _found[a.Id]; state.SetResourceReference(TextBlock.ForegroundProperty, "B.Good"); }
            else state.Text = _detected ? "Non installé" : "Recherche…";
            state.ToolTip = state.Text;
            text.Children.Add(state);
            if (!string.IsNullOrEmpty(a.LoginHint)) text.Children.Add(Note(a.LoginHint, "T.Label", 4));
            if (!string.IsNullOrEmpty(a.PrivacyHint))
            {
                var p = Note("Confidentialité : " + a.PrivacyHint, "T.Label", 4);
                p.SetResourceReference(TextBlock.ForegroundProperty, "B.Trust");
                text.Children.Add(p);
            }

            var buttons = new WrapPanel { Margin = new Thickness(0, 8, 0, 0) };
            if (installed) buttons.Children.Add(Btn("Lancer dans le projet", (s, e) => Launch(a, null), "Nouvelle session dans le dossier du projet", "Btn.Primary"));
            else if (!a.IsCustom) buttons.Children.Add(Btn("Installer…", (s, e) => _ = Install(a), "Montre la commande officielle avant de la lancer", "Btn.Primary"));
            if (installed && a.LoginArgs != null) buttons.Children.Add(Btn("Se connecter", (s, e) => Launch(a, a.LoginArgs), "Connexion au compte dans le navigateur"));
            if (installed && !a.IsCustom) buttons.Children.Add(Btn("Mettre à jour", (s, e) => _ = Install(a), "Réinstaller la dernière version"));
            if (a.IsCustom) buttons.Children.Add(Btn("Retirer", (s, e) => RemoveCustom(a), "Retirer cet assistant de la liste"));
            foreach (Button b in buttons.Children) b.Margin = new Thickness(0, 0, 6, 4);
            text.Children.Add(buttons);
            Grid.SetColumn(text, 1);
            grid.Children.Add(text);

            var card = new Border { Child = grid, CornerRadius = new CornerRadius(10), Padding = new Thickness(10), Margin = new Thickness(0, 0, 0, 8), BorderThickness = new Thickness(1) };
            card.SetResourceReference(Border.BackgroundProperty, "B.PanelHi");
            card.SetResourceReference(Border.BorderBrushProperty, "B.Stroke");
            return card;
        }

        private async Task AddCustom()
        {
            var name = (await Dlg.Prompt("Ajouter un assistant", "Nom affiché", "Aider"))?.Trim();
            if (string.IsNullOrEmpty(name)) return;
            var cmd = (await Dlg.Prompt("Ajouter un assistant", "Commande lancée dans le dossier du projet (comme dans une invite de commande)", "aider"))?.Trim();
            if (string.IsNullOrEmpty(cmd)) return;
            if (cmd.IndexOfAny(new[] { '\r', '\n', '\0' }) >= 0) { Toast.Show("Une seule ligne de commande.", ToastKind.Warn); return; }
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
            if (!await Dlg.Confirm("Installer " + a.Name, "Vigie va lancer, dans un terminal visible :\n\n" + summary + "\n\nL'outil est téléchargé depuis la source officielle de " + a.Vendor + ". La connexion à votre compte se fait ensuite au premier lancement.", "Installer", Risk.Caution)) return;
            var b64 = Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
            var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["PATH"] = AiAgents.FreshPath() };
            Start(a, "Installation · " + a.Name, Sh.System32(@"WindowsPowerShell\v1.0\powershell.exe"), "-NoLogo -NoProfile -ExecutionPolicy Bypass -EncodedCommand " + b64,
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), env, true);
            Journal.Note("Atelier : installation de " + a.Name, summary);
        }

        // ---------- Assistants : sessions ----------

        private void Launch(AiAgent a, string args)
        {
            if (_root == null)
            {
                PickFolder();
                if (_root == null) return;
            }
            string exe, line;
            if (a.IsCustom) (exe, line) = AiAgents.LaunchCustom(a.CustomCommand);
            else
            {
                var target = AiAgents.Locate(a);
                if (target == null) { Toast.Show(a.Name + " est introuvable : installez-le d'abord.", ToastKind.Warn); _ = Detect(); return; }
                (exe, line) = AiAgents.Launch(target, args);
            }
            var env = AiAgents.ChildEnv(a, Settings.Current.CodeAccountOnly, Settings.Current.CodeQuiet);
            var n = _sessions.Count(s => s.Agent.Id == a.Id) + 1;
            Start(a, (args != null ? "Connexion · " : "") + a.Name + (n > 1 ? " " + n : ""), exe, line, _root, env, false);
        }

        private void Start(AiAgent a, string label, string exe, string args, string cwd, Dictionary<string, string> env, bool install)
        {
            if (!ConPty.Supported) { Toast.Show("Terminal intégré indisponible : Windows 10 1809 ou plus récent requis.", ToastKind.Error); return; }
            var s = new Session { Agent = a, Label = label, Install = install, Term = new TermSession(label, 100, 30) };
            try { s.Term.Start(exe, args, cwd, env); }
            catch (Exception ex)
            {
                s.Term.Dispose();
                Toast.Show(a.Name + " n'a pas pu démarrer : " + ex.Message, ToastKind.Error);
                return;
            }
            s.Pid = s.Term.ProcessId;
            _net.Track(s.Pid, label);
            s.View = new TerminalView(s.Term) { Visibility = Visibility.Collapsed };
            _sessStage.Children.Add(s.View);
            s.Tab = SessionTab(s);
            _sessTabs.Children.Add(s.Tab);
            _sessions.Add(s);
            s.Term.Ended += () => Dispatcher.BeginInvoke(new Action(() => Ended(s)));
            RefreshFilter();
            Journal.Note("Atelier : " + label, "Dans " + cwd + (Settings.Current.CodeAccountOnly && a.ApiVariables.Length > 0 ? ". Clés d'API retirées : " + string.Join(", ", a.ApiVariables) + "." : "."));
            ShowView(1);
            SelectSession(s);
        }

        private void Ended(Session s)
        {
            if (s.Ended) return;
            s.Ended = true;
            _net.Untrack(s.Pid);
            s.Caption.Text = s.Label + " · terminée";
            if (s.Install) _ = Detect();
        }

        private Border SessionTab(Session s)
        {
            s.Caption = new TextBlock { Text = s.Label, FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
            s.Caption.SetResourceReference(TextBlock.ForegroundProperty, "B.Text");
            var glyph = new TextBlock { Text = s.Install ? "" : s.Agent.Glyph, Style = Style("T.Icon"), FontSize = 11, Margin = new Thickness(0, 0, 7, 0), VerticalAlignment = VerticalAlignment.Center };
            glyph.SetResourceReference(TextBlock.ForegroundProperty, "B.Accent");
            var close = new Button { Content = "", Style = Style("Btn.Icon"), FontSize = 8, Padding = new Thickness(5), Margin = new Thickness(6, 0, 0, 0), ToolTip = "Fermer (arrête l'assistant)" };
            close.Click += (o, e) => _ = CloseSession(s);
            var row = new StackPanel { Orientation = Orientation.Horizontal };
            row.Children.Add(glyph);
            row.Children.Add(s.Caption);
            row.Children.Add(close);
            var tab = new Border { Child = row, CornerRadius = new CornerRadius(8), Padding = new Thickness(10, 3, 4, 3), Margin = new Thickness(0, 0, 4, 0), Cursor = Cursors.Hand, Background = Brushes.Transparent };
            tab.MouseLeftButtonUp += (o, e) => { if (!e.Handled) SelectSession(s); };
            return tab;
        }

        private async Task CloseSession(Session s)
        {
            if (!s.Ended && !await Dlg.Confirm("Fermer la session", "« " + s.Label + " » est encore en cours. La fermer arrête l'assistant et ses commandes.", "Fermer", Risk.Caution)) return;
            var i = _sessions.IndexOf(s);
            _sessions.Remove(s);
            _net.Untrack(s.Pid);
            s.View.Detach();
            s.Term.Dispose();
            _sessStage.Children.Remove(s.View);
            _sessTabs.Children.Remove(s.Tab);
            if (_session == s) SelectSession(_sessions.Count == 0 ? null : _sessions[Math.Min(i, _sessions.Count - 1)]);
        }

        private void SelectSession(Session s)
        {
            _session = s;
            foreach (var x in _sessions)
            {
                var on = x == s;
                x.View.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
                if (on) x.Tab.SetResourceReference(Border.BackgroundProperty, "B.AccentSoft");
                else x.Tab.Background = Brushes.Transparent;
            }
            _sessEmpty.Visibility = s == null ? Visibility.Visible : Visibility.Collapsed;
            if (s != null) Dispatcher.BeginInvoke(new Action(() => s.View.Focus()), DispatcherPriority.Input);
        }

        private FrameworkElement BuildSessionsView()
        {
            var g = new Grid();
            g.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            g.RowDefinitions.Add(new RowDefinition());
            g.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            g.Children.Add(new ScrollViewer { Content = _sessTabs, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled, Margin = new Thickness(0, 0, 0, 6) });
            var frame = new Border { CornerRadius = new CornerRadius(8), ClipToBounds = true, Child = _sessStage, BorderThickness = new Thickness(1), Padding = new Thickness(4) };
            frame.SetResourceReference(Border.BorderBrushProperty, "B.Stroke");
            frame.SetResourceReference(Border.BackgroundProperty, "B.Bg");
            _sessEmpty.HorizontalAlignment = HorizontalAlignment.Center;
            _sessEmpty.VerticalAlignment = VerticalAlignment.Center;
            _sessEmpty.TextAlignment = TextAlignment.Center;
            _sessEmpty.MaxWidth = 320;
            _sessStage.Children.Add(_sessEmpty);
            Grid.SetRow(frame, 1);
            g.Children.Add(frame);

            var tools = new Grid { Margin = new Thickness(0, 8, 0, 0) };
            tools.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            tools.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var attach = new WrapPanel();
            attach.Children.Add(Btn("Joindre le fichier", (s, e) => { if (_doc != null) Attach(_doc.Path); else Toast.Show("Aucun fichier ouvert.", ToastKind.Info); }, "Écrit @chemin du fichier ouvert dans la session : l'assistant le lira"));
            attach.Children.Add(Btn("Joindre la sélection", (s, e) => AttachSelection(), "Colle le passage sélectionné, avec son fichier et ses lignes"));
            foreach (Button b in attach.Children) b.Margin = new Thickness(0, 0, 6, 6);
            tools.Children.Add(attach);
            var ask = new DockPanel();
            var send = Btn("Envoyer", (s, e) => SendAsk(), "Envoie le texte à la session en cours", "Btn.Primary");
            send.Margin = new Thickness(6, 0, 0, 0);
            DockPanel.SetDock(send, Dock.Right);
            ask.Children.Add(send);
            ask.Children.Add(_ask);
            _ask.KeyDown += (s, e) => { if (e.Key == Key.Enter && !Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)) { e.Handled = true; SendAsk(); } };
            Grid.SetRow(ask, 1);
            tools.Children.Add(ask);
            Grid.SetRow(tools, 2);
            g.Children.Add(tools);
            return g;
        }

        private Session Live()
        {
            if (_session != null && !_session.Ended && !_session.Install) return _session;
            Toast.Show("Aucune session d'assistant en cours : lancez-en une depuis l'onglet Assistants.", ToastKind.Info);
            return null;
        }

        private void Attach(string path)
        {
            var s = Live();
            if (s == null) return;
            s.Term.Paste(AiAgents.Mention(_root, path) + " ");
            ShowView(1);
            s.View.Focus();
        }

        private void AttachSelection()
        {
            var s = Live();
            if (s == null) return;
            if (_doc == null || _doc.Ed.Box.SelectionLength == 0) { Toast.Show("Sélectionnez d'abord un passage dans l'éditeur.", ToastKind.Info); return; }
            var box = _doc.Ed.Box;
            var from = box.GetLineIndexFromCharacterIndex(box.SelectionStart) + 1;
            var to = box.GetLineIndexFromCharacterIndex(box.SelectionStart + box.SelectionLength - 1) + 1;
            var fence = _doc.Ed.Lang.Name.Split(' ')[0].ToLowerInvariant();
            s.Term.Paste("Dans " + AiAgents.Mention(_root, _doc.Path) + " (lignes " + from + "-" + to + ") :\n```" + fence + "\n" + box.SelectedText.TrimEnd('\n') + "\n```\n");
            ShowView(1);
            s.View.Focus();
        }

        private void SendAsk()
        {
            var text = _ask.Text.Trim();
            if (text.Length == 0) return;
            var s = Live();
            if (s == null) return;
            s.Term.Paste(text);
            s.Term.Send("\r");
            _ask.Clear();
        }

        // ---------- Réseau ----------

        private FrameworkElement BuildNetView()
        {
            var g = new Grid();
            g.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            g.RowDefinitions.Add(new RowDefinition());
            var top = new StackPanel();
            top.Children.Add(Note("Destinations contactées par les sessions de l'Atelier et leurs sous-processus, relevées toutes les 0,4 s. Le contenu reste chiffré (HTTPS) : Vigie montre à qui partent les données, leur rôle probable et leur volume, pas le texte. Ce qui part : vos messages, les fichiers que l'assistant lit et la sortie des commandes qu'il lance.", "T.Sub", 0));
            if (!NetWatch.CanMeasure)
            {
                var w = Note("Volumes envoyés et reçus : relancez Vigie en administrateur pour les mesurer. Les destinations restent visibles sans.", "T.Label", 6);
                w.SetResourceReference(TextBlock.ForegroundProperty, "B.Warn");
                top.Children.Add(w);
            }
            var row = new WrapPanel { Margin = new Thickness(0, 8, 0, 6) };
            _netFilter.Margin = new Thickness(0, 0, 6, 4);
            _netFilter.SelectionChanged += (s, e) => RenderNet();
            row.Children.Add(_netFilter);
            var export = Btn("Exporter…", (s, e) => ExportNet(), "Enregistrer le relevé en CSV");
            var clear = Btn("Effacer", (s, e) => { _net.Clear(); RenderNet(); }, "Repartir d'un relevé vide");
            export.Margin = clear.Margin = new Thickness(0, 0, 6, 4);
            row.Children.Add(export);
            row.Children.Add(clear);
            top.Children.Add(row);
            _netSum.Margin = new Thickness(0, 0, 0, 6);
            top.Children.Add(_netSum);
            g.Children.Add(top);
            var scroll = new ScrollViewer { Content = _netList, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Padding = new Thickness(0, 0, 6, 0) };
            Grid.SetRow(scroll, 1);
            g.Children.Add(scroll);
            RefreshFilter();
            return g;
        }

        private void RefreshFilter()
        {
            var current = _netFilter.SelectedItem as string;
            var items = new List<string> { "Toutes les sessions" };
            items.AddRange(_sessions.Select(s => s.Label).Distinct());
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
                _netSum.Text = _sessions.Count == 0 ? "Aucune session lancée : rien à observer pour l'instant." : "Aucune connexion relevée pour l'instant.";
                return;
            }
            var measured = flows.Any(f => f.Measured);
            var groups = flows.GroupBy(f => f.Kind).OrderBy(x => x.Key).Select(x => RoleName(x.Key) + " " + x.Count());
            _netSum.Text = flows.Count + " destination(s) · " + flows.Sum(f => f.Connections) + " connexion(s)"
                + (measured ? " · envoyé " + Fmt.Size(flows.Sum(f => f.BytesOut)) + ", reçu " + Fmt.Size(flows.Sum(f => f.BytesIn)) : "")
                + "\n" + string.Join(" · ", groups);
            foreach (var f in flows) _netList.Children.Add(FlowRow(f));
        }

        private Border FlowRow(NetFlow f)
        {
            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(4) });
            grid.ColumnDefinitions.Add(new ColumnDefinition());
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var bar = new Border { CornerRadius = new CornerRadius(2) };
            bar.SetResourceReference(Border.BackgroundProperty, RoleBrush(f.Kind));
            grid.Children.Add(bar);

            var text = new StackPanel { Margin = new Thickness(10, 0, 8, 0) };
            var host = new TextBlock { Text = f.Host, Style = Style("T.Body"), FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis };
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

            var vol = new StackPanel { VerticalAlignment = VerticalAlignment.Center, MinWidth = 86 };
            vol.Children.Add(new TextBlock { Text = f.Measured ? "↑ " + Fmt.Size(f.BytesOut) : "↑ —", Style = Style("T.Body"), HorizontalAlignment = HorizontalAlignment.Right, ToolTip = "Envoyé vers ce serveur" });
            vol.Children.Add(new TextBlock { Text = f.Measured ? "↓ " + Fmt.Size(f.BytesIn) : "↓ —", Style = Style("T.Label"), HorizontalAlignment = HorizontalAlignment.Right, ToolTip = "Reçu de ce serveur" });
            Grid.SetColumn(vol, 2);
            grid.Children.Add(vol);

            var card = new Border
            {
                Child = grid,
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(0, 8, 10, 8),
                Margin = new Thickness(0, 0, 0, 6),
                ToolTip = "Adresses : " + string.Join(", ", f.Ips) + "\nSessions : " + string.Join(", ", f.Sessions)
            };
            card.SetResourceReference(Border.BackgroundProperty, "B.PanelHi");
            return card;
        }

        private void ExportNet()
        {
            var flows = _net.Snapshot(NetSession);
            if (flows.Count == 0) { Toast.Show("Rien à exporter.", ToastKind.Info); return; }
            var d = new Microsoft.Win32.SaveFileDialog { Filter = "CSV (*.csv)|*.csv", FileName = "atelier-reseau-" + DateTime.Now.ToString("yyyyMMdd-HHmm") + ".csv" };
            if (d.ShowDialog() != true) return;
            var sb = new StringBuilder();
            sb.AppendLine("Destination;Propriétaire;Rôle;Catégorie;Adresses;Ports;Sessions;Processus;Connexions;Octets envoyés;Octets reçus;Première;Dernière");
            foreach (var f in flows)
                sb.AppendLine(string.Join(";", new[]
                {
                    f.Host, f.Owner, f.Role, RoleName(f.Kind), string.Join(" ", f.Ips), string.Join(" ", f.Ports), string.Join(" | ", f.Sessions), string.Join(" ", f.Processes),
                    f.Connections.ToString(), f.Measured ? f.BytesOut.ToString() : "", f.Measured ? f.BytesIn.ToString() : "", f.First.ToString("s"), f.Last.ToString("s")
                }.Select(Csv)));
            try { File.WriteAllText(d.FileName, sb.ToString(), new UTF8Encoding(true)); Toast.Show("Relevé exporté.", ToastKind.Success); }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { Toast.Show(ex.Message, ToastKind.Error); }
        }

        /// <summary>Champ CSV : un nom d'hôte vient du réseau, il ne doit pas devenir une formule dans un tableur.</summary>
        private static string Csv(string v)
        {
            v = (v ?? "").Replace("\"", "\"\"").Replace("\r", " ").Replace("\n", " ");
            if (v.Length > 0 && "=+-@\t".IndexOf(v[0]) >= 0) v = "'" + v;
            return "\"" + v + "\"";
        }

        // ---------- Mise en page ----------

        private void ShowView(int n)
        {
            _view = n;
            for (var i = 0; i < 3; i++)
            {
                _views[i].Visibility = i == n ? Visibility.Visible : Visibility.Collapsed;
                _viewBtns[i].Style = Style(i == n ? "Btn.Primary" : "Btn.Ghost");
            }
            _viewBtns[1].Content = _sessions.Count > 0 ? "Sessions (" + _sessions.Count + ")" : "Sessions";
            if (n == 2) RenderNet();
            if (n == 1 && _session != null) Dispatcher.BeginInvoke(new Action(() => _session.View.Focus()), DispatcherPriority.Input);
        }

        private void ToggleTree()
        {
            var show = _treeCard.Visibility != Visibility.Visible;
            _treeCard.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            _treeCol.MinWidth = show ? 150 : 0;
            _treeCol.Width = show ? new GridLength(250) : new GridLength(0);
            _treeSplitCol.Width = new GridLength(show ? 8 : 0);
        }

        private void ToggleAi()
        {
            var show = _aiCard.Visibility != Visibility.Visible;
            _aiCard.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            _aiCol.MinWidth = show ? 320 : 0;
            _aiCol.Width = show ? new GridLength(470) : new GridLength(0);
            _aiSplitCol.Width = new GridLength(show ? 8 : 0);
        }

        private Border Welcome()
        {
            var s = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, MaxWidth = 440 };
            var glyph = new TextBlock { Text = "", Style = Style("T.Icon"), FontSize = 40, HorizontalAlignment = HorizontalAlignment.Center };
            glyph.SetResourceReference(TextBlock.ForegroundProperty, "B.Accent");
            s.Children.Add(glyph);
            s.Children.Add(new TextBlock { Text = "Votre atelier de code", Style = Style("T.H2"), HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 10, 0, 6) });
            foreach (var line in new[]
            {
                "1. Ouvrez le dossier d'un projet : tous les langages sont colorés.",
                "2. Installez un assistant (Claude Code, Codex, Gemini CLI…) et connectez-le avec votre abonnement.",
                "3. Lancez-le dans le projet, joignez-lui un fichier ou une sélection : ses modifications s'affichent ici.",
                "4. L'onglet Réseau montre où partent vos données pendant qu'il travaille."
            })
                s.Children.Add(Note(line, "T.Sub", 4));
            var open = Btn("Ouvrir un dossier…", (o, e) => PickFolder(), null, "Btn.Primary");
            open.HorizontalAlignment = HorizontalAlignment.Center;
            open.Margin = new Thickness(0, 14, 0, 0);
            s.Children.Add(open);
            return new Border { Child = s, Background = Brushes.Transparent };
        }

        private static Border Panel(UIElement child)
        {
            var b = new Border { Child = child, CornerRadius = new CornerRadius(12), Padding = new Thickness(10), BorderThickness = new Thickness(1) };
            b.SetResourceReference(Border.BackgroundProperty, "B.Panel");
            b.SetResourceReference(Border.BorderBrushProperty, "B.Stroke");
            return b;
        }

        private static GridSplitter Splitter(int column)
        {
            var s = new GridSplitter { Width = 8, HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Stretch, Background = Brushes.Transparent, ResizeBehavior = GridResizeBehavior.PreviousAndNext, Cursor = Cursors.SizeWE };
            Grid.SetColumn(s, column);
            return s;
        }

        private static Button Btn(string text, RoutedEventHandler click, string tip, string style = "Btn")
        {
            var b = new Button { Content = text, Style = Style(style), ToolTip = tip, Margin = new Thickness(6, 0, 0, 0) };
            if (click != null) b.Click += click;
            return b;
        }

        private static Button Icon(string glyph, string tip, RoutedEventHandler click)
        {
            var b = new Button { Content = glyph, Style = Style("Btn.Icon"), ToolTip = tip, Margin = new Thickness(4, 0, 0, 0) };
            b.Click += click;
            return b;
        }

        // ---------- Banc d'essai (ShotMode --atelier=) ----------

        internal void BenchOpen(string folder) => OpenFolder(folder);
        internal void BenchFile(string path) => OpenFile(path);
        internal void BenchView(int n) => ShowView(n);
        internal void BenchRun(string name, string command) => Launch(new AiAgent { Id = "banc", Name = name, Vendor = "Banc", Glyph = "", CustomCommand = command }, null);
        internal void BenchAgents() => ShowView(0);
    }
}

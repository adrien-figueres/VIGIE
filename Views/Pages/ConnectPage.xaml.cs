using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Vigie.Core;
using Vigie.Core.Connect;
using Vigie.Core.Term;
using Vigie.Visual;
using static Vigie.Views.Pages.PanelKit;

namespace Vigie.Views.Pages
{
    /// <summary>Un onglet de connexion : terminal, fichiers, ou tunnel d'un programme externe. Survit au changement de page.</summary>
    public sealed class ConnTab : INotifyPropertyChanged
    {
        public string Name { get; set; }
        public string Glyph { get; set; }
        public Brush Tint { get; set; }
        public FrameworkElement View;
        public TermSession Session;
        public TerminalView Term;
        internal ConnFiles Files;
        public SshPlan Plan, FilesPlan;
        public Process Tunnel;
        private bool _ended;

        public string Caption => _ended ? Name + " (terminé)" : Name;
        public bool Alive => !_ended;

        public void MarkEnded()
        {
            _ended = true;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Caption)));
        }

        public void Close()
        {
            Term?.Detach();
            Session?.Dispose();
            Files?.Close();
            try
            {
                if (Tunnel != null && !Tunnel.HasExited)
                {
                    Tunnel.Kill();
                }
            }
            catch (Exception ex) when (ex is InvalidOperationException || ex is System.ComponentModel.Win32Exception) { }
            Tunnel?.Dispose();
            Plan?.Dispose();
            FilesPlan?.Dispose();
        }

        public event PropertyChangedEventHandler PropertyChanged;
    }

    public partial class ConnectPage : UserControl, IPage
    {
        private const string DragFormat = "vigie-connexion";
        private readonly ObservableCollection<ConnTab> _tabs = new ObservableCollection<ConnTab>();
        private readonly DispatcherTimer _idle = new DispatcherTimer { Interval = TimeSpan.FromSeconds(30) };
        private readonly SemaphoreSlim _askGate = new SemaphoreSlim(1, 1);
        private TaskCompletionSource<string> _ask;
        private AskKind _askKind;
        private bool _tried;
        private Point _dragStart;

        public ConnectPage()
        {
            InitializeComponent();
            Tabs.ItemsSource = _tabs;
            BuildKinds();
            AskPass.UserSink = Ask;
            ConnVault.Changed += () => Dispatcher.BeginInvoke(new Action(Rebuild));
            _idle.Tick += (s, e) => ConnVault.LockIfIdle();
            _idle.Start();
            PreviewKeyDown += (s, e) => ConnVault.Touch();
            PreviewMouseDown += (s, e) => ConnVault.Touch();
            Tree.Drop += OnTreeDrop;
            Tree.DragOver += (s, e) =>
            {
                e.Effects = e.Data.GetDataPresent(DragFormat) ? DragDropEffects.Move : DragDropEffects.None;
                e.Handled = true;
            };
            Tree.ContextMenu = RootMenu();
            // Une fermeture brutale de Vigie a pu laisser une configuration ou une clé déchiffrée : rien n'est encore ouvert ici.
            SshLaunch.CleanLeftovers();
            ExternalLaunch.CleanLeftovers();
            Scratch.CleanLeftovers();
        }

        public void OnEnter()
        {
            if (!_tried)
            {
                _tried = true;
                var error = ConnVault.OpenAuto();
                if (error != null)
                {
                    LockText.Text = error;
                }
            }
            Rebuild();
        }

        public void OnLeave() { }

        private static ConnEntry Lookup(Guid id) => ConnVault.Data?.Entries.FirstOrDefault(x => x.Id == id);

        // ---------- Arbre ----------

        private void Rebuild()
        {
            var d = ConnVault.Data;
            var locked = d == null;
            LockPane.Visibility = locked ? Visibility.Visible : Visibility.Collapsed;
            Tree.Visibility = locked ? Visibility.Collapsed : Visibility.Visible;
            if (locked && string.IsNullOrEmpty(LockText.Text))
            {
                LockText.Text = "Entrez le mot de passe maître. Les connexions ouvertes continuent.";
            }
            VaultLine.Text = !ConnVault.Persistent ? "Mode Fantôme ou dossier en lecture seule : le coffre ne vit qu'en mémoire."
                : locked ? "Coffre chiffré, verrouillé."
                : "Coffre chiffré (AES-256) · " + (ConnVault.HasMaster ? ConnVault.AutoUnlock ? "mot de passe maître et compte Windows" : "mot de passe maître" : "ouvert par votre compte Windows");
            var open = _tabs.Count(t => t.Alive);
            Sub.Text = locked ? "Coffre verrouillé" + (open > 0 ? " · " + open + " connexion(s) ouverte(s)" : "")
                : d.Entries.Count + " session(s) · " + d.Folders.Count + " dossier(s)" + (open > 0 ? " · " + open + " ouverte(s)" : "");
            Tree.Items.Clear();
            TreeEmpty.Visibility = !locked && d.Entries.Count == 0 && d.Folders.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            if (locked)
            {
                return;
            }
            var filter = Search.Text.Trim();
            Fill(Tree.Items, null, filter, new HashSet<Guid>());
        }

        private bool Fill(ItemCollection into, Guid? parent, string filter, HashSet<Guid> seen)
        {
            var d = ConnVault.Data;
            var any = false;
            foreach (var f in d.Folders.Where(f => f.Parent == parent).OrderBy(f => f.Name, StringComparer.CurrentCultureIgnoreCase))
            {
                if (!seen.Add(f.Id))
                {
                    continue;
                }
                var node = FolderNode(f);
                var has = Fill(node.Items, f.Id, filter, seen);
                if (filter.Length > 0 && !has && !Match(f.Name, filter))
                {
                    continue;
                }
                if (filter.Length > 0)
                {
                    node.IsExpanded = true;
                }
                into.Add(node);
                any = true;
            }
            foreach (var e in d.Entries.Where(e => e.Folder == parent).OrderBy(e => e.Name, StringComparer.CurrentCultureIgnoreCase))
            {
                if (filter.Length > 0 && !Match(e.Name, filter) && !Match(e.Host, filter) && !Match(e.User, filter) && !Match(ConnCatalog.Info(e.Kind).Title, filter))
                {
                    continue;
                }
                into.Add(EntryNode(e));
                any = true;
            }
            return any;
        }

        private static bool Match(string text, string filter) => (text ?? "").IndexOf(filter, StringComparison.CurrentCultureIgnoreCase) >= 0;

        private TreeViewItem FolderNode(ConnFolder f)
        {
            var head = new StackPanel { Orientation = Orientation.Horizontal };
            var icon = new TextBlock { Text = f.Icon ?? "", Style = Style("T.Icon"), FontSize = 13, Margin = new Thickness(0, 0, 7, 0), VerticalAlignment = VerticalAlignment.Center };
            icon.SetResourceReference(TextBlock.ForegroundProperty, f.Color ?? "B.Dim");
            head.Children.Add(icon);
            head.Children.Add(new TextBlock { Text = f.Name, Style = Style("T.Body"), FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center });
            var node = new TreeViewItem { Header = head, Tag = f, IsExpanded = f.Expanded, AllowDrop = true };
            node.Expanded += (s, e) =>
            {
                if (e.OriginalSource == node)
                {
                    f.Expanded = true;
                }
            };
            node.Collapsed += (s, e) =>
            {
                if (e.OriginalSource == node)
                {
                    f.Expanded = false;
                }
            };
            node.ContextMenu = FolderMenu(f);
            Draggable(node);
            return node;
        }

        private TreeViewItem EntryNode(ConnEntry e)
        {
            var info = ConnCatalog.Info(e.Kind);
            var head = new Grid();
            head.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(24) });
            head.ColumnDefinitions.Add(new ColumnDefinition());
            var icon = new TextBlock { Text = e.Icon ?? info.Glyph, Style = Style("T.Icon"), FontSize = 14, VerticalAlignment = VerticalAlignment.Center };
            icon.SetResourceReference(TextBlock.ForegroundProperty, e.Color ?? "B.Accent");
            head.Children.Add(icon);
            var text = new StackPanel();
            var title = new StackPanel { Orientation = Orientation.Horizontal };
            title.Children.Add(new TextBlock { Text = e.Name, Style = Style("T.Body"), TextTrimming = TextTrimming.CharacterEllipsis });
            if (!ConnSecurity.IsEncrypted(e))
            {
                var warn = new TextBlock { Text = "", Style = Style("T.Icon"), FontSize = 10, Margin = new Thickness(6, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center, ToolTip = "Protocole non chiffré" };
                warn.SetResourceReference(TextBlock.ForegroundProperty, "B.Warn");
                title.Children.Add(warn);
            }
            text.Children.Add(title);
            text.Children.Add(new TextBlock { Text = Describe(e), Style = Style("T.Label"), TextTrimming = TextTrimming.CharacterEllipsis });
            Grid.SetColumn(text, 1);
            head.Children.Add(text);
            var node = new TreeViewItem { Header = head, Tag = e, ToolTip = e.Notes };
            node.MouseDoubleClick += (s, a) =>
            {
                if (node.IsSelected)
                {
                    a.Handled = true;
                    _ = Open(e);
                }
            };
            node.KeyDown += (s, a) =>
            {
                if (a.Key == Key.Enter)
                {
                    _ = Open(e);
                }
            };
            node.ContextMenu = EntryMenu(e);
            Draggable(node);
            return node;
        }

        private static string Describe(ConnEntry e)
        {
            var kind = ConnCatalog.Info(e.Kind).Title;
            if (e.Vm != null)
            {
                return kind + " · VM de ce poste";
            }
            switch (e.Kind)
            {
                case ConnKind.Serial: return kind + " · " + e.Opt("com") + " " + e.Opt("baud", "115200");
                case ConnKind.Shell: return kind + " · " + (e.Opt("shell") == "wsl" ? "WSL " + e.Opt("distro") : e.Opt("shell", "powershell"));
                case ConnKind.File: return kind + " · " + e.Opt(ConnKeys.Path);
                case ConnKind.Browser: return kind + " · " + e.Opt("url");
                case ConnKind.S3: return kind + " · " + (e.Opt("bucket").Length > 0 ? e.Opt("bucket") : e.Opt("endpoint", "s3.amazonaws.com"));
                default: return kind + " · " + (e.User.Length > 0 ? e.User + "@" : "") + e.Host;
            }
        }

        private void OnSearch(object s, TextChangedEventArgs e)
        {
            SearchHint.Visibility = Search.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            Rebuild();
        }

        // ---------- Glisser-déposer : ranger sessions et dossiers ----------

        private void Draggable(TreeViewItem node)
        {
            node.PreviewMouseLeftButtonDown += (s, e) => _dragStart = e.GetPosition(Tree);
            node.MouseMove += (s, e) =>
            {
                if (e.LeftButton != MouseButtonState.Pressed || e.OriginalSource is TextBox)
                {
                    return;
                }
                var p = e.GetPosition(Tree);
                if (Math.Abs(p.X - _dragStart.X) < 6 && Math.Abs(p.Y - _dragStart.Y) < 6)
                {
                    return;
                }
                if (!node.IsSelected)
                {
                    return;
                }
                e.Handled = true;
                DragDrop.DoDragDrop(node, new DataObject(DragFormat, node.Tag), DragDropEffects.Move);
            };
        }

        private void OnTreeDrop(object sender, DragEventArgs e)
        {
            if (ConnVault.Data == null || !e.Data.GetDataPresent(DragFormat))
            {
                return;
            }
            var moved = e.Data.GetData(DragFormat);
            var target = (e.OriginalSource as DependencyObject)?.ParentOf<TreeViewItem>()?.Tag;
            Guid? folder = target is ConnFolder f ? f.Id : target is ConnEntry te ? te.Folder : null;
            e.Handled = true;
            if (moved is ConnEntry me)
            {
                me.Folder = folder;
            }
            else if (moved is ConnFolder mf)
            {
                // Un dossier ne se range pas dans l'un de ses descendants.
                for (var x = folder; x != null; x = ConnVault.Data.Folders.FirstOrDefault(y => y.Id == x)?.Parent)
                {
                    if (x == mf.Id)
                    {
                        return;
                    }
                }
                mf.Parent = folder;
            }
            Persist();
        }

        // ---------- Menus ----------

        private ContextMenu RootMenu()
        {
            var m = new ContextMenu();
            m.Items.Add(Item("Nouvelle session…", () => Edit(new ConnEntry { Kind = ConnKind.Ssh }, true)));
            m.Items.Add(Item("Nouveau dossier…", () => _ = NewFolder(null)));
            return m;
        }

        private ContextMenu EntryMenu(ConnEntry e)
        {
            var m = new ContextMenu();
            m.Items.Add(Item("Ouvrir", () => _ = Open(e)));
            m.Items.Add(Item("Modifier…", () => Edit(e, false)));
            m.Items.Add(Item("Dupliquer", () =>
            {
                var c = e.Clone();
                c.Id = Guid.NewGuid();
                c.Name = e.Name + " (copie)";
                c.Created = DateTime.UtcNow;
                c.LastUsed = null;
                ConnVault.Data.Entries.Add(c);
                Persist();
            }));
            var move = new MenuItem { Header = "Déplacer vers" };
            move.Items.Add(Item("Racine", () =>
            {
                e.Folder = null;
                Persist();
            }));
            foreach (var f in ConnVault.Data.Folders.OrderBy(ConnEditor.FolderPath))
            {
                var id = f.Id;
                move.Items.Add(Item(ConnEditor.FolderPath(f), () =>
                {
                    e.Folder = id;
                    Persist();
                }));
            }
            m.Items.Add(move);
            m.Items.Add(new Separator());
            m.Items.Add(Item("Supprimer…", () => _ = Delete(e)));
            return m;
        }

        private ContextMenu FolderMenu(ConnFolder f)
        {
            var m = new ContextMenu();
            m.Items.Add(Item("Nouvelle session ici…", () => Edit(new ConnEntry { Kind = ConnKind.Ssh, Folder = f.Id }, true)));
            m.Items.Add(Item("Nouveau sous-dossier…", () => _ = NewFolder(f.Id)));
            m.Items.Add(Item("Renommer…", async () =>
            {
                var name = await Dlg.Prompt("Renommer le dossier", "Nom", f.Name);
                if (string.IsNullOrWhiteSpace(name))
                {
                    return;
                }
                f.Name = name.Trim();
                Persist();
            }));
            m.Items.Add(Item("Icône et couleur…", () => EditFolderLook(f)));
            m.Items.Add(new Separator());
            m.Items.Add(Item("Supprimer le dossier…", async () =>
            {
                var d = ConnVault.Data;
                var inside = d.Entries.Count(x => x.Folder == f.Id) + d.Folders.Count(x => x.Parent == f.Id);
                if (!await Dlg.Confirm("Supprimer « " + f.Name + " »", inside == 0 ? "Le dossier est vide." : "Ses " + inside + " éléments remontent d'un niveau : aucune session n'est supprimée.", "Supprimer", Risk.Caution))
                {
                    return;
                }
                foreach (var x in d.Entries.Where(x => x.Folder == f.Id))
                {
                    x.Folder = f.Parent;
                }
                foreach (var x in d.Folders.Where(x => x.Parent == f.Id))
                {
                    x.Parent = f.Parent;
                }
                d.Folders.Remove(f);
                Persist();
            }));
            return m;
        }

        private static MenuItem Item(string text, Action act)
        {
            var mi = new MenuItem { Header = text };
            mi.Click += (s, e) => act();
            return mi;
        }

        // ---------- Sessions et dossiers ----------

        private void Persist()
        {
            var error = ConnVault.Save();
            if (error != null)
            {
                Toast.Show(error, ToastKind.Error);
            }
            Rebuild();
        }

        private Guid? SelectedFolder => (Tree.SelectedItem as TreeViewItem)?.Tag is ConnFolder f ? f.Id : ((Tree.SelectedItem as TreeViewItem)?.Tag as ConnEntry)?.Folder;

        private bool Ready()
        {
            if (ConnVault.Data != null)
            {
                return true;
            }
            Toast.Show("Déverrouillez d'abord le coffre.", ToastKind.Warn);
            MasterBox.Focus();
            return false;
        }

        private void OnNew(object s, RoutedEventArgs e)
        {
            if (Ready())
            {
                Edit(new ConnEntry { Kind = ConnKind.Ssh, Folder = SelectedFolder }, true);
            }
        }

        private void OnNewFolder(object s, RoutedEventArgs e)
        {
            if (Ready())
            {
                _ = NewFolder(SelectedFolder);
            }
        }

        private async Task NewFolder(Guid? parent)
        {
            var name = await Dlg.Prompt("Nouveau dossier", "Nom du dossier", "");
            if (string.IsNullOrWhiteSpace(name))
            {
                return;
            }
            ConnVault.Data.Folders.Add(new ConnFolder { Name = name.Trim(), Parent = parent });
            Persist();
        }

        private async void OnImport(object s, RoutedEventArgs e)
        {
            if (!Ready())
            {
                return;
            }
            try
            {
                var n = await ConnImport.FromMachines(true);
                Persist();
                Toast.Show(n == 0 ? "Rien de nouveau : chaque machine de ce poste a déjà sa session." : n + " session(s) ajoutée(s) dans « " + ConnImport.FolderName + " ».", n == 0 ? ToastKind.Info : ToastKind.Success);
            }
            catch (Exception ex) when (ex is InvalidOperationException || ex is IOException)
            {
                Toast.Show("Lecture des machines impossible : " + ex.Message, ToastKind.Error);
            }
        }

        private void Edit(ConnEntry e, bool isNew)
        {
            if (!Ready())
            {
                return;
            }
            ShowSide(new ConnEditor(e, isNew, async (saved, open) =>
            {
                var d = ConnVault.Data;
                if (d == null)
                {
                    Toast.Show("Coffre verrouillé pendant l'édition : rien n'a été enregistré.", ToastKind.Error);
                    return;
                }
                var i = d.Entries.FindIndex(x => x.Id == saved.Id);
                if (i >= 0)
                {
                    d.Entries[i] = saved;
                }
                else
                {
                    d.Entries.Add(saved);
                }
                HideSide();
                Persist();
                if (open)
                {
                    await Open(saved);
                }
            }, HideSide, async gone =>
            {
                if (await Delete(Lookup(gone.Id) ?? gone))
                {
                    HideSide();
                }
            }));
        }

        private async Task<bool> Delete(ConnEntry e)
        {
            var users = ConnVault.Data.Entries.Where(x => x.Opt("jump") == e.Id.ToString() || x.Opt(ConnKeys.Tunnel) == e.Id.ToString()).Select(x => x.Name).ToList();
            var msg = "La session et ses secrets sont retirés du coffre." + (users.Count > 0 ? " Elle sert de rebond ou de tunnel à : " + string.Join(", ", users) + "." : "");
            if (!await Dlg.Confirm("Supprimer « " + e.Name + " »", msg, "Supprimer", Risk.Danger))
            {
                return false;
            }
            ConnVault.Data.Entries.RemoveAll(x => x.Id == e.Id);
            Persist();
            return true;
        }

        private void EditFolderLook(ConnFolder f)
        {
            var panel = new StackPanel();
            panel.Children.Add(Head("Dossier « " + f.Name + " »"));
            var icon = f.Icon;
            panel.Children.Add(ConnEditor.IconPicker(() => icon, v => icon = v));
            var colors = new ComboBox { Margin = new Thickness(0, 8, 0, 0) };
            colors.Items.Add("Grise");
            foreach (var c in ConnCatalog.Colors)
            {
                colors.Items.Add(c.Substring(2));
            }
            colors.SelectedIndex = f.Color == null ? 0 : Array.IndexOf(ConnCatalog.Colors, f.Color) + 1;
            panel.Children.Add(colors);
            var ok = new Button { Content = "Enregistrer", Style = Style("Btn.Primary") };
            ok.Click += (s, e) =>
            {
                f.Icon = icon;
                f.Color = colors.SelectedIndex <= 0 ? null : ConnCatalog.Colors[colors.SelectedIndex - 1];
                HideSide();
                Persist();
            };
            var cancel = new Button { Content = "Annuler", Style = Style("Btn.Ghost") };
            cancel.Click += (s, e) => HideSide();
            panel.Children.Add(Buttons(ok, cancel));
            ShowSide(panel);
        }

        private void BuildKinds()
        {
            foreach (var k in ConnCatalog.All)
            {
                var body = new Grid();
                body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(30) });
                body.ColumnDefinitions.Add(new ColumnDefinition());
                var g = new TextBlock { Text = k.Glyph, Style = Style("T.Icon"), FontSize = 18, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 2, 0, 0) };
                g.SetResourceReference(TextBlock.ForegroundProperty, k.Encrypted ? "B.Accent" : "B.Warn");
                body.Children.Add(g);
                var text = new StackPanel();
                var name = new StackPanel { Orientation = Orientation.Horizontal };
                name.Children.Add(new TextBlock { Text = k.Title, Style = Style("T.Body"), FontWeight = FontWeights.SemiBold });
                text.Children.Add(name);
                text.Children.Add(new TextBlock { Text = k.Tagline, Style = Style("T.Label"), TextWrapping = TextWrapping.Wrap });
                if (!k.Encrypted)
                {
                    text.Children.Add(new TextBlock { Text = k.Kind == ConnKind.Browser ? "Chiffré en https:// seulement" : k.Kind == ConnKind.Ftp ? "Chiffré en FTPS seulement" : "Non chiffré : tunnel SSH conseillé", Style = Style("T.Label"), Foreground = (Brush)FindResource("B.Warn"), TextWrapping = TextWrapping.Wrap });
                }
                Grid.SetColumn(text, 1);
                body.Children.Add(text);
                var tile = new Border { Style = Style("Tile"), Width = 230, MinHeight = 74, Margin = new Thickness(0, 0, 10, 10), Padding = new Thickness(12, 10, 12, 10), Cursor = Cursors.Hand, Child = body };
                var kind = k.Kind;
                tile.MouseLeftButtonUp += async (s, e) =>
                {
                    if (Ready())
                    {
                        Edit(new ConnEntry { Kind = kind, Folder = SelectedFolder }, true);
                    }
                };
                Kinds.Children.Add(tile);
            }
        }

        // ---------- Panneau latéral (éditeur, coffre) ----------

        private void ShowSide(UIElement content)
        {
            SidePane.Child = content;
            SidePane.Visibility = Visibility.Visible;
            Welcome.Visibility = TabsPane.Visibility = Visibility.Collapsed;
        }

        private void HideSide()
        {
            SidePane.Child = null;
            SidePane.Visibility = Visibility.Collapsed;
            UpdatePanes();
        }

        private void UpdatePanes()
        {
            if (SidePane.Visibility == Visibility.Visible)
            {
                return;
            }
            TabsPane.Visibility = _tabs.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            Welcome.Visibility = _tabs.Count > 0 ? Visibility.Collapsed : Visibility.Visible;
        }

        // ---------- Coffre ----------

        private async void OnUnlock(object s, RoutedEventArgs e)
        {
            var pass = MasterBox.Password;
            MasterBox.Clear();
            UnlockButton.IsEnabled = false;
            UnlockButton.Content = "Vérification…";
            // PBKDF2 à 600 000 tours : hors du fil UI.
            var error = await Task.Run(() => ConnVault.Unlock(pass));
            UnlockButton.IsEnabled = true;
            UnlockButton.Content = "Déverrouiller";
            if (error != null)
            {
                LockText.Text = error;
                Toast.Show(error, ToastKind.Error);
            }
            Rebuild();
        }

        private void OnMasterKey(object s, KeyEventArgs e)
        {
            if (e.Key == Key.Enter)
            {
                OnUnlock(s, e);
            }
        }

        private void OnVault(object s, RoutedEventArgs e) => ShowSide(VaultPanel());

        private UIElement VaultPanel()
        {
            var p = new StackPanel { Margin = new Thickness(0, 0, 10, 0) };
            p.Children.Add(Head("Coffre des connexions"));
            p.Children.Add(Note("Sessions, dossiers, adresses, comptes, mots de passe, phrases secrètes et clés importées : tout est chiffré d'un bloc, avec une clé aléatoire. Le fichier est signé : une modification extérieure est détectée et rien n'est chargé."));
            p.Children.Add(Row("Fichier", ConnVault.Persistent ? ConnVault.FilePath : "Aucun : mode Fantôme ou lecture seule", 140));
            p.Children.Add(Row("Chiffrement", "AES-256-CBC et HMAC-SHA256, clé de 512 bits", 140));
            p.Children.Add(Row("Mot de passe maître", ConnVault.HasMaster ? "PBKDF2-SHA256, 600 000 tours" : "Aucun", 140));
            p.Children.Add(Row("Ouverture", ConnVault.HasMaster ? ConnVault.AutoUnlock ? "Mot de passe maître, ou automatique pour votre compte Windows sur ce PC" : "Mot de passe maître à chaque lancement" : "Automatique pour votre compte Windows sur ce PC (DPAPI)", 140));

            if (ConnVault.Data == null)
            {
                p.Children.Add(Card("Coffre verrouillé", "Déverrouillez-le pour changer sa protection."));
                p.Children.Add(Knob("Fermer", (a, b) => HideSide(), "Btn.Ghost"));
                return p;
            }

            if (!ConnVault.HasMaster)
            {
                p.Children.Add(Card("Conseil : posez un mot de passe maître", "Sans lui, tout programme lancé sous votre compte Windows peut ouvrir ce coffre, et il ne s'ouvre que sur ce PC. Avec lui, le coffre suit Vigie sur une clé USB et résiste au vol du compte.", "B.WarnSoft"));
            }

            p.Children.Add(new TextBlock { Text = ConnVault.HasMaster ? "Changer le mot de passe maître" : "Poser un mot de passe maître", Style = Style("T.H2"), Margin = new Thickness(0, 14, 0, 0) });
            var first = new PasswordBox { Margin = new Thickness(0, 6, 0, 0) };
            var again = new PasswordBox { Margin = new Thickness(0, 6, 0, 0) };
            p.Children.Add(Note("Au moins 12 signes, trois sortes de caractères. Il n'existe aucun moyen de le retrouver : un oubli rend le coffre illisible ailleurs que sur ce compte, si l'ouverture automatique est gardée.", "T.Label"));
            p.Children.Add(first);
            p.Children.Add(Note("Confirmation", "T.Label"));
            p.Children.Add(again);
            var auto = new CheckBox { Style = Style("Toggle"), Content = "Ouvrir aussi automatiquement avec mon compte Windows", IsChecked = ConnVault.HasMaster && ConnVault.AutoUnlock, Margin = new Thickness(0, 10, 0, 0) };
            p.Children.Add(auto);
            p.Children.Add(Note("Plus pratique, moins sûr : le mot de passe maître ne protège alors que contre un autre compte ou un autre PC.", "T.Label"));
            var set = new Button { Content = ConnVault.HasMaster ? "Changer" : "Protéger le coffre", Style = Style("Btn.Primary") };
            set.Click += async (a, b) =>
            {
                if (first.Password != again.Password)
                {
                    Toast.Show("Les deux saisies diffèrent.", ToastKind.Error);
                    return;
                }
                var pass = first.Password;
                var keepAuto = auto.IsChecked == true;
                first.Clear();
                again.Clear();
                set.IsEnabled = false;
                var error = await Task.Run(() => ConnVault.SetMaster(pass, keepAuto));
                set.IsEnabled = true;
                if (error != null)
                {
                    Toast.Show(error, ToastKind.Error);
                    return;
                }
                Journal.Note("Coffre des connexions protégé par un mot de passe maître", keepAuto ? "Ouverture automatique gardée pour ce compte." : "Mot de passe demandé à chaque ouverture.", JournalLevel.Success);
                Toast.Show("Coffre protégé.", ToastKind.Success);
                ShowSide(VaultPanel());
            };
            var buttons = new List<Button> { set };
            if (ConnVault.HasMaster)
            {
                var remove = new Button { Content = "Retirer", Style = Style("Btn.Danger") };
                remove.Click += async (a, b) =>
                {
                    if (!await Dlg.Confirm("Retirer le mot de passe maître", "Le coffre ne s'ouvrira plus qu'avec votre compte Windows, sur ce PC, et sans question.", "Retirer", Risk.Danger))
                    {
                        return;
                    }
                    var error = ConnVault.SetMaster(null, true);
                    if (error != null)
                    {
                        Toast.Show(error, ToastKind.Error);
                    }
                    ShowSide(VaultPanel());
                };
                buttons.Add(remove);
            }
            p.Children.Add(Buttons(buttons.ToArray()));

            if (ConnVault.HasMaster)
            {
                p.Children.Add(new TextBlock { Text = "Verrouillage", Style = Style("T.H2"), Margin = new Thickness(0, 14, 0, 0) });
                var delays = new[] { 0, 5, 15, 30, 60 };
                var combo = new ComboBox { ItemsSource = delays.Select(m => m == 0 ? "Jamais" : "Après " + m + " min d'inactivité").ToList(), SelectedIndex = Math.Max(0, Array.IndexOf(delays, ConnVault.Data.AutoLock)), Margin = new Thickness(0, 6, 0, 0) };
                combo.SelectionChanged += (a, b) =>
                {
                    ConnVault.Data.AutoLock = delays[combo.SelectedIndex];
                    Persist();
                };
                p.Children.Add(combo);
                if (!ConnVault.AutoUnlock)
                {
                    p.Children.Add(Knob("Verrouiller maintenant", (a, b) =>
                    {
                        HideSide();
                        ConnVault.Lock();
                    }));
                }
            }
            p.Children.Add(Knob("Fermer", (a, b) => HideSide(), "Btn.Ghost", 16));
            return new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = p };
        }

        // ---------- Ouverture ----------

        private async Task Open(ConnEntry e)
        {
            var error = ConnCheck.Validate(e);
            if (error != null)
            {
                Toast.Show(error, ToastKind.Error);
                return;
            }
            var risks = ConnSecurity.Analyze(e, Lookup).Where(r => r.Level == RiskLevel.Danger).ToList();
            if (risks.Count > 0 && !await Dlg.Confirm("Connexion exposée : " + e.Name, string.Join("\n\n", risks.Select(r => r.Title + " " + r.Advice)), "Ouvrir quand même", Risk.Caution))
            {
                return;
            }

            e.LastUsed = DateTime.UtcNow;
            ConnVault.Save();
            // Ni hôte ni compte dans la Boîte noire : ils restent dans le coffre chiffré.
            Journal.Note("Connexion « " + e.Name + " »", ConnCatalog.Info(e.Kind).Title, JournalLevel.Info);
            try
            {
                switch (ConnCatalog.Info(e.Kind).Surface)
                {
                    case ConnSurface.External:
                        await OpenExternal(e);
                        break;
                    case ConnSurface.Files:
                        OpenFiles(e);
                        break;
                    default:
                        await OpenTerminal(e);
                        break;
                }
            }
            catch (Exception ex) when (ex is ArgumentException || ex is IOException || ex is UnauthorizedAccessException || ex is System.ComponentModel.Win32Exception || ex is InvalidOperationException || ex is OperationCanceledException || ex is System.Net.Sockets.SocketException)
            {
                Journal.Note("Connexion « " + e.Name + " » impossible", ex.Message, JournalLevel.Error);
                Toast.Show(SshLaunch.Explain(ex.Message) ?? ex.Message, ToastKind.Error);
            }
        }

        private ConnTab AddTab(ConnEntry e, FrameworkElement view)
        {
            var info = ConnCatalog.Info(e.Kind);
            var tab = new ConnTab { Name = e.Name, Glyph = e.Icon ?? info.Glyph, Tint = (Brush)FindResource(e.Color ?? (info.Encrypted ? "B.Accent" : "B.Warn")), View = view };
            view.Visibility = Visibility.Collapsed;
            TabHost.Children.Add(view);
            _tabs.Add(tab);
            HideSide();
            Tabs.SelectedItem = tab;
            Rebuild();
            return tab;
        }

        private async Task OpenTerminal(ConnEntry e)
        {
            if (!ConPty.Supported && (e.Kind == ConnKind.Ssh || e.Kind == ConnKind.Shell || e.Kind == ConnKind.Mosh))
            {
                throw new InvalidOperationException("Terminal intégré indisponible : Windows 10 1809 ou plus récent requis.");
            }
            TermSession session;
            SshPlan plan = null;
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            switch (e.Kind)
            {
                case ConnKind.Ssh:
                    plan = await SshLaunch.Prepare(e, Lookup, SshMode.Terminal);
                    session = new TermSession(e.Name, 100, 30);
                    try
                    {
                        session.Start(SshLaunch.Exe, plan.Args, null, plan.Env);
                    }
                    catch
                    {
                        plan.Dispose();
                        session.Dispose();
                        throw;
                    }
                    break;
                case ConnKind.Telnet:
                    session = new TermSession(e.Name, 100, 30, await TelnetTransport.Connect(e.Host, e.Port, e.Opt("term", "xterm-256color"), e.Opt("newline", "crlf"), cts.Token));
                    break;
                case ConnKind.Rlogin:
                    var local = e.Opt("localuser");
                    session = new TermSession(e.Name, 100, 30, await RloginTransport.Connect(e.Host, e.Port, local.Length > 0 ? local : null, e.User, e.Opt("term", "xterm"), cts.Token));
                    break;
                case ConnKind.Serial:
                    session = new TermSession(e.Name, 100, 30, SerialTransport.Open(e));
                    break;
                case ConnKind.Mosh:
                    var (mexe, margs) = SshLaunch.Mosh(e);
                    session = new TermSession(e.Name, 100, 30);
                    session.Start(mexe, margs);
                    break;
                default:
                    var (exe, args, cwd) = SshLaunch.Shell(e);
                    session = new TermSession(e.Name, 100, 30);
                    session.Start(exe, args, cwd);
                    break;
            }

            var view = new TerminalView(session);
            view.Highlight = e.Opt("highlight", "1") == "1";
            FrameworkElement host = view;
            ConnFiles files = null;
            if (e.Kind == ConnKind.Ssh && e.Opt("files", "1") == "1")
            {
                files = new ConnFiles(() => SftpFor(e, _tabs.FirstOrDefault(t => t.Session == session)));
                var grid = new Grid();
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(290), MinWidth = 160 });
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(8) });
                grid.ColumnDefinitions.Add(new ColumnDefinition { MinWidth = 300 });
                grid.Children.Add(files);
                var split = new GridSplitter { Width = 8, HorizontalAlignment = HorizontalAlignment.Stretch, Background = Brushes.Transparent, ResizeBehavior = GridResizeBehavior.PreviousAndNext };
                Grid.SetColumn(split, 1);
                grid.Children.Add(split);
                Grid.SetColumn(view, 2);
                grid.Children.Add(view);
                host = grid;
            }

            var tab = AddTab(e, host);
            tab.Session = session;
            tab.Term = view;
            tab.Plan = plan;
            tab.Files = files;
            WatchOutput(tab, e);
            session.Ended += () => Dispatcher.BeginInvoke(new Action(() =>
            {
                tab.MarkEnded();
                tab.Plan?.Dispose();
                tab.Plan = null;
                Rebuild();
            }));
        }

        /// <summary>
        /// Surveille ce que ssh écrit : une empreinte changée déclenche l'alerte, et l'arborescence se connecte une fois la session
        /// ouverte (une invite reçue), pour que l'empreinte n'ait été confirmée qu'une fois.
        /// </summary>
        private void WatchOutput(ConnTab tab, ConnEntry e)
        {
            var seen = new StringBuilder();
            var alerted = 0;
            var started = 0;
            tab.Session.Text += t =>
            {
                lock (seen)
                {
                    if (seen.Length < 16_000)
                    {
                        seen.Append(t);
                    }
                    var all = seen.ToString();
                    if (all.Contains("REMOTE HOST IDENTIFICATION HAS CHANGED") && Interlocked.Exchange(ref alerted, 1) == 0)
                    {
                        Dispatcher.BeginInvoke(new Action(() => ConnFiles.Alert(e.Name)));
                    }
                    if (tab.Files != null && seen.Length > 120 && alerted == 0 && Interlocked.Exchange(ref started, 1) == 0)
                    {
                        Dispatcher.BeginInvoke(new Action(async () =>
                        {
                            await Task.Delay(1200);
                            if (tab.Alive)
                            {
                                await tab.Files.Start();
                            }
                        }));
                    }
                }
            };
        }

        private async Task<IRemoteFs> SftpFor(ConnEntry e, ConnTab tab)
        {
            var plan = await SshLaunch.Prepare(e, Lookup, SshMode.Files);
            // Ce que l'utilisateur vient de taper pour le terminal de l'onglet sert aussi à l'arborescence : une seule question.
            plan.Ask.Inherit(tab?.Plan?.Ask);
            var fs = new SftpFs(e.Name, SshLaunch.HiddenInfo(plan, true));
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(2));
                await fs.Open(cts.Token);
            }
            catch
            {
                fs.Dispose();
                plan.Dispose();
                throw;
            }
            if (tab != null)
            {
                tab.FilesPlan?.Dispose();
                tab.FilesPlan = plan;
            }
            else
            {
                plan.Dispose();
            }
            return fs;
        }

        private void OpenFiles(ConnEntry e)
        {
            ConnTab tab = null;
            ConnFiles files = null;
            files = new ConnFiles(async () =>
            {
                switch (e.Kind)
                {
                    case ConnKind.Sftp: return await SftpFor(e, tab);
                    case ConnKind.Ftp: return new FtpFs(e);
                    case ConnKind.S3: return new S3Fs(e);
                    default: return new LocalFs(e.Opt(ConnKeys.Path));
                }
            });
            tab = AddTab(e, files);
            tab.Files = files;
            _ = files.Start();
        }

        private async Task OpenExternal(ConnEntry e)
        {
            string host = e.Host;
            var port = e.Port;
            if (e.Kind == ConnKind.Browser && Uri.TryCreate(e.Opt("url"), UriKind.Absolute, out var url))
            {
                host = url.Host.Trim('[', ']');
                port = url.Port;
            }

            ConnTab tab = null;
            if (Guid.TryParse(e.Opt(ConnKeys.Tunnel), out var gid))
            {
                var gw = Lookup(gid) ?? throw new ArgumentException("La session de tunnel n'existe plus.");
                tab = await OpenTunnel(e, gw, host, port);
                if (tab == null)
                {
                    return;
                }
                host = "127.0.0.1";
                port = int.Parse(tab.Name.Substring(tab.Name.LastIndexOf(':') + 1));
            }

            string error;
            switch (e.Kind)
            {
                case ConnKind.Rdp:
                    error = await ExternalLaunch.Rdp(e, host, port, tab != null);
                    break;
                case ConnKind.Vnc:
                    error = await ExternalLaunch.Vnc(e, host, port, tab != null);
                    break;
                case ConnKind.Xdmcp:
                    error = await ExternalLaunch.Xdmcp(e);
                    break;
                default:
                    error = await ExternalLaunch.Browser(e, tab != null ? "127.0.0.1:" + port : null);
                    break;
            }
            if (error != null)
            {
                Toast.Show(error, ToastKind.Error);
                return;
            }
            var note = ExternalLaunch.LastNote;
            Toast.Show(e.Name + " : programme lancé." + (note != null ? " " + note : ""), note != null ? ToastKind.Info : ToastKind.Success);
        }

        /// <summary>Tunnel SSH local vers la destination d'un programme externe. L'onglet garde le tunnel ouvert ; le fermer coupe le tunnel.</summary>
        private async Task<ConnTab> OpenTunnel(ConnEntry e, ConnEntry gw, string host, int port)
        {
            var local = SshLaunch.FreePort();
            var plan = await SshLaunch.Prepare(gw, Lookup, SshMode.Tunnel, host, port, local);
            Process p;
            var err = new StringBuilder();
            try
            {
                p = SshLaunch.StartHidden(plan, false);
                p.ErrorDataReceived += (s, a) =>
                {
                    if (a.Data != null)
                    {
                        lock (err)
                        {
                            if (err.Length < 8000)
                            {
                                err.AppendLine(a.Data);
                            }
                        }
                    }
                };
                p.OutputDataReceived += (s, a) => { };
                p.BeginErrorReadLine();
                p.BeginOutputReadLine();
            }
            catch
            {
                plan.Dispose();
                throw;
            }

            Toast.Show("Ouverture du tunnel par « " + gw.Name + " »…", ToastKind.Info);
            var problem = await SshLaunch.WaitTunnel(p, local, () =>
            {
                lock (err)
                {
                    return err.ToString();
                }
            }, CancellationToken.None);
            if (problem != null)
            {
                try
                {
                    if (!p.HasExited)
                    {
                        p.Kill();
                    }
                }
                catch (InvalidOperationException) { }
                p.Dispose();
                plan.Dispose();
                if (err.ToString().Contains("HAS CHANGED"))
                {
                    ConnFiles.Alert(gw.Name);
                }
                Toast.Show(problem, ToastKind.Error);
                return null;
            }

            var card = new StackPanel { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center, MaxWidth = 520 };
            card.Children.Add(new TextBlock { Text = "", Style = Style("T.Icon"), FontSize = 30, Foreground = (Brush)FindResource("B.Good"), HorizontalAlignment = HorizontalAlignment.Center });
            card.Children.Add(Note("Tunnel chiffré ouvert", "T.H2", 10));
            card.Children.Add(Note(ConnCatalog.Info(e.Kind).Title + " passe par « " + gw.Name + " » : le trafic est chiffré jusqu'à cette machine, puis va vers " + host + ":" + port + ". Seul ce poste peut utiliser l'entrée 127.0.0.1:" + local + "."));
            card.Children.Add(Note("Fermez cet onglet pour couper le tunnel.", "T.Label", 8));
            var again = Knob("Relancer le programme", async (s, a) =>
            {
                var error = e.Kind == ConnKind.Rdp ? await ExternalLaunch.Rdp(e, "127.0.0.1", local, true)
                    : e.Kind == ConnKind.Vnc ? await ExternalLaunch.Vnc(e, "127.0.0.1", local, true)
                    : await ExternalLaunch.Browser(e, "127.0.0.1:" + local);
                if (error != null)
                {
                    Toast.Show(error, ToastKind.Error);
                }
            }, "Btn", 12);
            card.Children.Add(again);

            var tab = AddTab(e, card);
            tab.Name = e.Name + " · tunnel :" + local;
            tab.Tunnel = p;
            tab.Plan = plan;
            p.EnableRaisingEvents = true;
            p.Exited += (s, a) => Dispatcher.BeginInvoke(new Action(() =>
            {
                tab.MarkEnded();
                Toast.Show("Tunnel de « " + e.Name + " » fermé" + (SshLaunch.Explain(err.ToString()) is string why ? " : " + why : "."), ToastKind.Warn);
            }));
            return tab;
        }

        // ---------- Onglets ----------

        private void OnTabPicked(object s, SelectionChangedEventArgs e)
        {
            foreach (var t in _tabs)
            {
                t.View.Visibility = t == Tabs.SelectedItem ? Visibility.Visible : Visibility.Collapsed;
            }
            if (Tabs.SelectedItem is ConnTab tab && tab.Term != null)
            {
                Dispatcher.BeginInvoke(new Action(() => tab.Term.Focus()), DispatcherPriority.Input);
            }
        }

        private async void OnCloseTab(object s, RoutedEventArgs e)
        {
            if (!(((FrameworkElement)s).DataContext is ConnTab tab))
            {
                return;
            }
            if (tab.Alive && (tab.Session != null || tab.Tunnel != null) && !await Dlg.Confirm("Fermer « " + tab.Name + " »", "La connexion sera coupée.", "Fermer", Risk.Caution))
            {
                return;
            }
            var index = _tabs.IndexOf(tab);
            tab.Close();
            TabHost.Children.Remove(tab.View);
            _tabs.Remove(tab);
            if (_tabs.Count > 0)
            {
                Tabs.SelectedIndex = Math.Min(index, _tabs.Count - 1);
            }
            UpdatePanes();
            Rebuild();
        }

        // ---------- Questions de ssh (relais askpass) ----------

        private async Task<string> Ask(AskContext ctx, AskKind kind, string prompt)
        {
            await _askGate.WaitAsync();
            try
            {
                if (Nav.CurrentId != "connect")
                {
                    Nav.Go("connect");
                }
                _askKind = kind;
                _ask = new TaskCompletionSource<string>();
                AskPrompt.Text = prompt;
                AskSecret.Clear();
                AskText.Text = "";
                var canRemember = ctx.Entry != null && ConnVault.Data != null && Lookup(ctx.Entry.Id) != null && kind == AskKind.Secret;
                AskRemember.IsChecked = false;
                AskRemember.Visibility = canRemember ? Visibility.Visible : Visibility.Collapsed;
                AskSecret.Visibility = kind == AskKind.Secret ? Visibility.Visible : Visibility.Collapsed;
                AskText.Visibility = kind == AskKind.Text ? Visibility.Visible : Visibility.Collapsed;
                if (kind == AskKind.Confirm)
                {
                    AskTitle.Text = "Machine inconnue : vérifiez son empreinte";
                    AskWhy.Text = "« " + ctx.Title + " » se présente pour la première fois. Comparez l'empreinte ci-dessous avec celle du serveur (sur le serveur : ssh-keygen -lf /etc/ssh/ssh_host_ed25519_key.pub). Si elles diffèrent, quelqu'un peut intercepter la connexion : refusez.";
                    AskYes.Content = "Faire confiance";
                    AskNo.Content = "Refuser";
                }
                else
                {
                    AskTitle.Text = kind == AskKind.Secret ? (prompt.IndexOf("passphrase", StringComparison.OrdinalIgnoreCase) >= 0 ? "Phrase secrète de la clé" : "Mot de passe demandé") : "Question du serveur";
                    AskWhy.Text = "Pour « " + ctx.Title + " ». La réponse va directement à ssh, par un canal réservé à votre compte.";
                    AskYes.Content = "Valider";
                    AskNo.Content = "Annuler";
                }
                AskHost.Visibility = Visibility.Visible;
                await Dispatcher.BeginInvoke(new Action(() => (kind == AskKind.Secret ? (Control)AskSecret : kind == AskKind.Text ? AskText : AskYes).Focus()), DispatcherPriority.Input);
                var answer = await _ask.Task;
                if (answer != null && canRemember && AskRemember.IsChecked == true && Lookup(ctx.Entry.Id) is ConnEntry entry)
                {
                    entry.Secrets[prompt.IndexOf("passphrase", StringComparison.OrdinalIgnoreCase) >= 0 ? ConnKeys.Passphrase : ConnKeys.Password] = answer;
                    Persist();
                }
                if (kind == AskKind.Confirm && answer == "yes")
                {
                    Journal.Note("Empreinte SSH acceptée", ctx.Title, JournalLevel.Info);
                }
                return answer;
            }
            finally
            {
                AskHost.Visibility = Visibility.Collapsed;
                AskSecret.Clear();
                AskText.Text = "";
                _askGate.Release();
            }
        }

        private void OnAskYes(object s, RoutedEventArgs e) =>
            _ask?.TrySetResult(_askKind == AskKind.Confirm ? "yes" : _askKind == AskKind.Secret ? AskSecret.Password : AskText.Text);

        private void OnAskNo(object s, RoutedEventArgs e) => _ask?.TrySetResult(null);

        private void OnAskKey(object s, KeyEventArgs e)
        {
            if (e.Key == Key.Enter)
            {
                OnAskYes(s, e);
            }
            else if (e.Key == Key.Escape)
            {
                OnAskNo(s, e);
            }
        }
    }
}

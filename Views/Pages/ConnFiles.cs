using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Vigie.Core;
using Vigie.Core.Connect;
using static Vigie.Views.Pages.PanelKit;

namespace Vigie.Views.Pages
{
    /// <summary>
    /// Arborescence d'un système de fichiers distant : dossiers dépliés à la demande, transferts un par un, glisser-déposer depuis
    /// l'Explorateur. Ce qui vient du serveur n'est qu'affiché ; un nom local passe toujours par <see cref="RemoteNames.LocalName"/>.
    /// </summary>
    internal sealed class ConnFiles : Grid
    {
        private readonly Func<Task<IRemoteFs>> _connect;
        private IRemoteFs _fs;
        private readonly TreeView _tree = new TreeView { BorderThickness = new Thickness(0) };
        private readonly TextBox _path = new TextBox();
        private readonly TextBlock _status = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(2, 6, 2, 0) };
        private readonly Button _cancel;
        private readonly StackPanel _idle = new StackPanel { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center };
        private CancellationTokenSource _transfer;
        private string _root;
        private bool _busy;

        public bool Connected => _fs != null;

        /// <param name="connect">Ouvre la connexion ; appelé au premier affichage ou au clic sur Se connecter.</param>
        public ConnFiles(Func<Task<IRemoteFs>> connect)
        {
            _connect = connect;
            RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            RowDefinitions.Add(new RowDefinition());
            RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            _status.Style = Style("T.Label");

            var bar = new Grid { Margin = new Thickness(0, 0, 0, 6) };
            bar.ColumnDefinitions.Add(new ColumnDefinition());
            var tools = new StackPanel { Orientation = Orientation.Horizontal };
            tools.Children.Add(Icon("", "Dossier parent", (s, e) => _ = Navigate(_fs?.Parent(_root))));
            tools.Children.Add(Icon("", "Actualiser", (s, e) => _ = Navigate(_root)));
            tools.Children.Add(Icon("", "Nouveau dossier", (s, e) => _ = NewFolder(Selected?.Dir == true ? Selected.Path : _root)));
            tools.Children.Add(Icon("", "Envoyer des fichiers", (s, e) => _ = PickUpload()));
            tools.Children.Add(Icon("", "Télécharger", (s, e) => _ = Download(Selected)));
            tools.Children.Add(Icon("", "Modifier dans l'éditeur", (s, e) => _ = Edit(Selected)));
            bar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            Grid.SetColumn(tools, 1);
            bar.Children.Add(_path);
            bar.Children.Add(tools);
            _path.Margin = new Thickness(0, 0, 6, 0);
            _path.ToolTip = "Chemin : Entrée pour y aller";
            _path.KeyDown += (s, e) =>
            {
                if (e.Key == Key.Enter)
                {
                    _ = Navigate(_path.Text.Trim());
                }
            };
            Children.Add(bar);

            SetRow(_tree, 1);
            _tree.AllowDrop = true;
            _tree.Drop += OnDrop;
            _tree.MouseDoubleClick += OnDouble;
            _tree.ContextMenu = Menu();
            Children.Add(_tree);

            _idle.Children.Add(new TextBlock { Text = "", Style = Style("T.Icon"), FontSize = 28, HorizontalAlignment = HorizontalAlignment.Center });
            _idle.Children.Add(Note("Arborescence non connectée", "T.Body", 8));
            _idle.Children.Add(Knob("Se connecter", (s, e) => _ = Start()));
            SetRow(_idle, 1);
            Children.Add(_idle);

            var foot = new Grid();
            foot.ColumnDefinitions.Add(new ColumnDefinition());
            foot.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            foot.Children.Add(_status);
            _cancel = new Button { Content = "Interrompre", Style = Style("Btn.Ghost"), Visibility = Visibility.Collapsed, Margin = new Thickness(6, 4, 0, 0) };
            _cancel.Click += (s, e) => _transfer?.Cancel();
            Grid.SetColumn(_cancel, 1);
            foot.Children.Add(_cancel);
            SetRow(foot, 2);
            Children.Add(foot);
        }

        private static Button Icon(string glyph, string tip, RoutedEventHandler click)
        {
            var b = new Button { Content = glyph, Style = Style("Btn.Icon"), ToolTip = tip, Margin = new Thickness(2, 0, 0, 0) };
            b.Click += click;
            return b;
        }

        private void Say(string text, bool bad = false)
        {
            _status.Text = text;
            _status.SetResourceReference(TextBlock.ForegroundProperty, bad ? "B.Bad" : "B.Dim");
        }

        public async Task Start()
        {
            if (_fs != null || _busy)
            {
                return;
            }
            _busy = true;
            _idle.Visibility = Visibility.Collapsed;
            Say("Connexion…");
            try
            {
                _fs = await _connect();
                await Navigate(await _fs.Home());
            }
            catch (Exception ex) when (ex is IOException || ex is ArgumentException || ex is UnauthorizedAccessException || ex is InvalidOperationException || ex is System.ComponentModel.Win32Exception || ex is OperationCanceledException)
            {
                _fs?.Dispose();
                _fs = null;
                _idle.Visibility = Visibility.Visible;
                Say(SshLaunch.Explain(ex.Message) ?? ex.Message, true);
                if (ex.Message.Contains("HAS CHANGED"))
                {
                    Alert(ex.Message);
                }
            }
            finally
            {
                _busy = false;
            }
        }

        /// <summary>Empreinte changée : la plus grave des alertes, tracée et montrée même si l'onglet n'est pas au premier plan.</summary>
        internal static void Alert(string detail)
        {
            Journal.Note("ALERTE : empreinte SSH changée", detail, JournalLevel.Error);
            Toast.Show("ALERTE : l'empreinte du serveur a changé. Connexion refusée : vérifiez auprès de son administrateur avant toute chose.", ToastKind.Error);
        }

        private RemoteItem Selected => (_tree.SelectedItem as TreeViewItem)?.Tag as RemoteItem;

        private async Task Navigate(string path)
        {
            if (_fs == null || string.IsNullOrEmpty(path))
            {
                return;
            }
            Say("Lecture de " + path + "…");
            try
            {
                var items = await _fs.List(path);
                _root = path;
                _path.Text = path;
                _tree.Items.Clear();
                foreach (var i in Sorted(items))
                {
                    _tree.Items.Add(Node(i));
                }
                Say(items.Count == 0 ? "Dossier vide." : items.Count + " éléments");
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is ArgumentException || ex is InvalidOperationException)
            {
                Say(ex.Message, true);
            }
        }

        private static IEnumerable<RemoteItem> Sorted(IEnumerable<RemoteItem> items) =>
            items.OrderByDescending(i => i.Dir).ThenBy(i => i.Name, StringComparer.OrdinalIgnoreCase);

        private TreeViewItem Node(RemoteItem item)
        {
            var head = new StackPanel { Orientation = Orientation.Horizontal };
            head.Children.Add(new TextBlock { Text = item.Glyph, Style = Style("T.Icon"), FontSize = 13, Margin = new Thickness(0, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center });
            head.Children.Add(new TextBlock { Text = item.Name, Style = Style("T.Body"), VerticalAlignment = VerticalAlignment.Center });
            if (!item.Dir)
            {
                head.Children.Add(new TextBlock { Text = item.SizeText, Style = Style("T.Label"), Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center });
            }
            var node = new TreeViewItem { Header = head, Tag = item, ToolTip = item.Path + (item.Perms != null ? "\n" + item.Perms : "") + (item.Modified != null ? "\n" + item.ModifiedText : "") };
            if (item.Dir)
            {
                node.Items.Add(new TreeViewItem { Header = "…" });
                node.Expanded += OnExpand;
                node.AllowDrop = true;
            }
            return node;
        }

        private async void OnExpand(object sender, RoutedEventArgs e)
        {
            var node = (TreeViewItem)sender;
            e.Handled = true;
            if (!(node.Tag is RemoteItem item) || node.Items.Count != 1 || ((TreeViewItem)node.Items[0]).Tag != null)
            {
                return;
            }
            try
            {
                var items = await _fs.List(item.Path);
                node.Items.Clear();
                foreach (var i in Sorted(items))
                {
                    node.Items.Add(Node(i));
                }
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is InvalidOperationException)
            {
                node.Items.Clear();
                Say(ex.Message, true);
            }
        }

        private void OnDouble(object sender, MouseButtonEventArgs e)
        {
            var item = Selected;
            if (item == null || item.Dir)
            {
                return;
            }
            e.Handled = true;
            // Un texte s'ouvre dans l'éditeur, le reste se télécharge : le menu offre les deux dans tous les cas.
            if (Syntax.LooksText(item.Name) && item.Size <= RemoteEditor.MaxSize)
            {
                _ = Edit(item);
            }
            else
            {
                _ = Download(item);
            }
        }

        private ContextMenu Menu()
        {
            var m = new ContextMenu();
            MenuItem I(string text, Action<RemoteItem> act)
            {
                var mi = new MenuItem { Header = text };
                mi.Click += (s, e) =>
                {
                    if (Selected is RemoteItem it)
                    {
                        act(it);
                    }
                };
                m.Items.Add(mi);
                return mi;
            }
            I("Modifier", it => _ = Edit(it)).InputGestureText = "Double-clic";
            I("Télécharger", it => _ = Download(it));
            I("Ouvrir ce dossier ici", it => _ = Navigate(it.Dir ? it.Path : _fs.Parent(it.Path)));
            I("Renommer…", it => _ = Rename(it));
            I("Nouveau dossier…", it => _ = NewFolder(it.Dir ? it.Path : _fs.Parent(it.Path)));
            I("Copier le chemin", it =>
            {
                try
                {
                    Clipboard.SetText(it.Path);
                }
                catch (System.Runtime.InteropServices.COMException) { }
            });
            m.Items.Add(new Separator());
            I("Supprimer…", it => _ = Delete(it));
            return m;
        }

        // ---------- Gestes ----------

        private async Task Edit(RemoteItem item)
        {
            if (_fs == null || item == null)
            {
                return;
            }
            if (item.Dir)
            {
                Say("Choisissez un fichier à modifier.", true);
                return;
            }
            Say("Ouverture de " + item.Name + "…");
            var error = await RemoteEditor.Edit(_fs, item);
            if (error != null)
            {
                Say(error, true);
            }
            else
            {
                Say(item.Name + " ouvert dans l'éditeur.");
            }
        }

        private async Task Download(RemoteItem item)
        {
            if (_fs == null || item == null || item.Dir)
            {
                if (item?.Dir == true)
                {
                    Say("Seuls les fichiers se téléchargent un par un.", true);
                }
                return;
            }
            var dlg = new Microsoft.Win32.SaveFileDialog
            {
                FileName = RemoteNames.LocalName(item.Name),
                InitialDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads"),
                OverwritePrompt = true,
                // Le nom vient du serveur : pas d'extension ajoutée ni ôtée sans le montrer.
                AddExtension = false,
            };
            if (dlg.ShowDialog(Window.GetWindow(this)) != true)
            {
                return;
            }
            await Transfer("Téléchargement de " + item.Name, item.Size, (p, ct) => _fs.Download(item, dlg.FileName, p, ct));
        }

        private async Task PickUpload()
        {
            if (_fs == null || _root == null)
            {
                return;
            }
            var dlg = new Microsoft.Win32.OpenFileDialog { Multiselect = true };
            if (dlg.ShowDialog(Window.GetWindow(this)) != true)
            {
                return;
            }
            await Upload(dlg.FileNames, Selected?.Dir == true ? Selected.Path : _root);
        }

        private async void OnDrop(object sender, DragEventArgs e)
        {
            if (_fs == null || !e.Data.GetDataPresent(DataFormats.FileDrop))
            {
                return;
            }
            var files = ((string[])e.Data.GetData(DataFormats.FileDrop)).Where(File.Exists).ToArray();
            var target = (e.OriginalSource as DependencyObject)?.ParentOf<TreeViewItem>()?.Tag as RemoteItem;
            var dir = target == null ? _root : target.Dir ? target.Path : _fs.Parent(target.Path);
            e.Handled = true;
            if (files.Length == 0)
            {
                Say("Seuls les fichiers s'envoient, pas les dossiers.", true);
                return;
            }
            if (!await Dlg.Confirm("Envoyer " + files.Length + " fichier(s)", "Vers " + dir + " sur " + _fs.Title + ". Un fichier du même nom sera remplacé.", "Envoyer", Risk.Caution))
            {
                return;
            }
            await Upload(files, dir);
        }

        private async Task Upload(IEnumerable<string> files, string dir)
        {
            foreach (var f in files)
            {
                var len = new FileInfo(f).Length;
                if (!await Transfer("Envoi de " + Path.GetFileName(f), len, async (p, ct) => { await _fs.Upload(f, dir, p, ct); }))
                {
                    break;
                }
            }
            await Navigate(_root);
        }

        private async Task<bool> Transfer(string title, long total, Func<IProgress<long>, CancellationToken, Task> run)
        {
            if (_transfer != null)
            {
                Say("Un transfert est déjà en cours.", true);
                return false;
            }
            _transfer = new CancellationTokenSource();
            _cancel.Visibility = Visibility.Visible;
            var progress = new Progress<long>(done => Say(title + " : " + Fmt.Size(done) + (total > 0 ? " sur " + Fmt.Size(total) : "")));
            Say(title + "…");
            try
            {
                await run(progress, _transfer.Token);
                Say(title + " : terminé.");
                Journal.Note(title, _fs.Title, JournalLevel.Success);
                return true;
            }
            catch (OperationCanceledException)
            {
                Say(title + " : interrompu.", true);
                return false;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is ArgumentException || ex is InvalidOperationException)
            {
                Say(title + " : " + ex.Message, true);
                return false;
            }
            finally
            {
                _transfer.Dispose();
                _transfer = null;
                _cancel.Visibility = Visibility.Collapsed;
            }
        }

        private async Task NewFolder(string parent)
        {
            if (_fs == null || parent == null)
            {
                return;
            }
            var name = await Dlg.Prompt("Nouveau dossier", "Nom du dossier dans " + parent, "");
            if (string.IsNullOrWhiteSpace(name))
            {
                return;
            }
            try
            {
                await _fs.MakeDir(parent, name.Trim());
                await Navigate(_root);
            }
            catch (Exception ex) when (ex is IOException || ex is ArgumentException || ex is UnauthorizedAccessException)
            {
                Say(ex.Message, true);
            }
        }

        private async Task Rename(RemoteItem item)
        {
            var name = await Dlg.Prompt("Renommer", "Nouveau nom", item.Name);
            if (string.IsNullOrWhiteSpace(name) || name.Trim() == item.Name)
            {
                return;
            }
            try
            {
                await _fs.Rename(item, name.Trim());
                await Navigate(_root);
            }
            catch (Exception ex) when (ex is IOException || ex is ArgumentException || ex is UnauthorizedAccessException)
            {
                Say(ex.Message, true);
            }
        }

        private async Task Delete(RemoteItem item)
        {
            if (!await Dlg.Confirm("Supprimer " + item.Name, (item.Dir ? "Dossier vide seulement. " : "") + item.Path + " sur " + _fs.Title + " sera supprimé définitivement.", "Supprimer", Risk.Danger))
            {
                return;
            }
            try
            {
                await _fs.Delete(item);
                Journal.Note("Suppression distante", _fs.Title + " : " + item.Path, JournalLevel.Success);
                await Navigate(_root);
            }
            catch (Exception ex) when (ex is IOException || ex is ArgumentException || ex is UnauthorizedAccessException)
            {
                Say(ex.Message, true);
            }
        }

        public void Close()
        {
            _transfer?.Cancel();
            _fs?.Dispose();
            _fs = null;
        }
    }

    internal static class TreeHelpers
    {
        public static T ParentOf<T>(this DependencyObject d) where T : DependencyObject
        {
            while (d != null && !(d is T))
            {
                d = d is System.Windows.Media.Visual || d is System.Windows.Media.Media3D.Visual3D ? System.Windows.Media.VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d);
            }
            return d as T;
        }
    }
}

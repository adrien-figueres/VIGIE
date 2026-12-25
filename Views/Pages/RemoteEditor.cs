using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Vigie.Core;
using Vigie.Core.Connect;
using Vigie.Visual;
using static Vigie.Views.Pages.PanelKit;

namespace Vigie.Views.Pages
{
    /// <summary>
    /// Modification d'un fichier distant : téléchargé dans un dossier réservé au compte, ouvert dans un éditeur coloré,
    /// renvoyé à l'enregistrement par la même session SFTP. Le fichier est réécrit sur place (troncature) :
    /// ses droits et son propriétaire restent ceux du serveur. Le contenu reçu n'est qu'affiché, jamais exécuté.
    /// </summary>
    internal sealed class RemoteEditor : Window
    {
        public const long MaxSize = 4 * 1024 * 1024;
        private static readonly Dictionary<string, RemoteEditor> Open = new Dictionary<string, RemoteEditor>();

        private readonly IRemoteFs _fs;
        private RemoteItem _item;
        private readonly string _key, _scratch, _dir;
        private readonly CodeEditor _ed = new CodeEditor();
        private readonly ComboBox _lang = new ComboBox { ItemsSource = Syntax.All, MinWidth = 190, Margin = new Thickness(8, 0, 0, 0), ToolTip = "Coloration" };
        private readonly TextBox _find = new TextBox { Width = 200, ToolTip = "Rechercher : Entrée pour le suivant, Maj+Entrée pour le précédent" };
        private readonly TextBlock _where = new TextBlock(), _info = new TextBlock(), _say = new TextBlock { TextTrimming = TextTrimming.CharacterEllipsis };
        private readonly Button _save;
        private Encoding _encoding;
        private bool _bom, _crlf, _dirty, _saving, _closing;
        private string _saved = "";

        private RemoteEditor(IRemoteFs fs, RemoteItem item, string key, string scratch, string text, Encoding enc, bool bom, bool crlf)
        {
            _fs = fs;
            _item = item;
            _key = key;
            _scratch = scratch;
            _dir = fs.Parent(item.Path);
            _encoding = enc;
            _bom = bom;
            _crlf = crlf;

            Title = item.Name + " · " + fs.Title + " · Vigie";
            Width = 1000;
            Height = 720;
            MinWidth = 520;
            MinHeight = 320;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            var owner = Application.Current?.MainWindow;
            if (owner != null && owner.IsVisible)
            {
                Icon = owner.Icon;
                Left = owner.Left + 60;
                Top = owner.Top + 60;
                WindowStartupLocation = WindowStartupLocation.Manual;
            }
            SetResourceReference(BackgroundProperty, "B.Bg");
            SetResourceReference(ForegroundProperty, "B.Text");

            var root = new Grid();
            root.SetResourceReference(Panel.BackgroundProperty, "B.Bg");
            var body = new Grid { Margin = new Thickness(12) };
            root.Children.Add(body);
            body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            body.RowDefinitions.Add(new RowDefinition());
            body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            // La recherche est posée en premier : c'est le chemin, en dernier, qui se raccourcit quand la fenêtre est étroite.
            var bar = new DockPanel { Margin = new Thickness(0, 0, 0, 8), LastChildFill = true };
            DockPanel.SetDock(_find, Dock.Right);
            bar.Children.Add(_find);
            var glass = new TextBlock { Text = "", Style = Style("T.Icon"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0) };
            DockPanel.SetDock(glass, Dock.Right);
            bar.Children.Add(glass);
            _save = new Button { Content = "Enregistrer", Style = Style("Btn.Primary"), ToolTip = "Ctrl+S : renvoie le fichier sur le serveur", Margin = new Thickness(0) };
            _save.Click += (s, e) => _ = Save();
            var reload = new Button { Content = "Recharger", Style = Style("Btn.Ghost"), Margin = new Thickness(8, 0, 0, 0), ToolTip = "Relire la version du serveur" };
            reload.Click += (s, e) => _ = Reload();
            DockPanel.SetDock(_save, Dock.Left);
            DockPanel.SetDock(reload, Dock.Left);
            DockPanel.SetDock(_lang, Dock.Left);
            bar.Children.Add(_save);
            bar.Children.Add(reload);
            bar.Children.Add(_lang);
            var path = new TextBlock { Text = item.Path, Style = Style("T.Label"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 12, 0), TextTrimming = TextTrimming.CharacterEllipsis, ToolTip = item.Path };
            bar.Children.Add(path);
            body.Children.Add(bar);

            var frame = new Border { CornerRadius = new CornerRadius(6), BorderThickness = new Thickness(1), Child = _ed, ClipToBounds = true };
            frame.SetResourceReference(Border.BorderBrushProperty, "B.Stroke");
            frame.SetResourceReference(Border.BackgroundProperty, "B.Input");
            Grid.SetRow(frame, 1);
            body.Children.Add(frame);

            var foot = new DockPanel { Margin = new Thickness(2, 8, 2, 0) };
            foreach (var t in new[] { _where, _info, _say })
            {
                t.Style = Style("T.Label");
                t.VerticalAlignment = VerticalAlignment.Center;
            }
            _info.Margin = new Thickness(16, 0, 16, 0);
            DockPanel.SetDock(_where, Dock.Left);
            DockPanel.SetDock(_info, Dock.Left);
            foot.Children.Add(_where);
            foot.Children.Add(_info);
            foot.Children.Add(_say);
            Grid.SetRow(foot, 2);
            body.Children.Add(foot);
            Content = root;

            var lang = Syntax.Detect(item.Name, text.Split('\n').FirstOrDefault());
            _ed.Lang = lang;
            _ed.IndentUnit = IndentOf(text, lang);
            _ed.Text = text;
            _saved = text;
            _lang.SelectedItem = lang;
            _lang.SelectionChanged += (s, e) =>
            {
                if (_lang.SelectedItem is SyntaxLang l)
                {
                    _ed.Lang = l;
                    _ed.IndentUnit = IndentOf(_ed.Text, l);
                    ShowInfo();
                }
            };
            _ed.Box.TextChanged += (s, e) => SetDirty(_ed.Text != _saved);
            _ed.CaretMoved += ShowCaret;
            _find.KeyDown += (s, e) =>
            {
                if (e.Key == Key.Enter)
                {
                    FindNext(Keyboard.Modifiers.HasFlag(ModifierKeys.Shift));
                    e.Handled = true;
                }
                else if (e.Key == Key.Escape)
                {
                    _ed.Box.Focus();
                    e.Handled = true;
                }
            };
            _find.TextChanged += (s, e) =>
            {
                if (_find.Text.Length > 0)
                {
                    _ = _ed.Find(_find.Text) ? Say(_ed.Count(_find.Text) + " occurrence(s)") : Say("Introuvable", true);
                }
            };
            PreviewKeyDown += OnKeys;
            Closing += OnClosing;
            Closed += (s, e) =>
            {
                lock (Open)
                {
                    Open.Remove(_key);
                }
                Scratch.Remove(_scratch);
            };
            Loaded += (s, e) =>
            {
                _ed.Box.Focus();
                ShowCaret();
            };
            ShowCaret();
            ShowInfo();
            Say(item.Link ? "Lien symbolique : l'enregistrement modifie le fichier qu'il désigne." : "Ctrl+S pour enregistrer sur le serveur.");
        }

        // Banc d'essai (ShotMode --editor=) : le dernier éditeur ouvert et son enregistrement.
        internal static RemoteEditor Last { get; private set; }
        internal CodeEditor Editor => _ed;
        internal Task<bool> SaveNow() => Save();

        // ---------- Ouverture ----------

        /// <summary>Ouvre l'éditeur sur un fichier distant, ou ramène au premier plan celui déjà ouvert. Retourne un message d'erreur, ou null.</summary>
        public static async Task<string> Edit(IRemoteFs fs, RemoteItem item)
        {
            if (fs == null || item == null || item.Dir)
            {
                return "Seul un fichier se modifie.";
            }
            var key = fs.Title + "\n" + item.Path;
            lock (Open)
            {
                if (Open.TryGetValue(key, out var existing))
                {
                    if (existing.WindowState == WindowState.Minimized)
                    {
                        existing.WindowState = WindowState.Normal;
                    }
                    existing.Activate();
                    return null;
                }
            }
            if (item.Size > MaxSize)
            {
                return "Fichier trop lourd pour l'éditeur (" + Fmt.Size(item.Size) + ", " + Fmt.Size(MaxSize) + " au plus) : téléchargez-le.";
            }
            if (RemoteNames.LocalName(item.Name) != item.Name)
            {
                return "Ce nom de fichier n'est pas utilisable sous Windows : téléchargez-le sous un autre nom.";
            }

            var scratch = Scratch.Create();
            var local = Path.Combine(scratch, item.Name);
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(2));
                await fs.Download(item, local, null, cts.Token);
                var bytes = File.ReadAllBytes(local);
                if (bytes.Length > MaxSize)
                {
                    throw new IOException("Fichier trop lourd pour l'éditeur.");
                }
                if (IsBinary(bytes))
                {
                    throw new IOException("Fichier binaire : il ne s'ouvre pas dans l'éditeur de texte. Téléchargez-le.");
                }
                var (text, enc, bom) = Decode(bytes);
                var crlf = CountCrlf(text);
                text = text.Replace("\r\n", "\n").Replace('\r', '\n');
                var w = new RemoteEditor(fs, item, key, scratch, text, enc, bom, crlf);
                lock (Open)
                {
                    Open[key] = w;
                }
                Last = w;
                w.Show();
                Journal.Note("Ouverture de " + item.Name + " dans l'éditeur", fs.Title + " : " + item.Path);
                return null;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is InvalidOperationException || ex is ArgumentException || ex is OperationCanceledException)
            {
                Scratch.Remove(scratch);
                return ex is OperationCanceledException ? "Lecture interrompue : délai dépassé." : ex.Message;
            }
        }

        internal static bool IsBinary(byte[] b)
        {
            // UTF-16 annoncé par sa marque : des octets nuls sont alors normaux.
            if (b.Length >= 2 && ((b[0] == 0xFF && b[1] == 0xFE) || (b[0] == 0xFE && b[1] == 0xFF)))
            {
                return false;
            }
            var n = Math.Min(b.Length, 16000);
            for (var i = 0; i < n; i++)
            {
                if (b[i] == 0)
                {
                    return true;
                }
            }
            return false;
        }

        internal static (string, Encoding, bool) Decode(byte[] b)
        {
            if (b.Length >= 3 && b[0] == 0xEF && b[1] == 0xBB && b[2] == 0xBF)
            {
                return (new UTF8Encoding(false).GetString(b, 3, b.Length - 3), new UTF8Encoding(false), true);
            }
            if (b.Length >= 2 && b[0] == 0xFF && b[1] == 0xFE)
            {
                return (Encoding.Unicode.GetString(b, 2, b.Length - 2), new UnicodeEncoding(false, false), true);
            }
            if (b.Length >= 2 && b[0] == 0xFE && b[1] == 0xFF)
            {
                return (Encoding.BigEndianUnicode.GetString(b, 2, b.Length - 2), new UnicodeEncoding(true, false), true);
            }
            try
            {
                return (new UTF8Encoding(false, true).GetString(b), new UTF8Encoding(false), false);
            }
            catch (DecoderFallbackException)
            {
                // Pas de l'UTF-8 : Latin-1 relit et réécrit chaque octet à l'identique.
                var latin = Encoding.GetEncoding(28591);
                return (latin.GetString(b), latin, false);
            }
        }

        internal static bool CountCrlf(string text)
        {
            int crlf = 0, lf = 0;
            for (var i = 0; i < text.Length; i++)
            {
                if (text[i] != '\n')
                {
                    continue;
                }
                if (i > 0 && text[i - 1] == '\r')
                {
                    crlf++;
                }
                else
                {
                    lf++;
                }
            }
            return crlf > lf;
        }

        /// <summary>Indentation du fichier s'il en a une, sinon celle d'usage pour le langage.</summary>
        internal static string IndentOf(string text, SyntaxLang lang)
        {
            var lines = text.Split('\n').Take(2000).ToList();
            var tabs = lines.Count(x => x.StartsWith("\t", StringComparison.Ordinal));
            var spaces = lines.Count(x => x.StartsWith("  ", StringComparison.Ordinal));
            if (lang.Indent == null || (tabs > 0 && tabs >= spaces))
            {
                return "\t";
            }
            var widths = lines.Select(x => x.Length - x.TrimStart(' ').Length).Where(n => n > 0 && n <= 16).ToList();
            if (widths.Count == 0)
            {
                return lang.Indent;
            }
            var unit = widths.Aggregate(Gcd);
            return unit >= 2 && unit <= 8 ? new string(' ', unit) : lang.Indent;
        }

        private static int Gcd(int a, int b) => b == 0 ? a : Gcd(b, a % b);

        // ---------- État ----------

        private void SetDirty(bool dirty)
        {
            if (_dirty == dirty)
            {
                return;
            }
            _dirty = dirty;
            Title = (dirty ? "● " : "") + _item.Name + " · " + _fs.Title + " · Vigie";
        }

        private void ShowCaret() => _where.Text = "Ligne " + (_ed.CaretLine + 1) + ", colonne " + (_ed.CaretColumn + 1);

        private void ShowInfo()
        {
            var enc = _encoding is UTF8Encoding ? "UTF-8" : _encoding is UnicodeEncoding ? "UTF-16" : "Latin-1";
            var indent = _ed.IndentUnit == "\t" ? "Tabulations" : _ed.IndentUnit.Length + " espaces";
            _info.Text = enc + (_bom ? " avec BOM" : "") + " · " + (_crlf ? "CRLF" : "LF") + " · " + indent;
        }

        private bool Say(string text, bool bad = false)
        {
            _say.Text = text;
            _say.SetResourceReference(TextBlock.ForegroundProperty, bad ? "B.Bad" : "B.Dim");
            return !bad;
        }

        private void FindNext(bool back)
        {
            if (!_ed.Find(_find.Text, back))
            {
                Say("Introuvable : " + _find.Text, true);
            }
        }

        private void OnKeys(object sender, KeyEventArgs e)
        {
            var ctrl = Keyboard.Modifiers.HasFlag(ModifierKeys.Control);
            if (ctrl && e.Key == Key.S)
            {
                e.Handled = true;
                _ = Save();
            }
            else if (ctrl && e.Key == Key.F)
            {
                e.Handled = true;
                _find.Text = _ed.Box.SelectedText.IndexOf('\n') < 0 && _ed.Box.SelectionLength > 0 ? _ed.Box.SelectedText : _find.Text;
                _find.Focus();
                _find.SelectAll();
            }
            else if (e.Key == Key.F3)
            {
                e.Handled = true;
                FindNext(Keyboard.Modifiers.HasFlag(ModifierKeys.Shift));
            }
            else if (ctrl && e.Key == Key.G)
            {
                e.Handled = true;
                GoTo();
            }
        }

        private void GoTo()
        {
            var answer = Ask.Line(this, _ed.CaretLine + 1);
            if (answer > 0)
            {
                _ed.GoToLine(answer);
            }
        }

        // ---------- Enregistrement ----------

        private async Task<bool> Save()
        {
            if (_saving)
            {
                return false;
            }
            var text = _ed.Text.Replace("\r\n", "\n").Replace('\r', '\n');
            var problem = Check(text);
            if (problem != null && !Confirm("Enregistrer malgré tout ?", problem))
            {
                return false;
            }

            _saving = true;
            _save.IsEnabled = false;
            Say("Enregistrement…");
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(2));
                // Modifié ailleurs depuis l'ouverture (autre éditeur, script, paquet) : on ne l'écrase pas sans le dire.
                var now = (await _fs.List(_dir, cts.Token)).FirstOrDefault(i => i.Name == _item.Name);
                if (now != null && ((now.Modified.HasValue && _item.Modified.HasValue && now.Modified != _item.Modified) || now.Size != _item.Size)
                    && !Confirm("Fichier modifié sur le serveur", _item.Path + " a changé depuis son ouverture (" + now.ModifiedText + ", " + Fmt.Size(now.Size) + ").\n\nL'écraser avec votre version ?"))
                {
                    Say("Enregistrement annulé.", true);
                    return false;
                }

                var body = _crlf ? text.Replace("\n", "\r\n") : text;
                var bytes = _encoding.GetBytes(body);
                if (_bom)
                {
                    bytes = Bom(_encoding).Concat(bytes).ToArray();
                }
                if (_encoding.CodePage == 28591 && _encoding.GetString(bytes) != body)
                {
                    if (!Confirm("Caractères hors Latin-1", "Le fichier n'est pas en UTF-8 : certains caractères saisis deviendront « ? ». Enregistrer en UTF-8 à la place ?"))
                    {
                        return false;
                    }
                    _encoding = new UTF8Encoding(false);
                    bytes = _encoding.GetBytes(body);
                    ShowInfo();
                }
                var local = Path.Combine(_scratch, _item.Name);
                File.WriteAllBytes(local, bytes);
                await _fs.Upload(local, _dir, null, cts.Token);
                _item = (await _fs.List(_dir, cts.Token)).FirstOrDefault(i => i.Name == _item.Name) ?? _item;
                _saved = _ed.Text;
                SetDirty(false);
                Say("Enregistré sur le serveur à " + DateTime.Now.ToString("HH:mm:ss") + ".");
                Journal.Note("Modification de " + _item.Name, _fs.Title + " : " + _item.Path + " (" + Fmt.Size(bytes.Length) + ")", JournalLevel.Success);
                return true;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is InvalidOperationException || ex is ArgumentException || ex is OperationCanceledException || ex is ObjectDisposedException)
            {
                Say("Échec de l'enregistrement : " + (ex is OperationCanceledException ? "délai dépassé." : ex.Message), true);
                return false;
            }
            finally
            {
                _saving = false;
                _save.IsEnabled = true;
            }
        }

        private static byte[] Bom(Encoding e) => e is UTF8Encoding ? new byte[] { 0xEF, 0xBB, 0xBF } : e is UnicodeEncoding u && u.CodePage == 1201 ? new byte[] { 0xFE, 0xFF } : new byte[] { 0xFF, 0xFE };

        /// <summary>Contrôles avant envoi : un fichier de configuration cassé peut couper un service, ou la session elle-même.</summary>
        private string Check(string text)
        {
            var lang = _ed.Lang;
            if (lang == Syntax.Yaml)
            {
                var lines = text.Split('\n');
                for (var i = 0; i < lines.Length; i++)
                {
                    var lead = lines[i].Length - lines[i].TrimStart(' ', '\t').Length;
                    if (lines[i].Substring(0, lead).IndexOf('\t') >= 0)
                    {
                        return "Ligne " + (i + 1) + " : YAML refuse les tabulations dans l'indentation.";
                    }
                }
            }
            if (lang == Syntax.Json && _item.Name.EndsWith(".json", StringComparison.OrdinalIgnoreCase) && text.Trim().Length > 0)
            {
                try
                {
                    new System.Web.Script.Serialization.JavaScriptSerializer { MaxJsonLength = int.MaxValue, RecursionLimit = 512 }.DeserializeObject(text);
                }
                catch (Exception ex) when (ex is ArgumentException || ex is InvalidOperationException)
                {
                    return "JSON invalide : " + ex.Message;
                }
            }
            var name = _item.Name.ToLowerInvariant();
            if (name == "sshd_config" || name == "sudoers" || name == "fstab" || _item.Path.StartsWith("/etc/sudoers.d/", StringComparison.Ordinal))
            {
                return "« " + _item.Name + " » : une erreur peut fermer l'accès à la machine. Gardez ce terminal ouvert et vérifiez ensuite (sshd -t, visudo -c, findmnt --verify).";
            }
            return null;
        }

        private bool Confirm(string title, string text) =>
            MessageBox.Show(this, text, title, MessageBoxButton.OKCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel) == MessageBoxResult.OK;

        private async Task Reload()
        {
            if (_dirty && !Confirm("Recharger", "Vos modifications non enregistrées seront perdues."))
            {
                return;
            }
            Say("Lecture…");
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(2));
                _item = (await _fs.List(_dir, cts.Token)).FirstOrDefault(i => i.Name == _item.Name) ?? _item;
                if (_item.Size > MaxSize)
                {
                    Say("Fichier devenu trop lourd pour l'éditeur.", true);
                    return;
                }
                var local = Path.Combine(_scratch, _item.Name);
                await _fs.Download(_item, local, null, cts.Token);
                var bytes = File.ReadAllBytes(local);
                if (IsBinary(bytes))
                {
                    Say("Le fichier est devenu binaire.", true);
                    return;
                }
                var (text, enc, bom) = Decode(bytes);
                _encoding = enc;
                _bom = bom;
                _crlf = CountCrlf(text);
                text = text.Replace("\r\n", "\n").Replace('\r', '\n');
                _saved = text;
                _ed.Text = text;
                SetDirty(false);
                ShowInfo();
                Say("Version du serveur rechargée.");
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is InvalidOperationException || ex is OperationCanceledException || ex is ObjectDisposedException)
            {
                Say(ex is OperationCanceledException ? "Délai dépassé." : ex.Message, true);
            }
        }

        private async void OnClosing(object sender, System.ComponentModel.CancelEventArgs e)
        {
            if (!_dirty || _closing)
            {
                return;
            }
            e.Cancel = true;
            var r = MessageBox.Show(this, "Enregistrer les modifications de « " + _item.Name + " » sur le serveur ?", "Fermer l'éditeur", MessageBoxButton.YesNoCancel, MessageBoxImage.Question, MessageBoxResult.Yes);
            if (r == MessageBoxResult.Cancel)
            {
                return;
            }
            if (r == MessageBoxResult.Yes && !await Save())
            {
                return;
            }
            _closing = true;
            Close();
        }

        /// <summary>Petite fenêtre « Aller à la ligne ».</summary>
        private static class Ask
        {
            public static int Line(Window owner, int current)
            {
                var box = new TextBox { Text = current.ToString(), MinWidth = 160, Margin = new Thickness(0, 6, 0, 10) };
                var ok = new Button { Content = "Aller", Style = Style("Btn.Primary"), IsDefault = true };
                var panel = new StackPanel { Margin = new Thickness(16) };
                panel.Children.Add(new TextBlock { Text = "Numéro de ligne", Style = Style("T.Body") });
                panel.Children.Add(box);
                panel.Children.Add(ok);
                var w = new Window { Title = "Aller à la ligne", Owner = owner, Content = panel, SizeToContent = SizeToContent.WidthAndHeight, ResizeMode = ResizeMode.NoResize, WindowStartupLocation = WindowStartupLocation.CenterOwner, ShowInTaskbar = false };
                w.SetResourceReference(BackgroundProperty, "B.Bg");
                ok.Click += (s, e) => w.DialogResult = true;
                w.Loaded += (s, e) =>
                {
                    box.Focus();
                    box.SelectAll();
                };
                return w.ShowDialog() == true && int.TryParse(box.Text.Trim(), out var n) ? n : 0;
            }
        }
    }

    /// <summary>
    /// Copies de travail de l'éditeur : un dossier par fichier ouvert, lisible du seul compte, effacé à la fermeture
    /// et au lancement suivant si Vigie s'est arrêté brutalement. En mode Fantôme, dans le dossier temporaire du compte.
    /// </summary>
    internal static class Scratch
    {
        private static string Root => Settings.Writable && !Settings.Current.Ghost
            ? Path.Combine(Settings.DataDir, "connexions", "edition")
            : Path.Combine(Path.GetTempPath(), "Vigie-edition");

        public static string Create()
        {
            Directory.CreateDirectory(Root);
            Directory.SetAccessControl(Root, Core.Virt.VmKeys.SealedFolder());
            var dir = Path.Combine(Root, Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            return dir;
        }

        public static void Remove(string dir)
        {
            try
            {
                if (dir == null || !Directory.Exists(dir))
                {
                    return;
                }
                foreach (var f in Directory.GetFiles(dir))
                {
                    SshLaunch.Shred(f);
                }
                Directory.Delete(dir, true);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { }
        }

        public static void CleanLeftovers()
        {
            try
            {
                if (!Directory.Exists(Root))
                {
                    return;
                }
                foreach (var d in Directory.GetDirectories(Root))
                {
                    Remove(d);
                }
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { }
        }
    }
}

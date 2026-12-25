using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using Vigie.Core;
using Vigie.Core.Connect;
using Vigie.Visual;
using static Vigie.Views.Pages.PanelKit;

namespace Vigie.Views.Pages
{
    /// <summary>
    /// Éditeur d'une session, construit d'après <see cref="ConnCatalog"/>. En tête, un bloc « L'essentiel » : compte, hôte, port
    /// et la méthode d'authentification, dont seuls les champs utiles s'affichent. Le reste se range dans des sections repliées.
    /// Travaille sur une copie : rien ne change dans le coffre avant Enregistrer. Un secret déjà mémorisé n'est jamais réaffiché ;
    /// un champ laissé vide le garde.
    /// </summary>
    internal sealed class ConnEditor : Grid
    {
        private const double LabelWidth = 132;
        private const string Essential = "Connexion", AuthGroup = "Authentification";

        private readonly ConnEntry _e;
        private readonly bool _isNew;
        private readonly Func<ConnEntry, bool, Task> _save;
        private readonly Action _cancel;
        private readonly Func<ConnEntry, Task> _delete;
        private readonly StackPanel _body = new StackPanel { Margin = new Thickness(2, 0, 12, 12) };
        private readonly StackPanel _fields = new StackPanel();
        private readonly StackPanel _risks = new StackPanel();
        private readonly Dictionary<string, Func<string>> _readers = new Dictionary<string, Func<string>>();
        private readonly Dictionary<string, PasswordBox> _secrets = new Dictionary<string, PasswordBox>();
        private readonly HashSet<string> _cleared = new HashSet<string>();
        private readonly List<Action> _live = new List<Action>();
        private TextBox _name, _notes, _host, _port, _user;
        private TextBlock _nameHint, _preview, _badgeGlyph, _probeLine;
        private Border _badge;
        private ComboBox _folder;
        private string _icon, _color;

        // Authentification SSH : méthode choisie, origine de la clé, réponse du serveur.
        private readonly Dictionary<string, RadioButton> _methods = new Dictionary<string, RadioButton>();
        private readonly Dictionary<string, FrameworkElement> _methodPanels = new Dictionary<string, FrameworkElement>();
        private string _method, _keySource, _probedFor;
        private bool _methodTouched;
        private FrameworkElement _filePanel, _vaultPanel;
        private TextBlock _vaultLoss;

        public ConnEditor(ConnEntry e, bool isNew, Func<ConnEntry, bool, Task> save, Action cancel, Func<ConnEntry, Task> delete)
        {
            _e = e.Clone();
            _isNew = isNew;
            _save = save;
            _cancel = cancel;
            _delete = delete;
            _icon = e.Icon;
            _color = e.Color;
            RowDefinitions.Add(new RowDefinition());
            RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            Children.Add(new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = _body });
            Build();
        }

        private static IEnumerable<ConnEntry> Entries => ConnVault.Data?.Entries ?? new List<ConnEntry>();
        private static ConnEntry Lookup(Guid id) => Entries.FirstOrDefault(x => x.Id == id);
        private ConnKindInfo Info => ConnCatalog.Info(_e.Kind);
        private bool IsSsh => _e.Kind == ConnKind.Ssh || _e.Kind == ConnKind.Sftp;

        private void Build()
        {
            _body.Children.Add(Header());
            if (_isNew)
            {
                _body.Children.Add(KindStrip());
            }
            _body.Children.Add(_fields);
            Fields();

            var risksHead = new TextBlock { Text = "Sécurité de cette session", Style = Style("T.Label"), Margin = new Thickness(0, 16, 0, 6) };
            _body.Children.Add(risksHead);
            _body.Children.Add(_risks);

            var footer = Footer();
            SetRow(footer, 1);
            Children.Add(footer);
            Refresh();
        }

        // ---------- En-tête : pastille, nom, protocole ----------

        private UIElement Header()
        {
            var g = new Grid();
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            g.ColumnDefinitions.Add(new ColumnDefinition());
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            _badgeGlyph = new TextBlock { Style = Style("T.Icon"), FontSize = 22, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            _badge = new Border { Width = 52, Height = 52, CornerRadius = new CornerRadius(14), BorderThickness = new Thickness(1), Child = _badgeGlyph, Margin = new Thickness(0, 0, 14, 0), VerticalAlignment = VerticalAlignment.Center };
            _badge.SetResourceReference(Border.BackgroundProperty, "B.PanelHi");
            _badge.SetResourceReference(Border.BorderBrushProperty, "B.Stroke");
            g.Children.Add(_badge);

            var names = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            names.Children.Add(new TextBlock { Text = _isNew ? "Nouvelle session" : "Modifier la session", Style = Style("T.Label") });
            _name = new TextBox { Text = _e.Name ?? "", FontSize = 17, Margin = new Thickness(0, 4, 0, 0) };
            _name.TextChanged += (s, a) => Refresh();
            names.Children.Add(Hinted(_name, () => "Nom : " + DefaultName(), out _nameHint));
            SetColumn(names, 1);
            g.Children.Add(names);

            if (!_isNew)
            {
                var chip = new Border { Style = Style("Chip"), Margin = new Thickness(14, 18, 0, 0), Child = new TextBlock { Text = Info.Title, Style = Style("T.Label") } };
                SetColumn(chip, 2);
                g.Children.Add(chip);
            }
            UpdateBadge();
            return g;
        }

        private void UpdateBadge()
        {
            if (_badgeGlyph == null)
            {
                return;
            }
            _badgeGlyph.Text = _icon ?? Info.Glyph;
            _badgeGlyph.SetResourceReference(TextBlock.ForegroundProperty, _color ?? (Info.Encrypted ? "B.Accent" : "B.Warn"));
        }

        /// <summary>Protocoles en pastilles : un clic change le formulaire, ce qui est déjà saisi est gardé.</summary>
        private UIElement KindStrip()
        {
            var wrap = new WrapPanel { Margin = new Thickness(0, 14, 0, 0) };
            var group = "kind" + Guid.NewGuid().ToString("N");
            foreach (var k in ConnCatalog.All)
            {
                var content = new StackPanel { Orientation = Orientation.Horizontal };
                content.Children.Add(new TextBlock { Text = k.Glyph, Style = Style("T.Icon"), FontSize = 12, Margin = new Thickness(0, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center });
                content.Children.Add(new TextBlock { Text = k.Title, VerticalAlignment = VerticalAlignment.Center });
                var rb = new RadioButton { Content = content, GroupName = group, IsChecked = k.Kind == _e.Kind, Margin = new Thickness(0, 0, 4, 4), ToolTip = k.Tagline };
                rb.Checked += (s, a) =>
                {
                    if (k.Kind == _e.Kind)
                    {
                        return;
                    }
                    Collect();
                    _e.Kind = k.Kind;
                    if (!_e.Opts.ContainsKey(ConnKeys.Port) || ConnCatalog.All.Any(x => x.DefaultPort.ToString(CultureInfo.InvariantCulture) == _e.Opt(ConnKeys.Port)))
                    {
                        _e.Opts.Remove(ConnKeys.Port);
                    }
                    _probedFor = null;
                    UpdateBadge();
                    Fields();
                    Refresh();
                };
                rb.Tag = k;
                wrap.Children.Add(rb);
            }
            return wrap;
        }

        // ---------- Formulaire du protocole ----------

        private void Fields()
        {
            _fields.Children.Clear();
            _readers.Clear();
            _secrets.Clear();
            _live.Clear();
            _methods.Clear();
            _methodPanels.Clear();
            _host = _port = _user = null;
            _preview = _probeLine = null;
            _filePanel = _vaultPanel = null;
            var info = Info;
            var visible = info.Fields.Where(f => !(_e.Vm != null && (f.Key == ConnKeys.Host || f.Key == ConnKeys.KeyFile || f.Key == ConnKeys.KeyData))).ToList();

            _fields.Children.Add(Hero(info, visible));

            var groups = visible.Where(f => f.Group != Essential && f.Group != AuthGroup).GroupBy(f => f.Group).ToList();
            var cols = new Grid { Margin = new Thickness(0, 4, 0, 0) };
            cols.ColumnDefinitions.Add(new ColumnDefinition());
            cols.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(12) });
            cols.ColumnDefinitions.Add(new ColumnDefinition());
            var left = new StackPanel();
            var right = new StackPanel();
            SetColumn(right, 2);
            cols.Children.Add(left);
            cols.Children.Add(right);
            var i = 0;
            foreach (var g in groups)
            {
                var body = new StackPanel();
                foreach (var f in g)
                {
                    AddField(body, f);
                }
                var changed = g.Count(f => !f.IsSecret && _e.Opts.TryGetValue(f.Key, out var v) && v != (f.Default ?? ""));
                (i++ % 2 == 0 ? left : right).Children.Add(Section(g.Key, GroupGlyph(g.Key), body, string.Join(" · ", g.Select(f => f.Label)), changed));
            }
            (i++ % 2 == 0 ? left : right).Children.Add(Section("Rangement et apparence", "", Appearance(), "Dossier · Icône · Couleur · Notes", 0));
            _fields.Children.Add(cols);
        }

        private static string GroupGlyph(string group)
        {
            switch (group)
            {
                case "Réseau": return "";
                case "Affichage": return "";
                case "Sécurité": return "";
                case "Partages": return "";
                case "Programme": return "";
                default: return "";
            }
        }

        /// <summary>Le bloc mis en avant : adresse sur une ligne, puis l'authentification. Assez pour se connecter.</summary>
        private Border Hero(ConnKindInfo info, List<ConnField> visible)
        {
            var hero = new Border { Style = Style("Glass"), Padding = new Thickness(18, 14, 18, 16), Margin = new Thickness(0, 14, 0, 0), BorderThickness = new Thickness(1.5) };
            hero.SetResourceReference(Border.BorderBrushProperty, "B.Accent");
            var stack = new StackPanel();
            hero.Child = stack;

            var title = new DockPanel();
            var hint = new TextBlock { Text = "Le reste est facultatif", Style = Style("T.Label"), VerticalAlignment = VerticalAlignment.Center };
            DockPanel.SetDock(hint, Dock.Right);
            title.Children.Add(hint);
            title.Children.Add(new TextBlock { Text = "L'essentiel", Style = Style("T.H2"), FontSize = 16 });
            stack.Children.Add(title);

            var hasHost = info.Fields.Any(f => f.Key == ConnKeys.Host);
            if (hasHost)
            {
                stack.Children.Add(Address(info));
            }
            foreach (var f in visible.Where(f => f.Group == Essential && f.Key != ConnKeys.Host && f.Key != ConnKeys.Port && f.Key != ConnKeys.User))
            {
                AddField(stack, f);
            }

            var auth = visible.Where(f => f.Group == AuthGroup).ToList();
            if (info.Fields.Any(f => f.Key == ConnKeys.Auth))
            {
                stack.Children.Add(SshAuth(auth));
            }
            else if (auth.Count > 0)
            {
                stack.Children.Add(SubHead("Authentification", ""));
                foreach (var f in auth)
                {
                    AddField(stack, f);
                }
            }
            return hero;
        }

        private static UIElement SubHead(string text, string glyph)
        {
            var p = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 16, 0, 2) };
            p.Children.Add(new TextBlock { Text = glyph, Style = Style("T.Icon"), FontSize = 13, Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center });
            p.Children.Add(new TextBlock { Text = text, Style = Style("T.Body"), FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center });
            return p;
        }

        /// <summary>
        /// compte @ hôte : port, comme on l'écrit. Coller « compte@hôte:port » ou une commande « ssh -p 2222 compte@hôte »
        /// dans l'hôte répartit les morceaux.
        /// </summary>
        private UIElement Address(ConnKindInfo info)
        {
            var hasUser = info.Fields.Any(f => f.Key == ConnKeys.User);
            var g = new Grid { Margin = new Thickness(0, 12, 0, 0) };
            void Col(double stars, double fixedWidth = 0) => g.ColumnDefinitions.Add(new ColumnDefinition { Width = fixedWidth > 0 ? new GridLength(fixedWidth) : stars > 0 ? new GridLength(stars, GridUnitType.Star) : GridLength.Auto });
            var col = 0;
            void Put(UIElement el)
            {
                SetColumn(el, col++);
                g.Children.Add(el);
            }
            UIElement Cell(string label, UIElement box)
            {
                var p = new StackPanel();
                p.Children.Add(new TextBlock { Text = label, Style = Style("T.Label"), Margin = new Thickness(2, 0, 0, 4) });
                p.Children.Add(box);
                return p;
            }
            UIElement Sep(string s)
            {
                var t = new TextBlock { Text = s, Style = Style("T.H2"), FontSize = 18, Margin = new Thickness(8, 0, 8, 5), VerticalAlignment = VerticalAlignment.Bottom };
                t.SetResourceReference(TextBlock.ForegroundProperty, "B.Dim");
                return t;
            }

            if (hasUser)
            {
                Col(1);
                Col(0);
                _user = new TextBox { Text = _e.User };
                _readers[ConnKeys.User] = () => _user.Text.Trim();
                Put(Cell("Compte", Hinted(_user, () => IsSsh && _e.Vm == null ? Environment.UserName.ToLowerInvariant() : "", out _)));
                Put(Sep("@"));
            }
            Col(2.2);
            Col(0);
            Col(0, 96);
            if (_e.Vm != null)
            {
                var vm = new Border { Style = Style("Chip"), Padding = new Thickness(10, 7, 10, 7), Child = new TextBlock { Text = "VM de ce poste : adresse relue sur Hyper-V", Style = Style("T.Body"), TextTrimming = TextTrimming.CharacterEllipsis } };
                Put(Cell("Hôte", vm));
            }
            else
            {
                _host = new TextBox { Text = _e.Host };
                _host.LostFocus += (s, a) =>
                {
                    Split();
                    Refresh();
                    _ = AutoProbe();
                };
                _readers[ConnKeys.Host] = () => _host.Text.Trim();
                Put(Cell("Hôte", Hinted(_host, () => "nom ou adresse IP", out _)));
            }
            Put(Sep(":"));
            _port = new TextBox { Text = _e.Opts.TryGetValue(ConnKeys.Port, out var p) ? p : "", HorizontalContentAlignment = HorizontalAlignment.Center };
            _port.LostFocus += (s, a) =>
            {
                Refresh();
                _ = AutoProbe();
            };
            _readers[ConnKeys.Port] = () => _port.Text.Trim();
            Put(Cell("Port", Hinted(_port, () => info.DefaultPort.ToString(CultureInfo.InvariantCulture), out _, center: true)));

            foreach (var box in new[] { _user, _host, _port }.Where(b => b != null))
            {
                box.TextChanged += (s, a) => UpdatePreview();
            }

            var wrap = new StackPanel();
            wrap.Children.Add(g);
            _preview = new TextBlock { Style = Style("T.Mono"), FontSize = 12, Margin = new Thickness(2, 8, 0, 0), TextTrimming = TextTrimming.CharacterEllipsis };
            _preview.SetResourceReference(TextBlock.ForegroundProperty, "B.Dim");
            wrap.Children.Add(_preview);
            UpdatePreview();
            return wrap;
        }

        private void Split()
        {
            if (_host == null)
            {
                return;
            }
            var t = _host.Text.Trim();
            if (t.StartsWith("ssh ", StringComparison.OrdinalIgnoreCase))
            {
                var parts = t.Substring(4).Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries).ToList();
                var at = parts.IndexOf("-p");
                if (at >= 0 && at + 1 < parts.Count && int.TryParse(parts[at + 1], out var pp))
                {
                    _port.Text = pp.ToString(CultureInfo.InvariantCulture);
                    parts.RemoveRange(at, 2);
                }
                t = parts.LastOrDefault(x => !x.StartsWith("-", StringComparison.Ordinal)) ?? "";
            }
            var amp = t.LastIndexOf('@');
            if (amp > 0 && _user != null)
            {
                _user.Text = t.Substring(0, amp);
                t = t.Substring(amp + 1);
            }
            // Un seul « : » : hôte:port. Plusieurs : adresse IPv6, laissée telle quelle sauf entre crochets.
            if (t.StartsWith("[", StringComparison.Ordinal) && t.Contains("]:"))
            {
                var end = t.IndexOf("]:", StringComparison.Ordinal);
                if (int.TryParse(t.Substring(end + 2), out var p6))
                {
                    _port.Text = p6.ToString(CultureInfo.InvariantCulture);
                    t = t.Substring(1, end - 1);
                }
            }
            else if (t.Count(c => c == ':') == 1 && int.TryParse(t.Substring(t.IndexOf(':') + 1), out var port))
            {
                _port.Text = port.ToString(CultureInfo.InvariantCulture);
                t = t.Substring(0, t.IndexOf(':'));
            }
            if (t != _host.Text)
            {
                _host.Text = t;
            }
        }

        private void UpdatePreview()
        {
            // Le nom proposé suit l'adresse.
            if (_nameHint != null)
            {
                _nameHint.Text = "Nom : " + DefaultName();
            }
            if (_preview == null)
            {
                return;
            }
            var host = _e.Vm != null ? "vm" : _host?.Text.Trim() ?? "";
            if (host.Length == 0)
            {
                _preview.Text = "";
                return;
            }
            var user = _user?.Text.Trim() ?? "";
            var portText = _port?.Text.Trim() ?? "";
            var port = portText.Length > 0 ? portText : Info.DefaultPort.ToString(CultureInfo.InvariantCulture);
            var target = (user.Length > 0 ? user + "@" : "") + host;
            _preview.Text = IsSsh
                ? (_e.Kind == ConnKind.Sftp ? "sftp " : "ssh ") + (port != "22" ? "-p " + port + " " : "") + target
                : Info.Title.Split(' ')[0].ToLowerInvariant() + "://" + target + (port != Info.DefaultPort.ToString(CultureInfo.InvariantCulture) ? ":" + port : "");
        }

        // ---------- Authentification SSH ----------

        private UIElement SshAuth(List<ConnField> fields)
        {
            var authField = Info.Fields.First(f => f.Key == ConnKeys.Auth);
            _method = _e.Opt(ConnKeys.Auth, authField.Default);
            _methodTouched = !_isNew || _e.Opts.ContainsKey(ConnKeys.Auth);
            var stack = new StackPanel();

            var head = new DockPanel { Margin = new Thickness(0, 16, 0, 6) };
            if (_e.Vm == null)
            {
                var detect = new Button { Content = "Détecter", Style = Style("Btn.Ghost"), Padding = new Thickness(10, 4, 10, 4), ToolTip = "Demander au serveur quelles méthodes il accepte. Rien n'est envoyé : ni mot de passe, ni clé." };
                detect.Click += async (s, a) => await Probe(true);
                DockPanel.SetDock(detect, Dock.Right);
                head.Children.Add(detect);
            }
            head.Children.Add(SubHead("Authentification", ""));
            ((FrameworkElement)head.Children[head.Children.Count - 1]).Margin = new Thickness(0);
            stack.Children.Add(head);

            var glyphs = new Dictionary<string, string> { ["key"] = "", ["password"] = "", ["agent"] = "", ["interactive"] = "" };
            var row = new WrapPanel();
            var group = "auth" + Guid.NewGuid().ToString("N");
            for (var i = 0; i < authField.Choices.Length; i++)
            {
                var key = authField.Choices[i];
                var content = new StackPanel { Orientation = Orientation.Horizontal };
                content.Children.Add(new TextBlock { Text = glyphs.TryGetValue(key, out var gl) ? gl : "", Style = Style("T.Icon"), FontSize = 12, Margin = new Thickness(0, 0, 7, 0), VerticalAlignment = VerticalAlignment.Center });
                content.Children.Add(new TextBlock { Text = authField.ChoiceLabels[i], VerticalAlignment = VerticalAlignment.Center });
                var rb = new RadioButton { Content = content, GroupName = group, IsChecked = key == _method, Margin = new Thickness(0, 0, 4, 4) };
                rb.Checked += (s, a) =>
                {
                    _methodTouched = true;
                    ShowMethod(key);
                };
                _methods[key] = rb;
                row.Children.Add(rb);
            }
            stack.Children.Add(row);
            _probeLine = new TextBlock { Style = Style("T.Label"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(2, 2, 0, 0), Visibility = Visibility.Collapsed };
            stack.Children.Add(_probeLine);
            _readers[ConnKeys.Auth] = () => _method;

            var byKey = fields.ToDictionary(f => f.Key);
            var panels = new StackPanel { Margin = new Thickness(0, 6, 0, 0) };
            stack.Children.Add(panels);

            // Clé privée : sur le disque, ou gardée dans le coffre.
            var keyPanel = new StackPanel();
            if (_e.Vm != null)
            {
                keyPanel.Children.Add(Note("Clé de la VM, créée et gardée par Vigie : rien à choisir.", "T.Label", 4));
            }
            else
            {
                _keySource = _keySource ?? (_e.Secret(ConnKeys.KeyData) != null ? "vault" : "file");
                var sources = new WrapPanel { Margin = new Thickness(0, 4, 0, 0) };
                var sg = "src" + Guid.NewGuid().ToString("N");
                foreach (var (k, label) in new[] { ("file", "Fichier sur ce poste"), ("vault", "Gardée dans le coffre") })
                {
                    var rb = new RadioButton { Content = label, GroupName = sg, IsChecked = _keySource == k, Margin = new Thickness(0, 0, 4, 0), FontSize = 12 };
                    rb.Checked += (s, a) =>
                    {
                        _keySource = k;
                        ShowSource();
                        Refresh();
                    };
                    sources.Children.Add(rb);
                }
                keyPanel.Children.Add(sources);
                var file = new StackPanel();
                if (byKey.TryGetValue(ConnKeys.KeyFile, out var kf))
                {
                    AddField(file, kf);
                }
                var found = LocalKeys();
                if (found.Count > 0)
                {
                    var chips = new WrapPanel { Margin = new Thickness(LabelWidth, 6, 0, 0) };
                    chips.Children.Add(new TextBlock { Text = "Trouvées :", Style = Style("T.Label"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 4) });
                    foreach (var path in found)
                    {
                        var b = new Button { Content = "~/.ssh/" + Path.GetFileName(path), Style = Style("Btn.Ghost"), Padding = new Thickness(8, 3, 8, 3), Margin = new Thickness(0, 0, 4, 4), FontSize = 12 };
                        b.Click += (s, a) =>
                        {
                            Collect();
                            _e.Opts[ConnKeys.KeyFile] = path;
                            _keySource = "file";
                            RebuildKeepingMethod();
                        };
                        chips.Children.Add(b);
                    }
                    file.Children.Add(chips);
                }
                _vaultLoss = Note("La clé gardée dans le coffre sera retirée à l'enregistrement.", "T.Label", 4);
                _vaultLoss.Margin = new Thickness(LabelWidth, 4, 0, 0);
                _vaultLoss.SetResourceReference(TextBlock.ForegroundProperty, "B.Warn");
                file.Children.Add(_vaultLoss);
                _filePanel = file;
                keyPanel.Children.Add(file);
                var vault = new StackPanel();
                if (byKey.TryGetValue(ConnKeys.KeyData, out var kd))
                {
                    AddField(vault, kd);
                }
                KeyTools(vault);
                _vaultPanel = vault;
                keyPanel.Children.Add(vault);
                ShowSource();
            }
            if (byKey.TryGetValue(ConnKeys.Passphrase, out var pf))
            {
                pf = new ConnField { Key = pf.Key, Label = pf.Label, Type = pf.Type, Group = pf.Group, Help = "Facultative. Vide : demandée une seule fois à l'ouverture de la session." };
                AddField(keyPanel, pf);
            }
            _methodPanels["key"] = keyPanel;

            var pwPanel = new StackPanel();
            if (byKey.TryGetValue(ConnKeys.Password, out var pw))
            {
                AddField(pwPanel, pw);
            }
            _methodPanels["password"] = pwPanel;

            _methodPanels["agent"] = Note("Les clés chargées dans l'agent OpenSSH de Windows (service ssh-agent) sont proposées au serveur. Rien n'est gardé par Vigie.", "T.Label", 4);
            _methodPanels["interactive"] = Note("Le serveur pose ses questions à la connexion (mot de passe, code à usage unique…) ; Vigie vous les relaie une à une.", "T.Label", 4);
            foreach (var p in _methodPanels.Values)
            {
                panels.Children.Add(p);
            }
            ShowMethod(_method);
            return stack;
        }

        private void ShowMethod(string method)
        {
            _method = method;
            foreach (var kv in _methodPanels)
            {
                kv.Value.Visibility = kv.Key == method ? Visibility.Visible : Visibility.Collapsed;
            }
            if (_methods.TryGetValue(method, out var rb) && rb.IsChecked != true)
            {
                rb.IsChecked = true;
            }
            Refresh();
        }

        private void ShowSource()
        {
            if (_filePanel == null)
            {
                return;
            }
            _filePanel.Visibility = _keySource == "file" ? Visibility.Visible : Visibility.Collapsed;
            _vaultPanel.Visibility = _keySource == "vault" ? Visibility.Visible : Visibility.Collapsed;
            _vaultLoss.Visibility = _keySource == "file" && _e.Secret(ConnKeys.KeyData) != null && !_cleared.Contains(ConnKeys.KeyData) ? Visibility.Visible : Visibility.Collapsed;
        }

        private void RebuildKeepingMethod()
        {
            var method = _method;
            var touched = _methodTouched;
            _e.Opts[ConnKeys.Auth] = method;
            Fields();
            _methodTouched = touched;
            Refresh();
        }

        /// <summary>Clés privées de ~/.ssh reconnaissables à leur partie publique voisine.</summary>
        private static List<string> LocalKeys()
        {
            try
            {
                var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ssh");
                if (!Directory.Exists(dir))
                {
                    return new List<string>();
                }
                return Directory.GetFiles(dir).Where(f => Path.GetExtension(f).Length == 0 && File.Exists(f + ".pub")).OrderBy(f => f.Contains("ed25519") ? 0 : 1).Take(6).ToList();
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                return new List<string>();
            }
        }

        private async Task AutoProbe()
        {
            if (!_isNew || !IsSsh || _e.Vm != null || _host == null)
            {
                return;
            }
            var target = _host.Text.Trim() + ":" + _port.Text.Trim() + ":" + (_user?.Text.Trim() ?? "");
            if (target == _probedFor || !ConnCheck.IsHost(_host.Text.Trim()))
            {
                return;
            }
            await Probe(false);
        }

        /// <summary>Demande au serveur ses méthodes, grise celles qu'il refuse et choisit la plus sûre si l'utilisateur n'a rien choisi.</summary>
        private async Task Probe(bool asked)
        {
            if (_probeLine == null || _host == null)
            {
                return;
            }
            Collect();
            if (_e.Opt("jump").Length > 0)
            {
                Probed("Détection directe impossible : la session passe par un rebond.", "B.Dim");
                return;
            }
            var host = _host.Text.Trim();
            var port = _port.Text.Trim().Length > 0 && int.TryParse(_port.Text.Trim(), out var p) ? p : Info.DefaultPort;
            var user = _user?.Text.Trim() ?? "";
            if (!ConnCheck.IsHost(host))
            {
                if (asked)
                {
                    Probed("Renseignez d'abord l'hôte.", "B.Warn");
                }
                return;
            }
            _probedFor = host + ":" + _port.Text.Trim() + ":" + user;
            Probed("Interrogation du serveur…", "B.Dim");
            var r = await SshProbe.Methods(host, port, user);
            if (_probedFor != host + ":" + _port.Text.Trim() + ":" + (_user?.Text.Trim() ?? ""))
            {
                return;
            }
            if (r.Error != null)
            {
                Probed(r.Error, "B.Warn");
                return;
            }

            var accepts = new HashSet<string>();
            foreach (var m in r.Methods)
            {
                if (m == "publickey")
                {
                    accepts.Add("key");
                    accepts.Add("agent");
                }
                else if (m == "password")
                {
                    accepts.Add("password");
                }
                else if (m == "keyboard-interactive")
                {
                    accepts.Add("interactive");
                    accepts.Add("password");
                }
            }
            if (r.Methods.Contains("none"))
            {
                Probed("Le serveur n'exige aucune authentification.", "B.Warn");
                return;
            }
            foreach (var kv in _methods)
            {
                var ok = accepts.Contains(kv.Key);
                kv.Value.Opacity = ok ? 1 : 0.45;
                kv.Value.ToolTip = ok ? null : "Refusé par ce serveur";
            }
            var labels = r.Methods.Select(m => m == "publickey" ? "clé" : m == "password" ? "mot de passe" : m == "keyboard-interactive" ? "questions du serveur" : m).Distinct();
            Probed("Le serveur accepte : " + string.Join(", ", labels) + ".", "B.Good");
            if (_methodTouched && accepts.Contains(_method))
            {
                return;
            }
            var hasKey = _e.Secret(ConnKeys.KeyData) != null || _e.Opt(ConnKeys.KeyFile).Length > 0 || LocalKeys().Count > 0;
            var best = accepts.Contains("key") && hasKey ? "key" : accepts.Contains("password") ? "password" : accepts.Contains("key") ? "key" : accepts.Contains("interactive") ? "interactive" : _method;
            if (best != _method)
            {
                ShowMethod(best);
                _methodTouched = false;
            }
        }

        private void Probed(string text, string brush)
        {
            _probeLine.Text = text;
            _probeLine.SetResourceReference(TextBlock.ForegroundProperty, brush);
            _probeLine.Visibility = Visibility.Visible;
        }

        // ---------- Sections repliables ----------

        private static Border Section(string title, string glyph, FrameworkElement body, string summary, int changed)
        {
            var card = new Border { Style = Style("Tile"), Padding = new Thickness(14, 10, 14, 10), Margin = new Thickness(0, 10, 0, 0) };
            var stack = new StackPanel();
            card.Child = stack;
            var head = new Grid { Background = Brushes.Transparent, Cursor = Cursors.Hand };
            head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            head.ColumnDefinitions.Add(new ColumnDefinition());
            head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            head.Children.Add(new TextBlock { Text = glyph, Style = Style("T.Icon"), FontSize = 14, Margin = new Thickness(0, 0, 10, 0), VerticalAlignment = VerticalAlignment.Center });
            var texts = new StackPanel();
            texts.Children.Add(new TextBlock { Text = title, Style = Style("T.Body"), FontWeight = FontWeights.SemiBold });
            var sub = new TextBlock { Text = summary, Style = Style("T.Label"), TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 1, 0, 0) };
            texts.Children.Add(sub);
            SetColumn(texts, 1);
            head.Children.Add(texts);
            var right = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            if (changed > 0)
            {
                var chip = new Border { Style = Style("Chip"), Margin = new Thickness(8, 0, 8, 0), Child = new TextBlock { Text = changed + (changed > 1 ? " modifiés" : " modifié"), Style = Style("T.Label") } };
                chip.SetResourceReference(Border.BackgroundProperty, "B.AccentSoft");
                right.Children.Add(chip);
            }
            var chevron = new TextBlock { Text = "", Style = Style("T.Icon"), FontSize = 11, VerticalAlignment = VerticalAlignment.Center };
            right.Children.Add(chevron);
            SetColumn(right, 2);
            head.Children.Add(right);
            stack.Children.Add(head);
            body.Visibility = Visibility.Collapsed;
            body.Margin = new Thickness(0, 6, 0, 2);
            stack.Children.Add(body);
            head.MouseLeftButtonUp += (s, a) =>
            {
                var open = body.Visibility != Visibility.Visible;
                body.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
                chevron.Text = open ? "" : "";
            };
            return card;
        }

        private StackPanel Appearance()
        {
            var p = new StackPanel();
            var folders = new List<Choice> { new Choice(null, "Racine") };
            folders.AddRange((ConnVault.Data?.Folders ?? new List<ConnFolder>()).Select(f => new Choice(f.Id, FolderPath(f))).OrderBy(f => f.Label));
            if (_folder == null)
            {
                _folder = new ComboBox { ItemsSource = folders, SelectedValuePath = "Key", SelectedValue = _e.Folder };
                if (_folder.SelectedIndex < 0)
                {
                    _folder.SelectedIndex = 0;
                }
            }
            else
            {
                (_folder.Parent as Panel)?.Children.Remove(_folder);
            }
            Labeled(p, "Dossier", _folder, null, LabelWidth);
            p.Children.Add(IconPicker(() => _icon, v =>
            {
                _icon = v;
                UpdateBadge();
            }, LabelWidth));
            p.Children.Add(ColorPicker());
            if (_notes == null)
            {
                _notes = new TextBox { Text = _e.Notes ?? "", AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 54 };
            }
            else
            {
                (_notes.Parent as Panel)?.Children.Remove(_notes);
            }
            Labeled(p, "Notes", _notes, null, LabelWidth);
            return p;
        }

        internal static string FolderPath(ConnFolder f)
        {
            var parts = new List<string>();
            var seen = new HashSet<Guid>();
            for (var x = f; x != null && seen.Add(x.Id); x = x.Parent is Guid p ? ConnVault.Data?.Folders.FirstOrDefault(y => y.Id == p) : null)
            {
                parts.Insert(0, x.Name);
            }
            return string.Join(" / ", parts);
        }

        private static void Labeled(Panel into, string label, FrameworkElement control, string help = null, double width = 150)
        {
            var g = new Grid { Margin = new Thickness(0, 6, 0, 0) };
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(width) });
            g.ColumnDefinitions.Add(new ColumnDefinition());
            g.Children.Add(new TextBlock { Text = label, Style = Style("T.Label"), VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 8, 0) });
            SetColumn(control, 1);
            g.Children.Add(control);
            into.Children.Add(g);
            if (help != null)
            {
                var n = Note(help, "T.Label", 2);
                n.Margin = new Thickness(width, 2, 0, 0);
                into.Children.Add(n);
            }
        }

        /// <summary>Texte d'aide grisé dans un champ vide.</summary>
        private Grid Hinted(TextBox box, Func<string> hint, out TextBlock shown, bool center = false)
        {
            var g = new Grid();
            g.Children.Add(box);
            var t = new TextBlock { Style = Style("T.Sub"), IsHitTestVisible = false, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(center ? 0 : 11, 0, 0, 0), HorizontalAlignment = center ? HorizontalAlignment.Center : HorizontalAlignment.Left, FontSize = box.FontSize, TextTrimming = TextTrimming.CharacterEllipsis };
            g.Children.Add(t);
            void Update()
            {
                t.Text = hint();
                t.Visibility = box.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            }
            box.TextChanged += (s, a) => Update();
            _live.Add(Update);
            Update();
            shown = t;
            return g;
        }

        private static void MarkIcons(WrapPanel wrap, string picked)
        {
            foreach (var o in wrap.Children.OfType<Button>())
            {
                if ((string)o.Tag == picked)
                {
                    o.SetResourceReference(Control.BackgroundProperty, "B.AccentSoft");
                }
                else
                {
                    o.ClearValue(Control.BackgroundProperty);
                }
            }
        }

        internal static UIElement IconPicker(Func<string> get, Action<string> set, double labelWidth = 150)
        {
            var wrap = new WrapPanel();
            foreach (var g in ConnCatalog.Icons)
            {
                var b = new Button { Content = g, Style = Style("Btn.Icon"), FontFamily = (FontFamily)Application.Current.FindResource("FontIcon"), Margin = new Thickness(0, 0, 4, 4), Tag = g };
                b.Click += (s, a) =>
                {
                    set(g);
                    MarkIcons(wrap, g);
                };
                wrap.Children.Add(b);
            }
            MarkIcons(wrap, get());
            var host = new StackPanel();
            Labeled(host, "Icône", wrap, null, labelWidth);
            return host;
        }

        private UIElement ColorPicker()
        {
            var wrap = new WrapPanel();
            foreach (var key in new string[] { null }.Concat(ConnCatalog.Colors))
            {
                var dot = new Border { Width = 20, Height = 20, CornerRadius = new CornerRadius(10), Margin = new Thickness(0, 0, 8, 0), Cursor = Cursors.Hand, BorderThickness = new Thickness(2), Tag = key, ToolTip = key == null ? "Couleur du protocole" : null };
                if (key == null)
                {
                    dot.SetResourceReference(Border.BackgroundProperty, "B.PanelHi");
                }
                else
                {
                    dot.SetResourceReference(Border.BackgroundProperty, key);
                }
                dot.MouseLeftButtonUp += (s, a) =>
                {
                    _color = key;
                    Mark(wrap);
                    UpdateBadge();
                };
                wrap.Children.Add(dot);
            }
            Mark(wrap);
            var host = new StackPanel();
            Labeled(host, "Couleur", wrap, null, LabelWidth);
            return host;
        }

        private void Mark(WrapPanel wrap)
        {
            foreach (var d in wrap.Children.OfType<Border>())
            {
                if ((string)d.Tag == _color)
                {
                    d.SetResourceReference(Border.BorderBrushProperty, "B.Text");
                }
                else
                {
                    d.BorderBrush = Brushes.Transparent;
                }
            }
        }

        // ---------- Champs ----------

        private void AddField(Panel into, ConnField f)
        {
            var value = _e.Opts.TryGetValue(f.Key, out var v) ? v : f.Default ?? "";
            switch (f.Type)
            {
                case FieldType.Bool:
                    var cb = new CheckBox { Style = Style("Toggle"), IsChecked = value == "1", Content = f.Label, Margin = new Thickness(0, 8, 0, 0) };
                    cb.Click += (s, a) => Refresh();
                    into.Children.Add(cb);
                    if (f.Help != null)
                    {
                        into.Children.Add(Note(f.Help, "T.Label", 2));
                    }
                    _readers[f.Key] = () => cb.IsChecked == true ? "1" : "0";
                    break;

                case FieldType.Choice:
                    var items = f.Choices.Select((c, i) => new Choice(c, f.ChoiceLabels?[i] ?? c)).ToList();
                    var combo = new ComboBox { ItemsSource = items, SelectedValuePath = "Key", SelectedValue = value };
                    if (combo.SelectedIndex < 0)
                    {
                        combo.SelectedIndex = 0;
                    }
                    combo.SelectionChanged += (s, a) => Refresh();
                    Labeled(into, f.Label, combo, f.Help, LabelWidth);
                    _readers[f.Key] = () => combo.SelectedValue as string ?? f.Default;
                    break;

                case FieldType.Secret:
                    var pb = new PasswordBox();
                    var stored = _e.Secret(f.Key) != null && !_cleared.Contains(f.Key);
                    var line = new Grid();
                    line.ColumnDefinitions.Add(new ColumnDefinition());
                    line.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                    line.Children.Add(pb);
                    if (stored)
                    {
                        pb.ToolTip = "Enregistré dans le coffre. Laisser vide pour le garder.";
                        var forget = new Button { Content = "Effacer", Style = Style("Btn.Ghost"), Margin = new Thickness(6, 0, 0, 0) };
                        forget.Click += (s, a) =>
                        {
                            _cleared.Add(f.Key);
                            forget.IsEnabled = false;
                            forget.Content = "Effacé";
                            Refresh();
                        };
                        SetColumn(forget, 1);
                        line.Children.Add(forget);
                    }
                    pb.PasswordChanged += (s, a) => Refresh();
                    Labeled(into, f.Label, line, stored ? "Enregistré et chiffré dans le coffre. Laisser vide pour le garder." : f.Help, LabelWidth);
                    _secrets[f.Key] = pb;
                    break;

                case FieldType.Multiline when f.Key == ConnKeys.KeyData:
                    var state = new TextBlock { Style = Style("T.Body"), VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap };
                    void Show()
                    {
                        state.Text = _e.Secret(ConnKeys.KeyData) != null && !_cleared.Contains(ConnKeys.KeyData) ? "Clé dans le coffre" : "Aucune";
                        ShowSource();
                    }
                    var import = new Button { Content = "Importer…", Style = Style("Btn") };
                    import.Click += (s, a) =>
                    {
                        if (ImportKey())
                        {
                            _cleared.Remove(ConnKeys.KeyData);
                        }
                        Show();
                        Refresh();
                    };
                    var drop = new Button { Content = "Retirer", Style = Style("Btn.Ghost"), Margin = new Thickness(6, 0, 0, 0) };
                    drop.Click += (s, a) =>
                    {
                        _cleared.Add(ConnKeys.KeyData);
                        Show();
                        Refresh();
                    };
                    var kp = new DockPanel();
                    DockPanel.SetDock(drop, Dock.Right);
                    DockPanel.SetDock(import, Dock.Right);
                    kp.Children.Add(drop);
                    kp.Children.Add(import);
                    kp.Children.Add(state);
                    Labeled(into, f.Label, kp, f.Help, LabelWidth);
                    state.Text = _e.Secret(ConnKeys.KeyData) != null && !_cleared.Contains(ConnKeys.KeyData) ? "Clé dans le coffre" : "Aucune";
                    break;

                case FieldType.Multiline:
                    var multi = new TextBox { Text = value, AcceptsReturn = true, TextWrapping = TextWrapping.NoWrap, MinHeight = 60, FontFamily = (FontFamily)Application.Current.FindResource("FontMono") };
                    multi.LostFocus += (s, a) => Refresh();
                    Labeled(into, f.Label, multi, f.Help, LabelWidth);
                    _readers[f.Key] = () => multi.Text.Replace("\r\n", "\n").Trim();
                    break;

                case FieldType.Session:
                    var options = new List<Choice> { new Choice("", "Aucun") };
                    options.AddRange(Entries.Where(x => x.Kind == ConnKind.Ssh && x.Id != _e.Id).OrderBy(x => x.Name).Select(x => new Choice(x.Id.ToString(), x.Name)));
                    var sess = new ComboBox { ItemsSource = options, SelectedValuePath = "Key", SelectedValue = value };
                    if (sess.SelectedIndex < 0)
                    {
                        sess.SelectedIndex = 0;
                    }
                    sess.SelectionChanged += (s, a) => Refresh();
                    Labeled(into, f.Label, sess, f.Help, LabelWidth);
                    _readers[f.Key] = () => sess.SelectedValue as string ?? "";
                    break;

                case FieldType.File:
                case FieldType.Folder:
                    var box = new TextBox { Text = value };
                    var browse = new Button { Content = "Parcourir…", Style = Style("Btn"), Margin = new Thickness(6, 0, 0, 0) };
                    browse.Click += (s, a) =>
                    {
                        var picked = f.Type == FieldType.File ? PickFile(box.Text) : PickFolder(box.Text);
                        if (picked != null)
                        {
                            box.Text = picked;
                            Refresh();
                        }
                    };
                    var dp = new DockPanel();
                    DockPanel.SetDock(browse, Dock.Right);
                    dp.Children.Add(browse);
                    dp.Children.Add(box);
                    box.LostFocus += (s, a) => Refresh();
                    Labeled(into, f.Label, dp, f.Help, LabelWidth);
                    _readers[f.Key] = () => box.Text.Trim();
                    break;

                default:
                    var tb = new TextBox { Text = value };
                    tb.LostFocus += (s, a) => Refresh();
                    Labeled(into, f.Label, tb, f.Help, LabelWidth);
                    _readers[f.Key] = () => tb.Text.Trim();
                    break;
            }
        }

        private string PickFile(string current)
        {
            var dlg = new Microsoft.Win32.OpenFileDialog { CheckFileExists = true };
            try
            {
                if (File.Exists(current))
                {
                    dlg.InitialDirectory = Path.GetDirectoryName(current);
                }
            }
            catch (ArgumentException) { }
            return dlg.ShowDialog(Window.GetWindow(this)) == true ? dlg.FileName : null;
        }

        private static string PickFolder(string current)
        {
            using var dlg = new System.Windows.Forms.FolderBrowserDialog { SelectedPath = Directory.Exists(current) ? current : "" };
            return dlg.ShowDialog() == System.Windows.Forms.DialogResult.OK ? dlg.SelectedPath : null;
        }

        private bool ImportKey()
        {
            var dlg = new Microsoft.Win32.OpenFileDialog { Title = "Clé privée à importer dans le coffre", InitialDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ssh") };
            if (dlg.ShowDialog(Window.GetWindow(this)) != true)
            {
                return false;
            }
            try
            {
                if (new FileInfo(dlg.FileName).Length > 32_000)
                {
                    Toast.Show("Fichier trop gros pour une clé privée.", ToastKind.Error);
                    return false;
                }
                var text = File.ReadAllText(dlg.FileName);
                if (!text.Contains("PRIVATE KEY"))
                {
                    Toast.Show("Ce fichier n'est pas une clé privée OpenSSH ou PEM.", ToastKind.Error);
                    return false;
                }
                _e.Secrets[ConnKeys.KeyData] = text;
                _e.Opts.Remove(ConnKeys.KeyFile);
                Toast.Show("Clé importée et chiffrée dans le coffre à l'enregistrement. Le fichier d'origine peut être effacé s'il ne sert plus ailleurs.", ToastKind.Success);
                return true;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                Toast.Show("Lecture impossible : " + ex.Message, ToastKind.Error);
                return false;
            }
        }

        /// <summary>Créer une clé ed25519 directement dans le coffre ; sa partie publique est à copier sur le serveur.</summary>
        private void KeyTools(Panel into)
        {
            into.Children.Add(Note("Ou créez une clé ed25519 propre à cette session, gardée chiffrée dans le coffre et jamais laissée sur le disque. Copiez ensuite sa partie publique dans ~/.ssh/authorized_keys du serveur.", "T.Label", 8));
            var make = new Button { Content = "Créer une clé", Style = Style("Btn") };
            make.Click += async (s, a) =>
            {
                try
                {
                    var (priv, pub) = await ConnKeysGen.Create(_e.Name);
                    Collect();
                    _e.Secrets[ConnKeys.KeyData] = priv;
                    _e.Opts.Remove(ConnKeys.KeyFile);
                    _e.Opts["publickey"] = pub;
                    _cleared.Remove(ConnKeys.KeyData);
                    _method = "key";
                    _keySource = "vault";
                    _methodTouched = true;
                    RebuildKeepingMethod();
                    Toast.Show("Clé créée. Enregistrez la session pour la garder.", ToastKind.Success);
                }
                catch (ArgumentException ex)
                {
                    Toast.Show(ex.Message, ToastKind.Error);
                }
            };
            var copy = new Button { Content = "Copier la clé publique", Style = Style("Btn"), IsEnabled = _e.Opt("publickey").Length > 0 };
            copy.Click += (s, a) =>
            {
                try
                {
                    Clipboard.SetText(_e.Opt("publickey"));
                    Toast.Show("Clé publique copiée.", ToastKind.Success);
                }
                catch (System.Runtime.InteropServices.COMException) { }
            };
            into.Children.Add(Buttons(make, copy));
            if (_e.Opt("publickey").Length > 0)
            {
                into.Children.Add(new TextBox { Text = _e.Opt("publickey"), IsReadOnly = true, TextWrapping = TextWrapping.Wrap, FontFamily = (FontFamily)Application.Current.FindResource("FontMono"), FontSize = 11, Margin = new Thickness(0, 6, 0, 0) });
            }
        }

        // ---------- Pied : actions toujours visibles ----------

        private UIElement Footer()
        {
            var bar = new Border { BorderThickness = new Thickness(0, 1, 0, 0), Padding = new Thickness(0, 12, 12, 0), Margin = new Thickness(0, 4, 0, 0) };
            bar.SetResourceReference(Border.BorderBrushProperty, "B.Stroke");
            var dock = new DockPanel { LastChildFill = false };
            bar.Child = dock;
            if (!_isNew)
            {
                var del = new Button { Content = "Supprimer", Style = Style("Btn.Danger") };
                del.Click += async (s, a) => await _delete(_e);
                DockPanel.SetDock(del, Dock.Left);
                dock.Children.Add(del);
            }
            var open = new Button { Content = _isNew ? "Enregistrer et se connecter" : "Enregistrer et ouvrir", Style = Style("Btn.Primary"), Margin = new Thickness(8, 0, 0, 0) };
            open.Click += async (s, a) => await Commit(true);
            var save = new Button { Content = "Enregistrer", Style = Style("Btn"), Margin = new Thickness(8, 0, 0, 0) };
            save.Click += async (s, a) => await Commit(false);
            var cancel = new Button { Content = "Annuler", Style = Style("Btn.Ghost") };
            cancel.Click += (s, a) => _cancel();
            foreach (var b in new[] { open, save, cancel })
            {
                DockPanel.SetDock(b, Dock.Right);
                dock.Children.Add(b);
            }
            return bar;
        }

        // ---------- Lecture et validation ----------

        private string DefaultName()
        {
            var host = _host?.Text.Trim() ?? _e.Host;
            var user = _user?.Text.Trim() ?? _e.User;
            if (string.IsNullOrEmpty(host))
            {
                return Info.Title;
            }
            return string.IsNullOrEmpty(user) ? host : user + "@" + host;
        }

        private void Collect()
        {
            _e.Name = _name.Text.Trim();
            // Appelé aussi pendant la construction : un contrôle pas encore créé ne doit rien effacer.
            if (_notes != null)
            {
                _e.Notes = _notes.Text;
            }
            if (_folder != null)
            {
                _e.Folder = _folder.SelectedValue as Guid?;
            }
            _e.Icon = _icon;
            _e.Color = _color;
            foreach (var kv in _readers)
            {
                var v = kv.Value();
                if (string.IsNullOrEmpty(v))
                {
                    _e.Opts.Remove(kv.Key);
                }
                else
                {
                    _e.Opts[kv.Key] = v;
                }
            }
            foreach (var kv in _secrets)
            {
                if (kv.Value.Password.Length > 0)
                {
                    _e.Secrets[kv.Key] = kv.Value.Password;
                    _cleared.Remove(kv.Key);
                }
            }
        }

        /// <summary>Ce qui sera enregistré : la copie de travail, moins ce que l'utilisateur a retiré ou remplacé.</summary>
        private ConnEntry Result()
        {
            Collect();
            var r = _e.Clone();
            foreach (var k in _cleared)
            {
                r.Secrets.Remove(k);
            }
            if (_filePanel != null)
            {
                // Une seule origine de clé : la clé du coffre l'emporterait sur le fichier choisi.
                if (_keySource == "file" && r.Opt(ConnKeys.KeyFile).Length > 0)
                {
                    r.Secrets.Remove(ConnKeys.KeyData);
                }
                if (_keySource == "vault")
                {
                    r.Opts.Remove(ConnKeys.KeyFile);
                }
            }
            if (string.IsNullOrWhiteSpace(r.Name))
            {
                r.Name = DefaultName();
            }
            return r;
        }

        private void Refresh()
        {
            if (_name == null)
            {
                return;
            }
            var r = Result();
            foreach (var a in _live)
            {
                a();
            }
            UpdatePreview();
            _risks.Children.Clear();
            foreach (var f in ConnSecurity.Analyze(r, Lookup))
            {
                _risks.Children.Add(Card((f.Level == RiskLevel.Danger ? "Risque élevé : " : f.Level == RiskLevel.Warn ? "Attention : " : "") + f.Title, f.Advice, f.Soft));
            }
        }

        private async Task Commit(bool open)
        {
            var r = Result();
            var error = ConnCheck.Validate(r);
            if (error != null)
            {
                Toast.Show(error, ToastKind.Error);
                return;
            }
            foreach (var pb in _secrets.Values)
            {
                pb.Clear();
            }
            await _save(r, open);
        }
    }

    /// <summary>Élément de liste : le gabarit de ComboBox du thème affiche la sélection par ToString.</summary>
    internal sealed class Choice
    {
        public object Key { get; }
        public string Label { get; }
        public Choice(object key, string label)
        {
            Key = key;
            Label = label;
        }
        public override string ToString() => Label;
    }

    /// <summary>Clés ed25519 créées pour une session : générées dans le dossier réservé de Vigie, lues dans le coffre, puis écrasées.</summary>
    internal static class ConnKeysGen
    {
        public static async Task<(string Private, string Public)> Create(string label)
        {
            var keygen = Sh.System32(@"OpenSSH\ssh-keygen.exe");
            if (!File.Exists(keygen))
            {
                throw new ArgumentException("Client OpenSSH absent de Windows.");
            }
            if (!Settings.Writable || Settings.Current.Ghost)
            {
                throw new ArgumentException("Création de clé impossible en mode Fantôme ou en lecture seule.");
            }
            var dir = Path.Combine(Settings.DataDir, "connexions", "ssh");
            Directory.CreateDirectory(dir);
            Directory.SetAccessControl(dir, Core.Virt.VmKeys.SealedFolder());
            var file = Path.Combine(dir, Guid.NewGuid().ToString("N"));
            // Commentaire neutre : le nom de la session pourrait révéler un client ou une machine sur le serveur.
            var comment = "vigie-" + DateTime.Now.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
            try
            {
                var r = await Sh.Run(keygen, "-q -t ed25519 -a 64 -N \"\" -C " + comment + " -f \"" + file + "\"");
                if (!r.Ok || !File.Exists(file))
                {
                    throw new ArgumentException("ssh-keygen a échoué : " + r.Err.Trim());
                }
                return (File.ReadAllText(file), File.ReadAllText(file + ".pub").Trim());
            }
            finally
            {
                SshLaunch.Shred(file);
                SshLaunch.Shred(file + ".pub");
            }
        }
    }
}

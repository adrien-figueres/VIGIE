using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using Vigie.Core;
using Vigie.Core.Virt;
using Vigie.Visual;
using static Vigie.Views.Pages.PanelKit;

namespace Vigie.Views.Pages
{
    /// <summary>
    /// Projets Docker Compose : choix des services dans un catalogue, .env aux secrets aléatoires fermé aux autres comptes, Makefile,
    /// puis lancement sur l'hôte, une distribution WSL ou une VM. Un dossier Compose écrit à la main s'ouvre aussi : Vigie le lance et
    /// surveille ses secrets, sans le réécrire.
    /// </summary>
    public partial class ComposePanel : UserControl
    {
        private sealed class Entry
        {
            public string Name { get; set; }
            public string Folder { get; set; }
            public string Logo { get; set; }
            public string Mark => Initials(Name);
        }

        /// <summary>Logo du projet : celui de son premier service reconnu, l'application avant sa base.</summary>
        private static string ProjectLogo(ComposeProject p) =>
            p?.Services.Select(s => Vigie.Visual.Logo.ForImage(s.Image) ?? LogoKey(ComposeKit.Template(s.Template))).FirstOrDefault(k => k != null);

        private static readonly string[] GeneratedFiles = { "docker-compose.yml", "Makefile", ".env.example", ".gitignore" };

        private string _folder;
        private ComposeProject _p;                  // null : fichier Compose écrit à la main
        private Dictionary<string, string> _env = new Dictionary<string, string>();
        private bool _dirty, _envDirty, _listing, _discovering;
        private readonly HashSet<string> _shown = new HashSet<string>();
        private List<EngineRef> _machines = new List<EngineRef> { HostRef };
        private string _target = "host";
        private HashSet<int> _busy = new HashSet<int>();
        private CancellationTokenSource _run;
        private string _running;
        private readonly StringBuilder _log = new StringBuilder();
        private TextBox _logBox;

        public event Action<string> Summary;

        private static EngineRef HostRef => new EngineRef { Kind = EngineKind.Host, Name = "Hôte Windows" };

        public ComposePanel()
        {
            InitializeComponent();
            FileChoice.ItemsSource = GeneratedFiles;
            FileChoice.SelectedIndex = 0;
            ShowSide();
        }

        public void Resume()
        {
            ShowList();
            if (_folder == null && ProjectList.Items.Count > 0)
            {
                Load(((Entry)ProjectList.Items[0]).Folder);
            }
            _ = Discover();
        }

        /// <summary>Ouvre un projet venu d'ailleurs, par exemple d'un déploiement d'application.</summary>
        public async Task OpenFolder(string folder)
        {
            if (string.Equals(folder, _folder, StringComparison.OrdinalIgnoreCase) || !await Leave())
            {
                ShowList();
                return;
            }
            Load(folder);
            ShowList();
        }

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
                if (_machines.All(m => m.Key != _target))
                {
                    _target = "host";
                }
                if (_running == null)
                {
                    ShowSide();
                }
            }
            finally
            {
                _discovering = false;
            }
        }

        // ---------- Liste ----------

        private void ShowList()
        {
            _listing = true;
            var list = ComposeFiles.Known().Where(Directory.Exists)
                .Select(f => (Folder: f, Model: ComposeFiles.LoadModel(f)))
                .Select(x => new Entry { Name = x.Model?.Name ?? Path.GetFileName(x.Folder.TrimEnd('\\')), Folder = x.Folder, Logo = ProjectLogo(x.Model) }).ToList();
            ProjectList.ItemsSource = list;
            ProjectList.SelectedItem = list.FirstOrDefault(e => string.Equals(e.Folder, _folder, StringComparison.OrdinalIgnoreCase));
            _listing = false;
            Summary?.Invoke(list.Count == 0 ? "Aucun projet Compose" : list.Count + (list.Count > 1 ? " projets Compose" : " projet Compose") + (_folder != null ? " · " + ProjectName : ""));
        }

        private async void OnPick(object s, SelectionChangedEventArgs e)
        {
            if (_listing || !(ProjectList.SelectedItem is Entry entry) || string.Equals(entry.Folder, _folder, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }
            if (!await Leave())
            {
                ShowList();
                return;
            }
            Load(entry.Folder);
        }

        /// <summary>Quitter le projet ouvert : on demande avant de perdre des changements non enregistrés.</summary>
        private async Task<bool> Leave()
        {
            if (_running != null)
            {
                Toast.Show("Une commande Compose est en cours sur ce projet.", ToastKind.Warn);
                return false;
            }
            if (!_dirty && !_envDirty)
            {
                return true;
            }
            return await Dlg.Confirm("Changements non enregistrés", "Les changements du projet " + ProjectName + " seront perdus.", "Abandonner", Risk.Caution);
        }

        private async void OnNew(object s, RoutedEventArgs e)
        {
            var name = await Dlg.Prompt("Nouveau projet", "Nom du projet : minuscules, chiffres et tirets", "mon-projet");
            if (name == null)
            {
                return;
            }
            name = name.Trim().ToLowerInvariant();
            if (!ComposeKit.IsValidName(name))
            {
                Toast.Show("Nom refusé : minuscules, chiffres, tiret et souligné, 41 signes au plus.", ToastKind.Error);
                return;
            }
            var folder = await Dlg.Prompt("Nouveau projet", "Dossier du projet, chemin complet", ComposeFiles.DefaultFolder(name));
            if (string.IsNullOrWhiteSpace(folder))
            {
                return;
            }
            folder = folder.Trim().TrimEnd('\\');
            if (!HyperV.IsSafePath(folder))
            {
                Toast.Show("Dossier refusé : chemin local complet, sans guillemet ni caractère spécial.", ToastKind.Error);
                return;
            }
            if (ComposeFiles.ComposePath(folder) != null)
            {
                Toast.Show("Ce dossier contient déjà un projet : il est ouvert tel quel.", ToastKind.Info);
                Load(folder);
                return;
            }
            Open(folder, new ComposeProject { Name = name, FileSecrets = true }, new Dictionary<string, string>());
            _dirty = true;
            Parts.SelectedIndex = 0;
            ShowAll();
        }

        private async void OnOpen(object s, RoutedEventArgs e)
        {
            if (!await Leave())
            {
                return;
            }
            using var d = new System.Windows.Forms.FolderBrowserDialog { Description = "Dossier qui contient un fichier docker-compose.yml ou compose.yaml.", SelectedPath = Directory.Exists(Path.Combine(Hangar.Folder, "Projets")) ? Path.Combine(Hangar.Folder, "Projets") : "" };
            if (d.ShowDialog() != System.Windows.Forms.DialogResult.OK)
            {
                return;
            }
            var folder = d.SelectedPath.TrimEnd('\\');
            if (!HyperV.IsSafePath(folder))
            {
                Toast.Show("Dossier refusé : chemin local complet, sans guillemet ni caractère spécial.", ToastKind.Error);
                return;
            }
            if (ComposeFiles.ComposePath(folder) == null)
            {
                Toast.Show("Aucun fichier Compose dans ce dossier. Pour en créer un, choisissez Nouveau.", ToastKind.Warn);
                return;
            }
            if (Wsl.WritesAllowed)
            {
                ComposeFiles.Remember(folder);
            }
            Load(folder);
        }

        private void OnForget(object s, RoutedEventArgs e)
        {
            if (_folder == null || _running != null)
            {
                return;
            }
            ComposeFiles.Forget(_folder);
            _folder = null;
            _p = null;
            _dirty = _envDirty = false;
            ShowAll();
        }

        private void OnExplore(object s, RoutedEventArgs e)
        {
            if (_folder == null || !Directory.Exists(_folder))
            {
                Toast.Show("Le dossier n'existe pas encore : enregistrez le projet.", ToastKind.Info);
                return;
            }
            try
            {
                Process.Start(new ProcessStartInfo(Sh.Explorer, "\"" + _folder + "\"") { UseShellExecute = false });
            }
            catch (Exception ex)
            {
                Toast.Show("Impossible d'ouvrir : " + ex.Message, ToastKind.Error);
            }
        }

        private void Load(string folder)
        {
            var model = ComposeFiles.LoadModel(folder);
            if (model == null && ComposeFiles.ComposePath(folder) == null)
            {
                Toast.Show("Aucun projet dans " + folder + ".", ToastKind.Warn);
                return;
            }
            Open(folder, model, ComposeFiles.LoadEnv(folder));
            ShowAll();
        }

        private void Open(string folder, ComposeProject p, Dictionary<string, string> env)
        {
            _folder = folder;
            _p = p;
            _env = env;
            _dirty = _envDirty = false;
            _shown.Clear();
            _log.Clear();
            _busy = ComposeFiles.ListeningPorts();
            _ = RefreshBusy();
        }

        /// <summary>Nom Compose du projet : celui du modèle, sinon tiré du dossier comme le fait Compose.</summary>
        private string ProjectName
        {
            get
            {
                if (_p != null)
                {
                    return _p.Name;
                }
                if (_folder == null)
                {
                    return null;
                }
                var name = Regex.Replace(Path.GetFileName(_folder).ToLowerInvariant(), "[^a-z0-9_-]", "");
                name = name.TrimStart('-', '_');
                return name.Length > 41 ? name.Substring(0, 41) : name;
            }
        }

        /// <summary>Ports en écoute sur l'hôte, moins ceux que ce projet publie déjà : son propre service en marche n'est pas un conflit.</summary>
        private async Task RefreshBusy()
        {
            var busy = ComposeFiles.ListeningPorts();
            var name = ProjectName;
            if (name != null && DockerProbe.HostExe() != null)
            {
                var host = await DockerMap.Read(HostRef);
                foreach (var b in host.Boxes.Where(b => b.Project == name))
                {
                    foreach (var c in DockerCanvas.PortChips(b.Ports))
                    {
                        if (int.TryParse(c.Text.Split('→')[0], out var port))
                        {
                            busy.Remove(port);
                        }
                    }
                }
            }
            if (name != ProjectName)
            {
                return;
            }
            _busy = busy;
            if (_running == null)
            {
                ShowSide();
            }
        }

        // ---------- Affichage ----------

        private void ShowAll()
        {
            var open = _folder != null;
            Welcome.Visibility = open ? Visibility.Collapsed : Visibility.Visible;
            Parts.Visibility = EditTools.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
            Title.Text = open ? ProjectName + (_p == null ? " · fichier Compose existant" : "") : "Aucun projet ouvert";
            Folder.Text = _folder ?? "";
            ShowList();
            if (open)
            {
                ShowServices();
                ShowEnv();
                ShowFile();
            }
            ShowSide();
            Marks();
        }

        private void Marks()
        {
            SaveBtn.Content = _dirty || _envDirty ? "Enregistrer *" : "Enregistré";
            SaveBtn.IsEnabled = _dirty || _envDirty;
        }

        /// <summary>Un réglage a changé : aperçu des fichiers et contrôle refaits, la liste des services seulement si sa forme change.</summary>
        private void Changed(bool services = false, bool env = false)
        {
            if (env)
            {
                _envDirty = true;
            }
            else
            {
                _dirty = true;
            }
            if (services)
            {
                ShowServices();
            }
            if (env && services)
            {
                ShowEnv();
            }
            ShowFile();
            ShowSide();
            Marks();
        }

        private void OnPart(object s, SelectionChangedEventArgs e)
        {
            if (e.OriginalSource != Parts)
            {
                return;
            }
            if (Parts.SelectedIndex == 2)
            {
                ShowFile();
            }
        }

        // ---------- Services ----------

        private void ShowServices()
        {
            ServicesBox.Children.Clear();
            if (_p == null)
            {
                ServicesBox.Children.Add(Card("Fichier Compose écrit à la main", "Vigie le lance, vérifie ses secrets et le .env, mais ne le réécrit pas. Pour un projet géré de bout en bout, créez-en un avec Nouveau et reprenez vos réglages."));
                return;
            }

            var files = new CheckBox { Content = "Mots de passe en fichiers (secrets/), lus par les images qui le permettent", IsChecked = _p.FileSecrets, Margin = new Thickness(0, 0, 0, 4) };
            files.ToolTip = "Les mots de passe n'apparaissent plus dans les variables d'environnement des conteneurs (docker inspect), seulement dans /run/secrets.";
            files.Click += (s, e) =>
            {
                _p.FileSecrets = files.IsChecked == true;
                Changed();
            };
            ServicesBox.Children.Add(files);

            if (_p.Services.Count == 0)
            {
                ServicesBox.Children.Add(Note("Aucun service : choisissez-en un dans le catalogue ci-dessous.", "T.Sub", 8));
            }
            foreach (var svc in _p.Services.ToList())
            {
                ServicesBox.Children.Add(ServiceCard(svc));
            }

            ServicesBox.Children.Add(Note("Ajouter un service", "T.Label", 14));
            var pick = new ComboBox
            {
                ItemsSource = ComposeKit.Catalog.Select(t => new LogoItem { Logo = LogoKey(t), Mark = Initials(t.Title), Text = t.Title + " · " + t.Image }).ToList(),
                ItemTemplate = LogoItemTemplate(),
                SelectedIndex = 0,
                Margin = new Thickness(0, 4, 0, 0)
            };
            var desc = Note(ComposeKit.Catalog[0].Desc, "T.Label", 4);
            pick.SelectionChanged += (s, e) => desc.Text = pick.SelectedIndex >= 0 ? ComposeKit.Catalog[pick.SelectedIndex].Desc : "";
            ServicesBox.Children.Add(pick);
            ServicesBox.Children.Add(desc);
            ServicesBox.Children.Add(Knob("Ajouter au projet", (s, e) =>
            {
                if (pick.SelectedIndex < 0)
                {
                    return;
                }
                if (_p.Services.Count >= 40)
                {
                    Toast.Show("40 services au plus par projet.", ToastKind.Warn);
                    return;
                }
                _p.Services.Add(ComposeKit.NewService(_p, ComposeKit.Catalog[pick.SelectedIndex], _busy));
                _env = ComposeKit.Complete(_p, _env);
                _envDirty = true;
                Changed(true, false);
                ShowEnv();
            }, "Btn.Primary"));
            ServicesBox.Children.Add(Note("Bases et caches restent sur un réseau interne, sans port publié : les autres services les joignent par leur nom (db, cache). Les ports publiés écoutent sur 127.0.0.1 tant que « réseau local » n'est pas coché.", "T.Label", 10));
        }

        /// <summary>Logo d'un modèle : le sien s'il est connu, sinon celui que son image laisse deviner.</summary>
        private static string LogoKey(SvcTemplate t) => t == null ? null : Vigie.Visual.Logo.Known(t.Id) ? t.Id : Vigie.Visual.Logo.ForImage(t.Image);

        private UIElement ServiceCard(ComposeService svc)
        {
            var t = ComposeKit.Template(svc.Template);
            var body = new StackPanel();
            var head = new Grid();
            head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            head.ColumnDefinitions.Add(new ColumnDefinition());
            head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var badge = LogoBadge(Vigie.Visual.Logo.ForImage(svc.Image) ?? LogoKey(t), t.Title, 34);
            badge.Margin = new Thickness(0, 0, 10, 0);
            head.Children.Add(badge);
            var titles = new StackPanel();
            Grid.SetColumn(titles, 1);
            titles.Children.Add(new TextBlock { Text = svc.Name + " · " + t.Title, Style = Style("T.Body"), FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });
            titles.Children.Add(new TextBlock { Text = t.Image + " · " + t.Desc, Style = Style("T.Label"), TextTrimming = TextTrimming.CharacterEllipsis, ToolTip = t.Desc });
            head.Children.Add(titles);
            var remove = new Button { Content = "", Style = Style("Btn.Icon"), ToolTip = "Retirer ce service (ses données et ses secrets restent)" };
            remove.Click += (s, e) =>
            {
                _p.Services.Remove(svc);
                Changed(true);
            };
            Grid.SetColumn(remove, 2);
            head.Children.Add(remove);
            body.Children.Add(head);

            var grid = new UniformGrid { Columns = 2 };
            var left = new StackPanel { Margin = new Thickness(0, 0, 8, 0) };
            var right = new StackPanel { Margin = new Thickness(8, 0, 0, 0) };
            grid.Children.Add(left);
            grid.Children.Add(right);

            var name = Field(left, "Nom", svc.Name, "Nom du service dans le réseau du projet. Minuscules, chiffres, tiret.", 70);
            name.LostFocus += (s, e) => Rename(svc, t, name);
            var port = Field(left, "Port hôte", svc.HostPort > 0 ? svc.HostPort.ToString(CultureInfo.InvariantCulture) : "", "Vide : pas de port publié, le service n'est joignable que par les autres services du projet. Port interne : " + t.Port + ".", 70);
            port.TextChanged += (s, e) =>
            {
                svc.HostPort = int.TryParse(port.Text.Trim(), out var v) ? v : port.Text.Trim().Length == 0 ? 0 : -1;
                Changed();
            };
            var cpu = Field(right, "CPU", svc.Cpus.ToString("0.##", CultureInfo.CurrentCulture), "Cœurs au plus, 0,5 pour la moitié d'un cœur. Vide ou 0 : sans limite.", 70);
            cpu.TextChanged += (s, e) =>
            {
                svc.Cpus = double.TryParse(cpu.Text.Trim().Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) && v >= 0 && v <= 64 ? v : 0;
                Changed();
            };
            var mem = Field(right, "Mémoire", svc.MemMb > 0 ? svc.MemMb.ToString(CultureInfo.InvariantCulture) : "", "Mo au plus. Au-delà, le service est arrêté par Docker plutôt que de ralentir tout le poste.", 70);
            mem.TextChanged += (s, e) =>
            {
                svc.MemMb = int.TryParse(mem.Text.Trim(), out var v) && v >= 0 ? Math.Min(v, 262144) : 0;
                Changed();
            };
            body.Children.Add(grid);

            var lan = new CheckBox
            {
                Content = "Ouvert au réseau local (0.0.0.0) au lieu de cette machine seule",
                IsChecked = svc.Lan,
                Margin = new Thickness(0, 8, 0, 0),
                ToolTip = "Les autres appareils du réseau pourront joindre ce port si le pare-feu Windows le laisse passer."
            };
            lan.Click += (s, e) =>
            {
                svc.Lan = lan.IsChecked == true;
                Changed();
            };
            body.Children.Add(lan);

            return new Border { Background = (Brush)FindResource("B.PanelHi"), CornerRadius = new CornerRadius(8), Padding = new Thickness(10, 8, 10, 10), Margin = new Thickness(0, 6, 0, 0), Child = body };
        }

        /// <summary>Renommer un service renomme ses variables dans le .env : ses secrets le suivent au lieu d'être régénérés.</summary>
        private void Rename(ComposeService svc, SvcTemplate t, TextBox box)
        {
            var name = box.Text.Trim().ToLowerInvariant();
            if (name == svc.Name)
            {
                return;
            }
            if (!ComposeKit.IsValidName(name) || _p.Services.Any(o => o != svc && o.Name == name))
            {
                Toast.Show("Nom refusé ou déjà pris dans le projet.", ToastKind.Error);
                box.Text = svc.Name;
                return;
            }
            var values = t.Vars.Select(v => _env.TryGetValue(ComposeKit.VarName(svc, v), out var x) ? x : null).ToList();
            foreach (var v in t.Vars)
            {
                _env.Remove(ComposeKit.VarName(svc, v));
            }
            svc.Name = name;
            for (var i = 0; i < t.Vars.Length; i++)
            {
                if (values[i] != null)
                {
                    _env[ComposeKit.VarName(svc, t.Vars[i])] = values[i];
                }
            }
            _env = ComposeKit.Complete(_p, _env);
            if (t.Volumes.Any(v => !v.StartsWith("./", StringComparison.Ordinal)))
            {
                Toast.Show("Le volume de données prend le nouveau nom : l'ancien reste sur la machine, inutilisé.", ToastKind.Warn);
            }
            _envDirty = true;
            Changed(true);
            ShowEnv();
        }

        // ---------- Secrets ----------

        private string EnvFilePath => Path.Combine(_folder, ".env");

        private void ShowEnv()
        {
            EnvBox.Children.Clear();
            if (_folder == null)
            {
                return;
            }

            var writers = ExposedFolder();
            if (writers.Count > 0)
            {
                EnvBox.Children.Add(Card("Dossier modifiable par d'autres comptes", string.Join(", ", writers.Take(5)) + ". Ils pourraient réécrire le fichier Compose que Docker exécute avec des droits d'administrateur.", "B.BadSoft"));
                EnvBox.Children.Add(Knob("Fermer le dossier du projet aux autres comptes", (s, e) => SealFolder(), "Btn", 0));
            }
            var others = ComposeFiles.OtherReaders(EnvFilePath);
            if (others.Count > 0)
            {
                EnvBox.Children.Add(Card(".env lisible par d'autres comptes", string.Join(", ", others.Take(5)) + ". Refermez-le : seuls vous et le système le liront.", "B.BadSoft"));
                EnvBox.Children.Add(Knob("Refermer les droits du .env et de secrets/", (s, e) => Reseal(), "Btn", 0));
            }
            if (File.Exists(EnvFilePath) && !ComposeFiles.Ignored(_folder))
            {
                EnvBox.Children.Add(Card(".env absent du .gitignore", "Un « git add . » l'enverrait dans le dépôt avec tous les mots de passe.", "B.WarnSoft"));
                EnvBox.Children.Add(Knob("Ajouter .env et secrets/ au .gitignore", (s, e) =>
                {
                    if (!AllowWrites())
                    {
                        return;
                    }
                    try
                    {
                        ComposeFiles.EnsureIgnored(_folder);
                    }
                    catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                    {
                        Toast.Show(ex.Message, ToastKind.Error);
                    }
                    ShowEnv();
                    ShowSide();
                }, "Btn", 0));
            }

            var required = _p != null ? ComposeKit.Variables(_p) : new List<KeyValuePair<string, VarKind>>();
            var keys = required.Select(v => v.Key).Concat(_env.Keys).Distinct().ToList();
            if (keys.Count == 0)
            {
                EnvBox.Children.Add(Note("Aucune variable. Ajoutez des services, ou une variable ci-dessous.", "T.Sub", 8));
            }
            foreach (var key in keys)
            {
                var kind = required.Where(v => v.Key == key).Select(v => (VarKind?)v.Value).FirstOrDefault();
                EnvBox.Children.Add(EnvRow(key, kind, kind != null));
            }

            EnvBox.Children.Add(Note("Ajouter une variable", "T.Label", 14));
            var add = new StackPanel();
            var k = Field(add, "Nom", "", "Lettres, chiffres et souligné, sans commencer par un chiffre.", 70);
            var val = Field(add, "Valeur", "", "Laissez vide pour un nom contenant PASS, SECRET, TOKEN ou KEY : Vigie tire un secret aléatoire.", 70);
            EnvBox.Children.Add(add);
            EnvBox.Children.Add(Buttons(
                Knob("Ajouter", (s, e) =>
                {
                    var key = k.Text.Trim();
                    if (!ComposeKit.IsValidKey(key))
                    {
                        Toast.Show("Nom refusé : lettres, chiffres et souligné, sans commencer par un chiffre.", ToastKind.Error);
                        return;
                    }
                    if (_env.Count >= 500)
                    {
                        return;
                    }
                    _env[key] = val.Text.Length == 0 && ComposeKit.IsSecretKey(key) ? ComposeKit.NewSecret() : ComposeKit.Clean(val.Text);
                    Changed(false, true);
                    ShowEnv();
                }, "Btn", 0),
                Knob("Régénérer les secrets faibles", (s, e) => RegenerateWeak(), "Btn", 0)));
            EnvBox.Children.Add(Note("Un mot de passe changé ici ne change pas celui d'une base déjà créée : la base garde l'ancien jusqu'à ce que son volume soit recréé ou que vous le changiez dans la base.", "T.Label", 10));
        }

        private UIElement EnvRow(string key, VarKind? kind, bool required)
        {
            var secret = kind == VarKind.Secret || kind == null && ComposeKit.IsSecretKey(key);
            _env.TryGetValue(key, out var value);
            value = value ?? "";
            var row = new StackPanel { Margin = new Thickness(0, 6, 0, 0) };
            var g = new Grid();
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(210) });
            g.ColumnDefinitions.Add(new ColumnDefinition());
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            g.Children.Add(new TextBlock { Text = key, Style = Style("T.Mono"), FontSize = 12, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, ToolTip = key });

            var visible = !secret || _shown.Contains(key);
            var box = new TextBox
            {
                Text = visible ? value : value.Length == 0 ? "" : new string('•', 12),
                IsReadOnly = !visible,
                FontFamily = (FontFamily)FindResource("FontMono"),
                FontSize = 12,
                ToolTip = visible ? null : "Masqué : cliquez sur l'œil pour le voir et le modifier."
            };
            Grid.SetColumn(box, 1);
            g.Children.Add(box);
            var weak = secret ? ComposeKit.WeakReason(value) : null;
            var warn = Note(weak != null ? "Secret " + weak + "." : "", "T.Label", 2);
            warn.Foreground = (Brush)FindResource("B.Warn");
            warn.Visibility = weak != null ? Visibility.Visible : Visibility.Collapsed;
            if (visible)
            {
                box.TextChanged += (s, e) =>
                {
                    _env[key] = ComposeKit.Clean(box.Text);
                    var why = secret ? ComposeKit.WeakReason(_env[key]) : null;
                    warn.Text = why != null ? "Secret " + why + "." : "";
                    warn.Visibility = why != null ? Visibility.Visible : Visibility.Collapsed;
                    Changed(false, true);
                };
            }

            var tools = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(4, 0, 0, 0) };
            if (secret)
            {
                tools.Children.Add(Icon(visible ? "" : "", visible ? "Masquer" : "Afficher et modifier", () =>
                {
                    if (!_shown.Remove(key))
                    {
                        _shown.Add(key);
                    }
                    ShowEnv();
                }));
                tools.Children.Add(Icon("", "Nouveau secret aléatoire de 32 signes", () =>
                {
                    _env[key] = ComposeKit.NewSecret();
                    Changed(false, true);
                    ShowEnv();
                }));
            }
            if (!required)
            {
                tools.Children.Add(Icon("", "Retirer cette variable", () =>
                {
                    _env.Remove(key);
                    _shown.Remove(key);
                    Changed(false, true);
                    ShowEnv();
                }));
            }
            Grid.SetColumn(tools, 2);
            g.Children.Add(tools);
            row.Children.Add(g);
            row.Children.Add(warn);
            return row;
        }

        private static Button Icon(string glyph, string tip, Action click)
        {
            var b = new Button { Content = glyph, Style = Style("Btn.Icon"), ToolTip = tip };
            b.Click += (s, e) => click();
            return b;
        }

        private void RegenerateWeak()
        {
            var keys = _env.Keys.Where(k => (_p != null && ComposeKit.Variables(_p).Any(v => v.Key == k && v.Value == VarKind.Secret) || ComposeKit.IsSecretKey(k)) && ComposeKit.WeakReason(_env[k]) != null).ToList();
            if (_p != null)
            {
                keys.AddRange(ComposeKit.Variables(_p).Where(v => v.Value == VarKind.Secret && !_env.ContainsKey(v.Key)).Select(v => v.Key));
            }
            if (keys.Count == 0)
            {
                Toast.Show("Aucun secret faible ou vide.", ToastKind.Info);
                return;
            }
            foreach (var k in keys)
            {
                _env[k] = ComposeKit.NewSecret();
            }
            Toast.Show(keys.Count + (keys.Count > 1 ? " secrets régénérés" : " secret régénéré") + " : enregistrez pour les écrire.", ToastKind.Success);
            Changed(false, true);
            ShowEnv();
        }

        /// <summary>Comptes qui peuvent modifier le dossier ou le fichier Compose, en dehors de soi, du système et des administrateurs.</summary>
        private List<string> ExposedFolder()
        {
            if (_folder == null || !Directory.Exists(_folder))
            {
                return new List<string>();
            }
            var compose = ComposeFiles.ComposePath(_folder);
            return ComposeFiles.OtherWriters(_folder).Concat(compose != null ? ComposeFiles.OtherWriters(compose) : new List<string>()).Distinct().ToList();
        }

        private void SealFolder()
        {
            if (!AllowWrites())
            {
                return;
            }
            try
            {
                Directory.SetAccessControl(_folder, VmKeys.SealedFolder());
                var compose = ComposeFiles.ComposePath(_folder);
                if (compose != null && ComposeFiles.OtherWriters(compose).Count > 0)
                {
                    ComposeFiles.Seal(compose);
                }
                Journal.Note("Dossier du projet " + ProjectName + " fermé aux autres comptes", _folder, JournalLevel.Success);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is InvalidOperationException)
            {
                Toast.Show("Impossible de fermer le dossier : " + ex.Message, ToastKind.Error);
            }
            ShowEnv();
            ShowSide();
        }

        private void Reseal()
        {
            if (!AllowWrites())
            {
                return;
            }
            try
            {
                ComposeFiles.Seal(EnvFilePath);
                var dir = Path.Combine(_folder, "secrets");
                if (Directory.Exists(dir))
                {
                    Directory.SetAccessControl(dir, VmKeys.SealedFolder());
                    foreach (var f in Directory.GetFiles(dir))
                    {
                        ComposeFiles.Seal(f);
                    }
                }
                Journal.Note("Droits refermés sur les secrets du projet " + ProjectName, _folder, JournalLevel.Success);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is InvalidOperationException)
            {
                Toast.Show("Impossible de refermer : " + ex.Message, ToastKind.Error);
            }
            ShowEnv();
            ShowSide();
        }

        // ---------- Fichiers ----------

        private void OnFileChoice(object s, SelectionChangedEventArgs e) => ShowFile();

        /// <summary>Aperçu de ce qui sera écrit, jamais le .env : ses valeurs restent dans l'onglet Secrets, masquées.</summary>
        private void ShowFile()
        {
            if (_folder == null || FileView == null)
            {
                return;
            }
            var name = FileChoice.SelectedItem as string ?? GeneratedFiles[0];
            string text;
            if (_p != null)
            {
                try
                {
                    text = name switch
                    {
                        "docker-compose.yml" => ComposeKit.Compose(_p),
                        "Makefile" => ComposeKit.Makefile(_p),
                        ".env.example" => ComposeKit.EnvFile(_p, _env, true),
                        _ => ComposeFiles.Read(Path.Combine(_folder, ".gitignore")) ?? ComposeKit.GitIgnore
                    };
                }
                catch (ArgumentException ex)
                {
                    text = "Aperçu impossible : " + ex.Message;
                }
                FileNote.Text = _dirty ? "Aperçu de ce qui sera écrit à l'enregistrement" : "Tel qu'enregistré";
            }
            else
            {
                var file = name == "docker-compose.yml" ? ComposeFiles.ComposePath(_folder) : Path.Combine(_folder, name);
                text = ComposeFiles.Read(file) ?? "Fichier absent de ce dossier.";
                FileNote.Text = "Lecture seule : fichier écrit à la main";
            }
            FileView.Text = text.Replace("\r\n", "\n").Replace("\n", Environment.NewLine);
        }

        // ---------- Enregistrement ----------

        private static bool AllowWrites()
        {
            if (Wsl.WritesAllowed)
            {
                return true;
            }
            Toast.Show("Mode Fantôme actif : Vigie n'écrit rien sur le disque, cette action est désactivée.", ToastKind.Warn);
            return false;
        }

        private void OnSave(object s, RoutedEventArgs e) => Save();

        private bool Save()
        {
            if (_folder == null || !AllowWrites())
            {
                return false;
            }
            if (_p != null && (_p.Services.Any(x => !ComposeKit.IsValidName(x.Name)) || _p.Services.GroupBy(x => x.Name).Any(g => g.Count() > 1)))
            {
                Toast.Show("Deux services portent le même nom, ou un nom est refusé.", ToastKind.Error);
                return false;
            }
            try
            {
                if (_p != null)
                {
                    _env = ComposeKit.Complete(_p, _env);
                    ComposeFiles.Save(_folder, _p, _env);
                }
                else
                {
                    ComposeFiles.SaveEnv(_folder, null, _env);
                }
                ComposeFiles.Remember(_folder);
                Journal.Note("Projet Compose " + ProjectName + " enregistré", _folder, JournalLevel.Success);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is ArgumentException || ex is InvalidOperationException)
            {
                Toast.Show("Enregistrement impossible : " + ex.Message, ToastKind.Error);
                return false;
            }
            _dirty = _envDirty = false;
            ShowAll();
            Toast.Show("Projet enregistré : .env et secrets lisibles par vous seul.", ToastKind.Success);
            return true;
        }

        // ---------- Lancement et contrôle ----------

        private List<Finding> Findings()
        {
            var list = _p != null ? ComposeKit.Analyze(_p, _env, Telemetry.RamTotal, _target == "host" ? _busy : null) : new List<Finding>();
            if (_folder == null)
            {
                return list;
            }
            var compose = ComposeFiles.ComposePath(_folder);
            if (_p == null && compose != null)
            {
                var inline = ComposeFiles.InlineSecrets(ComposeFiles.Read(compose));
                if (inline.Count > 0)
                {
                    list.Add(new Finding { Level = FindingLevel.Warn, Title = "Secrets en clair dans le fichier Compose", Text = string.Join(", ", inline.Take(6)) + ". Déplacez-les dans le .env et écrivez ${NOM} à leur place." });
                }
                foreach (var e in _env.Where(e => ComposeKit.IsSecretKey(e.Key)))
                {
                    if (ComposeKit.WeakReason(e.Value) is string why)
                    {
                        list.Add(new Finding { Level = FindingLevel.Warn, Title = e.Key + " faible", Text = "Secret " + why + "." });
                    }
                }
            }
            if (ExposedFolder().Count > 0)
            {
                list.Add(new Finding { Level = FindingLevel.Block, Title = "Dossier modifiable par d'autres comptes", Text = "Fermez-le dans l'onglet Secrets avant de lancer : Docker exécute le fichier Compose avec des droits d'administrateur." });
            }
            if (ComposeFiles.OtherReaders(EnvFilePath).Count > 0)
            {
                list.Add(new Finding { Level = FindingLevel.Block, Title = ".env lisible par d'autres comptes", Text = "Refermez ses droits dans l'onglet Secrets." });
            }
            if (File.Exists(EnvFilePath) && !ComposeFiles.Ignored(_folder))
            {
                list.Add(new Finding { Level = FindingLevel.Warn, Title = ".env absent du .gitignore" });
            }
            return list;
        }

        private void ShowSide()
        {
            Side.Children.Clear();
            _logBox = null;
            if (_folder == null)
            {
                Side.Children.Add(Head("Lancer"));
                Side.Children.Add(Note("Ouvrez ou créez un projet. Il se lance ensuite sur la machine de votre choix : l'hôte avec Docker Desktop, une distribution WSL ou une VM joignable par SSH."));
                return;
            }

            Side.Children.Add(Head("Lancer"));
            var targets = new ComboBox { Margin = new Thickness(0, 6, 0, 0), IsEnabled = _running == null };
            foreach (var m in _machines)
            {
                targets.Items.Add(new ComboBoxItem { Content = m.Name + (m.Kind == EngineKind.Host ? "" : " · " + m.KindText), Tag = m.Key });
            }
            targets.SelectedIndex = Math.Max(0, _machines.FindIndex(m => m.Key == _target));
            targets.SelectionChanged += (s, e) =>
            {
                if (targets.SelectedItem is ComboBoxItem item)
                {
                    _target = (string)item.Tag;
                }
                ShowSide();
            };
            Side.Children.Add(targets);
            var target = _machines.FirstOrDefault(m => m.Key == _target) ?? HostRef;
            if (target.Kind == EngineKind.Vm)
            {
                Side.Children.Add(Note("Le dossier est copié par SSH dans ~/vigie-projets/" + ProjectName + " sur la VM, .env et secrets compris, refermés pour son seul compte.", "T.Label"));
            }
            else if (target.Kind == EngineKind.Wsl)
            {
                Side.Children.Add(Note("Lancé depuis le dossier Windows, vu par la distribution sous /mnt.", "T.Label"));
            }

            var busy = _running != null;
            Button Verb(string label, string verb, string style = "Btn")
            {
                var b = Knob(label, (s, e) => _ = Run(verb), style, 0);
                b.IsEnabled = !busy;
                return b;
            }
            Side.Children.Add(Buttons(Verb("Démarrer", "up", "Btn.Primary"), Verb("Arrêter", "down"), Verb("Redémarrer", "restart")));
            Side.Children.Add(Buttons(Verb("Images", "pull"), Verb("Vérifier", "config"), Verb("État", "ps")));
            if (busy)
            {
                Side.Children.Add(Knob("Interrompre « " + _running + " »", (s, e) => _run?.Cancel(), "Btn.Danger"));
            }

            if (_log.Length > 0 || busy)
            {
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
                    Margin = new Thickness(0, 8, 0, 0)
                };
                Side.Children.Add(_logBox);
                _logBox.ScrollToEnd();
            }

            Side.Children.Add(Note("Contrôle", "T.Label", 14));
            var findings = Findings();
            if (findings.Count == 0)
            {
                Side.Children.Add(Card("Rien à signaler", "Images épinglées, secrets hors du fichier Compose, ports limités, ressources bornées.", "B.GoodSoft"));
            }
            foreach (var f in findings.OrderByDescending(f => f.Level))
            {
                Side.Children.Add(Card(f.Title, f.Text, f.Level == FindingLevel.Block ? "B.BadSoft" : f.Level == FindingLevel.Warn ? "B.WarnSoft" : "B.PanelHi"));
            }

            if (_p != null)
            {
                Side.Children.Add(Note("Sans Vigie, le Makefile du dossier fait la même chose : make up, make logs, make backup… (make sous WSL, Linux ou macOS).", "T.Label", 8));
            }
        }

        private void Append(string line)
        {
            if (_log.Length > 200000)
            {
                return;
            }
            _log.AppendLine(DockerPanel.Trim(line));
            if (_logBox == null)
            {
                return;
            }
            _logBox.AppendText(DockerPanel.Trim(line) + Environment.NewLine);
            _logBox.ScrollToEnd();
        }

        private async Task Run(string verb)
        {
            if (_running != null || _folder == null)
            {
                return;
            }
            var target = _machines.FirstOrDefault(m => m.Key == _target) ?? HostRef;
            var name = ProjectName;
            if (!ComposeKit.IsValidName(name))
            {
                Toast.Show("Nom de projet refusé : renommez le dossier en minuscules, chiffres et tirets.", ToastKind.Error);
                return;
            }

            if (_dirty || _envDirty)
            {
                if (!await Dlg.Confirm("Enregistrer d'abord", "Le projet a des changements non enregistrés. Ils seront écrits avant de lancer « " + verb + " ».", "Enregistrer et lancer", Risk.Caution))
                {
                    return;
                }
                if (!Save())
                {
                    return;
                }
            }
            if (verb == "up" && Findings().FirstOrDefault(f => f.Level == FindingLevel.Block) is Finding block)
            {
                Toast.Show("Lancement bloqué : " + block.Title + ".", ToastKind.Error);
                return;
            }
            if (verb == "down" && !await Dlg.Confirm("Arrêter le projet", "Les conteneurs et réseaux du projet " + name + " seront retirés de " + target.Name + ". Les volumes, donc les données, restent.", "Arrêter", Risk.Caution))
            {
                return;
            }

            _run = new CancellationTokenSource();
            _running = verb;
            _log.Clear();
            ShowSide();
            var dispatcher = Dispatcher;
            ShResult r;
            try
            {
                r = await ComposeFiles.Run(target, _folder, name, verb, line => dispatcher.BeginInvoke(new Action(() => Append(line))), _run.Token);
            }
            catch (ArgumentException ex)
            {
                r = new ShResult { Code = 1, Err = ex.Message };
            }
            finally
            {
                _run.Dispose();
                _run = null;
                _running = null;
            }
            // Laisse passer les dernières lignes reçues avant de conclure.
            await dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.Background);
            if (r.Err.Length > 0)
            {
                foreach (var l in r.Err.Replace("\r", "").Split('\n').Where(l => l.Length > 0).Take(200))
                {
                    Append(l);
                }
            }
            Append(r.Canceled ? "Interrompu." : r.Ok ? "Terminé." : "Échec (code " + r.Code + ").");
            Journal.Note("Compose " + verb + " " + name + " sur " + target.Name, _log.ToString(), r.Ok ? JournalLevel.Success : JournalLevel.Error);
            if (!r.Ok && !r.Canceled)
            {
                Toast.Show("Compose " + verb + " a échoué : voir le journal à droite.", ToastKind.Error);
            }
            else if (r.Ok && verb == "up")
            {
                Toast.Show("Projet " + name + " démarré sur " + target.Name + ". L'onglet Docker le montre sur la carte.", ToastKind.Success);
            }
            await RefreshBusy();
            ShowSide();
        }
    }
}

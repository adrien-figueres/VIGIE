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
using static Vigie.Views.Pages.PanelKit;

namespace Vigie.Views.Pages
{
    /// <summary>
    /// Création d'une VM pas à pas : système, ressources, stockage et réseau, résumé, puis téléchargement vérifié, disque, démarrage
    /// et, pour une image cloud, premier démarrage suivis tâche par tâche. Le parent ouvre l'écran de la VM à la fin.
    /// </summary>
    public partial class VmWizard : UserControl
    {
        private const string VerifyNote = "L'empreinte prouve que le fichier est celui publié par le site officiel. Vigie ne contrôle pas sa signature GPG.";
        private const string CloudNote = "Image contrôlée par son empreinte officielle. La VM se configure seule : compte vigie sans mot de passe, accès par la clé propre à cette VM.";
        private const int MinCloudDiskGb = 12;
        private List<string> _names = new List<string>();
        private List<VmSwitch> _switches = new List<VmSwitch>();
        private StepWizard _view;
        private OsEntry _os;
        private string _name, _folder = HyperV.DefaultFolder(), _iso;
        private int _cores, _memory, _disk;
        private VmSwitch _switch;
        private bool _nameTouched;
        private string _image;
        private Guid? _id;

        /// <summary>Disposition XKB voulue dans la VM (« fr »), ou null pour le QWERTY US des images.</summary>
        private string _keyboard;
        private static readonly string HostKeyboard = VmClipboard.HostXkb();

        /// <summary>La VM existe et a démarré : le parent affiche son écran.</summary>
        public event Action<Guid> Created;
        public event Action Closed;

        private static System.Windows.Style S(string key) => PanelKit.Style(key);

        public VmWizard()
        {
            InitializeComponent();
        }

        /// <summary>Prépare un nouvel assistant. Les noms existants servent à refuser un doublon, que Hyper-V accepterait.</summary>
        public async Task Prepare(IEnumerable<string> existing)
        {
            _names = existing.ToList();
            _switches = await HyperV.Switches();
            _switches.Add(new VmSwitch { Name = "Aucun réseau" });
            _switch = _switches.FirstOrDefault(x => x.Name == "Default Switch") ?? _switches.Last();
            _id = null;
            _image = _iso = null;
            _nameTouched = false;
            _folder = HyperV.DefaultFolder();
            _keyboard = HostKeyboard == "us" ? null : HostKeyboard;
            Use(OsCatalog.All.FirstOrDefault(o => o.Id == "ubuntu") ?? OsCatalog.All.First());

            var steps = new List<WizardStep>
            {
                new WizardStep { Title = "Système", Hint = "Chaque image vient du site officiel de son système, son empreinte est contrôlée avant toute utilisation.", Build = SystemPage, Validate = () => _os == null ? "Choisissez un système." : null, Summary = () => _os?.Title },
                new WizardStep { Title = "Ressources", Hint = "Valeurs conseillées pour ce système. La mémoire est réservée à la VM tant qu'elle tourne.", Build = ResourcesPage, Validate = CheckResources, Summary = () => _name + " · " + _cores + " vCPU · " + _memory + " Go · " + _disk + " Go" },
                new WizardStep { Title = "Stockage et réseau", Hint = "Où ranger le disque de la VM, et à quel réseau la brancher.", Build = StoragePage, Validate = CheckStorage, Summary = () => _switch?.Name + " · " + _folder },
                new WizardStep { Title = "Résumé", Hint = "Relisez avant de lancer. Chaque tâche est suivie à droite et tracée dans la Boîte noire.", Build = SummaryPage }
            };
            _view = new StepWizard("Nouvelle machine virtuelle", "Assistant pas à pas : système, ressources, stockage et réseau.", steps, Plan, "Créer et démarrer", true) { DoneText = "Ouvrir l'écran de la VM" };
            _view.Closed += () =>
            {
                if (_id is Guid id && _view.IsFinished)
                {
                    Created?.Invoke(id);
                }
                else
                {
                    Closed?.Invoke();
                }
            };
            Host.Content = _view;
        }

        /// <summary>Présélection venue du catalogue du Hangar.</summary>
        public void Pick(OsEntry os)
        {
            if (os == null)
            {
                return;
            }
            Use(os);
            _view?.Redraw();
        }

        /// <summary>Système choisi : nom et ressources conseillées suivent, sauf un nom déjà saisi.</summary>
        private void Use(OsEntry os)
        {
            _os = os;
            if (!_nameTouched)
            {
                _name = UniqueName(os.Title.Split('(')[0].Trim().Replace(" LTS", ""));
            }
            _cores = Math.Min(os.Cores, Environment.ProcessorCount);
            _memory = os.MemoryGb;
            _disk = Math.Max(os.DiskGb, os.Cloud ? MinCloudDiskGb : 4);
        }

        private string UniqueName(string name)
        {
            var candidate = name;
            for (var i = 2; _names.Contains(candidate, StringComparer.OrdinalIgnoreCase) || HyperV.DiskExists((_folder ?? "").Trim(), candidate); i++)
            {
                candidate = name + " " + i;
            }
            return candidate;
        }

        // ---------- Briques ----------

        private static Grid Line(string label, UIElement field, string help = null)
        {
            var g = new Grid { Margin = new Thickness(0, 10, 0, 0) };
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(150) });
            g.ColumnDefinitions.Add(new ColumnDefinition());
            g.Children.Add(new TextBlock { Text = label, Style = S("T.Label"), VerticalAlignment = VerticalAlignment.Center });
            var right = new StackPanel();
            right.Children.Add(field);
            if (help != null)
            {
                right.Children.Add(new TextBlock { Text = help, Style = S("T.Label"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 3, 0, 0) });
            }
            Grid.SetColumn(right, 1);
            g.Children.Add(right);
            return g;
        }

        private static TextBox Text(string value, Action<string> set, double width = double.NaN)
        {
            var b = new TextBox { Text = value ?? "", Width = width, HorizontalAlignment = double.IsNaN(width) ? HorizontalAlignment.Stretch : HorizontalAlignment.Left };
            b.TextChanged += (s, e) => set(b.Text.Trim());
            return b;
        }

        private static int Int(string s) => int.TryParse(s, out var v) ? v : -1;

        private static Border Card(UIElement child, bool on) => new Border
        {
            Style = S("Tile"),
            Padding = new Thickness(10, 7, 10, 7),
            Margin = new Thickness(0, 6, 0, 0),
            Background = (System.Windows.Media.Brush)Application.Current.FindResource(on ? "B.AccentSoft" : "B.PanelHi"),
            Child = child
        };

        // ---------- 1. Système ----------

        private UIElement SystemPage()
        {
            var p = new StackPanel();
            var groups = new[]
            {
                ("Prêtes à l'emploi : rien à installer", OsCatalog.All.Where(o => o.Cloud)),
                ("Windows : vous fournissez l'ISO de Microsoft", OsCatalog.All.Where(o => o.Boot == VmBoot.Windows)),
                ("Avec installateur : vous installez le système depuis l'écran de la VM", OsCatalog.All.Where(o => !o.Cloud && o.Boot != VmBoot.Windows))
            };
            foreach (var group in groups)
            {
                var list = group.Item2.ToList();
                if (list.Count == 0)
                {
                    continue;
                }
                p.Children.Add(Note(group.Item1, "T.Label", p.Children.Count == 0 ? 0 : 14));
                foreach (var os in list)
                {
                    var g = new Grid();
                    g.Children.Add(new ContentControl { Style = S("OsBadge"), Tag = os.Family, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top });
                    var t = new StackPanel { Margin = new Thickness(44, 0, 0, 0) };
                    t.Children.Add(new TextBlock { Text = os.Title, Style = S("T.Body"), FontWeight = FontWeights.SemiBold });
                    t.Children.Add(new TextBlock { Text = os.Hint, Style = S("T.Label"), TextWrapping = TextWrapping.Wrap });
                    g.Children.Add(t);
                    var r = new RadioButton { GroupName = "os", IsChecked = os == _os, Content = g, Cursor = System.Windows.Input.Cursors.Hand };
                    var pick = os;
                    r.Checked += (s, e) =>
                    {
                        Use(pick);
                        Dispatcher.BeginInvoke(new Action(_view.Redraw));
                    };
                    p.Children.Add(Card(r, os == _os));
                }
            }
            return p;
        }

        // ---------- 2. Ressources ----------

        private UIElement ResourcesPage()
        {
            var p = new StackPanel();
            p.Children.Add(Line("Nom", Text(_name, v =>
            {
                _name = v;
                _nameTouched = true;
            }), "Le nom de la VM dans Hyper-V et celui de son dossier."));
            p.Children.Add(Line("Processeurs", Text(_cores.ToString(), v => _cores = Int(v), 90), "Entre 1 et " + Environment.ProcessorCount + " sur ce poste. Conseillé : " + Math.Min(_os.Cores, Environment.ProcessorCount) + "."));
            p.Children.Add(Line("Mémoire (Go)", Text(_memory.ToString(), v => _memory = Int(v), 90), "Conseillé : " + _os.MemoryGb + " Go. " + HostMemory()));
            p.Children.Add(Line("Disque (Go)", Text(_disk.ToString(), v => _disk = Int(v), 90), "Disque dynamique : il ne prend sur le disque de l'hôte que ce que la VM écrit." + (_os.Cloud ? " Au moins " + MinCloudDiskGb + " Go pour cette image." : "")));
            return p;
        }

        private static string HostMemory() => Telemetry.RamTotal > 0 ? "Ce poste en a " + Math.Round(Telemetry.RamTotal / 1073741824.0) + " Go." : "";

        private string CheckResources()
        {
            if (!HyperV.IsValidLabel(_name) || _name.EndsWith(".", StringComparison.Ordinal))
            {
                return "Nom refusé : lettres, chiffres, espace, point, tiret et souligné uniquement.";
            }
            if (_names.Contains(_name, StringComparer.OrdinalIgnoreCase))
            {
                return "Une VM porte déjà ce nom.";
            }
            if (_cores < 1 || _cores > Environment.ProcessorCount)
            {
                return "Processeurs : entre 1 et " + Environment.ProcessorCount + ".";
            }
            if (_memory < 1 || _memory > 256)
            {
                return "Mémoire : entre 1 et 256 Go.";
            }
            if (_disk < 4 || _disk > 2000)
            {
                return "Disque : entre 4 et 2000 Go.";
            }
            if (_os.Cloud && _disk < MinCloudDiskGb)
            {
                return "Disque : au moins " + MinCloudDiskGb + " Go pour cette image.";
            }
            return null;
        }

        // ---------- 3. Stockage et réseau ----------

        private UIElement StoragePage()
        {
            var p = new StackPanel();
            var folder = new Grid();
            folder.ColumnDefinitions.Add(new ColumnDefinition());
            folder.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var box = Text(_folder, v => _folder = v);
            folder.Children.Add(box);
            var browse = new Button { Content = "Parcourir", Style = S("Btn"), Margin = new Thickness(6, 0, 0, 0) };
            browse.Click += (s, e) =>
            {
                using var d = new System.Windows.Forms.FolderBrowserDialog { SelectedPath = _folder };
                if (d.ShowDialog() == System.Windows.Forms.DialogResult.OK)
                {
                    box.Text = d.SelectedPath;
                }
            };
            Grid.SetColumn(browse, 1);
            folder.Children.Add(browse);
            p.Children.Add(Line("Dossier de la VM", folder, "Un sous-dossier « " + _name + " » y reçoit le disque et la configuration."));

            var net = new ComboBox { ItemsSource = _switches.Select(x => x.Name).ToList(), SelectedIndex = Math.Max(0, _switches.IndexOf(_switch)) };
            net.SelectionChanged += (s, e) =>
            {
                if (net.SelectedIndex >= 0)
                {
                    _switch = _switches[net.SelectedIndex];
                }
            };
            p.Children.Add(Line("Réseau", net, "Default Switch donne Internet à la VM sans l'exposer sur votre réseau local." + (_os.Cloud ? " Cette image en a besoin : Vigie s'y connecte pour finir sa préparation." : "")));

            p.Children.Add(KeyboardLine());

            if (_os.LocalIso)
            {
                var iso = new Grid();
                iso.ColumnDefinitions.Add(new ColumnDefinition());
                iso.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                var isoBox = Text(_iso, v => _iso = v);
                iso.Children.Add(isoBox);
                var pick = new Button { Content = "Parcourir", Style = S("Btn"), Margin = new Thickness(6, 0, 0, 0) };
                pick.Click += (s, e) =>
                {
                    var d = new OpenFileDialog { Title = "Choisir un ISO", Filter = "Image ISO|*.iso" };
                    if (d.ShowDialog() == true)
                    {
                        isoBox.Text = d.FileName;
                    }
                };
                Grid.SetColumn(pick, 1);
                iso.Children.Add(pick);
                p.Children.Add(Line("Fichier ISO", iso, "Vous êtes responsable de l'origine de cet ISO."));
                if (_os.DownloadPage != null)
                {
                    var page = _os.DownloadPage;
                    var ms = Knob("Télécharger chez Microsoft", (s, e) =>
                    {
                        try
                        {
                            Process.Start(new ProcessStartInfo(page) { UseShellExecute = true });
                        }
                        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception || ex is InvalidOperationException)
                        {
                            Toast.Show("Navigateur introuvable.", ToastKind.Warn);
                        }
                    }, "Btn.Ghost", 6);
                    ms.HorizontalAlignment = HorizontalAlignment.Left;
                    ms.Margin = new Thickness(150, 6, 0, 0);
                    p.Children.Add(ms);
                    if (_os.DownloadHelp != null)
                    {
                        var help = Note(_os.DownloadHelp, "T.Label", 4);
                        help.Margin = new Thickness(150, 4, 0, 0);
                        p.Children.Add(help);
                    }
                }
            }
            p.Children.Add(Note(_os.LocalIso ? "" : _os.Cloud ? CloudNote : VerifyNote, "T.Label", 14));
            return p;
        }

        private string KeyboardName() => _keyboard == null ? "QWERTY US" : VmClipboard.HostName() + " (" + _keyboard + ")";

        /// <summary>
        /// Clavier de la VM : posé par cloud-init sur une image, à choisir dans l'installateur sinon. Dans les deux cas il est retenu
        /// pour « Coller dans la VM », qui tape des positions de touches.
        /// </summary>
        private UIElement KeyboardLine()
        {
            var choices = new List<string>();
            if (HostKeyboard != null && HostKeyboard != "us")
            {
                choices.Add(HostKeyboard);
            }
            choices.Add(null);
            var box = new ComboBox
            {
                ItemsSource = choices.Select(c => c == null ? "QWERTY US" : VmClipboard.HostName() + " (" + c + "), comme cet ordinateur").ToList(),
                SelectedIndex = Math.Max(0, choices.IndexOf(_keyboard)),
            };
            box.SelectionChanged += (s, e) =>
            {
                if (box.SelectedIndex >= 0)
                {
                    _keyboard = choices[box.SelectedIndex];
                }
            };
            var help = _os.Cloud
                ? "Posé au premier démarrage. Sert aussi à « Coller dans la VM »."
                : "Choisissez la même disposition dans l'installateur : « Coller dans la VM » tape selon ce clavier.";
            return Line("Clavier", box, help);
        }

        private string CheckStorage()
        {
            _folder = (_folder ?? "").Trim().TrimEnd('\\');
            var bad = HyperV.CheckFolder(_folder);
            if (bad != null)
            {
                return bad;
            }
            if (HyperV.DiskExists(_folder, _name))
            {
                return "Ce dossier contient déjà le disque d'une VM de ce nom : choisissez un autre nom.";
            }
            if (_os.Cloud && _switch?.Id == null)
            {
                return "Cette image a besoin d'un réseau : Vigie s'y connecte pour finir sa préparation.";
            }
            if (_os.LocalIso)
            {
                var iso = (_iso ?? "").Trim();
                if (!iso.EndsWith(".iso", StringComparison.OrdinalIgnoreCase) || !File.Exists(iso))
                {
                    return "Choisissez un fichier ISO existant.";
                }
                if (!HyperV.IsSafePath(iso))
                {
                    return "Chemin de l'ISO refusé : il contient un caractère spécial.";
                }
                _iso = iso;
            }
            return null;
        }

        // ---------- 4. Résumé ----------

        private UIElement SummaryPage()
        {
            var p = new StackPanel();
            var info = new StackPanel();
            info.Children.Add(Row("Système", _os.Title, 140));
            info.Children.Add(Row("Nom", _name, 140));
            info.Children.Add(Row("Ressources", _cores + " vCPU · " + _memory + " Go de mémoire · disque de " + _disk + " Go", 140));
            info.Children.Add(Row("Dossier", Path.Combine(_folder, _name), 140));
            info.Children.Add(Row("Réseau", _switch?.Name ?? "aucun", 140));
            info.Children.Add(Row("Clavier", KeyboardName(), 140));
            if (_os.LocalIso)
            {
                info.Children.Add(Row("ISO", _iso, 140));
            }
            p.Children.Add(Card(info, false));
            p.Children.Add(Note(_os.Cloud
                ? "La VM démarre et se prépare seule : compte « " + CloudSeed.Account + " » sans mot de passe, clé SSH propre à cette VM. Compter quelques minutes, plus le téléchargement la première fois."
                : _os.LocalIso ? "La VM démarre sur l'ISO : l'installation se fait ensuite depuis son écran."
                : "L'ISO officiel est téléchargé et vérifié, puis la VM démarre dessus : l'installation se fait depuis son écran.", "T.Label", 12));
            return p;
        }

        // ---------- Mise en place ----------

        private VmSpec Spec() => new VmSpec
        {
            Name = _name, Folder = _folder, Iso = _os.LocalIso ? _iso : null, Cores = _cores, MemoryGb = _memory, DiskGb = _disk,
            Switch = _switch?.Id, Boot = _os.Boot
        };

        private List<WizardTask> Plan()
        {
            var os = _os;
            var spec = Spec();
            var tasks = new List<WizardTask>();
            if (!os.LocalIso)
            {
                tasks.Add(new WizardTask
                {
                    Title = os.Cloud ? "Télécharger l'image officielle" : "Télécharger l'ISO officiel",
                    Hint = "Depuis le site de " + os.Title.Split('(')[0].Trim() + ", empreinte contrôlée. Un fichier déjà dans le Hangar n'est pas retéléchargé.",
                    Run = async r =>
                    {
                        var clock = Stopwatch.StartNew();
                        var last = TimeSpan.Zero;
                        var progress = new Progress<(long Got, long Total)>(x =>
                        {
                            if (x.Total > 0)
                            {
                                r.Progress.Report((double)x.Got / x.Total);
                            }
                            if (clock.Elapsed - last < TimeSpan.FromSeconds(1))
                            {
                                return;
                            }
                            last = clock.Elapsed;
                            var rate = x.Got / Math.Max(clock.Elapsed.TotalSeconds, 0.1);
                            r.Log(Fmt.Size(x.Got) + (x.Total > 0 ? " sur " + Fmt.Size(x.Total) : "") + ", " + Fmt.Rate(rate));
                        });
                        // Une image cloud n'est que lue pour produire le disque : elle reste dans le Hangar, même sur un disque amovible.
                        var file = await Hangar.GetIso(os, os.Cloud ? null : spec.Folder, r.Log, r.Ct, progress);
                        if (os.Cloud)
                        {
                            _image = file;
                        }
                        else
                        {
                            _iso = file;
                        }
                        r.Log("Fichier vérifié : " + Path.GetFileName(file));
                        return null;
                    }
                });
            }
            tasks.Add(new WizardTask
            {
                Title = os.Cloud ? "Créer le disque et la VM" : "Créer la VM",
                Hint = os.Cloud ? "L'image devient un disque de " + _disk + " Go, puis la VM est créée avec sa clé SSH." : "Disque de " + _disk + " Go et VM Hyper-V, quelques secondes.",
                Run = async r =>
                {
                    if (_id != null)
                    {
                        r.Log("VM déjà créée.");
                        return null;
                    } // reprise après un échec plus loin
                    var s = Spec();
                    if (!os.LocalIso)
                    {
                        s.Iso = os.Cloud ? null : _iso;
                    }
                    var id = os.Cloud ? await CloudVm.Create(s, _image, r.Log, r.Progress, r.Ct, _keyboard) : await HyperV.Create(s, r.Log);
                    if (id == null)
                    {
                        return "La VM n'a pas pu être créée, voir la Boîte noire.";
                    }
                    _id = id;
                    VmNet.VmEntry(id.Value).Keyboard = (_keyboard == null ? GuestKeyboard.UsQwerty : GuestKeyboard.Host).ToString();
                    VmNet.Save();
                    _names.Add(s.Name);
                    r.Log("VM « " + s.Name + " » créée dans " + Path.Combine(s.Folder, s.Name) + ".");
                    return null;
                }
            });
            tasks.Add(new WizardTask
            {
                Title = "Démarrer la VM",
                Hint = os.Cloud ? "Premier démarrage sur l'image préparée." : "Démarrage sur l'ISO d'installation.",
                Run = async r =>
                {
                    var vm = (await HyperV.List()).FirstOrDefault(v => v.Id == _id);
                    if (vm == null)
                    {
                        return "La VM créée est introuvable dans Hyper-V.";
                    }
                    if (!vm.Off)
                    {
                        r.Log(vm.Name + " tourne.");
                        return null;
                    }
                    if (!await HyperV.Start(vm))
                    {
                        return "La VM n'a pas démarré, voir la Boîte noire.";
                    }
                    if (os.Boot == VmBoot.Windows)
                    {
                        // L'invite « Press any key to boot from CD » passe avant que l'écran de la VM soit ouvert. Au-delà de quelques
                        // secondes, une frappe atteindrait l'installateur lui-même.
                        r.Log("Touche envoyée à la VM pour lancer l'installation de Windows.");
                        await WinSetup.PressKeys(vm.Id, 10);
                    }
                    return null;
                }
            });
            if (os.Cloud)
            {
                tasks.Add(new WizardTask
                {
                    Title = "Préparation automatique",
                    Hint = "Compte « " + CloudSeed.Account + " », clé SSH et nom de la machine posés au premier démarrage : une à trois minutes.",
                    Run = async r =>
                    {
                        r.Log("Attente de la réponse SSH de la VM…");
                        if (!await CloudVm.Finish(_id.Value, CloudVm.WaitSeconds))
                        {
                            return "La VM n'a pas répondu en SSH. Sur un commutateur externe, Vigie peut ne pas trouver son adresse : ouvrez son écran, puis Paquets réessaiera.";
                        }
                        r.Log("Prête : Paquets s'y connecte sans mot de passe.");
                        return null;
                    }
                });
            }
            return tasks;
        }
    }
}

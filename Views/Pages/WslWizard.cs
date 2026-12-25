using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using Vigie.Core;
using Vigie.Core.Virt;
using static Vigie.Views.Pages.PanelKit;

namespace Vigie.Views.Pages
{
    /// <summary>
    /// Installation d'une distribution WSL pas à pas : distribution du catalogue Microsoft, emplacement, options, résumé,
    /// puis vérification de WSL, téléchargement et installation, contrôle et réglages suivis tâche par tâche.
    /// </summary>
    public sealed class WslWizard
    {
        private readonly HashSet<string> _installed;
        private List<WslOnline> _online;
        private bool _loading = true;
        private WslOnline _pick;
        private string _folder = "";
        private bool _custom, _makeDefault, _terminal = true;

        public StepWizard View { get; }

        /// <summary>Distribution installée, une fois la mise en place finie.</summary>
        public string Installed { get; private set; }

        /// <summary>Ouvrir un terminal à la fin, pour que l'utilisateur crée son compte Linux.</summary>
        public bool OpenTerminal => _terminal;

        private static System.Windows.Style S(string key) => PanelKit.Style(key);

        public WslWizard(IEnumerable<string> installed)
        {
            _installed = new HashSet<string>(installed, StringComparer.OrdinalIgnoreCase);
            var steps = new List<WizardStep>
            {
                new WizardStep { Title = "Distribution", Hint = "Catalogue officiel de Microsoft : l'image est téléchargée puis installée par WSL lui-même.", Build = DistroPage, Validate = CheckDistro, Summary = () => _pick?.Title },
                new WizardStep { Title = "Emplacement", Hint = "Le disque virtuel de la distribution grossit avec ce que vous y installez : choisissez un disque qui a de la place.", Build = FolderPage, Validate = CheckFolder, Summary = () => _custom ? _folder : "emplacement par défaut de WSL" },
                new WizardStep { Title = "Options", Hint = "Ce que Vigie fait une fois la distribution installée.", Build = OptionsPage, Summary = () => (_makeDefault ? "par défaut, " : "") + (_terminal ? "terminal à la fin" : "sans terminal") },
                new WizardStep { Title = "Résumé", Hint = "Relisez avant de lancer. Chaque tâche est suivie à droite et tracée dans la Boîte noire.", Build = SummaryPage }
            };
            View = new StepWizard("Nouveau sous-système WSL", "Assistant pas à pas : distribution, emplacement et options.", steps, Plan, "Installer") { DoneText = "Terminer" };
            _ = Load();
        }

        private async System.Threading.Tasks.Task Load()
        {
            var all = await Wsl.Online();
            _online = all.Where(o => !_installed.Contains(o.Name)).ToList();
#if DEBUG
            // Banc d'essai : « --wizard-distro=Debian » choisit une petite distribution plutôt qu'Ubuntu.
            var want = Environment.GetCommandLineArgs().FirstOrDefault(a => a.StartsWith("--wizard-distro=", StringComparison.Ordinal))?.Substring(16);
            _pick ??= _online.FirstOrDefault(o => string.Equals(o.Name, want, StringComparison.OrdinalIgnoreCase));
#endif
            _pick ??= _online.FirstOrDefault(o => o.Name.StartsWith("Ubuntu", StringComparison.OrdinalIgnoreCase)) ?? _online.FirstOrDefault();
            _loading = false;
            View.Redraw();
        }

        private static Border Card(UIElement child, bool on) => new Border
        {
            Style = S("Tile"),
            Padding = new Thickness(10, 7, 10, 7),
            Margin = new Thickness(0, 6, 0, 0),
            Background = (System.Windows.Media.Brush)Application.Current.FindResource(on ? "B.AccentSoft" : "B.PanelHi"),
            Child = child
        };

        private void Later() => View.Dispatcher.BeginInvoke(new Action(View.Redraw));

        // ---------- 1. Distribution ----------

        private UIElement DistroPage()
        {
            var p = new StackPanel();
            if (_loading)
            {
                p.Children.Add(Note("Lecture du catalogue Microsoft…", "T.Body", 0));
                return p;
            }
            if (_online.Count == 0)
            {
                p.Children.Add(Note("Catalogue injoignable, ou toutes ses distributions sont déjà installées. Vérifiez la connexion Internet puis rouvrez l'assistant.", "T.Body", 0));
                return p;
            }
            p.Children.Add(Note(_online.Count + " distributions proposées" + (_installed.Count > 0 ? ", celles déjà installées sont masquées." : "."), "T.Label", 0));
            foreach (var o in _online)
            {
                var g = new Grid();
                g.Children.Add(new ContentControl { Style = S("OsBadge"), Tag = o.Family, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center });
                var t = new StackPanel { Margin = new Thickness(44, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
                t.Children.Add(new TextBlock { Text = o.Title, Style = S("T.Body"), FontWeight = FontWeights.SemiBold });
                t.Children.Add(new TextBlock { Text = o.Name, Style = S("T.Label") });
                g.Children.Add(t);
                var r = new RadioButton { GroupName = "distro", IsChecked = o == _pick, Content = g, Cursor = System.Windows.Input.Cursors.Hand };
                var pick = o;
                r.Checked += (s, e) =>
                {
                    _pick = pick;
                    if (_custom)
                    {
                        _folder = Suggest();
                    }
                    Later();
                };
                p.Children.Add(Card(r, o == _pick));
            }
            return p;
        }

        private string CheckDistro()
        {
            if (_loading)
            {
                return "Le catalogue est encore en lecture.";
            }
            if (_pick == null)
            {
                return "Choisissez une distribution.";
            }
            if (!Wsl.IsValidName(_pick.Name))
            {
                return "Nom de distribution refusé.";
            }
            return null;
        }

        // ---------- 2. Emplacement ----------

        private string Suggest()
        {
            var root = DriveInfo.GetDrives().Where(d => d.IsReady && d.DriveType == DriveType.Fixed && !string.Equals(d.Name, Path.GetPathRoot(Environment.SystemDirectory), StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(d => d.AvailableFreeSpace).FirstOrDefault()?.Name ?? Path.GetPathRoot(Environment.SystemDirectory);
            return Path.Combine(root, "WSL", _pick?.Name ?? "Distribution");
        }

        private UIElement FolderPage()
        {
            var p = new StackPanel();
            var def = new RadioButton { GroupName = "where", IsChecked = !_custom, Content = Choice("Emplacement par défaut de WSL", "Dans votre profil, sur le disque système. Simple, mais le disque C: se remplit avec la distribution.") };
            def.Checked += (s, e) =>
            {
                _custom = false;
                Later();
            };
            p.Children.Add(Card(def, !_custom));
            var own = new RadioButton { GroupName = "where", IsChecked = _custom, Content = Choice("Dossier choisi", "Conseillé si un autre disque a plus de place.") };
            own.Checked += (s, e) =>
            {
                _custom = true;
                if (string.IsNullOrEmpty(_folder))
                {
                    _folder = Suggest();
                }
                Later();
            };
            p.Children.Add(Card(own, _custom));
            if (_custom)
            {
                var g = new Grid { Margin = new Thickness(0, 10, 0, 0) };
                g.ColumnDefinitions.Add(new ColumnDefinition());
                g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                var box = new TextBox { Text = _folder };
                box.TextChanged += (s, e) => _folder = box.Text.Trim();
                g.Children.Add(box);
                var browse = new Button { Content = "Parcourir", Style = S("Btn"), Margin = new Thickness(6, 0, 0, 0) };
                browse.Click += (s, e) =>
                {
                    using var d = new System.Windows.Forms.FolderBrowserDialog { SelectedPath = Directory.Exists(_folder) ? _folder : Path.GetPathRoot(_folder ?? "C:\\") };
                    if (d.ShowDialog() == System.Windows.Forms.DialogResult.OK)
                    {
                        box.Text = Path.Combine(d.SelectedPath, _pick?.Name ?? "Distribution");
                    }
                };
                Grid.SetColumn(browse, 1);
                g.Children.Add(browse);
                p.Children.Add(g);
                var free = Free(_folder);
                p.Children.Add(Note("Chemin local complet, par exemple D:\\WSL\\Ubuntu. Le dossier est créé s'il n'existe pas." + (free != null ? " Libre sur ce disque : " + free + "." : ""), "T.Label", 4));
            }
            return p;
        }

        private static StackPanel Choice(string title, string text)
        {
            var p = new StackPanel();
            p.Children.Add(new TextBlock { Text = title, Style = S("T.Body"), FontWeight = FontWeights.SemiBold });
            p.Children.Add(new TextBlock { Text = text, Style = S("T.Label"), TextWrapping = TextWrapping.Wrap });
            return p;
        }

        private static string Free(string folder)
        {
            try
            {
                var root = Path.GetPathRoot(folder ?? "");
                if (string.IsNullOrEmpty(root))
                {
                    return null;
                }
                var d = new DriveInfo(root);
                return d.IsReady ? Fmt.Size(d.AvailableFreeSpace) : null;
            }
            catch (Exception ex) when (ex is ArgumentException || ex is IOException || ex is UnauthorizedAccessException)
            {
                return null;
            }
        }

        private string CheckFolder()
        {
            if (!_custom)
            {
                return null;
            }
            _folder = (_folder ?? "").Trim().TrimEnd('\\');
            if (_folder.Length == 0)
            {
                return "Indiquez le dossier, ou gardez l'emplacement par défaut.";
            }
            var bad = Wsl.FolderProblem(_folder);
            if (bad != null)
            {
                return bad;
            }
            if (Directory.Exists(_folder) && Directory.EnumerateFileSystemEntries(_folder).Any())
            {
                return "Ce dossier n'est pas vide : choisissez-en un nouveau, WSL y crée son disque virtuel.";
            }
            return null;
        }

        // ---------- 3. Options ----------

        private UIElement OptionsPage()
        {
            var p = new StackPanel();
            var def = new CheckBox { IsChecked = _makeDefault, Content = Choice("En faire la distribution par défaut", "Celle qu'ouvre « wsl » sans argument.") };
            def.Checked += (s, e) => _makeDefault = true;
            def.Unchecked += (s, e) => _makeDefault = false;
            p.Children.Add(Card(def, false));
            var term = new CheckBox { IsChecked = _terminal, Content = Choice("Ouvrir un terminal à la fin (conseillé)", "Le premier lancement demande de créer votre compte Linux et son mot de passe. Ils sont saisis dans le terminal, jamais vus par Vigie.") };
            term.Checked += (s, e) => _terminal = true;
            term.Unchecked += (s, e) => _terminal = false;
            p.Children.Add(Card(term, false));
            return p;
        }

        // ---------- 4. Résumé ----------

        private UIElement SummaryPage()
        {
            var p = new StackPanel();
            var info = new StackPanel();
            info.Children.Add(Row("Distribution", _pick.Title + " (" + _pick.Name + ")", 140));
            info.Children.Add(Row("Emplacement", _custom ? _folder : "par défaut, dans votre profil", 140));
            info.Children.Add(Row("Par défaut", _makeDefault ? "oui" : "non", 140));
            info.Children.Add(Row("À la fin", _terminal ? "terminal pour créer le compte Linux" : "rien de plus", 140));
            p.Children.Add(Card(info, false));
            p.Children.Add(Note("Commande envoyée à WSL", "T.Label", 14));
            p.Children.Add(new TextBox
            {
                Text = "wsl --install " + _pick.Name + " --no-launch" + (_custom ? " --location \"" + _folder + "\"" : ""),
                IsReadOnly = true,
                FontFamily = (System.Windows.Media.FontFamily)Application.Current.FindResource("FontMono"),
                FontSize = 11.5,
                Margin = new Thickness(0, 4, 0, 0)
            });
            p.Children.Add(Note("Durée habituelle : une à cinq minutes selon la connexion.", "T.Label", 10));
            return p;
        }

        // ---------- Mise en place ----------

        private List<WizardTask> Plan()
        {
            var name = _pick.Name;
            var title = _pick.Title;
            var folder = _custom ? _folder : null;
            var tasks = new List<WizardTask>
            {
                new WizardTask
                {
                    Title = "Vérifier WSL",
                    Hint = "WSL activé sur ce poste, nom encore libre.",
                    Run = async r =>
                    {
                        if (!Wsl.WritesAllowed)
                        {
                            return "Mode Fantôme actif : Vigie n'écrit rien.";
                        }
                        var state = await Wsl.Diagnose();
                        if (state != WslState.Ready)
                        {
                            return state == WslState.RebootRequired ? "WSL attend un redémarrage de Windows." : "WSL n'est pas activé : activez-le depuis l'onglet Sous-systèmes WSL.";
                        }
                        if ((await Wsl.List(fresh: true)).Any(d => string.Equals(d.Name, name, StringComparison.OrdinalIgnoreCase)))
                        {
                            return name + " est déjà installée.";
                        }
                        r.Log("WSL prêt.");
                        return null;
                    }
                },
                new WizardTask
                {
                    Title = "Télécharger et installer " + title,
                    Hint = "Image officielle depuis Microsoft, installée par WSL : une à cinq minutes.",
                    Run = async r =>
                    {
                        // Reprise : une installation finie lors d'une tentative précédente n'est pas refaite.
                        if ((await Wsl.List(fresh: true)).Any(d => string.Equals(d.Name, name, StringComparison.OrdinalIgnoreCase)))
                        {
                            r.Log(name + " est déjà installée.");
                            return null;
                        }
                        if (folder != null)
                        {
                            Directory.CreateDirectory(Path.GetDirectoryName(folder) ?? folder);
                        }
                        var res = await Wsl.InstallLogged(name, folder, r.Log, r.Ct);
                        r.Ct.ThrowIfCancellationRequested();
                        if (!res.Ok)
                        {
                            return "WSL a refusé l'installation" + (res.Code != 0 ? " (code " + res.Code + ")" : "") + ", voir la Boîte noire.";
                        }
                        return null;
                    }
                },
                new WizardTask
                {
                    Title = "Vérifier la distribution",
                    Hint = "Elle apparaît dans la liste de WSL, en version 2.",
                    Run = async r =>
                    {
                        var d = (await Wsl.List(fresh: true)).FirstOrDefault(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase));
                        if (d == null)
                        {
                            return name + " n'apparaît pas dans la liste de WSL.";
                        }
                        Installed = d.Name;
                        r.Log(d.Name + " installée, WSL " + d.Version + (d.DiskBytes > 0 ? ", disque de " + Fmt.Size(d.DiskBytes) : "") + ".");
                        return null;
                    }
                }
            };
            if (_makeDefault)
            {
                tasks.Add(new WizardTask
                {
                    Title = "En faire la distribution par défaut",
                    Hint = "wsl --set-default " + name,
                    Run = async r => await Wsl.SetDefault(name) ? null : "WSL a refusé, voir la Boîte noire."
                });
            }
            return tasks;
        }
    }
}

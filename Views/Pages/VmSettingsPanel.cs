using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using Vigie.Core;
using Vigie.Core.Virt;
using static Vigie.Views.Pages.PanelKit;

namespace Vigie.Views.Pages
{
    /// <summary>
    /// Réglages d'une VM : processeur, mémoire et écran. La saisie se fait sur une copie ; le bouton du bas dit si le changement part à
    /// chaud ou s'il faut redémarrer la VM. L'application revient à <see cref="VmPanel"/>, qui gère les écrans ouverts.
    /// </summary>
    public sealed class VmSettingsPanel : UserControl
    {
        private const double LabelWidth = 170;

        /// <summary>Choix de liste : un texte affiché et la valeur Hyper-V correspondante.</summary>
        private sealed class Choice<TValue>
        {
            public Choice(string text, TValue value)
            {
                Text = text;
                Value = value;
            }

            public string Text { get; }
            public TValue Value { get; }

            // Le gabarit de ComboBox du thème affiche la sélection par ToString.
            public override string ToString()
            {
                return Text;
            }
        }

        private readonly TextBlock _title = Head("");
        private readonly TextBlock _state = Note("", "T.Sub", 0);
        private readonly StackPanel _body = new StackPanel { Margin = new Thickness(0, 0, 10, 0) };
        private readonly ScrollViewer _scroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        private readonly StackPanel _findings = new StackPanel { Margin = new Thickness(0, 8, 0, 0) };
        private readonly TextBlock _loading = Note("Lecture des réglages…");
        private readonly Button _applyButton;
        private readonly Button _cancelButton;
        private Guid _machineId;
        private VmRes _current;
        private VmRes _wanted;
        private bool _isApplying;

        public event Action Closed;

        /// <summary>Applique un changement ; vrai s'il est en place. Fourni par le panneau des VM.</summary>
        public Func<VmRes, VmRes, Task<bool>> ApplyChange { get; set; }

        public VmSettingsPanel()
        {
            Grid layout = new Grid { Margin = new Thickness(8) };
            Grid header = new Grid { Margin = new Thickness(0, 0, 0, 8) };
            StackPanel titles = new StackPanel { Margin = new Thickness(0, 0, 90, 0) };
            StackPanel headerButtons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top };
            Button reloadButton = new Button { Content = "", Style = Style("Btn.Icon"), ToolTip = "Relire les réglages dans Hyper-V" };
            Button closeButton = new Button { Content = "", Style = Style("Btn.Icon"), ToolTip = "Fermer" };
            Grid column = new Grid();
            StackPanel footer = new StackPanel();

            layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            layout.RowDefinitions.Add(new RowDefinition());
            layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            titles.Children.Add(_title);
            titles.Children.Add(_state);
            reloadButton.Click += OnReload;
            closeButton.Click += OnClose;
            headerButtons.Children.Add(reloadButton);
            headerButtons.Children.Add(closeButton);
            header.Children.Add(titles);
            header.Children.Add(headerButtons);

            _cancelButton = Knob("Annuler les changements", OnCancel);
            _applyButton = Knob("Appliquer", OnApply, "Btn.Primary");
            footer.Children.Add(_findings);
            footer.Children.Add(Buttons(_cancelButton, _applyButton));

            // Des champs étirés sur tout un grand écran se lisent mal.
            column.ColumnDefinitions.Add(new ColumnDefinition { MaxWidth = 680 });
            column.Children.Add(_body);
            _scroll.Content = column;

            Grid.SetRow(_scroll, 1);
            Grid.SetRow(footer, 2);
            layout.Children.Add(header);
            layout.Children.Add(_scroll);
            layout.Children.Add(footer);
            Content = layout;
        }

        /// <summary>Lit et affiche les réglages de cette VM. Une saisie en cours sur une autre VM est abandonnée.</summary>
        public async Task Open(VmInfo machine)
        {
            _machineId = machine.Id;
            _title.Text = "Réglages de " + machine.Name;
            await Reload();
        }

        private async Task Reload()
        {
            Guid requestedId = _machineId;
            List<VmRes> machines;

            _current = null;
            _wanted = null;
            _state.Text = "";
            _findings.Children.Clear();
            _body.Children.Clear();
            _body.Children.Add(_loading);
            _loading.Text = "Lecture des réglages…";
            UpdateButtons();

            await Task.Run(() => VmTuning.HostThreadsPerCore);
            machines = await HostResources.Read(requestedId);
            if (requestedId != _machineId)
            {
                return; // une autre VM a été ouverte pendant la lecture
            }
            if (machines.Count == 0)
            {
                _loading.Text = "Réglages illisibles : la VM n'existe plus, ou Hyper-V n'a pas répondu. Le détail est dans la Boîte noire.";
                return;
            }

            _current = machines[0];
            ResetEdit();
        }

        private void ResetEdit()
        {
            VmRes suggestion;

            _wanted = _current.Copy();
            // Une VM à mémoire fixe garde des bornes sans objet (jusqu'à 1 To) : on part de bornes proposées si on active la mémoire dynamique.
            if (!_wanted.Dynamic && (_wanted.MaxMb > HostResources.HostMb || _wanted.MaxMb < _wanted.StartupMb))
            {
                suggestion = HostResources.Suggest(_current);
                _wanted.MinMb = suggestion.MinMb;
                _wanted.MaxMb = suggestion.MaxMb;
            }
            ShowFields();
        }

        // ---------- Champs ----------

        private void ShowFields()
        {
            _state.Text = DescribeState();
            _body.Children.Clear();
            ShowProcessor();
            ShowMemory();
            ShowDisplay();
            Review();
        }

        private string DescribeState()
        {
            if (_current.Running)
            {
                return "En marche · " + Fmt.Size(_current.AssignedMb << 20) + " de mémoire attribués";
            }
            if (_current.Off)
            {
                return "Arrêtée : tout se règle librement.";
            }
            return "Enregistrée ou en pause : arrêtez la VM, ou reprenez-la, pour tout régler.";
        }

        private void ShowProcessor()
        {
            List<Choice<int>> threadChoices = new List<Choice<int>>
            {
                new Choice<int>("Comme l'hôte", 0),
                new Choice<int>("1 thread par cœur", 1)
            };
            ComboBox threads;

            if (VmTuning.HostThreadsPerCore > 1 || _current.ThreadsPerCore > 1)
            {
                threadChoices.Add(new Choice<int>("2 threads par cœur", 2));
            }

            _body.Children.Add(Head("Processeur"));
            AddNumber("Processeurs virtuels", _wanted.Cores, "Nombre total de threads vus par la VM, " + HostResources.HostCpus + " au plus. Demande un redémarrage de la VM.", value => _wanted.Cores = value);
            threads = AddChoice("Threads par cœur", threadChoices, _wanted.ThreadsPerCore, value => _wanted.ThreadsPerCore = value);
            threads.ToolTip = "Regroupe les processeurs virtuels par cœur, sans en changer le nombre. Demande un redémarrage de la VM.";
            AddNumber("Limite (%)", _wanted.CpuLimit, "Part maximale de ses processeurs que la VM peut consommer. S'applique à chaud.", value => _wanted.CpuLimit = value);
            AddNumber("Réserve (%)", _wanted.CpuReserve, "Part garantie à la VM, même quand l'hôte est chargé. S'applique à chaud.", value => _wanted.CpuReserve = value);
            AddNumber("Priorité (1 à 10000)", _wanted.CpuWeight, "100 est la valeur normale. Ne joue que si les VM se disputent le processeur. S'applique à chaud.", value => _wanted.CpuWeight = value);
        }

        private void ShowMemory()
        {
            CheckBox dynamicBox = new CheckBox
            {
                Content = "Mémoire dynamique : Hyper-V rend à l'hôte ce que la VM n'utilise pas",
                IsChecked = _wanted.Dynamic,
                Margin = new Thickness(0, 8, 0, 0)
            };
            TextBlock heading = Head("Mémoire");
            TextBox minimumBox;
            TextBox maximumBox;
            TextBox bufferBox;

            heading.Margin = new Thickness(0, 18, 0, 0);
            _body.Children.Add(heading);
            AddNumber("Mémoire (Mo)", _wanted.StartupMb, "Mémoire fixe : change à chaud si l'invité le gère. Mémoire dynamique : quantité donnée au démarrage.", value => _wanted.StartupMb = value);
            _body.Children.Add(dynamicBox);
            minimumBox = AddNumber("Minimum (Mo)", _wanted.MinMb, "La VM ne descend pas plus bas. En marche : à la baisse seulement.", value => _wanted.MinMb = value);
            maximumBox = AddNumber("Maximum (Mo)", _wanted.MaxMb, "La VM ne dépasse jamais ce plafond. En marche : à la hausse seulement.", value => _wanted.MaxMb = value);
            bufferBox = AddNumber("Tampon (%)", _wanted.MemoryBuffer, "Marge gardée au-dessus de la demande de la VM.", value => _wanted.MemoryBuffer = value);
            AddNumber("Priorité (0 à 100)", _wanted.MemoryPriority, "50 est la valeur normale. Départage les VM quand la mémoire manque. S'applique à chaud.", value => _wanted.MemoryPriority = value);

            minimumBox.IsEnabled = _wanted.Dynamic;
            maximumBox.IsEnabled = _wanted.Dynamic;
            bufferBox.IsEnabled = _wanted.Dynamic;
            dynamicBox.Click += (sender, arguments) =>
            {
                _wanted.Dynamic = dynamicBox.IsChecked == true;
                minimumBox.IsEnabled = _wanted.Dynamic;
                maximumBox.IsEnabled = _wanted.Dynamic;
                bufferBox.IsEnabled = _wanted.Dynamic;
                Review();
            };
        }

        private void ShowDisplay()
        {
            List<Choice<string>> modeChoices = new List<Choice<string>>
            {
                new Choice<string>("Par défaut (réglée dans l'invité)", VmTuning.DisplayDefault),
                new Choice<string>("Résolution fixe", VmTuning.DisplaySingle),
                new Choice<string>("Jusqu'à cette résolution", VmTuning.DisplayMaximum)
            };
            TextBlock heading = Head("Écran");
            ComboBox sizeBox = new ComboBox { ItemsSource = VmTuning.CommonSizes, ToolTip = "Remplit la largeur et la hauteur ci-dessous." };
            ComboBox modeBox;
            TextBox widthBox;
            TextBox heightBox;

            heading.Margin = new Thickness(0, 18, 0, 0);
            _body.Children.Add(heading);
            modeBox = AddChoice("Résolution", modeChoices, _wanted.DisplayMode, value => _wanted.DisplayMode = value);
            AddLabelled("Tailles courantes", sizeBox);
            widthBox = AddNumber("Largeur (pixels)", _wanted.DisplayWidth, "Nombre pair, " + VmTuning.MaxWidth + " au plus.", value => _wanted.DisplayWidth = value);
            heightBox = AddNumber("Hauteur (pixels)", _wanted.DisplayHeight, "Nombre pair, " + VmTuning.MaxHeight + " au plus.", value => _wanted.DisplayHeight = value);
            _body.Children.Add(Note("Écran de la console de base : la VM doit redémarrer. Avec « Presse-papiers partagé », le bouton Résolution de l'écran agit tout de suite.", "T.Label", 8));

            sizeBox.SelectedItem = VmTuning.CommonSizes.FirstOrDefault(size => size.Width == _wanted.DisplayWidth && size.Height == _wanted.DisplayHeight);
            sizeBox.SelectionChanged += (sender, arguments) =>
            {
                ScreenSize picked = sizeBox.SelectedItem as ScreenSize;

                if (picked != null)
                {
                    widthBox.Text = picked.Width.ToString(CultureInfo.InvariantCulture);
                    heightBox.Text = picked.Height.ToString(CultureInfo.InvariantCulture);
                }
            };
            modeBox.SelectionChanged += (sender, arguments) => EnableSizeFields(sizeBox, widthBox, heightBox);
            EnableSizeFields(sizeBox, widthBox, heightBox);
        }

        private void EnableSizeFields(ComboBox sizeBox, TextBox widthBox, TextBox heightBox)
        {
            bool hasSize = _wanted.DisplayMode != VmTuning.DisplayDefault;

            sizeBox.IsEnabled = hasSize;
            widthBox.IsEnabled = hasSize;
            heightBox.IsEnabled = hasSize;
        }

        private TextBox AddNumber(string label, int value, string tip, Action<int> store)
        {
            TextBox box = Field(_body, label, value.ToString(CultureInfo.InvariantCulture), tip, LabelWidth);

            box.TextChanged += (sender, arguments) =>
            {
                int typed;

                if (!int.TryParse(box.Text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out typed))
                {
                    typed = -1; // hors de toutes les bornes : le contrôle l'explique et bloque
                }
                store(typed);
                Review();
            };
            return box;
        }

        private ComboBox AddChoice<TValue>(string label, List<Choice<TValue>> choices, TValue value, Action<TValue> store)
        {
            ComboBox box = new ComboBox { ItemsSource = choices };

            box.SelectedItem = choices.FirstOrDefault(choice => Equals(choice.Value, value));
            box.SelectionChanged += (sender, arguments) =>
            {
                Choice<TValue> picked = box.SelectedItem as Choice<TValue>;

                if (picked != null)
                {
                    store(picked.Value);
                    Review();
                }
            };
            AddLabelled(label, box);
            return box;
        }

        private void AddLabelled(string label, FrameworkElement field)
        {
            Grid row = new Grid { Margin = new Thickness(0, 6, 0, 0) };

            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(LabelWidth) });
            row.ColumnDefinitions.Add(new ColumnDefinition());
            row.Children.Add(new TextBlock { Text = label, Style = Style("T.Label"), VerticalAlignment = VerticalAlignment.Center });
            Grid.SetColumn(field, 1);
            row.Children.Add(field);
            _body.Children.Add(row);
        }

#if DEBUG
        /// <summary>Banc d'essai : une saisie qui mêle un réglage à chaud et un changement de résolution, sans l'appliquer.</summary>
        internal void PreviewChange()
        {
            _wanted.CpuLimit = 60;
            _wanted.DisplayMode = VmTuning.DisplaySingle;
            _wanted.DisplayWidth = 1920;
            _wanted.DisplayHeight = 1080;
            ShowFields();
            _scroll.ScrollToEnd();
        }
#endif

        // ---------- Contrôle et application ----------

        private bool NeedsRestart()
        {
            return _current.Running && VmTuning.NeedsStop(_current, _wanted).Count > 0;
        }

        private bool HasChanges()
        {
            return HostResources.ApplyScript(_current, _wanted) != HostResources.ApplyScript(_current, _current);
        }

        private void Review()
        {
            bool needsRestart = NeedsRestart();

            _findings.Children.Clear();
            if (HasChanges())
            {
                foreach (Finding finding in VmTuning.CheckAll(_current, _wanted, needsRestart))
                {
                    _findings.Children.Add(Card(finding.Title, finding.Text, SoftBrush(finding.Level)));
                }
                if (needsRestart)
                {
                    _findings.Children.Add(Card("Redémarrage de la VM nécessaire", "À cause de : " + string.Join(", ", VmTuning.NeedsStop(_current, _wanted)) + ".", "B.WarnSoft"));
                }
            }
            UpdateButtons();
        }

        private static string SoftBrush(FindingLevel level)
        {
            switch (level)
            {
                case FindingLevel.Block:
                    return "B.BadSoft";
                case FindingLevel.Warn:
                    return "B.WarnSoft";
                default:
                    return "B.PanelHi";
            }
        }

        private void UpdateButtons()
        {
            bool canEdit = _current != null && !_isApplying;
            bool needsRestart = canEdit && NeedsRestart();
            bool hasChanges = canEdit && HasChanges();

            _body.IsEnabled = !_isApplying;
            _cancelButton.IsEnabled = hasChanges;
            _applyButton.IsEnabled = hasChanges && !VmTuning.HasBlock(VmTuning.CheckAll(_current, _wanted, needsRestart));
            if (_isApplying)
            {
                _applyButton.Content = "Application…";
            }
            else if (needsRestart)
            {
                _applyButton.Content = "Redémarrer la VM et appliquer";
            }
            else if (canEdit && _current.Running)
            {
                _applyButton.Content = "Appliquer à chaud";
            }
            else
            {
                _applyButton.Content = "Appliquer";
            }
        }

        private void OnReload(object sender, RoutedEventArgs arguments)
        {
            if (!_isApplying)
            {
                _ = Reload();
            }
        }

        private void OnCancel(object sender, RoutedEventArgs arguments)
        {
            ResetEdit();
        }

        private void OnClose(object sender, RoutedEventArgs arguments)
        {
            Closed?.Invoke();
        }

        private async void OnApply(object sender, RoutedEventArgs arguments)
        {
            Guid appliedId = _machineId;
            bool applied;

            if (_isApplying || ApplyChange == null)
            {
                return;
            }

            _isApplying = true;
            UpdateButtons();
            try
            {
                applied = await ApplyChange(_current, _wanted.Copy());
            }
            finally
            {
                _isApplying = false;
                UpdateButtons();
            }
            // Refusé ou annulé : la saisie reste à l'écran pour être corrigée.
            if (applied && appliedId == _machineId)
            {
                await Reload();
            }
        }
    }
}

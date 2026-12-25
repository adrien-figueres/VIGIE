using System;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using Vigie.Core;
using Vigie.Core.Updates;
using Vigie.Visual;

namespace Vigie.Views.Pages
{
    public partial class SettingsPage : UserControl
    {
        // Enveloppe : ThemeDef expose des champs, or la liaison WPF a besoin de propriétés.
        public sealed class ThemeCard
        {
            public string Id { get; set; }
            public string Name { get; set; }
            public string Tagline { get; set; }
        }

        private bool _loading = true;
        private readonly Desktop.WallpaperGallery _wallpapers = new Desktop.WallpaperGallery();

        public SettingsPage()
        {
            InitializeComponent();
            Gallery.ItemsSource = ThemeManager.All.Select(t => new ThemeCard { Id = t.Id, Name = t.Name, Tagline = t.Tagline }).ToList();

            var s = Settings.Current;
            (s.Motion == 0 ? Motion0 : s.Motion == 1 ? Motion1 : Motion2).IsChecked = true;
            Reactive.IsChecked = s.Reactive;
            Ghost.IsChecked = s.Ghost;
            Tray.IsChecked = s.MinimizeToTray;
            SyncLayout();
            // La disposition se change aussi depuis le menu Démarrer ou la palette : les boutons suivent à chaque affichage.
            IsVisibleChanged += (o, e) =>
            {
                if (IsVisible)
                {
                    SyncLayout();
                }
            };
            // Fond d'écran : la galerie se remplit à l'affichage (le fond de Windows a pu changer) et rend ses vignettes en partant.
            WallpaperHost.Content = _wallpapers;
            IsVisibleChanged += (o, e) =>
            {
                if (IsVisible)
                {
                    _wallpapers.Build();
                }
                else
                {
                    _wallpapers.Release();
                }
            };
            UpdateStorage();
            VersionText.Text = "Version " + VersionVigie.Texte;
            CheckUpdates.IsChecked = s.CheckUpdates;
            // La page est créée une seule fois et vit autant que Vigie : l'abonnement n'est jamais retiré.
            UpdateService.Changed += ShowUpdateStatus;
            ShowUpdateStatus();
            _loading = false;
        }

        private void ShowUpdateStatus()
        {
            UpdateStatus.Text = UpdateService.Status;
            if (UpdateService.Available != null)
            {
                InstallUpdate.Visibility = Visibility.Visible;
            }
            else
            {
                InstallUpdate.Visibility = Visibility.Collapsed;
            }
        }

        private void OnCheckUpdates(object sender, RoutedEventArgs arguments)
        {
            Settings.Current.CheckUpdates = CheckUpdates.IsChecked == true;
            Settings.Save();
        }

        private async void OnCheckNow(object sender, RoutedEventArgs arguments)
        {
            CheckNow.IsEnabled = false;
            UpdateStatus.Text = "Vérification…";
            await UpdateService.Check();
            ShowUpdateStatus();
            CheckNow.IsEnabled = true;
        }

        private void OnInstallUpdate(object sender, RoutedEventArgs arguments)
        {
            MainWindow window = Window.GetWindow(this) as MainWindow;

            if (window != null)
            {
                window.BeginUpdate();
            }
        }

        private void UpdateStorage()
        {
            StorageText.Text = Settings.Current.Ghost ? "Réglages conservés en mémoire pour cette session seulement."
                : Settings.Writable ? "Réglages enregistrés dans : " + Settings.DataDir
                : "Emplacement en lecture seule : réglages conservés en mémoire.";
        }

        private void SyncLayout()
        {
            var was = _loading;
            _loading = true;
            (Settings.Current.Layout == "bureau" ? LayoutDesk : LayoutDock).IsChecked = true;
            LayoutDesk.IsEnabled = Nav.Mode == AppMode.Poste;
            LayoutDesk.ToolTip = Nav.Mode == AppMode.Poste ? null : "Réservée au mode Poste pour l'instant";
            WallpaperText.Text = Desktop.WallpaperGallery.Intro + (Nav.Desktop ? "" : " Il s'affiche en disposition Bureau ; en Dock, le fond animé du thème reste en place.");
            _loading = was;
        }

        private void OnLayout(object s, RoutedEventArgs e)
        {
            if (_loading)
            {
                return;
            }
            var layout = (string)((RadioButton)s).Tag;
            // Après le clic : la page va changer de parent (scène du dock ou fenêtre du bureau).
            Dispatcher.BeginInvoke(new Action(() => (Window.GetWindow(this) as MainWindow)?.SetLayout(layout)));
        }

        private void OnTheme(object s, RoutedEventArgs e)
        {
            ThemeManager.Pick((string)((Button)s).Tag);
        }

        private void OnWelcome(object s, RoutedEventArgs e)
        {
            if (Window.GetWindow(this) is MainWindow w)
            {
                w.ShowWelcome(true);
            }
        }

        private void OnMotion(object s, RoutedEventArgs e)
        {
            if (_loading)
            {
                return;
            }
            Settings.Current.Motion = int.Parse((string)((RadioButton)s).Tag);
            Settings.Save();
            if (Window.GetWindow(this) is MainWindow w)
            {
                w.Living.Refresh();
            }
        }

        private void OnReactive(object s, RoutedEventArgs e)
        {
            Settings.Current.Reactive = Reactive.IsChecked == true;
            Settings.Save();
        }

        private void OnTray(object s, RoutedEventArgs e)
        {
            Settings.Current.MinimizeToTray = Tray.IsChecked == true;
            Settings.Save();
        }

        private void OnGhost(object s, RoutedEventArgs e)
        {
            Settings.SetGhost(Ghost.IsChecked == true);
            UpdateStorage();
            if (Window.GetWindow(this) is MainWindow w)
            {
                w.GhostChip.Visibility = Settings.Current.Ghost ? Visibility.Visible : Visibility.Collapsed;
            }
        }
    }
}

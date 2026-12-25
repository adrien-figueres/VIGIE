using System;
using System.Collections.Generic;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using Microsoft.Win32;
using Vigie.Core;

namespace Vigie.Views.Desktop
{
    /// <summary>
    /// Panneau du Bureau pour choisir le fond d'écran : la galerie dans une carte au-dessus de la barre des tâches.
    /// Le calque transparent autour ferme le panneau au clic en dehors, Échap aussi.
    /// </summary>
    internal sealed class WallpaperPicker : Grid
    {
        private readonly Border _card;
        private readonly WallpaperGallery _gallery = new WallpaperGallery(336);

        public event Action Closed;

        public WallpaperPicker()
        {
            Visibility = Visibility.Collapsed;
            Background = Brushes.Transparent;
            MouseDown += (s, e) =>
            {
                if (e.OriginalSource == this)
                {
                    Close();
                }
            };
            PreviewKeyDown += (s, e) =>
            {
                if (e.Key == Key.Escape)
                {
                    Close();
                    e.Handled = true;
                }
            };

            var title = new TextBlock { Text = "Fond d'écran", FontSize = 16, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
            title.SetResourceReference(TextBlock.ForegroundProperty, "B.Text");
            var close = new Button { Style = WallpaperGallery.Res<Style>("Btn.Icon"), Content = "", ToolTip = "Fermer (Échap)", Focusable = false };
            close.Click += (s, e) => Close();
            var header = new DockPanel { Margin = new Thickness(2, 0, 0, 4) };
            DockPanel.SetDock(close, Dock.Right);
            header.Children.Add(close);
            header.Children.Add(title);
            var sub = new TextBlock { Text = WallpaperGallery.Intro, Style = WallpaperGallery.Res<Style>("T.Sub"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(2, 0, 0, 12) };

            _card = new Border
            {
                Style = WallpaperGallery.Res<Style>("Glass"), Width = 770, Padding = new Thickness(16), CornerRadius = new CornerRadius(16),
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(0, 0, 0, 66),
                Child = new StackPanel { Children = { header, sub, _gallery } }, RenderTransform = new TranslateTransform()
            };
            _card.SetResourceReference(Border.BackgroundProperty, "B.Bg");
            Children.Add(_card);
        }

        public bool IsOpen => Visibility == Visibility.Visible;

        public void Open()
        {
            _gallery.Build();
            Visibility = Visibility.Visible;
            if (Settings.Motion > 0)
            {
                var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
                ((TranslateTransform)_card.RenderTransform).BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(24, 0, TimeSpan.FromMilliseconds(180)) { EasingFunction = ease });
                _card.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(160)));
            }
            Focusable = true;
            Focus();
        }

        public void Close()
        {
            if (!IsOpen)
            {
                return;
            }
            Visibility = Visibility.Collapsed;
            _gallery.Release();
            Closed?.Invoke();
        }
    }

    /// <summary>
    /// Galerie des fonds d'écran, d'un clic : fond animé du thème, fond actuel de Windows, image personnelle ou dégradé prêt à l'emploi,
    /// puis ajustement et voile. Partagée par le panneau du Bureau et la page Réglages. Chaque vignette s'applique aussitôt ;
    /// une image glissée sur la galerie devient le fond.
    /// </summary>
    public sealed class WallpaperGallery : StackPanel
    {
        public const string Intro = "Un clic suffit : le fond change aussitôt. Une image choisie est recopiée avec Vigie, et le suit sur une clé USB.";
        private const double TileW = 132, TileH = 78;
        private readonly WrapPanel _tiles = new WrapPanel();
        private readonly Dictionary<string, Border> _frames = new Dictionary<string, Border>();
        private readonly StackPanel _fit = new StackPanel { Orientation = Orientation.Horizontal };
        private readonly StackPanel _veil = new StackPanel { Orientation = Orientation.Horizontal };
        private readonly TextBlock _note = new TextBlock { FontSize = 11.5, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(2, 10, 0, 0) };

        /// <param name="maxTilesHeight">Hauteur au-delà de laquelle les vignettes défilent ; infinie dans une page qui défile déjà.</param>
        public WallpaperGallery(double maxTilesHeight = double.PositiveInfinity)
        {
            var pick = new Button { Style = Res<Style>("Btn.Primary"), Padding = new Thickness(12, 6, 12, 6), Focusable = false, Content = "Choisir une image…" };
            pick.Click += (s, e) => Browse();
            var options = new WrapPanel { Margin = new Thickness(0, 12, 0, 0) };
            options.Children.Add(pick);
            options.Children.Add(Labeled("Ajustement", _fit));
            options.Children.Add(Labeled("Voile du thème", _veil));
            _note.SetResourceReference(TextBlock.ForegroundProperty, "B.Warn");

            Children.Add(double.IsInfinity(maxTilesHeight) ? (UIElement)_tiles
                : new ScrollViewer { MaxHeight = maxTilesHeight, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = _tiles });
            Children.Add(options);
            Children.Add(_note);

            AllowDrop = true;
            Background = Brushes.Transparent;
            DragOver += (s, e) =>
            {
                e.Effects = DroppedImage(e) != null ? DragDropEffects.Copy : DragDropEffects.None;
                e.Handled = true;
            };
            Drop += (s, e) =>
            {
                var f = DroppedImage(e);
                if (f != null)
                {
                    e.Handled = true;
                    Adopt(f);
                }
            };

            // Un autre endroit peut changer le fond (le panneau du Bureau, la page Réglages) : la galerie visible suit.
            Loaded += (s, e) => Wallpaper.Changed += OnChanged;
            Unloaded += (s, e) => Wallpaper.Changed -= OnChanged;
        }

        private void OnChanged()
        {
            if (_frames.Count == 0)
            {
                return;
            }
            if (!_frames.ContainsKey(Wallpaper.Current))
            {
                Build();
            }
            else
            {
                Sync();
            }
        }

        /// <summary>Remplit les vignettes ; à appeler à chaque affichage, le fond de Windows ayant pu changer.</summary>
        public void Build()
        {
            _tiles.Children.Clear();
            _frames.Clear();
            _note.Text = "";

            // Fond animé du thème : la scène s'anime au survol de la vignette, comme dans la galerie des thèmes.
            var living = new Vigie.Visual.LivingBackground { ThemeOverride = ThemeManager.Current.Id };
            AddTile("", "Animé · " + ThemeManager.Current.Name, living, "Le fond vivant du thème en cours");

            var win = Wallpaper.WindowsImage();
            if (win != null)
            {
                AddTile("windows", "Fond de Windows", Thumb(win), "Le fond d'écran actuel de Windows, relu à chaque ouverture");
            }

            var mine = Wallpaper.StoredImage;
            if (mine != null)
            {
                AddTile("image", "Mon image", Thumb(mine), Path.GetFileName(mine));
            }

            foreach (var p in Wallpaper.Presets)
            {
                AddTile("preset:" + p.Id, p.Name, new Border { Background = p.Brush() }, null);
            }
            Sync();
        }

        /// <summary>Libère les vignettes : les images ne restent pas en mémoire une fois la galerie cachée.</summary>
        public void Release()
        {
            _tiles.Children.Clear();
            _frames.Clear();
        }

        private static FrameworkElement Thumb(string file)
        {
            var img = Wallpaper.Load(file, 280);
            if (img == null)
            {
                return new Border();
            }
            var b = new ImageBrush(img) { Stretch = Stretch.UniformToFill };
            b.Freeze();
            return new Border { Background = b };
        }

        private void AddTile(string value, string name, FrameworkElement preview, string tip)
        {
            var clip = new Border { CornerRadius = new CornerRadius(9), Child = preview, ClipToBounds = true };
            clip.SetResourceReference(Border.BackgroundProperty, "B.Panel");
            preview.Width = TileW - 6;
            preview.Height = TileH - 6;
            // Coins arrondis : Border ne rogne pas son contenu à ses coins, un masque s'en charge.
            clip.Clip = new RectangleGeometry(new Rect(0, 0, TileW - 6, TileH - 6), 9, 9);
            var frame = new Border { Width = TileW, Height = TileH, CornerRadius = new CornerRadius(12), BorderThickness = new Thickness(2), Padding = new Thickness(1), Child = clip };
            frame.BorderBrush = Brushes.Transparent;
            var label = new TextBlock { Text = name, FontSize = 11.5, FontWeight = FontWeights.SemiBold, Margin = new Thickness(3, 4, 0, 0), TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = TileW };
            label.SetResourceReference(TextBlock.ForegroundProperty, "B.Text");
            var cell = new Border { Margin = new Thickness(0, 0, 10, 10), Cursor = Cursors.Hand, Background = Brushes.Transparent, ToolTip = tip, Child = new StackPanel { Children = { frame, label } } };
            cell.MouseEnter += (s, e) =>
            {
                if (Wallpaper.Current != value)
                {
                    frame.SetResourceReference(Border.BorderBrushProperty, "B.Stroke");
                }
            };
            cell.MouseLeave += (s, e) =>
            {
                if (Wallpaper.Current != value)
                {
                    frame.BorderBrush = Brushes.Transparent;
                }
            };
            cell.MouseLeftButtonUp += (s, e) =>
            {
                _note.Text = "";
                Wallpaper.Set(value);
            };
            _frames[value] = frame;
            _tiles.Children.Add(cell);
        }

        /// <summary>Repère la vignette du fond actuel et l'état des réglages.</summary>
        private void Sync()
        {
            foreach (var kv in _frames)
            {
                if (kv.Key == Wallpaper.Current)
                {
                    kv.Value.SetResourceReference(Border.BorderBrushProperty, "B.Accent");
                }
                else
                {
                    kv.Value.BorderBrush = Brushes.Transparent;
                }
            }

            _fit.Children.Clear();
            _fit.Children.Add(Choice("Remplir", Wallpaper.Fill, () => Wallpaper.SetFill(true), "L'image couvre tout le bureau, ses bords sont rognés"));
            _fit.Children.Add(Choice("Image entière", !Wallpaper.Fill, () => Wallpaper.SetFill(false), "Toute l'image reste visible, bandes de la couleur du thème autour"));
            _fit.IsEnabled = Wallpaper.Current == "image" || Wallpaper.Current == "windows";

            _veil.Children.Clear();
            foreach (var (text, v) in new[] { ("Aucun", 0.0), ("Léger", .2), ("Moyen", .4), ("Fort", .6) })
            {
                _veil.Children.Add(Choice(text, Math.Abs(Wallpaper.Veil - v) < .05, () => Wallpaper.SetVeil(v), "Assombrit (ou éclaircit en thème clair) le fond pour garder les icônes lisibles"));
            }
            _veil.IsEnabled = !Wallpaper.Animated;
        }

        private static Button Choice(string text, bool on, Action run, string tip)
        {
            var b = new Button { Style = Res<Style>(on ? "Btn.Primary" : "Btn"), Padding = new Thickness(9, 4, 9, 4), Margin = new Thickness(0, 0, 4, 0), Focusable = false, ToolTip = tip, Content = new TextBlock { Text = text, FontSize = 11.5 } };
            b.Click += (s, e) => run();
            return b;
        }

        private static FrameworkElement Labeled(string label, FrameworkElement content) => new StackPanel
        {
            Orientation = Orientation.Horizontal, Margin = new Thickness(16, 0, 0, 6), VerticalAlignment = VerticalAlignment.Center,
            Children = { new TextBlock { Text = label.ToUpperInvariant(), Style = Res<Style>("T.Label"), FontSize = 10, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) }, content }
        };

        private void Browse()
        {
            var dlg = new OpenFileDialog
            {
                Title = "Image de fond d'écran", Filter = Wallpaper.Filter, CheckFileExists = true,
                InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.MyPictures)
            };
            if (dlg.ShowDialog(Window.GetWindow(this)) == true)
            {
                Adopt(dlg.FileName);
            }
        }

        private void Adopt(string file)
        {
            var error = Wallpaper.Adopt(file);
            if (error == null)
            {
                Build();
            }
            _note.Text = error ?? (Settings.Writable ? "" : "Mode Fantôme : l'image n'est pas recopiée et sera oubliée à la fermeture.");
        }

        private static string DroppedImage(DragEventArgs e)
        {
            if (!(e.Data.GetData(DataFormats.FileDrop) is string[] files) || files.Length != 1)
            {
                return null;
            }
            return Array.IndexOf(Wallpaper.Extensions, Path.GetExtension(files[0]).ToLowerInvariant()) >= 0 ? files[0] : null;
        }

        internal static T Res<T>(string key) => (T)Application.Current.FindResource(key);
    }
}

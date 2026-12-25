using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Vigie.Core
{
    /// <summary>Fond prêt à l'emploi du Bureau : dégradé ou couleur unie, dessiné sans image.</summary>
    public sealed class WallpaperPreset
    {
        public string Id, Name;
        public Color[] Stops;
        public double Angle;

        public Brush Brush()
        {
            if (Stops.Length == 1)
            {
                return Frozen(new SolidColorBrush(Stops[0]));
            }
            var a = Angle * Math.PI / 180;
            var g = new LinearGradientBrush
            {
                StartPoint = new Point(.5 - Math.Cos(a) / 2, .5 - Math.Sin(a) / 2),
                EndPoint = new Point(.5 + Math.Cos(a) / 2, .5 + Math.Sin(a) / 2)
            };
            for (var i = 0; i < Stops.Length; i++)
            {
                g.GradientStops.Add(new GradientStop(Stops[i], i / (double)(Stops.Length - 1)));
            }
            return Frozen(g);
        }

        private static Brush Frozen(Brush b)
        {
            b.Freeze();
            return b;
        }
    }

    /// <summary>
    /// Fond d'écran de la disposition Bureau. Valeurs de <see cref="SettingsData.Wallpaper"/> : vide pour le fond animé du thème,
    /// « preset:id » pour un dégradé, « windows » pour le fond actuel de Windows, « image » pour l'image choisie.
    /// L'image est recopiée dans Vigie.data pour suivre Vigie sur une clé ; en Fantôme, rien n'est écrit et seul le chemin reste en mémoire.
    /// </summary>
    public static class Wallpaper
    {
        public const long MaxBytes = 60L * 1024 * 1024;
        public static readonly string[] Extensions = { ".jpg", ".jpeg", ".png", ".bmp", ".gif", ".tif", ".tiff", ".jfif", ".webp" };
        public const string Filter = "Images|*.jpg;*.jpeg;*.png;*.bmp;*.gif;*.tif;*.tiff;*.jfif;*.webp";

        public static readonly IReadOnlyList<WallpaperPreset> Presets = new[]
        {
            P("nuit", "Nuit", 115, "#0B1026", "#1B2A5C", "#3A2A6B"),
            P("aube", "Aube", 100, "#2B1B4A", "#8E3B6A", "#F08A5D"),
            P("ocean", "Océan", 120, "#03203A", "#0B5A7A", "#25A1A8"),
            P("foret", "Forêt", 110, "#0C1F17", "#1E4D36", "#5E8C4A"),
            P("braise", "Braise", 125, "#1A0B0B", "#5C1A12", "#C2491D"),
            P("glacier", "Glacier", 105, "#DCE9F5", "#A9C6E8", "#7D97C9"),
            P("sable", "Sable", 115, "#F4E9D8", "#E2C9A3", "#C49A6C"),
            P("ardoise", "Ardoise", 90, "#1C2128", "#2D333B", "#444C56"),
            P("encre", "Encre", 0, "#0D1117"),
            P("graphite", "Graphite", 0, "#2B2F36"),
            P("lin", "Lin", 0, "#EDE8DF"),
        };

        /// <summary>Le fond a changé : MainWindow le repeint.</summary>
        public static event Action Changed;

        /// <summary>Image choisie en Fantôme : jamais recopiée, oubliée à la fermeture.</summary>
        private static string _ghostImage;

        public static string Current => Settings.Current.Wallpaper ?? "";
        public static bool Animated => Current.Length == 0;

        /// <summary>Voile du thème posé sur une image ou un dégradé, pour que les icônes et leurs noms restent lisibles.</summary>
        public static double Veil => Math.Max(0, Math.Min(.7, Settings.Current.WallpaperVeil));

        public static bool Fill => Settings.Current.WallpaperFit != "fit";

        public static string StoredImage
        {
            get
            {
                if (_ghostImage != null)
                {
                    return _ghostImage;
                }
                try
                {
                    return Directory.Exists(Settings.DataDir) ? Directory.GetFiles(Settings.DataDir, "wallpaper.*").FirstOrDefault(f => Extensions.Contains(Path.GetExtension(f).ToLowerInvariant())) : null;
                }
                catch
                {
                    return null;
                }
            }
        }

        public static void Set(string value)
        {
            Settings.Current.Wallpaper = value ?? "";
            Settings.Save();
            Changed?.Invoke();
        }

        public static void SetVeil(double v)
        {
            Settings.Current.WallpaperVeil = Math.Max(0, Math.Min(.7, v));
            Settings.Save();
            Changed?.Invoke();
        }

        public static void SetFill(bool fill)
        {
            Settings.Current.WallpaperFit = fill ? "fill" : "fit";
            Settings.Save();
            Changed?.Invoke();
        }

        /// <summary>
        /// Adopte une image : contrôlée (taille, extension, décodable) avant d'être recopiée. Rend null si tout va bien, sinon la raison du refus.
        /// </summary>
        public static string Adopt(string path)
        {
            try
            {
                var info = new FileInfo(path);
                if (!info.Exists)
                {
                    return "Fichier introuvable.";
                }
                if (!Extensions.Contains(info.Extension.ToLowerInvariant()))
                {
                    return "Format non pris en charge : choisissez une image JPEG, PNG, BMP, GIF, TIFF ou WebP.";
                }
                if (info.Length > MaxBytes)
                {
                    return "Image trop lourde (plus de 60 Mo).";
                }
                if (Load(path, 64) == null)
                {
                    return "Cette image ne peut pas être lue (fichier abîmé ou format sans décodeur sur ce Windows).";
                }

                if (!Settings.Writable)
                {
                    _ghostImage = info.FullName;
                }
                else
                {
                    _ghostImage = null;
                    Directory.CreateDirectory(Settings.DataDir);
                    var target = Path.Combine(Settings.DataDir, "wallpaper" + info.Extension.ToLowerInvariant());
                    // Copie d'abord à côté, puis remplacement : un échec en cours de route laisse l'ancien fond intact.
                    var temp = target + ".tmp";
                    File.Copy(info.FullName, temp, true);
                    foreach (var old in Directory.GetFiles(Settings.DataDir, "wallpaper.*"))
                    {
                        if (!old.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))
                        {
                            File.Delete(old);
                        }
                    }
                    File.Move(temp, target);
                }
                Set("image");
                return null;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is NotSupportedException || ex is ArgumentException)
            {
                return "Copie impossible : " + ex.Message;
            }
        }

        /// <summary>Chemin du fond actuel de Windows, ou null s'il s'agit d'une couleur unie ou d'un diaporama sans fichier.</summary>
        public static string WindowsImage()
        {
            var sb = new StringBuilder(520);
            if (!SystemParametersInfo(0x73 /* SPI_GETDESKWALLPAPER */, sb.Capacity, sb, 0))
            {
                return null;
            }
            var p = sb.ToString();
            if (p.Length > 0 && File.Exists(p))
            {
                return p;
            }
            // Fond posé par l'application Paramètres : Windows en garde une copie sous ce nom, sans extension.
            var cached = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Microsoft", "Windows", "Themes", "TranscodedWallpaper");
            return File.Exists(cached) ? cached : null;
        }

        /// <summary>Pinceau du fond, ou null pour le fond animé (ou une image devenue illisible).</summary>
        public static Brush Brush(double screenWidth)
        {
            var v = Current;
            if (v.StartsWith("preset:", StringComparison.Ordinal))
            {
                return Presets.FirstOrDefault(p => p.Id == v.Substring(7))?.Brush();
            }
            string file = v == "image" ? StoredImage : v == "windows" ? WindowsImage() : null;
            if (file == null)
            {
                return null;
            }
            var img = Load(file, (int)Math.Max(800, Math.Min(7680, screenWidth)));
            if (img == null)
            {
                return null;
            }
            var b = new ImageBrush(img) { Stretch = Fill ? Stretch.UniformToFill : Stretch.Uniform };
            RenderOptions.SetBitmapScalingMode(b, BitmapScalingMode.HighQuality);
            b.Freeze();
            return b;
        }

        /// <summary>
        /// Décode une image sans garder le fichier ouvert, réduite à la largeur demandée : une photo de 50 Mpx ne pèse pas 200 Mo en mémoire.
        /// </summary>
        public static BitmapSource Load(string file, int maxWidth)
        {
            try
            {
                int width;
                using (var s = File.OpenRead(file))
                {
                    var frame = BitmapDecoder.Create(s, BitmapCreateOptions.DelayCreation | BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.None).Frames[0];
                    width = frame.PixelWidth;
                    if (width <= 0 || frame.PixelHeight <= 0)
                    {
                        return null;
                    }
                }
                var img = new BitmapImage();
                using (var s = File.OpenRead(file))
                {
                    img.BeginInit();
                    img.CacheOption = BitmapCacheOption.OnLoad;
                    img.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
                    img.StreamSource = s;
                    if (width > maxWidth)
                    {
                        img.DecodePixelWidth = maxWidth;
                    }
                    img.EndInit();
                }
                img.Freeze();
                return img;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is NotSupportedException || ex is ArgumentException
                || ex is InvalidOperationException || ex is FileFormatException || ex is COMException || ex is OverflowException)
            {
                return null;
            }
        }

        private static WallpaperPreset P(string id, string name, double angle, params string[] hex) =>
            new WallpaperPreset { Id = id, Name = name, Angle = angle, Stops = hex.Select(h => (Color)ColorConverter.ConvertFromString(h)).ToArray() };

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool SystemParametersInfo(int action, int param, StringBuilder value, int winIni);
    }
}

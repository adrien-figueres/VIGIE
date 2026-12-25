using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Vigie.Visual
{
    /// <summary>
    /// Vrais logos des systèmes et des logiciels, posés sur les pastilles <c>OsBadge</c> par la propriété attachée <c>Logo.Key</c>.
    /// Images du dépôt dashboard-icons (homarr-labs, Apache 2.0, révision 83f32e0), réduites à 96 px et embarquées dans l'exécutable
    /// depuis Assets\Logos : aucun accès au réseau. Une clé sans image garde la pastille à initiales.
    /// </summary>
    public static class Logo
    {
        private const string BaseUri = "pack://application:,,,/Assets/Logos/";

        /// <summary>Clé Vigie (famille de système, modèle Compose, application du catalogue) vers le fichier de Assets\Logos.</summary>
        private static readonly Dictionary<string, string> Files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            // Systèmes
            ["ubuntu"] = "ubuntu-linux", ["debian"] = "debian-linux", ["fedora"] = "fedora", ["arch"] = "arch-linux", ["suse"] = "opensuse",
            ["alma"] = "alma-linux", ["rocky"] = "rocky-linux", ["alpine"] = "alpine-linux", ["kali"] = "kali-linux", ["oracle"] = "oracle",
            ["windows"] = "microsoft-windows", ["docker"] = "docker", ["linux"] = "linux",
            // Applications et services
            ["n8n"] = "n8n", ["grafana"] = "grafana", ["prometheus"] = "prometheus", ["uptime"] = "uptime-kuma", ["nextcloud"] = "nextcloud",
            ["vaultwarden"] = "vaultwarden", ["gitlab"] = "gitlab", ["gitea"] = "gitea", ["wordpress"] = "wordpress", ["plesk"] = "plesk",
            ["cpanel"] = "cpanel", ["wireguard"] = "wireguard", ["minecraft"] = "minecraft", ["pterodactyl"] = "pterodactyl", ["amp"] = "amp",
            ["windows-ad"] = "microsoft-windows", ["adminer"] = "adminer", ["mailpit"] = "mailpit", ["mariadb"] = "mariadb", ["mongo"] = "mongodb",
            ["mysql"] = "mysql", ["nginx"] = "nginx", ["node"] = "nodejs", ["php"] = "php", ["postgres"] = "postgres", ["rabbitmq"] = "rabbitmq",
            ["redis"] = "redis"
        };

        internal static IEnumerable<string> FileNames => Files.Values;

        /// <summary>Logos blancs, illisibles sur la tuile claire : ils gardent une tuile sombre.</summary>
        private static readonly HashSet<string> DarkFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "plesk" };

        public static bool IsDark(string key) => Known(key) && DarkFiles.Contains(Files[key]);

        /// <summary>Image Docker vers clé : dernier segment du dépôt, sans étiquette ni empreinte.</summary>
        private static readonly (Regex Rx, string Key)[] Images =
        {
            (Rx(@"^n8n$"), "n8n"), (Rx(@"^grafana(-oss|-enterprise)?$"), "grafana"), (Rx(@"^prometheus$"), "prometheus"), (Rx(@"^uptime-kuma$"), "uptime"),
            (Rx(@"^nextcloud$"), "nextcloud"), (Rx(@"^vaultwarden$"), "vaultwarden"), (Rx(@"^gitlab-(ce|ee)$"), "gitlab"), (Rx(@"^gitea$"), "gitea"),
            (Rx(@"^wordpress$"), "wordpress"), (Rx(@"^wireguard$"), "wireguard"), (Rx(@"^minecraft-server$"), "minecraft"),             (Rx(@"^adminer$"), "adminer"), (Rx(@"^mailpit$"), "mailpit"), (Rx(@"^mariadb$"), "mariadb"), (Rx(@"^mongo(db)?$"), "mongo"), (Rx(@"^mysql$"), "mysql"),
            (Rx(@"^nginx(-unprivileged)?$"), "nginx"), (Rx(@"^node$"), "node"), (Rx(@"^php$"), "php"), (Rx(@"^postgres(ql)?$"), "postgres"),
            (Rx(@"^rabbitmq$"), "rabbitmq"), (Rx(@"^(redis|valkey)$"), "redis"), (Rx(@"^(ubuntu|debian|fedora|alpine)$"), null)
        };

        private static Regex Rx(string p) => new Regex(p, RegexOptions.Compiled | RegexOptions.IgnoreCase);

        /// <summary>Clé de logo d'une image Docker (« ghcr.io/pterodactyl/panel:latest » → pterodactyl), ou null.</summary>
        public static string ForImage(string image)
        {
            if (string.IsNullOrEmpty(image))
            {
                return null;
            }
            var repo = image.Split('@')[0];
            // Noms trop courants pour être reconnus seuls : on exige leur éditeur.
            if (Regex.IsMatch(repo, @"(^|/)vaultwarden/server(:|$)", RegexOptions.IgnoreCase))
            {
                return "vaultwarden";
            }
            if (Regex.IsMatch(repo, @"(^|/)pterodactyl/(panel|wings)(:|$)", RegexOptions.IgnoreCase))
            {
                return "pterodactyl";
            }
            var slash = repo.LastIndexOf('/');
            var last = repo.Substring(slash + 1);
            var colon = last.IndexOf(':');
            if (colon >= 0)
            {
                last = last.Substring(0, colon);
            }
            foreach (var (rx, key) in Images)
            {
                if (rx.IsMatch(last))
                {
                    return key ?? Vigie.Core.Virt.Hangar.Family(last);
                }
            }
            return null;
        }

        public static bool Known(string key) => key != null && Files.ContainsKey(key);

        // ---------- Propriétés attachées ----------

        public static readonly DependencyProperty KeyProperty = DependencyProperty.RegisterAttached(
            "Key", typeof(string), typeof(Logo), new PropertyMetadata(null, OnKeyChanged));

        public static readonly DependencyProperty SourceProperty = DependencyProperty.RegisterAttached(
            "Source", typeof(ImageSource), typeof(Logo), new PropertyMetadata(null));

        public static readonly DependencyProperty HasProperty = DependencyProperty.RegisterAttached(
            "Has", typeof(bool), typeof(Logo), new PropertyMetadata(false));

        public static readonly DependencyProperty DarkProperty = DependencyProperty.RegisterAttached(
            "Dark", typeof(bool), typeof(Logo), new PropertyMetadata(false));

        public static string GetKey(DependencyObject o) => (string)o.GetValue(KeyProperty);
        public static void SetKey(DependencyObject o, string v) => o.SetValue(KeyProperty, v);
        public static ImageSource GetSource(DependencyObject o) => (ImageSource)o.GetValue(SourceProperty);
        public static void SetSource(DependencyObject o, ImageSource v) => o.SetValue(SourceProperty, v);
        public static bool GetHas(DependencyObject o) => (bool)o.GetValue(HasProperty);
        public static void SetHas(DependencyObject o, bool v) => o.SetValue(HasProperty, v);
        public static bool GetDark(DependencyObject o) => (bool)o.GetValue(DarkProperty);
        public static void SetDark(DependencyObject o, bool v) => o.SetValue(DarkProperty, v);

        private static void OnKeyChanged(DependencyObject o, DependencyPropertyChangedEventArgs e)
        {
            var key = e.NewValue as string;
            var image = Get(key);
            SetDark(o, IsDark(key));
            SetSource(o, image);
            SetHas(o, image != null);
        }

        // ---------- Chargement ----------

        private static readonly Dictionary<string, ImageSource> Cache = new Dictionary<string, ImageSource>(StringComparer.OrdinalIgnoreCase);

        /// <summary>Logo d'une clé connue, ou null. Appelé depuis le fil de l'interface.</summary>
        public static ImageSource Get(string key)
        {
            ImageSource image;
            string file;

            if (!Known(key))
            {
                return null;
            }
            file = Files[key];
            if (!Cache.TryGetValue(file, out image))
            {
                image = Load(file);
                Cache[file] = image;
            }
            return image;
        }

        private static ImageSource Load(string file)
        {
            BitmapImage image;

            try
            {
                image = new BitmapImage();
                image.BeginInit();
                image.CacheOption = BitmapCacheOption.OnLoad;
                image.UriSource = new Uri(BaseUri + file + ".png");
                image.EndInit();
                image.Freeze();
                return image;
            }
            catch (IOException)
            {
                // Image absente de l'exécutable : la pastille garde ses initiales.
                return null;
            }
        }

        private static readonly Brush TileBrush = Frozen(Color.FromRgb(0xF2, 0xF5, 0xF9)), DarkTileBrush = Frozen(Color.FromRgb(0x1E, 0x2A, 0x3A));

        private static Brush Frozen(Color c)
        {
            var b = new SolidColorBrush(c);
            b.Freeze();
            return b;
        }

        /// <summary>Tuile claire et logo, comme sur les pastilles, pour les vues dessinées à la main.</summary>
        public static void Draw(DrawingContext dc, ImageSource image, Rect r, bool dark = false)
        {
            dc.DrawRoundedRectangle(dark ? DarkTileBrush : TileBrush, null, r, r.Width * 0.24, r.Height * 0.24);
            var inset = Math.Round(r.Width * 0.15);
            dc.DrawImage(image, new Rect(r.X + inset, r.Y + inset, r.Width - 2 * inset, r.Height - 2 * inset));
        }
    }
}

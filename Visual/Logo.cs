using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Vigie.Core;
using Vigie.Core.Virt;

namespace Vigie.Visual
{
    /// <summary>
    /// Vrais logos des systèmes et des logiciels, posés sur les pastilles <c>OsBadge</c> par la propriété attachée <c>Logo.Key</c>.
    /// Source unique : le dépôt dashboard-icons (Apache 2.0), épinglé sur une révision pour que l'image d'une clé ne change jamais sous nos pieds.
    /// Téléchargés à la première demande, contrôlés (PNG, taille bornée), puis gardés dans Vigie.data\logos. Hors ligne, la pastille garde ses initiales.
    /// </summary>
    public static class Logo
    {
        private const string Host = "raw.githubusercontent.com";
        private const string Base = "https://" + Host + "/homarr-labs/dashboard-icons/83f32e08257b66fbd971ac8d7645f5b38d52e85d/png/";
        private const int MaxBytes = 512 * 1024;

        /// <summary>Clé Vigie (famille de système, modèle Compose, application du catalogue) vers le fichier du dépôt. Rien d'autre ne peut être demandé.</summary>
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
            if (string.IsNullOrEmpty(image)) return null;
            var repo = image.Split('@')[0];
            // Noms trop courants pour être reconnus seuls : on exige leur éditeur.
            if (Regex.IsMatch(repo, @"(^|/)vaultwarden/server(:|$)", RegexOptions.IgnoreCase)) return "vaultwarden";
            if (Regex.IsMatch(repo, @"(^|/)pterodactyl/(panel|wings)(:|$)", RegexOptions.IgnoreCase)) return "pterodactyl";
            var slash = repo.LastIndexOf('/');
            var last = repo.Substring(slash + 1);
            var colon = last.IndexOf(':');
            if (colon >= 0) last = last.Substring(0, colon);
            foreach (var (rx, key) in Images)
                if (rx.IsMatch(last)) return key ?? Vigie.Core.Virt.Hangar.Family(last);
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

        private static async void OnKeyChanged(DependencyObject o, DependencyPropertyChangedEventArgs e)
        {
            var key = e.NewValue as string;
            SetDark(o, IsDark(key));
            var ready = Peek(key);
            // Déjà en mémoire : posé tout de suite, sans clignotement des initiales.
            SetSource(o, ready);
            SetHas(o, ready != null);
            if (ready != null || !Known(key)) return;
            var image = await Get(key);
            if (image == null || !Equals(GetKey(o), key)) return;
            SetSource(o, image);
            SetHas(o, true);
        }

        // ---------- Chargement ----------

        private static readonly Dictionary<string, Task<ImageSource>> Cache = new Dictionary<string, Task<ImageSource>>(StringComparer.OrdinalIgnoreCase);
        private static readonly SemaphoreSlim Gate = new SemaphoreSlim(4);

        private static readonly Lazy<HttpClient> Http = new Lazy<HttpClient>(() =>
        {
            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            // Aucune redirection : un logo ne vient que de l'hôte écrit ici.
            return new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(15), MaxResponseContentBufferSize = MaxBytes };
        });

        private static string Folder => Path.Combine(Settings.DataDir, "logos");

        private static ImageSource Peek(string key)
        {
            if (!Known(key)) return null;
            lock (Cache)
                return Cache.TryGetValue(Files[key], out var t) && t.Status == TaskStatus.RanToCompletion ? t.Result : null;
        }

        /// <summary>
        /// Pour un dessin direct (DrawingContext) : le logo s'il est déjà là, sinon null après avoir lancé son chargement ;
        /// <paramref name="arrived"/> est alors appelé sur le fil de l'interface pour redessiner.
        /// </summary>
        public static ImageSource Ready(string key, Action arrived)
        {
            var image = Peek(key);
            if (image != null || !Known(key)) return image;
            var ui = System.Windows.Threading.Dispatcher.CurrentDispatcher;
            _ = Get(key).ContinueWith(t =>
            {
                if (t.Status == TaskStatus.RanToCompletion && t.Result != null) ui.BeginInvoke(arrived);
            }, TaskScheduler.Default);
            return null;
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

        /// <summary>Logo d'une clé connue, ou null s'il est introuvable (hors ligne, refusé). Un échec n'est pas retenté avant le prochain lancement.</summary>
        public static Task<ImageSource> Get(string key)
        {
            if (!Known(key)) return Task.FromResult<ImageSource>(null);
            var file = Files[key];
            lock (Cache)
            {
                if (Cache.TryGetValue(file, out var t)) return t;
                // Téléchargement et lecture du disque en arrière-plan, décodage sur le fil de l'interface :
                // une image WPF née sur un fil du pool peut s'afficher vide.
                var ui = SynchronizationContext.Current != null ? TaskScheduler.FromCurrentSynchronizationContext() : TaskScheduler.Default;
                Cache[file] = t = Task.Run(() => Load(file)).ContinueWith(b => b.Status == TaskStatus.RanToCompletion ? Decode(b.Result) : null,
                    CancellationToken.None, TaskContinuationOptions.None, ui);
                return t;
            }
        }

        /// <summary>Octets du PNG, depuis Vigie.data\logos ou le dépôt ; null s'il est introuvable ou n'est pas un PNG de taille raisonnable.</summary>
        private static async Task<byte[]> Load(string file)
        {
            var path = Path.Combine(Folder, file + ".png");
            try
            {
                if (File.Exists(path) && new FileInfo(path).Length <= MaxBytes)
                {
                    var kept = File.ReadAllBytes(path);
                    if (IsPng(kept)) return kept;
                }
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { }

            byte[] bytes;
            await Gate.WaitAsync().ConfigureAwait(false);
            try
            {
                using var response = await Http.Value.GetAsync(Base + file + ".png").ConfigureAwait(false);
                if (response.StatusCode != HttpStatusCode.OK || response.RequestMessage.RequestUri.Host != Host) return null;
                bytes = await response.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is HttpRequestException || ex is TaskCanceledException || ex is InvalidOperationException) { return null; }
            finally { Gate.Release(); }

            if (!IsPng(bytes)) return null;
            // Mode Fantôme : rien sur le disque, le logo ne vit que le temps de la session.
            if (Settings.Writable)
                try
                {
                    Directory.CreateDirectory(Folder);
                    File.WriteAllBytes(path, bytes);
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { }
            return bytes;
        }

        private static bool IsPng(byte[] bytes) => bytes != null && bytes.Length >= 64 && bytes.Length <= MaxBytes && bytes.Take(8).SequenceEqual(PngMagic);

        private static readonly byte[] PngMagic = { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };

        /// <summary>Seul un PNG de taille raisonnable est décodé, réduit à 96 px : de quoi rester net sur les écrans à 200 %.</summary>
        private static ImageSource Decode(byte[] bytes)
        {
            if (!IsPng(bytes)) return null;
            try
            {
                var b = new BitmapImage();
                b.BeginInit();
                b.CacheOption = BitmapCacheOption.OnLoad;
                b.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
                b.DecodePixelWidth = 96;
                b.StreamSource = new MemoryStream(bytes, false);
                b.EndInit();
                b.Freeze();
                return b.PixelWidth > 0 ? b : null;
            }
            catch (Exception ex) when (ex is NotSupportedException || ex is FileFormatException || ex is ArgumentException || ex is InvalidOperationException) { return null; }
        }
    }
}

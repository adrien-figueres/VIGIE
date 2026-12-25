using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.ServiceProcess;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using Microsoft.Win32;

namespace Vigie.Core
{
    public enum CleanGroup { System, Apps, Traces }

    public sealed class CleanStats
    {
        public long Bytes;
        public int Files, Skipped, Items;
        public bool Denied;

        public void Add(CleanStats o)
        {
            Bytes += o.Bytes;
            Files += o.Files;
            Skipped += o.Skipped;
            Items += o.Items;
            Denied |= o.Denied;
        }
    }

    /// <summary>Ce qu'il faut balayer. Un dossier (contenu seul), un motif dans un dossier, ou un fichier précis.</summary>
    public sealed class CleanRoot
    {
        public string Path, Pattern;
        public bool SingleFile, RemoveRoot;
        public TimeSpan? MinAge;

        public static CleanRoot Dir(string p, TimeSpan? minAge = null) => new CleanRoot { Path = p, MinAge = minAge };
        public static CleanRoot Match(string p, string pattern) => new CleanRoot { Path = p, Pattern = pattern };
        public static CleanRoot OneFile(string p) => new CleanRoot { Path = p, SingleFile = true };
    }

    public sealed class CleanContext
    {
        public bool AllProfiles;
        public string[] Profiles;

        public static CleanContext Create(bool allProfiles)
        {
            var me = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            var list = new List<string> { me };
            if (allProfiles)
            {
                foreach (var d in CleanEngine.SubDirs(CleanEngine.UsersDir))
                {
                    var n = Path.GetFileName(d);
                    if (n.Equals("Public", StringComparison.OrdinalIgnoreCase) || n.StartsWith("Default", StringComparison.OrdinalIgnoreCase) ||
                        n.Equals("All Users", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                    if (!list.Contains(d, StringComparer.OrdinalIgnoreCase))
                    {
                        list.Add(d);
                    }
                }
            }
            return new CleanContext { AllProfiles = allProfiles, Profiles = list.ToArray() };
        }

        public IEnumerable<string> Local(string rel) => Profiles.Select(p => Path.Combine(p, @"AppData\Local", rel));
        public IEnumerable<string> Roaming(string rel) => Profiles.Select(p => Path.Combine(p, @"AppData\Roaming", rel));
        public IEnumerable<string> LocalLow(string rel) => Profiles.Select(p => Path.Combine(p, @"AppData\LocalLow", rel));
    }

    public sealed class CleanTarget
    {
        public string Id, Title, Desc;
        public CleanGroup Group;
        public Risk Risk = Risk.Safe;
        public bool Default = true, Admin;
        /// <summary>Message ajouté à la confirmation quand la cible est cochée.</summary>
        public string Warning;
        /// <summary>Noms de processus à fermer avant de toucher ces données.</summary>
        public string[] Procs = new string[0];
        public string ProcsLabel;
        public string[] StopServices = new string[0];
        public Func<CleanContext, IEnumerable<CleanRoot>> Roots;
        public Func<CancellationToken, CleanStats> CustomScan, CustomClean;
        /// <summary>Étape préalable au nettoyage, déjà tolérante aux pannes.</summary>
        public Action<Action<string>, CancellationToken> Prepare;

        public string RiskLabel => Risk == Risk.Safe ? "Sans risque" : Risk == Risk.Caution ? "À lire" : "Sensible";
        public bool Running => Procs.Any(CleanEngine.IsRunning);
    }

    public static class CleanCatalog
    {
        private static readonly TimeSpan Day = TimeSpan.FromHours(24);
        private static string Win => Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        private static string ProgData => Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        private static string Sys(string rel) => Path.Combine(Win, rel);

        private static readonly string[] Browsers = { "chrome", "msedge", "brave", "opera", "vivaldi", "firefox" };

        private static readonly string[] ChromiumCaches =
            { "Cache", "Code Cache", "GPUCache", "DawnCache", "DawnGraphiteCache", "DawnWebGPUCache", "GrShaderCache", "GraphiteDawnCache", "ShaderCache", @"Service Worker\CacheStorage", @"Service Worker\ScriptCache" };

        private static readonly string[] ElectronCaches = { "Cache", "Code Cache", "GPUCache", "DawnCache", "DawnGraphiteCache", @"Service Worker\CacheStorage", @"Service Worker\ScriptCache" };

        // Dossiers de données des navigateurs Chromium, relatifs à AppData\Local (Opera vit aussi dans Roaming).
        private static IEnumerable<string> ChromiumData(CleanContext c, string id)
        {
            switch (id)
            {
                case "chrome": return c.Local(@"Google\Chrome\User Data");
                case "edge": return c.Local(@"Microsoft\Edge\User Data");
                case "brave": return c.Local(@"BraveSoftware\Brave-Browser\User Data");
                case "vivaldi": return c.Local(@"Vivaldi\User Data");
                default:
                    return c.Local(@"Opera Software\Opera Stable").Concat(c.Local(@"Opera Software\Opera GX Stable"))
                        .Concat(c.Roaming(@"Opera Software\Opera Stable")).Concat(c.Roaming(@"Opera Software\Opera GX Stable"));
            }
        }

        private static readonly string[] ChromiumIds = { "chrome", "edge", "brave", "vivaldi", "opera" };

        // Tous les profils d'un navigateur : le dossier de données lui-même, puis chaque sous-dossier portant un fichier Preferences.
        private static IEnumerable<string> ChromiumProfiles(string userData)
        {
            yield return userData;
            foreach (var d in CleanEngine.SubDirs(userData))
            {
                if (File.Exists(Path.Combine(d, "Preferences")) || Path.GetFileName(d).StartsWith("Profile ", StringComparison.OrdinalIgnoreCase))
                {
                    yield return d;
                }
            }
        }

        private static IEnumerable<CleanRoot> ChromiumCache(CleanContext c, string id)
            => from ud in ChromiumData(c, id) from p in ChromiumProfiles(ud) from n in ChromiumCaches select CleanRoot.Dir(Path.Combine(p, n));

        private static IEnumerable<CleanRoot> FirefoxCache(CleanContext c)
            => from b in c.Local(@"Mozilla\Firefox\Profiles") from p in CleanEngine.SubDirs(b)
               from n in new[] { "cache2", "startupCache", "thumbnails", "shader-cache" } select CleanRoot.Dir(Path.Combine(p, n));

        private static IEnumerable<CleanRoot> BrowserFiles(CleanContext c, string[] chromium, string[] firefox)
        {
            var a = from id in ChromiumIds from ud in ChromiumData(c, id) from p in ChromiumProfiles(ud).Skip(1).Concat(OperaFlat(id, ud))
                    from f in chromium select CleanRoot.OneFile(Path.Combine(p, f));
            var b = from root in c.Roaming(@"Mozilla\Firefox\Profiles") from p in CleanEngine.SubDirs(root)
                    from f in firefox select CleanRoot.OneFile(Path.Combine(p, f));
            return a.Concat(b);
        }

        private static IEnumerable<string> OperaFlat(string id, string dir)
        {
            if (id == "opera")
            {
                yield return dir;
            }
        }

        private static IEnumerable<CleanRoot> Electron(IEnumerable<string> apps, params string[] extra)
            => from a in apps from n in ElectronCaches.Concat(extra) select CleanRoot.Dir(Path.Combine(a, n));

        private static CleanTarget Sy(string id, string title, string desc, Func<CleanContext, IEnumerable<CleanRoot>> roots, Risk risk = Risk.Safe, bool def = true, bool admin = false)
            => new CleanTarget { Id = id, Title = title, Desc = desc, Group = CleanGroup.System, Roots = roots, Risk = risk, Default = def, Admin = admin };

        private static CleanTarget Ap(string id, string title, string desc, Func<CleanContext, IEnumerable<CleanRoot>> roots, string[] procs, string label, bool def = true, Risk risk = Risk.Safe)
            => new CleanTarget { Id = id, Title = title, Desc = desc, Group = CleanGroup.Apps, Roots = roots, Procs = procs, ProcsLabel = label, Default = def, Risk = risk };

        private static CleanTarget Tr(string id, string title, string desc, Func<CleanContext, IEnumerable<CleanRoot>> roots, Risk risk = Risk.Caution)
            => new CleanTarget { Id = id, Title = title, Desc = desc, Group = CleanGroup.Traces, Roots = roots, Risk = risk, Default = false };

        private static CleanTarget Trc(string id, string title, string desc, Func<CancellationToken, CleanStats> scan, Func<CancellationToken, CleanStats> clean)
            => new CleanTarget { Id = id, Title = title, Desc = desc, Group = CleanGroup.Traces, CustomScan = scan, CustomClean = clean, Risk = Risk.Safe, Default = false };

        private static CleanTarget[] All_;

        public static IReadOnlyList<CleanTarget> All => All_ ??= Build();

        private static CleanTarget[] Build() => new[]
        {
            // ===== Système =====
            Sy("temp-user", "Fichiers temporaires de l'utilisateur", "%TEMP% : fichiers de plus de 24 h seulement, pour épargner les installations en cours.",
                c => c.Local("Temp").Select(p => CleanRoot.Dir(p, Day))),
            Sy("temp-windows", "Fichiers temporaires de Windows", @"C:\Windows\Temp : fichiers de plus de 24 h seulement, pour ne pas casser un installeur en cours.",
                c => new[] { CleanRoot.Dir(Sys("Temp"), Day) }, admin: true),
            new CleanTarget { Id = "wu-cache", Group = CleanGroup.System, Admin = true, Title = "Cache de Windows Update",
                Desc = "Mises à jour déjà téléchargées. Les services sont arrêtés puis relancés.", StopServices = new[] { "wuauserv", "bits" },
                Roots = c => new[] { CleanRoot.Dir(Sys(@"SoftwareDistribution\Download")) } },
            new CleanTarget { Id = "delivery-opt", Group = CleanGroup.System, Admin = true, Title = "Optimisation de la distribution",
                Desc = "Fichiers de mises à jour conservés pour le partage. Le service est arrêté puis relancé.", StopServices = new[] { "dosvc" },
                Roots = c => new[] {
                    CleanRoot.Dir(Sys(@"ServiceProfiles\NetworkService\AppData\Local\Microsoft\Windows\DeliveryOptimization\Cache")),
                    CleanRoot.Dir(Sys(@"SoftwareDistribution\DeliveryOptimization")) } },
            Sy("wer", "Rapports d'erreurs Windows", "Rapports d'erreurs déjà envoyés ou en attente (WER).",
                c => c.Local(@"Microsoft\Windows\WER\ReportArchive").Concat(c.Local(@"Microsoft\Windows\WER\ReportQueue")).Concat(c.Local(@"Microsoft\Windows\WER\Temp"))
                    .Concat(new[] { Path.Combine(ProgData, @"Microsoft\Windows\WER\ReportArchive"), Path.Combine(ProgData, @"Microsoft\Windows\WER\ReportQueue"), Path.Combine(ProgData, @"Microsoft\Windows\WER\Temp") })
                    .Select(p => CleanRoot.Dir(p))),
            Sy("crash-dumps", "Vidages d'applications", "Fichiers .dmp laissés par les applications qui ont planté (CrashDumps).",
                c => c.Local("CrashDumps").Select(p => CleanRoot.Dir(p)), Risk.Caution, false),
            Sy("minidumps", "Minidumps d'écrans bleus", @"C:\Windows\Minidump. À garder si un écran bleu doit encore être analysé.",
                c => new[] { CleanRoot.Dir(Sys("Minidump")) }, Risk.Caution, false, true),
            Sy("memory-dmp", "Vidage mémoire complet", @"C:\Windows\MEMORY.DMP. À garder si un écran bleu doit encore être analysé.",
                c => new[] { CleanRoot.OneFile(Sys("MEMORY.DMP")) }, Risk.Caution, false, true),
            Sy("cbs-logs", "Journaux CBS", @"C:\Windows\Logs\CBS. Le journal en cours reste verrouillé et sera ignoré.",
                c => new[] { CleanRoot.Match(Sys(@"Logs\CBS"), "*.log"), CleanRoot.Match(Sys(@"Logs\CBS"), "*.cab") }, Risk.Safe, true, true),
            Sy("dism-logs", "Journaux DISM", @"C:\Windows\Logs\DISM.",
                c => new[] { CleanRoot.Match(Sys(@"Logs\DISM"), "*.log") }, Risk.Safe, true, true),
            Sy("thumbs", "Miniatures", "Aperçus de l'Explorateur. Reconstruits à la demande, ceux en cours d'utilisation sont ignorés.",
                c => c.Local(@"Microsoft\Windows\Explorer").Select(p => CleanRoot.Match(p, "thumbcache_*.db"))),
            Sy("icons", "Cache d'icônes", "Reconstruit par l'Explorateur. Les fichiers en cours d'utilisation sont ignorés.",
                c => c.Local(@"Microsoft\Windows\Explorer").Select(p => CleanRoot.Match(p, "iconcache_*.db")).Concat(c.Local("").Select(p => CleanRoot.OneFile(Path.Combine(p, "IconCache.db"))))),
            Sy("dx-shaders", "Shaders DirectX", "D3DSCache : recompilés par les jeux et applications 3D, au prix de quelques saccades au premier lancement.",
                c => c.Local("D3DSCache").Select(p => CleanRoot.Dir(p))),
            Sy("amd-cache", "Caches AMD", "DxCache, DxcCache, VkCache et GLCache du pilote AMD.",
                c => new[] { "DxCache", "DxcCache", "VkCache", "GLCache" }.SelectMany(n => c.Local(@"AMD\" + n)).Select(p => CleanRoot.Dir(p))),
            Sy("nvidia-cache", "Caches NVIDIA", "DXCache, GLCache et NV_Cache du pilote NVIDIA.",
                c => c.Local(@"NVIDIA\DXCache").Concat(c.Local(@"NVIDIA\GLCache")).Concat(c.Local(@"NVIDIA\OptixCache")).Concat(c.Local(@"NVIDIA Corporation\NV_Cache")).Select(p => CleanRoot.Dir(p))),
            Sy("intel-cache", "Caches Intel", "ShaderCache du pilote graphique Intel.",
                c => c.LocalLow(@"Intel\ShaderCache").Concat(c.Local(@"Intel\ShaderCache")).Select(p => CleanRoot.Dir(p))),
            Sy("inet-cache", "Cache internet de Windows", "INetCache : fichiers temporaires des composants web de Windows et de certaines applications.",
                c => c.Local(@"Microsoft\Windows\INetCache").Select(p => CleanRoot.Dir(p))),
            Sy("rdp-cache", "Cache du Bureau à distance", "Images mises en cache par le client RDP. À laisser si le client est ouvert.",
                c => c.Local(@"Microsoft\Terminal Server Client\Cache").Select(p => CleanRoot.Dir(p))),
            new CleanTarget { Id = "recycle", Group = CleanGroup.System, Title = "Corbeille", Risk = Risk.Caution,
                Desc = "Vide la Corbeille de ce compte sur tous les lecteurs. Irréversible.", Warning = "La Corbeille sera vidée définitivement.",
                CustomScan = ct => Recycle.Query(), CustomClean = ct => Recycle.Empty() },
            Sy("prefetch", "Prefetch", "Déconseillé : Windows s'en sert pour lancer plus vite les programmes. Le prochain démarrage sera plus lent.",
                c => new[] { CleanRoot.Match(Sys("Prefetch"), "*.pf") }, Risk.Caution, false, true),
            new CleanTarget { Id = "windows-old", Group = CleanGroup.System, Admin = true, Risk = Risk.Danger, Default = false, Title = "Ancienne installation (Windows.old)",
                Desc = "Supprime toute possibilité de revenir à la version précédente de Windows.",
                Warning = "Windows.old sera supprimé : le retour à la version précédente de Windows devient impossible, et les fichiers d'anciens comptes qu'il contient sont perdus.",
                Roots = c => new[] { new CleanRoot { Path = Path.Combine(Path.GetPathRoot(Win), "Windows.old"), RemoveRoot = true } },
                Prepare = (log, ct) => CleanEngine.TakeOwnership(Path.Combine(Path.GetPathRoot(Win), "Windows.old"), log, ct) },

            // ===== Applications et navigateurs =====
            Ap("chrome", "Google Chrome", "Cache de tous les profils. Ni l'historique ni les mots de passe ne sont touchés.", c => ChromiumCache(c, "chrome"), new[] { "chrome" }, "Google Chrome"),
            Ap("edge", "Microsoft Edge", "Cache de tous les profils. Ni l'historique ni les mots de passe ne sont touchés.", c => ChromiumCache(c, "edge"), new[] { "msedge" }, "Microsoft Edge"),
            Ap("brave", "Brave", "Cache de tous les profils.", c => ChromiumCache(c, "brave"), new[] { "brave" }, "Brave"),
            Ap("opera", "Opera", "Cache d'Opera et d'Opera GX.", c => ChromiumCache(c, "opera"), new[] { "opera" }, "Opera"),
            Ap("vivaldi", "Vivaldi", "Cache de tous les profils.", c => ChromiumCache(c, "vivaldi"), new[] { "vivaldi" }, "Vivaldi"),
            Ap("firefox", "Mozilla Firefox", "Cache de tous les profils.", FirefoxCache, new[] { "firefox" }, "Mozilla Firefox"),
            Ap("teams", "Microsoft Teams", "Cache du client Teams, nouveau et classique. Aucun message n'est touché.",
                c => Electron(c.Roaming(@"Microsoft\Teams")).Concat(TeamsNew(c)), new[] { "ms-teams", "Teams" }, "Microsoft Teams"),
            Ap("discord", "Discord", "Cache de l'application.", c => Electron(c.Roaming("discord")), new[] { "Discord" }, "Discord"),
            Ap("spotify", "Spotify", "Musique en cache : à retélécharger à l'écoute. Les titres enregistrés hors ligne peuvent être concernés.",
                c => c.Local(@"Spotify\Data").Concat(c.Local(@"Spotify\Browser\Cache")).Concat(c.Local(@"Packages\SpotifyAB.SpotifyMusic_zpdnekdrzrea0\LocalCache\Spotify\Data")).Select(p => CleanRoot.Dir(p)),
                new[] { "Spotify" }, "Spotify", false, Risk.Caution),
            Ap("slack", "Slack", "Cache de l'application.",
                c => Electron(c.Roaming("Slack")).Concat(Electron(c.Local(@"Packages\com.tinyspeck.slackdesktop_8yrtsj140pw4g\LocalCache\Roaming\Slack"))), new[] { "slack" }, "Slack"),
            Ap("vscode", "Visual Studio Code", "Cache et extensions téléchargées. Paramètres et extensions installées ne sont pas touchés.",
                c => Electron(c.Roaming("Code"), "CachedData", "CachedExtensionVSIXs"), new[] { "Code" }, "Visual Studio Code"),
            Ap("steam", "Steam (cache web)", "Cache du navigateur intégré à Steam. Les jeux ne sont pas touchés.",
                c => c.Local("Steam\\htmlcache").Select(p => CleanRoot.Dir(p)), new[] { "steam", "steamwebhelper" }, "Steam"),
            Ap("epic", "Epic Games (cache web)", "Cache du lanceur Epic Games.",
                c => c.Local(@"EpicGamesLauncher\Saved\webcache").Concat(c.Local(@"EpicGamesLauncher\Saved\webcache_4430")).Concat(c.Local(@"EpicGamesLauncher\Saved\webcache_4147")).Select(p => CleanRoot.Dir(p)),
                new[] { "EpicGamesLauncher" }, "Epic Games"),
            Ap("dev-caches", "Caches npm et pip", "Paquets déjà téléchargés. Les prochaines installations devront les retélécharger.",
                c => c.Local("npm-cache").Concat(c.Roaming("npm-cache")).Concat(c.Local(@"pip\Cache")).Select(p => CleanRoot.Dir(p)), new string[0], null, false, Risk.Caution),

            // ===== Traces d'usage =====
            Tr("recent-docs", "Documents récents", "Raccourcis du dossier Récents de ce compte.",
                c => c.Roaming(@"Microsoft\Windows\Recent").Select(p => CleanRoot.Match(p, "*.lnk"))),
            Trc("run-mru", "Historique de la commande Exécuter", "Commandes tapées dans Win+R, pour le compte courant.",
                ct => MruStats(ExplorerKey + @"\RunMRU"), ct => MruClear(ExplorerKey + @"\RunMRU")),
            Trc("typed-paths", "Chemins saisis dans l'Explorateur", "Adresses tapées dans la barre de l'Explorateur, pour le compte courant.",
                ct => MruStats(ExplorerKey + @"\TypedPaths"), ct => MruClear(ExplorerKey + @"\TypedPaths")),
            Tr("jump-lists", "Listes de raccourcis", "Jump Lists : éléments récents et épinglés dans le clic droit sur la barre des tâches.",
                c => c.Roaming(@"Microsoft\Windows\Recent\AutomaticDestinations").Concat(c.Roaming(@"Microsoft\Windows\Recent\CustomDestinations")).Select(p => CleanRoot.Dir(p))),
            new CleanTarget { Id = "browser-history", Group = CleanGroup.Traces, Title = "Historique des navigateurs", Risk = Risk.Caution, Default = false,
                Desc = "Chromium : sites visités. Firefox : formulaires seulement, son historique partage le fichier des favoris.",
                Warning = "L'historique de navigation sera effacé.",
                Procs = Browsers, ProcsLabel = "les navigateurs",
                Roots = c => BrowserFiles(c, new[] { "History", "History-journal", "Visited Links", "Top Sites", "Top Sites-journal" }, new[] { "formhistory.sqlite" }) },
            new CleanTarget { Id = "browser-cookies", Group = CleanGroup.Traces, Title = "Cookies des navigateurs", Risk = Risk.Danger, Default = false,
                Desc = "Déconnecte l'utilisateur de tous les sites. Prévoir ses mots de passe et ses codes à deux facteurs.",
                Warning = "Les cookies seront effacés : l'utilisateur sera déconnecté de tous ses sites et devra se réauthentifier.",
                Procs = Browsers, ProcsLabel = "les navigateurs",
                Roots = c => BrowserFiles(c, new[] { @"Network\Cookies", @"Network\Cookies-journal", "Cookies", "Cookies-journal" }, new[] { "cookies.sqlite", "cookies.sqlite-wal", "cookies.sqlite-shm" }) },
            Trc("clipboard", "Presse-papiers", "Contenu courant et historique Win+V, hors éléments épinglés.",
                ct => new CleanStats { Items = 1 }, ct => ClipboardClear()),
            Trc("dns-cache", "Cache DNS", "Noms de sites récemment résolus, purgés par ipconfig /flushdns.",
                ct => new CleanStats { Items = 1 }, ct => DnsFlush(ct)),
        };

        private static IEnumerable<CleanRoot> TeamsNew(CleanContext c)
        {
            foreach (var w in c.Local(@"Packages\MSTeams_8wekyb3d8bbwe\LocalCache\Microsoft\MSTeams\EBWebView"))
            {
                foreach (var r in Electron(ChromiumProfilesSub(w)))
                {
                    yield return r;
                }
            }
        }

        private static IEnumerable<string> ChromiumProfilesSub(string dir) => new[] { dir }.Concat(CleanEngine.SubDirs(dir));

        private const string ExplorerKey = @"Software\Microsoft\Windows\CurrentVersion\Explorer";

        private static CleanStats MruStats(string path)
        {
            try
            {
                using var b = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Registry64);
                using var k = b.OpenSubKey(path);
                return new CleanStats { Items = k?.GetValueNames().Count(n => n.Length > 0) ?? 0 };
            }
            catch
            {
                return new CleanStats { Denied = true };
            }
        }

        private static CleanStats MruClear(string path)
        {
            var s = new CleanStats();
            using var b = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Registry64);
            using var k = b.OpenSubKey(path, true);
            if (k == null)
            {
                return s;
            }
            foreach (var n in k.GetValueNames().Where(n => n.Length > 0))
            {
                try
                {
                    k.DeleteValue(n, false);
                    s.Items++;
                }
                catch
                {
                    s.Skipped++;
                }
            }
            return s;
        }

        private static CleanStats ClipboardClear()
        {
            var s = new CleanStats();
            try
            {
                Application.Current.Dispatcher.Invoke(new Action(Clipboard.Clear));
                s.Items++;
            }
            catch
            {
                s.Skipped++;
            }
            // L'historique Win+V n'a pas d'API Win32 : passage par WinRT depuis PowerShell.
            var r = Sh.Ps("[void][Windows.ApplicationModel.DataTransfer.Clipboard,Windows.ApplicationModel.DataTransfer,ContentType=WindowsRuntime];" +
                          "[Windows.ApplicationModel.DataTransfer.Clipboard]::ClearHistory()").GetAwaiter().GetResult();
            if (r.Ok)
            {
                s.Items++;
            }
            else
            {
                s.Skipped++;
            }
            return s;
        }

        private static CleanStats DnsFlush(CancellationToken ct)
        {
            var r = Sh.Run(Sh.System32("ipconfig.exe"), "/flushdns", null, ct).GetAwaiter().GetResult();
            return r.Ok ? new CleanStats { Items = 1 } : new CleanStats { Skipped = 1 };
        }
    }

    /// <summary>Corbeille, par les API du Shell.</summary>
    internal static class Recycle
    {
        [StructLayout(LayoutKind.Sequential, Pack = 8)]
        private struct Info64
        {
            public int cbSize;
            public long Size, Items;
        }

        [StructLayout(LayoutKind.Sequential, Pack = 1)]
        private struct Info32
        {
            public int cbSize;
            public long Size, Items;
        }

        [DllImport("shell32.dll", EntryPoint = "SHQueryRecycleBinW", CharSet = CharSet.Unicode)]
        private static extern int Query64(string root, ref Info64 info);

        [DllImport("shell32.dll", EntryPoint = "SHQueryRecycleBinW", CharSet = CharSet.Unicode)]
        private static extern int Query32(string root, ref Info32 info);

        [DllImport("shell32.dll", EntryPoint = "SHEmptyRecycleBinW", CharSet = CharSet.Unicode)]
        private static extern int SHEmptyRecycleBin(IntPtr hwnd, string root, int flags);

        private const int NoConfirmation = 1, NoProgressUi = 2, NoSound = 4;

        public static CleanStats Query()
        {
            try
            {
                if (IntPtr.Size == 8)
                {
                    var i = new Info64 { cbSize = Marshal.SizeOf<Info64>() };
                    return Query64(null, ref i) == 0 ? new CleanStats { Bytes = i.Size, Files = (int)i.Items } : new CleanStats { Denied = true };
                }
                var j = new Info32 { cbSize = Marshal.SizeOf<Info32>() };
                return Query32(null, ref j) == 0 ? new CleanStats { Bytes = j.Size, Files = (int)j.Items } : new CleanStats { Denied = true };
            }
            catch
            {
                return new CleanStats { Denied = true };
            }
        }

        public static CleanStats Empty()
        {
            var before = Query();
            var hr = SHEmptyRecycleBin(IntPtr.Zero, null, NoConfirmation | NoProgressUi | NoSound);
            // S_OK attendu ; une Corbeille déjà vide n'est pas une erreur, et rien n'a alors été compté.
            return hr == 0 ? before : new CleanStats { Skipped = before.Files };
        }
    }

    /// <summary>
    /// Moteur de balayage. Mesure et suppression partagent le même parcours pour que l'estimation dise la vérité.
    /// API Win32 directes : FindFirstFile permet de voir un point de réanalyse sans jamais le traverser.
    /// </summary>
    public static class CleanEngine
    {
        private const int AttrReadOnly = 0x1, AttrDirectory = 0x10, AttrReparse = 0x400, AttrNormal = 0x80, ErrAccessDenied = 5;

        // FILETIME est aligné sur 4 octets : sans Pack = 4, les champs suivants seraient décalés.
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode, Pack = 4)]
        private struct FindData
        {
            public int Attributes;
            public long CreationTime, LastAccessTime, LastWriteTime;
            public uint SizeHigh, SizeLow;
            public uint Reserved0, Reserved1;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string Name;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 14)] public string AltName;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr FindFirstFileExW(string name, int level, out FindData data, int op, IntPtr filter, int flags);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool FindNextFileW(IntPtr h, out FindData data);
        [DllImport("kernel32.dll")]
        private static extern bool FindClose(IntPtr h);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool DeleteFileW(string p);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool RemoveDirectoryW(string p);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool SetFileAttributesW(string p, int attr);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern int GetFileAttributesW(string p);

        private static readonly IntPtr Invalid = new IntPtr(-1);
        private const int FindExInfoBasic = 1, FindExLargeFetch = 2;

        private struct Entry
        {
            public string Name;
            public int Attr;
            public long Size;
            public DateTime Write;
        }

        private static string Long(string p) => p.StartsWith(@"\\?\", StringComparison.Ordinal) ? p : @"\\?\" + p;
        private static bool IsDir(int a) => (a & AttrDirectory) != 0;
        private static bool IsLink(int a) => (a & AttrReparse) != 0;

        // Déduit de %PUBLIC% : reste juste sous SYSTEM, où le parent du profil courant n'est pas le dossier des comptes.
        public static string UsersDir
        {
            get
            {
                var pub = Environment.GetEnvironmentVariable("PUBLIC");
                return Path.GetDirectoryName(string.IsNullOrEmpty(pub) ? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) : pub) ?? "";
            }
        }

        /// <summary>Garde-fou absolu, quel que soit le catalogue : aucune racine système, de profil ou de lecteur.</summary>
        public static bool IsSafeRoot(string path, out string why)
        {
            why = null;
            if (string.IsNullOrWhiteSpace(path))
            {
                why = "racine vide";
                return false;
            }
            if (path.StartsWith(@"\\", StringComparison.Ordinal))
            {
                why = "chemin réseau ou spécial refusé";
                return false;
            }
            // « C: » ou « C:dossier » sont relatifs au dossier courant du lecteur : GetFullPath les rendrait trompeurs.
            if (!Regex.IsMatch(path, @"^[A-Za-z]:\\"))
            {
                why = "chemin absolu requis";
                return false;
            }
            if (path.IndexOfAny(new[] { '*', '?', '"', '<', '>', '|' }) >= 0)
            {
                why = "caractères interdits";
                return false;
            }
            string full;
            try
            {
                full = Path.GetFullPath(path).TrimEnd('\\');
            }
            catch
            {
                why = "chemin invalide";
                return false;
            }
            if (!Regex.IsMatch(full, @"^[A-Za-z]:\\."))
            {
                why = "racine de lecteur refusée";
                return false;
            }

            var leaf = full.Substring(3);
            string[] topLevel = { "Windows", "Users", "Program Files", "Program Files (x86)", "ProgramData", "Documents and Settings", "System Volume Information" };
            if (topLevel.Contains(leaf, StringComparer.OrdinalIgnoreCase))
            {
                why = "dossier système refusé";
                return false;
            }

            var win = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            foreach (var f in new[] { win, Path.Combine(win, "System32"), Path.Combine(win, "SysWOW64"), Path.Combine(win, "WinSxS"), UsersDir })
            {
                if (full.Equals(f.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
                {
                    why = "dossier système refusé";
                    return false;
                }
            }

            // Le profil et ses dossiers AppData ne sont jamais une racine : seuls leurs sous-dossiers de cache le sont.
            if (UsersDir.Length > 0 && Regex.IsMatch(full, "^" + Regex.Escape(UsersDir) + @"\\[^\\]+(\\AppData(\\(Local|Roaming|LocalLow))?)?$", RegexOptions.IgnoreCase))
            {
                why = "dossier de profil refusé";
                return false;
            }
            return true;
        }

        public static IEnumerable<string> SubDirs(string dir)
        {
            var list = new List<string>();
            if (string.IsNullOrEmpty(dir) || dir.StartsWith(@"\\", StringComparison.Ordinal))
            {
                return list;
            }
            foreach (var e in List(dir, "*", out _))
            {
                if (IsDir(e.Attr) && !IsLink(e.Attr))
                {
                    list.Add(Path.Combine(dir, e.Name));
                }
            }
            return list;
        }

        private static List<Entry> List(string dir, string pattern, out bool denied)
        {
            denied = false;
            var items = new List<Entry>();
            var h = FindFirstFileExW(Long(dir.TrimEnd('\\')) + "\\" + pattern, FindExInfoBasic, out var d, 0, IntPtr.Zero, FindExLargeFetch);
            if (h == Invalid)
            {
                denied = Marshal.GetLastWin32Error() == ErrAccessDenied;
                return items;
            }
            try
            {
                do
                {
                    if (d.Name == "." || d.Name == "..")
                    {
                        continue;
                    }
                    items.Add(new Entry
                    {
                        Name = d.Name,
                        Attr = d.Attributes,
                        Size = ((long)d.SizeHigh << 32) | d.SizeLow,
                        Write = ToDate(d.LastWriteTime)
                    });
                }
                while (FindNextFileW(h, out d));
            }
            finally
            {
                FindClose(h);
            }
            return items;
        }

        private static DateTime ToDate(long ft) => ft > 0 && ft < 2650467743999999999L ? DateTime.FromFileTimeUtc(ft) : DateTime.MinValue;

        private static bool Exists(string p, out int attr)
        {
            attr = GetFileAttributesW(Long(p));
            return attr != -1;
        }

        private static bool IsUnder(string path, string root)
            => path.StartsWith(root + "\\", StringComparison.OrdinalIgnoreCase) && path.IndexOf(@"\..\", StringComparison.Ordinal) < 0;

        /// <summary>Mesure une racine sans rien modifier.</summary>
        public static void Measure(CleanRoot r, CleanStats s, CancellationToken ct) => Sweep(r, s, false, ct);

        /// <summary>Supprime le contenu d'une racine. Ne lève que l'annulation.</summary>
        public static void Delete(CleanRoot r, CleanStats s, CancellationToken ct) => Sweep(r, s, true, ct);

        private static void Sweep(CleanRoot r, CleanStats s, bool del, CancellationToken ct)
        {
            if (r.SingleFile)
            {
                OneFile(r.Path, s, del);
                return;
            }

            if (!IsSafeRoot(r.Path, out _))
            {
                s.Skipped++;
                return;
            }
            var root = Path.GetFullPath(r.Path).TrimEnd('\\');
            if (!Exists(root, out var attr))
            {
                return;
            }
            // Une racine qui est elle-même un lien pointerait ailleurs : on ne la traverse pas.
            if (!IsDir(attr) || IsLink(attr))
            {
                s.Skipped++;
                return;
            }

            var cutoff = r.MinAge.HasValue ? DateTime.UtcNow - r.MinAge.Value : (DateTime?)null;
            Walk(root, root, r, cutoff, s, del, ct);
            if (del && r.RemoveRoot && !RemoveDirectoryW(Long(root)))
            {
                s.Skipped++;
            }
        }

        private static void OneFile(string path, CleanStats s, bool del)
        {
            if (string.IsNullOrWhiteSpace(path) || path.StartsWith(@"\\", StringComparison.Ordinal) || !Regex.IsMatch(path, @"^[A-Za-z]:\\."))
            {
                s.Skipped++;
                return;
            }
            if (!Exists(path, out var attr))
            {
                return;
            }
            if (IsDir(attr))
            {
                s.Skipped++;
                return;
            }
            var entry = List(Path.GetDirectoryName(path), Path.GetFileName(path), out var denied).FirstOrDefault();
            if (denied)
            {
                s.Denied = true;
                return;
            }
            RemoveFile(path, entry.Size, attr, s, del);
        }

        // Renvoie true si le dossier est vide à l'issue du parcours (ou le serait, en mesure).
        private static bool Walk(string root, string dir, CleanRoot r, DateTime? cutoff, CleanStats s, bool del, CancellationToken ct)
        {
            var files = List(dir, r.Pattern ?? "*", out var denied);
            if (denied)
            {
                s.Denied = true;
                return false;
            }

            var empty = r.Pattern == null;
            foreach (var e in files)
            {
                ct.ThrowIfCancellationRequested();
                var full = dir + "\\" + e.Name;
                if (!IsUnder(full, root))
                {
                    s.Skipped++;
                    empty = false;
                    continue;
                }

                var young = cutoff.HasValue && e.Write > cutoff.Value;

                if (IsLink(e.Attr))
                {
                    // Lien, jonction ou point de montage : on retire le lien lui-même, jamais sa cible.
                    if (young)
                    {
                        empty = false;
                        continue;
                    }
                    if (!RemoveLink(full, e.Attr, s, del))
                    {
                        empty = false;
                    }
                }
                else if (IsDir(e.Attr))
                {
                    if (r.Pattern != null)
                    {
                        continue;
                    }
                    // Un dossier récent est peut-être celui d'un installeur en cours : on n'y entre pas.
                    if (young)
                    {
                        empty = false;
                        continue;
                    }
                    if (!Walk(root, full, r, cutoff, s, del, ct))
                    {
                        empty = false;
                        continue;
                    }
                    if (del && !RemoveDirectoryW(Long(full)))
                    {
                        empty = false;
                        s.Skipped++;
                    }
                }
                else
                {
                    if (young)
                    {
                        empty = false;
                        continue;
                    }
                    if (!RemoveFile(full, e.Size, e.Attr, s, del))
                    {
                        empty = false;
                    }
                }
            }
            return empty;
        }

        private static bool RemoveLink(string full, int attr, CleanStats s, bool del)
        {
            if (!del)
            {
                s.Files++;
                return true;
            }
            if (IsDir(attr) ? RemoveDirectoryW(Long(full)) : DeleteFileW(Long(full)))
            {
                s.Files++;
                return true;
            }
            s.Skipped++;
            return false;
        }

        private static bool RemoveFile(string full, long size, int attr, CleanStats s, bool del)
        {
            if (!del)
            {
                s.Bytes += size;
                s.Files++;
                return true;
            }
            var p = Long(full);
            if ((attr & AttrReadOnly) != 0)
            {
                SetFileAttributesW(p, AttrNormal);
            }
            if (DeleteFileW(p))
            {
                s.Bytes += size;
                s.Files++;
                return true;
            }
            s.Skipped++;
            return false;
        }

        /// <summary>Taille d'un dossier sans traverser de lien. Sert aussi à l'inventaire des applications.</summary>
        public static long DirSize(string dir, CancellationToken ct)
        {
            if (string.IsNullOrEmpty(dir) || dir.StartsWith(@"\\", StringComparison.Ordinal))
            {
                return 0;
            }
            long total = 0;
            var stack = new Stack<string>();
            stack.Push(dir.TrimEnd('\\'));
            while (stack.Count > 0)
            {
                ct.ThrowIfCancellationRequested();
                var d = stack.Pop();
                foreach (var e in List(d, "*", out _))
                {
                    if (IsLink(e.Attr))
                    {
                        continue;
                    }
                    if (IsDir(e.Attr))
                    {
                        stack.Push(d + "\\" + e.Name);
                    }
                    else
                    {
                        total += e.Size;
                    }
                }
            }
            return total;
        }

        public static CleanStats Scan(CleanTarget t, CleanContext c, CancellationToken ct)
        {
            if (t.CustomScan != null)
            {
                return t.CustomScan(ct);
            }
            var s = new CleanStats();
            foreach (var r in t.Roots(c))
            {
                ct.ThrowIfCancellationRequested();
                Measure(r, s, ct);
            }
            return s;
        }

        /// <summary>Nettoie une cible. Les services arrêtés sont toujours relancés, y compris sur erreur ou annulation.</summary>
        public static CleanStats Clean(CleanTarget t, CleanContext c, Action<string> log, CancellationToken ct)
        {
            var s = new CleanStats();
            var restart = new List<ServiceController>();
            try
            {
                foreach (var name in t.StopServices)
                {
                    var sc = new ServiceController(name);
                    bool running;
                    try
                    {
                        running = sc.Status != ServiceControllerStatus.Stopped;
                    }
                    catch (InvalidOperationException)
                    {
                        sc.Dispose();
                        continue;
                    }
                    if (!running)
                    {
                        sc.Dispose();
                        continue;
                    }

                    log("Arrêt du service " + name);
                    // Le service compte comme à relancer dès la demande d'arrêt : un arrêt qui échoue en route doit aussi être rattrapé.
                    restart.Add(sc);
                    sc.Stop();
                    sc.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(30));
                }

                t.Prepare?.Invoke(log, ct);

                if (t.CustomClean != null)
                {
                    s.Add(t.CustomClean(ct));
                }
                else
                {
                    foreach (var r in t.Roots(c))
                    {
                        ct.ThrowIfCancellationRequested();
                        Delete(r, s, ct);
                    }
                }
            }
            catch (Exception ex) when (ex is InvalidOperationException || ex is Win32Exception || ex is System.ServiceProcess.TimeoutException)
            {
                log("Cible abandonnée : " + ex.Message);
                s.Skipped++;
            }
            finally
            {
                foreach (var sc in restart)
                {
                    try
                    {
                        sc.Refresh();
                        if (sc.Status == ServiceControllerStatus.Stopped)
                        {
                            sc.Start();
                            log("Relance du service " + sc.ServiceName);
                        }
                    }
                    catch (Exception ex)
                    {
                        log("Échec de la relance de " + sc.ServiceName + " : " + ex.Message);
                    }
                    sc.Dispose();
                }
            }
            return s;
        }

        // Windows.old appartient à TrustedInstaller. SID Administrateurs : aucune dépendance à la langue de Windows, et /L ne suit pas les liens.
        internal static void TakeOwnership(string path, Action<string> log, CancellationToken ct)
        {
            if (!IsSafeRoot(path, out _) || !Exists(path, out _))
            {
                return;
            }
            log("Prise de possession de " + path);
            var q = "\"" + path + "\"";
            Sh.Run(Sh.System32("icacls.exe"), q + " /setowner *S-1-5-32-544 /T /C /L /Q", null, ct).GetAwaiter().GetResult();
            Sh.Run(Sh.System32("icacls.exe"), q + " /grant *S-1-5-32-544:F /T /C /L /Q", null, ct).GetAwaiter().GetResult();
        }

        public static bool IsRunning(string name)
        {
            try
            {
                var p = System.Diagnostics.Process.GetProcessesByName(name);
                foreach (var x in p)
                {
                    x.Dispose();
                }
                return p.Length > 0;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>Demande aux fenêtres de se fermer, comme un clic sur la croix. Ne tue rien : l'utilisateur garde la main sur ses onglets.</summary>
        public static async Task CloseGracefully(IEnumerable<string> names)
        {
            var list = names.Distinct().ToList();
            foreach (var n in list)
            {
                foreach (var p in System.Diagnostics.Process.GetProcessesByName(n))
                {
                    try
                    {
                        if (p.MainWindowHandle != IntPtr.Zero)
                        {
                            p.CloseMainWindow();
                        }
                    }
                    catch { }
                    p.Dispose();
                }
            }

            for (var i = 0; i < 16 && list.Any(IsRunning); i++)
            {
                await Task.Delay(500).ConfigureAwait(true);
            }
        }
    }
}

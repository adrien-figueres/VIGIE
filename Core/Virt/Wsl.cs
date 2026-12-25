using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Microsoft.Win32;
using Vigie.Core.Term;

namespace Vigie.Core.Virt
{
    public sealed class WslDistro
    {
        public string Name { get; set; }
        public int Version { get; set; }
        public bool Running { get; set; }
        public bool IsDefault { get; set; }
        public long DiskBytes { get; set; }

        /// <summary>Distribution gérée par une application (Docker Desktop) : la supprimer casserait cette application.</summary>
        public bool Managed => Name.StartsWith("docker-desktop", StringComparison.OrdinalIgnoreCase);

        public string Family => Hangar.Family(Name);
        public string StateText => Running ? "En marche" : "Arrêtée";
        public string Detail => "WSL " + Version + (DiskBytes > 0 ? " · " + Fmt.Size(DiskBytes) : "") + (IsDefault ? " · par défaut" : "") + (Managed ? " · gérée par Docker" : "");
    }

    public sealed class WslOnline
    {
        public string Name { get; set; }
        public string Title { get; set; }
        public string Family => Hangar.Family(Name);
    }

    /// <summary>Ce qui sépare ce poste d'un WSL utilisable.</summary>
    public enum WslState
    {
        NotOffered,     // Windows trop ancien ou sans le composant
        Disabled,       // à activer
        RebootRequired, // activé, attend le redémarrage
        Ready
    }

    /// <summary>
    /// Pilotage de wsl.exe. Toujours par chemin absolu : Windows chercherait sinon d'abord à côté de Vigie, ce qui sur une clé USB
    /// permettrait de lui substituer un autre programme. Noms et chemins passent par <see cref="CheckName"/> et <see cref="CheckPath"/>.
    /// </summary>
    public static class Wsl
    {
        private static readonly Regex NameRx = new Regex(@"^[A-Za-z0-9][A-Za-z0-9._\-]{0,63}\z", RegexOptions.Compiled);
        private static readonly Regex RowRx = new Regex(@"^\s*(\*)?\s*(\S+)\s+\S.*?\s+(\d)\s*$", RegexOptions.Compiled);
        private static readonly Regex OnlineRx = new Regex(@"^(\S+)\s{2,}(\S.*?)\s*$", RegexOptions.Compiled);

        public static string Exe => Path.Combine(Environment.SystemDirectory, "wsl.exe");
        public static bool Available => File.Exists(Exe);
        public static bool TerminalAvailable => Available && ConPty.Supported;

        /// <summary>Installer, importer ou exporter écrit sur le disque : ce n'est pas compatible avec le mode Fantôme.</summary>
        public static bool WritesAllowed => !Settings.Current.Ghost;

        public static bool IsValidName(string name) => name != null && NameRx.IsMatch(name);

        internal static string CheckName(string name)
        {
            if (!IsValidName(name))
            {
                throw new ArgumentException("Nom de distribution refusé : " + name);
            }
            return name;
        }

        /// <summary>Chemin local absolu entre guillemets, seule forme acceptée sur la ligne de commande.</summary>
        internal static string CheckPath(string path)
        {
            if (string.IsNullOrWhiteSpace(path) || !Regex.IsMatch(path, @"^[A-Za-z]:\\") || path.IndexOfAny(new[] { '"', '\r', '\n' }) >= 0)
            {
                throw new ArgumentException("Chemin refusé : indiquez un chemin local complet, par exemple D:\\WSL\\Ubuntu.");
            }
            // Un antislash final échapperait le guillemet fermant.
            return "\"" + path.TrimEnd('\\') + (path.TrimEnd('\\').Length == 2 ? "\\\\" : "") + "\"";
        }

        private static Task<ShResult> Run(string args, Action<string> onLine = null, System.Threading.CancellationToken ct = default)
            => Sh.Run(Exe, args, onLine, ct, Encoding.Unicode);

        // ---------- État ----------

        /// <summary>Win32_OptionalFeature peut garder l'ancien état jusqu'au redémarrage : on retient ce qu'on vient de faire.</summary>
        public static bool ActivatedThisRun { get; set; }

        /// <summary>
        /// Lu sans lancer wsl.exe : sur un poste où WSL manque, celui-ci peut attendre une touche sans fin.
        /// WSLService est le WSL du Store, LxssManager celui intégré à Windows.
        /// </summary>
        public static Task<WslState> Diagnose() => Task.Run(() =>
        {
            // Une seule requête pour les deux fonctionnalités : chacune énumère toutes celles de Windows, ce qui coûte une à deux secondes.
            var f = HyperV.FeatureStates("Microsoft-Windows-Subsystem-Linux", "VirtualMachinePlatform");
            return Classify(f[0], f[1], ServiceExists("WSLService"), ServiceExists("LxssManager"), ActivatedThisRun);
        });

        /// <summary>Séparé des sondes pour rester testable. InstallState : 1 activée, 2 désactivée, 3 ou 0 absente.</summary>
        internal static WslState Classify(int linux, int platform, bool store, bool inbox, bool activated)
        {
            if (activated)
            {
                return WslState.RebootRequired;
            }
            // Sans la plateforme de machine virtuelle, toute distribution WSL 2, celles du catalogue comprises, refuse de démarrer.
            if ((store || (inbox && linux == 1)) && platform != 2)
            {
                return WslState.Ready;
            }
            if (linux == 1 && platform != 2 && !store && !inbox)
            {
                return WslState.RebootRequired;
            }
            if (linux != 1 && linux != 2 && !store)
            {
                return WslState.NotOffered;
            }
            return WslState.Disabled;
        }

        private static bool ServiceExists(string name)
        {
            using var k = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\" + name);
            return k != null;
        }

        // ---------- Lecture ----------

        private static Task<List<WslDistro>> _listing;

        /// <summary>
        /// À l'ouverture de Virtualisation, la page, la flotte du Hangar et Docker demandent la liste en même temps :
        /// une lecture déjà en cours est partagée plutôt que de lancer quatre wsl.exe de plus. Chaque appelant reçoit sa copie de la liste.
        /// <paramref name="fresh"/> force une lecture neuve, pour vérifier ce qu'une installation vient de faire.
        /// </summary>
        public static async Task<List<WslDistro>> List(bool fresh = false)
        {
            var t = _listing;
            if (fresh || t == null || t.IsCompleted)
            {
                _listing = t = ReadList();
            }
            return new List<WslDistro>(await t.ConfigureAwait(false));
        }

        private static async Task<List<WslDistro>> ReadList()
        {
            var list = new List<WslDistro>();
            if (!Available)
            {
                return list;
            }
            using var limit = new System.Threading.CancellationTokenSource(30000);
            // Les deux lectures partent ensemble : wsl.exe met souvent plus d'une seconde à répondre.
            var allTask = Run("--list --verbose", null, limit.Token);
            var runningTask = Run("--list --running --quiet", null, limit.Token);
            await Task.WhenAll(allTask, runningTask).ConfigureAwait(false);
            var all = allTask.Result;
            if (all.Code != 0 || all.Canceled)
            {
                return list;
            }
            var running = runningTask.Result;
            var up = new HashSet<string>(Lines(running.Out), StringComparer.OrdinalIgnoreCase);
            var disks = DiskSizes();

            foreach (var row in Lines(all.Out))
            {
                var m = RowRx.Match(row);
                if (!m.Success)
                {
                    continue;
                }
                var name = m.Groups[2].Value;
                list.Add(new WslDistro
                {
                    Name = name,
                    IsDefault = m.Groups[1].Success,
                    Version = int.Parse(m.Groups[3].Value),
                    Running = up.Contains(name),
                    DiskBytes = disks.TryGetValue(name, out var size) ? size : 0
                });
            }
            return list.OrderByDescending(d => d.IsDefault).ThenBy(d => d.Managed).ThenBy(d => d.Name).ToList();
        }

        private static Task<List<WslOnline>> _online;

        /// <summary>
        /// Distributions proposées par Microsoft, lues une fois par session, à l'ouverture de l'assistant d'installation.
        /// Vide si le catalogue n'est pas joignable, et alors relu au prochain appel.
        /// </summary>
        public static Task<List<WslOnline>> Online()
        {
            var t = _online;
            // Annulée (wsl.exe resté muet 30 s) ou en échec, la tâche n'a pas de Result lisible : on relit.
            if (t == null || (t.IsCompleted && (t.Status != TaskStatus.RanToCompletion || t.Result.Count == 0)))
            {
                _online = t = ReadOnline();
            }
            return t;
        }

        private static async Task<List<WslOnline>> ReadOnline()
        {
            // Le manifeste lu directement : wsl --list --online lit le même, mais démarre d'abord le service WSL.
            try
            {
                using var cts = new System.Threading.CancellationTokenSource(10000);
                var list = ParseOnline(await IsoFetcher.ReadText(Hangar.Manifest, cts.Token).ConfigureAwait(false));
                if (list.Count > 0)
                {
                    return list;
                }
            }
            // Réseau, refus ou JSON inattendu : quelle que soit la panne du manifeste, wsl.exe reste le recours.
            catch (Exception) { }

            // Sur un poste où WSL n'est pas installé, wsl.exe peut attendre une touche qui ne viendra jamais.
            using var limit = new System.Threading.CancellationTokenSource(30000);
            ShResult r;
            try
            {
                r = await Run("--list --online", null, limit.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return new List<WslOnline>();
            } // la page affiche « catalogue injoignable »
            return Lines(r.Out)
                .SkipWhile(l => !l.StartsWith("NAME", StringComparison.Ordinal))
                .Skip(1)
                .Select(l => OnlineRx.Match(l))
                .Where(m => m.Success && IsValidName(m.Groups[1].Value))
                .Select(m => new WslOnline { Name = m.Groups[1].Value, Title = m.Groups[2].Value })
                .ToList();
        }

        /// <summary>Noms du manifeste installables sur cette architecture, formes récentes d'abord, comme les liste wsl --list --online.</summary>
        internal static List<WslOnline> ParseOnline(string json)
        {
            var root = Json.ToRows(json).FirstOrDefault();
            if (root == null)
            {
                return new List<WslOnline>();
            }
            var arm = System.Runtime.InteropServices.RuntimeInformation.OSArchitecture == System.Runtime.InteropServices.Architecture.Arm64;
            var modern = (root["ModernDistributions"] as Dictionary<string, object>)?.Values.OfType<System.Collections.IEnumerable>()
                .SelectMany(f => f.OfType<Dictionary<string, object>>()).Select(d => new Row(d))
                .Where(r => r[arm ? "Arm64Url" : "Amd64Url"] != null) ?? Enumerable.Empty<Row>();
            var legacy = root.Rows("Distributions").Where(r => r.B(arm ? "Arm64" : "Amd64"));
            return modern.Concat(legacy)
                .Where(r => IsValidName(r.S("Name")) && !string.IsNullOrWhiteSpace(r.S("FriendlyName")))
                .GroupBy(r => r.S("Name"), StringComparer.OrdinalIgnoreCase).Select(g => g.First())
                .Select(r => new WslOnline { Name = r.S("Name"), Title = r.S("FriendlyName") })
                .ToList();
        }

        private static IEnumerable<string> Lines(string text) =>
            (text ?? "").Replace("\uFEFF", "").Replace("\0", "").Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(l => l.TrimEnd()).Where(l => l.Length > 0);

        /// <summary>Taille du disque virtuel de chaque distribution, lue sans démarrer WSL.</summary>
        private static Dictionary<string, long> DiskSizes()
        {
            var sizes = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            try
            {
                using var root = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Lxss");
                if (root == null)
                {
                    return sizes;
                }
                foreach (var id in root.GetSubKeyNames())
                {
                    using var k = root.OpenSubKey(id);
                    var name = k?.GetValue("DistributionName") as string;
                    var path = k?.GetValue("BasePath") as string;
                    if (name == null || path == null)
                    {
                        continue;
                    }
                    var vhd = Path.Combine(path.Replace(@"\\?\", ""), (k.GetValue("VhdFileName") as string) ?? "ext4.vhdx");
                    if (File.Exists(vhd))
                    {
                        sizes[name] = new FileInfo(vhd).Length;
                    }
                }
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is System.Security.SecurityException || ex is ArgumentException) { }
            return sizes;
        }

        private static readonly Regex UserRx = new Regex(@"^[A-Za-z_][A-Za-z0-9_.\-]{0,31}\z", RegexOptions.Compiled);

        private static T FromKey<T>(string name, Func<RegistryKey, T> read)
        {
            using var root = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Lxss");
            if (root == null)
            {
                return default;
            }
            foreach (var id in root.GetSubKeyNames())
            {
                using var k = root.OpenSubKey(id);
                if (string.Equals(k?.GetValue("DistributionName") as string, name, StringComparison.OrdinalIgnoreCase))
                {
                    return read(k);
                }
            }
            return default;
        }

        public static string BasePath(string name) => FromKey(name, k => (k.GetValue("BasePath") as string)?.Replace(@"\\?\", ""));

        /// <summary>Utilisateur par défaut de la distribution, null pour root. Démarre la distribution pour lire son fichier passwd.</summary>
        public static async Task<string> DefaultUser(string name)
        {
            var uid = FromKey<int?>(name, k => k.GetValue("DefaultUid") as int?);
            if (uid == null || uid == 0)
            {
                return null;
            }
            var r = await Sh.Run(Exe, "-d " + CheckName(name) + " -u root -- cat /etc/passwd", null, default, new UTF8Encoding(false)).ConfigureAwait(false);
            return Lines(r.Out).Select(l => l.Split(':')).Where(f => f.Length > 2 && f[2] == uid.ToString() && UserRx.IsMatch(f[0])).Select(f => f[0]).FirstOrDefault();
        }

        public static async Task<bool> SetDefaultUser(string name, string user) =>
            user == null || await Quick("Utilisateur par défaut de " + name, "--manage " + CheckName(name) + " --set-default-user " + user);

        // ---------- Terminal ----------

        public static TermSession OpenTerminal(string name, int cols, int rows)
        {
            var s = new TermSession(CheckName(name), cols, rows);
            s.Start(Exe, "-d " + name + " --cd ~");
            return s;
        }

        // ---------- Actions ----------

        /// <summary>Action longue : sortie dans la Boîte noire et bouton Interrompre.</summary>
        private static async Task<bool> Tracked(string title, string args)
        {
            var e = Journal.Begin(title, true);
            e.Append("wsl " + args);
            var r = await Run(args, e.Append, e.Cancel.Token);
            e.Level = r.Ok ? JournalLevel.Success : r.Canceled ? JournalLevel.Warning : JournalLevel.Error;
            if (!r.Ok && !r.Canceled)
            {
                Toast.Show(title + " : échec, voir la Boîte noire.", ToastKind.Error);
            }
            return r.Ok;
        }

        /// <summary>Action immédiate : tracée sans ouvrir le tiroir.</summary>
        private static async Task<bool> Quick(string title, string args)
        {
            var r = await Run(args);
            Journal.Note(title, "wsl " + args + "\n" + r.Out + r.Err, r.Ok ? JournalLevel.Success : JournalLevel.Error);
            if (!r.Ok)
            {
                Toast.Show(title + " : échec, voir la Boîte noire.", ToastKind.Error);
            }
            return r.Ok;
        }

        public static Task<bool> Install(string name, string folder)
        {
            var args = "--install " + CheckName(name) + " --no-launch";
            if (!string.IsNullOrWhiteSpace(folder))
            {
                args += " --location " + CheckPath(folder);
            }
            return Tracked("Installation WSL : " + name, args);
        }

        /// <summary>Installation suivie par l'appelant (assistant) : sortie ligne à ligne et annulation, sans entrée propre dans la Boîte noire.</summary>
        public static Task<ShResult> InstallLogged(string name, string folder, Action<string> log, System.Threading.CancellationToken ct)
        {
            var args = "--install " + CheckName(name) + " --no-launch";
            if (!string.IsNullOrWhiteSpace(folder))
            {
                args += " --location " + CheckPath(folder);
            }
            log("wsl " + args);
            return Run(args, log, ct);
        }

        /// <summary>Chemin refusé, ou null : pour qu'une saisie soit contrôlée avant la mise en place.</summary>
        public static string FolderProblem(string folder)
        {
            if (string.IsNullOrWhiteSpace(folder))
            {
                return null;
            }
            try
            {
                CheckPath(folder);
                return null;
            }
            catch (ArgumentException ex)
            {
                return ex.Message;
            }
        }

        /// <summary>Installe depuis une image gardée : plusieurs distributions peuvent naître du même fichier.</summary>
        public static Task<bool> InstallFile(string name, string folder, string file) =>
            Tracked("Installation WSL : " + name, "--install --from-file " + CheckPath(file) + " --name " + CheckName(name) + " --location " + Prepared(folder) + " --no-launch");

        public static Task<bool> Snapshot(string name, string file) =>
            Tracked("Point de restauration de " + name, "--export " + CheckName(name) + " " + CheckPath(file) + " --format tar.gz");

        /// <summary>WSL refuse un dossier dont le parent n'existe pas.</summary>
        private static string Prepared(string folder)
        {
            var quoted = CheckPath(folder);
            Directory.CreateDirectory(folder);
            return quoted;
        }

        public static Task<bool> Stop(string name) => Quick("Arrêt de " + name, "--terminate " + CheckName(name));
        public static Task<bool> StopAll() => Quick("Arrêt de WSL", "--shutdown");
        public static Task<bool> SetDefault(string name) => Quick("Distribution par défaut : " + name, "--set-default " + CheckName(name));
        public static Task<bool> Export(string name, string file) => Tracked("Export de " + name, "--export " + CheckName(name) + " " + CheckPath(file));
        public static Task<bool> Import(string name, string folder, string file) =>
            Tracked("Import de " + name, "--import " + CheckName(name) + " " + Prepared(folder) + " " + CheckPath(file));
        public static Task<bool> Remove(string name) => Tracked("Suppression de " + name, "--unregister " + CheckName(name));
    }
}

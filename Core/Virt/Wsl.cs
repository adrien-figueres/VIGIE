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

        public string StateText => Running ? "En marche" : "Arrêtée";
        public string Detail => "WSL " + Version + (DiskBytes > 0 ? " · " + Fmt.Size(DiskBytes) : "") + (IsDefault ? " · par défaut" : "") + (Managed ? " · gérée par Docker" : "");
    }

    public sealed class WslOnline
    {
        public string Name { get; set; }
        public string Title { get; set; }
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
            if (!IsValidName(name)) throw new ArgumentException("Nom de distribution refusé : " + name);
            return name;
        }

        /// <summary>Chemin local absolu entre guillemets, seule forme acceptée sur la ligne de commande.</summary>
        internal static string CheckPath(string path)
        {
            if (string.IsNullOrWhiteSpace(path) || !Regex.IsMatch(path, @"^[A-Za-z]:\\") || path.IndexOfAny(new[] { '"', '\r', '\n' }) >= 0)
                throw new ArgumentException("Chemin refusé : indiquez un chemin local complet, par exemple D:\\WSL\\Ubuntu.");
            // Un antislash final échapperait le guillemet fermant.
            return "\"" + path.TrimEnd('\\') + (path.TrimEnd('\\').Length == 2 ? "\\\\" : "") + "\"";
        }

        private static Task<ShResult> Run(string args, Action<string> onLine = null, System.Threading.CancellationToken ct = default)
            => Sh.Run(Exe, args, onLine, ct, Encoding.Unicode);

        // ---------- Lecture ----------

        public static async Task<List<WslDistro>> List()
        {
            var list = new List<WslDistro>();
            if (!Available) return list;
            var all = await Run("--list --verbose").ConfigureAwait(false);
            if (all.Code != 0) return list;
            var running = await Run("--list --running --quiet").ConfigureAwait(false);
            var up = new HashSet<string>(Lines(running.Out), StringComparer.OrdinalIgnoreCase);
            var disks = DiskSizes();

            foreach (var row in Lines(all.Out))
            {
                var m = RowRx.Match(row);
                if (!m.Success) continue;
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

        /// <summary>Distributions proposées par Microsoft. Vide si le catalogue n'est pas joignable.</summary>
        public static async Task<List<WslOnline>> Online()
        {
            var r = await Run("--list --online").ConfigureAwait(false);
            return Lines(r.Out)
                .SkipWhile(l => !l.StartsWith("NAME", StringComparison.Ordinal))
                .Skip(1)
                .Select(l => OnlineRx.Match(l))
                .Where(m => m.Success && IsValidName(m.Groups[1].Value))
                .Select(m => new WslOnline { Name = m.Groups[1].Value, Title = m.Groups[2].Value })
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
                if (root == null) return sizes;
                foreach (var id in root.GetSubKeyNames())
                {
                    using var k = root.OpenSubKey(id);
                    var name = k?.GetValue("DistributionName") as string;
                    var path = k?.GetValue("BasePath") as string;
                    if (name == null || path == null) continue;
                    var vhd = Path.Combine(path.Replace(@"\\?\", ""), (k.GetValue("VhdFileName") as string) ?? "ext4.vhdx");
                    if (File.Exists(vhd)) sizes[name] = new FileInfo(vhd).Length;
                }
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is System.Security.SecurityException || ex is ArgumentException) { }
            return sizes;
        }

        private static readonly Regex UserRx = new Regex(@"^[A-Za-z_][A-Za-z0-9_.\-]{0,31}\z", RegexOptions.Compiled);

        private static T FromKey<T>(string name, Func<RegistryKey, T> read)
        {
            using var root = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Lxss");
            if (root == null) return default;
            foreach (var id in root.GetSubKeyNames())
            {
                using var k = root.OpenSubKey(id);
                if (string.Equals(k?.GetValue("DistributionName") as string, name, StringComparison.OrdinalIgnoreCase)) return read(k);
            }
            return default;
        }

        public static string BasePath(string name) => FromKey(name, k => (k.GetValue("BasePath") as string)?.Replace(@"\\?\", ""));

        /// <summary>Utilisateur par défaut de la distribution, null pour root. Démarre la distribution pour lire son fichier passwd.</summary>
        public static async Task<string> DefaultUser(string name)
        {
            var uid = FromKey<int?>(name, k => k.GetValue("DefaultUid") as int?);
            if (uid == null || uid == 0) return null;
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
            if (!r.Ok && !r.Canceled) Toast.Show(title + " : échec, voir la Boîte noire.", ToastKind.Error);
            return r.Ok;
        }

        /// <summary>Action immédiate : tracée sans ouvrir le tiroir.</summary>
        private static async Task<bool> Quick(string title, string args)
        {
            var r = await Run(args);
            Journal.Note(title, "wsl " + args + "\n" + r.Out + r.Err, r.Ok ? JournalLevel.Success : JournalLevel.Error);
            if (!r.Ok) Toast.Show(title + " : échec, voir la Boîte noire.", ToastKind.Error);
            return r.Ok;
        }

        public static Task<bool> Install(string name, string folder)
        {
            var args = "--install " + CheckName(name) + " --no-launch";
            if (!string.IsNullOrWhiteSpace(folder)) args += " --location " + CheckPath(folder);
            return Tracked("Installation WSL : " + name, args);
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

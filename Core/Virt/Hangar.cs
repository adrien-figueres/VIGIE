using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Vigie.Core.Virt
{
    /// <summary>Image WSL téléchargeable. Le nom du fichier local est construit ici : rien de ce qui vient d'Internet ne devient un chemin.</summary>
    public sealed class WslImage
    {
        public string Name { get; set; }
        public string Title { get; set; }
        public string Url { get; set; }
        public string Sha256 { get; set; }

        public bool Tar => Url.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase);
        public string File => Name + "-" + Sha256.Substring(0, 12) + (Tar ? ".tar.gz" : ".wsl");
    }

    /// <summary>Un système du catalogue, installable en WSL, en VM, ou des deux façons.</summary>
    public sealed class HangarItem
    {
        public string Title { get; set; }
        public string Hint { get; set; }
        public WslImage Wsl { get; set; }
        public OsEntry Vm { get; set; }
        public string IsoPath { get; set; }
        public bool WslStored { get; set; }

        public bool Stored => WslStored || IsoPath != null;
        public string Forms => Wsl != null && Vm != null ? "WSL et VM" : Wsl != null ? "WSL" : "VM";
        public string Family => Hangar.Family(Vm?.Id ?? Wsl.Name);
        public string StoreText => WslStored && IsoPath != null ? "Image et ISO gardés" : WslStored || Vm?.Cloud == true && IsoPath != null ? "Image gardée" : IsoPath != null ? "ISO gardé" : "";
    }

    public sealed class FleetItem
    {
        public WslDistro Wsl { get; set; }
        public VmInfo Vm { get; set; }
        public long DiskBytes { get; set; }

        public string Key => Wsl != null ? "wsl:" + Wsl.Name : "vm:" + Vm.Id;
        public string Name => Wsl?.Name ?? Vm.Name;
        public string Kind => Wsl != null ? "WSL" : "VM";
        public string Family => Hangar.Family(Name);
        public string KindText => Wsl != null ? "Distribution WSL" : "Machine virtuelle Hyper-V";
        public bool Running => Wsl?.Running ?? Vm.Running;
        public string StateText => Wsl?.StateText ?? Vm.StateText;
        public string Detail => Kind + (DiskBytes > 0 ? " · " + Fmt.Size(DiskBytes) : "") + (Wsl != null ? (Wsl.IsDefault ? " · par défaut" : "") + (Wsl.Managed ? " · gérée par Docker" : "") : " · " + Vm.Cores + " vCPU");
    }

    public sealed class RestorePoint
    {
        public string Path { get; set; }
        public DateTime When { get; set; }
        public long Bytes { get; set; }

        public string Text => When.ToString("dd/MM/yyyy HH:mm") + " · " + Fmt.Size(Bytes);
    }

    /// <summary>
    /// La bibliothèque de systèmes : images WSL, ISO et points de restauration dans un seul dossier, portable avec Vigie.
    /// Chaque image est revérifiée par son empreinte à chaque usage : un fichier modifié sur une clé USB est refusé.
    /// </summary>
    public static class Hangar
    {
        internal const string Manifest ="https://raw.githubusercontent.com/microsoft/WSL/master/distributions/DistributionInfo.json";
        private const string PointFormat = "yyyyMMdd-HHmmss";

        // Le manifeste ne suffit pas : même compromis, il ne peut désigner qu'un de ces éditeurs. Les redirections sont libres car Fedora
        // renvoie vers des miroirs variables, et c'est l'empreinte qui prouve le contenu.
        private static readonly HashSet<string> PublisherHosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "releases.ubuntu.com", "cdimage.ubuntu.com", "cdimages.ubuntu.com", "download.fedoraproject.org", "fastly.mirror.pkgbuild.com",
            "github.com", "gitlab.com", "kali.download", "salsa.debian.org"
        };

        private static readonly Regex Sha = new Regex(@"^[0-9a-f]{64}\z", RegexOptions.Compiled);

        // Même système, deux formes : le catalogue n'en affiche qu'une ligne.
        private static readonly Dictionary<string, string> Twins = new Dictionary<string, string>
        {
            ["ubuntu"] = "Ubuntu-24.04", ["debian"] = "Debian", ["kali"] = "kali-linux", ["alma"] = "AlmaLinux-9", ["alpine"] = "alpine"
        };

        // ---------- Dossiers ----------

        /// <summary>Par défaut à côté de Vigie : copier les deux sur une clé suffit à tout retrouver sur un autre poste.</summary>
        public static string Folder
        {
            get
            {
                var chosen = Settings.Current.HangarFolder;
                if (!string.IsNullOrEmpty(chosen))
                {
                    return chosen;
                }
                var beside = Path.Combine(Settings.ExeDir, "Hangar");
                if (HyperV.IsSafePath(beside) && (Directory.Exists(beside) || Settings.Beside("Hangar") != null))
                {
                    return beside;
                }
                return Path.GetPathRoot(HyperV.FallbackFolder()) + "Hangar";
            }
        }

        public static string ImageDir => Path.Combine(Folder, "Images");
        public static string IsoDir => Path.Combine(Folder, "ISO");
        public static string PointDir => Path.Combine(Folder, "Points");
        private static string CacheFile => Path.Combine(Folder, "catalogue.json");

        /// <summary>Emplacement proposé pour une distribution : à côté de Vigie s'il est sur un disque fixe, jamais sur une clé USB.</summary>
        public static string DefaultWslFolder(string name) => Path.Combine(WslRoot, name);

        /// <summary>Dossier où s'installent les distributions : choisi dans l'assistant de bienvenue, sinon à côté de Vigie s'il est sur un disque fixe.</summary>
        public static string WslRoot
        {
            get
            {
                var chosen = Settings.Current.WslFolder;
                if (!string.IsNullOrEmpty(chosen) && CheckFolder(chosen) == null)
                {
                    return chosen;
                }
                var beside = Settings.Beside("WSL");
                if (beside != null && HyperV.IsSafePath(beside) && OnFixedDisk(beside))
                {
                    return beside;
                }
                return Path.GetPathRoot(HyperV.FallbackFolder()) + "WSL";
            }
        }

        /// <summary>Message d'erreur, ou null si le Hangar peut vivre ici. Une clé USB convient, pas le dossier effacé par le mode Fantôme.</summary>
        public static string CheckFolder(string folder)
        {
            if (!HyperV.IsSafePath(folder))
            {
                return "Dossier refusé : indiquez un chemin local complet, sans guillemet ni caractère spécial.";
            }
            if (folder.StartsWith(Settings.DataDir, StringComparison.OrdinalIgnoreCase))
            {
                return "Le dossier de Vigie est effacé par le mode Fantôme : choisissez-en un autre.";
            }
            return null;
        }

        private static bool OnFixedDisk(string path)
        {
            try
            {
                return new DriveInfo(Path.GetPathRoot(path)).DriveType == DriveType.Fixed;
            }
            catch (Exception ex) when (ex is ArgumentException || ex is IOException)
            {
                return false;
            }
        }

        public static (int Files, long Bytes) Stock()
        {
            var files = new[] { ImageDir, IsoDir, PointDir }.Where(Directory.Exists)
                .SelectMany(d => Directory.GetFiles(d, "*", SearchOption.AllDirectories))
                .Where(f => !f.EndsWith(".sha256", StringComparison.OrdinalIgnoreCase) && !f.EndsWith(".part", StringComparison.OrdinalIgnoreCase)).ToList();
            return (files.Count, files.Sum(f => new FileInfo(f).Length));
        }

        // ---------- Catalogue ----------

        /// <summary>Lit le manifeste de Microsoft. Toute entrée sans empreinte, ou hors des éditeurs connus, est écartée.</summary>
        internal static List<WslImage> ParseManifest(string json)
        {
            var list = new List<WslImage>();
            if (!(Json.ToRows(json).FirstOrDefault()?["ModernDistributions"] is Dictionary<string, object> families))
            {
                return list;
            }
            foreach (var family in families.Values.OfType<System.Collections.IEnumerable>())
            {
                foreach (var entry in family.OfType<Dictionary<string, object>>().Select(d => new Row(d)))
                {
                    var url = entry.Rows("Amd64Url").FirstOrDefault();
                    if (url == null)
                    {
                        continue;
                    }
                    var image = new WslImage { Name = entry.S("Name"), Title = entry.S("FriendlyName"), Url = url.S("Url"), Sha256 = url.S("Sha256").ToLowerInvariant().Replace("0x", "") };
                    if (IsUsable(image))
                    {
                        list.Add(image);
                    }
                }
            }
            // « Ubuntu » n'est qu'un alias de la dernière LTS : on garde le nom qui dit la version.
            return list.GroupBy(i => i.Sha256).Select(g => g.Last()).ToList();
        }

        private static bool IsUsable(WslImage i) =>
            Wsl.IsValidName(i.Name) && !string.IsNullOrWhiteSpace(i.Title) && i.Sha256 != null && Sha.IsMatch(i.Sha256)
            && Uri.TryCreate(i.Url, UriKind.Absolute, out var u) && u.Scheme == Uri.UriSchemeHttps && PublisherHosts.Contains(u.Host)
            && u.AbsolutePath.EndsWith(".wsl", StringComparison.OrdinalIgnoreCase);

        private static async Task<List<WslImage>> Fetch(CancellationToken ct)
        {
            // Le manifeste de Microsoft et la page d'Alpine se lisent en même temps.
            var manifest = IsoFetcher.ReadText(Manifest, ct);
            var resolve = IsoFetcher.Resolve(OsCatalog.AlpineWsl, ct);
            await Task.WhenAll(manifest, resolve).ConfigureAwait(false);
            var list = ParseManifest(manifest.Result);
            var alpine = resolve.Result;
            list.Add(new WslImage { Name = "alpine", Title = OsCatalog.AlpineWsl.Title, Url = alpine.Url, Sha256 = alpine.Hash });
            return list;
        }

        /// <summary>Le catalogue en ligne, sinon sa dernière copie. Passe par Internet : seulement sur un clic de l'utilisateur.</summary>
        public static async Task<(List<WslImage> Images, bool Online)> Images(CancellationToken ct = default)
        {
            try
            {
                var list = await Fetch(ct).ConfigureAwait(false);
                SaveCache(list);
                return (list, true);
            }
            catch (IsoRefused ex)
            {
                Journal.Note("Catalogue du Hangar injoignable", ex.Message, JournalLevel.Warning);
                return (LoadCache(), false);
            }
        }

        private static void SaveCache(List<WslImage> list)
        {
            if (!Wsl.WritesAllowed)
            {
                return;
            }
            try
            {
                Directory.CreateDirectory(Folder);
                File.WriteAllText(CacheFile, Json.Write(list.Select(i => new { i.Name, i.Title, i.Url, i.Sha256 })));
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { }
        }

        /// <summary>Dernière copie du catalogue, lue sur le disque, sans aucun accès au réseau.</summary>
        public static Task<List<WslImage>> CachedImages() => Task.Run(LoadCache);

        private static List<WslImage> LoadCache()
        {
            try
            {
                // La copie vit sur un support qui voyage : elle repasse par les mêmes contrôles que le manifeste, sauf l'image Alpine qui n'y figure pas.
                return (Json.Read<List<WslImage>>(File.ReadAllText(CacheFile)) ?? new List<WslImage>())
                    .Where(i => IsUsable(i) || (i.Name == "alpine" && i.Sha256 != null && Sha.IsMatch(i.Sha256) && i.Url.StartsWith(OsCatalog.AlpineWsl.BaseUrl, StringComparison.Ordinal))).ToList();
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is ArgumentException || ex is InvalidOperationException)
            {
                return new List<WslImage>();
            }
        }

        private static string WslHint(WslImage i)
        {
            if (i.Name.StartsWith("Ubuntu", StringComparison.OrdinalIgnoreCase))
            {
                return "Le plus répandu, le mieux documenté.";
            }
            if (i.Name.StartsWith("Fedora", StringComparison.OrdinalIgnoreCase))
            {
                return "Paquets récents, proche de Red Hat.";
            }
            if (i.Name.StartsWith("arch", StringComparison.OrdinalIgnoreCase))
            {
                return "Mises à jour continues, pour configurer soi-même.";
            }
            if (i.Name.IndexOf("SUSE", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return "Famille SUSE, outils zypper et YaST.";
            }
            if (i.Name.StartsWith("Alma", StringComparison.OrdinalIgnoreCase) || i.Name.StartsWith("RLC", StringComparison.OrdinalIgnoreCase))
            {
                return "Compatible Red Hat, pour tester vos serveurs.";
            }
            if (i.Name == "alpine")
            {
                return "Très léger : quelques Mo, session root directe.";
            }
            if (i.Name == "kali-linux")
            {
                return "Outils de test d'intrusion.";
            }
            if (i.Name == "Debian")
            {
                return "Stable et sobre.";
            }
            return "Image publiée par l'éditeur.";
        }

        // Kali avant Debian, dont elle dérive : un nom peut citer les deux.
        private static readonly (string Key, Regex Mark)[] Families =
        {
            ("windows", Rx(@"windows|\bwin\d")), ("kali", Rx("kali")), ("ubuntu", Rx("ubuntu")), ("debian", Rx("debian")), ("fedora", Rx("fedora")),
            ("arch", Rx(@"\barch(linux|\b)")), ("suse", Rx("suse")), ("alma", Rx("alma")), ("rocky", Rx(@"rocky|^rlc")), ("alpine", Rx("alpine")),
            ("oracle", Rx("oracle")), ("docker", Rx("docker"))
        };

        private static Regex Rx(string p) => new Regex(p, RegexOptions.Compiled | RegexOptions.IgnoreCase);

        /// <summary>
        /// Famille du système, pour sa pastille : déduite d'un identifiant du catalogue, d'un nom de distribution ou du nom proposé à une VM.
        /// Un nom choisi librement peut ne rien dire : la pastille neutre « other » sert alors.
        /// </summary>
        public static string Family(string name) => Families.FirstOrDefault(f => f.Mark.IsMatch(name ?? "")).Key ?? "other";

        /// <summary>Fusionne images WSL et systèmes de VM : c'est ce regroupement qui fait du Hangar un seul catalogue.</summary>
        public static List<HangarItem> Items(IEnumerable<WslImage> images)
        {
            var left = images.ToList();
            var items = new List<HangarItem>();
            foreach (var os in OsCatalog.All.Where(o => o.Id != "other"))
            {
                var twin = Twins.TryGetValue(os.Id, out var name) ? left.FirstOrDefault(i => i.Name == name) : null;
                left.Remove(twin);
                items.Add(new HangarItem { Title = os.Title.Replace(" (ISO fourni)", ""), Hint = twin != null ? WslHint(twin) : os.Hint, Wsl = twin, Vm = os });
            }
            items.AddRange(left.Select(i => new HangarItem { Title = i.Title, Hint = WslHint(i), Wsl = i }));
            foreach (var item in items)
            {
                item.WslStored = item.Wsl != null && File.Exists(Path.Combine(ImageDir, item.Wsl.File));
                item.IsoPath = item.Vm != null && !item.Vm.LocalIso ? FindIso(item.Vm) : null;
            }
            return items.OrderByDescending(i => i.Vm != null && i.Wsl != null).ThenByDescending(i => i.Stored).ThenBy(i => i.Title).ToList();
        }

        // ---------- Téléchargements ----------

        /// <summary>Retourne l'image vérifiée. Déjà gardée, elle est seulement recontrôlée : aucun accès réseau.</summary>
        public static Task<string> GetImage(WslImage image, Action<string> log, CancellationToken ct, IProgress<(long Got, long Total)> progress = null)
        {
            var os = new OsEntry { Title = image.Title, IsoHosts = new[] { "*" } };
            return IsoFetcher.Get(os, new OsRelease { File = image.File, Hash = image.Sha256, Url = image.Url }, ImageDir, log, ct, progress);
        }

        private static string FindIso(OsEntry os)
        {
            if (!Directory.Exists(IsoDir))
            {
                return null;
            }
            return Directory.GetFiles(IsoDir).Where(f => os.File.IsMatch(Path.GetFileName(f)) && File.Exists(f + ".sha256"))
                .OrderBy(f => f, StringComparer.OrdinalIgnoreCase).LastOrDefault();
        }

        /// <summary>
        /// Dernier ISO officiel, gardé dans le Hangar pour que chaque VM le réutilise. Sans réseau, le dernier gardé sert, contrôlé par l'empreinte
        /// notée à son téléchargement. Sur un disque amovible il est copié à côté de la VM, que Hyper-V ne peut pas confier à une clé.
        /// </summary>
        public static async Task<string> GetIso(OsEntry os, string vmFolder, Action<string> log, CancellationToken ct, IProgress<(long Got, long Total)> progress = null)
        {
            var kept = FindIso(os);
            OsRelease release;
            try
            {
                log("Lecture des empreintes : " + os.Sums);
                release = await IsoFetcher.Resolve(os, ct).ConfigureAwait(false);
                log(release.File + "\nEmpreinte attendue : " + release.Hash);
                // Les images cloud gardent le même nom d'une publication à l'autre : la nouvelle remplace celle du Hangar.
                if (kept != null && Path.GetFileName(kept) == release.File && File.ReadAllText(kept + ".sha256").Trim() != release.Hash)
                {
                    File.Delete(kept);
                    File.Delete(kept + ".sha256");
                }
            }
            catch (IsoRefused ex) when (kept != null)
            {
                log(ex.Message + "\nHors ligne : ISO gardé dans le Hangar.");
                release = new OsRelease { File = Path.GetFileName(kept), Hash = File.ReadAllText(kept + ".sha256").Trim() };
            }

            var path = await IsoFetcher.Get(os, release, IsoDir, log, ct, progress).ConfigureAwait(false);
            File.WriteAllText(path + ".sha256", release.Hash);
            if (vmFolder == null || OnFixedDisk(path))
            {
                return path;
            }

            var local = Path.Combine(vmFolder, "ISO", release.File);
            Directory.CreateDirectory(Path.GetDirectoryName(local));
            if (!File.Exists(local))
            {
                log("Copie de l'ISO sur le disque de la VM.");
                await Task.Run(() => File.Copy(path, local), ct).ConfigureAwait(false);
            }
            return local;
        }

        public static void Forget(HangarItem item)
        {
            if (item.WslStored)
            {
                File.Delete(Path.Combine(ImageDir, item.Wsl.File));
            }
            if (item.IsoPath == null)
            {
                return;
            }
            File.Delete(item.IsoPath);
            File.Delete(item.IsoPath + ".sha256");
        }

        // ---------- Flotte ----------

        // Lignes marquées T = 'D' : lues dans le même PowerShell que la liste des VM, un seul module Hyper-V chargé.
        private const string DiskScript = "Get-VM | Get-VMHardDiskDrive | ForEach-Object { @{ T = 'D'; Id = $_.VMId.ToString(); Path = $_.Path } }";

        private static async Task<List<FleetItem>> FleetVms()
        {
            if (await HyperV.Ready().ConfigureAwait(false) != HvState.Ready)
            {
                return new List<FleetItem>();
            }
            var rows = await HyperV.Rows(HyperV.ListScript + "; " + DiskScript).ConfigureAwait(false);
            var disks = new Dictionary<Guid, long>();
            foreach (var row in rows.Where(r => r.S("T") == "D"))
            {
                if (!Guid.TryParse(row.S("Id"), out var id) || !File.Exists(row.S("Path")))
                {
                    continue;
                }
                disks[id] = (disks.TryGetValue(id, out var sum) ? sum : 0) + new FileInfo(row.S("Path")).Length;
            }
            return HyperV.ToVms(rows).Select(v => new FleetItem { Vm = v, DiskBytes = disks.TryGetValue(v.Id, out var size) ? size : 0 }).ToList();
        }

        /// <summary>
        /// Distributions et VM sur une même liste. Les VM n'y figurent que si Hyper-V est prêt.
        /// WSL et Hyper-V se lisent en même temps : aucune des deux lectures n'attend l'autre.
        /// </summary>
        public static async Task<List<FleetItem>> Fleet()
        {
            var wsl = Wsl.List();
            var vms = FleetVms();
            await Task.WhenAll(wsl, vms).ConfigureAwait(false);
            var fleet = wsl.Result.Select(d => new FleetItem { Wsl = d, DiskBytes = d.DiskBytes }).ToList();
            if (vms.Result.Count == 0)
            {
                return fleet;
            }
            fleet.AddRange(vms.Result);
            return fleet.OrderByDescending(f => f.Running).ThenBy(f => f.Name).ToList();
        }

        // ---------- Clones et points de restauration ----------

        private static string TempTar() => Path.Combine(Folder, "copie-" + Guid.NewGuid().ToString("N") + ".tar");

        private static void Discard(string file)
        {
            try
            {
                File.Delete(file);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                Journal.Note("Fichier temporaire conservé", file + "\n" + ex.Message, JournalLevel.Warning);
            }
        }

        /// <summary>Un import oublie l'utilisateur par défaut et ouvrirait la copie en root : il est reporté depuis l'original.</summary>
        public static async Task<bool> Clone(string source, string name, string folder)
        {
            Directory.CreateDirectory(Folder);
            var user = await Wsl.DefaultUser(source);
            var tar = TempTar();
            try
            {
                if (!await Wsl.Export(source, tar) || !await Wsl.Import(name, folder, tar))
                {
                    return false;
                }
                return await Wsl.SetDefaultUser(name, user);
            }
            finally
            {
                Discard(tar);
            }
        }

        /// <summary>Réinstalle la distribution depuis une archive. Son utilisateur et son rôle par défaut sont conservés.</summary>
        private static async Task<bool> Replace(WslDistro distro, string folder, string file)
        {
            var user = await Wsl.DefaultUser(distro.Name);
            if (!await Wsl.Remove(distro.Name))
            {
                return false;
            }
            if (!await Wsl.Import(distro.Name, folder, file))
            {
                Toast.Show(distro.Name + " n'a pas pu être réimportée. Son archive est conservée : " + file, ToastKind.Error);
                return false;
            }
            await Wsl.SetDefaultUser(distro.Name, user);
            if (distro.IsDefault)
            {
                await Wsl.SetDefault(distro.Name);
            }
            return true;
        }

        /// <summary>
        /// Par export et import, et non par wsl --manage --move, refusé tant que WSL garde le disque ouvert, ce qui dure tant qu'une autre distribution tourne.
        /// L'archive n'est effacée qu'une fois la distribution réinstallée.
        /// </summary>
        public static async Task<bool> Move(WslDistro distro, string folder)
        {
            if (string.Equals(Wsl.BasePath(distro.Name)?.TrimEnd('\\'), folder.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
            {
                throw new ArgumentException("La distribution se trouve déjà dans ce dossier.");
            }
            Directory.CreateDirectory(Folder);
            var tar = TempTar();
            if (!await Wsl.Export(distro.Name, tar))
            {
                Discard(tar);
                return false;
            }
            if (!await Replace(distro, folder, tar))
            {
                return false;
            }
            Discard(tar);
            return true;
        }

        public static List<RestorePoint> Points(string distro)
        {
            var dir = Path.Combine(PointDir, distro);
            if (!Wsl.IsValidName(distro) || !Directory.Exists(dir))
            {
                return new List<RestorePoint>();
            }
            return Directory.GetFiles(dir, "*.tar.gz").Select(f =>
            {
                var stamp = Path.GetFileName(f).Substring(0, Math.Min(PointFormat.Length, Path.GetFileName(f).Length));
                var known = DateTime.TryParseExact(stamp, PointFormat, null, System.Globalization.DateTimeStyles.None, out var when);
                return new RestorePoint { Path = f, When = known ? when : File.GetLastWriteTime(f), Bytes = new FileInfo(f).Length };
            }).OrderByDescending(p => p.When).ToList();
        }

        public static async Task<string> CreatePoint(string distro)
        {
            var dir = Path.Combine(PointDir, distro);
            Directory.CreateDirectory(dir);
            var file = Path.Combine(dir, DateTime.Now.ToString(PointFormat) + ".tar.gz");
            if (await Wsl.Snapshot(distro, file))
            {
                return file;
            }
            Discard(file);
            return null;
        }

        /// <summary>
        /// WSL ne sait pas remplacer une distribution : il faut la détruire puis réimporter. Un point de sécurité est donc pris d'abord,
        /// et sans lui rien n'est touché.
        /// </summary>
        public static async Task<bool> Restore(WslDistro distro, RestorePoint point)
        {
            var folder = Wsl.BasePath(distro.Name);
            if (folder == null)
            {
                throw new ArgumentException("Emplacement de " + distro.Name + " introuvable.");
            }
            return await CreatePoint(distro.Name) != null && await Replace(distro, folder, point.Path);
        }
    }
}

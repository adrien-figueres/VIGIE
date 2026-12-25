using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace Vigie.Core.Virt
{
    public enum VmBoot
    {
        Off,      // noyau non signé pour le démarrage sécurisé
        Linux,    // Secure Boot, modèle UEFI tiers
        Windows   // Secure Boot, modèle Microsoft et vTPM
    }

    public sealed class OsEntry
    {
        public string Id { get; set; }
        public string Title { get; set; }
        public string Hint { get; set; }
        public string Family => Hangar.Family(Id);

        /// <summary>Image prête à démarrer, configurée par cloud-init : pas d'installateur, compte et clé SSH posés par Vigie.</summary>
        public bool Cloud { get; set; }

        /// <summary>Pas de téléchargement : l'utilisateur fournit l'ISO.</summary>
        public bool LocalIso { get; set; }

        /// <summary>Page officielle où l'utilisateur obtient l'ISO à fournir ; null si aucune n'est connue.</summary>
        public string DownloadPage { get; set; }

        /// <summary>Marche à suivre sur cette page, quand elle ne propose pas l'ISO directement.</summary>
        public string DownloadHelp { get; set; }

        /// <summary>Fichier d'empreintes officiel, seul point de confiance : son hôte doit répondre sans redirection vers un tiers.</summary>
        public string Sums { get; set; }

        /// <summary>Dossier de l'ISO ; vide s'il est le même que celui des empreintes.</summary>
        public string Base { get; set; }

        /// <summary>Nom du fichier voulu parmi ceux du fichier d'empreintes.</summary>
        public Regex File { get; set; }

        /// <summary>
        /// Hôtes admis pour l'ISO, un point initial désignant les sous-domaines. L'intégrité vient de l'empreinte, pas de cette liste,
        /// qui évite seulement de contacter n'importe qui.
        /// </summary>
        public string[] IsoHosts { get; set; }

        public VmBoot Boot { get; set; }
        public int Cores { get; set; }
        public int MemoryGb { get; set; }
        public int DiskGb { get; set; }

        public string BaseUrl => string.IsNullOrEmpty(Base) ? Sums.Substring(0, Sums.LastIndexOf('/') + 1) : Base;
    }

    public sealed class OsRelease
    {
        public string File { get; set; }

        /// <summary>SHA-256 ou SHA-512 en hexadécimal : Debian ne publie que le second pour ses images cloud.</summary>
        public string Hash { get; set; }
        public string Url { get; set; }
    }

    public static class OsCatalog
    {
        private const string AlpineRoot = "https://dl-cdn.alpinelinux.org/alpine/latest-stable/releases/x86_64/";

        /// <summary>Absente du manifeste de Microsoft : Alpine publie son système de base avec son empreinte, importable tel quel.</summary>
        public static readonly OsEntry AlpineWsl = new OsEntry
        {
            Id = "alpine-wsl", Title = "Alpine Linux", Sums = AlpineRoot + "latest-releases.yaml", File = Rx(@"^alpine-minirootfs-\d+\.\d+\.\d+-x86_64\.tar\.gz$"),
            IsoHosts = new[] { "dl-cdn.alpinelinux.org" }
        };

        public static readonly IReadOnlyList<OsEntry> All = new[]
        {
            new OsEntry
            {
                Id = "ubuntu-cloud", Title = "Ubuntu Server 24.04 LTS (prête à l'emploi)", Hint = "Image cloud officielle : aucune installation, SSH par clé dès le démarrage. Environ 600 Mo.",
                Sums = "https://cloud-images.ubuntu.com/releases/noble/release/SHA256SUMS", File = Rx(@"^ubuntu-24\.04-server-cloudimg-amd64\.img$"),
                IsoHosts = new[] { "cloud-images.ubuntu.com" }, Boot = VmBoot.Linux, Cores = 2, MemoryGb = 2, DiskGb = 25, Cloud = true
            },
            new OsEntry
            {
                Id = "debian-cloud", Title = "Debian 13 (prête à l'emploi)", Hint = "Image cloud officielle : aucune installation, SSH par clé dès le démarrage. Environ 350 Mo.",
                Sums = "https://cloud.debian.org/images/cloud/trixie/latest/SHA512SUMS", File = Rx(@"^debian-13-genericcloud-amd64\.qcow2$"),
                IsoHosts = new[] { "cloud.debian.org", ".acc.umu.se" }, Boot = VmBoot.Linux, Cores = 2, MemoryGb = 2, DiskGb = 25, Cloud = true
            },
            new OsEntry
            {
                Id = "alma-cloud", Title = "AlmaLinux 9 (prête à l'emploi)", Hint = "Image cloud officielle : aucune installation, SSH par clé dès le démarrage. Environ 600 Mo.",
                Sums = "https://repo.almalinux.org/almalinux/9/cloud/x86_64/images/CHECKSUM", File = Rx(@"^AlmaLinux-9-GenericCloud-9\.\d+-\d{8}\.x86_64\.qcow2$"),
                IsoHosts = new[] { "repo.almalinux.org" }, Boot = VmBoot.Linux, Cores = 2, MemoryGb = 2, DiskGb = 25, Cloud = true
            },
            new OsEntry
            {
                Id = "rocky-cloud", Title = "Rocky Linux 9 (prête à l'emploi)", Hint = "Image cloud officielle : aucune installation, SSH par clé dès le démarrage. Environ 650 Mo.",
                Sums = "https://download.rockylinux.org/pub/rocky/9/images/x86_64/CHECKSUM", File = Rx(@"^Rocky-9-GenericCloud-Base-9\.\d+-\d{8}\.\d+\.x86_64\.qcow2$"),
                IsoHosts = new[] { "download.rockylinux.org" }, Boot = VmBoot.Linux, Cores = 2, MemoryGb = 2, DiskGb = 25, Cloud = true
            },
            new OsEntry
            {
                Id = "ubuntu", Title = "Ubuntu 24.04 LTS", Hint = "Bureau complet, le plus simple pour débuter. Environ 6 Go.",
                Sums = "https://releases.ubuntu.com/24.04/SHA256SUMS", File = Rx(@"^ubuntu-24\.04\.\d+(\.\d+)?-desktop-amd64\.iso$"),
                IsoHosts = new[] { "releases.ubuntu.com" }, Boot = VmBoot.Linux, Cores = 2, MemoryGb = 4, DiskGb = 40
            },
            new OsEntry
            {
                Id = "ubuntu-server", Title = "Ubuntu Server 24.04 LTS", Hint = "Sans bureau, pour les services. Environ 3 Go.",
                Sums = "https://releases.ubuntu.com/24.04/SHA256SUMS", File = Rx(@"^ubuntu-24\.04\.\d+(\.\d+)?-live-server-amd64\.iso$"),
                IsoHosts = new[] { "releases.ubuntu.com" }, Boot = VmBoot.Linux, Cores = 2, MemoryGb = 2, DiskGb = 25
            },
            new OsEntry
            {
                Id = "debian", Title = "Debian stable", Hint = "Installation par le réseau : la VM doit avoir un commutateur. Moins de 1 Go.",
                Sums = "https://cdimage.debian.org/debian-cd/current/amd64/iso-cd/SHA256SUMS", File = Rx(@"^debian-\d+\.\d+\.\d+-amd64-netinst\.iso$"),
                IsoHosts = new[] { "cdimage.debian.org", ".acc.umu.se" }, Boot = VmBoot.Linux, Cores = 2, MemoryGb = 2, DiskGb = 25
            },
            new OsEntry
            {
                Id = "alpine", Title = "Alpine Linux", Hint = "Très léger, sans bureau. Moins de 100 Mo.",
                Sums = AlpineRoot + "latest-releases.yaml", File = Rx(@"^alpine-virt-\d+\.\d+\.\d+-x86_64\.iso$"),
                IsoHosts = new[] { "dl-cdn.alpinelinux.org" }, Boot = VmBoot.Off, Cores = 1, MemoryGb = 1, DiskGb = 8
            },
            new OsEntry
            {
                Id = "rocky", Title = "Rocky Linux 9", Hint = "Compatible Red Hat, version minimale. Environ 3 Go.",
                Sums = "https://download.rockylinux.org/pub/rocky/9/isos/x86_64/CHECKSUM", File = Rx(@"^Rocky-9\.\d+-x86_64-minimal\.iso$"),
                IsoHosts = new[] { "download.rockylinux.org" }, Boot = VmBoot.Linux, Cores = 2, MemoryGb = 2, DiskGb = 25
            },
            new OsEntry
            {
                Id = "alma", Title = "AlmaLinux 9", Hint = "Compatible Red Hat, version minimale. Environ 3 Go.",
                Sums = "https://repo.almalinux.org/almalinux/9/isos/x86_64/CHECKSUM", File = Rx(@"^AlmaLinux-9\.\d+-x86_64-minimal\.iso$"),
                IsoHosts = new[] { "repo.almalinux.org" }, Boot = VmBoot.Linux, Cores = 2, MemoryGb = 2, DiskGb = 25
            },
            new OsEntry
            {
                Id = "kali", Title = "Kali Linux", Hint = "Outils de test d'intrusion. Environ 5 Go.",
                Sums = "https://kali.download/base-images/current/SHA256SUMS", File = Rx(@"^kali-linux-\d{4}\.\d+[a-z]?-installer-amd64\.iso$"),
                IsoHosts = new[] { "kali.download" }, Boot = VmBoot.Off, Cores = 2, MemoryGb = 4, DiskGb = 40
            },
            new OsEntry
            {
                Id = "windows", Title = "Windows 11 (ISO fourni)", Hint = "ISO 64 bits à télécharger chez Microsoft. Démarrage sécurisé et TPM virtuel activés, comme Windows 11 l'exige.",
                DownloadPage = "https://www.microsoft.com/software-download/windows11",
                LocalIso = true, Boot = VmBoot.Windows, Cores = 2, MemoryGb = 4, DiskGb = 64
            },
            new OsEntry
            {
                Id = "windows10", Title = "Windows 10 (ISO fourni)", Hint = "ISO 64 bits à créer avec l'outil de Microsoft. Support standard terminé depuis le 14 octobre 2025.",
                DownloadPage = "https://www.microsoft.com/software-download/windows10",
                DownloadHelp = "Lancez l'outil de création de support de Microsoft, puis choisissez « Créer un support d'installation » et « Fichier ISO », en 64 bits.",
                LocalIso = true, Boot = VmBoot.Windows, Cores = 2, MemoryGb = 4, DiskGb = 64
            },
            new OsEntry
            {
                Id = "other", Title = "Autre ISO (fourni)", Hint = "Tout système 64 bits démarrant en UEFI. Secure Boot désactivé.",
                LocalIso = true, Boot = VmBoot.Off, Cores = 2, MemoryGb = 2, DiskGb = 25
            }
        };

        private static Regex Rx(string p) => new Regex(p, RegexOptions.Compiled);

        // ---------- Lecture des fichiers d'empreintes ----------

        private static readonly Regex Gnu = new Regex(@"^(?:- )?([0-9a-fA-F]{64}(?:[0-9a-fA-F]{64})?)\s+\*?(\S+)\s*$", RegexOptions.Compiled | RegexOptions.Multiline);
        private static readonly Regex Bsd = new Regex(@"^(?:- )?SHA256 \((\S+)\) = ([0-9a-fA-F]{64})\s*$", RegexOptions.Compiled | RegexOptions.Multiline);
        private static readonly Regex SafeName = new Regex(@"^[A-Za-z0-9][A-Za-z0-9._\-]{0,127}\.(iso|wsl|tar\.gz|img|qcow2)\z", RegexOptions.Compiled);

        /// <summary>Le nom vient d'Internet et devient un chemin local : aucun séparateur ni remontée ne doit passer.</summary>
        public static bool IsSafeFile(string name) => name != null && SafeName.IsMatch(name) && !name.Contains("..");

        /// <summary>SHA-256 ou SHA-512. Formats GNU (Ubuntu, Debian, Kali) et BSD (Rocky, AlmaLinux, dont le fichier est un message PGP signé en clair).</summary>
        public static Dictionary<string, string> ParseSums(string text)
        {
            text = (text ?? "").Replace("\r", "");
            var sums = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (Match m in Gnu.Matches(text))
            {
                sums[m.Groups[2].Value] = m.Groups[1].Value.ToLowerInvariant();
            }
            foreach (Match m in Bsd.Matches(text))
            {
                sums[m.Groups[1].Value] = m.Groups[2].Value.ToLowerInvariant();
            }
            return sums;
        }

        /// <summary>Alpine publie un YAML : une liste de blocs avec file et sha256 pour chaque variante.</summary>
        public static Dictionary<string, string> ParseAlpine(string text)
        {
            var sums = new Dictionary<string, string>(StringComparer.Ordinal);
            string file = null;
            foreach (var raw in (text ?? "").Split('\n'))
            {
                var line = raw.Trim();
                if (line.StartsWith("- ", StringComparison.Ordinal))
                {
                    file = null;
                    line = line.Substring(2);
                }
                if (line.StartsWith("file:", StringComparison.Ordinal))
                {
                    file = line.Substring(5).Trim();
                }
                else if (line.StartsWith("sha256:", StringComparison.Ordinal) && file != null)
                {
                    var hash = line.Substring(7).Trim().ToLowerInvariant();
                    if (Regex.IsMatch(hash, @"^[0-9a-f]{64}\z"))
                    {
                        sums[file] = hash;
                    }
                }
            }
            return sums;
        }

        /// <summary>La version la plus récente : un fichier d'empreintes peut en lister d'anciennes, déjà retirées du serveur.</summary>
        public static OsRelease Pick(OsEntry os, string sumsText)
        {
            var sums = os.Sums.EndsWith(".yaml", StringComparison.Ordinal) ? ParseAlpine(sumsText) : ParseSums(sumsText);
            var name = sums.Keys.Where(k => os.File.IsMatch(k) && IsSafeFile(k)).OrderBy(VersionKey, VersionOrder).LastOrDefault();
            return name == null ? null : new OsRelease { File = name, Hash = sums[name], Url = os.BaseUrl + name };
        }

        private static int[] VersionKey(string name) => Regex.Matches(name, @"\d+").Cast<Match>().Select(m => int.TryParse(m.Value, out var n) ? n : 0).ToArray();

        private static readonly Comparer<int[]> VersionOrder = Comparer<int[]>.Create((a, b) =>
        {
            for (var i = 0; i < Math.Min(a.Length, b.Length); i++)
            {
                if (a[i] != b[i])
                {
                    return a[i].CompareTo(b[i]);
                }
            }
            return a.Length.CompareTo(b.Length);
        });
    }
}

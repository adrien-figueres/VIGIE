using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace Vigie.Core.Virt
{
    public enum PkgFamily { Unknown, Apt, Dnf, Zypper, Pacman, Apk }

    public sealed class PkgItem
    {
        public string Name { get; set; }
        public string Version { get; set; }
        public string Summary { get; set; }
    }

    /// <summary>Ce que la machine a répondu à la détection. Texte venu de l'invité : affiché, jamais réutilisé dans un script.</summary>
    public sealed class PkgProbe
    {
        public PkgFamily Family;
        public string Os, OsId;
        public bool Root, SudoFree, NoIndex;
    }

    /// <summary>Lot de paquets courant. Les noms diffèrent d'une famille de distributions à l'autre.</summary>
    public sealed class PkgBundle
    {
        public string Title { get; set; }
        public string Hint { get; set; }
        public bool VmOnly;
        public Dictionary<PkgFamily, string> Names;

        /// <summary>Ubuntu et Debian partagent apt mais pas tous leurs paquets.</summary>
        public string Ubuntu;

        public string[] For(PkgFamily family, string osId)
        {
            var text = family == PkgFamily.Apt && Ubuntu != null && osId == "ubuntu" ? Ubuntu : Names.TryGetValue(family, out var n) ? n : "";
            return text.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
        }
    }

    /// <summary>Ligne de pack affichée : son état dépend des paquets déjà présents sur la machine.</summary>
    public sealed class PkgBundleRow
    {
        public PkgBundle Bundle { get; set; }
        public string[] Names { get; set; }
        public bool Installed { get; set; }

        public string Title => Bundle.Title;
        public string Hint => Bundle.Hint;
        public string NamesText => string.Join(" ", Names);
        public string StateText => Installed ? "Installé" : "";
    }

    public static class PkgCatalog
    {
        private static Dictionary<PkgFamily, string> Same(string names) => new Dictionary<PkgFamily, string>
        {
            [PkgFamily.Apt] = names, [PkgFamily.Dnf] = names, [PkgFamily.Zypper] = names, [PkgFamily.Pacman] = names, [PkgFamily.Apk] = names
        };

        private static Dictionary<PkgFamily, string> Each(string apt, string dnf, string zypper, string pacman, string apk) => new Dictionary<PkgFamily, string>
        {
            [PkgFamily.Apt] = apt, [PkgFamily.Dnf] = dnf, [PkgFamily.Zypper] = zypper, [PkgFamily.Pacman] = pacman, [PkgFamily.Apk] = apk
        };

        public static readonly PkgBundle[] All =
        {
            new PkgBundle { Title = "Outils de base", Hint = "Téléchargement, Git, archives et suivi du système", Names = Same("curl wget git unzip htop") },
            new PkgBundle { Title = "Compilation C et C++", Hint = "Compilateurs, make, CMake et débogueur",
                Names = Each("build-essential cmake gdb", "gcc gcc-c++ make cmake gdb", "gcc gcc-c++ make cmake gdb", "base-devel cmake gdb", "build-base cmake gdb") },
            new PkgBundle { Title = "Python", Hint = "Interpréteur et pip",
                Names = Each("python3 python3-pip python3-venv", "python3 python3-pip", "python3 python3-pip", "python python-pip", "python3 py3-pip") },
            new PkgBundle { Title = "Node.js", Hint = "Node.js et npm, dans la version de la distribution",
                Names = Each("nodejs npm", "nodejs npm", "nodejs-default npm-default", "nodejs npm", "nodejs npm") },
            new PkgBundle { Title = "Java", Hint = "Kit de développement OpenJDK",
                Names = Each("default-jdk", "java-latest-openjdk-devel", "java-21-openjdk-devel", "jdk-openjdk", "openjdk21") },
            new PkgBundle { Title = "Docker", Hint = "Moteur de conteneurs des dépôts de la distribution",
                Names = Each("docker.io", "moby-engine", "docker", "docker", "docker") },
            new PkgBundle { Title = "Diagnostic réseau", Hint = "DNS, traceroute, nmap et capture de paquets",
                Names = Each("dnsutils traceroute nmap tcpdump", "bind-utils traceroute nmap tcpdump", "bind-utils traceroute tcpdump", "bind traceroute nmap tcpdump", "bind-tools traceroute nmap tcpdump") },
            new PkgBundle { Title = "Serveur web", Hint = "Nginx", Names = Same("nginx") },
            new PkgBundle { Title = "Serveur SSH", Hint = "Permet à Vigie et à vos outils de joindre cette machine",
                Names = Each("openssh-server", "openssh-server", "openssh-server", "openssh", "openssh") },
            new PkgBundle { Title = "Intégration Hyper-V", Hint = "Remonte l'adresse IP et l'état de la VM à Windows", VmOnly = true,
                Names = Each("hyperv-daemons", "hyperv-daemons", "hyper-v", "hyperv", "hvtools"), Ubuntu = "linux-cloud-tools-virtual linux-tools-virtual" }
        };
    }

    /// <summary>
    /// Scripts et lecture des sorties des gestionnaires de paquets. Rien ne touche au système ici : tout se teste sans machine.
    /// Les noms sont revalidés même quand ils viennent de la machine visée, qui peut être hostile.
    /// </summary>
    public static class PkgScripts
    {
        // Pas de tiret initial, qui ferait passer le nom pour une option, ni d'espace, de barre ou de joker.
        private static readonly Regex NameRx = new Regex(@"^[A-Za-z0-9][A-Za-z0-9+._:@\-]{0,127}\z", RegexOptions.Compiled);
        private static readonly Regex TermRx = new Regex(@"^[A-Za-z0-9][A-Za-z0-9+._\-]{0,63}\z", RegexOptions.Compiled);

        private static readonly Regex DnfSearchRx = new Regex(@"^\s*([^\s:]+?)\.[A-Za-z0-9_]+(?:\s*:\s*|\s+)(.*)$", RegexOptions.Compiled);
        private static readonly Regex DnfUpdateRx = new Regex(@"^(\S+?)\.[A-Za-z0-9_]+\s+(\S+)\s+\S+$", RegexOptions.Compiled);
        private static readonly Regex AptUpdateRx = new Regex(@"^([^/\s]+)/\S+\s+(\S+)\s", RegexOptions.Compiled);
        private static readonly Regex ApkRx = new Regex(@"^(\S+?)-(\d\S*)(?:\s+-\s+(.*))?$", RegexOptions.Compiled);
        private static readonly Regex ApkUpdateRx = new Regex(@"^(\S+?)-(\d\S*)\s.*\[upgradable from", RegexOptions.Compiled);
        private static readonly Regex PacmanRx = new Regex(@"^[^/\s]+/(\S+)\s+(\S+)", RegexOptions.Compiled);
        private static readonly Regex PacmanUpdateRx = new Regex(@"^(\S+)\s+\S+\s+->\s+(\S+)", RegexOptions.Compiled);

        private const int MaxItems = 20000, MaxLine = 512;

        public static bool IsValidName(string s) => s != null && NameRx.IsMatch(s);
        public static bool IsValidTerm(string s) => s != null && TermRx.IsMatch(s);

        private static string Names(IEnumerable<string> names)
        {
            var list = names.ToList();
            if (list.Count == 0 || !list.All(IsValidName))
            {
                throw new ArgumentException("Nom de paquet refusé.");
            }
            return string.Join(" ", list);
        }

        public const string Detect =
            ". /etc/os-release 2>/dev/null\n" +
            "echo \"OS=$PRETTY_NAME\"\n" +
            "echo \"ID=$ID\"\n" +
            "echo \"UID=$(id -u)\"\n" +
            "for m in apt-get dnf zypper pacman apk; do if command -v $m >/dev/null 2>&1; then echo \"PM=$m\"; break; fi; done\n" +
            "if command -v sudo >/dev/null 2>&1 && sudo -n true 2>/dev/null; then echo SUDO=free; fi\n" +
            // Une image neuve n'a pas encore d'index : la recherche y serait vide sans raison apparente.
            "for d in /var/lib/apt/lists /var/lib/pacman/sync /var/cache/apk; do if [ -d $d ] && [ -z \"$(ls $d | grep -v -e '^lock$' -e '^partial$' -e '^auxfiles$')\" ]; then echo INDEX=none; fi; done\n";

        internal static PkgProbe ParseProbe(string output)
        {
            var p = new PkgProbe();
            foreach (var line in Lines(output))
            {
                if (line.StartsWith("OS=", StringComparison.Ordinal))
                {
                    p.Os = Trim(line.Substring(3));
                }
                else if (line.StartsWith("ID=", StringComparison.Ordinal))
                {
                    p.OsId = line.Substring(3);
                }
                else if (line == "UID=0")
                {
                    p.Root = true;
                }
                else if (line == "SUDO=free")
                {
                    p.SudoFree = true;
                }
                else if (line == "INDEX=none")
                {
                    p.NoIndex = true;
                }
                else if (line.StartsWith("PM=", StringComparison.Ordinal))
                {
                    p.Family = line.Substring(3) switch
                    {
                        "apt-get" => PkgFamily.Apt,
                        "dnf" => PkgFamily.Dnf,
                        "zypper" => PkgFamily.Zypper,
                        "pacman" => PkgFamily.Pacman,
                        "apk" => PkgFamily.Apk,
                        _ => PkgFamily.Unknown
                    };
                }
            }
            return p;
        }

        public static string ToolName(PkgFamily f) => f switch
        {
            PkgFamily.Apt => "apt",
            PkgFamily.Dnf => "dnf",
            PkgFamily.Zypper => "zypper",
            PkgFamily.Pacman => "pacman",
            PkgFamily.Apk => "apk",
            _ => "inconnu"
        };

        // ---------- Lecture, sans droits d'administration ----------

        public static string Search(PkgFamily f, string term)
        {
            if (!IsValidTerm(term))
            {
                throw new ArgumentException("Recherche refusée : lettres, chiffres, point, tiret et plus uniquement.");
            }
            switch (f)
            {
                case PkgFamily.Apt: return "LC_ALL=C apt-cache search " + term + " | head -n 300";
                case PkgFamily.Dnf: return "LC_ALL=C dnf -q search " + term + " | head -n 600";
                case PkgFamily.Zypper: return "LC_ALL=C zypper -n -q search -t package " + term + " | head -n 300";
                case PkgFamily.Pacman: return "LC_ALL=C pacman -Ss " + term + " | head -n 600";
                case PkgFamily.Apk: return "apk search -d " + term + " | head -n 300";
                default: throw new ArgumentException("Gestionnaire de paquets non reconnu.");
            }
        }

        public static string Installed(PkgFamily f)
        {
            switch (f)
            {
                case PkgFamily.Apt: return "dpkg-query -W -f='${Package}\\t${Version}\\t${binary:Summary}\\n'";
                case PkgFamily.Dnf:
                case PkgFamily.Zypper: return "rpm -qa --qf '%{NAME}\\t%{VERSION}-%{RELEASE}\\t%{SUMMARY}\\n'";
                case PkgFamily.Pacman: return "pacman -Q";
                case PkgFamily.Apk: return "apk info -v 2>/dev/null";
                default: throw new ArgumentException("Gestionnaire de paquets non reconnu.");
            }
        }

        public static string Updates(PkgFamily f)
        {
            switch (f)
            {
                case PkgFamily.Apt: return "LC_ALL=C apt list --upgradable 2>/dev/null";
                // dnf répond 100 quand des mises à jour existent : seul 1 est une erreur.
                case PkgFamily.Dnf: return "LC_ALL=C dnf -q check-update; [ $? -ne 1 ]";
                case PkgFamily.Zypper: return "LC_ALL=C zypper -n -q list-updates";
                case PkgFamily.Pacman: return "pacman -Qu; true";
                case PkgFamily.Apk: return "apk -u list 2>/dev/null";
                default: throw new ArgumentException("Gestionnaire de paquets non reconnu.");
            }
        }

        // ---------- Écriture, en root ----------

        private const string Apt = "DEBIAN_FRONTEND=noninteractive apt-get -y -o Dpkg::Options::=--force-confdef -o Dpkg::Options::=--force-confold ";

        public static string Refresh(PkgFamily f)
        {
            switch (f)
            {
                case PkgFamily.Apt: return "apt-get update";
                case PkgFamily.Dnf: return "dnf -q makecache";
                case PkgFamily.Zypper: return "zypper -n refresh";
                case PkgFamily.Pacman: return "pacman -Sy --noconfirm";
                case PkgFamily.Apk: return "apk update";
                default: throw new ArgumentException("Gestionnaire de paquets non reconnu.");
            }
        }

        public static string Install(PkgFamily f, IEnumerable<string> names)
        {
            var list = Names(names);
            switch (f)
            {
                case PkgFamily.Apt: return "apt-get update && " + Apt + "install " + list;
                case PkgFamily.Dnf: return "dnf -y install " + list;
                case PkgFamily.Zypper: return "zypper -n install " + list;
                // Arch ne prend pas en charge les mises à niveau partielles : installer après -Sy seul peut casser le système.
                case PkgFamily.Pacman: return "pacman -Syu --noconfirm --needed " + list;
                case PkgFamily.Apk: return "apk update && apk add --no-progress " + list;
                default: throw new ArgumentException("Gestionnaire de paquets non reconnu.");
            }
        }

        public static string Remove(PkgFamily f, IEnumerable<string> names)
        {
            var list = Names(names);
            switch (f)
            {
                case PkgFamily.Apt: return Apt + "remove " + list;
                case PkgFamily.Dnf: return "dnf -y remove " + list;
                case PkgFamily.Zypper: return "zypper -n remove " + list;
                case PkgFamily.Pacman: return "pacman -R --noconfirm " + list;
                case PkgFamily.Apk: return "apk del --no-progress " + list;
                default: throw new ArgumentException("Gestionnaire de paquets non reconnu.");
            }
        }

        public static string UpgradeAll(PkgFamily f)
        {
            switch (f)
            {
                case PkgFamily.Apt: return "apt-get update && " + Apt + "upgrade";
                case PkgFamily.Dnf: return "dnf -y upgrade";
                case PkgFamily.Zypper: return "zypper -n update";
                case PkgFamily.Pacman: return "pacman -Syu --noconfirm";
                case PkgFamily.Apk: return "apk update && apk upgrade --no-progress";
                default: throw new ArgumentException("Gestionnaire de paquets non reconnu.");
            }
        }

        // ---------- Lecture des sorties ----------

        /// <summary>Retire les séquences de contrôle : une sortie d'invité ne doit rien pouvoir mettre en forme ni falsifier dans l'interface.</summary>
        public static string Trim(string text)
        {
            var sb = new StringBuilder(Math.Min((text ?? "").Length, MaxLine));
            foreach (var c in text ?? "")
            {
                if (sb.Length >= MaxLine)
                {
                    break;
                }
                if (c == '\t')
                {
                    sb.Append(' ');
                }
                else if (c >= 0x20 && c != 0x7F && (c < 0x80 || c >= 0xA0) && (c < 0x2028 || c > 0x202E) && (c < 0x2066 || c > 0x2069))
                {
                    sb.Append(c);
                }
            }
            return sb.ToString().Trim();
        }

        private static IEnumerable<string> Lines(string text) => (text ?? "").Replace("\0", "").Split('\n')
            .Select(l => l.TrimEnd('\r')).Where(l => l.Length > 0).Take(MaxItems);

        private static List<PkgItem> Keep(IEnumerable<PkgItem> items) => items
            .Where(i => i != null && IsValidName(i.Name))
            .GroupBy(i => i.Name).Select(g => g.First())
            .OrderBy(i => i.Name, StringComparer.OrdinalIgnoreCase).ToList();

        private static PkgItem Item(string name, string version, string summary) => new PkgItem { Name = name, Version = Trim(version), Summary = Trim(summary) };

        public static List<PkgItem> ParseSearch(PkgFamily f, string output)
        {
            var rows = Lines(output).ToList();
            switch (f)
            {
                case PkgFamily.Apt:
                    return Keep(rows.Select(l =>
                    {
                        var at = l.IndexOf(" - ", StringComparison.Ordinal);
                        return at <= 0 ? null : Item(l.Substring(0, at), "", l.Substring(at + 3));
                    }));
                case PkgFamily.Dnf:
                    return Keep(rows.Select(l => DnfSearchRx.Match(l)).Where(m => m.Success).Select(m => Item(m.Groups[1].Value, "", m.Groups[2].Value)));
                case PkgFamily.Zypper:
                    return Keep(Table(rows).Where(c => c.Length >= 3).Select(c => Item(c[1], "", c[2])));
                case PkgFamily.Pacman:
                    return Keep(ParsePacman(rows));
                case PkgFamily.Apk:
                    return Keep(rows.Select(l => ApkRx.Match(l)).Where(m => m.Success).Select(m => Item(m.Groups[1].Value, m.Groups[2].Value, m.Groups[3].Value)));
                default:
                    return new List<PkgItem>();
            }
        }

        private static IEnumerable<PkgItem> ParsePacman(List<string> rows)
        {
            for (var i = 0; i < rows.Count; i++)
            {
                var m = PacmanRx.Match(rows[i]);
                if (!m.Success)
                {
                    continue;
                }
                var next = i + 1 < rows.Count && char.IsWhiteSpace(rows[i + 1][0]) ? rows[i + 1] : "";
                yield return Item(m.Groups[1].Value, m.Groups[2].Value, next);
            }
        }

        /// <summary>Tableau de zypper, sans son en-tête ni sa ligne de séparation.</summary>
        private static IEnumerable<string[]> Table(IEnumerable<string> rows) => rows
            .Where(l => l.IndexOf('|') > 0 && !l.StartsWith("---", StringComparison.Ordinal))
            .Select(l => l.Split('|').Select(c => c.Trim()).ToArray())
            .Where(c => c[0] != "S");

        public static List<PkgItem> ParseInstalled(PkgFamily f, string output)
        {
            switch (f)
            {
                case PkgFamily.Apt:
                case PkgFamily.Dnf:
                case PkgFamily.Zypper:
                    return Keep(Lines(output).Select(l => l.Split('\t')).Where(c => c.Length >= 2).Select(c => Item(c[0], c[1], c.Length > 2 ? c[2] : "")));
                case PkgFamily.Pacman:
                    return Keep(Lines(output).Select(l => l.Split(' ')).Where(c => c.Length >= 2).Select(c => Item(c[0], c[1], "")));
                case PkgFamily.Apk:
                    return Keep(Lines(output).Select(l => ApkRx.Match(l)).Where(m => m.Success).Select(m => Item(m.Groups[1].Value, m.Groups[2].Value, "")));
                default:
                    return new List<PkgItem>();
            }
        }

        public static List<PkgItem> ParseUpdates(PkgFamily f, string output)
        {
            var rows = Lines(output).ToList();
            switch (f)
            {
                case PkgFamily.Apt:
                    return Keep(rows.Select(l => AptUpdateRx.Match(l)).Where(m => m.Success).Select(m => Item(m.Groups[1].Value, m.Groups[2].Value, "")));
                case PkgFamily.Dnf:
                    return Keep(rows.Select(l => DnfUpdateRx.Match(l)).Where(m => m.Success).Select(m => Item(m.Groups[1].Value, m.Groups[2].Value, "")));
                case PkgFamily.Zypper:
                    return Keep(Table(rows).Where(c => c.Length >= 5).Select(c => Item(c[2], c[4], "")));
                case PkgFamily.Pacman:
                    return Keep(rows.Select(l => PacmanUpdateRx.Match(l)).Where(m => m.Success).Select(m => Item(m.Groups[1].Value, m.Groups[2].Value, "")));
                case PkgFamily.Apk:
                    return Keep(rows.Select(l => ApkUpdateRx.Match(l)).Where(m => m.Success).Select(m => Item(m.Groups[1].Value, m.Groups[2].Value, "")));
                default:
                    return new List<PkgItem>();
            }
        }
    }
}

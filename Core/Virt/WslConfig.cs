using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace Vigie.Core.Virt
{
    /// <summary>Réglages de la VM commune à toutes les distributions WSL 2. Null : le défaut de WSL, la clé est retirée du fichier.</summary>
    public sealed class WslLimits
    {
        public int? MemoryGb { get; set; }
        public int? Processors { get; set; }
        public int? SwapGb { get; set; }
        /// <summary>disabled, gradual ou dropcache.</summary>
        public string Reclaim { get; set; }
        /// <summary>Délai avant l'arrêt de la VM quand plus aucune distribution ne tourne.</summary>
        public int? IdleSeconds { get; set; }
    }

    /// <summary>
    /// Lecture et écriture de %USERPROFILE%\.wslconfig. Seules les cinq clés gérées sont touchées : commentaires, sections et réglages
    /// posés à la main restent en place. Les valeurs écrites sont des nombres bornés ou un mot d'une liste fermée, jamais du texte libre.
    /// </summary>
    public static class WslConfig
    {
        public static readonly string[] ReclaimModes = { "disabled", "gradual", "dropcache" };

        private static readonly Regex SectionRx = new Regex(@"^\s*\[\s*([^\]]+?)\s*\]\s*$", RegexOptions.Compiled);
        private static readonly Regex KeyRx = new Regex(@"^\s*([A-Za-z0-9_.]+)\s*=\s*(.*?)\s*$", RegexOptions.Compiled);
        private static readonly Regex SizeRx = new Regex(@"^(\d+(?:\.\d+)?)\s*([KMGT]?)B?$", RegexOptions.Compiled | RegexOptions.IgnoreCase);

        public static string FilePath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".wslconfig");

        public static int HostGb => (int)Math.Max(1, Math.Round(HostRam() / (1024.0 * 1024 * 1024)));
        public static int HostCpus => Environment.ProcessorCount;

        // ---------- Lecture ----------

        public static WslLimits Read()
        {
            var lines = Lines();
            return new WslLimits
            {
                MemoryGb = Gb(Get(lines, "wsl2", "memory")),
                Processors = Int(Get(lines, "wsl2", "processors")),
                SwapGb = Gb(Get(lines, "wsl2", "swap")),
                Reclaim = ReclaimModes.FirstOrDefault(m => string.Equals(m, Get(lines, "experimental", "autoMemoryReclaim"), StringComparison.OrdinalIgnoreCase)),
                IdleSeconds = Int(Get(lines, "wsl2", "vmIdleTimeout")) is int ms ? ms / 1000 : (int?)null
            };
        }

        /// <summary>Mémoire occupée par la VM de WSL, null si elle ne tourne pas.</summary>
        public static long? VmMemory()
        {
            long total = 0;
            var found = false;
            foreach (var p in Process.GetProcessesByName("vmmemWSL"))
            {
                using (p)
                {
                    try
                    {
                        total += p.WorkingSet64;
                        found = true;
                    }
                    catch (Exception ex) when (ex is InvalidOperationException || ex is System.ComponentModel.Win32Exception) { }
                }
            }
            return found ? total : (long?)null;
        }

        private static List<string> Lines()
        {
            try
            {
                return File.Exists(FilePath) ? File.ReadAllLines(FilePath).ToList() : new List<string>();
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                return new List<string>();
            }
        }

        private static string Get(List<string> lines, string section, string key)
        {
            string current = null, value = null;
            foreach (var l in lines)
            {
                var s = SectionRx.Match(l);
                if (s.Success)
                {
                    current = s.Groups[1].Value;
                    continue;
                }
                var k = KeyRx.Match(Uncomment(l));
                if (k.Success && Same(current, section) && Same(k.Groups[1].Value, key))
                {
                    value = k.Groups[2].Value.Trim('"');
                }
            }
            return value;
        }

        /// <summary>Un commentaire en fin de ligne (# ou ;) ne fait pas partie de la valeur.</summary>
        private static string Uncomment(string line)
        {
            var t = line.TrimStart();
            if (t.StartsWith("#", StringComparison.Ordinal) || t.StartsWith(";", StringComparison.Ordinal))
            {
                return "";
            }
            var cut = line.IndexOfAny(new[] { '#', ';' });
            return cut < 0 ? line : line.Substring(0, cut);
        }

        private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

        private static int? Int(string v) => int.TryParse(v, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : (int?)null;

        /// <summary>« 8GB », « 8192MB », « 0 » : arrondi au Go, la seule unité que propose Vigie.</summary>
        private static int? Gb(string v)
        {
            var m = SizeRx.Match(v ?? "");
            if (!m.Success || !double.TryParse(m.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var n))
            {
                return null;
            }
            switch (m.Groups[2].Value.ToUpperInvariant())
            {
                case "K":
                    n /= 1024 * 1024;
                    break;
                case "M":
                    n /= 1024;
                    break;
                case "T":
                    n *= 1024;
                    break;
                case "":
                    if (n > 0)
                    {
                        n /= 1024 * 1024 * 1024;
                    }
                    break; // octets
            }
            return (int)Math.Round(n);
        }

        // ---------- Écriture ----------

        /// <summary>Message d'erreur lisible, null si les valeurs sont acceptables.</summary>
        public static string Check(WslLimits l)
        {
            if (l.MemoryGb is int mem && (mem < 1 || mem > HostGb))
            {
                return "Mémoire : entre 1 et " + HostGb + " Go.";
            }
            if (l.Processors is int cpu && (cpu < 1 || cpu > HostCpus))
            {
                return "Processeurs : entre 1 et " + HostCpus + ".";
            }
            if (l.SwapGb is int swap && (swap < 0 || swap > 128))
            {
                return "Swap : entre 0 et 128 Go.";
            }
            if (l.IdleSeconds is int idle && (idle < 0 || idle > 86400))
            {
                return "Arrêt après inactivité : entre 0 et 86 400 secondes.";
            }
            if (l.Reclaim != null && !ReclaimModes.Contains(l.Reclaim))
            {
                return "Mode de récupération inconnu.";
            }
            return null;
        }

        /// <summary>Écrit les réglages. La première fois, l'original est gardé à côté en .wslconfig.bak.</summary>
        public static void Write(WslLimits l)
        {
            var problem = Check(l);
            if (problem != null)
            {
                throw new ArgumentException(problem);
            }
            if (!Wsl.WritesAllowed)
            {
                throw new InvalidOperationException("Mode Fantôme actif : Vigie n'écrit rien sur le disque.");
            }

            var lines = Lines();
            Set(lines, "wsl2", "memory", l.MemoryGb is int mem ? mem + "GB" : null);
            Set(lines, "wsl2", "processors", l.Processors?.ToString(CultureInfo.InvariantCulture));
            Set(lines, "wsl2", "swap", l.SwapGb is int swap ? swap + "GB" : null);
            Set(lines, "wsl2", "vmIdleTimeout", l.IdleSeconds is int idle ? (idle * 1000).ToString(CultureInfo.InvariantCulture) : null);
            Set(lines, "experimental", "autoMemoryReclaim", l.Reclaim);

            var path = FilePath;
            var backup = path + ".bak";
            if (File.Exists(path) && !File.Exists(backup))
            {
                File.Copy(path, backup);
            }
            // Écriture complète puis remplacement : une coupure en plein milieu ne laisse pas un fichier tronqué.
            var temp = path + ".vigie-tmp";
            File.WriteAllText(temp, string.Join("\r\n", lines) + "\r\n", new UTF8Encoding(false));
            if (File.Exists(path))
            {
                File.Replace(temp, path, null);
            }
            else
            {
                File.Move(temp, path);
            }
            Journal.Note("Réglages WSL enregistrés", path + "\n" + string.Join("\n", lines), JournalLevel.Success);
        }

        /// <summary>Remplace la clé dans sa section, la crée au besoin, ou la retire si la valeur est null.</summary>
        private static void Set(List<string> lines, string section, string key, string value)
        {
            string current = null;
            int sectionAt = -1, lastOfSection = -1;
            for (var i = 0; i < lines.Count; i++)
            {
                var s = SectionRx.Match(lines[i]);
                if (s.Success)
                {
                    current = s.Groups[1].Value;
                    if (Same(current, section) && sectionAt < 0)
                    {
                        sectionAt = lastOfSection = i;
                    }
                    continue;
                }
                if (!Same(current, section))
                {
                    continue;
                }
                if (lines[i].Trim().Length > 0)
                {
                    lastOfSection = i;
                }
                var k = KeyRx.Match(Uncomment(lines[i]));
                if (!k.Success || !Same(k.Groups[1].Value, key))
                {
                    continue;
                }
                if (value == null)
                {
                    lines.RemoveAt(i);
                    i--;
                    continue;
                }
                lines[i] = key + "=" + value;
                value = null; // les doublons qui suivent sont retirés : WSL garderait le dernier
            }
            if (value == null)
            {
                return;
            }
            if (sectionAt < 0)
            {
                if (lines.Count > 0 && lines[lines.Count - 1].Trim().Length > 0)
                {
                    lines.Add("");
                }
                lines.Add("[" + section + "]");
                lines.Add(key + "=" + value);
            }
            else
            {
                lines.Insert(lastOfSection + 1, key + "=" + value);
            }
        }

        // ---------- Hôte ----------

        private static long HostRam()
        {
            var m = new MemoryStatusEx { dwLength = (uint)Marshal.SizeOf(typeof(MemoryStatusEx)) };
            return GlobalMemoryStatusEx(ref m) ? (long)m.ullTotalPhys : 8L << 30;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MemoryStatusEx
        {
            public uint dwLength, dwMemoryLoad;
            public ulong ullTotalPhys, ullAvailPhys, ullTotalPageFile, ullAvailPageFile, ullTotalVirtual, ullAvailVirtual, ullAvailExtendedVirtual;
        }

        [DllImport("kernel32.dll")] private static extern bool GlobalMemoryStatusEx(ref MemoryStatusEx m);
    }
}

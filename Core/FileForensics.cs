using System;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

namespace Vigie.Core
{
    public enum HintLevel { Info, Warn, Bad }

    public sealed class Hint
    {
        public HintLevel Level;
        public string Title { get; }
        public string Detail { get; }
        public string LevelText => Level.ToString();
        public Hint(HintLevel l, string t, string d = null)
        {
            Level = l;
            Title = t;
            Detail = d;
        }
    }

    public sealed class Identity
    {
        public string Path, Name, Attributes, Owner, Version, Product, Company, Description, Copyright, OriginalName;
        public long Size;
        public DateTime Created, Modified, Accessed;
    }

    public sealed class TypeReport
    {
        public string Name, Family, Extension, Message;
        public HintLevel Level;
        public bool Known, Mismatch;
    }

    public sealed class PeSection
    {
        public string Name { get; set; }
        public long RawSize { get; set; }
        public long RawOffset { get; set; }
        public long VirtualSize { get; set; }
        public double Entropy { get; set; }
        public string Flags { get; set; }
        public bool Exec, Write;
    }

    public sealed class PeImport
    {
        public string Dll { get; set; }
        public List<string> Functions { get; set; } = new List<string>();
        public int Suspicious { get; set; }
        public string Label => Dll + "  (" + Functions.Count + ")";
    }

    public sealed class PeReport
    {
        public string Machine, Kind, Subsystem, Linker, Protections, Timestamp;
        public DateTime? Compiled;
        public bool Is64, IsDll, IsDotNet;
        public long EntryPoint, SecurityOffset, SecuritySize, Overlay;
        public List<PeSection> Sections = new List<PeSection>();
        public List<PeImport> Imports = new List<PeImport>();
        public List<Hint> Hints = new List<Hint>();
    }

    public sealed class SignatureReport
    {
        public string Status, Detail, Subject, Issuer, Validity, Thumbprint, TimeStamper, SignedAt, Kind;
        public HintLevel Level;
        public bool Applicable = true;
    }

    public sealed class StreamEntry
    {
        public string Name { get; set; }
        public long Size { get; set; }
        public string SizeText => Fmt.Size(Size);
    }

    public sealed class ZoneReport
    {
        public int ZoneId = -1;
        public string ZoneName, HostUrl, ReferrerUrl;
    }

    public sealed class LockEntry
    {
        public string Name { get; set; }
        public int Pid { get; set; }
        public string Service { get; set; }
        public string Label => Name + "  (PID " + Pid + ")" + (string.IsNullOrEmpty(Service) ? "" : " · service " + Service);
    }

    /// <summary>Résultat vivant de la passe d'octets : lu par l'UI à intervalle régulier pendant l'écriture.</summary>
    public sealed class BytePass
    {
        public float[] Entropy = new float[0];
        public long[] Histogram = new long[256];
        public int BlocksDone;
        public long BlockSize, BytesDone, Total;
        public string Md5, Sha1, Sha256;
        public bool StringsCapped;
        public long StringsLimit;
        public readonly List<string> Strings = new List<string>();
        public readonly List<string> Urls = new List<string>();
        public readonly List<string> Ips = new List<string>();
        public readonly List<string> Paths = new List<string>();
        public int StringCount;
    }

    /// <summary>Analyse en lecture seule et partagée. Rien ici n'exécute ni ne charge le fichier examiné.</summary>
    public static class FileForensics
    {
        private const int MaxStrings = 2000, MaxIoc = 300, MinString = 6, MaxStringLen = 400;
        private const long StringsLimit = 256L * 1024 * 1024;

        private static readonly Regex UrlRx = new Regex(@"\b(?:https?|ftp|wss?)://[^\s""'<>\x00-\x1f]{4,}", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex IpRx = new Regex(@"(?<![\d.])(?:(?:25[0-5]|2[0-4]\d|1?\d?\d)\.){3}(?:25[0-5]|2[0-4]\d|1?\d?\d)(?![\d.])", RegexOptions.Compiled);
        private static readonly Regex PathRx = new Regex(@"(?:[A-Za-z]:\\|\\\\[\w.\-]+\\|%[A-Za-z]+%\\|HK(?:LM|CU|EY_[A-Z_]+)\\)[^\s""*?<>|]{3,}", RegexOptions.Compiled);

        public static FileStream OpenShared(string path, int buffer = 4096, FileOptions opts = FileOptions.None)
            => new FileStream(path.Length >= 250 ? DiskScanner.Long(path) : path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete, buffer, opts);

        // ---------- Identité ----------

        public static Identity ReadIdentity(string path)
        {
            var fi = new FileInfo(path.Length >= 250 ? DiskScanner.Long(path) : path);
            var id = new Identity
            {
                Path = path, Name = Path.GetFileName(path), Size = fi.Length, Created = fi.CreationTime, Modified = fi.LastWriteTime,
                Accessed = fi.LastAccessTime, Attributes = AttrText(fi.Attributes), Owner = "Indisponible"
            };
            try
            {
                var sec = File.GetAccessControl(fi.FullName, AccessControlSections.Owner);
                var sid = sec.GetOwner(typeof(SecurityIdentifier));
                try
                {
                    id.Owner = sid.Translate(typeof(NTAccount)).Value;
                }
                catch (IdentityNotMappedException)
                {
                    id.Owner = sid.Value;
                }
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException || ex is IOException || ex is InvalidOperationException)
            {
                id.Owner = "Refusé (droits insuffisants)";
            }
            catch (Exception ex) when (ex is NotSupportedException || ex is ArgumentException || ex is SystemException) { }

            try
            {
                var v = FileVersionInfo.GetVersionInfo(path);
                id.Version = Clean(v.FileVersion);
                id.Product = Clean(v.ProductName);
                id.Company = Clean(v.CompanyName);
                id.Description = Clean(v.FileDescription);
                id.Copyright = Clean(v.LegalCopyright);
                id.OriginalName = Clean(v.OriginalFilename);
            }
            catch (Exception ex) when (ex is IOException || ex is ArgumentException) { }
            return id;
        }

        private static string Clean(string s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

        private static string AttrText(FileAttributes a)
        {
            var l = new List<string>();
            void A(FileAttributes f, string t)
            {
                if ((a & f) != 0)
                {
                    l.Add(t);
                }
            }
            A(FileAttributes.ReadOnly, "Lecture seule");
            A(FileAttributes.Hidden, "Caché");
            A(FileAttributes.System, "Système");
            A(FileAttributes.Archive, "Archive");
            A(FileAttributes.Compressed, "Compressé");
            A(FileAttributes.Encrypted, "Chiffré");
            A(FileAttributes.Temporary, "Temporaire");
            A(FileAttributes.SparseFile, "Creux");
            A(FileAttributes.ReparsePoint, "Point de réanalyse");
            A(FileAttributes.Offline, "Hors ligne");
            A(FileAttributes.NotContentIndexed, "Non indexé");
            return l.Count == 0 ? "Aucun" : string.Join(", ", l);
        }

        // ---------- Signatures magiques ----------

        private sealed class Magic
        {
            public string Name, Family, Hex;
            public string[] Ext;
            public int Offset;
            public byte[] Bytes;
        }

        private const string FExec = "Exécutable", FArch = "Archive", FDoc = "Document", FImg = "Image", FAv = "Audio/vidéo", FDisk = "Image disque", FData = "Données", FFont = "Police";

        private static readonly Magic[] Magics = BuildMagics();
        private static readonly HashSet<string> KnownExt = new HashSet<string>(Magics.SelectMany(m => m.Ext).Concat(
            ("exe dll sys ocx cpl scr drv efi mui ax winmd node pyd com docx docm xlsx xlsm pptx pptm odt ods odp epub jar war ear apk aab vsix nupkg xpi appx msix " +
             "xps doc xls ppt msi msp mst pub vsd heic heif avif mp4 m4v m4a mov 3gp wav avi webp txt md log csv ini cfg conf xml html htm svg ps1 psm1 bat cmd vbs js json yml yaml py sh reg inf").Split(' ')),
            StringComparer.OrdinalIgnoreCase);

        private static Magic[] BuildMagics()
        {
            var l = new List<Magic>();
            void M(string hex, string name, string fam, string ext, int off = 0)
            {
                var b = new byte[hex.Length / 2];
                for (var i = 0; i < b.Length; i++)
                {
                    b[i] = byte.Parse(hex.Substring(i * 2, 2), NumberStyles.HexNumber);
                }
                l.Add(new Magic { Name = name, Family = fam, Hex = hex, Ext = ext.Length == 0 ? new string[0] : ext.Split(' '), Offset = off, Bytes = b });
            }
            void T(string text, string name, string fam, string ext, int off = 0)
                => M(string.Concat(Encoding.ASCII.GetBytes(text).Select(x => x.ToString("X2"))), name, fam, ext, off);

            M("7F454C46", "ELF (exécutable Linux/Unix)", FExec, "elf so o bin axf ko out");
            foreach (var h in new[] { "FEEDFACE", "FEEDFACF", "CEFAEDFE", "CFFAEDFE" })
            {
                M(h, "Mach-O (exécutable macOS)", FExec, "dylib bin o macho");
            }
            M("6465780A", "Dalvik DEX (Android)", FExec, "dex");
            M("0061736D", "WebAssembly", FExec, "wasm");
            T("#!", "Script avec shebang", FExec, "sh py pl rb bash zsh");
            M("526172211A070100", "RAR 5", FArch, "rar");
            M("526172211A0700", "RAR 4", FArch, "rar");
            M("377ABCAF271C", "7-Zip", FArch, "7z");
            M("1F8B", "GZIP", FArch, "gz tgz");
            T("BZh", "BZIP2", FArch, "bz2 tbz2");
            M("FD377A585A00", "XZ", FArch, "xz txz");
            M("28B52FFD", "Zstandard", FArch, "zst");
            M("04224D18", "LZ4", FArch, "lz4");
            T("ustar", "TAR", FArch, "tar", 257);
            T("MSCF", "Cabinet Microsoft (CAB)", FArch, "cab msu");
            M("1F9D", "Compress (.Z)", FArch, "z");
            T("!<arch>\ndebian", "Paquet Debian", FArch, "deb");
            T("!<arch>", "Archive ar", FArch, "a lib ar");
            M("EDABEEDB", "Paquet RPM", FArch, "rpm");
            T("MSWIM", "Image Windows (WIM)", FDisk, "wim esd swm");
            T("%PDF", "PDF", FDoc, "pdf");
            T("%!PS", "PostScript", FDoc, "ps eps");
            T("{\\rtf", "RTF", FDoc, "rtf doc");
            T("ITSF", "Aide compilée (CHM)", FDoc, "chm");
            M("89504E470D0A1A0A", "PNG", FImg, "png");
            M("FFD8FF", "JPEG", FImg, "jpg jpeg jpe jfif");
            T("GIF87a", "GIF", FImg, "gif");
            T("GIF89a", "GIF", FImg, "gif");
            M("49492A00", "TIFF", FImg, "tif tiff cr2 nef dng arw");
            M("4D4D002A", "TIFF", FImg, "tif tiff cr2 nef dng arw");
            T("8BPS", "Photoshop (PSD)", FImg, "psd psb");
            M("00000100", "Icône Windows", FImg, "ico");
            M("00000200", "Curseur Windows", FImg, "cur");
            M("1A45DFA3", "Matroska / WebM", FAv, "mkv webm mka");
            T("FLV", "Flash Video", FAv, "flv");
            M("000001BA", "MPEG-PS", FAv, "mpg mpeg vob");
            M("000001B3", "MPEG-1/2", FAv, "mpg mpeg m2v");
            T("ID3", "MP3", FAv, "mp3");
            M("FFFB", "MP3", FAv, "mp3");
            T("fLaC", "FLAC", FAv, "flac");
            T("OggS", "Ogg", FAv, "ogg oga ogv opus");
            M("3026B2758E66CF11", "ASF / WMV / WMA", FAv, "wmv wma asf");
            T("MThd", "MIDI", FAv, "mid midi");
            T("SQLite format 3", "Base SQLite", FData, "sqlite sqlite3 db db3");
            M("4C0000000114020000000000C000000000000046", "Raccourci Windows (LNK)", FExec, "lnk");
            T("ElfFile", "Journal d'événements (EVTX)", FData, "evtx");
            T("regf", "Ruche de registre", FData, "dat hiv reg");
            M("D4C3B2A1", "Capture réseau (PCAP)", FData, "pcap cap");
            M("0A0D0D0A", "Capture réseau (PCAPNG)", FData, "pcapng");
            M("4D444D5093A7", "Vidage mémoire (minidump)", FData, "dmp mdmp");
            T("MAM", "Prefetch compressé", FData, "pf");
            M("03D9A29A", "Coffre KeePass", FData, "kdbx kdb");
            T("-----BEGIN ", "Clé ou certificat PEM", FData, "pem crt cer key csr pub");
            T("conectix", "Disque virtuel VHD", FDisk, "vhd");
            T("vhdxfile", "Disque virtuel VHDX", FDisk, "vhdx");
            T("KDM", "Disque virtuel VMDK", FDisk, "vmdk");
            M("514649FB", "Disque virtuel QCOW2", FDisk, "qcow2 qcow");
            T("CD001", "Image ISO 9660", FDisk, "iso", 0x8001);
            T("CD001", "Image ISO 9660", FDisk, "iso", 0x8801);
            T("CD001", "Image ISO 9660", FDisk, "iso", 0x9001);
            T("wOFF", "Police WOFF", FFont, "woff");
            T("wOF2", "Police WOFF2", FFont, "woff2");
            T("OTTO", "Police OpenType", FFont, "otf");
            M("0001000000", "Police TrueType", FFont, "ttf ttc");
            return l.ToArray();
        }

        public static int MagicCount => Magics.Select(m => m.Name).Distinct().Count();

        public static TypeReport Identify(string path, PeReport pe = null)
        {
            var ext = Path.GetExtension(path).TrimStart('.').ToLowerInvariant();
            var r = new TypeReport { Extension = ext };
            using var fs = OpenShared(path);
            if (fs.Length == 0)
            {
                r.Name = "Fichier vide";
                r.Family = FData;
                r.Level = HintLevel.Info;
                r.Message = "Aucun octet à analyser.";
                return r;
            }

            var head = new byte[Math.Min(0x9010, fs.Length)];
            var read = 0;
            while (read < head.Length)
            {
                var n = fs.Read(head, read, head.Length - read);
                if (n <= 0)
                {
                    break;
                }
                read += n;
            }

            string name = null, family = null;
            string[] exts = null;
            var alsoKnown = false;

            if (read >= 64 && head[0] == 'M' && head[1] == 'Z')
            {
                var isPe = IsPeSignature(head, read, fs);
                name = isPe ? PeName(pe) : "Exécutable MS-DOS";
                family = FExec;
                exts = "exe dll sys ocx cpl scr drv efi mui ax winmd node pyd com".Split(' ');
            }
            else if (StartsWith(head, read, 0, 0x50, 0x4B, 0x03, 0x04) || StartsWith(head, read, 0, 0x50, 0x4B, 0x05, 0x06) || StartsWith(head, read, 0, 0x50, 0x4B, 0x07, 0x08))
            {
                ClassifyZip(fs, out name, out exts);
                family = FArch;
            }
            else if (StartsWith(head, read, 0, 0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1))
            {
                ClassifyOle(fs, out name, out exts, out var exe);
                family = exe ? FExec : FDoc;
            }
            else if (read >= 12 && Ascii(head, 0, 4) == "RIFF")
            {
                var sub = Ascii(head, 8, 4);
                if (sub == "WAVE")
                {
                    name = "Audio WAV";
                    exts = new[] { "wav" };
                    family = FAv;
                }
                else if (sub == "AVI ")
                {
                    name = "Vidéo AVI";
                    exts = new[] { "avi" };
                    family = FAv;
                }
                else if (sub == "WEBP")
                {
                    name = "Image WebP";
                    exts = new[] { "webp" };
                    family = FImg;
                }
                else
                {
                    name = "Conteneur RIFF (" + sub.Trim() + ")";
                    exts = new string[0];
                    family = FData;
                }
            }
            else if (read >= 12 && Ascii(head, 4, 4) == "ftyp")
            {
                ClassifyFtyp(Ascii(head, 8, 4), out name, out exts, out family);
            }
            else if (read >= 2 && head[0] == 0xCA && head[1] == 0xFE && read >= 8 && head[2] == 0xBA && head[3] == 0xBE)
            {
                // Même nombre magique : le mot suivant distingue une classe Java (version >= 45) d'un binaire universel macOS.
                var v = (head[6] << 8) | head[7];
                if (v >= 45)
                {
                    name = "Classe Java";
                    exts = new[] { "class" };
                }
                else
                {
                    name = "Mach-O universel (macOS)";
                    exts = new[] { "dylib", "bin" };
                }
                family = FExec;
            }
            else if (read >= 8 && Ascii(head, 4, 4) == "SCCA")
            {
                name = "Prefetch Windows";
                exts = new[] { "pf" };
                family = FData;
            }
            else if (read >= 8 && head[4] == 0xEF && head[5] == 0xCD && head[6] == 0xAB && head[7] == 0x89)
            {
                name = "Base ESE (Jet Blue)";
                exts = "edb dit sdb dat".Split(' ');
                family = FData;
            }
            else if (read >= 2 && head[0] == 'B' && head[1] == 'M' && read >= 14 && BitConverter.ToInt32(head, 2) == fs.Length)
            {
                name = "Image BMP";
                exts = new[] { "bmp", "dib" };
                family = FImg;
            }
            else
            {
                foreach (var m in Magics.OrderByDescending(x => x.Bytes.Length))
                {
                    if (Matches(head, read, m))
                    {
                        name = m.Name;
                        family = m.Family;
                        exts = m.Ext;
                        break;
                    }
                }
            }

            if (name == null)
            {
                ClassifyText(head, read, out name, out family, out exts, out alsoKnown);
            }

            r.Name = name;
            r.Family = family;
            r.Known = name != null && family != null && !name.StartsWith("Format inconnu", StringComparison.Ordinal);
            CompareExtension(r, exts, alsoKnown, path);
            return r;
        }

        private static string PeName(PeReport pe) => pe == null ? "Exécutable Windows (PE)" : "Exécutable Windows (" + pe.Kind + ", " + pe.Machine + ")";

        private static void CompareExtension(TypeReport r, string[] exts, bool lenient, string path)
        {
            var ext = r.Extension;
            var isExecFamily = r.Family == FExec;
            var matched = exts != null && exts.Contains(ext, StringComparer.OrdinalIgnoreCase);

            if (!r.Known)
            {
                r.Level = HintLevel.Info;
                r.Message = "Signature inconnue : le contenu ne se rattache à aucun format répertorié.";
            }
            else if (matched)
            {
                r.Level = HintLevel.Info;
                r.Message = "L'extension correspond au contenu.";
            }
            else if (lenient)
            {
                r.Level = HintLevel.Info;
                r.Message = ext.Length == 0 ? "Fichier texte sans extension." : "Contenu texte : pas de signature à comparer.";
                if (KnownExt.Contains(ext) && !IsTextExt(ext))
                {
                    r.Level = HintLevel.Warn;
                    r.Mismatch = true;
                    r.Message = "Écart : l'extension ." + ext + " annonce un format binaire, le contenu est du texte.";
                }
            }
            else if (isExecFamily)
            {
                r.Level = HintLevel.Bad;
                r.Mismatch = true;
                r.Message = ext.Length == 0
                    ? "Exécutable sans extension : Windows ne le montre pas comme un programme."
                    : "Alerte : ce fichier se présente comme ." + ext + " mais son contenu est un exécutable (" + r.Name + ").";
            }
            else if (ext.Length == 0)
            {
                r.Level = HintLevel.Info;
                r.Message = "Pas d'extension : le contenu indique " + r.Name + ".";
            }
            else if (KnownExt.Contains(ext))
            {
                r.Level = HintLevel.Warn;
                r.Mismatch = true;
                r.Message = "Écart : extension ." + ext + ", contenu " + r.Name + ".";
            }
            else
            {
                r.Level = HintLevel.Info;
                r.Message = "Extension ." + ext + " propre à un logiciel, contenu " + r.Name + ".";
            }

            // Astuces de nommage, valables quel que soit le contenu.
            var name = Path.GetFileName(path);
            if (name.IndexOf('‮') >= 0)
            {
                r.Level = HintLevel.Bad;
                r.Mismatch = true;
                r.Message = "Alerte : le nom contient un caractère d'inversion (U+202E) qui masque la vraie extension. " + r.Message;
            }
            else
            {
                var parts = name.Split('.');
                if (parts.Length >= 3 && isExecFamily && matched && KnownExt.Contains(parts[parts.Length - 2].ToLowerInvariant())
                    && !exts.Contains(parts[parts.Length - 2], StringComparer.OrdinalIgnoreCase))
                {
                    r.Level = HintLevel.Warn;
                    r.Mismatch = true;
                    r.Message = "Double extension : ." + parts[parts.Length - 2] + "." + ext + ", technique classique pour passer un programme pour un document.";
                }
            }
        }

        private static bool IsTextExt(string e) => "txt md log csv ini cfg conf xml html htm svg ps1 psm1 bat cmd vbs js json yml yaml py sh reg inf rtf".Split(' ').Contains(e);

        private static bool IsPeSignature(byte[] head, int read, FileStream fs)
        {
            var off = BitConverter.ToInt32(head, 0x3C);
            if (off < 0 || off > fs.Length - 4)
            {
                return false;
            }
            if (off + 4 <= read)
            {
                return head[off] == 'P' && head[off + 1] == 'E' && head[off + 2] == 0 && head[off + 3] == 0;
            }
            var b = new byte[4];
            fs.Position = off;
            return fs.Read(b, 0, 4) == 4 && b[0] == 'P' && b[1] == 'E' && b[2] == 0 && b[3] == 0;
        }

        private static bool StartsWith(byte[] h, int read, int off, params byte[] s)
        {
            if (off + s.Length > read)
            {
                return false;
            }
            for (var i = 0; i < s.Length; i++)
            {
                if (h[off + i] != s[i])
                {
                    return false;
                }
            }
            return true;
        }

        private static bool Matches(byte[] h, int read, Magic m) => StartsWith(h, read, m.Offset, m.Bytes);

        private static string Ascii(byte[] h, int off, int len)
        {
            var sb = new StringBuilder(len);
            for (var i = 0; i < len; i++)
            {
                sb.Append(h[off + i] >= 32 && h[off + i] < 127 ? (char)h[off + i] : '?');
            }
            return sb.ToString();
        }

        private static void ClassifyFtyp(string brand, out string name, out string[] exts, out string family)
        {
            family = FAv;
            switch (brand.Trim().ToLowerInvariant())
            {
                case "heic": case "heix": case "hevc": case "mif1": case "msf1":
                    name = "Image HEIF/HEIC";
                    exts = new[] { "heic", "heif" };
                    family = FImg;
                    break;
                case "avif": case "avis":
                    name = "Image AVIF";
                    exts = new[] { "avif" };
                    family = FImg;
                    break;
                case "qt":
                    name = "Vidéo QuickTime";
                    exts = new[] { "mov", "qt" };
                    break;
                case "m4a": case "m4b":
                    name = "Audio M4A";
                    exts = new[] { "m4a", "m4b", "mp4" };
                    break;
                case "crx":
                    name = "Image Canon CR3";
                    exts = new[] { "cr3" };
                    family = FImg;
                    break;
                case "3gp4": case "3gp5": case "3gp6":
                    name = "Vidéo 3GP";
                    exts = new[] { "3gp", "mp4" };
                    break;
                default:
                    name = "Vidéo MP4";
                    exts = new[] { "mp4", "m4v", "mov", "m4a", "f4v" };
                    break;
            }
        }

        // Le répertoire central d'un ZIP nomme tout le contenu sans rien décompresser.
        private static void ClassifyZip(FileStream fs, out string name, out string[] exts)
        {
            name = "Archive ZIP";
            exts = "zip cbz".Split(' ');
            var names = ZipNames(fs);
            bool Has(string prefix) => names.Any(n => n.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));

            if (names.Any(n => n.Equals("[Content_Types].xml", StringComparison.OrdinalIgnoreCase)))
            {
                if (Has("word/"))
                {
                    name = "Document Word (OOXML)";
                    exts = "docx docm dotx dotm".Split(' ');
                    return;
                }
                if (Has("xl/"))
                {
                    name = "Classeur Excel (OOXML)";
                    exts = "xlsx xlsm xltx xltm xlsb".Split(' ');
                    return;
                }
                if (Has("ppt/"))
                {
                    name = "Présentation PowerPoint (OOXML)";
                    exts = "pptx pptm potx ppsx".Split(' ');
                    return;
                }
                if (Has("AppxManifest.xml"))
                {
                    name = "Paquet MSIX/AppX";
                    exts = "msix appx".Split(' ');
                    return;
                }
                if (Has("extension.vsixmanifest"))
                {
                    name = "Extension Visual Studio";
                    exts = new[] { "vsix" };
                    return;
                }
                if (names.Any(n => n.EndsWith(".nuspec", StringComparison.OrdinalIgnoreCase)))
                {
                    name = "Paquet NuGet";
                    exts = new[] { "nupkg", "snupkg" };
                    return;
                }
                if (Has("FixedDocSeq") || Has("Documents/"))
                {
                    name = "Document XPS";
                    exts = "xps oxps".Split(' ');
                    return;
                }
                name = "Conteneur OOXML";
                exts = new string[0];
                return;
            }
            if (Has("AndroidManifest.xml") || Has("classes.dex"))
            {
                name = "Application Android (APK)";
                exts = "apk aab".Split(' ');
                return;
            }
            if (Has("META-INF/MANIFEST.MF"))
            {
                name = "Archive Java (JAR)";
                exts = "jar war ear".Split(' ');
                return;
            }
            if (Has("manifest.json") && (Has("background") || Has("content")))
            {
                name = "Extension de navigateur";
                exts = "xpi crx zip".Split(' ');
                return;
            }
            if (Has("mimetype"))
            {
                var mt = ZipMimetype(fs);
                if (mt.Contains("epub"))
                {
                    name = "Livre EPUB";
                    exts = new[] { "epub" };
                    return;
                }
                if (mt.Contains("opendocument.text"))
                {
                    name = "Document OpenDocument";
                    exts = "odt ott".Split(' ');
                    return;
                }
                if (mt.Contains("spreadsheet"))
                {
                    name = "Classeur OpenDocument";
                    exts = "ods ots".Split(' ');
                    return;
                }
                if (mt.Contains("presentation"))
                {
                    name = "Présentation OpenDocument";
                    exts = "odp otp".Split(' ');
                    return;
                }
            }
        }

        private static string ZipMimetype(FileStream fs)
        {
            var b = new byte[128];
            fs.Position = 0;
            var n = fs.Read(b, 0, b.Length);
            return Encoding.ASCII.GetString(b, 0, n);
        }

        private static List<string> ZipNames(FileStream fs)
        {
            var names = new List<string>();
            try
            {
                var tail = (int)Math.Min(66000, fs.Length);
                var b = new byte[tail];
                fs.Position = fs.Length - tail;
                var got = fs.Read(b, 0, tail);
                var eocd = -1;
                for (var i = got - 22; i >= 0; i--)
                {
                    if (b[i] == 0x50 && b[i + 1] == 0x4B && b[i + 2] == 5 && b[i + 3] == 6)
                    {
                        eocd = i;
                        break;
                    }
                }
                if (eocd < 0)
                {
                    return names;
                }
                long cdSize = BitConverter.ToUInt32(b, eocd + 12), cdOff = BitConverter.ToUInt32(b, eocd + 16);
                if (cdSize == 0xFFFFFFFF || cdOff == 0xFFFFFFFF)
                {
                    return names;
                }
                var len = (int)Math.Min(cdSize, 4 * 1024 * 1024);
                var cd = new byte[len];
                fs.Position = cdOff;
                var r = fs.Read(cd, 0, len);
                var p = 0;
                while (p + 46 <= r && names.Count < 20000 && cd[p] == 0x50 && cd[p + 1] == 0x4B && cd[p + 2] == 1 && cd[p + 3] == 2)
                {
                    int nl = BitConverter.ToUInt16(cd, p + 28), el = BitConverter.ToUInt16(cd, p + 30), cl = BitConverter.ToUInt16(cd, p + 32);
                    if (p + 46 + nl > r)
                    {
                        break;
                    }
                    names.Add(Encoding.UTF8.GetString(cd, p + 46, nl));
                    p += 46 + nl + el + cl;
                }
            }
            catch (IOException) { }
            return names;
        }

        // Conteneur OLE2 : le premier secteur de répertoire suffit à le nommer. Le CLSID racine trahit un MSI.
        private static void ClassifyOle(FileStream fs, out string name, out string[] exts, out bool exe)
        {
            name = "Conteneur OLE2 (Office ancien)";
            exts = "doc xls ppt msi msg pub vsd ole".Split(' ');
            exe = false;
            try
            {
                var h = new byte[512];
                fs.Position = 0;
                if (fs.Read(h, 0, 512) < 512)
                {
                    return;
                }
                var sectorSize = 1 << BitConverter.ToUInt16(h, 30);
                var first = BitConverter.ToInt32(h, 48);
                if (sectorSize < 512 || sectorSize > 65536 || first < 0)
                {
                    return;
                }
                var d = new byte[sectorSize];
                fs.Position = (first + 1L) * sectorSize;
                var n = fs.Read(d, 0, sectorSize);
                if (n < 128)
                {
                    return;
                }
                var clsid = BitConverter.ToString(d, 80, 16).Replace("-", "");
                if (clsid == "84100C0000000000C000000000000046" || clsid == "86100C0000000000C000000000000046")
                {
                    name = "Installeur Windows (MSI)";
                    exts = "msi msp mst".Split(' ');
                    exe = true;
                    return;
                }
                var entries = new List<string>();
                for (var p = 0; p + 128 <= n; p += 128)
                {
                    var len = BitConverter.ToUInt16(d, p + 64);
                    if (len >= 2 && len <= 64)
                    {
                        entries.Add(Encoding.Unicode.GetString(d, p, len - 2));
                    }
                }
                if (entries.Contains("WordDocument"))
                {
                    name = "Document Word 97-2003";
                    exts = "doc dot".Split(' ');
                }
                else if (entries.Contains("Workbook") || entries.Contains("Book"))
                {
                    name = "Classeur Excel 97-2003";
                    exts = "xls xlt".Split(' ');
                }
                else if (entries.Contains("PowerPoint Document"))
                {
                    name = "Présentation PowerPoint 97-2003";
                    exts = "ppt pps pot".Split(' ');
                }
                else if (entries.Any(e => e.StartsWith("__substg1.0", StringComparison.Ordinal)))
                {
                    name = "Message Outlook";
                    exts = new[] { "msg" };
                }
            }
            catch (IOException) { }
        }

        private static void ClassifyText(byte[] h, int read, out string name, out string family, out string[] exts, out bool text)
        {
            family = FDoc;
            exts = null;
            text = true;
            var skip = 0;
            if (StartsWith(h, read, 0, 0xEF, 0xBB, 0xBF))
            {
                skip = 3;
            }
            else if (StartsWith(h, read, 0, 0xFF, 0xFE) || StartsWith(h, read, 0, 0xFE, 0xFF))
            {
                name = "Texte UTF-16";
                return;
            }

            var sample = Math.Min(read, 8192);
            var nul = 0;
            var ctrl = 0;
            for (var i = skip; i < sample; i++)
            {
                if (h[i] == 0)
                {
                    nul++;
                }
                else if (h[i] < 9 || (h[i] > 13 && h[i] < 32))
                {
                    ctrl++;
                }
            }
            if (nul > 0 || ctrl > sample / 20)
            {
                name = "Format inconnu";
                family = FData;
                text = false;
                return;
            }
            var s = Encoding.UTF8.GetString(h, skip, Math.Min(sample - skip, 512)).TrimStart().ToLowerInvariant();
            if (s.StartsWith("<?xml", StringComparison.Ordinal))
            {
                name = "XML";
            }
            else if (s.StartsWith("<!doctype html", StringComparison.Ordinal) || s.StartsWith("<html", StringComparison.Ordinal))
            {
                name = "HTML";
            }
            else if (s.StartsWith("<svg", StringComparison.Ordinal))
            {
                name = "SVG";
            }
            else
            {
                name = "Texte brut";
            }
        }

        // ---------- PE ----------

        private static readonly Dictionary<string, string> SuspectImports = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["VirtualAllocEx"] = "réserve de la mémoire dans un autre processus",
            ["WriteProcessMemory"] = "écrit dans la mémoire d'un autre processus",
            ["CreateRemoteThread"] = "lance un fil dans un autre processus",
            ["CreateRemoteThreadEx"] = "lance un fil dans un autre processus",
            ["NtCreateThreadEx"] = "lance un fil par l'API native",
            ["RtlCreateUserThread"] = "lance un fil par l'API native",
            ["NtWriteVirtualMemory"] = "écrit en mémoire distante par l'API native",
            ["NtUnmapViewOfSection"] = "vide un processus, typique du remplacement de processus",
            ["QueueUserAPC"] = "injecte du code par file APC",
            ["SetThreadContext"] = "détourne un fil existant",
            ["SetWindowsHookExA"] = "intercepte des évènements globaux",
            ["SetWindowsHookExW"] = "intercepte des évènements globaux",
            ["GetAsyncKeyState"] = "lit l'état du clavier",
            ["AdjustTokenPrivileges"] = "active des privilèges",
            ["MiniDumpWriteDump"] = "vide la mémoire d'un processus",
            ["URLDownloadToFileA"] = "télécharge un fichier",
            ["URLDownloadToFileW"] = "télécharge un fichier",
            ["WinExec"] = "lance une commande",
            ["IsDebuggerPresent"] = "détecte un débogueur",
            ["CheckRemoteDebuggerPresent"] = "détecte un débogueur",
        };

        private static readonly HashSet<string> Injection = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { "VirtualAllocEx", "WriteProcessMemory", "CreateRemoteThread", "CreateRemoteThreadEx", "NtCreateThreadEx", "QueueUserAPC", "SetThreadContext" };

        public static bool IsSuspect(string fn) => SuspectImports.ContainsKey(fn);

        private static readonly string[] PackerSections = { "UPX0", "UPX1", "UPX2", ".aspack", ".adata", ".packed", ".themida", ".vmp0", ".vmp1", ".enigma1", ".petite", ".mpress1", ".nsp0", "pebundle" };

        public static double Entropy(long[] h, long total)
        {
            if (total == 0)
            {
                return 0;
            }
            double e = 0;
            for (var i = 0; i < 256; i++)
            {
                if (h[i] == 0)
                {
                    continue;
                }
                var p = (double)h[i] / total;
                e -= p * Math.Log(p, 2);
            }
            return e;
        }

        /// <summary>Lecture structurelle du fichier, à la main : aucun LoadLibrary. Null si ce n'est pas un PE exploitable.</summary>
        public static PeReport ParsePe(string path, CancellationToken ct)
        {
            try
            {
                return ReadPe(path, ct);
            }
            catch (EndOfStreamException)
            {
                return null;
            }
        }

        private static PeReport ReadPe(string path, CancellationToken ct)
        {
            using var fs = OpenShared(path);
            if (fs.Length < 0x40)
            {
                return null;
            }
            var br = new BinaryReader(fs);
            if (br.ReadUInt16() != 0x5A4D)
            {
                return null;
            }
            fs.Position = 0x3C;
            var nt = br.ReadUInt32();
            if (nt > fs.Length - 24)
            {
                return null;
            }
            fs.Position = nt;
            if (br.ReadUInt32() != 0x4550)
            {
                return null;
            }

            var pe = new PeReport();
            var machine = br.ReadUInt16();
            var nSections = br.ReadUInt16();
            var stamp = br.ReadUInt32();
            br.ReadUInt32();
            br.ReadUInt32();
            var optSize = br.ReadUInt16();
            var chars = br.ReadUInt16();
            var optStart = fs.Position;
            var magic = br.ReadUInt16();
            if (magic != 0x10B && magic != 0x20B)
            {
                return null;
            }
            pe.Is64 = magic == 0x20B;
            pe.IsDll = (chars & 0x2000) != 0;
            pe.Machine = MachineName(machine);

            int linkMajor = br.ReadByte(), linkMinor = br.ReadByte();
            pe.Linker = linkMajor + "." + linkMinor;
            fs.Position = optStart + 16;
            pe.EntryPoint = br.ReadUInt32();
            fs.Position = optStart + 68;
            var subsystem = br.ReadUInt16();
            var dllChars = br.ReadUInt16();
            pe.Subsystem = SubsystemName(subsystem);
            pe.Kind = pe.IsDll ? "DLL" : subsystem == 1 ? "pilote ou natif" : "EXE";

            var prot = new List<string>();
            if ((dllChars & 0x40) != 0)
            {
                prot.Add("ASLR");
            }
            if ((dllChars & 0x100) != 0)
            {
                prot.Add("DEP");
            }
            if ((dllChars & 0x4000) != 0)
            {
                prot.Add("CFG");
            }
            if ((dllChars & 0x400) != 0)
            {
                prot.Add("sans SEH");
            }
            pe.Protections = prot.Count == 0 ? "Aucune" : string.Join(", ", prot);

            fs.Position = optStart + (pe.Is64 ? 108 : 92);
            var dirCount = Math.Min(br.ReadUInt32(), 16u);
            var dirs = new uint[16, 2];
            for (var i = 0; i < dirCount; i++)
            {
                dirs[i, 0] = br.ReadUInt32();
                dirs[i, 1] = br.ReadUInt32();
            }
            pe.IsDotNet = dirs[14, 0] != 0;
            pe.SecurityOffset = dirs[4, 0];
            pe.SecuritySize = dirs[4, 1];

            fs.Position = optStart + optSize;
            var maxEnd = 0L;
            var count = Math.Min((int)nSections, 96);
            var raw = new List<(long va, long rawPtr, long rawSize, long vSize)>();
            for (var i = 0; i < count; i++)
            {
                var name = br.ReadBytes(8);
                var nameStr = Encoding.UTF8.GetString(name).TrimEnd('\0');
                var vSize = (long)br.ReadUInt32();
                var va = (long)br.ReadUInt32();
                var rawSize = (long)br.ReadUInt32();
                var rawPtr = (long)br.ReadUInt32();
                fs.Position += 12;
                var ch = br.ReadUInt32();
                var s = new PeSection
                {
                    Name = nameStr, RawSize = rawSize, RawOffset = rawPtr, VirtualSize = vSize,
                    Exec = (ch & 0x20000000) != 0, Write = (ch & 0x80000000) != 0
                };
                s.Flags = ((ch & 0x40000000) != 0 ? "L" : "-") + (s.Write ? "E" : "-") + (s.Exec ? "X" : "-");
                pe.Sections.Add(s);
                raw.Add((va, rawPtr, rawSize, vSize));
                if (rawPtr + rawSize <= fs.Length)
                {
                    maxEnd = Math.Max(maxEnd, rawPtr + rawSize);
                }
            }

            foreach (var s in pe.Sections)
            {
                ct.ThrowIfCancellationRequested();
                s.Entropy = RangeEntropy(fs, s.RawOffset, s.RawSize);
            }

            long Rva(long rva)
            {
                foreach (var r in raw)
                {
                    var span = Math.Max(r.vSize, r.rawSize);
                    if (rva >= r.va && rva < r.va + span)
                    {
                        return rva - r.va + r.rawPtr;
                    }
                }
                return -1;
            }
            string Sz(long off)
            {
                if (off < 0 || off >= fs.Length)
                {
                    return null;
                }
                fs.Position = off;
                var b = br.ReadBytes(256);
                var e = Array.IndexOf(b, (byte)0);
                return e <= 0 ? null : Encoding.ASCII.GetString(b, 0, e);
            }

            ReadImports(pe, fs, br, dirs[1, 0], Rva, Sz);
            BuildPeHints(pe, fs.Length, maxEnd, stamp, Rva(pe.EntryPoint), raw);
            return pe;
        }

        private static void ReadImports(PeReport pe, FileStream fs, BinaryReader br, uint dir, Func<long, long> rva, Func<long, string> sz)
        {
            if (dir == 0)
            {
                return;
            }
            try
            {
                var off = rva(dir);
                if (off < 0)
                {
                    return;
                }
                var total = 0;
                for (var i = 0; i < 2048 && total < 30000; i++)
                {
                    fs.Position = off + i * 20L;
                    if (fs.Position + 20 > fs.Length)
                    {
                        break;
                    }
                    uint ilt = br.ReadUInt32();
                    br.ReadUInt32();
                    br.ReadUInt32();
                    uint name = br.ReadUInt32(), iat = br.ReadUInt32();
                    if (name == 0)
                    {
                        break;
                    }
                    var dll = sz(rva(name));
                    if (dll == null)
                    {
                        continue;
                    }
                    var imp = new PeImport { Dll = dll };
                    var t = rva(ilt != 0 ? ilt : iat);
                    for (var k = 0; t >= 0 && k < 8192 && total < 30000; k++, total++)
                    {
                        fs.Position = t + k * (pe.Is64 ? 8L : 4L);
                        if (fs.Position + 8 > fs.Length)
                        {
                            break;
                        }
                        var thunk = pe.Is64 ? br.ReadUInt64() : br.ReadUInt32();
                        if (thunk == 0)
                        {
                            break;
                        }
                        var byOrdinal = pe.Is64 ? (thunk >> 63) != 0 : (thunk & 0x80000000) != 0;
                        if (byOrdinal)
                        {
                            imp.Functions.Add("#" + (thunk & 0xFFFF));
                            continue;
                        }
                        var fn = sz(rva((long)(thunk & 0x7FFFFFFF) + 2));
                        if (fn != null)
                        {
                            imp.Functions.Add(fn);
                            if (SuspectImports.ContainsKey(fn))
                            {
                                imp.Suspicious++;
                            }
                        }
                    }
                    pe.Imports.Add(imp);
                }
            }
            catch (EndOfStreamException) { }
            catch (IOException) { }
        }

        private static void BuildPeHints(PeReport pe, long size, long end, uint stamp, long entry, List<(long va, long rawPtr, long rawSize, long vSize)> raw)
        {
            var hints = pe.Hints;
            var date = DateTimeOffset.FromUnixTimeSeconds(stamp).LocalDateTime;
            if (stamp == 0)
            {
                pe.Timestamp = "Non renseignée";
            }
            else if (date > DateTime.Now.AddDays(1) || date.Year < 1995)
            {
                pe.Timestamp = "Non significative (" + date.ToString("d MMM yyyy") + ")";
                hints.Add(new Hint(HintLevel.Info, "Date de compilation invraisemblable",
                    "Soit une compilation reproductible (la valeur est alors une empreinte), soit une date falsifiée."));
            }
            else
            {
                pe.Compiled = date;
                pe.Timestamp = date.ToString("d MMM yyyy HH:mm");
            }

            foreach (var s in pe.Sections.Where(x => x.RawSize >= 1024))
            {
                if (s.Entropy >= 7.2)
                {
                    hints.Add(new Hint(s.Exec ? HintLevel.Warn : HintLevel.Info, "Entropie élevée dans " + s.Name + " (" + s.Entropy.ToString("0.00") + " / 8)",
                        s.Exec ? "Du code ne dépasse pas d'ordinaire 6,8 : piste de compression ou de chiffrement (packing)."
                               : "Données compressées ou chiffrées, ce qui est banal pour des ressources."));
                }
            }
            foreach (var s in pe.Sections.Where(x => PackerSections.Contains(x.Name, StringComparer.OrdinalIgnoreCase)))
            {
                hints.Add(new Hint(HintLevel.Warn, "Section " + s.Name, "Nom laissé par un packer connu."));
            }
            foreach (var s in pe.Sections.Where(x => x.Exec && x.Write))
            {
                hints.Add(new Hint(HintLevel.Warn, "Section " + s.Name + " à la fois inscriptible et exécutable", "Code qui se modifie lui-même, fréquent chez les packers."));
            }

            if (entry >= 0 && pe.EntryPoint != 0)
            {
                var host = pe.Sections.FirstOrDefault(s => entry >= s.RawOffset && entry < s.RawOffset + s.RawSize);
                if (host != null && !host.Exec)
                {
                    hints.Add(new Hint(HintLevel.Warn, "Point d'entrée dans une section non exécutable (" + host.Name + ")"));
                }
            }
            else if (pe.EntryPoint != 0 && entry < 0)
            {
                hints.Add(new Hint(HintLevel.Warn, "Point d'entrée hors de toute section"));
            }

            var fnCount = pe.Imports.Sum(i => i.Functions.Count);
            if (!pe.IsDotNet && !pe.IsDll && fnCount > 0 && fnCount <= 12)
            {
                hints.Add(new Hint(HintLevel.Warn, "Très peu d'imports (" + fnCount + ")", "Un programme réel en a des dizaines ; un packer résout le reste à l'exécution."));
            }
            if (!pe.IsDotNet && !pe.IsDll && fnCount == 0)
            {
                hints.Add(new Hint(HintLevel.Warn, "Aucun import déclaré", "Les fonctions sont résolues à l'exécution."));
            }

            var all = pe.Imports.SelectMany(i => i.Functions).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var inj = all.Where(Injection.Contains).ToList();
            if (inj.Count >= 2)
            {
                hints.Add(new Hint(HintLevel.Warn, "Combinaison d'injection : " + string.Join(", ", inj),
                    "Ensemble typique pour écrire puis lancer du code ailleurs. Les débogueurs et antivirus l'emploient aussi."));
            }
            foreach (var fn in all.Where(f => SuspectImports.ContainsKey(f) && !(inj.Count >= 2 && Injection.Contains(f))))
            {
                hints.Add(new Hint(HintLevel.Info, fn, "Importe une fonction qui " + SuspectImports[fn] + "."));
            }

            var after = pe.SecuritySize > 0 && pe.SecurityOffset >= end ? pe.SecurityOffset : size;
            pe.Overlay = Math.Max(0, after - end);
            if (pe.Overlay > 4096 && end > 0)
            {
                hints.Add(new Hint(HintLevel.Info, "Données après la dernière section (" + Fmt.Size(pe.Overlay) + ")", "Installeurs et archives auto-extractibles font ainsi, certains droppers aussi."));
            }
        }

        private static double RangeEntropy(FileStream fs, long offset, long size)
        {
            if (offset <= 0 || size <= 0 || offset >= fs.Length)
            {
                return 0;
            }
            var remain = Math.Min(size, Math.Min(fs.Length - offset, 64L * 1024 * 1024));
            var h = new long[256];
            var buf = new byte[256 * 1024];
            fs.Position = offset;
            var total = 0L;
            while (remain > 0)
            {
                var n = fs.Read(buf, 0, (int)Math.Min(buf.Length, remain));
                if (n <= 0)
                {
                    break;
                }
                for (var i = 0; i < n; i++)
                {
                    h[buf[i]]++;
                }
                total += n;
                remain -= n;
            }
            return Entropy(h, total);
        }

        private static string MachineName(ushort m)
        {
            switch (m)
            {
                case 0x8664: return "x64";
                case 0x14C: return "x86";
                case 0xAA64: return "ARM64";
                case 0x1C0: case 0x1C4: return "ARM";
                case 0x200: return "Itanium";
                default: return "0x" + m.ToString("X4");
            }
        }

        private static string SubsystemName(ushort s)
        {
            switch (s)
            {
                case 1: return "Natif (pilote)";
                case 2: return "Windows, graphique";
                case 3: return "Windows, console";
                case 9: return "Windows CE";
                case 10: return "EFI application";
                case 11: return "EFI pilote de démarrage";
                case 12: return "EFI pilote d'exécution";
                case 14: return "Xbox";
                default: return "Inconnu (" + s + ")";
            }
        }

        // ---------- Authenticode ----------

        private static readonly HashSet<string> Signable = new HashSet<string>(
            "exe dll sys ocx cpl scr drv efi msi msp mst cab cat ps1 psm1 psd1 vbs js wsf msix appx".Split(' '), StringComparer.OrdinalIgnoreCase);

        public static async Task<SignatureReport> ReadSignature(string path, PeReport pe, string family, CancellationToken ct)
        {
            var ext = Path.GetExtension(path).TrimStart('.');
            if (pe == null && family != FExec && !Signable.Contains(ext))
            {
                return new SignatureReport { Applicable = false, Status = "Sans objet", Detail = "Ce format ne porte pas de signature Authenticode." };
            }

            var q = path.Replace("'", "''");
            var ps = "$s=Get-AuthenticodeSignature -LiteralPath '" + q + "' -ErrorAction Stop;" +
                     "$c=$s.SignerCertificate;$t=$s.TimeStamperCertificate;" +
                     "[pscustomobject]@{Status=\"$($s.Status)\";Msg=$s.StatusMessage;Type=\"$($s.SignatureType)\";Os=[bool]$s.IsOSBinary;" +
                     "Subject=$(if($c){$c.Subject});Issuer=$(if($c){$c.Issuer});Thumb=$(if($c){$c.Thumbprint});" +
                     "From=$(if($c){$c.NotBefore.ToString('yyyy-MM-dd')});To=$(if($c){$c.NotAfter.ToString('yyyy-MM-dd')});" +
                     "Ts=$(if($t){$t.Subject})}";
            var rows = await Sh.PsRows(ps, 3, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (rows.Count == 0)
            {
                return new SignatureReport { Status = "Indisponible", Level = HintLevel.Warn, Detail = "Get-AuthenticodeSignature n'a pas répondu." };
            }

            var x = rows[0];
            var st = x.S("Status");
            var r = new SignatureReport { Thumbprint = x.S("Thumb"), Detail = x.S("Msg") };
            switch (st)
            {
                case "Valid":
                    r.Status = "Signature valide";
                    r.Level = HintLevel.Info;
                    break;
                case "NotSigned":
                    r.Status = "Non signé";
                    r.Level = HintLevel.Warn;
                    r.Detail = "Aucun éditeur ne se porte garant de ce fichier. Ce n'est pas une preuve de malveillance.";
                    break;
                case "HashMismatch":
                    r.Status = "Signature cassée";
                    r.Level = HintLevel.Bad;
                    r.Detail = "Le contenu a changé après la signature.";
                    break;
                case "NotTrusted":
                    r.Status = "Signataire non reconnu";
                    r.Level = HintLevel.Bad;
                    break;
                case "NotSupportedFileFormat":
                    r.Status = "Sans objet";
                    r.Applicable = false;
                    r.Detail = "Ce format ne porte pas de signature Authenticode.";
                    break;
                default:
                    r.Status = "Signature invalide (" + st + ")";
                    r.Level = HintLevel.Bad;
                    break;
            }
            r.Subject = CertName(x.S("Subject"));
            r.Issuer = CertName(x.S("Issuer"));
            if (x.S("From").Length > 0)
            {
                r.Validity = x.S("From") + " au " + x.S("To");
            }
            r.TimeStamper = CertName(x.S("Ts"));
            r.Kind = x.S("Type") == "Catalog" ? "Catalogue système" : x.S("Type") == "Authenticode" ? "Intégrée" : x.S("Type");
            if (x.B("Os"))
            {
                r.Kind += ", binaire de l'OS";
            }
            if (pe != null && pe.SecuritySize > 0)
            {
                r.SignedAt = ReadSigningTime(path, pe);
            }
            return r;
        }

        private static string CertName(string dn)
        {
            if (string.IsNullOrEmpty(dn))
            {
                return null;
            }
            var m = Regex.Match(dn, @"CN=(""[^""]+""|[^,]+)");
            return m.Success ? m.Groups[1].Value.Trim('"') : dn;
        }

        // Pas de System.Security dans le projet : on cherche l'horodatage directement dans le DER du bloc PKCS#7.
        private static string ReadSigningTime(string path, PeReport pe)
        {
            try
            {
                if (pe.SecuritySize > 8 * 1024 * 1024)
                {
                    return null;
                }
                byte[] b;
                using (var fs = OpenShared(path))
                {
                    if (pe.SecurityOffset + pe.SecuritySize > fs.Length)
                    {
                        return null;
                    }
                    fs.Position = pe.SecurityOffset;
                    b = new byte[pe.SecuritySize];
                    if (fs.Read(b, 0, b.Length) != b.Length)
                    {
                        return null;
                    }
                }
                byte[] tstOid = { 0x2B, 0x06, 0x01, 0x04, 0x01, 0x82, 0x37, 0x03, 0x03, 0x01 };
                byte[] counterOid = { 0x2A, 0x86, 0x48, 0x86, 0xF7, 0x0D, 0x01, 0x09, 0x06 };
                byte[] timeOid = { 0x2A, 0x86, 0x48, 0x86, 0xF7, 0x0D, 0x01, 0x09, 0x05 };

                var p = Find(b, tstOid, 0);
                if (p >= 0)
                {
                    for (var i = p; i < b.Length - 17; i++)
                    {
                        if (b[i] == 0x18 && b[i + 1] == 0x0F && b[i + 16] == (byte)'Z' && Digits(b, i + 2, 14))
                        {
                            return ParseAsn(Encoding.ASCII.GetString(b, i + 2, 15), "yyyyMMddHHmmss'Z'");
                        }
                    }
                }

                p = Find(b, counterOid, 0);
                if (p >= 0)
                {
                    p = Find(b, timeOid, p);
                    if (p >= 0)
                    {
                        for (var i = p; i < Math.Min(b.Length - 15, p + 40); i++)
                        {
                            if (b[i] == 0x17 && b[i + 1] == 0x0D && Digits(b, i + 2, 12))
                            {
                                return ParseAsn(Encoding.ASCII.GetString(b, i + 2, 13), "yyMMddHHmmss'Z'");
                            }
                        }
                    }
                }
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { }
            return null;
        }

        private static int Find(byte[] h, byte[] n, int from)
        {
            for (var i = from; i <= h.Length - n.Length; i++)
            {
                var j = 0;
                while (j < n.Length && h[i + j] == n[j])
                {
                    j++;
                }
                if (j == n.Length)
                {
                    return i;
                }
            }
            return -1;
        }

        private static bool Digits(byte[] b, int off, int n)
        {
            for (var i = 0; i < n; i++)
            {
                if (b[off + i] < '0' || b[off + i] > '9')
                {
                    return false;
                }
            }
            return true;
        }

        private static string ParseAsn(string s, string fmt)
            => DateTime.TryParseExact(s, fmt, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var d) ? d.ToLocalTime().ToString("d MMM yyyy HH:mm") : null;

        // ---------- Flux NTFS ----------

        public static List<StreamEntry> ListStreams(string path)
        {
            var l = new List<StreamEntry>();
            var h = FindFirstStreamW(DiskScanner.Long(path), 0, out var d, 0);
            if (h == new IntPtr(-1))
            {
                return l;
            }
            try
            {
                do
                {
                    var n = d.Name ?? "";
                    if (n == "::$DATA")
                    {
                        continue;
                    }
                    if (n.EndsWith(":$DATA", StringComparison.Ordinal))
                    {
                        n = n.Substring(1, n.Length - 7);
                    }
                    l.Add(new StreamEntry { Name = n, Size = d.Size });
                }
                while (FindNextStreamW(h, out d));
            }
            finally
            {
                FindClose(h);
            }
            return l;
        }

        public static ZoneReport ReadZone(string path)
        {
            const uint GENERIC_READ = 0x80000000;
            using var h = CreateFileW(DiskScanner.Long(path) + ":Zone.Identifier", GENERIC_READ, 7, IntPtr.Zero, 3, 0, IntPtr.Zero);
            if (h.IsInvalid)
            {
                return null;
            }
            using var fs = new FileStream(h, FileAccess.Read);
            var b = new byte[64 * 1024];
            var n = fs.Read(b, 0, b.Length);
            var text = Encoding.UTF8.GetString(b, 0, n);
            var r = new ZoneReport();
            foreach (var raw in text.Split('\n'))
            {
                var line = raw.Trim();
                var eq = line.IndexOf('=');
                if (eq < 0)
                {
                    continue;
                }
                var k = line.Substring(0, eq);
                var v = line.Substring(eq + 1);
                if (k.Equals("ZoneId", StringComparison.OrdinalIgnoreCase))
                {
                    int.TryParse(v, out r.ZoneId);
                }
                else if (k.Equals("HostUrl", StringComparison.OrdinalIgnoreCase))
                {
                    r.HostUrl = v;
                }
                else if (k.Equals("ReferrerUrl", StringComparison.OrdinalIgnoreCase))
                {
                    r.ReferrerUrl = v;
                }
            }
            r.ZoneName = ZoneLabel(r.ZoneId);
            return r;
        }

        private static string ZoneLabel(int z)
        {
            switch (z)
            {
                case 0: return "Ordinateur local";
                case 1: return "Intranet";
                case 2: return "Sites de confiance";
                case 3: return "Internet";
                case 4: return "Sites restreints";
                default: return "Inconnue";
            }
        }

        // ---------- Restart Manager ----------

        public static List<LockEntry> WhoLocks(string path, bool includeSelf = false)
        {
            var l = new List<LockEntry>();
            var self = Process.GetCurrentProcess().Id;
            var key = new StringBuilder(34);
            if (RmStartSession(out var session, 0, key) != 0)
            {
                return l;
            }
            try
            {
                if (RmRegisterResources(session, 1, new[] { path }, 0, IntPtr.Zero, 0, null) != 0)
                {
                    return l;
                }
                uint count = 8;
                for (var attempt = 0; attempt < 3; attempt++)
                {
                    var info = new RmProcessInfo[count];
                    var n = count;
                    var r = RmGetList(session, out var needed, ref n, info, out _);
                    if (r == 234)
                    {
                        count = needed + 4;
                        continue;
                    }
                    if (r != 0)
                    {
                        return l;
                    }
                    // Vigie lit le fichier pendant l'autopsie : se dénoncer soi-même n'apprendrait rien.
                    for (var i = 0; i < n; i++)
                    {
                        if (includeSelf || info[i].Process.Pid != self)
                        {
                            l.Add(new LockEntry { Name = info[i].AppName, Pid = info[i].Process.Pid, Service = info[i].ServiceName });
                        }
                    }
                    break;
                }
            }
            finally
            {
                RmEndSession(session);
            }
            return l;
        }

        // ---------- Passe d'octets ----------

        /// <summary>
        /// Une seule lecture du fichier alimente empreintes, entropie, histogramme et chaînes : sur plusieurs Go
        /// c'est la seule façon de rester raisonnable. L'état partiel se lit dans <paramref name="s"/> pendant le calcul.
        /// </summary>
        public static Task RunPass(string path, BytePass s, CancellationToken ct) => Task.Run(() =>
        {
            using var fs = OpenShared(path, 1, FileOptions.SequentialScan);
            var size = fs.Length;
            s.Total = size;
            s.StringsLimit = StringsLimit;
            var blocks = (int)Math.Max(1, Math.Min(1024, (size + 255) / 256));
            s.BlockSize = Math.Max(1, (size + blocks - 1) / blocks);
            blocks = (int)Math.Max(1, (size + s.BlockSize - 1) / s.BlockSize);
            s.Entropy = new float[blocks];

            using HashAlgorithm md5 = new MD5Cng(), sha1 = new SHA1Cng(), sha256 = new SHA256Cng();
            var buf = new byte[2 * 1024 * 1024];
            var counts = new int[256];
            var inBlock = 0L;
            var sc = new StringScan(s);

            while (true)
            {
                ct.ThrowIfCancellationRequested();
                var n = fs.Read(buf, 0, buf.Length);
                if (n <= 0)
                {
                    break;
                }
                Parallel.Invoke(
                    () => md5.TransformBlock(buf, 0, n, null, 0),
                    () => sha1.TransformBlock(buf, 0, n, null, 0),
                    () => sha256.TransformBlock(buf, 0, n, null, 0),
                    () => Count(buf, n, s, counts, ref inBlock),
                    () =>
                    {
                        if (s.BytesDone < StringsLimit)
                        {
                            sc.Feed(buf, n);
                        }
                    });
                s.BytesDone += n;
            }
            if (inBlock > 0)
            {
                Flush(s, counts, inBlock);
            }
            sc.End();
            if (size > StringsLimit)
            {
                s.StringsCapped = true;
            }

            var empty = new byte[0];
            md5.TransformFinalBlock(empty, 0, 0);
            sha1.TransformFinalBlock(empty, 0, 0);
            sha256.TransformFinalBlock(empty, 0, 0);
            s.Md5 = Hex(md5.Hash);
            s.Sha1 = Hex(sha1.Hash);
            s.Sha256 = Hex(sha256.Hash);
        }, ct);

        private static unsafe void Count(byte[] buf, int n, BytePass s, int[] counts, ref long inBlock)
        {
            fixed (byte* b = buf)
            {
                fixed (int* c = counts)
                {
                    var i = 0;
                    while (i < n)
                    {
                        var take = (int)Math.Min(n - i, s.BlockSize - inBlock);
                        var end = i + take;
                        for (; i < end; i++)
                        {
                            c[b[i]]++;
                        }
                        inBlock += take;
                        if (inBlock == s.BlockSize)
                        {
                            Flush(s, counts, inBlock);
                            inBlock = 0;
                        }
                    }
                }
            }
        }

        private static void Flush(BytePass s, int[] counts, long total)
        {
            double e = 0;
            for (var i = 0; i < 256; i++)
            {
                var c = counts[i];
                if (c == 0)
                {
                    continue;
                }
                s.Histogram[i] += c;
                var p = (double)c / total;
                e -= p * Math.Log(p, 2);
                counts[i] = 0;
            }
            if (s.BlocksDone < s.Entropy.Length)
            {
                s.Entropy[s.BlocksDone++] = (float)e;
            }
        }

        public static string Hex(byte[] b)
        {
            var sb = new StringBuilder(b.Length * 2);
            foreach (var x in b)
            {
                sb.Append(x.ToString("x2"));
            }
            return sb.ToString();
        }

        private sealed class StringScan
        {
            private readonly BytePass _s;
            private readonly StringBuilder _a = new StringBuilder();
            private readonly StringBuilder[] _w = { new StringBuilder(), new StringBuilder() };
            private readonly HashSet<string> _seen = new HashSet<string>();
            private long _pos;
            private byte _prev;

            public StringScan(BytePass s) { _s = s; }

            public void Feed(byte[] buf, int n)
            {
                for (var i = 0; i < n; i++, _pos++)
                {
                    var b = buf[i];
                    if ((b >= 0x20 && b < 0x7F) || b == 9)
                    {
                        if (_a.Length < MaxStringLen)
                        {
                            _a.Append((char)b);
                        }
                    }
                    else if (_a.Length > 0)
                    {
                        Emit(_a);
                    }

                    // Deux alignements possibles pour l'UTF-16 petit-boutiste : on suit les deux.
                    if (_pos > 0)
                    {
                        var align = (int)((_pos - 1) & 1);
                        var sb = _w[align];
                        if (b == 0 && ((_prev >= 0x20 && _prev < 0x7F) || _prev >= 0xA0))
                        {
                            if (sb.Length < MaxStringLen)
                            {
                                sb.Append((char)_prev);
                            }
                        }
                        else if (sb.Length > 0)
                        {
                            Emit(sb);
                        }
                    }
                    _prev = b;
                }
            }

            public void End()
            {
                Emit(_a);
                Emit(_w[0]);
                Emit(_w[1]);
            }

            private void Emit(StringBuilder sb)
            {
                if (sb.Length < MinString)
                {
                    sb.Clear();
                    return;
                }
                var t = sb.ToString();
                sb.Clear();
                _s.StringCount++;
                lock (_s.Strings)
                {
                    if (t.IndexOf("://", StringComparison.Ordinal) > 0)
                    {
                        Ioc(UrlRx, t, _s.Urls);
                    }
                    if (t.IndexOf('\\') >= 0)
                    {
                        Ioc(PathRx, t, _s.Paths);
                    }
                    if (t.IndexOf('.') > 0)
                    {
                        Ioc(IpRx, t, _s.Ips);
                    }
                    if (_s.Strings.Count < MaxStrings && _seen.Add(t))
                    {
                        _s.Strings.Add(t);
                    }
                }
            }

            private void Ioc(Regex rx, string t, List<string> dest)
            {
                if (dest.Count >= MaxIoc)
                {
                    return;
                }
                foreach (Match m in rx.Matches(t))
                {
                    var v = m.Value.TrimEnd('.', ',', ')', ';');
                    if (rx == IpRx && (v.StartsWith("0.", StringComparison.Ordinal) || v.StartsWith("255.", StringComparison.Ordinal)))
                    {
                        continue;
                    }
                    if (_seen.Add("\u0001" + v))
                    {
                        dest.Add(v);
                    }
                    if (dest.Count >= MaxIoc)
                    {
                        return;
                    }
                }
            }
        }

        // ---------- Doublons ----------

        public sealed class DupProgress
        {
            public int Pass;
            public string Text;
            public double Ratio;
        }

        public sealed class DupFile
        {
            public string Path;
            public DateTime Modified;
            public long Size;
        }

        public sealed class DupGroup
        {
            public string Hash;
            public long Size;
            public List<DupFile> Files = new List<DupFile>();
            public long Recoverable => Size * (Files.Count - 1);
        }

        public sealed class DupResult
        {
            public List<DupGroup> Groups = new List<DupGroup>();
            public long Scanned, Denied, Unreadable, HardLinks;
            public bool Canceled;
        }

        public static Task<DupResult> FindDuplicates(string root, bool includeSystem, long minSize, Action<DupProgress> progress, CancellationToken ct) => Task.Run(() =>
        {
            var res = new DupResult();
            var win = Environment.GetFolderPath(Environment.SpecialFolder.Windows).TrimEnd('\\') + "\\";
            var bySize = new Dictionary<long, List<FoundFile>>();
            var last = Stopwatch.StartNew();

            // Passe 1 : la taille. Élimine l'essentiel sans ouvrir un fichier.
            DiskScanner.Walk(root,
                d => !includeSystem && (d + "\\").StartsWith(win, StringComparison.OrdinalIgnoreCase),
                f =>
                {
                    res.Scanned++;
                    if (last.ElapsedMilliseconds > 200)
                    {
                        last.Restart();
                        progress?.Invoke(new DupProgress { Pass = 1, Ratio = -1, Text = res.Scanned.ToString("N0") + " fichiers listés" });
                    }
                    if (f.Size < minSize)
                    {
                        return;
                    }
                    if (!includeSystem && (f.Attr & FileAttributes.System) != 0)
                    {
                        return;
                    }
                    if (!bySize.TryGetValue(f.Size, out var l))
                    {
                        bySize[f.Size] = l = new List<FoundFile>();
                    }
                    l.Add(f);
                },
                d => res.Denied++, ct);
            if (ct.IsCancellationRequested)
            {
                res.Canceled = true;
                return res;
            }

            var sameSize = bySize.Values.Where(l => l.Count > 1).ToList();
            bySize = null;

            // Passe 2 : 64 Ko de tête. Évite de lire intégralement des fichiers de même taille par hasard.
            var total2 = sameSize.Sum(l => l.Count);
            var done2 = 0;
            var candidates = new ConcurrentBag<List<FoundFile>>();
            Parallel.ForEach(sameSize, new ParallelOptions { MaxDegreeOfParallelism = 2, CancellationToken = CancellationToken.None }, (l, st) =>
            {
                if (ct.IsCancellationRequested)
                {
                    st.Stop();
                    return;
                }
                var map = new Dictionary<string, List<FoundFile>>();
                using var sha = new SHA256Cng();
                var buf = new byte[64 * 1024];
                foreach (var f in l)
                {
                    if (ct.IsCancellationRequested)
                    {
                        break;
                    }
                    var k = HeadHash(f.Path, sha, buf);
                    var d = Interlocked.Increment(ref done2);
                    if (k == null)
                    {
                        Interlocked.Increment(ref res.Unreadable);
                        continue;
                    }
                    if (!map.TryGetValue(k, out var g))
                    {
                        map[k] = g = new List<FoundFile>();
                    }
                    g.Add(f);
                    if (d % 64 == 0)
                    {
                        progress?.Invoke(new DupProgress { Pass = 2, Ratio = (double)d / Math.Max(1, total2), Text = d + " / " + total2 + " en-têtes comparés" });
                    }
                }
                foreach (var g in map.Values)
                {
                    if (g.Count > 1)
                    {
                        candidates.Add(g);
                    }
                }
            });
            if (ct.IsCancellationRequested)
            {
                res.Canceled = true;
                return res;
            }

            // Passe 3 : SHA-256 complet. Seule preuve d'identité.
            var cand = candidates.ToList();
            var totalBytes = cand.Sum(l => l.Sum(f => f.Size));
            var doneBytes = 0L;
            var groups = new ConcurrentBag<DupGroup>();
            Parallel.ForEach(cand.OrderByDescending(l => l[0].Size), new ParallelOptions { MaxDegreeOfParallelism = 2 }, (l, st) =>
            {
                if (ct.IsCancellationRequested)
                {
                    st.Stop();
                    return;
                }
                var size = l[0].Size;
                var map = new Dictionary<string, DupGroup>();
                var ids = new HashSet<string>();
                using var sha = new SHA256Cng();
                var buf = new byte[1024 * 1024];
                foreach (var f in l)
                {
                    if (ct.IsCancellationRequested)
                    {
                        return;
                    }
                    try
                    {
                        // Deux liens durs vers le même contenu : les supprimer ne libère rien.
                        var id = FileId(f.Path);
                        if (id != null && !ids.Add(id))
                        {
                            Interlocked.Increment(ref res.HardLinks);
                            continue;
                        }
                        var h = FullHash(f.Path, sha, buf, ct);
                        var d = Interlocked.Add(ref doneBytes, f.Size);
                        progress?.Invoke(new DupProgress { Pass = 3, Ratio = (double)d / Math.Max(1, totalBytes), Text = Fmt.Size(d) + " / " + Fmt.Size(totalBytes) + " hachés" });
                        if (h == null)
                        {
                            continue;
                        }
                        if (!map.TryGetValue(h, out var g))
                        {
                            map[h] = g = new DupGroup { Hash = h, Size = size };
                        }
                        g.Files.Add(new DupFile { Path = f.Path, Modified = f.Modified.ToLocalTime(), Size = size });
                    }
                    catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                    {
                        Interlocked.Increment(ref res.Unreadable);
                    }
                }
                foreach (var g in map.Values)
                {
                    if (g.Files.Count > 1)
                    {
                        groups.Add(g);
                    }
                }
            });
            res.Canceled = ct.IsCancellationRequested;
            res.Groups = groups.OrderByDescending(g => g.Recoverable).ToList();
            return res;
        }, CancellationToken.None);

        private static string HeadHash(string path, HashAlgorithm sha, byte[] buf)
        {
            try
            {
                using var fs = OpenShared(path, 1);
                var read = 0;
                while (read < buf.Length)
                {
                    var n = fs.Read(buf, read, buf.Length - read);
                    if (n <= 0)
                    {
                        break;
                    }
                    read += n;
                }
                return Convert.ToBase64String(sha.ComputeHash(buf, 0, read));
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                return null;
            }
        }

        private static string FullHash(string path, HashAlgorithm sha, byte[] buf, CancellationToken ct)
        {
            using var fs = OpenShared(path, 1, FileOptions.SequentialScan);
            sha.Initialize();
            while (true)
            {
                if (ct.IsCancellationRequested)
                {
                    return null;
                }
                var n = fs.Read(buf, 0, buf.Length);
                if (n <= 0)
                {
                    break;
                }
                sha.TransformBlock(buf, 0, n, null, 0);
            }
            sha.TransformFinalBlock(new byte[0], 0, 0);
            return Hex(sha.Hash);
        }

        private static string FileId(string path)
        {
            using var fs = OpenShared(path, 1);
            if (!GetFileInformationByHandle(fs.SafeFileHandle, out var i))
            {
                return null;
            }
            return i.VolumeSerial + ":" + i.IndexHigh + ":" + i.IndexLow;
        }

        // ---------- P/Invoke ----------

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct StreamData
        {
            public long Size;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 296)] public string Name;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
        private static extern IntPtr FindFirstStreamW(string name, int level, out StreamData data, int flags);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool FindNextStreamW(IntPtr h, out StreamData data);

        [DllImport("kernel32.dll", ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool FindClose(IntPtr h);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
        private static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr sa, uint disp, uint flags, IntPtr template);

        [StructLayout(LayoutKind.Sequential)]
        private struct FileInfoNative
        {
            public uint Attr, C1, C2, A1, A2, W1, W2, VolumeSerial, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
        }

        [DllImport("kernel32.dll", SetLastError = true, ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetFileInformationByHandle(SafeFileHandle h, out FileInfoNative info);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode, Pack = 4)]
        private struct RmProcessInfo
        {
            public RmUniqueProcessPacked Process;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string AppName;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string ServiceName;
            public int AppType;
            public uint AppStatus;
            public uint SessionId;
            public int Restartable;
        }

        [StructLayout(LayoutKind.Sequential, Pack = 4)]
        private struct RmUniqueProcessPacked
        {
            public int Pid;
            public uint StartLow, StartHigh;
        }

        [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
        private static extern int RmStartSession(out uint session, int flags, StringBuilder key);

        [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
        private static extern int RmRegisterResources(uint session, uint nFiles, string[] files, uint nApps, IntPtr apps, uint nServices, string[] services);

        [DllImport("rstrtmgr.dll")]
        private static extern int RmGetList(uint session, out uint needed, ref uint count, [In, Out] RmProcessInfo[] info, out uint reasons);

        [DllImport("rstrtmgr.dll")]
        private static extern int RmEndSession(uint session);
    }

    /// <summary>Dialogue natif de choix de dossier (IFileOpenDialog) : WPF n'en propose pas et WinForms n'est pas référencé.</summary>
    public static class FolderPicker
    {
        private const uint FOS_PICKFOLDERS = 0x20, FOS_FORCEFILESYSTEM = 0x40, FOS_NOCHANGEDIR = 0x8;
        private const uint SIGDN_FILESYSPATH = 0x80058000;
        private const int CANCELLED = unchecked((int)0x800704C7);

        /// <summary>Null si annulé. À appeler depuis le fil UI (STA).</summary>
        public static string Pick(string title, IntPtr owner, string startFolder = null)
        {
            var dlg = (IFileOpenDialog)new FileOpenDialogRcw();
            try
            {
                dlg.GetOptions(out var o);
                dlg.SetOptions(o | FOS_PICKFOLDERS | FOS_FORCEFILESYSTEM | FOS_NOCHANGEDIR);
                if (!string.IsNullOrEmpty(title))
                {
                    dlg.SetTitle(title);
                }
                if (!string.IsNullOrEmpty(startFolder) && Directory.Exists(startFolder)
                    && SHCreateItemFromParsingName(startFolder, IntPtr.Zero, typeof(IShellItem).GUID, out var start) == 0)
                {
                    dlg.SetFolder(start);
                    Marshal.ReleaseComObject(start);
                }
                var hr = dlg.Show(owner);
                if (hr == CANCELLED || hr != 0)
                {
                    return null;
                }
                dlg.GetResult(out var item);
                item.GetDisplayName(SIGDN_FILESYSPATH, out var p);
                var s = Marshal.PtrToStringUni(p);
                Marshal.FreeCoTaskMem(p);
                Marshal.ReleaseComObject(item);
                return s;
            }
            finally
            {
                Marshal.ReleaseComObject(dlg);
            }
        }

        [ComImport, Guid("DC1C5A9C-E88A-4dde-A5A1-60F82A20AEF7")]
        private class FileOpenDialogRcw { }

        [ComImport, Guid("43826d1e-e718-42ee-bc55-a1e261c37bfe"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IShellItem
        {
            void BindToHandler(IntPtr pbc, ref Guid bhid, ref Guid riid, out IntPtr ppv);
            void GetParent(out IShellItem ppsi);
            void GetDisplayName(uint sigdn, out IntPtr name);
            void GetAttributes(uint mask, out uint attrs);
            void Compare(IShellItem psi, uint hint, out int order);
        }

        [ComImport, Guid("d57c7288-d4ad-4768-be02-9d969532d960"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IFileOpenDialog
        {
            [PreserveSig] int Show(IntPtr parent);
            void SetFileTypes(uint count, IntPtr filters);
            void SetFileTypeIndex(uint index);
            void GetFileTypeIndex(out uint index);
            void Advise(IntPtr events, out uint cookie);
            void Unadvise(uint cookie);
            void SetOptions(uint options);
            void GetOptions(out uint options);
            void SetDefaultFolder(IShellItem item);
            void SetFolder(IShellItem item);
            void GetFolder(out IShellItem item);
            void GetCurrentSelection(out IShellItem item);
            void SetFileName([MarshalAs(UnmanagedType.LPWStr)] string name);
            void GetFileName([MarshalAs(UnmanagedType.LPWStr)] out string name);
            void SetTitle([MarshalAs(UnmanagedType.LPWStr)] string title);
            void SetOkButtonLabel([MarshalAs(UnmanagedType.LPWStr)] string text);
            void SetFileNameLabel([MarshalAs(UnmanagedType.LPWStr)] string label);
            void GetResult(out IShellItem item);
            void AddPlace(IShellItem item, int place);
            void SetDefaultExtension([MarshalAs(UnmanagedType.LPWStr)] string ext);
            void Close(int hr);
            void SetClientGuid(ref Guid guid);
            void ClearClientData();
            void SetFilter(IntPtr filter);
            void GetResults(out IntPtr items);
            void GetSelectedItems(out IntPtr items);
        }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern int SHCreateItemFromParsingName(string path, IntPtr pbc, [MarshalAs(UnmanagedType.LPStruct)] Guid riid, out IShellItem item);
    }
}

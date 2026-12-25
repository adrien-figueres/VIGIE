using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;

namespace Vigie.Core
{
    public enum DmOp
    {
        Initialize, ConvertStyle, ClearDisk, SetOnline, SetOffline, SetReadOnly, ClearReadOnly,
        NewPartition, Format, Label, ChangeLetter, RemoveLetter, Extend, Shrink, DeletePartition, SetActive,
        Check, Optimize, Open
    }

    public sealed class DmPart
    {
        public int Number;
        public string Letter = "";
        public long Offset, Size, Free;
        public string Type = "", GptType = "", MbrType = "", Fs = "", Label = "", Health = "", BitLocker = "";
        public bool Active, IsSystem, IsBoot, Hidden, HasPagefile, HasVigie;
        public long Unit;

        public bool Locked => BitLocker.StartsWith("Locked", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Tronçon de la barre d'un disque : une partition, ou un espace non alloué.</summary>
    public sealed class DmSlot
    {
        public DmDisk Disk;
        public DmPart Part;
        public long Offset, Size;
        public bool IsFree => Part == null;
    }

    public sealed class DmDisk
    {
        public int Number;
        public string Model = "", Serial = "", UniqueId = "", Style = "", Bus = "", Health = "", Status = "";
        public long Size;
        public bool Offline, ReadOnly, IsSystem, IsBoot, HasPagefile, HasVigie;
        public List<DmPart> Parts = new List<DmPart>();
        public List<DmSlot> Slots = new List<DmSlot>();

        public bool Raw => Style.Equals("RAW", StringComparison.OrdinalIgnoreCase);
        public bool Mbr => Style.Equals("MBR", StringComparison.OrdinalIgnoreCase);
    }

    public sealed class DmVerdict
    {
        public bool Allowed;
        public string Reason, Warning;
        public static DmVerdict Yes(string warning = null) => new DmVerdict { Allowed = true, Warning = warning };
        public static DmVerdict No(string reason) => new DmVerdict { Reason = reason };
    }

    /// <summary>
    /// Règles de refus, sans aucune entrée-sortie pour pouvoir les éprouver sur données simulées.
    /// Dans le doute, on refuse : une opération refusée à tort se contourne, un disque effacé non.
    /// </summary>
    public static class DiskPolicy
    {
        private const string Efi = "c12a7328-f81f-11d2-ba4b-00a0c93ec93b", Msr = "e3c9e316-0b5c-4db8-817d-f92df00215ae",
            Recovery = "de94bba4-06d1-4d40-a16a-bfd50179d6ac";

        public static bool IsDestructive(DmOp op) =>
            op == DmOp.Initialize || op == DmOp.ConvertStyle || op == DmOp.ClearDisk || op == DmOp.Format || op == DmOp.DeletePartition;

        /// <summary>Raison de protection du disque entier, ou null.</summary>
        public static string DiskProtection(DmDisk d)
        {
            if (d.IsSystem)
            {
                return "c'est le disque système";
            }
            if (d.IsBoot)
            {
                return "c'est le disque de démarrage";
            }
            if (d.HasPagefile)
            {
                return "il porte le fichier d'échange";
            }
            if (d.HasVigie)
            {
                return "Vigie s'exécute depuis ce disque";
            }
            if (d.Parts.Any(p => p.IsSystem || p.IsBoot))
            {
                return "il porte une partition de démarrage";
            }
            if (d.Parts.Any(IsEfi))
            {
                return "il porte une partition EFI";
            }
            return null;
        }

        public static bool IsEfi(DmPart p) => p.Type.Equals("System", StringComparison.OrdinalIgnoreCase) || Guid(p, Efi);
        public static bool IsMsr(DmPart p) => p.Type.Equals("Reserved", StringComparison.OrdinalIgnoreCase) || Guid(p, Msr);
        public static bool IsRecovery(DmPart p) => p.Type.Equals("Recovery", StringComparison.OrdinalIgnoreCase) || Guid(p, Recovery);
        private static bool Guid(DmPart p, string g) => p.GptType.IndexOf(g, StringComparison.OrdinalIgnoreCase) >= 0;

        /// <summary>Partition réservée à Windows : on n'y touche sous aucune forme.</summary>
        public static string Reserved(DmPart p)
        {
            if (IsEfi(p))
            {
                return "c'est la partition EFI, sans elle la machine ne démarre plus";
            }
            if (IsMsr(p))
            {
                return "c'est la partition réservée Microsoft (MSR)";
            }
            if (IsRecovery(p))
            {
                return "c'est la partition de récupération de Windows";
            }
            return null;
        }

        /// <summary>Raison d'interdire toute opération destructrice sur cette partition, ou null.</summary>
        public static string PartProtection(DmPart p)
        {
            var r = Reserved(p);
            if (r != null)
            {
                return r;
            }
            if (p.IsSystem)
            {
                return "c'est la partition système";
            }
            if (p.IsBoot)
            {
                return "c'est la partition de démarrage";
            }
            if (p.Hidden)
            {
                return "partition masquée, sans doute de constructeur ou de récupération";
            }
            return null;
        }

        public static DmVerdict Check(DmOp op, DmDisk d, DmPart p, bool admin)
        {
            if (op == DmOp.Open)
            {
                return p != null && p.Letter.Length == 1 && !p.Locked ? DmVerdict.Yes() : DmVerdict.No(p != null && p.Locked ? "Volume BitLocker verrouillé." : "Ce volume n'a pas de lettre.");
            }
            if (!admin)
            {
                return DmVerdict.No("Exige les droits administrateur : relancez Vigie avec Élever.");
            }
            if (d == null)
            {
                return DmVerdict.No("Disque introuvable.");
            }

            var diskGuard = DiskProtection(d);
            var partGuard = p == null ? null : PartProtection(p);

            if (IsDestructive(op))
            {
                if (diskGuard != null)
                {
                    return DmVerdict.No("Refusé : " + diskGuard + ".");
                }
                if (partGuard != null)
                {
                    return DmVerdict.No("Refusé : " + partGuard + ".");
                }
                if (string.IsNullOrWhiteSpace(d.UniqueId) && string.IsNullOrWhiteSpace(d.Serial))
                {
                    return DmVerdict.No("Refusé : ce disque ne présente aucun identifiant fiable, impossible de garantir la cible.");
                }
                if (p != null && p.Locked)
                {
                    return DmVerdict.No("Refusé : volume BitLocker verrouillé, déverrouillez-le d'abord pour savoir ce qu'il contient.");
                }
            }

            if (d.Offline && op != DmOp.SetOnline)
            {
                return DmVerdict.No("Disque hors ligne : passez-le d'abord En ligne.");
            }
            if (d.ReadOnly && op != DmOp.ClearReadOnly && op != DmOp.SetOffline)
            {
                return DmVerdict.No("Disque en lecture seule : retirez d'abord cet attribut.");
            }

            switch (op)
            {
                case DmOp.Initialize:
                    return d.Raw ? DmVerdict.Yes() : DmVerdict.No("Ce disque est déjà initialisé (" + d.Style + ").");
                case DmOp.ConvertStyle:
                    if (d.Raw)
                    {
                        return DmVerdict.No("Disque non initialisé : utilisez Initialiser.");
                    }
                    return d.Parts.Count == 0 ? DmVerdict.Yes() : DmVerdict.No("Le disque doit être vide : il contient " + d.Parts.Count + " partition(s).");
                case DmOp.ClearDisk:
                    return d.Raw ? DmVerdict.No("Ce disque est déjà vierge.") : DmVerdict.Yes();
                case DmOp.SetOnline:
                    return d.Offline ? DmVerdict.Yes() : DmVerdict.No("Le disque est déjà en ligne.");
                case DmOp.SetOffline:
                case DmOp.SetReadOnly:
                    if (diskGuard != null)
                    {
                        return DmVerdict.No("Refusé : " + diskGuard + ".");
                    }
                    if (op == DmOp.SetReadOnly && d.ReadOnly)
                    {
                        return DmVerdict.No("Déjà en lecture seule.");
                    }
                    return DmVerdict.Yes();
                case DmOp.ClearReadOnly:
                    return d.ReadOnly ? DmVerdict.Yes() : DmVerdict.No("Le disque n'est pas en lecture seule.");
                case DmOp.NewPartition:
                    if (d.Raw)
                    {
                        return DmVerdict.No("Initialisez d'abord le disque.");
                    }
                    if (d.Mbr && d.Parts.Count >= 4)
                    {
                        return DmVerdict.No("Un disque MBR est limité à quatre partitions principales.");
                    }
                    return diskGuard != null ? DmVerdict.Yes("Attention : " + diskGuard + ".") : DmVerdict.Yes();
                case DmOp.Format:
                case DmOp.DeletePartition:
                    return p == null ? DmVerdict.No("Sélectionnez une partition.") : DmVerdict.Yes();
            }

            if (p == null)
            {
                return DmVerdict.No("Sélectionnez une partition.");
            }
            var reserved = Reserved(p);
            if (reserved != null)
            {
                return DmVerdict.No("Refusé : " + reserved + ".");
            }
            if (p.Locked)
            {
                return DmVerdict.No("Volume BitLocker verrouillé.");
            }

            switch (op)
            {
                case DmOp.Label:
                    return p.Fs.Length > 0 ? DmVerdict.Yes() : DmVerdict.No("Pas de système de fichiers à renommer.");
                case DmOp.ChangeLetter:
                case DmOp.RemoveLetter:
                    if (p.IsSystem || p.IsBoot)
                    {
                        return DmVerdict.No("Refusé : Windows dépend de la lettre de ce volume.");
                    }
                    if (p.HasPagefile)
                    {
                        return DmVerdict.No("Refusé : ce volume porte le fichier d'échange.");
                    }
                    if (p.HasVigie)
                    {
                        return DmVerdict.No("Refusé : Vigie s'exécute depuis ce volume.");
                    }
                    if (op == DmOp.RemoveLetter && p.Letter.Length == 0)
                    {
                        return DmVerdict.No("Ce volume n'a pas de lettre.");
                    }
                    return DmVerdict.Yes("Les raccourcis et programmes qui visent cette lettre ne la trouveront plus.");
                case DmOp.Extend:
                case DmOp.Shrink:
                    if (!p.Fs.Equals("NTFS", StringComparison.OrdinalIgnoreCase) && !(op == DmOp.Extend && p.Fs.Equals("ReFS", StringComparison.OrdinalIgnoreCase)))
                    {
                        return DmVerdict.No("Windows ne redimensionne pas ce système de fichiers (" + (p.Fs.Length > 0 ? p.Fs : "aucun") + ").");
                    }
                    return p.IsSystem || p.IsBoot || diskGuard != null
                        ? DmVerdict.Yes("Attention : " + (p.IsSystem || p.IsBoot ? "c'est le volume système" : diskGuard) + ". Sauvegardez avant de redimensionner.") : DmVerdict.Yes();
                case DmOp.SetActive:
                    if (!d.Mbr)
                    {
                        return DmVerdict.No("Réservé aux disques MBR.");
                    }
                    if (diskGuard != null)
                    {
                        return DmVerdict.No("Refusé : " + diskGuard + ", changer la partition active peut empêcher le démarrage.");
                    }
                    return p.Active ? DmVerdict.No("Cette partition est déjà active.") : DmVerdict.Yes();
                case DmOp.Check:
                case DmOp.Optimize:
                    return p.Letter.Length == 1 ? DmVerdict.Yes() : DmVerdict.No("Attribuez d'abord une lettre à ce volume.");
            }
            return DmVerdict.No("Opération inconnue.");
        }

        public static bool SameDisk(DmDisk a, DmDisk b)
        {
            if (a == null || b == null || a.Number != b.Number || a.Size != b.Size)
            {
                return false;
            }
            if (string.IsNullOrWhiteSpace(a.UniqueId) && string.IsNullOrWhiteSpace(a.Serial))
            {
                return false;
            }
            return string.Equals(a.UniqueId.Trim(), b.UniqueId.Trim(), StringComparison.OrdinalIgnoreCase)
                && string.Equals(a.Serial.Trim(), b.Serial.Trim(), StringComparison.OrdinalIgnoreCase);
        }

        public static bool SamePart(DmPart a, DmPart b) => a != null && b != null && a.Number == b.Number && a.Offset == b.Offset && a.Size == b.Size;

        private static bool NoId(DmDisk d) => string.IsNullOrWhiteSpace(d.UniqueId) && string.IsNullOrWhiteSpace(d.Serial);

        /// <summary>
        /// Rejoue le contrôle sur une lecture fraîche : les numéros de disque changent au branchement d'un périphérique.
        /// Sans identifiant, seule une opération non destructrice peut se contenter du modèle et de la taille.
        /// </summary>
        public static DmVerdict Revalidate(DmOp op, DmDisk seen, DmPart seenPart, IEnumerable<DmDisk> now, bool admin, out DmDisk disk, out DmPart part)
        {
            part = null;
            disk = now?.FirstOrDefault(x => x.Number == seen.Number);
            if (disk == null)
            {
                return DmVerdict.No("Le disque " + seen.Number + " n'est plus présent.");
            }
            var same = SameDisk(seen, disk) || (!IsDestructive(op) && NoId(seen) && NoId(disk) && seen.Size == disk.Size && seen.Model == disk.Model);
            if (!same)
            {
                return DmVerdict.No("Le disque " + seen.Number + " n'est plus le même : opération annulée, vérifiez la vue.");
            }
            if (seenPart != null)
            {
                part = disk.Parts.FirstOrDefault(x => SamePart(x, seenPart));
                if (part == null)
                {
                    return DmVerdict.No("La partition a changé depuis l'affichage : opération annulée.");
                }
            }
            return Check(op, disk, part, admin);
        }

        /// <summary>Vrai si le segment demandé tient encore entièrement dans un espace non alloué.</summary>
        public static bool FitsFree(DmDisk d, long offset, long size)
            => size > 0 && d.Slots.Any(s => s.IsFree && s.Offset <= offset && offset + size <= s.Offset + s.Size);

        /// <summary>Saisie de contrôle : la valeur attendue au caractère près, ni plus ni moins.</summary>
        public static bool TypedOk(string typed, string expected)
            => typed != null && !string.IsNullOrEmpty(expected) && string.Equals(typed, expected, StringComparison.Ordinal);
    }

    /// <summary>
    /// Construction des scripts. Aucune valeur n'entre sans validation : entiers, lettre A-Z, listes blanches,
    /// et chaînes passées par <see cref="Q"/>. Toute entrée invalide lève une exception plutôt que d'être nettoyée.
    /// </summary>
    public static class DiskScripts
    {
        public static readonly string[] Styles = { "GPT", "MBR" };
        public static readonly string[] FileSystems = { "NTFS", "exFAT", "FAT32", "ReFS" };
        public static readonly long[] Units = { 0, 512, 1024, 2048, 4096, 8192, 16384, 32768, 65536, 131072, 262144, 524288, 1048576, 2097152 };

        private static readonly Regex LabelRx = new Regex(@"^[\p{L}\p{N} _\-'’]{0,32}\z", RegexOptions.Compiled);

        private static int Int(int v) => v >= 0 && v < 100000 ? v : throw new ArgumentException("Numéro invalide.");
        private static long Bytes(long v) => v > 0 ? v : throw new ArgumentException("Taille invalide.");

        public static string Letter(string l)
        {
            if (l == null || !Regex.IsMatch(l, @"^[A-Z]\z"))
            {
                throw new ArgumentException("Lettre invalide.");
            }
            return l;
        }

        private static string In(string v, string[] list)
            => list.FirstOrDefault(x => x == v) ?? throw new ArgumentException("Valeur hors liste : " + v);

        /// <summary>Chaîne PowerShell entre apostrophes. Doubler aussi les apostrophes typographiques : PowerShell les prend pour des délimiteurs.</summary>
        public static string Q(string s)
        {
            var sb = new System.Text.StringBuilder("'");
            foreach (var c in s ?? "")
            {
                if (char.IsControl(c))
                {
                    throw new ArgumentException("Caractère de contrôle refusé.");
                }
                if (c == '\'' || c == '‘' || c == '’' || c == '‚' || c == '‛')
                {
                    sb.Append(c);
                }
                sb.Append(c);
            }
            return sb.Append('\'').ToString();
        }

        public static string LabelOf(string label, string fs)
        {
            label = label ?? "";
            if (!LabelRx.IsMatch(label))
            {
                throw new ArgumentException("Nom de volume : lettres, chiffres, espace, tiret et souligné seulement.");
            }
            var max = (fs ?? "").StartsWith("FAT", StringComparison.OrdinalIgnoreCase) ? 11 : string.Equals(fs, "exFAT", StringComparison.OrdinalIgnoreCase) ? 15 : 32;
            if (label.Length > max)
            {
                throw new ArgumentException("Nom de volume limité à " + max + " caractères en " + fs + ".");
            }
            return label;
        }

        /// <summary>Limite de l'outil de formatage de Windows : au-delà, Format-Volume échoue en FAT32.</summary>
        public static string FsProblem(string fs, long size)
            => fs == "FAT32" && size > 32L * 1024 * 1024 * 1024 ? "Windows ne formate pas en FAT32 au-delà de 32 Go : choisissez exFAT ou NTFS." : null;

        // Exécuté par le script lui-même : c'est le contrôle le plus proche possible de l'action.
        private static string Guard(DmDisk d, bool refuseProtected)
        {
            var s = "$ErrorActionPreference='Stop'\n$d=Get-Disk -Number " + Int(d.Number) + "\n" +
                    "if((\"$($d.UniqueId)\").Trim() -ne " + Q(d.UniqueId.Trim()) + " -or (\"$($d.SerialNumber)\").Trim() -ne " + Q(d.Serial.Trim()) + " -or $d.Size -ne " + d.Size + "){throw 'Disque cible modifié : opération annulée.'}\n";
            if (refuseProtected)
            {
                s += "if($d.IsSystem -or $d.IsBoot){throw 'Disque système : opération refusée.'}\n";
            }
            return s;
        }

        public static string Initialize(DmDisk d, string style) => Guard(d, true) + "Initialize-Disk -Number " + d.Number + " -PartitionStyle " + In(style, Styles) + " -Confirm:$false\nGet-Disk -Number " + d.Number + " | Format-List Number,PartitionStyle,OperationalStatus";
        public static string ConvertStyle(DmDisk d, string style) => Guard(d, true) + "Set-Disk -Number " + d.Number + " -PartitionStyle " + In(style, Styles) + "\nGet-Disk -Number " + d.Number + " | Format-List Number,PartitionStyle";
        public static string Clear(DmDisk d) => Guard(d, true) + "Clear-Disk -Number " + d.Number + " -RemoveData -RemoveOEM -Confirm:$false\nGet-Disk -Number " + d.Number + " | Format-List Number,PartitionStyle";
        public static string Online(DmDisk d, bool on) => Guard(d, !on) + "Set-Disk -Number " + d.Number + " -IsOffline $" + (on ? "false" : "true");
        public static string ReadOnly(DmDisk d, bool on) => Guard(d, on) + "Set-Disk -Number " + d.Number + " -IsReadOnly $" + (on ? "true" : "false");

        private static string FormatArgs(string fs, string label, long unit, bool quick)
        {
            In(fs, FileSystems);
            if (!Units.Contains(unit))
            {
                throw new ArgumentException("Taille d'unité hors liste.");
            }
            return " -FileSystem " + fs + " -NewFileSystemLabel " + Q(LabelOf(label, fs)) + (unit > 0 ? " -AllocationUnitSize " + unit : "") + (quick ? "" : " -Full") + " -Confirm:$false -Force";
        }

        public static string NewPartition(DmDisk d, long offset, long size, string letter, string fs, string label, long unit, bool quick)
            => Guard(d, false) + "$p=New-Partition -DiskNumber " + d.Number + " -Offset " + Bytes(offset) + " -Size " + Bytes(size)
               + (string.IsNullOrEmpty(letter) ? "" : " -DriveLetter " + Letter(letter)) + "\n$p | Format-Volume" + FormatArgs(fs, label, unit, quick);

        private static string Part(DmDisk d, DmPart p) => "-DiskNumber " + Int(d.Number) + " -PartitionNumber " + Int(p.Number);

        // La partition aussi est recontrôlée : même numéro ne veut pas dire même emplacement.
        private static string PartGuard(DmDisk d, DmPart p)
            => "$p=Get-Partition " + Part(d, p) + "\nif($p.Offset -ne " + p.Offset + " -or $p.Size -ne " + p.Size + "){throw 'Partition cible modifiée : opération annulée.'}\n";

        public static string Format(DmDisk d, DmPart p, string fs, string label, long unit, bool quick)
            => Guard(d, true) + PartGuard(d, p) + "$p | Format-Volume" + FormatArgs(fs, label, unit, quick);
        public static string Delete(DmDisk d, DmPart p) => Guard(d, true) + PartGuard(d, p) + "Remove-Partition " + Part(d, p) + " -Confirm:$false";
        public static string Label(DmDisk d, DmPart p, string label)
            => Guard(d, false) + PartGuard(d, p) + "$p | Get-Volume | Set-Volume -NewFileSystemLabel " + Q(LabelOf(label, p.Fs));
        public static string ChangeLetter(DmDisk d, DmPart p, string letter)
            => Guard(d, false) + PartGuard(d, p) + "Set-Partition " + Part(d, p) + " -NewDriveLetter " + Letter(letter);
        public static string RemoveLetter(DmDisk d, DmPart p)
            => Guard(d, false) + PartGuard(d, p) + "Remove-PartitionAccessPath " + Part(d, p) + " -AccessPath " + Q(Letter(p.Letter) + ":\\");
        public static string Resize(DmDisk d, DmPart p, long size)
            => Guard(d, false) + PartGuard(d, p) + "Resize-Partition " + Part(d, p) + " -Size " + Bytes(size);
        public static string Active(DmDisk d, DmPart p) => Guard(d, true) + PartGuard(d, p) + "Set-Partition " + Part(d, p) + " -IsActive $true";
        public static string Check(DmPart p) => "Repair-Volume -DriveLetter " + Letter(p.Letter) + " -Scan";
        public static string Optimize(DmPart p) => "Optimize-Volume -DriveLetter " + Letter(p.Letter) + " -Verbose";
    }

    /// <summary>Lecture de l'état des disques. Uniquement des Get-* : rien ici ne modifie la machine.</summary>
    public static class DiskManager
    {
        private const long Align = 1024 * 1024;

        private const string ReadScript =
            "$bl=@{};try{Get-BitLockerVolume -ErrorAction Stop|ForEach-Object{$bl[[string]$_.MountPoint]=\"$($_.LockStatus)\"}}catch{};" +
            "$pf=@('?');try{$pf=@(Get-CimInstance Win32_PageFileUsage -ErrorAction Stop|ForEach-Object{([string]$_.Name).Substring(0,1).ToUpper()})}catch{};" +
            "$vol=@{};Get-Volume -ErrorAction SilentlyContinue|ForEach-Object{$vol[[string]$_.Path]=$_};$all=@(Get-Partition -ErrorAction SilentlyContinue);" +
            "Get-Disk | ForEach-Object { $d=$_;" +
            "$parts=@($all | Where-Object {$_.DiskNumber -eq $d.Number} | ForEach-Object { $p=$_;$v=$null;" +
            "foreach($a in @($p.AccessPaths)){if($a -and $vol.ContainsKey([string]$a)){$v=$vol[[string]$a]}};$l='';if($p.DriveLetter -and [int][char]$p.DriveLetter -ne 0){$l=[string]$p.DriveLetter};" +
            "[pscustomobject]@{N=$p.PartitionNumber;L=$l;Off=$p.Offset;Size=$p.Size;Type=\"$($p.Type)\";Gpt=\"$($p.GptType)\";Mbr=\"$($p.MbrType)\";" +
            "Active=[bool]$p.IsActive;Sys=[bool]$p.IsSystem;Boot=[bool]$p.IsBoot;Hidden=[bool]$p.IsHidden;Fs=\"$($v.FileSystem)\";Label=\"$($v.FileSystemLabel)\";" +
            "Free=$v.SizeRemaining;Health=\"$($v.HealthStatus)\";Unit=$v.AllocationUnitSize;Bl=$(if($l){$bl[$l+':']}else{''})} });" +
            "[pscustomobject]@{Number=$d.Number;Model=$d.FriendlyName;Serial=\"$($d.SerialNumber)\";UniqueId=\"$($d.UniqueId)\";Style=\"$($d.PartitionStyle)\";Bus=\"$($d.BusType)\";" +
            "Size=$d.Size;Health=\"$($d.HealthStatus)\";Status=(@($d.OperationalStatus)|ForEach-Object{\"$_\"}) -join ', ';Offline=[bool]$d.IsOffline;ReadOnly=[bool]$d.IsReadOnly;" +
            "Sys=[bool]$d.IsSystem;Boot=[bool]$d.IsBoot;Page=($pf -join ',');Parts=$parts} }";

        public static async Task<List<DmDisk>> Read(CancellationToken ct = default)
        {
            var rows = await Sh.PsRows(ReadScript, 6, ct).ConfigureAwait(false);
            return Parse(rows, VigieLetter());
        }

        public static string VigieLetter()
        {
            var r = Settings.ExeDir ?? "";
            return r.Length >= 2 && r[1] == ':' ? r.Substring(0, 1).ToUpperInvariant() : "";
        }

        public static List<DmDisk> Parse(List<Row> rows, string vigieLetter)
        {
            var list = new List<DmDisk>();
            foreach (var r in rows)
            {
                var d = new DmDisk
                {
                    Number = (int)r.L("Number"), Model = r.S("Model"), Serial = r.S("Serial"), UniqueId = r.S("UniqueId"), Style = r.S("Style"),
                    Bus = r.S("Bus"), Size = r.L("Size"), Health = r.S("Health"), Status = r.S("Status"),
                    Offline = r.B("Offline"), ReadOnly = r.B("ReadOnly"), IsSystem = r.B("Sys"), IsBoot = r.B("Boot")
                };
                if (d.Style.Length == 0 || d.Style.Equals("Unknown", StringComparison.OrdinalIgnoreCase))
                {
                    d.Style = "RAW";
                }
                foreach (var x in r.Rows("Parts"))
                {
                    d.Parts.Add(new DmPart
                    {
                        Number = (int)x.L("N"), Letter = x.S("L").Trim().ToUpperInvariant(), Offset = x.L("Off"), Size = x.L("Size"), Type = x.S("Type"),
                        GptType = x.S("Gpt"), MbrType = x.S("Mbr"), Active = x.B("Active"), IsSystem = x.B("Sys"), IsBoot = x.B("Boot"), Hidden = x.B("Hidden"),
                        Fs = x.S("Fs"), Label = x.S("Label"), Free = x.L("Free"), Health = x.S("Health"), Unit = x.L("Unit"), BitLocker = x.S("Bl")
                    });
                }
                var page = r.S("Page").Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries);
                // Emplacement du fichier d'échange inconnu : chaque disque est présumé le porter, on protège plutôt que de deviner.
                d.HasPagefile = page.Contains("?") || d.Parts.Any(p => p.Letter.Length == 1 && page.Contains(p.Letter));
                foreach (var p in d.Parts)
                {
                    p.HasPagefile = p.Letter.Length == 1 && page.Contains(p.Letter);
                    p.HasVigie = !string.IsNullOrEmpty(vigieLetter) && p.Letter == vigieLetter;
                }
                d.HasVigie = d.Parts.Any(p => p.HasVigie);
                BuildSlots(d);
                list.Add(d);
            }
            return list.OrderBy(d => d.Number).ToList();
        }

        /// <summary>Ordonne partitions et trous. Un écart de moins de 2 Mo n'est que de l'alignement, pas de l'espace utilisable.</summary>
        public static void BuildSlots(DmDisk d)
        {
            d.Slots.Clear();
            var pos = Align;
            foreach (var p in d.Parts.OrderBy(x => x.Offset))
            {
                if (p.Offset - pos >= 2 * Align)
                {
                    d.Slots.Add(new DmSlot { Disk = d, Offset = pos, Size = p.Offset - pos });
                }
                d.Slots.Add(new DmSlot { Disk = d, Part = p, Offset = p.Offset, Size = p.Size });
                pos = Math.Max(pos, p.Offset + p.Size);
            }
            // GPT réserve une copie de sa table en fin de disque.
            var end = d.Size - (d.Mbr ? 0 : Align);
            if (end - pos >= 2 * Align)
            {
                d.Slots.Add(new DmSlot { Disk = d, Offset = pos, Size = end - pos });
            }
        }

        /// <summary>Bornes de l'espace libre, recalées au Mio : New-Partition refuse sinon un décalage mal aligné.</summary>
        public static void FreeBounds(DmSlot s, out long offset, out long size)
        {
            offset = (s.Offset + Align - 1) / Align * Align;
            size = (s.Offset + s.Size - offset) / Align * Align;
        }

        public static async Task<(long min, long max)?> SupportedSize(DmDisk d, DmPart p)
        {
            var rows = await Sh.PsRows("Get-PartitionSupportedSize -DiskNumber " + d.Number + " -PartitionNumber " + p.Number + " | Select-Object SizeMin,SizeMax").ConfigureAwait(false);
            if (rows.Count == 0 || rows[0].L("SizeMax") <= 0)
            {
                return null;
            }
            return (rows[0].L("SizeMin"), rows[0].L("SizeMax"));
        }

        /// <summary>Processus lancés depuis ce volume : indice d'usage en cours, incomplet mais concret.</summary>
        public static async Task<List<string>> VolumeUsers(string letter)
        {
            var l = DiskScripts.Letter(letter);
            var rows = await Sh.PsRows("Get-CimInstance Win32_Process -Filter \"ExecutablePath LIKE '" + l + ":%'\" | Select-Object Name,ProcessId").ConfigureAwait(false);
            return rows.Select(r => r.S("Name") + " (PID " + r.S("ProcessId") + ")").ToList();
        }

        public static List<string> FreeLetters(IEnumerable<DmDisk> disks)
        {
            var used = new HashSet<string>(disks.SelectMany(d => d.Parts).Select(p => p.Letter).Where(l => l.Length == 1));
            foreach (var v in System.IO.DriveInfo.GetDrives())
            {
                used.Add(v.Name.Substring(0, 1).ToUpperInvariant());
            }
            return Enumerable.Range('C', 24).Select(c => ((char)c).ToString()).Where(l => !used.Contains(l)).ToList();
        }

        /// <summary>ReFS ne se formate que sur certaines éditions. Lecture seule du registre.</summary>
        public static bool RefsAllowed()
        {
            try
            {
                using var k = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion");
                var e = k?.GetValue("EditionID") as string ?? "";
                return e.StartsWith("Server", StringComparison.OrdinalIgnoreCase) || e.StartsWith("Enterprise", StringComparison.OrdinalIgnoreCase)
                    || e.Equals("ProfessionalWorkstation", StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return false;
            }
        }

        public static string TypeLabel(DmPart p)
        {
            if (DiskPolicy.IsEfi(p))
            {
                return "EFI";
            }
            if (DiskPolicy.IsMsr(p))
            {
                return "MSR";
            }
            if (DiskPolicy.IsRecovery(p))
            {
                return "Récupération";
            }
            return p.Fs.Length > 0 ? p.Fs : "Non formatée";
        }

        public static string Describe(DmDisk d)
            => "Disque " + d.Number + " · " + d.Model + " · " + Fmt.Size(d.Size) + " · " + (d.Serial.Trim().Length > 0 ? "série " + d.Serial.Trim() : "sans numéro de série");

        /// <summary>Inventaire de ce qui disparaîtra, pour le dialogue de confirmation.</summary>
        public static string LossOf(DmDisk d, DmPart p = null)
        {
            var parts = p != null ? new[] { p } : d.Parts.ToArray();
            if (parts.Length == 0)
            {
                return "Le disque ne contient aucune partition.";
            }
            return string.Join("\n", parts.Select(x => "• " + (x.Letter.Length == 1 ? x.Letter + ": " : "") + (x.Label.Length > 0 ? "« " + x.Label + " » " : "") + "partition " + x.Number + ", "
                + TypeLabel(x) + ", " + Fmt.Size(x.Size) + (x.Fs.Length > 0 && x.Size > x.Free ? ", " + Fmt.Size(x.Size - x.Free) + " de données" : "")));
        }
    }
}

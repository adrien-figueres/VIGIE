using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Management;
using System.Security.Principal;
using System.ServiceProcess;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Vigie.Core.Virt
{
    /// <summary>Ce qui sépare ce poste d'une VM utilisable. Chaque état appelle une action différente de l'utilisateur.</summary>
    public enum HvState
    {
        NotOffered,     // édition de Windows sans Hyper-V
        NoFirmware,     // virtualisation coupée dans le BIOS/UEFI
        Disabled,       // fonction présente, à activer
        RebootRequired, // activée, attend le redémarrage
        AccessDenied,   // en service, mais ce compte ne peut pas le piloter
        Ready
    }

    public sealed class VmInfo
    {
        public Guid Id { get; set; }
        public string Name { get; set; }
        public string State { get; set; }
        public int Generation { get; set; }
        public int Cores { get; set; }
        public long MemoryBytes { get; set; }

        public bool Off => State == "Off";
        public bool Saved => State == "Saved";
        public bool Running => State == "Running";
        public bool Paused => State == "Paused";
        public bool Stable => Off || Saved || Running || Paused;

        public string StateText => Running ? "En marche" : Off ? "Arrêtée" : Saved ? "Enregistrée" : Paused ? "En pause" : "En transition";
        public string Detail => "Génération " + Generation + " · " + Cores + " vCPU · " + Fmt.Size(MemoryBytes);

        /// <summary>Pastille du système, devinée d'après le nom de la VM.</summary>
        public string Family => Hangar.Family(Name);
    }

    public sealed class VmSwitch
    {
        public Guid? Id { get; set; }
        public string Name { get; set; }
        public string Type { get; set; }

        public string Text => Id == null ? "Aucun réseau" : Name;

        // Le gabarit de ComboBox du thème affiche la sélection par ToString.
        public override string ToString() => Text;
    }

    public sealed class VmSpec
    {
        public string Name, Folder, Iso;
        public int Cores, MemoryGb, DiskGb;
        public Guid? Switch;
        public VmBoot Boot;

        /// <summary>Le disque existe déjà, issu d'une image cloud : pas d'ISO à brancher.</summary>
        public bool FromImage;
    }

    public sealed class VmSnapshot
    {
        public Guid Id { get; set; }
        public string Name { get; set; }
        public string When { get; set; }
    }

    public static class HyperV
    {
        private const string Feature = "Microsoft-Hyper-V-All";
        private const string AdminsSid = "S-1-5-32-578";

        /// <summary>Win32_OptionalFeature peut garder l'ancien état jusqu'au redémarrage : on retient ce qu'on vient de faire.</summary>
        public static bool ActivatedThisRun { get; set; }

        public static Task<HvState> Diagnose() => Task.Run(() => Classify(FeatureState(Feature), FirmwareReady(), ServiceRunning(), CanManage(), ActivatedThisRun));

        private static Task<HvState> _ready;

        /// <summary>
        /// Diagnostic pour les lectures répétées : Win32_OptionalFeature énumère toutes les fonctionnalités de Windows et coûte cher à chaque fois.
        /// Hyper-V prêt le reste jusqu'au redémarrage : seul cet état est gardé, tout autre est relu au prochain appel.
        /// </summary>
        public static Task<HvState> Ready()
        {
            var t = _ready;
            if (t != null && (!t.IsCompleted || (t.Status == TaskStatus.RanToCompletion && t.Result == HvState.Ready)))
            {
                return t;
            }
            return _ready = Diagnose();
        }

        /// <summary>Séparé des sondes pour rester testable sans Hyper-V. InstallState : 1 activée, 2 désactivée, 3 ou 0 absente.</summary>
        internal static HvState Classify(int feature, bool firmware, bool service, bool canManage, bool activated)
        {
            if (feature != 1 && feature != 2)
            {
                return HvState.NotOffered;
            }
            if (feature == 2)
            {
                return activated ? HvState.RebootRequired : firmware ? HvState.Disabled : HvState.NoFirmware;
            }
            if (!service)
            {
                return HvState.RebootRequired;
            }
            return canManage ? HvState.Ready : HvState.AccessDenied;
        }

        /// <summary>État de plusieurs fonctionnalités en une requête, dans l'ordre demandé (0 si absente). Les noms sont des constantes du code, jamais une saisie.</summary>
        internal static int[] FeatureStates(params string[] features)
        {
            var states = new int[features.Length];
            try
            {
                using var q = new ManagementObjectSearcher("SELECT Name, InstallState FROM Win32_OptionalFeature WHERE " + string.Join(" OR ", features.Select(f => "Name='" + f + "'")));
                foreach (var o in q.Get().Cast<ManagementObject>())
                {
                    using (o)
                    {
                        var i = Array.FindIndex(features, f => string.Equals(f, o["Name"] as string, StringComparison.OrdinalIgnoreCase));
                        if (i >= 0)
                        {
                            states[i] = Convert.ToInt32(o["InstallState"]);
                        }
                    }
                }
            }
            catch (ManagementException) { }
            return states;
        }

        /// <summary>Le nom est une constante du code, jamais une saisie.</summary>
        internal static int FeatureState(string feature)
        {
            try
            {
                using var q = new ManagementObjectSearcher("SELECT InstallState FROM Win32_OptionalFeature WHERE Name='" + feature + "'");
                foreach (var o in q.Get().Cast<ManagementObject>())
                {
                    using (o)
                    {
                        return Convert.ToInt32(o["InstallState"]);
                    }
                }
            }
            catch (ManagementException) { }
            return 0;
        }

        private static bool FirmwareReady()
        {
            try
            {
                // Un hyperviseur déjà actif (WSL 2, sécurité basée sur la virtualisation) masque ce drapeau au processeur.
                using (var cs = new ManagementObjectSearcher("SELECT HypervisorPresent FROM Win32_ComputerSystem"))
                {
                    if (cs.Get().Cast<ManagementObject>().Any(o => true.Equals(o["HypervisorPresent"])))
                    {
                        return true;
                    }
                }
                using var cpu = new ManagementObjectSearcher("SELECT VirtualizationFirmwareEnabled FROM Win32_Processor");
                return cpu.Get().Cast<ManagementObject>().Any(o => true.Equals(o["VirtualizationFirmwareEnabled"]));
            }
            catch (ManagementException)
            {
                return true;
            } // sonde muette : DISM dira non plutôt que Vigie à tort
        }

        private static bool ServiceRunning()
        {
            try
            {
                using var s = new ServiceController("vmms");
                return s.Status == ServiceControllerStatus.Running;
            }
            catch (Exception ex) when (ex is InvalidOperationException || ex is System.ComponentModel.Win32Exception)
            {
                return false;
            }
        }

        /// <summary>Le groupe n'entre dans le jeton qu'à l'ouverture de session : un ajout récent ne compte qu'après déconnexion.</summary>
        private static bool CanManage()
        {
            if (Elevation.IsAdmin)
            {
                return true;
            }
            using var id = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(id).IsInRole(new SecurityIdentifier(AdminsSid));
        }

        // ---------- Pilotage ----------

        // Une VM n'est jamais désignée par son nom, qui est libre : uniquement par son GUID, dont le format exclut toute injection.
        private static readonly Regex LabelRx = new Regex(@"^[\p{L}\p{N}][\p{L}\p{N} ._\-]{0,63}\z", RegexOptions.Compiled);
        private static string PsExe => Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe");
        private const string ByVm = "(Get-VM -Id '{0}')";

        public static bool IsValidLabel(string s) => s != null && LabelRx.IsMatch(s);

        internal static Task<ShResult> Ps(string script)
        {
            var full = "$ProgressPreference='SilentlyContinue';$ErrorActionPreference='Stop';[Console]::OutputEncoding=[Text.Encoding]::UTF8;" + script;
            return Sh.Run(PsExe, "-NoLogo -NoProfile -NonInteractive -ExecutionPolicy Bypass -EncodedCommand " + Convert.ToBase64String(Encoding.Unicode.GetBytes(full)),
                null, default, new UTF8Encoding(false));
        }

        internal static async Task<List<Row>> Rows(string script)
        {
            var r = await Ps("@(" + script + ") | ConvertTo-Json -Compress -Depth 2").ConfigureAwait(false);
            if (!r.Ok)
            {
                Journal.Note("Lecture Hyper-V impossible", r.Err, JournalLevel.Error);
            }
            return Json.ToRows(r.Out);
        }

        // Lignes marquées T = 'I' et T = 'S' : VmNet.Read les lit dans le même PowerShell que le reste du réseau, un seul module Hyper-V chargé.
        internal const string ListScript = "Get-VM | ForEach-Object { @{ T = 'I'; Id = $_.Id.ToString(); Name = $_.Name; State = $_.State.ToString(); Gen = $_.Generation; Cores = $_.ProcessorCount; Mem = $(if ($_.MemoryAssigned) { $_.MemoryAssigned } else { $_.MemoryStartup }) } }";
        internal const string SwitchScript = "Get-VMSwitch | ForEach-Object { @{ T = 'S'; Id = $_.Id.ToString(); Name = $_.Name; Type = $_.SwitchType.ToString() } }";

        internal static List<VmInfo> ToVms(IEnumerable<Row> rows) => rows.Where(r => r.S("T") == "I" && Guid.TryParse(r.S("Id"), out _))
            .Select(r => new VmInfo { Id = Guid.Parse(r.S("Id")), Name = r.S("Name"), State = r.S("State"), Generation = (int)r.N("Gen"), Cores = (int)r.N("Cores"), MemoryBytes = r.L("Mem") })
            .OrderBy(v => v.Name).ToList();

        internal static List<VmSwitch> ToSwitches(IEnumerable<Row> rows) => rows.Where(r => r.S("T") == "S" && Guid.TryParse(r.S("Id"), out _))
            .Select(r => new VmSwitch { Id = Guid.Parse(r.S("Id")), Name = r.S("Name"), Type = r.S("Type") }).ToList();

        public static async Task<List<VmInfo>> List() => ToVms(await Rows(ListScript).ConfigureAwait(false));

        public static async Task<List<VmSnapshot>> Snapshots(Guid vm)
        {
            var rows = await Rows("Get-VMSnapshot -VM " + string.Format(ByVm, vm) + " | ForEach-Object { @{ Id = $_.Id.ToString(); Name = $_.Name; When = $_.CreationTime.ToString('dd/MM/yyyy HH:mm') } }").ConfigureAwait(false);
            return rows.Where(r => Guid.TryParse(r.S("Id"), out _))
                .Select(r => new VmSnapshot { Id = Guid.Parse(r.S("Id")), Name = r.S("Name"), When = r.S("When") }).ToList();
        }

        /// <summary>Tout passe par une note du Journal et non par une entrée suivie, qui ouvrirait le tiroir par-dessus l'écran de la VM.</summary>
        private static async Task<bool> Act(string title, string script)
        {
            var r = await Ps(script);
            Journal.Note(title, script + "\n" + r.Out + r.Err, r.Ok ? JournalLevel.Success : JournalLevel.Error);
            if (!r.Ok)
            {
                Toast.Show(title + " : échec, voir la Boîte noire.", ToastKind.Error);
            }
            return r.Ok;
        }

        public static Task<bool> Start(VmInfo vm) => Act("Démarrage de " + vm.Name, "Start-VM -VM " + string.Format(ByVm, vm.Id));
        public static Task<bool> Shutdown(VmInfo vm) => Act("Arrêt de " + vm.Name, "Stop-VM -VM " + string.Format(ByVm, vm.Id) + " -Force");

        /// <summary>
        /// Arrêt propre avec un délai : un invité qui attend une touche ou une confirmation bloquerait Stop-VM sans fin. La demande
        /// d'arrêt reste envoyée, la VM peut donc encore s'éteindre après un échec.
        /// </summary>
        public static Task<bool> ShutdownWithin(VmInfo vm, int seconds)
        {
            string script = "$job = Stop-VM -VM " + string.Format(ByVm, vm.Id) + " -Force -AsJob;"
                + "if (-not (Wait-Job $job -Timeout " + seconds.ToString(System.Globalization.CultureInfo.InvariantCulture) + ")) { throw 'Le système invité ne s''est pas éteint à temps.' };"
                + "Receive-Job $job -ErrorAction Stop";

            return Act("Arrêt de " + vm.Name, script);
        }

        public static Task<bool> TurnOff(VmInfo vm) => Act("Coupure de " + vm.Name, "Stop-VM -VM " + string.Format(ByVm, vm.Id) + " -TurnOff -Force");
        public static Task<bool> Save(VmInfo vm) => Act("Enregistrement de " + vm.Name, "Save-VM -VM " + string.Format(ByVm, vm.Id));

        /// <summary>Passe par WMI et non par la console : fonctionne sans focus et sans que la frappe traverse Windows.</summary>
        public static Task<bool> CtrlAltDel(VmInfo vm) => Act("Ctrl+Alt+Suppr vers " + vm.Name,
            "$k = Get-CimInstance -Namespace root\\virtualization\\v2 -ClassName Msvm_Keyboard -Filter \"SystemName='" + vm.Id + "'\";Invoke-CimMethod -InputObject $k -MethodName TypeCtrlAltDel | Out-Null");

        /// <summary>Les chemins des disques conservés restent dans la Boîte noire.</summary>
        public static Task<bool> Remove(VmInfo vm) => Act("Suppression de " + vm.Name,
            "$v = " + string.Format(ByVm, vm.Id) + ";(Get-VMHardDiskDrive -VM $v).Path;Remove-VM -VM $v -Force");

        // ---------- Création ----------

        public static async Task<List<VmSwitch>> Switches() => ToSwitches(await Rows(SwitchScript).ConfigureAwait(false));

        /// <summary>Chemin interpolé dans un script : ni guillemet, ni joker, ni caractère que PowerShell interpréterait.</summary>
        private static readonly Regex PathRx = new Regex(@"^[A-Za-z]:\\[^'""‘’‚‛“”„`$\[\]*?<>|\r\n]*\z", RegexOptions.Compiled);

        public static bool IsSafePath(string path) => path != null && PathRx.IsMatch(path) && !path.Split('\\').Contains("..");

        /// <summary>Message d'erreur, ou null si Hyper-V peut stocker une VM ici.</summary>
        public static string CheckFolder(string folder)
        {
            if (!IsSafePath(folder))
            {
                return "Dossier refusé : indiquez un chemin local complet, sans guillemet ni caractère spécial.";
            }
            if (folder.StartsWith(Settings.DataDir, StringComparison.OrdinalIgnoreCase))
            {
                return "Le dossier de Vigie est effacé par le mode Fantôme : choisissez-en un autre.";
            }
            try
            {
                var d = new DriveInfo(folder.Substring(0, 1));
                if (!d.IsReady || d.DriveType != DriveType.Fixed)
                {
                    return "Choisissez un disque fixe de cette machine.";
                }
                if (d.DriveFormat != "NTFS" && d.DriveFormat != "ReFS")
                {
                    return "Hyper-V demande un volume NTFS ou ReFS.";
                }
            }
            catch (Exception ex) when (ex is ArgumentException || ex is IOException || ex is UnauthorizedAccessException)
            {
                return "Lecteur illisible.";
            }
            return null;
        }

        /// <summary>Dossier VM à côté de Vigie, s'il convient à Hyper-V (disque fixe NTFS ou ReFS, écriture permise).</summary>
        public static string DefaultFolder()
        {
            var chosen = Settings.Current.VmFolder;
            if (!string.IsNullOrEmpty(chosen) && CheckFolder(chosen) == null)
            {
                return chosen;
            }
            var beside = Settings.Beside("VM");
            return beside != null && CheckFolder(beside) == null ? beside : FallbackFolder();
        }

        /// <summary>Premier disque de données assez grand, sinon celui du système : les VM occupent vite des dizaines de Go.</summary>
        public static string FallbackFolder()
        {
            var system = Path.GetPathRoot(Environment.SystemDirectory);
            try
            {
                var data = DriveInfo.GetDrives().FirstOrDefault(d => d.DriveType == DriveType.Fixed && d.IsReady && d.DriveFormat == "NTFS"
                    && d.Name != system && d.AvailableFreeSpace > 100L << 30);
                return (data?.Name ?? system) + "VM";
            }
            catch (IOException)
            {
                return system + "VM";
            }
        }

        internal static string DiskOf(string folder, string name) => Path.Combine(folder, name, "disque.vhdx");

        /// <summary>Supprimer une VM garde ses disques, et Hyper-V refuse de créer un disque par-dessus.</summary>
        public static bool DiskExists(string folder, string name)
        {
            try
            {
                return File.Exists(DiskOf(folder, name));
            }
            catch (ArgumentException)
            {
                return false;
            }
        }

        private static string Script(VmSpec s)
        {
            var disk = DiskOf(s.Folder, s.Name);
            var b = new StringBuilder();
            b.AppendLine("$vm = $null");
            b.AppendLine("try {");
            var source = s.FromImage ? "-VHDPath '" + disk + "'" : "-NewVHDPath '" + disk + "' -NewVHDSizeBytes " + ((long)s.DiskGb << 30);
            b.AppendLine("$vm = New-VM -Name '" + s.Name + "' -Generation 2 -MemoryStartupBytes " + ((long)s.MemoryGb << 30) + " " + source + " -Path '" + s.Folder + "'");
            b.AppendLine("Set-VMProcessor -VM $vm -Count " + s.Cores);
            // Mémoire fixe : un installateur n'a pas encore les pilotes qui font fonctionner la mémoire dynamique.
            b.AppendLine("Set-VMMemory -VM $vm -DynamicMemoryEnabled $false");
            b.AppendLine("Set-VM -VM $vm -AutomaticCheckpointsEnabled $false");
            if (s.Switch is Guid sw)
            {
                b.AppendLine("Connect-VMNetworkAdapter -VMNetworkAdapter (Get-VMNetworkAdapter -VM $vm) -VMSwitch (Get-VMSwitch -Id '" + sw + "')");
            }
            if (s.FromImage)
            {
                b.AppendLine("Set-VMFirmware -VM $vm -BootOrder (Get-VMHardDiskDrive -VM $vm), (Get-VMNetworkAdapter -VM $vm)");
            }
            else
            {
                b.AppendLine("$dvd = Add-VMDvdDrive -VM $vm -Path '" + s.Iso + "' -Passthru");
                // Disque d'abord : vide, il passe la main à l'ISO ; installé, il évite de relancer l'installateur à chaque démarrage.
                b.AppendLine("Set-VMFirmware -VM $vm -BootOrder (Get-VMHardDiskDrive -VM $vm), $dvd, (Get-VMNetworkAdapter -VM $vm)");
            }
            switch (s.Boot)
            {
                case VmBoot.Off:
                    b.AppendLine("Set-VMFirmware -VM $vm -EnableSecureBoot Off");
                    break;
                case VmBoot.Linux:
                    b.AppendLine("Set-VMFirmware -VM $vm -EnableSecureBoot On -SecureBootTemplate MicrosoftUEFICertificateAuthority");
                    break;
                case VmBoot.Windows:
                    b.AppendLine("Set-VMFirmware -VM $vm -EnableSecureBoot On -SecureBootTemplate MicrosoftWindows");
                    b.AppendLine("Set-VMKeyProtector -VM $vm -NewLocalKeyProtector");
                    b.AppendLine("Enable-VMTPM -VM $vm");
                    break;
            }
            b.AppendLine("Write-Output ('ID=' + $vm.Id)");
            // Une création à moitié faite laisserait une VM inutilisable et un disque orphelin.
            b.AppendLine("} catch {");
            b.AppendLine("if ($vm) { Remove-VM -VM $vm -Force -ErrorAction SilentlyContinue; Remove-Item -LiteralPath '" + disk + "' -Force -ErrorAction SilentlyContinue }");
            b.AppendLine("throw");
            b.AppendLine("}");
            return b.ToString();
        }

        private static void Check(VmSpec s)
        {
            if (!IsValidLabel(s.Name) || s.Name.EndsWith(".", StringComparison.Ordinal) || s.Name.EndsWith(" ", StringComparison.Ordinal))
            {
                throw new ArgumentException("Nom refusé : lettres, chiffres, espace, point, tiret et souligné uniquement.");
            }
            if (!IsSafePath(s.Folder))
            {
                throw new ArgumentException("Dossier refusé.");
            }
            if (!s.FromImage && !IsSafePath(s.Iso))
            {
                throw new ArgumentException("Chemin de l'ISO refusé : il contient un caractère spécial.");
            }
        }

        /// <summary>
        /// Convertit une image cloud en disque de la VM. Le disque ne fait que grandir : la partition suit au premier démarrage,
        /// et une taille plus petite que l'image la tronquerait.
        /// </summary>
        public static async Task BuildDisk(VmSpec s, string image, Action<string> log, IProgress<double> progress, CancellationToken ct)
        {
            s.FromImage = true;
            Check(s);
            var disk = DiskOf(s.Folder, s.Name);
            var vhd = Path.ChangeExtension(disk, ".vhd");
            Directory.CreateDirectory(Path.GetDirectoryName(disk));
            try
            {
                await Task.Run(() => Qcow2.ToVhd(image, vhd, progress.Report, ct), ct);
                var script = "Convert-VHD -Path '" + vhd + "' -DestinationPath '" + disk + "' -VHDType Dynamic -BlockSizeBytes 1MB;"
                    + "if ((Get-VHD -Path '" + disk + "').Size -lt " + ((long)s.DiskGb << 30) + ") { Resize-VHD -Path '" + disk + "' -SizeBytes " + ((long)s.DiskGb << 30) + " }";
                log(script);
                var r = await Ps(script);
                if (!r.Ok)
                {
                    log(r.Err);
                    if (File.Exists(disk))
                    {
                        File.Delete(disk);
                    }
                    throw new IOException("La préparation du disque a échoué, voir la Boîte noire.");
                }
            }
            finally
            {
                if (File.Exists(vhd))
                {
                    File.Delete(vhd);
                }
            }
        }

        /// <summary>Branche le disque de premier démarrage. Hyper-V ajoute lui-même le droit de lecture de la VM.</summary>
        public static Task<bool> AttachSeed(Guid vm, string iso)
        {
            if (!IsSafePath(iso))
            {
                throw new ArgumentException("Chemin refusé.");
            }
            return Act("Disque de premier démarrage", "Add-VMDvdDrive -VM " + string.Format(ByVm, vm) + " -Path '" + iso + "'");
        }

        /// <summary>Débranche et efface le disque de premier démarrage, qui contient la clé privée d'hôte. Le chemin est relu sur Hyper-V, jamais gardé.</summary>
        public static Task<bool> DropSeed(Guid vm) => Act("Retrait du disque de premier démarrage",
            "Get-VMDvdDrive -VM " + string.Format(ByVm, vm) + " | Where-Object { $_.Path -and (Split-Path -Leaf $_.Path) -eq '" + CloudSeed.FileName + "' } | ForEach-Object { $p = $_.Path; $_ | Set-VMDvdDrive -Path $null; Remove-Item -LiteralPath $p -Force }");

        /// <summary>Annule une création restée à mi-chemin : VM et disque, qui n'a encore jamais servi.</summary>
        public static Task<bool> Discard(Guid vm, VmSpec s) => Act("Annulation de la création de " + s.Name,
            "$v = " + string.Format(ByVm, vm) + ";Remove-VM -VM $v -Force;Remove-Item -LiteralPath '" + DiskOf(s.Folder, s.Name) + "' -Force -ErrorAction SilentlyContinue");

        /// <summary>Retourne l'identifiant de la nouvelle VM, ou null en cas d'échec, tracé dans <paramref name="log"/>.</summary>
        public static async Task<Guid?> Create(VmSpec s, Action<string> log)
        {
            Check(s);
            var script = Script(s);
            log(script);
            var r = await Ps(script);
            if (!r.Ok)
            {
                log(r.Err);
                return null;
            }
            var line = r.Out.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.StartsWith("ID=", StringComparison.Ordinal));
            return line != null && Guid.TryParse(line.Substring(3), out var id) ? id : (Guid?)null;
        }

        public static Task<bool> CreateSnapshot(VmInfo vm, string label)
        {
            if (!IsValidLabel(label))
            {
                throw new ArgumentException("Nom refusé : lettres, chiffres, espace, point, tiret et souligné uniquement.");
            }
            return Act("Instantané de " + vm.Name, "Checkpoint-VM -VM " + string.Format(ByVm, vm.Id) + " -SnapshotName '" + label + "'");
        }

        public static Task<bool> RestoreSnapshot(VmInfo vm, VmSnapshot s) => Act("Restauration de " + vm.Name + " : " + s.Name, "Restore-VMSnapshot -VMSnapshot (Get-VMSnapshot -Id '" + s.Id + "') -Confirm:$false");
        public static Task<bool> RemoveSnapshot(VmInfo vm, VmSnapshot s) => Act("Suppression de l'instantané " + s.Name, "Remove-VMSnapshot -VMSnapshot (Get-VMSnapshot -Id '" + s.Id + "')");

        /// <summary>Repli quand le contrôle intégré ne se charge pas sur ce poste. Demande l'UAC : vmconnect tourne élevé.</summary>
        public static void OpenExternal(VmInfo vm)
        {
            var exe = Path.Combine(Environment.SystemDirectory, "vmconnect.exe");
            try
            {
                Process.Start(new ProcessStartInfo(exe, "localhost -G " + vm.Id) { UseShellExecute = true });
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception || ex is FileNotFoundException)
            {
                Journal.Note("vmconnect impossible", ex.ToString(), JournalLevel.Error);
            }
        }
    }
}

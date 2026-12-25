using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.Linq;

namespace Vigie.Core
{
    public enum DeviceHealth { Ok, Disabled, Disconnected, DriverMissing, DriverError }

    /// <summary>
    /// Résultat de la recherche de mise à jour. Les états distinguent volontairement « vérifié et à jour »
    /// de « impossible à vérifier » : l'absence de réponse d'une source ne doit jamais se lire comme un pilote à jour.
    /// </summary>
    public enum UpdateState
    {
        Pending, Deferred, NotChecked, WindowsManaged, NoData, CheckFailed, UpToDate,
        VendorDriverAvailable, UpdatePossible, ManufacturerUpdate, UpdateLikely, UpdateConfirmed
    }

    public enum DriverTone { Neutral, Good, Info, Warn, Bad }

    public enum SourceState { Waiting, Running, Ok, Partial, Failed }

    /// <summary>
    /// Version de pilote à quatre composants, comparée numériquement.
    /// Une comparaison de chaînes classerait 3.1.0.999 après 3.1.0.1430.
    /// </summary>
    public sealed class DriverVersion : IComparable<DriverVersion>, IComparable, IEquatable<DriverVersion>
    {
        private readonly long[] _parts;

        private DriverVersion(long[] parts, string text)
        {
            _parts = parts;
            Text = text;
        }

        public string Text { get; }

        public static DriverVersion TryParse(string text)
        {
            if (string.IsNullOrWhiteSpace(text))
            {
                return null;
            }
            var trimmed = text.Trim();
            var tokens = trimmed.Split('.');
            if (tokens.Length < 2 || tokens.Length > 4)
            {
                return null;
            }
            var parts = new long[4];
            for (var i = 0; i < tokens.Length; i++)
            {
                if (!long.TryParse(tokens[i], NumberStyles.None, CultureInfo.InvariantCulture, out parts[i]))
                {
                    return null;
                }
            }
            return new DriverVersion(parts, trimmed);
        }

        public int CompareTo(DriverVersion other)
        {
            if (other is null)
            {
                return 1;
            }
            for (var i = 0; i < 4; i++)
            {
                var c = _parts[i].CompareTo(other._parts[i]);
                if (c != 0)
                {
                    return c;
                }
            }
            return 0;
        }

        // Non générique : c'est celle qu'emploie le tri d'un DataGrid.
        public int CompareTo(object obj) => CompareTo(obj as DriverVersion);
        public bool Equals(DriverVersion other) => CompareTo(other) == 0;
        public override bool Equals(object obj) => obj is DriverVersion v && Equals(v);
        public override int GetHashCode() => _parts.Aggregate(17, (h, p) => h * 31 + p.GetHashCode());
        public override string ToString() => Text;

        public static bool operator >(DriverVersion a, DriverVersion b) => a.CompareTo(b) > 0;
        public static bool operator <(DriverVersion a, DriverVersion b) => a.CompareTo(b) < 0;
        public static bool operator >=(DriverVersion a, DriverVersion b) => a.CompareTo(b) >= 0;
        public static bool operator <=(DriverVersion a, DriverVersion b) => a.CompareTo(b) <= 0;
    }

    public sealed class DeviceInfo
    {
        private static readonly string[] Empty = new string[0];
        private static readonly HashSet<string> PhysicalBuses = new HashSet<string>
            { "PCI", "USB", "HDAUDIO", "INTELAUDIO", "ACPI", "BTH", "BTHENUM", "HID", "DISPLAY", "SD", "SCSI", "NVME", "IDE", "UEFI", "TPM" };

        public string InstanceId { get; set; } = "";
        public string Name { get; set; } = "";
        public string ClassName { get; set; } = "";
        public string ClassGuid { get; set; } = "";
        public string Manufacturer { get; set; } = "";
        public string Service { get; set; } = "";
        public bool IsPresent { get; set; }
        public int ProblemCode { get; set; }
        public IReadOnlyList<string> HardwareIds { get; set; } = Empty;
        public IReadOnlyList<string> CompatibleIds { get; set; } = Empty;

        public DriverVersion DriverVersion { get; set; }
        public DateTime? DriverDate { get; set; }
        public string DriverProvider { get; set; } = "";
        public string DriverInf { get; set; } = "";
        public string DriverKey { get; set; } = "";
        public string MatchingDeviceId { get; set; } = "";
        public string Signer { get; set; } = "";

        /// <summary>Énumérateur du bus (PCI, USB, HDAUDIO, ROOT, SWD...).</summary>
        public string Bus => InstanceId.Split(new[] { '\\' }, 2)[0].ToUpperInvariant();

        public bool HasDriver => DriverInf.Length > 0 || DriverVersion != null;
        public bool IsOemDriver => DriverInf.StartsWith("oem", StringComparison.OrdinalIgnoreCase);
        public bool IsInboxDriver => HasDriver && !IsOemDriver;

        /// <summary>Faux pour les nœuds logiciels (ROOT, SWD...) qui ne correspondent à aucun matériel.</summary>
        public bool IsPhysical => PhysicalBuses.Contains(Bus);

        public DeviceHealth Health => DeviceHealthRules.Evaluate(this);
    }

    public sealed class WindowsUpdateDriver
    {
        public string Title { get; set; } = "";
        public string UpdateId { get; set; } = "";
        public string HardwareId { get; set; } = "";
        public string Provider { get; set; } = "";
        public string Manufacturer { get; set; } = "";
        public string DriverClass { get; set; } = "";
        public string Model { get; set; } = "";
        public DateTime? DriverDate { get; set; }
        public DriverVersion Version { get; set; }
        public long SizeBytes { get; set; }
        public bool IsHidden { get; set; }
    }

    public sealed class CatalogEntry
    {
        public string UpdateId { get; set; } = "";
        public string Title { get; set; } = "";
        public string Products { get; set; } = "";
        public string Classification { get; set; } = "";
        public DateTime? LastUpdated { get; set; }
        public DriverVersion Version { get; set; }
        public string Size { get; set; } = "";
    }

    public sealed class CatalogDetail
    {
        public string UpdateId { get; set; } = "";
        public string Architecture { get; set; } = "";
        public string Provider { get; set; } = "";
        public string Manufacturer { get; set; } = "";
        public string DriverClass { get; set; } = "";
        public string Model { get; set; } = "";
        public DriverVersion Version { get; set; }
        public DateTime? VersionDate { get; set; }
        public HashSet<string> HardwareIds { get; set; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    }

    public sealed class CatalogDownloadFile
    {
        public string Url { get; set; }
        public string Sha256 { get; set; }
    }

    public sealed class DriverStorePackage
    {
        public string PublishedName { get; set; } = "";
        public string OriginalName { get; set; } = "";
        public string Provider { get; set; } = "";
        public string ClassName { get; set; } = "";
        public DriverVersion Version { get; set; }
        public DateTime? Date { get; set; }
        public string Signer { get; set; } = "";
        public int DeviceCount { get; set; }

        public string VersionDisplay => Version?.Text ?? "—";
        public string DateDisplay => DriverDates.Format(Date);
        // Une extension ou un filtre agit sans être le pilote principal d'un appareil : « non lié » n'implique pas « inutile ».
        public string UsageDisplay => DeviceCount == 0 ? "Non lié" : DeviceCount + " appareil(s)";
    }

    public sealed class SystemSummary
    {
        public string Manufacturer { get; set; } = "";
        public string Model { get; set; } = "";
        public string BoardManufacturer { get; set; } = "";
        public string BoardProduct { get; set; } = "";
        public string BiosVersion { get; set; } = "";
        public string OsName { get; set; } = "";
        public int OsBuild { get; set; }
        public int OsRevision { get; set; }
        public string Architecture { get; set; } = "";
    }

    public sealed class SourceReport
    {
        public SourceReport(string name, SourceState state, string detail)
        {
            Name = name;
            State = state;
            Detail = detail;
        }

        public string Name { get; }
        public SourceState State { get; }
        public string Detail { get; }

        public DriverTone Tone => State == SourceState.Running ? DriverTone.Info
            : State == SourceState.Ok ? DriverTone.Good
            : State == SourceState.Partial ? DriverTone.Warn
            : State == SourceState.Failed ? DriverTone.Bad : DriverTone.Neutral;

        public string StateLabel => State == SourceState.Running ? "En cours"
            : State == SourceState.Ok ? "Opérationnelle"
            : State == SourceState.Partial ? "Partielle"
            : State == SourceState.Failed ? "Échec" : "Sur demande";
    }

    public sealed class DriverScanProgress
    {
        public DriverScanProgress(double percent, string message)
        {
            Percent = percent;
            Message = message;
        }
        public double Percent { get; }
        public string Message { get; }
    }

    public sealed class DriverScanResult
    {
        public DateTime CompletedAt { get; set; }
        public SystemSummary System { get; set; }
        public IReadOnlyList<DeviceReport> Reports { get; set; }
        public IReadOnlyList<DriverStorePackage> StorePackages { get; set; }
        public IReadOnlyList<SourceReport> Sources { get; set; }
    }

    /// <summary>Verdict complet sur un appareil, avec les preuves qui le justifient.</summary>
    public sealed class DeviceReport : INotifyPropertyChanged
    {
        public DeviceReport(DeviceInfo device) { Device = device; }

        public event PropertyChangedEventHandler PropertyChanged;

        public DeviceInfo Device { get; }
        public UpdateState State { get; set; } = UpdateState.Pending;
        public string Source { get; set; } = "";
        public DriverVersion AvailableVersion { get; set; }
        public DateTime? AvailableDate { get; set; }
        public string AvailableTitle { get; set; } = "";
        public string AvailableProvider { get; set; } = "";
        public string AvailableSize { get; set; } = "";
        public string LinkUrl { get; set; } = "";
        public bool OpensWindowsUpdate { get; set; }
        public DriverVersion LatestKnownVersion { get; set; }
        public string CatalogUpdateId { get; set; } = "";
        public string InstalledPackageVersion { get; set; } = "";
        public string ManufacturerNote { get; set; } = "";
        public List<string> Evidence { get; private set; } = new List<string>();

        public bool IsDownloading { get; private set; }
        public bool CanCancelDownload { get; private set; }
        public bool IsInstalled { get; private set; }
        public double DownloadPercent { get; private set; }
        public bool IsDownloadSizeUnknown { get; private set; }
        public string DownloadStatus { get; private set; } = "";
        public string DownloadFolder { get; private set; } = "";

        private void Changed() => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(string.Empty));

        /// <summary>Reprend un verdict arrivé en cours d'analyse : la ligne affichée reste la même.</summary>
        public void CopyFrom(DeviceReport verdict)
        {
            State = verdict.State;
            Source = verdict.Source;
            AvailableVersion = verdict.AvailableVersion;
            AvailableDate = verdict.AvailableDate;
            AvailableTitle = verdict.AvailableTitle;
            AvailableProvider = verdict.AvailableProvider;
            AvailableSize = verdict.AvailableSize;
            LinkUrl = verdict.LinkUrl;
            OpensWindowsUpdate = verdict.OpensWindowsUpdate;
            LatestKnownVersion = verdict.LatestKnownVersion;
            CatalogUpdateId = verdict.CatalogUpdateId;
            InstalledPackageVersion = verdict.InstalledPackageVersion;
            ManufacturerNote = verdict.ManufacturerNote;
            Evidence = verdict.Evidence.ToList();
            Changed();
        }

        public void ShowDownload(double percent, string status, bool canCancel = true)
        {
            IsDownloading = true;
            CanCancelDownload = canCancel;
            IsDownloadSizeUnknown = percent < 0;
            if (percent >= 0)
            {
                DownloadPercent = percent;
            }
            DownloadStatus = status;
            Changed();
        }

        public void EndDownload(string status, string folder = "", bool installed = false)
        {
            IsDownloading = false;
            CanCancelDownload = false;
            IsInstalled = installed;
            DownloadStatus = status;
            DownloadFolder = folder;
            Changed();
        }

        public string Name => Device.Name;
        public string Category => HardwareCategories.Of(Device);
        public string ClassName => Device.ClassName;
        public string VersionDisplay => Device.DriverVersion?.Text ?? "—";
        public string ComparedVersionDisplay => InstalledPackageVersion.Length > 0 ? InstalledPackageVersion : VersionDisplay;
        public string DateDisplay => DriverDates.Format(Device.DriverDate);
        public string ProviderDisplay => Device.DriverProvider.Length > 0 ? Device.DriverProvider : "—";
        public string ManufacturerDisplay => Device.Manufacturer.Length > 0 ? Device.Manufacturer : "—";
        public string InfDisplay => Device.DriverInf.Length > 0 ? Device.DriverInf : "—";
        public string SignerDisplay => Device.Signer.Length > 0 ? Device.Signer : "—";
        public string AvailableVersionDisplay => AvailableVersion?.Text ?? (AvailableTitle.Length > 0 ? "voir le titre" : "—");
        public string AvailableDateDisplay => DriverDates.Format(AvailableDate);
        public string HardwareIdsText => string.Join(Environment.NewLine, Device.HardwareIds);
        public bool HasLink => LinkUrl.Length > 0 || OpensWindowsUpdate;
        public string LinkLabel => OpensWindowsUpdate ? "Windows Update" : State == UpdateState.ManufacturerUpdate ? "Page AMD" : "Fiche Catalogue";
        public bool CanDownload => CatalogUpdateId.Length > 0 && !IsDownloading && DownloadFolder.Length == 0;
        public bool CanInstall => CatalogUpdateId.Length > 0 && !IsDownloading && !IsInstalled;
        public bool HasDownloadFolder => DownloadFolder.Length > 0;
        public string DownloadFolderName => Name + " " + AvailableVersion?.Text;
        public (string Label, string Url)? VendorLink => VendorLinks.ForDevice(Device);
        public string VendorLinkLabel => VendorLink?.Label ?? "";
        public string VendorLinkUrl => VendorLink?.Url ?? "";
        public bool HasVendorLink => VendorLink != null;

        public bool HasUpdate => State == UpdateState.UpdateConfirmed || State == UpdateState.UpdateLikely
                                 || State == UpdateState.UpdatePossible || State == UpdateState.ManufacturerUpdate;
        public bool IsMissing => Device.Health == DeviceHealth.DriverMissing;
        public bool HasFault => Device.Health == DeviceHealth.DriverError;
        public bool NeedsAttention => IsMissing || HasFault;
        public bool IsVerified => State == UpdateState.UpToDate || State == UpdateState.WindowsManaged || HasUpdate;
        public bool IsMicrosoftDriver => Device.DriverProvider.Equals("Microsoft", StringComparison.OrdinalIgnoreCase);

        /// <summary>Teinte de la ligne, avec les conventions des autres tableaux de la page.</summary>
        public string Flag => NeedsAttention ? "Bad" : Device.IsPresent && Device.ProblemCode != 0 ? "Warn" : "";

        public string HealthLabel
        {
            get
            {
                switch (Device.Health)
                {
                    case DeviceHealth.Ok: return Device.ProblemCode == 0 ? "Fonctionne" : DeviceHealthRules.DescribeProblem(Device.ProblemCode);
                    case DeviceHealth.Disabled: return "Désactivé";
                    case DeviceHealth.Disconnected: return "Déconnecté";
                    case DeviceHealth.DriverMissing: return "Pilote manquant";
                    default: return "En erreur";
                }
            }
        }

        public DriverTone HealthTone
        {
            get
            {
                switch (Device.Health)
                {
                    case DeviceHealth.Ok: return DriverTone.Good;
                    case DeviceHealth.DriverMissing:
                    case DeviceHealth.DriverError: return DriverTone.Bad;
                    default: return DriverTone.Neutral;
                }
            }
        }

        public string HealthDetail => Device.ProblemCode != 0
            ? DeviceHealthRules.DescribeProblem(Device.ProblemCode)
            : Device.Health == DeviceHealth.DriverMissing ? "Aucun pilote associé à cet appareil" : "";

        /// <summary>Conduite à tenir pour un code du Gestionnaire de périphériques.</summary>
        public string HealthHelp => Device.ProblemCode != 0 ? SysTools.ErrorLong(Device.ProblemCode) : "";

        public bool HasProblemCode => Device.ProblemCode != 0;

        public string StatusLabel
        {
            get
            {
                switch (State)
                {
                    case UpdateState.UpdateConfirmed: return "Mise à jour confirmée";
                    case UpdateState.UpdateLikely: return IsMissing ? "Pilote trouvé" : "Mise à jour au catalogue";
                    case UpdateState.UpdatePossible: return "À vérifier";
                    case UpdateState.ManufacturerUpdate: return "Mise à jour constructeur";
                    case UpdateState.VendorDriverAvailable: return "Pilote constructeur dispo";
                    case UpdateState.UpToDate: return "À jour";
                    case UpdateState.WindowsManaged: return "Géré par Windows";
                    case UpdateState.NoData: return IsMissing ? "Aucun pilote trouvé" : "Non vérifiable";
                    case UpdateState.CheckFailed: return "Échec de vérification";
                    case UpdateState.Pending: return "Vérification…";
                    case UpdateState.Deferred: return "Reporté";
                    default: return "Non vérifié";
                }
            }
        }

        public DriverTone StatusTone
        {
            get
            {
                switch (State)
                {
                    case UpdateState.UpdateConfirmed:
                    case UpdateState.UpdateLikely:
                    case UpdateState.ManufacturerUpdate: return DriverTone.Warn;
                    case UpdateState.UpdatePossible:
                    case UpdateState.VendorDriverAvailable:
                    case UpdateState.Pending: return DriverTone.Info;
                    case UpdateState.UpToDate:
                    case UpdateState.WindowsManaged: return DriverTone.Good;
                    case UpdateState.CheckFailed: return DriverTone.Bad;
                    case UpdateState.NoData: return IsMissing ? DriverTone.Bad : DriverTone.Neutral;
                    default: return DriverTone.Neutral;
                }
            }
        }

        public string ConfidenceText
        {
            get
            {
                switch (State)
                {
                    case UpdateState.UpdateConfirmed: return "Proposée par Windows Update pour ce PC : la source la plus sûre.";
                    case UpdateState.UpdateLikely: return "Paquet Microsoft qui déclare exactement l'identifiant de ce matériel, mais Windows Update ne le propose pas automatiquement.";
                    case UpdateState.UpdatePossible: return "Paquet compatible avec le modèle, mais moins précisément ciblé que le pilote installé. Windows pourrait ne pas le choisir.";
                    case UpdateState.VendorDriverAvailable: return "Le matériel fonctionne avec le pilote Microsoft. Un pilote du constructeur existe mais reste optionnel.";
                    case UpdateState.ManufacturerUpdate: return ManufacturerNote;
                    default: return "";
                }
            }
        }
    }
}

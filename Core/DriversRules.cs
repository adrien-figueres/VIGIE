using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace Vigie.Core
{
    public static class DeviceHealthRules
    {
        private const string OtherDevicesClassGuid = "{4d36e97e-e325-11ce-bfc1-08002be10318}";

        public static DeviceHealth Evaluate(DeviceInfo d)
        {
            if (!d.IsPresent)
            {
                return DeviceHealth.Disconnected;
            }
            switch (d.ProblemCode)
            {
                case 0: return !d.HasDriver && IsUnclassified(d) ? DeviceHealth.DriverMissing : DeviceHealth.Ok;
                case 14: case 47: case 51: case 54: case 56: return DeviceHealth.Ok;
                case 22: case 29: case 44: return DeviceHealth.Disabled;
                case 45: return DeviceHealth.Disconnected;
                case 1: case 18: case 28: return DeviceHealth.DriverMissing;
                default: return DeviceHealth.DriverError;
            }
        }

        // Les libellés sont ceux du reste de Vigie : une seule table de codes, dans SysTools.
        public static string DescribeProblem(int code) => "Code " + code + " : " + SysTools.ErrorShort(code);

        // Sans identifiant matériel, c'est un nœud interne (HTREE\ROOT\0) et non un appareil en attente de pilote.
        private static bool IsUnclassified(DeviceInfo d) =>
            d.HardwareIds.Count > 0
            && (d.ClassName.Length == 0
                || d.ClassName.Equals("Unknown", StringComparison.OrdinalIgnoreCase)
                || d.ClassGuid.Equals(OtherDevicesClassGuid, StringComparison.OrdinalIgnoreCase));
    }

    public static class DriverDates
    {
        // Windows date ses pilotes intégrés du 21/06/2006 et Intel date ses INF de chipset de 1968 :
        // ces valeurs servent au classement interne de Windows, elles ne disent rien de l'âge du pilote.
        private static readonly DateTime InboxPlaceholder = new DateTime(2006, 6, 21);

        public static bool IsMeaningful(DateTime? date) =>
            date.HasValue && date.Value.Year >= 2000 && date.Value.Date != InboxPlaceholder;

        public static string Format(DateTime? date) => IsMeaningful(date) ? date.Value.ToString("dd/MM/yyyy") : "—";
    }

    public static class HardwareIds
    {
        private static readonly Dictionary<string, string> PciVendors = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["1002"] = "AMD", ["1022"] = "AMD", ["10DE"] = "NVIDIA", ["8086"] = "Intel", ["10EC"] = "Realtek",
            ["17CB"] = "Qualcomm", ["168C"] = "Qualcomm Atheros", ["14E4"] = "Broadcom", ["1B21"] = "ASMedia",
            ["144D"] = "Samsung", ["1344"] = "Micron", ["15B7"] = "Western Digital", ["1179"] = "Toshiba",
            ["14C3"] = "MediaTek", ["1B4B"] = "Marvell", ["1912"] = "Renesas", ["1106"] = "VIA",
            ["1D6B"] = "Linux Foundation", ["1414"] = "Microsoft", ["1849"] = "ASRock", ["1043"] = "ASUS",
            ["1462"] = "MSI", ["1458"] = "Gigabyte", ["2646"] = "Kingston", ["1E4B"] = "Maxio", ["126F"] = "Silicon Motion",
        };

        private static readonly Regex Revision = new Regex(@"&REV_[0-9A-Fa-f]+", RegexOptions.IgnoreCase);
        private static readonly Regex Vendor = new Regex(@"VEN_([0-9A-Fa-f]{4})", RegexOptions.IgnoreCase);
        private static readonly Regex ClassCode = new Regex(@"&(CC|CLASS|SUBCLASS|PROT)_", RegexOptions.IgnoreCase);

        /// <summary>
        /// Identifiants propres au modèle de l'appareil, du plus précis au plus général. Les identifiants de classe
        /// (PCI\CC_0300, USB\Class_08...) sont exclus : ils désignent une famille et n'établissent pas qu'un pilote vise ce modèle.
        /// </summary>
        public static List<string> DeviceSpecificIds(DeviceInfo d) =>
            d.HardwareIds.Concat(d.CompatibleIds).Where(IsDeviceSpecific).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

        /// <summary>Requêtes à poser au Catalogue, de la plus générale à la plus précise, sans révision car elle n'y est pas toujours indexée.</summary>
        public static List<string> CatalogQueries(DeviceInfo d) =>
            DeviceSpecificIds(d)
                .Where(id => !ClassCode.IsMatch(id))
                .Select(id => Revision.Replace(id, ""))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Take(3)
                .Reverse()
                .ToList();

        public static string PciVendorName(DeviceInfo d)
        {
            var id = d.HardwareIds.FirstOrDefault(i => i.StartsWith(@"PCI\", StringComparison.OrdinalIgnoreCase));
            if (id == null)
            {
                return null;
            }
            var m = Vendor.Match(id);
            return m.Success && PciVendors.TryGetValue(m.Groups[1].Value, out var name) ? name : null;
        }

        private static bool IsDeviceSpecific(string id)
        {
            var u = id.ToUpperInvariant();
            if (u.StartsWith(@"PCI\", StringComparison.Ordinal))
            {
                return u.Contains("VEN_") && u.Contains("DEV_");
            }
            if (u.StartsWith(@"USB\", StringComparison.Ordinal))
            {
                return u.Contains("VID_") && u.Contains("PID_");
            }
            if (u.StartsWith(@"HDAUDIO\", StringComparison.Ordinal))
            {
                return u.Contains("VEN_") && u.Contains("DEV_");
            }
            if (u.StartsWith(@"INTELAUDIO\", StringComparison.Ordinal))
            {
                return u.Contains("VEN_") && u.Contains("DEV_");
            }
            if (u.StartsWith(@"ACPI\", StringComparison.Ordinal))
            {
                return !u.StartsWith(@"ACPI\PNP", StringComparison.Ordinal);
            }
            return false;
        }
    }

    public static class HardwareCategories
    {
        public static string Of(DeviceInfo d)
        {
            var cls = d.ClassName.ToUpperInvariant();
            if (!d.IsPhysical)
            {
                return cls == "SOFTWARECOMPONENT" || cls == "EXTENSION" || cls == "SOFTWAREDEVICE" ? "Composants logiciels" : "Périphériques virtuels";
            }

            switch (cls)
            {
                case "DISPLAY": return "Cartes graphiques";
                case "NET": return "Réseau";
                case "BLUETOOTH": return "Bluetooth";
                case "MEDIA": case "AUDIOENDPOINT": case "AUDIOPROCESSINGOBJECT": return "Audio";
                case "SCSIADAPTER": case "HDC": case "DISKDRIVE": case "CDROM": case "VOLUME": return "Stockage";
                case "USB": case "USBDEVICE": return "USB";
                case "SYSTEM": case "COMPUTER": return "Carte mère et chipset";
                case "PROCESSOR": return "Processeur";
                case "HIDCLASS": case "KEYBOARD": case "MOUSE": return "Claviers, souris et HID";
                case "MONITOR": return "Écrans";
                case "PRINTER": case "PRINTQUEUE": return "Imprimantes";
                case "CAMERA": case "IMAGE": return "Caméras";
                case "BIOMETRIC": case "SECURITYDEVICES": case "SMARTCARDREADER": return "Sécurité";
                case "FIRMWARE": return "Firmware";
                case "PORTS": return "Ports";
                case "": case "UNKNOWN": return "Non identifié";
                default: return "Autres";
            }
        }
    }

    /// <summary>Pages de téléchargement des fabricants, pour ce que les sources Microsoft ne publient pas.</summary>
    public static class VendorLinks
    {
        public static (string Label, string Url)? ForDevice(DeviceInfo d)
        {
            var vendor = HardwareIds.PciVendorName(d) ?? "";
            if (vendor == "AMD" && d.ClassName.Equals("Display", StringComparison.OrdinalIgnoreCase))
            {
                return ("Pilotes AMD", "https://www.amd.com/fr/support/download/drivers.html");
            }
            if (vendor == "NVIDIA")
            {
                return ("Pilotes NVIDIA", "https://www.nvidia.com/fr-fr/drivers/");
            }
            if (vendor == "Intel")
            {
                return ("Assistant Intel", "https://www.intel.fr/content/www/fr/fr/support/detect.html");
            }
            return null;
        }

        public static string ForBoard(SystemSummary system)
        {
            var product = system.BoardProduct;
            var paren = product.IndexOf('(');
            if (paren > 0)
            {
                product = product.Substring(0, paren);
            }
            product = product.Trim();
            if (product.Length == 0)
            {
                return null;
            }

            if (system.BoardManufacturer.IndexOf("Micro-Star", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return "https://www.msi.com/Motherboard/" + product.Replace(' ', '-') + "/support";
            }

            return "https://www.bing.com/search?q=" + Uri.EscapeDataString(system.BoardManufacturer + " " + product + " drivers support");
        }
    }

    /// <summary>
    /// Windows de cette machine, comparé aux produits déclarés par le Catalogue.
    /// Un produit inconnu est refusé : mieux vaut un « non vérifiable » qu'un faux positif.
    /// </summary>
    public sealed class WindowsTarget
    {
        private static readonly Dictionary<string, int> ReleaseBuilds = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
        {
            ["1507"] = 10240, ["1511"] = 10586, ["1607"] = 14393, ["1703"] = 15063, ["1709"] = 16299,
            ["1803"] = 17134, ["1809"] = 17763, ["1903"] = 18362, ["1909"] = 18363, ["2004"] = 19041,
            ["20H2"] = 19042, ["21H1"] = 19043, ["Vibranium"] = 19041, ["Manganese"] = 19042,
            ["21H2"] = 22000, ["Cobalt"] = 22000, ["22H2"] = 22621, ["Nickel"] = 22621, ["23H2"] = 22631,
            ["24H2"] = 26100, ["Germanium"] = 26100, ["25H2"] = 26200, ["26H1"] = 28000,
        };

        private static readonly Regex Product = new Regex(@"Windows(?: 11 Client| - Client| 10)(?:,\s*version)?,?\s+(\w+) and later", RegexOptions.IgnoreCase);
        private static readonly Regex AnyWindows10 = new Regex(@"Windows 10 and later", RegexOptions.IgnoreCase);

        public WindowsTarget(int build, string architecture)
        {
            Build = build;
            Architecture = architecture;
        }

        public int Build { get; }
        public string Architecture { get; }

        public static WindowsTarget Current(SystemSummary system) => new WindowsTarget(system.OsBuild, CatalogArchitecture());

        public static string CatalogArchitecture()
        {
            switch (RuntimeInformation.OSArchitecture)
            {
                case System.Runtime.InteropServices.Architecture.Arm64: return "ARM64";
                case System.Runtime.InteropServices.Architecture.X86: return "X86";
                default: return "AMD64";
            }
        }

        public bool SupportsProducts(string products)
        {
            if (AnyWindows10.IsMatch(products))
            {
                return true;
            }
            foreach (Match m in Product.Matches(products))
            {
                if (ReleaseBuilds.TryGetValue(m.Groups[1].Value, out var minimum) && minimum <= Build)
                {
                    return true;
                }
            }
            return false;
        }

        public bool SupportsArchitecture(string architecture) =>
            architecture.IndexOf(Architecture, StringComparison.OrdinalIgnoreCase) >= 0;
    }
}

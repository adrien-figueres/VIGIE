using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using Microsoft.Win32;

namespace Vigie.Core
{
    /// <summary>
    /// Inventaire par SetupAPI, la même base que le Gestionnaire de périphériques. Contrairement à WMI, l'énumération voit
    /// aussi les appareils déconnectés, et ses propriétés typées ne dépendent ni de la langue ni d'un format de texte.
    /// </summary>
    public static class DeviceEnumerator
    {
        private const uint DigcfAllClasses = 0x4;
        private const int ErrorNoMoreItems = 259;
        private const int ErrorInsufficientBuffer = 122;
        private const uint TypeString = 0x12, TypeStringList = 0x2012, TypeFileTime = 0x10, TypeBoolean = 0x11, TypeGuid = 0xD;
        private const uint CrSuccess = 0, DnHasProblem = 0x400;

        private static readonly Guid DeviceGroup = new Guid("a45c254e-df1c-4efd-8020-67d146a850e0");
        private static readonly Guid PresenceGroup = new Guid("540b947e-8b40-45bc-a8a2-6a0b894cbda2");
        private static readonly Guid DriverGroup = new Guid("a8b865dd-2e3d-4094-ad97-e593a70c75d6");
        private static readonly Guid InstanceGroup = new Guid("78c34fc8-104a-4aca-9ea4-524d52996e57");

        private static readonly DevPropKey DeviceDesc = new DevPropKey(DeviceGroup, 2);
        private static readonly DevPropKey HardwareIdsKey = new DevPropKey(DeviceGroup, 3);
        private static readonly DevPropKey CompatibleIdsKey = new DevPropKey(DeviceGroup, 4);
        private static readonly DevPropKey Service = new DevPropKey(DeviceGroup, 6);
        private static readonly DevPropKey ClassName = new DevPropKey(DeviceGroup, 9);
        private static readonly DevPropKey ClassGuid = new DevPropKey(DeviceGroup, 10);
        private static readonly DevPropKey DriverKey = new DevPropKey(DeviceGroup, 11);
        private static readonly DevPropKey Manufacturer = new DevPropKey(DeviceGroup, 13);
        private static readonly DevPropKey FriendlyName = new DevPropKey(DeviceGroup, 14);
        private static readonly DevPropKey IsPresent = new DevPropKey(PresenceGroup, 5);
        private static readonly DevPropKey InstanceId = new DevPropKey(InstanceGroup, 256);
        private static readonly DevPropKey DriverDate = new DevPropKey(DriverGroup, 2);
        private static readonly DevPropKey DriverVersionKey = new DevPropKey(DriverGroup, 3);
        private static readonly DevPropKey DriverInf = new DevPropKey(DriverGroup, 5);
        private static readonly DevPropKey MatchingDeviceId = new DevPropKey(DriverGroup, 8);
        private static readonly DevPropKey DriverProvider = new DevPropKey(DriverGroup, 9);

        public static List<DeviceInfo> EnumerateAll()
        {
            var set = SetupDiGetClassDevsW(IntPtr.Zero, null, IntPtr.Zero, DigcfAllClasses);
            if (set == new IntPtr(-1))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Énumération des périphériques impossible.");
            }

            try
            {
                var devices = new List<DeviceInfo>();
                var data = new SpDevInfoData { CbSize = (uint)Marshal.SizeOf<SpDevInfoData>() };
                for (uint index = 0; ; index++)
                {
                    if (!SetupDiEnumDeviceInfo(set, index, ref data))
                    {
                        var error = Marshal.GetLastWin32Error();
                        if (error == ErrorNoMoreItems)
                        {
                            break;
                        }
                        throw new Win32Exception(error, "Lecture de la liste des périphériques interrompue.");
                    }
                    devices.Add(Read(set, ref data));
                }
                return devices;
            }
            finally
            {
                SetupDiDestroyDeviceInfoList(set);
            }
        }

        private static DeviceInfo Read(IntPtr set, ref SpDevInfoData data)
        {
            var instanceId = GetString(set, ref data, InstanceId) ?? "";
            var friendly = GetString(set, ref data, FriendlyName);
            var description = GetString(set, ref data, DeviceDesc);
            return new DeviceInfo
            {
                InstanceId = instanceId,
                Name = friendly ?? description ?? instanceId,
                ClassName = GetString(set, ref data, ClassName) ?? "",
                ClassGuid = GetGuid(set, ref data, ClassGuid),
                Manufacturer = GetString(set, ref data, Manufacturer) ?? "",
                Service = GetString(set, ref data, Service) ?? "",
                IsPresent = GetBoolean(set, ref data, IsPresent),
                ProblemCode = GetProblemCode(data.DevInst),
                HardwareIds = GetStrings(set, ref data, HardwareIdsKey),
                CompatibleIds = GetStrings(set, ref data, CompatibleIdsKey),
                DriverVersion = DriverVersion.TryParse(GetString(set, ref data, DriverVersionKey)),
                DriverDate = GetDate(set, ref data, DriverDate),
                DriverProvider = GetString(set, ref data, DriverProvider) ?? "",
                DriverInf = GetString(set, ref data, DriverInf) ?? "",
                DriverKey = GetString(set, ref data, DriverKey) ?? "",
                MatchingDeviceId = GetString(set, ref data, MatchingDeviceId) ?? "",
            };
        }

        private static byte[] GetBytes(IntPtr set, ref SpDevInfoData data, DevPropKey key, uint expectedType)
        {
            if (SetupDiGetDevicePropertyW(set, ref data, ref key, out _, null, 0, out var size, 0))
            {
                return new byte[0];
            }
            if (Marshal.GetLastWin32Error() != ErrorInsufficientBuffer)
            {
                return null;
            }
            var buffer = new byte[size];
            if (!SetupDiGetDevicePropertyW(set, ref data, ref key, out var type, buffer, size, out _, 0))
            {
                return null;
            }
            return type == expectedType ? buffer : null;
        }

        private static string GetString(IntPtr set, ref SpDevInfoData data, DevPropKey key)
        {
            var bytes = GetBytes(set, ref data, key, TypeString);
            if (bytes == null)
            {
                return null;
            }
            var text = Encoding.Unicode.GetString(bytes).TrimEnd('\0').Trim();
            return text.Length > 0 ? text : null;
        }

        private static string[] GetStrings(IntPtr set, ref SpDevInfoData data, DevPropKey key)
        {
            var bytes = GetBytes(set, ref data, key, TypeStringList);
            return bytes == null ? new string[0] : Encoding.Unicode.GetString(bytes).Split(new[] { '\0' }, StringSplitOptions.RemoveEmptyEntries);
        }

        private static int GetProblemCode(uint devInst) =>
            CM_Get_DevNode_Status(out var status, out var problem, devInst, 0) == CrSuccess && (status & DnHasProblem) != 0 ? (int)problem : 0;

        private static bool GetBoolean(IntPtr set, ref SpDevInfoData data, DevPropKey key)
        {
            var bytes = GetBytes(set, ref data, key, TypeBoolean);
            return bytes != null && bytes.Length >= 1 && bytes[0] != 0;
        }

        private static string GetGuid(IntPtr set, ref SpDevInfoData data, DevPropKey key)
        {
            var bytes = GetBytes(set, ref data, key, TypeGuid);
            return bytes != null && bytes.Length == 16 ? new Guid(bytes).ToString("B") : "";
        }

        private static DateTime? GetDate(IntPtr set, ref SpDevInfoData data, DevPropKey key)
        {
            var bytes = GetBytes(set, ref data, key, TypeFileTime);
            if (bytes == null || bytes.Length != 8)
            {
                return null;
            }
            // La date d'un INF est une date calendaire stockée à minuit UTC : pas de conversion locale.
            try
            {
                return DateTime.FromFileTimeUtc(BitConverter.ToInt64(bytes, 0));
            }
            catch (ArgumentOutOfRangeException)
            {
                return null;
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct DevPropKey
        {
            public Guid Fmtid;
            public uint Pid;
            public DevPropKey(Guid fmtid, uint pid)
            {
                Fmtid = fmtid;
                Pid = pid;
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct SpDevInfoData
        {
            public uint CbSize;
            public Guid ClassGuid;
            public uint DevInst;
            public UIntPtr Reserved;
        }

        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr SetupDiGetClassDevsW(IntPtr classGuid, string enumerator, IntPtr hwndParent, uint flags);

        [DllImport("setupapi.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetupDiEnumDeviceInfo(IntPtr set, uint index, ref SpDevInfoData data);

        [DllImport("setupapi.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetupDiGetDevicePropertyW(IntPtr set, ref SpDevInfoData data, ref DevPropKey key, out uint type, byte[] buffer, uint bufferSize, out uint requiredSize, uint flags);

        [DllImport("setupapi.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetupDiDestroyDeviceInfoList(IntPtr set);

        [DllImport("cfgmgr32.dll")]
        private static extern uint CM_Get_DevNode_Status(out uint status, out uint problemNumber, uint devInst, uint flags);
    }

    public static class SystemInfoReader
    {
        public static SystemSummary Read()
        {
            using var bios = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\BIOS");
            using var os = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion");

            var build = int.TryParse(os?.GetValue("CurrentBuildNumber") as string, out var parsed) ? parsed : Environment.OSVersion.Version.Build;
            var productName = os?.GetValue("ProductName") as string ?? "Windows";
            return new SystemSummary
            {
                Manufacturer = bios?.GetValue("SystemManufacturer") as string ?? "",
                Model = bios?.GetValue("SystemProductName") as string ?? "",
                BoardManufacturer = bios?.GetValue("BaseBoardManufacturer") as string ?? "",
                BoardProduct = bios?.GetValue("BaseBoardProduct") as string ?? "",
                BiosVersion = bios?.GetValue("BIOSVersion") as string ?? "",
                // Le registre garde « Windows 10 » dans ProductName sur Windows 11, seul le build fait foi.
                OsName = build >= 22000 ? productName.Replace("Windows 10", "Windows 11") : productName,
                OsBuild = build,
                OsRevision = os?.GetValue("UBR") as int? ?? 0,
                Architecture = WindowsTarget.CatalogArchitecture(),
            };
        }
    }

    /// <summary>Paquets tiers du magasin de pilotes, y compris ceux qu'aucun appareil n'utilise.</summary>
    public static class DriverStoreReader
    {
        private static readonly Regex Published = new Regex(@"^oem\d+\.inf$", RegexOptions.IgnoreCase);

        public static async Task<List<DriverStorePackage>> ReadAsync(CancellationToken ct)
        {
            var pnputil = Path.Combine(Environment.SystemDirectory, "pnputil.exe");

            // La sortie XML est stable d'une langue à l'autre, mais Windows 10 ne connaît pas /format xml.
            var xml = await Sh.Run(pnputil, "/enum-drivers /format xml", null, ct, Encoding.UTF8).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (xml.Ok && xml.Out.Contains("<?xml"))
            {
                return Parse(xml.Out);
            }

            var text = await Sh.Run(pnputil, "/enum-drivers", null, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (!text.Ok)
            {
                throw new InvalidOperationException("pnputil a renvoyé le code " + text.Code + ".");
            }
            return ParseText(text.Out);
        }

        public static List<DriverStorePackage> Parse(string xml)
        {
            var start = xml.IndexOf("<?xml", StringComparison.Ordinal);
            if (start < 0)
            {
                throw new FormatException("Sortie de pnputil non reconnue.");
            }

            return XDocument.Parse(xml.Substring(start)).Root.Elements("Driver").Select(e =>
            {
                var (date, version) = SplitVersion(e.Element("DriverVersion")?.Value ?? "", false);
                return new DriverStorePackage
                {
                    PublishedName = e.Attribute("DriverName")?.Value ?? "",
                    OriginalName = e.Element("OriginalName")?.Value ?? "",
                    Provider = e.Element("ProviderName")?.Value ?? "",
                    ClassName = e.Element("ClassName")?.Value ?? "",
                    Signer = e.Element("SignerName")?.Value ?? "",
                    Date = date,
                    Version = version,
                };
            }).ToList();
        }

        /// <summary>
        /// Sortie texte : les libellés sont traduits, seul l'ordre des champs est fiable.
        /// L'ancien pnputil n'a ni nom d'origine ni GUID de classe : ils sont repérés à leur forme.
        /// </summary>
        public static List<DriverStorePackage> ParseText(string text)
        {
            var list = new List<DriverStorePackage>();
            var block = new List<string>();

            void Flush()
            {
                if (block.Count >= 4 && Published.IsMatch(block[0]))
                {
                    var i = 1;
                    var original = block[1].EndsWith(".inf", StringComparison.OrdinalIgnoreCase) ? block[i++] : "";
                    var provider = block[i++];
                    var cls = block[i++];
                    if (i < block.Count && block[i].StartsWith("{", StringComparison.Ordinal))
                    {
                        i++;
                    }
                    var (date, version) = i < block.Count ? SplitVersion(block[i++], true) : (null, null);
                    list.Add(new DriverStorePackage
                    {
                        PublishedName = block[0], OriginalName = original, Provider = provider, ClassName = cls,
                        Date = date, Version = version, Signer = i < block.Count ? block[i] : "",
                    });
                }
                block.Clear();
            }

            foreach (var line in text.Split('\n'))
            {
                var colon = line.IndexOf(':');
                if (line.Trim().Length == 0)
                {
                    Flush();
                }
                else if (colon >= 0)
                {
                    block.Add(line.Substring(colon + 1).Trim());
                }
            }
            Flush();
            return list;
        }

        private static (DateTime? Date, DriverVersion Version) SplitVersion(string value, bool localDate)
        {
            var parts = value.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length != 2)
            {
                return (null, DriverVersion.TryParse(value));
            }

            DateTime? date = null;
            if (localDate && DateTime.TryParse(parts[0], CultureInfo.CurrentCulture, DateTimeStyles.None, out var local))
            {
                date = local;
            }
            else if (DateTime.TryParseExact(parts[0], new[] { "MM/dd/yyyy", "dd/MM/yyyy" }, CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
            {
                date = parsed;
            }
            return (date, DriverVersion.TryParse(parts[1]));
        }
    }
}

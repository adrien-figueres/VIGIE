using System;
using System.Collections.Generic;
using System.Linq;

namespace Vigie.Core
{
    /// <summary>
    /// Fabricants reconnaissables sur un réseau local, d'après le préfixe OUI de l'adresse MAC. Table volontairement courte,
    /// limitée aux préfixes sûrs, et locale : aucune MAC ne quitte le poste. Un préfixe absent n'affiche rien plutôt qu'un nom deviné.
    /// </summary>
    public static class MacVendors
    {
        private static readonly Dictionary<string, string> Oui = Build(
            ("Raspberry Pi", "B827EB DCA632 E45F01 D83ADD 2CCF67"),
            ("Philips Hue", "001788"),
            ("Synology", "001132"),
            ("Realtek", "00E04C"),
            ("Microsoft Hyper-V", "00155D"),
            ("VMware", "000569 000C29 005056"),
            ("VirtualBox", "080027"),
            ("QEMU / KVM", "525400"));

        private static Dictionary<string, string> Build(params (string Name, string Prefixes)[] rows)
        {
            var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var r in rows)
            {
                foreach (var p in r.Prefixes.Split(' '))
                {
                    d[p] = r.Name;
                }
            }
            return d;
        }

        private static string Hex(string mac) => new string((mac ?? "").Where(Uri.IsHexDigit).ToArray());

        /// <summary>Bit « administrée localement » : Windows, Android et iOS tirent ainsi des MAC aléatoires par réseau.</summary>
        public static bool IsPrivate(string mac)
        {
            var h = Hex(mac);
            return h.Length == 12 && (Convert.ToInt32(h.Substring(0, 2), 16) & 2) != 0;
        }

        public static string Lookup(string mac)
        {
            var h = Hex(mac);
            if (h.Length != 12)
            {
                return "";
            }
            if (Oui.TryGetValue(h.Substring(0, 6), out var name))
            {
                return name;
            }
            return IsPrivate(mac) ? "MAC privée" : "";
        }
    }
}

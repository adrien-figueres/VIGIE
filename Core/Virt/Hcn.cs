using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;

namespace Vigie.Core.Virt
{
    public sealed class HcnNetwork
    {
        public Guid Id;
        public string Name, Type;
        public Cidr? Subnet;
        public bool Dhcp, OwnSwitch;
    }

    /// <summary>
    /// Host Compute Network, le service qui sert au Default Switch. Un réseau ICS est le seul moyen d'avoir DHCP, DNS et NAT
    /// sans service Vigie ni UAC. Windows le rend non persistant quels que soient les drapeaux : il disparaît au redémarrage
    /// et <see cref="VmNet.Restore"/> le recrée sous le même GUID, auquel les cartes réseau des VM restent attachées.
    /// </summary>
    internal static class Hcn
    {
        private const int DnsProxy = 1, DhcpServer = 2;
        // Sans lui, le réseau se greffe sur le commutateur du Default Switch. 0x100 donnerait aussi un commutateur dédié, mais avec
        // le filtre VFP du pare-feu Hyper-V de WSL, qui ne laisse passer aucune trame des VM : DHCP sans réponse.
        private const int OwnSwitchFlag = 0x20;

        [DllImport("computenetwork.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern int HcnEnumerateNetworks(string query, out IntPtr networks, out IntPtr error);

        [DllImport("computenetwork.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern int HcnOpenNetwork(ref Guid id, out IntPtr network, out IntPtr error);

        [DllImport("computenetwork.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern int HcnQueryNetworkProperties(IntPtr network, string query, out IntPtr properties, out IntPtr error);

        [DllImport("computenetwork.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern int HcnCreateNetwork(ref Guid id, string settings, out IntPtr network, out IntPtr error);

        [DllImport("computenetwork.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern int HcnDeleteNetwork(ref Guid id, out IntPtr error);

        [DllImport("computenetwork.dll", ExactSpelling = true)]
        private static extern int HcnCloseNetwork(IntPtr network);

        private static string Take(IntPtr p)
        {
            if (p == IntPtr.Zero)
            {
                return null;
            }
            var s = Marshal.PtrToStringUni(p);
            Marshal.FreeCoTaskMem(p);
            return s;
        }

        /// <summary>Texte d'une erreur HCN, qui arrive en JSON quand le service a pu la détailler.</summary>
        private static string Why(int hr, string record)
        {
            var row = Json.ToRows(record).FirstOrDefault();
            return "0x" + hr.ToString("X8") + " " + (row?.S("Error") ?? record);
        }

        public static List<HcnNetwork> List()
        {
            var list = new List<HcnNetwork>();
            try
            {
                var hr = HcnEnumerateNetworks(null, out var ids, out var err);
                Take(err);
                if (hr != 0)
                {
                    return list;
                }
                foreach (var text in Json.Strings(Json.Read<object>(Take(ids) ?? "[]")))
                {
                    if (Guid.TryParse(text, out var id) && Query(id) is HcnNetwork n)
                    {
                        list.Add(n);
                    }
                }
            }
            catch (Exception ex) when (ex is DllNotFoundException || ex is EntryPointNotFoundException) { }
            return list;
        }

        private static HcnNetwork Query(Guid id)
        {
            if (HcnOpenNetwork(ref id, out var handle, out var err) != 0)
            {
                Take(err);
                return null;
            }
            try
            {
                if (HcnQueryNetworkProperties(handle, null, out var props, out err) != 0)
                {
                    Take(err);
                    return null;
                }
                var text = Take(props);
                return text == null ? null : Parse(id, Json.Read<Dictionary<string, object>>(text));
            }
            finally
            {
                HcnCloseNetwork(handle);
            }
        }

        internal static HcnNetwork Parse(Guid id, Dictionary<string, object> o)
        {
            var n = new HcnNetwork { Id = id, Name = Text(o, "Name"), Type = Text(o, "Type") };
            if (Cidr.TryParse(Text(First(o, "Subnets"), "AddressPrefix"), out var c))
            {
                n.Subnet = c;
            }
            n.OwnSwitch = o.TryGetValue("SwitchGuid", out var sw) && Guid.TryParse(sw as string, out var g) && g == id;
            if (o.TryGetValue("Resources", out var res) && res is Dictionary<string, object> r
                && r.TryGetValue("Allocators", out var all) && all is IEnumerable e)
            {
                n.Dhcp = e.OfType<Dictionary<string, object>>().Any(a => true.Equals(a.TryGetValue("Dhcp", out var v) ? v : null));
            }
            return n;
        }

        private static string Text(Dictionary<string, object> o, string key) => o != null && o.TryGetValue(key, out var v) ? v as string : null;

        private static Dictionary<string, object> First(Dictionary<string, object> o, string key) =>
            o.TryGetValue(key, out var v) && v is IEnumerable e ? e.OfType<Dictionary<string, object>>().FirstOrDefault() : null;

        /// <summary>Message d'erreur, ou null si le réseau existe. Le JSON passe par le sérialiseur : un nom n'y entre jamais par concaténation.</summary>
        public static string Create(Guid id, string name, Cidr subnet)
        {
            var settings = Json.Write(new
            {
                SchemaVersion = new { Major = 2, Minor = 0 },
                Name = name,
                Type = "ICS",
                Flags = DnsProxy | DhcpServer | OwnSwitchFlag,
                Ipams = new[]
                {
                    new
                    {
                        Type = "Static",
                        Subnets = new[]
                        {
                            new
                            {
                                IpAddressPrefix = subnet.ToString(),
                                Routes = new[] { new { NextHop = subnet.Gateway, DestinationPrefix = "0.0.0.0/0" } }
                            }
                        }
                    }
                }
            });
            try
            {
                var hr = HcnCreateNetwork(ref id, settings, out var handle, out var err);
                var record = Take(err);
                if (hr != 0)
                {
                    return Why(hr, record);
                }
                HcnCloseNetwork(handle);
                return null;
            }
            catch (Exception ex) when (ex is DllNotFoundException || ex is EntryPointNotFoundException)
            {
                return "Service HCN absent : Windows 10 1809 ou plus récent requis.";
            }
        }

        public static string Delete(Guid id)
        {
            try
            {
                var hr = HcnDeleteNetwork(ref id, out var err);
                var record = Take(err);
                return hr == 0 ? null : Why(hr, record);
            }
            catch (Exception ex) when (ex is DllNotFoundException || ex is EntryPointNotFoundException)
            {
                return "Service HCN absent.";
            }
        }
    }
}

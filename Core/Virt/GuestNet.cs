using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Vigie.Core.Virt
{
    public enum NetManager { Unknown, NetworkManager, Netplan, Networkd, Ifupdown }

    public sealed class GuestIface
    {
        public string Name, Mac;
        public List<string> Addrs = new List<string>();
    }

    /// <summary>Configuration réseau lue dans un invité Linux. Tout vient d'une machine qui peut être hostile : affiché, jamais recopié dans un script.</summary>
    public sealed class GuestNetState
    {
        public bool Read, CanRoot;
        public string Problem;
        public NetManager Manager;
        public List<GuestIface> Ifaces = new List<GuestIface>();
        public string DefaultDev;

        public GuestIface ByMac(string mac) => Ifaces.FirstOrDefault(i => VmNet.NormalizeMac(i.Mac) == VmNet.NormalizeMac(mac));

        public string ManagerText => Manager switch
        {
            NetManager.NetworkManager => "NetworkManager",
            NetManager.Netplan => "Netplan",
            NetManager.Networkd => "systemd-networkd",
            NetManager.Ifupdown => "ifupdown (/etc/network/interfaces)",
            _ => "inconnu"
        };
    }

    /// <summary>Adresse voulue pour une carte d'invité : DHCP, ou adresse fixe avec passerelle et DNS facultatifs.</summary>
    public sealed class GuestIp
    {
        public bool Dhcp;
        public uint Ip, Gateway;
        public int Bits;
        public List<uint> Dns = new List<uint>();

        public string Text => Dhcp ? "DHCP" : Cidr.Format(Ip) + "/" + Bits + (Gateway != 0 ? " via " + Cidr.Format(Gateway) : "");

        /// <summary>Message d'erreur, ou null. Une passerelle ou un DNS sont facultatifs : une seconde carte n'en veut souvent pas, sinon elle volerait la route par défaut.</summary>
        public string Check(Cidr? net)
        {
            if (Dhcp)
            {
                return null;
            }
            if (Bits < 8 || Bits > 30)
            {
                return "Préfixe refusé : de /8 à /30.";
            }
            var mine = new Cidr(Ip, Bits);
            if (Ip == mine.Addr || Ip == (mine.Addr | ~Mask(Bits)))
            {
                return "Adresse de réseau ou de diffusion : choisissez une adresse d'hôte.";
            }
            if (!mine.IsPrivateRange)
            {
                return "Adresse publique refusée : elle masquerait un vrai site pour la VM.";
            }
            if (net is Cidr c && !c.Contains(Ip))
            {
                return Cidr.Format(Ip) + " n'est pas dans la plage du réseau, " + c + ".";
            }
            if (net is Cidr g && Ip == g.Addr + 1)
            {
                return "C'est l'adresse de la passerelle de Windows sur ce réseau.";
            }
            if (Gateway != 0 && !mine.Contains(Gateway))
            {
                return "La passerelle doit être dans la même plage que l'adresse.";
            }
            if (Gateway == Ip)
            {
                return "La passerelle ne peut pas être la VM elle-même.";
            }
            return null;
        }

        private static uint Mask(int bits) => bits == 0 ? 0 : uint.MaxValue << (32 - bits);
    }

    /// <summary>
    /// Adresse d'une carte d'invité Linux, réglée par SSH. Logique pure : les scripts se testent sans VM.
    /// Le réglage tourne détaché, car changer l'adresse de la carte qui porte SSH coupe la session au milieu du script,
    /// et une garde rétablit l'ancienne configuration au bout de deux minutes si Vigie ne revient pas la confirmer.
    /// </summary>
    public static class GuestNet
    {
        public const int GuardSeconds = 120;
        private const string Dir = "/var/lib/vigie/net";
        private static readonly Regex TokenRx = new Regex(@"^[0-9a-f]{8}\z", RegexOptions.Compiled);
        private static readonly Regex MacRx = new Regex(@"^[0-9a-f]{2}(:[0-9a-f]{2}){5}\z", RegexOptions.Compiled | RegexOptions.IgnoreCase);

        public const string ProbeScript =
            "for i in /sys/class/net/*; do n=${i##*/}; [ \"$n\" = lo ] && continue; [ -e \"$i/device\" ] || continue; echo \"L|$n|$(cat \"$i/address\" 2>/dev/null)\"; done\n" +
            "ip -o -4 addr show 2>/dev/null | awk '{print \"A|\"$2\"|\"$4}'\n" +
            "ip route show default 2>/dev/null | awk '{for(i=1;i<NF;i++) if($i==\"dev\") print \"R|\"$(i+1)}' | head -n 1\n" +
            "if command -v nmcli >/dev/null 2>&1 && nmcli -t -f RUNNING general 2>/dev/null | grep -q running; then echo 'M|nm'\n" +
            "elif ls /etc/netplan/*.yaml >/dev/null 2>&1 && command -v netplan >/dev/null 2>&1; then echo 'M|netplan'\n" +
            "elif [ -d /run/systemd/netif ] && systemctl is-active --quiet systemd-networkd 2>/dev/null; then echo 'M|networkd'\n" +
            "elif [ -f /etc/network/interfaces ] && command -v ifup >/dev/null 2>&1; then echo 'M|ifupdown'\n" +
            "fi\n" +
            "[ \"$(id -u)\" = 0 ] && echo 'P|root' || { sudo -n true 2>/dev/null && echo 'P|sudo' || echo 'P|none'; }\n";

        public static GuestNetState Parse(string output)
        {
            var s = new GuestNetState();

            foreach (var raw in (output ?? "").Split('\n').Take(400))
            {
                var f = raw.Trim().Split('|');
                if (f.Length < 2)
                {
                    continue;
                }
                switch (f[0])
                {
                    case "L":
                        if (f.Length >= 3 && DockerProbe.IsValidIface(f[1]) && MacRx.IsMatch(f[2]) && s.Ifaces.All(i => i.Name != f[1]))
                        {
                            s.Ifaces.Add(new GuestIface { Name = f[1], Mac = f[2] });
                        }
                        break;
                    case "A":
                        var iface = s.Ifaces.FirstOrDefault(i => i.Name == f[1]);
                        if (iface != null && f.Length >= 3 && Cidr.TryParse(f[2], out _) && iface.Addrs.Count < 8)
                        {
                            iface.Addrs.Add(f[2]);
                        }
                        break;
                    case "R":
                        if (DockerProbe.IsValidIface(f[1]))
                        {
                            s.DefaultDev = f[1];
                        }
                        break;
                    case "M":
                        s.Manager = f[1] switch
                        {
                            "nm" => NetManager.NetworkManager,
                            "netplan" => NetManager.Netplan,
                            "networkd" => NetManager.Networkd,
                            "ifupdown" => NetManager.Ifupdown,
                            _ => NetManager.Unknown
                        };
                        break;
                    case "P":
                        s.CanRoot = f[1] == "root" || f[1] == "sudo";
                        break;
                }
            }
            s.Read = true;
            return s;
        }

        /// <summary>Le script voyage en base64, sans guillemet : la ligne de commande Windows de ssh l'encadre déjà de guillemets doubles.</summary>
        public static string Remote(string script, bool root) =>
            "echo " + Convert.ToBase64String(new UTF8Encoding(false).GetBytes(script)) + " | base64 -d | " + (root ? "if [ $(id -u) = 0 ]; then sh; else sudo -n sh; fi" : "sh");

        public static string NewToken()
        {
            var b = new byte[4];
            using (var rng = RandomNumberGenerator.Create())
            {
                rng.GetBytes(b);
            }
            return BitConverter.ToString(b).Replace("-", "").ToLowerInvariant();
        }

        public static string ConfirmScript(string token)
        {
            if (!TokenRx.IsMatch(token ?? ""))
            {
                throw new ArgumentException("Jeton refusé.");
            }
            return "touch " + Dir + "/ok-" + token + " && echo VIGIE_KEPT";
        }

        /// <summary>Script de lancement : sauvegarde, réglage détaché puis garde. Seules des valeurs contrôlées y entrent.</summary>
        public static string ApplyScript(NetManager m, string iface, GuestIp ip, string token)
        {
            if (!DockerProbe.IsValidIface(iface))
            {
                throw new ArgumentException("Interface refusée.");
            }
            if (!TokenRx.IsMatch(token ?? ""))
            {
                throw new ArgumentException("Jeton refusé.");
            }
            if (ip == null || ip.Check(null) != null)
            {
                throw new ArgumentException("Adresse refusée.");
            }

            string save, apply, restore;
            switch (m)
            {
                case NetManager.NetworkManager:
                    Nm(iface, ip, out save, out apply, out restore);
                    break;
                case NetManager.Netplan:
                    Netplan(iface, ip, out save, out apply, out restore);
                    break;
                case NetManager.Networkd:
                    Networkd(iface, ip, out save, out apply, out restore);
                    break;
                case NetManager.Ifupdown:
                    Ifupdown(iface, ip, out save, out apply, out restore);
                    break;
                default: throw new ArgumentException("Gestionnaire de réseau de l'invité non reconnu.");
            }

            var b = new StringBuilder();
            b.Append("set -e\numask 077\nD=").Append(Dir).Append("\nT=").Append(token).Append("\nIF=").Append(iface).Append('\n');
            b.Append("mkdir -p $D\nrm -f $D/ok-$T\n");
            b.Append(save);
            b.Append("cat > $D/job-$T.sh <<'VIGIE_EOF'\nD=").Append(Dir).Append("\nT=").Append(token).Append("\nIF=").Append(iface).Append("\nsleep 2\n").Append(apply).Append("VIGIE_EOF\n");
            b.Append("cat > $D/guard-$T.sh <<'VIGIE_EOF'\nD=").Append(Dir).Append("\nT=").Append(token).Append("\nIF=").Append(iface)
                .Append("\n[ -e $D/ok-$T ] && { rm -f $D/*-$T*; exit 0; }\n").Append(restore).Append("rm -f $D/*-$T*\nVIGIE_EOF\n");
            // systemd-run détache vraiment du service SSH, qui tuerait sinon le groupe de la session en coupant la connexion.
            b.Append("if command -v systemd-run >/dev/null 2>&1 && [ -d /run/systemd/system ]; then\n")
             .Append("  systemd-run --quiet --unit=vigie-net-$T /bin/sh $D/job-$T.sh\n")
             .Append("  systemd-run --quiet --unit=vigie-guard-$T --on-active=").Append(GuardSeconds).Append(" /bin/sh $D/guard-$T.sh\n")
             .Append("else\n")
             .Append("  nohup /bin/sh -c \"/bin/sh $D/job-$T.sh; sleep ").Append(GuardSeconds).Append("; /bin/sh $D/guard-$T.sh\" >/dev/null 2>&1 &\n")
             .Append("fi\necho VIGIE_STARTED\n");
            return b.ToString();
        }

        private static string Dns(GuestIp ip, string sep) => string.Join(sep, ip.Dns.Select(Cidr.Format));

        // Le profil est désigné par la carte et non par son nom, libre : sa valeur ne quitte jamais l'invité, elle passe par un fichier.
        private static void Nm(string iface, GuestIp ip, out string save, out string apply, out string restore)
        {
            save =
                "C=$(nmcli -g GENERAL.CONNECTION device show $IF 2>/dev/null | head -n 1)\n" +
                "if [ -z \"$C\" ]; then printf 'vigie-%s' $IF > $D/nm-con-$T; touch $D/nm-new-$T\n" +
                "else printf '%s' \"$C\" > $D/nm-con-$T\n" +
                "  for k in method addresses gateway dns; do nmcli -g ipv4.$k connection show \"$C\" > $D/nm-$k-$T 2>/dev/null || : > $D/nm-$k-$T; done\n" +
                "fi\n";
            var settings = ip.Dhcp
                ? "ipv4.method auto ipv4.addresses '' ipv4.gateway '' ipv4.dns ''"
                : "ipv4.method manual ipv4.addresses " + Cidr.Format(ip.Ip) + "/" + ip.Bits + " ipv4.gateway '" + (ip.Gateway != 0 ? Cidr.Format(ip.Gateway) : "") + "' ipv4.dns '" + Dns(ip, ",") + "'";
            apply =
                "C=$(cat $D/nm-con-$T)\n" +
                "if [ -e $D/nm-new-$T ]; then nmcli connection add type ethernet ifname $IF con-name \"$C\" " + settings + "\n" +
                "else nmcli connection modify \"$C\" " + settings + "\nfi\n" +
                "nmcli connection up \"$C\"\n";
            restore =
                "C=$(cat $D/nm-con-$T)\n" +
                "if [ -e $D/nm-new-$T ]; then nmcli connection delete \"$C\"\n" +
                "else nmcli connection modify \"$C\" ipv4.method \"$(cat $D/nm-method-$T)\" ipv4.addresses \"$(cat $D/nm-addresses-$T)\" ipv4.gateway \"$(cat $D/nm-gateway-$T)\" ipv4.dns \"$(cat $D/nm-dns-$T)\"\n" +
                "  nmcli connection up \"$C\"\nfi\n";
        }

        // Fichier trié après celui de cloud-init : Netplan fusionne, et la carte garde le même identifiant que dans le fichier d'origine.
        private static void Netplan(string iface, GuestIp ip, out string save, out string apply, out string restore)
        {
            const string file = "/etc/netplan/90-vigie-$IF.yaml";
            save = "[ -e " + file + " ] && cp -p " + file + " $D/np-$T || :\n";
            var y = new StringBuilder("network:\n  version: 2\n  ethernets:\n    " + iface + ":\n");
            if (ip.Dhcp)
            {
                y.Append("      dhcp4: true\n");
            }
            else
            {
                y.Append("      dhcp4: false\n      addresses: [" + Cidr.Format(ip.Ip) + "/" + ip.Bits + "]\n");
                if (ip.Gateway != 0)
                {
                    y.Append("      routes:\n        - to: default\n          via: " + Cidr.Format(ip.Gateway) + "\n");
                }
                if (ip.Dns.Count > 0)
                {
                    y.Append("      nameservers:\n        addresses: [" + Dns(ip, ", ") + "]\n");
                }
            }
            apply = "cat > " + file + " <<'VIGIE_YAML'\n" + y + "VIGIE_YAML\nchmod 600 " + file + "\nnetplan apply\n";
            restore = "if [ -e $D/np-$T ]; then cp -p $D/np-$T " + file + "; else rm -f " + file + "; fi\nnetplan apply\n";
        }

        // 05 passe devant les fichiers 10-netplan-* générés dans /run : systemd-networkd prend le premier qui correspond.
        private static void Networkd(string iface, GuestIp ip, out string save, out string apply, out string restore)
        {
            const string file = "/etc/systemd/network/05-vigie-$IF.network";
            save = "[ -e " + file + " ] && cp -p " + file + " $D/nd-$T || :\n";
            var n = new StringBuilder("[Match]\nName=" + iface + "\n\n[Network]\n");
            if (ip.Dhcp)
            {
                n.Append("DHCP=ipv4\n");
            }
            else
            {
                n.Append("Address=" + Cidr.Format(ip.Ip) + "/" + ip.Bits + "\n");
                if (ip.Gateway != 0)
                {
                    n.Append("Gateway=" + Cidr.Format(ip.Gateway) + "\n");
                }
                foreach (var d in ip.Dns)
                {
                    n.Append("DNS=" + Cidr.Format(d) + "\n");
                }
            }
            const string reload = "networkctl reload 2>/dev/null && networkctl reconfigure $IF 2>/dev/null || systemctl restart systemd-networkd\n";
            apply = "cat > " + file + " <<'VIGIE_ND'\n" + n + "VIGIE_ND\nchmod 644 " + file + "\n" + reload;
            restore = "if [ -e $D/nd-$T ]; then cp -p $D/nd-$T " + file + "; else rm -f " + file + "; fi\n" + reload;
        }

        /// <summary>Retire de interfaces les lignes auto et le bloc iface de la carte, puis ajoute le nouveau bloc. Testé avec l'awk de BusyBox (Alpine).</summary>
        internal const string StripAwk =
            "awk -v i=\"$IF\" '" +
            "/^(auto|allow-hotplug)[ \\t]/ { o=$1; k=0; for (j = 2; j <= NF; j++) if ($j != i) { o = o \" \" $j; k++ }; if (k) print o; s = 0; next } " +
            "/^iface[ \\t]/ { s = ($2 == i); if (!s) print; next } " +
            "/^(mapping|source|source-directory|allow-[a-z]+)[ \\t]/ { s = 0; print; next } " +
            "{ if (!s) print }'";

        private static void Ifupdown(string iface, GuestIp ip, out string save, out string apply, out string restore)
        {
            save = "cp -p /etc/network/interfaces $D/if-$T\n" +
                   "[ -L /etc/resolv.conf ] || cp -p /etc/resolv.conf $D/rc-$T 2>/dev/null || :\n";
            var stanza = new StringBuilder("\nauto " + iface + "\n");
            if (ip.Dhcp)
            {
                stanza.Append("iface " + iface + " inet dhcp\n");
            }
            else
            {
                var mask = ip.Bits == 0 ? 0 : uint.MaxValue << (32 - ip.Bits);
                stanza.Append("iface " + iface + " inet static\n    address " + Cidr.Format(ip.Ip) + "\n    netmask " + Cidr.Format(mask) + "\n");
                if (ip.Gateway != 0)
                {
                    stanza.Append("    gateway " + Cidr.Format(ip.Gateway) + "\n");
                }
            }
            var dns = !ip.Dhcp && ip.Dns.Count > 0
                ? "[ -L /etc/resolv.conf ] || printf '" + string.Concat(ip.Dns.Select(d => "nameserver " + Cidr.Format(d) + "\\n")) + "' > /etc/resolv.conf\n"
                : "";
            // ifdown peut se croire sans rien à faire et laisser l'adresse : la purge la retire dans tous les cas.
            apply =
                "ifdown $IF 2>/dev/null; ip addr flush dev $IF 2>/dev/null || :\n" +
                StripAwk + " $D/if-$T > $D/if-new-$T\n" +
                "cat >> $D/if-new-$T <<'VIGIE_IF'\n" + stanza + "VIGIE_IF\n" +
                "cat $D/if-new-$T > /etc/network/interfaces\n" + dns +
                "ifup $IF\n";
            restore =
                "ifdown $IF 2>/dev/null; ip addr flush dev $IF 2>/dev/null || :\n" +
                "cat $D/if-$T > /etc/network/interfaces\n" +
                "[ -e $D/rc-$T ] && cat $D/rc-$T > /etc/resolv.conf\n" +
                "ifup $IF\n";
        }

        /// <summary>Lignes à saisir à la main, pour un invité que Vigie ne peut pas joindre ou un système non reconnu.</summary>
        public static string Manual(string iface, GuestIp ip)
        {
            iface = DockerProbe.IsValidIface(iface) ? iface : "eth1";
            if (ip.Dhcp)
            {
                return "Linux   : sudo dhclient " + iface + "   (ou : sudo udhcpc -i " + iface + ")";
            }
            var b = new StringBuilder();
            b.AppendLine("Linux   : sudo ip addr add " + Cidr.Format(ip.Ip) + "/" + ip.Bits + " dev " + iface + " && sudo ip link set " + iface + " up");
            if (ip.Gateway != 0)
            {
                b.AppendLine("          sudo ip route replace default via " + Cidr.Format(ip.Gateway));
            }
            b.Append("Windows : New-NetIPAddress -InterfaceAlias Ethernet -IPAddress " + Cidr.Format(ip.Ip) + " -PrefixLength " + ip.Bits
                + (ip.Gateway != 0 ? " -DefaultGateway " + Cidr.Format(ip.Gateway) : ""));
            return b.ToString();
        }
    }
}

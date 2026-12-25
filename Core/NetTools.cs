using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Management;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Security;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Vigie.Core
{
    // ---------- Modèles ----------

    public sealed class NicInfo
    {
        public string Id { get; set; }             // GUID de l'interface
        public string Name { get; set; }           // alias Windows (« Ethernet »)
        public string Description { get; set; }
        public string Kind { get; set; }
        public string State { get; set; }
        public string Level { get; set; }          // Good / Warn / Off, pour la pastille
        public string Mac { get; set; }
        public long Speed { get; set; }
        public bool IsVirtual { get; set; }
        public bool IsWifi { get; set; }
        public bool Up { get; set; }
        public bool Disabled { get; set; }
        public int IfIndex { get; set; }
        public int Mtu { get; set; }
        public bool Dhcp { get; set; }
        public string DhcpServer { get; set; } = "";
        public DateTime? LeaseObtained { get; set; }
        public DateTime? LeaseExpires { get; set; }
        public List<string> V4 { get; } = new List<string>();     // adresses seules
        public List<string> V4Masks { get; } = new List<string>();
        public List<int> V4Prefix { get; } = new List<int>();
        public List<string> V6 { get; } = new List<string>();
        public List<string> Gateways { get; } = new List<string>();
        public List<string> Dns { get; } = new List<string>();
        internal NetworkInterface Native;

        public string SpeedText => Speed <= 0 ? "" : Speed >= 1_000_000_000
            ? (Speed / 1e9).ToString("0.#", CultureInfo.CurrentCulture) + " Gb/s"
            : (Speed / 1e6).ToString("0.#", CultureInfo.CurrentCulture) + " Mb/s";

        public string Line => string.Join(" · ", new[] { Kind, State, SpeedText }.Where(s => !string.IsNullOrEmpty(s)));
        public string MacText => string.IsNullOrEmpty(Mac) ? "MAC inconnue" : Mac;
        public string Gateway4 => Gateways.FirstOrDefault(g => g.IndexOf(':') < 0) ?? "";
    }

    public sealed class WifiInfo
    {
        public string Name = "", Ssid = "", Bssid = "", Signal = "", Channel = "", Radio = "", RxRate = "", TxRate = "", Auth = "", State = "";
    }

    public sealed class NetSubnet
    {
        public uint Network;
        public int Prefix;
        public string OwnIp, Alias;
        public bool Reduced;     // masque réel plus large que /22, ramené au /24 du poste
        public int RealPrefix;
        public string Cidr => NetTools.ToIp(Network) + "/" + Prefix;
        public int HostCount => NetTools.Hosts(Network, Prefix).Count();
        public string Label => Cidr + " · " + Alias + (Reduced ? " (réduit au /24, masque réel /" + RealPrefix + ")" : "");
        public override string ToString() => Label;
    }

    public sealed class LanHost : INotifyPropertyChanged
    {
        private string _name = "", _mac = "", _latency = "", _ports = "", _services = "", _role = "", _roleNote = "";
        public uint Key { get; set; }
        public string Ip { get; set; }
        public string Name
        {
            get => _name;
            set
            {
                _name = value;
                Raise(nameof(Name));
                Raise(nameof(Title));
            }
        }
        public string Mac
        {
            get => _mac;
            set
            {
                _mac = value;
                Raise(nameof(Mac));
                Raise(nameof(Vendor));
                Raise(nameof(Sub));
                Raise(nameof(Glyph));
            }
        }
        public string Latency
        {
            get => _latency;
            set
            {
                _latency = value;
                Raise(nameof(Latency));
            }
        }
        public string Ports
        {
            get => _ports;
            set
            {
                _ports = value;
                Raise(nameof(Ports));
            }
        }
        public string Services
        {
            get => _services;
            private set
            {
                _services = value;
                Raise(nameof(Services));
            }
        }
        public string Role
        {
            get => _role;
            private set
            {
                _role = value;
                Raise(nameof(Role));
                Raise(nameof(Sub));
                Raise(nameof(Glyph));
            }
        }
        public string RoleNote => _roleNote;
        public long? Rtt { get; set; }
        public int Ttl { get; set; }
        public bool Mine { get; set; }
        public bool Gateway { get; set; }
        public HashSet<int> OpenPorts;   // null tant que l'hôte n'a pas été scanné

        public string Title => Mine ? Environment.MachineName : _name.Length > 0 ? _name : "Sans nom";
        public string Vendor => MacVendors.Lookup(_mac);
        public string Kind => Mine ? "Ce poste" : Gateway ? "Passerelle" : _role.Length > 0 ? _role : MacVendors.IsPrivate(_mac) ? "Mobile ou machine virtuelle" : "Appareil";
        public string Sub => Kind + (Vendor.Length > 0 && Vendor != "MAC privée" ? " · " + Vendor : "");
        public long RttKey => Rtt ?? long.MaxValue;
        public string LatencyTone => Rtt == null ? "" : Rtt <= 10 ? "Good" : Rtt <= 100 ? "Warn" : "Bad";

        /// <summary>Déduit du TTL initial, qui ne baisse pas sur un même segment. Indice seulement.</summary>
        public string Os => Ttl == 0 ? "" : Ttl <= 64 ? "Linux, Android, iOS ou macOS (probable)" : Ttl <= 128 ? "Windows (probable)" : "Équipement réseau (probable)";

        public string Glyph => Mine ? "\uE977" : Gateway ? "\uE968" : _role == "Imprimante" ? "\uE749" : _role == "Poste Windows" ? "\uE7F4" : _role == "Partage de fichiers" ? "\uEDA2"
            : MacVendors.IsPrivate(_mac) ? "\uE8EA" : "\uE703";

        public void SetPorts(IReadOnlyCollection<PortResult> scan)
        {
            var open = scan.Where(p => p.Open).OrderBy(p => p.Port).ToList();
            OpenPorts = new HashSet<int>(open.Select(p => p.Port));
            Ports = string.Join(", ", open.Select(p => p.Port));
            Services = string.Join(" · ", open.Select(p => p.Service));
            _roleNote = NetTools.GuessRole(scan);
            Role = NetTools.ShortRole(OpenPorts);
        }

        public event PropertyChangedEventHandler PropertyChanged;
        private void Raise(string n) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(n));
    }

    public sealed class PortResult
    {
        public int Port { get; set; }
        public string Service { get; set; }
        public bool Open { get; set; }
        public string Text => Open ? "Ouvert" : "Fermé ou filtré";
    }

    public sealed class TraceHop
    {
        public int Hop { get; set; }
        public string Address { get; set; }
        public string Name { get; set; }
        public long? Rtt { get; set; }
        public double Ratio { get; set; }
        public string RttText => Rtt.HasValue ? Rtt + " ms" : "pas de réponse";
    }

    public sealed class DnsAnswer
    {
        public string Server { get; set; }
        public string Label { get; set; }
        public string Text { get; set; }
        public List<string> Ips = new List<string>();
        public bool Failed;
    }

    public sealed class ConnRow : INotifyPropertyChanged
    {
        private string _state, _process;
        public string Key { get; set; }
        public string Proto { get; set; }
        public string Local { get; set; }
        public string Remote { get; set; }
        public int Pid { get; set; }
        public bool Listening { get; set; }
        public bool Established { get; set; }
        public int LocalPort { get; set; }
        public string State
        {
            get => _state;
            set
            {
                if (_state == value)
                {
                    return;
                }
                _state = value;
                Raise(nameof(State));
            }
        }
        public string Process
        {
            get => _process;
            set
            {
                if (_process == value)
                {
                    return;
                }
                _process = value;
                Raise(nameof(Process));
            }
        }
        public event PropertyChangedEventHandler PropertyChanged;
        private void Raise(string n) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(n));
    }

    /// <summary>Statistiques d'un ping continu sur une fenêtre glissante.</summary>
    public sealed class PingSeries
    {
        public const int Length = 60;
        public readonly double[] Values = new double[Length];
        public int Sent, Lost;
        public long Min = long.MaxValue, Max;
        private long _sum, _deltaSum, _prev = -1;
        private int _ok, _deltas;

        public void Add(long? ms)
        {
            Sent++;
            Array.Copy(Values, 1, Values, 0, Length - 1);
            if (ms == null)
            {
                Lost++;
                // Une perte doit se voir : pic en haut de courbe plutôt qu'un zéro qui ressemblerait à une excellente latence.
                Values[Length - 1] = Math.Max(50, Max);
                return;
            }
            var v = ms.Value;
            Values[Length - 1] = v;
            _ok++;
            _sum += v;
            if (v < Min)
            {
                Min = v;
            }
            if (v > Max)
            {
                Max = v;
            }
            if (_prev >= 0)
            {
                _deltaSum += Math.Abs(v - _prev);
                _deltas++;
            }
            _prev = v;
        }

        public double Avg => _ok == 0 ? 0 : (double)_sum / _ok;
        public double Jitter => _deltas == 0 ? 0 : (double)_deltaSum / _deltas;
        public double LossRatio => Sent == 0 ? 0 : (double)Lost / Sent;
        public string StatsText => _ok == 0 ? (Sent == 0 ? "En attente…" : "Aucune réponse")
            : "min " + Min + " · moy " + Avg.ToString("0.#", CultureInfo.CurrentCulture) + " · max " + Max + " ms";
        public string LossText => "perte " + Fmt.Pct(LossRatio) + " · gigue " + Jitter.ToString("0.#", CultureInfo.CurrentCulture) + " ms · " + Sent + " env.";
    }

    // ---------- Scripts de configuration ----------

    /// <summary>
    /// Scripts PowerShell de configuration réseau. Toutes les valeurs passent par Q ou sont validées avant :
    /// aucune chaîne utilisateur n'atteint un script sans échappement.
    /// </summary>
    public static class NetCmd
    {
        // PowerShell traite aussi les apostrophes typographiques comme des délimiteurs : il faut les doubler également.
        public static string Q(string s) => "'" + Regex.Replace(s ?? "", "['‘’‚‛]", "$0$0") + "'";

        private static string A(string alias) => "$a=" + Q(alias) + ";";

        public static string SetDhcp(string alias) =>
            A(alias) + "& netsh interface ipv4 set address \"name=$a\" source=dhcp;exit $LASTEXITCODE";

        public static string SetStatic(string alias, string ip, string mask, string gateway) =>
            A(alias) + "& netsh interface ipv4 set address \"name=$a\" static " + ip + " " + mask + " " +
            (string.IsNullOrEmpty(gateway) ? "none" : gateway) + ";exit $LASTEXITCODE";

        public static string SetDns(string alias, IEnumerable<string> servers) =>
            A(alias) + "Set-DnsClientServerAddress -InterfaceAlias $a -ServerAddresses @(" +
            string.Join(",", servers.Select(Q)) + ") -ErrorAction Stop";

        public static string ResetDns(string alias) =>
            A(alias) + "Set-DnsClientServerAddress -InterfaceAlias $a -ResetServerAddresses -ErrorAction Stop";

        public static string SetAdapter(string alias, bool enable) =>
            A(alias) + (enable ? "Enable" : "Disable") + "-NetAdapter -Name $a -Confirm:$false -ErrorAction Stop";

        public static string SetMtu(string alias, int mtu) =>
            A(alias) + "Set-NetIPInterface -InterfaceAlias $a -AddressFamily IPv4 -NlMtuBytes " + mtu.ToString(CultureInfo.InvariantCulture) + " -ErrorAction Stop";

        public static string Renew(string alias) =>
            A(alias) + "& ipconfig /renew $a;exit $LASTEXITCODE";

        public static string SetBinding(string alias, string component, bool enable) =>
            A(alias) + (enable ? "Enable" : "Disable") + "-NetAdapterBinding -Name $a -ComponentID " + component + " -Confirm:$false -ErrorAction Stop";
    }

    // ---------- Actions sur un voisin ----------

    /// <summary>
    /// Lanceurs du menu du voisinage. Chaque commande reçoit une IP déjà normalisée par SafeIp et un binaire
    /// en chemin absolu : Vigie tourne souvent en administrateur, un .exe posé à côté d'elle ne doit pas être choisi.
    /// </summary>
    public static class NetLaunch
    {
        private static string System32(string exe) => Path.Combine(Environment.SystemDirectory, exe);

        private static string Explorer => Sh.Explorer;

        /// <summary>Forme canonique d'une IPv4, null sinon : seule cette forme atteint une ligne de commande.</summary>
        public static string SafeIp(string s) =>
            NetTools.IsIPv4(s) && IPAddress.TryParse(s.Trim(), out var ip) ? ip.ToString() : null;

        public static bool HasRdp => File.Exists(System32("mstsc.exe"));

        /// <summary>Client OpenSSH : celui de Windows d'abord, puis le PATH.</summary>
        public static string FindSsh()
        {
            var own = System32(@"OpenSSH\ssh.exe");
            if (File.Exists(own))
            {
                return own;
            }
            foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';'))
            {
                try
                {
                    var p = Path.Combine(dir.Trim().Trim('"'), "ssh.exe");
                    if (dir.Trim().Length > 0 && Path.IsPathRooted(p) && File.Exists(p))
                    {
                        return p;
                    }
                }
                catch (ArgumentException) { }
            }
            return null;
        }

        /// <summary>Le nom part dans une ligne cmd : liste blanche stricte, et pas de tiret initial (lu comme une option).</summary>
        public static bool ValidUser(string user) =>
            !string.IsNullOrEmpty(user) && user.Length <= 64 && Regex.IsMatch(user, @"\A[A-Za-z0-9._][A-Za-z0-9._\-]*\z");

        /// <summary>
        /// Un navigateur lancé directement hériterait du jeton administrateur. Explorer, lui, relaie l'URL
        /// au shell de la session, donc au navigateur habituel avec les droits normaux.
        /// </summary>
        public static ProcessStartInfo Browser(string ip, bool tls)
        {
            var url = (tls ? "https://" : "http://") + ip + "/";
            return Elevation.IsAdmin
                ? new ProcessStartInfo(Explorer, "\"" + url + "\"") { UseShellExecute = true }
                : new ProcessStartInfo(url) { UseShellExecute = true };
        }

        public static ProcessStartInfo Rdp(string ip) => new ProcessStartInfo(System32("mstsc.exe"), "/v:" + ip) { UseShellExecute = true };

        public static ProcessStartInfo Shares(string ip) => new ProcessStartInfo(Explorer, "\"\\\\" + ip + "\"") { UseShellExecute = true };

        /// <summary>cmd /k garde la fenêtre ouverte : un refus de connexion doit rester lisible.</summary>
        public static ProcessStartInfo Ssh(string sshExe, string user, string ip) =>
            new ProcessStartInfo(System32("cmd.exe"), "/k \"\"" + sshExe + "\" " + user + "@" + ip + "\"")
            {
                UseShellExecute = true,
                WorkingDirectory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
            };

        /// <summary>Six octets de MAC, null si la chaîne n'en est pas une exploitable.</summary>
        public static byte[] ParseMac(string mac)
        {
            var hex = Regex.Replace(mac ?? "", "[:\\-.]", "");
            if (!Regex.IsMatch(hex, @"\A[0-9A-Fa-f]{12}\z"))
            {
                return null;
            }
            var b = Enumerable.Range(0, 6).Select(i => Convert.ToByte(hex.Substring(i * 2, 2), 16)).ToArray();
            return b.All(x => x == 0) || b.All(x => x == 255) ? null : b;
        }

        /// <summary>Paquet magique : six octets FF puis seize fois la MAC.</summary>
        public static byte[] MagicPacket(byte[] mac)
        {
            var p = new byte[102];
            for (var i = 0; i < 6; i++)
            {
                p[i] = 255;
            }
            for (var i = 0; i < 16; i++)
            {
                Buffer.BlockCopy(mac, 0, p, 6 + i * 6, 6);
            }
            return p;
        }

        /// <summary>
        /// Diffusion dirigée du sous-réseau de l'hôte en premier : 255.255.255.255 seul ne sort que par une carte,
        /// pas forcément la bonne sur un poste qui en a plusieurs. Le masque réel sert ici, pas le /24 du balayage.
        /// </summary>
        public static (string Bind, List<string> Targets) WakeRoute(string ip, IEnumerable<NetSubnet> own)
        {
            var targets = new List<string>();
            var v = NetTools.ToUint(ip);
            var s = own.FirstOrDefault(n => (v & NetTools.PrefixMask(n.Prefix)) == n.Network);
            if (s != null)
            {
                targets.Add(NetTools.ToIp(v | ~NetTools.PrefixMask(s.RealPrefix > 0 ? s.RealPrefix : s.Prefix)));
            }
            targets.Add("255.255.255.255");
            return (s?.OwnIp, targets);
        }

        /// <summary>Envoie le paquet par UDP. Retourne null si parti, sinon le motif ; un envoi réussi ne prouve pas le réveil.</summary>
        public static Task<string> Wake(byte[] packet, string bindIp, IEnumerable<string> targets, int port = 9) => Task.Run(() =>
        {
            try
            {
                using var u = bindIp == null ? new UdpClient(AddressFamily.InterNetwork) : new UdpClient(new IPEndPoint(IPAddress.Parse(bindIp), 0));
                u.EnableBroadcast = true;
                string err = null;
                var sent = 0;
                foreach (var t in targets)
                {
                    try
                    {
                        u.Send(packet, packet.Length, new IPEndPoint(IPAddress.Parse(t), port));
                        sent++;
                    }
                    catch (SocketException ex)
                    {
                        err = ex.Message;
                    }
                }
                return sent > 0 ? null : err ?? "Aucune destination.";
            }
            catch (Exception ex)
            {
                return ex.Message;
            }
        });
    }

    // ---------- Test de débit ----------

    public sealed class SpeedPlan
    {
        public string BaseUrl = "https://speed.cloudflare.com";
        public int SecondsPerWay = 10;
        public long MaxDown = 2L << 30, MaxUp = 1L << 30;   // plafonds : une ligne multigigabit ne doit pas consommer 10 Go
        public int MaxConnections = 8;
        public bool ForceIPv4;
        public string Host => new Uri(BaseUrl).Host;
    }

    public sealed class SpeedTick
    {
        public string Phase;
        public bool? Down;            // null hors mesure de débit
        public double Rate, Progress, Elapsed;
        public int Connections;
        public long Bytes;
        public double? LatencyMs;
    }

    public sealed class SpeedSide
    {
        public double Rate, Seconds;
        public long Bytes;
        public int Connections;
        public bool Capped;
        public double? LoadMs;
        public string LoadNote;       // latence sous charge refusée ou perdue
        public string Problem;        // renseigné : aucun chiffre ne doit être affiché
        public string Detail;         // message technique du problème
        public string Limited;        // refus survenu en cours de route, le chiffre vient des données d'avant
        public bool Valid => Problem == null && Rate > 0;
    }

    public sealed class SpeedResult
    {
        public string Colo = "", City = "", SeenIp = "", Country = "", Tls = "", Problem;
        public double? IdleMs, JitterMs;
        public string IdleNote;
        public bool Cancelled;
        public SpeedSide Down = new SpeedSide(), Up = new SpeedSide();
        public string Server => Colo.Length == 0 ? "" : City.Length > 0 ? City + " (" + Colo + ")" : Colo;
    }

    /// <summary>
    /// Test de débit Cloudflare, sur clic uniquement. Passe par HttpWebRequest pour respecter le proxy système.
    /// Les fils de transfert sont synchrones et arrêtés par Abort : un Dispose sur un flux en cours viderait
    /// d'abord le reste de la réponse, donc consommerait des données pour rien.
    /// </summary>
    public static class SpeedTest
    {
        private const string DataGroup = "vigie-speed", ProbeGroup = "vigie-probe";
        private const int Block = 64 * 1024;
        private const long MaxDownChunk = 25_000_000;   // __down refuse 100 Mo d'emblée, et 50 Mo a valu un 403 en parallèle
        private const long MaxUpChunk = 25_000_000;

        private static readonly Lazy<byte[]> Noise = new Lazy<byte[]>(() =>
        {
            // Aléatoire : un proxy ou un VPN qui compresse ne doit pas gonfler le chiffre.
            var b = new byte[1 << 20];
            using var r = new RNGCryptoServiceProvider();
            r.GetBytes(b);
            return b;
        });

        // Le service donne le code IATA du point de présence, pas sa ville ; « loc » est le pays vu du client.
        private static readonly Dictionary<string, string> Airports = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["AMS"] = "Amsterdam", ["ARN"] = "Stockholm", ["ATH"] = "Athènes", ["ATL"] = "Atlanta", ["BCN"] = "Barcelone", ["BEG"] = "Belgrade",
            ["BOM"] = "Mumbai", ["BOS"] = "Boston", ["BRU"] = "Bruxelles", ["BUD"] = "Budapest", ["CDG"] = "Paris", ["CMN"] = "Casablanca",
            ["CPH"] = "Copenhague", ["DFW"] = "Dallas", ["DEN"] = "Denver", ["DUB"] = "Dublin", ["DUS"] = "Düsseldorf", ["DXB"] = "Dubaï",
            ["EWR"] = "Newark", ["FCO"] = "Rome", ["FRA"] = "Francfort", ["GIG"] = "Rio de Janeiro", ["GRU"] = "São Paulo",
            ["GVA"] = "Genève", ["HAM"] = "Hambourg", ["HEL"] = "Helsinki", ["HKG"] = "Hong Kong", ["IAD"] = "Washington", ["ICN"] = "Séoul",
            ["IST"] = "Istanbul", ["JNB"] = "Johannesbourg", ["KBP"] = "Kiev", ["LAX"] = "Los Angeles", ["LHR"] = "Londres", ["LIS"] = "Lisbonne",
            ["LUX"] = "Luxembourg", ["LYS"] = "Lyon", ["MAD"] = "Madrid", ["MAN"] = "Manchester", ["MIA"] = "Miami", ["MRS"] = "Marseille",
            ["MUC"] = "Munich", ["MXP"] = "Milan", ["NBO"] = "Nairobi", ["NRT"] = "Tokyo", ["ORD"] = "Chicago", ["OSL"] = "Oslo", ["OTP"] = "Bucarest",
            ["PRG"] = "Prague", ["SEA"] = "Seattle", ["SFO"] = "San Francisco", ["SIN"] = "Singapour", ["SJC"] = "San José", ["SOF"] = "Sofia",
            ["SYD"] = "Sydney", ["TLS"] = "Toulouse", ["TXL"] = "Berlin", ["VIE"] = "Vienne", ["WAW"] = "Varsovie", ["YUL"] = "Montréal",
            ["YYZ"] = "Toronto", ["ZAG"] = "Zagreb", ["ZRH"] = "Zurich",
        };

        /// <summary>Volume probable d'un sens : débit connu sur la durée, sans dépasser le plafond.</summary>
        public static long Planned(double bytesPerSecond, long cap, int seconds) =>
            bytesPerSecond <= 0 ? cap : (long)Math.Min(cap, bytesPerSecond * seconds);

        /// <summary>Les lignes s'expriment en bits, contrairement à Fmt.Rate.</summary>
        public static string Mbps(double bytesPerSecond)
        {
            var m = bytesPerSecond * 8 / 1e6;
            if (m >= 1000)
            {
                return (m / 1000).ToString("0.00", CultureInfo.CurrentCulture) + " Gb/s";
            }
            return m.ToString(m >= 100 ? "0" : m >= 10 ? "0.0" : "0.00", CultureInfo.CurrentCulture) + " Mb/s";
        }

        private sealed class Way
        {
            public long Bytes, Cap;
            public int Alive;
            public string Refused, Failure;
            public CancellationTokenSource Stop;
            public bool Down;
            public SpeedPlan Plan;
        }

        public static async Task<SpeedResult> Run(SpeedPlan plan, IProgress<SpeedTick> progress, CancellationToken ct)
        {
            var res = new SpeedResult();
            ServicePoint sp = null;
            try
            {
                ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
                sp = ServicePointManager.FindServicePoint(new Uri(plan.BaseUrl));
                sp.ConnectionLimit = Math.Max(sp.ConnectionLimit, plan.MaxConnections + 2);
                sp.Expect100Continue = false;   // sinon chaque envoi attend une seconde un « 100 Continue » qui ne vient pas
                sp.UseNagleAlgorithm = false;
                sp.BindIPEndPointDelegate = plan.ForceIPv4 ? V4Only : (BindIPEndPoint)null;

                progress?.Report(new SpeedTick { Phase = "Contact de " + plan.Host + "…" });
                await Task.Run(() => ReadTrace(plan, res, ct)).ConfigureAwait(false);
                if (res.Problem != null)
                {
                    return res;
                }

                progress?.Report(new SpeedTick { Phase = "Latence à vide…" });
                await IdleLatency(plan, res, ct).ConfigureAwait(false);

                res.Down = await Transfer(plan, true, progress, ct).ConfigureAwait(false);
                if (!ct.IsCancellationRequested)
                {
                    res.Up = await Transfer(plan, false, progress, ct).ConfigureAwait(false);
                }
                else
                {
                    res.Up.Problem = "Annulé";
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                res.Problem = ex.Message;
            }
            res.Cancelled = ct.IsCancellationRequested;
            try
            {
                sp?.CloseConnectionGroup(DataGroup);
                sp?.CloseConnectionGroup(ProbeGroup);
            }
            catch { }
            return res;
        }

        /// <summary>Une adresse IPv6 écartée ainsi fait passer ServicePoint à l'adresse suivante du nom.</summary>
        private static IPEndPoint V4Only(ServicePoint sp, IPEndPoint remote, int retry)
        {
            if (remote.AddressFamily != AddressFamily.InterNetwork)
            {
                throw new NotSupportedException("IPv6 écarté");
            }
            return new IPEndPoint(IPAddress.Any, 0);
        }

        private static HttpWebRequest Make(string url, string group, int timeoutMs)
        {
            var rq = (HttpWebRequest)WebRequest.Create(url);
            rq.ConnectionGroupName = group;
            rq.Timeout = timeoutMs;
            rq.ReadWriteTimeout = timeoutMs;
            rq.AllowAutoRedirect = false;
            rq.Pipelined = false;
            rq.UserAgent = "Vigie";
            return rq;
        }

        private static string Explain(int code, string retryAfter)
        {
            var wait = string.IsNullOrEmpty(retryAfter) ? "" : ", réessayer dans " + retryAfter + " s";
            if (code == 403)
            {
                return "Refusé par le serveur (403)";
            }
            if (code == 429)
            {
                return "Limité par le serveur (429)" + wait;
            }
            if (code == 407)
            {
                return "Le proxy exige une authentification (407)";
            }
            if (code >= 300 && code < 400)
            {
                return "Redirection inattendue (" + code + ") : portail captif ou proxy ?";
            }
            return "Réponse inattendue du serveur (" + code + ")";
        }

        /// <summary>Motif du refus HTTP porté par l'exception, null pour une panne de transport.</summary>
        private static string Refusal(Exception ex)
        {
            if (!(ex is WebException w) || !(w.Response is HttpWebResponse h))
            {
                return null;
            }
            using (h)
            {
                return Explain((int)h.StatusCode, h.Headers["Retry-After"]);
            }
        }

        private static void ReadTrace(SpeedPlan plan, SpeedResult res, CancellationToken ct)
        {
            var rq = Make(plan.BaseUrl + "/cdn-cgi/trace", ProbeGroup, 8000);
            using var reg = ct.Register(rq.Abort);
            try
            {
                using var r = (HttpWebResponse)rq.GetResponse();
                if ((int)r.StatusCode != 200)
                {
                    res.Problem = Explain((int)r.StatusCode, r.Headers["Retry-After"]);
                    return;
                }
                using var s = new StreamReader(r.GetResponseStream());
                var d = ParseTrace(s.ReadToEnd());
                if (!d.TryGetValue("colo", out var colo) || colo.Length == 0)
                {
                    res.Problem = "Réponse inattendue du serveur : portail captif ou proxy ?";
                    return;
                }
                res.Colo = colo;
                res.City = Airports.TryGetValue(colo, out var city) ? city : "";
                if (d.TryGetValue("ip", out var ip))
                {
                    res.SeenIp = ip;
                }
                if (d.TryGetValue("loc", out var loc))
                {
                    res.Country = loc;
                }
                if (d.TryGetValue("tls", out var tls))
                {
                    res.Tls = tls;
                }
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                res.Problem = Refusal(ex) ?? "Serveur injoignable : " + ex.Message;
            }
        }

        public static Dictionary<string, string> ParseTrace(string text)
        {
            var d = new Dictionary<string, string>();
            foreach (var line in (text ?? "").Split('\n'))
            {
                var i = line.IndexOf('=');
                if (i > 0)
                {
                    d[line.Substring(0, i).Trim()] = line.Substring(i + 1).Trim();
                }
            }
            return d;
        }

        /// <summary>
        /// Aller-retour HTTP sur une connexion déjà ouverte, temps de traitement annoncé par le serveur déduit.
        /// Retourne null si la mesure a échoué ; refused reçoit alors le motif d'un refus HTTP.
        /// </summary>
        private static double? Probe(SpeedPlan plan, CancellationToken ct, out string refused)
        {
            refused = null;
            var rq = Make(plan.BaseUrl + "/__down?bytes=0&measId=" + Stopwatch.GetTimestamp(), ProbeGroup, 2500);
            using var reg = ct.Register(rq.Abort);
            var sw = Stopwatch.StartNew();
            try
            {
                using var r = (HttpWebResponse)rq.GetResponse();
                var ms = sw.Elapsed.TotalMilliseconds;
                if ((int)r.StatusCode != 200)
                {
                    refused = Explain((int)r.StatusCode, r.Headers["Retry-After"]);
                    return null;
                }
                using (r.GetResponseStream()) { }
                return Math.Max(0, ms - ServerTime(r.Headers["Server-Timing"]));
            }
            catch (Exception ex)
            {
                if (!ct.IsCancellationRequested)
                {
                    refused = Refusal(ex);
                }
                return null;
            }
        }

        public static double ServerTime(string header)
        {
            if (string.IsNullOrEmpty(header))
            {
                return 0;
            }
            return Regex.Matches(header, @"cfSpeed(?:Edge|Worker);dur=([0-9.]+)").Cast<Match>()
                .Sum(m => double.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture));
        }

        private static double Median(List<double> v)
        {
            var s = v.OrderBy(x => x).ToList();
            return s.Count % 2 == 1 ? s[s.Count / 2] : (s[s.Count / 2 - 1] + s[s.Count / 2]) / 2;
        }

        private static async Task IdleLatency(SpeedPlan plan, SpeedResult res, CancellationToken ct)
        {
            await Task.Run(() => Probe(plan, ct, out _)).ConfigureAwait(false);   // la première paie la connexion TLS, elle ne compte pas
            var all = new List<double>();
            for (var i = 0; i < 8 && !ct.IsCancellationRequested; i++)
            {
                string refused = null;
                var ms = await Task.Run(() => Probe(plan, ct, out refused)).ConfigureAwait(false);
                if (refused != null)
                {
                    res.IdleNote = refused;
                    break;
                }
                if (ms.HasValue)
                {
                    all.Add(ms.Value);
                }
                await Task.Delay(60, ct).ConfigureAwait(false);
            }
            if (all.Count == 0)
            {
                res.IdleNote = res.IdleNote ?? "Aucune réponse";
                return;
            }
            res.IdleMs = Median(all);
            res.JitterMs = all.Count < 2 ? 0 : all.Skip(1).Select((v, i) => Math.Abs(v - all[i])).Average();
        }

        /// <summary>
        /// Un sens complet : montée en charge de deux en deux tant que le débit progresse, arrêt à la durée ou au plafond.
        /// Le chiffre retenu exclut les premiers 40 %, où TCP et la montée en charge sous-estiment la ligne.
        /// </summary>
        private static async Task<SpeedSide> Transfer(SpeedPlan plan, bool down, IProgress<SpeedTick> progress, CancellationToken ct)
        {
            var side = new SpeedSide();
            var label = down ? "Descendant" : "Ascendant";
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var way = new Way { Plan = plan, Down = down, Stop = stop, Cap = down ? plan.MaxDown : plan.MaxUp };
            var workers = new List<Task>();
            void Add()
            {
                Interlocked.Increment(ref way.Alive);
                workers.Add(Task.Factory.StartNew(() => Worker(way), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default));
            }

            var loads = new List<double>();
            var lost = 0;
            string probeRefused = null;
            var probes = Task.Run(async () =>
            {
                while (!stop.IsCancellationRequested)
                {
                    try
                    {
                        await Task.Delay(400, stop.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        return;
                    }
                    var ms = Probe(plan, stop.Token, out var refused);
                    if (stop.IsCancellationRequested)
                    {
                        return;
                    }
                    if (refused != null)
                    {
                        probeRefused = refused;
                        return;
                    }
                    if (ms.HasValue)
                    {
                        lock (loads)
                        {
                            loads.Add(ms.Value);
                        }
                    }
                    else
                    {
                        lost++;
                    }
                }
            });

            var sw = Stopwatch.StartNew();
            var samples = new List<(double T, long B)> { (0, 0) };
            var duration = (double)plan.SecondsPerWay;
            var bestRate = 0.0;
            var nextRamp = 1.0;
            Add();
            Add();
            while (true)
            {
                try
                {
                    await Task.Delay(100, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                var t = sw.Elapsed.TotalSeconds;
                var b = Interlocked.Read(ref way.Bytes);
                samples.Add((t, b));
                var from = samples.LastOrDefault(s => s.T <= t - 1);
                var rate = t - from.T > .05 ? (b - from.B) / (t - from.T) : 0;

                if (t >= nextRamp)
                {
                    nextRamp += 1;
                    if (workers.Count < plan.MaxConnections && rate >= bestRate * 1.1)
                    {
                        Add();
                        Add();
                    }
                    bestRate = Math.Max(bestRate, rate);
                }

                double? live = null;
                lock (loads)
                {
                    if (loads.Count > 0)
                    {
                        live = loads[loads.Count - 1];
                    }
                }
                progress?.Report(new SpeedTick
                {
                    Phase = label, Down = down, Rate = rate, Elapsed = t, Bytes = b, Connections = workers.Count, LatencyMs = live,
                    Progress = Math.Min(1, Math.Max(t / duration, (double)b / way.Cap))
                });

                if (t >= duration || b >= way.Cap || way.Refused != null || Volatile.Read(ref way.Alive) == 0)
                {
                    break;
                }
            }

            sw.Stop();
            stop.Cancel();
            await Task.WhenAll(workers).ConfigureAwait(false);
            await probes.ConfigureAwait(false);

            side.Connections = workers.Count;
            side.Bytes = Interlocked.Read(ref way.Bytes);
            side.Capped = side.Bytes >= way.Cap;
            lock (loads)
            {
                if (loads.Count > 0)
                {
                    side.LoadMs = Median(loads);
                }
            }
            side.LoadNote = probeRefused ?? (lost > 0 ? lost + " sonde(s) sans réponse" : null);

            if (ct.IsCancellationRequested)
            {
                side.Problem = "Annulé";
            }
            else if (way.Refused == null && !side.Capped && sw.Elapsed.TotalSeconds < duration)
            {
                side.Problem = "Transfert interrompu";
                side.Detail = way.Failure;
            }
            else
            {
                var end = samples[samples.Count - 1];
                var start = samples.First(s => s.T >= end.T * .4);
                side.Seconds = end.T - start.T;
                // Après un refus, seules des données couvrant assez de temps restent une vraie mesure.
                if (way.Refused != null && side.Seconds < 1)
                {
                    side.Problem = way.Refused;
                }
                else if (side.Seconds < .8 || end.B <= start.B)
                {
                    side.Problem = "Mesure trop courte pour donner un chiffre fiable";
                }
                else
                {
                    side.Rate = (end.B - start.B) / side.Seconds;
                    side.Limited = way.Refused;
                }
            }
            return side;
        }

        /// <summary>Une connexion : enchaîne des requêtes calibrées sur environ deux secondes de son propre débit.</summary>
        private static void Worker(Way w)
        {
            var size = w.Down ? 4_000_000L : 1_000_000L;
            var buffer = w.Down ? new byte[Block] : null;
            var fails = 0;
            try
            {
                while (!w.Stop.IsCancellationRequested && w.Refused == null)
                {
                    var room = w.Cap - Interlocked.Read(ref w.Bytes);
                    if (room <= 0)
                    {
                        return;
                    }
                    var n = Math.Min(size, Math.Max(room, Block));
                    var sw = Stopwatch.StartNew();
                    try
                    {
                        if (w.Down)
                        {
                            Pull(w, n, buffer);
                        }
                        else
                        {
                            Push(w, n);
                        }
                        fails = 0;
                        var pace = n / Math.Max(.01, sw.Elapsed.TotalSeconds);
                        size = Math.Max(1L << 18, Math.Min(w.Down ? MaxDownChunk : MaxUpChunk, (long)(pace * 2)));
                    }
                    catch (Exception ex)
                    {
                        if (w.Stop.IsCancellationRequested)
                        {
                            return;
                        }
                        var refused = Refusal(ex);
                        if (refused != null)
                        {
                            Interlocked.CompareExchange(ref w.Refused, refused, null);
                            return;
                        }
                        w.Failure = ex.Message;
                        if (++fails >= 3)
                        {
                            return;
                        }
                        Thread.Sleep(200);
                    }
                }
            }
            finally
            {
                Interlocked.Decrement(ref w.Alive);
            }
        }

        private static void Pull(Way w, long n, byte[] buffer)
        {
            var rq = Make(w.Plan.BaseUrl + "/__down?bytes=" + n + "&measId=" + Stopwatch.GetTimestamp(), DataGroup, 8000);
            using var reg = w.Stop.Token.Register(rq.Abort);
            using var r = (HttpWebResponse)rq.GetResponse();
            if ((int)r.StatusCode != 200)
            {
                Interlocked.CompareExchange(ref w.Refused, Explain((int)r.StatusCode, r.Headers["Retry-After"]), null);
                return;
            }
            if (r.ContentLength != n)
            {
                Interlocked.CompareExchange(ref w.Refused, "Réponse inattendue du serveur : proxy ou filtrage ?", null);
                rq.Abort();
                return;
            }
            using var s = r.GetResponseStream();
            int read;
            var got = 0L;
            while ((read = s.Read(buffer, 0, buffer.Length)) > 0)
            {
                got += read;
                Interlocked.Add(ref w.Bytes, read);
                if (w.Stop.IsCancellationRequested)
                {
                    rq.Abort();
                    return;
                }
            }
            if (got < n)
            {
                throw new IOException("Réponse tronquée par le réseau.");
            }
        }

        private static void Push(Way w, long n)
        {
            var rq = Make(w.Plan.BaseUrl + "/__up?measId=" + Stopwatch.GetTimestamp(), DataGroup, 8000);
            rq.Method = "POST";
            rq.ContentType = "application/octet-stream";
            rq.ContentLength = n;
            rq.AllowWriteStreamBuffering = false;
            using var reg = w.Stop.Token.Register(rq.Abort);
            var noise = Noise.Value;
            using (var s = rq.GetRequestStream())
            {
                var offset = 0;
                for (var left = n; left > 0;)
                {
                    var chunk = (int)Math.Min(Block, left);
                    if (offset + chunk > noise.Length)
                    {
                        offset = 0;
                    }
                    s.Write(noise, offset, chunk);
                    offset += chunk;
                    left -= chunk;
                    Interlocked.Add(ref w.Bytes, chunk);
                    if (w.Stop.IsCancellationRequested)
                    {
                        rq.Abort();
                        return;
                    }
                }
            }
            using var r = (HttpWebResponse)rq.GetResponse();
            if ((int)r.StatusCode != 200)
            {
                Interlocked.CompareExchange(ref w.Refused, Explain((int)r.StatusCode, r.Headers["Retry-After"]), null);
            }
        }
    }

    // ---------- Services réseau ----------

    public static class NetTools
    {
        public static readonly (string Label, string[] Servers)[] DnsPresets =
        {
            ("Cloudflare", new[] { "1.1.1.1", "1.0.0.1" }),
            ("Google", new[] { "8.8.8.8", "8.8.4.4" }),
            ("Quad9", new[] { "9.9.9.9", "149.112.112.112" }),
            ("AdGuard", new[] { "94.140.14.14", "94.140.15.15" }),
            ("OpenDNS", new[] { "208.67.222.222", "208.67.220.220" }),
        };

        public static readonly (int Port, string Name)[] AdminPorts =
        {
            (22, "SSH"), (23, "Telnet"), (80, "HTTP"), (135, "RPC Windows"), (139, "NetBIOS"), (443, "HTTPS"),
            (445, "Partage SMB"), (515, "Impression LPD"), (631, "Impression IPP"), (3389, "Bureau à distance"),
            (5900, "VNC"), (5985, "WinRM"), (9100, "Impression RAW"),
        };

        // ---------- Validation ----------

        /// <summary>Vrai pour une IPv4 écrite en quatre nombres. TryParse seul accepterait « 1 » comme 0.0.0.1.</summary>
        public static bool IsIPv4(string s) =>
            !string.IsNullOrWhiteSpace(s) && s.Split('.').Length == 4 && IPAddress.TryParse(s.Trim(), out var ip) && ip.AddressFamily == AddressFamily.InterNetwork;

        public static bool IsIp(string s) => IsIPv4(s) || (s != null && s.IndexOf(':') >= 0 && IPAddress.TryParse(s.Trim(), out var ip) && ip.AddressFamily == AddressFamily.InterNetworkV6);

        public static uint ToUint(IPAddress ip)
        {
            var b = ip.GetAddressBytes();
            return ((uint)b[0] << 24) | ((uint)b[1] << 16) | ((uint)b[2] << 8) | b[3];
        }

        public static uint ToUint(string ip) => ToUint(IPAddress.Parse(ip));

        public static string ToIp(uint v) => ((v >> 24) & 255) + "." + ((v >> 16) & 255) + "." + ((v >> 8) & 255) + "." + (v & 255);

        public static int MaskToPrefix(string mask)
        {
            if (!IsIPv4(mask))
            {
                return -1;
            }
            var m = ToUint(mask);
            var n = 0;
            while (n < 32 && (m & (0x80000000u >> n)) != 0)
            {
                n++;
            }
            for (var i = n; i < 32; i++)
            {
                if ((m & (0x80000000u >> i)) != 0)
                {
                    return -1;
                }
            }
            return n;
        }

        public static uint PrefixMask(int prefix) => prefix <= 0 ? 0 : prefix >= 32 ? 0xFFFFFFFF : 0xFFFFFFFFu << (32 - prefix);

        /// <summary>Contrôle complet d'une configuration statique. Retourne null si elle est valide, sinon le motif du refus.</summary>
        public static string CheckStatic(string ip, string mask, string gateway)
        {
            if (!IsIPv4(ip))
            {
                return "L'adresse IPv4 n'est pas valide.";
            }
            var prefix = MaskToPrefix(mask);
            if (prefix < 8 || prefix > 30)
            {
                return "Le masque n'est pas valide (bits contigus, /8 à /30).";
            }
            var a = ToUint(ip);
            var m = PrefixMask(prefix);
            if (a >> 24 == 0 || a >> 24 == 127 || a >> 28 >= 14 || (a >> 16) == 0xA9FE)
            {
                return "Cette adresse n'est pas attribuable à une carte.";
            }
            if ((a & ~m) == 0 || (a & ~m) == ~m)
            {
                return "Cette adresse est celle du réseau ou de diffusion.";
            }
            if (!string.IsNullOrEmpty(gateway))
            {
                if (!IsIPv4(gateway))
                {
                    return "La passerelle n'est pas une IPv4 valide.";
                }
                var g = ToUint(gateway);
                if ((g & m) != (a & m))
                {
                    return "La passerelle n'est pas dans le sous-réseau de l'adresse.";
                }
                if (g == a)
                {
                    return "La passerelle ne peut pas être l'adresse de la carte.";
                }
            }
            return null;
        }

        /// <summary>Nom d'hôte ou IP normalisé pour un outil externe, null si refusé (notamment un tiret initial, lu comme une option).</summary>
        public static string CleanHost(string s)
        {
            s = (s ?? "").Trim();
            if (s.Length == 0 || s.Length > 253)
            {
                return null;
            }
            if (IsIp(s))
            {
                return s;
            }
            if (s.StartsWith("-", StringComparison.Ordinal))
            {
                return null;
            }
            try
            {
                s = new IdnMapping().GetAscii(s);
            }
            catch
            {
                return null;
            }
            return Regex.IsMatch(s, @"^[A-Za-z0-9_]([A-Za-z0-9._\-]*[A-Za-z0-9_])?\.?$") ? s : null;
        }

        public static bool IsRfc1918(uint a) =>
            (a >> 24) == 10 || (a >> 20) == 0xAC1 || (a >> 16) == 0xC0A8;

        // ---------- Inventaire des cartes ----------

        private static readonly Regex VirtualName = new Regex(
            "virtual|vmware|virtualbox|hyper-v|vethernet|tap-|tunnel|teredo|isatap|6to4|miniport|radmin|\\bvpn\\b|wireguard|tailscale|zerotier|hamachi|wintun|loopback|npcap|pseudo",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        public static bool LooksVirtual(string description, string pnpId) =>
            VirtualName.IsMatch(description ?? "") ||
            (pnpId ?? "").StartsWith("ROOT\\", StringComparison.OrdinalIgnoreCase) ||
            (pnpId ?? "").StartsWith("SWD\\", StringComparison.OrdinalIgnoreCase);

        private static string StatusText(int s, int errorCode) =>
            errorCode == 22 ? "Désactivée" : s switch
            {
                0 => "Déconnectée", 1 => "Connexion…", 2 => "Connectée", 3 => "Déconnexion…", 4 => "Matériel absent",
                5 => "Désactivée", 6 => "Dysfonctionnement", 7 => "Câble débranché", 8 => "Authentification…",
                9 => "Authentification…", 10 => "Authentification échouée", 11 => "Certificat invalide", 12 => "Identifiants requis", _ => "État inconnu"
            };

        private static string KindOf(NetworkInterfaceType t, string desc)
        {
            if (Regex.IsMatch(desc ?? "", "wi-?fi|wireless|802\\.11|wlan", RegexOptions.IgnoreCase) || t == NetworkInterfaceType.Wireless80211)
            {
                return "Wi-Fi";
            }
            if (Regex.IsMatch(desc ?? "", "bluetooth", RegexOptions.IgnoreCase))
            {
                return "Bluetooth";
            }
            switch (t)
            {
                case NetworkInterfaceType.Tunnel: return "Tunnel";
                case NetworkInterfaceType.Ppp: return "PPP";
                case NetworkInterfaceType.Wwanpp:
                case NetworkInterfaceType.Wwanpp2: return "Mobile";
                default: return "Ethernet";
            }
        }

        /// <summary>
        /// NetworkInterface ne voit pas les cartes désactivées, et WMI ne voit pas les tunnels :
        /// il faut croiser les deux pour un inventaire complet.
        /// </summary>
        public static List<NicInfo> ListAdapters()
        {
            var list = new Dictionary<string, NicInfo>(StringComparer.OrdinalIgnoreCase);
            var configs = new Dictionary<int, ManagementBaseObject>();
            try
            {
                foreach (var o in Health.Query("SELECT InterfaceIndex,DHCPEnabled,DHCPServer,DHCPLeaseObtained,DHCPLeaseExpires FROM Win32_NetworkAdapterConfiguration"))
                {
                    configs[Convert.ToInt32(o["InterfaceIndex"])] = o;
                }

                foreach (var o in Health.Query("SELECT Name,NetConnectionID,NetEnabled,NetConnectionStatus,MACAddress,Speed,InterfaceIndex,PNPDeviceID,GUID,ConfigManagerErrorCode FROM Win32_NetworkAdapter WHERE NetConnectionID IS NOT NULL"))
                {
                    var status = o["NetConnectionStatus"] == null ? 0 : Convert.ToInt32(o["NetConnectionStatus"]);
                    var error = o["ConfigManagerErrorCode"] == null ? 0 : Convert.ToInt32(o["ConfigManagerErrorCode"]);
                    var name = o["NetConnectionID"]?.ToString() ?? "";
                    var desc = o["Name"]?.ToString() ?? "";
                    var enabled = o["NetEnabled"] is bool b && b;
                    var n = new NicInfo
                    {
                        Id = o["GUID"]?.ToString() ?? name,
                        Name = name,
                        Description = desc,
                        Mac = o["MACAddress"]?.ToString() ?? "",
                        State = StatusText(status, error),
                        Disabled = error == 22 || status == 5,
                        IsVirtual = LooksVirtual(desc, o["PNPDeviceID"]?.ToString()),
                        IfIndex = o["InterfaceIndex"] == null ? 0 : Convert.ToInt32(o["InterfaceIndex"]),
                        Up = enabled && status == 2,
                    };
                    if (long.TryParse(o["Speed"]?.ToString(), out var sp) && sp > 0 && sp < long.MaxValue)
                    {
                        n.Speed = sp;
                    }
                    n.Level = n.Up ? "Good" : n.Disabled ? "Off" : "Warn";
                    n.Kind = KindOf(NetworkInterfaceType.Ethernet, desc);
                    n.IsWifi = n.Kind == "Wi-Fi";

                    if (configs.TryGetValue(n.IfIndex, out var c))
                    {
                        n.Dhcp = c["DHCPEnabled"] is bool d && d;
                        n.DhcpServer = c["DHCPServer"]?.ToString() ?? "";
                        n.LeaseObtained = Dmtf(c["DHCPLeaseObtained"]);
                        n.LeaseExpires = Dmtf(c["DHCPLeaseExpires"]);
                    }
                    list[n.Id] = n;
                }
            }
            catch { }   // WMI cassé : les interfaces actives restent listées par l'API native ci-dessous

            NetworkInterface[] natives;
            try
            {
                natives = NetworkInterface.GetAllNetworkInterfaces();
            }
            catch
            {
                natives = new NetworkInterface[0];
            }

            foreach (var ni in natives)
            {
                if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                {
                    continue;
                }
                if (!list.TryGetValue(ni.Id, out var n))
                {
                    var up = ni.OperationalStatus == OperationalStatus.Up;
                    n = new NicInfo
                    {
                        Id = ni.Id, Name = ni.Name, Description = ni.Description, Up = up,
                        State = up ? "Connectée" : "Déconnectée", Level = up ? "Good" : "Warn",
                        Mac = FormatMac(ni.GetPhysicalAddress()), IsVirtual = true,
                        Kind = KindOf(ni.NetworkInterfaceType, ni.Description),
                    };
                    list[ni.Id] = n;
                }
                n.Native = ni;
                if (n.Speed <= 0 && ni.Speed > 0)
                {
                    n.Speed = ni.Speed;
                }
                try
                {
                    FillIp(n, ni);
                }
                catch { }
            }

            return list.Values.OrderByDescending(n => n.Up).ThenBy(n => n.IsVirtual).ThenBy(n => n.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
        }

        private static void FillIp(NicInfo n, NetworkInterface ni)
        {
            var p = ni.GetIPProperties();
            foreach (var u in p.UnicastAddresses)
            {
                if (u.Address.AddressFamily == AddressFamily.InterNetwork)
                {
                    n.V4.Add(u.Address.ToString());
                    n.V4Prefix.Add(u.PrefixLength);
                    n.V4Masks.Add(ToIp(PrefixMask(u.PrefixLength)));
                }
                else if (u.Address.AddressFamily == AddressFamily.InterNetworkV6)
                {
                    n.V6.Add(u.Address.ToString());
                }
            }
            n.Gateways.AddRange(p.GatewayAddresses.Select(g => g.Address.ToString()).OrderBy(g => g.IndexOf(':') >= 0));
            n.Dns.AddRange(p.DnsAddresses.Select(d => d.ToString()));
            try
            {
                var v4 = p.GetIPv4Properties();
                if (v4 != null)
                {
                    n.Mtu = v4.Mtu;
                    if (n.IfIndex == 0)
                    {
                        n.IfIndex = v4.Index;
                    }
                    if (v4.IsDhcpEnabled)
                    {
                        n.Dhcp = true;
                    }
                }
            }
            catch { }
            if (string.IsNullOrEmpty(n.DhcpServer))
            {
                n.DhcpServer = p.DhcpServerAddresses.FirstOrDefault()?.ToString() ?? "";
            }
        }

        private static DateTime? Dmtf(object o)
        {
            try
            {
                return o == null ? (DateTime?)null : ManagementDateTimeConverter.ToDateTime(o.ToString());
            }
            catch
            {
                return null;
            }
        }

        private static string FormatMac(PhysicalAddress a)
        {
            var b = a?.GetAddressBytes();
            return b == null || b.Length == 0 ? "" : string.Join(":", b.Select(x => x.ToString("X2")));
        }

        /// <summary>Compteurs cumulés d'une carte, ou false si elle n'est pas active.</summary>
        public static bool Counters(NicInfo n, out long rx, out long tx)
        {
            rx = tx = 0;
            try
            {
                if (n?.Native == null)
                {
                    return false;
                }
                var s = n.Native.GetIPStatistics();
                rx = s.BytesReceived;
                tx = s.BytesSent;
                return true;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>Indice de l'interface portant la route par défaut. Ne génère aucun trafic.</summary>
        public static int BestInterface()
        {
            try
            {
                return GetBestInterface(0x08080808, out var i) == 0 ? (int)i : 0;
            }
            catch
            {
                return 0;
            }
        }

        public static bool IsRemoteSession()
        {
            try
            {
                return GetSystemMetrics(0x1000) != 0;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>Vrai si couper cette carte coupe la session Bureau à distance en cours.</summary>
        public static bool CarriesRemoteSession(NicInfo n)
        {
            if (!IsRemoteSession())
            {
                return false;
            }
            var peers = Connections(new Dictionary<int, string>()).Where(c => c.Established && c.LocalPort == 3389).Select(c => c.Local).ToList();
            if (peers.Count == 0)
            {
                return n.IfIndex == BestInterface();
            }
            return n.V4.Concat(n.V6).Any(a => peers.Any(p => p.StartsWith(a + ":", StringComparison.OrdinalIgnoreCase) || p.StartsWith("[" + a + "]", StringComparison.OrdinalIgnoreCase)));
        }

        public static async Task<Dictionary<string, bool>> Bindings(string alias)
        {
            var d = new Dictionary<string, bool>();
            foreach (var r in await Sh.PsRows("Get-NetAdapterBinding -Name " + NetCmd.Q(alias) +
                " -ErrorAction SilentlyContinue | Where-Object { $_.ComponentID -in 'ms_tcpip6','ms_bridge' } | Select-Object ComponentID,Enabled").ConfigureAwait(false))
            {
                d[r.S("ComponentID")] = r.B("Enabled");
            }
            return d;
        }

        // ---------- Wi-Fi (sortie localisée de netsh) ----------

        public static async Task<List<WifiInfo>> Wifi()
        {
            var r = await Sh.Run(Sh.System32("netsh.exe"), "wlan show interfaces").ConfigureAwait(false);
            return ParseWifi(r.Out);
        }

        /// <summary>
        /// Analyse par mots-clés en français et en anglais, en lisant la clé avant le premier « : ».
        /// Les BSSID contiennent des « : », d'où la coupe sur le premier seulement.
        /// </summary>
        public static List<WifiInfo> ParseWifi(string text)
        {
            var list = new List<WifiInfo>();
            WifiInfo cur = null;
            foreach (var raw in (text ?? "").Split('\n'))
            {
                var i = raw.IndexOf(':');
                if (i <= 0)
                {
                    continue;
                }
                var key = raw.Substring(0, i).Replace(' ', ' ').Trim().ToLowerInvariant();
                var val = raw.Substring(i + 1).Trim();
                if (key == "nom" || key == "name")
                {
                    cur = new WifiInfo { Name = val };
                    list.Add(cur);
                    continue;
                }
                if (cur == null)
                {
                    continue;
                }

                if (key == "ssid")
                {
                    cur.Ssid = val;
                }
                else if (key.Contains("bssid"))
                {
                    cur.Bssid = val;
                }
                else if (key == "signal")
                {
                    cur.Signal = val;
                }
                else if (key == "canal" || key == "channel")
                {
                    cur.Channel = val;
                }
                else if (key.StartsWith("type de radio", StringComparison.Ordinal) || key.StartsWith("radio type", StringComparison.Ordinal))
                {
                    cur.Radio = val;
                }
                else if (key.StartsWith("réception", StringComparison.Ordinal) || key.StartsWith("reception", StringComparison.Ordinal) || key.StartsWith("receive", StringComparison.Ordinal))
                {
                    cur.RxRate = val;
                }
                else if (key.StartsWith("transmission", StringComparison.Ordinal) || key.StartsWith("transmit", StringComparison.Ordinal))
                {
                    cur.TxRate = val;
                }
                else if (key.StartsWith("authentification", StringComparison.Ordinal) || key.StartsWith("authentication", StringComparison.Ordinal))
                {
                    cur.Auth = val;
                }
                else if (key == "état" || key == "etat" || key == "state")
                {
                    cur.State = val;
                }
            }
            return list;
        }

        // ---------- Traceroute ----------

        /// <summary>
        /// Traceroute par Ping à TTL croissant. Le temps est mesuré au chronomètre : PingReply ne renseigne
        /// RoundtripTime que sur un succès, il vaut 0 pour une réponse « TTL expiré » de routeur intermédiaire.
        /// </summary>
        public static async Task Trace(string host, Action<TraceHop> onHop, CancellationToken ct, int maxHops = 30)
        {
            var dest = (await Resolve(host).ConfigureAwait(false)).FirstOrDefault();
            if (dest == null)
            {
                throw new InvalidOperationException("Nom introuvable.");
            }
            var buffer = new byte[32];
            for (var ttl = 1; ttl <= maxHops; ttl++)
            {
                ct.ThrowIfCancellationRequested();
                IPAddress from = null;
                long? best = null;
                var reached = false;
                for (var probe = 0; probe < 3; probe++)
                {
                    ct.ThrowIfCancellationRequested();
                    using var p = new Ping();
                    var sw = Stopwatch.StartNew();
                    try
                    {
                        var r = await p.SendPingAsync(dest, 1000, buffer, new PingOptions(ttl, true)).ConfigureAwait(false);
                        sw.Stop();
                        if (r.Status == IPStatus.Success || r.Status == IPStatus.TtlExpired)
                        {
                            from = r.Address;
                            if (best == null || sw.ElapsedMilliseconds < best)
                            {
                                best = sw.ElapsedMilliseconds;
                            }
                            if (r.Status == IPStatus.Success)
                            {
                                reached = true;
                            }
                        }
                    }
                    catch (PingException) { }
                }
                var hop = new TraceHop { Hop = ttl, Address = from?.ToString() ?? "*", Rtt = best, Name = "" };
                onHop(hop);
                if (from != null)
                {
                    _ = NameOf(from, n =>
                    {
                        hop.Name = n;
                        onHop(hop);
                    });
                }
                if (reached)
                {
                    return;
                }
            }
        }

        private static async Task NameOf(IPAddress ip, Action<string> done)
        {
            var n = await ReverseName(ip).ConfigureAwait(false);
            if (!string.IsNullOrEmpty(n))
            {
                done(n);
            }
        }

        public static async Task<string> ReverseName(IPAddress ip, int timeoutMs = 1500)
        {
            try
            {
                var t = Dns.GetHostEntryAsync(ip);
                if (await Task.WhenAny(t, Task.Delay(timeoutMs)).ConfigureAwait(false) != t)
                {
                    return "";
                }
                var name = (await t.ConfigureAwait(false)).HostName;
                return name == ip.ToString() ? "" : name;
            }
            catch
            {
                return "";
            }
        }

        private static async Task<IPAddress[]> Resolve(string host)
        {
            if (IPAddress.TryParse(host, out var ip))
            {
                return new[] { ip };
            }
            try
            {
                var t = Dns.GetHostAddressesAsync(host);
                if (await Task.WhenAny(t, Task.Delay(5000)).ConfigureAwait(false) != t)
                {
                    return new IPAddress[0];
                }
                return await t.ConfigureAwait(false);
            }
            catch
            {
                return new IPAddress[0];
            }
        }

        // ---------- Ping unitaire ----------

        public static async Task<long?> PingOnce(string host, int timeoutMs = 900) => (await PingTtl(host, timeoutMs).ConfigureAwait(false)).Ms;

        public static async Task<(long? Ms, int Ttl)> PingTtl(string host, int timeoutMs)
        {
            try
            {
                using var p = new Ping();
                var r = await p.SendPingAsync(host, timeoutMs).ConfigureAwait(false);
                return r.Status == IPStatus.Success ? (r.RoundtripTime, r.Options?.Ttl ?? 0) : ((long?)null, 0);
            }
            catch
            {
                return (null, 0);
            }
        }

        // ---------- DNS comparé ----------

        /// <summary>Interroge le résolveur système puis chaque serveur public en direct.</summary>
        public static async Task<List<DnsAnswer>> CompareDns(string host, CancellationToken ct)
        {
            var sys = new DnsAnswer { Label = "Système", Server = "résolveur de Windows" };
            var addrs = await Resolve(host).ConfigureAwait(false);
            sys.Ips = addrs.Select(a => a.ToString()).OrderBy(a => a).ToList();
            sys.Failed = sys.Ips.Count == 0;
            sys.Text = sys.Failed ? "Aucune réponse" : string.Join(", ", sys.Ips);

            var a1 = Direct(host, "1.1.1.1", "Cloudflare", ct);
            var a2 = Direct(host, "8.8.8.8", "Google", ct);
            await Task.WhenAll(a1, a2).ConfigureAwait(false);
            return new List<DnsAnswer> { sys, a1.Result, a2.Result };
        }

        private static async Task<DnsAnswer> Direct(string host, string server, string label, CancellationToken ct)
        {
            var r = await Sh.Run(Sh.System32("nslookup.exe"), "-timeout=3 -retry=1 " + host + " " + server, null, ct).ConfigureAwait(false);
            var a = new DnsAnswer { Label = label, Server = server, Ips = ParseNslookup(r.Out) };
            a.Failed = a.Ips.Count == 0;
            a.Text = a.Failed ? "Aucune réponse (bloqué ou nom inconnu)" : string.Join(", ", a.Ips);
            return a;
        }

        /// <summary>
        /// nslookup est localisé : on ignore les libellés. Le premier bloc décrit le serveur interrogé,
        /// les adresses de la réponse sont dans les blocs suivants, séparés par une ligne vide.
        /// </summary>
        public static List<string> ParseNslookup(string text)
        {
            var blocks = Regex.Split((text ?? "").Replace("\r", ""), "\n[ \t]*\n");
            var ips = new List<string>();
            foreach (var b in blocks.Skip(1))
            {
                foreach (var line in b.Split('\n'))
                {
                    if (line.TrimStart().StartsWith("***", StringComparison.Ordinal))
                    {
                        continue;
                    }
                    // Les valeurs sont après « : » ; les lignes de suite (adresses multiples) sont indentées.
                    var i = line.IndexOf(": ", StringComparison.Ordinal);
                    var v = (i >= 0 ? line.Substring(i + 1) : line).Trim().TrimEnd(',');
                    if (IsIp(v) && !ips.Contains(v))
                    {
                        ips.Add(v);
                    }
                }
            }
            ips.Sort(StringComparer.Ordinal);
            return ips;
        }

        /// <summary>Lecture du comparatif : signale ce qui ressemble à du filtrage ou à une redirection, sans l'affirmer.</summary>
        public static string DnsVerdict(List<DnsAnswer> a)
        {
            var sys = a[0];
            var pub = a.Skip(1).Where(x => !x.Failed).ToList();
            if (sys.Failed && pub.Count > 0)
            {
                return "Le résolveur système échoue alors que les serveurs publics répondent : DNS local en panne ou filtrage probable.";
            }
            if (sys.Failed)
            {
                return "Aucune réponse nulle part : nom inexistant ou DNS sortant bloqué.";
            }
            if (pub.Count == 0)
            {
                return "Les serveurs publics ne répondent pas, le système oui : le port 53 sortant est sans doute filtré ou redirigé.";
            }
            var sinkhole = sys.Ips.Any(i => i == "0.0.0.0" || i == "::" || i.StartsWith("127.", StringComparison.Ordinal)) && !pub.Any(p => p.Ips.Any(i => i == "0.0.0.0" || i.StartsWith("127.", StringComparison.Ordinal)));
            if (sinkhole)
            {
                return "Le résolveur système renvoie une adresse nulle : nom bloqué par un filtrage DNS.";
            }
            var sysPrivate = sys.Ips.Where(IsIPv4).Any(i => IsRfc1918(ToUint(i)));
            var pubPrivate = pub.Any(p => p.Ips.Where(IsIPv4).Any(i => IsRfc1918(ToUint(i))));
            if (sysPrivate && !pubPrivate)
            {
                return "Le résolveur système renvoie une adresse privée, pas les serveurs publics : DNS interne ou redirection locale.";
            }
            if (pub.Any(p => p.Ips.Intersect(sys.Ips).Any()))
            {
                return "Réponses cohérentes : pas de signe de redirection.";
            }
            return "Adresses différentes : normal pour un site sur CDN, à vérifier s'il s'agit d'un site simple.";
        }

        // ---------- HTTPS, port, portail ----------

        public sealed class HttpsResult
        {
            public string Status = "", Subject = "", Issuer = "", Validity = "", Chain = "", Error = "";
            public bool Trusted;
            public long Ms;
        }

        public static string HttpsUrl(string input)
        {
            input = (input ?? "").Trim();
            if (input.Length == 0)
            {
                return null;
            }
            if (!input.Contains("://"))
            {
                input = "https://" + input;
            }
            if (!Uri.TryCreate(input, UriKind.Absolute, out var u) || u.Scheme != Uri.UriSchemeHttps)
            {
                return null;
            }
            return CleanHost(u.IdnHost) == null ? null : u.AbsoluteUri;
        }

        public static Task<HttpsResult> TestHttps(string url) => Task.Run(() =>
        {
            var res = new HttpsResult();
            var sw = Stopwatch.StartNew();
            try
            {
                var rq = (HttpWebRequest)WebRequest.Create(url);
                rq.Method = "GET";
                rq.Timeout = 8000;
                rq.ReadWriteTimeout = 8000;
                rq.AllowAutoRedirect = false;
                rq.UserAgent = "Vigie";
                // Accepté pour pouvoir décrire le certificat ; le verdict est rendu séparément.
                rq.ServerCertificateValidationCallback = (s, cert, chain, errors) =>
                {
                    if (cert != null)
                    {
                        using var c = new X509Certificate2(cert);
                        res.Subject = c.GetNameInfo(X509NameType.SimpleName, false);
                        res.Issuer = c.GetNameInfo(X509NameType.SimpleName, true);
                        res.Validity = "jusqu'au " + c.NotAfter.ToString("d MMM yyyy") + " (" + (int)(c.NotAfter - DateTime.Now).TotalDays + " j)";
                    }
                    res.Trusted = errors == SslPolicyErrors.None;
                    res.Chain = errors == SslPolicyErrors.None ? "Certificat valide"
                        : errors.HasFlag(SslPolicyErrors.RemoteCertificateNameMismatch) ? "Le nom ne correspond pas au site"
                        : errors.HasFlag(SslPolicyErrors.RemoteCertificateChainErrors) ? "Chaîne non approuvée (expiré, autosigné ou inspection TLS)"
                        : "Certificat absent";
                    return true;
                };
                using var r = (HttpWebResponse)rq.GetResponse();
                res.Status = (int)r.StatusCode + " " + r.StatusDescription;
            }
            catch (WebException ex) when (ex.Response is HttpWebResponse h)
            {
                using (h)
                {
                    res.Status = (int)h.StatusCode + " " + h.StatusDescription;
                }
            }
            catch (Exception ex)
            {
                res.Error = ex.Message;
            }
            res.Ms = sw.ElapsedMilliseconds;
            return res;
        });

        /// <summary>Retourne (ouvert, ms, détail). Une connexion refusée répond vite, un filtrage laisse expirer.</summary>
        public static async Task<(bool Open, long Ms, string Detail)> TestPort(string host, int port, int timeoutMs, CancellationToken ct = default)
        {
            var sw = Stopwatch.StartNew();
            using var c = new TcpClient(host != null && host.IndexOf(':') >= 0 ? AddressFamily.InterNetworkV6 : AddressFamily.InterNetwork);
            try
            {
                var t = c.ConnectAsync(host, port);
                var done = await Task.WhenAny(t, Task.Delay(timeoutMs, ct)).ConfigureAwait(false);
                if (done != t)
                {
                    _ = t.ContinueWith(x => x.Exception, TaskContinuationOptions.OnlyOnFaulted);
                    return (false, sw.ElapsedMilliseconds, "Pas de réponse (filtré ou hôte éteint)");
                }
                await t.ConfigureAwait(false);
                return (true, sw.ElapsedMilliseconds, "Port ouvert");
            }
            catch (SocketException ex) when (ex.SocketErrorCode == SocketError.ConnectionRefused)
            {
                return (false, sw.ElapsedMilliseconds, "Connexion refusée (hôte joignable, port fermé)");
            }
            catch (SocketException ex) when (ex.SocketErrorCode == SocketError.HostNotFound || ex.SocketErrorCode == SocketError.NoData)
            {
                return (false, sw.ElapsedMilliseconds, "Nom introuvable");
            }
            catch (Exception ex)
            {
                return (false, sw.ElapsedMilliseconds, ex.Message);
            }
        }

        /// <summary>Sonde de connectivité de Windows : tout écart à la réponse attendue trahit un portail. Sur clic explicite uniquement.</summary>
        public static Task<string> CaptivePortal() => Task.Run(() =>
        {
            try
            {
                var rq = (HttpWebRequest)WebRequest.Create("http://www.msftconnecttest.com/connecttest.txt");
                rq.AllowAutoRedirect = false;
                rq.Timeout = 8000;
                using var r = (HttpWebResponse)rq.GetResponse();
                using var s = new StreamReader(r.GetResponseStream());
                var body = s.ReadToEnd();
                if ((int)r.StatusCode >= 300)
                {
                    return "Portail captif probable : redirection vers " + r.Headers["Location"];
                }
                return body.Trim() == "Microsoft Connect Test" ? "Pas de portail captif : accès Internet direct." : "Portail captif probable : réponse réécrite par le réseau.";
            }
            catch (WebException ex) when (ex.Response is HttpWebResponse h)
            {
                using (h)
                {
                    return "Portail captif probable : le réseau répond " + (int)h.StatusCode + ".";
                }
            }
            catch (Exception ex)
            {
                return "Test impossible : " + ex.Message;
            }
        });

        /// <summary>Sur clic explicite uniquement : contacte api.ipify.org.</summary>
        public static Task<string> PublicIp() => Task.Run(() =>
        {
            try
            {
                var rq = (HttpWebRequest)WebRequest.Create("https://api.ipify.org");
                rq.Timeout = 8000;
                using var r = rq.GetResponse();
                using var s = new StreamReader(r.GetResponseStream());
                var ip = s.ReadToEnd().Trim();
                return IsIp(ip) ? "IP publique : " + ip : "Réponse inattendue du service.";
            }
            catch (Exception ex)
            {
                return "Test impossible : " + ex.Message;
            }
        });

        // ---------- Voisinage ----------

        /// <summary>
        /// Sous-réseaux balayables : uniquement ceux du poste, en plage RFC1918, et jamais au-delà de /22.
        /// Un masque plus large est ramené au /24 qui contient le poste.
        /// </summary>
        public static List<NetSubnet> OwnSubnets()
        {
            var best = BestInterface();
            var res = new List<(NetSubnet S, bool Active)>();
            NetworkInterface[] all;
            try
            {
                all = NetworkInterface.GetAllNetworkInterfaces();
            }
            catch
            {
                return new List<NetSubnet>();
            }
            foreach (var ni in all.Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback))
            {
                IPInterfaceProperties p;
                try
                {
                    p = ni.GetIPProperties();
                }
                catch
                {
                    continue;
                }
                var idx = 0;
                try
                {
                    idx = p.GetIPv4Properties()?.Index ?? 0;
                }
                catch { }
                foreach (var u in p.UnicastAddresses.Where(a => a.Address.AddressFamily == AddressFamily.InterNetwork))
                {
                    var ip = ToUint(u.Address);
                    if (!IsRfc1918(ip))
                    {
                        continue;
                    }
                    var s = SubnetFor(ip, u.PrefixLength, ni.Name);
                    if (s != null && !res.Any(r => r.S.Network == s.Network && r.S.Prefix == s.Prefix))
                    {
                        res.Add((s, idx == best));
                    }
                }
            }
            return res.OrderByDescending(r => r.Active).Select(r => r.S).ToList();
        }

        public static NetSubnet SubnetFor(uint ip, int prefix, string alias)
        {
            if (prefix <= 0 || prefix > 30)
            {
                return null;
            }
            var reduced = prefix < 22;
            var p = reduced ? 24 : prefix;
            return new NetSubnet { Network = ip & PrefixMask(p), Prefix = p, RealPrefix = prefix, Reduced = reduced, OwnIp = ToIp(ip), Alias = alias };
        }

        /// <summary>Garde-fou final avant tout balayage. Retourne null si autorisé, sinon le motif.</summary>
        public static string CheckScan(NetSubnet s, IEnumerable<NetSubnet> own)
        {
            if (s == null)
            {
                return "Aucun sous-réseau sélectionné.";
            }
            if (s.Prefix < 22)
            {
                return "Balayage plus large que /22 refusé.";
            }
            if (!IsRfc1918(s.Network) || !IsRfc1918(s.Network | ~PrefixMask(s.Prefix)))
            {
                return "Seules les plages privées RFC1918 sont autorisées.";
            }
            if (!own.Any(o => o.Network == s.Network && o.Prefix == s.Prefix))
            {
                return "Ce sous-réseau n'est pas celui d'une carte de ce poste.";
            }
            return null;
        }

        public static IEnumerable<uint> Hosts(uint network, int prefix)
        {
            var size = 1u << (32 - prefix);
            for (uint i = 1; i < size - 1; i++)
            {
                yield return network + i;
            }
        }

        public static bool InOwnSubnet(string ip, IEnumerable<NetSubnet> own)
        {
            if (!IsIPv4(ip))
            {
                return false;
            }
            var v = ToUint(ip);
            return own.Any(s => (v & PrefixMask(s.Prefix)) == s.Network);
        }

        /// <summary>Ping parallèle (64 au plus) puis lecture de la table ARP, qui révèle aussi les hôtes muets au ping.</summary>
        public static async Task Sweep(NetSubnet s, IProgress<int> progress, Action<LanHost> onHost, CancellationToken ct, bool services = false, IProgress<string> phase = null)
        {
            var err = CheckScan(s, OwnSubnets());
            if (err != null)
            {
                throw new InvalidOperationException(err);
            }
            var gateway = GatewayOf(s);

            using var gate = new SemaphoreSlim(64);
            var found = new System.Collections.Concurrent.ConcurrentDictionary<uint, LanHost>();
            var hosts = Hosts(s.Network, s.Prefix).ToList();
            var done = 0;
            var tasks = hosts.Select(async h =>
            {
                await gate.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    ct.ThrowIfCancellationRequested();
                    var (ms, ttl) = await PingTtl(ToIp(h), 800).ConfigureAwait(false);
                    if (ms != null)
                    {
                        var host = new LanHost { Key = h, Ip = ToIp(h), Latency = ms + " ms", Rtt = ms, Ttl = ttl, Mine = ToIp(h) == s.OwnIp, Gateway = ToIp(h) == gateway };
                        if (host.Mine)
                        {
                            host.Name = "(ce poste)";
                        }
                        found[h] = host;
                        onHost(host);
                    }
                }
                finally
                {
                    gate.Release();
                    progress?.Report(Interlocked.Increment(ref done));
                }
            }).ToList();

            try
            {
                await Task.WhenAll(tasks).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { }

            var arp = ArpTable();
            foreach (var kv in arp)
            {
                if ((kv.Key & PrefixMask(s.Prefix)) != s.Network || !hosts.Contains(kv.Key))
                {
                    continue;
                }
                if (found.TryGetValue(kv.Key, out var h))
                {
                    h.Mac = kv.Value;
                }
                else
                {
                    var host = new LanHost { Key = kv.Key, Ip = ToIp(kv.Key), Mac = kv.Value, Latency = "muet", Gateway = ToIp(kv.Key) == gateway };
                    found[kv.Key] = host;
                    onHost(host);
                }
            }

            // La table ARP ne contient jamais le poste lui-même.
            foreach (var mine in found.Values.Where(h => h.Mine && h.Mac.Length == 0))
            {
                mine.Mac = OwnMac(mine.Ip);
            }

            ct.ThrowIfCancellationRequested();
            phase?.Report("Résolution des noms…");
            var names = found.Values.Where(h => !h.Mine).Select(async h =>
            {
                await gate.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    h.Name = await ReverseName(IPAddress.Parse(h.Ip)).ConfigureAwait(false);
                }
                finally
                {
                    gate.Release();
                }
            }).ToList();
            await Task.WhenAll(names).ConfigureAwait(false);
            if (!services)
            {
                return;
            }

            // Peu d'hôtes à la fois : treize connexions par hôte, sur le réseau de quelqu'un d'autre que ce poste.
            phase?.Report("Détection des services…");
            using var slots = new SemaphoreSlim(8);
            var probes = found.Values.Where(h => !h.Mine).Select(async h =>
            {
                await slots.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    var tests = AdminPorts.Select(async p => new PortResult { Port = p.Port, Service = p.Name, Open = (await TestPort(h.Ip, p.Port, 500, ct).ConfigureAwait(false)).Open }).ToList();
                    h.SetPorts(await Task.WhenAll(tests).ConfigureAwait(false));
                }
                finally
                {
                    slots.Release();
                }
            }).ToList();
            await Task.WhenAll(probes).ConfigureAwait(false);
        }

        private static string GatewayOf(NetSubnet s)
        {
            try
            {
                return NetworkInterface.GetAllNetworkInterfaces().Where(n => n.Name == s.Alias)
                    .SelectMany(n => n.GetIPProperties().GatewayAddresses).Select(g => g.Address.ToString()).FirstOrDefault(IsIPv4) ?? "";
            }
            catch
            {
                return "";
            }
        }

        private static string OwnMac(string ip)
        {
            try
            {
                var ni = NetworkInterface.GetAllNetworkInterfaces().FirstOrDefault(n => n.GetIPProperties().UnicastAddresses.Any(u => u.Address.ToString() == ip));
                return ni == null ? "" : FormatMac(ni.GetPhysicalAddress());
            }
            catch
            {
                return "";
            }
        }

        /// <summary>Scan TCP connect d'un seul hôte de ses propres sous-réseaux (ou de la boucle locale).</summary>
        public static async Task<List<PortResult>> ScanHost(string ip, IEnumerable<NetSubnet> own, CancellationToken ct)
        {
            if (!IsIPv4(ip) || !(IPAddress.IsLoopback(IPAddress.Parse(ip)) || InOwnSubnet(ip, own)))
            {
                throw new InvalidOperationException("Hôte hors des sous-réseaux de ce poste.");
            }
            var tasks = AdminPorts.Select(async p =>
            {
                var r = await TestPort(ip, p.Port, 700, ct).ConfigureAwait(false);
                return new PortResult { Port = p.Port, Service = p.Name, Open = r.Open };
            }).ToList();
            return (await Task.WhenAll(tasks).ConfigureAwait(false)).ToList();
        }

        /// <summary>Déduction prudente du rôle d'un hôte à partir de ses ports ouverts.</summary>
        public static string GuessRole(IEnumerable<PortResult> ports)
        {
            var o = new HashSet<int>(ports.Where(p => p.Open).Select(p => p.Port));
            if (o.Count == 0)
            {
                return "Aucun port d'administration ouvert ou pare-feu strict.";
            }
            if (o.Contains(9100) || o.Contains(631) || o.Contains(515))
            {
                return "Probablement une imprimante.";
            }
            if (o.Contains(3389) || o.Contains(5985))
            {
                return o.Contains(445) ? "Probablement un poste ou serveur Windows administrable." : "Probablement une machine Windows administrable.";
            }
            if (o.Contains(445) || o.Contains(139))
            {
                return "Partage de fichiers : Windows, NAS ou Samba.";
            }
            if (o.Contains(22))
            {
                return o.Contains(80) || o.Contains(443) ? "Probablement un équipement ou serveur Linux avec interface web." : "Probablement un serveur Linux ou un équipement réseau.";
            }
            if (o.Contains(80) || o.Contains(443))
            {
                return "Interface web : routeur, NAS, caméra ou serveur.";
            }
            return "Rôle indéterminé.";
        }

        /// <summary>Le même raisonnement en deux mots, pour la liste des hôtes.</summary>
        public static string ShortRole(ICollection<int> o)
        {
            if (o.Contains(9100) || o.Contains(631) || o.Contains(515))
            {
                return "Imprimante";
            }
            if (o.Contains(3389) || o.Contains(5985))
            {
                return "Poste Windows";
            }
            if (o.Contains(445) || o.Contains(139))
            {
                return "Partage de fichiers";
            }
            if (o.Contains(22))
            {
                return "Serveur ou équipement";
            }
            if (o.Contains(80) || o.Contains(443))
            {
                return "Interface web";
            }
            return "";
        }

        public static Dictionary<uint, string> ArpTable()
        {
            var d = new Dictionary<uint, string>();
            var size = 0;
            GetIpNetTable(IntPtr.Zero, ref size, false);
            if (size <= 0)
            {
                return d;
            }
            var buf = Marshal.AllocHGlobal(size);
            try
            {
                if (GetIpNetTable(buf, ref size, false) != 0)
                {
                    return d;
                }
                var n = Marshal.ReadInt32(buf);
                for (var i = 0; i < n; i++)
                {
                    var row = buf + 4 + i * 24;
                    var len = Marshal.ReadInt32(row, 4);
                    var type = Marshal.ReadInt32(row, 20);   // 3 dynamique, 4 statique ; 2 invalide
                    if (len != 6 || (type != 3 && type != 4))
                    {
                        continue;
                    }
                    var mac = new byte[6];
                    Marshal.Copy(row + 8, mac, 0, 6);
                    if (mac.All(b => b == 0) || mac.All(b => b == 255))
                    {
                        continue;
                    }
                    var b0 = Marshal.ReadByte(row, 16);
                    var b1 = Marshal.ReadByte(row, 17);
                    var b2 = Marshal.ReadByte(row, 18);
                    var b3 = Marshal.ReadByte(row, 19);
                    d[((uint)b0 << 24) | ((uint)b1 << 16) | ((uint)b2 << 8) | b3] = string.Join(":", mac.Select(x => x.ToString("X2")));
                }
            }
            finally
            {
                Marshal.FreeHGlobal(buf);
            }
            return d;
        }

        // ---------- Connexions ----------

        private static string TcpState(int s) => s switch
        {
            1 => "Fermée", 2 => "Écoute", 3 => "SYN envoyé", 4 => "SYN reçu", 5 => "Établie", 6 => "FIN-WAIT-1", 7 => "FIN-WAIT-2",
            8 => "CLOSE-WAIT", 9 => "Fermeture", 10 => "LAST-ACK", 11 => "TIME-WAIT", 12 => "Suppression", _ => "?"
        };

        private static int Port(IntPtr p) => (Marshal.ReadByte(p) << 8) | Marshal.ReadByte(p, 1);

        private static string V6Text(IntPtr p)
        {
            var b = new byte[16];
            Marshal.Copy(p, b, 0, 16);
            return new IPAddress(b).ToString();
        }

        private delegate uint TableCall(IntPtr buffer, ref int size);

        private static void ReadTable(TableCall call, int rowSize, Action<IntPtr> onRow)
        {
            var size = 0;
            call(IntPtr.Zero, ref size);
            for (var attempt = 0; attempt < 3 && size > 0; attempt++)
            {
                var buf = Marshal.AllocHGlobal(size);
                try
                {
                    var code = call(buf, ref size);
                    if (code == 122)
                    {
                        continue;   // table grossie entre deux appels
                    }
                    if (code != 0)
                    {
                        return;
                    }
                    var n = Marshal.ReadInt32(buf);
                    for (var i = 0; i < n; i++)
                    {
                        onRow(buf + 4 + i * rowSize);
                    }
                    return;
                }
                finally
                {
                    Marshal.FreeHGlobal(buf);
                }
            }
        }

        /// <summary>Connexions TCP et ports UDP, IPv4 et IPv6, avec le processus propriétaire.</summary>
        public static List<ConnRow> Connections(Dictionary<int, string> names)
        {
            var list = new List<ConnRow>();
            void Add(string proto, string la, int lp, string ra, int rp, int state, int pid)
            {
                var udp = proto.StartsWith("UDP", StringComparison.Ordinal);
                var six = proto.EndsWith("6", StringComparison.Ordinal);
                string Ep(string a, int p) => (six ? "[" + a + "]" : a) + ":" + p;
                list.Add(new ConnRow
                {
                    Key = proto + "|" + la + "|" + lp + "|" + ra + "|" + rp + "|" + pid,
                    Proto = proto, Local = Ep(la, lp), Remote = udp || state == 2 ? "" : Ep(ra, rp), Pid = pid, LocalPort = lp,
                    State = udp ? "Écoute" : TcpState(state), Listening = udp || state == 2, Established = state == 5,
                    Process = names.TryGetValue(pid, out var n) ? n : pid == 0 ? "Système" : "PID " + pid,
                });
            }

            ReadTable((IntPtr b, ref int s) => GetExtendedTcpTable(b, ref s, false, 2, 5, 0), 24, r =>
                Add("TCP", ToIp(HostOrder(r + 4)), Port(r + 8), ToIp(HostOrder(r + 12)), Port(r + 16), Marshal.ReadInt32(r), Marshal.ReadInt32(r, 20)));
            ReadTable((IntPtr b, ref int s) => GetExtendedTcpTable(b, ref s, false, 23, 5, 0), 56, r =>
                Add("TCP6", V6Text(r), Port(r + 20), V6Text(r + 24), Port(r + 44), Marshal.ReadInt32(r, 48), Marshal.ReadInt32(r, 52)));
            ReadTable((IntPtr b, ref int s) => GetExtendedUdpTable(b, ref s, false, 2, 1, 0), 12, r =>
                Add("UDP", ToIp(HostOrder(r)), Port(r + 4), "", 0, 2, Marshal.ReadInt32(r, 8)));
            ReadTable((IntPtr b, ref int s) => GetExtendedUdpTable(b, ref s, false, 23, 1, 0), 28, r =>
                Add("UDP6", V6Text(r), Port(r + 20), "", 0, 2, Marshal.ReadInt32(r, 24)));
            return list;
        }

        private static uint HostOrder(IntPtr p) =>
            ((uint)Marshal.ReadByte(p) << 24) | ((uint)Marshal.ReadByte(p, 1) << 16) | ((uint)Marshal.ReadByte(p, 2) << 8) | Marshal.ReadByte(p, 3);

        // ---------- Natif ----------

        [DllImport("iphlpapi.dll")] private static extern int GetBestInterface(uint destAddr, out uint index);
        [DllImport("iphlpapi.dll")] private static extern uint GetIpNetTable(IntPtr table, ref int size, bool order);
        [DllImport("iphlpapi.dll")] private static extern uint GetExtendedTcpTable(IntPtr table, ref int size, bool order, int af, int tableClass, uint reserved);
        [DllImport("iphlpapi.dll")] private static extern uint GetExtendedUdpTable(IntPtr table, ref int size, bool order, int af, int tableClass, uint reserved);
        [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);
    }
}

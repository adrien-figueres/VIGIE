using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace Vigie.Core.Code
{
    public enum NetRole { Inference, Account, Telemetry, Errors, Update, Packages, Code, Local, Unknown }

    /// <summary>Une destination vue, regroupée par nom d'hôte : ce que le panneau Réseau affiche.</summary>
    public sealed class NetFlow
    {
        public string Host, Owner, Role;
        public NetRole Kind;
        public List<string> Ips = new List<string>();
        public List<int> Ports = new List<int>();
        public List<string> Sessions = new List<string>();
        public List<string> Processes = new List<string>();
        public int Connections, Open;
        public long BytesOut, BytesIn;
        public bool Measured;
        public DateTime First, Last;
    }

    /// <summary>
    /// Analyseur réseau des assistants : connexions TCP de chaque processus lancé par une session (et de ses enfants),
    /// nom d'hôte retrouvé dans le cache DNS de Windows, rôle probable de chaque destination, volumes envoyés et reçus
    /// quand Vigie est administrateur (statistiques TCP étendues). Rien n'est intercepté ni déchiffré : le contenu reste
    /// en HTTPS, Vigie montre à qui et combien. Une connexion plus courte qu'un relevé (~0,4 s) peut échapper ; UDP (QUIC) n'a pas de destinataire lisible.
    /// </summary>
    public sealed class NetWatch : IDisposable
    {
        private sealed class Conn
        {
            public string Key, Ip, Label, Process;
            public int Port, Pid;
            public bool V6, Open, Enabled, Measured;
            public byte[] Row;
            public long Out, In;
            public DateTime First, Last;
        }

        private readonly object _gate = new object();
        private readonly Dictionary<int, string> _roots = new Dictionary<int, string>();
        private readonly Dictionary<string, Conn> _conns = new Dictionary<string, Conn>();
        private readonly Dictionary<string, string> _names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, string> _reverse = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, List<string>> _probable = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _reverseAsked = new HashSet<string>();
        private DateTime _knownAt = DateTime.MinValue;

        /// <summary>
        /// Services connus résolus par Vigie lui-même : quand le cache DNS de Windows est vide ou désactivé, une adresse vue
        /// se rapproche ainsi d'un nom. Rapprochement « probable » : une même adresse peut servir plusieurs sites (CDN).
        /// </summary>
        private static readonly string[] Probes =
        {
            "api.anthropic.com", "claude.ai", "console.anthropic.com", "statsig.anthropic.com", "api.statsig.com",
            "chatgpt.com", "api.openai.com", "auth.openai.com",
            "cloudcode-pa.googleapis.com", "generativelanguage.googleapis.com", "oauth2.googleapis.com", "accounts.google.com", "play.googleapis.com",
            "api.githubcopilot.com", "api.individual.githubcopilot.com", "api.github.com", "github.com", "registry.npmjs.org",
            "chat.qwen.ai", "portal.qwen.ai", "dashscope.aliyuncs.com"
        };
        private readonly Timer _timer;
        private DateTime _dnsRead = DateTime.MinValue;
        private int _busy;
        private bool _disposed;

        /// <summary>Levé hors du fil UI après chaque relevé qui a changé quelque chose.</summary>
        public event Action Updated;

        public static bool CanMeasure => Elevation.IsAdmin;

        public NetWatch() { _timer = new Timer(_ => Tick(), null, 400, 400); }

        /// <summary>Suit un processus et tous ceux qu'il lance, sous le nom de la session.</summary>
        public void Track(int pid, string label)
        {
            if (pid <= 0)
            {
                return;
            }
            lock (_gate)
            {
                _roots[pid] = label;
            }
        }

        public void Untrack(int pid)
        {
            lock (_gate)
            {
                _roots.Remove(pid);
            }
        }

        public void Clear()
        {
            lock (_gate)
            {
                _conns.Clear();
            }
            Updated?.Invoke();
        }

        public int Tracked { get
        {
            lock (_gate)
            {
                return _roots.Count;
            }
        } }

        public List<NetFlow> Snapshot(string session = null)
        {
            lock (_gate)
            {
                var flows = new Dictionary<string, NetFlow>(StringComparer.OrdinalIgnoreCase);
                foreach (var c in _conns.Values)
                {
                    if (session != null && c.Label != session)
                    {
                        continue;
                    }
                    var host = NameOf(c.Ip);
                    if (!flows.TryGetValue(host, out var f))
                    {
                        var (owner, role, kind) = Classify(host, c.Ip);
                        flows[host] = f = new NetFlow { Host = host, Owner = owner, Role = role, Kind = kind, First = c.First, Last = c.Last };
                    }
                    f.Connections++;
                    if (c.Open)
                    {
                        f.Open++;
                    }
                    f.BytesOut += c.Out;
                    f.BytesIn += c.In;
                    f.Measured |= c.Measured;
                    if (c.First < f.First)
                    {
                        f.First = c.First;
                    }
                    if (c.Last > f.Last)
                    {
                        f.Last = c.Last;
                    }
                    if (!f.Ips.Contains(c.Ip))
                    {
                        f.Ips.Add(c.Ip);
                    }
                    if (!f.Ports.Contains(c.Port))
                    {
                        f.Ports.Add(c.Port);
                    }
                    if (c.Label != null && !f.Sessions.Contains(c.Label))
                    {
                        f.Sessions.Add(c.Label);
                    }
                    if (c.Process != null && !f.Processes.Contains(c.Process))
                    {
                        f.Processes.Add(c.Process);
                    }
                }
                return flows.Values.OrderByDescending(f => f.BytesOut).ThenByDescending(f => f.Last).ToList();
            }
        }

        // ---------- Relevé ----------

        private void Tick()
        {
            if (_disposed || Interlocked.Exchange(ref _busy, 1) == 1)
            {
                return;
            }
            try
            {
                Dictionary<int, string> roots;
                lock (_gate)
                {
                    roots = new Dictionary<int, string>(_roots);
                }
                var changed = false;
                var now = DateTime.Now;
                var seen = new HashSet<string>();
                if (roots.Count > 0)
                {
                    var tree = Tree(roots);
                    var missing = false;
                    foreach (var r in Tcp4().Concat(Tcp6()))
                    {
                        if (!tree.TryGetValue(r.Pid, out var who))
                        {
                            continue;
                        }
                        seen.Add(r.Key);
                        lock (_gate)
                        {
                            if (!_conns.TryGetValue(r.Key, out var c))
                            {
                                if (_conns.Count > 20000)
                                {
                                    continue;
                                }
                                c = new Conn { Key = r.Key, Ip = r.Ip, Port = r.Port, Pid = r.Pid, V6 = r.V6, Row = r.Raw, Label = who.label, Process = who.exe, First = now };
                                _conns[r.Key] = c;
                                changed = true;
                                if (!_names.ContainsKey(r.Ip))
                                {
                                    missing = true;
                                }
                            }
                            if (!c.Open)
                            {
                                changed = true;
                            }
                            c.Open = true;
                            c.Last = now;
                            c.Row = r.Raw;
                            if (CanMeasure && Measure(c))
                            {
                                changed = true;
                            }
                        }
                    }
                    if (now - _knownAt > TimeSpan.FromMinutes(10))
                    {
                        _knownAt = now;
                        _ = ResolveKnown();
                    }
                    if (missing && now - _dnsRead > TimeSpan.FromSeconds(1.5))
                    {
                        _dnsRead = now;
                        ReadDnsCache();
                        changed = true;
                    }
                }
                lock (_gate)
                {
                    foreach (var c in _conns.Values)
                    {
                        if (c.Open && !seen.Contains(c.Key))
                        {
                            c.Open = false;
                            changed = true;
                        }
                    }
                    foreach (var c in _conns.Values.Where(c => !_names.ContainsKey(c.Ip) && !_probable.ContainsKey(c.Ip) && _reverseAsked.Add(c.Ip)).ToList())
                    {
                        _ = Reverse(c.Ip);
                    }
                }
                if (changed)
                {
                    Updated?.Invoke();
                }
            }
            catch (Exception ex)
            {
                Journal.Note("Analyseur réseau de l'Atelier", ex.Message, JournalLevel.Warning);
            }
            finally
            {
                Volatile.Write(ref _busy, 0);
            }
        }

        private async Task Reverse(string ip)
        {
            try
            {
                if (!IPAddress.TryParse(ip, out var addr) || IsLocal(addr))
                {
                    return;
                }
                var entry = await Dns.GetHostEntryAsync(addr).ConfigureAwait(false);
                if (string.IsNullOrEmpty(entry?.HostName) || entry.HostName == ip)
                {
                    return;
                }
                lock (_gate)
                {
                    _reverse[ip] = entry.HostName.TrimEnd('.') + " (inverse)";
                }
                Updated?.Invoke();
            }
            catch { }
        }

        private async Task ResolveKnown()
        {
            var map = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            // API DNS de Windows : A et AAAA. Dns.GetHostAddresses de .NET Framework tait souvent l'IPv6, celle que les outils empruntent.
            await Task.WhenAll(Probes.Select(host => Task.Run(() =>
            {
                foreach (var ip in Query(host, 1, 0).Concat(Query(host, 28, 0)))
                {
                    lock (map)
                    {
                        if (!map.TryGetValue(ip, out var list))
                        {
                            map[ip] = list = new List<string>();
                        }
                        if (!list.Contains(host))
                        {
                            list.Add(host);
                        }
                    }
                }
            }))).ConfigureAwait(false);
            lock (_gate)
            {
                foreach (var kv in map)
                {
                    _probable[kv.Key] = kv.Value;
                }
            }
            Updated?.Invoke();
        }

        /// <summary>Nom vu dans le cache DNS d'abord, puis rapprochement avec un service connu, puis nom inverse, sinon l'adresse.</summary>
        private string NameOf(string ip)
        {
            if (_names.TryGetValue(ip, out var n))
            {
                return n;
            }
            if (_probable.TryGetValue(ip, out var list))
            {
                return string.Join(" / ", list) + " (probable)";
            }
            return _reverse.TryGetValue(ip, out var r) ? r : ip;
        }

        // ---------- Rôle probable d'une destination ----------

        private static readonly (string suffix, string owner, string role, NetRole kind)[] Known =
        {
            ("api.anthropic.com", "Anthropic", "Inférence : votre message, le code lu et la sortie des commandes", NetRole.Inference),
            ("claude.ai", "Anthropic", "Compte claude.ai : connexion et abonnement", NetRole.Account),
            ("console.anthropic.com", "Anthropic", "Compte Anthropic : connexion", NetRole.Account),
            ("statsig.anthropic.com", "Statsig (pour Anthropic)", "Télémétrie d'usage et réglages à distance", NetRole.Telemetry),
            ("statsig.com", "Statsig", "Télémétrie d'usage et réglages à distance", NetRole.Telemetry),
            ("sentry.io", "Sentry", "Rapports d'erreurs", NetRole.Errors),
            ("chatgpt.com", "OpenAI", "Inférence par le compte ChatGPT : votre message, le code lu et la sortie des commandes", NetRole.Inference),
            ("api.openai.com", "OpenAI", "Inférence par l'API OpenAI (facturée à la clé)", NetRole.Inference),
            ("auth.openai.com", "OpenAI", "Compte OpenAI : connexion", NetRole.Account),
            ("openai.com", "OpenAI", "Service OpenAI", NetRole.Unknown),
            ("cloudcode-pa.googleapis.com", "Google", "Inférence Gemini par le compte Google : votre message et le code lu", NetRole.Inference),
            ("generativelanguage.googleapis.com", "Google", "Inférence Gemini par l'API (clé)", NetRole.Inference),
            ("aiplatform.googleapis.com", "Google Cloud", "Inférence Vertex AI", NetRole.Inference),
            ("oauth2.googleapis.com", "Google", "Compte Google : jetons de connexion", NetRole.Account),
            ("accounts.google.com", "Google", "Compte Google : connexion", NetRole.Account),
            ("play.googleapis.com", "Google", "Télémétrie d'usage (Clearcut)", NetRole.Telemetry),
            ("storage.googleapis.com", "Google Cloud Storage", "Téléchargement : mises à jour ou modèles", NetRole.Update),
            ("githubcopilot.com", "GitHub", "Inférence Copilot : votre message et le code lu", NetRole.Inference),
            ("copilot-telemetry.githubusercontent.com", "GitHub", "Télémétrie Copilot", NetRole.Telemetry),
            ("api.github.com", "GitHub", "Compte GitHub et dépôts", NetRole.Account),
            ("github.com", "GitHub", "GitHub : connexion ou dépôt", NetRole.Code),
            ("githubusercontent.com", "GitHub", "Téléchargement de contenu GitHub", NetRole.Update),
            ("registry.npmjs.org", "npm", "Paquets npm : installation ou mise à jour", NetRole.Packages),
            ("qwen.ai", "Alibaba (Qwen)", "Compte Qwen et inférence", NetRole.Inference),
            ("dashscope.aliyuncs.com", "Alibaba Cloud", "Inférence Qwen (DashScope)", NetRole.Inference),
            ("aliyuncs.com", "Alibaba Cloud", "Service Alibaba Cloud", NetRole.Unknown),
            ("1e100.net", "Google", "Serveur Google (nom inverse)", NetRole.Unknown),
            ("amazonaws.com", "Amazon Web Services", "Hébergement AWS (service tiers)", NetRole.Unknown),
            ("cloudfront.net", "Amazon CloudFront", "Diffusion de contenu", NetRole.Update),
            ("azure.com", "Microsoft Azure", "Hébergement Azure", NetRole.Unknown),
        };

        public static (string owner, string role, NetRole kind) Classify(string host, string ip)
        {
            if (ip != null && IPAddress.TryParse(ip, out var addr) && IsLocal(addr))
            {
                return ("Ce poste ou le réseau local", "Trafic local : extension d'éditeur, serveur MCP, proxy", NetRole.Local);
            }
            var h = (host ?? "").ToLowerInvariant();
            // Un nom inverse est choisi par le propriétaire de l'adresse : il ne prouve rien et ne doit pas faire passer un serveur pour un autre.
            if (h.EndsWith(" (inverse)", StringComparison.Ordinal))
            {
                var name = h.Substring(0, h.Length - 10);
                return (string.Join(".", name.Split('.').Reverse().Take(2).Reverse()), "Destination à identifier (nom inverse, non vérifié)", NetRole.Unknown);
            }
            if (h.EndsWith(" (probable)", StringComparison.Ordinal))
            {
                var hits = h.Substring(0, h.Length - 11).Split(new[] { " / " }, StringSplitOptions.RemoveEmptyEntries).Select(x => Classify(x, null)).ToList();
                if (hits.Select(x => x.kind).Distinct().Count() == 1)
                {
                    return (hits[0].owner, hits[0].role + " (rapproché par l'adresse, probable)", hits[0].kind);
                }
                return (string.Join(", ", hits.Select(x => x.owner).Distinct()), "Plusieurs services partagent cette adresse : rôle incertain", NetRole.Unknown);
            }
            foreach (var k in Known)
            {
                if (h == k.suffix || h.EndsWith("." + k.suffix, StringComparison.Ordinal))
                {
                    return (k.owner, k.role, k.kind);
                }
            }
            return (h == ip ? "Inconnu" : h.Split('.').Reverse().Take(2).Reverse().Aggregate((a, b) => a + "." + b), "Destination à identifier", NetRole.Unknown);
        }

        private static bool IsLocal(IPAddress a)
        {
            if (IPAddress.IsLoopback(a))
            {
                return true;
            }
            if (a.AddressFamily == AddressFamily.InterNetworkV6)
            {
                return a.IsIPv6LinkLocal || a.IsIPv6SiteLocal || (a.GetAddressBytes()[0] & 0xFE) == 0xFC;
            }
            var b = a.GetAddressBytes();
            return b[0] == 10 || (b[0] == 172 && b[1] >= 16 && b[1] <= 31) || (b[0] == 192 && b[1] == 168) || (b[0] == 169 && b[1] == 254);
        }

        // ---------- Arbre des processus ----------

        private static Dictionary<int, (string label, string exe)> Tree(Dictionary<int, string> roots)
        {
            var all = new List<(int pid, int parent, string exe)>();
            var snap = CreateToolhelp32Snapshot(2, 0);
            if (snap == IntPtr.Zero || snap == new IntPtr(-1))
            {
                return new Dictionary<int, (string, string)>();
            }
            try
            {
                var e = new ProcessEntry { Size = Marshal.SizeOf<ProcessEntry>() };
                for (var ok = Process32FirstW(snap, ref e); ok; ok = Process32NextW(snap, ref e))
                {
                    all.Add((e.Pid, e.Parent, e.Exe));
                }
            }
            finally
            {
                CloseHandle(snap);
            }

            var result = new Dictionary<int, (string, string)>();
            var queue = new Queue<int>();
            foreach (var r in roots)
            {
                var self = all.FirstOrDefault(p => p.pid == r.Key);
                if (self.pid == 0)
                {
                    continue;
                }
                result[r.Key] = (r.Value, self.exe);
                queue.Enqueue(r.Key);
            }
            while (queue.Count > 0)
            {
                var pid = queue.Dequeue();
                var label = result[pid].Item1;
                foreach (var child in all.Where(p => p.parent == pid && p.pid != pid && !result.ContainsKey(p.pid)))
                {
                    result[child.pid] = (label, child.exe);
                    queue.Enqueue(child.pid);
                }
            }
            return result;
        }

        // ---------- Tables TCP ----------

        private struct Row
        {
            public string Key, Ip;
            public int Port, Pid;
            public bool V6;
            public byte[] Raw;
        }

        private static int Port(uint p) => (int)(((p & 0xFF) << 8) | ((p >> 8) & 0xFF));

        private static IEnumerable<Row> Tcp4()
        {
            foreach (var raw in Table(2, 24))
            {
                var state = BitConverter.ToUInt32(raw, 0);
                var remote = BitConverter.ToUInt32(raw, 12);
                if (remote == 0 || state == 2 /* écoute */)
                {
                    continue;
                }
                var ip = new IPAddress(remote).ToString();
                var port = Port(BitConverter.ToUInt32(raw, 16));
                var local = Port(BitConverter.ToUInt32(raw, 8));
                var row = new byte[20];
                Buffer.BlockCopy(raw, 0, row, 0, 20);
                yield return new Row { Key = "4|" + local + "|" + ip + "|" + port, Ip = ip, Port = port, Pid = BitConverter.ToInt32(raw, 20), Raw = row };
            }
        }

        private static IEnumerable<Row> Tcp6()
        {
            foreach (var raw in Table(23, 56))
            {
                var state = BitConverter.ToUInt32(raw, 48);
                var remoteBytes = new byte[16];
                Buffer.BlockCopy(raw, 24, remoteBytes, 0, 16);
                if (remoteBytes.All(b => b == 0) || state == 2)
                {
                    continue;
                }
                var addr = new IPAddress(remoteBytes);
                var ip = addr.IsIPv4MappedToIPv6 ? addr.MapToIPv4().ToString() : addr.ToString();
                var port = Port(BitConverter.ToUInt32(raw, 44));
                var local = Port(BitConverter.ToUInt32(raw, 20));
                // MIB_TCP6ROW : l'état d'abord, puis les adresses et ports dans l'ordre de la table.
                var row = new byte[52];
                Buffer.BlockCopy(raw, 48, row, 0, 4);
                Buffer.BlockCopy(raw, 0, row, 4, 48);
                yield return new Row { Key = "6|" + local + "|" + ip + "|" + port, Ip = ip, Port = port, Pid = BitConverter.ToInt32(raw, 52), V6 = true, Raw = row };
            }
        }

        private static List<byte[]> Table(int family, int rowSize)
        {
            var rows = new List<byte[]>();
            var size = 0;
            GetExtendedTcpTable(IntPtr.Zero, ref size, false, family, 5, 0);
            for (var attempt = 0; attempt < 3 && size > 0; attempt++)
            {
                var buf = Marshal.AllocHGlobal(size);
                try
                {
                    var err = GetExtendedTcpTable(buf, ref size, false, family, 5, 0);
                    if (err == 122)
                    {
                        continue; // tampon trop petit : la table a grandi entre-temps
                    }
                    if (err != 0)
                    {
                        return rows;
                    }
                    var n = Marshal.ReadInt32(buf);
                    for (var i = 0; i < n; i++)
                    {
                        var row = new byte[rowSize];
                        Marshal.Copy(buf + 4 + i * rowSize, row, 0, rowSize);
                        rows.Add(row);
                    }
                    return rows;
                }
                finally
                {
                    Marshal.FreeHGlobal(buf);
                }
            }
            return rows;
        }

        // ---------- Volumes (administrateur) ----------

        /// <summary>Active la collecte une fois par connexion, puis relit octets envoyés et reçus depuis l'activation.</summary>
        private static bool Measure(Conn c)
        {
            try
            {
                if (!c.Enabled)
                {
                    var rw = new byte[] { 1 };
                    var err = c.V6 ? SetPerTcp6ConnectionEStats(c.Row, 1, rw, 0, 1, 0) : SetPerTcpConnectionEStats(c.Row, 1, rw, 0, 1, 0);
                    c.Enabled = true;
                    if (err != 0)
                    {
                        return false;
                    }
                }
                var rod = new byte[96];
                var r = c.V6 ? GetPerTcp6ConnectionEStats(c.Row, 1, null, 0, 0, null, 0, 0, rod, 0, 96) : GetPerTcpConnectionEStats(c.Row, 1, null, 0, 0, null, 0, 0, rod, 0, 96);
                if (r != 0)
                {
                    return false;
                }
                var o = (long)BitConverter.ToUInt64(rod, 0);
                var i = (long)BitConverter.ToUInt64(rod, 16);
                var changed = o != c.Out || i != c.In || !c.Measured;
                // Une connexion refermée renvoie zéro : on garde le dernier relevé.
                if (o >= c.Out)
                {
                    c.Out = o;
                }
                if (i >= c.In)
                {
                    c.In = i;
                }
                c.Measured = true;
                return changed;
            }
            catch
            {
                return false;
            }
        }

        // ---------- Cache DNS de Windows ----------

        /// <summary>Adresse → nom demandé, d'après le cache du client DNS : aucune requête ne part sur le réseau.</summary>
        private void ReadDnsCache()
        {
            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                if (!DnsGetCacheDataTable(out var entry))
                {
                    return;
                }
                var names = new List<string>();
                while (entry != IntPtr.Zero)
                {
                    var next = Marshal.ReadIntPtr(entry);
                    var namePtr = Marshal.ReadIntPtr(entry, IntPtr.Size);
                    var name = Marshal.PtrToStringUni(namePtr);
                    if (!string.IsNullOrEmpty(name) && !names.Contains(name, StringComparer.OrdinalIgnoreCase))
                    {
                        names.Add(name);
                    }
                    entry = next;
                }
                foreach (var name in names.Take(2000))
                {
                    foreach (var ip in Query(name, 1, 0x10).Concat(Query(name, 28, 0x10))) // 0x10 : cache seulement
                    {
                        map[ip] = name.ToLowerInvariant();
                    }
                }
            }
            catch (Exception ex) when (ex is DllNotFoundException || ex is EntryPointNotFoundException || ex is AccessViolationException)
            {
                return;
            }
            lock (_gate)
            {
                foreach (var kv in map)
                {
                    _names[kv.Key] = kv.Value;
                }
            }
        }

        /// <summary>Adresses A (1) ou AAAA (28) d'un nom par l'API DNS de Windows.</summary>
        private static List<string> Query(string name, ushort type, uint options)
        {
            var ips = new List<string>();
            try
            {
                if (DnsQuery_W(name, type, options, IntPtr.Zero, out var rec, IntPtr.Zero) != 0 || rec == IntPtr.Zero)
                {
                    return ips;
                }
                try
                {
                    var dataAt = 2 * IntPtr.Size + 16;
                    for (var p = rec; p != IntPtr.Zero; p = Marshal.ReadIntPtr(p))
                    {
                        var t = (ushort)Marshal.ReadInt16(p, 2 * IntPtr.Size);
                        if (t == 1)
                        {
                            ips.Add(new IPAddress((uint)Marshal.ReadInt32(p, dataAt)).ToString());
                        }
                        else if (t == 28)
                        {
                            var b = new byte[16];
                            Marshal.Copy(p + dataAt, b, 0, 16);
                            ips.Add(new IPAddress(b).ToString());
                        }
                    }
                }
                finally
                {
                    DnsRecordListFree(rec, 1);
                }
            }
            catch (Exception ex) when (ex is DllNotFoundException || ex is EntryPointNotFoundException) { }
            return ips;
        }

        public void Dispose()
        {
            _disposed = true;
            _timer.Dispose();
        }

        // ---------- Natif ----------

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct ProcessEntry
        {
            public int Size, Usage, Pid;
            public UIntPtr Heap;
            public int Module, Threads, Parent, Priority, Flags;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string Exe;
        }

        [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr CreateToolhelp32Snapshot(uint flags, int pid);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern bool Process32FirstW(IntPtr snap, ref ProcessEntry e);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern bool Process32NextW(IntPtr snap, ref ProcessEntry e);
        [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr h);
        [DllImport("iphlpapi.dll")] private static extern int GetExtendedTcpTable(IntPtr table, ref int size, bool order, int family, int tableClass, int reserved);
        [DllImport("iphlpapi.dll")] private static extern int SetPerTcpConnectionEStats(byte[] row, int type, byte[] rw, int rwVersion, int rwSize, int offset);
        [DllImport("iphlpapi.dll")] private static extern int SetPerTcp6ConnectionEStats(byte[] row, int type, byte[] rw, int rwVersion, int rwSize, int offset);
        [DllImport("iphlpapi.dll")] private static extern int GetPerTcpConnectionEStats(byte[] row, int type, byte[] rw, int rwVersion, int rwSize, byte[] ros, int rosVersion, int rosSize, byte[] rod, int rodVersion, int rodSize);
        [DllImport("iphlpapi.dll")] private static extern int GetPerTcp6ConnectionEStats(byte[] row, int type, byte[] rw, int rwVersion, int rwSize, byte[] ros, int rosVersion, int rosSize, byte[] rod, int rodVersion, int rodSize);
        [DllImport("dnsapi.dll", EntryPoint = "DnsGetCacheDataTable")] private static extern bool DnsGetCacheDataTable(out IntPtr table);
        [DllImport("dnsapi.dll", CharSet = CharSet.Unicode)] private static extern int DnsQuery_W(string name, ushort type, uint options, IntPtr extra, out IntPtr results, IntPtr reserved);
        [DllImport("dnsapi.dll")] private static extern void DnsRecordListFree(IntPtr list, int freeType);
    }
}

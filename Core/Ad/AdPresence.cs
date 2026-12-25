using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Management;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;

namespace Vigie.Core.Ad
{
    public enum Reach { Unknown, Online, Offline }

    /// <summary>Ce qu'on sait d'une machine du domaine à l'instant : joignable ou non, son adresse, sa latence, qui y a ouvert sa session.</summary>
    public sealed class Presence
    {
        public Reach State { get; internal set; }
        public string Ip { get; internal set; }
        public int Ms { get; internal set; } = -1;
        public string Via { get; internal set; }
        public DateTime? Checked { get; internal set; }
        public DateTime? LastSeen { get; internal set; }
        public DateTime? Since { get; internal set; }
        /// <summary>Compte ouvert à la console, « DOMAINE\compte », lu par WMI. Null si inconnu.</summary>
        public string Session { get; internal set; }
        internal DateTime SessionRead;

        public string StateText =>
            State == Reach.Online ? "En ligne" + (Ms >= 0 ? " · " + Ms + " ms" : "") :
            State == Reach.Offline ? "Hors ligne" : "Recherche…";
    }

    /// <summary>
    /// Sonde les machines du domaine : résolution DNS, ping, puis quelques ports Windows si l'ICMP est filtré
    /// (le pare-feu des postes le bloque souvent). Le nom vient de l'annuaire : il n'est utilisé que validé,
    /// comme nom DNS ou IPv4, jamais dans une commande.
    /// </summary>
    public static class AdPresence
    {
        // Bureau à distance, SMB, RPC, WinRM : au moins l'un répond sur un poste Windows allumé.
        private static readonly int[] Ports = { 445, 3389, 135, 5985 };
        private static readonly TimeSpan SessionEvery = TimeSpan.FromMinutes(2);
        private static readonly ConcurrentDictionary<string, Presence> Map = new ConcurrentDictionary<string, Presence>(StringComparer.OrdinalIgnoreCase);
        private static readonly SemaphoreSlim Wmi = new SemaphoreSlim(4);
        private static int _pending;

        /// <summary>Levé sur le fil UI, regroupé : une rafale de réponses ne redessine qu'une fois.</summary>
        public static event Action Updated;

        /// <summary>Lire la session ouverte sur chaque poste en ligne (WMI, avec le compte Windows en cours).</summary>
        public static bool ReadSessions { get; set; } = true;

        public static Presence Get(string host)
        {
            if (string.IsNullOrEmpty(host))
            {
                return null;
            }
            Map.TryGetValue(host, out var p);
            return p;
        }

        public static int OnlineCount(IEnumerable<string> hosts) => hosts.Count(h => Get(h)?.State == Reach.Online);

        /// <summary>Sonde chaque machine, en parallèle mais en nombre limité, et prévient l'interface au fil des réponses.</summary>
        public static async Task Sweep(IEnumerable<string> hosts, CancellationToken ct)
        {
            var gate = new SemaphoreSlim(24);
            var jobs = hosts.Where(Valid).Distinct(StringComparer.OrdinalIgnoreCase).Select(async h =>
            {
                await gate.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    if (ct.IsCancellationRequested)
                    {
                        return;
                    }
                    await Probe(h).ConfigureAwait(false);
                    Notify();
                    if (ReadSessions)
                    {
                        _ = ReadSession(h);
                    }
                }
                catch (Exception ex) when (!(ex is OperationCanceledException)) { }
                finally
                {
                    gate.Release();
                }
            }).ToList();
            try
            {
                await Task.WhenAll(jobs).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { }
        }

        private static bool Valid(string host) => AdNames.IsDnsName(host) || IPAddress.TryParse(host, out var ip) && ip.AddressFamily == AddressFamily.InterNetwork;

        private static async Task Probe(string host)
        {
            var p = Map.GetOrAdd(host, _ => new Presence());
            var ip = await Resolve(host).ConfigureAwait(false);
            var now = DateTime.Now;
            if (ip == null)
            {
                Set(p, Reach.Offline, null, -1, "nom introuvable dans le DNS", now);
                return;
            }

            try
            {
                using (var ping = new Ping())
                {
                    var r = await ping.SendPingAsync(ip, 900).ConfigureAwait(false);
                    if (r.Status == IPStatus.Success)
                    {
                        Set(p, Reach.Online, ip.ToString(), (int)r.RoundtripTime, "ping", now);
                        return;
                    }
                }
            }
            catch (PingException) { }
            catch (InvalidOperationException) { }

            var sw = Stopwatch.StartNew();
            var open = await FirstOpen(ip).ConfigureAwait(false);
            if (open > 0)
            {
                Set(p, Reach.Online, ip.ToString(), (int)sw.ElapsedMilliseconds, "port " + open, now);
            }
            else
            {
                Set(p, Reach.Offline, ip.ToString(), -1, "aucune réponse", now);
            }
        }

        private static void Set(Presence p, Reach state, string ip, int ms, string via, DateTime now)
        {
            if (p.State != state)
            {
                p.Since = now;
            }
            p.State = state;
            if (ip != null)
            {
                p.Ip = ip;
            }
            p.Ms = ms;
            p.Via = via;
            p.Checked = now;
            if (state == Reach.Online)
            {
                p.LastSeen = now;
            }
            else
            {
                p.Session = null;
            }
        }

        private static async Task<IPAddress> Resolve(string host)
        {
            if (IPAddress.TryParse(host, out var literal))
            {
                return literal;
            }
            try
            {
                var lookup = Dns.GetHostAddressesAsync(host);
                if (await Task.WhenAny(lookup, Task.Delay(2500)).ConfigureAwait(false) != lookup)
                {
                    return null;
                }
                var all = await lookup.ConfigureAwait(false);
                return all.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork) ?? all.FirstOrDefault();
            }
            catch (SocketException)
            {
                return null;
            }
        }

        /// <summary>Premier port qui accepte la connexion, 0 si aucun en moins d'une seconde.</summary>
        private static async Task<int> FirstOpen(IPAddress ip)
        {
            var tries = Ports.Select(async port =>
            {
                using (var c = new TcpClient(ip.AddressFamily))
                {
                    try
                    {
                        var connect = c.ConnectAsync(ip, port);
                        if (await Task.WhenAny(connect, Task.Delay(900)).ConfigureAwait(false) != connect)
                        {
                            return 0;
                        }
                        await connect.ConfigureAwait(false);
                        return c.Connected ? port : 0;
                    }
                    catch (SocketException)
                    {
                        return 0;
                    }
                    catch (ObjectDisposedException)
                    {
                        return 0;
                    }
                }
            }).ToList();
            while (tries.Count > 0)
            {
                var done = await Task.WhenAny(tries).ConfigureAwait(false);
                if (done.Result > 0)
                {
                    return done.Result;
                }
                tries.Remove(done);
            }
            return 0;
        }

        /// <summary>
        /// Compte ouvert à la console du poste, par WMI. Lent ou refusé selon le pare-feu : borné dans le temps,
        /// limité à quatre à la fois, relu toutes les deux minutes au plus. Une requête fixe, aucun texte de l'annuaire dedans.
        /// </summary>
        private static async Task ReadSession(string host)
        {
            var p = Get(host);
            if (p == null || p.State != Reach.Online || DateTime.Now - p.SessionRead < SessionEvery)
            {
                return;
            }
            p.SessionRead = DateTime.Now;
            if (!await Wmi.WaitAsync(0).ConfigureAwait(false))
            {
                p.SessionRead = DateTime.MinValue;
                return;
            }
            try
            {
                var read = Task.Run(() =>
                {
                    var options = new ConnectionOptions { Timeout = TimeSpan.FromSeconds(4), Impersonation = ImpersonationLevel.Impersonate, Authentication = AuthenticationLevel.PacketPrivacy };
                    var scope = new ManagementScope(@"\\" + host + @"\root\cimv2", options);
                    scope.Connect();
                    using (var s = new ManagementObjectSearcher(scope, new ObjectQuery("SELECT UserName FROM Win32_ComputerSystem"), new EnumerationOptions { Timeout = TimeSpan.FromSeconds(4) }))
                    using (var results = s.Get())
                    {
                        foreach (ManagementObject o in results)
                        {
                            using (o)
                            {
                                return o["UserName"] as string;
                            }
                        }
                    }
                    return null;
                });
                if (await Task.WhenAny(read, Task.Delay(6000)).ConfigureAwait(false) != read)
                {
                    return;
                }
                var user = await read.ConfigureAwait(false);
                if (user != null && (user.Length > 300 || user.Any(char.IsControl)))
                {
                    user = null;
                }
                if (p.Session != user)
                {
                    p.Session = user;
                    Notify();
                }
            }
            catch (Exception ex) when (ex is ManagementException || ex is UnauthorizedAccessException || ex is System.Runtime.InteropServices.COMException) { }
            finally
            {
                Wmi.Release();
            }
        }

        /// <summary>Compte (sans domaine) d'une session « DOMAINE\compte ».</summary>
        public static string SessionSam(string session)
        {
            if (string.IsNullOrEmpty(session))
            {
                return null;
            }
            var i = session.LastIndexOf('\\');
            return i >= 0 ? session.Substring(i + 1) : session;
        }

        private static void Notify()
        {
            if (Interlocked.Exchange(ref _pending, 1) == 1)
            {
                return;
            }
            var d = Application.Current?.Dispatcher;
            if (d == null)
            {
                _pending = 0;
                return;
            }
            Task.Delay(200).ContinueWith(_ => d.BeginInvoke(new Action(() =>
            {
                _pending = 0;
                Updated?.Invoke();
            })));
        }
    }
}

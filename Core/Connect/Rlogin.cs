using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Vigie.Core.Connect
{
    /// <summary>
    /// Client Rlogin (RFC 1282). Rien n'est chiffré et le serveur peut faire confiance au seul port source :
    /// à réserver aux réseaux isolés. Le serveur réclame la taille de la fenêtre par un octet urgent 0x80, guetté hors bande.
    /// </summary>
    public sealed class RloginTransport : StreamTransport
    {
        private const byte WindowRequest = 0x80;
        private static readonly Regex TermRx = new Regex(@"^[A-Za-z0-9\-]{1,40}\z", RegexOptions.Compiled);

        private readonly Socket _socket;
        private readonly object _sync = new object();
        private bool _sizeWanted;
        private int _cols = 80, _rows = 24;

        private RloginTransport(Socket socket) { _socket = socket; }

        public static async Task<RloginTransport> Connect(string host, int port, string localUser, string remoteUser, string term, CancellationToken ct)
        {
            if (!ConnCheck.IsHost(host))
            {
                throw new ArgumentException("Hôte refusé.");
            }
            if (!ConnCheck.IsPort(port))
            {
                throw new ArgumentException("Port refusé.");
            }
            localUser = string.IsNullOrEmpty(localUser) ? LocalAccount() : localUser;
            if (!ConnCheck.IsUser(localUser) || !ConnCheck.IsUser(remoteUser))
            {
                throw new ArgumentException("Compte refusé.");
            }
            term = term != null && TermRx.IsMatch(term) ? term : "xterm";

            var addresses = await Dns.GetHostAddressesAsync(host).ConfigureAwait(false);
            if (addresses.Length == 0)
            {
                throw new ArgumentException("Hôte introuvable.");
            }
            var target = addresses[0];
            var socket = Bound(target.AddressFamily);
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(10));
                var connect = Task.Factory.FromAsync(socket.BeginConnect, socket.EndConnect, (EndPoint)new IPEndPoint(target, port), null);
                if (await Task.WhenAny(connect, Task.Delay(Timeout.Infinite, timeout.Token)).ConfigureAwait(false) != connect)
                {
                    ct.ThrowIfCancellationRequested();
                    throw new TimeoutException("Aucune réponse de " + host + " sur le port " + port + " en 10 s.");
                }
                await connect.ConfigureAwait(false);
                socket.NoDelay = true;

                var hello = Encoding.ASCII.GetBytes("\0" + localUser + "\0" + remoteUser + "\0" + term + "/38400\0");
                socket.Send(hello);
                socket.ReceiveTimeout = 10000;
                var ack = new byte[1];
                if (socket.Receive(ack) != 1)
                {
                    throw new IOException("Le serveur a fermé la connexion.");
                }
                socket.ReceiveTimeout = 0;
                if (ack[0] != 0)
                {
                    // Refus : le serveur envoie 0x01 puis un message, affiché tel quel mais borné.
                    var msg = new byte[200];
                    var n = socket.Available > 0 ? socket.Receive(msg) : 0;
                    throw new IOException("Connexion refusée par le serveur : " + Clean(Encoding.ASCII.GetString(msg, 0, n)));
                }

                var t = new RloginTransport(socket);
                t.Run(new NetworkStream(socket, false), "rlogin");
                return t;
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }

        private static string LocalAccount()
        {
            var name = Regex.Replace(Environment.UserName ?? "", @"[^A-Za-z0-9_.\-]", "");
            return name.Length == 0 ? "vigie" : name.Length > 32 ? name.Substring(0, 32) : name;
        }

        private static string Clean(string s) => Regex.Replace(s, @"[^\x20-\x7E]", " ").Trim();

        /// <summary>
        /// Les serveurs rlogind exigent un port source inférieur à 1024 ; Windows ne le réserve pas aux administrateurs.
        /// Un port occupé fait passer au suivant ; faute de mieux, le système choisit.
        /// </summary>
        private static Socket Bound(AddressFamily family)
        {
            var any = family == AddressFamily.InterNetworkV6 ? IPAddress.IPv6Any : IPAddress.Any;
            for (var p = 1023; p >= 512; p--)
            {
                var s = new Socket(family, SocketType.Stream, ProtocolType.Tcp) { ExclusiveAddressUse = true };
                try
                {
                    s.Bind(new IPEndPoint(any, p));
                    return s;
                }
                catch (SocketException)
                {
                    s.Dispose();
                }
            }
            return new Socket(family, SocketType.Stream, ProtocolType.Tcp);
        }

        /// <summary>Attend à la fois les données et l'octet urgent : sans OOBInline, il ne se mêle jamais au flux du terminal.</summary>
        protected override int ReadSome(Stream s, byte[] buf)
        {
            while (true)
            {
                var read = new List<Socket> { _socket };
                var urgent = new List<Socket> { _socket };
                Socket.Select(read, null, urgent, -1);
                if (urgent.Count > 0)
                {
                    Urgent();
                }
                if (read.Count > 0)
                {
                    return _socket.Receive(buf);
                }
            }
        }

        private void Urgent()
        {
            var b = new byte[1];
            int n;
            try
            {
                n = _socket.Receive(b, 0, 1, SocketFlags.OutOfBand);
            }
            catch (SocketException)
            {
                return;
            }
            // 0x02 (vider), 0x10 et 0x20 (mode brut ou cuit) n'ont pas d'effet sur ce terminal.
            if (n == 1 && (b[0] & WindowRequest) != 0)
            {
                lock (_sync)
                {
                    _sizeWanted = true;
                    SendSize();
                }
            }
        }

        public override void Resize(int cols, int rows)
        {
            lock (_sync)
            {
                _cols = cols;
                _rows = rows;
                if (_sizeWanted)
                {
                    SendSize();
                }
            }
        }

        // FF FF 73 73 puis lignes, colonnes, largeur et hauteur en pixels, sur 16 bits gros-boutistes.
        private void SendSize()
        {
            var msg = new byte[12];
            msg[0] = msg[1] = 0xFF;
            msg[2] = msg[3] = 0x73;
            Put(msg, 4, _rows);
            Put(msg, 6, _cols);
            Send(msg);
        }

        private static void Put(byte[] b, int at, int v)
        {
            var w = (ushort)Math.Max(1, Math.Min(v, ushort.MaxValue));
            b[at] = (byte)(w >> 8);
            b[at + 1] = (byte)w;
        }

        protected override void Received(byte[] data, int length) => Emit(data, length);

        protected override void Close() => _socket.Dispose();
    }
}
